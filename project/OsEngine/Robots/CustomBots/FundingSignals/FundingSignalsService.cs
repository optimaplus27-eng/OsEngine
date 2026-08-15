/**
 * Funding Signals Service — общая логика генерации CSV-сигналов.
 * Порт Python: signal_engine, pnl_calculator, signal_filters, csv_exporter, funding_time, pipeline.
 * Используется FundingShortListSignalCarryTradeBot (scanner) и unit-тестами.
 * FundingSignalCarryTradeBot (executor) читает CSV через SignalCsvParser.
 */
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace OsEngine.Robots.Arbitrage.FundingSignals
{
    public static class FundingSignalsVersion
    {
        public const string Version = "1.3.3";
        public const string ServiceName = "FundingSignalsService";
    }

    public sealed class ArbitrageSignalRecord
    {
        public string Symbol { get; set; } = string.Empty;
        public string LegLongExchange { get; set; } = string.Empty;
        public string LegShortExchange { get; set; } = string.Empty;
        public decimal FundingRateLong { get; set; }
        public decimal FundingRateShort { get; set; }
        public decimal SpreadFund { get; set; }
        public decimal NetProfit { get; set; }
        public decimal PnlPct { get; set; }
        public decimal Capital { get; set; }
        public decimal TotalCommissions { get; set; }
        public decimal LiquidityScore { get; set; }
        public int FundingIntervalMinutes { get; set; } = 480;
        public DateTime? NextFundingLongTime { get; set; }
        public DateTime? NextFundingShortTime { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        // Метрики short-ноги (leg_short_exchange в CSV).
        public decimal OiChange24hPct { get; set; }
        public decimal LsRatioAccounts { get; set; }
        public decimal LsRatioTop { get; set; }

        // Метрики long-ноги (leg_long_exchange) — для gate после live swap ориентации.
        public decimal OiChange24hPctLong { get; set; }
        public decimal LsRatioAccountsLong { get; set; }
        public decimal LsRatioTopLong { get; set; }

        public SignalCsvRecord ToCsvRecord()
        {
            return new SignalCsvRecord
            {
                Symbol = Symbol,
                LegLongExchange = LegLongExchange,
                LegShortExchange = LegShortExchange,
                FundingRateLong = FundingRateLong,
                FundingRateShort = FundingRateShort,
                SpreadFund = SpreadFund,
                NetProfit = NetProfit,
                PnlPct = PnlPct,
                Capital = Capital,
                TotalCommissions = TotalCommissions,
                LiquidityScore = LiquidityScore,
                FundingIntervalMinutes = FundingIntervalMinutes,
                NextFundingLongTime = NextFundingLongTime,
                NextFundingShortTime = NextFundingShortTime,
                CreatedAt = CreatedAt,
                OiChange24hPct = OiChange24hPct,
                LsRatioAccounts = LsRatioAccounts,
                LsRatioTop = LsRatioTop,
                OiChange24hPctLong = OiChange24hPctLong,
                LsRatioAccountsLong = LsRatioAccountsLong,
                LsRatioTopLong = LsRatioTopLong
            };
        }
    }

    public sealed class FundingMetricsRow
    {
        public string ExchangeId { get; set; } = string.Empty;
        public string Symbol { get; set; } = string.Empty;
        public string BaseCoin { get; set; } = string.Empty;
        public decimal FundingRate { get; set; }
        public decimal MarkPrice { get; set; }
        public decimal OpenInterest { get; set; }
        public decimal Volume24h { get; set; }
        public decimal Commission { get; set; }
        public decimal LiquidityScore { get; set; }
        public int FundingIntervalMinutes { get; set; } = 480;
        public DateTime? NextFundingTime { get; set; }
        public decimal LsRatioAccounts { get; set; }
        public decimal LsRatioTop { get; set; }
        public decimal? OiChange24hPct { get; set; }
    }

    public sealed class SignalEngineConfig
    {
        public decimal TradeAmountPerLeg { get; set; } = 10000m;
        public decimal LiquidityThreshold { get; set; } = 0.01m;
        public int TopN { get; set; } = 10;
    }

    public sealed class SignalFilterOptions
    {
        public decimal MinNetProfit { get; set; }
        public bool RequirePositivePnl { get; set; } = true;
        public string FundingTimeFilter { get; set; } = "All signals";
        public bool SortByFundingFirst { get; set; } = true;
    }

    public sealed class ShortlistOptions
    {
        public int ShortlistSize { get; set; } = 15;
        public double ScanFundingWindowHours { get; set; } = 8;
        public IReadOnlyList<string> ManualCoins { get; set; } = Array.Empty<string>();
        public bool UseManualCoinsOnly { get; set; }
    }

    public sealed class ShortlistEntry
    {
        public string BaseCoin { get; set; } = string.Empty;
        public decimal SpreadFund { get; set; }
        public DateTime NearestFundingUtc { get; set; }
        public int ExchangeCount { get; set; }
    }

    public static class FundingSymbolNormalizer
    {
        public static string ToStandardSymbol(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return raw;
            }

            string s = raw.Trim().ToUpperInvariant();
            if (s.Contains('/'))
            {
                return s;
            }

            string[] quotes = { "USDT", "USDC", "USD", "BUSD" };
            foreach (string quote in quotes)
            {
                if (s.EndsWith(quote, StringComparison.Ordinal) && s.Length > quote.Length)
                {
                    string basePart = s.Substring(0, s.Length - quote.Length).TrimEnd('-', '.', '_');
                    return $"{basePart}/{quote}";
                }
            }

            return s.Contains("USDT", StringComparison.Ordinal) ? s : $"{s}/USDT";
        }

        public static string BaseCoinFromSymbol(string symbol)
        {
            string normalized = ToStandardSymbol(symbol);
            int slash = normalized.IndexOf('/');
            return slash > 0 ? normalized.Substring(0, slash) : normalized;
        }
    }

    public static class FundingTimeHelper
    {
        public static DateTime EstimateNextFundingTime(int intervalMinutes = 480, DateTime? now = null)
        {
            DateTime reference = now ?? DateTime.UtcNow;
            int interval = Math.Max(intervalMinutes, 1);
            double intervalHours = interval / 60.0;

            if (intervalHours >= 1)
            {
                int hours = (int)intervalHours;
                if (24 % hours == 0)
                {
                    DateTime slotStart = reference.Date.AddHours(reference.Hour);
                    while (true)
                    {
                        if (slotStart > reference && slotStart.Hour % hours == 0)
                        {
                            return DateTime.SpecifyKind(slotStart, DateTimeKind.Utc);
                        }

                        slotStart = slotStart.AddHours(1);
                        if (slotStart.Date != reference.Date && slotStart.Hour == 0)
                        {
                            break;
                        }
                    }
                }
            }

            long intervalSeconds = interval * 60L;
            long ts = new DateTimeOffset(reference).ToUnixTimeSeconds();
            long nextTs = ((ts / intervalSeconds) + 1) * intervalSeconds;
            return DateTimeOffset.FromUnixTimeSeconds(nextTs).UtcDateTime;
        }

        public static DateTime ResolveNextFundingTime(DateTime? explicitTime, int intervalMinutes = 480, DateTime? now = null)
        {
            return explicitTime ?? EstimateNextFundingTime(intervalMinutes, now);
        }

        public static string FormatTimeToFunding(DateTime? dt, DateTime? now = null)
        {
            if (!dt.HasValue)
            {
                return "—";
            }

            DateTime reference = now ?? DateTime.UtcNow;
            DateTime target = dt.Value.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(dt.Value, DateTimeKind.Utc)
                : dt.Value.ToUniversalTime();

            double diff = (target - reference).TotalSeconds;
            if (diff < 0)
            {
                return "now";
            }

            int hours = (int)(diff / 3600);
            int minutes = (int)((diff % 3600) / 60);
            if (hours > 0)
            {
                return $"{hours}h {minutes}m";
            }

            if (minutes > 0)
            {
                return $"{minutes}m";
            }

            return "now";
        }
    }

    public static class FundingMetricsCalculator
    {
        /// <summary>OI (USDT) / volume24h (USDT): openInterest × markPrice / volume24h.</summary>
        public static decimal CalculateLiquidityScore(decimal openInterest, decimal markPrice, decimal volume24h)
        {
            if (volume24h <= 0m || openInterest <= 0m || markPrice <= 0m)
            {
                return 0m;
            }

            return (openInterest * markPrice) / volume24h;
        }

        public static List<FundingMetricsRow> EnrichLiquidity(IReadOnlyList<FundingMetricsRow> rows)
        {
            return rows
                .Select(r =>
                {
                    var copy = CloneRow(r);
                    copy.LiquidityScore = CalculateLiquidityScore(copy.OpenInterest, copy.MarkPrice, copy.Volume24h);
                    copy.Symbol = FundingSymbolNormalizer.ToStandardSymbol(copy.Symbol);
                    return copy;
                })
                .ToList();
        }

        private static FundingMetricsRow CloneRow(FundingMetricsRow r)
        {
            return new FundingMetricsRow
            {
                ExchangeId = r.ExchangeId,
                Symbol = r.Symbol,
                BaseCoin = r.BaseCoin,
                FundingRate = r.FundingRate,
                MarkPrice = r.MarkPrice,
                OpenInterest = r.OpenInterest,
                Volume24h = r.Volume24h,
                Commission = r.Commission,
                LiquidityScore = r.LiquidityScore,
                FundingIntervalMinutes = r.FundingIntervalMinutes,
                NextFundingTime = r.NextFundingTime,
                LsRatioAccounts = r.LsRatioAccounts,
                LsRatioTop = r.LsRatioTop,
                OiChange24hPct = r.OiChange24hPct
            };
        }
    }

    public sealed class PnlLegInput
    {
        public string ExchangeId { get; set; } = string.Empty;
        public decimal FundingRate { get; set; }
        public decimal MarkPrice { get; set; }
        public decimal Commission { get; set; }
    }

    public static class FundingPnlCalculator
    {
        public static bool TryCalculatePnl(
            decimal amountPerLeg,
            PnlLegInput legA,
            PnlLegInput legB,
            out ArbitrageSignalRecord signal,
            string symbol = "")
        {
            signal = null;

            PnlLegInput longLeg;
            PnlLegInput shortLeg;
            if (legA.FundingRate <= legB.FundingRate)
            {
                longLeg = legA;
                shortLeg = legB;
            }
            else
            {
                longLeg = legB;
                shortLeg = legA;
            }

            decimal spread = shortLeg.FundingRate - longLeg.FundingRate;
            if (spread == 0m)
            {
                return false;
            }

            if (longLeg.MarkPrice <= 0 || shortLeg.MarkPrice <= 0)
            {
                return false;
            }

            decimal volLong = amountPerLeg / longLeg.MarkPrice;
            decimal volShort = amountPerLeg / shortLeg.MarkPrice;
            decimal fundingLongPnl = -(volLong * longLeg.MarkPrice * longLeg.FundingRate);
            decimal fundingShortPnl = volShort * shortLeg.MarkPrice * shortLeg.FundingRate;
            decimal totalCommissions =
                (longLeg.MarkPrice * volLong * longLeg.Commission +
                 shortLeg.MarkPrice * volShort * shortLeg.Commission) * 2m;
            decimal netProfit = Math.Round(fundingLongPnl + fundingShortPnl - totalCommissions, 0, MidpointRounding.AwayFromZero);
            decimal capital = amountPerLeg * 2m;
            decimal pnlPct = capital > 0 ? netProfit / capital * 100m : 0m;

            signal = new ArbitrageSignalRecord
            {
                Symbol = string.IsNullOrEmpty(symbol)
                    ? FundingSymbolNormalizer.ToStandardSymbol(longLeg.ExchangeId)
                    : FundingSymbolNormalizer.ToStandardSymbol(symbol),
                LegLongExchange = longLeg.ExchangeId.Trim().ToLowerInvariant(),
                LegShortExchange = shortLeg.ExchangeId.Trim().ToLowerInvariant(),
                FundingRateLong = longLeg.FundingRate,
                FundingRateShort = shortLeg.FundingRate,
                SpreadFund = spread,
                NetProfit = netProfit,
                PnlPct = pnlPct,
                Capital = capital,
                TotalCommissions = totalCommissions
            };

            return true;
        }
    }

    public static class FundingSignalEngine
    {
        public static List<ArbitrageSignalRecord> GenerateAllSymbolSignals(
            IReadOnlyList<FundingMetricsRow> metrics,
            SignalEngineConfig config,
            IReadOnlyList<string> activeExchangeIds = null)
        {
            if (metrics == null || metrics.Count == 0)
            {
                return new List<ArbitrageSignalRecord>();
            }

            var enriched = FundingMetricsCalculator.EnrichLiquidity(metrics);
            if (activeExchangeIds != null && activeExchangeIds.Count > 0)
            {
                var allowed = new HashSet<string>(
                    activeExchangeIds.Select(x => x.Trim().ToLowerInvariant()),
                    StringComparer.OrdinalIgnoreCase);
                enriched = enriched.Where(r => allowed.Contains(r.ExchangeId)).ToList();
            }

            var candidates = new List<ArbitrageSignalRecord>();
            var bySymbol = enriched.GroupBy(r => r.Symbol, StringComparer.OrdinalIgnoreCase);

            foreach (var group in bySymbol)
            {
                var rows = group.ToList();
                if (rows.Count < 2)
                {
                    continue;
                }

                for (int i = 0; i < rows.Count; i++)
                {
                    for (int j = i + 1; j < rows.Count; j++)
                    {
                        var signal = ComparePair(rows[i], rows[j], config.TradeAmountPerLeg);
                        if (signal == null)
                        {
                            continue;
                        }

                        if (signal.LiquidityScore >= config.LiquidityThreshold || signal.LiquidityScore == 0m)
                        {
                            candidates.Add(signal);
                        }
                    }
                }
            }

            return BestSignalPerSymbol(candidates);
        }

        /// <summary>
        /// Экспорт всех кросс-биржевых пар без PnL/liquidity/spread-фильтров и без BestSignalPerSymbol.
        /// Ноги в CSV — по алфавиту бирж (не по funding); ориентация long/short — в executor.
        /// </summary>
        public static List<ArbitrageSignalRecord> GenerateExportSignals(
            IReadOnlyList<FundingMetricsRow> metrics,
            IReadOnlyList<string> activeExchangeIds = null)
        {
            if (metrics == null || metrics.Count == 0)
            {
                return new List<ArbitrageSignalRecord>();
            }

            var enriched = FundingMetricsCalculator.EnrichLiquidity(metrics);
            if (activeExchangeIds != null && activeExchangeIds.Count > 0)
            {
                var allowed = new HashSet<string>(
                    activeExchangeIds.Select(x => x.Trim().ToLowerInvariant()),
                    StringComparer.OrdinalIgnoreCase);
                enriched = enriched.Where(r => allowed.Contains(r.ExchangeId)).ToList();
            }

            var candidates = new List<ArbitrageSignalRecord>();
            var bySymbol = enriched.GroupBy(r => r.Symbol, StringComparer.OrdinalIgnoreCase);

            foreach (var group in bySymbol)
            {
                var rows = group.ToList();
                if (rows.Count < 2)
                {
                    continue;
                }

                for (int i = 0; i < rows.Count; i++)
                {
                    for (int j = i + 1; j < rows.Count; j++)
                    {
                        var signal = BuildExportPair(rows[i], rows[j]);
                        if (signal != null)
                        {
                            candidates.Add(signal);
                        }
                    }
                }
            }

            return candidates
                .OrderByDescending(s => Math.Abs(s.SpreadFund))
                .ThenBy(s => s.Symbol, StringComparer.OrdinalIgnoreCase)
                .ThenBy(s => s.LegLongExchange, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public static List<ArbitrageSignalRecord> GenerateSignals(
            IReadOnlyList<FundingMetricsRow> metrics,
            SignalEngineConfig config,
            IReadOnlyList<string> activeExchangeIds = null)
        {
            var all = GenerateAllSymbolSignals(metrics, config, activeExchangeIds);
            return all.Take(Math.Max(config.TopN, 1)).ToList();
        }

        private static ArbitrageSignalRecord ComparePair(FundingMetricsRow rowA, FundingMetricsRow rowB, decimal tradeAmount)
        {
            var legA = new PnlLegInput
            {
                ExchangeId = rowA.ExchangeId,
                FundingRate = rowA.FundingRate,
                MarkPrice = rowA.MarkPrice,
                Commission = rowA.Commission
            };
            var legB = new PnlLegInput
            {
                ExchangeId = rowB.ExchangeId,
                FundingRate = rowB.FundingRate,
                MarkPrice = rowB.MarkPrice,
                Commission = rowB.Commission
            };

            if (!FundingPnlCalculator.TryCalculatePnl(tradeAmount, legA, legB, out var signal, rowA.Symbol))
            {
                return null;
            }

            signal.LiquidityScore = Math.Min(rowA.LiquidityScore, rowB.LiquidityScore);
            var longRow = string.Equals(signal.LegLongExchange, rowA.ExchangeId, StringComparison.OrdinalIgnoreCase)
                ? rowA
                : rowB;
            var shortRow = string.Equals(signal.LegShortExchange, rowA.ExchangeId, StringComparison.OrdinalIgnoreCase)
                ? rowA
                : rowB;
            signal.FundingIntervalMinutes = longRow.FundingIntervalMinutes;
            signal.NextFundingLongTime = FundingTimeHelper.ResolveNextFundingTime(
                longRow.NextFundingTime,
                longRow.FundingIntervalMinutes);
            signal.NextFundingShortTime = FundingTimeHelper.ResolveNextFundingTime(
                shortRow.NextFundingTime,
                shortRow.FundingIntervalMinutes);
            signal.CreatedAt = DateTime.UtcNow;
            return signal;
        }

        private static ArbitrageSignalRecord BuildExportPair(FundingMetricsRow rowA, FundingMetricsRow rowB)
        {
            if (rowA.MarkPrice <= 0 || rowB.MarkPrice <= 0)
            {
                return null;
            }

            FundingMetricsRow first;
            FundingMetricsRow second;
            if (string.Compare(rowA.ExchangeId, rowB.ExchangeId, StringComparison.OrdinalIgnoreCase) <= 0)
            {
                first = rowA;
                second = rowB;
            }
            else
            {
                first = rowB;
                second = rowA;
            }

            return new ArbitrageSignalRecord
            {
                Symbol = FundingSymbolNormalizer.ToStandardSymbol(rowA.Symbol),
                LegLongExchange = first.ExchangeId.Trim().ToLowerInvariant(),
                LegShortExchange = second.ExchangeId.Trim().ToLowerInvariant(),
                FundingRateLong = first.FundingRate,
                FundingRateShort = second.FundingRate,
                SpreadFund = second.FundingRate - first.FundingRate,
                NetProfit = 0m,
                PnlPct = 0m,
                Capital = 0m,
                TotalCommissions = 0m,
                LiquidityScore = Math.Min(rowA.LiquidityScore, rowB.LiquidityScore),
                FundingIntervalMinutes = first.FundingIntervalMinutes,
                NextFundingLongTime = FundingTimeHelper.ResolveNextFundingTime(
                    first.NextFundingTime,
                    first.FundingIntervalMinutes),
                NextFundingShortTime = FundingTimeHelper.ResolveNextFundingTime(
                    second.NextFundingTime,
                    second.FundingIntervalMinutes),
                CreatedAt = DateTime.UtcNow,
                OiChange24hPct = second.OiChange24hPct ?? 0m,
                LsRatioAccounts = second.LsRatioAccounts,
                LsRatioTop = second.LsRatioTop,
                OiChange24hPctLong = first.OiChange24hPct ?? 0m,
                LsRatioAccountsLong = first.LsRatioAccounts,
                LsRatioTopLong = first.LsRatioTop
            };
        }

        private static List<ArbitrageSignalRecord> BestSignalPerSymbol(IReadOnlyList<ArbitrageSignalRecord> candidates)
        {
            return candidates
                .GroupBy(s => s.Symbol, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderByDescending(s => s.NetProfit).First())
                .OrderByDescending(s => s.NetProfit)
                .ToList();
        }
    }

    public static class FundingSignalFilters
    {
        private static readonly Dictionary<string, int?> FundingTimeHours = new(StringComparer.OrdinalIgnoreCase)
        {
            ["All signals"] = null,
            ["1h"] = 1,
            ["4h"] = 4,
            ["8h"] = 8
        };

        public static List<ArbitrageSignalRecord> FilterPositivePnl(IReadOnlyList<ArbitrageSignalRecord> signals, bool enabled)
        {
            if (!enabled)
            {
                return signals.ToList();
            }

            return signals.Where(s => s.PnlPct > 0).ToList();
        }

        public static List<ArbitrageSignalRecord> FilterByMinNetProfit(IReadOnlyList<ArbitrageSignalRecord> signals, decimal minNetProfit)
        {
            if (minNetProfit <= 0)
            {
                return signals.ToList();
            }

            return signals.Where(s => s.NetProfit > minNetProfit).ToList();
        }

        public static List<ArbitrageSignalRecord> FilterByFundingTime(
            IReadOnlyList<ArbitrageSignalRecord> signals,
            int? maxHours,
            DateTime? now = null)
        {
            if (!maxHours.HasValue)
            {
                return signals.ToList();
            }

            DateTime reference = now ?? DateTime.UtcNow;
            var result = new List<ArbitrageSignalRecord>();
            foreach (var sig in signals)
            {
                DateTime? nearest = EarliestFundingTime(sig);
                if (!nearest.HasValue)
                {
                    continue;
                }

                double hours = (nearest.Value.ToUniversalTime() - reference).TotalHours;
                if (hours <= maxHours.Value)
                {
                    result.Add(sig);
                }
            }

            return result;
        }

        public static List<ArbitrageSignalRecord> SortSignalsByFundingAndPnl(
            IReadOnlyList<ArbitrageSignalRecord> signals,
            DateTime? now = null)
        {
            DateTime reference = now ?? DateTime.UtcNow;
            return signals
                .OrderBy(s => SortKey(s, reference).within1h)
                .ThenBy(s => SortKey(s, reference).hoursToFunding)
                .ThenByDescending(s => s.PnlPct)
                .ToList();
        }

        public static List<ArbitrageSignalRecord> SortSignalsByPnl(IReadOnlyList<ArbitrageSignalRecord> signals)
        {
            return signals.OrderByDescending(s => s.PnlPct).ToList();
        }

        public static List<ArbitrageSignalRecord> PrepareFilteredSignals(
            IReadOnlyList<ArbitrageSignalRecord> signals,
            SignalFilterOptions options,
            DateTime? now = null)
        {
            var filtered = FilterPositivePnl(signals, options.RequirePositivePnl);
            filtered = FilterByMinNetProfit(filtered, options.MinNetProfit);
            int? maxHours = FundingTimeHours.TryGetValue(options.FundingTimeFilter ?? "All signals", out int? h)
                ? h
                : null;
            filtered = FilterByFundingTime(filtered, maxHours, now);
            return options.SortByFundingFirst
                ? SortSignalsByFundingAndPnl(filtered, now)
                : SortSignalsByPnl(filtered);
        }

        public static List<ArbitrageSignalRecord> BuildFilteredSignals(
            IReadOnlyList<FundingMetricsRow> metrics,
            SignalEngineConfig engineConfig,
            SignalFilterOptions filterOptions,
            IReadOnlyList<string> activeExchangeIds = null,
            DateTime? now = null)
        {
            var generated = FundingSignalEngine.GenerateAllSymbolSignals(metrics, engineConfig, activeExchangeIds);
            return PrepareFilteredSignals(generated, filterOptions, now);
        }

        private static (int within1h, double hoursToFunding) SortKey(ArbitrageSignalRecord sig, DateTime reference)
        {
            DateTime? fundingTime = EarliestFundingTime(sig);
            if (!fundingTime.HasValue)
            {
                return (1, double.PositiveInfinity);
            }

            double hours = Math.Max((fundingTime.Value.ToUniversalTime() - reference).TotalHours, 0);
            int within1h = hours <= 1 ? 0 : 1;
            return (within1h, hours);
        }

        private static DateTime? EarliestFundingTime(ArbitrageSignalRecord sig)
        {
            var times = new List<DateTime>();
            if (sig.NextFundingLongTime.HasValue)
            {
                times.Add(sig.NextFundingLongTime.Value);
            }

            if (sig.NextFundingShortTime.HasValue)
            {
                times.Add(sig.NextFundingShortTime.Value);
            }

            return times.Count == 0 ? null : times.Min();
        }
    }

    public static class FundingShortlistBuilder
    {
        public static List<ShortlistEntry> BuildShortlist(
            IReadOnlyList<FundingMetricsRow> metrics,
            ShortlistOptions options,
            DateTime? now = null)
        {
            if (metrics == null || metrics.Count == 0)
            {
                return new List<ShortlistEntry>();
            }

            DateTime reference = now ?? DateTime.UtcNow;
            DateTime windowEnd = reference.AddHours(options.ScanFundingWindowHours);
            var enriched = FundingMetricsCalculator.EnrichLiquidity(metrics);

            if (options.UseManualCoinsOnly && options.ManualCoins.Count > 0)
            {
                var manual = new HashSet<string>(
                    options.ManualCoins.Select(c => c.Trim().ToUpperInvariant()),
                    StringComparer.OrdinalIgnoreCase);
                enriched = enriched.Where(r => manual.Contains(r.BaseCoin)).ToList();
            }

            var ranked = BuildRanked(enriched, reference, windowEnd);

            if (!options.UseManualCoinsOnly && options.ManualCoins.Count > 0)
            {
                var manualSet = new HashSet<string>(
                    options.ManualCoins.Select(c => c.Trim().ToUpperInvariant()).Where(c => !string.IsNullOrEmpty(c)),
                    StringComparer.OrdinalIgnoreCase);
                var manualEntries = ranked.Where(e => manualSet.Contains(e.BaseCoin)).ToList();
                var autoEntries = ranked.Where(e => !manualSet.Contains(e.BaseCoin)).ToList();
                ranked = manualEntries.Concat(autoEntries).ToList();
            }

            // ShortlistSize <= 0 → без ограничения: возвращаем весь сформированный список.
            if (options.ShortlistSize <= 0)
            {
                return ranked.ToList();
            }

            int take = options.ShortlistSize;
            return ranked.Take(take).ToList();
        }

        private static List<ShortlistEntry> BuildRanked(
            IReadOnlyList<FundingMetricsRow> rows,
            DateTime reference,
            DateTime windowEnd)
        {
            return rows
                .GroupBy(r => r.BaseCoin, StringComparer.OrdinalIgnoreCase)
                .Select(g =>
                {
                    var list = g.ToList();
                    if (list.Count < 2)
                    {
                        return (ShortlistEntry)null;
                    }

                    decimal minRate = list.Min(x => x.FundingRate);
                    decimal maxRate = list.Max(x => x.FundingRate);
                    var fundingTimes = list
                        .Where(x => x.NextFundingTime.HasValue && x.NextFundingTime.Value > reference && x.NextFundingTime.Value <= windowEnd)
                        .Select(x => x.NextFundingTime!.Value)
                        .ToList();

                    if (fundingTimes.Count == 0)
                    {
                        return null;
                    }

                    return new ShortlistEntry
                    {
                        BaseCoin = g.Key,
                        SpreadFund = maxRate - minRate,
                        NearestFundingUtc = fundingTimes.Min(),
                        ExchangeCount = list.Select(x => x.ExchangeId).Distinct(StringComparer.OrdinalIgnoreCase).Count()
                    };
                })
                .Where(x => x != null)
                .Select(x => x!)
                .OrderByDescending(x => x.SpreadFund)
                .ThenBy(x => x.NearestFundingUtc)
                .ToList();
        }

        public static List<FundingMetricsRow> FilterMetricsToShortlist(
            IReadOnlyList<FundingMetricsRow> metrics,
            IReadOnlyList<ShortlistEntry> shortlist)
        {
            var coins = new HashSet<string>(shortlist.Select(s => s.BaseCoin), StringComparer.OrdinalIgnoreCase);
            return metrics.Where(m => coins.Contains(m.BaseCoin)).ToList();
        }
    }

    public static class SignalCsvWriter
    {
        public static readonly string[] CsvColumns =
        {
            "symbol", "leg_long_exchange", "leg_short_exchange",
            "funding_rate_long", "funding_rate_short", "spread_fund",
            "net_profit", "pnl_pct", "capital", "total_commissions",
            "liquidity_score", "funding_interval_minutes",
            "long_funding_in", "short_funding_in",
            "next_funding_long_time", "next_funding_short_time", "created_at",
            "oi_24h_change", "ls_ratio_accounts", "ls_ratio_top",
            "oi_24h_change_long", "ls_ratio_accounts_long", "ls_ratio_top_long"
        };

        public static string WriteFile(string path, IReadOnlyList<ArbitrageSignalRecord> signals, DateTime? now = null)
        {
            string directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string tempPath = path + ".tmp";
            File.WriteAllLines(tempPath, BuildLines(signals, now), Encoding.UTF8);
            if (File.Exists(path))
            {
                // Атомарная замена на NTFS: читатель всегда видит старый или новый файл целиком,
                // без окна «файла нет» между Delete и Move.
                File.Replace(tempPath, path, null);
            }
            else
            {
                File.Move(tempPath, path);
            }

            return path;
        }

        public static IReadOnlyList<string> BuildLines(IReadOnlyList<ArbitrageSignalRecord> signals, DateTime? now = null)
        {
            var lines = new List<string> { string.Join(",", CsvColumns) };
            foreach (var signal in signals)
            {
                lines.Add(BuildRow(signal, now));
            }

            return lines;
        }

        private static string BuildRow(ArbitrageSignalRecord signal, DateTime? now)
        {
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["symbol"] = signal.Symbol,
                ["leg_long_exchange"] = signal.LegLongExchange,
                ["leg_short_exchange"] = signal.LegShortExchange,
                ["funding_rate_long"] = FormatDecimal(signal.FundingRateLong),
                ["funding_rate_short"] = FormatDecimal(signal.FundingRateShort),
                ["spread_fund"] = FormatDecimal(signal.SpreadFund),
                ["net_profit"] = FormatDecimal(signal.NetProfit),
                ["pnl_pct"] = FormatDecimal(signal.PnlPct),
                ["capital"] = FormatDecimal(signal.Capital),
                ["total_commissions"] = FormatDecimal(signal.TotalCommissions),
                ["liquidity_score"] = FormatDecimal(signal.LiquidityScore),
                ["funding_interval_minutes"] = signal.FundingIntervalMinutes.ToString(CultureInfo.InvariantCulture),
                ["long_funding_in"] = FundingTimeHelper.FormatTimeToFunding(signal.NextFundingLongTime, now),
                ["short_funding_in"] = FundingTimeHelper.FormatTimeToFunding(signal.NextFundingShortTime, now),
                ["next_funding_long_time"] = FormatIso(signal.NextFundingLongTime),
                ["next_funding_short_time"] = FormatIso(signal.NextFundingShortTime),
                ["created_at"] = FormatIso(signal.CreatedAt),
                ["oi_24h_change"] = FormatDecimal(signal.OiChange24hPct),
                ["ls_ratio_accounts"] = FormatDecimal(signal.LsRatioAccounts),
                ["ls_ratio_top"] = FormatDecimal(signal.LsRatioTop),
                ["oi_24h_change_long"] = FormatDecimal(signal.OiChange24hPctLong),
                ["ls_ratio_accounts_long"] = FormatDecimal(signal.LsRatioAccountsLong),
                ["ls_ratio_top_long"] = FormatDecimal(signal.LsRatioTopLong)
            };

            return string.Join(",", CsvColumns.Select(col => values.TryGetValue(col, out string v) ? v : string.Empty));
        }

        private static string FormatDecimal(decimal value)
        {
            return value.ToString(CultureInfo.InvariantCulture);
        }

        private static string FormatIso(DateTime? dt)
        {
            if (!dt.HasValue)
            {
                return string.Empty;
            }

            return dt.Value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ssK", CultureInfo.InvariantCulture)
                .Replace("+00:00", "+00:00");
        }
    }
}
