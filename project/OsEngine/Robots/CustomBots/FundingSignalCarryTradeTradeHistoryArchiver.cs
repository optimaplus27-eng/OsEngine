using System;
using System.Collections.Generic;
using OsEngine.Entity;
using OsEngine.Logging;
using OsEngine.OsTrader.Panels.Tab;

namespace OsEngine.Robots.Arbitrage
{
    /// <summary>
    /// Архивация закрытой carry-пары в TradeHistory CSV + перенос funding ledger.
    /// </summary>
    public static class CarryTradeTradeHistoryArchiver
    {
        public static bool TryArchiveOnClose(FundingSignalCarryTradeBot bot, CarryTradePair pair) =>
            TryArchiveOnClose(bot, pair, CarryTradeTradeHistoryStore.CsvFileName, exitKindOverride: null);

        /// <summary>
        /// Архивация в указанный CSV (carry_trades / basis_trades).
        /// <paramref name="exitKindOverride"/> — если задан, заменяет ClassifyExitKind.
        /// </summary>
        public static bool TryArchiveOnClose(
            FundingSignalCarryTradeBot bot,
            CarryTradePair pair,
            string csvFileName,
            Func<string, string> exitKindOverride)
        {
            if (bot == null || pair == null || string.IsNullOrWhiteSpace(pair.UniqueComment))
            {
                return false;
            }

            if (!CarryTradePairCoinGuard.TryGetCoin(pair, out string coin))
            {
                coin = pair.SecurityName;
            }

            TryResolveLegPrices(bot, pair, out decimal exitLong, out decimal exitShort, out string hedgeHint);
            CarryTradeArchiveExitSanityLogic.SanitizeExitPrices(
                pair.EntryPriceLong,
                pair.EntryPriceShort,
                ref exitLong,
                ref exitShort,
                out string sanityReason);
            if (!string.IsNullOrEmpty(sanityReason))
            {
                hedgeHint = string.IsNullOrEmpty(hedgeHint)
                    ? sanityReason
                    : hedgeHint + "; " + sanityReason;
                bot.SendBotLog(
                    $"⚠️ {pair.SecurityName}: archive sanity — {sanityReason}",
                    LogMessageType.System);
            }
            decimal volume = pair.OpenVolume;
            if (volume <= 0m)
            {
                volume = TryResolveVolumeFromJournal(bot, pair);
            }

            decimal commissionLong = GetCommissionFraction(bot, pair.LongExIdx);
            decimal commissionShort = GetCommissionFraction(bot, pair.ShortExIdx);

            decimal pnlTrading = 0m;
            string pnlUnknownReason = string.Empty;
            if (!CarryTradeArchiveTradingPnlLogic.TryCalculate(
                    pair.EntryPriceLong,
                    pair.EntryPriceShort,
                    exitLong,
                    exitShort,
                    volume,
                    commissionLong,
                    commissionShort,
                    out pnlTrading,
                    out pnlUnknownReason))
            {
                bot.SendBotLog(
                    $"⚠️ {pair.SecurityName}: archive {pnlUnknownReason} — trading PnL not counted",
                    LogMessageType.System);
            }

            decimal pnlFunding = pair.AccumulatedFundingNetUsdt;
            decimal pnlTotal = pnlTrading + pnlFunding;
            decimal capital = pair.EntryPriceLong * volume + pair.EntryPriceShort * volume;
            decimal roi = capital > 0m ? pnlTotal / capital * 100m : 0m;

            DateTime openUtc = pair.EntryTime != DateTime.MinValue ? pair.EntryTime.ToUniversalTime() : DateTime.UtcNow;
            DateTime journalCloseUtc = TryResolveCloseTime(bot, pair);
            DateTime closeUtc = CarryTradeTradeHistoryArchiveLogic.ResolveCloseTimeUtc(
                openUtc,
                journalCloseUtc,
                pair.ClosingSinceUtc,
                DateTime.UtcNow,
                pair.FundingSettlementCount);

            decimal holdMin = CarryTradeTradeHistoryArchiveLogic.CalculateHoldMinutes(openUtc, closeUtc);
            string exitDetail = !string.IsNullOrWhiteSpace(pair.LastCloseReason)
                ? pair.LastCloseReason
                : hedgeHint;
            if (!string.IsNullOrEmpty(pnlUnknownReason))
            {
                exitDetail = CarryTradeArchiveTradingPnlLogic.AppendUnknownFlag(
                    exitDetail,
                    pnlUnknownReason);
            }
            string exitKind = exitKindOverride != null
                ? exitKindOverride(exitDetail ?? string.Empty)
                : CarryTradeTradeHistoryArchiveLogic.ClassifyExitKind(
                    exitDetail,
                    pair.TradingExitArmed,
                    pair.FundingSettlementCount);

            decimal entryPnl = pair.EntryForecastPnlPct != 0m ? pair.EntryForecastPnlPct : pair.EstimatedPnl;
            decimal lsShort = pair.EntryLsAccountsShort != 0m
                ? pair.EntryLsAccountsShort
                : pair.LsRatioAccountsShort;
            decimal priceSpreadClose = 0m;
            decimal midClose = (exitLong + exitShort) / 2m;
            if (midClose > 0m && exitLong > 0m && exitShort > 0m)
            {
                priceSpreadClose = Math.Abs(exitLong - exitShort) / midClose * 100m;
            }

            List<string> exchangeIds = BuildExchangeIdList(bot);
            var row = new CarryTradeTradeHistoryRow
            {
                UniqueComment = pair.UniqueComment,
                Coin = coin,
                LongExchange = CarryTradeSnapshotFormatting.ResolveExchangeName(
                    exchangeIds, pair.LongExIdx, pair.LongExName),
                ShortExchange = CarryTradeSnapshotFormatting.ResolveExchangeName(
                    exchangeIds, pair.ShortExIdx, pair.ShortExName),
                OpenTimeUtc = openUtc,
                CloseTimeUtc = closeUtc,
                HoldMinutes = holdMin,
                Volume = volume,
                EntryPnlPct = entryPnl,
                SpreadFund = pair.FundingShort - pair.FundingLong,
                PriceSpreadPct = pair.PriceLegSpreadPct,
                PriorityScore = pair.OpenPriorityScore,
                PriorityTier = pair.OpenPriorityTier ?? string.Empty,
                HasBookLiquidity = pair.HasBookLiquidity,
                EntryPriceLong = pair.EntryPriceLong,
                EntryPriceShort = pair.EntryPriceShort,
                ExitPriceLong = exitLong,
                ExitPriceShort = exitShort,
                PnlTradingUsdt = pnlTrading,
                PnlFundingUsdt = pnlFunding,
                PnlTotalUsdt = pnlTotal,
                RoiPercent = roi,
                FundingSettlementCount = pair.FundingSettlementCount,
                TradingExitArmed = pair.TradingExitArmed,
                ExitKind = exitKind,
                ExitReasonDetail = exitDetail ?? string.Empty,
                IsPaper = bot.UsePaperTrading.ValueBool,
                TimeArmedUtc = pair.TradingExitArmedUtc,
                LsAccountsShort = lsShort,
                IsTradFi = pair.IsTradFiEntry || bot.IsTradFiCoinForHistory(coin),
                IsBestPnlEntry = pair.IsBestPnlEntry,
                PriceSpreadClosePct = priceSpreadClose
            };

            bool saved = CarryTradeTradeHistoryStore.TryAppend(
                row,
                directory: null,
                fileName: string.IsNullOrWhiteSpace(csvFileName)
                    ? CarryTradeTradeHistoryStore.CsvFileName
                    : csvFileName);
            if (saved)
            {
                CarryTradeTradeHistoryStore.TryArchiveLedger(pair.UniqueComment);
            }

            return saved;
        }

