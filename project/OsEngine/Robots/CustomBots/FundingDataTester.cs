/**
ТЕСТЕР FUNDING ДАННЫХ
Для диагностики получения данных funding из OsEngine
Подключает до 4 бирж и выводит полную информацию о funding.
Монеты из CSV (Signals Path) проверяются в приоритете.
*/
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using OsEngine;
using OsEngine.Entity;
using OsEngine.Logging;
using OsEngine.Market;
using OsEngine.OsTrader.Panels;
using OsEngine.OsTrader.Panels.Attributes;
using OsEngine.OsTrader.Panels.Tab;
using OsEngine.Robots.Arbitrage;

namespace OsEngine.Robots.Tests
{
    [Bot("FundingDataTester")]
    public class FundingDataTester : BotPanel
    {
        private List<BotTabScreener> _screeners = new List<BotTabScreener>();
        private StrategyParameterString _regime;
        private StrategyParameterString _signalsPath;
        private StrategyParameterInt _logIntervalSec;
        private DateTime _lastLogTime = DateTime.MinValue;
        private Thread _workerThread;
        private volatile bool _stopProcess;
        private HashSet<string> _csvCoins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public FundingDataTester(string name, StartProgram startProgram) : base(name, startProgram)
        {
            if (startProgram == StartProgram.IsOsOptimizer || startProgram == StartProgram.IsTester)
            {
                return;
            }

            for (int i = 0; i < 4; i++)
            {
                TabCreate(BotTabType.Screener);
                _screeners.Add(TabsScreener[i]);
            }

            _regime = CreateParameter("Regime", "Off", new string[] { "Off", "On" });
            _signalsPath = CreateParameter(
                "Signals Path",
                @"C:\FundingArbitrageSignalsBot\data\signals\current.csv",
                "Settings");
            _logIntervalSec = CreateParameter("Log Interval (sec)", 10, 1, 300, 1, "Settings");

            SendNewLogMessage("=== FUNDING DATA TESTER STARTED ===", LogMessageType.System);
            SendNewLogMessage("Установите Regime = On, подключите монеты из CSV на 4 Screener", LogMessageType.System);
            SendNewLogMessage($"CSV: {_signalsPath.ValueString}", LogMessageType.System);

            _workerThread = new Thread(ThreadMain) { IsBackground = true };
            _workerThread.Start();
            DeleteEvent += DeleteBot;
        }

        private void ThreadMain()
        {
            while (!_stopProcess)
            {
                try
                {
                    if (_regime.ValueString == "On")
                    {
                        if ((DateTime.Now - _lastLogTime).TotalSeconds >= _logIntervalSec.ValueInt)
                        {
                            ReloadCsvCoins();
                            LogAllFundingData();
                            _lastLogTime = DateTime.Now;
                        }
                    }

                    Thread.Sleep(1000);
                }
                catch (Exception ex)
                {
                    if (!_stopProcess)
                    {
                        SendNewLogMessage(ex.ToString(), LogMessageType.Error);
                    }

                    Thread.Sleep(5000);
                }
            }
        }

        private void ReloadCsvCoins()
        {
            _csvCoins.Clear();
            try
            {
                var records = SignalCsvParser.ParseFile(_signalsPath.ValueString);
                foreach (var record in records)
                {
                    string coin = CoinNameNormalizer.GetBaseCoinFromSignalSymbol(record.Symbol, "USDT, /USDT");
                    if (!string.IsNullOrWhiteSpace(coin))
                    {
                        _csvCoins.Add(coin);
                    }
                }
            }
            catch (Exception ex)
            {
                SendNewLogMessage($"⚠️ CSV load error: {ex.Message}", LogMessageType.Error);
            }
        }

        private void DeleteBot()
        {
            _stopProcess = true;
            DeleteEvent -= DeleteBot;

            if (_workerThread != null && _workerThread.IsAlive)
            {
                _workerThread.Join(TimeSpan.FromSeconds(5));
                _workerThread = null;
            }

            _screeners.Clear();
        }

