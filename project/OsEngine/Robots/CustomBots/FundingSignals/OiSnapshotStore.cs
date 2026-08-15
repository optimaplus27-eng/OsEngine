/**
 * Хранилище снимков OI для расчёта oi_24h_change.
 * Batch-сессия: один read/write на цикл REST-скана (не на каждый символ).
 */
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace OsEngine.Robots.Arbitrage.FundingSignals
{
    public sealed class OiSnapshotBatchSession : IDisposable
    {
        private readonly string _storePath;
        private readonly List<OiSnapshotStore.OiSnapshotRow> _rows;
        private bool _committed;

        internal List<OiSnapshotStore.OiSnapshotRow> Rows => _rows;

        internal OiSnapshotBatchSession(string storePath, List<OiSnapshotStore.OiSnapshotRow> rows)
        {
            _storePath = storePath;
            _rows = rows;
        }

        public void Dispose()
        {
            if (!_committed)
            {
                OiSnapshotStore.CommitRows(_storePath, _rows);
                _committed = true;
            }
        }
    }

    public static class OiSnapshotStore
    {
        private static readonly object FileSync = new object();
        private const int MaxAgeDays = 2;
        private const int MinMinutesBetweenSnapshots = 10;

        public static string ResolveDefaultPath(string signalsOutputPath)
        {
            if (string.IsNullOrWhiteSpace(signalsOutputPath))
            {
                return @"C:\FundingArbitrageSignalsBot\data\snapshots\oi_snapshots.csv";
            }

            string directory = Path.GetDirectoryName(signalsOutputPath);
            if (string.IsNullOrWhiteSpace(directory))
            {
                return Path.Combine(@"C:\FundingArbitrageSignalsBot\data\snapshots", "oi_snapshots.csv");
            }

            return Path.Combine(directory, "..", "snapshots", "oi_snapshots.csv");
        }

        public static OiSnapshotBatchSession BeginBatch(string storePath)
        {
            if (string.IsNullOrWhiteSpace(storePath))
            {
                return new OiSnapshotBatchSession(string.Empty, new List<OiSnapshotRow>());
            }

            lock (FileSync)
            {
                return new OiSnapshotBatchSession(storePath, ReadRows(storePath));
            }
        }

        public static decimal? TryRecordAndGetChangePct24h(
            OiSnapshotBatchSession batch,
            string exchangeId,
            string symbol,
            decimal openInterestUsdt,
            DateTime nowUtc)
        {
            return TryRecordAndGetChangePct(batch, exchangeId, symbol, openInterestUsdt, nowUtc, 24);
        }

        public static decimal? TryRecordAndGetChangePct(
            OiSnapshotBatchSession batch,
            string exchangeId,
            string symbol,
            decimal openInterestUsdt,
            DateTime nowUtc,
            int lookbackHours)
        {
            if (batch == null ||
                string.IsNullOrWhiteSpace(exchangeId) ||
                string.IsNullOrWhiteSpace(symbol) ||
                openInterestUsdt <= 0m ||
                lookbackHours <= 0)
            {
                return null;
            }

            string keyExchange = exchangeId.Trim().ToLowerInvariant();
            string keySymbol = FundingSymbolNormalizer.ToStandardSymbol(symbol);
            DateTime now = nowUtc.ToUniversalTime();

            List<OiSnapshotRow> rows = batch.Rows;
            DateTime cutoff = now.AddHours(-lookbackHours);
            OiSnapshotRow baseline = rows
                .Where(r =>
                    r.ExchangeId == keyExchange &&
                    string.Equals(r.Symbol, keySymbol, StringComparison.OrdinalIgnoreCase) &&
                    r.SampledAtUtc <= cutoff)
                .OrderByDescending(r => r.SampledAtUtc)
                .FirstOrDefault();

            decimal? changePct = null;
            if (baseline != null && baseline.OpenInterestUsdt > 0m)
            {
                changePct = (openInterestUsdt - baseline.OpenInterestUsdt) / baseline.OpenInterestUsdt * 100m;
            }

            OiSnapshotRow lastSameKey = rows
                .Where(r =>
                    r.ExchangeId == keyExchange &&
                    string.Equals(r.Symbol, keySymbol, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(r => r.SampledAtUtc)
                .FirstOrDefault();

            if (lastSameKey != null &&
                (now - lastSameKey.SampledAtUtc).TotalMinutes < MinMinutesBetweenSnapshots)
            {
                lastSameKey.OpenInterestUsdt = openInterestUsdt;
                lastSameKey.SampledAtUtc = now;
            }
            else
            {
                rows.Add(new OiSnapshotRow
                {
                    ExchangeId = keyExchange,
                    Symbol = keySymbol,
                    OpenInterestUsdt = openInterestUsdt,
                    SampledAtUtc = now
                });
            }

            return changePct;
        }

        internal static void CommitRows(string storePath, List<OiSnapshotRow> rows)
        {
            if (string.IsNullOrWhiteSpace(storePath) || rows == null)
            {
                return;
            }

            lock (FileSync)
            {
                PruneOld(rows, DateTime.UtcNow.AddDays(-MaxAgeDays));
                WriteRows(storePath, rows);
            }
        }

        internal sealed class OiSnapshotRow
        {
            public DateTime SampledAtUtc { get; set; }
            public string ExchangeId { get; set; } = string.Empty;
            public string Symbol { get; set; } = string.Empty;
            public decimal OpenInterestUsdt { get; set; }
        }

        private static List<OiSnapshotRow> ReadRows(string storePath)
        {
            if (!File.Exists(storePath))
            {
                return new List<OiSnapshotRow>();
            }

            var rows = new List<OiSnapshotRow>();
            foreach (string line in File.ReadAllLines(storePath, Encoding.UTF8))
            {
                if (string.IsNullOrWhiteSpace(line) || line.StartsWith("ts_utc", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string[] parts = line.Split(',');
                if (parts.Length < 4)
                {
                    continue;
                }

                if (!DateTimeOffset.TryParse(parts[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset dto))
                {
                    continue;
                }

                if (!decimal.TryParse(parts[3], NumberStyles.Any, CultureInfo.InvariantCulture, out decimal oi))
                {
                    continue;
                }

                rows.Add(new OiSnapshotRow
                {
                    SampledAtUtc = dto.UtcDateTime,
                    ExchangeId = parts[1].Trim().ToLowerInvariant(),
                    Symbol = parts[2].Trim(),
                    OpenInterestUsdt = oi
                });
            }

            return rows;
        }

        private static void WriteRows(string storePath, List<OiSnapshotRow> rows)
        {
            string directory = Path.GetDirectoryName(storePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var lines = new List<string> { "ts_utc,exchange,symbol,oi_usdt" };
            foreach (OiSnapshotRow row in rows.OrderBy(r => r.SampledAtUtc))
            {
                lines.Add(string.Join(",",
                    row.SampledAtUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                    row.ExchangeId,
                    row.Symbol,
                    row.OpenInterestUsdt.ToString(CultureInfo.InvariantCulture)));
            }

            string tempPath = storePath + ".tmp";
            File.WriteAllLines(tempPath, lines, Encoding.UTF8);
            try
            {
                if (File.Exists(storePath))
                {
                    File.Replace(tempPath, storePath, null);
                }
                else
                {
                    File.Move(tempPath, storePath);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // Race: destination is locked (AV/indexer/another reader) or vanished
                // between File.Exists and File.Replace — File.Replace internally does
                // copy+rename+delete, so the .tmp gets orphaned on lock failure.
                // Drop the orphan .tmp (best effort) and overwrite the destination directly.
                if (File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); }
                    catch { /* best effort */ }
                }
                File.WriteAllLines(storePath, lines, Encoding.UTF8);
            }
        }

        private static void PruneOld(List<OiSnapshotRow> rows, DateTime minUtc)
        {
            rows.RemoveAll(r => r.SampledAtUtc < minUtc);
        }
    }
}
