/*
 * Structure Break Squeeze — чистая логика + scan pipeline (фаза 1–3).
 * Executor (фаза 4) — StructureBreakSqueezeExecutorSupport / ExecutorBot.
 * Перегрев из hub / PumpDumpMetricsSnapshot (не pump_dump_signals.csv).
 * FundingRate — raw доля (как REST), не OsEngine ×100.
 */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using OsEngine.Robots.Arbitrage.FundingSignals;

namespace OsEngine.Robots.Arbitrage
{
    public static class StructureBreakSqueezeVersion
    {
        public const string Version = "0.4.2";
        public const string ScannerVersion = "0.3.2";
        public const string ExecutorVersion = "0.4.1";
        public const string ModuleName = "StructureBreakSqueeze";
        public const string ScannerBotName = "StructureBreakSqueezeScannerBot";
        public const string ExecutorBotName = "StructureBreakSqueezeExecutorBot";
        public const string UniqueCommentPrefix = "SBS_";
        public const string DefaultSignalsPath =
            @"C:\FundingArbitrageSignalsBot\data\signals\structure_break_signals.csv";
        public const string PumpDumpSignalsFileName = "pump_dump_signals.csv";
        public const string SmartMoneySignalsFileName = "smart_money_signals.csv";
        public const string CarrySignalsFileName = "current.csv";
    }

    public enum StructureBreakDirection
    {
        None = 0,
        Long = 1,
        Short = 2
    }

    public enum StructureBreakState
    {
        None = 0,
        OverheatShort = 1,
        OverheatLong = 2,
        WaveReady = 3,
        MssPending = 4,
        Armed = 5,
        Working = 6,
        Open = 7,
        Tp1Done = 8,
        Closed = 9,
        Dead = 10
    }

    public enum StructureBreakQuadrant
    {
        None = 0,
        PriceUpOiUp = 1,
        PriceUpOiDown = 2,
        PriceDownOiUp = 3,
        PriceDownOiDown = 4
    }

    public sealed class StructureBreakBar
    {
        public DateTime TimeUtc { get; set; }
        public decimal Open { get; set; }
        public decimal High { get; set; }
        public decimal Low { get; set; }
        public decimal Close { get; set; }
        public decimal Volume { get; set; }
    }

    public sealed class StructureBreakSwing
    {
        public int Index { get; set; }
        public DateTime TimeUtc { get; set; }
        public decimal Price { get; set; }
        public bool IsHigh { get; set; }
        public bool IsSignificant { get; set; }
    }

    public sealed class StructureBreakVolumeProfile
    {
        public decimal Poc { get; set; }
        public decimal Vah { get; set; }
        public decimal Val { get; set; }
        public decimal BinSize { get; set; }
        public decimal TotalVolume { get; set; }
        public decimal PocVolume { get; set; }
        public decimal VaVolumeRatio { get; set; }
        public IReadOnlyList<decimal> LvnPrices { get; set; } = Array.Empty<decimal>();
        public bool IsValid { get; set; }
        public string Reason { get; set; } = string.Empty;
    }

    public sealed class StructureBreakConfig
    {
        public int FractalN { get; set; } = 2;
        public int AtrPeriod { get; set; } = 14;
        public decimal SwingAtrMult { get; set; } = 1.0m;

        public decimal VaPercent { get; set; } = 70m;
        public decimal BinAtrFraction { get; set; } = 0.05m;
        public decimal LvnRatio { get; set; } = 0.20m;
        public decimal MinWaveAtrMult { get; set; } = 1.0m;

        public decimal MssMinAtr { get; set; } = 0.05m;
        public decimal MssMinBodyPct { get; set; } = 0.50m;

        public decimal OiOverheatPct24h { get; set; } = 8m;
        public decimal OiOverheatPct4h { get; set; } = 4m;
        /// <summary>0 = не требовать экстремальный funding (знак funding для направления сквиза остаётся).</summary>
        public decimal FundingAbsFloor { get; set; }
        public decimal FundingAbsurdCap { get; set; } = 0.003m;
        public decimal MinVolumeSpikeRatio { get; set; } = 1.8m;
        public decimal MaxClimaxWickPct { get; set; } = 0.45m;
        public decimal CrowdedLong { get; set; } = 1.6m;
        public decimal CrowdedShort { get; set; } = 0.75m;
        public decimal MinOpenInterestUsdt { get; set; } = 5_000_000m;
        public decimal MinVolume24hUsdt { get; set; } = 20_000_000m;
        public decimal MaxSpreadBps { get; set; } = 8m;

        public decimal OiConfirmDropPct { get; set; } = 3m;
        public int OiConfirmConsecutiveDrops { get; set; } = 3;
        public bool OiConfirmFailOpenOnSparseData { get; set; } = true;
        public int WaveMaxAgeHours { get; set; } = 48;
        public int SpikeMedianBars { get; set; } = 20;
        public int PriceLookbackBars { get; set; } = 24;

        public decimal MaxStopPct { get; set; } = 4.0m;
        public decimal MinRr { get; set; } = 1.5m;
        public decimal MakerFee { get; set; } = 0.0002m;
        public decimal TakerFee { get; set; } = 0.0005m;
        public decimal RiskPct { get; set; } = 1.0m;
        public decimal Tp1R { get; set; } = 1.0m;
        public decimal Tp1MinR { get; set; } = 0.8m;
        public decimal Tp2RFallback { get; set; } = 1.8m;

        public int EntryTtlMinutes { get; set; } = 90;
        public int CoinCooldownMinutes { get; set; } = 180;
        public int SignalTtlMinutes { get; set; } = 90;
        public int MaxHoldMinutes { get; set; } = 360;
        public decimal Tp1VolumePct { get; set; } = 50m;
        public bool AllowStopEntry { get; set; }
    }

