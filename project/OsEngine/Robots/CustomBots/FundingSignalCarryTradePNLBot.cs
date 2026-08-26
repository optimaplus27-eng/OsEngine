/**
 * FundingSignalCarryTradePNLBot — наследник FundingSignalCarryTradeBot.
 *
 * Двухфазная логика закрытия (v1.2+):
 *  1) После funding settlement считаем PNL_funding по текущим Ask/Bid и settled-ставкам.
 *     Если PNL_funding ≥ 0 — держим позицию (может пережить несколько часов).
 *  2) Если PNL_funding < 0 — включается armed-режим: закрытие при PNL_trading > 0
 *     или безусловно до «PNL Exit Before Minute Of Hour» UTC-часа (default :50).
 *
 * v1.3: Telegram-отчёт после settlement (сводный, без детализации по монетам).
 * v1.3.2: наследует core v1.6.17 — post-CSV diff-only connect (warm overlap не переподключается).
 * v1.3.133: GWEI — no ArmedProfit on entry/center fallback; skip ARM on dead book; Dead Book default 15m.
 * v1.3.134: DealController Load/Save retry on sharing violation (screener tab recreate).
 * v1.3.135: WAL/OKX orphan harden — rebind + block clear on exchange residual + flatten.
 * v1.3.136: ComparePositionsModule orphan → Error log + User (Telegram).
 * v1.3.137: flatten residual — CloseAtMarket / reduceOnly по фактическому слоту, без открытия второй стороны.
 * v1.3.138: flatten hybrid — journal + один слот limit chase 20s, иначе market reduceOnly.
 * v1.3.139: emergency leftover — pin dual-side / flatten-signal вкладок, market reduceOnly без UniqueComment.
 * v1.3.144: core v1.6.155 — restore Done-истории не в Active (COTI #863 ghost).
 * v1.3.142: core v1.6.153 — Bitget L/S только BitgetLsOwner (очередь + crawler 2с).
 * v1.3.141: core v1.6.152 — Bitget/OKX L/S last-good 15 мин; open-gate Bitget 429 при живых стаканах.
 * v1.3.140: journal leftover при PositionsOnBoard=0 — DeletePosition, без ордера на биржу.
 * v1.3.147: HOLD Mark Move 6% + Adverse Basis 1%; core v1.6.160 Max Notional 80 / depth 3 polls / 24h incident block.
 */
using System;
using System.Collections.Generic;
using System.Linq;
using OsEngine.Entity;
using OsEngine.Logging;
using OsEngine.OsTrader.Panels;
using OsEngine.OsTrader.Panels.Attributes;
using OsEngine.OsTrader.Panels.Tab;
using OsEngine.Robots.Arbitrage.FundingSignals;

namespace OsEngine.Robots.Arbitrage
{
    [Bot("FundingSignalCarryTradePNLBot")]
    public class FundingSignalCarryTradePNLBot : FundingSignalCarryTradeBot
    {
        private const string PnlBotName = "FundingSignalCarryTradePNLBot";
        private const int ArmedStuckAfterMinutes = 5;

        // Settled rate по ноге стабильно не приходит (TradFi/односторонний перп):
        // после grace принимаем частичные ставки (missing leg = 0), чтобы gate не залипал.
        private const int SettlementRateFallbackGraceMinutes = 10;
        // Троттлинг диагностики ожидания settled rate (до fallback) — 1 строка / N мин на пару.
        private static readonly TimeSpan SettlementRateWaitLogThrottle = TimeSpan.FromMinutes(5);

        internal override string ExecutorDisplayVersion =>
            $"{FundingSignalPnlBotVersion.Version} ({FundingSignalBotVersion.LogName} {FundingSignalBotVersion.Version})";

        internal override bool UsesPnlExit => true;

        private StrategyParameterInt _pnlExitBeforeMinuteOfHour;
        private StrategyParameterInt _maxHoldHours;
        private StrategyParameterInt _deadBookForceCloseMinutes;
        private StrategyParameterBool _enableOiCascadeExit;
        private StrategyParameterBool _enableOiCascadeEntryFilter;
        private StrategyParameterDecimal _oiCascadeDropPct;
        private StrategyParameterInt _oiCascadeLookbackHours;
        private StrategyParameterInt _oiCascadeSampleIntervalMin;
        private StrategyParameterDecimal _markMoveStopPct;
        private StrategyParameterDecimal _adverseBasisStopPct;

        private readonly Dictionary<string, ArmedExitDiagnostics> _armedExitDiagnostics =
            new Dictionary<string, ArmedExitDiagnostics>(StringComparer.OrdinalIgnoreCase);

        private bool _fundingLedgerStartupRestoreDone;
        private FundingSignalCarryTradePnlReportUi _pnlReportUi;
        private readonly List<CarryTradeOpenSnapshot> _pendingSettlementSnapshots = new List<CarryTradeOpenSnapshot>();

        private sealed class ArmedExitDiagnostics
        {
            public DateTime PriceUnknownSinceUtc = DateTime.MinValue;
            public DateTime LastStuckLogUtc = DateTime.MinValue;
            public DateTime LastBookReconnectUtc = DateTime.MinValue;
            // Троттлинг повторяющихся armed-диагностик при пустом стакане/offline-ноге.
            public DateTime LastFundingMarkFallbackLogUtc = DateTime.MinValue;
            public DateTime LastArmedExitFallbackLogUtc = DateTime.MinValue;
        }

        // Armed-диагностики (пустой стакан / mark=entry) повторяются каждый poll — троттлим на монету.
        private static readonly TimeSpan ArmedFallbackLogThrottle = TimeSpan.FromMinutes(5);

        private ArmedExitDiagnostics GetArmedDiag(CarryTradePair pair)
        {
            string key = pair?.SecurityName ?? string.Empty;
            if (!_armedExitDiagnostics.TryGetValue(key, out ArmedExitDiagnostics diag))
            {
                diag = new ArmedExitDiagnostics();
                if (!string.IsNullOrWhiteSpace(key))
                {
                    _armedExitDiagnostics[key] = diag;
                }
            }

            return diag;
        }

        private static bool ThrottlePassed(ref DateTime lastUtc, DateTime now, TimeSpan interval)
        {
            if (lastUtc != DateTime.MinValue && (now - lastUtc) < interval)
            {
                return false;
            }

            lastUtc = now;
            return true;
        }

        public FundingSignalCarryTradePNLBot(string name, StartProgram startProgram)
            : base(name, startProgram)
        {
            if (startProgram is StartProgram.IsOsOptimizer or StartProgram.IsTester)
            {
                return;
            }

            _pnlExitBeforeMinuteOfHour = CreateParameter("PNL Exit Before Minute Of Hour", 50, 1, 59, 1, "Settings");
            // 0 = off. Caps HOLD while funding stays green (TLM 25–28.07 hung without this).
            _maxHoldHours = CreateParameter("Max Hold (hours)", 24, 0, 168, 1, "Settings");
            // 0 = off. Dead ask/bid while open (HOLD) longer than N min → force close.
            _deadBookForceCloseMinutes = CreateParameter("Dead Book Force Close (min)", 15, 0, 1440, 5, "Settings");
            _enableOiCascadeExit = CreateParameter("Enable OI Cascade Exit", true, "Exit");
            _enableOiCascadeEntryFilter = CreateParameter(
                "Enable OI Cascade Entry Filter", true, "Open Filters");
            _oiCascadeDropPct = CreateParameter("OI Cascade Drop %", 15m, 5m, 50m, 1m, "Exit");
            _oiCascadeLookbackHours = CreateParameter("OI Cascade Lookback (hours)", 1, 1, 6, 1, "Exit");
            _oiCascadeSampleIntervalMin = CreateParameter("OI Cascade Sample Interval (min)", 5, 1, 60, 1, "Exit");
            _markMoveStopPct = CreateParameter(
                "Mark Move Stop %",
                CarryTradeDepositGuardLogic.DefaultMarkMoveStopPct,
                0m,
                20m,
                0.5m,
                "Exit");
            _adverseBasisStopPct = CreateParameter(
                "Adverse Basis Stop %",
                CarryTradeDepositGuardLogic.DefaultAdverseBasisStopPct,
                0m,
                5m,
                0.1m,
                "Exit");
            ParamGuiSettings.Title = "Funding Signal Carry Trade PNL Bot";
            CarryTradeParameterUiHints.Apply(ParamGuiSettings, isPnlExecutor: true);

            SendBotLog(
                $"✅ {FundingSignalPnlBotVersion.BotName} v{FundingSignalPnlBotVersion.Version} инициализирован — " +
                $"двухфазный выход: PNL_funding gate после settlement, затем PNL_trading>0 " +
                $"(дедлайн :{_pnlExitBeforeMinuteOfHour.ValueInt:D2} UTC); " +
                $"Max Hold={_maxHoldHours.ValueInt}h; DeadBook={_deadBookForceCloseMinutes.ValueInt}m; " +
                $"OI cascade exit ({_oiCascadeDropPct.ValueDecimal:F0}% since entry / entry-filter " +
                $"{(_enableOiCascadeEntryFilter.ValueBool ? "On" : "Off")}); " +
                $"MarkStop={_markMoveStopPct.ValueDecimal:F0}%; BasisStop={_adverseBasisStopPct.ValueDecimal:F1}%; " +
                $"post-settlement отчёт в Telegram; " +
                $"funding ledger {CarryTradeFundingLedgerStore.DefaultDirectory}; " +
                $"CSV/connect: {FundingSignalBotVersion.LogName} v{FundingSignalBotVersion.Version} (diff-only warm)",
                LogMessageType.System);

            DeleteEvent += OnPnlBotDelete;

            _pnlReportUi = new FundingSignalCarryTradePnlReportUi(this);
            _pnlReportUi.CreateTab();
        }

