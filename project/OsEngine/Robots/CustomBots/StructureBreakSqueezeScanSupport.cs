/*
 * Structure Break Squeeze — scan pipeline (фаза 3).
 * Light REST → cap deep → H1 climax → overheat → M5 MSS → CSV только Armed.
 * Не писать в pump_dump / smart_money / current.csv.
 */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OsEngine.Robots.Arbitrage.FundingSignals;

namespace OsEngine.Robots.Arbitrage
{
    public interface IStructureBreakCandleSource
    {
        Task<IReadOnlyList<StructureBreakBar>> FetchAsync(
            string exchangeId,
            string symbol,
            int timeframeMinutes,
            int limit,
            CancellationToken cancellationToken);
    }

    public sealed class StructureBreakScanPipelineOptions
    {
        public string UniverseSource { get; set; } = string.Empty;
        public bool LightPassEnabled { get; set; } = true;
        public decimal MinOpenInterestUsdt { get; set; } = 5_000_000m;
        public decimal MinVolume24hUsdt { get; set; } = 20_000_000m;
        public bool FailOpenWithoutLightData { get; set; } = true;
        public int MaxDeepCoins { get; set; } = 40;
        public int RequestDelayMs { get; set; } = 300;
        public int TimeoutSeconds { get; set; } = 15;
        public int ParallelExchanges { get; set; } = 4;
        public int HtfLimit { get; set; } = 72;
        public int LtfLimit { get; set; } = 120;
        public string OiSnapshotStorePath { get; set; } = string.Empty;
        public IReadOnlyDictionary<string, HashSet<string>> TradableByExchange { get; set; }
        public IStructureBreakCandleSource CandleSource { get; set; }
    }

    public sealed class StructureBreakScanResult
    {
        public List<StructureBreakSignalRecord> Signals { get; set; } = new List<StructureBreakSignalRecord>();
        public int UniverseCount { get; set; }
        public int LightFilteredCount { get; set; }
        public int DeepMetricsCount { get; set; }
        public int OverheatCount { get; set; }
        public int RestRequestCount { get; set; }
        public string UniverseSource { get; set; } = string.Empty;
    }

    public static class StructureBreakScanLimits
    {
        public static List<T> CapDeep<T>(IReadOnlyList<T> items, int maxCount)
        {
            var list = new List<T>();
            if (items == null)
            {
                return list;
            }

            int cap = maxCount <= 0 ? items.Count : Math.Min(maxCount, items.Count);
            for (int i = 0; i < cap; i++)
            {
                list.Add(items[i]);
            }

            return list;
        }

        public static List<string> RankByLightOi(
            IReadOnlyList<string> coins,
            IReadOnlyDictionary<string, SmartMoneyLightSnapshot> light,
            int maxCount)
        {
            var ranked = new List<string>();
            if (coins == null)
            {
                return ranked;
            }

            var keyed = new List<KeyValuePair<string, decimal>>();
            foreach (string coin in coins)
            {
                decimal oi = 0m;
                if (light != null && light.TryGetValue(coin, out SmartMoneyLightSnapshot snap))
                {
                    oi = snap.MaxOpenInterestUsdt;
                }

                keyed.Add(new KeyValuePair<string, decimal>(coin, oi));
            }

            keyed.Sort((a, b) => b.Value.CompareTo(a.Value));
            int cap = maxCount <= 0 ? keyed.Count : Math.Min(maxCount, keyed.Count);
            for (int i = 0; i < cap; i++)
            {
                ranked.Add(keyed[i].Key);
            }

            return ranked;
        }
    }

    public static class StructureBreakCandleStats
    {
        public static List<StructureBreakBar> ClosedBars(
            IReadOnlyList<StructureBreakBar> bars,
            int timeframeMinutes,
            DateTime nowUtc)
        {
            var list = new List<StructureBreakBar>();
            if (bars == null)
            {
                return list;
            }

            for (int i = 0; i < bars.Count; i++)
            {
                list.Add(bars[i]);
            }

            if (list.Count == 0 || timeframeMinutes <= 0)
            {
                return list;
            }

            StructureBreakBar last = list[list.Count - 1];
            if (last.TimeUtc.AddMinutes(timeframeMinutes) > nowUtc)
            {
                list.RemoveAt(list.Count - 1);
            }

            return list;
        }

