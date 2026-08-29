/**
 * FundingSignalCarryTradeBot — CarryTradeCore: оркестрация CSV/connect/open/lifecycle.
 * Fallback time-exit (Exit After Hour) в базе; production-закрытие — override в PNL-наследнике.
 *
 * Архитектура v1.3.0:
 * - FundingSignalCarryTradeBot — оркестрация, параметры, lifecycle
 * - FundingSignalConnectionManager — Connect, caches, session exclusions
 * - FundingSignalCarryTradeUi — Coin Connect + Pairs grid
 * - FundingSignalTradeExecutor — open/close/PnL (редактируемый production-код)
 * - FundingSignalCarryTradeSupport — CSV, timing, CarryTradePair
 */
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OsEngine;
using OsEngine.Entity;
using OsEngine.Market;
using OsEngine.Market.Servers;
using OsEngine.Logging;
using OsEngine.OsTrader.Panels;
using OsEngine.OsTrader.Panels.Attributes;
using OsEngine.OsTrader.Panels.Tab;
using OsEngine.Robots.Arbitrage.FundingSignals;

namespace OsEngine.Robots.Arbitrage
{
    [Bot("FundingSignalCarryTradeBot")]
    public class FundingSignalCarryTradeBot : BotPanel
    {
        private const int MaxScreeners = 10;
        private static readonly TimeSpan HandleCandleThrottle = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan MemoryCleanupInterval = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan WatchdogInterval = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan WatcherDebounce = TimeSpan.FromMilliseconds(500);
        // Самовосстановление poll-цикла. Инцидент 28.06: при живых Regime=On и коннекторах тик
        // System.Threading.Timer перестал выполнять полезную работу (watchdog замолчал на 1.5 ч,
        // funding-окна пропускались). Независимый heartbeat-таймер + проверка из обработчика свечей
        // (управляется рыночными данными) пересоздают poll-таймер, если цикл «замолчал».
        private static readonly TimeSpan PollStuckThreshold = CarryTradePollTickPolicy.DefaultStuckThreshold;
        private static readonly TimeSpan PollHardWorkTimeout = CarryTradePollTickPolicy.DefaultHardWorkTimeout;
        private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromMinutes(5);

        private readonly List<BotTabScreener> _screeners = new List<BotTabScreener>();
        private readonly List<StrategyParameterString> _exchangeIds = new List<StrategyParameterString>();
        private readonly List<StrategyParameterString> _symbolExamples = new List<StrategyParameterString>();
        private readonly List<StrategyParameterDecimal> _commissionPercents = new List<StrategyParameterDecimal>();
        private readonly FundingSignalBotSharedState _shared = new FundingSignalBotSharedState();
        private readonly object _sync = new object();
        // Interlocked slot вместо Monitor: hung ReloadSecurities не должен вечно блокировать poll.
        // Generation-abandon сбрасывает слот; устаревший worker при выходе не трогает новый слот.
        private int _pollRunning;
        private int _pollGeneration;
        // Отдельный лок жизненного цикла poll-таймера: create/dispose могут вызываться из разных
        // потоков (heartbeat, обработчик свечей, смена параметров, Dispose) — защищаем от гонки,
        // чтобы не «потерять» (не Dispose) старый Timer при пересоздании.
        private readonly object _pollTimerLock = new object();
        private readonly string _statsFilePath;

        private StrategyParameterInt _screenerCount;
        private StrategyParameterString _regime;
        private StrategyParameterString _signalsPath;
        private StrategyParameterInt _signalPollIntervalSec;
        private StrategyParameterDecimal _minPnlPercent;
        private StrategyParameterInt _maxMinutesBeforeFunding;
        private StrategyParameterInt _openAtMinutesBeforeFunding;
        private StrategyParameterInt _fundingLegToleranceMinutes;
        private StrategyParameterInt _exitAfterHourMinutes;
        private StrategyParameterInt _staleCycleRecoveryMinutes;
        private StrategyParameterString _volumeType;
        private StrategyParameterDecimal _volume;
        private StrategyParameterDecimal _autoVolumeFreeFractionPct;
        private StrategyParameterDecimal _maxNotionalUsdt;
        private StrategyParameterDecimal _minBookDepthCover;
        private StrategyParameterInt _depthCoverPassPolls;
        private StrategyParameterString _tradeAssetInPortfolio;
        private StrategyParameterDecimal _slippagePct;
        private StrategyParameterDecimal _closeSlippagePct;
        private StrategyParameterInt _closeRepriceIntervalSec;
        private StrategyParameterInt _closeChaseTimeoutSec;
        private StrategyParameterBool _usePaperTrading;
        private StrategyParameterDecimal _maxPoses;
        private StrategyParameterInt _apiRequestDelayMs;
        private StrategyParameterBool _exchangeHealthWatchdog;
        private StrategyParameterString _screenerRefreshTimes;
        private StrategyParameterString _suffixesToStrip;
        private StrategyParameterBool _enableDebugLogs;
        private StrategyParameterBool _enableLegacyDebugLogs;
        private StrategyParameterString _priorityMode;
        private StrategyParameterString _perExchangeCoinMode;
        private StrategyParameterString _globalCoinMode;
        private StrategyParameterBool _allowBestPnlWithOpenPosition;
        private StrategyParameterInt _maxBestPnlEntriesWithOpen;
        private StrategyParameterInt _coinReentryCooldownMin;
        private StrategyParameterInt _maxCoinEntriesPer24h;
        private StrategyParameterBool _limitExchangeDirectionSlots;
        private StrategyParameterString _maxOpenPriorityScore;
        private StrategyParameterInt _maxWarmCoins;
        private StrategyParameterInt _warmTierMinutes;
        private StrategyParameterInt _maxTabsPerExchange;
        private StrategyParameterString _skipTradFiPerps;
        private StrategyParameterInt _tradFiEntryBufferAfterOpenMin;
        private StrategyParameterInt _tradFiEntryBufferBeforeCloseMin;
        private StrategyParameterInt _maxTradFiOpenPositions;
        private StrategyParameterDecimal _tradFiMaxEntryPriceSpreadPct;
        private StrategyParameterBool _tradFiHaltForceClose;
        private StrategyParameterInt _tradFiHaltForceCloseMin;
        private StrategyParameterBool _autoUpdateTradFiCoins;
        private StrategyParameterBool _enableMaxEntryPriceSpreadFilter;
        private StrategyParameterDecimal _maxEntryPriceSpreadPct;
        private StrategyParameterBool _enableBasisShadowLog;
        private StrategyParameterDecimal _basisShadowMaxSanityPct;
        private StrategyParameterBool _enablePredictiveShadowLog;
        private StrategyParameterBool _enableShortLegSqueezeFilter;
        private StrategyParameterDecimal _shortLegSqueezeMinLsAccounts;
        private StrategyParameterDecimal _shortLegSqueezeMaxFundingPct;
        private StrategyParameterString _tradFiCoins;
        private HashSet<string> _tradFiMergedSet;
        private string _tradFiMergedSetParamSource;
        private HashSet<string> _tradFiMergedSetDynamicRef;
        // Динамический набор TradFi-монет, подтягиваемый с Binance в плановом screener-refresh
        // (актуализирует блок-лист без ручного ведения). Объединяется со списком из параметра.
        private volatile HashSet<string> _tradFiDynamicCoins;
        private int _tradFiRefreshInProgress;
        private CancellationTokenSource _tradFiRefreshCts;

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

        private bool _signalMonitoringActive;
        private string _activeRegime = CarryTradeRegimeLogic.Off;
        private bool _candleEventsSubscribed;
        private string _lastWindowDiagSignature = string.Empty;
        private DateTime _lastWatchdogUtc = DateTime.MinValue;
        // Метка живости poll-цикла: обновляется по завершении каждого успешного тика.
        // По ней heartbeat/обработчик свечей определяют «замолчавший» цикл и пересоздают таймер.
        private DateTime _lastPollWorkUtc = DateTime.MinValue;
        private DateTime _lastPollRecoveryUtc = DateTime.MinValue;
        private DateTime _lastPredictiveShadowSampleUtc = DateTime.MinValue;
        private DateTime _lastPredictiveVelStatsUtc = DateTime.MinValue;
        private readonly Dictionary<string, string> _lastPredictiveSkipReason =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private static readonly TimeSpan PredictiveShadowSampleInterval = TimeSpan.FromMinutes(1);
        private readonly PredictiveFundingHistoryStore _predictiveFundingHistory =
            new PredictiveFundingHistoryStore();
        private DateTime _lastPollOverlapSkipLogUtc = DateTime.MinValue;
        private DateTime _lastPollDeferJournalLogUtc = DateTime.MinValue;

        // Fix F: троттлинг повторяющихся логов (раз в минуту на монету), чтобы не засорять журнал.
        private static readonly TimeSpan RepeatLogThrottle = TimeSpan.FromMinutes(1);
        private readonly Dictionary<string, DateTime> _lastEntryWaitLog = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DateTime> _lastCloseIncompleteLog = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DateTime> _lastCloseDeadlineLog = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DateTime> _lastFundingWindowAttemptLog = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<DateTime, HashSet<string>> _bookRejectedBySettlementUtc =
            new Dictionary<DateTime, HashSet<string>>();
        // Post-close coin cooldown + max entries / 24h (не OpeningFail-reentry).
        private readonly Dictionary<string, DateTime> _coinLastCloseUtc =
            new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<DateTime>> _coinOpenTimesUtc =
            new Dictionary<string, List<DateTime>>(StringComparer.OrdinalIgnoreCase);

        private System.Threading.Timer _pollTimer;
        private System.Threading.Timer _heartbeatTimer;
        private FileSystemWatcher _signalWatcher;
        private DateTime _lastWatcherSignalUtc = DateTime.MinValue;

        internal FundingSignalConnectionManager Connections { get; private set; }
        internal FundingSignalPositionLifecycle PositionLifecycle { get; private set; }
        internal FundingSignalTradeExecutor Trade { get; private set; }
        internal FundingSignalCarryTradeUi Ui { get; private set; }

        /// <summary>Версия для UI/статуса; наследники (PNL) переопределяют.</summary>
        internal virtual string ExecutorDisplayVersion => FundingSignalBotVersion.Version;

        internal object Sync => _sync;
        internal IReadOnlyList<BotTabScreener> Screeners => _screeners;
        internal IReadOnlyList<StrategyParameterString> ExchangeIds => _exchangeIds;
        internal IReadOnlyList<StrategyParameterString> SymbolExamples => _symbolExamples;
        internal IReadOnlyList<StrategyParameterDecimal> CommissionPercents => _commissionPercents;
        internal StrategyParameterString Regime => _regime;

        internal bool IsRegimeMonitoringActive =>
            CarryTradeRegimeLogic.IsMonitoringActive(_regime.ValueString);

        internal bool CanOpenNewPositions =>
            CarryTradeRegimeLogic.CanOpenPositions(_regime.ValueString);
        internal StrategyParameterString SignalsPath => _signalsPath;
        internal StrategyParameterDecimal MinPnlPercent => _minPnlPercent;
        internal StrategyParameterString VolumeType => _volumeType;
        internal StrategyParameterDecimal Volume => _volume;
        internal StrategyParameterDecimal AutoVolumeFreeFractionPct => _autoVolumeFreeFractionPct;
        internal StrategyParameterDecimal MaxNotionalUsdt => _maxNotionalUsdt;
        internal StrategyParameterDecimal MinBookDepthCover => _minBookDepthCover;
        internal StrategyParameterInt DepthCoverPassPolls => _depthCoverPassPolls;
        internal StrategyParameterDecimal SlippagePct => _slippagePct;
        internal StrategyParameterDecimal CloseSlippagePct => _closeSlippagePct;
        internal StrategyParameterInt CloseRepriceIntervalSec => _closeRepriceIntervalSec;
        internal StrategyParameterInt CloseChaseTimeoutSec => _closeChaseTimeoutSec;
        internal StrategyParameterBool UsePaperTrading => _usePaperTrading;
        internal StrategyParameterDecimal MaxPoses => _maxPoses;
        internal StrategyParameterInt ApiRequestDelayMs => _apiRequestDelayMs;
        internal StrategyParameterBool ExchangeHealthWatchdog => _exchangeHealthWatchdog;
        /// <summary>Exchange Health Watchdog On (default true).</summary>
        internal bool IsExchangeHealthWatchdogOn =>
            _exchangeHealthWatchdog == null || _exchangeHealthWatchdog.ValueBool;
        internal StrategyParameterString ScreenerRefreshTimes => _screenerRefreshTimes;
        internal StrategyParameterString SuffixesToStrip => _suffixesToStrip;
        internal StrategyParameterInt MaxMinutesBeforeFunding => _maxMinutesBeforeFunding;
        internal StrategyParameterInt OpenAtMinutesBeforeFunding => _openAtMinutesBeforeFunding;
        internal StrategyParameterInt FundingLegToleranceMinutes => _fundingLegToleranceMinutes;
        internal StrategyParameterBool EnableDebugLogs => _enableDebugLogs;
        internal StrategyParameterBool EnableLegacyDebugLogs => _enableLegacyDebugLogs;
        internal bool ShouldLogDebug =>
            CarryTradeDebugLogGate.ShouldLogDebug(_enableDebugLogs.ValueBool);
        internal bool ShouldLogLegacyDebug =>
            CarryTradeDebugLogGate.ShouldLogLegacyDebug(_enableLegacyDebugLogs.ValueBool);
        internal StrategyParameterString PriorityMode => _priorityMode;
        internal StrategyParameterString PerExchangeCoinMode => _perExchangeCoinMode;
        internal StrategyParameterString GlobalCoinMode => _globalCoinMode;
        internal StrategyParameterBool AllowBestPnlWithOpenPosition => _allowBestPnlWithOpenPosition;
        internal StrategyParameterInt MaxBestPnlEntriesWithOpen => _maxBestPnlEntriesWithOpen;
        internal StrategyParameterInt CoinReentryCooldownMin => _coinReentryCooldownMin;
        internal StrategyParameterInt MaxCoinEntriesPer24h => _maxCoinEntriesPer24h;
        internal StrategyParameterBool LimitExchangeDirectionSlots => _limitExchangeDirectionSlots;
        internal StrategyParameterString MaxOpenPriorityScore => _maxOpenPriorityScore;
        internal StrategyParameterInt MaxWarmCoins => _maxWarmCoins;
        internal StrategyParameterInt WarmTierMinutes => _warmTierMinutes;
        internal StrategyParameterInt MaxTabsPerExchange => _maxTabsPerExchange;
        internal StrategyParameterString SkipTradFiPerps => _skipTradFiPerps;
        /// <summary>Skip TradFi = On (или legacy True). Default On.</summary>
        internal bool IsSkipTradFiPerpsOn =>
            TradFiSkipParamLogic.IsSkipOn(_skipTradFiPerps?.ValueString);
        internal StrategyParameterInt TradFiEntryBufferAfterOpenMin => _tradFiEntryBufferAfterOpenMin;
        internal StrategyParameterInt TradFiEntryBufferBeforeCloseMin => _tradFiEntryBufferBeforeCloseMin;
        internal StrategyParameterInt MaxTradFiOpenPositions => _maxTradFiOpenPositions;
        internal StrategyParameterDecimal TradFiMaxEntryPriceSpreadPct => _tradFiMaxEntryPriceSpreadPct;
        internal StrategyParameterBool TradFiHaltForceClose => _tradFiHaltForceClose;
        internal StrategyParameterInt TradFiHaltForceCloseMin => _tradFiHaltForceCloseMin;
        internal StrategyParameterBool EnableMaxEntryPriceSpreadFilter => _enableMaxEntryPriceSpreadFilter;
        internal StrategyParameterDecimal MaxEntryPriceSpreadPct => _maxEntryPriceSpreadPct;
        internal StrategyParameterBool EnableBasisShadowLog => _enableBasisShadowLog;
        internal StrategyParameterDecimal BasisShadowMaxSanityPct => _basisShadowMaxSanityPct;
        internal StrategyParameterBool EnablePredictiveShadowLog => _enablePredictiveShadowLog;

