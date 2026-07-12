/**
 * SmartMoneyDivergenceExecutorBot — reader: smart_money_signals.csv → single-leg perp.
 */
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OsEngine;
using OsEngine.Entity;
using OsEngine.Logging;
using OsEngine.OsTrader.Panels;
using OsEngine.OsTrader.Panels.Attributes;
using OsEngine.OsTrader.Panels.Tab;
using OsEngine.Robots.Arbitrage.FundingSignals;

namespace OsEngine.Robots.Arbitrage
{
    [Bot("SmartMoneyDivergenceExecutorBot")]
    public class SmartMoneyDivergenceExecutorBot : BotPanel
    {
        private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);
        private const string PositionCommentPrefix = "SmartMoneyDiv";
        private const int SmTgExtraRecipientSlots = 3;

        private BotTabScreener _screener;
        private StrategyParameterString _regime;
        private StrategyParameterBool _usePaperTrading;
        private StrategyParameterBool _refetchLsBeforeEntry;
        private StrategyParameterString _signalsPath;
        private StrategyParameterString _exchangeId;
        private StrategyParameterDecimal _minCompositeScore;
        private StrategyParameterInt _maxSignalAgeMin;
        private StrategyParameterInt _confirmCycles;
        private StrategyParameterInt _reentryCooldownMin;
        private StrategyParameterInt _apiRequestDelayMs;
        private StrategyParameterDecimal _stopLossPct;
        private StrategyParameterDecimal _takeProfitPct;
        private StrategyParameterDecimal _trailingStopPct;
        private StrategyParameterBool _fundingFlipExit;
        private StrategyParameterInt _maxHoldHours;
        private StrategyParameterDecimal _slippagePct;
        private StrategyParameterString _volumeType;
        private StrategyParameterDecimal _volumeValue;
        private StrategyParameterBool _smTgEnabled;
        private StrategyParameterString _smTgBotToken;
        private StrategyParameterString _smTgChatId;
        private StrategyParameterString _smTgLevel;
        private readonly List<StrategyParameterString> _smTgExtraChatIds = new List<StrategyParameterString>();
        private readonly List<StrategyParameterString> _smTgExtraLevels = new List<StrategyParameterString>();

        private readonly SmartMoneyTelegramNotifier _smartMoneyTelegram = new SmartMoneyTelegramNotifier();
        private System.Threading.Timer _pollTimer;
        private readonly object _sync = new object();
        private readonly Dictionary<string, DateTime> _reentryBlockedUntilByCoin = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private readonly SmartMoneyConfirmState _confirmState = new SmartMoneyConfirmState();
        private readonly SmartMoneyDivergenceExecutorUi _ui;
        private readonly string _botInstanceName;
        private readonly HashSet<string> _loggedMissingTabSymbols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private string _lastLoggedFingerprint = string.Empty;
        private string _lastConfirmLogKey = string.Empty;
        private string _lastConfirmReadyLogKey = string.Empty;
        private bool _hasPendingOpenRestore;
        private SmartMoneySignalRecord _activeSignal;
        private Position _activePosition;
        private SmartMoneyPaperPosition _paperPosition;
        private BotTabSimple _activeTab;
        private string _activeUniqueComment = string.Empty;
        private DateTime _entryUtc = DateTime.MinValue;
        private decimal _peakPnlPct;
        private volatile bool _entryInProgress;
        private bool _isDisposed;

        internal StrategyParameterBool UsePaperTrading => _usePaperTrading;

