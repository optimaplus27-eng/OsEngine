/**
 * FundingShortListSignalCarryTradeBot v1.8.12 — SCANNER (writer only).
 *
 * Гибридная схема:
 *   FundingShortListSignalCarryTradeBot  →  current.csv  →  FundingSignalCarryTradeBot
 *
 * 1. Парсит CoinGlass FrArbitrage (Microsoft.Playwright .NET, headless Chromium).
 * 2. Запрашивает funding/mark price по shortlist через публичные REST API бирж.
 * 3. Формирует арбитражные пары и пишет CSV (формат FundingArbitrageSignalsBot).
 * 4. Не открывает и не закрывает carry-сделки — только CSV.
 * Screener используется только для маппинга Exchange Id / комиссий (без batch-connect).
 */
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Drawing;
using System.Windows.Forms;
using System.Windows.Forms.Integration;
using OsEngine;
using OsEngine.Entity;
using OsEngine.Logging;
using OsEngine.OsTrader.Panels;
using OsEngine.OsTrader.Panels.Attributes;
using OsEngine.OsTrader.Panels.Tab;
using OsEngine.Robots.Arbitrage.FundingSignals;

namespace OsEngine.Robots.Arbitrage
{
    [Bot("FundingShortListSignalCarryTradeBot")]
    public class FundingShortListSignalCarryTradeBot : BotPanel
    {
        private const int MaxScreeners = 10;
        private const bool AutoInstallPlaywrightEnabled = true;
        private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

        private readonly List<BotTabScreener> _screeners = new List<BotTabScreener>();
        private readonly List<StrategyParameterString> _exchangeIds = new List<StrategyParameterString>();
        private readonly List<StrategyParameterDecimal> _commissionPercents = new List<StrategyParameterDecimal>();
        private readonly List<FundingMetricsRow> _scanMetrics = new List<FundingMetricsRow>();
        private readonly List<ShortlistEntry> _shortlist = new List<ShortlistEntry>();
        private readonly List<ArbitrageSignalRecord> _lastSignals = new List<ArbitrageSignalRecord>();
        private readonly Dictionary<string, List<string>> _perExchangeShortlist = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        private readonly object _sync = new object();

        private StrategyParameterInt _screenerCount;
        private StrategyParameterString _regime;
        private StrategyParameterString _signalsOutputPath;
        private StrategyParameterInt _scanAtHourMinute;
        private StrategyParameterBool _catchUpScanEnabled;
        private StrategyParameterInt _primaryScanGraceMinutes;
        private StrategyParameterInt _catchUpOpenAtMinutes;
        private StrategyParameterInt _catchUpMaxMinutesBeforeFunding;
        private StrategyParameterInt _catchUpWarmLeadMinutes;
        private StrategyParameterInt _scanUniverseSize;
        private StrategyParameterInt _shortlistSize;
        private StrategyParameterInt _scanFundingWindowHours;
        private StrategyParameterInt _topSignalsToExport;
        private StrategyParameterString _fallbackCoinList;
        private StrategyParameterString _coinGlassUrl;
        private StrategyParameterInt _coinGlassCacheTtlMin;
        private StrategyParameterInt _coinGlassTimeoutSec;
        private StrategyParameterInt _scanHangTimeoutMin;
        private StrategyParameterInt _apiRequestDelayMs;
        private StrategyParameterBool _validateTradableInstruments;
        private StrategyParameterString _tradableRefreshTimes;

        private StrategyParameterString _balanceReportRegime;
        private StrategyParameterString _balanceSnapshotsPath;
        private StrategyParameterInt _balanceSnapshotAtMinute;
        private StrategyParameterBool _autoSendCurrentBrief;
        private StrategyParameterInt _autoSendCurrentBriefMinute;
        private StrategyParameterBool _autoSendOverviewBrief;
        private StrategyParameterInt _autoSendOverviewHourUtc;
        private StrategyParameterInt _autoSendOverviewMinuteUtc;
        private StrategyParameterInt _overviewCompareHours;
        private StrategyParameterString _balanceExcludedExchanges;

        private StrategyParameterBool _secondTgEnabled;
        private StrategyParameterString _secondTgBotToken;
        private StrategyParameterString _secondTgChatId;
        private StrategyParameterString _secondTgLevel;
        private readonly SecondaryTelegramNotifier _secondaryTelegram = new SecondaryTelegramNotifier();

        // Дополнительные получатели оповещений (рассылка копий на другие chat id).
        private const int ExtraRecipientSlots = 3;
        private readonly List<StrategyParameterString> _mainTgExtraChatIds = new List<StrategyParameterString>();
        private readonly List<StrategyParameterString> _mainTgExtraLevels = new List<StrategyParameterString>();
        private readonly List<StrategyParameterString> _secondTgExtraChatIds = new List<StrategyParameterString>();
        private readonly List<StrategyParameterString> _secondTgExtraLevels = new List<StrategyParameterString>();
        private readonly TelegramFanoutNotifier _mainTgFanout = new TelegramFanoutNotifier();
        private readonly TelegramFanoutNotifier _secondTgFanout = new TelegramFanoutNotifier();

        private System.Threading.Timer _pollTimer;
        private readonly object _pollSync = new object();
        private ShortListScannerState _state = ShortListScannerState.Idle;
        private DateTime _lastScanUtc = DateTime.MinValue;
        private DateTime _lastCatchUpBlockLogUtc = DateTime.MinValue;
        private bool _pendingCatchUpScan;
        private string _lastExportFingerprint = string.Empty;
        private string _lastCoinGlassSource = string.Empty;
        private string _lastCoinGlassError = string.Empty;
        private bool _isDisposed;
        private List<string> _pendingScanCoins = new List<string>();
        private volatile bool _coinGlassFetchInProgress;
        private DateTime _scanFetchStartedUtc = DateTime.MinValue;
        private int _fetchGeneration;
        private int _scanProgressDone;
        private int _scanProgressTotal;
        private bool _pendingEmergencyFundingOnly;
        private List<string> _emergencyFundingOnlyCoins = new List<string>();

        // Кэш торгуемых инструментов: грузится один раз (первый скан после старта),
        // обновляется по расписанию (Tradable Refresh Times). Снижает нагрузку на API.
        // Общий на процесс кэш инструментов: каталоги тянутся 1×, а не по разу на каждого сканера.
        private readonly TradableInstrumentsCache _tradableCache = SharedTradableInstrumentsRegistry.Global;
        private int _tradableRefreshInProgress;
        private System.Threading.CancellationTokenSource _tradableRefreshCts;
        private CancellationTokenSource _scanCts;

        private bool _regimeMonitoringActive;
        private bool _balanceReportMonitoringActive;
        private bool _pollingActive;

        private DateTime _lastBalanceSnapshotUtc = DateTime.MinValue;
        private DateTime _currentSnapshotSlotUtc = DateTime.MinValue;
        private int _currentSnapshotExchangeCount;
        private DateTime _lastAutoCurrentBriefUtc = DateTime.MinValue;
        private DateTime _lastAutoOverviewBriefUtc = DateTime.MinValue;
        private DateTime _lastThrottle429ReportUtc = DateTime.MinValue;
        private volatile bool _balanceReportInProgress;

        private DataGridView _grid;
        private WindowsFormsHost _host;
        private WindowsFormsHost _balanceReportHost;
        private FlowLayoutPanel _balanceReportPanel;
        private readonly List<Button> _balanceReportButtons = new List<Button>();

        public FundingShortListSignalCarryTradeBot(string name, StartProgram startProgram) : base(name, startProgram)
        {
            if (startProgram is StartProgram.IsOsOptimizer or StartProgram.IsTester)
            {
                return;
            }

            InitializeParameters();

            int count = _screenerCount.ValueInt;
            for (int i = 0; i < count; i++)
            {
                TabCreate(BotTabType.Screener);
                _screeners.Add(TabsScreener[i]);
                _exchangeIds.Add(CreateParameter($"Exchange Id {i + 1}", DefaultExchangeId(i), "Exchange Mapping"));
                _commissionPercents.Add(CreateParameter($"Commission Ex{i + 1}%", 0.1m, 0m, 1m, 0.01m, "Commissions"));
            }

            CreateServiceTable();
            CreateBalanceReportUi();
            ParametrsChangeByUser += OnParametersChangedByUser;
            ApplyRegimeMonitoring();
            _secondaryTelegram.CommandReceived += OnSecondaryTelegramCommand;
            ConfigureSecondaryTelegram();
            DeleteEvent += DeleteBot;

            SendLog($"✅ FundingShortListSignalCarryTradeBot v{ShortListScannerVersion.Version} инициализирован", LogMessageType.System);
            SendLog($"📁 CSV Output: {_signalsOutputPath.ValueString}", LogMessageType.System);
            SendLog($"🔗 Executor core: {FundingSignalBotVersion.LogName} (Signals Path = тот же файл)", LogMessageType.System);
            SendLog(
                "📡 Shortlist: CoinGlass → REST funding (parallel, phase1) → CSV → OI/L/S enrich shortlist (phase2)",
                LogMessageType.System);
            SendLog("ℹ️ Screener не используется для сканирования — только Exchange Id / комиссии", LogMessageType.System);
            SendLog("ℹ️ Экспорт: все пары без PnL-фильтров — Top Signals To Export ограничивает CSV", LogMessageType.System);
            SendLog("🎭 Playwright .NET: Chromium auto-install при первом запросе CoinGlass (всегда включено)", LogMessageType.System);
            SendLog($"⏱️ Скан по расписанию: :{_scanAtHourMinute.ValueInt:D2} UTC каждый час", LogMessageType.System);
            SendLog(
                $"⏱️ Catch-up: {(_catchUpScanEnabled.ValueBool ? "On" : "Off")}, " +
                $"grace :{_scanAtHourMinute.ValueInt:D2}–:{Math.Min(59, _scanAtHourMinute.ValueInt + _primaryScanGraceMinutes.ValueInt):D2}, " +
                $"окно openAt+warm={_catchUpOpenAtMinutes.ValueInt}+{_catchUpWarmLeadMinutes.ValueInt} мин до funding",
                LogMessageType.System);
            SendLog($"💰 Balance Report: слепок :{_balanceSnapshotAtMinute.ValueInt:D2} UTC, CSV: {_balanceSnapshotsPath.ValueString}", LogMessageType.System);

            TryRestoreLastScanFromCsv();
        }

