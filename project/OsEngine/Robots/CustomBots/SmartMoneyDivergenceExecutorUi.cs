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

namespace OsEngine.Robots.Arbitrage
{
    /// <summary>
    /// WinForms UI: Signals, Status, Paper Positions, PNL Report.
    /// </summary>
    internal sealed class SmartMoneyDivergenceExecutorUi
    {
        private static readonly Color OsBackDark = Color.FromArgb(17, 18, 23);
        private static readonly Color OsBackLight = Color.FromArgb(21, 26, 30);
        private static readonly Color OsBorder = Color.FromArgb(53, 57, 67);
        private static readonly Color OsTextGray = Color.FromArgb(154, 156, 158);
        private static readonly Color OsTextWhite = Color.FromArgb(238, 239, 255);
        private static readonly Color OsAccent = Color.FromArgb(255, 85, 0);
        private static readonly Color OsHover = Color.FromArgb(30, 36, 42);
        private static readonly Color OsRowOpen = Color.FromArgb(28, 44, 32);
        private static readonly Color OsRowReady = Color.FromArgb(32, 36, 52);

        private readonly SmartMoneyDivergenceExecutorBot _bot;
        private readonly SmartMoneyPnlReportUi _pnlReportUi;
        private DataGridView _paperGrid;
        private WindowsFormsHost _paperHost;
        private DataGridView _signalsGrid;
        private WindowsFormsHost _signalsHost;
        private Label _statusLabel;
        private bool _isDisposed;

        public SmartMoneyDivergenceExecutorUi(SmartMoneyDivergenceExecutorBot bot)
        {
            _bot = bot;
            _pnlReportUi = new SmartMoneyPnlReportUi(bot);
        }

        public void CreateAllTabs()
        {
            CreateSignalsTable();
            CreatePaperPositionsTable();
            _pnlReportUi.CreateTab();
        }

        public void DisposeUi()
        {
            _isDisposed = true;
            _pnlReportUi.DisposeUi();
        }

        public void UpdateAllTables()
        {
            UpdateSignalsTable();
            UpdatePaperPositionsTable();
        }

        private void CreateSignalsTable()
        {
            if (!MainWindow.GetDispatcher.CheckAccess())
            {
                MainWindow.GetDispatcher.Invoke(CreateSignalsTable);
                return;
            }

            try
            {
                _signalsHost = new WindowsFormsHost();
                var container = new TableLayoutPanel
                {
                    Dock = DockStyle.Fill,
                    BackColor = OsBackDark,
                    ColumnCount = 1,
                    RowCount = 2
                };
                container.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                container.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

                _statusLabel = new Label
                {
                    AutoSize = true,
                    Dock = DockStyle.Fill,
                    Font = new Font("Segoe UI", 8.5F),
                    ForeColor = OsTextGray,
                    BackColor = OsBackDark,
                    Padding = new Padding(14, 10, 14, 6)
                };

                _signalsGrid = DataGridFactory.GetDataGridView(
                    DataGridViewSelectionMode.FullRowSelect,
                    DataGridViewAutoSizeRowsMode.AllCellsExceptHeaders);
                BuildSignalsColumns();

                Button refresh = CreateThemeButton("Обновить", (s, e) => UpdateSignalsTable());
                container.Controls.Add(BuildTabHeader(
                    "SIGNALS & STATUS",
                    "Сигналы из CSV, confirm-цикл, regime и reentry cooldown",
                    refresh), 0, 0);
                container.Controls.Add(_signalsGrid, 0, 1);
                _signalsHost.Child = container;
                _bot.ParamGuiSettings.CreateCustomTab("Signals").AddChildren(_signalsHost);
            }
            catch (Exception ex)
            {
                _bot.SendNewLogMessage($"Ошибка создания Signals: {ex.Message}", LogMessageType.Error);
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
                _paperHost = new WindowsFormsHost();
                _paperGrid = DataGridFactory.GetDataGridView(
                    DataGridViewSelectionMode.FullRowSelect,
                    DataGridViewAutoSizeRowsMode.AllCellsExceptHeaders);
                BuildPaperColumns();

                Button refresh = CreateThemeButton("Обновить", (s, e) => UpdatePaperPositionsTable());
                _paperHost.Child = BuildTabContainer(
                    _paperGrid,
                    "PAPER POSITIONS",
                    "Виртуальные single-leg позиции (paper-trading): divergence-сигнал и PNL",
                    refresh);
                _bot.ParamGuiSettings.CreateCustomTab("Paper Positions").AddChildren(_paperHost);
            }
            catch (Exception ex)
            {
                _bot.SendNewLogMessage($"Ошибка создания Paper Positions: {ex.Message}", LogMessageType.Error);
            }
        }

