/**
 * Дополнительные рыночные метрики: OI, volume24h, long/short ratios.
 */
using System;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OsEngine.Robots.Arbitrage;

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

            string exId = row.ExchangeId?.Trim().ToLowerInvariant();

            // Partial hub hit: применяем свежие поля; REST только для промахов (L/S TTL 300с
            // часто жив, когда OI 120с уже протух — иначе SM/PD/snapshot/v140 дублируют BitGet L/S).
            bool haveOi = MarketMetricsHub.TryGet(exId, "oi_contracts", row.Symbol, MarketMetricsHub.TtlOpenInterestSec, out decimal cOi);
            bool haveVol = MarketMetricsHub.TryGet(exId, "vol24h", row.Symbol, MarketMetricsHub.TtlOpenInterestSec, out decimal cVol);
            bool haveAcct = MarketMetricsHub.TryGet(exId, "ls_acct", row.Symbol, MarketMetricsHub.TtlLsRatioSec, out decimal cAcct);
            bool haveTop = MarketMetricsHub.TryGet(exId, "ls_top", row.Symbol, MarketMetricsHub.TtlLsRatioSec, out decimal cTop);

            bool haveAcctStale = false;
            bool haveTopStale = false;
            decimal staleAcct = 0m;
            decimal staleTop = 0m;
            if (MarketMetricsHub.IsLsStaleRevalidateExchange(exId))
            {
                if (!haveAcct)
                {
                    haveAcctStale = MarketMetricsHub.TryGetAllowStale(
                        exId, "ls_acct", row.Symbol,
                        MarketMetricsHub.TtlLsRatioSec,
                        MarketMetricsHub.TtlLsStaleWhileRevalidateSec,
                        out staleAcct,
                        out _);
                }

                if (!haveTop)
                {
                    haveTopStale = MarketMetricsHub.TryGetAllowStale(
                        exId, "ls_top", row.Symbol,
                        MarketMetricsHub.TtlLsRatioSec,
                        MarketMetricsHub.TtlLsStaleWhileRevalidateSec,
                        out staleTop,
                        out _);
                }
            }

            bool background = ExchangeRestThrottle.IsBackgroundScope;
            bool haveAcctFresh = haveAcct;
            bool haveTopFresh = haveTop;
            // Bitget L/S REST только у BitgetLsOwner — stale применяем и во foreground.
            bool applyLsStale = background || BitgetLsOwnerLogic.IsBitget(exId);
            if (applyLsStale)
            {
                if (haveAcctStale)
                {
                    haveAcct = true;
                    cAcct = staleAcct;
                }

                if (haveTopStale)
                {
                    haveTop = true;
                    cTop = staleTop;
                }
            }

            MarketMetricsHubEnrichLogic.ApplyHubHits(
                row, haveOi, cOi, haveVol, cVol, haveAcct, cAcct, haveTop, cTop);

            MarketMetricsEnrichNeeds needs = MarketMetricsHubEnrichLogic.ComputeNeeds(
                haveOi, haveVol, haveAcct, haveTop);
            bool bitgetLsGap = BitgetLsOwnerLogic.IsBitget(exId) && (!haveAcctFresh || !haveTopFresh);
            needs = MarketMetricsSnapshotLsPolicy.Apply(
                exId,
                background,
                haveAcct,
                haveTop,
                needs);

            if (bitgetLsGap && !BitgetLsOwner.IsOwnerScope)
            {
                BitgetLsOwner.Enqueue(row.Symbol);
            }

            if (needs.NeedAny)
            {
                switch (exId)
                {
                    case "binance":
                        await EnrichBinanceAsync(row, options, needs, cancellationToken).ConfigureAwait(false);
                        break;
                    case "bybit":
                        await EnrichBybitAsync(row, options, needs, cancellationToken).ConfigureAwait(false);
                        break;
                    case "okx":
                        await EnrichOkxAsync(row, options, needs, cancellationToken).ConfigureAwait(false);
                        break;
                    case "bitget":
                        await EnrichBitgetAsync(row, options, needs, cancellationToken).ConfigureAwait(false);
                        break;
                }

                // Write-through: кладём актуальные значения (hub + REST) для остальных ботов процесса.
                MarketMetricsHub.Set(exId, "oi_contracts", row.Symbol, row.OpenInterest);
                MarketMetricsHub.Set(exId, "vol24h", row.Symbol, row.Volume24h);
                MarketMetricsHub.Set(exId, "ls_acct", row.Symbol, row.LsRatioAccounts);
                MarketMetricsHub.Set(exId, "ls_top", row.Symbol, row.LsRatioTop);
            }

            if (row.LsRatioAccounts <= 0m && haveAcctStale)
            {
                row.LsRatioAccounts = staleAcct;
            }

            if (row.LsRatioTop <= 0m && haveTopStale)
            {
                row.LsRatioTop = staleTop;
            }

            if (row.OpenInterest > 0m && oiBatch != null)
            {
                decimal oiUsdt = row.OpenInterest * row.MarkPrice;
                if (options?.ParallelSync != null)
                {
                    lock (options.ParallelSync)
                    {
                        row.OiChange24hPct = OiSnapshotStore.TryRecordAndGetChangePct24h(
                            oiBatch,
                            row.ExchangeId,
                            row.Symbol,
                            oiUsdt,
                            DateTime.UtcNow);
                    }
                }
                else
                {
                    row.OiChange24hPct = OiSnapshotStore.TryRecordAndGetChangePct24h(
                        oiBatch,
                        row.ExchangeId,
                        row.Symbol,
                        oiUsdt,
                        DateTime.UtcNow);
                }
            }

            row.LiquidityScore = FundingMetricsCalculator.CalculateLiquidityScore(
                row.OpenInterest,
                row.MarkPrice,
                row.Volume24h);
        }

        private static async Task EnrichBinanceAsync(
            FundingMetricsRow row,
            FundingRestFetchOptions options,
            MarketMetricsEnrichNeeds needs,
            CancellationToken cancellationToken)
        {
            string market = FundingRestFetcher.ToMarketSymbol("binance", row.Symbol);
            if (string.IsNullOrEmpty(market))
            {
                return;
            }

            if (needs.NeedOiVol)
            {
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

                if (needs.NeedLs && options.RequestDelayMs > 0)
                {
                    await Task.Delay(options.RequestDelayMs, cancellationToken).ConfigureAwait(false);
                }
            }

            if (!needs.NeedLs)
            {
                return;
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
            MarketMetricsEnrichNeeds needs,
            CancellationToken cancellationToken)
        {
            string market = FundingRestFetcher.ToMarketSymbol("bybit", row.Symbol);
            if (string.IsNullOrEmpty(market))
            {
                return;
            }

            if (needs.NeedOiVol)
            {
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

                if (needs.NeedLs && options.RequestDelayMs > 0)
                {
                    await Task.Delay(options.RequestDelayMs, cancellationToken).ConfigureAwait(false);
                }
            }

            if (!needs.NeedLs)
            {
                return;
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
            MarketMetricsEnrichNeeds needs,
            CancellationToken cancellationToken)
        {
            string baseCoin = FundingRestFetcher.NormalizeBaseCoin(row.Symbol);
            if (string.IsNullOrEmpty(baseCoin))
            {
                return;
            }

            if (needs.NeedOiVol)
            {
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

                if (needs.NeedLs && options.RequestDelayMs > 0)
                {
                    await Task.Delay(options.RequestDelayMs, cancellationToken).ConfigureAwait(false);
                }
            }

            if (!needs.NeedLs)
            {
                return;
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
                $"https://www.okx.com/api/v5/rubik/stat/contracts/long-short-position-ratio-contract-top-trader?ccy={Uri.EscapeDataString(baseCoin)}&period=5m";
            using (JsonDocument topDoc = await FundingRestFetcher.GetJsonDocumentAsync(topUrl, options.TimeoutSeconds, cancellationToken)
                       .ConfigureAwait(false))
            {
                row.LsRatioTop = ParseOkxLatestRatio(topDoc.RootElement);
            }

            if (row.LsRatioTop <= 0m)
            {
                if (options.RequestDelayMs > 0)
                {
                    await Task.Delay(options.RequestDelayMs, cancellationToken).ConfigureAwait(false);
                }

                string topAccountsUrl =
                    $"https://www.okx.com/api/v5/rubik/stat/contracts/long-short-account-ratio-contract-top-trader?ccy={Uri.EscapeDataString(baseCoin)}&period=5m";
                using JsonDocument topAccountsDoc = await FundingRestFetcher.GetJsonDocumentAsync(
                    topAccountsUrl,
                    options.TimeoutSeconds,
                    cancellationToken).ConfigureAwait(false);
                row.LsRatioTop = ParseOkxLatestRatio(topAccountsDoc.RootElement);
            }
        }

        private static async Task EnrichBitgetAsync(
            FundingMetricsRow row,
            FundingRestFetchOptions options,
            MarketMetricsEnrichNeeds needs,
            CancellationToken cancellationToken)
        {
            string market = FundingRestFetcher.ToMarketSymbol("bitget", row.Symbol);
            if (string.IsNullOrEmpty(market))
            {
                return;
            }

            string productType = "productType=USDT-FUTURES";
            string marketQuery = $"symbol={Uri.EscapeDataString(market)}&{productType}";

            if (needs.NeedOiVol)
            {
                string tickerUrl =
                    $"https://api.bitget.com/api/v2/mix/market/ticker?{marketQuery}";
                using (JsonDocument tickerDoc = await FundingRestFetcher.GetJsonDocumentAsync(tickerUrl, options.TimeoutSeconds, cancellationToken)
                           .ConfigureAwait(false))
                {
                    JsonElement item = GetBitgetLatestDataItem(tickerDoc.RootElement);
                    row.OpenInterest = ParseDecimal(item, "holdingAmount");
                    if (row.OpenInterest <= 0m)
                    {
                        row.OpenInterest = ParseDecimal(item, "openInterest");
                    }

                    row.Volume24h = ParseDecimal(item, "usdtVolume");
                }

                if (needs.NeedLs && options.RequestDelayMs > 0)
                {
                    await Task.Delay(options.RequestDelayMs, cancellationToken).ConfigureAwait(false);
                }
            }

            if (!needs.NeedLs || !BitgetLsOwner.IsOwnerScope)
            {
                return;
            }

            string accountsUrl =
                $"https://api.bitget.com/api/v2/mix/market/account-long-short?{marketQuery}&period=5m";
            using (JsonDocument accountsDoc = await FundingRestFetcher.GetJsonDocumentAsync(accountsUrl, options.TimeoutSeconds, cancellationToken)
                       .ConfigureAwait(false))
            {
                JsonElement item = GetBitgetLatestDataItem(accountsDoc.RootElement);
                row.LsRatioAccounts = ParseBitgetAccountRatio(item);
            }

            if (options.RequestDelayMs > 0)
            {
                await Task.Delay(options.RequestDelayMs, cancellationToken).ConfigureAwait(false);
            }

            string topUrl =
                $"https://api.bitget.com/api/v2/mix/market/position-long-short?{marketQuery}&period=5m";
            using (JsonDocument topDoc = await FundingRestFetcher.GetJsonDocumentAsync(topUrl, options.TimeoutSeconds, cancellationToken)
                       .ConfigureAwait(false))
            {
                JsonElement item = GetBitgetLatestDataItem(topDoc.RootElement);
                row.LsRatioTop = ParseBitgetPositionRatio(item);
            }

            if (row.LsRatioTop <= 0m)
            {
                if (options.RequestDelayMs > 0)
                {
                    await Task.Delay(options.RequestDelayMs, cancellationToken).ConfigureAwait(false);
                }

                string fallbackUrl =
                    $"https://api.bitget.com/api/v2/mix/market/long-short?{marketQuery}&period=5m";
                using JsonDocument fallbackDoc = await FundingRestFetcher.GetJsonDocumentAsync(
                    fallbackUrl,
                    options.TimeoutSeconds,
                    cancellationToken).ConfigureAwait(false);
                JsonElement item = GetBitgetLatestDataItem(fallbackDoc.RootElement);
                row.LsRatioTop = ParseBitgetLongShortRatio(item);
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

        private static JsonElement GetBitgetLatestDataItem(JsonElement root)
        {
            if (!root.TryGetProperty("code", out JsonElement code) || code.GetString() != "00000")
            {
                return default;
            }

            if (!root.TryGetProperty("data", out JsonElement data))
            {
                return default;
            }

            if (data.ValueKind != JsonValueKind.Array || data.GetArrayLength() == 0)
            {
                return data.ValueKind == JsonValueKind.Object ? data : default;
            }

            return data[data.GetArrayLength() - 1];
        }

        private static decimal ParseBitgetAccountRatio(JsonElement item)
        {
            return SmartMoneyLsRatioNormalizer.ParseBitgetAccountRatio(
                ParseDecimal(item, "longShortAccountRatio"),
                ParseDecimal(item, "longAccountRatio"),
                ParseDecimal(item, "shortAccountRatio"));
        }

        private static decimal ParseBitgetPositionRatio(JsonElement item)
        {
            return SmartMoneyLsRatioNormalizer.ParseBitgetPositionRatio(
                ParseDecimal(item, "longShortPositionRatio"),
                ParseDecimal(item, "longPositionRatio"),
                ParseDecimal(item, "shortPositionRatio"));
        }

        private static decimal ParseBitgetLongShortRatio(JsonElement item)
        {
            return SmartMoneyLsRatioNormalizer.ParseBitgetLongShortRatio(
                ParseDecimal(item, "longShortRatio"),
                ParseDecimal(item, "longRatio"),
                ParseDecimal(item, "shortRatio"));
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

        /// <summary>Только open interest (контракты), без volume/L/S.</summary>
        public static async Task<decimal> TryFetchOpenInterestContractsAsync(
            string exchangeId,
            string standardSymbol,
            FundingRestFetchOptions options,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(exchangeId) || string.IsNullOrWhiteSpace(standardSymbol))
            {
                return 0m;
            }

            options ??= new FundingRestFetchOptions();
            string ex = exchangeId.Trim().ToLowerInvariant();

            // Общий кэш: не дублируем live-запрос OI, если другой бот процесса уже брал его недавно.
            if (MarketMetricsHub.TryGet(ex, "oi_contracts", standardSymbol, MarketMetricsHub.TtlOpenInterestSec, out decimal cachedOi))
            {
                return cachedOi;
            }

            // Уже в 429-backoff — не добиваем хост; caller использует CSV/skip.
            if (ExchangeRestThrottle.IsInBackoff(ex, DateTime.UtcNow, out _))
            {
                return 0m;
            }

            try
            {
                decimal oi = ex switch
                {
                    "binance" => await FetchBinanceOpenInterestAsync(standardSymbol, options, cancellationToken)
                        .ConfigureAwait(false),
                    "bybit" => await FetchBybitOpenInterestAsync(standardSymbol, options, cancellationToken)
                        .ConfigureAwait(false),
                    "okx" => await FetchOkxOpenInterestAsync(standardSymbol, options, cancellationToken)
                        .ConfigureAwait(false),
                    "bitget" => await FetchBitgetOpenInterestAsync(standardSymbol, options, cancellationToken)
                        .ConfigureAwait(false),
                    _ => 0m
                };

                MarketMetricsHub.Set(ex, "oi_contracts", standardSymbol, oi);
                return oi;
            }
            catch
            {
                return 0m;
            }
        }

        public static decimal TryFetchOpenInterestContracts(
            string exchangeId,
            string standardSymbol,
            FundingRestFetchOptions options = null)
        {
            return TryFetchOpenInterestContractsAsync(exchangeId, standardSymbol, options)
                .GetAwaiter()
                .GetResult();
        }

        private static async Task<decimal> FetchBinanceOpenInterestAsync(
            string standardSymbol,
            FundingRestFetchOptions options,
            CancellationToken cancellationToken)
        {
            string market = FundingRestFetcher.ToMarketSymbol("binance", standardSymbol);
            if (string.IsNullOrEmpty(market))
            {
                return 0m;
            }

            string url = $"https://fapi.binance.com/fapi/v1/openInterest?symbol={Uri.EscapeDataString(market)}";
            using JsonDocument doc = await FundingRestFetcher.GetJsonDocumentAsync(url, options.TimeoutSeconds, cancellationToken)
                .ConfigureAwait(false);
            return ParseDecimal(doc.RootElement, "openInterest");
        }

        private static async Task<decimal> FetchBybitOpenInterestAsync(
            string standardSymbol,
            FundingRestFetchOptions options,
            CancellationToken cancellationToken)
        {
            string market = FundingRestFetcher.ToMarketSymbol("bybit", standardSymbol);
            if (string.IsNullOrEmpty(market))
            {
                return 0m;
            }

            string url =
                $"https://api.bybit.com/v5/market/tickers?category=linear&symbol={Uri.EscapeDataString(market)}";
            using JsonDocument doc = await FundingRestFetcher.GetJsonDocumentAsync(url, options.TimeoutSeconds, cancellationToken)
                .ConfigureAwait(false);
            return TryGetBybitListItem(doc.RootElement, out JsonElement item)
                ? ParseDecimal(item, "openInterest")
                : 0m;
        }

        private static async Task<decimal> FetchOkxOpenInterestAsync(
            string standardSymbol,
            FundingRestFetchOptions options,
            CancellationToken cancellationToken)
        {
            string baseCoin = FundingRestFetcher.NormalizeBaseCoin(standardSymbol);
            if (string.IsNullOrEmpty(baseCoin))
            {
                return 0m;
            }

            string url =
                $"https://www.okx.com/api/v5/public/open-interest?instType=SWAP&instId={Uri.EscapeDataString(baseCoin + "-USDT-SWAP")}";
            using JsonDocument doc = await FundingRestFetcher.GetJsonDocumentAsync(url, options.TimeoutSeconds, cancellationToken)
                .ConfigureAwait(false);
            return TryGetOkxDataItem(doc.RootElement, out JsonElement item) ? ParseDecimal(item, "oi") : 0m;
        }

        private static async Task<decimal> FetchBitgetOpenInterestAsync(
            string standardSymbol,
            FundingRestFetchOptions options,
            CancellationToken cancellationToken)
        {
            string market = FundingRestFetcher.ToMarketSymbol("bitget", standardSymbol);
            if (string.IsNullOrEmpty(market))
            {
                return 0m;
            }

            string url =
                $"https://api.bitget.com/api/v2/mix/market/ticker?symbol={Uri.EscapeDataString(market)}&productType=USDT-FUTURES";
            using JsonDocument doc = await FundingRestFetcher.GetJsonDocumentAsync(url, options.TimeoutSeconds, cancellationToken)
                .ConfigureAwait(false);
            JsonElement item = GetBitgetDataItem(doc.RootElement);
            decimal oi = ParseDecimal(item, "holdingAmount");
            return oi > 0m ? oi : ParseDecimal(item, "openInterest");
        }

        /// <summary>Только L/S accounts ratio (long/short), без OI/volume.</summary>
        public static async Task<decimal> TryFetchLsRatioAccountsAsync(
            string exchangeId,
            string standardSymbol,
            FundingRestFetchOptions options,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(exchangeId) || string.IsNullOrWhiteSpace(standardSymbol))
            {
                return 0m;
            }

            options ??= new FundingRestFetchOptions();
            string ex = exchangeId.Trim().ToLowerInvariant();

            // Общий кэш: L/S на биржах обновляется раз в ~5 мин, поэтому переиспользуем свежее значение
            // (TTL 300с) вместо повторного REST от executor-ов/carry для той же монеты.
            if (MarketMetricsHub.TryGet(ex, "ls_acct", standardSymbol, MarketMetricsHub.TtlLsRatioSec, out decimal cachedLs))
            {
                return cachedLs;
            }

            if (BitgetLsOwnerLogic.IsBitget(ex) && !BitgetLsOwner.IsOwnerScope)
            {
                BitgetLsOwner.Enqueue(standardSymbol);
                if (MarketMetricsHub.TryGetAllowStale(
                        ex,
                        "ls_acct",
                        standardSymbol,
                        MarketMetricsHub.TtlLsRatioSec,
                        MarketMetricsHub.TtlLsStaleWhileRevalidateSec,
                        out cachedLs,
                        out _))
                {
                    return cachedLs;
                }

                return 0m;
            }

            bool hostInBackoff = ExchangeRestThrottle.IsInBackoff(ex, DateTime.UtcNow, out _);
            if (hostInBackoff)
            {
                if (MarketMetricsHub.IsLsStaleRevalidateExchange(ex)
                    && MarketMetricsHub.TryGetAllowStale(
                        ex,
                        "ls_acct",
                        standardSymbol,
                        MarketMetricsHub.TtlLsRatioSec,
                        MarketMetricsHub.TtlLsStaleWhileRevalidateSec,
                        out cachedLs,
                        out _))
                {
                    return cachedLs;
                }

                return 0m;
            }

            try
            {
                decimal ls = ex switch
                {
                    "binance" => await FetchBinanceLsRatioAccountsAsync(standardSymbol, options, cancellationToken)
                        .ConfigureAwait(false),
                    "bybit" => await FetchBybitLsRatioAccountsAsync(standardSymbol, options, cancellationToken)
                        .ConfigureAwait(false),
                    "okx" => await FetchOkxLsRatioAccountsAsync(standardSymbol, options, cancellationToken)
                        .ConfigureAwait(false),
                    "bitget" => await FetchBitgetLsRatioAccountsAsync(standardSymbol, options, cancellationToken)
                        .ConfigureAwait(false),
                    _ => 0m
                };

                if (ls > 0m)
                {
                    MarketMetricsHub.Set(ex, "ls_acct", standardSymbol, ls);
                    return ls;
                }

                if (MarketMetricsHub.IsLsStaleRevalidateExchange(ex)
                    && MarketMetricsHub.TryGetAllowStale(
                        ex,
                        "ls_acct",
                        standardSymbol,
                        MarketMetricsHub.TtlLsRatioSec,
                        MarketMetricsHub.TtlLsStaleWhileRevalidateSec,
                        out cachedLs,
                        out _))
                {
                    return cachedLs;
                }

                return 0m;
            }
            catch
            {
                if (MarketMetricsHub.IsLsStaleRevalidateExchange(ex)
                    && MarketMetricsHub.TryGetAllowStale(
                        ex,
                        "ls_acct",
                        standardSymbol,
                        MarketMetricsHub.TtlLsRatioSec,
                        MarketMetricsHub.TtlLsStaleWhileRevalidateSec,
                        out cachedLs,
                        out _))
                {
                    return cachedLs;
                }

                return 0m;
            }
        }

        public static decimal TryFetchLsRatioAccounts(
            string exchangeId,
            string standardSymbol,
            FundingRestFetchOptions options = null)
        {
            return TryFetchLsRatioAccountsAsync(exchangeId, standardSymbol, options)
                .GetAwaiter()
                .GetResult();
        }

        private static async Task<decimal> FetchBinanceLsRatioAccountsAsync(
            string standardSymbol,
            FundingRestFetchOptions options,
            CancellationToken cancellationToken)
        {
            string market = FundingRestFetcher.ToMarketSymbol("binance", standardSymbol);
            if (string.IsNullOrEmpty(market))
            {
                return 0m;
            }

            string url =
                $"https://fapi.binance.com/futures/data/globalLongShortAccountRatio?symbol={Uri.EscapeDataString(market)}&period=5m&limit=1";
            using JsonDocument doc = await FundingRestFetcher.GetJsonDocumentAsync(url, options.TimeoutSeconds, cancellationToken)
                .ConfigureAwait(false);
            return ParseRatioFromArray(doc.RootElement, "longShortRatio");
        }

        private static async Task<decimal> FetchBybitLsRatioAccountsAsync(
            string standardSymbol,
            FundingRestFetchOptions options,
            CancellationToken cancellationToken)
        {
            string market = FundingRestFetcher.ToMarketSymbol("bybit", standardSymbol);
            if (string.IsNullOrEmpty(market))
            {
                return 0m;
            }

            string url =
                $"https://api.bybit.com/v5/market/account-ratio?category=linear&symbol={Uri.EscapeDataString(market)}&period=5min&limit=1";
            using JsonDocument doc = await FundingRestFetcher.GetJsonDocumentAsync(url, options.TimeoutSeconds, cancellationToken)
                .ConfigureAwait(false);
            return TryGetBybitListItem(doc.RootElement, out JsonElement item) ? ParseBuySellRatio(item) : 0m;
        }

        private static async Task<decimal> FetchOkxLsRatioAccountsAsync(
            string standardSymbol,
            FundingRestFetchOptions options,
            CancellationToken cancellationToken)
        {
            string baseCoin = FundingRestFetcher.NormalizeBaseCoin(standardSymbol);
            if (string.IsNullOrEmpty(baseCoin))
            {
                return 0m;
            }

            string url =
                $"https://www.okx.com/api/v5/rubik/stat/contracts/long-short-account-ratio?ccy={Uri.EscapeDataString(baseCoin)}&period=5m";
            using JsonDocument doc = await FundingRestFetcher.GetJsonDocumentAsync(url, options.TimeoutSeconds, cancellationToken)
                .ConfigureAwait(false);
            return ParseOkxLatestRatio(doc.RootElement);
        }

        private static async Task<decimal> FetchBitgetLsRatioAccountsAsync(
            string standardSymbol,
            FundingRestFetchOptions options,
            CancellationToken cancellationToken)
        {
            string market = FundingRestFetcher.ToMarketSymbol("bitget", standardSymbol);
            if (string.IsNullOrEmpty(market))
            {
                return 0m;
            }

            string url =
                $"https://api.bitget.com/api/v2/mix/market/account-long-short?symbol={Uri.EscapeDataString(market)}&productType=USDT-FUTURES&period=5m";
            using JsonDocument doc = await FundingRestFetcher.GetJsonDocumentAsync(url, options.TimeoutSeconds, cancellationToken)
                .ConfigureAwait(false);
            JsonElement item = GetBitgetLatestDataItem(doc.RootElement);
            return ParseBitgetAccountRatio(item);
        }

        /// <summary>Только Bitget L/S → hub. Вызывать из <see cref="BitgetLsOwner"/>.</summary>
        public static async Task RefreshBitgetLsOwnedAsync(
            string standardSymbol,
            FundingRestFetchOptions options,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(standardSymbol))
            {
                return;
            }

            options ??= new FundingRestFetchOptions();
            decimal acct = await FetchBitgetLsRatioAccountsAsync(standardSymbol, options, cancellationToken)
                .ConfigureAwait(false);
            if (acct > 0m)
            {
                MarketMetricsHub.Set("bitget", "ls_acct", standardSymbol, acct);
            }

            if (BitgetLsOwnerLogic.AcctTopGapMs > 0)
            {
                await Task.Delay(BitgetLsOwnerLogic.AcctTopGapMs, cancellationToken).ConfigureAwait(false);
            }

            decimal top = await FetchBitgetLsRatioTopAsync(standardSymbol, options, cancellationToken)
                .ConfigureAwait(false);
            if (top > 0m)
            {
                MarketMetricsHub.Set("bitget", "ls_top", standardSymbol, top);
            }
        }

        private static async Task<decimal> FetchBitgetLsRatioTopAsync(
            string standardSymbol,
            FundingRestFetchOptions options,
            CancellationToken cancellationToken)
        {
            string market = FundingRestFetcher.ToMarketSymbol("bitget", standardSymbol);
            if (string.IsNullOrEmpty(market))
            {
                return 0m;
            }

            string url =
                $"https://api.bitget.com/api/v2/mix/market/position-long-short?symbol={Uri.EscapeDataString(market)}&productType=USDT-FUTURES&period=5m";
            using JsonDocument doc = await FundingRestFetcher.GetJsonDocumentAsync(url, options.TimeoutSeconds, cancellationToken)
                .ConfigureAwait(false);
            JsonElement item = GetBitgetLatestDataItem(doc.RootElement);
            return ParseBitgetPositionRatio(item);
        }
    }
}