        private void InitializeParameters()
        {
            ParamGuiSettings.Title = "Funding ShortList Signal Scanner";
            ParamGuiSettings.Height = 950;
            ParamGuiSettings.Width = 800;
            const string tab = "Settings";
            const string scan = "Scan";
            const string exportTab = "Export";
            const string coinglass = "CoinGlass";

            _screenerCount = CreateParameter("Screener Count", 4, 2, MaxScreeners, 1, tab);
            _regime = CreateParameter("Regime", "Off", new[] { "Off", "On" }, tab);
            _signalsOutputPath = CreateParameter(
                "Signals Output Path",
                @"C:\FundingArbitrageSignalsBot\data\signals\current.csv",
                tab);
            _scanAtHourMinute = CreateParameter("Scan At Hour Minute", 35, 0, 59, 1, scan);
            _catchUpScanEnabled = CreateParameter("Catch-up Scan Enabled", true, scan);
            _primaryScanGraceMinutes = CreateParameter("Primary Scan Grace Minutes", 4, 0, 15, 1, scan);
            _catchUpOpenAtMinutes = CreateParameter(
                "Catch-up Open At Minutes Before Funding",
                5,
                1,
                60,
                1,
                scan);
            _catchUpMaxMinutesBeforeFunding = CreateParameter(
                "Catch-up Max Minutes Before Funding",
                60,
                1,
                120,
                1,
                scan);
            _catchUpWarmLeadMinutes = CreateParameter(
                "Catch-up Warm Lead Minutes",
                15,
                0,
                60,
                1,
                scan);
            _scanUniverseSize = CreateParameter("Scan Universe Size (CoinGlass scrape, 0 = all)", 0, 0, 1000, 10, scan);
            _shortlistSize = CreateParameter("Shortlist Size (top by spread, 0 = all)", 30, 0, 500, 1, scan);
            _scanFundingWindowHours = CreateParameter("Scan Funding Window (hours)", 8, 1, 24, 1, scan);
            _topSignalsToExport = CreateParameter("Top Signals To Export (0 = all)", 0, 0, 500, 1, exportTab);
            _fallbackCoinList = CreateParameter("Fallback Coin List", "BTC,ETH,SOL", coinglass);
            _coinGlassUrl = CreateParameter(
                "CoinGlass URL",
                CoinGlassScrapeOptions.DefaultUrl,
                coinglass);
            _coinGlassCacheTtlMin = CreateParameter("CoinGlass Cache TTL (min)", 30, 5, 240, 5, coinglass);
            _coinGlassTimeoutSec = CreateParameter("CoinGlass Timeout (sec)", 120, 30, 300, 10, coinglass);
            _scanHangTimeoutMin = CreateParameter("Scan Hang Timeout (min)", 35, 0, 90, 1, coinglass);
            _apiRequestDelayMs = CreateParameter("API Request Delay (ms)", 500, 100, 5000, 100, "Advanced");
            _validateTradableInstruments = CreateParameter("Validate Tradable Instruments", true, "Advanced");
            _tradableRefreshTimes = CreateParameter("Tradable Refresh Times (UTC)", "00:45, 08:45, 16:45", "Advanced");

            const string balanceTab = "Balance Report";
            _balanceReportRegime = CreateParameter("Balance Report Regime", "Off", new[] { "Off", "On" }, balanceTab);
            _balanceSnapshotsPath = CreateParameter(
                "Balance Snapshots Path",
                @"C:\FundingArbitrageSignalsBot\data\balances\snapshots.csv",
                balanceTab);
            _balanceSnapshotAtMinute = CreateParameter("Snapshot At Hour Minute (UTC)", 0, 0, 59, 1, balanceTab);
            _autoSendCurrentBrief = CreateParameter("Auto Send Current Brief", true, balanceTab);
            _autoSendCurrentBriefMinute = CreateParameter("Current Brief At Hour Minute (UTC)", 1, 0, 59, 1, balanceTab);
            _autoSendOverviewBrief = CreateParameter("Auto Send Overview Brief", true, balanceTab);
            _autoSendOverviewHourUtc = CreateParameter("Overview Brief At Hour (UTC)", 0, 0, 23, 1, balanceTab);
            _autoSendOverviewMinuteUtc = CreateParameter("Overview Brief At Minute (UTC)", 2, 0, 59, 1, balanceTab);
            _overviewCompareHours = CreateParameter("Overview Compare Hours", 24, 1, 168, 1, balanceTab);
            _balanceExcludedExchanges = CreateParameter("Excluded Exchanges", string.Empty, balanceTab);

            const string telegramTab = "Telegram (доп.)";
            _secondTgEnabled = CreateParameter("Доп. Telegram вкл.", false, telegramTab);
            _secondTgBotToken = CreateParameter("Доп. Telegram Bot Token", string.Empty, telegramTab);
            _secondTgChatId = CreateParameter("Доп. Telegram Chat Id", string.Empty, telegramTab);
            _secondTgLevel = CreateParameter(
                "Доп. Telegram уровень",
                SecondaryTelegramLevels.UserError,
                SecondaryTelegramLevels.All3,
                telegramTab);

            // Доп. получатели на токене ДОПОЛНИТЕЛЬНОГО бота (другие chat id + свой фильтр типов).
            for (int i = 1; i <= ExtraRecipientSlots; i++)
            {
                _secondTgExtraChatIds.Add(CreateParameter(
                    $"Доп. получатель {i} Chat Id", string.Empty, telegramTab));
                _secondTgExtraLevels.Add(CreateParameter(
                    $"Доп. получатель {i} уровень",
                    SecondaryTelegramLevels.Off,
                    SecondaryTelegramLevels.WithOff,
                    telegramTab));
            }

            // Доп. получатели на токене ОСНОВНОГО бота OsEngine (другие chat id + свой фильтр типов).
            const string mainTelegramTab = "Telegram (осн.)";
            for (int i = 1; i <= ExtraRecipientSlots; i++)
            {
                _mainTgExtraChatIds.Add(CreateParameter(
                    $"Осн. получатель {i} Chat Id", string.Empty, mainTelegramTab));
                _mainTgExtraLevels.Add(CreateParameter(
                    $"Осн. получатель {i} уровень",
                    SecondaryTelegramLevels.Off,
                    SecondaryTelegramLevels.WithOff,
                    mainTelegramTab));
            }
        }

        private static readonly TelegramMenuCommand[] SecondaryTelegramMenu =
        {
            new TelegramMenuCommand("command1", "📄 Отчёт кратко"),
            new TelegramMenuCommand("command2", "📊 Отчёт подробно"),
            new TelegramMenuCommand("command3", "🗓 Сводка кратко"),
            new TelegramMenuCommand("command4", "📈 Сводка подробно"),
            new TelegramMenuCommand("command5", "📋 Показать позиции")
        };

        private void ConfigureSecondaryTelegram()
        {
            if (_secondTgEnabled == null)
            {
                return;
            }

            _secondaryTelegram.Configure(
                _secondTgEnabled.ValueBool,
                _secondTgBotToken.ValueString,
                _secondTgChatId.ValueString);

            _secondaryTelegram.ConfigureCommands(SecondaryTelegramMenu);
            ConfigureExtraTelegramRecipients();
        }

        /// <summary>
        /// Настроить рассылку копий оповещений на дополнительные chat id:
        /// — основной бот OsEngine (переиспользуется его токен из Engine\telegramSet.txt);
        /// — дополнительный бот (токен из вкладки «Telegram (доп.)»).
        /// У каждого получателя свой фильтр типов (User / User+Error / Все / Off).
        /// </summary>
        private void ConfigureExtraTelegramRecipients()
        {
            if (_mainTgExtraChatIds.Count == 0)
            {
                return;
            }

            string mainToken = string.Empty;
            try
            {
                mainToken = OsEngine.Logging.ServerTelegram.GetServer()?.BotToken ?? string.Empty;
            }
            catch
            {
                mainToken = string.Empty;
            }

            _mainTgFanout.Configure(mainToken, BuildExtraRecipients(_mainTgExtraChatIds, _mainTgExtraLevels));

            string secondToken = _secondTgEnabled != null && _secondTgEnabled.ValueBool
                ? _secondTgBotToken.ValueString
                : string.Empty;
            _secondTgFanout.Configure(secondToken, BuildExtraRecipients(_secondTgExtraChatIds, _secondTgExtraLevels));
        }

