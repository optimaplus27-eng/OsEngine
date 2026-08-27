/*
 * REST klines for Structure Break scanner. Throttle через FundingRestFetcher.GetJsonDocumentAsync.
 */
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OsEngine.Robots.Arbitrage;
using System.Text.Json;

namespace OsEngine.Robots.Arbitrage.FundingSignals
{
    public static class FundingKlineFetcher
    {
        public static async Task<IReadOnlyList<StructureBreakBar>> FetchAsync(
            string exchangeId,
            string symbol,
            int timeframeMinutes,
            int limit,
            int timeoutSeconds,
            CancellationToken cancellationToken)
        {
            string url = BuildUrl(exchangeId, symbol, timeframeMinutes, limit);
            if (string.IsNullOrEmpty(url))
            {
                return Array.Empty<StructureBreakBar>();
            }

            try
            {
                using JsonDocument doc = await FundingRestFetcher.GetJsonDocumentAsync(
                    url,
                    timeoutSeconds,
                    cancellationToken).ConfigureAwait(false);
                return StructureBreakKlineParser.Parse(doc.RootElement, exchangeId);
            }
            catch
            {
                return Array.Empty<StructureBreakBar>();
            }
        }

        public static string BuildUrl(string exchangeId, string symbol, int timeframeMinutes, int limit)
        {
            string market = FundingRestFetcher.ToMarketSymbol(exchangeId, symbol);
            if (string.IsNullOrEmpty(market))
            {
                return string.Empty;
            }

            int cap = limit < 1 ? 50 : Math.Min(limit, 200);
            string ex = (exchangeId ?? string.Empty).Trim().ToLowerInvariant();
            if (ex == "binance")
            {
                string interval = timeframeMinutes >= 60 ? "1h" : "5m";
                return $"https://fapi.binance.com/fapi/v1/klines?symbol={Uri.EscapeDataString(market)}&interval={interval}&limit={cap}";
            }

            if (ex == "bybit")
            {
                string interval = timeframeMinutes >= 60 ? "60" : "5";
                return $"https://api.bybit.com/v5/market/kline?category=linear&symbol={Uri.EscapeDataString(market)}&interval={interval}&limit={cap}";
            }

            if (ex == "okx")
            {
                string bar = timeframeMinutes >= 60 ? "1H" : "5m";
                return $"https://www.okx.com/api/v5/market/candles?instId={Uri.EscapeDataString(market)}&bar={bar}&limit={cap}";
            }

            if (ex == "bitget")
            {
                string gran = timeframeMinutes >= 60 ? "1H" : "5m";
                return $"https://api.bitget.com/api/v2/mix/market/candles?symbol={Uri.EscapeDataString(market)}&productType=USDT-FUTURES&granularity={gran}&limit={cap}";
            }

            return string.Empty;
        }
    }
}
