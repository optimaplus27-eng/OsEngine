/**
 * Проверка и установка Microsoft.Playwright + Chromium для CoinGlass scraper (.NET).
 */
using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Playwright;

namespace OsEngine.Robots.Arbitrage.FundingSignals
{
    public sealed class PlaywrightBootstrapOptions
    {
        public bool AutoInstall { get; set; } = true;
        public int TimeoutSeconds { get; set; } = 300;
    }

    public sealed class PlaywrightBootstrapResult
    {
        public bool IsReady { get; set; }
        public bool BrowserWasMissing { get; set; }
        public bool BrowserInstalled { get; set; }
        public string Message { get; set; } = string.Empty;
    }

    public static class PlaywrightBootstrap
    {
        private static readonly object InstallSync = new object();
        private static bool _verifiedReady;

        public static PlaywrightBootstrapResult EnsureReady(PlaywrightBootstrapOptions options)
        {
            return EnsureReadyAsync(options, CancellationToken.None).GetAwaiter().GetResult();
        }

        public static async Task<PlaywrightBootstrapResult> EnsureReadyAsync(
            PlaywrightBootstrapOptions options,
            CancellationToken cancellationToken = default)
        {
            if (_verifiedReady)
            {
                return new PlaywrightBootstrapResult
                {
                    IsReady = true,
                    Message = "Playwright .NET already verified in this process"
                };
            }

            lock (InstallSync)
            {
                if (_verifiedReady)
                {
                    return new PlaywrightBootstrapResult
                    {
                        IsReady = true,
                        Message = "Playwright .NET already verified in this process"
                    };
                }
            }

            var result = new PlaywrightBootstrapResult();

            if (await IsChromiumAvailableAsync(cancellationToken).ConfigureAwait(false))
            {
                result.IsReady = true;
                result.Message = "Playwright Chromium ready";
                _verifiedReady = true;
                return result;
            }

            result.BrowserWasMissing = true;
            if (!options.AutoInstall)
            {
                result.Message =
                    "Playwright Chromium not found. Run: pwsh bin/Debug/playwright.ps1 install chromium";
                return result;
            }

            await InstallChromiumAsync(options.TimeoutSeconds, cancellationToken).ConfigureAwait(false);
            result.BrowserInstalled = true;

            if (!await IsChromiumAvailableAsync(cancellationToken).ConfigureAwait(false))
            {
                result.Message = "Failed to install Playwright Chromium browser";
                return result;
            }

            result.IsReady = true;
            result.Message = "Playwright Chromium installed";
            _verifiedReady = true;
            return result;
        }

        public static Task InstallChromiumAsync(int timeoutSeconds, CancellationToken cancellationToken = default)
        {
            return Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                int exitCode = Microsoft.Playwright.Program.Main(new[] { "install", "chromium" });
                if (exitCode != 0)
                {
                    throw new InvalidOperationException(
                        $"playwright install chromium failed with exit code {exitCode}");
                }
            }, cancellationToken);
        }

        private static async Task<bool> IsChromiumAvailableAsync(CancellationToken cancellationToken)
        {
            IPlaywright playwright = null;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                playwright = await Playwright.CreateAsync().ConfigureAwait(false);
                await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
                {
                    Headless = true
                }).ConfigureAwait(false);
                await browser.CloseAsync().ConfigureAwait(false);
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                // Освобождаем driver-процесс даже при сбое LaunchAsync (иначе утечка при ретраях).
                playwright?.Dispose();
            }
        }
    }
}
