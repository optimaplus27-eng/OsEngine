/**
 * SmartMoneyDivergenceExecutorBot — reader: smart_money_signals.csv → single-leg perp (multi-position v1.5.0).
 */
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OsEngine;
using OsEngine.Entity;
using OsEngine.Logging;
using OsEngine.Market;
using OsEngine.Market.Connectors;
using OsEngine.Market.Servers;
using OsEngine.OsTrader.Panels;
using OsEngine.OsTrader.Panels.Attributes;
using OsEngine.OsTrader.Panels.Tab;
using OsEngine.Robots.Arbitrage.FundingSignals;

namespace OsEngine.Robots.Arbitrage
{
    [Bot("SmartMoneyDivergenceExecutorBot")]
    public class SmartMoneyDivergenceExecutorBot : BotPanel
    {
        private const int MaxExchanges = 8;
        private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);
        private const string PositionCommentPrefix = "SmartMoneyDiv";
        private const int SmTgExtraRecipientSlots = 3;

        private readonly List<BotTabScreener> _screeners = new List<BotTabScreener>();
        private StrategyParameterString _regime;
        private StrategyParameterBool _usePaperTrading;
        private StrategyParameterBool _refetchLsBeforeEntry;
        private StrategyParameterString _signalsPath;
        private StrategyParameterInt _exchangeCount;
        private StrategyParameterString _suffixesToStrip;
        private StrategyParameterInt _maxOpenPositions;
        private StrategyParameterString _priorityMode;
        private StrategyParameterString _maxOpenPriorityScore;
        private StrategyParameterString _perExchangeCoinMode;
        private StrategyParameterString _globalCoinMode;
        private StrategyParameterDecimal _minCompositeScore;
        private StrategyParameterString _skipCoinsCsv;
        private StrategyParameterInt _maxSignalAgeMin;
        private StrategyParameterInt _confirmCycles;
        private StrategyParameterInt _reentryCooldownMin;
        private StrategyParameterInt _apiRequestDelayMs;
        private StrategyParameterDecimal _stopLossPct;
        private StrategyParameterBool _dynamicStopEnabled;
        private StrategyParameterInt _atrPeriod;
        private StrategyParameterDecimal _atrMult;
        private StrategyParameterDecimal _dynStopMinPct;
        private StrategyParameterDecimal _dynStopMaxPct;
        private StrategyParameterDecimal _dynStopHardCapPct;
        private StrategyParameterDecimal _oiWidenMax;
        private StrategyParameterDecimal _fadeStopMult;
        private StrategyParameterBool _scaleTpWithStop;
        private StrategyParameterDecimal _tp1RMultiple;
        private StrategyParameterDecimal _tp2TrailRMultiple;
        private StrategyParameterBool _beBufferEnabled;
        private StrategyParameterDecimal _beBufferPct;
        private StrategyParameterDecimal _beFeePct;
        private StrategyParameterBool _chopExitEnabled;
        private StrategyParameterInt _chopMinutes;
        private StrategyParameterDecimal _chopRangeFrac;
        private StrategyParameterDecimal _chopMinRangePct;
        private StrategyParameterDecimal _closeBookFrac;
        private StrategyParameterBool _atrEntryFilterEnabled;
        private StrategyParameterDecimal _atrEntryMaxRatio;
        private StrategyParameterInt _atrMedianWindow;
        private StrategyParameterDecimal _takeProfitPct;
        private StrategyParameterDecimal _trailingStopPct;
        private StrategyParameterDecimal _tp1VolumePct;
        private StrategyParameterDecimal _tp1TriggerPct;
        private StrategyParameterDecimal _tp2TrailingPct;
        private StrategyParameterBool _smExitEnabled;
        private StrategyParameterInt _smExitPollSec;
        private StrategyParameterDecimal _smExitDivFactor;
        private StrategyParameterDecimal _smExitMinComposite;
        private StrategyParameterBool _fundingFlipExit;
        private StrategyParameterInt _maxHoldHours;
        private StrategyParameterDecimal _slippagePct;
        private StrategyParameterDecimal _closeSlippagePct;
        private StrategyParameterInt _closeRepriceIntervalSec;
        private StrategyParameterInt _closeChaseTimeoutSec;
        private StrategyParameterString _volumeType;
        private StrategyParameterDecimal _volumeValue;
        private StrategyParameterString _tradeAssetInPortfolio;
        private StrategyParameterDecimal _maxPoses;
        private StrategyParameterString _skipTradFiPerps;
        private StrategyParameterString _tradFiCoins;
        private StrategyParameterBool _autoUpdateTradFiCoins;
        private StrategyParameterInt _tradFiBufferAfterOpenMin;
        private StrategyParameterInt _tradFiBufferBeforeCloseMin;
        private StrategyParameterInt _maxTradFiOpenPositions;
        private StrategyParameterBool _tradFiHaltForceClose;
        private StrategyParameterInt _tradFiHaltForceCloseMin;
        private StrategyParameterBool _smTgEnabled;
        private StrategyParameterString _smTgBotToken;
        private StrategyParameterString _smTgChatId;
        private StrategyParameterString _smTgLevel;
        private readonly List<StrategyParameterString> _exchangeIds = new List<StrategyParameterString>();
        private readonly List<StrategyParameterString> _symbolExamples = new List<StrategyParameterString>();
        private readonly List<StrategyParameterString> _smTgExtraChatIds = new List<StrategyParameterString>();
        private readonly List<StrategyParameterString> _smTgExtraLevels = new List<StrategyParameterString>();

        private readonly SmartMoneyTelegramNotifier _smartMoneyTelegram = new SmartMoneyTelegramNotifier();
        private System.Threading.Timer _pollTimer;
        private readonly object _sync = new object();
        private readonly object _pollSync = new object();
        private CancellationTokenSource _refetchCts;
        private DateTime _lastPollOverlapLogUtc = DateTime.MinValue;
        private readonly Dictionary<string, DateTime> _reentryBlockedUntilByCoin = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, SmartMoneyConfirmState> _confirmStates =
            new Dictionary<string, SmartMoneyConfirmState>(StringComparer.Ordinal);
        private readonly List<RuntimeOpenSlot> _openSlots = new List<RuntimeOpenSlot>();
        private readonly Queue<SmartMoneyOpenCandidate> _refetchQueue = new Queue<SmartMoneyOpenCandidate>();
        private readonly Queue<string> _smExitMetricsQueue = new Queue<string>();
        private readonly HashSet<string> _smExitMetricsQueued = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _pendingRestoreComments = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly SmartMoneyDivergenceExecutorUi _ui;
        private readonly string _botInstanceName;
        private readonly HashSet<string> _loggedMissingTabSymbols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _sessionExcludedCoinKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DateTime> _lastCloseRepriceUtc =
            new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private static readonly TimeSpan CloseThrottleMapRetention = TimeSpan.FromMinutes(10);
        // Offline-connector close hardening (перенос FundingSignal v1.6.125 / Fix B):
        // на офлайн-вкладке close-ордер лишь порождает "Подключение к торговой площадке
        // отсутствует" и спамит лог. Троттлим предупреждение (1/мин на вкладку).
        private readonly Dictionary<string, DateTime> _lastOfflineCloseWarnUtc =
            new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        private DateTime _lastThrottle429ReportUtc = DateTime.MinValue;
        private static readonly TimeSpan OfflineCloseWarnThrottle = TimeSpan.FromMinutes(1);
        private readonly Dictionary<int, DateTime> _lastReloadSecuritiesUtc = new Dictionary<int, DateTime>();
        private static readonly TimeSpan ReloadSecuritiesThrottle =
            CarryTradeCoinProvisionLogic.DefaultReloadSecuritiesThrottle;
        private string _lastLoggedFingerprint = string.Empty;
        private readonly Dictionary<string, string> _lastConfirmLogKeys = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _lastConfirmReadyLogKeys = new Dictionary<string, string>(StringComparer.Ordinal);
        private DateTime _lastConfirmProgressLogUtc = DateTime.MinValue;
        private DateTime _lastLiveKeepSlotLogUtc = DateTime.MinValue;
        private readonly Dictionary<string, string> _lastAtrRegimeLogKeys = new Dictionary<string, string>(StringComparer.Ordinal);
        private volatile bool _refetchInProgress;
        private volatile bool _smExitMetricsInProgress;
        private bool _isDisposed;

        internal StrategyParameterBool UsePaperTrading => _usePaperTrading;

        private sealed class RuntimeOpenSlot
        {
            public SmartMoneyOpenSlot Slot { get; set; }
            public BotTabSimple Tab { get; set; }
            public Position LivePosition { get; set; }
        }

        public SmartMoneyDivergenceExecutorBot(string name, StartProgram startProgram) : base(name, startProgram)
        {
            if (startProgram is StartProgram.IsOsOptimizer or StartProgram.IsTester)
            {
                return;
            }

            _botInstanceName = name ?? string.Empty;
            _ui = new SmartMoneyDivergenceExecutorUi(this);

            _regime = CreateParameter("Regime", "Off", new[] { "Off", "On", "OnlyClose" }, "Settings");
            _usePaperTrading = CreateParameter("Paper Trading", true, "Settings");
            _signalsPath = CreateParameter(
                "Signals Path",
                @"C:\FundingArbitrageSignalsBot\data\signals\smart_money_signals.csv",
                "Settings");
            _exchangeCount = CreateParameter("Exchange Count", 4, 1, MaxExchanges, 1, "Exchange Mapping");

            // Один screener на биржу (1:1). Смешивать Binance+Bybit в одном BotTabScreener нельзя,
            // поэтому создаём N=Exchange Count screener'ов сразу после параметра (паттерн PricePNL).
            int screenerCount = Math.Min(Math.Max(_exchangeCount.ValueInt, 1), MaxExchanges);
            for (int i = 0; i < screenerCount; i++)
            {
                TabCreate(BotTabType.Screener);
                _screeners.Add(TabsScreener[i]);
            }

            _suffixesToStrip = CreateParameter("Suffixes to Strip", ".P, -USDT-SWAP, USDT, /USDT", "Exchange Mapping");
            // Defaults v1.7.5: ужесточение входа после paper stop-loss sink (−120 USDT).
            // Цель — меньше слабых входов → меньше массовых SL; size/slots снижены на калибровку.
            _maxOpenPositions = CreateParameter("Max Open Positions", 1, 0, 32, 1, "Settings");
            _refetchLsBeforeEntry = CreateParameter("Re-fetch L/S Before Entry", true, "Open Filters");
            _minCompositeScore = CreateParameter("Min Composite Score", 0.70m, 0.1m, 1m, 0.05m, "Open Filters");
            _skipCoinsCsv = CreateParameter("Skip Coins (CSV)", "INJ, HOME", "Open Filters");
            _maxSignalAgeMin = CreateParameter("Max Signal Age (min)", 5, 1, 120, 1, "Open Filters");
            _confirmCycles = CreateParameter("Confirm Cycles", 3, 1, 5, 1, "Open Filters");
            _reentryCooldownMin = CreateParameter("Reentry Cooldown (min)", 120, 0, 480, 5, "Open Filters");
            _apiRequestDelayMs = CreateParameter("API Request Delay (ms)", 300, 0, 5000, 50, "Open Filters");
            _slippagePct = CreateParameter("Slippage %", 0.05m, 0m, 2m, 0.01m, "Open Filters");
            _priorityMode = CreateParameter(
                "Priority Mode",
                "Score",
                new[] { "Off", "Score", "Tier", "Best PNL" },
                "Open Filters");
            _maxOpenPriorityScore = CreateParameter(
                "Max Open Priority Score",
                "< 4",
                new[] { "< 6", "< 5", "< 4", "< 3", "< 2", "< 1", "< 0" },
                "Open Filters");
            _perExchangeCoinMode = CreateParameter(
                "Per Exchange Coin Mode",
                "Any coins",
                new[] { "One coin only", "Any coins" },
                "Open Filters");
            _globalCoinMode = CreateParameter(
                "Global Coin Mode",
                "One coin only",
                new[] { "One coin only", "Any coins" },
                "Open Filters");
            _stopLossPct = CreateParameter("Stop Loss %", 2.0m, 0.1m, 20m, 0.1m, "Exit");
            _dynamicStopEnabled = CreateParameter("Dynamic Stop", true, "Exit");
            _atrPeriod = CreateParameter("ATR Period", 14, 5, 50, 1, "Exit");
            _atrMult = CreateParameter("ATR Mult", 1.5m, 0.5m, 4m, 0.1m, "Exit");
            _dynStopMinPct = CreateParameter("Dyn Stop Min %", 1.2m, 0.5m, 5m, 0.1m, "Exit");
            _dynStopMaxPct = CreateParameter("Dyn Stop Max %", 4.5m, 1m, 10m, 0.1m, "Exit");
            _dynStopHardCapPct = CreateParameter("Dyn Stop Hard Cap %", 5.0m, 2m, 15m, 0.1m, "Exit");
            _oiWidenMax = CreateParameter("OI Widen Max", 0.25m, 0m, 1m, 0.05m, "Exit");
            _fadeStopMult = CreateParameter("Fade Stop Mult", 0.70m, 0.4m, 1m, 0.05m, "Exit");
            _scaleTpWithStop = CreateParameter("Scale TP with Stop", true, "Exit");
            _tp1RMultiple = CreateParameter("TP1 R Multiple", 0.6m, 0.2m, 2m, 0.1m, "Exit");
            _tp2TrailRMultiple = CreateParameter("TP2 Trail R Multiple", 0.45m, 0.1m, 2m, 0.05m, "Exit");
            _beBufferEnabled = CreateParameter("BE Buffer After TP1", true, "Exit");
            _beBufferPct = CreateParameter("BE Buffer %", 0.08m, 0m, 1m, 0.01m, "Exit");
            _beFeePct = CreateParameter("BE Fee %", 0.05m, 0m, 1m, 0.01m, "Exit");
            _chopExitEnabled = CreateParameter("Chop Exit", true, "Exit");
            _chopMinutes = CreateParameter("Chop Minutes", 20, 5, 120, 1, "Exit");
            _chopRangeFrac = CreateParameter("Chop Range Frac", 0.25m, 0.05m, 1m, 0.05m, "Exit");
            _chopMinRangePct = CreateParameter("Chop Min Range %", 0.50m, 0m, 2m, 0.05m, "Exit");
            _closeBookFrac = CreateParameter("Close Book Frac", 0.30m, 0m, 1m, 0.05m, "Exit");
            _atrEntryFilterEnabled = CreateParameter("ATR Entry Filter", true, "Open Filters");
            _atrEntryMaxRatio = CreateParameter("ATR Entry Max Ratio", 2.5m, 1m, 10m, 0.1m, "Open Filters");
            _atrMedianWindow = CreateParameter("ATR Median Window", 20, 5, 60, 1, "Open Filters");
            _takeProfitPct = CreateParameter("Take Profit %", 3m, 0.1m, 50m, 0.1m, "Exit");
            _trailingStopPct = CreateParameter("Trailing Stop %", 0m, 0m, 20m, 0.1m, "Exit");
            _tp1VolumePct = CreateParameter("TP1 Volume %", 50m, 0m, 99m, 1m, "Exit");
            _tp1TriggerPct = CreateParameter("TP1 Trigger %", 1.5m, 0.1m, 50m, 0.1m, "Exit");
            _tp2TrailingPct = CreateParameter("TP2 Trailing %", 1m, 0m, 20m, 0.1m, "Exit");
            _smExitEnabled = CreateParameter("SM Exit Enabled", true, "Exit");
            _smExitPollSec = CreateParameter("SM Exit Poll (sec)", 90, 30, 600, 10, "Exit");
            _smExitDivFactor = CreateParameter("SM Exit Div Factor", 0.5m, 0.1m, 1m, 0.05m, "Exit");
            _smExitMinComposite = CreateParameter("SM Exit Min Composite", 0.40m, 0m, 1m, 0.05m, "Exit");
            _fundingFlipExit = CreateParameter("Funding Flip Exit", false, "Exit");
            _maxHoldHours = CreateParameter("Max Hold (hours)", 12, 1, 240, 1, "Exit");
            _closeSlippagePct = CreateParameter("Close Slippage %", 0.05m, 0.01m, 1m, 0.01m, "Exit");
            _closeRepriceIntervalSec = CreateParameter("Close Reprice Interval (sec)", 3, 1, 60, 1, "Exit");
            _closeChaseTimeoutSec = CreateParameter("Close Chase Timeout (sec)", 90, 10, 600, 5, "Exit");
            _volumeType = CreateParameter(
                "Volume type",
                "Contract currency",
                new[] { "Contracts", "Contract currency", "Deposit percent" },
                "Volume");
            _volumeValue = CreateParameter("Volume", 25m, 0.01m, 100m, 0.01m, "Volume");
            _tradeAssetInPortfolio = CreateParameter("Asset in portfolio", "Prime", "Volume");
            _maxPoses = CreateParameter("Max Portfolio Exposure %", 25m, 1m, 100m, 0.1m, "Volume");

            const string tradFiTab = "TradFi";
            _skipTradFiPerps = CreateParameter("Skip TradFi Perps", "On", new[] { "On", "Off" }, tradFiTab);
            _tradFiCoins = CreateParameter("TradFi Coins (CSV)", TradFiCoinRegistry.DefaultTradFiCoins, tradFiTab);
            _autoUpdateTradFiCoins = CreateParameter("Auto Update TradFi Coins", true, tradFiTab);
            _tradFiBufferAfterOpenMin = CreateParameter("TradFi Entry Buffer After Open (min)", 5, 0, 60, 1, tradFiTab);
            _tradFiBufferBeforeCloseMin = CreateParameter("TradFi Entry Buffer Before Close (min)", 30, 0, 120, 5, tradFiTab);
            _maxTradFiOpenPositions = CreateParameter("Max TradFi Open Positions", 1, 0, 32, 1, tradFiTab);
            _tradFiHaltForceClose = CreateParameter("TradFi Halt Force Close", true, tradFiTab);
            _tradFiHaltForceCloseMin = CreateParameter("TradFi Halt Force Close (min)", 3, 1, 60, 1, tradFiTab);

            // Всегда создаём MaxExchanges слотов: смена Exchange Count в GUI не умеет
            // досоздавать CreateParameter — иначе при Count=4 в окне остаётся только Id 1.
            for (int i = 0; i < MaxExchanges; i++)
            {
                _exchangeIds.Add(CreateParameter($"Exchange Id {i + 1}", DefaultExchangeId(i), "Exchange Mapping"));
                _symbolExamples.Add(CreateParameter(
                    $"Symbol Example Ex {i + 1}",
                    DefaultSymbolExample(i),
                    "Exchange Mapping"));
            }

            const string smTelegramTab = "Telegram (Smart Money)";
            _smTgEnabled = CreateParameter("Smart Money TG вкл.", false, smTelegramTab);
            _smTgBotToken = CreateParameter("Smart Money TG Bot Token", string.Empty, smTelegramTab);
            _smTgChatId = CreateParameter("Smart Money TG Chat Id", string.Empty, smTelegramTab);
            _smTgLevel = CreateParameter(
                "Smart Money TG уровень",
                SmartMoneyTelegramLevels.PaperCloseOnly,
                SmartMoneyTelegramLevels.PrimaryLevels,
                smTelegramTab);

            for (int i = 1; i <= SmTgExtraRecipientSlots; i++)
            {
                _smTgExtraChatIds.Add(CreateParameter(
                    $"Доп. получатель {i} Chat Id", string.Empty, smTelegramTab));
                _smTgExtraLevels.Add(CreateParameter(
                    $"Доп. получатель {i} уровень",
                    SmartMoneyTelegramLevels.Off,
                    SmartMoneyTelegramLevels.WithOff,
                    smTelegramTab));
            }

            _ui.CreateAllTabs();

            SmartMoneyUiParameterHints.ApplyExecutor(ParamGuiSettings, MaxExchanges);

            SendNewLogMessage(
                $"✅ {SmartMoneyDivergenceVersion.ExecutorBotName} v{SmartMoneyDivergenceVersion.ExecutorVersion} инициализирован " +
                $"({_screeners.Count} screener'ов, 1 на биржу)",
                LogMessageType.System);
            ParametrsChangeByUser += OnParametersChangedByUser;
            ConfigureSmartMoneyTelegram();
            TryRestoreAllOpenPaperPositions();
            TryRestoreReentryCooldowns();
            TryRestoreUntrackedLivePositions();
            DeleteEvent += DeleteBot;
            _refetchCts = new CancellationTokenSource();
            _pollTimer = new System.Threading.Timer(_ => PollTick(), null, PollInterval, PollInterval);
        }

