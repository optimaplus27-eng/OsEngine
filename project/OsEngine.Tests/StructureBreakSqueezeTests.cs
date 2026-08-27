using System.Globalization;
using OsEngine.Robots.Arbitrage;
using OsEngine.Robots.Arbitrage.FundingSignals;
using Xunit;

namespace OsEngine.Tests;

public class StructureBreakSqueezeTests
{
    private static StructureBreakConfig DefaultConfig() => new();

    private static StructureBreakBar Bar(
        decimal open,
        decimal high,
        decimal low,
        decimal close,
        decimal volume = 1m,
        DateTime? time = null)
    {
        return new StructureBreakBar
        {
            TimeUtc = time ?? DateTime.UtcNow,
            Open = open,
            High = high,
            Low = low,
            Close = close,
            Volume = volume
        };
    }

    private static StructureBreakOverheatSnapshot LongSqueezeSnap() => new()
    {
        Symbol = "SOL/USDT",
        ExchangeId = "binance",
        MarkPrice = 150m,
        OpenInterestUsdt = 80_000_000m,
        Volume24hUsdt = 400_000_000m,
        FundingRate = 0.0009m,
        OiChange24hPct = 12m,
        OiChange4hPct = 5m,
        PriceChangePct = 6m,
        VolumeSpikeRatio = 2.0m,
        ExtremeBarWickPct = 0.20m,
        LsRatioAccounts = 2.2m,
        LsRatioTop = 0.9m,
        SpreadBps = 2m
    };

    private static StructureBreakOverheatSnapshot ShortSqueezeSnap() => new()
    {
        Symbol = "ETH/USDT",
        ExchangeId = "binance",
        MarkPrice = 3000m,
        OpenInterestUsdt = 60_000_000m,
        Volume24hUsdt = 500_000_000m,
        FundingRate = -0.0008m,
        OiChange24hPct = 10m,
        OiChange4hPct = 6m,
        PriceChangePct = -5m,
        VolumeSpikeRatio = 1.9m,
        ExtremeBarWickPct = 0.25m,
        LsRatioAccounts = 0.55m,
        LsRatioTop = 1.3m,
        SpreadBps = 3m
    };

    [Fact]
    public void Version_AndCsvPath_AreIsolatedFromSiblingBots()
    {
        Assert.Equal("0.4.2", StructureBreakSqueezeVersion.Version);
        Assert.Equal("0.3.2", StructureBreakSqueezeVersion.ScannerVersion);
        Assert.Equal("0.4.1", StructureBreakSqueezeVersion.ExecutorVersion);
        Assert.Equal("StructureBreakSqueezeScannerBot", StructureBreakSqueezeVersion.ScannerBotName);
        Assert.Equal("StructureBreakSqueezeExecutorBot", StructureBreakSqueezeVersion.ExecutorBotName);
        Assert.Equal("SBS_", StructureBreakSqueezeVersion.UniqueCommentPrefix);
        Assert.Equal(
            "structure_break_signals.csv",
            Path.GetFileName(StructureBreakSqueezeVersion.DefaultSignalsPath));
        Assert.False(StructureBreakSignalCsvParser.IsForeignSignalsPath(
            StructureBreakSqueezeVersion.DefaultSignalsPath));
        Assert.True(StructureBreakSignalCsvParser.IsForeignSignalsPath(
            @"C:\FundingArbitrageSignalsBot\data\signals\pump_dump_signals.csv"));
        Assert.True(StructureBreakSignalCsvParser.IsForeignSignalsPath(
            @"C:\FundingArbitrageSignalsBot\data\signals\smart_money_signals.csv"));
        Assert.True(StructureBreakSignalCsvParser.IsForeignSignalsPath(
            @"C:\FundingArbitrageSignalsBot\data\signals\current.csv"));
    }

    [Fact]
    public void Frvp_PocAndVa_FromTenPriceLevels()
    {
        decimal[] volumes = { 5m, 5m, 10m, 20m, 40m, 80m, 40m, 20m, 10m, 5m };
        var bars = new List<StructureBreakBar>();
        for (int i = 0; i < volumes.Length; i++)
        {
            decimal px = 100m + i;
            bars.Add(Bar(px, px, px, px, volumes[i]));
        }

        StructureBreakVolumeProfile profile = StructureBreakVolumeProfileLogic.Build(
            bars,
            DefaultConfig(),
            atr: 5m,
            tickSize: 1m);

        Assert.True(profile.IsValid);
        Assert.Equal(105.5m, profile.Poc);
        Assert.True(profile.VaVolumeRatio >= 0.70m);
        Assert.True(profile.Val <= profile.Poc);
        Assert.True(profile.Vah >= profile.Poc);
        Assert.True(profile.Val < profile.Vah);
        Assert.Contains(profile.LvnPrices, p => p <= 101m);
    }

