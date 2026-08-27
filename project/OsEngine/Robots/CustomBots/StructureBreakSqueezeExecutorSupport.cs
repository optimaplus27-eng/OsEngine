/*
 * Structure Break Squeeze executor — paper slot, limit POC, TTL, SL/TP, thesis, collision.
 * UniqueComment prefix SBS_. Persist: Engine\Log\TradeHistory\structure_break_open_{bot}.txt
 */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace OsEngine.Robots.Arbitrage
{
    public sealed class StructureBreakPaperPosition
    {
        public string UniqueComment { get; set; } = string.Empty;
        public string Symbol { get; set; } = string.Empty;
        public string ExchangeId { get; set; } = string.Empty;
        public StructureBreakDirection Direction { get; set; }
        public StructureBreakState State { get; set; } = StructureBreakState.Working;
        public decimal LimitPx { get; set; }
        public decimal EntryPrice { get; set; }
        public decimal Volume { get; set; }
        public decimal InitialVolume { get; set; }
        public decimal StopPx { get; set; }
        public decimal Tp1Px { get; set; }
        public decimal Tp2Px { get; set; }
        public decimal BeStopPx { get; set; }
        public bool Tp1Done { get; set; }
        public DateTime ArmedAtUtc { get; set; }
        public DateTime EntryUtc { get; set; }
        public DateTime ValidUntilUtc { get; set; }
        public StructureBreakSignalRecord EntrySignal { get; set; }
        public decimal ScoreAtEntry { get; set; }
    }

    public sealed class StructureBreakOpenSlot
    {
        public string UniqueComment { get; set; } = string.Empty;
        public StructureBreakSignalRecord Signal { get; set; }
        public StructureBreakPaperPosition Paper { get; set; }
        public int ExchangeIndex { get; set; }
        public decimal PeakPnlPct { get; set; }
        public DateTime EntryUtc { get; set; }
        public DateTime TradFiHaltSinceUtc { get; set; }

        public static string BuildPositionKey(string symbol, string exchangeId) =>
            $"{symbol?.Trim()}@{exchangeId?.Trim().ToLowerInvariant()}";

        public string PositionKey => BuildPositionKey(
            Paper?.Symbol ?? Signal?.Symbol,
            Paper?.ExchangeId ?? Signal?.ExchangeId);
    }

    public static class StructureBreakUniqueComment
    {
        private static int _sequence;

        public static string Build(string symbol, DateTime entryUtc)
        {
            string coin = symbol?
                .Replace("/USDT", string.Empty, StringComparison.OrdinalIgnoreCase)
                .Trim() ?? "COIN";
            int seq = Interlocked.Increment(ref _sequence);
            return $"{StructureBreakSqueezeVersion.UniqueCommentPrefix}{coin}_{entryUtc:yyyyMMdd_HHmmssfff}_{seq % 1000:D3}";
        }

        public static bool IsOwn(string comment) =>
            !string.IsNullOrWhiteSpace(comment) &&
            comment.StartsWith(StructureBreakSqueezeVersion.UniqueCommentPrefix, StringComparison.OrdinalIgnoreCase);
    }

    public static class StructureBreakPnlLogic
    {
        public static decimal CalculatePnlPct(
            StructureBreakDirection direction,
            decimal entryPrice,
            decimal markPrice)
        {
            if (entryPrice <= 0m || markPrice <= 0m)
            {
                return 0m;
            }

            return direction == StructureBreakDirection.Long
                ? (markPrice - entryPrice) / entryPrice * 100m
                : (entryPrice - markPrice) / entryPrice * 100m;
        }
    }

    public static class StructureBreakOrderGate
    {
        /// <summary>
        /// Live order (limit/market close) only when the tab is connected.
        /// Paper never sends an exchange order.
        /// </summary>
        public static bool ShouldSubmitOrder(bool paperTrading, bool tabConnected)
        {
            return paperTrading || tabConnected;
        }
    }

    public static class StructureBreakDirectionLogic
    {
        public static StructureBreakDirection Parse(string direction)
        {
            if (string.Equals(direction, "Short", StringComparison.OrdinalIgnoreCase))
            {
                return StructureBreakDirection.Short;
            }

            if (string.Equals(direction, "Long", StringComparison.OrdinalIgnoreCase))
            {
                return StructureBreakDirection.Long;
            }

            return StructureBreakDirection.None;
        }
    }

    public static class StructureBreakEntryValidation
    {
        public static bool IsStale(StructureBreakSignalRecord signal, DateTime nowUtc)
        {
            return signal == null || signal.ValidUntilUtc.ToUniversalTime() <= nowUtc.ToUniversalTime();
        }

        public static bool IsSignalFresh(StructureBreakSignalRecord signal, DateTime nowUtc, int maxAgeMinutes)
        {
            if (IsStale(signal, nowUtc))
            {
                return false;
            }

            if (maxAgeMinutes <= 0)
            {
                return true;
            }

            double ageMinutes = (nowUtc.ToUniversalTime() - signal.CreatedAt.ToUniversalTime()).TotalMinutes;
            return ageMinutes <= maxAgeMinutes;
        }

        public static bool MeetsMinScore(StructureBreakSignalRecord signal, decimal minScore)
        {
            return signal != null && signal.Score >= minScore;
        }

        public static bool IsTradeable(StructureBreakSignalRecord signal)
        {
            return StructureBreakDirectionLogic.Parse(signal?.Direction) != StructureBreakDirection.None
                   && signal.Poc > 0m
                   && signal.StopPx > 0m;
        }
    }

    public static class StructureBreakLimitLogic
    {
        public static bool ShouldFill(StructureBreakDirection direction, decimal mark, decimal poc)
        {
            if (mark <= 0m || poc <= 0m)
            {
                return false;
            }

            return direction == StructureBreakDirection.Long
                ? mark <= poc
                : direction == StructureBreakDirection.Short && mark >= poc;
        }
    }

    public sealed class StructureBreakLiveThesis
    {
        public decimal? Funding { get; set; }
        public decimal? LsAccounts { get; set; }
        public decimal? OpenInterest { get; set; }
    }

    public sealed class StructureBreakTradeOptions
    {
        public StructureBreakConfig Config { get; set; } = new();
        public bool OnlyClose { get; set; }
        public bool ThesisExitEnabled { get; set; } = true;
        public bool SimulateLimitFill { get; set; } = true;
        public StructureBreakLiveThesis Live { get; set; }
    }

    public sealed class StructureBreakTradeStep
    {
        public StructureBreakState State { get; set; }
        public bool Filled { get; set; }
        public bool Closed { get; set; }
        public bool Tp1Hit { get; set; }
        public decimal CloseVolume { get; set; }
        public string Reason { get; set; } = string.Empty;
    }

    public static class StructureBreakTradeLogic
    {
        public static StructureBreakPaperPosition CreateWorking(
            StructureBreakSignalRecord signal,
            decimal volume,
            DateTime nowUtc)
        {
            if (signal == null)
            {
                return null;
            }

            StructureBreakDirection direction = StructureBreakDirectionLogic.Parse(signal.Direction);
            if (direction == StructureBreakDirection.None || volume <= 0m)
            {
                return null;
            }

            DateTime now = nowUtc.ToUniversalTime();
            return new StructureBreakPaperPosition
            {
                UniqueComment = StructureBreakUniqueComment.Build(signal.Symbol, now),
                Symbol = signal.Symbol,
                ExchangeId = signal.ExchangeId,
                Direction = direction,
                State = StructureBreakState.Working,
                LimitPx = signal.Poc,
                Volume = volume,
                InitialVolume = volume,
                StopPx = signal.StopPx,
                Tp1Px = signal.Tp1Px,
                Tp2Px = signal.Tp2Px,
                ArmedAtUtc = signal.CreatedAt.Year > 1970 ? signal.CreatedAt.ToUniversalTime() : now,
                ValidUntilUtc = signal.ValidUntilUtc.ToUniversalTime(),
                EntrySignal = signal,
                ScoreAtEntry = signal.Score
            };
        }

        public static StructureBreakTradeStep Tick(
            StructureBreakPaperPosition paper,
            decimal mark,
            DateTime nowUtc,
            StructureBreakTradeOptions options = null)
        {
            options ??= new StructureBreakTradeOptions();
            StructureBreakConfig config = options.Config ?? new StructureBreakConfig();
            var step = new StructureBreakTradeStep
            {
                State = paper?.State ?? StructureBreakState.None
            };

            if (paper == null)
            {
                step.Reason = "no paper";
                return step;
            }

            DateTime now = nowUtc.ToUniversalTime();

            if (paper.State == StructureBreakState.Armed || paper.State == StructureBreakState.Working)
            {
                return TickWorking(paper, mark, now, config, options, step);
            }

            if (paper.State == StructureBreakState.Open || paper.State == StructureBreakState.Tp1Done)
            {
                return TickOpen(paper, mark, now, options, config, step);
            }

            return step;
        }

        private static StructureBreakTradeStep TickWorking(
            StructureBreakPaperPosition paper,
            decimal mark,
            DateTime now,
            StructureBreakConfig config,
            StructureBreakTradeOptions options,
            StructureBreakTradeStep step)
        {
            DateTime deadline = paper.ValidUntilUtc.Year > 1970
                ? paper.ValidUntilUtc
                : paper.ArmedAtUtc.AddMinutes(config.EntryTtlMinutes);

            if (now >= deadline)
            {
                paper.State = StructureBreakState.Dead;
                step.State = StructureBreakState.Dead;
                step.Closed = true;
                step.Reason = "entry ttl";
                return step;
            }

            if (!options.SimulateLimitFill ||
                !StructureBreakLimitLogic.ShouldFill(paper.Direction, mark, paper.LimitPx))
            {
                step.State = StructureBreakState.Working;
                return step;
            }

            paper.EntryPrice = paper.LimitPx;
            paper.EntryUtc = now;
            paper.State = StructureBreakState.Open;
            paper.BeStopPx = BreakEvenStop(paper.Direction, paper.EntryPrice, config);
            step.State = StructureBreakState.Open;
            step.Filled = true;
            step.Reason = "poc fill";
            return step;
        }

        private static StructureBreakTradeStep TickOpen(
            StructureBreakPaperPosition paper,
            decimal mark,
            DateTime now,
            StructureBreakTradeOptions options,
            StructureBreakConfig config,
            StructureBreakTradeStep step)
        {
            if (options.OnlyClose)
            {
                return CloseAll(paper, step, "OnlyClose");
            }

            decimal stop = EffectiveStop(paper);
            if (IsStopHit(paper.Direction, mark, stop))
            {
                string reason = paper.Tp1Done ? "be stop" : "stop loss";
                return CloseAll(paper, step, reason);
            }

            if (IsTargetHit(paper.Direction, mark, paper.Tp2Px))
            {
                return CloseAll(paper, step, "take profit 2");
            }

            if (!paper.Tp1Done && IsTargetHit(paper.Direction, mark, paper.Tp1Px))
            {
                decimal closeVolume = Tp1CloseVolume(paper, config);
                paper.Volume = Math.Max(0m, paper.Volume - closeVolume);
                paper.Tp1Done = true;
                paper.State = StructureBreakState.Tp1Done;
                paper.BeStopPx = BreakEvenStop(paper.Direction, paper.EntryPrice, config);
                step.State = StructureBreakState.Tp1Done;
                step.Tp1Hit = true;
                step.CloseVolume = closeVolume;
                step.Reason = "take profit 1";
                if (paper.Volume <= 0m)
                {
                    return CloseAll(paper, step, "take profit 1");
                }

                return step;
            }

            DateTime holdStart = paper.EntryUtc.Year > 1970 ? paper.EntryUtc : paper.ArmedAtUtc;
            if (config.MaxHoldMinutes > 0 && (now - holdStart).TotalMinutes >= config.MaxHoldMinutes)
            {
                return CloseAll(paper, step, "max hold");
            }

            if (options.ThesisExitEnabled)
            {
                string thesis = StructureBreakThesisLogic.TryGetExitReason(
                    paper.Direction,
                    paper.EntrySignal,
                    options.Live,
                    config);
                if (!string.IsNullOrEmpty(thesis))
                {
                    return CloseAll(paper, step, thesis);
                }
            }

            step.State = paper.State;
            return step;
        }

        private static StructureBreakTradeStep CloseAll(
            StructureBreakPaperPosition paper,
            StructureBreakTradeStep step,
            string reason)
        {
            step.CloseVolume = paper.Volume;
            paper.Volume = 0m;
            paper.State = StructureBreakState.Closed;
            step.State = StructureBreakState.Closed;
            step.Closed = true;
            step.Reason = reason;
            return step;
        }

        public static decimal EffectiveStop(StructureBreakPaperPosition paper)
        {
            if (paper == null)
            {
                return 0m;
            }

            if (!paper.Tp1Done || paper.BeStopPx <= 0m)
            {
                return paper.StopPx;
            }

            return paper.Direction == StructureBreakDirection.Long
                ? StructureBreakAtr.Max(paper.StopPx, paper.BeStopPx)
                : paper.StopPx > 0m
                    ? StructureBreakAtr.Min(paper.StopPx, paper.BeStopPx)
                    : paper.BeStopPx;
        }

        public static decimal BreakEvenStop(
            StructureBreakDirection direction,
            decimal entry,
            StructureBreakConfig config)
        {
            if (entry <= 0m)
            {
                return 0m;
            }

            decimal fee = StructureBreakRiskLogic.RoundTripFeeRate(config ?? new StructureBreakConfig(), aggressiveEntry: false);
            return direction == StructureBreakDirection.Long
                ? entry * (1m + fee)
                : entry * (1m - fee);
        }

        private static decimal Tp1CloseVolume(StructureBreakPaperPosition paper, StructureBreakConfig config)
        {
            decimal pct = config.Tp1VolumePct <= 0m ? 50m : config.Tp1VolumePct;
            decimal close = paper.InitialVolume * (pct / 100m);
            if (close <= 0m || close >= paper.Volume)
            {
                return paper.Volume;
            }

            return close;
        }

        private static bool IsStopHit(StructureBreakDirection direction, decimal mark, decimal stop)
        {
            if (mark <= 0m || stop <= 0m)
            {
                return false;
            }

            return direction == StructureBreakDirection.Long ? mark <= stop : mark >= stop;
        }

        private static bool IsTargetHit(StructureBreakDirection direction, decimal mark, decimal target)
        {
            if (mark <= 0m || target <= 0m)
            {
                return false;
            }

            return direction == StructureBreakDirection.Long ? mark >= target : mark <= target;
        }
    }

    public static class StructureBreakThesisLogic
    {
        public static string TryGetExitReason(
            StructureBreakDirection direction,
            StructureBreakSignalRecord entry,
            StructureBreakLiveThesis live,
            StructureBreakConfig config)
        {
            if (live == null || entry == null)
            {
                return null;
            }

            config ??= new StructureBreakConfig();

            if (live.OpenInterest.HasValue &&
                StructureBreakOiConfirmLogic.IsInvalidated(live.OpenInterest.Value, entry.OiAtExtreme))
            {
                return "thesis oi back to extreme";
            }

            if (live.Funding.HasValue)
            {
                decimal funding = live.Funding.Value;
                if (direction == StructureBreakDirection.Short && funding < 0m)
                {
                    return "thesis funding flip";
                }

                if (direction == StructureBreakDirection.Long && funding > 0m)
                {
                    return "thesis funding flip";
                }
            }

            if (live.LsAccounts.HasValue && live.LsAccounts.Value > 0m)
            {
                decimal ls = live.LsAccounts.Value;
                if (direction == StructureBreakDirection.Short && ls < config.CrowdedLong)
                {
                    return "thesis ls left crowded";
                }

                if (direction == StructureBreakDirection.Long && ls > config.CrowdedShort)
                {
                    return "thesis ls left crowded";
                }
            }

            return null;
        }
    }

    public sealed class StructureBreakConfirmState
    {
        public string SignalKey { get; set; } = string.Empty;
        public int CycleCount { get; set; }
        public DateTime LastSeenUtc { get; set; }
    }

    public static class StructureBreakConfirmLogic
    {
        public static string BuildSignalKey(StructureBreakSignalRecord signal)
        {
            if (signal == null)
            {
                return string.Empty;
            }

            return $"{signal.Symbol}:{signal.ExchangeId}:{signal.Direction}:" +
                   signal.CreatedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        }

        public static int RegisterCycle(StructureBreakConfirmState state, string signalKey, DateTime nowUtc)
        {
            state ??= new StructureBreakConfirmState();
            if (string.IsNullOrEmpty(signalKey))
            {
                state.SignalKey = string.Empty;
                state.CycleCount = 0;
                return 0;
            }

            if (string.Equals(state.SignalKey, signalKey, StringComparison.Ordinal))
            {
                state.CycleCount++;
            }
            else
            {
                state.SignalKey = signalKey;
                state.CycleCount = 1;
            }

            state.LastSeenUtc = nowUtc;
            return state.CycleCount;
        }

        public static bool IsReady(StructureBreakConfirmState state, int requiredCycles)
        {
            int need = Math.Max(requiredCycles, 1);
            return state != null && state.CycleCount >= need;
        }
    }

    public static class StructureBreakReentryGuard
    {
        public static string BuildReentryKey(string symbol, string exchangeId) =>
            StructureBreakOpenSlot.BuildPositionKey(symbol, exchangeId);

        public static void Prune(IDictionary<string, DateTime> blockedUntilByKey, DateTime nowUtc)
        {
            if (blockedUntilByKey == null || blockedUntilByKey.Count == 0)
            {
                return;
            }

            var expired = blockedUntilByKey
                .Where(kvp => kvp.Value <= nowUtc)
                .Select(kvp => kvp.Key)
                .ToList();

            foreach (string key in expired)
            {
                blockedUntilByKey.Remove(key);
            }
        }

        public static bool IsBlocked(
            IDictionary<string, DateTime> blockedUntilByKey,
            string symbol,
            string exchangeId,
            DateTime nowUtc,
            out string reason)
        {
            reason = string.Empty;
            if (blockedUntilByKey == null || blockedUntilByKey.Count == 0)
            {
                return false;
            }

            string key = BuildReentryKey(symbol, exchangeId);
            if (string.IsNullOrEmpty(key) ||
                !blockedUntilByKey.TryGetValue(key, out DateTime untilUtc) ||
                untilUtc <= nowUtc)
            {
                return false;
            }

            double minutes = (untilUtc - nowUtc).TotalMinutes;
            reason = $"reentry cooldown ({minutes:F1} min)";
            return true;
        }

        public static void RegisterClose(
            IDictionary<string, DateTime> blockedUntilByKey,
            string symbol,
            string exchangeId,
            DateTime nowUtc,
            int cooldownMinutes)
        {
            if (blockedUntilByKey == null || cooldownMinutes <= 0)
            {
                return;
            }

            string key = BuildReentryKey(symbol, exchangeId);
            if (string.IsNullOrEmpty(key))
            {
                return;
            }

            blockedUntilByKey[key] = nowUtc.AddMinutes(cooldownMinutes);
        }
    }

    public static class StructureBreakCollisionLogic
    {
        public const string DefaultSuffixes = ".P, -USDT-SWAP, USDT, /USDT";

        public static bool IsForeignComment(string comment)
        {
            if (string.IsNullOrWhiteSpace(comment) || StructureBreakUniqueComment.IsOwn(comment))
            {
                return false;
            }

            if (comment.StartsWith("PD_", StringComparison.OrdinalIgnoreCase) ||
                comment.StartsWith("SM_", StringComparison.OrdinalIgnoreCase) ||
                comment.StartsWith("SmartMoneyDiv", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return CarryTradeSignalComment.IsCarryTradeOpenSignal(comment);
        }

        public static bool TryGetCoinFromComment(string comment, out string coin)
        {
            coin = string.Empty;
            if (string.IsNullOrWhiteSpace(comment))
            {
                return false;
            }

            if (comment.StartsWith("PD_", StringComparison.OrdinalIgnoreCase) ||
                comment.StartsWith("SM_", StringComparison.OrdinalIgnoreCase) ||
                comment.StartsWith(StructureBreakSqueezeVersion.UniqueCommentPrefix, StringComparison.OrdinalIgnoreCase))
            {
                int first = comment.IndexOf('_');
                int second = first >= 0 ? comment.IndexOf('_', first + 1) : -1;
                if (first < 0 || second <= first + 1)
                {
                    return false;
                }

                coin = comment.Substring(first + 1, second - first - 1).Trim();
                return coin.Length > 0;
            }

            return CarryTradePositionRecoveryLogic.TryParseCoinFromComment(comment, out coin);
        }

        public static bool IsSameCoin(string symbol, string otherSymbolOrCoin, string suffixes)
        {
            string left = CoinNameNormalizer.GetBaseCoinFromSignalSymbol(symbol, suffixes ?? DefaultSuffixes);
            string right = CoinNameNormalizer.GetBaseCoinFromSignalSymbol(otherSymbolOrCoin, suffixes ?? DefaultSuffixes);
            return !string.IsNullOrEmpty(left) &&
                   string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }

        public static bool HasCollision(
            string symbol,
            IEnumerable<string> journalComments,
            IEnumerable<string> persistSymbols,
            string suffixes = DefaultSuffixes)
        {
            if (string.IsNullOrWhiteSpace(symbol))
            {
                return false;
            }

            foreach (string comment in journalComments ?? Array.Empty<string>())
            {
                if (!IsForeignComment(comment) || !TryGetCoinFromComment(comment, out string coin))
                {
                    continue;
                }

                if (IsSameCoin(symbol, coin, suffixes))
                {
                    return true;
                }
            }

            foreach (string persistSymbol in persistSymbols ?? Array.Empty<string>())
            {
                if (IsSameCoin(symbol, persistSymbol, suffixes))
                {
                    return true;
                }
            }

            return false;
        }
    }

    public static class StructureBreakForeignOpenScanner
    {
        public static IReadOnlyList<string> CollectSymbols(string directory)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            {
                return result;
            }

            string[] files;
            try
            {
                files = Directory.GetFiles(directory, "*_open_*.txt");
            }
            catch (IOException)
            {
                return result;
            }

            foreach (string file in files)
            {
                string name = Path.GetFileName(file);
                if (name.StartsWith("structure_break_open_", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!name.StartsWith("pump_dump_open_", StringComparison.OrdinalIgnoreCase) &&
                    !name.StartsWith("smart_money_open_", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string[] lines;
                try
                {
                    lines = File.ReadAllLines(file, Encoding.UTF8);
                }
                catch (IOException)
                {
                    continue;
                }

                foreach (string line in lines)
                {
                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue;
                    }

                    string[] parts = line.Split('|');
                    if (parts.Length >= 2 && !string.IsNullOrWhiteSpace(parts[1]))
                    {
                        result.Add(parts[1].Trim());
                    }
                }
            }

            return result;
        }
    }

    public static class StructureBreakVolumeLogic
    {
        public static decimal ResolveVolume(SmartMoneyVolumeRequest request)
        {
            return SmartMoneyVolumeLogic.ResolveVolume(request);
        }
    }

    public static class StructureBreakOpenPositionStore
    {
        private static readonly object FileSync = new object();
        public const string DefaultDirectory = @"Engine\Log\TradeHistory";

        public static string BuildPath(string botInstanceName)
        {
            string safe = SanitizeBotName(botInstanceName);
            return Path.Combine(DefaultDirectory, $"structure_break_open_{safe}.txt");
        }

        public static bool TrySave(StructureBreakPaperPosition paper, decimal peakPnlPct, string botInstanceName)
        {
            if (paper == null || string.IsNullOrWhiteSpace(paper.UniqueComment) || string.IsNullOrWhiteSpace(botInstanceName))
            {
                return false;
            }

            var papers = new List<StructureBreakPaperPosition>();
            var peaks = new List<decimal>();
            if (TryLoadAll(botInstanceName, out List<StructureBreakPaperPosition> existing, out List<decimal> existingPeaks))
            {
                for (int i = 0; i < existing.Count; i++)
                {
                    if (string.Equals(existing[i].UniqueComment, paper.UniqueComment, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    papers.Add(existing[i]);
                    peaks.Add(i < existingPeaks.Count ? existingPeaks[i] : 0m);
                }
            }

            papers.Add(paper);
            peaks.Add(peakPnlPct);
            return TrySaveAll(papers, peaks, botInstanceName);
        }

        public static bool TryLoadAll(
            string botInstanceName,
            out List<StructureBreakPaperPosition> papers,
            out List<decimal> peakPnlValues)
        {
            papers = new List<StructureBreakPaperPosition>();
            peakPnlValues = new List<decimal>();
            if (string.IsNullOrWhiteSpace(botInstanceName))
            {
                return false;
            }

            string path = BuildPath(botInstanceName);
            if (!File.Exists(path))
            {
                return false;
            }

            string[] lines;
            lock (FileSync)
            {
                lines = File.ReadAllLines(path, Encoding.UTF8);
            }

            foreach (string line in lines)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                if (TryParseLine(line, out StructureBreakPaperPosition paper, out decimal peakPnl))
                {
                    papers.Add(paper);
                    peakPnlValues.Add(peakPnl);
                }
            }

            return papers.Count > 0;
        }

        public static bool TrySaveAll(
            IReadOnlyList<StructureBreakPaperPosition> papers,
            IReadOnlyList<decimal> peakPnlValues,
            string botInstanceName)
        {
            if (papers == null || papers.Count == 0 || string.IsNullOrWhiteSpace(botInstanceName))
            {
                TryClear(botInstanceName);
                return false;
            }

            var lines = new List<string>();
            for (int i = 0; i < papers.Count; i++)
            {
                StructureBreakPaperPosition paper = papers[i];
                if (paper == null || string.IsNullOrWhiteSpace(paper.UniqueComment))
                {
                    continue;
                }

                decimal peak = peakPnlValues != null && i < peakPnlValues.Count ? peakPnlValues[i] : 0m;
                lines.Add(FormatLine(paper, peak));
            }

            if (lines.Count == 0)
            {
                TryClear(botInstanceName);
                return false;
            }

            string path = BuildPath(botInstanceName);
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            lock (FileSync)
            {
                File.WriteAllLines(path, lines, Encoding.UTF8);
            }

            return true;
        }

        public static void TryRemove(string botInstanceName, string uniqueComment)
        {
            if (string.IsNullOrWhiteSpace(botInstanceName) || string.IsNullOrWhiteSpace(uniqueComment))
            {
                return;
            }

            if (!TryLoadAll(botInstanceName, out List<StructureBreakPaperPosition> papers, out List<decimal> peaks))
            {
                return;
            }

            var keepPapers = new List<StructureBreakPaperPosition>();
            var keepPeaks = new List<decimal>();
            for (int i = 0; i < papers.Count; i++)
            {
                if (string.Equals(papers[i].UniqueComment, uniqueComment, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                keepPapers.Add(papers[i]);
                keepPeaks.Add(i < peaks.Count ? peaks[i] : 0m);
            }

            if (keepPapers.Count == 0)
            {
                TryClear(botInstanceName);
                return;
            }

            TrySaveAll(keepPapers, keepPeaks, botInstanceName);
        }

        public static void TryClear(string botInstanceName)
        {
            if (string.IsNullOrWhiteSpace(botInstanceName))
            {
                return;
            }

            string path = BuildPath(botInstanceName);
            lock (FileSync)
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
        }

        private static string FormatLine(StructureBreakPaperPosition paper, decimal peakPnlPct)
        {
            StructureBreakSignalRecord signal = paper.EntrySignal ?? new StructureBreakSignalRecord();
            return string.Join("|", new[]
            {
                paper.UniqueComment,
                paper.Symbol,
                paper.ExchangeId,
                paper.Direction == StructureBreakDirection.Short ? "Short" : "Long",
                paper.State.ToString(),
                Dec(paper.LimitPx),
                Dec(paper.EntryPrice),
                Dec(paper.Volume),
                Dec(paper.InitialVolume),
                Dec(paper.StopPx),
                Dec(paper.Tp1Px),
                Dec(paper.Tp2Px),
                Dec(paper.BeStopPx),
                paper.Tp1Done ? "1" : "0",
                FormatIso(paper.ArmedAtUtc),
                FormatIso(paper.EntryUtc),
                FormatIso(paper.ValidUntilUtc),
                Dec(paper.ScoreAtEntry),
                Dec(signal.Poc),
                Dec(signal.Vah),
                Dec(signal.Val),
                Dec(signal.MssLevel),
                Dec(signal.OiAtExtreme),
                Dec(signal.Funding),
                Dec(signal.LsAccounts),
                Dec(signal.ExtremePx),
                FormatIso(signal.CreatedAt),
                FormatIso(signal.ValidUntilUtc),
                Dec(peakPnlPct)
            });
        }

        private static bool TryParseLine(string line, out StructureBreakPaperPosition paper, out decimal peakPnlPct)
        {
            paper = null;
            peakPnlPct = 0m;
            if (string.IsNullOrWhiteSpace(line))
            {
                return false;
            }

            string[] parts = line.Split('|');
            if (parts.Length < 29)
            {
                return false;
            }

            DateTime? armedUtc = ParseDateTime(parts[14]);
            DateTime? entryUtc = ParseDateTime(parts[15]);
            DateTime? validUntil = ParseDateTime(parts[16]);
            DateTime? createdAt = ParseDateTime(parts[26]);
            if (!armedUtc.HasValue)
            {
                return false;
            }

            var signal = new StructureBreakSignalRecord
            {
                Symbol = parts[1],
                ExchangeId = parts[2],
                Direction = parts[3],
                Poc = ParseDecimal(parts[18]),
                Vah = ParseDecimal(parts[19]),
                Val = ParseDecimal(parts[20]),
                MssLevel = ParseDecimal(parts[21]),
                OiAtExtreme = ParseDecimal(parts[22]),
                Funding = ParseDecimal(parts[23]),
                LsAccounts = ParseDecimal(parts[24]),
                ExtremePx = ParseDecimal(parts[25]),
                CreatedAt = createdAt ?? armedUtc.Value,
                ValidUntilUtc = ParseDateTime(parts[27]) ?? validUntil ?? DateTime.MinValue,
                StopPx = ParseDecimal(parts[9]),
                Tp1Px = ParseDecimal(parts[10]),
                Tp2Px = ParseDecimal(parts[11]),
                Score = ParseDecimal(parts[17])
            };

            Enum.TryParse(parts[4], true, out StructureBreakState state);
            paper = new StructureBreakPaperPosition
            {
                UniqueComment = parts[0],
                Symbol = parts[1],
                ExchangeId = parts[2],
                Direction = StructureBreakDirectionLogic.Parse(parts[3]),
                State = state == StructureBreakState.None ? StructureBreakState.Working : state,
                LimitPx = ParseDecimal(parts[5]),
                EntryPrice = ParseDecimal(parts[6]),
                Volume = ParseDecimal(parts[7]),
                InitialVolume = ParseDecimal(parts[8]),
                StopPx = ParseDecimal(parts[9]),
                Tp1Px = ParseDecimal(parts[10]),
                Tp2Px = ParseDecimal(parts[11]),
                BeStopPx = ParseDecimal(parts[12]),
                Tp1Done = parts[13] == "1",
                ArmedAtUtc = armedUtc.Value,
                EntryUtc = entryUtc ?? DateTime.MinValue,
                ValidUntilUtc = validUntil ?? DateTime.MinValue,
                EntrySignal = signal,
                ScoreAtEntry = signal.Score
            };
            peakPnlPct = ParseDecimal(parts[28]);
            return !string.IsNullOrWhiteSpace(paper.Symbol) && paper.LimitPx > 0m;
        }

        private static string SanitizeBotName(string botInstanceName)
        {
            if (string.IsNullOrWhiteSpace(botInstanceName))
            {
                return "bot";
            }

            char[] invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(botInstanceName.Length);
            foreach (char c in botInstanceName)
            {
                sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
            }

            return sb.ToString();
        }

        private static decimal ParseDecimal(string value)
        {
            return decimal.TryParse(value, NumberStyles.Any, CultureInfo.InvariantCulture, out decimal result)
                ? result
                : 0m;
        }

        private static DateTime? ParseDateTime(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }

            if (DateTimeOffset.TryParse(
                    value,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal,
                    out DateTimeOffset dto))
            {
                return dto.UtcDateTime;
            }

            return null;
        }

        private static string FormatIso(DateTime dt) =>
            dt.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

        private static string Dec(decimal value) =>
            value.ToString(CultureInfo.InvariantCulture);
    }
}
