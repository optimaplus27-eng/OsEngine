/**
 * FundingSignalCarryTradeBot v1.2.9 — EXECUTOR (reader only).
 *
 * Читает CSV от FundingShortListSignalCarryTradeBot (production scanner).
 * Не сканирует рынки — только Connect → вход → выход → Disconnect.
 *
 * Пара: FundingShortListSignalCarryTradeBot → current.csv → FundingSignalCarryTradeBot
 *
 * Настройка:
 * 1. Screener Count = число бирж; Exchange Id 1..N = binance, bybit, okx, bitget.
 * 2. На каждом Screener заранее добавить монеты (EventsIsOn = Off; бот отключит лишние при старте).
 * 3. Signals Path = тот же файл, что Signals Output Path у Scanner (default: current.csv)
 * 4. Scanner пишет CSV → бот Connect монет → вход в :45 UTC → выход через N мин после :00 → Disconnect.
 *
 * Торговая логика open/close/PnL — в этом файле (редактируемый production-код).
 * DynamicCarryTradeBot.cs — НЕ эталон; legacy-монолит только для отладки.
 */
using System;
using System.Collections.Generic;
using System.IO;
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

namespace OsEngine.Robots.Arbitrage
{
    [Bot("FundingSignalCarryTradeBot")]
    public class FundingSignalCarryTradeBot : BotPanel
    {
        #region Fields

        private const int MinConnections = 2;
        private const int MaxScreeners = 10;
        private static readonly TimeSpan HandleCandleThrottle = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan MemoryCleanupInterval = TimeSpan.FromMinutes(5);

        private readonly List<BotTabScreener> _screeners = new List<BotTabScreener>();
        private readonly List<StrategyParameterString> _exchangeIds = new List<StrategyParameterString>();
        private readonly List<StrategyParameterString> _symbolExamples = new List<StrategyParameterString>();
        private readonly List<StrategyParameterDecimal> _commissionPercents = new List<StrategyParameterDecimal>();
        private readonly List<Dictionary<string, OsEngine.Entity.Funding>> _fundingCaches = new List<Dictionary<string, OsEngine.Entity.Funding>>();
        private readonly List<Dictionary<string, BotTabSimple>> _tabCaches = new List<Dictionary<string, BotTabSimple>>();
        private readonly List<BotTabSimple> _connectedTabs = new List<BotTabSimple>();
        private readonly List<CarryTradePair> _tradePairs = new List<CarryTradePair>();
        private readonly List<bool> _isReady = new List<bool>();
        private readonly object _sync = new object();

        private StrategyParameterInt _screenerCount;
        private StrategyParameterString _regime;
        private StrategyParameterString _signalsPath;
        private StrategyParameterInt _signalPollIntervalSec;
        private StrategyParameterDecimal _minPnlPercent;
        private StrategyParameterInt _entryAtHourMinute;
        private StrategyParameterInt _exitAfterHourMinutes;
        private StrategyParameterString _volumeType;
        private StrategyParameterDecimal _volume;
        private StrategyParameterDecimal _slippagePct;
        private StrategyParameterBool _usePaperTrading;
        private StrategyParameterDecimal _maxPoses;
        private StrategyParameterInt _apiRequestDelayMs;
        private StrategyParameterString _suffixesToStrip;
        private StrategyParameterBool _enableDebugLogs;

        private readonly HashSet<BotTabSimple> _manuallyDisconnectedTabs = new HashSet<BotTabSimple>();
        private readonly List<PendingCoinConnect> _pendingConnects = new List<PendingCoinConnect>();
        private readonly HashSet<string> _sessionCoinExclusions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private sealed class PendingCoinConnect
        {
            public int ScreenerIdx { get; set; }
            public string BaseCoin { get; set; } = string.Empty;
            public DateTime AddedUtc { get; set; }
        }

        private DataGridView _grid;
        private WindowsFormsHost _host;
        private DataGridView _connectionsGrid;
        private WindowsFormsHost _connectionsHost;
        private bool _suppressConnectionsGridUpdate;
        private DateTime _lastConnectionsTableUpdateUtc = DateTime.MinValue;
        private const int ConnectionsTableLargeThreshold = 200;
        private static readonly TimeSpan ConnectionsTableFastRefreshInterval = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan ConnectionsTableSlowRefreshInterval = TimeSpan.FromSeconds(60);
        private const string ConnectColumnName = "Connect";
        private bool _signalMonitoringActive;
        private System.Threading.Timer _pollTimer;
        private FileSystemWatcher _signalWatcher;
        private readonly object _pollSync = new object();
        private DateTime _lastWatcherSignalUtc = DateTime.MinValue;
        private static readonly TimeSpan WatcherDebounce = TimeSpan.FromMilliseconds(500);
        private SignalBotState _state = SignalBotState.Idle;
        private string _lastSignalFingerprint = string.Empty;
        private string _activeSignalCreatedAt = string.Empty;
        private DateTime _lastHandleCandleCall = DateTime.MinValue;
        private DateTime _lastMemoryCleanup = DateTime.MinValue;
        private DateTime _lastCacheUpdate = DateTime.MinValue;
        private DateTime _lastApiCallTime = DateTime.MinValue;
        private DateTime _positionOpenTime = DateTime.MinValue;
        private bool _positionsOpened;
        private bool _positionsClosed;
        private bool _isDisposed;
        private System.Threading.Timer _startupEnforceTimer;
        private int _startupEnforceTicks;
        private int _apiCallCount;
        private DateTime _apiCallCountResetTime = DateTime.MinValue;
        private int _totalTrades;
        private int _successfulTrades;
        private readonly string _statsFilePath;

        #endregion

        #region Constructor

        public FundingSignalCarryTradeBot(string name, StartProgram startProgram) : base(name, startProgram)
        {
            if (startProgram is StartProgram.IsOsOptimizer or StartProgram.IsTester)
            {
                return;
            }

            _statsFilePath = $@"Engine\{name}_Stats.txt";
            InitializeParameters();

            int count = _screenerCount.ValueInt;
            for (int i = 0; i < count; i++)
            {
                TabCreate(BotTabType.Screener);
                _screeners.Add(TabsScreener[i]);
            }

            for (int i = 0; i < count; i++)
            {
                _fundingCaches.Add(new Dictionary<string, OsEngine.Entity.Funding>());
                _tabCaches.Add(new Dictionary<string, BotTabSimple>());
                _isReady.Add(false);
                _exchangeIds.Add(CreateParameter($"Exchange Id {i + 1}", DefaultExchangeId(i), "Exchange Mapping"));
                _symbolExamples.Add(CreateParameter(
                    $"Symbol Example Ex {i + 1}",
                    DefaultSymbolExample(i),
                    "Exchange Mapping"));
                _commissionPercents.Add(CreateParameter($"Commission Ex{i + 1}%", 0.1m, 0m, 1m, 0.01m, "Commissions"));
            }

            CreateServiceTable();
            CreateConnectionsTable();
            LoadStats();
            SubscribeCandleEvents(count);
            SubscribeScreenerTabEvents(count);
            StartStartupConnectionEnforcement();
            ParametrsChangeByUser += OnParametersChangedByUser;
            ApplyRegimeMonitoring();

            DeleteEvent += DeleteBot;

            SendLog($"✅ {FundingSignalBotVersion.BotName} v{FundingSignalBotVersion.Version} инициализирован", LogMessageType.System);
            SendLog($"📁 Signals Path: {_signalsPath.ValueString}", LogMessageType.System);
            SendLog("🔌 Старт: все монеты Disconnect — Connect только по сигналу из CSV", LogMessageType.System);
            SendLog($"⏱️ Вход в :{_entryAtHourMinute.ValueInt:D2} UTC, выход через {_exitAfterHourMinutes.ValueInt} мин после часа", LogMessageType.System);
        }

        #endregion

        #region Parameters