    [Fact]
    public void Frvp_WaveTooNarrow_IsInvalid()
    {
        var bars = new[]
        {
            Bar(100m, 100.2m, 100m, 100.1m, 10m),
            Bar(100.1m, 100.3m, 100.1m, 100.2m, 10m)
        };

        StructureBreakVolumeProfile profile = StructureBreakVolumeProfileLogic.Build(
            bars,
            DefaultConfig(),
            atr: 5m,
            tickSize: 0.1m);

        Assert.False(profile.IsValid);
        Assert.Equal("wave too narrow", profile.Reason);
    }

    [Fact]
    public void Swing_FractalN2_SignificantOnlyIfAmplitudeMeetsAtr()
    {
        decimal atr = 5m;
        var config = DefaultConfig();
        config.FractalN = 2;
        config.SwingAtrMult = 1.0m;

        var wide = new List<StructureBreakBar>
        {
            Bar(100, 101, 99, 100),
            Bar(99, 100, 97, 98),
            Bar(98, 99, 90, 91),
            Bar(91, 93, 90.5m, 92),
            Bar(92, 94, 91, 93),
            Bar(93, 110, 92, 108),
            Bar(108, 120, 107, 118),
            Bar(118, 119, 110, 112),
            Bar(112, 113, 108, 109),
            Bar(109, 110, 107, 108)
        };

        List<StructureBreakSwing> wideSwings = StructureBreakSwingLogic.FindSwings(wide, config, atr);
        StructureBreakSwing wideLow = Assert.Single(wideSwings, s => !s.IsHigh);
        StructureBreakSwing wideHigh = Assert.Single(wideSwings, s => s.IsHigh);
        Assert.Equal(90m, wideLow.Price);
        Assert.True(wideLow.IsSignificant);
        Assert.Equal(120m, wideHigh.Price);
        Assert.True(wideHigh.IsSignificant);

        var tiny = new List<StructureBreakBar>
        {
            Bar(100, 101, 99, 100),
            Bar(99, 100, 97, 98),
            Bar(98, 99, 90, 91),
            Bar(91, 92, 90.5m, 91.5m),
            Bar(91.5m, 93, 91, 92),
            Bar(92, 94, 91.5m, 93),
            Bar(93, 94.5m, 92.5m, 94),
            Bar(94, 94.2m, 93, 93.5m),
            Bar(93.5m, 94, 92.5m, 93),
            Bar(93, 93.5m, 92, 92.5m)
        };

        List<StructureBreakSwing> tinySwings = StructureBreakSwingLogic.FindSwings(tiny, config, atr);
        StructureBreakSwing tinyLow = Assert.Single(tinySwings, s => !s.IsHigh);
        StructureBreakSwing tinyHigh = Assert.Single(tinySwings, s => s.IsHigh);
        Assert.True(tinyLow.IsSignificant);
        Assert.Equal(94.5m, tinyHigh.Price);
        Assert.False(tinyHigh.IsSignificant);
    }

    [Fact]
    public void Mss_BodyClose_NotWick()
    {
        var config = DefaultConfig();
        decimal lh = 100m;
        decimal atr = 2m;

        StructureBreakBar wickOnly = Bar(open: 99m, high: 101m, low: 98.5m, close: 99.2m);
        Assert.True(StructureBreakMssLogic.IsWickOnlyLong(wickOnly, lh));
        Assert.False(StructureBreakMssLogic.IsLongMss(wickOnly, lh, atr, config));

        StructureBreakBar bodyClose = Bar(open: 99.5m, high: 102m, low: 99.2m, close: 101.6m);
        Assert.False(StructureBreakMssLogic.IsWickOnlyLong(bodyClose, lh));
        Assert.True(StructureBreakMssLogic.IsLongMss(bodyClose, lh, atr, config));
    }

    [Fact]
    public void Mss_Short_WickOnly_IsFalse()
    {
        var config = DefaultConfig();
        decimal hl = 100m;
        StructureBreakBar wick = Bar(open: 101m, high: 101.5m, low: 99m, close: 100.4m);
        Assert.True(StructureBreakMssLogic.IsWickOnlyShort(wick, hl));
        Assert.False(StructureBreakMssLogic.IsShortMss(wick, hl, atrLtf: 2m, config));

        StructureBreakBar body = Bar(open: 100.8m, high: 101m, low: 97.5m, close: 98.2m);
        Assert.True(StructureBreakMssLogic.IsShortMss(body, hl, atrLtf: 2m, config));
    }

    [Fact]
    public void Mss_ReclaimCancels_DoesNotArm()
    {
        StructureBreakState state = StructureBreakState.WaveReady;
        state = StructureBreakStateMachine.OnMssDetected(state);
        Assert.Equal(StructureBreakState.MssPending, state);

        decimal lh = 100m;
        StructureBreakBar reclaim = Bar(open: 101m, high: 101.5m, low: 98.5m, close: 99.2m);
        Assert.True(StructureBreakMssLogic.IsLongReclaim(reclaim, lh));

        state = StructureBreakStateMachine.OnReclaim(state);
        Assert.Equal(StructureBreakState.WaveReady, state);

        state = StructureBreakStateMachine.OnOiConfirm(state);
        Assert.Equal(StructureBreakState.WaveReady, state);
        Assert.False(StructureBreakStateMachine.ShouldWriteToCsv(state));
    }

