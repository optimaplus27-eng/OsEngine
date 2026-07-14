/*
 * Pump/Dump Leading Signals — offline calibration over snapshot archives.
 * Joins later mark_price for forward returns, runs Evaluate/LabelEvent, aggregates
 * hit-rate, and optionally sweeps MinCompositeScore / ExtremeFundingAbs.
 */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace OsEngine.Robots.Arbitrage
{
    public sealed class PumpDumpHitRateBucket
    {
        public string Key { get; set; } = string.Empty;
        public int TradeableCount { get; set; }
        public int HitCount { get; set; }
        public decimal HitRate => TradeableCount == 0 ? 0m : (decimal)HitCount / TradeableCount;
    }

    public sealed class PumpDumpCalibrationResult
    {
        public TimeSpan ForwardHorizon { get; set; }
        public decimal MinMovePct { get; set; }
        public List<PumpDumpEventStudyRow> Rows { get; set; } = new List<PumpDumpEventStudyRow>();
        public decimal OverallHitRate { get; set; }
        public List<PumpDumpHitRateBucket> ByPattern { get; set; } = new List<PumpDumpHitRateBucket>();
        public List<PumpDumpHitRateBucket> ByBias { get; set; } = new List<PumpDumpHitRateBucket>();
        public List<PumpDumpHitRateBucket> ByExchange { get; set; } = new List<PumpDumpHitRateBucket>();
        public int SnapshotsWithoutForward { get; set; }
        public int TotalEvaluated { get; set; }
    }

    public sealed class PumpDumpThresholdSweepEntry
    {
        public decimal MinCompositeScore { get; set; }
        public decimal ExtremeFundingAbs { get; set; }
        public decimal HitRate { get; set; }
        public int TradeableCount { get; set; }
        public int HitCount { get; set; }
    }

    public sealed class PumpDumpThresholdSweepResult
    {
        public List<PumpDumpThresholdSweepEntry> Entries { get; set; } = new List<PumpDumpThresholdSweepEntry>();
        public PumpDumpThresholdSweepEntry Best { get; set; }
    }

    public static class PumpDumpCalibrationLogic
    {
        public static readonly TimeSpan Horizon60Min = TimeSpan.FromMinutes(60);
        public static readonly TimeSpan Horizon240Min = TimeSpan.FromMinutes(240);

        /// <summary>
        /// Forward return % = (later.MarkPrice - snap.MarkPrice) / snap.MarkPrice * 100,
        /// using the first snapshot of the same symbol+exchange at/after snap.ObservedAtUtc + horizon.
        /// </summary>
        public static bool TryComputeForwardReturn(
            PumpDumpMetricsSnapshot snap,
            IReadOnlyList<PumpDumpMetricsSnapshot> orderedSameKey,
            TimeSpan forwardHorizon,
            out decimal forwardReturnPct,
            out PumpDumpMetricsSnapshot futureSnap)
        {
            forwardReturnPct = 0m;
            futureSnap = null;
            if (snap == null || orderedSameKey == null || snap.MarkPrice <= 0m || forwardHorizon <= TimeSpan.Zero)
            {
                return false;
            }

            DateTime target = snap.ObservedAtUtc.ToUniversalTime().Add(forwardHorizon);
            for (int i = 0; i < orderedSameKey.Count; i++)
            {
                PumpDumpMetricsSnapshot candidate = orderedSameKey[i];
                if (candidate == null || candidate.MarkPrice <= 0m)
                {
                    continue;
                }

                if (candidate.ObservedAtUtc < target)
                {
                    continue;
                }

                // Prefer first at/after target; skip the signal row itself if same timestamp.
                if (candidate.ObservedAtUtc <= snap.ObservedAtUtc &&
                    ReferenceEquals(candidate, snap))
                {
                    continue;
                }

                if (candidate.ObservedAtUtc <= snap.ObservedAtUtc)
                {
                    continue;
                }

                futureSnap = candidate;
                forwardReturnPct = (candidate.MarkPrice - snap.MarkPrice) / snap.MarkPrice * 100m;
                return true;
            }

            return false;
        }

        public static Dictionary<string, List<PumpDumpMetricsSnapshot>> GroupOrderedByKey(
            IEnumerable<PumpDumpMetricsSnapshot> snapshots)
        {
            var map = new Dictionary<string, List<PumpDumpMetricsSnapshot>>(StringComparer.OrdinalIgnoreCase);
            if (snapshots == null)
            {
                return map;
            }

            foreach (PumpDumpMetricsSnapshot snap in snapshots.Where(s => s != null))
            {
                string key = BuildKey(snap.ExchangeId, snap.Symbol);
                if (!map.TryGetValue(key, out List<PumpDumpMetricsSnapshot> list))
                {
                    list = new List<PumpDumpMetricsSnapshot>();
                    map[key] = list;
                }

                list.Add(snap);
            }

            foreach (List<PumpDumpMetricsSnapshot> list in map.Values)
            {
                list.Sort((a, b) => a.ObservedAtUtc.CompareTo(b.ObservedAtUtc));
            }

            return map;
        }

        public static PumpDumpCalibrationResult Calibrate(
            IEnumerable<PumpDumpMetricsSnapshot> snapshots,
            TimeSpan forwardHorizon,
            decimal minMovePct = 1.5m,
            PumpDumpPatternConfig config = null)
        {
            config ??= new PumpDumpPatternConfig();
            var result = new PumpDumpCalibrationResult
            {
                ForwardHorizon = forwardHorizon,
                MinMovePct = minMovePct
            };

            Dictionary<string, List<PumpDumpMetricsSnapshot>> byKey = GroupOrderedByKey(snapshots);
            var studyRows = new List<PumpDumpEventStudyRow>();

            foreach (KeyValuePair<string, List<PumpDumpMetricsSnapshot>> pair in byKey)
            {
                IReadOnlyList<PumpDumpMetricsSnapshot> series = pair.Value;
                foreach (PumpDumpMetricsSnapshot snap in series)
                {
                    result.TotalEvaluated++;
                    if (!TryComputeForwardReturn(snap, series, forwardHorizon, out decimal fwd, out _))
                    {
                        result.SnapshotsWithoutForward++;
                        continue;
                    }

                    studyRows.Add(PumpDumpLeadingSignalLogic.LabelEvent(snap, fwd, minMovePct, config));
                }
            }

            result.Rows = studyRows;
            result.OverallHitRate = PumpDumpLeadingSignalLogic.HitRate(studyRows);
            result.ByPattern = Aggregate(
                studyRows,
                r => r.Signal?.PrimaryPattern.ToString() ?? PumpDumpPatternKind.None.ToString());
            result.ByBias = Aggregate(
                studyRows,
                r => r.Signal?.Bias.ToString() ?? PumpDumpBias.None.ToString());
            result.ByExchange = Aggregate(
                studyRows,
                r => string.IsNullOrWhiteSpace(r.Snapshot?.ExchangeId)
                    ? "unknown"
                    : r.Snapshot.ExchangeId.Trim().ToLowerInvariant());

            return result;
        }

        public static PumpDumpCalibrationResult CalibrateFromArchive(
            string directory,
            int lookbackDays,
            TimeSpan forwardHorizon,
            decimal minMovePct = 1.5m,
            PumpDumpPatternConfig config = null,
            DateTime? nowUtc = null)
        {
            List<PumpDumpMetricsSnapshot> snaps = PumpDumpSnapshotArchive.LoadLastDays(directory, lookbackDays, nowUtc);
            return Calibrate(snaps, forwardHorizon, minMovePct, config);
        }

        public static PumpDumpThresholdSweepResult SweepThresholds(
            IEnumerable<PumpDumpMetricsSnapshot> snapshots,
            TimeSpan forwardHorizon,
            IEnumerable<decimal> minCompositeScores,
            IEnumerable<decimal> extremeFundingAbsValues,
            decimal minMovePct = 1.5m,
            PumpDumpPatternConfig baseConfig = null)
        {
            baseConfig ??= new PumpDumpPatternConfig();
            List<decimal> scores = (minCompositeScores ?? Array.Empty<decimal>()).Distinct().OrderBy(x => x).ToList();
            List<decimal> fundings = (extremeFundingAbsValues ?? Array.Empty<decimal>()).Distinct().OrderBy(x => x).ToList();
            if (scores.Count == 0)
            {
                scores.Add(baseConfig.MinCompositeScore);
            }

            if (fundings.Count == 0)
            {
                fundings.Add(baseConfig.ExtremeFundingAbs);
            }

            // Precompute forward returns once; re-evaluate with each config.
            Dictionary<string, List<PumpDumpMetricsSnapshot>> byKey = GroupOrderedByKey(snapshots);
            var labeledInputs = new List<(PumpDumpMetricsSnapshot Snap, decimal ForwardReturnPct)>();
            foreach (KeyValuePair<string, List<PumpDumpMetricsSnapshot>> pair in byKey)
            {
                foreach (PumpDumpMetricsSnapshot snap in pair.Value)
                {
                    if (TryComputeForwardReturn(snap, pair.Value, forwardHorizon, out decimal fwd, out _))
                    {
                        labeledInputs.Add((snap, fwd));
                    }
                }
            }

            var result = new PumpDumpThresholdSweepResult();
            foreach (decimal score in scores)
            {
                foreach (decimal fundingAbs in fundings)
                {
                    var cfg = CloneConfig(baseConfig);
                    cfg.MinCompositeScore = score;
                    cfg.ExtremeFundingAbs = fundingAbs;

                    var rows = new List<PumpDumpEventStudyRow>(labeledInputs.Count);
                    foreach ((PumpDumpMetricsSnapshot Snap, decimal ForwardReturnPct) item in labeledInputs)
                    {
                        rows.Add(PumpDumpLeadingSignalLogic.LabelEvent(item.Snap, item.ForwardReturnPct, minMovePct, cfg));
                    }

                    int tradeable = 0;
                    int hits = 0;
                    foreach (PumpDumpEventStudyRow row in rows)
                    {
                        if (row?.Signal == null || !row.Signal.IsTradeable)
                        {
                            continue;
                        }

                        tradeable++;
                        if (row.LabelHit)
                        {
                            hits++;
                        }
                    }

                    result.Entries.Add(new PumpDumpThresholdSweepEntry
                    {
                        MinCompositeScore = score,
                        ExtremeFundingAbs = fundingAbs,
                        TradeableCount = tradeable,
                        HitCount = hits,
                        HitRate = tradeable == 0 ? 0m : (decimal)hits / tradeable
                    });
                }
            }

            result.Best = result.Entries
                .OrderByDescending(e => e.HitRate)
                .ThenByDescending(e => e.TradeableCount)
                .ThenBy(e => e.MinCompositeScore)
                .FirstOrDefault();

            return result;
        }

        /// <summary>
        /// Optional analysis CSV (separate from live signals). Columns suited for offline review.
        /// </summary>
        public static string WriteAnalysisFile(string path, PumpDumpCalibrationResult calibration)
        {
            if (string.IsNullOrWhiteSpace(path) || calibration?.Rows == null)
            {
                return path ?? string.Empty;
            }

            string directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var lines = new List<string>
            {
                "observed_at_utc,symbol,exchange,bias,pattern,score,forward_return_pct,label_hit,reason"
            };

            foreach (PumpDumpEventStudyRow row in calibration.Rows)
            {
                if (row?.Snapshot == null || row.Signal == null)
                {
                    continue;
                }

                lines.Add(string.Join(",",
                    row.Snapshot.ObservedAtUtc.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                    row.Snapshot.Symbol,
                    row.Snapshot.ExchangeId,
                    row.Signal.Bias,
                    row.Signal.PrimaryPattern,
                    row.Signal.CompositeScore.ToString(CultureInfo.InvariantCulture),
                    row.ForwardReturnPct.ToString(CultureInfo.InvariantCulture),
                    row.LabelHit ? "1" : "0",
                    EscapeCsv(row.Signal.Reason)));
            }

            string temp = path + ".tmp";
            File.WriteAllLines(temp, lines, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            if (File.Exists(path))
            {
                File.Replace(temp, path, null);
            }
            else
            {
                File.Move(temp, path);
            }

            return path;
        }

        private static List<PumpDumpHitRateBucket> Aggregate(
            IReadOnlyList<PumpDumpEventStudyRow> rows,
            Func<PumpDumpEventStudyRow, string> keySelector)
        {
            var map = new Dictionary<string, PumpDumpHitRateBucket>(StringComparer.OrdinalIgnoreCase);
            foreach (PumpDumpEventStudyRow row in rows)
            {
                if (row?.Signal == null || !row.Signal.IsTradeable)
                {
                    continue;
                }

                string key = keySelector(row) ?? "unknown";
                if (!map.TryGetValue(key, out PumpDumpHitRateBucket bucket))
                {
                    bucket = new PumpDumpHitRateBucket { Key = key };
                    map[key] = bucket;
                }

                bucket.TradeableCount++;
                if (row.LabelHit)
                {
                    bucket.HitCount++;
                }
            }

            return map.Values
                .OrderByDescending(b => b.HitRate)
                .ThenByDescending(b => b.TradeableCount)
                .ThenBy(b => b.Key, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static PumpDumpPatternConfig CloneConfig(PumpDumpPatternConfig src)
        {
            return new PumpDumpPatternConfig
            {
                MinOiChangePct = src.MinOiChangePct,
                ExtremeFundingAbs = src.ExtremeFundingAbs,
                CrowdedLongLsAccounts = src.CrowdedLongLsAccounts,
                CrowdedShortLsAccounts = src.CrowdedShortLsAccounts,
                FlatPriceAbsPct = src.FlatPriceAbsPct,
                MinVolumeSpikeRatio = src.MinVolumeSpikeRatio,
                WeakMoveOiDropPct = src.WeakMoveOiDropPct,
                MinOpenInterestUsdt = src.MinOpenInterestUsdt,
                SmartMoneyDivMin = src.SmartMoneyDivMin,
                WeightOi = src.WeightOi,
                WeightFunding = src.WeightFunding,
                WeightLs = src.WeightLs,
                WeightVolume = src.WeightVolume,
                MinCompositeScore = src.MinCompositeScore
            };
        }

        private static string BuildKey(string exchangeId, string symbol)
        {
            return (exchangeId ?? string.Empty).Trim().ToLowerInvariant()
                   + "|"
                   + (symbol ?? string.Empty).Trim().ToUpperInvariant();
        }

        private static string EscapeCsv(string value)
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
    }
}
