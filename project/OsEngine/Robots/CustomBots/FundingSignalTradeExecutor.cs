using System;
using System.Collections.Generic;
using System.Linq;
using OsEngine.Entity;
using OsEngine.Logging;
using OsEngine.OsTrader.Panels.Tab;
using OsEngine.Robots.Arbitrage.FundingSignals;

namespace OsEngine.Robots.Arbitrage
{
    /// <summary>
    /// Открытие/закрытие позиций и расчёт PnL executor (отдельно от scanner FundingPnlCalculator).
    /// </summary>
    internal sealed class FundingSignalTradeExecutor
    {
        private const int MinConnections = 2;
        private static readonly TimeSpan LegNotReadyLogThrottle = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan PortfolioJournalMismatchLogThrottle = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan OiEntrySkipLogThrottle = TimeSpan.FromMinutes(30);
        private static readonly TimeSpan BasisShadowLogThrottle = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan ThrottleMapRetention = TimeSpan.FromHours(6);

        private readonly FundingSignalCarryTradeBot _bot;
        private readonly FundingSignalBotSharedState _shared;
        private readonly FundingSignalConnectionManager _connections;
        private readonly FundingSignalPositionLifecycle _lifecycle;
        private readonly object _oiEntrySkipLogSync = new object();
        private readonly object _basisShadowLogSync = new object();
        private readonly Dictionary<string, DateTime> _lastLegNotReadyLog =
            new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DateTime> _lastPortfolioJournalMismatchLog =
            new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DateTime> _lastOiEntrySkipLog =
            new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DateTime> _lastBasisShadowLog =
            new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        public FundingSignalTradeExecutor(
            FundingSignalCarryTradeBot bot,
            FundingSignalBotSharedState shared,
            FundingSignalConnectionManager connections,
            FundingSignalPositionLifecycle lifecycle)
        {
            _bot = bot;
            _shared = shared;
            _connections = connections;
            _lifecycle = lifecycle;
        }

        public bool TryOpenSinglePair(CarryTradePair targetPair)
        {
            return TryOpenSinglePair(targetPair, out _);
        }

        public bool TryOpenSinglePair(CarryTradePair targetPair, out string skipReason)
        {
            skipReason = string.Empty;

            if (targetPair == null || _shared.IsDisposed)
            {
                skipReason = "пара null/disposed";
                return false;
            }

            if (!CarryTradeRecoveryOpenPolicy.CanParticipateInFundingOpen(targetPair))
            {
                skipReason = "recovery-only пара";
                return false;
            }

            lock (_bot.Sync)
            {
                DateTime now = DateTime.UtcNow;
                _connections.UpdateReadyStatus();

                if (!_connections.CanTradeSignalPairs)
                {
                    int ready = _connections.CountReadySignalScreeners();
                    skipReason = $"ready-бирж {ready}/{_bot.Screeners.Count} (нужно {MinConnections})";
                    _bot.SendBotLog(
                        $"⚠️ {targetPair.SecurityName}: недостаточно ready-бирж (ready {ready}/{_bot.Screeners.Count}, нужно {MinConnections})",
                        LogMessageType.System);
                    return false;
                }

                _connections.RebuildTabCaches();
                _lifecycle.WireSignalTabs();

                if (CarryTradeOpeningInProgressLogic.BlocksNewEntry(targetPair))
                {
                    skipReason = CarryTradeOpeningInProgressLogic.IsOpeningInProgress(targetPair)
                        ? "открытие в процессе"
                        : "уже открыта";
                    return false;
                }

                if (_connections.ShouldBlockOpenAfterHealthOrRateLimit(
                        targetPair.LongExIdx,
                        targetPair.ShortExIdx,
                        now,
                        _connections.ArePairBooksAlive(targetPair),
                        out string healthSkip))
                {
                    skipReason = healthSkip;
                    _bot.SendBotLog(
                        $"⛔ {targetPair.SecurityName}: открытие пропущено — {healthSkip}",
                        LogMessageType.System);
                    return false;
                }

                if (CarryTradeOrphanOpenGuard.ShouldBlockNewOpenForCoin(
                        targetPair.SecurityName,
                        _shared.PositionsOpened,
                        _lifecycle.HasUnownedCarryLegsForCoin(targetPair.SecurityName),
                        _lifecycle.HasEmergencySameExchangeLeftoverForCoin(targetPair.SecurityName)))
                {
                    skipReason = $"unowned/leftover {targetPair.SecurityName}";
                    _bot.SendBotLog(
                        $"⚠️ {targetPair.SecurityName}: вход заблокирован — непривязанная carry-нога или leftover на этой монете",
                        LogMessageType.System);
                    return false;
                }

                var openPairs = _shared.TradePairs
                    .Where(p =>
                        OpenPositionConnectionPolicy.PairHasOpenLegs(p)
                        || CarryTradeOpeningInProgressLogic.IsOpeningInProgress(p))
                    .ToList();

                bool onePerExchange = _bot.PerExchangeCoinMode.ValueString == CarryTradeCoinLimitModes.OneCoinOnly;
                bool oneGlobal = _bot.GlobalCoinMode.ValueString == CarryTradeCoinLimitModes.OneCoinOnly;
                bool relaxAgainstOpen = _bot.AllowBestPnlWithOpenPosition.ValueBool && openPairs.Count > 0;

                if (!CarryTradeOpenSelection.CanOpenPairWithCoinLimits(
                        targetPair,
                        openPairs,
                        onePerExchange,
                        oneGlobal,
                        relaxAgainstOpen))
                {
                    skipReason = $"coin-limit (perEx={onePerExchange}, global={oneGlobal}, открыто {openPairs.Count})";
                    LogDebug($"🔍 {targetPair.SecurityName}: отсев {skipReason}");
                    return false;
                }

                if (_bot.LimitExchangeDirectionSlots.ValueBool &&
                    !CarryTradeExchangeDirectionSlotLogic.CanOpenPairAgainstOpen(
                        targetPair,
                        openPairs,
                        out string slotSkip))
                {
                    skipReason = slotSkip;
                    LogDebug($"🔍 {targetPair.SecurityName}: отсев {skipReason}");
                    _bot.SendBotLog(
                        $"⛔ {targetPair.SecurityName}: открытие пропущено — {skipReason}",
                        LogMessageType.System);
                    return false;
                }

                if (relaxAgainstOpen &&
                    CarryTradeOpenSelection.CoinAlreadyHasOpenLegs(targetPair, openPairs))
                {
                    skipReason = "Best PNL with open: повторный вход в монету с open legs запрещён";
                    LogDebug($"🔍 {targetPair.SecurityName}: отсев {skipReason}");
                    _bot.SendBotLog(
                        $"⛔ {targetPair.SecurityName}: открытие пропущено — {skipReason}",
                        LogMessageType.System);
                    return false;
                }

                if (_bot.IsCoinEntryLimitBlocked(
                        targetPair.SecurityName,
                        DateTime.UtcNow,
                        out string coinEntryLimitReason))
                {
                    skipReason = coinEntryLimitReason;
                    LogDebug($"🔍 {targetPair.SecurityName}: отсев {skipReason}");
                    _bot.SendBotLog(
                        $"⛔ {targetPair.SecurityName}: открытие пропущено — {skipReason}",
                        LogMessageType.System);
                    return false;
                }

                if (relaxAgainstOpen &&
                    TryResolveSettlementUtcForOpenGuard(targetPair, now, out DateTime settlementUtc) &&
                    CarryTradeOpeningRollbackLogic.IsBestPnlSettlementSlotFull(
                        _shared.LastBestPnlBatchOpenSettlementUtc,
                        _shared.BestPnlOpenCountInSettlement,
                        settlementUtc,
                        _bot.MaxBestPnlEntriesWithOpen.ValueInt))
                {
                    skipReason = $"best-pnl-with-open: достигнут лимит {_bot.MaxBestPnlEntriesWithOpen.ValueInt} вход(ов) в settlement";
                    LogDebug($"🔍 {targetPair.SecurityName}: {skipReason}");
                    return false;
                }

                if (!TryBuildOpenCandidate(targetPair, out CarryTradeOpenCandidate candidate, out string buildSkipReason))
                {
                    skipReason = string.IsNullOrEmpty(buildSkipReason) ? "не прошла фильтры кандидата" : buildSkipReason;
                    if (!string.IsNullOrEmpty(buildSkipReason))
                    {
                        LogDebug($"🔍 {targetPair.SecurityName}: {buildSkipReason}");
                    }

                    return false;
                }

                var pairsToTrade = SelectPairsToOpen(new List<CarryTradeOpenCandidate> { candidate });
                if (pairsToTrade.Count != 1 ||
                    !string.Equals(pairsToTrade[0].SecurityName, targetPair.SecurityName, StringComparison.OrdinalIgnoreCase))
                {
                    skipReason = "не прошла priority/coin фильтры";
                    LogDebug($"🔍 {targetPair.SecurityName}: {skipReason} открытия");
                    return false;
                }

                _bot.SendBotLog(
                    $"✅ {targetPair.SecurityName} PNL {candidate.Pnl:F3}% — готова к открытию",
                    LogMessageType.System);

                ExecuteOpenPositions(pairsToTrade);

                if (relaxAgainstOpen &&
                    TryResolveSettlementUtcForOpenGuard(targetPair, now, out DateTime firedSettlementUtc))
                {
                    RegisterBestPnlOpen(firedSettlementUtc);
                }

                if (_bot.UsePaperTrading.ValueBool)
                {
                    return OpenPositionConnectionPolicy.PairHasOpenLegs(targetPair);
                }

                if (CarryTradeOpeningInProgressLogic.IsOpeningInProgress(targetPair))
                {
                    skipReason = "ожидание подтверждения ног";
                    return false;
                }

                AreRegisteredLegsConfirmedOpen(targetPair, out string confirmReason);
                skipReason = string.IsNullOrEmpty(confirmReason)
                    ? "ордера не исполнены (см. «открытие пропущено»)"
                    : confirmReason;
                return false;
            }
        }