        public SmartMoneyDivergenceExecutorBot(string name, StartProgram startProgram) : base(name, startProgram)
        {
            if (startProgram is StartProgram.IsOsOptimizer or StartProgram.IsTester)
            {
                return;
            }

            TabCreate(BotTabType.Screener);
            _screener = TabsScreener[0];
            _botInstanceName = name ?? string.Empty;
            _ui = new SmartMoneyDivergenceExecutorUi(this);

            _regime = CreateParameter("Regime", "Off", new[] { "Off", "On", "OnlyClose" }, "Settings");
            _usePaperTrading = CreateParameter("Paper Trading", true, "Settings");
            _refetchLsBeforeEntry = CreateParameter("Re-fetch L/S Before Entry", true, "Open Filters");
            _signalsPath = CreateParameter(
                "Signals Path",
                @"C:\FundingArbitrageSignalsBot\data\signals\smart_money_signals.csv",
                "Settings");
            _exchangeId = CreateParameter("Exchange Id", "binance", "Settings");
            _minCompositeScore = CreateParameter("Min Composite Score", 0.45m, 0.1m, 1m, 0.05m, "Open Filters");
            _maxSignalAgeMin = CreateParameter("Max Signal Age (min)", 10, 1, 120, 1, "Open Filters");
            _confirmCycles = CreateParameter("Confirm Cycles", 2, 1, 5, 1, "Open Filters");
            _reentryCooldownMin = CreateParameter("Reentry Cooldown (min)", 60, 0, 480, 5, "Open Filters");
            _apiRequestDelayMs = CreateParameter("API Request Delay (ms)", 300, 0, 5000, 50, "Open Filters");
            _slippagePct = CreateParameter("Slippage %", 0.05m, 0m, 2m, 0.01m, "Open Filters");
            _stopLossPct = CreateParameter("Stop Loss %", 2m, 0.1m, 20m, 0.1m, "Exit");
            _takeProfitPct = CreateParameter("Take Profit %", 4m, 0.1m, 50m, 0.1m, "Exit");
            _trailingStopPct = CreateParameter("Trailing Stop %", 0m, 0m, 20m, 0.1m, "Exit");
            _fundingFlipExit = CreateParameter("Funding Flip Exit", false, "Exit");
            _maxHoldHours = CreateParameter("Max Hold (hours)", 48, 1, 240, 1, "Exit");
            _volumeType = CreateParameter(
                "Volume type",
                "Deposit percent",
                new[] { "Contracts", "Contract currency", "Deposit percent" },
                "Volume");
            _volumeValue = CreateParameter("Volume", 1m, 0.01m, 100m, 0.01m, "Volume");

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

            SendNewLogMessage(
                $"✅ {SmartMoneyDivergenceVersion.ExecutorBotName} v{SmartMoneyDivergenceVersion.ExecutorVersion} инициализирован",
                LogMessageType.System);
            ParametrsChangeByUser += OnParametersChangedByUser;
            ConfigureSmartMoneyTelegram();
            TryRestoreOpenPaperPosition();
            DeleteEvent += DeleteBot;
            _pollTimer = new System.Threading.Timer(_ => PollTick(), null, PollInterval, PollInterval);
        }

        internal SmartMoneyPaperPosition GetPaperPositionSnapshot()
        {
            lock (_sync)
            {
                return _paperPosition;
            }
        }

        internal decimal GetPaperPnlPctSnapshot()
        {
            lock (_sync)
            {
                if (_paperPosition == null || _activeTab == null)
                {
                    return 0m;
                }

                decimal mark = GetMarkPrice(_activeTab, _paperPosition.Direction);
                return SmartMoneyPnlLogic.CalculatePnlPct(_paperPosition.Direction, _paperPosition.EntryPrice, mark);
            }
        }

        internal SmartMoneyPnlReportResult BuildPnlReportSnapshot()
        {
            SmartMoneyPnlOpenDealSnapshot openDeal = BuildOpenDealSnapshot();
            return SmartMoneyPnlReportCollector.Build(SmartMoneyTradeHistoryStore.ReadAll(), openDeal);
        }

