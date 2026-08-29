/**
 * Smart Money Divergence — чистая логика, CSV и скоринг.
 */
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OsEngine.Robots.Arbitrage.FundingSignals;

namespace OsEngine.Robots.Arbitrage
{
    public static class SmartMoneyDivergenceVersion
    {
        public const string ScannerVersion = "1.4.8";
        public const string ExecutorVersion = "1.9.7";
        public const string ScannerBotName = "SmartMoneyDivergenceScannerBot";
        public const string ExecutorBotName = "SmartMoneyDivergenceExecutorBot";
    }

    /// <summary>
    /// Wall-clock слоты скана: разносит deep-L/S окна SM/PD внутри одного OsEngine-процесса.
    /// interval=15, offset=0 → :00/:15/:30/:45; offset=7 → :07/:22/:37/:52.
    /// </summary>
    public static class ScannerScheduleLogic
    {
        public const int DefaultSmartMoneyPhaseOffsetMin = 0;
        public const int DefaultPumpDumpPhaseOffsetMin = 7;
        /// <summary>Разнос от PD Scanner (+7) и SM (+0): :12/:27/:42/:57 — не +1 мин к PD deep.</summary>
        public const int DefaultPumpDumpSnapshotPhaseOffsetMin = 12;
        /// <summary>Разнос от SM (:00) / PD (:07) / Snapshot (:12): :04/:19/:34/:49.</summary>
        public const int DefaultStructureBreakPhaseOffsetMin = 4;

        public static int NormalizePhaseOffset(int phaseOffsetMin, int intervalMin)
        {
            int interval = Math.Max(1, intervalMin);
            int offset = phaseOffsetMin % interval;
            return offset < 0 ? offset + interval : offset;
        }

        public static bool IsScanSlotDue(
            DateTime nowUtc,
            DateTime lastScanUtc,
            int intervalMin,
            int phaseOffsetMin)
        {
            int interval = Math.Max(1, intervalMin);
            int offset = NormalizePhaseOffset(phaseOffsetMin, interval);
            DateTime now = nowUtc.Kind == DateTimeKind.Utc ? nowUtc : nowUtc.ToUniversalTime();

            if (lastScanUtc.Year > 1970)
            {
                DateTime last = lastScanUtc.Kind == DateTimeKind.Utc
                    ? lastScanUtc
                    : lastScanUtc.ToUniversalTime();

                // Не чаще одного раза за интервал (защита от дребезга poll).
                if ((now - last).TotalMinutes + 1e-6 < interval)
                {
                    return false;
                }

                // Уже стреляли в эту UTC-минуту.
                if (last.Year == now.Year
                    && last.Month == now.Month
                    && last.Day == now.Day
                    && last.Hour == now.Hour
                    && last.Minute == now.Minute)
                {
                    return false;
                }
            }

            int minuteOfDay = now.Hour * 60 + now.Minute;
            int delta = minuteOfDay - offset;
            return delta >= 0 && delta % interval == 0;
        }

        public static string FormatSlotHint(int intervalMin, int phaseOffsetMin)
        {
            int interval = Math.Max(1, intervalMin);
            int offset = NormalizePhaseOffset(phaseOffsetMin, interval);
            var parts = new List<string>(4);
            for (int m = offset; m < 60 && parts.Count < 4; m += interval)
            {
                parts.Add($":{m:D2}");
            }

            return parts.Count == 0
                ? $":{offset:D2} / {interval}m"
                : string.Join("/", parts) + $" (every {interval}m)";
        }
    }

    public enum SmartMoneyDirection
    {
        None = 0,
        Long = 1,
        Short = 2
    }

    public sealed class SmartMoneySignalRecord
    {
        public string Symbol { get; set; } = string.Empty;
        public string ExchangeId { get; set; } = string.Empty;
        public string Direction { get; set; } = string.Empty;
        public decimal DivScore { get; set; }
        public decimal LsRatioAccounts { get; set; }
        public decimal LsRatioTop { get; set; }
        public decimal FundingRate { get; set; }
        public decimal OiChange24hPct { get; set; }
        public decimal CompositeScore { get; set; }
        public decimal MarkPrice { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public DateTime ValidUntilUtc { get; set; }
    }

    public sealed class SmartMoneyPaperPosition
    {
        public string UniqueComment { get; set; } = string.Empty;
        public string Symbol { get; set; } = string.Empty;
        public string ExchangeId { get; set; } = string.Empty;
        public SmartMoneyDirection Direction { get; set; }
        public decimal EntryPrice { get; set; }
        public decimal Volume { get; set; }
        /// <summary>Объём на открытии (для расчёта TP1 %). 0 = брать Volume.</summary>
        public decimal InitialVolume { get; set; }
        public bool Tp1Done { get; set; }
        public DateTime EntryUtc { get; set; }
        public SmartMoneySignalRecord EntrySignal { get; set; }
        public decimal CompositeScoreAtEntry { get; set; }
        public decimal DivScoreAtEntry { get; set; }
        /// <summary>Замороженный vol-base стопа (%). 0 = ещё не armed.</summary>
        public decimal VolBaseStopPct { get; set; }
        /// <summary>R для TP1/trail (%). 0 = брать UI-пороги.</summary>
        public decimal TpRPct { get; set; }
        /// <summary>UTC старта chop-часов (тезис перестал быть Stale). Default = часы не запущены.</summary>
        public DateTime ChopClockUtc { get; set; }
        /// <summary>true = live-нога на бирже (не paper). Restore идёт из журнала, не OpenPaper.</summary>
        public bool IsLive { get; set; }
    }

    public static class SmartMoneyUniqueComment
    {
        private static int _sequence;

        public static string Build(string symbol, DateTime entryUtc)
        {
            string coin = symbol?
                .Replace("/USDT", string.Empty, StringComparison.OrdinalIgnoreCase)
                .Trim() ?? "COIN";
            int seq = System.Threading.Interlocked.Increment(ref _sequence);
            return $"SM_{coin}_{entryUtc:yyyyMMdd_HHmmssfff}_{seq % 1000:D3}";
        }
    }

    public static class SmartMoneyPnlLogic
    {
        public static decimal CalculatePnlPct(SmartMoneyDirection direction, decimal entryPrice, decimal markPrice)
        {
            if (entryPrice <= 0m || markPrice <= 0m)
            {
                return 0m;
            }

            return direction == SmartMoneyDirection.Long
                ? (markPrice - entryPrice) / entryPrice * 100m
                : (entryPrice - markPrice) / entryPrice * 100m;
        }

        public static decimal CalculatePnlUsdt(
            SmartMoneyDirection direction,
            decimal entryPrice,
            decimal exitPrice,
            decimal volume)
        {
            if (entryPrice <= 0m || exitPrice <= 0m || volume <= 0m)
            {
                return 0m;
            }

            return direction == SmartMoneyDirection.Long
                ? (exitPrice - entryPrice) * volume
                : (entryPrice - exitPrice) * volume;
        }
    }

    public static class SmartMoneyExitLogic
    {
        public static string TryGetExitReason(
            SmartMoneyDirection openedDirection,
            decimal pnlPct,
            DateTime entryUtc,
            DateTime nowUtc,
            decimal stopLossPct,
            decimal takeProfitPct,
            int maxHoldHours,
            bool onlyClose,
            SmartMoneySignalRecord entrySignal = null)
        {
            return TryGetExitReason(
                openedDirection,
                pnlPct,
                entryUtc,
                nowUtc,
                new SmartMoneyExitOptions
                {
                    StopLossPct = stopLossPct,
                    TakeProfitPct = takeProfitPct,
                    MaxHoldHours = maxHoldHours,
                    OnlyClose = onlyClose
                },
                entrySignal);
        }

        public static string TryGetExitReason(
            SmartMoneyDirection openedDirection,
            decimal pnlPct,
            DateTime entryUtc,
            DateTime nowUtc,
            SmartMoneyExitOptions options,
            SmartMoneySignalRecord entrySignal = null)
        {
            SmartMoneyExitDecision decision = Evaluate(
                openedDirection,
                pnlPct,
                entryUtc,
                nowUtc,
                options,
                entrySignal);
            return decision?.Reason;
        }

        public static SmartMoneyExitDecision Evaluate(
            SmartMoneyDirection openedDirection,
            decimal pnlPct,
            DateTime entryUtc,
            DateTime nowUtc,
            SmartMoneyExitOptions options,
            SmartMoneySignalRecord entrySignal = null)
        {
            options ??= new SmartMoneyExitOptions();

            if (options.OnlyClose)
            {
                return SmartMoneyExitDecision.Full("OnlyClose");
            }

            // Live SM invalidation (collapse / composite floor) — до ценового SL,
            // чтобы шум 2% не закрывал живой тезис раньше L/S.
            if (options.SmExitEnabled && options.LiveSmMetricsReady)
            {
                string smReason = SmartMoneySmExitLogic.TryGetInvalidationReason(
                    openedDirection,
                    options.LiveLsRatioTop,
                    options.LiveLsRatioAccounts,
                    options.LiveCompositeScore,
                    options.SmExitDivFactor,
                    options.SmExitMinDivScore,
                    options.SmExitMinComposite);
                if (!string.IsNullOrEmpty(smReason))
                {
                    return SmartMoneyExitDecision.Full(smReason);
                }
            }

            if (options.Tp1Done &&
                options.BreakevenFloorPct > 0m &&
                pnlPct <= options.BreakevenFloorPct)
            {
                return SmartMoneyExitDecision.Full($"breakeven buffer {pnlPct:F2}%");
            }

            if (!options.Tp1Done &&
                options.StopLossPct > 0m &&
                pnlPct <= -options.StopLossPct)
            {
                return SmartMoneyExitDecision.Full($"stop loss {pnlPct:F2}%");
            }

            bool tp1Enabled = SmartMoneyStagedExitLogic.IsTp1Enabled(
                options.Tp1VolumePct,
                options.Tp1TriggerPct);

            if (tp1Enabled &&
                !options.Tp1Done &&
                pnlPct >= options.Tp1TriggerPct)
            {
                return SmartMoneyExitDecision.PartialTp1(
                    $"TP1 {options.Tp1VolumePct:F0}% @ +{pnlPct:F2}%",
                    options.Tp1VolumePct);
            }

            decimal trailingPct = tp1Enabled
                ? options.Tp2TrailingPct
                : options.TrailingStopPct;
            bool trailingArmed = !tp1Enabled || options.Tp1Done;

            if (trailingArmed &&
                trailingPct > 0m &&
                options.PeakPnlPct > 0m &&
                SmartMoneyTrailingStopLogic.ShouldTrigger(options.PeakPnlPct, pnlPct, trailingPct))
            {
                string label = tp1Enabled ? "TP2 trailing" : "trailing stop";
                return SmartMoneyExitDecision.Full(
                    $"{label} (peak {options.PeakPnlPct:F2}% → {pnlPct:F2}%)");
            }

            // Полный TP только если staged TP1 выключен (иначе остаток ведёт TP2 trailing).
            if (!tp1Enabled && pnlPct >= options.TakeProfitPct)
            {
                return SmartMoneyExitDecision.Full($"take profit {pnlPct:F2}%");
            }

            if (options.FundingFlipExitEnabled &&
                entrySignal != null &&
                options.LiveFundingRate.HasValue &&
                SmartMoneyFundingFlipLogic.ShouldExitOnFundingFlip(
                    openedDirection,
                    entrySignal.FundingRate,
                    options.LiveFundingRate.Value))
            {
                return SmartMoneyExitDecision.Full("funding flip");
            }

            if (SmartMoneyChopExitLogic.ShouldExit(
                    options.ChopClockUtc,
                    nowUtc,
                    options.ChopMinutes,
                    options.ChopRangePct,
                    options.VolBasePct,
                    options.ChopRangeFrac,
                    options.ThesisState,
                    options.ChopMinRangePct))
            {
                return SmartMoneyExitDecision.Full(
                    SmartMoneyChopExitLogic.FormatReason(
                        options.ChopRangePct,
                        options.VolBasePct,
                        options.ChopRangeFrac,
                        options.ChopMinRangePct));
            }

            if ((nowUtc - entryUtc).TotalHours >= options.MaxHoldHours)
            {
                return SmartMoneyExitDecision.Full("max hold");
            }

            // Stale entry collapse — только если live SM Exit выключен (legacy).
            if (!options.SmExitEnabled &&
                entrySignal != null &&
                SmartMoneyDivergenceLogic.ShouldExitOnDivergenceCollapse(
                    openedDirection,
                    entrySignal.LsRatioTop,
                    entrySignal.LsRatioAccounts))
            {
                return SmartMoneyExitDecision.Full("divergence collapse");
            }

            return null;
        }
    }

    /// <summary>
    /// Live Smart Money invalidation (фаза A): div collapse + composite floor по свежим L/S.
    /// </summary>
    public static class SmartMoneySmExitLogic
    {
        public static string TryGetInvalidationReason(
            SmartMoneyDirection openedDirection,
            decimal liveLsTop,
            decimal liveLsAccounts,
            decimal liveComposite,
            decimal exitDivFactor = 0.5m,
            decimal minDivScoreEntry = 0.18m,
            decimal minCompositeExit = 0.30m)
        {
            if (liveLsTop <= 0m || liveLsAccounts <= 0m)
            {
                return null;
            }

            if (SmartMoneyDivergenceLogic.ShouldExitOnDivergenceCollapse(
                    openedDirection,
                    liveLsTop,
                    liveLsAccounts,
                    exitDivFactor,
                    minDivScoreEntry))
            {
                decimal div = SmartMoneyDivergenceLogic.CalculateDivScore(liveLsTop, liveLsAccounts);
                return $"SM exit: divergence collapse (div={div:F3}, lsTop={liveLsTop:F3})";
            }

            if (minCompositeExit > 0m && liveComposite < minCompositeExit)
            {
                return $"SM exit: composite {liveComposite:F2} < {minCompositeExit:F2}";
            }

            return null;
        }

        public static SmartMoneyLiveExitSnapshot BuildSnapshot(
            SmartMoneyDirection openedDirection,
            decimal lsTop,
            decimal lsAccounts,
            decimal fundingRate,
            decimal oiChange24hPct,
            SmartMoneyDivergenceConfig config = null)
        {
            config ??= new SmartMoneyDivergenceConfig();
            if (lsTop <= 0m || lsAccounts <= 0m)
            {
                return new SmartMoneyLiveExitSnapshot { Ready = false };
            }

            decimal div = SmartMoneyDivergenceLogic.CalculateDivScore(lsTop, lsAccounts);
            decimal composite = SmartMoneyDivergenceLogic.CalculateCompositeScore(
                openedDirection,
                div,
                fundingRate,
                oiChange24hPct,
                config);

            return new SmartMoneyLiveExitSnapshot
            {
                Ready = true,
                LsRatioTop = lsTop,
                LsRatioAccounts = lsAccounts,
                DivScore = div,
                CompositeScore = composite,
                FundingRate = fundingRate,
                OiChange24hPct = oiChange24hPct
            };
        }
    }

    public sealed class SmartMoneyLiveExitSnapshot
    {
        public bool Ready { get; set; }
        public decimal LsRatioTop { get; set; }
        public decimal LsRatioAccounts { get; set; }
        public decimal DivScore { get; set; }
        public decimal CompositeScore { get; set; }
        public decimal FundingRate { get; set; }
        public decimal OiChange24hPct { get; set; }
    }

    public enum SmartMoneyExitKind
    {
        None = 0,
        PartialTp1 = 1,
        Full = 2
    }

    public sealed class SmartMoneyExitDecision
    {
        public SmartMoneyExitKind Kind { get; set; }
        public string Reason { get; set; }
        /// <summary>Доля позиции 0–100 для TP1.</summary>
        public decimal Tp1VolumePct { get; set; }

        public static SmartMoneyExitDecision Full(string reason) =>
            new SmartMoneyExitDecision { Kind = SmartMoneyExitKind.Full, Reason = reason };

        public static SmartMoneyExitDecision PartialTp1(string reason, decimal tp1VolumePct) =>
            new SmartMoneyExitDecision
            {
                Kind = SmartMoneyExitKind.PartialTp1,
                Reason = reason,
                Tp1VolumePct = tp1VolumePct
            };
    }

    public sealed class SmartMoneyExitOptions
    {
        public decimal StopLossPct { get; set; }
        public decimal TakeProfitPct { get; set; }
        public int MaxHoldHours { get; set; }
        public bool OnlyClose { get; set; }
        public decimal TrailingStopPct { get; set; }
        public bool FundingFlipExitEnabled { get; set; }
        public decimal PeakPnlPct { get; set; }
        public decimal? LiveFundingRate { get; set; }
        public decimal Tp1VolumePct { get; set; }
        public decimal Tp1TriggerPct { get; set; }
        public decimal Tp2TrailingPct { get; set; }
        public bool Tp1Done { get; set; }
        public bool SmExitEnabled { get; set; }
        public bool LiveSmMetricsReady { get; set; }
        public decimal LiveLsRatioTop { get; set; }
        public decimal LiveLsRatioAccounts { get; set; }
        public decimal LiveCompositeScore { get; set; }
        public decimal SmExitDivFactor { get; set; } = 0.5m;
        public decimal SmExitMinDivScore { get; set; } = 0.18m;
        public decimal SmExitMinComposite { get; set; } = 0.30m;
        /// <summary>После TP1: выход если PnL% ≤ floor (fee+buffer). 0 = выкл.</summary>
        public decimal BreakevenFloorPct { get; set; }
        public int ChopMinutes { get; set; }
        public decimal ChopRangeFrac { get; set; } = 0.25m;
        /// <summary>Пол порога range % (max с 0.25R). 0 = только доля R.</summary>
        public decimal ChopMinRangePct { get; set; } = 0.50m;
        /// <summary>UTC старта chop-часов. Default = не armed (Stale).</summary>
        public DateTime ChopClockUtc { get; set; }
        /// <summary>Realized range % за окно. 0 = нет данных, chop не срабатывает.</summary>
        public decimal ChopRangePct { get; set; }
        public decimal VolBasePct { get; set; }
        public SmartMoneyThesisState ThesisState { get; set; }
    }

    public static class SmartMoneyStagedExitLogic
    {
        public static bool IsTp1Enabled(decimal tp1VolumePct, decimal tp1TriggerPct) =>
            tp1VolumePct > 0m && tp1VolumePct < 100m && tp1TriggerPct > 0m;

        public static decimal ResolveTp1CloseVolume(
            decimal openVolume,
            decimal initialVolume,
            decimal tp1VolumePct,
            decimal volumeStep,
            int decimalsVolume)
        {
            if (openVolume <= 0m || tp1VolumePct <= 0m)
            {
                return 0m;
            }

            decimal basis = initialVolume > 0m ? initialVolume : openVolume;
            decimal raw = basis * (tp1VolumePct / 100m);
            decimal closed = SmartMoneyVolumeLogic.NormalizeStep(raw, volumeStep, decimalsVolume);
            if (closed <= 0m)
            {
                return 0m;
            }

            if (closed >= openVolume)
            {
                // Оставляем минимальный шаг остатка, если возможно.
                decimal step = volumeStep > 0m ? volumeStep : closed;
                decimal leave = SmartMoneyVolumeLogic.NormalizeStep(step, volumeStep, decimalsVolume);
                decimal candidate = openVolume - leave;
                return candidate > 0m ? candidate : openVolume;
            }

            return closed;
        }
    }

