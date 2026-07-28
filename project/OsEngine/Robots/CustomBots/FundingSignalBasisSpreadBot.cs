/**
 * FundingSignalBasisSpreadBot — зеркало PricePNL (E→C Phase 2).
 *
 * Thesis: long на дешёвой бирже / short на дорогой; edge = signed basis − fees ± funding.
 * Funding учитывается в net как налог/бонус, не как HOLD-gate.
 * Использует тот же execution-стек (screener, volume, limit open/close).
 *
 * Рекомендуется сначала Phase 0 shadow на PricePNL, затем paper на этом боте.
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
        private StrategyParameterDecimal _basisMinTradingProfitUsdt;

        internal override string ExecutorDisplayVersion =>
            $"{FundingSignalBasisBotVersion.Version} ({FundingSignalBotVersion.LogName} {FundingSignalBotVersion.Version})";

        internal override CarryTradeEntryThesis EntryThesis => CarryTradeEntryThesis.BasisMeanReversion;

        internal override decimal BasisMinEntryPct => _basisMinEntryPct?.ValueDecimal ?? 0.15m;

        internal override decimal BasisMaxSanityPct => _basisMaxSanityPct?.ValueDecimal ?? 8m;

        public FundingSignalBasisSpreadBot(string name, StartProgram startProgram)
            : base(name, startProgram)
        {
            if (startProgram is StartProgram.IsOsOptimizer or StartProgram.IsTester)
            {
                return;
            }

            const string tab = "Basis";
            _basisMinEntryPct = CreateParameter("Basis Min Entry %", 0.15m, 0.01m, 5m, 0.01m, tab);
            _basisMaxSanityPct = CreateParameter("Basis Max Sanity %", 8m, 1m, 50m, 0.5m, tab);
            _basisExitPct = CreateParameter("Basis Exit %", 0.05m, -1m, 2m, 0.01m, tab);
            _basisStopAbsPct = CreateParameter("Basis Stop Abs %", 3m, 0.5m, 20m, 0.1m, tab);
            _basisMaxHoldMinutes = CreateParameter("Basis Max Hold (min)", 120, 5, 1440, 5, tab);
            _basisMinTradingProfitUsdt = CreateParameter(
                "Basis Min Trading Profit USDT", 0.01m, 0m, 10m, 0.01m, tab);

            // Adverse-filter funding-carry не нужен: ориентация уже price-basis.
            if (EnableMaxEntryPriceSpreadFilter != null)
            {
                EnableMaxEntryPriceSpreadFilter.ValueBool = false;
            }

            ParamGuiSettings.Title = "Funding Signal Basis Spread Bot";
            CarryTradeParameterUiHints.Apply(ParamGuiSettings, isPnlExecutor: false);

            SendBotLog(
                $"✅ {FundingSignalBasisBotVersion.BotName} v{FundingSignalBasisBotVersion.Version} — " +
                $"basis mean-reversion (funding=tax); MinBasis={_basisMinEntryPct.ValueDecimal:F2}% " +
                $"Sanity≤{_basisMaxSanityPct.ValueDecimal:F1}% Exit≤{_basisExitPct.ValueDecimal:F2}% " +
                $"Stop|{_basisStopAbsPct.ValueDecimal:F1}|% MaxHold={_basisMaxHoldMinutes.ValueInt}m; " +
                $"core {FundingSignalBotVersion.LogName} v{FundingSignalBotVersion.Version}",
                LogMessageType.System);
        }

        public override string GetNameStrategyType() => FundingSignalBasisBotVersion.BotName;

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
                reason = "recovery single-leg orphan";
                SendBotLog(
                    $"🛑 {pair.SecurityName}: форс-закрытие сироты recovery",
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

            TryEstimateTradingPnl(pair, tLong, tShort, out decimal tradingPnl);

            if (CarryTradeBasisSpreadLogic.ShouldCloseBasisPosition(
                    signedBasis,
                    _basisExitPct.ValueDecimal,
                    tradingPnl,
                    _basisMinTradingProfitUsdt.ValueDecimal,
                    holdMin,
                    _basisMaxHoldMinutes.ValueInt,
                    _basisStopAbsPct.ValueDecimal,
                    out reason))
            {
                SendBotLog(
                    $"🎯 {pair.SecurityName}: basis exit — {reason} " +
                    $"(basis={signedBasis:F3}% tradePnL={tradingPnl:F4} hold={holdMin:F0}m)",
                    LogMessageType.System);
                return true;
            }

            return false;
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

            decimal exitLong = tLong.PriceBestBid;
            decimal exitShort = tShort.PriceBestAsk;
            if (exitLong <= 0m || exitShort <= 0m)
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