        internal SmartMoneyExecutorStatusSnapshot GetStatusSnapshot()
        {
            DateTime now = DateTime.UtcNow;
            var records = SmartMoneySignalCsvParser.ParseFile(_signalsPath.ValueString);
            string exchange = _exchangeId.ValueString.Trim();
            int filtered = records.Count(r =>
                string.Equals(r.ExchangeId, exchange, StringComparison.OrdinalIgnoreCase));

            lock (_sync)
            {
                return new SmartMoneyExecutorStatusSnapshot
                {
                    Regime = _regime.ValueString,
                    IsPaper = _usePaperTrading.ValueBool,
                    HasOpenPosition = _paperPosition != null || _activePosition != null,
                    OpenSymbol = _paperPosition?.Symbol ?? _activeSignal?.Symbol ?? string.Empty,
                    OpenDirection = _paperPosition != null
                        ? (_paperPosition.Direction == SmartMoneyDirection.Short ? "Short" : "Long")
                        : _activeSignal?.Direction ?? string.Empty,
                    ConfirmCycles = _confirmState.CycleCount,
                    ConfirmRequired = Math.Max(_confirmCycles.ValueInt, 1),
                    ConfirmKey = _confirmState.SignalKey ?? string.Empty,
                    SignalCount = records.Count,
                    FilteredSignalCount = filtered,
                    LastFingerprint = SmartMoneySignalCsvParser.BuildFingerprint(records),
                    ReentryBlockedCount = _reentryBlockedUntilByCoin.Count,
                    EntryInProgress = _entryInProgress,
                    ExchangeFilter = exchange
                };
            }
        }

        internal List<SmartMoneySignalUiRow> GetSignalRowsSnapshot()
        {
            DateTime now = DateTime.UtcNow;
            var records = SmartMoneySignalCsvParser.ParseFile(_signalsPath.ValueString);
            SmartMoneyConfirmState confirm;
            string openSymbol;
            lock (_sync)
            {
                confirm = new SmartMoneyConfirmState
                {
                    SignalKey = _confirmState.SignalKey,
                    CycleCount = _confirmState.CycleCount,
                    LastSeenUtc = _confirmState.LastSeenUtc
                };
                openSymbol = _paperPosition?.Symbol ?? _activeSignal?.Symbol ?? string.Empty;
            }

            return SmartMoneySignalsUiLogic.BuildRows(
                records,
                _exchangeId.ValueString,
                _minCompositeScore.ValueDecimal,
                now,
                confirm,
                Math.Max(_confirmCycles.ValueInt, 1),
                openSymbol);
        }

        private SmartMoneyPnlOpenDealSnapshot BuildOpenDealSnapshot()
        {
            lock (_sync)
            {
                if (_paperPosition != null)
                {
                    decimal mark = _activeTab != null
                        ? GetMarkPrice(_activeTab, _paperPosition.Direction)
                        : _paperPosition.EntryPrice;
                    return new SmartMoneyPnlOpenDealSnapshot
                    {
                        UniqueComment = _paperPosition.UniqueComment,
                        Symbol = _paperPosition.Symbol,
                        ExchangeId = _paperPosition.ExchangeId,
                        Direction = _paperPosition.Direction == SmartMoneyDirection.Short ? "Short" : "Long",
                        OpenTimeUtc = _paperPosition.EntryUtc,
                        Volume = _paperPosition.Volume,
                        EntryPrice = _paperPosition.EntryPrice,
                        MarkPrice = mark,
                        CompositeAtEntry = _paperPosition.CompositeScoreAtEntry,
                        IsPaper = true
                    };
                }

                if (_activePosition != null &&
                    _activePosition.State == PositionStateType.Open &&
                    _activeSignal != null)
                {
                    SmartMoneyDirection dir = ParseDirection(_activeSignal.Direction);
                    decimal mark = _activeTab != null
                        ? GetMarkPrice(_activeTab, dir)
                        : _activePosition.EntryPrice;
                    return new SmartMoneyPnlOpenDealSnapshot
                    {
                        UniqueComment = _activeUniqueComment,
                        Symbol = _activeSignal.Symbol,
                        ExchangeId = _activeSignal.ExchangeId,
                        Direction = _activeSignal.Direction,
                        OpenTimeUtc = _entryUtc,
                        Volume = _activePosition.OpenVolume,
                        EntryPrice = _activePosition.EntryPrice,
                        MarkPrice = mark,
                        CompositeAtEntry = _activeSignal.CompositeScore,
                        IsPaper = false
                    };
                }
            }

            return null;
        }

