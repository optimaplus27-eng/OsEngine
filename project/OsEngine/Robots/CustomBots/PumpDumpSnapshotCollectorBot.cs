/*
 * PumpDumpSnapshotCollectorBot — lightweight REST poller that archives metrics
 * snapshots for 7–14 day hit-rate calibration.
 *
 * Writes ONLY to PumpDumpSnapshotArchive (snapshots_yyyyMMdd.csv).
 * Does NOT write pump_dump_signals.csv (owned by the scanner sibling).
 *
 * Collect-time: PriceChangePct=0, VolumeSpikeRatio=1.0 (no short-window volume from REST).
 * OI change comes from OiSnapshotStore when FetchMarketMetrics is enabled.
 *
 * Universe: Coin Source = Exchange Catalog (default, shared TradableInstrumentsCache +
 * light-pass OI filter) or Manual Coin List. Aligns collector coverage with PD Scanner.
 *
 * Version: see PumpDumpSnapshotArchiveVersion / VERSION_PumpDumpSnapshot.txt
 */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OsEngine.Entity;
using OsEngine.Logging;
using OsEngine.OsTrader.Panels;
using OsEngine.OsTrader.Panels.Attributes;
using OsEngine.Robots.Arbitrage.FundingSignals;

namespace OsEngine.Robots.Arbitrage
{
    [Bot("PumpDumpSnapshotCollectorBot")]
    public class PumpDumpSnapshotCollectorBot : BotPanel
    {
        private const int MaxExchanges = 8;
        private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(15);

        private readonly List<StrategyParameterString> _exchangeIds = new List<StrategyParameterString>();
        private readonly TradableInstrumentsCache _tradableCache = SharedTradableInstrumentsRegistry.Global;
        private readonly object _sync = new object();
        private readonly object _pollSync = new object();

        private StrategyParameterInt _exchangeCount;
        private StrategyParameterString _regime;
        private StrategyParameterString _snapshotOutputDir;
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
        private StrategyParameterInt _apiRequestDelayMs;
        private StrategyParameterInt _scanHangTimeoutMin;
        private StrategyParameterBool _fetchMarketMetrics;

        private System.Threading.Timer _pollTimer;
        private CancellationTokenSource _scanCts;
        private CancellationTokenSource _catalogRefreshCts;
        private DateTime _lastScanUtc = DateTime.MinValue;
        private DateTime _scanStartedUtc = DateTime.MinValue;
        private DateTime _lastPollOverlapLogUtc = DateTime.MinValue;
        private volatile bool _scanInProgress;
        private volatile int _catalogRefreshInProgress;
        private bool _isDisposed;
        private string _lastUniverseSource = string.Empty;
        private HashSet<string> _dynamicTradFiBaseCoins;

        public PumpDumpSnapshotCollectorBot(string name, StartProgram startProgram) : base(name, startProgram)
        {
            if (startProgram is StartProgram.IsOsOptimizer or StartProgram.IsTester)
            {
                return;
            }

            InitializeParameters();

            // Always MaxExchanges slots so raising Exchange Count in UI does not miss CreateParameter.
            for (int i = 0; i < MaxExchanges; i++)
            {
                _exchangeIds.Add(CreateParameter($"Exchange Id {i + 1}", DefaultExchangeId(i), "Exchange Mapping"));
            }

            SendLog(
                $"✅ {PumpDumpSnapshotArchiveVersion.CollectorBotName} v{PumpDumpSnapshotArchiveVersion.Version} " +
                $"(archive → {_snapshotOutputDir.ValueString}; Coin Source={_coinSource.ValueString})",
                LogMessageType.System);
            DeleteEvent += DeleteBot;
            StartPollTimer();
        }

