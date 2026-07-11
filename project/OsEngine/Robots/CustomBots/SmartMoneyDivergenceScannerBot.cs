/**
 * SmartMoneyDivergenceScannerBot — writer: REST metrics → smart_money_signals.csv
 */
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OsEngine;
using OsEngine.Entity;
using OsEngine.Logging;
using OsEngine.OsTrader.Panels;
using OsEngine.OsTrader.Panels.Attributes;
using OsEngine.OsTrader.Panels.Tab;
using OsEngine.Robots.Arbitrage.FundingSignals;

namespace OsEngine.Robots.Arbitrage
{
    [Bot("SmartMoneyDivergenceScannerBot")]
    public class SmartMoneyDivergenceScannerBot : BotPanel
    {
        private const int MaxScreeners = 4;
        private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(10);

        private readonly List<BotTabScreener> _screeners = new List<BotTabScreener>();
        private readonly List<StrategyParameterString> _exchangeIds = new List<StrategyParameterString>();
        private readonly List<StrategyParameterDecimal> _commissionPercents = new List<StrategyParameterDecimal>();
        private readonly object _sync = new object();

        private StrategyParameterInt _screenerCount;
        private StrategyParameterString _regime;
        private StrategyParameterString _signalsOutputPath;
        private StrategyParameterInt _scanIntervalMin;
        private StrategyParameterString _coinSource;
        private StrategyParameterString _coinList;
        private StrategyParameterInt _coinGlassTopN;
        private StrategyParameterString _coinGlassUrl;
        private StrategyParameterInt _coinGlassTimeoutSec;
        private StrategyParameterInt _coinGlassCacheTtlMin;
        private StrategyParameterInt _scanHangTimeoutMin;
        private StrategyParameterInt _apiRequestDelayMs;
        private StrategyParameterDecimal _minCompositeScore;
        private StrategyParameterDecimal _topMinRatio;
        private StrategyParameterInt _signalTtlMin;

        private System.Threading.Timer _pollTimer;
        private CancellationTokenSource _scanCts;
        private DateTime _lastScanUtc = DateTime.MinValue;
        private DateTime _scanStartedUtc = DateTime.MinValue;
        private volatile bool _scanInProgress;
        private bool _isDisposed;
        private string _lastCoinGlassSource = string.Empty;

        public SmartMoneyDivergenceScannerBot(string name, StartProgram startProgram) : base(name, startProgram)
        {
            if (startProgram is StartProgram.IsOsOptimizer or StartProgram.IsTester)
            {
                return;
            }

            InitializeParameters();

            int count = Math.Min(Math.Max(_screenerCount.ValueInt, 1), MaxScreeners);
            for (int i = 0; i < count; i++)
            {
                TabCreate(BotTabType.Screener);
                _screeners.Add(TabsScreener[i]);
            }

            for (int i = 0; i < count; i++)
            {
                _exchangeIds.Add(CreateParameter($"Exchange Id {i + 1}", DefaultExchangeId(i), "Exchange Mapping"));
                _commissionPercents.Add(CreateParameter($"Commission Ex {i + 1} %", 0.05m, 0m, 1m, 0.01m, "Exchange Mapping"));
            }

            SendLog(
                $"✅ {SmartMoneyDivergenceVersion.ScannerBotName} v{SmartMoneyDivergenceVersion.ScannerVersion} инициализирован",
                LogMessageType.System);
            DeleteEvent += DeleteBot;
            StartPollTimer();
        }

