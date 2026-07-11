using System.Globalization;
using OsEngine.Robots.Arbitrage;
using OsEngine.Robots.Arbitrage.FundingSignals;
using Xunit;

namespace OsEngine.Tests;

public class FundingSignalsServiceTests
{
    [Fact]
    public void FundingSignalsVersion_IsSet()
    {
        Assert.Equal("1.3.1", FundingSignalsVersion.Version);
        Assert.Equal("FundingSignalsService", FundingSignalsVersion.ServiceName);
    }

    [Fact]
    public void CalculateLiquidityScore_UsesOiUsdtOverVolume24h()
    {
        decimal score = FundingMetricsCalculator.CalculateLiquidityScore(
            openInterest: 50_000m,
            markPrice: 100_000m,
            volume24h: 10_000_000_000m);

        Assert.Equal(0.5m, score);
    }

    [Fact]
    public void CalculateLiquidityScore_IsComparableAcrossPriceLevels()
    {
        decimal btc = FundingMetricsCalculator.CalculateLiquidityScore(50_000m, 100_000m, 10_000_000_000m);
        decimal shib = FundingMetricsCalculator.CalculateLiquidityScore(100_000_000_000m, 0.00001m, 500_000_000m);

        Assert.Equal(0.5m, btc);
        Assert.Equal(0.002m, shib);
        Assert.True(btc > shib);
    }

    [Theory]
    [InlineData(0, 100_000, 1_000_000)]
    [InlineData(1_000, 0, 1_000_000)]
    [InlineData(1_000, 100_000, 0)]
    public void CalculateLiquidityScore_ReturnsZero_WhenInputInvalid(
        decimal openInterest,
        decimal markPrice,
        decimal volume24h)
    {
        Assert.Equal(0m, FundingMetricsCalculator.CalculateLiquidityScore(openInterest, markPrice, volume24h));
    }

    [Fact]
    public void EnrichLiquidity_RecalculatesFromOiMarkPriceAndVolume()
    {
        var rows = new List<FundingMetricsRow>
        {
            new()
            {
                ExchangeId = "binance",
                Symbol = "BTCUSDT",
                BaseCoin = "BTC",
                MarkPrice = 100_000m,
                OpenInterest = 50_000m,
                Volume24h = 10_000_000_000m,
                LiquidityScore = 999m
            }
        };

        var enriched = FundingMetricsCalculator.EnrichLiquidity(rows);

        Assert.Single(enriched);
        Assert.Equal(0.5m, enriched[0].LiquidityScore);
        Assert.Equal("BTC/USDT", enriched[0].Symbol);
    }

    [Fact]
    public void PnlCalculator_AssignsLongShortByRate()
    {
        var legA = new PnlLegInput
        {
            ExchangeId = "binance",
            FundingRate = 0.0001m,
            MarkPrice = 50000m,
            Commission = 0.0001m
        };
        var legB = new PnlLegInput
        {
            ExchangeId = "bybit",
            FundingRate = 0.001m,
            MarkPrice = 50000m,
            Commission = 0.0001m
        };

        Assert.True(FundingPnlCalculator.TryCalculatePnl(10000m, legA, legB, out var signal, "BTC/USDT"));
        Assert.Equal("binance", signal.LegLongExchange);
        Assert.Equal("bybit", signal.LegShortExchange);
        Assert.Equal(0.0009m, signal.SpreadFund);
        Assert.True(signal.PnlPct > 0);
    }

    [Fact]
    public void PnlCalculator_ZeroSpread_ReturnsFalse()
    {
        var leg = new PnlLegInput
        {
            ExchangeId = "binance",
            FundingRate = 0.001m,
            MarkPrice = 100m,
            Commission = 0.001m
        };

        Assert.False(FundingPnlCalculator.TryCalculatePnl(10000m, leg, leg, out _, "ETH/USDT"));
    }

    [Fact]
    public void SignalEngine_BestSignalPerSymbol()
    {
        var metrics = new List<FundingMetricsRow>
        {
            Row("binance", "BTC", 0.0m, 50000m),
            Row("bybit", "BTC", 0.001m, 50000m),
            Row("okx", "BTC", 0.0005m, 50000m),
            Row("binance", "ETH", 0.0002m, 3000m),
            Row("bybit", "ETH", 0.0008m, 3000m)
        };

        var config = new SignalEngineConfig { TradeAmountPerLeg = 10000m, LiquidityThreshold = 0m };
        var signals = FundingSignalEngine.GenerateAllSymbolSignals(metrics, config);

        Assert.Equal(2, signals.Count);
        Assert.Contains(signals, s => s.Symbol == "BTC/USDT");
        Assert.Contains(signals, s => s.Symbol == "ETH/USDT");
    }

