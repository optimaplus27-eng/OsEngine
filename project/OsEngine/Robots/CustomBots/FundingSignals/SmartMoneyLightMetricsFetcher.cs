/**
 * Pass 1: bulk ticker/OI per exchange для Smart Money scanner (до deep L/S fetch).
 */
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OsEngine.Robots.Arbitrage;

namespace OsEngine.Robots.Arbitrage.FundingSignals
{
    public sealed class SmartMoneyLightSnapshot
    {
        public decimal MaxOpenInterestUsdt { get; set; }
        public decimal MaxVolume24hUsdt { get; set; }
        public int ExchangeCount { get; set; }
    }

    public static class SmartMoneyLightMetricsFetcher
    {
        public static async Task<Dictionary<string, SmartMoneyLightSnapshot>> FetchMergedAsync(
            IReadOnlyList<string> exchangeIds,
            FundingRestFetchOptions options,
            CancellationToken cancellationToken)
        {
            options ??= new FundingRestFetchOptions();
            var merged = new Dictionary<string, SmartMoneyLightSnapshot>(StringComparer.OrdinalIgnoreCase);
            if (exchangeIds == null || exchangeIds.Count == 0)
            {
                return merged;
            }

            var tasks = new List<Task<Dictionary<string, (decimal oiUsdt, decimal volUsdt)>>>();
            foreach (string exchangeId in exchangeIds.Where(x => !string.IsNullOrWhiteSpace(x)))
            {
                string ex = exchangeId.Trim().ToLowerInvariant();
                tasks.Add(FetchExchangeBulkAsync(ex, options, cancellationToken));
            }

            Dictionary<string, (decimal oiUsdt, decimal volUsdt)>[] results =
                await Task.WhenAll(tasks).ConfigureAwait(false);

            foreach (Dictionary<string, (decimal oiUsdt, decimal volUsdt)> perExchange in results)
            {
                if (perExchange == null)
                {
                    continue;
                }

                foreach (KeyValuePair<string, (decimal oiUsdt, decimal volUsdt)> pair in perExchange)
                {
                    if (!merged.TryGetValue(pair.Key, out SmartMoneyLightSnapshot snap))
                    {
                        snap = new SmartMoneyLightSnapshot();
                        merged[pair.Key] = snap;
                    }

                    snap.ExchangeCount++;
                    if (pair.Value.oiUsdt > snap.MaxOpenInterestUsdt)
                    {
                        snap.MaxOpenInterestUsdt = pair.Value.oiUsdt;
                    }

                    if (pair.Value.volUsdt > snap.MaxVolume24hUsdt)
                    {
                        snap.MaxVolume24hUsdt = pair.Value.volUsdt;
                    }
                }
            }

            return merged;
        }

        public static List<string> FilterUniverse(
            IReadOnlyList<string> universe,
            IReadOnlyDictionary<string, SmartMoneyLightSnapshot> snapshots,
            decimal minOpenInterestUsdt,
            decimal minVolume24hUsdt,
            bool failOpenWithoutLightData = true)
        {
            if (universe == null || universe.Count == 0)
            {
                return new List<string>();
            }

            snapshots ??= new Dictionary<string, SmartMoneyLightSnapshot>(StringComparer.OrdinalIgnoreCase);
            var result = new List<string>();

            foreach (string symbol in universe)
            {
                if (string.IsNullOrWhiteSpace(symbol))
                {
                    continue;
                }

                string key = FundingSymbolNormalizer.ToStandardSymbol(symbol);
                if (!snapshots.TryGetValue(key, out SmartMoneyLightSnapshot snap) || snap.ExchangeCount == 0)
                {
                    if (failOpenWithoutLightData)
                    {
                        result.Add(key);
                    }

                    continue;
                }

                if (snap.MaxOpenInterestUsdt < minOpenInterestUsdt)
                {
                    continue;
                }

                if (minVolume24hUsdt > 0m && snap.MaxVolume24hUsdt < minVolume24hUsdt)
                {
                    continue;
                }

                result.Add(key);
            }

            return result
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static async Task<Dictionary<string, (decimal oiUsdt, decimal volUsdt)>> FetchExchangeBulkAsync(
            string exchangeId,
            FundingRestFetchOptions options,
            CancellationToken cancellationToken)
        {
            return exchangeId switch
            {
                "binance" => await FetchBinanceBulkAsync(options, cancellationToken).ConfigureAwait(false),
                "bybit" => await FetchBybitBulkAsync(options, cancellationToken).ConfigureAwait(false),
                "okx" => await FetchOkxBulkAsync(options, cancellationToken).ConfigureAwait(false),
                "bitget" => await FetchBitgetBulkAsync(options, cancellationToken).ConfigureAwait(false),
                _ => new Dictionary<string, (decimal, decimal)>(StringComparer.OrdinalIgnoreCase)
            };
        }

        private static async Task<Dictionary<string, (decimal oiUsdt, decimal volUsdt)>> FetchBinanceBulkAsync(
            FundingRestFetchOptions options,
            CancellationToken cancellationToken)
        {
            const string url = "https://fapi.binance.com/fapi/v1/ticker/24hr";
            using JsonDocument doc = await FundingRestFetcher.GetJsonDocumentAsync(url, options.TimeoutSeconds, cancellationToken)
                .ConfigureAwait(false);

            var map = new Dictionary<string, (decimal, decimal)>(StringComparer.OrdinalIgnoreCase);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return map;
            }

            foreach (JsonElement item in doc.RootElement.EnumerateArray())
            {
                string market = item.TryGetProperty("symbol", out JsonElement sym) ? sym.GetString() : null;
                string standard = SmartMoneyUniverseResolver.MarketSymbolToStandard("binance", market);
                if (string.IsNullOrEmpty(standard))
                {
                    continue;
                }

                decimal last = ParseDecimal(item, "lastPrice");
                decimal quoteVol = ParseDecimal(item, "quoteVolume");
                map[standard] = (0m, quoteVol > 0m ? quoteVol : 0m);
            }

            return map;
        }