        /// <summary>
        /// Batch-отбор в funding-окне: все пары одного settlement → фильтры → SelectPairsToOpen → открытие победителей.
        /// </summary>
        public void TryOpenFundingWindowBatch(
            IReadOnlyList<CarryTradePair> pairsInSettlement,
            DateTime targetFundingUtc,
            DateTime now,
            HashSet<string> openedCoins,
            Dictionary<string, string> skippedReasons,
            HashSet<string> bookRejectedCoins)
        {
            if (pairsInSettlement == null || pairsInSettlement.Count == 0 || _shared.IsDisposed)
            {
                return;
            }

            lock (_bot.Sync)
            {
                _connections.UpdateReadyStatus();

                if (!_connections.CanTradeSignalPairs)
                {
                    int ready = _connections.CountReadySignalScreeners();
                    string reason = $"ready-бирж {ready}/{_bot.Screeners.Count} (нужно {MinConnections})";
                    foreach (CarryTradePair pair in pairsInSettlement)
                    {
                        if (CarryTradePairCoinGuard.TryGetCoin(pair, out string coin))
                        {
                            skippedReasons[coin] = reason;
                        }
                    }

                    return;
                }

                _connections.RebuildTabCaches();
                _lifecycle.WireSignalTabs();

                var openPairs = _shared.TradePairs
                    .Where(p =>
                        OpenPositionConnectionPolicy.PairHasOpenLegs(p)
                        || CarryTradeOpeningInProgressLogic.IsOpeningInProgress(p))
                    .ToList();

                bool onePerExchange = _bot.PerExchangeCoinMode.ValueString == CarryTradeCoinLimitModes.OneCoinOnly;
                bool oneGlobal = _bot.GlobalCoinMode.ValueString == CarryTradeCoinLimitModes.OneCoinOnly;
                // OpeningInProgress тоже «занятость»: иначе Best PNL with open пускает 2-й вход, пока 1-й ещё в fill.
                bool relaxAgainstOpen = _bot.AllowBestPnlWithOpenPosition.ValueBool && openPairs.Count > 0;

                var passed = new List<CarryTradeOpenCandidate>();
                foreach (CarryTradePair pair in pairsInSettlement)
                {
                    if (!CarryTradePairCoinGuard.TryGetCoin(pair, out string coin))
                    {
                        continue;
                    }

                    if (bookRejectedCoins != null && bookRejectedCoins.Contains(coin))
                    {
                        continue;
                    }

                    if (CarryTradeOpeningInProgressLogic.BlocksNewEntry(pair))
                    {
                        skippedReasons[coin] = CarryTradeOpeningInProgressLogic.IsOpeningInProgress(pair)
                            ? "ожидание подтверждения ног"
                            : "уже открыта";
                        continue;
                    }

                    if (_connections.ShouldBlockOpenAfterHealthOrRateLimit(
                            pair.LongExIdx,
                            pair.ShortExIdx,
                            now,
                            _connections.ArePairBooksAlive(pair),
                            out string healthSkip))
                    {
                        skippedReasons[coin] = healthSkip;
                        continue;
                    }

                    if (CarryTradeOrphanOpenGuard.ShouldBlockNewOpenForCoin(
                            pair.SecurityName,
                            _shared.PositionsOpened,
                            _lifecycle.HasUnownedCarryLegsForCoin(pair.SecurityName),
                            _lifecycle.HasEmergencySameExchangeLeftoverForCoin(pair.SecurityName)))
                    {
                        skippedReasons[coin] = $"unowned/leftover {pair.SecurityName}";
                        continue;
                    }

                    if (_bot.IsCoinEntryLimitBlocked(coin, now, out string coinLimitReason))
                    {
                        skippedReasons[coin] = coinLimitReason;
                        continue;
                    }

                    if (relaxAgainstOpen &&
                        CarryTradeOpenSelection.CoinAlreadyHasOpenLegs(pair, openPairs))
                    {
                        skippedReasons[coin] = "best-pnl-with-open: монета уже с открытыми ногами";
                        continue;
                    }

                    if (!relaxAgainstOpen &&
                        !CarryTradeOpenSelection.CanOpenPairWithCoinLimits(
                            pair,
                            openPairs,
                            onePerExchange,
                            oneGlobal))
                    {
                        skippedReasons[coin] =
                            $"coin-limit (perEx={onePerExchange}, global={oneGlobal}, открыто {openPairs.Count})";
                        continue;
                    }

                    if (_bot.LimitExchangeDirectionSlots.ValueBool &&
                        !CarryTradeExchangeDirectionSlotLogic.CanOpenPairAgainstOpen(
                            pair,
                            openPairs,
                            out string slotSkip))
                    {
                        skippedReasons[coin] = slotSkip;
                        continue;
                    }

                    if (!TryBuildOpenCandidate(pair, out CarryTradeOpenCandidate candidate, out string buildSkipReason))
                    {
                        if (!string.IsNullOrEmpty(buildSkipReason))
                        {
                            skippedReasons[coin] = buildSkipReason;
                        }

                        continue;
                    }

                    passed.Add(candidate);
                }

                if (passed.Count == 0)
                {
                    return;
                }

                string priorityMode = _bot.PriorityMode.ValueString;
                bool isBestPnlMode = priorityMode == CarryTradeOpenPriorityModes.Pnl;
                List<CarryTradePair> ranked = isBestPnlMode
                    ? CarryTradeOpenSelection.SelectBestPnlWithBookLiquidityWalk(
                        passed,
                        bookRejectedCoins,
                        skippedReasons,
                        onePerExchange,
                        relaxAgainstOpen || oneGlobal)
                    : SelectPairsToOpen(passed);

                if (relaxAgainstOpen)
                {
                    TryExecuteRelaxedBestPnlBatchOpen(
                        ranked,
                        passed,
                        pairsInSettlement.Count,
                        targetFundingUtc,
                        now,
                        openPairs,
                        openedCoins,
                        skippedReasons);
                    return;
                }

                var selected = new List<CarryTradePair>();
                foreach (CarryTradePair pair in ranked)
                {
                    if (!CarryTradeOpenSelection.CanOpenPairWithCoinLimits(
                            pair,
                            openPairs,
                            onePerExchange,
                            oneGlobal))
                    {
                        if (CarryTradePairCoinGuard.TryGetCoin(pair, out string blockedCoin))
                        {
                            skippedReasons[blockedCoin] =
                                $"coin-limit (perEx={onePerExchange}, global={oneGlobal}, открыто {openPairs.Count})";
                        }

                        continue;
                    }

                    selected.Add(pair);
                }

                if (_bot.LimitExchangeDirectionSlots.ValueBool)
                {
                    selected = CarryTradeExchangeDirectionSlotLogic.FilterPairsByDirectionSlots(
                        selected,
                        openPairs,
                        skippedReasons);
                }

                RecordBatchPrioritySkips(passed, selected, skippedReasons, openedCoins);

                if (selected.Count == 0)
                {
                    return;
                }

                string queue = priorityMode == CarryTradeOpenPriorityModes.Pnl
                    ? string.Join(
                        " | ",
                        selected.Select(p => $"{p.SecurityName} pnl={p.EstimatedPnl:F3}% liq={p.LiquidityScore:F4}"))
                    : string.Join(
                        " | ",
                        selected.Select(p =>
                            $"{p.SecurityName} score={p.OpenPriorityScore} pnl={p.EstimatedPnl:F3}% liq={p.LiquidityScore:F4}"));

                _bot.SendBotLog(
                    $"⭐ Settlement {targetFundingUtc:HH:mm} UTC — batch {passed.Count}/{pairsInSettlement.Count} " +
                    $"прошли фильтры; выбрано {selected.Count}: {queue}",
                    LogMessageType.System);

                foreach (CarryTradePair pair in selected)
                {
                    if (!CarryTradePairCoinGuard.TryGetCoin(pair, out string coin))
                    {
                        continue;
                    }

                    CarryTradeOpenCandidate candidate = passed.FirstOrDefault(
                        c => ReferenceEquals(c.Pair, pair) ||
                             string.Equals(c.Pair.SecurityName, pair.SecurityName, StringComparison.OrdinalIgnoreCase));
                    decimal pnl = candidate?.Pnl ?? pair.EstimatedPnl;

                    _bot.SendBotLog(
                        $"✅ {pair.SecurityName} PNL {pnl:F3}% — готова к открытию (batch)",
                        LogMessageType.System);

                    ExecuteOpenPositions(new List<CarryTradePair> { pair });

                    if (_bot.UsePaperTrading.ValueBool)
                    {
                        if (OpenPositionConnectionPolicy.PairHasOpenLegs(pair))
                        {
                            openedCoins.Add(coin);
                        }

                        continue;
                    }

                    if (CarryTradeOpeningInProgressLogic.IsOpeningInProgress(pair))
                    {
                        skippedReasons[coin] = "ожидание подтверждения ног";
                        continue;
                    }

                    AreRegisteredLegsConfirmedOpen(pair, out string confirmReason);
                    skippedReasons[coin] = string.IsNullOrEmpty(confirmReason)
                        ? "ордера не исполнены (см. «открытие пропущено»)"
                        : confirmReason;
                }

                if (openedCoins.Count > 0)
                {
                    _shared.PositionsOpened = _lifecycle.HasOpenCarryLegs();
                    if (_shared.PositionOpenTime == DateTime.MinValue)
                    {
                        _shared.PositionOpenTime = now;
                    }

                    CarryTradePair firstOpened = selected.FirstOrDefault(p =>
                        openedCoins.Contains(p.SecurityName));
                    if (firstOpened != null)
                    {
                        _shared.TargetFundingUtc = firstOpened.TargetFundingUtc;
                        _shared.State = SignalBotState.PositionsOpen;
                        _bot.SendBotLog(
                            $"✅ {firstOpened.SecurityName} открыта в {now:HH:mm:ss} UTC, " +
                            $"target funding {firstOpened.TargetFundingUtc:HH:mm} UTC",
                            LogMessageType.System);
                    }
                }
            }
        }

        private void TryExecuteRelaxedBestPnlBatchOpen(
            IReadOnlyList<CarryTradePair> ranked,
            IReadOnlyList<CarryTradeOpenCandidate> passed,
            int pairsInSettlementCount,
            DateTime targetFundingUtc,
            DateTime now,
            IReadOnlyList<CarryTradePair> openPairs,
            HashSet<string> openedCoins,
            Dictionary<string, string> skippedReasons)
        {
            DateTime settlementUtc = targetFundingUtc.ToUniversalTime();
            if (CarryTradeOpeningRollbackLogic.IsBestPnlSettlementSlotFull(
                    _shared.LastBestPnlBatchOpenSettlementUtc,
                    _shared.BestPnlOpenCountInSettlement,
                    settlementUtc,
                    _bot.MaxBestPnlEntriesWithOpen.ValueInt))
            {
                foreach (CarryTradeOpenCandidate candidate in passed)
                {
                    if (CarryTradePairCoinGuard.TryGetCoin(candidate.Pair, out string coin) &&
                        !openedCoins.Contains(coin))
                    {
                        skippedReasons[coin] =
                            $"best-pnl-with-open: достигнут лимит {_bot.MaxBestPnlEntriesWithOpen.ValueInt} вход(ов) в settlement";
                    }
                }

                return;
            }

            if (ranked == null || ranked.Count == 0)
            {
                return;
            }

            CarryTradePair winner = ranked[0];
            if (!CarryTradePairCoinGuard.TryGetCoin(winner, out string winnerCoin))
            {
                return;
            }

            if (CarryTradeOpenSelection.CoinAlreadyHasOpenLegs(winner, openPairs))
            {
                skippedReasons[winnerCoin] = "best-pnl-with-open: монета уже с открытыми ногами";
                _bot.SendBotLog(
                    $"⛔ Best PNL with open: {winner.SecurityName} — повторный вход заблокирован (уже есть open legs)",
                    LogMessageType.System);
                return;
            }

            if (_bot.IsCoinEntryLimitBlocked(winnerCoin, now, out string coinLimitReason))
            {
                skippedReasons[winnerCoin] = coinLimitReason;
                _bot.SendBotLog(
                    $"⛔ Best PNL with open: {winner.SecurityName} — открытие пропущено — {coinLimitReason}",
                    LogMessageType.System);
                return;
            }

            if (_bot.LimitExchangeDirectionSlots.ValueBool &&
                !CarryTradeExchangeDirectionSlotLogic.CanOpenPairAgainstOpen(
                    winner,
                    openPairs,
                    out string slotSkip))
            {
                skippedReasons[winnerCoin] = slotSkip;
                _bot.SendBotLog(
                    $"⛔ Best PNL with open: {winner.SecurityName} — открытие пропущено — {slotSkip}",
                    LogMessageType.System);
                return;
            }

            var selected = new List<CarryTradePair> { winner };
            RecordBatchPrioritySkips(passed, selected, skippedReasons, openedCoins);

            CarryTradeOpenCandidate winnerCandidate = passed.FirstOrDefault(
                c => ReferenceEquals(c.Pair, winner) ||
                     string.Equals(c.Pair.SecurityName, winner.SecurityName, StringComparison.OrdinalIgnoreCase));
            decimal winnerPnl = winnerCandidate?.Pnl ?? winner.EstimatedPnl;

            int maxEntries = Math.Max(1, _bot.MaxBestPnlEntriesWithOpen.ValueInt);
            int entryNoInSettlement = CarryTradeOpeningRollbackLogic.IsBestPnlSettlementSlotTaken(
                _shared.LastBestPnlBatchOpenSettlementUtc, settlementUtc)
                ? _shared.BestPnlOpenCountInSettlement + 1
                : 1;
            _bot.SendBotLog(
                $"⭐ Settlement {settlementUtc:HH:mm} UTC — batch {passed.Count}/{pairsInSettlementCount} " +
                $"прошли фильтры; relaxed Best PNL with open → вход {entryNoInSettlement}/{maxEntries}: {winner.SecurityName} pnl={winnerPnl:F3}%",
                LogMessageType.System);
            _bot.SendBotLog(
                $"🔓 Best PNL with open: разрешён вход {entryNoInSettlement}/{maxEntries} — {winner.SecurityName} pnl={winnerPnl:F3}%",
                LogMessageType.System);
            _bot.SendBotLog(
                $"✅ {winner.SecurityName} PNL {winnerPnl:F3}% — готова к открытию (batch)",
                LogMessageType.System);

            winner.IsBestPnlEntry = true;
            ExecuteOpenPositions(selected);

            // Слот settlement занимаем сразу при submit ордеров. Раньше live-path при
            // OpeningInProgress выходил без метки → следующий poll (~9с) пускал лишний вход.
            // Счётчик: до maxEntries входов за settlement (следующие монеты — на последующих поллингах,
            // т.к. уже открытые исключаются из passed/ranked ещё до этого метода).
            RegisterBestPnlOpen(settlementUtc);
            openedCoins.Add(winnerCoin);

            if (_bot.UsePaperTrading.ValueBool)
            {
                if (OpenPositionConnectionPolicy.PairHasOpenLegs(winner))
                {
                    _shared.PositionsOpened = _lifecycle.HasOpenCarryLegs();
                    if (_shared.PositionOpenTime == DateTime.MinValue)
                    {
                        _shared.PositionOpenTime = now;
                    }

                    _shared.TargetFundingUtc = winner.TargetFundingUtc;
                    _shared.State = SignalBotState.PositionsOpen;
                }

                return;
            }

            if (CarryTradeOpeningInProgressLogic.IsOpeningInProgress(winner))
            {
                skippedReasons[winnerCoin] = "ожидание подтверждения ног";
                return;
            }

            AreRegisteredLegsConfirmedOpen(winner, out string confirmReason);
            skippedReasons[winnerCoin] = string.IsNullOrEmpty(confirmReason)
                ? "ордера не исполнены (см. «открытие пропущено»)"
                : confirmReason;
        }

        private void RecordBatchPrioritySkips(
            IReadOnlyList<CarryTradeOpenCandidate> passed,
            IReadOnlyList<CarryTradePair> selected,
            Dictionary<string, string> skippedReasons,
            HashSet<string> openedCoins)
        {
            if (passed == null || passed.Count == 0)
            {
                return;
            }

            var selectedPairs = new HashSet<CarryTradePair>(selected ?? Array.Empty<CarryTradePair>());
            CarryTradeOpenCandidate bestSelected = ResolveBestSelectedCandidate(passed, selectedPairs);

            string priorityMode = _bot.PriorityMode.ValueString;
            foreach (CarryTradeOpenCandidate candidate in passed)
            {
                if (selectedPairs.Contains(candidate.Pair))
                {
                    continue;
                }

                if (!CarryTradePairCoinGuard.TryGetCoin(candidate.Pair, out string coin) ||
                    openedCoins.Contains(coin))
                {
                    continue;
                }

                skippedReasons[coin] = FormatBatchPrioritySkipReason(candidate, bestSelected, priorityMode);
            }
        }

        private CarryTradeOpenCandidate ResolveBestSelectedCandidate(
            IReadOnlyList<CarryTradeOpenCandidate> passed,
            HashSet<CarryTradePair> selectedPairs)
        {
            List<CarryTradeOpenCandidate> selectedCandidates = passed
                .Where(c => selectedPairs.Contains(c.Pair))
                .ToList();
            if (selectedCandidates.Count == 0)
            {
                return null;
            }

            string priorityMode = _bot.PriorityMode.ValueString;
            if (priorityMode == CarryTradeOpenPriorityModes.Pnl)
            {
                return selectedCandidates.OrderByDescending(c => c.Pnl).First();
            }

            return selectedCandidates
                .OrderBy(c => c.Priority.TotalScore)
                .ThenByDescending(c => c.Pnl)
                .First();
        }

