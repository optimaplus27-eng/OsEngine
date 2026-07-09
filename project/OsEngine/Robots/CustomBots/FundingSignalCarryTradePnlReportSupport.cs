/**
 * Аналитический отчёт FundingSignalCarryTradePNLBot: сбор сделок, фильтры, агрегации, CSV.
 */
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using OsEngine.Entity;
using OsEngine.OsTrader.Panels.Tab;

namespace OsEngine.Robots.Arbitrage
{
    public enum CarryTradePnlReportDateBasis
    {
        CloseTime,
        OpenTime
    }

    public enum CarryTradePnlReportPnlFilter
    {
        Any,
        Positive,
        Negative
    }

    public enum CarryTradePnlReportDealStatus
    {
        Open,
        Closed
    }

    public enum CarryTradeEntryJustification
    {
        Ok,
        Questionable,
        Doubtful
    }

    public sealed class CarryTradePnlReportFilter
    {
        public DateTime FromUtc { get; set; }
        public DateTime ToUtc { get; set; }
        public CarryTradePnlReportDateBasis DateBasis { get; set; } = CarryTradePnlReportDateBasis.CloseTime;
        public CarryTradePnlReportPnlFilter PnlFilter { get; set; } = CarryTradePnlReportPnlFilter.Any;
        public string Coin { get; set; } = string.Empty;
        public bool IncludeOpen { get; set; } = true;
        public bool IncludeClosed { get; set; } = true;
    }

    public sealed class CarryTradePnlReportDeal
    {
        public CarryTradePnlReportDealStatus Status { get; set; }
        public string UniqueComment { get; set; } = string.Empty;
        public string Coin { get; set; } = string.Empty;
        public string LongExchange { get; set; } = string.Empty;
        public string ShortExchange { get; set; } = string.Empty;
        public DateTime OpenTimeUtc { get; set; }
        public DateTime? CloseTimeUtc { get; set; }
        public double HoldMinutes { get; set; }
        public decimal Volume { get; set; }
        public decimal EntryPnlPct { get; set; }
        public decimal SpreadFund { get; set; }
        public decimal PriceSpreadPct { get; set; }
        public int PriorityScore { get; set; }
        public string PriorityTier { get; set; } = string.Empty;
        public bool HasBookLiquidity { get; set; }
        public decimal PnlTradingUsdt { get; set; }
        public decimal PnlFundingUsdt { get; set; }
        public decimal PnlTotalUsdt { get; set; }
        public decimal RoiPercent { get; set; }
        public int FundingSettlementCount { get; set; }
        public bool TradingExitArmed { get; set; }
        public string ExitKind { get; set; } = string.Empty;
        public string ExitReasonDetail { get; set; } = string.Empty;
        public bool IsPaper { get; set; }
        public CarryTradeEntryJustification Justification { get; set; }
        public decimal EntryVsFactPnlDeltaPct { get; set; }
    }

    public sealed class CarryTradePnlReportSummary
    {
        public int TotalDeals { get; set; }
        public int OpenDeals { get; set; }
        public int ClosedDeals { get; set; }
        public int WinningDeals { get; set; }
        public decimal WinRatePercent { get; set; }
        public decimal TotalPnlUsdt { get; set; }
        public decimal TotalTradingPnlUsdt { get; set; }
        public decimal TotalFundingPnlUsdt { get; set; }
        public decimal AverageRoiPercent { get; set; }
        public double AverageHoldMinutes { get; set; }
        public double AverageSettlements { get; set; }
        public int ArmedExits { get; set; }
        public int ForcedCloses { get; set; }
    }

    public sealed class CarryTradePnlReportGroupingRow
    {
        public string Key { get; set; } = string.Empty;
        public int Count { get; set; }
        public int Wins { get; set; }
        public decimal WinRatePercent { get; set; }
        public decimal TotalPnlUsdt { get; set; }
        public decimal AverageRoiPercent { get; set; }
        public double AverageHoldMinutes { get; set; }
    }

