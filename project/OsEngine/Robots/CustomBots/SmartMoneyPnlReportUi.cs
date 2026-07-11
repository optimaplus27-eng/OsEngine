using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;
using System.Windows.Forms.Integration;
using OsEngine;
using OsEngine.Entity;
using OsEngine.Logging;

namespace OsEngine.Robots.Arbitrage
{
    internal sealed class SmartMoneyPnlReportUi
    {
        private static readonly Color OsBackDark = Color.FromArgb(17, 18, 23);
        private static readonly Color OsBackLight = Color.FromArgb(21, 26, 30);
        private static readonly Color OsBorder = Color.FromArgb(53, 57, 67);
        private static readonly Color OsTextGray = Color.FromArgb(154, 156, 158);
        private static readonly Color OsTextWhite = Color.FromArgb(238, 239, 255);
        private static readonly Color OsAccent = Color.FromArgb(255, 85, 0);
        private static readonly Color OsPositive = Color.FromArgb(72, 199, 116);
        private static readonly Color OsNegative = Color.FromArgb(232, 93, 93);

        private readonly SmartMoneyDivergenceExecutorBot _bot;
        private WindowsFormsHost _host;
        private SmartMoneyPnlReportForm _openForm;

        public SmartMoneyPnlReportUi(SmartMoneyDivergenceExecutorBot bot)
        {
            _bot = bot;
        }

        public void CreateTab()
        {
            if (!MainWindow.GetDispatcher.CheckAccess())
            {
                MainWindow.GetDispatcher.Invoke(CreateTab);
                return;
            }

            try
            {
                _host = new WindowsFormsHost();
                var panel = new FlowLayoutPanel
                {
                    Dock = DockStyle.Fill,
                    FlowDirection = FlowDirection.TopDown,
                    WrapContents = false,
                    AutoScroll = true,
                    BackColor = OsBackDark,
                    Padding = new Padding(14)
                };

                panel.Controls.Add(CreateLabel("PNL REPORT", new Font("Segoe UI", 11F, FontStyle.Bold), OsAccent));
                panel.Controls.Add(CreateLabel(
                    "Single-leg сделки: закрытые из TradeHistory + открытая позиция",
                    new Font("Segoe UI", 8.25F),
                    OsTextGray));
                panel.Controls.Add(CreateButton("📊 Открыть отчёт", OnOpenReportClick));
                _host.Child = panel;
                _bot.ParamGuiSettings.CreateCustomTab("PNL Report").AddChildren(_host);
            }
            catch (Exception ex)
            {
                _bot.SendNewLogMessage($"Ошибка создания PNL Report: {ex.Message}", LogMessageType.Error);
            }
        }

        public void DisposeUi()
        {
            if (_openForm != null && !_openForm.IsDisposed)
            {
                _openForm.Close();
                _openForm = null;
            }
        }

        private void OnOpenReportClick(object sender, EventArgs e)
        {
            try
            {
                SmartMoneyPnlReportResult report = _bot.BuildPnlReportSnapshot();
                if (_openForm == null || _openForm.IsDisposed)
                {
                    _openForm = new SmartMoneyPnlReportForm(_bot);
                    _openForm.FormClosed += (_, __) => _openForm = null;
                }

                _openForm.ShowReport(report);
                _openForm.BringToFront();
            }
            catch (Exception ex)
            {
                _bot.SendNewLogMessage($"Ошибка PNL Report: {ex.Message}", LogMessageType.Error);
            }
        }

        private static Label CreateLabel(string text, Font font, Color color)
        {
            return new Label
            {
                Text = text,
                AutoSize = true,
                Font = font,
                ForeColor = color,
                BackColor = Color.Transparent,
                Margin = new Padding(2, 0, 0, 8)
            };
        }

        private static Button CreateButton(string text, EventHandler onClick)
        {
            var button = new Button
            {
                Text = text,
                Width = 220,
                Height = 36,
                Margin = new Padding(0, 8, 0, 0),
                FlatStyle = FlatStyle.Flat,
                BackColor = OsBackLight,
                ForeColor = OsTextWhite
            };
            button.FlatAppearance.BorderColor = OsBorder;
            button.Click += onClick;
            return button;
        }
    }

    internal sealed class SmartMoneyPnlReportForm : Form
    {
        private static readonly Color PositiveColor = Color.FromArgb(72, 199, 116);
        private static readonly Color NegativeColor = Color.FromArgb(232, 93, 93);

        private readonly SmartMoneyDivergenceExecutorBot _bot;
        private readonly Label _summaryLabel;
        private readonly DataGridView _grid;

        public SmartMoneyPnlReportForm(SmartMoneyDivergenceExecutorBot bot)
        {
            _bot = bot;
            Text = "Smart Money PNL Report";
            Width = 1100;
            Height = 640;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(17, 18, 23);

            var top = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                Height = 110,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                Padding = new Padding(12),
                BackColor = Color.FromArgb(17, 18, 23)
            };

            _summaryLabel = new Label
            {
                AutoSize = true,
                ForeColor = Color.FromArgb(238, 239, 255),
                Font = new Font("Segoe UI", 9.5F)
            };
            top.Controls.Add(_summaryLabel);

            var export = new Button
            {
                Text = "Экспорт CSV",
                Width = 140,
                Height = 30,
                FlatStyle = FlatStyle.Flat,
                ForeColor = Color.FromArgb(238, 239, 255),
                BackColor = Color.FromArgb(21, 26, 30)
            };
            export.Click += (_, __) => ExportCurrentReport();
            top.Controls.Add(export);

