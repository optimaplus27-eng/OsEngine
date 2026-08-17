using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using OsEngine.Entity;
using OsEngine.Language;
using OsEngine.Logging;
using OsEngine.OsTrader.Panels.Tab;

namespace OsEngine.Robots.Arbitrage
{
    /// <summary>
    /// Отслеживание carry-позиций: откат при OpeningFail, закрытие по SignalTypeOpen, блок нового цикла.
    /// </summary>
    internal sealed class FundingSignalPositionLifecycle
    {
        private static readonly TimeSpan CloseWarnThrottle = TimeSpan.FromMinutes(2);

        // Fix D: периодичность сканера сирот.
        private static readonly TimeSpan OrphanSweepInterval = TimeSpan.FromSeconds(60);

        // Мониторинг целостности ног (ликвидация / внешнее закрытие одной ноги).
        private static readonly TimeSpan LegIntegrityPollInterval = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan LegHedgeAttemptThrottle = TimeSpan.FromSeconds(15);

        // Срок хранения записей троттл-словарей (ключи по номеру позиции/бирже) — защита от роста за долгую сессию.
        private static readonly TimeSpan ThrottleMapRetention = TimeSpan.FromMinutes(10);

        private readonly FundingSignalCarryTradeBot _bot;
        private readonly FundingSignalBotSharedState _shared;
        private readonly FundingSignalConnectionManager _connections;
        private readonly HashSet<BotTabSimple> _wiredTabs = new HashSet<BotTabSimple>();
        private readonly Dictionary<string, DateTime> _lastCloseWarn = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DateTime> _lastForceCloseAttempt = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DateTime> _lastOrphanSweepClose = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DateTime> _orphanSweepFirstSeenUtc =
            new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DateTime> _lastCloseRepriceUtc = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DateTime> _limitCloseSinceUtc = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private static readonly TimeSpan OrphanFirstSeenRetention = TimeSpan.FromHours(6);
        private DateTime _lastOrphanSweepUtc = DateTime.MinValue;
        private DateTime _lastLegIntegrityUtc = DateTime.MinValue;
        private readonly Dictionary<string, DateTime> _lastLegHedgeAttempt = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        public FundingSignalPositionLifecycle(
            FundingSignalCarryTradeBot bot,
            FundingSignalBotSharedState shared,
            FundingSignalConnectionManager connections)
        {
            _bot = bot;
            _shared = shared;
            _connections = connections;
        }

        public void WireTab(BotTabSimple tab)
        {
            if (tab == null || _wiredTabs.Contains(tab))
            {
                return;
            }

            tab.PositionOpeningFailEvent += OnPositionOpeningFail;
            tab.PositionOpeningSuccesEvent += OnPositionOpened;
            tab.PositionClosingSuccesEvent += OnPositionClosed;
            _wiredTabs.Add(tab);
        }

        public void WireSignalTabs()
        {
            foreach (var tab in EnumerateSignalTabs())
            {
                WireTab(tab);
            }
        }

        public void UnwireAll()
        {
            foreach (var tab in _wiredTabs.ToList())
            {
                UnwireTab(tab);
            }

            _wiredTabs.Clear();
        }

        public void UnwireTab(BotTabSimple tab)
        {
            if (tab == null || !_wiredTabs.Remove(tab))
            {
                return;
            }

            tab.PositionOpeningFailEvent -= OnPositionOpeningFail;
            tab.PositionOpeningSuccesEvent -= OnPositionOpened;
            tab.PositionClosingSuccesEvent -= OnPositionClosed;
        }

        // Обогащённое уведомление о позиции: добавляет «Биржа: …» второй строкой (между «Источник» и «Номер»).
        // Решение без правки ядра: бот сам публикует уведомление по событиям вкладки.
        // Чтобы не дублировать встроенное «Trade»-уведомление OsEngine, отключите в настройках
        // Telegram этого бота тип сообщений «Trade» (наш текст уходит как «User»).
        private void OnPositionOpened(Position position)
        {
            SendPositionNotice(position, OsLocalization.Trader.Label407);
        }

        private void OnPositionClosed(Position position)
        {
            SendPositionNotice(position, OsLocalization.Trader.Label408);
            LogRealizedCloseSlippage(position);
            HandleExternalLegClose(position);
        }

        // Опорный touch на старте закрытия пары: long закрывается продажей → best bid,
        // short закрывается покупкой → best ask. Фиксируется один раз (первый вход в закрытие).
        private void CaptureCloseSlippageReference(CarryTradePair pair)
        {
            if (pair == null)
            {
                return;
            }

            _connections.ResolvePairTabs(pair, out BotTabSimple tLong, out BotTabSimple tShort);

            if (pair.CloseRefLong <= 0m && tLong != null && tLong.PriceBestBid > 0m)
            {
                pair.CloseRefLong = tLong.PriceBestBid;
            }

            if (pair.CloseRefShort <= 0m && tShort != null && tShort.PriceBestAsk > 0m)
            {
                pair.CloseRefShort = tShort.PriceBestAsk;
            }
        }

        // Реализованное проскальзывание закрытия ноги (факт ClosePrice vs опорный touch на старте
        // закрытия) + толеранс Close Slippage % из UI. Пишется один раз на ногу — сбор статистики
        // для оптимизации стратегии. Paper-режим (нет реальных fill-цен) пропускаем.
        private void LogRealizedCloseSlippage(Position position)
        {
            if (_shared.IsDisposed || position == null)
            {
                return;
            }

            if (!CarryTradeSignalComment.IsCarryTradeOpenSignal(position.SignalTypeOpen))
            {
                return;
            }

            decimal fill = position.ClosePrice;
            if (fill <= 0m)
            {
                return;
            }

            lock (_bot.Sync)
            {
                CarryTradePair pair = FindPairForPosition(position);
                if (pair == null)
                {
                    return;
                }

                bool isLongLeg = position.Direction == Side.Buy;
                if (isLongLeg ? pair.CloseSlippageLoggedLong : pair.CloseSlippageLoggedShort)
                {
                    return;
                }

                decimal reference = isLongLeg ? pair.CloseRefLong : pair.CloseRefShort;
                if (reference <= 0m)
                {
                    return;
                }

                CarryTradeCloseSlippage slippage = CarryTradeCloseSlippageLog.MeasureLeg(
                    isLongLeg,
                    reference,
                    fill,
                    _bot.CloseSlippagePct.ValueDecimal);

                string line = CarryTradeCloseSlippageLog.Format(pair.SecurityName, slippage);
                if (string.IsNullOrEmpty(line))
                {
                    return;
                }

                _bot.SendBotLog(line, LogMessageType.System);
                if (isLongLeg)
                {
                    pair.CloseSlippageLoggedLong = true;
                }
                else
                {
                    pair.CloseSlippageLoggedShort = true;
                }
            }
        }

        /// <summary>
        /// Постоянный poll-мониторинг: если одна нога пары пропала — hedge-close второй.
        /// </summary>
        public void MonitorLegIntegrity()
        {
            if (_shared.IsDisposed || _bot.UsePaperTrading.ValueBool)
            {
                return;
            }

            var now = DateTime.UtcNow;
            if (_lastLegIntegrityUtc != DateTime.MinValue &&
                (now - _lastLegIntegrityUtc) < LegIntegrityPollInterval)
            {
                return;
            }

            _lastLegIntegrityUtc = now;

            List<CarryTradePair> pairsToCheck;
            lock (_bot.Sync)
            {
                pairsToCheck = _shared.TradePairs
                    .Where(p => p != null && (OpenPositionConnectionPolicy.PairHasOpenLegs(p) || p.PosLong > 0 || p.PosShort > 0))
                    .ToList();
            }

            foreach (CarryTradePair pair in pairsToCheck)
            {
                MonitorPairLegIntegrity(pair, "poll", now);
            }
        }

        private void HandleExternalLegClose(Position position)
        {
            if (_shared.IsDisposed || _bot.UsePaperTrading.ValueBool || position == null)
            {
                return;
            }

            if (!CarryTradeSignalComment.IsCarryTradeOpenSignal(position.SignalTypeOpen))
            {
                return;
            }

            if (CarryTradeLegIntegrityLogic.IsBotInitiatedClose(position.SignalTypeClose))
            {
                return;
            }

            lock (_bot.Sync)
            {
                CarryTradePair pair = FindPairForPosition(position);
                if (pair == null)
                {
                    return;
                }

                string closeHint = string.IsNullOrWhiteSpace(position.SignalTypeClose)
                    ? "внешнее закрытие"
                    : position.SignalTypeClose;
                MonitorPairLegIntegrity(
                    pair,
                    $"event #{position.Number} ({closeHint})",
                    DateTime.UtcNow);
            }
        }

        private void MonitorPairLegIntegrity(CarryTradePair pair, string trigger, DateTime nowUtc)
        {
            if (pair == null)
            {
                return;
            }

            bool expectLong = pair.PosLong > 0;
            bool expectShort = pair.PosShort > 0;
            if (!expectLong && !expectShort && pair.HasOpenPosition)
            {
                expectLong = true;
                expectShort = true;
            }

            if (!expectLong && !expectShort)
            {
                return;
            }

            bool longLive = IsLegLive(pair, isLong: true);
            bool shortLive = IsLegLive(pair, isLong: false);

            CarryTradeLegIntegrityLogic.IntegrityAction action =
                CarryTradeLegIntegrityLogic.Evaluate(expectLong, expectShort, longLive, shortLive);

            if (action == CarryTradeLegIntegrityLogic.IntegrityAction.None)
            {
                return;
            }

            if (action == CarryTradeLegIntegrityLogic.IntegrityAction.CloseLongSurvivor ||
                action == CarryTradeLegIntegrityLogic.IntegrityAction.CloseShortSurvivor)
            {
                bool closeInProgress = pair.ClosingSinceUtc != DateTime.MinValue;
                CarryTradeLegIntegrityLogic.PairLegJournalSnapshot journal = BuildLegJournalSnapshot(pair);
                if (CarryTradeLegIntegrityLogic.ShouldSuppressSurvivorHedge(action, closeInProgress, journal))
                {
                    return;
                }

                if (!CanExecuteLegHedge(pair, action))
                {
                    return;
                }
            }

            string hedgeKey = pair.SecurityName + "|" + (pair.UniqueComment ?? string.Empty);
            if (_lastLegHedgeAttempt.TryGetValue(hedgeKey, out DateTime last) &&
                (nowUtc - last) < LegHedgeAttemptThrottle)
            {
                return;
            }

            _lastLegHedgeAttempt[hedgeKey] = nowUtc;

            switch (action)
            {
                case CarryTradeLegIntegrityLogic.IntegrityAction.ClearBothGone:
                    if (CarryTradeLegIntegrityLogic.ShouldSuppressClearBothGone(
                            PairHasRecoverableJournalLegs(pair)))
                    {
                        LogIntegrityJournalAlive(pair, trigger, nowUtc);
                        break;
                    }

                    // WAL/OKX 15.08: journal «пуст», а PositionsOnBoard short ещё жив.
                    if (TryHandleExchangeResidualBeforeClear(pair, "integrity both gone"))
                    {
                        break;
                    }

                    if (CarryTradeRecoveryCloseLogic.ShouldArchiveOnIntegrityBothGone(
                            pair.UniqueComment,
                            CarryTradeOpeningInProgressLogic.IsOpeningInProgress(pair),
                            pair.ClosingSinceUtc,
                            pair.LastCloseReason,
                            pair.EntryTime))
                    {
                        _bot.OnPairPositionFullyClosed(pair);
                    }

                    ClearPairOpenState(pair);
                    pair.FundingOpenWindowMissed = true;
                    _bot.SendBotLog(
                        $"♻️ {pair.SecurityName}: обе ноги отсутствуют ({trigger}) — состояние сброшено",
                        LogMessageType.System);
                    _connections.RequestAutoTrimScreener($"integrity both gone ({pair.SecurityName})");
                    _bot.Ui.UpdatePairsTable();
                    _bot.SavePairsTable();
                    break;

                case CarryTradeLegIntegrityLogic.IntegrityAction.CloseLongSurvivor:
                    ExecuteLegHedge(pair, closeLong: true, trigger);
                    break;

                case CarryTradeLegIntegrityLogic.IntegrityAction.CloseShortSurvivor:
                    ExecuteLegHedge(pair, closeLong: false, trigger);
                    break;
            }
        }

