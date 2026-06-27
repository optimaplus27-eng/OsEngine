/**
ТОРГОВЫЙ БОТ ДЛЯ КЕРРИ-ТРЕЙДА (Funding Rate Arbitrage)
Интеграция с OsEngine 2.0.1.1
Стратегия: Заработок на разнице ставок финансирования

ИСПРАВЛЕНО (2026-05-14):
✅ ИСПРАВЛЕНО: Бот больше не удаляет данные funding из памяти при очистке кэша.
✅ Фундинг данные сохраняются между циклами сканирования.
✅ Улучшена стабильность работы бота при длительной работе.
*/
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using System.Windows.Forms.Integration;
using OsEngine;
using OsEngine.Entity;
using OsEngine.Logging;
using OsEngine.Market;
using OsEngine.OsTrader.Panels;
using OsEngine.OsTrader.Panels.Attributes;
using OsEngine.OsTrader.Panels.Tab;

namespace OsEngine.Robots.Arbitrage
{
    [Bot("DynamicCarryTradeBot")]
    public class DynamicCarryTradeBot : BotPanel
    {
        #region Fields

        private List<BotTabScreener> _screeners = new List<BotTabScreener>();
        private StrategyParameterInt _screenerCount;
        
        // Параметры комиссии для каждой биржи
        private List<StrategyParameterDecimal> _commissionPercents;
        
        // Параметры бота
        private StrategyParameterString _regime;
        private StrategyParameterDecimal _minPnlPercent;
        private StrategyParameterInt _checkBeforeHourMinutes;
        private StrategyParameterInt _exitAfterHourMinutes;
        private StrategyParameterInt _scheduleWindowMinutes;
        private StrategyParameterString _volumeType;
        private StrategyParameterDecimal _volume;
        private StrategyParameterString _tradeAsset;
        private StrategyParameterDecimal _slippagePct;
        private StrategyParameterBool _usePaperTrading;
        private StrategyParameterDecimal _maxPoses;
        private StrategyParameterInt _fundingTimeToleranceMin;
        private StrategyParameterBool _enableDebugLogs;
        
        // Параметры для защиты от rate limit
        private StrategyParameterInt _apiRequestDelayMs;
        
        // НОВОЕ: Параметр для суффиксов нормализации
        private StrategyParameterString _suffixesToStrip;
        
        // Funding данные: ScreenerIdx -> Coin -> Funding
        private readonly List<Dictionary<string, OsEngine.Entity.Funding>> _fundingCaches = new List<Dictionary<string, OsEngine.Entity.Funding>>();
        private readonly List<Dictionary<string, OsEngine.Entity.Funding>> _fundingInfoList = new List<Dictionary<string, OsEngine.Entity.Funding>>();
        
        // Динамические коллекции табов (цены берутся напрямую, кэши цен удалены)
        private readonly List<Dictionary<string, BotTabSimple>> _tabCaches = new List<Dictionary<string, BotTabSimple>>();

        // ИСПРАВЛЕНО: Вернуты поля для совместимости (не используются активно)
        private readonly List<Dictionary<string, decimal>> _priceCaches = new List<Dictionary<string, decimal>>();
        private readonly List<Dictionary<string, decimal>> _askCaches = new List<Dictionary<string, decimal>>();
        private readonly List<Dictionary<string, decimal>> _bidCaches = new List<Dictionary<string, decimal>>();

        // Состояния подключений
        private readonly List<bool> _isReady = new List<bool>();
        private readonly List<bool> _wasReady = new List<bool>();
        private const int MinConnections = 2;
        
        // Таймеры
        private DateTime _lastApiCallTime = DateTime.MinValue;
        private DateTime _positionOpenTime = DateTime.MinValue;
        private DateTime _positionCloseTime = DateTime.MinValue;
        private bool _positionsOpened = false;
        private bool _positionsClosed = false;
        
        // ОПТИМИЗАЦИЯ: Флаг для предотвращения утечек памяти
        private bool _isDisposed = false;
        private DateTime _lastMemoryCleanup = DateTime.MinValue;
        private static readonly TimeSpan MemoryCleanupInterval = TimeSpan.FromMinutes(5);
        
        // ИСПРАВЛЕНО: Увеличен интервал троттлинга для снижения CPU
        private DateTime _lastHandleCandleCall = DateTime.MinValue;
        private static readonly TimeSpan HandleCandleThrottle = TimeSpan.FromSeconds(5);
        
        // Файлы кэша (оставлены только для цен и статистики)
        private readonly string _cacheFilePath, _statsFilePath; 
        private DateTime _lastCacheSave = DateTime.MinValue;
        private static readonly TimeSpan CacheSaveInterval = TimeSpan.FromMinutes(5);
        private DateTime _lastCacheUpdate = DateTime.MinValue;
        
        // UI и пары
        private DataGridView _grid;
        private WindowsFormsHost _host;
        private readonly List<CarryTradePair> _tradePairs = new List<CarryTradePair>();
        private readonly object _sync = new object();
        
        // Статистика
        private decimal _totalFundingReceived = 0m;
        private decimal _totalFundingPaid = 0m;
        private int _totalTrades = 0;
        private int _successfulTrades = 0;
        
        // Счетчик API запросов
        private int _apiCallCount = 0;
        private DateTime _apiCallCountResetTime = DateTime.MinValue;

        #endregion

        #region Constructor