        private static string FormatBatchPrioritySkipReason(
            CarryTradeOpenCandidate loser,
            CarryTradeOpenCandidate winner,
            string priorityMode)
        {
            if (winner == null)
            {
                return "ниже priority в batch";
            }

            if (priorityMode == CarryTradeOpenPriorityModes.Pnl)
            {
                return
                    $"ниже priority в batch (выбран {winner.Pair.SecurityName} pnl={winner.Pnl:F3}%)";
            }

            if (priorityMode == CarryTradeOpenPriorityModes.Tier ||
                priorityMode == CarryTradeOpenPriorityModes.Score)
            {
                return
                    $"ниже priority в batch (выбран {winner.Pair.SecurityName} " +
                    $"score={winner.Priority.TotalScore} pnl={winner.Pnl:F3}%)";
            }

            return
                $"ниже priority в batch (выбран {winner.Pair.SecurityName} pnl={winner.Pnl:F3}%)";
        }

        /// <summary>
        /// Poll: подтвердить in-flight open, откатить по таймауту (120 с),
        /// добить residual после ClearOpeningInProgressFlagsOnly.
        /// </summary>
        public void MonitorOpeningInProgress()
        {
            if (_shared.IsDisposed || _bot.UsePaperTrading.ValueBool)
            {
                return;
            }

            DateTime now = DateTime.UtcNow;
            List<CarryTradePair> pending;
            lock (_bot.Sync)
            {
                pending = _shared.TradePairs
                    .Where(p => CarryTradeOpeningInProgressLogic.IsOpeningInProgress(p)
                        || CarryTradeOpeningInProgressLogic.NeedsRollbackResidualSweep(p))
                    .ToList();
            }

            foreach (CarryTradePair pair in pending)
            {
                lock (_bot.Sync)
                {
                    if (!CarryTradeOpeningInProgressLogic.IsOpeningInProgress(pair))
                    {
                        if (CarryTradeOpeningInProgressLogic.NeedsRollbackResidualSweep(pair))
                        {
                            TryCompleteOpeningRollbackCleanup(pair, volumeMismatch: true);
                            _bot.Ui.UpdatePairsTable();
                            _bot.SavePairsTable();
                        }

                        continue;
                    }

                    if (TryConfirmRegisteredOpen(pair, out _))
                    {
                        _bot.SendBotLog(
                            $"✅ {pair.SecurityName}: ноги подтверждены (State=Open)",
                            LogMessageType.System);
                        _bot.Ui.UpdatePairsTable();
                        _bot.SavePairsTable();
                        continue;
                    }

                    if (pair.OpenRollbackAttemptedUtc != DateTime.MinValue)
                    {
                        TryCompleteOpeningRollbackCleanup(pair, volumeMismatch: false);
                        _bot.Ui.UpdatePairsTable();
                        _bot.SavePairsTable();
                        continue;
                    }

                    if (!CarryTradeOpeningInProgressLogic.IsTimedOut(pair, now))
                    {
                        continue;
                    }

                    ExecuteOpeningRollback(pair, volumeMismatch: false, detailReason: null);
                    _bot.SendBotLog(
                        $"↩️ {pair.SecurityName}: таймаут открытия ({CarryTradeOpeningInProgressLogic.OpeningTimeout.TotalSeconds:F0}s) — откат ног",
                        LogMessageType.System);
                    _bot.Ui.UpdatePairsTable();
                    _bot.SavePairsTable();
                }
            }

            AuditOpenPairsPortfolioJournalMatch(now);
            PruneThrottleMaps(now);
        }

        private void PruneThrottleMaps(DateTime nowUtc)
        {
            PruneOlderThan(_lastLegNotReadyLog, nowUtc, ThrottleMapRetention);
            PruneOlderThan(_lastPortfolioJournalMismatchLog, nowUtc, ThrottleMapRetention);
            lock (_oiEntrySkipLogSync)
            {
                PruneOlderThan(_lastOiEntrySkipLog, nowUtc, ThrottleMapRetention);
            }

            lock (_basisShadowLogSync)
            {
                PruneOlderThan(_lastBasisShadowLog, nowUtc, ThrottleMapRetention);
            }
        }

        private static void PruneOlderThan(Dictionary<string, DateTime> map, DateTime nowUtc, TimeSpan retention)
        {
            if (map == null || map.Count == 0)
            {
                return;
            }

            List<string> stale = null;
            foreach (KeyValuePair<string, DateTime> kv in map)
            {
                if ((nowUtc - kv.Value) > retention)
                {
                    stale ??= new List<string>();
                    stale.Add(kv.Key);
                }
            }

            if (stale == null)
            {
                return;
            }

            for (int i = 0; i < stale.Count; i++)
            {
                map.Remove(stale[i]);
            }
        }

        /// <summary>
        /// Poll: алерт portfolio≠journal для открытых пар (throttled).
        /// </summary>
        public void AuditOpenPairsPortfolioJournalMatch(DateTime nowUtc)
        {
            if (_shared.IsDisposed || _bot.UsePaperTrading.ValueBool)
            {
                return;
            }

            List<CarryTradePair> openPairs;
            lock (_bot.Sync)
            {
                openPairs = _shared.TradePairs
                    .Where(OpenPositionConnectionPolicy.PairHasOpenLegs)
                    .ToList();
            }

            foreach (CarryTradePair pair in openPairs)
            {
                if (!CarryTradePairCoinGuard.TryGetCoin(pair, out string coin))
                {
                    continue;
                }

                // In-flight open + board lag после confirm: journal уже Open, PositionsOnBoard ещё 0.
                if (CarryTradeOpeningInProgressLogic.IsOpeningInProgress(pair) ||
                    CarryTradeOpeningRollbackLogic.ShouldSkipPortfolioJournalAuditPostOpen(
                        pair.EntryTime,
                        nowUtc))
                {
                    continue;
                }

                Position longPos = pair.PosLong > 0
                    ? ResolvePositionByNumber(pair.LongExIdx, pair.SecurityName, pair.PosLong)
                    : null;
                Position shortPos = pair.PosShort > 0
                    ? ResolvePositionByNumber(pair.ShortExIdx, pair.SecurityName, pair.PosShort)
                    : null;

                _connections.ResolvePairTabs(pair, out BotTabSimple tLong, out BotTabSimple tShort);
                decimal longJournal = longPos != null
                    && !CarryTradeOpeningRollbackLogic.IsJournalLegFullyClosed((int)longPos.State)
                    ? Math.Abs(longPos.OpenVolume)
                    : 0m;
                decimal shortJournal = shortPos != null
                    && !CarryTradeOpeningRollbackLogic.IsJournalLegFullyClosed((int)shortPos.State)
                    ? Math.Abs(shortPos.OpenVolume)
                    : 0m;

                bool longBoardOk = TryReadPortfolioLegResidual(tLong, isLong: true, out decimal longPortfolio);
                bool shortBoardOk = TryReadPortfolioLegResidual(tShort, isLong: false, out decimal shortPortfolio);
                if (CarryTradeOpeningRollbackLogic.ShouldSkipPortfolioJournalAudit(longBoardOk, shortBoardOk))
                {
                    continue;
                }

                if (!CarryTradeOpeningRollbackLogic.IsPortfolioJournalMismatch(
                        longJournal,
                        shortJournal,
                        longPortfolio,
                        shortPortfolio))
                {
                    continue;
                }

                string throttleKey = coin + "|portfolio≠journal|" + (pair.UniqueComment ?? string.Empty);
                if (!StringLogThrottle.ShouldProcess(
                        _bot.Sync,
                        _lastPortfolioJournalMismatchLog,
                        throttleKey,
                        PortfolioJournalMismatchLogThrottle,
                        nowUtc))
                {
                    continue;
                }

                _bot.SendBotLog(
                    CarryTradeOpeningRollbackLogic.FormatPortfolioJournalMismatchAlert(
                        coin,
                        pair.UniqueComment,
                        longJournal,
                        shortJournal,
                        longPortfolio,
                        shortPortfolio),
                    LogMessageType.Error);
            }
        }

        public bool TryConfirmRegisteredOpen(CarryTradePair pair, out string reason)
        {
            CarryTradeOpeningConfirmLogic.ConfirmStatus status =
                EvaluateRegisteredOpen(pair, out reason, out Position longPos, out Position shortPos);

            switch (status)
            {
                case CarryTradeOpeningConfirmLogic.ConfirmStatus.Confirmed:
                    CarryTradeOpeningInProgressLogic.ConfirmOpen(pair);
                    LogRealizedOpenSlippage(pair, longPos, shortPos);
                    return true;

                case CarryTradeOpeningConfirmLogic.ConfirmStatus.VolumeMismatch:
                    HandleVolumeMismatchRollback(
                        pair,
                        longPos.OpenVolume,
                        shortPos.OpenVolume,
                        reason);
                    return false;

                default:
                    return false;
            }
        }

        // Реализованное проскальзывание входа (факт EntryPrice ног vs опорная ask/bid) + толеранс из UI.
        // Пишется один раз на пару при подтверждении открытия — сбор статистики для оптимизации.
        private void LogRealizedOpenSlippage(CarryTradePair pair, Position longPos, Position shortPos)
        {
            if (pair == null || pair.SlippageLogged)
            {
                return;
            }

            decimal fillLong = longPos?.EntryPrice ?? 0m;
            decimal fillShort = shortPos?.EntryPrice ?? 0m;

            // В paper-режиме реальных fill-цен нет — статистику собираем только на live-исполнении.
            if (fillLong <= 0m && fillShort <= 0m)
            {
                return;
            }

            CarryTradeOpenSlippage slippage = CarryTradeOpenSlippageLog.Measure(
                pair.EntryPriceLong,
                fillLong,
                pair.EntryPriceShort,
                fillShort,
                _bot.SlippagePct.ValueDecimal);

            string line = CarryTradeOpenSlippageLog.Format(pair.SecurityName, slippage);
            if (!string.IsNullOrEmpty(line))
            {
                _bot.SendBotLog(line, LogMessageType.System);
                pair.SlippageLogged = true;
            }
        }

        private void HandleVolumeMismatchRollback(
            CarryTradePair pair,
            decimal longVolume,
            decimal shortVolume,
            string detailReason)
        {
            if (pair.OpenRollbackAttemptedUtc != DateTime.MinValue)
            {
                TryCompleteOpeningRollbackCleanup(pair, volumeMismatch: true);
            }
            else
            {
                ExecuteOpeningRollback(pair, volumeMismatch: true, detailReason);
            }

            _bot.SendBotLog(
                CarryTradeOpeningConfirmLogic.FormatVolumeMismatchRollbackMessage(
                    pair.SecurityName,
                    longVolume,
                    shortVolume),
                LogMessageType.System);
            if (!string.IsNullOrWhiteSpace(detailReason))
            {
                LogDebug($"🔍 {pair.SecurityName}: {detailReason}");
            }

            _bot.Ui.UpdatePairsTable();
            _bot.SavePairsTable();
        }

        private void ExecuteOpeningRollback(CarryTradePair pair, bool volumeMismatch, string detailReason)
        {
            if (pair == null)
            {
                return;
            }

            string closeSignal = CarryTradeOpeningRollbackLogic.ResolveCloseSignal(volumeMismatch);
            pair.OpenRollbackAttemptedUtc = DateTime.UtcNow;
            CarryTradeReentryGuard.RegisterFail(pair, DateTime.UtcNow);

            RollbackOpeningPair(pair, closeSignal);
            TryCompleteOpeningRollbackCleanup(pair, volumeMismatch);

            if (!string.IsNullOrWhiteSpace(detailReason))
            {
                LogDebug($"🔍 {pair.SecurityName}: {detailReason}");
            }
        }

        private void TryCompleteOpeningRollbackCleanup(
            CarryTradePair pair,
            bool volumeMismatch)
        {
            if (pair == null)
            {
                return;
            }

            string closeSignal = CarryTradeOpeningRollbackLogic.ResolveCloseSignal(volumeMismatch);
            VerifyAndSweepOpeningRollback(pair, closeSignal, out OpeningRollbackLegStatus longStatus, out OpeningRollbackLegStatus shortStatus);

            bool canClear = CarryTradeOpeningRollbackLogic.CanClearOpeningStateAfterRollback(
                pair.PosLong,
                pair.PosShort,
                longStatus.JournalClosed,
                shortStatus.JournalClosed,
                longStatus.PortfolioResidual,
                shortStatus.PortfolioResidual);

            if (canClear)
            {
                CarryTradeOpeningInProgressLogic.ClearOpeningState(pair);
                return;
            }

            CarryTradeOpeningInProgressLogic.ClearOpeningInProgressFlagsOnly(pair);
            _bot.SendBotLog(
                $"⚠️ {pair.SecurityName}: откат не завершён — journal/portfolio residual " +
                $"(long journal={(longStatus.JournalClosed ? "ok" : "open")} port={longStatus.PortfolioResidual:F4}, " +
                $"short journal={(shortStatus.JournalClosed ? "ok" : "open")} port={shortStatus.PortfolioResidual:F4}); " +
                $"повтор verify/sweep на следующем poll",
                LogMessageType.Error);
        }

        private sealed class OpeningRollbackLegStatus
        {
            public bool JournalClosed { get; set; }
            public decimal PortfolioResidual { get; set; }
        }

        private void VerifyAndSweepOpeningRollback(
            CarryTradePair pair,
            string closeSignal,
            out OpeningRollbackLegStatus longStatus,
            out OpeningRollbackLegStatus shortStatus)
        {
            longStatus = ProbeOpeningRollbackLeg(pair, isLong: true, closeSignal);
            shortStatus = ProbeOpeningRollbackLeg(pair, isLong: false, closeSignal);

            if (longStatus.PortfolioResidual > 0m)
            {
                SweepOpeningRollbackResidual(pair, isLong: true, longStatus.PortfolioResidual, closeSignal);
                longStatus = ProbeOpeningRollbackLeg(pair, isLong: true, closeSignal);
            }

            if (shortStatus.PortfolioResidual > 0m)
            {
                SweepOpeningRollbackResidual(pair, isLong: false, shortStatus.PortfolioResidual, closeSignal);
                shortStatus = ProbeOpeningRollbackLeg(pair, isLong: false, closeSignal);
            }
        }

