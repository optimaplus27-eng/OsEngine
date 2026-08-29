/**
 * ManagerBot — управление платформой OsEngine и Windows-сервером.
 * Не торгует: принимает команды из Telegram и UI, выполняет bat-скрипты и отдаёт статус.
 */
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime;
using System.Threading;
using System.Windows.Forms;
using System.Windows.Forms.Integration;
using OsEngine;
using OsEngine.Entity;
using OsEngine.Logging;
using OsEngine.OsTrader.Panels;
using OsEngine.OsTrader.Panels.Attributes;
using OsEngine.Robots.Arbitrage;
using OsEngine.Robots.Management;

namespace OsEngine.Robots.CustomBots
{
    [Bot("ManagerBot")]
    public class ManagerBot : BotPanel
    {
        private const int ExtraRecipientSlots = 3;
        private const int WhitelistChatIdSlots = 3;

        private StrategyParameterString _regime;
        private StrategyParameterString _stopBatPath;
        private StrategyParameterString _restartBatPath;
        private StrategyParameterString _startLightBatPath;
        private StrategyParameterInt _rebootDelaySec;
        private StrategyParameterInt _restartStartDelaySec;

        private StrategyParameterString _plannedRestartWatchdog;
        private StrategyParameterInt _memoryRestartThresholdMb;
        private StrategyParameterInt _memorySustainMin;
        private StrategyParameterInt _zombieHardThreshold;
        private StrategyParameterInt _zombieWindowMin;
        private StrategyParameterInt _minUptimeBeforeRestartMin;
        private StrategyParameterInt _watchdogProbeSec;

        private System.Threading.Timer _watchdogTimer;
        private DateTime _memoryBreachSinceUtc = DateTime.MinValue;
        private DateTime _lastWatchdogLogUtc = DateTime.MinValue;
        private DateTime _lastWatchdogDeferLogUtc = DateTime.MinValue;
        private volatile bool _plannedRestartTriggered;

        private StrategyParameterBool _secondTgEnabled;
        private StrategyParameterString _secondTgBotToken;
        private StrategyParameterString _secondTgChatId;
        private StrategyParameterString _secondTgLevel;

        private StrategyParameterBool _whitelistEnabled;
        private readonly List<StrategyParameterString> _whitelistExtraChatIds = new List<StrategyParameterString>();

        private readonly List<StrategyParameterString> _mainTgExtraChatIds = new List<StrategyParameterString>();
        private readonly List<StrategyParameterString> _mainTgExtraLevels = new List<StrategyParameterString>();
        private readonly List<StrategyParameterString> _secondTgExtraChatIds = new List<StrategyParameterString>();
        private readonly List<StrategyParameterString> _secondTgExtraLevels = new List<StrategyParameterString>();

        private readonly SecondaryTelegramNotifier _secondaryTelegram = new SecondaryTelegramNotifier();
        private readonly TelegramFanoutNotifier _mainTgFanout = new TelegramFanoutNotifier();
        private readonly TelegramFanoutNotifier _secondTgFanout = new TelegramFanoutNotifier();

        private readonly object _actionSync = new object();
        private volatile bool _isDisposed;
        private volatile bool _actionInProgress;

        private WindowsFormsHost _controlHost;
        private FlowLayoutPanel _controlPanel;
        private ToolTip _toolTip;
        private readonly List<Button> _controlButtons = new List<Button>();

        private ManagerScriptExecutor _scriptExecutor;

        public ManagerBot(string name, StartProgram startProgram) : base(name, startProgram)
        {
            if (startProgram is StartProgram.IsOsOptimizer or StartProgram.IsTester)
            {
                return;
            }

            InitializeParameters();
            RefreshScriptExecutor();
            CreateControlUi();

            _secondaryTelegram.CommandReceived += OnTelegramCommand;
            _secondaryTelegram.UnauthorizedCommandReceived += OnUnauthorizedTelegramCommand;
            ConfigureSecondaryTelegram();

            ParametrsChangeByUser += OnParametersChangedByUser;
            DeleteEvent += DeleteBot;
            StartWatchdogTimer();

            SendLog($"✅ {ManagerBotVersion.LogName} v{ManagerBotVersion.Version} инициализирован (управление OsEngine / Windows)", LogMessageType.System);
            SendLog($"⏹ Stop: {_stopBatPath.ValueString}", LogMessageType.System);
            SendLog($"🔄 Restart: {_restartBatPath.ValueString}", LogMessageType.System);
            SendLog(
                $"🩺 Planned restart watchdog: {_plannedRestartWatchdog.ValueString} " +
                $"(RAM≥{_memoryRestartThresholdMb.ValueInt} MB × {_memorySustainMin.ValueInt} мин; " +
                $"zombie HARD≥{_zombieHardThreshold.ValueInt}/{_zombieWindowMin.ValueInt} мин)",
                LogMessageType.System);
        }