        private static List<string> BuildExchangeIdList(FundingSignalCarryTradeBot bot)
        {
            var result = new List<string>();
            if (bot?.ExchangeIds == null)
            {
                return result;
            }

            foreach (var param in bot.ExchangeIds)
            {
                result.Add(param?.ValueString ?? string.Empty);
            }

            return result;
        }

        private static decimal GetCommissionFraction(FundingSignalCarryTradeBot bot, int exchangeIdx)
        {
            if (bot?.CommissionPercents == null ||
                exchangeIdx < 0 ||
                exchangeIdx >= bot.CommissionPercents.Count)
            {
                return 0m;
            }

            return bot.CommissionPercents[exchangeIdx].ValueDecimal / 100m;
        }

        private static decimal TryResolveVolumeFromJournal(FundingSignalCarryTradeBot bot, CarryTradePair pair)
        {
            foreach (Position pos in EnumeratePairPositions(bot, pair, includeDone: true))
            {
                if (pos != null && pos.OpenVolume > 0m)
                {
                    return pos.OpenVolume;
                }
            }

            return 0m;
        }

        private static DateTime TryResolveCloseTime(FundingSignalCarryTradeBot bot, CarryTradePair pair)
        {
            DateTime maxClose = DateTime.MinValue;
            foreach (Position pos in EnumeratePairPositions(bot, pair, includeDone: true))
            {
                if (pos == null)
                {
                    continue;
                }

                DateTime close = pos.TimeClose;
                if (close.Year <= 1970)
                {
                    continue;
                }

                if (close.Kind == DateTimeKind.Local)
                {
                    close = close.ToUniversalTime();
                }
                else if (close.Kind == DateTimeKind.Unspecified)
                {
                    close = DateTime.SpecifyKind(close, DateTimeKind.Utc);
                }

                if (close > maxClose)
                {
                    maxClose = close;
                }
            }

            return maxClose;
        }

