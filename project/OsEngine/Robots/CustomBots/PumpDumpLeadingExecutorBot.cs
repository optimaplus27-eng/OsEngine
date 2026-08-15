/**
 * PumpDumpLeadingExecutorBot — reader: pump_dump_signals.csv → single-leg Long/Short (paper-first).
 */
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using OsEngine.Entity;
using OsEngine.Logging;
using OsEngine.Market;
using OsEngine.Market.Connectors;
using OsEngine.Market.Servers;
using OsEngine.OsTrader.Panels;
using OsEngine.OsTrader.Panels.Attributes;
using OsEngine.OsTrader.Panels.Tab;

namespace OsEngine.Robots.Arbitrage
{
    [Bot("PumpDumpLeadingExecutorBot")]
    public class PumpDumpLeadingExecutorBot : BotPanel
    {
        private const int MaxExchanges = 8;
        private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

        private readonly List<BotTabScreener> _screeners = new List<BotTabScreener>();
        private StrategyParameterString _regime;
        private StrategyParameterBool _usePaperTrading;
        private StrategyParameterString _signalsPath;
        private StrategyParameterInt _exchangeCount;
        private StrategyParameterString _suffixesToStrip;
        private StrategyParameterInt _maxOpenPositions;
        private StrategyParameterDecimal _minCompositeScore;
        private StrategyParameterInt _maxSignalAgeMin;
        private StrategyParameterInt _confirmCycles;
        private StrategyParameterInt _reentryCooldownMin;
        private StrategyParameterDecimal _stopLossPct;
        private StrategyParameterDecimal _takeProfitPct;
        private StrategyParameterInt _maxHoldHours;
        private StrategyParameterBool _exitOnBiasCollapse;
        private StrategyParameterDecimal _slippagePct;
        private StrategyParameterString _volumeType;
        private StrategyParameterDecimal _volumeValue;
        private StrategyParameterString _tradeAssetInPortfolio;
        private StrategyParameterString _skipTradFiPerps;
        private StrategyParameterString _tradFiCoins;
        private StrategyParameterBool _autoUpdateTradFiCoins;
        private StrategyParameterInt _tradFiBufferAfterOpenMin;
        private StrategyParameterInt _tradFiBufferBeforeCloseMin;
        private StrategyParameterInt _maxTradFiOpenPositions;
        private StrategyParameterBool _tradFiHaltForceClose;
        private StrategyParameterInt _tradFiHaltForceCloseMin;
        private readonly List<StrategyParameterString> _exchangeIds = new List<StrategyParameterString>();
        private readonly List<StrategyParameterString> _symbolExamples = new List<StrategyParameterString>();

        private System.Threading.Timer _pollTimer;
        private readonly object _sync = new object();
        private readonly object _pollSync = new object();
        private DateTime _lastPollOverlapLogUtc = DateTime.MinValue;
        private readonly Dictionary<string, DateTime> _reentryBlockedUntilByCoin =
            new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, PumpDumpConfirmState> _confirmStates =
            new Dictionary<string, PumpDumpConfirmState>(StringComparer.Ordinal);
        private readonly List<RuntimeOpenSlot> _openSlots = new List<RuntimeOpenSlot>();
        private readonly HashSet<string> _pendingRestoreComments = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _loggedMissingTabSymbols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _sessionExcludedCoinKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<int, DateTime> _lastReloadSecuritiesUtc = new Dictionary<int, DateTime>();
        private static readonly TimeSpan ReloadSecuritiesThrottle =
            CarryTradeCoinProvisionLogic.DefaultReloadSecuritiesThrottle;
        // Offline-connector close hardening (перенос FundingSignal v1.6.125 / Fix B):
        // на офлайн-вкладке CloseAtMarket лишь порождает "Подключение к торговой площадке
        // отсутствует" и спамит лог. Троттлим предупреждение (1/мин на вкладку).
        private readonly Dictionary<string, DateTime> _lastOfflineCloseWarnUtc =
            new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private static readonly TimeSpan OfflineCloseWarnThrottle = TimeSpan.FromMinutes(1);
        private readonly Dictionary<string, string> _lastConfirmLogKeys =
            new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly string _botInstanceName;
        private string _lastLoggedFingerprint = string.Empty;
        private List<PumpDumpSignalRecord> _lastSignals = new List<PumpDumpSignalRecord>();
        private bool _isDisposed;

        private sealed class RuntimeOpenSlot
        {
            public PumpDumpOpenSlot Slot { get; set; }
            public BotTabSimple Tab { get; set; }
            public Position LivePosition { get; set; }
        }

