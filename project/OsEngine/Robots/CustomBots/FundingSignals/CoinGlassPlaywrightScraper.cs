/**
 * CoinGlass FrArbitrage scraper — Microsoft.Playwright (.NET), без Python.
 * Парсит tr[data-row-key] после рендеринга страницы в headless Chromium.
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
            var parsed = rowKeys
                .Select(RowKeyToStandardSymbol)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase);

            // topN <= 0 → без ограничения: берём полный список монет со страницы.
            if (topN > 0)
            {
                parsed = parsed.Take(topN);
            }

            return parsed.ToList();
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

                var handles = await page.QuerySelectorAllAsync("tr[data-row-key]").ConfigureAwait(false);
                var rowKeys = new List<string>();
                foreach (var handle in handles)
                {
                    try
                    {
                        string key = await handle.GetAttributeAsync("data-row-key").ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(key))
                        {
                            rowKeys.Add(key);
                        }
                    }
                    finally
                    {
                        await handle.DisposeAsync().ConfigureAwait(false);
                    }
                }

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
    }
}
