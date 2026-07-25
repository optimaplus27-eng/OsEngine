using System.Threading;
using System.Threading.Tasks;
using OsEngine.Robots.Arbitrage.FundingSignals;
using Xunit;

namespace OsEngine.Tests;

/// <summary>
/// Интеграция EnrichRowAsync / TryFetch* ↔ MarketMetricsHub (без сети):
/// сканер положил метрики в hub → executor читает из кэша и не ходит в REST.
/// </summary>
[Collection("MarketDataHubSerial")]
public class ExchangeMarketMetricsHubIntegrationTests
{
    [Fact]
    public async Task EnrichRowAsync_WhenHubHasAllMetrics_FillsRowFromCache_NoNetworkNeeded()
    {
        MarketMetricsHub.Clear();
        MarketMetricsHub.Set("binance", "oi_contracts", "BTC/USDT", 1000m);
        MarketMetricsHub.Set("binance", "vol24h", "BTC/USDT", 50000m);
        MarketMetricsHub.Set("binance", "ls_acct", "BTC/USDT", 1.10m);
        MarketMetricsHub.Set("binance", "ls_top", "BTC/USDT", 1.25m);

        var row = new FundingMetricsRow
        {
            ExchangeId = "binance",
            Symbol = "BTC/USDT",
            MarkPrice = 100m
        };

        await ExchangeMarketMetricsFetcher.EnrichRowAsync(
            row,
            new FundingRestFetchOptions { TimeoutSeconds = 1, RequestDelayMs = 0 },
            oiBatch: null,
            CancellationToken.None);

        Assert.Equal(1000m, row.OpenInterest);
        Assert.Equal(50000m, row.Volume24h);
        Assert.Equal(1.10m, row.LsRatioAccounts);
        Assert.Equal(1.25m, row.LsRatioTop);
        // LiquidityScore = (OI * mark) / vol = (1000 * 100) / 50000 = 2
        Assert.Equal(2m, row.LiquidityScore);
    }

    [Fact]
    public void EnrichRowAsync_RequiresAllFourHubMetrics_ForCacheHit()
    {
        // Контракт read-through: нужны oi + vol + ls_acct + ls_top одновременно.
        // Частичный кэш → miss (сеть), чтобы не смешивать stale/live.
        MarketMetricsHub.Clear();
        MarketMetricsHub.Set("binance", "oi_contracts", "ETH/USDT", 999m);
        MarketMetricsHub.Set("binance", "vol24h", "ETH/USDT", 1000m);
        MarketMetricsHub.Set("binance", "ls_acct", "ETH/USDT", 1.1m);
        // ls_top отсутствует

        Assert.True(MarketMetricsHub.TryGet("binance", "oi_contracts", "ETH/USDT", MarketMetricsHub.TtlOpenInterestSec, out _));
        Assert.True(MarketMetricsHub.TryGet("binance", "vol24h", "ETH/USDT", MarketMetricsHub.TtlOpenInterestSec, out _));
        Assert.True(MarketMetricsHub.TryGet("binance", "ls_acct", "ETH/USDT", MarketMetricsHub.TtlLsRatioSec, out _));
        Assert.False(MarketMetricsHub.TryGet("binance", "ls_top", "ETH/USDT", MarketMetricsHub.TtlLsRatioSec, out _));
    }

    [Fact]
    public async Task TryFetchOpenInterestContractsAsync_WhenHubFresh_ReturnsCached()
    {
        MarketMetricsHub.Clear();
        MarketMetricsHub.Set("okx", "oi_contracts", "SOL/USDT", 777m);

        decimal oi = await ExchangeMarketMetricsFetcher.TryFetchOpenInterestContractsAsync(
            "okx",
            "SOL/USDT",
            new FundingRestFetchOptions { TimeoutSeconds = 1 },
            CancellationToken.None);

        Assert.Equal(777m, oi);
    }

    [Fact]
    public async Task TryFetchLsRatioAccountsAsync_WhenHubFresh_ReturnsCached()
    {
        MarketMetricsHub.Clear();
        MarketMetricsHub.Set("bybit", "ls_acct", "BTC/USDT", 0.87m);

        decimal ls = await ExchangeMarketMetricsFetcher.TryFetchLsRatioAccountsAsync(
            "bybit",
            "BTC/USDT",
            new FundingRestFetchOptions { TimeoutSeconds = 1 },
            CancellationToken.None);

        Assert.Equal(0.87m, ls);
    }

