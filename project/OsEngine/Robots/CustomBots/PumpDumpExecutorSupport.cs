/*
 * Pump/Dump Leading Executor — paper positions, exit/entry validation, persist store.
 * CSV schema shared with scanner via PumpDumpSignalRecord / PumpDumpSignalCsvParser.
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
    public enum PumpDumpTradeDirection
    {
        None = 0,
        Long = 1,
        Short = 2
    }

    public sealed class PumpDumpPaperPosition
    {
        public string UniqueComment { get; set; } = string.Empty;
        public string Symbol { get; set; } = string.Empty;
        public string ExchangeId { get; set; } = string.Empty;
        public PumpDumpTradeDirection Direction { get; set; }
        public decimal EntryPrice { get; set; }
        public decimal Volume { get; set; }
        public DateTime EntryUtc { get; set; }
        public PumpDumpSignalRecord EntrySignal { get; set; }
        public decimal CompositeScoreAtEntry { get; set; }
        public string BiasAtEntry { get; set; } = string.Empty;
        public string PatternAtEntry { get; set; } = string.Empty;
    }

    public sealed class PumpDumpOpenSlot
    {
        public string UniqueComment { get; set; } = string.Empty;
        public PumpDumpSignalRecord Signal { get; set; }
        public PumpDumpPaperPosition Paper { get; set; }
        public int ExchangeIndex { get; set; }
        public decimal PeakPnlPct { get; set; }
        public DateTime EntryUtc { get; set; }
        /// <summary>UTC начала TradFi halt (пустой стакан/offline). MinValue = нет halt.</summary>
        public DateTime TradFiHaltSinceUtc { get; set; }

        public static string BuildPositionKey(string symbol, string exchangeId) =>
            $"{symbol?.Trim()}@{exchangeId?.Trim().ToLowerInvariant()}";

        public string PositionKey => BuildPositionKey(Signal?.Symbol, Signal?.ExchangeId);
    }

    public static class PumpDumpUniqueComment
    {
        private static int _sequence;

        public static string Build(string symbol, DateTime entryUtc)
        {
            string coin = symbol?
                .Replace("/USDT", string.Empty, StringComparison.OrdinalIgnoreCase)
                .Trim() ?? "COIN";
            int seq = Interlocked.Increment(ref _sequence);
            return $"PD_{coin}_{entryUtc:yyyyMMdd_HHmmssfff}_{seq % 1000:D3}";
        }
    }

    public static class PumpDumpPnlLogic
    {
        public static decimal CalculatePnlPct(
            PumpDumpTradeDirection direction,
            decimal entryPrice,
            decimal markPrice)
        {
            if (entryPrice <= 0m || markPrice <= 0m)
            {
                return 0m;
            }

            return direction == PumpDumpTradeDirection.Long
                ? (markPrice - entryPrice) / entryPrice * 100m
                : (entryPrice - markPrice) / entryPrice * 100m;
        }

        public static decimal CalculatePnlUsdt(
            PumpDumpTradeDirection direction,
            decimal entryPrice,
            decimal exitPrice,
            decimal volume)
        {
            if (entryPrice <= 0m || exitPrice <= 0m || volume <= 0m)
            {
                return 0m;
            }

            return direction == PumpDumpTradeDirection.Long
                ? (exitPrice - entryPrice) * volume
                : (entryPrice - exitPrice) * volume;
        }
    }

    public sealed class PumpDumpExitOptions
    {
        public decimal StopLossPct { get; set; } = 2m;
        public decimal TakeProfitPct { get; set; } = 4m;
        public int MaxHoldHours { get; set; } = 48;
        public bool OnlyClose { get; set; }
        public bool ExitOnBiasCollapse { get; set; } = true;
        public bool ExitOnWeakMove { get; set; } = true;
        public PumpDumpBias? LiveBias { get; set; }
        public string LiveBiasRaw { get; set; }
        public string PatternAtEntry { get; set; }
        public string LivePattern { get; set; }
    }

    public static class PumpDumpExitLogic
    {
        public static string TryGetExitReason(
            PumpDumpTradeDirection openedDirection,
            decimal pnlPct,
            DateTime entryUtc,
            DateTime nowUtc,
            decimal stopLossPct,
            decimal takeProfitPct,
            int maxHoldHours,
            bool onlyClose,
            PumpDumpSignalRecord entrySignal = null,
            PumpDumpBias? liveBias = null)
        {
            return TryGetExitReason(
                openedDirection,
                pnlPct,
                entryUtc,
                nowUtc,
                new PumpDumpExitOptions
                {
                    StopLossPct = stopLossPct,
                    TakeProfitPct = takeProfitPct,
                    MaxHoldHours = maxHoldHours,
                    OnlyClose = onlyClose,
                    LiveBias = liveBias,
                    PatternAtEntry = entrySignal?.Pattern
                },
                entrySignal);
        }

        public static string TryGetExitReason(
            PumpDumpTradeDirection openedDirection,
            decimal pnlPct,
            DateTime entryUtc,
            DateTime nowUtc,
            PumpDumpExitOptions options,
            PumpDumpSignalRecord entrySignal = null)
        {
            options ??= new PumpDumpExitOptions();

            if (options.OnlyClose)
            {
                return "OnlyClose";
            }

            if (pnlPct <= -options.StopLossPct)
            {
                return $"stop loss {pnlPct:F2}%";
            }

            if (pnlPct >= options.TakeProfitPct)
            {
                return $"take profit {pnlPct:F2}%";
            }

            if ((nowUtc - entryUtc).TotalHours >= options.MaxHoldHours)
            {
                return "max hold";
            }

            string collapse = TryGetBiasCollapseReason(entrySignal, options);
            if (!string.IsNullOrEmpty(collapse))
            {
                return collapse;
            }

            _ = openedDirection;
            return null;
        }

        public static string TryGetBiasCollapseReason(
            PumpDumpSignalRecord entrySignal,
            PumpDumpExitOptions options)
        {
            options ??= new PumpDumpExitOptions();
            if (!options.ExitOnBiasCollapse && !options.ExitOnWeakMove)
            {
                return null;
            }

            PumpDumpBias entryBias = ParseBias(entrySignal?.Bias);
            if (entryBias is PumpDumpBias.None)
            {
                entryBias = DirectionToExpectedBias(entrySignal?.Direction);
            }

            PumpDumpBias liveBias = options.LiveBias
                                    ?? ParseBias(options.LiveBiasRaw);

            if (options.ExitOnWeakMove && liveBias == PumpDumpBias.WeakMove)
            {
                return "bias collapse (WeakMove)";
            }

            if (!options.ExitOnBiasCollapse || entryBias is PumpDumpBias.None || liveBias is PumpDumpBias.None)
            {
                return null;
            }

            if (entryBias == PumpDumpBias.PumpLeading && liveBias == PumpDumpBias.DumpLeading)
            {
                return "bias collapse (opposite DumpLeading)";
            }

            if (entryBias == PumpDumpBias.DumpLeading && liveBias == PumpDumpBias.PumpLeading)
            {
                return "bias collapse (opposite PumpLeading)";
            }

            return null;
        }

        public static PumpDumpBias DirectionToExpectedBias(string direction)
        {
            if (string.Equals(direction, "Short", StringComparison.OrdinalIgnoreCase))
            {
                return PumpDumpBias.DumpLeading;
            }

            if (string.Equals(direction, "Long", StringComparison.OrdinalIgnoreCase))
            {
                return PumpDumpBias.PumpLeading;
            }

            return PumpDumpBias.None;
        }

        public static PumpDumpBias ParseBias(string bias)
        {
            if (string.Equals(bias, nameof(PumpDumpBias.PumpLeading), StringComparison.OrdinalIgnoreCase))
            {
                return PumpDumpBias.PumpLeading;
            }

            if (string.Equals(bias, nameof(PumpDumpBias.DumpLeading), StringComparison.OrdinalIgnoreCase))
            {
                return PumpDumpBias.DumpLeading;
            }

            if (string.Equals(bias, nameof(PumpDumpBias.WeakMove), StringComparison.OrdinalIgnoreCase))
            {
                return PumpDumpBias.WeakMove;
            }

            return PumpDumpBias.None;
        }
    }

    public sealed class PumpDumpConfirmState
    {
        public string SignalKey { get; set; } = string.Empty;
        public int CycleCount { get; set; }
        public DateTime LastSeenUtc { get; set; }
    }

    public static class PumpDumpConfirmLogic
    {
        public static string BuildSignalKey(PumpDumpSignalRecord signal)
        {
            if (signal == null)
            {
                return string.Empty;
            }

            return $"{signal.Symbol}:{signal.ExchangeId}:{signal.Direction}:{signal.Bias}:" +
                   signal.CreatedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        }

        public static int RegisterCycle(PumpDumpConfirmState state, string signalKey, DateTime nowUtc)
        {
            state ??= new PumpDumpConfirmState();
            if (string.IsNullOrEmpty(signalKey))
            {
                Reset(state);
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

        public static void Reset(PumpDumpConfirmState state)
        {
            if (state == null)
            {
                return;
            }

            state.SignalKey = string.Empty;
            state.CycleCount = 0;
            state.LastSeenUtc = DateTime.MinValue;
        }

        public static bool IsReady(PumpDumpConfirmState state, int requiredCycles)
        {
            int need = Math.Max(requiredCycles, 1);
            return state != null && state.CycleCount >= need;
        }
    }

    public static class PumpDumpEntryValidationLogic
    {
        public static bool IsSignalFresh(PumpDumpSignalRecord signal, DateTime nowUtc, int maxAgeMinutes)
        {
            if (signal == null || maxAgeMinutes <= 0)
            {
                return true;
            }

            double ageMinutes = (nowUtc - signal.CreatedAt.ToUniversalTime()).TotalMinutes;
            return ageMinutes <= maxAgeMinutes;
        }

        public static bool MeetsMinComposite(PumpDumpSignalRecord signal, decimal minCompositeScore)
        {
            return signal != null && signal.CompositeScore >= minCompositeScore;
        }

        public static bool IsTradeableBias(PumpDumpSignalRecord signal)
        {
            if (signal == null)
            {
                return false;
            }

            PumpDumpBias bias = PumpDumpExitLogic.ParseBias(signal.Bias);
            if (bias is PumpDumpBias.PumpLeading or PumpDumpBias.DumpLeading)
            {
                return true;
            }

            return string.Equals(signal.Direction, "Long", StringComparison.OrdinalIgnoreCase)
                   || string.Equals(signal.Direction, "Short", StringComparison.OrdinalIgnoreCase);
        }

        public static PumpDumpTradeDirection ParseDirection(string direction)
        {
            if (string.Equals(direction, "Short", StringComparison.OrdinalIgnoreCase))
            {
                return PumpDumpTradeDirection.Short;
            }

            if (string.Equals(direction, "Long", StringComparison.OrdinalIgnoreCase))
            {
                return PumpDumpTradeDirection.Long;
            }

            return PumpDumpTradeDirection.None;
        }

        public static PumpDumpTradeDirection DirectionFromBias(string bias)
        {
            PumpDumpBias parsed = PumpDumpExitLogic.ParseBias(bias);
            return parsed switch
            {
                PumpDumpBias.PumpLeading => PumpDumpTradeDirection.Long,
                PumpDumpBias.DumpLeading => PumpDumpTradeDirection.Short,
                _ => PumpDumpTradeDirection.None
            };
        }

        public static PumpDumpTradeDirection ResolveTradeDirection(PumpDumpSignalRecord signal)
        {
            if (signal == null)
            {
                return PumpDumpTradeDirection.None;
            }

            PumpDumpTradeDirection fromDirection = ParseDirection(signal.Direction);
            if (fromDirection != PumpDumpTradeDirection.None)
            {
                return fromDirection;
            }

            return DirectionFromBias(signal.Bias);
        }
    }

    public static class PumpDumpReentryGuard
    {
        public static string BuildReentryKey(string symbol, string exchangeId) =>
            PumpDumpOpenSlot.BuildPositionKey(symbol, exchangeId);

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

    public sealed class PumpDumpVolumeRequest
    {
        public string VolumeType { get; set; } = "Deposit percent";
        public decimal VolumeValue { get; set; }
        public decimal PriceBestAsk { get; set; }
        public decimal PriceBestBid { get; set; }
        public decimal VolumeStep { get; set; }
        public int DecimalsVolume { get; set; }
        public decimal Lot { get; set; } = 1m;
        public decimal PortfolioValue { get; set; }
        public bool PaperFallback { get; set; }
    }

    public static class PumpDumpVolumeLogic
    {
        /// <summary>Thin wrapper around SmartMoneyVolumeLogic ideas (Contracts / Contract currency / Deposit %).</summary>
        public static decimal ResolveVolume(PumpDumpVolumeRequest request)
        {
            request ??= new PumpDumpVolumeRequest();
            return SmartMoneyVolumeLogic.ResolveVolume(new SmartMoneyVolumeRequest
            {
                VolumeType = request.VolumeType,
                VolumeValue = request.VolumeValue,
                PriceBestAsk = request.PriceBestAsk,
                PriceBestBid = request.PriceBestBid,
                VolumeStep = request.VolumeStep,
                DecimalsVolume = request.DecimalsVolume,
                Lot = request.Lot,
                PortfolioValue = request.PortfolioValue,
                PaperFallback = request.PaperFallback
            });
        }
    }

    public static class PumpDumpOpenPositionStore
    {
        private static readonly object FileSync = new object();
        public const string DefaultDirectory = @"Engine\Log\TradeHistory";

        public static string BuildPath(string botInstanceName)
        {
            string safe = SanitizeBotName(botInstanceName);
            return Path.Combine(DefaultDirectory, $"pump_dump_open_{safe}.txt");
        }

        public static bool TrySave(PumpDumpPaperPosition paper, decimal peakPnlPct, string botInstanceName)
        {
            if (paper == null || string.IsNullOrWhiteSpace(paper.UniqueComment) || string.IsNullOrWhiteSpace(botInstanceName))
            {
                return false;
            }

            var papers = new List<PumpDumpPaperPosition>();
            var peaks = new List<decimal>();
            if (TryLoadAll(botInstanceName, out List<PumpDumpPaperPosition> existing, out List<decimal> existingPeaks))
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
            out List<PumpDumpPaperPosition> papers,
            out List<decimal> peakPnlValues)
        {
            papers = new List<PumpDumpPaperPosition>();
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

                if (TryParseLine(line, out PumpDumpPaperPosition paper, out decimal peakPnl))
                {
                    papers.Add(paper);
                    peakPnlValues.Add(peakPnl);
                }
            }

            return papers.Count > 0;
        }

        public static bool TrySaveAll(
            IReadOnlyList<PumpDumpPaperPosition> papers,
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
                PumpDumpPaperPosition paper = papers[i];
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

            if (!TryLoadAll(botInstanceName, out List<PumpDumpPaperPosition> papers, out List<decimal> peaks))
            {
                return;
            }

            var keepPapers = new List<PumpDumpPaperPosition>();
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

        public static bool Exists(string botInstanceName) =>
            !string.IsNullOrWhiteSpace(botInstanceName) && File.Exists(BuildPath(botInstanceName));

        private static string FormatLine(PumpDumpPaperPosition paper, decimal peakPnlPct)
        {
            PumpDumpSignalRecord signal = paper.EntrySignal ?? new PumpDumpSignalRecord();
            return string.Join("|", new[]
            {
                paper.UniqueComment,
                paper.Symbol,
                paper.ExchangeId,
                paper.Direction == PumpDumpTradeDirection.Short ? "Short" : "Long",
                paper.EntryPrice.ToString(CultureInfo.InvariantCulture),
                paper.Volume.ToString(CultureInfo.InvariantCulture),
                FormatIso(paper.EntryUtc),
                paper.CompositeScoreAtEntry.ToString(CultureInfo.InvariantCulture),
                paper.BiasAtEntry ?? string.Empty,
                paper.PatternAtEntry ?? string.Empty,
                signal.DivScore.ToString(CultureInfo.InvariantCulture),
                signal.FundingRate.ToString(CultureInfo.InvariantCulture),
                signal.OiChange24hPct.ToString(CultureInfo.InvariantCulture),
                signal.LsRatioAccounts.ToString(CultureInfo.InvariantCulture),
                signal.LsRatioTop.ToString(CultureInfo.InvariantCulture),
                signal.CompositeScore.ToString(CultureInfo.InvariantCulture),
                signal.MarkPrice.ToString(CultureInfo.InvariantCulture),
                signal.VolumeSpikeRatio.ToString(CultureInfo.InvariantCulture),
                signal.PriceChangePct.ToString(CultureInfo.InvariantCulture),
                FormatIso(signal.CreatedAt),
                FormatIso(signal.ValidUntilUtc),
                peakPnlPct.ToString(CultureInfo.InvariantCulture)
            });
        }

        private static bool TryParseLine(string line, out PumpDumpPaperPosition paper, out decimal peakPnlPct)
        {
            paper = null;
            peakPnlPct = 0m;
            if (string.IsNullOrWhiteSpace(line))
            {
                return false;
            }

            string[] parts = line.Split('|');
            if (parts.Length < 22)
            {
                return false;
            }

            DateTime? entryUtc = ParseDateTime(parts[6]);
            DateTime? createdAt = ParseDateTime(parts[19]);
            DateTime? validUntil = ParseDateTime(parts[20]);
            if (!entryUtc.HasValue)
            {
                return false;
            }

            var signal = new PumpDumpSignalRecord
            {
                Symbol = parts[1],
                ExchangeId = parts[2],
                Bias = parts[8],
                Direction = parts[3],
                Pattern = parts[9],
                DivScore = ParseDecimal(parts[10]),
                FundingRate = ParseDecimal(parts[11]),
                OiChange24hPct = ParseDecimal(parts[12]),
                LsRatioAccounts = ParseDecimal(parts[13]),
                LsRatioTop = ParseDecimal(parts[14]),
                CompositeScore = ParseDecimal(parts[15]),
                MarkPrice = ParseDecimal(parts[16]),
                VolumeSpikeRatio = ParseDecimal(parts[17]),
                PriceChangePct = ParseDecimal(parts[18]),
                CreatedAt = createdAt ?? entryUtc.Value,
                ValidUntilUtc = validUntil ?? entryUtc.Value.AddHours(1)
            };

            paper = new PumpDumpPaperPosition
            {
                UniqueComment = parts[0],
                Symbol = parts[1],
                ExchangeId = parts[2],
                Direction = string.Equals(parts[3], "Short", StringComparison.OrdinalIgnoreCase)
                    ? PumpDumpTradeDirection.Short
                    : PumpDumpTradeDirection.Long,
                EntryPrice = ParseDecimal(parts[4]),
                Volume = ParseDecimal(parts[5]),
                EntryUtc = entryUtc.Value,
                EntrySignal = signal,
                CompositeScoreAtEntry = ParseDecimal(parts[7]),
                BiasAtEntry = parts[8],
                PatternAtEntry = parts[9]
            };
            peakPnlPct = ParseDecimal(parts[21]);
            return paper.EntryPrice > 0m && !string.IsNullOrWhiteSpace(paper.Symbol);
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
    }
}