        private void OnPnlBotDelete()
        {
            _armedExitDiagnostics.Clear();
            _pnlReportUi?.DisposeUi();
            _pnlReportUi = null;
        }

        protected override void OnBeforeClosePairsCheck(DateTime nowUtc)
        {
            EnsureFundingLedgersRestoredForOpenPairs();
            PruneArmedExitDiagnostics();
            TryRefreshOiCascadeForOpenPairs(nowUtc);
            ReportThrottle429Sources(nowUtc);
            base.OnBeforeClosePairsCheck(nowUtc);
        }

        // Диагностика: раз в 60с сбрасываем process-wide агрегат 429 (Throttle429LogReporter).
        private DateTime _lastThrottle429ReportUtc = DateTime.MinValue;

        private void ReportThrottle429Sources(DateTime nowUtc)
        {
            if (Throttle429LogReporter.TryBuild(nowUtc, ref _lastThrottle429ReportUtc, out string message))
            {
                SendBotLog(message, LogMessageType.System);
            }
        }

        internal static void DeleteFundingLedgerForPair(CarryTradePair pair)
        {
            if (pair == null || string.IsNullOrWhiteSpace(pair.UniqueComment))
            {
                return;
            }

            CarryTradeFundingLedgerStore.TryDelete(pair.UniqueComment, CarryTradeFundingLedgerStore.DefaultDirectory);
            CarryTradeFundingAccumulatorLogic.ResetPairFundingTotals(pair);
        }

        internal override void OnPairPositionFullyClosed(CarryTradePair pair)
        {
            CarryTradeTradeHistoryArchiver.TryArchiveOnClose(this, pair);
            DeleteFundingLedgerForPair(pair);
            base.OnPairPositionFullyClosed(pair);
        }

        private void EnsureFundingLedgersRestoredForOpenPairs()
        {
            if (_fundingLedgerStartupRestoreDone)
            {
                return;
            }

            _fundingLedgerStartupRestoreDone = true;
            foreach (CarryTradePair pair in Connections.GetActiveTradePairsSnapshot())
            {
                if (!OpenPositionConnectionPolicy.PairHasOpenLegs(pair) &&
                    !pair.TradingExitArmed &&
                    string.IsNullOrWhiteSpace(pair.UniqueComment))
                {
                    continue;
                }

                if (CarryTradeFundingLedgerStore.TryRestorePair(pair, CarryTradeFundingLedgerStore.DefaultDirectory) &&
                    ShouldLogDebug)
                {
                    SendBotLog(
                        $"♻️ Funding ledger: {pair.SecurityName} restored net={pair.AccumulatedFundingNetUsdt:F4} " +
                        $"({pair.FundingSettlementCount} settlement)",
                        LogMessageType.System);
                }
            }
        }

        private void EnsureFundingLedgerRestored(CarryTradePair pair)
        {
            if (pair == null || string.IsNullOrWhiteSpace(pair.UniqueComment))
            {
                return;
            }

            if (pair.FundingSettlementCount > 0 || pair.AccumulatedFundingNetUsdt != 0m)
            {
                return;
            }

            CarryTradeFundingLedgerStore.TryRestorePair(pair, CarryTradeFundingLedgerStore.DefaultDirectory);
        }

        protected override bool ShouldCloseOpenPair(CarryTradePair pair, DateTime now, out string reason)
        {
            reason = string.Empty;

            if (CarryTradeOpeningRollbackLogic.ShouldCloseRollbackResidual(
                    pair.OpenRollbackAttemptedUtc,
                    pair.PosLong,
                    pair.PosShort,
                    pair.HasOpenPosition))
            {
                reason = "opening rollback residual";
                SendBotLog(
                    $"🛑 {pair.SecurityName}: форс-закрытие остатка opening-rollback " +
                    $"(long#{pair.PosLong} short#{pair.PosShort})",
                    LogMessageType.System);
                pair.FundingOpenWindowMissed = true;
                return true;
            }

            if (CarryTradeRecoveryCloseLogic.ShouldForceCloseSingleLeg(
                    pair.IsRecoveryOnly,
                    pair.PosLong,
                    pair.PosShort))
            {
                // WAL/OKX 15.08: journal short пропал после Connect batch — сначала rebind.
                if (PositionLifecycle.TryRebindMissingJournalLegs(pair) &&
                    CarryTradeRecoveryCloseLogic.ShouldDeferSingleLegForceClose(
                        wouldForceCloseSingleLeg: true,
                        missingLegReboundFromJournal: true))
                {
                    return false;
                }

                bool exchangeResidual = PositionLifecycle.HasMissingSideExchangeResidual(pair);
                reason = exchangeResidual
                    ? "recovery single-leg orphan + exchange residual"
                    : "recovery single-leg orphan";
                SendBotLog(
                    $"🛑 {pair.SecurityName}: форс-закрытие сироты recovery " +
                    $"(long#{pair.PosLong} short#{pair.PosShort}" +
                    (exchangeResidual ? "; exchange residual" : string.Empty) + ")",
                    LogMessageType.System);
                pair.FundingOpenWindowMissed = true;
                return true;
            }

            if (TryForceCloseTradFiHalt(pair, now, out reason))
            {
                return true;
            }

            bool oiGrace = CarryTradeOiCascadeExitLogic.IsWithinPostOpenGrace(
                CarryTradeOpeningInProgressLogic.IsOpeningInProgress(pair),
                pair.EntryTime,
                now);

            string oiReason = string.Empty;
            bool oiTriggered = !oiGrace &&
                CarryTradeOiCascadeExitLogic.ShouldForceExit(
                    _enableOiCascadeExit.ValueBool,
                    _oiCascadeDropPct.ValueDecimal,
                    pair.OiChangeLookbackLongKnown,
                    pair.OiChangeLookbackPctLong,
                    pair.OiChangeLookbackShortKnown,
                    pair.OiChangeLookbackPctShort,
                    CarryTradeOiCascadeExitLogic.FormatLookbackLabel(
                        pair.OiChangeFromEntryBaseline,
                        _oiCascadeLookbackHours.ValueInt),
                    out oiReason);

            if (CarryTradeOiCascadeExitLogic.ShouldDeferOiExitUntilFirstSettlement(
                    oiTriggered,
                    pair.FundingSettlementCount))
            {
                if (ShouldLogDebug)
                {
                    SendBotLog(
                        $"⏳ {pair.SecurityName}: OI cascade отложен до 1-го settlement — {oiReason}",
                        LogMessageType.System);
                }
            }
            else if (CarryTradeOiCascadeExitLogic.ShouldApplyOiCascadeExit(
                         oiTriggered,
                         pair.FundingSettlementCount))
            {
                reason = oiReason;
                SendBotLog($"🌊 {pair.SecurityName}: OI cascade exit — {oiReason}", LogMessageType.System);
                pair.FundingOpenWindowMissed = true;
                return true;
            }

            int exitBeforeMinute = _pnlExitBeforeMinuteOfHour?.ValueInt ?? 50;

            if (CarryTradeClosePnlLogic.ShouldForceCloseMaxHoldHours(
                    pair.EntryTime,
                    now,
                    _maxHoldHours?.ValueInt ?? 0,
                    out string maxHoldReason))
            {
                reason = maxHoldReason;
                SendBotLog($"⏰ {pair.SecurityName}: {maxHoldReason}", LogMessageType.System);
                pair.FundingOpenWindowMissed = true;
                return true;
            }

            if (TryForceCloseDeadBookWhileOpen(pair, now, out string deadBookReason))
            {
                reason = deadBookReason;
                SendBotLog($"⏰ {pair.SecurityName}: {deadBookReason}", LogMessageType.System);
                pair.FundingOpenWindowMissed = true;
                return true;
            }

            if (TryForceCloseDepositGuards(pair, out string depositReason))
            {
                reason = depositReason;
                SendBotLog($"🛡️ {pair.SecurityName}: {depositReason}", LogMessageType.System);
                pair.FundingOpenWindowMissed = true;
                return true;
            }

            if (!pair.TradingExitArmed)
            {
                TryProcessFundingSettlementGate(pair, now);
                if (!pair.TradingExitArmed)
                {
                    return false;
                }
            }

            bool tradingKnown = TryCalculateTradePnl(
                pair, out decimal tradingPnl, out string tradingReason, out string fallbackKind);

            if (!tradingKnown)
            {
                LogArmedStuckIfNeeded(pair, now, exitBeforeMinute, tradingReason);

                DateTime priceUnknownSince = pair.TradingExitArmedUtc;
                if (_armedExitDiagnostics.TryGetValue(pair.SecurityName, out ArmedExitDiagnostics stuckDiag) &&
                    stuckDiag.PriceUnknownSinceUtc.Year > 1970)
                {
                    priceUnknownSince = stuckDiag.PriceUnknownSinceUtc;
                }

                if (CarryTradeClosePnlLogic.ShouldForceCloseArmedPriceUnknown(
                        priceUnknownSince,
                        now,
                        ArmedStuckAfterMinutes,
                        out string forceReason))
                {
                    reason = forceReason;
                    SendBotLog($"⏰ {pair.SecurityName}: {forceReason}", LogMessageType.System);
                    pair.FundingOpenWindowMissed = true;
                    return true;
                }

                if (ShouldLogDebug)
                {
                    SendBotLog(
                        $"🔍 {pair.SecurityName}: PNL_trading не рассчитан (armed) — {tradingReason}",
                        LogMessageType.System);
                }
            }
            else
            {
                ClearArmedExitDiagnostics(pair.SecurityName);
            }

            bool nextFundingKnown = TryEstimateUpcomingFundingNet(
                pair, out decimal expectedNextFundingNet, out string fundingEstReason);

            bool shouldClose = CarryTradeClosePnlLogic.ShouldCloseWhenArmed(
                pair.TradingExitArmedUtc,
                now,
                exitBeforeMinute,
                tradingPnl,
                tradingKnown,
                expectedNextFundingNet,
                nextFundingKnown,
                pair.ArmedDeadlineDeferUntilUtc,
                allowArmedProfitClose: !CarryTradeClosePnlLogic.IsEntryOrCenterFallback(fallbackKind),
                out reason,
                out bool deferredDeadline);

            if (deferredDeadline)
            {
                pair.ArmedDeadlineDeferUntilUtc =
                    CarryTradeClosePnlLogic.GetNextArmedDeadlineUtc(now, exitBeforeMinute);
                SendBotLog($"↪️ {pair.SecurityName}: {reason}", LogMessageType.System);
                if (!nextFundingKnown && ShouldLogDebug)
                {
                    SendBotLog(
                        $"🔍 {pair.SecurityName}: funding estimate — {fundingEstReason}",
                        LogMessageType.System);
                }

                return false;
            }

            if (shouldClose)
            {
                pair.FundingOpenWindowMissed = true;
                pair.ArmedDeadlineDeferUntilUtc = DateTime.MinValue;
            }

            return shouldClose;
        }