    public sealed class CarryTradePnlReportResult
    {
        public CarryTradePnlReportFilter Filter { get; set; }
        public List<CarryTradePnlReportDeal> Deals { get; set; } = new List<CarryTradePnlReportDeal>();
        public CarryTradePnlReportSummary Summary { get; set; } = new CarryTradePnlReportSummary();
        public List<CarryTradePnlReportGroupingRow> ByCoin { get; set; } = new List<CarryTradePnlReportGroupingRow>();
        public List<CarryTradePnlReportGroupingRow> ByLongExchange { get; set; } = new List<CarryTradePnlReportGroupingRow>();
        public List<CarryTradePnlReportGroupingRow> ByShortExchange { get; set; } = new List<CarryTradePnlReportGroupingRow>();
        public List<CarryTradePnlReportGroupingRow> ByExchangePair { get; set; } = new List<CarryTradePnlReportGroupingRow>();
        public List<CarryTradePnlReportGroupingRow> ByExitKind { get; set; } = new List<CarryTradePnlReportGroupingRow>();
        public List<string> AvailableCoins { get; set; } = new List<string>();
        public List<string> Conclusions { get; set; } = new List<string>();
        public List<string> Recommendations { get; set; } = new List<string>();
    }

    public static class CarryTradePnlReportCollector
    {
        public static CarryTradePnlReportResult Build(FundingSignalCarryTradePNLBot bot, CarryTradePnlReportFilter filter)
        {
            filter ??= CreateDefaultFilter();
            GetExchangeCatalog(bot, out List<string> exchangeIds, out List<string> screenerTabNames);
            var allDeals = new List<CarryTradePnlReportDeal>();
            var seenComments = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (CarryTradeTradeHistoryRow row in CarryTradeTradeHistoryStore.ReadAll())
            {
                CarryTradePnlReportDeal deal = FromHistoryRow(row, exchangeIds, screenerTabNames);
                allDeals.Add(deal);
                seenComments.Add(deal.UniqueComment);
            }

            foreach (CarryTradePair pair in bot.Connections.GetActiveTradePairsSnapshot())
            {
                if (pair == null || string.IsNullOrWhiteSpace(pair.UniqueComment))
                {
                    continue;
                }

                if (!OpenPositionConnectionPolicy.PairHasOpenLegs(pair) && !pair.HasOpenPosition)
                {
                    continue;
                }

                if (seenComments.Contains(pair.UniqueComment))
                {
                    continue;
                }

                allDeals.Add(BuildOpenDeal(bot, pair, exchangeIds));
                seenComments.Add(pair.UniqueComment);
            }

            List<CarryTradePnlReportDeal> filtered = ApplyFilter(allDeals, filter);
            var result = new CarryTradePnlReportResult
            {
                Filter = filter,
                Deals = filtered.OrderByDescending(d => d.CloseTimeUtc ?? d.OpenTimeUtc).ToList(),
                AvailableCoins = allDeals
                    .Select(d => d.Coin)
                    .Where(c => !string.IsNullOrWhiteSpace(c))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(c => c, StringComparer.OrdinalIgnoreCase)
                    .ToList()
            };

            result.Summary = BuildSummary(filtered);
            result.ByCoin = GroupBy(filtered, d => d.Coin);
            result.ByLongExchange = GroupBy(filtered, d => d.LongExchange);
            result.ByShortExchange = GroupBy(filtered, d => d.ShortExchange);
            result.ByExchangePair = GroupBy(filtered, d => $"{d.LongExchange} → {d.ShortExchange}");
            result.ByExitKind = GroupBy(filtered, d => string.IsNullOrWhiteSpace(d.ExitKind) ? "—" : d.ExitKind);
            CarryTradePnlReportInsights.AppendInsights(result, bot);
            return result;
        }

        public static CarryTradePnlReportFilter CreateDefaultFilter()
        {
            DateTime to = DateTime.UtcNow;
            return new CarryTradePnlReportFilter
            {
                FromUtc = to.AddDays(-30),
                ToUtc = to,
                DateBasis = CarryTradePnlReportDateBasis.CloseTime,
                PnlFilter = CarryTradePnlReportPnlFilter.Any,
                IncludeOpen = true,
                IncludeClosed = true
            };
        }

