/*
 * Pump/Dump Leading Signals — чистая логика опережающих паттернов на perp.
 * Источники метрик: FundingMetricsRow / REST (FundingRestFetcher, ExchangeMarketMetricsFetcher).
 * FundingRate — raw доля (как REST), не OsEngine ×100.
 */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OsEngine.Robots.Arbitrage.FundingSignals;

namespace OsEngine.Robots.Arbitrage
{
    public static class PumpDumpLeadingSignalVersion
    {
        public const string Version = "0.5.5";
        public const string ScannerVersion = "0.4.6";
        public const string ExecutorVersion = "0.5.5";
        public const string ModuleName = "PumpDumpLeadingSignal";
        public const string ScannerBotName = "PumpDumpLeadingScannerBot";
        public const string ExecutorBotName = "PumpDumpLeadingExecutorBot";
    }

    /// <summary>
    /// CSV-сигнал для executor. Схема: pump_dump_signals.csv
    /// </summary>
    public sealed class PumpDumpSignalRecord
    {
        public string Symbol { get; set; } = string.Empty;
        public string ExchangeId { get; set; } = string.Empty;
        public string Bias { get; set; } = string.Empty;
        public string Direction { get; set; } = string.Empty;
        public string Pattern { get; set; } = string.Empty;
        public decimal CompositeScore { get; set; }
        public decimal DivScore { get; set; }
        public decimal FundingRate { get; set; }
        public decimal OiChange24hPct { get; set; }
        public decimal LsRatioAccounts { get; set; }
        public decimal LsRatioTop { get; set; }
        public decimal MarkPrice { get; set; }
        public decimal VolumeSpikeRatio { get; set; } = 1m;
        public decimal PriceChangePct { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public DateTime ValidUntilUtc { get; set; }
    }

    public enum PumpDumpBias
    {
        None = 0,
        PumpLeading = 1,
        DumpLeading = 2,
        WeakMove = 3
    }

    public enum PumpDumpPatternKind
    {
        None = 0,
        /// <summary>OI↑ + funding&lt;0 + crowded shorts (L/S accounts низкий) → short squeeze / pump.</summary>
        ShortSqueezeSetup = 1,
        /// <summary>OI↑ + funding&gt;0 + crowded longs → long liquidation / dump.</summary>
        LongCrowdingSetup = 2,
        /// <summary>Цена слабо растёт/стоит, OI↑, funding экстремально+, volume spike → distribution.</summary>
        DistributionSetup = 3,
        /// <summary>Цена↑ при OI↓ / volume↓ — слабый pump (ловушка).</summary>
        WeakPumpTrap = 4,
        /// <summary>Цена↓ при OI↓ — covering / exhaustion, не свежий dump-тренд.</summary>
        WeakDumpCover = 5,
        /// <summary>Retail L/S accounts vs top: smart money против толпы (усиление сигнала).</summary>
        SmartMoneyConfirm = 6
    }

    /// <summary>
    /// Снимок метрик на момент t0. PriceChangePct / VolumeSpikeRatio — за окно исследования (напр. 1h/4h).
    /// </summary>
    public sealed class PumpDumpMetricsSnapshot
    {
        public string Symbol { get; set; } = string.Empty;
        public string ExchangeId { get; set; } = string.Empty;
        public decimal MarkPrice { get; set; }
        /// <summary>Raw funding rate (например 0.0005 = 0.05%).</summary>
        public decimal FundingRate { get; set; }
        public decimal OpenInterest { get; set; }
        public decimal Volume24h { get; set; }
        public decimal? OiChangePct { get; set; }
        public decimal LsRatioAccounts { get; set; }
        public decimal LsRatioTop { get; set; }
        /// <summary>Изменение mark/цены за окно наблюдения, %.</summary>
        public decimal PriceChangePct { get; set; }
        /// <summary>Volume_window / Volume_baseline; 1 = норма, &gt;1.5 = всплеск.</summary>
        public decimal VolumeSpikeRatio { get; set; } = 1m;
        public DateTime ObservedAtUtc { get; set; }
    }

