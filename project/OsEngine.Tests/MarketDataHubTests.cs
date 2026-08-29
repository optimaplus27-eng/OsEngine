using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using OsEngine.Robots.Arbitrage.FundingSignals;
using Xunit;

namespace OsEngine.Tests;

[CollectionDefinition("MarketDataHubSerial", DisableParallelization = true)]
public class MarketDataHubSerialCollection
{
}

[Collection("MarketDataHubSerial")]
public class MarketDataHubTests
{
    [Fact]
    public void MetricsHub_SetThenGet_ReturnsFreshValue()
    {
        MarketMetricsHub.Clear();
        MarketMetricsHub.Set("binance", "ls_top", "BTC/USDT", 1.23m);

        bool ok = MarketMetricsHub.TryGet("binance", "ls_top", "BTC/USDT", 1000, out decimal value);

        Assert.True(ok);
        Assert.Equal(1.23m, value);
    }

    [Fact]
    public void MetricsHub_KeyIsCaseInsensitiveOnExchangeAndSymbol()
    {
        MarketMetricsHub.Clear();
        MarketMetricsHub.Set("Binance", "oi_contracts", "btc/usdt", 100m);

        bool ok = MarketMetricsHub.TryGet("binance", "oi_contracts", "BTC/USDT", 1000, out decimal value);

        Assert.True(ok);
        Assert.Equal(100m, value);
    }

    [Fact]
    public void MetricsHub_ExpiredEntry_ReturnsMiss()
    {
        MarketMetricsHub.Clear();
        MarketMetricsHub.Set("okx", "ls_acct", "ETH/USDT", 0.9m);

        // ttl = -1 гарантированно считает запись просроченной.
        bool ok = MarketMetricsHub.TryGet("okx", "ls_acct", "ETH/USDT", -1, out decimal value);

        Assert.False(ok);
        Assert.Equal(0m, value);
    }

    [Fact]
    public void MetricsHub_UnknownKey_ReturnsMiss()
    {
        MarketMetricsHub.Clear();

        bool ok = MarketMetricsHub.TryGet("bybit", "ls_top", "DOGE/USDT", 1000, out decimal value);

        Assert.False(ok);
        Assert.Equal(0m, value);
    }

    [Fact]
    public void MetricsHub_NonPositiveValue_IsNotStored()
    {
        MarketMetricsHub.Clear();
        MarketMetricsHub.Set("binance", "oi_contracts", "BTC/USDT", 0m);
        MarketMetricsHub.Set("binance", "oi_contracts", "BTC/USDT", -5m);

        bool ok = MarketMetricsHub.TryGet("binance", "oi_contracts", "BTC/USDT", 1000, out _);

        Assert.False(ok);
    }

    [Fact]
    public void MetricsHub_DifferentMetricsAndExchanges_DoNotCollide()
    {
        MarketMetricsHub.Clear();
        MarketMetricsHub.Set("binance", "ls_top", "BTC/USDT", 1m);
        MarketMetricsHub.Set("binance", "ls_acct", "BTC/USDT", 2m);
        MarketMetricsHub.Set("bybit", "ls_top", "BTC/USDT", 3m);

        Assert.True(MarketMetricsHub.TryGet("binance", "ls_top", "BTC/USDT", 1000, out decimal a));
        Assert.True(MarketMetricsHub.TryGet("binance", "ls_acct", "BTC/USDT", 1000, out decimal b));
        Assert.True(MarketMetricsHub.TryGet("bybit", "ls_top", "BTC/USDT", 1000, out decimal c));
        Assert.Equal(1m, a);
        Assert.Equal(2m, b);
        Assert.Equal(3m, c);
    }

    [Theory]
    [InlineData("https://fapi.binance.com/fapi/v1/openInterest?symbol=BTCUSDT", "binance")]
    [InlineData("https://api.bybit.com/v5/market/tickers?category=linear", "bybit")]
    [InlineData("https://www.okx.com/api/v5/public/open-interest", "okx")]
    [InlineData("https://api.bitget.com/api/v2/mix/market/ticker", "bitget")]
    [InlineData("https://example.com/whatever", "other")]
    public void Throttle_ResolveHostKey_MapsUrlToExchange(string url, string expected)
    {
        Assert.Equal(expected, ExchangeRestThrottle.ResolveHostKey(url));
    }