        private static void GetExchangeCatalog(
            FundingSignalCarryTradePNLBot bot,
            out List<string> exchangeIds,
            out List<string> screenerTabNames)
        {
            exchangeIds = new List<string>();
            screenerTabNames = new List<string>();
            if (bot == null)
            {
                return;
            }

            if (bot.ExchangeIds != null)
            {
                foreach (var param in bot.ExchangeIds)
                {
                    exchangeIds.Add(param?.ValueString ?? string.Empty);
                }
            }

            if (bot.Screeners != null)
            {
                foreach (var screener in bot.Screeners)
                {
                    screenerTabNames.Add(screener?.TabName ?? string.Empty);
                }
            }
        }

        private static CarryTradePnlReportDeal FromHistoryRow(
            CarryTradeTradeHistoryRow row,
            IReadOnlyList<string> exchangeIds,
            IReadOnlyList<string> screenerTabNames)
        {
            var deal = new CarryTradePnlReportDeal
            {
                Status = CarryTradePnlReportDealStatus.Closed,
                UniqueComment = row.UniqueComment,
                Coin = row.Coin,
                LongExchange = CarryTradeSnapshotFormatting.ResolveStoredExchangeName(
                    exchangeIds, screenerTabNames, row.LongExchange),
                ShortExchange = CarryTradeSnapshotFormatting.ResolveStoredExchangeName(
                    exchangeIds, screenerTabNames, row.ShortExchange),
                OpenTimeUtc = row.OpenTimeUtc,
                CloseTimeUtc = row.CloseTimeUtc,
                HoldMinutes = (double)row.HoldMinutes,
                Volume = row.Volume,
                EntryPnlPct = row.EntryPnlPct,
                SpreadFund = row.SpreadFund,
                PriceSpreadPct = row.PriceSpreadPct,
                PriorityScore = row.PriorityScore,
                PriorityTier = row.PriorityTier,
                HasBookLiquidity = row.HasBookLiquidity,
                PnlTradingUsdt = row.PnlTradingUsdt,
                PnlFundingUsdt = row.PnlFundingUsdt,
                PnlTotalUsdt = row.PnlTotalUsdt,
                RoiPercent = row.RoiPercent,
                FundingSettlementCount = row.FundingSettlementCount,
                TradingExitArmed = row.TradingExitArmed,
                ExitKind = row.ExitKind,
                ExitReasonDetail = row.ExitReasonDetail,
                IsPaper = row.IsPaper
            };

            deal.EntryVsFactPnlDeltaPct = deal.EntryPnlPct - deal.RoiPercent;
            deal.Justification = CarryTradePnlReportInsights.EvaluateJustification(deal, filtersPassed: true);
            return deal;
        }