        private static async Task<Dictionary<string, (decimal oiUsdt, decimal volUsdt)>> FetchBybitBulkAsync(
            FundingRestFetchOptions options,
            CancellationToken cancellationToken)
        {
            const string url = "https://api.bybit.com/v5/market/tickers?category=linear";
            using JsonDocument doc = await FundingRestFetcher.GetJsonDocumentAsync(url, options.TimeoutSeconds, cancellationToken)
                .ConfigureAwait(false);

            var map = new Dictionary<string, (decimal, decimal)>(StringComparer.OrdinalIgnoreCase);
            if (!TryGetBybitList(doc.RootElement, out JsonElement list))
            {
                return map;
            }

            foreach (JsonElement item in list.EnumerateArray())
            {
                string market = item.TryGetProperty("symbol", out JsonElement sym) ? sym.GetString() : null;
                string standard = SmartMoneyUniverseResolver.MarketSymbolToStandard("bybit", market);
                if (string.IsNullOrEmpty(standard))
                {
                    continue;
                }

                decimal oi = ParseDecimal(item, "openInterest");
                decimal last = ParseDecimal(item, "lastPrice");
                decimal oiUsdt = oi > 0m && last > 0m ? oi * last : 0m;
                decimal vol = ParseDecimal(item, "turnover24h");
                map[standard] = (oiUsdt, vol);
            }

            return map;
        }

        private static async Task<Dictionary<string, (decimal oiUsdt, decimal volUsdt)>> FetchOkxBulkAsync(
            FundingRestFetchOptions options,
            CancellationToken cancellationToken)
        {
            const string url = "https://www.okx.com/api/v5/market/tickers?instType=SWAP";
            using JsonDocument doc = await FundingRestFetcher.GetJsonDocumentAsync(url, options.TimeoutSeconds, cancellationToken)
                .ConfigureAwait(false);

            var map = new Dictionary<string, (decimal, decimal)>(StringComparer.OrdinalIgnoreCase);
            if (!TryGetOkxData(doc.RootElement, out JsonElement list))
            {
                return map;
            }

            foreach (JsonElement item in list.EnumerateArray())
            {
                string instId = item.TryGetProperty("instId", out JsonElement id) ? id.GetString() : null;
                string standard = SmartMoneyUniverseResolver.MarketSymbolToStandard("okx", instId);
                if (string.IsNullOrEmpty(standard))
                {
                    continue;
                }

                decimal last = ParseDecimal(item, "last");
                decimal vol = ParseDecimal(item, "volCcy24h");
                map[standard] = (0m, vol > 0m ? vol : 0m);
            }

            return map;
        }

        private static async Task<Dictionary<string, (decimal oiUsdt, decimal volUsdt)>> FetchBitgetBulkAsync(
            FundingRestFetchOptions options,
            CancellationToken cancellationToken)
        {
            const string url = "https://api.bitget.com/api/v2/mix/market/tickers?productType=USDT-FUTURES";
            using JsonDocument doc = await FundingRestFetcher.GetJsonDocumentAsync(url, options.TimeoutSeconds, cancellationToken)
                .ConfigureAwait(false);

            var map = new Dictionary<string, (decimal, decimal)>(StringComparer.OrdinalIgnoreCase);
            if (!TryGetBitgetData(doc.RootElement, out JsonElement list))
            {
                return map;
            }

            foreach (JsonElement item in list.EnumerateArray())
            {
                string market = item.TryGetProperty("symbol", out JsonElement sym) ? sym.GetString() : null;
                string standard = SmartMoneyUniverseResolver.MarketSymbolToStandard("bitget", market);
                if (string.IsNullOrEmpty(standard))
                {
                    continue;
                }

                decimal oi = ParseDecimal(item, "holdingAmount");
                if (oi <= 0m)
                {
                    oi = ParseDecimal(item, "openInterest");
                }

                decimal last = ParseDecimal(item, "lastPr");
                decimal oiUsdt = oi > 0m && last > 0m ? oi * last : 0m;
                decimal vol = ParseDecimal(item, "usdtVolume");
                map[standard] = (oiUsdt, vol);
            }

            return map;
        }

        private static bool TryGetBybitList(JsonElement root, out JsonElement list)
        {
            list = default;
            if (root.TryGetProperty("result", out JsonElement result) &&
                result.TryGetProperty("list", out JsonElement inner) &&
                inner.ValueKind == JsonValueKind.Array)
            {
                list = inner;
                return true;
            }

            return false;
        }

        private static bool TryGetOkxData(JsonElement root, out JsonElement list)
        {
            list = default;
            if (root.TryGetProperty("data", out JsonElement data) &&
                data.ValueKind == JsonValueKind.Array)
            {
                list = data;
                return true;
            }

            return false;
        }

        private static bool TryGetBitgetData(JsonElement root, out JsonElement list)
        {
            list = default;
            if (root.TryGetProperty("data", out JsonElement data) &&
                data.ValueKind == JsonValueKind.Array)
            {
                list = data;
                return true;
            }

            return false;
        }

        private static decimal ParseDecimal(JsonElement element, string property)
        {
            if (!element.TryGetProperty(property, out JsonElement prop))
            {
                return 0m;
            }

            if (prop.ValueKind == JsonValueKind.Number)
            {
                return prop.GetDecimal();
            }

            string text = prop.GetString();
            return decimal.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out decimal value)
                ? value
                : 0m;
        }
    }
}