    public static class SmartMoneyTrailingStopLogic
    {
        public static decimal UpdatePeakPnl(decimal currentPeak, decimal pnlPct)
        {
            return pnlPct > currentPeak ? pnlPct : currentPeak;
        }

        public static bool ShouldTrigger(decimal peakPnlPct, decimal currentPnlPct, decimal trailingStopPct)
        {
            if (trailingStopPct <= 0m || peakPnlPct <= 0m)
            {
                return false;
            }

            return peakPnlPct - currentPnlPct >= trailingStopPct;
        }
    }

    public static class SmartMoneyBreakevenLogic
    {
        public static decimal ResolveFloorPct(decimal feePct, decimal bufferPct)
        {
            decimal fee = feePct < 0m ? 0m : feePct;
            decimal buffer = bufferPct < 0m ? 0m : bufferPct;
            return fee + buffer;
        }
    }

    public static class SmartMoneyChopExitLogic
    {
        public static DateTime ResolveClockUtc(
            DateTime existingClockUtc,
            SmartMoneyThesisState thesis,
            DateTime nowUtc)
        {
            if (existingClockUtc != default)
            {
                return existingClockUtc;
            }

            if (thesis == SmartMoneyThesisState.Stale)
            {
                return default;
            }

            return nowUtc;
        }

        public static decimal ResolveRangeLimitPct(
            decimal volBasePct,
            decimal chopRangeFrac,
            decimal chopMinRangePct)
        {
            decimal fromR = chopRangeFrac * volBasePct;
            decimal floor = chopMinRangePct < 0m ? 0m : chopMinRangePct;
            return fromR > floor ? fromR : floor;
        }

        public static string FormatReason(
            decimal rangePct,
            decimal volBasePct,
            decimal chopRangeFrac,
            decimal chopMinRangePct)
        {
            decimal fromR = chopRangeFrac * volBasePct;
            decimal limit = ResolveRangeLimitPct(volBasePct, chopRangeFrac, chopMinRangePct);
            if (chopMinRangePct > 0m && limit > fromR)
            {
                return $"chop {rangePct:F2}% < {limit:F2}% (floor; {chopRangeFrac:F2}R={fromR:F2}%)";
            }

            return $"chop {rangePct:F2}% < {limit:F2}% ({chopRangeFrac:F2}R)";
        }

        public static bool ShouldExit(
            DateTime chopClockUtc,
            DateTime nowUtc,
            int chopMinutes,
            decimal rangePct,
            decimal volBasePct,
            decimal chopRangeFrac,
            SmartMoneyThesisState thesis,
            decimal chopMinRangePct = 0m)
        {
            if (chopMinutes <= 0 || rangePct <= 0m || volBasePct <= 0m || chopRangeFrac <= 0m)
            {
                return false;
            }

            if (chopClockUtc == default ||
                thesis == SmartMoneyThesisState.Stale ||
                thesis == SmartMoneyThesisState.Intact)
            {
                return false;
            }

            if ((nowUtc - chopClockUtc).TotalMinutes < chopMinutes)
            {
                return false;
            }

            decimal limit = ResolveRangeLimitPct(volBasePct, chopRangeFrac, chopMinRangePct);
            return rangePct < limit;
        }
    }

    public static class SmartMoneyAtrRegimeLogic
    {
        public static bool TryCalculateAtrAndMedian(
            IReadOnlyList<decimal> highs,
            IReadOnlyList<decimal> lows,
            IReadOnlyList<decimal> closes,
            int period,
            int medianCount,
            out decimal atrPct,
            out decimal medianAtrPct)
        {
            atrPct = 0m;
            medianAtrPct = 0m;
            int p = period < 2 ? 2 : period;
            int medN = medianCount < 3 ? 3 : medianCount;
            if (highs == null || lows == null || closes == null)
            {
                return false;
            }

            int n = Math.Min(highs.Count, Math.Min(lows.Count, closes.Count));
            if (n < p + medN)
            {
                return false;
            }

            var tr = new decimal[n - 1];
            for (int i = 1; i < n; i++)
            {
                decimal hl = highs[i] - lows[i];
                if (hl < 0m)
                {
                    hl = 0m;
                }

                decimal hc = highs[i] - closes[i - 1];
                if (hc < 0m)
                {
                    hc = -hc;
                }

                decimal lc = lows[i] - closes[i - 1];
                if (lc < 0m)
                {
                    lc = -lc;
                }

                decimal x = hl;
                if (hc > x)
                {
                    x = hc;
                }

                if (lc > x)
                {
                    x = lc;
                }

                tr[i - 1] = x;
            }

            var atrs = new List<decimal>(medN);
            for (int end = p - 1; end < tr.Length; end++)
            {
                decimal sum = 0m;
                for (int k = end - p + 1; k <= end; k++)
                {
                    sum += tr[k];
                }

                decimal close = closes[end + 1];
                if (close <= 0m)
                {
                    continue;
                }

                atrs.Add(sum / p / close * 100m);
            }

            if (atrs.Count < medN)
            {
                return false;
            }

            atrPct = atrs[atrs.Count - 1];
            var tail = new List<decimal>(medN);
            for (int i = atrs.Count - medN; i < atrs.Count; i++)
            {
                tail.Add(atrs[i]);
            }

            tail.Sort();
            int mid = medN / 2;
            medianAtrPct = medN % 2 == 1
                ? tail[mid]
                : (tail[mid - 1] + tail[mid]) / 2m;
            return atrPct > 0m && medianAtrPct > 0m;
        }

        public static bool ShouldBlockEntry(
            decimal atrPct,
            decimal medianAtrPct,
            decimal maxRatio,
            out string reason)
        {
            reason = null;
            if (atrPct <= 0m || medianAtrPct <= 0m || maxRatio <= 0m)
            {
                return false;
            }

            decimal ratio = atrPct / medianAtrPct;
            if (ratio <= maxRatio)
            {
                return false;
            }

            reason = $"ATR regime {ratio:F2}× median ({atrPct:F2}% / {medianAtrPct:F2}%)";
            return true;
        }

        public static string FormatFailOpen(int candleCount, int need) =>
            $"ATR fail-open candles={candleCount} need={need}";

        public static string FormatPass(decimal atrPct, decimal medianPct, decimal ratio) =>
            string.Format(
                CultureInfo.InvariantCulture,
                "ATR {0:0.00}× median ({1:0.00}% / {2:0.00}%) pass",
                ratio,
                atrPct,
                medianPct);
    }

    public static class SmartMoneyFundingFlipLogic
    {
        public static bool ShouldExitOnFundingFlip(
            SmartMoneyDirection openedDirection,
            decimal entryFundingRate,
            decimal liveFundingRate)
        {
            if (openedDirection == SmartMoneyDirection.Long &&
                entryFundingRate < 0m &&
                liveFundingRate > 0m)
            {
                return true;
            }

            if (openedDirection == SmartMoneyDirection.Short &&
                entryFundingRate > 0m &&
                liveFundingRate < 0m)
            {
                return true;
            }

            return false;
        }
    }

    public enum SmartMoneyThesisState
    {
        Stale = 0,
        Intact = 1,
        Fading = 2,
        Dead = 3
    }

    public sealed class SmartMoneyDynamicStopConfig
    {
        public int AtrPeriod { get; set; } = 14;
        public decimal AtrMult { get; set; } = 1.5m;
        public decimal VolMinPct { get; set; } = 1.2m;
        public decimal VolMaxPct { get; set; } = 4.5m;
        public decimal HardMinPct { get; set; } = 1.0m;
        public decimal HardMaxPct { get; set; } = 5.0m;
        public decimal OiWidenMax { get; set; } = 0.25m;
        public decimal FadeMult { get; set; } = 0.70m;
        public decimal Tp1RMultiple { get; set; } = 0.6m;
        public decimal Tp2TrailRMultiple { get; set; } = 0.45m;
        public decimal FullTpRMultiple { get; set; } = 1.5m;
        public int MarkWindowMinutes { get; set; } = 20;
        public int MinMarkSamples { get; set; } = 12;
        public int MarkSampleCapacity { get; set; } = 240;
        public decimal EntryMinComposite { get; set; } = 0.70m;
        public decimal ExitMinComposite { get; set; } = 0.40m;
        public decimal ExitDivFactor { get; set; } = 0.5m;
        public decimal MinDivScoreEntry { get; set; } = 0.18m;
    }

    public sealed class SmartMoneyDynamicStopResult
    {
        public decimal StopPct { get; set; }
        public decimal VolBasePct { get; set; }
        public decimal TpRPct { get; set; }
        public decimal Tp1TriggerPct { get; set; }
        public decimal Tp2TrailPct { get; set; }
        public decimal TakeProfitPct { get; set; }
        public SmartMoneyThesisState Thesis { get; set; }
        public bool VolArmed { get; set; }
        public string VolSource { get; set; } = "fallback";
    }

    /// <summary>
    /// Динамический SL: ATR/realized vol × OI × live-тезис. Stateless.
    /// </summary>
    public static class SmartMoneyDynamicStopLogic
    {
        public static SmartMoneyThesisState ClassifyThesis(
            SmartMoneyDirection openedDirection,
            bool smExitEnabled,
            bool liveReady,
            decimal liveLsTop,
            decimal liveLsAccounts,
            decimal liveComposite,
            SmartMoneyDynamicStopConfig config)
        {
            config ??= new SmartMoneyDynamicStopConfig();
            if (!smExitEnabled || !liveReady || liveLsTop <= 0m || liveLsAccounts <= 0m)
            {
                return SmartMoneyThesisState.Stale;
            }

            if (SmartMoneyDivergenceLogic.ShouldExitOnDivergenceCollapse(
                    openedDirection,
                    liveLsTop,
                    liveLsAccounts,
                    config.ExitDivFactor,
                    config.MinDivScoreEntry))
            {
                return SmartMoneyThesisState.Dead;
            }

            if (config.ExitMinComposite > 0m && liveComposite < config.ExitMinComposite)
            {
                return SmartMoneyThesisState.Dead;
            }

            if (liveComposite >= config.EntryMinComposite)
            {
                return SmartMoneyThesisState.Intact;
            }

            return SmartMoneyThesisState.Fading;
        }

        public static bool TryCalculateAtrPct(
            IReadOnlyList<decimal> highs,
            IReadOnlyList<decimal> lows,
            IReadOnlyList<decimal> closes,
            int period,
            out decimal atrPct)
        {
            atrPct = 0m;
            int p = period < 2 ? 2 : period;
            if (highs == null || lows == null || closes == null)
            {
                return false;
            }

            int n = Math.Min(highs.Count, Math.Min(lows.Count, closes.Count));
            if (n < p + 1)
            {
                return false;
            }

            int start = n - (p + 1);
            decimal trSum = 0m;
            for (int i = start + 1; i < n; i++)
            {
                decimal hl = highs[i] - lows[i];
                if (hl < 0m)
                {
                    hl = 0m;
                }

                decimal hc = highs[i] - closes[i - 1];
                if (hc < 0m)
                {
                    hc = -hc;
                }

                decimal lc = lows[i] - closes[i - 1];
                if (lc < 0m)
                {
                    lc = -lc;
                }

                decimal tr = hl;
                if (hc > tr)
                {
                    tr = hc;
                }

                if (lc > tr)
                {
                    tr = lc;
                }

                trSum += tr;
            }

            decimal lastClose = closes[n - 1];
            if (lastClose <= 0m || trSum <= 0m)
            {
                return false;
            }

            atrPct = trSum / p / lastClose * 100m;
            return atrPct > 0m;
        }

        public static decimal ResolveVolBasePct(
            decimal? atrPct,
            decimal? realizedRangePct,
            decimal fallbackStopPct,
            SmartMoneyDynamicStopConfig config,
            out string volSource)
        {
            config ??= new SmartMoneyDynamicStopConfig();
            decimal raw;
            if (atrPct.HasValue && atrPct.Value > 0m)
            {
                raw = atrPct.Value * config.AtrMult;
                volSource = "atr";
            }
            else if (realizedRangePct.HasValue && realizedRangePct.Value > 0m)
            {
                raw = realizedRangePct.Value * config.AtrMult;
                volSource = "realized";
            }
            else
            {
                raw = fallbackStopPct > 0m ? fallbackStopPct : config.VolMinPct;
                volSource = "fallback";
            }

            return Clamp(raw, config.VolMinPct, config.VolMaxPct);
        }

        public static bool IsVolArmed(decimal? atrPct, decimal? realizedRangePct) =>
            (atrPct.HasValue && atrPct.Value > 0m) ||
            (realizedRangePct.HasValue && realizedRangePct.Value > 0m);

        public static decimal RatchetVolBase(decimal frozenVolBasePct, decimal freshVolBasePct, bool armed)
        {
            if (!armed)
            {
                return frozenVolBasePct;
            }

            if (frozenVolBasePct <= 0m)
            {
                return freshVolBasePct;
            }

            return freshVolBasePct > frozenVolBasePct ? freshVolBasePct : frozenVolBasePct;
        }

        public static decimal ApplyThesisMultiplier(
            decimal volBasePct,
            SmartMoneyThesisState thesis,
            decimal? oiChange24hPct,
            SmartMoneyDynamicStopConfig config)
        {
            config ??= new SmartMoneyDynamicStopConfig();
            decimal stop = volBasePct;
            if (thesis == SmartMoneyThesisState.Intact)
            {
                decimal oiAlign = SmartMoneyDivergenceLogic.CalculateOiAlignment(oiChange24hPct);
                stop = volBasePct * (1m + config.OiWidenMax * oiAlign);
            }
            else if (thesis == SmartMoneyThesisState.Fading)
            {
                stop = volBasePct * config.FadeMult;
            }

            return Clamp(stop, config.HardMinPct, config.HardMaxPct);
        }

        public static decimal ScaleFromR(decimal rPct, decimal multiple, decimal fallbackPct)
        {
            if (rPct > 0m && multiple > 0m)
            {
                return rPct * multiple;
            }

            return fallbackPct;
        }

        public static SmartMoneyDynamicStopResult Resolve(
            decimal? atrPct,
            decimal? realizedRangePct,
            decimal fallbackStopPct,
            decimal frozenVolBasePct,
            SmartMoneyThesisState thesis,
            decimal? liveOiChange24hPct,
            bool scaleTpWithStop,
            decimal uiTp1TriggerPct,
            decimal uiTp2TrailPct,
            decimal uiTakeProfitPct,
            SmartMoneyDynamicStopConfig config)
        {
            config ??= new SmartMoneyDynamicStopConfig();
            decimal fresh = ResolveVolBasePct(
                atrPct,
                realizedRangePct,
                fallbackStopPct,
                config,
                out string volSource);
            bool armed = IsVolArmed(atrPct, realizedRangePct);
            decimal volBase = RatchetVolBase(frozenVolBasePct, fresh, armed);
            if (volBase <= 0m)
            {
                volBase = fresh;
            }

            decimal stop = ApplyThesisMultiplier(volBase, thesis, liveOiChange24hPct, config);
            decimal tpR = volBase;

            decimal tp1 = uiTp1TriggerPct;
            decimal tp2 = uiTp2TrailPct;
            decimal fullTp = uiTakeProfitPct;
            if (scaleTpWithStop && tpR > 0m)
            {
                tp1 = ScaleFromR(tpR, config.Tp1RMultiple, uiTp1TriggerPct);
                tp2 = ScaleFromR(tpR, config.Tp2TrailRMultiple, uiTp2TrailPct);
                fullTp = ScaleFromR(tpR, config.FullTpRMultiple, uiTakeProfitPct);
            }

            return new SmartMoneyDynamicStopResult
            {
                StopPct = stop,
                VolBasePct = volBase,
                TpRPct = tpR,
                Tp1TriggerPct = tp1,
                Tp2TrailPct = tp2,
                TakeProfitPct = fullTp,
                Thesis = thesis,
                VolArmed = armed,
                VolSource = volSource
            };
        }

        private static decimal Clamp(decimal value, decimal min, decimal max)
        {
            decimal lo = min;
            decimal hi = max;
            if (hi < lo)
            {
                hi = lo;
            }

            if (value < lo)
            {
                return lo;
            }

            return value > hi ? hi : value;
        }
    }

    public sealed class SmartMoneyMarkSampleRing
    {
        private readonly DateTime[] _utc;
        private readonly decimal[] _mark;
        private int _head;
        private int _count;

        public SmartMoneyMarkSampleRing(int capacity = 240)
        {
            int cap = capacity < 8 ? 8 : capacity;
            _utc = new DateTime[cap];
            _mark = new decimal[cap];
        }

        public int Count => _count;

        public void Record(DateTime utc, decimal mark, TimeSpan window)
        {
            if (mark <= 0m)
            {
                return;
            }

            _utc[_head] = utc;
            _mark[_head] = mark;
            _head = (_head + 1) % _utc.Length;
            if (_count < _utc.Length)
            {
                _count++;
            }

            if (window <= TimeSpan.Zero)
            {
                return;
            }

            DateTime cutoff = utc - window;
            int kept = 0;
            int cap = _utc.Length;
            int start = (_head - _count + cap) % cap;
            for (int i = 0; i < _count; i++)
            {
                int idx = (start + i) % cap;
                if (_utc[idx] >= cutoff)
                {
                    kept++;
                }
            }

            _count = kept;
        }

        public bool TryGetRangePct(
            decimal entryPrice,
            DateTime nowUtc,
            TimeSpan window,
            int minSamples,
            out decimal rangePct)
        {
            rangePct = 0m;
            if (entryPrice <= 0m || _count < minSamples)
            {
                return false;
            }

            DateTime cutoff = nowUtc - window;
            decimal min = 0m;
            decimal max = 0m;
            int used = 0;
            int cap = _utc.Length;
            int start = (_head - _count + cap) % cap;
            for (int i = 0; i < _count; i++)
            {
                int idx = (start + i) % cap;
                if (_utc[idx] < cutoff || _mark[idx] <= 0m)
                {
                    continue;
                }

                if (used == 0)
                {
                    min = _mark[idx];
                    max = _mark[idx];
                }
                else
                {
                    if (_mark[idx] < min)
                    {
                        min = _mark[idx];
                    }

                    if (_mark[idx] > max)
                    {
                        max = _mark[idx];
                    }
                }

                used++;
            }

            if (used < minSamples || max <= min)
            {
                return false;
            }

            rangePct = (max - min) / entryPrice * 100m;
            return rangePct > 0m;
        }
    }