        private void PollTick()
        {
            if (_isDisposed)
            {
                return;
            }

            try
            {
                DateTime now = DateTime.UtcNow;
                SmartMoneyReentryGuard.Prune(_reentryBlockedUntilByCoin, now);

                if (HasOpenPosition())
                {
                    TryManageExit();
                }
                else if (_regime.ValueString == "On")
                {
                    TryEvaluateEntry(now);
                }

                _ui.UpdateAllTables();
            }
            catch (Exception ex)
            {
                SendNewLogMessage($"⚠️ SmartMoney executor: {ex.Message}", LogMessageType.Error);
            }
        }

        private bool HasOpenPosition()
        {
            lock (_sync)
            {
                return _paperPosition != null || _activePosition != null || _hasPendingOpenRestore;
            }
        }

        private void TryEvaluateEntry(DateTime now)
        {
            if (_entryInProgress)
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

            SmartMoneySignalRecord best = records
                .Where(r =>
                    r.ValidUntilUtc.ToUniversalTime() > now &&
                    string.Equals(r.ExchangeId, _exchangeId.ValueString.Trim(), StringComparison.OrdinalIgnoreCase) &&
                    r.CompositeScore >= _minCompositeScore.ValueDecimal)
                .OrderByDescending(r => r.CompositeScore)
                .FirstOrDefault();

            if (best == null)
            {
                SmartMoneyConfirmLogic.Reset(_confirmState);
                return;
            }

            if (!SmartMoneyEntryValidationLogic.IsSignalFresh(best, now, _maxSignalAgeMin.ValueInt))
            {
                SmartMoneyConfirmLogic.Reset(_confirmState);
                return;
            }

            if (SmartMoneyReentryGuard.IsBlocked(_reentryBlockedUntilByCoin, best.Symbol, now, out _))
            {
                return;
            }

            string signalKey = SmartMoneyConfirmLogic.BuildSignalKey(best);
            int cycles = SmartMoneyConfirmLogic.RegisterCycle(_confirmState, signalKey, now);
            int required = Math.Max(_confirmCycles.ValueInt, 1);
            if (cycles < required)
            {
                LogConfirmProgress(signalKey, cycles, required);
                return;
            }

            LogConfirmReady(signalKey, cycles, required);

            if (_refetchLsBeforeEntry.ValueBool)
            {
                _entryInProgress = true;
                _ = RunRefetchAndOpenAsync(best);
                return;
            }

            TryOpenWithSignal(best, now);
        }

        private void LogConfirmProgress(string signalKey, int cycles, int required)
        {
            string logKey = $"{signalKey}:{cycles}";
            if (string.Equals(_lastConfirmLogKey, logKey, StringComparison.Ordinal))
            {
                return;
            }

            _lastConfirmLogKey = logKey;
            SendNewLogMessage($"⏳ SmartMoney confirm {cycles}/{required}", LogMessageType.System);
            NotifySmartMoneyTelegram(
                SmartMoneyTelegramEventKind.ConfirmProgress,
                SmartMoneyTelegramMessages.FormatConfirmProgress(cycles, required));
        }

        private void LogConfirmReady(string signalKey, int cycles, int required)
        {
            string logKey = $"{signalKey}:ready:{cycles}/{required}";
            if (string.Equals(_lastConfirmReadyLogKey, logKey, StringComparison.Ordinal))
            {
                return;
            }

            _lastConfirmReadyLogKey = logKey;
            SendNewLogMessage($"⏳ SmartMoney confirm {cycles}/{required}", LogMessageType.System);
            NotifySmartMoneyTelegram(
                SmartMoneyTelegramEventKind.ConfirmProgress,
                SmartMoneyTelegramMessages.FormatConfirmProgress(cycles, required));
        }