        private void InitializeParameters()
        {
            _screenerCount = CreateParameter("Screener Count", 4, 1, MaxScreeners, 1, "Settings");
            _regime = CreateParameter("Regime", "Off", new[] { "Off", "On" }, "Settings");
            _signalsOutputPath = CreateParameter(
                "Signals Output Path",
                @"C:\FundingArbitrageSignalsBot\data\signals\smart_money_signals.csv",
                "Settings");
            _scanIntervalMin = CreateParameter("Scan Interval (min)", 15, 1, 240, 1, "Settings");
            _coinSource = CreateParameter("Coin Source", "Manual", new[] { "Manual", "CoinGlass" }, "Coin Universe");
            _coinList = CreateParameter("Coin List (CSV)", "BTC,ETH,SOL", "Coin Universe");
            _coinGlassTopN = CreateParameter("CoinGlass Top N (0 = all)", 0, 0, 500, 10, "Coin Universe");
            _coinGlassUrl = CreateParameter(
                "CoinGlass URL",
                CoinGlassScrapeOptions.DefaultUrl,
                "Coin Universe");
            _coinGlassTimeoutSec = CreateParameter("CoinGlass Timeout (sec)", 120, 30, 300, 10, "Coin Universe");
            _coinGlassCacheTtlMin = CreateParameter("CoinGlass Cache TTL (min)", 30, 5, 240, 5, "Coin Universe");
            _scanHangTimeoutMin = CreateParameter("Scan Hang Timeout (min)", 20, 5, 120, 5, "Coin Universe");
            _apiRequestDelayMs = CreateParameter("API Request Delay (ms)", 300, 0, 5000, 50, "Settings");
            _minCompositeScore = CreateParameter("Min Composite Score", 0.45m, 0.1m, 1m, 0.05m, "Signal Filters");
            _topMinRatio = CreateParameter("Top Min L/S Ratio", 1.2m, 1.01m, 3m, 0.05m, "Signal Filters");
            _signalTtlMin = CreateParameter("Signal TTL (min)", 60, 5, 480, 5, "Signal Filters");
        }

        private static string DefaultExchangeId(int index)
        {
            return index switch
            {
                0 => "binance",
                1 => "bybit",
                2 => "okx",
                _ => "bitget"
            };
        }

        private void StartPollTimer()
        {
            _pollTimer = new System.Threading.Timer(_ => PollTick(), null, PollInterval, PollInterval);
        }

        private void PollTick()
        {
            if (_isDisposed || _regime.ValueString != "On")
            {
                return;
            }

            if (_scanInProgress)
            {
                TryAbortHungScan();
                return;
            }

            DateTime now = DateTime.UtcNow;
            if ((now - _lastScanUtc).TotalMinutes < _scanIntervalMin.ValueInt)
            {
                return;
            }

            _ = RunScanAsync();
        }

        private void TryAbortHungScan()
        {
            if (_scanStartedUtc == DateTime.MinValue)
            {
                return;
            }

            if ((DateTime.UtcNow - _scanStartedUtc).TotalMinutes < _scanHangTimeoutMin.ValueInt)
            {
                return;
            }

            _scanCts?.Cancel();
            _scanInProgress = false;
            _scanStartedUtc = DateTime.MinValue;
            SendLog($"⚠️ SmartMoney scan watchdog: abort after {_scanHangTimeoutMin.ValueInt} min", LogMessageType.System);
        }

        private async Task RunScanAsync()
        {
            if (_scanInProgress)
            {
                return;
            }

            _scanInProgress = true;
            _scanStartedUtc = DateTime.UtcNow;
            _scanCts?.Cancel();
            _scanCts?.Dispose();
            _scanCts = new CancellationTokenSource();
            CancellationToken cancellationToken = _scanCts.Token;

            try
            {
                var exchangeIds = _exchangeIds
                    .Take(_screenerCount.ValueInt)
                    .Select(p => p.ValueString?.Trim().ToLowerInvariant())
                    .Where(x => !string.IsNullOrEmpty(x))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                List<string> coins = await ResolveCoinListAsync(cancellationToken).ConfigureAwait(false);
                if (exchangeIds.Count == 0 || coins.Count == 0)
                {
                    SendLog("⚠️ SmartMoney scan: пустой список бирж или монет", LogMessageType.System);
                    return;
                }

                var commissions = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < Math.Min(exchangeIds.Count, _commissionPercents.Count); i++)
                {
                    commissions[exchangeIds[i]] = _commissionPercents[i].ValueDecimal / 100m;
                }

                var restOptions = new FundingRestFetchOptions
                {
                    RequestDelayMs = _apiRequestDelayMs.ValueInt,
                    FetchMarketMetrics = true,
                    OiSnapshotStorePath = OiSnapshotStore.ResolveDefaultPath(_signalsOutputPath.ValueString)
                };

                var restResult = await FundingRestFetcher.FetchAllExchangesAsync(
                    exchangeIds,
                    commissions,
                    coins,
                    restOptions,
                    cancellationToken).ConfigureAwait(false);

                foreach (FundingMetricsRow row in restResult.Metrics)
                {
                    SmartMoneyLsRatioNormalizer.NormalizeRow(row);
                }

                var config = new SmartMoneyDivergenceConfig
                {
                    MinCompositeScore = _minCompositeScore.ValueDecimal,
                    TopMinRatio = _topMinRatio.ValueDecimal,
                    SignalTtlMinutes = _signalTtlMin.ValueInt
                };

                var signals = SmartMoneyDivergenceLogic.BuildSignals(restResult.Metrics, config);
                string path = SmartMoneySignalCsvWriter.WriteFile(_signalsOutputPath.ValueString, signals);
                _lastScanUtc = DateTime.UtcNow;

                SendLog(
                    $"📤 SmartMoney CSV: {signals.Count} сигналов → {path} " +
                    $"({restResult.Metrics.Count} метрик, {coins.Count} монет, {restResult.RequestCount} REST, " +
                    $"universe={_coinSource.ValueString}/{_lastCoinGlassSource})",
                    LogMessageType.User);
            }
            catch (OperationCanceledException)
            {
                SendLog("⚠️ SmartMoney scan cancelled", LogMessageType.System);
            }
            catch (Exception ex)
            {
                SendLog($"⚠️ SmartMoney scan error: {ex.Message}", LogMessageType.Error);
            }
            finally
            {
                _scanInProgress = false;
                _scanStartedUtc = DateTime.MinValue;
            }
        }

