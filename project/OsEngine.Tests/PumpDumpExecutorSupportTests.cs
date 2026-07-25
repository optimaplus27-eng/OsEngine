using System.Globalization;
using OsEngine.Robots.Arbitrage;
using Xunit;

namespace OsEngine.Tests;

public class PumpDumpExecutorSupportTests
{
    private static PumpDumpSignalRecord SamplePumpSignal(DateTime? createdAt = null)
    {
        DateTime created = (createdAt ?? DateTime.UtcNow).ToUniversalTime();
        return new PumpDumpSignalRecord
        {
            Symbol = "ETH/USDT",
            ExchangeId = "binance",
            Bias = nameof(PumpDumpBias.PumpLeading),
            Direction = "Long",
            Pattern = nameof(PumpDumpPatternKind.ShortSqueezeSetup),
            CompositeScore = 0.72m,
            DivScore = 0.25m,
            FundingRate = -0.0008m,
            OiChange24hPct = 12m,
            LsRatioAccounts = 0.55m,
            LsRatioTop = 1.3m,
            MarkPrice = 3000m,
            VolumeSpikeRatio = 1.8m,
            PriceChangePct = 0.4m,
            CreatedAt = created,
            ValidUntilUtc = created.AddMinutes(60)
        };
    }

    [Fact]
    public void SignalCsv_RoundTrip_MatchesLockedSchema()
    {
        PumpDumpSignalRecord original = SamplePumpSignal(DateTime.Parse("2026-07-14T08:00:00Z", CultureInfo.InvariantCulture));
        IReadOnlyList<string> lines = PumpDumpSignalCsvWriter.BuildLines(new[] { original });

        Assert.Equal(PumpDumpSignalCsvWriter.CsvColumns.Length, lines[0].Split(',').Length);

        List<PumpDumpSignalRecord> parsed = PumpDumpSignalCsvParser.ParseLines(lines);

        Assert.Single(parsed);
        Assert.Equal(original.Symbol, parsed[0].Symbol);
        Assert.Equal(original.ExchangeId, parsed[0].ExchangeId);
        Assert.Equal(original.Bias, parsed[0].Bias);
        Assert.Equal(original.Direction, parsed[0].Direction);
        Assert.Equal(original.Pattern, parsed[0].Pattern);
        Assert.Equal(original.CompositeScore, parsed[0].CompositeScore);
        Assert.Equal(original.VolumeSpikeRatio, parsed[0].VolumeSpikeRatio);
        Assert.Equal(original.PriceChangePct, parsed[0].PriceChangePct);
        Assert.False(string.IsNullOrEmpty(PumpDumpSignalCsvParser.BuildFingerprint(parsed)));
    }

    [Fact]
    public void PnlLogic_LongAndShort_Percent()
    {
        Assert.Equal(10m, PumpDumpPnlLogic.CalculatePnlPct(PumpDumpTradeDirection.Long, 100m, 110m));
        Assert.Equal(10m, PumpDumpPnlLogic.CalculatePnlPct(PumpDumpTradeDirection.Short, 100m, 90m));
        Assert.Equal(-5m, PumpDumpPnlLogic.CalculatePnlPct(PumpDumpTradeDirection.Long, 100m, 95m));
    }

    [Fact]
    public void ExitLogic_Triggers_StopLoss_TakeProfit_MaxHold()
    {
        DateTime entry = DateTime.UtcNow;

        Assert.Equal(
            "OnlyClose",
            PumpDumpExitLogic.TryGetExitReason(
                PumpDumpTradeDirection.Long, 0m, entry, entry, 2m, 4m, 48, onlyClose: true));

        string sl = PumpDumpExitLogic.TryGetExitReason(
            PumpDumpTradeDirection.Long, -2.5m, entry, entry, 2m, 4m, 48, onlyClose: false);
        Assert.Contains("stop loss", sl);

        string tp = PumpDumpExitLogic.TryGetExitReason(
            PumpDumpTradeDirection.Long, 5m, entry, entry, 2m, 4m, 48, onlyClose: false);
        Assert.Contains("take profit", tp);

        string hold = PumpDumpExitLogic.TryGetExitReason(
            PumpDumpTradeDirection.Long, 0m, entry, entry.AddHours(50), 2m, 4m, 48, onlyClose: false);
        Assert.Equal("max hold", hold);
    }

