/**
ОТЛАДОЧНЫЙ ТЕСТЕР ДЛЯ КЕРРИ-ТРЕЙДА
На основе логики DynamicCarryTradeBot
Цель: Выявить причину, по которой не открываются сделки
Версия: Исправлена ошибка LogMessageType.Success
*/
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using OsEngine;
using OsEngine.Entity;
using OsEngine.Logging;
using OsEngine.Market;
using OsEngine.OsTrader.Panels;
using OsEngine.OsTrader.Panels.Attributes;
using OsEngine.OsTrader.Panels.Tab;

namespace OsEngine.Robots.Tests
{
    [Bot("CarryTradeDebugTester")]
    public class CarryTradeDebugTester : BotPanel
    {
        #region Fields

        private List<BotTabScreener> _screeners = new List<BotTabScreener>();
        private StrategyParameterInt _screenerCount;
        private List<StrategyParameterDecimal> _commissionPercents;

        // Параметры бота (копия из оригинала для идентичности условий)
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
        private StrategyParameterBool _enableDebugLogs;

        // СПЕЦИАЛЬНЫЙ ПАРАМЕТР ДЛЯ ЗАПУСКА ТЕСТА
        private StrategyParameterBool _enableDiagnosticMode;

        // Funding данные
        private readonly List<Dictionary<string, OsEngine.Entity.Funding>> _fundingCaches = new List<Dictionary<string, OsEngine.Entity.Funding>>();
        private readonly List<Dictionary<string, OsEngine.Entity.Funding>> _fundingInfoList = new List<Dictionary<string, OsEngine.Entity.Funding>>();

        private List<FundingScheduleItem> _fundingSchedule = new List<FundingScheduleItem>();
        private DateTime _lastScheduleUpdate = DateTime.MinValue;

        // Кэши
        private readonly List<Dictionary<string, decimal>> _priceCaches = new List<Dictionary<string, decimal>>();
        private readonly List<Dictionary<string, decimal>> _askCaches = new List<Dictionary<string, decimal>>();
        private readonly List<Dictionary<string, decimal>> _bidCaches = new List<Dictionary<string, decimal>>();
        private readonly List<Dictionary<string, BotTabSimple>> _tabCaches = new List<Dictionary<string, BotTabSimple>>();

        // Состояния
        private readonly List<bool> _isReady = new List<bool>();
        private readonly List<bool> _wasReady = new List<bool>();
        private const int MinConnections = 2;

        private DateTime _lastFundingCheck = DateTime.MinValue;
        private StrategyParameterInt _fundingUpdateIntervalMin;
        private volatile bool _isDisposed;
        private readonly object _sync = new object();

        #endregion

        #region Constructor

        public CarryTradeDebugTester(string name, StartProgram startProgram) : base(name, startProgram)
        {
            if (startProgram is StartProgram.IsOsOptimizer or StartProgram.IsTester) return;

            // Для теста обычно достаточно 2 бирж
            _screenerCount = CreateParameter("Screener Count (for test)", 2, 2, 5, 1, "Settings");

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
                _priceCaches.Add(new Dictionary<string, decimal>());
                _askCaches.Add(new Dictionary<string, decimal>());
                _bidCaches.Add(new Dictionary<string, decimal>());
                _tabCaches.Add(new Dictionary<string, BotTabSimple>());
                _isReady.Add(false);
                _wasReady.Add(false);

                _commissionPercents.Add(CreateParameter($"Commission Ex{i + 1} %", 0.1m, 0m, 1m, 0.01m, "Commissions"));
            }

            InitializeParameters();

            SubscribeCandleEvents(count);

            DeleteEvent += DeleteBot;

            SendLog("=== DEBUG TESTER STARTED ===", LogMessageType.System);
            SendLog("Включите 'Enable Diagnostic Mode' в настройках для запуска проверки", LogMessageType.System);
        }

        #endregion

        #region Parameters

