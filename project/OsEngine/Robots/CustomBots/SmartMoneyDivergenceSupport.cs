/**
 * Smart Money Divergence — чистая логика, CSV и скоринг.
 */
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using OsEngine.Robots.Arbitrage.FundingSignals;

namespace OsEngine.Robots.Arbitrage
{
    public static class SmartMoneyDivergenceVersion
    {
        public const string ScannerVersion = "1.0.0";
        public const string ExecutorVersion = "1.0.0";
        public const string ScannerBotName = "SmartMoneyDivergenceScannerBot";
        public const string ExecutorBotName = "SmartMoneyDivergenceExecutorBot";
    }

    public enum SmartMoneyDirection
    {
        None = 0,
        Long = 1,
        Short = 2
    }

    public sealed class SmartMoneySignalRecord
    {
        public string Symbol { get; set; } = string.Empty;
        public string ExchangeId { get; set; } = string.Empty;
        public string Direction { get; set; } = string.Empty;
        public decimal DivScore { get; set; }
        public decimal LsRatioAccounts { get; set; }
        public decimal LsRatioTop { get; set; }
        public decimal FundingRate { get; set; }
        public decimal OiChange24hPct { get; set; }
        public decimal CompositeScore { get; set; }
        public decimal MarkPrice { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public DateTime ValidUntilUtc { get; set; }
    }

    public sealed class SmartMoneyDivergenceConfig
    {
        public decimal TopMinRatio { get; set; } = 1.2m;
        public decimal AccountsLongMax { get; set; } = 0.95m;
        public decimal AccountsShortMin { get; set; } = 1.05m;
        public decimal MinDivScore { get; set; } = 0.18m;
        public decimal MinCompositeScore { get; set; } = 0.45m;
        public decimal MinOpenInterestUsdt { get; set; } = 5_000_000m;
        public decimal MaxAbsFundingRate { get; set; } = 0.0015m;
        public int SignalTtlMinutes { get; set; } = 60;
        public decimal WeightDiv { get; set; } = 0.45m;
        public decimal WeightFunding { get; set; } = 0.30m;
        public decimal WeightOi { get; set; } = 0.25m;
    }

    public static class SmartMoneyDivergenceLogic
    {
        public static decimal CalculateDivScore(decimal lsTop, decimal lsAccounts)
        {
            if (lsTop <= 0m || lsAccounts <= 0m)
            {
                return 0m;
            }

            return (decimal)(Math.Log((double)lsTop) - Math.Log((double)lsAccounts));
        }

        public static SmartMoneyDirection DetectDirection(
            decimal lsTop,
            decimal lsAccounts,
            SmartMoneyDivergenceConfig config)
        {
            config ??= new SmartMoneyDivergenceConfig();
            decimal div = CalculateDivScore(lsTop, lsAccounts);

            if (lsTop >= config.TopMinRatio &&
                lsAccounts <= config.AccountsLongMax &&
                div >= config.MinDivScore)
            {
                return SmartMoneyDirection.Long;
            }

            decimal shortTopMax = 1m / config.TopMinRatio;
            if (lsTop <= shortTopMax &&
                lsAccounts >= config.AccountsShortMin &&
                div <= -config.MinDivScore)
            {
                return SmartMoneyDirection.Short;
            }

            return SmartMoneyDirection.None;
        }

        public static decimal CalculateFundingAlignment(SmartMoneyDirection direction, decimal fundingRate)
        {
            if (direction == SmartMoneyDirection.Long)
            {
                return Clamp01(-fundingRate / 0.0005m);
            }

            if (direction == SmartMoneyDirection.Short)
            {
                return Clamp01(fundingRate / 0.0005m);
            }

            return 0m;
        }

        public static decimal CalculateOiAlignment(decimal? oiChange24hPct)
        {
            if (!oiChange24hPct.HasValue)
            {
                return 0.5m;
            }

            return Clamp01(oiChange24hPct.Value / 10m);
        }

        public static decimal CalculateCompositeScore(
            SmartMoneyDirection direction,
            decimal divScore,
            decimal fundingRate,
            decimal? oiChange24hPct,
            SmartMoneyDivergenceConfig config)
        {
            config ??= new SmartMoneyDivergenceConfig();
            decimal divPart = Clamp01(Math.Abs(divScore) / (config.MinDivScore * 2m));
            decimal fundPart = CalculateFundingAlignment(direction, fundingRate);
            decimal oiPart = CalculateOiAlignment(oiChange24hPct);
            return config.WeightDiv * divPart + config.WeightFunding * fundPart + config.WeightOi * oiPart;
        }