    public sealed class PumpDumpPatternConfig
    {
        // Looser paper defaults (2026-07-28): scanner почти всегда 0 сигналов при 0.45/5%/1.8.
        public decimal MinOiChangePct { get; set; } = 3m;
        public decimal ExtremeFundingAbs { get; set; } = 0.0004m;
        public decimal CrowdedLongLsAccounts { get; set; } = 1.6m;
        public decimal CrowdedShortLsAccounts { get; set; } = 0.75m;
        public decimal FlatPriceAbsPct { get; set; } = 2.0m;
        public decimal MinVolumeSpikeRatio { get; set; } = 1.3m;
        public decimal WeakMoveOiDropPct { get; set; } = -3m;
        public decimal MinOpenInterestUsdt { get; set; } = 5_000_000m;
        public decimal SmartMoneyDivMin { get; set; } = 0.12m;
        public decimal WeightOi { get; set; } = 0.30m;
        public decimal WeightFunding { get; set; } = 0.30m;
        public decimal WeightLs { get; set; } = 0.25m;
        public decimal WeightVolume { get; set; } = 0.15m;
        public decimal MinCompositeScore { get; set; } = 0.35m;
        public int SignalTtlMinutes { get; set; } = 90;
    }

    public sealed class PumpDumpSignalResult
    {
        public PumpDumpBias Bias { get; set; }
        public PumpDumpPatternKind PrimaryPattern { get; set; }
        public IReadOnlyList<PumpDumpPatternKind> MatchedPatterns { get; set; } = Array.Empty<PumpDumpPatternKind>();
        public decimal CompositeScore { get; set; }
        public decimal DivScore { get; set; }
        public string Reason { get; set; } = string.Empty;
        public bool IsTradeable => Bias is PumpDumpBias.PumpLeading or PumpDumpBias.DumpLeading && CompositeScore > 0m;
    }

    public sealed class PumpDumpEventStudyRow
    {
        public PumpDumpMetricsSnapshot Snapshot { get; set; }
        public PumpDumpSignalResult Signal { get; set; }
        /// <summary>Доходность forward-окна после сигнала, % (для калибровки).</summary>
        public decimal ForwardReturnPct { get; set; }
        public bool LabelHit { get; set; }
    }

    public static class PumpDumpMetricsMapper
    {
        public static PumpDumpMetricsSnapshot FromFundingRow(
            FundingMetricsRow row,
            decimal priceChangePct = 0m,
            decimal volumeSpikeRatio = 1m,
            DateTime? observedAtUtc = null)
        {
            if (row == null)
            {
                return null;
            }

            return new PumpDumpMetricsSnapshot
            {
                Symbol = row.Symbol ?? string.Empty,
                ExchangeId = row.ExchangeId ?? string.Empty,
                MarkPrice = row.MarkPrice,
                FundingRate = row.FundingRate,
                OpenInterest = row.OpenInterest,
                Volume24h = row.Volume24h,
                OiChangePct = row.OiChange24hPct,
                LsRatioAccounts = row.LsRatioAccounts,
                LsRatioTop = row.LsRatioTop,
                PriceChangePct = priceChangePct,
                VolumeSpikeRatio = volumeSpikeRatio <= 0m ? 1m : volumeSpikeRatio,
                ObservedAtUtc = (observedAtUtc ?? DateTime.UtcNow).ToUniversalTime()
            };
        }
    }

    public static class PumpDumpLeadingSignalLogic
    {
        public static decimal CalculateDivScore(decimal lsTop, decimal lsAccounts)
        {
            if (lsTop <= 0m || lsAccounts <= 0m)
            {
                return 0m;
            }

            return (decimal)(Math.Log((double)lsTop) - Math.Log((double)lsAccounts));
        }

        public static bool HasMinLiquidity(PumpDumpMetricsSnapshot snap, PumpDumpPatternConfig config)
        {
            if (snap == null || config == null)
            {
                return false;
            }

            decimal oiUsdt = snap.OpenInterest * snap.MarkPrice;
            return oiUsdt >= config.MinOpenInterestUsdt;
        }

