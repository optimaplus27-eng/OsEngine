/**
 * FundingSignalBasisSpreadBot — зеркало PricePNL (E→C Phase 2).
 *
 * Thesis: long на дешёвой бирже / short на дорогой; edge = signed basis − fees ± funding.
 * Funding учитывается в net как налог/бонус, не как HOLD-gate.
 * Использует тот же execution-стек (screener, volume, limit open/close).
 *
 * v1.0.7: TryEstimateTradingPnl закладывает Close Slippage % (ONG: MTM vs realized).
 * v1.0.6: Min Entry 0.65%; hard 180м только thesis-dead / no quotes; absolute 12h;
 *   skip односимвольных/цифровых тикеров; archive pnl_unknown без фейкового PnL.
 *   inherit core v1.6.152.
 * v1.0.5: inherit core v1.6.152 (Bitget 429 open-gate bypass + hub L/S last-good).
 * v1.0.4: Sanity 2%; Best-PNL-with-open Off (MaxCoin/24h=1 не обходится).
 * v1.0.3: adverse signed stop (не |basis|); skip entry if already ≥ Stop Abs;
 *   converge/soft-hold только при известном trading PnL.
 * v1.0.2 calibration (paper): выше Min Entry / Min Net; converge и soft time-stop
 * не кристаллизуют минус по trading; hard max-hold потолок; basis_trades.csv.
 */
using System;
using OsEngine.Entity;
using OsEngine.Logging;
using OsEngine.OsTrader.Panels;
using OsEngine.OsTrader.Panels.Attributes;
using OsEngine.OsTrader.Panels.Tab;

namespace OsEngine.Robots.Arbitrage
{
    [Bot("FundingSignalBasisSpreadBot")]
    public class FundingSignalBasisSpreadBot : FundingSignalCarryTradeBot
    {
        private StrategyParameterDecimal _basisMinEntryPct;
        private StrategyParameterDecimal _basisMaxSanityPct;
        private StrategyParameterDecimal _basisExitPct;
        private StrategyParameterDecimal _basisStopAbsPct;
        private StrategyParameterInt _basisMaxHoldMinutes;
        private StrategyParameterInt _basisHardMaxHoldMinutes;
        private StrategyParameterInt _basisAbsoluteMaxHoldMinutes;
        private StrategyParameterDecimal _basisMinTradingProfitUsdt;

        internal override string ExecutorDisplayVersion =>
            $"{FundingSignalBasisBotVersion.Version} ({FundingSignalBotVersion.LogName} {FundingSignalBotVersion.Version})";

        internal override CarryTradeEntryThesis EntryThesis => CarryTradeEntryThesis.BasisMeanReversion;

        internal override decimal BasisMinEntryPct => _basisMinEntryPct?.ValueDecimal ?? 0.65m;

        internal override decimal BasisMaxSanityPct => _basisMaxSanityPct?.ValueDecimal ?? 2m;

        internal override decimal BasisStopAbsPct => _basisStopAbsPct?.ValueDecimal ?? 1.5m;

