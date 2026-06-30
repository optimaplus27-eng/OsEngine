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

        // Fix A: после этого времени застрявшего закрытия включается форс-закрытие (CloseAtMarket вне зависимости от IsConnected) + ORPHAN-алерт.
        private static readonly TimeSpan ForceCloseAfter = TimeSpan.FromMinutes(3);

        // Fix A: троттлинг повторных форс-попыток, чтобы не плодить рыночные ордера каждые 10 сек.
        private static readonly TimeSpan ForceCloseAttemptThrottle = TimeSpan.FromSeconds(30);

        // Fix D: периодичность сканера сирот.
        private static readonly TimeSpan OrphanSweepInterval = TimeSpan.FromSeconds(60);

        // Срок хранения записей троттл-словарей (ключи по номеру позиции/бирже) — защита от роста за долгую сессию.
        private static readonly TimeSpan ThrottleMapRetention = TimeSpan.FromMinutes(10);

        private readonly FundingSignalCarryTradeBot _bot;
        private readonly FundingSignalBotSharedState _shared;
        private readonly FundingSignalConnectionManager _connections;
        private readonly HashSet<BotTabSimple> _wiredTabs = new HashSet<BotTabSimple>();
        private readonly Dictionary<string, DateTime> _lastCloseWarn = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DateTime> _lastForceCloseAttempt = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DateTime> _lastOrphanSweepClose = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private DateTime _lastOrphanSweepUtc = DateTime.MinValue;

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

            pair.HasOpenPosition = true;
            pair.PosLong = posLong;
            pair.PosShort = posShort;
        }

        public bool HasOpenCarryLegs()
        {
            if (_shared.TradePairs.Any(p => p.HasOpenPosition || p.PosLong > 0 || p.PosShort > 0))
            {
                return true;
            }

            // Fix C: сканируем ВСЕ вкладки скринеров (а не только подключённые/активные пары),
            // чтобы «осиротевшая» нога на отключённой вкладке не становилась невидимой и не разблокировала reload.
            foreach (var tab in EnumerateAllCandidateTabs())
            {
                if (tab?.PositionsAll == null)
                {
                    continue;
                }

                foreach (var pos in tab.PositionsAll)
                {
                    if (pos == null)
                    {
                        continue;
                    }

                    if (pos.State != PositionStateType.Open && pos.State != PositionStateType.Opening)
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
        /// Объединение подключённых/привязанных вкладок и всех вкладок скринеров (без дублей).
        /// </summary>
        private IEnumerable<BotTabSimple> EnumerateAllCandidateTabs()
        {
            var seen = new HashSet<BotTabSimple>();

            foreach (var tab in EnumerateSignalTabs())
            {
                if (tab != null && seen.Add(tab))
                {
                    yield return tab;
                }
            }

            foreach (var tab in _connections.EnumerateAllScreenerTabs())
            {
                if (tab != null && seen.Add(tab))
                {
                    yield return tab;
                }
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

            if (tabsWithPositions.Count == 0)
            {
                // Fix E: paper-режим закрывает «в уме» ТОЛЬКО когда реальных позиций на вкладках нет.
                // Если позиции есть (эмулятор/боевой коннектор) — закрываем их по-настоящему ниже.
                // Ни на одной вкладке нет живых carry-позиций пары — считаем закрытой и чистим «зомби»-состояние,
                // чтобы остановить бесконечные попытки закрытия по устаревшему дедлайну.
                ClearPairOpenState(pair);
                ClearCloseWarn(pair);
                pair.ClosingSinceUtc = DateTime.MinValue;
                pair.OrphanAlerted = false;
                return true;
            }

            // Fix A: засекаем момент начала закрытия для дедлайна форс-закрытия.
            if (pair.ClosingSinceUtc == DateTime.MinValue)
            {
                pair.ClosingSinceUtc = DateTime.UtcNow;
            }

            bool forceClose = (DateTime.UtcNow - pair.ClosingSinceUtc) >= ForceCloseAfter;

            bool allOk = true;
            foreach (var kvp in tabsWithPositions)
            {
                if (!CloseTabPositions(kvp.Key, pair, kvp.Value, forceClose))
                {
                    allOk = false;
                }
            }

            if (allOk)
            {
                ClearPairOpenState(pair);
                ClearCloseWarn(pair);
                pair.ClosingSinceUtc = DateTime.MinValue;
                pair.OrphanAlerted = false;
                return true;
            }

            return false;
        }

        private Dictionary<BotTabSimple, List<Position>> CollectPairPositionTabs(CarryTradePair pair)
        {
            var map = new Dictionary<BotTabSimple, List<Position>>();
            var seen = new HashSet<BotTabSimple>();

            // Ищем по всем вкладкам скринеров (а не только подключённым), чтобы найти ногу,
            // даже если её вкладка отключилась — совпадение строго по комментарию/номеру позиции.
            foreach (var tab in EnumerateAllCandidateTabs())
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

            if (!tab.IsConnected)
            {
                // Fix A: инициируем переподключение вкладки ноги (IsConnected=false ← _mySeries не пересоздан).
                _connections.ForceReconnectTab(tab);

                if (!forceClose)
                {
                    WarnCloseSkippedThrottled(pair, tab);
                    return false;
                }

                // Дедлайн истёк: пытаемся закрыть рыночным ордером несмотря на статус, с троттлингом и алертом.
                if (!ShouldAttemptForceClose(pair, tab))
                {
                    return false;
                }

                AlertOrphanOnce(pair, tab, positions);
            }

            bool allOk = true;
            foreach (var pos in positions)
            {
                try
                {
                    tab.CloseAtMarket(pos, pos.OpenVolume, "CarryTradeClose");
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

        private bool ShouldAttemptForceClose(CarryTradePair pair, BotTabSimple tab)
        {
            string security = tab?.Connector?.SecurityName ?? pair.SecurityName;
            string key = $"{pair.SecurityName}|{security}";
            var now = DateTime.UtcNow;

            if (_lastForceCloseAttempt.TryGetValue(key, out var last) && (now - last) < ForceCloseAttemptThrottle)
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
            _bot.SendUserLog(
                $"🛑 ORPHAN {pair.SecurityName}: нога {security} не закрывается ≥{ForceCloseAfter.TotalMinutes:F0} мин " +
                $"({numbers}). Форс-закрытие по рынку; проверьте позицию вручную.");
            _bot.SendBotLog(
                $"🛑 ORPHAN {pair.SecurityName}: форс-закрытие ноги {security} ({numbers}) — IsConnected=false, дедлайн истёк",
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

            var ownedComments = new HashSet<string>(StringComparer.Ordinal);
            var ownedNumbers = new HashSet<int>();
            lock (_bot.Sync)
            {
                foreach (var p in _shared.TradePairs)
                {
                    if (!string.IsNullOrEmpty(p.UniqueComment))
                    {
                        ownedComments.Add(p.UniqueComment);
                    }

                    if (p.PosLong > 0)
                    {
                        ownedNumbers.Add(p.PosLong);
                    }

                    if (p.PosShort > 0)
                    {
                        ownedNumbers.Add(p.PosShort);
                    }
                }
            }

            foreach (var tab in EnumerateAllCandidateTabs())
            {
                if (tab?.PositionsAll == null)
                {
                    continue;
                }

                foreach (var pos in tab.PositionsAll.ToList())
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

                    // Принадлежит активной паре — её закрывает обычный funding-цикл, не трогаем.
                    if (ownedComments.Contains(pos.SignalTypeOpen) || ownedNumbers.Contains(pos.Number))
                    {
                        continue;
                    }

                    CloseOrphanPosition(tab, pos);
                }
            }
        }

        private void CloseOrphanPosition(BotTabSimple tab, Position pos)
        {
            string security = tab?.Connector?.SecurityName ?? "?";
            string key = $"{security}|{pos.Number}";
            var now = DateTime.UtcNow;

            if (_lastOrphanSweepClose.TryGetValue(key, out var last) && (now - last) < ForceCloseAttemptThrottle)
            {
                return;
            }

            _lastOrphanSweepClose[key] = now;

            if (!tab.IsConnected)
            {
                _connections.ForceReconnectTab(tab);
            }

            try
            {
                tab.CloseAtMarket(pos, pos.OpenVolume, "CarryTradeOrphanSweep");
                _bot.SendUserLog(
                    $"🧹 Сирота закрыта: {security} #{pos.Number} ({pos.Direction}) — нет активной пары.");
                _bot.SendBotLog(
                    $"🧹 Orphan sweep: закрытие {security} #{pos.Number} (comment={pos.SignalTypeOpen})",
                    LogMessageType.System);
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
            PruneOlderThan(_lastCloseWarn, now, ThrottleMapRetention);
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

            foreach (var pos in tab.PositionsAll)
            {
                if (pos == null || pos.State != PositionStateType.Open)
                {
                    continue;
                }

                bool match =
                    string.Equals(pos.SignalTypeOpen, pair.UniqueComment, StringComparison.Ordinal) ||
                    (pair.PosLong > 0 && pos.Number == pair.PosLong) ||
                    (pair.PosShort > 0 && pos.Number == pair.PosShort);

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

                // Блокируем повторный вход по этой монете: cooldown + при превышении лимита фейлов —
                // пропуск окна. Иначе пара «без ног» снова открывается на следующем poll (шторм сирот).
                CarryTradeReentryGuard.RegisterFail(pair, DateTime.UtcNow);

                _bot.SendBotLog(
                    $"↩️ {pair.SecurityName}: OpeningFail #{position.Number} — откат противоположной ноги " +
                    $"(фейлов {pair.OpenFailCount}/{CarryTradeReentryGuard.MaxFailsPerSettlement}" +
                    $"{(pair.FundingOpenWindowMissed ? ", окно пропущено" : string.Empty)})",
                    LogMessageType.System);
                _bot.Ui.UpdatePairsTable();
                _bot.SavePairsTable();
            }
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
            var tab = isLongLeg
                ? _connections.GetTabOrFind(pair.LongExIdx, pair.SecurityName)
                : _connections.GetTabOrFind(pair.ShortExIdx, pair.SecurityName);

            if (tab == null)
            {
                return;
            }

            foreach (var pos in FindRollbackCandidates(tab, pair))
            {
                try
                {
                    tab.CloseAtMarket(pos, pos.OpenVolume, "CarryTradeRollback");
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

            foreach (var pos in tab.PositionsAll)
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
            pair.HasOpenPosition = false;
            pair.PosLong = 0;
            pair.PosShort = 0;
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
                var tLong = _connections.GetTabOrFind(pair.LongExIdx, pair.SecurityName);
                var tShort = _connections.GetTabOrFind(pair.ShortExIdx, pair.SecurityName);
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