    [Fact]
    public void Overheat_Quadrant_PriceUpOiDown_IsCoveringNotShort()
    {
        StructureBreakOverheatSnapshot snap = LongSqueezeSnap();
        snap.PriceChangePct = 5m;
        snap.OiChange24hPct = -8m;
        snap.OiChange4hPct = -4m;
        snap.FundingRate = 0.0008m;
        snap.LsRatioAccounts = 1.8m;

        StructureBreakOverheatResult result = StructureBreakOverheatLogic.Evaluate(snap, DefaultConfig());

        Assert.Equal(StructureBreakQuadrant.PriceUpOiDown, result.Quadrant);
        Assert.False(result.IsOverheat);
        Assert.Equal(StructureBreakDirection.None, result.Direction);
        Assert.Equal("covering not crowding", result.Reason);
    }

    [Fact]
    public void Overheat_NeedsLs_AccountsNeutral_IsNotTradeable()
    {
        StructureBreakOverheatSnapshot snap = LongSqueezeSnap();
        snap.LsRatioAccounts = 1.0m;

        StructureBreakOverheatResult result = StructureBreakOverheatLogic.Evaluate(snap, DefaultConfig());

        Assert.False(result.IsOverheat);
        Assert.Equal("ls not crowded", result.Reason);
    }

    [Fact]
    public void Overheat_LongSqueeze_ReturnsShortDirection()
    {
        StructureBreakOverheatResult result = StructureBreakOverheatLogic.Evaluate(LongSqueezeSnap(), DefaultConfig());

        Assert.True(result.IsOverheat);
        Assert.Equal(StructureBreakDirection.Short, result.Direction);
        Assert.Equal(StructureBreakQuadrant.PriceUpOiUp, result.Quadrant);
        Assert.True(result.Score > 0m);
    }

    [Fact]
    public void Overheat_ShortSqueeze_ReturnsLongDirection()
    {
        StructureBreakOverheatResult result = StructureBreakOverheatLogic.Evaluate(ShortSqueezeSnap(), DefaultConfig());

        Assert.True(result.IsOverheat);
        Assert.Equal(StructureBreakDirection.Long, result.Direction);
        Assert.Equal(StructureBreakQuadrant.PriceDownOiUp, result.Quadrant);
    }

    [Fact]
    public void Overheat_FundingFloorZero_AllowsTinyFunding()
    {
        StructureBreakOverheatSnapshot snap = LongSqueezeSnap();
        snap.FundingRate = 0.00005m;

        StructureBreakOverheatResult off = StructureBreakOverheatLogic.Evaluate(snap, DefaultConfig());
        Assert.True(off.IsOverheat);
        Assert.Equal(StructureBreakDirection.Short, off.Direction);

        var on = new StructureBreakConfig { FundingAbsFloor = 0.0004m };
        StructureBreakOverheatResult blocked = StructureBreakOverheatLogic.Evaluate(snap, on);
        Assert.False(blocked.IsOverheat);
        Assert.Equal("funding not extreme", blocked.Reason);
    }

    [Fact]
    public void OiConfirm_TrueMss_DropOrThreePrints()
    {
        var config = DefaultConfig();
        decimal extreme = 1000m;

        Assert.True(StructureBreakOiConfirmLogic.IsDropConfirmed(970m, extreme, config));
        Assert.False(StructureBreakOiConfirmLogic.IsDropConfirmed(980m, extreme, config));

        Assert.True(StructureBreakOiConfirmLogic.HasConsecutiveDrops(new[] { 1000m, 990m, 980m }, 3));
        Assert.False(StructureBreakOiConfirmLogic.HasConsecutiveDrops(new[] { 1000m, 990m, 995m }, 3));

        Assert.True(StructureBreakOiConfirmLogic.IsConfirmed(970m, extreme, new[] { 1000m, 985m }, config));

        StructureBreakState state = StructureBreakStateMachine.OnMssDetected(StructureBreakState.WaveReady);
        state = StructureBreakStateMachine.OnOiConfirm(state);
        Assert.Equal(StructureBreakState.Armed, state);
        Assert.True(StructureBreakStateMachine.ShouldWriteToCsv(state));
    }

    [Fact]
    public void OiConfirm_NewExtreme_Invalidates()
    {
        Assert.True(StructureBreakOiConfirmLogic.IsInvalidated(1010m, 1000m));
        StructureBreakState state = StructureBreakStateMachine.OnOiInvalidated(StructureBreakState.MssPending);
        Assert.Equal(StructureBreakState.Dead, state);
    }