        public FundingSignalBasisSpreadBot(string name, StartProgram startProgram)
            : base(name, startProgram)
        {
            if (startProgram is StartProgram.IsOsOptimizer or StartProgram.IsTester)
            {
                return;
            }

            const string tab = "Basis";
            // v1.0.6 defaults — Min Entry 0.65 (TP cluster); hard 180м только thesis-dead.
            _basisMinEntryPct = CreateParameter("Basis Min Entry %", 0.65m, 0.01m, 5m, 0.01m, tab);
            _basisMaxSanityPct = CreateParameter("Basis Max Sanity %", 2m, 1m, 50m, 0.5m, tab);
            _basisExitPct = CreateParameter("Basis Exit %", 0.05m, -1m, 2m, 0.01m, tab);
            _basisStopAbsPct = CreateParameter("Basis Stop Abs %", 1.5m, 0.5m, 20m, 0.1m, tab);
            _basisMaxHoldMinutes = CreateParameter("Basis Max Hold (min)", 45, 0, 1440, 5, tab);
            _basisHardMaxHoldMinutes = CreateParameter("Basis Hard Max Hold (min)", 180, 0, 2880, 15, tab);
            _basisAbsoluteMaxHoldMinutes = CreateParameter(
                "Basis Absolute Max Hold (min)", 720, 0, 2880, 30, tab);
            _basisMinTradingProfitUsdt = CreateParameter(
                "Basis Min Trading Profit USDT", 0.04m, 0m, 10m, 0.01m, tab);

            // Migrate exact pre-1.0.2 paper defaults → calibrated set (one-shot by value match).
            if (_basisMinEntryPct.ValueDecimal == 0.20m &&
                _basisMaxHoldMinutes.ValueInt == 60 &&
                _basisMinTradingProfitUsdt.ValueDecimal == 0.015m)
            {
                _basisMinEntryPct.ValueDecimal = 0.50m;
                _basisMaxSanityPct.ValueDecimal = 2m;
                _basisExitPct.ValueDecimal = 0.05m;
                _basisStopAbsPct.ValueDecimal = 1.5m;
                _basisMaxHoldMinutes.ValueInt = 45;
                _basisHardMaxHoldMinutes.ValueInt = 180;
                _basisMinTradingProfitUsdt.ValueDecimal = 0.04m;
                SendBotLog(
                    "📐 Migrated Basis UI defaults → v1.0.2 calibration " +
                    "(MinEntry 0.50 / SoftHold 45 / HardHold 180 / MinTrade 0.04)",
                    LogMessageType.System);
            }

            // v1.0.2 disk still had Sanity 5 — tighten after signed-stop fix (COW 2–5% garbage).
            if (_basisMaxSanityPct.ValueDecimal == 5m)
            {
                _basisMaxSanityPct.ValueDecimal = 2m;
                SendBotLog(
                    "📐 Migrated Basis Max Sanity 5% → 2% (v1.0.4, post signed-stop)",
                    LogMessageType.System);
            }

            // Thin 0.38–0.54% net (CSV) сидели на Min Entry 0.50 signed → hard-loss cluster.
            if (_basisMinEntryPct.ValueDecimal == 0.50m)
            {
                _basisMinEntryPct.ValueDecimal = 0.65m;
                SendBotLog(
                    "📐 Migrated Basis Min Entry 0.50% → 0.65% (v1.0.6, TP cluster ACE/TREE)",
                    LogMessageType.System);
            }

            // Adverse-filter funding-carry не нужен: ориентация уже price-basis.
            if (EnableMaxEntryPriceSpreadFilter != null)
            {
                EnableMaxEntryPriceSpreadFilter.ValueBool = false;
            }

            if (MaxCoinEntriesPer24h != null)
            {
                MaxCoinEntriesPer24h.ValueInt = 1;
            }

            if (AllowBestPnlWithOpenPosition != null)
            {
                AllowBestPnlWithOpenPosition.ValueBool = false;
            }

            if (MaxBestPnlEntriesWithOpen != null)
            {
                MaxBestPnlEntriesWithOpen.ValueInt = 1;
            }

            // Fees≈0.11% med shadow → Min Net выше thin-edge 0.03.
            if (MinPnlPercent != null)
            {
                MinPnlPercent.ValueDecimal = 0.10m;
            }

            if (CoinReentryCooldownMin != null)
            {
                CoinReentryCooldownMin.ValueInt = 180;
            }

            ParamGuiSettings.Title = "Funding Signal Basis Spread Bot";
            CarryTradeParameterUiHints.Apply(ParamGuiSettings, isPnlExecutor: false);
            ApplyBasisParameterHints();

            SendBotLog(
                $"✅ {FundingSignalBasisBotVersion.BotName} v{FundingSignalBasisBotVersion.Version} — " +
                $"basis mean-reversion (funding=tax); MinBasis={_basisMinEntryPct.ValueDecimal:F2}% " +
                $"Sanity≤{_basisMaxSanityPct.ValueDecimal:F1}% Exit≤{_basisExitPct.ValueDecimal:F2}% " +
                $"Stop≤-{_basisStopAbsPct.ValueDecimal:F1}% SoftHold={_basisMaxHoldMinutes.ValueInt}m " +
                $"(flat+) HardHold={_basisHardMaxHoldMinutes.ValueInt}m " +
                $"AbsHold={_basisAbsoluteMaxHoldMinutes.ValueInt}m MinTrade={_basisMinTradingProfitUsdt.ValueDecimal:F3}; " +
                $"TradeHistory=basis_trades.csv; core {FundingSignalBotVersion.LogName} v{FundingSignalBotVersion.Version}",
                LogMessageType.System);
            SendBotLog(
                "📐 Calibration v1.0.6: Min Entry 0.65%; hard 180м только thesis-dead/no quotes; " +
                "absolute 12h; ticker filter; archive pnl_unknown без фейкового PnL.",
                LogMessageType.System);
        }

        public override string GetNameStrategyType() => FundingSignalBasisBotVersion.BotName;

        internal override void OnPairPositionFullyClosed(CarryTradePair pair)
        {
            CarryTradeTradeHistoryArchiver.TryArchiveOnClose(
                this,
                pair,
                CarryTradeTradeHistoryStore.BasisCsvFileName,
                CarryTradeBasisSpreadLogic.ClassifyBasisExitKind);
            base.OnPairPositionFullyClosed(pair);
        }

        protected override bool ShouldCloseOpenPair(CarryTradePair pair, DateTime now, out string reason)
        {
            reason = string.Empty;

            if (pair == null)
            {
                return false;
            }

            if (CarryTradeRecoveryCloseLogic.ShouldForceCloseSingleLeg(
                    pair.IsRecoveryOnly,
                    pair.PosLong,
                    pair.PosShort))
            {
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
                    $"🛑 {pair.SecurityName}: форс-закрытие сироты recovery" +
                    (exchangeResidual ? " + exchange residual" : string.Empty),
                    LogMessageType.System);
                return true;
            }