        private void InitializeParameters()
        {
            ParamGuiSettings.Title = "Manager Bot";
            ParamGuiSettings.Height = 720;
            ParamGuiSettings.Width = 640;

            const string settingsTab = "Settings";
            const string pathsTab = "Scripts";
            const string telegramTab = "Telegram (доп.)";
            const string mainTelegramTab = "Telegram (осн.)";
            const string securityTab = "Security";

            const string watchdogTab = "Watchdog";

            _regime = CreateParameter("Regime", "Off", new[] { "Off", "On" }, settingsTab);
            _stopBatPath = CreateParameter("Stop OsEngine Bat", ManagerBotPaths.DefaultStopBat, pathsTab);
            _restartBatPath = CreateParameter("Restart OsEngine Bat", ManagerBotPaths.DefaultRestartBat, pathsTab);
            _startLightBatPath = CreateParameter("Start OsEngine Light Bat", ManagerBotPaths.DefaultStartLightBat, pathsTab);
            _rebootDelaySec = CreateParameter("Reboot Delay Sec", 60, 15, 600, 5, settingsTab);
            _restartStartDelaySec = CreateParameter("Restart Start Delay Sec", 15, 3, 120, 5, settingsTab);

            _plannedRestartWatchdog = CreateParameter(
                "Planned Restart Watchdog",
                "On",
                new[] { "Off", "On" },
                watchdogTab);
            _memoryRestartThresholdMb = CreateParameter(
                "Memory Restart Threshold MB",
                ManagerPlannedRestartLogic.DefaultMemoryThresholdMb,
                512,
                16384,
                128,
                watchdogTab);
            _memorySustainMin = CreateParameter(
                "Memory Sustain (min)",
                ManagerPlannedRestartLogic.DefaultMemorySustainMin,
                1,
                180,
                1,
                watchdogTab);
            _zombieHardThreshold = CreateParameter(
                "Zombie HARD Restart Count",
                ManagerPlannedRestartLogic.DefaultZombieHardThreshold,
                1,
                100,
                1,
                watchdogTab);
            _zombieWindowMin = CreateParameter(
                "Zombie Window (min)",
                ManagerPlannedRestartLogic.DefaultZombieWindowMin,
                5,
                240,
                5,
                watchdogTab);
            _minUptimeBeforeRestartMin = CreateParameter(
                "Min Uptime Before Restart (min)",
                ManagerPlannedRestartLogic.DefaultMinUptimeMin,
                5,
                360,
                5,
                watchdogTab);
            _watchdogProbeSec = CreateParameter(
                "Watchdog Probe (sec)",
                ManagerPlannedRestartLogic.DefaultProbeIntervalSec,
                30,
                600,
                10,
                watchdogTab);

            _secondTgEnabled = CreateParameter("Доп. Telegram вкл.", false, telegramTab);
            _secondTgBotToken = CreateParameter("Доп. Telegram Bot Token", string.Empty, telegramTab);
            _secondTgChatId = CreateParameter("Доп. Telegram Chat Id", string.Empty, telegramTab);
            _secondTgLevel = CreateParameter(
                "Доп. Telegram уровень",
                SecondaryTelegramLevels.UserError,
                SecondaryTelegramLevels.All3,
                telegramTab);

            _whitelistEnabled = CreateParameter("Whitelist chat id вкл.", true, securityTab);
            for (int i = 1; i <= WhitelistChatIdSlots; i++)
            {
                _whitelistExtraChatIds.Add(CreateParameter(
                    $"Whitelist Chat Id {i}",
                    string.Empty,
                    securityTab));
            }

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

        private void RefreshScriptExecutor()
        {
            _scriptExecutor = new ManagerScriptExecutor(new ManagerBotPaths(
                _stopBatPath?.ValueString,
                _restartBatPath?.ValueString,
                _startLightBatPath?.ValueString));
        }

        private void RequestGracefulOsEngineShutdown()
        {
            if (!MainWindow.GetDispatcher.CheckAccess())
            {
                MainWindow.GetDispatcher.Invoke(RequestGracefulOsEngineShutdown);
                return;
            }

            System.Windows.Application.Current?.MainWindow?.Close();
        }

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

            _secondaryTelegram.ConfigureCommands(ManagerTelegramMenuFactory.Create());
            ConfigureTelegramWhitelist();
            ConfigureExtraTelegramRecipients();
        }