    public sealed class StructureBreakOverheatSnapshot
    {
        public string Symbol { get; set; } = string.Empty;
        public string ExchangeId { get; set; } = string.Empty;
        public decimal MarkPrice { get; set; }
        public decimal OpenInterestUsdt { get; set; }
        public decimal Volume24hUsdt { get; set; }
        public decimal FundingRate { get; set; }
        public decimal? FundingPercentileAbs { get; set; }
        public decimal OiChange24hPct { get; set; }
        public decimal OiChange4hPct { get; set; }
        public decimal PriceChangePct { get; set; }
        public decimal VolumeSpikeRatio { get; set; } = 1m;
        public decimal ExtremeBarWickPct { get; set; }
        public bool ExtremeIsDoji { get; set; }
        public decimal LsRatioAccounts { get; set; }
        public decimal LsRatioTop { get; set; }
        public decimal SpreadBps { get; set; }
    }

    public sealed class StructureBreakOverheatResult
    {
        public StructureBreakDirection Direction { get; set; }
        public StructureBreakQuadrant Quadrant { get; set; }
        public bool IsOverheat { get; set; }
        public decimal Score { get; set; }
        public string Reason { get; set; } = string.Empty;
    }

    public sealed class StructureBreakRiskDecision
    {
        public bool Accepted { get; set; }
        public decimal StopPct { get; set; }
        public decimal RrGross { get; set; }
        public decimal RrAfterFees { get; set; }
        public decimal Qty { get; set; }
        public string Reason { get; set; } = string.Empty;
    }

    public sealed class StructureBreakStateTransition
    {
        public StructureBreakState State { get; set; }
        public DateTime? CooldownUntilUtc { get; set; }
        public string Reason { get; set; } = string.Empty;
    }

    public sealed class StructureBreakSignalRecord
    {
        public string Symbol { get; set; } = string.Empty;
        public string ExchangeId { get; set; } = string.Empty;
        public string Direction { get; set; } = string.Empty;
        public DateTime WaveStartUtc { get; set; }
        public DateTime ExtremeUtc { get; set; }
        public decimal ExtremePx { get; set; }
        public decimal Poc { get; set; }
        public decimal Vah { get; set; }
        public decimal Val { get; set; }
        public decimal MssLevel { get; set; }
        public decimal StopPx { get; set; }
        public decimal Tp1Px { get; set; }
        public decimal Tp2Px { get; set; }
        public decimal OiAtExtreme { get; set; }
        public decimal Funding { get; set; }
        public decimal LsAccounts { get; set; }
        public decimal Score { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public DateTime ValidUntilUtc { get; set; }
    }

    public static class StructureBreakAtr
    {
        public static decimal Compute(IReadOnlyList<StructureBreakBar> bars, int period)
        {
            if (bars == null || period < 1 || bars.Count < period + 1)
            {
                return 0m;
            }

            decimal trSum = 0m;
            for (int i = 1; i <= period; i++)
            {
                trSum += TrueRange(bars[i], bars[i - 1].Close);
            }

            decimal atr = trSum / period;
            for (int i = period + 1; i < bars.Count; i++)
            {
                atr = (atr * (period - 1) + TrueRange(bars[i], bars[i - 1].Close)) / period;
            }

            return atr;
        }

        public static decimal TrueRange(StructureBreakBar bar, decimal prevClose)
        {
            if (bar == null)
            {
                return 0m;
            }

            decimal hl = bar.High - bar.Low;
            decimal hc = Abs(bar.High - prevClose);
            decimal lc = Abs(bar.Low - prevClose);
            return Max(hl, Max(hc, lc));
        }

        public static decimal Abs(decimal value) => value < 0m ? -value : value;

        public static decimal Max(decimal a, decimal b) => a >= b ? a : b;

        public static decimal Min(decimal a, decimal b) => a <= b ? a : b;
    }

    public static class StructureBreakSwingLogic
    {
        public static List<StructureBreakSwing> FindSwings(
            IReadOnlyList<StructureBreakBar> bars,
            StructureBreakConfig config,
            decimal? atrOverride = null)
        {
            var result = new List<StructureBreakSwing>();
            if (bars == null || config == null)
            {
                return result;
            }

            int n = config.FractalN < 1 ? 1 : config.FractalN;
            if (bars.Count < n * 2 + 1)
            {
                return result;
            }

            decimal atr = atrOverride ?? StructureBreakAtr.Compute(bars, config.AtrPeriod);
            var raw = new List<StructureBreakSwing>();

            for (int i = n; i <= bars.Count - 1 - n; i++)
            {
                if (IsFractalHigh(bars, i, n))
                {
                    raw.Add(MakeSwing(bars, i, isHigh: true));
                }

                if (IsFractalLow(bars, i, n))
                {
                    raw.Add(MakeSwing(bars, i, isHigh: false));
                }
            }

            raw.Sort((a, b) => a.Index.CompareTo(b.Index));

            StructureBreakSwing lastHigh = null;
            StructureBreakSwing lastLow = null;
            foreach (StructureBreakSwing swing in raw)
            {
                StructureBreakSwing opposite = swing.IsHigh ? lastLow : lastHigh;
                if (opposite == null || atr <= 0m)
                {
                    swing.IsSignificant = opposite == null;
                }
                else
                {
                    decimal amplitude = StructureBreakAtr.Abs(swing.Price - opposite.Price);
                    swing.IsSignificant = amplitude >= config.SwingAtrMult * atr;
                }

                if (swing.IsHigh)
                {
                    lastHigh = swing;
                }
                else
                {
                    lastLow = swing;
                }

                result.Add(swing);
            }

            return result;
        }

        public static bool IsFractalHigh(IReadOnlyList<StructureBreakBar> bars, int index, int n)
        {
            if (!HasFractalWindow(bars, index, n))
            {
                return false;
            }

            decimal high = bars[index].High;
            for (int j = 1; j <= n; j++)
            {
                if (high <= bars[index - j].High || high <= bars[index + j].High)
                {
                    return false;
                }
            }

            return true;
        }

        public static bool IsFractalLow(IReadOnlyList<StructureBreakBar> bars, int index, int n)
        {
            if (!HasFractalWindow(bars, index, n))
            {
                return false;
            }

            decimal low = bars[index].Low;
            for (int j = 1; j <= n; j++)
            {
                if (low >= bars[index - j].Low || low >= bars[index + j].Low)
                {
                    return false;
                }
            }

            return true;
        }