        public PumpDumpLeadingExecutorBot(string name, StartProgram startProgram) : base(name, startProgram)
        {
            if (startProgram is StartProgram.IsOsOptimizer or StartProgram.IsTester)
            {
                return;
            }

            _botInstanceName = name ?? string.Empty;

            _regime = CreateParameter("Regime", "Off", new[] { "Off", "On", "OnlyClose" }, "Settings");
            _usePaperTrading = CreateParameter("Paper Trading", true, "Settings");
            _signalsPath = CreateParameter(
                "Signals Path",
                @"C:\FundingArbitrageSignalsBot\data\signals\pump_dump_signals.csv",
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
            _maxOpenPositions = CreateParameter("Max Open Positions", 2, 0, 32, 1, "Settings");
            _minCompositeScore = CreateParameter("Min Composite Score", 0.35m, 0.1m, 1m, 0.05m, "Open Filters");
            _maxSignalAgeMin = CreateParameter("Max Signal Age (min)", 20, 1, 120, 1, "Open Filters");
            _confirmCycles = CreateParameter("Confirm Cycles", 1, 1, 5, 1, "Open Filters");
            _reentryCooldownMin = CreateParameter("Reentry Cooldown (min)", 60, 0, 480, 5, "Open Filters");
            _slippagePct = CreateParameter("Slippage %", 0.05m, 0m, 2m, 0.01m, "Open Filters");
            _stopLossPct = CreateParameter("Stop Loss %", 1.5m, 0.1m, 20m, 0.1m, "Exit");
            _takeProfitPct = CreateParameter("Take Profit %", 3m, 0.1m, 50m, 0.1m, "Exit");
            _maxHoldHours = CreateParameter("Max Hold (hours)", 12, 1, 240, 1, "Exit");
            _exitOnBiasCollapse = CreateParameter("Exit On Bias Collapse", true, "Exit");
            _volumeType = CreateParameter(
                "Volume type",
                "Contract currency",
                new[] { "Contracts", "Contract currency", "Deposit percent" },
                "Volume");
            _volumeValue = CreateParameter("Volume", 50m, 0.01m, 100m, 0.01m, "Volume");
            _tradeAssetInPortfolio = CreateParameter("Asset in portfolio", "Prime", "Volume");

            const string tradFiTab = "TradFi";
            _skipTradFiPerps = CreateParameter("Skip TradFi Perps", "On", new[] { "On", "Off" }, tradFiTab);
            _tradFiCoins = CreateParameter("TradFi Coins (CSV)", TradFiCoinRegistry.DefaultTradFiCoins, tradFiTab);
            _autoUpdateTradFiCoins = CreateParameter("Auto Update TradFi Coins", true, tradFiTab);
            _tradFiBufferAfterOpenMin = CreateParameter("TradFi Entry Buffer After Open (min)", 5, 0, 60, 1, tradFiTab);
            _tradFiBufferBeforeCloseMin = CreateParameter("TradFi Entry Buffer Before Close (min)", 30, 0, 120, 5, tradFiTab);
            _maxTradFiOpenPositions = CreateParameter("Max TradFi Open Positions", 1, 0, 32, 1, tradFiTab);
            _tradFiHaltForceClose = CreateParameter("TradFi Halt Force Close", true, tradFiTab);
            _tradFiHaltForceCloseMin = CreateParameter("TradFi Halt Force Close (min)", 3, 1, 60, 1, tradFiTab);

            // Всегда создаём MaxExchanges слотов Exchange Id / Symbol Example (как SmartMoney):
            // смена Exchange Count в GUI не досоздаёт CreateParameter, иначе остаётся только Id 1.
            for (int i = 0; i < MaxExchanges; i++)
            {
                _exchangeIds.Add(CreateParameter($"Exchange Id {i + 1}", DefaultExchangeId(i), "Exchange Mapping"));
                _symbolExamples.Add(CreateParameter(
                    $"Symbol Example Ex {i + 1}",
                    DefaultSymbolExample(i),
                    "Exchange Mapping"));
            }

            SendNewLogMessage(
                $"✅ {PumpDumpLeadingSignalVersion.ExecutorBotName} v{PumpDumpLeadingSignalVersion.ExecutorVersion} инициализирован " +
                $"({_screeners.Count} screener'ов, 1 на биржу)",
                LogMessageType.System);
            TryRestoreAllOpenPaperPositions();
            DeleteEvent += DeleteBot;
            _pollTimer = new System.Threading.Timer(_ => PollTick(), null, PollInterval, PollInterval);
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
                SendNewLogMessage($"⚠️ PumpDump executor: {ex.Message}", LogMessageType.Error);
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
            SendNewLogMessage("⏭️ PumpDump executor: poll tick пропущен (overlap)", LogMessageType.System);
        }

        private void RunPollTickWork()
        {
            DateTime now = DateTime.UtcNow;
            PumpDumpReentryGuard.Prune(_reentryBlockedUntilByCoin, now);
            TryRestorePendingOpenPositions();
            ReloadSignalsFingerprint(now);

            List<RuntimeOpenSlot> slotsSnapshot;
            lock (_sync)
            {
                slotsSnapshot = _openSlots.ToList();
            }

            foreach (RuntimeOpenSlot slot in slotsSnapshot)
            {
                TryManageExitForSlot(slot, now);
            }

            if (_regime.ValueString == "On" && !IsAtMaxOpenPositions())
            {
                TryEvaluateEntry(now);
            }
        }

        private void ReloadSignalsFingerprint(DateTime now)
        {
            var records = PumpDumpSignalCsvParser.ParseFile(_signalsPath.ValueString);
            _lastSignals = records;
            string fingerprint = PumpDumpSignalCsvParser.BuildFingerprint(records);
            if (!string.IsNullOrEmpty(fingerprint) && fingerprint != _lastLoggedFingerprint)
            {
                _lastLoggedFingerprint = fingerprint;
                SendNewLogMessage($"📥 PumpDump CSV: {records.Count} сигналов", LogMessageType.System);
            }

            _ = now;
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
            int remainingSlots = GetRemainingOpenSlots();
            if (remainingSlots <= 0)
            {
                return;
            }

            var records = _lastSignals ?? new List<PumpDumpSignalRecord>();
            HashSet<string> configuredExchanges = GetConfiguredExchangeSet();
            bool skipTradFi = TradFiSkipParamLogic.IsSkipOn(_skipTradFiPerps.ValueString);
            var eligible = records
                .Where(r =>
                    r.ValidUntilUtc.ToUniversalTime() > now &&
                    configuredExchanges.Contains(NormalizeExchangeId(r.ExchangeId)) &&
                    PumpDumpEntryValidationLogic.MeetsMinComposite(r, _minCompositeScore.ValueDecimal) &&
                    PumpDumpEntryValidationLogic.IsTradeableBias(r) &&
                    (!skipTradFi || !IsTradFiSignal(r)))
                .OrderByDescending(r => r.CompositeScore)
                .ToList();

            UpdateConfirmStates(eligible, now);

            int confirmRequired = Math.Max(_confirmCycles.ValueInt, 1);
            HashSet<string> openPositionKeys = GetOpenPositionKeys();
            HashSet<string> openBaseCoins = GetOpenBaseCoins();
            int opened = 0;

            foreach (PumpDumpSignalRecord signal in eligible)
            {
                if (opened >= remainingSlots || IsAtMaxOpenPositions())
                {
                    break;
                }

                if (!PumpDumpEntryValidationLogic.IsSignalFresh(signal, now, _maxSignalAgeMin.ValueInt))
                {
                    continue;
                }

                if (PumpDumpReentryGuard.IsBlocked(
                        _reentryBlockedUntilByCoin,
                        signal.Symbol,
                        signal.ExchangeId,
                        now,
                        out _))
                {
                    continue;
                }

                string baseCoin = CoinNameNormalizer.GetBaseCoinFromSignalSymbol(
                    signal.Symbol,
                    _suffixesToStrip.ValueString);
                if (!string.IsNullOrEmpty(baseCoin) &&
                    openBaseCoins.Contains(baseCoin))
                {
                    continue;
                }

                string signalKey = PumpDumpConfirmLogic.BuildSignalKey(signal);
                PumpDumpConfirmState confirmState;
                lock (_sync)
                {
                    _confirmStates.TryGetValue(signalKey, out confirmState);
                }

                if (!PumpDumpConfirmLogic.IsReady(confirmState, confirmRequired))
                {
                    if (confirmState != null && confirmState.CycleCount > 0)
                    {
                        LogConfirmProgress(signalKey, confirmState.CycleCount, confirmRequired);
                    }

                    continue;
                }

                string positionKey = PumpDumpOpenSlot.BuildPositionKey(signal.Symbol, signal.ExchangeId);
                if (openPositionKeys.Contains(positionKey))
                {
                    continue;
                }

                if (TryOpenWithSignal(signal, now))
                {
                    opened++;
                    openPositionKeys.Add(positionKey);
                    if (!string.IsNullOrEmpty(baseCoin))
                    {
                        openBaseCoins.Add(baseCoin);
                    }
                }
            }
        }

        private void UpdateConfirmStates(IReadOnlyList<PumpDumpSignalRecord> eligible, DateTime now)
        {
            var seenKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (PumpDumpSignalRecord signal in eligible)
            {
                if (!PumpDumpEntryValidationLogic.IsSignalFresh(signal, now, _maxSignalAgeMin.ValueInt))
                {
                    continue;
                }

                string signalKey = PumpDumpConfirmLogic.BuildSignalKey(signal);
                seenKeys.Add(signalKey);

                lock (_sync)
                {
                    if (!_confirmStates.TryGetValue(signalKey, out PumpDumpConfirmState state))
                    {
                        state = new PumpDumpConfirmState();
                        _confirmStates[signalKey] = state;
                    }

                    PumpDumpConfirmLogic.RegisterCycle(state, signalKey, now);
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
                    }
                }
            }
        }

