/*
 * Pump/Dump Leading Signals — append-only daily snapshot archive for 7–14 day
 * collection and offline hit-rate calibration.
 *
 * Default dir: C:\FundingArbitrageSignalsBot\data\snapshots\pump_dump\
 * Daily files: snapshots_yyyyMMdd.csv
 *
 * Collect-time note: PriceChangePct is written as 0 and VolumeSpikeRatio as 1.0
 * when REST has no short-window volume; calibration joins mark_price series for
 * forward returns. Do NOT mix these rows into pump_dump_signals.csv (scanner owns that).
 */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace OsEngine.Robots.Arbitrage
{
    public static class PumpDumpSnapshotArchiveVersion
    {
        public const string Version = "0.1.1";
        public const string ModuleName = "PumpDumpSnapshotCollector";
        public const string CollectorBotName = "PumpDumpSnapshotCollectorBot";
    }

    public static class PumpDumpSnapshotArchive
    {
        public const string DefaultDirectory = @"C:\FundingArbitrageSignalsBot\data\snapshots\pump_dump";
        public const string Header =
            "observed_at_utc,symbol,exchange,mark_price,funding_rate,open_interest,volume_24h," +
            "oi_change_pct,ls_ratio_accounts,ls_ratio_top,price_change_pct,volume_spike_ratio";

        private static readonly object FileSync = new object();

        public static string ResolveDirectory(string outputDirectory)
        {
            if (string.IsNullOrWhiteSpace(outputDirectory))
            {
                return DefaultDirectory;
            }

            return Path.GetFullPath(outputDirectory.Trim());
        }

        public static string FilePathForDay(string directory, DateTime utcDay)
        {
            string dir = ResolveDirectory(directory);
            DateTime day = utcDay.ToUniversalTime().Date;
            return Path.Combine(dir, $"snapshots_{day:yyyyMMdd}.csv");
        }

        public static string FormatRow(PumpDumpMetricsSnapshot snap)
        {
            if (snap == null)
            {
                return string.Empty;
            }

            return string.Join(",",
                FormatUtc(snap.ObservedAtUtc),
                Escape(snap.Symbol),
                Escape(snap.ExchangeId),
                FormatDec(snap.MarkPrice),
                FormatDec(snap.FundingRate),
                FormatDec(snap.OpenInterest),
                FormatDec(snap.Volume24h),
                FormatOptionalDec(snap.OiChangePct),
                FormatDec(snap.LsRatioAccounts),
                FormatDec(snap.LsRatioTop),
                FormatDec(snap.PriceChangePct),
                FormatDec(snap.VolumeSpikeRatio <= 0m ? 1m : snap.VolumeSpikeRatio));
        }

        public static PumpDumpMetricsSnapshot ParseRow(string line)
        {
            if (string.IsNullOrWhiteSpace(line) ||
                line.StartsWith("observed_at_utc", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            string[] parts = SplitCsv(line);
            if (parts.Length < 12)
            {
                return null;
            }

            if (!TryParseUtc(parts[0], out DateTime observedAt))
            {
                return null;
            }

            if (!TryParseDec(parts[3], out decimal mark) ||
                !TryParseDec(parts[4], out decimal funding) ||
                !TryParseDec(parts[5], out decimal oi) ||
                !TryParseDec(parts[6], out decimal vol24h) ||
                !TryParseDec(parts[8], out decimal lsAcc) ||
                !TryParseDec(parts[9], out decimal lsTop) ||
                !TryParseDec(parts[10], out decimal priceChg) ||
                !TryParseDec(parts[11], out decimal volSpike))
            {
                return null;
            }

            decimal? oiChg = null;
            if (!string.IsNullOrWhiteSpace(parts[7]) && TryParseDec(parts[7], out decimal oiParsed))
            {
                oiChg = oiParsed;
            }

            return new PumpDumpMetricsSnapshot
            {
                ObservedAtUtc = observedAt,
                Symbol = parts[1].Trim(),
                ExchangeId = parts[2].Trim().ToLowerInvariant(),
                MarkPrice = mark,
                FundingRate = funding,
                OpenInterest = oi,
                Volume24h = vol24h,
                OiChangePct = oiChg,
                LsRatioAccounts = lsAcc,
                LsRatioTop = lsTop,
                PriceChangePct = priceChg,
                VolumeSpikeRatio = volSpike <= 0m ? 1m : volSpike
            };
        }

        /// <summary>
        /// Append rows atomically-safe: shared lock + ensure header + FileStream append.
        /// Rows for different UTC days go to their respective daily files.
        /// </summary>
        public static int Append(string directory, IEnumerable<PumpDumpMetricsSnapshot> snapshots)
        {
            if (snapshots == null)
            {
                return 0;
            }

            List<PumpDumpMetricsSnapshot> list = snapshots.Where(s => s != null).ToList();
            if (list.Count == 0)
            {
                return 0;
            }

            string dir = ResolveDirectory(directory);
            Directory.CreateDirectory(dir);

            int written = 0;
            lock (FileSync)
            {
                foreach (IGrouping<DateTime, PumpDumpMetricsSnapshot> dayGroup in list
                             .GroupBy(s => s.ObservedAtUtc.ToUniversalTime().Date)
                             .OrderBy(g => g.Key))
                {
                    string path = FilePathForDay(dir, dayGroup.Key);
                    bool needHeader = !File.Exists(path) || new FileInfo(path).Length == 0;
                    using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read))
                    using (var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
                    {
                        if (needHeader)
                        {
                            writer.WriteLine(Header);
                        }

                        foreach (PumpDumpMetricsSnapshot snap in dayGroup.OrderBy(s => s.ObservedAtUtc))
                        {
                            writer.WriteLine(FormatRow(snap));
                            written++;
                        }
                    }
                }
            }

            return written;
        }

        /// <summary>
        /// Flush a batch via temp+replace when rewriting a single day file is preferred.
        /// Typically used by tests / offline merge; live collector uses Append.
        /// </summary>
        public static void WriteDayReplace(string directory, DateTime utcDay, IEnumerable<PumpDumpMetricsSnapshot> snapshots)
        {
            string dir = ResolveDirectory(directory);
            Directory.CreateDirectory(dir);
            string path = FilePathForDay(dir, utcDay);
            List<PumpDumpMetricsSnapshot> list = (snapshots ?? Enumerable.Empty<PumpDumpMetricsSnapshot>())
                .Where(s => s != null)
                .OrderBy(s => s.ObservedAtUtc)
                .ToList();

            var lines = new List<string> { Header };
            lines.AddRange(list.Select(FormatRow));

            lock (FileSync)
            {
                string tempPath = path + ".tmp";
                File.WriteAllLines(tempPath, lines, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                if (File.Exists(path))
                {
                    File.Replace(tempPath, path, null);
                }
                else
                {
                    File.Move(tempPath, path);
                }
            }
        }

        /// <summary>Load snapshots for [fromUtc.Date .. toUtc.Date] inclusive (UTC days).</summary>
        public static List<PumpDumpMetricsSnapshot> LoadRange(string directory, DateTime fromUtc, DateTime toUtc)
        {
            string dir = ResolveDirectory(directory);
            DateTime from = fromUtc.ToUniversalTime().Date;
            DateTime to = toUtc.ToUniversalTime().Date;
            if (to < from)
            {
                (from, to) = (to, from);
            }

            var result = new List<PumpDumpMetricsSnapshot>();
            lock (FileSync)
            {
                for (DateTime day = from; day <= to; day = day.AddDays(1))
                {
                    string path = FilePathForDay(dir, day);
                    if (!File.Exists(path))
                    {
                        continue;
                    }

                    foreach (string line in File.ReadAllLines(path, Encoding.UTF8))
                    {
                        PumpDumpMetricsSnapshot snap = ParseRow(line);
                        if (snap != null)
                        {
                            result.Add(snap);
                        }
                    }
                }
            }

            return result
                .OrderBy(s => s.ObservedAtUtc)
                .ThenBy(s => s.ExchangeId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(s => s.Symbol, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public static List<PumpDumpMetricsSnapshot> LoadLastDays(string directory, int days, DateTime? nowUtc = null)
        {
            int n = Math.Max(1, days);
            DateTime now = (nowUtc ?? DateTime.UtcNow).ToUniversalTime();
            return LoadRange(directory, now.Date.AddDays(-(n - 1)), now);
        }

        private static string FormatUtc(DateTime utc)
        {
            return utc.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        }

        private static string FormatDec(decimal value)
        {
            return value.ToString(CultureInfo.InvariantCulture);
        }

        private static string FormatOptionalDec(decimal? value)
        {
            return value.HasValue ? FormatDec(value.Value) : string.Empty;
        }

        private static string Escape(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            if (value.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0)
            {
                return "\"" + value.Replace("\"", "\"\"") + "\"";
            }

            return value;
        }

        private static string[] SplitCsv(string line)
        {
            var parts = new List<string>();
            var sb = new StringBuilder();
            bool inQuotes = false;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (inQuotes)
                {
                    if (c == '"')
                    {
                        if (i + 1 < line.Length && line[i + 1] == '"')
                        {
                            sb.Append('"');
                            i++;
                        }
                        else
                        {
                            inQuotes = false;
                        }
                    }
                    else
                    {
                        sb.Append(c);
                    }
                }
                else if (c == '"')
                {
                    inQuotes = true;
                }
                else if (c == ',')
                {
                    parts.Add(sb.ToString());
                    sb.Clear();
                }
                else
                {
                    sb.Append(c);
                }
            }

            parts.Add(sb.ToString());
            return parts.ToArray();
        }

        private static bool TryParseUtc(string raw, out DateTime utc)
        {
            utc = default;
            if (DateTimeOffset.TryParse(
                    raw.Trim(),
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out DateTimeOffset dto))
            {
                utc = dto.UtcDateTime;
                return true;
            }

            return false;
        }

        private static bool TryParseDec(string raw, out decimal value)
        {
            return decimal.TryParse(raw.Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out value);
        }
    }
}