        public static List<PumpDumpPatternKind> DetectPatterns(
            PumpDumpMetricsSnapshot snap,
            PumpDumpPatternConfig config)
        {
            var matched = new List<PumpDumpPatternKind>();
            if (snap == null || config == null)
            {
                return matched;
            }

            decimal oiChg = snap.OiChangePct ?? 0m;
            bool oiRising = oiChg >= config.MinOiChangePct;
            bool oiFalling = oiChg <= config.WeakMoveOiDropPct;
            bool fundingNegExtreme = snap.FundingRate <= -config.ExtremeFundingAbs;
            bool fundingPosExtreme = snap.FundingRate >= config.ExtremeFundingAbs;
            bool crowdedShorts = snap.LsRatioAccounts > 0m && snap.LsRatioAccounts <= config.CrowdedShortLsAccounts;
            bool crowdedLongs = snap.LsRatioAccounts >= config.CrowdedLongLsAccounts;
            bool priceFlat = Math.Abs(snap.PriceChangePct) <= config.FlatPriceAbsPct;
            bool priceUp = snap.PriceChangePct > config.FlatPriceAbsPct;
            bool priceDown = snap.PriceChangePct < -config.FlatPriceAbsPct;
            bool volSpike = snap.VolumeSpikeRatio >= config.MinVolumeSpikeRatio;

            if (oiRising && fundingNegExtreme && crowdedShorts)
            {
                matched.Add(PumpDumpPatternKind.ShortSqueezeSetup);
            }

            if (oiRising && fundingPosExtreme && crowdedLongs)
            {
                matched.Add(PumpDumpPatternKind.LongCrowdingSetup);
            }

            if (oiRising && fundingPosExtreme && (priceFlat || priceUp) && volSpike)
            {
                matched.Add(PumpDumpPatternKind.DistributionSetup);
            }

            if (priceUp && oiFalling)
            {
                matched.Add(PumpDumpPatternKind.WeakPumpTrap);
            }

            if (priceDown && oiFalling)
            {
                matched.Add(PumpDumpPatternKind.WeakDumpCover);
            }

            decimal div = CalculateDivScore(snap.LsRatioTop, snap.LsRatioAccounts);
            if (Math.Abs(div) >= config.SmartMoneyDivMin &&
                snap.LsRatioTop > 0m &&
                snap.LsRatioAccounts > 0m)
            {
                matched.Add(PumpDumpPatternKind.SmartMoneyConfirm);
            }

            return matched;
        }

        public static PumpDumpBias ResolveBias(IReadOnlyList<PumpDumpPatternKind> patterns)
        {
            if (patterns == null || patterns.Count == 0)
            {
                return PumpDumpBias.None;
            }

            bool hasSqueeze = patterns.Contains(PumpDumpPatternKind.ShortSqueezeSetup);
            bool hasLongCrowd = patterns.Contains(PumpDumpPatternKind.LongCrowdingSetup);
            bool hasDist = patterns.Contains(PumpDumpPatternKind.DistributionSetup);
            bool hasWeakPump = patterns.Contains(PumpDumpPatternKind.WeakPumpTrap);
            bool hasWeakDump = patterns.Contains(PumpDumpPatternKind.WeakDumpCover);

            if (hasWeakPump && !hasSqueeze)
            {
                return PumpDumpBias.WeakMove;
            }

            if (hasWeakDump && !hasLongCrowd && !hasDist)
            {
                return PumpDumpBias.WeakMove;
            }

            if (hasSqueeze && !hasLongCrowd && !hasDist)
            {
                return PumpDumpBias.PumpLeading;
            }

            if ((hasLongCrowd || hasDist) && !hasSqueeze)
            {
                return PumpDumpBias.DumpLeading;
            }

            if (hasSqueeze && (hasLongCrowd || hasDist))
            {
                return PumpDumpBias.None;
            }

            return PumpDumpBias.None;
        }

        public static PumpDumpPatternKind ResolvePrimary(IReadOnlyList<PumpDumpPatternKind> patterns, PumpDumpBias bias)
        {
            if (patterns == null || patterns.Count == 0 || bias == PumpDumpBias.None)
            {
                return PumpDumpPatternKind.None;
            }

            if (bias == PumpDumpBias.PumpLeading && patterns.Contains(PumpDumpPatternKind.ShortSqueezeSetup))
            {
                return PumpDumpPatternKind.ShortSqueezeSetup;
            }

            if (bias == PumpDumpBias.DumpLeading)
            {
                if (patterns.Contains(PumpDumpPatternKind.LongCrowdingSetup))
                {
                    return PumpDumpPatternKind.LongCrowdingSetup;
                }

                if (patterns.Contains(PumpDumpPatternKind.DistributionSetup))
                {
                    return PumpDumpPatternKind.DistributionSetup;
                }
            }

            if (bias == PumpDumpBias.WeakMove)
            {
                if (patterns.Contains(PumpDumpPatternKind.WeakPumpTrap))
                {
                    return PumpDumpPatternKind.WeakPumpTrap;
                }

                if (patterns.Contains(PumpDumpPatternKind.WeakDumpCover))
                {
                    return PumpDumpPatternKind.WeakDumpCover;
                }
            }

            return patterns[0];
        }