        private static bool HasFractalWindow(IReadOnlyList<StructureBreakBar> bars, int index, int n)
        {
            return bars != null && n >= 1 && index >= n && index <= bars.Count - 1 - n;
        }

        private static StructureBreakSwing MakeSwing(IReadOnlyList<StructureBreakBar> bars, int index, bool isHigh)
        {
            StructureBreakBar bar = bars[index];
            return new StructureBreakSwing
            {
                Index = index,
                TimeUtc = bar.TimeUtc,
                Price = isHigh ? bar.High : bar.Low,
                IsHigh = isHigh
            };
        }
    }

    public static class StructureBreakVolumeProfileLogic
    {
        public static StructureBreakVolumeProfile Build(
            IReadOnlyList<StructureBreakBar> bars,
            StructureBreakConfig config,
            decimal atr,
            decimal tickSize = 0m)
        {
            var invalid = new StructureBreakVolumeProfile { Reason = "invalid input" };
            if (bars == null || bars.Count == 0 || config == null)
            {
                return invalid;
            }

            decimal minLow = bars[0].Low;
            decimal maxHigh = bars[0].High;
            decimal totalVolume = 0m;
            for (int i = 0; i < bars.Count; i++)
            {
                StructureBreakBar bar = bars[i];
                if (bar.High < bar.Low || bar.Volume < 0m)
                {
                    return new StructureBreakVolumeProfile { Reason = "bad bar" };
                }

                if (bar.Low < minLow)
                {
                    minLow = bar.Low;
                }

                if (bar.High > maxHigh)
                {
                    maxHigh = bar.High;
                }

                totalVolume += bar.Volume;
            }

            if (totalVolume <= 0m)
            {
                return new StructureBreakVolumeProfile { Reason = "zero volume" };
            }

            decimal range = maxHigh - minLow;
            if (atr > 0m && range < config.MinWaveAtrMult * atr)
            {
                return new StructureBreakVolumeProfile { Reason = "wave too narrow" };
            }

            decimal binSize = tickSize > 0m ? tickSize : atr * config.BinAtrFraction;
            if (binSize <= 0m)
            {
                return new StructureBreakVolumeProfile { Reason = "bin size" };
            }

            int binCount = (int)decimal.Floor(range / binSize) + 1;
            if (binCount < 1)
            {
                binCount = 1;
            }

            var volumes = new decimal[binCount];
            foreach (StructureBreakBar bar in bars)
            {
                int first = BinIndex(bar.Low, minLow, binSize, binCount);
                int last = BinIndex(bar.High, minLow, binSize, binCount);
                if (last < first)
                {
                    int tmp = first;
                    first = last;
                    last = tmp;
                }

                int span = last - first + 1;
                decimal share = bar.Volume / span;
                for (int b = first; b <= last; b++)
                {
                    volumes[b] += share;
                }
            }

            int pocIndex = 0;
            decimal pocVolume = volumes[0];
            for (int i = 1; i < binCount; i++)
            {
                if (volumes[i] > pocVolume)
                {
                    pocVolume = volumes[i];
                    pocIndex = i;
                }
            }

            decimal target = totalVolume * (config.VaPercent / 100m);
            int vaLow = pocIndex;
            int vaHigh = pocIndex;
            decimal covered = pocVolume;
            while (covered < target && (vaLow > 0 || vaHigh < binCount - 1))
            {
                decimal below = vaLow > 0 ? volumes[vaLow - 1] : -1m;
                decimal above = vaHigh < binCount - 1 ? volumes[vaHigh + 1] : -1m;
                if (above > below)
                {
                    vaHigh++;
                    covered += volumes[vaHigh];
                }
                else if (below > above)
                {
                    vaLow--;
                    covered += volumes[vaLow];
                }
                else if (vaLow > 0 && vaHigh < binCount - 1)
                {
                    vaLow--;
                    vaHigh++;
                    covered += volumes[vaLow] + volumes[vaHigh];
                }
                else if (vaLow > 0)
                {
                    vaLow--;
                    covered += volumes[vaLow];
                }
                else
                {
                    vaHigh++;
                    covered += volumes[vaHigh];
                }
            }

            var lvn = new List<decimal>();
            decimal lvnCap = pocVolume * config.LvnRatio;
            for (int i = 0; i < binCount; i++)
            {
                if (volumes[i] < lvnCap)
                {
                    lvn.Add(BinLow(minLow, i, binSize));
                }
            }

            decimal vah = BinHigh(minLow, vaHigh, binSize);
            if (vah > maxHigh)
            {
                vah = maxHigh;
            }

            return new StructureBreakVolumeProfile
            {
                IsValid = true,
                BinSize = binSize,
                TotalVolume = totalVolume,
                PocVolume = pocVolume,
                Poc = BinCenter(minLow, pocIndex, binSize),
                Val = BinLow(minLow, vaLow, binSize),
                Vah = vah,
                VaVolumeRatio = totalVolume <= 0m ? 0m : covered / totalVolume,
                LvnPrices = lvn,
                Reason = "ok"
            };
        }

        private static int BinIndex(decimal price, decimal minLow, decimal binSize, int binCount)
        {
            int idx = (int)decimal.Floor((price - minLow) / binSize);
            if (idx < 0)
            {
                return 0;
            }

            if (idx >= binCount)
            {
                return binCount - 1;
            }

            return idx;
        }

        private static decimal BinLow(decimal minLow, int index, decimal binSize)
        {
            return minLow + index * binSize;
        }

        private static decimal BinHigh(decimal minLow, int index, decimal binSize)
        {
            return minLow + (index + 1) * binSize;
        }

        private static decimal BinCenter(decimal minLow, int index, decimal binSize)
        {
            return minLow + (index + 0.5m) * binSize;
        }
    }

    public static class StructureBreakMssLogic
    {
        public static bool IsLongMss(
            StructureBreakBar bar,
            decimal lhLevel,
            decimal atrLtf,
            StructureBreakConfig config)
        {
            if (bar == null || config == null || lhLevel <= 0m)
            {
                return false;
            }

            if (bar.Close <= lhLevel || bar.Close <= bar.Open)
            {
                return false;
            }

            decimal range = bar.High - bar.Low;
            if (range <= 0m)
            {
                return false;
            }

            decimal body = bar.Close - bar.Open;
            if (body < config.MssMinBodyPct * range)
            {
                return false;
            }

            decimal atr = atrLtf < 0m ? 0m : atrLtf;
            return bar.Close - lhLevel >= config.MssMinAtr * atr;
        }