        private void InitializeParameters()
        {
            ParamGuiSettings.Title = "Carry Trade DEBUG Tester";
            ParamGuiSettings.Height = 600;
            ParamGuiSettings.Width = 500;
            const string tab = "Settings";

            _regime = CreateParameter("Regime", "On", new[] { "Off", "On" }, tab); // По умолчанию On для теста
            _minPnlPercent = CreateParameter("Min PNL % (after fees)", 0.02m, 0.01m, 5m, 0.01m, tab);
            _scheduleWindowMinutes = CreateParameter("Schedule Window (min)", 480, 60, 1440, 60, tab);
            _volumeType = CreateParameter("Volume Type", "Contract currency", new[] { "Contracts", "Contract currency", "Deposit percent" }, tab);
            _volume = CreateParameter("Volume", 100m, 0.0001m, 1000000m, 0.0001m, tab);
            _usePaperTrading = CreateParameter("Paper Trading", true, tab);
            _maxPoses = CreateParameter("Max Portfolio Exposure %", 70m, 1m, 100m, 0.1m, tab);
            
            _fundingUpdateIntervalMin = CreateParameter("Funding Update Interval (min)", 10, 1, 60, 1, tab);
            _enableDebugLogs = CreateParameter("Enable Debug Logs", true, tab); // Для тестера всегда true

            // КНОПКА ЗАПУСКА ДИАГНОСТИКИ
            _enableDiagnosticMode = CreateParameter("!!! RUN DIAGNOSTIC !!!", false, "Diagnostic");
        }

        #endregion