        public static decimal CalculateCompositeScore(
            PumpDumpMetricsSnapshot snap,
            PumpDumpBias bias,
            IReadOnlyList<PumpDumpPatternKind> patterns,
            PumpDumpPatternConfig config)
        {
            if (snap == null || config == null || bias is PumpDumpBias.None or PumpDumpBias.WeakMove)
            {
                return 0m;
            }

            decimal oiChg = snap.OiChangePct ?? 0m;
            decimal oiPart = Clamp01(Math.Abs(oiChg) / (config.MinOiChangePct * 2m));

            decimal fundPart = bias == PumpDumpBias.PumpLeading
                ? Clamp01(-snap.FundingRate / config.ExtremeFundingAbs)
                : Clamp01(snap.FundingRate / config.ExtremeFundingAbs);

            decimal lsPart;
            if (bias == PumpDumpBias.PumpLeading)
            {
                lsPart = snap.LsRatioAccounts > 0m
                    ? Clamp01((config.CrowdedShortLsAccounts - snap.LsRatioAccounts + 0.2m) / 0.5m)
                    : 0m;
            }
            else
            {
                lsPart = snap.LsRatioAccounts > 0m
                    ? Clamp01((snap.LsRatioAccounts - config.CrowdedLongLsAccounts + 0.2m) / 1m)
                    : 0m;
            }

            decimal volPart = Clamp01((snap.VolumeSpikeRatio - 1m) / (config.MinVolumeSpikeRatio - 1m + 0.0001m));

            if (patterns != null && patterns.Contains(PumpDumpPatternKind.SmartMoneyConfirm))
            {
                decimal div = Math.Abs(CalculateDivScore(snap.LsRatioTop, snap.LsRatioAccounts));
                lsPart = Clamp01(lsPart * 0.7m + Clamp01(div / (config.SmartMoneyDivMin * 2m)) * 0.3m);
            }

            return config.WeightOi * oiPart
                   + config.WeightFunding * fundPart
                   + config.WeightLs * lsPart
                   + config.WeightVolume * volPart;
        }

        public static PumpDumpSignalResult Evaluate(
            PumpDumpMetricsSnapshot snap,
            PumpDumpPatternConfig config = null)
        {
            config ??= new PumpDumpPatternConfig();
            var empty = new PumpDumpSignalResult
            {
                Bias = PumpDumpBias.None,
                PrimaryPattern = PumpDumpPatternKind.None,
                Reason = "no input"
            };

            if (snap == null)
            {
                return empty;
            }

            if (!HasMinLiquidity(snap, config))
            {
                return new PumpDumpSignalResult
                {
                    Bias = PumpDumpBias.None,
                    Reason = "liquidity filter"
                };
            }

            List<PumpDumpPatternKind> patterns = DetectPatterns(snap, config);
            PumpDumpBias bias = ResolveBias(patterns);
            PumpDumpPatternKind primary = ResolvePrimary(patterns, bias);
            decimal score = CalculateCompositeScore(snap, bias, patterns, config);

            if (bias is PumpDumpBias.PumpLeading or PumpDumpBias.DumpLeading && score < config.MinCompositeScore)
            {
                return new PumpDumpSignalResult
                {
                    Bias = PumpDumpBias.None,
                    PrimaryPattern = PumpDumpPatternKind.None,
                    MatchedPatterns = patterns,
                    CompositeScore = score,
                    DivScore = CalculateDivScore(snap.LsRatioTop, snap.LsRatioAccounts),
                    Reason = $"score {score.ToString("F2", CultureInfo.InvariantCulture)} < min"
                };
            }

            return new PumpDumpSignalResult
            {
                Bias = bias,
                PrimaryPattern = primary,
                MatchedPatterns = patterns,
                CompositeScore = score,
                DivScore = CalculateDivScore(snap.LsRatioTop, snap.LsRatioAccounts),
                Reason = BuildReason(bias, primary, patterns)
            };
        }

