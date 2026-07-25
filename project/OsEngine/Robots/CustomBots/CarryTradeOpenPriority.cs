using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace OsEngine.Robots.Arbitrage
{
    public sealed class CarryTradeOpenPriorityResult
    {
        public int TotalScore { get; set; }
        public int PnlScore { get; set; }
        public int SpreadScore { get; set; }
        public int LiquidityScore { get; set; }
        public decimal PriceLegSpreadPct { get; set; }
        public bool HasBookLiquidity { get; set; }
        public string Tier { get; set; } = string.Empty;
        public string Mode { get; set; } = string.Empty;
        public decimal PnlPct { get; set; }

        public string FormatBreakdown()
        {
            if (Mode == CarryTradeOpenPriorityModes.Tier)
            {
                return $"tier={Tier} score={TotalScore} spread={PriceLegSpreadPct:F3}% liq={(HasBookLiquidity ? "ok" : "bad")}";
            }

            if (Mode == CarryTradeOpenPriorityModes.Pnl)
            {
                return $"pnl={PnlPct:F3}% spread={PriceLegSpreadPct:F3}% liq={(HasBookLiquidity ? "ok" : "bad")}";
            }

            return $"total={TotalScore} pnl={PnlScore} spread={SpreadScore}({PriceLegSpreadPct:F3}%) liq={LiquidityScore}";
        }
    }

    public sealed class CarryTradeOpenCandidate
    {
        public CarryTradePair Pair { get; set; }
        public decimal Pnl { get; set; }
        public CarryTradeOpenPriorityResult Priority { get; set; }
    }

    public static class CarryTradeOpenPriorityModes
    {
        public const string Off = "Off";
        public const string Score = "Score";
        public const string Tier = "Tier";
        public const string Pnl = "Best PNL";
    }

    public static class CarryTradeCoinLimitModes
    {
        public const string OneCoinOnly = "One coin only";
        public const string AnyCoins = "Any coins";
    }

    public static class CarryTradeOpenPriorityEvaluator
    {
        public static decimal CalculatePriceLegSpreadPct(decimal askLong, decimal bidShort)
        {
            if (askLong <= 0 || bidShort <= 0)
            {
                return 100m;
            }

            decimal mid = (askLong + bidShort) / 2m;
            if (mid <= 0)
            {
                return 100m;
            }

            return Math.Abs(askLong - bidShort) / mid * 100m;
        }

        public static int ScorePnl(decimal pnlPct, decimal minPnlPct)
        {
            decimal excess = pnlPct - minPnlPct;
            if (excess <= 0m)
            {
                return 5;
            }

            if (excess < 0.01m)
            {
                return 4;
            }

            if (excess < 0.02m)
            {
                return 3;
            }

            if (excess < 0.03m)
            {
                return 2;
            }

            if (excess < 0.05m)
            {
                return 1;
            }

            return 0;
        }

        public static int ScoreSpread(decimal spreadPct)
        {
            if (spreadPct <= 0.02m)
            {
                return 0;
            }

            if (spreadPct <= 0.05m)
            {
                return 1;
            }

            if (spreadPct <= 0.10m)
            {
                return 2;
            }

            if (spreadPct <= 0.20m)
            {
                return 3;
            }

            if (spreadPct <= 0.50m)
            {
                return 4;
            }

            return 5;
        }

        public static int ScoreLiquidity(bool hasLiquidity)
        {
            return hasLiquidity ? 0 : 15;
        }

        public static CarryTradeOpenPriorityResult EvaluateScore(
            decimal pnlPct,
            decimal minPnlPct,
            decimal askLong,
            decimal bidShort,
            bool hasBookLiquidity)
        {
            decimal spreadPct = CalculatePriceLegSpreadPct(askLong, bidShort);
            int pnlScore = ScorePnl(pnlPct, minPnlPct);
            int spreadScore = ScoreSpread(spreadPct);
            int liquidityScore = ScoreLiquidity(hasBookLiquidity);

            return new CarryTradeOpenPriorityResult
            {
                Mode = CarryTradeOpenPriorityModes.Score,
                PnlScore = pnlScore,
                SpreadScore = spreadScore,
                LiquidityScore = liquidityScore,
                TotalScore = pnlScore + spreadScore + liquidityScore,
                PriceLegSpreadPct = spreadPct,
                HasBookLiquidity = hasBookLiquidity
            };
        }

        public static CarryTradeOpenPriorityResult EvaluateTier(
            decimal pnlPct,
            decimal minPnlPct,
            decimal askLong,
            decimal bidShort,
            bool hasBookLiquidity)
        {
            decimal spreadPct = CalculatePriceLegSpreadPct(askLong, bidShort);
            string tier;
            int totalScore;

            if (hasBookLiquidity && pnlPct >= minPnlPct * 2m)
            {
                tier = "A";
                totalScore = 0;
            }
            else if (hasBookLiquidity && pnlPct >= minPnlPct)
            {
                tier = "B";
                totalScore = 5;
            }
            else
            {
                tier = "C";
                totalScore = 10;
            }

            return new CarryTradeOpenPriorityResult
            {
                Mode = CarryTradeOpenPriorityModes.Tier,
                Tier = tier,
                TotalScore = totalScore,
                PriceLegSpreadPct = spreadPct,
                HasBookLiquidity = hasBookLiquidity,
                PnlPct = pnlPct,
                PnlScore = ScorePnl(pnlPct, minPnlPct),
                SpreadScore = ScoreSpread(spreadPct),
                LiquidityScore = ScoreLiquidity(hasBookLiquidity)
            };
        }

        public static CarryTradeOpenPriorityResult EvaluatePnl(
            decimal pnlPct,
            decimal askLong,
            decimal bidShort,
            bool hasBookLiquidity)
        {
            decimal spreadPct = CalculatePriceLegSpreadPct(askLong, bidShort);

            return new CarryTradeOpenPriorityResult
            {
                Mode = CarryTradeOpenPriorityModes.Pnl,
                PnlPct = pnlPct,
                PriceLegSpreadPct = spreadPct,
                HasBookLiquidity = hasBookLiquidity
            };
        }

        public static int ParseMaxScoreThreshold(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return 6;
            }

            string digits = new string(value.Where(char.IsDigit).ToArray());
            return int.TryParse(digits, out int threshold) ? threshold : 6;
        }

        public static bool PassesThreshold(CarryTradeOpenPriorityResult priority, int maxScoreExclusive)
        {
            return priority.TotalScore < maxScoreExclusive;
        }
    }

    /// <summary>Доступная глубина стакана в пределах slip-limit (монеты + USDT notional).</summary>
    public sealed class OrderBookDepthSide
    {
        public decimal AvailableVolume { get; set; }
        public decimal AvailableUsdt { get; set; }
        public int LevelCount { get; set; }
        public bool HasDepth => AvailableVolume > 0m || AvailableUsdt > 0m;
    }

    /// <summary>Глубина обеих ног + notional ордера для оценки размера позиции.</summary>
    public sealed class OrderBookPairDepth
    {
        public OrderBookDepthSide Long { get; set; } = new OrderBookDepthSide();
        public OrderBookDepthSide Short { get; set; } = new OrderBookDepthSide();
        public decimal OrderLongUsdt { get; set; }
        public decimal OrderShortUsdt { get; set; }
        public decimal SlippagePct { get; set; }
        public bool HasAnyDepth => Long.HasDepth || Short.HasDepth;

        public decimal LongCoverRatio =>
            OrderLongUsdt > 0m ? Long.AvailableUsdt / OrderLongUsdt : 0m;

        public decimal ShortCoverRatio =>
            OrderShortUsdt > 0m ? Short.AvailableUsdt / OrderShortUsdt : 0m;
    }

    public static class OrderBookLiquidityHelper
    {
        public static bool HasLiquidityForBuyLevels(
            IReadOnlyList<(decimal Price, decimal Volume)> levels,
            decimal limitPrice,
            decimal requiredVolume)
        {
            if (levels == null || levels.Count == 0 || limitPrice <= 0 || requiredVolume <= 0)
            {
                return false;
            }

            decimal available = 0m;
            foreach (var level in levels)
            {
                if (level.Price > limitPrice)
                {
                    break;
                }

                available += level.Volume;
                if (available >= requiredVolume)
                {
                    return true;
                }
            }

            return false;
        }

        public static bool HasLiquidityForSellLevels(
            IReadOnlyList<(decimal Price, decimal Volume)> levels,
            decimal limitPrice,
            decimal requiredVolume)
        {
            if (levels == null || levels.Count == 0 || limitPrice <= 0 || requiredVolume <= 0)
            {
                return false;
            }

            decimal available = 0m;
            foreach (var level in levels)
            {
                if (level.Price < limitPrice)
                {
                    break;
                }

                available += level.Volume;
                if (available >= requiredVolume)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>Сумма asks с Price ≤ limit: объём и USDT (price×vol).</summary>
        public static OrderBookDepthSide MeasureBuyDepth(
            IReadOnlyList<(decimal Price, decimal Volume)> levels,
            decimal limitPrice)
        {
            var result = new OrderBookDepthSide();
            if (levels == null || levels.Count == 0 || limitPrice <= 0)
            {
                return result;
            }

            foreach (var level in levels)
            {
                if (level.Price <= 0 || level.Volume <= 0)
                {
                    continue;
                }

                if (level.Price > limitPrice)
                {
                    break;
                }

                result.AvailableVolume += level.Volume;
                result.AvailableUsdt += level.Price * level.Volume;
                result.LevelCount++;
            }

            return result;
        }

        /// <summary>Сумма bids с Price ≥ limit: объём и USDT (price×vol).</summary>
        public static OrderBookDepthSide MeasureSellDepth(
            IReadOnlyList<(decimal Price, decimal Volume)> levels,
            decimal limitPrice)
        {
            var result = new OrderBookDepthSide();
            if (levels == null || levels.Count == 0 || limitPrice <= 0)
            {
                return result;
            }

            foreach (var level in levels)
            {
                if (level.Price <= 0 || level.Volume <= 0)
                {
                    continue;
                }

                if (level.Price < limitPrice)
                {
                    break;
                }

                result.AvailableVolume += level.Volume;
                result.AvailableUsdt += level.Price * level.Volume;
                result.LevelCount++;
            }

            return result;
        }

        public static bool HasPairLiquidity(
            decimal askLong,
            decimal bidShort,
            decimal slippagePct,
            decimal volume,
            IReadOnlyList<(decimal Price, decimal Volume)> longAsks,
            IReadOnlyList<(decimal Price, decimal Volume)> shortBids)
        {
            if (volume <= 0 || askLong <= 0 || bidShort <= 0)
            {
                return false;
            }

            decimal slip = slippagePct / 100m;
            decimal buyLimit = askLong * (1m + slip);
            decimal sellLimit = bidShort * (1m - slip);

            bool longOk = HasLiquidityForBuyLevels(longAsks, buyLimit, volume);
            bool shortOk = HasLiquidityForSellLevels(shortBids, sellLimit, volume);
            return longOk && shortOk;
        }

        /// <summary>
        /// Глубина стакана в пределах slip-adjusted limit (как у HasPairLiquidity) + notional ордера.
        /// </summary>
        public static OrderBookPairDepth MeasurePairDepth(
            decimal askLong,
            decimal bidShort,
            decimal slippagePct,
            decimal volume,
            IReadOnlyList<(decimal Price, decimal Volume)> longAsks,
            IReadOnlyList<(decimal Price, decimal Volume)> shortBids)
        {
            var result = new OrderBookPairDepth
            {
                SlippagePct = slippagePct
            };

            if (askLong > 0 && volume > 0)
            {
                result.OrderLongUsdt = askLong * volume;
            }

            if (bidShort > 0 && volume > 0)
            {
                result.OrderShortUsdt = bidShort * volume;
            }

            if (askLong <= 0 || bidShort <= 0)
            {
                return result;
            }

            decimal slip = slippagePct / 100m;
            decimal buyLimit = askLong * (1m + slip);
            decimal sellLimit = bidShort * (1m - slip);

            result.Long = MeasureBuyDepth(longAsks, buyLimit);
            result.Short = MeasureSellDepth(shortBids, sellLimit);
            return result;
        }

        public static string FormatPairDepthLog(string coin, OrderBookPairDepth depth)
        {
            if (string.IsNullOrEmpty(coin) || depth == null)
            {
                return string.Empty;
            }

            var inv = CultureInfo.InvariantCulture;
            string longUsdt = depth.Long.HasDepth
                ? depth.Long.AvailableUsdt.ToString("F1", inv)
                : "n/a";
            string shortUsdt = depth.Short.HasDepth
                ? depth.Short.AvailableUsdt.ToString("F1", inv)
                : "n/a";
            string longCover = depth.OrderLongUsdt > 0m && depth.Long.HasDepth
                ? $" ×{depth.LongCoverRatio.ToString("F1", inv)}"
                : string.Empty;
            string shortCover = depth.OrderShortUsdt > 0m && depth.Short.HasDepth
                ? $" ×{depth.ShortCoverRatio.ToString("F1", inv)}"
                : string.Empty;

            return
                $"📊 {coin}: book depth @slip {depth.SlippagePct.ToString("F2", inv)}% " +
                $"long={longUsdt} USDT{longCover} | short={shortUsdt} USDT{shortCover} | " +
                $"order≈{(depth.OrderLongUsdt + depth.OrderShortUsdt).ToString("F1", inv)} USDT";
        }
    }

    /// <summary>
    /// Реализованное проскальзывание входа: факт цены исполнения ноги vs опорная цена
    /// (best ask для long, best bid для short) на момент решения. Знак «adverse»:
    /// положительный = исполнились хуже опорной (long купили дороже ask / short продали дешевле bid).
    /// </summary>
    public sealed class CarryTradeOpenSlippage
    {
        public decimal LongSlippagePct { get; set; }
        public decimal ShortSlippagePct { get; set; }
        public decimal TotalSlippagePct { get; set; }
        public decimal TolerancePct { get; set; }
        public decimal RefLong { get; set; }
        public decimal FillLong { get; set; }
        public decimal RefShort { get; set; }
        public decimal FillShort { get; set; }
        public bool HasLong { get; set; }
        public bool HasShort { get; set; }
        public bool HasAny => HasLong || HasShort;
    }

    public static class CarryTradeOpenSlippageLog
    {
        public static CarryTradeOpenSlippage Measure(
            decimal refLong,
            decimal fillLong,
            decimal refShort,
            decimal fillShort,
            decimal tolerancePct)
        {
            var result = new CarryTradeOpenSlippage
            {
                RefLong = refLong,
                FillLong = fillLong,
                RefShort = refShort,
                FillShort = fillShort,
                TolerancePct = tolerancePct
            };

            if (refLong > 0m && fillLong > 0m)
            {
                // Long = buy: платим больше ask → положительный adverse.
                result.LongSlippagePct = (fillLong - refLong) / refLong * 100m;
                result.HasLong = true;
            }

            if (refShort > 0m && fillShort > 0m)
            {
                // Short = sell: продаём ниже bid → положительный adverse.
                result.ShortSlippagePct = (refShort - fillShort) / refShort * 100m;
                result.HasShort = true;
            }

            result.TotalSlippagePct = result.LongSlippagePct + result.ShortSlippagePct;
            return result;
        }

        public static string Format(string coin, CarryTradeOpenSlippage slippage)
        {
            if (string.IsNullOrEmpty(coin) || slippage == null || !slippage.HasAny)
            {
                return string.Empty;
            }

            var inv = CultureInfo.InvariantCulture;
            const string pctFmt = "+0.000;-0.000;0.000";
            const string priceFmt = "0.########";

            string longPart = slippage.HasLong
                ? $"long {slippage.LongSlippagePct.ToString(pctFmt, inv)}% " +
                  $"({slippage.RefLong.ToString(priceFmt, inv)}→{slippage.FillLong.ToString(priceFmt, inv)})"
                : "long n/a";
            string shortPart = slippage.HasShort
                ? $"short {slippage.ShortSlippagePct.ToString(pctFmt, inv)}% " +
                  $"({slippage.RefShort.ToString(priceFmt, inv)}→{slippage.FillShort.ToString(priceFmt, inv)})"
                : "short n/a";

            return
                $"📉 {coin}: slippage реализ {slippage.TotalSlippagePct.ToString(pctFmt, inv)}% " +
                $"| {longPart} | {shortPart} " +
                $"| толеранс UI {slippage.TolerancePct.ToString("F2", inv)}%";
        }
    }

    /// <summary>
    /// Реализованное проскальзывание закрытия одной ноги: факт цены исполнения (ClosePrice)
    /// vs опорный touch на момент старта закрытия. При закрытии ноги идут в обратную сторону
    /// относительно входа: long закрывается ПРОДАЖЕЙ (опора — best bid, adverse+ = продали ниже
    /// bid), short закрывается ПОКУПКОЙ (опора — best ask, adverse+ = купили выше ask).
    /// </summary>
    public sealed class CarryTradeCloseSlippage
    {
        public bool IsLongLeg { get; set; }
        public decimal SlippagePct { get; set; }
        public decimal TolerancePct { get; set; }
        public decimal Ref { get; set; }
        public decimal Fill { get; set; }
        public bool HasData { get; set; }
    }

    public static class CarryTradeCloseSlippageLog
    {
        public static CarryTradeCloseSlippage MeasureLeg(
            bool isLongLeg,
            decimal reference,
            decimal fill,
            decimal tolerancePct)
        {
            var result = new CarryTradeCloseSlippage
            {
                IsLongLeg = isLongLeg,
                Ref = reference,
                Fill = fill,
                TolerancePct = tolerancePct
            };

            if (reference > 0m && fill > 0m)
            {
                // Close long = sell: продаём ниже bid → положительный adverse.
                // Close short = buy: покупаем выше ask → положительный adverse.
                result.SlippagePct = isLongLeg
                    ? (reference - fill) / reference * 100m
                    : (fill - reference) / reference * 100m;
                result.HasData = true;
            }

            return result;
        }

        public static string Format(string coin, CarryTradeCloseSlippage slippage)
        {
            if (string.IsNullOrEmpty(coin) || slippage == null || !slippage.HasData)
            {
                return string.Empty;
            }

            var inv = CultureInfo.InvariantCulture;
            const string pctFmt = "+0.000;-0.000;0.000";
            const string priceFmt = "0.########";

            string leg = slippage.IsLongLeg ? "long/sell" : "short/buy";

            return
                $"📉 {coin}: close slippage реализ {slippage.SlippagePct.ToString(pctFmt, inv)}% " +
                $"| {leg} ({slippage.Ref.ToString(priceFmt, inv)}→{slippage.Fill.ToString(priceFmt, inv)}) " +
                $"| толеранс UI {slippage.TolerancePct.ToString("F2", inv)}%";
        }
    }

    public static class CarryTradeOpenSelection
    {
        public static List<CarryTradeOpenCandidate> SortByPriority(IReadOnlyList<CarryTradeOpenCandidate> candidates)
        {
            return candidates
                .OrderBy(c => c.Priority.TotalScore)
                .ThenByDescending(c => c.Pnl)
                .ThenBy(c => c.Priority.PriceLegSpreadPct)
                .ThenByDescending(c => c.Pair.LiquidityScore)
                .ThenBy(c => c.Pair.SecurityName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public static List<CarryTradeOpenCandidate> SortByPnl(IReadOnlyList<CarryTradeOpenCandidate> candidates)
        {
            return candidates
                .OrderByDescending(c => c.Pnl)
                .ThenBy(c => c.Priority.PriceLegSpreadPct)
                .ThenByDescending(c => c.Pair.LiquidityScore)
                .ThenBy(c => c.Pair.SecurityName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public static List<CarryTradeOpenCandidate> ApplyCoinLimits(
            IReadOnlyList<CarryTradeOpenCandidate> sortedCandidates,
            bool oneCoinPerExchange,
            bool oneCoinGlobal)
        {
            if (sortedCandidates == null || sortedCandidates.Count == 0)
            {
                return new List<CarryTradeOpenCandidate>();
            }

            var working = sortedCandidates.ToList();

            if (oneCoinGlobal)
            {
                string bestCoin = working[0].Pair.SecurityName;
                working = working.Where(c => c.Pair.SecurityName == bestCoin).ToList();
            }

            if (!oneCoinPerExchange)
            {
                return working;
            }

            var selected = new List<CarryTradeOpenCandidate>();
            var exchangeCoins = new Dictionary<int, string>();

            foreach (var candidate in working)
            {
                var pair = candidate.Pair;

                if (exchangeCoins.TryGetValue(pair.LongExIdx, out string longCoin) &&
                    !string.Equals(longCoin, pair.SecurityName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (exchangeCoins.TryGetValue(pair.ShortExIdx, out string shortCoin) &&
                    !string.Equals(shortCoin, pair.SecurityName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                selected.Add(candidate);
                exchangeCoins[pair.LongExIdx] = pair.SecurityName;
                exchangeCoins[pair.ShortExIdx] = pair.SecurityName;
            }

            return selected;
        }

        /// <summary>
        /// Монета уже имеет owned open legs (другой settlement / повторный вход запрещён).
        /// </summary>
        public static bool CoinAlreadyHasOpenLegs(
            CarryTradePair candidate,
            IReadOnlyList<CarryTradePair> alreadyOpenPairs)
        {
            if (candidate == null || alreadyOpenPairs == null || alreadyOpenPairs.Count == 0)
            {
                return false;
            }

            foreach (CarryTradePair open in alreadyOpenPairs)
            {
                if (open == null || !OpenPositionConnectionPolicy.PairHasOpenLegs(open))
                {
                    continue;
                }

                if (string.Equals(open.SecurityName, candidate.SecurityName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Проверка coin-limit при поочерёдном открытии пар с разным funding.
        /// </summary>
        public static bool CanOpenPairWithCoinLimits(
            CarryTradePair candidate,
            IReadOnlyList<CarryTradePair> alreadyOpenPairs,
            bool oneCoinPerExchange,
            bool oneCoinGlobal,
            bool relaxAgainstOpenPositions = false)
        {
            if (candidate == null)
            {
                return false;
            }

            if (alreadyOpenPairs == null || alreadyOpenPairs.Count == 0)
            {
                return true;
            }

            if (relaxAgainstOpenPositions)
            {
                return !CoinAlreadyHasOpenLegs(candidate, alreadyOpenPairs);
            }

            if (oneCoinGlobal)
            {
                string allowedCoin = alreadyOpenPairs[0].SecurityName;
                if (!string.Equals(allowedCoin, candidate.SecurityName, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            if (!oneCoinPerExchange)
            {
                return true;
            }

            foreach (var open in alreadyOpenPairs)
            {
                if (open.LongExIdx == candidate.LongExIdx &&
                    !string.Equals(open.SecurityName, candidate.SecurityName, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                if (open.ShortExIdx == candidate.ShortExIdx &&
                    !string.Equals(open.SecurityName, candidate.SecurityName, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Группирует пары funding-окна по ближайшему settlement UTC (сравнение PNL только внутри слота).
        /// </summary>
        public static Dictionary<DateTime, List<CarryTradePair>> GroupByTargetFunding(
            IEnumerable<CarryTradePair> pairs,
            Func<CarryTradePair, DateTime> targetFundingUtc)
        {
            var groups = new Dictionary<DateTime, List<CarryTradePair>>();
            if (pairs == null || targetFundingUtc == null)
            {
                return groups;
            }

            foreach (CarryTradePair pair in pairs)
            {
                if (pair == null)
                {
                    continue;
                }

                DateTime key = targetFundingUtc(pair);
                if (key.Year <= 1970)
                {
                    continue;
                }

                if (!groups.TryGetValue(key, out List<CarryTradePair> list))
                {
                    list = new List<CarryTradePair>();
                    groups[key] = list;
                }

                list.Add(pair);
            }

            return groups;
        }

        /// <summary>
        /// Не более одной пары на монету за цикл открытия (первая после сортировки).
        /// </summary>
        public static List<CarryTradeOpenCandidate> ApplyOnePairPerSymbol(IReadOnlyList<CarryTradeOpenCandidate> candidates)
        {
            if (candidates == null || candidates.Count == 0)
            {
                return new List<CarryTradeOpenCandidate>();
            }

            var selected = new List<CarryTradeOpenCandidate>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var candidate in candidates)
            {
                if (seen.Add(candidate.Pair.SecurityName))
                {
                    selected.Add(candidate);
                }
            }

            return selected;
        }

        public const string BestPnlBookLiquiditySkipReason =
            "стакан: недостаточная ликвидность (Best PNL fallback)";

        /// <summary>
        /// Best PNL: идём по очереди сверху вниз; liq=bad → в bookRejectedCoins до конца funding-окна
        /// (settlement), следующая монета по PNL.
        /// </summary>
        public static List<CarryTradePair> SelectBestPnlWithBookLiquidityWalk(
            IReadOnlyList<CarryTradeOpenCandidate> candidates,
            HashSet<string> bookRejectedCoins,
            IDictionary<string, string> skippedReasons,
            bool onePerExchange,
            bool oneGlobal)
        {
            if (candidates == null || candidates.Count == 0)
            {
                return new List<CarryTradePair>();
            }

            List<CarryTradeOpenCandidate> sorted = ApplyOnePairPerSymbol(SortByPnl(candidates));
            var selected = new List<CarryTradePair>();

            if (oneGlobal)
            {
                foreach (CarryTradeOpenCandidate candidate in sorted)
                {
                    if (!TryAcceptBestPnlBookCandidate(
                            candidate,
                            bookRejectedCoins,
                            skippedReasons,
                            out _))
                    {
                        continue;
                    }

                    selected.Add(candidate.Pair);
                    break;
                }

                return selected;
            }

            if (!onePerExchange)
            {
                foreach (CarryTradeOpenCandidate candidate in sorted)
                {
                    if (!TryAcceptBestPnlBookCandidate(
                            candidate,
                            bookRejectedCoins,
                            skippedReasons,
                            out _))
                    {
                        continue;
                    }

                    selected.Add(candidate.Pair);
                }

                return selected;
            }

            var exchangeCoins = new Dictionary<int, string>();
            foreach (CarryTradeOpenCandidate candidate in sorted)
            {
                if (!TryAcceptBestPnlBookCandidate(
                        candidate,
                        bookRejectedCoins,
                        skippedReasons,
                        out _))
                {
                    continue;
                }

                CarryTradePair pair = candidate.Pair;
                if (exchangeCoins.TryGetValue(pair.LongExIdx, out string longCoin) &&
                    !string.Equals(longCoin, pair.SecurityName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (exchangeCoins.TryGetValue(pair.ShortExIdx, out string shortCoin) &&
                    !string.Equals(shortCoin, pair.SecurityName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                selected.Add(pair);
                exchangeCoins[pair.LongExIdx] = pair.SecurityName;
                exchangeCoins[pair.ShortExIdx] = pair.SecurityName;
            }

            return selected;
        }

        private static bool TryAcceptBestPnlBookCandidate(
            CarryTradeOpenCandidate candidate,
            HashSet<string> bookRejectedCoins,
            IDictionary<string, string> skippedReasons,
            out string coin)
        {
            coin = string.Empty;
            if (candidate?.Pair == null || !CarryTradePairCoinGuard.TryGetCoin(candidate.Pair, out coin))
            {
                return false;
            }

            if (bookRejectedCoins != null && bookRejectedCoins.Contains(coin))
            {
                return false;
            }

            bool hasBookLiquidity = candidate.Priority?.HasBookLiquidity ?? candidate.Pair.HasBookLiquidity;
            if (hasBookLiquidity)
            {
                return true;
            }

            bookRejectedCoins?.Add(coin);
            if (skippedReasons != null)
            {
                skippedReasons[coin] = BestPnlBookLiquiditySkipReason;
            }

            return false;
        }
    }

    /// <summary>
    /// Блокирует вход, если long-нога дороже short (askLong &gt; bidShort) и спред цены превышает порог.
    /// </summary>
    public static class CarryTradeEntrySpreadFilterLogic
    {
        public static bool ShouldBlockEntry(
            bool filterEnabled,
            decimal maxSpreadPct,
            decimal askLong,
            decimal bidShort,
            out decimal spreadPct,
            out string blockReason)
        {
            spreadPct = 0m;
            blockReason = string.Empty;

            if (!filterEnabled || maxSpreadPct <= 0m)
            {
                return false;
            }

            if (askLong <= 0m || bidShort <= 0m)
            {
                return false;
            }

            if (askLong <= bidShort)
            {
                return false;
            }

            spreadPct = CarryTradeOpenPriorityEvaluator.CalculatePriceLegSpreadPct(askLong, bidShort);
            if (spreadPct <= maxSpreadPct)
            {
                return false;
            }

            blockReason =
                $"askLong > bidShort, спред {spreadPct:F3}% > лимита {maxSpreadPct:F3}% " +
                $"(askLong={askLong}, bidShort={bidShort})";
            return true;
        }
    }

    /// <summary>
    /// На каждой бирже не более 1 Long + 1 Short (по screener index).
    /// Занятость: open legs и OpeningInProgress (передаёт caller в alreadyOpen).
    /// </summary>
    public static class CarryTradeExchangeDirectionSlotLogic
    {
        public const string SkipPrefix = "ex-slots";

        public static void CollectOccupiedSlots(
            IReadOnlyList<CarryTradePair> openPairs,
            HashSet<int> longOccupiedExIdx,
            HashSet<int> shortOccupiedExIdx)
        {
            if (openPairs == null || longOccupiedExIdx == null || shortOccupiedExIdx == null)
            {
                return;
            }

            foreach (CarryTradePair pair in openPairs)
            {
                if (pair == null)
                {
                    continue;
                }

                longOccupiedExIdx.Add(pair.LongExIdx);
                shortOccupiedExIdx.Add(pair.ShortExIdx);
            }
        }

        public static bool CanOpenPair(
            CarryTradePair candidate,
            HashSet<int> longOccupiedExIdx,
            HashSet<int> shortOccupiedExIdx,
            out string skipReason)
        {
            skipReason = string.Empty;
            if (candidate == null)
            {
                skipReason = $"{SkipPrefix}: нет пары";
                return false;
            }

            bool longBusy = longOccupiedExIdx != null &&
                            longOccupiedExIdx.Contains(candidate.LongExIdx);
            bool shortBusy = shortOccupiedExIdx != null &&
                             shortOccupiedExIdx.Contains(candidate.ShortExIdx);

            if (!longBusy && !shortBusy)
            {
                return true;
            }

            if (longBusy && shortBusy)
            {
                skipReason =
                    $"{SkipPrefix}: long busy ex={candidate.LongExIdx}, short busy ex={candidate.ShortExIdx}";
            }
            else if (longBusy)
            {
                skipReason = $"{SkipPrefix}: long busy ex={candidate.LongExIdx}";
            }
            else
            {
                skipReason = $"{SkipPrefix}: short busy ex={candidate.ShortExIdx}";
            }

            return false;
        }

        public static void OccupySlots(
            CarryTradePair pair,
            HashSet<int> longOccupiedExIdx,
            HashSet<int> shortOccupiedExIdx)
        {
            if (pair == null || longOccupiedExIdx == null || shortOccupiedExIdx == null)
            {
                return;
            }

            longOccupiedExIdx.Add(pair.LongExIdx);
            shortOccupiedExIdx.Add(pair.ShortExIdx);
        }

        public static bool CanOpenPairAgainstOpen(
            CarryTradePair candidate,
            IReadOnlyList<CarryTradePair> alreadyOpenPairs,
            out string skipReason)
        {
            var longOccupied = new HashSet<int>();
            var shortOccupied = new HashSet<int>();
            CollectOccupiedSlots(alreadyOpenPairs, longOccupied, shortOccupied);
            return CanOpenPair(candidate, longOccupied, shortOccupied, out skipReason);
        }

        /// <summary>
        /// Жадный отбор после сортировки: каждая выбранная пара занимает L/S слоты бирж.
        /// </summary>
        public static List<CarryTradeOpenCandidate> ApplyDirectionSlots(
            IReadOnlyList<CarryTradeOpenCandidate> sortedCandidates,
            IReadOnlyList<CarryTradePair> alreadyOpenPairs)
        {
            if (sortedCandidates == null || sortedCandidates.Count == 0)
            {
                return new List<CarryTradeOpenCandidate>();
            }

            var longOccupied = new HashSet<int>();
            var shortOccupied = new HashSet<int>();
            CollectOccupiedSlots(alreadyOpenPairs, longOccupied, shortOccupied);

            var selected = new List<CarryTradeOpenCandidate>();
            foreach (CarryTradeOpenCandidate candidate in sortedCandidates)
            {
                if (candidate?.Pair == null)
                {
                    continue;
                }

                if (!CanOpenPair(candidate.Pair, longOccupied, shortOccupied, out _))
                {
                    continue;
                }

                selected.Add(candidate);
                OccupySlots(candidate.Pair, longOccupied, shortOccupied);
            }

            return selected;
        }

        public static List<CarryTradePair> FilterPairsByDirectionSlots(
            IReadOnlyList<CarryTradePair> ranked,
            IReadOnlyList<CarryTradePair> alreadyOpenPairs,
            IDictionary<string, string> skippedReasons)
        {
            var selected = new List<CarryTradePair>();
            if (ranked == null || ranked.Count == 0)
            {
                return selected;
            }

            var longOccupied = new HashSet<int>();
            var shortOccupied = new HashSet<int>();
            CollectOccupiedSlots(alreadyOpenPairs, longOccupied, shortOccupied);

            foreach (CarryTradePair pair in ranked)
            {
                if (pair == null)
                {
                    continue;
                }

                if (!CanOpenPair(pair, longOccupied, shortOccupied, out string skipReason))
                {
                    if (skippedReasons != null &&
                        CarryTradePairCoinGuard.TryGetCoin(pair, out string coin) &&
                        !skippedReasons.ContainsKey(coin))
                    {
                        skippedReasons[coin] = skipReason;
                    }

                    continue;
                }

                selected.Add(pair);
                OccupySlots(pair, longOccupied, shortOccupied);
            }

            return selected;
        }
    }
}
