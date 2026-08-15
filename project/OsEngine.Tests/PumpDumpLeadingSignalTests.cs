using OsEngine.Robots.Arbitrage;
using OsEngine.Robots.Arbitrage.FundingSignals;
using Xunit;

namespace OsEngine.Tests;

public class PumpDumpLeadingSignalTests
{
    private static PumpDumpPatternConfig DefaultConfig() => new();

    private static PumpDumpMetricsSnapshot SqueezeSnap() => new()
    {
        Symbol = "ETH/USDT",
        ExchangeId = "binance",
        MarkPrice = 3000m,
        OpenInterest = 20_000m,
        Volume24h = 500_000_000m,
        FundingRate = -0.0008m,
        OiChangePct = 12m,
        LsRatioAccounts = 0.55m,
        LsRatioTop = 1.3m,
        PriceChangePct = 0.4m,
        VolumeSpikeRatio = 1.8m,
        ObservedAtUtc = DateTime.UtcNow
    };

    private static PumpDumpMetricsSnapshot LongCrowdSnap() => new()
    {
        Symbol = "SOL/USDT",
        ExchangeId = "binance",
        MarkPrice = 150m,
        OpenInterest = 80_000m,
        Volume24h = 400_000_000m,
        FundingRate = 0.0009m,
        OiChangePct = 15m,
        LsRatioAccounts = 2.2m,
        LsRatioTop = 0.75m,
        PriceChangePct = 0.8m,
        VolumeSpikeRatio = 2.0m,
        ObservedAtUtc = DateTime.UtcNow
    };

    [Fact]
    public void Version_IsSet()
    {
        Assert.Equal("0.5.4", PumpDumpLeadingSignalVersion.Version);
        Assert.Equal("0.4.2", PumpDumpLeadingSignalVersion.ScannerVersion);
        Assert.Equal("0.5.4", PumpDumpLeadingSignalVersion.ExecutorVersion);
        Assert.Equal("PumpDumpLeadingSignal", PumpDumpLeadingSignalVersion.ModuleName);
        Assert.Equal("PumpDumpLeadingScannerBot", PumpDumpLeadingSignalVersion.ScannerBotName);
        Assert.Equal("PumpDumpLeadingExecutorBot", PumpDumpLeadingSignalVersion.ExecutorBotName);
    }

    [Fact]
    public void DetectPatterns_ShortSqueeze_WhenOiUpFundingNegCrowdedShorts()
    {
        List<PumpDumpPatternKind> patterns = PumpDumpLeadingSignalLogic.DetectPatterns(SqueezeSnap(), DefaultConfig());

        Assert.Contains(PumpDumpPatternKind.ShortSqueezeSetup, patterns);
        Assert.Contains(PumpDumpPatternKind.SmartMoneyConfirm, patterns);
    }

    [Fact]
    public void Evaluate_ShortSqueeze_ReturnsPumpLeading()
    {
        PumpDumpSignalResult result = PumpDumpLeadingSignalLogic.Evaluate(SqueezeSnap());

        Assert.Equal(PumpDumpBias.PumpLeading, result.Bias);
        Assert.Equal(PumpDumpPatternKind.ShortSqueezeSetup, result.PrimaryPattern);
        Assert.True(result.IsTradeable);
        Assert.True(result.CompositeScore >= 0.45m);
    }

    [Fact]
    public void Evaluate_LongCrowding_ReturnsDumpLeading()
    {
        PumpDumpSignalResult result = PumpDumpLeadingSignalLogic.Evaluate(LongCrowdSnap());

        Assert.Equal(PumpDumpBias.DumpLeading, result.Bias);
        Assert.True(
            result.PrimaryPattern == PumpDumpPatternKind.LongCrowdingSetup
            || result.PrimaryPattern == PumpDumpPatternKind.DistributionSetup);
        Assert.True(result.IsTradeable);
    }

    [Fact]
    public void DetectPatterns_Distribution_WhenFlatPriceOiUpFundingPosVolSpike()
    {
        var snap = new PumpDumpMetricsSnapshot
        {
            Symbol = "BTC/USDT",
            ExchangeId = "binance",
            MarkPrice = 100_000m,
            OpenInterest = 50_000m,
            Volume24h = 10_000_000_000m,
            FundingRate = 0.0007m,
            OiChangePct = 8m,
            LsRatioAccounts = 1.2m,
            LsRatioTop = 1.1m,
            PriceChangePct = 0.5m,
            VolumeSpikeRatio = 2.5m
        };

        List<PumpDumpPatternKind> patterns = PumpDumpLeadingSignalLogic.DetectPatterns(snap, DefaultConfig());

        Assert.Contains(PumpDumpPatternKind.DistributionSetup, patterns);
        Assert.Equal(PumpDumpBias.DumpLeading, PumpDumpLeadingSignalLogic.ResolveBias(patterns));
    }