    [Fact]
    public void SignalEngine_GenerateExportSignals_AllPairsWithoutFilters()
    {
        var metrics = new List<FundingMetricsRow>
        {
            Row("binance", "BTC", 0.0m, 50000m),
            Row("bybit", "BTC", 0.001m, 50000m),
            Row("okx", "BTC", 0.0005m, 50000m),
            Row("binance", "ETH", 0.0002m, 3000m),
            Row("bybit", "ETH", 0.0002m, 3000m)
        };

        var signals = FundingSignalEngine.GenerateExportSignals(metrics);

        Assert.Equal(4, signals.Count);
        Assert.Contains(signals, s => s.Symbol == "BTC/USDT" && s.LegLongExchange == "binance" && s.LegShortExchange == "bybit");
        Assert.Contains(signals, s => s.Symbol == "ETH/USDT" && s.SpreadFund == 0m);
        Assert.All(signals, s => Assert.Equal(0m, s.PnlPct));
    }

    [Fact]
    public void SignalFilters_RequirePositivePnl()
    {
        var signals = new List<ArbitrageSignalRecord>
        {
            new() { PnlPct = 0.05m, NetProfit = 10m },
            new() { PnlPct = -0.01m, NetProfit = -2m }
        };

        var filtered = FundingSignalFilters.FilterPositivePnl(signals, true);
        Assert.Single(filtered);
        Assert.Equal(0.05m, filtered[0].PnlPct);
    }

    [Fact]
    public void SignalFilters_FundingTimeFilter_1h()
    {
        var now = new DateTime(2026, 6, 22, 7, 0, 0, DateTimeKind.Utc);
        var signals = new List<ArbitrageSignalRecord>
        {
            new()
            {
                PnlPct = 0.1m,
                NextFundingLongTime = now.AddMinutes(30),
                NextFundingShortTime = now.AddMinutes(40)
            },
            new()
            {
                PnlPct = 0.2m,
                NextFundingLongTime = now.AddHours(5),
                NextFundingShortTime = now.AddHours(5)
            }
        };

        var filtered = FundingSignalFilters.FilterByFundingTime(signals, 1, now);
        Assert.Single(filtered);
        Assert.Equal(0.1m, filtered[0].PnlPct);
    }

    [Fact]
    public void ShortlistBuilder_RequiresTwoExchangesAndFundingWindow()
    {
        var now = new DateTime(2026, 6, 22, 6, 0, 0, DateTimeKind.Utc);
        var metrics = new List<FundingMetricsRow>
        {
            Row("binance", "BTC", 0.0m, 50000m, now.AddHours(2)),
            Row("bybit", "BTC", 0.002m, 50000m, now.AddHours(2)),
            Row("binance", "SOL", 0.001m, 100m, now.AddHours(12)),
            Row("bybit", "SOL", 0.001m, 100m, now.AddHours(12))
        };

        var options = new ShortlistOptions { ShortlistSize = 5, ScanFundingWindowHours = 8 };
        var shortlist = FundingShortlistBuilder.BuildShortlist(metrics, options, now);

        Assert.Single(shortlist);
        Assert.Equal("BTC", shortlist[0].BaseCoin);
        Assert.True(shortlist[0].SpreadFund > 0);
    }

    [Fact]
    public void CsvWriter_RoundTrip_CompatibleWithParser()
    {
        var now = new DateTime(2026, 6, 22, 6, 50, 33, DateTimeKind.Utc);
        var signals = new List<ArbitrageSignalRecord>
        {
            new()
            {
                Symbol = "BTC/USDT",
                LegLongExchange = "binance",
                LegShortExchange = "bybit",
                FundingRateLong = 0m,
                FundingRateShort = 0.001m,
                SpreadFund = 0.001m,
                NetProfit = 10m,
                PnlPct = 0.05m,
                Capital = 20000m,
                TotalCommissions = 0m,
                LiquidityScore = 2m,
                FundingIntervalMinutes = 480,
                NextFundingLongTime = new DateTime(2026, 6, 22, 8, 0, 0, DateTimeKind.Utc),
                NextFundingShortTime = new DateTime(2026, 6, 22, 8, 0, 0, DateTimeKind.Utc),
                CreatedAt = now
            }
        };

        var lines = SignalCsvWriter.BuildLines(signals, now);
        var records = SignalCsvParser.ParseLines(lines);

        Assert.Single(records);
        Assert.Equal("BTC/USDT", records[0].Symbol);
        Assert.Equal("binance", records[0].LegLongExchange);
        Assert.Equal(0.05m, records[0].PnlPct);
        Assert.NotNull(records[0].NextFundingLongTime);
    }

    [Fact]
    public void SymbolNormalizer_UnifiesFormats()
    {
        Assert.Equal("BTC/USDT", FundingSymbolNormalizer.ToStandardSymbol("BTCUSDT"));
        Assert.Equal("ETH/USDT", FundingSymbolNormalizer.ToStandardSymbol("ETH/USDT"));
        Assert.Equal("SOL", FundingSymbolNormalizer.BaseCoinFromSymbol("SOL/USDT"));
    }

