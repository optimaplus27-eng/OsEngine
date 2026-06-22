/**
 * FundingSignalScannerBot v1.0.1
 * Сканер сигналов: батч-сбор funding с Screener → shortlist → пары → CSV.
 * Пишет current.csv для FundingSignalCarryTradeBot (тонкий executor).
 *
 * Гибридная схема (вариант 3):
 *   FundingSignalScannerBot  →  CSV  →  FundingSignalCarryTradeBot
 * Логика сигналов: OsEngine.Robots.Arbitrage.FundingSignals (FundingSignalsService.cs)
 */
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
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
    [Bot("FundingSignalScannerBot")]
    public class FundingSignalScannerBot : BotPanel
    {
        private const int MaxScreeners = 10;
        private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

        private readonly List<BotTabScreener> _screeners = new List<BotTabScreener>();
        private readonly List<StrategyParameterString> _exchangeIds = new List<StrategyParameterString>();
        private readonly List<StrategyParameterDecimal> _commissionPercents = new List<StrategyParameterDecimal>();
        private readonly List<FundingMetricsRow> _scanMetrics = new List<FundingMetricsRow>();
        private readonly List<ShortlistEntry> _shortlist = new List<ShortlistEntry>();
        private readonly List<ArbitrageSignalRecord> _lastSignals = new List<ArbitrageSignalRecord>();
        private readonly object _sync = new object();

        private StrategyParameterInt _screenerCount;
        private StrategyParameterString _regime;
        private StrategyParameterString _signalsOutputPath;
        private StrategyParameterInt _scanIntervalMin;
        private StrategyParameterInt _shortlistSize;
        private StrategyParameterInt _scanBatchSize;
        private StrategyParameterInt _scanBatchDelaySec;
        private StrategyParameterInt _fundingWaitTimeoutSec;
        private StrategyParameterInt _scanFundingWindowHours;
        private StrategyParameterDecimal _tradeAmountPerLeg;
        private StrategyParameterDecimal _liquidityThreshold;
        private StrategyParameterInt _topSignalsToExport;
        private StrategyParameterDecimal _minNetProfitUsdt;
        private StrategyParameterBool _requirePositivePnl;
        private StrategyParameterString _fundingTimeFilter;
        private StrategyParameterBool _sortByFundingFirst;
        private StrategyParameterString _manualCoinList;
        private StrategyParameterBool _useManualCoinsOnly;
        private StrategyParameterString _suffixesToStrip;
        private StrategyParameterInt _apiRequestDelayMs;
        private StrategyParameterBool _enableDebugLogs;

        private System.Threading.Timer _pollTimer;
        private readonly object _pollSync = new object();
        private ScannerBotState _state = ScannerBotState.Idle;
        private DateTime _lastScanUtc = DateTime.MinValue;
        private DateTime _lastApiCallTime = DateTime.MinValue;
        private string _lastExportFingerprint = string.Empty;
        private bool _isDisposed;
        private int _scanBatchIndex;
        private List<string> _pendingScanCoins = new List<string>();
        private DateTime _batchConnectStarted = DateTime.MinValue;
        private DateTime _batchDelayUntilUtc = DateTime.MinValue;

        private DataGridView _grid;
        private WindowsFormsHost _host;

        public FundingSignalScannerBot(string name, StartProgram startProgram) : base(name, startProgram)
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

            SendLog($"✅ FundingSignalScannerBot v{FundingSignalsVersion.Version} инициализирован", LogMessageType.System);
            SendLog($"📁 CSV Output: {_signalsOutputPath.ValueString}", LogMessageType.System);
            SendLog("🔗 Executor: FundingSignalCarryTradeBot (Signals Path = тот же файл)", LogMessageType.System);
        }

        private void InitializeParameters()
        {
            ParamGuiSettings.Title = "Funding Signal Scanner Bot";
            ParamGuiSettings.Height = 900;
            ParamGuiSettings.Width = 800;
            const string tab = "Settings";
            const string scan = "Scan";
            const string filters = "Filters";

            _screenerCount = CreateParameter("Screener Count", 4, 2, MaxScreeners, 1, tab);
            _regime = CreateParameter("Regime", "Off", new[] { "Off", "On" }, tab);
            _signalsOutputPath = CreateParameter(
                "Signals Output Path",
                @"C:\FundingArbitrageSignalsBot\data\signals\current.csv",
                tab);
            _scanIntervalMin = CreateParameter("Scan Interval (min)", 30, 5, 240, 5, scan);
            _shortlistSize = CreateParameter("Shortlist Size", 15, 3, 50, 1, scan);
            _scanBatchSize = CreateParameter("Scan Batch Size", 5, 1, 20, 1, scan);
            _scanBatchDelaySec = CreateParameter("Scan Batch Delay (sec)", 10, 2, 120, 1, scan);
            _fundingWaitTimeoutSec = CreateParameter("Funding Wait Timeout (sec)", 15, 5, 60, 1, scan);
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
            _manualCoinList = CreateParameter("Manual Coin List", "BTC,ETH,SOL", scan);
            _useManualCoinsOnly = CreateParameter("Use Manual Coins Only", false, scan);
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
                        case ScannerBotState.Idle:
                            TryStartScanCycle();
                            break;
                        case ScannerBotState.ScanningBatch:
                            ProcessScanBatch();
                            break;
                        case ScannerBotState.GeneratingSignals:
                            GenerateAndExportSignals();
                            break;
                        case ScannerBotState.Cooldown:
                            if ((DateTime.UtcNow - _lastScanUtc).TotalMinutes >= _scanIntervalMin.ValueInt)
                            {
                                _state = ScannerBotState.Idle;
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

        private void TryStartScanCycle()
        {
            if (_lastScanUtc != DateTime.MinValue &&
                (DateTime.UtcNow - _lastScanUtc).TotalMinutes < _scanIntervalMin.ValueInt)
            {
                return;
            }

            DisconnectAllTabs();
            _scanMetrics.Clear();
            _shortlist.Clear();
            _lastSignals.Clear();

            _pendingScanCoins = CollectAllCoinsFromScreeners();
            if (_pendingScanCoins.Count == 0)
            {
                SendLog("⚠️ Нет монет на Screener-вкладках для сканирования", LogMessageType.System);
                _lastScanUtc = DateTime.UtcNow;
                _state = ScannerBotState.Cooldown;
                return;
            }

            if (_useManualCoinsOnly.ValueBool)
            {
                var manual = ParseManualCoins();
                _pendingScanCoins = _pendingScanCoins
                    .Where(c => manual.Contains(c, StringComparer.OrdinalIgnoreCase))
                    .ToList();
            }

            _scanBatchIndex = 0;
            _state = ScannerBotState.ScanningBatch;
            SendLog($"🔍 Старт сканирования: {_pendingScanCoins.Count} монет, batch={_scanBatchSize.ValueInt}", LogMessageType.System);
            ConnectNextBatch();
        }

        private void ProcessScanBatch()
        {
            if (_batchDelayUntilUtc != DateTime.MinValue)
            {
                if (DateTime.UtcNow < _batchDelayUntilUtc)
                {
                    return;
                }

                _batchDelayUntilUtc = DateTime.MinValue;
                ConnectNextBatch();
                return;
            }

            if (_batchConnectStarted == DateTime.MinValue)
            {
                return;
            }

            double elapsed = (DateTime.UtcNow - _batchConnectStarted).TotalSeconds;
            if (elapsed < _fundingWaitTimeoutSec.ValueInt)
            {
                return;
            }

            CollectMetricsFromConnectedTabs();
            DisconnectAllTabs();

            _scanBatchIndex += _scanBatchSize.ValueInt;
            if (_scanBatchIndex >= _pendingScanCoins.Count)
            {
                SendLog($"✅ Сканирование завершено: {_scanMetrics.Count} строк метрик", LogMessageType.System);
                _state = ScannerBotState.GeneratingSignals;
                return;
            }

            int delaySec = _scanBatchDelaySec.ValueInt;
            if (delaySec > 0)
            {
                _batchDelayUntilUtc = DateTime.UtcNow.AddSeconds(delaySec);
                return;
            }

            ConnectNextBatch();
        }

        private void ConnectNextBatch()
        {
            var batch = _pendingScanCoins
                .Skip(_scanBatchIndex)
                .Take(_scanBatchSize.ValueInt)
                .ToList();

            foreach (string coin in batch)
            {
                for (int i = 0; i < _screeners.Count; i++)
                {
                    ConnectCoinOnScreener(i, coin);
                }
            }

            _batchConnectStarted = DateTime.UtcNow;
            SendLog($"🔌 Batch {_scanBatchIndex / _scanBatchSize.ValueInt + 1}: {string.Join(", ", batch)}", LogMessageType.System);
        }

        private void GenerateAndExportSignals()
        {
            var shortlistOptions = new ShortlistOptions
            {
                ShortlistSize = _shortlistSize.ValueInt,
                ScanFundingWindowHours = _scanFundingWindowHours.ValueInt,
                ManualCoins = ParseManualCoins(),
                UseManualCoinsOnly = _useManualCoinsOnly.ValueBool
            };

            _shortlist.Clear();
            _shortlist.AddRange(FundingShortlistBuilder.BuildShortlist(_scanMetrics, shortlistOptions));

            if (_shortlist.Count == 0)
            {
                SendLog("⚠️ Shortlist пуст — сигналы не сформированы", LogMessageType.System);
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
            DisconnectAllTabs();
            _lastScanUtc = DateTime.UtcNow;
            _state = ScannerBotState.Cooldown;
            _batchConnectStarted = DateTime.MinValue;
            _batchDelayUntilUtc = DateTime.MinValue;
            SendLog($"✅ Цикл сканера завершён. Следующий через {_scanIntervalMin.ValueInt} мин", LogMessageType.System);
        }

        private void ResetToIdle()
        {
            DisconnectAllTabs();
            _state = ScannerBotState.Idle;
            _batchConnectStarted = DateTime.MinValue;
            _batchDelayUntilUtc = DateTime.MinValue;
        }

        private List<string> ParseManualCoins()
        {
            return _manualCoinList.ValueString
                .Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(c => c.Trim().ToUpperInvariant())
                .Where(c => !string.IsNullOrEmpty(c))
                .ToList();
        }

        private List<string> CollectAllCoinsFromScreeners()
        {
            var coins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var screener in _screeners)
            {
                foreach (var tab in screener.Tabs ?? Enumerable.Empty<BotTabSimple>())
                {
                    if (tab?.Connector?.SecurityName == null)
                    {
                        continue;
                    }

                    string baseCoin = CoinNameNormalizer.GetBaseCoinName(
                        tab.Connector.SecurityName,
                        _suffixesToStrip.ValueString);
                    if (!string.IsNullOrEmpty(baseCoin))
                    {
                        coins.Add(baseCoin);
                    }
                }
            }

            return coins.OrderBy(c => c).ToList();
        }

        private void CollectMetricsFromConnectedTabs()
        {
            for (int i = 0; i < _screeners.Count; i++)
            {
                string exchangeId = i < _exchangeIds.Count
                    ? _exchangeIds[i].ValueString.Trim().ToLowerInvariant()
                    : $"exchange{i + 1}";
                decimal commission = i < _commissionPercents.Count
                    ? _commissionPercents[i].ValueDecimal / 100m
                    : 0.001m;

                foreach (var tab in _screeners[i].Tabs ?? Enumerable.Empty<BotTabSimple>())
                {
                    if (tab == null || !tab.EventsIsOn || tab.Connector == null)
                    {
                        continue;
                    }

                    WaitForApiRateLimit();
                    string baseCoin = CoinNameNormalizer.GetBaseCoinName(
                        tab.Connector.SecurityName,
                        _suffixesToStrip.ValueString);

                    if (string.IsNullOrEmpty(baseCoin))
                    {
                        continue;
                    }

                    var funding = tab.Funding;
                    if (funding == null || funding.NextFundingTime.Year <= 1970)
                    {
                        if (_enableDebugLogs.ValueBool)
                        {
                            SendLog($"⚠️ Нет funding для {baseCoin} на {exchangeId}", LogMessageType.System);
                        }

                        continue;
                    }

                    decimal markPrice = tab.PriceBestAsk > 0 ? tab.PriceBestAsk : tab.PriceBestBid;
                    if (markPrice <= 0)
                    {
                        continue;
                    }

                    int intervalMinutes = funding.FundingIntervalHours > 0
                        ? funding.FundingIntervalHours * 60
                        : 480;

                    var row = new FundingMetricsRow
                    {
                        ExchangeId = exchangeId,
                        Symbol = FundingSymbolNormalizer.ToStandardSymbol(baseCoin + "/USDT"),
                        BaseCoin = baseCoin,
                        FundingRate = funding.CurrentValue,
                        MarkPrice = markPrice,
                        Commission = commission,
                        FundingIntervalMinutes = intervalMinutes,
                        NextFundingTime = funding.NextFundingTime.ToUniversalTime()
                    };

                    UpsertMetric(row);
                }
            }
        }

        private void UpsertMetric(FundingMetricsRow row)
        {
            lock (_sync)
            {
                var existing = _scanMetrics.FirstOrDefault(m =>
                    string.Equals(m.ExchangeId, row.ExchangeId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(m.BaseCoin, row.BaseCoin, StringComparison.OrdinalIgnoreCase));

                if (existing != null)
                {
                    _scanMetrics.Remove(existing);
                }

                _scanMetrics.Add(row);
            }
        }

        private void DisconnectAllTabs()
        {
            foreach (var screener in _screeners)
            {
                foreach (var tab in screener.Tabs ?? Enumerable.Empty<BotTabSimple>())
                {
                    if (tab != null && tab.EventsIsOn)
                    {
                        tab.EventsIsOn = false;
                    }
                }
            }
        }

        private void ConnectCoinOnScreener(int screenerIdx, string baseCoin)
        {
            if (screenerIdx < 0 || screenerIdx >= _screeners.Count)
            {
                return;
            }

            foreach (var tab in _screeners[screenerIdx].Tabs ?? Enumerable.Empty<BotTabSimple>())
            {
                if (tab?.Connector == null)
                {
                    continue;
                }

                string tabCoin = CoinNameNormalizer.GetBaseCoinName(
                    tab.Connector.SecurityName,
                    _suffixesToStrip.ValueString);

                if (!string.Equals(tabCoin, baseCoin, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!tab.EventsIsOn)
                {
                    tab.EventsIsOn = true;
                }

                return;
            }
        }

        private void WaitForApiRateLimit()
        {
            var elapsed = DateTime.UtcNow - _lastApiCallTime;
            if (elapsed.TotalMilliseconds < _apiRequestDelayMs.ValueInt)
            {
                Thread.Sleep((int)(_apiRequestDelayMs.ValueInt - elapsed.TotalMilliseconds));
            }

            _lastApiCallTime = DateTime.UtcNow;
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
                ParamGuiSettings.CreateCustomTab("Scan Results").AddChildren(_host);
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
                         "Coin", "Spread", "Exchanges", "NextFunding", "InShortlist", "Status"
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
                var shortlistSet = new HashSet<string>(_shortlist.Select(s => s.BaseCoin), StringComparer.OrdinalIgnoreCase);

                foreach (var entry in _shortlist)
                {
                    var row = new DataGridViewRow();
                    row.CreateCells(_grid,
                        entry.BaseCoin,
                        entry.SpreadFund.ToString("F6"),
                        entry.ExchangeCount,
                        entry.NearestFundingUtc.ToString("HH:mm:ss"),
                        "Yes",
                        _state.ToString());
                    row.DefaultCellStyle.BackColor = System.Drawing.Color.LightGreen;
                    _grid.Rows.Add(row);
                }

                foreach (var metric in _scanMetrics
                             .GroupBy(m => m.BaseCoin)
                             .Select(g => g.Key)
                             .Where(c => !shortlistSet.Contains(c))
                             .Take(20))
                {
                    var row = new DataGridViewRow();
                    row.CreateCells(_grid, metric, "", "", "", "No", _state.ToString());
                    _grid.Rows.Add(row);
                }

                var statusRow = new DataGridViewRow();
                statusRow.CreateCells(_grid,
                    "STATUS",
                    $"Signals: {_lastSignals.Count}",
                    $"Metrics: {_scanMetrics.Count}",
                    _lastScanUtc == DateTime.MinValue ? "—" : _lastScanUtc.ToString("HH:mm:ss"),
                    _regime.ValueString,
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
            StopPolling();
            DeleteEvent -= DeleteBot;
            DisconnectAllTabs();

            lock (_sync)
            {
                _scanMetrics.Clear();
                _shortlist.Clear();
                _lastSignals.Clear();
                _pendingScanCoins.Clear();
            }

            if (_host?.Child != null)
            {
                _host.Child = null;
            }

            _grid = null;
            _host = null;
            SendLog("🛑 FundingSignalScannerBot остановлен", LogMessageType.System);
        }

        public override string GetNameStrategyType() => "FundingSignalScannerBot";
        public override void ShowIndividualSettingsDialog() { }
        private void SendLog(string msg, LogMessageType t) => SendNewLogMessage(msg, t);
    }

    public enum ScannerBotState
    {
        Idle,
        ScanningBatch,
        GeneratingSignals,
        Cooldown
    }
}
