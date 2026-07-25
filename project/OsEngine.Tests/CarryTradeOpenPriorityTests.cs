using System;
using System.Collections.Generic;
using OsEngine.Robots.Arbitrage;
using Xunit;

namespace OsEngine.Tests;

public class CarryTradeOpenPriorityTests
{
    [Fact]
    public void ScorePnl_HigherPnl_LowerScore()
    {
        Assert.Equal(5, CarryTradeOpenPriorityEvaluator.ScorePnl(0.02m, 0.02m));
        Assert.Equal(0, CarryTradeOpenPriorityEvaluator.ScorePnl(0.10m, 0.02m));
        Assert.True(CarryTradeOpenPriorityEvaluator.ScorePnl(0.05m, 0.02m) <
                    CarryTradeOpenPriorityEvaluator.ScorePnl(0.03m, 0.02m));
    }

    [Fact]
    public void ScoreSpread_LowerSpread_LowerScore()
    {
        Assert.Equal(0, CarryTradeOpenPriorityEvaluator.ScoreSpread(0.01m));
        Assert.Equal(5, CarryTradeOpenPriorityEvaluator.ScoreSpread(1m));
    }

    [Fact]
    public void BadLiquidity_AddsFifteenPoints()
    {
        Assert.Equal(15, CarryTradeOpenPriorityEvaluator.ScoreLiquidity(false));
        Assert.Equal(0, CarryTradeOpenPriorityEvaluator.ScoreLiquidity(true));
    }

    [Fact]
    public void EvaluateScore_BadBook_TotalAtLeastFifteen()
    {
        var result = CarryTradeOpenPriorityEvaluator.EvaluateScore(
            0.10m,
            0.02m,
            100m,
            100.01m,
            hasBookLiquidity: false);

        Assert.Equal(15, result.LiquidityScore);
        Assert.True(result.TotalScore >= 15);
        Assert.False(CarryTradeOpenPriorityEvaluator.PassesThreshold(result, 6));
    }

    [Fact]
    public void EvaluateScore_GoodBook_CanPassThreshold()
    {
        var result = CarryTradeOpenPriorityEvaluator.EvaluateScore(
            0.10m,
            0.02m,
            100m,
            100.01m,
            hasBookLiquidity: true);

        Assert.Equal(0, result.LiquidityScore);
        Assert.True(result.TotalScore < 6);
    }

    [Fact]
    public void EvaluateTier_AssignsExpectedClasses()
    {
        var tierA = CarryTradeOpenPriorityEvaluator.EvaluateTier(0.10m, 0.02m, 100m, 100.01m, true);
        var tierB = CarryTradeOpenPriorityEvaluator.EvaluateTier(0.03m, 0.02m, 100m, 100.01m, true);
        var tierC = CarryTradeOpenPriorityEvaluator.EvaluateTier(0.03m, 0.02m, 100m, 100.01m, false);

        Assert.Equal("A", tierA.Tier);
        Assert.Equal(0, tierA.TotalScore);
        Assert.Equal("B", tierB.Tier);
        Assert.Equal(5, tierB.TotalScore);
        Assert.Equal("C", tierC.Tier);
        Assert.Equal(10, tierC.TotalScore);
    }

    [Fact]
    public void ParseMaxScoreThreshold_ReadsNumberFromUiValue()
    {
        Assert.Equal(6, CarryTradeOpenPriorityEvaluator.ParseMaxScoreThreshold("< 6"));
        Assert.Equal(3, CarryTradeOpenPriorityEvaluator.ParseMaxScoreThreshold("< 3"));
    }

    [Fact]
    public void MeasureBuyDepth_SumsUsdtWithinLimit()
    {
        var levels = new List<(decimal Price, decimal Volume)>
        {
            (100m, 10m),
            (100.1m, 5m),
            (100.2m, 100m)
        };

        var depth = OrderBookLiquidityHelper.MeasureBuyDepth(levels, limitPrice: 100.1m);

        Assert.Equal(15m, depth.AvailableVolume);
        Assert.Equal(100m * 10m + 100.1m * 5m, depth.AvailableUsdt);
        Assert.Equal(2, depth.LevelCount);
    }

