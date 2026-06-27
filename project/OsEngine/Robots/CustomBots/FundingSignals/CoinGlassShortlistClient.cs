/**
 * CoinGlass FrArbitrage shortlist — Microsoft.Playwright (.NET), без Python.
 */
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace OsEngine.Robots.Arbitrage.FundingSignals
{
    public sealed class CoinGlassShortlistOptions
    {
        public string CoinGlassUrl { get; set; } = CoinGlassScrapeOptions.DefaultUrl;

        // 0 = без ограничения (берём все монеты со страницы).
        public int TopN { get; set; } = 0;
        public int CacheTtlMinutes { get; set; } = 30;
        public int TimeoutSeconds { get; set; } = 120;
        public IReadOnlyList<string> FallbackCoins { get; set; } = Array.Empty<string>();
        public bool UseFallbackOnError { get; set; } = true;
        public bool AutoInstallPlaywright { get; set; } = true;
    }

    public sealed class CoinGlassShortlistResult
    {
        public List<string> Symbols { get; set; } = new List<string>();
        public List<string> BaseCoins { get; set; } = new List<string>();
        public bool FromCache { get; set; }
        public string Source { get; set; } = string.Empty;
        public string Error { get; set; } = string.Empty;
        public DateTime FetchedAtUtc { get; set; } = DateTime.UtcNow;
    }

    public static class CoinGlassShortlistClient
    {
        private static readonly object CacheSync = new object();
        private static List<string> _cachedSymbols = new List<string>();
        private static DateTime _cacheExpiresUtc = DateTime.MinValue;
        private static int _cachedTopN;

        public static CoinGlassShortlistResult FetchShortlist(CoinGlassShortlistOptions options)
        {
            return FetchShortlist(options, CancellationToken.None);
        }

        public static CoinGlassShortlistResult FetchShortlist(
            CoinGlassShortlistOptions options,
            CancellationToken cancellationToken)
        {
            return FetchShortlistAsync(options, cancellationToken).GetAwaiter().GetResult();
        }

        public static async Task<CoinGlassShortlistResult> FetchShortlistAsync(
            CoinGlassShortlistOptions options,
            CancellationToken cancellationToken = default)
        {
            if (TryGetCached(options.TopN, out var cached))
            {
                return BuildResult(cached, "coinglass_cache", true, string.Empty);
            }

            try
            {
                var playwright = await PlaywrightBootstrap.EnsureReadyAsync(
                    new PlaywrightBootstrapOptions
                    {
                        AutoInstall = options.AutoInstallPlaywright,
                        TimeoutSeconds = Math.Max(options.TimeoutSeconds, 120)
                    },
                    cancellationToken).ConfigureAwait(false);

                if (!playwright.IsReady)
                {
                    throw new InvalidOperationException(playwright.Message);
                }

                var symbols = await CoinGlassPlaywrightScraper.FetchTopSymbolsAsync(
                    new CoinGlassScrapeOptions
                    {
                        Url = options.CoinGlassUrl,
                        TopN = options.TopN,
                        TimeoutMs = options.TimeoutSeconds * 1000
                    },
                    cancellationToken).ConfigureAwait(false);

                if (symbols.Count > 0)
                {
                    StoreCache(symbols, options.TopN, options.CacheTtlMinutes);
                    return BuildResult(symbols, "coinglass_dotnet", false, string.Empty);
                }
            }
            catch (Exception ex)
            {
                if (!options.UseFallbackOnError || options.FallbackCoins.Count == 0)
                {
                    return new CoinGlassShortlistResult
                    {
                        Source = "error",
                        Error = ex.Message
                    };
                }

                var fallback = NormalizeSymbols(options.FallbackCoins);
                return BuildResult(fallback, "fallback", false, ex.Message);
            }

            if (options.UseFallbackOnError && options.FallbackCoins.Count > 0)
            {
                var fallback = NormalizeSymbols(options.FallbackCoins);
                return BuildResult(fallback, "fallback", false, "CoinGlass returned empty list");
            }

            return new CoinGlassShortlistResult
            {
                Source = "empty",
                Error = "CoinGlass returned empty list"
            };
        }

        public static Dictionary<string, List<string>> BuildPerExchangeShortlist(
            IReadOnlyList<string> baseCoins,
            IReadOnlyDictionary<string, HashSet<string>> exchangeAvailableCoins)
        {
            var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

            foreach (var pair in exchangeAvailableCoins)
            {
                var matched = baseCoins
                    .Where(c => pair.Value.Contains(c))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(c => c, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (matched.Count > 0)
                {
                    result[pair.Key] = matched;
                }
            }

            return result;
        }

        public static HashSet<string> CollectAvailableCoinsFromScreeners(
            IReadOnlyList<string> exchangeIds,
            Func<int, IEnumerable<string>> getScreenerSecurityNames,
            string suffixesToStrip)
        {
            var perExchange = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < exchangeIds.Count; i++)
            {
                string exchangeId = exchangeIds[i]?.Trim().ToLowerInvariant() ?? $"exchange{i + 1}";
                if (string.IsNullOrWhiteSpace(exchangeId))
                {
                    continue;
                }

                if (!perExchange.ContainsKey(exchangeId))
                {
                    perExchange[exchangeId] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                }

                foreach (string securityName in getScreenerSecurityNames(i) ?? Enumerable.Empty<string>())
                {
                    string baseCoin = CoinNameNormalizer.GetBaseCoinName(securityName, suffixesToStrip);
                    if (!string.IsNullOrWhiteSpace(baseCoin))
                    {
                        perExchange[exchangeId].Add(baseCoin);
                    }
                }
            }

            var union = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var set in perExchange.Values)
            {
                union.UnionWith(set);
            }

            return union;
        }

        public static List<string> IntersectShortlistWithAvailable(
            IReadOnlyList<string> baseCoins,
            IReadOnlySet<string> availableCoins)
        {
            return baseCoins
                .Where(c => availableCoins.Contains(c))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(c => c, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static bool TryGetCached(int topN, out List<string> symbols)
        {
            lock (CacheSync)
            {
                if (_cachedSymbols.Count > 0 &&
                    _cachedTopN == topN &&
                    DateTime.UtcNow < _cacheExpiresUtc)
                {
                    symbols = _cachedSymbols.ToList();
                    return true;
                }
            }

            symbols = new List<string>();
            return false;
        }

        private static void StoreCache(List<string> symbols, int topN, int ttlMinutes)
        {
            lock (CacheSync)
            {
                _cachedSymbols = symbols.ToList();
                _cachedTopN = topN;
                _cacheExpiresUtc = DateTime.UtcNow.AddMinutes(Math.Max(ttlMinutes, 1));
            }
        }

        private static CoinGlassShortlistResult BuildResult(
            List<string> symbols,
            string source,
            bool fromCache,
            string error)
        {
            var normalized = NormalizeSymbols(symbols);
            return new CoinGlassShortlistResult
            {
                Symbols = normalized,
                BaseCoins = normalized
                    .Select(FundingSymbolNormalizer.BaseCoinFromSymbol)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList(),
                Source = source,
                FromCache = fromCache,
                Error = error ?? string.Empty,
                FetchedAtUtc = DateTime.UtcNow
            };
        }

        private static List<string> NormalizeSymbols(IEnumerable<string> raw)
        {
            return raw
                .Select(s => FundingSymbolNormalizer.ToStandardSymbol(s?.Trim() ?? string.Empty))
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }
}