    [Fact]
    public void Rr_SkipWideStop()
    {
        var config = DefaultConfig();
        decimal entry = 100m;
        decimal stop = 94.9m;
        decimal tp1 = StructureBreakRiskLogic.TargetTp1(StructureBreakDirection.Long, entry, stop, config);

        StructureBreakRiskDecision decision = StructureBreakRiskLogic.Evaluate(
            StructureBreakDirection.Long,
            entry,
            stop,
            tp1,
            config);

        Assert.True(decision.StopPct > config.MaxStopPct);
        Assert.False(decision.Accepted);
        Assert.Equal("stop too wide", decision.Reason);
        Assert.False(StructureBreakStateMachine.ShouldWriteToCsv(StructureBreakState.MssPending));
    }

    [Fact]
    public void Rr_SkipAfterFees_WhenGrossPassesAndNetDoesNot()
    {
        var config = DefaultConfig();
        decimal entry = 100m;
        decimal stop = 99m;
        decimal tp1 = 101.60m;

        decimal gross = StructureBreakRiskLogic.RrGross(StructureBreakDirection.Long, entry, stop, tp1);
        decimal net = StructureBreakRiskLogic.RrAfterFees(
            StructureBreakDirection.Long,
            entry,
            stop,
            tp1,
            config);

        Assert.True(gross >= 1.5m);
        Assert.True(net < 1.5m);

        StructureBreakRiskDecision decision = StructureBreakRiskLogic.Evaluate(
            StructureBreakDirection.Long,
            entry,
            stop,
            tp1,
            config);

        Assert.False(decision.Accepted);
        Assert.Equal("rr after fees", decision.Reason);
        Assert.Equal(net, decision.RrAfterFees);
    }

    [Fact]
    public void LimitTtl_Dead_SetsCooldown()
    {
        var config = DefaultConfig();
        DateTime armedAt = new(2026, 8, 25, 12, 0, 0, DateTimeKind.Utc);
        DateTime now = armedAt.AddMinutes(91);

        StructureBreakStateTransition transition = StructureBreakStateMachine.OnArmedTtl(
            StructureBreakState.Armed,
            armedAt,
            now,
            config);

        Assert.Equal(StructureBreakState.Dead, transition.State);
        Assert.Equal("entry ttl", transition.Reason);
        Assert.Equal(now.AddMinutes(180), transition.CooldownUntilUtc);

        StructureBreakStateTransition stillArmed = StructureBreakStateMachine.OnArmedTtl(
            StructureBreakState.Armed,
            armedAt,
            armedAt.AddMinutes(89),
            config);
        Assert.Equal(StructureBreakState.Armed, stillArmed.State);
    }

    [Fact]
    public void Csv_Roundtrip_PreservesLevelsAndTtl()
    {
        var original = new StructureBreakSignalRecord
        {
            Symbol = "ETH/USDT",
            ExchangeId = "binance",
            Direction = "Short",
            WaveStartUtc = new DateTime(2026, 8, 24, 8, 0, 0, DateTimeKind.Utc),
            ExtremeUtc = new DateTime(2026, 8, 25, 10, 0, 0, DateTimeKind.Utc),
            ExtremePx = 3500m,
            Poc = 3420.5m,
            Vah = 3460m,
            Val = 3380m,
            MssLevel = 3440m,
            StopPx = 3510m,
            Tp1Px = 3380m,
            Tp2Px = 3300m,
            OiAtExtreme = 12_000_000m,
            Funding = 0.0009m,
            LsAccounts = 1.9m,
            Score = 0.62m,
            CreatedAt = new DateTime(2026, 8, 25, 12, 0, 0, DateTimeKind.Utc),
            ValidUntilUtc = new DateTime(2026, 8, 25, 13, 30, 0, DateTimeKind.Utc)
        };

        IReadOnlyList<string> lines = StructureBreakSignalCsvWriter.BuildLines(new[] { original });
        Assert.Equal(string.Join(",", StructureBreakSignalCsvWriter.CsvColumns), lines[0]);

        List<StructureBreakSignalRecord> parsed = StructureBreakSignalCsvParser.ParseLines(lines);
        Assert.Single(parsed);
        Assert.Equal(original.Symbol, parsed[0].Symbol);
        Assert.Equal(original.ExchangeId, parsed[0].ExchangeId);
        Assert.Equal(original.Direction, parsed[0].Direction);
        Assert.Equal(original.WaveStartUtc, parsed[0].WaveStartUtc);
        Assert.Equal(original.ExtremeUtc, parsed[0].ExtremeUtc);
        Assert.Equal(original.ExtremePx, parsed[0].ExtremePx);
        Assert.Equal(original.Poc, parsed[0].Poc);
        Assert.Equal(original.Vah, parsed[0].Vah);
        Assert.Equal(original.Val, parsed[0].Val);
        Assert.Equal(original.MssLevel, parsed[0].MssLevel);
        Assert.Equal(original.StopPx, parsed[0].StopPx);
        Assert.Equal(original.Tp1Px, parsed[0].Tp1Px);
        Assert.Equal(original.Tp2Px, parsed[0].Tp2Px);
        Assert.Equal(original.OiAtExtreme, parsed[0].OiAtExtreme);
        Assert.Equal(original.Funding, parsed[0].Funding);
        Assert.Equal(original.LsAccounts, parsed[0].LsAccounts);
        Assert.Equal(original.Score, parsed[0].Score);
        Assert.Equal(original.CreatedAt, parsed[0].CreatedAt);
        Assert.Equal(original.ValidUntilUtc, parsed[0].ValidUntilUtc);
    }