        private void ConfigureTelegramWhitelist()
        {
            if (_whitelistEnabled == null || _secondTgEnabled == null)
            {
                return;
            }

            bool filterEnabled = _secondTgEnabled.ValueBool && _whitelistEnabled.ValueBool;
            var extraIds = new List<string>();
            for (int i = 0; i < _whitelistExtraChatIds.Count; i++)
            {
                extraIds.Add(_whitelistExtraChatIds[i]?.ValueString);
            }

            IReadOnlyList<string> whitelist = ManagerTelegramChatWhitelist.Build(
                _secondTgChatId.ValueString,
                extraIds);

            _secondaryTelegram.ConfigureAuthorizedChatIds(whitelist, filterEnabled);
        }

        private void ConfigureExtraTelegramRecipients()
        {
            string mainToken = string.Empty;
            try
            {
                mainToken = ServerTelegram.GetServer()?.BotToken ?? string.Empty;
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

        private void OnParametersChangedByUser()
        {
            RefreshScriptExecutor();
            ConfigureSecondaryTelegram();
            UpdateControlButtons();
            StartWatchdogTimer();
        }

        private void StartWatchdogTimer()
        {
            int probeSec = Math.Max(30, _watchdogProbeSec?.ValueInt ?? ManagerPlannedRestartLogic.DefaultProbeIntervalSec);
            int dueMs = probeSec * 1000;
            _watchdogTimer?.Dispose();
            _watchdogTimer = new System.Threading.Timer(_ => WatchdogTick(), null, dueMs, dueMs);
        }

        private void WatchdogTick()
        {
            if (_isDisposed || _plannedRestartTriggered)
            {
                return;
            }

            try
            {
                bool regimeOn = string.Equals(_regime?.ValueString, "On", StringComparison.OrdinalIgnoreCase);
                bool watchdogOn = string.Equals(
                    _plannedRestartWatchdog?.ValueString,
                    "On",
                    StringComparison.OrdinalIgnoreCase);

                ManagerStatusSnapshot status = ManagerStatusCollector.Collect();
                long workingSetMb = status.CurrentWorkingSetMb > 0
                    ? status.CurrentWorkingSetMb
                    : status.OsEngineWorkingSetMb;

                DateTime nowUtc = DateTime.UtcNow;
                bool memoryBreached = ManagerPlannedRestartLogic.IsMemoryBreached(
                    workingSetMb,
                    _memoryRestartThresholdMb.ValueInt);
                _memoryBreachSinceUtc = ManagerPlannedRestartLogic.UpdateBreachSinceUtc(
                    memoryBreached,
                    _memoryBreachSinceUtc,
                    nowUtc);

                TimeSpan uptime = TimeSpan.Zero;
                if (status.OsEngineStartTimeLocal.HasValue)
                {
                    uptime = DateTime.Now - status.OsEngineStartTimeLocal.Value;
                    if (uptime < TimeSpan.Zero)
                    {
                        uptime = TimeSpan.Zero;
                    }
                }

                string logDir = Path.Combine(Environment.CurrentDirectory, "Engine", "Log");
                int zombieCount = ManagerPlannedRestartLogic.CountZombieHardInLogDirectory(
                    logDir,
                    DateTime.Now,
                    ManagerPlannedRestartLogic.DefaultLogTailLines,
                    _zombieWindowMin.ValueInt);

                ManagerPlannedRestartReason reason = ManagerPlannedRestartLogic.Evaluate(
                    regimeOn,
                    watchdogOn,
                    _actionInProgress,
                    uptime,
                    _minUptimeBeforeRestartMin.ValueInt,
                    workingSetMb,
                    _memoryRestartThresholdMb.ValueInt,
                    _memoryBreachSinceUtc,
                    nowUtc,
                    _memorySustainMin.ValueInt,
                    zombieCount,
                    _zombieHardThreshold.ValueInt);

                MaybeLogWatchdogProbe(workingSetMb, zombieCount, memoryBreached, watchdogOn, regimeOn);

                if (reason == ManagerPlannedRestartReason.None)
                {
                    return;
                }

                int liveOpenCount = ManagerLivePositionCounter.Count();
                ManagerWatchdogDeferReason defer = ManagerPlannedRestartLogic.ResolveDefer(
                    liveOpenCount,
                    nowUtc,
                    ManagerPlannedRestartLogic.DefaultFundingBufferMinutes);
                if (defer != ManagerWatchdogDeferReason.None)
                {
                    MaybeLogWatchdogDefer(defer, liveOpenCount, nowUtc);
                    return;
                }

                if (reason == ManagerPlannedRestartReason.Memory)
                {
                    TryCompactLohOnce();
                    ManagerStatusSnapshot afterStatus = ManagerStatusCollector.Collect();
                    long afterMb = afterStatus.CurrentWorkingSetMb > 0
                        ? afterStatus.CurrentWorkingSetMb
                        : afterStatus.OsEngineWorkingSetMb;
                    if (ManagerPlannedRestartLogic.ShouldCancelMemoryRestartAfterCompact(
                            afterMb,
                            _memoryRestartThresholdMb.ValueInt))
                    {
                        _memoryBreachSinceUtc = DateTime.MinValue;
                        SendLog(
                            $"🩺 Watchdog: GC compact, WS {workingSetMb}→{afterMb} MB < {_memoryRestartThresholdMb.ValueInt} — рестарт отменён",
                            LogMessageType.System);
                        return;
                    }

                    workingSetMb = afterMb;
                }

                TriggerPlannedRestart(reason, workingSetMb, zombieCount);
            }
            catch (Exception ex)
            {
                if (!_isDisposed)
                {
                    SendLog($"⚠️ Planned restart watchdog: {ex.Message}", LogMessageType.Error);
                }
            }
        }

        private static void TryCompactLohOnce()
        {
            try
            {
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            }
            catch
            {
            }
        }

        private void MaybeLogWatchdogDefer(
            ManagerWatchdogDeferReason defer,
            int liveOpenCount,
            DateTime nowUtc)
        {
            if (!ManagerPlannedRestartLogic.ShouldLogDefer(
                    _lastWatchdogDeferLogUtc,
                    nowUtc,
                    ManagerPlannedRestartLogic.DefaultDeferLogIntervalSec))
            {
                return;
            }

            _lastWatchdogDeferLogUtc = nowUtc;
            string message = ManagerPlannedRestartLogic.FormatDeferMessage(defer, liveOpenCount, nowUtc);
            if (!string.IsNullOrWhiteSpace(message))
            {
                SendLog(message, LogMessageType.System);
            }
        }

        private void MaybeLogWatchdogProbe(
            long workingSetMb,
            int zombieCount,
            bool memoryBreached,
            bool watchdogOn,
            bool regimeOn)
        {
            DateTime nowUtc = DateTime.UtcNow;
            if (_lastWatchdogLogUtc.Year > 1970 && (nowUtc - _lastWatchdogLogUtc).TotalMinutes < 15)
            {
                return;
            }

            if (!watchdogOn || !regimeOn)
            {
                return;
            }

            if (!memoryBreached && zombieCount <= 0)
            {
                return;
            }

            _lastWatchdogLogUtc = nowUtc;
            SendLog(
                $"🩺 Watchdog probe: WS={workingSetMb} MB" +
                (memoryBreached
                    ? $" (breach since {_memoryBreachSinceUtc:HH:mm:ss} UTC)"
                    : string.Empty) +
                $", zombie HARD×{zombieCount}/{_zombieWindowMin.ValueInt}м",
                LogMessageType.System);
        }

        private void TriggerPlannedRestart(
            ManagerPlannedRestartReason reason,
            long workingSetMb,
            int zombieCount)
        {
            lock (_actionSync)
            {
                if (_plannedRestartTriggered || _actionInProgress || _isDisposed)
                {
                    return;
                }

                _plannedRestartTriggered = true;
                _actionInProgress = true;
            }

            string message = ManagerPlannedRestartLogic.FormatTriggerMessage(
                reason,
                workingSetMb,
                _memoryRestartThresholdMb.ValueInt,
                _memorySustainMin.ValueInt,
                zombieCount,
                _zombieHardThreshold.ValueInt,
                _zombieWindowMin.ValueInt);

            SendLog(message, LogMessageType.User);
            NotifyUser(message, fromTelegram: _secondaryTelegram.IsConfigured);

            Thread worker = new Thread(() =>
            {
                try
                {
                    DeliverResult(
                        _scriptExecutor.RestartOsEngineGraceful(
                            RequestGracefulOsEngineShutdown,
                            _restartStartDelaySec.ValueInt),
                        fromTelegram: _secondaryTelegram.IsConfigured);
                }
                catch (Exception ex)
                {
                    _plannedRestartTriggered = false;
                    SendLog($"❌ Planned restart failed: {ex.Message}", LogMessageType.Error);
                }
                finally
                {
                    _actionInProgress = false;
                    if (!_isDisposed)
                    {
                        UpdateControlButtons();
                    }
                }
            })
            {
                IsBackground = true,
                Name = "ManagerBotPlannedRestart"
            };
            worker.Start();
        }

        private void OnUnauthorizedTelegramCommand(string command, string chatId)
        {
            string message =
                $"⛔ Отклонена Telegram-команда /{command} от chat id {chatId} (не в whitelist).";
            SendLog(message, LogMessageType.Error);
        }

        private void OnTelegramCommand(string command)
        {
            if (_isDisposed || _regime.ValueString != "On")
            {
                _secondaryTelegram.Send("⚠️ ManagerBot выключен (Regime = Off).");
                return;
            }

            if (!ManagerCommandRouter.TryResolve(command, out ManagerBotAction action))
            {
                return;
            }

            _secondaryTelegram.Send(ManagerBotUiHints.GetAckMessage(action));
            SendLog($"📲 Telegram → {action}", LogMessageType.System);
            ExecuteActionAsync(action, fromTelegram: true);
        }

        private void ExecuteActionAsync(ManagerBotAction action, bool fromTelegram)
        {
            lock (_actionSync)
            {
                if (_actionInProgress)
                {
                    NotifyUser("⚠️ Команда уже выполняется, дождитесь завершения.", fromTelegram);
                    return;
                }

                _actionInProgress = true;
            }

            UpdateControlButtons();

            Thread worker = new Thread(() => RunAction(action, fromTelegram))
            {
                IsBackground = true,
                Name = "ManagerBotAction"
            };
            worker.Start();
        }

        private void RunAction(ManagerBotAction action, bool fromTelegram)
        {
            try
            {
                if (_isDisposed)
                {
                    return;
                }

                switch (action)
                {
                    case ManagerBotAction.StopOsEngine:
                        DeliverResult(_scriptExecutor.StopOsEngineGraceful(RequestGracefulOsEngineShutdown), fromTelegram);
                        break;

                    case ManagerBotAction.RestartOsEngine:
                        DeliverResult(
                            _scriptExecutor.RestartOsEngineGraceful(
                                RequestGracefulOsEngineShutdown,
                                _restartStartDelaySec.ValueInt),
                            fromTelegram);
                        break;

                    case ManagerBotAction.RebootServer:
                        DeliverResult(
                            _scriptExecutor.RebootServerGraceful(
                                RequestGracefulOsEngineShutdown,
                                _rebootDelaySec.ValueInt),
                            fromTelegram);
                        break;

                    case ManagerBotAction.ShowStatus:
                        string status = ManagerStatusFormatter.Format(ManagerStatusCollector.Collect());
                        DeliverUserFacingMessage(status, LogMessageType.User, fromTelegram);
                        break;

                    case ManagerBotAction.ShowBotsReport:
                        string botsReport = ManagerBotsReportFormatter.Format(ManagerBotsReportCollector.Collect());
                        DeliverUserFacingMessage(botsReport, LogMessageType.User, fromTelegram);
                        break;
                }
            }
            catch (Exception ex)
            {
                if (fromTelegram)
                {
                    DeliverUserFacingMessage($"❌ Ошибка: {ex.Message}", LogMessageType.Error, true);
                    SendNewLogMessage(ex.ToString(), LogMessageType.Error);
                }
                else
                {
                    SendLog(ex.ToString(), LogMessageType.Error);
                }
            }
            finally
            {
                _actionInProgress = false;
                if (!_isDisposed)
                {
                    UpdateControlButtons();
                }
            }
        }

        private void DeliverResult(ManagerScriptResult result, bool fromTelegram)
        {
            string prefix = result.Success ? "✅" : "❌";
            string message = $"{prefix} {result.Message}";
            DeliverUserFacingMessage(message, result.Success ? LogMessageType.User : LogMessageType.Error, fromTelegram);
        }

        private void DeliverUserFacingMessage(string message, LogMessageType type, bool fromTelegram)
        {
            if (fromTelegram)
            {
                NotifyUser(message, true);
                SendNewLogMessage(message, type);
                return;
            }

            SendLog(message, type);
        }

        private void NotifyUser(string message, bool fromTelegram)
        {
            if (fromTelegram)
            {
                if (_secondaryTelegram.IsConfigured)
                {
                    _secondaryTelegram.Send(message);
                }
            }
            else
            {
                MirrorToSecondaryTelegram(message, LogMessageType.User);
            }

            DeliverToExtraRecipients(message, LogMessageType.User);
        }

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

        private void DeliverToExtraRecipients(string msg, LogMessageType type)
        {
            _mainTgFanout.Send(msg, type);
            _secondTgFanout.Send(msg, type);
        }

        #region UI

        private static readonly Color OsBackDark = Color.FromArgb(17, 18, 23);
        private static readonly Color OsBackLight = Color.FromArgb(21, 26, 30);
        private static readonly Color OsBorder = Color.FromArgb(53, 57, 67);
        private static readonly Color OsTextGray = Color.FromArgb(154, 156, 158);
        private static readonly Color OsTextWhite = Color.FromArgb(238, 239, 255);
        private static readonly Color OsAccent = Color.FromArgb(255, 85, 0);

        private void CreateControlUi()
        {
            if (!MainWindow.GetDispatcher.CheckAccess())
            {
                MainWindow.GetDispatcher.Invoke(CreateControlUi);
                return;
            }

            try
            {
                _controlHost = new WindowsFormsHost();
                _controlPanel = new FlowLayoutPanel
                {
                    Dock = DockStyle.Fill,
                    FlowDirection = FlowDirection.TopDown,
                    WrapContents = false,
                    AutoScroll = true,
                    BackColor = OsBackDark,
                    Padding = new Padding(14)
                };

                _toolTip = new ToolTip
                {
                    AutoPopDelay = 12000,
                    InitialDelay = 400,
                    ReshowDelay = 200,
                    ShowAlways = true
                };

                _controlPanel.Controls.Add(CreateLabel(
                    "УПРАВЛЕНИЕ СЕРВЕРОМ",
                    new Font("Segoe UI", 11F, FontStyle.Bold),
                    OsAccent,
                    new Padding(2, 0, 0, 2)));
                _controlPanel.Controls.Add(CreateLabel(
                    "Команды дублируют кнопки Telegram. Regime = On. Whitelist chat id — вкладка Security.",
                    new Font("Segoe UI", 8.25F, FontStyle.Regular),
                    OsTextGray,
                    new Padding(2, 0, 0, 12)));

                AddControlButton(ManagerBotAction.StopOsEngine);
                AddControlButton(ManagerBotAction.RestartOsEngine);
                AddControlButton(ManagerBotAction.RebootServer);
                AddControlButton(ManagerBotAction.ShowStatus);
                AddControlButton(ManagerBotAction.ShowBotsReport);

                _controlHost.Child = _controlPanel;
                ParamGuiSettings.CreateCustomTab("Управление").AddChildren(_controlHost);
                UpdateControlButtons();
            }
            catch (Exception ex)
            {
                SendLog($"Ошибка создания вкладки «Управление»: {ex.Message}", LogMessageType.Error);
            }
        }

        private static Label CreateLabel(string text, Font font, Color color, Padding margin)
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

        private void AddControlButton(ManagerBotAction action)
        {
            var button = new Button
            {
                Text = ManagerBotUiHints.GetButtonCaption(action),
                Tag = action,
                Width = 280,
                Height = 38,
                Margin = new Padding(0, 0, 0, 8),
                Font = new Font("Segoe UI", 9.75F, FontStyle.Bold),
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
            button.FlatAppearance.MouseOverBackColor = Color.FromArgb(30, 36, 42);
            button.FlatAppearance.MouseDownBackColor = OsAccent;

            _toolTip.SetToolTip(button, ManagerBotUiHints.GetTooltip(action));

            button.MouseEnter += OnControlButtonMouseEnter;
            button.MouseLeave += OnControlButtonMouseLeave;
            button.EnabledChanged += OnControlButtonEnabledChanged;
            button.Click += OnControlButtonClick;

            _controlButtons.Add(button);
            _controlPanel.Controls.Add(button);
        }

        private void OnControlButtonClick(object sender, EventArgs e)
        {
            if (sender is not Button button || button.Tag is not ManagerBotAction action)
            {
                return;
            }

            if (_regime.ValueString != "On")
            {
                SendLog("⚠️ ManagerBot выключен (Regime = Off).", LogMessageType.Error);
                return;
            }

            SendLog($"🖱 UI → {action}", LogMessageType.System);
            ExecuteActionAsync(action, fromTelegram: false);
        }

        private void OnControlButtonMouseEnter(object sender, EventArgs e)
        {
            if (sender is Button button && button.Enabled)
            {
                button.FlatAppearance.BorderColor = OsAccent;
                button.ForeColor = OsAccent;
            }
        }

        private void OnControlButtonMouseLeave(object sender, EventArgs e)
        {
            if (sender is Button button)
            {
                button.FlatAppearance.BorderColor = button.Enabled ? OsBorder : Color.FromArgb(40, 42, 48);
                button.ForeColor = button.Enabled ? OsTextWhite : OsTextGray;
            }
        }

        private void OnControlButtonEnabledChanged(object sender, EventArgs e)
        {
            if (sender is not Button button)
            {
                return;
            }

            button.BackColor = button.Enabled ? OsBackLight : OsBackDark;
            button.ForeColor = button.Enabled ? OsTextWhite : OsTextGray;
            button.FlatAppearance.BorderColor = button.Enabled ? OsBorder : Color.FromArgb(40, 42, 48);
        }

        private void UpdateControlButtons()
        {
            if (_controlButtons.Count == 0)
            {
                return;
            }

            void Update()
            {
                bool enabled = !_isDisposed && _regime.ValueString == "On" && !_actionInProgress;
                foreach (Button button in _controlButtons)
                {
                    button.Enabled = enabled;
                }
            }

            if (_controlPanel == null)
            {
                return;
            }

            if (_controlPanel.InvokeRequired)
            {
                _controlPanel.Invoke(new Action(Update));
                return;
            }

            Update();
        }

        private void DisposeControlUi()
        {
            foreach (Button button in _controlButtons)
            {
                button.Click -= OnControlButtonClick;
                button.MouseEnter -= OnControlButtonMouseEnter;
                button.MouseLeave -= OnControlButtonMouseLeave;
                button.EnabledChanged -= OnControlButtonEnabledChanged;
            }

            _controlButtons.Clear();
            _toolTip?.Dispose();
            _toolTip = null;

            if (_controlHost?.Child != null)
            {
                _controlHost.Child = null;
            }

            _controlPanel = null;
            _controlHost = null;
        }

        #endregion

        private void SendLog(string msg, LogMessageType type)
        {
            SendNewLogMessage(msg, type);
            MirrorToSecondaryTelegram(msg, type);
            DeliverToExtraRecipients(msg, type);
        }

        private void DeleteBot()
        {
            _isDisposed = true;
            DeleteEvent -= DeleteBot;
            ParametrsChangeByUser -= OnParametersChangedByUser;
            _secondaryTelegram.CommandReceived -= OnTelegramCommand;
            _secondaryTelegram.UnauthorizedCommandReceived -= OnUnauthorizedTelegramCommand;

            _watchdogTimer?.Dispose();
            _watchdogTimer = null;

            DisposeControlUi();
            _secondaryTelegram.Dispose();
            _mainTgFanout.Dispose();
            _secondTgFanout.Dispose();
        }

        public override string GetNameStrategyType() => ManagerBotVersion.BotName;
        public override void ShowIndividualSettingsDialog() { }
    }
}
