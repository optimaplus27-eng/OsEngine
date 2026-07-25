using System;
using System.Collections.Generic;
using System.Drawing;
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

        // Фирменная палитра OsEngine (как в DataGridFactory / сканере v140).
        private static readonly Color OsBackDark = Color.FromArgb(17, 18, 23);
        private static readonly Color OsBackLight = Color.FromArgb(21, 26, 30);
        private static readonly Color OsBorder = Color.FromArgb(53, 57, 67);
        private static readonly Color OsTextGray = Color.FromArgb(154, 156, 158);
        private static readonly Color OsTextWhite = Color.FromArgb(238, 239, 255);
        private static readonly Color OsAccent = Color.FromArgb(255, 85, 0);
        private static readonly Color OsHover = Color.FromArgb(30, 36, 42);
        private static readonly Color OsDisabledBorder = Color.FromArgb(40, 42, 48);
        private static readonly Color OsRowOpen = Color.FromArgb(28, 44, 32);

        private readonly List<Button> _themeButtons = new List<Button>();

        private readonly FundingSignalCarryTradeBot _bot;
        private readonly FundingSignalBotSharedState _shared;
        private readonly FundingSignalConnectionManager _connections;

        private DataGridView _grid;
        private WindowsFormsHost _host;
        private DataGridView _connectionsGrid;
        private WindowsFormsHost _connectionsHost;
        private DataGridView _paperPosGrid;
        private WindowsFormsHost _paperPosHost;
        private bool _suppressConnectionsGridUpdate;
        private bool _connectionsTableUpdateRunning;
        private bool _connectionsTableUpdatePending;
        private bool _pairsTableUpdateRunning;
        private DateTime _lastConnectionsTableUpdateUtc = DateTime.MinValue;
        private System.Windows.Forms.Timer _connectionsDebounceTimer;
        private const int ConnectionsTableDebounceMs = 400;

        private sealed class ConnectionsTableRowSnapshot
        {
            public BotTabSimple Tab;
            public string ExchangeName;
            public int ScreenerRow;
            public string Symbol;
            public string Coin;
            public string PairCoin;
            public int OpenLegCount;
            public string OpenLegDetail;
            public string OpenComment;
            public bool InSignal;
            public bool EventsIsOn;
        }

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
                BuildTableColumns();

                Button refresh = CreateThemeButton("Обновить", (s, e) => UpdatePairsTable());
                _host.Child = BuildTabContainer(
                    _grid,
                    "SIGNAL CARRY PAIRS",
                    "Активные пары из CSV-сигнала: статус, ноги, ожидаемый PNL и время ближайшего funding",
                    refresh);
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
                BuildConnectionsTableColumns();
                _connectionsGrid.CellValueChanged += OnConnectionsCellValueChanged;

                Button refresh = CreateThemeButton("Обновить", (s, e) => UpdateConnectionsTable(force: true));
                Button trim = CreateThemeButton(
                    "Trim Screener",
                    (s, e) => _connections.TrimScreenerToActiveCoins());
                Button wakeTabs = CreateThemeButton(
                    "Wake Tabs",
                    (s, e) => _connections.WakeStaleWarmTabs(exchangeFilter: null, forceWake: true));
                _connectionsHost.Child = BuildTabContainer(
                    _connectionsGrid,
                    "COIN CONNECT",
                    "Подключение ног по монетам: галочка Connect включает/выключает вкладку биржи. " +
                    "Select All не нужен — бот добавляет монеты из CSV; лишние вкладки: Trim Screener. " +
                    "Wake Tabs — ReconnectHard на warm-вкладках всех бирж (пустой стакан / force).",
                    refresh,
                    trim,
                    wakeTabs);
                _bot.ParamGuiSettings.CreateCustomTab("Coin Connect").AddChildren(_connectionsHost);
                UpdateConnectionsTable(force: true);
            }
            catch (Exception ex)
            {
                _bot.SendBotLog($"Ошибка создания таблицы Connect: {ex.Message}", LogMessageType.Error);
            }
        }

        public void CreatePaperPositionsTable()
        {
            if (!MainWindow.GetDispatcher.CheckAccess())
            {
                MainWindow.GetDispatcher.Invoke(CreatePaperPositionsTable);
                return;
            }

            try
            {
                _paperPosHost = new WindowsFormsHost();
                _paperPosGrid = DataGridFactory.GetDataGridView(
                    DataGridViewSelectionMode.FullRowSelect,
                    DataGridViewAutoSizeRowsMode.AllCellsExceptHeaders);
                BuildPaperPositionsColumns();

                Button refresh = CreateThemeButton("Обновить", (s, e) => UpdatePaperPositionsTable());
                _paperPosHost.Child = BuildTabContainer(
                    _paperPosGrid,
                    "PAPER POSITIONS",
                    "Виртуальные позиции (paper-trading): открытые carry-пары и их PNL",
                    refresh);
                _bot.ParamGuiSettings.CreateCustomTab("Paper Positions").AddChildren(_paperPosHost);
            }
            catch (Exception ex)
            {
                _bot.SendBotLog($"Ошибка создания таблицы Paper Positions: {ex.Message}", LogMessageType.Error);
            }
        }

        private void BuildPaperPositionsColumns()
        {
            _paperPosGrid.Columns.Clear();
            foreach (var col in new[] { "Coin", "Side", "LongEx", "ShortEx", "EntryLong", "EntryShort", "Volume", "OpenTime", "TargetFunding", "Duration" })
            {
                _paperPosGrid.Columns.Add(new DataGridViewColumn
                {
                    CellTemplate = new DataGridViewTextBoxCell(),
                    HeaderText = col,
                    AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill
                });
            }
        }

        public void UpdatePaperPositionsTable()
        {
            DataGridView grid = _paperPosGrid;
            if (grid == null || _shared.IsDisposed)
            {
                return;
            }

            if (grid.InvokeRequired)
            {
                try
                {
                    grid.BeginInvoke(new Action(UpdatePaperPositionsTable));
                }
                catch
                {
                }
                return;
            }

            DataGridViewAutoSizeRowsMode prevMode = grid.AutoSizeRowsMode;
            grid.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.None;
            grid.SuspendLayout();

            try
            {
                List<CarryTradePair> openPairs;
                lock (_bot.Sync)
                {
                    openPairs = _shared.TradePairs
                        .Where(p => p != null && p.IsActive && p.HasOpenPosition)
                        .ToList();
                }

                if (grid.Columns.Count == 0)
                {
                    BuildPaperPositionsColumns();
                }

                grid.Rows.Clear();
                DateTime now = DateTime.UtcNow;

                foreach (var p in openPairs)
                {
                    TimeSpan duration = p.EntryTime > DateTime.MinValue ? now - p.EntryTime : TimeSpan.Zero;
                    var row = new DataGridViewRow();
                    row.CreateCells(grid,
                        p.SecurityName ?? string.Empty,
                        "LONG/SHORT",
                        p.LongExName ?? string.Empty,
                        p.ShortExName ?? string.Empty,
                        p.EntryPriceLong.ToString("F6"),
                        p.EntryPriceShort.ToString("F6"),
                        p.OpenVolume.ToString("F4"),
                        p.EntryTime.ToString("HH:mm:ss"),
                        p.TargetFundingUtc > DateTime.MinValue ? p.TargetFundingUtc.ToString("HH:mm") : "—",
                        $"{(int)duration.TotalMinutes} мин");
                    row.DefaultCellStyle.BackColor = OsRowOpen;
                    row.DefaultCellStyle.ForeColor = OsTextWhite;
                    grid.Rows.Add(row);
                }

                var summaryRow = new DataGridViewRow();
                summaryRow.CreateCells(grid,
                    $"TOTAL: {openPairs.Count}",
                    _shared.State.ToString(),
                    string.Empty,
                    string.Empty,
                    string.Empty,
                    string.Empty,
                    string.Empty,
                    string.Empty,
                    string.Empty,
                    string.Empty);
                summaryRow.DefaultCellStyle.BackColor = OsHover;
                summaryRow.DefaultCellStyle.ForeColor = OsAccent;
                grid.Rows.Add(summaryRow);
            }
            catch
            {
            }
            finally
            {
                grid.AutoSizeRowsMode = prevMode;
                grid.ResumeLayout();
            }
        }

        public void UpdateConnectionsTableIfDue()
        {
            if ((DateTime.UtcNow - _lastConnectionsTableUpdateUtc) < GetConnectionsTableRefreshInterval())
            {
                return;
            }

            ScheduleConnectionsTableUpdate();
        }

        /// <summary>
        /// Отложенное обновление Connect-таблицы: пакетные Connect/Disconnect сливаются в один rebuild.
        /// </summary>
        public void ScheduleConnectionsTableUpdate()
        {
            if (_shared.IsDisposed || _connectionsGrid == null)
            {
                return;
            }

            if (_connectionsGrid.InvokeRequired)
            {
                try
                {
                    _connectionsGrid.BeginInvoke(new Action(ScheduleConnectionsTableUpdate));
                }
                catch
                {
                    // grid освобождён между проверкой и маршалингом
                }

                return;
            }

            if (_connectionsDebounceTimer == null)
            {
                _connectionsDebounceTimer = new System.Windows.Forms.Timer
                {
                    Interval = ConnectionsTableDebounceMs
                };
                _connectionsDebounceTimer.Tick += (_, __) =>
                {
                    _connectionsDebounceTimer.Stop();
                    UpdateConnectionsTable(force: true);
                };
            }

            _connectionsDebounceTimer.Stop();
            _connectionsDebounceTimer.Start();
        }

        public void UpdateConnectionsTable(bool force = false)
        {
            if (_shared.IsDisposed || _connectionsGrid == null)
            {
                return;
            }

            if (_connectionsGrid.InvokeRequired)
            {
                _connectionsGrid.BeginInvoke(new Action(() => UpdateConnectionsTable(force)));
                return;
            }

            if (_shared.IsDisposed || _connectionsGrid == null)
            {
                return;
            }

            if (_connectionsTableUpdateRunning)
            {
                _connectionsTableUpdatePending = true;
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
            // Локальная копия ссылки: _grid может стать null в DisposeUi между проверками/инвоком.
            DataGridView grid = _grid;
            if (grid == null || _shared.IsDisposed)
            {
                return;
            }

            if (grid.InvokeRequired)
            {
                try
                {
                    grid.BeginInvoke(new Action(UpdatePairsTable));
                }
                catch
                {
                    // grid освобождён между проверкой и маршалингом — игнор.
                }
                return;
            }

            // Защита от переивхода: Rows.Clear()/Add при включённом авторазмере строк
            // прокачивает очередь сообщений и может реентрантно вызвать этот же метод.
            if (_pairsTableUpdateRunning)
            {
                return;
            }

            _pairsTableUpdateRunning = true;

            // Авторазмер строк (AllCellsExceptHeaders) меряет высоту по всем ячейкам на каждый
            // Add/Clear. Во время промежуточного состояния (rows/columns в движении) это роняло
            // DataGridView с "Index out of range" и "Object reference". Глушим на время перестроения.
            DataGridViewAutoSizeRowsMode prevRowsMode = grid.AutoSizeRowsMode;
            grid.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.None;
            grid.SuspendLayout();

            try
            {
                // Снимок под общим локом: TradePairs мутируется потоком бота (Clear/AddRange).
                List<CarryTradePair> activePairs;
                lock (_bot.Sync)
                {
                    activePairs = _shared.TradePairs.Where(x => x != null && x.IsActive).ToList();
                }

                if (grid.Columns.Count == 0)
                {
                    BuildTableColumns();
                }

                grid.Rows.Clear();
                foreach (var p in activePairs)
                {
                    var row = new DataGridViewRow();
                    row.CreateCells(grid,
                        p.SecurityName ?? string.Empty,
                        _shared.State.ToString(),
                        p.HasOpenPosition ? "Open" : "Closed",
                        p.LongExName ?? string.Empty,
                        p.ShortExName ?? string.Empty,
                        p.EstimatedPnl.ToString("F3"),
                        FormatPriorityCell(p) ?? string.Empty,
                        p.PriceLegSpreadPct.ToString("F3"),
                        p.NextFundingTimeLong.ToString("HH:mm:ss"),
                        _shared.ActiveSignalCreatedAt ?? string.Empty,
                        p.UniqueComment ?? string.Empty);
                    row.DefaultCellStyle.BackColor = p.HasOpenPosition ? OsRowOpen : OsBackLight;
                    row.DefaultCellStyle.ForeColor = p.HasOpenPosition ? OsTextWhite : OsTextGray;
                    grid.Rows.Add(row);
                }

                var statusRow = new DataGridViewRow();
                statusRow.CreateCells(grid,
                    "STATUS",
                    _shared.State.ToString(),
                    _shared.PositionsOpened ? "Open" : "Waiting",
                    $"Connected tabs: {_shared.ConnectedTabs.Count}",
                    $"Version: {_bot.ExecutorDisplayVersion}",
                    $"Trades: {_shared.TotalTrades}",
                    $"Success: {_shared.SuccessfulTrades}",
                    _bot.Regime?.ValueString ?? string.Empty,
                    _bot.PriorityMode?.ValueString ?? string.Empty,
                    string.Empty,
                    _bot.SignalsPath?.ValueString ?? string.Empty,
                    string.Empty);
                statusRow.DefaultCellStyle.BackColor = OsHover;
                statusRow.DefaultCellStyle.ForeColor = OsAccent;
                grid.Rows.Add(statusRow);
            }
            catch (Exception ex)
            {
                _bot.SendBotLog($"Ошибка таблицы: {ex.Message}", LogMessageType.Error);
            }
            finally
            {
                grid.AutoSizeRowsMode = prevRowsMode;
                grid.ResumeLayout();
                _pairsTableUpdateRunning = false;
            }

            UpdatePaperPositionsTable();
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
            foreach (Button button in _themeButtons)
            {
                button.MouseEnter -= OnThemeButtonMouseEnter;
                button.MouseLeave -= OnThemeButtonMouseLeave;
                button.EnabledChanged -= OnThemeButtonEnabledChanged;
            }
            _themeButtons.Clear();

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
            _connectionsTableUpdateRunning = false;
            _connectionsTableUpdatePending = false;

            if (_connectionsDebounceTimer != null)
            {
                _connectionsDebounceTimer.Stop();
                _connectionsDebounceTimer.Dispose();
                _connectionsDebounceTimer = null;
            }
        }

        private Control BuildTabContainer(Control content, string title, string description, params Button[] buttons)
        {
            bool hasButtons = buttons != null && buttons.Length > 0;

            var root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                BackColor = OsBackDark,
                ColumnCount = 1,
                RowCount = 2,
                Padding = new Padding(0)
            };
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

            var header = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                BackColor = OsBackDark,
                Padding = new Padding(14, 12, 14, 10)
            };

            header.Controls.Add(CreateThemeLabel(
                title,
                new Font("Segoe UI", 11F, FontStyle.Bold),
                OsAccent,
                new Padding(2, 0, 0, 2)));
            header.Controls.Add(CreateThemeLabel(
                description,
                new Font("Segoe UI", 8.25F, FontStyle.Regular),
                OsTextGray,
                new Padding(2, 0, 0, hasButtons ? 10 : 2)));

            if (hasButtons)
            {
                var buttonsRow = new FlowLayoutPanel
                {
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    FlowDirection = FlowDirection.LeftToRight,
                    WrapContents = false,
                    BackColor = OsBackDark,
                    Margin = new Padding(0)
                };

                foreach (Button button in buttons)
                {
                    buttonsRow.Controls.Add(button);
                }

                header.Controls.Add(buttonsRow);
            }

            content.Dock = DockStyle.Fill;

            root.Controls.Add(header, 0, 0);
            root.Controls.Add(content, 0, 1);
            return root;
        }

        private static Label CreateThemeLabel(string text, Font font, Color color, Padding margin)
        {
            return new Label
            {
                Text = text,
                AutoSize = true,
                Font = font,
                ForeColor = color,
                BackColor = Color.Transparent,
                Margin = margin
            };
        }

        private Button CreateThemeButton(string caption, EventHandler onClick)
        {
            var button = new Button
            {
                Text = caption,
                Width = 160,
                Height = 34,
                Margin = new Padding(0, 0, 8, 0),
                Font = new Font("Segoe UI", 9.75F, FontStyle.Regular),
                TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(12, 0, 0, 0),
                Cursor = Cursors.Hand,
                FlatStyle = FlatStyle.Flat,
                BackColor = OsBackLight,
                ForeColor = OsTextWhite,
                UseVisualStyleBackColor = false
            };
            button.FlatAppearance.BorderSize = 1;
            button.FlatAppearance.BorderColor = OsBorder;
            button.FlatAppearance.MouseOverBackColor = OsHover;
            button.FlatAppearance.MouseDownBackColor = OsAccent;

            button.MouseEnter += OnThemeButtonMouseEnter;
            button.MouseLeave += OnThemeButtonMouseLeave;
            button.EnabledChanged += OnThemeButtonEnabledChanged;
            if (onClick != null)
            {
                button.Click += onClick;
            }

            _themeButtons.Add(button);
            return button;
        }

        private void OnThemeButtonMouseEnter(object sender, EventArgs e)
        {
            if (sender is Button button && button.Enabled)
            {
                button.FlatAppearance.BorderColor = OsAccent;
                button.ForeColor = OsAccent;
            }
        }

        private void OnThemeButtonMouseLeave(object sender, EventArgs e)
        {
            if (sender is Button button)
            {
                button.FlatAppearance.BorderColor = button.Enabled ? OsBorder : OsDisabledBorder;
                button.ForeColor = button.Enabled ? OsTextWhite : OsTextGray;
            }
        }

        private void OnThemeButtonEnabledChanged(object sender, EventArgs e)
        {
            if (sender is not Button button)
            {
                return;
            }

            button.BackColor = button.Enabled ? OsBackLight : OsBackDark;
            button.ForeColor = button.Enabled ? OsTextWhite : OsTextGray;
            button.FlatAppearance.BorderColor = button.Enabled ? OsBorder : OsDisabledBorder;
        }

        private void BuildTableColumns()
        {
            if (_grid == null)
            {
                return;
            }

            _grid.Columns.Clear();
            foreach (var col in new[] { "Coin", "Status", "Position", "LongEx", "ShortEx", "PNL%", "Priority", "Spread%", "NextFunding", "SignalAt", "Comment" })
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
            foreach (string col in new[] { "Exchange", "Row#", "Connector", "PairCoin", "Leg", "Comment", "Signal", "Connect" })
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
            // Полная пересборка надёжнее: инкрементальное обновление ломается при 200+ вкладках Screener.
            return false;
        }

        private void RebuildConnectionsTableFull(int connectColumnIndex)
        {
            if (_connectionsGrid == null)
            {
                return;
            }

            _connectionsTableUpdateRunning = true;
            _connectionsGrid.CellValueChanged -= OnConnectionsCellValueChanged;

            try
            {
                List<ConnectionsTableRowSnapshot> rows = BuildConnectionsTableSnapshot();
                ApplyConnectionsTableSnapshot(rows, connectColumnIndex);
                _lastConnectionsTableUpdateUtc = DateTime.UtcNow;
            }
            catch (Exception ex)
            {
                _bot.SendBotLog($"Ошибка таблицы Connect: {ex.Message}", LogMessageType.Error);
            }
            finally
            {
                _connectionsTableUpdateRunning = false;
                _connectionsGrid.CellValueChanged += OnConnectionsCellValueChanged;

                if (_connectionsTableUpdatePending)
                {
                    _connectionsTableUpdatePending = false;
                    ScheduleConnectionsTableUpdate();
                }
            }
        }

        private List<ConnectionsTableRowSnapshot> BuildConnectionsTableSnapshot()
        {
            var signalCoins = new HashSet<string>(
                _connections.GetActiveTradePairsSnapshot().Select(p => p.SecurityName),
                StringComparer.OrdinalIgnoreCase);
            var allowed = _connections.GetAllowedSignalTabs();
            var rows = new List<ConnectionsTableRowSnapshot>();
            var tabsWithLegRows = new HashSet<BotTabSimple>();

            foreach (JournalLegBinding binding in _connections.SnapshotJournalLegBindings())
            {
                tabsWithLegRows.Add(binding.Tab);
                bool inSignal = signalCoins.Contains(binding.PairCoin) && allowed.Contains(binding.Tab);
                rows.Add(new ConnectionsTableRowSnapshot
                {
                    Tab = binding.Tab,
                    ExchangeName = binding.ScreenerName,
                    ScreenerRow = binding.Row,
                    Symbol = binding.ConnectorSymbol,
                    Coin = binding.PairCoin,
                    PairCoin = binding.PairCoin,
                    OpenLegCount = 1,
                    OpenLegDetail = CarryTradeJournalLegTabPolicy.FormatLegBinding(
                        binding.UniqueComment,
                        binding.PositionNumber),
                    OpenComment = binding.UniqueComment,
                    InSignal = inSignal,
                    EventsIsOn = binding.Tab.EventsIsOn
                });
            }

            for (int i = 0; i < _bot.Screeners.Count; i++)
            {
                string exchangeName = _bot.Screeners[i].TabName;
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
                    int openLegCount = _connections.GetOpenCarryLegCount(tab);
                    bool hasOpenLeg = openLegCount > 0;
                    if (hasOpenLeg && tabsWithLegRows.Contains(tab))
                    {
                        continue;
                    }

                    if (!ShouldShowInConnectTable(inSignal, tab.EventsIsOn) && !hasOpenLeg)
                    {
                        continue;
                    }

                    rows.Add(new ConnectionsTableRowSnapshot
                    {
                        Tab = tab,
                        ExchangeName = exchangeName,
                        ScreenerRow = _connections.FindTabRowIndex(i, tab),
                        Symbol = tab.Connector.SecurityName,
                        Coin = coin,
                        PairCoin = hasOpenLeg ? _connections.DescribeOpenLegCoins(tab) : coin,
                        OpenLegCount = openLegCount,
                        OpenLegDetail = hasOpenLeg
                            ? _connections.DescribeOpenLegCoins(tab)
                            : string.Empty,
                        OpenComment = hasOpenLeg ? _connections.DescribeOpenLegComments(tab) : string.Empty,
                        InSignal = inSignal,
                        EventsIsOn = tab.EventsIsOn
                    });
                }
            }

            return rows;
        }

        private void ApplyConnectionsTableSnapshot(
            List<ConnectionsTableRowSnapshot> rows,
            int connectColumnIndex)
        {
            _suppressConnectionsGridUpdate = true;

            // Глушим авторазмер строк на время перестроения (см. UpdatePairsTable) —
            // иначе промежуточное состояние строк/колонок роняет DataGridView.
            DataGridViewAutoSizeRowsMode prevRowsMode = _connectionsGrid.AutoSizeRowsMode;
            _connectionsGrid.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.None;
            _connectionsGrid.SuspendLayout();

            try
            {
                _connectionsGrid.Rows.Clear();

                foreach (ConnectionsTableRowSnapshot snapshot in rows)
                {
                    AddConnectionsTableRow(connectColumnIndex, snapshot);
                }
            }
            finally
            {
                _connectionsGrid.AutoSizeRowsMode = prevRowsMode;
                _connectionsGrid.ResumeLayout();
                _suppressConnectionsGridUpdate = false;
            }
        }

        private void AddConnectionsTableRow(int connectColumnIndex, ConnectionsTableRowSnapshot snapshot)
        {
            if (_connectionsGrid.Columns.Count < 8)
            {
                return;
            }

            int rowIndex = _connectionsGrid.Rows.Add(
                snapshot.ExchangeName,
                snapshot.ScreenerRow >= 0 ? snapshot.ScreenerRow.ToString() : "?",
                snapshot.Symbol,
                snapshot.PairCoin ?? snapshot.Coin,
                snapshot.OpenLegDetail,
                snapshot.OpenComment,
                snapshot.InSignal ? "CSV" : (snapshot.OpenLegCount > 0 ? "OPEN" : string.Empty),
                snapshot.EventsIsOn);

            if (rowIndex < 0 || rowIndex >= _connectionsGrid.Rows.Count)
            {
                return;
            }

            DataGridViewRow row = _connectionsGrid.Rows[rowIndex];
            row.Tag = snapshot.Tab;
            if (connectColumnIndex >= 0 && connectColumnIndex < row.Cells.Count)
            {
                row.Cells[connectColumnIndex].ReadOnly = _shared.PositionsOpened;
            }
        }

        private static bool ShouldShowInConnectTable(bool inSignal, bool eventsIsOn)
        {
            return inSignal || eventsIsOn;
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
            if (row?.DataGridView != _connectionsGrid ||
                row.Index < 0 ||
                row.Index >= _connectionsGrid.Rows.Count)
            {
                return;
            }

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

        private string FormatPriorityCell(CarryTradePair pair)
        {
            if (_bot.PriorityMode.ValueString == CarryTradeOpenPriorityModes.Pnl)
            {
                return $"PNL {pair.EstimatedPnl:F3}%";
            }

            if (!string.IsNullOrEmpty(pair.OpenPriorityTier))
            {
                return $"{pair.OpenPriorityTier} ({pair.OpenPriorityScore})";
            }

            return pair.OpenPriorityScore.ToString();
        }
    }
}