        private async Task RunRefetchAndOpenAsync(SmartMoneySignalRecord csvSignal)
        {
            try
            {
                if (_isDisposed || csvSignal == null)
                {
                    return;
                }

                string exchangeId = csvSignal.ExchangeId.Trim().ToLowerInvariant();
                var options = new FundingRestFetchOptions
                {
                    FetchMarketMetrics = true,
                    ValidateTradableInstruments = false,
                    RequestDelayMs = _apiRequestDelayMs.ValueInt
                };

                FundingRestFetchResult fetchResult = await FundingRestFetcher.FetchAllExchangesAsync(
                    new[] { exchangeId },
                    new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase) { { exchangeId, 0m } },
                    new[] { csvSignal.Symbol },
                    options,
                    CancellationToken.None).ConfigureAwait(false);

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
                    new SmartMoneyDivergenceConfig(),
                    _minCompositeScore.ValueDecimal,
                    DateTime.UtcNow,
                    _maxSignalAgeMin.ValueInt);

                if (!validation.IsValid)
                {
                    SendNewLogMessage($"⛔ SmartMoney entry blocked: {validation.BlockReason}", LogMessageType.System);
                    NotifySmartMoneyTelegram(
                        SmartMoneyTelegramEventKind.EntryBlocked,
                        SmartMoneyTelegramMessages.FormatEntryBlocked(csvSignal.Symbol, validation.BlockReason));
                    SmartMoneyConfirmLogic.Reset(_confirmState);
                    return;
                }