        /// <summary>
        /// Ожидаемый net funding на ближайший settlement (без round-trip комиссий) —
        /// для сравнения с убытком немедленного close на :50.
        /// </summary>
        private bool TryEstimateUpcomingFundingNet(
            CarryTradePair pair,
            out decimal netUsdt,
            out string reason)
        {
            netUsdt = 0m;
            reason = string.Empty;

            if (pair == null || pair.OpenVolume <= 0m)
            {
                reason = "нет объёма";
                return false;
            }

            EnsureArmedPairMarketData(pair);

            Connections.ResolvePairTabs(pair, out BotTabSimple tLong, out BotTabSimple tShort);
            if (tLong == null || tShort == null)
            {
                reason = "вкладки ног не найдены";
                return false;
            }

            if (!CarryTradePairCoinGuard.TryGetCoin(pair, out string coin))
            {
                coin = pair.SecurityName;
            }

            DateTime now = DateTime.UtcNow;
            Connections.UpdateFundingFromOsEngine(tLong, coin, pair.LongExIdx, now);
            Connections.UpdateFundingFromOsEngine(tShort, coin, pair.ShortExIdx, now);

            decimal rateLong = tLong.Funding != null
                ? CarryTradePnlLogic.FromOsEngineValue(tLong.Funding.CurrentValue)
                : pair.FundingLong;
            decimal rateShort = tShort.Funding != null
                ? CarryTradePnlLogic.FromOsEngineValue(tShort.Funding.CurrentValue)
                : pair.FundingShort;

            if (rateLong == 0m && rateShort == 0m && pair.FundingLong == 0m && pair.FundingShort == 0m)
            {
                reason = "нет ставки funding";
                return false;
            }

            if (!CarryTradeClosePnlLogic.TryResolveFundingMarkPrices(
                    tLong.PriceBestAsk,
                    tShort.PriceBestBid,
                    tLong.PriceCenterMarketDepth,
                    tShort.PriceCenterMarketDepth,
                    pair.EntryPriceLong,
                    pair.EntryPriceShort,
                    out decimal askLong,
                    out decimal bidShort,
                    out string priceFallback))
            {
                reason = $"нет стакана (askL={tLong.PriceBestAsk}, bidS={tShort.PriceBestBid})";
                return false;
            }

            if (!string.IsNullOrEmpty(priceFallback) && ShouldLogDebug)
            {
                ArmedExitDiagnostics diag = GetArmedDiag(pair);
                if (ThrottlePassed(ref diag.LastFundingMarkFallbackLogUtc, DateTime.UtcNow, ArmedFallbackLogThrottle))
                {
                    SendBotLog(
                        $"ℹ️ {pair.SecurityName}: funding mark fallback ({priceFallback})",
                        LogMessageType.System);
                }
            }

            bool includeShort = CarryTradePnlLogic.ShouldSubtractShortLegFunding(
                pair.NextFundingTimeLong,
                pair.NextFundingTimeShort,
                FundingLegToleranceMinutes.ValueInt);

            CarryTradeFundingSettlementAmounts amounts =
                CarryTradeFundingAccumulatorLogic.ComputeSettlementAmounts(
                    pair.OpenVolume,
                    rateLong,
                    rateShort,
                    askLong,
                    bidShort,
                    includeShort);

            netUsdt = amounts.NetUsdt;
            return true;
        }