        private static CarryTradePnlReportDeal BuildOpenDeal(
            FundingSignalCarryTradePNLBot bot,
            CarryTradePair pair,
            IReadOnlyList<string> exchangeIds)
        {
            if (!CarryTradePairCoinGuard.TryGetCoin(pair, out string coin))
            {
                coin = pair.SecurityName;
            }

            decimal volume = pair.OpenVolume;
            decimal commissionLong = GetCommissionFraction(bot, pair.LongExIdx);
            decimal commissionShort = GetCommissionFraction(bot, pair.ShortExIdx);

            decimal exitLong = 0m;
            decimal exitShort = 0m;
            TryResolveLiveExitPrices(bot, pair, coin, ref exitLong, ref exitShort);

            decimal pnlTrading = 0m;
            if (volume > 0m && pair.EntryPriceLong > 0m && pair.EntryPriceShort > 0m)
            {
                decimal exitL = exitLong > 0m ? exitLong : pair.EntryPriceLong;
                decimal exitS = exitShort > 0m ? exitShort : pair.EntryPriceShort;
                pnlTrading = CarryTradeClosePnlLogic.CalculateTradePnl(
                    pair.EntryPriceLong,
                    exitL,
                    volume,
                    commissionLong,
                    pair.EntryPriceShort,
                    exitS,
                    volume,
                    commissionShort);
            }

            decimal pnlFunding = pair.AccumulatedFundingNetUsdt;
            decimal pnlTotal = pnlTrading + pnlFunding;
            decimal capital = pair.EntryPriceLong * volume + pair.EntryPriceShort * volume;
            decimal roi = capital > 0m ? pnlTotal / capital * 100m : 0m;

            DateTime openUtc = pair.EntryTime != DateTime.MinValue ? pair.EntryTime.ToUniversalTime() : DateTime.UtcNow;
            double holdMin = Math.Max(0d, (DateTime.UtcNow - openUtc).TotalMinutes);

            bool filtersPassed = CarryTradePnlReportInsights.EntryFiltersPassed(bot, pair);
            var deal = new CarryTradePnlReportDeal
            {
                Status = CarryTradePnlReportDealStatus.Open,
                UniqueComment = pair.UniqueComment,
                Coin = coin,
                LongExchange = CarryTradeSnapshotFormatting.ResolveExchangeName(
                    exchangeIds, pair.LongExIdx, pair.LongExName),
                ShortExchange = CarryTradeSnapshotFormatting.ResolveExchangeName(
                    exchangeIds, pair.ShortExIdx, pair.ShortExName),
                OpenTimeUtc = openUtc,
                CloseTimeUtc = null,
                HoldMinutes = holdMin,
                Volume = volume,
                EntryPnlPct = pair.EstimatedPnl,
                SpreadFund = pair.FundingShort - pair.FundingLong,
                PriceSpreadPct = pair.PriceLegSpreadPct,
                PriorityScore = pair.OpenPriorityScore,
                PriorityTier = pair.OpenPriorityTier ?? string.Empty,
                HasBookLiquidity = pair.HasBookLiquidity,
                PnlTradingUsdt = pnlTrading,
                PnlFundingUsdt = pnlFunding,
                PnlTotalUsdt = pnlTotal,
                RoiPercent = roi,
                FundingSettlementCount = pair.FundingSettlementCount,
                TradingExitArmed = pair.TradingExitArmed,
                ExitKind = pair.TradingExitArmed ? "ArmedOpen" : "HoldOpen",
                ExitReasonDetail = pair.TradingExitArmed ? "позиция в armed-режиме" : "удержание после settlement",
                IsPaper = bot.UsePaperTrading.ValueBool
            };

            deal.EntryVsFactPnlDeltaPct = deal.EntryPnlPct - deal.RoiPercent;
            deal.Justification = CarryTradePnlReportInsights.EvaluateJustification(deal, filtersPassed);
            return deal;
        }