        private void LogConfirmProgress(string signalKey, int cycles, int required)
        {
            string logKey = $"{signalKey}:{cycles}";
            lock (_sync)
            {
                if (_lastConfirmLogKeys.TryGetValue(signalKey, out string prev) &&
                    string.Equals(prev, logKey, StringComparison.Ordinal))
                {
                    return;
                }

                _lastConfirmLogKeys[signalKey] = logKey;
            }

            SendNewLogMessage($"⏳ PumpDump confirm {cycles}/{required}", LogMessageType.System);
        }

        private bool TryOpenWithSignal(PumpDumpSignalRecord signal, DateTime now)
        {
            if (signal == null || IsAtMaxOpenPositions())
            {
                return false;
            }

            BotTabSimple tab = ResolveTab(signal.Symbol, signal.ExchangeId);
            if (tab == null)
            {
                TryLogMissingTab(signal.Symbol, signal.ExchangeId);
                return false;
            }

            if (!IsTabReadyForEntry(tab))
            {
                return false;
            }

            if (!TryPassTradFiEntryGates(signal, tab, now, out string tradFiBlockReason))
            {
                SendNewLogMessage(
                    $"⛔ PumpDump TradFi entry blocked: {signal.Symbol} @ {signal.ExchangeId} — {tradFiBlockReason}",
                    LogMessageType.System);
                return false;
            }

            decimal volume = ResolveVolume(tab);
            if (volume <= 0m)
            {
                return false;
            }

            PumpDumpTradeDirection direction = PumpDumpEntryValidationLogic.ResolveTradeDirection(signal);
            if (direction == PumpDumpTradeDirection.None)
            {
                return false;
            }

            decimal entryPrice = GetEntryPrice(tab, direction, _slippagePct.ValueDecimal);
            if (entryPrice <= 0m)
            {
                return false;
            }

            if (_usePaperTrading.ValueBool)
            {
                OpenPaperPosition(signal, tab, direction, entryPrice, volume, now);
                return true;
            }

            return TryOpenLivePosition(signal, tab, direction, entryPrice, volume, now);
        }