        private OpeningRollbackLegStatus ProbeOpeningRollbackLeg(
            CarryTradePair pair,
            bool isLong,
            string closeSignal)
        {
            var status = new OpeningRollbackLegStatus();
            int posNumber = isLong ? pair.PosLong : pair.PosShort;
            if (posNumber <= 0)
            {
                status.JournalClosed = true;
                status.PortfolioResidual = 0m;
                return status;
            }

            BotTabSimple tab = _connections.ResolveLegTab(pair, isLong);
            Position pos = ResolvePositionByNumber(
                isLong ? pair.LongExIdx : pair.ShortExIdx,
                pair.SecurityName,
                posNumber);

            status.PortfolioResidual = ReadPortfolioLegResidual(tab, isLong);
            status.JournalClosed = pos == null
                || CarryTradeOpeningRollbackLogic.IsJournalLegFullyClosed((int)pos.State);

            if (!status.JournalClosed)
            {
                TryRollbackRegisteredLeg(pair, isLong, closeSignal, pos, status.PortfolioResidual);
                pos = ResolvePositionByNumber(
                    isLong ? pair.LongExIdx : pair.ShortExIdx,
                    pair.SecurityName,
                    posNumber);
                status.JournalClosed = pos == null
                    || CarryTradeOpeningRollbackLogic.IsJournalLegFullyClosed((int)pos.State);
                status.PortfolioResidual = ReadPortfolioLegResidual(tab, isLong);
            }

            return status;
        }

        private void SweepOpeningRollbackResidual(
            CarryTradePair pair,
            bool isLong,
            decimal portfolioResidual,
            string closeSignal)
        {
            if (pair == null || portfolioResidual <= 0m)
            {
                return;
            }

            BotTabSimple tab = _connections.ResolveLegTab(pair, isLong);
            int posNumber = isLong ? pair.PosLong : pair.PosShort;
            Position pos = posNumber > 0
                ? ResolvePositionByNumber(isLong ? pair.LongExIdx : pair.ShortExIdx, pair.SecurityName, posNumber)
                : null;

            bool protectForeign = TryResolveForeignOpenComment(pair, out string foreignComment);

            if (pos != null && !CarryTradeOpeningRollbackLogic.IsJournalLegFullyClosed((int)pos.State))
            {
                TryRollbackRegisteredLeg(
                    pair,
                    isLong,
                    CarryTradeOpeningRollbackLogic.ResidualSweepCloseSignal,
                    pos,
                    portfolioResidual,
                    protectForeign,
                    foreignComment);
                return;
            }

            if (CarryTradeOpeningRollbackLogic.ShouldSkipPortfolioResidualSweep(protectForeign))
            {
                _bot.SendBotLog(
                    CarryTradeOpeningRollbackLogic.FormatResidualSweepBlockedAlert(
                        pair.SecurityName,
                        foreignComment,
                        isLong,
                        portfolioResidual),
                    LogMessageType.Error);
                return;
            }

            _lifecycle.FlattenExchangeResidualReduceOnly(
                tab,
                residualIsLong: isLong,
                portfolioResidual,
                CarryTradeOpeningRollbackLogic.ResidualSweepCloseSignal,
                pair.SecurityName,
                throttle: false);
            _bot.SendBotLog(
                $"🧹 {pair.SecurityName}: post-rollback sweep {(isLong ? "long" : "short")} " +
                $"residual={portfolioResidual:F4} ({closeSignal})",
                LogMessageType.System);
        }

        private bool TryResolveForeignOpenComment(CarryTradePair pair, out string foreignComment)
        {
            foreignComment = null;
            if (pair == null || !CarryTradePairCoinGuard.TryGetCoin(pair, out string coin))
            {
                return false;
            }

            List<(string UniqueComment, string Coin, bool HasOpenLegs)> pairCandidates;
            lock (_bot.Sync)
            {
                pairCandidates = new List<(string, string, bool)>(_shared.TradePairs.Count);
                foreach (CarryTradePair other in _shared.TradePairs)
                {
                    if (other == null || !CarryTradePairCoinGuard.TryGetCoin(other, out string otherCoin))
                    {
                        continue;
                    }

                    bool hasOpen =
                        OpenPositionConnectionPolicy.PairHasOpenLegs(other)
                        || CarryTradeOpeningInProgressLogic.IsOpeningInProgress(other);
                    pairCandidates.Add((other.UniqueComment ?? string.Empty, otherCoin, hasOpen));
                }
            }

            if (CarryTradeOpeningRollbackLogic.TryGetOtherOpenCommentOnCoin(
                    pair.UniqueComment,
                    coin,
                    pairCandidates,
                    out foreignComment))
            {
                return true;
            }

            var legs = new List<(string SignalTypeOpen, bool IsLive)>();
            foreach (BotTabSimple candidateTab in _connections.EnumerateAllScreenerTabs())
            {
                if (candidateTab?.PositionsAll == null)
                {
                    continue;
                }

                foreach (Position live in CarryTradeJournalSnapshot.SnapshotPositions(candidateTab.PositionsAll))
                {
                    if (live == null)
                    {
                        continue;
                    }

                    bool isLive = live.State == PositionStateType.Open
                        || live.State == PositionStateType.Opening
                        || live.State == PositionStateType.Closing;
                    legs.Add((live.SignalTypeOpen ?? string.Empty, isLive));
                }
            }

            return CarryTradeOpeningRollbackLogic.TryGetOtherOpenCommentFromLegs(
                pair.UniqueComment,
                coin,
                legs,
                out foreignComment);
        }

        private static List<PortfolioLegBoardRow> ReadPortfolioBoardRows(BotTabSimple tab)
        {
            if (tab?.PositionsOnBoard == null)
            {
                return null;
            }

            var rows = new List<PortfolioLegBoardRow>();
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

            return rows;
        }

        /// <summary>
        /// Доска вкладки; при null PositionsOnBoard (reconnect / Security=null) — fallback на Portfolio.
        /// false = доска недоступна (не трактовать как p=0).
        /// </summary>
        private static bool TryReadPortfolioLegResidual(BotTabSimple tab, bool isLong, out decimal residual)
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

            List<PortfolioLegBoardRow> rows = ReadPortfolioBoardRows(tab);
            if (rows != null && rows.Count > 0)
            {
                residual = CarryTradeOpeningRollbackLogic.ReadPortfolioResidualVolume(
                    rows, isLong, securityName);
                return true;
            }

            // PositionsOnBoard == null при Security/Portfolio null → не шумим p=0.
            // Fallback: полный Portfolio.GetPositionOnBoard с фильтром по имени инструмента.
            if (tab.Portfolio == null || string.IsNullOrWhiteSpace(securityName))
            {
                return false;
            }

            List<PositionOnBoard> all = tab.Portfolio.GetPositionOnBoard();
            if (all == null)
            {
                return false;
            }

            var fallback = new List<PortfolioLegBoardRow>(all.Count);
            for (int i = 0; i < all.Count; i++)
            {
                PositionOnBoard pob = all[i];
                if (pob == null || pob.ValueCurrent == 0m)
                {
                    continue;
                }

                fallback.Add(new PortfolioLegBoardRow
                {
                    SecurityNameCode = pob.SecurityNameCode ?? string.Empty,
                    ValueCurrent = pob.ValueCurrent
                });
            }

            residual = CarryTradeOpeningRollbackLogic.ReadPortfolioResidualVolume(
                fallback, isLong, securityName);
            return true;
        }

        private static decimal ReadPortfolioLegResidual(BotTabSimple tab, bool isLong)
        {
            return TryReadPortfolioLegResidual(tab, isLong, out decimal residual) ? residual : 0m;
        }

        private static bool PositionHasActiveOpenOrder(Position position)
        {
            if (position?.OpenOrders == null || position.OpenOrders.Count == 0)
            {
                return false;
            }

            var states = new List<int>(position.OpenOrders.Count);
            foreach (Order order in position.OpenOrders)
            {
                if (order != null)
                {
                    states.Add((int)order.State);
                }
            }

            return CarryTradeOpeningRollbackLogic.HasActiveOpenOrder(true, states);
        }

        private CarryTradeOpeningConfirmLogic.ConfirmStatus EvaluateRegisteredOpen(
            CarryTradePair pair,
            out string reason,
            out Position longPos,
            out Position shortPos)
        {
            reason = string.Empty;
            longPos = null;
            shortPos = null;

            if (pair == null || pair.PosLong <= 0 || pair.PosShort <= 0)
            {
                reason = "номера позиций не заданы";
                return CarryTradeOpeningConfirmLogic.ConfirmStatus.Pending;
            }

            longPos = ResolvePositionByNumber(pair.LongExIdx, pair.SecurityName, pair.PosLong);
            shortPos = ResolvePositionByNumber(pair.ShortExIdx, pair.SecurityName, pair.PosShort);

            _connections.ResolvePairTabs(pair, out BotTabSimple tLong, out BotTabSimple tShort);
            decimal longPortfolio = tLong != null ? ReadPortfolioLegResidual(tLong, isLong: true) : 0m;
            decimal shortPortfolio = tShort != null ? ReadPortfolioLegResidual(tShort, isLong: false) : 0m;
            decimal longEntryPrice = longPos?.EntryPrice > 0 ? longPos.EntryPrice : pair.EntryPriceLong;
            decimal shortEntryPrice = shortPos?.EntryPrice > 0 ? shortPos.EntryPrice : pair.EntryPriceShort;

            return CarryTradeOpeningConfirmLogic.Evaluate(
                longPos != null,
                longPos?.State == PositionStateType.Open,
                longPos?.OpenVolume ?? 0m,
                shortPos != null,
                shortPos?.State == PositionStateType.Open,
                shortPos?.OpenVolume ?? 0m,
                pair.OpenVolume,
                out reason,
                PositionHasActiveOpenOrder(longPos),
                PositionHasActiveOpenOrder(shortPos),
                pair.OpenInProgressUtc,
                DateTime.UtcNow,
                longEntryPrice,
                shortEntryPrice,
                longPortfolio,
                shortPortfolio);
        }

        private bool AreRegisteredLegsConfirmedOpen(CarryTradePair pair, out string reason)
        {
            CarryTradeOpeningConfirmLogic.ConfirmStatus status =
                EvaluateRegisteredOpen(pair, out reason, out _, out _);
            return status == CarryTradeOpeningConfirmLogic.ConfirmStatus.Confirmed;
        }

        private void RollbackOpeningPair(CarryTradePair pair, string closeSignal)
        {
            if (pair == null)
            {
                return;
            }

            if (pair.PosLong > 0)
            {
                TryRollbackRegisteredLeg(pair, isLong: true, closeSignal);
            }

            if (pair.PosShort > 0)
            {
                TryRollbackRegisteredLeg(pair, isLong: false, closeSignal);
            }
        }

        private void TryRollbackRegisteredLeg(CarryTradePair pair, bool isLong, string closeSignal)
        {
            int posNumber = isLong ? pair.PosLong : pair.PosShort;
            if (posNumber <= 0)
            {
                return;
            }

            BotTabSimple tab = _connections.ResolveLegTab(pair, isLong);
            if (tab?.PositionsAll == null)
            {
                return;
            }

            foreach (Position pos in CarryTradeJournalSnapshot.SnapshotPositions(tab.PositionsAll))
            {
                if (pos == null || pos.Number != posNumber)
                {
                    continue;
                }

                decimal portfolioResidual = ReadPortfolioLegResidual(tab, isLong);
                TryRollbackRegisteredLeg(pair, isLong, closeSignal, pos, portfolioResidual);
                return;
            }
        }

        private void TryRollbackRegisteredLeg(
            CarryTradePair pair,
            bool isLong,
            string closeSignal,
            Position pos,
            decimal portfolioResidual)
        {
            bool protectForeign = TryResolveForeignOpenComment(pair, out string foreignComment);
            TryRollbackRegisteredLeg(
                pair,
                isLong,
                closeSignal,
                pos,
                portfolioResidual,
                protectForeign,
                foreignComment);
        }

        private void TryRollbackRegisteredLeg(
            CarryTradePair pair,
            bool isLong,
            string closeSignal,
            Position pos,
            decimal portfolioResidual,
            bool protectForeignPortfolioResidual,
            string foreignComment)
        {
            if (pair == null || pos == null)
            {
                return;
            }

            if (CarryTradeOpeningRollbackLogic.IsJournalLegFullyClosed((int)pos.State)
                && portfolioResidual <= 0m)
            {
                return;
            }

            int posNumber = isLong ? pair.PosLong : pair.PosShort;
            BotTabSimple tab = _connections.ResolveLegTab(pair, isLong);
            if (tab == null)
            {
                return;
            }

            decimal closeVolume = CarryTradeOpeningRollbackLogic.ResolveRollbackCloseVolume(
                pos.OpenVolume,
                portfolioResidual,
                protectForeignPortfolioResidual);
            if (closeVolume <= 0m)
            {
                return;
            }

            if (protectForeignPortfolioResidual
                && Math.Abs(portfolioResidual) > Math.Abs(pos.OpenVolume))
            {
                _bot.SendBotLog(
                    CarryTradeOpeningRollbackLogic.FormatResidualSweepBlockedAlert(
                        pair.SecurityName,
                        foreignComment,
                        isLong,
                        portfolioResidual)
                    + $"; откат journal-ноги #{posNumber} vol={closeVolume:F4} (без portfolio sweep)",
                    LogMessageType.Error);
            }

            try
            {
                _lifecycle.SubmitCloseOrder(
                    tab,
                    pos,
                    closeSignal,
                    closeVolume,
                    forceMarket: false,
                    closingSinceUtc: pair.OpenRollbackAttemptedUtc != DateTime.MinValue
                        ? pair.OpenRollbackAttemptedUtc
                        : DateTime.UtcNow);
            }
            catch (Exception ex)
            {
                _bot.SendBotLog(
                    $"⚠️ {pair.SecurityName}: не удалось откатить {(isLong ? "long" : "short")} #{posNumber} " +
                    $"(vol={closeVolume:F4}) — {ex.Message}",
                    LogMessageType.Error);
            }
        }

