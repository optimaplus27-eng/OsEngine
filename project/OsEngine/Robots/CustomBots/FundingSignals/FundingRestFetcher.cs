/**
 * Public REST funding fetcher — только монеты из shortlist (без OsEngine Screener).
 * Порт: FundingArbitrageSignalsBot requests_fetcher.py
 */
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OsEngine.Robots.Arbitrage.FundingSignals
{
    public sealed class FundingRestFetchOptions
    {
        public int RequestDelayMs { get; set; } = 200;
        public int TimeoutSeconds { get; set; } = 15;
    }

    public sealed class FundingRestFetchResult
    {
        public List<FundingMetricsRow> Metrics { get; set; } = new List<FundingMetricsRow>();
        public int RequestCount { get; set; }
        public int FailedCount { get; set; }
        public TimeSpan Elapsed { get; set; }
    }

    public static class FundingRestFetcher
    {
        private static readonly HttpClient HttpClient = CreateHttpClient();
        private static readonly HashSet<string> SupportedExchanges = new(StringComparer.OrdinalIgnoreCase)
        {
            "binance", "bybit", "okx", "bitget"
        };

        private static readonly Dictionary<string, string> SymbolAliases = new(StringComparer.OrdinalIgnoreCase)
        {
            ["MATIC"] = "POLYGON"
        };

        public static FundingRestFetchResult FetchAllExchanges(
            IReadOnlyList<string> exchangeIds,
            IReadOnlyDictionary<string, decimal> commissions,
            IReadOnlyList<string> standardSymbols,
            FundingRestFetchOptions options = null,
            CancellationToken cancellationToken = default)
        {
            return FetchAllExchangesAsync(exchangeIds, commissions, standardSymbols, options, cancellationToken)
                .GetAwaiter()
                .GetResult();
        }

        public static async Task<FundingRestFetchResult> FetchAllExchangesAsync(
            IReadOnlyList<string> exchangeIds,
            IReadOnlyDictionary<string, decimal> commissions,
            IReadOnlyList<string> standardSymbols,
            FundingRestFetchOptions options = null,
            CancellationToken cancellationToken = default)
        {
            options ??= new FundingRestFetchOptions();
            var result = new FundingRestFetchResult();
            var started = DateTime.UtcNow;
            var symbols = NormalizeSymbolList(standardSymbols);

            if (symbols.Count == 0)
            {
                result.Elapsed = DateTime.UtcNow - started;
                return result;
            }

            foreach (string exchangeId in exchangeIds.Where(x => !string.IsNullOrWhiteSpace(x)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                string ex = exchangeId.Trim().ToLowerInvariant();
                if (!SupportedExchanges.Contains(ex))
                {
                    continue;
                }

                decimal commission = commissions != null && commissions.TryGetValue(ex, out decimal c) ? c : 0.001m;
                var batch = await FetchExchangeAsync(ex, symbols, commission, options, cancellationToken)
                    .ConfigureAwait(false);
                result.Metrics.AddRange(batch.Metrics);
                result.RequestCount += batch.RequestCount;
                result.FailedCount += batch.FailedCount;
            }

            result.Elapsed = DateTime.UtcNow - started;
            return result;
        }

        public static string NormalizeBaseCoin(string symbol)
        {
            return FundingSymbolNormalizer.BaseCoinFromSymbol(
                FundingSymbolNormalizer.ToStandardSymbol(symbol));
        }

        public static string ToMarketSymbol(string exchangeId, string standardSymbol)
        {
            string baseCoin = NormalizeBaseCoin(standardSymbol);
            if (string.IsNullOrEmpty(baseCoin))
            {
                return string.Empty;
            }

            string normalized = NormalizeBaseForExchange(baseCoin, exchangeId);

            return exchangeId.Trim().ToLowerInvariant() switch
            {
                "binance" => normalized + "USDT",
                "bybit" => normalized + "USDT",
                "okx" => normalized + "-USDT-SWAP",
                "bitget" => normalized + "USDT",
                _ => string.Empty
            };
        }

        public static DateTime? ParseTimestamp(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }

            string trimmed = value.Trim();
            if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out long raw))
            {
                if (raw > 1_000_000_000_000L)
                {
                    raw /= 1000;
                }

                return DateTimeOffset.FromUnixTimeSeconds(raw).UtcDateTime;
            }

            if (DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset dto))
            {
                return dto.UtcDateTime;
            }

            return null;
        }

        internal static DateTime? ParseNextFundingTime(JsonElement element)
        {
            foreach (string key in new[] { "nextFundingTime", "nextFundTime", "fundingTime" })
            {
                if (element.TryGetProperty(key, out JsonElement prop))
                {
                    DateTime? parsed = prop.ValueKind == JsonValueKind.String
                        ? ParseTimestamp(prop.GetString())
                        : prop.ValueKind == JsonValueKind.Number
                            ? ParseTimestamp(prop.GetRawText())
                            : null;
                    if (parsed.HasValue)
                    {
                        return parsed;
                    }
                }
            }

            return null;
        }

        private static HttpClient CreateHttpClient()
        {
            var client = new HttpClient
            {
                Timeout = TimeSpan.FromSeconds(30)
            };
            client.DefaultRequestHeaders.TryAddWithoutValidation(
                "User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
            return client;
        }

        private static List<string> NormalizeSymbolList(IReadOnlyList<string> symbols)
        {
            return symbols
                .Select(s => FundingSymbolNormalizer.ToStandardSymbol(s?.Trim() ?? string.Empty))
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static string NormalizeBaseForExchange(string baseCoin, string exchangeId)
        {
            if (exchangeId.Equals("bybit", StringComparison.OrdinalIgnoreCase) &&
                SymbolAliases.TryGetValue(baseCoin, out string alias))
            {
                return alias;
            }

            return baseCoin;
        }

        private static async Task<FundingRestFetchResult> FetchExchangeAsync(
            string exchangeId,
            IReadOnlyList<string> symbols,
            decimal commission,
            FundingRestFetchOptions options,
            CancellationToken cancellationToken)
        {
            var result = new FundingRestFetchResult();

            foreach (string symbol in symbols)
            {
                cancellationToken.ThrowIfCancellationRequested();
                result.RequestCount++;

                try
                {
                    FundingMetricsRow row = exchangeId switch
                    {
                        "binance" => await FetchBinanceAsync(symbol, commission, options, cancellationToken)
                            .ConfigureAwait(false),
                        "bybit" => await FetchBybitAsync(symbol, commission, options, cancellationToken)
                            .ConfigureAwait(false),
                        "okx" => await FetchOkxAsync(symbol, commission, options, cancellationToken)
                            .ConfigureAwait(false),
                        "bitget" => await FetchBitgetAsync(symbol, commission, options, cancellationToken)
                            .ConfigureAwait(false),
                        _ => null
                    };

                    if (row != null)
                    {
                        result.Metrics.Add(row);
                    }
                    else
                    {
                        result.FailedCount++;
                    }
                }
                catch
                {
                    result.FailedCount++;
                }

                if (options.RequestDelayMs > 0)
                {
                    await Task.Delay(options.RequestDelayMs, cancellationToken).ConfigureAwait(false);
                }
            }

            return result;
        }

        private static async Task<FundingMetricsRow> FetchBinanceAsync(
            string symbol,
            decimal commission,
            FundingRestFetchOptions options,
            CancellationToken cancellationToken)
        {
            string market = ToMarketSymbol("binance", symbol);
            string url = $"https://fapi.binance.com/fapi/v1/premiumIndex?symbol={Uri.EscapeDataString(market)}";
            using JsonDocument doc = await GetJsonAsync(url, options.TimeoutSeconds, cancellationToken).ConfigureAwait(false);
            JsonElement root = doc.RootElement;

            decimal rate = ParseDecimal(root, "lastFundingRate");
            decimal mark = ParseDecimal(root, "markPrice");
            if (mark <= 0)
            {
                return null;
            }

            return BuildRow("binance", symbol, rate, mark, commission, ParseNextFundingTime(root), 480);
        }

        private static async Task<FundingMetricsRow> FetchBybitAsync(
            string symbol,
            decimal commission,
            FundingRestFetchOptions options,
            CancellationToken cancellationToken)
        {
            string market = ToMarketSymbol("bybit", symbol);
            string url =
                $"https://api.bybit.com/v5/market/tickers?category=linear&symbol={Uri.EscapeDataString(market)}";
            using JsonDocument doc = await GetJsonAsync(url, options.TimeoutSeconds, cancellationToken).ConfigureAwait(false);
            JsonElement root = doc.RootElement;

            if (root.TryGetProperty("retCode", out JsonElement retCode) && retCode.GetInt32() != 0)
            {
                return null;
            }

            if (!root.TryGetProperty("result", out JsonElement result) ||
                !result.TryGetProperty("list", out JsonElement list) ||
                list.GetArrayLength() == 0)
            {
                return null;
            }

            JsonElement item = list[0];
            decimal rate = ParseDecimal(item, "fundingRate");
            decimal mark = ParseDecimal(item, "indexPrice");
            if (mark <= 0)
            {
                mark = ParseDecimal(item, "markPrice");
            }

            if (mark <= 0)
            {
                return null;
            }

            return BuildRow("bybit", symbol, rate, mark, commission, ParseNextFundingTime(item), 480);
        }

        private static async Task<FundingMetricsRow> FetchOkxAsync(
            string symbol,
            decimal commission,
            FundingRestFetchOptions options,
            CancellationToken cancellationToken)
        {
            string market = ToMarketSymbol("okx", symbol);
            string url = $"https://www.okx.com/api/v5/public/funding-rate?instId={Uri.EscapeDataString(market)}";
            using JsonDocument doc = await GetJsonAsync(url, options.TimeoutSeconds, cancellationToken).ConfigureAwait(false);
            JsonElement root = doc.RootElement;

            if (!root.TryGetProperty("code", out JsonElement code) || code.GetString() != "0")
            {
                return null;
            }

            if (!root.TryGetProperty("data", out JsonElement data) || data.GetArrayLength() == 0)
            {
                return null;
            }

            JsonElement item = data[0];
            decimal rate = ParseDecimal(item, "fundingRate");
            decimal mark = await FetchOkxMarkPriceAsync(symbol, options, cancellationToken).ConfigureAwait(false);
            if (mark <= 0)
            {
                return null;
            }

            return BuildRow("okx", symbol, rate, mark, commission, ParseNextFundingTime(item), 480);
        }

        private static async Task<decimal> FetchOkxMarkPriceAsync(
            string symbol,
            FundingRestFetchOptions options,
            CancellationToken cancellationToken)
        {
            string baseCoin = NormalizeBaseCoin(symbol);
            string url = $"https://www.okx.com/api/v5/market/index-tickers?instId={Uri.EscapeDataString(baseCoin + "-USDT")}";
            using JsonDocument doc = await GetJsonAsync(url, options.TimeoutSeconds, cancellationToken).ConfigureAwait(false);
            JsonElement root = doc.RootElement;

            if (!root.TryGetProperty("code", out JsonElement code) || code.GetString() != "0")
            {
                return 0m;
            }

            if (!root.TryGetProperty("data", out JsonElement data) || data.GetArrayLength() == 0)
            {
                return 0m;
            }

            return ParseDecimal(data[0], "idxPx");
        }

        private static async Task<FundingMetricsRow> FetchBitgetAsync(
            string symbol,
            decimal commission,
            FundingRestFetchOptions options,
            CancellationToken cancellationToken)
        {
            string market = ToMarketSymbol("bitget", symbol);
            string url =
                $"https://api.bitget.com/api/v2/mix/market/ticker?symbol={Uri.EscapeDataString(market)}&productType=USDT-FUTURES";
            using JsonDocument doc = await GetJsonAsync(url, options.TimeoutSeconds, cancellationToken).ConfigureAwait(false);
            JsonElement root = doc.RootElement;

            string apiCode = root.TryGetProperty("code", out JsonElement codeEl) ? codeEl.GetString() ?? string.Empty : string.Empty;
            if (apiCode != "00000" && apiCode != "0")
            {
                return null;
            }

            if (!root.TryGetProperty("data", out JsonElement data))
            {
                return null;
            }

            JsonElement item = data.ValueKind == JsonValueKind.Array && data.GetArrayLength() > 0
                ? data[0]
                : data;

            decimal rate = ParseDecimal(item, "fundingRate");
            decimal mark = ParseDecimal(item, "markPrice");
            if (mark <= 0)
            {
                mark = ParseDecimal(item, "markPx");
            }

            if (mark <= 0)
            {
                mark = ParseDecimal(item, "lastPr");
            }

            if (mark <= 0)
            {
                return null;
            }

            return BuildRow("bitget", symbol, rate, mark, commission, ParseNextFundingTime(item), 480);
        }

        private static async Task<JsonDocument> GetJsonAsync(
            string url,
            int timeoutSeconds,
            CancellationToken cancellationToken)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(Math.Max(timeoutSeconds, 5)));
            using HttpResponseMessage response = await HttpClient.GetAsync(url, cts.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            string body = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            return JsonDocument.Parse(body);
        }

        private static FundingMetricsRow BuildRow(
            string exchangeId,
            string symbol,
            decimal fundingRate,
            decimal markPrice,
            decimal commission,
            DateTime? nextFunding,
            int intervalMinutes)
        {
            string standard = FundingSymbolNormalizer.ToStandardSymbol(symbol);
            string baseCoin = FundingSymbolNormalizer.BaseCoinFromSymbol(standard);

            return new FundingMetricsRow
            {
                ExchangeId = exchangeId,
                Symbol = standard,
                BaseCoin = baseCoin,
                FundingRate = fundingRate,
                MarkPrice = markPrice,
                Commission = commission,
                FundingIntervalMinutes = intervalMinutes,
                NextFundingTime = FundingTimeHelper.ResolveNextFundingTime(nextFunding, intervalMinutes)
            };
        }

        private static decimal ParseDecimal(JsonElement element, string propertyName)
        {
            if (!element.TryGetProperty(propertyName, out JsonElement prop))
            {
                return 0m;
            }

            if (prop.ValueKind == JsonValueKind.Number)
            {
                return prop.GetDecimal();
            }

            string text = prop.GetString();
            if (string.IsNullOrWhiteSpace(text))
            {
                return 0m;
            }

            return decimal.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out decimal value)
                ? value
                : 0m;
        }
    }
}