        public static bool IsShortMss(
            StructureBreakBar bar,
            decimal hlLevel,
            decimal atrLtf,
            StructureBreakConfig config)
        {
            if (bar == null || config == null || hlLevel <= 0m)
            {
                return false;
            }

            if (bar.Close >= hlLevel || bar.Close >= bar.Open)
            {
                return false;
            }

            decimal range = bar.High - bar.Low;
            if (range <= 0m)
            {
                return false;
            }

            decimal body = bar.Open - bar.Close;
            if (body < config.MssMinBodyPct * range)
            {
                return false;
            }

            decimal atr = atrLtf < 0m ? 0m : atrLtf;
            return hlLevel - bar.Close >= config.MssMinAtr * atr;
        }

        public static bool IsWickOnlyLong(StructureBreakBar bar, decimal lhLevel)
        {
            return bar != null && bar.High > lhLevel && bar.Close <= lhLevel;
        }

        public static bool IsWickOnlyShort(StructureBreakBar bar, decimal hlLevel)
        {
            return bar != null && bar.Low < hlLevel && bar.Close >= hlLevel;
        }

        public static bool IsLongReclaim(StructureBreakBar nextBar, decimal lhLevel)
        {
            return nextBar != null && nextBar.Close <= lhLevel;
        }

        public static bool IsShortReclaim(StructureBreakBar nextBar, decimal hlLevel)
        {
            return nextBar != null && nextBar.Close >= hlLevel;
        }
    }

    public static class StructureBreakOverheatLogic
    {
        public static StructureBreakQuadrant ResolveQuadrant(decimal priceChangePct, decimal oiChangePct)
        {
            bool priceUp = priceChangePct > 0m;
            bool priceDown = priceChangePct < 0m;
            bool oiUp = oiChangePct > 0m;
            bool oiDown = oiChangePct < 0m;

            if (priceUp && oiUp)
            {
                return StructureBreakQuadrant.PriceUpOiUp;
            }

            if (priceUp && oiDown)
            {
                return StructureBreakQuadrant.PriceUpOiDown;
            }

            if (priceDown && oiUp)
            {
                return StructureBreakQuadrant.PriceDownOiUp;
            }

            if (priceDown && oiDown)
            {
                return StructureBreakQuadrant.PriceDownOiDown;
            }

            return StructureBreakQuadrant.None;
        }

        public static StructureBreakOverheatResult Evaluate(
            StructureBreakOverheatSnapshot snap,
            StructureBreakConfig config,
            bool requireClimax = true)
        {
            var none = new StructureBreakOverheatResult
            {
                Direction = StructureBreakDirection.None,
                Reason = "no input"
            };

            if (snap == null || config == null)
            {
                return none;
            }

            decimal oiChg = DominantOiChange(snap);
            StructureBreakQuadrant quadrant = ResolveQuadrant(snap.PriceChangePct, oiChg);
            none.Quadrant = quadrant;

            if (snap.OpenInterestUsdt < config.MinOpenInterestUsdt ||
                snap.Volume24hUsdt < config.MinVolume24hUsdt)
            {
                none.Reason = "liquidity filter";
                return none;
            }

            if (snap.SpreadBps > config.MaxSpreadBps)
            {
                none.Reason = "spread";
                return none;
            }

            if (quadrant == StructureBreakQuadrant.PriceUpOiDown)
            {
                none.Reason = "covering not crowding";
                return none;
            }

            if (quadrant == StructureBreakQuadrant.PriceDownOiDown)
            {
                none.Reason = "already unwinding";
                return none;
            }

            if (!IsOiOverheat(snap, config))
            {
                none.Reason = "oi not overheat";
                return none;
            }

            if (requireClimax)
            {
                if (snap.VolumeSpikeRatio < config.MinVolumeSpikeRatio || snap.ExtremeIsDoji)
                {
                    none.Reason = "volume climax";
                    return none;
                }

                if (snap.ExtremeBarWickPct > config.MaxClimaxWickPct)
                {
                    none.Reason = "climax wick";
                    return none;
                }
            }

            decimal absFunding = StructureBreakAtr.Abs(snap.FundingRate);
            if (absFunding > config.FundingAbsurdCap)
            {
                none.Reason = "funding absurd";
                return none;
            }

            if (config.FundingAbsFloor > 0m)
            {
                decimal fundingFloor = config.FundingAbsFloor;
                if (snap.FundingPercentileAbs.HasValue && snap.FundingPercentileAbs.Value > fundingFloor)
                {
                    fundingFloor = snap.FundingPercentileAbs.Value;
                }

                if (absFunding < fundingFloor)
                {
                    none.Reason = "funding not extreme";
                    return none;
                }
            }

            bool shortSqueeze = quadrant == StructureBreakQuadrant.PriceDownOiUp
                                && snap.FundingRate < 0m
                                && snap.LsRatioAccounts > 0m
                                && snap.LsRatioAccounts <= config.CrowdedShort;

            bool longSqueeze = quadrant == StructureBreakQuadrant.PriceUpOiUp
                               && snap.FundingRate > 0m
                               && snap.LsRatioAccounts >= config.CrowdedLong;

            if (longSqueeze)
            {
                return new StructureBreakOverheatResult
                {
                    IsOverheat = true,
                    Direction = StructureBreakDirection.Short,
                    Quadrant = quadrant,
                    Score = Score(snap, config, isShortTrade: true),
                    Reason = "long squeeze overheat"
                };
            }

            if (shortSqueeze)
            {
                return new StructureBreakOverheatResult
                {
                    IsOverheat = true,
                    Direction = StructureBreakDirection.Long,
                    Quadrant = quadrant,
                    Score = Score(snap, config, isShortTrade: false),
                    Reason = "short squeeze overheat"
                };
            }

            if ((quadrant == StructureBreakQuadrant.PriceUpOiUp && snap.FundingRate > 0m) ||
                (quadrant == StructureBreakQuadrant.PriceDownOiUp && snap.FundingRate < 0m))
            {
                none.Reason = "ls not crowded";
                return none;
            }

            none.Reason = "no overheat";
            return none;
        }