        private void UpdateSignalsTable()
        {
            if (_signalsGrid == null || _statusLabel == null || _isDisposed)
            {
                return;
            }

            if (_signalsGrid.InvokeRequired)
            {
                try { _signalsGrid.BeginInvoke(new Action(UpdateSignalsTable)); }
                catch { }
                return;
            }

            SmartMoneyExecutorStatusSnapshot status = _bot.GetStatusSnapshot();
            List<SmartMoneySignalUiRow> rows = _bot.GetSignalRowsSnapshot();

            _statusLabel.Text =
                $"Regime: {status.Regime} | Paper: {(status.IsPaper ? "on" : "off")} | " +
                $"Positions: {status.OpenPositionCount} | " +
                $"Confirm: {status.ConfirmCycles}/{status.ConfirmRequired} | " +
                $"CSV: {status.FilteredSignalCount}/{status.SignalCount} @ {status.ExchangeFilter} | " +
                $"Reentry blocked: {status.ReentryBlockedCount} | " +
                $"Refetch: {(status.EntryInProgress ? "busy" : "idle")}";

            _signalsGrid.SuspendLayout();
            try
            {
                if (_signalsGrid.Columns.Count == 0)
                {
                    BuildSignalsColumns();
                }

                _signalsGrid.Rows.Clear();
                foreach (SmartMoneySignalUiRow row in rows)
                {
                    var gridRow = new DataGridViewRow();
                    gridRow.CreateCells(
                        _signalsGrid,
                        row.Symbol,
                        row.Exchange,
                        row.Direction,
                        row.CompositeScore.ToString("F2"),
                        row.DivScore.ToString("F2"),
                        $"{row.FundingRate:P3}",
                        row.OiChange24hPct.ToString("F1"),
                        row.ValidUntilUtc.ToString("HH:mm"),
                        row.Status);

                    if (string.Equals(row.Status, "OPEN", StringComparison.OrdinalIgnoreCase))
                    {
                        gridRow.DefaultCellStyle.BackColor = OsRowOpen;
                    }
                    else if (row.Status.StartsWith("CONFIRM", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(row.Status, "READY", StringComparison.OrdinalIgnoreCase))
                    {
                        gridRow.DefaultCellStyle.BackColor = OsRowReady;
                    }

                    gridRow.DefaultCellStyle.ForeColor = OsTextWhite;
                    _signalsGrid.Rows.Add(gridRow);
                }

                if (rows.Count == 0)
                {
                    var empty = new DataGridViewRow();
                    empty.CreateCells(_signalsGrid, "—", "—", "—", "—", "—", "—", "—", "—", "нет сигналов");
                    empty.DefaultCellStyle.ForeColor = OsTextGray;
                    _signalsGrid.Rows.Add(empty);
                }
            }
            finally
            {
                _signalsGrid.ResumeLayout();
            }
        }

        public void UpdatePaperPositionsTable()
        {
            DataGridView grid = _paperGrid;
            if (grid == null || _isDisposed)
            {
                return;
            }

            if (grid.InvokeRequired)
            {
                try { grid.BeginInvoke(new Action(UpdatePaperPositionsTable)); }
                catch { }
                return;
            }

            grid.SuspendLayout();
            try
            {
                if (grid.Columns.Count == 0)
                {
                    BuildPaperColumns();
                }

                grid.Rows.Clear();
                List<SmartMoneyPaperPosition> papers = _bot.GetPaperPositionsSnapshot();
                if (papers.Count == 0)
                {
                    var emptyRow = new DataGridViewRow();
                    emptyRow.CreateCells(grid, "—", "—", "—", "—", "—", "—", "—", "—", "—");
                    emptyRow.DefaultCellStyle.ForeColor = OsTextGray;
                    grid.Rows.Add(emptyRow);
                    return;
                }

                foreach (SmartMoneyPaperPosition paper in papers)
                {
                    decimal pnlPct = _bot.GetPaperPnlPctFor(paper);
                    TimeSpan duration = DateTime.UtcNow - paper.EntryUtc;
                    string side = paper.Direction == SmartMoneyDirection.Short ? "SHORT" : "LONG";

                    var row = new DataGridViewRow();
                    row.CreateCells(
                        grid,
                        paper.Symbol,
                        paper.ExchangeId,
                        side,
                        paper.EntryPrice.ToString("F6"),
                        paper.Volume.ToString("F4"),
                        paper.CompositeScoreAtEntry.ToString("F2"),
                        paper.DivScoreAtEntry.ToString("F2"),
                        $"{pnlPct:F2}%",
                        $"{(int)duration.TotalMinutes} мин");
                    row.DefaultCellStyle.BackColor = OsRowOpen;
                    row.DefaultCellStyle.ForeColor = OsTextWhite;
                    grid.Rows.Add(row);
                }
            }
            finally
            {
                grid.ResumeLayout();
            }
        }

        private Control BuildTabHeader(string title, string description, params Button[] buttons)
        {
            var header = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                BackColor = OsBackDark,
                Padding = new Padding(14, 12, 14, 8)
            };

            header.Controls.Add(new Label
            {
                Text = title,
                AutoSize = true,
                Font = new Font("Segoe UI", 11F, FontStyle.Bold),
                ForeColor = OsAccent,
                Margin = new Padding(2, 0, 0, 2)
            });
            header.Controls.Add(new Label
            {
                Text = description,
                AutoSize = true,
                Font = new Font("Segoe UI", 8.25F),
                ForeColor = OsTextGray,
                Margin = new Padding(2, 0, 0, 6)
            });
            header.Controls.Add(_statusLabel);

            if (buttons != null && buttons.Length > 0)
            {
                var row = new FlowLayoutPanel
                {
                    AutoSize = true,
                    FlowDirection = FlowDirection.LeftToRight,
                    BackColor = OsBackDark
                };
                foreach (Button button in buttons)
                {
                    row.Controls.Add(button);
                }

                header.Controls.Add(row);
            }

            return header;
        }

