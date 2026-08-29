/**
 * OsTrader-адаптер для ManagerBot: сбор экземпляров ботов из BotStation.
 * Testable-логика — в ManagerBotSupportCore.cs.
 */
using System;
using System.Collections.Generic;
using OsEngine.Entity;
using OsEngine.Market;
using OsEngine.OsTrader.Panels;

namespace OsEngine.Robots.Management
{
    /// <summary>
    /// Счётчик живых ног по журналам всех ботов (Open / Opening / Closing).
    /// </summary>
    public static class ManagerLivePositionCounter
    {
        public static int Count()
        {
            var states = new List<string>();
            try
            {
                List<BotPanel> panels = ServerMaster.GetAllBotsFromBotStation();
                if (panels == null)
                {
                    return 0;
                }

                for (int i = 0; i < panels.Count; i++)
                {
                    BotPanel panel = panels[i];
                    if (panel == null)
                    {
                        continue;
                    }

                    List<OsEngine.Journal.Journal> journals;
                    try
                    {
                        journals = panel.GetJournals();
                    }
                    catch
                    {
                        continue;
                    }

                    if (journals == null)
                    {
                        continue;
                    }

                    for (int j = 0; j < journals.Count; j++)
                    {
                        OsEngine.Journal.Journal journal = journals[j];
                        List<Position> open;
                        try
                        {
                            open = journal?.OpenPositions;
                        }
                        catch
                        {
                            continue;
                        }

                        if (open == null)
                        {
                            continue;
                        }

                        for (int k = 0; k < open.Count; k++)
                        {
                            Position pos = open[k];
                            if (pos == null)
                            {
                                continue;
                            }

                            states.Add(pos.State.ToString());
                        }
                    }
                }
            }
            catch
            {
                return 0;
            }

            return ManagerPlannedRestartLogic.CountLiveFromStates(states);
        }
    }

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