        private static decimal DominantOiChange(StructureBreakOverheatSnapshot snap)
        {
            decimal abs24 = StructureBreakAtr.Abs(snap.OiChange24hPct);
            decimal abs4 = StructureBreakAtr.Abs(snap.OiChange4hPct);
            return abs4 > abs24 ? snap.OiChange4hPct : snap.OiChange24hPct;
        }

        private static bool IsOiOverheat(StructureBreakOverheatSnapshot snap, StructureBreakConfig config)
        {
            return snap.OiChange24hPct >= config.OiOverheatPct24h
                   || snap.OiChange4hPct >= config.OiOverheatPct4h;
        }

        private static decimal Score(
            StructureBreakOverheatSnapshot snap,
            StructureBreakConfig config,
            bool isShortTrade)
        {
            decimal oiPart = Clamp01(StructureBreakAtr.Abs(DominantOiChange(snap)) / (config.OiOverheatPct24h * 2m));
            decimal fundPart = config.FundingAbsFloor > 0m
                ? Clamp01(StructureBreakAtr.Abs(snap.FundingRate) / config.FundingAbsFloor)
                : 0m;
            decimal volPart = Clamp01((snap.VolumeSpikeRatio - 1m) / (config.MinVolumeSpikeRatio - 1m + 0.0001m));
            decimal lsPart;
            if (isShortTrade)
            {
                lsPart = Clamp01((snap.LsRatioAccounts - config.CrowdedLong + 0.2m) / 1m);
            }
            else
            {
                lsPart = snap.LsRatioAccounts > 0m
                    ? Clamp01((config.CrowdedShort - snap.LsRatioAccounts + 0.2m) / 0.5m)
                    : 0m;
            }

            return 0.30m * oiPart + 0.30m * fundPart + 0.25m * lsPart + 0.15m * volPart;
        }

        private static decimal Clamp01(decimal value)
        {
            if (value < 0m)
            {
                return 0m;
            }

            if (value > 1m)
            {
                return 1m;
            }

            return value;
        }
    }

    public sealed class StructureBreakHubEnrichment
    {
        public decimal OiChange4hPct { get; set; }
        public decimal SpreadBps { get; set; }
        public decimal? FundingPercentileAbs { get; set; }
        public decimal ExtremeBarWickPct { get; set; }
        public bool ExtremeIsDoji { get; set; }
        public StructureBreakBar ExtremeBar { get; set; }
    }

    public sealed class StructureBreakOverheatCandidate
    {
        public PumpDumpMetricsSnapshot Source { get; set; }
        public StructureBreakOverheatSnapshot Snapshot { get; set; }
        public StructureBreakOverheatResult Result { get; set; }
    }

    public static class StructureBreakClimaxBarLogic
    {
        public static bool IsDoji(StructureBreakBar bar)
        {
            return bar == null || bar.High <= bar.Low;
        }

        public static decimal WickPctInTrend(StructureBreakBar bar, bool priceUp)
        {
            if (IsDoji(bar))
            {
                return 1m;
            }

            decimal range = bar.High - bar.Low;
            decimal wick = priceUp
                ? bar.High - StructureBreakAtr.Max(bar.Open, bar.Close)
                : StructureBreakAtr.Min(bar.Open, bar.Close) - bar.Low;
            if (wick < 0m)
            {
                wick = 0m;
            }

            return wick / range;
        }
    }

    public static class StructureBreakOverheatMapper
    {
        public static StructureBreakOverheatSnapshot FromPumpDump(
            PumpDumpMetricsSnapshot snap,
            StructureBreakHubEnrichment enrichment = null)
        {
            if (snap == null)
            {
                return null;
            }

            enrichment = enrichment ?? new StructureBreakHubEnrichment();
            bool priceUp = snap.PriceChangePct > 0m;
            bool doji;
            decimal wick;
            if (enrichment.ExtremeBar != null)
            {
                doji = StructureBreakClimaxBarLogic.IsDoji(enrichment.ExtremeBar);
                wick = StructureBreakClimaxBarLogic.WickPctInTrend(enrichment.ExtremeBar, priceUp);
            }
            else
            {
                doji = enrichment.ExtremeIsDoji;
                wick = enrichment.ExtremeBarWickPct;
            }

            return new StructureBreakOverheatSnapshot
            {
                Symbol = snap.Symbol ?? string.Empty,
                ExchangeId = snap.ExchangeId ?? string.Empty,
                MarkPrice = snap.MarkPrice,
                OpenInterestUsdt = snap.OpenInterest * snap.MarkPrice,
                Volume24hUsdt = snap.Volume24h,
                FundingRate = snap.FundingRate,
                FundingPercentileAbs = enrichment.FundingPercentileAbs,
                OiChange24hPct = snap.OiChangePct ?? 0m,
                OiChange4hPct = enrichment.OiChange4hPct,
                PriceChangePct = snap.PriceChangePct,
                VolumeSpikeRatio = snap.VolumeSpikeRatio <= 0m ? 1m : snap.VolumeSpikeRatio,
                ExtremeBarWickPct = wick,
                ExtremeIsDoji = doji,
                LsRatioAccounts = snap.LsRatioAccounts,
                LsRatioTop = snap.LsRatioTop,
                SpreadBps = enrichment.SpreadBps
            };
        }

        public static StructureBreakOverheatSnapshot FromFundingRow(
            FundingMetricsRow row,
            decimal priceChangePct = 0m,
            decimal volumeSpikeRatio = 1m,
            StructureBreakHubEnrichment enrichment = null,
            DateTime? observedAtUtc = null)
        {
            PumpDumpMetricsSnapshot pd = PumpDumpMetricsMapper.FromFundingRow(
                row,
                priceChangePct,
                volumeSpikeRatio,
                observedAtUtc);
            return FromPumpDump(pd, enrichment);
        }