    [Fact]
    public void ExitLogic_BiasCollapse_OppositeAndWeakMove()
    {
        PumpDumpSignalRecord entry = SamplePumpSignal();
        DateTime now = DateTime.UtcNow;

        string opposite = PumpDumpExitLogic.TryGetExitReason(
            PumpDumpTradeDirection.Long,
            0m,
            now,
            now,
            new PumpDumpExitOptions
            {
                StopLossPct = 2m,
                TakeProfitPct = 4m,
                MaxHoldHours = 48,
                ExitOnBiasCollapse = true,
                ExitOnWeakMove = true,
                LiveBias = PumpDumpBias.DumpLeading
            },
            entry);
        Assert.Contains("opposite", opposite);

        string weak = PumpDumpExitLogic.TryGetExitReason(
            PumpDumpTradeDirection.Long,
            0m,
            now,
            now,
            new PumpDumpExitOptions
            {
                StopLossPct = 2m,
                TakeProfitPct = 4m,
                MaxHoldHours = 48,
                ExitOnBiasCollapse = true,
                ExitOnWeakMove = true,
                LiveBias = PumpDumpBias.WeakMove
            },
            entry);
        Assert.Contains("WeakMove", weak);
    }

    [Fact]
    public void ConfirmLogic_RequiresCycles()
    {
        PumpDumpSignalRecord signal = SamplePumpSignal();
        string key = PumpDumpConfirmLogic.BuildSignalKey(signal);
        var state = new PumpDumpConfirmState();
        DateTime now = DateTime.UtcNow;

        Assert.Equal(1, PumpDumpConfirmLogic.RegisterCycle(state, key, now));
        Assert.False(PumpDumpConfirmLogic.IsReady(state, 2));
        Assert.Equal(2, PumpDumpConfirmLogic.RegisterCycle(state, key, now));
        Assert.True(PumpDumpConfirmLogic.IsReady(state, 2));
    }

    [Fact]
    public void EntryValidation_AgeAndComposite()
    {
        DateTime now = DateTime.UtcNow;
        PumpDumpSignalRecord fresh = SamplePumpSignal(now.AddMinutes(-5));
        PumpDumpSignalRecord stale = SamplePumpSignal(now.AddMinutes(-30));

        Assert.True(PumpDumpEntryValidationLogic.IsSignalFresh(fresh, now, 10));
        Assert.False(PumpDumpEntryValidationLogic.IsSignalFresh(stale, now, 10));
        Assert.True(PumpDumpEntryValidationLogic.MeetsMinComposite(fresh, 0.45m));
        Assert.False(PumpDumpEntryValidationLogic.MeetsMinComposite(fresh, 0.9m));
        Assert.Equal(PumpDumpTradeDirection.Long, PumpDumpEntryValidationLogic.ResolveTradeDirection(fresh));
    }