        public static decimal PriceChangePct(IReadOnlyList<StructureBreakBar> bars, int lookback)
        {
            if (bars == null || bars.Count < 2 || lookback < 1)
            {
                return 0m;
            }

            int from = bars.Count - 1 - lookback;
            if (from < 0)
            {
                from = 0;
            }

            decimal start = bars[from].Close;
            decimal end = bars[bars.Count - 1].Close;
            if (start <= 0m)
            {
                return 0m;
            }

            return (end - start) / start * 100m;
        }

        public static decimal VolumeSpikeRatio(IReadOnlyList<StructureBreakBar> bars, int medianBars)
        {
            if (bars == null || bars.Count < 2)
            {
                return 1m;
            }

            int window = medianBars < 1 ? 1 : medianBars;
            int start = bars.Count - 1 - window;
            if (start < 0)
            {
                start = 0;
            }

            var vols = new List<decimal>();
            for (int i = start; i < bars.Count - 1; i++)
            {
                vols.Add(bars[i].Volume);
            }

            if (vols.Count == 0)
            {
                return 1m;
            }

            vols.Sort();
            decimal median = vols[vols.Count / 2];
            if (median <= 0m)
            {
                return 1m;
            }

            return bars[bars.Count - 1].Volume / median;
        }

        public static StructureBreakBar ExtremeBar(IReadOnlyList<StructureBreakBar> bars, bool priceUp)
        {
            if (bars == null || bars.Count == 0)
            {
                return null;
            }

            StructureBreakBar best = bars[0];
            for (int i = 1; i < bars.Count; i++)
            {
                if (priceUp)
                {
                    if (bars[i].High > best.High)
                    {
                        best = bars[i];
                    }
                }
                else if (bars[i].Low < best.Low)
                {
                    best = bars[i];
                }
            }

            return best;
        }
    }

    public static class StructureBreakKlineParser
    {
        public static List<StructureBreakBar> Parse(string json, string exchangeId)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return new List<StructureBreakBar>();
            }