        public static StructureBreakOverheatResult EvaluatePumpDump(
            PumpDumpMetricsSnapshot snap,
            StructureBreakConfig config = null,
            StructureBreakHubEnrichment enrichment = null)
        {
            return StructureBreakOverheatLogic.Evaluate(
                FromPumpDump(snap, enrichment),
                config ?? new StructureBreakConfig());
        }

        public static StructureBreakOverheatResult EvaluateFundingRow(
            FundingMetricsRow row,
            decimal priceChangePct = 0m,
            decimal volumeSpikeRatio = 1m,
            StructureBreakConfig config = null,
            StructureBreakHubEnrichment enrichment = null)
        {
            return EvaluatePumpDump(
                PumpDumpMetricsMapper.FromFundingRow(row, priceChangePct, volumeSpikeRatio),
                config,
                enrichment);
        }

        public static List<StructureBreakOverheatCandidate> SelectCrowdUniverse(
            IReadOnlyList<PumpDumpMetricsSnapshot> snaps,
            StructureBreakConfig config = null,
            int maxCount = 0)
        {
            config = config ?? new StructureBreakConfig();
            var selected = new List<StructureBreakOverheatCandidate>();
            if (snaps == null)
            {
                return selected;
            }

            foreach (PumpDumpMetricsSnapshot snap in snaps)
            {
                StructureBreakOverheatSnapshot mapped = FromPumpDump(snap);
                StructureBreakOverheatResult result = StructureBreakOverheatLogic.Evaluate(
                    mapped,
                    config,
                    requireClimax: false);
                if (result == null || !result.IsOverheat)
                {
                    continue;
                }

                selected.Add(new StructureBreakOverheatCandidate
                {
                    Source = snap,
                    Snapshot = mapped,
                    Result = result
                });
            }

            selected.Sort((a, b) => b.Result.Score.CompareTo(a.Result.Score));
            if (maxCount > 0 && selected.Count > maxCount)
            {
                selected.RemoveRange(maxCount, selected.Count - maxCount);
            }

            return selected;
        }

        public static List<StructureBreakOverheatCandidate> SelectOverheatUniverse(
            IReadOnlyList<PumpDumpMetricsSnapshot> snaps,
            StructureBreakConfig config = null,
            int maxCount = 0)
        {
            config = config ?? new StructureBreakConfig();
            var selected = new List<StructureBreakOverheatCandidate>();
            if (snaps == null)
            {
                return selected;
            }

            foreach (PumpDumpMetricsSnapshot snap in snaps)
            {
                StructureBreakOverheatSnapshot mapped = FromPumpDump(snap);
                StructureBreakOverheatResult result = StructureBreakOverheatLogic.Evaluate(mapped, config);
                if (result == null || !result.IsOverheat)
                {
                    continue;
                }

                selected.Add(new StructureBreakOverheatCandidate
                {
                    Source = snap,
                    Snapshot = mapped,
                    Result = result
                });
            }

            selected.Sort((a, b) => b.Result.Score.CompareTo(a.Result.Score));
            if (maxCount > 0 && selected.Count > maxCount)
            {
                selected.RemoveRange(maxCount, selected.Count - maxCount);
            }

            return selected;
        }
    }

    public static class StructureBreakOiConfirmLogic
    {
        public static bool IsDropConfirmed(decimal oiNow, decimal oiAtExtreme, StructureBreakConfig config)
        {
            if (config == null || oiAtExtreme <= 0m)
            {
                return false;
            }

            return oiNow <= oiAtExtreme * (1m - config.OiConfirmDropPct / 100m);
        }

        public static bool HasConsecutiveDrops(IReadOnlyList<decimal> oiChronological, int requiredCount)
        {
            if (oiChronological == null || requiredCount < 2 || oiChronological.Count < requiredCount)
            {
                return false;
            }

            int start = oiChronological.Count - requiredCount;
            for (int i = start + 1; i < oiChronological.Count; i++)
            {
                if (oiChronological[i] >= oiChronological[i - 1])
                {
                    return false;
                }
            }

            return true;
        }

        public static bool IsConfirmed(
            decimal oiNow,
            decimal oiAtExtreme,
            IReadOnlyList<decimal> oiChronological,
            StructureBreakConfig config)
        {
            if (config == null || IsInvalidated(oiNow, oiAtExtreme))
            {
                return false;
            }

            if (IsDropConfirmed(oiNow, oiAtExtreme, config)
                || HasConsecutiveDrops(oiChronological, config.OiConfirmConsecutiveDrops))
            {
                return true;
            }

            if (oiChronological == null || oiChronological.Count < config.OiConfirmConsecutiveDrops)
            {
                return config.OiConfirmFailOpenOnSparseData;
            }

            return false;
        }

        public static bool IsInvalidated(decimal oiNow, decimal oiAtExtreme)
        {
            return oiAtExtreme > 0m && oiNow > oiAtExtreme;
        }
    }

    public static class StructureBreakRiskLogic
    {
        public static decimal StopDistancePct(decimal entry, decimal stop)
        {
            if (entry <= 0m)
            {
                return 0m;
            }

            return StructureBreakAtr.Abs(entry - stop) / entry * 100m;
        }

        public static decimal RoundTripFeeRate(StructureBreakConfig config, bool aggressiveEntry)
        {
            if (config == null)
            {
                return 0m;
            }

            return aggressiveEntry ? config.TakerFee * 2m : config.MakerFee + config.TakerFee;
        }

        public static decimal RrAfterFees(
            StructureBreakDirection direction,
            decimal entry,
            decimal stop,
            decimal tp1,
            StructureBreakConfig config,
            bool aggressiveEntry = false)
        {
            decimal risk;
            decimal reward;
            if (direction == StructureBreakDirection.Long)
            {
                risk = entry - stop;
                reward = tp1 - entry;
            }
            else if (direction == StructureBreakDirection.Short)
            {
                risk = stop - entry;
                reward = entry - tp1;
            }
            else
            {
                return 0m;
            }

            if (risk <= 0m)
            {
                return 0m;
            }

            decimal feeAbs = entry * RoundTripFeeRate(config, aggressiveEntry);
            decimal denom = risk + feeAbs;
            if (denom <= 0m)
            {
                return 0m;
            }

            return (reward - feeAbs) / denom;
        }