    [Fact]
    public void Scanner_WritesOnlyArmed()
    {
        Assert.False(StructureBreakStateMachine.ShouldWriteToCsv(StructureBreakState.OverheatShort));
        Assert.False(StructureBreakStateMachine.ShouldWriteToCsv(StructureBreakState.MssPending));
        Assert.False(StructureBreakStateMachine.ShouldWriteToCsv(StructureBreakState.WaveReady));
        Assert.True(StructureBreakStateMachine.ShouldWriteToCsv(StructureBreakState.Armed));
    }

    [Fact]
    public void Csv_Header_UsesInvariantCultureForDecimals()
    {
        var signal = new StructureBreakSignalRecord
        {
            Symbol = "BTC/USDT",
            ExchangeId = "bybit",
            Direction = "Long",
            Poc = 0.0004m,
            Funding = -0.0008m,
            CreatedAt = DateTime.Parse("2026-08-25T12:00:00Z", CultureInfo.InvariantCulture),
            ValidUntilUtc = DateTime.Parse("2026-08-25T13:30:00Z", CultureInfo.InvariantCulture)
        };

        string line = StructureBreakSignalCsvWriter.BuildLines(new[] { signal })[1];
        Assert.Contains("-0.0008", line);
        Assert.DoesNotContain(",", line.Split(',')[6]);
    }

    [Fact]
    public void FromPumpDump_MapsOiContractsToUsdtLikePdLiquidity()
    {
        var pd = new PumpDumpMetricsSnapshot
        {
            Symbol = "ETH/USDT",
            ExchangeId = "Binance",
            MarkPrice = 3000m,
            OpenInterest = 20_000m,
            Volume24h = 500_000_000m,
            FundingRate = -0.0008m,
            OiChangePct = 12m,
            LsRatioAccounts = 0.55m,
            LsRatioTop = 1.3m,
            PriceChangePct = -5m,
            VolumeSpikeRatio = 1.9m
        };

        StructureBreakOverheatSnapshot mapped = StructureBreakOverheatMapper.FromPumpDump(
            pd,
            new StructureBreakHubEnrichment { OiChange4hPct = 6m, SpreadBps = 3m });

        Assert.NotNull(mapped);
        Assert.Equal("ETH/USDT", mapped.Symbol);
        Assert.Equal("Binance", mapped.ExchangeId);
        Assert.Equal(60_000_000m, mapped.OpenInterestUsdt);
        Assert.Equal(500_000_000m, mapped.Volume24hUsdt);
        Assert.Equal(12m, mapped.OiChange24hPct);
        Assert.Equal(6m, mapped.OiChange4hPct);
        Assert.Equal(-0.0008m, mapped.FundingRate);
        Assert.Equal(3m, mapped.SpreadBps);
        Assert.Equal(PumpDumpLeadingSignalLogic.HasMinLiquidity(pd, new PumpDumpPatternConfig()),
            mapped.OpenInterestUsdt >= new StructureBreakConfig().MinOpenInterestUsdt);
    }

    [Fact]
    public void FromFundingRow_ReusesPumpDumpMapper()
    {
        var row = new FundingMetricsRow
        {
            Symbol = "SOL/USDT",
            ExchangeId = "binance",
            MarkPrice = 150m,
            OpenInterest = 80_000m,
            Volume24h = 400_000_000m,
            FundingRate = 0.0009m,
            OiChange24hPct = 15m,
            LsRatioAccounts = 2.2m,
            LsRatioTop = 0.75m
        };

        PumpDumpMetricsSnapshot pd = PumpDumpMetricsMapper.FromFundingRow(row, priceChangePct: 6m, volumeSpikeRatio: 2m);
        StructureBreakOverheatSnapshot mapped = StructureBreakOverheatMapper.FromFundingRow(
            row,
            priceChangePct: 6m,
            volumeSpikeRatio: 2m);

        Assert.Equal(pd.Symbol, mapped.Symbol);
        Assert.Equal(pd.FundingRate, mapped.FundingRate);
        Assert.Equal(pd.LsRatioAccounts, mapped.LsRatioAccounts);
        Assert.Equal(pd.OiChangePct, mapped.OiChange24hPct);
        Assert.Equal(pd.OpenInterest * pd.MarkPrice, mapped.OpenInterestUsdt);
        Assert.Equal(6m, mapped.PriceChangePct);
        Assert.Equal(2m, mapped.VolumeSpikeRatio);
    }