        private static List<CarryTradePnlReportDeal> ApplyFilter(
            IEnumerable<CarryTradePnlReportDeal> deals,
            CarryTradePnlReportFilter filter)
        {
            DateTime from = filter.FromUtc.ToUniversalTime();
            DateTime to = filter.ToUtc.ToUniversalTime();
            if (to.TimeOfDay == TimeSpan.Zero)
            {
                to = to.Date.AddDays(1).AddTicks(-1);
            }

            var result = new List<CarryTradePnlReportDeal>();
            foreach (CarryTradePnlReportDeal deal in deals)
            {
                if (deal.Status == CarryTradePnlReportDealStatus.Open && !filter.IncludeOpen)
                {
                    continue;
                }

                if (deal.Status == CarryTradePnlReportDealStatus.Closed && !filter.IncludeClosed)
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(filter.Coin) &&
                    !string.Equals(deal.Coin, filter.Coin.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                DateTime basis = filter.DateBasis == CarryTradePnlReportDateBasis.CloseTime
                    ? deal.CloseTimeUtc ?? deal.OpenTimeUtc
                    : deal.OpenTimeUtc;
                basis = basis.ToUniversalTime();
                if (basis < from || basis > to)
                {
                    continue;
                }

                switch (filter.PnlFilter)
                {
                    case CarryTradePnlReportPnlFilter.Positive when deal.PnlTotalUsdt <= 0m:
                        continue;
                    case CarryTradePnlReportPnlFilter.Negative when deal.PnlTotalUsdt >= 0m:
                        continue;
                }

                result.Add(deal);
            }

            return result;
        }

        private static CarryTradePnlReportSummary BuildSummary(IReadOnlyList<CarryTradePnlReportDeal> deals)
        {
            var summary = new CarryTradePnlReportSummary
            {
                TotalDeals = deals.Count,
                OpenDeals = deals.Count(d => d.Status == CarryTradePnlReportDealStatus.Open),
                ClosedDeals = deals.Count(d => d.Status == CarryTradePnlReportDealStatus.Closed)
            };

            if (deals.Count == 0)
            {
                return summary;
            }

            summary.WinningDeals = deals.Count(d => d.PnlTotalUsdt > 0m);
            summary.WinRatePercent = (decimal)summary.WinningDeals / deals.Count * 100m;
            summary.TotalPnlUsdt = deals.Sum(d => d.PnlTotalUsdt);
            summary.TotalTradingPnlUsdt = deals.Sum(d => d.PnlTradingUsdt);
            summary.TotalFundingPnlUsdt = deals.Sum(d => d.PnlFundingUsdt);
            summary.AverageRoiPercent = deals.Average(d => d.RoiPercent);
            summary.AverageHoldMinutes = deals.Average(d => d.HoldMinutes);
            summary.AverageSettlements = deals.Average(d => d.FundingSettlementCount);
            summary.ArmedExits = deals.Count(d =>
                d.ExitKind.StartsWith("Armed", StringComparison.OrdinalIgnoreCase));
            summary.ForcedCloses = deals.Count(d =>
                string.Equals(d.ExitKind, "ForcePriceUnknown", StringComparison.OrdinalIgnoreCase));
            return summary;
        }

        private static List<CarryTradePnlReportGroupingRow> GroupBy(
            IEnumerable<CarryTradePnlReportDeal> deals,
            Func<CarryTradePnlReportDeal, string> keySelector)
        {
            return deals
                .GroupBy(keySelector, StringComparer.OrdinalIgnoreCase)
                .Select(g =>
                {
                    var list = g.ToList();
                    int wins = list.Count(d => d.PnlTotalUsdt > 0m);
                    return new CarryTradePnlReportGroupingRow
                    {
                        Key = g.Key,
                        Count = list.Count,
                        Wins = wins,
                        WinRatePercent = list.Count > 0 ? (decimal)wins / list.Count * 100m : 0m,
                        TotalPnlUsdt = list.Sum(d => d.PnlTotalUsdt),
                        AverageRoiPercent = list.Count > 0 ? list.Average(d => d.RoiPercent) : 0m,
                        AverageHoldMinutes = list.Count > 0 ? list.Average(d => d.HoldMinutes) : 0d
                    };
                })
                .OrderByDescending(r => r.TotalPnlUsdt)
                .ToList();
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

        private static void TryResolveLiveExitPrices(
            FundingSignalCarryTradePNLBot bot,
            CarryTradePair pair,
            string coin,
            ref decimal exitLong,
            ref decimal exitShort)
        {
            BotTabSimple tLong = bot.Connections.GetTabOrFind(pair.LongExIdx, coin);
            BotTabSimple tShort = bot.Connections.GetTabOrFind(pair.ShortExIdx, coin);

            if (tLong != null && tLong.PriceBestBid > 0m)
            {
                exitLong = tLong.PriceBestBid;
            }

            if (tShort != null && tShort.PriceBestAsk > 0m)
            {
                exitShort = tShort.PriceBestAsk;
            }
        }
    }

    public static class CarryTradePnlReportInsights
    {
        public static bool EntryFiltersPassed(FundingSignalCarryTradeBot bot, CarryTradePair pair)
        {
            if (bot == null || pair == null)
            {
                return false;
            }

            if (pair.EstimatedPnl < bot.MinPnlPercent.ValueDecimal)
            {
                return false;
            }

            if (bot.EnableMaxEntryPriceSpreadFilter.ValueBool &&
                pair.PriceLegSpreadPct > bot.MaxEntryPriceSpreadPct.ValueDecimal)
            {
                return false;
            }

            int maxScore = ParseMaxPriorityScore(bot.MaxOpenPriorityScore.ValueString);
            if (maxScore >= 0 && pair.OpenPriorityScore >= maxScore)
            {
                return false;
            }

            if (!pair.HasBookLiquidity)
            {
                return false;
            }

            return true;
        }

        public static CarryTradeEntryJustification EvaluateJustification(
            CarryTradePnlReportDeal deal,
            bool filtersPassed)
        {
            if (!filtersPassed)
            {
                return CarryTradeEntryJustification.Doubtful;
            }

            if (deal.PnlTotalUsdt >= 0m)
            {
                return CarryTradeEntryJustification.Ok;
            }

            return CarryTradeEntryJustification.Questionable;
        }

        public static void AppendInsights(CarryTradePnlReportResult result, FundingSignalCarryTradeBot bot)
        {
            result.Conclusions.Clear();
            result.Recommendations.Clear();
            if (result.Deals.Count == 0)
            {
                result.Conclusions.Add("За выбранный период сделок не найдено.");
                return;
            }

            CarryTradePnlReportSummary s = result.Summary;
            result.Conclusions.Add(
                $"Всего {s.TotalDeals} сделок ({s.OpenDeals} открытых, {s.ClosedDeals} закрытых); win rate {s.WinRatePercent:F1}%.");
            result.Conclusions.Add(
                $"Суммарный PNL {s.TotalPnlUsdt:F4} USDT (trading {s.TotalTradingPnlUsdt:F4}, funding {s.TotalFundingPnlUsdt:F4}).");

            if (s.TotalFundingPnlUsdt > 0m && Math.Abs(s.TotalFundingPnlUsdt) > Math.Abs(s.TotalTradingPnlUsdt))
            {
                result.Conclusions.Add("Основной вклад в прибыль даёт модельный funding cash-flow.");
            }

            if (s.WinRatePercent < 50m)
            {
                result.Recommendations.Add(
                    $"Win rate ниже 50% — рассмотрите повышение Min PNL % (сейчас {bot.MinPnlPercent.ValueDecimal:F3}%).");
            }

            int deadlineExits = result.Deals.Count(d =>
                string.Equals(d.ExitKind, "ArmedDeadline", StringComparison.OrdinalIgnoreCase));
            if (s.ClosedDeals > 0 && (decimal)deadlineExits / s.ClosedDeals > 0.3m)
            {
                result.Recommendations.Add(
                    "Более 30% закрытий — по armed-дедлайну (:50 UTC). Проверьте качество входов или параметр PNL Exit Before Minute Of Hour.");
            }

            CarryTradePnlReportGroupingRow worstCoin = result.ByCoin
                .Where(r => r.Count >= 2 && r.TotalPnlUsdt < 0m)
                .OrderBy(r => r.TotalPnlUsdt)
                .FirstOrDefault();
            if (worstCoin != null)
            {
                result.Recommendations.Add(
                    $"Монета {worstCoin.Key}: {worstCoin.Count} сделок, ΣPNL {worstCoin.TotalPnlUsdt:F4} USDT — кандидат на исключение/cooldown.");
            }

            if (s.ForcedCloses > 0)
            {
                result.Recommendations.Add(
                    $"{s.ForcedCloses} принудительных закрытий (price unknown) — проверьте коннекторы и глубину стакана.");
            }

            int doubtful = result.Deals.Count(d => d.Justification == CarryTradeEntryJustification.Doubtful);
            if (doubtful > 0)
            {
                result.Recommendations.Add(
                    $"{doubtful} сделок с нарушением фильтров входа — проверьте логику приоритизации и reentry.");
            }
        }

        private static int ParseMaxPriorityScore(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return -1;
            }

            string digits = new string(value.Where(char.IsDigit).ToArray());
            return int.TryParse(digits, out int score) ? score : -1;
        }
    }

