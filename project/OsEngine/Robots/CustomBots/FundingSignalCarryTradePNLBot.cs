/**
 * FundingSignalCarryTradePNLBot — наследник FundingSignalCarryTradeBot.
 *
 * Двухфазная логика закрытия (v1.2):
 *  1) После funding settlement считаем PNL_funding по текущим Ask/Bid и live-ставкам.
 *     Если PNL_funding ≥ 0 — держим позицию (может пережить несколько часов).
 *  2) Если PNL_funding < 0 — включается armed-режим: закрытие при PNL_trading > 0
 *     или безусловно до «PNL Exit Before Minute Of Hour» UTC-часа (default :50).
 *
 * Формулы:
 *   ПолученныйФандинг = AskЛонг·qty·rateЛонг·(−1) + BidШорт·qty·rateШорт·(−1)
 *   PNL_funding = ПолученныйФандинг − Комиссии4Сделки (Ask лонг + Bid шорт, как FullBot)
 *   PNL_trading = (BidЛонг−ВходЛонг)·qty + (ВходШорт−AskШорт)·qty − Комиссии4Сделки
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
                $"(дедлайн :{_pnlExitBeforeMinuteOfHour.ValueInt:D2} UTC)",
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
        /// После прохождения settlement пересчитывает PNL_funding и либо держит позицию
        /// (сдвиг TargetFundingUtc), либо включает armed-режим.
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

            if (!TryCalculateFundingPnl(pair, out decimal fundingPnl, out string calcReason))
            {
                if (EnableDebugLogs.ValueBool)
                {
                    SendBotLog(
                        $"🔍 {pair.SecurityName}: PNL_funding не рассчитан после settlement " +
                        $"{pair.TargetFundingUtc:HH:mm} UTC — {calcReason}",
                        LogMessageType.System);
                }

                return;
            }

            DateTime settledUtc = pair.TargetFundingUtc.ToUniversalTime();
            pair.LastProcessedSettlementUtc = settledUtc;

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

        private bool TryCalculateFundingPnl(CarryTradePair pair, out decimal pnl, out string reason)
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

            decimal rateLong = pair.FundingLong;
            decimal rateShort = pair.FundingShort;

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

        public override string GetNameStrategyType() => PnlBotName;
    }
}
