using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using OsEngine;
using FundingEntity = OsEngine.Entity.Funding;
using OsEngine.Entity;
using OsEngine.Logging;
using OsEngine.Market;
using OsEngine.Market.Connectors;
using OsEngine.Market.Servers;
using OsEngine.OsTrader.Panels;
using OsEngine.OsTrader.Panels.Tab;
using OsEngine.Robots.Arbitrage.FundingSignals;

namespace OsEngine.Robots.Arbitrage
{
    internal readonly struct JournalLegBinding
    {
        public int ScreenerIdx { get; init; }
        public int Row { get; init; }
        public string ScreenerName { get; init; }
        public string ConnectorSymbol { get; init; }
        public string PairCoin { get; init; }
        public string UniqueComment { get; init; }
        public int PositionNumber { get; init; }
        public bool IsLong { get; init; }
        public BotTabSimple Tab { get; init; }
    }

    /// <summary>
    /// Connect/Disconnect, кэши вкладок и funding, ready-status, session exclusions.
    /// </summary>
    internal sealed class FundingSignalConnectionManager
    {
        private const int MinConnections = 2;
        private static readonly TimeSpan MemoryCleanupInterval = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan FundingEventThrottle = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan FundingPinLogThrottle = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan JournalPinAuditInterval = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan ReloadSecuritiesThrottle =
            CarryTradeCoinProvisionLogic.DefaultReloadSecuritiesThrottle;
        private static readonly TimeSpan FullEnforceScanInterval =
            CarryTradeSelectiveEnforceLogic.DefaultFullScanInterval;
        private static readonly TimeSpan EnforceStatsLogInterval = TimeSpan.FromMinutes(5);

        private readonly FundingSignalCarryTradeBot _bot;
        private readonly FundingSignalBotSharedState _shared;
        private readonly List<BotTabScreener> _screeners;
        private readonly Dictionary<BotTabSimple, FundingTabSubscription> _fundingSubscriptions =
            new Dictionary<BotTabSimple, FundingTabSubscription>();
        private readonly object _fundingSubscriptionsSync = new object();
        private System.Threading.Timer _startupEnforceTimer;
        private int _startupEnforceTicks;
        private DateTime _lastScreenerRefreshUtc = DateTime.MinValue;
        private int _screenerRefreshInProgress;

        public bool IsScreenerRefreshInProgress =>
            Volatile.Read(ref _screenerRefreshInProgress) != 0;
        private DateTime _lastWarmCapLog = DateTime.MinValue;
        private DateTime _lastWarmTierLog = DateTime.MinValue;
        private readonly Dictionary<string, DateTime> _lastFundingPinLog =
            new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<int, DateTime> _lastReloadSecuritiesUtc = new Dictionary<int, DateTime>();
        private readonly HashSet<BotTabSimple> _enforceEventsOnTabs = new HashSet<BotTabSimple>();
        private DateTime _lastFullEnforceScanUtc = DateTime.MinValue;
        private DateTime _lastEnforceStatsLogUtc = DateTime.MinValue;
        private bool _largeScreenerTrimWarningSent;
        private bool _autoTrimPending;
        private string _autoTrimReason = string.Empty;
        private DateTime _lastAutoTrimUtc = DateTime.MinValue;
        private static readonly TimeSpan AutoTrimThrottle = CarryTradeScreenerTrimLogic.DefaultAutoTrimThrottle;
        private static readonly TimeSpan PeriodicSafeModeTrimInterval =
            CarryTradeScreenerTrimLogic.DefaultPeriodicSafeModeTrimInterval;
        private static readonly TimeSpan PeriodicIdleTrimInterval =
            CarryTradeScreenerTrimLogic.DefaultPeriodicIdleTrimInterval;
        private DateTime _lastStaleTabWakeUtc = DateTime.MinValue;
        private static readonly TimeSpan StaleTabWakeThrottle = CarryTradeStaleTabWakeLogic.DefaultWakeThrottle;
        private DateTime _lastExchangeHealthProbeUtc = DateTime.MinValue;
        private readonly Dictionary<string, DateTime> _exchangeUnhealthySinceUtc =
            new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DateTime> _exchangeLastSoftWakeUtc =
            new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DateTime> _exchangeLastHardReconnectUtc =
            new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DateTime> _exchangeLastStartServerUtc =
            new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DateTime> _exchangeDisconnectSinceUtc =
            new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DateTime> _exchangeLastHealthAlertUtc =
            new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<BotTabSimple, string> _tabWarmReasons = new Dictionary<BotTabSimple, string>();
        private DateTime _lastJournalPinAuditUtc = DateTime.MinValue;
        private DateTime _lastJournalMapLogUtc = DateTime.MinValue;
        private DateTime _lastJournalGridRefreshUtc = DateTime.MinValue;
        private static readonly TimeSpan JournalGridRefreshInterval = TimeSpan.FromSeconds(30);
        private readonly Dictionary<string, WarmLegDiagnosticState> _warmLegDiagnostics =
            new Dictionary<string, WarmLegDiagnosticState>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _coinTradeReadyLogged =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DateTime> _lastConnectLog =
            new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private bool _fundingPinBatchActive;
        private readonly List<string> _fundingPinBatchLines = new List<string>();
        private bool _connectBatchActive;
        private readonly List<string> _connectBatchLines = new List<string>();

        private sealed class WarmLegDiagnosticState
        {
            public bool Connected;
            public bool Ready;
            public DateTime ConnectedSinceUtc = DateTime.MinValue;
        }

        public FundingSignalConnectionManager(
            FundingSignalCarryTradeBot bot,
            FundingSignalBotSharedState shared,
            List<BotTabScreener> screeners)
        {
            _bot = bot;
            _shared = shared;
            _screeners = screeners;
        }

        public int ReadyCount => _shared.IsReady.Count(b => b);
        public bool CanTrade => ReadyCount >= MinConnections;

        /// <summary>
        /// Число бирж, у которых ready вкладка конкретной монеты из сигнала (не FirstOrDefault на Screener).
        /// </summary>
        public int CountReadySignalScreeners()
        {
            var ready = new HashSet<int>();
            foreach (var pair in SnapshotActiveTradePairs())
            {
                if (!CarryTradePairCoinGuard.TryGetCoin(pair, out string coin))
                {
                    continue;
                }

                if (IsLegReady(pair.LongExIdx, coin))
                {
                    ready.Add(pair.LongExIdx);
                }

                if (IsLegReady(pair.ShortExIdx, coin))
                {
                    ready.Add(pair.ShortExIdx);
                }
            }

            return ready.Count;
        }

        public bool CanTradeSignalPairs => CountReadySignalScreeners() >= MinConnections;

        public bool IsLegReady(int screenerIdx, string baseCoin)
        {
            if (string.IsNullOrWhiteSpace(baseCoin))
            {
                return false;
            }

            return IsTabReady(GetTabOrFind(screenerIdx, baseCoin));
        }

        public static bool IsTabReady(BotTabSimple tab)
        {
            return tab != null && tab.EventsIsOn && tab.IsConnected && tab.IsReadyToTrade && tab.Connector != null;
        }

        public static string DescribeTabReadiness(BotTabSimple tab)
        {
            if (tab == null)
            {
                return "tab=null";
            }

            return $"EventsIsOn={tab.EventsIsOn}, IsConnected={tab.IsConnected}, IsReadyToTrade={tab.IsReadyToTrade}";
        }

        public BotTabSimple GetTabOrFind(int screenerIdx, string baseCoin)
        {
            var tab = GetTab(screenerIdx, baseCoin);
            return tab ?? FindTabForCoin(screenerIdx, baseCoin);
        }

        /// <summary>
        /// Вкладка ноги пары: journal-pin (comment/pos#) приоритетнее GetTabOrFind(coin) после remap screener.
        /// </summary>
        public BotTabSimple ResolveLegTab(CarryTradePair pair, bool isLong)
        {
            if (pair == null)
            {
                return null;
            }

            ResolvePairTabs(pair, out BotTabSimple tLong, out BotTabSimple tShort);
            return isLong ? tLong : tShort;
        }

        public void ResolvePairTabs(CarryTradePair pair, out BotTabSimple tLong, out BotTabSimple tShort)
        {
            tLong = null;
            tShort = null;
            if (pair == null)
            {
                return;
            }

            if (CarryTradeLegTabResolver.ShouldPreferJournal(pair))
            {
                IReadOnlyList<CarryTradeLegTabBinding> bindingIndex = BuildLegTabBindingIndex();
                List<JournalLegBinding> journalBindings = SnapshotJournalLegBindings();

                if (CarryTradeLegTabResolver.TrySelectBinding(pair, isLong: true, bindingIndex, out CarryTradeLegTabBinding longPick))
                {
                    tLong = FindJournalTab(journalBindings, longPick);
                }

                if (CarryTradeLegTabResolver.TrySelectBinding(pair, isLong: false, bindingIndex, out CarryTradeLegTabBinding shortPick))
                {
                    tShort = FindJournalTab(journalBindings, shortPick);
                }
            }

            if (!CarryTradePairCoinGuard.TryGetCoin(pair, out string coin))
            {
                return;
            }

            tLong ??= GetTabOrFind(pair.LongExIdx, coin);
            tShort ??= GetTabOrFind(pair.ShortExIdx, coin);
        }

        public bool IsPairLegReady(CarryTradePair pair, bool isLong)
        {
            return IsTabReady(ResolveLegTab(pair, isLong));
        }

        private IReadOnlyList<CarryTradeLegTabBinding> BuildLegTabBindingIndex()
        {
            var list = new List<CarryTradeLegTabBinding>();
            foreach (JournalLegBinding binding in SnapshotJournalLegBindings())
            {
                list.Add(new CarryTradeLegTabBinding
                {
                    UniqueComment = binding.UniqueComment,
                    ScreenerIdx = binding.ScreenerIdx,
                    PositionNumber = binding.PositionNumber,
                    IsLong = binding.IsLong
                });
            }

            return list;
        }

        private static BotTabSimple FindJournalTab(
            IReadOnlyList<JournalLegBinding> bindings,
            CarryTradeLegTabBinding selected)
        {
            if (bindings == null)
            {
                return null;
            }

            foreach (JournalLegBinding binding in bindings)
            {
                if (binding.Tab == null)
                {
                    continue;
                }

                if (binding.ScreenerIdx == selected.ScreenerIdx
                    && binding.PositionNumber == selected.PositionNumber
                    && binding.IsLong == selected.IsLong
                    && string.Equals(binding.UniqueComment, selected.UniqueComment, StringComparison.Ordinal))
                {
                    return binding.Tab;
                }
            }

            return null;
        }

        public void StartStartupConnectionEnforcement()
        {
            StopStartupConnectionEnforcement();
            _startupEnforceTicks = 0;

            MainWindow.GetDispatcher.BeginInvoke(() =>
            {
                if (_shared.IsDisposed)
                {
                    return;
                }

                try
                {
                    EnsureBaselineCoinsOnAllScreeners();
                    DisconnectAllCoins();
                    EnforceSelectiveConnection();
                    _bot.Ui.ScheduleConnectionsTableUpdate();
                }
                catch (Exception ex) when (ex is OverflowException || ex is InvalidOperationException || ex is IndexOutOfRangeException)
                {
                    _bot.SendBotLog($"⚠️ StartupEnforcement initial: {ex.GetType().Name} — {ex.Message}", LogMessageType.Error);
                }
            });

            _startupEnforceTimer = new System.Threading.Timer(_ =>
            {
                if (_shared.IsDisposed)
                {
                    return;
                }

                _startupEnforceTicks++;
                MainWindow.GetDispatcher.BeginInvoke(() =>
                {
                    if (_shared.IsDisposed)
                    {
                        return;
                    }

                    try
                    {
                        EnforceSelectiveConnection();
                        _bot.Ui.ScheduleConnectionsTableUpdate();
                    }
                    catch (Exception ex) when (ex is OverflowException || ex is InvalidOperationException || ex is ArgumentException || ex is IndexOutOfRangeException)
                    {
                        _bot.SendBotLog($"⚠️ StartupEnforcement tick {_startupEnforceTicks}: {ex.GetType().Name} — {ex.Message}", LogMessageType.Error);
                    }
                });

                if (_startupEnforceTicks >= 20)
                {
                    StopStartupConnectionEnforcement();
                }
            }, null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3));
        }

        public void StopStartupConnectionEnforcement()
        {
            if (_startupEnforceTimer == null)
            {
                return;
            }

            _startupEnforceTimer.Change(Timeout.Infinite, Timeout.Infinite);
            _startupEnforceTimer.Dispose();
            _startupEnforceTimer = null;
        }

        public void SubscribeScreenerTabEvents(int count)
        {
            for (int i = 0; i < count && i < _screeners.Count; i++)
            {
                _screeners[i].NewTabCreateEvent += OnScreenerNewTabCreated;
            }
        }

        public void UnsubscribeScreenerTabEvents()
        {
            foreach (var screener in _screeners)
            {
                screener.NewTabCreateEvent -= OnScreenerNewTabCreated;
            }
        }

        public void SyncFundingEventSubscriptions()
        {
            if (_shared.IsDisposed || !CarryTradeRegimeLogic.IsMonitoringActive(_bot.Regime.ValueString))
            {
                UnsubscribeAllFundingEvents();
                return;
            }

            try
            {
                var shouldSubscribe = new HashSet<BotTabSimple>();

                foreach (var tab in GetAllowedSignalTabs())
                {
                    if (tab != null && tab.EventsIsOn)
                    {
                        shouldSubscribe.Add(tab);
                    }
                }

                List<BotTabSimple> connectedSnapshot;
                lock (_bot.Sync)
                {
                    connectedSnapshot = _shared.ConnectedTabs.ToList();
                }

                foreach (var tab in connectedSnapshot)
                {
                    if (tab != null && tab.EventsIsOn)
                    {
                        shouldSubscribe.Add(tab);
                    }
                }

                List<BotTabSimple> currentKeys = SnapshotFundingSubscriptionKeys();

                foreach (var tab in currentKeys)
                {
                    if (!shouldSubscribe.Contains(tab))
                    {
                        TryUnsubscribeFundingEvents(tab);
                    }
                }

                foreach (var tab in shouldSubscribe)
                {
                    int screenerIdx = ResolveScreenerIdx(tab);
                    if (screenerIdx >= 0)
                    {
                        TrySubscribeFundingEvents(tab, screenerIdx);
                    }
                }
            }
            catch (OverflowException)
            {
            }
            catch (IndexOutOfRangeException)
            {
            }
            catch (InvalidOperationException)
            {
            }
        }

        private List<BotTabSimple> SnapshotFundingSubscriptionKeys()
        {
            lock (_fundingSubscriptionsSync)
            {
                try
                {
                    return _fundingSubscriptions.Keys.ToList();
                }
                catch (Exception ex) when (ex is OverflowException || ex is InvalidOperationException || ex is IndexOutOfRangeException)
                {
                    return new List<BotTabSimple>();
                }
            }
        }

        public void UnsubscribeAllFundingEvents()
        {
            List<BotTabSimple> keys = SnapshotFundingSubscriptionKeys();

            foreach (var tab in keys)
            {
                TryUnsubscribeFundingEvents(tab);
            }

            lock (_bot.Sync)
            {
                _shared.LastFundingEventByTab.Clear();
            }
        }

        private void TrySubscribeFundingEvents(BotTabSimple tab, int screenerIdx)
        {
            if (tab?.Connector == null)
            {
                return;
            }

            lock (_fundingSubscriptionsSync)
            {
                if (_fundingSubscriptions.TryGetValue(tab, out FundingTabSubscription existing) &&
                    ReferenceEquals(existing.Connector, tab.Connector))
                {
                    return;
                }

                if (existing != null)
                {
                    DetachFundingSubscription(existing);
                    _fundingSubscriptions.Remove(tab);
                    lock (_bot.Sync)
                    {
                        _shared.LastFundingEventByTab.Remove(tab);
                    }
                }

                var subscription = new FundingTabSubscription
                {
                    Connector = tab.Connector,
                    Handler = _ => OnConnectorFundingChanged(tab, screenerIdx)
                };
                _fundingSubscriptions[tab] = subscription;
                subscription.Connector.FundingChangedEvent += subscription.Handler;
            }
        }

        private void TryUnsubscribeFundingEvents(BotTabSimple tab)
        {
            if (tab == null)
            {
                return;
            }

            lock (_fundingSubscriptionsSync)
            {
                if (_fundingSubscriptions.TryGetValue(tab, out FundingTabSubscription subscription))
                {
                    DetachFundingSubscription(subscription);
                    _fundingSubscriptions.Remove(tab);
                }
            }

            lock (_bot.Sync)
            {
                _shared.LastFundingEventByTab.Remove(tab);
            }
        }

        private static void DetachFundingSubscription(FundingTabSubscription subscription)
        {
            if (subscription?.Connector == null || subscription.Handler == null)
            {
                return;
            }

            subscription.Connector.FundingChangedEvent -= subscription.Handler;
        }

