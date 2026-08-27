/**
 * StructureBreakSqueezeExecutorBot — reader: structure_break_signals.csv → limit POC (paper-first).
 * Не chase. Live-ордера только при tab.IsConnected (Fix B: offline close не шлём и state не чистим).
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
    [Bot("StructureBreakSqueezeExecutorBot")]
    public class StructureBreakSqueezeExecutorBot : BotPanel
    {
        private const int MaxExchanges = 8;
        private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan ReloadSecuritiesThrottle =
            CarryTradeCoinProvisionLogic.DefaultReloadSecuritiesThrottle;
        private static readonly TimeSpan OfflineCloseWarnThrottle = TimeSpan.FromMinutes(1);

        private readonly List<BotTabScreener> _screeners = new List<BotTabScreener>();
        private StrategyParameterString _regime;
        private StrategyParameterBool _usePaperTrading;
        private StrategyParameterString _signalsPath;
        private StrategyParameterInt _exchangeCount;
        private StrategyParameterString _suffixesToStrip;
        private StrategyParameterInt _maxOpenPositions;
        private StrategyParameterDecimal _minScore;
        private StrategyParameterString _skipCoinsCsv;
        private StrategyParameterInt _maxSignalAgeMin;
        private StrategyParameterInt _confirmCycles;
        private StrategyParameterInt _reentryCooldownMin;
        private StrategyParameterInt _maxHoldMin;
        private StrategyParameterBool _thesisExitEnabled;
        private StrategyParameterBool _allowStopEntry;
        private StrategyParameterString _volumeType;
        private StrategyParameterDecimal _volumeValue;
        private StrategyParameterString _tradeAssetInPortfolio;
        private StrategyParameterString _skipTradFiPerps;
        private StrategyParameterString _tradFiCoins;
        private StrategyParameterBool _autoUpdateTradFiCoins;
        private StrategyParameterInt _tradFiBufferAfterOpenMin;
        private StrategyParameterInt _tradFiBufferBeforeCloseMin;
        private StrategyParameterInt _maxTradFiOpenPositions;
        private readonly List<StrategyParameterString> _exchangeIds = new List<StrategyParameterString>();
        private readonly List<StrategyParameterString> _symbolExamples = new List<StrategyParameterString>();

        private System.Threading.Timer _pollTimer;
        private readonly object _sync = new object();
        private readonly object _pollSync = new object();
        private DateTime _lastPollOverlapLogUtc = DateTime.MinValue;
        private readonly Dictionary<string, DateTime> _reentryBlockedUntilByCoin =
            new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, StructureBreakConfirmState> _confirmStates =
            new Dictionary<string, StructureBreakConfirmState>(StringComparer.Ordinal);
        private readonly List<RuntimeOpenSlot> _openSlots = new List<RuntimeOpenSlot>();
        private readonly HashSet<string> _pendingRestoreComments = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _loggedMissingTabSymbols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _sessionExcludedCoinKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<int, DateTime> _lastReloadSecuritiesUtc = new Dictionary<int, DateTime>();
        private readonly Dictionary<string, DateTime> _lastOfflineCloseWarnUtc =
            new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _lastConfirmLogKeys =
            new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly string _botInstanceName;
        private string _lastLoggedFingerprint = string.Empty;
        private bool _loggedForeignPath;
        private List<StructureBreakSignalRecord> _lastSignals = new List<StructureBreakSignalRecord>();
        private bool _isDisposed;

        private sealed class RuntimeOpenSlot
        {
            public StructureBreakOpenSlot Slot { get; set; }
            public BotTabSimple Tab { get; set; }
            public Position LivePosition { get; set; }
        }

        public StructureBreakSqueezeExecutorBot(string name, StartProgram startProgram) : base(name, startProgram)
        {
            if (startProgram is StartProgram.IsOsOptimizer or StartProgram.IsTester)
            {
                return;
            }

            _botInstanceName = name ?? string.Empty;
            var defaults = new StructureBreakConfig();

            _regime = CreateParameter("Regime", "Off", new[] { "Off", "On", "OnlyClose" }, "Settings");
            _usePaperTrading = CreateParameter("Paper Trading", true, "Settings");
            _signalsPath = CreateParameter(
                "Signals Path",
                StructureBreakSqueezeVersion.DefaultSignalsPath,
                "Settings");
            _exchangeCount = CreateParameter("Exchange Count", 4, 1, MaxExchanges, 1, "Exchange Mapping");

            int screenerCount = Math.Min(Math.Max(_exchangeCount.ValueInt, 1), MaxExchanges);
            for (int i = 0; i < screenerCount; i++)
            {
                TabCreate(BotTabType.Screener);
                _screeners.Add(TabsScreener[i]);
            }

            _suffixesToStrip = CreateParameter("Suffixes to Strip", ".P, -USDT-SWAP, USDT, /USDT", "Exchange Mapping");
            _maxOpenPositions = CreateParameter("Max Open Positions", 1, 0, 32, 1, "Settings");
            _minScore = CreateParameter("Min Score", 0m, 0m, 5m, 0.05m, "Open Filters");
            _skipCoinsCsv = CreateParameter("Skip Coins (CSV)", "", "Open Filters");
            _maxSignalAgeMin = CreateParameter("Max Signal Age (min)", defaults.SignalTtlMinutes, 1, 480, 1, "Open Filters");
            _confirmCycles = CreateParameter("Confirm Cycles", 1, 1, 5, 1, "Open Filters");
            _reentryCooldownMin = CreateParameter("Reentry Cooldown (min)", defaults.CoinCooldownMinutes, 0, 720, 5, "Open Filters");
            _allowStopEntry = CreateParameter("Allow Stop Entry", false, "Open Filters");
            _maxHoldMin = CreateParameter("Max Hold (min)", defaults.MaxHoldMinutes, 15, 1440, 15, "Exit");
            _thesisExitEnabled = CreateParameter("Thesis Exit", true, "Exit");
            _volumeType = CreateParameter(
                "Volume type",
                "Deposit percent",
                new[] { "Contracts", "Contract currency", "Deposit percent" },
                "Volume");
            _volumeValue = CreateParameter("Volume", 25m, 0.01m, 100m, 0.01m, "Volume");
            _tradeAssetInPortfolio = CreateParameter("Asset in portfolio", "Prime", "Volume");

            const string tradFiTab = "TradFi";
            _skipTradFiPerps = CreateParameter("Skip TradFi Perps", "On", new[] { "On", "Off" }, tradFiTab);
            _tradFiCoins = CreateParameter("TradFi Coins (CSV)", TradFiCoinRegistry.DefaultTradFiCoins, tradFiTab);
            _autoUpdateTradFiCoins = CreateParameter("Auto Update TradFi Coins", true, tradFiTab);
            _tradFiBufferAfterOpenMin = CreateParameter("TradFi Entry Buffer After Open (min)", 5, 0, 60, 1, tradFiTab);
            _tradFiBufferBeforeCloseMin = CreateParameter("TradFi Entry Buffer Before Close (min)", 30, 0, 120, 5, tradFiTab);
            _maxTradFiOpenPositions = CreateParameter("Max TradFi Open Positions", 1, 0, 32, 1, tradFiTab);

            for (int i = 0; i < MaxExchanges; i++)
            {
                _exchangeIds.Add(CreateParameter($"Exchange Id {i + 1}", DefaultExchangeId(i), "Exchange Mapping"));
                _symbolExamples.Add(CreateParameter(
                    $"Symbol Example Ex {i + 1}",
                    DefaultSymbolExample(i),
                    "Exchange Mapping"));
            }

            SendNewLogMessage(
                $"✅ {StructureBreakSqueezeVersion.ExecutorBotName} v{StructureBreakSqueezeVersion.ExecutorVersion} " +
                $"({_screeners.Count} screener'ов, 1 на биржу, paper={_usePaperTrading.ValueBool})",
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
                SendNewLogMessage($"⚠️ StructureBreak executor: {ex.Message}", LogMessageType.Error);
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
            SendNewLogMessage("⏭️ StructureBreak executor: poll tick пропущен (overlap)", LogMessageType.System);
        }

        private void RunPollTickWork()
        {
            DateTime now = DateTime.UtcNow;
            StructureBreakReentryGuard.Prune(_reentryBlockedUntilByCoin, now);
            TryRestorePendingOpenPositions();
            ReloadSignalsFingerprint(now);

            List<RuntimeOpenSlot> slotsSnapshot;
            lock (_sync)
            {
                slotsSnapshot = _openSlots.ToList();
            }

            foreach (RuntimeOpenSlot slot in slotsSnapshot)
            {
                TryManageSlot(slot, now);
            }

            if (_regime.ValueString == "On" && !IsAtMaxOpenPositions())
            {
                TryEvaluateEntry(now);
            }
        }

        private void ReloadSignalsFingerprint(DateTime now)
        {
            string path = _signalsPath.ValueString;
            if (StructureBreakSignalCsvParser.IsForeignSignalsPath(path))
            {
                if (!_loggedForeignPath)
                {
                    _loggedForeignPath = true;
                    SendNewLogMessage(
                        "⛔ StructureBreak executor: путь указывает на CSV другого бота — чтение пропущено",
                        LogMessageType.Error);
                }

                _lastSignals = new List<StructureBreakSignalRecord>();
                return;
            }

            var records = StructureBreakSignalCsvParser.ParseFile(path);
            _lastSignals = records;
            string fingerprint = StructureBreakSignalCsvParser.BuildFingerprint(records);
            if (!string.IsNullOrEmpty(fingerprint) && fingerprint != _lastLoggedFingerprint)
            {
                _lastLoggedFingerprint = fingerprint;
                SendNewLogMessage($"📥 StructureBreak CSV: {records.Count} Armed", LogMessageType.System);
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

            var records = _lastSignals ?? new List<StructureBreakSignalRecord>();
            HashSet<string> configuredExchanges = GetConfiguredExchangeSet();
            bool skipTradFi = TradFiSkipParamLogic.IsSkipOn(_skipTradFiPerps.ValueString);
            IReadOnlyList<string> foreignPersist = StructureBreakForeignOpenScanner.CollectSymbols(
                StructureBreakOpenPositionStore.DefaultDirectory);
            List<string> journalComments = CollectJournalComments();
            var eligible = records
                .Where(r =>
                    StructureBreakEntryValidation.IsTradeable(r) &&
                    !StructureBreakEntryValidation.IsStale(r, now) &&
                    configuredExchanges.Contains(NormalizeExchangeId(r.ExchangeId)) &&
                    StructureBreakEntryValidation.MeetsMinScore(r, _minScore.ValueDecimal) &&
                    !CoinSkipListLogic.IsSkipped(r.Symbol, _skipCoinsCsv.ValueString, _suffixesToStrip.ValueString) &&
                    (!skipTradFi || !IsTradFiSignal(r)))
                .OrderByDescending(r => r.Score)
                .ToList();

            UpdateConfirmStates(eligible, now);

            int confirmRequired = Math.Max(_confirmCycles.ValueInt, 1);
            HashSet<string> openPositionKeys = GetOpenPositionKeys();
            HashSet<string> openBaseCoins = GetOpenBaseCoins();
            int opened = 0;

            foreach (StructureBreakSignalRecord signal in eligible)
            {
                if (opened >= remainingSlots || IsAtMaxOpenPositions())
                {
                    break;
                }

                if (!StructureBreakEntryValidation.IsSignalFresh(signal, now, _maxSignalAgeMin.ValueInt))
                {
                    continue;
                }

                if (StructureBreakReentryGuard.IsBlocked(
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
                if (!string.IsNullOrEmpty(baseCoin) && openBaseCoins.Contains(baseCoin))
                {
                    continue;
                }

                if (StructureBreakCollisionLogic.HasCollision(
                        signal.Symbol,
                        journalComments,
                        foreignPersist,
                        _suffixesToStrip.ValueString))
                {
                    continue;
                }

                string signalKey = StructureBreakConfirmLogic.BuildSignalKey(signal);
                StructureBreakConfirmState confirmState;
                lock (_sync)
                {
                    _confirmStates.TryGetValue(signalKey, out confirmState);
                }

                if (!StructureBreakConfirmLogic.IsReady(confirmState, confirmRequired))
                {
                    if (confirmState != null && confirmState.CycleCount > 0)
                    {
                        LogConfirmProgress(signalKey, confirmState.CycleCount, confirmRequired);
                    }

                    continue;
                }

                string positionKey = StructureBreakOpenSlot.BuildPositionKey(signal.Symbol, signal.ExchangeId);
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

        private void UpdateConfirmStates(IReadOnlyList<StructureBreakSignalRecord> eligible, DateTime now)
        {
            var seenKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (StructureBreakSignalRecord signal in eligible)
            {
                if (!StructureBreakEntryValidation.IsSignalFresh(signal, now, _maxSignalAgeMin.ValueInt))
                {
                    continue;
                }

                string signalKey = StructureBreakConfirmLogic.BuildSignalKey(signal);
                seenKeys.Add(signalKey);

                lock (_sync)
                {
                    if (!_confirmStates.TryGetValue(signalKey, out StructureBreakConfirmState state))
                    {
                        state = new StructureBreakConfirmState();
                        _confirmStates[signalKey] = state;
                    }

                    StructureBreakConfirmLogic.RegisterCycle(state, signalKey, now);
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

            SendNewLogMessage($"⏳ StructureBreak confirm {cycles}/{required}", LogMessageType.System);
        }

        private bool TryOpenWithSignal(StructureBreakSignalRecord signal, DateTime now)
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
                    $"⛔ StructureBreak TradFi entry blocked: {signal.Symbol} @ {signal.ExchangeId} — {tradFiBlockReason}",
                    LogMessageType.System);
                return false;
            }

            decimal volume = ResolveVolume(tab);
            if (volume <= 0m)
            {
                return false;
            }

            StructureBreakPaperPosition paper = StructureBreakTradeLogic.CreateWorking(signal, volume, now);
            if (paper == null)
            {
                return false;
            }

            if (_usePaperTrading.ValueBool)
            {
                RegisterWorkingSlot(signal, tab, paper, live: null);
                SendNewLogMessage(
                    $"[PAPER] WORKING {paper.Direction} {signal.Symbol} @ POC={signal.Poc} ttl={signal.ValidUntilUtc:u}",
                    LogMessageType.Trade);
                return true;
            }

            if (!StructureBreakOrderGate.ShouldSubmitOrder(paperTrading: false, tab.IsConnected))
            {
                return false;
            }

            Position pos = paper.Direction == StructureBreakDirection.Short
                ? tab.SellAtLimit(volume, signal.Poc, paper.UniqueComment)
                : tab.BuyAtLimit(volume, signal.Poc, paper.UniqueComment);
            if (pos == null)
            {
                return false;
            }

            RegisterWorkingSlot(signal, tab, paper, pos);
            SendNewLogMessage(
                $"📌 StructureBreak LIMIT {paper.Direction} {signal.Symbol} @ POC={signal.Poc}",
                LogMessageType.Trade);
            return true;
        }

        private void RegisterWorkingSlot(
            StructureBreakSignalRecord signal,
            BotTabSimple tab,
            StructureBreakPaperPosition paper,
            Position live)
        {
            int exchangeIndex = ResolveExchangeIndex(signal.ExchangeId);
            var runtimeSlot = new RuntimeOpenSlot
            {
                Tab = tab,
                LivePosition = live,
                Slot = new StructureBreakOpenSlot
                {
                    UniqueComment = paper.UniqueComment,
                    Signal = signal,
                    Paper = paper,
                    ExchangeIndex = exchangeIndex,
                    EntryUtc = paper.ArmedAtUtc
                }
            };

            lock (_sync)
            {
                _openSlots.Add(runtimeSlot);
            }

            ResetConfirmForSignal(signal);
            PersistPaperPositions();
        }

        private void TryManageSlot(RuntimeOpenSlot runtimeSlot, DateTime now)
        {
            if (runtimeSlot?.Slot?.Paper == null)
            {
                return;
            }

            StructureBreakPaperPosition paper = runtimeSlot.Slot.Paper;
            StructureBreakSignalRecord signal = runtimeSlot.Slot.Signal ?? paper.EntrySignal;
            BotTabSimple tab = runtimeSlot.Tab ?? ResolveTab(paper.Symbol, paper.ExchangeId);
            runtimeSlot.Tab = tab;
            Position livePosition = runtimeSlot.LivePosition;

            if (!_usePaperTrading.ValueBool && livePosition != null && livePosition.OpenVolume > 0m &&
                (paper.State == StructureBreakState.Working || paper.State == StructureBreakState.Armed))
            {
                paper.EntryPrice = livePosition.EntryPrice > 0m ? livePosition.EntryPrice : paper.LimitPx;
                paper.EntryUtc = now;
                paper.State = StructureBreakState.Open;
                paper.BeStopPx = StructureBreakTradeLogic.BreakEvenStop(paper.Direction, paper.EntryPrice, BuildRuntimeConfig());
                SendNewLogMessage($"✅ StructureBreak FILL {paper.Symbol} @ {paper.EntryPrice}", LogMessageType.Trade);
            }

            decimal mark = GetMarkPrice(tab);
            if (mark <= 0m)
            {
                return;
            }

            if (paper.State == StructureBreakState.Open || paper.State == StructureBreakState.Tp1Done)
            {
                decimal pnlPct = StructureBreakPnlLogic.CalculatePnlPct(paper.Direction, paper.EntryPrice, mark);
                lock (_sync)
                {
                    if (pnlPct > runtimeSlot.Slot.PeakPnlPct)
                    {
                        runtimeSlot.Slot.PeakPnlPct = pnlPct;
                    }
                }
            }

            var options = new StructureBreakTradeOptions
            {
                Config = BuildRuntimeConfig(),
                OnlyClose = _regime.ValueString == "OnlyClose",
                ThesisExitEnabled = _thesisExitEnabled.ValueBool,
                SimulateLimitFill = _usePaperTrading.ValueBool,
                Live = LookupLiveThesis(paper)
            };

            StructureBreakTradeStep step = StructureBreakTradeLogic.Tick(paper, mark, now, options);
            if (_usePaperTrading.ValueBool)
            {
                PersistPaperPositions();
            }

            if (step.Filled)
            {
                SendNewLogMessage(
                    $"[PAPER] OPEN {paper.Direction} {paper.Symbol} @ {paper.EntryPrice}",
                    LogMessageType.Trade);
            }

            if (step.Tp1Hit && !step.Closed)
            {
                TryCloseLivePartial(tab, livePosition, step.CloseVolume, "StructureBreakTp1");
                PersistPaperPositions();
                SendNewLogMessage(
                    $"[PAPER] TP1 {paper.Symbol} closed={step.CloseVolume} remain={paper.Volume}",
                    LogMessageType.Trade);
            }

            if (!step.Closed)
            {
                return;
            }

            if (string.Equals(step.Reason, "entry ttl", StringComparison.OrdinalIgnoreCase) &&
                !_usePaperTrading.ValueBool)
            {
                if (!StructureBreakOrderGate.ShouldSubmitOrder(false, tab?.IsConnected == true))
                {
                    MaybeLogOfflineCloseSkip(tab, paper.Symbol, "StructureBreakTtl");
                    paper.State = StructureBreakState.Working;
                    return;
                }

                if (livePosition != null)
                {
                    tab.CloseAllOrderToPosition(livePosition);
                }
            }

            if (!_usePaperTrading.ValueBool && livePosition != null && livePosition.OpenVolume > 0m)
            {
                if (!StructureBreakOrderGate.ShouldSubmitOrder(false, tab?.IsConnected == true))
                {
                    MaybeLogOfflineCloseSkip(tab, paper.Symbol, "StructureBreakExit");
                    if (string.Equals(step.Reason, "entry ttl", StringComparison.OrdinalIgnoreCase))
                    {
                        paper.State = StructureBreakState.Working;
                    }
                    else if (paper.Tp1Done)
                    {
                        paper.State = StructureBreakState.Tp1Done;
                    }
                    else
                    {
                        paper.State = StructureBreakState.Open;
                    }

                    paper.Volume = Math.Max(paper.Volume, step.CloseVolume);
                    return;
                }

                tab.CloseAtMarket(livePosition, livePosition.OpenVolume, "StructureBreakExit");
            }

            ClosePaperPosition(tab, paper, mark, step.Reason);
        }

        private void TryCloseLivePartial(BotTabSimple tab, Position livePosition, decimal volume, string signalType)
        {
            if (_usePaperTrading.ValueBool || tab == null || livePosition == null || volume <= 0m)
            {
                return;
            }

            if (!StructureBreakOrderGate.ShouldSubmitOrder(false, tab.IsConnected))
            {
                MaybeLogOfflineCloseSkip(tab, livePosition.SecurityName, signalType);
                return;
            }

            tab.CloseAtMarket(livePosition, volume, signalType);
        }

        private StructureBreakConfig BuildRuntimeConfig()
        {
            return new StructureBreakConfig
            {
                MaxHoldMinutes = _maxHoldMin.ValueInt,
                EntryTtlMinutes = _maxSignalAgeMin.ValueInt,
                CoinCooldownMinutes = _reentryCooldownMin.ValueInt
            };
        }

        private StructureBreakLiveThesis LookupLiveThesis(StructureBreakPaperPosition paper)
        {
            StructureBreakSignalRecord entry = paper?.EntrySignal;
            StructureBreakSignalRecord match = _lastSignals.FirstOrDefault(r =>
                string.Equals(r.Symbol, paper?.Symbol, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(
                    NormalizeExchangeId(r.ExchangeId),
                    NormalizeExchangeId(paper?.ExchangeId),
                    StringComparison.OrdinalIgnoreCase));
            if (match == null || entry == null)
            {
                return null;
            }

            if (match.Funding == entry.Funding && match.LsAccounts == entry.LsAccounts)
            {
                return null;
            }

            return new StructureBreakLiveThesis
            {
                Funding = match.Funding,
                LsAccounts = match.LsAccounts
            };
        }

        private void ClosePaperPosition(BotTabSimple tab, StructureBreakPaperPosition paper, decimal exitPrice, string exitReason)
        {
            if (paper == null)
            {
                return;
            }

            if (tab != null)
            {
                TryCloseOwnedLivePositionsOnTab(tab);
            }

            decimal pnlPct = StructureBreakPnlLogic.CalculatePnlPct(paper.Direction, paper.EntryPrice, exitPrice);
            SendNewLogMessage(
                $"[PAPER] CLOSED {paper.Symbol} — {exitReason} pnl={pnlPct:F2}%",
                LogMessageType.Trade);

            StructureBreakReentryGuard.RegisterClose(
                _reentryBlockedUntilByCoin,
                paper.Symbol,
                paper.ExchangeId,
                DateTime.UtcNow,
                _reentryCooldownMin.ValueInt);

            ClearOpenState(paper.UniqueComment, paper.Symbol, paper.ExchangeId);
        }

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
                $"(IsConnected=false) — ордер не отправляем, ждём reconnect [{signalType}]",
                LogMessageType.System);
        }

        private void TryCloseOwnedLivePositionsOnTab(BotTabSimple tab)
        {
            if (tab?.PositionsOpenAll == null)
            {
                return;
            }

            if (!tab.IsConnected)
            {
                MaybeLogOfflineCloseSkip(tab, null, "StructureBreakPaperSyncClose");
                return;
            }

            foreach (Position pos in tab.PositionsOpenAll.ToList())
            {
                if (pos == null || pos.OpenVolume <= 0m)
                {
                    continue;
                }

                string comment = pos.SignalTypeOpen ?? string.Empty;
                if (!StructureBreakUniqueComment.IsOwn(comment))
                {
                    continue;
                }

                tab.CloseAtMarket(pos, pos.OpenVolume, "StructureBreakPaperSyncClose");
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
                StructureBreakOpenPositionStore.TryRemove(_botInstanceName, uniqueComment);
            }

            PersistPaperPositions();
            _ = symbol;
            _ = exchangeId;
        }

        private void ResetConfirmForSignal(StructureBreakSignalRecord signal)
        {
            string key = StructureBreakConfirmLogic.BuildSignalKey(signal);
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
            if (!_usePaperTrading.ValueBool || string.IsNullOrWhiteSpace(_botInstanceName))
            {
                return;
            }

            List<StructureBreakPaperPosition> papers;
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
                StructureBreakOpenPositionStore.TryClear(_botInstanceName);
                return;
            }

            StructureBreakOpenPositionStore.TrySaveAll(papers, peaks, _botInstanceName);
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

        private List<string> CollectJournalComments()
        {
            var comments = new List<string>();
            foreach (BotTabScreener screener in _screeners)
            {
                if (screener?.Tabs == null)
                {
                    continue;
                }

                foreach (BotTabSimple tab in screener.Tabs)
                {
                    if (tab?.PositionsOpenAll == null)
                    {
                        continue;
                    }

                    foreach (Position pos in tab.PositionsOpenAll)
                    {
                        if (pos != null && pos.OpenVolume > 0m && !string.IsNullOrWhiteSpace(pos.SignalTypeOpen))
                        {
                            comments.Add(pos.SignalTypeOpen);
                        }
                    }
                }
            }

            return comments;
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
                    $"⚠️ StructureBreak provision TryReLoadTabs {coin}@{normalizedExchangeId}: {ex.Message}",
                    LogMessageType.System);
            }

            if (changed > 0)
            {
                string action = listStateBefore == SmartMoneyScreenerProvisionLogic.ListedSecurityState.Inactive
                    ? "IsOn=true"
                    : $"SecuritiesNames +{changed}";
                SendNewLogMessage(
                    $"📎 StructureBreak provision: {coin} → {normalizedExchangeId} ({action})",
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
                $"❌ StructureBreak: монета {coin} не найдена на screener ({exchangeId}). " +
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

            return StructureBreakVolumeLogic.ResolveVolume(new SmartMoneyVolumeRequest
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

        private static decimal GetMarkPrice(BotTabSimple tab)
        {
            if (tab == null)
            {
                return 0m;
            }

            decimal bid = tab.PriceBestBid;
            decimal ask = tab.PriceBestAsk;
            if (bid > 0m && ask > 0m)
            {
                return (bid + ask) / 2m;
            }

            return ask > 0m ? ask : bid;
        }

        private void TryRestoreAllOpenPaperPositions()
        {
            if (!_usePaperTrading.ValueBool || string.IsNullOrWhiteSpace(_botInstanceName))
            {
                return;
            }

            if (!StructureBreakOpenPositionStore.TryLoadAll(
                    _botInstanceName,
                    out List<StructureBreakPaperPosition> papers,
                    out List<decimal> peakPnlValues))
            {
                return;
            }

            int restored = 0;
            for (int i = 0; i < papers.Count; i++)
            {
                StructureBreakPaperPosition paper = papers[i];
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
                    $"♻️ StructureBreak open pending restore: {paper.Symbol} @ {paper.ExchangeId}",
                    LogMessageType.System);
            }

            if (restored > 0)
            {
                SendNewLogMessage($"♻️ StructureBreak paper restored: {restored} position(s)", LogMessageType.System);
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

            if (!StructureBreakOpenPositionStore.TryLoadAll(
                    _botInstanceName,
                    out List<StructureBreakPaperPosition> papers,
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
                StructureBreakPaperPosition paper = papers[i];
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
                        $"♻️ StructureBreak paper restored: {paper.Symbol} {paper.Direction}",
                        LogMessageType.System);
                }
            }
        }

        private bool ApplyRestoredPaperPosition(StructureBreakPaperPosition paper, decimal peakPnlPct)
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

            StructureBreakSignalRecord signal = paper.EntrySignal ?? new StructureBreakSignalRecord
            {
                Symbol = paper.Symbol,
                ExchangeId = paper.ExchangeId,
                Direction = paper.Direction == StructureBreakDirection.Short ? "Short" : "Long",
                Poc = paper.LimitPx,
                StopPx = paper.StopPx,
                Tp1Px = paper.Tp1Px,
                Tp2Px = paper.Tp2Px,
                Score = paper.ScoreAtEntry,
                ValidUntilUtc = paper.ValidUntilUtc
            };

            int exchangeIndex = ResolveExchangeIndex(paper.ExchangeId);
            var runtimeSlot = new RuntimeOpenSlot
            {
                Tab = tab,
                Slot = new StructureBreakOpenSlot
                {
                    UniqueComment = paper.UniqueComment,
                    Signal = signal,
                    Paper = paper,
                    ExchangeIndex = exchangeIndex,
                    EntryUtc = paper.EntryUtc.Year > 1970 ? paper.EntryUtc : paper.ArmedAtUtc,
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

            SendNewLogMessage($"⚠️ StructureBreak: вкладка не найдена для {symbol} @ {exchangeId}", LogMessageType.System);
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

        private bool IsTradFiSignal(StructureBreakSignalRecord signal)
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
                    StructureBreakSignalRecord sig = slot?.Slot?.Signal ?? slot?.Slot?.Paper?.EntrySignal;
                    if (sig != null && IsTradFiSignal(sig))
                    {
                        n++;
                    }
                }

                return n;
            }
        }

        private bool TryPassTradFiEntryGates(
            StructureBreakSignalRecord signal,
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
            return !SmartMoneyTradFiLogic.ShouldBlockByTabNotReady(isTradFi, closed, isActiv, unknown, bookOk, out reason);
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

            _lastSignals = new List<StructureBreakSignalRecord>();
            _screeners.Clear();
        }

        public override string GetNameStrategyType() => StructureBreakSqueezeVersion.ExecutorBotName;
    }
}