        internal SmartMoneyPaperPosition GetPaperPositionSnapshot()
        {
            lock (_sync)
            {
                return _openSlots.FirstOrDefault(s => s.Slot?.Paper != null)?.Slot?.Paper;
            }
        }

        internal List<SmartMoneyPaperPosition> GetPaperPositionsSnapshot()
        {
            lock (_sync)
            {
                return _openSlots
                    .Where(s => s.Slot?.Paper != null)
                    .Select(s => s.Slot.Paper)
                    .ToList();
            }
        }

        internal decimal GetPaperPnlPctSnapshot()
        {
            lock (_sync)
            {
                RuntimeOpenSlot slot = _openSlots.FirstOrDefault(s => s.Slot?.Paper != null);
                return slot?.Slot?.Paper == null ? 0m : GetPaperPnlPctFor(slot.Slot.Paper, slot.Tab);
            }
        }

        internal decimal GetPaperPnlPctFor(SmartMoneyPaperPosition paper)
        {
            if (paper == null)
            {
                return 0m;
            }

            lock (_sync)
            {
                RuntimeOpenSlot slot = _openSlots.FirstOrDefault(s =>
                    s.Slot?.Paper != null &&
                    string.Equals(s.Slot.Paper.UniqueComment, paper.UniqueComment, StringComparison.OrdinalIgnoreCase));
                return GetPaperPnlPctFor(paper, slot?.Tab);
            }
        }

        private decimal GetPaperPnlPctFor(SmartMoneyPaperPosition paper, BotTabSimple tab)
        {
            if (paper == null)
            {
                return 0m;
            }

            tab ??= ResolveTab(paper.Symbol, paper.ExchangeId);
            if (tab == null)
            {
                return 0m;
            }

            decimal mark = GetMarkPrice(tab, paper.Direction);
            return SmartMoneyPnlLogic.CalculatePnlPct(paper.Direction, paper.EntryPrice, mark);
        }

        internal SmartMoneyPnlReportResult BuildPnlReportSnapshot()
        {
            IReadOnlyList<SmartMoneyPnlOpenDealSnapshot> openDeals = BuildOpenDealSnapshots();
            return SmartMoneyPnlReportCollector.Build(SmartMoneyTradeHistoryStore.ReadAll(), openDeals);
        }

        internal SmartMoneyExecutorStatusSnapshot GetStatusSnapshot()
        {
            DateTime now = DateTime.UtcNow;
            var records = SmartMoneySignalCsvParser.ParseFile(_signalsPath.ValueString);
            HashSet<string> configuredExchanges = GetConfiguredExchangeSet();
            int filtered = records.Count(r =>
                configuredExchanges.Contains(NormalizeExchangeId(r.ExchangeId)));

            lock (_sync)
            {
                RuntimeOpenSlot firstOpen = _openSlots.FirstOrDefault();
                SmartMoneyPaperPosition firstPaper = firstOpen?.Slot?.Paper;
                SmartMoneySignalRecord firstSignal = firstOpen?.Slot?.Signal;
                int maxConfirm = _confirmStates.Values.Count > 0
                    ? _confirmStates.Values.Max(s => s.CycleCount)
                    : 0;
                string topConfirmKey = _confirmStates
                    .OrderByDescending(kv => kv.Value.CycleCount)
                    .Select(kv => kv.Key)
                    .FirstOrDefault() ?? string.Empty;

                return new SmartMoneyExecutorStatusSnapshot
                {
                    Regime = _regime.ValueString,
                    IsPaper = _usePaperTrading.ValueBool,
                    HasOpenPosition = _openSlots.Count > 0 || _pendingRestoreComments.Count > 0,
                    OpenSymbol = firstPaper?.Symbol ?? firstSignal?.Symbol ?? string.Empty,
                    OpenDirection = firstPaper != null
                        ? (firstPaper.Direction == SmartMoneyDirection.Short ? "Short" : "Long")
                        : firstSignal?.Direction ?? string.Empty,
                    ConfirmCycles = maxConfirm,
                    ConfirmRequired = Math.Max(_confirmCycles.ValueInt, 1),
                    ConfirmKey = topConfirmKey,
                    SignalCount = records.Count,
                    FilteredSignalCount = filtered,
                    LastFingerprint = SmartMoneySignalCsvParser.BuildFingerprint(records),
                    ReentryBlockedCount = _reentryBlockedUntilByCoin.Count,
                    EntryInProgress = _refetchInProgress,
                    OpenPositionCount = _openSlots.Count,
                    ExchangeFilter = BuildExchangeFilterLabel()
                };
            }
        }

