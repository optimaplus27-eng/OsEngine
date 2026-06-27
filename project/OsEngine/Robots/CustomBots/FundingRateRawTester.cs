/**
ТЕСТЕР FUNDING RATE - СБОР СЫРЫХ ДАННЫХ
Собирает funding rate со всех вкладок одновременно для сравнения форматов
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
    [Bot("FundingRateRawTester")]
    public class FundingRateRawTester : BotPanel
    {
        private List<BotTabScreener> _screeners = new List<BotTabScreener>();
        private StrategyParameterString _regime;
        private Thread _workerThread;
        private volatile bool _stopProcess;
        private DateTime _lastDumpTime = DateTime.MinValue;

        public FundingRateRawTester(string name, StartProgram startProgram) : base(name, startProgram)
        {
            if (startProgram == StartProgram.IsOsOptimizer || startProgram == StartProgram.IsTester) return;

            // Создаем 4 скринера для 4 бирж
            for (int i = 0; i < 4; i++)
            {
                TabCreate(BotTabType.Screener);
                _screeners.Add(TabsScreener[i]);
            }

            _regime = CreateParameter("Regime", "Off", new[] { "Off", "On" });

            SendNewLogMessage("FundingRateRawTester initialized. Turn Regime ON to start.", LogMessageType.System);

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
                _workerThread.Join(TimeSpan.FromSeconds(15));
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
                        DumpFundingData();
                        _lastDumpTime = DateTime.Now;
                    }
                    Thread.Sleep(10000); // Каждые 10 секунд
                }
                catch (Exception ex)
                {
                    SendNewLogMessage(ex.Message, LogMessageType.Error);
                }
            }
        }

        private void DumpFundingData()
        {
            SendNewLogMessage("========== FUNDING RAW DATA DUMP ==========", LogMessageType.System);
            SendNewLogMessage($"Time: {DateTime.Now:yyyy-MM-dd HH:mm:ss}", LogMessageType.System);
            SendNewLogMessage("========================================", LogMessageType.System);

            for (int i = 0; i < _screeners.Count; i++)
            {
                var screener = _screeners[i];
                if (screener?.Tabs == null) continue;

                SendNewLogMessage($"[SCREENER {i+1}] {screener.TabName}", LogMessageType.System);
                SendNewLogMessage($"  Tabs count: {screener.Tabs.Count}", LogMessageType.System);

                foreach (var tab in screener.Tabs)
                {
                    if (tab?.Connector == null) continue;

                    string coinName = tab.Connector.SecurityName;
                    SendNewLogMessage($"  [{coinName}]", LogMessageType.System);
                    SendNewLogMessage($"    Connected: {tab.IsConnected}", LogMessageType.System);
                    SendNewLogMessage($"    Ready: {tab.IsReadyToTrade}", LogMessageType.System);

                    if (tab.Funding != null)
                    {
                        var funding = tab.Funding;
                        
                        // СЫРЫЕ ДАННЫЕ - без умножения на 100!
                        SendNewLogMessage($"    CurrentValue (RAW): {funding.CurrentValue}", LogMessageType.System);
                        SendNewLogMessage($"    PreviousValue (RAW): {funding.PreviousValue}", LogMessageType.System);
                        SendNewLogMessage($"    MaxFundingRate (RAW): {funding.MaxFundingRate}", LogMessageType.System);
                        SendNewLogMessage($"    MinFundingRate (RAW): {funding.MinFundingRate}", LogMessageType.System);
                        
                        SendNewLogMessage($"    NextFundingTime: {funding.NextFundingTime}", LogMessageType.System);
                        SendNewLogMessage($"    NextFundingTime Year: {funding.NextFundingTime.Year}", LogMessageType.System);
                        SendNewLogMessage($"    FundingIntervalHours: {funding.FundingIntervalHours}", LogMessageType.System);
                        SendNewLogMessage($"    TimeUpdate: {funding.TimeUpdate}", LogMessageType.System);

                        // Для сравнения покажем и "отформатированное" значение
                        SendNewLogMessage($"    CurrentValue * 100: {funding.CurrentValue * 100:F6}%", LogMessageType.System);
                        
                        // Проверка на валидность
                        if (funding.NextFundingTime.Year <= 1970)
                        {
                            SendNewLogMessage($"    ⚠️ WARNING: NextFundingTime is default (1970)!", LogMessageType.Error);
                        }
                    }
                    else
                    {
                        SendNewLogMessage($"    ⚠️ WARNING: Funding is NULL!", LogMessageType.Error);
                    }
                }
            }

            SendNewLogMessage("========== END OF DUMP ==========", LogMessageType.System);
        }

        public override string GetNameStrategyType()
        {
            return "FundingRateRawTester";
        }

        public override void ShowIndividualSettingsDialog() { }
    }
}