    [Fact]
    public void MeasureSellDepth_SumsUsdtWithinLimit()
    {
        var levels = new List<(decimal Price, decimal Volume)>
        {
            (99.9m, 10m),
            (99.8m, 5m),
            (99.7m, 100m)
        };

        var depth = OrderBookLiquidityHelper.MeasureSellDepth(levels, limitPrice: 99.8m);

        Assert.Equal(15m, depth.AvailableVolume);
        Assert.Equal(99.9m * 10m + 99.8m * 5m, depth.AvailableUsdt);
        Assert.Equal(2, depth.LevelCount);
    }

    [Fact]
    public void MeasurePairDepth_ReportsCoverRatioAgainstOrder()
    {
        var longAsks = new List<(decimal Price, decimal Volume)> { (100m, 10m) };
        var shortBids = new List<(decimal Price, decimal Volume)> { (99.9m, 4m) };

        var depth = OrderBookLiquidityHelper.MeasurePairDepth(
            askLong: 100m,
            bidShort: 99.9m,
            slippagePct: 0.05m,
            volume: 5m,
            longAsks,
            shortBids);

        Assert.Equal(1000m, depth.Long.AvailableUsdt);
        Assert.Equal(99.9m * 4m, depth.Short.AvailableUsdt);
        Assert.Equal(500m, depth.OrderLongUsdt);
        Assert.Equal(99.9m * 5m, depth.OrderShortUsdt);
        Assert.Equal(2m, depth.LongCoverRatio);
        Assert.True(depth.ShortCoverRatio < 1m);

        string log = OrderBookLiquidityHelper.FormatPairDepthLog("ACE", depth);
        Assert.Contains("ACE", log);
        Assert.Contains("long=1000.0 USDT", log);
        Assert.Contains("order≈", log);
    }

    [Fact]
    public void HasLiquidityForBuyLevels_RequiresEnoughVolumeWithinLimit()
    {
        var levels = new List<(decimal Price, decimal Volume)>
        {
            (100m, 10m),
            (100.1m, 10m)
        };

        Assert.True(OrderBookLiquidityHelper.HasLiquidityForBuyLevels(levels, 100.05m, 5m));
        Assert.False(OrderBookLiquidityHelper.HasLiquidityForBuyLevels(levels, 100.05m, 15m));
    }

    [Fact]
    public void HasLiquidityForSellLevels_RequiresEnoughVolumeWithinLimit()
    {
        var levels = new List<(decimal Price, decimal Volume)>
        {
            (99.9m, 10m),
            (99.8m, 10m)
        };

        Assert.True(OrderBookLiquidityHelper.HasLiquidityForSellLevels(levels, 99.85m, 5m));
        Assert.False(OrderBookLiquidityHelper.HasLiquidityForSellLevels(levels, 99.85m, 15m));
    }

    [Fact]
    public void HasPairLiquidity_RequiresBothLegs()
    {
        var longAsks = new List<(decimal Price, decimal Volume)> { (100m, 10m), (100.1m, 10m) };
        var shortBids = new List<(decimal Price, decimal Volume)> { (99.9m, 1m) };

        bool ok = OrderBookLiquidityHelper.HasPairLiquidity(
            100m,
            99.9m,
            slippagePct: 0.05m,
            volume: 5m,
            longAsks,
            shortBids);

        Assert.False(ok);
    }

    [Fact]
    public void HasPairLiquidity_PassesWhenDepthCoversVolume()
    {
        var longAsks = new List<(decimal Price, decimal Volume)> { (100m, 10m) };
        var shortBids = new List<(decimal Price, decimal Volume)> { (99.9m, 10m) };

        bool ok = OrderBookLiquidityHelper.HasPairLiquidity(
            100m,
            99.9m,
            slippagePct: 0.05m,
            volume: 5m,
            longAsks,
            shortBids);

        Assert.True(ok);
    }

    [Fact]
    public void HasPairLiquidity_NullDepth_ReturnsFalse()
    {
        bool ok = OrderBookLiquidityHelper.HasPairLiquidity(
            100m,
            99.9m,
            slippagePct: 0.05m,
            volume: 5m,
            null,
            null);

        Assert.False(ok);
    }

    [Fact]
    public void HasPairLiquidity_ZeroVolume_ReturnsFalse()
    {
        bool ok = OrderBookLiquidityHelper.HasPairLiquidity(
            100m,
            99.9m,
            slippagePct: 0.05m,
            volume: 0m,
            null,
            null);

        Assert.False(ok);
    }