        public static List<PumpDumpSignalResult> RankTradeable(
            IEnumerable<PumpDumpMetricsSnapshot> snapshots,
            PumpDumpPatternConfig config = null)
        {
            config ??= new PumpDumpPatternConfig();
            if (snapshots == null)
            {
                return new List<PumpDumpSignalResult>();
            }

            return snapshots
                .Select(s => Evaluate(s, config))
                .Where(r => r.IsTradeable)
                .OrderByDescending(r => r.CompositeScore)
                .ToList();
        }

        /// <summary>
        /// Event-study: сигнал «попал», если forward-return имеет тот же знак, что bias,
        /// и |return| ≥ minMovePct.
        /// </summary>
        public static PumpDumpEventStudyRow LabelEvent(
            PumpDumpMetricsSnapshot snap,
            decimal forwardReturnPct,
            decimal minMovePct = 1.5m,
            PumpDumpPatternConfig config = null)
        {
            PumpDumpSignalResult signal = Evaluate(snap, config);
            bool hit = false;
            if (signal.Bias == PumpDumpBias.PumpLeading)
            {
                hit = forwardReturnPct >= minMovePct;
            }
            else if (signal.Bias == PumpDumpBias.DumpLeading)
            {
                hit = forwardReturnPct <= -minMovePct;
            }

            return new PumpDumpEventStudyRow
            {
                Snapshot = snap,
                Signal = signal,
                ForwardReturnPct = forwardReturnPct,
                LabelHit = hit
            };
        }

        public static decimal HitRate(IReadOnlyList<PumpDumpEventStudyRow> rows)
        {
            if (rows == null || rows.Count == 0)
            {
                return 0m;
            }

            int tradeable = 0;
            int hits = 0;
            foreach (PumpDumpEventStudyRow row in rows)
            {
                if (row?.Signal == null || !row.Signal.IsTradeable)
                {
                    continue;
                }

                tradeable++;
                if (row.LabelHit)
                {
                    hits++;
                }
            }

            return tradeable == 0 ? 0m : (decimal)hits / tradeable;
        }

