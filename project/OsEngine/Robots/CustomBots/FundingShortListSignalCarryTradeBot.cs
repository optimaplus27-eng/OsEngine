/**
 * FundingShortListSignalCarryTradeBot v1.3.1 — SCANNER (writer only).
 *
 * Гибридная схема:
 *   FundingShortListSignalCarryTradeBot  →  current.csv  →  FundingSignalCarryTradeBot
 *
 * 1. Парсит CoinGlass FrArbitrage (Microsoft.Playwright .NET, headless Chromium).
 * 2. Запрашивает funding/mark price по shortlist через публичные REST API бирж.
 * 3. Формирует арбитражные пары и пишет CSV (формат FundingArbitrageSignalsBot).
 * 4. Не открывает и не закрывает carry-сделки — только CSV.
 * Screener используется только для маппинга Exchange Id / комиссий (без batch-connect).
 */
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Windows.Forms.Integration;
using OsEngine;
using OsEngine.Entity;
using OsEngine.Logging;
using OsEngine.OsTrader.Panels;
using OsEngine.OsTrader.Panels.Attributes;
using OsEngine.OsTrader.Panels.Tab;
using OsEngine.Robots.Arbitrage.FundingSignals;

namespace OsEngine.Robots.Arbitrage
{
    [Bot("FundingShortListSignalCarryTradeBot")]
    public class FundingShortListSignalCarryTradeBot : BotPanel
    {
        private const int MaxScreeners = 10;
        private const bool AutoInstallPlaywrightEnabled = true;
        private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

        private readonly List<BotTabScreener> _screeners = new List<BotTabScreener>();
        private readonly List<StrategyParameterString> _exchangeIds = new List<StrategyParameterString>();
        private readonly List<StrategyParameterDecimal> _commissionPercents = new List<StrategyParameterDecimal>();
        private readonly List<FundingMetricsRow> _scanMetrics = new List<FundingMetricsRow>();
        private readonly List<ShortlistEntry> _shortlist = new List<ShortlistEntry>();
        private readonly List<ArbitrageSignalRecord> _lastSignals = new List<ArbitrageSignalRecord>();
        private readonly Dictionary<string, List<string>> _perExchangeShortlist = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        private readonly object _sync = new object();

        private StrategyParameterInt _screenerCount;
        private StrategyParameterString _regime;
        private StrategyParameterString _signalsOutputPath;
        private StrategyParameterInt _scanAtHourMinute;
        private StrategyParameterInt _shortlistSize;
        private StrategyParameterInt _scanFundingWindowHours;
        private StrategyParameterDecimal _tradeAmountPerLeg;
        private StrategyParameterDecimal _liquidityThreshold;
        private StrategyParameterInt _topSignalsToExport;
        private StrategyParameterDecimal _minNetProfitUsdt;
        private StrategyParameterBool _requirePositivePnl;
        private StrategyParameterString _fundingTimeFilter;
        private StrategyParameterBool _sortByFundingFirst;
        private StrategyParameterString _fallbackCoinList;
        private StrategyParameterString _coinGlassUrl;
        private StrategyParameterInt _coinGlassCacheTtlMin;
        private StrategyParameterInt _coinGlassTimeoutSec;
        private StrategyParameterString _suffixesToStrip;
        private StrategyParameterInt _apiRequestDelayMs;
        private StrategyParameterBool _enableDebugLogs;

        private System.Threading.Timer _pollTimer;
        private readonly object _pollSync = new object();
        private ShortListScannerState _state = ShortListScannerState.Idle;
        private DateTime _lastScanUtc = DateTime.MinValue;
        private string _lastExportFingerprint = string.Empty;
        private string _lastCoinGlassSource = string.Empty;
        private string _lastCoinGlassError = string.Empty;
        private bool _isDisposed;
        private List<string> _pendingScanCoins = new List<string>();
        private volatile bool _coinGlassFetchInProgress;
        private int _fetchGeneration;
        private CancellationTokenSource _scanCts;

        private DataGridView _grid;
        private WindowsFormsHost _host;

