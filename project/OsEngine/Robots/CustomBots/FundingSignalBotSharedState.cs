using System;
using System.Collections.Generic;
using OsEngine.Entity;
using OsEngine.OsTrader.Panels.Tab;

namespace OsEngine.Robots.Arbitrage
{
    /// <summary>
    /// Общее изменяемое состояние executor — передаётся ConnectionManager, TradeExecutor и UI.
    /// </summary>
    internal sealed class FundingSignalBotSharedState
    {
        public readonly List<CarryTradePair> TradePairs = new List<CarryTradePair>();
        // Снимок последнего применённого списка монет (старый .csv). Переживает очистку TradePairs,
        // чтобы в «мёртвое» окно часа (позиции уже закрыты ~:10, нового .csv ещё нет до ~:35)
        // прогревать монеты из старого списка — большая их часть повторится в новом списке.
        public readonly List<CarryTradePair> WarmCarryoverPairs = new List<CarryTradePair>();
        public readonly List<BotTabSimple> ConnectedTabs = new List<BotTabSimple>();
        public readonly HashSet<BotTabSimple> ManuallyDisconnectedTabs = new HashSet<BotTabSimple>();
        public readonly List<PendingCoinConnect> PendingConnects = new List<PendingCoinConnect>();
        public readonly HashSet<string> SessionCoinExclusions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public readonly List<Dictionary<string, OsEngine.Entity.Funding>> FundingCaches = new List<Dictionary<string, OsEngine.Entity.Funding>>();
        public readonly List<Dictionary<string, BotTabSimple>> TabCaches = new List<Dictionary<string, BotTabSimple>>();
        public readonly List<bool> IsReady = new List<bool>();

        public SignalBotState State = SignalBotState.Idle;
        public bool PositionsOpened;
        public bool PositionsClosed;
        public bool IsDisposed;
        public string LastSignalFingerprint = string.Empty;
        public string ActiveSignalCreatedAt = string.Empty;
        public DateTime PositionOpenTime = DateTime.MinValue;
        public DateTime TargetFundingUtc = DateTime.MinValue;
        public int TotalTrades;
        public int SuccessfulTrades;
        public DateTime LastMemoryCleanup = DateTime.MinValue;
        public readonly Dictionary<BotTabSimple, DateTime> LastHandleCandleCallByTab = new Dictionary<BotTabSimple, DateTime>();
        public readonly Dictionary<BotTabSimple, DateTime> LastFundingEventByTab = new Dictionary<BotTabSimple, DateTime>();
        public DateTime LastCacheUpdate = DateTime.MinValue;
        public DateTime LastApiCallTime = DateTime.MinValue;
        public int ApiCallCount;
        public DateTime ApiCallCountResetTime = DateTime.MinValue;
        public DateTime StaleWaitingFundingSinceUtc = DateTime.MinValue;
        /// <summary>Последний settlement UTC, в котором выполнен relaxed Best-PNL вход при открытых позициях.</summary>
        public DateTime LastBestPnlBatchOpenSettlementUtc = DateTime.MinValue;
        /// <summary>Сколько relaxed Best-PNL входов уже выполнено в LastBestPnlBatchOpenSettlementUtc (для лимита >1).</summary>
        public int BestPnlOpenCountInSettlement = 0;

        /// <summary>
        /// Блоклист ноги exchange|coin до UTC (напр. Bybit 110126 — нет signed agreement).
        /// Ключ: <c>bybit|AMC</c> (OrdinalIgnoreCase).
        /// </summary>
        public readonly Dictionary<string, DateTime> ExchangeLegBlockedUntilUtc =
            new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Причина блоклиста по тому же ключу (для лога skip).</summary>
        public readonly Dictionary<string, string> ExchangeLegBlockReason =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    internal sealed class PendingCoinConnect
    {
        public int ScreenerIdx { get; set; }
        public string BaseCoin { get; set; } = string.Empty;
        public DateTime AddedUtc { get; set; }
    }
}