    public static class SmartMoneyLsRatioNormalizer
    {
        /// <summary>
        /// Bybit: account-ratio = accounts, long-short-ratio = positions (buy/sell).
        /// OKX top: position-ratio-contract-top-trader (fallback account top in fetcher).
        /// Bitget: account-long-short → accounts; position-long-short → top (position-weighted proxy).
        /// </summary>
        public static void NormalizeRow(FundingMetricsRow row)
        {
            if (row == null)
            {
                return;
            }

            string exchange = row.ExchangeId?.Trim().ToLowerInvariant() ?? string.Empty;
            if (exchange == "bybit" && row.LsRatioTop > 0m && row.LsRatioAccounts > 0m)
            {
                return;
            }

            if (exchange == "okx" && row.LsRatioTop > 0m)
            {
                return;
            }

            if (exchange == "bitget" && row.LsRatioTop > 0m && row.LsRatioAccounts > 0m)
            {
                return;
            }
        }

        public static decimal ParseBitgetAccountRatio(
            decimal longShortAccountRatio,
            decimal longAccountRatio,
            decimal shortAccountRatio)
        {
            if (longShortAccountRatio > 0m)
            {
                return longShortAccountRatio;
            }

            return shortAccountRatio > 0m ? longAccountRatio / shortAccountRatio : 0m;
        }

        public static decimal ParseBitgetPositionRatio(
            decimal longShortPositionRatio,
            decimal longPositionRatio,
            decimal shortPositionRatio)
        {
            if (longShortPositionRatio > 0m)
            {
                return longShortPositionRatio;
            }

            return shortPositionRatio > 0m ? longPositionRatio / shortPositionRatio : 0m;
        }

        public static decimal ParseBitgetLongShortRatio(
            decimal longShortRatio,
            decimal longRatio,
            decimal shortRatio)
        {
            if (longShortRatio > 0m)
            {
                return longShortRatio;
            }

            return shortRatio > 0m ? longRatio / shortRatio : 0m;
        }
    }

    public sealed class SmartMoneyConfirmState
    {
        public string SignalKey { get; set; } = string.Empty;
        public int CycleCount { get; set; }
        public DateTime LastSeenUtc { get; set; }
    }

    public static class SmartMoneyConfirmLogThrottle
    {
        public const int DefaultIntervalSeconds = 60;

        public static bool ShouldEmit(DateTime lastUtc, DateTime nowUtc, int intervalSeconds)
        {
            if (intervalSeconds <= 0 || lastUtc.Year <= 1970)
            {
                return true;
            }

            return (nowUtc - lastUtc).TotalSeconds >= intervalSeconds;
        }
    }

    public static class SmartMoneyConfirmLogic
    {
        public static string BuildSignalKey(SmartMoneySignalRecord signal)
        {
            if (signal == null)
            {
                return string.Empty;
            }

            return $"{signal.Symbol}:{signal.ExchangeId}:{signal.Direction}:" +
                   signal.CreatedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        }

        public static int RegisterCycle(SmartMoneyConfirmState state, string signalKey, DateTime nowUtc)
        {
            state ??= new SmartMoneyConfirmState();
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

        public static void Reset(SmartMoneyConfirmState state)
        {
            if (state == null)
            {
                return;
            }

            state.SignalKey = string.Empty;
            state.CycleCount = 0;
            state.LastSeenUtc = DateTime.MinValue;
        }

        public static bool IsReady(SmartMoneyConfirmState state, int requiredCycles)
        {
            int need = Math.Max(requiredCycles, 1);
            return state != null && state.CycleCount >= need;
        }
    }

    public static class SmartMoneyPositionCommentLogic
    {
        public const string LegacyPrefix = "SmartMoneyDiv";
        public const string OpeningTimeoutCloseSignal = "SmartMoneyOpeningTimeout";

        public static bool IsOwned(string comment)
        {
            if (string.IsNullOrWhiteSpace(comment))
            {
                return false;
            }

            return comment.StartsWith("SM_", StringComparison.OrdinalIgnoreCase)
                || comment.StartsWith(LegacyPrefix, StringComparison.OrdinalIgnoreCase);
        }
    }

    public static class SmartMoneyOpeningInProgressLogic
    {
        public static readonly TimeSpan OpeningTimeout = TimeSpan.FromSeconds(120);

        public static bool IsInProgress(DateTime openInProgressUtc) =>
            openInProgressUtc != DateTime.MinValue;

        public static bool IsTimedOut(DateTime openInProgressUtc, DateTime nowUtc) =>
            IsInProgress(openInProgressUtc)
            && nowUtc != DateTime.MinValue
            && (nowUtc - openInProgressUtc) >= OpeningTimeout;

        public static DateTime MarkStarted(DateTime nowUtc) => nowUtc;

        public static DateTime Confirm() => DateTime.MinValue;

        public static bool ShouldMonitorOpeningState(string positionStateName) =>
            string.Equals(positionStateName, "Opening", StringComparison.OrdinalIgnoreCase)
            || string.Equals(positionStateName, "OpeningFail", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Штатный выход как PricePNL SubmitCloseOrder: CloseAtLimit (bid/ask ± Close Slippage %) + reprice;
    /// market — только chase-timeout / force.
    /// </summary>
    public static class SmartMoneyExitOrderLogic
    {
        public static readonly TimeSpan DefaultRepriceInterval = TimeSpan.FromSeconds(3);
        public static readonly TimeSpan DefaultChaseTimeout = TimeSpan.FromSeconds(90);

        public static bool ShouldUseMarketClose(
            bool forceClose,
            bool chaseTimedOut,
            bool allowMarketFallback) =>
            forceClose || (allowMarketFallback && chaseTimedOut);

        public static decimal ResolveUrgencySlippagePct(
            decimal baseSlippagePct,
            TimeSpan elapsed,
            TimeSpan chaseTimeout)
        {
            decimal baseSlip = baseSlippagePct < 0m ? 0m : baseSlippagePct;
            if (chaseTimeout <= TimeSpan.Zero || elapsed <= TimeSpan.Zero)
            {
                return baseSlip;
            }

            decimal t = (decimal)elapsed.TotalSeconds / (decimal)chaseTimeout.TotalSeconds;
            if (t < 1m / 3m)
            {
                return baseSlip;
            }

            if (t < 2m / 3m)
            {
                return baseSlip > 0.15m ? baseSlip : 0.15m;
            }

            return baseSlip > 0.30m ? baseSlip : 0.30m;
        }

        public static decimal ResolveCloseSlice(
            decimal requestedVolume,
            decimal topOfBookVolume,
            decimal maxBookFrac,
            decimal volumeStep)
        {
            if (requestedVolume <= 0m)
            {
                return 0m;
            }

            if (topOfBookVolume <= 0m || maxBookFrac <= 0m)
            {
                return requestedVolume;
            }

            decimal cap = topOfBookVolume * maxBookFrac;
            decimal slice = requestedVolume <= cap ? requestedVolume : cap;
            if (volumeStep > 0m && slice > 0m && slice < requestedVolume)
            {
                decimal steps = Math.Floor(slice / volumeStep);
                slice = steps * volumeStep;
                if (slice <= 0m)
                {
                    slice = volumeStep < requestedVolume ? volumeStep : requestedVolume;
                }
            }

            return slice > requestedVolume ? requestedVolume : slice;
        }

        public static decimal ResolveTopOfBookVolume(
            bool isLongPosition,
            IReadOnlyList<(decimal Price, decimal Volume)> bids,
            IReadOnlyList<(decimal Price, decimal Volume)> asks)
        {
            if (isLongPosition)
            {
                return FirstLevelVolume(bids);
            }

            return FirstLevelVolume(asks);
        }

        private static decimal FirstLevelVolume(IReadOnlyList<(decimal Price, decimal Volume)> levels)
        {
            if (levels == null || levels.Count == 0)
            {
                return 0m;
            }

            return levels[0].Volume;
        }

        public static bool IsChaseTimedOut(
            DateTime closingSinceUtc,
            DateTime nowUtc,
            TimeSpan chaseTimeout)
        {
            if (closingSinceUtc == DateTime.MinValue || chaseTimeout <= TimeSpan.Zero)
            {
                return false;
            }

            return (nowUtc - closingSinceUtc) >= chaseTimeout;
        }

        /// <summary>
        /// Long (Buy) закрываем sell у bid×(1−slip); short (Sell) — buy у ask×(1+slip).
        /// </summary>
        public static bool TryCalculateCloseLimitPrice(
            bool isLongPosition,
            decimal bestBid,
            decimal bestAsk,
            decimal closeSlippagePercent,
            decimal priceStep,
            int priceDecimals,
            out decimal limitPrice)
        {
            limitPrice = 0m;
            decimal slip = closeSlippagePercent / 100m;
            if (slip < 0m)
            {
                slip = 0m;
            }

            decimal raw;
            if (isLongPosition)
            {
                if (bestBid <= 0m)
                {
                    return false;
                }

                raw = bestBid * (1m - slip);
            }
            else
            {
                if (bestAsk <= 0m)
                {
                    return false;
                }

                raw = bestAsk * (1m + slip);
            }

            if (raw <= 0m)
            {
                return false;
            }

            limitPrice = RoundClosePrice(raw, priceStep, priceDecimals);
            return limitPrice > 0m;
        }

        public static decimal RoundClosePrice(decimal price, decimal priceStep, int priceDecimals)
        {
            if (priceStep > 0m)
            {
                decimal steps = Math.Floor(price / priceStep);
                price = steps * priceStep;
            }

            if (priceDecimals >= 0)
            {
                price = Math.Round(price, priceDecimals, MidpointRounding.AwayFromZero);
            }

            return price;
        }

        public static bool ShouldRepriceClose(
            bool hasActiveCloseOrder,
            decimal activeOrderPrice,
            decimal newLimitPrice,
            decimal priceStep,
            DateTime lastRepriceUtc,
            DateTime nowUtc,
            TimeSpan repriceInterval)
        {
            if (newLimitPrice <= 0m)
            {
                return false;
            }

            if (!hasActiveCloseOrder)
            {
                return true;
            }

            if (repriceInterval > TimeSpan.Zero
                && lastRepriceUtc != DateTime.MinValue
                && (nowUtc - lastRepriceUtc) < repriceInterval)
            {
                return false;
            }

            decimal minMove = priceStep > 0m ? priceStep : 0m;
            decimal diff = Math.Abs(newLimitPrice - activeOrderPrice);
            return diff >= minMove && diff > 0m;
        }

        public static bool IsActiveCloseOrderState(int orderStateCode) =>
            orderStateCode == 1 // None
            || orderStateCode == 2 // Active
            || orderStateCode == 3 // Pending
            || orderStateCode == 5; // Partial

        public static bool IsCloseInProgress(DateTime closeInProgressUtc) =>
            closeInProgressUtc != DateTime.MinValue;

        public static DateTime MarkCloseStarted(DateTime nowUtc) => nowUtc;

        public static DateTime ClearCloseInProgress() => DateTime.MinValue;

        /// <summary>
        /// OpenVolume&gt;0 — нога жива, даже если журнал уже Done (RAM-kill mid-close 29.08).
        /// Deleted / нулевой объём — закрыта.
        /// </summary>
        public static bool IsLivePositionStillOpen(string positionStateName, decimal openVolume)
        {
            if (openVolume <= 0m)
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(positionStateName))
            {
                return true;
            }

            return !string.Equals(positionStateName, "Deleted", StringComparison.OrdinalIgnoreCase);
        }

        public static string FormatLimitCloseLog(
            string securityName,
            string signalType,
            decimal volume,
            decimal limitPrice,
            bool isReprice) =>
            isReprice
                ? $"♻️ SmartMoney close reprice {securityName}: {signalType} vol={volume:F4} @ {limitPrice}"
                : $"📤 SmartMoney close limit {securityName}: {signalType} vol={volume:F4} @ {limitPrice}";

        public static string FormatMarketFallbackLog(
            string securityName,
            string signalType,
            string reason) =>
            $"⚡ SmartMoney close market fallback {securityName}: {signalType} ({reason})";

        public static string BuildCloseOrderKey(string tabName, int positionNumber) =>
            $"{tabName ?? "?"}|{positionNumber}";
    }

    public static class SmartMoneyLiveRestoreLogic
    {
        public static string BuildSignalSymbol(string securityName, string suffixesToStrip)
        {
            string coin = CoinNameNormalizer.GetBaseCoinName(securityName, suffixesToStrip);
            return string.IsNullOrWhiteSpace(coin) ? string.Empty : $"{coin}/USDT";
        }

        public static SmartMoneyDirection DirectionFromPositionSide(bool isSell) =>
            isSell ? SmartMoneyDirection.Short : SmartMoneyDirection.Long;

        public static string FormatDirectionLabel(SmartMoneyDirection direction) =>
            direction == SmartMoneyDirection.Short ? "Short" : "Long";

        /// <summary>
        /// Open / Closing / ClosingFail с OpenVolume — живая нога (в т.ч. остаток после TP1).
        /// Done с OpenVolume&gt;0 — журнал обогнал биржу (RAM-kill 29.08); всё равно restore.
        /// Opening ведёт opening-monitor.
        /// </summary>
        public static bool IsRestorableLivePosition(string positionStateName, decimal openVolume)
        {
            if (openVolume <= 0m)
            {
                return false;
            }

            if (SmartMoneyOpeningInProgressLogic.ShouldMonitorOpeningState(positionStateName))
            {
                return false;
            }

            return true;
        }

        /// <summary>
        /// Не снимать слот/store, пока журнал или PositionsOnBoard ещё держат объём.
        /// boardKnown=false (reconnect) — не трактовать как 0.
        /// </summary>
        public static bool ShouldBlockClearOpenState(
            decimal journalOpenVolume,
            bool boardKnown,
            decimal boardAbsQty)
        {
            if (journalOpenVolume > 0m)
            {
                return true;
            }

            if (!boardKnown)
            {
                return true;
            }

            return boardAbsQty > 0m;
        }