        private static List<TelegramExtraRecipient> BuildExtraRecipients(
            List<StrategyParameterString> chatIds,
            List<StrategyParameterString> levels)
        {
            var list = new List<TelegramExtraRecipient>();
            for (int i = 0; i < chatIds.Count; i++)
            {
                string chatId = chatIds[i]?.ValueString;
                string level = i < levels.Count ? levels[i]?.ValueString : null;
                var recipient = new TelegramExtraRecipient(chatId, level);
                if (recipient.IsActive)
                {
                    list.Add(recipient);
                }
            }

            return list;
        }

        private void DeliverToExtraRecipients(string msg, LogMessageType type)
        {
            _mainTgFanout.Send(msg, type);
            _secondTgFanout.Send(msg, type);
        }

        private void OnSecondaryTelegramCommand(string command)
        {
            if (_isDisposed)
            {
                return;
            }

            BalanceReportKind? kind = command switch
            {
                "command1" => BalanceReportKind.CurrentBrief,
                "command2" => BalanceReportKind.CurrentDetailed,
                "command3" => BalanceReportKind.OverviewBrief,
                "command4" => BalanceReportKind.OverviewDetailed,
                _ => null
            };

            if (string.Equals(command, "command5", StringComparison.OrdinalIgnoreCase))
            {
                _secondaryTelegram.Send("⏳ Показать позиции: готовлю отчёт…");
                SendLog("📲 Telegram-команда /command5 → positions", LogMessageType.System);
                SendPositionsReportAsync();
                return;
            }

            if (kind == null)
            {
                return;
            }

            // Мгновенный отклик в тот же бот, чтобы нажатие кнопки всегда давало обратную связь.
            _secondaryTelegram.Send($"⏳ {ReportTitle(kind.Value)}: готовлю отчёт…");
            SendLog($"📲 Telegram-команда /{command} → {kind}", LogMessageType.System);
            SendBalanceReportAsync(kind.Value, autoTriggered: false);
        }

        private static string ReportTitle(BalanceReportKind kind) => kind switch
        {
            BalanceReportKind.CurrentBrief => "Отчёт кратко",
            BalanceReportKind.CurrentDetailed => "Отчёт подробно",
            BalanceReportKind.OverviewBrief => "Сводка кратко",
            BalanceReportKind.OverviewDetailed => "Сводка подробно",
            _ => "Отчёт"
        };

        private void MirrorToSecondaryTelegram(string msg, LogMessageType type)
        {
            if (_secondTgLevel == null || !_secondaryTelegram.IsConfigured)
            {
                return;
            }

            if (SecondaryTelegramLevels.ShouldMirror(_secondTgLevel.ValueString, type))
            {
                _secondaryTelegram.Send(msg);
            }
        }

        private static string DefaultExchangeId(int index)
        {
            return index switch
            {
                0 => "binance",
                1 => "bybit",
                2 => "okx",
                3 => "bitget",
                _ => string.Empty
            };
        }

        private void OnParametersChangedByUser()
        {
            ApplyRegimeMonitoring();
            ConfigureSecondaryTelegram();
        }

        private void ApplyRegimeMonitoring()
        {
            if (_isDisposed)
            {
                return;
            }

            bool scannerOn = _regime.ValueString == "On";
            bool balanceOn = _balanceReportRegime.ValueString == "On";
            bool shouldPoll = scannerOn || balanceOn;

            if (scannerOn != _regimeMonitoringActive)
            {
                if (scannerOn)
                {
                    SendLog("▶️ Regime On — сканер запущен", LogMessageType.System);
                }
                else
                {
                    CancelActiveScan();
                    SendLog("⏸️ Regime Off — сканер остановлен", LogMessageType.System);
                }

                _regimeMonitoringActive = scannerOn;
            }

            if (shouldPoll != _pollingActive)
            {
                if (shouldPoll)
                {
                    StartPolling();
                }
                else
                {
                    StopPolling();
                }

                _pollingActive = shouldPoll;
            }

            if (balanceOn != _balanceReportMonitoringActive)
            {
                SendLog(
                    balanceOn
                        ? "💰 Balance Report On — слепки и автоотчёты активны"
                        : "💰 Balance Report Off — слепки и автоотчёты остановлены",
                    LogMessageType.System);
                _balanceReportMonitoringActive = balanceOn;
            }

            UpdateBalanceReportButtons();
        }

        private void CancelActiveScan()
        {
            Interlocked.Increment(ref _fetchGeneration);
            _scanCts?.Cancel();
            _scanCts?.Dispose();
            _scanCts = null;
            _coinGlassFetchInProgress = false;
            _scanFetchStartedUtc = DateTime.MinValue;
            _scanProgressDone = 0;
            _scanProgressTotal = 0;
            _pendingEmergencyFundingOnly = false;
            _emergencyFundingOnlyCoins.Clear();

            lock (_pollSync)
            {
                ResetToIdle();
                _pendingScanCoins.Clear();
            }
        }

        private void StartPolling()
        {
            StopPolling();
            _pollTimer = new System.Threading.Timer(_ => OnPollTick(), null, PollInterval, PollInterval);
        }

        private void StopPolling()
        {
            if (_pollTimer == null)
            {
                return;
            }

            _pollTimer.Change(Timeout.Infinite, Timeout.Infinite);
            _pollTimer.Dispose();
            _pollTimer = null;
        }

        private void ReportThrottle429Sources(DateTime nowUtc)
        {
            if (Throttle429LogReporter.TryBuild(nowUtc, ref _lastThrottle429ReportUtc, out string message))
            {
                SendLog(message, LogMessageType.System);
            }
        }

        private void OnPollTick()
        {
            if (_isDisposed)
            {
                return;
            }

            bool scannerOn = _regime.ValueString == "On";
            bool balanceOn = _balanceReportRegime.ValueString == "On";
            if (!scannerOn && !balanceOn)
            {
                return;
            }

            lock (_pollSync)
            {
                if (_isDisposed)
                {
                    return;
                }

                try
                {
                    ReportThrottle429Sources(DateTime.UtcNow);

                    if (balanceOn)
                    {
                        OnBalanceReportPollTick();
                    }

                    if (scannerOn)
                    {
                        MaybeRefreshTradableCache();

                        switch (_state)
                        {
                            case ShortListScannerState.Idle:
                                if (_pendingEmergencyFundingOnly)
                                {
                                    TryStartEmergencyFundingOnlyScan();
                                }
                                else
                                {
                                    TryStartScanCycle();
                                }

                                break;
                            case ShortListScannerState.FetchingCoinGlass:
                            case ShortListScannerState.FetchingFundingRest:
                                TryAbortHungScan();
                                break;
                            case ShortListScannerState.GeneratingSignals:
                                GenerateAndExportSignals(finishCycle: true);
                                break;
                            case ShortListScannerState.Cooldown:
                                if (_pendingEmergencyFundingOnly)
                                {
                                    _state = ShortListScannerState.Idle;
                                }
                                else if (IsScanDue())
                                {
                                    _state = ShortListScannerState.Idle;
                                }

                                break;
                        }

                        UpdateScanTable();
                    }
                }
                catch (Exception ex)
                {
                    SendLog($"⚠️ Poll error: {ex.Message}", LogMessageType.Error);
                    if (scannerOn)
                    {
                        ResetToIdle();
                    }
                }
            }
        }

        private bool IsScanDue()
        {
            DateTime nowUtc = DateTime.UtcNow;
            TrySyncLastScanFromCsv(nowUtc);

            bool shouldStart = ShortListScanScheduleLogic.TryResolveScanStart(
                nowUtc,
                _scanAtHourMinute.ValueInt,
                _lastScanUtc,
                GetCsvCreatedAtUtc(),
                _catchUpScanEnabled.ValueBool,
                _primaryScanGraceMinutes.ValueInt,
                _catchUpOpenAtMinutes.ValueInt,
                _catchUpMaxMinutesBeforeFunding.ValueInt,
                _catchUpWarmLeadMinutes.ValueInt,
                out bool isCatchUp,
                out string blockReason);

            if (!shouldStart)
            {
                MaybeLogCatchUpBlocked(nowUtc, blockReason);
                _pendingCatchUpScan = false;
                return false;
            }

            _pendingCatchUpScan = isCatchUp;
            return true;
        }

        private DateTime GetCsvCreatedAtUtc()
        {
            try
            {
                return SignalCsvParser.GetLatestCreatedAtUtc(_signalsOutputPath.ValueString);
            }
            catch
            {
                return DateTime.MinValue;
            }
        }

        private void TryRestoreLastScanFromCsv()
        {
            DateTime nowUtc = DateTime.UtcNow;
            DateTime csvCreated = GetCsvCreatedAtUtc();
            if (FundingTimingLogic.CsvCreatedAtCoversScheduledHour(
                    nowUtc,
                    csvCreated,
                    _scanAtHourMinute.ValueInt))
            {
                _lastScanUtc = csvCreated;
                SendLog(
                    $"♻️ Восстановлен lastScan из CSV (created_at={csvCreated:HH:mm:ss} UTC)",
                    LogMessageType.System);
            }
        }