        private void InitializeParameters()
        {
            _exchangeCount = CreateParameter("Exchange Count", 4, 1, MaxExchanges, 1, "Exchange Mapping");
            _regime = CreateParameter("Regime", "Off", new[] { "Off", "On" }, "Settings");
            _snapshotOutputDir = CreateParameter(
                "Snapshot Output Dir",
                PumpDumpSnapshotArchive.DefaultDirectory,
                "Settings");
            _scanIntervalMin = CreateParameter("Scan Interval (min)", 15, 1, 240, 1, "Settings");
            _scanPhaseOffsetMin = CreateParameter(
                "Scan Phase Offset (min)",
                ScannerScheduleLogic.DefaultPumpDumpSnapshotPhaseOffsetMin,
                0,
                59,
                1,
                "Settings");
            _coinSource = CreateParameter(
                "Coin Source",
                "Exchange Catalog",
                new[] { "Exchange Catalog", "Manual" },
                "Coin Universe");
            _coinList = CreateParameter(
                "Coin List (CSV)",
                "BTC,ETH,SOL,XRP,DOGE,ADA,AVAX,LINK,DOT,NEAR",
                "Coin Universe");
            _catalogMinExchanges = CreateParameter("Catalog Min Exchanges", 2, 1, MaxExchanges, 1, "Coin Universe");
            _skipTradFiPerps = CreateParameter("Skip TradFi Perps", "On", new[] { "On", "Off" }, "Coin Universe");
            _tradFiCoins = CreateParameter("TradFi Coins (CSV)", TradFiCoinRegistry.DefaultTradFiCoins, "Coin Universe");
            _autoUpdateTradFiCoins = CreateParameter("Auto Update TradFi Coins", true, "Coin Universe");
            _catalogRefreshTimes = CreateParameter("Catalog Refresh Times (UTC)", "00:25, 12:25", "Coin Universe");
            _minOpenInterestUsdt = CreateParameter(
                "Min OI USDT (store filter, 0=off)",
                5_000_000m,
                0m,
                500_000_000m,
                500_000m,
                "Filters");
            _minVolume24hUsdt = CreateParameter(
                "Min Volume 24h USDT (0=off)",
                0m,
                0m,
                500_000_000m,
                1_000_000m,
                "Filters");
            // Cap deep REST to ease Bitget L/S vs PD/SM scanners (API load); 0 = all after light.
            _maxDeepCoins = CreateParameter("Max Deep Coins (0=all)", 80, 0, 2000, 10, "Filters");
            _parallelExchanges = CreateParameter("Parallel Exchanges", 4, 1, MaxExchanges, 1, "Filters");
            _lightPassEnabled = CreateParameter("Light Pass (bulk OI)", true, "Filters");
            _apiRequestDelayMs = CreateParameter("API Request Delay (ms)", 300, 0, 5000, 50, "Settings");
            _scanHangTimeoutMin = CreateParameter("Scan Hang Timeout (min)", 20, 5, 120, 5, "Settings");
            _fetchMarketMetrics = CreateParameter("Fetch Market Metrics (OI/L/S)", true, "Settings");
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
                if (_scanInProgress)
                {
                    TryAbortHungScan();
                    return;
                }

                DateTime now = DateTime.UtcNow;
                if (!ScannerScheduleLogic.IsScanSlotDue(
                        now,
                        _lastScanUtc,
                        _scanIntervalMin.ValueInt,
                        _scanPhaseOffsetMin.ValueInt))
                {
                    return;
                }

                _ = RunCollectAsync();
            }
            finally
            {
                Monitor.Exit(_pollSync);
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
            SendLog("⏭️ PumpDump snapshot collector: poll tick пропущен (overlap)", LogMessageType.System);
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
            SendLog(
                $"⚠️ PumpDump snapshot collector watchdog: abort after {_scanHangTimeoutMin.ValueInt} min",
                LogMessageType.System);
        }