            using JsonDocument doc = JsonDocument.Parse(json);
            return Parse(doc.RootElement, exchangeId);
        }

        public static List<StructureBreakBar> Parse(JsonElement root, string exchangeId)
        {
            string ex = (exchangeId ?? string.Empty).Trim().ToLowerInvariant();
            var bars = new List<StructureBreakBar>();
            if (ex == "binance" && root.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in root.EnumerateArray())
                {
                    StructureBreakBar bar = FromArray(item, openIndex: 0, quoteVolumeIndex: 7, baseVolumeIndex: 5);
                    if (bar != null)
                    {
                        bars.Add(bar);
                    }
                }

                return SortChronological(bars);
            }

            if (ex == "bybit" &&
                root.TryGetProperty("result", out JsonElement bybitResult) &&
                bybitResult.TryGetProperty("list", out JsonElement bybitList))
            {
                foreach (JsonElement item in bybitList.EnumerateArray())
                {
                    StructureBreakBar bar = FromArray(item, openIndex: 0, quoteVolumeIndex: 6, baseVolumeIndex: 5);
                    if (bar != null)
                    {
                        bars.Add(bar);
                    }
                }

                return SortChronological(bars);
            }

            if ((ex == "okx" || ex == "bitget") && root.TryGetProperty("data", out JsonElement data))
            {
                foreach (JsonElement item in data.EnumerateArray())
                {
                    StructureBreakBar bar = FromArray(item, openIndex: 0, quoteVolumeIndex: 7, baseVolumeIndex: 5);
                    if (bar != null)
                    {
                        bars.Add(bar);
                    }
                }

                return SortChronological(bars);
            }

            return bars;
        }

        private static List<StructureBreakBar> SortChronological(List<StructureBreakBar> bars)
        {
            bars.Sort((a, b) => a.TimeUtc.CompareTo(b.TimeUtc));
            return bars;
        }

        private static StructureBreakBar FromArray(
            JsonElement item,
            int openIndex,
            int quoteVolumeIndex,
            int baseVolumeIndex)
        {
            if (item.ValueKind != JsonValueKind.Array || item.GetArrayLength() < 6)
            {
                return null;
            }

            decimal open = Dec(item[1]);
            decimal high = Dec(item[2]);
            decimal low = Dec(item[3]);
            decimal close = Dec(item[4]);
            decimal volume = item.GetArrayLength() > quoteVolumeIndex
                ? Dec(item[quoteVolumeIndex])
                : Dec(item[baseVolumeIndex]);
            if (volume <= 0m)
            {
                volume = Dec(item[baseVolumeIndex]);
            }

            DateTime time = FromUnixMs(item[openIndex]);
            if (time == DateTime.MinValue || high < low)
            {
                return null;
            }

            return new StructureBreakBar
            {
                TimeUtc = time,
                Open = open,
                High = high,
                Low = low,
                Close = close,
                Volume = volume
            };
        }

        private static DateTime FromUnixMs(JsonElement el)
        {
            string raw = el.ValueKind == JsonValueKind.String ? el.GetString() : el.ToString();
            if (!long.TryParse(raw, NumberStyles.Any, CultureInfo.InvariantCulture, out long ms))
            {
                return DateTime.MinValue;
            }

            return DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;
        }

        private static decimal Dec(JsonElement el)
        {
            string raw = el.ValueKind == JsonValueKind.String ? el.GetString() : el.ToString();
            return decimal.TryParse(raw, NumberStyles.Any, CultureInfo.InvariantCulture, out decimal v) ? v : 0m;
        }
    }

    public static class StructureBreakWaveLogic
    {
        public static bool TryBuildArmedSignal(
            IReadOnlyList<StructureBreakBar> htf,
            IReadOnlyList<StructureBreakBar> ltf,
            StructureBreakOverheatSnapshot overheat,
            StructureBreakOverheatResult overheatResult,
            IReadOnlyList<decimal> oiChronological,
            StructureBreakConfig config,
            DateTime nowUtc,
            out StructureBreakSignalRecord record,
            out StructureBreakState state,
            out string reason)
        {
            record = null;
            state = StructureBreakState.None;
            reason = "no input";
            if (htf == null || ltf == null || overheat == null || overheatResult == null ||
                !overheatResult.IsOverheat || config == null)
            {
                return false;
            }

            StructureBreakDirection direction = overheatResult.Direction;
            state = direction == StructureBreakDirection.Short
                ? StructureBreakState.OverheatShort
                : StructureBreakState.OverheatLong;

            decimal atr = StructureBreakAtr.Compute(htf, config.AtrPeriod);
            List<StructureBreakSwing> swings = StructureBreakSwingLogic.FindSwings(htf, config, atr);
            if (!TryResolveWave(swings, direction, nowUtc, config, out StructureBreakSwing extreme, out StructureBreakSwing opposite))
            {
                reason = "no wave";
                return false;
            }

            var waveBars = new List<StructureBreakBar>();
            int start = opposite.Index;
            int end = extreme.Index;
            if (end < start)
            {
                reason = "wave order";
                return false;
            }

            for (int i = start; i <= end && i < htf.Count; i++)
            {
                waveBars.Add(htf[i]);
            }

            StructureBreakVolumeProfile profile = StructureBreakVolumeProfileLogic.Build(waveBars, config, atr);
            if (profile == null || !profile.IsValid)
            {
                reason = profile?.Reason ?? "frvp";
                return false;
            }

            state = StructureBreakState.WaveReady;
            decimal mssLevel = opposite.Price;
            decimal entry = profile.Poc;
            decimal stop = direction == StructureBreakDirection.Short
                ? extreme.Price + (0.15m * (atr > 0m ? atr : 0m))
                : extreme.Price - (0.15m * (atr > 0m ? atr : 0m));

            if (ltf.Count == 0)
            {
                reason = "no ltf";
                return false;
            }

            StructureBreakBar mssBar = ltf[ltf.Count - 1];
            decimal atrLtf = StructureBreakAtr.Compute(ltf, config.AtrPeriod);
            bool mss = direction == StructureBreakDirection.Long
                ? StructureBreakMssLogic.IsLongMss(mssBar, mssLevel, atrLtf, config)
                : StructureBreakMssLogic.IsShortMss(mssBar, mssLevel, atrLtf, config);
            if (!mss)
            {
                reason = "no mss";
                return false;
            }

            state = StructureBreakState.MssPending;
            if (ltf.Count >= 2)
            {
                StructureBreakBar prev = ltf[ltf.Count - 2];
                bool prevMss = direction == StructureBreakDirection.Long
                    ? StructureBreakMssLogic.IsLongMss(prev, mssLevel, atrLtf, config)
                    : StructureBreakMssLogic.IsShortMss(prev, mssLevel, atrLtf, config);
                bool reclaim = direction == StructureBreakDirection.Long
                    ? StructureBreakMssLogic.IsLongReclaim(mssBar, mssLevel)
                    : StructureBreakMssLogic.IsShortReclaim(mssBar, mssLevel);
                if (prevMss && reclaim)
                {
                    state = StructureBreakStateMachine.OnReclaim(state);
                    reason = "reclaim";
                    return false;
                }
            }

            decimal oiNow = overheat.OpenInterestUsdt;
            if (!StructureBreakOiConfirmLogic.IsConfirmed(oiNow, oiNow, oiChronological, config))
            {
                reason = "oi confirm";
                return false;
            }

            state = StructureBreakState.Armed;
            decimal tp1 = StructureBreakRiskLogic.TargetTp1(direction, entry, stop, config);
            decimal tp2 = StructureBreakRiskLogic.TargetTp1(direction, entry, stop, new StructureBreakConfig
            {
                Tp1R = config.Tp2RFallback
            });
            StructureBreakRiskDecision risk = StructureBreakRiskLogic.Evaluate(direction, entry, stop, tp1, config);
            if (!risk.Accepted)
            {
                state = StructureBreakState.Dead;
                reason = risk.Reason;
                return false;
            }

            record = new StructureBreakSignalRecord
            {
                Symbol = overheat.Symbol,
                ExchangeId = (overheat.ExchangeId ?? string.Empty).ToLowerInvariant(),
                Direction = direction == StructureBreakDirection.Long ? "Long" : "Short",
                WaveStartUtc = opposite.TimeUtc,
                ExtremeUtc = extreme.TimeUtc,
                ExtremePx = extreme.Price,
                Poc = profile.Poc,
                Vah = profile.Vah,
                Val = profile.Val,
                MssLevel = mssLevel,
                StopPx = stop,
                Tp1Px = tp1,
                Tp2Px = tp2,
                OiAtExtreme = oiNow,
                Funding = overheat.FundingRate,
                LsAccounts = overheat.LsRatioAccounts,
                Score = overheatResult.Score,
                CreatedAt = nowUtc,
                ValidUntilUtc = nowUtc.AddMinutes(config.SignalTtlMinutes)
            };
            reason = "armed";
            return StructureBreakStateMachine.ShouldWriteToCsv(state);
        }

        private static bool TryResolveWave(
            IReadOnlyList<StructureBreakSwing> swings,
            StructureBreakDirection direction,
            DateTime nowUtc,
            StructureBreakConfig config,
            out StructureBreakSwing extreme,
            out StructureBreakSwing opposite)
        {
            extreme = null;
            opposite = null;
            if (swings == null)
            {
                return false;
            }

            bool wantHigh = direction == StructureBreakDirection.Short;
            for (int i = swings.Count - 1; i >= 0; i--)
            {
                StructureBreakSwing swing = swings[i];
                if (!swing.IsSignificant || swing.IsHigh != wantHigh)
                {
                    continue;
                }

                extreme = swing;
                break;
            }

            if (extreme == null)
            {
                return false;
            }

            if ((nowUtc - extreme.TimeUtc).TotalHours > config.WaveMaxAgeHours)
            {
                return false;
            }

            for (int i = swings.Count - 1; i >= 0; i--)
            {
                StructureBreakSwing swing = swings[i];
                if (!swing.IsSignificant || swing.Index >= extreme.Index || swing.IsHigh == wantHigh)
                {
                    continue;
                }

                opposite = swing;
                return true;
            }

            return false;
        }
    }

    public static class StructureBreakScanPipeline
    {
        public static async Task<List<StructureBreakSignalRecord>> BuildArmedFromCandidatesAsync(
            IReadOnlyList<StructureBreakOverheatCandidate> candidates,
            IStructureBreakCandleSource candles,
            StructureBreakConfig config,
            DateTime nowUtc,
            int maxDeepCoins,
            CancellationToken cancellationToken)
        {
            var signals = new List<StructureBreakSignalRecord>();
            if (candidates == null || candles == null || config == null)
            {
                return signals;
            }

            IReadOnlyList<StructureBreakOverheatCandidate> capped = StructureBreakScanLimits.CapDeep(candidates, maxDeepCoins);
            foreach (StructureBreakOverheatCandidate candidate in capped)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (candidate?.Snapshot == null || candidate.Result == null || !candidate.Result.IsOverheat)
                {
                    continue;
                }

                IReadOnlyList<StructureBreakBar> htfRaw = await candles.FetchAsync(
                    candidate.Snapshot.ExchangeId,
                    candidate.Snapshot.Symbol,
                    60,
                    72,
                    cancellationToken).ConfigureAwait(false);
                IReadOnlyList<StructureBreakBar> ltfRaw = await candles.FetchAsync(
                    candidate.Snapshot.ExchangeId,
                    candidate.Snapshot.Symbol,
                    5,
                    120,
                    cancellationToken).ConfigureAwait(false);

                List<StructureBreakBar> htf = StructureBreakCandleStats.ClosedBars(htfRaw, 60, nowUtc);
                List<StructureBreakBar> ltf = StructureBreakCandleStats.ClosedBars(ltfRaw, 5, nowUtc);
                if (htf.Count < 20 || ltf.Count < 5)
                {
                    continue;
                }

                StructureBreakOverheatSnapshot mapped = candidate.Snapshot;
                mapped.PriceChangePct = StructureBreakCandleStats.PriceChangePct(htf, config.PriceLookbackBars);
                mapped.VolumeSpikeRatio = StructureBreakCandleStats.VolumeSpikeRatio(htf, config.SpikeMedianBars);
                StructureBreakBar extremeBar = StructureBreakCandleStats.ExtremeBar(htf, mapped.PriceChangePct > 0m);
                mapped.ExtremeBarWickPct = StructureBreakClimaxBarLogic.WickPctInTrend(
                    extremeBar,
                    mapped.PriceChangePct > 0m);
                mapped.ExtremeIsDoji = StructureBreakClimaxBarLogic.IsDoji(extremeBar);

                StructureBreakOverheatResult full = StructureBreakOverheatLogic.Evaluate(mapped, config);
                if (!full.IsOverheat)
                {
                    continue;
                }

                if (StructureBreakWaveLogic.TryBuildArmedSignal(
                    htf,
                    ltf,
                    mapped,
                    full,
                    new[] { mapped.OpenInterestUsdt },
                    config,
                    nowUtc,
                    out StructureBreakSignalRecord record,
                    out _,
                    out _))
                {
                    signals.Add(record);
                }
            }

            return signals;
        }

        public static async Task<StructureBreakScanResult> RunAsync(
            IReadOnlyList<string> exchangeIds,
            IReadOnlyDictionary<string, decimal> commissions,
            IReadOnlyList<string> universe,
            StructureBreakConfig signalConfig,
            StructureBreakScanPipelineOptions options,
            CancellationToken cancellationToken)
        {
            options ??= new StructureBreakScanPipelineOptions();
            signalConfig ??= new StructureBreakConfig();
            var output = new StructureBreakScanResult
            {
                UniverseCount = universe?.Count ?? 0,
                UniverseSource = options.UniverseSource ?? string.Empty
            };

            if (exchangeIds == null || exchangeIds.Count == 0 || universe == null || universe.Count == 0)
            {
                return output;
            }

            List<string> deepCoins = new List<string>(universe);
            Dictionary<string, SmartMoneyLightSnapshot> light = null;
            if (options.LightPassEnabled)
            {
                var lightOptions = new FundingRestFetchOptions
                {
                    TimeoutSeconds = options.TimeoutSeconds,
                    RequestDelayMs = 0
                };
                using (ExchangeRestThrottle.BeginSource("sbs-scan-light"))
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

            deepCoins = StructureBreakScanLimits.RankByLightOi(deepCoins, light, options.MaxDeepCoins);

            var restOptions = new FundingRestFetchOptions
            {
                RequestDelayMs = options.RequestDelayMs,
                FetchMarketMetrics = true,
                ValidateTradableInstruments = true,
                OiSnapshotStorePath = options.OiSnapshotStorePath,
                TimeoutSeconds = options.TimeoutSeconds
            };

            FundingRestFetchResult restResult;
            using (ExchangeRestThrottle.BeginSource("sbs-scan-deep"))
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

            IStructureBreakCandleSource candles = options.CandleSource ?? new FundingKlineCandleSource(options);
            DateTime now = DateTime.UtcNow;
            var bestBySymbol = new Dictionary<string, StructureBreakOverheatCandidate>(StringComparer.OrdinalIgnoreCase);
            using (ExchangeRestThrottle.BeginSource("sbs-scan-klines"))
            {
                foreach (FundingMetricsRow row in restResult.Metrics)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    PumpDumpMetricsSnapshot pd = PumpDumpMetricsMapper.FromFundingRow(row, 0m, 1m, now);
                    StructureBreakOverheatSnapshot mapped = StructureBreakOverheatMapper.FromPumpDump(pd);
                    if (mapped == null)
                    {
                        continue;
                    }

                    IReadOnlyList<StructureBreakBar> htfRaw = await candles.FetchAsync(
                        mapped.ExchangeId,
                        mapped.Symbol,
                        60,
                        options.HtfLimit,
                        cancellationToken).ConfigureAwait(false);
                    List<StructureBreakBar> htf = StructureBreakCandleStats.ClosedBars(htfRaw, 60, now);
                    if (htf.Count < 20)
                    {
                        continue;
                    }

                    mapped.PriceChangePct = StructureBreakCandleStats.PriceChangePct(htf, signalConfig.PriceLookbackBars);
                    mapped.VolumeSpikeRatio = StructureBreakCandleStats.VolumeSpikeRatio(htf, signalConfig.SpikeMedianBars);
                    StructureBreakBar extreme = StructureBreakCandleStats.ExtremeBar(htf, mapped.PriceChangePct > 0m);
                    mapped.ExtremeBarWickPct = StructureBreakClimaxBarLogic.WickPctInTrend(
                        extreme, mapped.PriceChangePct > 0m);
                    mapped.ExtremeIsDoji = StructureBreakClimaxBarLogic.IsDoji(extreme);
                    StructureBreakOverheatResult result = StructureBreakOverheatLogic.Evaluate(mapped, signalConfig);
                    if (!result.IsOverheat)
                    {
                        continue;
                    }

                    var candidate = new StructureBreakOverheatCandidate
                    {
                        Source = pd,
                        Snapshot = mapped,
                        Result = result
                    };
                    string key = mapped.Symbol + "@" + mapped.ExchangeId;
                    if (!bestBySymbol.TryGetValue(key, out StructureBreakOverheatCandidate existing) ||
                        result.Score > existing.Result.Score)
                    {
                        bestBySymbol[key] = candidate;
                    }
                }
            }

            var enriched = new List<StructureBreakOverheatCandidate>(bestBySymbol.Values);
            enriched.Sort((a, b) => b.Result.Score.CompareTo(a.Result.Score));
            output.OverheatCount = enriched.Count;
            output.Signals = await BuildArmedFromCandidatesAsync(
                enriched,
                candles,
                signalConfig,
                now,
                options.MaxDeepCoins,
                cancellationToken).ConfigureAwait(false);
            return output;
        }
    }

    public sealed class FundingKlineCandleSource : IStructureBreakCandleSource
    {
        private readonly StructureBreakScanPipelineOptions _options;

        public FundingKlineCandleSource(StructureBreakScanPipelineOptions options)
        {
            _options = options ?? new StructureBreakScanPipelineOptions();
        }

        public Task<IReadOnlyList<StructureBreakBar>> FetchAsync(
            string exchangeId,
            string symbol,
            int timeframeMinutes,
            int limit,
            CancellationToken cancellationToken)
        {
            return FundingKlineFetcher.FetchAsync(
                exchangeId,
                symbol,
                timeframeMinutes,
                limit,
                _options.TimeoutSeconds,
                cancellationToken);
        }
    }
}
