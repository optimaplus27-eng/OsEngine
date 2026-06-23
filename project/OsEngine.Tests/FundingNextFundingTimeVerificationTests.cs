using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OsEngine.Robots.Arbitrage;
using OsEngine.Robots.Arbitrage.FundingSignals;
using Xunit;
using Xunit.Abstractions;

namespace OsEngine.Tests;

/// <summary>
/// Проверка NextFundingTime через публичные REST API 4 бирж (как scanner / FundingDataTester baseline).
/// OsEngine tab.Funding требует live Connect в UI — здесь верифицируем REST-источник для монет из CSV.
/// </summary>
public class FundingNextFundingTimeVerificationTests
{
    private const string DefaultCsvPath = @"C:\FundingArbitrageSignalsBot\data\signals\current.csv";
    private readonly ITestOutputHelper _output;

    public FundingNextFundingTimeVerificationTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public void RestFetcher_AllExchanges_NextFundingTime_NotDefault_ForCsvOrFallbackCoins()
    {
        var symbols = LoadSymbolsFromCsvOrFallback();
        var exchanges = new[] { "binance", "bybit", "okx", "bitget" };
        var commissions = exchanges.ToDictionary(x => x, _ => 0.001m, StringComparer.OrdinalIgnoreCase);

        var result = FundingRestFetcher.FetchAllExchanges(
            exchanges,
            commissions,
            symbols,
            new FundingRestFetchOptions { RequestDelayMs = 300, TimeoutSeconds = 20 });

        _output.WriteLine($"Symbols: {string.Join(", ", symbols)}");
        _output.WriteLine($"REST rows: {result.Metrics.Count}, requests={result.RequestCount}, failed={result.FailedCount}");

        Assert.True(result.Metrics.Count > 0, "REST fetch returned no metrics");

        var now = DateTime.UtcNow;
        var invalidRows = new List<string>();

        foreach (var row in result.Metrics)
        {
            DateTime? next = row.NextFundingTime;
            bool valid = next.HasValue && next.Value.Year > 1970 && next.Value > now;
            _output.WriteLine(
                $"[{row.ExchangeId}] {row.Symbol}: rate={row.FundingRate}, next={next:O}, valid={valid}");

            if (!valid)
            {
                invalidRows.Add($"{row.ExchangeId}/{row.Symbol}: NextFundingTime invalid ({next})");
            }
        }

        Assert.True(invalidRows.Count == 0, string.Join(Environment.NewLine, invalidRows));

        // Минимум 2 биржи на символ (не все монеты листятся на OKX/bitget)
        foreach (string symbol in symbols)
        {
            int count = result.Metrics.Count(m => m.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase));
            _output.WriteLine($"Coverage {symbol}: {count}/{exchanges.Length} exchanges");
            Assert.True(count >= 2, $"{symbol}: only {count} exchange(s) returned data");
        }
    }

    [Fact]
    public void RestFetcher_BtcEth_AllFourExchanges_NextFundingTime_Valid()
    {
        var symbols = new List<string> { "BTC/USDT", "ETH/USDT" };
        var exchanges = new[] { "binance", "bybit", "okx", "bitget" };
        var commissions = exchanges.ToDictionary(x => x, _ => 0.001m, StringComparer.OrdinalIgnoreCase);

        var result = FundingRestFetcher.FetchAllExchanges(exchanges, commissions, symbols);

        Assert.True(result.Metrics.Count >= 8, $"Expected ≥8 rows, got {result.Metrics.Count}");

        var now = DateTime.UtcNow;
        foreach (string exchange in exchanges)
        {
            foreach (string symbol in symbols)
            {
                var row = result.Metrics.FirstOrDefault(m =>
                    m.ExchangeId.Equals(exchange, StringComparison.OrdinalIgnoreCase) &&
                    m.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase));

                Assert.NotNull(row);
                Assert.True(row.NextFundingTime.HasValue && row.NextFundingTime.Value.Year > 1970);
                Assert.True(row.NextFundingTime.Value > now);
                _output.WriteLine($"{exchange} {symbol}: next={row.NextFundingTime:O}");
            }
        }
    }

    private static List<string> LoadSymbolsFromCsvOrFallback()
    {
        if (File.Exists(DefaultCsvPath))
        {
            var records = SignalCsvParser.ParseFile(DefaultCsvPath);
            if (records.Count > 0)
            {
                return records
                    .Select(r => r.Symbol)
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(5)
                    .ToList();
            }
        }

        return new List<string> { "BTC/USDT", "ETH/USDT", "SOL/USDT" };
    }
}