        [Obsolete("Use TryOpenSinglePair — вход по одной паре в её funding-окне.")]
        public bool TryOpenCarryTradePositions()
        {
            if (_shared.IsDisposed || _shared.TradePairs.Count == 0)
            {
                return false;
            }

            var first = _shared.TradePairs.FirstOrDefault(p => p.IsActive);
            return first != null && TryOpenSinglePair(first);
        }

        public bool TryCloseSinglePair(CarryTradePair pair)
        {
            if (pair == null)
            {
                return true;
            }

            lock (_bot.Sync)
            {
                _connections.EnsureOpenLegTabsConnected(pair);

                if (!OpenPositionConnectionPolicy.PairHasOpenLegs(pair))
                {
                    return true;
                }

                try
                {
                    if (_lifecycle.TryClosePair(pair, _bot.UsePaperTrading.ValueBool))
                    {
                        _shared.SuccessfulTrades++;
                        _bot.SendBotLog(
                            _bot.UsePaperTrading.ValueBool
                                ? $"[PAPER] CLOSED {pair.SecurityName}"
                                : $"CLOSED {pair.SecurityName}",
                            LogMessageType.Trade);
                    }
                    else
                    {
                        return false;
                    }
                }
                catch (Exception ex)
                {
                    _bot.SendBotLog($"Ошибка закрытия {pair.SecurityName}: {ex.Message}", LogMessageType.Error);
                    return false;
                }

                _bot.Ui.UpdatePairsTable();
                _bot.SavePairsTable();
                return true;
            }
        }

        public bool CloseCarryTradePositions()
        {
            lock (_bot.Sync)
            {
                _connections.EnsureAllOpenLegTabsConnected();

                bool allClosed = true;

                foreach (var pair in _shared.TradePairs.ToList())
                {
                    if (!OpenPositionConnectionPolicy.PairHasOpenLegs(pair))
                    {
                        continue;
                    }

                    if (!TryCloseSinglePair(pair))
                    {
                        allClosed = false;
                    }
                }
                return allClosed;
            }
        }

        private List<CarryTradePair> SelectPairsToOpen(List<CarryTradeOpenCandidate> candidates)
        {
            if (candidates.Count == 0)
            {
                return new List<CarryTradePair>();
            }

            string priorityMode = _bot.PriorityMode.ValueString;
            bool useScoreThreshold =
                priorityMode == CarryTradeOpenPriorityModes.Score ||
                priorityMode == CarryTradeOpenPriorityModes.Tier;
            int maxScore = CarryTradeOpenPriorityEvaluator.ParseMaxScoreThreshold(_bot.MaxOpenPriorityScore.ValueString);
            var filtered = new List<CarryTradeOpenCandidate>(candidates);

            if (useScoreThreshold)
            {
                var beforeThreshold = filtered.Count;
                filtered = filtered
                    .Where(c => CarryTradeOpenPriorityEvaluator.PassesThreshold(c.Priority, maxScore))
                    .ToList();

                foreach (var rejected in candidates.Where(c => !CarryTradeOpenPriorityEvaluator.PassesThreshold(c.Priority, maxScore)))
                {
                    LogDebug(
                        $"🔍 {rejected.Pair.SecurityName}: отсев по priority — {rejected.Priority.FormatBreakdown()} " +
                        $"(порог < {maxScore})");
                }

                LogDebug(
                    $"🔍 Priority {priorityMode}: после порога < {maxScore} — {filtered.Count}/{beforeThreshold} пар");
            }

            var sorted = priorityMode == CarryTradeOpenPriorityModes.Pnl
                ? CarryTradeOpenSelection.SortByPnl(filtered)
                : CarryTradeOpenSelection.SortByPriority(filtered);
            int beforeSymbolDedup = sorted.Count;
            sorted = CarryTradeOpenSelection.ApplyOnePairPerSymbol(sorted);
            if (sorted.Count < beforeSymbolDedup)
            {
                LogDebug($"🔍 One pair per symbol: {sorted.Count}/{beforeSymbolDedup} пар после дедупликации монеты");
            }

            bool onePerExchange = _bot.PerExchangeCoinMode.ValueString == CarryTradeCoinLimitModes.OneCoinOnly;
            bool oneGlobal = _bot.GlobalCoinMode.ValueString == CarryTradeCoinLimitModes.OneCoinOnly;
            var selected = CarryTradeOpenSelection.ApplyCoinLimits(sorted, onePerExchange, oneGlobal);

            if (_bot.LimitExchangeDirectionSlots.ValueBool)
            {
                var openPairs = _shared.TradePairs
                    .Where(p =>
                        OpenPositionConnectionPolicy.PairHasOpenLegs(p)
                        || CarryTradeOpeningInProgressLogic.IsOpeningInProgress(p))
                    .ToList();
                int beforeSlots = selected.Count;
                selected = CarryTradeExchangeDirectionSlotLogic.ApplyDirectionSlots(selected, openPairs);
                if (selected.Count < beforeSlots)
                {
                    LogDebug(
                        $"🔍 Exchange direction slots 1L+1S: {selected.Count}/{beforeSlots} пар после слотов");
                }
            }

            if (oneGlobal && sorted.Count > 0)
            {
                string bestCoin = sorted[0].Pair.SecurityName;
                LogDebug($"🔍 Global one coin: выбрана монета {bestCoin}");
            }

            if (onePerExchange && selected.Count < sorted.Count)
            {
                foreach (var skipped in sorted.Except(selected))
                {
                    LogDebug(
                        $"🔍 {skipped.Pair.SecurityName}: отсев coin-limit " +
                        $"(perEx={onePerExchange}, global={oneGlobal})");
                }
            }

            if (selected.Count > 0)
            {
                string queue = priorityMode == CarryTradeOpenPriorityModes.Pnl
                    ? string.Join(
                        " | ",
                        selected.Select(c =>
                            $"{c.Pair.SecurityName} pnl={c.Pnl:F3}% liq={c.Pair.LiquidityScore:F4}"))
                    : string.Join(
                        " | ",
                        selected.Select(c =>
                            $"{c.Pair.SecurityName} score={c.Priority.TotalScore} pnl={c.Pnl:F3}% liq={c.Pair.LiquidityScore:F4}"));
                LogDebug($"🔍 Очередь открытия ({selected.Count}): {queue}");
            }

            return selected.Select(c => c.Pair).ToList();
        }