        public DynamicCarryTradeBot(string name, StartProgram startProgram) : base(name, startProgram)
        {
            if (startProgram is StartProgram.IsOsOptimizer or StartProgram.IsTester) return;

            _cacheFilePath = $@"Engine\{name}_PriceCache.txt";
            _statsFilePath = $@"Engine\{name}_Stats.txt";

            InitializeParameters();
            
            var count = _screenerCount.ValueInt;
            for (int i = 0; i < count; i++)
            {
                TabCreate(BotTabType.Screener);
                _screeners.Add(TabsScreener[i]);
            }

            _commissionPercents = new List<StrategyParameterDecimal>();
            for (int i = 0; i < count; i++)
            {
                _fundingInfoList.Add(new Dictionary<string, OsEngine.Entity.Funding>());
                _fundingCaches.Add(new Dictionary<string, OsEngine.Entity.Funding>());
                _tabCaches.Add(new Dictionary<string, BotTabSimple>());
                _isReady.Add(false);
                _wasReady.Add(false);
                
                _commissionPercents.Add(CreateParameter($"Commission Ex{i+1}%", 0.1m, 0m, 1m, 0.01m, "Commissions"));
            }

            CreateServiceTable();
            LoadPriceCache();
            LoadStats();

            // ИСПРАВЛЕНО: Подписка через отдельные методы для каждого скринера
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

            DeleteEvent += DeleteBot;
            if (_grid != null)
                _grid.CellValueChanged += CellValueChangedHandler;
            
            SendLog("✅ Carry Trade Bot инициализирован", LogMessageType.System);
            SendLog($"⏱️ Проверка за {_checkBeforeHourMinutes.ValueInt} мин до часа, выход через {_exitAfterHourMinutes.ValueInt} мин", LogMessageType.System);
            SendLog($"📊 Debug логи: {(_enableDebugLogs.ValueBool ? "ВКЛЮЧЕНЫ" : "ВЫКЛЮЧЕНЫ")}", LogMessageType.System);
        }

        #endregion

        #region Parameters

        private void InitializeParameters()
        {
            ParamGuiSettings.Title = "Dynamic Carry Trade Bot";
            ParamGuiSettings.Height = 950;
            ParamGuiSettings.Width = 800;
            const string tab = "Settings";

            _screenerCount = CreateParameter("Screener Count", 2, 2, 10, 1, tab);
            _regime = CreateParameter("Regime", "Off", new[] { "Off", "On" }, tab);
            _minPnlPercent = CreateParameter("Min PNL % (after fees)", 0.02m, 0.01m, 5m, 0.01m, tab);
            _checkBeforeHourMinutes = CreateParameter("Check Before Hour (min)", 10, 1, 30, 1, tab);
            _exitAfterHourMinutes = CreateParameter("Exit After Hour (min)", 10, 1, 60, 1, tab);
            _scheduleWindowMinutes = CreateParameter("Schedule Window (min)", 480, 60, 1440, 60, "Advanced");
            _volumeType = CreateParameter("Volume Type", "Contract currency", new[] { "Contracts", "Contract currency", "Deposit percent" }, tab);
            _volume = CreateParameter("Volume", 100m, 0.0001m, 1000000m, 0.0001m, tab);
            _tradeAsset = CreateParameter("Trade Asset", "Prime", new[] { "Prime", "USDT", "BTC", "ETH" }, tab);
            _slippagePct = CreateParameter("Slippage %", 0.05m, 0.01m, 1m, 0.01m, tab);
            _usePaperTrading = CreateParameter("Paper Trading", true, tab);
            _maxPoses = CreateParameter("Max Portfolio Exposure %", 70m, 1m, 100m, 0.1m, tab);
            _fundingTimeToleranceMin = CreateParameter("Funding Time Tolerance (min)", 5, 1, 30, 1, tab);
            
            _apiRequestDelayMs = CreateParameter("API Request Delay (ms)", 500, 100, 5000, 100, "Advanced");
            
            // НОВОЕ: Параметр для ввода суффиксов через запятую
            _suffixesToStrip = CreateParameter("Suffixes to Strip", ".P, -USDT-SWAP, USDT", tab);
            
            _enableDebugLogs = CreateParameter("Enable Debug Logs", false, tab);
        }

        #endregion

        #region API Rate Limit Protection

        private void WaitForApiRateLimit()
        {
            if ((DateTime.UtcNow - _apiCallCountResetTime).TotalMinutes >= 1)
            {
                _apiCallCount = 0;
                _apiCallCountResetTime = DateTime.UtcNow;
            }
            
            if (_apiCallCount >= 100)
            {
                SendLog($"⚠️ Достигнут лимит API запросов ({_apiCallCount}/мин). Ожидание...", LogMessageType.System);
                Thread.Sleep(60000);
                _apiCallCount = 0;
                _apiCallCountResetTime = DateTime.UtcNow;
            }
            
            var timeSinceLastCall = DateTime.UtcNow - _lastApiCallTime;
            if (timeSinceLastCall.TotalMilliseconds < _apiRequestDelayMs.ValueInt)
            {
                int delay = (int)(_apiRequestDelayMs.ValueInt - timeSinceLastCall.TotalMilliseconds);
                if (delay > 0) Thread.Sleep(delay);
            }
            
            _lastApiCallTime = DateTime.UtcNow;
            _apiCallCount++;
        }

        #endregion

        #region Helper Methods

        private string GetBaseCoinName(string securityName)
        {
            if (string.IsNullOrEmpty(securityName)) return securityName;
            
            string name = securityName;
            string inputSuffixes = _suffixesToStrip.ValueString;
            
            if (string.IsNullOrEmpty(inputSuffixes)) return name;
            
            string[] suffixes = inputSuffixes.Split(',');
            Array.Sort(suffixes, (a, b) => b.Length.CompareTo(a.Length));
            
            foreach (string suffix in suffixes)
            {
                string s = suffix.Trim();
                if (!string.IsNullOrEmpty(s))
                {
                    name = name.Replace(s, "");
                }
            }
            
            name = name.TrimEnd('-', '_', '.', '/');
            
            return name;
        }

        private List<string> GetAllCoins()
        {
            var coins = new HashSet<string>();
            foreach (int i in ReadyIndices)
            {
                _tabCaches[i].Clear();
                foreach (var t in _screeners[i].Tabs ?? Enumerable.Empty<BotTabSimple>())
                {
                    if (t != null && t.IsConnected && t.IsReadyToTrade && t.Connector != null)
                    { 
                        var baseName = GetBaseCoinName(t.Connector.SecurityName);
                        coins.Add(baseName); 
                        _tabCaches[i][baseName] = t; 
                    }
                }
            }
            return coins.ToList();
        }