        private void BuildSignalsColumns()
        {
            _signalsGrid.Columns.Clear();
            foreach (string col in new[]
                     {
                         "Symbol", "Exchange", "Side", "Score", "Div", "Funding", "OI 24h",
                         "Valid", "Status"
                     })
            {
                _signalsGrid.Columns.Add(new DataGridViewColumn
                {
                    CellTemplate = new DataGridViewTextBoxCell(),
                    HeaderText = col,
                    AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill
                });
            }
        }

        private void BuildPaperColumns()
        {
            _paperGrid.Columns.Clear();
            foreach (string col in new[]
                     {
                         "Symbol", "Exchange", "Side", "Entry", "Volume",
                         "Score", "Div", "PnL%", "Duration"
                     })
            {
                _paperGrid.Columns.Add(new DataGridViewColumn
                {
                    CellTemplate = new DataGridViewTextBoxCell(),
                    HeaderText = col,
                    AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill
                });
            }
        }

        private Control BuildTabContainer(Control content, string title, string description, params Button[] buttons)
        {
            var root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                BackColor = OsBackDark,
                ColumnCount = 1,
                RowCount = 2
            };
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            content.Dock = DockStyle.Fill;
            root.Controls.Add(BuildTabHeader(title, description, buttons), 0, 0);
            root.Controls.Add(content, 0, 1);
            return root;
        }

        private static Button CreateThemeButton(string caption, EventHandler onClick)
        {
            var button = new Button
            {
                Text = caption,
                Width = 160,
                Height = 34,
                Margin = new Padding(0, 0, 8, 0),
                Font = new Font("Segoe UI", 9.75F),
                FlatStyle = FlatStyle.Flat,
                BackColor = OsBackLight,
                ForeColor = OsTextWhite
            };
            button.FlatAppearance.BorderColor = OsBorder;
            button.FlatAppearance.MouseOverBackColor = OsHover;
            button.Click += onClick;
            return button;
        }
    }
}