        private static string BuildReason(
            PumpDumpBias bias,
            PumpDumpPatternKind primary,
            IReadOnlyList<PumpDumpPatternKind> patterns)
        {
            if (bias == PumpDumpBias.None)
            {
                return patterns != null && patterns.Count > 0 ? "ambiguous / filtered" : "no pattern";
            }

            string confirm = patterns != null && patterns.Contains(PumpDumpPatternKind.SmartMoneyConfirm)
                ? "+SM"
                : string.Empty;
            return $"{bias}/{primary}{confirm}";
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

    public static class PumpDumpSignalRecordBuilder
    {
        public static string BiasToDirection(PumpDumpBias bias)
        {
            return bias switch
            {
                PumpDumpBias.PumpLeading => "Long",
                PumpDumpBias.DumpLeading => "Short",
                _ => string.Empty
            };
        }

        public static PumpDumpSignalRecord TryBuildRecord(
            PumpDumpMetricsSnapshot snap,
            PumpDumpSignalResult result,
            DateTime nowUtc,
            int signalTtlMinutes = 60)
        {
            if (snap == null || result == null || !result.IsTradeable)
            {
                return null;
            }

            string direction = BiasToDirection(result.Bias);
            if (string.IsNullOrEmpty(direction))
            {
                return null;
            }

            DateTime created = nowUtc.ToUniversalTime();
            int ttl = Math.Max(signalTtlMinutes, 5);

            return new PumpDumpSignalRecord
            {
                Symbol = FundingSymbolNormalizer.ToStandardSymbol(snap.Symbol),
                ExchangeId = (snap.ExchangeId ?? string.Empty).Trim().ToLowerInvariant(),
                Bias = result.Bias.ToString(),
                Direction = direction,
                Pattern = result.PrimaryPattern.ToString(),
                CompositeScore = result.CompositeScore,
                DivScore = result.DivScore,
                FundingRate = snap.FundingRate,
                OiChange24hPct = snap.OiChangePct ?? 0m,
                LsRatioAccounts = snap.LsRatioAccounts,
                LsRatioTop = snap.LsRatioTop,
                MarkPrice = snap.MarkPrice,
                VolumeSpikeRatio = snap.VolumeSpikeRatio <= 0m ? 1m : snap.VolumeSpikeRatio,
                PriceChangePct = snap.PriceChangePct,
                CreatedAt = created,
                ValidUntilUtc = created.AddMinutes(ttl)
            };
        }

        public static List<PumpDumpSignalRecord> BuildRecords(
            IEnumerable<PumpDumpMetricsSnapshot> snapshots,
            PumpDumpPatternConfig config = null,
            DateTime? nowUtc = null)
        {
            config ??= new PumpDumpPatternConfig();
            if (snapshots == null)
            {
                return new List<PumpDumpSignalRecord>();
            }

            DateTime now = (nowUtc ?? DateTime.UtcNow).ToUniversalTime();
            var records = new List<PumpDumpSignalRecord>();

            foreach (PumpDumpMetricsSnapshot snap in snapshots)
            {
                PumpDumpSignalResult result = PumpDumpLeadingSignalLogic.Evaluate(snap, config);
                PumpDumpSignalRecord record = TryBuildRecord(snap, result, now, config.SignalTtlMinutes);
                if (record != null)
                {
                    records.Add(record);
                }
            }

            return records
                .OrderByDescending(r => r.CompositeScore)
                .ThenBy(r => r.Symbol, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public static List<PumpDumpSignalRecord> BuildRecordsFromFundingRows(
            IReadOnlyList<FundingMetricsRow> metrics,
            PumpDumpPatternConfig config = null,
            DateTime? nowUtc = null,
            decimal priceChangePct = 0m,
            decimal volumeSpikeRatio = 1m)
        {
            if (metrics == null || metrics.Count == 0)
            {
                return new List<PumpDumpSignalRecord>();
            }

            DateTime now = (nowUtc ?? DateTime.UtcNow).ToUniversalTime();
            var snapshots = metrics
                .Select(row => PumpDumpMetricsMapper.FromFundingRow(row, priceChangePct, volumeSpikeRatio, now))
                .Where(s => s != null);

            return BuildRecords(snapshots, config, now);
        }
    }

    public static class PumpDumpScanPipeline
    {
        public sealed class ScanResult
        {
            public List<PumpDumpSignalRecord> Signals { get; set; } = new List<PumpDumpSignalRecord>();
            public int UniverseCount { get; set; }
            public int LightFilteredCount { get; set; }
            public int DeepMetricsCount { get; set; }
            public int RestRequestCount { get; set; }
            public string UniverseSource { get; set; } = string.Empty;
        }

        public static async Task<ScanResult> RunAsync(
            IReadOnlyList<string> exchangeIds,
            IReadOnlyDictionary<string, decimal> commissions,
            IReadOnlyList<string> universe,
            PumpDumpPatternConfig signalConfig,
            PumpDumpScanPipelineOptions options,
            CancellationToken cancellationToken)
        {
            options ??= new PumpDumpScanPipelineOptions();
            signalConfig ??= new PumpDumpPatternConfig();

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
                using (ExchangeRestThrottle.BeginSource("pd-scan-light"))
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
            using (ExchangeRestThrottle.BeginSource("pd-scan-deep"))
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
            output.Signals = PumpDumpSignalRecordBuilder.BuildRecordsFromFundingRows(
                restResult.Metrics,
                signalConfig,
                DateTime.UtcNow,
                options.DefaultPriceChangePct,
                options.DefaultVolumeSpikeRatio);
            return output;
        }
    }

    public sealed class PumpDumpScanPipelineOptions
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
        public decimal DefaultPriceChangePct { get; set; }
        public decimal DefaultVolumeSpikeRatio { get; set; } = 1m;
    }

    public static class PumpDumpSignalCsvWriter
    {
        public static readonly string[] CsvColumns =
        {
            "symbol", "exchange", "bias", "direction", "pattern",
            "composite_score", "div_score", "funding_rate", "oi_24h_change",
            "ls_ratio_accounts", "ls_ratio_top", "mark_price",
            "volume_spike_ratio", "price_change_pct",
            "created_at", "valid_until_utc"
        };

        public static string WriteFile(string path, IReadOnlyList<PumpDumpSignalRecord> signals)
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

        public static IReadOnlyList<string> BuildLines(IReadOnlyList<PumpDumpSignalRecord> signals)
        {
            var lines = new List<string> { string.Join(",", CsvColumns) };
            foreach (PumpDumpSignalRecord signal in signals ?? Array.Empty<PumpDumpSignalRecord>())
            {
                lines.Add(string.Join(",",
                    signal.Symbol,
                    signal.ExchangeId,
                    signal.Bias,
                    signal.Direction,
                    signal.Pattern,
                    signal.CompositeScore.ToString(CultureInfo.InvariantCulture),
                    signal.DivScore.ToString(CultureInfo.InvariantCulture),
                    signal.FundingRate.ToString(CultureInfo.InvariantCulture),
                    signal.OiChange24hPct.ToString(CultureInfo.InvariantCulture),
                    signal.LsRatioAccounts.ToString(CultureInfo.InvariantCulture),
                    signal.LsRatioTop.ToString(CultureInfo.InvariantCulture),
                    signal.MarkPrice.ToString(CultureInfo.InvariantCulture),
                    signal.VolumeSpikeRatio.ToString(CultureInfo.InvariantCulture),
                    signal.PriceChangePct.ToString(CultureInfo.InvariantCulture),
                    FormatIso(signal.CreatedAt),
                    FormatIso(signal.ValidUntilUtc)));
            }

            return lines;
        }

        private static string FormatIso(DateTime dt)
        {
            return dt.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        }
    }

    public static class PumpDumpSignalCsvParser
    {
        public static List<PumpDumpSignalRecord> ParseFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return new List<PumpDumpSignalRecord>();
            }

            return ParseLines(File.ReadAllLines(path, Encoding.UTF8));
        }

        public static List<PumpDumpSignalRecord> ParseLines(IReadOnlyList<string> lines)
        {
            var result = new List<PumpDumpSignalRecord>();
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
                PumpDumpSignalRecord record = ParseRecord(fields, columnIndex);
                if (record != null)
                {
                    result.Add(record);
                }
            }

            return result;
        }

