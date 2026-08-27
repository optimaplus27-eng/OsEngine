using System.Globalization;
using OsEngine.Robots.Arbitrage;
using Xunit;

namespace OsEngine.Tests;

public class StructureBreakSqueezeExecutorTests
{
    private static StructureBreakSignalRecord SampleLong(DateTime? created = null)
    {
        DateTime utc = (created ?? DateTime.UtcNow).ToUniversalTime();
        return new StructureBreakSignalRecord
        {
            Symbol = "SOL/USDT",
            ExchangeId = "binance",
            Direction = "Long",
            Poc = 100m,
            Vah = 102m,
            Val = 98m,
            MssLevel = 99.5m,
            StopPx = 97m,
            Tp1Px = 103m,
            Tp2Px = 105.4m,
            OiAtExtreme = 80_000_000m,
            Funding = -0.0008m,
            LsAccounts = 0.55m,
            Score = 1.2m,
            CreatedAt = utc,
            ValidUntilUtc = utc.AddMinutes(90)
        };
    }

    private static StructureBreakSignalRecord SampleShort(DateTime? created = null)
    {
        DateTime utc = (created ?? DateTime.UtcNow).ToUniversalTime();
        return new StructureBreakSignalRecord
        {
            Symbol = "ETH/USDT",
            ExchangeId = "binance",
            Direction = "Short",
            Poc = 3000m,
            Vah = 3040m,
            Val = 2960m,
            StopPx = 3090m,
            Tp1Px = 2910m,
            Tp2Px = 2838m,
            OiAtExtreme = 60_000_000m,
            Funding = 0.0009m,
            LsAccounts = 2.2m,
            Score = 1.1m,
            CreatedAt = utc,
            ValidUntilUtc = utc.AddMinutes(90)
        };
    }

    [Fact]
    public void UniqueComment_UsesSbsPrefix()
    {
        string comment = StructureBreakUniqueComment.Build("SOL/USDT", DateTime.UtcNow);
        Assert.StartsWith("SBS_", comment, StringComparison.OrdinalIgnoreCase);
        Assert.True(StructureBreakUniqueComment.IsOwn(comment));
        Assert.False(StructureBreakCollisionLogic.IsForeignComment(comment));
    }

    [Fact]
    public void Executor_IgnoresStale()
    {
        DateTime now = DateTime.UtcNow;
        StructureBreakSignalRecord stale = SampleLong(now.AddMinutes(-120));
        stale.ValidUntilUtc = now.AddMinutes(-1);
        Assert.True(StructureBreakEntryValidation.IsStale(stale, now));
        Assert.False(StructureBreakEntryValidation.IsSignalFresh(stale, now, 90));
        Assert.True(StructureBreakEntryValidation.IsSignalFresh(SampleLong(now), now, 90));
    }

    [Fact]
    public void Executor_CollisionSkip_JournalAndPersist()
    {
        Assert.True(StructureBreakCollisionLogic.IsForeignComment("PD_ETH_20260825_120000000_001"));
        Assert.True(StructureBreakCollisionLogic.IsForeignComment("SM_ETH_20260825_120000000_001"));
        Assert.True(StructureBreakCollisionLogic.IsForeignComment("ETH_20260825_120000000_001"));
        Assert.False(StructureBreakCollisionLogic.IsForeignComment("SBS_ETH_20260825_120000000_001"));

        Assert.True(StructureBreakCollisionLogic.HasCollision(
            "ETH/USDT",
            new[] { "PD_ETH_20260825_120000000_001" },
            Array.Empty<string>()));
        Assert.True(StructureBreakCollisionLogic.HasCollision(
            "SOL/USDT",
            Array.Empty<string>(),
            new[] { "SOLUSDT" }));
        Assert.False(StructureBreakCollisionLogic.HasCollision(
            "BTC/USDT",
            new[] { "PD_ETH_20260825_120000000_001" },
            new[] { "SOL/USDT" }));
    }

    [Fact]
    public void Executor_NoOrderWhenOffline()
    {
        Assert.False(StructureBreakOrderGate.ShouldSubmitOrder(paperTrading: false, tabConnected: false));
        Assert.True(StructureBreakOrderGate.ShouldSubmitOrder(paperTrading: false, tabConnected: true));
        Assert.True(StructureBreakOrderGate.ShouldSubmitOrder(paperTrading: true, tabConnected: false));
    }