    [Fact]
    public void OpenPositionStore_RoundTrip_MultiPosition()
    {
        string botName = $"pd_test_{Guid.NewGuid():N}";
        string dir = Path.GetDirectoryName(PumpDumpOpenPositionStore.BuildPath(botName));
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        try
        {
            PumpDumpSignalRecord signal = SamplePumpSignal();
            var papers = new List<PumpDumpPaperPosition>
            {
                new()
                {
                    UniqueComment = "PD_ETH_1",
                    Symbol = signal.Symbol,
                    ExchangeId = signal.ExchangeId,
                    Direction = PumpDumpTradeDirection.Long,
                    EntryPrice = 3000m,
                    Volume = 0.1m,
                    EntryUtc = signal.CreatedAt,
                    EntrySignal = signal,
                    CompositeScoreAtEntry = signal.CompositeScore,
                    BiasAtEntry = signal.Bias,
                    PatternAtEntry = signal.Pattern
                },
                new()
                {
                    UniqueComment = "PD_ETH_2",
                    Symbol = "SOL/USDT",
                    ExchangeId = "binance",
                    Direction = PumpDumpTradeDirection.Short,
                    EntryPrice = 150m,
                    Volume = 1m,
                    EntryUtc = signal.CreatedAt,
                    EntrySignal = signal,
                    CompositeScoreAtEntry = 0.6m,
                    BiasAtEntry = nameof(PumpDumpBias.DumpLeading),
                    PatternAtEntry = nameof(PumpDumpPatternKind.LongCrowdingSetup)
                }
            };

            Assert.True(PumpDumpOpenPositionStore.TrySaveAll(papers, new[] { 1.2m, 0.5m }, botName));
            Assert.True(PumpDumpOpenPositionStore.TryLoadAll(botName, out List<PumpDumpPaperPosition> loaded, out List<decimal> peaks));
            Assert.Equal(2, loaded.Count);
            Assert.Equal(2, peaks.Count);
            Assert.Equal("PD_ETH_1", loaded[0].UniqueComment);
            Assert.Equal(PumpDumpTradeDirection.Short, loaded[1].Direction);
            Assert.Equal(1.2m, peaks[0]);

            PumpDumpOpenPositionStore.TryRemove(botName, "PD_ETH_1");
            Assert.True(PumpDumpOpenPositionStore.TryLoadAll(botName, out loaded, out peaks));
            Assert.Single(loaded);
            Assert.Equal("PD_ETH_2", loaded[0].UniqueComment);
        }
        finally
        {
            PumpDumpOpenPositionStore.TryClear(botName);
        }
    }

    [Fact]
    public void VolumeLogic_PaperFallback_ContractCurrency()
    {
        decimal volume = PumpDumpVolumeLogic.ResolveVolume(new PumpDumpVolumeRequest
        {
            VolumeType = "Deposit percent",
            VolumeValue = 100m,
            PriceBestAsk = 100m,
            PriceBestBid = 99m,
            VolumeStep = 0.001m,
            DecimalsVolume = 3,
            PaperFallback = true
        });

        Assert.True(volume > 0m);
    }

    [Fact]
    public void ReentryGuard_BlocksThenPrunes()
    {
        var map = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        DateTime now = DateTime.UtcNow;
        PumpDumpReentryGuard.RegisterClose(map, "ETH/USDT", "binance", now, 60);
        Assert.True(PumpDumpReentryGuard.IsBlocked(map, "ETH/USDT", "binance", now.AddMinutes(10), out string reason));
        Assert.Contains("reentry", reason);

        PumpDumpReentryGuard.Prune(map, now.AddMinutes(61));
        Assert.False(PumpDumpReentryGuard.IsBlocked(map, "ETH/USDT", "binance", now.AddMinutes(61), out _));
    }

    [Fact]
    public void TradFi_FilterManual_AndIsTradFiSymbol()
    {
        List<string> filtered = SmartMoneyTradFiLogic.FilterOutTradFiCoins(
            new[] { "BTC/USDT", "TSLA/USDT", "ETH/USDT" },
            skipTradFi: true,
            TradFiCoinRegistry.DefaultTradFiCoins,
            null);
        Assert.Contains("BTC/USDT", filtered);
        Assert.Contains("ETH/USDT", filtered);
        Assert.DoesNotContain(filtered, s => s.StartsWith("TSLA", StringComparison.OrdinalIgnoreCase));

        Assert.True(SmartMoneyTradFiLogic.IsTradFiSymbol(
            "TSLA/USDT",
            TradFiCoinRegistry.DefaultTradFiCoins));
        Assert.False(SmartMoneyTradFiLogic.IsTradFiSymbol(
            "BTC/USDT",
            TradFiCoinRegistry.DefaultTradFiCoins));

        Assert.True(TradFiSkipParamLogic.IsSkipOn("On"));
        Assert.False(TradFiSkipParamLogic.IsSkipOn("Off"));
        Assert.True(TradFiSkipParamLogic.IsSkipOn("True")); // legacy bool save
    }

    [Fact]
    public void OpenSlot_HasTradFiHaltSinceUtc()
    {
        var slot = new PumpDumpOpenSlot();
        Assert.Equal(DateTime.MinValue, slot.TradFiHaltSinceUtc);
        slot.TradFiHaltSinceUtc = DateTime.UtcNow;
        Assert.True(slot.TradFiHaltSinceUtc.Year > 1970);
    }
}