        /// <summary>
        /// Thesis входа. FundingCarry = PricePNL; BasisMeanReversion = зеркальный basis-bot.
        /// </summary>
        internal virtual CarryTradeEntryThesis EntryThesis => CarryTradeEntryThesis.FundingCarry;

        /// <summary>PNL-выход (HOLD/ARMED). PNL + Predictive = true.</summary>
        internal virtual bool UsesPnlExit => false;

        /// <summary>Вход по velocity/kill-zone вместо clock-окна.</summary>
        internal virtual bool UsesPredictiveEntry => false;

        /// <summary>Clock требует settlement в ближайший час; Predictive — нет.</summary>
        internal virtual bool RequiresFundingSettlementInNearestHour => true;

        /// <summary>
        /// Open At для warm-cap imminent. 0 = без clock-imminent (Predictive: rank по velocity).
        /// </summary>
        internal virtual int WarmOpenAtMinutesForCap =>
            _openAtMinutesBeforeFunding?.ValueInt ?? 5;

        internal virtual PredictiveBotGateParams ResolvePredictiveGateParams() =>
            PredictiveBotGateParams.Default;

        internal virtual void PopulatePredictiveWarmRank(WarmPairRankInput input, CarryTradePair pair, DateTime nowUtc)
        {
        }

        /// <summary>Каталог shadow CSV. Predictive пишет в свою папку.</summary>
        internal virtual string PredictiveShadowLogDirectory =>
            PredictiveFundingShadowStore.DefaultDirectory;

        /// <summary>Min favorable signed basis % для BasisMeanReversion (наследник переопределяет).</summary>
        internal virtual decimal BasisMinEntryPct => 0.15m;

        /// <summary>Max |basis| sanity % для BasisMeanReversion (наследник переопределяет).</summary>
        internal virtual decimal BasisMaxSanityPct =>
            _basisShadowMaxSanityPct?.ValueDecimal ?? 8m;

        /// <summary>Adverse signed stop % для BasisMeanReversion (наследник переопределяет). 0 = off.</summary>
        internal virtual decimal BasisStopAbsPct => 0m;
        internal StrategyParameterBool EnableShortLegSqueezeFilter => _enableShortLegSqueezeFilter;
        internal StrategyParameterDecimal ShortLegSqueezeMinLsAccounts => _shortLegSqueezeMinLsAccounts;
        internal StrategyParameterDecimal ShortLegSqueezeMaxFundingPct => _shortLegSqueezeMaxFundingPct;

        public FundingSignalCarryTradeBot(string name, StartProgram startProgram) : base(name, startProgram)
        {
            if (startProgram is StartProgram.IsOsOptimizer or StartProgram.IsTester)
            {
                return;
            }

            // Инцидент 28.06: процесс executor'а завершился «тихо» в середине poll-тика (лог
            // оборван на полуслове, без записи в WER). Чтобы будущий управляемый краш не остался
            // без причины, ставим процесс-уровневый перехват: пишем исключение прямо на диск
            // (синхронно, до гибели процесса) — штатный лог OsEngine очередью может не успеть.
            InstallGlobalExceptionHandlers();

            _statsFilePath = $@"Engine\{name}_Stats.txt";
            InitializeParameters();

            int count = _screenerCount.ValueInt;
            for (int i = 0; i < count; i++)
            {
                TabCreate(BotTabType.Screener);
                _screeners.Add(TabsScreener[i]);
            }

            for (int i = 0; i < count; i++)
            {
                _shared.FundingCaches.Add(new Dictionary<string, OsEngine.Entity.Funding>());
                _shared.TabCaches.Add(new Dictionary<string, BotTabSimple>());
                _shared.IsReady.Add(false);
                _exchangeIds.Add(CreateParameter($"Exchange Id {i + 1}", DefaultExchangeId(i), "Exchange Mapping"));
                _symbolExamples.Add(CreateParameter(
                    $"Symbol Example Ex {i + 1}",
                    DefaultSymbolExample(i),
                    "Exchange Mapping"));
                _commissionPercents.Add(CreateParameter($"Commission Ex{i + 1}%", 0.1m, 0m, 1m, 0.01m, "Commissions"));
            }

            Connections = new FundingSignalConnectionManager(this, _shared, _screeners);
            PositionLifecycle = new FundingSignalPositionLifecycle(this, _shared, Connections);
            Trade = new FundingSignalTradeExecutor(this, _shared, Connections, PositionLifecycle);
            Ui = new FundingSignalCarryTradeUi(this, _shared, Connections);

            Ui.CreateServiceTable();
            Ui.CreateConnectionsTable();
            Ui.CreatePaperPositionsTable();
            LoadStats();
            Connections.SubscribeScreenerTabEvents(count);
            Connections.StartStartupConnectionEnforcement();
            ParametrsChangeByUser += OnParametersChangedByUser;
            ApplyRegimeMonitoring();
            ConfigureSecondaryTelegram();

            // Независимый heartbeat: живёт всё время работы бота (отдельный таймер, не связан
            // с поллингом). Пишет «бот жив» даже при Regime=Off и самовосстанавливает poll-цикл,
            // если он замолчал при Regime=On.
            _heartbeatTimer = new System.Threading.Timer(_ => OnHeartbeatTick(), null, TimeSpan.FromMinutes(1), HeartbeatInterval);

            DeleteEvent += DeleteBot;

            SendBotLog($"✅ {FundingSignalBotVersion.LogName} v{FundingSignalBotVersion.Version} инициализирован", LogMessageType.System);
            SendBotLog($"📁 Signals Path: {_signalsPath.ValueString}", LogMessageType.System);
            SendBotLog("🔌 Старт: все монеты Disconnect — Connect только по сигналу из CSV", LogMessageType.System);
            if (UsesPredictiveEntry)
            {
                SendBotLog(
                    "⏱️ Вход — predictive (velocity/accel + kill-zone), не clock 5–60м; " +
                    "выход — двухфазный PNL (см. PNL Exit Before Minute Of Hour)",
                    LogMessageType.System);
            }
            else if (UsesPnlExit)
            {
                SendBotLog(
                    $"⏱️ Вход за {_openAtMinutesBeforeFunding.ValueInt}–{_maxMinutesBeforeFunding.ValueInt} мин до funding (точное NextFundingTime обязательно); выход — двухфазный PNL (см. PNL Exit Before Minute Of Hour)",
                    LogMessageType.System);
            }
            else
            {
                SendBotLog(
                    $"⏱️ Вход за {_openAtMinutesBeforeFunding.ValueInt}–{_maxMinutesBeforeFunding.ValueInt} мин до funding (точное NextFundingTime обязательно), выход через {_exitAfterHourMinutes.ValueInt} мин после settlement",
                    LogMessageType.System);
            }

            MainWindow.GetDispatcher.BeginInvoke(new Action(() => Connections.MaybeWarnLargeScreener()));
        }

        internal void SendBotLog(string msg, LogMessageType t)
        {
            SendNewLogMessage(msg, t);
            MirrorToSecondaryTelegram(msg, t);
            DeliverToExtraRecipients(msg, t);
        }

        // Перехватчики ставятся один раз на процесс (несколько экземпляров бота не дублируют их).
        private static int _globalHandlersInstalled;
        private static readonly object _fatalLogSync = new object();

        private static void InstallGlobalExceptionHandlers()
        {
            if (Interlocked.Exchange(ref _globalHandlersInstalled, 1) == 1)
            {
                return;
            }

            AppDomain.CurrentDomain.UnhandledException += OnGlobalUnhandledException;
            TaskScheduler.UnobservedTaskException += OnGlobalUnobservedTaskException;
        }

        private static void OnGlobalUnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            WriteFatalLog(
                $"AppDomain.UnhandledException (terminating={e.IsTerminating})",
                e.ExceptionObject as Exception);
        }

        private static void OnGlobalUnobservedTaskException(object sender, UnobservedTaskExceptionEventArgs e)
        {
            WriteFatalLog("TaskScheduler.UnobservedTaskException", e.Exception);
            // помечаем как обработанное, чтобы необработанное исключение Task не валило процесс
            e.SetObserved();
        }