        private void InitializeParameters()
        {
            ParamGuiSettings.Title = "Funding Signal Carry Trade Bot";
            ParamGuiSettings.Height = 950;
            ParamGuiSettings.Width = 800;
            const string tab = "Settings";

            _screenerCount = CreateParameter("Screener Count", 4, 2, MaxScreeners, 1, tab);
            _regime = CreateParameter("Regime", "Off", new[] { "Off", "On" }, tab);
            _signalsPath = CreateParameter("Signals Path", @"C:\FundingArbitrageSignalsBot\data\signals\current.csv", tab);
            _signalPollIntervalSec = CreateParameter("Signal Poll Interval (sec)", 10, 5, 120, 5, tab);
            _minPnlPercent = CreateParameter("Min PNL % (after fees)", 0.02m, 0.01m, 5m, 0.01m, tab);
            _entryAtHourMinute = CreateParameter("Entry At Hour Minute", 45, 0, 59, 1, tab);
            _exitAfterHourMinutes = CreateParameter("Exit After Hour (min)", 10, 10, 15, 1, tab);
            _volumeType = CreateParameter("Volume Type", "Contract currency", new[] { "Contracts", "Contract currency", "Deposit percent" }, tab);
            _volume = CreateParameter("Volume", 100m, 0.0001m, 1000000m, 0.0001m, tab);
            _slippagePct = CreateParameter("Slippage %", 0.05m, 0.01m, 1m, 0.01m, tab);
            _usePaperTrading = CreateParameter("Paper Trading", true, tab);
            _maxPoses = CreateParameter("Max Portfolio Exposure %", 70m, 1m, 100m, 0.1m, tab);
            _apiRequestDelayMs = CreateParameter("API Request Delay (ms)", 500, 100, 5000, 100, "Advanced");
            _suffixesToStrip = CreateParameter("Suffixes to Strip", ".P, -USDT-SWAP, USDT, /USDT", tab);
            _enableDebugLogs = CreateParameter("Enable Debug Logs", false, tab);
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

        private static string DefaultSymbolExample(int index)
        {
            return index switch
            {
                0 => "BTCUSDT",
                1 => "BTCUSDT",
                2 => "BTC-USDT-SWAP",
                3 => "BTCUSDT",
                _ => "BTCUSDT"
            };
        }

        private void OnParametersChangedByUser()
        {
            ApplyRegimeMonitoring();
        }

        private void ApplyRegimeMonitoring()
        {
            if (_isDisposed)
            {
                return;
            }

            bool shouldRun = _regime.ValueString == "On";
            if (shouldRun == _signalMonitoringActive)
            {
                return;
            }

            if (shouldRun)
            {
                StartSignalMonitoring();
                SendLog("▶️ Regime On — мониторинг CSV запущен", LogMessageType.System);
            }
            else
            {
                StopSignalMonitoring();
                ReleaseMonitoringResources();
                SendLog("⏸️ Regime Off — мониторинг CSV остановлен", LogMessageType.System);
            }

            _signalMonitoringActive = shouldRun;
        }

        private void ReleaseMonitoringResources()
        {
            DisconnectAllCoins();

            lock (_sync)
            {
                if (!_positionsOpened)
                {
                    _tradePairs.Clear();
                    ClearFundingCaches();
                    _state = SignalBotState.Idle;
                }

                _pendingConnects.Clear();
                _manuallyDisconnectedTabs.Clear();
                TrimTabCaches();
            }

            _positionOpenTime = DateTime.MinValue;
        }

        private void TrimTabCaches()
        {
            var activeCoins = new HashSet<string>(_tradePairs.Select(p => p.SecurityName), StringComparer.OrdinalIgnoreCase);
            if (activeCoins.Count == 0)
            {
                for (int i = 0; i < _tabCaches.Count; i++)
                {
                    _tabCaches[i].Clear();
                }

                return;
            }

            for (int i = 0; i < _tabCaches.Count; i++)
            {
                foreach (string key in _tabCaches[i].Keys.ToList())
                {
                    if (!activeCoins.Contains(key))
                    {
                        _tabCaches[i].Remove(key);
                    }
                }
            }
        }

        #endregion

        #region Signal Monitoring

        private void StartSignalMonitoring()
        {
            StopSignalMonitoring();

            string path = _signalsPath.ValueString;
            string dir = Path.GetDirectoryName(path);

            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                _signalWatcher = new FileSystemWatcher(dir)
                {
                    Filter = Path.GetFileName(path),
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName
                };
                _signalWatcher.Changed += SignalWatcher_OnChanged;
                _signalWatcher.Created += SignalWatcher_OnChanged;
                _signalWatcher.EnableRaisingEvents = true;
            }

            _pollTimer = new System.Threading.Timer(_ => OnPollTick(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(_signalPollIntervalSec.ValueInt));

            DisconnectAllCoins();
            _state = SignalBotState.Idle;
        }

        private void SignalWatcher_OnChanged(object sender, FileSystemEventArgs e)
        {
            if (_isDisposed)
            {
                return;
            }

            _lastWatcherSignalUtc = DateTime.UtcNow;
        }

        private void StopSignalMonitoring()
        {
            if (_pollTimer != null)
            {
                _pollTimer.Change(System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite);
                _pollTimer.Dispose();
                _pollTimer = null;
            }

            if (_signalWatcher != null)
            {
                _signalWatcher.EnableRaisingEvents = false;
                _signalWatcher.Changed -= SignalWatcher_OnChanged;
                _signalWatcher.Created -= SignalWatcher_OnChanged;
                _signalWatcher.Dispose();
                _signalWatcher = null;
            }
        }

        private void OnPollTick()
        {
            if (_isDisposed || _regime.ValueString != "On")
            {
                return;
            }

            if (_lastWatcherSignalUtc != DateTime.MinValue &&
                (DateTime.UtcNow - _lastWatcherSignalUtc) < WatcherDebounce)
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
                    EnforceSelectiveConnection();
                    RetryPendingConnects();
                    UpdateConnectionsTableIfDue();
                    ProcessSignalFile();
                    CheckFundingCycle();
                    TrimFundingCaches();
                }
                catch (Exception ex)
                {
                    SendLog($"⚠️ Ошибка poll tick: {ex.Message}", LogMessageType.Error);
                }
            }
        }

        private void ProcessSignalFile()
        {
            if (_state != SignalBotState.Idle && _state != SignalBotState.Cooldown)
            {
                return;
            }

            if (_positionsOpened)
            {
                return;
            }

            var records = SignalCsvParser.ParseFile(_signalsPath.ValueString);
            if (records.Count == 0)
            {
                return;
            }

            string fingerprint = SignalCsvParser.BuildFingerprint(records);
            if (string.IsNullOrEmpty(fingerprint) || fingerprint == _lastSignalFingerprint)
            {
                return;
            }

            LoadPairsFromSignals(records);
            if (_tradePairs.Count == 0)
            {
                SendLog("⚠️ CSV получен, но валидные пары не созданы", LogMessageType.System);
                return;
            }

            _lastSignalFingerprint = fingerprint;
            _activeSignalCreatedAt = records.FirstOrDefault()?.CreatedAt?.ToUniversalTime().ToString("O") ?? DateTime.UtcNow.ToString("O");
            _manuallyDisconnectedTabs.Clear();
            _pendingConnects.Clear();
            _state = SignalBotState.SignalLoaded;

            ConnectCoinsForCurrentPairs();
            UpdateReadyStatus();
            _state = SignalBotState.WaitingFunding;

            SendLog($"📥 Загружено {_tradePairs.Count} пар из CSV (created_at={_activeSignalCreatedAt})", LogMessageType.System);
            UpdatePairsTable();
            UpdateConnectionsTable(force: true);
        }

        private void LoadPairsFromSignals(IReadOnlyList<SignalCsvRecord> records)
        {
            _tradePairs.Clear();
            var exchangeIds = _exchangeIds.Select(p => p.ValueString).ToList();
            var tabNames = _screeners.Select(s => s.TabName).ToList();

            foreach (var record in records)
            {
                int longIdx = ExchangeIndexResolver.Resolve(record.LegLongExchange, exchangeIds, tabNames);
                int shortIdx = ExchangeIndexResolver.Resolve(record.LegShortExchange, exchangeIds, tabNames);

                if (longIdx < 0 || shortIdx < 0)
                {
                    SendLog($"⚠️ Биржа не смаплена: {record.Symbol} long={record.LegLongExchange} short={record.LegShortExchange}", LogMessageType.System);
                    continue;
                }

                if (longIdx == shortIdx)
                {
                    SendLog($"⚠️ Long и Short на одной бирже: {record.Symbol}", LogMessageType.System);
                    continue;
                }

                string coin = CoinNameNormalizer.GetBaseCoinFromSignalSymbol(record.Symbol, _suffixesToStrip.ValueString);
                DateTime nextLong = record.NextFundingLongTime ?? DateTime.UtcNow.AddHours(8);
                DateTime nextShort = record.NextFundingShortTime ?? nextLong;

                var pair = new CarryTradePair
                {
                    SecurityName = coin,
                    LongExIdx = longIdx,
                    ShortExIdx = shortIdx,
                    LongExName = _screeners[longIdx].TabName,
                    ShortExName = _screeners[shortIdx].TabName,
                    FundingLong = record.FundingRateLong,
                    FundingShort = record.FundingRateShort,
                    NextFundingTimeLong = nextLong,
                    NextFundingTimeShort = nextShort,
                    EstimatedPnl = record.PnlPct,
                    IsActive = true,
                    HasOpenPosition = false,
                    UniqueComment = $"{coin}_{record.CreatedAt?.ToUniversalTime():yyyyMMdd_HHmmss}"
                };

                _tradePairs.Add(pair);
                SeedFundingCacheFromPair(pair);
            }
        }