    [Fact]
    public void Executor_PaperPnl_FillPocThenStopAndTp1()
    {
        DateTime now = DateTime.UtcNow;
        StructureBreakSignalRecord signal = SampleLong(now);
        StructureBreakPaperPosition paper = StructureBreakTradeLogic.CreateWorking(signal, 2m, now);
        Assert.Equal(StructureBreakState.Working, paper.State);
        Assert.StartsWith("SBS_", paper.UniqueComment);

        StructureBreakTradeStep wait = StructureBreakTradeLogic.Tick(paper, 101m, now);
        Assert.False(wait.Filled);
        Assert.Equal(StructureBreakState.Working, paper.State);

        StructureBreakTradeStep fill = StructureBreakTradeLogic.Tick(paper, 100m, now);
        Assert.True(fill.Filled);
        Assert.Equal(StructureBreakState.Open, paper.State);
        Assert.Equal(100m, paper.EntryPrice);

        StructureBreakPaperPosition slPaper = StructureBreakTradeLogic.CreateWorking(signal, 2m, now);
        StructureBreakTradeLogic.Tick(slPaper, 100m, now);
        StructureBreakTradeStep sl = StructureBreakTradeLogic.Tick(slPaper, 97m, now.AddMinutes(1));
        Assert.True(sl.Closed);
        Assert.Contains("stop", sl.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(10m, StructureBreakPnlLogic.CalculatePnlPct(StructureBreakDirection.Long, 100m, 110m));

        StructureBreakPaperPosition tpPaper = StructureBreakTradeLogic.CreateWorking(signal, 2m, now);
        StructureBreakTradeLogic.Tick(tpPaper, 100m, now);
        StructureBreakTradeStep tp1 = StructureBreakTradeLogic.Tick(tpPaper, 103m, now.AddMinutes(1));
        Assert.True(tp1.Tp1Hit);
        Assert.False(tp1.Closed);
        Assert.Equal(StructureBreakState.Tp1Done, tpPaper.State);
        Assert.Equal(1m, tpPaper.Volume);
        Assert.True(tpPaper.BeStopPx > tpPaper.EntryPrice);

        StructureBreakTradeStep tp2 = StructureBreakTradeLogic.Tick(tpPaper, 105.4m, now.AddMinutes(2));
        Assert.True(tp2.Closed);
        Assert.Contains("take profit 2", tp2.Reason);
    }

    [Fact]
    public void Executor_LimitTtl_GoesDeadWithoutFill()
    {
        DateTime created = DateTime.UtcNow.AddMinutes(-91);
        StructureBreakSignalRecord signal = SampleShort(created);
        signal.ValidUntilUtc = created.AddMinutes(90);
        StructureBreakPaperPosition paper = StructureBreakTradeLogic.CreateWorking(signal, 1m, created);
        StructureBreakTradeStep step = StructureBreakTradeLogic.Tick(paper, 2990m, DateTime.UtcNow);
        Assert.True(step.Closed);
        Assert.Equal("entry ttl", step.Reason);
        Assert.Equal(StructureBreakState.Dead, paper.State);
        Assert.Equal(0m, paper.EntryPrice);
    }

    [Fact]
    public void Executor_ShortFillAtPoc_AndMaxHold()
    {
        DateTime now = DateTime.UtcNow;
        StructureBreakSignalRecord signal = SampleShort(now);
        StructureBreakPaperPosition paper = StructureBreakTradeLogic.CreateWorking(signal, 1m, now);
        Assert.False(StructureBreakLimitLogic.ShouldFill(StructureBreakDirection.Short, 2990m, 3000m));
        StructureBreakTradeStep fill = StructureBreakTradeLogic.Tick(paper, 3000m, now);
        Assert.True(fill.Filled);

        StructureBreakTradeStep hold = StructureBreakTradeLogic.Tick(
            paper,
            3000m,
            now.AddMinutes(360),
            new StructureBreakTradeOptions { Config = new StructureBreakConfig { MaxHoldMinutes = 360 } });
        Assert.True(hold.Closed);
        Assert.Equal("max hold", hold.Reason);
    }

    [Fact]
    public void Executor_ThesisFundingFlip_AndLsUncrowd()
    {
        var entry = SampleShort();
        Assert.Equal(
            "thesis funding flip",
            StructureBreakThesisLogic.TryGetExitReason(
                StructureBreakDirection.Short,
                entry,
                new StructureBreakLiveThesis { Funding = -0.0002m },
                new StructureBreakConfig()));

        Assert.Equal(
            "thesis ls left crowded",
            StructureBreakThesisLogic.TryGetExitReason(
                StructureBreakDirection.Short,
                entry,
                new StructureBreakLiveThesis { LsAccounts = 1.2m },
                new StructureBreakConfig()));

        Assert.Null(StructureBreakThesisLogic.TryGetExitReason(
            StructureBreakDirection.Short,
            entry,
            new StructureBreakLiveThesis { Funding = 0.0009m, LsAccounts = 2.2m },
            new StructureBreakConfig()));
    }

    [Fact]
    public void Executor_Fingerprint_AndForeignCsvSkipped()
    {
        var records = new List<StructureBreakSignalRecord> { SampleLong() };
        Assert.False(string.IsNullOrEmpty(StructureBreakSignalCsvParser.BuildFingerprint(records)));
        Assert.Empty(StructureBreakSignalCsvParser.ParseFile(
            @"C:\FundingArbitrageSignalsBot\data\signals\pump_dump_signals.csv"));
    }

    [Fact]
    public void Executor_PersistRoundTrip_AndForeignScanner()
    {
        string bot = "sbs_test_" + Guid.NewGuid().ToString("N")[..8];
        DateTime now = DateTime.UtcNow;
        StructureBreakPaperPosition paper = StructureBreakTradeLogic.CreateWorking(SampleLong(now), 1.5m, now);
        StructureBreakTradeLogic.Tick(paper, 100m, now);

        try
        {
            Assert.True(StructureBreakOpenPositionStore.TrySave(paper, 1.25m, bot));
            Assert.True(StructureBreakOpenPositionStore.TryLoadAll(
                bot,
                out List<StructureBreakPaperPosition> loaded,
                out List<decimal> peaks));
            Assert.Single(loaded);
            Assert.Equal(paper.UniqueComment, loaded[0].UniqueComment);
            Assert.Equal(100m, loaded[0].EntryPrice);
            Assert.Equal(StructureBreakState.Open, loaded[0].State);
            Assert.Equal(1.25m, peaks[0]);
        }
        finally
        {
            StructureBreakOpenPositionStore.TryClear(bot);
        }

        string dir = Path.Combine(Path.GetTempPath(), "sbs_foreign_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(
                Path.Combine(dir, "pump_dump_open_pd1.txt"),
                "PD_ETH_1|ETH/USDT|binance|Long",
                System.Text.Encoding.UTF8);
            File.WriteAllText(
                Path.Combine(dir, "structure_break_open_self.txt"),
                "SBS_SOL_1|SOL/USDT|binance|Long",
                System.Text.Encoding.UTF8);
            IReadOnlyList<string> symbols = StructureBreakForeignOpenScanner.CollectSymbols(dir);
            Assert.Contains("ETH/USDT", symbols);
            Assert.DoesNotContain("SOL/USDT", symbols);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Executor_Fsm_WorkingFillTp1Closed()
    {
        Assert.Equal(StructureBreakState.Working, StructureBreakStateMachine.OnLimitWorking(StructureBreakState.Armed));
        Assert.Equal(StructureBreakState.Open, StructureBreakStateMachine.OnFill(StructureBreakState.Working));
        Assert.Equal(StructureBreakState.Tp1Done, StructureBreakStateMachine.OnTp1(StructureBreakState.Open));
        Assert.Equal(StructureBreakState.Closed, StructureBreakStateMachine.OnClosed(StructureBreakState.Tp1Done));
        StructureBreakStateTransition ttl = StructureBreakStateMachine.OnEntryTtl(
            StructureBreakState.Working,
            DateTime.UtcNow.AddMinutes(-91),
            DateTime.UtcNow,
            new StructureBreakConfig());
        Assert.Equal(StructureBreakState.Dead, ttl.State);
    }
}
