using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Forms;
using System.Windows.Forms.Integration;
using OsEngine;
using OsEngine.Entity;
using OsEngine.Logging;
using OsEngine.OsTrader.Panels;
using OsEngine.OsTrader.Panels.Tab;

namespace OsEngine.Robots.Arbitrage
{
    /// <summary>
    /// WinForms UI: вкладки Coin Connect и Signal Carry Pairs.
    /// </summary>
    internal sealed class FundingSignalCarryTradeUi
    {
        private const int ConnectionsTableLargeThreshold = 200;
        private static readonly TimeSpan ConnectionsTableFastRefreshInterval = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan ConnectionsTableSlowRefreshInterval = TimeSpan.FromSeconds(60);
        private const string ConnectColumnName = "Connect";

        private readonly FundingSignalCarryTradeBot _bot;
        private readonly FundingSignalBotSharedState _shared;
        private readonly FundingSignalConnectionManager _connections;

        private DataGridView _grid;
        private WindowsFormsHost _host;
        private DataGridView _connectionsGrid;
        private WindowsFormsHost _connectionsHost;
        private bool _suppressConnectionsGridUpdate;
        private DateTime _lastConnectionsTableUpdateUtc = DateTime.MinValue;

        public FundingSignalCarryTradeUi(
            FundingSignalCarryTradeBot bot,
            FundingSignalBotSharedState shared,
            FundingSignalConnectionManager connections)
        {
            _bot = bot;
            _shared = shared;
            _connections = connections;
        }

        public void CreateServiceTable()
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
                _bot.ParamGuiSettings.CreateCustomTab("Signal Carry Pairs").AddChildren(_host);
            }
            catch (Exception ex)
            {
                _bot.SendBotLog($"Ошибка создания таблицы: {ex.Message}", LogMessageType.Error);
            }
        }

        public void CreateConnectionsTable()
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
                _bot.ParamGuiSettings.CreateCustomTab("Coin Connect").AddChildren(_connectionsHost);
                UpdateConnectionsTable(force: true);
            }
            catch (Exception ex)
            {
                _bot.SendBotLog($"Ошибка создания таблицы Connect: {ex.Message}", LogMessageType.Error);
            }
        }

        public void UpdateConnectionsTableIfDue()
        {
            if ((DateTime.UtcNow - _lastConnectionsTableUpdateUtc) < GetConnectionsTableRefreshInterval())
            {
                return;
            }

            UpdateConnectionsTable(force: true);
        }

        public void UpdateConnectionsTable(bool force = false)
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

        public void UpdatePairsTable()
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
                foreach (var p in _shared.TradePairs.Where(x => x.IsActive))
                {
                    var row = new DataGridViewRow();
                    row.CreateCells(_grid,
                        p.SecurityName,
                        _shared.State.ToString(),
                        p.HasOpenPosition ? "Open" : "Closed",
                        p.LongExName,
                        p.ShortExName,
                        p.EstimatedPnl.ToString("F3"),
                        p.NextFundingTimeLong.ToString("HH:mm:ss"),
                        _shared.ActiveSignalCreatedAt,
                        p.UniqueComment);
                    row.DefaultCellStyle.BackColor = p.HasOpenPosition ? System.Drawing.Color.LightGreen : System.Drawing.Color.White;
                    _grid.Rows.Add(row);
                }

                var statusRow = new DataGridViewRow();
                statusRow.CreateCells(_grid,
                    "STATUS",
                    _shared.State.ToString(),
                    _shared.PositionsOpened ? "Open" : "Waiting",
                    $"Connected tabs: {_shared.ConnectedTabs.Count}",
                    $"Version: {FundingSignalBotVersion.Version}",
                    $"Trades: {_shared.TotalTrades}",
                    $"Success: {_shared.SuccessfulTrades}",
                    _bot.Regime.ValueString,
                    _bot.SignalsPath.ValueString);
                statusRow.DefaultCellStyle.BackColor = System.Drawing.Color.LightBlue;
                _grid.Rows.Add(statusRow);
            }
            catch (Exception ex)
            {
                _bot.SendBotLog($"Ошибка таблицы: {ex.Message}", LogMessageType.Error);
            }
        }

        public void ClearUiGridRows()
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

        public void DisposeUi()
        {
            if (_connectionsGrid != null)
            {
                _connectionsGrid.CellValueChanged -= OnConnectionsCellValueChanged;
            }

            if (_host != null && _host.Child != null)
            {
                _host.Child = null;
            }

            if (_connectionsHost?.Child != null)
            {
                _connectionsHost.Child = null;
            }

            _grid = null;
            _host = null;
            _connectionsGrid = null;
            _connectionsHost = null;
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

        private TimeSpan GetConnectionsTableRefreshInterval()
        {
            return _connections.CountScreenerTabs() > ConnectionsTableLargeThreshold
                ? ConnectionsTableSlowRefreshInterval
                : ConnectionsTableFastRefreshInterval;
        }

        private bool TryUpdateConnectionsTableIncremental(int connectColumnIndex)
        {
            if (_connectionsGrid == null || _connections.CountScreenerTabs() <= ConnectionsTableLargeThreshold)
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
                _shared.TradePairs.Where(p => p.IsActive).Select(p => p.SecurityName),
                StringComparer.OrdinalIgnoreCase);
            var allowed = _connections.GetAllowedSignalTabs();
            var seenTabs = new HashSet<BotTabSimple>();

            _connectionsGrid.CellValueChanged -= OnConnectionsCellValueChanged;

            try
            {
                _suppressConnectionsGridUpdate = true;
                _connectionsGrid.SuspendLayout();

                for (int i = 0; i < _bot.Screeners.Count; i++)
                {
                    string exchangeName = _bot.Screeners[i].TabName;
                    foreach (var tab in _connections.SnapshotScreenerTabs(i))
                    {
                        if (tab?.Connector == null)
                        {
                            continue;
                        }

                        seenTabs.Add(tab);
                        string coin = CoinNameNormalizer.GetBaseCoinName(
                            tab.Connector.SecurityName,
                            _bot.SuffixesToStrip.ValueString);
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
                _bot.SendBotLog($"Ошибка инкрементального обновления Connect: {ex.Message}", LogMessageType.Error);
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
                    _shared.TradePairs.Where(p => p.IsActive).Select(p => p.SecurityName),
                    StringComparer.OrdinalIgnoreCase);
                var allowed = _connections.GetAllowedSignalTabs();

                for (int i = 0; i < _bot.Screeners.Count; i++)
                {
                    foreach (var tab in _connections.SnapshotScreenerTabs(i))
                    {
                        if (tab?.Connector == null)
                        {
                            continue;
                        }

                        string coin = CoinNameNormalizer.GetBaseCoinName(
                            tab.Connector.SecurityName,
                            _bot.SuffixesToStrip.ValueString);
                        bool inSignal = signalCoins.Contains(coin) && allowed.Contains(tab);

                        AddConnectionsTableRow(
                            connectColumnIndex,
                            _bot.Screeners[i].TabName,
                            tab,
                            coin,
                            inSignal);
                    }
                }

                _lastConnectionsTableUpdateUtc = DateTime.UtcNow;
            }
            catch (Exception ex)
            {
                _bot.SendBotLog($"Ошибка таблицы Connect: {ex.Message}", LogMessageType.Error);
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
                row.Cells[connectColumnIndex].ReadOnly = _shared.PositionsOpened;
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

                connectCell.ReadOnly = _shared.PositionsOpened;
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
            _connections.OnManualConnectionChanged(tab, connect);
        }
    }
}