        public FundingShortListSignalCarryTradeBot(string name, StartProgram startProgram) : base(name, startProgram)
        {
            if (startProgram is StartProgram.IsOsOptimizer or StartProgram.IsTester)
            {
                return;
            }

            InitializeParameters();

            int count = _screenerCount.ValueInt;
            for (int i = 0; i < count; i++)
            {
                TabCreate(BotTabType.Screener);
                _screeners.Add(TabsScreener[i]);
                _exchangeIds.Add(CreateParameter($"Exchange Id {i + 1}", DefaultExchangeId(i), "Exchange Mapping"));
                _commissionPercents.Add(CreateParameter($"Commission Ex{i + 1}%", 0.1m, 0m, 1m, 0.01m, "Commissions"));
            }

            CreateServiceTable();
            StartPolling();
            DeleteEvent += DeleteBot;

            SendLog($"✅ FundingShortListSignalCarryTradeBot v{ShortListScannerVersion.Version} инициализирован", LogMessageType.System);
            SendLog($"📁 CSV Output: {_signalsOutputPath.ValueString}", LogMessageType.System);
            SendLog("🔗 Executor: FundingSignalCarryTradeBot (Signals Path = тот же файл)", LogMessageType.System);
            SendLog("📡 Shortlist: CoinGlass FrArbitrage → REST funding → CSV", LogMessageType.System);
            SendLog("ℹ️ Screener не используется для сканирования — только Exchange Id / комиссии", LogMessageType.System);
            SendLog("🎭 Playwright .NET: Chromium auto-install при первом запросе CoinGlass (всегда включено)", LogMessageType.System);
            SendLog($"⏱️ Скан по расписанию: :{_scanAtHourMinute.ValueInt:D2} UTC каждый час", LogMessageType.System);
        }

        private void InitializeParameters()
        {
            ParamGuiSettings.Title = "Funding ShortList Signal Scanner";
            ParamGuiSettings.Height = 950;
            ParamGuiSettings.Width = 800;
            const string tab = "Settings";
            const string scan = "Scan";
            const string filters = "Filters";
            const string coinglass = "CoinGlass";

            _screenerCount = CreateParameter("Screener Count", 4, 2, MaxScreeners, 1, tab);
            _regime = CreateParameter("Regime", "Off", new[] { "Off", "On" }, tab);
            _signalsOutputPath = CreateParameter(
                "Signals Output Path",
                @"C:\FundingArbitrageSignalsBot\data\signals\current.csv",
                tab);
            _scanAtHourMinute = CreateParameter("Scan At Hour Minute", 35, 0, 59, 1, scan);
            _shortlistSize = CreateParameter("Shortlist Size", 15, 3, 50, 1, scan);
            _scanFundingWindowHours = CreateParameter("Scan Funding Window (hours)", 8, 1, 24, 1, scan);
            _tradeAmountPerLeg = CreateParameter("Trade Amount Per Leg (USDT)", 10000m, 100m, 1000000m, 100m, filters);
            _liquidityThreshold = CreateParameter("Min Liquidity Score", 0.01m, 0m, 10m, 0.01m, filters);
            _topSignalsToExport = CreateParameter("Top Signals To Export", 10, 1, 50, 1, filters);
            _minNetProfitUsdt = CreateParameter("Min Net Profit USDT", 0m, 0m, 10000m, 1m, filters);
            _requirePositivePnl = CreateParameter("Require Positive PNL", true, filters);
            _fundingTimeFilter = CreateParameter(
                "Funding Time Filter",
                "All signals",
                new[] { "All signals", "1h", "4h", "8h" },
                filters);
            _sortByFundingFirst = CreateParameter("Sort By Funding First", true, filters);
            _fallbackCoinList = CreateParameter("Fallback Coin List", "BTC,ETH,SOL", coinglass);
            _coinGlassUrl = CreateParameter(
                "CoinGlass URL",
                CoinGlassScrapeOptions.DefaultUrl,
                coinglass);
            _coinGlassCacheTtlMin = CreateParameter("CoinGlass Cache TTL (min)", 30, 5, 240, 5, coinglass);
            _coinGlassTimeoutSec = CreateParameter("CoinGlass Timeout (sec)", 120, 30, 300, 10, coinglass);
            _suffixesToStrip = CreateParameter("Suffixes to Strip", ".P, -USDT-SWAP, USDT, /USDT", tab);
            _apiRequestDelayMs = CreateParameter("API Request Delay (ms)", 500, 100, 5000, 100, "Advanced");
            _enableDebugLogs = CreateParameter("Enable Debug Logs", false, "Advanced");
        }