        internal List<SmartMoneySignalUiRow> GetSignalRowsSnapshot()
        {
            DateTime now = DateTime.UtcNow;
            var records = SmartMoneySignalCsvParser.ParseFile(_signalsPath.ValueString);
            HashSet<string> configuredExchanges = GetConfiguredExchangeSet();
            records = records
                .Where(r => configuredExchanges.Contains(NormalizeExchangeId(r.ExchangeId)))
                .ToList();

            HashSet<string> openPositionKeys;
            Dictionary<string, SmartMoneyConfirmState> confirmCopy;
            lock (_sync)
            {
                openPositionKeys = _openSlots
                    .Select(s => s.Slot?.PositionKey)
                    .Where(k => !string.IsNullOrEmpty(k))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                confirmCopy = _confirmStates.ToDictionary(
                    kv => kv.Key,
                    kv => new SmartMoneyConfirmState
                    {
                        SignalKey = kv.Value.SignalKey,
                        CycleCount = kv.Value.CycleCount,
                        LastSeenUtc = kv.Value.LastSeenUtc
                    },
                    StringComparer.Ordinal);
            }

            int confirmRequired = Math.Max(_confirmCycles.ValueInt, 1);
            SmartMoneyConfirmState aggregateConfirm = confirmCopy.Values
                .OrderByDescending(s => s.CycleCount)
                .FirstOrDefault() ?? new SmartMoneyConfirmState();
            string openSymbol = _openSlots.FirstOrDefault()?.Slot?.Signal?.Symbol ?? string.Empty;

            List<SmartMoneySignalUiRow> rows = SmartMoneySignalsUiLogic.BuildRows(
                records,
                string.Empty,
                _minCompositeScore.ValueDecimal,
                now,
                aggregateConfirm,
                confirmRequired,
                openSymbol);

            foreach (SmartMoneySignalUiRow row in rows)
            {
                SmartMoneySignalRecord record = records.FirstOrDefault(r =>
                    string.Equals(r.Symbol, row.Symbol, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(r.ExchangeId, row.Exchange, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(r.Direction, row.Direction, StringComparison.OrdinalIgnoreCase));
                if (record == null)
                {
                    continue;
                }

                string positionKey = SmartMoneyOpenSlot.BuildPositionKey(record.Symbol, record.ExchangeId);
                if (openPositionKeys.Contains(positionKey))
                {
                    row.Status = "OPEN";
                    continue;
                }

                string signalKey = SmartMoneyConfirmLogic.BuildSignalKey(record);
                if (confirmCopy.TryGetValue(signalKey, out SmartMoneyConfirmState state) &&
                    state.CycleCount > 0 &&
                    state.CycleCount < confirmRequired)
                {
                    row.Status = $"CONFIRM {state.CycleCount}/{confirmRequired}";
                }
                else if (SmartMoneyConfirmLogic.IsReady(state, confirmRequired) &&
                         record.CompositeScore >= _minCompositeScore.ValueDecimal &&
                         !CoinSkipListLogic.IsSkipped(record.Symbol, _skipCoinsCsv.ValueString, _suffixesToStrip.ValueString) &&
                         SmartMoneyEntryValidationLogic.IsSignalFresh(record, now, _maxSignalAgeMin.ValueInt))
                {
                    row.Status = "READY";
                }
            }

            return rows;
        }

        private List<SmartMoneyPnlOpenDealSnapshot> BuildOpenDealSnapshots()
        {
            var snapshots = new List<SmartMoneyPnlOpenDealSnapshot>();
            lock (_sync)
            {
                foreach (RuntimeOpenSlot slot in _openSlots)
                {
                    SmartMoneyPnlOpenDealSnapshot snapshot = BuildOpenDealSnapshot(slot);
                    if (snapshot != null)
                    {
                        snapshots.Add(snapshot);
                    }
                }
            }

            return snapshots;
        }

        private SmartMoneyPnlOpenDealSnapshot BuildOpenDealSnapshot(RuntimeOpenSlot slot)
        {
            if (slot?.Slot == null)
            {
                return null;
            }

            SmartMoneyPaperPosition paper = slot.Slot.Paper;
            if (paper != null)
            {
                decimal mark = slot.Tab != null
                    ? GetMarkPrice(slot.Tab, paper.Direction)
                    : paper.EntryPrice;
                return new SmartMoneyPnlOpenDealSnapshot
                {
                    UniqueComment = paper.UniqueComment,
                    Symbol = paper.Symbol,
                    ExchangeId = paper.ExchangeId,
                    Direction = paper.Direction == SmartMoneyDirection.Short ? "Short" : "Long",
                    OpenTimeUtc = paper.EntryUtc,
                    Volume = paper.Volume,
                    EntryPrice = paper.EntryPrice,
                    MarkPrice = mark,
                    CompositeAtEntry = paper.CompositeScoreAtEntry,
                    IsPaper = true
                };
            }

            if (slot.LivePosition != null &&
                SmartMoneyExitOrderLogic.IsLivePositionStillOpen(
                    slot.LivePosition.State.ToString(),
                    slot.LivePosition.OpenVolume) &&
                slot.Slot.Signal != null)
            {
                SmartMoneyDirection dir = ParseDirection(slot.Slot.Signal.Direction);
                decimal mark = slot.Tab != null
                    ? GetMarkPrice(slot.Tab, dir)
                    : slot.LivePosition.EntryPrice;
                return new SmartMoneyPnlOpenDealSnapshot
                {
                    UniqueComment = slot.Slot.UniqueComment,
                    Symbol = slot.Slot.Signal.Symbol,
                    ExchangeId = slot.Slot.Signal.ExchangeId,
                    Direction = slot.Slot.Signal.Direction,
                    OpenTimeUtc = slot.Slot.EntryUtc,
                    Volume = slot.LivePosition.OpenVolume,
                    EntryPrice = slot.LivePosition.EntryPrice,
                    MarkPrice = mark,
                    CompositeAtEntry = slot.Slot.Signal.CompositeScore,
                    IsPaper = false
                };
            }

            return null;
        }

        private void PollTick()
        {
            if (_isDisposed)
            {
                return;
            }

            if (!Monitor.TryEnter(_pollSync))
            {
                MaybeLogPollOverlapSkip();
                return;
            }

            try
            {
                RunPollTickWork();
            }
            catch (Exception ex)
            {
                SendNewLogMessage($"⚠️ SmartMoney executor: {ex.Message}", LogMessageType.Error);
            }
            finally
            {
                Monitor.Exit(_pollSync);
            }
        }

        private void MaybeLogPollOverlapSkip()
        {
            DateTime now = DateTime.UtcNow;
            if (_lastPollOverlapLogUtc != DateTime.MinValue &&
                (now - _lastPollOverlapLogUtc).TotalMinutes < 1)
            {
                return;
            }

            _lastPollOverlapLogUtc = now;
            SendNewLogMessage("⏭️ SmartMoney executor: poll tick пропущен (overlap)", LogMessageType.System);
        }

        private void RunPollTickWork()
        {
            DateTime now = DateTime.UtcNow;
            int reentryCount = _reentryBlockedUntilByCoin.Count;
            SmartMoneyReentryGuard.Prune(_reentryBlockedUntilByCoin, now);
            if (_reentryBlockedUntilByCoin.Count != reentryCount)
            {
                PersistReentryCooldowns();
            }

            if (!_usePaperTrading.ValueBool)
            {
                TryRestoreUntrackedLivePositions();
            }

            TryRestorePendingOpenPositions();

            List<RuntimeOpenSlot> slotsSnapshot;
            lock (_sync)
            {
                slotsSnapshot = _openSlots.ToList();
            }

            foreach (RuntimeOpenSlot slot in slotsSnapshot)
            {
                TryManageExitForSlot(slot);
            }

            if (_smExitEnabled.ValueBool)
            {
                MaybeQueueSmExitMetricsRefresh(slotsSnapshot, now);
            }

            if (_regime.ValueString == "On" && !IsAtMaxOpenPositions())
            {
                TryEvaluateEntry(now);
            }

            ReportThrottle429Sources(now);
            if (!_usePaperTrading.ValueBool)
            {
                PersistPaperPositions();
            }

            _ui.UpdateAllTables();
        }

        private void ReportThrottle429Sources(DateTime nowUtc)
        {
            if (Throttle429LogReporter.TryBuild(nowUtc, ref _lastThrottle429ReportUtc, out string message))
            {
                SendNewLogMessage(message, LogMessageType.System);
            }
        }

        private void MaybeQueueSmExitMetricsRefresh(IReadOnlyList<RuntimeOpenSlot> slots, DateTime now)
        {
            if (slots == null || slots.Count == 0)
            {
                return;
            }

            int pollSec = Math.Max(30, _smExitPollSec.ValueInt);
            bool queuedAny = false;
            lock (_sync)
            {
                foreach (RuntimeOpenSlot runtimeSlot in slots)
                {
                    SmartMoneyOpenSlot slot = runtimeSlot?.Slot;
                    if (slot == null || string.IsNullOrWhiteSpace(slot.UniqueComment))
                    {
                        continue;
                    }

                    if (slot.LiveSmMetricsReady &&
                        slot.LiveSmMetricsUtc != DateTime.MinValue &&
                        (now - slot.LiveSmMetricsUtc).TotalSeconds < pollSec)
                    {
                        continue;
                    }

                    if (!_smExitMetricsQueued.Add(slot.UniqueComment))
                    {
                        continue;
                    }

                    _smExitMetricsQueue.Enqueue(slot.UniqueComment);
                    queuedAny = true;
                }
            }

            if (queuedAny)
            {
                _ = ProcessSmExitMetricsQueueAsync();
            }
        }

        private async Task ProcessSmExitMetricsQueueAsync()
        {
            if (_smExitMetricsInProgress)
            {
                return;
            }

            _smExitMetricsInProgress = true;
            try
            {
                while (!_isDisposed)
                {
                    string uniqueComment;
                    lock (_sync)
                    {
                        if (_smExitMetricsQueue.Count == 0)
                        {
                            return;
                        }

                        uniqueComment = _smExitMetricsQueue.Dequeue();
                        _smExitMetricsQueued.Remove(uniqueComment);
                    }

                    await RefreshSmExitMetricsAsync(uniqueComment).ConfigureAwait(false);

                    int delayMs = Math.Max(0, _apiRequestDelayMs.ValueInt);
                    if (delayMs > 0 && !_isDisposed)
                    {
                        await Task.Delay(delayMs, _refetchCts?.Token ?? CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // ignored on bot shutdown
            }
            catch (Exception ex)
            {
                if (!_isDisposed)
                {
                    SendNewLogMessage($"⚠️ SmartMoney SM-exit metrics queue: {ex.Message}", LogMessageType.Error);
                }
            }
            finally
            {
                _smExitMetricsInProgress = false;
                bool hasMore;
                lock (_sync)
                {
                    hasMore = _smExitMetricsQueue.Count > 0;
                }

                if (hasMore && !_isDisposed)
                {
                    _ = ProcessSmExitMetricsQueueAsync();
                }
            }
        }

        private async Task RefreshSmExitMetricsAsync(string uniqueComment)
        {
            RuntimeOpenSlot runtimeSlot;
            SmartMoneySignalRecord signal;
            SmartMoneyDirection direction;
            lock (_sync)
            {
                runtimeSlot = _openSlots.FirstOrDefault(s =>
                    string.Equals(s.Slot?.UniqueComment, uniqueComment, StringComparison.OrdinalIgnoreCase));
                signal = runtimeSlot?.Slot?.Signal ?? runtimeSlot?.Slot?.Paper?.EntrySignal;
                if (runtimeSlot?.Slot?.Paper != null)
                {
                    direction = runtimeSlot.Slot.Paper.Direction;
                }
                else
                {
                    direction = ParseDirection(signal?.Direction);
                }
            }

            if (_isDisposed || runtimeSlot?.Slot == null || signal == null)
            {
                return;
            }

            try
            {
                string exchangeId = (signal.ExchangeId ?? string.Empty).Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(exchangeId) || string.IsNullOrWhiteSpace(signal.Symbol))
                {
                    return;
                }

                var options = new FundingRestFetchOptions
                {
                    FetchMarketMetrics = true,
                    ValidateTradableInstruments = false,
                    RequestDelayMs = _apiRequestDelayMs.ValueInt
                };

                FundingRestFetchResult fetchResult;
                using (ExchangeRestThrottle.BeginSource("sm-exit-metrics"))
                {
                    fetchResult = await FundingRestFetcher.FetchAllExchangesAsync(
                        new[] { exchangeId },
                        new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase) { { exchangeId, 0m } },
                        new[] { signal.Symbol },
                        options,
                        _refetchCts?.Token ?? CancellationToken.None).ConfigureAwait(false);
                }

                if (_isDisposed)
                {
                    return;
                }

                FundingMetricsRow liveRow = fetchResult?.Metrics?.FirstOrDefault();
                if (liveRow == null)
                {
                    return;
                }

                SmartMoneyLsRatioNormalizer.NormalizeRow(liveRow);
                SmartMoneyLiveExitSnapshot snapshot = SmartMoneySmExitLogic.BuildSnapshot(
                    direction,
                    liveRow.LsRatioTop,
                    liveRow.LsRatioAccounts,
                    liveRow.FundingRate,
                    liveRow.OiChange24hPct ?? 0m);

                if (!snapshot.Ready)
                {
                    return;
                }

                lock (_sync)
                {
                    RuntimeOpenSlot current = _openSlots.FirstOrDefault(s =>
                        string.Equals(s.Slot?.UniqueComment, uniqueComment, StringComparison.OrdinalIgnoreCase));
                    if (current?.Slot == null)
                    {
                        return;
                    }

                    current.Slot.LiveSmMetricsReady = true;
                    current.Slot.LiveSmMetricsUtc = DateTime.UtcNow;
                    current.Slot.LiveLsRatioTop = snapshot.LsRatioTop;
                    current.Slot.LiveLsRatioAccounts = snapshot.LsRatioAccounts;
                    current.Slot.LiveDivScore = snapshot.DivScore;
                    current.Slot.LiveCompositeScore = snapshot.CompositeScore;
                    current.Slot.LiveOiChange24hPct = snapshot.OiChange24hPct;
                }
            }
            catch (OperationCanceledException)
            {
                // ignored
            }
            catch (Exception ex)
            {
                if (!_isDisposed)
                {
                    SendNewLogMessage(
                        $"⚠️ SmartMoney SM-exit L/S fetch {signal.Symbol}@{signal.ExchangeId}: {ex.Message}",
                        LogMessageType.Error);
                }
            }
        }

        private bool IsAtMaxOpenPositions()
        {
            int maxOpen = _maxOpenPositions.ValueInt;
            if (maxOpen <= 0)
            {
                return false;
            }

            lock (_sync)
            {
                return _openSlots.Count + _pendingRestoreComments.Count >= maxOpen;
            }
        }

        private int GetRemainingOpenSlots()
        {
            int maxOpen = _maxOpenPositions.ValueInt;
            if (maxOpen <= 0)
            {
                return int.MaxValue;
            }

            lock (_sync)
            {
                int occupied = _openSlots.Count + _pendingRestoreComments.Count;
                return Math.Max(0, maxOpen - occupied);
            }
        }

        private void TryEvaluateEntry(DateTime now)
        {
            if (_refetchInProgress)
            {
                return;
            }

            int remainingSlots = GetRemainingOpenSlots();
            if (remainingSlots <= 0)
            {
                return;
            }

            var records = SmartMoneySignalCsvParser.ParseFile(_signalsPath.ValueString);
            string fingerprint = SmartMoneySignalCsvParser.BuildFingerprint(records);
            if (!string.IsNullOrEmpty(fingerprint) && fingerprint != _lastLoggedFingerprint)
            {
                _lastLoggedFingerprint = fingerprint;
                SendNewLogMessage($"📥 SmartMoney CSV: {records.Count} сигналов", LogMessageType.System);
            }

            HashSet<string> configuredExchanges = GetConfiguredExchangeSet();
            bool skipTradFi = TradFiSkipParamLogic.IsSkipOn(_skipTradFiPerps.ValueString);
            var eligible = records
                .Where(r =>
                    r.ValidUntilUtc.ToUniversalTime() > now &&
                    configuredExchanges.Contains(NormalizeExchangeId(r.ExchangeId)) &&
                    r.CompositeScore >= _minCompositeScore.ValueDecimal &&
                    !CoinSkipListLogic.IsSkipped(r.Symbol, _skipCoinsCsv.ValueString, _suffixesToStrip.ValueString) &&
                    (!skipTradFi || !IsTradFiSignal(r)))
                .ToList();

            UpdateConfirmStates(eligible, now);

            int confirmRequired = Math.Max(_confirmCycles.ValueInt, 1);
            HashSet<string> openPositionKeys = GetOpenPositionKeys();
            var candidates = new List<SmartMoneyOpenCandidate>();

            foreach (SmartMoneySignalRecord signal in eligible)
            {
                if (!SmartMoneyEntryValidationLogic.IsSignalFresh(signal, now, _maxSignalAgeMin.ValueInt))
                {
                    continue;
                }

                if (SmartMoneyReentryGuard.IsBlocked(
                        _reentryBlockedUntilByCoin,
                        signal.Symbol,
                        signal.ExchangeId,
                        now,
                        out string reentryReason))
                {
                    continue;
                }

                if (SmartMoneyOpenEntryGuard.CoinAlreadyHasOpenPosition(
                        signal.Symbol,
                        GetOpenBaseCoins(),
                        _suffixesToStrip.ValueString))
                {
                    continue;
                }

                string signalKey = SmartMoneyConfirmLogic.BuildSignalKey(signal);
                SmartMoneyConfirmState confirmState;
                lock (_sync)
                {
                    _confirmStates.TryGetValue(signalKey, out confirmState);
                }

                if (!SmartMoneyConfirmLogic.IsReady(confirmState, confirmRequired))
                {
                    if (confirmState != null && confirmState.CycleCount > 0)
                    {
                        LogConfirmProgress(signalKey, confirmState.CycleCount, confirmRequired);
                    }

                    continue;
                }

                LogConfirmReady(signalKey, confirmState.CycleCount, confirmRequired);

                string positionKey = SmartMoneyOpenSlot.BuildPositionKey(signal.Symbol, signal.ExchangeId);
                if (openPositionKeys.Contains(positionKey))
                {
                    continue;
                }

                int exchangeIndex = ResolveExchangeIndex(signal.ExchangeId);
                if (exchangeIndex < 0)
                {
                    continue;
                }

                BotTabSimple tab = ResolveTab(signal.Symbol, signal.ExchangeId);
                if (tab == null)
                {
                    TryLogMissingTab(signal.Symbol, signal.ExchangeId);
                    continue;
                }

                if (!IsTabReadyForEntry(tab))
                {
                    continue;
                }

                decimal volume = ResolveVolume(tab);
                if (volume <= 0m)
                {
                    continue;
                }

                SmartMoneyDirection direction = ParseDirection(signal.Direction);
                SmartMoneyOpenCandidate candidate = BuildOpenCandidate(signal, exchangeIndex, tab, direction, volume);
                if (candidate != null)
                {
                    candidates.Add(candidate);
                }
            }

            if (candidates.Count == 0)
            {
                return;
            }

            string priorityMode = _priorityMode.ValueString;
            int maxScore = CarryTradeOpenPriorityEvaluator.ParseMaxScoreThreshold(_maxOpenPriorityScore.ValueString);
            bool oneCoinPerExchange = string.Equals(
                _perExchangeCoinMode.ValueString,
                CarryTradeCoinLimitModes.OneCoinOnly,
                StringComparison.Ordinal);
            bool oneCoinGlobal = string.Equals(
                _globalCoinMode.ValueString,
                CarryTradeCoinLimitModes.OneCoinOnly,
                StringComparison.Ordinal);

            List<SmartMoneyOpenCandidate> selected = SmartMoneyOpenSelection.SelectToOpen(
                candidates,
                priorityMode,
                maxScore,
                oneCoinPerExchange,
                oneCoinGlobal,
                remainingSlots,
                openPositionKeys);

            if (selected.Count == 0)
            {
                return;
            }

            if (_refetchLsBeforeEntry.ValueBool)
            {
                EnqueueRefetchBatch(selected);
                return;
            }

            OpenCandidateBatch(selected, now);
        }

        private SmartMoneyOpenCandidate BuildOpenCandidate(
            SmartMoneySignalRecord signal,
            int exchangeIndex,
            BotTabSimple tab,
            SmartMoneyDirection direction,
            decimal volume)
        {
            bool hasLiquidity = SmartMoneyOpenPriorityEvaluator.HasSingleLegLiquidity(
                direction,
                tab.PriceBestAsk,
                tab.PriceBestBid,
                _slippagePct.ValueDecimal,
                volume,
                ToAskLevels(tab.MarketDepth),
                ToBidLevels(tab.MarketDepth));

            if (!hasLiquidity)
            {
                return null;
            }

            CarryTradeOpenPriorityResult priority = SmartMoneyOpenPriorityEvaluator.Evaluate(
                _priorityMode.ValueString,
                signal,
                _minCompositeScore.ValueDecimal,
                direction,
                tab.PriceBestAsk,
                tab.PriceBestBid,
                hasLiquidity);

            return new SmartMoneyOpenCandidate
            {
                Signal = signal,
                ExchangeIndex = exchangeIndex,
                CompositeScore = signal.CompositeScore,
                BaseCoin = CoinNameNormalizer.GetBaseCoinFromSignalSymbol(
                    signal.Symbol,
                    _suffixesToStrip.ValueString),
                Priority = priority
            };
        }

        private void UpdateConfirmStates(IReadOnlyList<SmartMoneySignalRecord> eligible, DateTime now)
        {
            var seenKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (SmartMoneySignalRecord signal in eligible)
            {
                if (!SmartMoneyEntryValidationLogic.IsSignalFresh(signal, now, _maxSignalAgeMin.ValueInt))
                {
                    continue;
                }

                string signalKey = SmartMoneyConfirmLogic.BuildSignalKey(signal);
                seenKeys.Add(signalKey);

                lock (_sync)
                {
                    if (!_confirmStates.TryGetValue(signalKey, out SmartMoneyConfirmState state))
                    {
                        state = new SmartMoneyConfirmState();
                        _confirmStates[signalKey] = state;
                    }

                    SmartMoneyConfirmLogic.RegisterCycle(state, signalKey, now);
                }
            }

            lock (_sync)
            {
                foreach (string key in _confirmStates.Keys.ToList())
                {
                    if (!seenKeys.Contains(key))
                    {
                        _confirmStates.Remove(key);
                        _lastConfirmLogKeys.Remove(key);
                        _lastConfirmReadyLogKeys.Remove(key);
                    }
                }

                foreach (string key in _lastAtrRegimeLogKeys.Keys.ToList())
                {
                    if (!seenKeys.Contains(key))
                    {
                        _lastAtrRegimeLogKeys.Remove(key);
                    }
                }
            }
        }

        private HashSet<string> GetOpenPositionKeys()
        {
            lock (_sync)
            {
                return _openSlots
                    .Select(s => s.Slot?.PositionKey)
                    .Where(k => !string.IsNullOrEmpty(k))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
            }
        }

        private void EnqueueRefetchBatch(IReadOnlyList<SmartMoneyOpenCandidate> batch)
        {
            lock (_sync)
            {
                foreach (SmartMoneyOpenCandidate candidate in batch)
                {
                    _refetchQueue.Enqueue(candidate);
                }
            }

            if (!_refetchInProgress)
            {
                _ = ProcessRefetchQueueAsync();
            }
        }

        private async Task ProcessRefetchQueueAsync()
        {
            if (_refetchInProgress)
            {
                return;
            }

            _refetchInProgress = true;
            try
            {
                while (!_isDisposed)
                {
                    if (IsAtMaxOpenPositions())
                    {
                        return;
                    }

                    SmartMoneyOpenCandidate candidate;
                    lock (_sync)
                    {
                        if (_refetchQueue.Count == 0)
                        {
                            return;
                        }

                        candidate = _refetchQueue.Dequeue();
                    }

                    await RunRefetchAndOpenAsync(candidate).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // ignored on bot shutdown
            }
            catch (Exception ex)
            {
                if (!_isDisposed)
                {
                    SendNewLogMessage($"⚠️ SmartMoney refetch queue: {ex.Message}", LogMessageType.Error);
                }
            }
            finally
            {
                _refetchInProgress = false;
                bool hasMore;
                lock (_sync)
                {
                    hasMore = _refetchQueue.Count > 0;
                }

                if (hasMore && !_isDisposed)
                {
                    _ = ProcessRefetchQueueAsync();
                }
            }
        }

        private void OpenCandidateBatch(IReadOnlyList<SmartMoneyOpenCandidate> batch, DateTime now)
        {
            foreach (SmartMoneyOpenCandidate candidate in batch)
            {
                if (IsAtMaxOpenPositions())
                {
                    break;
                }

                TryOpenWithSignal(candidate.Signal, now);
            }
        }

        private void LogConfirmProgress(string signalKey, int cycles, int required)
        {
            DateTime nowUtc = DateTime.UtcNow;
            lock (_sync)
            {
                if (!SmartMoneyConfirmLogThrottle.ShouldEmit(
                        _lastConfirmProgressLogUtc,
                        nowUtc,
                        SmartMoneyConfirmLogThrottle.DefaultIntervalSeconds))
                {
                    return;
                }

                string logKey = $"{signalKey}:{cycles}";
                if (_lastConfirmLogKeys.TryGetValue(signalKey, out string prev) &&
                    string.Equals(prev, logKey, StringComparison.Ordinal))
                {
                    return;
                }

                _lastConfirmLogKeys[signalKey] = logKey;
                _lastConfirmProgressLogUtc = nowUtc;
            }

            SendNewLogMessage($"⏳ SmartMoney confirm {cycles}/{required}", LogMessageType.System);
            NotifySmartMoneyTelegram(
                SmartMoneyTelegramEventKind.ConfirmProgress,
                SmartMoneyTelegramMessages.FormatConfirmProgress(cycles, required));
        }

        private void LogConfirmReady(string signalKey, int cycles, int required)
        {
            DateTime nowUtc = DateTime.UtcNow;
            lock (_sync)
            {
                if (!SmartMoneyConfirmLogThrottle.ShouldEmit(
                        _lastConfirmProgressLogUtc,
                        nowUtc,
                        SmartMoneyConfirmLogThrottle.DefaultIntervalSeconds))
                {
                    return;
                }

                string logKey = $"{signalKey}:ready:{cycles}/{required}";
                if (_lastConfirmReadyLogKeys.TryGetValue(signalKey, out string prev) &&
                    string.Equals(prev, logKey, StringComparison.Ordinal))
                {
                    return;
                }

                _lastConfirmReadyLogKeys[signalKey] = logKey;
                _lastConfirmProgressLogUtc = nowUtc;
            }

            SendNewLogMessage($"⏳ SmartMoney confirm {cycles}/{required}", LogMessageType.System);
            NotifySmartMoneyTelegram(
                SmartMoneyTelegramEventKind.ConfirmProgress,
                SmartMoneyTelegramMessages.FormatConfirmProgress(cycles, required));
        }

        private async Task RunRefetchAndOpenAsync(SmartMoneyOpenCandidate candidate)
        {
            SmartMoneySignalRecord csvSignal = candidate?.Signal;
            try
            {
                if (_isDisposed || csvSignal == null)
                {
                    return;
                }

                if (IsAtMaxOpenPositions())
                {
                    return;
                }

                string exchangeId = csvSignal.ExchangeId.Trim().ToLowerInvariant();
                var options = new FundingRestFetchOptions
                {
                    FetchMarketMetrics = true,
                    ValidateTradableInstruments = true,
                    RequestDelayMs = _apiRequestDelayMs.ValueInt
                };

                // Общий каталог процесса (сканеры уже прогрели SharedTradableInstrumentsRegistry) —
                // без snapshot ValidateTradableInstruments=true тянет exchangeInfo на каждый refetch.
                IReadOnlyDictionary<string, HashSet<string>> tradableSnapshot =
                    SharedTradableInstrumentsRegistry.Global.Snapshot();

                FundingRestFetchResult fetchResult;
                using (ExchangeRestThrottle.BeginSource("sm-entry-refetch"))
                {
                    fetchResult = await FundingRestFetcher.FetchAllExchangesAsync(
                        new[] { exchangeId },
                        new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase) { { exchangeId, 0m } },
                        new[] { csvSignal.Symbol },
                        options,
                        _refetchCts?.Token ?? CancellationToken.None,
                        tradableSnapshot).ConfigureAwait(false);
                }

                if (_isDisposed)
                {
                    return;
                }

                FundingMetricsRow liveRow = fetchResult.Metrics.FirstOrDefault();
                if (liveRow != null)
                {
                    SmartMoneyLsRatioNormalizer.NormalizeRow(liveRow);
                }

                SmartMoneyEntryValidationResult validation = SmartMoneyEntryValidationLogic.ValidateLiveEntry(
                    csvSignal,
                    liveRow,
                    SmartMoneyVenueConfigResolver.ForLiveEntry(csvSignal.ExchangeId),
                    _minCompositeScore.ValueDecimal,
                    DateTime.UtcNow,
                    _maxSignalAgeMin.ValueInt);

                if (!validation.IsValid)
                {
                    SendNewLogMessage($"⛔ SmartMoney entry blocked: {validation.BlockReason}", LogMessageType.System);
                    NotifySmartMoneyTelegram(
                        SmartMoneyTelegramEventKind.EntryBlocked,
                        SmartMoneyTelegramMessages.FormatEntryBlocked(csvSignal.Symbol, validation.BlockReason));
                    ResetConfirmForSignal(csvSignal);
                    return;
                }

                TryOpenWithSignal(validation.LiveSignal ?? csvSignal, DateTime.UtcNow);
            }
            catch (OperationCanceledException)
            {
                // ignored on bot shutdown
            }
            catch (Exception ex)
            {
                if (!_isDisposed)
                {
                    SendNewLogMessage($"⚠️ SmartMoney L/S re-fetch: {ex.Message}", LogMessageType.Error);
                }
            }
        }

        private void ResetConfirmForSignal(SmartMoneySignalRecord signal)
        {
            if (signal == null)
            {
                return;
            }

            string signalKey = SmartMoneyConfirmLogic.BuildSignalKey(signal);
            lock (_sync)
            {
                if (_confirmStates.TryGetValue(signalKey, out SmartMoneyConfirmState state))
                {
                    SmartMoneyConfirmLogic.Reset(state);
                }

                _lastConfirmLogKeys.Remove(signalKey);
                _lastConfirmReadyLogKeys.Remove(signalKey);
                _lastAtrRegimeLogKeys.Remove(signalKey);
            }
        }

        private void TryOpenWithSignal(SmartMoneySignalRecord signal, DateTime now)
        {
            if (signal == null || IsAtMaxOpenPositions())
            {
                return;
            }

            string positionKey = SmartMoneyOpenSlot.BuildPositionKey(signal.Symbol, signal.ExchangeId);
            if (GetOpenPositionKeys().Contains(positionKey))
            {
                return;
            }

            BotTabSimple tab = ResolveTab(signal.Symbol, signal.ExchangeId);
            if (tab == null)
            {
                TryLogMissingTab(signal.Symbol, signal.ExchangeId);
                return;
            }

            if (!IsTabReadyForEntry(tab))
            {
                return;
            }

            if (TryBlockAtrEntryRegime(tab, signal))
            {
                return;
            }

            if (!TryPassTradFiEntryGates(signal, tab, now, out string tradFiBlockReason))
            {
                SendNewLogMessage(
                    $"⛔ SmartMoney TradFi entry blocked: {signal.Symbol} @ {signal.ExchangeId} — {tradFiBlockReason}",
                    LogMessageType.System);
                return;
            }

            decimal volume = ResolveVolume(tab);
            if (volume <= 0m)
            {
                return;
            }

            SmartMoneyDirection direction = ParseDirection(signal.Direction);
            if (!HasRequiredLiquidity(tab, direction, volume))
            {
                SendNewLogMessage(
                    $"⛔ SmartMoney entry blocked: {signal.Symbol} @ {signal.ExchangeId} — insufficient order book depth",
                    LogMessageType.System);
                return;
            }

            if (SmartMoneyOpenEntryGuard.CoinAlreadyHasOpenPosition(
                    signal.Symbol,
                    GetOpenBaseCoins(),
                    _suffixesToStrip.ValueString))
            {
                SendNewLogMessage(
                    $"⛔ SmartMoney entry blocked: {signal.Symbol} — coin already has open leg",
                    LogMessageType.System);
                return;
            }

            if (TryCheckLiveExposureBlocked(tab, out string exposureReason))
            {
                SendNewLogMessage(
                    $"⛔ SmartMoney entry blocked: {signal.Symbol} — {exposureReason}",
                    LogMessageType.System);
                return;
            }

            decimal entryPrice = GetEntryPrice(tab, direction, _slippagePct.ValueDecimal);
            if (entryPrice <= 0m)
            {
                return;
            }

            if (_usePaperTrading.ValueBool)
            {
                OpenPaperPosition(signal, tab, direction, entryPrice, volume, now);
                return;
            }

            string comment = SmartMoneyUniqueComment.Build(signal.Symbol, now);
            Side side = direction == SmartMoneyDirection.Short ? Side.Sell : Side.Buy;
            Position pos = side == Side.Buy
                ? tab.BuyAtLimit(volume, entryPrice, comment)
                : tab.SellAtLimit(volume, entryPrice, comment);
            if (pos == null)
            {
                return;
            }

            int exchangeIndex = ResolveExchangeIndex(signal.ExchangeId);
            var runtimeSlot = new RuntimeOpenSlot
            {
                Tab = tab,
                LivePosition = pos,
                Slot = new SmartMoneyOpenSlot
                {
                    UniqueComment = comment,
                    Signal = signal,
                    ExchangeIndex = exchangeIndex,
                    EntryUtc = now,
                    PeakPnlPct = 0m,
                    InitialVolume = volume,
                    OpenInProgressUtc = pos.State == PositionStateType.Open
                        ? SmartMoneyOpeningInProgressLogic.Confirm()
                        : SmartMoneyOpeningInProgressLogic.MarkStarted(now)
                }
            };

            lock (_sync)
            {
                _openSlots.Add(runtimeSlot);
            }

            ResetConfirmForSignal(signal);

            SendNewLogMessage(
                $"⚡ SmartMoney EXECUTE {signal.Symbol} {signal.Direction} score={signal.CompositeScore:F2} div={signal.DivScore:F2}",
                LogMessageType.User);
            NotifySmartMoneyTelegram(
                SmartMoneyTelegramEventKind.LiveOpen,
                SmartMoneyTelegramMessages.FormatLiveOpened(
                    signal.Symbol,
                    signal.ExchangeId,
                    signal.Direction,
                    signal.CompositeScore,
                    signal.DivScore));
            PersistPaperPositions();
        }

        private void OpenPaperPosition(
            SmartMoneySignalRecord signal,
            BotTabSimple tab,
            SmartMoneyDirection direction,
            decimal entryPrice,
            decimal volume,
            DateTime now)
        {
            string comment = SmartMoneyUniqueComment.Build(signal.Symbol, now);
            var paper = new SmartMoneyPaperPosition
            {
                UniqueComment = comment,
                Symbol = signal.Symbol,
                ExchangeId = signal.ExchangeId,
                Direction = direction,
                EntryPrice = entryPrice,
                Volume = volume,
                InitialVolume = volume,
                EntryUtc = now,
                EntrySignal = signal,
                CompositeScoreAtEntry = signal.CompositeScore,
                DivScoreAtEntry = signal.DivScore
            };

            int exchangeIndex = ResolveExchangeIndex(signal.ExchangeId);
            var runtimeSlot = new RuntimeOpenSlot
            {
                Tab = tab,
                Slot = new SmartMoneyOpenSlot
                {
                    UniqueComment = comment,
                    Signal = signal,
                    Paper = paper,
                    ExchangeIndex = exchangeIndex,
                    EntryUtc = now,
                    PeakPnlPct = 0m,
                    InitialVolume = volume
                }
            };

            lock (_sync)
            {
                _openSlots.Add(runtimeSlot);
                _pendingRestoreComments.Remove(comment);
            }

            ResetConfirmForSignal(signal);
            PersistPaperPositions();

            string sideLabel = direction == SmartMoneyDirection.Short ? "SHORT" : "LONG";
            SendNewLogMessage(
                $"[PAPER] {sideLabel} {signal.Symbol} @ {signal.ExchangeId} score={signal.CompositeScore:F2} div={signal.DivScore:F2}",
                LogMessageType.Trade);
            NotifySmartMoneyTelegram(
                SmartMoneyTelegramEventKind.PaperOpen,
                SmartMoneyTelegramMessages.FormatPaperOpened(
                    signal.Symbol,
                    signal.ExchangeId,
                    sideLabel,
                    signal.CompositeScore,
                    signal.DivScore));
        }

        private void TryMonitorLiveOpening(RuntimeOpenSlot runtimeSlot, Position livePosition)
        {
            if (runtimeSlot?.Slot == null || livePosition == null || _usePaperTrading.ValueBool)
            {
                return;
            }

            DateTime now = DateTime.UtcNow;
            SmartMoneySignalRecord signal = runtimeSlot.Slot.Signal;
            string uniqueComment = runtimeSlot.Slot.UniqueComment;

            if (livePosition.State == PositionStateType.OpeningFail)
            {
                if (HasExchangeResidual(runtimeSlot.Tab, livePosition))
                {
                    runtimeSlot.Slot.OpenInProgressUtc = SmartMoneyOpeningInProgressLogic.Confirm();
                    SendNewLogMessage(
                        $"⚠️ SmartMoney opening-fail but residual — keep slot: {signal?.Symbol} @ {signal?.ExchangeId}",
                        LogMessageType.Error);
                    PersistPaperPositions();
                    return;
                }

                SendNewLogMessage(
                    $"↩️ SmartMoney opening fail: {signal?.Symbol} @ {signal?.ExchangeId}",
                    LogMessageType.System);
                TryClearLiveOpenState(runtimeSlot.Tab, livePosition, uniqueComment, signal?.Symbol, signal?.ExchangeId);
                return;
            }

            if (livePosition.State == PositionStateType.Open)
            {
                runtimeSlot.Slot.OpenInProgressUtc = SmartMoneyOpeningInProgressLogic.Confirm();
                return;
            }

            if (!SmartMoneyOpeningInProgressLogic.IsTimedOut(runtimeSlot.Slot.OpenInProgressUtc, now))
            {
                return;
            }

            TryRollbackLiveOpening(runtimeSlot, livePosition);
        }

        private void TryRollbackLiveOpening(RuntimeOpenSlot runtimeSlot, Position livePosition)
        {
            if (runtimeSlot?.Slot == null)
            {
                return;
            }

            SmartMoneySignalRecord signal = runtimeSlot.Slot.Signal;
            BotTabSimple tab = runtimeSlot.Tab ?? ResolveTab(signal?.Symbol, signal?.ExchangeId);
            string uniqueComment = runtimeSlot.Slot.UniqueComment;
            string symbol = signal?.Symbol ?? string.Empty;
            string exchangeId = signal?.ExchangeId ?? string.Empty;

            if (tab != null && livePosition != null && livePosition.OpenVolume > 0m)
            {
                SmartMoneyDirection direction = ParseDirection(signal?.Direction);
                decimal mark = GetMarkPrice(tab, direction);
                if (mark <= 0m)
                {
                    mark = livePosition.EntryPrice;
                }

                runtimeSlot.Tab = tab;
                BeginLiveLimitClose(
                    runtimeSlot,
                    livePosition,
                    direction,
                    mark,
                    "opening timeout");
                SendNewLogMessage(
                    $"↩️ SmartMoney opening timeout ({SmartMoneyOpeningInProgressLogic.OpeningTimeout.TotalSeconds:F0}s): {symbol} @ {exchangeId} — limit chase",
                    LogMessageType.System);
                return;
            }

            SendNewLogMessage(
                $"↩️ SmartMoney opening timeout ({SmartMoneyOpeningInProgressLogic.OpeningTimeout.TotalSeconds:F0}s): {symbol} @ {exchangeId}",
                LogMessageType.System);
            TryClearLiveOpenState(tab, livePosition, uniqueComment, symbol, exchangeId);
        }

        private void TryManageExitForSlot(RuntimeOpenSlot runtimeSlot)
        {
            if (runtimeSlot?.Slot == null)
            {
                return;
            }

            SmartMoneyPaperPosition paper = runtimeSlot.Slot.Paper;
            Position livePosition = runtimeSlot.LivePosition;
            SmartMoneySignalRecord signal = runtimeSlot.Slot.Signal;
            BotTabSimple tab = runtimeSlot.Tab;
            SmartMoneyDirection direction = paper?.Direction ?? ParseDirection(signal?.Direction);
            decimal entryPrice = paper?.EntryPrice ?? livePosition?.EntryPrice ?? 0m;
            decimal volume = paper?.Volume ?? livePosition?.OpenVolume ?? 0m;
            DateTime entryUtc = paper?.EntryUtc ?? runtimeSlot.Slot.EntryUtc;
            string uniqueComment = runtimeSlot.Slot.UniqueComment;

            if (paper == null)
            {
                tab ??= ResolveTab(signal?.Symbol, signal?.ExchangeId);
                if (livePosition == null)
                {
                    TryClearLiveOpenState(tab, null, uniqueComment, signal?.Symbol, signal?.ExchangeId);
                    return;
                }

                if (SmartMoneyOpeningInProgressLogic.ShouldMonitorOpeningState(livePosition.State.ToString()))
                {
                    TryMonitorLiveOpening(runtimeSlot, livePosition);
                    return;
                }

                if (!SmartMoneyExitOrderLogic.IsLivePositionStillOpen(
                        livePosition.State.ToString(),
                        livePosition.OpenVolume))
                {
                    if (TryClearLiveOpenState(tab, livePosition, uniqueComment, signal?.Symbol, signal?.ExchangeId))
                    {
                        return;
                    }
                }

                runtimeSlot.Slot.OpenInProgressUtc = SmartMoneyOpeningInProgressLogic.Confirm();
            }

            tab ??= ResolveTab(signal?.Symbol, signal?.ExchangeId);
            if (tab == null)
            {
                return;
            }

            runtimeSlot.Tab = tab;

            // TradFi halt: пустой стакан/offline → таймер → force-close (до обычного exit evaluate).
            if (TryTradFiHaltForceClose(runtimeSlot, tab, paper, livePosition, signal, direction, uniqueComment))
            {
                return;
            }

            decimal mark = GetMarkPrice(tab, direction);
            if (entryPrice <= 0m || mark <= 0m)
            {
                return;
            }

            decimal pnlPct = SmartMoneyPnlLogic.CalculatePnlPct(direction, entryPrice, mark);
            RecordMarkSample(runtimeSlot.Slot, mark);
            lock (_sync)
            {
                runtimeSlot.Slot.PeakPnlPct = SmartMoneyTrailingStopLogic.UpdatePeakPnl(runtimeSlot.Slot.PeakPnlPct, pnlPct);
            }

            if (paper != null && _usePaperTrading.ValueBool)
            {
                PersistPaperPositions();
            }

            if (paper == null &&
                SmartMoneyExitOrderLogic.IsCloseInProgress(runtimeSlot.Slot.CloseInProgressUtc))
            {
                ContinueLiveLimitClose(runtimeSlot, livePosition, forceMarket: false);
                return;
            }

            if (paper == null &&
                SmartMoneyExitOrderLogic.IsCloseInProgress(runtimeSlot.Slot.Tp1CloseInProgressUtc))
            {
                ContinueLiveTp1PartialClose(runtimeSlot, livePosition);
                return;
            }

            bool onlyClose = _regime.ValueString == "OnlyClose";
            decimal? liveFunding = null;
            if (_fundingFlipExit.ValueBool && tab.Funding != null)
            {
                liveFunding = tab.Funding.CurrentValue;
            }

            bool tp1Done = paper?.Tp1Done ?? runtimeSlot.Slot.Tp1Done;
            SmartMoneyDynamicStopResult dyn = ResolveDynamicStop(runtimeSlot, tab, direction, entryPrice, mark);
            DateTime prevChopClock = runtimeSlot.Slot.ChopClockUtc;
            DateTime armedChopClock = SmartMoneyChopExitLogic.ResolveClockUtc(
                prevChopClock,
                dyn.Thesis,
                DateTime.UtcNow);
            if (armedChopClock != prevChopClock)
            {
                lock (_sync)
                {
                    runtimeSlot.Slot.ChopClockUtc = armedChopClock;
                    if (paper != null)
                    {
                        paper.ChopClockUtc = armedChopClock;
                    }
                }

                if (paper != null && _usePaperTrading.ValueBool)
                {
                    PersistPaperPositions();
                }
            }

            decimal chopRange = 0m;
            if (_chopExitEnabled.ValueBool &&
                runtimeSlot.Slot.MarkSamples != null &&
                runtimeSlot.Slot.MarkSamples.TryGetRangePct(
                    entryPrice,
                    DateTime.UtcNow,
                    TimeSpan.FromMinutes(Math.Max(5, _chopMinutes.ValueInt)),
                    12,
                    out decimal rangePct))
            {
                chopRange = rangePct;
            }

            decimal beFloor = 0m;
            if (_beBufferEnabled.ValueBool && tp1Done)
            {
                beFloor = SmartMoneyBreakevenLogic.ResolveFloorPct(
                    _beFeePct.ValueDecimal,
                    _beBufferPct.ValueDecimal);
            }

            var exitOptions = new SmartMoneyExitOptions
            {
                StopLossPct = dyn.StopPct,
                TakeProfitPct = dyn.TakeProfitPct,
                MaxHoldHours = _maxHoldHours.ValueInt,
                OnlyClose = onlyClose,
                TrailingStopPct = _trailingStopPct.ValueDecimal,
                FundingFlipExitEnabled = _fundingFlipExit.ValueBool,
                PeakPnlPct = runtimeSlot.Slot.PeakPnlPct,
                LiveFundingRate = liveFunding,
                Tp1VolumePct = _tp1VolumePct.ValueDecimal,
                Tp1TriggerPct = dyn.Tp1TriggerPct,
                Tp2TrailingPct = dyn.Tp2TrailPct,
                Tp1Done = tp1Done,
                SmExitEnabled = _smExitEnabled.ValueBool,
                LiveSmMetricsReady = runtimeSlot.Slot.LiveSmMetricsReady,
                LiveLsRatioTop = runtimeSlot.Slot.LiveLsRatioTop,
                LiveLsRatioAccounts = runtimeSlot.Slot.LiveLsRatioAccounts,
                LiveCompositeScore = runtimeSlot.Slot.LiveCompositeScore,
                SmExitDivFactor = _smExitDivFactor.ValueDecimal,
                SmExitMinDivScore = 0.18m,
                SmExitMinComposite = _smExitMinComposite.ValueDecimal,
                BreakevenFloorPct = beFloor,
                ChopMinutes = _chopExitEnabled.ValueBool ? _chopMinutes.ValueInt : 0,
                ChopRangeFrac = _chopRangeFrac.ValueDecimal,
                ChopMinRangePct = _chopMinRangePct.ValueDecimal,
                ChopClockUtc = runtimeSlot.Slot.ChopClockUtc,
                ChopRangePct = chopRange,
                VolBasePct = dyn.VolBasePct > 0m ? dyn.VolBasePct : dyn.StopPct,
                ThesisState = dyn.Thesis
            };

            SmartMoneyExitDecision decision = SmartMoneyExitLogic.Evaluate(
                direction,
                pnlPct,
                entryUtc,
                DateTime.UtcNow,
                exitOptions,
                signal);

            if (decision == null || decision.Kind == SmartMoneyExitKind.None)
            {
                return;
            }

            if (decision.Kind == SmartMoneyExitKind.PartialTp1)
            {
                decimal openVolume = paper?.Volume ?? livePosition?.OpenVolume ?? 0m;
                decimal initialVolume = paper != null
                    ? (paper.InitialVolume > 0m ? paper.InitialVolume : paper.Volume)
                    : (runtimeSlot.Slot.InitialVolume > 0m
                        ? runtimeSlot.Slot.InitialVolume
                        : openVolume);
                decimal volumeStep = tab.Security?.VolumeStep ?? 0m;
                int decimalsVolume = tab.Security?.DecimalsVolume ?? 0;
                decimal closeVolume = SmartMoneyStagedExitLogic.ResolveTp1CloseVolume(
                    openVolume,
                    initialVolume,
                    decision.Tp1VolumePct,
                    volumeStep,
                    decimalsVolume);
                if (closeVolume <= 0m)
                {
                    return;
                }

                if (closeVolume >= openVolume)
                {
                    // Нельзя оставить остаток — полный выход.
                    if (paper != null)
                    {
                        ClosePaperPosition(tab, paper, mark, decision.Reason);
                        return;
                    }

                    BeginLiveLimitClose(runtimeSlot, livePosition, direction, mark, decision.Reason);
                    return;
                }

                if (paper != null)
                {
                    ExecutePaperTp1(tab, runtimeSlot, paper, mark, closeVolume, decision.Reason);
                    return;
                }

                BeginLiveTp1PartialClose(runtimeSlot, livePosition, direction, mark, closeVolume, decision.Reason);
                return;
            }

            if (paper != null)
            {
                ClosePaperPosition(tab, paper, mark, decision.Reason);
                return;
            }

            BeginLiveLimitClose(runtimeSlot, livePosition, direction, mark, decision.Reason);
        }

        private void ExecutePaperTp1(
            BotTabSimple tab,
            RuntimeOpenSlot runtimeSlot,
            SmartMoneyPaperPosition paper,
            decimal exitPrice,
            decimal closeVolume,
            string exitReason)
        {
            if (paper == null || closeVolume <= 0m || closeVolume >= paper.Volume)
            {
                return;
            }

            ArchiveClosedTrade(
                paper.UniqueComment,
                paper.Direction,
                paper.EntrySignal,
                paper.EntryPrice,
                exitPrice,
                closeVolume,
                paper.EntryUtc,
                exitReason,
                isPaper: true,
                out SmartMoneyTradeHistoryRow closeRow);

            paper.Volume -= closeVolume;
            paper.Tp1Done = true;
            lock (_sync)
            {
                runtimeSlot.Slot.Tp1Done = true;
                if (runtimeSlot.Slot.InitialVolume <= 0m)
                {
                    runtimeSlot.Slot.InitialVolume = paper.InitialVolume > 0m
                        ? paper.InitialVolume
                        : paper.Volume + closeVolume;
                }
            }

            PersistPaperPositions();

            SendNewLogMessage(
                $"[PAPER] TP1 {paper.Symbol} closed {closeVolume} — remain {paper.Volume} — {exitReason}",
                LogMessageType.Trade);
            NotifyPaperClosedTelegram(closeRow);
        }

        private void BeginLiveTp1PartialClose(
            RuntimeOpenSlot runtimeSlot,
            Position livePosition,
            SmartMoneyDirection direction,
            decimal mark,
            decimal closeVolume,
            string exitReason)
        {
            if (runtimeSlot?.Slot == null || livePosition == null || closeVolume <= 0m)
            {
                return;
            }

            SmartMoneySignalRecord signal = runtimeSlot.Slot.Signal;
            BotTabSimple tab = runtimeSlot.Tab;
            string uniqueComment = runtimeSlot.Slot.UniqueComment;
            decimal entryPrice = livePosition.EntryPrice;
            DateTime entryUtc = runtimeSlot.Slot.EntryUtc;
            decimal remaining = livePosition.OpenVolume - closeVolume;
            if (remaining <= 0m)
            {
                BeginLiveLimitClose(runtimeSlot, livePosition, direction, mark, exitReason);
                return;
            }

            ArchiveClosedTrade(
                uniqueComment,
                direction,
                signal,
                entryPrice,
                mark,
                closeVolume,
                entryUtc,
                exitReason,
                isPaper: false,
                out _);

            runtimeSlot.Slot.Tp1CloseInProgressUtc = SmartMoneyExitOrderLogic.MarkCloseStarted(DateTime.UtcNow);
            runtimeSlot.Slot.Tp1TargetRemainingVolume = remaining;
            if (runtimeSlot.Slot.InitialVolume <= 0m)
            {
                runtimeSlot.Slot.InitialVolume = livePosition.OpenVolume;
            }

            SubmitCloseOrder(
                tab,
                livePosition,
                "SmartMoneyTp1",
                closeVolume,
                forceMarket: false,
                runtimeSlot.Slot.Tp1CloseInProgressUtc);

            SendNewLogMessage(
                $"🎯 SmartMoney TP1 {signal?.Symbol} close {closeVolume} — {exitReason}",
                LogMessageType.User);
            NotifySmartMoneyTelegram(
                SmartMoneyTelegramEventKind.LiveClose,
                SmartMoneyTelegramMessages.FormatLiveClosed(signal?.Symbol ?? string.Empty, exitReason));
        }

        private void ContinueLiveTp1PartialClose(RuntimeOpenSlot runtimeSlot, Position livePosition)
        {
            if (runtimeSlot?.Slot == null)
            {
                return;
            }

            SmartMoneySignalRecord signal = runtimeSlot.Slot.Signal;
            string uniqueComment = runtimeSlot.Slot.UniqueComment;
            DateTime now = DateTime.UtcNow;
            PruneCloseThrottleMaps(now);

            bool stillOpen = livePosition != null &&
                             SmartMoneyExitOrderLogic.IsLivePositionStillOpen(
                                 livePosition.State.ToString(),
                                 livePosition.OpenVolume);

            if (!stillOpen)
            {
                if (TryClearLiveOpenState(
                        runtimeSlot.Tab,
                        livePosition,
                        uniqueComment,
                        signal?.Symbol,
                        signal?.ExchangeId))
                {
                    ClearCloseThrottleForPosition(runtimeSlot.Tab, livePosition);
                    runtimeSlot.Slot.Tp1CloseInProgressUtc = SmartMoneyExitOrderLogic.ClearCloseInProgress();
                    runtimeSlot.Slot.Tp1Done = true;
                }

                return;
            }

            decimal targetRemaining = runtimeSlot.Slot.Tp1TargetRemainingVolume;
            if (targetRemaining > 0m && livePosition.OpenVolume <= targetRemaining * 1.0001m)
            {
                ClearCloseThrottleForPosition(runtimeSlot.Tab, livePosition);
                runtimeSlot.Slot.Tp1CloseInProgressUtc = SmartMoneyExitOrderLogic.ClearCloseInProgress();
                runtimeSlot.Slot.Tp1Done = true;
                SendNewLogMessage(
                    $"✅ SmartMoney TP1 done {signal?.Symbol} remain={livePosition.OpenVolume}",
                    LogMessageType.System);
                return;
            }

            BotTabSimple tab = runtimeSlot.Tab ?? ResolveTab(signal?.Symbol, signal?.ExchangeId);
            if (tab == null)
            {
                return;
            }

            runtimeSlot.Tab = tab;
            decimal stillToClose = livePosition.OpenVolume - targetRemaining;
            if (stillToClose <= 0m)
            {
                runtimeSlot.Slot.Tp1CloseInProgressUtc = SmartMoneyExitOrderLogic.ClearCloseInProgress();
                runtimeSlot.Slot.Tp1Done = true;
                return;
            }

            SubmitCloseOrder(
                tab,
                livePosition,
                "SmartMoneyTp1",
                stillToClose,
                forceMarket: false,
                runtimeSlot.Slot.Tp1CloseInProgressUtc);
        }

        private void BeginLiveLimitClose(
            RuntimeOpenSlot runtimeSlot,
            Position livePosition,
            SmartMoneyDirection direction,
            decimal mark,
            string exitReason)
        {
            if (runtimeSlot?.Slot == null || livePosition == null)
            {
                return;
            }

            SmartMoneySignalRecord signal = runtimeSlot.Slot.Signal;
            BotTabSimple tab = runtimeSlot.Tab;
            string uniqueComment = runtimeSlot.Slot.UniqueComment;
            decimal entryPrice = livePosition.EntryPrice;
            decimal volume = livePosition.OpenVolume;
            DateTime entryUtc = runtimeSlot.Slot.EntryUtc;

            ArchiveClosedTrade(uniqueComment, direction, signal, entryPrice, mark, volume, entryUtc, exitReason, isPaper: false, out _);
            runtimeSlot.Slot.CloseInProgressUtc = SmartMoneyExitOrderLogic.MarkCloseStarted(DateTime.UtcNow);

            SubmitCloseOrder(tab, livePosition, "SmartMoneyClose", volume, forceMarket: false, runtimeSlot.Slot.CloseInProgressUtc);

            SendNewLogMessage(
                $"🔻 SmartMoney CLOSE {signal?.Symbol} — {exitReason}",
                LogMessageType.User);
            NotifySmartMoneyTelegram(
                SmartMoneyTelegramEventKind.LiveClose,
                SmartMoneyTelegramMessages.FormatLiveClosed(signal?.Symbol ?? string.Empty, exitReason));
        }

        private void ContinueLiveLimitClose(
            RuntimeOpenSlot runtimeSlot,
            Position livePosition,
            bool forceMarket)
        {
            if (runtimeSlot?.Slot == null)
            {
                return;
            }

            SmartMoneySignalRecord signal = runtimeSlot.Slot.Signal;
            string uniqueComment = runtimeSlot.Slot.UniqueComment;
            DateTime now = DateTime.UtcNow;
            PruneCloseThrottleMaps(now);

            bool stillOpen = livePosition != null &&
                             SmartMoneyExitOrderLogic.IsLivePositionStillOpen(
                                 livePosition.State.ToString(),
                                 livePosition.OpenVolume);

            if (!stillOpen)
            {
                if (TryClearLiveOpenState(
                        runtimeSlot.Tab,
                        livePosition,
                        uniqueComment,
                        signal?.Symbol,
                        signal?.ExchangeId))
                {
                    ClearCloseThrottleForPosition(runtimeSlot.Tab, livePosition);
                    runtimeSlot.Slot.CloseInProgressUtc = SmartMoneyExitOrderLogic.ClearCloseInProgress();
                }

                return;
            }

            BotTabSimple tab = runtimeSlot.Tab ?? ResolveTab(signal?.Symbol, signal?.ExchangeId);
            if (tab == null)
            {
                return;
            }

            runtimeSlot.Tab = tab;
            SubmitCloseOrder(
                tab,
                livePosition,
                "SmartMoneyClose",
                livePosition.OpenVolume,
                forceMarket,
                runtimeSlot.Slot.CloseInProgressUtc);
        }

        /// <summary>
        /// Offline-connector close hardening (перенос FundingSignal v1.6.125 / Fix B):
        /// троттлим предупреждение о пропуске закрытия на офлайн-вкладке (1/мин на вкладку),
        /// чтобы не спамить лог, пока идёт reconnect.
        /// </summary>
        private void MaybeLogOfflineCloseSkip(BotTabSimple tab, Position pos, string signalType)
        {
            string key = tab?.TabName ?? pos?.SecurityName ?? "?";
            DateTime now = DateTime.UtcNow;
            if (_lastOfflineCloseWarnUtc.TryGetValue(key, out DateTime last)
                && (now - last) < OfflineCloseWarnThrottle)
            {
                return;
            }

            _lastOfflineCloseWarnUtc[key] = now;
            SendNewLogMessage(
                $"⏸️ Закрытие отложено: вкладка {tab?.Connector?.SecurityName ?? pos?.SecurityName ?? key} " +
                $"offline (IsConnected=false) — order-канал недоступен, market не отправляем, " +
                $"ждём reconnect [{signalType}]",
                LogMessageType.System);
        }

        /// <summary>
        /// Как PricePNL SubmitCloseOrder: limit + reprice; market — force или chase-timeout.
        /// </summary>
        private bool SubmitCloseOrder(
            BotTabSimple tab,
            Position pos,
            string signalType,
            decimal volume,
            bool forceMarket,
            DateTime closingSinceUtc)
        {
            if (tab == null || pos == null || volume <= 0m || pos.OpenVolume <= 0m)
            {
                return true;
            }

            // Offline-connector close hardening (перенос FundingSignal v1.6.125 / Fix B):
            // на офлайн-вкладке CloseAtMarket/CloseAtLimit лишь даёт "Подключение к торговой
            // площадке отсутствует" и спамит лог — ордер НЕ отправляем, ждём reconnect и
            // повторяем на следующем poll (как при пустом стакане ниже).
            if (!tab.IsConnected)
            {
                MaybeLogOfflineCloseSkip(tab, pos, signalType);
                return false;
            }

            if (volume > pos.OpenVolume)
            {
                volume = pos.OpenVolume;
            }

            string key = SmartMoneyExitOrderLogic.BuildCloseOrderKey(tab.TabName, pos.Number);
            DateTime now = DateTime.UtcNow;

            DateTime since = closingSinceUtc != DateTime.MinValue
                ? closingSinceUtc
                : now;

            TimeSpan chaseTimeout = TimeSpan.FromSeconds(
                Math.Max(1, _closeChaseTimeoutSec.ValueInt));
            TimeSpan elapsed = now - since;
            bool chaseTimedOut = SmartMoneyExitOrderLogic.IsChaseTimedOut(since, now, chaseTimeout);
            bool useMarket = SmartMoneyExitOrderLogic.ShouldUseMarketClose(
                forceClose: forceMarket,
                chaseTimedOut: chaseTimedOut,
                allowMarketFallback: true);

            bool isLong = pos.Direction == Side.Buy;
            decimal volumeStep = tab.Security?.VolumeStep ?? 0m;
            decimal topBook = SmartMoneyExitOrderLogic.ResolveTopOfBookVolume(
                isLong,
                ToBidLevels(tab.MarketDepth),
                ToAskLevels(tab.MarketDepth));
            decimal slice = SmartMoneyExitOrderLogic.ResolveCloseSlice(
                volume,
                topBook,
                _closeBookFrac.ValueDecimal,
                volumeStep);
            if (slice <= 0m)
            {
                slice = volume;
            }

            if (useMarket)
            {
                string reason = forceMarket
                    ? "force"
                    : $"chase timeout {chaseTimeout.TotalSeconds:F0}s";
                SendNewLogMessage(
                    SmartMoneyExitOrderLogic.FormatMarketFallbackLog(
                        tab.Connector?.SecurityName ?? pos.SecurityName ?? "?",
                        signalType,
                        reason),
                    LogMessageType.System);
                tab.CloseAtMarket(pos, slice, signalType + "MarketFallback");
                _lastCloseRepriceUtc[key] = now;
                return true;
            }

            decimal urgencySlip = SmartMoneyExitOrderLogic.ResolveUrgencySlippagePct(
                _closeSlippagePct.ValueDecimal,
                elapsed,
                chaseTimeout);
            decimal priceStep = tab.Security?.PriceStep ?? 0m;
            int decimals = tab.Security?.Decimals ?? 0;
            if (!SmartMoneyExitOrderLogic.TryCalculateCloseLimitPrice(
                    isLong,
                    tab.PriceBestBid,
                    tab.PriceBestAsk,
                    urgencySlip,
                    priceStep,
                    decimals,
                    out decimal limitPrice))
            {
                // Нет стакана — ждём следующий poll (не эскалируем до chase-timeout).
                return false;
            }

            Order activeClose = FindActiveCloseOrder(pos);
            bool hasActive = activeClose != null;
            decimal activePrice = activeClose?.Price ?? 0m;
            _lastCloseRepriceUtc.TryGetValue(key, out DateTime lastReprice);
            TimeSpan repriceInterval = TimeSpan.FromSeconds(
                Math.Max(1, _closeRepriceIntervalSec.ValueInt));

            if (!SmartMoneyExitOrderLogic.ShouldRepriceClose(
                    hasActive,
                    activePrice,
                    limitPrice,
                    priceStep,
                    lastReprice,
                    now,
                    repriceInterval))
            {
                return hasActive;
            }

            tab.CloseAtLimit(pos, limitPrice, slice, signalType);
            _lastCloseRepriceUtc[key] = now;
            SendNewLogMessage(
                SmartMoneyExitOrderLogic.FormatLimitCloseLog(
                    tab.Connector?.SecurityName ?? pos.SecurityName ?? "?",
                    signalType,
                    slice,
                    limitPrice,
                    isReprice: hasActive),
                LogMessageType.Trade);
            return true;
        }

        private static Order FindActiveCloseOrder(Position pos)
        {
            if (pos?.CloseOrders == null || pos.CloseOrders.Count == 0)
            {
                return null;
            }

            for (int i = pos.CloseOrders.Count - 1; i >= 0; i--)
            {
                Order order = pos.CloseOrders[i];
                if (order != null && SmartMoneyExitOrderLogic.IsActiveCloseOrderState((int)order.State))
                {
                    return order;
                }
            }

            return null;
        }

        private void ClearCloseThrottleForPosition(BotTabSimple tab, Position pos)
        {
            if (pos == null)
            {
                return;
            }

            string key = SmartMoneyExitOrderLogic.BuildCloseOrderKey(tab?.TabName, pos.Number);
            _lastCloseRepriceUtc.Remove(key);
        }

        private void PruneCloseThrottleMaps(DateTime nowUtc)
        {
            if (_lastCloseRepriceUtc.Count == 0)
            {
                return;
            }

            var expired = _lastCloseRepriceUtc
                .Where(kvp => (nowUtc - kvp.Value) > CloseThrottleMapRetention)
                .Select(kvp => kvp.Key)
                .ToList();
            foreach (string key in expired)
            {
                _lastCloseRepriceUtc.Remove(key);
            }
        }

        private void ClosePaperPosition(BotTabSimple tab, SmartMoneyPaperPosition paper, decimal exitPrice, string exitReason)
        {
            List<Position> livePositions = CollectSmartMoneyPositions(tab, paper.UniqueComment);
            if (livePositions.Count > 0)
            {
                DateTime since = DateTime.UtcNow;
                foreach (Position pos in livePositions)
                {
                    SubmitCloseOrder(tab, pos, "SmartMoneyClose", pos.OpenVolume, forceMarket: false, since);
                }
            }

            ArchiveClosedTrade(
                paper.UniqueComment,
                paper.Direction,
                paper.EntrySignal,
                paper.EntryPrice,
                exitPrice,
                paper.Volume,
                paper.EntryUtc,
                exitReason,
                isPaper: true,
                out SmartMoneyTradeHistoryRow closeRow);

            string closeLog = $"[PAPER] CLOSED {paper.Symbol} — {exitReason}";
            SendNewLogMessage(closeLog, LogMessageType.Trade);
            NotifyPaperClosedTelegram(closeRow);
            ClearOpenState(paper.UniqueComment, paper.Symbol, paper.ExchangeId);
        }

        private void OnParametersChangedByUser()
        {
            ConfigureSmartMoneyTelegram();
        }

        private void ConfigureSmartMoneyTelegram()
        {
            if (_smTgEnabled == null)
            {
                return;
            }

            _smartMoneyTelegram.Configure(
                _smTgEnabled.ValueBool,
                _smTgBotToken.ValueString,
                _smTgChatId.ValueString,
                _smTgLevel.ValueString,
                BuildSmartMoneyExtraRecipients());
        }

        private List<SmartMoneyTelegramRecipientConfig> BuildSmartMoneyExtraRecipients()
        {
            var list = new List<SmartMoneyTelegramRecipientConfig>();
            for (int i = 0; i < SmTgExtraRecipientSlots; i++)
            {
                string chatId = _smTgExtraChatIds[i].ValueString;
                string level = _smTgExtraLevels[i].ValueString;
                var recipient = new SmartMoneyTelegramRecipientConfig
                {
                    ChatId = chatId,
                    Level = level
                };
                if (recipient.IsActive)
                {
                    list.Add(recipient);
                }
            }

            return list;
        }

        private void NotifySmartMoneyTelegram(SmartMoneyTelegramEventKind kind, string message)
        {
            if (string.IsNullOrWhiteSpace(message))
            {
                return;
            }

            _smartMoneyTelegram.Send(kind, message);
        }

        private void NotifyPaperClosedTelegram(SmartMoneyTradeHistoryRow row)
        {
            if (row == null)
            {
                return;
            }

            string message = SmartMoneyTelegramMessages.FormatPaperClosed(row);
            NotifySmartMoneyTelegram(SmartMoneyTelegramEventKind.PaperClose, message);
        }

        private void ArchiveClosedTrade(
            string uniqueComment,
            SmartMoneyDirection direction,
            SmartMoneySignalRecord entrySignal,
            decimal entryPrice,
            decimal exitPrice,
            decimal volume,
            DateTime entryUtc,
            string exitReason,
            bool isPaper,
            out SmartMoneyTradeHistoryRow row)
        {
            row = null;
            if (string.IsNullOrWhiteSpace(uniqueComment) || entrySignal == null)
            {
                return;
            }

            row = SmartMoneyTradeArchiver.BuildCloseRow(
                uniqueComment,
                direction,
                entrySignal.Symbol,
                entrySignal.ExchangeId,
                entryPrice,
                exitPrice,
                volume,
                entryUtc,
                DateTime.UtcNow,
                entrySignal,
                exitReason,
                isPaper);

            if (SmartMoneyTradeArchiver.TryArchiveClose(row))
            {
                SendNewLogMessage(
                    $"📊 SmartMoney TradeHistory: {entrySignal.Symbol} pnl={row.PnlPct:F2}% ({row.PnlUsdt:F2} USDT)",
                    LogMessageType.System);
            }
        }

        private static List<Position> CollectSmartMoneyPositions(BotTabSimple tab, string uniqueComment)
        {
            var result = new List<Position>();
            if (tab?.PositionsAll == null)
            {
                return result;
            }

            foreach (Position pos in tab.PositionsAll)
            {
                if (pos == null ||
                    !SmartMoneyExitOrderLogic.IsLivePositionStillOpen(pos.State.ToString(), pos.OpenVolume))
                {
                    continue;
                }

                string comment = pos.SignalTypeOpen ?? string.Empty;
                if (SmartMoneyPositionCommentLogic.IsOwned(comment) ||
                    (!string.IsNullOrEmpty(uniqueComment) &&
                     string.Equals(comment, uniqueComment, StringComparison.OrdinalIgnoreCase)))
                {
                    result.Add(pos);
                }
            }

            return result;
        }

        private void TryRestoreUntrackedLivePositions()
        {
            if (_usePaperTrading.ValueBool)
            {
                return;
            }

            ProvisionLiveStoreSymbols();

            int restored = 0;
            int tp1Remainders = 0;
            for (int idx = 0; idx < _screeners.Count; idx++)
            {
                BotTabScreener screener = _screeners[idx];
                if (screener?.Tabs == null)
                {
                    continue;
                }

                string exchangeId = idx < _exchangeIds.Count ? _exchangeIds[idx].ValueString : string.Empty;
                if (string.IsNullOrWhiteSpace(exchangeId))
                {
                    continue;
                }

                foreach (BotTabSimple tab in screener.Tabs)
                {
                    if (tab?.PositionsAll == null || tab.Security == null)
                    {
                        continue;
                    }

                    foreach (Position pos in tab.PositionsAll)
                    {
                        if (pos == null ||
                            !SmartMoneyLiveRestoreLogic.IsRestorableLivePosition(
                                pos.State.ToString(),
                                pos.OpenVolume))
                        {
                            continue;
                        }

                        string comment = pos.SignalTypeOpen ?? string.Empty;
                        if (!SmartMoneyPositionCommentLogic.IsOwned(comment))
                        {
                            continue;
                        }

                        lock (_sync)
                        {
                            if (_openSlots.Any(s =>
                                    string.Equals(s.Slot?.UniqueComment, comment, StringComparison.OrdinalIgnoreCase)))
                            {
                                continue;
                            }
                        }

                        if (ApplyRestoredLivePosition(tab, pos, exchangeId, comment))
                        {
                            restored++;
                            if (SmartMoneyLiveRestoreLogic.IsTp1Remainder(
                                    pos.MaxVolume,
                                    pos.OpenVolume,
                                    pos.SignalTypeClose))
                            {
                                tp1Remainders++;
                            }
                        }
                    }
                }
            }

            if (restored > 0)
            {
                string extra = tp1Remainders > 0 ? $" ({tp1Remainders} TP1 remainder)" : string.Empty;
                SendNewLogMessage(
                    $"♻️ SmartMoney live restored: {restored} position(s){extra}",
                    LogMessageType.System);
                PersistPaperPositions();
            }

            ReconcileLiveOpenStore();
        }

        private void ReconcileLiveOpenStore()
        {
            if (_usePaperTrading.ValueBool || string.IsNullOrWhiteSpace(_botInstanceName))
            {
                return;
            }

            if (!SmartMoneyOpenPositionStore.TryLoadAll(
                    _botInstanceName,
                    out List<SmartMoneyPaperPosition> papers,
                    out _))
            {
                return;
            }

            for (int i = 0; i < papers.Count; i++)
            {
                SmartMoneyPaperPosition paper = papers[i];
                if (paper == null || string.IsNullOrWhiteSpace(paper.UniqueComment))
                {
                    continue;
                }

                if (!paper.IsLive)
                {
                    continue;
                }

                bool alreadyInSlots;
                lock (_sync)
                {
                    alreadyInSlots = _openSlots.Any(s =>
                        string.Equals(s.Slot?.UniqueComment, paper.UniqueComment, StringComparison.OrdinalIgnoreCase));
                }

                if (alreadyInSlots)
                {
                    continue;
                }

                EnsureCoinProvisioned(paper.Symbol, paper.ExchangeId);
                Position found = FindLivePositionByComment(paper.UniqueComment, paper.ExchangeId);
                if (found != null)
                {
                    BotTabSimple tab = FindTabForSymbol(paper.Symbol, paper.ExchangeId);
                    if (tab != null && ApplyRestoredLivePosition(tab, found, paper.ExchangeId, paper.UniqueComment))
                    {
                        SendNewLogMessage(
                            $"♻️ SmartMoney live restored from store: {paper.Symbol} @ {paper.ExchangeId}",
                            LogMessageType.System);
                        PersistPaperPositions();
                    }

                    continue;
                }

                if (SmartMoneyLiveOpenStoreLogic.ShouldWarnFlattenOnExchange(
                        paper.IsLive,
                        alreadyInSlots,
                        foundInJournal: false))
                {
                    SendNewLogMessage(
                        $"⚠️ SmartMoney store leftover, flatten on exchange: {paper.Symbol} @ {paper.ExchangeId} ({paper.UniqueComment})",
                        LogMessageType.Error);
                }
            }
        }

        private Position FindLivePositionByComment(string uniqueComment, string exchangeId)
        {
            if (string.IsNullOrWhiteSpace(uniqueComment))
            {
                return null;
            }

            int exchangeIndex = ResolveExchangeIndex(exchangeId);
            for (int idx = 0; idx < _screeners.Count; idx++)
            {
                if (exchangeIndex >= 0 && idx != exchangeIndex)
                {
                    continue;
                }

                BotTabScreener screener = _screeners[idx];
                if (screener?.Tabs == null)
                {
                    continue;
                }

                foreach (BotTabSimple tab in screener.Tabs)
                {
                    if (tab?.PositionsAll == null)
                    {
                        continue;
                    }

                    foreach (Position pos in tab.PositionsAll)
                    {
                        if (pos == null)
                        {
                            continue;
                        }

                        if (!string.Equals(pos.SignalTypeOpen, uniqueComment, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        if (SmartMoneyLiveRestoreLogic.IsRestorableLivePosition(pos.State.ToString(), pos.OpenVolume))
                        {
                            return pos;
                        }
                    }
                }
            }

            return null;
        }

        private bool ApplyRestoredLivePosition(
            BotTabSimple tab,
            Position position,
            string exchangeId,
            string uniqueComment)
        {
            if (tab?.Security == null || position == null || string.IsNullOrWhiteSpace(uniqueComment))
            {
                return false;
            }

            string symbol = SmartMoneyLiveRestoreLogic.BuildSignalSymbol(
                tab.Security.Name,
                _suffixesToStrip.ValueString);
            if (string.IsNullOrWhiteSpace(symbol))
            {
                return false;
            }

            SmartMoneyDirection direction = SmartMoneyLiveRestoreLogic.DirectionFromPositionSide(
                position.Direction == Side.Sell);
            var signal = new SmartMoneySignalRecord
            {
                Symbol = symbol,
                ExchangeId = exchangeId,
                Direction = SmartMoneyLiveRestoreLogic.FormatDirectionLabel(direction),
                MarkPrice = position.EntryPrice,
                CreatedAt = position.TimeOpen != DateTime.MinValue ? position.TimeOpen : DateTime.UtcNow
            };

            int exchangeIndex = ResolveExchangeIndex(exchangeId);
            bool tp1Remainder = SmartMoneyLiveRestoreLogic.IsTp1Remainder(
                position.MaxVolume,
                position.OpenVolume,
                position.SignalTypeClose);
            var runtimeSlot = new RuntimeOpenSlot
            {
                Tab = tab,
                LivePosition = position,
                Slot = new SmartMoneyOpenSlot
                {
                    UniqueComment = uniqueComment,
                    Signal = signal,
                    ExchangeIndex = exchangeIndex,
                    EntryUtc = position.TimeOpen != DateTime.MinValue ? position.TimeOpen : DateTime.UtcNow,
                    PeakPnlPct = 0m,
                    InitialVolume = SmartMoneyLiveRestoreLogic.ResolveRestoredInitialVolume(
                        position.MaxVolume,
                        position.OpenVolume),
                    Tp1Done = tp1Remainder,
                    OpenInProgressUtc = DateTime.MinValue
                }
            };

            OverlayStoreFields(runtimeSlot.Slot, uniqueComment);

            lock (_sync)
            {
                if (_openSlots.Any(s =>
                        string.Equals(s.Slot?.UniqueComment, uniqueComment, StringComparison.OrdinalIgnoreCase)))
                {
                    return false;
                }

                _openSlots.Add(runtimeSlot);
            }

            return true;
        }

        private void ProvisionLiveStoreSymbols()
        {
            if (string.IsNullOrWhiteSpace(_botInstanceName))
            {
                return;
            }

            if (!SmartMoneyOpenPositionStore.TryLoadAll(
                    _botInstanceName,
                    out List<SmartMoneyPaperPosition> papers,
                    out _))
            {
                return;
            }

            for (int i = 0; i < papers.Count; i++)
            {
                SmartMoneyPaperPosition paper = papers[i];
                if (paper == null || !paper.IsLive || string.IsNullOrWhiteSpace(paper.Symbol))
                {
                    continue;
                }

                EnsureCoinProvisioned(paper.Symbol, paper.ExchangeId);
            }
        }

        private void OverlayStoreFields(SmartMoneyOpenSlot slot, string uniqueComment)
        {
            if (slot == null || string.IsNullOrWhiteSpace(_botInstanceName) || string.IsNullOrWhiteSpace(uniqueComment))
            {
                return;
            }

            if (!SmartMoneyOpenPositionStore.TryLoadAll(
                    _botInstanceName,
                    out List<SmartMoneyPaperPosition> papers,
                    out List<decimal> peaks))
            {
                return;
            }

            for (int i = 0; i < papers.Count; i++)
            {
                SmartMoneyPaperPosition paper = papers[i];
                if (paper == null ||
                    !string.Equals(paper.UniqueComment, uniqueComment, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                decimal peak = i < peaks.Count ? peaks[i] : 0m;
                if (peak > slot.PeakPnlPct)
                {
                    slot.PeakPnlPct = peak;
                }

                if (paper.VolBaseStopPct > 0m)
                {
                    slot.VolBaseStopPct = paper.VolBaseStopPct;
                }

                if (paper.TpRPct > 0m)
                {
                    slot.TpRPct = paper.TpRPct;
                }

                if (paper.ChopClockUtc != default)
                {
                    slot.ChopClockUtc = paper.ChopClockUtc;
                }

                slot.Tp1Done = slot.Tp1Done || paper.Tp1Done;
                if (paper.InitialVolume > slot.InitialVolume)
                {
                    slot.InitialVolume = paper.InitialVolume;
                }

                if (paper.EntryUtc != default)
                {
                    slot.EntryUtc = paper.EntryUtc;
                }

                if (paper.EntryPrice > 0m && slot.Signal != null && slot.Signal.MarkPrice <= 0m)
                {
                    slot.Signal.MarkPrice = paper.EntryPrice;
                }

                if (paper.CompositeScoreAtEntry != 0m && slot.Signal != null)
                {
                    slot.Signal.CompositeScore = paper.CompositeScoreAtEntry;
                }

                break;
            }
        }

        private static List<(string SecurityNameCode, decimal ValueCurrent)> SnapshotBoardRows(BotTabSimple tab)
        {
            if (tab?.PositionsOnBoard == null)
            {
                return null;
            }

            var rows = new List<(string SecurityNameCode, decimal ValueCurrent)>(tab.PositionsOnBoard.Count);
            for (int i = 0; i < tab.PositionsOnBoard.Count; i++)
            {
                PositionOnBoard row = tab.PositionsOnBoard[i];
                if (row == null)
                {
                    continue;
                }

                rows.Add((row.SecurityNameCode, row.ValueCurrent));
            }

            return rows;
        }

        private bool HasExchangeResidual(BotTabSimple tab, Position livePosition)
        {
            decimal journalVol = livePosition == null ? 0m : livePosition.OpenVolume;
            List<(string SecurityNameCode, decimal ValueCurrent)> rows = SnapshotBoardRows(tab);
            bool boardKnown = rows != null;
            decimal boardAbs = 0m;
            if (boardKnown)
            {
                string needle = tab.Security?.Name ?? livePosition?.SecurityName ?? string.Empty;
                boardAbs = SmartMoneyLiveRestoreLogic.SumBoardAbsQty(needle, rows);
            }

            return SmartMoneyLiveRestoreLogic.ShouldBlockClearOpenState(journalVol, boardKnown, boardAbs);
        }

        private bool TryClearLiveOpenState(
            BotTabSimple tab,
            Position livePosition,
            string uniqueComment,
            string symbol,
            string exchangeId)
        {
            if (HasExchangeResidual(tab, livePosition))
            {
                decimal boardAbs = 0m;
                List<(string SecurityNameCode, decimal ValueCurrent)> rows = SnapshotBoardRows(tab);
                if (rows != null)
                {
                    string needle = tab.Security?.Name ?? livePosition?.SecurityName ?? symbol ?? string.Empty;
                    boardAbs = SmartMoneyLiveRestoreLogic.SumBoardAbsQty(needle, rows);
                }

                DateTime nowUtc = DateTime.UtcNow;
                if (_lastLiveKeepSlotLogUtc == DateTime.MinValue ||
                    (nowUtc - _lastLiveKeepSlotLogUtc).TotalMinutes >= 1)
                {
                    _lastLiveKeepSlotLogUtc = nowUtc;
                    SendNewLogMessage(
                        "SmartMoney live-keep-slot: comment=" + uniqueComment +
                        " journalVol=" + (livePosition == null ? 0m : livePosition.OpenVolume).ToString("0.####", CultureInfo.InvariantCulture) +
                        " boardAbs=" + boardAbs.ToString("0.####", CultureInfo.InvariantCulture) +
                        " state=" + (livePosition == null ? "null" : livePosition.State.ToString()) +
                        " — слот не сбрасываем, биржа ещё держит позицию",
                        LogMessageType.System);
                }
                PersistPaperPositions();
                return false;
            }

            ClearOpenState(uniqueComment, symbol, exchangeId);
            return true;
        }

        private void ClearOpenState(string uniqueComment, string symbolForCooldown, string exchangeIdForCooldown)
        {
            lock (_sync)
            {
                if (!string.IsNullOrWhiteSpace(uniqueComment))
                {
                    _openSlots.RemoveAll(s =>
                        string.Equals(s.Slot?.UniqueComment, uniqueComment, StringComparison.OrdinalIgnoreCase));
                    _pendingRestoreComments.Remove(uniqueComment);
                }
            }

            if (!string.IsNullOrWhiteSpace(uniqueComment))
            {
                SmartMoneyOpenPositionStore.TryRemove(_botInstanceName, uniqueComment);
            }

            if (!string.IsNullOrEmpty(symbolForCooldown))
            {
                SmartMoneyReentryGuard.RegisterClose(
                    _reentryBlockedUntilByCoin,
                    symbolForCooldown,
                    exchangeIdForCooldown,
                    DateTime.UtcNow,
                    _reentryCooldownMin.ValueInt);
                PersistReentryCooldowns();
            }
        }

        private HashSet<string> GetOpenBaseCoins()
        {
            lock (_sync)
            {
                return SmartMoneyOpenEntryGuard.CollectOpenBaseCoins(
                    _openSlots
                        .Select(s => s.Slot?.Signal?.Symbol ?? s.Slot?.Paper?.Symbol)
                        .Where(s => !string.IsNullOrEmpty(s)),
                    _suffixesToStrip.ValueString);
            }
        }

        private bool HasRequiredLiquidity(BotTabSimple tab, SmartMoneyDirection direction, decimal volume)
        {
            return SmartMoneyOpenPriorityEvaluator.HasSingleLegLiquidity(
                direction,
                tab.PriceBestAsk,
                tab.PriceBestBid,
                _slippagePct.ValueDecimal,
                volume,
                ToAskLevels(tab.MarketDepth),
                ToBidLevels(tab.MarketDepth));
        }

        private bool TryCheckLiveExposureBlocked(BotTabSimple tab, out string reason)
        {
            reason = string.Empty;
            if (_usePaperTrading.ValueBool || tab?.EmulatorIsOn == true)
            {
                return false;
            }

            if (tab == null || !tab.IsReadyToTrade)
            {
                reason = "не ready to trade";
                return true;
            }

            try
            {
                List<PositionOnBoard> poses = tab.Portfolio?.GetPositionOnBoard();
                PositionOnBoard usdt = poses?.FirstOrDefault(p => p.SecurityNameCode == "USDT");
                if (usdt == null || usdt.ValueCurrent == 0m)
                {
                    reason = "нет USDT на счёте";
                    return true;
                }

                decimal exposure = 100m * usdt.ValueBlocked / usdt.ValueCurrent;
                if (exposure >= _maxPoses.ValueDecimal)
                {
                    reason = $"exposure {exposure:F1}% ≥ max {_maxPoses.ValueDecimal}%";
                    return true;
                }

                return false;
            }
            catch (Exception ex)
            {
                reason = $"ошибка портфеля: {ex.Message}";
                return true;
            }
        }

        private void PersistPaperPositions()
        {
            List<SmartMoneyPaperPosition> papers;
            List<decimal> peaks;
            lock (_sync)
            {
                papers = new List<SmartMoneyPaperPosition>();
                peaks = new List<decimal>();
                for (int i = 0; i < _openSlots.Count; i++)
                {
                    RuntimeOpenSlot s = _openSlots[i];
                    SmartMoneyPaperPosition record = BuildPersistRecord(s);
                    if (record == null || string.IsNullOrWhiteSpace(record.UniqueComment))
                    {
                        continue;
                    }

                    papers.Add(record);
                    peaks.Add(s.Slot?.PeakPnlPct ?? 0m);
                }
            }

            if (papers.Count == 0)
            {
                if (SmartMoneyLiveOpenStoreLogic.ShouldWipeStoreWhenPersistEmpty(_usePaperTrading.ValueBool) &&
                    SmartMoneyOpenPositionStore.Exists(_botInstanceName))
                {
                    SmartMoneyOpenPositionStore.TryClear(_botInstanceName);
                }

                return;
            }

            SmartMoneyOpenPositionStore.TrySaveAll(papers, peaks, _botInstanceName);
        }

        private static SmartMoneyPaperPosition BuildPersistRecord(RuntimeOpenSlot s)
        {
            if (s?.Slot == null)
            {
                return null;
            }

            if (s.Slot.Paper != null)
            {
                SmartMoneyPaperPosition p = s.Slot.Paper;
                p.VolBaseStopPct = s.Slot.VolBaseStopPct;
                p.TpRPct = s.Slot.TpRPct;
                p.ChopClockUtc = s.Slot.ChopClockUtc;
                p.IsLive = false;
                return p;
            }

            SmartMoneySignalRecord signal = s.Slot.Signal ?? new SmartMoneySignalRecord();
            if (string.IsNullOrWhiteSpace(signal.Symbol))
            {
                return null;
            }

            SmartMoneyDirection direction = string.Equals(signal.Direction, "Short", StringComparison.OrdinalIgnoreCase)
                ? SmartMoneyDirection.Short
                : SmartMoneyDirection.Long;
            decimal liveEntry = s.LivePosition == null ? 0m : s.LivePosition.EntryPrice;
            decimal liveVol = s.LivePosition == null ? 0m : s.LivePosition.OpenVolume;
            decimal entryPrice = liveEntry > 0m
                ? liveEntry
                : (signal.MarkPrice > 0m ? signal.MarkPrice : (s.Tab?.PriceBestAsk ?? 0m));

            return new SmartMoneyPaperPosition
            {
                UniqueComment = s.Slot.UniqueComment,
                Symbol = signal.Symbol,
                ExchangeId = signal.ExchangeId,
                Direction = direction,
                EntryPrice = entryPrice,
                Volume = liveVol > 0m ? liveVol : s.Slot.InitialVolume,
                InitialVolume = s.Slot.InitialVolume > 0m ? s.Slot.InitialVolume : liveVol,
                Tp1Done = s.Slot.Tp1Done,
                EntryUtc = s.Slot.EntryUtc,
                EntrySignal = signal,
                CompositeScoreAtEntry = signal.CompositeScore,
                DivScoreAtEntry = signal.DivScore,
                VolBaseStopPct = s.Slot.VolBaseStopPct,
                TpRPct = s.Slot.TpRPct,
                ChopClockUtc = s.Slot.ChopClockUtc,
                IsLive = true
            };
        }

        private bool IsTabReadyForEntry(BotTabSimple tab)
        {
            if (tab == null || !tab.IsConnected || tab.PriceBestAsk <= 0 || tab.PriceBestBid <= 0)
            {
                return false;
            }

            if (_usePaperTrading.ValueBool || tab.EmulatorIsOn)
            {
                return true;
            }

            return tab.IsReadyToTrade;
        }

        private BotTabSimple ResolveTab(string symbol, string exchangeId)
        {
            BotTabSimple tab = FindTabForSymbol(symbol, exchangeId);
            if (tab != null)
            {
                return tab;
            }

            if (EnsureCoinProvisioned(symbol, exchangeId))
            {
                return FindTabForSymbol(symbol, exchangeId);
            }

            return null;
        }

        private BotTabSimple FindTabForSymbol(string symbol, string exchangeId)
        {
            if (string.IsNullOrWhiteSpace(symbol))
            {
                return null;
            }

            int exchangeIndex = ResolveExchangeIndex(exchangeId);
            if (exchangeIndex < 0 || exchangeIndex >= _screeners.Count)
            {
                return null;
            }

            BotTabScreener screener = _screeners[exchangeIndex];
            if (screener?.Tabs == null)
            {
                return null;
            }

            string coin = CoinNameNormalizer.GetBaseCoinFromSignalSymbol(symbol, _suffixesToStrip.ValueString);
            string symbolExample = exchangeIndex < _symbolExamples.Count
                ? _symbolExamples[exchangeIndex].ValueString
                : string.Empty;
            string normalizedExchangeId = NormalizeExchangeId(exchangeId);

            foreach (BotTabSimple tab in screener.Tabs)
            {
                if (tab?.Security == null)
                {
                    continue;
                }

                if (ExchangeSymbolTemplate.SecurityMatchesCoin(
                        tab.Security.Name,
                        coin,
                        normalizedExchangeId,
                        symbolExample,
                        _suffixesToStrip.ValueString))
                {
                    return tab;
                }
            }

            return null;
        }

        private bool EnsureCoinProvisioned(string symbol, string exchangeId)
        {
            if (string.IsNullOrWhiteSpace(symbol))
            {
                return false;
            }

            string coin = CoinNameNormalizer.GetBaseCoinFromSignalSymbol(symbol, _suffixesToStrip.ValueString);
            if (string.IsNullOrWhiteSpace(coin))
            {
                return false;
            }

            string normalizedExchangeId = NormalizeExchangeId(exchangeId);
            string exclusionKey = $"{coin}@{normalizedExchangeId}";
            if (_sessionExcludedCoinKeys.Contains(exclusionKey))
            {
                return false;
            }

            if (FindTabForSymbol(symbol, exchangeId) != null)
            {
                return true;
            }

            int exchangeIndex = ResolveExchangeIndex(exchangeId);
            if (exchangeIndex < 0 || exchangeIndex >= _screeners.Count)
            {
                return false;
            }

            BotTabScreener screener = _screeners[exchangeIndex];
            if (screener == null || !ScreenerSupportsConfiguredExchange(screener, normalizedExchangeId))
            {
                return false;
            }

            string symbolExample = _symbolExamples[exchangeIndex].ValueString;
            string suffixes = _suffixesToStrip.ValueString;
            IServer server = ResolveScreenerServer(screener);
            if (server == null)
            {
                return false;
            }

            MaybeReloadSecuritiesForProvision(exchangeIndex, server);

            SmartMoneyScreenerProvisionLogic.ListedSecurityState listStateBefore =
                SmartMoneyScreenerProvisionLogic.GetListedSecurityState(
                    screener.SecuritiesNames.Select(s => (s.SecurityName, s.IsOn)),
                    coin,
                    normalizedExchangeId,
                    symbolExample,
                    suffixes);

            int changed = MergeCoinIntoScreenerSecurities(screener, coin, server, normalizedExchangeId, symbolExample);

            if (changed == 0 && listStateBefore == SmartMoneyScreenerProvisionLogic.ListedSecurityState.Missing)
            {
                if (IsExchangeSecuritiesCatalogReady(screener, server, normalizedExchangeId, symbolExample) &&
                    !IsCoinListedOnExchange(screener, server, coin, normalizedExchangeId, symbolExample))
                {
                    AddSessionCoinExclusion(exclusionKey, coin, normalizedExchangeId, symbolExample);
                }

                return false;
            }

            if (!SmartMoneyScreenerProvisionLogic.NeedsTabReloadAfterListChange(
                    changed,
                    listStateBefore,
                    tabExists: false))
            {
                return FindTabForSymbol(symbol, exchangeId) != null;
            }

            screener.TryLoadTabs();
            if (FindTabForSymbol(symbol, exchangeId) != null)
            {
                return true;
            }

            try
            {
                screener.NeedToReloadTabs = true;
                screener.TryReLoadTabs(allowDeleteOrphanTabs: false);
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is IndexOutOfRangeException)
            {
                SendNewLogMessage(
                    $"⚠️ SmartMoney provision TryReLoadTabs {coin}@{normalizedExchangeId}: {ex.Message}",
                    LogMessageType.System);
            }

            if (changed > 0)
            {
                string action = listStateBefore == SmartMoneyScreenerProvisionLogic.ListedSecurityState.Inactive
                    ? "IsOn=true"
                    : $"SecuritiesNames +{changed}";
                SendNewLogMessage(
                    $"📎 SmartMoney provision: {coin} → {normalizedExchangeId} ({action})",
                    LogMessageType.System);
            }

            return FindTabForSymbol(symbol, exchangeId) != null;
        }

        private static IServer ResolveScreenerServer(BotTabScreener screener)
        {
            List<IServer> servers = ServerMaster.GetServers();
            if (servers == null || screener == null)
            {
                return null;
            }

            for (int i = 0; i < servers.Count; i++)
            {
                IServer server = servers[i];
                if (server.ServerType == screener.ServerType &&
                    string.Equals(server.ServerNameAndPrefix, screener.ServerName, StringComparison.Ordinal))
                {
                    return server;
                }
            }

            return null;
        }

        private void MaybeReloadSecuritiesForProvision(int screenerIdx, IServer server)
        {
            DateTime now = DateTime.UtcNow;
            _lastReloadSecuritiesUtc.TryGetValue(screenerIdx, out DateTime lastReload);
            if (CarryTradeCoinProvisionLogic.ShouldThrottleReloadSecurities(
                    lastReload,
                    now,
                    ReloadSecuritiesThrottle))
            {
                return;
            }

            if (server is AServer aServer)
            {
                try
                {
                    aServer.ReloadSecurities();
                }
                catch
                {
                }
            }

            _lastReloadSecuritiesUtc[screenerIdx] = now;
        }

        private int MergeCoinIntoScreenerSecurities(
            BotTabScreener screener,
            string coin,
            IServer server,
            string exchangeId,
            string symbolExample)
        {
            if (screener == null || server?.Securities == null || string.IsNullOrWhiteSpace(coin))
            {
                return 0;
            }

            string suffixes = _suffixesToStrip.ValueString;
            for (int i = 0; i < screener.SecuritiesNames.Count; i++)
            {
                ActivatedSecurity entry = screener.SecuritiesNames[i];
                if (entry == null ||
                    !ExchangeSymbolTemplate.SecurityMatchesCoin(
                        entry.SecurityName,
                        coin,
                        exchangeId,
                        symbolExample,
                        suffixes))
                {
                    continue;
                }

                // Screener уже знает монету, но IsOn=false → TryCreateTab пропускает вкладку.
                if (entry.IsOn)
                {
                    return 0;
                }

                entry.IsOn = true;
                return 1;
            }

            string secClassFilter = screener.SecuritiesClass;
            var catalog = server.Securities.Select(s => (s.Name, s.NameClass));
            (string Name, string NameClass)? match = SmartMoneyScreenerProvisionLogic.TryFindSecurityForCoin(
                catalog,
                coin,
                exchangeId,
                symbolExample,
                suffixes,
                secClassFilter);
            if (!match.HasValue)
            {
                return 0;
            }

            screener.SecuritiesNames.Add(new ActivatedSecurity
            {
                SecurityName = match.Value.Name,
                SecurityClass = match.Value.NameClass,
                IsOn = true
            });
            return 1;
        }

        private static bool ScreenerSupportsConfiguredExchange(BotTabScreener screener, string normalizedExchangeId)
        {
            var tabHints = new List<string>();
            if (screener?.Tabs != null)
            {
                foreach (BotTabSimple tab in screener.Tabs)
                {
                    if (!string.IsNullOrWhiteSpace(tab?.Connector?.ServerFullName))
                    {
                        tabHints.Add(tab.Connector.ServerFullName);
                    }
                }
            }

            return SmartMoneyScreenerProvisionLogic.ScreenerSupportsExchange(
                screener?.ServerName ?? string.Empty,
                screener?.ServerType.ToString() ?? string.Empty,
                tabHints,
                normalizedExchangeId);
        }

        private bool IsExchangeSecuritiesCatalogReady(
            BotTabScreener screener,
            IServer server,
            string exchangeId,
            string symbolExample)
        {
            if (server?.Securities == null)
            {
                return false;
            }

            string suffixes = _suffixesToStrip.ValueString;
            string secClassFilter = screener?.SecuritiesClass;
            var catalog = server.Securities.Select(s => (s.Name, s.NameClass));
            bool baselineListed = SmartMoneyScreenerProvisionLogic.IsCoinListedInCatalog(
                catalog,
                "BTC",
                exchangeId,
                symbolExample,
                suffixes,
                secClassFilter);

            return CarryTradeCoinProvisionLogic.IsExchangeSecuritiesCatalogReady(
                server.Securities.Count,
                baselineListed,
                exchangeId);
        }

        private bool IsCoinListedOnExchange(
            BotTabScreener screener,
            IServer server,
            string coin,
            string exchangeId,
            string symbolExample)
        {
            if (server?.Securities == null)
            {
                return false;
            }

            var catalog = server.Securities.Select(s => (s.Name, s.NameClass));
            return SmartMoneyScreenerProvisionLogic.IsCoinListedInCatalog(
                catalog,
                coin,
                exchangeId,
                symbolExample,
                _suffixesToStrip.ValueString,
                screener?.SecuritiesClass);
        }

        private void AddSessionCoinExclusion(
            string exclusionKey,
            string coin,
            string exchangeId,
            string symbolExample)
        {
            if (!_sessionExcludedCoinKeys.Add(exclusionKey))
            {
                return;
            }

            var expectedSymbols = ExchangeSymbolTemplate.BuildSymbolCandidates(coin, exchangeId, symbolExample);
            string expectedList = expectedSymbols.Count > 0
                ? string.Join(" | ", expectedSymbols.Take(4))
                : ExchangeSymbolTemplate.BuildPrimarySymbol(coin, exchangeId, symbolExample);
            SendNewLogMessage(
                $"❌ SmartMoney: монета {coin} не найдена на screener ({exchangeId}). " +
                $"Ожидалось: {expectedList}. Инструмент отсутствует в server.Securities.",
                LogMessageType.Error);
        }

        private int ResolveExchangeIndex(string exchangeId)
        {
            string normalized = NormalizeExchangeId(exchangeId);
            int active = GetActiveExchangeSlotCount();
            for (int i = 0; i < active && i < _exchangeIds.Count; i++)
            {
                if (string.Equals(NormalizeExchangeId(_exchangeIds[i].ValueString), normalized, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }

            return -1;
        }

        private int GetActiveExchangeSlotCount()
        {
            return Math.Min(Math.Max(_exchangeCount?.ValueInt ?? 1, 1), MaxExchanges);
        }

        private bool IsTradFiSignal(SmartMoneySignalRecord signal)
        {
            if (signal == null)
            {
                return false;
            }

            return SmartMoneyTradFiLogic.IsTradFiSymbol(
                signal.Symbol,
                _tradFiCoins.ValueString,
                dynamicTradFi: null,
                _suffixesToStrip.ValueString);
        }

        private int CountOpenTradFiPositions()
        {
            lock (_sync)
            {
                int n = 0;
                foreach (RuntimeOpenSlot slot in _openSlots)
                {
                    SmartMoneySignalRecord sig = slot?.Slot?.Signal ?? slot?.Slot?.Paper?.EntrySignal;
                    if (sig != null && IsTradFiSignal(sig))
                    {
                        n++;
                    }
                }

                return n;
            }
        }

        private bool TryPassTradFiEntryGates(
            SmartMoneySignalRecord signal,
            BotTabSimple tab,
            DateTime nowUtc,
            out string reason)
        {
            reason = string.Empty;
            bool isTradFi = IsTradFiSignal(signal);
            string baseCoin = SmartMoneyTradFiLogic.ResolveBaseCoin(signal?.Symbol, _suffixesToStrip.ValueString);
            bool skip = TradFiSkipParamLogic.IsSkipOn(_skipTradFiPerps.ValueString);

            if (!SmartMoneyTradFiLogic.CanEnter(
                    skip,
                    isTradFi,
                    baseCoin,
                    signal?.ExchangeId,
                    nowUtc,
                    _tradFiBufferAfterOpenMin.ValueInt,
                    _tradFiBufferBeforeCloseMin.ValueInt,
                    CountOpenTradFiPositions(),
                    _maxTradFiOpenPositions.ValueInt,
                    out reason))
            {
                return false;
            }

            if (!isTradFi)
            {
                return true;
            }

            bool closed = tab?.Security?.State == SecurityStateType.Close;
            bool isActiv = tab?.Security?.State == SecurityStateType.Activ;
            bool unknown = tab?.Security == null || tab.Security.State == SecurityStateType.UnKnown;
            bool bookOk = TradFiTradabilityGate.IsTabBookOk(tab?.PriceBestBid ?? 0m, tab?.PriceBestAsk ?? 0m);
            if (SmartMoneyTradFiLogic.ShouldBlockByTabNotReady(isTradFi, closed, isActiv, unknown, bookOk, out reason))
            {
                return false;
            }

            return true;
        }

        private bool TryTradFiHaltForceClose(
            RuntimeOpenSlot runtimeSlot,
            BotTabSimple tab,
            SmartMoneyPaperPosition paper,
            Position livePosition,
            SmartMoneySignalRecord signal,
            SmartMoneyDirection direction,
            string uniqueComment)
        {
            if (runtimeSlot?.Slot == null || signal == null || !IsTradFiSignal(signal))
            {
                if (runtimeSlot?.Slot != null)
                {
                    runtimeSlot.Slot.TradFiHaltSinceUtc = DateTime.MinValue;
                }

                return false;
            }

            bool bookOk = TradFiTradabilityGate.IsTabBookOk(tab?.PriceBestBid ?? 0m, tab?.PriceBestAsk ?? 0m);
            DateTime now = DateTime.UtcNow;

            if (bookOk)
            {
                runtimeSlot.Slot.TradFiHaltSinceUtc = DateTime.MinValue;
                return false;
            }

            if (runtimeSlot.Slot.TradFiHaltSinceUtc.Year <= 1970)
            {
                runtimeSlot.Slot.TradFiHaltSinceUtc = now;
                SendNewLogMessage(
                    $"⚠️ TRADFI HALT {signal.Symbol}: пустой стакан/offline — ждём {_tradFiHaltForceCloseMin.ValueInt} мин, затем force-close",
                    LogMessageType.User);
                return false;
            }

            if (!SmartMoneyTradFiLogic.ShouldForceCloseOnHalt(
                    isTradFiOpen: true,
                    haltForceCloseEnabled: _tradFiHaltForceClose.ValueBool,
                    bookOk: false,
                    haltSinceUtc: runtimeSlot.Slot.TradFiHaltSinceUtc,
                    nowUtc: now,
                    haltForceCloseMinutes: _tradFiHaltForceCloseMin.ValueInt,
                    out string haltReason))
            {
                return false;
            }

            SendNewLogMessage($"🛑 TRADFI HALT FORCE-CLOSE {signal.Symbol}: {haltReason}", LogMessageType.User);

            if (paper != null)
            {
                decimal exitPrice = GetMarkPrice(tab, direction);
                if (exitPrice <= 0m)
                {
                    exitPrice = paper.EntryPrice;
                }

                ClosePaperPosition(tab, paper, exitPrice, haltReason);
                return true;
            }

            if (livePosition != null &&
                !SmartMoneyExitOrderLogic.IsCloseInProgress(runtimeSlot.Slot.CloseInProgressUtc))
            {
                decimal mark = GetMarkPrice(tab, direction);
                if (mark <= 0m)
                {
                    mark = livePosition.EntryPrice;
                }

                BeginLiveLimitClose(runtimeSlot, livePosition, direction, mark, haltReason);
                // Halt: сразу market fallback (стакан пуст — limit бессмысленен).
                ContinueLiveLimitClose(runtimeSlot, livePosition, forceMarket: true);
            }

            return true;
        }

        private HashSet<string> GetConfiguredExchangeSet()
        {
            return _exchangeIds
                .Take(GetActiveExchangeSlotCount())
                .Select(p => NormalizeExchangeId(p.ValueString))
                .Where(id => !string.IsNullOrEmpty(id))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        private string BuildExchangeFilterLabel()
        {
            return string.Join(
                ", ",
                _exchangeIds
                    .Take(GetActiveExchangeSlotCount())
                    .Select(p => p.ValueString.Trim())
                    .Where(v => !string.IsNullOrEmpty(v)));
        }

        private static string NormalizeExchangeId(string exchangeId) =>
            exchangeId?.Trim().ToLowerInvariant() ?? string.Empty;

        private decimal ResolveVolume(BotTabSimple tab)
        {
            if (tab?.Security == null)
            {
                return 0m;
            }

            bool useLotForContractCurrency = false;
            if (StartProgram == StartProgram.IsOsTrader)
            {
                IServerPermission serverPermission = ServerMaster.GetServerPermission(tab.Connector.ServerType);
                useLotForContractCurrency = serverPermission != null &&
                                            serverPermission.IsUseLotToCalculateProfit &&
                                            tab.Security.Lot > 1m;
            }

            decimal portfolioValue = 0m;
            if (_volumeType.ValueString == "Deposit percent")
            {
                Portfolio portfolio = tab.Portfolio;
                if (portfolio == null)
                {
                    return 0m;
                }

                if (string.Equals(_tradeAssetInPortfolio.ValueString, "Prime", StringComparison.OrdinalIgnoreCase))
                {
                    portfolioValue = portfolio.ValueCurrent;
                }
                else
                {
                    List<PositionOnBoard> positionOnBoard = portfolio.GetPositionOnBoard();
                    if (positionOnBoard != null)
                    {
                        for (int i = 0; i < positionOnBoard.Count; i++)
                        {
                            if (positionOnBoard[i].SecurityNameCode == _tradeAssetInPortfolio.ValueString)
                            {
                                portfolioValue = positionOnBoard[i].ValueCurrent;
                                break;
                            }
                        }
                    }
                }

                if (portfolioValue <= 0m &&
                    !(_usePaperTrading.ValueBool || tab.EmulatorIsOn))
                {
                    SendNewLogMessage(
                        "Can't found portfolio " + _tradeAssetInPortfolio.ValueString,
                        LogMessageType.Error);
                    return 0m;
                }
            }

            var request = new SmartMoneyVolumeRequest
            {
                VolumeType = _volumeType.ValueString,
                VolumeValue = _volumeValue.ValueDecimal,
                PriceBestAsk = tab.PriceBestAsk,
                PriceBestBid = tab.PriceBestBid,
                VolumeStep = tab.Security.VolumeStep,
                DecimalsVolume = tab.Security.DecimalsVolume,
                Lot = tab.Security.Lot,
                PortfolioValue = portfolioValue,
                UseLotForContractCurrency = useLotForContractCurrency,
                UsePriceStepCost = tab.Security.UsePriceStepCostToCalculateVolume == true,
                PriceStep = tab.Security.PriceStep,
                PriceStepCost = tab.Security.PriceStepCost,
                PaperFallback = _usePaperTrading.ValueBool || tab.EmulatorIsOn
            };

            return SmartMoneyVolumeLogic.ResolveVolume(request);
        }

        private static decimal GetEntryPrice(BotTabSimple tab, SmartMoneyDirection direction, decimal slippagePct)
        {
            decimal slip = slippagePct / 100m;
            return direction == SmartMoneyDirection.Long
                ? tab.PriceBestAsk * (1m + slip)
                : tab.PriceBestBid * (1m - slip);
        }

        private void RecordMarkSample(SmartMoneyOpenSlot slot, decimal mark)
        {
            if (slot == null || mark <= 0m)
            {
                return;
            }

            slot.MarkSamples ??= new SmartMoneyMarkSampleRing(240);
            slot.MarkSamples.Record(DateTime.UtcNow, mark, TimeSpan.FromMinutes(20));
        }

        private SmartMoneyDynamicStopResult ResolveDynamicStop(
            RuntimeOpenSlot runtimeSlot,
            BotTabSimple tab,
            SmartMoneyDirection direction,
            decimal entryPrice,
            decimal mark)
        {
            decimal fallback = _stopLossPct.ValueDecimal;
            var thesisCfg = new SmartMoneyDynamicStopConfig
            {
                EntryMinComposite = _minCompositeScore.ValueDecimal,
                ExitMinComposite = _smExitMinComposite.ValueDecimal,
                ExitDivFactor = _smExitDivFactor.ValueDecimal
            };
            SmartMoneyThesisState thesisOff = SmartMoneyDynamicStopLogic.ClassifyThesis(
                direction,
                _smExitEnabled.ValueBool,
                runtimeSlot.Slot.LiveSmMetricsReady,
                runtimeSlot.Slot.LiveLsRatioTop,
                runtimeSlot.Slot.LiveLsRatioAccounts,
                runtimeSlot.Slot.LiveCompositeScore,
                thesisCfg);
            if (!_dynamicStopEnabled.ValueBool)
            {
                return new SmartMoneyDynamicStopResult
                {
                    StopPct = fallback,
                    VolBasePct = fallback,
                    TpRPct = 0m,
                    Tp1TriggerPct = _tp1TriggerPct.ValueDecimal,
                    Tp2TrailPct = _tp2TrailingPct.ValueDecimal,
                    TakeProfitPct = _takeProfitPct.ValueDecimal,
                    Thesis = thesisOff,
                    VolArmed = false,
                    VolSource = "off"
                };
            }

            var config = new SmartMoneyDynamicStopConfig
            {
                AtrPeriod = _atrPeriod.ValueInt,
                AtrMult = _atrMult.ValueDecimal,
                VolMinPct = _dynStopMinPct.ValueDecimal,
                VolMaxPct = _dynStopMaxPct.ValueDecimal,
                HardMinPct = 1.0m,
                HardMaxPct = _dynStopHardCapPct.ValueDecimal,
                OiWidenMax = _oiWidenMax.ValueDecimal,
                FadeMult = _fadeStopMult.ValueDecimal,
                Tp1RMultiple = _tp1RMultiple.ValueDecimal,
                Tp2TrailRMultiple = _tp2TrailRMultiple.ValueDecimal,
                EntryMinComposite = _minCompositeScore.ValueDecimal,
                ExitMinComposite = _smExitMinComposite.ValueDecimal,
                ExitDivFactor = _smExitDivFactor.ValueDecimal
            };

            SmartMoneyOpenSlot slot = runtimeSlot.Slot;
            SmartMoneyThesisState thesis = SmartMoneyDynamicStopLogic.ClassifyThesis(
                direction,
                _smExitEnabled.ValueBool,
                slot.LiveSmMetricsReady,
                slot.LiveLsRatioTop,
                slot.LiveLsRatioAccounts,
                slot.LiveCompositeScore,
                config);

            decimal? atrPct = TryGetAtrPctFromTab(tab, config.AtrPeriod);
            decimal? realized = null;
            if (slot.MarkSamples != null &&
                slot.MarkSamples.TryGetRangePct(
                    entryPrice,
                    DateTime.UtcNow,
                    TimeSpan.FromMinutes(config.MarkWindowMinutes),
                    config.MinMarkSamples,
                    out decimal rangePct))
            {
                realized = rangePct;
            }

            decimal? liveOi = slot.LiveSmMetricsReady ? slot.LiveOiChange24hPct : (decimal?)null;
            SmartMoneyDynamicStopResult result = SmartMoneyDynamicStopLogic.Resolve(
                atrPct,
                realized,
                fallback,
                slot.VolBaseStopPct,
                thesis,
                liveOi,
                _scaleTpWithStop.ValueBool,
                _tp1TriggerPct.ValueDecimal,
                _tp2TrailingPct.ValueDecimal,
                _takeProfitPct.ValueDecimal,
                config);

            slot.VolBaseStopPct = result.VolBasePct;
            if (result.TpRPct > 0m)
            {
                slot.TpRPct = result.TpRPct;
            }

            MaybeLogDynamicStop(slot, result, mark);
            return result;
        }

        private bool TryBlockAtrEntryRegime(BotTabSimple tab, SmartMoneySignalRecord signal)
        {
            if (!_atrEntryFilterEnabled.ValueBool)
            {
                return false;
            }

            int period = _atrPeriod.ValueInt;
            int medianWindow = _atrMedianWindow.ValueInt;
            int need = period + medianWindow;
            if (!TryGetAtrRegimeFromTab(
                    tab,
                    period,
                    medianWindow,
                    out decimal atrPct,
                    out decimal medianPct,
                    out int candleCount))
            {
                MaybeLogAtrRegime(signal, SmartMoneyAtrRegimeLogic.FormatFailOpen(candleCount, need));
                return false;
            }

            if (!SmartMoneyAtrRegimeLogic.ShouldBlockEntry(
                    atrPct,
                    medianPct,
                    _atrEntryMaxRatio.ValueDecimal,
                    out string reason))
            {
                decimal ratio = medianPct > 0m ? atrPct / medianPct : 0m;
                MaybeLogAtrRegime(signal, SmartMoneyAtrRegimeLogic.FormatPass(atrPct, medianPct, ratio));
                return false;
            }

            SendNewLogMessage(
                $"⛔ SmartMoney entry blocked: {signal?.Symbol} @ {signal?.ExchangeId} — {reason}",
                LogMessageType.System);
            NotifySmartMoneyTelegram(
                SmartMoneyTelegramEventKind.EntryBlocked,
                SmartMoneyTelegramMessages.FormatEntryBlocked(signal?.Symbol ?? string.Empty, reason));
            ResetConfirmForSignal(signal);
            return true;
        }

        private void MaybeLogAtrRegime(SmartMoneySignalRecord signal, string message)
        {
            if (signal == null || string.IsNullOrWhiteSpace(message))
            {
                return;
            }

            string signalKey = SmartMoneyConfirmLogic.BuildSignalKey(signal);
            if (string.IsNullOrEmpty(signalKey))
            {
                return;
            }

            lock (_sync)
            {
                if (_lastAtrRegimeLogKeys.TryGetValue(signalKey, out string prev) &&
                    string.Equals(prev, message, StringComparison.Ordinal))
                {
                    return;
                }

                _lastAtrRegimeLogKeys[signalKey] = message;
            }

            SendNewLogMessage(
                $"🔬 SmartMoney {message}: {signal.Symbol} @ {signal.ExchangeId}",
                LogMessageType.System);
        }

        private static bool TryGetAtrRegimeFromTab(
            BotTabSimple tab,
            int period,
            int medianWindow,
            out decimal atrPct,
            out decimal medianPct,
            out int candleCount)
        {
            atrPct = 0m;
            medianPct = 0m;
            candleCount = 0;
            if (tab == null)
            {
                return false;
            }

            List<Candle> candles;
            try
            {
                candles = tab.CandlesFinishedOnly;
            }
            catch
            {
                return false;
            }

            candleCount = candles?.Count ?? 0;
            int need = period + medianWindow;
            if (candles == null || candles.Count < need)
            {
                return false;
            }

            int n = candles.Count;
            var highs = new decimal[n];
            var lows = new decimal[n];
            var closes = new decimal[n];
            for (int i = 0; i < n; i++)
            {
                Candle c = candles[i];
                if (c == null)
                {
                    return false;
                }

                highs[i] = c.High;
                lows[i] = c.Low;
                closes[i] = c.Close;
            }

            return SmartMoneyAtrRegimeLogic.TryCalculateAtrAndMedian(
                highs,
                lows,
                closes,
                period,
                medianWindow,
                out atrPct,
                out medianPct);
        }

        private static decimal? TryGetAtrPctFromTab(BotTabSimple tab, int period)
        {
            if (tab == null)
            {
                return null;
            }

            List<Candle> candles;
            try
            {
                candles = tab.CandlesFinishedOnly;
            }
            catch
            {
                return null;
            }

            if (candles == null || candles.Count < period + 1)
            {
                return null;
            }

            int n = candles.Count;
            int take = period + 1;
            int start = n - take;
            var highs = new decimal[take];
            var lows = new decimal[take];
            var closes = new decimal[take];
            for (int i = 0; i < take; i++)
            {
                Candle c = candles[start + i];
                if (c == null)
                {
                    return null;
                }

                highs[i] = c.High;
                lows[i] = c.Low;
                closes[i] = c.Close;
            }

            return SmartMoneyDynamicStopLogic.TryCalculateAtrPct(highs, lows, closes, period, out decimal atrPct)
                ? atrPct
                : (decimal?)null;
        }

        private void MaybeLogDynamicStop(SmartMoneyOpenSlot slot, SmartMoneyDynamicStopResult result, decimal mark)
        {
            if (slot == null || result == null)
            {
                return;
            }

            decimal prev = slot.LastLoggedStopPct;
            if (prev > 0m && Math.Abs(result.StopPct - prev) < 0.3m)
            {
                return;
            }

            slot.LastLoggedStopPct = result.StopPct;
            string symbol = slot.Signal?.Symbol ?? slot.Paper?.Symbol ?? "?";
            SendNewLogMessage(
                $"SmartMoney dynamic stop {symbol} stop={result.StopPct:F2}% base={result.VolBasePct:F2}% " +
                $"thesis={result.Thesis} src={result.VolSource} armed={result.VolArmed} mark={mark:G6}",
                LogMessageType.System);
        }

        private static decimal GetMarkPrice(BotTabSimple tab, SmartMoneyDirection direction)
        {
            return direction == SmartMoneyDirection.Long ? tab.PriceBestBid : tab.PriceBestAsk;
        }

        private static SmartMoneyDirection ParseDirection(string direction)
        {
            return string.Equals(direction, "Short", StringComparison.OrdinalIgnoreCase)
                ? SmartMoneyDirection.Short
                : SmartMoneyDirection.Long;
        }

        private void TryRestoreReentryCooldowns()
        {
            if (string.IsNullOrWhiteSpace(_botInstanceName))
            {
                return;
            }

            SmartMoneyReentryStore.TryLoad(_reentryBlockedUntilByCoin, _botInstanceName);
            SmartMoneyReentryGuard.Prune(_reentryBlockedUntilByCoin, DateTime.UtcNow);
            PersistReentryCooldowns();
            if (_reentryBlockedUntilByCoin.Count > 0)
            {
                SendNewLogMessage(
                    $"♻️ SmartMoney reentry cooldown restored: {_reentryBlockedUntilByCoin.Count} key(s)",
                    LogMessageType.System);
            }
        }

        private void PersistReentryCooldowns()
        {
            if (string.IsNullOrWhiteSpace(_botInstanceName))
            {
                return;
            }

            SmartMoneyReentryStore.TrySave(_reentryBlockedUntilByCoin, _botInstanceName);
        }

        private void TryRestoreAllOpenPaperPositions()
        {
            if (!_usePaperTrading.ValueBool || string.IsNullOrWhiteSpace(_botInstanceName))
            {
                return;
            }

            if (!SmartMoneyOpenPositionStore.TryLoadAll(
                    _botInstanceName,
                    out List<SmartMoneyPaperPosition> papers,
                    out List<decimal> peakPnlValues))
            {
                return;
            }

            int restored = 0;
            for (int i = 0; i < papers.Count; i++)
            {
                SmartMoneyPaperPosition paper = papers[i];
                decimal peakPnl = i < peakPnlValues.Count ? peakPnlValues[i] : 0m;
                if (paper == null || string.IsNullOrWhiteSpace(paper.UniqueComment))
                {
                    continue;
                }

                if (SmartMoneyLiveOpenStoreLogic.ShouldSkipPaperRestore(paper.IsLive))
                {
                    continue;
                }

                if (SmartMoneyTradeHistoryStore.IsUniqueCommentArchived(paper.UniqueComment))
                {
                    SmartMoneyOpenPositionStore.TryRemove(_botInstanceName, paper.UniqueComment);
                    continue;
                }

                if (ApplyRestoredPaperPosition(paper, peakPnl))
                {
                    restored++;
                    continue;
                }

                lock (_sync)
                {
                    _pendingRestoreComments.Add(paper.UniqueComment);
                }

                SendNewLogMessage(
                    $"♻️ SmartMoney open pending restore: {paper.Symbol} @ {paper.ExchangeId} (ожидание screener tab)",
                    LogMessageType.System);
            }

            if (restored > 0)
            {
                SendNewLogMessage($"♻️ SmartMoney paper restored: {restored} position(s)", LogMessageType.System);
            }
        }

        private void TryRestorePendingOpenPositions()
        {
            if (!_usePaperTrading.ValueBool || string.IsNullOrWhiteSpace(_botInstanceName))
            {
                return;
            }

            List<string> pendingComments;
            lock (_sync)
            {
                pendingComments = _pendingRestoreComments.ToList();
            }

            if (pendingComments.Count == 0)
            {
                return;
            }

            if (!SmartMoneyOpenPositionStore.TryLoadAll(
                    _botInstanceName,
                    out List<SmartMoneyPaperPosition> papers,
                    out List<decimal> peakPnlValues))
            {
                lock (_sync)
                {
                    _pendingRestoreComments.Clear();
                }

                return;
            }

            for (int i = 0; i < papers.Count; i++)
            {
                SmartMoneyPaperPosition paper = papers[i];
                if (paper == null || string.IsNullOrWhiteSpace(paper.UniqueComment))
                {
                    continue;
                }

                if (SmartMoneyLiveOpenStoreLogic.ShouldSkipPaperRestore(paper.IsLive))
                {
                    continue;
                }

                if (!pendingComments.Contains(paper.UniqueComment, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (SmartMoneyTradeHistoryStore.IsUniqueCommentArchived(paper.UniqueComment))
                {
                    SmartMoneyOpenPositionStore.TryRemove(_botInstanceName, paper.UniqueComment);
                    lock (_sync)
                    {
                        _pendingRestoreComments.Remove(paper.UniqueComment);
                    }

                    continue;
                }

                decimal peakPnl = i < peakPnlValues.Count ? peakPnlValues[i] : 0m;
                if (ApplyRestoredPaperPosition(paper, peakPnl))
                {
                    SendNewLogMessage(
                        $"♻️ SmartMoney paper restored: {paper.Symbol} {(paper.Direction == SmartMoneyDirection.Short ? "Short" : "Long")}",
                        LogMessageType.System);
                }
            }
        }

        private bool ApplyRestoredPaperPosition(SmartMoneyPaperPosition paper, decimal peakPnlPct)
        {
            if (paper == null)
            {
                return false;
            }

            BotTabSimple tab = ResolveTab(paper.Symbol, paper.ExchangeId);
            if (tab == null)
            {
                return false;
            }

            SmartMoneySignalRecord signal = paper.EntrySignal ?? new SmartMoneySignalRecord
            {
                Symbol = paper.Symbol,
                ExchangeId = paper.ExchangeId,
                Direction = paper.Direction == SmartMoneyDirection.Short ? "Short" : "Long",
                CompositeScore = paper.CompositeScoreAtEntry,
                DivScore = paper.DivScoreAtEntry
            };

            int exchangeIndex = ResolveExchangeIndex(paper.ExchangeId);
            var runtimeSlot = new RuntimeOpenSlot
            {
                Tab = tab,
                Slot = new SmartMoneyOpenSlot
                {
                    UniqueComment = paper.UniqueComment,
                    Signal = signal,
                    Paper = paper,
                    ExchangeIndex = exchangeIndex,
                    EntryUtc = paper.EntryUtc,
                    PeakPnlPct = peakPnlPct,
                    InitialVolume = paper.InitialVolume > 0m ? paper.InitialVolume : paper.Volume,
                    Tp1Done = paper.Tp1Done,
                    VolBaseStopPct = paper.VolBaseStopPct,
                    TpRPct = paper.TpRPct,
                    ChopClockUtc = paper.ChopClockUtc
                }
            };

            lock (_sync)
            {
                if (_openSlots.Any(s =>
                        string.Equals(s.Slot?.UniqueComment, paper.UniqueComment, StringComparison.OrdinalIgnoreCase)))
                {
                    _pendingRestoreComments.Remove(paper.UniqueComment);
                    return true;
                }

                _openSlots.Add(runtimeSlot);
                _pendingRestoreComments.Remove(paper.UniqueComment);
            }

            return true;
        }

        private void TryLogMissingTab(string symbol, string exchangeId)
        {
            string key = $"{symbol}@{NormalizeExchangeId(exchangeId)}";
            if (string.IsNullOrWhiteSpace(symbol) || !_loggedMissingTabSymbols.Add(key))
            {
                return;
            }

            SendNewLogMessage($"⚠️ SmartMoney: вкладка не найдена для {symbol} @ {exchangeId}", LogMessageType.System);
        }

        private static List<(decimal Price, decimal Volume)> ToAskLevels(MarketDepth depth)
        {
            if (depth?.Asks == null)
            {
                return null;
            }

            var levels = new List<(decimal Price, decimal Volume)>(depth.Asks.Count);
            foreach (var level in depth.Asks)
            {
                levels.Add(((decimal)level.Price, (decimal)level.Ask));
            }

            return levels;
        }

        private static List<(decimal Price, decimal Volume)> ToBidLevels(MarketDepth depth)
        {
            if (depth?.Bids == null)
            {
                return null;
            }

            var levels = new List<(decimal Price, decimal Volume)>(depth.Bids.Count);
            foreach (var level in depth.Bids)
            {
                levels.Add(((decimal)level.Price, (decimal)level.Bid));
            }

            return levels;
        }

        private static string DefaultExchangeId(int index)
        {
            return index switch
            {
                0 => "binance",
                1 => "bybit",
                2 => "okx",
                3 => "bitget",
                4 => "binance",
                5 => "bybit",
                6 => "okx",
                _ => "bitget"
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

        private void DeleteBot()
        {
            _isDisposed = true;
            DeleteEvent -= DeleteBot;
            ParametrsChangeByUser -= OnParametersChangedByUser;
            _refetchCts?.Cancel();
            _refetchCts?.Dispose();
            _refetchCts = null;
            _pollTimer?.Dispose();
            _pollTimer = null;
            _loggedMissingTabSymbols.Clear();
            _sessionExcludedCoinKeys.Clear();
            _lastReloadSecuritiesUtc.Clear();
            _lastCloseRepriceUtc.Clear();
            _lastOfflineCloseWarnUtc.Clear();
            _reentryBlockedUntilByCoin.Clear();
            _lastConfirmLogKeys.Clear();
            _lastConfirmReadyLogKeys.Clear();
            _lastConfirmProgressLogUtc = DateTime.MinValue;
            _lastLiveKeepSlotLogUtc = DateTime.MinValue;
            _lastAtrRegimeLogKeys.Clear();
            lock (_sync)
            {
                _confirmStates.Clear();
                _openSlots.Clear();
                _refetchQueue.Clear();
                _smExitMetricsQueue.Clear();
                _smExitMetricsQueued.Clear();
                _pendingRestoreComments.Clear();
            }

            _ui.DisposeUi();
            _smartMoneyTelegram.Dispose();
            _screeners.Clear();
        }

        public override string GetNameStrategyType() => SmartMoneyDivergenceVersion.ExecutorBotName;
    }
}