    [Fact]
    public async Task Throttle_SpacesConsecutiveRequestsToSameHost()
    {
        // okx min-интервал = 130 мс. Дадим окну «остыть», затем два запроса подряд.
        await Task.Delay(400);
        string url = "https://www.okx.com/api/v5/public/open-interest?instId=BTC-USDT-SWAP";

        var sw = Stopwatch.StartNew();
        await ExchangeRestThrottle.WaitAsync(url, CancellationToken.None);
        await ExchangeRestThrottle.WaitAsync(url, CancellationToken.None);
        sw.Stop();

        // Второй запрос обязан подождать ~минимум один интервал (с запасом на джиттер таймера).
        Assert.True(sw.ElapsedMilliseconds >= 90, $"elapsed={sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public void Throttle_NotifyThrottled_SetsBackoff_AndIsInBackoff()
    {
        string url = "https://fapi.binance.com/fapi/v1/openInterest?symbol=BTCUSDT";
        DateTime now = DateTime.UtcNow;
        ExchangeRestThrottle.NotifyThrottled(url, TimeSpan.FromSeconds(2));
        Assert.True(ExchangeRestThrottle.IsInBackoff("binance", now, out DateTime until));
        Assert.True(until > now);
        Assert.True(ExchangeRestThrottle.GetLatestBackoffUntilUtc() >= until);
    }

    [Fact]
    public void SharedTradableInstrumentsRegistry_ReturnsSameInstance()
    {
        TradableInstrumentsCache a = SharedTradableInstrumentsRegistry.Global;
        TradableInstrumentsCache b = SharedTradableInstrumentsRegistry.Global;

        Assert.NotNull(a);
        Assert.Same(a, b);
    }

    // ── Сглаживание батча вокруг funding-окна (A+B+C) ───────────────────────────────

    [Theory]
    // 5 мин до границы 08:00 → внутри pre(7).
    [InlineData(7, 55, true)]
    // 2 мин после границы 08:00 → внутри post(3).
    [InlineData(8, 2, true)]
    // 5 мин после границы → за пределами post(3) и далеко до следующей.
    [InlineData(8, 5, false)]
    // Середина периода — далеко от любой границы.
    [InlineData(12, 0, false)]
    // Ровно на границе 16:00.
    [InlineData(16, 0, true)]
    public void Throttle_IsInOpenWindow_MatchesFundingBoundaries(int hour, int minute, bool expected)
    {
        var now = new DateTime(2026, 7, 23, hour, minute, 0, DateTimeKind.Utc);
        bool actual = ExchangeRestThrottle.IsInOpenWindow(
            now, 8, TimeSpan.FromMinutes(7), TimeSpan.FromMinutes(3));
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(7, 55, 5.0)]
    [InlineData(8, 2, 2.0)]
    [InlineData(12, 0, 240.0)]
    [InlineData(16, 0, 0.0)]
    public void Throttle_MinutesToNearestFundingBoundary_IsSymmetric(int hour, int minute, double expected)
    {
        var now = new DateTime(2026, 7, 23, hour, minute, 0, DateTimeKind.Utc);
        Assert.Equal(expected, ExchangeRestThrottle.MinutesToNearestFundingBoundary(now, 8), 3);
    }

    [Theory]
    // Вне окна — множитель всегда 1.0.
    [InlineData(true, false, 1.0)]
    [InlineData(false, false, 1.0)]
    // В окне: фон растягивается сильно, приоритетный путь — мягко.
    [InlineData(true, true, 4.0)]
    [InlineData(false, true, 1.5)]
    public void Throttle_IntervalFactor_AppliesQuietWindowByPriority(bool background, bool inWindow, double expected)
    {
        double factor = ExchangeRestThrottle.IntervalFactor(background, inWindow, 4.0, 1.5);
        Assert.Equal(expected, factor, 3);
    }

    [Fact]
    public void Throttle_ComputeJitter_StaysWithinPositiveBounds()
    {
        for (int i = 0; i < 200; i++)
        {
            int j = ExchangeRestThrottle.ComputeJitterMs(100, 0.25);
            Assert.InRange(j, 0, 25);
        }

        Assert.Equal(0, ExchangeRestThrottle.ComputeJitterMs(0, 0.25));
        Assert.Equal(0, ExchangeRestThrottle.ComputeJitterMs(100, 0));
    }

    [Theory]
    [InlineData("https://fapi.binance.com/futures/data/globalLongShortAccountRatio?symbol=BTCUSDT&period=5m", "/futures/data/globalLongShortAccountRatio")]
    [InlineData("https://www.okx.com/api/v5/public/open-interest?instId=BTC-USDT-SWAP", "/api/v5/public/open-interest")]
    [InlineData("https://api.bitget.com/api/v2/mix/market/ticker", "/api/v2/mix/market/ticker")]
    [InlineData("", "?")]
    public void Throttle_ExtractEndpoint_StripsHostAndQuery(string url, string expected)
    {
        Assert.Equal(expected, ExchangeRestThrottle.ExtractEndpoint(url));
    }

    [Fact]
    public void Throttle_SourceTag_SetsAndRestores()
    {
        ExchangeRestThrottle.DrainThrottleReport(); // очистить возможный хвост
        Assert.True(string.IsNullOrEmpty(ExchangeRestThrottle.CurrentSourceTag));

        using (ExchangeRestThrottle.BeginSource("scan-p1"))
        {
            Assert.Equal("scan-p1", ExchangeRestThrottle.CurrentSourceTag);

            using (ExchangeRestThrottle.BeginSource("oi-exit"))
            {
                Assert.Equal("oi-exit", ExchangeRestThrottle.CurrentSourceTag);
            }

            Assert.Equal("scan-p1", ExchangeRestThrottle.CurrentSourceTag);
        }

        Assert.True(string.IsNullOrEmpty(ExchangeRestThrottle.CurrentSourceTag));
    }

    [Theory]
    [InlineData("sm-scan-light")]
    [InlineData("sm-scan-deep")]
    [InlineData("sm-entry-refetch")]
    [InlineData("sm-exit-metrics")]
    [InlineData("pd-scan-light")]
    [InlineData("pd-scan-deep")]
    [InlineData("pd-snapshot")]
    public void Throttle_SourceTag_SupportsSmartMoneyAndPumpDumpTags(string tag)
    {
        ExchangeRestThrottle.DrainThrottleReport();
        using (ExchangeRestThrottle.BeginSource(tag))
        {
            Assert.Equal(tag, ExchangeRestThrottle.CurrentSourceTag);
            ExchangeRestThrottle.NotifyThrottled("https://fapi.binance.com/fapi/v1/premiumIndex", null);
        }

        string report = ExchangeRestThrottle.DrainThrottleReport();
        Assert.Contains(tag + "|binance|/fapi/v1/premiumIndex=1", report);
    }

    [Fact]
    public void Throttle_DrainReport_AggregatesByTagHostEndpoint_ThenClears()
    {
        ExchangeRestThrottle.DrainThrottleReport(); // сброс

        using (ExchangeRestThrottle.BeginSource("entry-squeeze-ls"))
        {
            ExchangeRestThrottle.NotifyThrottled("https://api.bitget.com/api/v2/mix/market/ticker?x=1", null);
            ExchangeRestThrottle.NotifyThrottled("https://api.bitget.com/api/v2/mix/market/ticker?x=2", null);
        }

        string report = ExchangeRestThrottle.DrainThrottleReport();
        Assert.Contains("entry-squeeze-ls|bitget|/api/v2/mix/market/ticker=2", report);

        // После слива счётчик очищен.
        Assert.Equal(string.Empty, ExchangeRestThrottle.DrainThrottleReport());
    }

    [Fact]
    public void Throttle_BackgroundScope_SetsAndRestoresAmbientFlag()
    {
        Assert.False(ExchangeRestThrottle.IsBackgroundScope);

        using (ExchangeRestThrottle.BeginBackgroundScope())
        {
            Assert.True(ExchangeRestThrottle.IsBackgroundScope);

            using (ExchangeRestThrottle.BeginBackgroundScope())
            {
                Assert.True(ExchangeRestThrottle.IsBackgroundScope);
            }

            // Вложенный scope восстановил предыдущее значение (true), а не сбросил в false.
            Assert.True(ExchangeRestThrottle.IsBackgroundScope);
        }

        Assert.False(ExchangeRestThrottle.IsBackgroundScope);
    }

    [Fact]
    public void HubEnrichLogic_PartialHit_SkipsLsWhenHubWarm()
    {
        MarketMetricsEnrichNeeds onlyOi = MarketMetricsHubEnrichLogic.ComputeNeeds(
            haveOi: false, haveVol: false, haveAcct: true, haveTop: true);
        Assert.True(onlyOi.NeedOiVol);
        Assert.False(onlyOi.NeedLs);
        Assert.True(onlyOi.NeedAny);

        MarketMetricsEnrichNeeds fullHit = MarketMetricsHubEnrichLogic.ComputeNeeds(
            true, true, true, true);
        Assert.False(fullHit.NeedAny);

        var row = new FundingMetricsRow
        {
            ExchangeId = "bitget",
            Symbol = "BTC/USDT",
            MarkPrice = 1m
        };
        MarketMetricsHubEnrichLogic.ApplyHubHits(
            row,
            haveOi: false, oi: 0m,
            haveVol: false, vol: 0m,
            haveAcct: true, acct: 1.2m,
            haveTop: true, top: 0.8m);
        Assert.Equal(1.2m, row.LsRatioAccounts);
        Assert.Equal(0.8m, row.LsRatioTop);
        Assert.Equal(0m, row.OpenInterest);
    }

    [Fact]
    public void MetricsHub_TryGetAllowStale_FreshThenStaleThenMiss()
    {
        MarketMetricsHub.Clear();
        MarketMetricsHub.Set("bitget", "ls_acct", "ACE/USDT", 1.37m);

        Assert.True(MarketMetricsHub.TryGetAllowStale(
            "bitget", "ls_acct", "ACE/USDT",
            freshTtlSeconds: 1000,
            staleTtlSeconds: 2000,
            out decimal fresh,
            out bool isStaleFresh));
        Assert.False(isStaleFresh);
        Assert.Equal(1.37m, fresh);

        Assert.True(MarketMetricsHub.TryGetAllowStale(
            "bitget", "ls_acct", "ACE/USDT",
            freshTtlSeconds: -1,
            staleTtlSeconds: 2000,
            out decimal stale,
            out bool isStale));
        Assert.True(isStale);
        Assert.Equal(1.37m, stale);

        Assert.False(MarketMetricsHub.TryGetAllowStale(
            "bitget", "ls_acct", "ACE/USDT",
            freshTtlSeconds: 0,
            staleTtlSeconds: 0,
            out _,
            out _));
    }

    [Fact]
    public void SnapshotLsPolicy_SkipsOkxLsAndBitgetWhenHubWarm()
    {
        Assert.True(MarketMetricsHub.IsLsStaleRevalidateExchange("bitget"));
        Assert.True(MarketMetricsHub.IsLsStaleRevalidateExchange("OKX"));
        Assert.False(MarketMetricsHub.IsLsStaleRevalidateExchange("binance"));

        MarketMetricsEnrichNeeds needAll = MarketMetricsEnrichNeeds.All;

        MarketMetricsEnrichNeeds okxBg = MarketMetricsSnapshotLsPolicy.Apply(
            "okx", isBackground: true, haveAcct: false, haveTop: false, needAll);
        Assert.True(okxBg.NeedOiVol);
        Assert.False(okxBg.NeedLs);

        MarketMetricsEnrichNeeds bitgetWarm = MarketMetricsSnapshotLsPolicy.Apply(
            "bitget", isBackground: true, haveAcct: true, haveTop: false, needAll);
        Assert.False(bitgetWarm.NeedLs);

        MarketMetricsEnrichNeeds bitgetEmpty = MarketMetricsSnapshotLsPolicy.Apply(
            "bitget", isBackground: true, haveAcct: false, haveTop: false, needAll);
        Assert.False(bitgetEmpty.NeedLs);

        MarketMetricsEnrichNeeds bitgetFg = MarketMetricsSnapshotLsPolicy.Apply(
            "bitget", isBackground: false, haveAcct: false, haveTop: false, needAll);
        Assert.False(bitgetFg.NeedLs);

        MarketMetricsEnrichNeeds okxFg = MarketMetricsSnapshotLsPolicy.Apply(
            "okx", isBackground: false, haveAcct: false, haveTop: false, needAll);
        Assert.True(okxFg.NeedLs);
    }

    [Fact]
    public void BitgetLsOwnerLogic_DirectRestOnlyInOwnerScope()
    {
        Assert.False(BitgetLsOwnerLogic.ShouldAllowDirectLsRest("bitget", isOwnerScope: false));
        Assert.True(BitgetLsOwnerLogic.ShouldAllowDirectLsRest("bitget", isOwnerScope: true));
        Assert.True(BitgetLsOwnerLogic.ShouldAllowDirectLsRest("okx", isOwnerScope: false));
        Assert.True(BitgetLsOwnerLogic.ShouldAllowDirectLsRest("binance", isOwnerScope: false));
    }

    [Fact]
    public void BitgetLsOwnerLogic_PausesInOpenWindow()
    {
        DateTime boundary = new DateTime(2026, 8, 22, 8, 0, 0, DateTimeKind.Utc);
        Assert.True(BitgetLsOwnerLogic.ShouldPauseCrawl(
            boundary,
            openWindowGuardEnabled: true,
            intervalHours: 8,
            pre: TimeSpan.FromMinutes(7),
            post: TimeSpan.FromMinutes(3)));
        Assert.False(BitgetLsOwnerLogic.ShouldPauseCrawl(
            boundary.AddHours(2),
            openWindowGuardEnabled: true,
            intervalHours: 8,
            pre: TimeSpan.FromMinutes(7),
            post: TimeSpan.FromMinutes(3)));
        Assert.False(BitgetLsOwnerLogic.ShouldPauseCrawl(
            boundary,
            openWindowGuardEnabled: false,
            intervalHours: 8,
            pre: TimeSpan.FromMinutes(7),
            post: TimeSpan.FromMinutes(3)));
    }

    [Fact]
    public void BitgetLsOwnerQueue_OfferDedupesCapAndExpires()
    {
        var q = new BitgetLsOwnerQueue();
        DateTime t0 = new DateTime(2026, 8, 22, 6, 0, 0, DateTimeKind.Utc);
        Assert.True(q.Offer("btc/usdt", t0, maxQueue: 2, maxAgeSec: 60));
        Assert.False(q.Offer("BTC/USDT", t0.AddSeconds(1), maxQueue: 2, maxAgeSec: 60));
        Assert.True(q.Offer("ETH/USDT", t0, maxQueue: 2, maxAgeSec: 60));
        Assert.True(q.Offer("SOL/USDT", t0, maxQueue: 2, maxAgeSec: 60));
        Assert.Equal(2, q.Count);
        Assert.False(q.Contains("BTC/USDT"));
        Assert.True(q.Contains("SOL/USDT"));

        Assert.True(q.TryTake(t0.AddSeconds(1), maxAgeSec: 60, out string first));
        Assert.Equal("ETH/USDT", first);

        q.Clear();
        Assert.True(q.Offer("ACE/USDT", t0, maxQueue: 10, maxAgeSec: 30));
        Assert.False(q.TryTake(t0.AddSeconds(31), maxAgeSec: 30, out _));
    }

    [Fact]
    public void BitgetLsOwnerLogic_AcctTopGapShorterThanInterval()
    {
        Assert.Equal(2000, BitgetLsOwnerLogic.IntervalMs);
        Assert.True(BitgetLsOwnerLogic.AcctTopGapMs > 0);
        Assert.True(BitgetLsOwnerLogic.AcctTopGapMs < BitgetLsOwnerLogic.IntervalMs);
    }

    [Fact]
    public void BitgetLsOwnerQueue_ReofferAfterTake_RoundRobin()
    {
        var q = new BitgetLsOwnerQueue();
        DateTime t0 = new DateTime(2026, 8, 22, 6, 0, 0, DateTimeKind.Utc);
        Assert.True(q.Offer("BTC/USDT", t0, maxQueue: 10, maxAgeSec: 1800));
        Assert.True(q.TryTake(t0.AddSeconds(1), maxAgeSec: 1800, out string taken));
        Assert.Equal("BTC/USDT", taken);
        Assert.Equal(0, q.Count);
        Assert.True(q.Offer("BTC/USDT", t0.AddSeconds(2), maxQueue: 10, maxAgeSec: 1800));
        Assert.Equal(1, q.Count);
        Assert.True(q.Contains("BTC/USDT"));
    }

    [Fact]
    public async Task TryFetchLs_BitgetMiss_EnqueuesWithoutOwnerRest()
    {
        bool prev = BitgetLsOwner.AutoStart;
        BitgetLsOwner.AutoStart = false;
        BitgetLsOwner.ClearPending();
        MarketMetricsHub.Clear();
        try
        {
            decimal ls = await ExchangeMarketMetricsFetcher.TryFetchLsRatioAccountsAsync(
                "bitget",
                "ACE/USDT",
                new FundingRestFetchOptions { TimeoutSeconds = 1 },
                CancellationToken.None);
            Assert.Equal(0m, ls);
            Assert.Equal(1, BitgetLsOwner.PendingCount);
        }
        finally
        {
            BitgetLsOwner.ClearPending();
            BitgetLsOwner.AutoStart = prev;
        }
    }

    [Fact]
    public async Task EnrichRowAsync_BitgetLsGap_EnqueuesAndKeepsStale()
    {
        bool prev = BitgetLsOwner.AutoStart;
        BitgetLsOwner.AutoStart = false;
        BitgetLsOwner.ClearPending();
        MarketMetricsHub.Clear();
        try
        {
            MarketMetricsHub.Set("bitget", "oi_contracts", "DOGE/USDT", 12m);
            MarketMetricsHub.Set("bitget", "vol24h", "DOGE/USDT", 1000m);
            MarketMetricsHub.Set("bitget", "ls_acct", "DOGE/USDT", 0.95m);
            MarketMetricsHub.Set("bitget", "ls_top", "DOGE/USDT", 1.05m);

            var row = new FundingMetricsRow
            {
                ExchangeId = "bitget",
                Symbol = "DOGE/USDT",
                MarkPrice = 0.1m
            };

            await ExchangeMarketMetricsFetcher.EnrichRowAsync(
                row,
                new FundingRestFetchOptions { TimeoutSeconds = 1, RequestDelayMs = 0 },
                oiBatch: null,
                CancellationToken.None);

            Assert.Equal(0.95m, row.LsRatioAccounts);
            Assert.Equal(0, BitgetLsOwner.PendingCount);

            MarketMetricsHub.Clear();
            MarketMetricsHub.Set("bitget", "oi_contracts", "DOGE/USDT", 12m);
            MarketMetricsHub.Set("bitget", "vol24h", "DOGE/USDT", 1000m);

            await ExchangeMarketMetricsFetcher.EnrichRowAsync(
                row,
                new FundingRestFetchOptions { TimeoutSeconds = 1, RequestDelayMs = 0 },
                oiBatch: null,
                CancellationToken.None);

            Assert.Equal(1, BitgetLsOwner.PendingCount);
            Assert.Equal(12m, row.OpenInterest);
        }
        finally
        {
            BitgetLsOwner.ClearPending();
            BitgetLsOwner.AutoStart = prev;
        }
    }
}
