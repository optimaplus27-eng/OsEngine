/**
 * CoinGlass FrArbitrage scraper — Microsoft.Playwright (.NET), без Python.
 * Парсит tr[data-row-key] со всех страниц таблицы (пагинация Ant Design),
 * сохраняя порядок CoinGlass (иерархия PNL).
 */
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Playwright;

namespace OsEngine.Robots.Arbitrage.FundingSignals
{
    public sealed class CoinGlassScrapeOptions
    {
        public const string DefaultUrl = "https://www.coinglass.com/ru/FrArbitrage";

        public string Url { get; set; } = DefaultUrl;

        // 0 = без ограничения (берём все монеты со страницы).
        public int TopN { get; set; } = 0;
        public int TimeoutMs { get; set; } = 120_000;
        public int RenderWaitMs { get; set; } = 5_000;
        public int PaginationWaitMs { get; set; } = 1_500;

        // 0 = все страницы пагинации (до кнопки Next disabled).
        public int MaxPaginationPages { get; set; } = 0;
    }

    public static class CoinGlassSymbolParser
    {
        public static string RowKeyToStandardSymbol(string rowKey)
        {
            if (string.IsNullOrWhiteSpace(rowKey))
            {
                return string.Empty;
            }

            string symbol = rowKey.Trim().ToUpperInvariant();
            if (symbol.Contains('/'))
            {
                return FundingSymbolNormalizer.ToStandardSymbol(symbol);
            }

            if (symbol.Length > 15)
            {
                return string.Empty;
            }

            return $"{symbol}/USDT";
        }

        public static List<string> ParseRowKeys(IEnumerable<string> rowKeys, int topN)
        {
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string rowKey in rowKeys)
            {
                string symbol = RowKeyToStandardSymbol(rowKey);
                if (string.IsNullOrWhiteSpace(symbol) || !seen.Add(symbol))
                {
                    continue;
                }

                result.Add(symbol);
            }

            // topN <= 0 → без ограничения: берём полный список монет со страницы.
            if (topN > 0)
            {
                return result.Take(topN).ToList();
            }