    [Fact]
    public void FormatTimeToFunding_MatchesPythonStyle()
    {
        var now = new DateTime(2026, 6, 22, 6, 0, 0, DateTimeKind.Utc);
        var funding = now.AddHours(1).AddMinutes(9);
        Assert.Equal("1h 9m", FundingTimeHelper.FormatTimeToFunding(funding, now));
    }

    [Fact]
    public void CoinGlassSymbolParser_RowKeyToStandardSymbol()
    {
        Assert.Equal("BTC/USDT", CoinGlassSymbolParser.RowKeyToStandardSymbol("BTC"));
        Assert.Equal("H/USDT", CoinGlassSymbolParser.RowKeyToStandardSymbol("H"));
        Assert.Equal("ETH/USDT", CoinGlassSymbolParser.RowKeyToStandardSymbol("ETH/USDT"));
        Assert.Equal(string.Empty, CoinGlassSymbolParser.RowKeyToStandardSymbol(""));
    }

    [Fact]
    public void CoinGlassSymbolParser_ParseRowKeys_TopN()
    {
        var keys = new[] { "H", "BTC", "ETH", "SOL", "DOGE" };
        var result = CoinGlassSymbolParser.ParseRowKeys(keys, 3);
        Assert.Equal(3, result.Count);
        Assert.Equal("H/USDT", result[0]);
        Assert.Equal("BTC/USDT", result[1]);
        Assert.Equal("ETH/USDT", result[2]);
    }

    [Fact]
    public void CoinGlassSymbolParser_ParseRowKeys_PreservesCoinGlassOrder()
    {
        var keys = new[] { "LAB", "AGLD", "SLX", "LAB", "AMAT", "POWR" };
        var result = CoinGlassSymbolParser.ParseRowKeys(keys, 0);
        Assert.Equal(5, result.Count);
        Assert.Equal("LAB/USDT", result[0]);
        Assert.Equal("AGLD/USDT", result[1]);
        Assert.Equal("SLX/USDT", result[2]);
        Assert.Equal("AMAT/USDT", result[3]);
        Assert.Equal("POWR/USDT", result[4]);
    }

    [Fact]
    public async Task CoinGlassPlaywright_CollectsFullVirtualizedTable()
    {
        var bootstrap = await PlaywrightBootstrap.EnsureReadyAsync(new PlaywrightBootstrapOptions
        {
            AutoInstall = true,
            TimeoutSeconds = 120
        });

        if (!bootstrap.IsReady)
        {
            return;
        }

        var symbols = await CoinGlassPlaywrightScraper.FetchTopSymbolsAsync(
            new CoinGlassScrapeOptions
            {
                TopN = 0,
                RenderWaitMs = 3_000,
                PaginationWaitMs = 1_500,
                TimeoutMs = 120_000
            });

        Assert.True(symbols.Count > 25, $"Ожидали >25 монет после прокрутки, получили {symbols.Count}");
        Assert.Contains(symbols, s => s.StartsWith("SLX/", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith("POWR/", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith("AMAT/", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task PlaywrightBootstrap_ReturnsErrorWhenAutoInstallDisabledAndMissing()
    {
        var result = await PlaywrightBootstrap.EnsureReadyAsync(new PlaywrightBootstrapOptions
        {
            AutoInstall = false,
            TimeoutSeconds = 5
        });

        if (result.IsReady)
        {
            return;
        }

        Assert.False(string.IsNullOrWhiteSpace(result.Message));
    }

    [Fact]
    public void CoinGlassShortlist_IntersectWithAvailable()
    {
        var shortlist = new List<string> { "BTC", "ETH", "SOL", "DOGE" };
        var available = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "BTC", "SOL", "XRP" };

        var result = CoinGlassShortlistClient.IntersectShortlistWithAvailable(shortlist, available);

        Assert.Equal(2, result.Count);
        Assert.Contains("BTC", result);
        Assert.Contains("SOL", result);
    }

    [Fact]
    public void CoinGlassShortlist_BuildPerExchangeShortlist()
    {
        var baseCoins = new List<string> { "BTC", "ETH", "SOL" };
        var perExchange = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["binance"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "BTC", "ETH", "XRP" },
            ["bybit"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "BTC", "SOL" }
        };

        var result = CoinGlassShortlistClient.BuildPerExchangeShortlist(baseCoins, perExchange);

        Assert.Equal(2, result.Count);
        Assert.Equal(new[] { "BTC", "ETH" }, result["binance"]);
        Assert.Equal(new[] { "BTC", "SOL" }, result["bybit"]);
    }

    private static FundingMetricsRow Row(
        string exchangeId,
        string baseCoin,
        decimal fundingRate,
        decimal markPrice,
        DateTime? nextFunding = null)
    {
        return new FundingMetricsRow
        {
            ExchangeId = exchangeId,
            BaseCoin = baseCoin,
            Symbol = $"{baseCoin}/USDT",
            FundingRate = fundingRate,
            MarkPrice = markPrice,
            Commission = 0.0005m,
            NextFundingTime = nextFunding ?? DateTime.UtcNow.AddHours(2)
        };
    }
}