        private void TrySyncLastScanFromCsv(DateTime nowUtc)
        {
            DateTime csvCreated = GetCsvCreatedAtUtc();
            if (!FundingTimingLogic.CsvCreatedAtCoversScheduledHour(
                    nowUtc,
                    csvCreated,
                    _scanAtHourMinute.ValueInt))
            {
                return;
            }

            if (_lastScanUtc < csvCreated)
            {
                _lastScanUtc = csvCreated;
            }
        }

        private void MaybeLogCatchUpBlocked(DateTime nowUtc, string blockReason)
        {
            if (string.IsNullOrEmpty(blockReason)
                || blockReason == "CSV уже актуален для этого часа"
                || nowUtc.Minute < _scanAtHourMinute.ValueInt)
            {
                return;
            }

            if (_lastCatchUpBlockLogUtc.Year == nowUtc.Year
                && _lastCatchUpBlockLogUtc.Month == nowUtc.Month
                && _lastCatchUpBlockLogUtc.Day == nowUtc.Day
                && _lastCatchUpBlockLogUtc.Hour == nowUtc.Hour)
            {
                return;
            }

            _lastCatchUpBlockLogUtc = nowUtc;
            SendLog($"⏭️ Catch-up скан пропущен — {blockReason}", LogMessageType.System);
        }

        /// <summary>
        /// Плановое обновление кэша торгуемых инструментов (00:45/08:45/16:45 UTC по умолчанию).
        /// Запускается фоном, без блокировки poll. Снижает нагрузку на API: список тянется не
        /// каждый цикл скана, а только по расписанию. Первичная загрузка (при пустом кэше)
        /// выполняется в самом цикле скана перед запросом funding.
        /// </summary>
        private void MaybeRefreshTradableCache()
        {
            if (!_validateTradableInstruments.ValueBool)
            {
                return;
            }

            // Пустой кэш загрузит сам цикл скана (см. EnsureTradableCacheLoadedAsync) — здесь
            // занимаемся только плановым обновлением уже загруженного кэша.
            if (_tradableCache.IsEmpty)
            {
                return;
            }

            var times = TradableInstrumentsCache.ParseRefreshTimes(_tradableRefreshTimes.ValueString);
            if (!TradableInstrumentsCache.IsScheduledRefreshDue(DateTime.UtcNow, _tradableCache.LastRefreshUtc, times))
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _tradableRefreshInProgress, 1, 0) != 0)
            {
                return;
            }

            var exchangeIds = GetActiveExchangeIds();
            var restOptions = new FundingRestFetchOptions
            {
                RequestDelayMs = _apiRequestDelayMs.ValueInt,
                TimeoutSeconds = 15,
                ValidateTradableInstruments = true
            };

            _tradableRefreshCts?.Dispose();
            _tradableRefreshCts = new CancellationTokenSource();
            var token = _tradableRefreshCts.Token;

            Task.Run(async () =>
            {
                try
                {
                    int ok = await _tradableCache.RefreshAsync(exchangeIds, restOptions, token).ConfigureAwait(false);
                    if (!_isDisposed)
                    {
                        SendLog($"🔄 Список торгуемых инструментов обновлён по расписанию (бирж: {ok})", LogMessageType.System);
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    if (!_isDisposed)
                    {
                        SendLog($"⚠️ Обновление списка торгуемых инструментов: {ex.Message}", LogMessageType.System);
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref _tradableRefreshInProgress, 0);
                }
            }, token);
        }

        /// <summary>
        /// Гарантирует первичную загрузку кэша торгуемых инструментов перед запросом funding.
        /// Грузит только если кэш пуст («один раз при старте» — на первом цикле скана).
        /// </summary>
        private async Task EnsureTradableCacheLoadedAsync(
            IReadOnlyList<string> exchangeIds,
            FundingRestFetchOptions restOptions,
            CancellationToken cancellationToken)
        {
            if (!_validateTradableInstruments.ValueBool || !_tradableCache.IsEmpty)
            {
                return;
            }

            int ok = await _tradableCache.RefreshAsync(exchangeIds, restOptions, cancellationToken).ConfigureAwait(false);
            if (!_isDisposed)
            {
                SendLog($"📋 Список торгуемых инструментов загружен (бирж: {ok})", LogMessageType.System);
            }
        }

        private void TryStartScanCycle()
        {
            if (!IsScanDue())
            {
                return;
            }

            if (_coinGlassFetchInProgress)
            {
                return;
            }

            _scanMetrics.Clear();
            _shortlist.Clear();
            _lastSignals.Clear();
            _perExchangeShortlist.Clear();
            _pendingScanCoins.Clear();
            _scanProgressDone = 0;
            _scanProgressTotal = 0;

            _state = ShortListScannerState.FetchingCoinGlass;
            _coinGlassFetchInProgress = true;
            _scanFetchStartedUtc = DateTime.UtcNow;
            int fetchGeneration = Interlocked.Increment(ref _fetchGeneration);
            _scanCts?.Cancel();
            _scanCts?.Dispose();
            _scanCts = new CancellationTokenSource();
            var scanToken = _scanCts.Token;
            if (_pendingCatchUpScan)
            {
                double minsToFunding = FundingTimingLogic.MinutesToNextUtcHourSettlement(DateTime.UtcNow);
                SendLog(
                    $"📡 Catch-up скан (пропущен :{_scanAtHourMinute.ValueInt:D2}, до funding {minsToFunding:F0} мин) — CoinGlass FrArbitrage...",
                    LogMessageType.System);
            }
            else
            {
                SendLog("📡 Запрос shortlist из CoinGlass FrArbitrage...", LogMessageType.System);
            }

            Task.Run(() => FetchCoinGlassAndFundingAsync(scanToken, fetchGeneration), scanToken);
        }

        /// <summary>
        /// Emergency: после hang abort близко к funding — funding-only без CoinGlass / без OI,
        /// по сохранённому shortlist монет.
        /// </summary>
        private void TryStartEmergencyFundingOnlyScan()
        {
            if (!_pendingEmergencyFundingOnly || _coinGlassFetchInProgress)
            {
                return;
            }

            List<string> coins;
            lock (_pollSync)
            {
                coins = _emergencyFundingOnlyCoins.ToList();
            }

            if (coins.Count == 0)
            {
                _pendingEmergencyFundingOnly = false;
                return;
            }

            _scanMetrics.Clear();
            _shortlist.Clear();
            _lastSignals.Clear();
            _perExchangeShortlist.Clear();
            _pendingScanCoins = coins;
            foreach (string exchangeId in GetActiveExchangeIds())
            {
                _perExchangeShortlist[exchangeId] = _pendingScanCoins;
            }

            _pendingEmergencyFundingOnly = false;
            _emergencyFundingOnlyCoins.Clear();
            _state = ShortListScannerState.FetchingFundingRest;
            _coinGlassFetchInProgress = true;
            _scanProgressDone = 0;
            _scanProgressTotal = 0;
            ShortListScanWatchdogLogic.TouchHeartbeat(ref _scanFetchStartedUtc, DateTime.UtcNow);
            int fetchGeneration = Interlocked.Increment(ref _fetchGeneration);
            _scanCts?.Cancel();
            _scanCts?.Dispose();
            _scanCts = new CancellationTokenSource();
            var scanToken = _scanCts.Token;

            double minsToFunding = FundingTimingLogic.MinutesToNextUtcHourSettlement(DateTime.UtcNow);
            SendLog(
                $"🚑 Emergency funding-only scan: {coins.Count} монет (до funding {minsToFunding:F0} мин, без CoinGlass/OI)",
                LogMessageType.System);

            Task.Run(() => FetchFundingPhasesAsync(coins, scanToken, fetchGeneration, emergencyOnly: true), scanToken);
        }

        private async Task FetchCoinGlassAndFundingAsync(CancellationToken cancellationToken, int fetchGeneration)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                var options = new CoinGlassShortlistOptions
                {
                    CoinGlassUrl = _coinGlassUrl.ValueString,
                    TopN = _scanUniverseSize.ValueInt,
                    CacheTtlMinutes = _coinGlassCacheTtlMin.ValueInt,
                    TimeoutSeconds = _coinGlassTimeoutSec.ValueInt,
                    FallbackCoins = ParseFallbackCoins(),
                    UseFallbackOnError = true,
                    AutoInstallPlaywright = AutoInstallPlaywrightEnabled
                };

                var result = CoinGlassShortlistClient.FetchShortlist(options, cancellationToken);

                cancellationToken.ThrowIfCancellationRequested();