        public static bool ShouldExitOnDivergenceCollapse(
            SmartMoneyDirection openedDirection,
            decimal lsTop,
            decimal lsAccounts,
            decimal exitDivScoreFactor = 0.5m,
            decimal minDivScoreEntry = 0.18m)
        {
            decimal exitThreshold = minDivScoreEntry * exitDivScoreFactor;
            decimal div = CalculateDivScore(lsTop, lsAccounts);

            if (openedDirection == SmartMoneyDirection.Long)
            {
                return div < exitThreshold || lsTop < 1.05m;
            }

            if (openedDirection == SmartMoneyDirection.Short)
            {
                return div > -exitThreshold || lsTop > 0.95m;
            }

            return false;
        }

        public static SmartMoneySignalRecord TryBuildSignal(
            FundingMetricsRow row,
            SmartMoneyDivergenceConfig config,
            DateTime nowUtc)
        {
            config ??= new SmartMoneyDivergenceConfig();
            if (row == null || row.MarkPrice <= 0m)
            {
                return null;
            }

            decimal oiUsdt = row.OpenInterest * row.MarkPrice;
            if (oiUsdt < config.MinOpenInterestUsdt)
            {
                return null;
            }

            if (row.LsRatioAccounts <= 0m || row.LsRatioTop <= 0m)
            {
                return null;
            }

            if (Math.Abs(row.FundingRate) > config.MaxAbsFundingRate)
            {
                return null;
            }

            SmartMoneyDirection direction = DetectDirection(row.LsRatioTop, row.LsRatioAccounts, config);
            if (direction == SmartMoneyDirection.None)
            {
                return null;
            }

            decimal divScore = CalculateDivScore(row.LsRatioTop, row.LsRatioAccounts);
            decimal composite = CalculateCompositeScore(direction, divScore, row.FundingRate, row.OiChange24hPct, config);
            if (composite < config.MinCompositeScore)
            {
                return null;
            }

            return new SmartMoneySignalRecord
            {
                Symbol = FundingSymbolNormalizer.ToStandardSymbol(row.Symbol),
                ExchangeId = row.ExchangeId.Trim().ToLowerInvariant(),
                Direction = direction == SmartMoneyDirection.Long ? "Long" : "Short",
                DivScore = divScore,
                LsRatioAccounts = row.LsRatioAccounts,
                LsRatioTop = row.LsRatioTop,
                FundingRate = row.FundingRate,
                OiChange24hPct = row.OiChange24hPct ?? 0m,
                CompositeScore = composite,
                MarkPrice = row.MarkPrice,
                CreatedAt = nowUtc,
                ValidUntilUtc = nowUtc.AddMinutes(Math.Max(config.SignalTtlMinutes, 5))
            };
        }

        public static List<SmartMoneySignalRecord> BuildSignals(
            IReadOnlyList<FundingMetricsRow> metrics,
            SmartMoneyDivergenceConfig config,
            DateTime? nowUtc = null)
        {
            if (metrics == null || metrics.Count == 0)
            {
                return new List<SmartMoneySignalRecord>();
            }

            DateTime now = (nowUtc ?? DateTime.UtcNow).ToUniversalTime();
            config ??= new SmartMoneyDivergenceConfig();

            return metrics
                .Select(row => TryBuildSignal(row, config, now))
                .Where(s => s != null)
                .OrderByDescending(s => s.CompositeScore)
                .ThenBy(s => s.Symbol, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static decimal Clamp01(decimal value)
        {
            if (value <= 0m)
            {
                return 0m;
            }

            return value >= 1m ? 1m : value;
        }
    }

    public static class SmartMoneySignalCsvWriter
    {
        public static readonly string[] CsvColumns =
        {
            "symbol", "exchange", "direction", "div_score",
            "ls_ratio_accounts", "ls_ratio_top", "funding_rate",
            "oi_24h_change", "composite_score", "mark_price",
            "created_at", "valid_until_utc"
        };

        public static string WriteFile(string path, IReadOnlyList<SmartMoneySignalRecord> signals)
        {
            string directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string tempPath = path + ".tmp";
            File.WriteAllLines(tempPath, BuildLines(signals), Encoding.UTF8);
            if (File.Exists(path))
            {
                File.Replace(tempPath, path, null);
            }
            else
            {
                File.Move(tempPath, path);
            }

            return path;
        }

        public static IReadOnlyList<string> BuildLines(IReadOnlyList<SmartMoneySignalRecord> signals)
        {
            var lines = new List<string> { string.Join(",", CsvColumns) };
            foreach (SmartMoneySignalRecord signal in signals ?? Array.Empty<SmartMoneySignalRecord>())
            {
                lines.Add(string.Join(",",
                    signal.Symbol,
                    signal.ExchangeId,
                    signal.Direction,
                    signal.DivScore.ToString(CultureInfo.InvariantCulture),
                    signal.LsRatioAccounts.ToString(CultureInfo.InvariantCulture),
                    signal.LsRatioTop.ToString(CultureInfo.InvariantCulture),
                    signal.FundingRate.ToString(CultureInfo.InvariantCulture),
                    signal.OiChange24hPct.ToString(CultureInfo.InvariantCulture),
                    signal.CompositeScore.ToString(CultureInfo.InvariantCulture),
                    signal.MarkPrice.ToString(CultureInfo.InvariantCulture),
                    FormatIso(signal.CreatedAt),
                    FormatIso(signal.ValidUntilUtc)));
            }

            return lines;
        }

        private static string FormatIso(DateTime dt)
        {
            return dt.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ssK", CultureInfo.InvariantCulture)
                .Replace("+00:00", "+00:00");
        }
    }

    public static class SmartMoneySignalCsvParser
    {
        public static List<SmartMoneySignalRecord> ParseFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return new List<SmartMoneySignalRecord>();
            }

            return ParseLines(File.ReadAllLines(path, Encoding.UTF8));
        }

