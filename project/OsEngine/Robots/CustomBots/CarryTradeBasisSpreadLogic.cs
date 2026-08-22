/**
 * Basis mean-reversion / shadow counterfactual для PricePNL.
 * Pure logic + CSV store — без UI OsEngine.
 *
 * E (shadow): логируем adverse skip funding-carry + paper-оценку price-ориентации.
 * C (basis-bot): edge = спред цены, funding = налог в net-модели.
 */
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace OsEngine.Robots.Arbitrage
{
    public static class FundingSignalBasisBotVersion
    {
        public const string Version = "1.0.7";
        public const string BotName = "FundingSignalBasisSpreadBot";
        public const string LogName = "BasisSpread";
    }

    public enum CarryTradeEntryThesis
    {
        /// <summary>Классический PricePNL: funding − fees; adverse basis — риск-фильтр.</summary>
        FundingCarry = 0,

        /// <summary>Зеркало: long дешёвая / short дорогая биржа; funding в net как налог/бонус.</summary>
        BasisMeanReversion = 1
    }

    /// <summary>
    /// Классификация cross-exchange price basis (после выбранной ориентации ног).
    /// </summary>
    public static class CarryTradeBasisSpreadLogic
    {
        /// <summary>askLong &gt; bidShort — вход покупает дороже, чем продаёт (adverse).</summary>
        public static bool IsAdverseBasis(decimal askLong, decimal bidShort) =>
            askLong > 0m && bidShort > 0m && askLong > bidShort;

        public static bool IsFavorableBasis(decimal askLong, decimal bidShort) =>
            askLong > 0m && bidShort > 0m && askLong < bidShort;

        /// <summary>
        /// Signed basis %: (bidShort − askLong) / mid × 100.
        /// &gt;0 favorable, &lt;0 adverse.
        /// </summary>
        public static decimal CalculateSignedBasisPct(decimal askLong, decimal bidShort)
        {
            if (askLong <= 0m || bidShort <= 0m)
            {
                return 0m;
            }

            decimal mid = (askLong + bidShort) / 2m;
            if (mid <= 0m)
            {
                return 0m;
            }

            return (bidShort - askLong) / mid * 100m;
        }

        public static decimal CalculateAbsBasisPct(decimal askLong, decimal bidShort) =>
            Math.Abs(CalculateSignedBasisPct(askLong, bidShort));

        /// <summary>
        /// Garbage / mismatched instruments (пример ON 199%): |basis| &gt; sanity.
        /// </summary>
        public static bool IsGarbageBasis(decimal absBasisPct, decimal maxSanityPct) =>
            maxSanityPct > 0m && absBasisPct > maxSanityPct;

        /// <summary>
        /// Нужен ли вход basis-бота: favorable signed basis в [minBasis, stopAbs), не garbage.
        /// stopAbs=0 — без верхней отсечки (только min + sanity).
        /// </summary>
        public static bool ShouldEnterBasis(
            decimal askLong,
            decimal bidShort,
            decimal minBasisPct,
            decimal maxSanityPct,
            out decimal signedBasisPct,
            out string blockReason,
            decimal stopAbsBasisPct = 0m)
        {
            signedBasisPct = CalculateSignedBasisPct(askLong, bidShort);
            blockReason = string.Empty;

            if (askLong <= 0m || bidShort <= 0m)
            {
                blockReason = "нет цен ask/bid";
                return false;
            }

            decimal abs = Math.Abs(signedBasisPct);
            if (IsGarbageBasis(abs, maxSanityPct))
            {
                blockReason = $"garbage basis {abs:F3}% > sanity {maxSanityPct:F3}%";
                return false;
            }

            if (signedBasisPct < minBasisPct)
            {
                blockReason =
                    $"basis {signedBasisPct:F3}% < Min Basis {minBasisPct:F3}% " +
                    $"(нужен favorable askLong &lt; bidShort)";
                return false;
            }

            if (stopAbsBasisPct > 0m && signedBasisPct >= stopAbsBasisPct)
            {
                blockReason =
                    $"basis {signedBasisPct:F3}% ≥ Stop Abs {stopAbsBasisPct:F3}% " +
                    "(вход уже в зоне стопа)";
                return false;
            }

            return true;
        }

        /// <summary>
        /// Mark-to-market close: long sell у bid×(1−slip), short buy у ask×(1+slip).
        /// Совпадает с CarryTradeLimitCloseLogic, без округления шага цены.
        /// </summary>
        public static bool TryApplyCloseSlippageMarks(
            decimal bestBidLong,
            decimal bestAskShort,
            decimal closeSlippagePercent,
            out decimal exitLong,
            out decimal exitShort)
        {
            exitLong = 0m;
            exitShort = 0m;
            if (bestBidLong <= 0m || bestAskShort <= 0m)
            {
                return false;
            }

            decimal slip = closeSlippagePercent / 100m;
            if (slip < 0m)
            {
                slip = 0m;
            }

            exitLong = bestBidLong * (1m - slip);
            exitShort = bestAskShort * (1m + slip);
            return exitLong > 0m && exitShort > 0m;
        }

        /// <summary>
        /// Net edge % после round-trip fees: basis% + fundingPnl% − fees%.
        /// Funding может быть отрицательным (налог) или положительным (бонус).
        /// </summary>
        public static decimal CalculateNetBasisEdgePct(
            decimal signedBasisPct,
            decimal fundingPnlPct,
            decimal feesPct)
        {
            return signedBasisPct + fundingPnlPct - Math.Abs(feesPct);
        }

        /// <summary>
        /// Оценка funding PnL% на один settlement (OsEngine rates → fraction через CarryTradePnlLogic).
        /// Возвращает компонент в тех же единицах %, что и CalculatePairPnlPercent без fees.
        /// </summary>
        public static decimal EstimateFundingComponentPct(
            decimal fundingRateLongOsEngine,
            decimal fundingRateShortOsEngine,
            decimal volume,
            decimal askLong,
            decimal bidShort,
            bool includeShortLegFunding)
        {
            if (volume <= 0m || askLong <= 0m)
            {
                return 0m;
            }

            decimal fundingProfit = CarryTradePnlLogic.CalculateFundingProfit(
                fundingRateLongOsEngine,
                fundingRateShortOsEngine,
                volume,
                askLong,
                bidShort,
                includeShortLegFunding);

            decimal notional = (askLong + bidShort) * volume;
            if (notional <= 0m)
            {
                notional = askLong * volume * 2m;
            }

            if (notional <= 0m)
            {
                return 0m;
            }

            return fundingProfit / notional * 100m;
        }

        public static decimal EstimateRoundTripFeesPct(
            decimal volume,
            decimal askLong,
            decimal bidShort,
            decimal bidLong,
            decimal askShort,
            decimal commissionLongFraction,
            decimal commissionShortFraction)
        {
            if (volume <= 0m || askLong <= 0m)
            {
                return 0m;
            }

            decimal fees =
                askLong * volume * commissionLongFraction +
                bidShort * volume * commissionShortFraction +
                bidLong * volume * commissionLongFraction +
                askShort * volume * commissionShortFraction;

            decimal notional = (askLong + bidLong) * volume;
            if (notional <= 0m)
            {
                return 0m;
            }

            return fees / notional * 100m;
        }

        /// <summary>
        /// Односимвольный или чисто цифровой тикер (пример «4») — не торговать.
        /// </summary>
        public static bool IsUntradeableTicker(string coin)
        {
            if (string.IsNullOrWhiteSpace(coin))
            {
                return true;
            }

            string ticker = coin.Trim();
            if (ticker.Length <= 1)
            {
                return true;
            }

            for (int i = 0; i < ticker.Length; i++)
            {
                if (!char.IsDigit(ticker[i]))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Exit (v1.0.6):
        /// 1) adverse signed stop (basis развернулся против позиции);
        /// 2) TP по trading PnL (только если оценка известна);
        /// 3) converge только при известном non-negative trading;
        /// 4) soft time-stop — только при известном flat-or-better;
        /// 5) hard time-stop — только если тезис мёртв (signed ≤ exit) или нет котировок;
        /// 6) absolute time-stop — безусловный потолок hold, чтобы освободить MaxCoin (0=off).
        /// </summary>
        public static bool ShouldCloseBasisPosition(
            decimal signedBasisPctNow,
            decimal exitBasisPct,
            decimal pnlTradingUsdt,
            decimal minTradingProfitUsdt,
            decimal holdMinutes,
            decimal maxHoldMinutes,
            decimal stopAbsBasisPct,
            out string reason,
            decimal hardMaxHoldMinutes = 0m,
            bool convergeRequireNonNegativePnl = true,
            bool softTimeStopRequireNonNegativePnl = true,
            bool pnlKnown = true,
            decimal absoluteMaxHoldMinutes = 0m)
        {
            reason = string.Empty;

            if (stopAbsBasisPct > 0m && signedBasisPctNow <= -stopAbsBasisPct)
            {
                reason = $"basis stop {signedBasisPctNow:F3}% ≤ -{stopAbsBasisPct:F3}%";
                return true;
            }

            if (pnlKnown && pnlTradingUsdt > minTradingProfitUsdt)
            {
                reason = $"basis TP trading PnL {pnlTradingUsdt:F4} > {minTradingProfitUsdt:F4}";
                return true;
            }

            // Favorable entry сходится к 0 — не закрывать без известного PnL и не в минус.
            bool convergeOk = signedBasisPctNow <= exitBasisPct;
            if (convergeOk &&
                pnlKnown &&
                (!convergeRequireNonNegativePnl || pnlTradingUsdt >= 0m))
            {
                reason = $"basis converged {signedBasisPctNow:F3}% ≤ exit {exitBasisPct:F3}%";
                return true;
            }

            if (maxHoldMinutes > 0m && holdMinutes >= maxHoldMinutes)
            {
                if (pnlKnown &&
                    (!softTimeStopRequireNonNegativePnl || pnlTradingUsdt >= 0m))
                {
                    reason = softTimeStopRequireNonNegativePnl
                        ? $"basis time-stop hold={holdMinutes:F0}m ≥ {maxHoldMinutes:F0}m (flat+)"
                        : $"basis time-stop hold={holdMinutes:F0}m ≥ {maxHoldMinutes:F0}m";
                    return true;
                }
            }

            if (hardMaxHoldMinutes > 0m && holdMinutes >= hardMaxHoldMinutes)
            {
                bool thesisDead = signedBasisPctNow <= exitBasisPct;
                if (!pnlKnown || thesisDead)
                {
                    reason = !pnlKnown
                        ? $"basis hard time-stop hold={holdMinutes:F0}m ≥ {hardMaxHoldMinutes:F0}m (quotes unknown)"
                        : $"basis hard time-stop hold={holdMinutes:F0}m ≥ {hardMaxHoldMinutes:F0}m (thesis dead)";
                    return true;
                }
            }

            if (absoluteMaxHoldMinutes > 0m && holdMinutes >= absoluteMaxHoldMinutes)
            {
                reason =
                    $"basis hard time-stop (absolute) hold={holdMinutes:F0}m ≥ {absoluteMaxHoldMinutes:F0}m";
                return true;
            }

            return false;
        }

        /// <summary>Классификация exit_kind для basis_trades.csv.</summary>
        public static string ClassifyBasisExitKind(string exitDetail)
        {
            string d = exitDetail ?? string.Empty;
            if (d.IndexOf("hard time-stop", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "BasisHardTimeStop";
            }

            if (d.IndexOf("time-stop", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "BasisTimeStop";
            }

            if (d.IndexOf("basis TP", StringComparison.OrdinalIgnoreCase) >= 0 ||
                d.IndexOf("trading PnL", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "BasisTp";
            }

            if (d.IndexOf("converged", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "BasisConverged";
            }

            if (d.IndexOf("basis stop", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "BasisStop";
            }

            if (d.IndexOf("recovery", StringComparison.OrdinalIgnoreCase) >= 0 ||
                d.IndexOf("orphan", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "OrphanRecovery";
            }

            return "BasisOther";
        }
    }

    /// <summary>
    /// Ориентация ног по цене: long на более дешёвом ask, short на более дорогом bid.
    /// </summary>
    public static class CarryTradePriceBasisOrientation
    {
        /// <summary>
        /// До вызова pair.Long/Short указывают на текущие индексы; ask/bid — цены на этих ногах.
        /// После вызова long = cheaper ask, short = richer bid.
        /// </summary>
        public static bool EnsurePriceBasisOrientation(
            CarryTradePair pair,
            decimal askOnLongLeg,
            decimal bidOnLongLeg,
            decimal askOnShortLeg,
            decimal bidOnShortLeg,
            decimal fundingOnLongLeg,
            decimal fundingOnShortLeg,
            IReadOnlyList<string> screenerTabNames)
        {
            if (pair == null || screenerTabNames == null)
            {
                return false;
            }

            if (askOnLongLeg <= 0m || askOnShortLeg <= 0m)
            {
                return false;
            }

            // Уже long = cheaper ask?
            bool longIsCheaper = askOnLongLeg <= askOnShortLeg;
            if (longIsCheaper)
            {
                pair.FundingLong = fundingOnLongLeg;
                pair.FundingShort = fundingOnShortLeg;
                return false;
            }

            (pair.LongExIdx, pair.ShortExIdx) = (pair.ShortExIdx, pair.LongExIdx);
            (pair.LongExName, pair.ShortExName) = (pair.ShortExName, pair.LongExName);
            pair.FundingLong = fundingOnShortLeg;
            pair.FundingShort = fundingOnLongLeg;
            (pair.NextFundingTimeLong, pair.NextFundingTimeShort) =
                (pair.NextFundingTimeShort, pair.NextFundingTimeLong);
            CarryTradeLegMetricsLogic.SwapLegMetrics(pair);

            if (pair.LongExIdx >= 0 && pair.LongExIdx < screenerTabNames.Count)
            {
                pair.LongExName = screenerTabNames[pair.LongExIdx];
            }

            if (pair.ShortExIdx >= 0 && pair.ShortExIdx < screenerTabNames.Count)
            {
                pair.ShortExName = screenerTabNames[pair.ShortExIdx];
            }

            return true;
        }
    }

    public sealed class CarryTradeBasisShadowRow
    {
        public DateTime EventUtc { get; set; }
        public string EventKind { get; set; } = "skip";
        public string Coin { get; set; } = string.Empty;
        public string LongExchange { get; set; } = string.Empty;
        public string ShortExchange { get; set; } = string.Empty;
        public decimal AskLong { get; set; }
        public decimal BidShort { get; set; }
        public decimal BidLong { get; set; }
        public decimal AskShort { get; set; }
        public decimal PriceSpreadAbsPct { get; set; }
        public decimal SignedBasisPct { get; set; }
        public decimal FundingLong { get; set; }
        public decimal FundingShort { get; set; }
        public decimal SpreadFund { get; set; }
        public decimal FundingEdgePct { get; set; }
        public decimal FeesPct { get; set; }
        public decimal PriceOrientBasisPct { get; set; }
        public decimal PriceOrientFundingPct { get; set; }
        public decimal PriceOrientNetPct { get; set; }
        public decimal FilterLimitPct { get; set; }
        public bool IsGarbage { get; set; }
        public string TargetFundingUtc { get; set; } = string.Empty;
        public string Notes { get; set; } = string.Empty;
    }

    /// <summary>
    /// Append-only shadow CSV: Engine/Log/BasisShadow/basis_shadow.csv
    /// </summary>
    public static class CarryTradeBasisShadowStore
    {
        public const string DefaultDirectory = @"Engine\Log\BasisShadow";
        public const string CsvFileName = "basis_shadow.csv";

        private const string Header =
            "event_utc,event_kind,coin,long_exchange,short_exchange," +
            "ask_long,bid_short,bid_long,ask_short," +
            "price_spread_abs_pct,signed_basis_pct," +
            "funding_long,funding_short,spread_fund," +
            "funding_edge_pct,fees_pct," +
            "price_orient_basis_pct,price_orient_funding_pct,price_orient_net_pct," +
            "filter_limit_pct,is_garbage,target_funding_utc,notes";

        private static readonly object FileSync = new object();

        public static string BuildCsvPath(string directory = null) =>
            Path.Combine(directory ?? DefaultDirectory, CsvFileName);

        public static bool TryAppend(CarryTradeBasisShadowRow row, string directory = null)
        {
            if (row == null || string.IsNullOrWhiteSpace(row.Coin))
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
                if (!File.Exists(path) || new FileInfo(path).Length == 0)
                {
                    File.WriteAllText(path, Header + Environment.NewLine, Encoding.UTF8);
                }

                File.AppendAllText(path, FormatRow(row) + Environment.NewLine, Encoding.UTF8);
            }

            return true;
        }

        public static string FormatRow(CarryTradeBasisShadowRow row)
        {
            string Esc(string s) =>
                string.IsNullOrEmpty(s) ? string.Empty : s.Replace(',', ';').Replace('\n', ' ');

            string D(decimal v) => v.ToString(CultureInfo.InvariantCulture);
            string T(DateTime utc) =>
                utc.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

            return string.Join(",",
                T(row.EventUtc),
                Esc(row.EventKind),
                Esc(row.Coin),
                Esc(row.LongExchange),
                Esc(row.ShortExchange),
                D(row.AskLong),
                D(row.BidShort),
                D(row.BidLong),
                D(row.AskShort),
                D(row.PriceSpreadAbsPct),
                D(row.SignedBasisPct),
                D(row.FundingLong),
                D(row.FundingShort),
                D(row.SpreadFund),
                D(row.FundingEdgePct),
                D(row.FeesPct),
                D(row.PriceOrientBasisPct),
                D(row.PriceOrientFundingPct),
                D(row.PriceOrientNetPct),
                D(row.FilterLimitPct),
                row.IsGarbage ? "1" : "0",
                Esc(row.TargetFundingUtc),
                Esc(row.Notes));
        }

        /// <summary>
        /// Строит shadow-строку: funding-oriented skip + counterfactual price orientation.
        /// </summary>
        public static CarryTradeBasisShadowRow BuildSkipRow(
            string coin,
            string longEx,
            string shortEx,
            decimal askLong,
            decimal bidShort,
            decimal bidLong,
            decimal askShort,
            decimal fundingLongOsEngine,
            decimal fundingShortOsEngine,
            decimal volume,
            decimal commissionLongFraction,
            decimal commissionShortFraction,
            bool includeShortFunding,
            decimal filterLimitPct,
            decimal maxSanityPct,
            string targetFundingUtc,
            DateTime eventUtc)
        {
            decimal absSpread = CarryTradeOpenPriorityEvaluator.CalculatePriceLegSpreadPct(askLong, bidShort);
            decimal signed = CarryTradeBasisSpreadLogic.CalculateSignedBasisPct(askLong, bidShort);
            decimal feesPct = CarryTradeBasisSpreadLogic.EstimateRoundTripFeesPct(
                volume, askLong, bidShort, bidLong, askShort,
                commissionLongFraction, commissionShortFraction);
            decimal fundingEdge = CarryTradePnlLogic.CalculatePairPnlPercent(
                fundingLongOsEngine,
                fundingShortOsEngine,
                volume > 0m ? volume : 1m,
                askLong,
                bidShort,
                bidLong > 0m ? bidLong : askLong,
                askShort > 0m ? askShort : bidShort,
                commissionLongFraction,
                commissionShortFraction,
                includeShortFunding);

            // Counterfactual: swap legs → price orientation
            decimal poAskLong = askShort > 0m ? askShort : askLong;
            decimal poBidShort = bidLong > 0m ? bidLong : bidShort;
            decimal poBidLong = bidShort;
            decimal poAskShort = askLong;
            // After swap funding: former short becomes long
            decimal poFundLong = fundingShortOsEngine;
            decimal poFundShort = fundingLongOsEngine;
            decimal poBasis = CarryTradeBasisSpreadLogic.CalculateSignedBasisPct(poAskLong, poBidShort);
            decimal poFees = CarryTradeBasisSpreadLogic.EstimateRoundTripFeesPct(
                volume > 0m ? volume : 1m,
                poAskLong, poBidShort, poBidLong, poAskShort,
                commissionShortFraction, commissionLongFraction);
            decimal poFundPct = CarryTradeBasisSpreadLogic.EstimateFundingComponentPct(
                poFundLong, poFundShort,
                volume > 0m ? volume : 1m,
                poAskLong, poBidShort,
                includeShortFunding);
            decimal poNet = CarryTradeBasisSpreadLogic.CalculateNetBasisEdgePct(poBasis, poFundPct, poFees);

            bool garbage = CarryTradeBasisSpreadLogic.IsGarbageBasis(absSpread, maxSanityPct);

            return new CarryTradeBasisShadowRow
            {
                EventUtc = eventUtc,
                EventKind = "skip",
                Coin = coin ?? string.Empty,
                LongExchange = longEx ?? string.Empty,
                ShortExchange = shortEx ?? string.Empty,
                AskLong = askLong,
                BidShort = bidShort,
                BidLong = bidLong,
                AskShort = askShort,
                PriceSpreadAbsPct = absSpread,
                SignedBasisPct = signed,
                FundingLong = fundingLongOsEngine,
                FundingShort = fundingShortOsEngine,
                SpreadFund = fundingShortOsEngine - fundingLongOsEngine,
                FundingEdgePct = fundingEdge,
                FeesPct = feesPct,
                PriceOrientBasisPct = poBasis,
                PriceOrientFundingPct = poFundPct,
                PriceOrientNetPct = poNet,
                FilterLimitPct = filterLimitPct,
                IsGarbage = garbage,
                TargetFundingUtc = targetFundingUtc ?? string.Empty,
                Notes = garbage ? "garbage_sanity" : "adverse_funding_orient"
            };
        }
    }

    /// <summary>
    /// Throttle shadow CSV writes: 1 skip / coin / interval (bounded map + prune).
    /// </summary>
    public static class CarryTradeBasisShadowThrottle
    {
        public static bool ShouldLog(
            Dictionary<string, DateTime> lastByCoin,
            object sync,
            string coin,
            TimeSpan interval,
            DateTime nowUtc,
            TimeSpan pruneOlderThan)
        {
            if (string.IsNullOrWhiteSpace(coin) || lastByCoin == null || sync == null)
            {
                return false;
            }

            lock (sync)
            {
                PruneUnlocked(lastByCoin, nowUtc, pruneOlderThan);

                if (lastByCoin.TryGetValue(coin, out DateTime last) &&
                    last != DateTime.MinValue &&
                    (nowUtc - last) < interval)
                {
                    return false;
                }

                lastByCoin[coin] = nowUtc;
                return true;
            }
        }

        private static void PruneUnlocked(
            Dictionary<string, DateTime> map,
            DateTime nowUtc,
            TimeSpan olderThan)
        {
            if (map.Count == 0)
            {
                return;
            }

            var stale = new List<string>();
            foreach (var kv in map)
            {
                if (nowUtc - kv.Value > olderThan)
                {
                    stale.Add(kv.Key);
                }
            }

            for (int i = 0; i < stale.Count; i++)
            {
                map.Remove(stale[i]);
            }
        }
    }
}