    public static class CarryTradePnlReportCsvExporter
    {
        public static void Export(CarryTradePnlReportResult result, string filePath)
        {
            if (result == null || string.IsNullOrWhiteSpace(filePath))
            {
                return;
            }

            var sb = new StringBuilder();
            sb.AppendLine("section,key,count,wins,win_rate_pct,total_pnl_usdt,avg_roi_pct,avg_hold_min");

            AppendGrouping(sb, "deal", result.Deals);
            AppendGroupingSection(sb, "by_coin", result.ByCoin);
            AppendGroupingSection(sb, "by_long_exchange", result.ByLongExchange);
            AppendGroupingSection(sb, "by_short_exchange", result.ByShortExchange);
            AppendGroupingSection(sb, "by_exchange_pair", result.ByExchangePair);
            AppendGroupingSection(sb, "by_exit_kind", result.ByExitKind);

            string dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(filePath, sb.ToString(), Encoding.UTF8);
        }

        private static void AppendGroupingSection(StringBuilder sb, string section, IEnumerable<CarryTradePnlReportGroupingRow> rows)
        {
            foreach (CarryTradePnlReportGroupingRow row in rows)
            {
                sb.Append(section).Append(',')
                    .Append(Escape(row.Key)).Append(',')
                    .Append(row.Count).Append(',')
                    .Append(row.Wins).Append(',')
                    .Append(row.WinRatePercent.ToString(CultureInfo.InvariantCulture)).Append(',')
                    .Append(row.TotalPnlUsdt.ToString(CultureInfo.InvariantCulture)).Append(',')
                    .Append(row.AverageRoiPercent.ToString(CultureInfo.InvariantCulture)).Append(',')
                    .Append(row.AverageHoldMinutes.ToString(CultureInfo.InvariantCulture))
                    .AppendLine();
            }
        }