    [Fact]
    public void ApplyCoinLimits_GlobalOneCoin_KeepsBestCoinOnly()
    {
        var candidates = new List<CarryTradeOpenCandidate>
        {
            Candidate("BTC", 0, 0.10m),
            Candidate("ETH", 1, 0.20m),
            Candidate("BTC", 2, 0.08m)
        };

        var selected = CarryTradeOpenSelection.ApplyCoinLimits(candidates, oneCoinPerExchange: false, oneCoinGlobal: true);

        Assert.Equal(2, selected.Count);
        Assert.All(selected, c => Assert.Equal("BTC", c.Pair.SecurityName));
    }

    [Fact]
    public void ApplyCoinLimits_PerExchangeOneCoin_GreedyAfterSort()
    {
        var candidates = new List<CarryTradeOpenCandidate>
        {
            Candidate("BTC", 0, 0.10m, longEx: 0, shortEx: 1),
            Candidate("ETH", 1, 0.09m, longEx: 0, shortEx: 2),
            Candidate("BTC", 2, 0.08m, longEx: 1, shortEx: 2)
        };

        var selected = CarryTradeOpenSelection.ApplyCoinLimits(candidates, oneCoinPerExchange: true, oneCoinGlobal: false);

        Assert.Equal(2, selected.Count);
        Assert.Contains(selected, c => c.Pair.SecurityName == "BTC" && c.Priority.TotalScore == 0);
        Assert.Contains(selected, c => c.Pair.SecurityName == "BTC" && c.Priority.TotalScore == 2);
        Assert.DoesNotContain(selected, c => c.Pair.SecurityName == "ETH");
    }

    [Fact]
    public void ExchangeDirectionSlots_BlocksSecondLongOnSameExchange()
    {
        var open = new CarryTradePair { SecurityName = "GWEI", LongExIdx = 0, ShortExIdx = 1 };
        var candidate = new CarryTradePair { SecurityName = "ANKR", LongExIdx = 0, ShortExIdx = 2 };

        Assert.False(CarryTradeExchangeDirectionSlotLogic.CanOpenPairAgainstOpen(
            candidate,
            new[] { open },
            out string reason));
        Assert.Contains("long busy ex=0", reason);
    }

    [Fact]
    public void ExchangeDirectionSlots_BlocksSecondShortOnSameExchange()
    {
        var open = new CarryTradePair { SecurityName = "GWEI", LongExIdx = 0, ShortExIdx = 1 };
        var candidate = new CarryTradePair { SecurityName = "T", LongExIdx = 2, ShortExIdx = 1 };

        Assert.False(CarryTradeExchangeDirectionSlotLogic.CanOpenPairAgainstOpen(
            candidate,
            new[] { open },
            out string reason));
        Assert.Contains("short busy ex=1", reason);
    }

    [Fact]
    public void ExchangeDirectionSlots_AllowsCrossExchangeWhenSlotsFree()
    {
        var open = new CarryTradePair { SecurityName = "GWEI", LongExIdx = 0, ShortExIdx = 1 };
        // Long on ex2, Short on ex3 — free
        var candidate = new CarryTradePair { SecurityName = "LAB", LongExIdx = 2, ShortExIdx = 3 };

        Assert.True(CarryTradeExchangeDirectionSlotLogic.CanOpenPairAgainstOpen(
            candidate,
            new[] { open },
            out _));
    }

    [Fact]
    public void ExchangeDirectionSlots_ApplyGreedy_OneLongOneShortPerExchange()
    {
        // Sorted by score: A first (L0/S1), B wants L0 again → skip, C uses L2/S3 → ok,
        // D wants S1 again → skip, E uses free L1 and free S2 → ok (ex1 short free? open A took S1;
        // E long=1 short=2 — ex1 long free, ex2 short free)
        var candidates = new List<CarryTradeOpenCandidate>
        {
            Candidate("A", 0, 0.20m, longEx: 0, shortEx: 1),
            Candidate("B", 1, 0.19m, longEx: 0, shortEx: 2),
            Candidate("C", 2, 0.18m, longEx: 2, shortEx: 3),
            Candidate("D", 3, 0.17m, longEx: 3, shortEx: 1),
            Candidate("E", 4, 0.16m, longEx: 1, shortEx: 2),
        };

        var selected = CarryTradeExchangeDirectionSlotLogic.ApplyDirectionSlots(candidates, alreadyOpenPairs: null);

        Assert.Equal(3, selected.Count);
        Assert.Contains(selected, c => c.Pair.SecurityName == "A");
        Assert.Contains(selected, c => c.Pair.SecurityName == "C");
        Assert.Contains(selected, c => c.Pair.SecurityName == "E");
        Assert.DoesNotContain(selected, c => c.Pair.SecurityName == "B");
        Assert.DoesNotContain(selected, c => c.Pair.SecurityName == "D");
    }