    [Fact]
    public void EvaluatePumpDump_LongCrowding_IsShortSetup()
    {
        var pd = new PumpDumpMetricsSnapshot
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
            PriceChangePct = 6m,
            VolumeSpikeRatio = 2.0m
        };

        StructureBreakOverheatResult result = StructureBreakOverheatMapper.EvaluatePumpDump(pd);

        Assert.True(result.IsOverheat);
        Assert.Equal(StructureBreakDirection.Short, result.Direction);
        Assert.Equal(StructureBreakQuadrant.PriceUpOiUp, result.Quadrant);
    }

    [Fact]
    public void EvaluatePumpDump_PdSqueezeWithPriceUp_IsNotOverheat()
    {
        var pd = new PumpDumpMetricsSnapshot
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
            VolumeSpikeRatio = 1.8m
        };

        Assert.True(PumpDumpLeadingSignalLogic.Evaluate(pd).IsTradeable);

        StructureBreakOverheatResult result = StructureBreakOverheatMapper.EvaluatePumpDump(pd);

        Assert.False(result.IsOverheat);
        Assert.Equal(StructureBreakDirection.None, result.Direction);
    }

    [Fact]
    public void EvaluateFundingRow_ShortSqueeze_WhenPriceDown()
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

        StructureBreakOverheatResult result = StructureBreakOverheatMapper.EvaluateFundingRow(
            row,
            priceChangePct: -5m,
            volumeSpikeRatio: 1.9m);

        Assert.True(result.IsOverheat);
        Assert.Equal(StructureBreakDirection.Long, result.Direction);
        Assert.Equal(StructureBreakQuadrant.PriceDownOiUp, result.Quadrant);
    }

    [Fact]
    public void FromPumpDump_ClimaxBar_SetsWickAndDoji()
    {
        var pd = new PumpDumpMetricsSnapshot
        {
            Symbol = "BTC/USDT",
            ExchangeId = "binance",
            MarkPrice = 100_000m,
            OpenInterest = 100m,
            Volume24h = 50_000_000m,
            PriceChangePct = 4m,
            VolumeSpikeRatio = 2m
        };

        var climax = new StructureBreakBar
        {
            Open = 100m,
            High = 110m,
            Low = 99m,
            Close = 108m
        };

        StructureBreakOverheatSnapshot mapped = StructureBreakOverheatMapper.FromPumpDump(
            pd,
            new StructureBreakHubEnrichment { ExtremeBar = climax });

        Assert.False(mapped.ExtremeIsDoji);
        Assert.Equal(2m / 11m, mapped.ExtremeBarWickPct);

        var doji = new StructureBreakBar { Open = 100m, High = 100m, Low = 100m, Close = 100m };
        StructureBreakOverheatSnapshot dojiMapped = StructureBreakOverheatMapper.FromPumpDump(
            pd,
            new StructureBreakHubEnrichment { ExtremeBar = doji });
        Assert.True(dojiMapped.ExtremeIsDoji);
        Assert.Equal(1m, dojiMapped.ExtremeBarWickPct);
    }

    [Fact]
    public void SelectOverheatUniverse_RanksAndCaps_WithoutReadingPdCsv()
    {
        var crowd = new PumpDumpMetricsSnapshot
        {
            Symbol = "SOL/USDT",
            ExchangeId = "binance",
            MarkPrice = 150m,
            OpenInterest = 80_000m,
            Volume24h = 400_000_000m,
            FundingRate = 0.0009m,
            OiChangePct = 15m,
            LsRatioAccounts = 2.2m,
            PriceChangePct = 6m,
            VolumeSpikeRatio = 2.0m
        };
        var stronger = new PumpDumpMetricsSnapshot
        {
            Symbol = "BNB/USDT",
            ExchangeId = "binance",
            MarkPrice = 600m,
            OpenInterest = 50_000m,
            Volume24h = 300_000_000m,
            FundingRate = 0.0015m,
            OiChangePct = 25m,
            LsRatioAccounts = 2.8m,
            PriceChangePct = 8m,
            VolumeSpikeRatio = 3.0m
        };
        var covering = new PumpDumpMetricsSnapshot
        {
            Symbol = "DOGE/USDT",
            ExchangeId = "binance",
            MarkPrice = 0.15m,
            OpenInterest = 80_000_000m,
            Volume24h = 200_000_000m,
            FundingRate = 0.0009m,
            OiChangePct = -8m,
            LsRatioAccounts = 1.8m,
            PriceChangePct = 4m,
            VolumeSpikeRatio = 2.0m
        };

        List<StructureBreakOverheatCandidate> universe = StructureBreakOverheatMapper.SelectOverheatUniverse(
            new[] { covering, crowd, stronger },
            new StructureBreakConfig(),
            maxCount: 1);

        Assert.Single(universe);
        Assert.Equal("BNB/USDT", universe[0].Source.Symbol);
        Assert.True(universe[0].Result.IsOverheat);
        Assert.Equal(StructureBreakDirection.Short, universe[0].Result.Direction);
        Assert.False(StructureBreakSignalCsvParser.IsForeignSignalsPath(
            StructureBreakSqueezeVersion.DefaultSignalsPath));
        Assert.DoesNotContain("pump_dump_signals", StructureBreakSqueezeVersion.DefaultSignalsPath);
    }

    [Fact]
    public void EvaluatePumpDump_Null_IsNoInput()
    {
        StructureBreakOverheatResult result = StructureBreakOverheatMapper.EvaluatePumpDump(null);
        Assert.False(result.IsOverheat);
        Assert.Equal("no input", result.Reason);
    }

    [Fact]
    public void Scanner_PhaseOffset_IsFour()
    {
        Assert.Equal(4, ScannerScheduleLogic.DefaultStructureBreakPhaseOffsetMin);
        Assert.Contains(":04", ScannerScheduleLogic.FormatSlotHint(15, 4));
    }

    [Fact]
    public void Scanner_MaxDeepCap_Universe200To40()
    {
        var coins = new List<string>();
        for (int i = 0; i < 200; i++)
        {
            coins.Add("C" + i);
        }

        List<string> capped = StructureBreakScanLimits.CapDeep(coins, 40);
        Assert.Equal(40, capped.Count);
        Assert.Equal("C0", capped[0]);
        Assert.Equal("C39", capped[39]);
    }

    [Fact]
    public void RankByLightOi_TakesHighestOi()
    {
        var light = new Dictionary<string, SmartMoneyLightSnapshot>(StringComparer.OrdinalIgnoreCase)
        {
            ["AAA/USDT"] = new SmartMoneyLightSnapshot { MaxOpenInterestUsdt = 1_000_000m },
            ["BBB/USDT"] = new SmartMoneyLightSnapshot { MaxOpenInterestUsdt = 50_000_000m },
            ["CCC/USDT"] = new SmartMoneyLightSnapshot { MaxOpenInterestUsdt = 9_000_000m }
        };

        List<string> ranked = StructureBreakScanLimits.RankByLightOi(
            new[] { "AAA/USDT", "BBB/USDT", "CCC/USDT" },
            light,
            maxCount: 2);

        Assert.Equal(2, ranked.Count);
        Assert.Equal("BBB/USDT", ranked[0]);
        Assert.Equal("CCC/USDT", ranked[1]);
    }

    [Fact]
    public void KlineParser_BinanceArray_IsChronological()
    {
        const string json =
            "[[1710000000000,\"100\",\"101\",\"99\",\"100.5\",\"1\",\"1710003599999\",\"10\"]," +
            "[1710003600000,\"100.5\",\"102\",\"100\",\"101\",\"2\",\"1710007199999\",\"20\"]]";

        List<StructureBreakBar> bars = StructureBreakKlineParser.Parse(json, "binance");
        Assert.Equal(2, bars.Count);
        Assert.True(bars[0].TimeUtc < bars[1].TimeUtc);
        Assert.Equal(100.5m, bars[0].Close);
        Assert.Equal(10m, bars[0].Volume);
    }

    [Fact]
    public void ClosedBars_DropsIncompleteLast()
    {
        DateTime now = new DateTime(2026, 8, 25, 12, 30, 0, DateTimeKind.Utc);
        var bars = new[]
        {
            Bar(1, 1, 1, 1, 1, now.AddHours(-2)),
            Bar(2, 2, 2, 2, 1, now.AddMinutes(-20))
        };

        List<StructureBreakBar> closed = StructureBreakCandleStats.ClosedBars(bars, 60, now);
        Assert.Single(closed);
        Assert.Equal(1m, closed[0].Close);
    }

    [Fact]
    public void WriteFile_ThrowsOnForeignCsvPath()
    {
        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
            StructureBreakSignalCsvWriter.WriteFile(
                @"C:\FundingArbitrageSignalsBot\data\signals\pump_dump_signals.csv",
                Array.Empty<StructureBreakSignalRecord>()));
        Assert.Contains("cannot write", ex.Message);
    }

    [Fact]
    public void Wave_MssBodyClose_ArmsLong()
    {
        var config = DefaultConfig();
        config.AtrPeriod = 5;
        config.SwingAtrMult = 0.05m;
        config.MaxStopPct = 8m;
        config.MinRr = 0.5m;
        DateTime t0 = new DateTime(2026, 8, 20, 0, 0, 0, DateTimeKind.Utc);
        var htf = new List<StructureBreakBar>();
        for (int i = 0; i < 28; i++)
        {
            decimal px = 100.4m - i * 0.05m;
            decimal high = px + 0.05m;
            decimal low = px - 0.05m;
            if (i == 4)
            {
                high = 101.2m;
                px = 100.9m;
            }

            if (i == 16)
            {
                low = 98.6m;
                px = 98.8m;
            }

            htf.Add(Bar(px, high, low, px, 10m, t0.AddHours(i)));
        }

        var ltf = new List<StructureBreakBar>();
        for (int i = 0; i < 8; i++)
        {
            decimal px = 99m + i * 0.2m;
            ltf.Add(Bar(px, px + 0.1m, px - 0.05m, px + 0.08m, 5m, t0.AddMinutes(i * 5)));
        }

        ltf[7] = Bar(100.9m, 101.8m, 100.8m, 101.5m, 8m, t0.AddMinutes(35));

        var overheat = new StructureBreakOverheatSnapshot
        {
            Symbol = "ETH/USDT",
            ExchangeId = "binance",
            OpenInterestUsdt = 60_000_000m,
            FundingRate = -0.0008m,
            LsRatioAccounts = 0.55m
        };
        var result = new StructureBreakOverheatResult
        {
            IsOverheat = true,
            Direction = StructureBreakDirection.Long,
            Score = 0.6m
        };

        bool armed = StructureBreakWaveLogic.TryBuildArmedSignal(
            htf,
            ltf,
            overheat,
            result,
            new[] { 60_000_000m },
            config,
            t0.AddHours(30),
            out StructureBreakSignalRecord record,
            out StructureBreakState state,
            out string reason);

        Assert.True(armed, reason);
        Assert.Equal(StructureBreakState.Armed, state);
        Assert.Equal("Long", record.Direction);
        Assert.True(StructureBreakStateMachine.ShouldWriteToCsv(state));
        Assert.True(record.StopPx < record.Poc);
    }

    [Fact]
    public async Task BuildArmedFromCandidates_RespectsMaxDeepAndWritesOnlyArmed()
    {
        var config = DefaultConfig();
        config.AtrPeriod = 5;
        config.SwingAtrMult = 0.05m;
        config.MaxStopPct = 8m;
        config.MinRr = 0.5m;
        config.MinVolumeSpikeRatio = 1.1m;
        DateTime now = new DateTime(2026, 8, 25, 18, 0, 0, DateTimeKind.Utc);
        List<StructureBreakBar> htf = BuildPhase3Htf(now);
        List<StructureBreakBar> ltf = BuildPhase3Ltf(now);

        var source = new StubCandleSource(htf, ltf);
        var snap = ShortSqueezeSnap();
        snap.PriceChangePct = -6m;
        snap.VolumeSpikeRatio = 2m;
        var candidate = new StructureBreakOverheatCandidate
        {
            Snapshot = snap,
            Result = new StructureBreakOverheatResult
            {
                IsOverheat = true,
                Direction = StructureBreakDirection.Long,
                Score = 0.7m
            }
        };

        List<StructureBreakSignalRecord> signals = await StructureBreakScanPipeline.BuildArmedFromCandidatesAsync(
            new[] { candidate },
            source,
            config,
            now,
            maxDeepCoins: 40,
            CancellationToken.None);

        foreach (StructureBreakSignalRecord signal in signals)
        {
            Assert.Equal("Long", signal.Direction);
        }
    }

    private static List<StructureBreakBar> BuildPhase3Htf(DateTime now)
    {
        var htf = new List<StructureBreakBar>();
        DateTime start = now.AddHours(-30);
        for (int i = 0; i < 28; i++)
        {
            decimal px = 100.4m - i * 0.05m;
            decimal high = px + 0.05m;
            decimal low = px - 0.05m;
            decimal vol = i == 27 ? 40m : 10m;
            if (i == 4)
            {
                high = 101.2m;
                px = 100.9m;
            }

            if (i == 16)
            {
                low = 98.6m;
                px = 98.8m;
            }

            htf.Add(Bar(px, high, low, px, vol, start.AddHours(i)));
        }

        return htf;
    }

    private static List<StructureBreakBar> BuildPhase3Ltf(DateTime now)
    {
        var ltf = new List<StructureBreakBar>();
        DateTime start = now.AddMinutes(-50);
        for (int i = 0; i < 8; i++)
        {
            decimal px = 99m + i * 0.2m;
            ltf.Add(Bar(px, px + 0.1m, px - 0.05m, px + 0.08m, 5m, start.AddMinutes(i * 5)));
        }

        ltf[7] = Bar(100.9m, 101.8m, 100.8m, 101.5m, 8m, start.AddMinutes(35));
        return ltf;
    }

    private sealed class StubCandleSource : IStructureBreakCandleSource
    {
        private readonly IReadOnlyList<StructureBreakBar> _htf;
        private readonly IReadOnlyList<StructureBreakBar> _ltf;

        public StubCandleSource(IReadOnlyList<StructureBreakBar> htf, IReadOnlyList<StructureBreakBar> ltf)
        {
            _htf = htf;
            _ltf = ltf;
        }

        public Task<IReadOnlyList<StructureBreakBar>> FetchAsync(
            string exchangeId,
            string symbol,
            int timeframeMinutes,
            int limit,
            CancellationToken cancellationToken)
        {
            IReadOnlyList<StructureBreakBar> bars = timeframeMinutes >= 60 ? _htf : _ltf;
            return Task.FromResult(bars);
        }
    }
}
