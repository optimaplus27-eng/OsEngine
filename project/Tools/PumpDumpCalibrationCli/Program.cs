using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using OsEngine.Robots.Arbitrage;

namespace PumpDumpCalibrationCli
{
    public static class Program
    {
        public static int Main(string[] args)
        {
            string directory = GetArg(args, "--dir") ?? PumpDumpSnapshotArchive.DefaultDirectory;
            int lookbackDays = ParseInt(GetArg(args, "--days"), 14);
            int horizonMinutes = ParseInt(GetArg(args, "--horizon"), 60);
            decimal minMovePct = ParseDec(GetArg(args, "--min-move"), 1.5m);
            bool sweep = args.Any(a => string.Equals(a, "--sweep", StringComparison.OrdinalIgnoreCase));

            if (!Directory.Exists(directory))
            {
                Console.Error.WriteLine($"Directory missing: {directory}");
                Console.Error.WriteLine("Start PumpDumpSnapshotCollectorBot (Regime=On) for 7–14 days first.");
                return 2;
            }

            List<PumpDumpMetricsSnapshot> snaps = PumpDumpSnapshotArchive.LoadLastDays(directory, lookbackDays);
            Console.WriteLine($"Loaded {snaps.Count} snapshots from {directory} (last {lookbackDays}d)");
            if (snaps.Count == 0)
            {
                Console.Error.WriteLine("No snapshot rows. Collector not writing or Coin List empty.");
                return 3;
            }

            var horizon = TimeSpan.FromMinutes(horizonMinutes);
            PumpDumpCalibrationResult cal = PumpDumpCalibrationLogic.Calibrate(snaps, horizon, minMovePct);
            Console.WriteLine();
            Console.WriteLine($"Horizon={horizonMinutes}m  MinMove={minMovePct.ToString(CultureInfo.InvariantCulture)}%");
            Console.WriteLine($"Evaluated={cal.TotalEvaluated}  WithoutForward={cal.SnapshotsWithoutForward}");
            Console.WriteLine($"Overall hit-rate={cal.OverallHitRate:P1}");

            PrintBuckets("By bias", cal.ByBias);
            PrintBuckets("By pattern", cal.ByPattern);
            PrintBuckets("By exchange", cal.ByExchange);

            string analysisPath = Path.Combine(
                directory,
                $"analysis_hitrate_{horizonMinutes}m_{DateTime.UtcNow:yyyyMMdd_HHmmss}.csv");
            PumpDumpCalibrationLogic.WriteAnalysisFile(analysisPath, cal);
            Console.WriteLine($"Analysis CSV: {analysisPath}");

            if (sweep)
            {
                var scores = new[] { 0.35m, 0.40m, 0.45m, 0.50m, 0.55m, 0.60m };
                var fundings = new[] { 0.0003m, 0.0005m, 0.0008m, 0.001m };
                PumpDumpThresholdSweepResult sweepResult = PumpDumpCalibrationLogic.SweepThresholds(
                    snaps,
                    horizon,
                    scores,
                    fundings,
                    minMovePct);

                Console.WriteLine();
                Console.WriteLine("Threshold sweep (MinComposite × ExtremeFundingAbs):");
                foreach (PumpDumpThresholdSweepEntry e in sweepResult.Entries
                             .OrderByDescending(x => x.HitRate)
                             .ThenByDescending(x => x.TradeableCount)
                             .Take(12))
                {
                    Console.WriteLine(
                        $"  score={e.MinCompositeScore:F2} fund={e.ExtremeFundingAbs:F4} " +
                        $"hit={e.HitRate:P1} n={e.TradeableCount} hits={e.HitCount}");
                }

                if (sweepResult.Best != null)
                {
                    Console.WriteLine();
                    Console.WriteLine(
                        $"BEST: MinCompositeScore={sweepResult.Best.MinCompositeScore:F2} " +
                        $"ExtremeFundingAbs={sweepResult.Best.ExtremeFundingAbs:F4} " +
                        $"hit={sweepResult.Best.HitRate:P1} n={sweepResult.Best.TradeableCount}");
                }
            }

            return 0;
        }

        private static void PrintBuckets(string title, List<PumpDumpHitRateBucket> buckets)
        {
            Console.WriteLine();
            Console.WriteLine(title + ":");
            if (buckets == null || buckets.Count == 0)
            {
                Console.WriteLine("  (none)");
                return;
            }

            foreach (PumpDumpHitRateBucket b in buckets.OrderByDescending(x => x.TradeableCount))
            {
                Console.WriteLine($"  {b.Key}: hit={b.HitRate:P1} n={b.TradeableCount} hits={b.HitCount}");
            }
        }

        private static string GetArg(string[] args, string name)
        {
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                {
                    return args[i + 1];
                }
            }

            return null;
        }

        private static int ParseInt(string raw, int fallback) =>
            int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : fallback;

        private static decimal ParseDec(string raw, decimal fallback) =>
            decimal.TryParse(raw, NumberStyles.Any, CultureInfo.InvariantCulture, out decimal v) ? v : fallback;
    }
}