        private void SeedFundingCacheFromPair(CarryTradePair pair)
        {
            if (!_fundingCaches[pair.LongExIdx].ContainsKey(pair.SecurityName))
            {
                _fundingCaches[pair.LongExIdx][pair.SecurityName] = new OsEngine.Entity.Funding
                {
                    SecurityNameCode = pair.SecurityName,
                    CurrentValue = pair.FundingLong,
                    NextFundingTime = pair.NextFundingTimeLong,
                    TimeUpdate = DateTime.UtcNow
                };
            }

            if (!_fundingCaches[pair.ShortExIdx].ContainsKey(pair.SecurityName))
            {
                _fundingCaches[pair.ShortExIdx][pair.SecurityName] = new OsEngine.Entity.Funding
                {
                    SecurityNameCode = pair.SecurityName,
                    CurrentValue = pair.FundingShort,
                    NextFundingTime = pair.NextFundingTimeShort,
                    TimeUpdate = DateTime.UtcNow
                };
            }
        }

        #endregion

        #region Connect / Disconnect

        private void DisconnectAllCoins()
        {
            _connectedTabs.Clear();

            foreach (var screener in _screeners)
            {
                foreach (var tab in SnapshotScreenerTabs(screener))
                {
                    if (tab != null && tab.EventsIsOn)
                    {
                        tab.EventsIsOn = false;
                    }
                }
            }

            for (int i = 0; i < _tabCaches.Count; i++)
            {
                _tabCaches[i].Clear();
            }

            SendLog("🔌 Все монеты переведены в Disconnect (EventsIsOn=false)", LogMessageType.System);
            UpdateConnectionsTable(force: true);
        }

        private void EnforceSelectiveConnection()
        {
            var allowed = GetAllowedSignalTabs();

            foreach (var screener in _screeners)
            {
                foreach (var tab in SnapshotScreenerTabs(screener))
                {
                    if (tab == null)
                    {
                        continue;
                    }

                    bool shouldConnect = allowed.Contains(tab) && !_manuallyDisconnectedTabs.Contains(tab);
                    if (tab.EventsIsOn != shouldConnect)
                    {
                        tab.EventsIsOn = shouldConnect;
                    }
                }
            }

            _connectedTabs.Clear();
            foreach (var tab in allowed)
            {
                if (tab != null && tab.EventsIsOn && !_connectedTabs.Contains(tab))
                {
                    _connectedTabs.Add(tab);
                }
            }
        }

        private HashSet<BotTabSimple> GetAllowedSignalTabs()
        {
            var allowed = new HashSet<BotTabSimple>();

            if (_tradePairs.Count == 0)
            {
                return allowed;
            }

            if (_state == SignalBotState.Idle || _state == SignalBotState.Cooldown)
            {
                return allowed;
            }

            foreach (var pair in _tradePairs.Where(p => p.IsActive))
            {
                BotTabSimple longTab = FindTabForCoin(pair.LongExIdx, pair.SecurityName);
                BotTabSimple shortTab = FindTabForCoin(pair.ShortExIdx, pair.SecurityName);

                if (longTab != null)
                {
                    allowed.Add(longTab);
                }

                if (shortTab != null)
                {
                    allowed.Add(shortTab);
                }
            }

            return allowed;
        }

        private string GetExchangeId(int screenerIdx)
        {
            return screenerIdx >= 0 && screenerIdx < _exchangeIds.Count
                ? _exchangeIds[screenerIdx].ValueString.Trim().ToLowerInvariant()
                : string.Empty;
        }

        private string BuildSessionExclusionKey(int screenerIdx, string baseCoin)
        {
            return SessionCoinExclusionKey.Build(GetExchangeId(screenerIdx), baseCoin);
        }

        private bool IsSessionCoinExcluded(int screenerIdx, string baseCoin)
        {
            string key = BuildSessionExclusionKey(screenerIdx, baseCoin);
            return !string.IsNullOrEmpty(key) && _sessionCoinExclusions.Contains(key);
        }

        private void AddSessionCoinExclusion(int screenerIdx, string baseCoin, string reason)
        {
            string key = BuildSessionExclusionKey(screenerIdx, baseCoin);
            if (string.IsNullOrEmpty(key) || !_sessionCoinExclusions.Add(key))
            {
                return;
            }

            string exchangeId = GetExchangeId(screenerIdx);
            SendLog(
                $"⏭️ {baseCoin} на {exchangeId}: добавлена в список исключений до перезапуска OsEngine ({reason})",
                LogMessageType.System);
        }

        private void ClearSessionCoinExclusions()
        {
            _sessionCoinExclusions.Clear();
        }

        private void EnsureScreenerTabsLoaded(int screenerIdx)
        {
            if (screenerIdx < 0 || screenerIdx >= _screeners.Count)
            {
                return;
            }

            _screeners[screenerIdx].TryLoadTabs();
        }

        private List<BotTabSimple> SnapshotScreenerTabs(BotTabScreener screener)
        {
            if (screener?.Tabs == null)
            {
                return new List<BotTabSimple>();
            }

            try
            {
                return screener.Tabs.ToList();
            }
            catch (InvalidOperationException)
            {
                return new List<BotTabSimple>();
            }
        }

        private List<BotTabSimple> SnapshotScreenerTabs(int screenerIdx)
        {
            if (screenerIdx < 0 || screenerIdx >= _screeners.Count)
            {
                return new List<BotTabSimple>();
            }

            return SnapshotScreenerTabs(_screeners[screenerIdx]);
        }