        private bool TryBuildOpenCandidate(
            CarryTradePair pair,
            out CarryTradeOpenCandidate candidate,
            out string skipReason)
        {
            candidate = null;
            skipReason = string.Empty;

            if (!CarryTradePairCoinGuard.TryGetCoin(pair, out string coin))
            {
                skipReason = "нет имени монеты (SecurityName)";
                return false;
            }

            CarryTradeExchangeLegBlockLogic.Prune(
                _shared.ExchangeLegBlockedUntilUtc,
                _shared.ExchangeLegBlockReason,
                DateTime.UtcNow);
            if (CarryTradeExchangeLegBlockLogic.IsPairBlocked(
                    _shared.ExchangeLegBlockedUntilUtc,
                    _shared.ExchangeLegBlockReason,
                    _bot.ResolveExchangeIdByScreenerIndex(pair.LongExIdx),
                    _bot.ResolveExchangeIdByScreenerIndex(pair.ShortExIdx),
                    coin,
                    DateTime.UtcNow,
                    out string exchangeBlockReason))
            {
                skipReason = exchangeBlockReason;
                return false;
            }

            bool longReady = _connections.IsPairLegReady(pair, isLong: true);
            bool shortReady = _connections.IsPairLegReady(pair, isLong: false);
            if (!longReady || !shortReady)
            {
                if (ShouldLogLegNotReady(coin))
                {
                    _connections.ResolvePairTabs(pair, out BotTabSimple longTabDiag, out BotTabSimple shortTabDiag);
                    _bot.SendBotLog(
                        $"⚠️ {pair.SecurityName}: нога не ready " +
                        $"(long {pair.LongExName}={longReady} [{FundingSignalConnectionManager.DescribeTabReadiness(longTabDiag)}], " +
                        $"short {pair.ShortExName}={shortReady} [{FundingSignalConnectionManager.DescribeTabReadiness(shortTabDiag)}])",
                        LogMessageType.System);
                }

                skipReason = "нога не ready";
                return false;
            }

            if (!_connections.TryGetFundingDiagnostics(
                    pair,
                    out string fundingReason,
                    _bot.RequiresFundingSettlementInNearestHour))
            {
                skipReason = fundingReason;
                return false;
            }

            if (!_shared.FundingCaches[pair.LongExIdx].ContainsKey(coin))
            {
                skipReason = $"нет funding в кэше long ({pair.LongExName})";
                return false;
            }

            var lastUpdate = _shared.FundingCaches[pair.LongExIdx][coin].TimeUpdate;
            if ((DateTime.UtcNow - lastUpdate).TotalMinutes > 30 && !_bot.UsePaperTrading.ValueBool)
            {
                _bot.SendBotLog($"⚠️ {coin}: funding устарел (>30 мин)", LogMessageType.System);
                skipReason = "funding устарел";
                return false;
            }

            decimal fundingOnLongLeg = _shared.FundingCaches[pair.LongExIdx].TryGetValue(coin, out var fl)
                ? fl.CurrentValue
                : pair.FundingLong;
            decimal fundingOnShortLeg = _shared.FundingCaches[pair.ShortExIdx].TryGetValue(coin, out var fs)
                ? fs.CurrentValue
                : pair.FundingShort;

            bool basisThesis = _bot.EntryThesis == CarryTradeEntryThesis.BasisMeanReversion;
            var screenerTabNames = _bot.Screeners.Select(s => s.TabName).ToList();

            decimal fundingLong = fundingOnLongLeg;
            decimal fundingShort = fundingOnShortLeg;
            if (!basisThesis)
            {
                CarryTradeLegResolver.EnsureFundingOrientation(
                    pair,
                    fundingOnLongLeg,
                    fundingOnShortLeg,
                    screenerTabNames);
                fundingLong = pair.FundingLong;
                fundingShort = pair.FundingShort;
            }

            _connections.ResolvePairTabs(pair, out BotTabSimple tLong, out BotTabSimple tShort);
            if (!TryGetLiveBookForEntry(tLong, tShort, out decimal askLong, out decimal bidShort, out string priceReason))
            {
                LogOpenSkip(pair.SecurityName, priceReason);
                skipReason = priceReason;
                return false;
            }

            if (basisThesis)
            {
                decimal bidLongPre = tLong?.PriceBestBid ?? 0m;
                decimal askShortPre = tShort?.PriceBestAsk ?? 0m;
                bool swapped = CarryTradePriceBasisOrientation.EnsurePriceBasisOrientation(
                    pair,
                    askLong,
                    bidLongPre,
                    tShort?.PriceBestAsk ?? 0m,
                    bidShort,
                    fundingOnLongLeg,
                    fundingOnShortLeg,
                    screenerTabNames);
                if (swapped)
                {
                    _connections.ResolvePairTabs(pair, out tLong, out tShort);
                    if (!TryGetLiveBookForEntry(tLong, tShort, out askLong, out bidShort, out priceReason))
                    {
                        LogOpenSkip(pair.SecurityName, priceReason);
                        skipReason = priceReason;
                        return false;
                    }
                }

                fundingLong = pair.FundingLong;
                fundingShort = pair.FundingShort;
            }

            decimal shortLegLs = ResolveShortLegLsAccountsForSqueeze(pair, coin);
            if (CarryTradeShortLegSqueezeFilterLogic.ShouldBlockEntry(
                    _bot.EnableShortLegSqueezeFilter.ValueBool,
                    _bot.ShortLegSqueezeMinLsAccounts.ValueDecimal,
                    _bot.ShortLegSqueezeMaxFundingPct.ValueDecimal,
                    shortLegLs,
                    fundingShort,
                    out string squeezeReason))
            {
                _bot.SendBotLog(
                    $"⛔ {pair.SecurityName}: фильтр Short Leg Squeeze — {squeezeReason}",
                    LogMessageType.System);
                skipReason = "short squeeze risk";
                return false;
            }

            if (_bot.ShouldBlockEntryByOiCascade(pair, tLong, tShort, out string oiEntryReason))
            {
                if (StringLogThrottle.ShouldProcess(
                        _oiEntrySkipLogSync,
                        _lastOiEntrySkipLog,
                        pair.SecurityName,
                        OiEntrySkipLogThrottle,
                        DateTime.UtcNow))
                {
                    _bot.SendBotLog(
                        $"⛔ {pair.SecurityName}: фильтр OI Cascade Entry — {oiEntryReason}",
                        LogMessageType.System);
                }

                skipReason = oiEntryReason;
                return false;
            }

            if (basisThesis)
            {
                string ticker = pair.SecurityName;
                if (CarryTradePairCoinGuard.TryGetCoin(pair, out string coinName))
                {
                    ticker = coinName;
                }

                if (CarryTradeBasisSpreadLogic.IsUntradeableTicker(ticker))
                {
                    _bot.SendBotLog(
                        $"⛔ {pair.SecurityName}: basis entry — untradeable ticker",
                        LogMessageType.System);
                    skipReason = "untradeable ticker";
                    return false;
                }

                decimal minBasis = _bot.BasisMinEntryPct;
                decimal maxSanity = _bot.BasisMaxSanityPct;
                if (!CarryTradeBasisSpreadLogic.ShouldEnterBasis(
                        askLong,
                        bidShort,
                        minBasis,
                        maxSanity,
                        out decimal signedBasis,
                        out string basisBlockReason,
                        stopAbsBasisPct: _bot.BasisStopAbsPct))
                {
                    _bot.SendBotLog(
                        $"⛔ {pair.SecurityName}: basis entry — {basisBlockReason}",
                        LogMessageType.System);
                    skipReason = basisBlockReason;
                    return false;
                }

                if (_bot.ShouldLogDebug)
                {
                    _bot.SendBotLog(
                        $"📐 {pair.SecurityName}: basis signed={signedBasis:F3}% (min={minBasis:F3})",
                        LogMessageType.System);
                }
            }
            else if (CarryTradeEntrySpreadFilterLogic.ShouldBlockEntry(
                    _bot.EnableMaxEntryPriceSpreadFilter.ValueBool,
                    _bot.MaxEntryPriceSpreadPct.ValueDecimal,
                    askLong,
                    bidShort,
                    out decimal entrySpreadPct,
                    out string spreadBlockReason))
            {
                TryLogBasisShadowSkip(
                    pair,
                    coin,
                    askLong,
                    bidShort,
                    tLong,
                    tShort,
                    fundingLong,
                    fundingShort,
                    entrySpreadPct,
                    spreadBlockReason);
                _bot.SendBotLog(
                    $"⛔ {pair.SecurityName}: фильтр Max Entry Price Spread — {spreadBlockReason}",
                    LogMessageType.System);
                skipReason = $"спред цены {entrySpreadPct:F3}% выше лимита";
                return false;
            }

            bool isTradFi = _bot.IsTradFiCoinForHistory(pair.SecurityName);
            if (isTradFi)
            {
                _bot.GetTradFiOpenCounts(pair, out int openTradFiCount, out int otherOpenPairsCount);
                string longExId = _bot.ResolveExchangeIdByScreenerIndex(pair.LongExIdx);
                string shortExId = _bot.ResolveExchangeIdByScreenerIndex(pair.ShortExIdx);
                if (!TradFiTradabilityGate.CanEnterTradFi(
                        _bot.IsSkipTradFiPerpsOn,
                        isTradFiCoin: true,
                        isCommodity: _bot.IsCommodityTradFiCoin(pair.SecurityName),
                        nowUtc: DateTime.UtcNow,
                        bufferAfterOpenMinutes: _bot.TradFiEntryBufferAfterOpenMin.ValueInt,
                        bufferBeforeCloseMinutes: _bot.TradFiEntryBufferBeforeCloseMin.ValueInt,
                        openTradFiCount: openTradFiCount,
                        maxTradFiOpenPositions: _bot.MaxTradFiOpenPositions.ValueInt,
                        otherOpenPairsCount: otherOpenPairsCount,
                        blockTradFiWhenAnyOpen: false,
                        longExchangeId: longExId,
                        shortExchangeId: shortExId,
                        out string tradFiReason))
                {
                    _bot.SendBotLog(
                        $"⛔ {pair.SecurityName}: TradFi gate — {tradFiReason}",
                        LogMessageType.System);
                    skipReason = tradFiReason;
                    return false;
                }

                if (TradFiTradabilityGate.ShouldBlockByTradFiSpread(
                        isTradFiCoin: true,
                        skipTradFiPerps: _bot.IsSkipTradFiPerpsOn,
                        tradFiMaxEntryPriceSpreadPct: _bot.TradFiMaxEntryPriceSpreadPct.ValueDecimal,
                        askLong,
                        bidShort,
                        out decimal tradFiSpreadPct,
                        out string tradFiSpreadReason))
                {
                    _bot.SendBotLog(
                        $"⛔ {pair.SecurityName}: TradFi Max Entry Spread — {tradFiSpreadReason}",
                        LogMessageType.System);
                    skipReason = $"TradFi спред {tradFiSpreadPct:F3}% выше лимита";
                    return false;
                }

                bool longClosed = tLong?.Security?.State == SecurityStateType.Close;
                bool shortClosed = tShort?.Security?.State == SecurityStateType.Close;
                if (TradFiTradabilityGate.ShouldBlockByLegNotTrading(
                        isTradFiCoin: true,
                        longClosed,
                        shortClosed,
                        out string notTradingReason))
                {
                    _bot.SendBotLog(
                        $"⛔ {pair.SecurityName}: TradFi gate — {notTradingReason}",
                        LogMessageType.System);
                    skipReason = notTradingReason;
                    return false;
                }

                bool longActiv = tLong?.Security?.State == SecurityStateType.Activ;
                bool shortActiv = tShort?.Security?.State == SecurityStateType.Activ;
                bool longUnknown = tLong?.Security == null
                    || tLong.Security.State == SecurityStateType.UnKnown;
                bool shortUnknown = tShort?.Security == null
                    || tShort.Security.State == SecurityStateType.UnKnown;
                bool longBookOk = TradFiTradabilityGate.IsTabBookOk(
                    tLong?.PriceBestBid ?? 0m,
                    tLong?.PriceBestAsk ?? 0m);
                bool shortBookOk = TradFiTradabilityGate.IsTabBookOk(
                    tShort?.PriceBestBid ?? 0m,
                    tShort?.PriceBestAsk ?? 0m);
                if (TradFiTradabilityGate.ShouldBlockByLegsNotActivAndBook(
                        isTradFiCoin: true,
                        longActiv,
                        shortActiv,
                        longUnknown,
                        shortUnknown,
                        longBookOk,
                        shortBookOk,
                        out string activBookReason))
                {
                    _bot.SendBotLog(
                        $"⛔ {pair.SecurityName}: TradFi gate — {activBookReason}",
                        LogMessageType.System);
                    skipReason = activBookReason;
                    return false;
                }
            }

            if (!_bot.TryGetPairVolume(tLong, tShort, out decimal volume, out string volumeReason))
            {
                LogOpenSkip(
                    pair.SecurityName,
                    string.IsNullOrEmpty(volumeReason)
                        ? $"volume=0 (long {FormatTabRef(pair.LongExName, tLong)}, ask={tLong?.PriceBestAsk ?? 0})"
                        : volumeReason);
                skipReason = string.IsNullOrEmpty(volumeReason) ? "volume=0" : volumeReason;
                return false;
            }

            // Pre-check обеих ног: если объём округляется до 0 / ниже минимального лота биржи —
            // ордер будет отвергнут («Максимальный объём: 0») и останется осиротевшая противоположная нога.
            if (!LegAcceptsVolumeOnTab(tLong, volume, askLong, out string longVolReason))
            {
                LogOpenSkip(pair.SecurityName, $"long {pair.LongExName}: {longVolReason}");
                skipReason = "long volume";
                return false;
            }

            if (!LegAcceptsVolumeOnTab(tShort, volume, bidShort, out string shortVolReason))
            {
                LogOpenSkip(pair.SecurityName, $"short {pair.ShortExName}: {shortVolReason}");
                skipReason = "short volume";
                return false;
            }

            if (!CarryTradeVolumeValidator.LegVolumesMatchAfterRounding(
                    volume,
                    tLong.Security?.VolumeStep ?? 0m,
                    tLong.Security?.DecimalsVolume ?? 0,
                    tShort.Security?.VolumeStep ?? 0m,
                    tShort.Security?.DecimalsVolume ?? 0,
                    out decimal longLegVolume,
                    out decimal shortLegVolume))
            {
                skipReason = $"объём ног не совпадает (long={longLegVolume}, short={shortLegVolume})";
                LogOpenSkip(pair.SecurityName, skipReason);
                return false;
            }

            if (volume != longLegVolume)
            {
                volume = longLegVolume;
            }

            decimal pnl = basisThesis
                ? CalculateBasisNetEdgePct(pair, volume, tLong, tShort, fundingLong, fundingShort)
                : CalculatePairPnlWithFees(pair, volume, tLong, tShort);
            pair.EstimatedPnl = pnl;
            pair.EntryForecastPnlPct = pnl;
            pair.EntryLsAccountsShort = pair.LsRatioAccountsShort;
            pair.IsTradFiEntry = _bot.IsTradFiCoinForHistory(pair.SecurityName);
            if (_bot.PriorityMode.ValueString == CarryTradeOpenPriorityModes.Pnl)
            {
                pair.IsBestPnlEntry = true;
            }

            if (_bot.ShouldLogLegacyDebug)
            {
                LogPnlCheck(pair, volume, tLong, tShort, fundingLong, fundingShort, pnl);
            }

            if (pnl < _bot.MinPnlPercent.ValueDecimal)
            {
                string edgeLabel = basisThesis ? "BasisNet" : "PNL";
                _bot.SendBotLog(
                    $"❌ {pair.SecurityName} {edgeLabel} {pnl:F3}% < {_bot.MinPnlPercent.ValueDecimal}%",
                    LogMessageType.System);
                skipReason = basisThesis ? "BasisNet ниже минимума" : "PNL ниже минимума";
                return false;
            }

            bool hasLiquidity = OrderBookLiquidityAdapter.HasPairLiquidity(
                askLong,
                bidShort,
                _bot.SlippagePct.ValueDecimal,
                volume,
                tLong,
                tShort);

            string priorityMode = _bot.PriorityMode.ValueString;
            CarryTradeOpenPriorityResult priority;
            if (priorityMode == CarryTradeOpenPriorityModes.Tier)
            {
                priority = CarryTradeOpenPriorityEvaluator.EvaluateTier(
                    pnl,
                    _bot.MinPnlPercent.ValueDecimal,
                    askLong,
                    bidShort,
                    hasLiquidity);
            }
            else if (priorityMode == CarryTradeOpenPriorityModes.Score)
            {
                priority = CarryTradeOpenPriorityEvaluator.EvaluateScore(
                    pnl,
                    _bot.MinPnlPercent.ValueDecimal,
                    askLong,
                    bidShort,
                    hasLiquidity);
            }
            else if (priorityMode == CarryTradeOpenPriorityModes.Pnl)
            {
                priority = CarryTradeOpenPriorityEvaluator.EvaluatePnl(
                    pnl,
                    askLong,
                    bidShort,
                    hasLiquidity);
            }
            else
            {
                priority = new CarryTradeOpenPriorityResult
                {
                    Mode = CarryTradeOpenPriorityModes.Off,
                    TotalScore = 0,
                    PnlPct = pnl,
                    PriceLegSpreadPct = CarryTradeOpenPriorityEvaluator.CalculatePriceLegSpreadPct(askLong, bidShort),
                    HasBookLiquidity = hasLiquidity
                };
            }

            ApplyPriorityToPair(pair, priority);

            if (priorityMode != CarryTradeOpenPriorityModes.Off)
            {
                LogDebug($"🔍 {pair.SecurityName}: priority {priority.FormatBreakdown()}");
            }

            candidate = new CarryTradeOpenCandidate
            {
                Pair = pair,
                Pnl = pnl,
                Priority = priority
            };
            return true;
        }

        private static void ApplyPriorityToPair(CarryTradePair pair, CarryTradeOpenPriorityResult priority)
        {
            pair.OpenPriorityScore = priority.TotalScore;
            pair.OpenPriorityTier = priority.Tier ?? string.Empty;
            pair.PriceLegSpreadPct = priority.PriceLegSpreadPct;
            pair.HasBookLiquidity = priority.HasBookLiquidity;
            pair.PnlPriorityScore = priority.PnlScore;
            pair.SpreadPriorityScore = priority.SpreadScore;
            pair.LiquidityPriorityScore = priority.LiquidityScore;
        }

        /// <summary>
        /// Зафиксировать relaxed Best-PNL вход в текущем settlement: при смене settlement счётчик
        /// сбрасывается, иначе инкрементируется (лимит Max Best-PNL Entries With Open).
        /// </summary>
        private void RegisterBestPnlOpen(DateTime settlementUtc)
        {
            if (!CarryTradeOpeningRollbackLogic.IsBestPnlSettlementSlotTaken(
                    _shared.LastBestPnlBatchOpenSettlementUtc, settlementUtc))
            {
                _shared.BestPnlOpenCountInSettlement = 0;
            }

            _shared.LastBestPnlBatchOpenSettlementUtc = settlementUtc;
            _shared.BestPnlOpenCountInSettlement++;
        }