        private BotTabSimple GetTab(int idx, string s) 
        { 
            return _tabCaches[idx].TryGetValue(s, out var t) ? t : null; 
        }

        private decimal GetVolume(BotTabSimple t)
        {
            if (t == null) return 0;
            
            return _volumeType.ValueString switch
            {
                "Contracts" => _volume.ValueDecimal,
                "Contract currency" => _volume.ValueDecimal / (t.PriceBestAsk > 0 ? t.PriceBestAsk : 1m),
                "Deposit percent" => (t.Portfolio?.ValueCurrent ?? 0m) * _volume.ValueDecimal / 100m / (t.PriceBestAsk > 0 ? t.PriceBestAsk : 1m),
                _ => 0m
            };
        }

        #endregion

        #region Funding Data from OsEngine

        private void UpdateFundingFromOsEngine(BotTabSimple tab, string securityName, int screenerIdx)
        {
            try
            {
                var baseCoinName = GetBaseCoinName(securityName);
                
                if (!_fundingCaches[screenerIdx].ContainsKey(baseCoinName))
                {
                    _fundingCaches[screenerIdx][baseCoinName] = new OsEngine.Entity.Funding
                    {
                        SecurityNameCode = baseCoinName,
                        TimeUpdate = DateTime.Now
                    };
                }

                var cache = _fundingCaches[screenerIdx][baseCoinName];
                bool dataUpdated = false;

                if (tab?.Funding != null)
                {
                    var funding = tab.Funding;
                    
                    if (funding.NextFundingTime.Year > 1970 && funding.FundingIntervalHours > 0)
                    {
                        cache.CurrentValue = funding.CurrentValue;
                        cache.NextFundingTime = funding.NextFundingTime;
                        cache.FundingIntervalHours = funding.FundingIntervalHours;
                        cache.PreviousValue = funding.PreviousValue;
                        cache.PreviousFundingTime = funding.PreviousFundingTime;
                        cache.MaxFundingRate = funding.MaxFundingRate;
                        cache.MinFundingRate = funding.MinFundingRate;
                        cache.TimeUpdate = DateTime.Now;
                        
                        dataUpdated = true;
                        
                        if (_enableDebugLogs.ValueBool)
                        {
                            SendLog($"💰 {baseCoinName}: Обновлено из OsEngine. Funding {funding.CurrentValue:F4} (доля), Next: {funding.NextFundingTime:HH:mm}", LogMessageType.System);
                        }
                    }
                }

                if (!dataUpdated)
                {
                    cache.NextFundingTime = CalculateNextFundingTime(cache.FundingIntervalHours > 0 ? cache.FundingIntervalHours : 8);
                    cache.FundingIntervalHours = cache.FundingIntervalHours > 0 ? cache.FundingIntervalHours : 8;
                    cache.TimeUpdate = DateTime.Now;
                    
                    if (_enableDebugLogs.ValueBool)
                    {
                        SendLog($"🧮 {baseCoinName}: OsEngine не дал данных. Рассчитано: Next: {cache.NextFundingTime:HH:mm}", LogMessageType.System);
                    }
                }

                UpdateFundingInfo(screenerIdx, baseCoinName, cache);
            }
            catch (Exception ex)
            {
                SendLog($"⚠️ Ошибка получения funding для {securityName}: {ex.Message}", LogMessageType.Error);
            }
        }

        private DateTime CalculateNextFundingTime(int intervalHours)
        {
            if (intervalHours <= 0) intervalHours = 8;
            
            var now = DateTime.UtcNow;
            var today = now.Date;
            var nextFunding = today.AddHours(((now.Hour / intervalHours) + 1) * intervalHours);
            
            if (nextFunding <= now)
            {
                nextFunding = nextFunding.AddHours(intervalHours);
            }
            
            return nextFunding;
        }

        private void UpdateFundingInfo(int screenerIdx, string securityName, OsEngine.Entity.Funding funding)
        {
            if (!_fundingInfoList[screenerIdx].ContainsKey(securityName))
            {
                _fundingInfoList[screenerIdx][securityName] = new OsEngine.Entity.Funding();
            }

            var info = _fundingInfoList[screenerIdx][securityName];
            info.SecurityNameCode = securityName;
            info.FundingIntervalHours = funding.FundingIntervalHours;
            info.NextFundingTime = funding.NextFundingTime;
            info.TimeUpdate = DateTime.UtcNow;
        }

        #endregion

        #region Connection & Status

        private void UpdateReadyStatus()
        {
            for (int i = 0; i < _screeners.Count; i++)
            {
                var tab = _screeners[i].Tabs?.FirstOrDefault();
                _isReady[i] = tab != null && tab.IsConnected && tab.IsReadyToTrade && tab.Connector != null;
            }
        }

        private bool CheckNewConnections()
        {
            bool hasNewConnection = false;
            for (int i = 0; i < _isReady.Count; i++)
            {
                if (_isReady[i] && !_wasReady[i])
                {
                    hasNewConnection = true;
                    _wasReady[i] = true;
                    SendLog($"🔌 Подключена биржа {i+1}: {_screeners[i].TabName}", LogMessageType.System);
                }
            }
            return hasNewConnection;
        }

        private int ReadyCount => _isReady.Count(b => b);
        private bool CanTrade => ReadyCount >= MinConnections;
        private IEnumerable<int> ReadyIndices => Enumerable.Range(0, _isReady.Count).Where(i => _isReady[i]);

        #endregion