                List<string> baseCoins;
                lock (_pollSync)
                {
                    if (_isDisposed || fetchGeneration != _fetchGeneration)
                    {
                        return;
                    }

                    _lastCoinGlassSource = result.Source;
                    _lastCoinGlassError = result.Error;

                    bool isFallback = SignalCsvBaselineFallbackLogic.IsCoinGlassFallbackSource(result.Source);
                    if (isFallback && !string.IsNullOrWhiteSpace(result.Error))
                    {
                        SendLog($"⚠️ CoinGlass fallback: {result.Error}", LogMessageType.System);
                    }

                    string csvPath = _signalsOutputPath.ValueString;
                    if (SignalCsvBaselineFallbackLogic.ShouldSkipCsvExportToPreservePrevious(
                            isFallback,
                            SignalCsvBaselineFallbackLogic.PreviousCsvExists(csvPath)))
                    {
                        SendLog(
                            $"⚠️ CoinGlass fallback — предыдущий CSV не трогаем, экспорт пропущен: {csvPath}",
                            LogMessageType.System);
                        FinishCycle();
                        return;
                    }

                    if (result.BaseCoins.Count == 0)
                    {
                        SendLog($"⚠️ CoinGlass shortlist пуст ({result.Source}): {result.Error}", LogMessageType.System);
                        FinishCycle();
                        return;
                    }

                    var exchangeIds = GetActiveExchangeIds();
                    _pendingScanCoins = result.BaseCoins.ToList();
                    var sharedCoins = _pendingScanCoins;
                    _perExchangeShortlist.Clear();
                    foreach (string exchangeId in exchangeIds)
                    {
                        _perExchangeShortlist[exchangeId] = sharedCoins;
                    }

                    SendLog(
                        $"✅ CoinGlass [{result.Source}{(result.FromCache ? ", cache" : "")}]: " +
                        $"{result.BaseCoins.Count} монет → REST funding",
                        LogMessageType.System);

                    foreach (var pair in _perExchangeShortlist)
                    {
                        SendLog(
                            $"  {pair.Key}: {pair.Value.Count} монет [{string.Join(", ", pair.Value.Take(8))}]",
                            LogMessageType.System);
                    }

                    _state = ShortListScannerState.FetchingFundingRest;
                    ShortListScanWatchdogLogic.TouchHeartbeat(ref _scanFetchStartedUtc, DateTime.UtcNow);
                    baseCoins = _pendingScanCoins.ToList();
                }