        private static void TryResolveLegPrices(
            FundingSignalCarryTradeBot bot,
            CarryTradePair pair,
            out decimal exitLong,
            out decimal exitShort,
            out string hedgeHint)
        {
            exitLong = 0m;
            exitShort = 0m;
            hedgeHint = string.Empty;

            foreach (Position pos in EnumeratePairPositions(bot, pair, includeDone: true))
            {
                if (pos == null)
                {
                    continue;
                }

                decimal price = pos.ClosePrice > 0m ? pos.ClosePrice : pos.EntryPrice;
                if (pos.Direction == Side.Buy)
                {
                    exitLong = price;
                }
                else if (pos.Direction == Side.Sell)
                {
                    exitShort = price;
                }

                if (!string.IsNullOrWhiteSpace(pos.SignalTypeClose) &&
                    pos.SignalTypeClose.StartsWith(CarryTradeLegIntegrityLogic.HedgeCloseSignal, StringComparison.Ordinal))
                {
                    hedgeHint = pos.SignalTypeClose;
                }
            }

            if (exitLong <= 0m || exitShort <= 0m)
            {
                TryResolveLiveExitPrices(bot, pair, ref exitLong, ref exitShort);
            }
        }

        private static void TryResolveLiveExitPrices(
            FundingSignalCarryTradeBot bot,
            CarryTradePair pair,
            ref decimal exitLong,
            ref decimal exitShort)
        {
            if (!CarryTradePairCoinGuard.TryGetCoin(pair, out string coin))
            {
                coin = pair.SecurityName;
            }

            BotTabSimple tLong = bot.Connections.GetTabOrFind(pair.LongExIdx, coin);
            BotTabSimple tShort = bot.Connections.GetTabOrFind(pair.ShortExIdx, coin);

            if (exitLong <= 0m && tLong != null && tLong.PriceBestBid > 0m)
            {
                exitLong = tLong.PriceBestBid;
            }

            if (exitShort <= 0m && tShort != null && tShort.PriceBestAsk > 0m)
            {
                exitShort = tShort.PriceBestAsk;
            }
        }

        private static IEnumerable<Position> EnumeratePairPositions(
            FundingSignalCarryTradeBot bot,
            CarryTradePair pair,
            bool includeDone)
        {
            if (bot?.Connections == null || pair == null)
            {
                yield break;
            }

            foreach (BotTabSimple tab in bot.Connections.EnumerateAllScreenerTabs())
            {
                if (tab?.PositionsAll == null)
                {
                    continue;
                }

                foreach (Position pos in CarryTradeJournalSnapshot.SnapshotPositions(tab.PositionsAll))
                {
                    if (pos == null || !CarryTradeSignalComment.IsCarryTradeOpenSignal(pos.SignalTypeOpen))
                    {
                        continue;
                    }

                    if (!CarryTradeJournalLegTabPolicy.MatchesPairLeg(pos.SignalTypeOpen, pos.Number, pair))
                    {
                        continue;
                    }

                    if (!includeDone &&
                        pos.State != PositionStateType.Open &&
                        pos.State != PositionStateType.Opening &&
                        pos.State != PositionStateType.Closing)
                    {
                        continue;
                    }

                    yield return pos;
                }
            }
        }
    }
}