        private static string DefaultExchangeId(int index)
        {
            return index switch
            {
                0 => "binance",
                1 => "bybit",
                2 => "okx",
                3 => "bitget",
                _ => string.Empty
            };
        }

        private void StartPolling()
        {
            StopPolling();
            _pollTimer = new System.Threading.Timer(_ => OnPollTick(), null, PollInterval, PollInterval);
        }

        private void StopPolling()
        {
            if (_pollTimer == null)
            {
                return;
            }

            _pollTimer.Change(Timeout.Infinite, Timeout.Infinite);
            _pollTimer.Dispose();
            _pollTimer = null;
        }

        private void OnPollTick()
        {
            if (_isDisposed || _regime.ValueString != "On")
            {
                return;
            }

            lock (_pollSync)
            {
                if (_isDisposed)
                {
                    return;
                }

                try
                {
                    switch (_state)
                    {
                        case ShortListScannerState.Idle:
                            TryStartScanCycle();
                            break;
                        case ShortListScannerState.FetchingCoinGlass:
                        case ShortListScannerState.FetchingFundingRest:
                            // async fetch in progress
                            break;
                        case ShortListScannerState.GeneratingSignals:
                            GenerateAndExportSignals();
                            break;
                        case ShortListScannerState.Cooldown:
                            if (IsScanDue())
                            {
                                _state = ShortListScannerState.Idle;
                            }

                            break;
                    }

                    UpdateScanTable();
                }
                catch (Exception ex)
                {
                    SendLog($"⚠️ Scanner poll error: {ex.Message}", LogMessageType.Error);
                    ResetToIdle();
                }
            }
        }

        private bool IsScanDue()
        {
            return FundingTimingLogic.IsScheduledHourMinuteReached(
                DateTime.UtcNow,
                _scanAtHourMinute.ValueInt,
                _lastScanUtc);
        }

        private void TryStartScanCycle()
        {
            if (!IsScanDue())
            {
                return;
            }

            if (_coinGlassFetchInProgress)
            {
                return;
            }

            _scanMetrics.Clear();
            _shortlist.Clear();
            _lastSignals.Clear();
            _perExchangeShortlist.Clear();
            _pendingScanCoins.Clear();

            _state = ShortListScannerState.FetchingCoinGlass;
            _coinGlassFetchInProgress = true;
            int fetchGeneration = Interlocked.Increment(ref _fetchGeneration);
            _scanCts?.Cancel();
            _scanCts?.Dispose();
            _scanCts = new CancellationTokenSource();
            var scanToken = _scanCts.Token;
            SendLog("📡 Запрос shortlist из CoinGlass FrArbitrage...", LogMessageType.System);

            Task.Run(() => FetchCoinGlassAndFundingAsync(scanToken, fetchGeneration), scanToken);
        }

        private async Task FetchCoinGlassAndFundingAsync(CancellationToken cancellationToken, int fetchGeneration)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                var options = new CoinGlassShortlistOptions
                {
                    CoinGlassUrl = _coinGlassUrl.ValueString,
                    TopN = _shortlistSize.ValueInt,
                    CacheTtlMinutes = _coinGlassCacheTtlMin.ValueInt,
                    TimeoutSeconds = _coinGlassTimeoutSec.ValueInt,
                    FallbackCoins = ParseFallbackCoins(),
                    UseFallbackOnError = true,
                    AutoInstallPlaywright = AutoInstallPlaywrightEnabled
                };

                var result = CoinGlassShortlistClient.FetchShortlist(options, cancellationToken);

