/**
 * FundingSignalCarryTradePNLBot — наследник FundingSignalCarryTradeBot.
 *
 * Двухфазная логика закрытия (v1.2+):
 *  1) После funding settlement считаем PNL_funding по текущим Ask/Bid и settled-ставкам.
 *     Если PNL_funding ≥ 0 — держим позицию (может пережить несколько часов).
 *  2) Если PNL_funding < 0 — включается armed-режим: закрытие при PNL_trading > 0
 *     или безусловно до «PNL Exit Before Minute Of Hour» UTC-часа (default :50).
 *
 * v1.3: Telegram-отчёт после settlement (settled rate + PNL по стакану).
 */
using System;
using OsEngine.Entity;
using OsEngine.Logging;
using OsEngine.OsTrader.Panels;
using OsEngine.OsTrader.Panels.Attributes;
using OsEngine.OsTrader.Panels.Tab;

namespace OsEngine.Robots.Arbitrage
{
    [Bot("FundingSignalCarryTradePNLBot")]
    public class FundingSignalCarryTradePNLBot : FundingSignalCarryTradeBot
    {
        private const string PnlBotName = "FundingSignalCarryTradePNLBot";

        private StrategyParameterInt _pnlExitBeforeMinuteOfHour;

        public FundingSignalCarryTradePNLBot(string name, StartProgram startProgram)
            : base(name, startProgram)
        {
            if (startProgram is StartProgram.IsOsOptimizer or StartProgram.IsTester)
            {
                return;
            }

            _pnlExitBeforeMinuteOfHour = CreateParameter("PNL Exit Before Minute Of Hour", 50, 1, 59, 1, "Settings");
            ParamGuiSettings.Title = "Funding Signal Carry Trade PNL Bot";

            SendBotLog(
                $"✅ {FundingSignalPnlBotVersion.BotName} v{FundingSignalPnlBotVersion.Version} инициализирован — " +
                $"двухфазный выход: PNL_funding gate после settlement, затем PNL_trading>0 " +
                $"(дедлайн :{_pnlExitBeforeMinuteOfHour.ValueInt:D2} UTC); post-settlement отчёт в Telegram",
                LogMessageType.System);
        }

        protected override bool ShouldCloseOpenPair(CarryTradePair pair, DateTime now, out string reason)
        {
            reason = string.Empty;
            int exitBeforeMinute = _pnlExitBeforeMinuteOfHour?.ValueInt ?? 50;

            if (!pair.TradingExitArmed)
            {
                TryProcessFundingSettlementGate(pair, now);
                if (!pair.TradingExitArmed)
                {
                    return false;
                }
            }

            bool tradingKnown = TryCalculateTradePnl(pair, out decimal tradingPnl, out string tradingReason);

            if (!tradingKnown && EnableDebugLogs.ValueBool)
            {
                SendBotLog(
                    $"🔍 {pair.SecurityName}: PNL_trading не рассчитан (armed) — {tradingReason}",
                    LogMessageType.System);
            }

            bool shouldClose = CarryTradeClosePnlLogic.ShouldCloseWhenArmed(
                pair.TradingExitArmedUtc,
                now,
                exitBeforeMinute,
                tradingPnl,
                tradingKnown,
                out reason);

            if (shouldClose)
            {
                pair.FundingOpenWindowMissed = true;
            }

            return shouldClose;
        }

