/*
 * Your rights to use code governed by this license https://github.com/AlexWan/OsEngine/blob/master/LICENSE
 * Ваши права на использование кода регулируются данной лицензией http://o-s-a.net/doc/license_simple_engine.pdf
*/

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using OsEngine.Entity;
using OsEngine.Market;
using OsEngine.Market.Servers;

namespace OsEngine.MCP.Modules
{
    /// <summary>
    /// Live-снимок подключённых бирж OsEngine для MCP health-check.
    /// </summary>
    public sealed class ServerHealthSnapshot
    {
        public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;

        public List<ServerHealthRow> Servers { get; } = new List<ServerHealthRow>();

        public int ConnectedCount => Servers.Count(s => s.IsConnected);

        public int DisconnectedCount => Servers.Count - ConnectedCount;

        public string Fingerprint =>
            string.Join("|", Servers
                .OrderBy(s => s.Type, StringComparer.OrdinalIgnoreCase)
                .ThenBy(s => s.Number)
                .Select(s => $"{s.Type}#{s.Number}={s.Status}"));
    }

    public sealed class ServerHealthRow
    {
        public string Type { get; set; } = string.Empty;

        public int Number { get; set; }

        public string Name { get; set; } = string.Empty;

        public string Status { get; set; } = string.Empty;

        public bool IsConnected { get; set; }

        public int PortfolioCount { get; set; }

        public decimal ValueCurrent { get; set; }

        public int OpenPositions { get; set; }
    }

    /// <summary>
    /// Сбор статуса бирж из ServerMaster (как вкладка «Портфель» / ServerMasterPortfoliosPainter).
    /// </summary>
    public static class ServerHealthCollector
    {
        public static ServerHealthSnapshot Collect()
        {
            var snapshot = new ServerHealthSnapshot
            {
                TimestampUtc = DateTime.UtcNow
            };

            List<AServer> servers = ServerMaster.GetAServers();
            if (servers == null || servers.Count == 0)
            {
                return snapshot;
            }

            foreach (AServer server in servers)
            {
                if (server == null)
                {
                    continue;
                }

                var row = new ServerHealthRow
                {
                    Type = server.ServerType.ToString(),
                    Number = server.ServerNum,
                    Name = server.ServerNameAndPrefix ?? string.Empty,
                    Status = server.ServerStatus.ToString(),
                    IsConnected = server.ServerStatus == ServerConnectStatus.Connect
                };

                List<Portfolio> portfolios = server.Portfolios;
                if (portfolios != null)
                {
                    for (int i = 0; i < portfolios.Count; i++)
                    {
                        Portfolio portfolio = portfolios[i];
                        if (portfolio == null || string.Equals(portfolio.Number, "FinamVirtual", StringComparison.Ordinal))
                        {
                            continue;
                        }

                        if (!HasPortfolioData(portfolio))
                        {
                            continue;
                        }

                        row.PortfolioCount++;
                        row.ValueCurrent += portfolio.ValueCurrent;

                        List<PositionOnBoard> positions = portfolio.GetPositionOnBoard();
                        if (positions == null)
                        {
                            continue;
                        }

                        for (int p = 0; p < positions.Count; p++)
                        {
                            if (IsPositionVisible(positions[p]))
                            {
                                row.OpenPositions++;
                            }
                        }
                    }
                }

                snapshot.Servers.Add(row);
            }

            snapshot.Servers.Sort((a, b) =>
            {
                int byType = string.Compare(a.Type, b.Type, StringComparison.OrdinalIgnoreCase);
                return byType != 0 ? byType : a.Number.CompareTo(b.Number);
            });

            return snapshot;
        }

        public static object ToApiPayload(ServerHealthSnapshot snapshot)
        {
            if (snapshot == null)
            {
                return new
                {
                    timestampUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                    connected = 0,
                    disconnected = 0,
                    servers = Array.Empty<object>()
                };
            }

            return new
            {
                timestampUtc = snapshot.TimestampUtc.ToString("o", CultureInfo.InvariantCulture),
                connected = snapshot.ConnectedCount,
                disconnected = snapshot.DisconnectedCount,
                servers = snapshot.Servers.Select(s => new
                {
                    type = s.Type,
                    number = s.Number,
                    name = s.Name,
                    status = s.Status,
                    isConnected = s.IsConnected,
                    portfolioCount = s.PortfolioCount,
                    valueCurrent = s.ValueCurrent,
                    openPositions = s.OpenPositions
                }).ToList()
            };
        }

        private static bool HasPortfolioData(Portfolio portfolio)
        {
            if (portfolio.ValueBegin != 0m || portfolio.ValueCurrent != 0m || portfolio.ValueBlocked != 0m)
            {
                return true;
            }

            List<PositionOnBoard> positions = portfolio.GetPositionOnBoard();
            if (positions == null)
            {
                return false;
            }

            for (int i = 0; i < positions.Count; i++)
            {
                if (IsPositionVisible(positions[i]))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsPositionVisible(PositionOnBoard position)
        {
            if (position == null)
            {
                return false;
            }

            return position.ValueBegin != 0m
                || position.ValueCurrent != 0m
                || position.ValueBlocked != 0m;
        }
    }
}