                cancellationToken.ThrowIfCancellationRequested();

                lock (_pollSync)
                {
                    if (_isDisposed)
                    {
                        return;
                    }

                    _lastCoinGlassSource = result.Source;
                    _lastCoinGlassError = result.Error;

                    if (result.BaseCoins.Count == 0)
                    {
                        SendLog($"⚠️ CoinGlass shortlist пуст ({result.Source}): {result.Error}", LogMessageType.System);
                        FinishCycle();
                        return;
                    }

                    var exchangeIds = GetActiveExchangeIds();
                    _pendingScanCoins = result.BaseCoins.ToList();
                    var sharedCoins = _pendingScanCoins;
                    _perExchangeShortlist.Clear();
                    foreach (string exchangeId in exchangeIds)
                    {
                        _perExchangeShortlist[exchangeId] = sharedCoins;
                    }

                    SendLog(
                        $"✅ CoinGlass [{result.Source}{(result.FromCache ? ", cache" : "")}]: " +
                        $"{result.BaseCoins.Count} монет → REST funding",
                        LogMessageType.System);

                    foreach (var pair in _perExchangeShortlist)
                    {
                        SendLog(
                            $"  {pair.Key}: {pair.Value.Count} монет [{string.Join(", ", pair.Value.Take(8))}]",
                            LogMessageType.System);
                    }

                    _state = ShortListScannerState.FetchingFundingRest;
                }

                var standardSymbols = result.BaseCoins
                    .Select(c => FundingSymbolNormalizer.ToStandardSymbol(c + "/USDT"))
                    .ToList();
                var commissions = BuildCommissionMap();
                var restOptions = new FundingRestFetchOptions
                {
                    RequestDelayMs = _apiRequestDelayMs.ValueInt,
                    TimeoutSeconds = 15
                };

                var restResult = await FundingRestFetcher.FetchAllExchangesAsync(
                    GetActiveExchangeIds(),
                    commissions,
                    standardSymbols,
                    restOptions,
                    cancellationToken).ConfigureAwait(false);

                cancellationToken.ThrowIfCancellationRequested();