        /// <summary>
        /// После прохождения settlement пересчитывает PNL_funding, шлёт Telegram-отчёт
        /// и либо держит позицию (сдвиг TargetFundingUtc), либо включает armed-режим.
        /// </summary>
        private void TryProcessFundingSettlementGate(CarryTradePair pair, DateTime now)
        {
            if (!CarryTradeClosePnlLogic.IsSettlementReadyForFundingGate(
                    now,
                    pair.TargetFundingUtc,
                    pair.LastProcessedSettlementUtc))
            {
                return;
            }

            DateTime settledUtc = pair.TargetFundingUtc.ToUniversalTime();

            if (!TryResolveSettlementRates(pair, settledUtc, out decimal rateLong, out decimal rateShort, out string rateReason))
            {
                if (EnableDebugLogs.ValueBool)
                {
                    SendBotLog(
                        $"🔍 {pair.SecurityName}: settled rate не получен после settlement " +
                        $"{settledUtc:HH:mm} UTC — {rateReason}",
                        LogMessageType.System);
                }

                return;
            }

            if (!TryCalculateFundingPnl(pair, rateLong, rateShort, out decimal fundingPnl, out string calcReason))
            {
                if (EnableDebugLogs.ValueBool)
                {
                    SendBotLog(
                        $"🔍 {pair.SecurityName}: PNL_funding не рассчитан после settlement " +
                        $"{settledUtc:HH:mm} UTC — {calcReason}",
                        LogMessageType.System);
                }

                return;
            }

            pair.LastProcessedSettlementUtc = settledUtc;
            TrySendSettlementReport(pair, settledUtc, rateLong, rateShort);

            if (CarryTradeClosePnlLogic.ShouldArmTradingExit(fundingPnl))
            {
                pair.TradingExitArmed = true;
                pair.TradingExitArmedUtc = now;
                SendBotLog(
                    $"⚠️ {pair.SecurityName}: settlement {settledUtc:HH:mm} UTC — " +
                    $"PNL_funding={fundingPnl:F4} USDT < 0 → охота за выходом по PNL_trading>0 " +
                    $"(дедлайн :{_pnlExitBeforeMinuteOfHour?.ValueInt ?? 50:D2} UTC)",
                    LogMessageType.System);
                return;
            }

            DateTime nextFunding = CarryTradeClosePnlLogic.GetNextFundingUtcAfterSettlement(
                settledUtc,
                pair.NextFundingTimeLong,
                pair.NextFundingTimeShort);

            if (nextFunding.Year > 1970)
            {
                pair.TargetFundingUtc = nextFunding;
            }

            SendBotLog(
                $"📊 {pair.SecurityName}: settlement {settledUtc:HH:mm} UTC — " +
                $"PNL_funding={fundingPnl:F4} USDT ≥ 0 → держим" +
                (nextFunding.Year > 1970 ? $", след. funding {nextFunding:HH:mm} UTC" : string.Empty),
                LogMessageType.System);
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
                if (EnableDebugLogs.ValueBool)
                {
                    SendBotLog(
                        $"🔍 {pair.SecurityName}: settlement-отчёт не собран — {reason}",
                        LogMessageType.System);
                }

                return;
            }

            SendUserLog(CarryTradeOpenSnapshotBuilder.FormatTelegramMessage(snapshot));
            pair.LastSettlementReportUtc = settledUtc;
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

            BotTabSimple tLong = Connections.GetTabOrFind(pair.LongExIdx, pair.SecurityName);
            BotTabSimple tShort = Connections.GetTabOrFind(pair.ShortExIdx, pair.SecurityName);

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

            return true;
        }

        private bool TryResolveSettlementRates(
            CarryTradePair pair,
            DateTime settledUtc,
            out decimal rateLong,
            out decimal rateShort,
            out string reason)
        {
            rateLong = 0m;
            rateShort = 0m;
            reason = string.Empty;

            BotTabSimple tLong = Connections.GetTabOrFind(pair.LongExIdx, pair.SecurityName);
            BotTabSimple tShort = Connections.GetTabOrFind(pair.ShortExIdx, pair.SecurityName);

            if (tLong == null || tShort == null)
            {
                reason = $"вкладка не найдена (long={tLong != null}, short={tShort != null})";
                return false;
            }

            DateTime now = DateTime.UtcNow;
            Connections.UpdateFundingFromOsEngine(tLong, pair.SecurityName, pair.LongExIdx, now);
            Connections.UpdateFundingFromOsEngine(tShort, pair.SecurityName, pair.ShortExIdx, now);

            bool longOk = CarryTradeSettledFundingRateResolver.TryResolveRateFraction(
                tLong.Funding?.CurrentValue ?? 0m,
                tLong.Funding?.PreviousValue ?? 0m,
                tLong.Funding?.PreviousFundingTime ?? DateTime.MinValue,
                tLong.Funding?.NextFundingTime ?? DateTime.MinValue,
                pair.FundingLong,
                pair.FundingLong,
                settledUtc,
                out rateLong);

            bool shortOk = CarryTradeSettledFundingRateResolver.TryResolveRateFraction(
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

            BotTabSimple tLong = Connections.GetTabOrFind(pair.LongExIdx, pair.SecurityName);
            BotTabSimple tShort = Connections.GetTabOrFind(pair.ShortExIdx, pair.SecurityName);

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

        private bool TryCalculateTradePnl(CarryTradePair pair, out decimal pnl, out string reason)
        {
            pnl = 0m;
            reason = string.Empty;

            if (pair.OpenVolume <= 0m || pair.EntryPriceLong <= 0m || pair.EntryPriceShort <= 0m)
            {
                reason = "нет данных входа (объём/цены входа)";
                return false;
            }

            BotTabSimple tLong = Connections.GetTabOrFind(pair.LongExIdx, pair.SecurityName);
            BotTabSimple tShort = Connections.GetTabOrFind(pair.ShortExIdx, pair.SecurityName);

            if (tLong == null || tShort == null)
            {
                reason = $"вкладка не найдена (long={tLong != null}, short={tShort != null})";
                return false;
            }

            decimal exitLong = tLong.PriceBestBid;
            decimal exitShort = tShort.PriceBestAsk;

            if (exitLong <= 0m || exitShort <= 0m)
            {
                reason = $"нет цены выхода (bidLong={exitLong}, askShort={exitShort})";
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
