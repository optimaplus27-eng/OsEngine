/*
 * Compile-time stubs so PumpDumpLeadingSignalSupport.cs links without REST/Playwright.
 * Calibration CLI never calls ScanPipeline / REST.
 */
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace OsEngine.Robots.Arbitrage.FundingSignals
{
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
    }

    public sealed class FundingRestFetchOptions
    {
        public int RequestDelayMs { get; set; }
        public bool FetchMarketMetrics { get; set; }
        public bool ValidateTradableInstruments { get; set; }
        public string OiSnapshotStorePath { get; set; } = string.Empty;
        public int TimeoutSeconds { get; set; } = 15;
    }

    public sealed class FundingRestFetchResult
    {
        public List<FundingMetricsRow> Metrics { get; set; } = new List<FundingMetricsRow>();
        public int RequestCount { get; set; }
    }

    public static class FundingRestFetcher
    {
        public static Task<FundingRestFetchResult> FetchAllExchangesAsync(
            IReadOnlyList<string> exchangeIds,
            IReadOnlyDictionary<string, decimal> commissions,
            IReadOnlyList<string> symbols,
            FundingRestFetchOptions options,
            CancellationToken cancellationToken,
            IReadOnlyDictionary<string, HashSet<string>> tradableByExchange = null)
            => throw new NotSupportedException("REST not available in PumpDumpCalibrationCli");

        public static Task<FundingRestFetchResult> FetchAllExchangesParallelAsync(
            IReadOnlyList<string> exchangeIds,
            IReadOnlyDictionary<string, decimal> commissions,
            IReadOnlyList<string> symbols,
            FundingRestFetchOptions options,
            CancellationToken cancellationToken,
            IReadOnlyDictionary<string, HashSet<string>> tradableByExchange = null,
            int parallelExchanges = 4)
            => throw new NotSupportedException("REST not available in PumpDumpCalibrationCli");
    }

    public sealed class SmartMoneyLightSnapshot
    {
        public decimal OpenInterestUsdt { get; set; }
        public decimal Volume24hUsdt { get; set; }
    }

    public static class SmartMoneyLightMetricsFetcher
    {
        public static Task<Dictionary<string, SmartMoneyLightSnapshot>> FetchMergedAsync(
            IReadOnlyList<string> exchangeIds,
            FundingRestFetchOptions options,
            CancellationToken cancellationToken)
            => throw new NotSupportedException("REST not available in PumpDumpCalibrationCli");

        public static List<string> FilterUniverse(
            IReadOnlyList<string> universe,
            Dictionary<string, SmartMoneyLightSnapshot> light,
            decimal minOiUsdt,
            decimal minVolume24h,
            bool failOpen)
            => universe?.ToList() ?? new List<string>();
    }
}

namespace OsEngine.Robots.Arbitrage
{
    public static class SmartMoneyLsRatioNormalizer
    {
        public static void NormalizeRow(OsEngine.Robots.Arbitrage.FundingSignals.FundingMetricsRow row)
        {
        }
    }
}