        private void ExecuteLegHedge(CarryTradePair pair, bool closeLong, string trigger)
        {
            _connections.EnsureOpenLegTabsConnected(pair);

            bool anySent = false;
            string legLabel = closeLong ? "long" : "short";

            foreach (BotTabSimple tab in SnapshotAllCandidateTabs())
            {
                if (tab == null)
                {
                    continue;
                }

                WireTab(tab);

                foreach (Position pos in FindLivePositionsForPair(tab, pair))
                {
                    bool isLong = pos.Direction == Side.Buy;
                    if (isLong != closeLong)
                    {
                        continue;
                    }

                    try
                    {
                        SubmitCloseOrder(
                            tab,
                            pos,
                            CarryTradeLegIntegrityLogic.HedgeCloseSignal,
                            pos.OpenVolume,
                            forceMarket: false,
                            closingSinceUtc: DateTime.MinValue);
                        anySent = true;
                    }
                    catch (Exception ex)
                    {
                        _bot.SendBotLog(
                            $"⚠️ HEDGE {pair.SecurityName}: ошибка закрытия {legLabel} #{pos.Number} — {ex.Message}",
                            LogMessageType.Error);
                    }
                }
            }

            if (closeLong)
            {
                pair.PosLong = 0;
            }
            else
            {
                pair.PosShort = 0;
            }

            if (!IsLegLive(pair, isLong: true) && !IsLegLive(pair, isLong: false))
            {
                if (!PairHasRecoverableJournalLegs(pair))
                {
                    if (CarryTradeRecoveryCloseLogic.ShouldArchiveOnIntegrityBothGone(
                            pair.UniqueComment,
                            openingInProgress: false,
                            pair.ClosingSinceUtc,
                            pair.LastCloseReason,
                            pair.EntryTime))
                    {
                        _bot.OnPairPositionFullyClosed(pair);
                    }

                    ClearPairOpenState(pair);
                    _connections.RequestAutoTrimScreener($"hedge cleared ({pair.SecurityName})");
                }
            }
            else
            {
                pair.HasOpenPosition = true;
            }

            pair.FundingOpenWindowMissed = true;

            _bot.SendUserLog(
                $"🚨 HEDGE {pair.SecurityName}: одна нога потеряна — закрываем {legLabel} " +
                $"(trigger: {trigger})");
            _bot.SendBotLog(
                $"🚨 HEDGE {pair.SecurityName}: hedge {legLabel} ({trigger})" +
                (anySent ? string.Empty : " — ордер не отправлен, повтор на poll"),
                LogMessageType.Error);

            _bot.Ui.UpdatePairsTable();
            _bot.SavePairsTable();
        }

        private bool CanExecuteLegHedge(CarryTradePair pair, CarryTradeLegIntegrityLogic.IntegrityAction action)
        {
            _connections.EnsureOpenLegTabsConnected(pair);

            bool closeLong = action == CarryTradeLegIntegrityLogic.IntegrityAction.CloseLongSurvivor;
            Side survivorSide = closeLong ? Side.Buy : Side.Sell;

            foreach (BotTabSimple tab in SnapshotAllCandidateTabs())
            {
                if (tab == null || !tab.EventsIsOn)
                {
                    continue;
                }

                foreach (Position pos in FindLivePositionsForPair(tab, pair))
                {
                    if (pos.Direction != survivorSide)
                    {
                        continue;
                    }

                    if (tab.IsConnected && tab.IsReadyToTrade && tab.Connector != null)
                    {
                        return true;
                    }
                }
            }

            string hedgeKey = pair.SecurityName + "|hedge-wait|" + (pair.UniqueComment ?? string.Empty);
            var nowUtc = DateTime.UtcNow;
            if (!_lastLegHedgeAttempt.TryGetValue(hedgeKey, out DateTime last) ||
                (nowUtc - last) >= LegHedgeAttemptThrottle)
            {
                _lastLegHedgeAttempt[hedgeKey] = nowUtc;
                _bot.SendBotLog(
                    $"⏳ HEDGE {pair.SecurityName}: вкладки ещё не готовы (EventsIsOn/Connect/Ready) — отложено",
                    LogMessageType.System);
            }

            return false;
        }

