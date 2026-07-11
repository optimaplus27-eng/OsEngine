/**
 * OsTrader-адаптер для ManagerBot: сбор экземпляров ботов из BotStation.
 * Testable-логика — в ManagerBotSupportCore.cs.
 */
using System.Collections.Generic;
using OsEngine.Market;
using OsEngine.OsTrader.Panels;

namespace OsEngine.Robots.Management
{
    /// <summary>
    /// Сбор краткого отчёта по carry-trade ботам (экземпляры из OsTrader + логи Engine).
    /// </summary>
    public static class ManagerBotsReportCollector
    {
        public static ManagerBotsReportSnapshot Collect()
        {
            var instances = new List<ManagerBotInstanceDescriptor>();
            List<BotPanel> panels = ServerMaster.GetAllBotsFromBotStation();
            if (panels != null)
            {
                for (int i = 0; i < panels.Count; i++)
                {
                    BotPanel panel = panels[i];
                    if (panel == null)
                    {
                        continue;
                    }

                    instances.Add(new ManagerBotInstanceDescriptor
                    {
                        InstanceName = panel.NameStrategyUniq ?? string.Empty,
                        BotType = panel.GetNameStrategyType() ?? string.Empty
                    });
                }
            }

            return ManagerBotsReportCollectorCore.BuildSnapshot(
                ManagerBotsReportCollectorCore.ResolveEngineDir(),
                instances);
        }
    }
}