        public static decimal SumBoardAbsQty(
            string securityName,
            IReadOnlyList<(string SecurityNameCode, decimal ValueCurrent)> boardRows)
        {
            if (boardRows == null || boardRows.Count == 0)
            {
                return 0m;
            }

            decimal abs = 0m;
            string needle = (securityName ?? string.Empty).Trim();
            for (int i = 0; i < boardRows.Count; i++)
            {
                (string code, decimal value) = boardRows[i];
                if (!string.IsNullOrWhiteSpace(needle) &&
                    !string.IsNullOrWhiteSpace(code) &&
                    code.IndexOf(needle, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }

                abs += value >= 0m ? value : -value;
            }

            return abs;
        }

        /// <summary>
        /// Частичный close уже был: SignalTypeClose=Tp1 или MaxVolume &gt; OpenVolume.
        /// Restore должен поставить Tp1Done, иначе TP1 стрельнет по остатку ещё раз.
        /// </summary>
        public static bool IsTp1Remainder(decimal maxVolume, decimal openVolume, string signalTypeClose)
        {
            if (openVolume <= 0m)
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(signalTypeClose) &&
                signalTypeClose.IndexOf("Tp1", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            return maxVolume > 0m && openVolume < maxVolume;
        }

        public static decimal ResolveRestoredInitialVolume(decimal maxVolume, decimal openVolume)
        {
            if (maxVolume > openVolume && maxVolume > 0m)
            {
                return maxVolume;
            }

            return openVolume > 0m ? openVolume : 0m;
        }
    }

    /// <summary>
    /// On-demand добавление монеты из CSV в SecuritiesNames screener (как PricePNL EnsureCoinProvisioned).
    /// </summary>
    public static class SmartMoneyScreenerProvisionLogic
    {
        /// <summary>
        /// Запись в SecuritiesNames: Inactive→нужно IsOn=true; Active→уже включена; Missing→добавить из catalog.
        /// </summary>
        public enum ListedSecurityState
        {
            Missing = 0,
            Active = 1,
            Inactive = 2
        }

        public static bool ScreenerAlreadyHasCoin(
            IEnumerable<string> securitiesNames,
            string coin,
            string exchangeId,
            string symbolExample,
            string suffixes)
        {
            if (securitiesNames == null || string.IsNullOrWhiteSpace(coin))
            {
                return false;
            }

            foreach (string name in securitiesNames)
            {
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                if (ExchangeSymbolTemplate.SecurityMatchesCoin(
                        name,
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

        public static ListedSecurityState GetListedSecurityState(
            IEnumerable<(string Name, bool IsOn)> securitiesNames,
            string coin,
            string exchangeId,
            string symbolExample,
            string suffixes)
        {
            if (securitiesNames == null || string.IsNullOrWhiteSpace(coin))
            {
                return ListedSecurityState.Missing;
            }

            foreach ((string name, bool isOn) in securitiesNames)
            {
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                if (!ExchangeSymbolTemplate.SecurityMatchesCoin(
                        name,
                        coin,
                        exchangeId,
                        symbolExample,
                        suffixes))
                {
                    continue;
                }

                return isOn ? ListedSecurityState.Active : ListedSecurityState.Inactive;
            }

            return ListedSecurityState.Missing;
        }

        /// <summary>
        /// После merge/activate нужен TryReLoadTabs, если вкладки ещё нет.
        /// </summary>
        public static bool NeedsTabReloadAfterListChange(
            int securitiesChanged,
            ListedSecurityState listStateBeforeChange,
            bool tabExists)
        {
            if (tabExists)
            {
                return false;
            }

            return securitiesChanged > 0 || listStateBeforeChange == ListedSecurityState.Active;
        }

        public static (string Name, string NameClass)? TryFindSecurityForCoin(
            IEnumerable<(string Name, string NameClass)> securities,
            string coin,
            string exchangeId,
            string symbolExample,
            string suffixes,
            string secClassFilter)
        {
            if (securities == null || string.IsNullOrWhiteSpace(coin))
            {
                return null;
            }

            foreach ((string name, string nameClass) in securities)
            {
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(secClassFilter) &&
                    !string.Equals(nameClass, secClassFilter, StringComparison.Ordinal))
                {
                    continue;
                }

                if (ExchangeSymbolTemplate.SecurityMatchesCoin(
                        name,
                        coin,
                        exchangeId,
                        symbolExample,
                        suffixes))
                {
                    return (name, nameClass);
                }
            }

            return null;
        }

        public static bool IsCoinListedInCatalog(
            IEnumerable<(string Name, string NameClass)> securities,
            string coin,
            string exchangeId,
            string symbolExample,
            string suffixes,
            string secClassFilter) =>
            TryFindSecurityForCoin(
                securities,
                coin,
                exchangeId,
                symbolExample,
                suffixes,
                secClassFilter).HasValue;

        public static bool ScreenerSupportsExchange(
            string screenerServerName,
            string screenerServerType,
            IEnumerable<string> tabConnectorServerHints,
            string exchangeId)
        {
            string normalized = exchangeId?.Trim().ToLowerInvariant() ?? string.Empty;
            if (string.IsNullOrEmpty(normalized))
            {
                return false;
            }

            string serverName = screenerServerName?.ToLowerInvariant() ?? string.Empty;
            string serverType = screenerServerType?.ToLowerInvariant() ?? string.Empty;
            if (serverName.Contains(normalized) || serverType.Contains(normalized))
            {
                return true;
            }

            if (tabConnectorServerHints == null)
            {
                return false;
            }

            foreach (string hint in tabConnectorServerHints)
            {
                string normalizedHint = hint?.ToLowerInvariant() ?? string.Empty;
                if (normalizedHint.Contains(normalized))
                {
                    return true;
                }
            }

            return false;
        }
    }

    public static class SmartMoneyReentryGuard
    {
        public static string BuildCoinKey(string symbol)
        {
            return FundingSymbolNormalizer.BaseCoinFromSymbol(symbol ?? string.Empty)
                .Trim()
                .ToUpperInvariant();
        }

        public static string BuildReentryKey(string symbol, string exchangeId) =>
            SmartMoneyOpenSlot.BuildPositionKey(symbol, exchangeId);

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

    public static class SmartMoneyOpenEntryGuard
    {
        public static string BuildBaseCoinKey(string symbol, string suffixesToStrip = null)
        {
            return CoinNameNormalizer.GetBaseCoinFromSignalSymbol(symbol, suffixesToStrip ?? "/USDT,USDT")
                .Trim()
                .ToUpperInvariant();
        }

        /// <summary>Блок повторного входа на ту же base coin, если уже есть open leg (любая биржа).</summary>
        public static bool CoinAlreadyHasOpenPosition(
            string symbol,
            IReadOnlyCollection<string> openBaseCoins,
            string suffixesToStrip = null)
        {
            if (openBaseCoins == null || openBaseCoins.Count == 0)
            {
                return false;
            }

            string coin = BuildBaseCoinKey(symbol, suffixesToStrip);
            if (string.IsNullOrEmpty(coin))
            {
                return false;
            }

            return openBaseCoins.Contains(coin, StringComparer.OrdinalIgnoreCase);
        }

        public static HashSet<string> CollectOpenBaseCoins(
            IEnumerable<string> openSymbols,
            string suffixesToStrip = null)
        {
            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (openSymbols == null)
            {
                return result;
            }

            foreach (string symbol in openSymbols)
            {
                string coin = BuildBaseCoinKey(symbol, suffixesToStrip);
                if (!string.IsNullOrEmpty(coin))
                {
                    result.Add(coin);
                }
            }

            return result;
        }
    }

    public sealed class SmartMoneyEntryValidationResult
    {
        public bool IsValid { get; set; }
        public string BlockReason { get; set; } = string.Empty;
        public SmartMoneySignalRecord LiveSignal { get; set; }
    }

    public static class SmartMoneyEntryValidationLogic
    {
        public static bool IsSignalFresh(SmartMoneySignalRecord signal, DateTime nowUtc, int maxAgeMinutes)
        {
            if (signal == null || maxAgeMinutes <= 0)
            {
                return true;
            }

            double ageMinutes = (nowUtc - signal.CreatedAt.ToUniversalTime()).TotalMinutes;
            return ageMinutes <= maxAgeMinutes;
        }

        public static SmartMoneyEntryValidationResult ValidateLiveEntry(
            SmartMoneySignalRecord csvSignal,
            FundingMetricsRow liveRow,
            SmartMoneyDivergenceConfig config,
            decimal minCompositeScore,
            DateTime nowUtc,
            int maxSignalAgeMinutes)
        {
            if (csvSignal == null)
            {
                return Block("csv signal missing");
            }

            if (!IsSignalFresh(csvSignal, nowUtc, maxSignalAgeMinutes))
            {
                double age = (nowUtc - csvSignal.CreatedAt.ToUniversalTime()).TotalMinutes;
                return Block($"signal age {age:F1} min > {maxSignalAgeMinutes} min");
            }

            if (liveRow == null)
            {
                return Block("live metrics missing");
            }

            if (liveRow.LsRatioAccounts <= 0m || liveRow.LsRatioTop <= 0m)
            {
                return Block("live L/S missing");
            }

            config ??= new SmartMoneyDivergenceConfig();
            SmartMoneyDirection csvDirection = ParseDirection(csvSignal.Direction);
            SmartMoneyDirection liveDirection = SmartMoneyDivergenceLogic.DetectDirection(
                liveRow.LsRatioTop,
                liveRow.LsRatioAccounts,
                config);

            if (liveDirection == SmartMoneyDirection.None || liveDirection != csvDirection)
            {
                return Block($"live direction mismatch ({liveDirection} vs {csvDirection})");
            }

            decimal divScore = SmartMoneyDivergenceLogic.CalculateDivScore(liveRow.LsRatioTop, liveRow.LsRatioAccounts);
            decimal composite = SmartMoneyDivergenceLogic.CalculateCompositeScore(
                liveDirection,
                divScore,
                liveRow.FundingRate,
                liveRow.OiChange24hPct,
                config);

            if (composite < minCompositeScore)
            {
                return Block($"live composite {composite:F2} < {minCompositeScore:F2}");
            }

            if (Math.Abs(liveRow.FundingRate) > config.MaxAbsFundingRate)
            {
                return Block($"live |funding| {liveRow.FundingRate:P3} > limit");
            }

            decimal oiUsdt = liveRow.OpenInterest * liveRow.MarkPrice;
            if (oiUsdt > 0m && oiUsdt < config.MinOpenInterestUsdt)
            {
                return Block($"live OI {oiUsdt:F0} < min");
            }

            return new SmartMoneyEntryValidationResult
            {
                IsValid = true,
                LiveSignal = new SmartMoneySignalRecord
                {
                    Symbol = csvSignal.Symbol,
                    ExchangeId = csvSignal.ExchangeId,
                    Direction = csvSignal.Direction,
                    DivScore = divScore,
                    LsRatioAccounts = liveRow.LsRatioAccounts,
                    LsRatioTop = liveRow.LsRatioTop,
                    FundingRate = liveRow.FundingRate,
                    OiChange24hPct = liveRow.OiChange24hPct ?? csvSignal.OiChange24hPct,
                    CompositeScore = composite,
                    MarkPrice = liveRow.MarkPrice > 0m ? liveRow.MarkPrice : csvSignal.MarkPrice,
                    CreatedAt = csvSignal.CreatedAt,
                    ValidUntilUtc = csvSignal.ValidUntilUtc
                }
            };
        }

        private static SmartMoneyEntryValidationResult Block(string reason)
        {
            return new SmartMoneyEntryValidationResult
            {
                IsValid = false,
                BlockReason = reason
            };
        }

        private static SmartMoneyDirection ParseDirection(string direction)
        {
            return string.Equals(direction, "Short", StringComparison.OrdinalIgnoreCase)
                ? SmartMoneyDirection.Short
                : SmartMoneyDirection.Long;
        }
    }

    public static class SmartMoneyUniverseResolver
    {
        public static List<string> Resolve(
            IReadOnlyDictionary<string, HashSet<string>> tradableByExchange,
            int minExchanges,
            bool skipTradFi,
            string tradFiCoinsCsv,
            IReadOnlySet<string> dynamicTradFiBaseCoins = null)
        {
            if (tradableByExchange == null || tradableByExchange.Count == 0)
            {
                return new List<string>();
            }

            int required = Math.Max(1, minExchanges);
            var exchangesBySymbol = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> tradFiSet = skipTradFi
                ? TradFiCoinRegistry.BuildMergedSet(tradFiCoinsCsv, dynamicTradFiBaseCoins)
                : null;

            foreach (KeyValuePair<string, HashSet<string>> exchangeEntry in tradableByExchange)
            {
                string exchangeId = exchangeEntry.Key?.Trim().ToLowerInvariant() ?? string.Empty;
                if (string.IsNullOrEmpty(exchangeId) || exchangeEntry.Value == null)
                {
                    continue;
                }

                foreach (string marketSymbol in exchangeEntry.Value)
                {
                    string standard = MarketSymbolToStandard(exchangeId, marketSymbol);
                    if (string.IsNullOrEmpty(standard))
                    {
                        continue;
                    }

                    string baseCoin = FundingSymbolNormalizer.BaseCoinFromSymbol(standard);
                    if (skipTradFi && TradFiCoinRegistry.IsTradFiCoin(baseCoin, tradFiSet))
                    {
                        continue;
                    }

                    if (!exchangesBySymbol.TryGetValue(standard, out HashSet<string> exchanges))
                    {
                        exchanges = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        exchangesBySymbol[standard] = exchanges;
                    }

                    exchanges.Add(exchangeId);
                }
            }

            return exchangesBySymbol
                .Where(p => p.Value.Count >= required)
                .Select(p => p.Key)
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public static string MarketSymbolToStandard(string exchangeId, string marketSymbol)
        {
            if (string.IsNullOrWhiteSpace(marketSymbol))
            {
                return string.Empty;
            }

            string market = marketSymbol.Trim();
            string ex = exchangeId?.Trim().ToLowerInvariant() ?? string.Empty;

            if (ex == "okx")
            {
                if (market.EndsWith("-USDT-SWAP", StringComparison.OrdinalIgnoreCase))
                {
                    string baseCoin = market.Substring(0, market.Length - "-USDT-SWAP".Length);
                    return FundingSymbolNormalizer.ToStandardSymbol(baseCoin + "/USDT");
                }

                return string.Empty;
            }

            if (market.EndsWith("USDT", StringComparison.OrdinalIgnoreCase) && market.Length > 4)
            {
                string baseCoin = market.Substring(0, market.Length - 4);
                return FundingSymbolNormalizer.ToStandardSymbol(baseCoin + "/USDT");
            }

            return string.Empty;
        }
    }

    public static class SmartMoneyScanPipeline
    {
        public sealed class ScanResult
        {
            public List<SmartMoneySignalRecord> Signals { get; set; } = new List<SmartMoneySignalRecord>();
            public int UniverseCount { get; set; }
            public int LightFilteredCount { get; set; }
            public int DeepMetricsCount { get; set; }
            public int RestRequestCount { get; set; }
            public string UniverseSource { get; set; } = string.Empty;
            public SmartMoneyScanFunnel Funnel { get; set; }
        }

        public static async Task<ScanResult> RunAsync(
            IReadOnlyList<string> exchangeIds,
            IReadOnlyDictionary<string, decimal> commissions,
            IReadOnlyList<string> universe,
            SmartMoneyDivergenceConfig signalConfig,
            SmartMoneyScanPipelineOptions options,
            CancellationToken cancellationToken)
        {
            options ??= new SmartMoneyScanPipelineOptions();
            signalConfig ??= new SmartMoneyDivergenceConfig();

            var output = new ScanResult
            {
                UniverseCount = universe?.Count ?? 0,
                UniverseSource = options.UniverseSource ?? string.Empty
            };

            if (exchangeIds == null || exchangeIds.Count == 0 || universe == null || universe.Count == 0)
            {
                return output;
            }

            List<string> deepCoins = universe.ToList();
            if (options.LightPassEnabled)
            {
                var lightOptions = new FundingRestFetchOptions
                {
                    TimeoutSeconds = options.TimeoutSeconds,
                    RequestDelayMs = 0
                };

                Dictionary<string, SmartMoneyLightSnapshot> light;
                using (ExchangeRestThrottle.BeginSource("sm-scan-light"))
                {
                    light = await SmartMoneyLightMetricsFetcher.FetchMergedAsync(
                            exchangeIds, lightOptions, cancellationToken)
                        .ConfigureAwait(false);
                }

                deepCoins = SmartMoneyLightMetricsFetcher.FilterUniverse(
                    universe,
                    light,
                    options.MinOpenInterestUsdt,
                    options.MinVolume24hUsdt,
                    options.FailOpenWithoutLightData);

                output.LightFilteredCount = deepCoins.Count;
            }

            if (options.MaxDeepCoins > 0 && deepCoins.Count > options.MaxDeepCoins)
            {
                deepCoins = deepCoins.Take(options.MaxDeepCoins).ToList();
            }

            var restOptions = new FundingRestFetchOptions
            {
                RequestDelayMs = options.RequestDelayMs,
                FetchMarketMetrics = true,
                ValidateTradableInstruments = true,
                OiSnapshotStorePath = options.OiSnapshotStorePath,
                TimeoutSeconds = options.TimeoutSeconds
            };

            FundingRestFetchResult restResult;
            using (ExchangeRestThrottle.BeginSource("sm-scan-deep"))
            {
                restResult = options.ParallelExchanges > 1
                    ? await FundingRestFetcher.FetchAllExchangesParallelAsync(
                        exchangeIds,
                        commissions,
                        deepCoins,
                        restOptions,
                        cancellationToken,
                        options.TradableByExchange,
                        options.ParallelExchanges).ConfigureAwait(false)
                    : await FundingRestFetcher.FetchAllExchangesAsync(
                        exchangeIds,
                        commissions,
                        deepCoins,
                        restOptions,
                        cancellationToken,
                        options.TradableByExchange).ConfigureAwait(false);
            }

            foreach (FundingMetricsRow row in restResult.Metrics)
            {
                SmartMoneyLsRatioNormalizer.NormalizeRow(row);
            }

            output.DeepMetricsCount = restResult.Metrics.Count;
            output.RestRequestCount = restResult.RequestCount;
            var funnel = new SmartMoneyScanFunnel();
            output.Funnel = funnel;
            output.Signals = SmartMoneyDivergenceLogic.BuildSignals(restResult.Metrics, signalConfig, nowUtc: null, funnel);
            return output;
        }
    }

    public sealed class SmartMoneyScanPipelineOptions
    {
        public string UniverseSource { get; set; } = string.Empty;
        public bool LightPassEnabled { get; set; } = true;
        public decimal MinOpenInterestUsdt { get; set; } = 5_000_000m;
        public decimal MinVolume24hUsdt { get; set; }
        public bool FailOpenWithoutLightData { get; set; } = true;
        public int MaxDeepCoins { get; set; }
        public int RequestDelayMs { get; set; } = 300;
        public int TimeoutSeconds { get; set; } = 15;
        public int ParallelExchanges { get; set; } = 4;
        public string OiSnapshotStorePath { get; set; } = string.Empty;
        public IReadOnlyDictionary<string, HashSet<string>> TradableByExchange { get; set; }
    }

    public sealed class SmartMoneyDivergenceConfig
    {
        public decimal TopMinRatio { get; set; } = 1.2m;
        public decimal AccountsLongMax { get; set; } = 0.95m;
        public decimal AccountsShortMin { get; set; } = 1.05m;
        public decimal MinDivScore { get; set; } = 0.18m;
        public decimal MinCompositeScore { get; set; } = 0.45m;
        public decimal MinOpenInterestUsdt { get; set; } = 5_000_000m;
        public decimal MaxAbsFundingRate { get; set; } = 0.0015m;
        public int SignalTtlMinutes { get; set; } = 60;
        public decimal WeightDiv { get; set; } = 0.45m;
        public decimal WeightFunding { get; set; } = 0.30m;
        public decimal WeightOi { get; set; } = 0.25m;
    }

    public enum SmartMoneySignalDropReason
    {
        Ok,
        InvalidRow,
        OiLow,
        LsMissing,
        Funding,
        NoDiv,
        Composite
    }

    public sealed class SmartMoneyScanFunnelCounters
    {
        public int Rows { get; set; }
        public int OiLow { get; set; }
        public int LsMissing { get; set; }
        public int Funding { get; set; }
        public int NoDiv { get; set; }
        public int Composite { get; set; }
        public int Ok { get; set; }
    }

    /// <summary>Эфемерные счётчики скана (4 биржи × причины). GC вместе с ScanResult.</summary>
    public sealed class SmartMoneyScanFunnel
    {
        private static readonly string[] PreferredOrder = { "binance", "bybit", "okx", "bitget" };

        private readonly Dictionary<string, SmartMoneyScanFunnelCounters> _byExchange =
            new Dictionary<string, SmartMoneyScanFunnelCounters>(StringComparer.OrdinalIgnoreCase);

        public IReadOnlyDictionary<string, SmartMoneyScanFunnelCounters> ByExchange => _byExchange;

        public SmartMoneyScanFunnelCounters Get(string exchangeId)
        {
            string key = NormalizeExchange(exchangeId);
            if (!_byExchange.TryGetValue(key, out SmartMoneyScanFunnelCounters counters))
            {
                counters = new SmartMoneyScanFunnelCounters();
            }

            return counters;
        }

        public void Record(string exchangeId, SmartMoneySignalDropReason reason)
        {
            if (reason == SmartMoneySignalDropReason.InvalidRow)
            {
                return;
            }

            string key = NormalizeExchange(exchangeId);
            if (!_byExchange.TryGetValue(key, out SmartMoneyScanFunnelCounters counters))
            {
                counters = new SmartMoneyScanFunnelCounters();
                _byExchange[key] = counters;
            }

            counters.Rows++;
            switch (reason)
            {
                case SmartMoneySignalDropReason.OiLow:
                    counters.OiLow++;
                    break;
                case SmartMoneySignalDropReason.LsMissing:
                    counters.LsMissing++;
                    break;
                case SmartMoneySignalDropReason.Funding:
                    counters.Funding++;
                    break;
                case SmartMoneySignalDropReason.NoDiv:
                    counters.NoDiv++;
                    break;
                case SmartMoneySignalDropReason.Composite:
                    counters.Composite++;
                    break;
                case SmartMoneySignalDropReason.Ok:
                    counters.Ok++;
                    break;
            }
        }

        public string FormatLogLine()
        {
            if (_byExchange.Count == 0)
            {
                return string.Empty;
            }

            var parts = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string ex in PreferredOrder)
            {
                if (_byExchange.TryGetValue(ex, out SmartMoneyScanFunnelCounters counters))
                {
                    parts.Add(FormatExchange(ex, counters));
                    seen.Add(ex);
                }
            }

            foreach (KeyValuePair<string, SmartMoneyScanFunnelCounters> pair in _byExchange
                         .OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (seen.Contains(pair.Key))
                {
                    continue;
                }

                parts.Add(FormatExchange(pair.Key, pair.Value));
            }

            return "funnel " + string.Join(" | ", parts);
        }

        private static string FormatExchange(string exchangeId, SmartMoneyScanFunnelCounters c)
        {
            return $"{exchangeId} ls={c.LsMissing} oi={c.OiLow} fund={c.Funding} div={c.NoDiv} comp={c.Composite} sig={c.Ok}";
        }

        private static string NormalizeExchange(string exchangeId)
        {
            string key = (exchangeId ?? string.Empty).Trim().ToLowerInvariant();
            return string.IsNullOrEmpty(key) ? "unknown" : key;
        }
    }

    /// <summary>
    /// UI-пороги сканера = Binance. Bybit/Bitget — мягче (account vs position).
    /// OKX без оверлея (ближе к Binance top-trader).
    /// </summary>
    public static class SmartMoneyVenueConfigResolver
    {
        public const decimal LiveEntryMinOpenInterestUsdt = 1_000_000m;

        public const decimal AltTopMinRatio = 1.10m;
        public const decimal AltAccountsLongMax = 0.98m;
        public const decimal AltAccountsShortMin = 1.02m;
        public const decimal AltMinDivScore = 0.12m;

        public static SmartMoneyDivergenceConfig Clone(SmartMoneyDivergenceConfig source)
        {
            source ??= new SmartMoneyDivergenceConfig();
            return new SmartMoneyDivergenceConfig
            {
                TopMinRatio = source.TopMinRatio,
                AccountsLongMax = source.AccountsLongMax,
                AccountsShortMin = source.AccountsShortMin,
                MinDivScore = source.MinDivScore,
                MinCompositeScore = source.MinCompositeScore,
                MinOpenInterestUsdt = source.MinOpenInterestUsdt,
                MaxAbsFundingRate = source.MaxAbsFundingRate,
                SignalTtlMinutes = source.SignalTtlMinutes,
                WeightDiv = source.WeightDiv,
                WeightFunding = source.WeightFunding,
                WeightOi = source.WeightOi
            };
        }

        public static SmartMoneyDivergenceConfig Resolve(string exchangeId, SmartMoneyDivergenceConfig global)
        {
            SmartMoneyDivergenceConfig copy = Clone(global);
            string ex = (exchangeId ?? string.Empty).Trim().ToLowerInvariant();
            if (ex != "bybit" && ex != "bitget")
            {
                return copy;
            }

            copy.TopMinRatio = AltTopMinRatio;
            copy.AccountsLongMax = AltAccountsLongMax;
            copy.AccountsShortMin = AltAccountsShortMin;
            copy.MinDivScore = AltMinDivScore;
            return copy;
        }

        public static SmartMoneyDivergenceConfig ForLiveEntry(string exchangeId, SmartMoneyDivergenceConfig global = null)
        {
            SmartMoneyDivergenceConfig copy = Clone(global);
            copy.MinOpenInterestUsdt = LiveEntryMinOpenInterestUsdt;
            return Resolve(exchangeId, copy);
        }
    }

    public static class SmartMoneyDivergenceLogic
    {
        public static decimal CalculateDivScore(decimal lsTop, decimal lsAccounts)
        {
            if (lsTop <= 0m || lsAccounts <= 0m)
            {
                return 0m;
            }

            return (decimal)(Math.Log((double)lsTop) - Math.Log((double)lsAccounts));
        }

        public static SmartMoneyDirection DetectDirection(
            decimal lsTop,
            decimal lsAccounts,
            SmartMoneyDivergenceConfig config)
        {
            config ??= new SmartMoneyDivergenceConfig();
            decimal div = CalculateDivScore(lsTop, lsAccounts);

            if (lsTop >= config.TopMinRatio &&
                lsAccounts <= config.AccountsLongMax &&
                div >= config.MinDivScore)
            {
                return SmartMoneyDirection.Long;
            }

            decimal shortTopMax = 1m / config.TopMinRatio;
            if (lsTop <= shortTopMax &&
                lsAccounts >= config.AccountsShortMin &&
                div <= -config.MinDivScore)
            {
                return SmartMoneyDirection.Short;
            }

            return SmartMoneyDirection.None;
        }

        public static decimal CalculateFundingAlignment(SmartMoneyDirection direction, decimal fundingRate)
        {
            if (direction == SmartMoneyDirection.Long)
            {
                return Clamp01(-fundingRate / 0.0005m);
            }

            if (direction == SmartMoneyDirection.Short)
            {
                return Clamp01(fundingRate / 0.0005m);
            }

            return 0m;
        }

        public static decimal CalculateOiAlignment(decimal? oiChange24hPct)
        {
            if (!oiChange24hPct.HasValue)
            {
                return 0.5m;
            }

            return Clamp01(oiChange24hPct.Value / 10m);
        }

        public static decimal CalculateCompositeScore(
            SmartMoneyDirection direction,
            decimal divScore,
            decimal fundingRate,
            decimal? oiChange24hPct,
            SmartMoneyDivergenceConfig config)
        {
            config ??= new SmartMoneyDivergenceConfig();
            decimal divPart = Clamp01(Math.Abs(divScore) / (config.MinDivScore * 2m));
            decimal fundPart = CalculateFundingAlignment(direction, fundingRate);
            decimal oiPart = CalculateOiAlignment(oiChange24hPct);
            return config.WeightDiv * divPart + config.WeightFunding * fundPart + config.WeightOi * oiPart;
        }

        public static bool ShouldExitOnDivergenceCollapse(
            SmartMoneyDirection openedDirection,
            decimal lsTop,
            decimal lsAccounts,
            decimal exitDivScoreFactor = 0.5m,
            decimal minDivScoreEntry = 0.18m)
        {
            decimal exitThreshold = minDivScoreEntry * exitDivScoreFactor;
            decimal div = CalculateDivScore(lsTop, lsAccounts);

            if (openedDirection == SmartMoneyDirection.Long)
            {
                return div < exitThreshold || lsTop < 1.05m;
            }

            if (openedDirection == SmartMoneyDirection.Short)
            {
                return div > -exitThreshold || lsTop > 0.95m;
            }

            return false;
        }

        public static SmartMoneySignalRecord TryBuildSignal(
            FundingMetricsRow row,
            SmartMoneyDivergenceConfig config,
            DateTime nowUtc,
            SmartMoneyScanFunnel funnel = null)
        {
            config ??= new SmartMoneyDivergenceConfig();
            if (row == null || row.MarkPrice <= 0m)
            {
                return null;
            }

            string exchangeId = (row.ExchangeId ?? string.Empty).Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(exchangeId))
            {
                exchangeId = "unknown";
            }

            SmartMoneyDivergenceConfig venue = SmartMoneyVenueConfigResolver.Resolve(exchangeId, config);

            decimal oiUsdt = row.OpenInterest * row.MarkPrice;
            if (oiUsdt < venue.MinOpenInterestUsdt)
            {
                funnel?.Record(exchangeId, SmartMoneySignalDropReason.OiLow);
                return null;
            }

            if (row.LsRatioAccounts <= 0m || row.LsRatioTop <= 0m)
            {
                funnel?.Record(exchangeId, SmartMoneySignalDropReason.LsMissing);
                return null;
            }

            if (Math.Abs(row.FundingRate) > venue.MaxAbsFundingRate)
            {
                funnel?.Record(exchangeId, SmartMoneySignalDropReason.Funding);
                return null;
            }

            SmartMoneyDirection direction = DetectDirection(row.LsRatioTop, row.LsRatioAccounts, venue);
            if (direction == SmartMoneyDirection.None)
            {
                funnel?.Record(exchangeId, SmartMoneySignalDropReason.NoDiv);
                return null;
            }

            decimal divScore = CalculateDivScore(row.LsRatioTop, row.LsRatioAccounts);
            decimal composite = CalculateCompositeScore(direction, divScore, row.FundingRate, row.OiChange24hPct, venue);
            if (composite < venue.MinCompositeScore)
            {
                funnel?.Record(exchangeId, SmartMoneySignalDropReason.Composite);
                return null;
            }

            funnel?.Record(exchangeId, SmartMoneySignalDropReason.Ok);
            return new SmartMoneySignalRecord
            {
                Symbol = FundingSymbolNormalizer.ToStandardSymbol(row.Symbol),
                ExchangeId = exchangeId,
                Direction = direction == SmartMoneyDirection.Long ? "Long" : "Short",
                DivScore = divScore,
                LsRatioAccounts = row.LsRatioAccounts,
                LsRatioTop = row.LsRatioTop,
                FundingRate = row.FundingRate,
                OiChange24hPct = row.OiChange24hPct ?? 0m,
                CompositeScore = composite,
                MarkPrice = row.MarkPrice,
                CreatedAt = nowUtc,
                ValidUntilUtc = nowUtc.AddMinutes(Math.Max(venue.SignalTtlMinutes, 5))
            };
        }

        public static List<SmartMoneySignalRecord> BuildSignals(
            IReadOnlyList<FundingMetricsRow> metrics,
            SmartMoneyDivergenceConfig config,
            DateTime? nowUtc = null,
            SmartMoneyScanFunnel funnel = null)
        {
            if (metrics == null || metrics.Count == 0)
            {
                return new List<SmartMoneySignalRecord>();
            }

            DateTime now = (nowUtc ?? DateTime.UtcNow).ToUniversalTime();
            config ??= new SmartMoneyDivergenceConfig();

            return metrics
                .Select(row => TryBuildSignal(row, config, now, funnel))
                .Where(s => s != null)
                .OrderByDescending(s => s.CompositeScore)
                .ThenBy(s => s.Symbol, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static decimal Clamp01(decimal value)
        {
            if (value <= 0m)
            {
                return 0m;
            }

            return value >= 1m ? 1m : value;
        }
    }

    public static class SmartMoneySignalCsvWriter
    {
        public static readonly string[] CsvColumns =
        {
            "symbol", "exchange", "direction", "div_score",
            "ls_ratio_accounts", "ls_ratio_top", "funding_rate",
            "oi_24h_change", "composite_score", "mark_price",
            "created_at", "valid_until_utc"
        };

        public static string WriteFile(string path, IReadOnlyList<SmartMoneySignalRecord> signals)
        {
            string directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string tempPath = path + ".tmp";
            File.WriteAllLines(tempPath, BuildLines(signals), Encoding.UTF8);
            if (File.Exists(path))
            {
                File.Replace(tempPath, path, null);
            }
            else
            {
                File.Move(tempPath, path);
            }

            return path;
        }

        public static IReadOnlyList<string> BuildLines(IReadOnlyList<SmartMoneySignalRecord> signals)
        {
            var lines = new List<string> { string.Join(",", CsvColumns) };
            foreach (SmartMoneySignalRecord signal in signals ?? Array.Empty<SmartMoneySignalRecord>())
            {
                lines.Add(string.Join(",",
                    signal.Symbol,
                    signal.ExchangeId,
                    signal.Direction,
                    signal.DivScore.ToString(CultureInfo.InvariantCulture),
                    signal.LsRatioAccounts.ToString(CultureInfo.InvariantCulture),
                    signal.LsRatioTop.ToString(CultureInfo.InvariantCulture),
                    signal.FundingRate.ToString(CultureInfo.InvariantCulture),
                    signal.OiChange24hPct.ToString(CultureInfo.InvariantCulture),
                    signal.CompositeScore.ToString(CultureInfo.InvariantCulture),
                    signal.MarkPrice.ToString(CultureInfo.InvariantCulture),
                    FormatIso(signal.CreatedAt),
                    FormatIso(signal.ValidUntilUtc)));
            }

            return lines;
        }

        private static string FormatIso(DateTime dt)
        {
            return dt.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ssK", CultureInfo.InvariantCulture)
                .Replace("+00:00", "+00:00");
        }
    }

    public static class SmartMoneySignalCsvParser
    {
        public static List<SmartMoneySignalRecord> ParseFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return new List<SmartMoneySignalRecord>();
            }

            return ParseLines(File.ReadAllLines(path, Encoding.UTF8));
        }

        public static List<SmartMoneySignalRecord> ParseLines(IReadOnlyList<string> lines)
        {
            var result = new List<SmartMoneySignalRecord>();
            if (lines == null || lines.Count < 2)
            {
                return result;
            }

            var columnIndex = BuildColumnIndex(lines[0]);
            for (int i = 1; i < lines.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(lines[i]))
                {
                    continue;
                }

                string[] fields = lines[i].Split(',');
                SmartMoneySignalRecord record = ParseRecord(fields, columnIndex);
                if (record != null)
                {
                    result.Add(record);
                }
            }

            return result;
        }

        public static string BuildFingerprint(IReadOnlyList<SmartMoneySignalRecord> records)
        {
            if (records == null || records.Count == 0)
            {
                return string.Empty;
            }

            return string.Join("|", records.Select(r =>
                $"{r.Symbol}:{r.ExchangeId}:{r.Direction}:{r.CompositeScore:F4}:{FormatIso(r.CreatedAt)}"));
        }

        private static Dictionary<string, int> BuildColumnIndex(string headerLine)
        {
            var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            string[] header = headerLine.Split(',');
            for (int i = 0; i < header.Length; i++)
            {
                map[header[i].Trim()] = i;
            }

            return map;
        }

        private static SmartMoneySignalRecord ParseRecord(IReadOnlyList<string> fields, IReadOnlyDictionary<string, int> columnIndex)
        {
            string symbol = GetField(fields, columnIndex, "symbol");
            string exchange = GetField(fields, columnIndex, "exchange");
            string direction = GetField(fields, columnIndex, "direction");
            if (string.IsNullOrWhiteSpace(symbol) || string.IsNullOrWhiteSpace(exchange) || string.IsNullOrWhiteSpace(direction))
            {
                return null;
            }

            return new SmartMoneySignalRecord
            {
                Symbol = symbol.Trim(),
                ExchangeId = exchange.Trim().ToLowerInvariant(),
                Direction = direction.Trim(),
                DivScore = ParseDecimal(GetField(fields, columnIndex, "div_score")),
                LsRatioAccounts = ParseDecimal(GetField(fields, columnIndex, "ls_ratio_accounts")),
                LsRatioTop = ParseDecimal(GetField(fields, columnIndex, "ls_ratio_top")),
                FundingRate = ParseDecimal(GetField(fields, columnIndex, "funding_rate")),
                OiChange24hPct = ParseDecimal(GetField(fields, columnIndex, "oi_24h_change")),
                CompositeScore = ParseDecimal(GetField(fields, columnIndex, "composite_score")),
                MarkPrice = ParseDecimal(GetField(fields, columnIndex, "mark_price")),
                CreatedAt = ParseDateTime(GetField(fields, columnIndex, "created_at")) ?? DateTime.UtcNow,
                ValidUntilUtc = ParseDateTime(GetField(fields, columnIndex, "valid_until_utc")) ?? DateTime.UtcNow
            };
        }

        private static string GetField(IReadOnlyList<string> fields, IReadOnlyDictionary<string, int> columnIndex, string name)
        {
            if (!columnIndex.TryGetValue(name, out int idx) || idx >= fields.Count)
            {
                return string.Empty;
            }

            return fields[idx]?.Trim() ?? string.Empty;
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

            if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset dto))
            {
                return dto.UtcDateTime;
            }

            return null;
        }

        private static string FormatIso(DateTime dt)
        {
            return dt.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        }
    }

    public sealed class SmartMoneyExecutorStatusSnapshot
    {
        public string Regime { get; set; } = string.Empty;
        public bool IsPaper { get; set; }
        public bool HasOpenPosition { get; set; }
        public string OpenSymbol { get; set; } = string.Empty;
        public string OpenDirection { get; set; } = string.Empty;
        public int ConfirmCycles { get; set; }
        public int ConfirmRequired { get; set; }
        public string ConfirmKey { get; set; } = string.Empty;
        public int SignalCount { get; set; }
        public int FilteredSignalCount { get; set; }
        public string LastFingerprint { get; set; } = string.Empty;
        public int ReentryBlockedCount { get; set; }
        public bool EntryInProgress { get; set; }
        public int OpenPositionCount { get; set; }
        public string ExchangeFilter { get; set; } = string.Empty;
    }

    public sealed class SmartMoneyOpenSlot
    {
        public string UniqueComment { get; set; } = string.Empty;
        public SmartMoneySignalRecord Signal { get; set; }
        public SmartMoneyPaperPosition Paper { get; set; }
        public int ExchangeIndex { get; set; }
        public decimal PeakPnlPct { get; set; }
        public DateTime EntryUtc { get; set; }
        public DateTime OpenInProgressUtc { get; set; }
        public DateTime CloseInProgressUtc { get; set; }
        /// <summary>Объём на открытии (TP1 % от него). 0 = текущий OpenVolume.</summary>
        public decimal InitialVolume { get; set; }
        public bool Tp1Done { get; set; }
        public DateTime Tp1CloseInProgressUtc { get; set; }
        /// <summary>Целевой остаток после TP1 (live).</summary>
        public decimal Tp1TargetRemainingVolume { get; set; }
        public bool LiveSmMetricsReady { get; set; }
        public DateTime LiveSmMetricsUtc { get; set; }
        public decimal LiveLsRatioTop { get; set; }
        public decimal LiveLsRatioAccounts { get; set; }
        public decimal LiveDivScore { get; set; }
        public decimal LiveCompositeScore { get; set; }
        public decimal LiveOiChange24hPct { get; set; }
        /// <summary>Замороженный vol-base после ATR/realized. 0 = не armed.</summary>
        public decimal VolBaseStopPct { get; set; }
        /// <summary>R для масштаба TP. 0 = UI-пороги.</summary>
        public decimal TpRPct { get; set; }
        public decimal LastLoggedStopPct { get; set; }
        /// <summary>UTC старта chop-часов. Default = ждать не-Stale тезис.</summary>
        public DateTime ChopClockUtc { get; set; }
        public SmartMoneyMarkSampleRing MarkSamples { get; set; }
        /// <summary>UTC начала TradFi halt (пустой стакан/offline). MinValue = нет halt.</summary>
        public DateTime TradFiHaltSinceUtc { get; set; }

        public static string BuildPositionKey(string symbol, string exchangeId) =>
            $"{symbol?.Trim()}@{exchangeId?.Trim().ToLowerInvariant()}";

        public string PositionKey => BuildPositionKey(Signal?.Symbol, Signal?.ExchangeId);
    }

    /// <summary>
    /// TradFi для Smart Money (single-leg): обёртка над shared TradFiSessionClock / TradFiTradabilityGate.
    /// </summary>
    public static class SmartMoneyTradFiLogic
    {
        public static string ResolveBaseCoin(string symbol, string suffixesToStrip = null)
        {
            if (string.IsNullOrWhiteSpace(symbol))
            {
                return string.Empty;
            }

            string standard = FundingSymbolNormalizer.ToStandardSymbol(symbol.Trim());
            string baseCoin = FundingSymbolNormalizer.BaseCoinFromSymbol(standard);
            if (!string.IsNullOrEmpty(baseCoin))
            {
                return baseCoin;
            }

            // Fallback: strip suffixes как у executor.
            string s = symbol.Trim().ToUpperInvariant();
            if (!string.IsNullOrWhiteSpace(suffixesToStrip))
            {
                foreach (string part in suffixesToStrip.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string suf = part.Trim();
                    if (suf.Length > 0 && s.EndsWith(suf.ToUpperInvariant(), StringComparison.Ordinal))
                    {
                        s = s.Substring(0, s.Length - suf.Length);
                        break;
                    }
                }
            }

            return s.Trim();
        }

        public static bool IsTradFiSymbol(
            string symbol,
            string tradFiCoinsCsv,
            IReadOnlyCollection<string> dynamicTradFi = null,
            string suffixesToStrip = null)
        {
            string baseCoin = ResolveBaseCoin(symbol, suffixesToStrip);
            HashSet<string> set = TradFiCoinRegistry.BuildMergedSet(tradFiCoinsCsv, dynamicTradFi);
            return TradFiCoinRegistry.IsTradFiCoin(baseCoin, set);
        }

        public static bool CanEnter(
            bool skipTradFi,
            bool isTradFiCoin,
            string baseCoin,
            string exchangeId,
            DateTime nowUtc,
            int bufferAfterOpenMinutes,
            int bufferBeforeCloseMinutes,
            int openTradFiCount,
            int maxTradFiOpenPositions,
            out string reason)
        {
            bool isCommodity = TradFiCoinRegistry.IsCommodityTradFi(baseCoin);
            // Single-leg: одна биржа в оба слота; crypto+TradFi вместе разрешены (v1.6.112 semantics).
            return TradFiTradabilityGate.CanEnterTradFi(
                skipTradFiPerps: skipTradFi,
                isTradFiCoin: isTradFiCoin,
                isCommodity: isCommodity,
                nowUtc: nowUtc,
                bufferAfterOpenMinutes: bufferAfterOpenMinutes,
                bufferBeforeCloseMinutes: bufferBeforeCloseMinutes,
                openTradFiCount: openTradFiCount,
                maxTradFiOpenPositions: maxTradFiOpenPositions,
                otherOpenPairsCount: 0,
                blockTradFiWhenAnyOpen: false,
                longExchangeId: exchangeId,
                shortExchangeId: exchangeId,
                out reason);
        }

        public static bool ShouldBlockByTabNotReady(
            bool isTradFiCoin,
            bool securityClosed,
            bool isActiv,
            bool stateUnknown,
            bool bookOk,
            out string reason)
        {
            if (TradFiTradabilityGate.ShouldBlockByLegNotTrading(
                    isTradFiCoin,
                    longLegClosed: securityClosed,
                    shortLegClosed: false,
                    out reason))
            {
                return true;
            }

            return TradFiTradabilityGate.ShouldBlockByLegsNotActivAndBook(
                isTradFiCoin,
                longIsActiv: isActiv,
                shortIsActiv: isActiv,
                longStateUnknown: stateUnknown,
                shortStateUnknown: stateUnknown,
                longBookOk: bookOk,
                shortBookOk: bookOk,
                out reason);
        }

        public static bool ShouldForceCloseOnHalt(
            bool isTradFiOpen,
            bool haltForceCloseEnabled,
            bool bookOk,
            DateTime haltSinceUtc,
            DateTime nowUtc,
            int haltForceCloseMinutes,
            out string reason)
        {
            return TradFiTradabilityGate.ShouldForceCloseOnHalt(
                isTradFiOpen,
                haltForceCloseEnabled,
                longBookOk: bookOk,
                shortBookOk: bookOk,
                haltSinceUtc,
                nowUtc,
                haltForceCloseMinutes,
                out reason);
        }

        public static List<string> FilterOutTradFiCoins(
            IEnumerable<string> coins,
            bool skipTradFi,
            string tradFiCoinsCsv,
            IReadOnlyCollection<string> dynamicTradFi)
        {
            if (coins == null)
            {
                return new List<string>();
            }

            if (!skipTradFi)
            {
                return coins.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            }

            HashSet<string> set = TradFiCoinRegistry.BuildMergedSet(tradFiCoinsCsv, dynamicTradFi);
            return coins
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Select(c => c.Trim())
                .Where(c =>
                {
                    string baseCoin = ResolveBaseCoin(c);
                    return !TradFiCoinRegistry.IsTradFiCoin(baseCoin, set);
                })
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public sealed class SmartMoneyOpenCandidate
    {
        public SmartMoneySignalRecord Signal { get; set; }
        public int ExchangeIndex { get; set; }
        public decimal CompositeScore { get; set; }
        public string BaseCoin { get; set; } = string.Empty;
        public CarryTradeOpenPriorityResult Priority { get; set; }
    }

    public sealed class SmartMoneyVolumeRequest
    {
        public string VolumeType { get; set; } = "Deposit percent";
        public decimal VolumeValue { get; set; }
        public decimal PriceBestAsk { get; set; }
        public decimal PriceBestBid { get; set; }
        public decimal VolumeStep { get; set; }
        public int DecimalsVolume { get; set; }
        public decimal Lot { get; set; } = 1m;
        public decimal PortfolioValue { get; set; }
        public bool UseLotForContractCurrency { get; set; }
        public bool UsePriceStepCost { get; set; }
        public decimal PriceStep { get; set; }
        public decimal PriceStepCost { get; set; }
        public bool PaperFallback { get; set; }
    }

    public static class SmartMoneyVolumeLogic
    {
        public static decimal ResolveVolume(SmartMoneyVolumeRequest request)
        {
            request ??= new SmartMoneyVolumeRequest();
            decimal price = request.PriceBestAsk > 0m ? request.PriceBestAsk : request.PriceBestBid;
            if (price <= 0m)
            {
                return 0m;
            }

            string type = request.VolumeType ?? string.Empty;
            if (type == "Contracts")
            {
                return NormalizeStep(request.VolumeValue, request.VolumeStep, request.DecimalsVolume);
            }

            if (type == "Contract currency")
            {
                decimal volume = request.VolumeValue / price;
                if (request.UseLotForContractCurrency && request.Lot > 1m)
                {
                    volume = request.VolumeValue / (price * request.Lot);
                }

                volume = Math.Round(volume, Math.Max(request.DecimalsVolume, 0));
                return NormalizeStep(volume, request.VolumeStep, request.DecimalsVolume);
            }

            if (request.PaperFallback)
            {
                return NormalizeStep(request.VolumeValue / price, request.VolumeStep, request.DecimalsVolume);
            }

            if (request.PortfolioValue <= 0m)
            {
                return 0m;
            }

            decimal moneyOnPosition = request.PortfolioValue * (request.VolumeValue / 100m);
            decimal qty = moneyOnPosition / price / Math.Max(request.Lot, 1m);
            if (request.UsePriceStepCost &&
                request.PriceStep > 0m &&
                request.PriceStepCost > 0m &&
                request.PriceStep != request.PriceStepCost)
            {
                qty = moneyOnPosition / (price / request.PriceStep * request.PriceStepCost);
            }

            qty = Math.Round(qty, Math.Max(request.DecimalsVolume, 0));
            return NormalizeStep(qty, request.VolumeStep, request.DecimalsVolume);
        }

        public static decimal NormalizeStep(decimal volume, decimal volumeStep, int decimalsVolume)
        {
            if (volume <= 0m)
            {
                return 0m;
            }

            return CarryTradeVolumeValidator.NormalizeToSecurityStep(volume, volumeStep, decimalsVolume);
        }
    }

    public static class SmartMoneyOpenPriorityEvaluator
    {
        public static decimal CalculateTabSpreadPct(decimal ask, decimal bid)
        {
            if (ask <= 0m || bid <= 0m)
            {
                return 100m;
            }

            decimal mid = (ask + bid) / 2m;
            return mid > 0m ? Math.Abs(ask - bid) / mid * 100m : 100m;
        }

        public static bool HasSingleLegLiquidity(
            SmartMoneyDirection direction,
            decimal ask,
            decimal bid,
            decimal slippagePct,
            decimal volume,
            IReadOnlyList<(decimal Price, decimal Volume)> asks,
            IReadOnlyList<(decimal Price, decimal Volume)> bids)
        {
            if (volume <= 0m || ask <= 0m || bid <= 0m)
            {
                return false;
            }

            decimal slip = slippagePct / 100m;
            if (direction == SmartMoneyDirection.Long)
            {
                decimal buyLimit = ask * (1m + slip);
                return OrderBookLiquidityHelper.HasLiquidityForBuyLevels(asks, buyLimit, volume);
            }

            decimal sellLimit = bid * (1m - slip);
            return OrderBookLiquidityHelper.HasLiquidityForSellLevels(bids, sellLimit, volume);
        }

        public static CarryTradeOpenPriorityResult Evaluate(
            string priorityMode,
            SmartMoneySignalRecord signal,
            decimal minCompositeScore,
            SmartMoneyDirection direction,
            decimal ask,
            decimal bid,
            bool hasBookLiquidity)
        {
            decimal composite = signal?.CompositeScore ?? 0m;
            decimal spreadPct = CalculateTabSpreadPct(ask, bid);
            decimal pnlProxy = composite * 100m;

            if (string.Equals(priorityMode, CarryTradeOpenPriorityModes.Tier, StringComparison.OrdinalIgnoreCase))
            {
                return CarryTradeOpenPriorityEvaluator.EvaluateTier(
                    pnlProxy,
                    minCompositeScore * 100m,
                    ask,
                    bid,
                    hasBookLiquidity);
            }

            if (string.Equals(priorityMode, CarryTradeOpenPriorityModes.Pnl, StringComparison.OrdinalIgnoreCase))
            {
                return CarryTradeOpenPriorityEvaluator.EvaluatePnl(pnlProxy, ask, bid, hasBookLiquidity);
            }

            if (string.Equals(priorityMode, CarryTradeOpenPriorityModes.Score, StringComparison.OrdinalIgnoreCase))
            {
                return CarryTradeOpenPriorityEvaluator.EvaluateScore(
                    pnlProxy,
                    minCompositeScore * 100m,
                    ask,
                    bid,
                    hasBookLiquidity);
            }

            return new CarryTradeOpenPriorityResult
            {
                Mode = CarryTradeOpenPriorityModes.Off,
                PnlPct = pnlProxy,
                PriceLegSpreadPct = spreadPct,
                HasBookLiquidity = hasBookLiquidity
            };
        }
    }

    public static class SmartMoneyOpenSelection
    {
        public static List<SmartMoneyOpenCandidate> SortCandidates(
            IReadOnlyList<SmartMoneyOpenCandidate> candidates,
            string priorityMode)
        {
            if (candidates == null || candidates.Count == 0)
            {
                return new List<SmartMoneyOpenCandidate>();
            }

            if (string.Equals(priorityMode, CarryTradeOpenPriorityModes.Pnl, StringComparison.OrdinalIgnoreCase))
            {
                return candidates
                    .OrderByDescending(c => c.CompositeScore)
                    .ThenBy(c => c.Priority?.PriceLegSpreadPct ?? 100m)
                    .ThenBy(c => c.Signal?.Symbol, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            if (string.Equals(priorityMode, CarryTradeOpenPriorityModes.Off, StringComparison.OrdinalIgnoreCase))
            {
                return candidates
                    .OrderByDescending(c => c.CompositeScore)
                    .ThenBy(c => c.Signal?.Symbol, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            return candidates
                .OrderBy(c => c.Priority?.TotalScore ?? int.MaxValue)
                .ThenByDescending(c => c.CompositeScore)
                .ThenBy(c => c.Priority?.PriceLegSpreadPct ?? 100m)
                .ThenBy(c => c.Signal?.Symbol, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public static List<SmartMoneyOpenCandidate> ApplyOneCoinPerSymbol(IReadOnlyList<SmartMoneyOpenCandidate> sorted)
        {
            if (sorted == null || sorted.Count == 0)
            {
                return new List<SmartMoneyOpenCandidate>();
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var result = new List<SmartMoneyOpenCandidate>();
            foreach (SmartMoneyOpenCandidate candidate in sorted)
            {
                string coin = candidate.BaseCoin;
                if (string.IsNullOrEmpty(coin) || !seen.Add(coin))
                {
                    continue;
                }

                result.Add(candidate);
            }

            return result;
        }

        public static List<SmartMoneyOpenCandidate> ApplyCoinLimits(
            IReadOnlyList<SmartMoneyOpenCandidate> sortedCandidates,
            bool oneCoinPerExchange,
            bool oneCoinGlobal)
        {
            if (sortedCandidates == null || sortedCandidates.Count == 0)
            {
                return new List<SmartMoneyOpenCandidate>();
            }

            List<SmartMoneyOpenCandidate> working = sortedCandidates.ToList();
            if (oneCoinGlobal)
            {
                string bestCoin = working[0].BaseCoin;
                working = working
                    .Where(c => string.Equals(c.BaseCoin, bestCoin, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }

            if (!oneCoinPerExchange)
            {
                return working;
            }

            var selected = new List<SmartMoneyOpenCandidate>();
            var exchangeCoins = new Dictionary<int, string>();
            foreach (SmartMoneyOpenCandidate candidate in working)
            {
                if (exchangeCoins.TryGetValue(candidate.ExchangeIndex, out string existingCoin) &&
                    !string.Equals(existingCoin, candidate.BaseCoin, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                selected.Add(candidate);
                exchangeCoins[candidate.ExchangeIndex] = candidate.BaseCoin;
            }

            return selected;
        }

        public static List<SmartMoneyOpenCandidate> SelectToOpen(
            IReadOnlyList<SmartMoneyOpenCandidate> candidates,
            string priorityMode,
            int maxScoreExclusive,
            bool oneCoinPerExchange,
            bool oneCoinGlobal,
            int maxOpenPositions,
            IReadOnlyCollection<string> openPositionKeys)
        {
            openPositionKeys ??= Array.Empty<string>();
            var available = candidates
                .Where(c =>
                    c?.Signal != null &&
                    !openPositionKeys.Contains(SmartMoneyOpenSlot.BuildPositionKey(c.Signal.Symbol, c.Signal.ExchangeId)))
                .ToList();

            if (available.Count == 0)
            {
                return new List<SmartMoneyOpenCandidate>();
            }

            if (!string.Equals(priorityMode, CarryTradeOpenPriorityModes.Off, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(priorityMode, CarryTradeOpenPriorityModes.Pnl, StringComparison.OrdinalIgnoreCase))
            {
                int threshold = CarryTradeOpenPriorityEvaluator.ParseMaxScoreThreshold($"< {maxScoreExclusive}");
                available = available
                    .Where(c => c.Priority != null && CarryTradeOpenPriorityEvaluator.PassesThreshold(c.Priority, threshold))
                    .ToList();
            }

            List<SmartMoneyOpenCandidate> sorted = SortCandidates(available, priorityMode);
            sorted = ApplyOneCoinPerSymbol(sorted);
            sorted = ApplyCoinLimits(sorted, oneCoinPerExchange, oneCoinGlobal);

            if (maxOpenPositions > 0 && sorted.Count > maxOpenPositions)
            {
                sorted = sorted.Take(maxOpenPositions).ToList();
            }

            return sorted;
        }
    }

    public sealed class SmartMoneySignalUiRow
    {
        public string Symbol { get; set; } = string.Empty;
        public string Exchange { get; set; } = string.Empty;
        public string Direction { get; set; } = string.Empty;
        public decimal CompositeScore { get; set; }
        public decimal DivScore { get; set; }
        public decimal FundingRate { get; set; }
        public decimal OiChange24hPct { get; set; }
        public DateTime ValidUntilUtc { get; set; }
        public string Status { get; set; } = string.Empty;
    }

    public static class SmartMoneySignalsUiLogic
    {
        public static List<SmartMoneySignalUiRow> BuildRows(
            IReadOnlyList<SmartMoneySignalRecord> records,
            string exchangeFilter,
            decimal minCompositeScore,
            DateTime nowUtc,
            SmartMoneyConfirmState confirmState,
            int confirmRequired,
            string openSymbol)
        {
            var result = new List<SmartMoneySignalUiRow>();
            if (records == null || records.Count == 0)
            {
                return result;
            }

            string exchange = exchangeFilter?.Trim().ToLowerInvariant() ?? string.Empty;
            SmartMoneySignalRecord best = records
                .Where(r =>
                    r.ValidUntilUtc.ToUniversalTime() > nowUtc &&
                    (string.IsNullOrEmpty(exchange) ||
                     string.Equals(r.ExchangeId, exchange, StringComparison.OrdinalIgnoreCase)) &&
                    r.CompositeScore >= minCompositeScore)
                .OrderByDescending(r => r.CompositeScore)
                .FirstOrDefault();

            string bestKey = best != null ? SmartMoneyConfirmLogic.BuildSignalKey(best) : string.Empty;

            foreach (SmartMoneySignalRecord record in records.OrderByDescending(r => r.CompositeScore))
            {
                if (!string.IsNullOrEmpty(exchange) &&
                    !string.Equals(record.ExchangeId, exchange, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string key = SmartMoneyConfirmLogic.BuildSignalKey(record);
                result.Add(new SmartMoneySignalUiRow
                {
                    Symbol = record.Symbol,
                    Exchange = record.ExchangeId,
                    Direction = record.Direction,
                    CompositeScore = record.CompositeScore,
                    DivScore = record.DivScore,
                    FundingRate = record.FundingRate,
                    OiChange24hPct = record.OiChange24hPct,
                    ValidUntilUtc = record.ValidUntilUtc,
                    Status = ResolveStatus(
                        record,
                        nowUtc,
                        minCompositeScore,
                        bestKey,
                        key,
                        confirmState,
                        confirmRequired,
                        openSymbol)
                });
            }

            return result;
        }

        private static string ResolveStatus(
            SmartMoneySignalRecord record,
            DateTime nowUtc,
            decimal minCompositeScore,
            string bestKey,
            string rowKey,
            SmartMoneyConfirmState confirmState,
            int confirmRequired,
            string openSymbol)
        {
            if (!string.IsNullOrEmpty(openSymbol) &&
                string.Equals(record.Symbol, openSymbol, StringComparison.OrdinalIgnoreCase))
            {
                return "OPEN";
            }

            if (record.ValidUntilUtc.ToUniversalTime() <= nowUtc)
            {
                return "STALE";
            }

            if (record.CompositeScore < minCompositeScore)
            {
                return "LOW";
            }

            if (!string.IsNullOrEmpty(bestKey) &&
                string.Equals(rowKey, bestKey, StringComparison.Ordinal) &&
                confirmState != null &&
                string.Equals(confirmState.SignalKey, rowKey, StringComparison.Ordinal) &&
                confirmState.CycleCount > 0 &&
                confirmState.CycleCount < Math.Max(confirmRequired, 1))
            {
                return $"CONFIRM {confirmState.CycleCount}/{Math.Max(confirmRequired, 1)}";
            }

            if (!string.IsNullOrEmpty(bestKey) && string.Equals(rowKey, bestKey, StringComparison.Ordinal))
            {
                return "READY";
            }

            return "OK";
        }
    }

    public sealed class SmartMoneyTradeHistoryRow
    {
        public string UniqueComment { get; set; } = string.Empty;
        public string Symbol { get; set; } = string.Empty;
        public string ExchangeId { get; set; } = string.Empty;
        public string Direction { get; set; } = string.Empty;
        public DateTime OpenTimeUtc { get; set; }
        public DateTime CloseTimeUtc { get; set; }
        public decimal HoldMinutes { get; set; }
        public decimal Volume { get; set; }
        public decimal EntryPrice { get; set; }
        public decimal ExitPrice { get; set; }
        public decimal PnlPct { get; set; }
        public decimal PnlUsdt { get; set; }
        public decimal CompositeAtEntry { get; set; }
        public decimal DivAtEntry { get; set; }
        public decimal FundingAtEntry { get; set; }
        public string ExitReason { get; set; } = string.Empty;
        public bool IsPaper { get; set; }
    }

    public static class SmartMoneyTradeHistoryStore
    {
        public const string DefaultDirectory = @"Engine\Log\TradeHistory";
        public const string CsvFileName = "smart_money_trades.csv";

        private const string Header =
            "unique_comment,symbol,exchange,direction,open_time_utc,close_time_utc,hold_minutes,volume," +
            "entry_price,exit_price,pnl_pct,pnl_usdt,composite_at_entry,div_at_entry,funding_at_entry," +
            "exit_reason,is_paper";

        private static readonly object FileSync = new object();

        public static string BuildCsvPath(string directory = null) =>
            Path.Combine(directory ?? DefaultDirectory, CsvFileName);

        public static bool TryAppend(SmartMoneyTradeHistoryRow row, string directory = null)
        {
            if (row == null || string.IsNullOrWhiteSpace(row.UniqueComment))
            {
                return false;
            }

            string path = BuildCsvPath(directory);
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            lock (FileSync)
            {
                if (!File.Exists(path))
                {
                    File.WriteAllText(path, Header + Environment.NewLine, Encoding.UTF8);
                }

                if (ContainsClose(path, row.UniqueComment, row.CloseTimeUtc))
                {
                    return false;
                }

                File.AppendAllText(path, FormatRow(row) + Environment.NewLine, Encoding.UTF8);
            }

            return true;
        }

        public static bool TryParseFormattedRow(string line, out SmartMoneyTradeHistoryRow row) =>
            TryParseRow(line, out row);

        public static List<SmartMoneyTradeHistoryRow> ReadAll(string directory = null)
        {
            string path = BuildCsvPath(directory);
            var result = new List<SmartMoneyTradeHistoryRow>();
            if (!File.Exists(path))
            {
                return result;
            }

            string[] lines;
            lock (FileSync)
            {
                lines = File.ReadAllLines(path, Encoding.UTF8);
            }

            for (int i = 0; i < lines.Length; i++)
            {
                if (string.IsNullOrWhiteSpace(lines[i]) ||
                    lines[i].StartsWith("unique_comment", StringComparison.Ordinal))
                {
                    continue;
                }

                if (TryParseRow(lines[i], out SmartMoneyTradeHistoryRow row))
                {
                    result.Add(row);
                }
            }

            return result;
        }

        public static bool IsUniqueCommentArchived(string uniqueComment, string directory = null)
        {
            if (string.IsNullOrWhiteSpace(uniqueComment))
            {
                return false;
            }

            string path = BuildCsvPath(directory);
            if (!File.Exists(path))
            {
                return false;
            }

            lock (FileSync)
            {
                return ContainsFullClose(path, uniqueComment);
            }
        }

        public static bool IsPartialTp1Exit(string exitReason)
        {
            if (string.IsNullOrWhiteSpace(exitReason))
            {
                return false;
            }

            string text = exitReason.Trim().Trim('"');
            return text.StartsWith("TP1", StringComparison.OrdinalIgnoreCase);
        }

        public static string FormatRow(SmartMoneyTradeHistoryRow row)
        {
            return string.Join(",",
                row.UniqueComment,
                row.Symbol,
                row.ExchangeId,
                row.Direction,
                FormatIso(row.OpenTimeUtc),
                FormatIso(row.CloseTimeUtc),
                row.HoldMinutes.ToString(CultureInfo.InvariantCulture),
                row.Volume.ToString(CultureInfo.InvariantCulture),
                row.EntryPrice.ToString(CultureInfo.InvariantCulture),
                row.ExitPrice.ToString(CultureInfo.InvariantCulture),
                row.PnlPct.ToString(CultureInfo.InvariantCulture),
                row.PnlUsdt.ToString(CultureInfo.InvariantCulture),
                row.CompositeAtEntry.ToString(CultureInfo.InvariantCulture),
                row.DivAtEntry.ToString(CultureInfo.InvariantCulture),
                row.FundingAtEntry.ToString(CultureInfo.InvariantCulture),
                EscapeCsv(row.ExitReason),
                row.IsPaper ? "1" : "0");
        }

        private static bool TryParseRow(string line, out SmartMoneyTradeHistoryRow row)
        {
            row = null;
            if (string.IsNullOrWhiteSpace(line))
            {
                return false;
            }

            string[] parts = SplitCsvLine(line);
            if (parts.Length < 16)
            {
                return false;
            }

            row = new SmartMoneyTradeHistoryRow
            {
                UniqueComment = parts[0],
                Symbol = parts[1],
                ExchangeId = parts[2],
                Direction = parts[3],
                OpenTimeUtc = ParseDateTime(parts[4]) ?? DateTime.MinValue,
                CloseTimeUtc = ParseDateTime(parts[5]) ?? DateTime.MinValue,
                HoldMinutes = ParseDecimal(parts[6]),
                Volume = ParseDecimal(parts[7]),
                EntryPrice = ParseDecimal(parts[8]),
                ExitPrice = ParseDecimal(parts[9]),
                PnlPct = ParseDecimal(parts[10]),
                PnlUsdt = ParseDecimal(parts[11]),
                CompositeAtEntry = ParseDecimal(parts[12]),
                DivAtEntry = ParseDecimal(parts[13]),
                FundingAtEntry = ParseDecimal(parts[14]),
                ExitReason = parts[15],
                IsPaper = parts.Length > 16 && parts[16] == "1"
            };
            return !string.IsNullOrWhiteSpace(row.UniqueComment);
        }

        private static string[] SplitCsvLine(string line)
        {
            var parts = new List<string>();
            var sb = new StringBuilder();
            bool inQuotes = false;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (c == '"')
                {
                    if (inQuotes && i + 1 < line.Length && line[i + 1] == '"')
                    {
                        sb.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = !inQuotes;
                    }

                    continue;
                }

                if (c == ',' && !inQuotes)
                {
                    parts.Add(sb.ToString());
                    sb.Clear();
                    continue;
                }

                sb.Append(c);
            }

            parts.Add(sb.ToString());
            return parts.ToArray();
        }

        private static string EscapeCsv(string value)
        {
            string text = value ?? string.Empty;
            if (text.Contains(',') || text.Contains('"'))
            {
                return "\"" + text.Replace("\"", "\"\"") + "\"";
            }

            return text;
        }

        private static bool ContainsClose(string path, string uniqueComment, DateTime closeUtc)
        {
            string closeIso = FormatIso(closeUtc);
            foreach (string line in File.ReadAllLines(path, Encoding.UTF8))
            {
                if (string.IsNullOrWhiteSpace(line) ||
                    line.StartsWith("unique_comment", StringComparison.Ordinal))
                {
                    continue;
                }

                if (!TryParseRow(line, out SmartMoneyTradeHistoryRow existing) ||
                    !string.Equals(existing.UniqueComment, uniqueComment, StringComparison.Ordinal))
                {
                    continue;
                }

                if (string.Equals(FormatIso(existing.CloseTimeUtc), closeIso, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool ContainsFullClose(string path, string uniqueComment)
        {
            foreach (string line in File.ReadAllLines(path, Encoding.UTF8))
            {
                if (string.IsNullOrWhiteSpace(line) ||
                    line.StartsWith("unique_comment", StringComparison.Ordinal))
                {
                    continue;
                }

                if (!TryParseRow(line, out SmartMoneyTradeHistoryRow existing) ||
                    !string.Equals(existing.UniqueComment, uniqueComment, StringComparison.Ordinal))
                {
                    continue;
                }

                if (!IsPartialTp1Exit(existing.ExitReason))
                {
                    return true;
                }
            }

            return false;
        }

        private static decimal ParseDecimal(string value) =>
            decimal.TryParse(value, NumberStyles.Any, CultureInfo.InvariantCulture, out decimal result)
                ? result
                : 0m;

        private static DateTime? ParseDateTime(string value)
        {
            if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset dto))
            {
                return dto.UtcDateTime;
            }

            return null;
        }

        private static string FormatIso(DateTime dt) =>
            dt.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Live-строки в open-store: не OpenPaper; если журнала нет — только лог flatten.
    /// </summary>
    public static class SmartMoneyLiveOpenStoreLogic
    {
        public static bool ShouldSkipPaperRestore(bool isLive) => isLive;

        public static bool ShouldWarnFlattenOnExchange(
            bool isLive,
            bool alreadyInOpenSlots,
            bool foundInJournal) =>
            isLive && !alreadyInOpenSlots && !foundInJournal;

        /// <summary>
        /// Live: пустой RAM-снимок слотов не должен стирать open-store
        /// (вкладки ещё не поднялись / restore не успел). Paper: пусто = все закрыты.
        /// </summary>
        public static bool ShouldWipeStoreWhenPersistEmpty(bool paperMode) => paperMode;
    }

    /// <summary>
    /// Persist open paper position across executor restarts (cleared on close).
    /// </summary>
    public static class SmartMoneyOpenPositionStore
    {
        private static readonly object FileSync = new object();

        public static string BuildPath(string botInstanceName)
        {
            string safe = SanitizeBotName(botInstanceName);
            return Path.Combine(SmartMoneyTradeHistoryStore.DefaultDirectory, $"smart_money_open_{safe}.txt");
        }

        public static bool TrySave(SmartMoneyPaperPosition paper, decimal peakPnlPct, string botInstanceName)
        {
            if (paper == null || string.IsNullOrWhiteSpace(paper.UniqueComment) || string.IsNullOrWhiteSpace(botInstanceName))
            {
                return false;
            }

            var papers = new List<SmartMoneyPaperPosition>();
            var peaks = new List<decimal>();
            if (TryLoadAll(botInstanceName, out List<SmartMoneyPaperPosition> existing, out List<decimal> existingPeaks))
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

        public static bool TryLoad(
            string botInstanceName,
            out SmartMoneyPaperPosition paper,
            out decimal peakPnlPct)
        {
            if (TryLoadAll(botInstanceName, out List<SmartMoneyPaperPosition> papers, out List<decimal> peaks) &&
                papers.Count > 0)
            {
                paper = papers[0];
                peakPnlPct = peaks[0];
                return true;
            }

            paper = null;
            peakPnlPct = 0m;
            return false;
        }

        public static bool TryLoadAll(
            string botInstanceName,
            out List<SmartMoneyPaperPosition> papers,
            out List<decimal> peakPnlValues)
        {
            papers = new List<SmartMoneyPaperPosition>();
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

                if (TryParseLine(line, out SmartMoneyPaperPosition paper, out decimal peakPnl))
                {
                    papers.Add(paper);
                    peakPnlValues.Add(peakPnl);
                }
            }

            return papers.Count > 0;
        }

        public static bool TrySaveAll(
            IReadOnlyList<SmartMoneyPaperPosition> papers,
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
                SmartMoneyPaperPosition paper = papers[i];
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

            if (!TryLoadAll(botInstanceName, out List<SmartMoneyPaperPosition> papers, out List<decimal> peaks))
            {
                return;
            }

            var keepPapers = new List<SmartMoneyPaperPosition>();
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

        private static string FormatLine(SmartMoneyPaperPosition paper, decimal peakPnlPct)
        {
            SmartMoneySignalRecord signal = paper.EntrySignal ?? new SmartMoneySignalRecord();
            decimal initialVolume = paper.InitialVolume > 0m ? paper.InitialVolume : paper.Volume;
            return string.Join("|", new[]
            {
                paper.UniqueComment,
                paper.Symbol,
                paper.ExchangeId,
                paper.Direction == SmartMoneyDirection.Short ? "Short" : "Long",
                paper.EntryPrice.ToString(CultureInfo.InvariantCulture),
                paper.Volume.ToString(CultureInfo.InvariantCulture),
                FormatIso(paper.EntryUtc),
                paper.CompositeScoreAtEntry.ToString(CultureInfo.InvariantCulture),
                paper.DivScoreAtEntry.ToString(CultureInfo.InvariantCulture),
                signal.DivScore.ToString(CultureInfo.InvariantCulture),
                signal.LsRatioAccounts.ToString(CultureInfo.InvariantCulture),
                signal.LsRatioTop.ToString(CultureInfo.InvariantCulture),
                signal.FundingRate.ToString(CultureInfo.InvariantCulture),
                signal.OiChange24hPct.ToString(CultureInfo.InvariantCulture),
                signal.CompositeScore.ToString(CultureInfo.InvariantCulture),
                signal.MarkPrice.ToString(CultureInfo.InvariantCulture),
                FormatIso(signal.CreatedAt),
                FormatIso(signal.ValidUntilUtc),
                peakPnlPct.ToString(CultureInfo.InvariantCulture),
                paper.Tp1Done ? "1" : "0",
                initialVolume.ToString(CultureInfo.InvariantCulture),
                paper.VolBaseStopPct.ToString(CultureInfo.InvariantCulture),
                paper.TpRPct.ToString(CultureInfo.InvariantCulture),
                paper.ChopClockUtc == default ? string.Empty : FormatIso(paper.ChopClockUtc),
                paper.IsLive ? "1" : "0"
            });
        }

        private static bool TryParseLine(string line, out SmartMoneyPaperPosition paper, out decimal peakPnlPct)
        {
            paper = null;
            peakPnlPct = 0m;
            if (string.IsNullOrWhiteSpace(line))
            {
                return false;
            }

            string[] parts = line.Split('|');
            if (parts.Length < 19)
            {
                return false;
            }

            DateTime? entryUtc = ParseDateTime(parts[6]);
            DateTime? createdAt = ParseDateTime(parts[16]);
            DateTime? validUntil = ParseDateTime(parts[17]);
            if (!entryUtc.HasValue)
            {
                return false;
            }

            var signal = new SmartMoneySignalRecord
            {
                Symbol = parts[1],
                ExchangeId = parts[2],
                Direction = parts[3],
                DivScore = ParseDecimal(parts[9]),
                LsRatioAccounts = ParseDecimal(parts[10]),
                LsRatioTop = ParseDecimal(parts[11]),
                FundingRate = ParseDecimal(parts[12]),
                OiChange24hPct = ParseDecimal(parts[13]),
                CompositeScore = ParseDecimal(parts[14]),
                MarkPrice = ParseDecimal(parts[15]),
                CreatedAt = createdAt ?? entryUtc.Value,
                ValidUntilUtc = validUntil ?? entryUtc.Value.AddHours(1)
            };

            decimal volume = ParseDecimal(parts[5]);
            paper = new SmartMoneyPaperPosition
            {
                UniqueComment = parts[0],
                Symbol = parts[1],
                ExchangeId = parts[2],
                Direction = string.Equals(parts[3], "Short", StringComparison.OrdinalIgnoreCase)
                    ? SmartMoneyDirection.Short
                    : SmartMoneyDirection.Long,
                EntryPrice = ParseDecimal(parts[4]),
                Volume = volume,
                EntryUtc = entryUtc.Value,
                EntrySignal = signal,
                CompositeScoreAtEntry = ParseDecimal(parts[7]),
                DivScoreAtEntry = ParseDecimal(parts[8]),
                Tp1Done = parts.Length > 19 && parts[19] == "1",
                InitialVolume = parts.Length > 20 ? ParseDecimal(parts[20]) : volume,
                VolBaseStopPct = parts.Length > 21 ? ParseDecimal(parts[21]) : 0m,
                TpRPct = parts.Length > 22 ? ParseDecimal(parts[22]) : 0m,
                ChopClockUtc = parts.Length > 23 ? ParseDateTime(parts[23]) ?? default : default,
                IsLive = parts.Length > 24 && parts[24] == "1"
            };
            if (paper.InitialVolume <= 0m)
            {
                paper.InitialVolume = volume;
            }

            peakPnlPct = ParseDecimal(parts[18]);
            return paper.EntryPrice > 0m && !string.IsNullOrWhiteSpace(paper.Symbol);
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

        private static string SanitizeBotName(string botInstanceName)
        {
            foreach (char c in Path.GetInvalidFileNameChars())
            {
                botInstanceName = botInstanceName.Replace(c, '_');
            }

            return botInstanceName.Trim();
        }

        private static decimal ParseDecimal(string value) =>
            decimal.TryParse(value, NumberStyles.Any, CultureInfo.InvariantCulture, out decimal result)
                ? result
                : 0m;

        private static DateTime? ParseDateTime(string value)
        {
            if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset dto))
            {
                return dto.UtcDateTime;
            }

            return null;
        }

        private static string FormatIso(DateTime dt) =>
            dt.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Persist reentry cooldown across executor restarts (same directory as paper store).
    /// DeleteBot clears the in-memory map; the file stays so the next start reloads it.
    /// </summary>
    public static class SmartMoneyReentryStore
    {
        private static readonly object FileSync = new object();

        public static string BuildPath(string botInstanceName)
        {
            string safe = SanitizeBotName(botInstanceName);
            return Path.Combine(SmartMoneyTradeHistoryStore.DefaultDirectory, $"smart_money_reentry_{safe}.txt");
        }

        public static bool TryLoad(IDictionary<string, DateTime> target, string botInstanceName)
        {
            if (target == null || string.IsNullOrWhiteSpace(botInstanceName))
            {
                return false;
            }

            string path = BuildPath(botInstanceName);
            if (!File.Exists(path))
            {
                return false;
            }

            try
            {
                string[] lines;
                lock (FileSync)
                {
                    lines = File.ReadAllLines(path, Encoding.UTF8);
                }

                DateTime nowUtc = DateTime.UtcNow;
                foreach (string line in lines)
                {
                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue;
                    }

                    int sep = line.IndexOf('|');
                    if (sep <= 0 || sep >= line.Length - 1)
                    {
                        continue;
                    }

                    string key = line.Substring(0, sep).Trim();
                    string iso = line.Substring(sep + 1).Trim();
                    if (string.IsNullOrEmpty(key) ||
                        !DateTimeOffset.TryParse(
                            iso,
                            CultureInfo.InvariantCulture,
                            DateTimeStyles.AssumeUniversal,
                            out DateTimeOffset dto))
                    {
                        continue;
                    }

                    DateTime untilUtc = dto.UtcDateTime;
                    if (untilUtc <= nowUtc)
                    {
                        continue;
                    }

                    target[key] = untilUtc;
                }

                return true;
            }
            catch
            {
                return false;
            }
        }

        public static bool TrySave(IReadOnlyDictionary<string, DateTime> blockedUntilByKey, string botInstanceName)
        {
            if (string.IsNullOrWhiteSpace(botInstanceName))
            {
                return false;
            }

            var lines = new List<string>();
            DateTime nowUtc = DateTime.UtcNow;
            if (blockedUntilByKey != null)
            {
                foreach (KeyValuePair<string, DateTime> kvp in blockedUntilByKey)
                {
                    if (string.IsNullOrWhiteSpace(kvp.Key) || kvp.Value <= nowUtc)
                    {
                        continue;
                    }

                    lines.Add(kvp.Key + "|" + FormatIso(kvp.Value));
                }
            }

            if (lines.Count == 0)
            {
                TryClear(botInstanceName);
                return true;
            }

            string path = BuildPath(botInstanceName);
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            try
            {
                lock (FileSync)
                {
                    File.WriteAllLines(path, lines, Encoding.UTF8);
                }

                return true;
            }
            catch
            {
                return false;
            }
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

        private static string SanitizeBotName(string botInstanceName)
        {
            foreach (char c in Path.GetInvalidFileNameChars())
            {
                botInstanceName = botInstanceName.Replace(c, '_');
            }

            return botInstanceName.Trim();
        }

        private static string FormatIso(DateTime dt) =>
            dt.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    }

    public static class SmartMoneyTradeArchiver
    {
        public static SmartMoneyTradeHistoryRow BuildCloseRow(
            string uniqueComment,
            SmartMoneyDirection direction,
            string symbol,
            string exchangeId,
            decimal entryPrice,
            decimal exitPrice,
            decimal volume,
            DateTime entryUtc,
            DateTime closeUtc,
            SmartMoneySignalRecord entrySignal,
            string exitReason,
            bool isPaper)
        {
            decimal pnlPct = SmartMoneyPnlLogic.CalculatePnlPct(direction, entryPrice, exitPrice);
            decimal pnlUsdt = SmartMoneyPnlLogic.CalculatePnlUsdt(direction, entryPrice, exitPrice, volume);
            double holdMin = Math.Max(0d, (closeUtc - entryUtc).TotalMinutes);

            return new SmartMoneyTradeHistoryRow
            {
                UniqueComment = uniqueComment ?? string.Empty,
                Symbol = symbol ?? string.Empty,
                ExchangeId = exchangeId ?? string.Empty,
                Direction = direction == SmartMoneyDirection.Short ? "Short" : "Long",
                OpenTimeUtc = entryUtc,
                CloseTimeUtc = closeUtc,
                HoldMinutes = (decimal)holdMin,
                Volume = volume,
                EntryPrice = entryPrice,
                ExitPrice = exitPrice,
                PnlPct = pnlPct,
                PnlUsdt = pnlUsdt,
                CompositeAtEntry = entrySignal?.CompositeScore ?? 0m,
                DivAtEntry = entrySignal?.DivScore ?? 0m,
                FundingAtEntry = entrySignal?.FundingRate ?? 0m,
                ExitReason = exitReason ?? string.Empty,
                IsPaper = isPaper
            };
        }

        public static bool TryArchiveClose(SmartMoneyTradeHistoryRow row)
        {
            return SmartMoneyTradeHistoryStore.TryAppend(row);
        }
    }

    public static class SmartMoneyTelegramMessages
    {
        public static string FormatPaperOpened(
            string symbol,
            string exchangeId,
            string side,
            decimal compositeScore,
            decimal divScore)
        {
            return
                "📋 Smart Money [PAPER] OPEN\n" +
                $"Symbol: {symbol}\n" +
                $"Exchange: {exchangeId}\n" +
                $"Side: {side}\n" +
                $"Score: {compositeScore:F2} div: {divScore:F2}";
        }

        public static string FormatPaperClosed(SmartMoneyTradeHistoryRow row)
        {
            if (row == null)
            {
                return string.Empty;
            }

            string pnlSign = row.PnlPct >= 0m ? "+" : string.Empty;
            return
                "📋 Smart Money [PAPER] CLOSED\n" +
                $"Symbol: {row.Symbol}\n" +
                $"Exchange: {row.ExchangeId}\n" +
                $"Side: {row.Direction}\n" +
                $"Entry: {row.EntryPrice.ToString(CultureInfo.InvariantCulture)} → " +
                $"Exit: {row.ExitPrice.ToString(CultureInfo.InvariantCulture)}\n" +
                $"PnL: {pnlSign}{row.PnlPct:F2}% ({pnlSign}{row.PnlUsdt:F2} USDT)\n" +
                $"Reason: {row.ExitReason}\n" +
                $"Hold: {row.HoldMinutes:F0} min";
        }

        public static string FormatLiveOpened(
            string symbol,
            string exchangeId,
            string side,
            decimal compositeScore,
            decimal divScore)
        {
            return
                "⚡ Smart Money [LIVE] OPEN\n" +
                $"Symbol: {symbol}\n" +
                $"Exchange: {exchangeId}\n" +
                $"Side: {side}\n" +
                $"Score: {compositeScore:F2} div: {divScore:F2}";
        }

        public static string FormatLiveClosed(string symbol, string exitReason)
        {
            return
                "🔻 Smart Money [LIVE] CLOSED\n" +
                $"Symbol: {symbol}\n" +
                $"Reason: {exitReason}";
        }

        public static string FormatEntryBlocked(string symbol, string reason)
        {
            return
                "⛔ Smart Money entry blocked\n" +
                $"Symbol: {symbol}\n" +
                $"Reason: {reason}";
        }

        public static string FormatConfirmProgress(int cycles, int required)
        {
            return $"⏳ SmartMoney confirm {cycles}/{required}";
        }
    }

    public enum SmartMoneyTelegramEventKind
    {
        PaperOpen,
        PaperClose,
        LiveOpen,
        LiveClose,
        EntryBlocked,
        ConfirmProgress,
        SystemInfo
    }

    public static class SmartMoneyTelegramLevels
    {
        public const string Off = "Off";
        public const string PaperCloseOnly = "Paper Close";
        public const string PaperTrades = "Paper Open+Close";
        public const string AllTrades = "All Trades";
        public const string AllEvents = "All Events";

        public static readonly string[] PrimaryLevels =
        {
            PaperCloseOnly,
            PaperTrades,
            AllTrades,
            AllEvents
        };

        public static readonly string[] WithOff =
        {
            Off,
            PaperCloseOnly,
            PaperTrades,
            AllTrades,
            AllEvents
        };

        public static bool ShouldNotify(string level, SmartMoneyTelegramEventKind kind)
        {
            switch (level ?? Off)
            {
                case Off:
                    return false;
                case PaperCloseOnly:
                    return kind == SmartMoneyTelegramEventKind.PaperClose;
                case PaperTrades:
                    return kind == SmartMoneyTelegramEventKind.PaperOpen
                        || kind == SmartMoneyTelegramEventKind.PaperClose;
                case AllTrades:
                    return kind == SmartMoneyTelegramEventKind.PaperOpen
                        || kind == SmartMoneyTelegramEventKind.PaperClose
                        || kind == SmartMoneyTelegramEventKind.LiveOpen
                        || kind == SmartMoneyTelegramEventKind.LiveClose;
                case AllEvents:
                default:
                    return true;
            }
        }
    }

    public sealed class SmartMoneyTelegramRecipientConfig
    {
        public string ChatId { get; set; } = string.Empty;
        public string Level { get; set; } = SmartMoneyTelegramLevels.Off;

        public bool IsActive =>
            !string.IsNullOrWhiteSpace(ChatId)
            && !string.Equals(Level, SmartMoneyTelegramLevels.Off, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Отдельный Telegram Smart Money: основной chat + доп. получатели, фильтр по типу события.
    /// </summary>
    public sealed class SmartMoneyTelegramNotifier : IDisposable
    {
        private readonly ConcurrentQueue<string> _queue = new ConcurrentQueue<string>();
        private readonly object _sync = new object();
        private readonly HttpClient _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };

        private volatile bool _enabled;
        private volatile bool _disposed;
        private string _botToken = string.Empty;
        private SmartMoneyTelegramRecipientConfig[] _recipients = Array.Empty<SmartMoneyTelegramRecipientConfig>();
        private Thread _worker;

        private const int SendMaxRetries = 3;
        private const int SendMinIntervalMs = 1100;
        private DateTime _lastSendUtc = DateTime.MinValue;

        public void Configure(
            bool enabled,
            string botToken,
            string primaryChatId,
            string primaryLevel,
            IReadOnlyList<SmartMoneyTelegramRecipientConfig> extraRecipients)
        {
            _enabled = enabled;
            _botToken = botToken?.Trim() ?? string.Empty;

            var list = new List<SmartMoneyTelegramRecipientConfig>();
            if (!string.IsNullOrWhiteSpace(primaryChatId))
            {
                list.Add(new SmartMoneyTelegramRecipientConfig
                {
                    ChatId = primaryChatId.Trim(),
                    Level = primaryLevel ?? SmartMoneyTelegramLevels.PaperCloseOnly
                });
            }

            if (extraRecipients != null)
            {
                foreach (SmartMoneyTelegramRecipientConfig extra in extraRecipients)
                {
                    if (extra != null && extra.IsActive)
                    {
                        list.Add(new SmartMoneyTelegramRecipientConfig
                        {
                            ChatId = extra.ChatId.Trim(),
                            Level = extra.Level ?? SmartMoneyTelegramLevels.Off
                        });
                    }
                }
            }

            _recipients = list.ToArray();
        }

        public void Send(SmartMoneyTelegramEventKind kind, string message)
        {
            if (!_enabled || _disposed || string.IsNullOrWhiteSpace(message) || _botToken.Length == 0)
            {
                return;
            }

            SmartMoneyTelegramRecipientConfig[] recipients = _recipients;
            if (recipients.Length == 0)
            {
                return;
            }

            bool enqueued = false;
            foreach (SmartMoneyTelegramRecipientConfig recipient in recipients)
            {
                if (!SmartMoneyTelegramLevels.ShouldNotify(recipient.Level, kind))
                {
                    continue;
                }

                _queue.Enqueue($"{recipient.ChatId}\t{message}");
                enqueued = true;
            }

            if (enqueued)
            {
                EnsureWorker();
            }
        }

        public void Dispose()
        {
            _disposed = true;
            Thread worker = _worker;
            if (worker != null && worker.IsAlive)
            {
                try
                {
                    worker.Join(TimeSpan.FromSeconds(2));
                }
                catch
                {
                    // ignored
                }
            }

            _httpClient.Dispose();
        }

        private void EnsureWorker()
        {
            if (_worker != null || _disposed)
            {
                return;
            }

            lock (_sync)
            {
                if (_worker != null || _disposed)
                {
                    return;
                }

                _worker = new Thread(Pump)
                {
                    IsBackground = true,
                    Name = "SmartMoneyTelegramNotifier"
                };
                _worker.Start();
            }
        }

        private void Pump()
        {
            while (!_disposed)
            {
                if (!_queue.TryDequeue(out string item))
                {
                    Thread.Sleep(50);
                    continue;
                }

                int tab = item.IndexOf('\t');
                if (tab <= 0)
                {
                    continue;
                }

                string chatId = item.Substring(0, tab);
                string text = item.Substring(tab + 1);
                SendNow(chatId, text);
            }
        }

        private void SendNow(string chatId, string text)
        {
            string token = _botToken;
            if (token.Length == 0 || string.IsNullOrWhiteSpace(chatId))
            {
                return;
            }

            try
            {
                TimeSpan elapsed = DateTime.UtcNow - _lastSendUtc;
                if (elapsed.TotalMilliseconds < SendMinIntervalMs)
                {
                    Thread.Sleep(SendMinIntervalMs - (int)elapsed.TotalMilliseconds);
                }

                string url = $"https://api.telegram.org/bot{token}/sendMessage" +
                             $"?chat_id={Uri.EscapeDataString(chatId)}" +
                             $"&text={Uri.EscapeDataString(text)}" +
                             $"&disable_web_page_preview=true";

                for (int attempt = 0; attempt <= SendMaxRetries; attempt++)
                {
                    HttpResponseMessage response = _httpClient.GetAsync(url).Result;
                    _lastSendUtc = DateTime.UtcNow;

                    if (response.IsSuccessStatusCode)
                    {
                        _ = response.Content.ReadAsStringAsync().Result;
                        return;
                    }

                    if ((int)response.StatusCode == 429)
                    {
                        int retryAfter = 5;
                        if (response.Headers.RetryAfter?.Delta != null)
                        {
                            retryAfter = (int)response.Headers.RetryAfter.Delta.Value.TotalSeconds + 1;
                        }

                        Thread.Sleep(retryAfter * 1000);
                        continue;
                    }

                    _ = response.Content.ReadAsStringAsync().Result;
                    return;
                }
            }
            catch
            {
                // Сетевые ошибки TG не должны влиять на торговлю.
            }
        }
    }

    public sealed class SmartMoneyPnlReportDeal
    {
        public bool IsOpen { get; set; }
        public string UniqueComment { get; set; } = string.Empty;
        public string Symbol { get; set; } = string.Empty;
        public string ExchangeId { get; set; } = string.Empty;
        public string Direction { get; set; } = string.Empty;
        public DateTime OpenTimeUtc { get; set; }
        public DateTime? CloseTimeUtc { get; set; }
        public double HoldMinutes { get; set; }
        public decimal Volume { get; set; }
        public decimal EntryPrice { get; set; }
        public decimal ExitPrice { get; set; }
        public decimal PnlPct { get; set; }
        public decimal PnlUsdt { get; set; }
        public decimal CompositeAtEntry { get; set; }
        public string ExitReason { get; set; } = string.Empty;
        public bool IsPaper { get; set; }
    }

    public sealed class SmartMoneyPnlReportSummary
    {
        public int TotalDeals { get; set; }
        public int OpenDeals { get; set; }
        public int ClosedDeals { get; set; }
        public int WinningDeals { get; set; }
        public decimal WinRatePercent { get; set; }
        public decimal TotalPnlUsdt { get; set; }
        public decimal AveragePnlPct { get; set; }
        public double AverageHoldMinutes { get; set; }
    }

    public sealed class SmartMoneyPnlReportResult
    {
        public List<SmartMoneyPnlReportDeal> Deals { get; set; } = new List<SmartMoneyPnlReportDeal>();
        public SmartMoneyPnlReportSummary Summary { get; set; } = new SmartMoneyPnlReportSummary();
    }

    public sealed class SmartMoneyPnlOpenDealSnapshot
    {
        public string UniqueComment { get; set; } = string.Empty;
        public string Symbol { get; set; } = string.Empty;
        public string ExchangeId { get; set; } = string.Empty;
        public string Direction { get; set; } = string.Empty;
        public DateTime OpenTimeUtc { get; set; }
        public decimal Volume { get; set; }
        public decimal EntryPrice { get; set; }
        public decimal MarkPrice { get; set; }
        public decimal CompositeAtEntry { get; set; }
        public bool IsPaper { get; set; }
    }

    public static class SmartMoneyPnlReportCollector
    {
        public static SmartMoneyPnlReportResult Build(
            IReadOnlyList<SmartMoneyTradeHistoryRow> history,
            SmartMoneyPnlOpenDealSnapshot openDeal = null)
        {
            return Build(history, openDeal != null ? new[] { openDeal } : null);
        }

        public static SmartMoneyPnlReportResult Build(
            IReadOnlyList<SmartMoneyTradeHistoryRow> history,
            IReadOnlyList<SmartMoneyPnlOpenDealSnapshot> openDeals)
        {
            var result = new SmartMoneyPnlReportResult();
            var deals = new List<SmartMoneyPnlReportDeal>();

            foreach (SmartMoneyTradeHistoryRow row in history ?? Array.Empty<SmartMoneyTradeHistoryRow>())
            {
                deals.Add(new SmartMoneyPnlReportDeal
                {
                    IsOpen = false,
                    UniqueComment = row.UniqueComment,
                    Symbol = row.Symbol,
                    ExchangeId = row.ExchangeId,
                    Direction = row.Direction,
                    OpenTimeUtc = row.OpenTimeUtc,
                    CloseTimeUtc = row.CloseTimeUtc,
                    HoldMinutes = (double)row.HoldMinutes,
                    Volume = row.Volume,
                    EntryPrice = row.EntryPrice,
                    ExitPrice = row.ExitPrice,
                    PnlPct = row.PnlPct,
                    PnlUsdt = row.PnlUsdt,
                    CompositeAtEntry = row.CompositeAtEntry,
                    ExitReason = row.ExitReason,
                    IsPaper = row.IsPaper
                });
            }

            foreach (SmartMoneyPnlOpenDealSnapshot openDeal in openDeals ?? Array.Empty<SmartMoneyPnlOpenDealSnapshot>())
            {
                if (openDeal == null)
                {
                    continue;
                }

                SmartMoneyDirection dir = string.Equals(openDeal.Direction, "Short", StringComparison.OrdinalIgnoreCase)
                    ? SmartMoneyDirection.Short
                    : SmartMoneyDirection.Long;
                decimal mark = openDeal.MarkPrice > 0m ? openDeal.MarkPrice : openDeal.EntryPrice;
                deals.Add(new SmartMoneyPnlReportDeal
                {
                    IsOpen = true,
                    UniqueComment = openDeal.UniqueComment,
                    Symbol = openDeal.Symbol,
                    ExchangeId = openDeal.ExchangeId,
                    Direction = openDeal.Direction,
                    OpenTimeUtc = openDeal.OpenTimeUtc,
                    HoldMinutes = (DateTime.UtcNow - openDeal.OpenTimeUtc).TotalMinutes,
                    Volume = openDeal.Volume,
                    EntryPrice = openDeal.EntryPrice,
                    ExitPrice = mark,
                    PnlPct = SmartMoneyPnlLogic.CalculatePnlPct(dir, openDeal.EntryPrice, mark),
                    PnlUsdt = SmartMoneyPnlLogic.CalculatePnlUsdt(dir, openDeal.EntryPrice, mark, openDeal.Volume),
                    CompositeAtEntry = openDeal.CompositeAtEntry,
                    ExitReason = "open",
                    IsPaper = openDeal.IsPaper
                });
            }

            result.Deals = deals
                .OrderByDescending(d => d.CloseTimeUtc ?? DateTime.MaxValue)
                .ThenByDescending(d => d.OpenTimeUtc)
                .ToList();
            result.Summary = BuildSummary(result.Deals);
            return result;
        }

        private static SmartMoneyPnlReportSummary BuildSummary(IReadOnlyList<SmartMoneyPnlReportDeal> deals)
        {
            var summary = new SmartMoneyPnlReportSummary();
            if (deals == null || deals.Count == 0)
            {
                return summary;
            }

            var closed = deals.Where(d => !d.IsOpen).ToList();
            var open = deals.Where(d => d.IsOpen).ToList();
            summary.TotalDeals = deals.Count;
            summary.OpenDeals = open.Count;
            summary.ClosedDeals = closed.Count;
            summary.WinningDeals = closed.Count(d => d.PnlUsdt > 0m);
            summary.WinRatePercent = closed.Count > 0
                ? (decimal)summary.WinningDeals / closed.Count * 100m
                : 0m;
            summary.TotalPnlUsdt = deals.Sum(d => d.PnlUsdt);
            summary.AveragePnlPct = closed.Count > 0 ? closed.Average(d => d.PnlPct) : 0m;
            summary.AverageHoldMinutes = closed.Count > 0 ? closed.Average(d => d.HoldMinutes) : 0d;
            return summary;
        }
    }
}
