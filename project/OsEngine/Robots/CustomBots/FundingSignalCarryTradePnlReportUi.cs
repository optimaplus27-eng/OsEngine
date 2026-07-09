using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;
using System.Windows.Forms.DataVisualization.Charting;
using System.Windows.Forms.Integration;
using OsEngine;
using OsEngine.Logging;
using OsEngine.OsTrader.Panels;

namespace OsEngine.Robots.Arbitrage
{
    /// <summary>
    /// Вкладка PNL Report + окно отчёта (таблицы, диаграммы, CSV).
    /// </summary>
    internal sealed class FundingSignalCarryTradePnlReportUi
    {
        private static readonly Color OsBackDark = Color.FromArgb(17, 18, 23);
        private static readonly Color OsBackLight = Color.FromArgb(21, 26, 30);
        private static readonly Color OsBorder = Color.FromArgb(53, 57, 67);
        private static readonly Color OsTextGray = Color.FromArgb(154, 156, 158);
        private static readonly Color OsTextWhite = Color.FromArgb(238, 239, 255);
        private static readonly Color OsAccent = Color.FromArgb(255, 85, 0);
        private static readonly Color OsPositive = Color.FromArgb(72, 199, 116);
        private static readonly Color OsNegative = Color.FromArgb(232, 93, 93);

        private readonly FundingSignalCarryTradePNLBot _bot;
        private WindowsFormsHost _host;
        private CarryTradePnlReportForm _openForm;

        public FundingSignalCarryTradePnlReportUi(FundingSignalCarryTradePNLBot bot)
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

                panel.Controls.Add(CreateLabel(
                    "PNL REPORT",
                    new Font("Segoe UI", 11F, FontStyle.Bold),
                    OsAccent,
                    new Padding(2, 0, 0, 2)));
                panel.Controls.Add(CreateLabel(
                    "Аналитика carry-сделок: открытые и закрытые позиции, группировки и диаграммы",
                    new Font("Segoe UI", 8.25F),
                    OsTextGray,
                    new Padding(2, 0, 0, 12)));

