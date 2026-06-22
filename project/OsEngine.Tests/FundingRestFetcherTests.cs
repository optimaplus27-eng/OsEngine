using OsEngine.Robots.Arbitrage.FundingSignals;
using Xunit;

namespace OsEngine.Tests;

public class FundingRestFetcherTests
{
    [Theory]
    [InlineData("binance", "BTC/USDT", "BTCUSDT")]
    [InlineData("bybit", "ETH/USDT", "ETHUSDT")]
    [InlineData("okx", "SOL/USDT", "SOL-USDT-SWAP")]
    [InlineData("bitget", "BTC/USDT", "BTCUSDT")]
    [InlineData("bybit", "MATIC/USDT", "POLYGONUSDT")]
    public void ToMarketSymbol_MapsExchanges(string exchangeId, string symbol, string expected)
    {
        Assert.Equal(expected, FundingRestFetcher.ToMarketSymbol(exchangeId, symbol));
    }

    [Theory]
    [InlineData("BTCUSDT", "BTC")]
    [InlineData("BTC/USDT", "BTC")]
    [InlineData("btc", "BTC")]
    public void NormalizeBaseCoin_ExtractsBase(string input, string expected)
    {
        Assert.Equal(expected, FundingRestFetcher.NormalizeBaseCoin(input));
    }

    [Theory]
    [InlineData("1704067200000", 2024, 1, 1)]
    [InlineData("1704067200", 2024, 1, 1)]
    public void ParseTimestamp_ParsesUnixMsAndSeconds(string value, int year, int month, int day)
    {
        DateTime? parsed = FundingRestFetcher.ParseTimestamp(value);
        Assert.NotNull(parsed);
        Assert.Equal(year, parsed!.Value.Year);
        Assert.Equal(month, parsed.Value.Month);
        Assert.Equal(day, parsed.Value.Day);
    }

    [Fact]
    public void ParseTimestamp_ReturnsNullForEmpty()
    {
        Assert.Null(FundingRestFetcher.ParseTimestamp(null));
        Assert.Null(FundingRestFetcher.ParseTimestamp(""));
    }

    [Fact]
    public void FetchAllExchanges_EmptySymbols_ReturnsEmptyMetrics()
    {
        var result = FundingRestFetcher.FetchAllExchanges(
            new[] { "binance" },
            new Dictionary<string, decimal> { ["binance"] = 0.001m },
            Array.Empty<string>());

        Assert.Empty(result.Metrics);
        Assert.Equal(0, result.RequestCount);
    }
}
