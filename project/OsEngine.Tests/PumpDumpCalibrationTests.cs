using OsEngine.Robots.Arbitrage;
using Xunit;

namespace OsEngine.Tests;

public class PumpDumpCalibrationTests
{
    private static PumpDumpMetricsSnapshot MakeSnap(
        string symbol,
        string exchange,
        DateTime utc,
        decimal mark,
        decimal funding = -0.0008m,
        decimal oi = 20_000m,
        decimal? oiChg = 12m,
        decimal lsAcc = 0.55m,
        decimal lsTop = 1.3m)
    {
        return new PumpDumpMetricsSnapshot
        {
            Symbol = symbol,
            ExchangeId = exchange,
            MarkPrice = mark,
            FundingRate = funding,
            OpenInterest = oi,
            Volume24h = 500_000_000m,
            OiChangePct = oiChg,
            LsRatioAccounts = lsAcc,
            LsRatioTop = lsTop,
            PriceChangePct = 0m,
            VolumeSpikeRatio = 1m,
            ObservedAtUtc = utc
        };
    }

    [Fact]
    public void Archive_Roundtrip_WriteAndLoadRange()
    {
        string dir = Path.Combine(Path.GetTempPath(), "pd_archive_" + Guid.NewGuid().ToString("N"));
        try
        {
            DateTime t0 = new DateTime(2026, 7, 10, 12, 0, 0, DateTimeKind.Utc);
            var rows = new List<PumpDumpMetricsSnapshot>
            {
                MakeSnap("ETH/USDT", "binance", t0, 3000m),
                MakeSnap("ETH/USDT", "binance", t0.AddMinutes(15), 3010m),
                MakeSnap("BTC/USDT", "bybit", t0.AddDays(1), 100_000m, funding: 0.0009m, lsAcc: 2.2m, lsTop: 0.75m)
            };

            int written = PumpDumpSnapshotArchive.Append(dir, rows);
            Assert.Equal(3, written);

            List<PumpDumpMetricsSnapshot> loaded = PumpDumpSnapshotArchive.LoadRange(dir, t0, t0.AddDays(1));
            Assert.Equal(3, loaded.Count);

            PumpDumpMetricsSnapshot first = loaded.First(s => s.Symbol == "ETH/USDT" && s.ObservedAtUtc == t0);
            Assert.Equal("binance", first.ExchangeId);
            Assert.Equal(3000m, first.MarkPrice);
            Assert.Equal(-0.0008m, first.FundingRate);
            Assert.Equal(12m, first.OiChangePct);
            Assert.Equal(0m, first.PriceChangePct);
            Assert.Equal(1m, first.VolumeSpikeRatio);

            // Append to same day file is idempotent-safe (more rows)
            int more = PumpDumpSnapshotArchive.Append(dir, new[]
            {
                MakeSnap("ETH/USDT", "binance", t0.AddMinutes(30), 3020m)
            });
            Assert.Equal(1, more);
            Assert.Equal(4, PumpDumpSnapshotArchive.LoadRange(dir, t0, t0.AddDays(1)).Count);
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public void Archive_ParseAndFormat_PreserveNullableOiChange()
    {
        var snap = MakeSnap("SOL/USDT", "okx", DateTime.UtcNow, 150m);
        snap.OiChangePct = null;
        string line = PumpDumpSnapshotArchive.FormatRow(snap);
        PumpDumpMetricsSnapshot parsed = PumpDumpSnapshotArchive.ParseRow(line);
        Assert.NotNull(parsed);
        Assert.Null(parsed!.OiChangePct);
        Assert.Equal("SOL/USDT", parsed.Symbol);
        Assert.Equal("okx", parsed.ExchangeId);
    }

    [Fact]
    public void ForwardReturn_JoinsLaterMarkPriceOnSyntheticTimeline()
    {
        DateTime t0 = new DateTime(2026, 7, 1, 10, 0, 0, DateTimeKind.Utc);
        var series = new List<PumpDumpMetricsSnapshot>
        {
            MakeSnap("ETH/USDT", "binance", t0, 1000m),
            MakeSnap("ETH/USDT", "binance", t0.AddMinutes(30), 1010m),
            MakeSnap("ETH/USDT", "binance", t0.AddMinutes(60), 1100m),
            MakeSnap("ETH/USDT", "binance", t0.AddMinutes(240), 1200m)
        };

        Assert.True(PumpDumpCalibrationLogic.TryComputeForwardReturn(
            series[0], series, PumpDumpCalibrationLogic.Horizon60Min, out decimal ret60, out PumpDumpMetricsSnapshot? fut60));
        Assert.NotNull(fut60);
        Assert.Equal(t0.AddMinutes(60), fut60!.ObservedAtUtc);
        Assert.Equal(10m, ret60); // 1000 → 1100

        Assert.True(PumpDumpCalibrationLogic.TryComputeForwardReturn(
            series[0], series, PumpDumpCalibrationLogic.Horizon240Min, out decimal ret240, out PumpDumpMetricsSnapshot? fut240));
        Assert.Equal(t0.AddMinutes(240), fut240!.ObservedAtUtc);
        Assert.Equal(20m, ret240); // 1000 → 1200

        Assert.False(PumpDumpCalibrationLogic.TryComputeForwardReturn(
            series[3], series, PumpDumpCalibrationLogic.Horizon60Min, out _, out _));
    }

    [Fact]
    public void Calibrate_HitRateAggregation_ByPatternBiasExchange()
    {
        DateTime t0 = new DateTime(2026, 7, 2, 8, 0, 0, DateTimeKind.Utc);

        // Short-squeeze (pump) that then rallies → hit
        var pumpNow = MakeSnap("ETH/USDT", "binance", t0, 1000m);
        var pumpLater = MakeSnap("ETH/USDT", "binance", t0.AddMinutes(60), 1030m); // +3%

        // Long-crowding (dump) that then dumps → hit
        var dumpNow = MakeSnap(
            "SOL/USDT", "bybit", t0, 100m,
            funding: 0.0009m, oi: 80_000m, oiChg: 15m, lsAcc: 2.2m, lsTop: 0.75m);
        var dumpLater = MakeSnap(
            "SOL/USDT", "bybit", t0.AddMinutes(60), 96m, // -4%
            funding: 0.0009m, oi: 80_000m, oiChg: 15m, lsAcc: 2.2m, lsTop: 0.75m);

        // Pump setup that fails (flat) → miss
        var missNow = MakeSnap("BTC/USDT", "binance", t0, 50_000m);
        var missLater = MakeSnap("BTC/USDT", "binance", t0.AddMinutes(60), 50_200m); // +0.4% < 1.5%

        var all = new List<PumpDumpMetricsSnapshot>
        {
            pumpNow, pumpLater, dumpNow, dumpLater, missNow, missLater
        };

        PumpDumpCalibrationResult result = PumpDumpCalibrationLogic.Calibrate(
            all,
            PumpDumpCalibrationLogic.Horizon60Min,
            minMovePct: 1.5m);

        Assert.Equal(3, result.Rows.Count); // three signal-time rows with forwards
        Assert.True(result.OverallHitRate >= 0.5m);
        Assert.Contains(result.ByBias, b => b.Key == nameof(PumpDumpBias.PumpLeading) && b.TradeableCount >= 1);
        Assert.Contains(result.ByBias, b => b.Key == nameof(PumpDumpBias.DumpLeading) && b.TradeableCount >= 1);
        Assert.Contains(result.ByExchange, b => b.Key == "binance");
        Assert.Contains(result.ByExchange, b => b.Key == "bybit");
        Assert.Contains(result.ByPattern, b => b.TradeableCount >= 1);
    }

    [Fact]
    public void SweepThresholds_ReturnsBestHitRateConfig()
    {
        DateTime t0 = new DateTime(2026, 7, 3, 9, 0, 0, DateTimeKind.Utc);
        var snaps = new List<PumpDumpMetricsSnapshot>
        {
            MakeSnap("ETH/USDT", "binance", t0, 1000m),
            MakeSnap("ETH/USDT", "binance", t0.AddMinutes(60), 1030m),
            MakeSnap(
                "SOL/USDT", "binance", t0, 100m,
                funding: 0.0009m, oi: 80_000m, oiChg: 15m, lsAcc: 2.2m, lsTop: 0.75m),
            MakeSnap(
                "SOL/USDT", "binance", t0.AddMinutes(60), 96m,
                funding: 0.0009m, oi: 80_000m, oiChg: 15m, lsAcc: 2.2m, lsTop: 0.75m)
        };

        PumpDumpThresholdSweepResult sweep = PumpDumpCalibrationLogic.SweepThresholds(
            snaps,
            PumpDumpCalibrationLogic.Horizon60Min,
            minCompositeScores: new[] { 0.3m, 0.45m, 0.7m },
            extremeFundingAbsValues: new[] { 0.0003m, 0.0005m, 0.001m },
            minMovePct: 1.5m);

        Assert.NotEmpty(sweep.Entries);
        Assert.NotNull(sweep.Best);
        Assert.Equal(sweep.Entries.Max(e => e.HitRate), sweep.Best!.HitRate);
        Assert.Contains(sweep.Entries, e => e.MinCompositeScore == 0.45m && e.ExtremeFundingAbs == 0.0005m);
    }

    [Fact]
    public void Version_CollectorModule_IsSet()
    {
        Assert.Equal("0.1.7", PumpDumpSnapshotArchiveVersion.Version);
        Assert.Equal("PumpDumpSnapshotCollectorBot", PumpDumpSnapshotArchiveVersion.CollectorBotName);
    }
}