    [Fact]
    public void ExchangeDirectionSlots_RespectsAlreadyOpenPortfolio()
    {
        var open = new[]
        {
            new CarryTradePair { SecurityName = "OPEN", LongExIdx = 0, ShortExIdx = 1 }
        };
        var candidates = new List<CarryTradeOpenCandidate>
        {
            Candidate("X", 0, 0.10m, longEx: 0, shortEx: 2),
            Candidate("Y", 1, 0.09m, longEx: 2, shortEx: 3),
        };

        var selected = CarryTradeExchangeDirectionSlotLogic.ApplyDirectionSlots(candidates, open);

        Assert.Single(selected);
        Assert.Equal("Y", selected[0].Pair.SecurityName);
    }

    [Fact]
    public void CanOpenPairWithCoinLimits_Relaxed_AllowsDifferentCoinWithOpen()
    {
        var open = new CarryTradePair { SecurityName = "GWEI", LongExIdx = 0, ShortExIdx = 1 };
        var candidate = new CarryTradePair { SecurityName = "LAB", LongExIdx = 0, ShortExIdx = 2 };

        Assert.False(CarryTradeOpenSelection.CanOpenPairWithCoinLimits(
            candidate,
            new[] { open },
            oneCoinPerExchange: true,
            oneCoinGlobal: true,
            relaxAgainstOpenPositions: false));

        Assert.True(CarryTradeOpenSelection.CanOpenPairWithCoinLimits(
            candidate,
            new[] { open },
            oneCoinPerExchange: true,
            oneCoinGlobal: true,
            relaxAgainstOpenPositions: true));
    }

    [Fact]
    public void CanOpenPairWithCoinLimits_Relaxed_BlocksSameCoinWithOpenLegs()
    {
        var open = new CarryTradePair
        {
            SecurityName = "VANRY",
            LongExIdx = 0,
            ShortExIdx = 1,
            PosLong = 529,
            PosShort = 530,
            HasOpenPosition = true
        };
        var candidate = new CarryTradePair { SecurityName = "VANRY", LongExIdx = 0, ShortExIdx = 2 };

        Assert.False(CarryTradeOpenSelection.CanOpenPairWithCoinLimits(
            candidate,
            new[] { open },
            oneCoinPerExchange: true,
            oneCoinGlobal: true,
            relaxAgainstOpenPositions: true));
        Assert.True(CarryTradeOpenSelection.CoinAlreadyHasOpenLegs(candidate, new[] { open }));
    }

    [Fact]
    public void CanOpenPairWithCoinLimits_Relaxed_AllowsSameCoinSecondPair_WhenNoOpenLegs()
    {
        var open = new CarryTradePair { SecurityName = "GWEI", LongExIdx = 0, ShortExIdx = 1 };
        var candidate = new CarryTradePair { SecurityName = "GWEI", LongExIdx = 0, ShortExIdx = 2 };

        Assert.True(CarryTradeOpenSelection.CanOpenPairWithCoinLimits(
            candidate,
            new[] { open },
            oneCoinPerExchange: true,
            oneCoinGlobal: true,
            relaxAgainstOpenPositions: true));
    }

    [Fact]
    public void ApplyCoinLimits_GlobalOne_PicksBestPnlCoinWithinBatch()
    {
        var candidates = new List<CarryTradeOpenCandidate>
        {
            Candidate("GWEI", 0, 0.10m),
            Candidate("LAB", 1, 0.30m),
        };

        var sorted = CarryTradeOpenSelection.SortByPnl(candidates);
        var selected = CarryTradeOpenSelection.ApplyCoinLimits(sorted, oneCoinPerExchange: false, oneCoinGlobal: true);

        Assert.Single(selected);
        Assert.Equal("LAB", selected[0].Pair.SecurityName);
    }

