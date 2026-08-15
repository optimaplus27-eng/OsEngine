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
    public sealed class FundingRestProgress
    {
        public string ExchangeId { get; set; } = string.Empty;
        public int Completed { get; set; }
        public int Total { get; set; }
    }

    public sealed class FundingRestFetchOptions
    {
        public int RequestDelayMs { get; set; } = 200;
        public int TimeoutSeconds { get; set; } = 15;

        /// <summary>Путь к CSV снимков OI для oi_24h_change. Пусто — не считать.</summary>
        public string OiSnapshotStorePath { get; set; } = string.Empty;

        /// <summary>Запрашивать OI, volume24h и L/S ratios (доп. REST на символ).</summary>
        public bool FetchMarketMetrics { get; set; } = true;

        /// <summary>
        /// Проверять, что инструмент реально торгуется на бирже (status=TRADING/live/normal),
        /// прежде чем запрашивать funding. Отсеивает делистнутые контракты, по которым биржа
        /// всё ещё может отдавать stale mark price / funding (напр. Binance premiumIndex по LRC
        /// после делистинга). Если список инструментов биржи получить не удалось — фильтр не
        /// применяется (fail-open), чтобы временный сбой endpoint не обнулил все сигналы.
        /// </summary>
        public bool ValidateTradableInstruments { get; set; } = true;

        /// <summary>Синхронизация при параллельном deep-fetch (OI batch + merge metrics).</summary>
        public object ParallelSync { get; set; }

        /// <summary>Heartbeat прогресса (сканер hang watchdog). null — без колбэка.</summary>
        public Action<FundingRestProgress> OnProgress { get; set; }

        /// <summary>Как часто звать OnProgress (по обработанным символам на биржу).</summary>
        public int ProgressEveryN { get; set; } = 25;
    }

    public sealed class FundingRestFetchResult
    {
        public List<FundingMetricsRow> Metrics { get; set; } = new List<FundingMetricsRow>();
        public int RequestCount { get; set; }
        public int FailedCount { get; set; }

        /// <summary>Сколько символов отсеяно как не торгуемые (делистнутые/недоступные) на бирже.</summary>
        public int FilteredCount { get; set; }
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
            CancellationToken cancellationToken = default,
            IReadOnlyDictionary<string, HashSet<string>> tradableByExchange = null)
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

            using OiSnapshotBatchSession oiBatch = options.FetchMarketMetrics &&
                                                     !string.IsNullOrWhiteSpace(options.OiSnapshotStorePath)
                ? OiSnapshotStore.BeginBatch(options.OiSnapshotStorePath)
                : null;

            var exchangeList = exchangeIds
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim().ToLowerInvariant())
                .Where(x => SupportedExchanges.Contains(x))
                .ToList();

            int plannedTotal = symbols.Count * Math.Max(1, exchangeList.Count);
            int sharedCompleted = 0;

            foreach (string exchangeId in exchangeList)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string ex = exchangeId;

                // Готовый (кэшированный) набор торгуемых инструментов для биржи, если передан.
                HashSet<string> cachedTradable = null;
                tradableByExchange?.TryGetValue(ex, out cachedTradable);

                decimal commission = commissions != null && commissions.TryGetValue(ex, out decimal c) ? c : 0.001m;
                var batch = await FetchExchangeAsync(
                        ex,
                        symbols,
                        commission,
                        options,
                        cancellationToken,
                        cachedTradable,
                        oiBatch,
                        plannedTotal,
                        () => Interlocked.Increment(ref sharedCompleted))
                    .ConfigureAwait(false);
                result.Metrics.AddRange(batch.Metrics);
                result.RequestCount += batch.RequestCount;
                result.FailedCount += batch.FailedCount;
                result.FilteredCount += batch.FilteredCount;
            }

            result.Elapsed = DateTime.UtcNow - started;
            return result;
        }

        public static async Task<FundingRestFetchResult> FetchAllExchangesParallelAsync(
            IReadOnlyList<string> exchangeIds,
            IReadOnlyDictionary<string, decimal> commissions,
            IReadOnlyList<string> standardSymbols,
            FundingRestFetchOptions options = null,
            CancellationToken cancellationToken = default,
            IReadOnlyDictionary<string, HashSet<string>> tradableByExchange = null,
            int maxParallelExchanges = 4)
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

            object syncRoot = options.ParallelSync ?? new object();
            options.ParallelSync = syncRoot;
            int parallel = Math.Max(1, maxParallelExchanges);

            using OiSnapshotBatchSession oiBatch = options.FetchMarketMetrics &&
                                                     !string.IsNullOrWhiteSpace(options.OiSnapshotStorePath)
                ? OiSnapshotStore.BeginBatch(options.OiSnapshotStorePath)
                : null;

            var exchangeList = exchangeIds
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim().ToLowerInvariant())
                .Where(SupportedExchanges.Contains)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            int plannedTotal = symbols.Count * Math.Max(1, exchangeList.Count);
            int sharedCompleted = 0;

            using var gate = new SemaphoreSlim(parallel, parallel);
            var tasks = new List<Task>();

            foreach (string ex in exchangeList)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);

                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        HashSet<string> cachedTradable = null;
                        tradableByExchange?.TryGetValue(ex, out cachedTradable);
                        decimal commission = commissions != null && commissions.TryGetValue(ex, out decimal c) ? c : 0.001m;
                        FundingRestFetchResult batch = await FetchExchangeAsync(
                            ex,
                            symbols,
                            commission,
                            options,
                            cancellationToken,
                            cachedTradable,
                            oiBatch,
                            plannedTotal,
                            () => Interlocked.Increment(ref sharedCompleted)).ConfigureAwait(false);

                        lock (syncRoot)
                        {
                            result.Metrics.AddRange(batch.Metrics);
                            result.RequestCount += batch.RequestCount;
                            result.FailedCount += batch.FailedCount;
                            result.FilteredCount += batch.FilteredCount;
                        }
                    }
                    finally
                    {
                        gate.Release();
                    }
                }, cancellationToken));
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);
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
            CancellationToken cancellationToken,
            HashSet<string> cachedTradable = null,
            OiSnapshotBatchSession oiBatch = null,
            int plannedTotal = 0,
            Func<int> incrementCompleted = null)
        {
            var result = new FundingRestFetchResult();

            // Набор реально торгуемых инструментов биржи (рыночные символы, как у ToMarketSymbol).
            // null = не удалось получить список → fail-open, символы не отсеиваем.
            // Приоритет у переданного кэша (его обновляют по расписанию, без лишних запросов к API);
            // on-demand fetch остаётся фолбэком, если кэш не передан или не содержит биржу.
            HashSet<string> tradable = null;
            if (options.ValidateTradableInstruments)
            {
                tradable = cachedTradable
                    ?? await FetchTradableInstrumentsAsync(exchangeId, options, cancellationToken).ConfigureAwait(false);
            }

            int everyN = options.ProgressEveryN > 0 ? options.ProgressEveryN : 25;

            foreach (string symbol in symbols)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (tradable != null)
                {
                    string market = ToMarketSymbol(exchangeId, symbol);
                    if (string.IsNullOrEmpty(market) || !tradable.Contains(market))
                    {
                        // Делистнут / не листится на этой бирже — не тратим запрос на funding.
                        result.FilteredCount++;
                        ReportProgress(options, exchangeId, plannedTotal, incrementCompleted, everyN);
                        continue;
                    }
                }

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
                        if (options.FetchMarketMetrics)
                        {
                            try
                            {
                                await ExchangeMarketMetricsFetcher.EnrichRowAsync(
                                        row,
                                        options,
                                        oiBatch,
                                        cancellationToken)
                                    .ConfigureAwait(false);
                            }
                            catch
                            {
                                // fail-open: funding-строка остаётся, метрики = 0
                            }
                        }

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

                ReportProgress(options, exchangeId, plannedTotal, incrementCompleted, everyN);
            }

            return result;
        }

        private static void ReportProgress(
            FundingRestFetchOptions options,
            string exchangeId,
            int plannedTotal,
            Func<int> incrementCompleted,
            int everyN)
        {
            if (options?.OnProgress == null || incrementCompleted == null)
            {
                return;
            }

            int done = incrementCompleted();
            if (done % everyN != 0 && (plannedTotal <= 0 || done < plannedTotal))
            {
                return;
            }

            try
            {
                options.OnProgress(new FundingRestProgress
                {
                    ExchangeId = exchangeId,
                    Completed = done,
                    Total = plannedTotal
                });
            }
            catch
            {
                // heartbeat не должен ронять fetch
            }
        }

        /// <summary>
        /// Список реально торгуемых USDT-перпетуалов биржи (рыночные символы в формате ToMarketSymbol).
        /// Возвращает null при любой ошибке — вызывающий код тогда не отсеивает символы (fail-open).
        /// </summary>
        public static async Task<HashSet<string>> FetchTradableInstrumentsAsync(
            string exchangeId,
            FundingRestFetchOptions options,
            CancellationToken cancellationToken)
        {
            options ??= new FundingRestFetchOptions();
            exchangeId = exchangeId?.Trim().ToLowerInvariant() ?? string.Empty;
            try
            {
                return exchangeId switch
                {
                    "binance" => await FetchBinanceTradableAsync(options, cancellationToken).ConfigureAwait(false),
                    "bybit" => await FetchBybitTradableAsync(options, cancellationToken).ConfigureAwait(false),
                    "okx" => await FetchOkxTradableAsync(options, cancellationToken).ConfigureAwait(false),
                    "bitget" => await FetchBitgetTradableAsync(options, cancellationToken).ConfigureAwait(false),
                    _ => null
                };
            }
            catch
            {
                return null;
            }
        }

        private static async Task<HashSet<string>> FetchBinanceTradableAsync(
            FundingRestFetchOptions options,
            CancellationToken cancellationToken)
        {
            const string url = "https://fapi.binance.com/fapi/v1/exchangeInfo";
            using JsonDocument doc = await GetJsonAsync(url, options.TimeoutSeconds, cancellationToken).ConfigureAwait(false);

            if (!doc.RootElement.TryGetProperty("symbols", out JsonElement symbols) ||
                symbols.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonElement item in symbols.EnumerateArray())
            {
                string status = item.TryGetProperty("status", out JsonElement st) ? st.GetString() : null;
                string contractType = item.TryGetProperty("contractType", out JsonElement ct) ? ct.GetString() : null;
                string quote = item.TryGetProperty("quoteAsset", out JsonElement qa) ? qa.GetString() : null;
                string symbol = item.TryGetProperty("symbol", out JsonElement sy) ? sy.GetString() : null;

                // Binance листит перпы под двумя contractType: обычная крипта — "PERPETUAL",
                // а TradFi-перпы (акции/товары/pre-market, underlyingType EQUITY/COMMODITY/
                // KR_EQUITY/PREMARKET) — "TRADIFI_PERPETUAL". По обоим premiumIndex отдаёт funding,
                // поэтому берём оба. Квартальные CURRENT_QUARTER/NEXT_QUARTER (срочные, не перпы)
                // остаются отсечёнными.
                if (string.Equals(status, "TRADING", StringComparison.OrdinalIgnoreCase) &&
                    (string.Equals(contractType, "PERPETUAL", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(contractType, "TRADIFI_PERPETUAL", StringComparison.OrdinalIgnoreCase)) &&
                    string.Equals(quote, "USDT", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrEmpty(symbol))
                {
                    set.Add(symbol);
                }
            }

            return set.Count > 0 ? set : null;
        }

        /// <summary>
        /// Базовые монеты TradFi-перпов Binance (contractType=TRADIFI_PERPETUAL, USDT, TRADING):
        /// акции/товары/pre-market (TSLA, NVDA, XAU, SKHYNIX…). Используется executor'ом для
        /// актуализации блок-листа «не торговать TradFi». null = не удалось получить (fail-open).
        /// </summary>
        public static async Task<HashSet<string>> FetchBinanceTradFiBaseCoinsAsync(
            FundingRestFetchOptions options,
            CancellationToken cancellationToken)
        {
            options ??= new FundingRestFetchOptions();
            const string url = "https://fapi.binance.com/fapi/v1/exchangeInfo";
            using JsonDocument doc = await GetJsonAsync(url, options.TimeoutSeconds, cancellationToken).ConfigureAwait(false);

            if (!doc.RootElement.TryGetProperty("symbols", out JsonElement symbols) ||
                symbols.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonElement item in symbols.EnumerateArray())
            {
                string status = item.TryGetProperty("status", out JsonElement st) ? st.GetString() : null;
                string contractType = item.TryGetProperty("contractType", out JsonElement ct) ? ct.GetString() : null;
                string quote = item.TryGetProperty("quoteAsset", out JsonElement qa) ? qa.GetString() : null;
                string baseAsset = item.TryGetProperty("baseAsset", out JsonElement ba) ? ba.GetString() : null;

                if (string.Equals(status, "TRADING", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(contractType, "TRADIFI_PERPETUAL", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(quote, "USDT", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrEmpty(baseAsset))
                {
                    set.Add(baseAsset.Trim().ToUpperInvariant());
                }
            }

            return set.Count > 0 ? set : null;
        }

        private static async Task<HashSet<string>> FetchBybitTradableAsync(
            FundingRestFetchOptions options,
            CancellationToken cancellationToken)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string cursor = string.Empty;

            for (int page = 0; page < 10; page++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string url = "https://api.bybit.com/v5/market/instruments-info?category=linear&limit=1000";
                if (!string.IsNullOrEmpty(cursor))
                {
                    url += $"&cursor={Uri.EscapeDataString(cursor)}";
                }

                using JsonDocument doc = await GetJsonAsync(url, options.TimeoutSeconds, cancellationToken).ConfigureAwait(false);
                JsonElement root = doc.RootElement;

                if (root.TryGetProperty("retCode", out JsonElement retCode) && retCode.GetInt32() != 0)
                {
                    break;
                }

                if (!root.TryGetProperty("result", out JsonElement result) ||
                    !result.TryGetProperty("list", out JsonElement list) ||
                    list.ValueKind != JsonValueKind.Array)
                {
                    break;
                }

                foreach (JsonElement item in list.EnumerateArray())
                {
                    string status = item.TryGetProperty("status", out JsonElement st) ? st.GetString() : null;
                    string quote = item.TryGetProperty("quoteCoin", out JsonElement qc) ? qc.GetString() : null;
                    string symbol = item.TryGetProperty("symbol", out JsonElement sy) ? sy.GetString() : null;

                    if (string.Equals(status, "Trading", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(quote, "USDT", StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrEmpty(symbol))
                    {
                        set.Add(symbol);
                    }
                }

                cursor = result.TryGetProperty("nextPageCursor", out JsonElement nc) ? nc.GetString() : null;
                if (string.IsNullOrEmpty(cursor))
                {
                    break;
                }
            }

            return set.Count > 0 ? set : null;
        }

        private static async Task<HashSet<string>> FetchOkxTradableAsync(
            FundingRestFetchOptions options,
            CancellationToken cancellationToken)
        {
            const string url = "https://www.okx.com/api/v5/public/instruments?instType=SWAP";
            using JsonDocument doc = await GetJsonAsync(url, options.TimeoutSeconds, cancellationToken).ConfigureAwait(false);
            JsonElement root = doc.RootElement;

            if (!root.TryGetProperty("code", out JsonElement code) || code.GetString() != "0")
            {
                return null;
            }

            if (!root.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonElement item in data.EnumerateArray())
            {
                string state = item.TryGetProperty("state", out JsonElement stt) ? stt.GetString() : null;
                string settle = item.TryGetProperty("settleCcy", out JsonElement sc) ? sc.GetString() : null;
                string instId = item.TryGetProperty("instId", out JsonElement ii) ? ii.GetString() : null;

                if (string.Equals(state, "live", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(settle, "USDT", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrEmpty(instId))
                {
                    set.Add(instId);
                }
            }

            return set.Count > 0 ? set : null;
        }

        private static async Task<HashSet<string>> FetchBitgetTradableAsync(
            FundingRestFetchOptions options,
            CancellationToken cancellationToken)
        {
            const string url = "https://api.bitget.com/api/v2/mix/market/contracts?productType=USDT-FUTURES";
            using JsonDocument doc = await GetJsonAsync(url, options.TimeoutSeconds, cancellationToken).ConfigureAwait(false);
            JsonElement root = doc.RootElement;

            string apiCode = root.TryGetProperty("code", out JsonElement codeEl) ? codeEl.GetString() ?? string.Empty : string.Empty;
            if (apiCode != "00000" && apiCode != "0")
            {
                return null;
            }

            if (!root.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonElement item in data.EnumerateArray())
            {
                string status = item.TryGetProperty("symbolStatus", out JsonElement ss) ? ss.GetString() : null;
                string symbol = item.TryGetProperty("symbol", out JsonElement sy) ? sy.GetString() : null;

                // Bitget v2 mix symbol уже в формате BASEUSDT (как ToMarketSymbol). symbolStatus=normal — торгуется.
                if (string.Equals(status, "normal", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrEmpty(symbol))
                {
                    set.Add(symbol);
                }
            }

            return set.Count > 0 ? set : null;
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

        internal static async Task<JsonDocument> GetJsonDocumentAsync(
            string url,
            int timeoutSeconds,
            CancellationToken cancellationToken)
        {
            // Единая точка публичного REST для всех ботов процесса: глобальный per-host троттл,
            // чтобы суммарная частота запросов к бирже не пробила лимиты /IP (общий IP инстансов).
            await ExchangeRestThrottle.WaitAsync(url, cancellationToken).ConfigureAwait(false);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(Math.Max(timeoutSeconds, 5)));
            using HttpResponseMessage response = await HttpClient.GetAsync(url, cts.Token).ConfigureAwait(false);

            // 429 Too Many Requests / 418 — зарегистрировать backoff по хосту, затем пробросить как ошибку.
            if ((int)response.StatusCode == 429 || (int)response.StatusCode == 418)
            {
                TimeSpan? retryAfter = response.Headers?.RetryAfter?.Delta;
                if (retryAfter == null && response.Headers?.RetryAfter?.Date != null)
                {
                    retryAfter = response.Headers.RetryAfter.Date.Value.UtcDateTime - DateTime.UtcNow;
                }

                ExchangeRestThrottle.NotifyThrottled(url, retryAfter);
            }

            response.EnsureSuccessStatusCode();
            string body = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            return JsonDocument.Parse(body);
        }

        private static async Task<JsonDocument> GetJsonAsync(
            string url,
            int timeoutSeconds,
            CancellationToken cancellationToken)
        {
            return await GetJsonDocumentAsync(url, timeoutSeconds, cancellationToken).ConfigureAwait(false);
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

    /// <summary>
    /// Кэш наборов реально торгуемых инструментов по биржам.
    /// Цель — снизить нагрузку на API: список инструментов подтягивается не каждый цикл скана,
    /// а один раз (при первом использовании после старта) и далее обновляется по расписанию.
    /// Экземпляр живёт в боте-сканере, поэтому при новом старте бота кэш создаётся пустым.
    /// Потокобезопасен для сценария «один писатель (refresh) + читатели (snapshot)».
    /// </summary>
    public sealed class TradableInstrumentsCache
    {
        private readonly object _sync = new object();
        private readonly SemaphoreSlim _refreshLock = new SemaphoreSlim(1, 1);
        private Dictionary<string, HashSet<string>> _byExchange =
            new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Дебаунс повторного RefreshAsync после успешного обновления (SM+PD одновременно).</summary>
        public static readonly TimeSpan RefreshDebounce = TimeSpan.FromSeconds(90);

        public DateTime LastRefreshUtc { get; private set; } = DateTime.MinValue;

        public bool IsEmpty
        {
            get
            {
                lock (_sync)
                {
                    return _byExchange.Count == 0;
                }
            }
        }

        /// <summary>Снимок текущего кэша для передачи в FundingRestFetcher (без копирования множеств).</summary>
        public IReadOnlyDictionary<string, HashSet<string>> Snapshot()
        {
            lock (_sync)
            {
                return new Dictionary<string, HashSet<string>>(_byExchange, StringComparer.OrdinalIgnoreCase);
            }
        }

        public void Clear()
        {
            lock (_sync)
            {
                _byExchange = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
                LastRefreshUtc = DateTime.MinValue;
            }
        }

        /// <summary>
        /// Перезагружает наборы инструментов для всех бирж. Если по бирже список получить не удалось
        /// (endpoint вернул null) — сохраняется предыдущий набор (keep-last-good / fail-open).
        /// Возвращает число бирж, по которым набор успешно получен в этом проходе.
        /// </summary>
        public async Task<int> RefreshAsync(
            IReadOnlyList<string> exchangeIds,
            FundingRestFetchOptions options,
            CancellationToken cancellationToken)
        {
            options ??= new FundingRestFetchOptions();
            if (exchangeIds == null || exchangeIds.Count == 0)
            {
                return 0;
            }

            await _refreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // Второй сканер (SM/PD), дождавшись lock: каталог только что обновили — не дублируем exchangeInfo.
                if (LastRefreshUtc.Year > 1970
                    && (DateTime.UtcNow - LastRefreshUtc) < RefreshDebounce)
                {
                    lock (_sync)
                    {
                        return _byExchange.Count;
                    }
                }

                var fetched = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
                int ok = 0;

                // Плановое обновление каталогов инструментов — фоновая нагрузка (крупные ответы
                // exchangeInfo/instruments-info). У funding-границы уступает бюджет хоста сигнальному
                // сканеру/executor, чтобы не спровоцировать 429 и не «съесть» окно открытия.
                using (ExchangeRestThrottle.BeginBackgroundScope())
                using (ExchangeRestThrottle.BeginSource("catalog"))
                {
                    foreach (string exchangeId in exchangeIds.Where(x => !string.IsNullOrWhiteSpace(x)))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        string ex = exchangeId.Trim().ToLowerInvariant();

                        HashSet<string> set = await FundingRestFetcher
                            .FetchTradableInstrumentsAsync(ex, options, cancellationToken)
                            .ConfigureAwait(false);

                        if (set != null && set.Count > 0)
                        {
                            fetched[ex] = set;
                            ok++;
                        }
                    }
                }

                lock (_sync)
                {
                    // keep-last-good: не затираем удачно полученный ранее набор «пустышкой» при сбое.
                    foreach (var kv in fetched)
                    {
                        _byExchange[kv.Key] = kv.Value;
                    }

                    LastRefreshUtc = DateTime.UtcNow;
                }

                return ok;
            }
            finally
            {
                _refreshLock.Release();
            }
        }

        /// <summary>
        /// Определяет, наступило ли время планового обновления (любое из times: HH:mm UTC),
        /// которое ещё не было выполнено (последний refresh раньше этой отметки сегодня).
        /// </summary>
        public static bool IsScheduledRefreshDue(
            DateTime nowUtc,
            DateTime lastRefreshUtc,
            IReadOnlyList<TimeSpan> times)
        {
            if (times == null || times.Count == 0)
            {
                return false;
            }

            foreach (TimeSpan t in times)
            {
                DateTime scheduledToday = nowUtc.Date + t;
                if (nowUtc >= scheduledToday && lastRefreshUtc < scheduledToday)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>Парсит строку «00:45, 08:45, 16:45» в список TimeSpan (UTC время суток).</summary>
        public static List<TimeSpan> ParseRefreshTimes(string raw)
        {
            var list = new List<TimeSpan>();
            if (string.IsNullOrWhiteSpace(raw))
            {
                return list;
            }

            foreach (string part in raw.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (TimeSpan.TryParseExact(part.Trim(), "hh\\:mm", CultureInfo.InvariantCulture, out TimeSpan ts) ||
                    TimeSpan.TryParse(part.Trim(), CultureInfo.InvariantCulture, out ts))
                {
                    list.Add(ts);
                }
            }

            return list;
        }
    }
}