        /// <summary>
        /// После прохождения settlement пересчитывает PNL_funding, шлёт Telegram-отчёт
        /// и либо держит позицию (сдвиг TargetFundingUtc), либо включает armed-режим.
        /// </summary>
        private void TryProcessFundingSettlementGate(CarryTradePair pair, DateTime now)
        {
            TryResyncStuckTargetFundingIfNeeded(pair, now);

            if (!CarryTradeClosePnlLogic.IsSettlementReadyForFundingGate(
                    now,
                    pair.TargetFundingUtc,
                    pair.LastProcessedSettlementUtc))
            {
                return;
            }

            DateTime settledUtc = pair.TargetFundingUtc.ToUniversalTime();

            if (!TryResolveSettlementRates(
                    pair,
                    settledUtc,
                    out decimal rateLong,
                    out decimal rateShort,
                    out string rateReason,
                    out bool longRateOk,
                    out bool shortRateOk))
            {
                // Fallback: нога(и) стабильно не отдаёт settled rate (TradFi/односторонний перп).
                // После grace принимаем доступные ноги, отсутствующие обнуляем — иначе gate висит
                // вечно и спамит лог. Покрывает и случай, когда обе ноги нулевые (RDDT:
                // long=False+short=False каждый poll — токенизированная акция, funding=0 на обеих
                // биржах): без этого (longRateOk || shortRateOk) требование одной валидной ноги
                // блокировало fallback навсегда, settlement не записывался и позиция не арм-илась.
                bool canFallback =
                    CarryTradeClosePnlLogic.ShouldFallbackSettlementRates(
                        now,
                        settledUtc,
                        SettlementRateFallbackGraceMinutes);

                if (!canFallback)
                {
                    if (ShouldLogDebug && ShouldLogSettlementRateWait(pair, now))
                    {
                        SendBotLog(
                            $"🔍 {pair.SecurityName}: settled rate не получен после settlement " +
                            $"{settledUtc:HH:mm} UTC — {rateReason} (ждём до fallback +{SettlementRateFallbackGraceMinutes}м)",
                            LogMessageType.System);
                    }

                    return;
                }

                if (!longRateOk)
                {
                    rateLong = 0m;
                }

                if (!shortRateOk)
                {
                    rateShort = 0m;
                }

                pair.FundingLong = rateLong;
                pair.FundingShort = rateShort;

                // Видимое (не debug) предупреждение — один раз на settlement (после записи gate не
                // перезаходит), чтобы факт fallback был в истории для оптимизации.
                string missingLegs =
                    !longRateOk && !shortRateOk ? "long+short (обе ноги)"
                    : !longRateOk ? "long"
                    : "short";
                SendBotLog(
                    $"⚠️ {pair.SecurityName}: settled rate по " +
                    $"{missingLegs} не пришёл +{SettlementRateFallbackGraceMinutes}м после " +
                    $"{settledUtc:HH:mm} UTC → fallback rate=0 (TradFi/односторонний перп); " +
                    $"funding по доступным ногам (long={rateLong:F6}, short={rateShort:F6})",
                    LogMessageType.System);
            }

            if (!TryCalculateFundingPnl(pair, rateLong, rateShort, out decimal fundingPnl, out string calcReason))
            {
                if (ShouldLogDebug)
                {
                    SendBotLog(
                        $"🔍 {pair.SecurityName}: PNL_funding не рассчитан после settlement " +
                        $"{settledUtc:HH:mm} UTC — {calcReason}",
                        LogMessageType.System);
                }

                return;
            }

            if (!TryRecordFundingSettlement(pair, settledUtc, rateLong, rateShort))
            {
                if (ShouldLogDebug)
                {
                    SendBotLog(
                        $"🔍 {pair.SecurityName}: funding settlement не записан {settledUtc:HH:mm} UTC",
                        LogMessageType.System);
                }

                return;
            }

            pair.LastProcessedSettlementUtc = settledUtc;
            TrySendSettlementReport(pair, settledUtc, rateLong, rateShort);

            if (CarryTradeClosePnlLogic.ShouldArmTradingExit(fundingPnl))
            {
                if (CarryTradeDeadBookLogic.ShouldSkipArm(IsPairBookAlive(pair)))
                {
                    SendBotLog(
                        $"⏭️ {pair.SecurityName}: skip ARM — dead book после settlement " +
                        $"{settledUtc:HH:mm} UTC (funding записан, ждём стакан / Dead Book force close)",
                        LogMessageType.System);
                }
                else
                {
                    pair.TradingExitArmed = true;
                    pair.TradingExitArmedUtc = now;
                    pair.ArmedDeadlineDeferUntilUtc = DateTime.MinValue;
                    int exitMinute = _pnlExitBeforeMinuteOfHour?.ValueInt ?? 50;
                    SendBotLog(
                        $"🎯 ARMED {pair.SecurityName}: settlement {settledUtc:HH:mm} UTC — " +
                        $"PNL_funding={fundingPnl:F4} USDT < 0; охота PNL_trading>0 до :{exitMinute:D2} UTC " +
                        $"(armedAt={now:HH:mm:ss} UTC)",
                        LogMessageType.System);
                    return;
                }
            }

            Connections.RefreshPairFundingTimes(pair);
            Connections.ResolvePairTabs(pair, out BotTabSimple tLong, out BotTabSimple tShort);
            DateTime tabLongNext = tLong?.Funding?.NextFundingTime ?? DateTime.MinValue;
            DateTime tabShortNext = tShort?.Funding?.NextFundingTime ?? DateTime.MinValue;

            DateTime nextFunding = CarryTradeClosePnlLogic.ResolveNextTargetFundingAfterHold(
                settledUtc,
                pair.NextFundingTimeLong,
                pair.NextFundingTimeShort,
                tabLongNext,
                tabShortNext);

            pair.TargetFundingUtc = nextFunding;

            SendBotLog(
                $"📊 {pair.SecurityName}: settlement {settledUtc:HH:mm} UTC — " +
                $"PNL_funding={fundingPnl:F4} USDT ≥ 0 → держим, след. funding {nextFunding:HH:mm} UTC",
                LogMessageType.System);
        }

        // Троттлинг диагностики ожидания settled rate: не чаще 1 строки / SettlementRateWaitLogThrottle на пару.
        private bool ShouldLogSettlementRateWait(CarryTradePair pair, DateTime now)
        {
            if (pair.LastSettlementRateWaitLogUtc != DateTime.MinValue &&
                (now - pair.LastSettlementRateWaitLogUtc) < SettlementRateWaitLogThrottle)
            {
                return false;
            }

            pair.LastSettlementRateWaitLogUtc = now;
            return true;
        }

        private void TryResyncStuckTargetFundingIfNeeded(CarryTradePair pair, DateTime now)
        {
            if (!CarryTradeClosePnlLogic.ShouldResyncStuckTargetFundingUtc(
                    now,
                    pair.TargetFundingUtc,
                    pair.LastProcessedSettlementUtc))
            {
                return;
            }

            DateTime stuckTarget = pair.TargetFundingUtc.ToUniversalTime();
            Connections.RefreshPairFundingTimes(pair);
            Connections.ResolvePairTabs(pair, out BotTabSimple tLong, out BotTabSimple tShort);
            DateTime tabLongNext = tLong?.Funding?.NextFundingTime ?? DateTime.MinValue;
            DateTime tabShortNext = tShort?.Funding?.NextFundingTime ?? DateTime.MinValue;

            DateTime resynced = CarryTradeClosePnlLogic.ResolveStuckTargetFundingUtc(
                stuckTarget,
                pair.NextFundingTimeLong,
                pair.NextFundingTimeShort,
                tabLongNext,
                tabShortNext);

            if (!CarryTradeFundingTimeLogic.IsKnownFundingTime(resynced) ||
                resynced.ToUniversalTime() <= stuckTarget)
            {
                return;
            }

            pair.TargetFundingUtc = resynced;

            if (ShouldLogDebug)
            {
                SendBotLog(
                    $"♻️ {pair.SecurityName}: resync TargetFunding {stuckTarget:HH:mm} → {resynced:HH:mm} UTC " +
                    $"(stuck после settlement)",
                    LogMessageType.System);
            }
        }

        private void TrySendSettlementReport(
            CarryTradePair pair,
            DateTime settledUtc,
            decimal rateLong,
            decimal rateShort)
        {
            if (pair.LastSettlementReportUtc.ToUniversalTime() >= settledUtc)
            {
                return;
            }

            if (!TryBuildSettlementSnapshot(pair, settledUtc, rateLong, rateShort, out CarryTradeOpenSnapshot snapshot, out string reason))
            {
                if (ShouldLogDebug)
                {
                    SendBotLog(
                        $"🔍 {pair.SecurityName}: settlement-отчёт не собран — {reason}",
                        LogMessageType.System);
                }

                return;
            }

            _pendingSettlementSnapshots.Add(snapshot);
            pair.LastSettlementReportUtc = settledUtc;
        }

        protected override void OnAfterClosePairsCheck(DateTime nowUtc)
        {
            FlushPendingSettlementSummaryReports();
        }

        private void FlushPendingSettlementSummaryReports()
        {
            if (_pendingSettlementSnapshots.Count == 0)
            {
                return;
            }

            foreach (var group in _pendingSettlementSnapshots
                         .Where(s => s.SettlementUtc.HasValue)
                         .GroupBy(s => CarryTradeSnapshotTime.NormalizeUtc(s.SettlementUtc.Value)))
            {
                var snapshots = group.ToList();
                if (snapshots.Count == 0)
                {
                    continue;
                }

                var summary = CarryTradeSettlementSummaryBuilder.Build(snapshots);
                SendUserLog(CarryTradeOpenSnapshotBuilder.FormatSettlementSummaryMessage(summary));
            }

            _pendingSettlementSnapshots.Clear();
        }

