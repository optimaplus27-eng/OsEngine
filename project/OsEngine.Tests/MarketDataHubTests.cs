using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using OsEngine.Robots.Arbitrage.FundingSignals;
using Xunit;

namespace OsEngine.Tests;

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
}