                Button open = CreateButton("📊 Открыть отчёт", OnOpenReportClick);
                panel.Controls.Add(open);
                _host.Child = panel;
                _bot.ParamGuiSettings.CreateCustomTab("PNL Report").AddChildren(_host);
            }
            catch (Exception ex)
            {
                _bot.SendBotLog($"Ошибка создания вкладки PNL Report: {ex.Message}", LogMessageType.Error);
            }
        }

        public void DisposeUi()
        {
            if (!MainWindow.GetDispatcher.CheckAccess())
            {
                MainWindow.GetDispatcher.Invoke(DisposeUi);
                return;
            }

            if (_openForm != null && !_openForm.IsDisposed)
            {
                _openForm.FormClosed -= OnReportFormClosed;
                _openForm.Close();
                _openForm.Dispose();
            }

            _openForm = null;

            if (_host?.Child != null)
            {
                _host.Child = null;
            }

            _host = null;
        }

        private void OnOpenReportClick(object sender, EventArgs e)
        {
            try
            {
                if (_openForm != null && !_openForm.IsDisposed)
                {
                    _openForm.BringToFront();
                    _openForm.Focus();
                    return;
                }

                _openForm = new CarryTradePnlReportForm(_bot);
                _openForm.FormClosed += OnReportFormClosed;
                _openForm.Show();
            }
            catch (Exception ex)
            {
                _bot.SendBotLog($"Ошибка открытия PNL Report: {ex.Message}", LogMessageType.Error);
            }
        }

        private void OnReportFormClosed(object sender, FormClosedEventArgs e)
        {
            if (sender is CarryTradePnlReportForm form && !form.IsDisposed)
            {
                form.FormClosed -= OnReportFormClosed;
                form.Dispose();
            }

            _openForm = null;
        }

        private static Label CreateLabel(string text, Font font, Color color, Padding margin) =>
            new Label
            {
                Text = text,
                AutoSize = true,
                Font = font,
                ForeColor = color,
                BackColor = Color.Transparent,
                Margin = margin
            };

        private Button CreateButton(string text, EventHandler onClick)
        {
            var button = new Button
            {
                Text = text,
                Width = 280,
                Height = 38,
                Margin = new Padding(0, 0, 0, 8),
                Font = new Font("Segoe UI", 9.75F),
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
            button.Click += onClick;
            button.MouseEnter += (_, __) =>
            {
                button.ForeColor = OsAccent;
                button.FlatAppearance.BorderColor = OsAccent;
            };
            button.MouseLeave += (_, __) =>
            {
                button.ForeColor = OsTextWhite;
                button.FlatAppearance.BorderColor = OsBorder;
            };
            return button;
        }
    }

    internal sealed class CarryTradePnlReportForm : Form
    {
        private readonly FundingSignalCarryTradePNLBot _bot;

        private DateTimePicker _dateFrom;
        private DateTimePicker _dateTo;
        private ComboBox _dateBasis;
        private ComboBox _pnlFilter;
        private ComboBox _coinFilter;
        private CheckBox _includeOpen;
        private CheckBox _includeClosed;

        private readonly List<Label> _kpiLabels = new List<Label>();
        private DataGridView _dealsGrid;
        private TabControl _groupTabs;
        private TabControl _chartTabs;
        private ListBox _conclusionsList;
        private ListBox _recommendationsList;

        private CarryTradePnlReportResult _current;

        public CarryTradePnlReportForm(FundingSignalCarryTradePNLBot bot)
        {
            _bot = bot;
            InitializeForm();
            RefreshReport();
        }

        private void InitializeForm()
        {
            Text = "PNL Report — FundingSignalCarryTradePNLBot";
            Size = new Size(1280, 860);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(17, 18, 23);
            Font = new Font("Segoe UI", 9F);

            var root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 5,
                BackColor = Color.FromArgb(17, 18, 23),
                Padding = new Padding(8)
            };
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 92));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 72));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 55));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 35));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 110));

            root.Controls.Add(BuildFilterPanel(), 0, 0);
            root.Controls.Add(BuildKpiPanel(), 0, 1);
            root.Controls.Add(BuildMainTabs(), 0, 2);
            root.Controls.Add(BuildChartTabs(), 0, 3);
            root.Controls.Add(BuildInsightsPanel(), 0, 4);
            Controls.Add(root);
        }

        private Control BuildFilterPanel()
        {
            var panel = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(21, 26, 30) };
            var flow = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true,
                Padding = new Padding(8),
                BackColor = Color.FromArgb(21, 26, 30)
            };

            CarryTradePnlReportFilter defaults = CarryTradePnlReportCollector.CreateDefaultFilter();
            _dateFrom = CreateDatePicker(defaults.FromUtc);
            _dateTo = CreateDatePicker(defaults.ToUtc);
            _dateBasis = CreateCombo(new[] { "Дата закрытия", "Дата открытия" }, 0);
            _pnlFilter = CreateCombo(new[] { "PNL: любой", "PNL > 0", "PNL < 0" }, 0);
            _coinFilter = CreateCombo(new[] { "Монета: любая" }, 0);
            _includeOpen = CreateCheck("Открытые", true);
            _includeClosed = CreateCheck("Закрытые", true);

            flow.Controls.Add(Wrap("С:", _dateFrom));
            flow.Controls.Add(Wrap("По:", _dateTo));
            flow.Controls.Add(Wrap("База:", _dateBasis));
            flow.Controls.Add(Wrap("PNL:", _pnlFilter));
            flow.Controls.Add(Wrap("Монета:", _coinFilter));
            flow.Controls.Add(_includeOpen);
            flow.Controls.Add(_includeClosed);

            var apply = CreateActionButton("Применить", (_, __) => RefreshReport());
            var export = CreateActionButton("Экспорт CSV", (_, __) => ExportCsv());
            flow.Controls.Add(apply);
            flow.Controls.Add(export);
            panel.Controls.Add(flow);
            return panel;
        }

        private Control BuildKpiPanel()
        {
            var panel = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true,
                BackColor = Color.FromArgb(17, 18, 23),
                Padding = new Padding(4, 4, 4, 0)
            };

            string[] titles =
            {
                "Сделок", "Win Rate", "Σ PNL", "Σ Trading", "Σ Funding",
                "Avg ROI", "Avg hold", "Avg settl.", "Armed", "Force"
            };
            foreach (string title in titles)
            {
                var lbl = new Label
                {
                    AutoSize = false,
                    Width = 118,
                    Height = 52,
                    Margin = new Padding(4),
                    BackColor = Color.FromArgb(21, 26, 30),
                    ForeColor = Color.FromArgb(238, 239, 255),
                    Font = new Font("Segoe UI", 8.25F),
                    Padding = new Padding(6, 4, 4, 4),
                    Text = title + "\n—"
                };
                _kpiLabels.Add(lbl);
                panel.Controls.Add(lbl);
            }

            return panel;
        }

        private Control BuildMainTabs()
        {
            var tabs = new TabControl { Dock = DockStyle.Fill };
            tabs.TabPages.Add(CreateDealsPage());
            tabs.TabPages.Add(CreateGroupingPage());
            return tabs;
        }

        private TabPage CreateDealsPage()
        {
            var page = new TabPage("Сделки") { BackColor = Color.FromArgb(17, 18, 23) };
            _dealsGrid = CreateGrid();
            _dealsGrid.Columns.AddRange(new[]
            {
                Col("Status", "Статус", 60),
                Col("Coin", "Монета", 70),
                Col("LongEx", "Long", 90),
                Col("ShortEx", "Short", 90),
                Col("OpenUtc", "Открытие UTC", 130),
                Col("CloseUtc", "Закрытие UTC", 130),
                Col("Hold", "Hold", 60),
                Col("EntryPnl", "PNL вход %", 80),
                Col("PnlTrading", "PNL trade", 80),
                Col("PnlFunding", "PNL fund", 80),
                Col("PnlTotal", "PNL итого", 80),
                Col("Roi", "ROI %", 70),
                Col("Settlements", "Settl.", 55),
                Col("ExitKind", "Выход", 90),
                Col("Justification", "Вход", 80),
                Col("Comment", "Comment", 180)
            });
            page.Controls.Add(_dealsGrid);
            return page;
        }

        private TabPage CreateGroupingPage()
        {
            var page = new TabPage("Группировки") { BackColor = Color.FromArgb(17, 18, 23) };
            _groupTabs = new TabControl { Dock = DockStyle.Fill };
            _groupTabs.TabPages.Add(WrapGroupGrid("По монетам"));
            _groupTabs.TabPages.Add(WrapGroupGrid("По long-бирже"));
            _groupTabs.TabPages.Add(WrapGroupGrid("По short-бирже"));
            _groupTabs.TabPages.Add(WrapGroupGrid("По паре бирж"));
            _groupTabs.TabPages.Add(WrapGroupGrid("По причине выхода"));
            page.Controls.Add(_groupTabs);
            return page;
        }

        private static TabPage WrapGroupGrid(string title)
        {
            var page = new TabPage(title);
            var grid = CreateGrid();
            grid.Name = title;
            grid.Columns.AddRange(new[]
            {
                Col("Key", "Ключ", 140),
                Col("Count", "Count", 55),
                Col("Wins", "Wins", 55),
                Col("WinRate", "Win %", 65),
                Col("TotalPnl", "Σ PNL", 90),
                Col("AvgRoi", "Avg ROI", 75),
                Col("AvgHold", "Avg hold", 75)
            });
            page.Controls.Add(grid);
            return page;
        }

        private Control BuildChartTabs()
        {
            _chartTabs = new TabControl { Dock = DockStyle.Fill };
            _chartTabs.TabPages.Add(CreateChartPage("PNL по времени"));
            _chartTabs.TabPages.Add(CreateChartPage("PNL по монетам"));
            _chartTabs.TabPages.Add(CreateChartPage("Win rate по монетам"));
            _chartTabs.TabPages.Add(CreateChartPage("PNL по биржам"));
            _chartTabs.TabPages.Add(CreateChartPage("Trading vs Funding"));
            _chartTabs.TabPages.Add(CreateChartPage("Вход vs факт"));
            _chartTabs.TabPages.Add(CreateChartPage("Причины выхода"));
            _chartTabs.TabPages.Add(CreateChartPage("Удержание"));
            _chartTabs.TabPages.Add(CreateChartPage("Settlements vs PNL"));
            return _chartTabs;
        }

        private static TabPage CreateChartPage(string title)
        {
            var page = new TabPage(title) { BackColor = Color.FromArgb(17, 18, 23) };
            var chart = new Chart { Dock = DockStyle.Fill, Name = title };
            chart.ChartAreas.Add(new ChartArea("Main"));
            chart.Legends.Add(new Legend("Legend"));
            CarryTradePnlReportChartBuilder.ApplyDarkTheme(chart);
            page.Controls.Add(chart);
            return page;
        }

        private Control BuildInsightsPanel()
        {
            var split = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Orientation = Orientation.Vertical,
                BackColor = Color.FromArgb(17, 18, 23)
            };
            split.Panel1.Controls.Add(CreateInsightList("Выводы", out _conclusionsList));
            split.Panel2.Controls.Add(CreateInsightList("Рекомендации", out _recommendationsList));
            return split;
        }

        private static Control CreateInsightList(string title, out ListBox list)
        {
            var panel = new Panel { Dock = DockStyle.Fill, Padding = new Padding(4) };
            var lbl = new Label
            {
                Text = title,
                Dock = DockStyle.Top,
                Height = 20,
                ForeColor = Color.FromArgb(255, 85, 0),
                BackColor = Color.FromArgb(17, 18, 23)
            };
            list = new ListBox
            {
                Dock = DockStyle.Fill,
                BackColor = Color.FromArgb(21, 26, 30),
                ForeColor = Color.FromArgb(238, 239, 255),
                BorderStyle = BorderStyle.FixedSingle,
                IntegralHeight = false
            };
            panel.Controls.Add(list);
            panel.Controls.Add(lbl);
            return panel;
        }

        private void RefreshReport()
        {
            try
            {
                _current = CarryTradePnlReportCollector.Build(_bot, ReadFilter());
                UpdateCoinFilter(_current.AvailableCoins);
                UpdateKpi(_current.Summary);
                FillDealsGrid(_current.Deals);
                FillGroupingGrids(_current);
                RenderCharts(_current);
                FillInsights(_current);
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "PNL Report", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private CarryTradePnlReportFilter ReadFilter()
        {
            var filter = CarryTradePnlReportCollector.CreateDefaultFilter();
            filter.FromUtc = _dateFrom.Value.ToUniversalTime();
            filter.ToUtc = _dateTo.Value.Date.AddDays(1).AddTicks(-1).ToUniversalTime();
            filter.DateBasis = _dateBasis.SelectedIndex == 1
                ? CarryTradePnlReportDateBasis.OpenTime
                : CarryTradePnlReportDateBasis.CloseTime;
            filter.PnlFilter = _pnlFilter.SelectedIndex switch
            {
                1 => CarryTradePnlReportPnlFilter.Positive,
                2 => CarryTradePnlReportPnlFilter.Negative,
                _ => CarryTradePnlReportPnlFilter.Any
            };
            if (_coinFilter.SelectedIndex > 0 && _coinFilter.SelectedItem is string coin)
            {
                filter.Coin = coin;
            }

            filter.IncludeOpen = _includeOpen.Checked;
            filter.IncludeClosed = _includeClosed.Checked;
            return filter;
        }

        private void UpdateCoinFilter(IReadOnlyList<string> coins)
        {
            string selected = _coinFilter.SelectedIndex > 0 ? _coinFilter.SelectedItem?.ToString() : string.Empty;
            _coinFilter.Items.Clear();
            _coinFilter.Items.Add("Монета: любая");
            foreach (string coin in coins)
            {
                _coinFilter.Items.Add(coin);
            }

            if (!string.IsNullOrEmpty(selected))
            {
                int idx = _coinFilter.Items.IndexOf(selected);
                _coinFilter.SelectedIndex = idx >= 0 ? idx : 0;
            }
            else
            {
                _coinFilter.SelectedIndex = 0;
            }
        }

        private void UpdateKpi(CarryTradePnlReportSummary s)
        {
            string[] values =
            {
                $"{s.TotalDeals} ({s.OpenDeals} o)",
                $"{s.WinRatePercent:F1}%",
                $"{s.TotalPnlUsdt:F4}",
                $"{s.TotalTradingPnlUsdt:F4}",
                $"{s.TotalFundingPnlUsdt:F4}",
                $"{s.AverageRoiPercent:F3}%",
                CarryTradePnlReportFormatting.FormatHoldDuration(s.AverageHoldMinutes),
                $"{s.AverageSettlements:F1}",
                s.ArmedExits.ToString(CultureInfo.InvariantCulture),
                s.ForcedCloses.ToString(CultureInfo.InvariantCulture)
            };
            for (int i = 0; i < _kpiLabels.Count && i < values.Length; i++)
            {
                string title = _kpiLabels[i].Text.Split('\n')[0];
                _kpiLabels[i].Text = title + "\n" + values[i];
            }
        }

        private void FillDealsGrid(IReadOnlyList<CarryTradePnlReportDeal> deals)
        {
            _dealsGrid.Rows.Clear();
            foreach (CarryTradePnlReportDeal d in deals)
            {
                int row = _dealsGrid.Rows.Add(
                    d.Status == CarryTradePnlReportDealStatus.Open ? "Open" : "Closed",
                    d.Coin,
                    d.LongExchange,
                    d.ShortExchange,
                    d.OpenTimeUtc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                    d.CloseTimeUtc?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "—",
                    CarryTradePnlReportFormatting.FormatHoldDuration(d.HoldMinutes),
                    $"{d.EntryPnlPct:F3}",
                    $"{d.PnlTradingUsdt:F4}",
                    $"{d.PnlFundingUsdt:F4}",
                    $"{d.PnlTotalUsdt:F4}",
                    $"{d.RoiPercent:F3}",
                    d.FundingSettlementCount,
                    d.ExitKind,
                    d.Justification,
                    d.UniqueComment);

                Color back = d.PnlTotalUsdt >= 0m
                    ? Color.FromArgb(28, 44, 32)
                    : Color.FromArgb(48, 28, 28);
                if (d.Status == CarryTradePnlReportDealStatus.Open)
                {
                    back = Color.FromArgb(24, 36, 48);
                }

                for (int c = 0; c < _dealsGrid.Columns.Count; c++)
                {
                    _dealsGrid.Rows[row].Cells[c].Style.BackColor = back;
                    _dealsGrid.Rows[row].Cells[c].Style.ForeColor = Color.FromArgb(238, 239, 255);
                }
            }
        }

        private void FillGroupingGrids(CarryTradePnlReportResult result)
        {
            FillGroupGrid(_groupTabs.TabPages[0], result.ByCoin);
            FillGroupGrid(_groupTabs.TabPages[1], result.ByLongExchange);
            FillGroupGrid(_groupTabs.TabPages[2], result.ByShortExchange);
            FillGroupGrid(_groupTabs.TabPages[3], result.ByExchangePair);
            FillGroupGrid(_groupTabs.TabPages[4], result.ByExitKind);
        }

        private static void FillGroupGrid(TabPage page, IReadOnlyList<CarryTradePnlReportGroupingRow> rows)
        {
            if (page.Controls.Count == 0 || page.Controls[0] is not DataGridView grid)
            {
                return;
            }

            grid.Rows.Clear();
            foreach (CarryTradePnlReportGroupingRow r in rows)
            {
                grid.Rows.Add(
                    r.Key,
                    r.Count,
                    r.Wins,
                    $"{r.WinRatePercent:F1}",
                    $"{r.TotalPnlUsdt:F4}",
                    $"{r.AverageRoiPercent:F3}",
                    CarryTradePnlReportFormatting.FormatHoldDuration(r.AverageHoldMinutes));
            }
        }

        private void RenderCharts(CarryTradePnlReportResult result)
        {
            RenderCumulativePnl(GetChart("PNL по времени"), result.Deals);
            RenderCoinPnlBar(GetChart("PNL по монетам"), result.ByCoin);
            RenderWinRateBar(GetChart("Win rate по монетам"), result.ByCoin);
            RenderExchangePairBar(GetChart("PNL по биржам"), result.ByExchangePair);
            RenderPnlDecomposition(GetChart("Trading vs Funding"), result.Deals);
            RenderEntryVsFactScatter(GetChart("Вход vs факт"), result.Deals);
            RenderExitPie(GetChart("Причины выхода"), result.ByExitKind);
            RenderHoldHistogram(GetChart("Удержание"), result.Deals);
            RenderSettlementsBar(GetChart("Settlements vs PNL"), result.Deals);
        }

        private Chart GetChart(string title)
        {
            foreach (TabPage page in _chartTabs.TabPages)
            {
                if (page.Text == title && page.Controls.Count > 0 && page.Controls[0] is Chart chart)
                {
                    return chart;
                }
            }

            return null;
        }

        private static void RenderCumulativePnl(Chart chart, IReadOnlyList<CarryTradePnlReportDeal> deals)
        {
            if (chart == null)
            {
                return;
            }

            chart.Series.Clear();
            var series = new Series("Cumulative PNL")
            {
                ChartType = SeriesChartType.Line,
                Color = Color.FromArgb(255, 85, 0),
                BorderWidth = 2
            };
            chart.Series.Add(series);

            var closed = deals
                .Where(d => d.CloseTimeUtc.HasValue)
                .OrderBy(d => d.CloseTimeUtc)
                .ToList();
            decimal cum = 0m;
            series.Points.AddXY(DateTime.UtcNow.AddDays(-30), 0);
            foreach (CarryTradePnlReportDeal d in closed)
            {
                cum += d.PnlTotalUsdt;
                series.Points.AddXY(d.CloseTimeUtc.Value, cum);
            }

            chart.ChartAreas[0].AxisX.LabelStyle.Format = "MM-dd";
        }

        private static void RenderCoinPnlBar(Chart chart, IReadOnlyList<CarryTradePnlReportGroupingRow> rows)
        {
            if (chart == null)
            {
                return;
            }

            chart.Series.Clear();
            var series = new Series("PNL") { ChartType = SeriesChartType.Bar };
            chart.Series.Add(series);
            foreach (CarryTradePnlReportGroupingRow r in rows.Take(15))
            {
                int idx = series.Points.AddXY(r.Key, r.TotalPnlUsdt);
                series.Points[idx].Color = r.TotalPnlUsdt >= 0m ? Color.FromArgb(72, 199, 116) : Color.FromArgb(232, 93, 93);
            }
        }

        private static void RenderWinRateBar(Chart chart, IReadOnlyList<CarryTradePnlReportGroupingRow> rows)
        {
            if (chart == null)
            {
                return;
            }

            chart.Series.Clear();
            var series = new Series("Win %") { ChartType = SeriesChartType.Column, Color = Color.FromArgb(100, 149, 237) };
            chart.Series.Add(series);
            foreach (CarryTradePnlReportGroupingRow r in rows.Take(15))
            {
                series.Points.AddXY(r.Key, r.WinRatePercent);
            }
        }

        private static void RenderExchangePairBar(Chart chart, IReadOnlyList<CarryTradePnlReportGroupingRow> rows)
        {
            RenderCoinPnlBar(chart, rows);
        }

        private static void RenderPnlDecomposition(Chart chart, IReadOnlyList<CarryTradePnlReportDeal> deals)
        {
            if (chart == null)
            {
                return;
            }

            chart.Series.Clear();
            var trading = new Series("Trading") { ChartType = SeriesChartType.StackedArea, Color = Color.FromArgb(72, 199, 116) };
            var funding = new Series("Funding") { ChartType = SeriesChartType.StackedArea, Color = Color.FromArgb(100, 149, 237) };
            chart.Series.Add(trading);
            chart.Series.Add(funding);

            var ordered = deals
                .Where(d => d.CloseTimeUtc.HasValue)
                .OrderBy(d => d.CloseTimeUtc)
                .ToList();
            decimal cumT = 0m;
            decimal cumF = 0m;
            foreach (CarryTradePnlReportDeal d in ordered)
            {
                cumT += d.PnlTradingUsdt;
                cumF += d.PnlFundingUsdt;
                trading.Points.AddXY(d.CloseTimeUtc.Value, cumT);
                funding.Points.AddXY(d.CloseTimeUtc.Value, cumF);
            }
        }

        private static void RenderEntryVsFactScatter(Chart chart, IReadOnlyList<CarryTradePnlReportDeal> deals)
        {
            if (chart == null)
            {
                return;
            }

            chart.Series.Clear();
            var series = new Series("Deals") { ChartType = SeriesChartType.Point, MarkerSize = 8 };
            chart.Series.Add(series);
            var diag = new Series("y=x") { ChartType = SeriesChartType.Line, Color = Color.Gray, BorderDashStyle = ChartDashStyle.Dash };
            chart.Series.Add(diag);

            decimal min = deals.Count > 0 ? deals.Min(d => Math.Min(d.EntryPnlPct, d.RoiPercent)) : 0m;
            decimal max = deals.Count > 0 ? deals.Max(d => Math.Max(d.EntryPnlPct, d.RoiPercent)) : 1m;
            diag.Points.AddXY(min, min);
            diag.Points.AddXY(max, max);

            foreach (CarryTradePnlReportDeal d in deals)
            {
                int idx = series.Points.AddXY(d.EntryPnlPct, d.RoiPercent);
                series.Points[idx].Color = d.PnlTotalUsdt >= 0m ? Color.FromArgb(72, 199, 116) : Color.FromArgb(232, 93, 93);
            }
        }

        private static void RenderExitPie(Chart chart, IReadOnlyList<CarryTradePnlReportGroupingRow> rows)
        {
            if (chart == null)
            {
                return;
            }

            chart.Series.Clear();
            var series = new Series("Exit") { ChartType = SeriesChartType.Pie };
            chart.Series.Add(series);
            foreach (CarryTradePnlReportGroupingRow r in rows)
            {
                if (r.Count > 0)
                {
                    series.Points.AddXY(r.Key, r.Count);
                }
            }
        }

        private static void RenderHoldHistogram(Chart chart, IReadOnlyList<CarryTradePnlReportDeal> deals)
        {
            if (chart == null)
            {
                return;
            }

            chart.Series.Clear();
            var series = new Series("Hold") { ChartType = SeriesChartType.Column, Color = Color.FromArgb(255, 85, 0) };
            chart.Series.Add(series);

            int[] buckets = { 0, 60, 120, 240, 480, 960, int.MaxValue };
            string[] labels = { "<1h", "1-2h", "2-4h", "4-8h", "8-16h", "16h+" };
            for (int i = 0; i < labels.Length; i++)
            {
                int min = buckets[i];
                int max = buckets[i + 1];
                int count = deals.Count(d => d.HoldMinutes >= min && d.HoldMinutes < max);
                series.Points.AddXY(labels[i], count);
            }
        }

        private static void RenderSettlementsBar(Chart chart, IReadOnlyList<CarryTradePnlReportDeal> deals)
        {
            if (chart == null)
            {
                return;
            }

            chart.Series.Clear();
            var series = new Series("Avg PNL") { ChartType = SeriesChartType.Column, Color = Color.FromArgb(100, 149, 237) };
            chart.Series.Add(series);

            var groups = deals
                .GroupBy(d => d.FundingSettlementCount)
                .OrderBy(g => g.Key)
                .Select(g => new { Key = g.Key, Avg = g.Average(x => x.PnlTotalUsdt) });
            foreach (var g in groups)
            {
                series.Points.AddXY(g.Key.ToString(CultureInfo.InvariantCulture), g.Avg);
            }
        }

        private void FillInsights(CarryTradePnlReportResult result)
        {
            _conclusionsList.Items.Clear();
            _recommendationsList.Items.Clear();
            foreach (string line in result.Conclusions)
            {
                _conclusionsList.Items.Add(line);
            }

            foreach (string line in result.Recommendations)
            {
                _recommendationsList.Items.Add(line);
            }
        }

        private void ExportCsv()
        {
            if (_current == null)
            {
                RefreshReport();
            }

            using var dlg = new SaveFileDialog
            {
                Filter = "CSV (*.csv)|*.csv",
                FileName = $"pnl_report_{DateTime.UtcNow:yyyyMMdd_HHmmss}.csv"
            };
            if (dlg.ShowDialog(this) != DialogResult.OK)
            {
                return;
            }

            CarryTradePnlReportCsvExporter.Export(_current, dlg.FileName);
            MessageBox.Show("Экспорт завершён.", "PNL Report", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private static DataGridView CreateGrid()
        {
            var grid = new DataGridView
            {
                Dock = DockStyle.Fill,
                ReadOnly = true,
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
                BackgroundColor = Color.FromArgb(21, 26, 30),
                GridColor = Color.FromArgb(53, 57, 67),
                BorderStyle = BorderStyle.None,
                EnableHeadersVisualStyles = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect
            };
            grid.ColumnHeadersDefaultCellStyle.BackColor = Color.FromArgb(30, 36, 42);
            grid.ColumnHeadersDefaultCellStyle.ForeColor = Color.FromArgb(238, 239, 255);
            grid.DefaultCellStyle.BackColor = Color.FromArgb(21, 26, 30);
            grid.DefaultCellStyle.ForeColor = Color.FromArgb(238, 239, 255);
            grid.DefaultCellStyle.SelectionBackColor = Color.FromArgb(40, 48, 56);
            return grid;
        }

        private static DataGridViewTextBoxColumn Col(string name, string header, int width) =>
            new DataGridViewTextBoxColumn { Name = name, HeaderText = header, MinimumWidth = width };

        private static DateTimePicker CreateDatePicker(DateTime utc)
        {
            return new DateTimePicker
            {
                Width = 130,
                Format = DateTimePickerFormat.Short,
                Value = utc.ToLocalTime()
            };
        }

        private static ComboBox CreateCombo(IEnumerable<string> items, int selected)
        {
            var box = new ComboBox
            {
                Width = 130,
                DropDownStyle = ComboBoxStyle.DropDownList,
                BackColor = Color.FromArgb(21, 26, 30),
                ForeColor = Color.FromArgb(238, 239, 255),
                FlatStyle = FlatStyle.Flat
            };
            box.Items.AddRange(items.Cast<object>().ToArray());
            box.SelectedIndex = Math.Min(selected, box.Items.Count - 1);
            return box;
        }

        private static CheckBox CreateCheck(string text, bool value) =>
            new CheckBox
            {
                Text = text,
                Checked = value,
                AutoSize = true,
                ForeColor = Color.FromArgb(238, 239, 255),
                Margin = new Padding(8, 8, 4, 4)
            };

        private static Panel Wrap(string label, Control control)
        {
            var panel = new FlowLayoutPanel
            {
                AutoSize = true,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                Margin = new Padding(4, 6, 4, 4),
                BackColor = Color.FromArgb(21, 26, 30)
            };
            panel.Controls.Add(new Label
            {
                Text = label,
                AutoSize = true,
                ForeColor = Color.FromArgb(154, 156, 158),
                Margin = new Padding(0, 6, 2, 0)
            });
            panel.Controls.Add(control);
            return panel;
        }

        private Button CreateActionButton(string text, EventHandler onClick)
        {
            var button = new Button
            {
                Text = text,
                Width = 120,
                Height = 30,
                Margin = new Padding(8, 8, 4, 4),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(30, 36, 42),
                ForeColor = Color.FromArgb(238, 239, 255),
                Cursor = Cursors.Hand
            };
            button.FlatAppearance.BorderColor = Color.FromArgb(53, 57, 67);
            button.Click += onClick;
            return button;
        }
    }
}