        private bool TryBuildSettlementSnapshot(
            CarryTradePair pair,
            DateTime settledUtc,
            decimal rateLong,
            decimal rateShort,
            out CarryTradeOpenSnapshot snapshot,
            out string reason)
        {
            snapshot = null;
            reason = string.Empty;

            if (pair.OpenVolume <= 0m || pair.EntryPriceLong <= 0m || pair.EntryPriceShort <= 0m)
            {
                reason = "нет данных входа (объём/цены входа)";
                return false;
            }

            Connections.ResolvePairTabs(pair, out BotTabSimple tLong, out BotTabSimple tShort);

            if (tLong == null || tShort == null)
            {
                reason = $"вкладка не найдена (long={tLong != null}, short={tShort != null})";
                return false;
            }

            decimal askLong = tLong.PriceBestAsk;
            decimal bidLong = tLong.PriceBestBid;
            decimal askShort = tShort.PriceBestAsk;
            decimal bidShort = tShort.PriceBestBid;

            if (askLong <= 0m || bidLong <= 0m || askShort <= 0m || bidShort <= 0m)
            {
                reason = $"нет цен стакана (askL={askLong}, bidL={bidLong}, askS={askShort}, bidS={bidShort})";
                return false;
            }

            bool includeShortLegFunding = CarryTradePnlLogic.ShouldSubtractShortLegFunding(
                pair.NextFundingTimeLong,
                pair.NextFundingTimeShort,
                FundingLegToleranceMinutes.ValueInt);

            decimal commissionLong = CommissionPercents[pair.LongExIdx].ValueDecimal / 100m;
            decimal commissionShort = CommissionPercents[pair.ShortExIdx].ValueDecimal / 100m;

            DateTime openUtc = pair.EntryTime != DateTime.MinValue ? pair.EntryTime : settledUtc;
            DateTime nextFunding = CarryTradeClosePnlLogic.GetNextFundingUtcAfterSettlement(
                settledUtc,
                pair.NextFundingTimeLong,
                pair.NextFundingTimeShort);

            snapshot = CarryTradeSettlementSnapshotBuilder.Build(new CarryTradeSettlementSnapshotInput
            {
                Coin = pair.SecurityName,
                LongExchange = FormatExchangeLabel(pair.LongExIdx, pair.LongExName),
                ShortExchange = FormatExchangeLabel(pair.ShortExIdx, pair.ShortExName),
                Volume = pair.OpenVolume,
                EntryPriceLong = pair.EntryPriceLong,
                EntryPriceShort = pair.EntryPriceShort,
                FundingRateLong = rateLong,
                FundingRateShort = rateShort,
                AskLong = askLong,
                BidLong = bidLong,
                AskShort = askShort,
                BidShort = bidShort,
                CommissionLongFraction = commissionLong,
                CommissionShortFraction = commissionShort,
                IncludeShortLegFunding = includeShortLegFunding,
                PriorityText = CarryTradeOpenSnapshotBuilder.BuildPriorityText(pair, PriorityMode.ValueString),
                OpenTimeUtc = openUtc,
                SettlementUtc = settledUtc,
                NextFundingUtc = nextFunding.Year > 1970 ? nextFunding : (DateTime?)null
            });
            CarryTradeFundingAccumulatorLogic.CopyFundingTotalsToSnapshot(snapshot, pair);

            return true;
        }

        private bool TryRecordFundingSettlement(
            CarryTradePair pair,
            DateTime settledUtc,
            decimal rateLong,
            decimal rateShort)
        {
            EnsureFundingLedgerRestored(pair);

            if (pair.OpenVolume <= 0m)
            {
                return false;
            }

            Connections.ResolvePairTabs(pair, out BotTabSimple tLong, out BotTabSimple tShort);
            if (tLong == null || tShort == null)
            {
                return false;
            }

            decimal askLong = tLong.PriceBestAsk;
            decimal bidShort = tShort.PriceBestBid;
            if (askLong <= 0m || bidShort <= 0m)
            {
                return false;
            }

            bool includeShortLegFunding = CarryTradePnlLogic.ShouldSubtractShortLegFunding(
                pair.NextFundingTimeLong,
                pair.NextFundingTimeShort,
                FundingLegToleranceMinutes.ValueInt);

            CarryTradeFundingSettlementAmounts amounts = CarryTradeFundingAccumulatorLogic.ComputeSettlementAmounts(
                pair.OpenVolume,
                rateLong,
                rateShort,
                askLong,
                bidShort,
                includeShortLegFunding);

            return CarryTradeFundingLedgerStore.TryAppendSettlement(
                pair,
                settledUtc,
                rateLong,
                rateShort,
                amounts,
                CarryTradeFundingLedgerStore.DefaultDirectory);
        }

        private bool TryResolveSettlementRates(
            CarryTradePair pair,
            DateTime settledUtc,
            out decimal rateLong,
            out decimal rateShort,
            out string reason,
            out bool longOk,
            out bool shortOk)
        {
            rateLong = 0m;
            rateShort = 0m;
            reason = string.Empty;
            longOk = false;
            shortOk = false;

            if (!CarryTradePairCoinGuard.TryGetCoin(pair, out string coin))
            {
                reason = "нет имени монеты (SecurityName)";
                return false;
            }

            Connections.ResolvePairTabs(pair, out BotTabSimple tLong, out BotTabSimple tShort);

            if (tLong == null || tShort == null)
            {
                reason = $"вкладка не найдена (long={tLong != null}, short={tShort != null})";
                return false;
            }

            DateTime now = DateTime.UtcNow;
            Connections.UpdateFundingFromOsEngine(tLong, coin, pair.LongExIdx, now);
            Connections.UpdateFundingFromOsEngine(tShort, coin, pair.ShortExIdx, now);

            longOk = CarryTradeSettledFundingRateResolver.TryResolveRateFraction(
                tLong.Funding?.CurrentValue ?? 0m,
                tLong.Funding?.PreviousValue ?? 0m,
                tLong.Funding?.PreviousFundingTime ?? DateTime.MinValue,
                tLong.Funding?.NextFundingTime ?? DateTime.MinValue,
                pair.FundingLong,
                pair.FundingLong,
                settledUtc,
                out rateLong);

            shortOk = CarryTradeSettledFundingRateResolver.TryResolveRateFraction(
                tShort.Funding?.CurrentValue ?? 0m,
                tShort.Funding?.PreviousValue ?? 0m,
                tShort.Funding?.PreviousFundingTime ?? DateTime.MinValue,
                tShort.Funding?.NextFundingTime ?? DateTime.MinValue,
                pair.FundingShort,
                pair.FundingShort,
                settledUtc,
                out rateShort);

            if (!longOk || !shortOk)
            {
                reason = $"нет settled rate (long={longOk}, short={shortOk})";
                return false;
            }

            pair.FundingLong = rateLong;
            pair.FundingShort = rateShort;
            return true;
        }

        private bool TryCalculateFundingPnl(
            CarryTradePair pair,
            decimal rateLong,
            decimal rateShort,
            out decimal pnl,
            out string reason)
        {
            pnl = 0m;
            reason = string.Empty;

            if (pair.OpenVolume <= 0m || pair.EntryPriceLong <= 0m || pair.EntryPriceShort <= 0m)
            {
                reason = "нет данных входа (объём/цены входа)";
                return false;
            }

            Connections.ResolvePairTabs(pair, out BotTabSimple tLong, out BotTabSimple tShort);

            if (tLong == null || tShort == null)
            {
                reason = $"вкладка не найдена (long={tLong != null}, short={tShort != null})";
                return false;
            }

            decimal askLong = tLong.PriceBestAsk;
            decimal bidShort = tShort.PriceBestBid;

            if (askLong <= 0m || bidShort <= 0m)
            {
                reason = $"нет цены стакана (askLong={askLong}, bidShort={bidShort})";
                return false;
            }

            decimal feeLong = CommissionPercents[pair.LongExIdx].ValueDecimal / 100m;
            decimal feeShort = CommissionPercents[pair.ShortExIdx].ValueDecimal / 100m;

            pnl = CarryTradeClosePnlLogic.CalculateFundingPnl(
                pair.EntryPriceLong,
                askLong,
                pair.OpenVolume,
                rateLong,
                feeLong,
                pair.EntryPriceShort,
                bidShort,
                pair.OpenVolume,
                rateShort,
                feeShort);

            return true;
        }