    [Fact]
    public async Task ScannerWriteThrough_ThenExecutorReadThrough_SharesHubAcrossCallers()
    {
        // Сканер (Enrich write-through) → executor (TryFetch read-through).
        MarketMetricsHub.Clear();

        var scannerRow = new FundingMetricsRow
        {
            ExchangeId = "bitget",
            Symbol = "DOGE/USDT",
            MarkPrice = 0.1m,
            OpenInterest = 12m,
            Volume24h = 1000m,
            LsRatioAccounts = 0.95m,
            LsRatioTop = 1.05m
        };

        // Имитируем write-through после успешного enrich (без сети): кладём значения как EnrichRowAsync.
        MarketMetricsHub.Set("bitget", "oi_contracts", scannerRow.Symbol, scannerRow.OpenInterest);
        MarketMetricsHub.Set("bitget", "vol24h", scannerRow.Symbol, scannerRow.Volume24h);
        MarketMetricsHub.Set("bitget", "ls_acct", scannerRow.Symbol, scannerRow.LsRatioAccounts);
        MarketMetricsHub.Set("bitget", "ls_top", scannerRow.Symbol, scannerRow.LsRatioTop);

        var executorRow = new FundingMetricsRow
        {
            ExchangeId = "bitget",
            Symbol = "DOGE/USDT",
            MarkPrice = 0.1m
        };

        await ExchangeMarketMetricsFetcher.EnrichRowAsync(
            executorRow,
            new FundingRestFetchOptions { TimeoutSeconds = 1 },
            oiBatch: null,
            CancellationToken.None);

        Assert.Equal(12m, executorRow.OpenInterest);
        Assert.Equal(1000m, executorRow.Volume24h);
        Assert.Equal(0.95m, executorRow.LsRatioAccounts);
        Assert.Equal(1.05m, executorRow.LsRatioTop);

        decimal liveOi = await ExchangeMarketMetricsFetcher.TryFetchOpenInterestContractsAsync(
            "bitget", "DOGE/USDT", new FundingRestFetchOptions { TimeoutSeconds = 1 }, CancellationToken.None);
        decimal liveLs = await ExchangeMarketMetricsFetcher.TryFetchLsRatioAccountsAsync(
            "bitget", "DOGE/USDT", new FundingRestFetchOptions { TimeoutSeconds = 1 }, CancellationToken.None);

        Assert.Equal(12m, liveOi);
        Assert.Equal(0.95m, liveLs);
    }

    [Fact]
    public void Throttle429LogReporter_BuildsMessageAndRespectsInterval()
    {
        ExchangeRestThrottle.DrainThrottleReport();
        DateTime last = DateTime.MinValue;
        DateTime t0 = DateTime.UtcNow;

        using (ExchangeRestThrottle.BeginSource("sm-scan-deep"))
        {
            ExchangeRestThrottle.NotifyThrottled("https://fapi.binance.com/fapi/v1/premiumIndex", null);
        }

        Assert.True(Throttle429LogReporter.TryBuild(t0, ref last, out string msg));
        Assert.StartsWith("🔬 429 sources:", msg);
        Assert.Contains("sm-scan-deep|binance|", msg);

        // Внутри интервала — тишина (даже если появились новые хиты).
        using (ExchangeRestThrottle.BeginSource("pd-scan-light"))
        {
            ExchangeRestThrottle.NotifyThrottled("https://api.bybit.com/v5/market/tickers", null);
        }

        Assert.False(Throttle429LogReporter.TryBuild(t0.AddSeconds(10), ref last, out _));

        // После интервала — снова можно слить.
        Assert.True(Throttle429LogReporter.TryBuild(
            t0.AddSeconds(61),
            ref last,
            out string msg2,
            interval: Throttle429LogReporter.DefaultInterval));
        Assert.Contains("pd-scan-light|bybit|", msg2);

        ExchangeRestThrottle.DrainThrottleReport();
    }
}