        public static decimal RrGross(
            StructureBreakDirection direction,
            decimal entry,
            decimal stop,
            decimal tp1)
        {
            decimal risk;
            decimal reward;
            if (direction == StructureBreakDirection.Long)
            {
                risk = entry - stop;
                reward = tp1 - entry;
            }
            else if (direction == StructureBreakDirection.Short)
            {
                risk = stop - entry;
                reward = entry - tp1;
            }
            else
            {
                return 0m;
            }

            return risk <= 0m ? 0m : reward / risk;
        }

        public static decimal TargetTp1(StructureBreakDirection direction, decimal entry, decimal stop, StructureBreakConfig config)
        {
            decimal r = config == null ? 1m : config.Tp1R;
            decimal risk = StructureBreakAtr.Abs(entry - stop);
            return direction == StructureBreakDirection.Short
                ? entry - risk * r
                : entry + risk * r;
        }

        public static StructureBreakRiskDecision Evaluate(
            StructureBreakDirection direction,
            decimal entry,
            decimal stop,
            decimal tp1,
            StructureBreakConfig config,
            decimal equity = 0m,
            decimal contractValue = 1m,
            decimal minQty = 0m,
            bool aggressiveEntry = false)
        {
            var skip = new StructureBreakRiskDecision { Reason = "invalid" };
            if (config == null || direction == StructureBreakDirection.None || entry <= 0m)
            {
                return skip;
            }

            if (direction == StructureBreakDirection.Long && stop >= entry)
            {
                skip.Reason = "stop side";
                return skip;
            }

            if (direction == StructureBreakDirection.Short && stop <= entry)
            {
                skip.Reason = "stop side";
                return skip;
            }

            decimal stopPct = StopDistancePct(entry, stop);
            decimal rrGross = RrGross(direction, entry, stop, tp1);
            decimal rrNet = RrAfterFees(direction, entry, stop, tp1, config, aggressiveEntry);
            var decision = new StructureBreakRiskDecision
            {
                StopPct = stopPct,
                RrGross = rrGross,
                RrAfterFees = rrNet
            };

            if (stopPct > config.MaxStopPct)
            {
                decision.Reason = "stop too wide";
                return decision;
            }

            if (rrNet < config.MinRr)
            {
                decision.Reason = "rr after fees";
                return decision;
            }

            if (equity > 0m)
            {
                decimal riskAbs = StructureBreakAtr.Abs(entry - stop);
                if (riskAbs <= 0m || contractValue <= 0m)
                {
                    decision.Reason = "qty";
                    return decision;
                }

                decision.Qty = (equity * (config.RiskPct / 100m)) / riskAbs / contractValue;
                if (decision.Qty < minQty)
                {
                    decision.Reason = "qty below min";
                    return decision;
                }
            }

            decision.Accepted = true;
            decision.Reason = "ok";
            return decision;
        }
    }

    public static class StructureBreakStateMachine
    {
        public static bool ShouldWriteToCsv(StructureBreakState state)
        {
            return state == StructureBreakState.Armed;
        }

        public static StructureBreakState OnMssDetected(StructureBreakState current)
        {
            return current == StructureBreakState.WaveReady
                ? StructureBreakState.MssPending
                : current;
        }

        public static StructureBreakState OnReclaim(StructureBreakState current)
        {
            return current == StructureBreakState.MssPending
                ? StructureBreakState.WaveReady
                : current;
        }

        public static StructureBreakState OnOiConfirm(StructureBreakState current)
        {
            return current == StructureBreakState.MssPending
                ? StructureBreakState.Armed
                : current;
        }

        public static StructureBreakState OnOiInvalidated(StructureBreakState current)
        {
            if (current == StructureBreakState.MssPending ||
                current == StructureBreakState.WaveReady ||
                current == StructureBreakState.Armed)
            {
                return StructureBreakState.Dead;
            }

            return current;
        }

        public static StructureBreakStateTransition OnArmedTtl(
            StructureBreakState current,
            DateTime armedAtUtc,
            DateTime nowUtc,
            StructureBreakConfig config)
        {
            return OnEntryTtl(current, armedAtUtc, nowUtc, config);
        }

        public static StructureBreakStateTransition OnEntryTtl(
            StructureBreakState current,
            DateTime armedAtUtc,
            DateTime nowUtc,
            StructureBreakConfig config)
        {
            if (config == null ||
                (current != StructureBreakState.Armed && current != StructureBreakState.Working))
            {
                return new StructureBreakStateTransition { State = current };
            }

            if (nowUtc < armedAtUtc.AddMinutes(config.EntryTtlMinutes))
            {
                return new StructureBreakStateTransition { State = current };
            }

            return new StructureBreakStateTransition
            {
                State = StructureBreakState.Dead,
                CooldownUntilUtc = nowUtc.AddMinutes(config.CoinCooldownMinutes),
                Reason = "entry ttl"
            };
        }

        public static StructureBreakState OnLimitWorking(StructureBreakState current)
        {
            return current == StructureBreakState.Armed
                ? StructureBreakState.Working
                : current;
        }

        public static StructureBreakState OnFill(StructureBreakState current)
        {
            if (current == StructureBreakState.Armed || current == StructureBreakState.Working)
            {
                return StructureBreakState.Open;
            }

            return current;
        }

        public static StructureBreakState OnTp1(StructureBreakState current)
        {
            return current == StructureBreakState.Open
                ? StructureBreakState.Tp1Done
                : current;
        }

        public static StructureBreakState OnClosed(StructureBreakState current)
        {
            if (current == StructureBreakState.Open || current == StructureBreakState.Tp1Done)
            {
                return StructureBreakState.Closed;
            }

            return current;
        }
    }

    public static class StructureBreakSignalCsvWriter
    {
        public static readonly string[] CsvColumns =
        {
            "symbol", "exchange", "direction",
            "wave_start_utc", "extreme_utc", "extreme_px",
            "poc", "vah", "val", "mss_level",
            "stop_px", "tp1_px", "tp2_px",
            "oi_at_extreme", "funding", "ls_accounts", "score",
            "created_at", "valid_until_utc"
        };