        private static void AppendGrouping(StringBuilder sb, string section, IEnumerable<CarryTradePnlReportDeal> deals)
        {
            sb.AppendLine(
                "status,coin,unique_comment,long_exchange,short_exchange,open_utc,close_utc,hold_min,volume," +
                "entry_pnl_pct,pnl_trading,pnl_funding,pnl_total,roi_pct,settlements,exit_kind,justification,is_paper");
            foreach (CarryTradePnlReportDeal d in deals)
            {
                sb.Append(section).Append(',')
                    .Append(d.Status).Append(',')
                    .Append(Escape(d.Coin)).Append(',')
                    .Append(Escape(d.UniqueComment)).Append(',')
                    .Append(Escape(d.LongExchange)).Append(',')
                    .Append(Escape(d.ShortExchange)).Append(',')
                    .Append(d.OpenTimeUtc.ToString("o", CultureInfo.InvariantCulture)).Append(',')
                    .Append(d.CloseTimeUtc?.ToString("o", CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
                    .Append(d.HoldMinutes.ToString(CultureInfo.InvariantCulture)).Append(',')
                    .Append(d.Volume.ToString(CultureInfo.InvariantCulture)).Append(',')
                    .Append(d.EntryPnlPct.ToString(CultureInfo.InvariantCulture)).Append(',')
                    .Append(d.PnlTradingUsdt.ToString(CultureInfo.InvariantCulture)).Append(',')
                    .Append(d.PnlFundingUsdt.ToString(CultureInfo.InvariantCulture)).Append(',')
                    .Append(d.PnlTotalUsdt.ToString(CultureInfo.InvariantCulture)).Append(',')
                    .Append(d.RoiPercent.ToString(CultureInfo.InvariantCulture)).Append(',')
                    .Append(d.FundingSettlementCount).Append(',')
                    .Append(Escape(d.ExitKind)).Append(',')
                    .Append(d.Justification).Append(',')
                    .Append(d.IsPaper ? "1" : "0")
                    .AppendLine();
            }
        }

        private static string Escape(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            return value.Contains(',') ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
        }
    }

    public static class CarryTradePnlReportChartBuilder
    {
        public static void ApplyDarkTheme(System.Windows.Forms.DataVisualization.Charting.Chart chart)
        {
            if (chart == null)
            {
                return;
            }

            chart.BackColor = System.Drawing.Color.FromArgb(17, 18, 23);
            foreach (var area in chart.ChartAreas)
            {
                area.BackColor = System.Drawing.Color.FromArgb(17, 18, 23);
                area.AxisX.LineColor = System.Drawing.Color.FromArgb(154, 156, 158);
                area.AxisY.LineColor = System.Drawing.Color.FromArgb(154, 156, 158);
                area.AxisX.LabelStyle.ForeColor = System.Drawing.Color.FromArgb(238, 239, 255);
                area.AxisY.LabelStyle.ForeColor = System.Drawing.Color.FromArgb(238, 239, 255);
                area.AxisX.MajorGrid.LineColor = System.Drawing.Color.FromArgb(40, 42, 48);
                area.AxisY.MajorGrid.LineColor = System.Drawing.Color.FromArgb(40, 42, 48);
            }

            foreach (var legend in chart.Legends)
            {
                legend.BackColor = System.Drawing.Color.Transparent;
                legend.ForeColor = System.Drawing.Color.FromArgb(238, 239, 255);
            }
        }
    }
}