        private async Task<List<string>> ResolveCoinListAsync(CancellationToken cancellationToken)
        {
            if (_coinSource.ValueString == "Manual")
            {
                _lastCoinGlassSource = "manual";
                return ParseManualCoinList();
            }

            SendLog("📡 SmartMoney: запрос CoinGlass FrArbitrage...", LogMessageType.System);

            var options = new CoinGlassShortlistOptions
            {
                CoinGlassUrl = _coinGlassUrl.ValueString,
                TopN = _coinGlassTopN.ValueInt,
                CacheTtlMinutes = _coinGlassCacheTtlMin.ValueInt,
                TimeoutSeconds = _coinGlassTimeoutSec.ValueInt,
                FallbackCoins = ParseFallbackCoins(),
                UseFallbackOnError = true,
                AutoInstallPlaywright = true
            };

            CoinGlassShortlistResult result = await CoinGlassShortlistClient.FetchShortlistAsync(options, cancellationToken)
                .ConfigureAwait(false);
            _lastCoinGlassSource = result.Source ?? string.Empty;

            if (result.Symbols == null || result.Symbols.Count == 0)
            {
                SendLog($"⚠️ CoinGlass shortlist пуст ({result.Source}): {result.Error}", LogMessageType.System);
                return new List<string>();
            }

            SendLog(
                $"✅ CoinGlass [{result.Source}{(result.FromCache ? ", cache" : "")}]: {result.Symbols.Count} монет",
                LogMessageType.System);

            if (!string.IsNullOrEmpty(result.Error))
            {
                SendLog($"⚠️ CoinGlass fallback: {result.Error}", LogMessageType.System);
            }

            return result.Symbols;
        }

        private List<string> ParseManualCoinList()
        {
            return _coinList.ValueString
                .Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(c => c.Trim().ToUpperInvariant())
                .Where(c => !string.IsNullOrEmpty(c))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(c => c.Contains('/') ? c : c + "/USDT")
                .ToList();
        }

        private List<string> ParseFallbackCoins()
        {
            return _coinList.ValueString
                .Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(c => c.Trim().ToUpperInvariant())
                .Where(c => !string.IsNullOrEmpty(c))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private void SendLog(string message, LogMessageType type)
        {
            SendNewLogMessage(message, type);
        }

        private void DeleteBot()
        {
            lock (_sync)
            {
                _isDisposed = true;
            }

            _scanCts?.Cancel();
            _scanCts?.Dispose();
            _scanCts = null;
            _pollTimer?.Dispose();
            _pollTimer = null;
        }

        public override string GetNameStrategyType() => SmartMoneyDivergenceVersion.ScannerBotName;
    }
}