    [Fact]
    public void GroupByTargetFunding_GroupsPairsBySettlementHour()
    {
        var pairs = new List<CarryTradePair>
        {
            new CarryTradePair { SecurityName = "SLX" },
            new CarryTradePair { SecurityName = "GWEI" },
            new CarryTradePair { SecurityName = "SPELL" }
        };
        DateTime slotA = new DateTime(2026, 7, 9, 14, 0, 0, DateTimeKind.Utc);
        DateTime slotB = new DateTime(2026, 7, 9, 15, 0, 0, DateTimeKind.Utc);

        var groups = CarryTradeOpenSelection.GroupByTargetFunding(
            pairs,
            p => string.Equals(p.SecurityName, "SPELL", StringComparison.OrdinalIgnoreCase) ? slotB : slotA);

        Assert.Equal(2, groups.Count);
        Assert.Equal(2, groups[slotA].Count);
        Assert.Single(groups[slotB]);
    }

    [Fact]
    public void BatchSelect_BestPnl_PicksHighestAmongPassedCandidates()
    {
        var candidates = new List<CarryTradeOpenCandidate>
        {
            Candidate("SLX", 0, 0.041m),
            Candidate("GWEI", 0, 0.050m),
            Candidate("SPELL", 0, 0.035m)
        };

        var sorted = CarryTradeOpenSelection.SortByPnl(candidates);
        var perSymbol = CarryTradeOpenSelection.ApplyOnePairPerSymbol(sorted);
        var selected = CarryTradeOpenSelection.ApplyCoinLimits(perSymbol, oneCoinPerExchange: false, oneCoinGlobal: true);

        Assert.Single(selected);
        Assert.Equal("GWEI", selected[0].Pair.SecurityName);
        Assert.Equal(0.050m, selected[0].Pnl);
    }

    [Fact]
    public void SortByPnl_OrdersByHighestPnlFirst()
    {
        var candidates = new List<CarryTradeOpenCandidate>
        {
            Candidate("ETH", 0, 0.20m),
            Candidate("BTC", 0, 0.10m),
            Candidate("SOL", 0, 0.35m)
        };

        var sorted = CarryTradeOpenSelection.SortByPnl(candidates);

        Assert.Equal("SOL", sorted[0].Pair.SecurityName);
        Assert.Equal("ETH", sorted[1].Pair.SecurityName);
        Assert.Equal("BTC", sorted[2].Pair.SecurityName);
    }

    [Fact]
    public void SortByPnl_TiebreakerPrefersHigherLiquidityScore()
    {
        var candidates = new List<CarryTradeOpenCandidate>
        {
            Candidate("ETH", 0, 0.20m, liquidityScore: 0.05m),
            Candidate("BTC", 0, 0.20m, liquidityScore: 0.20m),
            Candidate("SOL", 0, 0.20m, liquidityScore: 0.10m)
        };

        var sorted = CarryTradeOpenSelection.SortByPnl(candidates);

        Assert.Equal("BTC", sorted[0].Pair.SecurityName);
        Assert.Equal("SOL", sorted[1].Pair.SecurityName);
        Assert.Equal("ETH", sorted[2].Pair.SecurityName);
    }