        #region Main Logic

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
                }
            }
        }

        private void UnsubscribeFromEvents()
        {
            for (int i = 0; i < _screeners.Count; i++)
            {
                switch (i)
                {
                    case 0: _screeners[i].CandleFinishedEvent -= HandleCandle0; break;
                    case 1: _screeners[i].CandleFinishedEvent -= HandleCandle1; break;
                    case 2: _screeners[i].CandleFinishedEvent -= HandleCandle2; break;
                    case 3: _screeners[i].CandleFinishedEvent -= HandleCandle3; break;
                    case 4: _screeners[i].CandleFinishedEvent -= HandleCandle4; break;
                }
            }

            DeleteEvent -= DeleteBot;
        }

        private void DeleteBot()
        {
            if (_isDisposed)
            {
                return;
            }

            _isDisposed = true;
            UnsubscribeFromEvents();

            lock (_sync)
            {
                _fundingSchedule.Clear();
                for (int i = 0; i < _fundingCaches.Count; i++)
                {
                    _fundingCaches[i].Clear();
                    _fundingInfoList[i].Clear();
                    _tabCaches[i].Clear();
                    _priceCaches[i].Clear();
                    _askCaches[i].Clear();
                    _bidCaches[i].Clear();
                }

                _screeners.Clear();
            }
        }

        private void HandleCandle0(List<Candle> c, BotTabSimple t) => HandleCandle(c, t, 0);
        private void HandleCandle1(List<Candle> c, BotTabSimple t) => HandleCandle(c, t, 1);
        private void HandleCandle2(List<Candle> c, BotTabSimple t) => HandleCandle(c, t, 2);
        private void HandleCandle3(List<Candle> c, BotTabSimple t) => HandleCandle(c, t, 3);
        private void HandleCandle4(List<Candle> c, BotTabSimple t) => HandleCandle(c, t, 4);

        private void HandleCandle(List<Candle> candles, BotTabSimple tab, int idx)
        {
            if (_isDisposed || _regime.ValueString == "Off")
            {
                return;
            }

            // Если включен режим диагностики, запускаем полную проверку
            if (_enableDiagnosticMode.ValueBool)
            {
                RunFullDiagnostic();
                // Выключаем флаг, чтобы не спамить логами на каждую свечу
                // Пользователь должен включать его вручную, когда нужен тест
                //_enableDiagnosticMode.ValueBool = false; 
            }
        }

        private void RunFullDiagnostic()
        {
            SendLog("========================================================", LogMessageType.System);
            SendLog("!!! ЗАПУСК ПОЛНОЙ ДИАГНОСТИКИ !!!", LogMessageType.System);
            SendLog("========================================================", LogMessageType.System);

            // 1. Проверка соединений
            DiagnosticCheckConnections();

            // 2. Обновление Funding
            DiagnosticUpdateFunding();

            // 3. Проверка расписания
            DiagnosticCheckSchedule();

            // 4. Проверка логики открытия (если расписание не пусто)
            if (_fundingSchedule.Count > 0)
            {
                DiagnosticSimulateTradeOpening();
            }
            else
            {
                SendLog(" ТЕСТ ЗАВЕРШЕН: Расписание пусто, проверка сделок невозможна.", LogMessageType.Error);
            }
            
            SendLog("========================================================", LogMessageType.System);
            SendLog("!!! ДИАГНОСТИКА ЗАВЕРШЕНА !!!", LogMessageType.System);
            SendLog("========================================================", LogMessageType.System);
        }

        #endregion

        #region Diagnostic Steps

        private void DiagnosticCheckConnections()
        {
            SendLog("--- ШАГ 1: Проверка подключений ---", LogMessageType.System);
            
            for (int i = 0; i < _screeners.Count; i++)
            {
                var tab = _screeners[i].Tabs?.FirstOrDefault();
                bool isConnected = tab != null && tab.IsConnected;
                bool isReady = tab != null && tab.IsReadyToTrade;
                bool hasConnector = tab != null && tab.Connector != null;

                // Обновляем статус как в оригинальном боте
                _isReady[i] = tab != null && tab.IsReadyToTrade && tab.Connector != null;

                SendLog($"Биржа {i + 1} ({_screeners[i].TabName}):", LogMessageType.System);
                SendLog($"  IsConnected: {isConnected}", LogMessageType.System);
                SendLog($"  IsReadyToTrade: {isReady}", LogMessageType.System);
                SendLog($"  Connector != null: {hasConnector}", LogMessageType.System);
                SendLog($"  ИТОГОВЫЙ СТАТУС (_isReady): {_isReady[i]}", LogMessageType.System);

                if (!_isReady[i])
                {
                    if (!isConnected) SendLog("   ОШИБКА: Биржа не подключена (IsConnected=False).", LogMessageType.Error);
                    else if (!isReady) SendLog("  ❌ ОШИБКА: Биржа не готова к торговле (IsReadyToTrade=False).", LogMessageType.Error);
                    else if (!hasConnector) SendLog("  ❌ ОШИБКА: Отсутствует коннектор (Connector=null).", LogMessageType.Error);
                }
            }

            int readyCount = _isReady.Count(b => b);
            SendLog($"Всего готовых бирж: {readyCount} (Требуется: {MinConnections})", LogMessageType.System);
            
            if (readyCount < MinConnections)
            {
                SendLog("❌ КРИТИЧЕСКАЯ ОШИБКА: Недостаточно подключенных бирж для торговли!", LogMessageType.Error);
            }
        }

        private void DiagnosticUpdateFunding()
        {
            SendLog("--- ШАГ 2: Сбор данных Funding ---", LogMessageType.System);

            // Эмуляция обновления funding для всех табов
            foreach (int i in Enumerable.Range(0, _screeners.Count).Where(i => _isReady[i]))
            {
                foreach (var tab in _screeners[i].Tabs)
                {
                    if (tab?.Connector != null)
                    {
                        string securityName = tab.Connector.SecurityName;
                        
                        // Копируем логику UpdateFundingFromOsEngine
                        if (tab.Funding != null && tab.Funding.NextFundingTime.Year > 1970)
                        {
                            if (!_fundingCaches[i].ContainsKey(securityName))
                            {
                                _fundingCaches[i][securityName] = new OsEngine.Entity.Funding { SecurityNameCode = securityName, TimeUpdate = DateTime.Now };
                            }
                            _fundingCaches[i][securityName].CurrentValue = tab.Funding.CurrentValue;
                            _fundingCaches[i][securityName].NextFundingTime = tab.Funding.NextFundingTime;
                            _fundingCaches[i][securityName].FundingIntervalHours = tab.Funding.FundingIntervalHours;

                            SendLog($"  Получен Funding для {securityName} (Ex {i+1}): Rate={tab.Funding.CurrentValue * 100:F4}%, Next={tab.Funding.NextFundingTime:HH:mm}", LogMessageType.System);
                            
                            // Заполняем info list
                            if (!_fundingInfoList[i].ContainsKey(securityName))
                                _fundingInfoList[i][securityName] = new OsEngine.Entity.Funding();
                            
                            _fundingInfoList[i][securityName].NextFundingTime = tab.Funding.NextFundingTime;
                            _fundingInfoList[i][securityName].FundingIntervalHours = tab.Funding.FundingIntervalHours;

                            // Кэшируем таб
                            _tabCaches[i][securityName] = tab;
                        }
                    }
                }
            }
        }

        private void DiagnosticCheckSchedule()
        {
            SendLog("--- ШАГ 3: Построение расписания (Schedule) ---", LogMessageType.System);

            var now = DateTime.UtcNow;
            _fundingSchedule.Clear();

            var allCoins = GetAllCoins();
            SendLog($"  Найдено уникальных монет: {allCoins.Count}", LogMessageType.System);

            foreach (var coin in allCoins)
            {
                var scheduleItem = new FundingScheduleItem
                {
                    SecurityName = coin,
                    NextFundingTime = DateTime.MaxValue,
                    IntervalHours = 8
                };

                foreach (int i in Enumerable.Range(0, _isReady.Count).Where(i => _isReady[i]))
                {
                    if (_fundingInfoList[i].ContainsKey(coin))
                    {
                        var info = _fundingInfoList[i][coin];
                        if (info.NextFundingTime.Year > 1970)
                        {
                            if (info.NextFundingTime < scheduleItem.NextFundingTime)
                            {
                                scheduleItem.NextFundingTime = info.NextFundingTime;
                                scheduleItem.IntervalHours = info.FundingIntervalHours;
                            }
                        }
                    }
                }

                if (scheduleItem.NextFundingTime.Year > 1970)
                {
                    var minutesToNextFunding = (scheduleItem.NextFundingTime - now).TotalMinutes;
                    int maxWindowMinutes = scheduleItem.IntervalHours > 0 ? scheduleItem.IntervalHours * 60 : _scheduleWindowMinutes.ValueInt;

                    if (minutesToNextFunding >= 0 && minutesToNextFunding <= maxWindowMinutes)
                    {
                        _fundingSchedule.Add(scheduleItem);
                        SendLog($"  ✅ Монета {coin} добавлена в расписание. Funding через {minutesToNextFunding:F0} мин.", LogMessageType.System);
                    }
                    else
                    {
                        SendLog($"  ⏰ Монета {coin} пропущена. Funding через {minutesToNextFunding:F0} мин (за пределами окна {maxWindowMinutes} мин).", LogMessageType.System);
                    }
                }
            }

            SendLog($"  ИТОГО в расписании: {_fundingSchedule.Count} монет.", LogMessageType.System);
        }

        private void DiagnosticSimulateTradeOpening()
        {
            SendLog("--- ШАГ 4: Симуляция поиска пар и расчета PNL ---", LogMessageType.System);

            if (_isReady.Count(b => b) < MinConnections)
            {
                SendLog("  ❌ Прервано: Недостаточно подключенных бирж.", LogMessageType.Error);
                return;
            }

            foreach (var item in _fundingSchedule)
            {
                var coin = item.SecurityName;
                SendLog($"", LogMessageType.System);
                SendLog($"  Анализ монеты: {coin}", LogMessageType.System);

                // Собираем источники (биржи)
                var sources = Enumerable.Range(0, _isReady.Count)
                    .Where(i => _isReady[i])
                    .Where(i => _tabCaches[i].ContainsKey(coin))
                    .Select(i => (
                        i,
                        funding: _fundingCaches[i].ContainsKey(coin) ? _fundingCaches[i][coin].CurrentValue : 0m,
                        price: _priceCaches[i].GetValueOrDefault(coin, 0m) // В тестере цены могут быть 0, если не обновились
                    ))
                    .ToList();

                // Для теста, если цены 0, берем из таба
                for(int k=0; k<sources.Count; k++)
                {
                    if(sources[k].price == 0)
                    {
                        var t = _tabCaches[sources[k].i][coin];
                        if(t != null) sources[k] = (sources[k].i, sources[k].funding, t.PriceBestAsk > 0 ? t.PriceBestAsk : t.CandlesAll.LastOrDefault()?.Close ?? 0);
                    }
                }

                if (sources.Count < 2)
                {
                    SendLog($"    ⛔ Пропуск: Монета {coin} есть менее чем на 2 биржах.", LogMessageType.Error);
                    continue;
                }

                decimal bestPnl = 0m;
                int bestLongIdx = -1;
                int bestShortIdx = -1;

                foreach (var longEx in sources)
                {
                    foreach (var shortEx in sources)
                    {
                        if (longEx.i == shortEx.i) continue;
                        if (longEx.price <= 0 || shortEx.price <= 0) continue;

                        // Расчет PNL с логом
                        var pnlResult = DiagnoseCalculatePairPnlWithFees(coin, longEx.i, shortEx.i, longEx.price, shortEx.price);
                        
                        if (pnlResult.Pnl > bestPnl)
                        {
                            bestPnl = pnlResult.Pnl;
                            bestLongIdx = longEx.i;
                            bestShortIdx = shortEx.i;
                        }
                    }
                }

                if (bestPnl >= _minPnlPercent.ValueDecimal)
                {
                    SendLog($"    ✅ НАЙДЕНА ПАРА! Long: Ex{bestLongIdx + 1}, Short: Ex{bestShortIdx + 1}, PNL: {bestPnl:F3}%", LogMessageType.System);
                    
                    // Проверяем объем
                    var tLong = _tabCaches[bestLongIdx][coin];
                    decimal vol = DiagnoseGetVolume(tLong);
                    SendLog($"    💰 Рассчитанный объем: {vol}", LogMessageType.System);

                    if (vol <= 0)
                    {
                        SendLog($"    ❌ ОШИБКА: Объем равен 0. Проверьте настройки Volume и баланс.", LogMessageType.Error);
                    }
                }
                else
                {
                    SendLog($"     Пропуск: Лучший PNL ({bestPnl:F3}%) меньше минимального ({_minPnlPercent.ValueDecimal}%).", LogMessageType.System);
                }
            }
        }

        #endregion

        #region Diagnostic Helpers

        private (decimal Pnl, string Log) DiagnoseCalculatePairPnlWithFees(string coin, int longExIdx, int shortExIdx, decimal askLong, decimal bidShort)
        {
            var bidLong = _bidCaches[longExIdx].GetValueOrDefault(coin, askLong); // Fallback
            var askShort = _askCaches[shortExIdx].GetValueOrDefault(coin, bidShort); // Fallback

            decimal commissionLong = _commissionPercents[longExIdx].ValueDecimal / 100m;
            decimal commissionShort = _commissionPercents[shortExIdx].ValueDecimal / 100m;

            decimal fundingLong = _fundingCaches[longExIdx].ContainsKey(coin) ? _fundingCaches[longExIdx][coin].CurrentValue : 0m;
            decimal fundingShort = _fundingCaches[shortExIdx].ContainsKey(coin) ? _fundingCaches[shortExIdx][coin].CurrentValue : 0m;

            decimal fundingProfit = 0m;
            if (fundingLong > 0) fundingProfit = fundingLong * 1 * askLong; // volume = 1 для теста
            else if (fundingShort < 0) fundingProfit = Math.Abs(fundingShort) * 1 * bidShort;

            decimal commissionOpen1 = askLong * 1 * commissionLong;
            decimal commissionOpen2 = bidShort * 1 * commissionShort;
            decimal commissionClose1 = bidLong * 1 * commissionLong;
            decimal commissionClose2 = askShort * 1 * commissionShort;

            decimal totalCommissions = commissionOpen1 + commissionOpen2 + commissionClose1 + commissionClose2;
            decimal totalTrade1 = (askLong + bidLong) * 1;
            decimal netProfit = fundingProfit - totalCommissions;

            decimal pnl = totalTrade1 > 0 ? (netProfit / totalTrade1) * 100m : 0m;

            // Логируем детали расчета
            string details = $"      [Calc] PriceLong={askLong}, PriceShort={bidShort}, FundLong={fundingLong * 100:F4}%, FundShort={fundingShort * 100:F4}%, CommTotal={totalCommissions:F6}, NetProfit={netProfit:F6}, PNL%={pnl:F3}";
            SendLog(details, LogMessageType.System);

            return (pnl, details);
        }

        private decimal DiagnoseGetVolume(BotTabSimple t)
        {
            if (t == null) return 0;

            decimal vol = _volumeType.ValueString switch
            {
                "Contracts" => _volume.ValueDecimal,
                "Contract currency" => _volume.ValueDecimal / (t.PriceBestAsk > 0 ? t.PriceBestAsk : 1m),
                "Deposit percent" => (t.Portfolio?.ValueCurrent ?? 0m) * _volume.ValueDecimal / 100m / (t.PriceBestAsk > 0 ? t.PriceBestAsk : 1m),
                _ => 0m
            };
            return vol;
        }

        private List<string> GetAllCoins()
        {
            var coins = new HashSet<string>();
            foreach (int i in Enumerable.Range(0, _isReady.Count).Where(i => _isReady[i]))
            {
                foreach (var t in _screeners[i].Tabs ?? Enumerable.Empty<BotTabSimple>())
                {
                    if (t != null && t.IsConnected && t.IsReadyToTrade && t.Connector != null)
                    {
                        coins.Add(t.Connector.SecurityName);
                    }
                }
            }
            return coins.ToList();
        }

        #endregion

        #region Lifecycle
        public override string GetNameStrategyType() => "CarryTradeDebugTester";
        public override void ShowIndividualSettingsDialog() { }
        private void SendLog(string msg, LogMessageType t) => SendNewLogMessage(msg, t);
        #endregion

        #region Nested Classes
        
        // Вложенный класс для расписания funding
        private class FundingScheduleItem
        {
            public string SecurityName { get; set; }
            public DateTime NextFundingTime { get; set; }
            public int IntervalHours { get; set; }
            public Dictionary<int, decimal> FundingRates { get; set; } = new Dictionary<int, decimal>();
        }
        
        #endregion
    }
}