        // Пишем синхронно прямо в файл: при терминальном исключении процесс может умереть раньше,
        // чем штатная (очередь) запись лога OsEngine успеет сброситься на диск.
        private static void WriteFatalLog(string source, Exception ex)
        {
            try
            {
                string dir = Path.Combine("Engine", "Log");
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, $"FatalErrors_{DateTime.Now:yyyy_M_d}.txt");

                var sb = new System.Text.StringBuilder();
                sb.AppendLine($"=== {DateTime.Now:dd.MM.yyyy HH:mm:ss} (UTC {DateTime.UtcNow:HH:mm:ss}) ===");
                sb.AppendLine($"Источник: {source}");
                sb.AppendLine($"Бот: {FundingSignalBotVersion.LogName} v{FundingSignalBotVersion.Version}");

                Exception current = ex;
                int depth = 0;
                while (current != null)
                {
                    string prefix = depth == 0 ? string.Empty : $"--- inner[{depth}] ";
                    sb.AppendLine($"{prefix}{current.GetType().FullName}: {current.Message}");
                    if (!string.IsNullOrEmpty(current.StackTrace))
                    {
                        sb.AppendLine(current.StackTrace);
                    }
                    current = current.InnerException;
                    depth++;
                }

                if (ex == null)
                {
                    sb.AppendLine("Объект исключения отсутствует (null).");
                }

                sb.AppendLine();

                lock (_fatalLogSync)
                {
                    File.AppendAllText(path, sb.ToString());
                }
            }
            catch
            {
                // последний рубеж: записать не удалось — поделать ничего нельзя
            }
        }

        private bool LogThrottlePassed(Dictionary<string, DateTime> store, string key)
        {
            if (string.IsNullOrEmpty(key))
            {
                return true;
            }

            var now = DateTime.UtcNow;
            if (store.TryGetValue(key, out var last) && (now - last) < RepeatLogThrottle)
            {
                return false;
            }

            store[key] = now;
            return true;
        }

        internal void SendUserLog(string msg)
        {
            SendNewLogMessage(msg, LogMessageType.User);
            MirrorToSecondaryTelegram(msg, LogMessageType.User);
            DeliverToExtraRecipients(msg, LogMessageType.User);
        }

        internal void SavePairsTable()
        {
            try
            {
                lock (_sync)
                {
                    File.WriteAllLines($@"Engine\{NameStrategyUniq}_PairsTable.txt", _shared.TradePairs.Select(p => p.SaveStr()));
                }
            }
            catch (Exception ex)
            {
                SendBotLog($"Ошибка сохранения пар: {ex.Message}", LogMessageType.Error);
            }
        }

        #region Parameters

        private void InitializeParameters()
        {
            ParamGuiSettings.Title = "Funding Signal Carry Trade Bot";
            ParamGuiSettings.Height = 950;
            ParamGuiSettings.Width = 800;
            const string tab = "Settings";

            _screenerCount = CreateParameter("Screener Count", 4, 2, MaxScreeners, 1, tab);
            _regime = CreateParameter("Regime", "Off", CarryTradeRegimeLogic.All, tab);
            _signalsPath = CreateParameter("Signals Path", @"C:\FundingArbitrageSignalsBot\data\signals\current.csv", tab);
            _signalPollIntervalSec = CreateParameter("Signal Poll Interval (sec)", 10, 5, 120, 5, tab);
            _minPnlPercent = CreateParameter("Min PNL % (after fees)", 0.02m, 0.01m, 5m, 0.01m, tab);
            if (!UsesPredictiveEntry)
            {
                _maxMinutesBeforeFunding = CreateParameter("Max Minutes Before Funding", 60, 1, 120, 1, tab);
                _openAtMinutesBeforeFunding = CreateParameter("Open At Minutes Before Funding", 5, 1, 60, 1, tab);
            }
            _fundingLegToleranceMinutes = CreateParameter("Funding Leg Tolerance (min)", 60, 1, 240, 1, tab);
            if (!UsesPnlExit)
            {
                _exitAfterHourMinutes = CreateParameter("Exit After Hour (min)", 10, 10, 15, 1, tab);
            }
            _staleCycleRecoveryMinutes = CreateParameter("Stale Cycle Recovery (min)", 30, 5, 120, 5, tab);
            _volumeType = CreateParameter("Volume Type", "Contract currency", new[] { "Contracts", "Contract currency", "Deposit percent" }, tab);
            _volume = CreateParameter("Volume", 100m, 0.0001m, 1000000m, 0.0001m, tab);
            // Auto-volume: notional = min(UI Volume, floor(min(freeLong,freeShort)×N/100)). 0 = выкл.
            // При перекосе бирж (~$86 BitGet vs ~$109 OKX) не ловить balance-filter skip.
            _autoVolumeFreeFractionPct = CreateParameter("Auto Volume Free %", 40m, 0m, 80m, 5m, tab);
            // Жёсткий потолок notional ордера. Auto Volume — пол от free; это верх (STORJ $180 → $80).
            _maxNotionalUsdt = CreateParameter(
                "Max Notional USDT",
                CarryTradeDepositGuardLogic.DefaultMaxNotionalUsdt,
                0m,
                10000m,
                10m,
                tab);
            _tradeAssetInPortfolio = CreateParameter("Asset in portfolio", "Prime", tab);
            _slippagePct = CreateParameter("Slippage %", 0.05m, 0.01m, 1m, 0.01m, tab);
            _closeSlippagePct = CreateParameter("Close Slippage %", 0.05m, 0.01m, 1m, 0.01m, tab);
            _closeRepriceIntervalSec = CreateParameter("Close Reprice Interval (sec)", 3, 1, 60, 1, tab);
            _closeChaseTimeoutSec = CreateParameter("Close Chase Timeout (sec)", 90, 10, 600, 5, tab);
            _usePaperTrading = CreateParameter("Paper Trading", true, tab);
            _maxPoses = CreateParameter("Max Portfolio Exposure %", 70m, 1m, 100m, 0.1m, tab);
            _apiRequestDelayMs = CreateParameter("API Request Delay (ms)", 500, 100, 5000, 100, "Advanced");
            // Disconnect → StartServer; zombie Connect (пустые warm-стаканы) → soft Wake → hard Stop/Start.
            _exchangeHealthWatchdog = CreateParameter("Exchange Health Watchdog", true, "Advanced");
            _screenerRefreshTimes = CreateParameter(
                "Screener Refresh Times (UTC)",
                "01:45, 09:45, 17:45",
                "Advanced");
            _suffixesToStrip = CreateParameter("Suffixes to Strip", ".P, -USDT-SWAP, USDT, /USDT", tab);
            _enableDebugLogs = CreateParameter("Enable Debug Logs", false, tab);
            _enableLegacyDebugLogs = CreateParameter("Enable Legacy Debug Logs", false, tab);
            const string openFilters = "Open Filters";
            // Soft depth-gate: AvailableUsdt @slip ≥ k×order notional на обеих ногах. 0 = выкл.
            _minBookDepthCover = CreateParameter("Min Book Depth Cover (×)", 3m, 0m, 20m, 0.5m, openFilters);
            _depthCoverPassPolls = CreateParameter(
                "Depth Cover Pass Polls",
                CarryTradeDepositGuardLogic.DefaultDepthCoverPassPolls,
                1,
                10,
                1,
                openFilters);
            _priorityMode = CreateParameter(
                "Priority Mode",
                "Score",
                new[] { "Off", "Score", "Tier", "Best PNL" },
                openFilters);
            _maxOpenPriorityScore = CreateParameter(
                "Max Open Priority Score",
                "< 6",
                new[] { "< 6", "< 5", "< 4", "< 3", "< 2", "< 1", "< 0" },
                openFilters);
            _perExchangeCoinMode = CreateParameter(
                "Per Exchange Coin Mode",
                "Any coins",
                new[] { "One coin only", "Any coins" },
                openFilters);
            _globalCoinMode = CreateParameter(
                "Global Coin Mode",
                "Any coins",
                new[] { "One coin only", "Any coins" },
                openFilters);
            _allowBestPnlWithOpenPosition = CreateParameter(
                "Allow Best PNL With Open Position",
                false,
                openFilters);
            // Сколько Best-PNL-входов разрешено за один settlement при уже открытых позициях.
            // 1 = прежнее поведение («1 вход в settlement»). >1 — ловим больше окон: бот через
            // последующие поллинги открывает до N разных монет за settlement, каждую со свежими
            // guard'ами (баланс/направление-слоты/лимиты монеты). Реальный потолок всё равно
            // ограничен свободным капиталом (balance-filter в ExecuteOpenPositions).
            _maxBestPnlEntriesWithOpen = CreateParameter("Max Best-PNL Entries With Open", 1, 1, 10, 1, openFilters);
            // После закрытия пары — пауза перед новым входом в ту же монету (не OpeningFail-cooldown).
            _coinReentryCooldownMin = CreateParameter("Coin Reentry Cooldown (min)", 90, 0, 720, 15, openFilters);
            // Скользящее окно 24ч UTC: сколько раз можно открыть одну монету (0 = без лимита).
            _maxCoinEntriesPer24h = CreateParameter("Max Coin Entries / 24h", 2, 0, 20, 1, openFilters);
            // На каждой бирже (screener) не более 1 Long + 1 Short среди open / OpeningInProgress.
            // Новая пара занимает long-слот на LongEx и short-слот на ShortEx; иначе skip.
            _limitExchangeDirectionSlots = CreateParameter(
                "Exchange Direction Slots (1L+1S)",
                true,
                openFilters);
            // Сколько монет держать «прогретыми» (подключёнными) одновременно. Включение EventsIsOn
            // на десятках инструментов (4 биржи × N) перегружает rate-limited загрузку candle-series,
            // и к окну входа большинство ног «не ready». При лимите капитала бот всё равно открывает
            // 1–2 пары, поэтому держим тёплыми только топ-N (ближайший funding → лучший спред). 0 = все.
            _maxWarmCoins = CreateParameter(
                "Max Warm Coins (0=all)",
                UsesPredictiveEntry ? 24 : 8,
                0,
                100,
                1,
                openFilters);
            // Трёхтировый прогрев по времени до фандинга (экономия ресурсов/API). Прогреваем
            // (держим подключёнными) только монеты, у которых ближайший settlement наступит в пределах
            // Warm Tier Minutes; остальные — Cold (Disconnect, ждём новый .csv). Внутри warm-тира всё
            // ещё действует кап Max Warm Coins и приоритет hot-монет (ближайший funding). Решение о тире
            // берётся по next_funding_*_time (реальные данные биржи); funding_interval из CSV не нужен.
            // 0 = тиринг выключен (поведение как раньше: только кап по количеству).
            _warmTierMinutes = CreateParameter(
                "Warm Tier Minutes (0=off)",
                UsesPredictiveEntry ? 480 : 120,
                0,
                1440,
                1,
                openFilters);
            _maxTabsPerExchange = CreateParameter(
                "Max Tabs Per Exchange (0=off)",
                UsesPredictiveEntry ? 12 : 6,
                0,
                50,
                1,
                openFilters);
            _enableMaxEntryPriceSpreadFilter = CreateParameter("Max Entry Price Spread Filter", false, openFilters);
            _maxEntryPriceSpreadPct = CreateParameter("Max Entry Price Spread %", 1.5m, 0.1m, 20m, 0.1m, openFilters);
            // E→C Phase 0: при блоке Max Entry Price Spread пишем counterfactual (price-orient) в BasisShadow CSV.
            _enableBasisShadowLog = CreateParameter("Basis Shadow Log", true, openFilters);
            _basisShadowMaxSanityPct = CreateParameter("Basis Shadow Max Sanity %", 8m, 1m, 50m, 0.5m, openFilters);
            // Phase 0: только observe CSV, без trade gate (funding velocity model).
            _enablePredictiveShadowLog = CreateParameter("Predictive Shadow Log", true, openFilters);
            _enableShortLegSqueezeFilter = CreateParameter("Short Leg Squeeze Filter", true, openFilters);
            _shortLegSqueezeMinLsAccounts = CreateParameter("Short Leg Squeeze Min L/S Accounts", 0.8m, 0.1m, 3m, 0.05m, openFilters);
            _shortLegSqueezeMaxFundingPct = CreateParameter("Short Leg Squeeze Max Funding %", 0.1m, 0.01m, 1m, 0.01m, openFilters);

            // TradFi: отдельная вкладка (сессия equity/commodity, лимиты, halt, список монет).
            const string tradFiTab = "TradFi";
            // On = не грузить/не торговать. Off = торговать с сессионными гейтами (RTH/commodity).
            _skipTradFiPerps = CreateParameter(
                "Skip TradFi Perps",
                "On",
                new[] { "On", "Off" },
                tradFiTab);
            _tradFiEntryBufferAfterOpenMin = CreateParameter(
                "TradFi Entry Buffer After Open (min)", 5, 0, 60, 1, tradFiTab);
            _tradFiEntryBufferBeforeCloseMin = CreateParameter(
                "TradFi Entry Buffer Before Close (min)", 30, 0, 120, 5, tradFiTab);
            _maxTradFiOpenPositions = CreateParameter("Max TradFi Open Positions", 1, 0, 10, 1, tradFiTab);
            _tradFiMaxEntryPriceSpreadPct = CreateParameter(
                "TradFi Max Entry Price Spread %", 1.0m, 0.1m, 20m, 0.1m, tradFiTab);
            _tradFiHaltForceClose = CreateParameter("TradFi Halt Force Close", true, tradFiTab);
            _tradFiHaltForceCloseMin = CreateParameter(
                "TradFi Halt Force Close (min)", 3, 1, 60, 1, tradFiTab);
            // При плановом refresh с Binance перезаписывает «TradFi Coins (CSV)» union(param, Default, Binance).
            _autoUpdateTradFiCoins = CreateParameter("Auto Update TradFi Coins", true, tradFiTab);
            _tradFiCoins = CreateParameter("TradFi Coins (CSV)", TradFiCoinRegistry.DefaultTradFiCoins, tradFiTab);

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

            CarryTradeParameterUiHints.Apply(
                ParamGuiSettings,
                isPnlExecutor: UsesPnlExit);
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

        private bool IsTradFiCoin(string coin)
        {
            if (!IsSkipTradFiPerpsOn)
            {
                return false;
            }

            return TradFiCoinRegistry.IsTradFiCoin(coin, GetTradFiMergedSet());
        }

        /// <summary>
        /// Флаг TradFi для TradeHistory: по registry, независимо от Skip TradFi On/Off.
        /// </summary>
        internal bool IsTradFiCoinForHistory(string coin) =>
            TradFiCoinRegistry.IsTradFiCoin(coin, GetTradFiMergedSet());

        internal bool IsCommodityTradFiCoin(string coin) =>
            TradFiCoinRegistry.IsCommodityTradFi(coin);

        internal string ResolveExchangeIdByScreenerIndex(int screenerIdx)
        {
            if (screenerIdx < 0 || screenerIdx >= _exchangeIds.Count)
            {
                return string.Empty;
            }

            return _exchangeIds[screenerIdx]?.ValueString?.Trim() ?? string.Empty;
        }

        /// <summary>
        /// Счётчики открытых пар для TradFi entry-гейтов (snapshot active pairs).
        /// </summary>
        internal void GetTradFiOpenCounts(
            CarryTradePair candidate,
            out int openTradFiCount,
            out int otherOpenPairsCount)
        {
            openTradFiCount = 0;
            otherOpenPairsCount = 0;
            IReadOnlyList<CarryTradePair> pairs = Connections?.GetActiveTradePairsSnapshot();
            if (pairs == null)
            {
                return;
            }

            openTradFiCount = TradFiTradabilityGate.CountOpenTradFiPairs(pairs, IsTradFiCoinForHistory);

            foreach (CarryTradePair p in pairs)
            {
                if (p == null || ReferenceEquals(p, candidate))
                {
                    continue;
                }

                if (OpenPositionConnectionPolicy.PairHasOpenLegs(p) ||
                    CarryTradeOpeningInProgressLogic.IsOpeningInProgress(p) ||
                    p.TradingExitArmed)
                {
                    otherOpenPairsCount++;
                }
            }
        }

        internal void RegisterCoinOpenForEntryLimit(string coin, DateTime openUtc)
        {
            lock (_sync)
            {
                CarryTradeCoinCloseReentryLogic.RegisterOpen(_coinOpenTimesUtc, coin, openUtc);
            }
        }

        internal void PruneCoinEntryLimits(DateTime nowUtc)
        {
            lock (_sync)
            {
                CarryTradeCoinCloseReentryLogic.Prune(_coinLastCloseUtc, _coinOpenTimesUtc, nowUtc);
            }
        }

        internal bool IsCoinEntryLimitBlocked(string coin, DateTime nowUtc, out string reason)
        {
            lock (_sync)
            {
                return CarryTradeCoinCloseReentryLogic.IsBlocked(
                    _coinLastCloseUtc,
                    _coinOpenTimesUtc,
                    coin,
                    nowUtc,
                    _coinReentryCooldownMin?.ValueInt ?? 0,
                    _maxCoinEntriesPer24h?.ValueInt ?? 0,
                    out reason);
            }
        }

        private HashSet<string> GetTradFiMergedSet()
        {
            string param = _tradFiCoins.ValueString ?? string.Empty;
            HashSet<string> dynamic = _tradFiDynamicCoins;

            if (_tradFiMergedSet != null &&
                ReferenceEquals(_tradFiMergedSetParamSource, param) &&
                ReferenceEquals(_tradFiMergedSetDynamicRef, dynamic))
            {
                return _tradFiMergedSet;
            }

            _tradFiMergedSet = TradFiCoinRegistry.BuildMergedSet(param, dynamic);
            _tradFiMergedSetParamSource = param;
            _tradFiMergedSetDynamicRef = dynamic;
            return _tradFiMergedSet;
        }

        /// <summary>
        /// Удаляет TradFi-пары из TradePairs / WarmCarryover и отключает лишние вкладки.
        /// Open / OpeningInProgress / armed — сохраняются (не orphan после Skip On / refresh списка).
        /// Вызывается после обновления динамического списка с Binance, при hot-reload CSV и Skip On.
        /// </summary>
        internal void PurgeTradFiPairsFromState(string reason)
        {
            if (!IsSkipTradFiPerpsOn)
            {
                return;
            }

            HashSet<string> merged = GetTradFiMergedSet();
            int removed = 0;
            int preserved = 0;

            lock (_sync)
            {
                removed += TradFiPairPurgeLogic.RemoveTradFiPairsFromList(
                    _shared.TradePairs, merged, out int preservedTrade);
                preserved += preservedTrade;
                removed += TradFiPairPurgeLogic.RemoveTradFiPairsFromList(
                    _shared.WarmCarryoverPairs, merged, out int preservedWarm);
                preserved += preservedWarm;
            }

            if (removed <= 0 && preserved <= 0)
            {
                return;
            }

            if (removed > 0)
            {
                Connections.EnforceSelectiveConnection();
            }

            string preservePart = preserved > 0
                ? $", сохранено open/armed {preserved}"
                : string.Empty;
            SendBotLog(
                $"🚫 TradFi-фильтр ({reason}): удалено {removed} пар{preservePart}, вкладки отключены",
                LogMessageType.System);
            Ui.UpdatePairsTable();
            Ui.ScheduleConnectionsTableUpdate();
        }

        private void OnParametersChangedByUser()
        {
            ApplyRegimeMonitoring();
            ConfigureSecondaryTelegram();
            if (_skipTradFiPerps != null && IsSkipTradFiPerpsOn)
            {
                PurgeTradFiPairsFromState("Skip TradFi On");
            }
        }

        /// <summary>
        /// Подтягивает актуальные базовые монеты TradFi-перпов с Binance и обновляет динамический
        /// блок-лист. Fire-and-forget из планового screener-refresh; не блокирует UI. keep-last-good:
        /// при ошибке прошлый набор сохраняется. При «Auto Update TradFi Coins» также перезаписывает
        /// параметр вкладки TradFi «TradFi Coins (CSV)» (union param+Default+Binance).
        /// </summary>
        internal void RefreshTradFiCoinsFromBinance()
        {
            if (_shared.IsDisposed)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _tradFiRefreshInProgress, 1, 0) != 0)
            {
                return;
            }

            _tradFiRefreshCts?.Dispose();
            _tradFiRefreshCts = new CancellationTokenSource();
            CancellationToken token = _tradFiRefreshCts.Token;
            var restOptions = new FundingRestFetchOptions { TimeoutSeconds = 15 };

            Task.Run(async () =>
            {
                try
                {
                    HashSet<string> coins = await FundingRestFetcher
                        .FetchBinanceTradFiBaseCoinsAsync(restOptions, token)
                        .ConfigureAwait(false);

                    if (coins != null && coins.Count > 0 && !_shared.IsDisposed)
                    {
                        int before = _tradFiDynamicCoins?.Count ?? 0;
                        _tradFiDynamicCoins = coins;
                        _tradFiMergedSet = null;
                        SendBotLog(
                            $"🧾 Список TradFi-монет обновлён с Binance: {coins.Count} (было дин. {before})",
                            LogMessageType.System);

                        MainWindow.GetDispatcher.BeginInvoke(() =>
                        {
                            if (_shared.IsDisposed)
                            {
                                return;
                            }

                            TryAutoUpdateTradFiCoinsParameter(coins);
                            PurgeTradFiPairsFromState("обновление списка Binance");
                        });
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    if (!_shared.IsDisposed)
                    {
                        SendBotLog($"⚠️ Обновление списка TradFi-монет: {ex.Message}", LogMessageType.System);
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref _tradFiRefreshInProgress, 0);
                }
            }, token);
        }

        /// <summary>
        /// Пишет объединённый TradFi CSV в параметр UI (если Auto Update вкл.). Только UI-thread.
        /// </summary>
        private void TryAutoUpdateTradFiCoinsParameter(IReadOnlyCollection<string> binanceCoins)
        {
            if (_autoUpdateTradFiCoins == null ||
                !_autoUpdateTradFiCoins.ValueBool ||
                _tradFiCoins == null ||
                binanceCoins == null ||
                binanceCoins.Count == 0)
            {
                return;
            }

            string current = _tradFiCoins.ValueString ?? string.Empty;
            string next = TradFiCoinRegistry.BuildAutoUpdateCsv(current, binanceCoins);
            if (string.IsNullOrWhiteSpace(next) || TradFiCoinRegistry.SameCoinSet(current, next))
            {
                return;
            }

            int beforeCount = TradFiCoinRegistry.BuildMergedSet(current, null).Count;
            _tradFiCoins.ValueString = next;
            _tradFiMergedSet = null;
            int afterCount = TradFiCoinRegistry.BuildMergedSet(next, null).Count;
            SendBotLog(
                $"🧾 TradFi Coins (CSV) автообновлён: {afterCount} монет (было {beforeCount})",
                LogMessageType.System);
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

        private static string DefaultSymbolExample(int index)
        {
            return index switch
            {
                0 => "BTCUSDT",
                1 => "BTCUSDT",
                2 => "BTC-USDT-SWAP",
                3 => "BTCUSDT",
                _ => "BTCUSDT"
            };
        }

        private void ApplyRegimeMonitoring()
        {
            if (_shared.IsDisposed)
            {
                return;
            }

            string regime = _regime.ValueString ?? CarryTradeRegimeLogic.Off;
            if (string.Equals(regime, _activeRegime, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            string previous = _activeRegime;
            _activeRegime = regime;

            if (!CarryTradeRegimeLogic.IsMonitoringActive(regime))
            {
                StopSignalMonitoring();
                UnsubscribeCandleEventsIfNeeded();
                Connections.UnsubscribeAllFundingEvents();
                ReleaseMonitoringResources();
                _signalMonitoringActive = false;
                SendBotLog("⏸️ Regime Off — мониторинг CSV остановлен", LogMessageType.System);
                return;
            }

            _signalMonitoringActive = true;
            SubscribeCandleEventsIfNeeded();
            Connections.SyncFundingEventSubscriptions();

            if (CarryTradeRegimeLogic.IsOnlyClose(regime))
            {
                if (!CarryTradeRegimeLogic.IsMonitoringActive(previous))
                {
                    StartCloseOnlyMonitoring();
                }
                else
                {
                    StopSignalFileWatcher();
                    SendBotLog(
                        "🔒 Regime OnlyClose — новые позиции не открываем, только закрытие открытых",
                        LogMessageType.System);
                }

                return;
            }

            if (CarryTradeRegimeLogic.IsOnlyClose(previous))
            {
                StartSignalMonitoring(resetConnections: !PositionLifecycle.HasOpenCarryLegs());
                SendBotLog("▶️ Regime On — мониторинг CSV запущен (из OnlyClose)", LogMessageType.System);
            }
            else
            {
                StartSignalMonitoring(resetConnections: true);
                SendBotLog("▶️ Regime On — мониторинг CSV запущен", LogMessageType.System);
            }
        }

        private void ReleaseMonitoringResources()
        {
            Connections.ReleaseMonitoringResources();
            _shared.PositionOpenTime = DateTime.MinValue;
        }

        #endregion

        #region Signal Monitoring

        private void StartSignalMonitoring(bool resetConnections = true)
        {
            StopSignalMonitoring();

            StartSignalFileWatcher();
            EnsurePollTimerStarted();

            if (resetConnections)
            {
                Connections.DisconnectAllCoins();
                _shared.State = SignalBotState.Idle;
            }

            RefreshTradFiCoinsFromBinance();
        }

        private void StartCloseOnlyMonitoring()
        {
            StopSignalMonitoring();
            EnsurePollTimerStarted();
            SendBotLog(
                "🔒 Regime OnlyClose — poll-цикл для закрытия позиций (без CSV и без новых входов)",
                LogMessageType.System);
        }

        private void StartSignalFileWatcher()
        {
            StopSignalFileWatcher();

            string path = _signalsPath.ValueString;
            string dir = Path.GetDirectoryName(path);

            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                _signalWatcher = new FileSystemWatcher(dir)
                {
                    Filter = Path.GetFileName(path),
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName
                };
                _signalWatcher.Changed += SignalWatcher_OnChanged;
                _signalWatcher.Created += SignalWatcher_OnChanged;
                _signalWatcher.EnableRaisingEvents = true;
            }
        }

        private void StopSignalFileWatcher()
        {
            if (_signalWatcher == null)
            {
                return;
            }

            _signalWatcher.EnableRaisingEvents = false;
            _signalWatcher.Changed -= SignalWatcher_OnChanged;
            _signalWatcher.Created -= SignalWatcher_OnChanged;
            _signalWatcher.Dispose();
            _signalWatcher = null;
        }

        private void EnsurePollTimerStarted()
        {
            lock (_pollTimerLock)
            {
                _pollTimer?.Dispose();
                _pollTimer = new System.Threading.Timer(
                    _ => OnPollTick(),
                    null,
                    TimeSpan.FromSeconds(2),
                    TimeSpan.FromSeconds(_signalPollIntervalSec.ValueInt));
            }

            _lastPollWorkUtc = DateTime.UtcNow;
        }

        // Heartbeat живёт всё время работы бота, независимо от poll-таймера и режима мониторинга.
        // Цель: (1) при Regime=Off периодически подтверждать «бот жив» — чтобы тишина в логе больше
        // не была двусмысленной; (2) при Regime=On страховать poll-цикл и самовосстанавливать его.
        private void OnHeartbeatTick()
        {
            if (_shared.IsDisposed)
            {
                return;
            }

            try
            {
                Connections.MaybeScheduledScreenerRefresh();

                if (!IsRegimeMonitoringActive)
                {
                    SendBotLog("💤 Heartbeat: бот жив, Regime=Off (торговля выключена)", LogMessageType.System);
                    return;
                }

                if (CarryTradeRegimeLogic.IsOnlyClose(_regime.ValueString))
                {
                    SendBotLog("💤 Heartbeat: бот жив, Regime=OnlyClose (только закрытие)", LogMessageType.System);
                }

                MaybeRecoverStuckPoll(DateTime.UtcNow, "heartbeat");
            }
            catch (Exception ex)
            {
                SendBotLog($"⚠️ Heartbeat error: {ex.Message}", LogMessageType.Error);
            }
        }

        // Если при Regime=On poll-цикл не отрабатывал дольше порога — abandon generation + сброс слота
        // + пересоздание таймера. Важно: Monitor.TryEnter нельзя «сбросить» из другого потока;
        // Interlocked-слот позволяет новому тику войти, пока hung-worker ещё крутится.
        private void MaybeRecoverStuckPoll(DateTime now, string source)
        {
            if (!CarryTradePollTickPolicy.ShouldAbandonStuckPoll(
                    _lastPollWorkUtc,
                    now,
                    PollStuckThreshold,
                    _lastPollRecoveryUtc,
                    IsRegimeMonitoringActive && _signalMonitoringActive,
                    _shared.IsDisposed))
            {
                return;
            }

            double stuckMinutes = (now - _lastPollWorkUtc).TotalMinutes;
            _lastPollRecoveryUtc = now;
            int newGen = CarryTradePollTickPolicy.AbandonStuckPollSlot(ref _pollGeneration, ref _pollRunning);
            // Сбрасываем stuck-часы, иначе heartbeat спамит abandon каждые 3 мин без шанса на recovery tick.
            _lastPollWorkUtc = now;

            SendBotLog(
                CarryTradePollTickPolicy.FormatPollAbandonLog(stuckMinutes, source, newGen),
                LogMessageType.Error);

            RestartPollTimer();
        }

        // Лёгкое восстановление: пересоздаём только poll-таймер, не трогая подключения и состояние,
        // чтобы не сбрасывать отслеживание пар/позиций при ложном/частом срабатывании.
        private void RestartPollTimer()
        {
            lock (_pollTimerLock)
            {
                if (_shared.IsDisposed)
                {
                    return;
                }

                try
                {
                    _pollTimer?.Dispose();
                }
                catch
                {
                    // игнорируем — таймер мог быть уже мёртв
                }

                _pollTimer = new System.Threading.Timer(
                    _ => OnPollTick(),
                    null,
                    TimeSpan.FromSeconds(1),
                    TimeSpan.FromSeconds(_signalPollIntervalSec.ValueInt));
            }
        }

        private void SignalWatcher_OnChanged(object sender, FileSystemEventArgs e)
        {
            if (_shared.IsDisposed)
            {
                return;
            }

            _lastWatcherSignalUtc = DateTime.UtcNow;
        }

        private void StopSignalMonitoring()
        {
            lock (_pollTimerLock)
            {
                if (_pollTimer != null)
                {
                    _pollTimer.Change(Timeout.Infinite, Timeout.Infinite);
                    _pollTimer.Dispose();
                    _pollTimer = null;
                }
            }

            StopSignalFileWatcher();
        }

        private void OnPollTick()
        {
            bool pollWorkCompleted = false;
            bool acquired = false;
            int workerGeneration = 0;
            try
            {
                if (_shared.IsDisposed || !IsRegimeMonitoringActive)
                {
                    return;
                }

                if (_lastWatcherSignalUtc != DateTime.MinValue &&
                    (DateTime.UtcNow - _lastWatcherSignalUtc) < WatcherDebounce)
                {
                    return;
                }

                // Generation читаем ПОСЛЕ acquire: иначе abandon между read и acquire
                // оставляет running=1 без владельца (release пропустит stale gen).
                if (!CarryTradePollTickPolicy.TryAcquirePollSlot(ref _pollRunning))
                {
                    MaybeLogPollOverlapSkip();
                    return;
                }

                acquired = true;
                workerGeneration = Volatile.Read(ref _pollGeneration);

                try
                {
                    if (_shared.IsDisposed)
                    {
                        return;
                    }

                    DateTime workStartedUtc = DateTime.UtcNow;
                    RunPollTickWork(workerGeneration, workStartedUtc);

                    if (CarryTradePollTickPolicy.IsWorkerGenerationCurrent(
                            workerGeneration,
                            Volatile.Read(ref _pollGeneration)))
                    {
                        pollWorkCompleted = true;
                    }
                }
                catch (Exception ex)
                {
                    if (CarryTradePollTickPolicy.IsWorkerGenerationCurrent(
                            workerGeneration,
                            Volatile.Read(ref _pollGeneration)))
                    {
                        pollWorkCompleted = true;
                    }

                    SendBotLog(
                        $"⚠️ Ошибка poll tick: {ex.Message}\n{ex.StackTrace}",
                        LogMessageType.Error);
                }
            }
            finally
            {
                if (acquired)
                {
                    CarryTradePollTickPolicy.ReleasePollSlotIfCurrent(
                        ref _pollRunning,
                        workerGeneration,
                        Volatile.Read(ref _pollGeneration));
                }

                if (CarryTradePollTickPolicy.ShouldTouchPollWorkUtc(
                        IsRegimeMonitoringActive,
                        _shared.IsDisposed,
                        pollWorkCompleted))
                {
                    _lastPollWorkUtc = DateTime.UtcNow;
                }
            }
        }

        private void RunPollTickWork(int workerGeneration, DateTime workStartedUtc)
        {
            if (ShouldAbortPollWork(workerGeneration, workStartedUtc))
            {
                return;
            }

            PruneCoinEntryLimits(DateTime.UtcNow);
            if (ShouldAbortPollWork(workerGeneration, workStartedUtc))
            {
                return;
            }

            Connections.EnsureJournalLegTabsConnected();
            if (ShouldAbortPollWork(workerGeneration, workStartedUtc))
            {
                return;
            }

            Connections.EnforceSelectiveConnection();
            if (ShouldAbortPollWork(workerGeneration, workStartedUtc))
            {
                return;
            }

            Connections.WakeStaleWarmTabs();
            if (ShouldAbortPollWork(workerGeneration, workStartedUtc))
            {
                return;
            }

            Connections.WatchExchangeHealth();
            if (ShouldAbortPollWork(workerGeneration, workStartedUtc))
            {
                return;
            }

            Connections.LogJournalLegTabMap();
            Connections.AuditDisabledJournalLegTabs();
            Connections.RetryPendingConnects();
            if (ShouldAbortPollWork(workerGeneration, workStartedUtc))
            {
                return;
            }

            Connections.RefreshFundingFromSignalPairs();
            MaybeSamplePredictiveFundingShadow();
            Ui.UpdateConnectionsTableIfDue();
            if (ShouldAbortPollWork(workerGeneration, workStartedUtc))
            {
                return;
            }

            CheckFundingCycle();
            Trade.MonitorOpeningInProgress();
            if (ShouldAbortPollWork(workerGeneration, workStartedUtc))
            {
                return;
            }

            ProcessSignalFile();
            if (ShouldAbortPollWork(workerGeneration, workStartedUtc))
            {
                LogPollWorkAborted(workerGeneration, workStartedUtc, "после ProcessSignalFile");
                return;
            }

            if (CarryTradePollTickPolicy.ShouldDeferJournalHeavySteps(Connections.IsScreenerRefreshInProgress))
            {
                MaybeLogPollDeferredJournalSteps();
            }
            else
            {
                Connections.RefreshJournalLegScreenerGrids(force: false);
                if (ShouldAbortPollWork(workerGeneration, workStartedUtc))
                {
                    return;
                }

                RunPollJournalHeavySteps();
            }

            if (ShouldAbortPollWork(workerGeneration, workStartedUtc))
            {
                return;
            }

            Connections.TryRunPendingAutoTrim();
            Connections.TryRunPeriodicSafeModeTrim();
            Connections.TryRunPeriodicIdleTrim();
            Connections.TrimFundingCaches();
            LogWatchdogHeartbeat();
        }

        private bool ShouldAbortPollWork(int workerGeneration, DateTime workStartedUtc)
        {
            return CarryTradePollTickPolicy.ShouldAbortPollWork(
                workerGeneration,
                Volatile.Read(ref _pollGeneration),
                workStartedUtc,
                DateTime.UtcNow,
                PollHardWorkTimeout);
        }

        private void LogPollWorkAborted(int workerGeneration, DateTime workStartedUtc, string where)
        {
            bool stale = !CarryTradePollTickPolicy.IsWorkerGenerationCurrent(
                workerGeneration,
                Volatile.Read(ref _pollGeneration));
            string reason = stale
                ? $"generation устарела (abandon)"
                : $"hard-timeout {PollHardWorkTimeout.TotalMinutes:F0} мин";
            SendBotLog(
                $"⏭️ poll work abort {where}: {reason}, elapsed={(DateTime.UtcNow - workStartedUtc).TotalSeconds:F0}s",
                LogMessageType.System);
        }

        private void RunPollJournalHeavySteps()
        {
            if (PositionLifecycle.HasUnownedCarryLegs() || PositionLifecycle.HasOpenCarryLegs())
            {
                int recovered = PositionLifecycle.RecoverOpenPositionsFromJournal();
                if (recovered > 0)
                {
                    SendBotLog($"♻️ Position recovery: восстановлено {recovered} пар из journal", LogMessageType.System);
                }
            }

            PositionLifecycle.MonitorLegIntegrity();
            PositionLifecycle.SweepOrphans();
            PositionLifecycle.SweepEmergencySameExchangeResiduals();
        }

        private void MaybeLogPollDeferredJournalSteps()
        {
            DateTime now = DateTime.UtcNow;
            if (_lastPollDeferJournalLogUtc != DateTime.MinValue &&
                (now - _lastPollDeferJournalLogUtc) < RepeatLogThrottle)
            {
                return;
            }

            _lastPollDeferJournalLogUtc = now;
            SendBotLog(
                "⏸️ poll: journal integrity/sweep/recovery отложены — screener refresh",
                LogMessageType.System);
        }

        private void MaybeLogPollOverlapSkip()
        {
            DateTime now = DateTime.UtcNow;
            if (_lastPollOverlapSkipLogUtc != DateTime.MinValue &&
                (now - _lastPollOverlapSkipLogUtc) < RepeatLogThrottle)
            {
                return;
            }

            _lastPollOverlapSkipLogUtc = now;
            SendBotLog(
                "⏭️ poll tick пропущен — предыдущий тик ещё выполняется",
                LogMessageType.System);
        }

        private void LogWatchdogHeartbeat()
        {
            var now = DateTime.UtcNow;
            if (_lastWatchdogUtc != DateTime.MinValue && (now - _lastWatchdogUtc) < WatchdogInterval)
            {
                return;
            }

            _lastWatchdogUtc = now;

            int activePairs;
            int openPairs;
            DateTime nearestFunding = DateTime.MaxValue;
            string nearestCoin = null;

            lock (_sync)
            {
                var pairs = _shared.TradePairs.Where(p => p.IsActive).ToList();
                activePairs = pairs.Count;
                openPairs = pairs.Count(OpenPositionConnectionPolicy.PairHasOpenLegs);

                foreach (var pair in pairs)
                {
                    var funding = FundingTimingLogic.GetNearestFutureFundingUtc(
                        now,
                        pair.NextFundingTimeLong,
                        pair.NextFundingTimeShort);

                    if (funding > now && funding < nearestFunding)
                    {
                        nearestFunding = funding;
                        nearestCoin = pair.SecurityName;
                    }
                }
            }

            string nearestText = nearestCoin != null
                ? $"ближайший funding {nearestCoin} в {nearestFunding:HH:mm} UTC (через {(nearestFunding - now).TotalMinutes:F0} мин)"
                : "ближайший funding неизвестен (нет точного времени на ногах)";

            SendBotLog(
                $"💓 watchdog {now:HH:mm:ss} UTC — жив, state={_shared.State}, " +
                $"пар активно {activePairs} (с позициями {openPairs}); {nearestText}",
                LogMessageType.System);
        }

        private void ProcessSignalFile()
        {
            if (!CanOpenNewPositions)
            {
                return;
            }

            if (!CanProcessSignalInCurrentState())
            {
                return;
            }

            var records = SignalCsvParser.ParseFile(_signalsPath.ValueString);
            if (records.Count == 0)
            {
                return;
            }

            string fingerprint = SignalCsvParser.BuildFingerprint(records);
            if (string.IsNullOrEmpty(fingerprint) || fingerprint == _shared.LastSignalFingerprint)
            {
                return;
            }

            bool hasOpenLegs = !CanReloadSignalWithoutOpenLegs();

            bool wasWaiting = _shared.State == SignalBotState.WaitingFunding ||
                              _shared.State == SignalBotState.SignalLoaded;

            if (wasWaiting)
            {
                string mode = hasOpenLegs ? "diff-reload (open legs protected)" : "diff-reload (warm overlap сохраняется)";
                SendBotLog($"🔄 Новый CSV при {_shared.State} — {mode}", LogMessageType.System);
                PrepareWaitingCycleForCsvReload();
            }
            else if (hasOpenLegs)
            {
                SendBotLog("🔄 Новый CSV при открытых позициях — reload с защитой open legs", LogMessageType.System);
            }

            ApplySignalRecords(records, fingerprint);
        }

        private bool CanReloadSignalWithoutOpenLegs()
        {
            return !_shared.PositionsOpened && !PositionLifecycle.HasOpenCarryLegs();
        }

        private bool CanProcessSignalInCurrentState()
        {
            if (_shared.State == SignalBotState.Idle || _shared.State == SignalBotState.Cooldown)
            {
                return true;
            }

            return _shared.State == SignalBotState.WaitingFunding ||
                   _shared.State == SignalBotState.SignalLoaded ||
                   _shared.State == SignalBotState.PositionsOpen;
        }

        private void ApplySignalRecords(IReadOnlyList<SignalCsvRecord> records, string fingerprint)
        {
            if (SignalCsvBaselineFallbackLogic.ContainsOnlyBaselineCoins(records, _suffixesToStrip.ValueString))
            {
                SendUserLog("нет монет в CSV");
            }

            List<CarryTradePair> previousPairs;
            lock (_sync)
            {
                previousPairs = _shared.TradePairs.Where(p => p.IsActive).ToList();
            }

            LoadPairsFromSignals(records);
            if (_shared.TradePairs.Count == 0)
            {
                SendBotLog("⚠️ CSV получен, но валидные пары не созданы", LogMessageType.System);
                return;
            }

            List<CarryTradePair> newPairs;
            lock (_sync)
            {
                newPairs = _shared.TradePairs.Where(p => p.IsActive).ToList();
            }

            SignalCsvPairDiffResult diff = SignalCsvPairDiffLogic.Compute(previousPairs, newPairs);

            var previousIndex = previousPairs
                .Where(p => !p.IsRecoveryOnly && !string.IsNullOrWhiteSpace(p.SecurityName))
                .ToDictionary(p => p.SecurityName.Trim(), p => p, StringComparer.OrdinalIgnoreCase);

            // Часть 1: перенос состояния позиций для Unchanged-пар
            int carriedOver = 0;
            foreach (var unchangedPair in diff.Unchanged)
            {
                if (previousIndex.TryGetValue(unchangedPair.SecurityName.Trim(), out var oldPair))
                {
                    unchangedPair.DepthCoverPassStreak = oldPair.DepthCoverPassStreak;
                    unchangedPair.IncidentReentryBlock = oldPair.IncidentReentryBlock;
                    if (OpenPositionConnectionPolicy.PairHasOpenLegs(oldPair) || oldPair.TradingExitArmed)
                    {
                        OpenPositionConnectionPolicy.CarryOverPositionState(oldPair, unchangedPair);
                        carriedOver++;
                    }
                }
            }

            if (carriedOver > 0)
            {
                var carriedNames = diff.Unchanged
                    .Where(p => OpenPositionConnectionPolicy.PairHasOpenLegs(p))
                    .Select(p => p.SecurityName);
                SendBotLog(
                    $"🛡️ CSV reload: перенесено состояние {carriedOver} позиций (Unchanged: {string.Join(", ", carriedNames)})",
                    LogMessageType.System);
            }

            // Часть 2: блокировка remap для пар с открытыми позициями
            var blockedRemaps = new List<SignalCsvPairRemap>();
            foreach (var remap in diff.Remapped)
            {
                if (OpenPositionConnectionPolicy.PairHasOpenLegs(remap.Previous) || remap.Previous.TradingExitArmed)
                {
                    blockedRemaps.Add(remap);
                }
            }

            if (blockedRemaps.Count > 0)
            {
                lock (_sync)
                {
                    foreach (var remap in blockedRemaps)
                    {
                        _shared.TradePairs.RemoveAll(p =>
                            string.Equals(p.SecurityName, remap.Previous.SecurityName, StringComparison.OrdinalIgnoreCase)
                            && !OpenPositionConnectionPolicy.PairHasOpenLegs(p));
                        if (!_shared.TradePairs.Contains(remap.Previous))
                        {
                            _shared.TradePairs.Add(remap.Previous);
                        }
                    }
                }

                var blockedNames = string.Join(", ", blockedRemaps.Select(r => r.Previous.SecurityName));
                SendBotLog(
                    $"🛡️ CSV reload: remap заблокирован для {blockedRemaps.Count} пар с позициями ({blockedNames}) — ноги сохранены до закрытия",
                    LogMessageType.System);
            }

            // Часть 3 (существующая): защита Removed-пар с open legs
            var protectedPairs = new List<CarryTradePair>();
            foreach (var removedPair in diff.Removed)
            {
                if (OpenPositionConnectionPolicy.PairHasOpenLegs(removedPair))
                {
                    protectedPairs.Add(removedPair);
                }
            }

            if (protectedPairs.Count > 0)
            {
                lock (_sync)
                {
                    foreach (var pair in protectedPairs)
                    {
                        if (!_shared.TradePairs.Contains(pair))
                        {
                            _shared.TradePairs.Add(pair);
                        }
                    }
                }

                var protectedNames = string.Join(", ", protectedPairs.Select(p => p.SecurityName));
                SendBotLog(
                    $"🛡️ CSV reload: {protectedPairs.Count} пар с открытыми позициями защищены от удаления ({protectedNames})",
                    LogMessageType.System);
            }

            // Пересчёт diff с учётом всех защит
            if (carriedOver > 0 || blockedRemaps.Count > 0 || protectedPairs.Count > 0)
            {
                newPairs = _shared.TradePairs.Where(p => p.IsActive).ToList();
                diff = SignalCsvPairDiffLogic.Compute(previousPairs, newPairs);
            }

            lock (_sync)
            {
                _shared.WarmCarryoverPairs.Clear();
                _shared.WarmCarryoverPairs.AddRange(_shared.TradePairs);
            }

            _shared.LastSignalFingerprint = fingerprint;
            _shared.ActiveSignalCreatedAt = records.FirstOrDefault()?.CreatedAt?.ToUniversalTime().ToString("O") ?? DateTime.UtcNow.ToString("O");
            _shared.ManuallyDisconnectedTabs.Clear();
            _shared.PendingConnects.Clear();
            _shared.StaleWaitingFundingSinceUtc = DateTime.MinValue;

            _shared.State = SignalBotState.SignalLoaded;

            if (previousPairs.Count == 0)
            {
                Connections.ConnectCoinsForCurrentPairs();
            }
            else
            {
                Connections.ApplyCsvPairDiff(diff);
            }

            Connections.UpdateReadyStatus();
            Connections.SyncFundingEventSubscriptions();

            int recoveredFromJournal = PositionLifecycle.RecoverOpenPositionsFromJournal();
            bool hasOpenPositions = PositionLifecycle.HasOpenCarryLegs();

            if (recoveredFromJournal > 0)
            {
                Connections.EnsureAllOpenLegTabsConnected();
            }

            _shared.PositionsOpened = hasOpenPositions;
            _shared.State = hasOpenPositions ? SignalBotState.PositionsOpen : SignalBotState.WaitingFunding;

            int totalProtected = carriedOver + blockedRemaps.Count + protectedPairs.Count;
            SendBotLog(
                $"📥 Загружено {_shared.TradePairs.Count} пар из CSV (created_at={_shared.ActiveSignalCreatedAt}); " +
                $"diff +{diff.Added.Count} −{diff.Removed.Count} ={diff.Unchanged.Count} ↺{diff.Remapped.Count}" +
                (totalProtected > 0 ? $" 🛡️{totalProtected}" : "") +
                (recoveredFromJournal > 0 ? $" ♻️{recoveredFromJournal}" : ""),
                LogMessageType.System);
            Ui.UpdatePairsTable();
            Ui.ScheduleConnectionsTableUpdate();
        }

        private void PrepareWaitingCycleForCsvReload()
        {
            PositionLifecycle.UnwireAll();
            Connections.TrimTabThrottleCaches();
            lock (_sync)
            {
                _shared.StaleWaitingFundingSinceUtc = DateTime.MinValue;
            }
        }

        private void ResetWaitingCycleBeforeReload()
        {
            Connections.DisconnectCoinsForCurrentPairs();
            PositionLifecycle.UnwireAll();
            Connections.ClearFundingCaches();
            Connections.TrimTabThrottleCaches();
            lock (_sync)
            {
                _shared.TradePairs.Clear();
                _shared.StaleWaitingFundingSinceUtc = DateTime.MinValue;
                _shared.State = SignalBotState.Idle;
            }
        }

        private void ResetStaleCycleToIdle(string reason)
        {
            SendBotLog($"♻️ Stale cycle recovery: {reason}", LogMessageType.System);
            ResetWaitingCycleBeforeReload();
            _shared.LastSignalFingerprint = string.Empty;
        }

        private void LoadPairsFromSignals(IReadOnlyList<SignalCsvRecord> records)
        {
            var exchangeIds = _exchangeIds.Select(p => p.ValueString).ToList();
            var tabNames = _screeners.Select(s => s.TabName).ToList();
            var loadedPairs = new List<CarryTradePair>();
            var skippedTradFiCoins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var record in records)
            {
                int longIdx = ExchangeIndexResolver.Resolve(record.LegLongExchange, exchangeIds, tabNames);
                int shortIdx = ExchangeIndexResolver.Resolve(record.LegShortExchange, exchangeIds, tabNames);

                if (longIdx < 0 || shortIdx < 0)
                {
                    SendBotLog($"⚠️ Биржа не смаплена: {record.Symbol} long={record.LegLongExchange} short={record.LegShortExchange}", LogMessageType.System);
                    continue;
                }

                if (longIdx == shortIdx)
                {
                    SendBotLog($"⚠️ Long и Short на одной бирже: {record.Symbol}", LogMessageType.System);
                    continue;
                }

                string coin = CoinNameNormalizer.GetBaseCoinFromSignalSymbol(record.Symbol, _suffixesToStrip.ValueString);

                if (IsTradFiCoin(coin))
                {
                    skippedTradFiCoins.Add(coin);
                    continue;
                }
                DateTime nextLong = record.NextFundingLongTime?.ToUniversalTime() ?? DateTime.MinValue;
                DateTime nextShort = record.NextFundingShortTime?.ToUniversalTime() ?? nextLong;

                var pair = new CarryTradePair
                {
                    SecurityName = coin,
                    LongExIdx = longIdx,
                    ShortExIdx = shortIdx,
                    LongExName = _screeners[longIdx].TabName,
                    ShortExName = _screeners[shortIdx].TabName,
                    FundingLong = record.FundingRateLong,
                    FundingShort = record.FundingRateShort,
                    NextFundingTimeLong = nextLong,
                    NextFundingTimeShort = nextShort,
                    EstimatedPnl = record.PnlPct,
                    IsActive = true,
                    HasOpenPosition = false,
                    UniqueComment = CarryTradeUniqueComment.Build(coin)
                };

                CarryTradeLegMetricsLogic.ApplyCsvRecord(pair, record);
                loadedPairs.Add(pair);
            }

            if (skippedTradFiCoins.Count > 0)
            {
                SendBotLog(
                    $"🚫 Пропущено TradFi-перпов: {skippedTradFiCoins.Count} монет " +
                    $"({string.Join(", ", skippedTradFiCoins.OrderBy(c => c).Take(12))}" +
                    $"{(skippedTradFiCoins.Count > 12 ? "…" : string.Empty)})",
                    LogMessageType.System);
            }

            // Fix B: одна монета — одна пара. CSV экспортирует все биржевые комбинации монеты
            // (напр. AGLD bitget/bybit + binance/bitget + bitget/okx), которые делят общие ноги.
            // Несколько пар на общей короткой ноге ломают закрытие и плодят сирот — оставляем лучшую.
            var dedupedPairs = DeduplicatePairsPerCoin(loadedPairs);

            foreach (var pair in dedupedPairs)
            {
                Connections.SeedFundingCacheFromPair(pair);
            }

            lock (_sync)
            {
                var preservedRecoveryPairs = _shared.TradePairs
                    .Where(CarryTradePositionRecoveryLogic.ShouldPreserveOnCsvReload)
                    .ToList();

                _shared.TradePairs.Clear();
                _shared.TradePairs.AddRange(dedupedPairs);

                foreach (CarryTradePair recoveryPair in preservedRecoveryPairs)
                {
                    if (!_shared.TradePairs.Any(p =>
                            string.Equals(p.UniqueComment, recoveryPair.UniqueComment, StringComparison.Ordinal)))
                    {
                        _shared.TradePairs.Add(recoveryPair);
                    }
                }
            }

            PurgeTradFiPairsFromState("загрузка CSV");
        }

        /// <summary>
        /// Оставляет по одной паре на монету: максимальный |funding spread| (лучший carry),
        /// при равенстве — наименьшее расхождение времени фандинга ног (наиболее «выровненный» хедж).
        /// </summary>
        private List<CarryTradePair> DeduplicatePairsPerCoin(List<CarryTradePair> pairs)
        {
            var best = new Dictionary<string, CarryTradePair>(StringComparer.OrdinalIgnoreCase);
            int dropped = 0;

            foreach (var pair in pairs)
            {
                if (!best.TryGetValue(pair.SecurityName, out var current))
                {
                    best[pair.SecurityName] = pair;
                    continue;
                }

                if (IsBetterPairForCoin(pair, current))
                {
                    best[pair.SecurityName] = pair;
                }

                dropped++;
            }

            if (dropped > 0)
            {
                SendBotLog(
                    $"🔁 Дедупликация пар по монете: оставлено {best.Count}, отброшено дублей {dropped}",
                    LogMessageType.System);
            }

            return best.Values.ToList();
        }

        private static bool IsBetterPairForCoin(CarryTradePair candidate, CarryTradePair current)
        {
            decimal candSpread = Math.Abs(candidate.FundingShort - candidate.FundingLong);
            decimal curSpread = Math.Abs(current.FundingShort - current.FundingLong);

            if (candSpread != curSpread)
            {
                return candSpread > curSpread;
            }

            double candDiff = SettlementDivergenceMinutes(candidate);
            double curDiff = SettlementDivergenceMinutes(current);
            if (candDiff != curDiff)
            {
                return candDiff < curDiff;
            }

            if (candidate.LiquidityScore != current.LiquidityScore)
            {
                return candidate.LiquidityScore > current.LiquidityScore;
            }

            return false;
        }

        private static double SettlementDivergenceMinutes(CarryTradePair pair)
        {
            if (pair.NextFundingTimeLong == DateTime.MinValue || pair.NextFundingTimeShort == DateTime.MinValue)
            {
                return double.MaxValue;
            }

            return Math.Abs((pair.NextFundingTimeLong - pair.NextFundingTimeShort).TotalMinutes);
        }

        /// <summary>
        /// Phase 0 predictive shadow: 1×/мин, только active CSV-пары, zero-new-REST
        /// (FundingCaches / pair.Funding*). Не влияет на open/close.
        /// </summary>
        private void MaybeSamplePredictiveFundingShadow()
        {
            if (_shared.IsDisposed ||
                _enablePredictiveShadowLog == null ||
                !_enablePredictiveShadowLog.ValueBool)
            {
                return;
            }

            DateTime now = DateTime.UtcNow;
            if (_lastPredictiveShadowSampleUtc.Year > 1970 &&
                (now - _lastPredictiveShadowSampleUtc) < PredictiveShadowSampleInterval)
            {
                return;
            }

            IReadOnlyList<CarryTradePair> pairs = Connections.GetActiveTradePairsSnapshot();
            if (pairs == null || pairs.Count == 0)
            {
                return;
            }

            _lastPredictiveShadowSampleUtc = now;
            var keepKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var rows = new List<PredictiveFundingShadowRow>(pairs.Count);

            for (int i = 0; i < pairs.Count; i++)
            {
                CarryTradePair pair = pairs[i];
                if (pair == null || !CarryTradePairCoinGuard.TryGetCoin(pair, out string coin))
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(pair.SecurityName))
                {
                    continue;
                }

                decimal rateLong = pair.FundingLong;
                decimal rateShort = pair.FundingShort;
                int periodHours = 0;

                if (pair.LongExIdx >= 0 &&
                    pair.LongExIdx < _shared.FundingCaches.Count &&
                    _shared.FundingCaches[pair.LongExIdx].TryGetValue(pair.SecurityName, out var fl) &&
                    fl != null)
                {
                    if (fl.CurrentValue != 0m)
                    {
                        rateLong = fl.CurrentValue;
                    }

                    if (fl.FundingIntervalHours > 0)
                    {
                        periodHours = fl.FundingIntervalHours;
                    }
                }

                if (pair.ShortExIdx >= 0 &&
                    pair.ShortExIdx < _shared.FundingCaches.Count &&
                    _shared.FundingCaches[pair.ShortExIdx].TryGetValue(pair.SecurityName, out var fs) &&
                    fs != null)
                {
                    if (fs.CurrentValue != 0m)
                    {
                        rateShort = fs.CurrentValue;
                    }

                    if (periodHours <= 0 && fs.FundingIntervalHours > 0)
                    {
                        periodHours = fs.FundingIntervalHours;
                    }
                }

                string keyLong = PredictiveFundingHistoryStore.MakeKey(pair.LongExName, pair.SecurityName);
                string keyShort = PredictiveFundingHistoryStore.MakeKey(pair.ShortExName, pair.SecurityName);
                keepKeys.Add(keyLong);
                keepKeys.Add(keyShort);

                DateTime nextFunding = FundingTimingLogic.GetNearestFutureFundingUtc(
                    now,
                    pair.NextFundingTimeLong,
                    pair.NextFundingTimeShort);

                rows.Add(PredictiveFundingShadowStore.BuildRow(
                    _predictiveFundingHistory,
                    coin,
                    pair.SecurityName,
                    pair.LongExName,
                    pair.ShortExName,
                    rateLong,
                    rateShort,
                    nextFunding,
                    PredictiveFundingSignalLogic.ResolvePeriodSeconds(periodHours),
                    now,
                    ResolvePredictiveGateParams()));
            }

            _predictiveFundingHistory.PruneKeysNotIn(keepKeys);
            MaybeLogPredictiveVelocityHourly(now, rows);

            if (rows.Count == 0)
            {
                return;
            }

            int written = PredictiveFundingShadowStore.TryAppendMany(rows, PredictiveShadowLogDirectory);
            if (written > 0 && ShouldLogDebug)
            {
                SendBotLog(
                    $"📈 Predictive shadow: {written} rows → {PredictiveShadowLogDirectory}",
                    LogMessageType.System);
            }
        }

        private void MaybeLogPredictiveVelocityHourly(
            DateTime nowUtc,
            List<PredictiveFundingShadowRow> rows)
        {
            if (!UsesPredictiveEntry || rows == null || rows.Count == 0)
            {
                return;
            }

            if (_lastPredictiveVelStatsUtc.Year > 1970 &&
                (nowUtc - _lastPredictiveVelStatsUtc) < TimeSpan.FromHours(1))
            {
                return;
            }

            var absVel = new List<decimal>(rows.Count);
            int gateOk = 0;
            for (int i = 0; i < rows.Count; i++)
            {
                if (!string.Equals(rows[i].GateReason, "warmup", StringComparison.Ordinal))
                {
                    absVel.Add(Math.Abs(rows[i].SpreadVelocity));
                }

                if (rows[i].GateEnter)
                {
                    gateOk++;
                }
            }

            _lastPredictiveVelStatsUtc = nowUtc;
            if (!PredictiveFundingSignalLogic.TryAbsVelocityPercentiles(absVel, out decimal p50, out decimal p90))
            {
                return;
            }

            SendBotLog(
                $"📐 Predictive |vel| 15m p50={PredictiveFundingSignalLogic.RateToBp(p50):0.###} " +
                $"p90={PredictiveFundingSignalLogic.RateToBp(p90):0.###} bp " +
                $"(n={absVel.Count}, gate_ok={gateOk}/{rows.Count})",
                LogMessageType.System);
        }

        #endregion

        #region Funding Cycle

        private void CheckFundingCycle()
        {
            if (_shared.IsDisposed || _shared.TradePairs.Count == 0)
            {
                return;
            }

            var now = DateTime.UtcNow;

            if (_shared.State == SignalBotState.SignalLoaded ||
                _shared.State == SignalBotState.WaitingFunding ||
                _shared.State == SignalBotState.PositionsOpen ||
                _shared.State == SignalBotState.Closing)
            {
                Connections.UpdateReadyStatus();

                if (TryRecoverStaleWaitingCycle(now))
                {
                    return;
                }

                // Сначала settlement/закрытие открытых позиций — иначе долгий вход в funding-окне
                // блокирует post-settlement PNL и armed-режим (см. v1.6.66).
                TryClosePairsPastExitDeadline(now);
                RecoverStuckClosingStateIfFlat();
                TryOpenPairsInFundingWindow(now);
                TryCompleteSignalCycle(now);
            }
        }

        private void TryOpenPairsInFundingWindow(DateTime now)
        {
            if (!CanOpenNewPositions)
            {
                return;
            }

            PruneExpiredBookRejectedSets(now);

            var inWindowCoins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var openedCoins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var skippedReasons = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var eligiblePairs = new List<CarryTradePair>();

            foreach (var pair in Connections.GetActiveTradePairsSnapshot())
            {
                if (!TryCollectFundingWindowPair(
                        pair,
                        now,
                        inWindowCoins,
                        skippedReasons,
                        out _))
                {
                    continue;
                }

                eligiblePairs.Add(pair);
            }

            Dictionary<DateTime, List<CarryTradePair>> settlementGroups =
                CarryTradeOpenSelection.GroupByTargetFunding(
                    eligiblePairs,
                    p => FundingTimingLogic.GetNearestFutureFundingUtc(
                        now,
                        p.NextFundingTimeLong,
                        p.NextFundingTimeShort));

            foreach (KeyValuePair<DateTime, List<CarryTradePair>> group in settlementGroups.OrderBy(g => g.Key))
            {
                List<CarryTradePair> pairsInSettlement = group.Value;
                DateTime targetFunding = group.Key;

                foreach (CarryTradePair pair in pairsInSettlement)
                {
                    Connections.EnsureFundingWindowLegsConnected(pair);
                }

                if (LogThrottlePassed(_lastFundingWindowAttemptLog, targetFunding.ToString("HHmm")))
                {
                    string coins = string.Join(
                        ", ",
                        pairsInSettlement
                            .Select(p => p.SecurityName)
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase));
                    SendBotLog(
                        FormatOpenWindowLog(now, targetFunding, pairsInSettlement.Count, coins),
                        LogMessageType.System);
                }

                Trade.TryOpenFundingWindowBatch(
                    pairsInSettlement,
                    targetFunding,
                    now,
                    openedCoins,
                    skippedReasons,
                    GetBookRejectedCoinsForSettlement(targetFunding));
            }

            LogFundingWindowDiagnostics(now, inWindowCoins, openedCoins, skippedReasons);
            PrunePredictiveSkipReasons(inWindowCoins);
        }

        private bool ShouldLogPredictiveSkip(string coin, string reason)
        {
            if (!UsesPredictiveEntry)
            {
                return LogThrottlePassed(_lastEntryWaitLog, coin);
            }

            if (_lastPredictiveSkipReason.TryGetValue(coin, out string prev) &&
                string.Equals(prev, reason, StringComparison.Ordinal))
            {
                return false;
            }

            _lastPredictiveSkipReason[coin] = reason ?? string.Empty;
            return true;
        }

        private void PrunePredictiveSkipReasons(HashSet<string> keepCoins)
        {
            if (!UsesPredictiveEntry || _lastPredictiveSkipReason.Count == 0)
            {
                return;
            }

            var stale = new List<string>();
            foreach (string key in _lastPredictiveSkipReason.Keys)
            {
                if (keepCoins == null || !keepCoins.Contains(key))
                {
                    stale.Add(key);
                }
            }

            for (int i = 0; i < stale.Count; i++)
            {
                _lastPredictiveSkipReason.Remove(stale[i]);
            }
        }

        private HashSet<string> GetBookRejectedCoinsForSettlement(DateTime settlementUtc)
        {
            DateTime key = settlementUtc.ToUniversalTime();
            if (!_bookRejectedBySettlementUtc.TryGetValue(key, out HashSet<string> rejected))
            {
                rejected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                _bookRejectedBySettlementUtc[key] = rejected;
            }

            return rejected;
        }

        private void PruneExpiredBookRejectedSets(DateTime nowUtc)
        {
            if (_bookRejectedBySettlementUtc.Count == 0)
            {
                return;
            }

            DateTime cutoff = nowUtc.ToUniversalTime().AddHours(-6);
            List<DateTime> expired = _bookRejectedBySettlementUtc.Keys
                .Where(settlementUtc => settlementUtc < cutoff)
                .ToList();

            foreach (DateTime settlementUtc in expired)
            {
                _bookRejectedBySettlementUtc.Remove(settlementUtc);
            }
        }

        /// <summary>
        /// Default: clock window. Predictive overrides (velocity + kill-zone).
        /// skipReason пустой = тихий skip (как «не в окне»).
        /// </summary>
        protected virtual bool IsPairEligibleForOpen(
            CarryTradePair pair,
            DateTime nowUtc,
            double minutesToNearestFunding,
            out string skipReason)
        {
            skipReason = null;
            return FundingTimingLogic.ShouldOpenBeforeFunding(
                minutesToNearestFunding,
                _maxMinutesBeforeFunding?.ValueInt ?? 60,
                _openAtMinutesBeforeFunding?.ValueInt ?? 5,
                pairAlreadyOpened: false);
        }

        protected virtual string FormatOpenWindowLog(
            DateTime nowUtc,
            DateTime targetFundingUtc,
            int batchCount,
            string coins)
        {
            return
                $"⏰ {nowUtc:HH:mm} UTC — settlement {targetFundingUtc:HH:mm} UTC, " +
                $"окно {_openAtMinutesBeforeFunding?.ValueInt ?? 5}–{_maxMinutesBeforeFunding?.ValueInt ?? 60} мин; " +
                $"batch {batchCount} пар ({coins})";
        }

        protected PredictiveFundingHistoryStore PredictiveHistory => _predictiveFundingHistory;

        protected bool TryGetLiveFundingRates(
            CarryTradePair pair,
            out decimal rateLong,
            out decimal rateShort,
            out int periodHours)
        {
            rateLong = pair?.FundingLong ?? 0m;
            rateShort = pair?.FundingShort ?? 0m;
            periodHours = 0;
            if (pair == null || string.IsNullOrWhiteSpace(pair.SecurityName))
            {
                return false;
            }

            if (pair.LongExIdx >= 0 &&
                pair.LongExIdx < _shared.FundingCaches.Count &&
                _shared.FundingCaches[pair.LongExIdx].TryGetValue(pair.SecurityName, out var fl) &&
                fl != null)
            {
                if (fl.CurrentValue != 0m)
                {
                    rateLong = fl.CurrentValue;
                }

                if (fl.FundingIntervalHours > 0)
                {
                    periodHours = fl.FundingIntervalHours;
                }
            }

            if (pair.ShortExIdx >= 0 &&
                pair.ShortExIdx < _shared.FundingCaches.Count &&
                _shared.FundingCaches[pair.ShortExIdx].TryGetValue(pair.SecurityName, out var fs) &&
                fs != null)
            {
                if (fs.CurrentValue != 0m)
                {
                    rateShort = fs.CurrentValue;
                }

                if (periodHours <= 0 && fs.FundingIntervalHours > 0)
                {
                    periodHours = fs.FundingIntervalHours;
                }
            }

            return true;
        }

        /// <summary>
        /// Pre-check funding-окна без открытия: окно времени, reentry, diagnostics.
        /// </summary>
        private bool TryCollectFundingWindowPair(
            CarryTradePair pair,
            DateTime now,
            HashSet<string> inWindowCoins,
            Dictionary<string, string> skippedReasons,
            out DateTime targetFunding)
        {
            targetFunding = DateTime.MinValue;

            if (!CarryTradePairCoinGuard.TryGetCoin(pair, out string coin))
            {
                return false;
            }

            if (!CarryTradeRecoveryOpenPolicy.CanParticipateInFundingOpen(pair))
            {
                return false;
            }

            if (OpenPositionConnectionPolicy.PairHasOpenLegs(pair))
            {
                return false;
            }

            if (pair.FundingOpenWindowMissed)
            {
                return false;
            }

            if (!Connections.TryGetFundingDiagnostics(
                    pair,
                    out string fundingReason,
                    RequiresFundingSettlementInNearestHour))
            {
                if (ShouldLogDebug &&
                    !string.IsNullOrEmpty(fundingReason) &&
                    !fundingReason.StartsWith("settlement не в ближайший час", StringComparison.Ordinal) &&
                    LogThrottlePassed(_lastEntryWaitLog, coin))
                {
                    SendBotLog($"🔍 {coin}: вход ждёт funding — {fundingReason}", LogMessageType.System);
                }

                return false;
            }

            double mins = FundingTimingLogic.MinutesToNearestFunding(
                now,
                pair.NextFundingTimeLong,
                pair.NextFundingTimeShort);

            if (FundingTimingLogic.ShouldMarkFundingOpenWindowMissed(
                    mins,
                    OpenPositionConnectionPolicy.PairHasOpenLegs(pair),
                    pair.FundingOpenWindowMissed))
            {
                pair.FundingOpenWindowMissed = true;
                SendBotLog(
                    $"⏭️ {pair.SecurityName}: окно входа пропущено — funding settlement прошёл без открытия",
                    LogMessageType.System);
                Ui.UpdatePairsTable();
                SavePairsTable();
                return false;
            }

            if (!IsPairEligibleForOpen(pair, now, mins, out string gateReason))
            {
                if (!string.IsNullOrEmpty(gateReason))
                {
                    skippedReasons[coin] = gateReason;
                    inWindowCoins.Add(coin);
                    if (ShouldLogDebug && ShouldLogPredictiveSkip(coin, gateReason))
                    {
                        SendBotLog($"⛔ {coin}: вход заблокирован — {gateReason}", LogMessageType.System);
                    }
                }

                return false;
            }

            inWindowCoins.Add(coin);

            targetFunding = FundingTimingLogic.GetNearestFutureFundingUtc(
                now,
                pair.NextFundingTimeLong,
                pair.NextFundingTimeShort);

            CarryTradeReentryGuard.RegisterAttempt(pair, targetFunding);
            if (CarryTradeReentryGuard.IsReentryBlocked(pair, now, out string reentryReason))
            {
                skippedReasons[coin] = reentryReason;
                if (ShouldLogDebug && LogThrottlePassed(_lastEntryWaitLog, coin))
                {
                    SendBotLog($"⛔ {coin}: вход заблокирован — {reentryReason}", LogMessageType.System);
                }

                return false;
            }

            if (IsCoinEntryLimitBlocked(coin, now, out string coinLimitReason))
            {
                skippedReasons[coin] = coinLimitReason;
                if (ShouldLogDebug && LogThrottlePassed(_lastEntryWaitLog, coin))
                {
                    SendBotLog($"⛔ {coin}: вход заблокирован — {coinLimitReason}", LogMessageType.System);
                }

                return false;
            }

            return true;
        }

        private void LogFundingWindowDiagnostics(
            DateTime now,
            HashSet<string> inWindowCoins,
            HashSet<string> openedCoins,
            Dictionary<string, string> skippedReasons)
        {
            if (inWindowCoins.Count == 0)
            {
                _lastWindowDiagSignature = string.Empty;
                return;
            }

            // монеты в окне, которые сейчас не открылись (для отчёта по причинам)
            var rejected = skippedReasons
                .Where(kv => !openedCoins.Contains(kv.Key))
                .Select(kv => $"{kv.Key}: {kv.Value}")
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                .ToList();

            string inWindowList = string.Join(", ", inWindowCoins.OrderBy(s => s, StringComparer.OrdinalIgnoreCase));
            string openedList = openedCoins.Count > 0
                ? string.Join(", ", openedCoins.OrderBy(s => s, StringComparer.OrdinalIgnoreCase))
                : "—";
            string rejectedList = rejected.Count > 0 ? string.Join("; ", rejected) : "—";

            // троттлинг: пишем сводку только при изменении состава окна/результата
            string signature = $"{inWindowList}|{openedList}|{rejectedList}";
            if (signature == _lastWindowDiagSignature)
            {
                return;
            }

            _lastWindowDiagSignature = signature;

            SendBotLog(
                $"📊 Окно funding {now:HH:mm} UTC — уникальных монет в окне: {inWindowCoins.Count} ({inWindowList}); " +
                $"открыто: {openedCoins.Count} ({openedList}); " +
                $"отсеяно: {rejected.Count} ({rejectedList})",
                LogMessageType.System);
        }

        private void TryClosePairsPastExitDeadline(DateTime now)
        {
            OnBeforeClosePairsCheck(now);

            foreach (var pair in Connections.GetActiveTradePairsSnapshot())
            {
                if (!OpenPositionConnectionPolicy.PairHasOpenLegs(pair))
                {
                    continue;
                }

                if (pair.TargetFundingUtc.Year <= 1970)
                {
                    pair.TargetFundingUtc = FundingTimingLogic.GetNearestFutureFundingUtc(
                        pair.EntryTime != DateTime.MinValue ? pair.EntryTime : now,
                        pair.NextFundingTimeLong,
                        pair.NextFundingTimeShort);
                }

                // Half-close / reconnect: ClosingSinceUtc уже засечён — не ждать PNL_trading>0 / :50.
                string closeReason;
                if (!CarryTradeClosePnlLogic.ShouldContinueIncompleteClose(
                        pair.ClosingSinceUtc,
                        pairHasOpenLegs: true,
                        out closeReason)
                    && !ShouldCloseOpenPair(pair, now, out closeReason))
                {
                    continue;
                }

                pair.LastCloseReason = closeReason;
                if (CarryTradeCoinCloseReentryLogic.IsIncidentCloseReason(closeReason))
                {
                    pair.IncidentReentryBlock = true;
                }

                // Троттлинг: при застрявшей residual-ноге (offline) close повторяется каждый poll —
                // не спамить «🎯 … закрытие» (сам close вызывается безусловно ниже).
                if (LogThrottlePassed(_lastCloseDeadlineLog, pair.SecurityName))
                {
                    SendBotLog(
                        $"🎯 {now:HH:mm} UTC — закрытие {pair.SecurityName} ({closeReason})",
                        LogMessageType.System);
                }

                _shared.State = SignalBotState.Closing;

                if (!Trade.TryCloseSinglePair(pair))
                {
                    if (LogThrottlePassed(_lastCloseIncompleteLog, pair.SecurityName))
                    {
                        SendBotLog(
                            $"⚠️ {pair.SecurityName}: закрытие не завершено — повтор на следующем poll",
                            LogMessageType.System);
                    }

                    _shared.State = SignalBotState.PositionsOpen;
                }
            }

            OnAfterClosePairsCheck(now);
        }

        /// <summary>
        /// Close оставляет State=Closing; если owned ног уже нет — не держать Closing часами
        /// (другие пары ждут funding → цикл не complete).
        /// </summary>
        private void RecoverStuckClosingStateIfFlat()
        {
            if (!CarryTradeClosingStateRecoveryLogic.ShouldRecoverFromStuckClosing(
                    _shared.State,
                    PositionLifecycle.HasOwnedOpenCarryLegs()))
            {
                return;
            }

            _shared.State = SignalBotState.WaitingFunding;
            SendBotLog(
                "♻️ Closing → WaitingFunding: owned ног нет",
                LogMessageType.System);
        }

        /// <summary>
        /// Хук после проверки закрытия открытых пар в poll-tick (наследники — сводный settlement-отчёт).
        /// </summary>
        protected virtual void OnAfterClosePairsCheck(DateTime nowUtc)
        {
        }

        /// <summary>
        /// Хук перед проверкой закрытия открытых пар (наследники — prune runtime-словарей).
        /// </summary>
        protected virtual void OnBeforeClosePairsCheck(DateTime nowUtc)
        {
        }

        /// <summary>
        /// Хук после полного закрытия carry-пары (journal пуст по паре). PNL-бот удаляет funding ledger.
        /// Авто-trim screener ставится в очередь (выполнится, когда open/unowned ног не останется).
        /// </summary>
        internal virtual void OnPairPositionFullyClosed(CarryTradePair pair)
        {
            if (pair != null && CarryTradePairCoinGuard.TryGetCoin(pair, out string coin))
            {
                lock (_sync)
                {
                    CarryTradeCoinCloseReentryLogic.RegisterClose(
                        _coinLastCloseUtc,
                        coin,
                        DateTime.UtcNow,
                        CarryTradeCoinCloseReentryLogic.ResolveCloseCooldownMinutes(
                            _coinReentryCooldownMin?.ValueInt ?? 0,
                            pair.LastCloseReason,
                            pair.IncidentReentryBlock));
                    pair.IncidentReentryBlock = false;
                }
            }

            Connections?.RequestAutoTrimScreener(
                pair == null ? "pair fully closed" : $"pair fully closed ({pair.SecurityName})");
        }

        /// <summary>
        /// PNL override: skip вход при уже активном OI cascade (rolling lookback). Default Off.
        /// </summary>
        internal virtual bool ShouldBlockEntryByOiCascade(
            CarryTradePair pair,
            BotTabSimple tLong,
            BotTabSimple tShort,
            out string reason)
        {
            reason = string.Empty;
            return false;
        }

        /// <summary>
        /// PNL override: сохранить EntryOi USDT baseline при open для exit since-entry.
        /// </summary>
        internal virtual void CaptureEntryOiBaseline(
            CarryTradePair pair,
            BotTabSimple tLong,
            BotTabSimple tShort)
        {
        }

        /// <summary>
        /// Решение о закрытии открытой пары. Базовая реализация — выход по времени:
        /// N минут после фактического funding settlement (Exit After Hour). Боты-наследники
        /// (например FundingSignalCarryTradePNLBot) переопределяют логику выхода.
        /// </summary>
        /// <param name="reason">Причина закрытия для лога (заполняется только при возврате true).</param>
        protected virtual bool ShouldCloseOpenPair(CarryTradePair pair, DateTime now, out string reason)
        {
            reason = string.Empty;

            int exitAfterHourMinutes = _exitAfterHourMinutes?.ValueInt ?? 10;

            if (!FundingTimingLogic.ShouldCloseExit(
                    now,
                    pair.TargetFundingUtc,
                    exitAfterHourMinutes,
                    pairHasOpenPosition: true,
                    pairCloseCompleted: false))
            {
                return false;
            }

            var exitAt = FundingTimingLogic.GetExitDeadlineUtc(pair.TargetFundingUtc, exitAfterHourMinutes);
            reason = $"дедлайн {exitAt:HH:mm} UTC";
            return true;
        }

        private void TryCompleteSignalCycle(DateTime now)
        {
            if (!FundingCycleLogic.IsSignalCycleComplete(Connections.GetActiveTradePairsSnapshot(), now))
            {
                return;
            }

            if (SignalCycleCompletionLogic.ShouldBlockCycleCompletion(PositionLifecycle.HasOwnedOpenCarryLegs()))
            {
                return;
            }

            bool unownedRemain = PositionLifecycle.HasUnownedCarryLegs();

            _shared.PositionsClosed = true;
            _shared.TotalTrades++;

            _shared.PositionsOpened = false;
            _shared.PositionsClosed = false;
            _shared.PositionOpenTime = DateTime.MinValue;
            _shared.TargetFundingUtc = DateTime.MinValue;
            _shared.StaleWaitingFundingSinceUtc = DateTime.MinValue;
            _shared.TradePairs.Clear();
            _lastEntryWaitLog.Clear();
            _lastPredictiveSkipReason.Clear();
            _lastFundingWindowAttemptLog.Clear();
            _lastCloseIncompleteLog.Clear();
            _lastCloseDeadlineLog.Clear();
            Connections.ClearFundingCaches();

            _shared.State = SignalBotState.Cooldown;
            Connections.DisconnectCoinsForCurrentPairs();
            PositionLifecycle.UnwireAll();
            Connections.TrimTabThrottleCaches();
            SaveStats();
            _shared.State = SignalBotState.Idle;

            if (unownedRemain)
            {
                SendBotLog(
                    "✅ Цикл завершён (owned пары закрыты). Unowned сироты — sweep в Regime=OnlyClose",
                    LogMessageType.System);
                TryActivateOnlyCloseForUnownedOrphans();
            }
            else
            {
                SendBotLog("✅ Цикл завершён. Ожидание нового CSV-сигнала", LogMessageType.System);
            }
        }

        private void TryActivateOnlyCloseForUnownedOrphans()
        {
            if (!SignalCycleCompletionLogic.ShouldAutoActivateOnlyClose(
                    PositionLifecycle.HasUnownedCarryLegs(),
                    _regime.ValueString))
            {
                return;
            }

            _regime.ValueString = CarryTradeRegimeLogic.OnlyClose;
            SendBotLog(
                "🔒 Unowned carry legs — auto Regime=OnlyClose (sweep/закрытие сирот)",
                LogMessageType.System);
            ApplyRegimeMonitoring();
        }

        private bool TryRecoverStaleWaitingCycle(DateTime nowUtc)
        {
            if (!CanReloadSignalWithoutOpenLegs() || _staleCycleRecoveryMinutes.ValueInt <= 0)
            {
                _shared.StaleWaitingFundingSinceUtc = DateTime.MinValue;
                return false;
            }

            if (!SignalCycleRecoveryLogic.AllPairsBlockedForEntry(
                    Connections.GetActiveTradePairsSnapshot(),
                    pair => Connections.TryGetFundingDiagnostics(
                        pair,
                        out _,
                        RequiresFundingSettlementInNearestHour)))
            {
                _shared.StaleWaitingFundingSinceUtc = DateTime.MinValue;
                return false;
            }

            if (_shared.StaleWaitingFundingSinceUtc == DateTime.MinValue)
            {
                _shared.StaleWaitingFundingSinceUtc = nowUtc;
                return false;
            }

            if (!SignalCycleRecoveryLogic.ShouldRecoverStaleWaitingCycle(
                    nowUtc,
                    _shared.StaleWaitingFundingSinceUtc,
                    _staleCycleRecoveryMinutes.ValueInt))
            {
                return false;
            }

            ResetStaleCycleToIdle(
                $"все пары без входа ≥{_staleCycleRecoveryMinutes.ValueInt} мин — ожидание нового CSV");
            return true;
        }

        #endregion

        #region Candle Events

        private void SubscribeCandleEventsIfNeeded()
        {
            if (_candleEventsSubscribed)
            {
                return;
            }

            SubscribeCandleEvents(_screenerCount.ValueInt);
            _candleEventsSubscribed = true;
        }

        private void UnsubscribeCandleEventsIfNeeded()
        {
            if (!_candleEventsSubscribed)
            {
                return;
            }

            UnsubscribeCandleEvents();
            _candleEventsSubscribed = false;
        }

        private void SubscribeCandleEvents(int count)
        {
            for (int i = 0; i < count; i++)
            {
                switch (i)
                {
                    case 0: _screeners[i].CandleFinishedEvent += HandleCandle0; break;
                    case 1: _screeners[i].CandleFinishedEvent += HandleCandle1; break;
                    case 2: _screeners[i].CandleFinishedEvent += HandleCandle2; break;
                    case 3: _screeners[i].CandleFinishedEvent += HandleCandle3; break;
                    case 4: _screeners[i].CandleFinishedEvent += HandleCandle4; break;
                    case 5: _screeners[i].CandleFinishedEvent += HandleCandle5; break;
                    case 6: _screeners[i].CandleFinishedEvent += HandleCandle6; break;
                    case 7: _screeners[i].CandleFinishedEvent += HandleCandle7; break;
                    case 8: _screeners[i].CandleFinishedEvent += HandleCandle8; break;
                    case 9: _screeners[i].CandleFinishedEvent += HandleCandle9; break;
                }
            }
        }

        private void UnsubscribeCandleEvents()
        {
            for (int i = 0; i < _screeners.Count; i++)
            {
                switch (i)
                {
                    case 0: _screeners[i].CandleFinishedEvent -= HandleCandle0; break;
                    case 1: _screeners[i].CandleFinishedEvent -= HandleCandle1; break;
                    case 2: _screeners[i].CandleFinishedEvent -= HandleCandle2; break;
                    case 3: _screeners[i].CandleFinishedEvent -= HandleCandle3; break;
                    case 4: _screeners[i].CandleFinishedEvent -= HandleCandle4; break;
                    case 5: _screeners[i].CandleFinishedEvent -= HandleCandle5; break;
                    case 6: _screeners[i].CandleFinishedEvent -= HandleCandle6; break;
                    case 7: _screeners[i].CandleFinishedEvent -= HandleCandle7; break;
                    case 8: _screeners[i].CandleFinishedEvent -= HandleCandle8; break;
                    case 9: _screeners[i].CandleFinishedEvent -= HandleCandle9; break;
                }
            }
        }

        private void HandleCandle0(List<Candle> c, BotTabSimple t) => HandleCandle(c, t, 0);
        private void HandleCandle1(List<Candle> c, BotTabSimple t) => HandleCandle(c, t, 1);
        private void HandleCandle2(List<Candle> c, BotTabSimple t) => HandleCandle(c, t, 2);
        private void HandleCandle3(List<Candle> c, BotTabSimple t) => HandleCandle(c, t, 3);
        private void HandleCandle4(List<Candle> c, BotTabSimple t) => HandleCandle(c, t, 4);
        private void HandleCandle5(List<Candle> c, BotTabSimple t) => HandleCandle(c, t, 5);
        private void HandleCandle6(List<Candle> c, BotTabSimple t) => HandleCandle(c, t, 6);
        private void HandleCandle7(List<Candle> c, BotTabSimple t) => HandleCandle(c, t, 7);
        private void HandleCandle8(List<Candle> c, BotTabSimple t) => HandleCandle(c, t, 8);
        private void HandleCandle9(List<Candle> c, BotTabSimple t) => HandleCandle(c, t, 9);

        private void HandleCandle(List<Candle> candles, BotTabSimple tab, int idx)
        {
            if (_shared.IsDisposed || _regime.ValueString == "Off" || candles == null || candles.Count == 0 || tab == null)
            {
                return;
            }

            var now = DateTime.UtcNow;

            // Свечи приходят от живых коннекторов независимо от poll-таймера — используем их как
            // надёжный сторож: если poll-цикл «замолчал» при Regime=On, восстановим его здесь.
            MaybeRecoverStuckPoll(now, "candle");

            if (!TabEventThrottle.ShouldProcess(_sync, _shared.LastHandleCandleCallByTab, tab, HandleCandleThrottle, now))
            {
                return;
            }

            Connections.UpdateReadyStatus();

            if (tab.Connector != null && tab.EventsIsOn)
            {
                Connections.WaitForApiRateLimit();
                string securityName = CoinNameNormalizer.GetBaseCoinName(tab.Connector.SecurityName, _suffixesToStrip.ValueString);
                Connections.UpdateFundingFromOsEngine(tab, securityName, idx);
            }

            if ((now - _shared.LastMemoryCleanup) >= MemoryCleanupInterval)
            {
                _shared.LastMemoryCleanup = now;
            }

            if (_shared.LastCacheUpdate == DateTime.MinValue || (now - _shared.LastCacheUpdate).TotalSeconds >= 5)
            {
                Ui.UpdatePairsTable();
                _shared.LastCacheUpdate = now;
            }
        }

        #endregion

        #region Persistence

        private void SaveStats()
        {
            try
            {
                File.WriteAllLines(_statsFilePath, new[]
                {
                    $"BotVersion={FundingSignalBotVersion.Version}",
                    $"TotalTrades={_shared.TotalTrades}",
                    $"SuccessfulTrades={_shared.SuccessfulTrades}",
                    $"LastUpdate={DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}"
                });
            }
            catch (Exception ex)
            {
                SendBotLog($"Ошибка сохранения статистики: {ex.Message}", LogMessageType.Error);
            }
        }

        private void LoadStats()
        {
            if (!File.Exists(_statsFilePath))
            {
                return;
            }

            try
            {
                foreach (var line in File.ReadAllLines(_statsFilePath))
                {
                    var parts = line.Split('=');
                    if (parts.Length != 2)
                    {
                        continue;
                    }

                    switch (parts[0])
                    {
                        case "TotalTrades": _shared.TotalTrades = int.Parse(parts[1]); break;
                        case "SuccessfulTrades": _shared.SuccessfulTrades = int.Parse(parts[1]); break;
                    }
                }
            }
            catch (Exception ex)
            {
                SendBotLog($"Ошибка загрузки статистики: {ex.Message}", LogMessageType.Error);
            }
        }

        #endregion

        #region Lifecycle

        private void UnsubscribeFromEvents()
        {
            Connections.StopStartupConnectionEnforcement();
            Connections.UnsubscribeScreenerTabEvents();
            Connections.UnsubscribeAllFundingEvents();
            UnsubscribeCandleEventsIfNeeded();

            ParametrsChangeByUser -= OnParametersChangedByUser;
            DeleteEvent -= DeleteBot;
        }

        #endregion

        #region Volume

        /// <summary>
        /// Объём одной ноги по параметрам бота (Contracts / Contract currency / Deposit percent).
        /// Учитывает <see cref="Security.Lot"/> (контрактный множитель OsEngine) и округление
        /// <see cref="Security.DecimalsVolume"/>, плюс <see cref="Security.VolumeStep"/> (lot size биржи).
        /// Для carry-пары перед ордером вызывайте <see cref="TryGetPairVolume"/> — там шаг обеих ног.
        /// </summary>
        internal decimal GetVolume(BotTabSimple tab)
        {
            decimal volume = 0;

            if (tab == null)
            {
                return 0;
            }

            if (_volumeType.ValueString == "Contracts")
            {
                volume = ApplyVolumeStep(tab, _volume.ValueDecimal);
            }
            else if (_volumeType.ValueString == "Contract currency")
            {
                decimal contractPrice = tab.PriceBestAsk;
                volume = _volume.ValueDecimal / contractPrice;

                if (StartProgram == StartProgram.IsOsTrader)
                {
                    IServerPermission serverPermission = ServerMaster.GetServerPermission(tab.Connector.ServerType);

                    if (serverPermission != null &&
                        serverPermission.IsUseLotToCalculateProfit &&
                        tab.Security.Lot != 0 &&
                        tab.Security.Lot > 1)
                    {
                        volume = _volume.ValueDecimal / (contractPrice * tab.Security.Lot);
                    }

                    volume = Math.Round(volume, tab.Security.DecimalsVolume);
                }
                else
                {
                    volume = Math.Round(volume, 6);
                }

                volume = ApplyVolumeStep(tab, volume);
            }
            else if (_volumeType.ValueString == "Deposit percent")
            {
                Portfolio myPortfolio = tab.Portfolio;

                if (myPortfolio == null)
                {
                    return 0;
                }

                decimal portfolioPrimeAsset = 0;

                if (_tradeAssetInPortfolio.ValueString == "Prime")
                {
                    portfolioPrimeAsset = myPortfolio.ValueCurrent;
                }
                else
                {
                    List<PositionOnBoard> positionOnBoard = myPortfolio.GetPositionOnBoard();

                    if (positionOnBoard == null)
                    {
                        return 0;
                    }

                    for (int i = 0; i < positionOnBoard.Count; i++)
                    {
                        if (positionOnBoard[i].SecurityNameCode == _tradeAssetInPortfolio.ValueString)
                        {
                            portfolioPrimeAsset = positionOnBoard[i].ValueCurrent;
                            break;
                        }
                    }
                }

                if (portfolioPrimeAsset == 0)
                {
                    SendNewLogMessage("Can`t found portfolio " + _tradeAssetInPortfolio.ValueString, LogMessageType.Error);
                    return 0;
                }

                decimal moneyOnPosition = portfolioPrimeAsset * (_volume.ValueDecimal / 100);

                decimal qty = moneyOnPosition / tab.PriceBestAsk / tab.Security.Lot;

                if (tab.StartProgram == StartProgram.IsOsTrader)
                {
                    if (tab.Security.UsePriceStepCostToCalculateVolume == true
                        && tab.Security.PriceStep != tab.Security.PriceStepCost
                        && tab.PriceBestAsk != 0
                        && tab.Security.PriceStep != 0
                        && tab.Security.PriceStepCost != 0)
                    {
                        qty = moneyOnPosition / (tab.PriceBestAsk / tab.Security.PriceStep * tab.Security.PriceStepCost);
                    }

                    qty = Math.Round(qty, tab.Security.DecimalsVolume);
                }
                else
                {
                    qty = Math.Round(qty, 7);
                }

                return ApplyVolumeStep(tab, qty);
            }

            return volume;
        }

        /// <summary>
        /// Объём carry-пары: расчёт по long-вкладке + auto-cap от свободного USDT обеих ног
        /// + нормализация под VolumeStep обеих бирж.
        /// </summary>
        internal bool TryGetPairVolume(
            BotTabSimple tLong,
            BotTabSimple tShort,
            out decimal volume,
            out string reason)
        {
            volume = 0;
            reason = string.Empty;

            if (tLong == null || tShort == null)
            {
                reason = "вкладка long/short не найдена";
                return false;
            }

            volume = GetVolume(tLong);
            if (volume <= 0)
            {
                reason = "volume=0";
                return false;
            }

            // Auto-volume (Contract currency): notional UI → min(UI, floor(min(free)×frac)).
            // Если free не читается (0/0) — fail-open на UI Volume (не блокируем весь open-path).
            if (_volumeType.ValueString == "Contract currency" &&
                _autoVolumeFreeFractionPct != null &&
                _autoVolumeFreeFractionPct.ValueDecimal > 0m)
            {
                decimal ask = tLong.PriceBestAsk;
                if (ask > 0m)
                {
                    decimal freeLong = TryGetFreeUsdt(tLong);
                    decimal freeShort = TryGetFreeUsdt(tShort);
                    if (freeLong > 0m || freeShort > 0m)
                    {
                        decimal uiNotional = _volume.ValueDecimal;
                        decimal cappedNotional = CarryTradeAutoVolumeLogic.CapNotionalUsdt(
                            uiNotional,
                            freeLong,
                            freeShort,
                            _autoVolumeFreeFractionPct.ValueDecimal / 100m);

                        if (cappedNotional <= 0m)
                        {
                            reason =
                                $"auto-volume: free USDT недостаточно " +
                                $"(long={freeLong:F1} short={freeShort:F1}, frac={_autoVolumeFreeFractionPct.ValueDecimal:F0}%)";
                            volume = 0;
                            return false;
                        }

                        if (cappedNotional < uiNotional - 0.01m)
                        {
                            decimal cappedContracts = cappedNotional / ask;
                            if (StartProgram == StartProgram.IsOsTrader &&
                                tLong.Security?.Lot > 1)
                            {
                                cappedContracts = cappedNotional / (ask * tLong.Security.Lot);
                            }

                            volume = ApplyVolumeStep(tLong, cappedContracts);
                            SendBotLog(
                                $"📉 auto-volume notional {uiNotional:F0}→{cappedNotional:F0} USDT " +
                                $"(free min={Math.Min(freeLong, freeShort):F1}, frac={_autoVolumeFreeFractionPct.ValueDecimal:F0}%)",
                                LogMessageType.System);
                        }
                    }
                }
            }

            decimal maxNotional = _maxNotionalUsdt?.ValueDecimal ?? 0m;
            if (maxNotional > 0m && volume > 0m)
            {
                decimal askForCap = tLong.PriceBestAsk;
                if (askForCap > 0m)
                {
                    decimal lot = 1m;
                    if (StartProgram == StartProgram.IsOsTrader && tLong.Security?.Lot > 1)
                    {
                        lot = tLong.Security.Lot;
                    }

                    decimal cappedQty = CarryTradeAutoVolumeLogic.CapContractsByMaxNotionalUsdt(
                        volume,
                        askForCap,
                        lot,
                        maxNotional);
                    if (cappedQty > 0m && cappedQty < volume - 0.0000001m)
                    {
                        decimal beforeQty = volume;
                        volume = ApplyVolumeStep(tLong, cappedQty);
                        SendBotLog(
                            $"📉 max-notional {maxNotional:F0} USDT: qty {beforeQty}→{volume} " +
                            $"(ask={askForCap:F6})",
                            LogMessageType.System);
                    }
                    else if (cappedQty <= 0m)
                    {
                        reason = $"max-notional {maxNotional:F0} USDT: volume=0";
                        volume = 0;
                        return false;
                    }
                }
            }

            decimal rawVolume = volume;
            if (!CarryTradeVolumeValidator.TryAlignPairVolume(
                    rawVolume,
                    tLong.Security?.VolumeStep ?? 0m,
                    tLong.Security?.DecimalsVolume ?? 0,
                    tShort.Security?.VolumeStep ?? 0m,
                    tShort.Security?.DecimalsVolume ?? 0,
                    out volume,
                    out reason))
            {
                return false;
            }

            if (volume != rawVolume)
            {
                SendBotLog(
                    $"📐 объём выровнен {rawVolume}→{volume} " +
                    $"(long step={tLong.Security?.VolumeStep ?? 0}, short step={tShort.Security?.VolumeStep ?? 0})",
                    LogMessageType.System);
            }

            return volume > 0;
        }

        /// <summary>Свободный USDT на вкладке (ValueCurrent − ValueBlocked), 0 если нет данных.</summary>
        internal static decimal TryGetFreeUsdt(BotTabSimple tab)
        {
            if (tab?.Portfolio == null)
            {
                return 0m;
            }

            try
            {
                List<PositionOnBoard> poses = tab.Portfolio.GetPositionOnBoard();
                PositionOnBoard usdt = poses?.Find(p =>
                    string.Equals(p.SecurityNameCode, "USDT", StringComparison.OrdinalIgnoreCase));
                if (usdt == null)
                {
                    return 0m;
                }

                decimal free = usdt.ValueCurrent - usdt.ValueBlocked;
                return free > 0m ? free : 0m;
            }
            catch
            {
                return 0m;
            }
        }

        private static decimal ApplyVolumeStep(BotTabSimple tab, decimal volume)
        {
            if (tab?.Security == null || volume <= 0)
            {
                return volume;
            }

            return CarryTradeVolumeValidator.NormalizeToSecurityStep(
                volume,
                tab.Security.VolumeStep,
                tab.Security.DecimalsVolume);
        }

        #endregion

        private void DeleteBot()
        {
            if (_shared.IsDisposed)
            {
                return;
            }

            _shared.IsDisposed = true;
            _signalMonitoringActive = false;

            if (_heartbeatTimer != null)
            {
                _heartbeatTimer.Dispose();
                _heartbeatTimer = null;
            }

            StopSignalMonitoring();
            UnsubscribeFromEvents();
            PositionLifecycle.UnwireAll();
            Connections.DisconnectAllCoins();

            try
            {
                _tradFiRefreshCts?.Cancel();
                _tradFiRefreshCts?.Dispose();
                _tradFiRefreshCts = null;
            }
            catch
            {
                // игнорируем — CTS мог быть уже освобождён
            }

            lock (_sync)
            {
                _shared.TradePairs.Clear();
                _shared.ConnectedTabs.Clear();
                Connections.ClearFundingCaches();
                _lastEntryWaitLog.Clear();
                _lastPredictiveSkipReason.Clear();
                _lastFundingWindowAttemptLog.Clear();
                _lastCloseIncompleteLog.Clear();
                _lastCloseDeadlineLog.Clear();
                _coinLastCloseUtc.Clear();
                _coinOpenTimesUtc.Clear();
                _predictiveFundingHistory.Clear();
                _shared.LastHandleCandleCallByTab.Clear();
                _shared.LastFundingEventByTab.Clear();
                for (int i = 0; i < _shared.TabCaches.Count; i++)
                {
                    _shared.TabCaches[i].Clear();
                }
            }

            Ui.ClearUiGridRows();
            Ui.DisposeUi();

            _shared.ManuallyDisconnectedTabs.Clear();
            _shared.PendingConnects.Clear();
            Connections.ClearSessionCoinExclusions();

            SaveStats();
            SendBotLog($"🛑 {FundingSignalBotVersion.LogName} остановлен", LogMessageType.System);
            _secondaryTelegram.Dispose();
            _mainTgFanout.Dispose();
            _secondTgFanout.Dispose();
        }

        public override string GetNameStrategyType() => FundingSignalBotVersion.BotName;
        public override void ShowIndividualSettingsDialog() { }
    }
}