        private bool TryCalculateTradePnl(
            CarryTradePair pair,
            out decimal pnl,
            out string reason,
            out string fallbackKind)
        {
            pnl = 0m;
            reason = string.Empty;
            fallbackKind = string.Empty;

            if (pair.OpenVolume <= 0m || pair.EntryPriceLong <= 0m || pair.EntryPriceShort <= 0m)
            {
                reason = "нет данных входа (объём/цены входа)";
                return false;
            }

            EnsureArmedPairMarketData(pair);

            Connections.ResolvePairTabs(pair, out BotTabSimple tLong, out BotTabSimple tShort);

            if (tLong == null || tShort == null)
            {
                reason = $"вкладка не найдена (long={tLong != null}, short={tShort != null})";
                return false;
            }

            decimal exitLong = tLong.PriceBestBid;
            decimal exitShortAsk = tShort.PriceBestAsk;
            decimal exitShortBid = tShort.PriceBestBid;

            if (!CarryTradeClosePnlLogic.TryResolveExitPrices(
                    exitLong,
                    exitShortAsk,
                    exitShortBid,
                    tLong.PriceCenterMarketDepth,
                    tShort.PriceCenterMarketDepth,
                    pair.EntryPriceLong,
                    pair.EntryPriceShort,
                    out decimal resolvedExitLong,
                    out decimal resolvedExitShort,
                    out bool usedShortAskFallback,
                    out fallbackKind))
            {
                reason = $"нет цены выхода (bidLong={exitLong}, askShort={exitShortAsk}, bidShort={exitShortBid})";
                return false;
            }

            if ((!string.IsNullOrEmpty(fallbackKind) || usedShortAskFallback) && ShouldLogDebug)
            {
                ArmedExitDiagnostics diag = GetArmedDiag(pair);
                if (ThrottlePassed(ref diag.LastArmedExitFallbackLogUtc, DateTime.UtcNow, ArmedFallbackLogThrottle))
                {
                    string detail = string.IsNullOrEmpty(fallbackKind)
                        ? "askShort=0→bidShort"
                        : fallbackKind;
                    SendBotLog(
                        $"ℹ️ {pair.SecurityName}: armed exit — fallback ({detail})",
                        LogMessageType.System);
                }
            }

            decimal feeLong = CommissionPercents[pair.LongExIdx].ValueDecimal / 100m;
            decimal feeShort = CommissionPercents[pair.ShortExIdx].ValueDecimal / 100m;

            pnl = CarryTradeClosePnlLogic.CalculateTradePnl(
                pair.EntryPriceLong,
                resolvedExitLong,
                pair.OpenVolume,
                feeLong,
                pair.EntryPriceShort,
                resolvedExitShort,
                pair.OpenVolume,
                feeShort);

            return true;
        }

        /// <summary>
        /// Подключает ноги и при пустом стакане/офлайне форсит EventsIsOn (throttle 60s).
        /// </summary>
        private void EnsureArmedPairMarketData(CarryTradePair pair)
        {
            if (pair == null)
            {
                return;
            }

            Connections.EnsureOpenLegTabsConnected(pair);
            Connections.ResolvePairTabs(pair, out BotTabSimple tLong, out BotTabSimple tShort);

            DateTime now = DateTime.UtcNow;
            bool needReconnect =
                TabBookLooksEmpty(tLong)
                || TabBookLooksEmpty(tShort)
                || (tLong != null && !tLong.IsConnected)
                || (tShort != null && !tShort.IsConnected);

            if (!needReconnect)
            {
                return;
            }

            if (!_armedExitDiagnostics.TryGetValue(pair.SecurityName ?? string.Empty, out ArmedExitDiagnostics diag))
            {
                diag = new ArmedExitDiagnostics();
                if (!string.IsNullOrWhiteSpace(pair.SecurityName))
                {
                    _armedExitDiagnostics[pair.SecurityName] = diag;
                }
            }

            if (diag.LastBookReconnectUtc.Year > 1970
                && (now - diag.LastBookReconnectUtc).TotalSeconds < 60)
            {
                return;
            }

            diag.LastBookReconnectUtc = now;
            if (tLong != null && (TabBookLooksEmpty(tLong) || !tLong.IsConnected))
            {
                Connections.ForceReconnectTab(tLong);
            }

            if (tShort != null && (TabBookLooksEmpty(tShort) || !tShort.IsConnected))
            {
                Connections.ForceReconnectTab(tShort);
            }
        }

        private static bool TabBookLooksEmpty(BotTabSimple tab)
        {
            if (tab == null)
            {
                return true;
            }

            return tab.PriceBestBid <= 0m && tab.PriceBestAsk <= 0m;
        }

        /// <summary>
        /// TradFi open + пустой стакан/offline дольше порога → force close (до armed/OI).
        /// </summary>
        private bool TryForceCloseTradFiHalt(CarryTradePair pair, DateTime now, out string reason)
        {
            reason = string.Empty;
            if (pair == null || string.IsNullOrWhiteSpace(pair.SecurityName))
            {
                return false;
            }

            if (!IsTradFiCoinForHistory(pair.SecurityName))
            {
                pair.TradFiHaltSinceUtc = DateTime.MinValue;
                return false;
            }

            Connections.ResolvePairTabs(pair, out BotTabSimple tLong, out BotTabSimple tShort);
            bool longOk = tLong != null && tLong.IsConnected && !TabBookLooksEmpty(tLong);
            bool shortOk = tShort != null && tShort.IsConnected && !TabBookLooksEmpty(tShort);

            if (longOk && shortOk)
            {
                pair.TradFiHaltSinceUtc = DateTime.MinValue;
                return false;
            }

            if (pair.TradFiHaltSinceUtc.Year <= 1970)
            {
                pair.TradFiHaltSinceUtc = now;
                int waitMin = TradFiHaltForceCloseMin?.ValueInt ?? 3;
                SendUserLog(
                    $"⚠️ TRADFI HALT {pair.SecurityName}: пустой стакан/offline " +
                    $"(longOk={longOk}, shortOk={shortOk}) — ждём {waitMin} мин, затем force-close");
            }

            if (!TradFiTradabilityGate.ShouldForceCloseOnHalt(
                    isTradFiOpen: true,
                    haltForceCloseEnabled: TradFiHaltForceClose?.ValueBool ?? true,
                    longBookOk: longOk,
                    shortBookOk: shortOk,
                    haltSinceUtc: pair.TradFiHaltSinceUtc,
                    nowUtc: now,
                    haltForceCloseMinutes: TradFiHaltForceCloseMin?.ValueInt ?? 3,
                    out reason))
            {
                return false;
            }

            SendUserLog($"🛑 TRADFI HALT FORCE-CLOSE {pair.SecurityName}: {reason}");
            SendBotLog($"🛑 {pair.SecurityName}: {reason}", LogMessageType.System);
            pair.FundingOpenWindowMissed = true;
            return true;
        }

        /// <summary>
        /// HOLD (PNL_funding ≥ 0): стоп по ходу ноги 6% и adverse basis 1% — до isolated liq ~10% @10x.
        /// </summary>
        private bool TryForceCloseDepositGuards(CarryTradePair pair, out string reason)
        {
            reason = string.Empty;
            if (pair == null || pair.EntryPriceLong <= 0m || pair.EntryPriceShort <= 0m)
            {
                return false;
            }

            Connections.ResolvePairTabs(pair, out BotTabSimple tLong, out BotTabSimple tShort);
            if (tLong == null || tShort == null)
            {
                return false;
            }

            if (!TryGetOiMarkPrice(tLong, out decimal markLong) ||
                !TryGetOiMarkPrice(tShort, out decimal markShort))
            {
                return false;
            }

            if (CarryTradeDepositGuardLogic.ShouldForceCloseMarkMove(
                    pair.EntryPriceLong,
                    pair.EntryPriceShort,
                    markLong,
                    markShort,
                    _markMoveStopPct?.ValueDecimal ?? CarryTradeDepositGuardLogic.DefaultMarkMoveStopPct,
                    out reason))
            {
                return true;
            }

            decimal exitLong = tLong.PriceBestBid > 0m ? tLong.PriceBestBid : markLong;
            decimal exitShort = tShort.PriceBestAsk > 0m ? tShort.PriceBestAsk : markShort;
            return CarryTradeDepositGuardLogic.ShouldForceCloseAdverseBasis(
                pair.EntryPriceLong,
                pair.EntryPriceShort,
                exitLong,
                exitShort,
                _adverseBasisStopPct?.ValueDecimal ?? CarryTradeDepositGuardLogic.DefaultAdverseBasisStopPct,
                out reason);
        }