        private bool TryOpenLivePosition(
            PumpDumpSignalRecord signal,
            BotTabSimple tab,
            PumpDumpTradeDirection direction,
            decimal entryPrice,
            decimal volume,
            DateTime now)
        {
            string comment = PumpDumpUniqueComment.Build(signal.Symbol, now);
            Side side = direction == PumpDumpTradeDirection.Short ? Side.Sell : Side.Buy;
            Position pos = side == Side.Buy
                ? tab.BuyAtLimit(volume, entryPrice, comment)
                : tab.SellAtLimit(volume, entryPrice, comment);
            if (pos == null)
            {
                return false;
            }

            int exchangeIndex = ResolveExchangeIndex(signal.ExchangeId);
            var runtimeSlot = new RuntimeOpenSlot
            {
                Tab = tab,
                LivePosition = pos,
                Slot = new PumpDumpOpenSlot
                {
                    UniqueComment = comment,
                    Signal = signal,
                    ExchangeIndex = exchangeIndex,
                    EntryUtc = now,
                    PeakPnlPct = 0m
                }
            };

            lock (_sync)
            {
                _openSlots.Add(runtimeSlot);
            }

            ResetConfirmForSignal(signal);
            SendNewLogMessage(
                $"⚡ PumpDump EXECUTE {signal.Symbol} {signal.Direction} bias={signal.Bias} score={signal.CompositeScore:F2}",
                LogMessageType.User);
            return true;
        }

        private void OpenPaperPosition(
            PumpDumpSignalRecord signal,
            BotTabSimple tab,
            PumpDumpTradeDirection direction,
            decimal entryPrice,
            decimal volume,
            DateTime now)
        {
            string comment = PumpDumpUniqueComment.Build(signal.Symbol, now);
            var paper = new PumpDumpPaperPosition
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
                BiasAtEntry = signal.Bias,
                PatternAtEntry = signal.Pattern
            };

            int exchangeIndex = ResolveExchangeIndex(signal.ExchangeId);
            var runtimeSlot = new RuntimeOpenSlot
            {
                Tab = tab,
                Slot = new PumpDumpOpenSlot
                {
                    UniqueComment = comment,
                    Signal = signal,
                    Paper = paper,
                    ExchangeIndex = exchangeIndex,
                    EntryUtc = now,
                    PeakPnlPct = 0m
                }
            };

            lock (_sync)
            {
                _openSlots.Add(runtimeSlot);
                _pendingRestoreComments.Remove(comment);
            }

            ResetConfirmForSignal(signal);
            PersistPaperPositions();

