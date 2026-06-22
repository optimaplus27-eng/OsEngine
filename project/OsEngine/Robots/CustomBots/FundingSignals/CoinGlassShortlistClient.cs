/**
 * CoinGlass FrArbitrage shortlist — порт логики scripts/coinglass_scraper.py.
 * Получает топ монет для арбитража funding; используется FundingShortListSignalCarryTradeBot.
 */
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace OsEngine.Robots.Arbitrage.FundingSignals
{
    public sealed class CoinGlassShortlistOptions
    {
        public string PythonExecutable { get; set; } = "python";
        public string PythonProjectPath { get; set; } = @"C:\FundingArbitrageSignalsBot";
        public int TopN { get; set; } = 15;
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

        private static readonly Regex StdoutSymbolRegex = new Regex(
            @"\b([A-Z0-9]{1,15}/USDT)\b",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        public static CoinGlassShortlistResult FetchShortlist(CoinGlassShortlistOptions options)
        {
            return FetchShortlistAsync(options, CancellationToken.None).GetAwaiter().GetResult();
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
                        PythonExecutable = options.PythonExecutable,
                        AutoInstall = options.AutoInstallPlaywright,
                        TimeoutSeconds = Math.Max(options.TimeoutSeconds, 120)
                    },
                    cancellationToken).ConfigureAwait(false);

                if (!playwright.IsReady)
                {
                    throw new InvalidOperationException(playwright.Message);
                }

                var symbols = await RunPythonScraperAsync(options, cancellationToken).ConfigureAwait(false);
                if (symbols.Count > 0)
                {
                    StoreCache(symbols, options.TopN, options.CacheTtlMinutes);
                    return BuildResult(symbols, "coinglass", false, string.Empty);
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
                .Take(100)
                .ToList();
        }

        private static async Task<List<string>> RunPythonScraperAsync(
            CoinGlassShortlistOptions options,
            CancellationToken cancellationToken)
        {
            string projectPath = options.PythonProjectPath?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(projectPath) || !Directory.Exists(projectPath))
            {
                throw new InvalidOperationException($"Python project path not found: {projectPath}");
            }

            string script = BuildInlineScript(projectPath, options.TopN);
            string tempScript = Path.Combine(Path.GetTempPath(), $"coinglass_shortlist_{Guid.NewGuid():N}.py");
            await File.WriteAllTextAsync(tempScript, script, Encoding.UTF8, cancellationToken).ConfigureAwait(false);

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = options.PythonExecutable,
                    Arguments = $"\"{tempScript}\"",
                    WorkingDirectory = projectPath,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };

                using var process = new Process { StartInfo = psi };
                if (!process.Start())
                {
                    throw new InvalidOperationException("Failed to start Python process for CoinGlass");
                }

                var stdoutTask = process.StandardOutput.ReadToEndAsync();
                var stderrTask = process.StandardError.ReadToEndAsync();

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(options.TimeoutSeconds, 30)));

                await Task.Run(() =>
                {
                    while (!process.HasExited)
                    {
                        timeoutCts.Token.ThrowIfCancellationRequested();
                        Thread.Sleep(200);
                    }
                }, timeoutCts.Token).ConfigureAwait(false);

                string stdout = await stdoutTask.ConfigureAwait(false);
                string stderr = await stderrTask.ConfigureAwait(false);

                if (process.ExitCode != 0)
                {
                    throw new InvalidOperationException(
                        $"CoinGlass Python exit {process.ExitCode}: {TrimForLog(stderr)}");
                }

                return ParsePythonOutput(stdout);
            }
            finally
            {
                try
                {
                    if (File.Exists(tempScript))
                    {
                        File.Delete(tempScript);
                    }
                }
                catch
                {
                    // ignore temp cleanup errors
                }
            }
        }

        private static string BuildInlineScript(string projectPath, int topN)
        {
            string escapedPath = projectPath.Replace("\\", "\\\\");
            return $@"import asyncio
import json
import sys
sys.path.insert(0, r'{escapedPath}')
from scripts.coinglass_scraper import parse_coinglass_frarbitrage

async def main():
    symbols = await parse_coinglass_frarbitrage(top_n={topN.ToString(CultureInfo.InvariantCulture)})
    print(json.dumps(symbols))

asyncio.run(main())
";
        }

        private static List<string> ParsePythonOutput(string stdout)
        {
            if (string.IsNullOrWhiteSpace(stdout))
            {
                return new List<string>();
            }

            string trimmed = stdout.Trim();
            int jsonStart = trimmed.IndexOf('[');
            int jsonEnd = trimmed.LastIndexOf(']');
            if (jsonStart >= 0 && jsonEnd > jsonStart)
            {
                string json = trimmed.Substring(jsonStart, jsonEnd - jsonStart + 1);
                try
                {
                    var symbols = JsonSerializer.Deserialize<List<string>>(json);
                    if (symbols != null && symbols.Count > 0)
                    {
                        return NormalizeSymbols(symbols);
                    }
                }
                catch (JsonException)
                {
                    // fall through to regex parsing
                }
            }

            return StdoutSymbolRegex.Matches(stdout)
                .Cast<Match>()
                .Select(m => m.Groups[1].Value)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static string TrimForLog(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return string.Empty;
            }

            return text.Length <= 500 ? text : text.Substring(0, 500) + "...";
        }
    }
}