        /// <summary>
        /// Open/HOLD: пустой стакан дольше Dead Book Force Close → force close.
        /// Трекает PriceUnknownSinceUtc в тех же diagnostics, что armed.
        /// </summary>
        private bool TryForceCloseDeadBookWhileOpen(
            CarryTradePair pair,
            DateTime now,
            out string reason)
        {
            reason = string.Empty;
            int timeoutMin = _deadBookForceCloseMinutes?.ValueInt ?? 0;
            if (timeoutMin <= 0 || pair == null)
            {
                return false;
            }

            if (IsPairBookAlive(pair))
            {
                if (!string.IsNullOrWhiteSpace(pair.SecurityName) &&
                    _armedExitDiagnostics.TryGetValue(pair.SecurityName, out ArmedExitDiagnostics liveDiag) &&
                    !pair.TradingExitArmed)
                {
                    // Clear dead-book timer only while still in HOLD (armed keeps its own clock).
                    liveDiag.PriceUnknownSinceUtc = DateTime.MinValue;
                }

                return false;
            }

            ArmedExitDiagnostics diag = GetArmedDiag(pair);
            if (diag.PriceUnknownSinceUtc.Year <= 1970)
            {
                diag.PriceUnknownSinceUtc = now;
            }

            // While ARMED, dedicated armed timeout (5m) already covers this path later.
            if (pair.TradingExitArmed)
            {
                return false;
            }

            return CarryTradeClosePnlLogic.ShouldForceCloseHoldPriceUnknown(
                diag.PriceUnknownSinceUtc,
                now,
                timeoutMin,
                out reason);
        }

        private bool IsPairBookAlive(CarryTradePair pair)
        {
            Connections.ResolvePairTabs(pair, out BotTabSimple tLong, out BotTabSimple tShort);
            if (tLong == null || tShort == null)
            {
                return false;
            }

            decimal askLong = tLong.PriceBestAsk;
            decimal bidLong = tLong.PriceBestBid;
            decimal askShort = tShort.PriceBestAsk;
            decimal bidShort = tShort.PriceBestBid;
            return CarryTradeDeadBookLogic.IsBookAlive(askLong, bidLong, askShort, bidShort);
        }

        private void LogArmedStuckIfNeeded(
            CarryTradePair pair,
            DateTime now,
            int exitBeforeMinute,
            string tradingReason)
        {
            if (string.IsNullOrWhiteSpace(pair.SecurityName))
            {
                return;
            }

            if (!_armedExitDiagnostics.TryGetValue(pair.SecurityName, out ArmedExitDiagnostics diag))
            {
                diag = new ArmedExitDiagnostics { PriceUnknownSinceUtc = now };
                _armedExitDiagnostics[pair.SecurityName] = diag;
            }
            else if (diag.PriceUnknownSinceUtc.Year <= 1970)
            {
                diag.PriceUnknownSinceUtc = now;
            }

            if (!CarryTradeClosePnlLogic.ShouldLogArmedStuck(
                    diag.PriceUnknownSinceUtc,
                    now,
                    ArmedStuckAfterMinutes,
                    diag.LastStuckLogUtc))
            {
                return;
            }

            double unknownMin = (now - diag.PriceUnknownSinceUtc).TotalMinutes;
            diag.LastStuckLogUtc = now;
            SendBotLog(
                $"🚨 ARMED STUCK {pair.SecurityName}: PNL_trading неизвестен {unknownMin:F0} мин — {tradingReason}; " +
                $"принудительное закрытие в :{exitBeforeMinute:D2} UTC (или CloseAtMarket)",
                LogMessageType.Error);
        }

        private void ClearArmedExitDiagnostics(string coin)
        {
            if (!string.IsNullOrWhiteSpace(coin))
            {
                _armedExitDiagnostics.Remove(coin);
            }
        }

        private void PruneArmedExitDiagnostics()
        {
            // Keep armed + open HOLD (Dead Book Force Close tracks PriceUnknownSinceUtc
            // on the same map; pruning only-armed wiped the timer every poll).
            var keepCoins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in Connections.GetActiveTradePairsSnapshot())
            {
                if (string.IsNullOrWhiteSpace(pair.SecurityName))
                {
                    continue;
                }

                if (pair.TradingExitArmed || pair.HasOpenPosition)
                {
                    keepCoins.Add(pair.SecurityName);
                }
            }

            foreach (string key in _armedExitDiagnostics.Keys.ToList())
            {
                if (!keepCoins.Contains(key))
                {
                    _armedExitDiagnostics.Remove(key);
                }
            }
        }

        private void TryRefreshOiCascadeForOpenPairs(DateTime nowUtc)
        {
            if (!_enableOiCascadeExit.ValueBool)
            {
                return;
            }

            string storePath = OiSnapshotStore.ResolveDefaultPath(SignalsPath.ValueString);
            if (string.IsNullOrWhiteSpace(storePath))
            {
                return;
            }

            var fetchOptions = new FundingRestFetchOptions
            {
                RequestDelayMs = 200,
                TimeoutSeconds = 10,
                FetchMarketMetrics = false
            };

            int lookbackHours = Math.Max(_oiCascadeLookbackHours.ValueInt, 1);

            using (OiSnapshotBatchSession batch = OiSnapshotStore.BeginBatch(storePath))
            using (ExchangeRestThrottle.BeginSource("oi-exit"))
            {
                foreach (CarryTradePair pair in Connections.GetActiveTradePairsSnapshot())
                {
                    if (!OpenPositionConnectionPolicy.PairHasOpenLegs(pair))
                    {
                        continue;
                    }

                    if (!CarryTradeOiCascadeExitLogic.ShouldSample(
                            pair.LastOiCascadeSampleUtc,
                            nowUtc,
                            _oiCascadeSampleIntervalMin.ValueInt))
                    {
                        continue;
                    }

                    if (!TryResolveExchangeId(pair.LongExIdx, out string longEx) ||
                        !TryResolveExchangeId(pair.ShortExIdx, out string shortEx))
                    {
                        continue;
                    }

                    Connections.ResolvePairTabs(pair, out BotTabSimple tLong, out BotTabSimple tShort);
                    if (!TryGetOiMarkPrice(tLong, out decimal markLong) ||
                        !TryGetOiMarkPrice(tShort, out decimal markShort))
                    {
                        continue;
                    }

                    string coin = CoinNameNormalizer.GetBaseCoinFromSignalSymbol(
                        pair.SecurityName,
                        SuffixesToStrip.ValueString);
                    string stdSymbol = FundingSymbolNormalizer.ToStandardSymbol(coin + "/USDT");

                    pair.OiChangeLookbackLongKnown = false;
                    pair.OiChangeLookbackShortKnown = false;
                    pair.OiChangeFromEntryBaseline = false;
                    bool usedEntryBaseline = false;

                    decimal oiLongContracts = ExchangeMarketMetricsFetcher.TryFetchOpenInterestContracts(
                        longEx,
                        stdSymbol,
                        fetchOptions);
                    if (oiLongContracts > 0m && markLong > 0m)
                    {
                        decimal currentLongUsdt = oiLongContracts * markLong;
                        // Store rolling sample для истории/entry-filter; exit — от EntryOi если есть.
                        decimal? rollingLong = OiSnapshotStore.TryRecordAndGetChangePct(
                            batch,
                            longEx,
                            stdSymbol,
                            currentLongUsdt,
                            nowUtc,
                            lookbackHours);

                        decimal? fromEntry = CarryTradeOiCascadeExitLogic.ChangePctFromBaseline(
                            currentLongUsdt,
                            pair.EntryOiUsdtLong);
                        if (fromEntry.HasValue)
                        {
                            pair.OiChangeLookbackPctLong = fromEntry.Value;
                            pair.OiChangeLookbackLongKnown = true;
                            usedEntryBaseline = true;
                        }
                        else if (rollingLong.HasValue)
                        {
                            pair.OiChangeLookbackPctLong = rollingLong.Value;
                            pair.OiChangeLookbackLongKnown = true;
                        }
                    }

                    decimal oiShortContracts = ExchangeMarketMetricsFetcher.TryFetchOpenInterestContracts(
                        shortEx,
                        stdSymbol,
                        fetchOptions);
                    if (oiShortContracts > 0m && markShort > 0m)
                    {
                        decimal currentShortUsdt = oiShortContracts * markShort;
                        decimal? rollingShort = OiSnapshotStore.TryRecordAndGetChangePct(
                            batch,
                            shortEx,
                            stdSymbol,
                            currentShortUsdt,
                            nowUtc,
                            lookbackHours);

                        decimal? fromEntry = CarryTradeOiCascadeExitLogic.ChangePctFromBaseline(
                            currentShortUsdt,
                            pair.EntryOiUsdtShort);
                        if (fromEntry.HasValue)
                        {
                            pair.OiChangeLookbackPctShort = fromEntry.Value;
                            pair.OiChangeLookbackShortKnown = true;
                            usedEntryBaseline = true;
                        }
                        else if (rollingShort.HasValue)
                        {
                            pair.OiChangeLookbackPctShort = rollingShort.Value;
                            pair.OiChangeLookbackShortKnown = true;
                        }
                    }

                    pair.OiChangeFromEntryBaseline = usedEntryBaseline;
                    pair.LastOiCascadeSampleUtc = nowUtc;

                    if (ShouldLogLegacyDebug &&
                        (pair.OiChangeLookbackLongKnown || pair.OiChangeLookbackShortKnown))
                    {
                        string window = CarryTradeOiCascadeExitLogic.FormatLookbackLabel(
                            pair.OiChangeFromEntryBaseline,
                            lookbackHours);
                        SendBotLog(
                            $"📉 {pair.SecurityName}: OI Δ ({window}) long=" +
                            $"{(pair.OiChangeLookbackLongKnown ? $"{pair.OiChangeLookbackPctLong:F1}" : "n/a")}% " +
                            $"short={(pair.OiChangeLookbackShortKnown ? $"{pair.OiChangeLookbackPctShort:F1}" : "n/a")}%",
                            LogMessageType.System);
                    }
                }
            }
        }