        private async Task EnsureTradableCatalogAsync()
        {
            if (_isDisposed || _coinSource.ValueString != "Exchange Catalog")
            {
                return;
            }

            List<string> exchangeIds = GetActiveExchangeIds();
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
                            $"📋 PumpDump snapshot TradFi Coins auto-update: {updated.Split(',').Length} тикеров",
                            LogMessageType.System);
                    }
                }

                SendLog(
                    $"📋 PumpDump snapshot catalog refresh: {ok}/{exchangeIds.Count} бирж (Skip TradFi={skipTradFi})",
                    LogMessageType.System);
            }
            catch (OperationCanceledException)
            {
                // ignored
            }
            catch (Exception ex)
            {
                SendLog($"⚠️ PumpDump snapshot catalog refresh: {ex.Message}", LogMessageType.System);
            }
            finally
            {
                Interlocked.Exchange(ref _catalogRefreshInProgress, 0);
            }
        }

        private async Task RunCollectAsync()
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
                await EnsureTradableCatalogAsync().ConfigureAwait(false);

                List<string> exchangeIds = GetActiveExchangeIds();
                List<string> universe = await ResolveCoinListAsync(exchangeIds, cancellationToken).ConfigureAwait(false);
                if (exchangeIds.Count == 0 || universe.Count == 0)
                {
                    SendLog("⚠️ PumpDump snapshot: пустой список бирж или монет", LogMessageType.System);
                    return;
                }

                List<string> deepCoins = universe;
                int lightFiltered = universe.Count;
                if (_lightPassEnabled.ValueBool)
                {
                    var lightOptions = new FundingRestFetchOptions
                    {
                        TimeoutSeconds = 30,
                        RequestDelayMs = 0
                    };

                    Dictionary<string, SmartMoneyLightSnapshot> light;
                    using (ExchangeRestThrottle.BeginBackgroundScope())
                    using (ExchangeRestThrottle.BeginSource("pd-snapshot"))
                    {
                        light = await SmartMoneyLightMetricsFetcher.FetchMergedAsync(
                                exchangeIds, lightOptions, cancellationToken)
                            .ConfigureAwait(false);
                    }

                    deepCoins = SmartMoneyLightMetricsFetcher.FilterUniverse(
                        universe,
                        light,
                        _minOpenInterestUsdt.ValueDecimal,
                        _minVolume24hUsdt.ValueDecimal,
                        failOpenWithoutLightData: true);
                    lightFiltered = deepCoins.Count;
                }

                if (_maxDeepCoins.ValueInt > 0 && deepCoins.Count > _maxDeepCoins.ValueInt)
                {
                    deepCoins = deepCoins.Take(_maxDeepCoins.ValueInt).ToList();
                }

                if (deepCoins.Count == 0)
                {
                    SendLog(
                        $"⚠️ PumpDump snapshot: deepCoins=0 after light/max " +
                        $"(universe={universe.Count}, light={lightFiltered})",
                        LogMessageType.System);
                    return;
                }

                var commissions = exchangeIds.ToDictionary(x => x, _ => 0.001m, StringComparer.OrdinalIgnoreCase);
                string snapshotDir = PumpDumpSnapshotArchive.ResolveDirectory(_snapshotOutputDir.ValueString);
                string oiStorePath = System.IO.Path.Combine(snapshotDir, "oi_snapshots_collector.csv");

                IReadOnlyDictionary<string, HashSet<string>> tradableSnapshot = _tradableCache.Snapshot();
                var restOptions = new FundingRestFetchOptions
                {
                    RequestDelayMs = _apiRequestDelayMs.ValueInt,
                    TimeoutSeconds = 30,
                    FetchMarketMetrics = _fetchMarketMetrics.ValueBool,
                    OiSnapshotStorePath = _fetchMarketMetrics.ValueBool ? oiStorePath : string.Empty,
                    ValidateTradableInstruments = true
                };

                FundingRestFetchResult restResult;
                using (ExchangeRestThrottle.BeginBackgroundScope())
                using (ExchangeRestThrottle.BeginSource("pd-snapshot"))
                {
                    restResult = _parallelExchanges.ValueInt > 1
                        ? await FundingRestFetcher.FetchAllExchangesParallelAsync(
                            exchangeIds,
                            commissions,
                            deepCoins,
                            restOptions,
                            cancellationToken,
                            tradableSnapshot,
                            _parallelExchanges.ValueInt).ConfigureAwait(false)
                        : await FundingRestFetcher.FetchAllExchangesAsync(
                            exchangeIds,
                            commissions,
                            deepCoins,
                            restOptions,
                            cancellationToken,
                            tradableSnapshot).ConfigureAwait(false);
                }

                DateTime observedAt = DateTime.UtcNow;
                decimal minOi = _minOpenInterestUsdt.ValueDecimal;
                var toStore = new List<PumpDumpMetricsSnapshot>();

                foreach (FundingMetricsRow row in restResult.Metrics)
                {
                    if (row == null || row.MarkPrice <= 0m)
                    {
                        continue;
                    }

                    if (minOi > 0m)
                    {
                        decimal oiUsdt = row.OpenInterest * row.MarkPrice;
                        if (oiUsdt < minOi)
                        {
                            continue;
                        }
                    }

                    // REST has no short-window price/volume spike; store neutrals for calibration
                    // (forward returns join mark_price series later).
                    PumpDumpMetricsSnapshot snap = PumpDumpMetricsMapper.FromFundingRow(
                        row,
                        priceChangePct: 0m,
                        volumeSpikeRatio: 1m,
                        observedAtUtc: observedAt);
                    if (snap != null)
                    {
                        toStore.Add(snap);
                    }
                }

                int written = PumpDumpSnapshotArchive.Append(snapshotDir, toStore);
                _lastScanUtc = DateTime.UtcNow;

                SendLog(
                    $"📥 PumpDump snapshots: {written} rows → {snapshotDir} " +
                    $"(universe={universe.Count}, light={lightFiltered}, deep={deepCoins.Count}, " +
                    $"REST metrics={restResult.Metrics.Count}, filtered={restResult.FilteredCount}, " +
                    $"req={restResult.RequestCount}, fail={restResult.FailedCount}, source={_lastUniverseSource})",
                    LogMessageType.User);
            }
            catch (OperationCanceledException)
            {
                SendLog("⚠️ PumpDump snapshot collect cancelled", LogMessageType.System);
            }
            catch (Exception ex)
            {
                SendLog($"⚠️ PumpDump snapshot collect error: {ex.Message}", LogMessageType.Error);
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
                SendLog("⚠️ PumpDump snapshot catalog пуст — fallback на Manual Coin List", LogMessageType.System);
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
                $"📋 PumpDump snapshot universe: {universe.Count} монет " +
                $"({exchangeIds.Count} бирж, minEx={_catalogMinExchanges.ValueInt})",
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
            // _tradableCache — общий на процесс: не Clear при DeleteBot.
            _dynamicTradFiBaseCoins = null;
        }

        public override string GetNameStrategyType() => PumpDumpSnapshotArchiveVersion.CollectorBotName;
    }
}