        private void QueuePendingConnect(int screenerIdx, string baseCoin)
        {
            if (IsSessionCoinExcluded(screenerIdx, baseCoin))
            {
                return;
            }

            if (_pendingConnects.Any(p => p.ScreenerIdx == screenerIdx &&
                                          string.Equals(p.BaseCoin, baseCoin, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            _pendingConnects.Add(new PendingCoinConnect
            {
                ScreenerIdx = screenerIdx,
                BaseCoin = baseCoin,
                AddedUtc = DateTime.UtcNow
            });
        }

        private void RetryPendingConnects()
        {
            if (_pendingConnects.Count == 0)
            {
                return;
            }

            for (int i = _pendingConnects.Count - 1; i >= 0; i--)
            {
                PendingCoinConnect pending = _pendingConnects[i];
                if ((DateTime.UtcNow - pending.AddedUtc).TotalMinutes > 10)
                {
                    AddSessionCoinExclusion(pending.ScreenerIdx, pending.BaseCoin, "таймаут ожидания Screener");
                    _pendingConnects.RemoveAt(i);
                    continue;
                }

                if (IsSessionCoinExcluded(pending.ScreenerIdx, pending.BaseCoin))
                {
                    _pendingConnects.RemoveAt(i);
                    continue;
                }

                if (TryConnectCoinOnScreener(pending.ScreenerIdx, pending.BaseCoin))
                {
                    _pendingConnects.RemoveAt(i);
                }
            }
        }

        private BotTabSimple FindTabForCoin(int screenerIdx, string baseCoin)
        {
            if (screenerIdx < 0 || screenerIdx >= _screeners.Count)
            {
                return null;
            }

            EnsureScreenerTabsLoaded(screenerIdx);

            string exchangeId = GetExchangeId(screenerIdx);
            string symbolExample = screenerIdx < _symbolExamples.Count
                ? _symbolExamples[screenerIdx].ValueString
                : string.Empty;

            foreach (var tab in SnapshotScreenerTabs(screenerIdx))
            {
                if (tab?.Connector == null)
                {
                    continue;
                }

                if (ExchangeSymbolTemplate.SecurityMatchesCoin(
                        tab.Connector.SecurityName,
                        baseCoin,
                        exchangeId,
                        symbolExample,
                        _suffixesToStrip.ValueString))
                {
                    return tab;
                }
            }

            return null;
        }

        private void StartStartupConnectionEnforcement()
        {
            StopStartupConnectionEnforcement();
            _startupEnforceTicks = 0;

            MainWindow.GetDispatcher.BeginInvoke(() =>
            {
                if (_isDisposed)
                {
                    return;
                }

                DisconnectAllCoins();
                EnforceSelectiveConnection();
                UpdateConnectionsTable(force: true);
            });

            _startupEnforceTimer = new System.Threading.Timer(_ =>
            {
                if (_isDisposed)
                {
                    return;
                }

                _startupEnforceTicks++;
                MainWindow.GetDispatcher.BeginInvoke(() =>
                {
                    if (_isDisposed)
                    {
                        return;
                    }

                    EnforceSelectiveConnection();
                    UpdateConnectionsTable(force: true);
                });

                if (_startupEnforceTicks >= 20)
                {
                    StopStartupConnectionEnforcement();
                }
            }, null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3));
        }

        private void StopStartupConnectionEnforcement()
        {
            if (_startupEnforceTimer == null)
            {
                return;
            }

            _startupEnforceTimer.Change(Timeout.Infinite, Timeout.Infinite);
            _startupEnforceTimer.Dispose();
            _startupEnforceTimer = null;
        }

        private void SubscribeScreenerTabEvents(int count)
        {
            for (int i = 0; i < count && i < _screeners.Count; i++)
            {
                _screeners[i].NewTabCreateEvent += OnScreenerNewTabCreated;
            }
        }

        private void UnsubscribeScreenerTabEvents()
        {
            foreach (var screener in _screeners)
            {
                screener.NewTabCreateEvent -= OnScreenerNewTabCreated;
            }
        }

        private void OnScreenerNewTabCreated(BotTabSimple tab)
        {
            if (_isDisposed || tab == null)
            {
                return;
            }

            var allowed = GetAllowedSignalTabs();
            tab.EventsIsOn = allowed.Contains(tab) && !_manuallyDisconnectedTabs.Contains(tab);
            UpdateConnectionsTable(force: true);
        }

        private void ConnectCoinsForCurrentPairs()
        {
            _connectedTabs.Clear();

            foreach (var pair in _tradePairs)
            {
                ConnectCoinOnScreener(pair.LongExIdx, pair.SecurityName);
                ConnectCoinOnScreener(pair.ShortExIdx, pair.SecurityName);
            }

            RebuildTabCaches();
            EnforceSelectiveConnection();
            SendLog($"🔌 Connect выполнен для {_connectedTabs.Count} табов", LogMessageType.System);
            UpdateConnectionsTable(force: true);
        }

        private void DisconnectCoinsForCurrentPairs()
        {
            foreach (var tab in _connectedTabs.ToList())
            {
                if (tab != null)
                {
                    tab.EventsIsOn = false;
                }
            }

            _connectedTabs.Clear();

            for (int i = 0; i < _tabCaches.Count; i++)
            {
                _tabCaches[i].Clear();
            }

            SendLog("🔌 Монеты сигнала отключены (Disconnect)", LogMessageType.System);
            UpdateConnectionsTable(force: true);
        }

        private void ConnectCoinOnScreener(int screenerIdx, string baseCoin)
        {
            if (IsSessionCoinExcluded(screenerIdx, baseCoin))
            {
                return;
            }

            if (!TryConnectCoinOnScreener(screenerIdx, baseCoin) && !IsSessionCoinExcluded(screenerIdx, baseCoin))
            {
                QueuePendingConnect(screenerIdx, baseCoin);
            }
        }

        private bool TryConnectCoinOnScreener(int screenerIdx, string baseCoin)
        {
            if (screenerIdx < 0 || screenerIdx >= _screeners.Count)
            {
                return false;
            }

            if (IsSessionCoinExcluded(screenerIdx, baseCoin))
            {
                return false;
            }

            EnsureScreenerTabsLoaded(screenerIdx);

            string exchangeId = GetExchangeId(screenerIdx);
            string symbolExample = screenerIdx < _symbolExamples.Count
                ? _symbolExamples[screenerIdx].ValueString
                : string.Empty;
            var expectedSymbols = ExchangeSymbolTemplate.BuildSymbolCandidates(baseCoin, exchangeId, symbolExample);
            var available = new List<string>();

            foreach (var tab in SnapshotScreenerTabs(screenerIdx))
            {
                if (tab?.Connector == null)
                {
                    continue;
                }

                available.Add(tab.Connector.SecurityName);

                if (!ExchangeSymbolTemplate.SecurityMatchesCoin(
                        tab.Connector.SecurityName,
                        baseCoin,
                        exchangeId,
                        symbolExample,
                        _suffixesToStrip.ValueString))
                {
                    continue;
                }

                if (!tab.EventsIsOn)
                {
                    tab.EventsIsOn = true;
                }

                if (!_connectedTabs.Contains(tab))
                {
                    _connectedTabs.Add(tab);
                }

                SendLog(
                    $"✅ Connect: {baseCoin} на {_screeners[screenerIdx].TabName} ({tab.Connector.SecurityName}), " +
                    $"биржа={exchangeId}, маска={ExchangeSymbolTemplate.GetEffectiveTemplate(exchangeId, symbolExample)}",
                    LogMessageType.System);
                return true;
            }

            string expectedList = expectedSymbols.Count > 0
                ? string.Join(" | ", expectedSymbols.Take(4))
                : ExchangeSymbolTemplate.BuildPrimarySymbol(baseCoin, exchangeId, symbolExample);
            string availableList = available.Count > 0 ? string.Join(", ", available.Take(8)) : "нет вкладок (добавьте инструмент на Screener)";
            SendLog(
                $"❌ Монета {baseCoin} не найдена на Screener {_screeners[screenerIdx].TabName} ({exchangeId}). " +
                $"Ожидалось: {expectedList}. Доступно: {availableList}",
                LogMessageType.Error);

            if (available.Count > 0)
            {
                AddSessionCoinExclusion(screenerIdx, baseCoin, "инструмент отсутствует на Screener");
            }

            return false;
        }

        private void RebuildTabCaches()
        {
            for (int i = 0; i < _tabCaches.Count; i++)
            {
                _tabCaches[i].Clear();
            }

            foreach (var tab in _connectedTabs)
            {
                if (tab?.Connector == null || !tab.EventsIsOn)
                {
                    continue;
                }

                for (int i = 0; i < _screeners.Count; i++)
                {
                    if (!SnapshotScreenerTabs(i).Contains(tab))
                    {
                        continue;
                    }

                    string baseName = CoinNameNormalizer.GetBaseCoinName(tab.Connector.SecurityName, _suffixesToStrip.ValueString);
                    _tabCaches[i][baseName] = tab;
                }
            }
        }

        private void ClearFundingCaches()
        {
            for (int i = 0; i < _fundingCaches.Count; i++)
            {
                _fundingCaches[i].Clear();
            }
        }

        private void TrimFundingCaches()
        {
            if ((DateTime.UtcNow - _lastMemoryCleanup) < MemoryCleanupInterval)
            {
                return;
            }

            _lastMemoryCleanup = DateTime.UtcNow;

            var activeCoins = new HashSet<string>(_tradePairs.Select(p => p.SecurityName), StringComparer.OrdinalIgnoreCase);
            if (activeCoins.Count == 0)
            {
                ClearFundingCaches();
                return;
            }

            for (int i = 0; i < _fundingCaches.Count; i++)
            {
                foreach (string key in _fundingCaches[i].Keys.ToList())
                {
                    if (!activeCoins.Contains(key))
                    {
                        _fundingCaches[i].Remove(key);
                    }
                }
            }

            TrimTabCaches();
        }

        #endregion

        #region Candle Events

        private void SubscribeCandleEvents(int count)
        {
            for (int i = 0; i < count; i++)
            {
                switch (i)
                {
                    case 0: _screeners[i].CandleFinishedEvent += HandleCandle0; break;
                    case 1: _screeners[i].CandleFinishedEvent += HandleCandle1; break;
                    case 2: _screeners[i].CandleFinishedEvent += HandleCandle2; break;
                    case 3: _screeners[i].CandleFinishedEvent += HandleCandle3; break;
                    case 4: _screeners[i].CandleFinishedEvent += HandleCandle4; break;
                    case 5: _screeners[i].CandleFinishedEvent += HandleCandle5; break;
                    case 6: _screeners[i].CandleFinishedEvent += HandleCandle6; break;
                    case 7: _screeners[i].CandleFinishedEvent += HandleCandle7; break;
                    case 8: _screeners[i].CandleFinishedEvent += HandleCandle8; break;
                    case 9: _screeners[i].CandleFinishedEvent += HandleCandle9; break;
                }
            }
        }

        private void HandleCandle0(List<Candle> c, BotTabSimple t) => HandleCandle(c, t, 0);
        private void HandleCandle1(List<Candle> c, BotTabSimple t) => HandleCandle(c, t, 1);
        private void HandleCandle2(List<Candle> c, BotTabSimple t) => HandleCandle(c, t, 2);
        private void HandleCandle3(List<Candle> c, BotTabSimple t) => HandleCandle(c, t, 3);
        private void HandleCandle4(List<Candle> c, BotTabSimple t) => HandleCandle(c, t, 4);
        private void HandleCandle5(List<Candle> c, BotTabSimple t) => HandleCandle(c, t, 5);
        private void HandleCandle6(List<Candle> c, BotTabSimple t) => HandleCandle(c, t, 6);
        private void HandleCandle7(List<Candle> c, BotTabSimple t) => HandleCandle(c, t, 7);
        private void HandleCandle8(List<Candle> c, BotTabSimple t) => HandleCandle(c, t, 8);
        private void HandleCandle9(List<Candle> c, BotTabSimple t) => HandleCandle(c, t, 9);

        private void HandleCandle(List<Candle> candles, BotTabSimple tab, int idx)
        {
            if (_isDisposed || _regime.ValueString == "Off" || candles == null || candles.Count == 0)
            {
                return;
            }

            if ((DateTime.UtcNow - _lastHandleCandleCall) < HandleCandleThrottle)
            {
                return;
            }

            _lastHandleCandleCall = DateTime.UtcNow;
            UpdateReadyStatus();

            if (tab?.Connector != null && tab.EventsIsOn)
            {
                WaitForApiRateLimit();
                string securityName = CoinNameNormalizer.GetBaseCoinName(tab.Connector.SecurityName, _suffixesToStrip.ValueString);
                UpdateFundingFromOsEngine(tab, securityName, idx);
            }

            if ((DateTime.UtcNow - _lastMemoryCleanup) >= MemoryCleanupInterval)
            {
                _lastMemoryCleanup = DateTime.UtcNow;
            }

            if (_lastCacheUpdate == DateTime.MinValue || (DateTime.UtcNow - _lastCacheUpdate).TotalSeconds >= 5)
            {
                UpdatePairsTable();
                _lastCacheUpdate = DateTime.UtcNow;
            }
        }

        #endregion

        #region Funding Cycle

        private void CheckFundingCycle()
        {
            if (_isDisposed || _tradePairs.Count == 0)
            {
                return;
            }

            var now = DateTime.UtcNow;
            bool openedThisTick = false;

            if (!_positionsOpened && (_state == SignalBotState.WaitingFunding || _state == SignalBotState.SignalLoaded))
            {
                UpdateReadyStatus();

                foreach (var pair in _tradePairs)
                {
                    RefreshPairFundingTimes(pair);

                    if (FundingTimingLogic.ShouldOpenEntry(
                            now,
                            _entryAtHourMinute.ValueInt,
                            _positionsOpened))
                    {
                        double mins = FundingTimingLogic.MinutesToNearestFunding(now, pair.NextFundingTimeLong, pair.NextFundingTimeShort);
                        SendLog($"⏰ {now:HH:mm} UTC — вход по расписанию (:{_entryAtHourMinute.ValueInt:D2}), до funding {pair.SecurityName} {mins:F0} мин. Открытие...", LogMessageType.System);

                        if (TryOpenCarryTradePositions())
                        {
                            _positionsOpened = true;
                            _positionOpenTime = now;
                            _state = SignalBotState.PositionsOpen;
                            openedThisTick = true;
                            SendLog($"✅ Позиции открыты в {now:HH:mm:ss} UTC", LogMessageType.System);
                        }
                        else
                        {
                            SendLog("⚠️ Вход не выполнен — повтор на следующем poll", LogMessageType.System);
                        }

                        break;
                    }
                }
            }

            if (!openedThisTick &&
                FundingTimingLogic.ShouldCloseExit(
                    now,
                    _positionOpenTime,
                    _exitAfterHourMinutes.ValueInt,
                    _positionsOpened,
                    _positionsClosed))
            {
                var exitAt = FundingTimingLogic.GetExitDeadlineUtc(_positionOpenTime, _exitAfterHourMinutes.ValueInt);
                SendLog($"🎯 {now:HH:mm} UTC — закрытие позиций (дедлайн {exitAt:HH:mm} UTC)", LogMessageType.System);
                _state = SignalBotState.Closing;
                CloseCarryTradePositions();
                _positionsClosed = true;
                _totalTrades++;

                _positionsOpened = false;
                _positionsClosed = false;
                _positionOpenTime = DateTime.MinValue;
                _tradePairs.Clear();
                ClearFundingCaches();

                _state = SignalBotState.Cooldown;
                DisconnectCoinsForCurrentPairs();
                SaveStats();
                _state = SignalBotState.Idle;

                SendLog("✅ Цикл завершён. Ожидание нового CSV-сигнала", LogMessageType.System);
            }
        }

        private void RefreshPairFundingTimes(CarryTradePair pair)
        {
            if (_fundingCaches[pair.LongExIdx].TryGetValue(pair.SecurityName, out var longFunding) &&
                longFunding.NextFundingTime.Year > 1970)
            {
                pair.NextFundingTimeLong = longFunding.NextFundingTime;
                pair.FundingLong = longFunding.CurrentValue;
            }

            if (_fundingCaches[pair.ShortExIdx].TryGetValue(pair.SecurityName, out var shortFunding) &&
                shortFunding.NextFundingTime.Year > 1970)
            {
                pair.NextFundingTimeShort = shortFunding.NextFundingTime;
                pair.FundingShort = shortFunding.CurrentValue;
            }
        }

        #endregion

        #region Funding Data

        private void UpdateFundingFromOsEngine(BotTabSimple tab, string securityName, int screenerIdx)
        {
            try
            {
                if (!_fundingCaches[screenerIdx].ContainsKey(securityName))
                {
                    _fundingCaches[screenerIdx][securityName] = new OsEngine.Entity.Funding
                    {
                        SecurityNameCode = securityName,
                        TimeUpdate = DateTime.UtcNow
                    };
                }

                var cache = _fundingCaches[screenerIdx][securityName];

                if (tab?.Funding != null &&
                    tab.Funding.NextFundingTime.Year > 1970 &&
                    tab.Funding.FundingIntervalHours > 0)
                {
                    var funding = tab.Funding;
                    cache.CurrentValue = funding.CurrentValue;
                    cache.NextFundingTime = funding.NextFundingTime;
                    cache.FundingIntervalHours = funding.FundingIntervalHours;
                    cache.PreviousValue = funding.PreviousValue;
                    cache.TimeUpdate = DateTime.UtcNow;

                    if (_enableDebugLogs.ValueBool)
                    {
                        SendLog($"💰 {securityName}: funding={funding.CurrentValue:F4}, next={funding.NextFundingTime:HH:mm}", LogMessageType.System);
                    }
                }
            }
            catch (Exception ex)
            {
                SendLog($"⚠️ Funding update error {securityName}: {ex.Message}", LogMessageType.Error);
            }
        }

        #endregion

        #region Trading Logic

        private bool TryOpenCarryTradePositions()
        {
            if (_isDisposed)
            {
                return false;
            }

            lock (_sync)
            {
                UpdateReadyStatus();

                if (!CanTrade)
                {
                    int ready = ReadyCount;
                    SendLog(
                        $"⚠️ Недостаточно подключённых бирж для торговли (ready {ready}/{_screeners.Count}, нужно {MinConnections})",
                        LogMessageType.System);
                    return false;
                }

                RebuildTabCaches();
                var pairsToTrade = new List<CarryTradePair>();

                foreach (var pair in _tradePairs)
                {
                    if (!_isReady[pair.LongExIdx] || !_isReady[pair.ShortExIdx])
                    {
                        if (_enableDebugLogs.ValueBool)
                        {
                            SendLog(
                                $"⚠️ {pair.SecurityName}: биржа не ready (long={_isReady[pair.LongExIdx]}, short={_isReady[pair.ShortExIdx]})",
                                LogMessageType.System);
                        }

                        continue;
                    }

                    if (!_fundingCaches[pair.LongExIdx].ContainsKey(pair.SecurityName))
                    {
                        continue;
                    }

                    var lastUpdate = _fundingCaches[pair.LongExIdx][pair.SecurityName].TimeUpdate;
                    if ((DateTime.UtcNow - lastUpdate).TotalMinutes > 30 && !_usePaperTrading.ValueBool)
                    {
                        SendLog($"⚠️ {pair.SecurityName}: funding устарел (>30 мин)", LogMessageType.System);
                        continue;
                    }

                    var volume = GetVolume(GetTab(pair.LongExIdx, pair.SecurityName));
                    if (volume <= 0)
                    {
                        continue;
                    }

                    var pnl = CalculatePairPnlWithFees(pair, volume);
                    pair.EstimatedPnl = pnl;

                    if (pnl >= _minPnlPercent.ValueDecimal)
                    {
                        pairsToTrade.Add(pair);
                        SendLog($"✅ {pair.SecurityName} PNL {pnl:F3}% — готова", LogMessageType.System);
                    }
                    else
                    {
                        SendLog($"❌ {pair.SecurityName} PNL {pnl:F3}% < {_minPnlPercent.ValueDecimal}%", LogMessageType.System);
                    }
                }

                if (pairsToTrade.Count > 0)
                {
                    ExecuteOpenPositions(pairsToTrade);
                }

                return _tradePairs.Any(p => p.HasOpenPosition);
            }
        }

        private void ExecuteOpenPositions(List<CarryTradePair> pairs)
        {
            decimal slip = _slippagePct.ValueDecimal / 100m;

            foreach (var pair in pairs)
            {
                try
                {
                    var tLong = GetTab(pair.LongExIdx, pair.SecurityName);
                    var tShort = GetTab(pair.ShortExIdx, pair.SecurityName);

                    if (tLong == null || tShort == null)
                    {
                        continue;
                    }

                    decimal volume = GetVolume(tLong);

                    if (IsBalanceFiltered(tLong) || IsBalanceFiltered(tShort))
                    {
                        continue;
                    }

                    pair.EntryPriceLong = tLong.PriceBestAsk;
                    pair.EntryPriceShort = tShort.PriceBestBid;
                    pair.EntryTime = DateTime.UtcNow;

                    if (_usePaperTrading.ValueBool)
                    {
                        pair.HasOpenPosition = true;
                        SendLog($"[PAPER] LONG {pair.SecurityName} @ {pair.LongExName} | SHORT @ {pair.ShortExName}", LogMessageType.Trade);
                    }
                    else
                    {
                        var posLong = tLong.BuyAtLimit(volume, pair.EntryPriceLong * (1m + slip), pair.UniqueComment);
                        var posShort = tShort.SellAtLimit(volume, pair.EntryPriceShort * (1m - slip), pair.UniqueComment);

                        if (posLong != null && posShort != null)
                        {
                            pair.HasOpenPosition = true;
                            pair.PosLong = posLong.Number;
                            pair.PosShort = posShort.Number;
                            SendLog($"EXECUTE: {pair.SecurityName}", LogMessageType.Trade);
                        }
                    }
                }
                catch (Exception ex)
                {
                    SendLog($"Ошибка открытия {pair.SecurityName}: {ex.Message}", LogMessageType.Error);
                }
            }

            UpdatePairsTable();
            SavePairsTable();
        }

        private void CloseCarryTradePositions()
        {
            lock (_sync)
            {
                foreach (var pair in _tradePairs.Where(p => p.HasOpenPosition).ToList())
                {
                    try
                    {
                        if (_usePaperTrading.ValueBool)
                        {
                            pair.HasOpenPosition = false;
                            _successfulTrades++;
                            SendLog($"[PAPER] CLOSED {pair.SecurityName}", LogMessageType.Trade);
                        }
                        else
                        {
                            var tLong = GetTab(pair.LongExIdx, pair.SecurityName);
                            var tShort = GetTab(pair.ShortExIdx, pair.SecurityName);

                            if (tLong == null || tShort == null)
                            {
                                continue;
                            }

                            if (pair.PosLong > 0)
                            {
                                var pos1 = tLong.PositionsAll?.FirstOrDefault(x => x.Number == pair.PosLong);
                                if (pos1 != null)
                                {
                                    tLong.CloseAtMarket(pos1, pos1.OpenVolume, "CarryTradeClose");
                                }
                            }

                            if (pair.PosShort > 0)
                            {
                                var pos2 = tShort.PositionsAll?.FirstOrDefault(x => x.Number == pair.PosShort);
                                if (pos2 != null)
                                {
                                    tShort.CloseAtMarket(pos2, pos2.OpenVolume, "CarryTradeClose");
                                }
                            }

                            pair.HasOpenPosition = false;
                            _successfulTrades++;
                            SendLog($"CLOSED {pair.SecurityName}", LogMessageType.Trade);
                        }
                    }
                    catch (Exception ex)
                    {
                        SendLog($"Ошибка закрытия {pair.SecurityName}: {ex.Message}", LogMessageType.Error);
                    }
                }

                UpdatePairsTable();
                SavePairsTable();
            }
        }

        private decimal CalculatePairPnlWithFees(CarryTradePair pair, decimal volume)
        {
            var tLong = GetTab(pair.LongExIdx, pair.SecurityName);
            var tShort = GetTab(pair.ShortExIdx, pair.SecurityName);

            if (tLong == null || tShort == null)
            {
                return 0m;
            }

            decimal askLong = tLong.PriceBestAsk;
            decimal bidShort = tShort.PriceBestBid;
            decimal bidLong = tLong.PriceBestBid;
            decimal askShort = tShort.PriceBestAsk;

            if (askLong == 0 || bidShort == 0 || bidLong == 0 || askShort == 0)
            {
                return pair.EstimatedPnl;
            }

            decimal commissionLong = _commissionPercents[pair.LongExIdx].ValueDecimal / 100m;
            decimal commissionShort = _commissionPercents[pair.ShortExIdx].ValueDecimal / 100m;

            decimal fundingLong = _fundingCaches[pair.LongExIdx].TryGetValue(pair.SecurityName, out var fl) ? fl.CurrentValue : pair.FundingLong;
            decimal fundingShort = _fundingCaches[pair.ShortExIdx].TryGetValue(pair.SecurityName, out var fs) ? fs.CurrentValue : pair.FundingShort;

            decimal fundingProfit = fundingLong * volume * askLong;

            if (Math.Abs((pair.NextFundingTimeLong - pair.NextFundingTimeShort).TotalHours) < 2.0)
            {
                fundingProfit -= fundingShort * volume * bidShort;
            }

            decimal totalCommissions =
                askLong * volume * commissionLong +
                bidShort * volume * commissionShort +
                bidLong * volume * commissionLong +
                askShort * volume * commissionShort;

            decimal totalTrade = (askLong + bidLong) * volume;
            decimal netProfit = fundingProfit - totalCommissions;

            return totalTrade > 0 ? (netProfit / totalTrade) * 100m : 0m;
        }

        private bool IsBalanceFiltered(BotTabSimple tab)
        {
            if (tab == null || !tab.IsConnected || !tab.IsReadyToTrade)
            {
                return true;
            }

            if (_usePaperTrading.ValueBool || tab.EmulatorIsOn)
            {
                return false;
            }

            try
            {
                var poses = tab.Portfolio.GetPositionOnBoard();
                var usdt = poses?.FirstOrDefault(p => p.SecurityNameCode == "USDT");
                if (usdt == null || usdt.ValueCurrent == 0)
                {
                    return true;
                }

                decimal exposure = 100m * usdt.ValueBlocked / usdt.ValueCurrent;
                return exposure >= _maxPoses.ValueDecimal;
            }
            catch
            {
                return true;
            }
        }

        #endregion

        #region Helpers

        private void WaitForApiRateLimit()
        {
            if ((DateTime.UtcNow - _apiCallCountResetTime).TotalMinutes >= 1)
            {
                _apiCallCount = 0;
                _apiCallCountResetTime = DateTime.UtcNow;
            }

            var elapsed = DateTime.UtcNow - _lastApiCallTime;
            if (elapsed.TotalMilliseconds < _apiRequestDelayMs.ValueInt)
            {
                Thread.Sleep((int)(_apiRequestDelayMs.ValueInt - elapsed.TotalMilliseconds));
            }

            _lastApiCallTime = DateTime.UtcNow;
            _apiCallCount++;
        }

        private void UpdateReadyStatus()
        {
            for (int i = 0; i < _screeners.Count; i++)
            {
                var tab = SnapshotScreenerTabs(i).FirstOrDefault(t => t != null && t.EventsIsOn);
                _isReady[i] = tab != null && tab.IsConnected && tab.IsReadyToTrade && tab.Connector != null;
            }
        }

        private int ReadyCount => _isReady.Count(b => b);
        private bool CanTrade => ReadyCount >= MinConnections;

        private BotTabSimple GetTab(int idx, string coin)
        {
            return _tabCaches[idx].TryGetValue(coin, out var tab) ? tab : null;
        }

        private decimal GetVolume(BotTabSimple tab)
        {
            if (tab == null)
            {
                return 0m;
            }

            return _volumeType.ValueString switch
            {
                "Contracts" => _volume.ValueDecimal,
                "Contract currency" => _volume.ValueDecimal / (tab.PriceBestAsk > 0 ? tab.PriceBestAsk : 1m),
                "Deposit percent" => (tab.Portfolio?.ValueCurrent ?? 0m) * _volume.ValueDecimal / 100m / (tab.PriceBestAsk > 0 ? tab.PriceBestAsk : 1m),
                _ => 0m
            };
        }

        #endregion

        #region Connections UI

        private void CreateConnectionsTable()
        {
            if (!MainWindow.GetDispatcher.CheckAccess())
            {
                MainWindow.GetDispatcher.Invoke(CreateConnectionsTable);
                return;
            }

            try
            {
                _connectionsHost = new WindowsFormsHost();
                _connectionsGrid = DataGridFactory.GetDataGridView(
                    DataGridViewSelectionMode.FullRowSelect,
                    DataGridViewAutoSizeRowsMode.AllCellsExceptHeaders);
                _connectionsHost.Child = _connectionsGrid;
                BuildConnectionsTableColumns();
                _connectionsGrid.CellValueChanged += OnConnectionsCellValueChanged;
                ParamGuiSettings.CreateCustomTab("Coin Connect").AddChildren(_connectionsHost);
                UpdateConnectionsTable(force: true);
            }
            catch (Exception ex)
            {
                SendLog($"Ошибка создания таблицы Connect: {ex.Message}", LogMessageType.Error);
            }
        }

        private void BuildConnectionsTableColumns()
        {
            if (_connectionsGrid == null)
            {
                return;
            }

            _connectionsGrid.Columns.Clear();
            foreach (string col in new[] { "Exchange", "Symbol", "Coin", "Signal", "Connect" })
            {
                if (col == "Connect")
                {
                    _connectionsGrid.Columns.Add(new DataGridViewCheckBoxColumn
                    {
                        Name = ConnectColumnName,
                        HeaderText = col,
                        AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill
                    });
                }
                else
                {
                    _connectionsGrid.Columns.Add(new DataGridViewColumn
                    {
                        CellTemplate = new DataGridViewTextBoxCell(),
                        HeaderText = col,
                        AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill
                    });
                }
            }
        }

        private int CountScreenerTabs()
        {
            int count = 0;
            foreach (var screener in _screeners)
            {
                count += SnapshotScreenerTabs(screener).Count;
            }

            return count;
        }

        private TimeSpan GetConnectionsTableRefreshInterval()
        {
            return CountScreenerTabs() > ConnectionsTableLargeThreshold
                ? ConnectionsTableSlowRefreshInterval
                : ConnectionsTableFastRefreshInterval;
        }

        private void UpdateConnectionsTableIfDue()
        {
            if ((DateTime.UtcNow - _lastConnectionsTableUpdateUtc) < GetConnectionsTableRefreshInterval())
            {
                return;
            }

            UpdateConnectionsTable(force: true);
        }

        private void UpdateConnectionsTable(bool force = false)
        {
            if (_connectionsGrid == null)
            {
                return;
            }

            if (_connectionsGrid.InvokeRequired)
            {
                _connectionsGrid.Invoke(() => UpdateConnectionsTable(force));
                return;
            }

            if (!force &&
                (DateTime.UtcNow - _lastConnectionsTableUpdateUtc) < GetConnectionsTableRefreshInterval())
            {
                return;
            }

            int connectColumnIndex = GetConnectColumnIndex();
            if (connectColumnIndex < 0)
            {
                return;
            }

            if (TryUpdateConnectionsTableIncremental(connectColumnIndex))
            {
                _lastConnectionsTableUpdateUtc = DateTime.UtcNow;
                return;
            }

            RebuildConnectionsTableFull(connectColumnIndex);
        }

        private bool TryUpdateConnectionsTableIncremental(int connectColumnIndex)
        {
            if (_connectionsGrid == null || CountScreenerTabs() <= ConnectionsTableLargeThreshold)
            {
                return false;
            }

            var rowByTab = new Dictionary<BotTabSimple, DataGridViewRow>();
            foreach (DataGridViewRow row in _connectionsGrid.Rows)
            {
                if (row.Tag is BotTabSimple tab)
                {
                    rowByTab[tab] = row;
                }
            }

            if (rowByTab.Count == 0)
            {
                return false;
            }

            var signalCoins = new HashSet<string>(
                _tradePairs.Where(p => p.IsActive).Select(p => p.SecurityName),
                StringComparer.OrdinalIgnoreCase);
            var allowed = GetAllowedSignalTabs();
            var seenTabs = new HashSet<BotTabSimple>();

            _connectionsGrid.CellValueChanged -= OnConnectionsCellValueChanged;

            try
            {
                _suppressConnectionsGridUpdate = true;
                _connectionsGrid.SuspendLayout();

                for (int i = 0; i < _screeners.Count; i++)
                {
                    string exchangeName = _screeners[i].TabName;
                    foreach (var tab in SnapshotScreenerTabs(i))
                    {
                        if (tab?.Connector == null)
                        {
                            continue;
                        }

                        seenTabs.Add(tab);
                        string coin = CoinNameNormalizer.GetBaseCoinName(
                            tab.Connector.SecurityName,
                            _suffixesToStrip.ValueString);
                        bool inSignal = signalCoins.Contains(coin) && allowed.Contains(tab);

                        if (rowByTab.TryGetValue(tab, out DataGridViewRow row))
                        {
                            ApplyConnectionsRowValues(
                                row,
                                connectColumnIndex,
                                exchangeName,
                                tab.Connector.SecurityName,
                                coin,
                                inSignal,
                                tab.EventsIsOn);
                        }
                        else
                        {
                            AddConnectionsTableRow(
                                connectColumnIndex,
                                exchangeName,
                                tab,
                                coin,
                                inSignal);
                        }
                    }
                }

                for (int rowIndex = _connectionsGrid.Rows.Count - 1; rowIndex >= 0; rowIndex--)
                {
                    DataGridViewRow row = _connectionsGrid.Rows[rowIndex];
                    if (row.Tag is BotTabSimple tab && !seenTabs.Contains(tab))
                    {
                        _connectionsGrid.Rows.RemoveAt(rowIndex);
                    }
                }

                return true;
            }
            catch (Exception ex)
            {
                SendLog($"Ошибка инкрементального обновления Connect: {ex.Message}", LogMessageType.Error);
                return false;
            }
            finally
            {
                _connectionsGrid.ResumeLayout();
                _suppressConnectionsGridUpdate = false;
                _connectionsGrid.CellValueChanged += OnConnectionsCellValueChanged;
            }
        }

        private void RebuildConnectionsTableFull(int connectColumnIndex)
        {
            if (_connectionsGrid == null)
            {
                return;
            }

            _connectionsGrid.CellValueChanged -= OnConnectionsCellValueChanged;

            try
            {
                _suppressConnectionsGridUpdate = true;
                _connectionsGrid.SuspendLayout();
                _connectionsGrid.Rows.Clear();

                var signalCoins = new HashSet<string>(
                    _tradePairs.Where(p => p.IsActive).Select(p => p.SecurityName),
                    StringComparer.OrdinalIgnoreCase);
                var allowed = GetAllowedSignalTabs();

                for (int i = 0; i < _screeners.Count; i++)
                {
                    foreach (var tab in SnapshotScreenerTabs(i))
                    {
                        if (tab?.Connector == null)
                        {
                            continue;
                        }

                        string coin = CoinNameNormalizer.GetBaseCoinName(
                            tab.Connector.SecurityName,
                            _suffixesToStrip.ValueString);
                        bool inSignal = signalCoins.Contains(coin) && allowed.Contains(tab);

                        AddConnectionsTableRow(
                            connectColumnIndex,
                            _screeners[i].TabName,
                            tab,
                            coin,
                            inSignal);
                    }
                }

                _lastConnectionsTableUpdateUtc = DateTime.UtcNow;
            }
            catch (Exception ex)
            {
                SendLog($"Ошибка таблицы Connect: {ex.Message}", LogMessageType.Error);
            }
            finally
            {
                _connectionsGrid.ResumeLayout();
                _suppressConnectionsGridUpdate = false;
                _connectionsGrid.CellValueChanged += OnConnectionsCellValueChanged;
            }
        }

        private void AddConnectionsTableRow(
            int connectColumnIndex,
            string exchangeName,
            BotTabSimple tab,
            string coin,
            bool inSignal)
        {
            int rowIndex = _connectionsGrid.Rows.Add(
                exchangeName,
                tab.Connector.SecurityName,
                coin,
                inSignal ? "CSV" : "",
                tab.EventsIsOn);

            DataGridViewRow row = _connectionsGrid.Rows[rowIndex];
            row.Tag = tab;
            if (connectColumnIndex < row.Cells.Count)
            {
                row.Cells[connectColumnIndex].ReadOnly = _positionsOpened;
            }
        }

        private void ApplyConnectionsRowValues(
            DataGridViewRow row,
            int connectColumnIndex,
            string exchangeName,
            string symbol,
            string coin,
            bool inSignal,
            bool eventsIsOn)
        {
            SetConnectionsCellIfChanged(row, 0, exchangeName);
            SetConnectionsCellIfChanged(row, 1, symbol);
            SetConnectionsCellIfChanged(row, 2, coin);
            SetConnectionsCellIfChanged(row, 3, inSignal ? "CSV" : "");

            if (connectColumnIndex >= 0 && connectColumnIndex < row.Cells.Count)
            {
                DataGridViewCell connectCell = row.Cells[connectColumnIndex];
                if (!Equals(connectCell.Value, eventsIsOn))
                {
                    connectCell.Value = eventsIsOn;
                }

                connectCell.ReadOnly = _positionsOpened;
            }
        }

        private static void SetConnectionsCellIfChanged(DataGridViewRow row, int columnIndex, object value)
        {
            if (columnIndex < 0 || columnIndex >= row.Cells.Count)
            {
                return;
            }

            DataGridViewCell cell = row.Cells[columnIndex];
            if (!Equals(cell.Value, value))
            {
                cell.Value = value;
            }
        }

        private int GetConnectColumnIndex()
        {
            if (_connectionsGrid == null)
            {
                return -1;
            }

            DataGridViewColumn column = _connectionsGrid.Columns[ConnectColumnName];
            return column?.Index ?? -1;
        }

        private void OnConnectionsCellValueChanged(object sender, DataGridViewCellEventArgs e)
        {
            if (_suppressConnectionsGridUpdate || _connectionsGrid == null || e.RowIndex < 0 || e.ColumnIndex < 0)
            {
                return;
            }

            int connectColumnIndex = GetConnectColumnIndex();
            if (connectColumnIndex < 0 || e.ColumnIndex != connectColumnIndex)
            {
                return;
            }

            if (e.RowIndex >= _connectionsGrid.Rows.Count)
            {
                return;
            }

            DataGridViewRow row = _connectionsGrid.Rows[e.RowIndex];
            if (!(row.Tag is BotTabSimple tab))
            {
                return;
            }

            if (connectColumnIndex >= row.Cells.Count)
            {
                return;
            }

            bool connect = row.Cells[connectColumnIndex].Value is true;

            if (connect)
            {
                _manuallyDisconnectedTabs.Remove(tab);
                tab.EventsIsOn = true;
                if (!_connectedTabs.Contains(tab))
                {
                    _connectedTabs.Add(tab);
                }
            }
            else
            {
                _manuallyDisconnectedTabs.Add(tab);
                tab.EventsIsOn = false;
                _connectedTabs.Remove(tab);
                for (int i = 0; i < _tabCaches.Count; i++)
                {
                    string coin = CoinNameNormalizer.GetBaseCoinName(
                        tab.Connector?.SecurityName ?? string.Empty,
                        _suffixesToStrip.ValueString);
                    if (!string.IsNullOrEmpty(coin))
                    {
                        _tabCaches[i].Remove(coin);
                    }
                }
            }

            RebuildTabCaches();
            UpdateReadyStatus();
        }

        #endregion

        #region UI Table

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
                _grid = DataGridFactory.GetDataGridView(DataGridViewSelectionMode.FullRowSelect, DataGridViewAutoSizeRowsMode.AllCellsExceptHeaders);
                _host.Child = _grid;
                BuildTableColumns();
                ParamGuiSettings.CreateCustomTab("Signal Carry Pairs").AddChildren(_host);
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
            foreach (var col in new[] { "Coin", "Status", "Position", "LongEx", "ShortEx", "PNL%", "NextFunding", "SignalAt", "Comment" })
            {
                _grid.Columns.Add(new DataGridViewColumn
                {
                    CellTemplate = new DataGridViewTextBoxCell(),
                    HeaderText = col,
                    AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill
                });
            }
        }

        private void UpdatePairsTable()
        {
            if (_grid == null)
            {
                return;
            }

            if (_grid.InvokeRequired)
            {
                _grid.Invoke(UpdatePairsTable);
                return;
            }

            try
            {
                _grid.Rows.Clear();
                foreach (var p in _tradePairs.Where(x => x.IsActive))
                {
                    var row = new DataGridViewRow();
                    row.CreateCells(_grid,
                        p.SecurityName,
                        _state.ToString(),
                        p.HasOpenPosition ? "Open" : "Closed",
                        p.LongExName,
                        p.ShortExName,
                        p.EstimatedPnl.ToString("F3"),
                        p.NextFundingTimeLong.ToString("HH:mm:ss"),
                        _activeSignalCreatedAt,
                        p.UniqueComment);
                    row.DefaultCellStyle.BackColor = p.HasOpenPosition ? System.Drawing.Color.LightGreen : System.Drawing.Color.White;
                    _grid.Rows.Add(row);
                }

                var statusRow = new DataGridViewRow();
                statusRow.CreateCells(_grid,
                    "STATUS",
                    _state.ToString(),
                    _positionsOpened ? "Open" : "Waiting",
                    $"Connected tabs: {_connectedTabs.Count}",
                    $"Version: {FundingSignalBotVersion.Version}",
                    $"Trades: {_totalTrades}",
                    $"Success: {_successfulTrades}",
                    _regime.ValueString,
                    _signalsPath.ValueString);
                statusRow.DefaultCellStyle.BackColor = System.Drawing.Color.LightBlue;
                _grid.Rows.Add(statusRow);
            }
            catch (Exception ex)
            {
                SendLog($"Ошибка таблицы: {ex.Message}", LogMessageType.Error);
            }
        }

        #endregion

        #region Persistence

        private void SavePairsTable()
        {
            try
            {
                lock (_sync)
                {
                    File.WriteAllLines($@"Engine\{NameStrategyUniq}_PairsTable.txt", _tradePairs.Select(p => p.SaveStr()));
                }
            }
            catch (Exception ex)
            {
                SendLog($"Ошибка сохранения пар: {ex.Message}", LogMessageType.Error);
            }
        }

        private void SaveStats()
        {
            try
            {
                File.WriteAllLines(_statsFilePath, new[]
                {
                    $"BotVersion={FundingSignalBotVersion.Version}",
                    $"TotalTrades={_totalTrades}",
                    $"SuccessfulTrades={_successfulTrades}",
                    $"LastUpdate={DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}"
                });
            }
            catch (Exception ex)
            {
                SendLog($"Ошибка сохранения статистики: {ex.Message}", LogMessageType.Error);
            }
        }

        private void LoadStats()
        {
            if (!File.Exists(_statsFilePath))
            {
                return;
            }

            try
            {
                foreach (var line in File.ReadAllLines(_statsFilePath))
                {
                    var parts = line.Split('=');
                    if (parts.Length != 2)
                    {
                        continue;
                    }

                    switch (parts[0])
                    {
                        case "TotalTrades": _totalTrades = int.Parse(parts[1]); break;
                        case "SuccessfulTrades": _successfulTrades = int.Parse(parts[1]); break;
                    }
                }
            }
            catch (Exception ex)
            {
                SendLog($"Ошибка загрузки статистики: {ex.Message}", LogMessageType.Error);
            }
        }

        #endregion

        #region Lifecycle

        private void UnsubscribeFromEvents()
        {
            StopStartupConnectionEnforcement();
            UnsubscribeScreenerTabEvents();

            for (int i = 0; i < _screeners.Count; i++)
            {
                switch (i)
                {
                    case 0: _screeners[i].CandleFinishedEvent -= HandleCandle0; break;
                    case 1: _screeners[i].CandleFinishedEvent -= HandleCandle1; break;
                    case 2: _screeners[i].CandleFinishedEvent -= HandleCandle2; break;
                    case 3: _screeners[i].CandleFinishedEvent -= HandleCandle3; break;
                    case 4: _screeners[i].CandleFinishedEvent -= HandleCandle4; break;
                    case 5: _screeners[i].CandleFinishedEvent -= HandleCandle5; break;
                    case 6: _screeners[i].CandleFinishedEvent -= HandleCandle6; break;
                    case 7: _screeners[i].CandleFinishedEvent -= HandleCandle7; break;
                    case 8: _screeners[i].CandleFinishedEvent -= HandleCandle8; break;
                    case 9: _screeners[i].CandleFinishedEvent -= HandleCandle9; break;
                }
            }

            ParametrsChangeByUser -= OnParametersChangedByUser;
            DeleteEvent -= DeleteBot;
        }

        private void ClearUiGridRows()
        {
            try
            {
                if (_grid != null)
                {
                    if (_grid.InvokeRequired)
                    {
                        _grid.Invoke(() => _grid.Rows.Clear());
                    }
                    else
                    {
                        _grid.Rows.Clear();
                    }
                }

                if (_connectionsGrid != null)
                {
                    if (_connectionsGrid.InvokeRequired)
                    {
                        _connectionsGrid.Invoke(() => _connectionsGrid.Rows.Clear());
                    }
                    else
                    {
                        _connectionsGrid.Rows.Clear();
                    }
                }
            }
            catch
            {
                // UI may already be disposed during bot delete
            }
        }

        private void DeleteBot()
        {
            if (_isDisposed)
            {
                return;
            }

            _isDisposed = true;
            _signalMonitoringActive = false;
            StopSignalMonitoring();
            UnsubscribeFromEvents();
            DisconnectAllCoins();

            lock (_sync)
            {
                _tradePairs.Clear();
                _connectedTabs.Clear();
                ClearFundingCaches();
                for (int i = 0; i < _tabCaches.Count; i++)
                {
                    _tabCaches[i].Clear();
                }
            }

            ClearUiGridRows();

            if (_host != null && _host.Child != null)
            {
                _host.Child = null;
            }

            if (_connectionsGrid != null)
            {
                _connectionsGrid.CellValueChanged -= OnConnectionsCellValueChanged;
            }

            if (_connectionsHost?.Child != null)
            {
                _connectionsHost.Child = null;
            }

            _grid = null;
            _host = null;
            _connectionsGrid = null;
            _connectionsHost = null;
            _manuallyDisconnectedTabs.Clear();
            _pendingConnects.Clear();
            ClearSessionCoinExclusions();

            SaveStats();
            SendLog("🛑 FundingSignalCarryTradeBot остановлен", LogMessageType.System);
        }

        public override string GetNameStrategyType() => FundingSignalBotVersion.BotName;
        public override void ShowIndividualSettingsDialog() { }
        private void SendLog(string msg, LogMessageType t) => SendNewLogMessage(msg, t);

        #endregion
    }
}