        private bool TryResolveExchangeId(int screenerIdx, out string exchangeId)
        {
            exchangeId = string.Empty;
            if (screenerIdx < 0 || screenerIdx >= ExchangeIds.Count)
            {
                return false;
            }

            exchangeId = ExchangeIds[screenerIdx].ValueString?.Trim().ToLowerInvariant() ?? string.Empty;
            return !string.IsNullOrEmpty(exchangeId);
        }

        /// <summary>A: skip вход если rolling ΔOI ≤ −threshold на любой ноге (fail-open).</summary>
        internal override bool ShouldBlockEntryByOiCascade(
            CarryTradePair pair,
            BotTabSimple tLong,
            BotTabSimple tShort,
            out string reason)
        {
            reason = string.Empty;
            if (pair == null || !_enableOiCascadeEntryFilter.ValueBool)
            {
                return false;
            }

            if (!TrySamplePairOiRolling(
                    pair,
                    tLong,
                    tShort,
                    out bool longKnown,
                    out decimal longPct,
                    out bool shortKnown,
                    out decimal shortPct,
                    out decimal oiLongUsdt,
                    out decimal oiShortUsdt))
            {
                return false;
            }

            // Заодно запомним baseline на случай, если open пройдёт сразу после фильтра.
            if (oiLongUsdt > 0m)
            {
                pair.EntryOiUsdtLong = oiLongUsdt;
            }

            if (oiShortUsdt > 0m)
            {
                pair.EntryOiUsdtShort = oiShortUsdt;
            }

            return CarryTradeOiCascadeExitLogic.ShouldBlockEntry(
                filterEnabled: true,
                dropThresholdPct: _oiCascadeDropPct.ValueDecimal,
                longKnown: longKnown,
                oiChangeLongPct: longPct,
                shortKnown: shortKnown,
                oiChangeShortPct: shortPct,
                lookbackHours: Math.Max(_oiCascadeLookbackHours.ValueInt, 1),
                out reason);
        }

        /// <summary>B: якорь EntryOi на open (если фильтр входа не выставил).</summary>
        internal override void CaptureEntryOiBaseline(
            CarryTradePair pair,
            BotTabSimple tLong,
            BotTabSimple tShort)
        {
            if (pair == null)
            {
                return;
            }

            if (pair.EntryOiUsdtLong > 0m && pair.EntryOiUsdtShort > 0m)
            {
                return;
            }

            if (!TrySamplePairOiRolling(
                    pair,
                    tLong,
                    tShort,
                    out _,
                    out _,
                    out _,
                    out _,
                    out decimal oiLongUsdt,
                    out decimal oiShortUsdt))
            {
                return;
            }

            if (pair.EntryOiUsdtLong <= 0m && oiLongUsdt > 0m)
            {
                pair.EntryOiUsdtLong = oiLongUsdt;
            }

            if (pair.EntryOiUsdtShort <= 0m && oiShortUsdt > 0m)
            {
                pair.EntryOiUsdtShort = oiShortUsdt;
            }
        }

        private bool TrySamplePairOiRolling(
            CarryTradePair pair,
            BotTabSimple tLong,
            BotTabSimple tShort,
            out bool longKnown,
            out decimal longPct,
            out bool shortKnown,
            out decimal shortPct,
            out decimal oiLongUsdt,
            out decimal oiShortUsdt)
        {
            longKnown = false;
            longPct = 0m;
            shortKnown = false;
            shortPct = 0m;
            oiLongUsdt = 0m;
            oiShortUsdt = 0m;

            if (!TryResolveExchangeId(pair.LongExIdx, out string longEx) ||
                !TryResolveExchangeId(pair.ShortExIdx, out string shortEx))
            {
                return false;
            }

            if (!TryGetOiMarkPrice(tLong, out decimal markLong) ||
                !TryGetOiMarkPrice(tShort, out decimal markShort))
            {
                return false;
            }

            string storePath = OiSnapshotStore.ResolveDefaultPath(SignalsPath.ValueString);
            if (string.IsNullOrWhiteSpace(storePath))
            {
                return false;
            }

            string coin = CoinNameNormalizer.GetBaseCoinFromSignalSymbol(
                pair.SecurityName,
                SuffixesToStrip.ValueString);
            string stdSymbol = FundingSymbolNormalizer.ToStandardSymbol(coin + "/USDT");
            int lookbackHours = Math.Max(_oiCascadeLookbackHours.ValueInt, 1);
            DateTime nowUtc = DateTime.UtcNow;

            var fetchOptions = new FundingRestFetchOptions
            {
                RequestDelayMs = 200,
                TimeoutSeconds = 10,
                FetchMarketMetrics = false
            };

            using (OiSnapshotBatchSession batch = OiSnapshotStore.BeginBatch(storePath))
            {
                decimal oiLongContracts = ExchangeMarketMetricsFetcher.TryFetchOpenInterestContracts(
                    longEx,
                    stdSymbol,
                    fetchOptions);
                if (oiLongContracts > 0m && markLong > 0m)
                {
                    oiLongUsdt = oiLongContracts * markLong;
                    decimal? change = OiSnapshotStore.TryRecordAndGetChangePct(
                        batch,
                        longEx,
                        stdSymbol,
                        oiLongUsdt,
                        nowUtc,
                        lookbackHours);
                    if (change.HasValue)
                    {
                        longPct = change.Value;
                        longKnown = true;
                    }
                }

                decimal oiShortContracts = ExchangeMarketMetricsFetcher.TryFetchOpenInterestContracts(
                    shortEx,
                    stdSymbol,
                    fetchOptions);
                if (oiShortContracts > 0m && markShort > 0m)
                {
                    oiShortUsdt = oiShortContracts * markShort;
                    decimal? change = OiSnapshotStore.TryRecordAndGetChangePct(
                        batch,
                        shortEx,
                        stdSymbol,
                        oiShortUsdt,
                        nowUtc,
                        lookbackHours);
                    if (change.HasValue)
                    {
                        shortPct = change.Value;
                        shortKnown = true;
                    }
                }
            }

            return longKnown || shortKnown || oiLongUsdt > 0m || oiShortUsdt > 0m;
        }

        private static bool TryGetOiMarkPrice(BotTabSimple tab, out decimal mark)
        {
            mark = 0m;
            if (tab == null)
            {
                return false;
            }

            if (tab.PriceBestAsk > 0m && tab.PriceBestBid > 0m)
            {
                mark = (tab.PriceBestAsk + tab.PriceBestBid) / 2m;
                return true;
            }

            if (tab.PriceBestAsk > 0m)
            {
                mark = tab.PriceBestAsk;
                return true;
            }

            if (tab.PriceBestBid > 0m)
            {
                mark = tab.PriceBestBid;
                return true;
            }

            return false;
        }

        private string FormatExchangeLabel(int exchangeIdx, string fallbackTabName)
        {
            if (exchangeIdx >= 0 && exchangeIdx < ExchangeIds.Count)
            {
                return CarryTradeSnapshotFormatting.FormatExchangeId(
                    ExchangeIds[exchangeIdx].ValueString,
                    fallbackTabName);
            }

            return CarryTradeSnapshotFormatting.FormatExchangeId(string.Empty, fallbackTabName);
        }

        public override string GetNameStrategyType() => PnlBotName;
    }
}
