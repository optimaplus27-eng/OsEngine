/**
ТЕСТЕР НОРМАЛИЗАЦИИ ИМЕН (Normalization Tester)
Для диагностики проблемы сопоставления монет на разных биржах.
*/
using System;
using System.Collections.Generic;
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
    [Bot("NormalizationTester")]
    public class NormalizationTester : BotPanel
    {
        private List<BotTabScreener> _screeners = new List<BotTabScreener>();
        private StrategyParameterString _regime;
        
        // Важно: Эта строка должна совпадать с настройкой в DynamicCarryTradeBot
        private StrategyParameterString _suffixesToStrip;
        
        private Thread _workerThread;
        private volatile bool _stopProcess;

        public NormalizationTester(string name, StartProgram startProgram) : base(name, startProgram)
        {
            if (startProgram == StartProgram.IsOsOptimizer || startProgram == StartProgram.IsTester) return;

            // Создаем 4 скринера (или сколько у вас настроено в OsEngine)
            for (int i = 0; i < 4; i++)
            {
                TabCreate(BotTabType.Screener);
                _screeners.Add(TabsScreener[i]);
            }

            _regime = CreateParameter("Regime", "Off", new[] { "Off", "On" });
            
            // ЗНАЧЕНИЕ ПО УМОЛЧАНИЮ: такое же как в DynamicCarryTradeBot
            _suffixesToStrip = CreateParameter("Suffixes to Strip", ".P, -USDT-SWAP, USDT", "Settings");

            SendNewLogMessage("Normalization Tester initialized. Turn Regime ON to scan.", LogMessageType.System);

            // Запускаем поток проверки
            _workerThread = new Thread(ThreadJob) { IsBackground = true };
            _workerThread.Start();
            DeleteEvent += DeleteBot;
        }

        private void DeleteBot()
        {
            _stopProcess = true;
            DeleteEvent -= DeleteBot;

            if (_workerThread != null && _workerThread.IsAlive)
            {
                _workerThread.Join(TimeSpan.FromSeconds(10));
                _workerThread = null;
            }

            _screeners.Clear();
        }

        private void ThreadJob()
        {
            while (!_stopProcess)
            {
                try
                {
                    if (_regime.ValueString == "On")
                    {
                        ScanTabs();
                    }
                    Thread.Sleep(5000); // Проверка каждые 5 секунд
                }
                catch (Exception ex)
                {
                    SendNewLogMessage(ex.Message, LogMessageType.Error);
                }
            }
        }

        private void ScanTabs()
        {
            SendNewLogMessage("=== SCANNING TABS FOR NORMALIZATION ===", LogMessageType.System);

            // Словарь для отслеживания совпадений: BaseName -> List<TabInfo>
            Dictionary<string, List<TabInfo>> matches = new Dictionary<string, List<TabInfo>>();

            int tabCount = 0;

            // ИСПРАВЛЕНО: Обрабатываем только реально созданные скринеры
            foreach (var screener in _screeners)
            {
                if (screener?.Tabs == null) 
                {
                    SendNewLogMessage($"[Tab {tabCount}] Screener is null - skipping", LogMessageType.Error);
                    tabCount++;
                    continue;
                }

                foreach (var tab in screener.Tabs)
                {
                    if (tab?.Connector == null) 
                    {
                        SendNewLogMessage($"[Tab {tabCount}] Tab or Connector is null - skipping", LogMessageType.Error);
                        continue;
                    }

                    // Получаем данные
                    string rawName = tab.Connector.SecurityName;
                    string baseName = GetBaseCoinName(rawName);

                    // Логируем детально
                    SendNewLogMessage($"[Tab {tabCount}] ({screener.TabName}) RAW: {rawName,-25} -> BASE: {baseName}", LogMessageType.System);

                    // Сохраняем для поиска совпадений
                    if (!string.IsNullOrEmpty(baseName))
                    {
                        if (!matches.ContainsKey(baseName))
                        {
                            matches[baseName] = new List<TabInfo>();
                        }
                        matches[baseName].Add(new TabInfo 
                        { 
                            TabIndex = tabCount, 
                            RawName = rawName,
                            ScreenerName = screener.TabName
                        });
                    }

                    tabCount++;
                }
            }

            // Выводим найденные пары (монеты, которые есть на 2+ вкладках)
            SendNewLogMessage("--- POTENTIAL ARBITRAGE PAIRS ---", LogMessageType.System);
            bool foundAny = false;

            foreach (var pair in matches)
            {
                if (pair.Value.Count >= 2)
                {
                    foundAny = true;
                    string msg = $">>> MATCH FOUND: {pair.Key} ";
                    foreach (var t in pair.Value)
                    {
                        msg += $"| Tab[{t.TabIndex}]({t.RawName}) ";
                    }
                    SendNewLogMessage(msg, LogMessageType.Trade);
                }
            }

            if (!foundAny)
            {
                SendNewLogMessage("--- NO MATCHES FOUND (Need same coin on 2+ tabs) ---", LogMessageType.Error);
            }
            
            SendNewLogMessage($"=== SCANNING COMPLETE. Total tabs processed: {tabCount} ===", LogMessageType.System);
        }

        // ТОЧНАЯ КОПИЯ логики из DynamicCarryTradeBot
        private string GetBaseCoinName(string securityName)
        {
            if (string.IsNullOrEmpty(securityName)) return securityName;

            string name = securityName;
            string inputSuffixes = _suffixesToStrip.ValueString;

            if (string.IsNullOrEmpty(inputSuffixes)) return name;

            string[] suffixes = inputSuffixes.Split(',');
            // Сортируем по длине убывание
            Array.Sort(suffixes, (a, b) => b.Length.CompareTo(a.Length));

            foreach (string suffix in suffixes)
            {
                string s = suffix.Trim();
                if (!string.IsNullOrEmpty(s))
                {
                    name = name.Replace(s, "");
                }
            }

            // Очистка разделителей в конце
            name = name.TrimEnd('-', '_', '.', '/');

            return name;
        }

        public override string GetNameStrategyType()
        {
            return "NormalizationTester";
        }

        public override void ShowIndividualSettingsDialog() { }

        private class TabInfo
        {
            public int TabIndex { get; set; }
            public string RawName { get; set; }
            public string ScreenerName { get; set; }
        }
    }
}