        private void LogAllFundingData()
        {
            SendNewLogMessage("\n========== FUNDING DATA DUMP ==========", LogMessageType.System);
            SendNewLogMessage($"Time UTC: {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}", LogMessageType.System);
            SendNewLogMessage($"CSV coins ({_csvCoins.Count}): {string.Join(", ", _csvCoins)}", LogMessageType.System);
            SendNewLogMessage("========================================\n", LogMessageType.System);

            int validCount = 0;
            int invalidCount = 0;

            for (int i = 0; i < _screeners.Count; i++)
            {
                var screener = _screeners[i];

                SendNewLogMessage($"\n[SCREENER {i + 1}] {screener.TabName}", LogMessageType.System);
                SendNewLogMessage($"  Tabs count: {screener.Tabs?.Count ?? 0}", LogMessageType.System);

                if (screener.Tabs == null || screener.Tabs.Count == 0)
                {
                    SendNewLogMessage("  ⚠️ No tabs available", LogMessageType.Error);
                    continue;
                }

                var tabsToCheck = SelectTabsForDump(screener.Tabs);

                for (int j = 0; j < tabsToCheck.Count; j++)
                {
                    var tab = tabsToCheck[j];

                    if (tab?.Connector == null)
                    {
                        SendNewLogMessage($"  [{j}] No connector", LogMessageType.Error);
                        continue;
                    }

                    var securityName = tab.Connector.SecurityName;
                    string baseCoin = CoinNameNormalizer.GetBaseCoinName(securityName, "USDT, /USDT");

                    SendNewLogMessage($"\n  [{j}] {securityName} (coin={baseCoin})", LogMessageType.System);
                    SendNewLogMessage($"      Connected: {tab.IsConnected}", LogMessageType.System);
                    SendNewLogMessage($"      Ready: {tab.IsReadyToTrade}", LogMessageType.System);
                    SendNewLogMessage($"      From CSV: {_csvCoins.Contains(baseCoin)}", LogMessageType.System);

                    if (tab.Funding == null)
                    {
                        SendNewLogMessage("      ⚠️ Funding = NULL!", LogMessageType.Error);
                        invalidCount++;
                        continue;
                    }

                    SendNewLogMessage($"      CurrentValue: {tab.Funding.CurrentValue}", LogMessageType.System);
                    SendNewLogMessage($"      NextFundingTime: {tab.Funding.NextFundingTime:O}", LogMessageType.System);
                    SendNewLogMessage($"      NextFundingTime Year: {tab.Funding.NextFundingTime.Year}", LogMessageType.System);
                    SendNewLogMessage($"      FundingIntervalHours: {tab.Funding.FundingIntervalHours}", LogMessageType.System);
                    SendNewLogMessage($"      TimeUpdate: {tab.Funding.TimeUpdate:O}", LogMessageType.System);

                    if (tab.Funding.NextFundingTime.Year > 1970)
                    {
                        var now = DateTime.UtcNow;
                        var timeToNext = tab.Funding.NextFundingTime.ToUniversalTime() - now;

                        SendNewLogMessage($"      Time to funding: {timeToNext.TotalMinutes:F2} min", LogMessageType.System);

                        if (timeToNext.TotalMinutes < 0)
                        {
                            SendNewLogMessage("      ⚠️ WARNING: Funding time is in the PAST!", LogMessageType.Error);
                            invalidCount++;
                        }
                        else
                        {
                            validCount++;
                        }
                    }
                    else
                    {
                        SendNewLogMessage("      ⚠️ WARNING: NextFundingTime is default (1970)!", LogMessageType.Error);
                        invalidCount++;
                    }
                }
            }

            SendNewLogMessage("\n========================================", LogMessageType.System);
            SendNewLogMessage($"SUMMARY: valid={validCount}, invalid={invalidCount}", LogMessageType.System);
            SendNewLogMessage("========== END OF DUMP ==========\n", LogMessageType.System);
        }

        private List<BotTabSimple> SelectTabsForDump(List<BotTabSimple> tabs)
        {
            if (_csvCoins.Count == 0)
            {
                return tabs.Take(5).ToList();
            }

            var matched = tabs
                .Where(t =>
                {
                    if (t?.Connector == null)
                    {
                        return false;
                    }

                    string coin = CoinNameNormalizer.GetBaseCoinName(t.Connector.SecurityName, "USDT, /USDT");
                    return _csvCoins.Contains(coin);
                })
                .ToList();

            return matched.Count > 0 ? matched : tabs.Take(5).ToList();
        }

        public override string GetNameStrategyType()
        {
            return "FundingDataTester";
        }

        public override void ShowIndividualSettingsDialog()
        {
        }
    }
}