            string sideLabel = direction == PumpDumpTradeDirection.Short ? "SHORT" : "LONG";
            SendNewLogMessage(
                $"[PAPER] {sideLabel} {signal.Symbol} @ {signal.ExchangeId} bias={signal.Bias} score={signal.CompositeScore:F2}",
                LogMessageType.Trade);
        }

        private void TryManageExitForSlot(RuntimeOpenSlot runtimeSlot, DateTime now)
        {
            if (runtimeSlot?.Slot == null)
            {
                return;
            }

            PumpDumpPaperPosition paper = runtimeSlot.Slot.Paper;
            Position livePosition = runtimeSlot.LivePosition;
            PumpDumpSignalRecord signal = runtimeSlot.Slot.Signal;
            BotTabSimple tab = runtimeSlot.Tab;
            PumpDumpTradeDirection direction = paper?.Direction
                                              ?? PumpDumpEntryValidationLogic.ResolveTradeDirection(signal);
            decimal entryPrice = paper?.EntryPrice ?? livePosition?.EntryPrice ?? 0m;
            DateTime entryUtc = paper?.EntryUtc ?? runtimeSlot.Slot.EntryUtc;
            string uniqueComment = runtimeSlot.Slot.UniqueComment;

            if (paper == null)
            {
                if (livePosition == null || livePosition.State != PositionStateType.Open)
                {
                    ClearOpenState(uniqueComment, signal?.Symbol, signal?.ExchangeId);
                    return;
                }
            }

            tab ??= ResolveTab(signal?.Symbol ?? paper?.Symbol, signal?.ExchangeId ?? paper?.ExchangeId);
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

            decimal pnlPct = PumpDumpPnlLogic.CalculatePnlPct(direction, entryPrice, mark);
            lock (_sync)
            {
                if (pnlPct > runtimeSlot.Slot.PeakPnlPct)
                {
                    runtimeSlot.Slot.PeakPnlPct = pnlPct;
                }
            }

            if (paper != null && _usePaperTrading.ValueBool)
            {
                PersistPaperPositions();
            }

            PumpDumpBias? liveBias = LookupLiveBias(signal?.Symbol ?? paper?.Symbol, signal?.ExchangeId ?? paper?.ExchangeId);
            var exitOptions = new PumpDumpExitOptions
            {
                StopLossPct = _stopLossPct.ValueDecimal,
                TakeProfitPct = _takeProfitPct.ValueDecimal,
                MaxHoldHours = _maxHoldHours.ValueInt,
                OnlyClose = _regime.ValueString == "OnlyClose",
                ExitOnBiasCollapse = _exitOnBiasCollapse.ValueBool,
                ExitOnWeakMove = _exitOnBiasCollapse.ValueBool,
                LiveBias = liveBias,
                PatternAtEntry = paper?.PatternAtEntry ?? signal?.Pattern
            };

            string exitReason = PumpDumpExitLogic.TryGetExitReason(
                direction,
                pnlPct,
                entryUtc,
                now,
                exitOptions,
                paper?.EntrySignal ?? signal);

            if (string.IsNullOrEmpty(exitReason))
            {
                return;
            }

            if (paper != null)
            {
                ClosePaperPosition(tab, paper, mark, exitReason);
            }
            else if (livePosition != null)
            {
                // Offline-connector close hardening (Fix B): вкладка offline — CloseAtMarket
                // лишь даст Error; пропускаем и close, и ClearOpenState (иначе потеряем позицию),
                // повторим на следующем poll после reconnect.
                if (!tab.IsConnected)
                {
                    MaybeLogOfflineCloseSkip(tab, signal?.Symbol, "PumpDumpExit");
                    return;
                }

                tab.CloseAtMarket(livePosition, livePosition.OpenVolume, "PumpDumpExit");
                ClearOpenState(uniqueComment, signal?.Symbol, signal?.ExchangeId);
                SendNewLogMessage(
                    $"⚡ PumpDump CLOSED {signal?.Symbol} — {exitReason}",
                    LogMessageType.User);
            }
        }