    [Fact]
    public void Evaluate_WeakPumpTrap_WhenPriceUpOiDown()
    {
        var snap = new PumpDumpMetricsSnapshot
        {
            Symbol = "DOGE/USDT",
            ExchangeId = "binance",
            MarkPrice = 0.15m,
            OpenInterest = 80_000_000m,
            Volume24h = 200_000_000m,
            FundingRate = 0.0001m,
            OiChangePct = -8m,
            LsRatioAccounts = 1.1m,
            LsRatioTop = 1.05m,
            PriceChangePct = 4m,
            VolumeSpikeRatio = 0.9m
        };

        PumpDumpSignalResult result = PumpDumpLeadingSignalLogic.Evaluate(snap);

        Assert.Equal(PumpDumpBias.WeakMove, result.Bias);
        Assert.Equal(PumpDumpPatternKind.WeakPumpTrap, result.PrimaryPattern);
        Assert.False(result.IsTradeable);
    }

    [Fact]
    public void Evaluate_WeakDumpCover_WhenPriceDownOiDown()
    {
        var snap = new PumpDumpMetricsSnapshot
        {
            Symbol = "XRP/USDT",
            ExchangeId = "bybit",
            MarkPrice = 0.6m,
            OpenInterest = 20_000_000m,
            Volume24h = 150_000_000m,
            FundingRate = -0.0001m,
            OiChangePct = -6m,
            LsRatioAccounts = 0.95m,
            LsRatioTop = 1.0m,
            PriceChangePct = -3.5m,
            VolumeSpikeRatio = 1.1m
        };

        PumpDumpSignalResult result = PumpDumpLeadingSignalLogic.Evaluate(snap);

        Assert.Equal(PumpDumpBias.WeakMove, result.Bias);
        Assert.Equal(PumpDumpPatternKind.WeakDumpCover, result.PrimaryPattern);
        Assert.False(result.IsTradeable);
    }

    [Fact]
    public void Evaluate_LiquidityFilter_BlocksThinMarkets()
    {
        var snap = SqueezeSnap();
        snap.OpenInterest = 1m;
        snap.MarkPrice = 10m;

        PumpDumpSignalResult result = PumpDumpLeadingSignalLogic.Evaluate(snap);

        Assert.Equal(PumpDumpBias.None, result.Bias);
        Assert.Equal("liquidity filter", result.Reason);
    }

    [Fact]
    public void ResolveBias_Ambiguous_WhenSqueezeAndCrowdingBothPresent()
    {
        List<PumpDumpPatternKind> patterns = new()
        {
            PumpDumpPatternKind.ShortSqueezeSetup,
            PumpDumpPatternKind.LongCrowdingSetup
        };

        Assert.Equal(PumpDumpBias.None, PumpDumpLeadingSignalLogic.ResolveBias(patterns));
    }

    [Fact]
    public void CalculateDivScore_MatchesSmartMoneyFormula()
    {
        decimal div = PumpDumpLeadingSignalLogic.CalculateDivScore(1.5m, 0.8m);
        decimal expected = (decimal)(Math.Log(1.5) - Math.Log(0.8));

        Assert.Equal(expected, div);
    }

    [Fact]
    public void FromFundingRow_MapsMetrics()
    {
        var row = new FundingMetricsRow
        {
            Symbol = "BTC/USDT",
            ExchangeId = "binance",
            MarkPrice = 100_000m,
            FundingRate = 0.0002m,
            OpenInterest = 40_000m,
            Volume24h = 5_000_000_000m,
            OiChange24hPct = 7.5m,
            LsRatioAccounts = 1.4m,
            LsRatioTop = 1.1m
        };

        PumpDumpMetricsSnapshot snap = PumpDumpMetricsMapper.FromFundingRow(row, priceChangePct: 1.2m, volumeSpikeRatio: 1.6m);

        Assert.NotNull(snap);
        Assert.Equal("BTC/USDT", snap.Symbol);
        Assert.Equal(7.5m, snap.OiChangePct);
        Assert.Equal(1.2m, snap.PriceChangePct);
        Assert.Equal(1.6m, snap.VolumeSpikeRatio);
    }