        private void ExecuteOpenPositions(List<CarryTradePair> pairs)
        {
            decimal slip = _bot.SlippagePct.ValueDecimal / 100m;

            foreach (var pair in pairs)
            {
                try
                {
                    _connections.ResolvePairTabs(pair, out BotTabSimple tLong, out BotTabSimple tShort);

                    if (tLong == null || tShort == null)
                    {
                        LogOpenSkip(
                            pair.SecurityName,
                            $"вкладка не найдена (long={FormatTabRef(pair.LongExName, tLong)}, " +
                            $"short={FormatTabRef(pair.ShortExName, tShort)})");
                        continue;
                    }

                    if (!TryGetLiveBookForEntry(tLong, tShort, out decimal askLong, out decimal bidShort, out string priceReason))
                    {
                        LogOpenSkip(pair.SecurityName, priceReason);
                        continue;
                    }

                    decimal volume;
                    if (!_bot.TryGetPairVolume(tLong, tShort, out volume, out string volumeReason))
                    {
                        LogOpenSkip(
                            pair.SecurityName,
                            string.IsNullOrEmpty(volumeReason) ? "volume=0 при открытии" : volumeReason);
                        continue;
                    }

                    if (TryGetBalanceFilterReason(tLong, out string longFilterReason))
                    {
                        LogOpenSkip(pair.SecurityName, $"long {pair.LongExName}: {longFilterReason}");
                        continue;
                    }

                    if (TryGetBalanceFilterReason(tShort, out string shortFilterReason))
                    {
                        LogOpenSkip(pair.SecurityName, $"short {pair.ShortExName}: {shortFilterReason}");
                        continue;
                    }

                    if (!LegAcceptsVolumeOnTab(tLong, volume, askLong, out string longVolReason))
                    {
                        LogOpenSkip(pair.SecurityName, $"long {pair.LongExName}: {longVolReason}");
                        continue;
                    }

                    if (!LegAcceptsVolumeOnTab(tShort, volume, bidShort, out string shortVolReason))
                    {
                        LogOpenSkip(pair.SecurityName, $"short {pair.ShortExName}: {shortVolReason}");
                        continue;
                    }

                    if (!CarryTradeVolumeValidator.LegVolumesMatchAfterRounding(
                            volume,
                            tLong.Security?.VolumeStep ?? 0m,
                            tLong.Security?.DecimalsVolume ?? 0,
                            tShort.Security?.VolumeStep ?? 0m,
                            tShort.Security?.DecimalsVolume ?? 0,
                            out decimal longLegVolume,
                            out decimal shortLegVolume))
                    {
                        LogOpenSkip(
                            pair.SecurityName,
                            $"объём ног не совпадает после округления (long={longLegVolume}, short={shortLegVolume})");
                        continue;
                    }

                    if (volume != longLegVolume)
                    {
                        volume = longLegVolume;
                    }

                    // Soft depth-gate: AvailableUsdt @slip ≥ k×order на обеих ногах (0 = выкл).
                    decimal minCover = _bot.MinBookDepthCover?.ValueDecimal ?? 0m;
                    if (minCover > 0m)
                    {
                        OrderBookPairDepth depthProbe = OrderBookLiquidityAdapter.MeasurePairDepth(
                            askLong,
                            bidShort,
                            _bot.SlippagePct.ValueDecimal,
                            volume,
                            tLong,
                            tShort);

                        int streak = pair.DepthCoverPassStreak;
                        if (CarryTradeBookDepthGateLogic.ShouldBlockEntryWithStreak(
                                minCover,
                                depthProbe,
                                _bot.DepthCoverPassPolls?.ValueInt
                                    ?? CarryTradeDepositGuardLogic.DefaultDepthCoverPassPolls,
                                ref streak,
                                out string depthReason))
                        {
                            pair.DepthCoverPassStreak = streak;
                            LogOpenSkip(pair.SecurityName, depthReason);
                            continue;
                        }

                        pair.DepthCoverPassStreak = 0;
                    }

                    pair.EntryPriceLong = askLong;
                    pair.EntryPriceShort = bidShort;
                    pair.OpenVolume = volume;
                    pair.EntryTime = DateTime.UtcNow;
                    _bot.CaptureEntryOiBaseline(pair, tLong, tShort);

                    // Гарантированно уникальный комментарий ставится в момент входа (а не при загрузке CSV),
                    // чтобы повторное открытие той же монеты не коллизировало по SignalTypeOpen при закрытии.
                    pair.UniqueComment = CarryTradeUniqueComment.Build(pair.SecurityName, pair.EntryTime);
                    _bot.RegisterCoinOpenForEntryLimit(pair.SecurityName, pair.EntryTime);

                    LogOpenSnapshot(pair, volume, tLong, tShort, askLong, bidShort);

                    if (_bot.UsePaperTrading.ValueBool)
                    {
                        pair.HasOpenPosition = true;
                        MarkPairTargetFunding(pair);
                        _bot.SendBotLog($"[PAPER] LONG {pair.SecurityName} @ {pair.LongExName} | SHORT @ {pair.ShortExName}", LogMessageType.Trade);
                    }
                    else
                    {
                        var posLong = tLong.BuyAtLimit(volume, askLong * (1m + slip), pair.UniqueComment);
                        if (posLong == null)
                        {
                            LogOpenSkip(
                                pair.SecurityName,
                                $"long ордер не создан на {tLong.Connector?.SecurityName} (ask={askLong}, vol={volume:F4})");
                            continue;
                        }

                        var posShort = tShort.SellAtLimit(volume, bidShort * (1m - slip), pair.UniqueComment);
                        if (posShort == null)
                        {
                            RollbackLongLeg(tLong, posLong, pair);
                            LogOpenSkip(
                                pair.SecurityName,
                                $"short ордер не создан на {tShort.Connector?.SecurityName} — long откат");
                            continue;
                        }

                        _lifecycle.RegisterLiveOpen(pair, tLong, tShort, posLong.Number, posShort.Number);
                        MarkPairTargetFunding(pair);
                        DateTime executeUtc = DateTime.UtcNow;
                        DateTime nextFunding = pair.TargetFundingUtc;
                        var executeLines = new List<string>
                        {
                            $"⚡ EXECUTE: {pair.SecurityName}",
                            $"📈 Long {FormatExchangeLabel(pair.LongExIdx, pair.LongExName)} | " +
                            $"📉 Short {FormatExchangeLabel(pair.ShortExIdx, pair.ShortExName)}",
                            CarryTradeSnapshotTime.FormatUserTimeLine(executeUtc, "🕐 время открытия:")
                        };

                        if (CarryTradeFundingTimeLogic.IsKnownFundingTime(nextFunding))
                        {
                            executeLines.Add(
                                $"⏰ ближайший funding: {CarryTradeSnapshotTime.FormatUtcAndMsk(nextFunding)}");
                        }

                        _bot.SendUserLog(string.Join("\n", executeLines));
                        _bot.SendBotLog($"EXECUTE: {pair.SecurityName}", LogMessageType.Trade);
                    }
                }
                catch (Exception ex)
                {
                    _bot.SendBotLog($"Ошибка открытия {pair.SecurityName}: {ex.Message}", LogMessageType.Error);
                }
            }

            _connections.EnsureAllOpenLegTabsConnected();
            _bot.Ui.UpdatePairsTable();
            _bot.SavePairsTable();
        }

        private static void MarkPairTargetFunding(CarryTradePair pair)
        {
            pair.TargetFundingUtc = FundingTimingLogic.GetNearestFutureFundingUtc(
                DateTime.UtcNow,
                pair.NextFundingTimeLong,
                pair.NextFundingTimeShort);
        }

        private void RollbackLongLeg(BotTabSimple tLong, Position posLong, CarryTradePair pair)
        {
            try
            {
                _lifecycle.SubmitCloseOrder(
                    tLong,
                    posLong,
                    "CarryTradeRollback",
                    posLong.OpenVolume,
                    forceMarket: false,
                    closingSinceUtc: DateTime.UtcNow);
                _bot.SendBotLog(
                    $"↩️ {pair.SecurityName}: откат long на {pair.LongExName} (short не открыт)",
                    LogMessageType.System);
            }
            catch (Exception ex)
            {
                _bot.SendBotLog(
                    $"⚠️ {pair.SecurityName}: не удалось откатить long — {ex.Message}",
                    LogMessageType.Error);
            }
        }

        private bool LegAcceptsVolumeOnTab(
            BotTabSimple tab,
            decimal volume,
            decimal price,
            out string reason)
        {
            reason = string.Empty;

            if (_bot.UsePaperTrading.ValueBool || tab == null || tab.EmulatorIsOn)
            {
                return true;
            }

            var security = tab.Security;
            if (security == null)
            {
                return true;
            }

            bool minInContractCurrency = security.MinTradeAmountType == MinTradeAmountType.C_Currency;
            return CarryTradeVolumeValidator.LegAcceptsVolume(
                volume,
                security.DecimalsVolume,
                security.MinTradeAmount,
                minInContractCurrency,
                price,
                out reason,
                security.VolumeStep);
        }

        private Position ResolvePositionByNumber(int exIdx, string coin, int posNumber)
        {
            if (posNumber <= 0)
            {
                return null;
            }

            var tab = _connections.GetTabOrFind(exIdx, coin);
            if (tab?.PositionsAll == null)
            {
                return null;
            }

            foreach (Position pos in CarryTradeJournalSnapshot.SnapshotPositions(tab.PositionsAll))
            {
                if (pos != null && pos.Number == posNumber)
                {
                    return pos;
                }
            }

            return null;
        }

        private void TryLogBasisShadowSkip(
            CarryTradePair pair,
            string coin,
            decimal askLong,
            decimal bidShort,
            BotTabSimple tLong,
            BotTabSimple tShort,
            decimal fundingLong,
            decimal fundingShort,
            decimal entrySpreadPct,
            string spreadBlockReason)
        {
            if (_bot.EnableBasisShadowLog == null || !_bot.EnableBasisShadowLog.ValueBool)
            {
                return;
            }

            DateTime nowUtc = DateTime.UtcNow;
            if (!CarryTradeBasisShadowThrottle.ShouldLog(
                    _lastBasisShadowLog,
                    _basisShadowLogSync,
                    coin,
                    BasisShadowLogThrottle,
                    nowUtc,
                    ThrottleMapRetention))
            {
                return;
            }

            decimal bidLong = tLong?.PriceBestBid ?? 0m;
            decimal askShort = tShort?.PriceBestAsk ?? 0m;
            decimal commissionLong = pair.LongExIdx >= 0 && pair.LongExIdx < _bot.CommissionPercents.Count
                ? _bot.CommissionPercents[pair.LongExIdx].ValueDecimal / 100m
                : 0.001m;
            decimal commissionShort = pair.ShortExIdx >= 0 && pair.ShortExIdx < _bot.CommissionPercents.Count
                ? _bot.CommissionPercents[pair.ShortExIdx].ValueDecimal / 100m
                : 0.001m;
            bool includeShort = CarryTradePnlLogic.ShouldSubtractShortLegFunding(
                pair.NextFundingTimeLong,
                pair.NextFundingTimeShort,
                _bot.FundingLegToleranceMinutes.ValueInt);
            string targetUtc = pair.TargetFundingUtc.Year > 1970
                ? pair.TargetFundingUtc.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss")
                : string.Empty;

            var row = CarryTradeBasisShadowStore.BuildSkipRow(
                coin,
                pair.LongExName,
                pair.ShortExName,
                askLong,
                bidShort,
                bidLong,
                askShort,
                fundingLong,
                fundingShort,
                volume: 1m,
                commissionLong,
                commissionShort,
                includeShort,
                _bot.MaxEntryPriceSpreadPct.ValueDecimal,
                _bot.BasisShadowMaxSanityPct.ValueDecimal,
                targetUtc,
                nowUtc);

            if (CarryTradeBasisShadowStore.TryAppend(row))
            {
                _bot.SendBotLog(
                    $"👻 {coin}: basis-shadow skip abs={entrySpreadPct:F3}% " +
                    $"priceOrientNet={row.PriceOrientNetPct:F3}% garbage={row.IsGarbage} " +
                    $"({spreadBlockReason})",
                    LogMessageType.System);
            }
        }

        private decimal CalculateBasisNetEdgePct(
            CarryTradePair pair,
            decimal volume,
            BotTabSimple tLong,
            BotTabSimple tShort,
            decimal fundingLong,
            decimal fundingShort)
        {
            if (tLong == null || tShort == null || volume <= 0m)
            {
                return 0m;
            }

            decimal askLong = tLong.PriceBestAsk;
            decimal bidShort = tShort.PriceBestBid;
            decimal bidLong = tLong.PriceBestBid;
            decimal askShort = tShort.PriceBestAsk;
            if (askLong <= 0m || bidShort <= 0m || bidLong <= 0m || askShort <= 0m)
            {
                return 0m;
            }

            decimal commissionLong = _bot.CommissionPercents[pair.LongExIdx].ValueDecimal / 100m;
            decimal commissionShort = _bot.CommissionPercents[pair.ShortExIdx].ValueDecimal / 100m;
            bool includeShort = CarryTradePnlLogic.ShouldSubtractShortLegFunding(
                pair.NextFundingTimeLong,
                pair.NextFundingTimeShort,
                _bot.FundingLegToleranceMinutes.ValueInt);

            decimal signedBasis = CarryTradeBasisSpreadLogic.CalculateSignedBasisPct(askLong, bidShort);
            decimal fundingPct = CarryTradeBasisSpreadLogic.EstimateFundingComponentPct(
                fundingLong,
                fundingShort,
                volume,
                askLong,
                bidShort,
                includeShort);
            decimal feesPct = CarryTradeBasisSpreadLogic.EstimateRoundTripFeesPct(
                volume,
                askLong,
                bidShort,
                bidLong,
                askShort,
                commissionLong,
                commissionShort);

            return CarryTradeBasisSpreadLogic.CalculateNetBasisEdgePct(signedBasis, fundingPct, feesPct);
        }

        private static bool TryGetEntryPrices(
            BotTabSimple tLong,
            BotTabSimple tShort,
            out decimal askLong,
            out decimal bidShort,
            out string reason)
        {
            askLong = tLong?.PriceBestAsk ?? 0m;
            bidShort = tShort?.PriceBestBid ?? 0m;

            if (tLong == null || tShort == null)
            {
                reason = "вкладка long/short не найдена";
                return false;
            }

            if (askLong <= 0)
            {
                reason = $"long {tLong.Connector?.SecurityName}: ask=0 (нет цены)";
                return false;
            }

            if (bidShort <= 0)
            {
                reason = $"short {tShort.Connector?.SecurityName}: bid=0 (нет цены)";
                return false;
            }

            reason = string.Empty;
            return true;
        }

        private static bool TryGetLiveBookForEntry(
            BotTabSimple tLong,
            BotTabSimple tShort,
            out decimal askLong,
            out decimal bidShort,
            out string reason)
        {
            if (!TryGetEntryPrices(tLong, tShort, out askLong, out bidShort, out reason))
            {
                return false;
            }

            decimal bidLong = tLong.PriceBestBid;
            decimal askShort = tShort.PriceBestAsk;
            if (CarryTradeDeadBookLogic.ShouldBlockEntry(
                    askLong, bidLong, askShort, bidShort, out string deadReason))
            {
                reason = deadReason;
                return false;
            }

            return true;
        }