        private PumpDumpBias? LookupLiveBias(string symbol, string exchangeId)
        {
            if (string.IsNullOrWhiteSpace(symbol))
            {
                return null;
            }

            PumpDumpSignalRecord match = _lastSignals.FirstOrDefault(r =>
                string.Equals(r.Symbol, symbol, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(NormalizeExchangeId(r.ExchangeId), NormalizeExchangeId(exchangeId), StringComparison.OrdinalIgnoreCase));

            if (match == null)
            {
                return null;
            }

            return PumpDumpExitLogic.ParseBias(match.Bias);
        }

        private void ClosePaperPosition(BotTabSimple tab, PumpDumpPaperPosition paper, decimal exitPrice, string exitReason)
        {
            if (paper == null)
            {
                return;
            }

            // Fix E analogue: if real tab positions tagged PD_* exist, close them too.
            if (tab != null)
            {
                TryCloseOwnedLivePositionsOnTab(tab);
            }

            decimal pnlPct = PumpDumpPnlLogic.CalculatePnlPct(paper.Direction, paper.EntryPrice, exitPrice);
            string closeLog =
                $"[PAPER] CLOSED {paper.Symbol} — {exitReason} pnl={pnlPct:F2}%";
            SendNewLogMessage(closeLog, LogMessageType.Trade);

            PumpDumpReentryGuard.RegisterClose(
                _reentryBlockedUntilByCoin,
                paper.Symbol,
                paper.ExchangeId,
                DateTime.UtcNow,
                _reentryCooldownMin.ValueInt);

            ClearOpenState(paper.UniqueComment, paper.Symbol, paper.ExchangeId);
        }

        /// <summary>
        /// Offline-connector close hardening (перенос FundingSignal v1.6.125 / Fix B):
        /// троттлим предупреждение о пропуске закрытия на офлайн-вкладке (1/мин на вкладку),
        /// чтобы не спамить лог, пока идёт reconnect.
        /// </summary>
        private void MaybeLogOfflineCloseSkip(BotTabSimple tab, string symbol, string signalType)
        {
            string key = tab?.TabName ?? symbol ?? "?";
            DateTime now = DateTime.UtcNow;
            if (_lastOfflineCloseWarnUtc.TryGetValue(key, out DateTime last)
                && (now - last) < OfflineCloseWarnThrottle)
            {
                return;
            }

            _lastOfflineCloseWarnUtc[key] = now;
            SendNewLogMessage(
                $"⏸️ Закрытие отложено: вкладка {symbol ?? tab?.TabName ?? key} offline " +
                $"(IsConnected=false) — order-канал недоступен, market не отправляем, " +
                $"ждём reconnect [{signalType}]",
                LogMessageType.System);
        }

        private void TryCloseOwnedLivePositionsOnTab(BotTabSimple tab)
        {
            if (tab?.PositionsOpenAll == null)
            {
                return;
            }

            // Offline-connector close hardening (Fix B): на офлайн-вкладке ордер не отправляем.
            if (!tab.IsConnected)
            {
                MaybeLogOfflineCloseSkip(tab, null, "PumpDumpPaperSyncClose");
                return;
            }

            foreach (Position pos in tab.PositionsOpenAll.ToList())
            {
                if (pos == null || pos.OpenVolume <= 0m)
                {
                    continue;
                }

                string comment = pos.SignalTypeOpen ?? string.Empty;
                if (!comment.StartsWith("PD_", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                tab.CloseAtMarket(pos, pos.OpenVolume, "PumpDumpPaperSyncClose");
            }
        }

        private void ClearOpenState(string uniqueComment, string symbol, string exchangeId)
        {
            lock (_sync)
            {
                _openSlots.RemoveAll(s =>
                    string.Equals(s.Slot?.UniqueComment, uniqueComment, StringComparison.OrdinalIgnoreCase));
                _pendingRestoreComments.Remove(uniqueComment ?? string.Empty);
            }

            if (!string.IsNullOrWhiteSpace(_botInstanceName) && !string.IsNullOrWhiteSpace(uniqueComment))
            {
                PumpDumpOpenPositionStore.TryRemove(_botInstanceName, uniqueComment);
            }

            PersistPaperPositions();
            _ = symbol;
            _ = exchangeId;
        }

        private void ResetConfirmForSignal(PumpDumpSignalRecord signal)
        {
            string key = PumpDumpConfirmLogic.BuildSignalKey(signal);
            if (string.IsNullOrEmpty(key))
            {
                return;
            }

            lock (_sync)
            {
                _confirmStates.Remove(key);
                _lastConfirmLogKeys.Remove(key);
            }
        }

        private void PersistPaperPositions()
        {
            List<PumpDumpPaperPosition> papers;
            List<decimal> peaks;
            lock (_sync)
            {
                papers = _openSlots
                    .Where(s => s.Slot?.Paper != null)
                    .Select(s => s.Slot.Paper)
                    .ToList();
                peaks = _openSlots
                    .Where(s => s.Slot?.Paper != null)
                    .Select(s => s.Slot.PeakPnlPct)
                    .ToList();
            }

            if (papers.Count == 0)
            {
                if (PumpDumpOpenPositionStore.Exists(_botInstanceName))
                {
                    PumpDumpOpenPositionStore.TryClear(_botInstanceName);
                }

                return;
            }

            PumpDumpOpenPositionStore.TrySaveAll(papers, peaks, _botInstanceName);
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

        private HashSet<string> GetOpenBaseCoins()
        {
            lock (_sync)
            {
                var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (RuntimeOpenSlot slot in _openSlots)
                {
                    string symbol = slot.Slot?.Paper?.Symbol ?? slot.Slot?.Signal?.Symbol;
                    string coin = CoinNameNormalizer.GetBaseCoinFromSignalSymbol(symbol, _suffixesToStrip.ValueString);
                    if (!string.IsNullOrEmpty(coin))
                    {
                        result.Add(coin);
                    }
                }

                return result;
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

            int exchangeIndex = ResolveExchangeIndex(exchangeId);
            if (exchangeIndex < 0 || exchangeIndex >= _screeners.Count)
            {
                return false;
            }

            BotTabScreener screener = _screeners[exchangeIndex];
            if (screener == null)
            {
                return false;
            }

            string symbolExample = exchangeIndex < _symbolExamples.Count
                ? _symbolExamples[exchangeIndex].ValueString
                : string.Empty;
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
                if (IsCoinListedOnExchange(screener, server, "BTC", normalizedExchangeId, symbolExample) &&
                    !IsCoinListedOnExchange(screener, server, coin, normalizedExchangeId, symbolExample))
                {
                    AddSessionCoinExclusion(exclusionKey, coin, normalizedExchangeId);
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
                    $"⚠️ PumpDump provision TryReLoadTabs {coin}@{normalizedExchangeId}: {ex.Message}",
                    LogMessageType.System);
            }

            if (changed > 0)
            {
                string action = listStateBefore == SmartMoneyScreenerProvisionLogic.ListedSecurityState.Inactive
                    ? "IsOn=true"
                    : $"SecuritiesNames +{changed}";
                SendNewLogMessage(
                    $"📎 PumpDump provision: {coin} → {normalizedExchangeId} ({action})",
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

        private void AddSessionCoinExclusion(string exclusionKey, string coin, string exchangeId)
        {
            if (!_sessionExcludedCoinKeys.Add(exclusionKey))
            {
                return;
            }

            SendNewLogMessage(
                $"❌ PumpDump: монета {coin} не найдена на screener ({exchangeId}). " +
                "Инструмент отсутствует в server.Securities.",
                LogMessageType.Error);
        }

        private int ResolveExchangeIndex(string exchangeId)
        {
            string normalized = NormalizeExchangeId(exchangeId);
            int active = Math.Min(Math.Max(_exchangeCount?.ValueInt ?? 1, 1), MaxExchanges);
            for (int i = 0; i < active && i < _exchangeIds.Count; i++)
            {
                if (string.Equals(NormalizeExchangeId(_exchangeIds[i].ValueString), normalized, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }

            return -1;
        }

        private HashSet<string> GetConfiguredExchangeSet()
        {
            int active = Math.Min(Math.Max(_exchangeCount?.ValueInt ?? 1, 1), MaxExchanges);
            return _exchangeIds
                .Take(active)
                .Select(p => NormalizeExchangeId(p.ValueString))
                .Where(id => !string.IsNullOrEmpty(id))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        private static string NormalizeExchangeId(string exchangeId) =>
            exchangeId?.Trim().ToLowerInvariant() ?? string.Empty;

        private decimal ResolveVolume(BotTabSimple tab)
        {
            if (tab?.Security == null)
            {
                return 0m;
            }

            decimal portfolioValue = 0m;
            if (_volumeType.ValueString == "Deposit percent")
            {
                Portfolio portfolio = tab.Portfolio;
                if (portfolio != null)
                {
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
                }

                if (portfolioValue <= 0m && !(_usePaperTrading.ValueBool || tab.EmulatorIsOn))
                {
                    return 0m;
                }
            }

            return PumpDumpVolumeLogic.ResolveVolume(new PumpDumpVolumeRequest
            {
                VolumeType = _volumeType.ValueString,
                VolumeValue = _volumeValue.ValueDecimal,
                PriceBestAsk = tab.PriceBestAsk,
                PriceBestBid = tab.PriceBestBid,
                VolumeStep = tab.Security.VolumeStep,
                DecimalsVolume = tab.Security.DecimalsVolume,
                Lot = tab.Security.Lot,
                PortfolioValue = portfolioValue,
                PaperFallback = _usePaperTrading.ValueBool || tab.EmulatorIsOn
            });
        }

        private static decimal GetEntryPrice(BotTabSimple tab, PumpDumpTradeDirection direction, decimal slippagePct)
        {
            decimal slip = slippagePct / 100m;
            return direction == PumpDumpTradeDirection.Long
                ? tab.PriceBestAsk * (1m + slip)
                : tab.PriceBestBid * (1m - slip);
        }

        private static decimal GetMarkPrice(BotTabSimple tab, PumpDumpTradeDirection direction)
        {
            return direction == PumpDumpTradeDirection.Long ? tab.PriceBestBid : tab.PriceBestAsk;
        }

        private void TryRestoreAllOpenPaperPositions()
        {
            if (!_usePaperTrading.ValueBool || string.IsNullOrWhiteSpace(_botInstanceName))
            {
                return;
            }

            if (!PumpDumpOpenPositionStore.TryLoadAll(
                    _botInstanceName,
                    out List<PumpDumpPaperPosition> papers,
                    out List<decimal> peakPnlValues))
            {
                return;
            }

            int restored = 0;
            for (int i = 0; i < papers.Count; i++)
            {
                PumpDumpPaperPosition paper = papers[i];
                decimal peakPnl = i < peakPnlValues.Count ? peakPnlValues[i] : 0m;
                if (paper == null || string.IsNullOrWhiteSpace(paper.UniqueComment))
                {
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
                    $"♻️ PumpDump open pending restore: {paper.Symbol} @ {paper.ExchangeId} (ожидание screener tab)",
                    LogMessageType.System);
            }

            if (restored > 0)
            {
                SendNewLogMessage($"♻️ PumpDump paper restored: {restored} position(s)", LogMessageType.System);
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

            if (!PumpDumpOpenPositionStore.TryLoadAll(
                    _botInstanceName,
                    out List<PumpDumpPaperPosition> papers,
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
                PumpDumpPaperPosition paper = papers[i];
                if (paper == null ||
                    string.IsNullOrWhiteSpace(paper.UniqueComment) ||
                    !pendingComments.Contains(paper.UniqueComment, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                decimal peakPnl = i < peakPnlValues.Count ? peakPnlValues[i] : 0m;
                if (ApplyRestoredPaperPosition(paper, peakPnl))
                {
                    SendNewLogMessage(
                        $"♻️ PumpDump paper restored: {paper.Symbol} {(paper.Direction == PumpDumpTradeDirection.Short ? "Short" : "Long")}",
                        LogMessageType.System);
                }
            }
        }

        private bool ApplyRestoredPaperPosition(PumpDumpPaperPosition paper, decimal peakPnlPct)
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

            PumpDumpSignalRecord signal = paper.EntrySignal ?? new PumpDumpSignalRecord
            {
                Symbol = paper.Symbol,
                ExchangeId = paper.ExchangeId,
                Bias = paper.BiasAtEntry,
                Direction = paper.Direction == PumpDumpTradeDirection.Short ? "Short" : "Long",
                Pattern = paper.PatternAtEntry,
                CompositeScore = paper.CompositeScoreAtEntry
            };

            int exchangeIndex = ResolveExchangeIndex(paper.ExchangeId);
            var runtimeSlot = new RuntimeOpenSlot
            {
                Tab = tab,
                Slot = new PumpDumpOpenSlot
                {
                    UniqueComment = paper.UniqueComment,
                    Signal = signal,
                    Paper = paper,
                    ExchangeIndex = exchangeIndex,
                    EntryUtc = paper.EntryUtc,
                    PeakPnlPct = peakPnlPct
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

            SendNewLogMessage($"⚠️ PumpDump: вкладка не найдена для {symbol} @ {exchangeId}", LogMessageType.System);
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

        private bool IsTradFiSignal(PumpDumpSignalRecord signal)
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
                    PumpDumpSignalRecord sig = slot?.Slot?.Signal ?? slot?.Slot?.Paper?.EntrySignal;
                    if (sig != null && IsTradFiSignal(sig))
                    {
                        n++;
                    }
                }

                return n;
            }
        }

        private bool TryPassTradFiEntryGates(
            PumpDumpSignalRecord signal,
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
            PumpDumpPaperPosition paper,
            Position livePosition,
            PumpDumpSignalRecord signal,
            PumpDumpTradeDirection direction,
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

            if (livePosition != null && livePosition.State == PositionStateType.Open)
            {
                // Offline-connector close hardening (Fix B): на офлайн-вкладке ордер не отправляем,
                // пропускаем close+ClearOpenState и повторим после reconnect.
                if (tab == null || !tab.IsConnected)
                {
                    MaybeLogOfflineCloseSkip(tab, signal.Symbol, "PumpDumpTradFiHalt");
                    return false;
                }

                tab.CloseAtMarket(livePosition, livePosition.OpenVolume, "PumpDumpTradFiHalt");
                ClearOpenState(uniqueComment, signal.Symbol, signal.ExchangeId);
            }

            return true;
        }

        private void DeleteBot()
        {
            _isDisposed = true;
            DeleteEvent -= DeleteBot;
            _pollTimer?.Dispose();
            _pollTimer = null;
            _loggedMissingTabSymbols.Clear();
            _sessionExcludedCoinKeys.Clear();
            _lastReloadSecuritiesUtc.Clear();
            _lastOfflineCloseWarnUtc.Clear();
            _reentryBlockedUntilByCoin.Clear();
            _lastConfirmLogKeys.Clear();
            lock (_sync)
            {
                _confirmStates.Clear();
                _openSlots.Clear();
                _pendingRestoreComments.Clear();
            }

            _lastSignals = new List<PumpDumpSignalRecord>();
            _screeners.Clear();
        }

        public override string GetNameStrategyType() => PumpDumpLeadingSignalVersion.ExecutorBotName;
    }
}