        public static string BuildFingerprint(IReadOnlyList<PumpDumpSignalRecord> records)
        {
            if (records == null || records.Count == 0)
            {
                return string.Empty;
            }

            return string.Join("|", records.Select(r =>
                $"{r.Symbol}:{r.ExchangeId}:{r.Bias}:{r.Direction}:{r.Pattern}:{r.CompositeScore:F4}:{FormatIso(r.CreatedAt)}"));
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

        private static PumpDumpSignalRecord ParseRecord(IReadOnlyList<string> fields, IReadOnlyDictionary<string, int> columnIndex)
        {
            string symbol = GetField(fields, columnIndex, "symbol");
            string exchange = GetField(fields, columnIndex, "exchange");
            string bias = GetField(fields, columnIndex, "bias");
            string direction = GetField(fields, columnIndex, "direction");
            if (string.IsNullOrWhiteSpace(symbol) ||
                string.IsNullOrWhiteSpace(exchange) ||
                string.IsNullOrWhiteSpace(bias) ||
                string.IsNullOrWhiteSpace(direction))
            {
                return null;
            }

            return new PumpDumpSignalRecord
            {
                Symbol = symbol.Trim(),
                ExchangeId = exchange.Trim().ToLowerInvariant(),
                Bias = bias.Trim(),
                Direction = direction.Trim(),
                Pattern = GetField(fields, columnIndex, "pattern").Trim(),
                CompositeScore = ParseDecimal(GetField(fields, columnIndex, "composite_score")),
                DivScore = ParseDecimal(GetField(fields, columnIndex, "div_score")),
                FundingRate = ParseDecimal(GetField(fields, columnIndex, "funding_rate")),
                OiChange24hPct = ParseDecimal(GetField(fields, columnIndex, "oi_24h_change")),
                LsRatioAccounts = ParseDecimal(GetField(fields, columnIndex, "ls_ratio_accounts")),
                LsRatioTop = ParseDecimal(GetField(fields, columnIndex, "ls_ratio_top")),
                MarkPrice = ParseDecimal(GetField(fields, columnIndex, "mark_price")),
                VolumeSpikeRatio = ParseDecimal(GetField(fields, columnIndex, "volume_spike_ratio")),
                PriceChangePct = ParseDecimal(GetField(fields, columnIndex, "price_change_pct")),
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
}