            return result;
        }
    }

    public static class CoinGlassPlaywrightScraper
    {
        public static Task<List<string>> FetchTopSymbolsAsync(
            CoinGlassScrapeOptions options,
            CancellationToken cancellationToken = default)
        {
            return FetchTopSymbolsAsync(options, null, cancellationToken);
        }

        public static async Task<List<string>> FetchTopSymbolsAsync(
            CoinGlassScrapeOptions options,
            IPlaywright playwright,
            CancellationToken cancellationToken = default)
        {
            if (options == null)
            {
                throw new ArgumentNullException(nameof(options));
            }

            bool ownsPlaywright = playwright == null;
            IPlaywright pw = playwright ?? await Playwright.CreateAsync().ConfigureAwait(false);

            try
            {
                await using var browser = await pw.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
                {
                    Headless = true
                }).ConfigureAwait(false);

                var page = await browser.NewPageAsync(new BrowserNewPageOptions
                {
                    ViewportSize = new ViewportSize { Width = 1400, Height = 900 },
                    UserAgent =
                        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36"
                }).ConfigureAwait(false);

                cancellationToken.ThrowIfCancellationRequested();

                await page.GotoAsync(
                    options.Url,
                    new PageGotoOptions
                    {
                        WaitUntil = WaitUntilState.NetworkIdle,
                        Timeout = options.TimeoutMs
                    }).ConfigureAwait(false);

                if (options.RenderWaitMs > 0)
                {
                    await page.WaitForTimeoutAsync(options.RenderWaitMs).ConfigureAwait(false);
                }

                await page.WaitForSelectorAsync(
                    "tr[data-row-key]",
                    new PageWaitForSelectorOptions
                    {
                        Timeout = Math.Min(options.TimeoutMs, 30_000)
                    }).ConfigureAwait(false);

                var rowKeys = await CollectAllRowKeysAsync(page, options, cancellationToken).ConfigureAwait(false);

                if (rowKeys.Count == 0)
                {
                    return new List<string>();
                }

                return CoinGlassSymbolParser.ParseRowKeys(rowKeys, options.TopN);
            }
            finally
            {
                if (ownsPlaywright)
                {
                    pw.Dispose();
                }
            }
        }

        /// <summary>
        /// Собирает все data-row-key, проходя страницы пагинации Ant Design
        /// и сохраняя порядок появления (иерархия CoinGlass).
        /// </summary>
        internal static async Task<List<string>> CollectAllRowKeysAsync(
            IPage page,
            CoinGlassScrapeOptions options,
            CancellationToken cancellationToken)
        {
            await TryDismissConsentAsync(page).ConfigureAwait(false);

            var orderedKeys = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int pageWaitMs = Math.Max(options.PaginationWaitMs, 300);
            int maxPages = options.MaxPaginationPages > 0 ? options.MaxPaginationPages : 200;

            for (int pageIndex = 1; pageIndex <= maxPages; pageIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                await page.WaitForSelectorAsync(
                    "tr[data-row-key]",
                    new PageWaitForSelectorOptions
                    {
                        Timeout = Math.Min(options.TimeoutMs, 30_000)
                    }).ConfigureAwait(false);

                int before = orderedKeys.Count;
                await AppendVisibleRowKeysAsync(page, orderedKeys, seen).ConfigureAwait(false);

                if (pageIndex > 1 && orderedKeys.Count == before)
                {
                    break;
                }

                // TopN > 0 → достаточно собрать верхушку списка (CoinGlass уже отсортирован по PNL),
                // нет смысла обходить все страницы пагинации.
                if (options.TopN > 0 && orderedKeys.Count >= options.TopN)
                {
                    break;
                }

                if (!await HasNextPaginationPageAsync(page).ConfigureAwait(false))
                {
                    break;
                }

                if (!await ClickNextPaginationPageAsync(page).ConfigureAwait(false))
                {
                    break;
                }

                await page.WaitForTimeoutAsync(pageWaitMs).ConfigureAwait(false);
            }

            return orderedKeys;
        }

        private static async Task TryDismissConsentAsync(IPage page)
        {
            try
            {
                await page.EvaluateAsync(
                    @"() => {
                        const selectors = [
                            'button.fc-cta-consent',
                            '.fc-cta-consent',
                            'button[aria-label=""Consent""]'
                        ];
                        for (const selector of selectors) {
                            const el = document.querySelector(selector);
                            if (el) {
                                el.click();
                                return true;
                            }
                        }
                        return false;
                    }").ConfigureAwait(false);
            }
            catch
            {
                // consent banner is optional
            }
        }

        private static async Task<bool> HasNextPaginationPageAsync(IPage page)
        {
            return await page.EvaluateAsync<bool>(
                @"() => {
                    const next = document.querySelector('.ant-pagination-next');
                    return !!next && !next.classList.contains('ant-pagination-disabled');
                }").ConfigureAwait(false);
        }

        private static async Task<bool> ClickNextPaginationPageAsync(IPage page)
        {
            return await page.EvaluateAsync<bool>(
                @"() => {
                    const next = document.querySelector('.ant-pagination-next:not(.ant-pagination-disabled)');
                    if (!next) {
                        return false;
                    }
                    next.click();
                    return true;
                }").ConfigureAwait(false);
        }

        private static async Task AppendVisibleRowKeysAsync(
            IPage page,
            List<string> orderedKeys,
            HashSet<string> seen)
        {
            var batch = await page.EvaluateAsync<string[]>(
                @"() => Array.from(document.querySelectorAll('tr[data-row-key]'))
                    .map(tr => tr.getAttribute('data-row-key'))
                    .filter(key => key && key.trim().length > 0)").ConfigureAwait(false);

            if (batch == null || batch.Length == 0)
            {
                return;
            }

            foreach (string key in batch)
            {
                if (seen.Add(key))
                {
                    orderedKeys.Add(key);
                }
            }
        }
    }
}