            _grid = DataGridFactory.GetDataGridView(
                DataGridViewSelectionMode.FullRowSelect,
                DataGridViewAutoSizeRowsMode.AllCellsExceptHeaders);
            _grid.Dock = DockStyle.Fill;
            BuildColumns();

            Controls.Add(_grid);
            Controls.Add(top);
        }

        private SmartMoneyPnlReportResult _currentReport;

        public void ShowReport(SmartMoneyPnlReportResult report)
        {
            _currentReport = report;
            SmartMoneyPnlReportSummary s = report?.Summary ?? new SmartMoneyPnlReportSummary();
            _summaryLabel.Text =
                $"Сделок: {s.TotalDeals} (open {s.OpenDeals}, closed {s.ClosedDeals}) | " +
                $"Win rate: {s.WinRatePercent:F1}% | Total PnL: {s.TotalPnlUsdt:F2} USDT | " +
                $"Avg PnL%: {s.AveragePnlPct:F2}% | Avg hold: {s.AverageHoldMinutes:F0} min";

            _grid.Rows.Clear();
            foreach (SmartMoneyPnlReportDeal deal in report?.Deals ?? new List<SmartMoneyPnlReportDeal>())
            {
                var row = new DataGridViewRow();
                row.CreateCells(
                    _grid,
                    deal.IsOpen ? "OPEN" : "CLOSED",
                    deal.Symbol,
                    deal.ExchangeId,
                    deal.Direction,
                    deal.OpenTimeUtc.ToString("yyyy-MM-dd HH:mm"),
                    deal.CloseTimeUtc?.ToString("yyyy-MM-dd HH:mm") ?? "—",
                    $"{deal.HoldMinutes:F0}",
                    deal.Volume.ToString("F4"),
                    deal.EntryPrice.ToString("F4"),
                    deal.ExitPrice.ToString("F4"),
                    $"{deal.PnlPct:F2}%",
                    deal.PnlUsdt.ToString("F2"),
                    deal.CompositeAtEntry.ToString("F2"),
                    deal.ExitReason,
                    deal.IsPaper ? "paper" : "live");
                row.DefaultCellStyle.ForeColor = deal.PnlUsdt >= 0m ? PositiveColor : NegativeColor;
                if (deal.IsOpen)
                {
                    row.DefaultCellStyle.BackColor = Color.FromArgb(28, 44, 32);
                }

                _grid.Rows.Add(row);
            }

            if (!Visible)
            {
                Show();
            }
        }

        private void ExportCurrentReport()
        {
            if (_currentReport?.Deals == null || _currentReport.Deals.Count == 0)
            {
                return;
            }

            string path = Path.Combine(
                SmartMoneyTradeHistoryStore.DefaultDirectory,
                $"smart_money_report_{DateTime.UtcNow:yyyyMMdd_HHmmss}.csv");
            Directory.CreateDirectory(SmartMoneyTradeHistoryStore.DefaultDirectory);

            var sb = new StringBuilder();
            sb.AppendLine("status,symbol,exchange,direction,open_utc,close_utc,hold_min,volume,entry,exit,pnl_pct,pnl_usdt,composite,exit_reason,is_paper");
            foreach (SmartMoneyPnlReportDeal deal in _currentReport.Deals)
            {
                sb.Append(deal.IsOpen ? "OPEN" : "CLOSED").Append(',')
                    .Append(deal.Symbol).Append(',')
                    .Append(deal.ExchangeId).Append(',')
                    .Append(deal.Direction).Append(',')
                    .Append(deal.OpenTimeUtc.ToString("O", CultureInfo.InvariantCulture)).Append(',')
                    .Append(deal.CloseTimeUtc?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
                    .Append(deal.HoldMinutes.ToString(CultureInfo.InvariantCulture)).Append(',')
                    .Append(deal.Volume.ToString(CultureInfo.InvariantCulture)).Append(',')
                    .Append(deal.EntryPrice.ToString(CultureInfo.InvariantCulture)).Append(',')
                    .Append(deal.ExitPrice.ToString(CultureInfo.InvariantCulture)).Append(',')
                    .Append(deal.PnlPct.ToString(CultureInfo.InvariantCulture)).Append(',')
                    .Append(deal.PnlUsdt.ToString(CultureInfo.InvariantCulture)).Append(',')
                    .Append(deal.CompositeAtEntry.ToString(CultureInfo.InvariantCulture)).Append(',')
                    .Append('"').Append((deal.ExitReason ?? string.Empty).Replace("\"", "\"\"")).Append('"').Append(',')
                    .Append(deal.IsPaper ? "1" : "0")
                    .AppendLine();
            }

            File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
            _bot.SendNewLogMessage($"📄 SmartMoney PNL report → {path}", LogMessageType.User);
        }

        private void BuildColumns()
        {
            _grid.Columns.Clear();
            foreach (string col in new[]
                     {
                         "Status", "Symbol", "Exchange", "Side", "Open", "Close", "Hold",
                         "Volume", "Entry", "Exit", "PnL%", "PnL USDT", "Score", "ExitReason", "Mode"
                     })
            {
                _grid.Columns.Add(new DataGridViewColumn
                {
                    CellTemplate = new DataGridViewTextBoxCell(),
                    HeaderText = col,
                    AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill
                });
            }
        }
    }
}