    [Fact]
    public void RankTradeable_OrdersByCompositeScoreDescending()
    {
        var weak = SqueezeSnap();
        weak.Symbol = "AAA/USDT";
        weak.FundingRate = -0.00055m;
        weak.OiChangePct = 6m;
        weak.VolumeSpikeRatio = 1.5m;

        var strong = SqueezeSnap();
        strong.Symbol = "BBB/USDT";
        strong.FundingRate = -0.0015m;
        strong.OiChangePct = 25m;
        strong.VolumeSpikeRatio = 3m;

        List<PumpDumpSignalResult> ranked = PumpDumpLeadingSignalLogic.RankTradeable(new[] { weak, strong });

        Assert.True(ranked.Count >= 1);
        Assert.True(ranked[0].CompositeScore >= ranked[^1].CompositeScore);
    }

    [Fact]
    public void LabelEvent_PumpHit_WhenForwardReturnPositive()
    {
        PumpDumpEventStudyRow labeled = PumpDumpLeadingSignalLogic.LabelEvent(SqueezeSnap(), forwardReturnPct: 3.2m);

        Assert.True(labeled.Signal.IsTradeable);
        Assert.True(labeled.LabelHit);
    }

    [Fact]
    public void LabelEvent_DumpMiss_WhenForwardReturnWrongSide()
    {
        PumpDumpEventStudyRow labeled = PumpDumpLeadingSignalLogic.LabelEvent(LongCrowdSnap(), forwardReturnPct: 2.0m);

        Assert.True(labeled.Signal.IsTradeable);
        Assert.False(labeled.LabelHit);
    }

    [Fact]
    public void HitRate_ComputesFractionOfTradeableHits()
    {
        var rows = new List<PumpDumpEventStudyRow>
        {
            PumpDumpLeadingSignalLogic.LabelEvent(SqueezeSnap(), 4m),
            PumpDumpLeadingSignalLogic.LabelEvent(LongCrowdSnap(), -3m),
            PumpDumpLeadingSignalLogic.LabelEvent(LongCrowdSnap(), 2m)
        };

        decimal hitRate = PumpDumpLeadingSignalLogic.HitRate(rows);

        Assert.Equal(2m / 3m, hitRate);
    }

    [Theory]
    [InlineData(0, 100)]
    [InlineData(1000, 0)]
    public void HasMinLiquidity_False_WhenOiOrPriceZero(decimal oi, decimal price)
    {
        var snap = SqueezeSnap();
        snap.OpenInterest = oi;
        snap.MarkPrice = price;
        var config = DefaultConfig();
        config.MinOpenInterestUsdt = 1_000_000m;

        Assert.False(PumpDumpLeadingSignalLogic.HasMinLiquidity(snap, config));
    }

    [Fact]
    public void Evaluate_LowScore_FilteredToNone()
    {
        var snap = SqueezeSnap();
        snap.FundingRate = -0.00051m;
        snap.OiChangePct = 5.1m;
        snap.LsRatioAccounts = 0.69m;
        snap.VolumeSpikeRatio = 1.0m;
        snap.LsRatioTop = 0.7m;

        var config = DefaultConfig();
        config.MinCompositeScore = 0.95m;

        PumpDumpSignalResult result = PumpDumpLeadingSignalLogic.Evaluate(snap, config);

        Assert.Equal(PumpDumpBias.None, result.Bias);
        Assert.Contains("score", result.Reason);
    }