                lock (_pollSync)
                {
                    if (_isDisposed)
                    {
                        return;
                    }

                    _scanMetrics.Clear();
                    _scanMetrics.AddRange(restResult.Metrics);

                    SendLog(
                        $"✅ REST funding: {restResult.Metrics.Count} строк, " +
                        $"{restResult.RequestCount} запросов, {restResult.FailedCount} ошибок, " +
                        $"{restResult.Elapsed.TotalSeconds:F1}s",
                        LogMessageType.System);

                    if (_scanMetrics.Count == 0)
                    {
                        SendLog("⚠️ REST funding не вернул метрик — сигналы не сформированы", LogMessageType.System);
                        FinishCycle();
                        return;
                    }

                    _state = ShortListScannerState.GeneratingSignals;
                }
            }
            catch (OperationCanceledException)
            {
                // бот остановлен или начат новый цикл сканирования
            }
            catch (Exception ex)
            {
                lock (_pollSync)
                {
                    if (_isDisposed || fetchGeneration != _fetchGeneration)
                    {
                        return;
                    }

                    SendLog($"⚠️ Scan error: {ex.Message}", LogMessageType.Error);
                    ResetToIdle();
                }
            }
            finally
            {
                if (fetchGeneration == _fetchGeneration)
                {
                    _coinGlassFetchInProgress = false;
                }
            }
        }

        private List<string> GetActiveExchangeIds()
        {
            return _exchangeIds
                .Select(p => p.ValueString.Trim().ToLowerInvariant())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .ToList();
        }

        private Dictionary<string, decimal> BuildCommissionMap()
        {
            var commissions = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < _exchangeIds.Count; i++)
            {
                string exchangeId = _exchangeIds[i].ValueString.Trim().ToLowerInvariant();
                if (string.IsNullOrWhiteSpace(exchangeId))
                {
                    continue;
                }

                decimal commission = i < _commissionPercents.Count
                    ? _commissionPercents[i].ValueDecimal / 100m
                    : 0.001m;
                commissions[exchangeId] = commission;
            }

            return commissions;
        }

        private void GenerateAndExportSignals()
        {
            var shortlistOptions = new ShortlistOptions
            {
                ShortlistSize = _shortlistSize.ValueInt,
                ScanFundingWindowHours = _scanFundingWindowHours.ValueInt,
                ManualCoins = _pendingScanCoins,
                UseManualCoinsOnly = true
            };

            _shortlist.Clear();
            _shortlist.AddRange(FundingShortlistBuilder.BuildShortlist(_scanMetrics, shortlistOptions));

            if (_shortlist.Count == 0)
            {
                SendLog("⚠️ Shortlist пуст после фильтра funding window — сигналы не сформированы", LogMessageType.System);
                FinishCycle();
                return;
            }

            var filteredMetrics = FundingShortlistBuilder.FilterMetricsToShortlist(_scanMetrics, _shortlist);
            var engineConfig = new SignalEngineConfig
            {
                TradeAmountPerLeg = _tradeAmountPerLeg.ValueDecimal,
                LiquidityThreshold = _liquidityThreshold.ValueDecimal,
                TopN = _topSignalsToExport.ValueInt
            };
            var filterOptions = new SignalFilterOptions
            {
                MinNetProfit = _minNetProfitUsdt.ValueDecimal,
                RequirePositivePnl = _requirePositivePnl.ValueBool,
                FundingTimeFilter = _fundingTimeFilter.ValueString,
                SortByFundingFirst = _sortByFundingFirst.ValueBool
            };

            var exchangeIds = _exchangeIds.Select(p => p.ValueString).Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
            var signals = FundingSignalFilters.BuildFilteredSignals(
                filteredMetrics,
                engineConfig,
                filterOptions,
                exchangeIds);

            signals = signals.Take(_topSignalsToExport.ValueInt).ToList();
            _lastSignals.Clear();
            _lastSignals.AddRange(signals);

            if (signals.Count == 0)
            {
                SendLog("⚠️ После фильтров сигналов нет", LogMessageType.System);
                FinishCycle();
                return;
            }

            string path = _signalsOutputPath.ValueString;
            SignalCsvWriter.WriteFile(path, signals);
            var csvRecords = signals.Select(s => s.ToCsvRecord()).ToList();
            string fingerprint = SignalCsvParser.BuildFingerprint(csvRecords);

            if (fingerprint != _lastExportFingerprint)
            {
                _lastExportFingerprint = fingerprint;
                SendLog($"📤 CSV экспорт: {signals.Count} сигналов → {path}", LogMessageType.System);
                foreach (var sig in signals.Take(3))
                {
                    SendLog(
                        $"  {sig.Symbol} long={sig.LegLongExchange} short={sig.LegShortExchange} pnl={sig.PnlPct:F3}%",
                        LogMessageType.System);
                }
            }

            FinishCycle();
        }

        private void FinishCycle()
        {
            _lastScanUtc = DateTime.UtcNow;
            _state = ShortListScannerState.Cooldown;
            SendLog($"✅ Цикл shortlist-сканера завершён. Следующий скан в :{_scanAtHourMinute.ValueInt:D2} UTC", LogMessageType.System);
        }

        private void ResetToIdle()
        {
            _state = ShortListScannerState.Idle;
        }

        private List<string> ParseFallbackCoins()
        {
            return _fallbackCoinList.ValueString
                .Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(c => c.Trim().ToUpperInvariant())
                .Where(c => !string.IsNullOrEmpty(c))
                .ToList();
        }

        #region UI

        private void CreateServiceTable()
        {
            if (!MainWindow.GetDispatcher.CheckAccess())
            {
                MainWindow.GetDispatcher.Invoke(CreateServiceTable);
                return;
            }

            try
            {
                _host = new WindowsFormsHost();
                _grid = DataGridFactory.GetDataGridView(
                    DataGridViewSelectionMode.FullRowSelect,
                    DataGridViewAutoSizeRowsMode.AllCellsExceptHeaders);
                _host.Child = _grid;
                BuildTableColumns();
                ParamGuiSettings.CreateCustomTab("ShortList Scan").AddChildren(_host);
            }
            catch (Exception ex)
            {
                SendLog($"Ошибка создания таблицы: {ex.Message}", LogMessageType.Error);
            }
        }

        private void BuildTableColumns()
        {
            if (_grid == null)
            {
                return;
            }

            _grid.Columns.Clear();
            foreach (string col in new[]
                     {
                         "Coin", "Spread", "Exchanges", "NextFunding", "CoinGlass", "Status"
                     })
            {
                _grid.Columns.Add(new DataGridViewColumn
                {
                    CellTemplate = new DataGridViewTextBoxCell(),
                    HeaderText = col,
                    AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill
                });
            }
        }

        private void UpdateScanTable()
        {
            if (_grid == null)
            {
                return;
            }

            if (_grid.InvokeRequired)
            {
                _grid.Invoke(UpdateScanTable);
                return;
            }

            try
            {
                _grid.Rows.Clear();

                foreach (var entry in _shortlist)
                {
                    var row = new DataGridViewRow();
                    row.CreateCells(_grid,
                        entry.BaseCoin,
                        entry.SpreadFund.ToString("F6"),
                        entry.ExchangeCount,
                        entry.NearestFundingUtc.ToString("HH:mm:ss"),
                        _lastCoinGlassSource,
                        _state.ToString());
                    row.DefaultCellStyle.BackColor = System.Drawing.Color.LightGreen;
                    _grid.Rows.Add(row);
                }

                foreach (var coin in _pendingScanCoins
                             .Where(c => !_shortlist.Any(s => string.Equals(s.BaseCoin, c, StringComparison.OrdinalIgnoreCase)))
                             .Take(15))
                {
                    var row = new DataGridViewRow();
                    row.CreateCells(_grid, coin, "", "", "", _lastCoinGlassSource, "Pending");
                    _grid.Rows.Add(row);
                }

                var statusRow = new DataGridViewRow();
                statusRow.CreateCells(_grid,
                    "STATUS",
                    $"Signals: {_lastSignals.Count}",
                    $"Metrics: {_scanMetrics.Count}",
                    _lastScanUtc == DateTime.MinValue ? "—" : _lastScanUtc.ToString("HH:mm:ss"),
                    _lastCoinGlassSource,
                    _state.ToString());
                statusRow.DefaultCellStyle.BackColor = System.Drawing.Color.LightBlue;
                _grid.Rows.Add(statusRow);
            }
            catch (Exception ex)
            {
                SendLog($"Ошибка таблицы: {ex.Message}", LogMessageType.Error);
            }
        }

        #endregion

        private void DeleteBot()
        {
            if (_isDisposed)
            {
                return;
            }

            _isDisposed = true;
            Interlocked.Increment(ref _fetchGeneration);
            _scanCts?.Cancel();
            _scanCts?.Dispose();
            _scanCts = null;
            StopPolling();
            DeleteEvent -= DeleteBot;

            lock (_sync)
            {
                _scanMetrics.Clear();
                _shortlist.Clear();
                _lastSignals.Clear();
                _perExchangeShortlist.Clear();
                _pendingScanCoins.Clear();
            }

            if (_host?.Child != null)
            {
                _host.Child = null;
            }

            _grid = null;
            _host = null;
            SendLog("🛑 FundingShortListSignalCarryTradeBot остановлен", LogMessageType.System);
        }

        public override string GetNameStrategyType() => ShortListScannerVersion.BotName;
        public override void ShowIndividualSettingsDialog() { }
        private void SendLog(string msg, LogMessageType t) => SendNewLogMessage(msg, t);
    }

    public static class ShortListScannerVersion
    {
        public const string Version = "1.3.1";
        public const string BotName = "FundingShortListSignalCarryTradeBot";
    }

    public enum ShortListScannerState
    {
        Idle,
        FetchingCoinGlass,
        FetchingFundingRest,
        GeneratingSignals,
        Cooldown
    }
}