        private decimal CalculatePairPnlWithFees(
            CarryTradePair pair,
            decimal volume,
            BotTabSimple tLong,
            BotTabSimple tShort)
        {
            if (tLong == null || tShort == null)
            {
                LogDebug(
                    $"🔍 {pair.SecurityName}: PnL=0 — вкладка не в кэше " +
                    $"(long={pair.LongExName} found={tLong != null}, short={pair.ShortExName} found={tShort != null})");
                return 0m;
            }

            decimal askLong = tLong.PriceBestAsk;
            decimal bidShort = tShort.PriceBestBid;
            decimal bidLong = tLong.PriceBestBid;
            decimal askShort = tShort.PriceBestAsk;

            if (askLong == 0 || bidShort == 0 || bidLong == 0 || askShort == 0)
            {
                LogDebug(
                    $"🔍 {pair.SecurityName}: PnL не считается — bid/ask=0 " +
                    $"(askL={askLong}, bidS={bidShort}, bidL={bidLong}, askS={askShort})");
                return 0m;
            }

            decimal commissionLong = _bot.CommissionPercents[pair.LongExIdx].ValueDecimal / 100m;
            decimal commissionShort = _bot.CommissionPercents[pair.ShortExIdx].ValueDecimal / 100m;

            decimal fundingLong = _shared.FundingCaches[pair.LongExIdx].TryGetValue(pair.SecurityName, out var fl) ? fl.CurrentValue : pair.FundingLong;
            decimal fundingShort = _shared.FundingCaches[pair.ShortExIdx].TryGetValue(pair.SecurityName, out var fs) ? fs.CurrentValue : pair.FundingShort;

            bool includeShortLegFunding = CarryTradePnlLogic.ShouldSubtractShortLegFunding(
                pair.NextFundingTimeLong,
                pair.NextFundingTimeShort,
                _bot.FundingLegToleranceMinutes.ValueInt);

            if (!includeShortLegFunding)
            {
                double diffMinutes = Math.Abs((pair.NextFundingTimeLong.ToUniversalTime() - pair.NextFundingTimeShort.ToUniversalTime()).TotalMinutes);
                _bot.SendBotLog(
                    $"ℹ️ {pair.SecurityName}: short leg funding ignored in PnL " +
                    $"(Δ{diffMinutes:F0} min ≥ {_bot.FundingLegToleranceMinutes.ValueInt}, hedge only)",
                    LogMessageType.System);
            }

            return CarryTradePnlLogic.CalculatePairPnlPercent(
                fundingLong,
                fundingShort,
                volume,
                askLong,
                bidShort,
                bidLong,
                askShort,
                commissionLong,
                commissionShort,
                includeShortLegFunding);
        }

        private bool IsBalanceFiltered(BotTabSimple tab)
        {
            return TryGetBalanceFilterReason(tab, out _);
        }

        private bool TryGetBalanceFilterReason(BotTabSimple tab, out string reason)
        {
            reason = string.Empty;

            if (tab == null)
            {
                reason = "вкладка null";
                return true;
            }

            if (!tab.IsConnected)
            {
                reason = "не подключена";
                return true;
            }

            if (!tab.IsReadyToTrade)
            {
                reason = "не ready to trade";
                return true;
            }

            if (_bot.UsePaperTrading.ValueBool || tab.EmulatorIsOn)
            {
                return false;
            }

            try
            {
                var poses = tab.Portfolio.GetPositionOnBoard();
                var usdt = poses?.FirstOrDefault(p => p.SecurityNameCode == "USDT");
                if (usdt == null || usdt.ValueCurrent == 0)
                {
                    reason = "нет USDT на счёте";
                    return true;
                }

                decimal exposure = 100m * usdt.ValueBlocked / usdt.ValueCurrent;
                if (exposure >= _bot.MaxPoses.ValueDecimal)
                {
                    reason = $"exposure {exposure:F1}% ≥ max {_bot.MaxPoses.ValueDecimal}%";
                    return true;
                }

                return false;
            }
            catch (Exception ex)
            {
                reason = $"ошибка портфеля: {ex.Message}";
                return true;
            }
        }

        private void LogOpenSnapshot(
            CarryTradePair pair,
            decimal volume,
            BotTabSimple tLong,
            BotTabSimple tShort,
            decimal askLong,
            decimal bidShort)
        {
            decimal slipPct = _bot.SlippagePct.ValueDecimal;
            OrderBookPairDepth bookDepth = OrderBookLiquidityAdapter.MeasurePairDepth(
                askLong,
                bidShort,
                slipPct,
                volume,
                tLong,
                tShort);

            string depthLog = OrderBookLiquidityHelper.FormatPairDepthLog(pair.SecurityName, bookDepth);
            if (!string.IsNullOrEmpty(depthLog))
            {
                _bot.SendBotLog(depthLog, LogMessageType.System);
            }

            decimal bidLong = tLong?.PriceBestBid ?? 0m;
            decimal askShort = tShort?.PriceBestAsk ?? 0m;
            if (bidLong <= 0m || askShort <= 0m)
            {
                return;
            }

            decimal fundingLong = _shared.FundingCaches[pair.LongExIdx].TryGetValue(pair.SecurityName, out var fl)
                ? fl.CurrentValue
                : pair.FundingLong;
            decimal fundingShort = _shared.FundingCaches[pair.ShortExIdx].TryGetValue(pair.SecurityName, out var fs)
                ? fs.CurrentValue
                : pair.FundingShort;

            bool includeShortLegFunding = CarryTradePnlLogic.ShouldSubtractShortLegFunding(
                pair.NextFundingTimeLong,
                pair.NextFundingTimeShort,
                _bot.FundingLegToleranceMinutes.ValueInt);

            decimal commissionLong = _bot.CommissionPercents[pair.LongExIdx].ValueDecimal / 100m;
            decimal commissionShort = _bot.CommissionPercents[pair.ShortExIdx].ValueDecimal / 100m;

            string priorityText = BuildPriorityText(pair, _bot.PriorityMode.ValueString);
            DateTime openUtc = DateTime.UtcNow;
            DateTime nextFunding = FundingTimingLogic.GetNearestFutureFundingUtc(
                openUtc,
                pair.NextFundingTimeLong,
                pair.NextFundingTimeShort);

            var snapshot = CarryTradeOpenSnapshotBuilder.Build(new CarryTradeOpenSnapshotInput
            {
                Coin = pair.SecurityName,
                LongExchange = FormatExchangeLabel(pair.LongExIdx, pair.LongExName),
                ShortExchange = FormatExchangeLabel(pair.ShortExIdx, pair.ShortExName),
                Volume = volume,
                FundingRateLong = fundingLong,
                FundingRateShort = fundingShort,
                AskLong = askLong,
                BidLong = bidLong,
                AskShort = askShort,
                BidShort = bidShort,
                CommissionLongFraction = commissionLong,
                CommissionShortFraction = commissionShort,
                IncludeShortLegFunding = includeShortLegFunding,
                PriorityText = priorityText,
                OpenTimeUtc = openUtc,
                NextFundingUtc = nextFunding,
                HasBookDepth = true,
                BookDepthSlippagePct = slipPct,
                LongBookDepthUsdt = bookDepth.Long.AvailableUsdt,
                ShortBookDepthUsdt = bookDepth.Short.AvailableUsdt,
                OrderNotionalUsdt = bookDepth.OrderLongUsdt + bookDepth.OrderShortUsdt
            });

            _bot.SendUserLog(CarryTradeOpenSnapshotBuilder.FormatTelegramMessage(snapshot));
        }

        private decimal ResolveShortLegLsAccountsForSqueeze(CarryTradePair pair, string coin)
        {
            decimal csvLs = CarryTradeLegMetricsLogic.GetShortLegLsAccounts(pair);

            if (pair.ShortExIdx < 0 || pair.ShortExIdx >= _bot.ExchangeIds.Count)
            {
                return csvLs;
            }

            string exchangeId = _bot.ExchangeIds[pair.ShortExIdx].ValueString?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(exchangeId))
            {
                return csvLs;
            }

            string stdSymbol = FundingSymbolNormalizer.ToStandardSymbol(
                CoinNameNormalizer.GetBaseCoinFromSignalSymbol(coin, _bot.SuffixesToStrip.ValueString) + "/USDT");

            DateTime nowUtc = DateTime.UtcNow;
            bool hubHit = MarketMetricsHub.TryGet(
                exchangeId,
                "ls_acct",
                stdSymbol,
                MarketMetricsHub.TtlLsRatioSec,
                out decimal hubLs);
            if (!hubHit
                && MarketMetricsHub.IsLsStaleRevalidateExchange(exchangeId)
                && MarketMetricsHub.TryGetAllowStale(
                    exchangeId,
                    "ls_acct",
                    stdSymbol,
                    MarketMetricsHub.TtlLsRatioSec,
                    MarketMetricsHub.TtlLsStaleWhileRevalidateSec,
                    out hubLs,
                    out _))
            {
                hubHit = true;
            }
            bool hostInBackoff = ExchangeRestThrottle.IsInBackoff(exchangeId, nowUtc, out _);
            bool inOpenWindow = ExchangeRestThrottle.OpenWindowGuardEnabled &&
                ExchangeRestThrottle.IsInOpenWindow(
                    nowUtc,
                    ExchangeRestThrottle.FundingIntervalHours,
                    ExchangeRestThrottle.OpenWindowPre,
                    ExchangeRestThrottle.OpenWindowPost);

            if (CarryTradeLiveMetricFetchGate.ShouldSkipLiveRest(
                    hubHit,
                    hostInBackoff,
                    inOpenWindow,
                    hasCsvFallback: csvLs > 0m))
            {
                decimal skippedLive = hubHit ? hubLs : 0m;
                return CarryTradeLegMetricsLogic.ResolveShortLegLsAccountsForEntry(pair, skippedLive);
            }

            var fetchOptions = new FundingRestFetchOptions
            {
                RequestDelayMs = 0,
                TimeoutSeconds = 8,
                FetchMarketMetrics = false
            };

            decimal liveLs;
            using (ExchangeRestThrottle.BeginSource("entry-squeeze-ls"))
            {
                liveLs = ExchangeMarketMetricsFetcher.TryFetchLsRatioAccounts(
                    exchangeId,
                    stdSymbol,
                    fetchOptions);
            }

            decimal resolved = CarryTradeLegMetricsLogic.ResolveShortLegLsAccountsForEntry(pair, liveLs);

            if (_bot.ShouldLogDebug && liveLs > 0m && Math.Abs(liveLs - csvLs) >= 0.05m)
            {
                _bot.SendBotLog(
                    $"📊 {pair.SecurityName}: L/S short live={liveLs:F2} (CSV={csvLs:F2}) @ {exchangeId}",
                    LogMessageType.System);
            }

            return resolved;
        }

        private string FormatExchangeLabel(int exchangeIdx, string fallbackTabName)
        {
            if (exchangeIdx >= 0 && exchangeIdx < _bot.ExchangeIds.Count)
            {
                return CarryTradeSnapshotFormatting.FormatExchangeId(
                    _bot.ExchangeIds[exchangeIdx].ValueString,
                    fallbackTabName);
            }

            return CarryTradeSnapshotFormatting.FormatExchangeId(string.Empty, fallbackTabName);
        }

        private static string BuildPriorityText(CarryTradePair pair, string priorityMode)
        {
            if (priorityMode == CarryTradeOpenPriorityModes.Pnl)
            {
                return $"best pnl {pair.EstimatedPnl:F3}%";
            }

            if (!string.IsNullOrEmpty(pair.OpenPriorityTier))
            {
                return $"tier {pair.OpenPriorityTier}, score {pair.OpenPriorityScore}";
            }

            if (pair.OpenPriorityScore > 0 ||
                pair.PnlPriorityScore > 0 ||
                pair.SpreadPriorityScore > 0 ||
                pair.LiquidityPriorityScore > 0)
            {
                return
                    $"score {pair.OpenPriorityScore} (pnl {pair.PnlPriorityScore}, spread {pair.SpreadPriorityScore}, liq {pair.LiquidityPriorityScore})";
            }

            return "off";
        }

        private void LogPnlCheck(
            CarryTradePair pair,
            decimal volume,
            BotTabSimple tLong,
            BotTabSimple tShort,
            decimal fundingLong,
            decimal fundingShort,
            decimal pnl)
        {
            decimal askLong = tLong.PriceBestAsk;
            decimal bidShort = tShort.PriceBestBid;
            decimal bidLong = tLong.PriceBestBid;
            decimal askShort = tShort.PriceBestAsk;
            bool includeShortLegFunding = CarryTradePnlLogic.ShouldSubtractShortLegFunding(
                pair.NextFundingTimeLong,
                pair.NextFundingTimeShort,
                _bot.FundingLegToleranceMinutes.ValueInt);
            decimal commissionLong = _bot.CommissionPercents[pair.LongExIdx].ValueDecimal / 100m;
            decimal commissionShort = _bot.CommissionPercents[pair.ShortExIdx].ValueDecimal / 100m;

            var breakdown = CarryTradePnlLogic.CalculatePnlBreakdown(
                fundingLong,
                fundingShort,
                volume,
                askLong,
                bidShort,
                bidLong,
                askShort,
                commissionLong,
                commissionShort,
                includeShortLegFunding);

            decimal csvSpread = pair.FundingShort - pair.FundingLong;
            _bot.SendBotLog(breakdown.FormatCheckLog(pair.SecurityName, csvSpread), LogMessageType.System);
        }

        private bool ShouldLogLegNotReady(string coin)
        {
            if (string.IsNullOrWhiteSpace(coin))
            {
                return false;
            }

            DateTime now = DateTime.UtcNow;
            if (_lastLegNotReadyLog.TryGetValue(coin, out DateTime last) &&
                (now - last) < LegNotReadyLogThrottle)
            {
                return false;
            }

            _lastLegNotReadyLog[coin] = now;
            return true;
        }

        private static bool TryResolveSettlementUtcForOpenGuard(
            CarryTradePair pair,
            DateTime now,
            out DateTime settlementUtc)
        {
            if (pair.TargetFundingUtc.Year > 1970)
            {
                settlementUtc = pair.TargetFundingUtc.ToUniversalTime();
                return true;
            }

            settlementUtc = FundingTimingLogic.GetNearestFutureFundingUtc(
                now,
                pair.NextFundingTimeLong,
                pair.NextFundingTimeShort);
            return settlementUtc.Year > 1970;
        }

        private void LogDebug(string message)
        {
            if (_bot.ShouldLogDebug)
            {
                _bot.SendBotLog(message, LogMessageType.System);
            }
        }

        private void LogOpenSkip(string coin, string reason)
        {
            _bot.SendBotLog($"⚠️ {coin}: открытие пропущено — {reason}", LogMessageType.System);
        }

        private static string FormatTabRef(string exchangeName, BotTabSimple tab)
        {
            if (tab?.Connector == null)
            {
                return $"{exchangeName}:нет";
            }

            return $"{exchangeName}:{tab.Connector.SecurityName}";
        }
    }
}