                TryOpenWithSignal(validation.LiveSignal ?? csvSignal, DateTime.UtcNow);
            }
            catch (Exception ex)
            {
                if (!_isDisposed)
                {
                    SendNewLogMessage($"⚠️ SmartMoney L/S re-fetch: {ex.Message}", LogMessageType.Error);
                }
            }
            finally
            {
                _entryInProgress = false;
            }
        }

        private void TryOpenWithSignal(SmartMoneySignalRecord signal, DateTime now)
        {
            if (signal == null)
            {
                return;
            }

            if (TryRestorePendingOpenPosition())
            {
                return;
            }

            if (HasOpenPosition())
            {
                return;
            }

            BotTabSimple tab = ResolveTab(signal.Symbol);
            if (tab == null)
            {
                TryLogMissingTab(signal.Symbol);
                return;
            }

            if (!IsTabReadyForEntry(tab))
            {
                return;
            }

            decimal volume = ResolveVolume(tab);
            if (volume <= 0m)
            {
                return;
            }

            SmartMoneyDirection direction = ParseDirection(signal.Direction);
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

            lock (_sync)
            {
                _activeSignal = signal;
                _entryUtc = now;
                _activePosition = pos;
                _activeTab = tab;
                _paperPosition = null;
                _activeUniqueComment = comment;
                _peakPnlPct = 0m;
            }

            SmartMoneyConfirmLogic.Reset(_confirmState);
            _lastConfirmLogKey = string.Empty;
            _lastConfirmReadyLogKey = string.Empty;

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
                EntryUtc = now,
                EntrySignal = signal,
                CompositeScoreAtEntry = signal.CompositeScore,
                DivScoreAtEntry = signal.DivScore
            };

            lock (_sync)
            {
                _paperPosition = paper;
                _activeSignal = signal;
                _entryUtc = now;
                _activeTab = tab;
                _activePosition = null;
                _activeUniqueComment = comment;
                _peakPnlPct = 0m;
            }

            SmartMoneyConfirmLogic.Reset(_confirmState);
            _lastConfirmLogKey = string.Empty;
            _lastConfirmReadyLogKey = string.Empty;

            SmartMoneyOpenPositionStore.TrySave(paper, _peakPnlPct, _botInstanceName);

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

        private void TryManageExit()
        {
            SmartMoneyPaperPosition paper;
            Position livePosition;
            SmartMoneySignalRecord signal;
            BotTabSimple tab;
            SmartMoneyDirection direction;
            decimal entryPrice;
            decimal volume;
            DateTime entryUtc;
            string uniqueComment;

            lock (_sync)
            {
                paper = _paperPosition;
                livePosition = _activePosition;
                signal = _activeSignal;
                tab = _activeTab;
                direction = paper?.Direction ?? ParseDirection(signal?.Direction);
                entryPrice = paper?.EntryPrice ?? livePosition?.EntryPrice ?? 0m;
                volume = paper?.Volume ?? livePosition?.OpenVolume ?? 0m;
                entryUtc = paper?.EntryUtc ?? _entryUtc;
                uniqueComment = paper?.UniqueComment ?? _activeUniqueComment;
            }

            if (paper == null && (livePosition == null || livePosition.State != PositionStateType.Open))
            {
                if (paper == null && livePosition == null && TryRestorePendingOpenPosition())
                {
                    return;
                }

                bool pendingRestore;
                lock (_sync)
                {
                    pendingRestore = _hasPendingOpenRestore;
                }

                if (pendingRestore)
                {
                    return;
                }

                ClearOpenState(null);
                return;
            }

            tab ??= ResolveTab(signal?.Symbol);
            if (tab == null)
            {
                return;
            }

            decimal mark = GetMarkPrice(tab, direction);
            if (entryPrice <= 0m || mark <= 0m)
            {
                return;
            }

            decimal pnlPct = SmartMoneyPnlLogic.CalculatePnlPct(direction, entryPrice, mark);
            decimal peakPnlPct;
            lock (_sync)
            {
                _peakPnlPct = SmartMoneyTrailingStopLogic.UpdatePeakPnl(_peakPnlPct, pnlPct);
                peakPnlPct = _peakPnlPct;
            }

            if (paper != null && _usePaperTrading.ValueBool)
            {
                SmartMoneyOpenPositionStore.TrySave(paper, peakPnlPct, _botInstanceName);
            }

            bool onlyClose = _regime.ValueString == "OnlyClose";
            decimal? liveFunding = null;
            if (_fundingFlipExit.ValueBool && tab.Funding != null)
            {
                liveFunding = tab.Funding.CurrentValue;
            }

            var exitOptions = new SmartMoneyExitOptions
            {
                StopLossPct = _stopLossPct.ValueDecimal,
                TakeProfitPct = _takeProfitPct.ValueDecimal,
                MaxHoldHours = _maxHoldHours.ValueInt,
                OnlyClose = onlyClose,
                TrailingStopPct = _trailingStopPct.ValueDecimal,
                FundingFlipExitEnabled = _fundingFlipExit.ValueBool,
                PeakPnlPct = peakPnlPct,
                LiveFundingRate = liveFunding
            };

            string exitReason = SmartMoneyExitLogic.TryGetExitReason(
                direction,
                pnlPct,
                entryUtc,
                DateTime.UtcNow,
                exitOptions,
                signal);

            if (string.IsNullOrEmpty(exitReason))
            {
                return;
            }

            if (paper != null)
            {
                ClosePaperPosition(tab, paper, mark, exitReason);
                return;
            }

            ArchiveClosedTrade(uniqueComment, direction, signal, entryPrice, mark, volume, entryUtc, exitReason, isPaper: false, out _);
            tab.CloseAtMarket(livePosition, livePosition.OpenVolume, "SmartMoneyClose");
            SendNewLogMessage($"🔻 SmartMoney CLOSE {signal?.Symbol} — {exitReason}", LogMessageType.User);
            NotifySmartMoneyTelegram(
                SmartMoneyTelegramEventKind.LiveClose,
                SmartMoneyTelegramMessages.FormatLiveClosed(signal?.Symbol ?? string.Empty, exitReason));
            ClearOpenState(signal?.Symbol);
        }

        private void ClosePaperPosition(BotTabSimple tab, SmartMoneyPaperPosition paper, decimal exitPrice, string exitReason)
        {
            List<Position> livePositions = CollectSmartMoneyPositions(tab, paper.UniqueComment);
            if (livePositions.Count > 0)
            {
                foreach (Position pos in livePositions)
                {
                    tab.CloseAtMarket(pos, pos.OpenVolume, "SmartMoneyClose");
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
            ClearOpenState(paper.Symbol);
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
                if (pos == null || pos.State != PositionStateType.Open)
                {
                    continue;
                }

                string comment = pos.SignalTypeOpen ?? string.Empty;
                if (comment.StartsWith("SM_", StringComparison.OrdinalIgnoreCase) ||
                    comment.StartsWith(PositionCommentPrefix, StringComparison.OrdinalIgnoreCase) ||
                    (!string.IsNullOrEmpty(uniqueComment) &&
                     string.Equals(comment, uniqueComment, StringComparison.OrdinalIgnoreCase)))
                {
                    result.Add(pos);
                }
            }

            return result;
        }

        private void ClearOpenState(string symbolForCooldown)
        {
            lock (_sync)
            {
                _activePosition = null;
                _paperPosition = null;
                _activeSignal = null;
                _activeTab = null;
                _activeUniqueComment = string.Empty;
                _entryUtc = DateTime.MinValue;
                _peakPnlPct = 0m;
                _hasPendingOpenRestore = false;
            }

            SmartMoneyOpenPositionStore.TryClear(_botInstanceName);

            if (!string.IsNullOrEmpty(symbolForCooldown))
            {
                SmartMoneyReentryGuard.RegisterClose(
                    _reentryBlockedUntilByCoin,
                    symbolForCooldown,
                    DateTime.UtcNow,
                    _reentryCooldownMin.ValueInt);
            }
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

        private BotTabSimple ResolveTab(string symbol)
        {
            string coin = CoinNameNormalizer.GetBaseCoinFromSignalSymbol(symbol, "/USDT,USDT");
            foreach (BotTabSimple tab in _screener.Tabs)
            {
                if (tab.Security == null)
                {
                    continue;
                }

                string tabCoin = CoinNameNormalizer.GetBaseCoinName(tab.Security.Name, "/USDT,USDT");
                if (string.Equals(tabCoin, coin, StringComparison.OrdinalIgnoreCase))
                {
                    return tab;
                }
            }

            return null;
        }

        private decimal ResolveVolume(BotTabSimple tab)
        {
            if (tab?.Security == null)
            {
                return 0m;
            }

            string type = _volumeType.ValueString;
            if (type == "Contracts")
            {
                return _volumeValue.ValueDecimal;
            }

            if (type == "Contract currency")
            {
                decimal price = tab.PriceBestAsk > 0 ? tab.PriceBestAsk : tab.PriceBestBid;
                return price > 0 ? _volumeValue.ValueDecimal / price : 0m;
            }

            if (_usePaperTrading.ValueBool || tab.EmulatorIsOn)
            {
                decimal paperPrice = tab.PriceBestAsk > 0 ? tab.PriceBestAsk : tab.PriceBestBid;
                if (paperPrice > 0m)
                {
                    return _volumeValue.ValueDecimal / paperPrice;
                }
            }

            decimal portfolio = tab.Portfolio?.ValueCurrent ?? 0m;
            decimal priceDp = tab.PriceBestAsk > 0 ? tab.PriceBestAsk : tab.PriceBestBid;
            if (portfolio <= 0m || priceDp <= 0m)
            {
                return 0m;
            }

            return portfolio * (_volumeValue.ValueDecimal / 100m) / priceDp;
        }

        private static decimal GetEntryPrice(BotTabSimple tab, SmartMoneyDirection direction, decimal slippagePct)
        {
            decimal slip = slippagePct / 100m;
            return direction == SmartMoneyDirection.Long
                ? tab.PriceBestAsk * (1m + slip)
                : tab.PriceBestBid * (1m - slip);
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

        private void TryRestoreOpenPaperPosition()
        {
            if (!_usePaperTrading.ValueBool ||
                string.IsNullOrWhiteSpace(_botInstanceName) ||
                !SmartMoneyOpenPositionStore.TryLoad(_botInstanceName, out SmartMoneyPaperPosition paper, out decimal peakPnl))
            {
                return;
            }

            if (SmartMoneyTradeHistoryStore.IsUniqueCommentArchived(paper.UniqueComment))
            {
                SmartMoneyOpenPositionStore.TryClear(_botInstanceName);
                return;
            }

            if (ApplyRestoredPaperPosition(paper, peakPnl))
            {
                SendNewLogMessage(
                    $"♻️ SmartMoney paper restored: {paper.Symbol} {(paper.Direction == SmartMoneyDirection.Short ? "Short" : "Long")}",
                    LogMessageType.System);
                return;
            }

            lock (_sync)
            {
                _hasPendingOpenRestore = true;
            }

            SendNewLogMessage(
                $"♻️ SmartMoney open pending restore: {paper.Symbol} (ожидание screener tab)",
                LogMessageType.System);
        }

        private bool TryRestorePendingOpenPosition()
        {
            if (!_hasPendingOpenRestore && !SmartMoneyOpenPositionStore.Exists(_botInstanceName))
            {
                return false;
            }

            if (!SmartMoneyOpenPositionStore.TryLoad(_botInstanceName, out SmartMoneyPaperPosition paper, out decimal peakPnl))
            {
                lock (_sync)
                {
                    _hasPendingOpenRestore = false;
                }

                return false;
            }

            if (SmartMoneyTradeHistoryStore.IsUniqueCommentArchived(paper.UniqueComment))
            {
                SmartMoneyOpenPositionStore.TryClear(_botInstanceName);
                lock (_sync)
                {
                    _hasPendingOpenRestore = false;
                }

                return false;
            }

            lock (_sync)
            {
                if (_paperPosition != null)
                {
                    _hasPendingOpenRestore = false;
                    return true;
                }
            }

            if (!ApplyRestoredPaperPosition(paper, peakPnl))
            {
                return false;
            }

            SendNewLogMessage(
                $"♻️ SmartMoney paper restored: {paper.Symbol} {(paper.Direction == SmartMoneyDirection.Short ? "Short" : "Long")}",
                LogMessageType.System);
            return true;
        }

        private bool ApplyRestoredPaperPosition(SmartMoneyPaperPosition paper, decimal peakPnlPct)
        {
            if (paper == null)
            {
                return false;
            }

            BotTabSimple tab = ResolveTab(paper.Symbol);
            if (tab == null)
            {
                return false;
            }

            lock (_sync)
            {
                _paperPosition = paper;
                _activeSignal = paper.EntrySignal;
                _activeTab = tab;
                _activePosition = null;
                _activeUniqueComment = paper.UniqueComment;
                _entryUtc = paper.EntryUtc;
                _peakPnlPct = peakPnlPct;
                _hasPendingOpenRestore = false;
            }

            return true;
        }

        private void TryLogMissingTab(string symbol)
        {
            if (string.IsNullOrWhiteSpace(symbol) || !_loggedMissingTabSymbols.Add(symbol))
            {
                return;
            }

            SendNewLogMessage($"⚠️ SmartMoney: вкладка не найдена для {symbol}", LogMessageType.System);
        }

        private void DeleteBot()
        {
            _isDisposed = true;
            DeleteEvent -= DeleteBot;
            ParametrsChangeByUser -= OnParametersChangedByUser;
            _pollTimer?.Dispose();
            _pollTimer = null;
            _loggedMissingTabSymbols.Clear();
            _reentryBlockedUntilByCoin.Clear();
            SmartMoneyConfirmLogic.Reset(_confirmState);
            _ui.DisposeUi();
            _smartMoneyTelegram.Dispose();
        }

        public override string GetNameStrategyType() => SmartMoneyDivergenceVersion.ExecutorBotName;
    }
}