        private bool IsLegLive(CarryTradePair pair, bool isLong)
        {
            Side direction = isLong ? Side.Buy : Side.Sell;
            int expectedNumber = isLong ? pair.PosLong : pair.PosShort;

            foreach (BotTabSimple tab in SnapshotAllCandidateTabs())
            {
                foreach (Position pos in FindLivePositionsForPair(tab, pair))
                {
                    if (pos.Direction == direction)
                    {
                        return true;
                    }

                    if (expectedNumber > 0 && pos.Number == expectedNumber)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private CarryTradeLegIntegrityLogic.PairLegJournalSnapshot BuildLegJournalSnapshot(CarryTradePair pair)
        {
            var snapshot = new CarryTradeLegIntegrityLogic.PairLegJournalSnapshot();

            foreach (BotTabSimple tab in SnapshotAllCandidateTabs())
            {
                if (tab?.PositionsAll == null)
                {
                    continue;
                }

                foreach (Position pos in CarryTradeJournalSnapshot.SnapshotPositions(tab.PositionsAll))
                {
                    if (pos == null || !MatchesPairPosition(pos, pair))
                    {
                        continue;
                    }

                    bool isLong = pos.Direction == Side.Buy;
                    bool botClose = CarryTradeLegIntegrityLogic.IsBotInitiatedClose(pos.SignalTypeClose);

                    if (pos.State == PositionStateType.Closing && botClose)
                    {
                        if (isLong)
                        {
                            snapshot.LongClosingBotInitiated = true;
                        }
                        else
                        {
                            snapshot.ShortClosingBotInitiated = true;
                        }
                    }
                    else if (pos.State == PositionStateType.Done && botClose)
                    {
                        if (isLong)
                        {
                            snapshot.LongDoneBotClosed = true;
                        }
                        else
                        {
                            snapshot.ShortDoneBotClosed = true;
                        }
                    }
                }
            }

            return snapshot;
        }

        private bool PairHasRecoverableJournalLegs(CarryTradePair pair)
        {
            if (pair == null)
            {
                return false;
            }

            foreach (BotTabSimple tab in SnapshotAllCandidateTabs())
            {
                if (tab?.PositionsAll == null)
                {
                    continue;
                }

                foreach (Position pos in CarryTradeJournalSnapshot.SnapshotPositions(tab.PositionsAll))
                {
                    if (pos == null)
                    {
                        continue;
                    }

                    if (!IsRecoverableJournalPosition(pos))
                    {
                        continue;
                    }

                    if (!CarryTradeJournalLegTabPolicy.IsCarryTradeOpenComment(pos.SignalTypeOpen))
                    {
                        continue;
                    }

                    if (CarryTradeJournalLegTabPolicy.MatchesPairLeg(
                            pos.SignalTypeOpen,
                            pos.Number,
                            pair))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool IsRecoverableJournalPosition(Position pos)
        {
            return pos.State == PositionStateType.Open
                || pos.State == PositionStateType.Opening
                || pos.State == PositionStateType.Closing;
        }

        private void LogIntegrityJournalAlive(CarryTradePair pair, string trigger, DateTime nowUtc)
        {
            string key = pair.SecurityName + "|integrity-journal|" + (pair.UniqueComment ?? string.Empty);
            if (_lastLegHedgeAttempt.TryGetValue(key, out DateTime last) &&
                (nowUtc - last) < LegIntegrityPollInterval)
            {
                return;
            }

            _lastLegHedgeAttempt[key] = nowUtc;
            _bot.SendBotLog(
                $"⏸️ {pair.SecurityName}: integrity — journal жив ({trigger}), state не сбрасываем",
                LogMessageType.System);
        }

        private static bool MatchesPairPosition(Position pos, CarryTradePair pair)
        {
            return string.Equals(pos.SignalTypeOpen, pair.UniqueComment, StringComparison.Ordinal) ||
                   (pair.PosLong > 0 && pos.Number == pair.PosLong) ||
                   (pair.PosShort > 0 && pos.Number == pair.PosShort);
        }

        private static List<Position> FindLivePositionsForPair(BotTabSimple tab, CarryTradePair pair)
        {
            return FindOpenPositionsForPair(tab, pair);
        }

        private void SendPositionNotice(Position position, string headerLabel)
        {
            if (_shared.IsDisposed || position == null)
            {
                return;
            }

            try
            {
                var sb = new StringBuilder();
                sb.Append(headerLabel)
                  .Append(", ")
                  .Append(OsLocalization.Trader.Label409)
                  .Append(": ")
                  .Append(_bot.NameStrategyUniq)
                  .Append('\n');

                string exchange = position.ServerName;
                if (string.IsNullOrEmpty(exchange) == false)
                {
                    sb.Append(OsLocalization.Market.Exchange)
                      .Append(": ")
                      .Append(exchange)
                      .Append('\n');
                }

                sb.Append(position.PositionSpecification);

                _bot.SendUserLog(sb.ToString());
            }
            catch
            {
                // уведомление не должно влиять на торговлю
            }
        }

        public void RegisterLiveOpen(CarryTradePair pair, BotTabSimple tLong, BotTabSimple tShort, int posLong, int posShort)
        {
            if (pair == null)
            {
                return;
            }

            pair.PosLong = posLong;
            pair.PosShort = posShort;
            CarryTradeOpeningInProgressLogic.MarkOpeningStarted(pair, DateTime.UtcNow);
        }

        private static bool IsRecoverablePositionState(PositionStateType state)
        {
            return state == PositionStateType.Open
                || state == PositionStateType.Opening
                || state == PositionStateType.Closing;
        }

        public bool HasOpenCarryLegs()
        {
            if (_shared.TradePairs.Any(p => p.HasOpenPosition || p.PosLong > 0 || p.PosShort > 0))
            {
                return true;
            }

            return HasAnyRecoverableCarryLegsOnTabs();
        }

        /// <summary>
        /// Carry-ноги, привязанные к owned/in-flight парам (не unowned sweep).
        /// </summary>
        public bool HasOwnedOpenCarryLegs()
        {
            if (_shared.TradePairs.Any(p =>
                    p != null
                    && (OpenPositionConnectionPolicy.PairHasOpenLegs(p)
                        || CarryTradeOpeningInProgressLogic.IsOpeningInProgress(p))))
            {
                return true;
            }

            List<CarryTradePair> pairsSnapshot;
            lock (_bot.Sync)
            {
                pairsSnapshot = _shared.TradePairs.Where(p => p != null).ToList();
            }

            foreach (BotTabSimple tab in SnapshotAllCandidateTabs())
            {
                if (tab?.PositionsAll == null)
                {
                    continue;
                }

                foreach (Position pos in CarryTradeJournalSnapshot.SnapshotPositions(tab.PositionsAll))
                {
                    if (pos == null || !IsRecoverablePositionState(pos.State))
                    {
                        continue;
                    }

                    if (!CarryTradeSignalComment.IsCarryTradeOpenSignal(pos.SignalTypeOpen))
                    {
                        continue;
                    }

                    if (CarryTradeOrphanSweepLogic.ClassifyPosition(
                            pos.SignalTypeOpen,
                            pos.Number,
                            pairsSnapshot) != CarryTradeOrphanSweepLogic.OrphanSweepDisposition.Sweep)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private bool HasAnyRecoverableCarryLegsOnTabs()
        {
            foreach (BotTabSimple tab in SnapshotAllCandidateTabs())
            {
                if (tab?.PositionsAll == null)
                {
                    continue;
                }

                foreach (Position pos in CarryTradeJournalSnapshot.SnapshotPositions(tab.PositionsAll))
                {
                    if (pos == null || !IsRecoverablePositionState(pos.State))
                    {
                        continue;
                    }

                    if (CarryTradeSignalComment.IsCarryTradeOpenSignal(pos.SignalTypeOpen))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// true, если в journal есть carry-ноги, не привязанные к активной паре (после рестарта процесса).
        /// </summary>
        public bool HasUnownedCarryLegs()
        {
            List<CarryTradePair> pairsSnapshot;
            lock (_bot.Sync)
            {
                pairsSnapshot = _shared.TradePairs.Where(p => p != null).ToList();
            }

            foreach (BotTabSimple tab in SnapshotAllCandidateTabs())
            {
                if (tab?.PositionsAll == null)
                {
                    continue;
                }

                foreach (Position pos in CarryTradeJournalSnapshot.SnapshotPositions(tab.PositionsAll))
                {
                    if (pos == null || !IsRecoverablePositionState(pos.State))
                    {
                        continue;
                    }

                    if (!CarryTradeSignalComment.IsCarryTradeOpenSignal(pos.SignalTypeOpen))
                    {
                        continue;
                    }

                    if (CarryTradeOrphanSweepLogic.IsUnownedCarryLeg(
                            pos.SignalTypeOpen,
                            pos.Number,
                            pairsSnapshot))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// Unowned carry-ноги в journal для конкретной монеты (для per-coin orphan-open guard).
        /// </summary>
        public bool HasUnownedCarryLegsForCoin(string coin)
        {
            if (string.IsNullOrWhiteSpace(coin))
            {
                return false;
            }

            List<CarryTradePair> pairsSnapshot;
            lock (_bot.Sync)
            {
                pairsSnapshot = _shared.TradePairs.Where(p => p != null).ToList();
            }

            foreach (BotTabSimple tab in SnapshotAllCandidateTabs())
            {
                if (tab?.PositionsAll == null)
                {
                    continue;
                }

                foreach (Position pos in CarryTradeJournalSnapshot.SnapshotPositions(tab.PositionsAll))
                {
                    if (pos == null || !IsRecoverablePositionState(pos.State))
                    {
                        continue;
                    }

                    if (!CarryTradeSignalComment.IsCarryTradeOpenSignal(pos.SignalTypeOpen))
                    {
                        continue;
                    }

                    if (!CarryTradeOrphanSweepLogic.IsUnownedCarryLeg(
                            pos.SignalTypeOpen,
                            pos.Number,
                            pairsSnapshot))
                    {
                        continue;
                    }

                    if (CarryTradePositionRecoveryLogic.TryParseCoinFromComment(
                            pos.SignalTypeOpen,
                            out string orphanCoin)
                        && string.Equals(orphanCoin, coin.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// Leftover long+short / flatten-signal на вкладке той же монеты — не UniqueComment, не recovery-пара.
        /// </summary>
        public bool HasEmergencySameExchangeLeftoverForCoin(string coin)
        {
            if (string.IsNullOrWhiteSpace(coin))
            {
                return false;
            }

            foreach (BotTabSimple tab in SnapshotAllCandidateTabs())
            {
                if (!TabMatchesPairCoin(tab, coin))
                {
                    continue;
                }

                if (TabLooksLikeEmergencySameExchange(tab))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// После рестарта OsEngine: подхватить открытые carry-ноги из journal и восстановить CarryTradePair,
        /// чтобы OrphanSweep не закрывал их как сирот.
        /// </summary>
        public int RecoverOpenPositionsFromJournal()
        {
            if (_shared.IsDisposed)
            {
                return 0;
            }

            List<CarryTradePositionRecoveryLogic.RecoveredPairSnapshot> groups = ScanJournalGroups();
            if (groups.Count == 0)
            {
                return 0;
            }

            int recovered = 0;
            var now = DateTime.UtcNow;

            lock (_bot.Sync)
            {
                foreach (CarryTradePositionRecoveryLogic.RecoveredPairSnapshot group in groups)
                {
                    if (TryRecoverGroup(group, now))
                    {
                        recovered++;
                    }
                }

                if (_shared.TradePairs.Any(p => OpenPositionConnectionPolicy.PairHasOpenLegs(p)))
                {
                    _shared.PositionsOpened = true;
                }
            }

            if (recovered > 0)
            {
                _connections.EnsureAllOpenLegTabsConnected();
                WireSignalTabs();
            }

            return recovered;
        }

        private List<CarryTradePositionRecoveryLogic.RecoveredPairSnapshot> ScanJournalGroups()
        {
            var byComment = new Dictionary<string, CarryTradePositionRecoveryLogic.RecoveredPairSnapshot>(StringComparer.Ordinal);
            var tabsByComment = new Dictionary<string, HashSet<BotTabSimple>>(StringComparer.Ordinal);

            foreach (BotTabSimple tab in SnapshotAllCandidateTabs())
            {
                if (tab?.PositionsAll == null)
                {
                    continue;
                }

                int screenerIdx = _connections.TryFindScreenerIndex(tab);

                foreach (Position pos in CarryTradeJournalSnapshot.SnapshotPositions(tab.PositionsAll))
                {
                    if (pos == null || !IsRecoverablePositionState(pos.State))
                    {
                        continue;
                    }

                    if (!CarryTradeSignalComment.IsCarryTradeOpenSignal(pos.SignalTypeOpen))
                    {
                        continue;
                    }

                    if (!byComment.TryGetValue(pos.SignalTypeOpen, out CarryTradePositionRecoveryLogic.RecoveredPairSnapshot group))
                    {
                        if (!CarryTradePositionRecoveryLogic.TryParseCoinFromComment(pos.SignalTypeOpen, out string coin))
                        {
                            continue;
                        }

                        group = new CarryTradePositionRecoveryLogic.RecoveredPairSnapshot
                        {
                            UniqueComment = pos.SignalTypeOpen,
                            Coin = coin
                        };
                        byComment[pos.SignalTypeOpen] = group;
                        tabsByComment[pos.SignalTypeOpen] = new HashSet<BotTabSimple>();
                    }

                    bool isLong = pos.Direction == Side.Buy;
                    if (group.Legs.Any(l => l.PositionNumber == pos.Number && l.IsLong == isLong))
                    {
                        tabsByComment[pos.SignalTypeOpen].Add(tab);
                        continue;
                    }

                    group.Legs.Add(new CarryTradePositionRecoveryLogic.RecoveredLegSnapshot
                    {
                        PositionNumber = pos.Number,
                        ScreenerIdx = screenerIdx,
                        IsLong = isLong,
                        EntryPrice = pos.EntryPrice,
                        OpenVolume = pos.OpenVolume,
                        TimeOpen = pos.TimeOpen
                    });
                    tabsByComment[pos.SignalTypeOpen].Add(tab);
                }
            }

            _recoveryTabsByComment = tabsByComment;
            return byComment.Values.ToList();
        }

        private Dictionary<string, HashSet<BotTabSimple>> _recoveryTabsByComment
            = new Dictionary<string, HashSet<BotTabSimple>>(StringComparer.Ordinal);

        private bool TryRecoverGroup(CarryTradePositionRecoveryLogic.RecoveredPairSnapshot group, DateTime nowUtc)
        {
            if (group == null || group.Legs.Count == 0)
            {
                return false;
            }

            CarryTradePositionRecoveryLogic.RecoveryTargetDisposition disposition =
                CarryTradePositionRecoveryLogic.ClassifyRecoveryTarget(
                    group,
                    _shared.TradePairs,
                    out CarryTradePair ownedPair);

            if (disposition == CarryTradePositionRecoveryLogic.RecoveryTargetDisposition.AlreadyOwned)
            {
                return false;
            }

            CarryTradePair pair = CreateRecoveryPair(group);
            _shared.TradePairs.Add(pair);

            CarryTradePositionRecoveryLogic.ApplyRecoveredSnapshot(pair, group, nowUtc);
            _connections.ApplyScreenerNames(pair);

            if (_recoveryTabsByComment.TryGetValue(group.UniqueComment, out HashSet<BotTabSimple> tabs))
            {
                foreach (BotTabSimple tab in tabs)
                {
                    WireTab(tab);
                }
            }

            string legsText = string.Join(", ", group.Legs.Select(l =>
                $"{(l.IsLong ? "long" : "short")} #{l.PositionNumber}"));
            _bot.SendBotLog(
                $"♻️ Recovery: {group.Coin} orphan comment={group.UniqueComment} ({legsText}) [отдельная recovery-пара]",
                LogMessageType.System);

            return true;
        }

        private CarryTradePair CreateRecoveryPair(CarryTradePositionRecoveryLogic.RecoveredPairSnapshot group)
        {
            int longIdx = -1;
            int shortIdx = -1;

            foreach (CarryTradePositionRecoveryLogic.RecoveredLegSnapshot leg in group.Legs)
            {
                if (leg.ScreenerIdx < 0)
                {
                    continue;
                }

                if (leg.IsLong)
                {
                    longIdx = leg.ScreenerIdx;
                }
                else
                {
                    shortIdx = leg.ScreenerIdx;
                }
            }

            if (longIdx < 0)
            {
                longIdx = shortIdx >= 0 ? shortIdx : 0;
            }

            if (shortIdx < 0)
            {
                shortIdx = longIdx;
            }

            var pair = new CarryTradePair
            {
                SecurityName = group.Coin,
                LongExIdx = longIdx,
                ShortExIdx = shortIdx,
                IsActive = true,
                IsRecoveryOnly = true
            };

            _connections.ApplyScreenerNames(pair);
            return pair;
        }

        private List<BotTabSimple> SnapshotAllCandidateTabs()
        {
            var seen = new HashSet<BotTabSimple>();
            var tabs = new List<BotTabSimple>();

            foreach (var tab in EnumerateSignalTabs())
            {
                if (tab != null && seen.Add(tab))
                {
                    tabs.Add(tab);
                }
            }

            foreach (var tab in _connections.EnumerateAllScreenerTabs())
            {
                if (tab != null && seen.Add(tab))
                {
                    tabs.Add(tab);
                }
            }

            return tabs;
        }

        /// <summary>
        /// Объединение подключённых/привязанных вкладок и всех вкладок скринеров (без дублей).
        /// </summary>
        private IEnumerable<BotTabSimple> EnumerateAllCandidateTabs()
        {
            foreach (var tab in SnapshotAllCandidateTabs())
            {
                yield return tab;
            }
        }

        public bool TryClosePair(CarryTradePair pair, bool paperMode)
        {
            if (pair == null)
            {
                return true;
            }

            if (!pair.HasOpenPosition && pair.PosLong <= 0 && pair.PosShort <= 0)
            {
                return true;
            }

            _connections.EnsureOpenLegTabsConnected(pair);

            // Закрываем по ФАКТИЧЕСКИМ позициям на вкладках, а не по LongExIdx/ShortExIdx из CSV:
            // ноги могли быть переставлены при funding-ориентации, либо индекс указывает на дубликат-вкладку.
            var tabsWithPositions = CollectPairPositionTabs(pair);

            // Fix A: засекаем момент начала закрытия для дедлайна форс-закрытия.
            if (pair.ClosingSinceUtc == DateTime.MinValue)
            {
                pair.ClosingSinceUtc = DateTime.UtcNow;
                CaptureCloseSlippageReference(pair);
            }

            DateTime nowUtc = DateTime.UtcNow;
            bool expectBothLegs = pair.PosLong > 0 && pair.PosShort > 0;

            if (tabsWithPositions.Count == 0)
            {
                // Late-opening race: CloseAtMarket ушёл по одной ноге, вторая ещё не в PositionsAll.
                // Не снимаем ownership сразу — иначе recovery поднимет сироту.
                bool journalLiveEmptyTabs = PairHasRecoverableJournalLegs(pair);
                if (TryHandleExchangeResidualBeforeClear(pair, "close — journal tabs empty"))
                {
                    return false;
                }

                if (CarryTradeRecoveryCloseLogic.ShouldKeepPairOwnershipAfterCloseAttempt(
                        closeOrdersSentOk: true,
                        residualLiveLegsFound: journalLiveEmptyTabs,
                        expectBothLegs: expectBothLegs,
                        closingSinceUtc: pair.ClosingSinceUtc,
                        nowUtc: nowUtc,
                        journalHasRecoverableLegs: journalLiveEmptyTabs))
                {
                    return false;
                }

                // Fix E: paper-режим закрывает «в уме» ТОЛЬКО когда реальных позиций на вкладках нет.
                // Если позиции есть (эмулятор/боевой коннектор) — закрываем их по-настоящему ниже.
                // Ни на одной вкладке нет живых carry-позиций пары — считаем закрытой и чистим «зомби»-состояние,
                // чтобы остановить бесконечные попытки закрытия по устаревшему дедлайну.
                _bot.OnPairPositionFullyClosed(pair);
                ClearPairOpenState(pair);
                ClearCloseWarn(pair);
                pair.ClosingSinceUtc = DateTime.MinValue;
                pair.OrphanAlerted = false;
                return true;
            }

            int disconnectedTabs = 0;
            foreach (var tab in tabsWithPositions.Keys)
            {
                if (tab != null && !tab.IsConnected)
                {
                    disconnectedTabs++;
                }
            }

            bool halfClosed = CarryTradeOrphanForceCloseLogic.IsResidualHalfClosed(
                expectBothLegs, tabsWithPositions.Count);

            if (CarryTradeOrphanForceCloseLogic.ShouldHoldHedgeWhilePeerOffline(
                    expectBothLegs,
                    tabsWithPositions.Count,
                    disconnectedTabs,
                    halfClosed))
            {
                foreach (var tab in tabsWithPositions.Keys)
                {
                    if (tab != null && !tab.IsConnected)
                    {
                        _connections.ForceReconnectTab(tab);
                        _connections.MaybeEscalateOfflineLegServerReconnect(tab, pair.ClosingSinceUtc);
                    }
                }

                WarnCloseSkippedThrottled(pair, null);
                return false;
            }

            // Online deadline: residual half-close — 30s; иначе 3 мин. Offline — внутри CloseTabPositions.
            TimeSpan forceAfter = CarryTradeOrphanForceCloseLogic.ResolveOnlineForceAfter(halfClosed);
            bool forceCloseOnline = (nowUtc - pair.ClosingSinceUtc) >= forceAfter;

            bool allOk = true;
            foreach (var kvp in tabsWithPositions)
            {
                if (!CloseTabPositions(kvp.Key, pair, kvp.Value, forceCloseOnline))
                {
                    allOk = false;
                }
            }

            var residualTabs = CollectPairPositionTabs(pair);
            bool journalLive = PairHasRecoverableJournalLegs(pair);
            bool residualLive = residualTabs.Count > 0 || journalLive;
            if (CarryTradeRecoveryCloseLogic.ShouldKeepPairOwnershipAfterCloseAttempt(
                    closeOrdersSentOk: allOk,
                    residualLiveLegsFound: residualLive,
                    expectBothLegs: expectBothLegs,
                    closingSinceUtc: pair.ClosingSinceUtc,
                    nowUtc: nowUtc,
                    journalHasRecoverableLegs: journalLive))
            {
                return false;
            }

            if (TryHandleExchangeResidualBeforeClear(pair, "close — journal done"))
            {
                return false;
            }

            _bot.OnPairPositionFullyClosed(pair);
            ClearPairOpenState(pair);
            ClearCloseWarn(pair);
            pair.ClosingSinceUtc = DateTime.MinValue;
            pair.OrphanAlerted = false;
            return true;
        }

        private Dictionary<BotTabSimple, List<Position>> CollectPairPositionTabs(CarryTradePair pair)
        {
            var map = new Dictionary<BotTabSimple, List<Position>>();
            var seen = new HashSet<BotTabSimple>();

            // Ищем по всем вкладкам скринеров (а не только подключённым), чтобы найти ногу,
            // даже если её вкладка отключилась — совпадение строго по комментарию/номеру позиции.
            foreach (var tab in SnapshotAllCandidateTabs())
            {
                if (tab == null || !seen.Add(tab))
                {
                    continue;
                }

                var positions = FindOpenPositionsForPair(tab, pair);
                if (positions.Count > 0)
                {
                    map[tab] = positions;
                }
            }

            return map;
        }

        /// <summary>
        /// Перепривязать пропавшую journal-ногу по UniqueComment (Connect batch / tab reload).
        /// </summary>
        public bool TryRebindMissingJournalLegs(CarryTradePair pair)
        {
            if (pair == null || string.IsNullOrWhiteSpace(pair.UniqueComment))
            {
                return false;
            }

            bool rebound = false;
            int beforeLong = pair.PosLong;
            int beforeShort = pair.PosShort;

            foreach (BotTabSimple tab in SnapshotAllCandidateTabs())
            {
                if (tab?.PositionsAll == null)
                {
                    continue;
                }

                foreach (Position pos in CarryTradeJournalSnapshot.SnapshotPositions(tab.PositionsAll))
                {
                    if (pos == null || !IsRecoverableJournalPosition(pos))
                    {
                        continue;
                    }

                    if (!CarryTradeJournalLegTabPolicy.MatchesUniqueComment(
                            pos.SignalTypeOpen,
                            pair.UniqueComment))
                    {
                        continue;
                    }

                    WireTab(tab);
                    bool isLong = pos.Direction == Side.Buy;
                    if (isLong)
                    {
                        if (pair.PosLong != pos.Number)
                        {
                            pair.PosLong = pos.Number;
                            rebound = true;
                        }
                    }
                    else if (pair.PosShort != pos.Number)
                    {
                        pair.PosShort = pos.Number;
                        rebound = true;
                    }

                    pair.HasOpenPosition = true;
                }
            }

            if (rebound && (beforeLong != pair.PosLong || beforeShort != pair.PosShort))
            {
                _bot.SendBotLog(
                    $"♻️ {pair.SecurityName}: rebind journal legs comment={pair.UniqueComment} " +
                    $"(long #{beforeLong}→#{pair.PosLong}, short #{beforeShort}→#{pair.PosShort})",
                    LogMessageType.System);
                _bot.Ui.UpdatePairsTable();
                _bot.SavePairsTable();
            }

            return rebound && (
                (beforeLong <= 0 && pair.PosLong > 0) ||
                (beforeShort <= 0 && pair.PosShort > 0));
        }

        /// <summary>
        /// true = clear заблокирован (есть/был exchange residual, идёт flatten).
        /// </summary>
        private bool TryHandleExchangeResidualBeforeClear(CarryTradePair pair, string context)
        {
            if (pair == null || _bot.UsePaperTrading.ValueBool)
            {
                return false;
            }

            TryGetCoinPortfolioResiduals(pair, out decimal longRes, out decimal shortRes);
            bool hasResidual = longRes > 0m || shortRes > 0m;
            if (!CarryTradeRecoveryCloseLogic.ShouldBlockClearBothGoneForExchangeResidual(hasResidual))
            {
                return false;
            }

            _bot.SendBotLog(
                CarryTradeRecoveryCloseLogic.FormatExchangeResidualBlockAlert(
                    pair.SecurityName,
                    pair.UniqueComment,
                    longRes,
                    shortRes,
                    context),
                LogMessageType.Error);

            if (pair.ClosingSinceUtc == DateTime.MinValue)
            {
                pair.ClosingSinceUtc = DateTime.UtcNow;
            }

            FlattenCoinPortfolioResiduals(pair, longRes, shortRes);
            return true;
        }

        public bool HasMissingSideExchangeResidual(CarryTradePair pair)
        {
            if (pair == null)
            {
                return false;
            }

            TryGetCoinPortfolioResiduals(pair, out decimal longRes, out decimal shortRes);
            return CarryTradeRecoveryCloseLogic.HasMissingSideExchangeResidual(
                pair.PosLong,
                pair.PosShort,
                longRes,
                shortRes);
        }

        public void TryGetCoinPortfolioResiduals(
            CarryTradePair pair,
            out decimal longResidual,
            out decimal shortResidual)
        {
            longResidual = 0m;
            shortResidual = 0m;
            if (pair == null || string.IsNullOrWhiteSpace(pair.SecurityName))
            {
                return;
            }

            foreach (BotTabSimple tab in SnapshotAllCandidateTabs())
            {
                if (!TabMatchesPairCoin(tab, pair.SecurityName))
                {
                    continue;
                }

                if (TryReadTabPortfolioResidual(tab, isLong: true, out decimal longRes))
                {
                    if (longRes > longResidual)
                    {
                        longResidual = longRes;
                    }
                }

                if (TryReadTabPortfolioResidual(tab, isLong: false, out decimal shortRes))
                {
                    if (shortRes > shortResidual)
                    {
                        shortResidual = shortRes;
                    }
                }
            }
        }

        private void FlattenCoinPortfolioResiduals(
            CarryTradePair pair,
            decimal longResidual,
            decimal shortResidual)
        {
            if (pair == null)
            {
                return;
            }

            foreach (BotTabSimple tab in SnapshotAllCandidateTabs())
            {
                if (!TabMatchesPairCoin(tab, pair.SecurityName))
                {
                    continue;
                }

                if (!tab.IsConnected)
                {
                    _connections.ForceReconnectTab(tab);
                    continue;
                }

                if (TryReadTabPortfolioResidual(tab, isLong: true, out decimal longRes) && longRes > 0m)
                {
                    FlattenTabPortfolioExposure(tab, openingDirection: Side.Buy, longRes, pair);
                }

                if (TryReadTabPortfolioResidual(tab, isLong: false, out decimal shortRes) && shortRes > 0m)
                {
                    FlattenTabPortfolioExposure(tab, openingDirection: Side.Sell, shortRes, pair);
                }
            }
        }

        private void FlattenTabPortfolioExposure(
            BotTabSimple tab,
            Side openingDirection,
            decimal volume,
            CarryTradePair pair)
        {
            FlattenExchangeResidualReduceOnly(
                tab,
                residualIsLong: openingDirection == Side.Buy,
                volume,
                CarryTradeResidualFlattenLogic.ExchangeResidualFlattenSignal,
                pair?.SecurityName,
                throttle: true);
        }

        /// <summary>
        /// Закрывает фактический hedge-слот через Close (PositionConditionType.Close → reduceOnly).
        /// Journal + один слот: SubmitCloseOrder limit chase 20 с. Иначе CloseAtMarket.
        /// Не вызывает BuyAtMarket/SellAtMarket: на Bybit hedge это Open-ордер и открывает вторую сторону.
        /// </summary>
        internal void FlattenExchangeResidualReduceOnly(
            BotTabSimple tab,
            bool residualIsLong,
            decimal volume,
            string signalType,
            string coinForLog,
            bool throttle,
            bool emergencyNonCarryOnly = false)
        {
            if (tab == null || volume <= 0m)
            {
                return;
            }

            if (!CarryTradeOrphanForceCloseLogic.CanSubmitCloseOrder(tab.IsConnected))
            {
                _connections.ForceReconnectTab(tab);
                return;
            }

            string coin = string.IsNullOrWhiteSpace(coinForLog) ? "?" : coinForLog.Trim();
            string tabName = tab.Connector?.SecurityName ?? "?";
            string slot = residualIsLong ? "long" : "short";

            if (string.IsNullOrWhiteSpace(signalType))
            {
                signalType = CarryTradeResidualFlattenLogic.ExchangeResidualFlattenSignal;
            }

            TryReadTabPortfolioResidual(tab, isLong: true, out decimal longRes);
            TryReadTabPortfolioResidual(tab, isLong: false, out decimal shortRes);
            List<Position> matchingLong = CollectMatchingResidualJournalPositions(
                tab, residualIsLong: true, skipCarryUniqueComment: emergencyNonCarryOnly);
            List<Position> matchingShort = CollectMatchingResidualJournalPositions(
                tab, residualIsLong: false, skipCarryUniqueComment: emergencyNonCarryOnly);
            bool bothSlots = emergencyNonCarryOnly
                || CarryTradeResidualFlattenLogic.BothSlotsOnSameTab(
                    longRes,
                    shortRes,
                    journalLong: matchingLong.Count > 0,
                    journalShort: matchingShort.Count > 0);
            List<Position> matching = residualIsLong ? matchingLong : matchingShort;
            bool useLimitChase = CarryTradeResidualFlattenLogic.ShouldUseFlattenLimitChase(
                tabConnected: true,
                residualVolume: volume,
                hasMatchingJournalPosition: matching.Count > 0,
                bothSlotsOnSameTab: bothSlots);

            if (throttle && !useLimitChase)
            {
                string key = $"{coin}|{tabName}|residual|{(residualIsLong ? "L" : "S")}";
                DateTime now = DateTime.UtcNow;
                if (_lastForceCloseAttempt.TryGetValue(key, out DateTime last)
                    && (now - last) < CarryTradeOrphanForceCloseLogic.OnlineForceAttemptThrottle)
                {
                    return;
                }

                _lastForceCloseAttempt[key] = now;
            }

            try
            {
                CarryTradeResidualFlattenLogic.ResidualFlattenPlan plan =
                    CarryTradeResidualFlattenLogic.Plan(
                        tabConnected: true,
                        residualVolume: volume,
                        hasMatchingJournalPosition: matching.Count > 0,
                        bothSlotsOnSameTab: bothSlots);

                if (plan.Skip)
                {
                    return;
                }

                decimal remaining = volume;
                for (int i = 0; i < matching.Count; i++)
                {
                    Position pos = matching[i];
                    if (pos == null)
                    {
                        continue;
                    }

                    decimal closeVol = CarryTradeResidualFlattenLogic.ResolveJournalCloseVolume(
                        remaining,
                        pos.OpenVolume);
                    if (closeVol <= 0m)
                    {
                        continue;
                    }

                    if (useLimitChase)
                    {
                        SubmitCloseOrder(
                            tab,
                            pos,
                            signalType,
                            closeVol,
                            forceMarket: false,
                            closingSinceUtc: DateTime.MinValue,
                            chaseTimeoutOverride: CarryTradeResidualFlattenLogic.FlattenLimitChaseTimeout);
                    }
                    else
                    {
                        tab.CloseAtMarket(pos, closeVol, signalType);
                    }

                    remaining = CarryTradeResidualFlattenLogic.RemainingAfterJournalCloses(
                        remaining,
                        closeVol);
                }

                if (CarryTradeResidualFlattenLogic.NeedsSyntheticRemainder(true, remaining))
                {
                    bool sendRemainder = true;
                    if (useLimitChase && throttle)
                    {
                        string remKey = $"{coin}|{tabName}|residual-rem|{(residualIsLong ? "L" : "S")}";
                        DateTime nowRem = DateTime.UtcNow;
                        if (_lastForceCloseAttempt.TryGetValue(remKey, out DateTime lastRem)
                            && (nowRem - lastRem) < CarryTradeOrphanForceCloseLogic.OnlineForceAttemptThrottle)
                        {
                            sendRemainder = false;
                        }
                        else
                        {
                            _lastForceCloseAttempt[remKey] = nowRem;
                        }
                    }

                    if (sendRemainder)
                    {
                        Position synthetic = CreateSyntheticReduceOnlyClosePosition(
                            tab,
                            residualIsLong,
                            remaining);
                        tab.CloseAtMarket(synthetic, remaining, signalType);
                    }
                }

                if (useLimitChase)
                {
                    string logKey = $"{coin}|{tabName}|residual-limit|{slot}";
                    DateTime nowLog = DateTime.UtcNow;
                    if (!_lastForceCloseAttempt.TryGetValue(logKey, out DateTime lastLog)
                        || (nowLog - lastLog) >= CarryTradeOrphanForceCloseLogic.OnlineForceAttemptThrottle)
                    {
                        _lastForceCloseAttempt[logKey] = nowLog;
                        _bot.SendBotLog(
                            $"🧹 {coin}: exchange residual flatten {slot} vol={volume:F4} " +
                            $"on {tabName} ({signalType}, {plan.Reason})",
                            LogMessageType.System);
                    }
                }
                else
                {
                    _bot.SendBotLog(
                        $"🧹 {coin}: exchange residual flatten {slot} vol={volume:F4} " +
                        $"on {tabName} ({signalType}, {plan.Reason})",
                        LogMessageType.Error);
                }
            }
            catch (Exception ex)
            {
                _bot.SendBotLog(
                    $"⚠️ {coin}: residual flatten fail on {tabName}: {ex.Message}",
                    LogMessageType.Error);
            }
        }

        /// <summary>
        /// Аварийный leftover: long+short / flatten-signal на одной вкладке. Market reduceOnly, без recovery-пары.
        /// </summary>
        public void SweepEmergencySameExchangeResiduals()
        {
            if (_shared.IsDisposed || _bot.UsePaperTrading.ValueBool)
            {
                return;
            }

            foreach (BotTabSimple tab in SnapshotAllCandidateTabs())
            {
                if (!TabLooksLikeEmergencySameExchange(tab))
                {
                    continue;
                }

                bool longOk = TryReadTabPortfolioResidual(tab, isLong: true, out decimal longRes);
                bool shortOk = TryReadTabPortfolioResidual(tab, isLong: false, out decimal shortRes);
                CarryTradeEmergencySameExchangeFlattenLogic.EmergencyJournalAction action =
                    CarryTradeEmergencySameExchangeFlattenLogic.ResolveJournalAction(
                        boardReadOk: longOk && shortOk,
                        longBoardResidual: longRes,
                        shortBoardResidual: shortRes,
                        isLiveLeftover: true);

                if (action == CarryTradeEmergencySameExchangeFlattenLogic.EmergencyJournalAction.LocalDeleteJournalGhost)
                {
                    if (!tab.IsConnected)
                    {
                        _connections.ForceReconnectTab(tab);
                        continue;
                    }

                    DeleteEmergencyJournalGhosts(tab);
                    continue;
                }

                if (action != CarryTradeEmergencySameExchangeFlattenLogic.EmergencyJournalAction.ExchangeReduceOnly)
                {
                    if (!CarryTradeOrphanForceCloseLogic.CanSubmitCloseOrder(tab.IsConnected))
                    {
                        _connections.ForceReconnectTab(tab);
                    }

                    continue;
                }

                if (!CarryTradeOrphanForceCloseLogic.CanSubmitCloseOrder(tab.IsConnected))
                {
                    _connections.ForceReconnectTab(tab);
                    continue;
                }

                if (tab.PriceBestAsk <= 0m && tab.PriceBestBid <= 0m)
                {
                    continue;
                }

                FlattenEmergencyTab(tab);
            }
        }

        private void DeleteEmergencyJournalGhosts(BotTabSimple tab)
        {
            if (tab?._journal == null || tab.PositionsAll == null)
            {
                return;
            }

            string coin = tab.Connector?.SecurityName ?? "?";
            string key = $"{coin}|{tab.TabName}|journal-ghost";
            DateTime now = DateTime.UtcNow;
            bool logOnce = true;
            if (_lastForceCloseAttempt.TryGetValue(key, out DateTime last)
                && (now - last) < CarryTradeOrphanForceCloseLogic.OnlineForceAttemptThrottle)
            {
                logOnce = false;
            }
            else
            {
                _lastForceCloseAttempt[key] = now;
            }

            int deleted = 0;
            foreach (Position pos in CarryTradeJournalSnapshot.SnapshotPositions(tab.PositionsAll))
            {
                if (pos == null
                    || CarryTradeSignalComment.IsCarryTradeOpenSignal(pos.SignalTypeOpen)
                    || !CarryTradeResidualFlattenLogic.IsLiveJournalState((int)pos.State))
                {
                    continue;
                }

                tab._journal.DeletePosition(pos);
                deleted++;
            }

            if (logOnce && deleted > 0)
            {
                _bot.SendBotLog(
                    $"🧹 {coin}: journal leftover без PositionsOnBoard — удалено {deleted} фейковых ног, ордер не слали",
                    LogMessageType.System);
            }
        }

        private void DeleteEmergencyJournalGhostsOnSlot(BotTabSimple tab, bool residualIsLong)
        {
            if (tab?._journal == null || tab.PositionsAll == null)
            {
                return;
            }

            foreach (Position pos in CarryTradeJournalSnapshot.SnapshotPositions(tab.PositionsAll))
            {
                if (pos == null
                    || CarryTradeSignalComment.IsCarryTradeOpenSignal(pos.SignalTypeOpen)
                    || !CarryTradeResidualFlattenLogic.IsLiveJournalState((int)pos.State))
                {
                    continue;
                }

                bool isBuy = pos.Direction == Side.Buy;
                if (residualIsLong != isBuy)
                {
                    continue;
                }

                tab._journal.DeletePosition(pos);
            }
        }

        private void FlattenEmergencyTab(BotTabSimple tab)
        {
            string coin = tab?.Connector?.SecurityName ?? "?";
            FlattenEmergencySlot(tab, residualIsLong: true, coin);
            FlattenEmergencySlot(tab, residualIsLong: false, coin);
        }

        private void FlattenEmergencySlot(BotTabSimple tab, bool residualIsLong, string coin)
        {
            TryReadTabPortfolioResidual(tab, residualIsLong, out decimal board);
            if (board <= 0m)
            {
                DeleteEmergencyJournalGhostsOnSlot(tab, residualIsLong);
                return;
            }

            List<Position> matching = CollectMatchingResidualJournalPositions(
                tab, residualIsLong, skipCarryUniqueComment: true);
            decimal journalVol = 0m;
            for (int i = 0; i < matching.Count; i++)
            {
                Position pos = matching[i];
                if (pos != null && pos.OpenVolume > 0m)
                {
                    journalVol += pos.OpenVolume;
                }
            }

            decimal volume = CarryTradeEmergencySameExchangeFlattenLogic.ResolveEmergencyCloseVolume(
                journalVol,
                board,
                hasOwnedCarryLegOnSameSlot: TabHasOwnedCarryOnSlot(tab, residualIsLong));
            if (volume <= 0m)
            {
                return;
            }

            FlattenExchangeResidualReduceOnly(
                tab,
                residualIsLong,
                volume,
                CarryTradeResidualFlattenLogic.ExchangeResidualFlattenSignal,
                coin,
                throttle: true,
                emergencyNonCarryOnly: true);
        }

        private static bool TabLooksLikeEmergencySameExchange(BotTabSimple tab)
        {
            if (tab?.PositionsAll == null)
            {
                return false;
            }

            bool flattenAny = false;
            bool nonCarryBuy = false;
            bool nonCarrySell = false;
            try
            {
                foreach (Position pos in CarryTradeJournalSnapshot.SnapshotPositions(tab.PositionsAll))
                {
                    if (pos == null)
                    {
                        continue;
                    }

                    CarryTradeEmergencySameExchangeFlattenLogic.AccumulateTabFlags(
                        isLive: CarryTradeResidualFlattenLogic.IsLiveJournalState((int)pos.State),
                        isBuy: pos.Direction == Side.Buy,
                        openVolume: pos.OpenVolume,
                        signalTypeOpen: pos.SignalTypeOpen,
                        ref flattenAny,
                        ref nonCarryBuy,
                        ref nonCarrySell);
                }
            }
            catch (InvalidOperationException)
            {
                return false;
            }

            return CarryTradeEmergencySameExchangeFlattenLogic.ShouldEmergencyFlattenTab(
                flattenAny,
                nonCarryBuy,
                nonCarrySell);
        }

        private static bool TabHasOwnedCarryOnSlot(BotTabSimple tab, bool residualIsLong)
        {
            if (tab?.PositionsAll == null)
            {
                return false;
            }

            foreach (Position pos in CarryTradeJournalSnapshot.SnapshotPositions(tab.PositionsAll))
            {
                if (pos == null || !CarryTradeSignalComment.IsCarryTradeOpenSignal(pos.SignalTypeOpen))
                {
                    continue;
                }

                if (CarryTradeResidualFlattenLogic.JournalPositionMatchesResidualSlot(
                        residualIsLong,
                        positionIsBuy: pos.Direction == Side.Buy,
                        openVolume: pos.OpenVolume,
                        stateCode: (int)pos.State))
                {
                    return true;
                }
            }

            return false;
        }

        private static List<Position> CollectMatchingResidualJournalPositions(
            BotTabSimple tab,
            bool residualIsLong,
            bool skipCarryUniqueComment = false)
        {
            var matching = new List<Position>();
            if (tab?.PositionsAll == null)
            {
                return matching;
            }

            foreach (Position pos in CarryTradeJournalSnapshot.SnapshotPositions(tab.PositionsAll))
            {
                if (pos == null)
                {
                    continue;
                }

                if (skipCarryUniqueComment
                    && CarryTradeSignalComment.IsCarryTradeOpenSignal(pos.SignalTypeOpen))
                {
                    continue;
                }

                if (!CarryTradeResidualFlattenLogic.JournalPositionMatchesResidualSlot(
                        residualIsLong,
                        positionIsBuy: pos.Direction == Side.Buy,
                        openVolume: pos.OpenVolume,
                        stateCode: (int)pos.State))
                {
                    continue;
                }

                matching.Add(pos);
            }

            return matching;
        }

        private static Position CreateSyntheticReduceOnlyClosePosition(
            BotTabSimple tab,
            bool residualIsLong,
            decimal volume)
        {
            string securityName = tab.Security?.Name ?? tab.Connector?.SecurityName ?? string.Empty;
            string classCode = tab.Security?.NameClass ?? string.Empty;
            Side direction = residualIsLong ? Side.Buy : Side.Sell;

            var dummyOpen = new Order();
            dummyOpen.SecurityNameCode = securityName;
            dummyOpen.SecurityClassCode = classCode;
            dummyOpen.Side = direction;
            dummyOpen.Volume = volume;
            dummyOpen.State = OrderStateType.Done;
            dummyOpen.TypeOrder = OrderPriceType.Market;
            dummyOpen.PositionConditionType = OrderPositionConditionType.Open;

            var position = new Position();
            position.Direction = direction;
            position.AddNewOpenOrder(dummyOpen);
            position.SecurityName = securityName;
            position.State = PositionStateType.Open;
            return position;
        }

        private bool TabMatchesPairCoin(BotTabSimple tab, string coin)
        {
            if (tab == null || string.IsNullOrWhiteSpace(coin))
            {
                return false;
            }

            string securityName = tab.Security?.Name;
            if (string.IsNullOrWhiteSpace(securityName))
            {
                securityName = tab.Connector?.SecurityName;
            }

            if (string.IsNullOrWhiteSpace(securityName))
            {
                return false;
            }

            string suffixes = _bot.SuffixesToStrip?.ValueString ?? string.Empty;
            return ExchangeSymbolTemplate.SecurityMatchesCoin(
                securityName,
                coin.Trim(),
                example: string.Empty,
                suffixesToStrip: suffixes);
        }

        private static bool TryReadTabPortfolioResidual(BotTabSimple tab, bool isLong, out decimal residual)
        {
            residual = 0m;
            if (tab == null)
            {
                return false;
            }

            string securityName = tab.Security?.Name;
            if (string.IsNullOrWhiteSpace(securityName))
            {
                securityName = tab.Connector?.SecurityName;
            }

            var rows = new List<PortfolioLegBoardRow>();
            if (tab.PositionsOnBoard != null)
            {
                foreach (PositionOnBoard pob in tab.PositionsOnBoard)
                {
                    if (pob == null)
                    {
                        continue;
                    }

                    rows.Add(new PortfolioLegBoardRow
                    {
                        SecurityNameCode = pob.SecurityNameCode ?? string.Empty,
                        ValueCurrent = pob.ValueCurrent
                    });
                }
            }

            if (rows.Count > 0)
            {
                residual = CarryTradeOpeningRollbackLogic.ReadPortfolioResidualVolume(
                    rows, isLong, securityName);
                return true;
            }

            if (tab.Portfolio == null || string.IsNullOrWhiteSpace(securityName))
            {
                return false;
            }

            List<PositionOnBoard> all = tab.Portfolio.GetPositionOnBoard();
            if (all == null || all.Count == 0)
            {
                return false;
            }

            foreach (PositionOnBoard pob in all)
            {
                if (pob == null)
                {
                    continue;
                }

                rows.Add(new PortfolioLegBoardRow
                {
                    SecurityNameCode = pob.SecurityNameCode ?? string.Empty,
                    ValueCurrent = pob.ValueCurrent
                });
            }

            residual = CarryTradeOpeningRollbackLogic.ReadPortfolioResidualVolume(
                rows, isLong, securityName);
            return true;
        }

        private bool CloseTabPositions(BotTabSimple tab, CarryTradePair pair, List<Position> positions, bool forceClose)
        {
            if (positions == null || positions.Count == 0)
            {
                return true;
            }

            if (tab == null)
            {
                WarnCloseSkippedThrottled(pair, null);
                return false;
            }

            bool useForceMarket = forceClose;
            if (!tab.IsConnected)
            {
                // Fix A: инициируем переподключение вкладки ноги (IsConnected=false ← _mySeries не пересоздан).
                _connections.ForceReconnectTab(tab);

                // Fix A (эскалация): одиночный неликвид (напр. tokenized-stock перп) может залипнуть
                // offline, пока биржа в целом «здорова» — поднимаем server-level reconnect как крайнюю меру.
                _connections.MaybeEscalateOfflineLegServerReconnect(tab, pair.ClosingSinceUtc);

                // Fix B: order-канал недоступен, пока вкладка ноги offline — CloseAtMarket только даст
                // «Подключение к торговой площадке отсутствует» и засорит лог каждый poll. НЕ отправляем
                // ордер, ждём reconnect; пользователю — один ORPHAN-алерт для ручной проверки.
                if (CarryTradeOrphanForceCloseLogic.ShouldForceMarketWhileOffline(
                        pair.ClosingSinceUtc,
                        DateTime.UtcNow,
                        CarryTradeOrphanForceCloseLogic.OfflineReconnectGrace))
                {
                    AlertOrphanOnce(pair, tab, positions);
                }

                WarnCloseSkippedThrottled(pair, tab);
                return false;
            }

            if (forceClose && !ShouldAttemptForceClose(pair, tab, tabConnected: true))
            {
                return false;
            }

            bool allOk = true;
            foreach (var pos in positions)
            {
                try
                {
                    if (!SubmitCloseOrder(
                            tab,
                            pos,
                            "CarryTradeClose",
                            pos.OpenVolume,
                            forceMarket: useForceMarket,
                            closingSinceUtc: pair.ClosingSinceUtc))
                    {
                        allOk = false;
                    }
                }
                catch (Exception ex)
                {
                    allOk = false;
                    _bot.SendBotLog(
                        $"⚠️ {pair.SecurityName}: ошибка закрытия #{pos.Number} на {tab.Connector?.SecurityName}: {ex.Message}",
                        LogMessageType.Error);
                }
            }

            return allOk;
        }

        /// <summary>
        /// A1: limit+chase по best bid/ask; market — force (offline ≥8м / online stuck ≥3м) или chase-timeout.
        /// Flatten: journal + один слот — тот же limit с chase 20 с; иначе CloseAtMarket / reduceOnly.
        /// </summary>
        internal bool SubmitCloseOrder(
            BotTabSimple tab,
            Position pos,
            string signalType,
            decimal volume,
            bool forceMarket,
            DateTime closingSinceUtc,
            TimeSpan? chaseTimeoutOverride = null)
        {
            if (tab == null || pos == null || volume <= 0m || pos.OpenVolume <= 0m)
            {
                return true;
            }

            if (volume > pos.OpenVolume)
            {
                volume = pos.OpenVolume;
            }

            string key = BuildCloseOrderKey(tab, pos);
            DateTime now = DateTime.UtcNow;
            if (!_limitCloseSinceUtc.ContainsKey(key))
            {
                _limitCloseSinceUtc[key] = closingSinceUtc != DateTime.MinValue
                    ? closingSinceUtc
                    : now;
            }

            DateTime since = closingSinceUtc != DateTime.MinValue
                ? closingSinceUtc
                : _limitCloseSinceUtc[key];

            TimeSpan chaseTimeout = chaseTimeoutOverride.HasValue
                && chaseTimeoutOverride.Value > TimeSpan.Zero
                    ? chaseTimeoutOverride.Value
                    : TimeSpan.FromSeconds(Math.Max(1, _bot.CloseChaseTimeoutSec.ValueInt));
            bool chaseTimedOut = CarryTradeLimitCloseLogic.IsChaseTimedOut(since, now, chaseTimeout);
            bool useMarket = CarryTradeLimitCloseLogic.ShouldUseMarketClose(
                forceClose: forceMarket,
                chaseTimedOut: chaseTimedOut,
                allowMarketFallback: true);

            if (useMarket)
            {
                string reason = forceMarket
                    ? "force/offline deadline"
                    : $"chase timeout {chaseTimeout.TotalSeconds:F0}s";
                _bot.SendBotLog(
                    CarryTradeLimitCloseLogic.FormatMarketFallbackLog(
                        tab.Connector?.SecurityName ?? pos.SecurityName ?? "?",
                        signalType,
                        reason),
                    LogMessageType.System);
                tab.CloseAtMarket(pos, volume, signalType);
                _lastCloseRepriceUtc[key] = now;
                return true;
            }

            bool isLong = pos.Direction == Side.Buy;
            decimal priceStep = tab.Security?.PriceStep ?? 0m;
            int decimals = tab.Security?.Decimals ?? 0;
            if (!CarryTradeLimitCloseLogic.TryCalculateCloseLimitPrice(
                    isLong,
                    tab.PriceBestBid,
                    tab.PriceBestAsk,
                    _bot.CloseSlippagePct.ValueDecimal,
                    priceStep,
                    decimals,
                    out decimal limitPrice))
            {
                // Нет стакана — ждём следующий poll (не эскалируем в market до chase-timeout).
                return false;
            }

            Order activeClose = FindActiveCloseOrder(pos);
            bool hasActive = activeClose != null;
            decimal activePrice = activeClose?.Price ?? 0m;
            _lastCloseRepriceUtc.TryGetValue(key, out DateTime lastReprice);
            TimeSpan repriceInterval = TimeSpan.FromSeconds(
                Math.Max(1, _bot.CloseRepriceIntervalSec.ValueInt));

            if (!CarryTradeLimitCloseLogic.ShouldRepriceClose(
                    hasActive,
                    activePrice,
                    limitPrice,
                    priceStep,
                    lastReprice,
                    now,
                    repriceInterval))
            {
                // Активный лимит ждёт fill — это не ошибка закрытия.
                return hasActive;
            }

            tab.CloseAtLimit(pos, limitPrice, volume, signalType);
            _lastCloseRepriceUtc[key] = now;
            _bot.SendBotLog(
                CarryTradeLimitCloseLogic.FormatLimitCloseLog(
                    tab.Connector?.SecurityName ?? pos.SecurityName ?? "?",
                    signalType,
                    volume,
                    limitPrice,
                    isReprice: hasActive),
                LogMessageType.Trade);
            return true;
        }

        private static string BuildCloseOrderKey(BotTabSimple tab, Position pos)
        {
            string tabName = tab?.TabName ?? "?";
            return $"{tabName}|{pos.Number}";
        }

        private static Order FindActiveCloseOrder(Position pos)
        {
            if (pos?.CloseOrders == null || pos.CloseOrders.Count == 0)
            {
                return null;
            }

            for (int i = pos.CloseOrders.Count - 1; i >= 0; i--)
            {
                Order order = pos.CloseOrders[i];
                if (order != null && CarryTradeLimitCloseLogic.IsActiveCloseOrderState((int)order.State))
                {
                    return order;
                }
            }

            return null;
        }

        private bool ShouldAttemptForceClose(CarryTradePair pair, BotTabSimple tab, bool tabConnected)
        {
            string security = tab?.Connector?.SecurityName ?? pair.SecurityName;
            string key = $"{pair.SecurityName}|{security}";
            var now = DateTime.UtcNow;
            TimeSpan throttle = CarryTradeOrphanForceCloseLogic.ForceAttemptThrottle(tabConnected);

            if (_lastForceCloseAttempt.TryGetValue(key, out var last) && (now - last) < throttle)
            {
                return false;
            }

            _lastForceCloseAttempt[key] = now;
            return true;
        }

        private void AlertOrphanOnce(CarryTradePair pair, BotTabSimple tab, List<Position> positions)
        {
            if (pair.OrphanAlerted)
            {
                return;
            }

            pair.OrphanAlerted = true;
            string security = tab?.Connector?.SecurityName ?? pair.SecurityName;
            string numbers = string.Join(", ", positions.Select(p => "#" + p.Number));
            double waitMin = CarryTradeOrphanForceCloseLogic.OfflineReconnectGrace.TotalMinutes;
            _bot.SendUserLog(
                $"🛑 ORPHAN {pair.SecurityName}: нога {security} offline ≥{waitMin:F0} мин " +
                $"({numbers}). Order-канал недоступен — бот переподключает и закроет автоматически " +
                $"после reconnect; проверьте позицию вручную.");
            _bot.SendBotLog(
                $"🛑 ORPHAN {pair.SecurityName}: нога {security} ({numbers}) offline ≥{waitMin:F0}м — " +
                $"close отложен до reconnect (order-канал недоступен, market не отправляем)",
                LogMessageType.Error);
        }

        /// <summary>
        /// Fix D: периодический сканер сирот. Закрывает carry-позиции на любой вкладке скринера,
        /// которые не принадлежат ни одной активной паре (остались после reload/очистки состояния).
        /// </summary>
        public void SweepOrphans()
        {
            if (_shared.IsDisposed)
            {
                return;
            }

            var now = DateTime.UtcNow;
            if (_lastOrphanSweepUtc != DateTime.MinValue && (now - _lastOrphanSweepUtc) < OrphanSweepInterval)
            {
                return;
            }

            _lastOrphanSweepUtc = now;
            PruneThrottleMaps(now);

            List<CarryTradePair> pairsSnapshot;
            lock (_bot.Sync)
            {
                pairsSnapshot = _shared.TradePairs.Where(p => p != null).ToList();
            }

            // WAL/OKX: сначала вернуть пропавшую journal-ногу на recovery-пару.
            foreach (CarryTradePair pair in pairsSnapshot)
            {
                if (pair != null && pair.IsRecoveryOnly)
                {
                    TryRebindMissingJournalLegs(pair);
                }
            }

            bool deferRecovery = false;

            foreach (var tab in SnapshotAllCandidateTabs())
            {
                if (tab?.PositionsAll == null)
                {
                    continue;
                }

                foreach (var pos in CarryTradeJournalSnapshot.SnapshotPositions(tab.PositionsAll))
                {
                    if (pos == null)
                    {
                        continue;
                    }

                    if (pos.State != PositionStateType.Open && pos.State != PositionStateType.Opening)
                    {
                        continue;
                    }

                    if (!CarryTradeSignalComment.IsCarryTradeOpenSignal(pos.SignalTypeOpen))
                    {
                        continue;
                    }

                    switch (CarryTradeOrphanSweepLogic.ClassifyPosition(
                                pos.SignalTypeOpen,
                                pos.Number,
                                pairsSnapshot))
                    {
                        case CarryTradeOrphanSweepLogic.OrphanSweepDisposition.SkipOwned:
                            continue;
                        case CarryTradeOrphanSweepLogic.OrphanSweepDisposition.DeferRecovery:
                            deferRecovery = true;
                            continue;
                        default:
                            CloseOrphanPosition(tab, pos, pairsSnapshot);
                            break;
                    }
                }
            }

            if (deferRecovery)
            {
                int recovered = RecoverOpenPositionsFromJournal();
                if (recovered > 0)
                {
                    _bot.SendBotLog(
                        $"♻️ Orphan sweep: восстановлено {recovered} пар из journal (вместо закрытия)",
                        LogMessageType.System);
                }
            }
        }

        private void CloseOrphanPosition(BotTabSimple tab, Position pos, IReadOnlyCollection<CarryTradePair> pairsSnapshot)
        {
            if (!CarryTradeOrphanSweepLogic.ShouldSweepCarryLeg(
                    pos.SignalTypeOpen,
                    pos.Number,
                    pairsSnapshot))
            {
                return;
            }

            CloseOrphanPosition(tab, pos);
        }

        private void CloseOrphanPosition(BotTabSimple tab, Position pos)
        {
            string security = tab?.Connector?.SecurityName ?? "?";
            string key = $"{security}|{pos.Number}";
            var now = DateTime.UtcNow;
            bool connected = tab != null && tab.IsConnected;
            TimeSpan throttle = CarryTradeOrphanForceCloseLogic.ForceAttemptThrottle(connected);

            if (_lastOrphanSweepClose.TryGetValue(key, out var last) && (now - last) < throttle)
            {
                return;
            }

            if (!connected)
            {
                _connections.ForceReconnectTab(tab);
                if (!_orphanSweepFirstSeenUtc.ContainsKey(key))
                {
                    _orphanSweepFirstSeenUtc[key] = now;
                }

                // Offline: не шлём market сразу — ждём reconnect grace.
                if (!CarryTradeOrphanForceCloseLogic.ShouldForceMarketWhileOffline(
                        _orphanSweepFirstSeenUtc[key],
                        now,
                        CarryTradeOrphanForceCloseLogic.OfflineReconnectGrace))
                {
                    return;
                }
            }
            else
            {
                _orphanSweepFirstSeenUtc.Remove(key);
            }

            _lastOrphanSweepClose[key] = now;

            try
            {
                DateTime since = connected
                    ? now
                    : (_orphanSweepFirstSeenUtc.TryGetValue(key, out DateTime first) ? first : now);
                SubmitCloseOrder(
                    tab,
                    pos,
                    "CarryTradeOrphanSweep",
                    pos.OpenVolume,
                    forceMarket: !connected,
                    closingSinceUtc: since);
                _bot.SendUserLog(
                    $"🧹 Сирота закрыта: {security} #{pos.Number} ({pos.Direction}) — нет активной пары.");
                _bot.SendBotLog(
                    $"🧹 Orphan sweep: закрытие {security} #{pos.Number} (comment={pos.SignalTypeOpen})",
                    LogMessageType.System);
                _orphanSweepFirstSeenUtc.Remove(key);
            }
            catch (Exception ex)
            {
                _bot.SendBotLog(
                    $"⚠️ Orphan sweep: не удалось закрыть {security} #{pos.Number}: {ex.Message}",
                    LogMessageType.Error);
            }
        }

        /// <summary>
        /// Удаляет устаревшие записи троттл-словарей. Ключи `_lastOrphanSweepClose`/`_lastForceCloseAttempt`
        /// привязаны к номерам позиций/биржам и иначе накапливались бы бесконечно за длинную сессию 24/7.
        /// </summary>
        private void PruneThrottleMaps(DateTime now)
        {
            PruneOlderThan(_lastForceCloseAttempt, now, ThrottleMapRetention);
            PruneOlderThan(_lastOrphanSweepClose, now, ThrottleMapRetention);
            PruneOlderThan(_orphanSweepFirstSeenUtc, now, OrphanFirstSeenRetention);
            PruneOlderThan(_lastCloseWarn, now, ThrottleMapRetention);
            PruneOlderThan(_lastLegHedgeAttempt, now, ThrottleMapRetention);
            PruneOlderThan(_lastCloseRepriceUtc, now, ThrottleMapRetention);
            PruneOlderThan(_limitCloseSinceUtc, now, ThrottleMapRetention);
        }

        private static void PruneOlderThan(Dictionary<string, DateTime> map, DateTime now, TimeSpan retention)
        {
            if (map.Count == 0)
            {
                return;
            }

            foreach (var key in map.Where(kv => (now - kv.Value) > retention).Select(kv => kv.Key).ToList())
            {
                map.Remove(key);
            }
        }

        private void WarnCloseSkippedThrottled(CarryTradePair pair, BotTabSimple tab)
        {
            string security = tab?.Connector?.SecurityName ?? pair.SecurityName;
            string key = $"{pair.SecurityName}|{security}";
            var now = DateTime.UtcNow;

            if (_lastCloseWarn.TryGetValue(key, out var last) && (now - last) < CloseWarnThrottle)
            {
                return;
            }

            _lastCloseWarn[key] = now;
            _bot.SendBotLog(
                $"⚠️ {pair.SecurityName}: закрытие отложено — {security} переподключается, повтор автоматически",
                LogMessageType.System);
        }

        private void ClearCloseWarn(CarryTradePair pair)
        {
            if (pair == null)
            {
                return;
            }

            var prefix = pair.SecurityName + "|";
            foreach (var key in _lastCloseWarn.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
            {
                _lastCloseWarn.Remove(key);
            }
        }

        private static List<Position> FindOpenPositionsForPair(BotTabSimple tab, CarryTradePair pair)
        {
            var result = new List<Position>();
            if (tab?.PositionsAll == null)
            {
                return result;
            }

            foreach (var pos in CarryTradeJournalSnapshot.SnapshotPositions(tab.PositionsAll))
            {
                if (pos == null)
                {
                    continue;
                }

                if (pos.State != PositionStateType.Open &&
                    pos.State != PositionStateType.Opening &&
                    pos.State != PositionStateType.Closing)
                {
                    continue;
                }

                bool match = MatchesPairPosition(pos, pair);

                if (match)
                {
                    result.Add(pos);
                }
            }

            return result
                .GroupBy(p => p.Number)
                .Select(g => g.First())
                .ToList();
        }

        private void OnPositionOpeningFail(Position position)
        {
            if (position == null || _shared.IsDisposed || _bot.UsePaperTrading.ValueBool)
            {
                return;
            }

            lock (_bot.Sync)
            {
                CarryTradePair pair = FindPairForPosition(position);
                if (pair == null)
                {
                    return;
                }

                bool failedLong = position.Number == pair.PosLong;
                bool failedShort = position.Number == pair.PosShort;

                if (!failedLong && !failedShort)
                {
                    failedLong = position.Direction == Side.Buy;
                    failedShort = !failedLong;
                }

                if (failedLong)
                {
                    TryRollbackLeg(pair, isLongLeg: false);
                }
                else if (failedShort)
                {
                    TryRollbackLeg(pair, isLongLeg: true);
                }

                ClearPairOpenState(pair);
                _connections.RequestAutoTrimScreener($"opening fail cleared ({pair.SecurityName})");

                // Блокируем повторный вход по этой монете: cooldown + при превышении лимита фейлов —
                // пропуск окна. Иначе пара «без ног» снова открывается на следующем poll (шторм сирот).
                CarryTradeReentryGuard.RegisterFail(pair, DateTime.UtcNow);

                string exchangeReason = TryGetOpeningFailReason(position);
                if (!string.IsNullOrWhiteSpace(exchangeReason))
                {
                    _bot.SendBotLog(
                        $"❌ {pair.SecurityName}: отказ биржи ({position.SecurityName}): {exchangeReason}",
                        LogMessageType.Error);
                }

                MaybeRegisterAgreementBlock(pair, position, failedLong, exchangeReason);

                _bot.SendBotLog(
                    $"↩️ {pair.SecurityName}: OpeningFail #{position.Number} — откат противоположной ноги " +
                    $"(фейлов {pair.OpenFailCount}/{CarryTradeReentryGuard.MaxFailsPerSettlement}" +
                    $"{(pair.FundingOpenWindowMissed ? ", окно пропущено" : string.Empty)})",
                    LogMessageType.System);
                _bot.Ui.UpdatePairsTable();
                _bot.SavePairsTable();
            }
        }

        /// <summary>
        /// Bybit 110126 / «sign the required agreement»: блоклист ноги exchange×coin на 24ч,
        /// чтобы не жечь short-ногу откатами каждый poll/settlement.
        /// </summary>
        private void MaybeRegisterAgreementBlock(
            CarryTradePair pair,
            Position position,
            bool failedLong,
            string exchangeReason)
        {
            if (!CarryTradeExchangeLegBlockLogic.IsAgreementRequiredReject(exchangeReason))
            {
                return;
            }

            int exIdx = failedLong ? pair.LongExIdx : pair.ShortExIdx;
            string exchangeId = _bot.ResolveExchangeIdByScreenerIndex(exIdx);

            if (!CarryTradePairCoinGuard.TryGetCoin(pair, out string coin))
            {
                coin = pair.SecurityName ?? string.Empty;
            }

            DateTime nowUtc = DateTime.UtcNow;
            CarryTradeExchangeLegBlockLogic.RegisterAgreementBlock(
                _shared.ExchangeLegBlockedUntilUtc,
                _shared.ExchangeLegBlockReason,
                exchangeId,
                coin,
                exchangeReason,
                nowUtc);

            _bot.SendBotLog(
                $"🚫 {coin}@{CarryTradeExchangeLegBlockLogic.NormalizeExchangeId(exchangeId)}: " +
                $"блоклист {CarryTradeExchangeLegBlockLogic.AgreementBlockDuration.TotalHours:F0}ч — {exchangeReason}",
                LogMessageType.Error);
        }

        private static string TryGetOpeningFailReason(Position position)
        {
            if (position == null)
            {
                return string.Empty;
            }

            if (position.OpenOrders != null)
            {
                for (int i = 0; i < position.OpenOrders.Count; i++)
                {
                    Order order = position.OpenOrders[i];
                    if (order == null || order.State != OrderStateType.Fail)
                    {
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(order.Comment))
                    {
                        return order.Comment.Trim();
                    }
                }
            }

            // На некоторых путях Fail приходит без OpenOrders, но Comment уже на Position.
            if (!string.IsNullOrWhiteSpace(position.Comment))
            {
                return position.Comment.Trim();
            }

            return string.Empty;
        }

        private CarryTradePair FindPairForPosition(Position position)
        {
            if (!string.IsNullOrEmpty(position.SignalTypeOpen))
            {
                var byComment = _shared.TradePairs.FirstOrDefault(p =>
                    string.Equals(p.UniqueComment, position.SignalTypeOpen, StringComparison.Ordinal));
                if (byComment != null)
                {
                    return byComment;
                }
            }

            return _shared.TradePairs.FirstOrDefault(p =>
                p.PosLong == position.Number || p.PosShort == position.Number);
        }

        private void TryRollbackLeg(CarryTradePair pair, bool isLongLeg)
        {
            var tab = _connections.ResolveLegTab(pair, isLongLeg);

            if (tab == null)
            {
                return;
            }

            foreach (var pos in FindRollbackCandidates(tab, pair))
            {
                try
                {
                    SubmitCloseOrder(
                        tab,
                        pos,
                        "CarryTradeRollback",
                        pos.OpenVolume,
                        forceMarket: false,
                        closingSinceUtc: pair.OpenRollbackAttemptedUtc != DateTime.MinValue
                            ? pair.OpenRollbackAttemptedUtc
                            : DateTime.UtcNow);
                }
                catch (Exception ex)
                {
                    _bot.SendBotLog(
                        $"⚠️ {pair.SecurityName}: не удалось откатить #{pos.Number} — {ex.Message}",
                        LogMessageType.Error);
                }
            }
        }

        private static IEnumerable<Position> FindRollbackCandidates(BotTabSimple tab, CarryTradePair pair)
        {
            if (tab?.PositionsAll == null)
            {
                yield break;
            }

            foreach (var pos in CarryTradeJournalSnapshot.SnapshotPositions(tab.PositionsAll))
            {
                if (pos == null)
                {
                    continue;
                }

                if (pos.State != PositionStateType.Open && pos.State != PositionStateType.Opening)
                {
                    continue;
                }

                if (string.Equals(pos.SignalTypeOpen, pair.UniqueComment, StringComparison.Ordinal) ||
                    pos.Number == pair.PosLong ||
                    pos.Number == pair.PosShort)
                {
                    yield return pos;
                }
            }
        }

        private static void ClearPairOpenState(CarryTradePair pair)
        {
            CarryTradeOpeningInProgressLogic.ClearOpeningState(pair);
        }

        private IEnumerable<BotTabSimple> EnumerateSignalTabs()
        {
            foreach (var tab in _shared.ConnectedTabs)
            {
                if (tab != null)
                {
                    yield return tab;
                }
            }

            foreach (var pair in _shared.TradePairs.Where(p => p.IsActive))
            {
                _connections.ResolvePairTabs(pair, out BotTabSimple tLong, out BotTabSimple tShort);
                if (tLong != null)
                {
                    yield return tLong;
                }

                if (tShort != null)
                {
                    yield return tShort;
                }
            }
        }
    }
}
