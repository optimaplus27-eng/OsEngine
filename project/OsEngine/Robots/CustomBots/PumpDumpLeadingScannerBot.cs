/**
 * PumpDumpLeadingScannerBot — writer: REST metrics → pump_dump_signals.csv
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
    [Bot("PumpDumpLeadingScannerBot")]
    public class PumpDumpLeadingScannerBot : BotPanel
    {
        private const int MaxExchanges = 8;
        private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(10);
        // Как v140: N screener'ов = Exchange Count (1 на биржу) — только Server/Exchange mapping.
        // Скан монет идёт через REST Catalog, не через Select All в screener UI.
        private readonly List<BotTabScreener> _screeners = new List<BotTabScreener>();
        private readonly List<StrategyParameterString> _exchangeIds = new List<StrategyParameterString>();
        private readonly List<StrategyParameterDecimal> _commissionPercents = new List<StrategyParameterDecimal>();
        // Общий на процесс кэш инструментов: каталоги тянутся 1×, а не по разу на каждого сканера.
        private readonly TradableInstrumentsCache _tradableCache = SharedTradableInstrumentsRegistry.Global;
        private readonly object _sync = new object();
        private StrategyParameterInt _exchangeCount;
        private StrategyParameterString _regime;
        private StrategyParameterString _signalsOutputPath;
        private StrategyParameterInt _scanIntervalMin;
        private StrategyParameterInt _scanPhaseOffsetMin;
        private StrategyParameterString _coinSource;
        private StrategyParameterString _coinList;
        private StrategyParameterInt _catalogMinExchanges;
        private StrategyParameterString _skipTradFiPerps;
        private StrategyParameterString _tradFiCoins;
        private StrategyParameterBool _autoUpdateTradFiCoins;
        private StrategyParameterString _catalogRefreshTimes;
        private StrategyParameterDecimal _minOpenInterestUsdt;
        private StrategyParameterDecimal _minVolume24hUsdt;
        private StrategyParameterInt _maxDeepCoins;
        private StrategyParameterInt _parallelExchanges;
        private StrategyParameterBool _lightPassEnabled;
        private StrategyParameterInt _scanHangTimeoutMin;
        private StrategyParameterInt _apiRequestDelayMs;
        private StrategyParameterDecimal _minOiChangePct;
        private StrategyParameterDecimal _extremeFundingAbs;
        private StrategyParameterDecimal _crowdedLongLs;
        private StrategyParameterDecimal _crowdedShortLs;
        private StrategyParameterDecimal _flatPriceAbsPct;
        private StrategyParameterDecimal _minVolumeSpikeRatio;
        private StrategyParameterDecimal _minCompositeScore;
        private StrategyParameterDecimal _smartMoneyDivMin;
        private StrategyParameterInt _signalTtlMin;
        private System.Threading.Timer _pollTimer;
        private readonly object _pollSync = new object();
        private DateTime _lastPollOverlapLogUtc = DateTime.MinValue;
        private CancellationTokenSource _scanCts;
        private CancellationTokenSource _catalogRefreshCts;
        private DateTime _lastScanUtc = DateTime.MinValue;
        private DateTime _scanStartedUtc = DateTime.MinValue;
        private volatile bool _scanInProgress;
        private volatile int _catalogRefreshInProgress;
        private bool _isDisposed;
        private DateTime _lastThrottle429ReportUtc = DateTime.MinValue;
        private string _lastUniverseSource = string.Empty;
        private HashSet<string> _dynamicTradFiBaseCoins;
        public PumpDumpLeadingScannerBot(string name, StartProgram startProgram) : base(name, startProgram)
        {
            if (startProgram is StartProgram.IsOsOptimizer or StartProgram.IsTester)
            {
                return;
            }
            InitializeParameters();

            // Паттерн v140 / PricePNL: TabCreate сразу после Exchange Count.
            // Один BotTabScreener = один Server; смешивать Binance+Bybit в одном screener нельзя.
            int screenerCount = Math.Min(Math.Max(_exchangeCount.ValueInt, 1), MaxExchanges);
            for (int i = 0; i < screenerCount; i++)
            {
                TabCreate(BotTabType.Screener);
                _screeners.Add(TabsScreener[i]);
            }

            // Всегда MaxExchanges слотов параметров (как SmartMoney scanner): смена Count в GUI
            // не досоздаёт CreateParameter.
            for (int i = 0; i < MaxExchanges; i++)
            {
                _exchangeIds.Add(CreateParameter($"Exchange Id {i + 1}", DefaultExchangeId(i), "Exchange Mapping"));
                _commissionPercents.Add(CreateParameter($"Commission Ex {i + 1} %", 0.05m, 0m, 1m, 0.01m, "Exchange Mapping"));
            }
            SendLog(
                $"✅ {PumpDumpLeadingSignalVersion.ScannerBotName} v{PumpDumpLeadingSignalVersion.ScannerVersion} инициализирован " +
                $"({_screeners.Count} screener'ов, 1 на биржу)",
                LogMessageType.System);
            SendLog(
                "ℹ️ Screener не используется для сканирования — только Server / Exchange Id (как v140). " +
                "Universe монет: Coin Source / Exchange Catalog. Select All не нужен.",
                LogMessageType.System);
            SendLog(
                $"🗓️ Deep-scan slots UTC: {ScannerScheduleLogic.FormatSlotHint(15, ScannerScheduleLogic.DefaultPumpDumpPhaseOffsetMin)} " +
                $"(param Scan Phase Offset; SM default :00)",
                LogMessageType.System);
            DeleteEvent += DeleteBot;
            StartPollTimer();
        }

        private void InitializeParameters()
        {
            var defaults = new PumpDumpPatternConfig();
            _exchangeCount = CreateParameter("Exchange Count", 4, 1, MaxExchanges, 1, "Exchange Mapping");
            _regime = CreateParameter("Regime", "Off", new[] { "Off", "On" }, "Settings");
            _signalsOutputPath = CreateParameter(
                "Signals Output Path",
                @"C:\FundingArbitrageSignalsBot\data\signals\pump_dump_signals.csv",
                "Settings");
            _scanIntervalMin = CreateParameter("Scan Interval (min)", 15, 1, 240, 1, "Settings");
            _scanPhaseOffsetMin = CreateParameter(
                "Scan Phase Offset (min)",
                ScannerScheduleLogic.DefaultPumpDumpPhaseOffsetMin,
                0,
                59,
                1,
                "Settings");
            _coinSource = CreateParameter(
                "Coin Source",
                "Exchange Catalog",
                new[] { "Exchange Catalog", "Manual" },
                "Coin Universe");
            _coinList = CreateParameter("Coin List (CSV)", "BTC,ETH,SOL", "Coin Universe");
            _catalogMinExchanges = CreateParameter("Catalog Min Exchanges", 2, 1, MaxExchanges, 1, "Coin Universe");
            _skipTradFiPerps = CreateParameter("Skip TradFi Perps", "On", new[] { "On", "Off" }, "Coin Universe");
            _tradFiCoins = CreateParameter("TradFi Coins (CSV)", TradFiCoinRegistry.DefaultTradFiCoins, "Coin Universe");
            _autoUpdateTradFiCoins = CreateParameter("Auto Update TradFi Coins", true, "Coin Universe");
            _catalogRefreshTimes = CreateParameter("Catalog Refresh Times (UTC)", "00:30, 12:30", "Coin Universe");
            _minOpenInterestUsdt = CreateParameter("Min OI USDT", defaults.MinOpenInterestUsdt, 0m, 500_000_000m, 500_000m, "Coin Universe");
            _minVolume24hUsdt = CreateParameter("Min Volume 24h USDT (0=off)", 0m, 0m, 500_000_000m, 1_000_000m, "Coin Universe");
            _maxDeepCoins = CreateParameter("Max Deep Coins (0=all)", 0, 0, 2000, 10, "Coin Universe");
            _parallelExchanges = CreateParameter("Parallel Exchanges", 4, 1, MaxExchanges, 1, "Coin Universe");
            _lightPassEnabled = CreateParameter("Light Pass (bulk OI)", true, "Coin Universe");
            _scanHangTimeoutMin = CreateParameter("Scan Hang Timeout (min)", 20, 5, 120, 5, "Coin Universe");
            _apiRequestDelayMs = CreateParameter("API Request Delay (ms)", 300, 0, 5000, 50, "Settings");
            _minOiChangePct = CreateParameter("Min OI Change %", defaults.MinOiChangePct, 0m, 100m, 0.5m, "Signal Filters");
            _extremeFundingAbs = CreateParameter("Extreme Funding Abs", defaults.ExtremeFundingAbs, 0.0001m, 0.01m, 0.0001m, "Signal Filters");
            _crowdedLongLs = CreateParameter("Crowded Long L/S", defaults.CrowdedLongLsAccounts, 1m, 5m, 0.05m, "Signal Filters");
            _crowdedShortLs = CreateParameter("Crowded Short L/S", defaults.CrowdedShortLsAccounts, 0.1m, 1m, 0.05m, "Signal Filters");
            _flatPriceAbsPct = CreateParameter("Flat Price Abs %", defaults.FlatPriceAbsPct, 0.1m, 10m, 0.1m, "Signal Filters");
            _minVolumeSpikeRatio = CreateParameter("Min Volume Spike Ratio", defaults.MinVolumeSpikeRatio, 1m, 10m, 0.1m, "Signal Filters");
            _minCompositeScore = CreateParameter("Min Composite Score", defaults.MinCompositeScore, 0.1m, 1m, 0.05m, "Signal Filters");
            _smartMoneyDivMin = CreateParameter("Smart Money Div Min", defaults.SmartMoneyDivMin, 0.05m, 1m, 0.01m, "Signal Filters");
            _signalTtlMin = CreateParameter("Signal TTL (min)", defaults.SignalTtlMinutes, 5, 480, 5, "Signal Filters");
        }

        private static string DefaultExchangeId(int index)
        {
            return index switch
            {
                0 => "binance",
                1 => "bybit",
                2 => "okx",
                3 => "bitget",
                4 => "binance",
                5 => "bybit",
                6 => "okx",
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
            if (!Monitor.TryEnter(_pollSync))
            {
                MaybeLogPollOverlapSkip();
                return;
            }
            try
            {
                _ = EnsureTradableCatalogAsync();
                DateTime now = DateTime.UtcNow;
                ReportThrottle429Sources(now);
                if (_scanInProgress)
                {
                    TryAbortHungScan();
                    return;
                }
                if (!ScannerScheduleLogic.IsScanSlotDue(
                        now,
                        _lastScanUtc,
                        _scanIntervalMin.ValueInt,
                        _scanPhaseOffsetMin.ValueInt))
                {
                    return;
                }
                _ = RunScanAsync();
            }
            finally
            {
                Monitor.Exit(_pollSync);
            }
        }

        private void ReportThrottle429Sources(DateTime nowUtc)
        {
            if (Throttle429LogReporter.TryBuild(nowUtc, ref _lastThrottle429ReportUtc, out string message))
            {
                SendLog(message, LogMessageType.System);
            }
        }

        private void MaybeLogPollOverlapSkip()
        {
            DateTime now = DateTime.UtcNow;
            if (_lastPollOverlapLogUtc != DateTime.MinValue &&
                (now - _lastPollOverlapLogUtc).TotalMinutes < 1)
            {
                return;
            }
            _lastPollOverlapLogUtc = now;
            SendLog("⏭️ PumpDump scanner: poll tick пропущен (overlap)", LogMessageType.System);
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
            SendLog($"⚠️ PumpDump scan watchdog: abort after {_scanHangTimeoutMin.ValueInt} min", LogMessageType.System);
        }

        private async Task EnsureTradableCatalogAsync()
        {
            if (_isDisposed || _coinSource.ValueString != "Exchange Catalog")
            {
                return;
            }
            var exchangeIds = GetActiveExchangeIds();
            if (exchangeIds.Count == 0)
            {
                return;
            }
            var restOptions = new FundingRestFetchOptions
            {
                RequestDelayMs = _apiRequestDelayMs.ValueInt,
                TimeoutSeconds = 30
            };
            if (_tradableCache.IsEmpty)
            {
                await RefreshTradableCatalogAsync(exchangeIds, restOptions).ConfigureAwait(false);
                return;
            }
            var times = TradableInstrumentsCache.ParseRefreshTimes(_catalogRefreshTimes.ValueString);
            if (TradableInstrumentsCache.IsScheduledRefreshDue(DateTime.UtcNow, _tradableCache.LastRefreshUtc, times))
            {
                await RefreshTradableCatalogAsync(exchangeIds, restOptions).ConfigureAwait(false);
            }
        }

        private async Task RefreshTradableCatalogAsync(
            IReadOnlyList<string> exchangeIds,
            FundingRestFetchOptions restOptions)
        {
            if (_isDisposed)
            {
                return;
            }
            if (Interlocked.CompareExchange(ref _catalogRefreshInProgress, 1, 0) != 0)
            {
                return;
            }
            _catalogRefreshCts?.Cancel();
            _catalogRefreshCts?.Dispose();
            _catalogRefreshCts = new CancellationTokenSource();
            CancellationToken token = _catalogRefreshCts.Token;
            try
            {
                int ok = await _tradableCache.RefreshAsync(exchangeIds, restOptions, token).ConfigureAwait(false);
                bool skipTradFi = TradFiSkipParamLogic.IsSkipOn(_skipTradFiPerps.ValueString);
                // Binance TradFi list: для Skip On (фильтр) и для Auto Update при Skip Off.
                if (exchangeIds.Any(x => x.Equals("binance", StringComparison.OrdinalIgnoreCase)))
                {
                    HashSet<string> dynamic = await FundingRestFetcher.FetchBinanceTradFiBaseCoinsAsync(restOptions, token)
                        .ConfigureAwait(false);
                    if (dynamic != null && dynamic.Count > 0)
                    {
                        _dynamicTradFiBaseCoins = dynamic;
                    }
                }

                if (_autoUpdateTradFiCoins.ValueBool)
                {
                    string updated = TradFiCoinRegistry.BuildAutoUpdateCsv(
                        _tradFiCoins.ValueString,
                        _dynamicTradFiBaseCoins);
                    if (!TradFiCoinRegistry.SameCoinSet(updated, _tradFiCoins.ValueString))
                    {
                        _tradFiCoins.ValueString = updated;
                        SendLog(
                            $"📋 PumpDump TradFi Coins auto-update: {updated.Split(',').Length} тикеров",
                            LogMessageType.System);
                    }
                }

                SendLog(
                    $"📋 PumpDump catalog refresh: {ok}/{exchangeIds.Count} бирж (Skip TradFi={skipTradFi})",
                    LogMessageType.System);
            }
            catch (OperationCanceledException)
            {
                // ignored
            }
            catch (Exception ex)
            {
                SendLog($"⚠️ PumpDump catalog refresh: {ex.Message}", LogMessageType.System);
            }
            finally
            {
                Interlocked.Exchange(ref _catalogRefreshInProgress, 0);
            }
        }

        private async Task RunScanAsync()
        {
            if (_isDisposed || _scanInProgress)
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
                var exchangeIds = GetActiveExchangeIds();
                List<string> coins = await ResolveCoinListAsync(exchangeIds, cancellationToken).ConfigureAwait(false);
                if (exchangeIds.Count == 0 || coins.Count == 0)
                {
                    SendLog("⚠️ PumpDump scan: пустой список бирж или монет", LogMessageType.System);
                    return;
                }
                var commissions = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < Math.Min(exchangeIds.Count, _commissionPercents.Count); i++)
                {
                    commissions[exchangeIds[i]] = _commissionPercents[i].ValueDecimal / 100m;
                }
                var signalConfig = new PumpDumpPatternConfig
                {
                    MinOpenInterestUsdt = _minOpenInterestUsdt.ValueDecimal,
                    MinOiChangePct = _minOiChangePct.ValueDecimal,
                    ExtremeFundingAbs = _extremeFundingAbs.ValueDecimal,
                    CrowdedLongLsAccounts = _crowdedLongLs.ValueDecimal,
                    CrowdedShortLsAccounts = _crowdedShortLs.ValueDecimal,
                    FlatPriceAbsPct = _flatPriceAbsPct.ValueDecimal,
                    MinVolumeSpikeRatio = _minVolumeSpikeRatio.ValueDecimal,
                    MinCompositeScore = _minCompositeScore.ValueDecimal,
                    SmartMoneyDivMin = _smartMoneyDivMin.ValueDecimal,
                    SignalTtlMinutes = _signalTtlMin.ValueInt
                };
                var pipelineOptions = new PumpDumpScanPipelineOptions
                {
                    UniverseSource = _lastUniverseSource,
                    LightPassEnabled = _lightPassEnabled.ValueBool,
                    MinOpenInterestUsdt = _minOpenInterestUsdt.ValueDecimal,
                    MinVolume24hUsdt = _minVolume24hUsdt.ValueDecimal,
                    MaxDeepCoins = _maxDeepCoins.ValueInt,
                    RequestDelayMs = _apiRequestDelayMs.ValueInt,
                    ParallelExchanges = _parallelExchanges.ValueInt,
                    OiSnapshotStorePath = OiSnapshotStore.ResolveDefaultPath(_signalsOutputPath.ValueString),
                    TradableByExchange = _tradableCache.Snapshot() as IReadOnlyDictionary<string, HashSet<string>>
                };
                PumpDumpScanPipeline.ScanResult scanResult = await PumpDumpScanPipeline.RunAsync(
                    exchangeIds,
                    commissions,
                    coins,
                    signalConfig,
                    pipelineOptions,
                    cancellationToken).ConfigureAwait(false);
                string path = PumpDumpSignalCsvWriter.WriteFile(_signalsOutputPath.ValueString, scanResult.Signals);
                _lastScanUtc = DateTime.UtcNow;
                string lightInfo = _lightPassEnabled.ValueBool
                    ? $", light={scanResult.LightFilteredCount}"
                    : string.Empty;
                SendLog(
                    $"📤 PumpDump CSV: {scanResult.Signals.Count} сигналов → {path} " +
                    $"({scanResult.DeepMetricsCount} метрик, universe={scanResult.UniverseCount}{lightInfo}, " +
                    $"{scanResult.RestRequestCount} REST, source={_lastUniverseSource})",
                    LogMessageType.User);
            }
            catch (OperationCanceledException)
            {
                SendLog("⚠️ PumpDump scan cancelled", LogMessageType.System);
            }
            catch (Exception ex)
            {
                SendLog($"⚠️ PumpDump scan error: {ex.Message}", LogMessageType.Error);
            }
            finally
            {
                _scanInProgress = false;
                _scanStartedUtc = DateTime.MinValue;
            }
        }

        private List<string> GetActiveExchangeIds()
        {
            return _exchangeIds
                .Take(_exchangeCount.ValueInt)
                .Select(p => p.ValueString?.Trim().ToLowerInvariant())
                .Where(x => !string.IsNullOrEmpty(x))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private async Task<List<string>> ResolveCoinListAsync(
            IReadOnlyList<string> exchangeIds,
            CancellationToken cancellationToken)
        {
            string source = _coinSource.ValueString ?? string.Empty;
            if (source == "Manual")
            {
                _lastUniverseSource = "manual";
                return SmartMoneyTradFiLogic.FilterOutTradFiCoins(
                    ParseManualCoinList(),
                    TradFiSkipParamLogic.IsSkipOn(_skipTradFiPerps.ValueString),
                    _tradFiCoins.ValueString,
                    _dynamicTradFiBaseCoins);
            }
            return await ResolveExchangeCatalogListAsync(exchangeIds, cancellationToken).ConfigureAwait(false);
        }

        private async Task<List<string>> ResolveExchangeCatalogListAsync(
            IReadOnlyList<string> exchangeIds,
            CancellationToken cancellationToken)
        {
            if (_tradableCache.IsEmpty)
            {
                var restOptions = new FundingRestFetchOptions { TimeoutSeconds = 30 };
                await RefreshTradableCatalogAsync(exchangeIds, restOptions).ConfigureAwait(false);
            }
            IReadOnlyDictionary<string, HashSet<string>> snapshot = _tradableCache.Snapshot();
            if (snapshot.Count == 0)
            {
                _lastUniverseSource = "catalog_empty";
                SendLog("⚠️ PumpDump catalog пуст — fallback на Manual Coin List", LogMessageType.System);
                return SmartMoneyTradFiLogic.FilterOutTradFiCoins(
                    ParseManualCoinList(),
                    TradFiSkipParamLogic.IsSkipOn(_skipTradFiPerps.ValueString),
                    _tradFiCoins.ValueString,
                    _dynamicTradFiBaseCoins);
            }
            List<string> universe = SmartMoneyUniverseResolver.Resolve(
                snapshot,
                _catalogMinExchanges.ValueInt,
                TradFiSkipParamLogic.IsSkipOn(_skipTradFiPerps.ValueString),
                _tradFiCoins.ValueString,
                _dynamicTradFiBaseCoins);
            _lastUniverseSource = $"catalog/minEx={_catalogMinExchanges.ValueInt}";
            SendLog(
                $"📋 PumpDump universe: {universe.Count} монет ({exchangeIds.Count} бирж, minEx={_catalogMinExchanges.ValueInt})",
                LogMessageType.System);
            return universe;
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

        private void SendLog(string message, LogMessageType type)
        {
            SendNewLogMessage(message, type);
        }

        private void DeleteBot()
        {
            lock (_sync)
            {
                if (_isDisposed)
                {
                    return;
                }
                _isDisposed = true;
            }
            DeleteEvent -= DeleteBot;
            _catalogRefreshCts?.Cancel();
            _catalogRefreshCts?.Dispose();
            _catalogRefreshCts = null;
            _scanCts?.Cancel();
            _scanCts?.Dispose();
            _scanCts = null;
            _pollTimer?.Dispose();
            _pollTimer = null;
            // _tradableCache — общий на процесс (SharedTradableInstrumentsRegistry): не чистим при удалении
            // одного бота, иначе другие сканеры вынуждены заново тянуть каталоги. Кэш мал и живёт с процессом.
            _dynamicTradFiBaseCoins = null;
            _screeners.Clear();
        }

        public override string GetNameStrategyType() => PumpDumpLeadingSignalVersion.ScannerBotName;
    }
}
