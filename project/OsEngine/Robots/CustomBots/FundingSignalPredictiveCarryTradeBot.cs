/**
 * FundingSignalPredictiveCarryTradeBot — sibling PricePNL.
 *
 * Вход: funding velocity + acceleration вне kill-zone (−30m / +15m).
 * Выход: тот же HOLD → ARMED → :50 / MaxHold / DeadBook (PNL).
 * Тот же current.csv, что PricePNL. Один Live, второй Paper (или Off).
 * Два Live на одном счёте — двойные ордера на ту же пару.
 *
 * v0.1.6: Warm Tier ctor 480 (8h gap); roll-forward NextFundingTime 1/4/8h + grace 20м (core).
 * v0.1.5: Warm Tier 240 (ctor); память finalize.
 * v0.1.4: warm по velocity; gate 15м; seed shadow; hot=0 off; cap 24; меньше ⛔.
 * v0.1.3: UI — velocity/accel в bp/15m; clock 5–60м скрыт; warm 50/240/12.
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
        private StrategyParameterDecimal _predMinVelocityBp;
        private StrategyParameterDecimal _predMaxVelocityBp;
        private StrategyParameterDecimal _predMinAccelerationBp;
        private StrategyParameterInt _predKillZoneBeforeMin;
        private StrategyParameterInt _predKillZoneAfterMin;
        private StrategyParameterBool _predRequireCrossExDivVelocity;

        internal override string ExecutorDisplayVersion =>
            $"{FundingSignalPredictiveBotVersion.Version} " +
            $"(PNL {FundingSignalPnlBotVersion.Version}, " +
            $"{FundingSignalBotVersion.LogName} {FundingSignalBotVersion.Version})";

        internal override bool UsesPredictiveEntry => true;

        internal override bool RequiresFundingSettlementInNearestHour => false;

        internal override string PredictiveShadowLogDirectory =>
            FundingSignalPredictiveBotVersion.ShadowDirectory;

        internal override int WarmOpenAtMinutesForCap => 0;

        internal override PredictiveBotGateParams ResolvePredictiveGateParams()
        {
            decimal maxBp = _predMaxVelocityBp?.ValueDecimal ?? PredictiveFundingSignalLogic.DefaultMaxVelocityBp;
            return new PredictiveBotGateParams
            {
                MinVelocity = PredictiveFundingSignalLogic.BpToRate(
                    _predMinVelocityBp?.ValueDecimal ?? PredictiveFundingSignalLogic.DefaultMinVelocityBp),
                MaxVelocity = maxBp <= 0m ? 0m : PredictiveFundingSignalLogic.BpToRate(maxBp),
                MinAcceleration = PredictiveFundingSignalLogic.BpToRate(
                    _predMinAccelerationBp?.ValueDecimal ?? PredictiveFundingSignalLogic.DefaultMinAccelerationBp),
                KillBeforeSec = (_predKillZoneBeforeMin?.ValueInt ?? 30) * 60,
                KillAfterSec = (_predKillZoneAfterMin?.ValueInt ?? 15) * 60,
                RequireDiv = _predRequireCrossExDivVelocity?.ValueBool ?? false
            };
        }

        internal override void PopulatePredictiveWarmRank(
            WarmPairRankInput input,
            CarryTradePair pair,
            DateTime nowUtc)
        {
            if (input == null || pair == null)
            {
                return;
            }

            if (!TryGetLiveFundingRates(pair, out decimal rateLong, out decimal rateShort, out int periodHours))
            {
                return;
            }

            PredictiveBotGateParams gate = ResolvePredictiveGateParams();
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

            input.AbsSpreadVelocity = Math.Abs(snap.SpreadVelocity);
            bool warm = PredictiveFundingSignalLogic.IsGateHistoryWarm(
                snap.Warm15,
                snap.Warm30,
                gate.MinAcceleration);
            input.PreferPredictiveGate = warm &&
                snap.SpreadVelocity >= gate.MinVelocity &&
                (gate.MaxVelocity <= 0m || snap.SpreadVelocity <= gate.MaxVelocity);
        }

        public FundingSignalPredictiveCarryTradeBot(string name, StartProgram startProgram)
            : base(name, startProgram)
        {
            if (startProgram is StartProgram.IsOsOptimizer or StartProgram.IsTester)
            {
                return;
            }

            const string tab = "Predictive";
            _predMinVelocityBp = CreateParameter(
                "Min Velocity (bp/15m)",
                PredictiveFundingSignalLogic.DefaultMinVelocityBp,
                0.01m,
                5m,
                0.01m,
                tab);
            _predMaxVelocityBp = CreateParameter(
                "Max Velocity (bp/15m)",
                PredictiveFundingSignalLogic.DefaultMaxVelocityBp,
                0m,
                20m,
                0.05m,
                tab);
            _predMinAccelerationBp = CreateParameter(
                "Min Accel (bp/15m)",
                PredictiveFundingSignalLogic.DefaultMinAccelerationBp,
                -5m,
                5m,
                0.01m,
                tab);
            _predKillZoneBeforeMin = CreateParameter("Kill Zone Before (min)", 30, 1, 180, 1, tab);
            _predKillZoneAfterMin = CreateParameter("Kill Zone After (min)", 15, 0, 120, 1, tab);
            _predRequireCrossExDivVelocity = CreateParameter(
                "Require Cross-Ex Div Velocity",
                false,
                tab);

            if (EnablePredictiveShadowLog != null)
            {
                EnablePredictiveShadowLog.ValueBool = true;
            }

            if (MaxWarmCoins != null && (MaxWarmCoins.ValueInt == 8 || MaxWarmCoins.ValueInt == 50))
            {
                MaxWarmCoins.ValueInt = 24;
            }

            if (MaxTabsPerExchange != null && MaxTabsPerExchange.ValueInt == 6)
            {
                MaxTabsPerExchange.ValueInt = 12;
            }

            if (WarmTierMinutes != null && WarmTierMinutes.ValueInt < 480)
            {
                int was = WarmTierMinutes.ValueInt;
                WarmTierMinutes.ValueInt = 480;
                SendBotLog(
                    $"📐 Warm Tier {was} → 480 мин (8h cycle + буфер 15м + kill −30м).",
                    LogMessageType.System);
            }

            int seeded = PredictiveFundingShadowStore.TrySeedHistory(
                PredictiveHistory,
                PredictiveShadowLogDirectory,
                DateTime.UtcNow,
                TimeSpan.FromMinutes(45));
            if (seeded > 0)
            {
                SendBotLog(
                    $"📥 Predictive history seed {seeded} samples ← {PredictiveShadowLogDirectory}",
                    LogMessageType.System);
            }

            ParamGuiSettings.Title = "Funding Signal Predictive Carry Trade";
            CarryTradeParameterUiHints.Apply(ParamGuiSettings, isPnlExecutor: true);
            CarryTradeParameterUiHints.ApplyPredictive(ParamGuiSettings);

            SendBotLog(
                $"✅ {FundingSignalPredictiveBotVersion.BotName} " +
                $"v{FundingSignalPredictiveBotVersion.Version} — predictive entry + PNL exit; " +
                $"Paper={UsePaperTrading?.ValueBool}; Regime={Regime?.ValueString}; " +
                $"Signals={SignalsPath?.ValueString}; " +
                $"vel {_predMinVelocityBp.ValueDecimal:0.##}–{_predMaxVelocityBp.ValueDecimal:0.##} bp/15m; " +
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

            PredictiveBotGateParams gateParams = ResolvePredictiveGateParams();
            bool gateWarm = PredictiveFundingSignalLogic.IsGateHistoryWarm(
                snap.Warm15,
                snap.Warm30,
                gateParams.MinAcceleration);

            PredictiveFundingSignalResult gate = PredictiveFundingSignalLogic.EvaluateBotGate(
                snap.Spread,
                snap.SpreadVelocity,
                snap.SpreadAcceleration,
                snap.VelLong,
                snap.VelShort,
                snap.SecsToFunding,
                snap.PeriodSec,
                gateWarm,
                gateParams.MinVelocity,
                gateParams.MaxVelocity,
                gateParams.MinAcceleration,
                gateParams.KillBeforeSec,
                gateParams.KillAfterSec,
                gateParams.RequireDiv);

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