            decimal holdMin = 0m;
            if (pair.EntryTime.Year > 1970)
            {
                holdMin = (decimal)(now.ToUniversalTime() - pair.EntryTime.ToUniversalTime()).TotalMinutes;
            }

            Connections.ResolvePairTabs(pair, out BotTabSimple tLong, out BotTabSimple tShort);
            decimal askLong = tLong?.PriceBestAsk ?? 0m;
            decimal bidShort = tShort?.PriceBestBid ?? 0m;
            decimal signedBasis = CarryTradeBasisSpreadLogic.CalculateSignedBasisPct(askLong, bidShort);

            bool pnlKnown = TryEstimateTradingPnl(pair, tLong, tShort, out decimal tradingPnl);

            if (CarryTradeBasisSpreadLogic.ShouldCloseBasisPosition(
                    signedBasis,
                    _basisExitPct.ValueDecimal,
                    tradingPnl,
                    _basisMinTradingProfitUsdt.ValueDecimal,
                    holdMin,
                    _basisMaxHoldMinutes.ValueInt,
                    _basisStopAbsPct.ValueDecimal,
                    out reason,
                    hardMaxHoldMinutes: _basisHardMaxHoldMinutes.ValueInt,
                    convergeRequireNonNegativePnl: true,
                    softTimeStopRequireNonNegativePnl: true,
                    pnlKnown: pnlKnown,
                    absoluteMaxHoldMinutes: _basisAbsoluteMaxHoldMinutes.ValueInt))
            {
                SendBotLog(
                    $"🎯 {pair.SecurityName}: basis exit — {reason} " +
                    $"(basis={signedBasis:F3}% tradePnL={(pnlKnown ? tradingPnl.ToString("F4") : "n/a")} hold={holdMin:F0}m)",
                    LogMessageType.System);
                return true;
            }

            return false;
        }

        private void ApplyBasisParameterHints()
        {
            if (ParamGuiSettings == null)
            {
                return;
            }

            void Hint(string name, string text)
            {
                try
                {
                    ParamGuiSettings.SetParameterTooltip(name, text);
                }
                catch
                {
                    // ignore unknown param name
                }
            }

            Hint("Basis Min Entry %",
                "Мин. favorable signed basis % для входа (long дешевле short). v1.0.6 default 0.65 — зона TP ACE/TREE.");
            Hint("Basis Max Sanity %",
                "Потолок |basis| % (garbage/mismatched). v1.0.4 default 2 — режет COW-кластер 2–5%.");
            Hint("Basis Exit %",
                "Порог converge: закрыть когда signed basis ≤ Exit, только при известном trading PnL ≥ 0.");
            Hint("Basis Stop Abs %",
                "Adverse signed стоп: закрыть когда basis ≤ −StopAbs (разворот против позиции). " +
                "Favorable |basis| выше порога на входе — skip, не мгновенный стоп.");
            Hint("Basis Max Hold (min)",
                "Soft time-stop: при hold≥N закрыть только если trading PnL известен и ≥ 0 (0=выкл).");
            Hint("Basis Hard Max Hold (min)",
                "Hard time-stop: при hold≥N закрыть только если basis уже ≤ Exit (тезис мёртв) или нет котировок. Favorable не кристаллизует fees. 0=выкл.");
            Hint("Basis Absolute Max Hold (min)",
                "Безусловный потолок hold (default 720м / 12ч), чтобы освободить слот MaxCoin. 0=выкл.");
            Hint("Basis Min Trading Profit USDT",
                "TP: закрыть когда trading PnL > порога после fees и Close Slippage % (v1.0.7).");
        }

        private bool TryEstimateTradingPnl(
            CarryTradePair pair,
            BotTabSimple tLong,
            BotTabSimple tShort,
            out decimal pnl)
        {
            pnl = 0m;
            if (pair.OpenVolume <= 0m || pair.EntryPriceLong <= 0m || pair.EntryPriceShort <= 0m)
            {
                return false;
            }

            if (tLong == null || tShort == null)
            {
                return false;
            }

            if (!CarryTradeBasisSpreadLogic.TryApplyCloseSlippageMarks(
                    tLong.PriceBestBid,
                    tShort.PriceBestAsk,
                    CloseSlippagePct?.ValueDecimal ?? 0.05m,
                    out decimal exitLong,
                    out decimal exitShort))
            {
                return false;
            }

            decimal feeLong = CommissionPercents[pair.LongExIdx].ValueDecimal / 100m;
            decimal feeShort = CommissionPercents[pair.ShortExIdx].ValueDecimal / 100m;
            pnl = CarryTradeClosePnlLogic.CalculateTradePnl(
                pair.EntryPriceLong,
                exitLong,
                pair.OpenVolume,
                feeLong,
                pair.EntryPriceShort,
                exitShort,
                pair.OpenVolume,
                feeShort);
            return true;
        }
    }
}