    [Fact]
    public void EvaluatePnl_StoresPnlForBreakdown()
    {
        var result = CarryTradeOpenPriorityEvaluator.EvaluatePnl(0.214m, 100m, 100.01m, true);

        Assert.Equal(CarryTradeOpenPriorityModes.Pnl, result.Mode);
        Assert.Equal(0.214m, result.PnlPct);
        Assert.Contains("pnl=", result.FormatBreakdown(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("214", result.FormatBreakdown());
    }

    [Fact]
    public void SortByPriority_OrdersByScoreThenPnl()
    {
        var candidates = new List<CarryTradeOpenCandidate>
        {
            Candidate("ETH", 5, 0.20m),
            Candidate("BTC", 2, 0.10m),
            Candidate("SOL", 2, 0.15m)
        };

        var sorted = CarryTradeOpenSelection.SortByPriority(candidates);

        Assert.Equal("SOL", sorted[0].Pair.SecurityName);
        Assert.Equal("BTC", sorted[1].Pair.SecurityName);
        Assert.Equal("ETH", sorted[2].Pair.SecurityName);
    }

    [Fact]
    public void SortByPriority_TiebreakerPrefersHigherLiquidityScore()
    {
        var candidates = new List<CarryTradeOpenCandidate>
        {
            Candidate("ETH", 2, 0.15m, liquidityScore: 0.05m),
            Candidate("BTC", 2, 0.15m, liquidityScore: 0.30m),
            Candidate("SOL", 2, 0.15m, liquidityScore: 0.12m)
        };

        var sorted = CarryTradeOpenSelection.SortByPriority(candidates);

        Assert.Equal("BTC", sorted[0].Pair.SecurityName);
        Assert.Equal("SOL", sorted[1].Pair.SecurityName);
        Assert.Equal("ETH", sorted[2].Pair.SecurityName);
    }

    [Fact]
    public void ApplyOnePairPerSymbol_KeepsFirstCandidatePerCoin()
    {
        var candidates = new List<CarryTradeOpenCandidate>
        {
            Candidate("SAHARA", 0, 0.10m, longEx: 0, shortEx: 1),
            Candidate("SAHARA", 1, 0.09m, longEx: 0, shortEx: 2),
            Candidate("LAB", 0, 0.08m, longEx: 1, shortEx: 2),
            Candidate("LAB", 2, 0.07m, longEx: 0, shortEx: 3)
        };

        var selected = CarryTradeOpenSelection.ApplyOnePairPerSymbol(candidates);

        Assert.Equal(2, selected.Count);
        Assert.Equal("SAHARA", selected[0].Pair.SecurityName);
        Assert.Equal(0, selected[0].Priority.TotalScore);
        Assert.Equal("LAB", selected[1].Pair.SecurityName);
        Assert.Equal(0, selected[1].Priority.TotalScore);
    }

    [Fact]
    public void CarryTradeSignalComment_DetectsUniqueCommentFormat()
    {
        Assert.True(CarryTradeSignalComment.IsCarryTradeOpenSignal("SAHARA_20260624_110000"));
        Assert.False(CarryTradeSignalComment.IsCarryTradeOpenSignal("CarryTradeClose"));
        Assert.False(CarryTradeSignalComment.IsCarryTradeOpenSignal(string.Empty));
    }

    [Fact]
    public void CarryTradeUniqueComment_IsUniqueAndRecognizedAsOpenSignal()
    {
        var moment = new DateTime(2026, 6, 25, 22, 36, 0, DateTimeKind.Utc);

        string a = CarryTradeUniqueComment.Build("LAB", moment);
        string b = CarryTradeUniqueComment.Build("LAB", moment);

        // Один и тот же момент времени, но счётчик гарантирует уникальность.
        Assert.NotEqual(a, b);
        Assert.StartsWith("LAB_", a);
        Assert.True(CarryTradeSignalComment.IsCarryTradeOpenSignal(a));
        Assert.True(CarryTradeSignalComment.IsCarryTradeOpenSignal(b));
    }

    [Fact]
    public void CarryTradeUniqueComment_ManyBuildsAreAllDistinct()
    {
        var set = new HashSet<string>();
        for (int i = 0; i < 1000; i++)
        {
            Assert.True(set.Add(CarryTradeUniqueComment.Build("LAB")));
        }
    }

    private static CarryTradeOpenCandidate Candidate(
        string coin,
        int score,
        decimal pnl,
        int longEx = 0,
        int shortEx = 1,
        decimal liquidityScore = 0m)
    {
        return new CarryTradeOpenCandidate
        {
            Pair = new CarryTradePair
            {
                SecurityName = coin,
                LongExIdx = longEx,
                ShortExIdx = shortEx,
                LiquidityScore = liquidityScore
            },
            Pnl = pnl,
            Priority = new CarryTradeOpenPriorityResult { TotalScore = score }
        };
    }

    [Fact]
    public void EntrySpreadFilter_Disabled_DoesNotBlock()
    {
        Assert.False(CarryTradeEntrySpreadFilterLogic.ShouldBlockEntry(
            filterEnabled: false,
            maxSpreadPct: 1.5m,
            askLong: 102m,
            bidShort: 100m,
            out _,
            out _));
    }

    [Fact]
    public void EntrySpreadFilter_BlocksWhenAskLongAboveBidShortAndSpreadExceedsThreshold()
    {
        Assert.True(CarryTradeEntrySpreadFilterLogic.ShouldBlockEntry(
            filterEnabled: true,
            maxSpreadPct: 1.5m,
            askLong: 102m,
            bidShort: 100m,
            out decimal spreadPct,
            out string reason));

        Assert.True(spreadPct > 1.5m);
        Assert.Contains("askLong > bidShort", reason);
    }

    [Fact]
    public void EntrySpreadFilter_AllowsWhenAskLongNotAboveBidShort()
    {
        Assert.False(CarryTradeEntrySpreadFilterLogic.ShouldBlockEntry(
            filterEnabled: true,
            maxSpreadPct: 1.5m,
            askLong: 99m,
            bidShort: 100m,
            out _,
            out _));
    }

    [Fact]
    public void EntrySpreadFilter_AllowsWhenSpreadWithinThreshold()
    {
        Assert.False(CarryTradeEntrySpreadFilterLogic.ShouldBlockEntry(
            filterEnabled: true,
            maxSpreadPct: 2m,
            askLong: 100.5m,
            bidShort: 100m,
            out _,
            out _));
    }

    [Fact]
    public void SelectBestPnlWithBookLiquidityWalk_SkipsBadBook_PicksNextByPnl()
    {
        var candidates = new List<CarryTradeOpenCandidate>
        {
            MakeOpenCandidate("ACT", 0.12m, hasBookLiquidity: false),
            MakeOpenCandidate("SLX", 0.08m, hasBookLiquidity: true),
        };
        var bookRejected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var skipped = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        List<CarryTradePair> selected = CarryTradeOpenSelection.SelectBestPnlWithBookLiquidityWalk(
            candidates,
            bookRejected,
            skipped,
            onePerExchange: false,
            oneGlobal: true);

        Assert.Single(selected);
        Assert.Equal("SLX", selected[0].SecurityName);
        Assert.Contains("ACT", bookRejected);
        Assert.Equal(CarryTradeOpenSelection.BestPnlBookLiquiditySkipReason, skipped["ACT"]);
    }

    [Fact]
    public void SelectBestPnlWithBookLiquidityWalk_SkipsCoinAlreadyRejectedThisWindow()
    {
        var candidates = new List<CarryTradeOpenCandidate>
        {
            MakeOpenCandidate("ACT", 0.12m, hasBookLiquidity: true),
            MakeOpenCandidate("SLX", 0.08m, hasBookLiquidity: true),
        };
        var bookRejected = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ACT" };
        var skipped = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        List<CarryTradePair> selected = CarryTradeOpenSelection.SelectBestPnlWithBookLiquidityWalk(
            candidates,
            bookRejected,
            skipped,
            onePerExchange: false,
            oneGlobal: true);

        Assert.Single(selected);
        Assert.Equal("SLX", selected[0].SecurityName);
    }

    private static CarryTradeOpenCandidate MakeOpenCandidate(
        string coin,
        decimal pnl,
        bool hasBookLiquidity)
    {
        return new CarryTradeOpenCandidate
        {
            Pair = new CarryTradePair
            {
                SecurityName = coin,
                LongExIdx = 0,
                ShortExIdx = 1
            },
            Pnl = pnl,
            Priority = new CarryTradeOpenPriorityResult
            {
                Mode = CarryTradeOpenPriorityModes.Pnl,
                PnlPct = pnl,
                HasBookLiquidity = hasBookLiquidity
            }
        };
    }

    [Fact]
    public void OpenSlippage_Measure_AdverseFillsArePositive()
    {
        // long купили дороже ask (100 → 100.1 = +0.1%), short продали дешевле bid (200 → 199.8 = +0.1%).
        CarryTradeOpenSlippage s = CarryTradeOpenSlippageLog.Measure(
            refLong: 100m,
            fillLong: 100.1m,
            refShort: 200m,
            fillShort: 199.8m,
            tolerancePct: 0.05m);

        Assert.True(s.HasLong);
        Assert.True(s.HasShort);
        Assert.Equal(0.100m, Math.Round(s.LongSlippagePct, 3));
        Assert.Equal(0.100m, Math.Round(s.ShortSlippagePct, 3));
        Assert.Equal(0.200m, Math.Round(s.TotalSlippagePct, 3));
        Assert.Equal(0.05m, s.TolerancePct);
    }

    [Fact]
    public void OpenSlippage_Measure_FavorableFillsAreNegative()
    {
        // long купили дешевле ask, short продали дороже bid → отрицательный (в нашу пользу).
        CarryTradeOpenSlippage s = CarryTradeOpenSlippageLog.Measure(
            refLong: 100m,
            fillLong: 99.95m,
            refShort: 200m,
            fillShort: 200.2m,
            tolerancePct: 0.05m);

        Assert.True(s.TotalSlippagePct < 0m);
    }

    [Fact]
    public void OpenSlippage_Measure_MissingLegNotCounted()
    {
        CarryTradeOpenSlippage s = CarryTradeOpenSlippageLog.Measure(
            refLong: 100m,
            fillLong: 100.1m,
            refShort: 0m,
            fillShort: 0m,
            tolerancePct: 0.05m);

        Assert.True(s.HasLong);
        Assert.False(s.HasShort);
        Assert.Equal(s.LongSlippagePct, s.TotalSlippagePct);
    }

    [Fact]
    public void OpenSlippage_Format_UsesInvariantCultureAndTolerance()
    {
        CarryTradeOpenSlippage s = CarryTradeOpenSlippageLog.Measure(
            refLong: 100m,
            fillLong: 100.1m,
            refShort: 200m,
            fillShort: 199.8m,
            tolerancePct: 0.05m);

        string line = CarryTradeOpenSlippageLog.Format("ERA", s);

        Assert.Contains("ERA", line);
        Assert.Contains("slippage реализ +0.200%", line);
        Assert.Contains("long +0.100%", line);
        Assert.Contains("short +0.100%", line);
        Assert.Contains("толеранс UI 0.05%", line);
        // Инвариантная культура: точка-разделитель, без запятых в числах.
        Assert.DoesNotContain("0,", line);
    }

    [Fact]
    public void OpenSlippage_Format_EmptyWhenNoData()
    {
        CarryTradeOpenSlippage s = CarryTradeOpenSlippageLog.Measure(0m, 0m, 0m, 0m, 0.05m);
        Assert.Equal(string.Empty, CarryTradeOpenSlippageLog.Format("ERA", s));
    }

    [Fact]
    public void CloseSlippage_LongLeg_SoldBelowBidIsPositive()
    {
        // Close long = sell: продали ниже bid (100 → 99.9 = +0.1% adverse).
        CarryTradeCloseSlippage s = CarryTradeCloseSlippageLog.MeasureLeg(
            isLongLeg: true,
            reference: 100m,
            fill: 99.9m,
            tolerancePct: 0.05m);

        Assert.True(s.HasData);
        Assert.True(s.IsLongLeg);
        Assert.Equal(0.100m, Math.Round(s.SlippagePct, 3));
    }

    [Fact]
    public void CloseSlippage_ShortLeg_BoughtAboveAskIsPositive()
    {
        // Close short = buy: купили выше ask (200 → 200.2 = +0.1% adverse).
        CarryTradeCloseSlippage s = CarryTradeCloseSlippageLog.MeasureLeg(
            isLongLeg: false,
            reference: 200m,
            fill: 200.2m,
            tolerancePct: 0.05m);

        Assert.True(s.HasData);
        Assert.False(s.IsLongLeg);
        Assert.Equal(0.100m, Math.Round(s.SlippagePct, 3));
    }

    [Fact]
    public void CloseSlippage_FavorableFillIsNegative()
    {
        // Close long = sell выше bid → в нашу пользу (отрицательный adverse).
        CarryTradeCloseSlippage s = CarryTradeCloseSlippageLog.MeasureLeg(
            isLongLeg: true,
            reference: 100m,
            fill: 100.05m,
            tolerancePct: 0.05m);

        Assert.True(s.SlippagePct < 0m);
    }

    [Fact]
    public void CloseSlippage_Format_UsesInvariantCultureAndTolerance()
    {
        CarryTradeCloseSlippage s = CarryTradeCloseSlippageLog.MeasureLeg(
            isLongLeg: true,
            reference: 100m,
            fill: 99.9m,
            tolerancePct: 0.05m);

        string line = CarryTradeCloseSlippageLog.Format("ERA", s);

        Assert.Contains("ERA", line);
        Assert.Contains("close slippage реализ +0.100%", line);
        Assert.Contains("long/sell", line);
        Assert.Contains("толеранс UI 0.05%", line);
        Assert.DoesNotContain("0,", line);
    }

    [Fact]
    public void CloseSlippage_Format_ShortLegLabel()
    {
        CarryTradeCloseSlippage s = CarryTradeCloseSlippageLog.MeasureLeg(
            isLongLeg: false,
            reference: 200m,
            fill: 200.2m,
            tolerancePct: 0.05m);

        Assert.Contains("short/buy", CarryTradeCloseSlippageLog.Format("ERA", s));
    }

    [Fact]
    public void CloseSlippage_Format_EmptyWhenNoData()
    {
        CarryTradeCloseSlippage s = CarryTradeCloseSlippageLog.MeasureLeg(true, 0m, 0m, 0.05m);
        Assert.False(s.HasData);
        Assert.Equal(string.Empty, CarryTradeCloseSlippageLog.Format("ERA", s));
    }
}
