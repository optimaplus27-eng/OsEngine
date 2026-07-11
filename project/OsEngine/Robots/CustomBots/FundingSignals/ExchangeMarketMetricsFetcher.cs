/**
 * Дополнительные рыночные метрики: OI, volume24h, long/short ratios.
 */
using System;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OsEngine.Robots.Arbitrage.FundingSignals
{
    public static class ExchangeMarketMetricsFetcher
    {
        public static async Task EnrichRowAsync(
            FundingMetricsRow row,
            FundingRestFetchOptions options,
            OiSnapshotBatchSession oiBatch,
            CancellationToken cancellationToken)
        {
            if (row == null || row.MarkPrice <= 0m)
            {
                return;
            }

            switch (row.ExchangeId?.Trim().ToLowerInvariant())
            {
                case "binance":
                    await EnrichBinanceAsync(row, options, cancellationToken).ConfigureAwait(false);
                    break;
                case "bybit":
                    await EnrichBybitAsync(row, options, cancellationToken).ConfigureAwait(false);
                    break;
                case "okx":
                    await EnrichOkxAsync(row, options, cancellationToken).ConfigureAwait(false);
                    break;
                case "bitget":
                    await EnrichBitgetAsync(row, options, cancellationToken).ConfigureAwait(false);
                    break;
            }

            if (row.OpenInterest > 0m && oiBatch != null)
            {
                decimal oiUsdt = row.OpenInterest * row.MarkPrice;
                row.OiChange24hPct = OiSnapshotStore.TryRecordAndGetChangePct24h(
                    oiBatch,
                    row.ExchangeId,
                    row.Symbol,
                    oiUsdt,
                    DateTime.UtcNow);
            }

            row.LiquidityScore = FundingMetricsCalculator.CalculateLiquidityScore(row.OpenInterest, row.Volume24h);
        }

        private static async Task EnrichBinanceAsync(
            FundingMetricsRow row,
            FundingRestFetchOptions options,
            CancellationToken cancellationToken)
        {
            string market = FundingRestFetcher.ToMarketSymbol("binance", row.Symbol);
            if (string.IsNullOrEmpty(market))
            {
                return;
            }

            string oiUrl = $"https://fapi.binance.com/fapi/v1/openInterest?symbol={Uri.EscapeDataString(market)}";
            using (JsonDocument oiDoc = await FundingRestFetcher.GetJsonDocumentAsync(oiUrl, options.TimeoutSeconds, cancellationToken)
                       .ConfigureAwait(false))
            {
                row.OpenInterest = ParseDecimal(oiDoc.RootElement, "openInterest");
            }

            if (options.RequestDelayMs > 0)
            {
                await Task.Delay(options.RequestDelayMs, cancellationToken).ConfigureAwait(false);
            }

            string tickerUrl = $"https://fapi.binance.com/fapi/v1/ticker/24hr?symbol={Uri.EscapeDataString(market)}";
            using (JsonDocument tickerDoc = await FundingRestFetcher.GetJsonDocumentAsync(tickerUrl, options.TimeoutSeconds, cancellationToken)
                       .ConfigureAwait(false))
            {
                row.Volume24h = ParseDecimal(tickerDoc.RootElement, "quoteVolume");
            }

            if (options.RequestDelayMs > 0)
            {
                await Task.Delay(options.RequestDelayMs, cancellationToken).ConfigureAwait(false);
            }

            string accountsUrl =
                $"https://fapi.binance.com/futures/data/globalLongShortAccountRatio?symbol={Uri.EscapeDataString(market)}&period=5m&limit=1";
            using (JsonDocument accountsDoc = await FundingRestFetcher.GetJsonDocumentAsync(accountsUrl, options.TimeoutSeconds, cancellationToken)
                       .ConfigureAwait(false))
            {
                row.LsRatioAccounts = ParseRatioFromArray(accountsDoc.RootElement, "longShortRatio");
            }

            if (options.RequestDelayMs > 0)
            {
                await Task.Delay(options.RequestDelayMs, cancellationToken).ConfigureAwait(false);
            }

            string topUrl =
                $"https://fapi.binance.com/futures/data/topLongShortPositionRatio?symbol={Uri.EscapeDataString(market)}&period=5m&limit=1";
            using (JsonDocument topDoc = await FundingRestFetcher.GetJsonDocumentAsync(topUrl, options.TimeoutSeconds, cancellationToken)
                       .ConfigureAwait(false))
            {
                row.LsRatioTop = ParseRatioFromArray(topDoc.RootElement, "longShortRatio");
            }
        }

        private static async Task EnrichBybitAsync(
            FundingMetricsRow row,
            FundingRestFetchOptions options,
            CancellationToken cancellationToken)
        {
            string market = FundingRestFetcher.ToMarketSymbol("bybit", row.Symbol);
            if (string.IsNullOrEmpty(market))
            {
                return;
            }

            string tickerUrl =
                $"https://api.bybit.com/v5/market/tickers?category=linear&symbol={Uri.EscapeDataString(market)}";
            using (JsonDocument tickerDoc = await FundingRestFetcher.GetJsonDocumentAsync(tickerUrl, options.TimeoutSeconds, cancellationToken)
                       .ConfigureAwait(false))
            {
                if (TryGetBybitListItem(tickerDoc.RootElement, out JsonElement item))
                {
                    row.OpenInterest = ParseDecimal(item, "openInterest");
                    row.Volume24h = ParseDecimal(item, "turnover24h");
                }
            }

            if (options.RequestDelayMs > 0)
            {
                await Task.Delay(options.RequestDelayMs, cancellationToken).ConfigureAwait(false);
            }

            string accountsUrl =
                $"https://api.bybit.com/v5/market/account-ratio?category=linear&symbol={Uri.EscapeDataString(market)}&period=5min&limit=1";
            using (JsonDocument accountsDoc = await FundingRestFetcher.GetJsonDocumentAsync(accountsUrl, options.TimeoutSeconds, cancellationToken)
                       .ConfigureAwait(false))
            {
                if (TryGetBybitListItem(accountsDoc.RootElement, out JsonElement item))
                {
                    row.LsRatioAccounts = ParseBuySellRatio(item);
                }
            }

            if (options.RequestDelayMs > 0)
            {
                await Task.Delay(options.RequestDelayMs, cancellationToken).ConfigureAwait(false);
            }

            string topUrl =
                $"https://api.bybit.com/v5/market/long-short-ratio?category=linear&symbol={Uri.EscapeDataString(market)}&period=5min&limit=1";
            using (JsonDocument topDoc = await FundingRestFetcher.GetJsonDocumentAsync(topUrl, options.TimeoutSeconds, cancellationToken)
                       .ConfigureAwait(false))
            {
                if (TryGetBybitListItem(topDoc.RootElement, out JsonElement item))
                {
                    row.LsRatioTop = ParseBuySellRatio(item);
                }
            }
        }

        private static async Task EnrichOkxAsync(
            FundingMetricsRow row,
            FundingRestFetchOptions options,
            CancellationToken cancellationToken)
        {
            string baseCoin = FundingRestFetcher.NormalizeBaseCoin(row.Symbol);
            if (string.IsNullOrEmpty(baseCoin))
            {
                return;
            }

            string oiUrl = $"https://www.okx.com/api/v5/public/open-interest?instType=SWAP&instId={Uri.EscapeDataString(baseCoin + "-USDT-SWAP")}";
            using (JsonDocument oiDoc = await FundingRestFetcher.GetJsonDocumentAsync(oiUrl, options.TimeoutSeconds, cancellationToken)
                       .ConfigureAwait(false))
            {
                if (TryGetOkxDataItem(oiDoc.RootElement, out JsonElement item))
                {
                    row.OpenInterest = ParseDecimal(item, "oi");
                }
            }

            if (options.RequestDelayMs > 0)
            {
                await Task.Delay(options.RequestDelayMs, cancellationToken).ConfigureAwait(false);
            }

            string tickerUrl = $"https://www.okx.com/api/v5/market/ticker?instId={Uri.EscapeDataString(baseCoin + "-USDT-SWAP")}";
            using (JsonDocument tickerDoc = await FundingRestFetcher.GetJsonDocumentAsync(tickerUrl, options.TimeoutSeconds, cancellationToken)
                       .ConfigureAwait(false))
            {
                if (TryGetOkxDataItem(tickerDoc.RootElement, out JsonElement item))
                {
                    row.Volume24h = ParseDecimal(item, "volCcy24h");
                }
            }

            if (options.RequestDelayMs > 0)
            {
                await Task.Delay(options.RequestDelayMs, cancellationToken).ConfigureAwait(false);
            }

            string accountsUrl =
                $"https://www.okx.com/api/v5/rubik/stat/contracts/long-short-account-ratio?ccy={Uri.EscapeDataString(baseCoin)}&period=5m";
            using (JsonDocument accountsDoc = await FundingRestFetcher.GetJsonDocumentAsync(accountsUrl, options.TimeoutSeconds, cancellationToken)
                       .ConfigureAwait(false))
            {
                row.LsRatioAccounts = ParseOkxLatestRatio(accountsDoc.RootElement);
            }

            if (options.RequestDelayMs > 0)
            {
                await Task.Delay(options.RequestDelayMs, cancellationToken).ConfigureAwait(false);
            }

            string topUrl =
                $"https://www.okx.com/api/v5/rubik/stat/contracts/long-short-account-ratio-contract-top-trader?ccy={Uri.EscapeDataString(baseCoin)}&period=5m";
            using (JsonDocument topDoc = await FundingRestFetcher.GetJsonDocumentAsync(topUrl, options.TimeoutSeconds, cancellationToken)
                       .ConfigureAwait(false))
            {
                row.LsRatioTop = ParseOkxLatestRatio(topDoc.RootElement);
            }
        }

        private static async Task EnrichBitgetAsync(
            FundingMetricsRow row,
            FundingRestFetchOptions options,
            CancellationToken cancellationToken)
        {
            string market = FundingRestFetcher.ToMarketSymbol("bitget", row.Symbol);
            if (string.IsNullOrEmpty(market))
            {
                return;
            }

            string tickerUrl =
                $"https://api.bitget.com/api/v2/mix/market/ticker?symbol={Uri.EscapeDataString(market)}&productType=USDT-FUTURES";
            using (JsonDocument tickerDoc = await FundingRestFetcher.GetJsonDocumentAsync(tickerUrl, options.TimeoutSeconds, cancellationToken)
                       .ConfigureAwait(false))
            {
                JsonElement item = GetBitgetDataItem(tickerDoc.RootElement);
                row.OpenInterest = ParseDecimal(item, "holdingAmount");
                if (row.OpenInterest <= 0m)
                {
                    row.OpenInterest = ParseDecimal(item, "openInterest");
                }

                row.Volume24h = ParseDecimal(item, "usdtVolume");
            }

            if (options.RequestDelayMs > 0)
            {
                await Task.Delay(options.RequestDelayMs, cancellationToken).ConfigureAwait(false);
            }

            string accountsUrl =
                $"https://api.bitget.com/api/v2/mix/market/account-long-short?symbol={Uri.EscapeDataString(market)}&productType=USDT-FUTURES";
            using (JsonDocument accountsDoc = await FundingRestFetcher.GetJsonDocumentAsync(accountsUrl, options.TimeoutSeconds, cancellationToken)
                       .ConfigureAwait(false))
            {
                JsonElement item = GetBitgetDataItem(accountsDoc.RootElement);
                row.LsRatioAccounts = ParseDecimal(item, "longShortRatio");
            }

            if (options.RequestDelayMs > 0)
            {
                await Task.Delay(options.RequestDelayMs, cancellationToken).ConfigureAwait(false);
            }

            string topUrl =
                $"https://api.bitget.com/api/v2/mix/market/position-long-short?symbol={Uri.EscapeDataString(market)}&productType=USDT-FUTURES";
            using (JsonDocument topDoc = await FundingRestFetcher.GetJsonDocumentAsync(topUrl, options.TimeoutSeconds, cancellationToken)
                       .ConfigureAwait(false))
            {
                JsonElement item = GetBitgetDataItem(topDoc.RootElement);
                row.LsRatioTop = ParseDecimal(item, "longShortRatio");
            }
        }

        private static bool TryGetBybitListItem(JsonElement root, out JsonElement item)
        {
            item = default;
            if (root.TryGetProperty("retCode", out JsonElement retCode) && retCode.GetInt32() != 0)
            {
                return false;
            }

            if (!root.TryGetProperty("result", out JsonElement result) ||
                !result.TryGetProperty("list", out JsonElement list) ||
                list.GetArrayLength() == 0)
            {
                return false;
            }

            item = list[0];
            return true;
        }

        private static bool TryGetOkxDataItem(JsonElement root, out JsonElement item)
        {
            item = default;
            if (!root.TryGetProperty("code", out JsonElement code) || code.GetString() != "0")
            {
                return false;
            }

            if (!root.TryGetProperty("data", out JsonElement data) || data.GetArrayLength() == 0)
            {
                return false;
            }

            item = data[0];
            return true;
        }

        private static JsonElement GetBitgetDataItem(JsonElement root)
        {
            if (!root.TryGetProperty("data", out JsonElement data))
            {
                return default;
            }

            return data.ValueKind == JsonValueKind.Array && data.GetArrayLength() > 0 ? data[0] : data;
        }

        private static decimal ParseRatioFromArray(JsonElement root, string propertyName)
        {
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() == 0)
            {
                return 0m;
            }

            return ParseDecimal(root[0], propertyName);
        }

        private static decimal ParseBuySellRatio(JsonElement item)
        {
            decimal buy = ParseDecimal(item, "buyRatio");
            decimal sell = ParseDecimal(item, "sellRatio");
            return sell > 0m ? buy / sell : 0m;
        }

        private static decimal ParseOkxLatestRatio(JsonElement root)
        {
            if (!root.TryGetProperty("code", out JsonElement code) || code.GetString() != "0")
            {
                return 0m;
            }

            if (!root.TryGetProperty("data", out JsonElement data) || data.GetArrayLength() == 0)
            {
                return 0m;
            }

            JsonElement series = data[0];
            if (!series.TryGetProperty("ratio", out JsonElement ratioArr) ||
                ratioArr.ValueKind != JsonValueKind.Array ||
                ratioArr.GetArrayLength() == 0)
            {
                return 0m;
            }

            string last = ratioArr[ratioArr.GetArrayLength() - 1].GetString();
            return decimal.TryParse(last, NumberStyles.Any, CultureInfo.InvariantCulture, out decimal result)
                ? result
                : 0m;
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
            return decimal.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out decimal result)
                ? result
                : 0m;
        }
    }
}