        private void OnConnectorFundingChanged(BotTabSimple tab, int screenerIdx)
        {
            if (_shared.IsDisposed || !CarryTradeRegimeLogic.IsMonitoringActive(_bot.Regime.ValueString) || tab == null || !tab.EventsIsOn || tab.Connector == null)
            {
                return;
            }

            var now = DateTime.UtcNow;
            if (!TabEventThrottle.ShouldProcess(_bot.Sync, _shared.LastFundingEventByTab, tab, FundingEventThrottle, now))
            {
                return;
            }

            string securityName = CoinNameNormalizer.GetBaseCoinName(
                tab.Connector.SecurityName,
                _bot.SuffixesToStrip.ValueString);

            if (string.IsNullOrEmpty(securityName))
            {
                return;
            }

            UpdateFundingFromOsEngine(tab, securityName, screenerIdx, now);

            foreach (var pair in SnapshotActiveTradePairs())
            {
                if (!CarryTradePairCoinGuard.TryGetCoin(pair, out string coin) ||
                    !coin.Equals(securityName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (pair.LongExIdx == screenerIdx || pair.ShortExIdx == screenerIdx)
                {
                    RefreshPairFundingTimes(pair);
                }
            }
        }

        private int ResolveScreenerIdx(BotTabSimple tab)
        {
            for (int i = 0; i < _screeners.Count; i++)
            {
                if (SnapshotScreenerTabs(i).Contains(tab))
                {
                    return i;
                }
            }

            return -1;
        }

        private static bool TabMayHaveOpenPositions(BotTabSimple tab)
        {
            try
            {
                // PositionsAll getter may return null (Journal.AllPosition catch)
                // or NRE on a second call if the journal is mid-rebuild (BICO 24.08 poll).
                List<Position> all = tab?.PositionsAll;
                return all != null && all.Count > 0;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool IsJournalOpenCarryLeg(Position pos)
        {
            return pos != null
                && (pos.State == PositionStateType.Open
                    || pos.State == PositionStateType.Opening
                    || pos.State == PositionStateType.Closing)
                && CarryTradeJournalLegTabPolicy.IsCarryTradeOpenComment(pos.SignalTypeOpen);
        }

        private static bool TabHasOpenCarryLegs(BotTabSimple tab)
        {
            if (tab?.PositionsAll == null)
            {
                return false;
            }

            foreach (Position pos in CarryTradeJournalSnapshot.SnapshotPositions(tab.PositionsAll))
            {
                if (IsJournalOpenCarryLeg(pos))
                {
                    return true;
                }
            }

            return false;
        }

        private static int CountOpenCarryLegsOnTab(BotTabSimple tab)
        {
            if (tab?.PositionsAll == null)
            {
                return 0;
            }

            int count = 0;
            foreach (Position pos in CarryTradeJournalSnapshot.SnapshotPositions(tab.PositionsAll))
            {
                if (IsJournalOpenCarryLeg(pos))
                {
                    count++;
                }
            }

            return count;
        }

        internal bool HasOpenCarryLegs(BotTabSimple tab) => TabHasOpenCarryLegs(tab);

        internal int GetOpenCarryLegCount(BotTabSimple tab) => CountOpenCarryLegsOnTab(tab);

        internal int FindTabRowIndex(int screenerIdx, BotTabSimple tab)
        {
            if (screenerIdx < 0 || screenerIdx >= _screeners.Count || tab == null)
            {
                return -1;
            }

            List<BotTabSimple> tabs = SnapshotScreenerTabs(screenerIdx);
            for (int i = 0; i < tabs.Count; i++)
            {
                if (ReferenceEquals(tabs[i], tab))
                {
                    return i;
                }
            }

            return -1;
        }

        internal string DescribeOpenLegCoins(BotTabSimple tab)
        {
            return DescribeOpenLegsFromComments(tab, includeComments: false);
        }

        internal string DescribeOpenLegComments(BotTabSimple tab)
        {
            return DescribeOpenLegsFromComments(tab, includeComments: true);
        }

        internal List<JournalLegBinding> SnapshotJournalLegBindings()
        {
            var bindings = new List<JournalLegBinding>();

            for (int i = 0; i < _screeners.Count; i++)
            {
                string screenerName = _screeners[i].TabName;
                foreach (BotTabSimple tab in SnapshotScreenerTabs(i))
                {
                    if (!TabMayHaveOpenPositions(tab))
                    {
                        continue;
                    }

                    int row = FindTabRowIndex(i, tab);
                    string connector = tab.Connector?.SecurityName ?? "?";

                    foreach (Position pos in CarryTradeJournalSnapshot.SnapshotPositions(tab.PositionsAll))
                    {
                        if (!IsJournalOpenCarryLeg(pos)
                            || !CarryTradeJournalLegTabPolicy.TryParsePairCoin(pos.SignalTypeOpen, out string pairCoin))
                        {
                            continue;
                        }

                        bindings.Add(new JournalLegBinding
                        {
                            ScreenerIdx = i,
                            Row = row,
                            ScreenerName = screenerName,
                            ConnectorSymbol = connector,
                            PairCoin = pairCoin,
                            UniqueComment = pos.SignalTypeOpen,
                            PositionNumber = pos.Number,
                            IsLong = pos.Direction == Side.Buy,
                            Tab = tab
                        });
                    }
                }
            }

            return bindings;
        }

        private static string DescribeOpenLegsFromComments(BotTabSimple tab, bool includeComments)
        {
            if (tab?.PositionsAll == null)
            {
                return string.Empty;
            }

            var parts = new List<string>();
            foreach (Position pos in CarryTradeJournalSnapshot.SnapshotPositions(tab.PositionsAll))
            {
                if (!IsJournalOpenCarryLeg(pos))
                {
                    continue;
                }

                if (!CarryTradeJournalLegTabPolicy.TryParsePairCoin(pos.SignalTypeOpen, out string pairCoin))
                {
                    continue;
                }

                string part = CarryTradeJournalLegTabPolicy.FormatLegBinding(pos.SignalTypeOpen, pos.Number);
                if (includeComments && !string.IsNullOrEmpty(pos.SignalTypeOpen))
                {
                    part += $" ({pos.SignalTypeOpen})";
                }

                parts.Add(part);
            }

            return parts.Count == 0
                ? string.Empty
                : string.Join("; ", parts);
        }

        private void CollectTabsForArbitragePair(CarryTradePair pair, HashSet<BotTabSimple> target)
        {
            if (pair == null || target == null)
            {
                return;
            }

            foreach (JournalLegBinding binding in SnapshotJournalLegBindings())
            {
                if (CarryTradeJournalLegTabPolicy.MatchesPairLeg(
                        binding.UniqueComment,
                        binding.PositionNumber,
                        pair))
                {
                    target.Add(binding.Tab);
                }
            }
        }

        public void DisconnectAllCoins()
        {
            UnsubscribeAllFundingEvents();

            lock (_bot.Sync)
            {
                _shared.ConnectedTabs.Clear();
            }

            foreach (var screener in _screeners)
            {
                foreach (var tab in SnapshotScreenerTabs(screener))
                {
                    if (tab != null && tab.EventsIsOn && !TabHasOpenCarryLegs(tab))
                    {
                        tab.EventsIsOn = false;
                    }
                }
            }

            for (int i = 0; i < _shared.TabCaches.Count; i++)
            {
                _shared.TabCaches[i].Clear();
            }

            _bot.SendBotLog("🔌 Все монеты переведены в Disconnect (EventsIsOn=false)", LogMessageType.System);
            _bot.Ui.ScheduleConnectionsTableUpdate();
        }

        public void EnsureOpenLegTabsConnected(CarryTradePair pair)
        {
            if (!OpenPositionConnectionPolicy.PairHasOpenLegs(pair))
            {
                return;
            }

            bool changed = false;
            ResolvePairTabs(pair, out BotTabSimple tLong, out BotTabSimple tShort);
            var tabs = new HashSet<BotTabSimple> { tLong, tShort };

            CollectTabsForArbitragePair(pair, tabs);

            foreach (var tab in tabs)
            {
                if (tab == null || _shared.ManuallyDisconnectedTabs.Contains(tab))
                {
                    continue;
                }

                if (!tab.EventsIsOn)
                {
                    tab.EventsIsOn = true;
                    changed = true;
                }

                lock (_bot.Sync)
                {
                    if (!_shared.ConnectedTabs.Contains(tab))
                    {
                        _shared.ConnectedTabs.Add(tab);
                    }
                }
            }

            if (changed)
            {
                RebuildTabCaches();
            }
        }

        /// <summary>
        /// Подключает все вкладки скринеров, на которых в journal есть открытые carry-ноги.
        /// Вызывается до EnforceSelectiveConnection, чтобы сироты не оставались с EventsIsOn=false.
        /// </summary>
        public void EnsureJournalLegTabsConnected()
        {
            bool changed = false;

            foreach (JournalLegBinding binding in SnapshotJournalLegBindings())
            {
                BotTabSimple tab = binding.Tab;
                if (tab == null || _shared.ManuallyDisconnectedTabs.Contains(tab))
                {
                    continue;
                }

                if (!tab.EventsIsOn)
                {
                    tab.EventsIsOn = true;
                    changed = true;
                }

                lock (_bot.Sync)
                {
                    if (!_shared.ConnectedTabs.Contains(tab))
                    {
                        _shared.ConnectedTabs.Add(tab);
                    }
                }

                _enforceEventsOnTabs.Add(tab);
                _bot.PositionLifecycle?.WireTab(tab);
            }

            if (changed)
            {
                RebuildTabCaches();
            }

            RefreshJournalLegScreenerGrids(force: false);
        }

        /// <summary>
        /// Обновляет колонку «Поз.» в grid скринера для вкладок с открытыми carry-ногами.
        /// Позиции привязаны к номеру строки (Tabs[i]), а не к текущему символу в другой строке.
        /// </summary>
        public void RefreshJournalLegScreenerGrids(bool force)
        {
            var now = DateTime.UtcNow;
            if (!force
                && _lastJournalGridRefreshUtc != DateTime.MinValue
                && (now - _lastJournalGridRefreshUtc) < JournalGridRefreshInterval)
            {
                return;
            }

            _lastJournalGridRefreshUtc = now;

            MainWindow.GetDispatcher.BeginInvoke(() =>
            {
                if (_shared.IsDisposed)
                {
                    return;
                }

                try
                {
                    for (int i = 0; i < _screeners.Count; i++)
                    {
                        BotTabScreener screener = _screeners[i];
                        if (screener?.SecuritiesDataGrid == null)
                        {
                            continue;
                        }

                        foreach (BotTabSimple tab in SnapshotScreenerTabs(i))
                        {
                            if (TabHasOpenCarryLegs(tab))
                            {
                                BotTabScreener.PaintLastBidAsk(tab, screener.SecuritiesDataGrid);
                            }
                        }
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException || ex is IndexOutOfRangeException)
                {
                    if (_bot.ShouldLogLegacyDebug)
                    {
                        _bot.SendBotLog($"⚠️ Journal grid refresh: {ex.Message}", LogMessageType.System);
                    }
                }
            });
        }

        /// <summary>
        /// Карта: на какой строке скринера лежат открытые carry-ноги (connector может отличаться от монеты в позиции).
        /// </summary>
        public void LogJournalLegTabMap()
        {
            var now = DateTime.UtcNow;
            if (_lastJournalMapLogUtc != DateTime.MinValue && (now - _lastJournalMapLogUtc) < JournalPinAuditInterval)
            {
                return;
            }

            var parts = new List<string>();
            int totalLegs = 0;

            foreach (JournalLegBinding binding in SnapshotJournalLegBindings())
            {
                totalLegs++;
                parts.Add(
                    $"{binding.ScreenerName}#{binding.Row} " +
                    $"{binding.PairCoin} pos#{binding.PositionNumber} " +
                    $"comment={binding.UniqueComment} connector={binding.ConnectorSymbol}");
            }

            if (parts.Count == 0)
            {
                return;
            }

            _lastJournalMapLogUtc = now;
            _bot.SendBotLog(
                $"📍 Open carry legs by comment: {totalLegs} ног — " +
                $"строка # = row в screener grid ({string.Join("; ", parts.Take(8))}" +
                (parts.Count > 8 ? "…" : string.Empty) + ")",
                LogMessageType.System);
        }

        public void EnsureAllOpenLegTabsConnected()
        {
            foreach (var pair in SnapshotAllTradePairs())
            {
                EnsureOpenLegTabsConnected(pair);
            }

            SyncFundingEventSubscriptions();
        }

        public void EnforceSelectiveConnection()
        {
            EnforceSelectiveConnection(forceFullScan: false);
        }

        public void EnforceSelectiveConnection(bool forceFullScan)
        {
            DateTime now = DateTime.UtcNow;
            List<JournalLegBinding> journalBindings = SnapshotJournalLegBindings();
            HashSet<BotTabSimple> journalTabs = BuildJournalTabSet(journalBindings);
            HashSet<BotTabSimple> allowed = GetAllowedSignalTabs(journalBindings, journalTabs);

            bool fullScan = forceFullScan
                || CarryTradeSelectiveEnforceLogic.ShouldRunFullScreenerScan(
                    _lastFullEnforceScanUtc,
                    now,
                    FullEnforceScanInterval);

            IEnumerable<BotTabSimple> tabsToProcess = fullScan
                ? EnumerateAllScreenerTabs()
                : CollectManagedTabsForSelectiveEnforce(allowed, journalTabs);

            List<BotTabSimple> orderedTabs = tabsToProcess
                .Where(t => t != null)
                .OrderBy(t => CarryTradeExchangeWarmPriority.GetConnectPriority(GetExchangeId(TryFindScreenerIndex(t))))
                .ThenBy(t => t.Connector?.SecurityName ?? t.TabName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            int processed = 0;
            foreach (BotTabSimple tab in orderedTabs)
            {
                if (tab == null)
                {
                    continue;
                }

                processed++;
                bool shouldConnect = tab != null && CarryTradeSelectiveEnforceLogic.ShouldConnectTab(
                    _shared.ManuallyDisconnectedTabs.Contains(tab),
                    allowed.Contains(tab),
                    journalTabs.Contains(tab));

                bool wasOn = tab.EventsIsOn;
                if (wasOn != shouldConnect)
                {
                    if (shouldConnect)
                    {
                        ForceReconnectTab(tab);
                        _enforceEventsOnTabs.Add(tab);
                    }
                    else
                    {
                        tab.EventsIsOn = false;
                        _enforceEventsOnTabs.Remove(tab);
                    }

                    if (_bot.ShouldLogLegacyDebug)
                    {
                        OnWarmTabConnectionChanged(tab, shouldConnect, wasOn);
                    }
                }
                else if (shouldConnect)
                {
                    _enforceEventsOnTabs.Add(tab);
                }
            }

            if (fullScan)
            {
                _lastFullEnforceScanUtc = now;
            }

            lock (_bot.Sync)
            {
                _shared.ConnectedTabs.Clear();
                foreach (BotTabSimple tab in allowed)
                {
                    if (tab != null && tab.EventsIsOn && !_shared.ConnectedTabs.Contains(tab))
                    {
                        _shared.ConnectedTabs.Add(tab);
                    }
                }
            }

            SyncFundingEventSubscriptions();

            if (_bot.ShouldLogLegacyDebug)
            {
                TrackWarmReadyTransitions();
            }

            MaybeLogEnforceStats(processed, fullScan, now);
        }

        private static HashSet<BotTabSimple> BuildJournalTabSet(IReadOnlyList<JournalLegBinding> journalBindings)
        {
            var journalTabs = new HashSet<BotTabSimple>();
            if (journalBindings == null)
            {
                return journalTabs;
            }

            foreach (JournalLegBinding binding in journalBindings)
            {
                if (binding.Tab != null)
                {
                    journalTabs.Add(binding.Tab);
                }
            }

            return journalTabs;
        }

        private HashSet<BotTabSimple> CollectManagedTabsForSelectiveEnforce(
            HashSet<BotTabSimple> allowed,
            HashSet<BotTabSimple> journalTabs)
        {
            var managed = new HashSet<BotTabSimple>();

            foreach (BotTabSimple tab in allowed)
            {
                if (tab != null)
                {
                    managed.Add(tab);
                }
            }

            foreach (BotTabSimple tab in journalTabs)
            {
                if (tab != null)
                {
                    managed.Add(tab);
                }
            }

            foreach (BotTabSimple tab in SnapshotConnectedTabs())
            {
                if (tab != null)
                {
                    managed.Add(tab);
                }
            }

            for (int i = 0; i < _shared.PendingConnects.Count; i++)
            {
                PendingCoinConnect pending = _shared.PendingConnects[i];
                BotTabSimple tab = GetTabOrFind(pending.ScreenerIdx, pending.BaseCoin);
                if (tab != null)
                {
                    managed.Add(tab);
                }
            }

            foreach (BotTabSimple tab in _enforceEventsOnTabs.ToList())
            {
                if (tab != null)
                {
                    managed.Add(tab);
                }
            }

            return managed;
        }

        private void MaybeLogEnforceStats(int managedProcessed, bool fullScan, DateTime nowUtc)
        {
            if (_lastEnforceStatsLogUtc != DateTime.MinValue &&
                (nowUtc - _lastEnforceStatsLogUtc) < EnforceStatsLogInterval)
            {
                return;
            }

            _lastEnforceStatsLogUtc = nowUtc;
            int screenerTotal = CountScreenerTabs();
            string mode = fullScan ? "full" : "selective";
            _bot.SendBotLog(
                $"🔧 Enforce ({mode}): processed={managedProcessed}, screener tabs={screenerTotal}",
                LogMessageType.System);
        }

        /// <summary>
        /// Перед входом в funding-окно: обе ноги должны быть подключены и прогреты (candle-series).
        /// Binance часто отстаёт от Bybit из-за rate-limit REST при массовом EventsIsOn.
        /// </summary>
        public void EnsureFundingWindowLegsConnected(CarryTradePair pair)
        {
            if (pair == null || string.IsNullOrWhiteSpace(pair.SecurityName))
            {
                return;
            }

            bool changed = false;
            foreach (int screenerIdx in CarryTradeExchangeWarmPriority.OrderLegIndices(
                         pair.LongExIdx,
                         pair.ShortExIdx,
                         GetExchangeId))
            {
                EnsureCoinProvisioned(screenerIdx, pair.SecurityName);
                BotTabSimple tab = GetTabOrFind(screenerIdx, pair.SecurityName);
                if (tab == null)
                {
                    continue;
                }

                if (!tab.EventsIsOn)
                {
                    tab.EventsIsOn = true;
                    changed = true;
                }
                else if (!tab.IsConnected)
                {
                    ForceReconnectTab(tab);
                    changed = true;
                }
            }

            if (changed)
            {
                RebuildTabCaches();
                EnforceSelectiveConnection();
            }
        }

        public HashSet<BotTabSimple> GetAllowedSignalTabs()
        {
            List<JournalLegBinding> journalBindings = SnapshotJournalLegBindings();
            return GetAllowedSignalTabs(journalBindings, BuildJournalTabSet(journalBindings));
        }

        private HashSet<BotTabSimple> GetAllowedSignalTabs(
            IReadOnlyList<JournalLegBinding> journalBindings,
            HashSet<BotTabSimple> journalTabs)
        {
            var allowed = new HashSet<BotTabSimple>();
            lock (_bot.Sync)
            {
                _tabWarmReasons.Clear();
            }

            if (CarryTradeRegimeLogic.IsOnlyClose(_bot.Regime.ValueString))
            {
                CollectOpenPositionLegTabs(allowed);
                PinJournalOpenLegTabs(allowed, journalTabs);
                PinEmergencySameExchangeTabs(allowed);
                return allowed;
            }

            SignalBotState state;
            List<CarryTradePair> pairs = SnapshotActiveTradePairs(out state);

            if (pairs.Count == 0 || state == SignalBotState.Idle || state == SignalBotState.Cooldown)
            {
                AddIdlePrewarmTabs(allowed);
                PinJournalOpenLegTabs(allowed, journalTabs);
                PinEmergencySameExchangeTabs(allowed);
                return allowed;
            }

            int perExCap = _bot.MaxTabsPerExchange.ValueInt;
            int[] screenerTabCount = new int[_screeners.Count];

            foreach (var pair in SelectWarmPairs(pairs))
            {
                bool pinLegs = OpenPositionConnectionPolicy.PairHasOpenLegs(pair);
                string warmReason = pinLegs
                    ? "open-leg"
                    : IsPairWarm(pair) ? "carryover" : "top-N";

                ResolvePairTabs(pair, out BotTabSimple longTab, out BotTabSimple shortTab);

                if (pinLegs || perExCap <= 0)
                {
                    AllowWarmTab(allowed, longTab, warmReason);
                    AllowWarmTab(allowed, shortTab, warmReason);
                    if (longTab != null) screenerTabCount[pair.LongExIdx]++;
                    if (shortTab != null) screenerTabCount[pair.ShortExIdx]++;
                }
                else
                {
                    bool longAllowed = longTab != null && screenerTabCount[pair.LongExIdx] < perExCap;
                    bool shortAllowed = shortTab != null && screenerTabCount[pair.ShortExIdx] < perExCap;

                    if (longAllowed && shortAllowed)
                    {
                        AllowWarmTab(allowed, longTab, warmReason);
                        AllowWarmTab(allowed, shortTab, warmReason);
                        screenerTabCount[pair.LongExIdx]++;
                        screenerTabCount[pair.ShortExIdx]++;
                    }
                }
            }

            if (OpenPositionConnectionPolicy.RequiresLegPreservation(state, _shared.PositionsOpened))
            {
                CollectOpenPositionLegTabs(allowed);
            }

            if (_bot.MaxWarmCoins.ValueInt <= 0 && _bot.WarmTierMinutes.ValueInt <= 0)
            {
                foreach (var tab in SnapshotConnectedTabs())
                {
                    if (tab != null && tab.EventsIsOn)
                    {
                        allowed.Add(tab);
                    }
                }
            }

            PinJournalOpenLegTabs(allowed, journalTabs);
            PinEmergencySameExchangeTabs(allowed);
            return allowed;
        }

        // Прогрев в «мёртвом» окне часа: держим тёплыми монеты из старого списка (.csv предыдущего
        // часа), пока нет нового сигнала. Большая часть монет повторяется список-в-список, поэтому к
        // новому .csv они уже подписаны. Лимит/липкость те же, что в боевом режиме (SelectWarmPairs).
        // Включаем только при Regime=On и без открытых позиций.
        private void AddIdlePrewarmTabs(HashSet<BotTabSimple> allowed)
        {
            if (!_bot.CanOpenNewPositions)
            {
                return;
            }

            if (_shared.PositionsOpened || (_bot.PositionLifecycle?.HasOpenCarryLegs() ?? false))
            {
                return;
            }

            List<CarryTradePair> carryover;
            lock (_bot.Sync)
            {
                carryover = _shared.WarmCarryoverPairs.ToList();
            }

            if (carryover.Count == 0)
            {
                return;
            }

            foreach (var pair in SelectWarmPairs(carryover))
            {
                ResolvePairTabs(pair, out BotTabSimple longTab, out BotTabSimple shortTab);
                string warmReason = IsPairWarm(pair) ? "idle-carryover" : "idle-top-N";
                AllowWarmTab(allowed, longTab, warmReason);
                AllowWarmTab(allowed, shortTab, warmReason);
            }
        }

        // Ограничиваем набор «прогреваемых» монет топ-N, чтобы коннекторы успевали поднять
        // candle-series вовремя (иначе к окну входа большинство ног «не ready»). Набор делаем
        // «липким»: монеты, уже прогретые в прошлом цикле и присутствующие в новом .csv, держим без
        // отключения/переподключения (часть монет повторяется из списка в список). Ранжирование:
        // imminent in-window (Open At + 10 мин) → окно ближайшего funding (корзины 5 мин) →
        // уже прогретые вперёд → больший funding-спред. Пары с открытыми ногами прогреваются всегда.
        private List<CarryTradePair> SelectWarmPairs(List<CarryTradePair> pairs)
        {
            DateTime now = DateTime.UtcNow;

            // Тайм-гейт (трёхтировый прогрев): прогреваем только монеты, у которых ближайший settlement
            // в пределах Warm Tier Minutes; остальные — Cold (не подключаем, ждём новый .csv). Пары с
            // открытыми ногами не фильтруем (нельзя терять управление позицией). 0 = тиринг выключен.
            List<CarryTradePair> eligible = FilterByWarmTier(pairs, now);

            int cap = _bot.MaxWarmCoins.ValueInt;
            if (cap <= 0 || eligible.Count <= cap)
            {
                return eligible;
            }

            List<CarryTradePair> openLegPairs = eligible
                .Where(OpenPositionConnectionPolicy.RequiresLegPreservationForConnection)
                .ToList();
            List<CarryTradePair> discretionaryEligible = eligible
                .Where(p => !OpenPositionConnectionPolicy.RequiresLegPreservationForConnection(p))
                .ToList();

            int discretionaryCap = Math.Max(
                0,
                cap - CarryTradeWarmPairResolutionLogic.CountDistinctWarmCoins(openLegPairs));

            var rankInputs = discretionaryEligible.Select(p =>
            {
                var input = new WarmPairRankInput
                {
                    Coin = p.SecurityName,
                    NextFundingTimeLong = p.NextFundingTimeLong,
                    NextFundingTimeShort = p.NextFundingTimeShort,
                    FundingLong = p.FundingLong,
                    FundingShort = p.FundingShort,
                    HasOpenLegs = false,
                    IsAlreadyWarm = IsPairWarm(p),
                    BothLegsReady = IsLegReady(p.LongExIdx, p.SecurityName) && IsLegReady(p.ShortExIdx, p.SecurityName)
                };
                _bot.PopulatePredictiveWarmRank(input, p, now);
                return input;
            }).ToList();

            var selection = WarmPairSelectionLogic.Select(
                rankInputs,
                discretionaryCap,
                now,
                _bot.WarmOpenAtMinutesForCap);

            List<CarryTradePair> result = CarryTradeWarmPairResolutionLogic.MergePreservedAndSelectedWarmPairs(
                eligible,
                selection.Selected);

            if ((now - _lastWarmCapLog) >= TimeSpan.FromMinutes(1))
            {
                _lastWarmCapLog = now;
                string excludedPart = selection.ImminentExcludedCoins.Count > 0
                    ? $"; in-window пропущено ({selection.ImminentExcludedCoins.Count}): " +
                      string.Join(", ", selection.ImminentExcludedCoins.Take(8)) +
                      (selection.ImminentExcludedCoins.Count > 8 ? "…" : string.Empty)
                    : string.Empty;

                _bot.SendBotLog(
                    $"🔥 Прогрев ограничен топ-{cap} из {eligible.Count} активных монет " +
                    $"(перенесено из прошлого списка без переподключения: {selection.CarriedOverCount})" +
                    excludedPart +
                    ": " +
                    string.Join(", ", result.Select(p => p.SecurityName).Distinct().Take(cap)),
                    LogMessageType.System);
            }

            return result;
        }

        // Трёхтировый прогрев по времени до фандинга. Оставляем монеты, у которых ближайший settlement
        // наступит в пределах Warm Tier Minutes (Warm/Hot), и пары с открытыми ногами (всегда). Остальные
        // — Cold: не прогреваем (Disconnect через EnforceSelectiveConnection), ждём новый .csv. Решение
        // берётся по NextFundingTime* (CSV + live tab.Funding + roll-forward 1/4/8h с кэша вкладки;
        // не CSV funding_interval). Grace 20м после :00, если будущего слота ещё нет.
        // WarmTierMinutes=0 → тиринг выключен, возвращаем как есть.
        private List<CarryTradePair> FilterByWarmTier(List<CarryTradePair> pairs, DateTime now)
        {
            int warmTier = _bot.WarmTierMinutes.ValueInt;
            if (warmTier <= 0 || pairs.Count == 0)
            {
                return pairs;
            }

            var eligible = new List<CarryTradePair>(pairs.Count);
            int cold = 0;
            foreach (var pair in pairs)
            {
                if (OpenPositionConnectionPolicy.RequiresLegPreservationForConnection(pair))
                {
                    eligible.Add(pair);
                    continue;
                }

                RefreshPairFundingTimes(pair);

                if (FundingTimingLogic.IsWithinWarmTier(
                        now,
                        pair.NextFundingTimeLong,
                        pair.NextFundingTimeShort,
                        warmTier,
                        CarryTradeFundingTimeLogic.PostSettlementWarmGraceMinutes))
                {
                    eligible.Add(pair);
                }
                else
                {
                    cold++;
                }
            }

            if (cold > 0 && (now - _lastWarmTierLog) >= TimeSpan.FromMinutes(1))
            {
                _lastWarmTierLog = now;
                _bot.SendBotLog(
                    $"❄️ Тиринг: прогреваем {eligible.Count} монет (settlement ≤ {warmTier} мин), " +
                    $"{cold} — Cold (ждут своё окно/новый .csv)",
                    LogMessageType.System);
            }

            return eligible;
        }

        // Монета считается уже «тёплой», если обе её ноги сейчас подключены (EventsIsOn). Такие монеты
        // переносим между .csv без отключения/переподключения, экономя rate-limited прогрев.
        private bool IsPairWarm(CarryTradePair pair)
        {
            BotTabSimple longTab = GetTab(pair.LongExIdx, pair.SecurityName);
            BotTabSimple shortTab = GetTab(pair.ShortExIdx, pair.SecurityName);
            return longTab != null && longTab.EventsIsOn
                && shortTab != null && shortTab.EventsIsOn;
        }

        private List<BotTabSimple> SnapshotConnectedTabs()
        {
            lock (_bot.Sync)
            {
                return _shared.ConnectedTabs.ToList();
            }
        }

        private List<CarryTradePair> SnapshotActiveTradePairs()
        {
            return SnapshotActiveTradePairs(out _);
        }

        private List<CarryTradePair> SnapshotActiveTradePairs(out SignalBotState state)
        {
            lock (_bot.Sync)
            {
                state = _shared.State;
                return _shared.TradePairs.Where(p => p.IsActive).ToList();
            }
        }

        private List<CarryTradePair> SnapshotAllTradePairs()
        {
            lock (_bot.Sync)
            {
                return _shared.TradePairs.ToList();
            }
        }

        private void CollectOpenPositionLegTabs(HashSet<BotTabSimple> target)
        {
            foreach (var pair in SnapshotAllTradePairs())
            {
                if (!OpenPositionConnectionPolicy.PairHasOpenLegs(pair))
                {
                    continue;
                }

                ResolvePairTabs(pair, out BotTabSimple longTab, out BotTabSimple shortTab);
                AllowWarmTab(target, longTab, "open-leg");
                AllowWarmTab(target, shortTab, "open-leg");

                var commentTabs = new HashSet<BotTabSimple>();
                CollectTabsForArbitragePair(pair, commentTabs);
                foreach (BotTabSimple tab in commentTabs)
                {
                    AllowWarmTab(target, tab, "open-leg-comment");
                }
            }
        }

        private void PinJournalOpenLegTabs(HashSet<BotTabSimple> allowed, HashSet<BotTabSimple> journalTabs)
        {
            if (journalTabs == null)
            {
                return;
            }

            foreach (BotTabSimple tab in journalTabs)
            {
                AllowWarmTab(allowed, tab, "journal-pin");
            }
        }

        private void PinEmergencySameExchangeTabs(HashSet<BotTabSimple> allowed)
        {
            foreach (BotTabSimple tab in EnumerateAllScreenerTabs())
            {
                if (!TabMayHaveOpenPositions(tab) || !TabLooksLikeEmergencySameExchange(tab))
                {
                    continue;
                }

                AllowWarmTab(allowed, tab, "emergency-flatten");
            }
        }

        private static bool TabLooksLikeEmergencySameExchange(BotTabSimple tab)
        {
            if (tab?.PositionsAll == null)
            {
                return false;
            }

            bool flattenAny = false;
            bool nonCarryBuy = false;
            bool nonCarrySell = false;
            try
            {
                foreach (Position pos in CarryTradeJournalSnapshot.SnapshotPositions(tab.PositionsAll))
                {
                    if (pos == null)
                    {
                        continue;
                    }

                    CarryTradeEmergencySameExchangeFlattenLogic.AccumulateTabFlags(
                        isLive: CarryTradeResidualFlattenLogic.IsLiveJournalState((int)pos.State),
                        isBuy: pos.Direction == Side.Buy,
                        openVolume: pos.OpenVolume,
                        signalTypeOpen: pos.SignalTypeOpen,
                        ref flattenAny,
                        ref nonCarryBuy,
                        ref nonCarrySell);
                }
            }
            catch (InvalidOperationException)
            {
                return false;
            }

            return CarryTradeEmergencySameExchangeFlattenLogic.ShouldEmergencyFlattenTab(
                flattenAny,
                nonCarryBuy,
                nonCarrySell);
        }

        /// <summary>
        /// Периодический аудит: вкладки с открытыми carry-ногами не должны оставаться отключёнными.
        /// </summary>
        public void AuditDisabledJournalLegTabs()
        {
            var now = DateTime.UtcNow;
            if (_lastJournalPinAuditUtc != DateTime.MinValue && (now - _lastJournalPinAuditUtc) < JournalPinAuditInterval)
            {
                return;
            }

            _lastJournalPinAuditUtc = now;
            var disabled = new List<string>();

            foreach (JournalLegBinding binding in SnapshotJournalLegBindings())
            {
                BotTabSimple tab = binding.Tab;
                if (tab == null || tab.EventsIsOn)
                {
                    continue;
                }

                string security = tab.Connector?.SecurityName ?? "?";
                disabled.Add($"{security}(1)");
            }

            if (disabled.Count == 0)
            {
                return;
            }

            _bot.SendBotLog(
                $"🛡️ Journal-pin: {disabled.Count} вкладок с открытыми carry-ногами были EventsIsOn=false " +
                $"({string.Join(", ", disabled.Take(8))}) — принудительное подключение",
                LogMessageType.System);
            EnsureJournalLegTabsConnected();
        }

        internal IReadOnlyList<CarryTradePair> GetActiveTradePairsSnapshot() => SnapshotActiveTradePairs();

        internal IReadOnlyList<CarryTradePair> GetAllTradePairsSnapshot() => SnapshotAllTradePairs();

        private bool ShouldTabBeConnectedForSignal(BotTabSimple tab)
        {
            if (tab?.Connector == null || _shared.ManuallyDisconnectedTabs.Contains(tab))
            {
                return false;
            }

            int screenerIdx = ResolveScreenerIdx(tab);
            if (screenerIdx < 0)
            {
                return false;
            }

            SignalBotState state;
            List<CarryTradePair> pairs = SnapshotActiveTradePairs(out state);
            if (pairs.Count == 0 ||
                state == SignalBotState.Idle ||
                state == SignalBotState.Cooldown)
            {
                return false;
            }

            string baseCoin = CoinNameNormalizer.GetBaseCoinName(
                tab.Connector.SecurityName,
                _bot.SuffixesToStrip.ValueString);

            if (string.IsNullOrEmpty(baseCoin))
            {
                return false;
            }

            string exchangeId = GetExchangeId(screenerIdx);
            string symbolExample = screenerIdx < _bot.SymbolExamples.Count
                ? _bot.SymbolExamples[screenerIdx].ValueString
                : string.Empty;

            foreach (var pair in pairs)
            {
                if (!pair.SecurityName.Equals(baseCoin, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (pair.LongExIdx != screenerIdx && pair.ShortExIdx != screenerIdx)
                {
                    continue;
                }

                if (ExchangeSymbolTemplate.SecurityMatchesCoin(
                        tab.Connector.SecurityName,
                        baseCoin,
                        exchangeId,
                        symbolExample,
                        _bot.SuffixesToStrip.ValueString))
                {
                    return true;
                }
            }

            return false;
        }

        public void ConnectCoinsForCurrentPairs()
        {
            lock (_bot.Sync)
            {
                _shared.ConnectedTabs.Clear();
            }

            BeginConnectLogBatch();
            try
            {
                foreach (var pair in SnapshotAllTradePairs())
                {
                    ConnectPairLegsSlowExchangeFirst(pair);
                }
            }
            finally
            {
                EndConnectLogBatch();
            }

            RebuildTabCaches();
            EnforceSelectiveConnection();
            SyncFundingEventSubscriptions();
            _bot.PositionLifecycle?.WireSignalTabs();
            _bot.SendBotLog($"🔌 Connect выполнен для {_shared.ConnectedTabs.Count} табов", LogMessageType.System);
            _bot.Ui.ScheduleConnectionsTableUpdate();
        }

        /// <summary>
        /// После hot-reload CSV: connect только новые/перемапленные монеты; warm overlap не отключаем.
        /// </summary>
        public void ApplyCsvPairDiff(SignalCsvPairDiffResult diff)
        {
            if (diff == null)
            {
                ConnectCoinsForCurrentPairs();
                return;
            }

            List<CarryTradePair> retainPairs = SnapshotAllTradePairs();

            foreach (CarryTradePair pair in diff.Removed)
            {
                if (OpenPositionConnectionPolicy.PairHasOpenLegs(pair) || pair.TradingExitArmed)
                {
                    continue;
                }

                DisconnectPairLegsIfUnused(pair, retainPairs);
            }

            foreach (SignalCsvPairRemap remap in diff.Remapped)
            {
                if (OpenPositionConnectionPolicy.PairHasOpenLegs(remap.Previous) || remap.Previous.TradingExitArmed)
                {
                    continue;
                }

                DisconnectPairLegsIfUnused(remap.Previous, retainPairs);
            }

            PurgeFundingCachesForCoins(CollectCoinsForDiffPurge(diff));

            BeginConnectLogBatch();
            try
            {
                foreach (CarryTradePair pair in diff.Added)
                {
                    ConnectPairLegsSlowExchangeFirst(pair);
                }

                foreach (SignalCsvPairRemap remap in diff.Remapped)
                {
                    if (OpenPositionConnectionPolicy.PairHasOpenLegs(remap.Previous) || remap.Previous.TradingExitArmed)
                    {
                        continue;
                    }

                    ConnectPairLegsSlowExchangeFirst(remap.Current);
                }
            }
            finally
            {
                EndConnectLogBatch();
            }

            RebuildTabCaches();
            EnforceSelectiveConnection();
            SyncFundingEventSubscriptions();
            _bot.PositionLifecycle?.WireSignalTabs();

            int connectOps = diff.Added.Count * 2 + diff.Remapped.Count * 2;
            _bot.SendBotLog(
                $"🔌 CSV diff-connect: +{diff.Added.Count} ↺{diff.Remapped.Count} kept-warm={diff.Unchanged.Count} " +
                $"−{diff.Removed.Count} (операций connect ~{connectOps}, табов {_shared.ConnectedTabs.Count})",
                LogMessageType.System);
            _bot.Ui.ScheduleConnectionsTableUpdate();
        }

        private static IEnumerable<string> CollectCoinsForDiffPurge(SignalCsvPairDiffResult diff)
        {
            foreach (CarryTradePair pair in diff.Removed)
            {
                if (!string.IsNullOrWhiteSpace(pair.SecurityName))
                {
                    yield return pair.SecurityName.Trim();
                }
            }

            foreach (SignalCsvPairRemap remap in diff.Remapped)
            {
                if (!string.IsNullOrWhiteSpace(remap.Previous?.SecurityName))
                {
                    yield return remap.Previous.SecurityName.Trim();
                }
            }
        }

        public void PurgeFundingCachesForCoins(IEnumerable<string> coins)
        {
            if (coins == null)
            {
                return;
            }

            var coinSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string coin in coins)
            {
                if (!string.IsNullOrWhiteSpace(coin))
                {
                    coinSet.Add(coin.Trim());
                }
            }

            if (coinSet.Count == 0)
            {
                return;
            }

            for (int i = 0; i < _shared.FundingCaches.Count; i++)
            {
                foreach (string key in _shared.FundingCaches[i].Keys.ToList())
                {
                    if (coinSet.Contains(key))
                    {
                        _shared.FundingCaches[i].Remove(key);
                    }
                }
            }
        }

        private void DisconnectPairLegsIfUnused(CarryTradePair pair, IReadOnlyList<CarryTradePair> retainPairs)
        {
            if (pair == null || string.IsNullOrWhiteSpace(pair.SecurityName))
            {
                return;
            }

            DisconnectLegIfUnused(pair.LongExIdx, pair.SecurityName, retainPairs);
            DisconnectLegIfUnused(pair.ShortExIdx, pair.SecurityName, retainPairs);
        }

        private void DisconnectLegIfUnused(int screenerIdx, string coin, IReadOnlyList<CarryTradePair> retainPairs)
        {
            if (IsLegNeededByAnyPair(screenerIdx, coin, retainPairs))
            {
                return;
            }

            BotTabSimple tab = GetTabOrFind(screenerIdx, coin);
            if (tab == null || !tab.EventsIsOn)
            {
                return;
            }

            if (TabHasOpenCarryLegs(tab))
            {
                return;
            }

            tab.EventsIsOn = false;
            lock (_bot.Sync)
            {
                _shared.ConnectedTabs.Remove(tab);
            }

            if (_bot.ShouldLogLegacyDebug)
            {
                _bot.SendBotLog(
                    $"❄️ CSV diff: отключена нога {coin} на {_screeners[screenerIdx].TabName} (нет в новом списке)",
                    LogMessageType.System);
            }
        }

        private static bool IsLegNeededByAnyPair(int screenerIdx, string coin, IReadOnlyList<CarryTradePair> pairs)
        {
            if (pairs == null || string.IsNullOrWhiteSpace(coin))
            {
                return false;
            }

            foreach (CarryTradePair pair in pairs)
            {
                if (pair == null || !pair.IsActive)
                {
                    continue;
                }

                if (!string.Equals(pair.SecurityName, coin, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (pair.LongExIdx == screenerIdx || pair.ShortExIdx == screenerIdx)
                {
                    return true;
                }
            }

            return false;
        }

        public void DisconnectCoinsForCurrentPairs()
        {
            if (OpenPositionConnectionPolicy.RequiresLegPreservation(_shared.State, _shared.PositionsOpened) ||
                (_bot.PositionLifecycle?.HasOpenCarryLegs() ?? false))
            {
                _bot.SendBotLog(
                    "🔌 Disconnect пропущен — есть открытые ноги carry",
                    LogMessageType.System);
                return;
            }

            UnsubscribeAllFundingEvents();

            foreach (var tab in SnapshotConnectedTabs())
            {
                if (tab != null)
                {
                    tab.EventsIsOn = false;
                }
            }

            lock (_bot.Sync)
            {
                _shared.ConnectedTabs.Clear();
            }

            for (int i = 0; i < _shared.TabCaches.Count; i++)
            {
                _shared.TabCaches[i].Clear();
            }

            _bot.SendBotLog("🔌 Монеты сигнала отключены (Disconnect)", LogMessageType.System);
            _bot.Ui.ScheduleConnectionsTableUpdate();
        }

        private const int StagedConnectBatchSize = 4;

        public void RetryPendingConnects()
        {
            if (_shared.PendingConnects.Count == 0)
            {
                return;
            }

            _shared.PendingConnects.Sort(ComparePendingConnectSlowExchangeFirst);

            int connected = 0;
            BeginConnectLogBatch();

            try
            {
                for (int i = _shared.PendingConnects.Count - 1; i >= 0; i--)
                {
                    PendingCoinConnect pending = _shared.PendingConnects[i];
                    if ((DateTime.UtcNow - pending.AddedUtc).TotalMinutes > 10)
                    {
                        AddSessionCoinExclusion(pending.ScreenerIdx, pending.BaseCoin, "таймаут ожидания Screener");
                        _shared.PendingConnects.RemoveAt(i);
                        continue;
                    }

                    if (IsSessionCoinExcluded(pending.ScreenerIdx, pending.BaseCoin))
                    {
                        _shared.PendingConnects.RemoveAt(i);
                        continue;
                    }

                    if (connected >= StagedConnectBatchSize)
                    {
                        break;
                    }

                    if (TryConnectCoinOnScreener(pending.ScreenerIdx, pending.BaseCoin))
                    {
                        _shared.PendingConnects.RemoveAt(i);
                        connected++;
                    }
                }
            }
            finally
            {
                EndConnectLogBatch();
            }
        }

        public void ClearSessionCoinExclusions()
        {
            _shared.SessionCoinExclusions.Clear();
        }

        /// <summary>
        /// Лёгкое плановое обновление screener: сброс session-exclusions, перезапрос списка бумаг
        /// сервера, добавление монет из текущего CSV в SecuritiesNames и досоздание вкладок.
        /// Не «Select All» — только монеты из активного сигнала / pending / warm-carryover.
        /// </summary>
        public void MaybeScheduledScreenerRefresh()
        {
            if (_shared.IsDisposed)
            {
                return;
            }

            var times = TradableInstrumentsCache.ParseRefreshTimes(_bot.ScreenerRefreshTimes.ValueString);
            if (!TradableInstrumentsCache.IsScheduledRefreshDue(
                    DateTime.UtcNow,
                    _lastScreenerRefreshUtc,
                    times))
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _screenerRefreshInProgress, 1, 0) != 0)
            {
                return;
            }

            MainWindow.GetDispatcher.BeginInvoke(() =>
            {
                try
                {
                    if (_shared.IsDisposed)
                    {
                        return;
                    }

                    bool hasOpenLegs = _bot.PositionLifecycle?.HasOpenCarryLegs() ?? false;
                    CarryTradeScreenerRefreshPolicy.RefreshMode mode =
                        CarryTradeScreenerRefreshPolicy.GetRefreshMode(hasOpenLegs);
                    ScheduledScreenerRefreshSummary summary = PerformScheduledScreenerRefresh(mode);
                    _lastScreenerRefreshUtc = DateTime.UtcNow;

                    if (summary.ScreenersTouched > 0 || summary.ExclusionsCleared > 0 || summary.PinnedSecurities > 0)
                    {
                        string modeLabel = summary.SafeMode ? "safe/open-legs" : "full";
                        _bot.SendBotLog(
                            $"🔄 Screener refresh ({modeLabel}): монет={summary.CoinsChecked}, " +
                            $"добавлено в списки={summary.SecuritiesAdded}, " +
                            $"pin={summary.PinnedSecurities}, " +
                            $"скринеров={summary.ScreenersTouched}, " +
                            $"сброшено исключений={summary.ExclusionsCleared}",
                            LogMessageType.System);
                    }
                }
                catch (Exception ex)
                {
                    _bot.SendBotLog($"⚠️ Screener refresh по расписанию: {ex.Message}", LogMessageType.Error);
                }
                finally
                {
                    Interlocked.Exchange(ref _screenerRefreshInProgress, 0);
                }
            });
        }

        private readonly struct ScheduledScreenerRefreshSummary
        {
            public ScheduledScreenerRefreshSummary(
                int coinsChecked,
                int securitiesAdded,
                int screenersTouched,
                int exclusionsCleared,
                int pinnedSecurities,
                bool safeMode)
            {
                CoinsChecked = coinsChecked;
                SecuritiesAdded = securitiesAdded;
                ScreenersTouched = screenersTouched;
                ExclusionsCleared = exclusionsCleared;
                PinnedSecurities = pinnedSecurities;
                SafeMode = safeMode;
            }

            public int CoinsChecked { get; }
            public int SecuritiesAdded { get; }
            public int ScreenersTouched { get; }
            public int ExclusionsCleared { get; }
            public int PinnedSecurities { get; }
            public bool SafeMode { get; }
        }

        private ScheduledScreenerRefreshSummary PerformScheduledScreenerRefresh(
            CarryTradeScreenerRefreshPolicy.RefreshMode mode)
        {
            bool safeMode = CarryTradeScreenerRefreshPolicy.UsesAddOnlyTabReload(mode);
            int exclusionsCleared = 0;
            if (CarryTradeScreenerRefreshPolicy.ShouldClearSessionExclusions(mode))
            {
                exclusionsCleared = _shared.SessionCoinExclusions.Count;
                ClearSessionCoinExclusions();
            }

            _bot.RefreshTradFiCoinsFromBinance();

            HashSet<string> coins = CollectCoinsForScreenerRefresh();
            int securitiesAdded = 0;
            int pinnedSecurities = 0;
            int screenersTouched = 0;

            for (int i = 0; i < _screeners.Count; i++)
            {
                BotTabScreener screener = _screeners[i];
                IServer server = ResolveScreenerServer(screener);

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

                int added = MergeCoinsIntoScreenerSecurities(i, screener, server, coins);
                securitiesAdded += added;

                if (safeMode)
                {
                    pinnedSecurities += PinOpenLegSecurities(i, screener);
                }

                DeduplicateScreenerSecurities(screener);
                RemoveDuplicateScreenerTabs(i, screener);

                EnsureScreenerTabsLoaded(i);
                if (CarryTradeScreenerTrimLogic.ShouldReloadTabsDuringTrim(safeMode))
                {
                    screener.NeedToReloadTabs = true;
                    screener.TryReLoadTabs(allowDeleteOrphanTabs: true);
                }

                screener.SaveSettings();
                screenersTouched++;
            }

            if (safeMode)
            {
                EnsureJournalLegTabsConnected();
                _bot.PositionLifecycle?.WireSignalTabs();
                RefreshJournalLegScreenerGrids(force: true);
            }

            RetryPendingConnects();
            EnforceSelectiveConnection();
            _bot.Ui.UpdateConnectionsTableIfDue();

            return new ScheduledScreenerRefreshSummary(
                coins.Count,
                securitiesAdded,
                screenersTouched,
                exclusionsCleared,
                pinnedSecurities,
                safeMode);
        }

        /// <summary>
        /// Удаляет из SecuritiesNames лишние инструменты (после Select All), оставляет CSV / open legs / warm.
        /// </summary>
        public void TrimScreenerToActiveCoins()
        {
            if (_shared.IsDisposed)
            {
                return;
            }

            MainWindow.GetDispatcher.BeginInvoke(() =>
            {
                try
                {
                    if (_shared.IsDisposed)
                    {
                        return;
                    }

                    ScreenerTrimSummary summary = PerformTrimScreenerToActiveCoins();
                    if (summary.Aborted)
                    {
                        _bot.SendBotLog(
                            $"🛑 Trim screener aborted ({(summary.SafeMode ? "safe" : "full")}): {summary.AbortReason}",
                            LogMessageType.Error);
                        _bot.SendUserLog($"🛑 Trim screener aborted: {summary.AbortReason}");
                        return;
                    }

                    if (summary.ScreenersTouched <= 0)
                    {
                        return;
                    }

                    _lastAutoTrimUtc = DateTime.UtcNow;
                    string driftSuffix = summary.BindingDrift
                        ? " ⚠️ BINDING DRIFT — проверьте open legs"
                        : string.Empty;
                    _bot.SendUserLog(
                        $"🧹 Trim screener: SecuritiesNames −{summary.SecuritiesRemoved}" +
                        (summary.SecuritiesDeduped > 0 ? $", dedup −{summary.SecuritiesDeduped}" : string.Empty) +
                        (summary.TabsDeduped > 0 ? $", tabs dedup −{summary.TabsDeduped}" : string.Empty) +
                        (summary.OrphanTabsRemoved > 0 ? $", orphan −{summary.OrphanTabsRemoved}" : string.Empty) +
                        $", вкладок {summary.TabsBefore} → {summary.TabsAfter} " +
                        $"(активных монет {summary.ActiveCoins}, pin {summary.PinnedSecurities})" +
                        driftSuffix);
                    _bot.SendBotLog(
                        $"🧹 Trim screener ({(summary.SafeMode ? "safe" : "full")}): " +
                        $"SecuritiesNames −{summary.SecuritiesRemoved}, dedup −{summary.SecuritiesDeduped}, " +
                        $"tabs dedup −{summary.TabsDeduped}, orphan −{summary.OrphanTabsRemoved}, " +
                        $"tabs {summary.TabsBefore}→{summary.TabsAfter}" +
                        (summary.SkippedTabReload ? ", no TryReLoadTabs" : string.Empty) +
                        driftSuffix,
                        summary.BindingDrift ? LogMessageType.Error : LogMessageType.System);
                }
                catch (Exception ex)
                {
                    _bot.SendBotLog($"⚠️ Trim screener: {ex.Message}", LogMessageType.Error);
                }
            });
        }

        /// <summary>
        /// Запрос авто-trim после закрытия ног (выполняется, когда journal пуст — в т.ч. после Closing→Done).
        /// </summary>
        public void RequestAutoTrimScreener(string reason)
        {
            if (_shared.IsDisposed)
            {
                return;
            }

            _autoTrimPending = true;
            if (!string.IsNullOrWhiteSpace(reason))
            {
                _autoTrimReason = reason.Trim();
            }

            TryRunPendingAutoTrim();
        }

        public void TryRunPendingAutoTrim()
        {
            if (_shared.IsDisposed)
            {
                return;
            }

            DateTime now = DateTime.UtcNow;
            if (CarryTradeScreenerTrimLogic.ShouldSkipTrimForFundingWindow(now))
            {
                return;
            }

            bool hasOpen = _bot.PositionLifecycle?.HasOpenCarryLegs() ?? false;
            bool hasUnowned = _bot.PositionLifecycle?.HasUnownedCarryLegs() ?? false;
            if (!CarryTradeScreenerTrimLogic.ShouldRunPendingAutoTrim(
                    _autoTrimPending,
                    hasOpen,
                    hasUnowned,
                    _lastAutoTrimUtc,
                    now,
                    AutoTrimThrottle))
            {
                return;
            }

            _autoTrimPending = false;
            string reason = string.IsNullOrWhiteSpace(_autoTrimReason)
                ? "all open legs closed"
                : _autoTrimReason;
            _autoTrimReason = string.Empty;
            _bot.SendBotLog($"🧹 Auto-trim queued ({reason})", LogMessageType.System);
            TrimScreenerToActiveCoins();
        }

        /// <summary>
        /// Периодический safeMode trim при open legs и раздутом screener (память),
        /// без orphan-delete / TryReLoadTabs.
        /// </summary>
        public void TryRunPeriodicSafeModeTrim()
        {
            if (_shared.IsDisposed)
            {
                return;
            }

            bool hasOpen = _bot.PositionLifecycle?.HasOpenCarryLegs() ?? false;
            bool hasUnowned = _bot.PositionLifecycle?.HasUnownedCarryLegs() ?? false;
            DateTime now = DateTime.UtcNow;
            if (CarryTradeScreenerTrimLogic.ShouldSkipTrimForFundingWindow(now))
            {
                return;
            }

            if (!CarryTradeScreenerTrimLogic.ShouldRunPeriodicSafeModeTrim(
                    CountScreenerTabs(),
                    hasOpen,
                    hasUnowned,
                    _lastAutoTrimUtc,
                    now,
                    PeriodicSafeModeTrimInterval))
            {
                return;
            }

            _bot.SendBotLog(
                $"🧹 Periodic safeMode trim queued (tabs={CountScreenerTabs()}, open legs)",
                LogMessageType.System);
            TrimScreenerToActiveCoins();
        }

        /// <summary>
        /// Idle full trim без open legs: Tabs[] иначе растут после Select All / refresh.
        /// Skip в hourly funding buffer.
        /// </summary>
        public void TryRunPeriodicIdleTrim()
        {
            if (_shared.IsDisposed)
            {
                return;
            }

            DateTime now = DateTime.UtcNow;
            if (CarryTradeScreenerTrimLogic.ShouldSkipTrimForFundingWindow(now))
            {
                return;
            }

            bool hasOpen = _bot.PositionLifecycle?.HasOpenCarryLegs() ?? false;
            bool hasUnowned = _bot.PositionLifecycle?.HasUnownedCarryLegs() ?? false;
            if (!CarryTradeScreenerTrimLogic.ShouldRunPeriodicIdleTrim(
                    CountScreenerTabs(),
                    hasOpen,
                    hasUnowned,
                    _lastAutoTrimUtc,
                    now,
                    PeriodicIdleTrimInterval))
            {
                return;
            }

            _bot.SendBotLog(
                $"🧹 Periodic idle trim queued (tabs={CountScreenerTabs()})",
                LogMessageType.System);
            TrimScreenerToActiveCoins();
        }

        public void MaybeWarnLargeScreener()
        {
            if (_shared.IsDisposed || _largeScreenerTrimWarningSent)
            {
                return;
            }

            int tabs = CountScreenerTabs();
            if (!CarryTradeScreenerTrimLogic.ShouldRecommendTrim(tabs))
            {
                return;
            }

            _largeScreenerTrimWarningSent = true;
            _bot.SendUserLog(
                $"⚠️ Screener {tabs} вкладок — рекомендуется Trim Screener (Coin Connect). " +
                "Select All не нужен: бот добавляет монеты из CSV сам.");
        }

        private readonly struct ScreenerTrimSummary
        {
            public ScreenerTrimSummary(
                int securitiesRemoved,
                int securitiesDeduped,
                int tabsDeduped,
                int tabsBefore,
                int tabsAfter,
                int activeCoins,
                int pinnedSecurities,
                int screenersTouched,
                bool safeMode,
                bool skippedTabReload = false,
                bool bindingDrift = false,
                bool aborted = false,
                string abortReason = null,
                int orphanTabsRemoved = 0)
            {
                SecuritiesRemoved = securitiesRemoved;
                SecuritiesDeduped = securitiesDeduped;
                TabsDeduped = tabsDeduped;
                TabsBefore = tabsBefore;
                TabsAfter = tabsAfter;
                ActiveCoins = activeCoins;
                PinnedSecurities = pinnedSecurities;
                ScreenersTouched = screenersTouched;
                SafeMode = safeMode;
                SkippedTabReload = skippedTabReload;
                BindingDrift = bindingDrift;
                Aborted = aborted;
                AbortReason = abortReason ?? string.Empty;
                OrphanTabsRemoved = orphanTabsRemoved;
            }

            public int SecuritiesRemoved { get; }
            public int SecuritiesDeduped { get; }
            public int TabsDeduped { get; }
            public int TabsBefore { get; }
            public int TabsAfter { get; }
            public int ActiveCoins { get; }
            public int PinnedSecurities { get; }
            public int ScreenersTouched { get; }
            public bool SafeMode { get; }
            public bool SkippedTabReload { get; }
            public bool BindingDrift { get; }
            public bool Aborted { get; }
            public string AbortReason { get; }
            public int OrphanTabsRemoved { get; }
        }

        private ScreenerTrimSummary PerformTrimScreenerToActiveCoins()
        {
            List<CarryTradeTrimLegSnapshotEntry> legsBefore = CollectTrimOpenLegSnapshots();
            if (legsBefore.Count > 0)
            {
                _bot.SendBotLog(
                    CarryTradeTrimLegSnapshotLogic.FormatPhaseLog("before", legsBefore),
                    LogMessageType.System);
            }

            int tabsBefore = CountScreenerTabs();
            bool hasOpenLegs = _bot.PositionLifecycle?.HasOpenCarryLegs() ?? false;
            bool hasUnowned = _bot.PositionLifecycle?.HasUnownedCarryLegs() ?? false;
            bool safeMode = hasOpenLegs || hasUnowned || legsBefore.Count > 0;
            bool skipTabReload = !CarryTradeScreenerTrimLogic.ShouldReloadTabsDuringTrim(safeMode);

            if (safeMode
                && !CarryTradeTrimLegSnapshotLogic.IsSafeModeTrimPreflightOk(
                    legsBefore,
                    out string preflightBlock))
            {
                return new ScreenerTrimSummary(
                    0, 0, 0, tabsBefore, tabsBefore, 0, 0, 0,
                    safeMode,
                    skippedTabReload: true,
                    aborted: true,
                    abortReason: "preflight: " + preflightBlock);
            }

            HashSet<string> activeCoins = CollectCoinsForScreenerRefresh();
            int securitiesRemoved = 0;
            int securitiesDeduped = 0;
            int tabsDeduped = 0;
            int orphanTabsRemoved = 0;
            int pinnedSecurities = 0;
            int screenersTouched = 0;

            for (int i = 0; i < _screeners.Count; i++)
            {
                BotTabScreener screener = _screeners[i];
                if (screener?.SecuritiesNames == null)
                {
                    continue;
                }

                // Сначала pin open legs в SecuritiesNames, затем ключи для Keep.
                if (safeMode)
                {
                    pinnedSecurities += PinOpenLegSecurities(i, screener);
                }

                HashSet<string> pinnedKeys = CollectPinnedSecurityKeysForScreener(i);

                securitiesRemoved += RemoveInactiveSecuritiesFromScreener(
                    i,
                    screener,
                    activeCoins,
                    pinnedKeys);

                securitiesDeduped += DeduplicateScreenerSecurities(screener);
                tabsDeduped += RemoveDuplicateScreenerTabs(i, screener);

                EnsureScreenerTabsLoaded(i);
                if (safeMode)
                {
                    // Без TryReLoadTabs: сами удаляем только вкладки без open legs
                    // и без security в актуальном SecuritiesNames.
                    orphanTabsRemoved += RemoveOrphanScreenerTabsSafeMode(i, screener);
                }
                else if (!skipTabReload)
                {
                    screener.NeedToReloadTabs = true;
                    screener.TryReLoadTabs(allowDeleteOrphanTabs: true);
                }

                screener.SaveSettings();
                screenersTouched++;
            }

            if (safeMode)
            {
                EnsureJournalLegTabsConnected();
                _bot.PositionLifecycle?.WireSignalTabs();
            }

            RebuildTabCaches();
            PruneEnforceEventsOnTabs();
            RetryPendingConnects();
            EnforceSelectiveConnection(forceFullScan: true);
            _lastFullEnforceScanUtc = DateTime.UtcNow;
            _bot.Ui.UpdateConnectionsTableIfDue();

            bool bindingDrift = false;
            List<CarryTradeTrimLegSnapshotEntry> legsAfter = CollectTrimOpenLegSnapshots();
            if (legsBefore.Count > 0 || legsAfter.Count > 0)
            {
                _bot.SendBotLog(
                    CarryTradeTrimLegSnapshotLogic.FormatPhaseLog("after", legsAfter),
                    LogMessageType.System);

                if (CarryTradeTrimLegSnapshotLogic.TryFormatBindingDiff(
                        legsBefore,
                        legsAfter,
                        out string diffLog,
                        out bindingDrift))
                {
                    _bot.SendBotLog(diffLog, bindingDrift ? LogMessageType.Error : LogMessageType.System);
                    if (bindingDrift)
                    {
                        _bot.SendUserLog(diffLog);
                        EnsureJournalLegTabsConnected();
                        _bot.PositionLifecycle?.WireSignalTabs();
                    }
                }
            }

            return new ScreenerTrimSummary(
                securitiesRemoved,
                securitiesDeduped,
                tabsDeduped,
                tabsBefore,
                CountScreenerTabs(),
                activeCoins.Count,
                pinnedSecurities,
                screenersTouched,
                safeMode,
                skippedTabReload: skipTabReload,
                bindingDrift: bindingDrift,
                orphanTabsRemoved: orphanTabsRemoved);
        }

        /// <summary>
        /// safeMode orphan cleanup: удаляет вкладки без open carry-ног, чьих security
        /// уже нет в SecuritiesNames. Не трогает journal/open-leg вкладки.
        /// </summary>
        private int RemoveOrphanScreenerTabsSafeMode(int screenerIdx, BotTabScreener screener)
        {
            if (screener?.Tabs == null || screener.SecuritiesNames == null)
            {
                return 0;
            }

            var keepKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < screener.SecuritiesNames.Count; i++)
            {
                ActivatedSecurity entry = screener.SecuritiesNames[i];
                if (entry == null || string.IsNullOrWhiteSpace(entry.SecurityName))
                {
                    continue;
                }

                keepKeys.Add(CarryTradeScreenerTrimLogic.BuildActivatedSecurityKey(
                    entry.SecurityName,
                    entry.SecurityClass));
            }

            int removed = 0;
            List<BotTabSimple> snapshot = SnapshotScreenerTabs(screenerIdx);
            for (int i = 0; i < snapshot.Count; i++)
            {
                BotTabSimple tab = snapshot[i];
                if (tab == null)
                {
                    continue;
                }

                bool hasOpenLegs = TabHasOpenCarryLegs(tab);
                bool connectorMissing = tab.Connector == null
                    || string.IsNullOrWhiteSpace(tab.Connector.SecurityName);
                bool inSecurities = false;
                if (!connectorMissing)
                {
                    string key = CarryTradeScreenerTrimLogic.BuildActivatedSecurityKey(
                        tab.Connector.SecurityName,
                        tab.Connector.SecurityClass);
                    inSecurities = keepKeys.Contains(key);
                }

                if (CarryTradeScreenerTrimLogic.ShouldKeepTabDuringSafeModeTrim(
                        hasOpenLegs,
                        inSecurities,
                        connectorMissing))
                {
                    continue;
                }

                if (!TryDeleteScreenerTab(screener, tab))
                {
                    continue;
                }

                removed++;
            }

            return removed;
        }

        private static int DeduplicateScreenerSecurities(BotTabScreener screener)
        {
            if (screener?.SecuritiesNames == null || screener.SecuritiesNames.Count <= 1)
            {
                return 0;
            }

            int before = screener.SecuritiesNames.Count;
            var entries = new List<(string Key, bool IsOn)>(before);
            for (int i = 0; i < screener.SecuritiesNames.Count; i++)
            {
                ActivatedSecurity entry = screener.SecuritiesNames[i];
                if (entry == null)
                {
                    continue;
                }

                entries.Add((
                    CarryTradeScreenerTrimLogic.BuildActivatedSecurityKey(
                        entry.SecurityName,
                        entry.SecurityClass),
                    entry.IsOn));
            }

            List<(string Key, bool IsOn)> deduped =
                CarryTradeScreenerTrimLogic.DeduplicateSecurityEntries(entries);
            screener.SecuritiesNames.Clear();
            for (int i = 0; i < deduped.Count; i++)
            {
                (string key, bool isOn) = deduped[i];
                int sep = key.IndexOf('|');
                string name = sep >= 0 ? key.Substring(0, sep) : key;
                string secClass = sep >= 0 ? key.Substring(sep + 1) : string.Empty;
                screener.SecuritiesNames.Add(new ActivatedSecurity
                {
                    SecurityName = name,
                    SecurityClass = secClass,
                    IsOn = isOn
                });
            }

            return before - screener.SecuritiesNames.Count;
        }

        private int RemoveDuplicateScreenerTabs(int screenerIdx, BotTabScreener screener)
        {
            if (screener?.Tabs == null)
            {
                return 0;
            }

            var groups = new Dictionary<string, List<BotTabSimple>>(StringComparer.OrdinalIgnoreCase);
            foreach (BotTabSimple tab in SnapshotScreenerTabs(screenerIdx))
            {
                if (tab?.Connector == null || string.IsNullOrWhiteSpace(tab.Connector.SecurityName))
                {
                    continue;
                }

                string key = CarryTradeScreenerTrimLogic.BuildActivatedSecurityKey(
                    tab.Connector.SecurityName,
                    tab.Connector.SecurityClass);
                if (!groups.TryGetValue(key, out List<BotTabSimple> list))
                {
                    list = new List<BotTabSimple>();
                    groups[key] = list;
                }

                list.Add(tab);
            }

            int removed = 0;
            foreach (KeyValuePair<string, List<BotTabSimple>> pair in groups)
            {
                if (pair.Value.Count <= 1)
                {
                    continue;
                }

                BotTabSimple keeper = ChooseDuplicateTabKeeper(pair.Value);
                for (int i = 0; i < pair.Value.Count; i++)
                {
                    BotTabSimple tab = pair.Value[i];
                    if (tab == null || tab == keeper)
                    {
                        continue;
                    }

                    if (TabHasOpenCarryLegs(tab))
                    {
                        continue;
                    }

                    if (!TryDeleteScreenerTab(screener, tab))
                    {
                        continue;
                    }

                    removed++;
                }
            }

            return removed;
        }

        private List<CarryTradeTrimLegSnapshotEntry> CollectTrimOpenLegSnapshots()
        {
            var entries = new List<CarryTradeTrimLegSnapshotEntry>();
            foreach (JournalLegBinding binding in SnapshotJournalLegBindings())
            {
                entries.Add(BuildTrimLegSnapshotEntry(binding));
            }

            entries.Sort((a, b) => string.Compare(a.Key, b.Key, StringComparison.OrdinalIgnoreCase));
            return entries;
        }

        private static CarryTradeTrimLegSnapshotEntry BuildTrimLegSnapshotEntry(JournalLegBinding binding)
        {
            BotTabSimple tab = binding.Tab;
            decimal bid = tab?.PriceBestBid ?? 0m;
            decimal ask = tab?.PriceBestAsk ?? 0m;
            decimal last = 0m;
            if (tab?.CandlesAll != null && tab.CandlesAll.Count > 0)
            {
                last = tab.CandlesAll[tab.CandlesAll.Count - 1].Close;
            }

            return new CarryTradeTrimLegSnapshotEntry(
                CarryTradeTrimLegSnapshotLogic.BuildLegKey(
                    binding.UniqueComment,
                    binding.PositionNumber,
                    binding.IsLong),
                binding.ScreenerName,
                binding.Row,
                binding.PairCoin,
                binding.PositionNumber,
                binding.IsLong,
                binding.UniqueComment,
                binding.ConnectorSymbol,
                bid,
                ask,
                last,
                tab?.EventsIsOn ?? false);
        }

        private BotTabSimple ChooseDuplicateTabKeeper(List<BotTabSimple> tabs)
        {
            BotTabSimple withLegs = null;
            BotTabSimple connected = null;

            for (int i = 0; i < tabs.Count; i++)
            {
                BotTabSimple tab = tabs[i];
                if (tab == null)
                {
                    continue;
                }

                if (TabHasOpenCarryLegs(tab))
                {
                    withLegs = tab;
                }

                if (connected == null && tab.EventsIsOn)
                {
                    connected = tab;
                }
            }

            if (withLegs != null)
            {
                return withLegs;
            }

            if (connected != null)
            {
                return connected;
            }

            return tabs.FirstOrDefault(t => t != null);
        }

        private static bool TryDeleteScreenerTab(BotTabScreener screener, BotTabSimple tab)
        {
            if (screener?.Tabs == null || tab == null)
            {
                return false;
            }

            int idx = screener.Tabs.IndexOf(tab);
            if (idx < 0)
            {
                return false;
            }

            tab.Clear();
            tab.Delete();
            screener.Tabs.RemoveAt(idx);
            return true;
        }

        private HashSet<string> CollectPinnedSecurityKeysForScreener(int screenerIdx)
        {
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (JournalLegBinding binding in SnapshotJournalLegBindings())
            {
                if (binding.ScreenerIdx != screenerIdx || binding.Tab?.Connector == null)
                {
                    continue;
                }

                keys.Add(CarryTradeScreenerTrimLogic.BuildActivatedSecurityKey(
                    binding.Tab.Connector.SecurityName,
                    binding.Tab.Connector.SecurityClass));
            }

            return keys;
        }

        private int RemoveInactiveSecuritiesFromScreener(
            int screenerIdx,
            BotTabScreener screener,
            HashSet<string> activeCoins,
            HashSet<string> pinnedSecurityKeys)
        {
            string exchangeId = GetExchangeId(screenerIdx);
            string symbolExample = screenerIdx < _bot.SymbolExamples.Count
                ? _bot.SymbolExamples[screenerIdx].ValueString
                : string.Empty;
            string suffixes = _bot.SuffixesToStrip.ValueString;
            int removed = 0;

            for (int i = screener.SecuritiesNames.Count - 1; i >= 0; i--)
            {
                ActivatedSecurity entry = screener.SecuritiesNames[i];
                if (entry == null)
                {
                    screener.SecuritiesNames.RemoveAt(i);
                    removed++;
                    continue;
                }

                if (CarryTradeScreenerTrimLogic.ShouldKeepActivatedSecurity(
                        entry.SecurityName,
                        entry.SecurityClass,
                        activeCoins,
                        pinnedSecurityKeys,
                        exchangeId,
                        symbolExample,
                        suffixes))
                {
                    continue;
                }

                screener.SecuritiesNames.RemoveAt(i);
                removed++;
            }

            return removed;
        }

        private void PruneEnforceEventsOnTabs()
        {
            foreach (BotTabSimple tab in _enforceEventsOnTabs.ToList())
            {
                if (tab == null || FindScreenerIndex(tab) < 0)
                {
                    _enforceEventsOnTabs.Remove(tab);
                }
            }
        }

        /// <summary>
        /// Закрепляет в SecuritiesNames connector вкладок с open carry-ногами,
        /// чтобы TryReLoadTabs не удалил вкладку и не сдвинул индексы grid.
        /// </summary>
        private int PinOpenLegSecurities(int screenerIdx, BotTabScreener screener)
        {
            if (screener == null)
            {
                return 0;
            }

            int pinned = 0;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (JournalLegBinding binding in SnapshotJournalLegBindings())
            {
                if (binding.ScreenerIdx != screenerIdx || binding.Tab == null)
                {
                    continue;
                }

                if (PinActivatedSecurity(screener, binding.Tab, seen))
                {
                    pinned++;
                }
            }

            foreach (BotTabSimple tab in SnapshotScreenerTabs(screenerIdx))
            {
                if (!TabHasOpenCarryLegs(tab))
                {
                    continue;
                }

                if (PinActivatedSecurity(screener, tab, seen))
                {
                    pinned++;
                }
            }

            return pinned;
        }

        private static bool PinActivatedSecurity(
            BotTabScreener screener,
            BotTabSimple tab,
            HashSet<string> seen)
        {
            if (tab?.Connector == null || screener?.SecuritiesNames == null)
            {
                return false;
            }

            string secName = tab.Connector.SecurityName;
            string secClass = tab.Connector.SecurityClass ?? string.Empty;
            if (string.IsNullOrWhiteSpace(secName))
            {
                return false;
            }

            string key = CarryTradeScreenerTrimLogic.BuildActivatedSecurityKey(secName, secClass);
            if (!seen.Add(key))
            {
                return false;
            }

            for (int i = 0; i < screener.SecuritiesNames.Count; i++)
            {
                ActivatedSecurity existing = screener.SecuritiesNames[i];
                if (existing == null)
                {
                    continue;
                }

                if (!string.Equals(
                        CarryTradeScreenerTrimLogic.BuildActivatedSecurityKey(
                            existing.SecurityName,
                            existing.SecurityClass),
                        key,
                        StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!existing.IsOn)
                {
                    existing.IsOn = true;
                }

                return true;
            }

            screener.SecuritiesNames.Add(new ActivatedSecurity
            {
                SecurityName = secName,
                SecurityClass = secClass,
                IsOn = true
            });
            return true;
        }

        private HashSet<string> CollectCoinsForScreenerRefresh()
        {
            var coins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (CarryTradePair pair in SnapshotAllTradePairs())
            {
                if (!string.IsNullOrWhiteSpace(pair.SecurityName))
                {
                    coins.Add(pair.SecurityName.Trim());
                }
            }

            foreach (JournalLegBinding binding in SnapshotJournalLegBindings())
            {
                if (!string.IsNullOrWhiteSpace(binding.PairCoin))
                {
                    coins.Add(binding.PairCoin.Trim());
                }
            }

            for (int i = 0; i < _shared.PendingConnects.Count; i++)
            {
                if (!string.IsNullOrWhiteSpace(_shared.PendingConnects[i].BaseCoin))
                {
                    coins.Add(_shared.PendingConnects[i].BaseCoin.Trim());
                }
            }

            for (int i = 0; i < _shared.WarmCarryoverPairs.Count; i++)
            {
                string coin = _shared.WarmCarryoverPairs[i].SecurityName;
                if (!string.IsNullOrWhiteSpace(coin))
                {
                    coins.Add(coin.Trim());
                }
            }

            SignalCsvBaselineFallbackLogic.MergeBaselineCoinsInto(coins);

            return coins;
        }

        /// <summary>
        /// BTC/ETH/SOL на каждом screener — минимум 3 вкладки для стабильной работы без Select All.
        /// </summary>
        private int EnsureBaselineCoinsOnAllScreeners()
        {
            var baseline = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            SignalCsvBaselineFallbackLogic.MergeBaselineCoinsInto(baseline);

            int securitiesAdded = 0;
            for (int i = 0; i < _screeners.Count; i++)
            {
                BotTabScreener screener = _screeners[i];
                if (screener?.SecuritiesNames == null)
                {
                    continue;
                }

                IServer server = ResolveScreenerServer(screener);
                if (server == null)
                {
                    continue;
                }

                MaybeReloadSecuritiesForProvision(i, server);
                securitiesAdded += MergeCoinsIntoScreenerSecurities(i, screener, server, baseline);
                DeduplicateScreenerSecurities(screener);
                EnsureScreenerTabsLoaded(i);
                screener.NeedToReloadTabs = true;
                screener.TryReLoadTabs(allowDeleteOrphanTabs: false);
                screener.SaveSettings();
            }

            if (securitiesAdded > 0)
            {
                RebuildTabCaches();
            }

            return securitiesAdded;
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

        private int MergeCoinsIntoScreenerSecurities(
            int screenerIdx,
            BotTabScreener screener,
            IServer server,
            HashSet<string> coins)
        {
            if (screener == null || server?.Securities == null || coins == null || coins.Count == 0)
            {
                return 0;
            }

            string exchangeId = GetExchangeId(screenerIdx);
            string symbolExample = screenerIdx < _bot.SymbolExamples.Count
                ? _bot.SymbolExamples[screenerIdx].ValueString
                : string.Empty;
            string suffixes = _bot.SuffixesToStrip.ValueString;
            string secClassFilter = screener.SecuritiesClass;
            int added = 0;

            foreach (string coin in coins)
            {
                if (ScreenerAlreadyHasCoin(screener, coin, exchangeId, symbolExample, suffixes))
                {
                    continue;
                }

                Security match = FindSecurityForCoin(
                    server.Securities,
                    coin,
                    exchangeId,
                    symbolExample,
                    suffixes,
                    secClassFilter);

                if (match == null)
                {
                    continue;
                }

                screener.SecuritiesNames.Add(new ActivatedSecurity
                {
                    SecurityName = match.Name,
                    SecurityClass = match.NameClass,
                    IsOn = true
                });
                added++;
            }

            return added;
        }

        private static bool ScreenerAlreadyHasCoin(
            BotTabScreener screener,
            string coin,
            string exchangeId,
            string symbolExample,
            string suffixes)
        {
            for (int i = 0; i < screener.SecuritiesNames.Count; i++)
            {
                if (ExchangeSymbolTemplate.SecurityMatchesCoin(
                        screener.SecuritiesNames[i].SecurityName,
                        coin,
                        exchangeId,
                        symbolExample,
                        suffixes))
                {
                    return true;
                }
            }

            return false;
        }

        private static Security FindSecurityForCoin(
            List<Security> securities,
            string coin,
            string exchangeId,
            string symbolExample,
            string suffixes,
            string secClassFilter)
        {
            for (int i = 0; i < securities.Count; i++)
            {
                Security sec = securities[i];
                if (!string.IsNullOrEmpty(secClassFilter) &&
                    !string.Equals(sec.NameClass, secClassFilter, StringComparison.Ordinal))
                {
                    continue;
                }

                if (ExchangeSymbolTemplate.SecurityMatchesCoin(
                        sec.Name,
                        coin,
                        exchangeId,
                        symbolExample,
                        suffixes))
                {
                    return sec;
                }
            }

            return null;
        }

        public void ReleaseMonitoringResources()
        {
            DisconnectAllCoins();

            lock (_bot.Sync)
            {
                if (!_shared.PositionsOpened)
                {
                    _shared.TradePairs.Clear();
                    ClearFundingCaches();
                    _shared.State = SignalBotState.Idle;
                    _bot.PositionLifecycle?.UnwireAll();
                }

                _shared.PendingConnects.Clear();
                _shared.ManuallyDisconnectedTabs.Clear();
                TrimTabCaches();
                TrimTabThrottleCaches();
            }
        }

        public void SeedFundingCacheFromPair(CarryTradePair pair)
        {
            if (!CarryTradePairCoinGuard.TryGetCoin(pair, out string coin))
            {
                return;
            }

            SeedFundingLegCache(pair.LongExIdx, coin, pair.FundingLong, pair.NextFundingTimeLong);
            SeedFundingLegCache(pair.ShortExIdx, coin, pair.FundingShort, pair.NextFundingTimeShort);
        }

        private void SeedFundingLegCache(int screenerIdx, string coin, decimal rate, DateTime nextFundingUtc)
        {
            if (string.IsNullOrWhiteSpace(coin))
            {
                return;
            }

            if (!_shared.FundingCaches[screenerIdx].TryGetValue(coin, out var cache))
            {
                cache = new FundingEntity
                {
                    SecurityNameCode = coin,
                    TimeUpdate = DateTime.UtcNow
                };
                _shared.FundingCaches[screenerIdx][coin] = cache;
            }

            if (rate != 0)
            {
                cache.CurrentValue = rate;
            }

            CarryTradeFundingTimeLogic.TryObserveFundingTime(ref cache.NextFundingTime, nextFundingUtc, DateTime.UtcNow);
            CarryTradeFundingTimeLogic.TryRollForwardExpiredFundingTime(
                ref cache.NextFundingTime,
                cache.FundingIntervalHours,
                DateTime.UtcNow);
            cache.TimeUpdate = DateTime.UtcNow;
        }

        public void RefreshPairFundingTimes(CarryTradePair pair)
        {
            if (!CarryTradePairCoinGuard.TryGetCoin(pair, out string coin))
            {
                return;
            }

            DateTime now = DateTime.UtcNow;
            RefreshLegFundingTime(pair, coin, pair.LongExIdx, isLong: true, now);
            RefreshLegFundingTime(pair, coin, pair.ShortExIdx, isLong: false, now);
        }

        private void RefreshLegFundingTime(CarryTradePair pair, string coin, int exIdx, bool isLong, DateTime nowUtc)
        {
            if (exIdx < 0 || exIdx >= _shared.FundingCaches.Count)
            {
                return;
            }

            if (!_shared.FundingCaches[exIdx].TryGetValue(coin, out var cache))
            {
                return;
            }

            DateTime observed = isLong ? pair.NextFundingTimeLong : pair.NextFundingTimeShort;
            CarryTradeFundingTimeLogic.TryObserveFundingTime(ref observed, cache.NextFundingTime, nowUtc);
            CarryTradeFundingTimeLogic.TryObserveFundingTime(
                ref observed,
                isLong ? pair.NextFundingTimeLong : pair.NextFundingTimeShort,
                nowUtc);
            CarryTradeFundingTimeLogic.TryRollForwardExpiredFundingTime(
                ref observed,
                cache.FundingIntervalHours,
                nowUtc);

            cache.NextFundingTime = observed;
            if (isLong)
            {
                pair.NextFundingTimeLong = observed;
                if (cache.CurrentValue != 0)
                {
                    pair.FundingLong = cache.CurrentValue;
                }
            }
            else
            {
                pair.NextFundingTimeShort = observed;
                if (cache.CurrentValue != 0)
                {
                    pair.FundingShort = cache.CurrentValue;
                }
            }
        }

        /// <summary>
        /// Обновляет funding из tab.Funding для всех активных пар (poll fallback; основной путь — FundingChangedEvent).
        /// </summary>
        public void RefreshFundingFromSignalPairs()
        {
            var now = DateTime.UtcNow;
            BeginFundingPinBatch();

            try
            {
                foreach (var pair in SnapshotActiveTradePairs())
                {
                    if (!CarryTradePairCoinGuard.TryGetCoin(pair, out string coin))
                    {
                        continue;
                    }

                    ResolvePairTabs(pair, out BotTabSimple tLong, out BotTabSimple tShort);

                    if (tLong != null)
                    {
                        UpdateFundingFromOsEngine(tLong, coin, pair.LongExIdx, now);
                    }

                    if (tShort != null)
                    {
                        UpdateFundingFromOsEngine(tShort, coin, pair.ShortExIdx, now);
                    }

                    RefreshPairFundingTimes(pair);
                }
            }
            finally
            {
                EndFundingPinBatch();
            }
        }

        public bool TryGetFundingDiagnostics(CarryTradePair pair, out string message)
        {
            return TryGetFundingDiagnostics(pair, out message, requireNearestHour: true);
        }

        public bool TryGetFundingDiagnostics(
            CarryTradePair pair,
            out string message,
            bool requireNearestHour)
        {
            message = string.Empty;

            if (!CarryTradePairCoinGuard.TryGetCoin(pair, out _))
            {
                message = "нет имени монеты (SecurityName)";
                return false;
            }

            var now = DateTime.UtcNow;
            RefreshPairFundingTimes(pair);

            bool longOk = CarryTradeFundingTimeLogic.IsFutureFundingTime(now, pair.NextFundingTimeLong);
            bool shortOk = CarryTradeFundingTimeLogic.IsFutureFundingTime(now, pair.NextFundingTimeShort);

            if (!longOk && !shortOk)
            {
                bool anyKnown =
                    CarryTradeFundingTimeLogic.IsKnownFundingTime(pair.NextFundingTimeLong) ||
                    CarryTradeFundingTimeLogic.IsKnownFundingTime(pair.NextFundingTimeShort);
                string body =
                    $"long {FormatFundingTime(pair.LongExName, pair.NextFundingTimeLong, now)}, " +
                    $"short {FormatFundingTime(pair.ShortExName, pair.NextFundingTimeShort, now)}";
                message = anyKnown
                    ? $"NextFundingTime просрочен ({body})"
                    : $"нет точного NextFundingTime ({body})";
                return false;
            }

            if (requireNearestHour &&
                !FundingTimingLogic.HasFundingSettlementInNearestHour(
                    now,
                    pair.NextFundingTimeLong,
                    pair.NextFundingTimeShort))
            {
                double mins = FundingTimingLogic.MinutesToNearestFunding(
                    now,
                    pair.NextFundingTimeLong,
                    pair.NextFundingTimeShort);
                message = $"settlement не в ближайший час (Δ{mins:F0} мин)";
                return false;
            }

            return true;
        }

        private static string FormatFundingTime(string exchange, DateTime utc, DateTime nowUtc)
        {
            if (!CarryTradeFundingTimeLogic.IsKnownFundingTime(utc))
            {
                return $"{exchange}:нет";
            }

            DateTime u = utc.ToUniversalTime();
            if (u <= nowUtc.ToUniversalTime())
            {
                return $"{exchange}:просрочен {u:HH:mm} UTC";
            }

            return $"{exchange}:{u:HH:mm} UTC";
        }

        public void UpdateFundingFromOsEngine(BotTabSimple tab, string securityName, int screenerIdx)
        {
            UpdateFundingFromOsEngine(tab, securityName, screenerIdx, DateTime.UtcNow);
        }

        public void UpdateFundingFromOsEngine(BotTabSimple tab, string securityName, int screenerIdx, DateTime nowUtc)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(securityName))
                {
                    return;
                }

                if (!_shared.FundingCaches[screenerIdx].ContainsKey(securityName))
                {
                    _shared.FundingCaches[screenerIdx][securityName] = new FundingEntity
                    {
                        SecurityNameCode = securityName,
                        TimeUpdate = DateTime.UtcNow
                    };
                }

                var cache = _shared.FundingCaches[screenerIdx][securityName];
                var funding = tab?.Funding;
                if (funding == null)
                {
                    return;
                }

                bool timePinned = false;
                bool rolled = false;
                if (CarryTradeFundingTimeLogic.IsKnownFundingTime(funding.NextFundingTime))
                {
                    timePinned = CarryTradeFundingTimeLogic.TryObserveFundingTime(
                        ref cache.NextFundingTime,
                        funding.NextFundingTime,
                        nowUtc);
                }

                if (funding.CurrentValue != 0)
                {
                    cache.CurrentValue = CarryTradePnlLogic.FromOsEngineValue(funding.CurrentValue);
                }

                if (funding.FundingIntervalHours > 0)
                {
                    cache.FundingIntervalHours = funding.FundingIntervalHours;
                }

                rolled = CarryTradeFundingTimeLogic.TryRollForwardExpiredFundingTime(
                    ref cache.NextFundingTime,
                    cache.FundingIntervalHours,
                    nowUtc);

                if (timePinned || rolled || funding.CurrentValue != 0)
                {
                    cache.TimeUpdate = DateTime.UtcNow;

                    if (_bot.ShouldLogLegacyDebug && timePinned &&
                        CoinNameNormalizer.TryGetTabCacheKey(
                            securityName,
                            _bot.SuffixesToStrip.ValueString,
                            out string pinCoin))
                    {
                        string pinKey = $"{pinCoin}@{screenerIdx}";
                        string line =
                            $"💰 {pinCoin}@{screenerIdx}: rate={funding.CurrentValue:F4}, " +
                            $"next={cache.NextFundingTime:yyyy-MM-dd HH:mm:ss} UTC (pinned)";
                        QueueFundingPinLog(pinKey, line, nowUtc);
                    }
                }
                else if (_bot.ShouldLogLegacyDebug &&
                         CarryTradeFundingTimeLogic.IsKnownFundingTime(funding.NextFundingTime) &&
                         CoinNameNormalizer.TryGetTabCacheKey(
                             securityName,
                             _bot.SuffixesToStrip.ValueString,
                             out string debugCoin))
                {
                    string pinKey = $"{debugCoin}@{screenerIdx}";
                    if (ShouldLogFundingPin(pinKey, nowUtc))
                    {
                        _bot.SendBotLog(
                            $"🔍 {debugCoin}@{screenerIdx}: funding time unchanged (pin) next={cache.NextFundingTime:HH:mm} UTC",
                            LogMessageType.System);
                    }
                }
                else if (_bot.ShouldLogDebug && funding.CurrentValue != 0)
                {
                    _bot.SendBotLog(
                        $"⚠️ {securityName}@{screenerIdx}: rate={funding.CurrentValue:F4}, NextFundingTime не готов (interval={funding.FundingIntervalHours})",
                        LogMessageType.System);
                }
            }
            catch (Exception ex)
            {
                _bot.SendBotLog($"⚠️ Funding update error {securityName}: {ex.Message}", LogMessageType.Error);
            }
        }

        public void TrimFundingCaches()
        {
            if ((DateTime.UtcNow - _shared.LastMemoryCleanup) < MemoryCleanupInterval)
            {
                return;
            }

            _shared.LastMemoryCleanup = DateTime.UtcNow;

            var activeCoins = new HashSet<string>(
                SnapshotAllTradePairs()
                    .Select(p => p.SecurityName)
                    .Where(c => !string.IsNullOrWhiteSpace(c)),
                StringComparer.OrdinalIgnoreCase);
            if (activeCoins.Count == 0)
            {
                ClearFundingCaches();
                TrimTabCaches();
                TrimTabThrottleCaches();
                return;
            }

            for (int i = 0; i < _shared.FundingCaches.Count; i++)
            {
                StringLogThrottle.PruneInactiveKeys(
                    _bot.Sync,
                    _shared.FundingCaches[i],
                    activeCoins,
                    static _ => true);
            }

            TrimTabCaches();
            TrimTabThrottleCaches();
        }

        public void TrimTabThrottleCaches()
        {
            var retainTabs = BuildActiveTabReferences();
            TabEventThrottle.PruneInactiveKeys(_bot.Sync, _shared.LastHandleCandleCallByTab, retainTabs);
            TabEventThrottle.PruneInactiveKeys(_bot.Sync, _shared.LastFundingEventByTab, retainTabs);
            PruneFundingPinLogKeys(retainTabs);
            PruneConnectLogKeys(retainTabs);
        }

        private bool ShouldLogFundingPin(string key, DateTime nowUtc)
        {
            return StringLogThrottle.ShouldProcess(
                _bot.Sync,
                _lastFundingPinLog,
                key,
                FundingPinLogThrottle,
                nowUtc);
        }

        private void BeginFundingPinBatch()
        {
            _fundingPinBatchActive = true;
            _fundingPinBatchLines.Clear();
        }

        private void EndFundingPinBatch()
        {
            if (!_fundingPinBatchActive)
            {
                return;
            }

            _fundingPinBatchActive = false;
            FlushFundingPinBatch();
        }

        private void QueueFundingPinLog(string pinKey, string line, DateTime nowUtc)
        {
            if (!_bot.ShouldLogLegacyDebug || string.IsNullOrEmpty(line))
            {
                return;
            }

            if (!ShouldLogFundingPin(pinKey, nowUtc))
            {
                return;
            }

            if (_fundingPinBatchActive)
            {
                _fundingPinBatchLines.Add(line);
                return;
            }

            _bot.SendBotLog(line, LogMessageType.System);
        }

        private void FlushFundingPinBatch()
        {
            if (!_bot.ShouldLogLegacyDebug || _fundingPinBatchLines.Count == 0)
            {
                return;
            }

            if (_fundingPinBatchLines.Count >= CarryTradeExchangeWarmPriority.BatchSummaryMinCount)
            {
                _bot.SendBotLog(
                    CarryTradeExchangeWarmPriority.FormatBurstSummary("💰 Funding pinned", _fundingPinBatchLines),
                    LogMessageType.System);
                return;
            }

            foreach (string line in _fundingPinBatchLines)
            {
                _bot.SendBotLog(line, LogMessageType.System);
            }
        }

        private void BeginConnectLogBatch()
        {
            _connectBatchActive = true;
            _connectBatchLines.Clear();
        }

        private void EndConnectLogBatch()
        {
            if (!_connectBatchActive)
            {
                return;
            }

            _connectBatchActive = false;
            FlushConnectLogBatch();
        }

        private bool ShouldLogConnect(string key, DateTime nowUtc)
        {
            return StringLogThrottle.ShouldProcess(
                _bot.Sync,
                _lastConnectLog,
                key,
                CarryTradeExchangeWarmPriority.ConnectLogThrottle,
                nowUtc);
        }

        private void QueueConnectLog(string key, string line, DateTime nowUtc)
        {
            if (string.IsNullOrEmpty(line))
            {
                return;
            }

            if (!ShouldLogConnect(key, nowUtc))
            {
                return;
            }

            if (_connectBatchActive)
            {
                _connectBatchLines.Add(line);
                return;
            }

            _bot.SendBotLog(line, LogMessageType.System);
        }

        private void FlushConnectLogBatch()
        {
            if (_connectBatchLines.Count == 0)
            {
                return;
            }

            if (_connectBatchLines.Count >= CarryTradeExchangeWarmPriority.BatchSummaryMinCount)
            {
                _bot.SendBotLog(
                    CarryTradeExchangeWarmPriority.FormatBurstSummary("✅ Connect batch", _connectBatchLines),
                    LogMessageType.System);
                return;
            }

            foreach (string line in _connectBatchLines)
            {
                _bot.SendBotLog(line, LogMessageType.System);
            }
        }

        private void PruneFundingPinLogKeys(HashSet<BotTabSimple> retainTabs)
        {
            StringLogThrottle.PruneInactiveKeys(
                _bot.Sync,
                _lastFundingPinLog,
                BuildFundingPinLogActiveKeys(retainTabs));
        }

        private void PruneConnectLogKeys(HashSet<BotTabSimple> retainTabs)
        {
            StringLogThrottle.PruneInactiveKeys(
                _bot.Sync,
                _lastConnectLog,
                BuildFundingPinLogActiveKeys(retainTabs));
        }

        private HashSet<string> BuildFundingPinLogActiveKeys(HashSet<BotTabSimple> retainTabs)
        {
            var activeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < _screeners.Count; i++)
            {
                foreach (var tab in SnapshotScreenerTabs(i))
                {
                    if (tab?.Connector == null || (retainTabs != null && !retainTabs.Contains(tab)))
                    {
                        continue;
                    }

                    if (!CoinNameNormalizer.TryGetTabCacheKey(
                            tab.Connector.SecurityName,
                            _bot.SuffixesToStrip.ValueString,
                            out string coin))
                    {
                        continue;
                    }

                    activeKeys.Add($"{coin}@{i}");
                }
            }

            return activeKeys;
        }

        private bool IsCoinListedOnExchange(int screenerIdx, string baseCoin)
        {
            if (screenerIdx < 0 || screenerIdx >= _screeners.Count || string.IsNullOrWhiteSpace(baseCoin))
            {
                return false;
            }

            BotTabScreener screener = _screeners[screenerIdx];
            IServer server = ResolveScreenerServer(screener);
            if (screener == null || server?.Securities == null)
            {
                return false;
            }

            string coin = baseCoin.Trim();
            string exchangeId = GetExchangeId(screenerIdx);
            string symbolExample = screenerIdx < _bot.SymbolExamples.Count
                ? _bot.SymbolExamples[screenerIdx].ValueString
                : string.Empty;
            string suffixes = _bot.SuffixesToStrip.ValueString;

            return FindSecurityForCoin(
                       server.Securities,
                       coin,
                       exchangeId,
                       symbolExample,
                       suffixes,
                       screener.SecuritiesClass) != null;
        }

        private bool IsExchangeSecuritiesCatalogReady(int screenerIdx, IServer server)
        {
            if (screenerIdx < 0 || screenerIdx >= _screeners.Count || server?.Securities == null)
            {
                return false;
            }

            BotTabScreener screener = _screeners[screenerIdx];
            string exchangeId = GetExchangeId(screenerIdx);
            string symbolExample = screenerIdx < _bot.SymbolExamples.Count
                ? _bot.SymbolExamples[screenerIdx].ValueString
                : string.Empty;
            string suffixes = _bot.SuffixesToStrip.ValueString;

            bool baselineListed = FindSecurityForCoin(
                server.Securities,
                "BTC",
                exchangeId,
                symbolExample,
                suffixes,
                screener?.SecuritiesClass) != null;

            return CarryTradeCoinProvisionLogic.IsExchangeSecuritiesCatalogReady(
                server.Securities.Count,
                baselineListed,
                exchangeId);
        }

        private HashSet<BotTabSimple> BuildActiveTabReferences()
        {
            var retainTabs = new HashSet<BotTabSimple>();

            foreach (var tab in _shared.ConnectedTabs)
            {
                if (tab != null)
                {
                    retainTabs.Add(tab);
                }
            }

            foreach (var tab in GetAllowedSignalTabs())
            {
                if (tab != null)
                {
                    retainTabs.Add(tab);
                }
            }

            return retainTabs;
        }

        public void ClearFundingCaches()
        {
            for (int i = 0; i < _shared.FundingCaches.Count; i++)
            {
                _shared.FundingCaches[i].Clear();
            }
        }

        public void WaitForApiRateLimit()
        {
            if ((DateTime.UtcNow - _shared.ApiCallCountResetTime).TotalMinutes >= 1)
            {
                _shared.ApiCallCount = 0;
                _shared.ApiCallCountResetTime = DateTime.UtcNow;
            }

            var elapsed = DateTime.UtcNow - _shared.LastApiCallTime;
            if (elapsed.TotalMilliseconds < _bot.ApiRequestDelayMs.ValueInt)
            {
                Thread.Sleep((int)(_bot.ApiRequestDelayMs.ValueInt - elapsed.TotalMilliseconds));
            }

            _shared.LastApiCallTime = DateTime.UtcNow;
            _shared.ApiCallCount++;
        }

        public void UpdateReadyStatus()
        {
            for (int i = 0; i < _screeners.Count; i++)
            {
                var tab = SnapshotScreenerTabs(i).FirstOrDefault(t => t != null && t.EventsIsOn);
                _shared.IsReady[i] = tab != null && tab.IsConnected && tab.IsReadyToTrade && tab.Connector != null;
            }
        }

        public BotTabSimple GetTab(int idx, string coin)
        {
            if (string.IsNullOrWhiteSpace(coin) || idx < 0 || idx >= _shared.TabCaches.Count)
            {
                return null;
            }

            return _shared.TabCaches[idx].TryGetValue(coin, out var tab) ? tab : null;
        }

        /// <summary>
        /// Все вкладки всех скринеров (без дублей) — для сканера сирот и усиленной проверки открытых ног.
        /// </summary>
        public IEnumerable<BotTabSimple> EnumerateAllScreenerTabs()
        {
            var seen = new HashSet<BotTabSimple>();
            for (int i = 0; i < _screeners.Count; i++)
            {
                foreach (var tab in SnapshotScreenerTabs(i))
                {
                    if (tab != null && seen.Add(tab))
                    {
                        yield return tab;
                    }
                }
            }
        }

        public int TryFindScreenerIndex(BotTabSimple tab) => FindScreenerIndex(tab);

        internal void ApplyScreenerNames(CarryTradePair pair)
        {
            if (pair == null)
            {
                return;
            }

            if (pair.LongExIdx >= 0 && pair.LongExIdx < _screeners.Count)
            {
                pair.LongExName = _screeners[pair.LongExIdx].TabName;
            }

            if (pair.ShortExIdx >= 0 && pair.ShortExIdx < _screeners.Count)
            {
                pair.ShortExName = _screeners[pair.ShortExIdx].TabName;
            }
        }

        // Fix A (offline-leg escalation): последний server-level reconnect на биржу застрявшей ноги.
        private readonly Dictionary<string, DateTime> _offlineLegServerReconnectUtc =
            new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        private static IServer ResolveTabServer(BotTabSimple tab)
        {
            if (tab?.Connector == null)
            {
                return null;
            }

            List<IServer> servers = ServerMaster.GetServers();
            if (servers == null)
            {
                return null;
            }

            for (int i = 0; i < servers.Count; i++)
            {
                IServer server = servers[i];
                if (server.ServerType == tab.Connector.ServerType &&
                    string.Equals(server.ServerNameAndPrefix, tab.Connector.ServerFullName, StringComparison.Ordinal))
                {
                    return server;
                }
            }

            return null;
        }

        /// <summary>
        /// Fix A: если нога с открытой позицией залипла offline дольше грейса, а exchange-level
        /// watchdog её не поднял (одиночный неликвид &lt; 50% вкладок) — StopServer/StartServer
        /// биржи этой ноги. Крайняя мера, throttle на биржу. Возвращает true, если reconnect запущен.
        /// </summary>
        public bool MaybeEscalateOfflineLegServerReconnect(BotTabSimple tab, DateTime offlineSinceUtc)
        {
            if (_shared.IsDisposed || tab == null)
            {
                return false;
            }

            IServer server = ResolveTabServer(tab);
            if (server == null)
            {
                return false;
            }

            string key = !string.IsNullOrWhiteSpace(server.ServerNameAndPrefix)
                ? server.ServerNameAndPrefix
                : server.ServerType.ToString();

            DateTime now = DateTime.UtcNow;
            _offlineLegServerReconnectUtc.TryGetValue(key, out DateTime last);
            if (!CarryTradeOrphanForceCloseLogic.ShouldEscalateOfflineLegServerReconnect(
                    offlineSinceUtc,
                    now,
                    last,
                    CarryTradeOrphanForceCloseLogic.OfflineLegServerReconnectAfter,
                    CarryTradeOrphanForceCloseLogic.OfflineLegServerReconnectThrottle))
            {
                return false;
            }

            _offlineLegServerReconnectUtc[key] = now;
            try
            {
                server.StopServer();
                server.StartServer();
                _bot.SendBotLog(
                    $"🩺 Offline-leg escalation [{key}]: StopServer→StartServer " +
                    $"(нога {tab.Connector?.SecurityName ?? tab.TabName} offline ≥" +
                    $"{CarryTradeOrphanForceCloseLogic.OfflineLegServerReconnectAfter.TotalMinutes:F0}м, " +
                    $"exchange-watchdog не поднял)",
                    LogMessageType.System);
                return true;
            }
            catch (Exception ex)
            {
                _bot.SendBotLog(
                    $"⚠️ Offline-leg escalation [{key}]: {ex.Message}",
                    LogMessageType.Error);
                return false;
            }
        }

        /// <summary>
        /// Форсированное переподключение вкладки: EventsIsOn + Connector.ReconnectHard
        /// (пересоздаёт candle series / market depth после reconnect биржи).
        /// </summary>
        public void ForceReconnectTab(BotTabSimple tab)
        {
            if (tab == null || _shared.ManuallyDisconnectedTabs.Contains(tab))
            {
                return;
            }

            if (!tab.EventsIsOn)
            {
                tab.EventsIsOn = true;
            }

            lock (_bot.Sync)
            {
                if (!_shared.ConnectedTabs.Contains(tab))
                {
                    _shared.ConnectedTabs.Add(tab);
                }
            }

            try
            {
                tab.Connector?.ReconnectHard();
            }
            catch (Exception ex)
            {
                _bot.SendBotLog(
                    $"⚠️ ForceReconnect {tab.Connector?.SecurityName ?? tab.TabName}: {ex.Message}",
                    LogMessageType.Error);
            }
        }

        /// <summary>
        /// Разбудить warm-вкладки без стакана (OKX после WS reconnect и т.п.).
        /// </summary>
        /// <param name="exchangeFilter">например "okx"; null/empty — все биржи.</param>
        /// <param name="forceWake">true — ReconnectHard по всем EventsIsOn (кнопка UI).</param>
        /// <param name="bypassThrottle">true — не ждать общий wake-throttle (health soft: только stale).</param>
        public int WakeStaleWarmTabs(
            string exchangeFilter = null,
            bool forceWake = false,
            bool bypassThrottle = false)
        {
            if (_shared.IsDisposed)
            {
                return 0;
            }

            DateTime now = DateTime.UtcNow;
            TimeSpan throttle = CarryTradeStaleTabWakeLogic.ResolveWakeThrottle(exchangeFilter);
            if (!CarryTradeStaleTabWakeLogic.ShouldRunWakeCycle(
                    bypassThrottle || forceWake,
                    _lastStaleTabWakeUtc,
                    now,
                    throttle))
            {
                return 0;
            }

            // UI force — все EventsIsOn; soft/health — только пустой стакан / offline.
            bool wakeAllEventsOn = forceWake;
            int maxTabs = CarryTradeStaleTabWakeLogic.ResolveMaxTabsPerWake(exchangeFilter, wakeAllEventsOn);
            int woken = 0;

            for (int i = 0; i < _screeners.Count && woken < maxTabs; i++)
            {
                string exchangeId = GetExchangeId(i);
                if (!CarryTradeStaleTabWakeLogic.ExchangeMatchesFilter(exchangeId, exchangeFilter))
                {
                    continue;
                }

                foreach (BotTabSimple tab in SnapshotScreenerTabs(i))
                {
                    if (tab == null || woken >= maxTabs)
                    {
                        break;
                    }

                    if (_shared.ManuallyDisconnectedTabs.Contains(tab))
                    {
                        continue;
                    }

                    if (!CarryTradeStaleTabWakeLogic.ShouldWakeTab(
                            tab.EventsIsOn,
                            tab.IsConnected,
                            tab.PriceBestBid,
                            tab.PriceBestAsk,
                            forceWake: wakeAllEventsOn))
                    {
                        continue;
                    }

                    ForceReconnectTab(tab);
                    woken++;
                }
            }

            if (woken > 0)
            {
                _lastStaleTabWakeUtc = now;
                RebuildTabCaches();
                string scope = string.IsNullOrWhiteSpace(exchangeFilter) ? "all" : exchangeFilter.Trim();
                _bot.SendBotLog(
                    $"⏰ Wake stale tabs ({scope}): ReconnectHard ×{woken}" +
                    (forceWake ? " [force]" : string.Empty) +
                    (bypassThrottle && !forceWake ? " [health]" : string.Empty),
                    LogMessageType.System);
            }
            else if (forceWake)
            {
                _lastStaleTabWakeUtc = now;
                string scope = string.IsNullOrWhiteSpace(exchangeFilter) ? "all" : exchangeFilter.Trim();
                _bot.SendBotLog(
                    $"⏰ Wake stale tabs ({scope}): нечего будить (нет EventsIsOn / уже живы)",
                    LogMessageType.System);
            }

            return woken;
        }

        /// <summary>
        /// Сторож: Disconnect → StartServer; zombie Connect (пустые warm-стаканы) → soft Wake → hard Stop/Start.
        /// Без рестарта процесса OsEngine. Throttle / state — bounded Dictionary по exchangeId.
        /// </summary>
        public void WatchExchangeHealth()
        {
            if (_shared.IsDisposed || !_bot.IsExchangeHealthWatchdogOn)
            {
                return;
            }

            DateTime now = DateTime.UtcNow;
            if (!CarryTradeExchangeHealthLogic.ShouldRunProbe(
                    _lastExchangeHealthProbeUtc,
                    now,
                    CarryTradeExchangeHealthLogic.DefaultProbeThrottle))
            {
                return;
            }

            _lastExchangeHealthProbeUtc = now;

            for (int i = 0; i < _screeners.Count; i++)
            {
                string exchangeId = GetExchangeId(i);
                if (string.IsNullOrEmpty(exchangeId))
                {
                    continue;
                }

                BotTabScreener screener = _screeners[i];
                IServer server = ResolveScreenerServer(screener);
                if (server == null)
                {
                    continue;
                }

                int eventsOn = 0;
                int staleWarm = 0;
                foreach (BotTabSimple tab in SnapshotScreenerTabs(i))
                {
                    if (tab == null || !tab.EventsIsOn)
                    {
                        continue;
                    }

                    eventsOn++;
                    if (CarryTradeExchangeHealthLogic.IsWarmTabStale(
                            tab.EventsIsOn,
                            tab.IsConnected,
                            tab.PriceBestBid,
                            tab.PriceBestAsk))
                    {
                        staleWarm++;
                    }
                }

                bool connected = server.ServerStatus == ServerConnectStatus.Connect;
                bool unhealthy = connected
                    && CarryTradeExchangeHealthLogic.IsExchangeUnhealthy(eventsOn, staleWarm);

                _exchangeUnhealthySinceUtc.TryGetValue(exchangeId, out DateTime prevSince);
                DateTime unhealthySince = CarryTradeExchangeHealthLogic.UpdateUnhealthySince(
                    unhealthy,
                    prevSince,
                    now);
                if (unhealthySince.Year > 1970)
                {
                    _exchangeUnhealthySinceUtc[exchangeId] = unhealthySince;
                }
                else
                {
                    _exchangeUnhealthySinceUtc.Remove(exchangeId);
                }

                _exchangeDisconnectSinceUtc.TryGetValue(exchangeId, out DateTime prevDisconnectSince);
                DateTime disconnectSince = CarryTradeExchangeHealthLogic.UpdateDisconnectSince(
                    connected,
                    prevDisconnectSince,
                    now);
                if (disconnectSince.Year > 1970)
                {
                    _exchangeDisconnectSinceUtc[exchangeId] = disconnectSince;
                }
                else
                {
                    _exchangeDisconnectSinceUtc.Remove(exchangeId);
                }

                _exchangeLastSoftWakeUtc.TryGetValue(exchangeId, out DateTime lastSoft);
                _exchangeLastHardReconnectUtc.TryGetValue(exchangeId, out DateTime lastHard);
                _exchangeLastStartServerUtc.TryGetValue(exchangeId, out DateTime lastStart);

                ExchangeHealthAction action = CarryTradeExchangeHealthLogic.DecideAction(
                    watchdogEnabled: true,
                    serverConnected: connected,
                    isUnhealthy: unhealthy,
                    unhealthySinceUtc: unhealthySince,
                    lastSoftWakeUtc: lastSoft,
                    lastHardReconnectUtc: lastHard,
                    lastStartServerUtc: lastStart,
                    nowUtc: now,
                    unhealthyBeforeSoft: CarryTradeExchangeHealthLogic.UnhealthyBeforeSoft,
                    softToHardGrace: CarryTradeExchangeHealthLogic.SoftToHardGrace,
                    hardReconnectThrottle: CarryTradeExchangeHealthLogic.HardReconnectThrottle,
                    startServerThrottle: CarryTradeExchangeHealthLogic.StartServerThrottle,
                    disconnectSinceUtc: disconnectSince,
                    disconnectHardGrace: CarryTradeExchangeHealthLogic.DisconnectHardGrace);

                if (action == ExchangeHealthAction.None)
                {
                    continue;
                }

                try
                {
                    switch (action)
                    {
                        case ExchangeHealthAction.StartServer:
                            server.StartServer();
                            _exchangeLastStartServerUtc[exchangeId] = now;
                            _bot.SendBotLog(
                                $"🩺 Exchange health [{exchangeId}]: server Disconnect → StartServer",
                                LogMessageType.System);
                            MaybeAlertExchangeHealth(
                                exchangeId,
                                now,
                                $"Exchange health [{exchangeId}]: был Disconnect → StartServer");
                            break;

                        case ExchangeHealthAction.SoftWakeTabs:
                            // Только реально stale вкладки; не force-wake всех EventsIsOn
                            // (OKX ReconnectHard storm → remote close + fake "doesn't exist", 14.08).
                            int woken = WakeStaleWarmTabs(
                                exchangeFilter: exchangeId,
                                forceWake: false,
                                bypassThrottle: true);
                            _exchangeLastSoftWakeUtc[exchangeId] = now;
                            _bot.SendBotLog(
                                $"🩺 Exchange health [{exchangeId}]: soft Wake stale tabs" +
                                $" (stale={staleWarm}/{eventsOn}, woken={woken})",
                                LogMessageType.System);
                            break;

                        case ExchangeHealthAction.HardReconnectServer:
                            server.StopServer();
                            server.StartServer();
                            _exchangeLastHardReconnectUtc[exchangeId] = now;
                            _exchangeLastStartServerUtc[exchangeId] = now;
                            // Следующий soft снова возможен после нового unhealthy-цикла.
                            _exchangeLastSoftWakeUtc.Remove(exchangeId);
                            _exchangeUnhealthySinceUtc[exchangeId] = now;
                            // Сброс disconnect-таймера: иначе HardReconnect спамится каждые HardThrottle.
                            _exchangeDisconnectSinceUtc[exchangeId] = now;
                            string hardReason = connected
                                ? $"zombie Connect, stale={staleWarm}/{eventsOn}"
                                : $"prolonged Disconnect ≥{CarryTradeExchangeHealthLogic.DisconnectHardGrace.TotalMinutes:F0}м";
                            _bot.SendBotLog(
                                $"🩺 Exchange health [{exchangeId}]: HARD StopServer→StartServer" +
                                $" ({hardReason})",
                                LogMessageType.System);
                            MaybeAlertExchangeHealth(
                                exchangeId,
                                now,
                                $"Exchange health [{exchangeId}]: HARD reconnect ({hardReason})");
                            break;
                    }
                }
                catch (Exception ex)
                {
                    _bot.SendBotLog(
                        $"⚠️ Exchange health [{exchangeId}] {action}: {ex.Message}",
                        LogMessageType.Error);
                }
            }

            PruneExchangeHealthMaps(now);
        }

        private void MaybeAlertExchangeHealth(string exchangeId, DateTime nowUtc, string message)
        {
            _exchangeLastHealthAlertUtc.TryGetValue(exchangeId, out DateTime lastAlert);
            if (!CarryTradeExchangeHealthLogic.ShouldSendUserAlert(
                    lastAlert,
                    nowUtc,
                    CarryTradeExchangeHealthLogic.UserAlertThrottle))
            {
                return;
            }

            _exchangeLastHealthAlertUtc[exchangeId] = nowUtc;
            _bot.SendUserLog($"🩺 {message}");
        }

        /// <summary>Последнее soft/HARD/StartServer для биржи (UTC).</summary>
        public DateTime GetLastHealthActionUtc(string exchangeId)
        {
            if (string.IsNullOrWhiteSpace(exchangeId))
            {
                return DateTime.MinValue;
            }

            _exchangeLastSoftWakeUtc.TryGetValue(exchangeId, out DateTime soft);
            _exchangeLastHardReconnectUtc.TryGetValue(exchangeId, out DateTime hard);
            _exchangeLastStartServerUtc.TryGetValue(exchangeId, out DateTime start);
            return CarryTradeExchangeHealthLogic.MaxHealthActionUtc(soft, hard, start);
        }

        /// <summary>
        /// P2: блок нового open после health-действия или при активном REST 429 backoff на ногах.
        /// </summary>
        public bool ShouldBlockOpenAfterHealthOrRateLimit(
            int longExIdx,
            int shortExIdx,
            DateTime nowUtc,
            bool bothBooksAlive,
            out string reason)
        {
            reason = string.Empty;
            string longEx = GetExchangeId(longExIdx);
            string shortEx = GetExchangeId(shortExIdx);
            DateTime lastHealth = CarryTradeOpenHealthGateLogic.MaxUtc(
                GetLastHealthActionUtc(longEx),
                GetLastHealthActionUtc(shortEx));

            if (CarryTradeOpenHealthGateLogic.ShouldBlockAfterHealthAction(
                    lastHealth,
                    nowUtc,
                    CarryTradeOpenHealthGateLogic.CoolDownAfterHealthAction,
                    out reason))
            {
                return true;
            }

            DateTime longUntil = DateTime.MinValue;
            DateTime shortUntil = DateTime.MinValue;
            bool longBackoff = !string.IsNullOrEmpty(longEx)
                && ExchangeRestThrottle.IsInBackoff(longEx, nowUtc, out longUntil);
            bool shortBackoff = !string.IsNullOrEmpty(shortEx)
                && ExchangeRestThrottle.IsInBackoff(shortEx, nowUtc, out shortUntil);

            if (CarryTradeOpenHealthGateLogic.ShouldBypassBitgetBackoff(
                    longBackoff,
                    longEx,
                    shortBackoff,
                    shortEx,
                    bothBooksAlive))
            {
                return false;
            }

            DateTime until = CarryTradeOpenHealthGateLogic.MaxUtc(
                longBackoff ? longUntil : DateTime.MinValue,
                shortBackoff ? shortUntil : DateTime.MinValue);

            return CarryTradeOpenHealthGateLogic.ShouldBlockWhileRateLimited(
                longBackoff || shortBackoff,
                until,
                nowUtc,
                out reason);
        }

        public bool ArePairBooksAlive(CarryTradePair pair)
        {
            if (pair == null)
            {
                return false;
            }

            ResolvePairTabs(pair, out BotTabSimple tLong, out BotTabSimple tShort);
            if (tLong == null || tShort == null)
            {
                return false;
            }

            return CarryTradeDeadBookLogic.IsBookAlive(
                tLong.PriceBestAsk,
                tLong.PriceBestBid,
                tShort.PriceBestAsk,
                tShort.PriceBestBid);
        }

        private void PruneExchangeHealthMaps(DateTime nowUtc)
        {
            // Ключи = exchangeId (~4). Prune по возрасту > 24h на случай переименования маппинга.
            static void Prune(Dictionary<string, DateTime> map, DateTime now)
            {
                if (map.Count == 0)
                {
                    return;
                }

                List<string> drop = null;
                foreach (KeyValuePair<string, DateTime> kv in map)
                {
                    if (kv.Value.Year > 1970 && (now - kv.Value) > TimeSpan.FromHours(24))
                    {
                        drop ??= new List<string>();
                        drop.Add(kv.Key);
                    }
                }

                if (drop == null)
                {
                    return;
                }

                for (int i = 0; i < drop.Count; i++)
                {
                    map.Remove(drop[i]);
                }
            }

            Prune(_exchangeLastSoftWakeUtc, nowUtc);
            Prune(_exchangeLastHardReconnectUtc, nowUtc);
            Prune(_exchangeLastStartServerUtc, nowUtc);
            Prune(_exchangeLastHealthAlertUtc, nowUtc);
            // unhealthySince очищается при healthy; prune остаток.
            Prune(_exchangeUnhealthySinceUtc, nowUtc);
            // disconnectSince НЕ age-prune: иначе после 24ч Disconnect снова soft StartServer
            // вместо HardReconnect. Карта ограничена ~числом бирж; сброс при Connect.
        }

        public void RebuildTabCaches()
        {
            for (int i = 0; i < _shared.TabCaches.Count; i++)
            {
                _shared.TabCaches[i].Clear();
            }

            foreach (var tab in _shared.ConnectedTabs)
            {
                if (tab?.Connector == null || !tab.EventsIsOn)
                {
                    continue;
                }

                for (int i = 0; i < _screeners.Count; i++)
                {
                    if (!SnapshotScreenerTabs(i).Contains(tab))
                    {
                        continue;
                    }

                    if (!CoinNameNormalizer.TryGetTabCacheKey(
                            tab.Connector.SecurityName,
                            _bot.SuffixesToStrip.ValueString,
                            out string baseName))
                    {
                        continue;
                    }

                    _shared.TabCaches[i][baseName] = tab;
                }
            }
        }

        public List<BotTabSimple> SnapshotScreenerTabs(BotTabScreener screener)
        {
            if (screener?.Tabs == null)
            {
                return new List<BotTabSimple>();
            }

            try
            {
                return screener.Tabs.ToList();
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is OverflowException || ex is ArgumentException)
            {
                return new List<BotTabSimple>();
            }
        }

        public List<BotTabSimple> SnapshotScreenerTabs(int screenerIdx)
        {
            if (screenerIdx < 0 || screenerIdx >= _screeners.Count)
            {
                return new List<BotTabSimple>();
            }

            return SnapshotScreenerTabs(_screeners[screenerIdx]);
        }

        public int CountScreenerTabs()
        {
            int count = 0;
            foreach (var screener in _screeners)
            {
                count += SnapshotScreenerTabs(screener).Count;
            }

            return count;
        }

        public void OnManualConnectionChanged(BotTabSimple tab, bool connect)
        {
            if (connect)
            {
                _shared.ManuallyDisconnectedTabs.Remove(tab);
                tab.EventsIsOn = true;
                lock (_bot.Sync)
                {
                    if (!_shared.ConnectedTabs.Contains(tab))
                    {
                        _shared.ConnectedTabs.Add(tab);
                    }
                }
            }
            else
            {
                _shared.ManuallyDisconnectedTabs.Add(tab);
                tab.EventsIsOn = false;
                lock (_bot.Sync)
                {
                    _shared.ConnectedTabs.Remove(tab);
                }
                for (int i = 0; i < _shared.TabCaches.Count; i++)
                {
                    string coin = CoinNameNormalizer.GetBaseCoinName(
                        tab.Connector?.SecurityName ?? string.Empty,
                        _bot.SuffixesToStrip.ValueString);
                    if (!string.IsNullOrEmpty(coin))
                    {
                        _shared.TabCaches[i].Remove(coin);
                    }
                }
            }

            RebuildTabCaches();
            UpdateReadyStatus();
        }

        private void OnScreenerNewTabCreated(BotTabSimple tab)
        {
            if (_shared.IsDisposed || tab == null)
            {
                return;
            }

            tab.EventsIsOn = ShouldTabBeConnectedForSignal(tab);
            _bot.PositionLifecycle?.WireTab(tab);
            try
            {
                SyncFundingEventSubscriptions();
            }
            catch (Exception ex) when (ex is OverflowException || ex is InvalidOperationException || ex is IndexOutOfRangeException)
            {
                _bot.SendBotLog($"⚠️ OnScreenerNewTabCreated SyncFunding: {ex.GetType().Name} — {ex.Message}", LogMessageType.Error);
            }

            _bot.Ui.ScheduleConnectionsTableUpdate();
        }

        /// <summary>
        /// Досоздаёт вкладку screener для монеты из CSV: merge в SecuritiesNames + TryReLoadTabs (add-only).
        /// Не требует Select All — ищет инструмент в server.Securities после ReloadSecurities.
        /// </summary>
        internal bool EnsureCoinProvisioned(int screenerIdx, string baseCoin)
        {
            if (screenerIdx < 0 || screenerIdx >= _screeners.Count || string.IsNullOrWhiteSpace(baseCoin))
            {
                return false;
            }

            string coin = baseCoin.Trim();
            if (IsSessionCoinExcluded(screenerIdx, coin))
            {
                return false;
            }

            if (FindTabForCoin(screenerIdx, coin) != null)
            {
                return true;
            }

            BotTabScreener screener = _screeners[screenerIdx];
            IServer server = ResolveScreenerServer(screener);
            if (screener == null || server == null)
            {
                return false;
            }

            string exchangeId = GetExchangeId(screenerIdx);
            string symbolExample = screenerIdx < _bot.SymbolExamples.Count
                ? _bot.SymbolExamples[screenerIdx].ValueString
                : string.Empty;
            string suffixes = _bot.SuffixesToStrip.ValueString;

            MaybeReloadSecuritiesForProvision(screenerIdx, server);

            bool alreadyListed = ScreenerAlreadyHasCoin(screener, coin, exchangeId, symbolExample, suffixes);
            var coins = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { coin };
            int added = MergeCoinsIntoScreenerSecurities(screenerIdx, screener, server, coins);

            if (added == 0 && !alreadyListed)
            {
                return false;
            }

            if (!CarryTradeCoinProvisionLogic.NeedsTabReloadAfterMerge(
                    added,
                    alreadyListed,
                    tabExists: false))
            {
                return FindTabForCoin(screenerIdx, coin) != null;
            }

            bool hasOpenLegs = _bot.PositionLifecycle?.HasOpenCarryLegs() ?? false;
            if (hasOpenLegs)
            {
                PinOpenLegSecurities(screenerIdx, screener);
            }

            EnsureScreenerTabsLoaded(screenerIdx);

            if (FindTabForCoin(screenerIdx, coin) != null)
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
                if (_bot.ShouldLogLegacyDebug)
                {
                    _bot.SendBotLog(
                        $"⚠️ Provision TryReLoadTabs {coin}@{exchangeId}: {ex.Message}",
                        LogMessageType.System);
                }
            }

            RebuildTabCaches();

            if (added > 0)
            {
                _bot.SendBotLog(
                    $"📎 Provision: {coin} → {exchangeId} (SecuritiesNames +{added})",
                    LogMessageType.System);
            }

            return FindTabForCoin(screenerIdx, coin) != null;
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

        private int ComparePendingConnectSlowExchangeFirst(PendingCoinConnect a, PendingCoinConnect b)
        {
            int byExchange = CarryTradeExchangeWarmPriority.GetConnectPriority(GetExchangeId(a.ScreenerIdx))
                .CompareTo(CarryTradeExchangeWarmPriority.GetConnectPriority(GetExchangeId(b.ScreenerIdx)));
            if (byExchange != 0)
            {
                return byExchange;
            }

            return string.Compare(a.BaseCoin, b.BaseCoin, StringComparison.OrdinalIgnoreCase);
        }

        private void ConnectPairLegsSlowExchangeFirst(CarryTradePair pair)
        {
            if (!CarryTradePairCoinGuard.TryGetCoin(pair, out string coin))
            {
                return;
            }

            foreach (int screenerIdx in CarryTradeExchangeWarmPriority.OrderLegIndices(
                         pair.LongExIdx,
                         pair.ShortExIdx,
                         GetExchangeId))
            {
                ConnectCoinOnScreener(screenerIdx, coin);
            }
        }

        private void ConnectCoinOnScreener(int screenerIdx, string baseCoin)
        {
            if (string.IsNullOrWhiteSpace(baseCoin) || IsSessionCoinExcluded(screenerIdx, baseCoin))
            {
                return;
            }

            if (!TryConnectCoinOnScreener(screenerIdx, baseCoin) && !IsSessionCoinExcluded(screenerIdx, baseCoin))
            {
                QueuePendingConnect(screenerIdx, baseCoin);
            }
        }

        private bool TryConnectCoinOnScreener(int screenerIdx, string baseCoin)
        {
            if (screenerIdx < 0 || screenerIdx >= _screeners.Count || string.IsNullOrWhiteSpace(baseCoin))
            {
                return false;
            }

            if (IsSessionCoinExcluded(screenerIdx, baseCoin))
            {
                return false;
            }

            EnsureCoinProvisioned(screenerIdx, baseCoin);
            EnsureScreenerTabsLoaded(screenerIdx);

            string exchangeId = GetExchangeId(screenerIdx);
            string symbolExample = screenerIdx < _bot.SymbolExamples.Count
                ? _bot.SymbolExamples[screenerIdx].ValueString
                : string.Empty;
            var expectedSymbols = ExchangeSymbolTemplate.BuildSymbolCandidates(baseCoin, exchangeId, symbolExample);

            foreach (var tab in SnapshotScreenerTabs(screenerIdx))
            {
                if (tab?.Connector == null)
                {
                    continue;
                }

                if (!ExchangeSymbolTemplate.SecurityMatchesCoin(
                        tab.Connector.SecurityName,
                        baseCoin,
                        exchangeId,
                        symbolExample,
                        _bot.SuffixesToStrip.ValueString))
                {
                    continue;
                }

                if (!tab.EventsIsOn)
                {
                    tab.EventsIsOn = true;
                }

                lock (_bot.Sync)
                {
                    if (!_shared.ConnectedTabs.Contains(tab))
                    {
                        _shared.ConnectedTabs.Add(tab);
                    }
                }

                QueueConnectLog(
                    $"{baseCoin}@{screenerIdx}",
                    $"✅ Connect: {baseCoin} на {_screeners[screenerIdx].TabName} ({tab.Connector.SecurityName}), " +
                    $"биржа={exchangeId}, маска={ExchangeSymbolTemplate.GetEffectiveTemplate(exchangeId, symbolExample)}",
                    DateTime.UtcNow);
                return true;
            }

            IServer server = ResolveScreenerServer(_screeners[screenerIdx]);
            MaybeReloadSecuritiesForProvision(screenerIdx, server);
            if (!IsCoinListedOnExchange(screenerIdx, baseCoin))
            {
                if (!IsExchangeSecuritiesCatalogReady(screenerIdx, server))
                {
                    return false;
                }

                string expectedList = expectedSymbols.Count > 0
                    ? string.Join(" | ", expectedSymbols.Take(4))
                    : ExchangeSymbolTemplate.BuildPrimarySymbol(baseCoin, exchangeId, symbolExample);
                string listingLog =
                    $"❌ Монета {baseCoin} не найдена на Screener {_screeners[screenerIdx].TabName} ({exchangeId}). " +
                    $"Ожидалось: {expectedList}. Инструмент отсутствует в server.Securities.";
                AddSessionCoinExclusion(screenerIdx, baseCoin, "инструмент отсутствует на бирже", listingLog);
                return false;
            }

            return false;
        }

        private BotTabSimple FindTabForCoin(int screenerIdx, string baseCoin)
        {
            if (screenerIdx < 0 || screenerIdx >= _screeners.Count)
            {
                return null;
            }

            EnsureScreenerTabsLoaded(screenerIdx);

            string exchangeId = GetExchangeId(screenerIdx);
            string symbolExample = screenerIdx < _bot.SymbolExamples.Count
                ? _bot.SymbolExamples[screenerIdx].ValueString
                : string.Empty;

            foreach (var tab in SnapshotScreenerTabs(screenerIdx))
            {
                if (tab?.Connector == null)
                {
                    continue;
                }

                if (ExchangeSymbolTemplate.SecurityMatchesCoin(
                        tab.Connector.SecurityName,
                        baseCoin,
                        exchangeId,
                        symbolExample,
                        _bot.SuffixesToStrip.ValueString))
                {
                    return tab;
                }
            }

            return null;
        }

        private void QueuePendingConnect(int screenerIdx, string baseCoin)
        {
            if (IsSessionCoinExcluded(screenerIdx, baseCoin))
            {
                return;
            }

            if (_shared.PendingConnects.Any(p => p.ScreenerIdx == screenerIdx &&
                                                 string.Equals(p.BaseCoin, baseCoin, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            _shared.PendingConnects.Add(new PendingCoinConnect
            {
                ScreenerIdx = screenerIdx,
                BaseCoin = baseCoin,
                AddedUtc = DateTime.UtcNow
            });
        }

        private void EnsureScreenerTabsLoaded(int screenerIdx)
        {
            if (screenerIdx < 0 || screenerIdx >= _screeners.Count)
            {
                return;
            }

            _screeners[screenerIdx].TryLoadTabs();
        }

        private string GetExchangeId(int screenerIdx)
        {
            return screenerIdx >= 0 && screenerIdx < _bot.ExchangeIds.Count
                ? _bot.ExchangeIds[screenerIdx].ValueString.Trim().ToLowerInvariant()
                : string.Empty;
        }

        private bool IsSessionCoinExcluded(int screenerIdx, string baseCoin)
        {
            string key = SessionCoinExclusionKey.Build(GetExchangeId(screenerIdx), baseCoin);
            return !string.IsNullOrEmpty(key) && _shared.SessionCoinExclusions.Contains(key);
        }

        private void AddSessionCoinExclusion(int screenerIdx, string baseCoin, string reason, string listingFailureLog = null)
        {
            string key = SessionCoinExclusionKey.Build(GetExchangeId(screenerIdx), baseCoin);
            if (string.IsNullOrEmpty(key) || !_shared.SessionCoinExclusions.Add(key))
            {
                return;
            }

            if (!string.IsNullOrEmpty(listingFailureLog))
            {
                _bot.SendBotLog(listingFailureLog, LogMessageType.System);
            }

            string exchangeId = GetExchangeId(screenerIdx);
            _bot.SendBotLog(
                $"⏭️ {baseCoin} на {exchangeId}: добавлена в список исключений до перезапуска OsEngine ({reason})",
                LogMessageType.System);
        }

        private void TrimTabCaches()
        {
            var activeCoins = new HashSet<string>(
                SnapshotAllTradePairs()
                    .Select(p => p.SecurityName)
                    .Where(c => !string.IsNullOrWhiteSpace(c)),
                StringComparer.OrdinalIgnoreCase);
            if (activeCoins.Count == 0)
            {
                for (int i = 0; i < _shared.TabCaches.Count; i++)
                {
                    _shared.TabCaches[i].Clear();
                }

                return;
            }

            for (int i = 0; i < _shared.TabCaches.Count; i++)
            {
                foreach (string key in _shared.TabCaches[i].Keys.ToList())
                {
                    if (!activeCoins.Contains(key))
                    {
                        _shared.TabCaches[i].Remove(key);
                    }
                }
            }
        }

        private void AllowWarmTab(HashSet<BotTabSimple> allowed, BotTabSimple tab, string reason)
        {
            if (tab == null)
            {
                return;
            }

            allowed.Add(tab);
            lock (_bot.Sync)
            {
                if (!_tabWarmReasons.ContainsKey(tab))
                {
                    _tabWarmReasons[tab] = reason;
                }
            }
        }

        private void OnWarmTabConnectionChanged(BotTabSimple tab, bool connected, bool wasConnected)
        {
            if (tab?.Connector == null)
            {
                return;
            }

            string coin = CoinNameNormalizer.GetBaseCoinName(tab.Connector.SecurityName, _bot.SuffixesToStrip.ValueString);
            int screenerIdx = FindScreenerIndex(tab);
            string exchange = screenerIdx >= 0 && screenerIdx < _screeners.Count
                ? CarryTradeSnapshotFormatting.FormatExchangeId(_bot.ExchangeIds[screenerIdx].ValueString, _screeners[screenerIdx].TabName)
                : tab.TabName;
            string legKey = BuildLegDiagnosticKey(screenerIdx, coin);
            string warmLogReason = null;

            lock (_bot.Sync)
            {
                if (connected && !wasConnected)
                {
                    _tabWarmReasons.TryGetValue(tab, out string reason);
                    reason = string.IsNullOrWhiteSpace(reason) ? "selective" : reason;
                    if (!_warmLegDiagnostics.TryGetValue(legKey, out WarmLegDiagnosticState state))
                    {
                        state = new WarmLegDiagnosticState();
                        _warmLegDiagnostics[legKey] = state;
                    }

                    state.Connected = true;
                    state.Ready = false;
                    state.ConnectedSinceUtc = DateTime.UtcNow;
                    _coinTradeReadyLogged.Remove(coin);
                    warmLogReason = reason;
                }
                else if (!connected && wasConnected)
                {
                    if (_warmLegDiagnostics.TryGetValue(legKey, out WarmLegDiagnosticState state))
                    {
                        state.Connected = false;
                        state.Ready = false;
                        state.ConnectedSinceUtc = DateTime.MinValue;
                    }

                    _coinTradeReadyLogged.Remove(coin);
                }
            }

            if (connected && !wasConnected && warmLogReason != null)
            {
                _bot.SendBotLog(
                    $"🔥 WARM START {coin} {exchange} reason={warmLogReason}",
                    LogMessageType.System);
            }
        }

        private void TrackWarmReadyTransitions()
        {
            foreach (var pair in SnapshotActiveTradePairs())
            {
                string coin = pair.SecurityName;
                if (string.IsNullOrWhiteSpace(coin))
                {
                    continue;
                }

                bool longReady = IsLegReady(pair.LongExIdx, coin);
                bool shortReady = IsLegReady(pair.ShortExIdx, coin);
                string warmReadyLog = null;

                lock (_bot.Sync)
                {
                    UpdateLegReadyState(pair.LongExIdx, coin, longReady);
                    UpdateLegReadyState(pair.ShortExIdx, coin, shortReady);

                    if (longReady && shortReady)
                    {
                        if (_coinTradeReadyLogged.Add(coin))
                        {
                            double warmSeconds = GetCoinWarmSeconds(pair);
                            warmReadyLog =
                                $"✅ WARM READY {coin} long={pair.LongExName} short={pair.ShortExName} after={warmSeconds:F0}s";
                        }
                    }
                    else
                    {
                        _coinTradeReadyLogged.Remove(coin);
                    }
                }

                if (!string.IsNullOrEmpty(warmReadyLog))
                {
                    _bot.SendBotLog(warmReadyLog, LogMessageType.System);
                }
            }

            PruneWarmDiagnostics();
        }

        private void PruneWarmDiagnostics()
        {
            lock (_bot.Sync)
            {
                PruneWarmDiagnosticsCore();
            }
        }

        private void PruneWarmDiagnosticsCore()
        {
            if (!_bot.ShouldLogLegacyDebug)
            {
                if (_warmLegDiagnostics.Count > 0 || _coinTradeReadyLogged.Count > 0)
                {
                    _warmLegDiagnostics.Clear();
                    _coinTradeReadyLogged.Clear();
                }

                return;
            }

            var activeLegKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in SnapshotActiveTradePairs())
            {
                if (string.IsNullOrWhiteSpace(pair.SecurityName))
                {
                    continue;
                }

                activeLegKeys.Add(BuildLegDiagnosticKey(pair.LongExIdx, pair.SecurityName));
                activeLegKeys.Add(BuildLegDiagnosticKey(pair.ShortExIdx, pair.SecurityName));
            }

            foreach (string key in _warmLegDiagnostics.Keys.ToList())
            {
                if (!activeLegKeys.Contains(key))
                {
                    _warmLegDiagnostics.Remove(key);
                }
            }

            var activeCoins = new HashSet<string>(
                SnapshotActiveTradePairs()
                    .Select(p => p.SecurityName)
                    .Where(c => !string.IsNullOrWhiteSpace(c)),
                StringComparer.OrdinalIgnoreCase);

            foreach (string coin in _coinTradeReadyLogged.ToList())
            {
                if (!activeCoins.Contains(coin))
                {
                    _coinTradeReadyLogged.Remove(coin);
                }
            }
        }

        private void UpdateLegReadyState(int screenerIdx, string coin, bool ready)
        {
            string legKey = BuildLegDiagnosticKey(screenerIdx, coin);
            if (!_warmLegDiagnostics.TryGetValue(legKey, out WarmLegDiagnosticState state))
            {
                return;
            }

            state.Ready = ready && state.Connected;
        }

        private double GetCoinWarmSeconds(CarryTradePair pair)
        {
            double longSec = GetLegWarmSeconds(pair.LongExIdx, pair.SecurityName);
            double shortSec = GetLegWarmSeconds(pair.ShortExIdx, pair.SecurityName);
            return Math.Max(longSec, shortSec);
        }

        private double GetLegWarmSeconds(int screenerIdx, string coin)
        {
            string legKey = BuildLegDiagnosticKey(screenerIdx, coin);
            if (!_warmLegDiagnostics.TryGetValue(legKey, out WarmLegDiagnosticState state) ||
                state.ConnectedSinceUtc == DateTime.MinValue)
            {
                return 0;
            }

            return (DateTime.UtcNow - state.ConnectedSinceUtc).TotalSeconds;
        }

        private int FindScreenerIndex(BotTabSimple tab)
        {
            for (int i = 0; i < _screeners.Count; i++)
            {
                if (SnapshotScreenerTabs(_screeners[i]).Contains(tab))
                {
                    return i;
                }
            }

            return -1;
        }

        private static string BuildLegDiagnosticKey(int screenerIdx, string coin) =>
            $"{screenerIdx}:{coin}";
    }

    internal sealed class FundingTabSubscription
    {
        public ConnectorCandles Connector { get; set; }
        public Action<FundingEntity> Handler { get; set; }
    }

    /// <summary>
    /// Потокобезопасный снимок journal OsEngine — защита от Collection was modified при screener refresh.
    /// </summary>
    internal static class CarryTradeJournalSnapshot
    {
        public static List<Position> SnapshotPositions(IEnumerable<Position> positionsAll)
        {
            if (positionsAll == null)
            {
                return new List<Position>();
            }

            try
            {
                return positionsAll.ToList();
            }
            catch (InvalidOperationException)
            {
                return new List<Position>();
            }
        }
    }
}
