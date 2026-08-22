/**
 * FundingSignalPredictiveCarryTradeBot — sibling PricePNL.
 *
 * Вход: funding velocity + acceleration вне kill-zone (−30m / +15m).
 * Выход: тот же HOLD → ARMED → :50 / MaxHold / DeadBook (PNL).
 * Тот же current.csv, что PricePNL. Один Live, второй Paper (или Off).
 * Два Live на одном счёте — двойные ордера на ту же пару.
 *
 * v0.1.2: память finalize — без новых коллекций/таймеров.
 * v0.1.1: общий current.csv; запрет только два Live.
 * v0.1.0: inherit PNL v1.3.145 / core v1.6.156; zero-new-REST; edge floor только в shadow.
 */
using System;
using OsEngine.Entity;
using OsEngine.Logging;
using OsEngine.OsTrader.Panels;
using OsEngine.OsTrader.Panels.Attributes;

namespace OsEngine.Robots.Arbitrage
{
    [Bot("FundingSignalPredictiveCarryTradeBot")]
    public class FundingSignalPredictiveCarryTradeBot : FundingSignalCarryTradePNLBot
    {
        private StrategyParameterDecimal _predMinVelocity;
        private StrategyParameterDecimal _predMaxVelocity;
        private StrategyParameterDecimal _predMinAcceleration;
        private StrategyParameterInt _predKillZoneBeforeMin;
        private StrategyParameterInt _predKillZoneAfterMin;
        private StrategyParameterBool _predRequireCrossExDeltaVelocity;

        internal override string ExecutorDisplayVersion =>
            $"{FundingSignalPredictiveBotVersion.Version} " +
            $"(PNL {FundingSignalPnlBotVersion.Version}, " +
            $"{FundingSignalBotVersion.LogName} {FundingSignalBotVersion.Version})";

        internal override bool UsesPredictiveEntry => true;

        internal override bool RequiresFundingSettlementInNearestHour => false;

        internal override string PredictiveShadowLogDirectory =>
            FundingSignalPredictiveBotVersion.ShadowDirectory;

        public FundingSignalPredictiveCarryTradeBot(string name, StartProgram startProgram)
            : base(name, startProgram)
        {
            if (startProgram is StartProgram.IsOsOptimizer or StartProgram.IsTester)
            {
                return;
            }

            const string tab = "Predictive";
            _predMinVelocity = CreateParameter(
                "Min Velocity (15m)",
                PredictiveFundingSignalLogic.DefaultMinVelocity,
                0.000001m,
                0.001m,
                0.000001m,
                tab);
            _predMaxVelocity = CreateParameter(
                "Max Velocity (15m)",
                PredictiveFundingSignalLogic.DefaultMaxVelocity,
                0.00001m,
                0.01m,
                0.00001m,
                tab);
            _predMinAcceleration = CreateParameter(
                "Min Acceleration",
                PredictiveFundingSignalLogic.DefaultMinAcceleration,
                -0.001m,
                0.001m,
                0.000001m,
                tab);
            _predKillZoneBeforeMin = CreateParameter("Kill Zone Before (min)", 30, 1, 180, 1, tab);
            _predKillZoneAfterMin = CreateParameter("Kill Zone After (min)", 15, 0, 120, 1, tab);
            _predRequireCrossExDeltaVelocity = CreateParameter(
                "Require Cross-Ex Δvelocity",
                false,
                tab);

            if (EnablePredictiveShadowLog != null)
            {
                EnablePredictiveShadowLog.ValueBool = true;
            }

            if (WarmTierMinutes != null && WarmTierMinutes.ValueInt == 120)
            {
                WarmTierMinutes.ValueInt = 240;
            }

            ParamGuiSettings.Title = "Funding Signal Predictive Carry Trade";
            CarryTradeParameterUiHints.Apply(ParamGuiSettings, isPnlExecutor: true);
            CarryTradeParameterUiHints.ApplyPredictive(ParamGuiSettings);

            SendBotLog(
                $"✅ {FundingSignalPredictiveBotVersion.BotName} " +
                $"v{FundingSignalPredictiveBotVersion.Version} — predictive entry + PNL exit; " +
                $"Paper={UsePaperTrading?.ValueBool}; Regime={Regime?.ValueString}; " +
                $"Signals={SignalsPath?.ValueString}; " +
                $"kill −{_predKillZoneBeforeMin.ValueInt}m/+{_predKillZoneAfterMin.ValueInt}m; " +
                $"shadow {FundingSignalPredictiveBotVersion.ShadowDirectory}. " +
                "CSV общий с PricePNL; Live только у одного из двух.",
                LogMessageType.System);

            if (UsePaperTrading != null && !UsePaperTrading.ValueBool)
            {
                SendBotLog(
                    "⚠️ Predictive Live: PricePNL должен быть Paper или Regime Off/OnlyClose. " +
                    "Два Live на одном current.csv откроют одну пару дважды на том же счёте.",
                    LogMessageType.Error);
            }
        }

        public override string GetNameStrategyType() => FundingSignalPredictiveBotVersion.BotName;

        protected override bool IsPairEligibleForOpen(
            CarryTradePair pair,
            DateTime nowUtc,
            double minutesToNearestFunding,
            out string skipReason)
        {
            skipReason = "no_rates";
            if (pair == null || !TryGetLiveFundingRates(pair, out decimal rateLong, out decimal rateShort, out int periodHours))
            {
                return false;
            }

            DateTime nextFunding = FundingTimingLogic.GetNearestFutureFundingUtc(
                nowUtc,
                pair.NextFundingTimeLong,
                pair.NextFundingTimeShort);

            PredictiveCarrySnapshot snap = PredictiveFundingSignalLogic.BuildSnapshot(
                PredictiveHistory,
                pair.LongExName,
                pair.ShortExName,
                pair.SecurityName,
                rateLong,
                rateShort,
                nextFunding,
                PredictiveFundingSignalLogic.ResolvePeriodSeconds(periodHours),
                nowUtc,
                recordNow: false);

            PredictiveFundingSignalResult gate = PredictiveFundingSignalLogic.EvaluateBotGate(
                snap.Spread,
                snap.SpreadVelocity,
                snap.SpreadAcceleration,
                snap.VelLong,
                snap.VelShort,
                snap.SecsToFunding,
                snap.PeriodSec,
                snap.HistoryWarm,
                _predMinVelocity?.ValueDecimal ?? PredictiveFundingSignalLogic.DefaultMinVelocity,
                _predMaxVelocity?.ValueDecimal ?? PredictiveFundingSignalLogic.DefaultMaxVelocity,
                _predMinAcceleration?.ValueDecimal ?? PredictiveFundingSignalLogic.DefaultMinAcceleration,
                (_predKillZoneBeforeMin?.ValueInt ?? 30) * 60,
                (_predKillZoneAfterMin?.ValueInt ?? 15) * 60,
                _predRequireCrossExDeltaVelocity?.ValueBool ?? false);

            skipReason = gate.ShouldEnter ? null : gate.Reason;
            return gate.ShouldEnter;
        }

        protected override string FormatOpenWindowLog(
            DateTime nowUtc,
            DateTime targetFundingUtc,
            int batchCount,
            string coins)
        {
            return
                $"⏰ {nowUtc:HH:mm} UTC — settlement {targetFundingUtc:HH:mm} UTC, " +
                "predictive gate; " +
                $"batch {batchCount} пар ({coins})";
        }
    }
}