    [Fact]
    public void Csv_Roundtrip_PreservesLockedSchemaFields()
    {
        var original = new PumpDumpSignalRecord
        {
            Symbol = "ETH/USDT",
            ExchangeId = "binance",
            Bias = "PumpLeading",
            Direction = "Long",
            Pattern = "ShortSqueezeSetup",
            CompositeScore = 0.62m,
            DivScore = 0.25m,
            FundingRate = -0.0008m,
            OiChange24hPct = 12m,
            LsRatioAccounts = 0.55m,
            LsRatioTop = 1.3m,
            MarkPrice = 3000m,
            VolumeSpikeRatio = 1.8m,
            PriceChangePct = 0.4m,
            CreatedAt = new DateTime(2026, 7, 14, 8, 0, 0, DateTimeKind.Utc),
            ValidUntilUtc = new DateTime(2026, 7, 14, 9, 0, 0, DateTimeKind.Utc)
        };

        IReadOnlyList<string> lines = PumpDumpSignalCsvWriter.BuildLines(new[] { original });
        Assert.Equal(
            "symbol,exchange,bias,direction,pattern,composite_score,div_score,funding_rate,oi_24h_change,ls_ratio_accounts,ls_ratio_top,mark_price,volume_spike_ratio,price_change_pct,created_at,valid_until_utc",
            lines[0]);

        List<PumpDumpSignalRecord> parsed = PumpDumpSignalCsvParser.ParseLines(lines);
        Assert.Single(parsed);
        Assert.Equal(original.Symbol, parsed[0].Symbol);
        Assert.Equal(original.ExchangeId, parsed[0].ExchangeId);
        Assert.Equal(original.Bias, parsed[0].Bias);
        Assert.Equal(original.Direction, parsed[0].Direction);
        Assert.Equal(original.Pattern, parsed[0].Pattern);
        Assert.Equal(original.CompositeScore, parsed[0].CompositeScore);
        Assert.Equal(original.DivScore, parsed[0].DivScore);
        Assert.Equal(original.FundingRate, parsed[0].FundingRate);
        Assert.Equal(original.OiChange24hPct, parsed[0].OiChange24hPct);
        Assert.Equal(original.LsRatioAccounts, parsed[0].LsRatioAccounts);
        Assert.Equal(original.LsRatioTop, parsed[0].LsRatioTop);
        Assert.Equal(original.MarkPrice, parsed[0].MarkPrice);
        Assert.Equal(original.VolumeSpikeRatio, parsed[0].VolumeSpikeRatio);
        Assert.Equal(original.PriceChangePct, parsed[0].PriceChangePct);
        Assert.Equal(original.CreatedAt, parsed[0].CreatedAt);
        Assert.Equal(original.ValidUntilUtc, parsed[0].ValidUntilUtc);
    }

    [Fact]
    public void BuildFingerprint_ChangesWhenCreatedAtChanges()
    {
        var a = new PumpDumpSignalRecord
        {
            Symbol = "BTC/USDT",
            ExchangeId = "binance",
            Bias = "DumpLeading",
            Direction = "Short",
            Pattern = "LongCrowdingSetup",
            CompositeScore = 0.5m,
            CreatedAt = new DateTime(2026, 7, 14, 8, 0, 0, DateTimeKind.Utc)
        };
        var b = new PumpDumpSignalRecord
        {
            Symbol = a.Symbol,
            ExchangeId = a.ExchangeId,
            Bias = a.Bias,
            Direction = a.Direction,
            Pattern = a.Pattern,
            CompositeScore = a.CompositeScore,
            CreatedAt = a.CreatedAt.AddMinutes(1)
        };

        string fp1 = PumpDumpSignalCsvParser.BuildFingerprint(new[] { a });
        string fp2 = PumpDumpSignalCsvParser.BuildFingerprint(new[] { b });

        Assert.False(string.IsNullOrEmpty(fp1));
        Assert.NotEqual(fp1, fp2);
    }

    [Fact]
    public void BuildRecordsFromFundingRows_MapsTradeableSqueeze()
    {
        var row = new FundingMetricsRow
        {
            Symbol = "ETH/USDT",
            ExchangeId = "binance",
            MarkPrice = 3000m,
            OpenInterest = 20_000m,
            Volume24h = 500_000_000m,
            FundingRate = -0.0008m,
            OiChange24hPct = 12m,
            LsRatioAccounts = 0.55m,
            LsRatioTop = 1.3m
        };

        DateTime now = new DateTime(2026, 7, 14, 10, 0, 0, DateTimeKind.Utc);
        var config = DefaultConfig();
        config.SignalTtlMinutes = 45;

        List<PumpDumpSignalRecord> records = PumpDumpSignalRecordBuilder.BuildRecordsFromFundingRows(
            new[] { row },
            config,
            now,
            priceChangePct: 0.4m,
            volumeSpikeRatio: 1.8m);

        Assert.Single(records);
        Assert.Equal("PumpLeading", records[0].Bias);
        Assert.Equal("Long", records[0].Direction);
        Assert.Equal("ShortSqueezeSetup", records[0].Pattern);
        Assert.Equal(now, records[0].CreatedAt);
        Assert.Equal(now.AddMinutes(45), records[0].ValidUntilUtc);
        Assert.Equal(1.8m, records[0].VolumeSpikeRatio);
        Assert.Equal(0.4m, records[0].PriceChangePct);
    }

