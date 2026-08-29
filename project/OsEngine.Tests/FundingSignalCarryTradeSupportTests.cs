using System;
using System.Collections.Generic;
using System.IO;
using OsEngine.Robots.Arbitrage;
using OsEngine.Robots.Arbitrage.FundingSignals;
using Xunit;

namespace OsEngine.Tests;

public class FundingSignalCarryTradeSupportTests
{
    private const string SampleCsvHeader =
        "symbol,leg_long_exchange,leg_short_exchange,funding_rate_long,funding_rate_short,spread_fund,net_profit,pnl_pct,capital,total_commissions,liquidity_score,funding_interval_minutes,long_funding_in,short_funding_in,next_funding_long_time,next_funding_short_time,created_at";

    private const string SampleCsvRow =
        "BTC/USDT,binance,bybit,0.0,0.001,0.001,10.0,0.05,20000.0,0.0,2.0,480,7h 18m,7h 18m,2026-06-21T16:00:00+00:00,2026-06-21T16:00:00+00:00,2026-06-21T08:41:22.844014+00:00";

    [Fact]
    public void Version_IsSet()
    {
        Assert.Equal("1.6.161", FundingSignalBotVersion.Version);
        Assert.Equal("FundingSignalCarryTradeBot", FundingSignalBotVersion.BotName);
    }

    [Fact]
    public void PnlBotVersion_IsSet()
    {
        Assert.Equal("1.3.147", FundingSignalPnlBotVersion.Version);
        Assert.Equal("FundingSignalCarryTradePNLBot", FundingSignalPnlBotVersion.BotName);
    }

    [Fact]
    public void BasisBotVersion_IsSet()
    {
        Assert.Equal("1.0.7", FundingSignalBasisBotVersion.Version);
        Assert.Equal("FundingSignalBasisSpreadBot", FundingSignalBasisBotVersion.BotName);
    }

    [Fact]
    public void CoinSkipList_MatchesBaseCoinAndIgnoresEmpty()
    {
        const string suffixes = ".P, -USDT-SWAP, USDT, /USDT";
        Assert.True(CoinSkipListLogic.IsSkipped("INJ/USDT", "INJ, HOME", suffixes));
        Assert.True(CoinSkipListLogic.IsSkipped("HOMEUSDT", "INJ, HOME", suffixes));
        Assert.True(CoinSkipListLogic.IsSkipped("BEAT-USDT-SWAP", "BEAT, H", suffixes));
        Assert.True(CoinSkipListLogic.IsSkipped("H/USDT", "BEAT, ZEREBRO, FARTCOIN, H", suffixes));
        Assert.False(CoinSkipListLogic.IsSkipped("KAITO/USDT", "INJ, HOME", suffixes));
        Assert.False(CoinSkipListLogic.IsSkipped("XMR/USDT", "", suffixes));
        Assert.False(CoinSkipListLogic.IsSkipped("INJ/USDT", "   ", suffixes));
    }

    [Fact]
    public void BasisSpread_SignedAndGarbage()
    {
        // ask 101, bid 100 → adverse signed ≈ -0.995%
        decimal signed = CarryTradeBasisSpreadLogic.CalculateSignedBasisPct(101m, 100m);
        Assert.True(signed < 0m);
        Assert.True(CarryTradeBasisSpreadLogic.IsAdverseBasis(101m, 100m));
        Assert.False(CarryTradeBasisSpreadLogic.IsGarbageBasis(Math.Abs(signed), 8m));
        Assert.True(CarryTradeBasisSpreadLogic.IsGarbageBasis(199m, 8m));
    }

    [Fact]
    public void BasisSpread_ShouldEnter_RequiresFavorableMin()
    {
        Assert.False(CarryTradeBasisSpreadLogic.ShouldEnterBasis(
            askLong: 101m, bidShort: 100m, minBasisPct: 0.15m, maxSanityPct: 8m,
            out _, out string blockAdv));
        Assert.Contains("Min Basis", blockAdv, StringComparison.OrdinalIgnoreCase);

        // favorable ~0.995%
        Assert.True(CarryTradeBasisSpreadLogic.ShouldEnterBasis(
            askLong: 100m, bidShort: 101m, minBasisPct: 0.15m, maxSanityPct: 8m,
            out decimal signed, out _));
        Assert.True(signed > 0.15m);

        Assert.False(CarryTradeBasisSpreadLogic.ShouldEnterBasis(
            askLong: 100m, bidShort: 300m, minBasisPct: 0.15m, maxSanityPct: 8m,
            out _, out string garbage));
        Assert.Contains("garbage", garbage, StringComparison.OrdinalIgnoreCase);

        // v1.0.4 Sanity 2%: ~2.96% COW-like spread is garbage.
        Assert.False(CarryTradeBasisSpreadLogic.ShouldEnterBasis(
            askLong: 100m, bidShort: 103m, minBasisPct: 0.50m, maxSanityPct: 2m,
            out _, out string tightGarbage));
        Assert.Contains("garbage", tightGarbage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BasisSpread_NetEdge_FundingAsTax()
    {
        // basis +1%, funding −0.3%, fees 0.2% → net 0.5%
        decimal net = CarryTradeBasisSpreadLogic.CalculateNetBasisEdgePct(1.0m, -0.3m, 0.2m);
        Assert.Equal(0.5m, net);
    }

    [Fact]
    public void BasisSpread_ShouldClose_OnConvergenceAndStop()
    {
        Assert.True(CarryTradeBasisSpreadLogic.ShouldCloseBasisPosition(
            signedBasisPctNow: 0.02m,
            exitBasisPct: 0.05m,
            pnlTradingUsdt: 0.01m,
            minTradingProfitUsdt: 0.04m,
            holdMinutes: 10m,
            maxHoldMinutes: 120m,
            stopAbsBasisPct: 3m,
            out string reasonConv));
        Assert.Contains("converged", reasonConv, StringComparison.OrdinalIgnoreCase);

        Assert.True(CarryTradeBasisSpreadLogic.ShouldCloseBasisPosition(
            signedBasisPctNow: -3.5m,
            exitBasisPct: 0.05m,
            pnlTradingUsdt: 0m,
            minTradingProfitUsdt: 0.01m,
            holdMinutes: 10m,
            maxHoldMinutes: 120m,
            stopAbsBasisPct: 3m,
            out string reasonStop));
        Assert.Contains("stop", reasonStop, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BasisSpread_ShouldClose_SkipsNegativeConvergeAndSoftTimeStop()
    {
        // Converge with trading loss — do not close (v1.0.2).
        Assert.False(CarryTradeBasisSpreadLogic.ShouldCloseBasisPosition(
            signedBasisPctNow: 0.01m,
            exitBasisPct: 0.05m,
            pnlTradingUsdt: -0.08m,
            minTradingProfitUsdt: 0.04m,
            holdMinutes: 20m,
            maxHoldMinutes: 45m,
            stopAbsBasisPct: 1.5m,
            out _,
            hardMaxHoldMinutes: 180m));

        // Soft time-stop with loss — hold; hard 180м does not fire while still favorable.
        Assert.False(CarryTradeBasisSpreadLogic.ShouldCloseBasisPosition(
            signedBasisPctNow: 0.40m,
            exitBasisPct: 0.05m,
            pnlTradingUsdt: -0.12m,
            minTradingProfitUsdt: 0.04m,
            holdMinutes: 60m,
            maxHoldMinutes: 45m,
            stopAbsBasisPct: 1.5m,
            out _,
            hardMaxHoldMinutes: 180m));

        // Soft time-stop flat+ — close.
        Assert.True(CarryTradeBasisSpreadLogic.ShouldCloseBasisPosition(
            signedBasisPctNow: 0.40m,
            exitBasisPct: 0.05m,
            pnlTradingUsdt: 0.00m,
            minTradingProfitUsdt: 0.04m,
            holdMinutes: 60m,
            maxHoldMinutes: 45m,
            stopAbsBasisPct: 1.5m,
            out string softReason,
            hardMaxHoldMinutes: 180m));
        Assert.Contains("time-stop", softReason, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("flat", softReason, StringComparison.OrdinalIgnoreCase);

        // Hard 180м while still favorable — do not crystallize fees (v1.0.6).
        Assert.False(CarryTradeBasisSpreadLogic.ShouldCloseBasisPosition(
            signedBasisPctNow: 0.40m,
            exitBasisPct: 0.05m,
            pnlTradingUsdt: -0.20m,
            minTradingProfitUsdt: 0.04m,
            holdMinutes: 180m,
            maxHoldMinutes: 45m,
            stopAbsBasisPct: 1.5m,
            out _,
            hardMaxHoldMinutes: 180m,
            absoluteMaxHoldMinutes: 720m));

        // Hard 180м when thesis dead (signed ≤ exit) and trading loss.
        Assert.True(CarryTradeBasisSpreadLogic.ShouldCloseBasisPosition(
            signedBasisPctNow: 0.01m,
            exitBasisPct: 0.05m,
            pnlTradingUsdt: -0.20m,
            minTradingProfitUsdt: 0.04m,
            holdMinutes: 180m,
            maxHoldMinutes: 45m,
            stopAbsBasisPct: 1.5m,
            out string hardReason,
            hardMaxHoldMinutes: 180m,
            absoluteMaxHoldMinutes: 720m));
        Assert.Contains("hard time-stop", hardReason, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("thesis dead", hardReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BasisSpread_ShouldClose_TpTakesPriority()
    {
        Assert.True(CarryTradeBasisSpreadLogic.ShouldCloseBasisPosition(
            signedBasisPctNow: 0.80m,
            exitBasisPct: 0.05m,
            pnlTradingUsdt: 0.05m,
            minTradingProfitUsdt: 0.04m,
            holdMinutes: 5m,
            maxHoldMinutes: 45m,
            stopAbsBasisPct: 1.5m,
            out string reason));
        Assert.Contains("basis TP", reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BasisSpread_ClassifyExitKind()
    {
        Assert.Equal("BasisTp", CarryTradeBasisSpreadLogic.ClassifyBasisExitKind(
            "basis TP trading PnL 0.0500 > 0.0400"));
        Assert.Equal("BasisConverged", CarryTradeBasisSpreadLogic.ClassifyBasisExitKind(
            "basis converged 0.020% ≤ exit 0.050%"));
        Assert.Equal("BasisTimeStop", CarryTradeBasisSpreadLogic.ClassifyBasisExitKind(
            "basis time-stop hold=60m ≥ 45m (flat+)"));
        Assert.Equal("BasisHardTimeStop", CarryTradeBasisSpreadLogic.ClassifyBasisExitKind(
            "basis hard time-stop hold=180m ≥ 180m (thesis dead)"));
        Assert.Equal("BasisHardTimeStop", CarryTradeBasisSpreadLogic.ClassifyBasisExitKind(
            "basis hard time-stop (absolute) hold=720m ≥ 720m"));
        Assert.Equal("BasisStop", CarryTradeBasisSpreadLogic.ClassifyBasisExitKind(
            "basis stop -1.600% ≤ -1.500%"));
    }

    [Fact]
    public void BasisSpread_ShouldClose_FavorableWideIsNotAbsStop()
    {
        Assert.False(CarryTradeBasisSpreadLogic.ShouldCloseBasisPosition(
            signedBasisPctNow: 2.2m,
            exitBasisPct: 0.05m,
            pnlTradingUsdt: -0.05m,
            minTradingProfitUsdt: 0.04m,
            holdMinutes: 1m,
            maxHoldMinutes: 45m,
            stopAbsBasisPct: 1.5m,
            out _,
            hardMaxHoldMinutes: 180m));
    }

    [Fact]
    public void BasisSpread_ShouldClose_AdverseSignedStop()
    {
        Assert.True(CarryTradeBasisSpreadLogic.ShouldCloseBasisPosition(
            signedBasisPctNow: -1.6m,
            exitBasisPct: 0.05m,
            pnlTradingUsdt: 0.02m,
            minTradingProfitUsdt: 0.04m,
            holdMinutes: 1m,
            maxHoldMinutes: 45m,
            stopAbsBasisPct: 1.5m,
            out string reason,
            hardMaxHoldMinutes: 180m));
        Assert.Contains("basis stop", reason, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("|", reason);
    }

    [Fact]
    public void BasisSpread_ShouldEnter_SkipsAlreadyInStopZone()
    {
        // ask 100 / bid 101.6 → signed ≈ 1.587% ≥ Stop Abs 1.5%
        Assert.False(CarryTradeBasisSpreadLogic.ShouldEnterBasis(
            askLong: 100m,
            bidShort: 101.6m,
            minBasisPct: 0.50m,
            maxSanityPct: 5m,
            out decimal signedWide,
            out string block,
            stopAbsBasisPct: 1.5m));
        Assert.True(signedWide >= 1.5m);
        Assert.Contains("Stop Abs", block, StringComparison.OrdinalIgnoreCase);

        Assert.True(CarryTradeBasisSpreadLogic.ShouldEnterBasis(
            askLong: 100m,
            bidShort: 100.8m,
            minBasisPct: 0.50m,
            maxSanityPct: 5m,
            out decimal signedOk,
            out _,
            stopAbsBasisPct: 1.5m));
        Assert.True(signedOk >= 0.50m);
        Assert.True(signedOk < 1.5m);
    }

    [Fact]
    public void BasisSpread_ShouldClose_UnknownPnlDoesNotConvergeOrSoftStop()
    {
        Assert.False(CarryTradeBasisSpreadLogic.ShouldCloseBasisPosition(
            signedBasisPctNow: 0.00m,
            exitBasisPct: 0.05m,
            pnlTradingUsdt: 0m,
            minTradingProfitUsdt: 0.04m,
            holdMinutes: 51m,
            maxHoldMinutes: 45m,
            stopAbsBasisPct: 1.5m,
            out _,
            hardMaxHoldMinutes: 180m,
            pnlKnown: false));

        Assert.True(CarryTradeBasisSpreadLogic.ShouldCloseBasisPosition(
            signedBasisPctNow: 0.00m,
            exitBasisPct: 0.05m,
            pnlTradingUsdt: 0m,
            minTradingProfitUsdt: 0.04m,
            holdMinutes: 51m,
            maxHoldMinutes: 45m,
            stopAbsBasisPct: 1.5m,
            out string knownReason,
            hardMaxHoldMinutes: 180m,
            pnlKnown: true));
        Assert.Contains("converged", knownReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BasisSpread_IsUntradeableTicker_SkipsNumericAndSingleChar()
    {
        Assert.True(CarryTradeBasisSpreadLogic.IsUntradeableTicker("4"));
        Assert.True(CarryTradeBasisSpreadLogic.IsUntradeableTicker("X"));
        Assert.True(CarryTradeBasisSpreadLogic.IsUntradeableTicker(""));
        Assert.True(CarryTradeBasisSpreadLogic.IsUntradeableTicker("42"));
        Assert.False(CarryTradeBasisSpreadLogic.IsUntradeableTicker("COW"));
        Assert.False(CarryTradeBasisSpreadLogic.IsUntradeableTicker("1INCH"));
        Assert.False(CarryTradeBasisSpreadLogic.IsUntradeableTicker("1000SATS"));
    }

    [Fact]
    public void BasisSpread_ShouldClose_HardUnknownQuotesAndAbsoluteCeiling()
    {
        Assert.True(CarryTradeBasisSpreadLogic.ShouldCloseBasisPosition(
            signedBasisPctNow: 0.40m,
            exitBasisPct: 0.05m,
            pnlTradingUsdt: 0m,
            minTradingProfitUsdt: 0.04m,
            holdMinutes: 180m,
            maxHoldMinutes: 45m,
            stopAbsBasisPct: 1.5m,
            out string unknownReason,
            hardMaxHoldMinutes: 180m,
            pnlKnown: false,
            absoluteMaxHoldMinutes: 720m));
        Assert.Contains("quotes unknown", unknownReason, StringComparison.OrdinalIgnoreCase);

        Assert.True(CarryTradeBasisSpreadLogic.ShouldCloseBasisPosition(
            signedBasisPctNow: 0.40m,
            exitBasisPct: 0.05m,
            pnlTradingUsdt: -0.08m,
            minTradingProfitUsdt: 0.04m,
            holdMinutes: 720m,
            maxHoldMinutes: 45m,
            stopAbsBasisPct: 1.5m,
            out string absReason,
            hardMaxHoldMinutes: 180m,
            pnlKnown: true,
            absoluteMaxHoldMinutes: 720m));
        Assert.Contains("absolute", absReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ArchiveTradingPnl_MissingExit_IsUnknownNotFakeFill()
    {
        Assert.False(CarryTradeArchiveTradingPnlLogic.TryCalculate(
            entryLong: 1m,
            entryShort: 1.01m,
            exitLong: 1.02m,
            exitShort: 0m,
            volume: 50m,
            commissionLongFraction: 0.001m,
            commissionShortFraction: 0.001m,
            out decimal pnlMissing,
            out string missingReason));
        Assert.Equal(0m, pnlMissing);
        Assert.Contains("pnl_unknown", missingReason, StringComparison.OrdinalIgnoreCase);

        Assert.True(CarryTradeArchiveTradingPnlLogic.TryCalculate(
            1m, 1.01m, 1.002m, 1.008m, 50m, 0.001m, 0.001m,
            out decimal pnlOk,
            out string okReason));
        Assert.Equal(string.Empty, okReason);
        Assert.NotEqual(0m, pnlOk);

        Assert.Contains(
            "pnl_unknown",
            CarryTradeArchiveTradingPnlLogic.AppendUnknownFlag(
                "basis hard time-stop hold=180m ≥ 180m (thesis dead)",
                "pnl_unknown: missing exit price"),
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ClosingState_RecoversWhenNoOwnedLegs()
    {
        Assert.True(CarryTradeClosingStateRecoveryLogic.ShouldRecoverFromStuckClosing(
            SignalBotState.Closing, hasOwnedOpenCarryLegs: false));
        Assert.False(CarryTradeClosingStateRecoveryLogic.ShouldRecoverFromStuckClosing(
            SignalBotState.Closing, hasOwnedOpenCarryLegs: true));
        Assert.False(CarryTradeClosingStateRecoveryLogic.ShouldRecoverFromStuckClosing(
            SignalBotState.WaitingFunding, hasOwnedOpenCarryLegs: false));
    }

    [Fact]
    public void BasisShadow_BuildSkipRow_CounterfactualPriceOrient()
    {
        var row = CarryTradeBasisShadowStore.BuildSkipRow(
            coin: "GWEI",
            longEx: "bybit",
            shortEx: "bitget",
            askLong: 0.024m,
            bidShort: 0.0237m,
            bidLong: 0.02395m,
            askShort: 0.02375m,
            fundingLongOsEngine: 0.0001m,
            fundingShortOsEngine: 0.0005m,
            volume: 1m,
            commissionLongFraction: 0.001m,
            commissionShortFraction: 0.001m,
            includeShortFunding: true,
            filterLimitPct: 1.0m,
            maxSanityPct: 8m,
            targetFundingUtc: "2026-07-26 04:00:00",
            eventUtc: DateTime.UtcNow);

        Assert.Equal("GWEI", row.Coin);
        Assert.True(row.PriceSpreadAbsPct > 1.0m);
        Assert.True(row.SignedBasisPct < 0m);
        // After swap, price-orient basis should flip toward favorable
        Assert.True(row.PriceOrientBasisPct > row.SignedBasisPct);
        Assert.False(row.IsGarbage);
    }

    [Fact]
    public void BasisShadow_Throttle_RespectsInterval()
    {
        var map = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        var sync = new object();
        DateTime t0 = DateTime.UtcNow;
        Assert.True(CarryTradeBasisShadowThrottle.ShouldLog(
            map, sync, "AAA", TimeSpan.FromMinutes(5), t0, TimeSpan.FromHours(6)));
        Assert.False(CarryTradeBasisShadowThrottle.ShouldLog(
            map, sync, "AAA", TimeSpan.FromMinutes(5), t0.AddMinutes(1), TimeSpan.FromHours(6)));
        Assert.True(CarryTradeBasisShadowThrottle.ShouldLog(
            map, sync, "AAA", TimeSpan.FromMinutes(5), t0.AddMinutes(6), TimeSpan.FromHours(6)));
    }

    [Fact]
    public void ParseLines_ValidCsv_ReturnsOneRecord()
    {
        var records = SignalCsvParser.ParseLines(new[] { SampleCsvHeader, SampleCsvRow });

        Assert.Single(records);
        Assert.Equal("BTC/USDT", records[0].Symbol);
        Assert.Equal("binance", records[0].LegLongExchange);
        Assert.Equal("bybit", records[0].LegShortExchange);
        Assert.Equal(0.05m, records[0].PnlPct);
        Assert.NotNull(records[0].NextFundingLongTime);
        Assert.NotNull(records[0].CreatedAt);
    }

    [Fact]
    public void ParseLines_EmptyFile_ReturnsEmpty()
    {
        var records = SignalCsvParser.ParseLines(Array.Empty<string>());
        Assert.Empty(records);
    }

    [Fact]
    public void BuildFingerprint_ChangesWhenCreatedAtChanges()
    {
        var records = SignalCsvParser.ParseLines(new[] { SampleCsvHeader, SampleCsvRow });
        string fp1 = SignalCsvParser.BuildFingerprint(records);

        string row2 = SampleCsvRow.Replace("08:41:22", "09:00:00");
        var records2 = SignalCsvParser.ParseLines(new[] { SampleCsvHeader, row2 });
        string fp2 = SignalCsvParser.BuildFingerprint(records2);

        Assert.NotEqual(fp1, fp2);
    }

    [Fact]
    public void CoinNameNormalizer_StripsSuffixes()
    {
        string result = CoinNameNormalizer.GetBaseCoinName("BTC-USDT-SWAP", ".P, -USDT-SWAP, USDT, /USDT");
        Assert.Equal("BTC", result);
    }

    [Fact]
    public void CoinNameNormalizer_SignalSymbol()
    {
        string result = CoinNameNormalizer.GetBaseCoinFromSignalSymbol("ETH/USDT", "/USDT");
        Assert.Equal("ETH", result);
    }

    [Fact]
    public void ExchangeIndexResolver_MatchesConfiguredId()
    {
        var ids = new[] { "binance", "bybit", "okx", "bitget" };
        var tabs = new[] { "Binance Futures", "Bybit", "OKX", "BitGet" };

        Assert.Equal(0, ExchangeIndexResolver.Resolve("binance", ids, tabs));
        Assert.Equal(1, ExchangeIndexResolver.Resolve("BYBIT", ids, tabs));
        Assert.Equal(-1, ExchangeIndexResolver.Resolve("unknown", ids, tabs));
    }

    [Fact]
    public void ExchangeIndexResolver_FallbackToTabName()
    {
        var ids = new[] { "", "", "", "" };
        var tabs = new[] { "Binance Futures", "Bybit Perp", "OKX Swap", "BitGet" };

        Assert.Equal(2, ExchangeIndexResolver.Resolve("okx", ids, tabs));
    }

    [Fact]
    public void IsScheduledHourMinuteReached_TriggersAtConfiguredMinute()
    {
        var now = new DateTime(2026, 6, 21, 15, 35, 0, DateTimeKind.Utc);
        Assert.True(FundingTimingLogic.IsScheduledHourMinuteReached(now, 35, DateTime.MinValue));
    }

    [Fact]
    public void IsScheduledHourMinuteReached_DoesNotTriggerBeforeConfiguredMinute()
    {
        var now = new DateTime(2026, 6, 21, 15, 34, 59, DateTimeKind.Utc);
        Assert.False(FundingTimingLogic.IsScheduledHourMinuteReached(now, 35, DateTime.MinValue));
    }

    [Fact]
    public void IsScheduledHourMinuteReached_OncePerHour()
    {
        var now = new DateTime(2026, 6, 21, 15, 40, 0, DateTimeKind.Utc);
        var lastScan = new DateTime(2026, 6, 21, 15, 36, 0, DateTimeKind.Utc);
        Assert.False(FundingTimingLogic.IsScheduledHourMinuteReached(now, 35, lastScan));
    }

    [Fact]
    public void ShouldAllowCatchUpScan_RequiresOpenAtPlusWarmLead()
    {
        Assert.True(FundingTimingLogic.ShouldAllowCatchUpScan(20, 5, 60, 15));
        Assert.False(FundingTimingLogic.ShouldAllowCatchUpScan(19, 5, 60, 15));
        Assert.False(FundingTimingLogic.ShouldAllowCatchUpScan(61, 5, 60, 15));
        Assert.False(FundingTimingLogic.ShouldAllowCatchUpScan(0, 5, 60, 15));
    }

    [Fact]
    public void CsvCreatedAtCoversScheduledHour_SameHourAfterScheduled()
    {
        var now = new DateTime(2026, 7, 5, 8, 45, 0, DateTimeKind.Utc);
        var created = new DateTime(2026, 7, 5, 8, 36, 0, DateTimeKind.Utc);
        Assert.True(FundingTimingLogic.CsvCreatedAtCoversScheduledHour(now, created, 35));
        Assert.False(FundingTimingLogic.CsvCreatedAtCoversScheduledHour(now, created.AddHours(-1), 35));
    }

    [Fact]
    public void ShortListScanScheduleLogic_CatchUpAfterMissedPrimary()
    {
        var now = new DateTime(2026, 7, 5, 8, 40, 0, DateTimeKind.Utc);
        bool ok = ShortListScanScheduleLogic.TryResolveScanStart(
            now,
            scheduledMinute: 35,
            lastCompletedUtc: DateTime.MinValue,
            csvCreatedAtUtc: DateTime.MinValue,
            catchUpEnabled: true,
            primaryGraceMinutes: 4,
            openAtMinutesBeforeFunding: 5,
            maxMinutesBeforeFunding: 60,
            warmLeadMinutes: 15,
            out bool isCatchUp,
            out string blockReason);
        Assert.True(ok);
        Assert.True(isCatchUp);
        Assert.Empty(blockReason);
    }

    [Fact]
    public void ShortListScanScheduleLogic_SkipsCatchUpWhenWindowTooSmall()
    {
        var now = new DateTime(2026, 7, 5, 8, 56, 0, DateTimeKind.Utc);
        bool ok = ShortListScanScheduleLogic.TryResolveScanStart(
            now,
            scheduledMinute: 35,
            lastCompletedUtc: DateTime.MinValue,
            csvCreatedAtUtc: DateTime.MinValue,
            catchUpEnabled: true,
            primaryGraceMinutes: 4,
            openAtMinutesBeforeFunding: 5,
            maxMinutesBeforeFunding: 60,
            warmLeadMinutes: 15,
            out bool isCatchUp,
            out string blockReason);
        Assert.False(ok);
        Assert.False(isCatchUp);
        Assert.Contains("openAt+warm", blockReason);
    }

    [Fact]
    public void ShortListScanScheduleLogic_PrimaryWithinGrace()
    {
        var now = new DateTime(2026, 7, 5, 8, 37, 0, DateTimeKind.Utc);
        bool ok = ShortListScanScheduleLogic.TryResolveScanStart(
            now,
            scheduledMinute: 35,
            lastCompletedUtc: DateTime.MinValue,
            csvCreatedAtUtc: DateTime.MinValue,
            catchUpEnabled: true,
            primaryGraceMinutes: 4,
            openAtMinutesBeforeFunding: 5,
            maxMinutesBeforeFunding: 60,
            warmLeadMinutes: 15,
            out bool isCatchUp,
            out _);
        Assert.True(ok);
        Assert.False(isCatchUp);
    }

    [Fact]
    public void ShortListScanScheduleLogic_SkipsWhenCsvAlreadyFresh()
    {
        var now = new DateTime(2026, 7, 5, 8, 50, 0, DateTimeKind.Utc);
        var csvCreated = new DateTime(2026, 7, 5, 8, 36, 30, DateTimeKind.Utc);
        bool ok = ShortListScanScheduleLogic.TryResolveScanStart(
            now,
            scheduledMinute: 35,
            lastCompletedUtc: DateTime.MinValue,
            csvCreatedAtUtc: csvCreated,
            catchUpEnabled: true,
            primaryGraceMinutes: 4,
            openAtMinutesBeforeFunding: 5,
            maxMinutesBeforeFunding: 60,
            warmLeadMinutes: 15,
            out _,
            out string blockReason);
        Assert.False(ok);
        Assert.Contains("CSV", blockReason);
    }

    [Fact]
    public void ShouldOpenBeforeFunding_WithinWindow()
    {
        Assert.True(FundingTimingLogic.ShouldOpenBeforeFunding(5, 60, 5, false));
        Assert.True(FundingTimingLogic.ShouldOpenBeforeFunding(3, 60, 5, false));
        Assert.False(FundingTimingLogic.ShouldOpenBeforeFunding(30, 60, 5, false));
    }

    [Fact]
    public void ShouldOpenBeforeFunding_OutsideWindow()
    {
        Assert.False(FundingTimingLogic.ShouldOpenBeforeFunding(0, 60, 5, false));
        Assert.False(FundingTimingLogic.ShouldOpenBeforeFunding(-5, 60, 5, false));
        Assert.False(FundingTimingLogic.ShouldOpenBeforeFunding(61, 60, 5, false));
        Assert.False(FundingTimingLogic.ShouldOpenBeforeFunding(6, 60, 5, false));
        Assert.False(FundingTimingLogic.ShouldOpenBeforeFunding(3, 60, 5, true));
    }

    [Fact]
    public void CarryTradeFundingTimeLogic_PinsTimeWithinSettlementHour()
    {
        DateTime cached = DateTime.MinValue;
        var now = new DateTime(2026, 6, 24, 18, 0, 0, DateTimeKind.Utc);
        var settlement = new DateTime(2026, 6, 24, 19, 0, 0, DateTimeKind.Utc);

        Assert.True(CarryTradeFundingTimeLogic.TryApplyNextFundingTime(ref cached, settlement, now));
        Assert.False(CarryTradeFundingTimeLogic.TryApplyNextFundingTime(
            ref cached,
            settlement.AddSeconds(30),
            now));
        Assert.Equal(settlement, cached.ToUniversalTime());
    }

    [Fact]
    public void HasFundingSettlementInNearestHour_RequiresSettlementWithinSixtyMinutes()
    {
        var now = new DateTime(2026, 6, 24, 18, 30, 0, DateTimeKind.Utc);
        var inHour = now.AddMinutes(25);
        var tooFar = now.AddMinutes(90);

        Assert.True(FundingTimingLogic.HasFundingSettlementInNearestHour(now, inHour, DateTime.MinValue));
        Assert.False(FundingTimingLogic.HasFundingSettlementInNearestHour(now, tooFar, DateTime.MinValue));
    }

    [Fact]
    public void IsWithinWarmTier_EligibleWhenSettlementWithinTier()
    {
        var now = new DateTime(2026, 6, 29, 18, 0, 0, DateTimeKind.Utc);
        var hot = now.AddMinutes(40);      // within 60 (hot)
        var warm = now.AddMinutes(110);    // within 120 (warm)
        var cold = now.AddMinutes(180);    // beyond 120 (cold)

        Assert.True(FundingTimingLogic.IsWithinWarmTier(now, hot, DateTime.MinValue, 120));
        Assert.True(FundingTimingLogic.IsWithinWarmTier(now, warm, DateTime.MinValue, 120));
        Assert.False(FundingTimingLogic.IsWithinWarmTier(now, cold, DateTime.MinValue, 120));
    }

    [Fact]
    public void IsWithinWarmTier_BoundaryIsInclusive()
    {
        var now = new DateTime(2026, 6, 29, 18, 0, 0, DateTimeKind.Utc);
        var exactly = now.AddMinutes(120);
        var justOver = now.AddMinutes(120).AddSeconds(30);

        Assert.True(FundingTimingLogic.IsWithinWarmTier(now, exactly, DateTime.MinValue, 120));
        Assert.False(FundingTimingLogic.IsWithinWarmTier(now, justOver, DateTime.MinValue, 120));
    }

    [Fact]
    public void IsWithinWarmTier_UsesNearestLegAndIgnoresPastUnknown()
    {
        var now = new DateTime(2026, 6, 29, 18, 0, 0, DateTimeKind.Utc);
        var past = now.AddMinutes(-30);
        var warm = now.AddMinutes(90);

        // nearest FUTURE leg (90 min) decides; past leg ignored
        Assert.True(FundingTimingLogic.IsWithinWarmTier(now, past, warm, 120));
        // both unknown/past → not eligible (cold)
        Assert.False(FundingTimingLogic.IsWithinWarmTier(now, past, DateTime.MinValue, 120));
        Assert.False(FundingTimingLogic.IsWithinWarmTier(now, DateTime.MinValue, DateTime.MinValue, 120));
    }

    [Fact]
    public void TryObserveFundingTime_KeepsLaterPastSlot()
    {
        DateTime cached = new DateTime(2026, 8, 25, 4, 0, 0, DateTimeKind.Utc);
        var now = new DateTime(2026, 8, 25, 8, 16, 0, DateTimeKind.Utc);
        var csvSlot = new DateTime(2026, 8, 25, 8, 0, 0, DateTimeKind.Utc);

        Assert.True(CarryTradeFundingTimeLogic.TryObserveFundingTime(ref cached, csvSlot, now));
        Assert.Equal(csvSlot, cached.ToUniversalTime());
    }

    [Fact]
    public void TryObserveFundingTime_DoesNotRegressFutureEstimateWithPastTick()
    {
        DateTime cached = new DateTime(2026, 8, 25, 16, 0, 0, DateTimeKind.Utc);
        var now = new DateTime(2026, 8, 25, 8, 16, 0, DateTimeKind.Utc);
        var stale = new DateTime(2026, 8, 25, 8, 0, 0, DateTimeKind.Utc);

        Assert.False(CarryTradeFundingTimeLogic.TryObserveFundingTime(ref cached, stale, now));
        Assert.Equal(new DateTime(2026, 8, 25, 16, 0, 0, DateTimeKind.Utc), cached.ToUniversalTime());
    }

    [Fact]
    public void TryRollForwardExpiredFundingTime_8hFromJustPassedSlot()
    {
        DateTime cached = new DateTime(2026, 8, 25, 8, 0, 0, DateTimeKind.Utc);
        var now = new DateTime(2026, 8, 25, 8, 16, 0, DateTimeKind.Utc);

        Assert.True(CarryTradeFundingTimeLogic.TryRollForwardExpiredFundingTime(ref cached, 8, now));
        Assert.Equal(new DateTime(2026, 8, 25, 16, 0, 0, DateTimeKind.Utc), cached.ToUniversalTime());
    }

    [Fact]
    public void TryRollForwardExpiredFundingTime_1hAnd4h()
    {
        var now = new DateTime(2026, 8, 25, 8, 16, 0, DateTimeKind.Utc);
        DateTime hourly = new DateTime(2026, 8, 25, 8, 0, 0, DateTimeKind.Utc);
        DateTime four = new DateTime(2026, 8, 25, 8, 0, 0, DateTimeKind.Utc);

        Assert.True(CarryTradeFundingTimeLogic.TryRollForwardExpiredFundingTime(ref hourly, 1, now));
        Assert.Equal(new DateTime(2026, 8, 25, 9, 0, 0, DateTimeKind.Utc), hourly.ToUniversalTime());
        Assert.True(CarryTradeFundingTimeLogic.TryRollForwardExpiredFundingTime(ref four, 4, now));
        Assert.Equal(new DateTime(2026, 8, 25, 12, 0, 0, DateTimeKind.Utc), four.ToUniversalTime());
    }

    [Fact]
    public void TryRollForwardExpiredFundingTime_RejectsUntrustedIntervalAndStalePin()
    {
        var now = new DateTime(2026, 8, 25, 8, 16, 0, DateTimeKind.Utc);
        DateTime justPassed = new DateTime(2026, 8, 25, 8, 0, 0, DateTimeKind.Utc);
        DateTime stale = new DateTime(2026, 8, 25, 4, 0, 0, DateTimeKind.Utc);
        DateTime future = new DateTime(2026, 8, 25, 16, 0, 0, DateTimeKind.Utc);

        Assert.False(CarryTradeFundingTimeLogic.TryRollForwardExpiredFundingTime(ref justPassed, 3, now));
        Assert.Equal(new DateTime(2026, 8, 25, 8, 0, 0, DateTimeKind.Utc), justPassed.ToUniversalTime());
        Assert.False(CarryTradeFundingTimeLogic.TryRollForwardExpiredFundingTime(ref stale, 8, now));
        Assert.False(CarryTradeFundingTimeLogic.TryRollForwardExpiredFundingTime(ref future, 8, now));
    }

    [Fact]
    public void IsWithinWarmTier_GraceKeepsJustExpiredWhenNoFutureSlot()
    {
        var now = new DateTime(2026, 8, 25, 8, 16, 0, DateTimeKind.Utc);
        var expired = new DateTime(2026, 8, 25, 8, 0, 0, DateTimeKind.Utc);

        Assert.True(FundingTimingLogic.IsWithinWarmTier(
            now, expired, DateTime.MinValue, 120, 20));
        Assert.False(FundingTimingLogic.IsWithinWarmTier(
            now, expired, DateTime.MinValue, 120, 0));
    }

    [Fact]
    public void IsWithinWarmTier_GraceDoesNotKeepOldExpiredOrFarFuture()
    {
        var now = new DateTime(2026, 8, 25, 8, 25, 0, DateTimeKind.Utc);
        var expired = new DateTime(2026, 8, 25, 8, 0, 0, DateTimeKind.Utc);
        var next8h = new DateTime(2026, 8, 25, 16, 0, 0, DateTimeKind.Utc);

        Assert.False(FundingTimingLogic.IsWithinWarmTier(
            now, expired, DateTime.MinValue, 120, 20));
        Assert.False(FundingTimingLogic.IsWithinWarmTier(
            now, next8h, DateTime.MinValue, 120, 20));
        Assert.True(FundingTimingLogic.IsWithinWarmTier(
            now, next8h, DateTime.MinValue, 480, 20));
    }

    [Fact]
    public void IsWithinWarmTier_TieringDisabledTreatsAllEligible()
    {
        var now = new DateTime(2026, 6, 29, 18, 0, 0, DateTimeKind.Utc);
        var farAway = now.AddMinutes(600);

        // warmTierMinutes <= 0 → tiering off → always eligible (even unknown time)
        Assert.True(FundingTimingLogic.IsWithinWarmTier(now, farAway, DateTime.MinValue, 0));
        Assert.True(FundingTimingLogic.IsWithinWarmTier(now, DateTime.MinValue, DateTime.MinValue, 0));
    }

    private static WarmPairRankInput BuildWarmRankInput(
        string coin,
        DateTime nowUtc,
        double minutesToFunding,
        decimal fundingSpread = 0.01m,
        bool isAlreadyWarm = false,
        bool hasOpenLegs = false)
    {
        DateTime fundingUtc = nowUtc.AddMinutes(minutesToFunding);
        return new WarmPairRankInput
        {
            Coin = coin,
            NextFundingTimeLong = fundingUtc,
            NextFundingTimeShort = fundingUtc,
            FundingLong = 0m,
            FundingShort = fundingSpread,
            IsAlreadyWarm = isAlreadyWarm,
            HasOpenLegs = hasOpenLegs
        };
    }

    [Fact]
    public void WarmPairSelection_Cap20_From24_ReturnsExactly20UniqueCoins()
    {
        var now = new DateTime(2026, 7, 1, 18, 40, 0, DateTimeKind.Utc);
        var pairs = Enumerable.Range(1, 24)
            .Select(i => BuildWarmRankInput($"COIN{i}", now, minutesToFunding: 30 + i, fundingSpread: 0.001m * i))
            .ToList();

        var selection = WarmPairSelectionLogic.Select(pairs, cap: 20, now, openAtMinutesBeforeFunding: 5);

        Assert.Equal(20, selection.Selected.Count);
        Assert.Equal(20, selection.Selected.Select(p => p.Coin).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void WarmPairSelection_PrioritizesImminentInWindow_OverDistantHigherSpread()
    {
        var now = new DateTime(2026, 7, 1, 19, 47, 0, DateTimeKind.Utc);
        var imminentTaiko = BuildWarmRankInput("TAIKO", now, minutesToFunding: 8, fundingSpread: 0.001m);
        var distant = BuildWarmRankInput("FARAWAY", now, minutesToFunding: 90, fundingSpread: 0.5m);

        var selection = WarmPairSelectionLogic.Select(
            new[] { distant, imminentTaiko },
            cap: 1,
            now,
            openAtMinutesBeforeFunding: 5);

        Assert.Single(selection.Selected);
        Assert.Equal("TAIKO", selection.Selected[0].Coin);
        Assert.Empty(selection.ImminentExcludedCoins);
    }

    [Fact]
    public void WarmPairSelection_ImminentExcluded_ReportsCoinsInWindowBeyondCap()
    {
        var now = new DateTime(2026, 7, 1, 19, 47, 0, DateTimeKind.Utc);
        var imminentTaiko = BuildWarmRankInput("TAIKO", now, minutesToFunding: 8, fundingSpread: 0.001m);
        var imminentLab = BuildWarmRankInput("LAB", now, minutesToFunding: 6, fundingSpread: 0.5m);

        var selection = WarmPairSelectionLogic.Select(
            new[] { imminentTaiko, imminentLab },
            cap: 1,
            now,
            openAtMinutesBeforeFunding: 5);

        Assert.Equal(2, selection.Selected.Count);
        Assert.Contains(selection.Selected, p => p.Coin == "LAB");
        Assert.Contains(selection.Selected, p => p.Coin == "TAIKO");
        Assert.Empty(selection.ImminentExcludedCoins);
    }

    [Fact]
    public void WarmPairSelection_CarryoverWinsWithinSameFundingBucket()
    {
        var now = new DateTime(2026, 7, 1, 18, 52, 0, DateTimeKind.Utc);
        var carryover = BuildWarmRankInput("WARM", now, minutesToFunding: 25, fundingSpread: 0.001m, isAlreadyWarm: true);
        var newcomer = BuildWarmRankInput("NEW", now, minutesToFunding: 25, fundingSpread: 0.5m);

        var selection = WarmPairSelectionLogic.Select(
            new[] { newcomer, carryover },
            cap: 1,
            now,
            openAtMinutesBeforeFunding: 5);

        Assert.Equal("WARM", selection.Selected[0].Coin);
        Assert.Equal(1, selection.CarriedOverCount);
    }

    [Fact]
    public void WarmPairSelection_OpenLegs_AlwaysIncluded_WithBestRankedWithinCap()
    {
        var now = new DateTime(2026, 7, 1, 18, 50, 0, DateTimeKind.Utc);
        var openLeg = BuildWarmRankInput("TAIKO", now, minutesToFunding: 25, hasOpenLegs: true);
        var rankedA = BuildWarmRankInput("LAB", now, minutesToFunding: 20, fundingSpread: 0.2m);
        var rankedB = BuildWarmRankInput("SLX", now, minutesToFunding: 22, fundingSpread: 0.1m);

        var selection = WarmPairSelectionLogic.Select(
            new[] { rankedB, rankedA, openLeg },
            cap: 2,
            now,
            openAtMinutesBeforeFunding: 5);

        Assert.Equal(2, selection.Selected.Count);
        Assert.Contains(selection.Selected, p => p.Coin == "TAIKO" && p.HasOpenLegs);
        Assert.Contains(selection.Selected, p => p.Coin == "LAB");
    }

    [Fact]
    public void WarmPairSelection_IsImminentEntryPriority_UsesOpenAtPlusBuffer()
    {
        var now = new DateTime(2026, 7, 1, 19, 50, 0, DateTimeKind.Utc);
        DateTime fundingIn12 = now.AddMinutes(12);

        Assert.True(WarmPairSelectionLogic.IsImminentEntryPriority(now, fundingIn12, fundingIn12, openAtMinutesBeforeFunding: 5));
        Assert.False(WarmPairSelectionLogic.IsImminentEntryPriority(now, now.AddMinutes(20), now.AddMinutes(20), openAtMinutesBeforeFunding: 5));
    }

    [Fact]
    public void WarmPairSelection_TwoOpenLegPairsSameCoin_DoesNotThrowOnDuplicateCoin()
    {
        var now = new DateTime(2026, 7, 7, 10, 56, 0, DateTimeKind.Utc);
        var recoveryLeg = BuildWarmRankInput("LAB", now, minutesToFunding: 20, hasOpenLegs: true);
        var csvLeg = BuildWarmRankInput("LAB", now, minutesToFunding: 20, hasOpenLegs: true, fundingSpread: 0.3m);

        var selection = WarmPairSelectionLogic.Select(
            new[] { recoveryLeg, csvLeg },
            cap: 1,
            now,
            openAtMinutesBeforeFunding: 5);

        Assert.Equal(2, selection.Selected.Count);
        Assert.All(selection.Selected, p => Assert.Equal("LAB", p.Coin, ignoreCase: true));
    }

    [Fact]
    public void WarmPairResolution_MergesRecoveryAndCsvOpenLegPairs_ForSameCoin()
    {
        var recovery = new CarryTradePair
        {
            SecurityName = "LAB",
            IsRecoveryOnly = true,
            PosLong = 471,
            HasOpenPosition = true,
            IsActive = true
        };
        var csvPair = new CarryTradePair
        {
            SecurityName = "LAB",
            PosLong = 473,
            PosShort = 474,
            HasOpenPosition = true,
            IsActive = true
        };
        var cold = new CarryTradePair
        {
            SecurityName = "SLX",
            IsActive = true,
            FundingLong = 0.001m,
            FundingShort = 0.002m
        };

        var eligible = new List<CarryTradePair> { recovery, csvPair, cold };
        var selected = new[]
        {
            BuildWarmRankInput("SLX", DateTime.UtcNow, minutesToFunding: 18, fundingSpread: 0.2m)
        };

        var merged = CarryTradeWarmPairResolutionLogic.MergePreservedAndSelectedWarmPairs(eligible, selected);

        Assert.Equal(3, merged.Count);
        Assert.Contains(recovery, merged);
        Assert.Contains(csvPair, merged);
        Assert.Contains(cold, merged);
    }

    [Fact]
    public void WarmPairResolution_CountDistinctWarmCoins_GroupsRecoveryAndCsv()
    {
        var pairs = new[]
        {
            new CarryTradePair { SecurityName = "LAB", PosLong = 1, HasOpenPosition = true },
            new CarryTradePair { SecurityName = "LAB", PosShort = 2, HasOpenPosition = true },
            new CarryTradePair { SecurityName = "SLX", IsActive = true }
        };

        Assert.Equal(2, CarryTradeWarmPairResolutionLogic.CountDistinctWarmCoins(pairs));
    }

    private static CarryTradePair BuildDiffPair(string coin, int longIdx, int shortIdx)
    {
        return new CarryTradePair
        {
            SecurityName = coin,
            LongExIdx = longIdx,
            ShortExIdx = shortIdx,
            IsActive = true
        };
    }

    [Fact]
    public void SignalCsvPairDiff_KeepsUnchangedOverlap_AndReportsAddedRemoved()
    {
        var previous = new[]
        {
            BuildDiffPair("SLX", 0, 1),
            BuildDiffPair("LAB", 2, 0)
        };
        var current = new[]
        {
            BuildDiffPair("SLX", 0, 1),
            BuildDiffPair("TAIKO", 1, 3)
        };

        var diff = SignalCsvPairDiffLogic.Compute(previous, current);

        Assert.Single(diff.Unchanged);
        Assert.Equal("SLX", diff.Unchanged[0].SecurityName);
        Assert.Single(diff.Added);
        Assert.Equal("TAIKO", diff.Added[0].SecurityName);
        Assert.Single(diff.Removed);
        Assert.Equal("LAB", diff.Removed[0].SecurityName);
        Assert.Empty(diff.Remapped);
    }

    [Fact]
    public void SignalCsvPairDiff_RemappedWhenLegIndicesChange()
    {
        var previous = new[] { BuildDiffPair("LAB", 0, 1) };
        var current = new[] { BuildDiffPair("LAB", 2, 0) };

        var diff = SignalCsvPairDiffLogic.Compute(previous, current);

        Assert.Empty(diff.Unchanged);
        Assert.Empty(diff.Added);
        Assert.Empty(diff.Removed);
        Assert.Single(diff.Remapped);
        Assert.Equal(0, diff.Remapped[0].Previous.LongExIdx);
        Assert.Equal(2, diff.Remapped[0].Current.LongExIdx);
    }

    [Fact]
    public void SignalCsvPairDiff_FirstLoadTreatsAllAsAdded()
    {
        var current = new[] { BuildDiffPair("SLX", 0, 1), BuildDiffPair("LAB", 2, 0) };

        var diff = SignalCsvPairDiffLogic.Compute(Array.Empty<CarryTradePair>(), current);

        Assert.Equal(2, diff.Added.Count);
        Assert.Empty(diff.Unchanged);
        Assert.Empty(diff.Removed);
        Assert.Empty(diff.Remapped);
    }

    [Fact]
    public void ShortListScanWatchdog_AbortsAfterTimeout()
    {
        var started = new DateTime(2026, 7, 1, 15, 40, 12, DateTimeKind.Utc);
        var before = started.AddMinutes(4).AddSeconds(59);
        var at = started.AddMinutes(5);

        Assert.False(ShortListScanWatchdogLogic.ShouldAbortHang(started, before, hangTimeoutMinutes: 5));
        Assert.True(ShortListScanWatchdogLogic.ShouldAbortHang(started, at, hangTimeoutMinutes: 5));
    }

    [Fact]
    public void ShortListScanWatchdog_DisabledWhenTimeoutZero()
    {
        var started = new DateTime(2026, 7, 1, 15, 40, 0, DateTimeKind.Utc);
        var later = started.AddHours(3);

        Assert.False(ShortListScanWatchdogLogic.ShouldAbortHang(started, later, hangTimeoutMinutes: 0));
    }

    [Fact]
    public void ShortListScanWatchdog_FormatAbortMessage_MentionsShortlistRequest()
    {
        string message = ShortListScanWatchdogLogic.FormatAbortMessage("FetchingCoinGlass", 6, 5);

        Assert.Contains("Scan hang watchdog", message);
        Assert.Contains("FetchingCoinGlass", message);
        Assert.Contains("📡 Запрос shortlist", message);
    }

    [Fact]
    public void ShortListScanWatchdog_TouchHeartbeat_ResetsTimer()
    {
        var started = new DateTime(2026, 7, 19, 11, 35, 0, DateTimeKind.Utc);
        var now = started.AddMinutes(10);
        ShortListScanWatchdogLogic.TouchHeartbeat(ref started, now);

        Assert.Equal(now, started);
        Assert.False(ShortListScanWatchdogLogic.ShouldAbortHang(started, now.AddMinutes(34), hangTimeoutMinutes: 35));
        Assert.True(ShortListScanWatchdogLogic.ShouldAbortHang(started, now.AddMinutes(35), hangTimeoutMinutes: 35));
    }

    [Fact]
    public void ShortListScanWatchdog_FormatAbortMessage_IncludesProgress()
    {
        string message = ShortListScanWatchdogLogic.FormatAbortMessage(
            "FetchingFundingRest", 35, 35, done: 900, total: 1800);

        Assert.Contains("FetchingFundingRest", message);
        Assert.Contains("900/1800", message);
        Assert.Contains("50%", message);
    }

    [Fact]
    public void ShortListScanWatchdog_EmergencyFundingOnly_WhenCatchUpTooLate()
    {
        // 5 мин до funding < openAt+warm(5+15) → обычный catch-up запрещён, emergency OK
        Assert.True(ShortListScanWatchdogLogic.ShouldScheduleEmergencyFundingOnly(
            minutesToNearestFunding: 5,
            openAtMinutesBeforeFunding: 5,
            warmLeadMinutes: 15,
            maxMinutesBeforeFunding: 60));

        // 25 мин ≥ 20 → обычный catch-up ещё возможен → emergency не нужен
        Assert.False(ShortListScanWatchdogLogic.ShouldScheduleEmergencyFundingOnly(
            minutesToNearestFunding: 25,
            openAtMinutesBeforeFunding: 5,
            warmLeadMinutes: 15,
            maxMinutesBeforeFunding: 60));

        // после funding
        Assert.False(ShortListScanWatchdogLogic.ShouldScheduleEmergencyFundingOnly(
            minutesToNearestFunding: 0,
            openAtMinutesBeforeFunding: 5,
            warmLeadMinutes: 15,
            maxMinutesBeforeFunding: 60));
    }

    [Fact]
    public void SignalCsvBaselineFallback_OnlyBtcEthSol_ReturnsTrue()
    {
        var records = new List<SignalCsvRecord>
        {
            new() { Symbol = "BTC/USDT" },
            new() { Symbol = "ETH/USDT" },
            new() { Symbol = "SOL/USDT" },
        };

        Assert.True(SignalCsvBaselineFallbackLogic.ContainsOnlyBaselineCoins(records, string.Empty));
    }

    [Fact]
    public void SignalCsvBaselineFallback_WithAltCoin_ReturnsFalse()
    {
        var records = new List<SignalCsvRecord>
        {
            new() { Symbol = "BTC/USDT" },
            new() { Symbol = "LAB/USDT" },
        };

        Assert.False(SignalCsvBaselineFallbackLogic.ContainsOnlyBaselineCoins(records, string.Empty));
    }

    [Fact]
    public void SignalCsvBaselineFallback_EmptyRecords_ReturnsFalse()
    {
        Assert.False(SignalCsvBaselineFallbackLogic.ContainsOnlyBaselineCoins(Array.Empty<SignalCsvRecord>(), string.Empty));
    }

    [Fact]
    public void SignalCsvFallbackPreserve_SkipWhenFallbackAndPreviousExists()
    {
        Assert.True(SignalCsvBaselineFallbackLogic.IsCoinGlassFallbackSource("fallback"));
        Assert.True(SignalCsvBaselineFallbackLogic.IsCoinGlassFallbackSource("Fallback"));
        Assert.False(SignalCsvBaselineFallbackLogic.IsCoinGlassFallbackSource("live"));
        Assert.False(SignalCsvBaselineFallbackLogic.IsCoinGlassFallbackSource(string.Empty));

        Assert.True(SignalCsvBaselineFallbackLogic.ShouldSkipCsvExportToPreservePrevious(
            isFallbackOrBaselineOnly: true,
            previousCsvExists: true));
        Assert.False(SignalCsvBaselineFallbackLogic.ShouldSkipCsvExportToPreservePrevious(
            isFallbackOrBaselineOnly: true,
            previousCsvExists: false));
        Assert.False(SignalCsvBaselineFallbackLogic.ShouldSkipCsvExportToPreservePrevious(
            isFallbackOrBaselineOnly: false,
            previousCsvExists: true));
        Assert.False(SignalCsvBaselineFallbackLogic.PreviousCsvExists(string.Empty));
        Assert.False(SignalCsvBaselineFallbackLogic.PreviousCsvExists(@"C:\nonexistent\path\current.csv"));
    }

    [Fact]
    public void CoinProvisionLogic_SkipWhenTabExistsOrExcluded()
    {
        Assert.True(CarryTradeCoinProvisionLogic.ShouldSkipProvision(tabAlreadyExists: true, sessionExcluded: false));
        Assert.True(CarryTradeCoinProvisionLogic.ShouldSkipProvision(tabAlreadyExists: false, sessionExcluded: true));
        Assert.False(CarryTradeCoinProvisionLogic.ShouldSkipProvision(tabAlreadyExists: false, sessionExcluded: false));
    }

    [Fact]
    public void CoinProvisionLogic_ReloadThrottle()
    {
        var last = new DateTime(2026, 7, 7, 10, 0, 0, DateTimeKind.Utc);
        var soon = last.AddMinutes(2);
        var later = last.AddMinutes(6);

        Assert.True(CarryTradeCoinProvisionLogic.ShouldThrottleReloadSecurities(
            last, soon, CarryTradeCoinProvisionLogic.DefaultReloadSecuritiesThrottle));
        Assert.False(CarryTradeCoinProvisionLogic.ShouldThrottleReloadSecurities(
            last, later, CarryTradeCoinProvisionLogic.DefaultReloadSecuritiesThrottle));
    }

    [Fact]
    public void CoinProvisionLogic_NeedsTabReloadAfterMerge()
    {
        Assert.False(CarryTradeCoinProvisionLogic.NeedsTabReloadAfterMerge(0, false, tabExists: true));
        Assert.True(CarryTradeCoinProvisionLogic.NeedsTabReloadAfterMerge(1, false, tabExists: false));
        Assert.True(CarryTradeCoinProvisionLogic.NeedsTabReloadAfterMerge(0, alreadyInSecuritiesNames: true, tabExists: false));
        Assert.False(CarryTradeCoinProvisionLogic.NeedsTabReloadAfterMerge(0, alreadyInSecuritiesNames: false, tabExists: false));
    }

    [Fact]
    public void CoinProvisionLogic_SecuritiesCatalogReady_EmptyOrBaseline()
    {
        Assert.False(CarryTradeCoinProvisionLogic.IsExchangeSecuritiesCatalogReady(
            0, baselineCoinListed: false, "bybit"));
        Assert.False(CarryTradeCoinProvisionLogic.IsExchangeSecuritiesCatalogReady(
            30, baselineCoinListed: false, "bybit"));
        Assert.True(CarryTradeCoinProvisionLogic.IsExchangeSecuritiesCatalogReady(
            30, baselineCoinListed: true, "bybit"));
        Assert.True(CarryTradeCoinProvisionLogic.IsExchangeSecuritiesCatalogReady(
            CarryTradeCoinProvisionLogic.MajorExchangeMinSecurities,
            baselineCoinListed: false,
            "bybit"));
        Assert.Equal(150, CarryTradeCoinProvisionLogic.GetMinSecuritiesForExchange("bybit"));
        Assert.Equal(50, CarryTradeCoinProvisionLogic.GetMinSecuritiesForExchange("unknown"));
    }

    [Fact]
    public void FundingAccumulator_ComputesPerLegAndNet()
    {
        var amounts = CarryTradeFundingAccumulatorLogic.ComputeSettlementAmounts(
            volume: 100m,
            fundingRateLong: 0.0001m,
            fundingRateShort: 0.0002m,
            askLong: 10m,
            bidShort: 10m,
            includeShortLegFunding: true);

        Assert.Equal(-0.1m, amounts.LongUsdt);
        Assert.Equal(0.2m, amounts.ShortUsdt);
        Assert.Equal(0.1m, amounts.NetUsdt);
    }

    [Fact]
    public void FundingLedger_AppendRestoreAndDelete()
    {
        string dir = Path.Combine(Path.GetTempPath(), "funding-ledger-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var pair = new CarryTradePair
            {
                SecurityName = "LAB",
                UniqueComment = "LAB_20260708_test",
                OpenVolume = 50m
            };

            DateTime settled = new DateTime(2026, 7, 8, 12, 0, 0, DateTimeKind.Utc);
            var amounts = CarryTradeFundingAccumulatorLogic.ComputeSettlementAmounts(
                50m, 0.0001m, 0.0002m, 2m, 2m, includeShortLegFunding: true);

            Assert.True(CarryTradeFundingLedgerStore.TryAppendSettlement(
                pair, settled, 0.0001m, 0.0002m, amounts, dir));
            Assert.Equal(1, pair.FundingSettlementCount);
            Assert.Equal(amounts.NetUsdt, pair.AccumulatedFundingNetUsdt);

            var restored = new CarryTradePair
            {
                SecurityName = "LAB",
                UniqueComment = "LAB_20260708_test"
            };
            Assert.True(CarryTradeFundingLedgerStore.TryRestorePair(restored, dir));
            Assert.Equal(pair.AccumulatedFundingNetUsdt, restored.AccumulatedFundingNetUsdt);
            Assert.Equal(settled, restored.LastProcessedSettlementUtc);

            Assert.False(CarryTradeFundingLedgerStore.TryAppendSettlement(
                pair, settled, 0.0001m, 0.0002m, amounts, dir));

            CarryTradeFundingLedgerStore.TryDelete(pair.UniqueComment, dir);
            Assert.False(File.Exists(CarryTradeFundingLedgerStore.BuildLedgerFilePath(dir, pair.UniqueComment)));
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
    public void TradeHistory_AppendReadAndArchiveLedger()
    {
        string dir = Path.Combine(Path.GetTempPath(), "trade-history-test-" + Guid.NewGuid().ToString("N"));
        string ledgerDir = Path.Combine(dir, "ledger");
        try
        {
            var pair = new CarryTradePair
            {
                SecurityName = "BTC",
                UniqueComment = "BTC_20260709_120000000_1",
                OpenVolume = 1m
            };
            DateTime settled = new DateTime(2026, 7, 9, 12, 0, 0, DateTimeKind.Utc);
            var amounts = CarryTradeFundingAccumulatorLogic.ComputeSettlementAmounts(
                1m, 0.0001m, 0.0002m, 50000m, 50000m, includeShortLegFunding: true);
            Assert.True(CarryTradeFundingLedgerStore.TryAppendSettlement(
                pair, settled, 0.0001m, 0.0002m, amounts, ledgerDir));

            var row = new CarryTradeTradeHistoryRow
            {
                UniqueComment = pair.UniqueComment,
                Coin = "BTC",
                LongExchange = "binance",
                ShortExchange = "bybit",
                OpenTimeUtc = settled.AddHours(-2),
                CloseTimeUtc = settled,
                HoldMinutes = 120m,
                Volume = 1m,
                EntryPnlPct = 0.05m,
                PnlTradingUsdt = 0.1m,
                PnlFundingUsdt = pair.AccumulatedFundingNetUsdt,
                PnlTotalUsdt = 0.1m + pair.AccumulatedFundingNetUsdt,
                ExitKind = "ArmedProfit",
                ExitReasonDetail = "PNL_trading=0.1000 USDT > 0",
                IsPaper = true
            };

            Assert.True(CarryTradeTradeHistoryStore.TryAppend(row, dir));
            Assert.False(CarryTradeTradeHistoryStore.TryAppend(row, dir));

            List<CarryTradeTradeHistoryRow> all = CarryTradeTradeHistoryStore.ReadAll(dir);
            Assert.Single(all);
            Assert.Equal("BTC", all[0].Coin);
            Assert.Equal("ArmedProfit", all[0].ExitKind);

            string durablePath = Path.Combine(dir, "Analysis", CarryTradeTradeHistoryStore.DurableCsvFileName);
            Assert.True(File.Exists(durablePath));
            string[] durableLines = File.ReadAllLines(durablePath);
            Assert.True(durableLines.Length >= 2);
            Assert.Contains(row.UniqueComment, durableLines[1], StringComparison.Ordinal);

            CarryTradeTradeHistoryStore.TryArchiveLedger(
                pair.UniqueComment,
                ledgerDir,
                Path.Combine(dir, "archive"));
            Assert.False(File.Exists(CarryTradeFundingLedgerStore.BuildLedgerFilePath(ledgerDir, pair.UniqueComment)));
            Assert.True(File.Exists(CarryTradeFundingLedgerStore.BuildLedgerFilePath(
                Path.Combine(dir, "archive"),
                pair.UniqueComment)));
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
    public void SelectiveEnforce_ShouldConnectTab_RespectsAllowedJournalAndManual()
    {
        Assert.True(CarryTradeSelectiveEnforceLogic.ShouldConnectTab(
            manuallyDisconnected: false, inAllowed: true, inJournalOpenLegTabs: false));
        Assert.True(CarryTradeSelectiveEnforceLogic.ShouldConnectTab(
            manuallyDisconnected: false, inAllowed: false, inJournalOpenLegTabs: true));
        Assert.False(CarryTradeSelectiveEnforceLogic.ShouldConnectTab(
            manuallyDisconnected: false, inAllowed: false, inJournalOpenLegTabs: false));
        Assert.False(CarryTradeSelectiveEnforceLogic.ShouldConnectTab(
            manuallyDisconnected: true, inAllowed: true, inJournalOpenLegTabs: true));
    }

    [Fact]
    public void SelectiveEnforce_FullScanThrottle()
    {
        var last = new DateTime(2026, 7, 7, 10, 0, 0, DateTimeKind.Utc);
        Assert.False(CarryTradeSelectiveEnforceLogic.ShouldRunFullScreenerScan(
            DateTime.MinValue, last.AddHours(2), CarryTradeSelectiveEnforceLogic.DefaultFullScanInterval));
        Assert.False(CarryTradeSelectiveEnforceLogic.ShouldRunFullScreenerScan(
            last, last.AddMinutes(30), CarryTradeSelectiveEnforceLogic.DefaultFullScanInterval));
        Assert.True(CarryTradeSelectiveEnforceLogic.ShouldRunFullScreenerScan(
            last, last.AddHours(2), CarryTradeSelectiveEnforceLogic.DefaultFullScanInterval));
    }

    [Fact]
    public void ScreenerTrim_ShouldRecommendTrim_AboveThreshold()
    {
        Assert.False(CarryTradeScreenerTrimLogic.ShouldRecommendTrim(
            CarryTradeScreenerTrimLogic.DefaultLargeScreenerTabThreshold));
        Assert.True(CarryTradeScreenerTrimLogic.ShouldRecommendTrim(
            CarryTradeScreenerTrimLogic.DefaultLargeScreenerTabThreshold + 1));
    }

    [Fact]
    public void ScreenerTrim_ShouldKeepPinnedAndActiveCoins()
    {
        var pinned = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            CarryTradeScreenerTrimLogic.BuildActivatedSecurityKey("LABUSDT", "Futures")
        };
        string[] active = { "BTC" };

        Assert.True(CarryTradeScreenerTrimLogic.ShouldKeepActivatedSecurity(
            "LABUSDT", "Futures", active, pinned, "bybit", "BTCUSDT", string.Empty));
        Assert.True(CarryTradeScreenerTrimLogic.ShouldKeepActivatedSecurity(
            "BTCUSDT", "Futures", active, pinned, "bybit", "BTCUSDT", string.Empty));
        Assert.False(CarryTradeScreenerTrimLogic.ShouldKeepActivatedSecurity(
            "DOGEUSDT", "Futures", active, pinned, "bybit", "BTCUSDT", string.Empty));
    }

    [Fact]
    public void ScreenerTrim_BuildActivatedSecurityKey()
    {
        Assert.Equal(
            "BTCUSDT|Futures",
            CarryTradeScreenerTrimLogic.BuildActivatedSecurityKey("BTCUSDT", "Futures"));
    }

    [Fact]
    public void StaleTabWake_ShouldWakeWhenBookEmptyOrOffline()
    {
        Assert.False(CarryTradeStaleTabWakeLogic.ShouldWakeTab(
            eventsIsOn: false, isConnected: true, bestBid: 0m, bestAsk: 0m, forceWake: false));
        Assert.False(CarryTradeStaleTabWakeLogic.ShouldWakeTab(
            eventsIsOn: true, isConnected: true, bestBid: 1m, bestAsk: 1.1m, forceWake: false));
        Assert.True(CarryTradeStaleTabWakeLogic.ShouldWakeTab(
            eventsIsOn: true, isConnected: true, bestBid: 0m, bestAsk: 0m, forceWake: false));
        Assert.True(CarryTradeStaleTabWakeLogic.ShouldWakeTab(
            eventsIsOn: true, isConnected: false, bestBid: 1m, bestAsk: 1m, forceWake: false));
        Assert.True(CarryTradeStaleTabWakeLogic.ShouldWakeTab(
            eventsIsOn: true, isConnected: true, bestBid: 1m, bestAsk: 1m, forceWake: true));
    }

    [Fact]
    public void StaleTabWake_ThrottleAndExchangeFilter()
    {
        DateTime now = new DateTime(2026, 7, 16, 6, 0, 0, DateTimeKind.Utc);
        Assert.True(CarryTradeStaleTabWakeLogic.ShouldRunWakeCycle(
            bypassThrottle: true, lastWakeUtc: now, nowUtc: now, throttle: TimeSpan.FromMinutes(2)));
        Assert.False(CarryTradeStaleTabWakeLogic.ShouldRunWakeCycle(
            bypassThrottle: false, lastWakeUtc: now.AddMinutes(-1), nowUtc: now, throttle: TimeSpan.FromMinutes(2)));
        Assert.True(CarryTradeStaleTabWakeLogic.ShouldRunWakeCycle(
            bypassThrottle: false, lastWakeUtc: now.AddMinutes(-3), nowUtc: now, throttle: TimeSpan.FromMinutes(2)));
        Assert.True(CarryTradeStaleTabWakeLogic.ExchangeMatchesFilter("okx", "okx"));
        Assert.True(CarryTradeStaleTabWakeLogic.ExchangeMatchesFilter("okx", null));
        Assert.False(CarryTradeStaleTabWakeLogic.ExchangeMatchesFilter("binance", "okx"));

        Assert.Equal(CarryTradeStaleTabWakeLogic.OkxWakeThrottle,
            CarryTradeStaleTabWakeLogic.ResolveWakeThrottle("okx"));
        Assert.Equal(CarryTradeStaleTabWakeLogic.DefaultWakeThrottle,
            CarryTradeStaleTabWakeLogic.ResolveWakeThrottle("binance"));
        Assert.Equal(CarryTradeStaleTabWakeLogic.OkxMaxTabsPerWake,
            CarryTradeStaleTabWakeLogic.ResolveMaxTabsPerWake("okx", wakeAllEventsOn: false));
        Assert.Equal(CarryTradeStaleTabWakeLogic.OkxMaxTabsPerForceWake,
            CarryTradeStaleTabWakeLogic.ResolveMaxTabsPerWake("okx", wakeAllEventsOn: true));
        Assert.Equal(CarryTradeStaleTabWakeLogic.DefaultMaxTabsPerWake,
            CarryTradeStaleTabWakeLogic.ResolveMaxTabsPerWake("binance", wakeAllEventsOn: false));
    }

    [Fact]
    public void ExchangeHealth_UnhealthyThresholdAndEscalation()
    {
        Assert.False(CarryTradeExchangeHealthLogic.IsWarmTabStale(
            eventsIsOn: false, isConnected: true, bestBid: 0m, bestAsk: 0m));
        Assert.True(CarryTradeExchangeHealthLogic.IsWarmTabStale(
            eventsIsOn: true, isConnected: true, bestBid: 0m, bestAsk: 0m));
        Assert.False(CarryTradeExchangeHealthLogic.IsExchangeUnhealthy(0, 0));
        Assert.False(CarryTradeExchangeHealthLogic.IsExchangeUnhealthy(4, 1)); // < min 2
        Assert.True(CarryTradeExchangeHealthLogic.IsExchangeUnhealthy(4, 2)); // 50%
        Assert.False(CarryTradeExchangeHealthLogic.IsExchangeUnhealthy(5, 2)); // 40% < 50%

        DateTime t0 = new DateTime(2026, 7, 18, 16, 0, 0, DateTimeKind.Utc);
        Assert.Equal(ExchangeHealthAction.None, CarryTradeExchangeHealthLogic.DecideAction(
            watchdogEnabled: false,
            serverConnected: false,
            isUnhealthy: true,
            unhealthySinceUtc: t0,
            lastSoftWakeUtc: DateTime.MinValue,
            lastHardReconnectUtc: DateTime.MinValue,
            lastStartServerUtc: DateTime.MinValue,
            nowUtc: t0.AddMinutes(10),
            unhealthyBeforeSoft: TimeSpan.FromMinutes(2),
            softToHardGrace: TimeSpan.FromMinutes(3),
            hardReconnectThrottle: TimeSpan.FromMinutes(10),
            startServerThrottle: TimeSpan.FromMinutes(2)));

        Assert.Equal(ExchangeHealthAction.StartServer, CarryTradeExchangeHealthLogic.DecideAction(
            watchdogEnabled: true,
            serverConnected: false,
            isUnhealthy: false,
            unhealthySinceUtc: DateTime.MinValue,
            lastSoftWakeUtc: DateTime.MinValue,
            lastHardReconnectUtc: DateTime.MinValue,
            lastStartServerUtc: DateTime.MinValue,
            nowUtc: t0,
            unhealthyBeforeSoft: TimeSpan.FromMinutes(2),
            softToHardGrace: TimeSpan.FromMinutes(3),
            hardReconnectThrottle: TimeSpan.FromMinutes(10),
            startServerThrottle: TimeSpan.FromMinutes(2)));

        Assert.Equal(ExchangeHealthAction.None, CarryTradeExchangeHealthLogic.DecideAction(
            watchdogEnabled: true,
            serverConnected: true,
            isUnhealthy: true,
            unhealthySinceUtc: t0,
            lastSoftWakeUtc: DateTime.MinValue,
            lastHardReconnectUtc: DateTime.MinValue,
            lastStartServerUtc: DateTime.MinValue,
            nowUtc: t0.AddMinutes(1),
            unhealthyBeforeSoft: TimeSpan.FromMinutes(2),
            softToHardGrace: TimeSpan.FromMinutes(3),
            hardReconnectThrottle: TimeSpan.FromMinutes(10),
            startServerThrottle: TimeSpan.FromMinutes(2)));

        Assert.Equal(ExchangeHealthAction.SoftWakeTabs, CarryTradeExchangeHealthLogic.DecideAction(
            watchdogEnabled: true,
            serverConnected: true,
            isUnhealthy: true,
            unhealthySinceUtc: t0,
            lastSoftWakeUtc: DateTime.MinValue,
            lastHardReconnectUtc: DateTime.MinValue,
            lastStartServerUtc: DateTime.MinValue,
            nowUtc: t0.AddMinutes(2),
            unhealthyBeforeSoft: TimeSpan.FromMinutes(2),
            softToHardGrace: TimeSpan.FromMinutes(3),
            hardReconnectThrottle: TimeSpan.FromMinutes(10),
            startServerThrottle: TimeSpan.FromMinutes(2)));

        Assert.Equal(ExchangeHealthAction.HardReconnectServer, CarryTradeExchangeHealthLogic.DecideAction(
            watchdogEnabled: true,
            serverConnected: true,
            isUnhealthy: true,
            unhealthySinceUtc: t0,
            lastSoftWakeUtc: t0.AddMinutes(2),
            lastHardReconnectUtc: DateTime.MinValue,
            lastStartServerUtc: DateTime.MinValue,
            nowUtc: t0.AddMinutes(6),
            unhealthyBeforeSoft: TimeSpan.FromMinutes(2),
            softToHardGrace: TimeSpan.FromMinutes(3),
            hardReconnectThrottle: TimeSpan.FromMinutes(10),
            startServerThrottle: TimeSpan.FromMinutes(2)));

        // Prolonged Disconnect: soft StartServer already tried → escalate Stop→Start
        Assert.Equal(ExchangeHealthAction.HardReconnectServer, CarryTradeExchangeHealthLogic.DecideAction(
            watchdogEnabled: true,
            serverConnected: false,
            isUnhealthy: false,
            unhealthySinceUtc: DateTime.MinValue,
            lastSoftWakeUtc: DateTime.MinValue,
            lastHardReconnectUtc: DateTime.MinValue,
            lastStartServerUtc: t0,
            nowUtc: t0.AddMinutes(5),
            unhealthyBeforeSoft: TimeSpan.FromMinutes(2),
            softToHardGrace: TimeSpan.FromMinutes(3),
            hardReconnectThrottle: TimeSpan.FromMinutes(10),
            startServerThrottle: TimeSpan.FromMinutes(2),
            disconnectSinceUtc: t0,
            disconnectHardGrace: TimeSpan.FromMinutes(5)));

        Assert.Equal(ExchangeHealthAction.StartServer, CarryTradeExchangeHealthLogic.DecideAction(
            watchdogEnabled: true,
            serverConnected: false,
            isUnhealthy: false,
            unhealthySinceUtc: DateTime.MinValue,
            lastSoftWakeUtc: DateTime.MinValue,
            lastHardReconnectUtc: DateTime.MinValue,
            lastStartServerUtc: DateTime.MinValue,
            nowUtc: t0.AddMinutes(2),
            unhealthyBeforeSoft: TimeSpan.FromMinutes(2),
            softToHardGrace: TimeSpan.FromMinutes(3),
            hardReconnectThrottle: TimeSpan.FromMinutes(10),
            startServerThrottle: TimeSpan.FromMinutes(2),
            disconnectSinceUtc: t0,
            disconnectHardGrace: TimeSpan.FromMinutes(5)));

        Assert.Equal(DateTime.MinValue, CarryTradeExchangeHealthLogic.UpdateDisconnectSince(
            serverConnected: true, previousDisconnectSinceUtc: t0, nowUtc: t0.AddMinutes(1)));
        Assert.Equal(t0, CarryTradeExchangeHealthLogic.UpdateDisconnectSince(
            serverConnected: false, previousDisconnectSinceUtc: t0, nowUtc: t0.AddMinutes(1)));

        Assert.Equal(t0, CarryTradeExchangeHealthLogic.UpdateUnhealthySince(true, t0, t0.AddMinutes(5)));
        Assert.Equal(DateTime.MinValue, CarryTradeExchangeHealthLogic.UpdateUnhealthySince(false, t0, t0.AddMinutes(5)));

        Assert.Equal(t0.AddMinutes(3), CarryTradeExchangeHealthLogic.MaxHealthActionUtc(
            t0, t0.AddMinutes(3), t0.AddMinutes(1)));
    }

    [Fact]
    public void OrphanForceClose_WaitsOfflineGrace_BeforeMarket()
    {
        DateTime t0 = new DateTime(2026, 7, 19, 8, 0, 0, DateTimeKind.Utc);
        Assert.False(CarryTradeOrphanForceCloseLogic.ShouldForceMarketWhileOffline(
            t0, t0.AddMinutes(3), CarryTradeOrphanForceCloseLogic.OfflineReconnectGrace));
        Assert.True(CarryTradeOrphanForceCloseLogic.ShouldForceMarketWhileOffline(
            t0, t0.AddMinutes(8), CarryTradeOrphanForceCloseLogic.OfflineReconnectGrace));

        Assert.False(CarryTradeOrphanForceCloseLogic.ShouldForceCloseNow(
            tabConnected: false,
            closingSinceUtc: t0,
            nowUtc: t0.AddMinutes(3),
            onlineForceAfter: CarryTradeOrphanForceCloseLogic.OnlineForceCloseAfter,
            offlineGrace: CarryTradeOrphanForceCloseLogic.OfflineReconnectGrace));
        Assert.True(CarryTradeOrphanForceCloseLogic.ShouldForceCloseNow(
            tabConnected: true,
            closingSinceUtc: t0,
            nowUtc: t0.AddMinutes(3),
            onlineForceAfter: CarryTradeOrphanForceCloseLogic.OnlineForceCloseAfter,
            offlineGrace: CarryTradeOrphanForceCloseLogic.OfflineReconnectGrace));

        Assert.Equal(
            CarryTradeOrphanForceCloseLogic.OfflineForceAttemptThrottle,
            CarryTradeOrphanForceCloseLogic.ForceAttemptThrottle(tabConnected: false));
        Assert.Equal(
            CarryTradeOrphanForceCloseLogic.OnlineForceAttemptThrottle,
            CarryTradeOrphanForceCloseLogic.ForceAttemptThrottle(tabConnected: true));
    }

    [Fact]
    public void ResidualLeg_HoldHedgeWhilePeerOffline_AndFlattenAfter30s()
    {
        Assert.True(CarryTradeOrphanForceCloseLogic.ShouldHoldHedgeWhilePeerOffline(
            expectBothLegs: true,
            tabsWithPositionsCount: 2,
            disconnectedTabsWithPositions: 1,
            alreadyHalfClosed: false));
        Assert.False(CarryTradeOrphanForceCloseLogic.ShouldHoldHedgeWhilePeerOffline(
            expectBothLegs: true,
            tabsWithPositionsCount: 2,
            disconnectedTabsWithPositions: 1,
            alreadyHalfClosed: true));
        Assert.False(CarryTradeOrphanForceCloseLogic.ShouldHoldHedgeWhilePeerOffline(
            expectBothLegs: true,
            tabsWithPositionsCount: 1,
            disconnectedTabsWithPositions: 0,
            alreadyHalfClosed: true));

        Assert.True(CarryTradeOrphanForceCloseLogic.IsResidualHalfClosed(
            expectBothLegs: true, tabsWithPositionsCount: 1));
        Assert.False(CarryTradeOrphanForceCloseLogic.IsResidualHalfClosed(
            expectBothLegs: true, tabsWithPositionsCount: 2));

        Assert.Equal(
            CarryTradeOrphanForceCloseLogic.ResidualLegFlattenAfter,
            CarryTradeOrphanForceCloseLogic.ResolveOnlineForceAfter(residualHalfClosed: true));
        Assert.Equal(
            CarryTradeOrphanForceCloseLogic.OnlineForceCloseAfter,
            CarryTradeOrphanForceCloseLogic.ResolveOnlineForceAfter(residualHalfClosed: false));

        DateTime t0 = new DateTime(2026, 7, 17, 0, 37, 0, DateTimeKind.Utc);
        Assert.False(CarryTradeOrphanForceCloseLogic.ShouldForceCloseNow(
            tabConnected: true,
            closingSinceUtc: t0,
            nowUtc: t0.AddSeconds(20),
            onlineForceAfter: CarryTradeOrphanForceCloseLogic.ResidualLegFlattenAfter,
            offlineGrace: CarryTradeOrphanForceCloseLogic.OfflineReconnectGrace));
        Assert.True(CarryTradeOrphanForceCloseLogic.ShouldForceCloseNow(
            tabConnected: true,
            closingSinceUtc: t0,
            nowUtc: t0.AddSeconds(30),
            onlineForceAfter: CarryTradeOrphanForceCloseLogic.ResidualLegFlattenAfter,
            offlineGrace: CarryTradeOrphanForceCloseLogic.OfflineReconnectGrace));
        Assert.False(CarryTradeOrphanForceCloseLogic.ShouldForceCloseNow(
            tabConnected: false,
            closingSinceUtc: t0,
            nowUtc: t0.AddSeconds(30),
            onlineForceAfter: CarryTradeOrphanForceCloseLogic.ResidualLegFlattenAfter,
            offlineGrace: CarryTradeOrphanForceCloseLogic.OfflineReconnectGrace));
    }

    [Fact]
    public void CloseOrder_NotSubmittedWhileLegOffline()
    {
        // Fix B: на offline-вкладке ордер не отправляем (CloseAtMarket дал бы только Error).
        Assert.False(CarryTradeOrphanForceCloseLogic.CanSubmitCloseOrder(tabConnected: false));
        Assert.True(CarryTradeOrphanForceCloseLogic.CanSubmitCloseOrder(tabConnected: true));
    }

    [Fact]
    public void OfflineLegServerReconnect_EscalatesAfterGrace_AndThrottles()
    {
        DateTime offlineSince = new DateTime(2026, 7, 23, 14, 45, 0, DateTimeKind.Utc);
        TimeSpan after = CarryTradeOrphanForceCloseLogic.OfflineLegServerReconnectAfter;
        TimeSpan throttle = CarryTradeOrphanForceCloseLogic.OfflineLegServerReconnectThrottle;

        // До грейса — не эскалируем.
        Assert.False(CarryTradeOrphanForceCloseLogic.ShouldEscalateOfflineLegServerReconnect(
            offlineSince, offlineSince.AddMinutes(10), DateTime.MinValue, after, throttle));

        // После грейса, первый раз — эскалируем.
        Assert.True(CarryTradeOrphanForceCloseLogic.ShouldEscalateOfflineLegServerReconnect(
            offlineSince, offlineSince.Add(after), DateTime.MinValue, after, throttle));

        // Внутри throttle после предыдущей эскалации — нет.
        DateTime lastEsc = offlineSince.Add(after);
        Assert.False(CarryTradeOrphanForceCloseLogic.ShouldEscalateOfflineLegServerReconnect(
            offlineSince, lastEsc.AddMinutes(5), lastEsc, after, throttle));

        // После throttle — снова можно.
        Assert.True(CarryTradeOrphanForceCloseLogic.ShouldEscalateOfflineLegServerReconnect(
            offlineSince, lastEsc.Add(throttle), lastEsc, after, throttle));

        // Невалидный offlineSince — нет.
        Assert.False(CarryTradeOrphanForceCloseLogic.ShouldEscalateOfflineLegServerReconnect(
            default, offlineSince.Add(after), DateTime.MinValue, after, throttle));
    }

    [Fact]
    public void OpenHealthGate_BlocksAfterWakeAndWhile429()
    {
        DateTime t0 = new DateTime(2026, 7, 19, 9, 0, 0, DateTimeKind.Utc);
        Assert.True(CarryTradeOpenHealthGateLogic.ShouldBlockAfterHealthAction(
            t0, t0.AddSeconds(30), CarryTradeOpenHealthGateLogic.CoolDownAfterHealthAction, out string r1));
        Assert.Contains("health cooldown", r1);
        Assert.False(CarryTradeOpenHealthGateLogic.ShouldBlockAfterHealthAction(
            t0, t0.AddSeconds(61), CarryTradeOpenHealthGateLogic.CoolDownAfterHealthAction, out _));

        Assert.True(CarryTradeOpenHealthGateLogic.ShouldBlockWhileRateLimited(
            hostInBackoff: true,
            backoffUntilUtc: t0.AddSeconds(20),
            nowUtc: t0,
            out string r2));
        Assert.Contains("429", r2);
        Assert.False(CarryTradeOpenHealthGateLogic.ShouldBlockWhileRateLimited(
            hostInBackoff: true,
            backoffUntilUtc: t0,
            nowUtc: t0.AddSeconds(1),
            out _));
    }

    [Fact]
    public void OpenHealthGate_BypassesBitgetBackoffWhenBooksAlive()
    {
        Assert.True(CarryTradeOpenHealthGateLogic.IsBitgetExchange("BitGet"));
        Assert.False(CarryTradeOpenHealthGateLogic.IsBitgetExchange("okx"));

        Assert.True(CarryTradeOpenHealthGateLogic.ShouldBypassBitgetBackoff(
            longInBackoff: true,
            longExchangeId: "bitget",
            shortInBackoff: false,
            shortExchangeId: "bybit",
            bothBooksAlive: true));

        Assert.False(CarryTradeOpenHealthGateLogic.ShouldBypassBitgetBackoff(
            longInBackoff: true,
            longExchangeId: "bitget",
            shortInBackoff: false,
            shortExchangeId: "bybit",
            bothBooksAlive: false));

        Assert.False(CarryTradeOpenHealthGateLogic.ShouldBypassBitgetBackoff(
            longInBackoff: true,
            longExchangeId: "okx",
            shortInBackoff: false,
            shortExchangeId: "bybit",
            bothBooksAlive: true));

        Assert.False(CarryTradeOpenHealthGateLogic.ShouldBypassBitgetBackoff(
            longInBackoff: true,
            longExchangeId: "bitget",
            shortInBackoff: true,
            shortExchangeId: "okx",
            bothBooksAlive: true));
    }

    [Fact]
    public void SignalCsv_KeepLastGood_FillsZeroLsFromPreviousPair()
    {
        var incoming = new List<ArbitrageSignalRecord>
        {
            new ArbitrageSignalRecord
            {
                Symbol = "ACE/USDT",
                LegLongExchange = "binance",
                LegShortExchange = "bitget",
                FundingRateLong = 0.001m,
                LsRatioAccounts = 0m,
                LsRatioAccountsLong = 0m,
                OiChange24hPctLong = 0m,
                LiquidityScore = 0m
            }
        };
        var previous = new List<SignalCsvRecord>
        {
            new SignalCsvRecord
            {
                Symbol = "ACE/USDT",
                LegLongExchange = "binance",
                LegShortExchange = "bitget",
                LsRatioAccounts = 1.40m,
                LsRatioAccountsLong = 0.85m,
                OiChange24hPctLong = -12.3m,
                LiquidityScore = 0.4m
            }
        };

        int filled = SignalCsvKeepLastGoodMetricsLogic.MergeMissingMetrics(incoming, previous);

        Assert.Equal(4, filled);
        Assert.Equal(1.40m, incoming[0].LsRatioAccounts);
        Assert.Equal(0.85m, incoming[0].LsRatioAccountsLong);
        Assert.Equal(-12.3m, incoming[0].OiChange24hPctLong);
        Assert.Equal(0.4m, incoming[0].LiquidityScore);
        Assert.Equal(0.001m, incoming[0].FundingRateLong);
    }

    [Fact]
    public void SignalCsv_KeepLastGood_DoesNotOverwriteFreshMetrics()
    {
        var incoming = new List<ArbitrageSignalRecord>
        {
            new ArbitrageSignalRecord
            {
                Symbol = "ACE/USDT",
                LegLongExchange = "binance",
                LegShortExchange = "bybit",
                LsRatioAccounts = 1.1m,
                LsRatioAccountsLong = 0.9m
            }
        };
        var previous = new List<SignalCsvRecord>
        {
            new SignalCsvRecord
            {
                Symbol = "ACE/USDT",
                LegLongExchange = "binance",
                LegShortExchange = "bybit",
                LsRatioAccounts = 9m,
                LsRatioAccountsLong = 9m
            }
        };

        int filled = SignalCsvKeepLastGoodMetricsLogic.MergeMissingMetrics(incoming, previous);

        Assert.Equal(0, filled);
        Assert.Equal(1.1m, incoming[0].LsRatioAccounts);
        Assert.Equal(0.9m, incoming[0].LsRatioAccountsLong);
    }

    [Fact]
    public void ExchangeHealth_ProbeAndAlertThrottle()
    {
        DateTime now = new DateTime(2026, 7, 18, 18, 0, 0, DateTimeKind.Utc);
        Assert.True(CarryTradeExchangeHealthLogic.ShouldRunProbe(
            DateTime.MinValue, now, TimeSpan.FromMinutes(1)));
        Assert.False(CarryTradeExchangeHealthLogic.ShouldRunProbe(
            now.AddSeconds(-30), now, TimeSpan.FromMinutes(1)));
        Assert.True(CarryTradeExchangeHealthLogic.ShouldSendUserAlert(
            DateTime.MinValue, now, TimeSpan.FromMinutes(30)));
        Assert.False(CarryTradeExchangeHealthLogic.ShouldSendUserAlert(
            now.AddMinutes(-10), now, TimeSpan.FromMinutes(30)));
    }

    [Fact]
    public void ScreenerTrim_DeduplicateSecurityEntries()
    {
        var entries = new List<(string Key, bool IsOn)>
        {
            ("SLXUSDT|USDT-FUTURES", true),
            ("SLXUSDT|USDT-FUTURES", false),
            ("BTCUSDT|USDT-FUTURES", true),
        };

        var deduped = CarryTradeScreenerTrimLogic.DeduplicateSecurityEntries(entries);

        Assert.Equal(2, deduped.Count);
        Assert.Contains(deduped, e => e.Key == "SLXUSDT|USDT-FUTURES" && e.IsOn);
        Assert.Contains(deduped, e => e.Key == "BTCUSDT|USDT-FUTURES" && e.IsOn);
    }

    [Fact]
    public void ScreenerTrim_AutoTrim_OnlyWhenNoOpenOrUnownedLegs()
    {
        Assert.True(CarryTradeScreenerTrimLogic.ShouldAutoTrimWhenNoOpenLegs(
            hasOpenCarryLegs: false, hasUnownedCarryLegs: false));
        Assert.False(CarryTradeScreenerTrimLogic.ShouldAutoTrimWhenNoOpenLegs(
            hasOpenCarryLegs: true, hasUnownedCarryLegs: false));
        Assert.False(CarryTradeScreenerTrimLogic.ShouldAutoTrimWhenNoOpenLegs(
            hasOpenCarryLegs: false, hasUnownedCarryLegs: true));
    }

    [Fact]
    public void ScreenerTrim_PendingAutoTrim_WaitsForEmptyInventoryAndThrottle()
    {
        DateTime now = new DateTime(2026, 7, 15, 12, 0, 0, DateTimeKind.Utc);
        Assert.False(CarryTradeScreenerTrimLogic.ShouldRunPendingAutoTrim(
            pending: false,
            hasOpenCarryLegs: false,
            hasUnownedCarryLegs: false,
            lastAutoTrimUtc: DateTime.MinValue,
            nowUtc: now,
            throttle: TimeSpan.FromMinutes(2)));
        Assert.False(CarryTradeScreenerTrimLogic.ShouldRunPendingAutoTrim(
            pending: true,
            hasOpenCarryLegs: true,
            hasUnownedCarryLegs: false,
            lastAutoTrimUtc: DateTime.MinValue,
            nowUtc: now,
            throttle: TimeSpan.FromMinutes(2)));
        Assert.True(CarryTradeScreenerTrimLogic.ShouldRunPendingAutoTrim(
            pending: true,
            hasOpenCarryLegs: false,
            hasUnownedCarryLegs: false,
            lastAutoTrimUtc: DateTime.MinValue,
            nowUtc: now,
            throttle: TimeSpan.FromMinutes(2)));
        Assert.False(CarryTradeScreenerTrimLogic.ShouldRunPendingAutoTrim(
            pending: true,
            hasOpenCarryLegs: false,
            hasUnownedCarryLegs: false,
            lastAutoTrimUtc: now.AddMinutes(-1),
            nowUtc: now,
            throttle: TimeSpan.FromMinutes(2)));
        Assert.True(CarryTradeScreenerTrimLogic.ShouldRunPendingAutoTrim(
            pending: true,
            hasOpenCarryLegs: false,
            hasUnownedCarryLegs: false,
            lastAutoTrimUtc: now.AddMinutes(-3),
            nowUtc: now,
            throttle: TimeSpan.FromMinutes(2)));
    }

    [Fact]
    public void ScreenerTrim_PeriodicSafeMode_OnlyWithOpenLegsAndLargeScreener()
    {
        DateTime now = new DateTime(2026, 7, 28, 4, 0, 0, DateTimeKind.Utc);
        Assert.False(CarryTradeScreenerTrimLogic.ShouldRunPeriodicSafeModeTrim(
            screenerTabCount: 800,
            hasOpenCarryLegs: false,
            hasUnownedCarryLegs: false,
            lastTrimUtc: DateTime.MinValue,
            nowUtc: now,
            interval: TimeSpan.FromMinutes(30)));
        Assert.False(CarryTradeScreenerTrimLogic.ShouldRunPeriodicSafeModeTrim(
            screenerTabCount: 400,
            hasOpenCarryLegs: true,
            hasUnownedCarryLegs: false,
            lastTrimUtc: DateTime.MinValue,
            nowUtc: now,
            interval: TimeSpan.FromMinutes(30)));
        Assert.True(CarryTradeScreenerTrimLogic.ShouldRunPeriodicSafeModeTrim(
            screenerTabCount: 800,
            hasOpenCarryLegs: true,
            hasUnownedCarryLegs: false,
            lastTrimUtc: DateTime.MinValue,
            nowUtc: now,
            interval: TimeSpan.FromMinutes(30)));
        Assert.False(CarryTradeScreenerTrimLogic.ShouldRunPeriodicSafeModeTrim(
            screenerTabCount: 800,
            hasOpenCarryLegs: true,
            hasUnownedCarryLegs: false,
            lastTrimUtc: now.AddMinutes(-10),
            nowUtc: now,
            interval: TimeSpan.FromMinutes(30)));
        Assert.True(CarryTradeScreenerTrimLogic.ShouldRunPeriodicSafeModeTrim(
            screenerTabCount: 800,
            hasOpenCarryLegs: false,
            hasUnownedCarryLegs: true,
            lastTrimUtc: now.AddMinutes(-45),
            nowUtc: now,
            interval: TimeSpan.FromMinutes(30)));
        Assert.False(CarryTradeScreenerTrimLogic.ShouldReloadTabsDuringTrim(safeMode: true));
        Assert.True(CarryTradeScreenerTrimLogic.ShouldReloadTabsDuringTrim(safeMode: false));
    }

    [Fact]
    public void ScreenerTrim_PeriodicIdle_WhenNoOpenAndLargeScreener()
    {
        DateTime now = new DateTime(2026, 7, 28, 4, 0, 0, DateTimeKind.Utc);
        Assert.False(CarryTradeScreenerTrimLogic.ShouldRunPeriodicIdleTrim(
            screenerTabCount: 180,
            hasOpenCarryLegs: false,
            hasUnownedCarryLegs: false,
            lastTrimUtc: DateTime.MinValue,
            nowUtc: now,
            interval: TimeSpan.FromMinutes(15)));
        Assert.True(CarryTradeScreenerTrimLogic.ShouldRunPeriodicIdleTrim(
            screenerTabCount: 181,
            hasOpenCarryLegs: false,
            hasUnownedCarryLegs: false,
            lastTrimUtc: DateTime.MinValue,
            nowUtc: now,
            interval: TimeSpan.FromMinutes(15)));
        Assert.False(CarryTradeScreenerTrimLogic.ShouldRunPeriodicIdleTrim(
            screenerTabCount: 800,
            hasOpenCarryLegs: true,
            hasUnownedCarryLegs: false,
            lastTrimUtc: DateTime.MinValue,
            nowUtc: now,
            interval: TimeSpan.FromMinutes(15)));
        Assert.True(CarryTradeScreenerTrimLogic.ShouldSkipTrimForFundingWindow(
            new DateTime(2026, 8, 29, 8, 3, 0, DateTimeKind.Utc)));
        Assert.False(CarryTradeScreenerTrimLogic.ShouldSkipTrimForFundingWindow(
            new DateTime(2026, 8, 29, 8, 30, 0, DateTimeKind.Utc)));
    }

    [Fact]
    public void ScreenerTrim_RemoveCurrentByRef_DoesNotThrowWhenAlreadyGone()
    {
        var list = new List<string> { "a", "b", "c" };
        string gone = "b";
        list.Remove("b");
        int next = CarryTradeScreenerTrimLogic.RemoveCurrentByRef(list, 1, gone);
        Assert.Equal(0, next);
        Assert.Equal(new[] { "a", "c" }, list);

        var still = new List<string> { "a", "b", "c" };
        next = CarryTradeScreenerTrimLogic.RemoveCurrentByRef(still, 1, "b");
        Assert.Equal(0, next);
        Assert.Equal(new[] { "a", "c" }, still);
    }

    [Fact]
    public void ScreenerTrim_SafeMode_KeepsOpenLegsDropsOrphans()
    {
        // open leg — всегда keep
        Assert.True(CarryTradeScreenerTrimLogic.ShouldKeepTabDuringSafeModeTrim(
            tabHasOpenCarryLegs: true,
            securityStillInSecuritiesNames: false,
            connectorMissing: false));
        Assert.True(CarryTradeScreenerTrimLogic.ShouldKeepTabDuringSafeModeTrim(
            tabHasOpenCarryLegs: true,
            securityStillInSecuritiesNames: false,
            connectorMissing: true));

        // active security без ног — keep
        Assert.True(CarryTradeScreenerTrimLogic.ShouldKeepTabDuringSafeModeTrim(
            tabHasOpenCarryLegs: false,
            securityStillInSecuritiesNames: true,
            connectorMissing: false));

        // orphan (security уже вырезан) — drop
        Assert.False(CarryTradeScreenerTrimLogic.ShouldKeepTabDuringSafeModeTrim(
            tabHasOpenCarryLegs: false,
            securityStillInSecuritiesNames: false,
            connectorMissing: false));

        // мёртвая вкладка Connector=null без ног — drop
        Assert.False(CarryTradeScreenerTrimLogic.ShouldKeepTabDuringSafeModeTrim(
            tabHasOpenCarryLegs: false,
            securityStillInSecuritiesNames: false,
            connectorMissing: true));
    }

    [Fact]
    public void TrimLegSnapshot_Preflight_BlocksCoinConnectorMismatch()
    {
        var ok = new CarryTradeTrimLegSnapshotEntry(
            "TLM_1|1|L", "tab0", 1, "TLM", 1, true,
            "TLM_1", "TLMUSDT", 1m, 1.1m, 1m, true);
        var badConn = new CarryTradeTrimLegSnapshotEntry(
            "TLM_1|1|L", "tab0", 1, "TLM", 1, true,
            "TLM_1", "BTCUSDT", 1m, 1.1m, 1m, true);
        var missing = new CarryTradeTrimLegSnapshotEntry(
            "TLM_1|1|L", "tab0", 1, "TLM", 1, true,
            "TLM_1", "?", 0m, 0m, 0m, false);

        Assert.True(CarryTradeTrimLegSnapshotLogic.ConnectorMatchesPairCoin("TLM", "TLMUSDT"));
        Assert.False(CarryTradeTrimLegSnapshotLogic.ConnectorMatchesPairCoin("TLM", "BTCUSDT"));
        Assert.True(CarryTradeTrimLegSnapshotLogic.IsSafeModeTrimPreflightOk(new[] { ok }, out _));
        Assert.False(CarryTradeTrimLegSnapshotLogic.IsSafeModeTrimPreflightOk(
            new[] { badConn }, out string reasonMismatch));
        Assert.Contains("coin≠conn", reasonMismatch);
        Assert.False(CarryTradeTrimLegSnapshotLogic.IsSafeModeTrimPreflightOk(
            new[] { missing }, out string reasonMissing));
        Assert.Contains("connector missing", reasonMissing);
        Assert.True(CarryTradeTrimLegSnapshotLogic.HasBindingDrift(ok, badConn));
    }

    [Fact]
    public void BaselineCoins_MergeIntoScreenerRefreshSet()
    {
        var coins = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "LAB" };
        SignalCsvBaselineFallbackLogic.MergeBaselineCoinsInto(coins);
        Assert.Equal(4, coins.Count);
        Assert.Contains(coins, c => c == "BTC");
        Assert.Contains(coins, c => c == "ETH");
        Assert.Contains(coins, c => c == "SOL");
    }

    [Fact]
    public void ScreenerTrim_KeepsBaselineSecurities()
    {
        Assert.True(CarryTradeScreenerTrimLogic.IsBaselineSecurity(
            "BTCUSDT", "USDT-FUTURES", "binance", "BTCUSDT", string.Empty));
        Assert.False(CarryTradeScreenerTrimLogic.ShouldKeepActivatedSecurity(
            "DOGEUSDT", "USDT-FUTURES", Array.Empty<string>(), null, "binance", "BTCUSDT", string.Empty));
        Assert.True(CarryTradeScreenerTrimLogic.ShouldKeepActivatedSecurity(
            "BTCUSDT", "USDT-FUTURES", Array.Empty<string>(), null, "binance", "BTCUSDT", string.Empty));
    }

    [Fact]
    public void TrimLegSnapshot_DetectsBindingDrift()
    {
        var before = new CarryTradeTrimLegSnapshotEntry(
            "SLX_1|42|L", "PricePNLtab0", 362, "SLX", 42, true,
            "SLX_1", "SLXUSDT", 0.19m, 0.20m, 0.195m, true);
        var after = new CarryTradeTrimLegSnapshotEntry(
            "SLX_1|42|L", "PricePNLtab0", 5, "SLX", 42, true,
            "SLX_1", "GLMUSDT", 0.19m, 0.20m, 0.195m, true);

        Assert.False(CarryTradeTrimLegSnapshotLogic.HasBindingDrift(before, before));
        Assert.True(CarryTradeTrimLegSnapshotLogic.HasBindingDrift(before, after));

        Assert.True(CarryTradeTrimLegSnapshotLogic.TryFormatBindingDiff(
            new[] { before },
            new[] { after },
            out string diff,
            out bool drift));
        Assert.True(drift);
        Assert.Contains("GLMUSDT", diff);
    }

    [Fact]
    public void TrimLegSnapshot_RowChangeWithoutBindingDrift()
    {
        var before = new CarryTradeTrimLegSnapshotEntry(
            "LAB_1|10|L", "PricePNLtab1", 100, "LAB", 10, true,
            "LAB_1", "LABUSDT", 1m, 1.01m, 1m, true);
        var after = new CarryTradeTrimLegSnapshotEntry(
            "LAB_1|10|L", "PricePNLtab1", 3, "LAB", 10, true,
            "LAB_1", "LABUSDT", 1.02m, 1.03m, 1.01m, true);

        Assert.False(CarryTradeTrimLegSnapshotLogic.HasBindingDrift(before, after));
        Assert.True(CarryTradeTrimLegSnapshotLogic.TryFormatBindingDiff(
            new[] { before },
            new[] { after },
            out string diff,
            out bool drift));
        Assert.False(drift);
        Assert.Contains("row", diff);
    }

    [Fact]
    public void MinutesToNearestFunding_OnlyFutureEvents()
    {
        var now = new DateTime(2026, 6, 23, 14, 0, 0, DateTimeKind.Utc);
        var past = now.AddMinutes(-30);
        var future = now.AddMinutes(25);

        double mins = FundingTimingLogic.MinutesToNearestFunding(now, past, future);
        Assert.Equal(25, mins, 0);
    }

    [Fact]
    public void ShouldCloseExit_AfterTargetFundingPlusExitMinutes()
    {
        var targetFunding = new DateTime(2026, 6, 21, 16, 0, 0, DateTimeKind.Utc);
        var exitDeadline = new DateTime(2026, 6, 21, 16, 10, 0, DateTimeKind.Utc);
        var afterExit = new DateTime(2026, 6, 21, 16, 12, 0, DateTimeKind.Utc);
        var beforeExit = new DateTime(2026, 6, 21, 16, 5, 0, DateTimeKind.Utc);

        Assert.Equal(exitDeadline, FundingTimingLogic.GetExitDeadlineUtc(targetFunding, 10));
        Assert.True(FundingTimingLogic.ShouldCloseExit(afterExit, targetFunding, 10, true, false));
        Assert.False(FundingTimingLogic.ShouldCloseExit(beforeExit, targetFunding, 10, true, false));
        Assert.False(FundingTimingLogic.ShouldCloseExit(afterExit, targetFunding, 10, false, false));
    }

    [Fact]
    public void CarryTradePnlLogic_IgnoresShortLegWhenSettlementFarApart()
    {
        var longTime = new DateTime(2026, 6, 23, 16, 0, 0, DateTimeKind.Utc);
        var shortTime = longTime.AddHours(3);

        Assert.False(CarryTradePnlLogic.ShouldSubtractShortLegFunding(longTime, shortTime, 60));
        Assert.True(CarryTradePnlLogic.ShouldSubtractShortLegFunding(longTime, longTime.AddMinutes(30), 60));
    }

    [Fact]
    public void ParseFile_MissingFile_ReturnsEmpty()
    {
        var records = SignalCsvParser.ParseFile(@"C:\nonexistent\path\current.csv");
        Assert.Empty(records);
    }

    [Fact]
    public void BuildSymbolFromExample_BtcUsdtTemplate()
    {
        Assert.Equal("ETHUSDT", ExchangeSymbolTemplate.BuildSymbolFromExample("ETH", "BTCUSDT"));
        Assert.Equal("BTC-USDT-SWAP", ExchangeSymbolTemplate.BuildSymbolFromExample("BTC", "BTC-USDT-SWAP"));
        Assert.Equal("SOL-USDT-SWAP", ExchangeSymbolTemplate.BuildSymbolFromExample("SOL", "{COIN}-USDT-SWAP"));
    }

    [Fact]
    public void SecurityMatchesCoin_UsesExampleFirst()
    {
        Assert.True(ExchangeSymbolTemplate.SecurityMatchesCoin("BTCUSDT", "BTC", "BTCUSDT", "/USDT"));
        Assert.True(ExchangeSymbolTemplate.SecurityMatchesCoin("ETH-USDT-SWAP", "ETH", "BTC-USDT-SWAP", "/USDT"));
        Assert.False(ExchangeSymbolTemplate.SecurityMatchesCoin("XRPUSDT", "BTC", "BTCUSDT", "/USDT"));
    }

    [Fact]
    public void BuildSymbolCandidates_UsesExchangeMask()
    {
        var binance = ExchangeSymbolTemplate.BuildSymbolCandidates("H", "binance", "BTCUSDT");
        Assert.Contains("HUSDT", binance, StringComparer.OrdinalIgnoreCase);

        var okx = ExchangeSymbolTemplate.BuildSymbolCandidates("FIDA", "okx", "BTC-USDT-SWAP");
        Assert.Contains("FIDA-USDT-SWAP", okx, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void SecurityMatchesCoin_UsesExchangeMaskForOkx()
    {
        Assert.True(ExchangeSymbolTemplate.SecurityMatchesCoin(
            "H-USDT-SWAP", "H", "okx", "BTC-USDT-SWAP", "-USDT-SWAP, USDT"));
        Assert.True(ExchangeSymbolTemplate.SecurityMatchesCoin(
            "FIDAUSDT", "FIDA", "bybit", "BTCUSDT", "USDT"));
    }

    [Fact]
    public void BuildPrimarySymbol_FallsBackToExchangeDefault()
    {
        Assert.Equal("SOLUSDT", ExchangeSymbolTemplate.BuildPrimarySymbol("SOL", "binance", string.Empty));
        Assert.Equal("SOL-USDT-SWAP", ExchangeSymbolTemplate.BuildPrimarySymbol("SOL", "okx", string.Empty));
    }

    [Fact]
    public void CarryTradeLegResolver_SwapsWhenLongFundingHigher()
    {
        var pair = new CarryTradePair
        {
            SecurityName = "BTC",
            LongExIdx = 0,
            ShortExIdx = 1,
            LongExName = "binance",
            ShortExName = "bybit",
            FundingLong = 0.002m,
            FundingShort = 0.0005m,
            NextFundingTimeLong = new DateTime(2026, 6, 23, 8, 0, 0, DateTimeKind.Utc),
            NextFundingTimeShort = new DateTime(2026, 6, 23, 8, 0, 0, DateTimeKind.Utc)
        };

        CarryTradeLegResolver.EnsureFundingOrientation(pair, 0.002m, 0.0005m, new[] { "binance", "bybit" });

        Assert.Equal(1, pair.LongExIdx);
        Assert.Equal(0, pair.ShortExIdx);
        Assert.Equal("bybit", pair.LongExName);
        Assert.Equal("binance", pair.ShortExName);
        Assert.Equal(0.0005m, pair.FundingLong);
        Assert.Equal(0.002m, pair.FundingShort);
    }

    [Fact]
    public void SessionCoinExclusionKey_NormalizesExchangeAndCoin()
    {
        Assert.Equal("bybit|RE", SessionCoinExclusionKey.Build("BYBIT", "re"));
        Assert.Equal("binance|FIDA", SessionCoinExclusionKey.Build("binance", "FIDA"));
    }

    [Fact]
    public void CarryTradePnlLogic_FromOsEngineValue_DividesBy100()
    {
        Assert.Equal(0.001279m, CarryTradePnlLogic.FromOsEngineValue(0.1279m));
        Assert.Equal(0.003m, CarryTradePnlLogic.FromOsEngineValue(0.30m));
    }

    [Fact]
    public void CarryTradePnlLogic_HyundaiHedgeOnly_NotInflatedToSixPercent()
    {
        decimal rateLong = CarryTradePnlLogic.FromOsEngineValue(0.1279m);
        decimal pnl = CarryTradePnlLogic.CalculatePairPnlPercent(
            rateLong,
            0.05m,
            volume: 1m,
            askLong: 100m,
            bidShort: 100m,
            bidLong: 100m,
            askShort: 100m,
            commissionLongFraction: 0m,
            commissionShortFraction: 0m,
            includeShortLegFunding: false);

        Assert.InRange(pnl, -0.08m, -0.05m);
        Assert.True(Math.Abs(pnl) < 1m, "старая формула давала ~+6.4%");
    }

    [Fact]
    public void CarryTradePnlLogic_BothLegs_SpreadNotMinusTenPercent()
    {
        decimal rateLong = CarryTradePnlLogic.FromOsEngineValue(0.30m);
        decimal rateShort = CarryTradePnlLogic.FromOsEngineValue(0.50m);
        decimal pnl = CarryTradePnlLogic.CalculatePairPnlPercent(
            rateLong,
            rateShort,
            volume: 1m,
            askLong: 100m,
            bidShort: 100m,
            bidLong: 100m,
            askShort: 100m,
            commissionLongFraction: 0m,
            commissionShortFraction: 0m,
            includeShortLegFunding: true);

        Assert.InRange(pnl, 0.08m, 0.12m);
        Assert.True(pnl > -1m, "старая формула давала ~-10%");
    }

    [Fact]
    public void CarryTradePnlLogic_MatchesScannerFundingPnl()
    {
        var legA = new PnlLegInput
        {
            ExchangeId = "binance",
            FundingRate = 0.0001m,
            MarkPrice = 50000m,
            Commission = 0m
        };
        var legB = new PnlLegInput
        {
            ExchangeId = "bybit",
            FundingRate = 0.001m,
            MarkPrice = 50000m,
            Commission = 0m
        };

        Assert.True(FundingPnlCalculator.TryCalculatePnl(10000m, legA, legB, out var signal, "BTC/USDT"));

        decimal volume = 10000m / 50000m;
        decimal executorPnl = CarryTradePnlLogic.CalculatePairPnlPercent(
            signal.FundingRateLong,
            signal.FundingRateShort,
            volume,
            askLong: 50000m,
            bidShort: 50000m,
            bidLong: 50000m,
            askShort: 50000m,
            commissionLongFraction: 0m,
            commissionShortFraction: 0m,
            includeShortLegFunding: true);

        Assert.Equal(signal.PnlPct, executorPnl);
    }

    // Production log: PricePNLLog_2026_7_1.txt — TAIKO binance long / bybit short, vol 156, comm ~0.052%.
    private const decimal TaikoLogVolume = 156m;
    private const decimal TaikoLogCommissionFraction = 0.00052m;
    private const decimal TaikoLogAskLong = 0.1285m;
    private const decimal TaikoLogBidLong = 0.1284m;
    private const decimal TaikoLogAskShort = 0.12821m;
    private const decimal TaikoLogBidShort = 0.1282m;

    [Fact]
    public void Taiko_18_55_OpenSnapshot_MatchesLoggedExecutorPnl()
    {
        // 01.07.2026 18:55:04 UTC — вход paper, лог: «PNL% (funding+fees, модель бота): 0.025%».
        const decimal rateLong = -0.003013m;
        const decimal rateShort = -0.000424m;

        var snapshot = CarryTradeOpenSnapshotBuilder.Build(new CarryTradeOpenSnapshotInput
        {
            Coin = "TAIKO",
            LongExchange = "BINANCE",
            ShortExchange = "BYBIT",
            Volume = TaikoLogVolume,
            FundingRateLong = rateLong,
            FundingRateShort = rateShort,
            AskLong = TaikoLogAskLong,
            BidLong = TaikoLogBidLong,
            AskShort = TaikoLogAskShort,
            BidShort = TaikoLogBidShort,
            CommissionLongFraction = TaikoLogCommissionFraction,
            CommissionShortFraction = TaikoLogCommissionFraction,
            IncludeShortLegFunding = true,
            OpenTimeUtc = new DateTime(2026, 7, 1, 18, 55, 4, DateTimeKind.Utc),
            NextFundingUtc = new DateTime(2026, 7, 1, 19, 0, 0, DateTimeKind.Utc)
        });

        Assert.InRange(snapshot.ExecutorPnlPercent, 0.024m, 0.027m);

        var breakdown = CarryTradePnlLogic.CalculatePnlBreakdown(
            rateLong,
            rateShort,
            TaikoLogVolume,
            TaikoLogAskLong,
            TaikoLogBidShort,
            TaikoLogBidLong,
            TaikoLogAskShort,
            TaikoLogCommissionFraction,
            TaikoLogCommissionFraction,
            includeShortLegFunding: true);

        Assert.Equal(snapshot.ExecutorPnlPercent, breakdown.PnlPercent, 6);
        Assert.Equal(0.026m, decimal.Round(snapshot.ExecutorPnlPercent, 3, MidpointRounding.AwayFromZero));
    }

    [Fact]
    public void Taiko_17_55_Reject_MatchesLoggedNegativePnl()
    {
        // 01.07.2026 17:55:05 UTC — отказ: «TAIKO PNL -0,088% < 0,01%» (узкий funding-edge + комиссии).
        const decimal rateLong = -0.00381m;
        const decimal rateShort = -0.00350m;

        decimal pnl = CarryTradePnlLogic.CalculatePairPnlPercent(
            rateLong,
            rateShort,
            TaikoLogVolume,
            TaikoLogAskLong,
            TaikoLogBidShort,
            TaikoLogBidLong,
            TaikoLogAskShort,
            TaikoLogCommissionFraction,
            TaikoLogCommissionFraction,
            includeShortLegFunding: true);

        Assert.InRange(pnl, -0.089m, -0.087m);
        Assert.Equal(-0.088m, decimal.Round(pnl, 3, MidpointRounding.AwayFromZero));
        Assert.True(pnl < 0.01m, "ниже Min PNL% 0.01% — вход должен быть отклонён");
    }

    [Fact]
    public void Taiko_CsvSpread_Exceeds_ExecutorPnl()
    {
        // csvSpread = FundingShort − FundingLong (доли); на 18:55 разница ставок ~0.26%, execPnl ~0.025% после 4 комиссий.
        const decimal rateLong = -0.003013m;
        const decimal rateShort = -0.000424m;
        decimal csvSpread = rateShort - rateLong;

        var breakdown = CarryTradePnlLogic.CalculatePnlBreakdown(
            rateLong,
            rateShort,
            TaikoLogVolume,
            TaikoLogAskLong,
            TaikoLogBidShort,
            TaikoLogBidLong,
            TaikoLogAskShort,
            TaikoLogCommissionFraction,
            TaikoLogCommissionFraction,
            includeShortLegFunding: true);

        decimal csvSpreadPct = csvSpread * 100m;
        Assert.True(csvSpreadPct > breakdown.PnlPercent * 5m,
            $"csvSpread {csvSpreadPct:F3}% должен сильно превышать execPnl {breakdown.PnlPercent:F3}%");

        string logLine = breakdown.FormatCheckLog("TAIKO", csvSpread);
        Assert.Contains("📐 PNL CHECK TAIKO", logLine);
        Assert.Contains("csvSpread=", logLine);
        Assert.Contains("execPnl=", logLine);
    }

    [Fact]
    public void CarryTradeOpenSnapshot_FlatPrices_MatchesExecutorFundingFeesModel()
    {
        var snapshot = CarryTradeOpenSnapshotBuilder.Build(new CarryTradeOpenSnapshotInput
        {
            Coin = "ETH",
            LongExchange = "bybit",
            ShortExchange = "okx",
            Volume = 1m,
            FundingRateLong = 0.0001m,
            FundingRateShort = 0.0005m,
            AskLong = 100m,
            BidLong = 100m,
            AskShort = 100m,
            BidShort = 100m,
            CommissionLongFraction = 0.001m,
            CommissionShortFraction = 0.001m,
            IncludeShortLegFunding = true,
            PriorityText = "score 2"
        });

        Assert.Equal(-0.36m, snapshot.TotalPnlUsdt, 2);
        Assert.Equal(snapshot.ExecutorPnlPercent, snapshot.RoiPercent, 3);
    }

    [Fact]
    public void CarryTradeOpenSnapshot_Format_ContainsLegDetails()
    {
        var openUtc = new DateTime(2026, 6, 24, 18, 9, 2, DateTimeKind.Utc);
        var snapshot = CarryTradeOpenSnapshotBuilder.Build(new CarryTradeOpenSnapshotInput
        {
            Coin = "ETH",
            LongExchange = "BYBIT",
            ShortExchange = "OKX",
            Volume = 10m,
            FundingRateLong = -0.0002m,
            FundingRateShort = 0.0008m,
            AskLong = 2500.5m,
            BidLong = 2500.1m,
            AskShort = 2500.3m,
            BidShort = 2500.0m,
            CommissionLongFraction = 0.001m,
            CommissionShortFraction = 0.001m,
            IncludeShortLegFunding = true,
            PriorityText = "score 1",
            OpenTimeUtc = openUtc,
            NextFundingUtc = openUtc.AddHours(2)
        });

        string message = CarryTradeOpenSnapshotBuilder.FormatTelegramMessage(snapshot);

        Assert.Contains("💰 ETH/USDT Funding Arbitrage", message);
        Assert.Contains("📈 Long: BYBIT", message);
        Assert.Contains("📉 Short: OKX", message);
        Assert.Contains("🕐 время открытия: 24.06.2026 18:09:02 UTC / 24.06.2026 21:09:02 MSK", message);
        Assert.Contains("⏰ ближайший funding:", message);
        Assert.Contains("Итоговый PNL:", message);
        Assert.Contains("ROI:", message);
    }

    [Fact]
    public void FormatTelegramMessage_IncludesBookDepthWhenMeasured()
    {
        var snapshot = CarryTradeOpenSnapshotBuilder.Build(new CarryTradeOpenSnapshotInput
        {
            Coin = "ACE",
            LongExchange = "BINANCE",
            ShortExchange = "BYBIT",
            Volume = 100m,
            FundingRateLong = -0.001m,
            FundingRateShort = 0.0005m,
            AskLong = 1m,
            BidLong = 0.999m,
            AskShort = 1.001m,
            BidShort = 1m,
            CommissionLongFraction = 0.0004m,
            CommissionShortFraction = 0.0004m,
            IncludeShortLegFunding = true,
            PriorityText = "best pnl 0.100%",
            OpenTimeUtc = new DateTime(2026, 7, 20, 0, 0, 0, DateTimeKind.Utc),
            NextFundingUtc = new DateTime(2026, 7, 20, 0, 0, 0, DateTimeKind.Utc),
            HasBookDepth = true,
            BookDepthSlippagePct = 0.05m,
            LongBookDepthUsdt = 1500m,
            ShortBookDepthUsdt = 800m,
            OrderNotionalUsdt = 200m
        });

        string message = CarryTradeOpenSnapshotBuilder.FormatTelegramMessage(snapshot);

        Assert.Contains("глубина стакана @slip 0.050%", message);
        Assert.Contains("long 1500.00 USDT", message);
        Assert.Contains("short 800.00 USDT", message);
        Assert.Contains("order≈200.00 USDT", message);
    }

    [Fact]
    public void CarryTradeBookSanity_DetectsCrossedBook()
    {
        Assert.True(CarryTradeBookSanity.IsBookCrossed(17.777m, 18.394m));
        Assert.False(CarryTradeBookSanity.IsBookCrossed(18.183m, 18.182m));
        Assert.False(CarryTradeBookSanity.IsBookCrossed(0m, 18.394m));
        Assert.False(CarryTradeBookSanity.IsBookCrossed(18.394m, 0m));
    }

    [Fact]
    public void CarryTradeBookSanity_ClampsPhantomGainToSpreadCost()
    {
        // нормальный стакан: цена-PnL отрицательна (платим спред)
        Assert.Equal(-0.55m, CarryTradeBookSanity.SafeLegPricePnl(18.183m, 18.182m, 550m), 4);

        // скрещённый стакан: сырая (+339.35) клэмпится до стоимости спреда (-339.35)
        Assert.Equal(-339.35m, CarryTradeBookSanity.SafeLegPricePnl(17.777m, 18.394m, 550m), 2);
    }

    [Fact]
    public void CarryTradeOpenSnapshot_CrossedBook_NoPhantomProfit()
    {
        // воспроизводит реальный снапшот LAB/USDT: BYBIT bid 18.394 > ask 17.777
        var snapshot = CarryTradeOpenSnapshotBuilder.Build(new CarryTradeOpenSnapshotInput
        {
            Coin = "LAB",
            LongExchange = "OKX",
            ShortExchange = "BYBIT",
            Volume = 550m,
            FundingRateLong = -0.002319m,
            FundingRateShort = -0.000255m,
            AskLong = 18.183m,
            BidLong = 18.182m,
            AskShort = 17.777m,
            BidShort = 18.394m,
            CommissionLongFraction = 0.0005m,
            CommissionShortFraction = 0.00055m,
            IncludeShortLegFunding = false,
            PriorityText = "best pnl 0.011%"
        });

        Assert.True(snapshot.HasCrossedBook);
        Assert.True(snapshot.ShortLeg.BookCrossed);
        Assert.False(snapshot.LongLeg.BookCrossed);
        Assert.False(snapshot.PriceDataReliable);

        // фантомный +328 устранён: short price-PnL не положителен
        Assert.True(snapshot.ShortLeg.PricePnlUsdt <= 0m);
        // итог не раздут фантомной прибылью (раньше было ~+341)
        Assert.True(snapshot.TotalPnlUsdt < 0m);

        string message = CarryTradeOpenSnapshotBuilder.FormatTelegramMessage(snapshot);
        Assert.Contains("инвертированный стакан", message);
        Assert.Contains("ненадёжно", message);
        Assert.Contains("bid > ask", message);
    }

    [Fact]
    public void CarryTradeOpenSnapshot_NormalBook_NoCrossedWarning()
    {
        var snapshot = CarryTradeOpenSnapshotBuilder.Build(new CarryTradeOpenSnapshotInput
        {
            Coin = "ETH",
            LongExchange = "BYBIT",
            ShortExchange = "OKX",
            Volume = 10m,
            FundingRateLong = -0.0002m,
            FundingRateShort = 0.0008m,
            AskLong = 2500.5m,
            BidLong = 2500.1m,
            AskShort = 2500.3m,
            BidShort = 2500.0m,
            CommissionLongFraction = 0.001m,
            CommissionShortFraction = 0.001m,
            IncludeShortLegFunding = true,
            PriorityText = "score 1"
        });

        Assert.False(snapshot.HasCrossedBook);
        Assert.True(snapshot.PriceDataReliable);
        Assert.DoesNotContain("инвертированный стакан", CarryTradeOpenSnapshotBuilder.FormatTelegramMessage(snapshot));
    }

    [Fact]
    public void CarryTradeSnapshotFormatting_UsesExchangeIdUppercase()
    {
        Assert.Equal("BYBIT", CarryTradeSnapshotFormatting.FormatExchangeId("bybit", "v134tab3"));
        Assert.Equal("v134tab1", CarryTradeSnapshotFormatting.FormatExchangeId("", "v134tab1"));
    }

    [Fact]
    public void CarryTradeSnapshotFormatting_ResolveExchangeName_UsesExchangeIdNotTab()
    {
        var ids = new[] { "binance", "bybit", "okx", "bitget" };
        Assert.Equal("BINANCE", CarryTradeSnapshotFormatting.ResolveExchangeName(ids, 0, "PricePNLtab0"));
        Assert.Equal("BYBIT", CarryTradeSnapshotFormatting.ResolveExchangeName(ids, 1, "PricePNLtab1"));
    }

    [Fact]
    public void CarryTradeSnapshotFormatting_ResolveStoredExchangeName_FixesLegacyTabName()
    {
        var ids = new[] { "binance", "bybit" };
        var tabs = new[] { "PricePNLtab0", "PricePNLtab1" };
        Assert.Equal("BINANCE", CarryTradeSnapshotFormatting.ResolveStoredExchangeName(ids, tabs, "PricePNLtab0"));
        Assert.Equal("BYBIT", CarryTradeSnapshotFormatting.ResolveStoredExchangeName(ids, tabs, "PricePNLtab1"));
        Assert.Equal("BINANCE", CarryTradeSnapshotFormatting.ResolveStoredExchangeName(ids, tabs, "BINANCE"));
    }

    [Fact]
    public void CarryTradePnlReportFormatting_HoldDuration_UsesHoursWhenOver60()
    {
        Assert.Equal("43m", CarryTradePnlReportFormatting.FormatHoldDuration(43));
        Assert.Equal("7h 44m", CarryTradePnlReportFormatting.FormatHoldDuration(464));
        Assert.Equal("13h 44m", CarryTradePnlReportFormatting.FormatHoldDuration(824));
    }

    [Fact]
    public void SignalCycleRecoveryLogic_AllPairsBlocked_WhenNoneReady()
    {
        var pairs = new[]
        {
            new CarryTradePair { IsActive = true, SecurityName = "LAB" },
            new CarryTradePair { IsActive = true, SecurityName = "ME" }
        };

        Assert.True(SignalCycleRecoveryLogic.AllPairsBlockedForEntry(pairs, _ => false));
        Assert.False(SignalCycleRecoveryLogic.AllPairsBlockedForEntry(pairs, p => p.SecurityName == "ME"));
        Assert.False(SignalCycleRecoveryLogic.AllPairsBlockedForEntry(Array.Empty<CarryTradePair>(), _ => false));
    }

    [Fact]
    public void SignalCycleRecoveryLogic_ShouldRecover_AfterConfiguredMinutes()
    {
        var since = new DateTime(2026, 6, 25, 0, 0, 0, DateTimeKind.Utc);
        var now = since.AddMinutes(30);

        Assert.True(SignalCycleRecoveryLogic.ShouldRecoverStaleWaitingCycle(now, since, 30));
        Assert.False(SignalCycleRecoveryLogic.ShouldRecoverStaleWaitingCycle(now, since, 31));
        Assert.False(SignalCycleRecoveryLogic.ShouldRecoverStaleWaitingCycle(now, DateTime.MinValue, 30));
    }

    [Fact]
    public void OpenPositionConnectionPolicy_PairHasOpenLegs_WhenAnyLegState()
    {
        var pair = new CarryTradePair { SecurityName = "LAB" };

        Assert.False(OpenPositionConnectionPolicy.PairHasOpenLegs(pair));
        Assert.False(OpenPositionConnectionPolicy.PairHasOpenLegs(null));

        pair.HasOpenPosition = true;
        Assert.True(OpenPositionConnectionPolicy.PairHasOpenLegs(pair));

        pair.HasOpenPosition = false;
        pair.PosLong = 50;
        Assert.True(OpenPositionConnectionPolicy.PairHasOpenLegs(pair));

        pair.PosLong = 0;
        pair.PosShort = 51;
        Assert.True(OpenPositionConnectionPolicy.PairHasOpenLegs(pair));
    }

    [Fact]
    public void OpenPositionConnectionPolicy_RequiresLegPreservation_DuringOpenAndClose()
    {
        Assert.False(OpenPositionConnectionPolicy.RequiresLegPreservation(SignalBotState.Idle, false));
        Assert.False(OpenPositionConnectionPolicy.RequiresLegPreservation(SignalBotState.WaitingFunding, false));
        Assert.True(OpenPositionConnectionPolicy.RequiresLegPreservation(SignalBotState.WaitingFunding, true));
        Assert.True(OpenPositionConnectionPolicy.RequiresLegPreservation(SignalBotState.PositionsOpen, false));
        Assert.True(OpenPositionConnectionPolicy.RequiresLegPreservation(SignalBotState.Closing, false));
    }

    [Fact]
    public void ShouldMarkFundingOpenWindowMissed_WhenSettlementPassedWithoutOpen()
    {
        Assert.True(FundingTimingLogic.ShouldMarkFundingOpenWindowMissed(0, false, false));
        Assert.True(FundingTimingLogic.ShouldMarkFundingOpenWindowMissed(-3, false, false));
        Assert.False(FundingTimingLogic.ShouldMarkFundingOpenWindowMissed(0, true, false));
        Assert.False(FundingTimingLogic.ShouldMarkFundingOpenWindowMissed(0, false, true));
        Assert.False(FundingTimingLogic.ShouldMarkFundingOpenWindowMissed(5, false, false));
    }

    [Fact]
    public void FundingCycleLogic_IsPairAwaitingFundingOpen_UntilSettlementOrMissed()
    {
        var now = new DateTime(2026, 6, 25, 11, 50, 0, DateTimeKind.Utc);
        var funding = new DateTime(2026, 6, 25, 12, 0, 0, DateTimeKind.Utc);
        var pair = new CarryTradePair
        {
            SecurityName = "ME",
            IsActive = true,
            NextFundingTimeLong = funding,
            NextFundingTimeShort = funding
        };

        Assert.True(FundingCycleLogic.IsPairAwaitingFundingOpen(pair, now));

        pair.FundingOpenWindowMissed = true;
        Assert.False(FundingCycleLogic.IsPairAwaitingFundingOpen(pair, now));

        pair.FundingOpenWindowMissed = false;
        pair.HasOpenPosition = true;
        Assert.False(FundingCycleLogic.IsPairAwaitingFundingOpen(pair, now));
    }

    [Fact]
    public void FundingCycleLogic_IsSignalCycleComplete_WhenNoOpenAndNoAwaiting()
    {
        var now = new DateTime(2026, 6, 25, 12, 30, 0, DateTimeKind.Utc);
        var funding = new DateTime(2026, 6, 25, 13, 0, 0, DateTimeKind.Utc);
        var pairs = new[]
        {
            new CarryTradePair
            {
                SecurityName = "ME",
                IsActive = true,
                FundingOpenWindowMissed = true
            },
            new CarryTradePair
            {
                SecurityName = "LAB",
                IsActive = true,
                NextFundingTimeLong = funding,
                NextFundingTimeShort = funding
            }
        };

        Assert.False(FundingCycleLogic.IsSignalCycleComplete(pairs, now));

        pairs[1].FundingOpenWindowMissed = true;
        Assert.True(FundingCycleLogic.IsSignalCycleComplete(pairs, now));
    }

    [Fact]
    public void CanOpenPairWithCoinLimits_GlobalOneCoin_BlocksSecondCoin()
    {
        var open = new CarryTradePair { SecurityName = "ME", LongExIdx = 0, ShortExIdx = 1 };
        var candidate = new CarryTradePair { SecurityName = "LAB", LongExIdx = 0, ShortExIdx = 2 };

        Assert.False(CarryTradeOpenSelection.CanOpenPairWithCoinLimits(
            candidate,
            new[] { open },
            oneCoinPerExchange: false,
            oneCoinGlobal: true));

        Assert.True(CarryTradeOpenSelection.CanOpenPairWithCoinLimits(
            candidate,
            new[] { open },
            oneCoinPerExchange: false,
            oneCoinGlobal: false));

        Assert.True(CarryTradeOpenSelection.CanOpenPairWithCoinLimits(
            candidate,
            new[] { open },
            oneCoinPerExchange: true,
            oneCoinGlobal: true,
            relaxAgainstOpenPositions: true));
    }

    [Fact]
    public void TabEventThrottle_PruneInactiveKeys_RemovesStaleTabs()
    {
        var sync = new object();
        var retain = new HashSet<string> { "tab-a" };
        var lastByKey = new Dictionary<string, DateTime>
        {
            ["tab-a"] = DateTime.UtcNow,
            ["tab-b"] = DateTime.UtcNow
        };

        TabEventThrottle.PruneInactiveKeys(sync, lastByKey, retain);

        Assert.Single(lastByKey);
        Assert.True(lastByKey.ContainsKey("tab-a"));
    }

    [Fact]
    public void StringLogThrottle_PruneInactiveKeys_RemovesEmptyKeyWithoutThrow()
    {
        var sync = new object();
        var dict = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase)
        {
            ["ANKR@1"] = DateTime.UtcNow,
            [string.Empty] = DateTime.UtcNow
        };

        StringLogThrottle.PruneInactiveKeys(sync, dict, new[] { "ANKR@1" });

        Assert.Single(dict);
        Assert.True(dict.ContainsKey("ANKR@1"));
    }

    [Fact]
    public void StringLogThrottle_PruneInactiveKeys_RemovesStaleKeys()
    {
        var sync = new object();
        var dict = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase)
        {
            ["ANKR@1"] = DateTime.UtcNow,
            ["HOT@0"] = DateTime.UtcNow
        };

        StringLogThrottle.PruneInactiveKeys(sync, dict, new[] { "ANKR@1" });

        Assert.Single(dict);
        Assert.True(dict.ContainsKey("ANKR@1"));
    }

    [Fact]
    public void TabEventThrottle_PerKey_IndependentIntervals()
    {
        var sync = new object();
        var lastByKey = new Dictionary<string, DateTime>();
        var now = new DateTime(2026, 6, 24, 18, 0, 0, DateTimeKind.Utc);
        var interval = TimeSpan.FromSeconds(5);

        Assert.True(TabEventThrottle.ShouldProcess(sync, lastByKey, "tab-a", interval, now));
        Assert.False(TabEventThrottle.ShouldProcess(sync, lastByKey, "tab-a", interval, now.AddSeconds(2)));
        Assert.True(TabEventThrottle.ShouldProcess(sync, lastByKey, "tab-b", interval, now.AddSeconds(2)));
        Assert.True(TabEventThrottle.ShouldProcess(sync, lastByKey, "tab-a", interval, now.AddSeconds(5)));
    }

    [Fact]
    public void CarryTradeSnapshotTime_LocalKindMatchesUtcFormatting()
    {
        var utc = new DateTime(2026, 6, 24, 18, 9, 2, DateTimeKind.Utc);
        var local = DateTime.SpecifyKind(utc.ToLocalTime(), DateTimeKind.Local);

        Assert.Equal(
            CarryTradeSnapshotTime.FormatUtcAndMsk(utc),
            CarryTradeSnapshotTime.FormatUtcAndMsk(local));
    }

    [Fact]
    public void CarryTradeSnapshotTime_FormatUserTimeLine_IncludesLabel()
    {
        var utc = new DateTime(2026, 6, 24, 18, 9, 2, DateTimeKind.Utc);
        string line = CarryTradeSnapshotTime.FormatUserTimeLine(utc, "🕐 время открытия:");

        Assert.StartsWith("🕐 время открытия:", line);
        Assert.Contains("18:09:02 UTC", line);
        Assert.Contains("21:09:02 MSK", line);
    }

    [Fact]
    public void TradFiCoinRegistry_MergesParameterDynamicAndDefaults()
    {
        var dynamic = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "NEWCOIN" };
        var merged = TradFiCoinRegistry.BuildMergedSet("CUSTOM", dynamic);

        Assert.True(merged.Contains("CUSTOM"));
        Assert.True(merged.Contains("NEWCOIN"));
        Assert.True(merged.Contains("SKHYNIX"));
        Assert.True(merged.Contains("SAMSUNG"));
        Assert.True(merged.Contains("UNH"));
        Assert.True(merged.Contains("APP"));
    }

    [Fact]
    public void TradFiCoinRegistry_IsTradFiCoin_CaseInsensitive()
    {
        var merged = TradFiCoinRegistry.BuildMergedSet(string.Empty, null);
        Assert.True(TradFiCoinRegistry.IsTradFiCoin("skhynix", merged));
        Assert.True(TradFiCoinRegistry.IsTradFiCoin("unh", merged));
        Assert.False(TradFiCoinRegistry.IsTradFiCoin("BTC", merged));
    }

    [Fact]
    public void TradFiCoinRegistry_BuildAutoUpdateCsv_MergesAndSorts_PreservesManualExtras()
    {
        var binance = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ZZZNEW", "AAPL" };
        string csv = TradFiCoinRegistry.BuildAutoUpdateCsv("UNH, custom", binance);

        Assert.Contains("AAPL", csv, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ZZZNEW", csv, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("UNH", csv, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CUSTOM", csv, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("SKHYNIX", csv, StringComparison.OrdinalIgnoreCase);

        string[] parts = csv.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        string[] sorted = parts.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
        Assert.Equal(sorted, parts);
    }

    [Fact]
    public void TradFiCoinRegistry_SameCoinSet_IgnoresOrderAndCase()
    {
        Assert.True(TradFiCoinRegistry.SameCoinSet("b, a", "A, B"));
        Assert.False(TradFiCoinRegistry.SameCoinSet("A", "A, B"));
    }

    [Fact]
    public void LegTabResolver_PrefersPositionNumberMatch()
    {
        const string comment = "SLX_20260706_065505270_171";
        var pair = new CarryTradePair
        {
            SecurityName = "SLX",
            LongExIdx = 2,
            ShortExIdx = 3,
            UniqueComment = comment,
            PosLong = 461,
            PosShort = 462
        };

        var bindings = new[]
        {
            new CarryTradeLegTabBinding
            {
                UniqueComment = comment,
                ScreenerIdx = 0,
                PositionNumber = 999,
                IsLong = true
            },
            new CarryTradeLegTabBinding
            {
                UniqueComment = comment,
                ScreenerIdx = 2,
                PositionNumber = 461,
                IsLong = true
            }
        };

        Assert.True(CarryTradeLegTabResolver.TrySelectBinding(pair, isLong: true, bindings, out var selected));
        Assert.Equal(461, selected.PositionNumber);
        Assert.Equal(2, selected.ScreenerIdx);
    }

    [Fact]
    public void LegTabResolver_FallsBackToGetTabOrFind_WhenNoJournal()
    {
        var pair = new CarryTradePair { SecurityName = "SLX", IsActive = true };
        Assert.False(CarryTradeLegTabResolver.ShouldPreferJournal(pair));
        Assert.False(CarryTradeLegTabResolver.TrySelectBinding(
            pair,
            isLong: true,
            Array.Empty<CarryTradeLegTabBinding>(),
            out _));
    }

    [Fact]
    public void OrphanSweepLogic_SkipOwned_WhenPairHasOpenLegs()
    {
        const string comment = "SLX_20260706_065505270_171";
        var pairs = new[]
        {
            new CarryTradePair
            {
                SecurityName = "SLX",
                IsActive = true,
                UniqueComment = comment,
                PosLong = 461,
                PosShort = 462,
                HasOpenPosition = true
            }
        };

        Assert.Equal(
            CarryTradeOrphanSweepLogic.OrphanSweepDisposition.SkipOwned,
            CarryTradeOrphanSweepLogic.ClassifyPosition(comment, 461, pairs));
        Assert.False(CarryTradeOrphanSweepLogic.ShouldSweepCarryLeg(comment, 461, pairs));
    }

    [Fact]
    public void OrphanSweepLogic_DeferRecovery_WhenCsvPairWithoutState()
    {
        const string comment = "SLX_20260706_065505270_171";
        var pairs = new[]
        {
            new CarryTradePair { SecurityName = "SLX", IsActive = true }
        };

        Assert.Equal(
            CarryTradeOrphanSweepLogic.OrphanSweepDisposition.DeferRecovery,
            CarryTradeOrphanSweepLogic.ClassifyPosition(comment, 461, pairs));
        Assert.True(CarryTradeOrphanSweepLogic.IsUnownedCarryLeg(comment, 461, pairs));
        Assert.False(CarryTradeOrphanSweepLogic.ShouldSweepCarryLeg(comment, 461, pairs));
    }

    [Fact]
    public void OrphanSweepLogic_Sweep_WhenNoMatchingCsvPair()
    {
        const string comment = "HOT_20260704_235505053_359";
        var pairs = new[]
        {
            new CarryTradePair { SecurityName = "SLX", IsActive = true }
        };

        Assert.Equal(
            CarryTradeOrphanSweepLogic.OrphanSweepDisposition.Sweep,
            CarryTradeOrphanSweepLogic.ClassifyPosition(comment, 430, pairs));
        Assert.True(CarryTradeOrphanSweepLogic.ShouldSweepCarryLeg(comment, 430, pairs));
    }

    [Fact]
    public void UnownedBlocksOnlySameCoin()
    {
        Assert.False(CarryTradeOrphanOpenGuard.ShouldBlockNewOpenForCoin(
            "HOT",
            positionsOpened: false,
            hasUnownedCarryLegsForCoin: false));
        Assert.True(CarryTradeOrphanOpenGuard.ShouldBlockNewOpenForCoin(
            "SLX",
            positionsOpened: false,
            hasUnownedCarryLegsForCoin: true));
        Assert.False(CarryTradeOrphanOpenGuard.ShouldBlockNewOpenForCoin(
            "HOT",
            positionsOpened: false,
            hasUnownedCarryLegsForCoin: false));
        Assert.False(CarryTradeOrphanOpenGuard.ShouldBlockNewOpenForCoin(
            "SLX",
            positionsOpened: true,
            hasUnownedCarryLegsForCoin: true));

        const string slxOrphanComment = "SLX_20260706_065505270_171";
        const string hotOrphanComment = "HOT_20260706_065505270_172";
        var pairs = new[]
        {
            new CarryTradePair { SecurityName = "LAB", IsActive = true, UniqueComment = "LAB_20260706_120000000_999" }
        };

        Assert.True(CarryTradeOrphanSweepLogic.ShouldSweepCarryLeg(slxOrphanComment, 430, pairs));
        Assert.True(CarryTradeOrphanSweepLogic.ShouldSweepCarryLeg(hotOrphanComment, 431, pairs));
        Assert.False(CarryTradeOrphanOpenGuard.ShouldBlockNewOpenForCoin(
            "LAB",
            positionsOpened: false,
            hasUnownedCarryLegsForCoin: false));
        Assert.False(CarryTradeOrphanOpenGuard.ShouldBlockNewOpenForCoin(
            "HOT",
            positionsOpened: false,
            hasUnownedCarryLegsForCoin: false));
    }

    [Fact]
    public void CarryTradeOrphanOpenGuard_BlocksOnlyWhenUnownedLegsAndNoSessionFlag()
    {
        Assert.False(CarryTradeOrphanOpenGuard.ShouldBlockNewOpen(positionsOpened: true, hasUnownedCarryLegs: true));
        Assert.False(CarryTradeOrphanOpenGuard.ShouldBlockNewOpen(positionsOpened: false, hasUnownedCarryLegs: false));
        Assert.True(CarryTradeOrphanOpenGuard.ShouldBlockNewOpen(positionsOpened: false, hasUnownedCarryLegs: true));
    }

    [Fact]
    public void ReentryGuard_BlocksAfterFail_UntilCooldownExpires()
    {
        var pair = new CarryTradePair { SecurityName = "LAB" };
        var settlement = new DateTime(2026, 6, 30, 1, 0, 0, DateTimeKind.Utc);
        var t0 = new DateTime(2026, 6, 30, 0, 59, 41, DateTimeKind.Utc);

        CarryTradeReentryGuard.RegisterAttempt(pair, settlement);
        Assert.False(CarryTradeReentryGuard.IsReentryBlocked(pair, t0, out _));

        CarryTradeReentryGuard.RegisterFail(pair, t0);
        Assert.True(CarryTradeReentryGuard.IsReentryBlocked(pair, t0.AddSeconds(10), out string reason));
        Assert.Contains("cooldown", reason);

        Assert.False(CarryTradeReentryGuard.IsReentryBlocked(pair, t0.AddSeconds(61), out _));
    }

    [Fact]
    public void ReentryGuard_MarksWindowMissed_AfterMaxFails()
    {
        var pair = new CarryTradePair { SecurityName = "LAB" };
        var settlement = new DateTime(2026, 6, 30, 1, 0, 0, DateTimeKind.Utc);
        var t0 = new DateTime(2026, 6, 30, 0, 59, 41, DateTimeKind.Utc);

        CarryTradeReentryGuard.RegisterAttempt(pair, settlement);
        CarryTradeReentryGuard.RegisterFail(pair, t0);
        Assert.False(pair.FundingOpenWindowMissed);

        CarryTradeReentryGuard.RegisterFail(pair, t0.AddSeconds(61));
        Assert.True(pair.FundingOpenWindowMissed);
        Assert.Equal(CarryTradeReentryGuard.MaxFailsPerSettlement, pair.OpenFailCount);
    }

    [Fact]
    public void ReentryGuard_ResetsCounters_OnNewSettlement()
    {
        var pair = new CarryTradePair { SecurityName = "LAB" };
        var s1 = new DateTime(2026, 6, 30, 1, 0, 0, DateTimeKind.Utc);
        var s2 = new DateTime(2026, 6, 30, 2, 0, 0, DateTimeKind.Utc);
        var t0 = new DateTime(2026, 6, 30, 0, 59, 41, DateTimeKind.Utc);

        CarryTradeReentryGuard.RegisterAttempt(pair, s1);
        CarryTradeReentryGuard.RegisterFail(pair, t0);
        Assert.Equal(1, pair.OpenFailCount);

        CarryTradeReentryGuard.RegisterAttempt(pair, s2);
        Assert.Equal(0, pair.OpenFailCount);
        Assert.False(CarryTradeReentryGuard.IsReentryBlocked(pair, t0, out _));
    }

    [Fact]
    public void VolumeValidator_RejectsVolumeThatRoundsToZero()
    {
        bool ok = CarryTradeVolumeValidator.LegAcceptsVolume(
            0.4m, decimalsVolume: 0, minTradeAmount: 1m, minInContractCurrency: false, price: 100m, out string reason);
        Assert.False(ok);
        Assert.Contains("округляется до 0", reason);
    }

    [Fact]
    public void VolumeValidator_RejectsBelowMinContracts()
    {
        bool ok = CarryTradeVolumeValidator.LegAcceptsVolume(
            1m, decimalsVolume: 0, minTradeAmount: 5m, minInContractCurrency: false, price: 100m, out string reason);
        Assert.False(ok);
        Assert.Contains("< min", reason);
    }

    [Fact]
    public void VolumeValidator_RejectsBelowMinNotional()
    {
        bool ok = CarryTradeVolumeValidator.LegAcceptsVolume(
            1m, decimalsVolume: 2, minTradeAmount: 50m, minInContractCurrency: true, price: 10m, out string reason);
        Assert.False(ok);
        Assert.Contains("notional", reason);
    }

    [Fact]
    public void VolumeValidator_AcceptsValidVolume()
    {
        bool ok = CarryTradeVolumeValidator.LegAcceptsVolume(
            2m, decimalsVolume: 2, minTradeAmount: 1m, minInContractCurrency: false, price: 10m, out _);
        Assert.True(ok);
    }

    [Fact]
    public void VolumeValidator_NormalizesToLotSize()
    {
        decimal normalized = CarryTradeVolumeValidator.NormalizeToSecurityStep(99m, volumeStep: 10m, decimalsVolume: 0);
        Assert.Equal(90m, normalized);

        decimal both = CarryTradeVolumeValidator.NormalizeVolumeForBothLegs(
            99m,
            longVolumeStep: 10m,
            longDecimalsVolume: 0,
            shortVolumeStep: 1m,
            shortDecimalsVolume: 0,
            out string reason);
        Assert.Equal(90m, both);
        Assert.True(string.IsNullOrEmpty(reason));
    }

    [Fact]
    public void TryAlignPairVolume_IncompatibleSteps()
    {
        Assert.False(CarryTradeVolumeValidator.TryAlignPairVolume(
            0.5m,
            longVolumeStep: 10m,
            longDecimalsVolume: 0,
            shortVolumeStep: 7m,
            shortDecimalsVolume: 0,
            out decimal aligned,
            out string reason));
        Assert.Equal(0m, aligned);
        Assert.False(string.IsNullOrEmpty(reason));
        Assert.Contains("не выравнивается", reason);
    }

    [Fact]
    public void VolumeValidator_AlignPairVolume_IteratesUntilBothLegsMatch()
    {
        Assert.True(CarryTradeVolumeValidator.TryAlignPairVolume(
            95m,
            longVolumeStep: 10m,
            longDecimalsVolume: 0,
            shortVolumeStep: 4m,
            shortDecimalsVolume: 0,
            out decimal aligned,
            out string reason));
        Assert.Equal(80m, aligned);
        Assert.True(string.IsNullOrEmpty(reason));

        Assert.True(CarryTradeVolumeValidator.LegVolumesMatchAfterRounding(
            aligned, 10m, 0, 4m, 0, out decimal longR, out decimal shortR));
        Assert.Equal(80m, longR);
        Assert.Equal(80m, shortR);
    }

    [Fact]
    public void VolumeValidator_OpenedLegVolumesMatch_RejectsMismatch()
    {
        Assert.True(CarryTradeVolumeValidator.OpenedLegVolumesMatch(90m, 90m, 90m));
        Assert.False(CarryTradeVolumeValidator.OpenedLegVolumesMatch(90m, 99m, 90m));
        Assert.False(CarryTradeVolumeValidator.OpenedLegVolumesMatch(90m, 90m, 80m));
    }

    [Fact]
    public void VolumeValidator_AnkrLikeNotionalMismatch_RejectsExposure()
    {
        const decimal longVol = 5122m;
        const decimal shortVol = 3356m;
        const decimal longPrice = 0.003906m;
        const decimal shortPrice = 0.003891m;

        Assert.False(CarryTradeVolumeValidator.OpenedLegNotionalMatch(
            longVol, shortVol, longPrice, shortPrice));

        Assert.False(CarryTradeVolumeValidator.OpenedLegExposureMatch(
            longVol,
            shortVol,
            expectedAlignedVolume: 5122m,
            longPrice,
            shortPrice,
            longPortfolioVolume: 0m,
            shortPortfolioVolume: 0m,
            out string reason));
        Assert.Contains("контрактов", reason);
    }

    [Fact]
    public void VolumeValidator_JournalPortfolioMismatch_RejectsStaleJournal()
    {
        Assert.False(CarryTradeVolumeValidator.OpenedLegExposureMatch(
            longOpenVolume: 5122m,
            shortOpenVolume: 5122m,
            expectedAlignedVolume: 5122m,
            longEntryPrice: 0.003906m,
            shortEntryPrice: 0.003891m,
            longPortfolioVolume: 5122m,
            shortPortfolioVolume: 3356m,
            out string reason));
        Assert.Contains("short journal≠portfolio", reason);
    }

    [Fact]
    public void VolumeValidator_OpenedLegExposureMatch_AcceptsBalancedAnkrNotional()
    {
        const decimal vol = 3356m;
        const decimal longPrice = 0.003906m;
        const decimal shortPrice = 0.003891m;

        Assert.True(CarryTradeVolumeValidator.OpenedLegExposureMatch(
            vol,
            vol,
            expectedAlignedVolume: vol,
            longPrice,
            shortPrice,
            longPortfolioVolume: vol,
            shortPortfolioVolume: vol,
            out string reason));
        Assert.True(string.IsNullOrEmpty(reason));
    }

    [Fact]
    public void Recovery_DeduplicateLegs_RemovesDuplicatePositionNumbers()
    {
        var group = new CarryTradePositionRecoveryLogic.RecoveredPairSnapshot
        {
            UniqueComment = "HOT_20260704_235505053_359",
            Coin = "HOT"
        };
        group.Legs.Add(new CarryTradePositionRecoveryLogic.RecoveredLegSnapshot
        {
            PositionNumber = 430,
            IsLong = true,
            ScreenerIdx = 0
        });
        group.Legs.Add(new CarryTradePositionRecoveryLogic.RecoveredLegSnapshot
        {
            PositionNumber = 430,
            IsLong = true,
            ScreenerIdx = 0
        });

        CarryTradePositionRecoveryLogic.DeduplicateLegs(group);

        Assert.Single(group.Legs);
        Assert.Equal(430, group.Legs[0].PositionNumber);
    }

    // ── FundingSignalCarryTradePNLBot: закрытие по PNL_trading ──────────────────────────

    [Fact]
    public void ClosePnl_NoFees_ProfitableWhenLongRisesAndShortFalls()
    {
        // Лонг вошёл @100, вышел @110 (+10); Шорт вошёл @100, вышел @95 (+5); qty=1; комиссий нет.
        decimal pnl = CarryTradeClosePnlLogic.CalculateTradePnl(
            entryPriceLong: 100m, exitPriceLong: 110m, qtyLong: 1m, commissionLongFraction: 0m,
            entryPriceShort: 100m, exitPriceShort: 95m, qtyShort: 1m, commissionShortFraction: 0m);

        Assert.Equal(15m, pnl);
    }

    [Fact]
    public void ClosePnl_NoFees_LossWhenLongFallsAndShortRises()
    {
        // Лонг 100→90 (−10), Шорт 100→105 (−5), qty=1, без комиссий → −15.
        decimal pnl = CarryTradeClosePnlLogic.CalculateTradePnl(
            100m, 90m, 1m, 0m,
            100m, 105m, 1m, 0m);

        Assert.Equal(-15m, pnl);
    }

    [Fact]
    public void ClosePnl_RoundTripCommissions_MatchFormula()
    {
        // fee 0.1% обе ноги, qty=2.
        // комиссии = (100+110)*2*0.001 + (95+100)*2*0.001 = 0.42 + 0.39 = 0.81
        decimal fees = CarryTradeClosePnlLogic.CalculateRoundTripCommissions(
            100m, 110m, 2m, 0.001m,
            100m, 95m, 2m, 0.001m);

        Assert.Equal(0.81m, fees);
    }

    [Fact]
    public void ClosePnl_FeesReduceProfit()
    {
        // price-PnL = 15*2 = 30; комиссии = 0.81 (см. выше) → 29.19.
        decimal pnl = CarryTradeClosePnlLogic.CalculateTradePnl(
            100m, 110m, 2m, 0.001m,
            100m, 95m, 2m, 0.001m);

        Assert.Equal(29.19m, pnl);
    }

    [Fact]
    public void ClosePnl_HighFeesCanTurnSmallProfitNegative()
    {
        // price-PnL = +1 (qty=1); комиссии при fee 1% = (100+100.5)*0.01 + (99.5+100)*0.01 ≈ 4.0
        decimal pnl = CarryTradeClosePnlLogic.CalculateTradePnl(
            100m, 100.5m, 1m, 0.01m,
            100m, 99.5m, 1m, 0.01m);

        Assert.True(pnl < 0m);
    }

    [Fact]
    public void ShouldClose_WithinWindow_PositivePnl_Closes()
    {
        var entry = new DateTime(2026, 6, 30, 12, 0, 0, DateTimeKind.Utc);
        var now = entry.AddMinutes(10);

        bool close = CarryTradeClosePnlLogic.ShouldClose(
            entry, now, maxHoldMinutes: 50, pnl: 1.5m, pnlIsKnown: true, out string reason);

        Assert.True(close);
        Assert.Contains("PNL_trading", reason);
    }

    [Fact]
    public void ShouldClose_WithinWindow_NonPositivePnl_Waits()
    {
        var entry = new DateTime(2026, 6, 30, 12, 0, 0, DateTimeKind.Utc);
        var now = entry.AddMinutes(10);

        Assert.False(CarryTradeClosePnlLogic.ShouldClose(
            entry, now, 50, pnl: 0m, pnlIsKnown: true, out _));
        Assert.False(CarryTradeClosePnlLogic.ShouldClose(
            entry, now, 50, pnl: -5m, pnlIsKnown: true, out _));
    }

    [Fact]
    public void ShouldClose_WithinWindow_PnlUnknown_Waits()
    {
        var entry = new DateTime(2026, 6, 30, 12, 0, 0, DateTimeKind.Utc);
        var now = entry.AddMinutes(10);

        // даже при положительном "значении" pnl, если оно не рассчитано — не закрываем
        Assert.False(CarryTradeClosePnlLogic.ShouldClose(
            entry, now, 50, pnl: 99m, pnlIsKnown: false, out _));
    }

    [Fact]
    public void ShouldClose_AfterMaxMinutes_ClosesRegardlessOfPnl()
    {
        var entry = new DateTime(2026, 6, 30, 12, 0, 0, DateTimeKind.Utc);
        var now = entry.AddMinutes(50);

        bool close = CarryTradeClosePnlLogic.ShouldClose(
            entry, now, 50, pnl: -100m, pnlIsKnown: true, out string reason);

        Assert.True(close);
        Assert.Contains("истекло", reason);
    }

    [Fact]
    public void ShouldClose_AfterMaxMinutes_ClosesEvenWhenPnlUnknown()
    {
        var entry = new DateTime(2026, 6, 30, 12, 0, 0, DateTimeKind.Utc);
        var now = entry.AddMinutes(60);

        Assert.True(CarryTradeClosePnlLogic.ShouldClose(
            entry, now, 50, pnl: 0m, pnlIsKnown: false, out _));
    }

    [Fact]
    public void ShouldClose_NoEntryTime_NeverCloses()
    {
        var now = new DateTime(2026, 6, 30, 12, 0, 0, DateTimeKind.Utc);

        Assert.False(CarryTradeClosePnlLogic.ShouldClose(
            DateTime.MinValue, now, 50, pnl: 100m, pnlIsKnown: true, out _));
    }

    [Fact]
    public void ShouldClose_PnlPriorityBeforeTimeout_StillUsesPnl()
    {
        // В пределах окна положительный PnL закрывает раньше таймаута.
        var entry = new DateTime(2026, 6, 30, 12, 0, 0, DateTimeKind.Utc);
        var now = entry.AddMinutes(49);

        bool close = CarryTradeClosePnlLogic.ShouldClose(
            entry, now, 50, pnl: 0.01m, pnlIsKnown: true, out string reason);

        Assert.True(close);
        Assert.Contains("PNL_trading", reason);
    }

    // ── FundingSignalCarryTradePNLBot v1.1+: funding gate + armed exit ────────────────


    [Fact]
    public void FundingSnapshot_MatchesLiteralFormula_BothLegsTimesMinusOne()
    {
        // Ask·qty·rate·(−1) + Bid·qty·rate·(−1)
        // = 100·1·0.01·(−1) + 100·1·0.005·(−1) = −1 − 0.5 = −1.5
        decimal snapshot = CarryTradeClosePnlLogic.CalculateFundingSnapshot(
            askLong: 100m, qtyLong: 1m, fundingRateLong: 0.01m,
            bidShort: 100m, qtyShort: 1m, fundingRateShort: 0.005m);

        Assert.Equal(-1.5m, snapshot);
    }

    [Fact]
    public void FundingPnl_UsesAskLongAndBidShortRoundTripCommissions()
    {
        // snapshot = −1.5 (см. выше)
        // fees = (100+100)·1·0.001 + (100+100)·1·0.001 = 0.4
        // PNL_funding = −1.5 − 0.4 = −1.9
        decimal pnl = CarryTradeClosePnlLogic.CalculateFundingPnl(
            entryPriceLong: 100m, askLong: 100m, qtyLong: 1m, fundingRateLong: 0.01m, commissionLongFraction: 0.001m,
            entryPriceShort: 100m, bidShort: 100m, qtyShort: 1m, fundingRateShort: 0.005m, commissionShortFraction: 0.001m);

        Assert.Equal(-1.9m, pnl);
    }

    [Fact]
    public void ShouldArmTradingExit_WhenFundingPnlNegative()
    {
        Assert.True(CarryTradeClosePnlLogic.ShouldArmTradingExit(-0.01m));
        Assert.False(CarryTradeClosePnlLogic.ShouldArmTradingExit(0m));
        Assert.False(CarryTradeClosePnlLogic.ShouldArmTradingExit(1m));
    }

    [Fact]
    public void IsSettlementReadyForFundingGate_OnlyAfterTargetAndOnce()
    {
        var target = new DateTime(2026, 6, 30, 13, 0, 0, DateTimeKind.Utc);
        var before = target.AddMinutes(-1);
        var after = target.AddMinutes(1);

        Assert.False(CarryTradeClosePnlLogic.IsSettlementReadyForFundingGate(before, target, DateTime.MinValue));
        Assert.True(CarryTradeClosePnlLogic.IsSettlementReadyForFundingGate(after, target, DateTime.MinValue));
        Assert.False(CarryTradeClosePnlLogic.IsSettlementReadyForFundingGate(after, target, target));
    }

    [Fact]
    public void ShouldFallbackSettlementRates_OnlyAfterGrace()
    {
        var settled = new DateTime(2026, 7, 23, 16, 0, 0, DateTimeKind.Utc);

        // До истечения grace — ждём (ещё может прийти settled rate).
        Assert.False(CarryTradeClosePnlLogic.ShouldFallbackSettlementRates(
            settled.AddMinutes(9), settled, 10));
        // Ровно на grace и после — fallback.
        Assert.True(CarryTradeClosePnlLogic.ShouldFallbackSettlementRates(
            settled.AddMinutes(10), settled, 10));
        Assert.True(CarryTradeClosePnlLogic.ShouldFallbackSettlementRates(
            settled.AddHours(2), settled, 10));
    }

    [Fact]
    public void ShouldFallbackSettlementRates_GuardsInvalidInput()
    {
        var settled = new DateTime(2026, 7, 23, 16, 0, 0, DateTimeKind.Utc);

        Assert.False(CarryTradeClosePnlLogic.ShouldFallbackSettlementRates(
            settled.AddHours(1), DateTime.MinValue, 10));
        Assert.False(CarryTradeClosePnlLogic.ShouldFallbackSettlementRates(
            settled.AddHours(1), settled, 0));
    }

    [Fact]
    public void ShouldContinueIncompleteClose_WhenClosingSinceAndOpenLegs()
    {
        var since = new DateTime(2026, 7, 19, 12, 15, 8, DateTimeKind.Utc);
        Assert.True(CarryTradeClosePnlLogic.ShouldContinueIncompleteClose(
            since, pairHasOpenLegs: true, out string reason));
        Assert.Contains("close in progress", reason, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("12:15", reason);

        Assert.False(CarryTradeClosePnlLogic.ShouldContinueIncompleteClose(
            DateTime.MinValue, pairHasOpenLegs: true, out _));
        Assert.False(CarryTradeClosePnlLogic.ShouldContinueIncompleteClose(
            since, pairHasOpenLegs: false, out _));
    }

    [Fact]
    public void ShouldCloseWhenArmed_PositiveTradingPnl_Closes()
    {
        var armed = new DateTime(2026, 6, 30, 13, 5, 0, DateTimeKind.Utc);
        var now = armed.AddMinutes(10);

        bool close = CarryTradeClosePnlLogic.ShouldCloseWhenArmed(
            armed, now, exitBeforeMinuteOfHour: 50, tradingPnl: 2m, tradingPnlKnown: true, out string reason);

        Assert.True(close);
        Assert.Contains("PNL_trading", reason);
    }

    [Fact]
    public void ShouldCloseWhenArmed_NegativeTradingPnl_WaitsUntilHourDeadline()
    {
        var armed = new DateTime(2026, 6, 30, 13, 5, 0, DateTimeKind.Utc);
        var now = new DateTime(2026, 6, 30, 13, 15, 0, DateTimeKind.Utc);

        Assert.False(CarryTradeClosePnlLogic.ShouldCloseWhenArmed(
            armed, now, 50, tradingPnl: -5m, tradingPnlKnown: true, out _));
    }

    [Fact]
    public void ShouldCloseWhenArmed_ClosesAtMinuteOfHourDeadline()
    {
        var armed = new DateTime(2026, 6, 30, 13, 0, 0, DateTimeKind.Utc);
        var now = new DateTime(2026, 6, 30, 13, 50, 0, DateTimeKind.Utc);

        // Без оценки funding — прежнее поведение: close на дедлайне.
        bool close = CarryTradeClosePnlLogic.ShouldCloseWhenArmed(
            armed, now, exitBeforeMinuteOfHour: 50, tradingPnl: -100m, tradingPnlKnown: true, out string reason);

        Assert.True(close);
        Assert.Contains(":50", reason);
    }

    [Fact]
    public void ShouldCloseWhenArmed_Deadline_DefersWhenCloseLossExceedsFundingLoss()
    {
        var armed = new DateTime(2026, 6, 30, 13, 0, 0, DateTimeKind.Utc);
        var now = new DateTime(2026, 6, 30, 13, 50, 0, DateTimeKind.Utc);

        bool close = CarryTradeClosePnlLogic.ShouldCloseWhenArmed(
            armed, now, 50,
            tradingPnl: -1.0m, tradingPnlKnown: true,
            expectedNextFundingNet: -0.2m, nextFundingKnown: true,
            deadlineDeferUntilUtc: DateTime.MinValue,
            out string reason,
            out bool deferred);

        Assert.False(close);
        Assert.True(deferred);
        Assert.Contains("defer", reason);
    }

    [Fact]
    public void ShouldCloseWhenArmed_Deadline_ClosesWhenCloseLossLessOrEqualFundingLoss()
    {
        var armed = new DateTime(2026, 6, 30, 13, 0, 0, DateTimeKind.Utc);
        var now = new DateTime(2026, 6, 30, 13, 50, 0, DateTimeKind.Utc);

        bool close = CarryTradeClosePnlLogic.ShouldCloseWhenArmed(
            armed, now, 50,
            tradingPnl: -0.1m, tradingPnlKnown: true,
            expectedNextFundingNet: -0.5m, nextFundingKnown: true,
            deadlineDeferUntilUtc: DateTime.MinValue,
            out string reason,
            out bool deferred);

        Assert.True(close);
        Assert.False(deferred);
        Assert.Contains("closeLoss", reason);
    }

    [Fact]
    public void ShouldCloseWhenArmed_Deadline_SuppressedUntilDeferUntil()
    {
        var armed = new DateTime(2026, 6, 30, 13, 0, 0, DateTimeKind.Utc);
        var now = new DateTime(2026, 6, 30, 13, 55, 0, DateTimeKind.Utc);
        var deferUntil = new DateTime(2026, 6, 30, 14, 50, 0, DateTimeKind.Utc);

        Assert.False(CarryTradeClosePnlLogic.ShouldCloseWhenArmed(
            armed, now, 50,
            tradingPnl: -1m, tradingPnlKnown: true,
            expectedNextFundingNet: -0.01m, nextFundingKnown: true,
            deadlineDeferUntilUtc: deferUntil,
            out _, out bool deferred));
        Assert.False(deferred);
    }

    [Fact]
    public void ArmedDeadlineHelpers_CloseAndFundingLoss()
    {
        Assert.Equal(1.5m, CarryTradeClosePnlLogic.CloseLossFromTradingPnl(-1.5m));
        Assert.Equal(0m, CarryTradeClosePnlLogic.CloseLossFromTradingPnl(0.2m));
        Assert.Equal(0.4m, CarryTradeClosePnlLogic.FundingLossFromExpectedNet(-0.4m));
        Assert.Equal(0m, CarryTradeClosePnlLogic.FundingLossFromExpectedNet(0.3m));
        Assert.True(CarryTradeClosePnlLogic.ShouldDeferArmedDeadlineForFunding(1m, 0.2m));
        Assert.False(CarryTradeClosePnlLogic.ShouldDeferArmedDeadlineForFunding(0.1m, 0.5m));
        Assert.False(CarryTradeClosePnlLogic.ShouldDeferArmedDeadlineForFunding(1m, 0m));
        Assert.False(CarryTradeClosePnlLogic.ShouldDeferArmedDeadlineForFunding(0.5m, 0m));
        Assert.Equal(
            new DateTime(2026, 6, 30, 14, 50, 0, DateTimeKind.Utc),
            CarryTradeClosePnlLogic.GetNextArmedDeadlineUtc(
                new DateTime(2026, 6, 30, 13, 50, 0, DateTimeKind.Utc), 50));
    }

    [Fact]
    public void ShouldCloseWhenArmed_Deadline_ClosesWhenFundLossZero_NoInfiniteDefer()
    {
        var armed = new DateTime(2026, 6, 30, 13, 0, 0, DateTimeKind.Utc);
        var now = new DateTime(2026, 6, 30, 13, 50, 0, DateTimeKind.Utc);

        bool close = CarryTradeClosePnlLogic.ShouldCloseWhenArmed(
            armed, now, 50,
            tradingPnl: -0.2393m, tradingPnlKnown: true,
            expectedNextFundingNet: 0m, nextFundingKnown: true,
            deadlineDeferUntilUtc: DateTime.MinValue,
            out string reason,
            out bool deferred);

        Assert.True(close);
        Assert.False(deferred);
        Assert.Contains("fundLoss=0", reason);
    }

    [Fact]
    public void ShouldCloseWhenArmed_Deadline_ClosesWhenExpectedFundingPositive()
    {
        var armed = new DateTime(2026, 6, 30, 13, 0, 0, DateTimeKind.Utc);
        var now = new DateTime(2026, 6, 30, 13, 50, 0, DateTimeKind.Utc);

        bool close = CarryTradeClosePnlLogic.ShouldCloseWhenArmed(
            armed, now, 50,
            tradingPnl: -1m, tradingPnlKnown: true,
            expectedNextFundingNet: 0.05m, nextFundingKnown: true,
            deadlineDeferUntilUtc: DateTime.MinValue,
            out _,
            out bool deferred);

        Assert.True(close);
        Assert.False(deferred);
    }

    [Fact]
    public void TryResolveExitPrices_FallbackCenterAndEntryWhenBookEmpty()
    {
        bool ok = CarryTradeClosePnlLogic.TryResolveExitPrices(
            bidLong: 0m,
            askShort: 0m,
            bidShort: 0m,
            centerLong: 0.04m,
            centerShort: 0m,
            entryLong: 0.041m,
            entryShort: 0.042m,
            out decimal exitLong,
            out decimal exitShort,
            out bool usedFallback,
            out string kind);

        Assert.True(ok);
        Assert.Equal(0.04m, exitLong);
        Assert.Equal(0.042m, exitShort);
        Assert.True(usedFallback);
        Assert.Contains("long=center", kind);
        Assert.Contains("short=entry", kind);
    }

    [Fact]
    public void TryResolveFundingMarkPrices_UsesEntryWhenAskBidMissing()
    {
        bool ok = CarryTradeClosePnlLogic.TryResolveFundingMarkPrices(
            askLong: 0m,
            bidShort: 0m,
            centerLong: 0m,
            centerShort: 0m,
            entryLong: 1.1m,
            entryShort: 1.2m,
            out decimal markLong,
            out decimal markShort,
            out string kind);

        Assert.True(ok);
        Assert.Equal(1.1m, markLong);
        Assert.Equal(1.2m, markShort);
        Assert.Contains("entry", kind);
    }

    [Fact]
    public void ShouldCloseWhenArmed_ClosesAtDeadline_EvenWhenTradingPnlUnknown()
    {
        var armed = new DateTime(2026, 7, 1, 21, 0, 0, DateTimeKind.Utc);
        var now = new DateTime(2026, 7, 1, 21, 50, 0, DateTimeKind.Utc);

        bool close = CarryTradeClosePnlLogic.ShouldCloseWhenArmed(
            armed, now, exitBeforeMinuteOfHour: 50, tradingPnl: 0m, tradingPnlKnown: false, out string reason);

        Assert.True(close);
        Assert.Contains("нет оценки", reason);
    }

    [Fact]
    public void TryResolveExitPrices_UsesBidShortWhenAskShortZero()
    {
        bool ok = CarryTradeClosePnlLogic.TryResolveExitPrices(
            bidLong: 0.1284m,
            askShort: 0m,
            bidShort: 0.1282m,
            out decimal exitLong,
            out decimal exitShort,
            out bool usedFallback);

        Assert.True(ok);
        Assert.Equal(0.1284m, exitLong);
        Assert.Equal(0.1282m, exitShort);
        Assert.True(usedFallback);
    }

    [Fact]
    public void ShouldForceCloseArmedPriceUnknown_AfterTimeout()
    {
        var since = new DateTime(2026, 7, 1, 21, 32, 0, DateTimeKind.Utc);
        var now = since.AddMinutes(5);

        Assert.False(CarryTradeClosePnlLogic.ShouldForceCloseArmedPriceUnknown(
            since, now, timeoutMinutes: 5, out _));

        now = since.AddMinutes(5).AddSeconds(1);
        Assert.True(CarryTradeClosePnlLogic.ShouldForceCloseArmedPriceUnknown(
            since, now, timeoutMinutes: 5, out string reason));
        Assert.Contains("armed timeout — force close", reason);
        Assert.Contains("5", reason);
    }

    [Fact]
    public void ShouldForceCloseHoldPriceUnknown_AfterTimeout()
    {
        var since = new DateTime(2026, 7, 25, 16, 0, 0, DateTimeKind.Utc);
        Assert.False(CarryTradeClosePnlLogic.ShouldForceCloseHoldPriceUnknown(
            since, since.AddMinutes(60), timeoutMinutes: 60, out _));
        Assert.True(CarryTradeClosePnlLogic.ShouldForceCloseHoldPriceUnknown(
            since, since.AddMinutes(60).AddSeconds(1), timeoutMinutes: 60, out string reason));
        Assert.Contains("dead book", reason);
        Assert.Equal(
            CarryTradeTradeHistoryArchiveLogic.ExitKindForcePriceUnknown,
            CarryTradeTradeHistoryArchiveLogic.ClassifyExitKind(reason, tradingExitArmed: false, fundingSettlementCount: 3));
    }

    [Fact]
    public void ShouldForceCloseMaxHoldHours_FromEntry()
    {
        var entry = new DateTime(2026, 7, 25, 19, 55, 0, DateTimeKind.Utc);
        Assert.False(CarryTradeClosePnlLogic.ShouldForceCloseMaxHoldHours(
            entry, entry.AddHours(24).AddSeconds(-1), maxHoldHours: 24, out _));
        Assert.True(CarryTradeClosePnlLogic.ShouldForceCloseMaxHoldHours(
            entry, entry.AddHours(24), maxHoldHours: 24, out string reason));
        Assert.Contains("Max Hold", reason);
        Assert.False(CarryTradeClosePnlLogic.ShouldForceCloseMaxHoldHours(
            entry, entry.AddHours(100), maxHoldHours: 0, out _));
        Assert.Equal(
            CarryTradeTradeHistoryArchiveLogic.ExitKindMaxHold,
            CarryTradeTradeHistoryArchiveLogic.ClassifyExitKind(reason, tradingExitArmed: false, fundingSettlementCount: 5));
    }

    [Fact]
    public void ShouldLogArmedStuck_AfterFiveMinutes_Throttled()
    {
        var since = new DateTime(2026, 7, 1, 21, 32, 0, DateTimeKind.Utc);
        var now = since.AddMinutes(6);
        var lastLog = since.AddMinutes(5).AddSeconds(30);

        Assert.True(CarryTradeClosePnlLogic.ShouldLogArmedStuck(since, now, stuckAfterMinutes: 5, lastLoggedUtc: DateTime.MinValue));
        Assert.False(CarryTradeClosePnlLogic.ShouldLogArmedStuck(since, now, stuckAfterMinutes: 5, lastLoggedUtc: lastLog));
    }

    [Fact]
    public void SignalCycleCompletionLogic_DoesNotBlock_WhenUnownedOnly()
    {
        Assert.False(SignalCycleCompletionLogic.ShouldBlockCycleCompletion(hasOwnedOpenCarryLegs: false));
    }

    [Fact]
    public void SignalCycleCompletionLogic_Blocks_WhenOwnedLegsRemain()
    {
        Assert.True(SignalCycleCompletionLogic.ShouldBlockCycleCompletion(hasOwnedOpenCarryLegs: true));
    }

    [Fact]
    public void SignalCycleCompletionLogic_AutoOnlyClose_WhenUnownedAndRegimeOn()
    {
        Assert.True(SignalCycleCompletionLogic.ShouldAutoActivateOnlyClose(
            hasUnownedCarryLegs: true,
            CarryTradeRegimeLogic.On));
        Assert.False(SignalCycleCompletionLogic.ShouldAutoActivateOnlyClose(
            hasUnownedCarryLegs: false,
            CarryTradeRegimeLogic.On));
        Assert.False(SignalCycleCompletionLogic.ShouldAutoActivateOnlyClose(
            hasUnownedCarryLegs: true,
            CarryTradeRegimeLogic.OnlyClose));
        Assert.False(SignalCycleCompletionLogic.ShouldAutoActivateOnlyClose(
            hasUnownedCarryLegs: true,
            CarryTradeRegimeLogic.Off));
    }

    [Fact]
    public void CarryTradeRegimeLogic_OnlyClose_MonitoringWithoutOpens()
    {
        Assert.True(CarryTradeRegimeLogic.IsMonitoringActive(CarryTradeRegimeLogic.OnlyClose));
        Assert.True(CarryTradeRegimeLogic.IsOnlyClose(CarryTradeRegimeLogic.OnlyClose));
        Assert.False(CarryTradeRegimeLogic.CanOpenPositions(CarryTradeRegimeLogic.OnlyClose));
    }

    [Fact]
    public void CarryTradeRegimeLogic_On_AllowsMonitoringAndOpens()
    {
        Assert.True(CarryTradeRegimeLogic.IsMonitoringActive(CarryTradeRegimeLogic.On));
        Assert.False(CarryTradeRegimeLogic.IsOnlyClose(CarryTradeRegimeLogic.On));
        Assert.True(CarryTradeRegimeLogic.CanOpenPositions(CarryTradeRegimeLogic.On));
    }

    [Fact]
    public void CarryTradeRegimeLogic_Off_DisablesAll()
    {
        Assert.False(CarryTradeRegimeLogic.IsMonitoringActive(CarryTradeRegimeLogic.Off));
        Assert.False(CarryTradeRegimeLogic.CanOpenPositions(CarryTradeRegimeLogic.Off));
    }

    [Fact]
    public void CarryTradeScreenerRefreshPolicy_SafeModeWithOpenLegs()
    {
        Assert.Equal(
            CarryTradeScreenerRefreshPolicy.RefreshMode.SafeWithOpenLegs,
            CarryTradeScreenerRefreshPolicy.GetRefreshMode(hasOpenCarryLegs: true));
        Assert.Equal(
            CarryTradeScreenerRefreshPolicy.RefreshMode.Full,
            CarryTradeScreenerRefreshPolicy.GetRefreshMode(hasOpenCarryLegs: false));
        Assert.True(CarryTradeScreenerRefreshPolicy.UsesAddOnlyTabReload(
            CarryTradeScreenerRefreshPolicy.RefreshMode.SafeWithOpenLegs));
        Assert.False(CarryTradeScreenerRefreshPolicy.ShouldClearSessionExclusions(
            CarryTradeScreenerRefreshPolicy.RefreshMode.SafeWithOpenLegs));
        Assert.True(CarryTradeScreenerRefreshPolicy.CanRunScheduledRefresh(hasOpenCarryLegs: true));
        Assert.True(CarryTradeScreenerRefreshPolicy.TryCanRunScheduledRefresh(true, out string reason));
        Assert.Contains("safe mode", reason);
    }

    [Fact]
    public void CarryTradeScreenerRefreshPolicy_BlocksWhenOpenLegs_LegacyName()
    {
        Assert.True(CarryTradeScreenerRefreshPolicy.CanRunScheduledRefresh(hasOpenCarryLegs: true));
        Assert.True(CarryTradeScreenerRefreshPolicy.CanRunScheduledRefresh(hasOpenCarryLegs: false));
        Assert.True(CarryTradeScreenerRefreshPolicy.TryCanRunScheduledRefresh(true, out string reason));
        Assert.Contains("safe mode", reason);
        Assert.True(CarryTradeScreenerRefreshPolicy.TryCanRunScheduledRefresh(false, out reason));
        Assert.Equal(string.Empty, reason);
    }

    [Fact]
    public void CarryTradeJournalLegTabPolicy_MatchesPairCoin_FromComment()
    {
        const string comment = "HOT_20260704_120000000_1";

        Assert.True(CarryTradeJournalLegTabPolicy.TryParsePairCoin(comment, out string coin));
        Assert.Equal("HOT", coin);
        Assert.True(CarryTradeJournalLegTabPolicy.MatchesPairCoin("HOT", comment));
        Assert.True(CarryTradeJournalLegTabPolicy.MatchesPairCoin("hot", comment));
        Assert.False(CarryTradeJournalLegTabPolicy.MatchesPairCoin("GLM", comment));
    }

    [Fact]
    public void CarryTradeJournalLegTabPolicy_FormatLegBinding()
    {
        string binding = CarryTradeJournalLegTabPolicy.FormatLegBinding("MIRA_20260704_120000000_2", 450);
        Assert.Equal("MIRA#450", binding);
    }

    [Fact]
    public void CarryTradeJournalLegTabPolicy_MatchesPairLeg_ByCommentAndNumbers()
    {
        var pair = new CarryTradePair
        {
            UniqueComment = "HOT_20260704_abc",
            PosLong = 430,
            PosShort = 431
        };

        Assert.True(CarryTradeJournalLegTabPolicy.MatchesPairLeg("HOT_20260704_abc", 999, pair));
        Assert.True(CarryTradeJournalLegTabPolicy.MatchesPairLeg("OTHER_x_y", 430, pair));
        Assert.False(CarryTradeJournalLegTabPolicy.MatchesPairLeg("GLM_x_y", 100, pair));
        Assert.False(CarryTradeJournalLegTabPolicy.MatchesPairLeg("HOT_20260704_abc", 100, null));
    }

    [Fact]
    public void CarryTradeJournalLegTabPolicy_MatchesPairLeg_SkipsCoinWhenUniqueCommentSet()
    {
        var pair = new CarryTradePair
        {
            SecurityName = "GWEI",
            UniqueComment = "GWEI_20260716_215506569_414",
            PosLong = 10,
            PosShort = 11
        };

        Assert.True(CarryTradeJournalLegTabPolicy.MatchesPairLeg(
            "GWEI_20260716_215506569_414", 999, pair));
        Assert.True(CarryTradeJournalLegTabPolicy.MatchesPairLeg("OTHER_x_y", 10, pair));
        Assert.False(CarryTradeJournalLegTabPolicy.MatchesPairLeg(
            "GWEI_20260708_old", 999, pair));

        var unbound = new CarryTradePair
        {
            SecurityName = "GWEI",
            UniqueComment = string.Empty
        };
        Assert.True(CarryTradeJournalLegTabPolicy.MatchesPairLeg(
            "GWEI_20260708_old", 999, unbound));
    }

    [Fact]
    public void CarryTradeJournalLegTabPolicy_IsCarryTradeOpenComment()
    {
        Assert.True(CarryTradeJournalLegTabPolicy.IsCarryTradeOpenComment("HOT_20260704_abc"));
        Assert.False(CarryTradeJournalLegTabPolicy.IsCarryTradeOpenComment("Manual"));
        Assert.False(CarryTradeJournalLegTabPolicy.IsCarryTradeOpenComment(null));
    }

    [Fact]
    public void OpenPositionConnectionPolicy_ArmedPair_RequiresLegPreservation()
    {
        var pair = new CarryTradePair { TradingExitArmed = true };

        Assert.True(OpenPositionConnectionPolicy.RequiresLegPreservationForConnection(pair));
    }

    [Fact]
    public void ShouldCloseWhenArmed_ArmedAfterDeadline_ClosesWhenFundingUnknown()
    {
        var armed = new DateTime(2026, 6, 30, 13, 52, 0, DateTimeKind.Utc);

        bool close = CarryTradeClosePnlLogic.ShouldCloseWhenArmed(
            armed, armed, exitBeforeMinuteOfHour: 50, tradingPnl: -100m, tradingPnlKnown: true, out string reason);

        Assert.True(close);
        Assert.Contains("нет оценки", reason);
    }

    [Fact]
    public void ShouldCloseWhenArmed_PositiveTradingAtDeadline_PrefersArmedProfit()
    {
        var armed = new DateTime(2026, 6, 30, 13, 0, 0, DateTimeKind.Utc);
        var now = new DateTime(2026, 6, 30, 13, 50, 0, DateTimeKind.Utc);

        bool close = CarryTradeClosePnlLogic.ShouldCloseWhenArmed(
            armed, now, 50, tradingPnl: 0.5m, tradingPnlKnown: true, out string reason);

        Assert.True(close);
        Assert.Contains("PNL_trading", reason);
    }

    [Fact]
    public void ShouldCloseWhenArmed_FallbackEntry_BlocksArmedProfit_AllowsDeadline()
    {
        Assert.True(CarryTradeClosePnlLogic.IsEntryOrCenterFallback("short=entry"));
        Assert.True(CarryTradeClosePnlLogic.IsEntryOrCenterFallback("long=center,short=entry"));
        Assert.False(CarryTradeClosePnlLogic.IsEntryOrCenterFallback("short=bid"));
        Assert.False(CarryTradeClosePnlLogic.IsEntryOrCenterFallback(string.Empty));

        var armed = new DateTime(2026, 7, 17, 0, 5, 0, DateTimeKind.Utc);
        var beforeDeadline = new DateTime(2026, 7, 17, 0, 37, 0, DateTimeKind.Utc);
        var atDeadline = new DateTime(2026, 7, 17, 0, 50, 0, DateTimeKind.Utc);

        Assert.False(CarryTradeClosePnlLogic.ShouldCloseWhenArmed(
            armed, beforeDeadline, 50,
            tradingPnl: 0.007m, tradingPnlKnown: true,
            expectedNextFundingNet: 0m, nextFundingKnown: true,
            deadlineDeferUntilUtc: DateTime.MinValue,
            allowArmedProfitClose: false,
            out _,
            out _));

        bool closeAtDeadline = CarryTradeClosePnlLogic.ShouldCloseWhenArmed(
            armed, atDeadline, 50,
            tradingPnl: 0.007m, tradingPnlKnown: true,
            expectedNextFundingNet: 0m, nextFundingKnown: true,
            deadlineDeferUntilUtc: DateTime.MinValue,
            allowArmedProfitClose: false,
            out string deadlineReason,
            out _);
        Assert.True(closeAtDeadline);
        Assert.DoesNotContain("PNL_trading", deadlineReason);
    }

    [Fact]
    public void IsArmedExitDeadlineReached_AtOrAfterTargetMinute()
    {
        var before = new DateTime(2026, 6, 30, 13, 49, 59, DateTimeKind.Utc);
        var at = new DateTime(2026, 6, 30, 13, 50, 0, DateTimeKind.Utc);

        Assert.False(CarryTradeClosePnlLogic.IsArmedExitDeadlineReached(before, 50));
        Assert.True(CarryTradeClosePnlLogic.IsArmedExitDeadlineReached(at, 50));
    }

    [Fact]
    public void GetNextFundingUtcAfterSettlement_AdvancesBeyondSettledHour()
    {
        var settled = new DateTime(2026, 6, 30, 12, 0, 0, DateTimeKind.Utc);
        var longNext = new DateTime(2026, 6, 30, 16, 0, 0, DateTimeKind.Utc);
        var shortNext = new DateTime(2026, 6, 30, 20, 0, 0, DateTimeKind.Utc);

        DateTime next = CarryTradeClosePnlLogic.GetNextFundingUtcAfterSettlement(settled, longNext, shortNext);

        Assert.Equal(new DateTime(2026, 6, 30, 16, 0, 0, DateTimeKind.Utc), next);
    }

    [Fact]
    public void ResolveNextTargetFundingAfterHold_UsesRefreshedTimesWhenPairStillShowsSettledHour()
    {
        var settled = new DateTime(2026, 7, 9, 19, 0, 0, DateTimeKind.Utc);
        var stalePairTimes = settled;
        var refreshedTabTimes = new DateTime(2026, 7, 9, 20, 0, 0, DateTimeKind.Utc);

        DateTime next = CarryTradeClosePnlLogic.ResolveNextTargetFundingAfterHold(
            settled,
            stalePairTimes,
            stalePairTimes,
            refreshedTabTimes,
            refreshedTabTimes);

        Assert.Equal(refreshedTabTimes, next);
    }

    [Fact]
    public void ResolveNextTargetFundingAfterHold_FallsBackToHourlyWhenAllTimesStale()
    {
        var settled = new DateTime(2026, 7, 9, 19, 0, 0, DateTimeKind.Utc);

        DateTime next = CarryTradeClosePnlLogic.ResolveNextTargetFundingAfterHold(
            settled,
            settled,
            settled);

        Assert.Equal(settled.AddHours(1), next);
    }

    [Fact]
    public void ShouldResyncStuckTargetFundingUtc_TrueAfterGraceWhenTargetNotAdvanced()
    {
        var target = new DateTime(2026, 7, 9, 19, 0, 0, DateTimeKind.Utc);
        var now = target.AddMinutes(6);

        Assert.True(CarryTradeClosePnlLogic.ShouldResyncStuckTargetFundingUtc(now, target, target));
    }

    [Fact]
    public void ShouldResyncStuckTargetFundingUtc_FalseBeforeGraceAndWhenGateStillPending()
    {
        var target = new DateTime(2026, 7, 9, 19, 0, 0, DateTimeKind.Utc);
        var nowInsideGrace = target.AddMinutes(3);
        var nowBeforeTarget = target.AddMinutes(-1);

        Assert.False(CarryTradeClosePnlLogic.ShouldResyncStuckTargetFundingUtc(nowInsideGrace, target, target));
        Assert.False(CarryTradeClosePnlLogic.ShouldResyncStuckTargetFundingUtc(
            nowInsideGrace,
            target,
            target.AddHours(-1)));
        Assert.False(CarryTradeClosePnlLogic.ShouldResyncStuckTargetFundingUtc(
            nowBeforeTarget,
            target,
            DateTime.MinValue));
    }

    [Fact]
    public void ResolveStuckTargetFundingUtc_AdvancesFromRefreshedCacheTimes()
    {
        var stuck = new DateTime(2026, 7, 9, 19, 0, 0, DateTimeKind.Utc);
        var refreshed = new DateTime(2026, 7, 9, 20, 0, 0, DateTimeKind.Utc);

        DateTime next = CarryTradeClosePnlLogic.ResolveStuckTargetFundingUtc(
            stuck,
            stuck,
            stuck,
            refreshed,
            refreshed);

        Assert.Equal(refreshed, next);
        Assert.True(CarryTradeClosePnlLogic.IsSettlementReadyForFundingGate(
            refreshed.AddMinutes(1),
            next,
            stuck));
    }

    [Fact]
    public void SettledFundingRateResolver_UsesPreviousValueWhenTimeMatches()
    {
        var settled = new DateTime(2026, 6, 30, 4, 0, 0, DateTimeKind.Utc);

        bool ok = CarryTradeSettledFundingRateResolver.TryResolveRateFraction(
            tabCurrentValuePercent: -0.5000m,
            tabPreviousValuePercent: -0.9953m,
            tabPreviousFundingTimeUtc: settled,
            tabNextFundingTimeUtc: settled.AddHours(8),
            cacheRateFraction: 0m,
            pairRateFraction: 0m,
            settled,
            out decimal rate);

        Assert.True(ok);
        Assert.Equal(-0.009953m, rate, 6);
    }

    [Fact]
    public void SettlementSnapshot_UsesEntryPricesForTradePnl()
    {
        var snapshot = CarryTradeSettlementSnapshotBuilder.Build(new CarryTradeSettlementSnapshotInput
        {
            Coin = "LAB",
            LongExchange = "BYBIT",
            ShortExchange = "OKX",
            Volume = 1m,
            EntryPriceLong = 14.80m,
            EntryPriceShort = 14.25m,
            FundingRateLong = -0.009953m,
            FundingRateShort = -0.006411m,
            AskLong = 14.851m,
            BidLong = 14.85m,
            AskShort = 14.259m,
            BidShort = 14.258m,
            CommissionLongFraction = 0.00055m,
            CommissionShortFraction = 0.00055m,
            IncludeShortLegFunding = true,
            PriorityText = "off",
            OpenTimeUtc = new DateTime(2026, 6, 30, 3, 58, 31, DateTimeKind.Utc),
            SettlementUtc = new DateTime(2026, 6, 30, 4, 0, 0, DateTimeKind.Utc),
            NextFundingUtc = new DateTime(2026, 6, 30, 8, 0, 0, DateTimeKind.Utc)
        });

        Assert.Equal(0.05m, snapshot.LongLeg.PricePnlUsdt, 2);
        Assert.Equal(-0.009m, snapshot.ShortLeg.PricePnlUsdt, 3);
        Assert.True(Math.Abs(snapshot.LongLeg.FundingUsdt - 0.1478m) < 0.01m);
    }

    [Fact]
    public void SettlementSnapshot_Format_ContainsSettlementHeader()
    {
        var snapshot = CarryTradeSettlementSnapshotBuilder.Build(new CarryTradeSettlementSnapshotInput
        {
            Coin = "LAB",
            LongExchange = "BYBIT",
            ShortExchange = "OKX",
            Volume = 1m,
            EntryPriceLong = 14.8m,
            EntryPriceShort = 14.25m,
            FundingRateLong = -0.01m,
            FundingRateShort = -0.006m,
            AskLong = 14.85m,
            BidLong = 14.84m,
            AskShort = 14.26m,
            BidShort = 14.25m,
            CommissionLongFraction = 0.001m,
            CommissionShortFraction = 0.001m,
            IncludeShortLegFunding = true,
            SettlementUtc = new DateTime(2026, 6, 30, 4, 0, 0, DateTimeKind.Utc)
        });

        string message = CarryTradeOpenSnapshotBuilder.FormatTelegramMessage(snapshot);
        Assert.Contains("отчёт после funding settlement", message);
        Assert.Contains("settlement:", message);
        Assert.Contains("Нереализованный PNL:", message);
        Assert.Contains("(позиция открыта)", message);
        Assert.Contains("PNL нереализ. (mark-to-market)", message);
        Assert.DoesNotContain("Итоговый PNL:", message);
    }

    [Fact]
    public void SettlementSummary_Format_SinglePosition_NoCoinDetails()
    {
        var snapshot = CarryTradeSettlementSnapshotBuilder.Build(new CarryTradeSettlementSnapshotInput
        {
            Coin = "GWEI",
            LongExchange = "BINANCE",
            ShortExchange = "BYBIT",
            Volume = 40m,
            EntryPriceLong = 1m,
            EntryPriceShort = 1m,
            FundingRateLong = -0.002m,
            FundingRateShort = 0.001m,
            AskLong = 1m,
            BidLong = 1m,
            AskShort = 1m,
            BidShort = 1m,
            CommissionLongFraction = 0.001m,
            CommissionShortFraction = 0.001m,
            IncludeShortLegFunding = true,
            SettlementUtc = new DateTime(2026, 7, 9, 8, 0, 0, DateTimeKind.Utc),
            NextFundingUtc = new DateTime(2026, 7, 9, 9, 0, 0, DateTimeKind.Utc)
        });
        snapshot.CurrentSettlementFundingLongUsdt = 0.09m;
        snapshot.CurrentSettlementFundingShortUsdt = 0m;
        snapshot.CurrentSettlementFundingNetUsdt = 0.09m;
        snapshot.AccumulatedFundingLongUsdt = 0.09m;
        snapshot.AccumulatedFundingShortUsdt = 0m;
        snapshot.AccumulatedFundingNetUsdt = 0.09m;
        snapshot.FundingSettlementCount = 1;

        var summary = CarryTradeSettlementSummaryBuilder.Build(new[] { snapshot });
        string message = CarryTradeOpenSnapshotBuilder.FormatSettlementSummaryMessage(summary);

        Assert.Contains("сводный отчёт после funding settlement", message);
        Assert.Contains("🟢 Текущий settlement (модель):", message);
        Assert.Contains("Накопленный funding (с открытия):", message);
        Assert.Contains("оценка по модели", message);
        Assert.Contains("Нереализованный PNL:", message);
        Assert.Contains("позиция открыта", message);
        Assert.DoesNotContain("GWEI/USDT", message);
        Assert.DoesNotContain("📈 Long:", message);
        Assert.DoesNotContain("📉 Short:", message);
    }

    [Fact]
    public void SettlementSummary_Build_AggregatesMultiplePositions()
    {
        var settledUtc = new DateTime(2026, 7, 9, 8, 0, 0, DateTimeKind.Utc);
        var first = CarryTradeSettlementSnapshotBuilder.Build(new CarryTradeSettlementSnapshotInput
        {
            Coin = "GWEI",
            LongExchange = "BINANCE",
            ShortExchange = "BYBIT",
            Volume = 10m,
            EntryPriceLong = 1m,
            EntryPriceShort = 1m,
            FundingRateLong = -0.002m,
            FundingRateShort = 0.001m,
            AskLong = 1m,
            BidLong = 1m,
            AskShort = 1m,
            BidShort = 1m,
            CommissionLongFraction = 0.001m,
            CommissionShortFraction = 0.001m,
            IncludeShortLegFunding = true,
            SettlementUtc = settledUtc,
            NextFundingUtc = new DateTime(2026, 7, 9, 9, 0, 0, DateTimeKind.Utc)
        });
        first.CurrentSettlementFundingNetUsdt = 0.05m;
        first.AccumulatedFundingNetUsdt = 0.20m;
        first.FundingSettlementCount = 3;

        var second = CarryTradeSettlementSnapshotBuilder.Build(new CarryTradeSettlementSnapshotInput
        {
            Coin = "SLX",
            LongExchange = "OKX",
            ShortExchange = "BINANCE",
            Volume = 20m,
            EntryPriceLong = 1m,
            EntryPriceShort = 1m,
            FundingRateLong = -0.002m,
            FundingRateShort = 0.001m,
            AskLong = 1m,
            BidLong = 1m,
            AskShort = 1m,
            BidShort = 1m,
            CommissionLongFraction = 0.001m,
            CommissionShortFraction = 0.001m,
            IncludeShortLegFunding = true,
            SettlementUtc = settledUtc,
            NextFundingUtc = new DateTime(2026, 7, 9, 10, 0, 0, DateTimeKind.Utc)
        });
        second.CurrentSettlementFundingNetUsdt = 0.04m;
        second.AccumulatedFundingNetUsdt = 0.15m;
        second.FundingSettlementCount = 2;

        var summary = CarryTradeSettlementSummaryBuilder.Build(new[] { first, second });

        Assert.Equal(2, summary.PositionCount);
        Assert.Equal(0.09m, summary.CurrentSettlementFundingNetUsdt, 2);
        Assert.Equal(0.35m, summary.AccumulatedFundingNetUsdt, 2);
        Assert.Equal(new DateTime(2026, 7, 9, 9, 0, 0, DateTimeKind.Utc), summary.NextFundingUtc);
        Assert.Contains("2 поз.", CarryTradeOpenSnapshotBuilder.FormatSettlementSummaryMessage(summary));
    }

    [Fact]
    public void SettlementSnapshot_GweiLikeReport_TradePnlMatchesMarkToMarket()
    {
        // Воспроизводит GWEI/USDT post-settlement: vol 170, long ~flat, short −0.69 из-за спреда бирж.
        var snapshot = CarryTradeSettlementSnapshotBuilder.Build(new CarryTradeSettlementSnapshotInput
        {
            Coin = "GWEI",
            LongExchange = "BYBIT",
            ShortExchange = "BITGET",
            Volume = 170m,
            EntryPriceLong = 0.11771m,
            EntryPriceShort = 0.11044m,
            FundingRateLong = -0.006788m,
            FundingRateShort = -0.004085m,
            AskLong = 0.11796m,
            BidLong = 0.11777m,
            AskShort = 0.11438m,
            BidShort = 0.11416m,
            CommissionLongFraction = 0.00055m,
            CommissionShortFraction = 0.00055m,
            IncludeShortLegFunding = false,
            PriorityText = "off",
            OpenTimeUtc = new DateTime(2026, 7, 7, 12, 55, 2, DateTimeKind.Utc),
            SettlementUtc = new DateTime(2026, 7, 7, 14, 0, 0, DateTimeKind.Utc),
            NextFundingUtc = new DateTime(2026, 7, 7, 15, 0, 0, DateTimeKind.Utc)
        });

        Assert.Equal(0.01m, snapshot.LongLeg.PricePnlUsdt, 2);
        Assert.Equal(-0.67m, snapshot.ShortLeg.PricePnlUsdt, 2);
        Assert.Equal(-0.01m, snapshot.LongLeg.TradePnlUsdt, 2);
        Assert.Equal(-0.69m, snapshot.ShortLeg.TradePnlUsdt, 2);
        Assert.Equal(0.14m, snapshot.LongLeg.FundingUsdt, 2);
        Assert.Equal(0m, snapshot.ShortLeg.FundingUsdt, 2);
        Assert.Equal(-0.57m, snapshot.TotalPnlUsdt, 2);
    }

    [Fact]
    public void PollTickPolicy_DeferJournalHeavySteps_DuringScreenerRefresh()
    {
        Assert.True(CarryTradePollTickPolicy.ShouldDeferJournalHeavySteps(screenerRefreshInProgress: true));
        Assert.False(CarryTradePollTickPolicy.ShouldDeferJournalHeavySteps(screenerRefreshInProgress: false));
    }

    [Fact]
    public void PollTickPolicy_SkipsOverlappingTick_WhenLockNotTaken()
    {
        Assert.True(CarryTradePollTickPolicy.ShouldSkipOverlappingTick(lockTaken: false));
        Assert.False(CarryTradePollTickPolicy.ShouldSkipOverlappingTick(lockTaken: true));
    }

    [Fact]
    public void PollTickPolicy_TouchesWorkUtc_OnlyWhenPollCompleted()
    {
        Assert.True(CarryTradePollTickPolicy.ShouldTouchPollWorkUtc(monitoringActive: true, disposed: false, pollWorkCompleted: true));
        Assert.False(CarryTradePollTickPolicy.ShouldTouchPollWorkUtc(monitoringActive: true, disposed: false, pollWorkCompleted: false));
        Assert.False(CarryTradePollTickPolicy.ShouldTouchPollWorkUtc(monitoringActive: false, disposed: false, pollWorkCompleted: true));
        Assert.False(CarryTradePollTickPolicy.ShouldTouchPollWorkUtc(monitoringActive: true, disposed: true, pollWorkCompleted: true));
    }

    [Fact]
    public void PollTickPolicy_AbandonStuckPoll_ClearsRunningSlot()
    {
        int generation = 3;
        int running = 1;
        int newGen = CarryTradePollTickPolicy.AbandonStuckPollSlot(ref generation, ref running);
        Assert.Equal(4, newGen);
        Assert.Equal(4, generation);
        Assert.Equal(0, running);
    }

    [Fact]
    public void PollTickPolicy_ShouldAbandonStuckPoll_RespectsThresholdAndThrottle()
    {
        var lastWork = new DateTime(2026, 7, 15, 5, 39, 0, DateTimeKind.Utc);
        var now = lastWork.AddMinutes(4);
        Assert.True(CarryTradePollTickPolicy.ShouldAbandonStuckPoll(
            lastWork, now, TimeSpan.FromMinutes(3), DateTime.MinValue, monitoringActive: true, disposed: false));
        Assert.False(CarryTradePollTickPolicy.ShouldAbandonStuckPoll(
            lastWork, now, TimeSpan.FromMinutes(3), now.AddMinutes(-1), monitoringActive: true, disposed: false));
        Assert.False(CarryTradePollTickPolicy.ShouldAbandonStuckPoll(
            lastWork, lastWork.AddMinutes(1), TimeSpan.FromMinutes(3), DateTime.MinValue, monitoringActive: true, disposed: false));
    }

    [Fact]
    public void PollTickPolicy_ShouldAbortPollWork_OnStaleGenerationOrHardTimeout()
    {
        var started = new DateTime(2026, 7, 15, 5, 41, 0, DateTimeKind.Utc);
        Assert.True(CarryTradePollTickPolicy.ShouldAbortPollWork(
            workerGeneration: 1, currentGeneration: 2, started, started.AddSeconds(10), TimeSpan.FromMinutes(2)));
        Assert.False(CarryTradePollTickPolicy.ShouldAbortPollWork(
            workerGeneration: 2, currentGeneration: 2, started, started.AddSeconds(30), TimeSpan.FromMinutes(2)));
        Assert.True(CarryTradePollTickPolicy.ShouldAbortPollWork(
            workerGeneration: 2, currentGeneration: 2, started, started.AddMinutes(2), TimeSpan.FromMinutes(2)));
    }

    [Fact]
    public void PollTickPolicy_ReleaseSlot_OnlyIfGenerationCurrent()
    {
        int running = 1;
        CarryTradePollTickPolicy.ReleasePollSlotIfCurrent(ref running, workerGeneration: 1, currentGeneration: 2);
        Assert.Equal(1, running);
        CarryTradePollTickPolicy.ReleasePollSlotIfCurrent(ref running, workerGeneration: 2, currentGeneration: 2);
        Assert.Equal(0, running);
    }

    [Fact]
    public void PollTickPolicy_FormatAbandonLog_ContainsGeneration()
    {
        string log = CarryTradePollTickPolicy.FormatPollAbandonLog(12.5, "heartbeat", 7);
        Assert.Contains("abandon gen=7", log);
        Assert.Contains("12", log);
    }

    [Fact]
    public void LimitCloseLogic_CalculatesSellBelowBid_AndBuyAboveAsk()
    {
        Assert.True(CarryTradeLimitCloseLogic.TryCalculateCloseLimitPrice(
            isLongPosition: true, bestBid: 100m, bestAsk: 101m, closeSlippagePercent: 0.05m,
            priceStep: 0.01m, priceDecimals: 2, out decimal sellPx));
        Assert.Equal(99.95m, sellPx);

        Assert.True(CarryTradeLimitCloseLogic.TryCalculateCloseLimitPrice(
            isLongPosition: false, bestBid: 100m, bestAsk: 101m, closeSlippagePercent: 0.05m,
            priceStep: 0.01m, priceDecimals: 2, out decimal buyPx));
        Assert.Equal(101.05m, buyPx);

        Assert.False(CarryTradeLimitCloseLogic.TryCalculateCloseLimitPrice(
            isLongPosition: true, bestBid: 0m, bestAsk: 101m, closeSlippagePercent: 0.05m,
            priceStep: 0.01m, priceDecimals: 2, out _));
    }

    [Fact]
    public void LimitCloseLogic_ShouldReprice_RespectsIntervalAndPriceMove()
    {
        var last = new DateTime(2026, 7, 15, 11, 0, 0, DateTimeKind.Utc);
        Assert.True(CarryTradeLimitCloseLogic.ShouldRepriceClose(
            hasActiveCloseOrder: false, activeOrderPrice: 0m, newLimitPrice: 100m, priceStep: 0.01m,
            lastRepriceUtc: last, nowUtc: last.AddSeconds(1), repriceInterval: TimeSpan.FromSeconds(3)));
        Assert.False(CarryTradeLimitCloseLogic.ShouldRepriceClose(
            hasActiveCloseOrder: true, activeOrderPrice: 100m, newLimitPrice: 100.01m, priceStep: 0.01m,
            lastRepriceUtc: last, nowUtc: last.AddSeconds(1), repriceInterval: TimeSpan.FromSeconds(3)));
        Assert.True(CarryTradeLimitCloseLogic.ShouldRepriceClose(
            hasActiveCloseOrder: true, activeOrderPrice: 100m, newLimitPrice: 100.02m, priceStep: 0.01m,
            lastRepriceUtc: last, nowUtc: last.AddSeconds(3), repriceInterval: TimeSpan.FromSeconds(3)));
        Assert.False(CarryTradeLimitCloseLogic.ShouldRepriceClose(
            hasActiveCloseOrder: true, activeOrderPrice: 100m, newLimitPrice: 100m, priceStep: 0.01m,
            lastRepriceUtc: last, nowUtc: last.AddSeconds(10), repriceInterval: TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public void LimitCloseLogic_MarketFallback_OnlyForceOrChaseTimeout()
    {
        Assert.False(CarryTradeLimitCloseLogic.ShouldUseMarketClose(forceClose: false, chaseTimedOut: false, allowMarketFallback: true));
        Assert.True(CarryTradeLimitCloseLogic.ShouldUseMarketClose(forceClose: true, chaseTimedOut: false, allowMarketFallback: true));
        Assert.True(CarryTradeLimitCloseLogic.ShouldUseMarketClose(forceClose: false, chaseTimedOut: true, allowMarketFallback: true));
        Assert.False(CarryTradeLimitCloseLogic.ShouldUseMarketClose(forceClose: false, chaseTimedOut: true, allowMarketFallback: false));
        Assert.True(CarryTradeLimitCloseLogic.IsChaseTimedOut(
            new DateTime(2026, 7, 15, 11, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 7, 15, 11, 1, 30, DateTimeKind.Utc),
            TimeSpan.FromSeconds(90)));
    }

    [Fact]
    public void TabCacheKey_SkipsNullOrEmptySecurityName()
    {
        Assert.False(CoinNameNormalizer.TryGetTabCacheKey(null, "USDT", out string nullKey));
        Assert.True(string.IsNullOrEmpty(nullKey));

        Assert.False(CoinNameNormalizer.TryGetTabCacheKey(string.Empty, "USDT", out string emptyKey));
        Assert.True(string.IsNullOrEmpty(emptyKey));

        Assert.True(CoinNameNormalizer.TryGetTabCacheKey("LABUSDT", "USDT", out string labKey));
        Assert.Equal("LAB", labKey);
    }

    [Fact]
    public void PairCoinGuard_RejectsNullOrBlankSecurityName()
    {
        Assert.False(CarryTradePairCoinGuard.TryGetCoin(null, out _));
        Assert.False(CarryTradePairCoinGuard.TryGetCoin(new CarryTradePair { SecurityName = " " }, out _));
        Assert.True(CarryTradePairCoinGuard.TryGetCoin(new CarryTradePair { SecurityName = " LAB " }, out string coin));
        Assert.Equal("LAB", coin);
    }

    [Fact]
    public void ExchangeWarmPriority_BinanceConnectsBeforeBybit()
    {
        Assert.True(
            CarryTradeExchangeWarmPriority.GetConnectPriority("binance") <
            CarryTradeExchangeWarmPriority.GetConnectPriority("bybit"));

        int[] order = CarryTradeExchangeWarmPriority.OrderLegIndices(
            legA: 3,
            legB: 0,
            exchangeIdForScreener: idx => idx == 0 ? "binance" : "bybit");
        Assert.Equal(new[] { 0, 3 }, order);
    }

    [Fact]
    public void ExchangeWarmPriority_FormatBurstSummary_GroupsMultipleLines()
    {
        string summary = CarryTradeExchangeWarmPriority.FormatBurstSummary(
            "💰 Funding pinned",
            new[] { "LAB@0", "GWEI@1", "SLX@2" });

        Assert.StartsWith("💰 Funding pinned (3):", summary);
        Assert.Contains("LAB@0", summary);
    }

    [Fact]
    public void OpenedLegVolumeMismatch_Rollback()
    {
        var status = CarryTradeOpeningConfirmLogic.Evaluate(
            longFound: true,
            longIsOpen: true,
            longOpenVolume: 90m,
            shortFound: true,
            shortIsOpen: true,
            shortOpenVolume: 99m,
            expectedAlignedVolume: 90m,
            out _);

        Assert.True(CarryTradeOpeningConfirmLogic.ShouldRollbackOnVolumeMismatch(status));
        Assert.False(CarryTradeOpeningConfirmLogic.ShouldRollbackOnVolumeMismatch(
            CarryTradeOpeningConfirmLogic.ConfirmStatus.Confirmed));
        Assert.False(CarryTradeOpeningConfirmLogic.ShouldRollbackOnVolumeMismatch(
            CarryTradeOpeningConfirmLogic.ConfirmStatus.Pending));
    }

    [Fact]
    public void OpeningConfirmLogic_VolumeMismatch_WhenBothLegsOpen()
    {
        var status = CarryTradeOpeningConfirmLogic.Evaluate(
            longFound: true,
            longIsOpen: true,
            longOpenVolume: 90m,
            shortFound: true,
            shortIsOpen: true,
            shortOpenVolume: 99m,
            expectedAlignedVolume: 90m,
            out string reason);

        Assert.Equal(CarryTradeOpeningConfirmLogic.ConfirmStatus.VolumeMismatch, status);
        Assert.Contains("90", reason);
        Assert.Contains("99", reason);
    }

    [Fact]
    public void OpeningConfirmLogic_Pending_WhenLegsStillOpening()
    {
        var status = CarryTradeOpeningConfirmLogic.Evaluate(
            longFound: true,
            longIsOpen: true,
            longOpenVolume: 90m,
            shortFound: true,
            shortIsOpen: false,
            shortOpenVolume: 0m,
            expectedAlignedVolume: 90m,
            out string reason);

        Assert.Equal(CarryTradeOpeningConfirmLogic.ConfirmStatus.Pending, status);
        Assert.Contains("State=Open", reason);
    }

    [Fact]
    public void OpeningConfirmLogic_FormatVolumeMismatchRollbackMessage()
    {
        string message = CarryTradeOpeningConfirmLogic.FormatVolumeMismatchRollbackMessage("HOT", 90m, 99m);
        Assert.Contains("HOT", message);
        Assert.Contains("long=90", message);
        Assert.Contains("short=99", message);
        Assert.Contains("откат", message);
    }

    [Fact]
    public void PartialFill_LongStillFilling_NoPrematureMismatchRollback()
    {
        var openStarted = new DateTime(2026, 7, 9, 7, 55, 6, DateTimeKind.Utc);
        var now = openStarted.AddSeconds(2);

        var status = CarryTradeOpeningConfirmLogic.Evaluate(
            longFound: true,
            longIsOpen: true,
            longOpenVolume: 70m,
            shortFound: true,
            shortIsOpen: true,
            shortOpenVolume: 110m,
            expectedAlignedVolume: 110m,
            out string reason,
            longHasActiveOpenOrder: true,
            shortHasActiveOpenOrder: false,
            openInProgressUtc: openStarted,
            nowUtc: now);

        Assert.Equal(CarryTradeOpeningConfirmLogic.ConfirmStatus.Pending, status);
        Assert.Contains("open-ордера", reason);
    }

    [Fact]
    public void PartialFill_GracePeriod_NoPrematureMismatchRollback()
    {
        var openStarted = new DateTime(2026, 7, 9, 7, 55, 6, DateTimeKind.Utc);
        var now = openStarted.AddSeconds(2);

        var status = CarryTradeOpeningConfirmLogic.Evaluate(
            longFound: true,
            longIsOpen: true,
            longOpenVolume: 70m,
            shortFound: true,
            shortIsOpen: true,
            shortOpenVolume: 110m,
            expectedAlignedVolume: 110m,
            out string reason,
            longHasActiveOpenOrder: false,
            shortHasActiveOpenOrder: false,
            openInProgressUtc: openStarted,
            nowUtc: now);

        Assert.Equal(CarryTradeOpeningConfirmLogic.ConfirmStatus.Pending, status);
        Assert.Contains("grace", reason);
    }

    [Fact]
    public void PartialFill_AfterGrace_StillMismatch()
    {
        var openStarted = new DateTime(2026, 7, 9, 7, 55, 6, DateTimeKind.Utc);
        var now = openStarted.Add(CarryTradeOpeningConfirmLogic.PartialFillGracePeriod).AddSeconds(1);

        var status = CarryTradeOpeningConfirmLogic.Evaluate(
            longFound: true,
            longIsOpen: true,
            longOpenVolume: 70m,
            shortFound: true,
            shortIsOpen: true,
            shortOpenVolume: 110m,
            expectedAlignedVolume: 110m,
            out _,
            longHasActiveOpenOrder: false,
            shortHasActiveOpenOrder: false,
            openInProgressUtc: openStarted,
            nowUtc: now);

        Assert.Equal(CarryTradeOpeningConfirmLogic.ConfirmStatus.VolumeMismatch, status);
    }

    [Fact]
    public void OpeningConfirmLogic_AnkrLikeMismatch_WithinGrace_DefersRollback()
    {
        var openStarted = new DateTime(2026, 7, 11, 15, 55, 11, DateTimeKind.Utc);
        var now = openStarted.AddSeconds(7);

        var status = CarryTradeOpeningConfirmLogic.Evaluate(
            longFound: true,
            longIsOpen: true,
            longOpenVolume: 5122m,
            shortFound: true,
            shortIsOpen: true,
            shortOpenVolume: 3356m,
            expectedAlignedVolume: 5122m,
            out string reason,
            longHasActiveOpenOrder: false,
            shortHasActiveOpenOrder: false,
            openInProgressUtc: openStarted,
            nowUtc: now,
            longEntryPrice: 0.003906m,
            shortEntryPrice: 0.003891m);

        Assert.Equal(CarryTradeOpeningConfirmLogic.ConfirmStatus.Pending, status);
        Assert.Contains("выравнивания объёма", reason);
    }

    [Fact]
    public void OpeningConfirmLogic_ExtremeMismatch_WithinGrace_ImmediateRollback()
    {
        // 1000XEC-like 3210 vs 166 (≥2x) — grace не применяется.
        var openStarted = new DateTime(2026, 7, 15, 3, 55, 10, DateTimeKind.Utc);
        var now = openStarted.AddSeconds(9);

        var status = CarryTradeOpeningConfirmLogic.Evaluate(
            longFound: true,
            longIsOpen: true,
            longOpenVolume: 3210m,
            shortFound: true,
            shortIsOpen: true,
            shortOpenVolume: 166m,
            expectedAlignedVolume: 3210m,
            out string reason,
            longHasActiveOpenOrder: false,
            shortHasActiveOpenOrder: false,
            openInProgressUtc: openStarted,
            nowUtc: now);

        Assert.Equal(CarryTradeOpeningConfirmLogic.ConfirmStatus.VolumeMismatch, status);
        Assert.True(CarryTradeOpeningRollbackLogic.IsExtremeOpenVolumeMismatch(3210m, 166m));
        Assert.Contains("контрактов", reason);
    }

    [Fact]
    public void BestPnlSettlementSlot_TakenAfterFirstFire()
    {
        var settlement = new DateTime(2026, 7, 15, 4, 0, 0, DateTimeKind.Utc);
        Assert.False(CarryTradeOpeningRollbackLogic.IsBestPnlSettlementSlotTaken(DateTime.MinValue, settlement));
        Assert.True(CarryTradeOpeningRollbackLogic.IsBestPnlSettlementSlotTaken(settlement, settlement));
        Assert.False(CarryTradeOpeningRollbackLogic.IsBestPnlSettlementSlotTaken(
            settlement,
            settlement.AddHours(1)));
    }

    [Fact]
    public void BestPnlSettlementSlotFull_RespectsMaxEntries()
    {
        var settlement = new DateTime(2026, 7, 15, 4, 0, 0, DateTimeKind.Utc);

        // maxEntries = 1 → как прежде: после 1 входа слот заполнен.
        Assert.False(CarryTradeOpeningRollbackLogic.IsBestPnlSettlementSlotFull(DateTime.MinValue, 0, settlement, 1));
        Assert.True(CarryTradeOpeningRollbackLogic.IsBestPnlSettlementSlotFull(settlement, 1, settlement, 1));

        // maxEntries = 3 → заполнен только при count >= 3.
        Assert.False(CarryTradeOpeningRollbackLogic.IsBestPnlSettlementSlotFull(settlement, 1, settlement, 3));
        Assert.False(CarryTradeOpeningRollbackLogic.IsBestPnlSettlementSlotFull(settlement, 2, settlement, 3));
        Assert.True(CarryTradeOpeningRollbackLogic.IsBestPnlSettlementSlotFull(settlement, 3, settlement, 3));

        // Другой settlement → счётчик неактуален, слот свободен независимо от count.
        Assert.False(CarryTradeOpeningRollbackLogic.IsBestPnlSettlementSlotFull(
            settlement, 5, settlement.AddHours(1), 3));

        // maxEntries <= 0 нормализуется к 1.
        Assert.True(CarryTradeOpeningRollbackLogic.IsBestPnlSettlementSlotFull(settlement, 1, settlement, 0));
    }

    [Fact]
    public void ExchangeLegBlock_DetectsBybitAgreementRequired()
    {
        Assert.True(CarryTradeExchangeLegBlockLogic.IsAgreementRequiredReject(
            "Code:110126. Message: You must sign the required agreement before trading this contract."));
        Assert.True(CarryTradeExchangeLegBlockLogic.IsAgreementRequiredReject(
            "required agreement missing"));
        Assert.False(CarryTradeExchangeLegBlockLogic.IsAgreementRequiredReject("insufficient margin"));
        Assert.False(CarryTradeExchangeLegBlockLogic.IsAgreementRequiredReject(null));
    }

    [Fact]
    public void ExchangeLegBlock_RegisterAndBlocksPairFor24h()
    {
        var until = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        var reasons = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var now = new DateTime(2026, 7, 28, 8, 0, 0, DateTimeKind.Utc);

        CarryTradeExchangeLegBlockLogic.RegisterAgreementBlock(
            until, reasons, "Bybit", "amc",
            "Code:110126. Message: You must sign the required agreement before trading this contract.",
            now);

        Assert.True(CarryTradeExchangeLegBlockLogic.IsPairBlocked(
            until, reasons, "bybit", "bitget", "AMC", now.AddHours(1), out string reason));
        Assert.Contains("bybit", reason, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("110126", reason);

        // Другая биржа той же монеты — не блокируется этим ключом на long=okx.
        Assert.False(CarryTradeExchangeLegBlockLogic.IsPairBlocked(
            until, reasons, "okx", "bitget", "AMC", now.AddHours(1), out _));

        // После истечения — prune снимает.
        Assert.False(CarryTradeExchangeLegBlockLogic.IsBlocked(
            until, reasons, "bybit", "AMC", now.AddHours(25), out _));
        Assert.Empty(until);
    }

    [Fact]
    public void OpeningConfirmLogic_AnkrLikeMismatch_AfterGrace_TriggersRollback()
    {
        var openStarted = new DateTime(2026, 7, 11, 15, 55, 11, DateTimeKind.Utc);
        var now = openStarted.Add(CarryTradeOpeningConfirmLogic.PartialFillGracePeriod).AddSeconds(1);

        var status = CarryTradeOpeningConfirmLogic.Evaluate(
            longFound: true,
            longIsOpen: true,
            longOpenVolume: 5122m,
            shortFound: true,
            shortIsOpen: true,
            shortOpenVolume: 3356m,
            expectedAlignedVolume: 5122m,
            out string reason,
            longHasActiveOpenOrder: false,
            shortHasActiveOpenOrder: false,
            openInProgressUtc: openStarted,
            nowUtc: now,
            longEntryPrice: 0.003906m,
            shortEntryPrice: 0.003891m);

        Assert.Equal(CarryTradeOpeningConfirmLogic.ConfirmStatus.VolumeMismatch, status);
        Assert.Contains("контрактов", reason);
        Assert.True(CarryTradeOpeningConfirmLogic.ShouldRollbackOnVolumeMismatch(status));
    }

    [Fact]
    public void OpeningConfirmLogic_StaleJournalShortPortfolio_AfterGrace_TriggersRollback()
    {
        var openStarted = new DateTime(2026, 7, 11, 15, 55, 11, DateTimeKind.Utc);
        var now = openStarted.Add(CarryTradeOpeningConfirmLogic.PartialFillGracePeriod).AddSeconds(1);

        var status = CarryTradeOpeningConfirmLogic.Evaluate(
            longFound: true,
            longIsOpen: true,
            longOpenVolume: 5122m,
            shortFound: true,
            shortIsOpen: true,
            shortOpenVolume: 5122m,
            expectedAlignedVolume: 5122m,
            out string reason,
            longHasActiveOpenOrder: false,
            shortHasActiveOpenOrder: false,
            openInProgressUtc: openStarted,
            nowUtc: now,
            longEntryPrice: 0.003906m,
            shortEntryPrice: 0.003891m,
            longPortfolioVolume: 5122m,
            shortPortfolioVolume: 3356m);

        Assert.Equal(CarryTradeOpeningConfirmLogic.ConfirmStatus.VolumeMismatch, status);
        Assert.Contains("short journal≠portfolio", reason);
    }

    [Fact]
    public void OpeningRollback_ResolveCloseSignal_DistinguishesReason()
    {
        Assert.Equal(
            CarryTradeOpeningRollbackLogic.VolumeMismatchCloseSignal,
            CarryTradeOpeningRollbackLogic.ResolveCloseSignal(volumeMismatch: true));
        Assert.Equal(
            CarryTradeOpeningRollbackLogic.OpeningTimeoutCloseSignal,
            CarryTradeOpeningRollbackLogic.ResolveCloseSignal(volumeMismatch: false));
    }

    [Fact]
    public void OpeningRollback_ResolveRollbackCloseVolume_UsesPortfolioWhenLarger()
    {
        decimal volume = CarryTradeOpeningRollbackLogic.ResolveRollbackCloseVolume(70m, 110m);
        Assert.Equal(110m, volume);
    }

    [Fact]
    public void OpeningRollback_ResolveRollbackCloseVolume_ProtectsForeignComment_UsesJournalOnly()
    {
        decimal volume = CarryTradeOpeningRollbackLogic.ResolveRollbackCloseVolume(
            3832m,
            7287m,
            protectForeignPortfolioResidual: true);
        Assert.Equal(3832m, volume);
    }

    [Fact]
    public void OpeningRollback_ShouldSkipPortfolioResidualSweep_WhenForeignComment()
    {
        Assert.True(CarryTradeOpeningRollbackLogic.ShouldSkipPortfolioResidualSweep(true));
        Assert.False(CarryTradeOpeningRollbackLogic.ShouldSkipPortfolioResidualSweep(false));
    }

    [Fact]
    public void OpeningRollback_TryGetOtherOpenCommentOnCoin_FindsForeignPair()
    {
        var candidates = new List<(string UniqueComment, string Coin, bool HasOpenLegs)>
        {
            ("SKL_20260711_075812452_149", "SKL", true),
            ("SKL_20260710_115704792_394", "SKL", true),
        };

        Assert.True(CarryTradeOpeningRollbackLogic.TryGetOtherOpenCommentOnCoin(
            "SKL_20260711_075812452_149",
            "SKL",
            candidates,
            out string foreign));
        Assert.Equal("SKL_20260710_115704792_394", foreign);
    }

    [Fact]
    public void OpeningRollback_TryGetOtherOpenCommentFromLegs_FindsForeignJournalLeg()
    {
        var legs = new List<(string SignalTypeOpen, bool IsLive)>
        {
            ("SKL_20260711_075812452_149", true),
            ("SKL_20260710_115704792_394", true),
            ("CarryTradeOpeningResidualSweep", true),
        };

        Assert.True(CarryTradeOpeningRollbackLogic.TryGetOtherOpenCommentFromLegs(
            "SKL_20260711_075812452_149",
            "SKL",
            legs,
            out string foreign));
        Assert.Equal("SKL_20260710_115704792_394", foreign);
    }

    [Fact]
    public void OpeningRollback_IsPortfolioJournalMismatch_DetectsStackedVolume()
    {
        Assert.True(CarryTradeOpeningRollbackLogic.IsPortfolioJournalMismatch(
            longJournal: 3832m,
            shortJournal: 3832m,
            longPortfolio: 7287m,
            shortPortfolio: 7287m));
        Assert.False(CarryTradeOpeningRollbackLogic.IsPortfolioJournalMismatch(
            3832m, 3832m, 3832m, 3832m));
    }

    [Fact]
    public void OpeningRollback_FormatAlerts_ContainMismatchMarker()
    {
        string sweep = CarryTradeOpeningRollbackLogic.FormatResidualSweepBlockedAlert(
            "SKL", "SKL_old", isLong: true, portfolioResidual: 7287m);
        Assert.Contains("portfolio≠journal", sweep);
        Assert.Contains("residual sweep пропущен", sweep);

        string alert = CarryTradeOpeningRollbackLogic.FormatPortfolioJournalMismatchAlert(
            "SKL", "SKL_new", 3832m, 3832m, 7287m, 7287m);
        Assert.Contains("portfolio≠journal", alert);
    }

    [Fact]
    public void OpeningRollback_CanClearOpeningStateAfterRollback_RequiresZeroResidual()
    {
        Assert.True(CarryTradeOpeningRollbackLogic.CanClearOpeningStateAfterRollback(
            507, 508, longJournalClosed: true, shortJournalClosed: true, 0m, 0m));
        Assert.False(CarryTradeOpeningRollbackLogic.CanClearOpeningStateAfterRollback(
            507, 508, longJournalClosed: true, shortJournalClosed: true, 40m, 0m));
    }

    [Fact]
    public void OpeningRollback_ReadPortfolioResidualVolume_LongLeg()
    {
        var rows = new List<PortfolioLegBoardRow>
        {
            new() { SecurityNameCode = "SLX-USDT-SWAP_LONG", ValueCurrent = 40m }
        };

        decimal residual = CarryTradeOpeningRollbackLogic.ReadPortfolioResidualVolume(rows, isLongLeg: true);
        Assert.Equal(40m, residual);
    }

    [Fact]
    public void OpeningRollback_ReadPortfolioResidualVolume_BinanceShort_SignedOrAbsolute()
    {
        var signed = new List<PortfolioLegBoardRow>
        {
            new() { SecurityNameCode = "1000XECUSDT_SHORT", ValueCurrent = -2660m },
            new() { SecurityNameCode = "1000XECUSDT_LONG", ValueCurrent = 100m }
        };
        Assert.Equal(
            2660m,
            CarryTradeOpeningRollbackLogic.ReadPortfolioResidualVolume(signed, isLongLeg: false, "1000XECUSDT"));
        Assert.Equal(
            100m,
            CarryTradeOpeningRollbackLogic.ReadPortfolioResidualVolume(signed, isLongLeg: true, "1000XECUSDT"));

        var absoluteShort = new List<PortfolioLegBoardRow>
        {
            new() { SecurityNameCode = "1000XECUSDT_SHORT", ValueCurrent = 2660m }
        };
        Assert.Equal(
            2660m,
            CarryTradeOpeningRollbackLogic.ReadPortfolioResidualVolume(
                absoluteShort, isLongLeg: false, "1000XECUSDT"));
    }

    [Fact]
    public void OpeningRollback_ReadPortfolioResidualVolume_IgnoresUnrelatedAssets()
    {
        var rows = new List<PortfolioLegBoardRow>
        {
            new() { SecurityNameCode = "USDT", ValueCurrent = 99m },
            new() { SecurityNameCode = "1000XECUSDT_SHORT", ValueCurrent = -2660m }
        };
        Assert.Equal(
            2660m,
            CarryTradeOpeningRollbackLogic.ReadPortfolioResidualVolume(rows, isLongLeg: false, "1000XECUSDT"));
        Assert.Equal(
            0m,
            CarryTradeOpeningRollbackLogic.ReadPortfolioResidualVolume(rows, isLongLeg: true, "1000XECUSDT"));
    }

    [Fact]
    public void OpeningRollback_ShouldSkipPortfolioJournalAudit_WhenBoardUnavailable()
    {
        Assert.True(CarryTradeOpeningRollbackLogic.ShouldSkipPortfolioJournalAudit(true, false));
        Assert.True(CarryTradeOpeningRollbackLogic.ShouldSkipPortfolioJournalAudit(false, true));
        Assert.False(CarryTradeOpeningRollbackLogic.ShouldSkipPortfolioJournalAudit(true, true));
    }

    [Fact]
    public void OpeningRollback_ShouldSkipPortfolioJournalAuditPostOpen_WithinGrace()
    {
        var entry = new DateTime(2026, 7, 20, 11, 55, 29, DateTimeKind.Utc);
        Assert.True(CarryTradeOpeningRollbackLogic.ShouldSkipPortfolioJournalAuditPostOpen(
            entry,
            entry.AddSeconds(30)));
        Assert.True(CarryTradeOpeningRollbackLogic.ShouldSkipPortfolioJournalAuditPostOpen(
            entry,
            entry.AddSeconds(59)));
        Assert.False(CarryTradeOpeningRollbackLogic.ShouldSkipPortfolioJournalAuditPostOpen(
            entry,
            entry.AddSeconds(60)));
        Assert.False(CarryTradeOpeningRollbackLogic.ShouldSkipPortfolioJournalAuditPostOpen(
            entry,
            entry.AddMinutes(5)));
        Assert.True(CarryTradeOpeningRollbackLogic.ShouldSkipPortfolioJournalAuditPostOpen(
            DateTime.MinValue,
            entry));
        Assert.False(CarryTradeOpeningRollbackLogic.ShouldSkipPortfolioJournalAuditPostOpen(
            entry,
            entry.AddSeconds(10),
            TimeSpan.Zero));
    }

    [Fact]
    public void OpeningRollback_IsBoardRowForSecurity_MatchesHedgeSuffixes()
    {
        Assert.True(CarryTradeOpeningRollbackLogic.IsBoardRowForSecurity("1000XECUSDT_SHORT", "1000XECUSDT"));
        Assert.True(CarryTradeOpeningRollbackLogic.IsBoardRowForSecurity("1000XECUSDT.P_LONG", "1000XECUSDT.P"));
        Assert.False(CarryTradeOpeningRollbackLogic.IsBoardRowForSecurity("USDT", "1000XECUSDT"));
    }

    [Fact]
    public void OpeningRollback_HasActiveOpenOrder_DetectsActiveStates()
    {
        Assert.True(CarryTradeOpeningRollbackLogic.HasActiveOpenOrder(
            true,
            new[] { CarryTradeOpeningRollbackLogic.OrderStateActive }));
        Assert.False(CarryTradeOpeningRollbackLogic.HasActiveOpenOrder(
            true,
            new[] { (int)4 }));
    }

    [Fact]
    public void OpeningInProgress_BlocksNewEntry_UntilConfirmed()
    {
        var pair = new CarryTradePair
        {
            SecurityName = "SLX",
            PosLong = 461,
            PosShort = 462,
            OpenInProgressUtc = DateTime.UtcNow
        };

        Assert.True(CarryTradeOpeningInProgressLogic.IsOpeningInProgress(pair));
        Assert.True(CarryTradeOpeningInProgressLogic.BlocksNewEntry(pair));
        Assert.False(pair.HasOpenPosition);

        CarryTradeOpeningInProgressLogic.ConfirmOpen(pair);

        Assert.False(CarryTradeOpeningInProgressLogic.IsOpeningInProgress(pair));
        Assert.True(pair.HasOpenPosition);
        Assert.Equal(DateTime.MinValue, pair.OpenInProgressUtc);
    }

    [Fact]
    public void BlocksNewEntry_WhenPosNumbersSetWithoutHasOpenPositionFlag()
    {
        var pair = new CarryTradePair
        {
            SecurityName = "VANRY",
            PosLong = 529,
            PosShort = 530,
            HasOpenPosition = false
        };

        Assert.True(CarryTradeOpeningInProgressLogic.BlocksNewEntry(pair));
    }

    [Fact]
    public void OpeningTimeout_Rollback()
    {
        var pair = new CarryTradePair
        {
            SecurityName = "SLX",
            PosLong = 461,
            OpenInProgressUtc = new DateTime(2026, 7, 6, 10, 0, 0, DateTimeKind.Utc)
        };

        var timeoutAt = pair.OpenInProgressUtc.Add(CarryTradeOpeningInProgressLogic.OpeningTimeout);
        Assert.False(CarryTradeOpeningInProgressLogic.ShouldRollbackOnOpeningTimeout(pair, timeoutAt.AddSeconds(-1)));
        Assert.True(CarryTradeOpeningInProgressLogic.ShouldRollbackOnOpeningTimeout(pair, timeoutAt));
    }

    [Fact]
    public void OpeningInProgress_TimedOut_After120Seconds()
    {
        var pair = new CarryTradePair
        {
            SecurityName = "SLX",
            PosLong = 461,
            OpenInProgressUtc = new DateTime(2026, 7, 6, 10, 0, 0, DateTimeKind.Utc)
        };

        var now = pair.OpenInProgressUtc.Add(CarryTradeOpeningInProgressLogic.OpeningTimeout);
        Assert.False(CarryTradeOpeningInProgressLogic.IsTimedOut(pair, now.AddSeconds(-1)));
        Assert.True(CarryTradeOpeningInProgressLogic.IsTimedOut(pair, now));
    }

    [Fact]
    public void OpeningInProgress_ClearOpeningState_ResetsLegNumbers()
    {
        var pair = new CarryTradePair
        {
            SecurityName = "SLX",
            HasOpenPosition = true,
            PosLong = 461,
            PosShort = 462,
            OpenInProgressUtc = DateTime.UtcNow
        };

        CarryTradeOpeningInProgressLogic.ClearOpeningState(pair);

        Assert.Equal(0, pair.PosLong);
        Assert.Equal(0, pair.PosShort);
        Assert.False(pair.HasOpenPosition);
        Assert.Equal(DateTime.MinValue, pair.OpenInProgressUtc);
    }

    [Fact]
    public void ClearOpeningState_ClearsTradingExitArmed_SoRemapDoesNotStick()
    {
        var armedUtc = new DateTime(2026, 7, 20, 8, 0, 2, DateTimeKind.Utc);
        var pair = new CarryTradePair
        {
            SecurityName = "HOME",
            HasOpenPosition = true,
            PosLong = 653,
            PosShort = 654,
            TradingExitArmed = true,
            TradingExitArmedUtc = armedUtc,
            ArmedDeadlineDeferUntilUtc = armedUtc.AddMinutes(50),
            ClosingSinceUtc = armedUtc.AddMinutes(50)
        };

        Assert.True(OpenPositionConnectionPolicy.RequiresLegPreservationForConnection(pair));

        CarryTradeOpeningInProgressLogic.ClearOpeningState(pair);

        Assert.False(pair.HasOpenPosition);
        Assert.Equal(0, pair.PosLong);
        Assert.Equal(0, pair.PosShort);
        Assert.False(pair.TradingExitArmed);
        Assert.Equal(DateTime.MinValue, pair.TradingExitArmedUtc);
        Assert.Equal(DateTime.MinValue, pair.ArmedDeadlineDeferUntilUtc);
        Assert.Equal(DateTime.MinValue, pair.ClosingSinceUtc);
        Assert.False(OpenPositionConnectionPolicy.PairHasOpenLegs(pair));
        Assert.False(OpenPositionConnectionPolicy.RequiresLegPreservationForConnection(pair));
    }

    [Fact]
    public void Recovery_DoesNotOverwriteCsvPair()
    {
        const string journalComment = "HOT_20260706_065505270_171";
        var csvPair = new CarryTradePair
        {
            SecurityName = "HOT",
            IsActive = true,
            UniqueComment = "HOT_20260706_120000000_999",
            LongExIdx = 1,
            ShortExIdx = 2
        };

        var group = new CarryTradePositionRecoveryLogic.RecoveredPairSnapshot
        {
            UniqueComment = journalComment,
            Coin = "HOT"
        };
        group.Legs.Add(new CarryTradePositionRecoveryLogic.RecoveredLegSnapshot
        {
            PositionNumber = 461,
            ScreenerIdx = 2,
            IsLong = true
        });

        Assert.Equal(
            CarryTradePositionRecoveryLogic.RecoveryTargetDisposition.CreateIsolated,
            CarryTradePositionRecoveryLogic.ClassifyRecoveryTarget(
                group,
                new[] { csvPair },
                out CarryTradePair ownedPair));
        Assert.Null(ownedPair);
    }

    [Fact]
    public void RecoveryOpenPolicy_SkipsRecoveryOnlyPairs()
    {
        var recoveryPair = new CarryTradePair { SecurityName = "HOT", IsRecoveryOnly = true };
        var csvPair = new CarryTradePair { SecurityName = "HOT" };

        Assert.False(CarryTradeRecoveryOpenPolicy.CanParticipateInFundingOpen(recoveryPair));
        Assert.True(CarryTradeRecoveryOpenPolicy.CanParticipateInFundingOpen(csvPair));
    }

    [Fact]
    public void Recovery_ShouldPreserveOnCsvReload_WhenOpenLegs()
    {
        var pair = new CarryTradePair
        {
            SecurityName = "HOT",
            IsRecoveryOnly = true,
            HasOpenPosition = true,
            PosLong = 461,
            UniqueComment = "HOT_20260706_065505270_171"
        };

        Assert.True(CarryTradePositionRecoveryLogic.ShouldPreserveOnCsvReload(pair));

        pair.IsRecoveryOnly = false;
        Assert.False(CarryTradePositionRecoveryLogic.ShouldPreserveOnCsvReload(pair));
    }

    [Fact]
    public void PositionRecovery_TryParseCoinFromComment()
    {
        Assert.True(CarryTradePositionRecoveryLogic.TryParseCoinFromComment(
            "SLX_20260704_135500905_430", out string slx));
        Assert.Equal("SLX", slx);

        Assert.True(CarryTradePositionRecoveryLogic.TryParseCoinFromComment(
            "10000NEX_20260704_135500905_430", out string nex));
        Assert.Equal("10000NEX", nex);

        Assert.False(CarryTradePositionRecoveryLogic.TryParseCoinFromComment("CarryTradeOrphanSweep", out _));
    }

    [Fact]
    public void PositionRecovery_IsAlreadyOwned_MatchesCommentAndNumbers()
    {
        var pair = new CarryTradePair
        {
            SecurityName = "SLX",
            HasOpenPosition = true,
            UniqueComment = "SLX_20260704_135500905_430",
            PosLong = 404,
            PosShort = 405
        };

        Assert.True(CarryTradePositionRecoveryLogic.IsAlreadyOwned(
            pair, "SLX_20260704_135500905_430", new[] { 404, 405 }));

        Assert.False(CarryTradePositionRecoveryLogic.IsAlreadyOwned(
            pair, "SLX_20260704_140000000_999", new[] { 500 }));
    }

    [Fact]
    public void PositionRecovery_ApplyRecoveredSnapshot_RestoresPairState()
    {
        var pair = new CarryTradePair
        {
            SecurityName = "SLX",
            NextFundingTimeLong = new DateTime(2026, 7, 4, 16, 0, 0, DateTimeKind.Utc),
            NextFundingTimeShort = new DateTime(2026, 7, 4, 16, 0, 0, DateTimeKind.Utc)
        };

        var group = new CarryTradePositionRecoveryLogic.RecoveredPairSnapshot
        {
            UniqueComment = "SLX_20260704_135500905_430",
            Coin = "SLX"
        };
        group.Legs.Add(new CarryTradePositionRecoveryLogic.RecoveredLegSnapshot
        {
            PositionNumber = 405,
            ScreenerIdx = 3,
            IsLong = false,
            EntryPrice = 0.3443m,
            OpenVolume = 57m,
            TimeOpen = new DateTime(2026, 7, 4, 13, 55, 1, DateTimeKind.Utc)
        });

        CarryTradePositionRecoveryLogic.ApplyRecoveredSnapshot(
            pair, group, new DateTime(2026, 7, 4, 15, 33, 0, DateTimeKind.Utc));

        Assert.True(pair.HasOpenPosition);
        Assert.Equal(405, pair.PosShort);
        Assert.Equal(0, pair.PosLong);
        Assert.Equal("SLX_20260704_135500905_430", pair.UniqueComment);
        Assert.Equal(57m, pair.OpenVolume);
        Assert.Equal(new DateTime(2026, 7, 4, 16, 0, 0, DateTimeKind.Utc), pair.TargetFundingUtc);
    }

    [Fact]
    public void ClearBothGone_SuppressedWhenJournalLive()
    {
        Assert.True(CarryTradeLegIntegrityLogic.ShouldSuppressClearBothGone(pairHasRecoverableJournalLegs: true));
        Assert.False(CarryTradeLegIntegrityLogic.ShouldSuppressClearBothGone(pairHasRecoverableJournalLegs: false));
    }

    [Fact]
    public void LegIntegrity_ShouldSuppressClearBothGone_WhenJournalHasRecoverableLegs()
    {
        var pair = new CarryTradePair
        {
            SecurityName = "SLX",
            UniqueComment = "SLX_20260706_065505270_171",
            PosLong = 461,
            PosShort = 462
        };

        var legs = new[]
        {
            new CarryTradeLegIntegrityLogic.JournalLegProbe
            {
                SignalTypeOpen = pair.UniqueComment,
                PositionNumber = 461,
                IsRecoverable = true
            }
        };

        Assert.True(CarryTradeLegIntegrityLogic.PairHasRecoverableJournalLegs(pair, legs));
        Assert.True(CarryTradeLegIntegrityLogic.ShouldSuppressClearBothGone(
            CarryTradeLegIntegrityLogic.PairHasRecoverableJournalLegs(pair, legs)));
    }

    [Fact]
    public void LegIntegrity_ClearBothGone_AllowedWhenJournalEmpty()
    {
        var pair = new CarryTradePair
        {
            SecurityName = "SLX",
            UniqueComment = "SLX_20260706_065505270_171",
            PosLong = 461,
            PosShort = 462
        };

        Assert.False(CarryTradeLegIntegrityLogic.PairHasRecoverableJournalLegs(
            pair,
            Array.Empty<CarryTradeLegIntegrityLogic.JournalLegProbe>()));
        Assert.False(CarryTradeLegIntegrityLogic.ShouldSuppressClearBothGone(false));
    }

    [Fact]
    public void LegIntegrity_Evaluate_ClosesSurvivorWhenOneLegMissing()
    {
        Assert.Equal(
            CarryTradeLegIntegrityLogic.IntegrityAction.CloseShortSurvivor,
            CarryTradeLegIntegrityLogic.Evaluate(expectLong: true, expectShort: true, longLive: false, shortLive: true));

        Assert.Equal(
            CarryTradeLegIntegrityLogic.IntegrityAction.CloseLongSurvivor,
            CarryTradeLegIntegrityLogic.Evaluate(expectLong: true, expectShort: true, longLive: true, shortLive: false));

        Assert.Equal(
            CarryTradeLegIntegrityLogic.IntegrityAction.None,
            CarryTradeLegIntegrityLogic.Evaluate(expectLong: true, expectShort: true, longLive: true, shortLive: true));

        Assert.Equal(
            CarryTradeLegIntegrityLogic.IntegrityAction.ClearBothGone,
            CarryTradeLegIntegrityLogic.Evaluate(expectLong: true, expectShort: true, longLive: false, shortLive: false));
    }

    [Fact]
    public void LegIntegrity_Evaluate_SingleLegExpect_NoSurvivorHedge()
    {
        Assert.Equal(
            CarryTradeLegIntegrityLogic.IntegrityAction.None,
            CarryTradeLegIntegrityLogic.Evaluate(expectLong: true, expectShort: false, longLive: true, shortLive: false));

        Assert.Equal(
            CarryTradeLegIntegrityLogic.IntegrityAction.ClearBothGone,
            CarryTradeLegIntegrityLogic.Evaluate(expectLong: true, expectShort: false, longLive: false, shortLive: false));

        Assert.Equal(
            CarryTradeLegIntegrityLogic.IntegrityAction.None,
            CarryTradeLegIntegrityLogic.Evaluate(expectLong: false, expectShort: true, longLive: false, shortLive: true));
    }

    [Fact]
    public void LegIntegrity_IsBotInitiatedClose()
    {
        Assert.True(CarryTradeLegIntegrityLogic.IsBotInitiatedClose("CarryTradeClose"));
        Assert.True(CarryTradeLegIntegrityLogic.IsBotInitiatedClose(CarryTradeLegIntegrityLogic.HedgeCloseSignal));
        Assert.False(CarryTradeLegIntegrityLogic.IsBotInitiatedClose(string.Empty));
        Assert.False(CarryTradeLegIntegrityLogic.IsBotInitiatedClose("Liquidation"));
    }

    [Fact]
    public void LegIntegrity_ShouldSuppressSurvivorHedge_DuringBotClose()
    {
        var journal = new CarryTradeLegIntegrityLogic.PairLegJournalSnapshot
        {
            LongDoneBotClosed = true
        };

        // Missing leg Done by bot is not enough — survivor still Open must be hedged (BICO 24.08).
        Assert.False(CarryTradeLegIntegrityLogic.ShouldSuppressSurvivorHedge(
            CarryTradeLegIntegrityLogic.IntegrityAction.CloseShortSurvivor,
            pairCloseInProgress: false,
            journal));

        Assert.False(CarryTradeLegIntegrityLogic.ShouldSuppressSurvivorHedge(
            CarryTradeLegIntegrityLogic.IntegrityAction.CloseShortSurvivor,
            pairCloseInProgress: false,
            new CarryTradeLegIntegrityLogic.PairLegJournalSnapshot()));

        Assert.True(CarryTradeLegIntegrityLogic.ShouldSuppressSurvivorHedge(
            CarryTradeLegIntegrityLogic.IntegrityAction.CloseLongSurvivor,
            pairCloseInProgress: true,
            new CarryTradeLegIntegrityLogic.PairLegJournalSnapshot()));

        journal = new CarryTradeLegIntegrityLogic.PairLegJournalSnapshot
        {
            LongClosingBotInitiated = true
        };
        Assert.True(CarryTradeLegIntegrityLogic.ShouldSuppressSurvivorHedge(
            CarryTradeLegIntegrityLogic.IntegrityAction.CloseLongSurvivor,
            pairCloseInProgress: false,
            journal));

        journal = new CarryTradeLegIntegrityLogic.PairLegJournalSnapshot
        {
            ShortClosingBotInitiated = true
        };
        Assert.True(CarryTradeLegIntegrityLogic.ShouldSuppressSurvivorHedge(
            CarryTradeLegIntegrityLogic.IntegrityAction.CloseShortSurvivor,
            pairCloseInProgress: false,
            journal));

        Assert.False(CarryTradeLegIntegrityLogic.ShouldSuppressSurvivorHedge(
            CarryTradeLegIntegrityLogic.IntegrityAction.ClearBothGone,
            pairCloseInProgress: true,
            journal));
    }

    [Fact]
    public void LegIntegrity_ShouldNotSuppressHedge_WhenRollbackLeftSurvivorOpen()
    {
        var journal = new CarryTradeLegIntegrityLogic.PairLegJournalSnapshot
        {
            ShortDoneBotClosed = true
        };

        Assert.False(CarryTradeLegIntegrityLogic.ShouldSuppressSurvivorHedge(
            CarryTradeLegIntegrityLogic.IntegrityAction.CloseLongSurvivor,
            pairCloseInProgress: false,
            journal));
    }

    [Fact]
    public void OpeningRollback_NeedsResidualSweep_AfterFlagsCleared()
    {
        var pair = new CarryTradePair
        {
            OpenRollbackAttemptedUtc = new DateTime(2026, 8, 24, 11, 59, 17, DateTimeKind.Utc),
            OpenInProgressUtc = DateTime.MinValue,
            HasOpenPosition = false,
            PosLong = 3175,
            PosShort = 3176
        };

        Assert.False(CarryTradeOpeningInProgressLogic.IsOpeningInProgress(pair));
        Assert.True(CarryTradeOpeningInProgressLogic.NeedsRollbackResidualSweep(pair));
        Assert.True(CarryTradeOpeningRollbackLogic.ShouldCloseRollbackResidual(
            pair.OpenRollbackAttemptedUtc,
            pair.PosLong,
            pair.PosShort,
            pair.HasOpenPosition));
        Assert.False(CarryTradeOpeningRollbackLogic.ShouldCloseRollbackResidual(
            DateTime.MinValue,
            posLong: 3175,
            posShort: 0,
            hasOpenPosition: true));
    }

    [Fact]
    public void LegMetricsLogic_ResolveShortLegLs_PrefersLive()
    {
        var pair = new CarryTradePair { LsRatioAccountsShort = 0.72m };

        decimal resolved = CarryTradeLegMetricsLogic.ResolveShortLegLsAccountsForEntry(pair, 0.95m);

        Assert.Equal(0.95m, resolved);
        Assert.Equal(0.95m, pair.LsRatioAccountsShort);
    }

    [Fact]
    public void LegMetricsLogic_ResolveShortLegLs_FallbackCsvWhenLiveZero()
    {
        var pair = new CarryTradePair { LsRatioAccountsShort = 0.72m };

        decimal resolved = CarryTradeLegMetricsLogic.ResolveShortLegLsAccountsForEntry(pair, 0m);

        Assert.Equal(0.72m, resolved);
    }

    [Theory]
    [InlineData(true, false, false, false, true)]   // hub hit
    [InlineData(false, true, false, true, true)]    // backoff
    [InlineData(false, false, true, true, true)]    // open-window + CSV
    [InlineData(false, false, true, false, true)]   // open-window, no CSV → всё равно skip (без BitGet 429)
    [InlineData(false, false, false, true, false)]  // outside window + CSV → live ok
    public void LiveMetricFetchGate_SkipsRestOnHubBackoffOrOpenWindowCsv(
        bool hubHit,
        bool hostInBackoff,
        bool inOpenWindow,
        bool hasCsvFallback,
        bool expectedSkip)
    {
        bool skip = CarryTradeLiveMetricFetchGate.ShouldSkipLiveRest(
            hubHit,
            hostInBackoff,
            inOpenWindow,
            hasCsvFallback);

        Assert.Equal(expectedSkip, skip);
    }

    [Fact]
    public void BookDepthGate_BlocksWhenCoverBelowMin()
    {
        var depth = new OrderBookPairDepth
        {
            OrderLongUsdt = 45m,
            OrderShortUsdt = 45m,
            Long = new OrderBookDepthSide { AvailableUsdt = 90m },
            Short = new OrderBookDepthSide { AvailableUsdt = 200m }
        };

        bool blocked = CarryTradeBookDepthGateLogic.ShouldBlockEntry(3m, depth, out string reason);

        Assert.True(blocked);
        Assert.Contains("depth-gate long", reason);
    }

    [Fact]
    public void BookDepthGate_FailOpenWhenNoBookData()
    {
        var depth = new OrderBookPairDepth
        {
            OrderLongUsdt = 45m,
            OrderShortUsdt = 45m
        };

        Assert.False(CarryTradeBookDepthGateLogic.ShouldBlockEntry(3m, depth, out _));
    }

    [Fact]
    public void BookDepthGate_OffWhenMinCoverZero()
    {
        var depth = new OrderBookPairDepth
        {
            OrderLongUsdt = 45m,
            Long = new OrderBookDepthSide { AvailableUsdt = 1m }
        };

        Assert.False(CarryTradeBookDepthGateLogic.ShouldBlockEntry(0m, depth, out _));
    }

    [Theory]
    [InlineData(45, 100, 80, 0.4, 32)]   // floor(min(100,80)*0.4)=32 < 45
    [InlineData(45, 200, 200, 0.4, 45)]  // floor(80)=80 → min(45,80)=45
    [InlineData(45, 50, 50, 0, 45)]      // fraction 0 → UI
    [InlineData(45, 0, 100, 0.4, 0)]     // no free → 0
    public void AutoVolume_CapsNotionalByPoorerLeg(
        decimal ui,
        decimal freeLong,
        decimal freeShort,
        decimal frac,
        decimal expected)
    {
        decimal capped = CarryTradeAutoVolumeLogic.CapNotionalUsdt(ui, freeLong, freeShort, frac);
        Assert.Equal(expected, capped);
    }

    [Fact]
    public void ShortLegSqueezeFilter_BlocksCrowdedShortRisk()
    {
        bool blocked = CarryTradeShortLegSqueezeFilterLogic.ShouldBlockEntry(
            filterEnabled: true,
            minShortLsAccounts: 0.8m,
            maxShortFundingOsEnginePct: 0.1m,
            shortLegLsAccounts: 0.72m,
            shortLegFundingOsEngine: 0.12m,
            out string reason);

        Assert.True(blocked);
        Assert.Contains("L/S short", reason);
    }

    [Fact]
    public void ShortLegSqueezeFilter_FailOpenWhenNoLsData()
    {
        bool blocked = CarryTradeShortLegSqueezeFilterLogic.ShouldBlockEntry(
            true, 0.8m, 0.1m, 0m, 0.2m, out _);

        Assert.False(blocked);
    }

    [Fact]
    public void LegMetricsLogic_ApplyCsvRecord_CopiesLiquidityScore()
    {
        var pair = new CarryTradePair();
        var record = new SignalCsvRecord
        {
            LiquidityScore = 0.42m,
            OiChange24hPctLong = 1.2m,
            LsRatioAccounts = 0.8m
        };

        CarryTradeLegMetricsLogic.ApplyCsvRecord(pair, record);

        Assert.Equal(0.42m, pair.LiquidityScore);
        Assert.Equal(1.2m, pair.OiChange24hPctLong);
        Assert.Equal(0.8m, pair.LsRatioAccountsShort);
    }

    [Fact]
    public void LegMetricsLogic_SwapsOnOrientationFlip()
    {
        var pair = new CarryTradePair
        {
            LsRatioAccountsLong = 1.1m,
            LsRatioAccountsShort = 0.7m,
            LsRatioTopLong = 1.3m,
            LsRatioTopShort = 0.9m
        };

        CarryTradeLegMetricsLogic.SwapLegMetrics(pair);

        Assert.Equal(0.7m, pair.LsRatioAccountsLong);
        Assert.Equal(1.1m, pair.LsRatioAccountsShort);
        Assert.Equal(0.9m, pair.LsRatioTopLong);
        Assert.Equal(1.3m, pair.LsRatioTopShort);
    }

    [Fact]
    public void ParseLines_IncludesOptionalMarketMetricColumns()
    {
        const string header =
            SampleCsvHeader +
            ",oi_24h_change,ls_ratio_accounts,ls_ratio_top,oi_24h_change_long,ls_ratio_accounts_long,ls_ratio_top_long";
        const string row =
            SampleCsvRow + ",4.5,0.88,1.35,2.1,1.05,1.15";

        var records = SignalCsvParser.ParseLines(new[] { header, row });

        Assert.Single(records);
        Assert.Equal(4.5m, records[0].OiChange24hPct);
        Assert.Equal(0.88m, records[0].LsRatioAccounts);
        Assert.Equal(1.35m, records[0].LsRatioTop);
        Assert.Equal(2.1m, records[0].OiChange24hPctLong);
    }

    [Fact]
    public void SmartMoneyDivergence_DetectsLongSetup()
    {
        var direction = SmartMoneyDivergenceLogic.DetectDirection(
            lsTop: 1.35m,
            lsAccounts: 0.88m,
            new SmartMoneyDivergenceConfig());

        Assert.Equal(SmartMoneyDirection.Long, direction);
    }

    [Fact]
    public void SmartMoneyScanFunnel_LsMissing_RecordsByExchange()
    {
        var funnel = new SmartMoneyScanFunnel();
        var row = new FundingMetricsRow
        {
            ExchangeId = "bybit",
            Symbol = "BTC/USDT",
            MarkPrice = 100000m,
            OpenInterest = 100m,
            FundingRate = 0.0001m,
            LsRatioTop = 0m,
            LsRatioAccounts = 0m
        };

        var signal = SmartMoneyDivergenceLogic.TryBuildSignal(
            row,
            new SmartMoneyDivergenceConfig { MinOpenInterestUsdt = 1_000_000m },
            DateTime.UtcNow,
            funnel);

        Assert.Null(signal);
        Assert.Equal(1, funnel.Get("bybit").LsMissing);
        Assert.Equal(0, funnel.Get("bybit").Ok);
        Assert.Contains("funnel bybit ls=1", funnel.FormatLogLine());
    }

    [Fact]
    public void SmartMoneyScanFunnel_AlignedCrowd_NoDiv()
    {
        var funnel = new SmartMoneyScanFunnel();
        var row = new FundingMetricsRow
        {
            ExchangeId = "binance",
            Symbol = "BTC/USDT",
            MarkPrice = 100000m,
            OpenInterest = 100m,
            FundingRate = 0.0001m,
            LsRatioTop = 1.25m,
            LsRatioAccounts = 1.22m
        };

        var signal = SmartMoneyDivergenceLogic.TryBuildSignal(
            row,
            new SmartMoneyDivergenceConfig(),
            DateTime.UtcNow,
            funnel);

        Assert.Null(signal);
        Assert.Equal(1, funnel.Get("binance").NoDiv);
    }

    [Fact]
    public void SmartMoneyVenueConfigResolver_Binance_MatchesGlobal()
    {
        var global = new SmartMoneyDivergenceConfig
        {
            TopMinRatio = 1.2m,
            AccountsLongMax = 0.95m,
            MinDivScore = 0.18m,
            MinCompositeScore = 0.45m,
            MinOpenInterestUsdt = 1_000_000m
        };

        SmartMoneyDivergenceConfig resolved = SmartMoneyVenueConfigResolver.Resolve("binance", global);

        Assert.Equal(global.TopMinRatio, resolved.TopMinRatio);
        Assert.Equal(global.AccountsLongMax, resolved.AccountsLongMax);
        Assert.Equal(global.MinDivScore, resolved.MinDivScore);
        Assert.Equal(global.MinOpenInterestUsdt, resolved.MinOpenInterestUsdt);
    }

    [Fact]
    public void SmartMoneyVenueConfigResolver_Okx_MatchesGlobal()
    {
        var global = new SmartMoneyDivergenceConfig { TopMinRatio = 1.2m, MinDivScore = 0.18m };
        SmartMoneyDivergenceConfig resolved = SmartMoneyVenueConfigResolver.Resolve("okx", global);
        Assert.Equal(1.2m, resolved.TopMinRatio);
        Assert.Equal(0.18m, resolved.MinDivScore);
    }

    [Fact]
    public void SmartMoneyVenueConfigResolver_Bybit_PassesMildDivergenceRejectedOnBinance()
    {
        var global = new SmartMoneyDivergenceConfig
        {
            MinOpenInterestUsdt = 1_000_000m,
            MinCompositeScore = 0.45m
        };

        var row = new FundingMetricsRow
        {
            ExchangeId = "bybit",
            Symbol = "BTC/USDT",
            MarkPrice = 100000m,
            OpenInterest = 100m,
            FundingRate = -0.0002m,
            LsRatioTop = 1.15m,
            LsRatioAccounts = 0.96m,
            OiChange24hPct = 5m
        };

        Assert.Null(SmartMoneyDivergenceLogic.TryBuildSignal(
            new FundingMetricsRow
            {
                ExchangeId = "binance",
                Symbol = row.Symbol,
                MarkPrice = row.MarkPrice,
                OpenInterest = row.OpenInterest,
                FundingRate = row.FundingRate,
                LsRatioTop = row.LsRatioTop,
                LsRatioAccounts = row.LsRatioAccounts,
                OiChange24hPct = row.OiChange24hPct
            },
            global,
            DateTime.UtcNow));

        var signal = SmartMoneyDivergenceLogic.TryBuildSignal(row, global, DateTime.UtcNow);
        Assert.NotNull(signal);
        Assert.Equal("bybit", signal.ExchangeId);
        Assert.Equal("Long", signal.Direction);
    }

    [Fact]
    public void SmartMoneyEntryValidation_LiveOi2M_PassesWith1MMin_FailsDefault5M()
    {
        var csv = new SmartMoneySignalRecord
        {
            Symbol = "BTC/USDT",
            ExchangeId = "binance",
            Direction = "Long",
            CreatedAt = DateTime.UtcNow
        };

        var live = new FundingMetricsRow
        {
            ExchangeId = "binance",
            Symbol = "BTC/USDT",
            MarkPrice = 100000m,
            OpenInterest = 20m,
            FundingRate = -0.0002m,
            LsRatioTop = 1.35m,
            LsRatioAccounts = 0.88m,
            OiChange24hPct = 5m
        };

        var fail = SmartMoneyEntryValidationLogic.ValidateLiveEntry(
            csv,
            live,
            new SmartMoneyDivergenceConfig(),
            minCompositeScore: 0.45m,
            DateTime.UtcNow,
            maxSignalAgeMinutes: 10);
        Assert.False(fail.IsValid);
        Assert.Contains("live OI", fail.BlockReason);

        var pass = SmartMoneyEntryValidationLogic.ValidateLiveEntry(
            csv,
            live,
            SmartMoneyVenueConfigResolver.ForLiveEntry("binance"),
            minCompositeScore: 0.45m,
            DateTime.UtcNow,
            maxSignalAgeMinutes: 10);
        Assert.True(pass.IsValid);
    }

    [Fact]
    public void SmartMoneyDivergence_BuildSignal_RejectsAlignedCrowd()
    {
        var row = new FundingMetricsRow
        {
            ExchangeId = "binance",
            Symbol = "BTC/USDT",
            MarkPrice = 100000m,
            OpenInterest = 100m,
            FundingRate = 0.0001m,
            LsRatioTop = 1.25m,
            LsRatioAccounts = 1.22m
        };

        var signal = SmartMoneyDivergenceLogic.TryBuildSignal(row, new SmartMoneyDivergenceConfig(), DateTime.UtcNow);

        Assert.Null(signal);
    }

    [Fact]
    public void SmartMoneyPnlLogic_Long_ProfitWhenMarkRises()
    {
        decimal pnl = SmartMoneyPnlLogic.CalculatePnlPct(SmartMoneyDirection.Long, 100m, 104m);
        Assert.Equal(4m, pnl);
    }

    [Fact]
    public void SmartMoneyExitLogic_StopLoss_Triggers()
    {
        string reason = SmartMoneyExitLogic.TryGetExitReason(
            SmartMoneyDirection.Long,
            pnlPct: -2.5m,
            entryUtc: DateTime.UtcNow.AddHours(-1),
            nowUtc: DateTime.UtcNow,
            stopLossPct: 2m,
            takeProfitPct: 4m,
            maxHoldHours: 48,
            onlyClose: false);

        Assert.Contains("stop loss", reason);
    }

    [Fact]
    public void SmartMoneyExitLogic_SmExit_BeatsStopLossWhenCollapsed()
    {
        SmartMoneyExitDecision decision = SmartMoneyExitLogic.Evaluate(
            SmartMoneyDirection.Long,
            pnlPct: -2.5m,
            entryUtc: DateTime.UtcNow.AddHours(-1),
            nowUtc: DateTime.UtcNow,
            new SmartMoneyExitOptions
            {
                StopLossPct = 2m,
                TakeProfitPct = 10m,
                MaxHoldHours = 48,
                SmExitEnabled = true,
                LiveSmMetricsReady = true,
                LiveLsRatioTop = 1.02m,
                LiveLsRatioAccounts = 1.0m,
                LiveCompositeScore = 0.55m,
                SmExitDivFactor = 0.5m,
                SmExitMinDivScore = 0.18m,
                SmExitMinComposite = 0.30m
            });

        Assert.NotNull(decision);
        Assert.Equal(SmartMoneyExitKind.Full, decision.Kind);
        Assert.Contains("SM exit", decision.Reason);
    }

    [Fact]
    public void SmartMoneyExitLogic_IntactThesis_DoesNotHitTightFixedStop()
    {
        SmartMoneyExitDecision decision = SmartMoneyExitLogic.Evaluate(
            SmartMoneyDirection.Long,
            pnlPct: -2.5m,
            entryUtc: DateTime.UtcNow.AddHours(-1),
            nowUtc: DateTime.UtcNow,
            new SmartMoneyExitOptions
            {
                StopLossPct = 4.5m,
                TakeProfitPct = 10m,
                MaxHoldHours = 48,
                SmExitEnabled = true,
                LiveSmMetricsReady = true,
                LiveLsRatioTop = 1.5m,
                LiveLsRatioAccounts = 0.8m,
                LiveCompositeScore = 0.75m,
                SmExitMinComposite = 0.40m
            });

        Assert.Null(decision);
    }

    [Fact]
    public void SmartMoneyDynamicStopLogic_AtrPct_FromFlatRangeCandles()
    {
        var highs = new decimal[15];
        var lows = new decimal[15];
        var closes = new decimal[15];
        for (int i = 0; i < 15; i++)
        {
            highs[i] = 101m;
            lows[i] = 99m;
            closes[i] = 100m;
        }

        Assert.True(SmartMoneyDynamicStopLogic.TryCalculateAtrPct(highs, lows, closes, 14, out decimal atrPct));
        Assert.Equal(2m, atrPct);
    }

    [Fact]
    public void SmartMoneyDynamicStopLogic_VolBase_ClampsAtrTimesMult()
    {
        var cfg = new SmartMoneyDynamicStopConfig();
        decimal basePct = SmartMoneyDynamicStopLogic.ResolveVolBasePct(
            atrPct: 3.5m,
            realizedRangePct: null,
            fallbackStopPct: 2m,
            cfg,
            out string src);

        Assert.Equal("atr", src);
        Assert.Equal(4.5m, basePct);
    }

    [Fact]
    public void SmartMoneyDynamicStopLogic_ThesisIntact_WidensWithOi()
    {
        decimal stop = SmartMoneyDynamicStopLogic.ApplyThesisMultiplier(
            3.0m,
            SmartMoneyThesisState.Intact,
            oiChange24hPct: 10m,
            new SmartMoneyDynamicStopConfig());

        Assert.Equal(3.75m, stop);
    }

    [Fact]
    public void SmartMoneyDynamicStopLogic_ThesisFading_Tightens()
    {
        decimal stop = SmartMoneyDynamicStopLogic.ApplyThesisMultiplier(
            3.0m,
            SmartMoneyThesisState.Fading,
            oiChange24hPct: 10m,
            new SmartMoneyDynamicStopConfig());

        Assert.Equal(2.1m, stop);
    }

    [Fact]
    public void SmartMoneyDynamicStopLogic_ThesisStale_NoWiden()
    {
        decimal stop = SmartMoneyDynamicStopLogic.ApplyThesisMultiplier(
            3.0m,
            SmartMoneyThesisState.Stale,
            oiChange24hPct: 10m,
            new SmartMoneyDynamicStopConfig());

        Assert.Equal(3.0m, stop);
    }

    [Fact]
    public void SmartMoneyDynamicStopLogic_HardCap_AppliesAfterOiWiden()
    {
        decimal stop = SmartMoneyDynamicStopLogic.ApplyThesisMultiplier(
            4.5m,
            SmartMoneyThesisState.Intact,
            oiChange24hPct: 10m,
            new SmartMoneyDynamicStopConfig());

        Assert.Equal(5.0m, stop);
    }

    [Fact]
    public void SmartMoneyDynamicStopLogic_Classify_IntactFadingDeadStale()
    {
        var cfg = new SmartMoneyDynamicStopConfig();
        Assert.Equal(
            SmartMoneyThesisState.Stale,
            SmartMoneyDynamicStopLogic.ClassifyThesis(
                SmartMoneyDirection.Long, false, true, 1.5m, 0.8m, 0.8m, cfg));
        Assert.Equal(
            SmartMoneyThesisState.Dead,
            SmartMoneyDynamicStopLogic.ClassifyThesis(
                SmartMoneyDirection.Long, true, true, 1.02m, 1.0m, 0.8m, cfg));
        Assert.Equal(
            SmartMoneyThesisState.Dead,
            SmartMoneyDynamicStopLogic.ClassifyThesis(
                SmartMoneyDirection.Long, true, true, 1.5m, 0.8m, 0.20m, cfg));
        Assert.Equal(
            SmartMoneyThesisState.Fading,
            SmartMoneyDynamicStopLogic.ClassifyThesis(
                SmartMoneyDirection.Long, true, true, 1.5m, 0.8m, 0.55m, cfg));
        Assert.Equal(
            SmartMoneyThesisState.Intact,
            SmartMoneyDynamicStopLogic.ClassifyThesis(
                SmartMoneyDirection.Long, true, true, 1.5m, 0.8m, 0.80m, cfg));
    }

    [Fact]
    public void SmartMoneyDynamicStopLogic_RatchetVolBase_NeverShrinks()
    {
        decimal frozen = SmartMoneyDynamicStopLogic.RatchetVolBase(0m, 2.4m, armed: true);
        Assert.Equal(2.4m, frozen);
        frozen = SmartMoneyDynamicStopLogic.RatchetVolBase(frozen, 1.5m, armed: true);
        Assert.Equal(2.4m, frozen);
        frozen = SmartMoneyDynamicStopLogic.RatchetVolBase(frozen, 3.1m, armed: true);
        Assert.Equal(3.1m, frozen);
        frozen = SmartMoneyDynamicStopLogic.RatchetVolBase(frozen, 4.0m, armed: false);
        Assert.Equal(3.1m, frozen);
    }

    [Fact]
    public void SmartMoneyDynamicStopLogic_Resolve_ScalesTpFromR()
    {
        SmartMoneyDynamicStopResult r = SmartMoneyDynamicStopLogic.Resolve(
            atrPct: 2m,
            realizedRangePct: null,
            fallbackStopPct: 2m,
            frozenVolBasePct: 0m,
            thesis: SmartMoneyThesisState.Stale,
            liveOiChange24hPct: null,
            scaleTpWithStop: true,
            uiTp1TriggerPct: 1.2m,
            uiTp2TrailPct: 1m,
            uiTakeProfitPct: 3m,
            config: new SmartMoneyDynamicStopConfig());

        Assert.Equal(3.0m, r.VolBasePct);
        Assert.Equal(1.8m, r.Tp1TriggerPct);
        Assert.Equal(1.35m, r.Tp2TrailPct);
        Assert.Equal(4.5m, r.TakeProfitPct);
    }

    [Fact]
    public void SmartMoneyMarkSampleRing_RangePct_UsesWindow()
    {
        var ring = new SmartMoneyMarkSampleRing(32);
        DateTime t0 = new DateTime(2026, 8, 14, 8, 0, 0, DateTimeKind.Utc);
        for (int i = 0; i < 12; i++)
        {
            decimal mark = 100m + i;
            ring.Record(t0.AddSeconds(i * 5), mark, TimeSpan.FromMinutes(20));
        }

        Assert.True(ring.TryGetRangePct(100m, t0.AddMinutes(1), TimeSpan.FromMinutes(20), 12, out decimal range));
        Assert.Equal(11m, range);
    }

    [Fact]
    public void SmartMoneyBreakevenLogic_Floor_IsFeePlusBuffer()
    {
        Assert.Equal(0.13m, SmartMoneyBreakevenLogic.ResolveFloorPct(0.05m, 0.08m));
    }

    [Fact]
    public void SmartMoneyExitLogic_AfterTp1_BreakevenBeatsFullStop()
    {
        SmartMoneyExitDecision decision = SmartMoneyExitLogic.Evaluate(
            SmartMoneyDirection.Long,
            pnlPct: -2.0m,
            entryUtc: DateTime.UtcNow.AddHours(-1),
            nowUtc: DateTime.UtcNow,
            new SmartMoneyExitOptions
            {
                StopLossPct = 2m,
                TakeProfitPct = 10m,
                MaxHoldHours = 48,
                Tp1Done = true,
                Tp1VolumePct = 50m,
                Tp1TriggerPct = 1.2m,
                BreakevenFloorPct = 0.13m
            });

        Assert.NotNull(decision);
        Assert.Contains("breakeven buffer", decision.Reason);
    }

    [Fact]
    public void SmartMoneyExitLogic_AfterTp1_HoldsAboveBreakevenFloor()
    {
        SmartMoneyExitDecision decision = SmartMoneyExitLogic.Evaluate(
            SmartMoneyDirection.Long,
            pnlPct: 1.0m,
            entryUtc: DateTime.UtcNow.AddHours(-1),
            nowUtc: DateTime.UtcNow,
            new SmartMoneyExitOptions
            {
                StopLossPct = 2m,
                TakeProfitPct = 10m,
                MaxHoldHours = 48,
                Tp1Done = true,
                Tp1VolumePct = 50m,
                Tp1TriggerPct = 1.2m,
                Tp2TrailingPct = 2m,
                PeakPnlPct = 1.2m,
                BreakevenFloorPct = 0.13m
            });

        Assert.Null(decision);
    }

    [Fact]
    public void SmartMoneyChopExitLogic_FiresWhenRangeBelowFracAndNotIntact()
    {
        DateTime clock = new DateTime(2026, 8, 15, 6, 0, 0, DateTimeKind.Utc);
        Assert.True(SmartMoneyChopExitLogic.ShouldExit(
            clock,
            clock.AddMinutes(21),
            chopMinutes: 20,
            rangePct: 0.40m,
            volBasePct: 3m,
            chopRangeFrac: 0.25m,
            SmartMoneyThesisState.Fading));
        Assert.False(SmartMoneyChopExitLogic.ShouldExit(
            clock,
            clock.AddMinutes(21),
            chopMinutes: 20,
            rangePct: 0.40m,
            volBasePct: 3m,
            chopRangeFrac: 0.25m,
            SmartMoneyThesisState.Intact));
        Assert.False(SmartMoneyChopExitLogic.ShouldExit(
            clock,
            clock.AddMinutes(10),
            chopMinutes: 20,
            rangePct: 0.40m,
            volBasePct: 3m,
            chopRangeFrac: 0.25m,
            SmartMoneyThesisState.Fading));
    }

    [Fact]
    public void SmartMoneyChopExitLogic_DoesNotStartClockWhileStale()
    {
        DateTime now = new DateTime(2026, 8, 17, 6, 0, 0, DateTimeKind.Utc);
        Assert.Equal(default, SmartMoneyChopExitLogic.ResolveClockUtc(default, SmartMoneyThesisState.Stale, now));
        DateTime armed = SmartMoneyChopExitLogic.ResolveClockUtc(default, SmartMoneyThesisState.Fading, now);
        Assert.Equal(now, armed);
        Assert.Equal(armed, SmartMoneyChopExitLogic.ResolveClockUtc(armed, SmartMoneyThesisState.Stale, now.AddMinutes(5)));
        Assert.False(SmartMoneyChopExitLogic.ShouldExit(
            default,
            now.AddMinutes(21),
            chopMinutes: 20,
            rangePct: 0.26m,
            volBasePct: 1.2m,
            chopRangeFrac: 0.25m,
            SmartMoneyThesisState.Stale,
            chopMinRangePct: 0.50m));
        Assert.False(SmartMoneyChopExitLogic.ShouldExit(
            now,
            now.AddMinutes(10),
            chopMinutes: 20,
            rangePct: 0.26m,
            volBasePct: 1.2m,
            chopRangeFrac: 0.25m,
            SmartMoneyThesisState.Fading,
            chopMinRangePct: 0.50m));
    }

    [Fact]
    public void SmartMoneyChopExitLogic_RangeFloorBeatsTightQuarterR()
    {
        DateTime clock = new DateTime(2026, 8, 17, 6, 0, 0, DateTimeKind.Utc);
        DateTime due = clock.AddMinutes(21);
        Assert.Equal(0.50m, SmartMoneyChopExitLogic.ResolveRangeLimitPct(1.2m, 0.25m, 0.50m));
        Assert.Equal(0.75m, SmartMoneyChopExitLogic.ResolveRangeLimitPct(3m, 0.25m, 0.50m));
        Assert.True(SmartMoneyChopExitLogic.ShouldExit(
            clock, due, 20, 0.40m, 1.2m, 0.25m, SmartMoneyThesisState.Fading, 0.50m));
        Assert.False(SmartMoneyChopExitLogic.ShouldExit(
            clock, due, 20, 0.55m, 1.2m, 0.25m, SmartMoneyThesisState.Fading, 0.50m));
        Assert.True(SmartMoneyChopExitLogic.ShouldExit(
            clock, due, 20, 0.26m, 1.2m, 0.25m, SmartMoneyThesisState.Fading, 0m));
    }

    [Fact]
    public void SmartMoneyExitLogic_Chop_TriggersBeforeMaxHold()
    {
        DateTime now = DateTime.UtcNow;
        SmartMoneyExitDecision decision = SmartMoneyExitLogic.Evaluate(
            SmartMoneyDirection.Long,
            pnlPct: 0.1m,
            entryUtc: now.AddMinutes(-25),
            nowUtc: now,
            new SmartMoneyExitOptions
            {
                StopLossPct = 4m,
                TakeProfitPct = 10m,
                MaxHoldHours = 12,
                ChopMinutes = 20,
                ChopRangePct = 0.40m,
                VolBasePct = 3m,
                ChopRangeFrac = 0.25m,
                ChopMinRangePct = 0.50m,
                ChopClockUtc = now.AddMinutes(-21),
                ThesisState = SmartMoneyThesisState.Fading
            });

        Assert.NotNull(decision);
        Assert.Contains("chop", decision.Reason);
    }

    [Fact]
    public void SmartMoneyExitLogic_Chop_SkipsWhileStaleEvenAfterHold()
    {
        DateTime now = DateTime.UtcNow;
        SmartMoneyExitDecision decision = SmartMoneyExitLogic.Evaluate(
            SmartMoneyDirection.Long,
            pnlPct: 0.1m,
            entryUtc: now.AddMinutes(-25),
            nowUtc: now,
            new SmartMoneyExitOptions
            {
                StopLossPct = 4m,
                TakeProfitPct = 10m,
                MaxHoldHours = 12,
                ChopMinutes = 20,
                ChopRangePct = 0.26m,
                VolBasePct = 1.2m,
                ChopRangeFrac = 0.25m,
                ChopMinRangePct = 0.50m,
                ThesisState = SmartMoneyThesisState.Stale
            });

        Assert.Null(decision);
    }

    [Fact]
    public void SmartMoneyExitOrderLogic_UrgencySlippage_RampsThenCaps()
    {
        TimeSpan chase = TimeSpan.FromSeconds(90);
        Assert.Equal(0.05m, SmartMoneyExitOrderLogic.ResolveUrgencySlippagePct(0.05m, TimeSpan.FromSeconds(10), chase));
        Assert.Equal(0.15m, SmartMoneyExitOrderLogic.ResolveUrgencySlippagePct(0.05m, TimeSpan.FromSeconds(40), chase));
        Assert.Equal(0.30m, SmartMoneyExitOrderLogic.ResolveUrgencySlippagePct(0.05m, TimeSpan.FromSeconds(70), chase));
    }

    [Fact]
    public void SmartMoneyExitOrderLogic_CloseSlice_CapsToBookFrac()
    {
        Assert.Equal(6m, SmartMoneyExitOrderLogic.ResolveCloseSlice(20m, 20m, 0.30m, 1m));
        Assert.Equal(10m, SmartMoneyExitOrderLogic.ResolveCloseSlice(10m, 50m, 0.30m, 1m));
        Assert.Equal(10m, SmartMoneyExitOrderLogic.ResolveCloseSlice(10m, 0m, 0.30m, 1m));
    }

    [Fact]
    public void SmartMoneyAtrRegimeLogic_BlocksWhenRatioAboveMax()
    {
        Assert.True(SmartMoneyAtrRegimeLogic.ShouldBlockEntry(3.0m, 1.0m, 2.5m, out string reason));
        Assert.Contains("ATR regime", reason);
        Assert.False(SmartMoneyAtrRegimeLogic.ShouldBlockEntry(2.0m, 1.0m, 2.5m, out _));
        Assert.False(SmartMoneyAtrRegimeLogic.ShouldBlockEntry(0m, 1.0m, 2.5m, out _));
        Assert.Equal("ATR fail-open candles=12 need=34", SmartMoneyAtrRegimeLogic.FormatFailOpen(12, 34));
        Assert.Equal("ATR 1.40× median (1.20% / 0.86%) pass", SmartMoneyAtrRegimeLogic.FormatPass(1.20m, 0.86m, 1.40m));
    }

    [Fact]
    public void SmartMoneyAtrRegimeLogic_Median_FromSteppedCandles()
    {
        const int n = 50;
        var highs = new decimal[n];
        var lows = new decimal[n];
        var closes = new decimal[n];
        for (int i = 0; i < n; i++)
        {
            decimal tr = i < 40 ? 1m : 4m;
            closes[i] = 100m;
            highs[i] = 100m + tr / 2m;
            lows[i] = 100m - tr / 2m;
        }

        Assert.True(SmartMoneyAtrRegimeLogic.TryCalculateAtrAndMedian(
            highs, lows, closes, period: 5, medianCount: 20, out decimal atr, out decimal median));
        Assert.True(atr > median);
        Assert.True(SmartMoneyAtrRegimeLogic.ShouldBlockEntry(atr, median, 1.5m, out _));
    }

    [Fact]
    public void SmartMoneyExitLogic_DivergenceCollapse_TriggersOnLong()
    {
        var signal = new SmartMoneySignalRecord
        {
            LsRatioTop = 1.04m,
            LsRatioAccounts = 0.95m
        };

        string reason = SmartMoneyExitLogic.TryGetExitReason(
            SmartMoneyDirection.Long,
            pnlPct: 0.5m,
            entryUtc: DateTime.UtcNow.AddHours(-1),
            nowUtc: DateTime.UtcNow,
            stopLossPct: 2m,
            takeProfitPct: 4m,
            maxHoldHours: 48,
            onlyClose: false,
            entrySignal: signal);

        Assert.Equal("divergence collapse", reason);
    }

    [Fact]
    public void SmartMoneyTrailingStopLogic_TriggersAfterPullbackFromPeak()
    {
        decimal peak = SmartMoneyTrailingStopLogic.UpdatePeakPnl(0m, 5m);
        Assert.True(SmartMoneyTrailingStopLogic.ShouldTrigger(peak, 2.5m, 2m));
        Assert.False(SmartMoneyTrailingStopLogic.ShouldTrigger(peak, 3.5m, 2m));
    }

    [Fact]
    public void SmartMoneyExitLogic_TrailingStop_Triggers()
    {
        string reason = SmartMoneyExitLogic.TryGetExitReason(
            SmartMoneyDirection.Long,
            pnlPct: 2.8m,
            entryUtc: DateTime.UtcNow.AddHours(-1),
            nowUtc: DateTime.UtcNow,
            new SmartMoneyExitOptions
            {
                StopLossPct = 2m,
                TakeProfitPct = 10m,
                MaxHoldHours = 48,
                TrailingStopPct = 2m,
                PeakPnlPct = 5m
            });

        Assert.Contains("trailing stop", reason);
    }

    [Fact]
    public void SmartMoneyExitLogic_Tp1_TriggersPartialBeforeTrailing()
    {
        SmartMoneyExitDecision decision = SmartMoneyExitLogic.Evaluate(
            SmartMoneyDirection.Long,
            pnlPct: 2.5m,
            entryUtc: DateTime.UtcNow.AddHours(-1),
            nowUtc: DateTime.UtcNow,
            new SmartMoneyExitOptions
            {
                StopLossPct = 2m,
                TakeProfitPct = 10m,
                MaxHoldHours = 48,
                Tp1VolumePct = 50m,
                Tp1TriggerPct = 2m,
                Tp2TrailingPct = 1m,
                PeakPnlPct = 2.5m,
                Tp1Done = false
            });

        Assert.NotNull(decision);
        Assert.Equal(SmartMoneyExitKind.PartialTp1, decision.Kind);
        Assert.Contains("TP1", decision.Reason);
    }

    [Fact]
    public void SmartMoneyExitLogic_Tp2Trailing_TriggersAfterTp1()
    {
        SmartMoneyExitDecision decision = SmartMoneyExitLogic.Evaluate(
            SmartMoneyDirection.Long,
            pnlPct: 3.5m,
            entryUtc: DateTime.UtcNow.AddHours(-1),
            nowUtc: DateTime.UtcNow,
            new SmartMoneyExitOptions
            {
                StopLossPct = 2m,
                TakeProfitPct = 10m,
                MaxHoldHours = 48,
                Tp1VolumePct = 50m,
                Tp1TriggerPct = 2m,
                Tp2TrailingPct = 1m,
                PeakPnlPct = 5m,
                Tp1Done = true
            });

        Assert.NotNull(decision);
        Assert.Equal(SmartMoneyExitKind.Full, decision.Kind);
        Assert.Contains("TP2 trailing", decision.Reason);
    }

    [Fact]
    public void SmartMoneyStagedExitLogic_ResolveTp1CloseVolume_LeavesRemainder()
    {
        decimal closed = SmartMoneyStagedExitLogic.ResolveTp1CloseVolume(
            openVolume: 10m,
            initialVolume: 10m,
            tp1VolumePct: 50m,
            volumeStep: 0.1m,
            decimalsVolume: 1);

        Assert.Equal(5m, closed);
    }

    [Fact]
    public void SmartMoneyExitLogic_Tp1Disabled_UsesFullTakeProfit()
    {
        string reason = SmartMoneyExitLogic.TryGetExitReason(
            SmartMoneyDirection.Long,
            pnlPct: 4.5m,
            entryUtc: DateTime.UtcNow.AddHours(-1),
            nowUtc: DateTime.UtcNow,
            new SmartMoneyExitOptions
            {
                StopLossPct = 2m,
                TakeProfitPct = 4m,
                MaxHoldHours = 48,
                Tp1VolumePct = 0m,
                Tp1TriggerPct = 2m,
                Tp2TrailingPct = 1m
            });

        Assert.Contains("take profit", reason);
    }

    [Fact]
    public void SmartMoneySmExitLogic_InvalidatesOnLiveDivergenceCollapse()
    {
        // Long: lsTop < 1.05 → collapse
        string reason = SmartMoneySmExitLogic.TryGetInvalidationReason(
            SmartMoneyDirection.Long,
            liveLsTop: 1.02m,
            liveLsAccounts: 1.0m,
            liveComposite: 0.55m,
            exitDivFactor: 0.5m,
            minDivScoreEntry: 0.18m,
            minCompositeExit: 0.30m);

        Assert.Contains("SM exit: divergence collapse", reason);
    }

    [Fact]
    public void SmartMoneySmExitLogic_InvalidatesOnLowComposite()
    {
        // Strong long div (lsTop >> accounts) but composite below floor
        string reason = SmartMoneySmExitLogic.TryGetInvalidationReason(
            SmartMoneyDirection.Long,
            liveLsTop: 1.4m,
            liveLsAccounts: 0.9m,
            liveComposite: 0.20m,
            exitDivFactor: 0.5m,
            minDivScoreEntry: 0.18m,
            minCompositeExit: 0.30m);

        Assert.Contains("SM exit: composite", reason);
    }

    [Fact]
    public void SmartMoneyExitLogic_SmExit_UsesLiveMetricsNotEntry()
    {
        var entrySignal = new SmartMoneySignalRecord
        {
            LsRatioTop = 1.5m,
            LsRatioAccounts = 0.8m
        };

        SmartMoneyExitDecision decision = SmartMoneyExitLogic.Evaluate(
            SmartMoneyDirection.Long,
            pnlPct: 0.5m,
            entryUtc: DateTime.UtcNow.AddHours(-1),
            nowUtc: DateTime.UtcNow,
            new SmartMoneyExitOptions
            {
                StopLossPct = 2m,
                TakeProfitPct = 10m,
                MaxHoldHours = 48,
                SmExitEnabled = true,
                LiveSmMetricsReady = true,
                LiveLsRatioTop = 1.02m,
                LiveLsRatioAccounts = 1.0m,
                LiveCompositeScore = 0.55m,
                SmExitDivFactor = 0.5m,
                SmExitMinDivScore = 0.18m,
                SmExitMinComposite = 0.30m
            },
            entrySignal);

        Assert.NotNull(decision);
        Assert.Equal(SmartMoneyExitKind.Full, decision.Kind);
        Assert.Contains("SM exit", decision.Reason);
    }

    [Fact]
    public void SmartMoneyExitLogic_SmExitDisabled_KeepsLegacyEntryCollapse()
    {
        var entrySignal = new SmartMoneySignalRecord
        {
            LsRatioTop = 1.02m,
            LsRatioAccounts = 1.0m
        };

        string reason = SmartMoneyExitLogic.TryGetExitReason(
            SmartMoneyDirection.Long,
            pnlPct: 0.5m,
            entryUtc: DateTime.UtcNow.AddHours(-1),
            nowUtc: DateTime.UtcNow,
            new SmartMoneyExitOptions
            {
                StopLossPct = 2m,
                TakeProfitPct = 10m,
                MaxHoldHours = 48,
                SmExitEnabled = false
            },
            entrySignal);

        Assert.Equal("divergence collapse", reason);
    }

    [Fact]
    public void SmartMoneyFundingFlipLogic_Long_ExitsWhenFundingTurnsPositive()
    {
        Assert.True(SmartMoneyFundingFlipLogic.ShouldExitOnFundingFlip(
            SmartMoneyDirection.Long,
            entryFundingRate: -0.0002m,
            liveFundingRate: 0.0001m));
    }

    [Fact]
    public void SmartMoneyExitLogic_FundingFlip_Triggers()
    {
        var signal = new SmartMoneySignalRecord { FundingRate = -0.0002m };

        string reason = SmartMoneyExitLogic.TryGetExitReason(
            SmartMoneyDirection.Long,
            pnlPct: 0.5m,
            entryUtc: DateTime.UtcNow.AddHours(-1),
            nowUtc: DateTime.UtcNow,
            new SmartMoneyExitOptions
            {
                StopLossPct = 2m,
                TakeProfitPct = 4m,
                MaxHoldHours = 48,
                FundingFlipExitEnabled = true,
                LiveFundingRate = 0.0001m
            },
            signal);

        Assert.Equal("funding flip", reason);
    }

    [Fact]
    public void SmartMoneyLsRatioNormalizer_ParseBitgetAccountRatio_UsesLongShortField()
    {
        decimal ratio = SmartMoneyLsRatioNormalizer.ParseBitgetAccountRatio(1.4764m, 0.5962m, 0.4038m);
        Assert.Equal(1.4764m, ratio);
    }

    [Fact]
    public void SmartMoneyLsRatioNormalizer_ParseBitgetAccountRatio_FallsBackToComponents()
    {
        decimal ratio = SmartMoneyLsRatioNormalizer.ParseBitgetAccountRatio(0m, 0.5962m, 0.4038m);
        Assert.InRange(ratio, 1.47m, 1.48m);
    }

    [Fact]
    public void SmartMoneyLsRatioNormalizer_ParseBitgetPositionRatio_UsesLongShortField()
    {
        decimal ratio = SmartMoneyLsRatioNormalizer.ParseBitgetPositionRatio(0.9837m, 0.4959m, 0.5041m);
        Assert.Equal(0.9837m, ratio);
    }

    [Fact]
    public void SmartMoneyLsRatioNormalizer_ParseBitgetLongShortRatio_FallsBackToComponents()
    {
        decimal ratio = SmartMoneyLsRatioNormalizer.ParseBitgetLongShortRatio(0m, 0.5735m, 0.4265m);
        Assert.InRange(ratio, 1.34m, 1.35m);
    }

    [Fact]
    public void SmartMoneyCsv_Roundtrip_PreservesFields()
    {
        var original = new SmartMoneySignalRecord
        {
            Symbol = "BTC/USDT",
            ExchangeId = "binance",
            Direction = "Long",
            DivScore = 0.22m,
            LsRatioAccounts = 0.9m,
            LsRatioTop = 1.3m,
            FundingRate = -0.0002m,
            OiChange24hPct = 3.5m,
            CompositeScore = 0.55m,
            MarkPrice = 100000m,
            CreatedAt = new DateTime(2026, 7, 11, 10, 0, 0, DateTimeKind.Utc),
            ValidUntilUtc = new DateTime(2026, 7, 11, 11, 0, 0, DateTimeKind.Utc)
        };

        var lines = SmartMoneySignalCsvWriter.BuildLines(new[] { original });
        var parsed = SmartMoneySignalCsvParser.ParseLines(lines);

        Assert.Single(parsed);
        Assert.Equal(original.Symbol, parsed[0].Symbol);
        Assert.Equal(original.ExchangeId, parsed[0].ExchangeId);
        Assert.Equal(original.Direction, parsed[0].Direction);
        Assert.Equal(original.DivScore, parsed[0].DivScore);
        Assert.Equal(original.CompositeScore, parsed[0].CompositeScore);
        Assert.Equal(original.LsRatioTop, parsed[0].LsRatioTop);
    }

    [Fact]
    public void SmartMoneyConfirmLogic_IncrementsAcrossCycles()
    {
        var state = new SmartMoneyConfirmState();
        var signal = new SmartMoneySignalRecord
        {
            Symbol = "BTC/USDT",
            ExchangeId = "binance",
            Direction = "Long",
            CreatedAt = DateTime.UtcNow
        };

        string key = SmartMoneyConfirmLogic.BuildSignalKey(signal);
        DateTime now = DateTime.UtcNow;

        Assert.Equal(1, SmartMoneyConfirmLogic.RegisterCycle(state, key, now));
        Assert.Equal(2, SmartMoneyConfirmLogic.RegisterCycle(state, key, now.AddSeconds(5)));
        Assert.True(SmartMoneyConfirmLogic.IsReady(state, 2));

        string otherKey = key + ":other";
        Assert.Equal(1, SmartMoneyConfirmLogic.RegisterCycle(state, otherKey, now.AddSeconds(10)));
        Assert.False(SmartMoneyConfirmLogic.IsReady(state, 2));
    }

    [Fact]
    public void SmartMoneyOpenPositionStore_Roundtrip_PreservesPaperFields()
    {
        string botName = "UnitTest_" + Guid.NewGuid().ToString("N");
        try
        {
            DateTime entryUtc = new DateTime(2026, 7, 12, 10, 0, 0, DateTimeKind.Utc);
            var signal = new SmartMoneySignalRecord
            {
                Symbol = "GPS/USDT",
                ExchangeId = "binance",
                Direction = "Long",
                DivScore = 1.28m,
                LsRatioAccounts = 0.9m,
                LsRatioTop = 1.3m,
                FundingRate = 0.00005m,
                OiChange24hPct = 2.5m,
                CompositeScore = 0.58m,
                MarkPrice = 0.01m,
                CreatedAt = entryUtc,
                ValidUntilUtc = entryUtc.AddHours(1)
            };

            var paper = new SmartMoneyPaperPosition
            {
                UniqueComment = "SM_GPS_test",
                Symbol = signal.Symbol,
                ExchangeId = signal.ExchangeId,
                Direction = SmartMoneyDirection.Long,
                EntryPrice = 0.01041m,
                Volume = 0.5m,
                InitialVolume = 1m,
                Tp1Done = true,
                EntryUtc = entryUtc,
                EntrySignal = signal,
                CompositeScoreAtEntry = 0.58m,
                DivScoreAtEntry = 1.28m,
                VolBaseStopPct = 2.4m,
                TpRPct = 2.4m,
                ChopClockUtc = entryUtc.AddMinutes(8)
            };

            Assert.True(SmartMoneyOpenPositionStore.TrySave(paper, 1.5m, botName));
            Assert.True(SmartMoneyOpenPositionStore.TryLoad(botName, out SmartMoneyPaperPosition loaded, out decimal peakPnl));
            Assert.Equal(paper.UniqueComment, loaded.UniqueComment);
            Assert.Equal(paper.EntryPrice, loaded.EntryPrice);
            Assert.Equal(0.5m, loaded.Volume);
            Assert.Equal(1m, loaded.InitialVolume);
            Assert.True(loaded.Tp1Done);
            Assert.Equal(1.5m, peakPnl);
            Assert.Equal(signal.LsRatioTop, loaded.EntrySignal.LsRatioTop);
            Assert.Equal(2.4m, loaded.VolBaseStopPct);
            Assert.Equal(2.4m, loaded.TpRPct);
            Assert.Equal(entryUtc.AddMinutes(8), loaded.ChopClockUtc);
            Assert.False(loaded.IsLive);
        }
        finally
        {
            SmartMoneyOpenPositionStore.TryClear(botName);
        }
    }

    [Fact]
    public void SmartMoneyOpenPositionStore_Roundtrip_PreservesLiveFlag()
    {
        string botName = "UnitTestLive_" + Guid.NewGuid().ToString("N");
        try
        {
            DateTime entryUtc = new DateTime(2026, 8, 29, 10, 0, 0, DateTimeKind.Utc);
            var paper = new SmartMoneyPaperPosition
            {
                UniqueComment = "SM_BEAT_live",
                Symbol = "BEAT/USDT",
                ExchangeId = "binance",
                Direction = SmartMoneyDirection.Long,
                EntryPrice = 1.2m,
                Volume = 10m,
                InitialVolume = 10m,
                EntryUtc = entryUtc,
                IsLive = true
            };

            Assert.True(SmartMoneyOpenPositionStore.TrySave(paper, 0m, botName));
            Assert.True(SmartMoneyOpenPositionStore.TryLoad(botName, out SmartMoneyPaperPosition loaded, out _));
            Assert.True(loaded.IsLive);
            Assert.True(SmartMoneyLiveOpenStoreLogic.ShouldSkipPaperRestore(loaded.IsLive));
            Assert.True(SmartMoneyLiveOpenStoreLogic.ShouldWarnFlattenOnExchange(
                isLive: true,
                alreadyInOpenSlots: false,
                foundInJournal: false));
            Assert.False(SmartMoneyLiveOpenStoreLogic.ShouldWarnFlattenOnExchange(
                isLive: true,
                alreadyInOpenSlots: true,
                foundInJournal: false));
        }
        finally
        {
            SmartMoneyOpenPositionStore.TryClear(botName);
        }
    }

    [Fact]
    public void SmartMoneyConfirmLogThrottle_OnePerMinute()
    {
        DateTime now = new DateTime(2026, 8, 29, 12, 0, 0, DateTimeKind.Utc);
        Assert.True(SmartMoneyConfirmLogThrottle.ShouldEmit(DateTime.MinValue, now, 60));
        Assert.False(SmartMoneyConfirmLogThrottle.ShouldEmit(now, now.AddSeconds(59), 60));
        Assert.True(SmartMoneyConfirmLogThrottle.ShouldEmit(now, now.AddSeconds(60), 60));
    }

    [Fact]
    public void SmartMoneyReentryGuard_BlocksUntilCooldownExpires()
    {
        var map = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        DateTime now = new DateTime(2026, 7, 11, 12, 0, 0, DateTimeKind.Utc);

        SmartMoneyReentryGuard.RegisterClose(map, "ETH/USDT", "binance", now, cooldownMinutes: 60);
        Assert.True(SmartMoneyReentryGuard.IsBlocked(map, "ETH/USDT", "binance", now.AddMinutes(30), out _));
        Assert.False(SmartMoneyReentryGuard.IsBlocked(map, "ETH/USDT", "binance", now.AddMinutes(61), out _));
        Assert.False(SmartMoneyReentryGuard.IsBlocked(map, "ETH/USDT", "bybit", now.AddMinutes(30), out _));

        SmartMoneyReentryGuard.Prune(map, now.AddMinutes(61));
        Assert.Empty(map);
    }

    [Fact]
    public void SmartMoneyReentryStore_Roundtrip_PrunesExpired()
    {
        string botName = "UnitTest_reentry_" + Guid.NewGuid().ToString("N");
        try
        {
            DateTime now = DateTime.UtcNow;
            string liveKey = SmartMoneyReentryGuard.BuildReentryKey("INJ/USDT", "binance");
            string expiredKey = SmartMoneyReentryGuard.BuildReentryKey("KAITO/USDT", "binance");
            var map = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase)
            {
                [liveKey] = now.AddMinutes(120),
                [expiredKey] = now.AddMinutes(-1)
            };

            Assert.True(SmartMoneyReentryStore.TrySave(map, botName));

            var loaded = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
            Assert.True(SmartMoneyReentryStore.TryLoad(loaded, botName));
            Assert.True(loaded.ContainsKey(liveKey));
            Assert.False(loaded.ContainsKey(expiredKey));
            Assert.True(loaded[liveKey] > now);

            var onlyExpired = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase)
            {
                [expiredKey] = now.AddMinutes(-5)
            };
            Assert.True(SmartMoneyReentryStore.TrySave(onlyExpired, botName));

            var empty = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
            Assert.False(SmartMoneyReentryStore.TryLoad(empty, botName));
            Assert.Empty(empty);
        }
        finally
        {
            SmartMoneyReentryStore.TryClear(botName);
        }
    }

    [Fact]
    public void SmartMoneyOpenEntryGuard_BlocksDuplicateBaseCoinAcrossExchanges()
    {
        var openCoins = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "BTC" };
        Assert.True(SmartMoneyOpenEntryGuard.CoinAlreadyHasOpenPosition("BTC/USDT", openCoins));
        Assert.False(SmartMoneyOpenEntryGuard.CoinAlreadyHasOpenPosition("ETH/USDT", openCoins));
    }

    [Fact]
    public void SmartMoneyEntryValidation_RejectsStaleCsvSignal()
    {
        var csv = new SmartMoneySignalRecord
        {
            Symbol = "BTC/USDT",
            ExchangeId = "binance",
            Direction = "Long",
            CreatedAt = DateTime.UtcNow.AddMinutes(-20)
        };

        Assert.False(SmartMoneyEntryValidationLogic.IsSignalFresh(csv, DateTime.UtcNow, maxAgeMinutes: 10));
    }

    [Fact]
    public void SmartMoneyEntryValidation_RejectsLiveDirectionMismatch()
    {
        var csv = new SmartMoneySignalRecord
        {
            Symbol = "BTC/USDT",
            ExchangeId = "binance",
            Direction = "Long",
            CreatedAt = DateTime.UtcNow
        };

        var live = new FundingMetricsRow
        {
            ExchangeId = "binance",
            Symbol = "BTC/USDT",
            MarkPrice = 100000m,
            OpenInterest = 100m,
            FundingRate = 0.0001m,
            LsRatioTop = 0.8m,
            LsRatioAccounts = 1.2m
        };

        var result = SmartMoneyEntryValidationLogic.ValidateLiveEntry(
            csv,
            live,
            new SmartMoneyDivergenceConfig(),
            minCompositeScore: 0.45m,
            DateTime.UtcNow,
            maxSignalAgeMinutes: 10);

        Assert.False(result.IsValid);
        Assert.Contains("direction mismatch", result.BlockReason);
    }

    [Fact]
    public void SmartMoneyDivergence_CompositeScore_InRange()
    {
        decimal composite = SmartMoneyDivergenceLogic.CalculateCompositeScore(
            SmartMoneyDirection.Long,
            divScore: 0.36m,
            fundingRate: -0.0002m,
            oiChange24hPct: 5m,
            new SmartMoneyDivergenceConfig());

        Assert.InRange(composite, 0.45m, 1m);
    }

    [Fact]
    public void SmartMoneyTelegramMessages_FormatPaperClosed_ContainsKeyFields()
    {
        var row = new SmartMoneyTradeHistoryRow
        {
            Symbol = "GPS/USDT",
            ExchangeId = "binance",
            Direction = "Long",
            EntryPrice = 0.01041m,
            ExitPrice = 0.01052m,
            PnlPct = 1.06m,
            PnlUsdt = 0.11m,
            ExitReason = "take profit 1.06%",
            HoldMinutes = 18m
        };

        string message = SmartMoneyTelegramMessages.FormatPaperClosed(row);

        Assert.Contains("[PAPER] CLOSED", message);
        Assert.Contains("GPS/USDT", message);
        Assert.Contains("take profit 1.06%", message);
    }

    [Theory]
    [InlineData(SmartMoneyTelegramLevels.PaperCloseOnly, SmartMoneyTelegramEventKind.PaperClose, true)]
    [InlineData(SmartMoneyTelegramLevels.PaperCloseOnly, SmartMoneyTelegramEventKind.PaperOpen, false)]
    [InlineData(SmartMoneyTelegramLevels.PaperTrades, SmartMoneyTelegramEventKind.PaperOpen, true)]
    [InlineData(SmartMoneyTelegramLevels.AllTrades, SmartMoneyTelegramEventKind.LiveOpen, true)]
    [InlineData(SmartMoneyTelegramLevels.AllTrades, SmartMoneyTelegramEventKind.ConfirmProgress, false)]
    [InlineData(SmartMoneyTelegramLevels.AllEvents, SmartMoneyTelegramEventKind.ConfirmProgress, true)]
    [InlineData(SmartMoneyTelegramLevels.Off, SmartMoneyTelegramEventKind.PaperClose, false)]
    public void SmartMoneyTelegramLevels_ShouldNotify_FiltersByLevel(
        string level,
        SmartMoneyTelegramEventKind kind,
        bool expected)
    {
        Assert.Equal(expected, SmartMoneyTelegramLevels.ShouldNotify(level, kind));
    }

    [Fact]
    public void SmartMoneyTradeHistory_Roundtrip_PreservesFields()
    {
        var row = new SmartMoneyTradeHistoryRow
        {
            UniqueComment = "SM_BTC_test",
            Symbol = "BTC/USDT",
            ExchangeId = "binance",
            Direction = "Long",
            OpenTimeUtc = new DateTime(2026, 7, 11, 10, 0, 0, DateTimeKind.Utc),
            CloseTimeUtc = new DateTime(2026, 7, 11, 12, 0, 0, DateTimeKind.Utc),
            HoldMinutes = 120m,
            Volume = 0.01m,
            EntryPrice = 100000m,
            ExitPrice = 102000m,
            PnlPct = 2m,
            PnlUsdt = 20m,
            CompositeAtEntry = 0.55m,
            DivAtEntry = 0.22m,
            FundingAtEntry = -0.0001m,
            ExitReason = "take profit 2.00%",
            IsPaper = true
        };

        string line = SmartMoneyTradeHistoryStore.FormatRow(row);
        Assert.True(SmartMoneyTradeHistoryStore.TryParseFormattedRow(line, out SmartMoneyTradeHistoryRow parsed));
        Assert.Equal(row.UniqueComment, parsed.UniqueComment);
        Assert.Equal(row.Symbol, parsed.Symbol);
        Assert.Equal(row.PnlPct, parsed.PnlPct);
        Assert.Equal(row.ExitReason, parsed.ExitReason);
    }

    [Fact]
    public void SmartMoneyTradeHistory_AllowsRemainderAfterTp1_SameComment()
    {
        string dir = Path.Combine(Path.GetTempPath(), "sm_th_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            DateTime openUtc = new DateTime(2026, 8, 16, 5, 0, 0, DateTimeKind.Utc);
            DateTime tp1Utc = new DateTime(2026, 8, 16, 5, 40, 0, DateTimeKind.Utc);
            DateTime closeUtc = new DateTime(2026, 8, 16, 6, 10, 0, DateTimeKind.Utc);
            var tp1 = CreateSmartMoneyHistoryRow("SM_INJ_test", "TP1 50% @ +1,11%", openUtc, tp1Utc);
            var remainder = CreateSmartMoneyHistoryRow("SM_INJ_test", "TP2 trailing 0.80%", openUtc, closeUtc);

            Assert.True(SmartMoneyTradeHistoryStore.IsPartialTp1Exit(tp1.ExitReason));
            Assert.False(SmartMoneyTradeHistoryStore.IsPartialTp1Exit(remainder.ExitReason));
            Assert.True(SmartMoneyTradeHistoryStore.TryAppend(tp1, dir));
            Assert.False(SmartMoneyTradeHistoryStore.IsUniqueCommentArchived("SM_INJ_test", dir));
            Assert.True(SmartMoneyTradeHistoryStore.TryAppend(remainder, dir));
            Assert.True(SmartMoneyTradeHistoryStore.IsUniqueCommentArchived("SM_INJ_test", dir));
            Assert.False(SmartMoneyTradeHistoryStore.TryAppend(remainder, dir));

            List<SmartMoneyTradeHistoryRow> rows = SmartMoneyTradeHistoryStore.ReadAll(dir);
            Assert.Equal(2, rows.Count);
            Assert.Equal("TP1 50% @ +1,11%", rows[0].ExitReason);
            Assert.Equal("TP2 trailing 0.80%", rows[1].ExitReason);
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, true);
            }
        }
    }

    private static SmartMoneyTradeHistoryRow CreateSmartMoneyHistoryRow(
        string uniqueComment,
        string exitReason,
        DateTime openUtc,
        DateTime closeUtc)
    {
        return new SmartMoneyTradeHistoryRow
        {
            UniqueComment = uniqueComment,
            Symbol = "INJ/USDT",
            ExchangeId = "binance",
            Direction = "Long",
            OpenTimeUtc = openUtc,
            CloseTimeUtc = closeUtc,
            HoldMinutes = (decimal)(closeUtc - openUtc).TotalMinutes,
            Volume = 1m,
            EntryPrice = 10m,
            ExitPrice = 10.1m,
            PnlPct = 1m,
            PnlUsdt = 0.1m,
            CompositeAtEntry = 0.7m,
            DivAtEntry = 0.3m,
            FundingAtEntry = -0.0001m,
            ExitReason = exitReason,
            IsPaper = true
        };
    }

    [Fact]
    public void SmartMoneyOpenSelection_SelectToOpen_RespectsCoinLimitsAndMaxPositions()
    {
        var signals = new[]
        {
            new SmartMoneySignalRecord { Symbol = "BTC/USDT", ExchangeId = "binance", Direction = "Long", CompositeScore = 0.9m },
            new SmartMoneySignalRecord { Symbol = "ETH/USDT", ExchangeId = "binance", Direction = "Long", CompositeScore = 0.8m },
            new SmartMoneySignalRecord { Symbol = "SOL/USDT", ExchangeId = "bybit", Direction = "Long", CompositeScore = 0.7m }
        };

        var candidates = signals.Select((s, i) => new SmartMoneyOpenCandidate
        {
            Signal = s,
            ExchangeIndex = i % 2,
            CompositeScore = s.CompositeScore,
            BaseCoin = FundingSymbolNormalizer.BaseCoinFromSymbol(s.Symbol),
            Priority = new CarryTradeOpenPriorityResult { TotalScore = 0, Mode = CarryTradeOpenPriorityModes.Off }
        }).ToList();

        List<SmartMoneyOpenCandidate> selected = SmartMoneyOpenSelection.SelectToOpen(
            candidates,
            CarryTradeOpenPriorityModes.Off,
            maxScoreExclusive: 6,
            oneCoinPerExchange: false,
            oneCoinGlobal: false,
            maxOpenPositions: 2,
            openPositionKeys: Array.Empty<string>());

        Assert.Equal(2, selected.Count);
    }

    [Fact]
    public void SmartMoneyVolumeLogic_Contracts_UsesVolumeStep()
    {
        decimal volume = SmartMoneyVolumeLogic.ResolveVolume(new SmartMoneyVolumeRequest
        {
            VolumeType = "Contracts",
            VolumeValue = 1.23m,
            PriceBestAsk = 100m,
            VolumeStep = 0.1m,
            DecimalsVolume = 1
        });

        Assert.Equal(1.2m, volume);
    }

    [Fact]
    public void SmartMoneyUniverseResolver_RequiresMinExchanges()
    {
        var tradable = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["binance"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "BTCUSDT", "ETHUSDT", "SOLUSDT" },
            ["bybit"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "BTCUSDT", "ETHUSDT" },
            ["okx"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "BTC-USDT-SWAP", "DOGE-USDT-SWAP" }
        };

        List<string> min2 = SmartMoneyUniverseResolver.Resolve(tradable, minExchanges: 2, skipTradFi: false, tradFiCoinsCsv: string.Empty);
        Assert.Equal(2, min2.Count);
        Assert.Contains("BTC/USDT", min2);
        Assert.Contains("ETH/USDT", min2);
        Assert.DoesNotContain("SOL/USDT", min2);
        Assert.DoesNotContain("DOGE/USDT", min2);
    }

    [Fact]
    public void SmartMoneyUniverseResolver_MarketSymbolToStandard_OkxSwap()
    {
        Assert.Equal("BTC/USDT", SmartMoneyUniverseResolver.MarketSymbolToStandard("okx", "BTC-USDT-SWAP"));
        Assert.Equal("ETH/USDT", SmartMoneyUniverseResolver.MarketSymbolToStandard("binance", "ETHUSDT"));
    }

    [Fact]
    public void SmartMoneyLightMetricsFetcher_FilterUniverse_FailOpenWithoutLightData()
    {
        var universe = new List<string> { "BTC/USDT", "ETH/USDT" };
        var snapshots = new Dictionary<string, SmartMoneyLightSnapshot>(StringComparer.OrdinalIgnoreCase);

        List<string> filtered = SmartMoneyLightMetricsFetcher.FilterUniverse(
            universe,
            snapshots,
            minOpenInterestUsdt: 5_000_000m,
            minVolume24hUsdt: 0m,
            failOpenWithoutLightData: true);

        Assert.Equal(2, filtered.Count);
    }

    [Fact]
    public void SmartMoneyLightMetricsFetcher_FilterUniverse_AppliesOiAndVolume()
    {
        var universe = new List<string> { "BTC/USDT", "ETH/USDT", "SOL/USDT" };
        var snapshots = new Dictionary<string, SmartMoneyLightSnapshot>(StringComparer.OrdinalIgnoreCase)
        {
            ["BTC/USDT"] = new SmartMoneyLightSnapshot { MaxOpenInterestUsdt = 10_000_000m, MaxVolume24hUsdt = 50_000_000m, ExchangeCount = 2 },
            ["ETH/USDT"] = new SmartMoneyLightSnapshot { MaxOpenInterestUsdt = 1_000_000m, MaxVolume24hUsdt = 50_000_000m, ExchangeCount = 2 },
            ["SOL/USDT"] = new SmartMoneyLightSnapshot { MaxOpenInterestUsdt = 8_000_000m, MaxVolume24hUsdt = 100_000m, ExchangeCount = 2 }
        };

        List<string> filtered = SmartMoneyLightMetricsFetcher.FilterUniverse(
            universe,
            snapshots,
            minOpenInterestUsdt: 5_000_000m,
            minVolume24hUsdt: 1_000_000m,
            failOpenWithoutLightData: false);

        Assert.Single(filtered);
        Assert.Equal("BTC/USDT", filtered[0]);
    }

    [Theory]
    [InlineData("SM_BTC_20260712_120000000_001", true)]
    [InlineData("SmartMoneyDiv", true)]
    [InlineData("carry_long", false)]
    [InlineData("", false)]
    public void SmartMoneyPositionCommentLogic_IsOwned_DetectsPrefixes(string comment, bool expected)
    {
        Assert.Equal(expected, SmartMoneyPositionCommentLogic.IsOwned(comment));
    }

    [Fact]
    public void SmartMoneyOpeningInProgressLogic_TimesOutAfter120Seconds()
    {
        DateTime started = new DateTime(2026, 7, 13, 10, 0, 0, DateTimeKind.Utc);
        Assert.False(SmartMoneyOpeningInProgressLogic.IsTimedOut(started, started.AddSeconds(119)));
        Assert.True(SmartMoneyOpeningInProgressLogic.IsTimedOut(started, started.AddSeconds(120)));
    }

    [Fact]
    public void SmartMoneyOpeningInProgressLogic_ShouldMonitorOpeningState()
    {
        Assert.True(SmartMoneyOpeningInProgressLogic.ShouldMonitorOpeningState("Opening"));
        Assert.True(SmartMoneyOpeningInProgressLogic.ShouldMonitorOpeningState("OpeningFail"));
        Assert.False(SmartMoneyOpeningInProgressLogic.ShouldMonitorOpeningState("Open"));
    }

    [Fact]
    public void SmartMoneyExitOrderLogic_TryCalculateCloseLimitPrice_UsesCloseSlippage()
    {
        Assert.True(SmartMoneyExitOrderLogic.TryCalculateCloseLimitPrice(
            isLongPosition: true,
            bestBid: 100m,
            bestAsk: 101m,
            closeSlippagePercent: 0.5m,
            priceStep: 0.1m,
            priceDecimals: 1,
            out decimal longClose));
        Assert.Equal(99.5m, longClose);

        Assert.True(SmartMoneyExitOrderLogic.TryCalculateCloseLimitPrice(
            isLongPosition: false,
            bestBid: 100m,
            bestAsk: 101m,
            closeSlippagePercent: 0.5m,
            priceStep: 0.001m,
            priceDecimals: 3,
            out decimal shortClose));
        Assert.Equal(101.505m, shortClose);
    }

    [Fact]
    public void SmartMoneyExitOrderLogic_ShouldRepriceClose_RespectsIntervalAndPriceMove()
    {
        DateTime t0 = new DateTime(2026, 7, 16, 10, 0, 0, DateTimeKind.Utc);
        Assert.True(SmartMoneyExitOrderLogic.ShouldRepriceClose(
            hasActiveCloseOrder: false,
            activeOrderPrice: 0m,
            newLimitPrice: 100m,
            priceStep: 0.1m,
            lastRepriceUtc: DateTime.MinValue,
            nowUtc: t0,
            repriceInterval: TimeSpan.FromSeconds(3)));

        Assert.False(SmartMoneyExitOrderLogic.ShouldRepriceClose(
            hasActiveCloseOrder: true,
            activeOrderPrice: 100m,
            newLimitPrice: 100.05m,
            priceStep: 0.1m,
            lastRepriceUtc: t0,
            nowUtc: t0.AddSeconds(1),
            repriceInterval: TimeSpan.FromSeconds(3)));

        Assert.True(SmartMoneyExitOrderLogic.ShouldRepriceClose(
            hasActiveCloseOrder: true,
            activeOrderPrice: 100m,
            newLimitPrice: 99.8m,
            priceStep: 0.1m,
            lastRepriceUtc: t0,
            nowUtc: t0.AddSeconds(3),
            repriceInterval: TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public void SmartMoneyExitOrderLogic_ShouldUseMarketClose_OnlyForceOrChaseTimeout()
    {
        Assert.True(SmartMoneyExitOrderLogic.ShouldUseMarketClose(true, false, true));
        Assert.True(SmartMoneyExitOrderLogic.ShouldUseMarketClose(false, true, true));
        Assert.False(SmartMoneyExitOrderLogic.ShouldUseMarketClose(false, true, false));
        Assert.False(SmartMoneyExitOrderLogic.ShouldUseMarketClose(false, false, true));

        DateTime started = new DateTime(2026, 7, 16, 10, 0, 0, DateTimeKind.Utc);
        Assert.False(SmartMoneyExitOrderLogic.IsChaseTimedOut(
            started, started.AddSeconds(89), TimeSpan.FromSeconds(90)));
        Assert.True(SmartMoneyExitOrderLogic.IsChaseTimedOut(
            started, started.AddSeconds(90), TimeSpan.FromSeconds(90)));
    }

    [Fact]
    public void SmartMoneyExitOrderLogic_IsLivePositionStillOpen()
    {
        Assert.True(SmartMoneyExitOrderLogic.IsLivePositionStillOpen("Open", 1m));
        Assert.True(SmartMoneyExitOrderLogic.IsLivePositionStillOpen("Closing", 1m));
        Assert.True(SmartMoneyExitOrderLogic.IsLivePositionStillOpen("Done", 1m));
        Assert.False(SmartMoneyExitOrderLogic.IsLivePositionStillOpen("Done", 0m));
        Assert.False(SmartMoneyExitOrderLogic.IsLivePositionStillOpen("Deleted", 1m));
        Assert.False(SmartMoneyExitOrderLogic.IsLivePositionStillOpen("Open", 0m));
    }

    [Fact]
    public void SmartMoneyLiveRestoreLogic_BuildSignalSymbol_FromSecurityName()
    {
        Assert.Equal("BTC/USDT", SmartMoneyLiveRestoreLogic.BuildSignalSymbol("BTCUSDT", ".P, USDT"));
        Assert.Equal("ETH/USDT", SmartMoneyLiveRestoreLogic.BuildSignalSymbol("ETH-USDT-SWAP", ".P, -USDT-SWAP, USDT"));
    }

    [Fact]
    public void SmartMoneyLiveRestoreLogic_IsRestorableLivePosition_IncludesClosingRemainder()
    {
        Assert.True(SmartMoneyLiveRestoreLogic.IsRestorableLivePosition("Open", 1m));
        Assert.True(SmartMoneyLiveRestoreLogic.IsRestorableLivePosition("Closing", 86.3m));
        Assert.True(SmartMoneyLiveRestoreLogic.IsRestorableLivePosition("ClosingFail", 1m));
        Assert.False(SmartMoneyLiveRestoreLogic.IsRestorableLivePosition("Opening", 1m));
        Assert.True(SmartMoneyLiveRestoreLogic.IsRestorableLivePosition("Done", 1m));
        Assert.False(SmartMoneyLiveRestoreLogic.IsRestorableLivePosition("Done", 0m));
        Assert.False(SmartMoneyLiveRestoreLogic.IsRestorableLivePosition("Closing", 0m));
    }

    [Fact]
    public void SmartMoneyLiveRestoreLogic_BlockClear_WhenJournalOrBoardResidual()
    {
        Assert.True(SmartMoneyLiveRestoreLogic.ShouldBlockClearOpenState(1m, boardKnown: true, boardAbsQty: 0m));
        Assert.True(SmartMoneyLiveRestoreLogic.ShouldBlockClearOpenState(0m, boardKnown: false, boardAbsQty: 0m));
        Assert.True(SmartMoneyLiveRestoreLogic.ShouldBlockClearOpenState(0m, boardKnown: true, boardAbsQty: 150m));
        Assert.False(SmartMoneyLiveRestoreLogic.ShouldBlockClearOpenState(0m, boardKnown: true, boardAbsQty: 0m));
        Assert.Equal(150m, SmartMoneyLiveRestoreLogic.SumBoardAbsQty(
            "ACEUSDT",
            new[] { ("ACEUSDT", 127.94m), ("ACEUSDT_LONG", 22.06m) }));
        Assert.False(SmartMoneyLiveOpenStoreLogic.ShouldWipeStoreWhenPersistEmpty(paperMode: false));
        Assert.True(SmartMoneyLiveOpenStoreLogic.ShouldWipeStoreWhenPersistEmpty(paperMode: true));
    }

    [Fact]
    public void SmartMoneyLiveRestoreLogic_IsTp1Remainder_FromCloseSignalOrPartialVolume()
    {
        Assert.True(SmartMoneyLiveRestoreLogic.IsTp1Remainder(70m, 66m, "SmartMoneyTp1"));
        Assert.True(SmartMoneyLiveRestoreLogic.IsTp1Remainder(2021m, 1650m, "SmartMoneyTp1"));
        Assert.True(SmartMoneyLiveRestoreLogic.IsTp1Remainder(172.6m, 86.3m, null));
        Assert.False(SmartMoneyLiveRestoreLogic.IsTp1Remainder(70m, 70m, "SmartMoneyClose"));
        Assert.False(SmartMoneyLiveRestoreLogic.IsTp1Remainder(70m, 0m, "SmartMoneyTp1"));
    }

    [Fact]
    public void SmartMoneyLiveRestoreLogic_ResolveRestoredInitialVolume_KeepsMaxAfterTp1()
    {
        Assert.Equal(70m, SmartMoneyLiveRestoreLogic.ResolveRestoredInitialVolume(70m, 66m));
        Assert.Equal(32m, SmartMoneyLiveRestoreLogic.ResolveRestoredInitialVolume(32m, 32m));
        Assert.Equal(16m, SmartMoneyLiveRestoreLogic.ResolveRestoredInitialVolume(0m, 16m));
    }

    [Fact]
    public void SmartMoneyScreenerProvisionLogic_ScreenerAlreadyHasCoin_MatchesBinanceSymbol()
    {
        var names = new[] { "BTCUSDT", "ETHUSDT" };
        Assert.True(SmartMoneyScreenerProvisionLogic.ScreenerAlreadyHasCoin(
            names, "BTC", "binance", "BTCUSDT", ".P, USDT"));
        Assert.False(SmartMoneyScreenerProvisionLogic.ScreenerAlreadyHasCoin(
            names, "SOL", "binance", "BTCUSDT", ".P, USDT"));
    }

    [Fact]
    public void SmartMoneyScreenerProvisionLogic_TryFindSecurityForCoin_RespectsClassFilter()
    {
        var catalog = new[]
        {
            ("BTCUSDT", "FUT"),
            ("BTCUSDT", "SPOT")
        };

        var match = SmartMoneyScreenerProvisionLogic.TryFindSecurityForCoin(
            catalog,
            "BTC",
            "binance",
            "BTCUSDT",
            ".P, USDT",
            "FUT");

        Assert.NotNull(match);
        Assert.Equal("FUT", match.Value.NameClass);
    }

    [Fact]
    public void SmartMoneyScreenerProvisionLogic_GetListedSecurityState_DetectsInactive()
    {
        var entries = new[]
        {
            ("BTCUSDT", true),
            ("ZROUSDT", false)
        };

        Assert.Equal(
            SmartMoneyScreenerProvisionLogic.ListedSecurityState.Inactive,
            SmartMoneyScreenerProvisionLogic.GetListedSecurityState(
                entries, "ZRO", "binance", "BTCUSDT", ".P, USDT"));
        Assert.Equal(
            SmartMoneyScreenerProvisionLogic.ListedSecurityState.Active,
            SmartMoneyScreenerProvisionLogic.GetListedSecurityState(
                entries, "BTC", "binance", "BTCUSDT", ".P, USDT"));
        Assert.Equal(
            SmartMoneyScreenerProvisionLogic.ListedSecurityState.Missing,
            SmartMoneyScreenerProvisionLogic.GetListedSecurityState(
                entries, "SOL", "binance", "BTCUSDT", ".P, USDT"));
    }

    [Fact]
    public void SmartMoneyScreenerProvisionLogic_NeedsTabReload_AfterInactiveActivate()
    {
        Assert.True(SmartMoneyScreenerProvisionLogic.NeedsTabReloadAfterListChange(
            securitiesChanged: 1,
            SmartMoneyScreenerProvisionLogic.ListedSecurityState.Inactive,
            tabExists: false));
        Assert.True(SmartMoneyScreenerProvisionLogic.NeedsTabReloadAfterListChange(
            securitiesChanged: 0,
            SmartMoneyScreenerProvisionLogic.ListedSecurityState.Active,
            tabExists: false));
        Assert.False(SmartMoneyScreenerProvisionLogic.NeedsTabReloadAfterListChange(
            securitiesChanged: 0,
            SmartMoneyScreenerProvisionLogic.ListedSecurityState.Missing,
            tabExists: false));
    }

    [Fact]
    public void SmartMoneyScreenerProvisionLogic_ScreenerSupportsExchange_MatchesServerAndTabs()
    {
        Assert.True(SmartMoneyScreenerProvisionLogic.ScreenerSupportsExchange(
            "Binance Futures", "Binance", Array.Empty<string>(), "binance"));
        Assert.True(SmartMoneyScreenerProvisionLogic.ScreenerSupportsExchange(
            string.Empty,
            string.Empty,
            new[] { "Bybit Futures" },
            "bybit"));
        Assert.False(SmartMoneyScreenerProvisionLogic.ScreenerSupportsExchange(
            "Binance Futures", "Binance", Array.Empty<string>(), "bybit"));
    }

    [Fact]
    public void CarryTradeOiCascadeExitLogic_ShouldForceExit_LongLeg()
    {
        bool exit = CarryTradeOiCascadeExitLogic.ShouldForceExit(
            filterEnabled: true,
            dropThresholdPct: 15m,
            longKnown: true,
            oiChangeLongPct: -20m,
            shortKnown: false,
            oiChangeShortPct: 0m,
            lookbackLabel: "за 1h",
            out string reason);

        Assert.True(exit);
        Assert.Contains("OI long", reason);
        Assert.Contains("за 1h", reason);
    }

    [Fact]
    public void CarryTradeOiCascadeExitLogic_ShouldForceExit_ShortLeg()
    {
        bool exit = CarryTradeOiCascadeExitLogic.ShouldForceExit(
            filterEnabled: true,
            dropThresholdPct: 15m,
            longKnown: false,
            oiChangeLongPct: 0m,
            shortKnown: true,
            oiChangeShortPct: -18m,
            lookbackLabel: "since entry",
            out string reason);

        Assert.True(exit);
        Assert.Contains("OI short", reason);
        Assert.Contains("since entry", reason);
    }

    [Fact]
    public void CarryTradeOiCascadeExitLogic_FailOpen_NoBaseline()
    {
        bool exit = CarryTradeOiCascadeExitLogic.ShouldForceExit(
            filterEnabled: true,
            dropThresholdPct: 15m,
            longKnown: false,
            oiChangeLongPct: 0m,
            shortKnown: false,
            oiChangeShortPct: 0m,
            lookbackLabel: "за 1h",
            out string reason);

        Assert.False(exit);
        Assert.Empty(reason);
    }

    [Fact]
    public void CarryTradeDebugLogGate_LegacyIndependentOfDebug()
    {
        Assert.True(CarryTradeDebugLogGate.ShouldLogDebug(true));
        Assert.False(CarryTradeDebugLogGate.ShouldLogDebug(false));
        Assert.True(CarryTradeDebugLogGate.ShouldLogLegacyDebug(true));
        Assert.False(CarryTradeDebugLogGate.ShouldLogLegacyDebug(false));
        // Variant A: legacy does not require debug
        Assert.True(CarryTradeDebugLogGate.ShouldLogLegacyDebug(true));
        Assert.False(CarryTradeDebugLogGate.ShouldLogDebug(false));
    }

    [Fact]
    public void CarryTradeOiCascadeExitLogic_IsWithinPostOpenGrace_OpeningOrFreshEntry()
    {
        DateTime now = new DateTime(2026, 7, 14, 3, 55, 11, DateTimeKind.Utc);
        Assert.True(CarryTradeOiCascadeExitLogic.IsWithinPostOpenGrace(
            openingInProgress: true,
            entryTimeUtc: DateTime.MinValue,
            nowUtc: now));
        // Missing EntryTime → fail-safe grace (иначе OI рубит open в ту же секунду).
        Assert.True(CarryTradeOiCascadeExitLogic.IsWithinPostOpenGrace(
            openingInProgress: false,
            entryTimeUtc: DateTime.MinValue,
            nowUtc: now));
        Assert.True(CarryTradeOiCascadeExitLogic.IsWithinPostOpenGrace(
            openingInProgress: false,
            entryTimeUtc: now.AddSeconds(-30),
            nowUtc: now));
        Assert.False(CarryTradeOiCascadeExitLogic.IsWithinPostOpenGrace(
            openingInProgress: false,
            entryTimeUtc: now.AddMinutes(-5),
            nowUtc: now));
    }

    [Fact]
    public void CarryTradeOiCascadeExitLogic_DefersUntilFirstSettlement()
    {
        Assert.True(CarryTradeOiCascadeExitLogic.ShouldDeferOiExitUntilFirstSettlement(
            oiExitTriggered: true, fundingSettlementCount: 0));
        Assert.False(CarryTradeOiCascadeExitLogic.ShouldDeferOiExitUntilFirstSettlement(
            oiExitTriggered: true, fundingSettlementCount: 1));
        Assert.False(CarryTradeOiCascadeExitLogic.ShouldApplyOiCascadeExit(
            oiExitTriggered: true, fundingSettlementCount: 0));
        Assert.True(CarryTradeOiCascadeExitLogic.ShouldApplyOiCascadeExit(
            oiExitTriggered: true, fundingSettlementCount: 1));
        Assert.False(CarryTradeOiCascadeExitLogic.ShouldApplyOiCascadeExit(
            oiExitTriggered: false, fundingSettlementCount: 0));
    }

    [Fact]
    public void CarryTradeOiCascade_EntryBaselineAndEntryFilter()
    {
        Assert.Null(CarryTradeOiCascadeExitLogic.ChangePctFromBaseline(100m, 0m));
        Assert.Equal(-20m, CarryTradeOiCascadeExitLogic.ChangePctFromBaseline(80m, 100m));
        Assert.Equal(0m, CarryTradeOiCascadeExitLogic.ChangePctFromBaseline(100m, 100m));

        Assert.Equal("since entry", CarryTradeOiCascadeExitLogic.FormatLookbackLabel(true, 1));
        Assert.Equal("за 1h", CarryTradeOiCascadeExitLogic.FormatLookbackLabel(false, 1));

        Assert.True(CarryTradeOiCascadeExitLogic.ShouldBlockEntry(
            filterEnabled: true,
            dropThresholdPct: 15m,
            longKnown: true,
            oiChangeLongPct: -16.8m,
            shortKnown: false,
            oiChangeShortPct: 0m,
            lookbackHours: 1,
            out string entryReason));
        Assert.Contains("OI long", entryReason);

        Assert.False(CarryTradeOiCascadeExitLogic.ShouldForceExit(
            filterEnabled: true,
            dropThresholdPct: 15m,
            longKnown: true,
            oiChangeLongPct: 0m,
            shortKnown: false,
            oiChangeShortPct: 0m,
            lookbackLabel: "since entry",
            out _));
    }

    [Fact]
    public void TradeHistoryArchiveLogic_ClassifiesOiCascade_NotUnknownOrHold()
    {
        Assert.Equal(
            CarryTradeTradeHistoryArchiveLogic.ExitKindOiCascade,
            CarryTradeTradeHistoryArchiveLogic.ClassifyExitKind(
                "OI short -27.6% за 1h ≤ -15.0% (каскад)",
                tradingExitArmed: false,
                fundingSettlementCount: 0));
        Assert.Equal(
            CarryTradeTradeHistoryArchiveLogic.ExitKindOiCascade,
            CarryTradeTradeHistoryArchiveLogic.ClassifyExitKind(
                "OI long -15.4% за 1h ≤ -15.0% (каскад)",
                tradingExitArmed: false,
                fundingSettlementCount: 1));
        Assert.Equal(
            CarryTradeTradeHistoryArchiveLogic.ExitKindOrphanRecovery,
            CarryTradeTradeHistoryArchiveLogic.ClassifyExitKind(
                "recovery single-leg orphan",
                tradingExitArmed: false,
                fundingSettlementCount: 0));
        Assert.Equal(
            CarryTradeTradeHistoryArchiveLogic.ExitKindArmedProfit,
            CarryTradeTradeHistoryArchiveLogic.ClassifyExitKind(
                "PNL_trading=0.1450 USDT > 0 (armed, до :50 UTC)",
                tradingExitArmed: true,
                fundingSettlementCount: 9));
    }

    [Fact]
    public void CarryTradeCoinCloseReentryLogic_CooldownAndMaxEntries()
    {
        var closes = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        var opens = new Dictionary<string, List<DateTime>>(StringComparer.OrdinalIgnoreCase);
        DateTime t0 = new DateTime(2026, 7, 18, 8, 0, 0, DateTimeKind.Utc);

        CarryTradeCoinCloseReentryLogic.RegisterOpen(opens, "VANRY", t0);
        CarryTradeCoinCloseReentryLogic.RegisterOpen(opens, "VANRY", t0.AddHours(1));
        Assert.True(CarryTradeCoinCloseReentryLogic.IsBlocked(
            closes, opens, "VANRY", t0.AddHours(2),
            cooldownMinutes: 90, maxEntriesPer24h: 2, out string reasonMax));
        Assert.Contains("лимит", reasonMax, StringComparison.OrdinalIgnoreCase);

        CarryTradeCoinCloseReentryLogic.RegisterClose(closes, "TLM", t0, cooldownMinutes: 90);
        Assert.True(CarryTradeCoinCloseReentryLogic.IsBlocked(
            closes, opens, "TLM", t0.AddMinutes(30),
            cooldownMinutes: 90, maxEntriesPer24h: 2, out string reasonCd));
        Assert.Contains("cooldown", reasonCd, StringComparison.OrdinalIgnoreCase);
        Assert.False(CarryTradeCoinCloseReentryLogic.IsBlocked(
            closes, opens, "TLM", t0.AddMinutes(91),
            cooldownMinutes: 90, maxEntriesPer24h: 2, out _));
    }

    [Fact]
    public void TradFiSessionClock_EquityRth_AndCommodityWeekday()
    {
        // Friday 2026-07-17 14:00 ET = 18:00 UTC — inside RTH with buffers 5/30.
        DateTime friMid = new DateTime(2026, 7, 17, 18, 0, 0, DateTimeKind.Utc);
        Assert.True(TradFiSessionClock.IsUsEquityRegularSession(friMid, 5, 30, out _));
        Assert.True(TradFiSessionClock.IsCommodityWeekdaySession(friMid, out _));

        // Near close: 15:40 ET = 19:40 UTC with buffer 30 → blocked.
        DateTime nearClose = new DateTime(2026, 7, 17, 19, 40, 0, DateTimeKind.Utc);
        Assert.False(TradFiSessionClock.IsUsEquityRegularSession(nearClose, 5, 30, out string nearReason));
        Assert.Contains("close", nearReason, StringComparison.OrdinalIgnoreCase);

        // Saturday — weekend for both.
        DateTime sat = new DateTime(2026, 7, 18, 18, 0, 0, DateTimeKind.Utc);
        Assert.False(TradFiSessionClock.IsUsEquityRegularSession(sat, 5, 30, out _));
        Assert.False(TradFiSessionClock.IsCommodityWeekdaySession(sat, out _));

        // US holiday 2026-07-03.
        DateTime holiday = new DateTime(2026, 7, 3, 18, 0, 0, DateTimeKind.Utc);
        Assert.False(TradFiSessionClock.IsUsEquityRegularSession(holiday, 5, 30, out string holReason));
        Assert.Contains("holiday", holReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TradFiTradabilityGate_CanEnter_AndHalt()
    {
        DateTime friMid = new DateTime(2026, 7, 17, 18, 0, 0, DateTimeKind.Utc);
        Assert.True(TradFiTradabilityGate.CanEnterTradFi(
            skipTradFiPerps: false,
            isTradFiCoin: true,
            isCommodity: false,
            nowUtc: friMid,
            bufferAfterOpenMinutes: 5,
            bufferBeforeCloseMinutes: 30,
            openTradFiCount: 0,
            maxTradFiOpenPositions: 1,
            otherOpenPairsCount: 0,
            blockTradFiWhenAnyOpen: true,
            longExchangeId: "binance",
            shortExchangeId: "bybit",
            out _));

        Assert.False(TradFiTradabilityGate.CanEnterTradFi(
            skipTradFiPerps: false,
            isTradFiCoin: true,
            isCommodity: false,
            nowUtc: friMid,
            bufferAfterOpenMinutes: 5,
            bufferBeforeCloseMinutes: 30,
            openTradFiCount: 1,
            maxTradFiOpenPositions: 1,
            otherOpenPairsCount: 0,
            blockTradFiWhenAnyOpen: true,
            longExchangeId: "binance",
            shortExchangeId: "bybit",
            out string maxReason));
        Assert.Contains("max open", maxReason, StringComparison.OrdinalIgnoreCase);

        Assert.False(TradFiTradabilityGate.CanEnterTradFi(
            skipTradFiPerps: false,
            isTradFiCoin: true,
            isCommodity: false,
            nowUtc: friMid,
            bufferAfterOpenMinutes: 5,
            bufferBeforeCloseMinutes: 30,
            openTradFiCount: 0,
            maxTradFiOpenPositions: 1,
            otherOpenPairsCount: 1,
            blockTradFiWhenAnyOpen: true,
            longExchangeId: "binance",
            shortExchangeId: "bybit",
            out string otherReason));
        Assert.Contains("other pairs", otherReason, StringComparison.OrdinalIgnoreCase);

        // Live TradFi: blockTradFiWhenAnyOpen=false — crypto open не блокирует.
        Assert.True(TradFiTradabilityGate.CanEnterTradFi(
            skipTradFiPerps: false,
            isTradFiCoin: true,
            isCommodity: false,
            nowUtc: friMid,
            bufferAfterOpenMinutes: 5,
            bufferBeforeCloseMinutes: 30,
            openTradFiCount: 0,
            maxTradFiOpenPositions: 1,
            otherOpenPairsCount: 3,
            blockTradFiWhenAnyOpen: false,
            longExchangeId: "binance",
            shortExchangeId: "bybit",
            out _));

        Assert.True(TradFiCoinRegistry.IsCommodityTradFi("XAU"));
        Assert.False(TradFiCoinRegistry.IsCommodityTradFi("TSLA"));

        DateTime haltSince = friMid.AddMinutes(-5);
        Assert.True(TradFiTradabilityGate.ShouldForceCloseOnHalt(
            isTradFiOpen: true,
            haltForceCloseEnabled: true,
            longBookOk: false,
            shortBookOk: true,
            haltSinceUtc: haltSince,
            nowUtc: friMid,
            haltForceCloseMinutes: 3,
            out string haltReason));
        Assert.Contains("tradfi-halt", haltReason, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(
            CarryTradeTradeHistoryArchiveLogic.ExitKindTradFiHalt,
            CarryTradeTradeHistoryArchiveLogic.ClassifyExitKind(
                "tradfi-halt force-close: book/offline ≥3m",
                tradingExitArmed: false,
                fundingSettlementCount: 0));
    }

    [Fact]
    public void TradFiExchangeSessionMap_AndActivBookGate()
    {
        DateTime friMid = new DateTime(2026, 7, 17, 18, 0, 0, DateTimeKind.Utc);
        DateTime friNight = new DateTime(2026, 7, 18, 2, 0, 0, DateTimeKind.Utc); // Fri 22:00 ET

        Assert.Equal("binance", TradFiExchangeSessionMap.NormalizeExchangeKey("BinanceFutures"));
        Assert.Equal(
            TradFiExchangeSessionKind.UsEquityRth,
            TradFiExchangeSessionMap.ResolveKind("binance", isCommodity: false));
        Assert.Equal(
            TradFiExchangeSessionKind.AlwaysOpen,
            TradFiExchangeSessionMap.ResolveKind("okx", isCommodity: false));

        // Equity Fri mid: US RTH + both exchanges OK.
        Assert.True(TradFiExchangeSessionMap.AreBothExchangesInSession(
            "binance", "okx", isCommodity: false, friMid, 5, 30, out _));

        // Commodity Fri night: US weekday OK, but binance commodity is WeekdayEt (OK);
        // if long is UsEquityRth-only unknown exchange → block.
        Assert.True(TradFiSessionClock.IsCommodityWeekdaySession(friNight, out _));
        Assert.False(TradFiExchangeSessionMap.IsExchangeInSession(
            "unknown-ex", isCommodity: true, friNight, 5, 30, out string unkReason));
        Assert.Contains("tradfi-ex-session", unkReason, StringComparison.OrdinalIgnoreCase);

        // Commodity Fri night on okx+bitget AlwaysOpen → OK after US weekday.
        Assert.True(TradFiTradabilityGate.CanEnterTradFi(
            skipTradFiPerps: false,
            isTradFiCoin: true,
            isCommodity: true,
            nowUtc: friNight,
            bufferAfterOpenMinutes: 5,
            bufferBeforeCloseMinutes: 30,
            openTradFiCount: 0,
            maxTradFiOpenPositions: 1,
            otherOpenPairsCount: 0,
            blockTradFiWhenAnyOpen: true,
            longExchangeId: "okx",
            shortExchangeId: "bitget",
            out _));

        // Equity Fri night: US RTH fails first.
        Assert.False(TradFiTradabilityGate.CanEnterTradFi(
            skipTradFiPerps: false,
            isTradFiCoin: true,
            isCommodity: false,
            nowUtc: friNight,
            bufferAfterOpenMinutes: 5,
            bufferBeforeCloseMinutes: 30,
            openTradFiCount: 0,
            maxTradFiOpenPositions: 1,
            otherOpenPairsCount: 0,
            blockTradFiWhenAnyOpen: true,
            longExchangeId: "okx",
            shortExchangeId: "bitget",
            out string equityNightReason));
        Assert.Contains("tradfi-session", equityNightReason, StringComparison.OrdinalIgnoreCase);

        Assert.False(TradFiTradabilityGate.ShouldBlockByLegsNotActivAndBook(
            isTradFiCoin: true,
            longIsActiv: true,
            shortIsActiv: true,
            longStateUnknown: false,
            shortStateUnknown: false,
            longBookOk: true,
            shortBookOk: true,
            out _));
        Assert.True(TradFiTradabilityGate.ShouldBlockByLegsNotActivAndBook(
            isTradFiCoin: true,
            longIsActiv: false,
            shortIsActiv: true,
            longStateUnknown: false,
            shortStateUnknown: false,
            longBookOk: true,
            shortBookOk: true,
            out string activReason));
        Assert.Contains("Activ+book", activReason, StringComparison.OrdinalIgnoreCase);
        Assert.False(TradFiTradabilityGate.ShouldBlockByLegsNotActivAndBook(
            isTradFiCoin: true,
            longIsActiv: false,
            shortIsActiv: true,
            longStateUnknown: true,
            shortStateUnknown: false,
            longBookOk: true,
            shortBookOk: true,
            out _));
        Assert.True(TradFiTradabilityGate.IsTabBookOk(1m, 2m));
        Assert.False(TradFiTradabilityGate.IsTabBookOk(0m, 2m));
    }

    [Fact]
    public void TradFiSkipParamLogic_OnOff_AndLegacyTrueFalse()
    {
        Assert.True(TradFiSkipParamLogic.IsSkipOn("On"));
        Assert.False(TradFiSkipParamLogic.IsSkipOn("Off"));
        Assert.True(TradFiSkipParamLogic.IsSkipOn("True"));
        Assert.False(TradFiSkipParamLogic.IsSkipOn("False"));
        Assert.True(TradFiSkipParamLogic.IsSkipOn(null));
        Assert.True(TradFiSkipParamLogic.IsSkipOn(""));
    }

    [Fact]
    public void TradFiTradabilityGate_BlocksLegNotTrading()
    {
        Assert.False(TradFiTradabilityGate.ShouldBlockByLegNotTrading(
            isTradFiCoin: true, longLegClosed: false, shortLegClosed: false, out _));
        Assert.True(TradFiTradabilityGate.ShouldBlockByLegNotTrading(
            isTradFiCoin: true, longLegClosed: true, shortLegClosed: false, out string reason));
        Assert.Contains("long", reason, StringComparison.OrdinalIgnoreCase);
        Assert.True(TradFiTradabilityGate.ShouldBlockByLegNotTrading(
            isTradFiCoin: true, longLegClosed: false, shortLegClosed: true, out string reasonShort));
        Assert.Contains("short", reasonShort, StringComparison.OrdinalIgnoreCase);
        Assert.False(TradFiTradabilityGate.ShouldBlockByLegNotTrading(
            isTradFiCoin: false, longLegClosed: true, shortLegClosed: true, out _));
    }

    [Fact]
    public void TradFiPairPurgeLogic_PreservesOpenAndArmed()
    {
        var pairs = new List<CarryTradePair>
        {
            new CarryTradePair { SecurityName = "TSLA", HasOpenPosition = true, PosLong = 1 },
            new CarryTradePair { SecurityName = "NVDA", TradingExitArmed = true },
            new CarryTradePair { SecurityName = "AMAT" },
            new CarryTradePair { SecurityName = "BTC" }
        };
        var tradFi = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "TSLA", "NVDA", "AMAT" };

        int removed = TradFiPairPurgeLogic.RemoveTradFiPairsFromList(pairs, tradFi, out int preserved);
        Assert.Equal(1, removed);
        Assert.Equal(2, preserved);
        Assert.Equal(3, pairs.Count);
        Assert.Contains(pairs, p => p.SecurityName == "TSLA");
        Assert.Contains(pairs, p => p.SecurityName == "NVDA");
        Assert.Contains(pairs, p => p.SecurityName == "BTC");
        Assert.DoesNotContain(pairs, p => p.SecurityName == "AMAT");
    }

    [Fact]
    public void TradeHistoryStore_ParsesExtendedColumns_AndLegacy27()
    {
        string legacy =
            "COIN_20260718_000000000_1,COIN,BINANCE,BYBIT," +
            "2026-07-18T00:00:00.0000000Z,2026-07-18T01:00:00.0000000Z," +
            "60,1,0.05,0.001,0.1,0,,1,1,1,1,1,0.1,0.2,0.3,0.4,2,1,ArmedProfit,ok,0";
        Assert.True(CarryTradeTradeHistoryStore.TryParseRow(legacy, out CarryTradeTradeHistoryRow oldRow));
        Assert.Equal(0.05m, oldRow.EntryPnlPct);
        Assert.False(oldRow.IsTradFi);
        Assert.Equal(DateTime.MinValue, oldRow.TimeArmedUtc);

        var row = new CarryTradeTradeHistoryRow
        {
            UniqueComment = "COIN_20260718_000000000_2",
            Coin = "COIN",
            LongExchange = "BINANCE",
            ShortExchange = "BYBIT",
            OpenTimeUtc = new DateTime(2026, 7, 18, 0, 0, 0, DateTimeKind.Utc),
            CloseTimeUtc = new DateTime(2026, 7, 18, 2, 0, 0, DateTimeKind.Utc),
            HoldMinutes = 120,
            Volume = 1,
            EntryPnlPct = 0.12m,
            SpreadFund = 0.001m,
            PriceSpreadPct = 0.2m,
            HasBookLiquidity = true,
            EntryPriceLong = 1,
            EntryPriceShort = 1,
            ExitPriceLong = 1.01m,
            ExitPriceShort = 0.99m,
            PnlTradingUsdt = 0.01m,
            PnlFundingUsdt = 0.02m,
            PnlTotalUsdt = 0.03m,
            RoiPercent = 0.5m,
            FundingSettlementCount = 1,
            TradingExitArmed = true,
            ExitKind = "ArmedProfit",
            ExitReasonDetail = "PNL_trading>0",
            IsPaper = false,
            TimeArmedUtc = new DateTime(2026, 7, 18, 1, 0, 0, DateTimeKind.Utc),
            LsAccountsShort = 0.75m,
            IsTradFi = true,
            IsBestPnlEntry = true,
            PriceSpreadClosePct = 1.5m
        };

        // Format via round-trip: write/parse using private Format through TryAppend in temp dir
        string dir = Path.Combine(Path.GetTempPath(), "carry_th_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            Assert.True(CarryTradeTradeHistoryStore.TryAppend(row, dir));
            var all = CarryTradeTradeHistoryStore.ReadAll(dir);
            Assert.Single(all);
            Assert.Equal(0.12m, all[0].EntryPnlPct);
            Assert.Equal(0.75m, all[0].LsAccountsShort);
            Assert.True(all[0].IsTradFi);
            Assert.True(all[0].IsBestPnlEntry);
            Assert.Equal(1.5m, all[0].PriceSpreadClosePct);
            Assert.Equal(row.TimeArmedUtc, all[0].TimeArmedUtc.ToUniversalTime());
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void TradeHistoryArchiveLogic_ResolveCloseTime_FixesZeroHoldWithSettlements()
    {
        var entry = new DateTime(2026, 7, 7, 23, 55, 7, DateTimeKind.Utc);
        var bogusClose = entry;
        var now = entry.AddHours(5);
        DateTime resolved = CarryTradeTradeHistoryArchiveLogic.ResolveCloseTimeUtc(
            entry,
            bogusClose,
            closingSinceUtc: entry.AddHours(4).AddMinutes(50),
            nowUtc: now,
            fundingSettlementCount: 5);
        Assert.True(resolved > entry);
        Assert.True(CarryTradeTradeHistoryArchiveLogic.CalculateHoldMinutes(entry, resolved) >= 290m);
    }

    [Fact]
    public void TradeHistoryArchiveLogic_ResolveCloseTime_KeepsValidJournalClose()
    {
        var entry = new DateTime(2026, 7, 7, 15, 55, 6, DateTimeKind.Utc);
        var close = new DateTime(2026, 7, 9, 8, 55, 9, DateTimeKind.Utc);
        DateTime resolved = CarryTradeTradeHistoryArchiveLogic.ResolveCloseTimeUtc(
            entry, close, DateTime.MinValue, close.AddMinutes(1), fundingSettlementCount: 10);
        Assert.Equal(close, resolved);
    }

    [Fact]
    public void CarryTradeRecoveryCloseLogic_ShouldForceCloseSingleLeg()
    {
        Assert.True(CarryTradeRecoveryCloseLogic.ShouldForceCloseSingleLeg(true, posLong: 551, posShort: 0));
        Assert.True(CarryTradeRecoveryCloseLogic.ShouldForceCloseSingleLeg(true, posLong: 0, posShort: 552));
        Assert.False(CarryTradeRecoveryCloseLogic.ShouldForceCloseSingleLeg(true, posLong: 551, posShort: 552));
        Assert.False(CarryTradeRecoveryCloseLogic.ShouldForceCloseSingleLeg(false, posLong: 551, posShort: 0));
    }

    [Fact]
    public void CarryTradeRecoveryCloseLogic_DeferSingleLeg_WhenRebound()
    {
        Assert.True(CarryTradeRecoveryCloseLogic.ShouldDeferSingleLegForceClose(true, true));
        Assert.False(CarryTradeRecoveryCloseLogic.ShouldDeferSingleLegForceClose(true, false));
        Assert.False(CarryTradeRecoveryCloseLogic.ShouldDeferSingleLegForceClose(false, true));
    }

    [Fact]
    public void CarryTradeRecoveryCloseLogic_MissingSideExchangeResidual()
    {
        Assert.True(CarryTradeRecoveryCloseLogic.HasMissingSideExchangeResidual(
            posLong: 875, posShort: 0, longPortfolioResidual: 0m, shortPortfolioResidual: 1160m));
        Assert.False(CarryTradeRecoveryCloseLogic.HasMissingSideExchangeResidual(
            posLong: 875, posShort: 0, longPortfolioResidual: 1160m, shortPortfolioResidual: 0m));
        Assert.False(CarryTradeRecoveryCloseLogic.HasMissingSideExchangeResidual(
            posLong: 875, posShort: 876, longPortfolioResidual: 0m, shortPortfolioResidual: 1160m));
        Assert.True(CarryTradeRecoveryCloseLogic.ShouldBlockClearBothGoneForExchangeResidual(true));
        Assert.False(CarryTradeRecoveryCloseLogic.ShouldBlockClearBothGoneForExchangeResidual(false));
    }

    [Fact]
    public void CarryTradeRecoveryCloseLogic_KeepOwnership_ResidualOrFreshBothLegs()
    {
        DateTime now = new DateTime(2026, 7, 14, 3, 55, 11, DateTimeKind.Utc);
        Assert.True(CarryTradeRecoveryCloseLogic.ShouldKeepPairOwnershipAfterCloseAttempt(
            closeOrdersSentOk: true,
            residualLiveLegsFound: true,
            expectBothLegs: true,
            closingSinceUtc: now,
            nowUtc: now));
        Assert.True(CarryTradeRecoveryCloseLogic.ShouldKeepPairOwnershipAfterCloseAttempt(
            closeOrdersSentOk: true,
            residualLiveLegsFound: false,
            expectBothLegs: true,
            closingSinceUtc: now,
            nowUtc: now.AddSeconds(5)));
        Assert.False(CarryTradeRecoveryCloseLogic.ShouldKeepPairOwnershipAfterCloseAttempt(
            closeOrdersSentOk: true,
            residualLiveLegsFound: false,
            expectBothLegs: true,
            closingSinceUtc: now,
            nowUtc: now.AddSeconds(20)));
        Assert.False(CarryTradeRecoveryCloseLogic.ShouldKeepPairOwnershipAfterCloseAttempt(
            closeOrdersSentOk: true,
            residualLiveLegsFound: false,
            expectBothLegs: false,
            closingSinceUtc: now,
            nowUtc: now));
        // Journal already Done — do not wait 15s grace (OI cascade ALICE 15.08).
        Assert.False(CarryTradeRecoveryCloseLogic.ShouldKeepPairOwnershipAfterCloseAttempt(
            closeOrdersSentOk: true,
            residualLiveLegsFound: false,
            expectBothLegs: true,
            closingSinceUtc: now,
            nowUtc: now.AddSeconds(5),
            journalHasRecoverableLegs: false));
    }

    [Fact]
    public void CarryTradeRecoveryCloseLogic_ArchiveOnIntegrityBothGone_RealCloseOnly()
    {
        DateTime entry = new DateTime(2026, 8, 14, 19, 55, 43, DateTimeKind.Utc);
        DateTime closing = new DateTime(2026, 8, 15, 2, 30, 11, DateTimeKind.Utc);
        Assert.True(CarryTradeRecoveryCloseLogic.ShouldArchiveOnIntegrityBothGone(
            "ALICE_20260814_195543332_2033",
            openingInProgress: false,
            closing,
            "OI long -15,2% за 1h ≤ -15,0% (каскад)",
            entry));
        Assert.False(CarryTradeRecoveryCloseLogic.ShouldArchiveOnIntegrityBothGone(
            uniqueComment: "",
            openingInProgress: false,
            closing,
            "OI cascade",
            entry));
        Assert.False(CarryTradeRecoveryCloseLogic.ShouldArchiveOnIntegrityBothGone(
            "ALICE_20260814_195543332_2033",
            openingInProgress: true,
            closing,
            "OI cascade",
            entry));
        Assert.True(CarryTradeRecoveryCloseLogic.ShouldArchiveOnIntegrityBothGone(
            "ALICE_20260814_195543332_2033",
            openingInProgress: false,
            DateTime.MinValue,
            lastCloseReason: "",
            entry));
    }

    [Fact]
    public void TradFiTradabilityGate_CanEnter_SingleExchange_AndHalt()
    {
        DateTime friMid = new DateTime(2026, 7, 17, 18, 0, 0, DateTimeKind.Utc);
        Assert.True(TradFiTradabilityGate.CanEnterTradFi(
            skipTradFiPerps: false,
            isTradFiCoin: true,
            isCommodity: false,
            nowUtc: friMid,
            bufferAfterOpenMinutes: 5,
            bufferBeforeCloseMinutes: 30,
            openTradFiCount: 0,
            maxTradFiOpenPositions: 1,
            otherOpenPairsCount: 0,
            blockTradFiWhenAnyOpen: false,
            longExchangeId: "binance",
            shortExchangeId: "binance",
            out _));

        Assert.False(TradFiTradabilityGate.CanEnterTradFi(
            skipTradFiPerps: true,
            isTradFiCoin: true,
            isCommodity: false,
            nowUtc: friMid,
            bufferAfterOpenMinutes: 5,
            bufferBeforeCloseMinutes: 30,
            openTradFiCount: 0,
            maxTradFiOpenPositions: 1,
            otherOpenPairsCount: 0,
            blockTradFiWhenAnyOpen: false,
            longExchangeId: "binance",
            shortExchangeId: "binance",
            out string skipReason));
        Assert.Contains("Skip", skipReason, StringComparison.OrdinalIgnoreCase);

        Assert.True(TradFiTradabilityGate.ShouldForceCloseOnHalt(
            isTradFiOpen: true,
            haltForceCloseEnabled: true,
            longBookOk: false,
            shortBookOk: false,
            haltSinceUtc: friMid.AddMinutes(-5),
            nowUtc: friMid,
            haltForceCloseMinutes: 3,
            out _));
    }

    [Fact]
    public void SmartMoneyTradFiLogic_CanEnter_AndFilterManual()
    {
        DateTime friMid = new DateTime(2026, 7, 17, 18, 0, 0, DateTimeKind.Utc);
        Assert.True(SmartMoneyTradFiLogic.CanEnter(
            skipTradFi: false,
            isTradFiCoin: true,
            baseCoin: "AAPL",
            exchangeId: "binance",
            nowUtc: friMid,
            bufferAfterOpenMinutes: 5,
            bufferBeforeCloseMinutes: 30,
            openTradFiCount: 0,
            maxTradFiOpenPositions: 1,
            out _));

        Assert.False(SmartMoneyTradFiLogic.CanEnter(
            skipTradFi: false,
            isTradFiCoin: true,
            baseCoin: "AAPL",
            exchangeId: "binance",
            nowUtc: friMid,
            bufferAfterOpenMinutes: 5,
            bufferBeforeCloseMinutes: 30,
            openTradFiCount: 1,
            maxTradFiOpenPositions: 1,
            out string maxReason));
        Assert.Contains("max open", maxReason, StringComparison.OrdinalIgnoreCase);

        List<string> filtered = SmartMoneyTradFiLogic.FilterOutTradFiCoins(
            new[] { "BTC/USDT", "AAPL/USDT", "ETH/USDT" },
            skipTradFi: true,
            TradFiCoinRegistry.DefaultTradFiCoins,
            null);
        Assert.Contains("BTC/USDT", filtered);
        Assert.Contains("ETH/USDT", filtered);
        Assert.DoesNotContain(filtered, s => s.StartsWith("AAPL", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void TradFiCoinRegistry_BuildAutoUpdateCsv_IncludesUnhAndSorted()
    {
        string csv = TradFiCoinRegistry.BuildAutoUpdateCsv("UNH", new[] { "APP" });
        Assert.Contains("UNH", csv, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("APP", csv, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("AAPL", csv, StringComparison.OrdinalIgnoreCase);
        Assert.True(TradFiCoinRegistry.IsCommodityTradFi("XAU"));
        Assert.False(TradFiCoinRegistry.IsCommodityTradFi("AAPL"));
    }

    [Fact]
    public void OiSnapshotStore_TryRecordAndGetChangePct_1h()
    {
        string tmp = Path.Combine(Path.GetTempPath(), "oi_test_" + Guid.NewGuid().ToString("N") + ".csv");
        try
        {
            // Дата берётся от текущего момента (а не жёстко зашита): CommitRows делает
            // PruneOld относительно DateTime.UtcNow (retention 2 дня), поэтому фиксированная
            // прошлая дата отсекала baseline при коммите и тест падал спустя ~2 суток.
            DateTime now = DateTime.UtcNow;
            DateTime baseline = now.AddHours(-2);

            using (OiSnapshotBatchSession batch = OiSnapshotStore.BeginBatch(tmp))
            {
                OiSnapshotStore.TryRecordAndGetChangePct(batch, "binance", "BTC/USDT", 1000m, baseline, 1);
            }

            using (OiSnapshotBatchSession batch2 = OiSnapshotStore.BeginBatch(tmp))
            {
                decimal? change = OiSnapshotStore.TryRecordAndGetChangePct(
                    batch2, "binance", "BTC/USDT", 800m, now, 1);
                Assert.NotNull(change);
                Assert.InRange(change.Value, -21m, -19m);
            }
        }
        finally
        {
            if (File.Exists(tmp))
            {
                File.Delete(tmp);
            }
        }
    }

    [Fact]
    public void PredictiveGate_Warm15_EnoughWhenMinAccelZero()
    {
        Assert.True(PredictiveFundingSignalLogic.IsGateHistoryWarm(
            warm15: true, warm30: false, minAcceleration: 0m));
        Assert.False(PredictiveFundingSignalLogic.IsGateHistoryWarm(
            warm15: true, warm30: false, minAcceleration: 0.000001m));
        Assert.False(PredictiveFundingSignalLogic.IsGateHistoryWarm(
            warm15: false, warm30: true, minAcceleration: 0m));
    }

    [Fact]
    public void PredictiveBotGate_MaxVelocityZero_SkipsHotCap()
    {
        decimal hot = PredictiveFundingSignalLogic.DefaultMaxVelocity * 3m;
        Assert.Equal("velocity_hot", PredictiveFundingSignalLogic.EvaluateBotGate(
            0.001m, hot, 0.000001m, 0m, hot,
            2 * 3600, 8 * 3600, historyWarm: true,
            PredictiveFundingSignalLogic.DefaultMinVelocity,
            PredictiveFundingSignalLogic.DefaultMaxVelocity,
            0m, 30 * 60, 15 * 60, false).Reason);

        Assert.True(PredictiveFundingSignalLogic.EvaluateBotGate(
            0.001m, hot, 0.000001m, 0m, hot,
            2 * 3600, 8 * 3600, historyWarm: true,
            PredictiveFundingSignalLogic.DefaultMinVelocity,
            maxVelocity: 0m,
            0m, 30 * 60, 15 * 60, false).ShouldEnter);
    }

    [Fact]
    public void WarmPairSelection_PredictiveVelocityRank_WhenOpenAtZero()
    {
        var now = new DateTime(2026, 8, 23, 7, 0, 0, DateTimeKind.Utc);
        var slowNear = BuildWarmRankInput("SLOW", now, minutesToFunding: 20, fundingSpread: 0.5m);
        slowNear.AbsSpreadVelocity = 0.000001m;
        var fastFar = BuildWarmRankInput("FAST", now, minutesToFunding: 80, fundingSpread: 0.001m);
        fastFar.PreferPredictiveGate = true;
        fastFar.AbsSpreadVelocity = 0.00002m;

        var selection = WarmPairSelectionLogic.Select(
            new[] { slowNear, fastFar },
            cap: 1,
            now,
            openAtMinutesBeforeFunding: 0);

        Assert.Equal("FAST", selection.Selected[0].Coin);
    }

    [Fact]
    public void PredictiveShadow_SeedHistory_ReadsLastWindow()
    {
        var store = new PredictiveFundingHistoryStore(TimeSpan.FromMinutes(45), maxSamplesPerKey: 60);
        string dir = Path.Combine(Path.GetTempPath(), "pred_seed_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        DateTime now = new DateTime(2026, 8, 23, 7, 10, 0, DateTimeKind.Utc);
        var row = new PredictiveFundingShadowRow
        {
            EventUtc = now.AddMinutes(-20),
            Coin = "HEI",
            LongExchange = "Predictive tab0",
            ShortExchange = "Predictive tab1",
            SecurityName = "HEI",
            RateLong = 0.0001m,
            RateShort = 0.0002m,
            SignalReason = "warmup",
            GateReason = "warmup"
        };
        Assert.True(PredictiveFundingShadowStore.TryAppend(row, dir));

        int added = PredictiveFundingShadowStore.TrySeedHistory(store, dir, now, TimeSpan.FromMinutes(45));
        Assert.True(added >= 2);
        Assert.True(store.TryGetRateMinutesAgo(
            PredictiveFundingHistoryStore.MakeKey("Predictive tab0", "HEI"),
            now,
            20,
            out decimal rateLong));
        Assert.Equal(0.0001m, rateLong);
        try
        {
            Directory.Delete(dir, true);
        }
        catch
        {
            // temp
        }
    }

    [Fact]
    public void PredictiveUi_BpToRate_MatchesGateDefaults()
    {
        Assert.Equal(
            PredictiveFundingSignalLogic.DefaultMinVelocity,
            PredictiveFundingSignalLogic.BpToRate(PredictiveFundingSignalLogic.DefaultMinVelocityBp));
        Assert.Equal(
            PredictiveFundingSignalLogic.DefaultMaxVelocity,
            PredictiveFundingSignalLogic.BpToRate(PredictiveFundingSignalLogic.DefaultMaxVelocityBp));
        Assert.Equal(
            PredictiveFundingSignalLogic.DefaultMinVelocityBp,
            PredictiveFundingSignalLogic.RateToBp(PredictiveFundingSignalLogic.DefaultMinVelocity));
        Assert.Equal(0m, PredictiveFundingSignalLogic.BpToRate(0m));
    }

    [Fact]
    public void PredictiveFunding_KillZone_BeforeAndAfterTick()
    {
        const int period = 8 * 3600;
        Assert.True(PredictiveFundingSignalLogic.IsInKillZone(
            secondsToFunding: 10 * 60, periodSeconds: period,
            killZoneBeforeSec: 30 * 60, killZoneAfterSec: 15 * 60));
        Assert.True(PredictiveFundingSignalLogic.IsInKillZone(
            secondsToFunding: period - 5 * 60, periodSeconds: period,
            killZoneBeforeSec: 30 * 60, killZoneAfterSec: 15 * 60));
        Assert.False(PredictiveFundingSignalLogic.IsInKillZone(
            secondsToFunding: 2 * 3600, periodSeconds: period,
            killZoneBeforeSec: 30 * 60, killZoneAfterSec: 15 * 60));
    }

    [Fact]
    public void PredictiveFunding_EvaluateCarry_WarmupAndVelocityGates()
    {
        Assert.Equal("warmup", PredictiveFundingSignalLogic.EvaluateCarry(
            spreadNow: 0.001m, spreadVelocity: 0.00001m, spreadAcceleration: 0m,
            secondsToNearestFunding: 2 * 3600, periodSeconds: 8 * 3600,
            historyWarm: false).Reason);

        Assert.Equal("kill_zone", PredictiveFundingSignalLogic.EvaluateCarry(
            spreadNow: 0.001m, spreadVelocity: 0.00001m, spreadAcceleration: 0m,
            secondsToNearestFunding: 10 * 60, periodSeconds: 8 * 3600,
            historyWarm: true).Reason);

        Assert.Equal("velocity_low", PredictiveFundingSignalLogic.EvaluateCarry(
            spreadNow: 0.001m, spreadVelocity: 0.000001m, spreadAcceleration: 0m,
            secondsToNearestFunding: 2 * 3600, periodSeconds: 8 * 3600,
            historyWarm: true).Reason);

        Assert.True(PredictiveFundingSignalLogic.EvaluateCarry(
            spreadNow: 0.001m,
            spreadVelocity: PredictiveFundingSignalLogic.DefaultMinVelocity * 2m,
            spreadAcceleration: 0.000001m,
            secondsToNearestFunding: 2 * 3600,
            periodSeconds: 8 * 3600,
            historyWarm: true).ShouldEnter);
    }

    [Fact]
    public void PredictiveFundingHistory_LookbackAndPrune()
    {
        var store = new PredictiveFundingHistoryStore(TimeSpan.FromMinutes(45), maxSamplesPerKey: 60);
        DateTime t0 = new DateTime(2026, 8, 15, 10, 0, 0, DateTimeKind.Utc);
        string key = PredictiveFundingHistoryStore.MakeKey("binance", "BTCUSDT");

        store.Add(key, t0.AddMinutes(-30), 0.0001m);
        store.Add(key, t0.AddMinutes(-15), 0.0002m);
        store.Add(key, t0, 0.0003m);

        Assert.True(store.TryGetRateMinutesAgo(key, t0, 15, out decimal ago15));
        Assert.Equal(0.0002m, ago15);
        Assert.True(store.IsWarm(key, t0, 15));

        store.PruneKeysNotIn(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "other" });
        Assert.Equal(0, store.KeyCount);
        store.Clear();
    }

    [Fact]
    public void PredictiveBotGate_SkipsEdgeFloor_AndReportsSkipReasons()
    {
        decimal thinSpread = 0.00001m;
        decimal okVel = PredictiveFundingSignalLogic.DefaultMinVelocity * 2m;

        Assert.Equal("edge_thin", PredictiveFundingSignalLogic.EvaluateCarry(
            thinSpread, okVel, 0.000001m,
            secondsToNearestFunding: 2 * 3600, periodSeconds: 8 * 3600,
            historyWarm: true).Reason);

        Assert.True(PredictiveFundingSignalLogic.EvaluateBotGate(
            thinSpread, okVel, 0.000001m,
            velLong: 0m, velShort: okVel,
            secondsToNearestFunding: 2 * 3600, periodSeconds: 8 * 3600,
            historyWarm: true,
            PredictiveFundingSignalLogic.DefaultMinVelocity,
            PredictiveFundingSignalLogic.DefaultMaxVelocity,
            PredictiveFundingSignalLogic.DefaultMinAcceleration,
            PredictiveFundingSignalLogic.DefaultKillZoneBeforeSec,
            PredictiveFundingSignalLogic.DefaultKillZoneAfterSec,
            requireCrossExDeltaVelocity: false).ShouldEnter);

        Assert.Equal("warmup", PredictiveFundingSignalLogic.EvaluateBotGate(
            thinSpread, okVel, 0.000001m, 0m, okVel,
            2 * 3600, 8 * 3600, historyWarm: false,
            PredictiveFundingSignalLogic.DefaultMinVelocity,
            PredictiveFundingSignalLogic.DefaultMaxVelocity,
            0m, 30 * 60, 15 * 60, false).Reason);

        Assert.Equal("kill_zone", PredictiveFundingSignalLogic.EvaluateBotGate(
            thinSpread, okVel, 0.000001m, 0m, okVel,
            10 * 60, 8 * 3600, historyWarm: true,
            PredictiveFundingSignalLogic.DefaultMinVelocity,
            PredictiveFundingSignalLogic.DefaultMaxVelocity,
            0m, 30 * 60, 15 * 60, false).Reason);

        Assert.Equal("velocity_low", PredictiveFundingSignalLogic.EvaluateBotGate(
            thinSpread, 0.000001m, 0.000001m, 0m, 0.000001m,
            2 * 3600, 8 * 3600, historyWarm: true,
            PredictiveFundingSignalLogic.DefaultMinVelocity,
            PredictiveFundingSignalLogic.DefaultMaxVelocity,
            0m, 30 * 60, 15 * 60, false).Reason);

        Assert.Equal("velocity_hot", PredictiveFundingSignalLogic.EvaluateBotGate(
            thinSpread, PredictiveFundingSignalLogic.DefaultMaxVelocity * 2m, 0.000001m,
            0m, PredictiveFundingSignalLogic.DefaultMaxVelocity * 2m,
            2 * 3600, 8 * 3600, historyWarm: true,
            PredictiveFundingSignalLogic.DefaultMinVelocity,
            PredictiveFundingSignalLogic.DefaultMaxVelocity,
            0m, 30 * 60, 15 * 60, false).Reason);

        Assert.Equal("accel_neg", PredictiveFundingSignalLogic.EvaluateBotGate(
            thinSpread, okVel, -0.00001m, 0m, okVel,
            2 * 3600, 8 * 3600, historyWarm: true,
            PredictiveFundingSignalLogic.DefaultMinVelocity,
            PredictiveFundingSignalLogic.DefaultMaxVelocity,
            0m, 30 * 60, 15 * 60, false).Reason);
    }

    [Fact]
    public void PredictiveBotGate_CrossExDeltaVelocity_OffByDefault()
    {
        decimal okVel = PredictiveFundingSignalLogic.DefaultMinVelocity * 2m;

        Assert.True(PredictiveFundingSignalLogic.PassesCrossExDeltaVelocity(
            velLong: 0.001m, velShort: 0m, requireDivergence: false));
        Assert.False(PredictiveFundingSignalLogic.PassesCrossExDeltaVelocity(
            velLong: 0.001m, velShort: 0m, requireDivergence: true));
        Assert.True(PredictiveFundingSignalLogic.PassesCrossExDeltaVelocity(
            velLong: 0m, velShort: 0.001m, requireDivergence: true));

        Assert.True(PredictiveFundingSignalLogic.EvaluateBotGate(
            0.001m, okVel, 0.000001m,
            velLong: 0.001m, velShort: 0m,
            2 * 3600, 8 * 3600, historyWarm: true,
            PredictiveFundingSignalLogic.DefaultMinVelocity,
            PredictiveFundingSignalLogic.DefaultMaxVelocity,
            0m, 30 * 60, 15 * 60,
            requireCrossExDeltaVelocity: false).ShouldEnter);

        Assert.Equal("div_velocity", PredictiveFundingSignalLogic.EvaluateBotGate(
            0.001m, okVel, 0.000001m,
            velLong: 0.001m, velShort: 0m,
            2 * 3600, 8 * 3600, historyWarm: true,
            PredictiveFundingSignalLogic.DefaultMinVelocity,
            PredictiveFundingSignalLogic.DefaultMaxVelocity,
            0m, 30 * 60, 15 * 60,
            requireCrossExDeltaVelocity: true).Reason);
    }

    [Fact]
    public void PredictiveClockDefault_Unchanged()
    {
        Assert.True(FundingTimingLogic.ShouldOpenBeforeFunding(
            minutesToNearestFunding: 4,
            maxMinutesBeforeFunding: 60,
            openAtMinutesBeforeFunding: 5,
            pairAlreadyOpened: false));
        Assert.False(FundingTimingLogic.ShouldOpenBeforeFunding(
            minutesToNearestFunding: 90,
            maxMinutesBeforeFunding: 60,
            openAtMinutesBeforeFunding: 5,
            pairAlreadyOpened: false));
        Assert.False(FundingTimingLogic.ShouldOpenBeforeFunding(
            minutesToNearestFunding: 10,
            maxMinutesBeforeFunding: 60,
            openAtMinutesBeforeFunding: 5,
            pairAlreadyOpened: false));
    }

    [Fact]
    public void ArchiveExitSanity_GweiLikeShortExit_FallsBackToEntry()
    {
        decimal exitLong = 0.03683m;
        decimal exitShort = 0.08532m;
        CarryTradeArchiveExitSanityLogic.SanitizeExitPrices(
            entryLong: 0.03674m,
            entryShort: 0.0364m,
            ref exitLong,
            ref exitShort,
            out string reason);

        Assert.Equal(0.03683m, exitLong);
        Assert.Equal(0.0364m, exitShort);
        Assert.Contains("exit_short", reason);

        decimal okLong = 0.03683m;
        decimal okShort = 0.0368m;
        CarryTradeArchiveExitSanityLogic.SanitizeExitPrices(
            0.03674m, 0.0364m, ref okLong, ref okShort, out string okReason);
        Assert.Equal(0.03683m, okLong);
        Assert.Equal(0.0368m, okShort);
        Assert.Equal(string.Empty, okReason);
    }

    [Fact]
    public void DeadBook_SkipArmAndBlockEntry()
    {
        Assert.True(CarryTradeDeadBookLogic.IsBookAlive(1m, 1m, 1m, 1m));
        Assert.False(CarryTradeDeadBookLogic.IsBookAlive(1m, 1m, 0m, 1m));
        Assert.True(CarryTradeDeadBookLogic.ShouldSkipArm(bookAlive: false));
        Assert.False(CarryTradeDeadBookLogic.ShouldSkipArm(bookAlive: true));
        Assert.True(CarryTradeDeadBookLogic.ShouldBlockEntry(1m, 0m, 1m, 1m, out string reason));
        Assert.Contains("dead book", reason);
        Assert.False(CarryTradeDeadBookLogic.ShouldBlockEntry(1m, 1m, 1m, 1m, out _));
    }

    [Fact]
    public void ResidualFlatten_SkipOfflineAndZeroVolume()
    {
        CarryTradeResidualFlattenLogic.ResidualFlattenPlan zero =
            CarryTradeResidualFlattenLogic.Plan(true, 0m, false);
        Assert.True(zero.Skip);
        Assert.False(zero.CloseJournalReduceOnly);
        Assert.False(zero.CloseSyntheticReduceOnly);

        CarryTradeResidualFlattenLogic.ResidualFlattenPlan offline =
            CarryTradeResidualFlattenLogic.Plan(false, 1500m, false);
        Assert.True(offline.Skip);
        Assert.False(offline.CloseSyntheticReduceOnly);
    }

    [Fact]
    public void ResidualFlatten_NoJournal_UsesSyntheticReduceOnlyNotOpenMarket()
    {
        CarryTradeResidualFlattenLogic.ResidualFlattenPlan plan =
            CarryTradeResidualFlattenLogic.Plan(true, 1500m, hasMatchingJournalPosition: false);
        Assert.False(plan.Skip);
        Assert.False(plan.CloseJournalReduceOnly);
        Assert.False(plan.CloseJournalLimitChase);
        Assert.True(plan.CloseSyntheticReduceOnly);
        Assert.Contains("reduceOnly", plan.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ResidualFlatten_MatchingJournal_OneSlot_UsesLimitChase()
    {
        CarryTradeResidualFlattenLogic.ResidualFlattenPlan plan =
            CarryTradeResidualFlattenLogic.Plan(true, 4059m, hasMatchingJournalPosition: true);
        Assert.True(plan.CloseJournalReduceOnly);
        Assert.True(plan.CloseJournalLimitChase);
        Assert.False(plan.CloseSyntheticReduceOnly);
        Assert.Contains("chase", plan.Reason, StringComparison.OrdinalIgnoreCase);

        Assert.True(CarryTradeResidualFlattenLogic.ShouldUseFlattenLimitChase(
            tabConnected: true,
            residualVolume: 1500m,
            hasMatchingJournalPosition: true,
            bothSlotsOnSameTab: false));
        Assert.Equal(20, CarryTradeResidualFlattenLogic.FlattenLimitChaseTimeout.TotalSeconds);
        Assert.InRange(CarryTradeResidualFlattenLogic.FlattenLimitChaseTimeout.TotalSeconds, 15d, 30d);

        Assert.True(CarryTradeResidualFlattenLogic.JournalPositionMatchesResidualSlot(
            residualIsLong: false,
            positionIsBuy: false,
            openVolume: 1500m,
            stateCode: CarryTradeResidualFlattenLogic.StateOpen));
        Assert.False(CarryTradeResidualFlattenLogic.JournalPositionMatchesResidualSlot(
            residualIsLong: false,
            positionIsBuy: true,
            openVolume: 1250m,
            stateCode: CarryTradeResidualFlattenLogic.StateOpen));
        Assert.False(CarryTradeResidualFlattenLogic.JournalPositionMatchesResidualSlot(
            residualIsLong: true,
            positionIsBuy: true,
            openVolume: 0m,
            stateCode: CarryTradeResidualFlattenLogic.StateOpen));
        Assert.False(CarryTradeResidualFlattenLogic.JournalPositionMatchesResidualSlot(
            residualIsLong: true,
            positionIsBuy: true,
            openVolume: 100m,
            stateCode: CarryTradeResidualFlattenLogic.StateDone));
    }

    [Fact]
    public void ResidualFlatten_BothSlotsOrNoJournal_StaysMarket()
    {
        Assert.True(CarryTradeResidualFlattenLogic.BothSlotsHaveResidual(100m, 50m));
        Assert.False(CarryTradeResidualFlattenLogic.BothSlotsHaveResidual(100m, 0m));
        Assert.True(CarryTradeResidualFlattenLogic.BothSlotsOnSameTab(0m, 0m, journalLong: true, journalShort: true));
        Assert.False(CarryTradeResidualFlattenLogic.BothSlotsOnSameTab(100m, 0m, journalLong: true, journalShort: false));

        Assert.False(CarryTradeResidualFlattenLogic.ShouldUseFlattenLimitChase(
            true, 100m, hasMatchingJournalPosition: true, bothSlotsOnSameTab: true));
        Assert.False(CarryTradeResidualFlattenLogic.ShouldUseFlattenLimitChase(
            true, 100m, hasMatchingJournalPosition: false, bothSlotsOnSameTab: false));
        Assert.False(CarryTradeResidualFlattenLogic.ShouldUseFlattenLimitChase(
            false, 100m, hasMatchingJournalPosition: true, bothSlotsOnSameTab: false));

        CarryTradeResidualFlattenLogic.ResidualFlattenPlan both =
            CarryTradeResidualFlattenLogic.Plan(
                true, 100m, hasMatchingJournalPosition: true, bothSlotsOnSameTab: true);
        Assert.True(both.CloseJournalReduceOnly);
        Assert.False(both.CloseJournalLimitChase);
        Assert.Contains("both slots", both.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ResidualFlatten_RemainderAfterJournal_NeedsSyntheticClose()
    {
        decimal closeVol = CarryTradeResidualFlattenLogic.ResolveJournalCloseVolume(4059m, 1500m);
        Assert.Equal(1500m, closeVol);
        decimal remaining = CarryTradeResidualFlattenLogic.RemainingAfterJournalCloses(4059m, closeVol);
        Assert.Equal(2559m, remaining);
        Assert.True(CarryTradeResidualFlattenLogic.NeedsSyntheticRemainder(true, remaining));
        Assert.False(CarryTradeResidualFlattenLogic.NeedsSyntheticRemainder(false, remaining));
        Assert.False(CarryTradeResidualFlattenLogic.NeedsSyntheticRemainder(true, 0m));
    }

    [Fact]
    public void ResidualFlatten_BybitHedgeCloseHitsActualSlotReduceOnly()
    {
        CarryTradeResidualFlattenLogic.ResolveBybitHedgeCloseSlot(
            residualIsLong: true,
            out bool closeLongIsBuy,
            out int longIdx,
            out bool longReduceOnly);
        Assert.False(closeLongIsBuy);
        Assert.Equal(1, longIdx);
        Assert.True(longReduceOnly);

        CarryTradeResidualFlattenLogic.ResolveBybitHedgeCloseSlot(
            residualIsLong: false,
            out bool closeShortIsBuy,
            out int shortIdx,
            out bool shortReduceOnly);
        Assert.True(closeShortIsBuy);
        Assert.Equal(2, shortIdx);
        Assert.True(shortReduceOnly);
    }

    [Fact]
    public void EmergencySameExchangeFlatten_DetectsFlattenSignalAndDualNonCarry()
    {
        Assert.True(CarryTradeEmergencySameExchangeFlattenLogic.IsFlattenOpenSignal(
            CarryTradeResidualFlattenLogic.ExchangeResidualFlattenSignal));
        Assert.False(CarryTradeEmergencySameExchangeFlattenLogic.IsFlattenOpenSignal(
            "ALICE_20260816_120000000_1"));

        bool flattenAny = false;
        bool buy = false;
        bool sell = false;
        CarryTradeEmergencySameExchangeFlattenLogic.AccumulateTabFlags(
            isLive: true,
            isBuy: true,
            openVolume: 100m,
            signalTypeOpen: CarryTradeResidualFlattenLogic.ExchangeResidualFlattenSignal,
            ref flattenAny,
            ref buy,
            ref sell);
        Assert.True(flattenAny);
        Assert.True(buy);
        Assert.True(CarryTradeEmergencySameExchangeFlattenLogic.ShouldEmergencyFlattenTab(flattenAny, buy, sell));

        flattenAny = false;
        buy = false;
        sell = false;
        CarryTradeEmergencySameExchangeFlattenLogic.AccumulateTabFlags(
            true, true, 100m, "ALICE_20260816_120000000_1", ref flattenAny, ref buy, ref sell);
        CarryTradeEmergencySameExchangeFlattenLogic.AccumulateTabFlags(
            true, false, 100m, "ALICE_20260816_120000000_1", ref flattenAny, ref buy, ref sell);
        Assert.False(CarryTradeEmergencySameExchangeFlattenLogic.ShouldEmergencyFlattenTab(flattenAny, buy, sell));

        flattenAny = false;
        buy = false;
        sell = false;
        CarryTradeEmergencySameExchangeFlattenLogic.AccumulateTabFlags(
            true, true, 50m, "ManualOpen", ref flattenAny, ref buy, ref sell);
        CarryTradeEmergencySameExchangeFlattenLogic.AccumulateTabFlags(
            true, false, 50m, "ManualOpen", ref flattenAny, ref buy, ref sell);
        Assert.True(CarryTradeEmergencySameExchangeFlattenLogic.ShouldEmergencyFlattenTab(flattenAny, buy, sell));

        flattenAny = false;
        buy = false;
        sell = false;
        CarryTradeEmergencySameExchangeFlattenLogic.AccumulateTabFlags(
            true, true, 50m, "ManualOpen", ref flattenAny, ref buy, ref sell);
        Assert.False(CarryTradeEmergencySameExchangeFlattenLogic.ShouldEmergencyFlattenTab(flattenAny, buy, sell));
        Assert.True(CarryTradeEmergencySameExchangeFlattenLogic.IsNonCarryLiveLeg(
            true, 50m, "ManualOpen"));
        Assert.False(CarryTradeEmergencySameExchangeFlattenLogic.IsNonCarryLiveLeg(
            true, 50m, "ALICE_20260816_120000000_1"));

        flattenAny = false;
        buy = false;
        sell = false;
        CarryTradeEmergencySameExchangeFlattenLogic.AccumulateTabFlags(
            true, true, 0m, CarryTradeResidualFlattenLogic.ExchangeResidualFlattenSignal,
            ref flattenAny, ref buy, ref sell);
        Assert.True(flattenAny);
        Assert.False(buy);
        Assert.True(CarryTradeEmergencySameExchangeFlattenLogic.ShouldEmergencyFlattenTab(flattenAny, buy, sell));
    }

    [Fact]
    public void EmergencySameExchangeFlatten_VolumeSkipsOwnedSlotAndForcesMarket()
    {
        Assert.Equal(80m, CarryTradeEmergencySameExchangeFlattenLogic.ResolveEmergencyCloseVolume(
            80m, 200m, hasOwnedCarryLegOnSameSlot: true));
        Assert.Equal(200m, CarryTradeEmergencySameExchangeFlattenLogic.ResolveEmergencyCloseVolume(
            80m, 200m, hasOwnedCarryLegOnSameSlot: false));
        Assert.Equal(80m, CarryTradeEmergencySameExchangeFlattenLogic.ResolveEmergencyCloseVolume(
            80m, 0m, hasOwnedCarryLegOnSameSlot: false));

        Assert.False(CarryTradeResidualFlattenLogic.ShouldUseFlattenLimitChase(
            true, 100m, hasMatchingJournalPosition: true, bothSlotsOnSameTab: true));
    }

    [Fact]
    public void EmergencySameExchangeFlatten_FlatBoardDeletesJournalGhostNotOrder()
    {
        Assert.Equal(
            CarryTradeEmergencySameExchangeFlattenLogic.EmergencyJournalAction.LocalDeleteJournalGhost,
            CarryTradeEmergencySameExchangeFlattenLogic.ResolveJournalAction(
                boardReadOk: true, longBoardResidual: 0m, shortBoardResidual: 0m, isLiveLeftover: true));
        Assert.Equal(
            CarryTradeEmergencySameExchangeFlattenLogic.EmergencyJournalAction.ExchangeReduceOnly,
            CarryTradeEmergencySameExchangeFlattenLogic.ResolveJournalAction(
                boardReadOk: true, longBoardResidual: 100m, shortBoardResidual: 0m, isLiveLeftover: true));
        Assert.Equal(
            CarryTradeEmergencySameExchangeFlattenLogic.EmergencyJournalAction.Skip,
            CarryTradeEmergencySameExchangeFlattenLogic.ResolveJournalAction(
                boardReadOk: false, longBoardResidual: 0m, shortBoardResidual: 0m, isLiveLeftover: true));
        Assert.Equal(
            CarryTradeEmergencySameExchangeFlattenLogic.EmergencyJournalAction.Skip,
            CarryTradeEmergencySameExchangeFlattenLogic.ResolveJournalAction(
                boardReadOk: true, longBoardResidual: 0m, shortBoardResidual: 0m, isLiveLeftover: false));
    }

    [Fact]
    public void UnownedOrEmergencyLeftover_BlocksSameCoinOpen()
    {
        Assert.True(CarryTradeOrphanOpenGuard.ShouldBlockNewOpenForCoin(
            "COW",
            positionsOpened: false,
            hasUnownedCarryLegsForCoin: false,
            hasEmergencySameExchangeLeftoverForCoin: true));
        Assert.False(CarryTradeOrphanOpenGuard.ShouldBlockNewOpenForCoin(
            "COW",
            positionsOpened: true,
            hasUnownedCarryLegsForCoin: false,
            hasEmergencySameExchangeLeftoverForCoin: true));
        Assert.False(CarryTradeOrphanOpenGuard.ShouldBlockNewOpenForCoin(
            "COW",
            positionsOpened: false,
            hasUnownedCarryLegsForCoin: false,
            hasEmergencySameExchangeLeftoverForCoin: false));
    }

    [Fact]
    public void AutoVolume_HardMaxNotionalCapsUi()
    {
        Assert.Equal(80m, CarryTradeAutoVolumeLogic.CapHardMaxNotionalUsdt(180m, 80m));
        Assert.Equal(45m, CarryTradeAutoVolumeLogic.CapHardMaxNotionalUsdt(45m, 80m));
        Assert.Equal(180m, CarryTradeAutoVolumeLogic.CapHardMaxNotionalUsdt(180m, 0m));
        decimal cappedQty = CarryTradeAutoVolumeLogic.CapContractsByMaxNotionalUsdt(
            3476m, 0.05178m, 1m, 80m);
        decimal cappedNotional = cappedQty * 0.05178m;
        Assert.True(cappedNotional <= 80.01m && cappedNotional >= 79.99m);
        Assert.True(cappedQty < 3476m);
    }

    [Fact]
    public void BookDepthGate_RequiresConsecutivePassStreak()
    {
        var depth = new OrderBookPairDepth
        {
            OrderLongUsdt = 80m,
            OrderShortUsdt = 80m,
            Long = new OrderBookDepthSide { AvailableUsdt = 560m },
            Short = new OrderBookDepthSide { AvailableUsdt = 800m }
        };

        int streak = 0;
        Assert.True(CarryTradeBookDepthGateLogic.ShouldBlockEntryWithStreak(
            2m, depth, 3, ref streak, out string reason1));
        Assert.Equal(1, streak);
        Assert.Contains("consecutive 1/3", reason1);

        Assert.True(CarryTradeBookDepthGateLogic.ShouldBlockEntryWithStreak(
            2m, depth, 3, ref streak, out _));
        Assert.Equal(2, streak);

        Assert.False(CarryTradeBookDepthGateLogic.ShouldBlockEntryWithStreak(
            2m, depth, 3, ref streak, out _));
        Assert.Equal(3, streak);

        var thin = new OrderBookPairDepth
        {
            OrderLongUsdt = 80m,
            OrderShortUsdt = 80m,
            Long = new OrderBookDepthSide { AvailableUsdt = 40m },
            Short = new OrderBookDepthSide { AvailableUsdt = 800m }
        };
        Assert.True(CarryTradeBookDepthGateLogic.ShouldBlockEntryWithStreak(
            2m, thin, 3, ref streak, out _));
        Assert.Equal(0, streak);
    }

    [Fact]
    public void BookDepthGate_StreakFailOpenWhenNoBook()
    {
        int streak = 2;
        var empty = new OrderBookPairDepth
        {
            OrderLongUsdt = 80m,
            OrderShortUsdt = 80m
        };
        Assert.False(CarryTradeBookDepthGateLogic.ShouldBlockEntryWithStreak(
            2m, empty, 3, ref streak, out _));
        Assert.Equal(2, streak);
    }

    [Fact]
    public void CoinCloseReentry_IncidentBlocks24hAfterOiOrRollback()
    {
        Assert.True(CarryTradeCoinCloseReentryLogic.IsIncidentCloseReason(
            "OI long -22.6% since entry ≤ -15.0% (каскад)"));
        Assert.True(CarryTradeCoinCloseReentryLogic.IsIncidentCloseReason("opening rollback residual"));
        Assert.False(CarryTradeCoinCloseReentryLogic.IsIncidentCloseReason(
            "PNL_trading=0.14 USDT > 0 (armed, до :50 UTC)"));
        Assert.Equal(
            CarryTradeCoinCloseReentryLogic.IncidentBlockMinutes,
            CarryTradeCoinCloseReentryLogic.ResolveCloseCooldownMinutes(
                90, "opening rollback residual", incidentFlag: false));

        var closes = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        var opens = new Dictionary<string, List<DateTime>>(StringComparer.OrdinalIgnoreCase);
        DateTime t0 = new DateTime(2026, 8, 25, 5, 15, 0, DateTimeKind.Utc);
        CarryTradeCoinCloseReentryLogic.RegisterClose(
            closes, "STORJ", t0, CarryTradeCoinCloseReentryLogic.IncidentBlockMinutes);

        Assert.True(CarryTradeCoinCloseReentryLogic.IsBlocked(
            closes, opens, "STORJ", t0.AddHours(20),
            cooldownMinutes: 90, maxEntriesPer24h: 2, out string reason20h));
        Assert.Contains("cooldown", reason20h, StringComparison.OrdinalIgnoreCase);
        Assert.False(CarryTradeCoinCloseReentryLogic.IsBlocked(
            closes, opens, "STORJ", t0.AddHours(24).AddMinutes(1),
            cooldownMinutes: 90, maxEntriesPer24h: 2, out _));
    }

    [Fact]
    public void DepositGuard_MarkMoveStop_StorjDump6pct()
    {
        // STORJ 25.08 entry 0.05178 → −6% = 0.04867; live dump went to −10.9%.
        Assert.False(CarryTradeDepositGuardLogic.ShouldForceCloseMarkMove(
            0.05178m, 0.05180m, 0.05000m, 0.05000m, 6m, out _));
        Assert.True(CarryTradeDepositGuardLogic.ShouldForceCloseMarkMove(
            0.05178m, 0.05180m, 0.04612m, 0.04521m, 6m, out string reason));
        Assert.Contains("mark-move stop long", reason);
        Assert.False(CarryTradeDepositGuardLogic.ShouldForceCloseMarkMove(
            0.05178m, 0.05180m, 0.04612m, 0.04521m, 0m, out _));
    }

    [Fact]
    public void DepositGuard_AdverseBasis_DoesNotCutStorjFavorableExpansion()
    {
        // 25.08 lock moved in favor (~+1.8%); mirror −1.1% would stop.
        Assert.False(CarryTradeDepositGuardLogic.ShouldForceCloseAdverseBasis(
            0.05178m, 0.05180m, 0.04612m, 0.04521m, 1.0m, out _));

        Assert.True(CarryTradeDepositGuardLogic.ShouldForceCloseAdverseBasis(
            0.05178m, 0.05180m, 0.04612m, 0.05180m, 1.0m, out string adverse));
        Assert.Contains("adverse-basis", adverse);
    }
}