        public static List<SmartMoneySignalRecord> ParseLines(IReadOnlyList<string> lines)
        {
            var result = new List<SmartMoneySignalRecord>();
            if (lines == null || lines.Count < 2)
            {
                return result;
            }

            var columnIndex = BuildColumnIndex(lines[0]);
            for (int i = 1; i < lines.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(lines[i]))
                {
                    continue;
                }

                string[] fields = lines[i].Split(',');
                SmartMoneySignalRecord record = ParseRecord(fields, columnIndex);
                if (record != null)
                {
                    result.Add(record);
                }
            }

            return result;
        }

        public static string BuildFingerprint(IReadOnlyList<SmartMoneySignalRecord> records)
        {
            if (records == null || records.Count == 0)
            {
                return string.Empty;
            }

            return string.Join("|", records.Select(r =>
                $"{r.Symbol}:{r.ExchangeId}:{r.Direction}:{r.CompositeScore:F4}:{FormatIso(r.CreatedAt)}"));
        }

        private static Dictionary<string, int> BuildColumnIndex(string headerLine)
        {
            var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            string[] header = headerLine.Split(',');
            for (int i = 0; i < header.Length; i++)
            {
                map[header[i].Trim()] = i;
            }

            return map;
        }

        private static SmartMoneySignalRecord ParseRecord(IReadOnlyList<string> fields, IReadOnlyDictionary<string, int> columnIndex)
        {
            string symbol = GetField(fields, columnIndex, "symbol");
            string exchange = GetField(fields, columnIndex, "exchange");
            string direction = GetField(fields, columnIndex, "direction");
            if (string.IsNullOrWhiteSpace(symbol) || string.IsNullOrWhiteSpace(exchange) || string.IsNullOrWhiteSpace(direction))
            {
                return null;
            }

            return new SmartMoneySignalRecord
            {
                Symbol = symbol.Trim(),
                ExchangeId = exchange.Trim().ToLowerInvariant(),
                Direction = direction.Trim(),
                DivScore = ParseDecimal(GetField(fields, columnIndex, "div_score")),
                LsRatioAccounts = ParseDecimal(GetField(fields, columnIndex, "ls_ratio_accounts")),
                LsRatioTop = ParseDecimal(GetField(fields, columnIndex, "ls_ratio_top")),
                FundingRate = ParseDecimal(GetField(fields, columnIndex, "funding_rate")),
                OiChange24hPct = ParseDecimal(GetField(fields, columnIndex, "oi_24h_change")),
                CompositeScore = ParseDecimal(GetField(fields, columnIndex, "composite_score")),
                MarkPrice = ParseDecimal(GetField(fields, columnIndex, "mark_price")),
                CreatedAt = ParseDateTime(GetField(fields, columnIndex, "created_at")) ?? DateTime.UtcNow,
                ValidUntilUtc = ParseDateTime(GetField(fields, columnIndex, "valid_until_utc")) ?? DateTime.UtcNow
            };
        }

        private static string GetField(IReadOnlyList<string> fields, IReadOnlyDictionary<string, int> columnIndex, string name)
        {
            if (!columnIndex.TryGetValue(name, out int idx) || idx >= fields.Count)
            {
                return string.Empty;
            }

            return fields[idx]?.Trim() ?? string.Empty;
        }

        private static decimal ParseDecimal(string value)
        {
            return decimal.TryParse(value, NumberStyles.Any, CultureInfo.InvariantCulture, out decimal result)
                ? result
                : 0m;
        }

        private static DateTime? ParseDateTime(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }

            if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset dto))
            {
                return dto.UtcDateTime;
            }

            return null;
        }

        private static string FormatIso(DateTime dt)
        {
            return dt.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        }
    }
}
