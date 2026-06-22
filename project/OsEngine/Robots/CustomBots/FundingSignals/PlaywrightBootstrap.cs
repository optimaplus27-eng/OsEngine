/**
 * Проверка и установка Playwright (python + chromium) для CoinGlass scraper.
 */
using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace OsEngine.Robots.Arbitrage.FundingSignals
{
    public sealed class PlaywrightBootstrapOptions
    {
        public string PythonExecutable { get; set; } = "python";
        public bool AutoInstall { get; set; } = true;
        public int TimeoutSeconds { get; set; } = 300;
    }

    public sealed class PlaywrightBootstrapResult
    {
        public bool IsReady { get; set; }
        public bool PackageWasMissing { get; set; }
        public bool BrowserWasMissing { get; set; }
        public bool PackageInstalled { get; set; }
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
                    Message = "Playwright already verified in this process"
                };
            }

            lock (InstallSync)
            {
                if (_verifiedReady)
                {
                    return new PlaywrightBootstrapResult
                    {
                        IsReady = true,
                        Message = "Playwright already verified in this process"
                    };
                }
            }

            var result = new PlaywrightBootstrapResult();
            string python = options.PythonExecutable?.Trim() ?? "python";

            if (!await IsPackageAvailableAsync(python, cancellationToken).ConfigureAwait(false))
            {
                result.PackageWasMissing = true;
                if (!options.AutoInstall)
                {
                    result.Message = "Playwright Python package not found. Run: pip install playwright";
                    return result;
                }

                await RunPythonCommandAsync(
                    python,
                    "-m pip install --upgrade playwright",
                    options.TimeoutSeconds,
                    cancellationToken).ConfigureAwait(false);
                result.PackageInstalled = true;

                if (!await IsPackageAvailableAsync(python, cancellationToken).ConfigureAwait(false))
                {
                    result.Message = "Failed to install Playwright Python package";
                    return result;
                }
            }

            if (!await IsChromiumAvailableAsync(python, cancellationToken).ConfigureAwait(false))
            {
                result.BrowserWasMissing = true;
                if (!options.AutoInstall)
                {
                    result.Message = "Playwright Chromium not found. Run: python -m playwright install chromium";
                    return result;
                }

                await RunPythonCommandAsync(
                    python,
                    "-m playwright install chromium",
                    options.TimeoutSeconds,
                    cancellationToken).ConfigureAwait(false);
                result.BrowserInstalled = true;

                if (!await IsChromiumAvailableAsync(python, cancellationToken).ConfigureAwait(false))
                {
                    result.Message = "Failed to install Playwright Chromium browser";
                    return result;
                }
            }

            result.IsReady = true;
            result.Message = BuildSuccessMessage(result);
            _verifiedReady = true;
            return result;
        }

        private static string BuildSuccessMessage(PlaywrightBootstrapResult result)
        {
            if (result.PackageInstalled && result.BrowserInstalled)
            {
                return "Playwright package and Chromium installed";
            }

            if (result.PackageInstalled)
            {
                return "Playwright package installed";
            }

            if (result.BrowserInstalled)
            {
                return "Playwright Chromium installed";
            }

            return "Playwright ready";
        }

        private static Task<bool> IsPackageAvailableAsync(string python, CancellationToken cancellationToken)
        {
            return RunPythonCheckAsync(
                python,
                "from playwright.async_api import async_playwright",
                30,
                cancellationToken);
        }

        private static Task<bool> IsChromiumAvailableAsync(string python, CancellationToken cancellationToken)
        {
            const string script = @"
from playwright.sync_api import sync_playwright
with sync_playwright() as p:
    browser = p.chromium.launch(headless=True)
    browser.close()
print('OK')
";
            return RunPythonCheckAsync(python, script, 60, cancellationToken);
        }

        private static async Task<bool> RunPythonCheckAsync(
            string python,
            string script,
            int timeoutSeconds,
            CancellationToken cancellationToken)
        {
            string tempScript = Path.Combine(Path.GetTempPath(), $"pw_check_{Guid.NewGuid():N}.py");
            await File.WriteAllTextAsync(tempScript, script, Encoding.UTF8, cancellationToken).ConfigureAwait(false);

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = python,
                    Arguments = $"\"{tempScript}\"",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };

                using var process = Process.Start(psi);
                if (process == null)
                {
                    return false;
                }

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(timeoutSeconds, 10)));

                await Task.Run(() =>
                {
                    while (!process.HasExited)
                    {
                        timeoutCts.Token.ThrowIfCancellationRequested();
                        Thread.Sleep(100);
                    }
                }, timeoutCts.Token).ConfigureAwait(false);

                return process.ExitCode == 0;
            }
            catch
            {
                return false;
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
                    // ignore
                }
            }
        }

        private static async Task RunPythonCommandAsync(
            string python,
            string arguments,
            int timeoutSeconds,
            CancellationToken cancellationToken)
        {
            var psi = new ProcessStartInfo
            {
                FileName = python,
                Arguments = arguments,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            using var process = Process.Start(psi)
                ?? throw new InvalidOperationException($"Failed to start: {python} {arguments}");

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(timeoutSeconds, 30)));

            await Task.Run(() =>
            {
                while (!process.HasExited)
                {
                    timeoutCts.Token.ThrowIfCancellationRequested();
                    Thread.Sleep(200);
                }
            }, timeoutCts.Token).ConfigureAwait(false);

            if (process.ExitCode != 0)
            {
                string stderr = await process.StandardError.ReadToEndAsync().ConfigureAwait(false);
                throw new InvalidOperationException(
                    $"Command failed ({process.ExitCode}): {python} {arguments}. {Trim(stderr)}");
            }
        }

        private static string Trim(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return string.Empty;
            }

            return text.Length <= 400 ? text : text.Substring(0, 400) + "...";
        }
    }
}