                await FetchFundingPhasesAsync(baseCoins, cancellationToken, fetchGeneration, emergencyOnly: false)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // бот остановлен или начат новый цикл сканирования
            }
            catch (Exception ex)
            {
                lock (_pollSync)
                {
                    if (_isDisposed || fetchGeneration != _fetchGeneration)
                    {
                        return;
                    }

                    SendLog($"⚠️ Scan error: {ex.Message}", LogMessageType.Error);
                    ResetToIdle();
                }
            }
            finally
            {
                if (fetchGeneration == _fetchGeneration)
                {
                    _coinGlassFetchInProgress = false;
                }
            }
        }

        /// <summary>
        /// Phase1: parallel funding-only → CSV ASAP.
        /// Phase2: OI/L/S enrich только shortlist → re-export (пропускается в emergency).
        /// </summary>
        private async Task FetchFundingPhasesAsync(
            IReadOnlyList<string> baseCoins,
            CancellationToken cancellationToken,
            int fetchGeneration,
            bool emergencyOnly)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                var standardSymbols = baseCoins
                    .Select(c => FundingSymbolNormalizer.ToStandardSymbol(c + "/USDT"))
                    .ToList();
                var commissions = BuildCommissionMap();
                var activeExchangeIds = GetActiveExchangeIds();

                Action<FundingRestProgress> onProgress = progress =>
                {
                    Interlocked.Exchange(ref _scanProgressDone, progress.Completed);
                    Interlocked.Exchange(ref _scanProgressTotal, progress.Total);
                    ShortListScanWatchdogLogic.TouchHeartbeat(ref _scanFetchStartedUtc, DateTime.UtcNow);
                };

                var phase1Options = new FundingRestFetchOptions
                {
                    RequestDelayMs = _apiRequestDelayMs.ValueInt,
                    TimeoutSeconds = 15,
                    ValidateTradableInstruments = _validateTradableInstruments.ValueBool,
                    FetchMarketMetrics = false,
                    OnProgress = onProgress,
                    ProgressEveryN = 25
                };

                await EnsureTradableCacheLoadedAsync(activeExchangeIds, phase1Options, cancellationToken)
                    .ConfigureAwait(false);
                var tradableSnapshot = _validateTradableInstruments.ValueBool
                    ? _tradableCache.Snapshot()
                    : null;

                SendLog(
                    $"📡 REST funding phase1 (parallel, no OI/L/S): {standardSymbols.Count} монет × {activeExchangeIds.Count} бирж",
                    LogMessageType.System);
                ShortListScanWatchdogLogic.TouchHeartbeat(ref _scanFetchStartedUtc, DateTime.UtcNow);

                FundingRestFetchResult restResult;
                using (ExchangeRestThrottle.BeginSource("scan-p1"))
                {
                    restResult = await FundingRestFetcher.FetchAllExchangesParallelAsync(
                        activeExchangeIds,
                        commissions,
                        standardSymbols,
                        phase1Options,
                        cancellationToken,
                        tradableSnapshot,
                        maxParallelExchanges: 4).ConfigureAwait(false);
                }

                cancellationToken.ThrowIfCancellationRequested();

                List<string> shortlistSymbols;
                lock (_pollSync)
                {
                    if (_isDisposed || fetchGeneration != _fetchGeneration)
                    {
                        return;
                    }

                    _scanMetrics.Clear();
                    _scanMetrics.AddRange(restResult.Metrics);

                    SendLog(
                        $"✅ REST funding phase1: {restResult.Metrics.Count} строк, " +
                        $"{restResult.RequestCount} запросов, {restResult.FailedCount} ошибок, " +
                        $"{restResult.FilteredCount} отсеяно (не торгуется), " +
                        $"{restResult.Elapsed.TotalSeconds:F1}s",
                        LogMessageType.System);

                    if (_scanMetrics.Count == 0)
                    {
                        SendLog("⚠️ REST funding не вернул метрик — сигналы не сформированы", LogMessageType.System);
                        FinishCycle();
                        return;
                    }

                    // CSV сразу — executor не ждёт OI/L/S.
                    GenerateAndExportSignals(finishCycle: false);

                    if (emergencyOnly)
                    {
                        FinishCycle();
                        return;
                    }

                    shortlistSymbols = _shortlist
                        .Select(e => FundingSymbolNormalizer.ToStandardSymbol(e.BaseCoin + "/USDT"))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                }

                if (shortlistSymbols.Count == 0)
                {
                    lock (_pollSync)
                    {
                        if (!_isDisposed && fetchGeneration == _fetchGeneration)
                        {
                            FinishCycle();
                        }
                    }

                    return;
                }

                // Phase2: enrich только топ shortlist (не всю вселенную).
                ShortListScanWatchdogLogic.TouchHeartbeat(ref _scanFetchStartedUtc, DateTime.UtcNow);
                _scanProgressDone = 0;
                _scanProgressTotal = 0;
                SendLog(
                    $"📡 REST enrich phase2 (OI/L/S, parallel): {shortlistSymbols.Count} shortlist-монет",
                    LogMessageType.System);

                var phase2Options = new FundingRestFetchOptions
                {
                    RequestDelayMs = _apiRequestDelayMs.ValueInt,
                    TimeoutSeconds = 15,
                    ValidateTradableInstruments = _validateTradableInstruments.ValueBool,
                    FetchMarketMetrics = true,
                    OiSnapshotStorePath = OiSnapshotStore.ResolveDefaultPath(_signalsOutputPath.ValueString),
                    OnProgress = onProgress,
                    ProgressEveryN = 10
                };

                FundingRestFetchResult enrichResult;
                using (ExchangeRestThrottle.BeginSource("scan-p2-enrich"))
                {
                    enrichResult = await FundingRestFetcher.FetchAllExchangesParallelAsync(
                        activeExchangeIds,
                        commissions,
                        shortlistSymbols,
                        phase2Options,
                        cancellationToken,
                        tradableSnapshot,
                        maxParallelExchanges: 4).ConfigureAwait(false);
                }

                cancellationToken.ThrowIfCancellationRequested();

                lock (_pollSync)
                {
                    if (_isDisposed || fetchGeneration != _fetchGeneration)
                    {
                        return;
                    }

                    MergeEnrichedMetrics(_scanMetrics, enrichResult.Metrics);
                    SendLog(
                        $"✅ REST enrich phase2: {enrichResult.Metrics.Count} строк, " +
                        $"{enrichResult.RequestCount} запросов, {enrichResult.Elapsed.TotalSeconds:F1}s → CSV update",
                        LogMessageType.System);
                    GenerateAndExportSignals(finishCycle: true);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                lock (_pollSync)
                {
                    if (_isDisposed || fetchGeneration != _fetchGeneration)
                    {
                        return;
                    }

                    SendLog($"⚠️ Scan error: {ex.Message}", LogMessageType.Error);
                    // Если phase1 уже выгрузил CSV — завершаем цикл, не теряем экспорт.
                    if (_lastSignals.Count > 0)
                    {
                        FinishCycle();
                    }
                    else
                    {
                        ResetToIdle();
                    }
                }
            }
            finally
            {
                if (fetchGeneration == _fetchGeneration)
                {
                    _coinGlassFetchInProgress = false;
                }
            }
        }

        private static void MergeEnrichedMetrics(
            List<FundingMetricsRow> target,
            IReadOnlyList<FundingMetricsRow> enriched)
        {
            if (target == null || enriched == null || enriched.Count == 0)
            {
                return;
            }

            var map = new Dictionary<string, FundingMetricsRow>(StringComparer.OrdinalIgnoreCase);
            foreach (FundingMetricsRow row in enriched)
            {
                if (row == null || string.IsNullOrWhiteSpace(row.ExchangeId) || string.IsNullOrWhiteSpace(row.Symbol))
                {
                    continue;
                }

                map[row.ExchangeId + "|" + row.Symbol] = row;
            }

            for (int i = 0; i < target.Count; i++)
            {
                FundingMetricsRow row = target[i];
                if (row == null)
                {
                    continue;
                }

                string key = row.ExchangeId + "|" + row.Symbol;
                if (!map.TryGetValue(key, out FundingMetricsRow src))
                {
                    continue;
                }

                row.OpenInterest = src.OpenInterest;
                row.Volume24h = src.Volume24h;
                row.LsRatioAccounts = src.LsRatioAccounts;
                row.LsRatioTop = src.LsRatioTop;
                row.OiChange24hPct = src.OiChange24hPct;
                row.LiquidityScore = src.LiquidityScore;
                // funding/mark могли обновиться — берём свежие
                row.FundingRate = src.FundingRate;
                row.MarkPrice = src.MarkPrice;
                row.NextFundingTime = src.NextFundingTime;
            }
        }

        private List<string> GetActiveExchangeIds()
        {
            return _exchangeIds
                .Select(p => p.ValueString.Trim().ToLowerInvariant())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .ToList();
        }

        private Dictionary<string, decimal> BuildCommissionMap()
        {
            var commissions = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < _exchangeIds.Count; i++)
            {
                string exchangeId = _exchangeIds[i].ValueString.Trim().ToLowerInvariant();
                if (string.IsNullOrWhiteSpace(exchangeId))
                {
                    continue;
                }

                decimal commission = i < _commissionPercents.Count
                    ? _commissionPercents[i].ValueDecimal / 100m
                    : 0.001m;
                commissions[exchangeId] = commission;
            }

            return commissions;
        }

        private void GenerateAndExportSignals(bool finishCycle = true)
        {
            var shortlistOptions = new ShortlistOptions
            {
                ShortlistSize = _shortlistSize.ValueInt,
                ScanFundingWindowHours = _scanFundingWindowHours.ValueInt,
                ManualCoins = _pendingScanCoins,
                UseManualCoinsOnly = true
            };

            _shortlist.Clear();
            _shortlist.AddRange(FundingShortlistBuilder.BuildShortlist(_scanMetrics, shortlistOptions));

            if (_shortlist.Count == 0)
            {
                SendLog("⚠️ Shortlist пуст после фильтра funding window — сигналы не сформированы", LogMessageType.System);
                if (finishCycle)
                {
                    FinishCycle();
                }

                return;
            }

            int universeCoins = _scanMetrics
                .Select(m => m.BaseCoin)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count();
            var topEntry = _shortlist[0];
            SendLog(
                $"🎯 Shortlist по спреду: {_shortlist.Count} монет из {universeCoins} (вселенная скана), " +
                $"топ: {topEntry.BaseCoin} spread={topEntry.SpreadFund * 100m:F4}%",
                LogMessageType.System);

            var filteredMetrics = FundingShortlistBuilder.FilterMetricsToShortlist(_scanMetrics, _shortlist);
            var exchangeIds = _exchangeIds.Select(p => p.ValueString).Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
            var exportSignals = FundingSignalEngine.GenerateExportSignals(filteredMetrics, exchangeIds);
            // Top Signals To Export = 0 → без ограничения: экспортируем все пары.
            var signals = (_topSignalsToExport.ValueInt > 0
                    ? exportSignals.Take(_topSignalsToExport.ValueInt)
                    : exportSignals)
                .ToList();

            if (signals.Count == 0)
            {
                SendLog("⚠️ Нет пар для экспорта в CSV", LogMessageType.System);
                if (finishCycle)
                {
                    FinishCycle();
                }

                return;
            }

            string path = _signalsOutputPath.ValueString;
            var previousCsv = SignalCsvParser.ParseFile(path);
            int keptMetrics = SignalCsvKeepLastGoodMetricsLogic.MergeMissingMetrics(signals, previousCsv);
            if (keptMetrics > 0)
            {
                SendLog(
                    $"ℹ️ CSV keep-last-good: {keptMetrics} полей OI/L/S из предыдущего файла",
                    LogMessageType.System);
            }

            var csvRecords = signals.Select(s => s.ToCsvRecord()).ToList();
            if (SignalCsvBaselineFallbackLogic.ShouldSkipCsvExportToPreservePrevious(
                    SignalCsvBaselineFallbackLogic.ContainsOnlyBaselineCoins(csvRecords, string.Empty),
                    SignalCsvBaselineFallbackLogic.PreviousCsvExists(path)))
            {
                SendLog(
                    $"⚠️ CSV не перезаписан: shortlist только BTC/ETH/SOL, предыдущий файл сохранён ({path})",
                    LogMessageType.System);
                if (finishCycle)
                {
                    FinishCycle();
                }

                return;
            }

            _lastSignals.Clear();
            _lastSignals.AddRange(signals);
            SignalCsvWriter.WriteFile(path, signals);
            string fingerprint = SignalCsvParser.BuildFingerprint(csvRecords);

            if (fingerprint != _lastExportFingerprint)
            {
                _lastExportFingerprint = fingerprint;
                SendLog($"📤 CSV экспорт: {signals.Count} сигналов → {path}", LogMessageType.System);
                foreach (var sig in signals.Take(3))
                {
                    SendLog(
                        $"  {sig.Symbol} {sig.LegLongExchange}/{sig.LegShortExchange} spread={sig.SpreadFund * 100m:F4}%",
                        LogMessageType.System);
                }
            }
            else
            {
                SendLog($"📤 CSV без изменений ({signals.Count} сигналов)", LogMessageType.System);
            }

            // phase1: CSV уже доступен executor'у до enrich; lastScan фиксируем сразу.
            _lastScanUtc = DateTime.UtcNow;

            if (finishCycle)
            {
                FinishCycle();
            }
        }

        private void FinishCycle()
        {
            _lastScanUtc = DateTime.UtcNow;
            _scanFetchStartedUtc = DateTime.MinValue;
            _scanProgressDone = 0;
            _scanProgressTotal = 0;
            _state = ShortListScannerState.Cooldown;
            _pendingCatchUpScan = false;
            SendLog($"✅ Цикл shortlist-сканера завершён. Следующий скан в :{_scanAtHourMinute.ValueInt:D2} UTC", LogMessageType.System);
        }

        private void ResetToIdle()
        {
            _scanFetchStartedUtc = DateTime.MinValue;
            _scanProgressDone = 0;
            _scanProgressTotal = 0;
            _state = ShortListScannerState.Idle;
        }

        /// <summary>
        /// Сброс зависшего скана (CoinGlass Playwright или REST funding) по таймауту Scan Hang Timeout.
        /// Heartbeat сбрасывает таймер на phase transition / REST progress — abort только при реальном застое.
        /// </summary>
        private void TryAbortHungScan()
        {
            DateTime now = DateTime.UtcNow;
            int timeoutMin = _scanHangTimeoutMin.ValueInt;
            if (!ShortListScanWatchdogLogic.ShouldAbortHang(_scanFetchStartedUtc, now, timeoutMin))
            {
                return;
            }

            double elapsedMin = (_scanFetchStartedUtc > DateTime.MinValue)
                ? (now - _scanFetchStartedUtc).TotalMinutes
                : 0;

            int done = _scanProgressDone;
            int total = _scanProgressTotal;
            string phase = _state.ToString();

            SendLog(
                ShortListScanWatchdogLogic.FormatAbortMessage(phase, elapsedMin, timeoutMin, done, total),
                LogMessageType.Error);

            List<string> coinsSnapshot = _pendingScanCoins.Count > 0
                ? _pendingScanCoins.ToList()
                : new List<string>();

            bool phase1CsvReady = _lastSignals.Count > 0;
            double minsToFunding = FundingTimingLogic.MinutesToNextUtcHourSettlement(now);
            bool scheduleEmergency = !phase1CsvReady
                && coinsSnapshot.Count > 0
                && ShortListScanWatchdogLogic.ShouldScheduleEmergencyFundingOnly(
                    minsToFunding,
                    _catchUpOpenAtMinutes.ValueInt,
                    _catchUpWarmLeadMinutes.ValueInt,
                    _catchUpMaxMinutesBeforeFunding.ValueInt);

            Interlocked.Increment(ref _fetchGeneration);
            _scanCts?.Cancel();
            _scanCts?.Dispose();
            _scanCts = null;
            _coinGlassFetchInProgress = false;
            _pendingScanCoins.Clear();

            if (phase1CsvReady)
            {
                // CSV уже отдан executor'у — не жжём emergency, закрываем цикл.
                FinishCycle();
                SendLog(
                    "ℹ️ Hang abort после phase1 CSV — enrich отменён, цикл завершён",
                    LogMessageType.System);
                return;
            }

            ResetToIdle();

            if (scheduleEmergency)
            {
                _emergencyFundingOnlyCoins = coinsSnapshot;
                _pendingEmergencyFundingOnly = true;
                SendLog(
                    $"🚑 Hang abort → emergency funding-only запланирован ({coinsSnapshot.Count} монет, до funding {minsToFunding:F0} мин)",
                    LogMessageType.System);
            }
        }

        private List<string> ParseFallbackCoins()
        {
            return _fallbackCoinList.ValueString
                .Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(c => c.Trim().ToUpperInvariant())
                .Where(c => !string.IsNullOrEmpty(c))
                .ToList();
        }

        #region Balance Report

        private void OnBalanceReportPollTick()
        {
            DateTime nowUtc = DateTime.UtcNow;

            if (!_balanceReportInProgress)
            {
                TryUpdateBalanceSnapshot(nowUtc);
            }

            if (_autoSendCurrentBrief.ValueBool
                && FundingTimingLogic.IsScheduledHourMinuteReached(
                    nowUtc,
                    _autoSendCurrentBriefMinute.ValueInt,
                    _lastAutoCurrentBriefUtc))
            {
                _lastAutoCurrentBriefUtc = nowUtc;
                SendBalanceReportAsync(BalanceReportKind.CurrentBrief, autoTriggered: true);
            }

            if (_autoSendOverviewBrief.ValueBool
                && BalanceReportTiming.IsScheduledDayTimeReached(
                    nowUtc,
                    _autoSendOverviewHourUtc.ValueInt,
                    _autoSendOverviewMinuteUtc.ValueInt,
                    _lastAutoOverviewBriefUtc))
            {
                _lastAutoOverviewBriefUtc = nowUtc;
                SendBalanceReportAsync(BalanceReportKind.OverviewBrief, autoTriggered: true);
            }
        }

        // Слепок «лучший за час»: записываем, как только наступила минута снятия, и ДОПОЛНЯЕМ
        // его в течение часа по мере подключения остальных бирж. Иначе снимок, сделанный в момент,
        // когда успела подняться лишь часть бирж (например, только OKX вместо четырёх), занижает
        // баланс и отчёт «час-к-часу» расходится с реальным live-балансом.
        private void TryUpdateBalanceSnapshot(DateTime nowUtc)
        {
            if (nowUtc.Minute < _balanceSnapshotAtMinute.ValueInt)
            {
                return; // минута снятия в этом часе ещё не наступила
            }

            _balanceReportInProgress = true;
            try
            {
                BalanceSnapshot snapshot = BalanceSnapshotCollector.CollectLive(ParseExcludedExchanges());

                // Нулевой слепок (нет ни одной биржи с положительным балансом) не пишем —
                // повторим на следующем тике, когда балансы появятся (self-heal в пределах часа).
                if (!snapshot.HasFunds)
                {
                    return;
                }

                DateTime slot = new DateTime(
                    nowUtc.Year,
                    nowUtc.Month,
                    nowUtc.Day,
                    nowUtc.Hour,
                    _balanceSnapshotAtMinute.ValueInt,
                    0,
                    DateTimeKind.Utc);
                snapshot.TimestampUtc = slot;

                int exchangeCount = CountConnectedExchanges(snapshot);
                bool newHour = slot != _currentSnapshotSlotUtc;

                // В уже записанном часе обновляем слепок, только если подключилось БОЛЬШЕ бирж,
                // чем было зафиксировано — чтобы дополнить частичный снимок, а не затирать полный.
                if (!newHour && exchangeCount <= _currentSnapshotExchangeCount)
                {
                    return;
                }

                BalanceSnapshotStore.UpsertSnapshot(_balanceSnapshotsPath.ValueString, snapshot);
                _currentSnapshotSlotUtc = slot;
                _currentSnapshotExchangeCount = exchangeCount;
                _lastBalanceSnapshotUtc = nowUtc;

                SendLog(
                    newHour
                        ? $"💾 Balance snapshot: ${snapshot.Total:N2} ({exchangeCount} бирж) → {_balanceSnapshotsPath.ValueString}"
                        : $"💾 Balance snapshot дополнен: ${snapshot.Total:N2} ({exchangeCount} бирж подключено) → {_balanceSnapshotsPath.ValueString}",
                    LogMessageType.System);
            }
            catch (Exception ex)
            {
                SendLog($"⚠️ Balance snapshot error: {ex.Message}", LogMessageType.Error);
            }
            finally
            {
                _balanceReportInProgress = false;
            }
        }

        // Число бирж с ПОЛОЖИТЕЛЬНЫМ балансом в слепке (ключи без служебного TOTAL). Метрика
        // «полноты»: биржа в статусе Connect, но с ещё не прогруженным портфелем (баланс 0) НЕ
        // считается полной. Иначе частичный слепок с нулём по бирже навсегда блокирует дополнение,
        // когда эта биржа реально прогрузится (счёт бирж не растёт → обновление пропускается).
        private static int CountConnectedExchanges(BalanceSnapshot snapshot)
        {
            return snapshot.ExchangeBalances.Count(k =>
                !string.Equals(k.Key, BalanceSnapshotStore.TotalExchangeKey, StringComparison.OrdinalIgnoreCase)
                && k.Value > 0m);
        }

        private IEnumerable<string> ParseExcludedExchanges()
        {
            return _balanceExcludedExchanges.ValueString
                .Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim())
                .Where(x => !string.IsNullOrEmpty(x));
        }

        private void SendPositionsReportAsync()
        {
            Task.Run(() =>
            {
                try
                {
                    PortfolioPositionsSnapshot snapshot =
                        PortfolioPositionsCollector.CollectLive(ParseExcludedExchanges());
                    string report = PortfolioPositionsReportBuilder.Build(snapshot);
                    SendReportToTelegram(report);
                    SendLog(
                        $"📨 Positions report ({snapshot.Rows.Count} портфелей) отправлен в Telegram",
                        LogMessageType.System);
                }
                catch (Exception ex)
                {
                    SendLog($"⚠️ Positions report error: {ex.Message}", LogMessageType.Error);
                }
            });
        }

        private void SendBalanceReportAsync(BalanceReportKind kind, bool autoTriggered)
        {
            Task.Run(() =>
            {
                try
                {
                    string report = BalanceReportBuilder.Build(
                        kind,
                        _balanceSnapshotsPath.ValueString,
                        _overviewCompareHours.ValueInt,
                        out string error);

                    if (!string.IsNullOrEmpty(error))
                    {
                        // Истории в CSV пока нет — отдаём live-балансы «сейчас», чтобы кнопка всегда работала.
                        string live = BalanceReportBuilder.BuildLiveCurrent(
                            kind,
                            ParseExcludedExchanges(),
                            $"⚠️ Сравнение с историей недоступно: {error}");

                        SendReportToTelegram(live);
                        SendLog($"📨 Balance report ({kind}) → live (нет истории CSV): {error}", LogMessageType.System);
                        return;
                    }

                    SendReportToTelegram(report);

                    string trigger = autoTriggered ? "auto" : "manual";
                    SendLog($"📨 Balance report ({kind}, {trigger}) отправлен в Telegram", LogMessageType.System);
                }
                catch (Exception ex)
                {
                    SendLog($"⚠️ Balance report error: {ex.Message}", LogMessageType.Error);
                }
            });
        }

        private void SendReportToTelegram(string reportText)
        {
            foreach (string chunk in BalanceReportMessenger.SplitForTelegram(reportText))
            {
                SendNewLogMessage(chunk, LogMessageType.User);
                MirrorToSecondaryTelegram(chunk, LogMessageType.User);
                DeliverToExtraRecipients(chunk, LogMessageType.User);
            }
        }

        private void OnBalanceReportButtonClick(object sender, EventArgs e)
        {
            if (sender is not Button button || button.Tag is not BalanceReportKind kind)
            {
                return;
            }

            SendBalanceReportAsync(kind, autoTriggered: false);
        }

        private static readonly System.Drawing.Color OsBackDark = System.Drawing.Color.FromArgb(17, 18, 23);
        private static readonly System.Drawing.Color OsBackLight = System.Drawing.Color.FromArgb(21, 26, 30);
        private static readonly System.Drawing.Color OsBorder = System.Drawing.Color.FromArgb(53, 57, 67);
        private static readonly System.Drawing.Color OsTextGray = System.Drawing.Color.FromArgb(154, 156, 158);
        private static readonly System.Drawing.Color OsTextWhite = System.Drawing.Color.FromArgb(238, 239, 255);
        private static readonly System.Drawing.Color OsAccent = System.Drawing.Color.FromArgb(255, 85, 0);

        private void CreateBalanceReportUi()
        {
            if (!MainWindow.GetDispatcher.CheckAccess())
            {
                MainWindow.GetDispatcher.Invoke(CreateBalanceReportUi);
                return;
            }

            try
            {
                _balanceReportHost = new WindowsFormsHost();
                _balanceReportPanel = new FlowLayoutPanel
                {
                    Dock = DockStyle.Fill,
                    FlowDirection = FlowDirection.TopDown,
                    WrapContents = false,
                    AutoScroll = true,
                    BackColor = OsBackDark,
                    Padding = new Padding(14)
                };

                _balanceReportPanel.Controls.Add(CreateBalanceReportLabel(
                    "ОТЧЁТЫ ПО БАЛАНСУ",
                    new Font("Segoe UI", 11F, FontStyle.Bold),
                    OsAccent,
                    new Padding(2, 0, 0, 2)));
                _balanceReportPanel.Controls.Add(CreateBalanceReportLabel(
                    "Отправка отчёта в Telegram из ежечасных слепков балансов бирж",
                    new Font("Segoe UI", 8.25F, FontStyle.Regular),
                    OsTextGray,
                    new Padding(2, 0, 0, 12)));

                AddBalanceReportButton("Текущий кратко", BalanceReportKind.CurrentBrief);
                AddBalanceReportButton("Текущий подробно", BalanceReportKind.CurrentDetailed);
                AddBalanceReportButton("Обзор кратко", BalanceReportKind.OverviewBrief);
                AddBalanceReportButton("Обзор подробно", BalanceReportKind.OverviewDetailed);

                _balanceReportHost.Child = _balanceReportPanel;
                ParamGuiSettings.CreateCustomTab("Balance Report").AddChildren(_balanceReportHost);
                UpdateBalanceReportButtons();
            }
            catch (Exception ex)
            {
                SendLog($"Ошибка создания вкладки Balance Report: {ex.Message}", LogMessageType.Error);
            }
        }

        private static Label CreateBalanceReportLabel(string text, Font font, System.Drawing.Color color, Padding margin)
        {
            return new Label
            {
                Text = text,
                AutoSize = true,
                Font = font,
                ForeColor = color,
                BackColor = System.Drawing.Color.Transparent,
                Margin = margin
            };
        }

        private void AddBalanceReportButton(string caption, BalanceReportKind kind)
        {
            var button = new Button
            {
                Text = caption,
                Tag = kind,
                Width = 280,
                Height = 38,
                Margin = new Padding(0, 0, 0, 8),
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
            button.FlatAppearance.MouseOverBackColor = System.Drawing.Color.FromArgb(30, 36, 42);
            button.FlatAppearance.MouseDownBackColor = OsAccent;

            button.MouseEnter += OnBalanceReportButtonMouseEnter;
            button.MouseLeave += OnBalanceReportButtonMouseLeave;
            button.EnabledChanged += OnBalanceReportButtonEnabledChanged;
            button.Click += OnBalanceReportButtonClick;
            _balanceReportButtons.Add(button);
            _balanceReportPanel.Controls.Add(button);
        }

        private void OnBalanceReportButtonMouseEnter(object sender, EventArgs e)
        {
            if (sender is Button button && button.Enabled)
            {
                button.FlatAppearance.BorderColor = OsAccent;
                button.ForeColor = OsAccent;
            }
        }

        private void OnBalanceReportButtonMouseLeave(object sender, EventArgs e)
        {
            if (sender is Button button)
            {
                button.FlatAppearance.BorderColor = button.Enabled ? OsBorder : System.Drawing.Color.FromArgb(40, 42, 48);
                button.ForeColor = button.Enabled ? OsTextWhite : OsTextGray;
            }
        }

        private void OnBalanceReportButtonEnabledChanged(object sender, EventArgs e)
        {
            if (sender is not Button button)
            {
                return;
            }

            button.BackColor = button.Enabled ? OsBackLight : OsBackDark;
            button.ForeColor = button.Enabled ? OsTextWhite : OsTextGray;
            button.FlatAppearance.BorderColor = button.Enabled ? OsBorder : System.Drawing.Color.FromArgb(40, 42, 48);
        }

        private void UpdateBalanceReportButtons()
        {
            if (_balanceReportButtons.Count == 0)
            {
                return;
            }

            void Update()
            {
                bool enabled = !_isDisposed;
                foreach (Button button in _balanceReportButtons)
                {
                    button.Enabled = enabled;
                }
            }

            if (_balanceReportPanel.InvokeRequired)
            {
                _balanceReportPanel.Invoke(new Action(Update));
                return;
            }

            Update();
        }

        private void DisposeBalanceReportUi()
        {
            foreach (Button button in _balanceReportButtons)
            {
                button.Click -= OnBalanceReportButtonClick;
                button.MouseEnter -= OnBalanceReportButtonMouseEnter;
                button.MouseLeave -= OnBalanceReportButtonMouseLeave;
                button.EnabledChanged -= OnBalanceReportButtonEnabledChanged;
            }

            _balanceReportButtons.Clear();

            if (_balanceReportHost?.Child != null)
            {
                _balanceReportHost.Child = null;
            }

            _balanceReportPanel = null;
            _balanceReportHost = null;
        }

        #endregion

        #region UI

        private void CreateServiceTable()
        {
            if (!MainWindow.GetDispatcher.CheckAccess())
            {
                MainWindow.GetDispatcher.Invoke(CreateServiceTable);
                return;
            }

            try
            {
                _host = new WindowsFormsHost();
                _grid = DataGridFactory.GetDataGridView(
                    DataGridViewSelectionMode.FullRowSelect,
                    DataGridViewAutoSizeRowsMode.AllCellsExceptHeaders);
                _host.Child = _grid;
                BuildTableColumns();
                ParamGuiSettings.CreateCustomTab("ShortList Scan").AddChildren(_host);
            }
            catch (Exception ex)
            {
                SendLog($"Ошибка создания таблицы: {ex.Message}", LogMessageType.Error);
            }
        }

        private void BuildTableColumns()
        {
            if (_grid == null)
            {
                return;
            }

            _grid.Columns.Clear();
            foreach (string col in new[]
                     {
                         "Coin", "Spread", "Exchanges", "NextFunding", "CoinGlass", "Status"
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

        private void UpdateScanTable()
        {
            if (_grid == null)
            {
                return;
            }

            if (_grid.InvokeRequired)
            {
                _grid.Invoke(UpdateScanTable);
                return;
            }

            try
            {
                _grid.Rows.Clear();

                foreach (var entry in _shortlist)
                {
                    var row = new DataGridViewRow();
                    row.CreateCells(_grid,
                        entry.BaseCoin,
                        entry.SpreadFund.ToString("F6"),
                        entry.ExchangeCount,
                        entry.NearestFundingUtc.ToString("HH:mm:ss"),
                        _lastCoinGlassSource,
                        _state.ToString());
                    row.DefaultCellStyle.BackColor = System.Drawing.Color.LightGreen;
                    _grid.Rows.Add(row);
                }

                foreach (var coin in _pendingScanCoins
                             .Where(c => !_shortlist.Any(s => string.Equals(s.BaseCoin, c, StringComparison.OrdinalIgnoreCase)))
                             .Take(15))
                {
                    var row = new DataGridViewRow();
                    row.CreateCells(_grid, coin, "", "", "", _lastCoinGlassSource, "Pending");
                    _grid.Rows.Add(row);
                }

                var statusRow = new DataGridViewRow();
                statusRow.CreateCells(_grid,
                    "STATUS",
                    $"Signals: {_lastSignals.Count}",
                    $"Metrics: {_scanMetrics.Count}",
                    _lastScanUtc == DateTime.MinValue ? "—" : _lastScanUtc.ToString("HH:mm:ss"),
                    _lastCoinGlassSource,
                    _state.ToString());
                statusRow.DefaultCellStyle.BackColor = System.Drawing.Color.LightBlue;
                _grid.Rows.Add(statusRow);
            }
            catch (Exception ex)
            {
                SendLog($"Ошибка таблицы: {ex.Message}", LogMessageType.Error);
            }
        }

        #endregion

        private void DeleteBot()
        {
            if (_isDisposed)
            {
                return;
            }

            _isDisposed = true;
            _regimeMonitoringActive = false;
            _balanceReportMonitoringActive = false;
            _pollingActive = false;
            CancelActiveScan();
            StopPolling();
            DeleteEvent -= DeleteBot;
            ParametrsChangeByUser -= OnParametersChangedByUser;
            DisposeBalanceReportUi();

            try
            {
                _tradableRefreshCts?.Cancel();
                _tradableRefreshCts?.Dispose();
            }
            catch
            {
            }

            // _tradableCache — общий на процесс (SharedTradableInstrumentsRegistry): не чистим при удалении
            // одного бота, иначе другие сканеры вынуждены заново тянуть каталоги. Кэш мал и живёт с процессом.

            lock (_sync)
            {
                _scanMetrics.Clear();
                _shortlist.Clear();
                _lastSignals.Clear();
                _perExchangeShortlist.Clear();
                _pendingScanCoins.Clear();
                _emergencyFundingOnlyCoins.Clear();
                _pendingEmergencyFundingOnly = false;
            }

            if (_host?.Child != null)
            {
                _host.Child = null;
            }

            _grid = null;
            _host = null;
            SendLog("🛑 FundingShortListSignalCarryTradeBot остановлен", LogMessageType.System);
            _secondaryTelegram.CommandReceived -= OnSecondaryTelegramCommand;
            _secondaryTelegram.Dispose();
            _mainTgFanout.Dispose();
            _secondTgFanout.Dispose();
        }

        public override string GetNameStrategyType() => ShortListScannerVersion.BotName;
        public override void ShowIndividualSettingsDialog() { }

        private void SendLog(string msg, LogMessageType t)
        {
            SendNewLogMessage(msg, t);
            MirrorToSecondaryTelegram(msg, t);
            DeliverToExtraRecipients(msg, t);
        }
    }

    public static class ShortListScannerVersion
    {
        public const string Version = "1.8.12";
        public const string BotName = "FundingShortListSignalCarryTradeBot";
    }

    public enum ShortListScannerState
    {
        Idle,
        FetchingCoinGlass,
        FetchingFundingRest,
        GeneratingSignals,
        Cooldown
    }
}