        #region Service Table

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
                ParamGuiSettings.CreateCustomTab("Carry Trade Pairs").AddChildren(_host);
            }
            catch (Exception ex)
            {
                SendLog($"Ошибка создания таблицы: {ex.Message}", LogMessageType.Error);
            }
        }

        private void BuildTableColumns()
        {
            if (_grid == null) return;
            
            _grid.Columns.Clear();
            var baseCols = new[] { "Coin", "Status", "Position", "LongEx", "ShortEx", "PNL%", "EstPNL", "NextFunding", "Comment" };
            
            foreach (var c in baseCols)
                _grid.Columns.Add(CreateCol(c));
        }

        private static DataGridViewColumn CreateCol(string header)
        {
            return new DataGridViewColumn()
            { 
                CellTemplate = new DataGridViewTextBoxCell(), 
                HeaderText = header, 
                AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill 
            };
        }

        #endregion

        #region Candle Events

        private void HandleCandle0(List<Candle> candles, BotTabSimple tab) => HandleCandle(candles, tab, 0);
        private void HandleCandle1(List<Candle> candles, BotTabSimple tab) => HandleCandle(candles, tab, 1);
        private void HandleCandle2(List<Candle> candles, BotTabSimple tab) => HandleCandle(candles, tab, 2);
        private void HandleCandle3(List<Candle> candles, BotTabSimple tab) => HandleCandle(candles, tab, 3);
        private void HandleCandle4(List<Candle> candles, BotTabSimple tab) => HandleCandle(candles, tab, 4);
        private void HandleCandle5(List<Candle> candles, BotTabSimple tab) => HandleCandle(candles, tab, 5);
        private void HandleCandle6(List<Candle> candles, BotTabSimple tab) => HandleCandle(candles, tab, 6);
        private void HandleCandle7(List<Candle> candles, BotTabSimple tab) => HandleCandle(candles, tab, 7);
        private void HandleCandle8(List<Candle> candles, BotTabSimple tab) => HandleCandle(candles, tab, 8);
        private void HandleCandle9(List<Candle> candles, BotTabSimple tab) => HandleCandle(candles, tab, 9);

        private void HandleCandle(List<Candle> candles, BotTabSimple tab, int idx)
        {
            if (_isDisposed) return;
            
            if ((DateTime.UtcNow - _lastHandleCandleCall) < HandleCandleThrottle)
            {
                return;
            }
            _lastHandleCandleCall = DateTime.UtcNow;
            
            if (_regime.ValueString == "Off" || candles == null || candles.Count == 0) return;

            UpdateReadyStatus();
            CheckNewConnections();

            if (_isReady[idx])
            {
                WaitForApiRateLimit(); 
                var securityName = GetBaseCoinName(tab.Connector.SecurityName);
                UpdateFundingFromOsEngine(tab, securityName, idx);
            }
            
            CheckFundingCycle();
            
            if ((DateTime.UtcNow - _lastMemoryCleanup) >= MemoryCleanupInterval)
            {
                ClearOldCacheData();
                _lastMemoryCleanup = DateTime.UtcNow;
            }
            
            if (_lastCacheUpdate == DateTime.MinValue || (DateTime.UtcNow - _lastCacheUpdate).TotalSeconds >= 5)
            {
                UpdatePairsTable();
                _lastCacheUpdate = DateTime.UtcNow;
            }
        }

        #endregion

        #region Funding Cycle Management

        private void CheckFundingCycle()
        {
            if (_isDisposed) return;
            
            var now = DateTime.UtcNow;
            var minutesToNextHour = 60 - now.Minute;
            var minutesAfterHour = now.Minute;
            
            if (now.Minute >= 25 && now.Minute <= 35 && _tradePairs.Count == 0)
            {
                SendLog($"🔄 {now:HH:mm} - Середина часа, сканирование пар...", LogMessageType.System);
                ScanAndCreatePairs();
            }
            
            if (!_positionsOpened && _tradePairs.Count > 0)
            {
                foreach (var pair in _tradePairs)
                {
                    double minsToLongFunding = (pair.NextFundingTimeLong - now).TotalMinutes;
                    
                    if (minsToLongFunding > 0 && minsToLongFunding <= _checkBeforeHourMinutes.ValueInt)
                    {
                        SendLog($"⏰ {now:HH:mm} - До funding пары {pair.SecurityName} осталось {minsToLongFunding:F0} мин. Проверка...", LogMessageType.System);
                        OpenCarryTradePositions();
                        _positionsOpened = true;
                        _positionOpenTime = now;
                        break;
                    }
                }
            }
            
            if (_positionsOpened && !_positionsClosed && minutesAfterHour >= _exitAfterHourMinutes.ValueInt)
            {
                SendLog($"🎯 {now:HH:mm} - Прошло {minutesAfterHour} мин после часа. Закрытие позиций...", LogMessageType.System);
                CloseCarryTradePositions();
                _positionsClosed = true;
                _positionCloseTime = now;
                _totalTrades++;
                
                _positionsOpened = false;
                _positionsClosed = false;
                
                SaveStats();
            }
        }

        // НОВАЯ ЛОГИКА: Сканирование и создание пар с расширенной диагностикой
        private void ScanAndCreatePairs()
        {
            SendLog("=== Сканирование рынков для поиска пар ===", LogMessageType.System);
            _tradePairs.Clear();
            
            var allCoins = GetAllCoins();
            var now = DateTime.UtcNow;
            var searchWindow = now.AddHours(1);

            // Диагностика: выводим статистику по каждой бирже
            SendLog($"🔍 Всего подключено бирж: {ReadyCount}", LogMessageType.System);
            foreach (int i in ReadyIndices)
            {
                int coinCount = _tabCaches[i].Count;
                SendLog($"  Биржа {i+1} ({_screeners[i].TabName}): {coinCount} монет", LogMessageType.System);
            }

            // Шаг 1: Найти первую монету, у которой funding < 60 минут
            string primaryCoin = null;
            DateTime primaryFundingTime = DateTime.MaxValue;

            foreach (var coin in allCoins)
            {
                foreach (int i in ReadyIndices)
                {
                    if (_fundingCaches[i].ContainsKey(coin))
                    {
                        var fundingData = _fundingCaches[i][coin];
                        if (fundingData.NextFundingTime > now && fundingData.NextFundingTime < primaryFundingTime && fundingData.NextFundingTime < searchWindow)
                        {
                            primaryCoin = coin;
                            primaryFundingTime = fundingData.NextFundingTime;
                        }
                    }
                }
            }

            if (primaryCoin == null)
            {
                SendLog("⚠️ Не найдено монет с funding в ближайший час.", LogMessageType.System);
                
                // Дополнительная диагностика
                SendLog("🔍 Диагностика данных funding:", LogMessageType.System);
                foreach (var coin in allCoins.Take(3))
                {
                    SendLog($"  Монета: {coin}", LogMessageType.System);
                    foreach (int i in ReadyIndices)
                    {
                        if (_fundingCaches[i].ContainsKey(coin))
                        {
                            var fundingData = _fundingCaches[i][coin];
                            SendLog($"    Биржа {i+1}: Funding={fundingData.CurrentValue}, NextTime={fundingData.NextFundingTime}, Interval={fundingData.FundingIntervalHours}", LogMessageType.System);
                        }
                        else
                        {
                            SendLog($"    Биржа {i+1}: Данные funding отсутствуют", LogMessageType.System);
                        }
                    }
                }
                
                return;
            }

            SendLog($"✅ Найдена основная монета: {primaryCoin}, Funding: {primaryFundingTime:HH:mm}", LogMessageType.System);

            // Шаг 2: Для этой монеты найти совпадения на других вкладках
            var availableExchanges = new List<(int idx, decimal fundingRate, DateTime nextFundingTime)>();

            foreach (int i in ReadyIndices)
            {
                if (_tabCaches[i].ContainsKey(primaryCoin) && _fundingCaches[i].ContainsKey(primaryCoin))
                {
                    var fundingData = _fundingCaches[i][primaryCoin];
                    availableExchanges.Add((i, fundingData.CurrentValue, fundingData.NextFundingTime));
                }
            }

            SendLog($"📊 Монета {primaryCoin} найдена на {availableExchanges.Count} биржах:", LogMessageType.System);
            foreach (var ex in availableExchanges)
            {
                SendLog($"  Биржа {ex.idx+1} ({_screeners[ex.idx].TabName}): Funding={ex.fundingRate}, Next={ex.nextFundingTime:HH:mm}", LogMessageType.System);
            }

            if (availableExchanges.Count < 2)
            {
                SendLog($"⚠️ Монета {primaryCoin} найдена менее чем на 2 биржах.", LogMessageType.System);
                SendLog($"💡 РЕКОМЕНДАЦИЯ: Добавьте {primaryCoin} на другие биржи в OsEngine", LogMessageType.System);
                return;
            }

            // Шаг 3: Создаем пары
            int primaryIdx = availableExchanges.First(e => e.nextFundingTime == primaryFundingTime).idx;

            foreach (var exchange in availableExchanges)
            {
                if (exchange.idx == primaryIdx) continue;

                var pair = new CarryTradePair
                {
                    SecurityName = primaryCoin,
                    LongExIdx = primaryIdx,
                    ShortExIdx = exchange.idx,
                    LongExName = _screeners[primaryIdx].TabName,
                    ShortExName = _screeners[exchange.idx].TabName,
                    FundingLong = _fundingCaches[primaryIdx][primaryCoin].CurrentValue,
                    FundingShort = _fundingCaches[exchange.idx][primaryCoin].CurrentValue,
                    NextFundingTimeLong = primaryFundingTime,
                    NextFundingTimeShort = exchange.nextFundingTime,
                    EstimatedPnl = 0,
                    IsActive = true,
                    HasOpenPosition = false,
                    UniqueComment = $"{primaryCoin}_{DateTime.Now:yyyyMMdd_HHmmss}"
                };

                _tradePairs.Add(pair);
                SendLog($"📋 Создана потенциальная пара: {primaryCoin} | Long: {pair.LongExName} ({pair.NextFundingTimeLong:HH:mm}) | Short: {pair.ShortExName} ({pair.NextFundingTimeShort:HH:mm})", LogMessageType.System);
            }
            
            SendLog($"✅ Всего создано пар: {_tradePairs.Count}", LogMessageType.System);
        }

        #endregion

        #region Funding & Cache

        private void LoadPriceCache()
        {
            if (!File.Exists(_cacheFilePath)) 
            { 
                SendLog("Кэш цен создан", LogMessageType.System); 
                return; 
            }
            
            var lines = File.ReadAllLines(_cacheFilePath);
            foreach (var line in lines.Where(l => !string.IsNullOrWhiteSpace(l)))
            {
                var p = line.Split('|');
                if (p.Length >= 3)
                {
                    var sec = p[0];
                    for (int i = 0; i < Math.Min(p.Length - 1, _tabCaches.Count * 3); i += 3)
                    {
                        int cacheIdx = i / 3;
                    }
                }
            }
        }

        #endregion

        #region PNL Calculation

        private decimal CalculatePairPnlWithFees(string coin, int longExIdx, int shortExIdx, decimal volume, DateTime timeLong, DateTime timeShort)
        {
            var tLong = GetTab(longExIdx, coin);
            var tShort = GetTab(shortExIdx, coin);
            
            if (tLong == null || tShort == null) return 0m;

            decimal askLong = tLong.PriceBestAsk;
            decimal bidShort = tShort.PriceBestBid;
            decimal bidLong = tLong.PriceBestBid;
            decimal askShort = tShort.PriceBestAsk;
            
            if (askLong == 0 || bidShort == 0 || bidLong == 0 || askShort == 0) return 0m;
            
            var commissionLong = _commissionPercents[longExIdx].ValueDecimal / 100m;
            var commissionShort = _commissionPercents[shortExIdx].ValueDecimal / 100m;
            
            var fundingLong = _fundingCaches[longExIdx].ContainsKey(coin) 
                ? _fundingCaches[longExIdx][coin].CurrentValue 
                : 0m;
            var fundingShort = _fundingCaches[shortExIdx].ContainsKey(coin) 
                ? _fundingCaches[shortExIdx][coin].CurrentValue 
                : 0m;
            
            decimal fundingProfit = 0m;
            
            fundingProfit += fundingLong * volume * askLong; 
            
            double timeDiffHours = Math.Abs((timeLong - timeShort).TotalHours);
            
            if (timeDiffHours < 2.0) 
            {
                fundingProfit -= fundingShort * volume * bidShort; 
            }
            else
            {
                SendLog($"⚠️ {coin}: Funding второй ноги ({timeShort:HH:mm}) далеко от первой ({timeLong:HH:mm}). Выплата по второй ноге игнорируется.", LogMessageType.System);
            }
            
            decimal commissionOpen1 = askLong * volume * commissionLong;
            decimal commissionOpen2 = bidShort * volume * commissionShort;
            decimal commissionClose1 = bidLong * volume * commissionLong;
            decimal commissionClose2 = askShort * volume * commissionShort;
            
            decimal totalCommissions = commissionOpen1 + commissionOpen2 + commissionClose1 + commissionClose2;
            decimal totalTrade1 = (askLong + bidLong) * volume;
            
            decimal netProfit = fundingProfit - totalCommissions;
            
            return totalTrade1 > 0 ? (netProfit / totalTrade1) * 100m : 0m;
        }

        #endregion

        #region Balance Control

        private bool IsBalanceFiltered(BotTabSimple tab)
        {
            if (tab == null || !tab.IsConnected || !tab.IsReadyToTrade) return true;
            if (StartProgram == StartProgram.IsTester || StartProgram == StartProgram.IsOsOptimizer || _usePaperTrading.ValueBool || tab.EmulatorIsOn) return false;

            try
            {
                var poses = tab.Portfolio.GetPositionOnBoard();
                if (poses == null) return true;
                var usdt = poses.FirstOrDefault(p => p.SecurityNameCode == "USDT");
                if (usdt == null || usdt.ValueCurrent == 0) 
                { 
                    SendLog($"⚠️ Нет баланса USDT на {tab.Connector?.ServerFullName} (Текущий: {usdt?.ValueCurrent ?? 0})", LogMessageType.System); 
                    return true; 
                }
                var exposure = 100m * usdt.ValueBlocked / usdt.ValueCurrent;
                if (exposure >= _maxPoses.ValueDecimal)
                {
                    SendLog($"⚠️ Превышен лимит экспозиции на {tab.Connector?.ServerFullName}: {exposure:F2}% (Лимит: {_maxPoses.ValueDecimal}%)", LogMessageType.System);
                    return true;
                }
                return false;
            }
            catch 
            { 
                return true; 
            }
        }

        #endregion

        #region Carry Trade Logic

        private void OpenCarryTradePositions()
        {
            if (_isDisposed) return;
            
            lock (_sync)
            {
                if (!CanTrade) return;
                
                SendLog("=== Проверка пар перед открытием ===", LogMessageType.System);
                
                var pairsToTrade = new List<CarryTradePair>();
                
                foreach (var pair in _tradePairs)
                {
                    var fundingLongLive = _fundingCaches[pair.LongExIdx].ContainsKey(pair.SecurityName) 
                        ? _fundingCaches[pair.LongExIdx][pair.SecurityName].CurrentValue 
                        : 0m;
                    
                    var fundingShortLive = _fundingCaches[pair.ShortExIdx].ContainsKey(pair.SecurityName) 
                        ? _fundingCaches[pair.ShortExIdx][pair.SecurityName].CurrentValue 
                        : 0m;

                    var lastUpdateLong = _fundingCaches[pair.LongExIdx][pair.SecurityName].TimeUpdate;
                    bool isDataStale = (DateTime.UtcNow - lastUpdateLong).TotalMinutes > 30;

                    if (isDataStale)
                    {
                        SendLog($"⚠️ ПАРА {pair.SecurityName}: Данные funding устарели (>30 мин). Пропуск.", LogMessageType.System);
                        continue;
                    }
                    
                    if (fundingLongLive == 0m && fundingShortLive == 0m)
                    {
                         SendLog($"⚠️ ПАРА {pair.SecurityName}: Funding rate = 0 на обеих биржах. Пропуск.", LogMessageType.System);
                         continue;
                    }

                    var volume = GetVolume(GetTab(pair.LongExIdx, pair.SecurityName));
                    if (volume <= 0) continue;

                    var pnl = CalculatePairPnlWithFees(
                        pair.SecurityName, 
                        pair.LongExIdx, 
                        pair.ShortExIdx, 
                        volume,
                        pair.NextFundingTimeLong,
                        pair.NextFundingTimeShort
                    );

                    pair.FundingLong = fundingLongLive;
                    pair.FundingShort = fundingShortLive;
                    pair.EstimatedPnl = pnl;

                    if (pnl >= _minPnlPercent.ValueDecimal)
                    {
                        pairsToTrade.Add(pair);
                        SendLog($"✅ ПАРА {pair.SecurityName} ГОТОВА: PNL {pnl:F3}% (Long:{pair.LongExName}, Short:{pair.ShortExName})", LogMessageType.System);
                    }
                    else
                    {
                        SendLog($"❌ ПАРА {pair.SecurityName} ОТКЛОНЕНА: PNL {pnl:F3}% < {_minPnlPercent.ValueDecimal}%", LogMessageType.System);
                    }
                }
                
                if (pairsToTrade.Count > 0) 
                {
                    ExecuteOpenPositions(pairsToTrade);
                }
                else 
                {
                    SendLog("⚠️ Нет подходящих пар для carry trade (PNL太低 или данные невалидны)", LogMessageType.System);
                }
            }
        }

        private void ExecuteOpenPositions(List<CarryTradePair> pairs)
        {
            var slip = _slippagePct.ValueDecimal / 100m;
            
            foreach (var pair in pairs)
            {
                try
                {
                    var tLong = GetTab(pair.LongExIdx, pair.SecurityName);
                    var tShort = GetTab(pair.ShortExIdx, pair.SecurityName);
                    
                    if (tLong == null || tShort == null) continue;
                    
                    var volume = GetVolume(tLong);
                    var cmt = pair.UniqueComment;
                    
                    if (IsBalanceFiltered(tLong) || IsBalanceFiltered(tShort))
                    {
                        SendLog($"⚠️ Баланс отфильтрован для {pair.SecurityName}. Пропуск.", LogMessageType.System);
                        continue;
                    }

                    if (_usePaperTrading.ValueBool)
                    {
                        pair.HasOpenPosition = true;
                        pair.EntryPriceLong = tLong.PriceBestAsk;
                        pair.EntryPriceShort = tShort.PriceBestBid;
                        pair.EntryTime = DateTime.UtcNow;
                        
                        SendLog($"[PAPER] LONG {pair.SecurityName} @ {pair.LongExName} | SHORT @ {pair.ShortExName}", LogMessageType.Trade);
                    }
                    else
                    {
                        var posLong = tLong.BuyAtLimit(volume, pair.EntryPriceLong * (1m + slip), cmt);
                        var posShort = tShort.SellAtLimit(volume, pair.EntryPriceShort * (1m - slip), cmt);
                        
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
                SendLog("=== Закрытие carry trade позиций ===", LogMessageType.System);
                
                foreach (var pair in _tradePairs.Where(p => p.HasOpenPosition).ToList())
                {
                    try
                    {
                        if (_usePaperTrading.ValueBool)
                        {
                            SendLog($"[PAPER] CLOSED {pair.SecurityName}", LogMessageType.Trade);
                            _successfulTrades++;
                            pair.HasOpenPosition = false;
                        }
                        else
                        {
                            var tLong = GetTab(pair.LongExIdx, pair.SecurityName);
                            var tShort = GetTab(pair.ShortExIdx, pair.SecurityName);
                            
                            if (tLong == null || tShort == null) continue;
                            
                            if (pair.PosLong > 0)
                            {
                                var pos1 = tLong.PositionsAll?.FirstOrDefault(x => x.Number == pair.PosLong);
                                if (pos1 != null) tLong.CloseAtMarket(pos1, pos1.OpenVolume, "CarryTradeClose");
                            }
                            
                            if (pair.PosShort > 0)
                            {
                                var pos2 = tShort.PositionsAll?.FirstOrDefault(x => x.Number == pair.PosShort);
                                if (pos2 != null) tShort.CloseAtMarket(pos2, pos2.OpenVolume, "CarryTradeClose");
                            }
                            
                            SendLog($"CLOSED {pair.SecurityName}", LogMessageType.Trade);
                            _successfulTrades++;
                            pair.HasOpenPosition = false;
                        }
                    }
                    catch (Exception ex)
                    {
                        SendLog($"Ошибка закрытия {pair.SecurityName}: {ex.Message}", LogMessageType.Error);
                    }
                }
                
                UpdatePairsTable();
                SavePairsTable();
                SaveStats();
            }
        }

        #endregion

        #region Table Update

        private void UpdatePairsTable()
        {
            if (_grid == null) return;
            if (_grid.InvokeRequired) 
            { 
                _grid.Invoke(UpdatePairsTable); 
                return; 
            }
            try
            {
                var active = _tradePairs.Where(p => p.IsActive).ToList();
                
                if (_grid.Rows.Count != active.Count + 1)
                {
                    _grid.Rows.Clear();
                    foreach (var p in active) AddRow(p);
                    AddStatusRow();
                }
                else
                {
                    for (int i = 0; i < active.Count && i < _grid.Rows.Count - 1; i++)
                        UpdateRow(active[i], i);
                    UpdateStatusRow(_grid.Rows.Count - 1);
                }
            }
            catch (Exception ex) 
            { 
                SendLog($"Ошибка таблицы: {ex.Message}", LogMessageType.Error); 
            }
        }

        private void AddRow(CarryTradePair p)
        {
            if (_grid == null) return;
            
            var row = new DataGridViewRow();
            var cells = new List<object> 
            { 
                p.SecurityName, p.IsActive ? "Active" : "Inactive", p.HasOpenPosition ? "Open" : "Closed",
                p.LongExName, p.ShortExName, p.EstimatedPnl.ToString("F3"), p.EstimatedPnl.ToString("F2"),
                p.NextFundingTimeLong.ToString("HH:mm:ss"), p.UniqueComment
            };
            
            row.CreateCells(_grid, cells.ToArray());
            row.DefaultCellStyle.BackColor = p.HasOpenPosition ? System.Drawing.Color.LightGreen : System.Drawing.Color.White;
            _grid.Rows.Add(row);
        }

        private void UpdateRow(CarryTradePair p, int idx)
        {
            if (idx < 0 || _grid == null || idx >= _grid.Rows.Count) return;
            
            var r = _grid.Rows[idx];
            if (r == null || r.Cells == null || r.Cells.Count < 9) return;
            
            r.Cells[5].Value = p.EstimatedPnl.ToString("F3");
            r.Cells[6].Value = p.EstimatedPnl.ToString("F2");
            r.Cells[7].Value = p.NextFundingTimeLong.ToString("HH:mm:ss");
            r.DefaultCellStyle.BackColor = p.HasOpenPosition ? System.Drawing.Color.LightGreen : System.Drawing.Color.White;
        }

        private void AddStatusRow()
        {
            if (_grid == null) return;
            
            var row = new DataGridViewRow();
            var cells = new List<object> 
            { 
                "STATUS", _regime.ValueString, _positionsOpened ? "Positions Open" : "Waiting",
                "", "", $"До часа: {60 - DateTime.UtcNow.Minute}мин", $"Trades: {_totalTrades}",
                $"Profit: {_totalFundingReceived - _totalFundingPaid:F2}", $"Schedule: {_tradePairs.Count} pairs"
            };
            
            row.CreateCells(_grid, cells.ToArray());
            row.DefaultCellStyle.BackColor = System.Drawing.Color.LightBlue;
            _grid.Rows.Add(row);
        }

        private void UpdateStatusRow(int idx)
        {
            if (idx < 0 || _grid == null || idx >= _grid.Rows.Count) return;
            
            var r = _grid.Rows[idx];
            if (r == null || r.Cells == null || r.Cells.Count < 9) return;
            
            r.Cells[2].Value = _positionsOpened ? "Positions Open" : "Waiting";
            r.Cells[5].Value = $"До часа: {60 - DateTime.UtcNow.Minute}мин";
            r.Cells[6].Value = $"Trades: {_totalTrades}";
            r.Cells[7].Value = $"Profit: {_totalFundingReceived - _totalFundingPaid:F2}";
            r.Cells[8].Value = $"Schedule: {_tradePairs.Count} pairs";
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
                var stats = new[]
                {
                    $"TotalTrades={_totalTrades}",
                    $"SuccessfulTrades={_successfulTrades}",
                    $"TotalFundingReceived={_totalFundingReceived}",
                    $"TotalFundingPaid={_totalFundingPaid}",
                    $"NetProfit={_totalFundingReceived - _totalFundingPaid}",
                    $"LastUpdate={DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}"
                };
                File.WriteAllLines(_statsFilePath, stats);
            }
            catch (Exception ex)
            {
                SendLog($"Ошибка сохранения статистики: {ex.Message}", LogMessageType.Error);
            }
        }

        private void LoadStats()
        {
            if (!File.Exists(_statsFilePath)) return;
            
            try
            {
                var lines = File.ReadAllLines(_statsFilePath);
                foreach (var line in lines)
                {
                    var parts = line.Split('=');
                    if (parts.Length != 2) continue;
                    
                    switch (parts[0])
                    {
                        case "TotalTrades": _totalTrades = int.Parse(parts[1]); break;
                        case "SuccessfulTrades": _successfulTrades = int.Parse(parts[1]); break;
                        case "TotalFundingReceived": _totalFundingReceived = decimal.Parse(parts[1]); break;
                        case "TotalFundingPaid": _totalFundingPaid = decimal.Parse(parts[1]); break;
                    }
                }
            }
            catch (Exception ex)
            {
                SendLog($"Ошибка загрузки статистики: {ex.Message}", LogMessageType.Error);
            }
        }

        private void CellValueChangedHandler(object sender, DataGridViewCellEventArgs e)
        {
            SavePairsTable();
        }

        private void ClearOldCacheData()
        {
            try
            {
                TrimFundingCaches();
                SendLog("🧹 Очистка устаревших записей funding-кэша завершена", LogMessageType.System);
            }
            catch (Exception ex)
            {
                SendLog($"⚠️ Ошибка очистки кэша: {ex.Message}", LogMessageType.Error);
            }
        }

        private void TrimFundingCaches()
        {
            lock (_sync)
            {
                var activeCoins = new HashSet<string>(
                    _tradePairs.Select(p => p.SecurityName),
                    StringComparer.OrdinalIgnoreCase);

                foreach (int i in ReadyIndices)
                {
                    foreach (var t in _screeners[i].Tabs ?? Enumerable.Empty<BotTabSimple>())
                    {
                        if (t?.Connector == null || !t.IsConnected || !t.IsReadyToTrade)
                        {
                            continue;
                        }

                        activeCoins.Add(GetBaseCoinName(t.Connector.SecurityName));
                    }
                }

                if (activeCoins.Count == 0)
                {
                    for (int i = 0; i < _fundingCaches.Count; i++)
                    {
                        _fundingCaches[i].Clear();
                        _fundingInfoList[i].Clear();
                    }

                    return;
                }

                for (int i = 0; i < _fundingCaches.Count; i++)
                {
                    foreach (string key in _fundingCaches[i].Keys.ToList())
                    {
                        if (!activeCoins.Contains(key))
                        {
                            _fundingCaches[i].Remove(key);
                            _fundingInfoList[i].Remove(key);
                        }
                    }
                }
            }
        }

        private void UnsubscribeFromEvents()
        {
            try
            {
                SendLog("🔌 Отписка от событий...", LogMessageType.System);
                
                for (int i = 0; i < _screeners.Count; i++)
                {
                    if (_screeners[i] != null)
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
                }
                
                if (_grid != null)
                {
                    _grid.CellValueChanged -= CellValueChangedHandler;
                }
                
                DeleteEvent -= DeleteBot;
                
                SendLog($"✅ Отписка от событий завершена", LogMessageType.System);
            }
            catch (Exception ex)
            {
                SendLog($"⚠️ Ошибка отписки от событий: {ex.Message}", LogMessageType.Error);
            }
        }

        private void DeleteBot() 
        {
            if (_isDisposed) return;
            _isDisposed = true;
            
            SendLog("🛑 Остановка бота и очистка ресурсов...", LogMessageType.System);
            
            UnsubscribeFromEvents();
            
            SaveStats();
            
            lock (_sync)
            {
                _tradePairs.Clear();
                
                for (int i = 0; i < _screeners.Count; i++)
                {
                    _fundingCaches[i].Clear();
                    _fundingInfoList[i].Clear();
                    _tabCaches[i].Clear();
                }
                
                _screeners.Clear();
                _commissionPercents.Clear();
                _isReady.Clear();
                _wasReady.Clear();
            }
            
            if (_host != null && _host.Child != null)
            {
                _host.Child = null;
            }
            _grid = null;
            _host = null;
            
            GC.Collect(2, GCCollectionMode.Forced, true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, true);
            
            var files = new[] { _cacheFilePath, _statsFilePath, $@"Engine\{NameStrategyUniq}_PairsTable.txt" };
            foreach (var f in files)
            {
                if (File.Exists(f)) File.Delete(f);
            }
            
            SendLog($"✅ Бот полностью остановлен и ресурсы освобождены", LogMessageType.System);
        }

        #endregion

        #region Lifecycle

        public override string GetNameStrategyType() => "DynamicCarryTradeBot";
        public override void ShowIndividualSettingsDialog() { }
        private void SendLog(string msg, LogMessageType t) => SendNewLogMessage(msg, t);

        #endregion
    }
}