        public static string WriteFile(string path, IReadOnlyList<StructureBreakSignalRecord> signals)
        {
            if (StructureBreakSignalCsvParser.IsForeignSignalsPath(path))
            {
                throw new InvalidOperationException(
                    "StructureBreak scanner cannot write pump_dump / smart_money / current.csv");
            }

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

        public static IReadOnlyList<string> BuildLines(IReadOnlyList<StructureBreakSignalRecord> signals)
        {
            var lines = new List<string> { string.Join(",", CsvColumns) };
            foreach (StructureBreakSignalRecord signal in signals ?? Array.Empty<StructureBreakSignalRecord>())
            {
                lines.Add(string.Join(",",
                    signal.Symbol,
                    signal.ExchangeId,
                    signal.Direction,
                    FormatIso(signal.WaveStartUtc),
                    FormatIso(signal.ExtremeUtc),
                    Dec(signal.ExtremePx),
                    Dec(signal.Poc),
                    Dec(signal.Vah),
                    Dec(signal.Val),
                    Dec(signal.MssLevel),
                    Dec(signal.StopPx),
                    Dec(signal.Tp1Px),
                    Dec(signal.Tp2Px),
                    Dec(signal.OiAtExtreme),
                    Dec(signal.Funding),
                    Dec(signal.LsAccounts),
                    Dec(signal.Score),
                    FormatIso(signal.CreatedAt),
                    FormatIso(signal.ValidUntilUtc)));
            }

            return lines;
        }

        public static string FormatIso(DateTime dt)
        {
            return dt.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        }

        private static string Dec(decimal value)
        {
            return value.ToString(CultureInfo.InvariantCulture);
        }
    }

    public static class StructureBreakSignalCsvParser
    {
        public static List<StructureBreakSignalRecord> ParseFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || IsForeignSignalsPath(path) || !File.Exists(path))
            {
                return new List<StructureBreakSignalRecord>();
            }

            return ParseLines(File.ReadAllLines(path, Encoding.UTF8));
        }

        public static string BuildFingerprint(IReadOnlyList<StructureBreakSignalRecord> records)
        {
            if (records == null || records.Count == 0)
            {
                return string.Empty;
            }

            return string.Join("|", records.Select(r =>
                $"{r.Symbol}:{r.ExchangeId}:{r.Direction}:{r.Poc:F8}:{r.Score:F4}:{StructureBreakSignalCsvWriter.FormatIso(r.CreatedAt)}"));
        }

        public static List<StructureBreakSignalRecord> ParseLines(IReadOnlyList<string> lines)
        {
            var result = new List<StructureBreakSignalRecord>();
            if (lines == null || lines.Count < 2)
            {
                return result;
            }

            Dictionary<string, int> columnIndex = BuildColumnIndex(lines[0]);
            for (int i = 1; i < lines.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(lines[i]))
                {
                    continue;
                }

                StructureBreakSignalRecord record = ParseRecord(lines[i].Split(','), columnIndex);
                if (record != null)
                {
                    result.Add(record);
                }
            }

            return result;
        }

        public static bool IsForeignSignalsPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return false;
            }

            string name = Path.GetFileName(path);
            return string.Equals(name, StructureBreakSqueezeVersion.PumpDumpSignalsFileName, StringComparison.OrdinalIgnoreCase)
                   || string.Equals(name, StructureBreakSqueezeVersion.SmartMoneySignalsFileName, StringComparison.OrdinalIgnoreCase)
                   || string.Equals(name, StructureBreakSqueezeVersion.CarrySignalsFileName, StringComparison.OrdinalIgnoreCase);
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

        private static StructureBreakSignalRecord ParseRecord(
            IReadOnlyList<string> fields,
            IReadOnlyDictionary<string, int> columnIndex)
        {
            string symbol = GetField(fields, columnIndex, "symbol");
            string exchange = GetField(fields, columnIndex, "exchange");
            string direction = GetField(fields, columnIndex, "direction");
            if (string.IsNullOrWhiteSpace(symbol) ||
                string.IsNullOrWhiteSpace(exchange) ||
                string.IsNullOrWhiteSpace(direction))
            {
                return null;
            }

            return new StructureBreakSignalRecord
            {
                Symbol = symbol.Trim(),
                ExchangeId = exchange.Trim().ToLowerInvariant(),
                Direction = direction.Trim(),
                WaveStartUtc = ParseDateTime(GetField(fields, columnIndex, "wave_start_utc")) ?? DateTime.MinValue,
                ExtremeUtc = ParseDateTime(GetField(fields, columnIndex, "extreme_utc")) ?? DateTime.MinValue,
                ExtremePx = ParseDecimal(GetField(fields, columnIndex, "extreme_px")),
                Poc = ParseDecimal(GetField(fields, columnIndex, "poc")),
                Vah = ParseDecimal(GetField(fields, columnIndex, "vah")),
                Val = ParseDecimal(GetField(fields, columnIndex, "val")),
                MssLevel = ParseDecimal(GetField(fields, columnIndex, "mss_level")),
                StopPx = ParseDecimal(GetField(fields, columnIndex, "stop_px")),
                Tp1Px = ParseDecimal(GetField(fields, columnIndex, "tp1_px")),
                Tp2Px = ParseDecimal(GetField(fields, columnIndex, "tp2_px")),
                OiAtExtreme = ParseDecimal(GetField(fields, columnIndex, "oi_at_extreme")),
                Funding = ParseDecimal(GetField(fields, columnIndex, "funding")),
                LsAccounts = ParseDecimal(GetField(fields, columnIndex, "ls_accounts")),
                Score = ParseDecimal(GetField(fields, columnIndex, "score")),
                CreatedAt = ParseDateTime(GetField(fields, columnIndex, "created_at")) ?? DateTime.UtcNow,
                ValidUntilUtc = ParseDateTime(GetField(fields, columnIndex, "valid_until_utc")) ?? DateTime.UtcNow
            };
        }

        private static string GetField(
            IReadOnlyList<string> fields,
            IReadOnlyDictionary<string, int> columnIndex,
            string name)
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
    }
}