    [Fact]
    public void TryBuildRecord_ReturnsNull_WhenNotTradeable()
    {
        PumpDumpSignalResult weak = PumpDumpLeadingSignalLogic.Evaluate(new PumpDumpMetricsSnapshot
        {
            Symbol = "DOGE/USDT",
            ExchangeId = "binance",
            MarkPrice = 0.15m,
            OpenInterest = 80_000_000m,
            FundingRate = 0.0001m,
            OiChangePct = -8m,
            LsRatioAccounts = 1.1m,
            LsRatioTop = 1.05m,
            PriceChangePct = 4m,
            VolumeSpikeRatio = 0.9m
        });

        Assert.False(weak.IsTradeable);
        Assert.Null(PumpDumpSignalRecordBuilder.TryBuildRecord(SqueezeSnap(), weak, DateTime.UtcNow));
    }

    [Fact]
    public void BiasToDirection_MapsLeadingBiases()
    {
        Assert.Equal("Long", PumpDumpSignalRecordBuilder.BiasToDirection(PumpDumpBias.PumpLeading));
        Assert.Equal("Short", PumpDumpSignalRecordBuilder.BiasToDirection(PumpDumpBias.DumpLeading));
        Assert.Equal(string.Empty, PumpDumpSignalRecordBuilder.BiasToDirection(PumpDumpBias.WeakMove));
    }

    [Fact]
    public void ScannerSchedule_StaggersSmAndPdSlots()
    {
        var now = new DateTime(2026, 7, 28, 10, 0, 5, DateTimeKind.Utc);
        Assert.True(ScannerScheduleLogic.IsScanSlotDue(
            now, DateTime.MinValue, 15, ScannerScheduleLogic.DefaultSmartMoneyPhaseOffsetMin));
        Assert.False(ScannerScheduleLogic.IsScanSlotDue(
            now, DateTime.MinValue, 15, ScannerScheduleLogic.DefaultPumpDumpPhaseOffsetMin));

        var pdSlot = new DateTime(2026, 7, 28, 10, 7, 5, DateTimeKind.Utc);
        Assert.False(ScannerScheduleLogic.IsScanSlotDue(
            pdSlot, DateTime.MinValue, 15, ScannerScheduleLogic.DefaultSmartMoneyPhaseOffsetMin));
        Assert.True(ScannerScheduleLogic.IsScanSlotDue(
            pdSlot, DateTime.MinValue, 15, ScannerScheduleLogic.DefaultPumpDumpPhaseOffsetMin));

        var snapSlot = new DateTime(2026, 7, 28, 10, 12, 5, DateTimeKind.Utc);
        Assert.True(ScannerScheduleLogic.IsScanSlotDue(
            snapSlot, DateTime.MinValue, 15, ScannerScheduleLogic.DefaultPumpDumpSnapshotPhaseOffsetMin));
        Assert.Equal(12, ScannerScheduleLogic.DefaultPumpDumpSnapshotPhaseOffsetMin);
        // Не соседствует с PD :07 (было :08 → pile-up Bitget L/S).
        Assert.False(ScannerScheduleLogic.IsScanSlotDue(
            new DateTime(2026, 7, 28, 10, 8, 5, DateTimeKind.Utc),
            DateTime.MinValue,
            15,
            ScannerScheduleLogic.DefaultPumpDumpSnapshotPhaseOffsetMin));

        // Анти-дребезг: раньше interval — нельзя; ровно на следующем слоте — можно
        Assert.False(ScannerScheduleLogic.IsScanSlotDue(
            now.AddMinutes(14), now, 15, 0));
        Assert.True(ScannerScheduleLogic.IsScanSlotDue(
            now.AddMinutes(15), now, 15, 0));

        Assert.Equal(7, ScannerScheduleLogic.NormalizePhaseOffset(22, 15));
        Assert.Contains(":00", ScannerScheduleLogic.FormatSlotHint(15, 0));
        Assert.Contains(":07", ScannerScheduleLogic.FormatSlotHint(15, 7));
    }
}
