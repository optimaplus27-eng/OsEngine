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
        public const string ScannerVersion = "1.3.0";
        public const string ExecutorVersion = "1.4.4";
        public const string ScannerBotName = "SmartMoneyDivergenceScannerBot";
        public const string ExecutorBotName = "SmartMoneyDivergenceExecutorBot";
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
        public DateTime EntryUtc { get; set; }
        public SmartMoneySignalRecord EntrySignal { get; set; }
        public decimal CompositeScoreAtEntry { get; set; }
        public decimal DivScoreAtEntry { get; set; }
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
            options ??= new SmartMoneyExitOptions();

            if (options.OnlyClose)
            {
                return "OnlyClose";
            }

            if (pnlPct <= -options.StopLossPct)
            {
                return $"stop loss {pnlPct:F2}%";
            }

            if (options.TrailingStopPct > 0m &&
                options.PeakPnlPct > 0m &&
                SmartMoneyTrailingStopLogic.ShouldTrigger(options.PeakPnlPct, pnlPct, options.TrailingStopPct))
            {
                return $"trailing stop (peak {options.PeakPnlPct:F2}% → {pnlPct:F2}%)";
            }

            if (pnlPct >= options.TakeProfitPct)
            {
                return $"take profit {pnlPct:F2}%";
            }

            if (options.FundingFlipExitEnabled &&
                entrySignal != null &&
                options.LiveFundingRate.HasValue &&
                SmartMoneyFundingFlipLogic.ShouldExitOnFundingFlip(
                    openedDirection,
                    entrySignal.FundingRate,
                    options.LiveFundingRate.Value))
            {
                return "funding flip";
            }

            if ((nowUtc - entryUtc).TotalHours >= options.MaxHoldHours)
            {
                return "max hold";
            }

            if (entrySignal != null &&
                SmartMoneyDivergenceLogic.ShouldExitOnDivergenceCollapse(
                    openedDirection,
                    entrySignal.LsRatioTop,
                    entrySignal.LsRatioAccounts))
            {
                return "divergence collapse";
            }

            return null;
        }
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

    public static class SmartMoneyReentryGuard
    {
        public static string BuildCoinKey(string symbol)
        {
            return FundingSymbolNormalizer.BaseCoinFromSymbol(symbol ?? string.Empty)
                .Trim()
                .ToUpperInvariant();
        }

        public static void Prune(IDictionary<string, DateTime> blockedUntilByCoin, DateTime nowUtc)
        {
            if (blockedUntilByCoin == null || blockedUntilByCoin.Count == 0)
            {
                return;
            }

            var expired = blockedUntilByCoin
                .Where(kvp => kvp.Value <= nowUtc)
                .Select(kvp => kvp.Key)
                .ToList();

            foreach (string key in expired)
            {
                blockedUntilByCoin.Remove(key);
            }
        }

        public static bool IsBlocked(
            IDictionary<string, DateTime> blockedUntilByCoin,
            string symbol,
            DateTime nowUtc,
            out string reason)
        {
            reason = string.Empty;
            if (blockedUntilByCoin == null || blockedUntilByCoin.Count == 0)
            {
                return false;
            }

            string coin = BuildCoinKey(symbol);
            if (!blockedUntilByCoin.TryGetValue(coin, out DateTime untilUtc) || untilUtc <= nowUtc)
            {
                return false;
            }

            double minutes = (untilUtc - nowUtc).TotalMinutes;
            reason = $"reentry cooldown ({minutes:F1} min)";
            return true;
        }

        public static void RegisterClose(
            IDictionary<string, DateTime> blockedUntilByCoin,
            string symbol,
            DateTime nowUtc,
            int cooldownMinutes)
        {
            if (blockedUntilByCoin == null || cooldownMinutes <= 0)
            {
                return;
            }

            string coin = BuildCoinKey(symbol);
            if (string.IsNullOrEmpty(coin))
            {
                return;
            }

            blockedUntilByCoin[coin] = nowUtc.AddMinutes(cooldownMinutes);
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

                Dictionary<string, SmartMoneyLightSnapshot> light =
                    await SmartMoneyLightMetricsFetcher.FetchMergedAsync(exchangeIds, lightOptions, cancellationToken)
                        .ConfigureAwait(false);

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

            FundingRestFetchResult restResult = options.ParallelExchanges > 1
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

            foreach (FundingMetricsRow row in restResult.Metrics)
            {
                SmartMoneyLsRatioNormalizer.NormalizeRow(row);
            }

            output.DeepMetricsCount = restResult.Metrics.Count;
            output.RestRequestCount = restResult.RequestCount;
            output.Signals = SmartMoneyDivergenceLogic.BuildSignals(restResult.Metrics, signalConfig);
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
            DateTime nowUtc)
        {
            config ??= new SmartMoneyDivergenceConfig();
            if (row == null || row.MarkPrice <= 0m)
            {
                return null;
            }

            decimal oiUsdt = row.OpenInterest * row.MarkPrice;
            if (oiUsdt < config.MinOpenInterestUsdt)
            {
                return null;
            }

            if (row.LsRatioAccounts <= 0m || row.LsRatioTop <= 0m)
            {
                return null;
            }

            if (Math.Abs(row.FundingRate) > config.MaxAbsFundingRate)
            {
                return null;
            }

            SmartMoneyDirection direction = DetectDirection(row.LsRatioTop, row.LsRatioAccounts, config);
            if (direction == SmartMoneyDirection.None)
            {
                return null;
            }

            decimal divScore = CalculateDivScore(row.LsRatioTop, row.LsRatioAccounts);
            decimal composite = CalculateCompositeScore(direction, divScore, row.FundingRate, row.OiChange24hPct, config);
            if (composite < config.MinCompositeScore)
            {
                return null;
            }

            return new SmartMoneySignalRecord
            {
                Symbol = FundingSymbolNormalizer.ToStandardSymbol(row.Symbol),
                ExchangeId = row.ExchangeId.Trim().ToLowerInvariant(),
                Direction = direction == SmartMoneyDirection.Long ? "Long" : "Short",
                DivScore = divScore,
                LsRatioAccounts = row.LsRatioAccounts,
                LsRatioTop = row.LsRatioTop,
                FundingRate = row.FundingRate,
                OiChange24hPct = row.OiChange24hPct ?? 0m,
                CompositeScore = composite,
                MarkPrice = row.MarkPrice,
                CreatedAt = nowUtc,
                ValidUntilUtc = nowUtc.AddMinutes(Math.Max(config.SignalTtlMinutes, 5))
            };
        }

        public static List<SmartMoneySignalRecord> BuildSignals(
            IReadOnlyList<FundingMetricsRow> metrics,
            SmartMoneyDivergenceConfig config,
            DateTime? nowUtc = null)
        {
            if (metrics == null || metrics.Count == 0)
            {
                return new List<SmartMoneySignalRecord>();
            }

            DateTime now = (nowUtc ?? DateTime.UtcNow).ToUniversalTime();
            config ??= new SmartMoneyDivergenceConfig();

            return metrics
                .Select(row => TryBuildSignal(row, config, now))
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
        public string ExchangeFilter { get; set; } = string.Empty;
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

                if (ContainsComment(path, row.UniqueComment))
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
                return ContainsComment(path, uniqueComment);
            }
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
            return line.Split(',');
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

        private static bool ContainsComment(string path, string uniqueComment)
        {
            foreach (string line in File.ReadAllLines(path, Encoding.UTF8))
            {
                if (string.IsNullOrWhiteSpace(line) ||
                    line.StartsWith("unique_comment", StringComparison.Ordinal))
                {
                    continue;
                }

                if (line.StartsWith(uniqueComment + ",", StringComparison.Ordinal))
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

            SmartMoneySignalRecord signal = paper.EntrySignal ?? new SmartMoneySignalRecord();
            string line = string.Join("|", new[]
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
                peakPnlPct.ToString(CultureInfo.InvariantCulture)
            });

            string path = BuildPath(botInstanceName);
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            lock (FileSync)
            {
                File.WriteAllText(path, line + Environment.NewLine, Encoding.UTF8);
            }

            return true;
        }

        public static bool TryLoad(
            string botInstanceName,
            out SmartMoneyPaperPosition paper,
            out decimal peakPnlPct)
        {
            paper = null;
            peakPnlPct = 0m;
            if (string.IsNullOrWhiteSpace(botInstanceName))
            {
                return false;
            }

            string path = BuildPath(botInstanceName);
            if (!File.Exists(path))
            {
                return false;
            }

            string line;
            lock (FileSync)
            {
                line = File.ReadAllLines(path, Encoding.UTF8).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
            }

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

            paper = new SmartMoneyPaperPosition
            {
                UniqueComment = parts[0],
                Symbol = parts[1],
                ExchangeId = parts[2],
                Direction = string.Equals(parts[3], "Short", StringComparison.OrdinalIgnoreCase)
                    ? SmartMoneyDirection.Short
                    : SmartMoneyDirection.Long,
                EntryPrice = ParseDecimal(parts[4]),
                Volume = ParseDecimal(parts[5]),
                EntryUtc = entryUtc.Value,
                EntrySignal = signal,
                CompositeScoreAtEntry = ParseDecimal(parts[7]),
                DivScoreAtEntry = ParseDecimal(parts[8])
            };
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

            if (openDeal != null)
            {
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
