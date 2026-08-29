/**
 * Вспомогательная логика для FundingSignalCarryTradeBot.
 * Вынесена в отдельный файл для unit-тестирования без UI OsEngine.
 */
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Newtonsoft.Json;
using OsEngine.Logging;
using OsEngine.Robots.Arbitrage.FundingSignals;

namespace OsEngine.Robots.Arbitrage
{
    public static class FundingSignalBotVersion
    {
        public const string Version = "1.6.161";
        /// <summary>Идентификатор типа в OsEngine ([Bot], GetNameStrategyType).</summary>
        public const string BotName = "FundingSignalCarryTradeBot";
        /// <summary>Имя core-слоя в логах (не путать с отдельным экземпляром бота).</summary>
        public const string LogName = "CarryTradeCore";
    }

    /// <summary>
    /// Гейты диагностических логов. Legacy независим от Debug (вариант A).
    /// Legacy — уже закрытые инциденты / антипаттерны (WARM, pin, PNL CHECK, OI Δ).
    /// </summary>
    public static class CarryTradeDebugLogGate
    {
        public static bool ShouldLogDebug(bool enableDebugLogs) => enableDebugLogs;

        public static bool ShouldLogLegacyDebug(bool enableLegacyDebugLogs) => enableLegacyDebugLogs;
    }


    /// <summary>
    /// Версия production-executor FundingSignalCarryTradePNLBot.
    /// Вход, CSV, Connect/diff-only warm — наследуются от FundingSignalCarryTradeBot (core
    /// <see cref="FundingSignalBotVersion.Version"/>); здесь версионируется релиз PNL-executor'а
    /// (закрытие, armed, settlement-отчёт) и принятые наследником улучшения core.
    /// </summary>
    public static class FundingSignalPnlBotVersion
    {
        public const string Version = "1.3.147";
        public const string BotName = "FundingSignalCarryTradePNLBot";
    }

    /// <summary>
    /// Paper sibling executor: predictive entry + PNL exit.
    /// Тот же current.csv, что PricePNL. Запрет только на два Live одновременно.
    /// </summary>
    public static class FundingSignalPredictiveBotVersion
    {
        public const string Version = "0.1.6";
        public const string BotName = "FundingSignalPredictiveCarryTradeBot";
        public const string LogName = "Predictive";
        public const string DefaultSignalsPath =
            @"C:\FundingArbitrageSignalsBot\data\signals\current.csv";
        public const string ShadowDirectory = @"Engine\Log\PredictiveBotShadow";
    }

    /// <summary>
    /// Объединённый блок-лист TradFi-монет: параметр бота + динамика с Binance + базовый дефолт.
    /// </summary>
    public static class TradFiCoinRegistry
    {
        // Базовые монеты TradFi-перпов Binance (contractType=TRADIFI_PERPETUAL) на 2026-07-16
        // + кросс-биржевые equity-перпы вне Binance (UNH и т.п. на OKX/Bitget).
        public const string DefaultTradFiCoins =
            "AAOI, AAPL, ADBE, ALAB, AMAT, AMD, AMZN, ANTHROPIC, APP, ARM, ASML, ASTS, AVGO, AXTI, BABA, " +
            "BBX, BE, BMNR, BNC, BOT, BRKB, BSP, BX, BZ, CAT, CBRS, CIEN, CL, COHR, COIN, COPPER, COST, " +
            "CRCL, CRDO, CRM, CRWD, CRWV, CSCO, DELL, DIS, DKNG, DRAM, EBAY, EWJ, EWT, EWY, EWZ, FLEX, " +
            "FLNC, FWDI, GEV, GLW, GME, GOOGL, HD, HIMS, HOOD, HPE, HYUNDAI, IBM, INTC, INTW, IREN, IWM, " +
            "JPM, KLAC, KORU, KSTR, LITE, LLY, LRCX, META, MRVL, MSFT, MSTR, MU, MUU, MVLL, NATGAS, NBIS, " +
            "NFLX, NOK, NOW, NVDA, NVO, ONDS, OPENAI, ORCL, PAYP, PLTR, QCOM, QNTX, QQQ, RIVN, RKLB, " +
            "SAMSUNG, SKHY, SKHYNIX, SMCI, SNDK, SNOW, SNXX, SONY, SOXL, SOXS, SPCX, SPY, SQQQ, STRC, " +
            "STXX, TER, TQQQ, TSLA, TSM, TTWO, TXN, TZA, UBER, UNH, URNM, USAR, UVXY, V, VRT, WDC, WEN, " +
            "WMT, XAG, XAU, XBI, XLE, XPD, XPT, ZM";

        public static HashSet<string> BuildMergedSet(string parameterCsv, IReadOnlyCollection<string> dynamicCoins)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            MergeCsv(set, parameterCsv);
            MergeCsv(set, DefaultTradFiCoins);

            if (dynamicCoins != null)
            {
                foreach (string coin in dynamicCoins)
                {
                    if (!string.IsNullOrWhiteSpace(coin))
                    {
                        set.Add(coin.Trim());
                    }
                }
            }

            return set;
        }

        /// <summary>
        /// CSV для параметра вкладки TradFi «TradFi Coins (CSV)»: union(param, Default, Binance), sorted.
        /// Сохраняет ручные кросс-биржевые тикеры (UNH…) и подтягивает новые с Binance.
        /// </summary>
        public static string BuildAutoUpdateCsv(string parameterCsv, IReadOnlyCollection<string> dynamicCoins) =>
            FormatSortedCsv(BuildMergedSet(parameterCsv, dynamicCoins));

        public static string FormatSortedCsv(IEnumerable<string> coins)
        {
            if (coins == null)
            {
                return string.Empty;
            }

            return string.Join(
                ", ",
                coins
                    .Where(c => !string.IsNullOrWhiteSpace(c))
                    .Select(c => c.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(c => c, StringComparer.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Сравнение двух CSV как наборов монет (без учёта порядка/пробелов/регистра).
        /// </summary>
        public static bool SameCoinSet(string csvA, string csvB)
        {
            var a = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var b = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            MergeCsv(a, csvA);
            MergeCsv(b, csvB);
            return a.SetEquals(b);
        }

        public static bool IsTradFiCoin(string coin, HashSet<string> mergedSet)
        {
            if (mergedSet == null || mergedSet.Count == 0 || string.IsNullOrWhiteSpace(coin))
            {
                return false;
            }

            return mergedSet.Contains(coin.Trim());
        }

        /// <summary>
        /// Commodity-подобные TradFi (металлы/энергия). Остальные TradFi считаются equity-like (US RTH).
        /// </summary>
        public static readonly HashSet<string> DefaultCommodityCoins = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "XAU", "XAG", "XPD", "XPT", "COPPER", "NATGAS", "CL", "BZ", "URNM"
        };

        public static bool IsCommodityTradFi(string coin, ISet<string> commoditySet = null)
        {
            if (string.IsNullOrWhiteSpace(coin))
            {
                return false;
            }

            ISet<string> set = commoditySet ?? DefaultCommodityCoins;
            return set.Contains(coin.Trim());
        }

        private static void MergeCsv(HashSet<string> set, string csv)
        {
            if (string.IsNullOrWhiteSpace(csv))
            {
                return;
            }

            foreach (string part in csv.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = part.Trim();
                if (trimmed.Length > 0)
                {
                    set.Add(trimmed);
                }
            }
        }
    }

    /// <summary>
    /// UI «Skip TradFi Perps»: On/Off (+ legacy True/False из старых сохранений).
    /// </summary>
    public static class TradFiSkipParamLogic
    {
        public static bool IsSkipOn(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return true;
            }

            string v = value.Trim();
            if (v.Equals("Off", StringComparison.OrdinalIgnoreCase) ||
                v.Equals("False", StringComparison.OrdinalIgnoreCase) ||
                v == "0")
            {
                return false;
            }

            return true;
        }
    }

    /// <summary>
    /// Сессии TradFi: equity = US RTH (09:30–16:00 ET); commodity = будни ET (не выходные).
    /// Праздники США — общий блок на вход. TimeZone: Eastern Standard Time / America/New_York.
    /// </summary>
    public static class TradFiSessionClock
    {
        // US federal holidays (observed dates) 2025–2027 — достаточно для v1 без внешнего API.
        private static readonly HashSet<string> UsHolidaysEt = new HashSet<string>(StringComparer.Ordinal)
        {
            "2025-01-01", "2025-01-20", "2025-02-17", "2025-04-18", "2025-05-26", "2025-06-19",
            "2025-07-04", "2025-09-01", "2025-11-27", "2025-12-25",
            "2026-01-01", "2026-01-19", "2026-02-16", "2026-04-03", "2026-05-25", "2026-06-19",
            "2026-07-03", "2026-09-07", "2026-11-26", "2026-12-25",
            "2027-01-01", "2027-01-18", "2027-02-15", "2027-03-26", "2027-05-31", "2027-06-18",
            "2027-07-05", "2027-09-06", "2027-11-25", "2027-12-24"
        };

        public static TimeZoneInfo ResolveEasternTimeZone()
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
            }
            catch (TimeZoneNotFoundException)
            {
                return TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
            }
        }

        public static DateTime ToEastern(DateTime utc, TimeZoneInfo et = null)
        {
            DateTime u = utc.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(utc, DateTimeKind.Utc)
                : utc.ToUniversalTime();
            return TimeZoneInfo.ConvertTimeFromUtc(u, et ?? ResolveEasternTimeZone());
        }

        public static bool IsUsHoliday(DateTime etDate)
        {
            string key = etDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            return UsHolidaysEt.Contains(key);
        }

        public static bool IsUsEquityRegularSession(
            DateTime nowUtc,
            int bufferAfterOpenMinutes,
            int bufferBeforeCloseMinutes,
            out string reason)
        {
            reason = string.Empty;
            TimeZoneInfo etz = ResolveEasternTimeZone();
            DateTime et = ToEastern(nowUtc, etz);

            if (et.DayOfWeek == DayOfWeek.Saturday || et.DayOfWeek == DayOfWeek.Sunday)
            {
                reason = "tradfi-session: weekend (equity RTH)";
                return false;
            }

            if (IsUsHoliday(et.Date))
            {
                reason = "tradfi-holiday: US holiday (equity)";
                return false;
            }

            TimeSpan t = et.TimeOfDay;
            TimeSpan open = new TimeSpan(9, 30, 0);
            TimeSpan close = new TimeSpan(16, 0, 0);
            TimeSpan entryStart = open.Add(TimeSpan.FromMinutes(Math.Max(0, bufferAfterOpenMinutes)));
            TimeSpan entryEnd = close.Add(-TimeSpan.FromMinutes(Math.Max(0, bufferBeforeCloseMinutes)));

            if (entryEnd <= entryStart)
            {
                reason = "tradfi-session: buffers collapse RTH window";
                return false;
            }

            if (t < entryStart)
            {
                reason = "tradfi-session: before equity RTH (+buffer)";
                return false;
            }

            if (t >= entryEnd)
            {
                reason = "tradfi-session: near/after equity close (−buffer)";
                return false;
            }

            return true;
        }

        /// <summary>
        /// Commodity crypto-перпы: будни ET, не праздник; без узкого RTH (почти 24/5).
        /// </summary>
        public static bool IsCommodityWeekdaySession(DateTime nowUtc, out string reason)
        {
            reason = string.Empty;
            DateTime et = ToEastern(nowUtc);

            if (et.DayOfWeek == DayOfWeek.Saturday || et.DayOfWeek == DayOfWeek.Sunday)
            {
                reason = "tradfi-session: weekend (commodity)";
                return false;
            }

            if (IsUsHoliday(et.Date))
            {
                reason = "tradfi-holiday: US holiday (commodity)";
                return false;
            }

            return true;
        }
    }

    /// <summary>
    /// Профиль сессии TradFi на бирже (поверх общего US clock).
    /// AlwaysOpen / WeekdayEt не расширяют US RTH для equity — только могут ужесточить.
    /// </summary>
    public enum TradFiExchangeSessionKind
    {
        /// <summary>US RTH 09:30–16:00 ET + holidays + buffers.</summary>
        UsEquityRth = 0,
        /// <summary>Будни ET, не праздник (24/5-подобно).</summary>
        WeekdayEt = 1,
        /// <summary>Без доп. времени (всё равно нужен US clock + Activ/book).</summary>
        AlwaysOpen = 2
    }

    /// <summary>
    /// Карта сессий по Exchange Id. Неизвестная биржа → UsEquityRth (жёстче).
    /// </summary>
    public static class TradFiExchangeSessionMap
    {
        private static readonly Dictionary<string, TradFiExchangeSessionKind> EquityDefaults =
            new Dictionary<string, TradFiExchangeSessionKind>(StringComparer.OrdinalIgnoreCase)
            {
                // Консервативно: Binance equity ≈ US RTH.
                ["binance"] = TradFiExchangeSessionKind.UsEquityRth,
                // Bybit TradFi часто 24/5 — в RTH не ужесточает; вне RTH всё равно режет US clock.
                ["bybit"] = TradFiExchangeSessionKind.WeekdayEt,
                // OKX/Bitget stock perps заявляют широкий график.
                ["okx"] = TradFiExchangeSessionKind.AlwaysOpen,
                ["bitget"] = TradFiExchangeSessionKind.AlwaysOpen
            };

        private static readonly Dictionary<string, TradFiExchangeSessionKind> CommodityDefaults =
            new Dictionary<string, TradFiExchangeSessionKind>(StringComparer.OrdinalIgnoreCase)
            {
                ["binance"] = TradFiExchangeSessionKind.WeekdayEt,
                ["bybit"] = TradFiExchangeSessionKind.WeekdayEt,
                ["okx"] = TradFiExchangeSessionKind.AlwaysOpen,
                ["bitget"] = TradFiExchangeSessionKind.AlwaysOpen
            };

        public static string NormalizeExchangeKey(string exchangeId)
        {
            if (string.IsNullOrWhiteSpace(exchangeId))
            {
                return string.Empty;
            }

            string e = exchangeId.Trim().ToLowerInvariant();
            if (e.IndexOf("binance", StringComparison.Ordinal) >= 0)
            {
                return "binance";
            }

            if (e.IndexOf("bybit", StringComparison.Ordinal) >= 0)
            {
                return "bybit";
            }

            if (e.IndexOf("okx", StringComparison.Ordinal) >= 0)
            {
                return "okx";
            }

            if (e.IndexOf("bitget", StringComparison.Ordinal) >= 0)
            {
                return "bitget";
            }

            return e;
        }

        public static TradFiExchangeSessionKind ResolveKind(string exchangeId, bool isCommodity)
        {
            string key = NormalizeExchangeKey(exchangeId);
            Dictionary<string, TradFiExchangeSessionKind> map = isCommodity ? CommodityDefaults : EquityDefaults;
            if (key.Length > 0 && map.TryGetValue(key, out TradFiExchangeSessionKind kind))
            {
                return kind;
            }

            return TradFiExchangeSessionKind.UsEquityRth;
        }

        public static bool IsExchangeInSession(
            string exchangeId,
            bool isCommodity,
            DateTime nowUtc,
            int bufferAfterOpenMinutes,
            int bufferBeforeCloseMinutes,
            out string reason)
        {
            reason = string.Empty;
            string key = NormalizeExchangeKey(exchangeId);
            TradFiExchangeSessionKind kind = ResolveKind(exchangeId, isCommodity);
            string label = key.Length > 0 ? key : "?";

            switch (kind)
            {
                case TradFiExchangeSessionKind.AlwaysOpen:
                    return true;

                case TradFiExchangeSessionKind.WeekdayEt:
                    if (!TradFiSessionClock.IsCommodityWeekdaySession(nowUtc, out string weekReason))
                    {
                        reason = $"tradfi-ex-session: {label} weekday — {weekReason}";
                        return false;
                    }

                    return true;

                case TradFiExchangeSessionKind.UsEquityRth:
                default:
                    if (!TradFiSessionClock.IsUsEquityRegularSession(
                            nowUtc,
                            bufferAfterOpenMinutes,
                            bufferBeforeCloseMinutes,
                            out string rthReason))
                    {
                        reason = $"tradfi-ex-session: {label} RTH — {rthReason}";
                        return false;
                    }

                    return true;
            }
        }

        /// <summary>Обе ноги биржи в своей сессии (AND).</summary>
        public static bool AreBothExchangesInSession(
            string longExchangeId,
            string shortExchangeId,
            bool isCommodity,
            DateTime nowUtc,
            int bufferAfterOpenMinutes,
            int bufferBeforeCloseMinutes,
            out string reason)
        {
            if (!IsExchangeInSession(
                    longExchangeId,
                    isCommodity,
                    nowUtc,
                    bufferAfterOpenMinutes,
                    bufferBeforeCloseMinutes,
                    out reason))
            {
                return false;
            }

            return IsExchangeInSession(
                shortExchangeId,
                isCommodity,
                nowUtc,
                bufferAfterOpenMinutes,
                bufferBeforeCloseMinutes,
                out reason);
        }
    }

    /// <summary>
    /// Гейты входа/force-close для TradFi (сессия, лимит позиций, спред, halt).
    /// </summary>
    public static class TradFiTradabilityGate
    {
        public static bool ShouldLoadTradFiPair(bool skipTradFiPerps) => !skipTradFiPerps;

        public static bool CanEnterTradFi(
            bool skipTradFiPerps,
            bool isTradFiCoin,
            bool isCommodity,
            DateTime nowUtc,
            int bufferAfterOpenMinutes,
            int bufferBeforeCloseMinutes,
            int openTradFiCount,
            int maxTradFiOpenPositions,
            int otherOpenPairsCount,
            bool blockTradFiWhenAnyOpen,
            string longExchangeId,
            string shortExchangeId,
            out string reason)
        {
            reason = string.Empty;
            if (!isTradFiCoin)
            {
                return true;
            }

            if (skipTradFiPerps)
            {
                reason = "tradfi: Skip TradFi Perps On";
                return false;
            }

            if (maxTradFiOpenPositions > 0 && openTradFiCount >= maxTradFiOpenPositions)
            {
                reason = $"tradfi: max open {openTradFiCount}/{maxTradFiOpenPositions}";
                return false;
            }

            if (blockTradFiWhenAnyOpen && otherOpenPairsCount > 0)
            {
                reason = "tradfi: blocked while other pairs open (no Best PNL with open)";
                return false;
            }

            // 1) Общий US clock
            bool usOk = isCommodity
                ? TradFiSessionClock.IsCommodityWeekdaySession(nowUtc, out reason)
                : TradFiSessionClock.IsUsEquityRegularSession(
                    nowUtc,
                    bufferAfterOpenMinutes,
                    bufferBeforeCloseMinutes,
                    out reason);
            if (!usOk)
            {
                return false;
            }

            // 2) Per-exchange map поверх US clock (может только ужесточить)
            return TradFiExchangeSessionMap.AreBothExchangesInSession(
                longExchangeId,
                shortExchangeId,
                isCommodity,
                nowUtc,
                bufferAfterOpenMinutes,
                bufferBeforeCloseMinutes,
                out reason);
        }

        public static bool ShouldBlockByTradFiSpread(
            bool isTradFiCoin,
            bool skipTradFiPerps,
            decimal tradFiMaxEntryPriceSpreadPct,
            decimal askLong,
            decimal bidShort,
            out decimal spreadPct,
            out string reason)
        {
            spreadPct = 0m;
            reason = string.Empty;
            if (!isTradFiCoin || skipTradFiPerps || tradFiMaxEntryPriceSpreadPct <= 0m)
            {
                return false;
            }

            return CarryTradeEntrySpreadFilterLogic.ShouldBlockEntry(
                filterEnabled: true,
                maxSpreadPct: tradFiMaxEntryPriceSpreadPct,
                askLong,
                bidShort,
                out spreadPct,
                out reason);
        }

        /// <summary>
        /// Force-close: TradFi open + пустой стакан/офлайн ноги дольше порога.
        /// </summary>
        public static bool ShouldForceCloseOnHalt(
            bool isTradFiOpen,
            bool haltForceCloseEnabled,
            bool longBookOk,
            bool shortBookOk,
            DateTime haltSinceUtc,
            DateTime nowUtc,
            int haltForceCloseMinutes,
            out string reason)
        {
            reason = string.Empty;
            if (!isTradFiOpen || !haltForceCloseEnabled || haltForceCloseMinutes <= 0)
            {
                return false;
            }

            if (longBookOk && shortBookOk)
            {
                return false;
            }

            if (haltSinceUtc.Year <= 1970)
            {
                return false;
            }

            double minutes = (nowUtc.ToUniversalTime() - haltSinceUtc.ToUniversalTime()).TotalMinutes;
            if (minutes < haltForceCloseMinutes)
            {
                return false;
            }

            reason =
                $"tradfi-halt force-close: book/offline ≥{haltForceCloseMinutes}m " +
                $"(longOk={longBookOk}, shortOk={shortBookOk})";
            return true;
        }

        public static int CountOpenTradFiPairs(
            IEnumerable<CarryTradePair> pairs,
            Func<string, bool> isTradFiCoin)
        {
            if (pairs == null || isTradFiCoin == null)
            {
                return 0;
            }

            int n = 0;
            foreach (CarryTradePair p in pairs)
            {
                if (p == null || string.IsNullOrWhiteSpace(p.SecurityName))
                {
                    continue;
                }

                if (!isTradFiCoin(p.SecurityName))
                {
                    continue;
                }

                if (OpenPositionConnectionPolicy.PairHasOpenLegs(p) ||
                    CarryTradeOpeningInProgressLogic.IsOpeningInProgress(p) ||
                    p.TradingExitArmed)
                {
                    n++;
                }
            }

            return n;
        }

        /// <summary>
        /// Pre-order: блок TradFi, если нога явно не TRADING (closed).
        /// unknown — fail-open (многие коннекторы не заполняют State).
        /// </summary>
        public static bool ShouldBlockByLegNotTrading(
            bool isTradFiCoin,
            bool longLegClosed,
            bool shortLegClosed,
            out string reason)
        {
            reason = string.Empty;
            if (!isTradFiCoin)
            {
                return false;
            }

            if (longLegClosed)
            {
                reason = "tradfi-halt: long leg not TRADING (State=Close)";
                return true;
            }

            if (shortLegClosed)
            {
                reason = "tradfi-halt: short leg not TRADING (State=Close)";
                return true;
            }

            return false;
        }

        /// <summary>
        /// Pre-order поверх US clock: обе ноги Activ (или Unknown) + непустой стакан.
        /// State=Close → блок. Unknown + book → fail-open (как у многих коннекторов).
        /// </summary>
        public static bool ShouldBlockByLegsNotActivAndBook(
            bool isTradFiCoin,
            bool longIsActiv,
            bool shortIsActiv,
            bool longStateUnknown,
            bool shortStateUnknown,
            bool longBookOk,
            bool shortBookOk,
            out string reason)
        {
            reason = string.Empty;
            if (!isTradFiCoin)
            {
                return false;
            }

            bool longReady = longBookOk && (longIsActiv || longStateUnknown);
            bool shortReady = shortBookOk && (shortIsActiv || shortStateUnknown);

            if (longReady && shortReady)
            {
                return false;
            }

            reason =
                "tradfi: need both legs Activ+book " +
                $"(long activ={longIsActiv}/unk={longStateUnknown}/book={longBookOk}; " +
                $"short activ={shortIsActiv}/unk={shortStateUnknown}/book={shortBookOk})";
            return true;
        }

        public static bool IsTabBookOk(decimal bestBid, decimal bestAsk) =>
            bestBid > 0m && bestAsk > 0m;
    }

    /// <summary>
    /// Purge TradFi из TradePairs/WarmCarryover: не трогать open / OpeningInProgress / armed.
    /// </summary>
    public static class TradFiPairPurgeLogic
    {
        public static bool ShouldPreservePair(CarryTradePair pair)
        {
            if (pair == null)
            {
                return false;
            }

            return OpenPositionConnectionPolicy.PairHasOpenLegs(pair)
                || CarryTradeOpeningInProgressLogic.IsOpeningInProgress(pair)
                || pair.TradingExitArmed;
        }

        public static int RemoveTradFiPairsFromList(
            List<CarryTradePair> pairs,
            HashSet<string> tradFiCoins,
            out int preserved)
        {
            preserved = 0;
            if (pairs == null || tradFiCoins == null || tradFiCoins.Count == 0)
            {
                return 0;
            }

            int removed = 0;
            for (int i = pairs.Count - 1; i >= 0; i--)
            {
                CarryTradePair pair = pairs[i];
                string coin = pair?.SecurityName?.Trim() ?? string.Empty;
                if (coin.Length == 0 || !tradFiCoins.Contains(coin))
                {
                    continue;
                }

                if (ShouldPreservePair(pair))
                {
                    preserved++;
                    continue;
                }

                pairs.RemoveAt(i);
                removed++;
            }

            return removed;
        }
    }

    /// <summary>
    /// On-demand добавление монеты из CSV в SecuritiesNames screener (без Select All).
    /// </summary>
    public static class CarryTradeCoinProvisionLogic
    {
        public static readonly TimeSpan DefaultReloadSecuritiesThrottle = TimeSpan.FromMinutes(5);

        public static bool ShouldSkipProvision(bool tabAlreadyExists, bool sessionExcluded) =>
            sessionExcluded || tabAlreadyExists;

        public static bool ShouldThrottleReloadSecurities(
            DateTime lastReloadUtc,
            DateTime nowUtc,
            TimeSpan throttle)
        {
            if (throttle <= TimeSpan.Zero || lastReloadUtc.Year <= 1970)
            {
                return false;
            }

            return (nowUtc - lastReloadUtc) < throttle;
        }

        /// <summary>
        /// После merge в SecuritiesNames нужен TryReLoadTabs (add-only), если вкладки ещё нет.
        /// </summary>
        public static bool NeedsTabReloadAfterMerge(
            int securitiesAdded,
            bool alreadyInSecuritiesNames,
            bool tabExists)
        {
            if (tabExists)
            {
                return false;
            }

            return securitiesAdded > 0 || alreadyInSecuritiesNames;
        }

        public const int DefaultMinSecurities = 50;
        public const int MajorExchangeMinSecurities = 150;

        public static int GetMinSecuritiesForExchange(string exchangeId)
        {
            switch (exchangeId?.Trim().ToLowerInvariant())
            {
                case "binance":
                case "bybit":
                case "okx":
                case "bitget":
                    return MajorExchangeMinSecurities;
                default:
                    return DefaultMinSecurities;
            }
        }

        /// <summary>
        /// Каталог server.Securities готов для проверки отсутствия монеты (не путать с числом вкладок screener).
        /// </summary>
        public static bool IsExchangeSecuritiesCatalogReady(
            int securitiesCount,
            bool baselineCoinListed,
            string exchangeId)
        {
            if (securitiesCount <= 0)
            {
                return false;
            }

            if (baselineCoinListed)
            {
                return true;
            }

            return securitiesCount >= GetMinSecuritiesForExchange(exchangeId);
        }
    }

    /// <summary>
    /// Selective EnforceSelectiveConnection: обход только managed-вкладок, не всего screener.
    /// </summary>
    public static class CarryTradeSelectiveEnforceLogic
    {
        public static readonly TimeSpan DefaultFullScanInterval = TimeSpan.FromMinutes(60);

        public static bool ShouldRunFullScreenerScan(
            DateTime lastFullScanUtc,
            DateTime nowUtc,
            TimeSpan interval)
        {
            if (interval <= TimeSpan.Zero || lastFullScanUtc.Year <= 1970)
            {
                return false;
            }

            return (nowUtc - lastFullScanUtc) >= interval;
        }

        public static bool ShouldConnectTab(
            bool manuallyDisconnected,
            bool inAllowed,
            bool inJournalOpenLegTabs)
        {
            if (manuallyDisconnected)
            {
                return false;
            }

            return inAllowed || inJournalOpenLegTabs;
        }
    }

    /// <summary>
    /// Trim screener: оставить в SecuritiesNames только активные монеты (CSV, open legs, warm).
    /// Select All не нужен — on-demand provision досоздаёт вкладки.
    /// </summary>
    public static class CarryTradeScreenerTrimLogic
    {
        public const int DefaultLargeScreenerTabThreshold = 500;
        public const int DefaultIdleTrimTabThreshold = 180;
        public const int DefaultFundingBufferMinutes = 10;

        public static bool ShouldRecommendTrim(int screenerTabCount) =>
            screenerTabCount > DefaultLargeScreenerTabThreshold;

        public static string BuildActivatedSecurityKey(string securityName, string securityClass) =>
            (securityName ?? string.Empty).Trim() + "|" + (securityClass ?? string.Empty).Trim();

        public static bool ShouldKeepActivatedSecurity(
            string securityName,
            string securityClass,
            IReadOnlyCollection<string> activeCoins,
            HashSet<string> pinnedSecurityKeys,
            string exchangeId,
            string symbolExample,
            string suffixes)
        {
            if (string.IsNullOrWhiteSpace(securityName))
            {
                return false;
            }

            string key = BuildActivatedSecurityKey(securityName, securityClass);
            if (pinnedSecurityKeys != null && pinnedSecurityKeys.Contains(key))
            {
                return true;
            }

            if (IsBaselineSecurity(securityName, securityClass, exchangeId, symbolExample, suffixes))
            {
                return true;
            }

            if (activeCoins == null || activeCoins.Count == 0)
            {
                return false;
            }

            foreach (string coin in activeCoins)
            {
                if (string.IsNullOrWhiteSpace(coin))
                {
                    continue;
                }

                if (ExchangeSymbolTemplate.SecurityMatchesCoin(
                        securityName,
                        coin.Trim(),
                        exchangeId,
                        symbolExample,
                        suffixes))
                {
                    return true;
                }
            }

            return false;
        }

        public static bool IsBaselineSecurity(
            string securityName,
            string securityClass,
            string exchangeId,
            string symbolExample,
            string suffixes)
        {
            if (string.IsNullOrWhiteSpace(securityName))
            {
                return false;
            }

            foreach (string coin in SignalCsvBaselineFallbackLogic.BaselineCoins)
            {
                if (ExchangeSymbolTemplate.SecurityMatchesCoin(
                        securityName,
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

        /// <summary>
        /// Схлопывает дубликаты SecuritiesNames (после Select All / повторного pin).
        /// </summary>
        public static List<(string Key, bool IsOn)> DeduplicateSecurityEntries(
            IEnumerable<(string Key, bool IsOn)> entries)
        {
            var result = new List<(string Key, bool IsOn)>();
            if (entries == null)
            {
                return result;
            }

            var bestByKey = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            var order = new List<string>();

            foreach ((string Key, bool IsOn) entry in entries)
            {
                if (string.IsNullOrWhiteSpace(entry.Key))
                {
                    continue;
                }

                string key = entry.Key.Trim();
                if (!bestByKey.TryGetValue(key, out bool isOn))
                {
                    bestByKey[key] = entry.IsOn;
                    order.Add(key);
                    continue;
                }

                if (!isOn && entry.IsOn)
                {
                    bestByKey[key] = true;
                }
            }

            for (int i = 0; i < order.Count; i++)
            {
                string key = order[i];
                result.Add((key, bestByKey[key]));
            }

            return result;
        }

        /// <summary>
        /// Авто-trim после закрытия последней ноги: нет owned/recoverable и нет unowned.
        /// </summary>
        public static bool ShouldAutoTrimWhenNoOpenLegs(
            bool hasOpenCarryLegs,
            bool hasUnownedCarryLegs) =>
            !hasOpenCarryLegs && !hasUnownedCarryLegs;

        public static readonly TimeSpan DefaultAutoTrimThrottle = TimeSpan.FromMinutes(2);

        /// <summary>
        /// Periodic safeMode trim при open legs: pin + SecuritiesNames + безопасный orphan-delete
        /// (без платформенного TryReLoadTabs).
        /// </summary>
        public static readonly TimeSpan DefaultPeriodicSafeModeTrimInterval = TimeSpan.FromMinutes(30);
        public static readonly TimeSpan DefaultPeriodicIdleTrimInterval = TimeSpan.FromMinutes(15);

        /// <summary>
        /// После Clear/Delete вкладка могла уже выпасть из Tabs — RemoveAt(i) даёт AOR.
        /// Возвращает index-1 для продолжения цикла for.
        /// </summary>
        public static int RemoveCurrentByRef<T>(IList<T> list, int index, T item) where T : class
        {
            if (list == null)
            {
                return index - 1;
            }

            int found = -1;
            if (item != null)
            {
                for (int k = 0; k < list.Count; k++)
                {
                    if (ReferenceEquals(list[k], item))
                    {
                        found = k;
                        break;
                    }
                }
            }

            if (found >= 0)
            {
                list.RemoveAt(found);
            }

            return index - 1;
        }

        public static bool IsInHourlyFundingBuffer(DateTime utcNow, int bufferMinutes = DefaultFundingBufferMinutes)
        {
            if (bufferMinutes <= 0)
            {
                return false;
            }

            DateTime utc = utcNow.Kind == DateTimeKind.Local ? utcNow.ToUniversalTime() : utcNow;
            int minute = utc.Minute;
            return minute < bufferMinutes || minute >= 60 - bufferMinutes;
        }

        public static bool ShouldSkipTrimForFundingWindow(DateTime utcNow, int bufferMinutes = DefaultFundingBufferMinutes) =>
            IsInHourlyFundingBuffer(utcNow, bufferMinutes);

        public static bool ShouldRunPendingAutoTrim(
            bool pending,
            bool hasOpenCarryLegs,
            bool hasUnownedCarryLegs,
            DateTime lastAutoTrimUtc,
            DateTime nowUtc,
            TimeSpan throttle)
        {
            if (!pending)
            {
                return false;
            }

            if (!ShouldAutoTrimWhenNoOpenLegs(hasOpenCarryLegs, hasUnownedCarryLegs))
            {
                return false;
            }

            if (throttle > TimeSpan.Zero
                && lastAutoTrimUtc.Year > 1970
                && (nowUtc - lastAutoTrimUtc) < throttle)
            {
                return false;
            }

            return true;
        }

        /// <summary>
        /// Пока есть open/unowned ноги — full trim нельзя; при раздутом screener
        /// разрешаем периодический safeMode (pin + SecuritiesNames + safe orphan-delete).
        /// </summary>
        public static bool ShouldRunPeriodicSafeModeTrim(
            int screenerTabCount,
            bool hasOpenCarryLegs,
            bool hasUnownedCarryLegs,
            DateTime lastTrimUtc,
            DateTime nowUtc,
            TimeSpan interval,
            int tabThreshold = DefaultLargeScreenerTabThreshold)
        {
            if (!hasOpenCarryLegs && !hasUnownedCarryLegs)
            {
                return false;
            }

            if (screenerTabCount <= tabThreshold)
            {
                return false;
            }

            if (interval > TimeSpan.Zero
                && lastTrimUtc.Year > 1970
                && (nowUtc - lastTrimUtc) < interval)
            {
                return false;
            }

            return true;
        }

        /// <summary>
        /// Idle full trim: нет open/unowned, но Tabs[] раздуты (Select All / без pending flag).
        /// </summary>
        public static bool ShouldRunPeriodicIdleTrim(
            int screenerTabCount,
            bool hasOpenCarryLegs,
            bool hasUnownedCarryLegs,
            DateTime lastTrimUtc,
            DateTime nowUtc,
            TimeSpan interval,
            int tabThreshold = DefaultIdleTrimTabThreshold)
        {
            if (hasOpenCarryLegs || hasUnownedCarryLegs)
            {
                return false;
            }

            if (screenerTabCount <= tabThreshold)
            {
                return false;
            }

            if (interval > TimeSpan.Zero
                && lastTrimUtc.Year > 1970
                && (nowUtc - lastTrimUtc) < interval)
            {
                return false;
            }

            return true;
        }

        /// <summary>
        /// safeMode: не вызывать TryReLoadTabs — платформа всегда чистит Connector=null вкладки,
        /// что при race может сорвать контроль open-ноги.
        /// </summary>
        public static bool ShouldReloadTabsDuringTrim(bool safeMode) => !safeMode;

        /// <summary>
        /// Решение: оставить вкладку при safeMode orphan-trim.
        /// Open legs всегда keep; иначе keep только если security ещё в SecuritiesNames.
        /// Connector=null без open legs — удаляем (мёртвая вкладка).
        /// </summary>
        public static bool ShouldKeepTabDuringSafeModeTrim(
            bool tabHasOpenCarryLegs,
            bool securityStillInSecuritiesNames,
            bool connectorMissing)
        {
            if (tabHasOpenCarryLegs)
            {
                return true;
            }

            if (connectorMissing)
            {
                return false;
            }

            return securityStillInSecuritiesNames;
        }
    }

    /// <summary>
    /// Снимок open carry-ног до/после Trim Screener — проверка, что comment/connector не перепутались.
    /// </summary>
    public readonly struct CarryTradeTrimLegSnapshotEntry
    {
        public CarryTradeTrimLegSnapshotEntry(
            string key,
            string screenerName,
            int row,
            string pairCoin,
            int positionNumber,
            bool isLong,
            string uniqueComment,
            string connectorSymbol,
            decimal bid,
            decimal ask,
            decimal last,
            bool eventsIsOn)
        {
            Key = key ?? string.Empty;
            ScreenerName = screenerName ?? string.Empty;
            Row = row;
            PairCoin = pairCoin ?? string.Empty;
            PositionNumber = positionNumber;
            IsLong = isLong;
            UniqueComment = uniqueComment ?? string.Empty;
            ConnectorSymbol = connectorSymbol ?? string.Empty;
            Bid = bid;
            Ask = ask;
            Last = last;
            EventsIsOn = eventsIsOn;
        }

        public string Key { get; }
        public string ScreenerName { get; }
        public int Row { get; }
        public string PairCoin { get; }
        public int PositionNumber { get; }
        public bool IsLong { get; }
        public string UniqueComment { get; }
        public string ConnectorSymbol { get; }
        public decimal Bid { get; }
        public decimal Ask { get; }
        public decimal Last { get; }
        public bool EventsIsOn { get; }

        public string FormatLine() =>
            $"{ScreenerName}#{Row} {PairCoin} pos#{PositionNumber} {(IsLong ? "LONG" : "SHORT")} " +
            $"comment={UniqueComment} conn={ConnectorSymbol} " +
            $"bid={Bid} ask={Ask} last={Last} EventsIsOn={EventsIsOn}";
    }

    public static class CarryTradeTrimLegSnapshotLogic
    {
        public static string BuildLegKey(string uniqueComment, int positionNumber, bool isLong) =>
            (uniqueComment ?? string.Empty).Trim() + "|" + positionNumber + "|" + (isLong ? "L" : "S");

        /// <summary>
        /// Connector symbol относится к монете из comment (защита от путаницы цен/символов).
        /// </summary>
        public static bool ConnectorMatchesPairCoin(string pairCoin, string connectorSymbol)
        {
            if (string.IsNullOrWhiteSpace(pairCoin) || string.IsNullOrWhiteSpace(connectorSymbol))
            {
                return false;
            }

            string coin = pairCoin.Trim();
            string symbol = connectorSymbol.Trim();
            if (symbol == "?" || coin == "?")
            {
                return false;
            }

            string baseFromSymbol = CoinNameNormalizer.GetBaseCoinName(symbol, string.Empty);
            if (string.Equals(coin, baseFromSymbol, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // PERP/SWAP суффиксы без списка: TLMUSDT_UMCBL / TLM-USDT-SWAP
            return symbol.StartsWith(coin, StringComparison.OrdinalIgnoreCase);
        }

        public static bool TryGetUnsafeOpenLegReason(
            CarryTradeTrimLegSnapshotEntry entry,
            out string reason)
        {
            reason = string.Empty;
            if (string.IsNullOrWhiteSpace(entry.ConnectorSymbol) || entry.ConnectorSymbol == "?")
            {
                reason = $"{entry.PairCoin} pos#{entry.PositionNumber}: connector missing";
                return true;
            }

            if (!ConnectorMatchesPairCoin(entry.PairCoin, entry.ConnectorSymbol))
            {
                reason =
                    $"{entry.PairCoin} pos#{entry.PositionNumber}: coin≠conn ({entry.ConnectorSymbol})";
                return true;
            }

            if (string.IsNullOrWhiteSpace(entry.UniqueComment))
            {
                reason = $"{entry.PairCoin} pos#{entry.PositionNumber}: empty comment";
                return true;
            }

            return false;
        }

        /// <summary>
        /// Preflight для safeMode/periodic trim: все open legs должны иметь валидный
        /// comment↔connector, иначе trim может усугубить путаницу символов/цен.
        /// </summary>
        public static bool IsSafeModeTrimPreflightOk(
            IReadOnlyList<CarryTradeTrimLegSnapshotEntry> entries,
            out string blockReason)
        {
            blockReason = string.Empty;
            if (entries == null || entries.Count == 0)
            {
                return true;
            }

            var problems = new List<string>();
            for (int i = 0; i < entries.Count; i++)
            {
                if (TryGetUnsafeOpenLegReason(entries[i], out string reason))
                {
                    problems.Add(reason);
                }
            }

            if (problems.Count == 0)
            {
                return true;
            }

            blockReason = string.Join("; ", problems);
            return false;
        }

        public static bool HasBindingDrift(
            CarryTradeTrimLegSnapshotEntry before,
            CarryTradeTrimLegSnapshotEntry after)
        {
            return !string.Equals(before.PairCoin, after.PairCoin, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(before.ConnectorSymbol, after.ConnectorSymbol, StringComparison.Ordinal)
                || !string.Equals(before.UniqueComment, after.UniqueComment, StringComparison.Ordinal)
                || before.PositionNumber != after.PositionNumber
                || before.IsLong != after.IsLong
                || !string.Equals(before.ScreenerName, after.ScreenerName, StringComparison.OrdinalIgnoreCase)
                || !ConnectorMatchesPairCoin(after.PairCoin, after.ConnectorSymbol);
        }

        public static string FormatPhaseLog(string phase, IReadOnlyList<CarryTradeTrimLegSnapshotEntry> entries)
        {
            if (entries == null || entries.Count == 0)
            {
                return $"📸 Trim {phase}: open legs=0";
            }

            var sb = new StringBuilder();
            sb.Append("📸 Trim ").Append(phase).Append(": open legs=").Append(entries.Count);
            for (int i = 0; i < entries.Count; i++)
            {
                sb.Append('\n').Append("  • ").Append(entries[i].FormatLine());
            }

            return sb.ToString();
        }

        public static bool TryFormatBindingDiff(
            IReadOnlyList<CarryTradeTrimLegSnapshotEntry> before,
            IReadOnlyList<CarryTradeTrimLegSnapshotEntry> after,
            out string diffLog,
            out bool hasBindingDrift)
        {
            diffLog = string.Empty;
            hasBindingDrift = false;
            if (before == null || after == null)
            {
                return false;
            }

            var beforeMap = new Dictionary<string, CarryTradeTrimLegSnapshotEntry>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < before.Count; i++)
            {
                if (!string.IsNullOrWhiteSpace(before[i].Key))
                {
                    beforeMap[before[i].Key] = before[i];
                }
            }

            var afterMap = new Dictionary<string, CarryTradeTrimLegSnapshotEntry>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < after.Count; i++)
            {
                if (!string.IsNullOrWhiteSpace(after[i].Key))
                {
                    afterMap[after[i].Key] = after[i];
                }
            }

            var changes = new List<string>();
            foreach (KeyValuePair<string, CarryTradeTrimLegSnapshotEntry> pair in beforeMap)
            {
                if (!afterMap.TryGetValue(pair.Key, out CarryTradeTrimLegSnapshotEntry afterEntry))
                {
                    hasBindingDrift = true;
                    changes.Add($"− {pair.Value.FormatLine()}");
                    continue;
                }

                if (HasBindingDrift(pair.Value, afterEntry))
                {
                    hasBindingDrift = true;
                    changes.Add($"↺ {pair.Value.FormatLine()} → {afterEntry.FormatLine()}");
                    continue;
                }

                if (pair.Value.Row != afterEntry.Row)
                {
                    changes.Add(
                        $"row {pair.Value.ScreenerName}#{pair.Value.Row}→#{afterEntry.Row} " +
                        $"{pair.Value.PairCoin} pos#{pair.Value.PositionNumber}");
                }
            }

            foreach (KeyValuePair<string, CarryTradeTrimLegSnapshotEntry> pair in afterMap)
            {
                if (!beforeMap.ContainsKey(pair.Key))
                {
                    hasBindingDrift = true;
                    changes.Add($"+ {pair.Value.FormatLine()}");
                }
            }

            if (changes.Count == 0)
            {
                diffLog = "📸 Trim diff: bindings OK (row/цены могли измениться)";
                return true;
            }

            diffLog = (hasBindingDrift ? "⚠️ Trim diff: binding drift — " : "📸 Trim diff: ") +
                      string.Join("; ", changes);
            return true;
        }
    }

    /// <summary>
    /// Дополнительный (второй) канал Telegram, настраиваемый прямо из UI робота.
    /// Работает независимо от основного бота OsEngine (Engine\telegramSet.txt):
    /// свой bot-token и chat id, отдельный фоновый поток отправки, без MarkdownV2 —
    /// сообщения уходят как plain text, чтобы спецсимволы снапшотов не ломали доставку.
    /// </summary>
    /// <summary>
    /// Пункт меню команд Telegram: имя команды (/command1) и её описание для меню/кнопки.
    /// </summary>
    public sealed class TelegramMenuCommand
    {
        public TelegramMenuCommand(string command, string description)
        {
            Command = command;
            Description = description;
        }

        public string Command { get; }
        public string Description { get; }
    }

    public sealed class SecondaryTelegramNotifier
    {
        private const int TelegramMaxLength = 3900;

        private readonly HttpClient _httpClient;
        private readonly ConcurrentQueue<string> _queue = new ConcurrentQueue<string>();
        private readonly object _workerSync = new object();
        private readonly object _pollSync = new object();

        private Thread _worker;
        private Thread _pollWorker;
        private volatile bool _disposed;

        private volatile bool _enabled;
        private volatile string _botToken = string.Empty;
        private volatile string _chatId = string.Empty;

        private TelegramMenuCommand[] _menuCommands = Array.Empty<TelegramMenuCommand>();
        private volatile string _keyboardJson = string.Empty;
        private volatile bool _commandsConfigured;
        private volatile string _registeredForToken = string.Empty;
        private long _lastUpdateId;

        private volatile bool _authorizeFilterEnabled;
        private HashSet<string> _authorizedChatIds = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>
        /// Срабатывает при получении команды из второго Telegram-бота (имя команды без «/»).
        /// </summary>
        public event Action<string> CommandReceived;

        /// <summary>
        /// Срабатывает, если команда отклонена whitelist chat id (command, chatId).
        /// </summary>
        public event Action<string, string> UnauthorizedCommandReceived;

        public SecondaryTelegramNotifier()
        {
            _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(35) };
        }

        public bool IsConfigured =>
            _enabled && _botToken.Length > 0 && _chatId.Length > 0;

        /// <summary>
        /// Применить текущие настройки из UI (вызывается при старте и при изменении параметров).
        /// </summary>
        public void Configure(bool enabled, string botToken, string chatId)
        {
            _enabled = enabled;
            _botToken = (botToken ?? string.Empty).Trim();
            _chatId = (chatId ?? string.Empty).Trim();
        }

        /// <summary>
        /// Задать меню команд (setMyCommands) и reply-клавиатуру второго бота, включить приём команд.
        /// </summary>
        public void ConfigureCommands(IReadOnlyList<TelegramMenuCommand> commands)
        {
            _menuCommands = commands == null
                ? Array.Empty<TelegramMenuCommand>()
                : commands.ToArray();
            _keyboardJson = BuildKeyboardJson(_menuCommands);
            _commandsConfigured = _menuCommands.Length > 0;

            // Перерегистрировать меню в Telegram при следующей итерации опроса.
            _registeredForToken = string.Empty;

            if (_commandsConfigured)
            {
                EnsurePollWorker();
            }
        }

        /// <summary>
        /// Ограничить приём команд списком chat id. Если enabled=false — фильтр отключён (как раньше).
        /// Пустой whitelist при enabled=true блокирует все команды.
        /// </summary>
        public void ConfigureAuthorizedChatIds(IReadOnlyList<string> chatIds, bool enabled)
        {
            _authorizeFilterEnabled = enabled;

            if (!enabled)
            {
                return;
            }

            var set = new HashSet<string>(StringComparer.Ordinal);
            if (chatIds != null)
            {
                for (int i = 0; i < chatIds.Count; i++)
                {
                    string chatId = (chatIds[i] ?? string.Empty).Trim();
                    if (chatId.Length > 0)
                    {
                        set.Add(chatId);
                    }
                }
            }

            _authorizedChatIds = set;
        }

        private bool IsChatAuthorized(long chatId)
        {
            if (!_authorizeFilterEnabled)
            {
                return true;
            }

            return _authorizedChatIds.Contains(chatId.ToString(CultureInfo.InvariantCulture));
        }

        public void Send(string text)
        {
            if (_disposed || !IsConfigured || string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            foreach (string chunk in SplitForTelegram(text))
            {
                _queue.Enqueue(chunk);
            }

            EnsureWorker();
        }

        private void EnsureWorker()
        {
            if (_worker != null || _disposed)
            {
                return;
            }

            lock (_workerSync)
            {
                if (_worker != null || _disposed)
                {
                    return;
                }

                _worker = new Thread(Pump)
                {
                    IsBackground = true,
                    Name = "FundingSecondaryTelegram"
                };
                _worker.Start();
            }
        }

        private void Pump()
        {
            while (!_disposed)
            {
                try
                {
                    if (_queue.TryDequeue(out string text))
                    {
                        SendNow(text);
                    }
                    else
                    {
                        Thread.Sleep(400);
                    }
                }
                catch
                {
                    Thread.Sleep(1000);
                }
            }
        }

        private const int SendMaxRetries = 3;
        private const int SendMinIntervalMs = 1100;
        private DateTime _lastSendUtc = DateTime.MinValue;

        private void SendNow(string text)
        {
            string token = _botToken;
            string chat = _chatId;

            if (token.Length == 0 || chat.Length == 0)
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
                             $"?chat_id={Uri.EscapeDataString(chat)}" +
                             $"&text={Uri.EscapeDataString(text)}" +
                             $"&disable_web_page_preview=true";

                string keyboard = _keyboardJson;
                if (keyboard.Length > 0)
                {
                    url += $"&reply_markup={Uri.EscapeDataString(keyboard)}";
                }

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
                // Сетевые ошибки второго канала не должны влиять на торговлю.
            }
        }

        private void EnsurePollWorker()
        {
            if (_pollWorker != null || _disposed)
            {
                return;
            }

            lock (_pollSync)
            {
                if (_pollWorker != null || _disposed)
                {
                    return;
                }

                _pollWorker = new Thread(PollLoop)
                {
                    IsBackground = true,
                    Name = "FundingSecondaryTelegramPoll"
                };
                _pollWorker.Start();
            }
        }

        private void PollLoop()
        {
            while (!_disposed)
            {
                try
                {
                    if (!IsConfigured || !_commandsConfigured)
                    {
                        Thread.Sleep(1500);
                        continue;
                    }

                    string token = _botToken;

                    if (_registeredForToken != token)
                    {
                        RegisterCommands(token);
                        _registeredForToken = token;
                        // Однократно показать клавиатуру в чате после (пере)регистрации меню.
                        Send("📋 Меню отчётов готово. Выберите команду.");
                    }

                    string url = $"https://api.telegram.org/bot{token}/getUpdates" +
                                 $"?offset={_lastUpdateId + 1}" +
                                 $"&timeout=20" +
                                 $"&allowed_updates=[\"message\"]";

                    HttpResponseMessage response = _httpClient.GetAsync(url).Result;
                    string content = response.Content.ReadAsStringAsync().Result;

                    Response updates = JsonConvert.DeserializeAnonymousType(content, new Response());
                    if (updates?.result == null)
                    {
                        continue;
                    }

                    for (int i = 0; i < updates.result.Length; i++)
                    {
                        ResultTelegram update = updates.result[i];
                        if (update.message?.text != null)
                        {
                            long chatId = update.message.chat?.id ?? 0;
                            if (IsChatAuthorized(chatId))
                            {
                                DispatchCommand(update.message.text);
                            }
                            else if (_authorizeFilterEnabled)
                            {
                                TryNotifyUnauthorized(update.message.text, chatId);
                            }
                        }

                        _lastUpdateId = update.update_id;
                    }
                }
                catch
                {
                    Thread.Sleep(2000);
                }
            }
        }

        private void DispatchCommand(string rawText)
        {
            if (string.IsNullOrWhiteSpace(rawText))
            {
                return;
            }

            string text = rawText.Trim();
            string asCommand = text;

            if (asCommand.StartsWith("/", StringComparison.Ordinal))
            {
                asCommand = asCommand.Substring(1);
            }

            int at = asCommand.IndexOf('@');
            if (at > 0)
            {
                asCommand = asCommand.Substring(0, at);
            }

            TelegramMenuCommand[] commands = _menuCommands;
            for (int i = 0; i < commands.Length; i++)
            {
                TelegramMenuCommand command = commands[i];
                bool matchesCommand = string.Equals(asCommand, command.Command, StringComparison.OrdinalIgnoreCase);
                bool matchesLabel = string.Equals(text, command.Description, StringComparison.OrdinalIgnoreCase);

                if (matchesCommand || matchesLabel)
                {
                    try
                    {
                        CommandReceived?.Invoke(command.Command);
                    }
                    catch
                    {
                        // обработчик команды не должен ронять поток опроса
                    }

                    return;
                }
            }
        }

        private void TryNotifyUnauthorized(string rawText, long chatId)
        {
            if (string.IsNullOrWhiteSpace(rawText))
            {
                return;
            }

            TelegramMenuCommand[] commands = _menuCommands;
            string text = rawText.Trim();
            string asCommand = text;

            if (asCommand.StartsWith("/", StringComparison.Ordinal))
            {
                asCommand = asCommand.Substring(1);
            }

            int at = asCommand.IndexOf('@');
            if (at > 0)
            {
                asCommand = asCommand.Substring(0, at);
            }

            for (int i = 0; i < commands.Length; i++)
            {
                TelegramMenuCommand command = commands[i];
                bool matchesCommand = string.Equals(asCommand, command.Command, StringComparison.OrdinalIgnoreCase);
                bool matchesLabel = string.Equals(text, command.Description, StringComparison.OrdinalIgnoreCase);

                if (matchesCommand || matchesLabel)
                {
                    try
                    {
                        UnauthorizedCommandReceived?.Invoke(command.Command, chatId.ToString(CultureInfo.InvariantCulture));
                    }
                    catch
                    {
                        // ignore
                    }

                    return;
                }
            }
        }

        private void RegisterCommands(string token)
        {
            try
            {
                TelegramMenuCommand[] commands = _menuCommands;
                var payload = commands
                    .Select(c => new { command = c.Command, description = c.Description })
                    .ToArray();

                string json = JsonConvert.SerializeObject(payload);
                string url = $"https://api.telegram.org/bot{token}/setMyCommands" +
                             $"?commands={Uri.EscapeDataString(json)}";

                HttpResponseMessage response = _httpClient.GetAsync(url).Result;
                _ = response.Content.ReadAsStringAsync().Result;
            }
            catch
            {
                // регистрация меню необязательна — кнопки клавиатуры работают и без неё
            }
        }

        private static string BuildKeyboardJson(TelegramMenuCommand[] commands)
        {
            if (commands == null || commands.Length == 0)
            {
                return string.Empty;
            }

            var rows = new List<string[]>();
            for (int i = 0; i < commands.Length; i += 2)
            {
                if (i + 1 < commands.Length)
                {
                    rows.Add(new[] { commands[i].Description, commands[i + 1].Description });
                }
                else
                {
                    rows.Add(new[] { commands[i].Description });
                }
            }

            var keyboard = new { keyboard = rows, resize_keyboard = true };
            return JsonConvert.SerializeObject(keyboard);
        }

        private static IEnumerable<string> SplitForTelegram(string text)
        {
            if (text.Length <= TelegramMaxLength)
            {
                yield return text;
                yield break;
            }

            int index = 0;
            while (index < text.Length)
            {
                int length = Math.Min(TelegramMaxLength, text.Length - index);
                yield return text.Substring(index, length);
                index += length;
            }
        }

        public void Dispose()
        {
            _disposed = true;
            try
            {
                _httpClient?.Dispose();
            }
            catch
            {
                // ignore
            }
        }
    }

    /// <summary>
    /// Дополнительный получатель оповещений: chat id + выбранный уровень типов сообщений.
    /// </summary>
    public sealed class TelegramExtraRecipient
    {
        public TelegramExtraRecipient(string chatId, string level)
        {
            ChatId = (chatId ?? string.Empty).Trim();
            Level = string.IsNullOrWhiteSpace(level) ? SecondaryTelegramLevels.Off : level.Trim();
        }

        public string ChatId { get; }
        public string Level { get; }

        public bool IsActive =>
            ChatId.Length > 0 && !string.Equals(Level, SecondaryTelegramLevels.Off, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Рассыльщик копий оповещений на дополнительные chat id одного Telegram-бота
    /// (переиспользует токен основного или дополнительного бота). Каждому получателю —
    /// свой фильтр типов (User / User+Error / Все). Plain text, фоновая очередь, без влияния на торговлю.
    /// </summary>
    public sealed class TelegramFanoutNotifier : IDisposable
    {
        private const int TelegramMaxLength = 3900;

        private readonly HttpClient _httpClient;
        private readonly ConcurrentQueue<(string Text, string ChatId)> _queue
            = new ConcurrentQueue<(string, string)>();
        private readonly object _workerSync = new object();

        private Thread _worker;
        private volatile bool _disposed;

        private volatile string _botToken = string.Empty;
        private volatile TelegramExtraRecipient[] _recipients = Array.Empty<TelegramExtraRecipient>();

        public TelegramFanoutNotifier()
        {
            _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(35) };
        }

        public void Configure(string botToken, IReadOnlyList<TelegramExtraRecipient> recipients)
        {
            _botToken = (botToken ?? string.Empty).Trim();
            _recipients = recipients == null
                ? Array.Empty<TelegramExtraRecipient>()
                : recipients.Where(r => r != null && r.IsActive).ToArray();
        }

        public bool HasActiveRecipients => _botToken.Length > 0 && _recipients.Length > 0;

        public void Send(string text, LogMessageType type)
        {
            if (_disposed || !HasActiveRecipients || string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            TelegramExtraRecipient[] recipients = _recipients;
            bool queued = false;

            foreach (TelegramExtraRecipient recipient in recipients)
            {
                if (!SecondaryTelegramLevels.ShouldMirror(recipient.Level, type))
                {
                    continue;
                }

                foreach (string chunk in SplitForTelegram(text))
                {
                    _queue.Enqueue((chunk, recipient.ChatId));
                    queued = true;
                }
            }

            if (queued)
            {
                EnsureWorker();
            }
        }

        private void EnsureWorker()
        {
            if (_worker != null || _disposed)
            {
                return;
            }

            lock (_workerSync)
            {
                if (_worker != null || _disposed)
                {
                    return;
                }

                _worker = new Thread(Pump)
                {
                    IsBackground = true,
                    Name = "FundingTelegramFanout"
                };
                _worker.Start();
            }
        }

        private void Pump()
        {
            while (!_disposed)
            {
                try
                {
                    if (_queue.TryDequeue(out (string Text, string ChatId) item))
                    {
                        SendNow(item.Text, item.ChatId);
                    }
                    else
                    {
                        Thread.Sleep(400);
                    }
                }
                catch
                {
                    Thread.Sleep(1000);
                }
            }
        }

        private void SendNow(string text, string chatId)
        {
            string token = _botToken;
            if (token.Length == 0 || string.IsNullOrEmpty(chatId))
            {
                return;
            }

            try
            {
                string url = $"https://api.telegram.org/bot{token}/sendMessage" +
                             $"?chat_id={Uri.EscapeDataString(chatId)}" +
                             $"&text={Uri.EscapeDataString(text)}" +
                             $"&disable_web_page_preview=true";

                HttpResponseMessage response = _httpClient.GetAsync(url).Result;
                _ = response.Content.ReadAsStringAsync().Result;
            }
            catch
            {
                // Сетевые ошибки дополнительных получателей не должны влиять на торговлю.
            }
        }

        private static IEnumerable<string> SplitForTelegram(string text)
        {
            if (text.Length <= TelegramMaxLength)
            {
                yield return text;
                yield break;
            }

            int index = 0;
            while (index < text.Length)
            {
                int length = Math.Min(TelegramMaxLength, text.Length - index);
                yield return text.Substring(index, length);
                index += length;
            }
        }

        public void Dispose()
        {
            _disposed = true;
            try
            {
                _httpClient?.Dispose();
            }
            catch
            {
                // ignore
            }
        }
    }

    /// <summary>
    /// Допустимые уровни зеркалирования сообщений во второй Telegram-канал.
    /// </summary>
    public static class SecondaryTelegramLevels
    {
        public const string Off = "Off";
        public const string UserOnly = "User";
        public const string UserError = "User+Error";
        public const string All = "User+System+Error";

        public static readonly string[] All3 = { UserOnly, UserError, All };

        /// <summary>Список уровней с пунктом «Off» — для опциональных получателей.</summary>
        public static readonly string[] WithOff = { Off, UserOnly, UserError, All };

        public static bool ShouldMirror(string level, LogMessageType type)
        {
            switch (level)
            {
                case Off:
                    return false;
                case All:
                    return type == LogMessageType.User
                        || type == LogMessageType.System
                        || type == LogMessageType.Error;
                case UserError:
                    return type == LogMessageType.User || type == LogMessageType.Error;
                case UserOnly:
                default:
                    return type == LogMessageType.User;
            }
        }
    }

    public enum SignalBotState
    {
        Idle,
        SignalLoaded,
        WaitingFunding,
        PositionsOpen,
        Closing,
        Cooldown
    }

    /// <summary>
    /// Close успешен → State=Closing, но цикл не complete (другие пары ждут funding)
    /// → часы Closing при 0 owned ног. Сброс в WaitingFunding.
    /// </summary>
    public static class CarryTradeClosingStateRecoveryLogic
    {
        public static bool ShouldRecoverFromStuckClosing(
            SignalBotState state,
            bool hasOwnedOpenCarryLegs) =>
            state == SignalBotState.Closing && !hasOwnedOpenCarryLegs;
    }

    public static class SignalCycleRecoveryLogic
    {
        public static bool AllPairsBlockedForEntry<TPair>(
            IEnumerable<TPair> pairs,
            Func<TPair, bool> canEnterByFunding)
            where TPair : class
        {
            if (pairs == null || canEnterByFunding == null)
            {
                return false;
            }

            bool hasActive = false;
            foreach (var pair in pairs)
            {
                if (pair == null)
                {
                    continue;
                }

                hasActive = true;
                if (canEnterByFunding(pair))
                {
                    return false;
                }
            }

            return hasActive;
        }

        public static bool ShouldRecoverStaleWaitingCycle(
            DateTime nowUtc,
            DateTime blockedSinceUtc,
            int staleMinutes)
        {
            if (staleMinutes <= 0 || blockedSinceUtc == DateTime.MinValue)
            {
                return false;
            }

            return (nowUtc - blockedSinceUtc.ToUniversalTime()).TotalMinutes >= staleMinutes;
        }
    }

    public sealed class SignalCsvRecord
    {
        public string Symbol { get; set; } = string.Empty;
        public string LegLongExchange { get; set; } = string.Empty;
        public string LegShortExchange { get; set; } = string.Empty;
        public decimal FundingRateLong { get; set; }
        public decimal FundingRateShort { get; set; }
        public decimal SpreadFund { get; set; }
        public decimal NetProfit { get; set; }
        public decimal PnlPct { get; set; }
        public decimal Capital { get; set; }
        public decimal TotalCommissions { get; set; }
        public decimal LiquidityScore { get; set; }
        public int FundingIntervalMinutes { get; set; }
        public DateTime? NextFundingLongTime { get; set; }
        public DateTime? NextFundingShortTime { get; set; }
        public DateTime? CreatedAt { get; set; }
        public decimal OiChange24hPct { get; set; }
        public decimal LsRatioAccounts { get; set; }
        public decimal LsRatioTop { get; set; }
        public decimal OiChange24hPctLong { get; set; }
        public decimal LsRatioAccountsLong { get; set; }
        public decimal LsRatioTopLong { get; set; }
    }

    public static class CoinNameNormalizer
    {
        public static string GetBaseCoinName(string securityName, string suffixesToStrip)
        {
            if (string.IsNullOrEmpty(securityName))
            {
                return securityName;
            }

            string name = securityName;

            if (!string.IsNullOrEmpty(suffixesToStrip))
            {
                string[] suffixes = suffixesToStrip.Split(',');
                Array.Sort(suffixes, (a, b) => b.Length.CompareTo(a.Length));

                foreach (string suffix in suffixes)
                {
                    string s = suffix.Trim();
                    if (!string.IsNullOrEmpty(s))
                    {
                        name = name.Replace(s, "");
                    }
                }
            }

            name = name.TrimEnd('-', '_', '.', '/');

            if (name.Contains('/'))
            {
                name = name.Split('/')[0];
            }

            return name;
        }

        /// <summary>
        /// Ключ TabCaches/FundingCaches: не null и не пустой (Dictionary не принимает null key).
        /// </summary>
        public static bool TryGetTabCacheKey(string securityName, string suffixesToStrip, out string cacheKey)
        {
            cacheKey = GetBaseCoinName(securityName, suffixesToStrip);
            return !string.IsNullOrWhiteSpace(cacheKey);
        }

        public static string GetBaseCoinFromSignalSymbol(string symbol, string suffixesToStrip)
        {
            if (string.IsNullOrWhiteSpace(symbol))
            {
                return symbol;
            }

            return GetBaseCoinName(symbol.Trim().ToUpperInvariant(), suffixesToStrip);
        }
    }

    /// <summary>
    /// UI «Skip Coins (CSV)»: база монеты из сигнала против списка (INJ, HOME).
    /// Stateless — без коллекций на боте.
    /// </summary>
    public static class CoinSkipListLogic
    {
        public static bool IsSkipped(string symbol, string skipCsv, string suffixesToStrip)
        {
            if (string.IsNullOrWhiteSpace(skipCsv) || string.IsNullOrWhiteSpace(symbol))
            {
                return false;
            }

            string coin = CoinNameNormalizer.GetBaseCoinFromSignalSymbol(symbol, suffixesToStrip);
            if (string.IsNullOrWhiteSpace(coin))
            {
                return false;
            }

            string[] parts = skipCsv.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                string skip = CoinNameNormalizer.GetBaseCoinFromSignalSymbol(parts[i].Trim(), suffixesToStrip);
                if (!string.IsNullOrEmpty(skip) &&
                    string.Equals(skip, coin, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// Безопасный ключ монеты для Dictionary/HashSet (poll-path): SecurityName не null/пустой.
    /// </summary>
    public static class CarryTradePairCoinGuard
    {
        public static bool TryGetCoin(CarryTradePair pair, out string coin)
        {
            coin = pair?.SecurityName?.Trim();
            return !string.IsNullOrEmpty(coin);
        }
    }

    /// <summary>
    /// Прогрев/connect: медленные биржи (REST rate-limit) — первыми, чтобы к funding-окну ноги успели подняться.
    /// </summary>
    public static class CarryTradeExchangeWarmPriority
    {
        public static readonly TimeSpan ConnectLogThrottle = TimeSpan.FromMinutes(5);
        public const int BatchSummaryMinCount = 2;
        public const int BatchSummaryMaxItems = 12;

        private static readonly string[] SlowExchangeFirst =
        {
            "binance",
            "bitget",
            "okx",
            "bybit"
        };

        public static int GetConnectPriority(string exchangeId)
        {
            if (string.IsNullOrWhiteSpace(exchangeId))
            {
                return SlowExchangeFirst.Length;
            }

            string id = exchangeId.Trim().ToLowerInvariant();
            for (int i = 0; i < SlowExchangeFirst.Length; i++)
            {
                if (id == SlowExchangeFirst[i])
                {
                    return i;
                }
            }

            return SlowExchangeFirst.Length;
        }

        public static int[] OrderLegIndices(int legA, int legB, Func<int, string> exchangeIdForScreener)
        {
            if (legA == legB)
            {
                return new[] { legA };
            }

            int priA = GetConnectPriority(exchangeIdForScreener?.Invoke(legA));
            int priB = GetConnectPriority(exchangeIdForScreener?.Invoke(legB));
            return priA <= priB
                ? new[] { legA, legB }
                : new[] { legB, legA };
        }

        public static string FormatBurstSummary(string prefix, IReadOnlyList<string> items)
        {
            if (items == null || items.Count == 0)
            {
                return prefix;
            }

            if (items.Count == 1)
            {
                return $"{prefix} {items[0]}";
            }

            int shown = Math.Min(items.Count, BatchSummaryMaxItems);
            string body = string.Join("; ", items.Take(shown));
            if (items.Count > shown)
            {
                body += $"… (+{items.Count - shown})";
            }

            return $"{prefix} ({items.Count}): {body}";
        }
    }

    /// <summary>
    /// Маски имён инструментов по биржам (шаблон от примера BTC).
    /// </summary>
    public static class ExchangeSymbolMasks
    {
        private static readonly Dictionary<string, string> DefaultTemplates = new(StringComparer.OrdinalIgnoreCase)
        {
            ["binance"] = "BTCUSDT",
            ["bybit"] = "BTCUSDT",
            ["okx"] = "BTC-USDT-SWAP",
            ["bitget"] = "BTCUSDT",
        };

        private static readonly Dictionary<string, string> CoinAliases = new(StringComparer.OrdinalIgnoreCase)
        {
            ["MATIC"] = "POLYGON",
        };

        public static string GetDefaultTemplate(string exchangeId)
        {
            if (string.IsNullOrWhiteSpace(exchangeId))
            {
                return "BTCUSDT";
            }

            return DefaultTemplates.TryGetValue(exchangeId.Trim(), out string template)
                ? template
                : "BTCUSDT";
        }

        public static string NormalizeCoinForExchange(string baseCoin, string exchangeId)
        {
            string coin = baseCoin?.Trim().ToUpperInvariant() ?? string.Empty;
            if (string.IsNullOrEmpty(coin))
            {
                return coin;
            }

            if (CoinAliases.TryGetValue(coin, out string alias) &&
                string.Equals(exchangeId?.Trim(), "bybit", StringComparison.OrdinalIgnoreCase))
            {
                return alias;
            }

            return coin;
        }
    }

    /// <summary>
    /// Шаблон имени инструмента на бирже. Пример: BTCUSDT → для ETH будет ETHUSDT.
    /// Поддерживает явный placeholder {COIN}, например {COIN}-USDT-SWAP.
    /// </summary>
    public static class ExchangeSymbolTemplate
    {
        public static string GetEffectiveTemplate(string exchangeId, string symbolExample)
        {
            if (!string.IsNullOrWhiteSpace(symbolExample))
            {
                return symbolExample.Trim();
            }

            return ExchangeSymbolMasks.GetDefaultTemplate(exchangeId);
        }

        public static List<string> BuildSymbolCandidates(string baseCoin, string exchangeId, string symbolExample)
        {
            var candidates = new List<string>();
            string coin = ExchangeSymbolMasks.NormalizeCoinForExchange(baseCoin, exchangeId);
            if (string.IsNullOrEmpty(coin))
            {
                return candidates;
            }

            void AddCandidate(string value)
            {
                if (string.IsNullOrWhiteSpace(value))
                {
                    return;
                }

                if (!candidates.Contains(value, StringComparer.OrdinalIgnoreCase))
                {
                    candidates.Add(value);
                }
            }

            AddCandidate(BuildSymbolFromExample(coin, GetEffectiveTemplate(exchangeId, symbolExample)));

            if (!string.IsNullOrWhiteSpace(symbolExample))
            {
                AddCandidate(BuildSymbolFromExample(coin, symbolExample.Trim()));
            }

            string defaultTemplate = ExchangeSymbolMasks.GetDefaultTemplate(exchangeId);
            AddCandidate(BuildSymbolFromExample(coin, defaultTemplate));

            switch (exchangeId?.Trim().ToLowerInvariant())
            {
                case "okx":
                    AddCandidate($"{coin}-USDT-SWAP");
                    AddCandidate($"{coin}-USD-SWAP");
                    break;
                case "binance":
                case "bybit":
                case "bitget":
                    AddCandidate($"{coin}USDT");
                    AddCandidate($"{coin}USDC");
                    break;
            }

            AddCandidate($"{coin}/USDT");
            return candidates;
        }

        public static string BuildPrimarySymbol(string baseCoin, string exchangeId, string symbolExample)
        {
            var candidates = BuildSymbolCandidates(baseCoin, exchangeId, symbolExample);
            return candidates.Count > 0 ? candidates[0] : string.Empty;
        }
        public static string BuildSymbolFromExample(string baseCoin, string example)
        {
            if (string.IsNullOrWhiteSpace(baseCoin))
            {
                return string.Empty;
            }

            if (string.IsNullOrWhiteSpace(example))
            {
                return baseCoin.Trim().ToUpperInvariant();
            }

            string template = example.Trim();
            string coin = baseCoin.Trim().ToUpperInvariant();

            if (template.Contains("{COIN}", StringComparison.OrdinalIgnoreCase))
            {
                return template.Replace("{COIN}", coin, StringComparison.OrdinalIgnoreCase);
            }

            string referenceCoin = ExtractReferenceCoinFromExample(template);
            if (string.IsNullOrEmpty(referenceCoin))
            {
                return template;
            }

            int idx = template.IndexOf(referenceCoin, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                return template;
            }

            return template.Remove(idx, referenceCoin.Length).Insert(idx, coin);
        }

        public static string ExtractReferenceCoinFromExample(string example)
        {
            if (string.IsNullOrWhiteSpace(example))
            {
                return "BTC";
            }

            string template = example.Trim();

            if (template.Contains("{COIN}", StringComparison.OrdinalIgnoreCase))
            {
                return "BTC";
            }

            int sepIdx = template.IndexOfAny(new[] { '-', '/', '_', '.' });
            if (sepIdx > 0)
            {
                return template.Substring(0, sepIdx).Trim().ToUpperInvariant();
            }

            var match = Regex.Match(template, @"^([A-Za-z0-9]+)", RegexOptions.CultureInvariant);
            if (!match.Success)
            {
                return "BTC";
            }

            string leading = match.Groups[1].Value.ToUpperInvariant();
            string[] quoteSuffixes = { "USDT", "USDC", "BUSD", "USD" };

            foreach (string quote in quoteSuffixes)
            {
                if (leading.EndsWith(quote, StringComparison.OrdinalIgnoreCase) && leading.Length > quote.Length)
                {
                    return leading.Substring(0, leading.Length - quote.Length);
                }
            }

            return leading;
        }

        public static bool SecurityMatchesCoin(string securityName, string baseCoin, string example, string suffixesToStrip)
        {
            return SecurityMatchesCoin(securityName, baseCoin, string.Empty, example, suffixesToStrip);
        }

        public static bool SecurityMatchesCoin(
            string securityName,
            string baseCoin,
            string exchangeId,
            string example,
            string suffixesToStrip)
        {
            if (string.IsNullOrWhiteSpace(securityName) || string.IsNullOrWhiteSpace(baseCoin))
            {
                return false;
            }

            string trimmedSecurity = securityName.Trim();

            foreach (string candidate in BuildSymbolCandidates(baseCoin, exchangeId, example))
            {
                if (string.Equals(trimmedSecurity, candidate, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            string normalizedCoin = ExchangeSymbolMasks.NormalizeCoinForExchange(baseCoin, exchangeId);
            string tabCoin = CoinNameNormalizer.GetBaseCoinName(trimmedSecurity, suffixesToStrip);
            return string.Equals(tabCoin, normalizedCoin, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// CSV содержит только baseline-монеты scanner fallback (BTC/ETH/SOL) — нет alt shortlist.
    /// </summary>
    public static class SignalCsvBaselineFallbackLogic
    {
        public static readonly HashSet<string> BaselineCoins = new(StringComparer.OrdinalIgnoreCase)
        {
            "BTC", "ETH", "SOL"
        };

        /// <summary>
        /// Минимальный набор монет на каждом screener биржи (вкладки без auto-connect).
        /// </summary>
        public static void MergeBaselineCoinsInto(HashSet<string> coins)
        {
            if (coins == null)
            {
                return;
            }

            foreach (string coin in BaselineCoins)
            {
                coins.Add(coin);
            }
        }

        public static bool ContainsOnlyBaselineCoins(IReadOnlyList<SignalCsvRecord> records, string suffixesToStrip)
        {
            if (records == null || records.Count == 0)
            {
                return false;
            }

            var uniqueCoins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (SignalCsvRecord record in records)
            {
                string coin = CoinNameNormalizer.GetBaseCoinFromSignalSymbol(record.Symbol, suffixesToStrip);
                if (string.IsNullOrWhiteSpace(coin))
                {
                    continue;
                }

                uniqueCoins.Add(coin);
            }

            if (uniqueCoins.Count == 0)
            {
                return false;
            }

            foreach (string coin in uniqueCoins)
            {
                if (!BaselineCoins.Contains(coin))
                {
                    return false;
                }
            }

            return true;
        }

        public static bool IsCoinGlassFallbackSource(string source)
        {
            return string.Equals(source?.Trim(), "fallback", StringComparison.OrdinalIgnoreCase);
        }

        public static bool PreviousCsvExists(string path)
        {
            return !string.IsNullOrWhiteSpace(path) && File.Exists(path);
        }

        /// <summary>
        /// CoinGlass fallback / baseline-only shortlist must not overwrite a previous current.csv.
        /// Cold start (no file) still allows writing BTC/ETH/SOL.
        /// </summary>
        public static bool ShouldSkipCsvExportToPreservePrevious(
            bool isFallbackOrBaselineOnly,
            bool previousCsvExists)
        {
            return isFallbackOrBaselineOnly && previousCsvExists;
        }
    }

    /// <summary>
    /// Phase1 пишет current.csv без OI/L/S (нули). Пока phase2 не дописал — не затираем
    /// прошлые метрики той же пары. Phase2 поверх пишет свежие; нули после 429 тоже
    /// не вытесняют last-good.
    /// </summary>
    public static class SignalCsvKeepLastGoodMetricsLogic
    {
        public static string PairKey(string symbol, string longExchange, string shortExchange)
        {
            return string.Concat(
                (symbol ?? string.Empty).Trim(),
                "|",
                (longExchange ?? string.Empty).Trim().ToLowerInvariant(),
                "|",
                (shortExchange ?? string.Empty).Trim().ToLowerInvariant());
        }

        /// <summary>
        /// Копирует OI/L/S/liquidity из previous, если incoming поле пустое.
        /// Возвращает число заполненных полей.
        /// </summary>
        public static int MergeMissingMetrics(
            IList<ArbitrageSignalRecord> incoming,
            IReadOnlyList<SignalCsvRecord> previous)
        {
            if (incoming == null || incoming.Count == 0 || previous == null || previous.Count == 0)
            {
                return 0;
            }

            var map = new Dictionary<string, SignalCsvRecord>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < previous.Count; i++)
            {
                SignalCsvRecord prev = previous[i];
                if (prev == null)
                {
                    continue;
                }

                string key = PairKey(prev.Symbol, prev.LegLongExchange, prev.LegShortExchange);
                if (key.Length <= 2)
                {
                    continue;
                }

                map[key] = prev;
            }

            if (map.Count == 0)
            {
                return 0;
            }

            int filled = 0;
            for (int i = 0; i < incoming.Count; i++)
            {
                ArbitrageSignalRecord row = incoming[i];
                if (row == null)
                {
                    continue;
                }

                string key = PairKey(row.Symbol, row.LegLongExchange, row.LegShortExchange);
                if (!map.TryGetValue(key, out SignalCsvRecord prev))
                {
                    continue;
                }

                filled += CopyPositive(row.LsRatioAccounts, prev.LsRatioAccounts, v => row.LsRatioAccounts = v);
                filled += CopyPositive(row.LsRatioTop, prev.LsRatioTop, v => row.LsRatioTop = v);
                filled += CopyPositive(row.LsRatioAccountsLong, prev.LsRatioAccountsLong, v => row.LsRatioAccountsLong = v);
                filled += CopyPositive(row.LsRatioTopLong, prev.LsRatioTopLong, v => row.LsRatioTopLong = v);
                filled += CopyPositive(row.LiquidityScore, prev.LiquidityScore, v => row.LiquidityScore = v);
                filled += CopyNonZero(row.OiChange24hPct, prev.OiChange24hPct, v => row.OiChange24hPct = v);
                filled += CopyNonZero(row.OiChange24hPctLong, prev.OiChange24hPctLong, v => row.OiChange24hPctLong = v);
            }

            return filled;
        }

        private static int CopyPositive(decimal dest, decimal src, Action<decimal> assign)
        {
            if (dest <= 0m && src > 0m)
            {
                assign(src);
                return 1;
            }

            return 0;
        }

        private static int CopyNonZero(decimal dest, decimal src, Action<decimal> assign)
        {
            if (dest == 0m && src != 0m)
            {
                assign(src);
                return 1;
            }

            return 0;
        }
    }

    public static class SignalCsvParser
    {
        public static readonly string[] RequiredColumns =
        {
            "symbol", "leg_long_exchange", "leg_short_exchange",
            "funding_rate_long", "funding_rate_short", "spread_fund",
            "net_profit", "pnl_pct", "capital", "total_commissions",
            "liquidity_score", "funding_interval_minutes",
            "next_funding_long_time", "next_funding_short_time", "created_at"
        };

        public static List<SignalCsvRecord> ParseFile(string path)
        {
            if (!File.Exists(path))
            {
                return new List<SignalCsvRecord>();
            }

            return ParseLines(File.ReadAllLines(path, Encoding.UTF8));
        }

        public static List<SignalCsvRecord> ParseLines(IReadOnlyList<string> lines)
        {
            var result = new List<SignalCsvRecord>();

            if (lines == null || lines.Count < 2)
            {
                return result;
            }

            var header = SplitCsvLine(lines[0]);
            var columnIndex = BuildColumnIndex(header);

            for (int i = 1; i < lines.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(lines[i]))
                {
                    continue;
                }

                var fields = SplitCsvLine(lines[i]);
                var record = ParseRecord(fields, columnIndex);

                if (record != null)
                {
                    result.Add(record);
                }
            }

            return result;
        }

        public static string BuildFingerprint(IReadOnlyList<SignalCsvRecord> records)
        {
            if (records == null || records.Count == 0)
            {
                return string.Empty;
            }

            var sb = new StringBuilder();
            foreach (var r in records.OrderBy(x => x.Symbol).ThenBy(x => x.LegLongExchange))
            {
                sb.Append(r.Symbol).Append('|')
                    .Append(r.LegLongExchange).Append('|')
                    .Append(r.LegShortExchange).Append('|')
                    .Append(r.CreatedAt?.ToUniversalTime().ToString("O") ?? string.Empty)
                    .Append(';');
            }

            return sb.ToString();
        }

        /// <summary>Максимальный created_at среди строк CSV (UTC). MinValue — файла нет или created_at пуст.</summary>
        public static DateTime GetLatestCreatedAtUtc(string path)
        {
            var records = ParseFile(path);
            DateTime latest = DateTime.MinValue;

            foreach (SignalCsvRecord record in records)
            {
                if (!record.CreatedAt.HasValue)
                {
                    continue;
                }

                DateTime created = record.CreatedAt.Value.ToUniversalTime();
                if (created > latest)
                {
                    latest = created;
                }
            }

            return latest;
        }

        private static Dictionary<string, int> BuildColumnIndex(IReadOnlyList<string> header)
        {
            var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < header.Count; i++)
            {
                map[header[i].Trim()] = i;
            }

            return map;
        }

        private static SignalCsvRecord ParseRecord(IReadOnlyList<string> fields, IReadOnlyDictionary<string, int> columnIndex)
        {
            string symbol = GetField(fields, columnIndex, "symbol");
            string longEx = GetField(fields, columnIndex, "leg_long_exchange");
            string shortEx = GetField(fields, columnIndex, "leg_short_exchange");

            if (string.IsNullOrWhiteSpace(symbol) ||
                string.IsNullOrWhiteSpace(longEx) ||
                string.IsNullOrWhiteSpace(shortEx))
            {
                return null;
            }

            return new SignalCsvRecord
            {
                Symbol = symbol.Trim(),
                LegLongExchange = longEx.Trim().ToLowerInvariant(),
                LegShortExchange = shortEx.Trim().ToLowerInvariant(),
                FundingRateLong = ParseDecimal(GetField(fields, columnIndex, "funding_rate_long")),
                FundingRateShort = ParseDecimal(GetField(fields, columnIndex, "funding_rate_short")),
                SpreadFund = ParseDecimal(GetField(fields, columnIndex, "spread_fund")),
                NetProfit = ParseDecimal(GetField(fields, columnIndex, "net_profit")),
                PnlPct = ParseDecimal(GetField(fields, columnIndex, "pnl_pct")),
                Capital = ParseDecimal(GetField(fields, columnIndex, "capital")),
                TotalCommissions = ParseDecimal(GetField(fields, columnIndex, "total_commissions")),
                LiquidityScore = ParseDecimal(GetField(fields, columnIndex, "liquidity_score")),
                FundingIntervalMinutes = ParseInt(GetField(fields, columnIndex, "funding_interval_minutes"), 480),
                NextFundingLongTime = ParseDateTime(GetField(fields, columnIndex, "next_funding_long_time")),
                NextFundingShortTime = ParseDateTime(GetField(fields, columnIndex, "next_funding_short_time")),
                CreatedAt = ParseDateTime(GetField(fields, columnIndex, "created_at")),
                OiChange24hPct = ParseDecimal(GetField(fields, columnIndex, "oi_24h_change")),
                LsRatioAccounts = ParseDecimal(GetField(fields, columnIndex, "ls_ratio_accounts")),
                LsRatioTop = ParseDecimal(GetField(fields, columnIndex, "ls_ratio_top")),
                OiChange24hPctLong = ParseDecimal(GetField(fields, columnIndex, "oi_24h_change_long")),
                LsRatioAccountsLong = ParseDecimal(GetField(fields, columnIndex, "ls_ratio_accounts_long")),
                LsRatioTopLong = ParseDecimal(GetField(fields, columnIndex, "ls_ratio_top_long"))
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
            if (string.IsNullOrWhiteSpace(value))
            {
                return 0m;
            }

            return decimal.TryParse(value, NumberStyles.Any, CultureInfo.InvariantCulture, out decimal result)
                ? result
                : 0m;
        }

        private static int ParseInt(string value, int defaultValue)
        {
            return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int result)
                ? result
                : defaultValue;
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

            if (DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTime dt))
            {
                return DateTime.SpecifyKind(dt, DateTimeKind.Utc);
            }

            return null;
        }

        private static string[] SplitCsvLine(string line)
        {
            return line.Split(',');
        }
    }

    public static class ExchangeIndexResolver
    {
        public static int Resolve(string exchangeId, IReadOnlyList<string> configuredExchangeIds, IReadOnlyList<string> screenerTabNames)
        {
            if (string.IsNullOrWhiteSpace(exchangeId))
            {
                return -1;
            }

            string normalized = exchangeId.Trim().ToLowerInvariant();

            for (int i = 0; i < configuredExchangeIds.Count; i++)
            {
                if (string.Equals(configuredExchangeIds[i]?.Trim(), normalized, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }

            if (screenerTabNames != null)
            {
                for (int i = 0; i < screenerTabNames.Count; i++)
                {
                    string tabName = screenerTabNames[i] ?? string.Empty;
                    if (tabName.IndexOf(normalized, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return i;
                    }
                }
            }

            return -1;
        }
    }

    public static class CarryTradeFundingTimeLogic
    {
        private static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        /// <summary>
        /// После :00 держим пару тёплой, пока WS не пришлёт следующий NextFundingTime.
        /// </summary>
        public const int PostSettlementWarmGraceMinutes = 20;

        /// <summary>
        /// Roll-forward только для слота, который только что прошёл — не из пина часовой давности.
        /// </summary>
        public const int RollForwardMaxExpiredAgeMinutes = 60;

        public static bool IsTrustedFundingIntervalHours(int intervalHours)
        {
            return intervalHours == 1 || intervalHours == 4 || intervalHours == 8;
        }

        public static bool IsKnownFundingTime(DateTime fundingUtc)
        {
            return fundingUtc.ToUniversalTime().Year > 1970;
        }

        public static bool IsFutureFundingTime(DateTime nowUtc, DateTime fundingUtc)
        {
            if (!IsKnownFundingTime(fundingUtc))
            {
                return false;
            }

            return fundingUtc.ToUniversalTime() > nowUtc.ToUniversalTime();
        }

        /// <summary>
        /// Закрепляет NextFundingTime на текущий settlement-час: после установки не перезаписывает
        /// мелкими отличиями API, пока settlement не прошёл.
        /// </summary>
        public static bool TryApplyNextFundingTime(ref DateTime cachedNextFundingUtc, DateTime candidateUtc, DateTime nowUtc)
        {
            DateTime candidate = candidateUtc.ToUniversalTime();
            DateTime now = nowUtc.ToUniversalTime();

            if (!IsKnownFundingTime(candidate) || candidate <= now)
            {
                return false;
            }

            if (!IsKnownFundingTime(cachedNextFundingUtc))
            {
                cachedNextFundingUtc = candidate;
                return true;
            }

            DateTime pinned = cachedNextFundingUtc.ToUniversalTime();
            if (pinned <= now)
            {
                cachedNextFundingUtc = candidate;
                return true;
            }

            if (IsSameSettlementHour(pinned, candidate))
            {
                return false;
            }

            if (candidate < pinned)
            {
                cachedNextFundingUtc = candidate;
                return true;
            }

            return false;
        }

        /// <summary>
        /// Будущий кандидат — как <see cref="TryApplyNextFundingTime"/>.
        /// Прошедший — оставляем более поздний слот (CSV 08:00 бьёт кэш 04:00), чтобы roll-forward
        /// шёл от только что прошедшего settlement, не от старого пина.
        /// </summary>
        public static bool TryObserveFundingTime(ref DateTime cachedNextFundingUtc, DateTime candidateUtc, DateTime nowUtc)
        {
            if (!IsKnownFundingTime(candidateUtc))
            {
                return false;
            }

            DateTime candidate = candidateUtc.ToUniversalTime();
            DateTime now = nowUtc.ToUniversalTime();
            if (candidate > now)
            {
                return TryApplyNextFundingTime(ref cachedNextFundingUtc, candidate, now);
            }

            if (!IsKnownFundingTime(cachedNextFundingUtc) ||
                candidate > cachedNextFundingUtc.ToUniversalTime())
            {
                cachedNextFundingUtc = candidate;
                return true;
            }

            return false;
        }

        /// <summary>
        /// Если pinned ≤ now и interval 1/4/8h — сдвигает на следующий слот.
        /// Не использует CSV 480 вслепую. Слишком старый пин не крутит.
        /// </summary>
        public static bool TryRollForwardExpiredFundingTime(
            ref DateTime cachedNextFundingUtc,
            int intervalHours,
            DateTime nowUtc)
        {
            if (!IsTrustedFundingIntervalHours(intervalHours) ||
                !IsKnownFundingTime(cachedNextFundingUtc))
            {
                return false;
            }

            DateTime now = nowUtc.ToUniversalTime();
            DateTime pinned = cachedNextFundingUtc.ToUniversalTime();
            if (pinned > now)
            {
                return false;
            }

            double ageMinutes = (now - pinned).TotalMinutes;
            if (ageMinutes > RollForwardMaxExpiredAgeMinutes)
            {
                return false;
            }

            DateTime next = pinned.AddHours(intervalHours);
            int guard = 0;
            while (next <= now && guard < 24)
            {
                next = next.AddHours(intervalHours);
                guard++;
            }

            if (next <= now)
            {
                return false;
            }

            cachedNextFundingUtc = next;
            return true;
        }

        public static bool IsExpiredFundingWithinGrace(
            DateTime nowUtc,
            DateTime longFundingUtc,
            DateTime shortFundingUtc,
            int graceMinutes)
        {
            if (graceMinutes <= 0)
            {
                return false;
            }

            DateTime now = nowUtc.ToUniversalTime();
            foreach (DateTime fundingUtc in new[] { longFundingUtc, shortFundingUtc })
            {
                if (!IsKnownFundingTime(fundingUtc))
                {
                    continue;
                }

                double ageMinutes = (now - fundingUtc.ToUniversalTime()).TotalMinutes;
                if (ageMinutes >= 0 && ageMinutes <= graceMinutes)
                {
                    return true;
                }
            }

            return false;
        }

        public static bool IsSameSettlementHour(DateTime aUtc, DateTime bUtc)
        {
            aUtc = aUtc.ToUniversalTime();
            bUtc = bUtc.ToUniversalTime();
            return aUtc.Year == bUtc.Year &&
                   aUtc.Month == bUtc.Month &&
                   aUtc.Day == bUtc.Day &&
                   aUtc.Hour == bUtc.Hour;
        }

        public static DateTime NormalizeOsEngineFundingTime(DateTime fundingTime)
        {
            if (!IsKnownFundingTime(fundingTime))
            {
                return Epoch;
            }

            return fundingTime.ToUniversalTime();
        }
    }

    public static class FundingTimingLogic
    {
        /// <summary>
        /// Сканер: один запуск в UTC-час, когда текущая минута >= scheduledMinute и в этом часе ещё не было скана.
        /// </summary>
        public static bool IsScheduledHourMinuteReached(DateTime nowUtc, int scheduledMinute, DateTime lastCompletedUtc)
        {
            if (nowUtc.Minute < scheduledMinute)
            {
                return false;
            }

            if (lastCompletedUtc == DateTime.MinValue)
            {
                return true;
            }

            return lastCompletedUtc.Year != nowUtc.Year
                || lastCompletedUtc.Month != nowUtc.Month
                || lastCompletedUtc.Day != nowUtc.Day
                || lastCompletedUtc.Hour != nowUtc.Hour;
        }

        /// <summary>
        /// Основной скан пропущен: текущая минута ≥ scheduledMinute, а успешного скана в этом UTC-часе не было.
        /// </summary>
        public static bool WasScheduledScanMissedThisHour(
            DateTime nowUtc,
            int scheduledMinute,
            DateTime lastCompletedUtc)
        {
            return IsScheduledHourMinuteReached(nowUtc, scheduledMinute, lastCompletedUtc);
        }

        /// <summary>
        /// Окно основного скана: scheduledMinute … scheduledMinute+grace (напр. :35–:39).
        /// </summary>
        public static bool IsPrimaryScanWindow(DateTime nowUtc, int scheduledMinute, int graceMinutesAfterScheduled = 4)
        {
            if (graceMinutesAfterScheduled < 0)
            {
                graceMinutesAfterScheduled = 0;
            }

            return nowUtc.Minute >= scheduledMinute
                && nowUtc.Minute <= scheduledMinute + graceMinutesAfterScheduled;
        }

        /// <summary>
        /// Минуты до ближайшего settlement на границе UTC-часа (:00). Прокси для catch-up до загрузки funding-времён.
        /// </summary>
        public static double MinutesToNextUtcHourSettlement(DateTime nowUtc)
        {
            var nextHour = new DateTime(
                nowUtc.Year,
                nowUtc.Month,
                nowUtc.Day,
                nowUtc.Hour,
                0,
                0,
                DateTimeKind.Utc).AddHours(1);

            return (nextHour - nowUtc).TotalMinutes;
        }

        /// <summary>
        /// Catch-up: после CSV executor'у нужно openAt + warmLead минут до funding settlement
        /// (прогрев/Connect перед окном входа ShouldOpenBeforeFunding).
        /// </summary>
        public static bool ShouldAllowCatchUpScan(
            double minutesToNearestFunding,
            int openAtMinutesBeforeFunding,
            int maxMinutesBeforeFunding,
            int warmLeadMinutes)
        {
            if (minutesToNearestFunding <= 0 || minutesToNearestFunding > maxMinutesBeforeFunding)
            {
                return false;
            }

            if (openAtMinutesBeforeFunding <= 0 || warmLeadMinutes < 0)
            {
                return false;
            }

            return minutesToNearestFunding >= openAtMinutesBeforeFunding + warmLeadMinutes;
        }

        /// <summary>
        /// CSV уже покрывает текущий час (created_at ≥ scheduledMinute в том же UTC-часе).
        /// </summary>
        public static bool CsvCreatedAtCoversScheduledHour(
            DateTime nowUtc,
            DateTime csvCreatedAtUtc,
            int scheduledMinute)
        {
            if (csvCreatedAtUtc == DateTime.MinValue || csvCreatedAtUtc.Year <= 1970)
            {
                return false;
            }

            csvCreatedAtUtc = csvCreatedAtUtc.ToUniversalTime();
            nowUtc = nowUtc.ToUniversalTime();

            if (csvCreatedAtUtc.Year != nowUtc.Year
                || csvCreatedAtUtc.Month != nowUtc.Month
                || csvCreatedAtUtc.Day != nowUtc.Day
                || csvCreatedAtUtc.Hour != nowUtc.Hour)
            {
                return false;
            }

            return csvCreatedAtUtc.Minute >= scheduledMinute;
        }

        public static double MinutesToNearestFunding(DateTime nowUtc, DateTime longFundingUtc, DateTime shortFundingUtc)
        {
            double minMinutes = double.MaxValue;

            foreach (DateTime fundingUtc in new[] { longFundingUtc, shortFundingUtc })
            {
                if (fundingUtc.Year <= 1970)
                {
                    continue;
                }

                double minutes = (fundingUtc.ToUniversalTime() - nowUtc).TotalMinutes;
                if (minutes > 0)
                {
                    minMinutes = Math.Min(minMinutes, minutes);
                }
            }

            return minMinutes == double.MaxValue ? -1 : minMinutes;
        }

        public static DateTime GetNearestFutureFundingUtc(DateTime nowUtc, DateTime longFundingUtc, DateTime shortFundingUtc)
        {
            DateTime nearest = DateTime.MaxValue;

            foreach (DateTime fundingUtc in new[] { longFundingUtc, shortFundingUtc })
            {
                if (fundingUtc.Year <= 1970)
                {
                    continue;
                }

                DateTime utc = fundingUtc.ToUniversalTime();
                if (utc > nowUtc && utc < nearest)
                {
                    nearest = utc;
                }
            }

            return nearest == DateTime.MaxValue ? DateTime.MinValue : nearest;
        }

        /// <summary>
        /// Executor: вход, когда ближайший funding в (0, maxMinutesBeforeFunding]
        /// и не раньше чем за openAtMinutesBeforeFunding минут (например 5 → :55 при funding :00).
        /// </summary>
        /// <param name="pairAlreadyOpened">Пара уже в позиции — повторный вход запрещён.</param>
        public static bool ShouldOpenBeforeFunding(
            double minutesToNearestFunding,
            int maxMinutesBeforeFunding,
            int openAtMinutesBeforeFunding,
            bool pairAlreadyOpened)
        {
            if (pairAlreadyOpened || maxMinutesBeforeFunding <= 0 || openAtMinutesBeforeFunding <= 0)
            {
                return false;
            }

            if (minutesToNearestFunding <= 0 || minutesToNearestFunding > maxMinutesBeforeFunding)
            {
                return false;
            }

            return minutesToNearestFunding <= openAtMinutesBeforeFunding;
        }

        /// <summary>
        /// Settlement funding прошёл, а пара так и не открылась в своём окне.
        /// </summary>
        public static bool ShouldMarkFundingOpenWindowMissed(
            double minutesToNearestFunding,
            bool pairAlreadyOpened,
            bool windowAlreadyMissed)
        {
            if (pairAlreadyOpened || windowAlreadyMissed)
            {
                return false;
            }

            return minutesToNearestFunding <= 0;
        }

        /// <summary>
        /// Хотя бы одна нога: точное время settlement в ближайшие windowMinutes (default 60).
        /// </summary>
        public static bool HasFundingSettlementInNearestHour(
            DateTime nowUtc,
            DateTime longFundingUtc,
            DateTime shortFundingUtc,
            double windowMinutes = 60)
        {
            double mins = MinutesToNearestFunding(nowUtc, longFundingUtc, shortFundingUtc);
            return mins > 0 && mins <= windowMinutes;
        }

        /// <summary>
        /// Трёхтировый прогрев: монета входит в warm-тир (её стоит держать подключённой), если
        /// ближайший settlement наступит в пределах warmTierMinutes. warmTierMinutes ≤ 0 — тиринг
        /// выключен, монета считается eligible. Время с неизвестным/прошедшим settlement → не eligible,
        /// кроме grace после :00 (нет будущего слота, но прошедший известен и свежий).
        /// </summary>
        public static bool IsWithinWarmTier(
            DateTime nowUtc,
            DateTime longFundingUtc,
            DateTime shortFundingUtc,
            int warmTierMinutes)
        {
            return IsWithinWarmTier(
                nowUtc,
                longFundingUtc,
                shortFundingUtc,
                warmTierMinutes,
                postSettlementGraceMinutes: 0);
        }

        public static bool IsWithinWarmTier(
            DateTime nowUtc,
            DateTime longFundingUtc,
            DateTime shortFundingUtc,
            int warmTierMinutes,
            int postSettlementGraceMinutes)
        {
            if (warmTierMinutes <= 0)
            {
                return true;
            }

            double mins = MinutesToNearestFunding(nowUtc, longFundingUtc, shortFundingUtc);
            if (mins > 0 && mins <= warmTierMinutes)
            {
                return true;
            }

            if (mins > 0)
            {
                return false;
            }

            return CarryTradeFundingTimeLogic.IsExpiredFundingWithinGrace(
                nowUtc,
                longFundingUtc,
                shortFundingUtc,
                postSettlementGraceMinutes);
        }

        /// <summary>
        /// Для входа нужно валидное будущее время хотя бы на одной ноге.
        /// </summary>
        public static bool HasExactFutureFundingTime(
            DateTime nowUtc,
            DateTime longFundingUtc,
            DateTime shortFundingUtc)
        {
            return CarryTradeFundingTimeLogic.IsFutureFundingTime(nowUtc, longFundingUtc) ||
                   CarryTradeFundingTimeLogic.IsFutureFundingTime(nowUtc, shortFundingUtc);
        }

        [Obsolete("Use overload with openAtMinutesBeforeFunding.")]
        public static bool ShouldOpenBeforeFunding(
            double minutesToNearestFunding,
            int maxMinutesBeforeFunding,
            bool positionsOpened)
        {
            return ShouldOpenBeforeFunding(
                minutesToNearestFunding,
                maxMinutesBeforeFunding,
                openAtMinutesBeforeFunding: 5,
                pairAlreadyOpened: positionsOpened);
        }

        [Obsolete("Use ShouldOpenBeforeFunding — вход по окну до funding, не по минуте часа.")]
        public static bool ShouldOpenEntry(DateTime nowUtc, int entryAtHourMinute, bool positionsOpened)
        {
            if (positionsOpened || nowUtc.Minute < entryAtHourMinute)
            {
                return false;
            }

            return true;
        }

        /// <summary>
        /// Ближайший funding (:00 UTC) после момента входа. Legacy fallback.
        /// </summary>
        public static DateTime GetFundingHourStartUtc(DateTime positionOpenTimeUtc)
        {
            var hourStart = new DateTime(
                positionOpenTimeUtc.Year,
                positionOpenTimeUtc.Month,
                positionOpenTimeUtc.Day,
                positionOpenTimeUtc.Hour,
                0,
                0,
                DateTimeKind.Utc);

            return hourStart.AddHours(1);
        }

        /// <summary>
        /// Дедлайн выхода: N минут после фактического settlement funding.
        /// </summary>
        public static DateTime GetExitDeadlineUtc(DateTime targetFundingUtc, int exitAfterMinutes)
        {
            return targetFundingUtc.ToUniversalTime().AddMinutes(exitAfterMinutes);
        }

        /// <summary>
        /// Legacy: дедлайн от :00 следующего часа после входа.
        /// </summary>
        public static DateTime GetExitDeadlineFromOpenUtc(DateTime positionOpenTimeUtc, int exitAfterHourMinutes)
        {
            return GetExitDeadlineUtc(GetFundingHourStartUtc(positionOpenTimeUtc), exitAfterHourMinutes);
        }

        public static bool ShouldCloseExit(
            DateTime nowUtc,
            DateTime targetFundingUtc,
            int exitAfterMinutes,
            bool pairHasOpenPosition,
            bool pairCloseCompleted)
        {
            if (!pairHasOpenPosition || pairCloseCompleted || targetFundingUtc.Year <= 1970)
            {
                return false;
            }

            return nowUtc >= GetExitDeadlineUtc(targetFundingUtc, exitAfterMinutes);
        }
    }

    /// <summary>
    /// Расписание shortlist-сканера: основной скан (:35) и catch-up после пропуска (ре-старт OsEngine).
    /// </summary>
    public static class ShortListScanScheduleLogic
    {
        public static bool TryResolveScanStart(
            DateTime nowUtc,
            int scheduledMinute,
            DateTime lastCompletedUtc,
            DateTime csvCreatedAtUtc,
            bool catchUpEnabled,
            int primaryGraceMinutes,
            int openAtMinutesBeforeFunding,
            int maxMinutesBeforeFunding,
            int warmLeadMinutes,
            out bool isCatchUp,
            out string blockReason)
        {
            isCatchUp = false;
            blockReason = string.Empty;

            if (!FundingTimingLogic.WasScheduledScanMissedThisHour(nowUtc, scheduledMinute, lastCompletedUtc))
            {
                return false;
            }

            if (FundingTimingLogic.CsvCreatedAtCoversScheduledHour(nowUtc, csvCreatedAtUtc, scheduledMinute))
            {
                blockReason = "CSV уже актуален для этого часа";
                return false;
            }

            if (FundingTimingLogic.IsPrimaryScanWindow(nowUtc, scheduledMinute, primaryGraceMinutes))
            {
                return true;
            }

            if (!catchUpEnabled)
            {
                blockReason = "catch-up выключен";
                return false;
            }

            double minsToFunding = FundingTimingLogic.MinutesToNextUtcHourSettlement(nowUtc);
            if (!FundingTimingLogic.ShouldAllowCatchUpScan(
                    minsToFunding,
                    openAtMinutesBeforeFunding,
                    maxMinutesBeforeFunding,
                    warmLeadMinutes))
            {
                blockReason =
                    $"до funding {minsToFunding:F0} мин < openAt+warm " +
                    $"({openAtMinutesBeforeFunding}+{warmLeadMinutes})";
                return false;
            }

            isCatchUp = true;
            return true;
        }
    }

    public static class FundingCycleLogic
    {
        public static bool IsPairAwaitingFundingOpen(CarryTradePair pair, DateTime nowUtc)
        {
            if (pair == null || !pair.IsActive || pair.FundingOpenWindowMissed)
            {
                return false;
            }

            if (OpenPositionConnectionPolicy.PairHasOpenLegs(pair))
            {
                return false;
            }

            if (!FundingTimingLogic.HasExactFutureFundingTime(
                    nowUtc,
                    pair.NextFundingTimeLong,
                    pair.NextFundingTimeShort))
            {
                return false;
            }

            double mins = FundingTimingLogic.MinutesToNearestFunding(
                nowUtc,
                pair.NextFundingTimeLong,
                pair.NextFundingTimeShort);

            return mins > 0;
        }

        public static bool IsSignalCycleComplete(IEnumerable<CarryTradePair> pairs, DateTime nowUtc)
        {
            if (pairs == null)
            {
                return true;
            }

            foreach (var pair in pairs)
            {
                if (!pair.IsActive)
                {
                    continue;
                }

                if (OpenPositionConnectionPolicy.PairHasOpenLegs(pair))
                {
                    return false;
                }

                if (IsPairAwaitingFundingOpen(pair, nowUtc))
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>
    /// Завершение funding-цикла: unowned сироты не держат цикл; при них — auto OnlyClose для sweep.
    /// </summary>
    public static class SignalCycleCompletionLogic
    {
        public static bool ShouldBlockCycleCompletion(bool hasOwnedOpenCarryLegs) =>
            hasOwnedOpenCarryLegs;

        public static bool ShouldAutoActivateOnlyClose(bool hasUnownedCarryLegs, string currentRegime) =>
            hasUnownedCarryLegs
            && CarryTradeRegimeLogic.IsMonitoringActive(currentRegime)
            && !CarryTradeRegimeLogic.IsOnlyClose(currentRegime);
    }

    /// <summary>
    /// Ключ ног пары для diff при обновлении CSV (одна монета — одна пара после dedup).
    /// </summary>
    public sealed class SignalCsvPairLegKey : IEquatable<SignalCsvPairLegKey>
    {
        public string Coin { get; }
        public int LongExIdx { get; }
        public int ShortExIdx { get; }

        public SignalCsvPairLegKey(string coin, int longExIdx, int shortExIdx)
        {
            Coin = coin ?? string.Empty;
            LongExIdx = longExIdx;
            ShortExIdx = shortExIdx;
        }

        public static SignalCsvPairLegKey FromPair(CarryTradePair pair)
        {
            return new SignalCsvPairLegKey(pair.SecurityName, pair.LongExIdx, pair.ShortExIdx);
        }

        public bool Equals(SignalCsvPairLegKey other)
        {
            if (other == null)
            {
                return false;
            }

            return LongExIdx == other.LongExIdx
                && ShortExIdx == other.ShortExIdx
                && string.Equals(Coin, other.Coin, StringComparison.OrdinalIgnoreCase);
        }

        public override bool Equals(object obj) => Equals(obj as SignalCsvPairLegKey);

        public override int GetHashCode()
        {
            return HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(Coin ?? string.Empty),
                LongExIdx,
                ShortExIdx);
        }
    }

    public sealed class SignalCsvPairRemap
    {
        public CarryTradePair Previous { get; }
        public CarryTradePair Current { get; }

        public SignalCsvPairRemap(CarryTradePair previous, CarryTradePair current)
        {
            Previous = previous;
            Current = current;
        }
    }

    public sealed class SignalCsvPairDiffResult
    {
        public IReadOnlyList<CarryTradePair> Unchanged { get; }
        public IReadOnlyList<CarryTradePair> Added { get; }
        public IReadOnlyList<CarryTradePair> Removed { get; }
        public IReadOnlyList<SignalCsvPairRemap> Remapped { get; }

        public SignalCsvPairDiffResult(
            IReadOnlyList<CarryTradePair> unchanged,
            IReadOnlyList<CarryTradePair> added,
            IReadOnlyList<CarryTradePair> removed,
            IReadOnlyList<SignalCsvPairRemap> remapped)
        {
            Unchanged = unchanged ?? Array.Empty<CarryTradePair>();
            Added = added ?? Array.Empty<CarryTradePair>();
            Removed = removed ?? Array.Empty<CarryTradePair>();
            Remapped = remapped ?? Array.Empty<SignalCsvPairRemap>();
        }
    }

    /// <summary>
    /// Diff списка пар при hot-reload CSV: пересекающиеся монеты с теми же ногами не трогаем.
    /// </summary>
    public static class SignalCsvPairDiffLogic
    {
        public static bool HasSameLegMapping(CarryTradePair previous, CarryTradePair current)
        {
            if (previous == null || current == null)
            {
                return false;
            }

            return previous.LongExIdx == current.LongExIdx
                && previous.ShortExIdx == current.ShortExIdx
                && string.Equals(previous.SecurityName, current.SecurityName, StringComparison.OrdinalIgnoreCase);
        }

        public static SignalCsvPairDiffResult Compute(
            IReadOnlyList<CarryTradePair> previousPairs,
            IReadOnlyList<CarryTradePair> currentPairs)
        {
            var previous = IndexActivePairs(previousPairs);
            var current = IndexActivePairs(currentPairs);

            var unchanged = new List<CarryTradePair>();
            var added = new List<CarryTradePair>();
            var removed = new List<CarryTradePair>();
            var remapped = new List<SignalCsvPairRemap>();

            foreach (var entry in current)
            {
                if (!previous.TryGetValue(entry.Key, out var oldPair))
                {
                    added.Add(entry.Value);
                    continue;
                }

                if (HasSameLegMapping(oldPair, entry.Value))
                {
                    unchanged.Add(entry.Value);
                }
                else
                {
                    remapped.Add(new SignalCsvPairRemap(oldPair, entry.Value));
                }
            }

            foreach (var entry in previous)
            {
                if (!current.ContainsKey(entry.Key))
                {
                    removed.Add(entry.Value);
                }
            }

            return new SignalCsvPairDiffResult(unchanged, added, removed, remapped);
        }

        private static Dictionary<string, CarryTradePair> IndexActivePairs(IReadOnlyList<CarryTradePair> pairs)
        {
            var index = new Dictionary<string, CarryTradePair>(StringComparer.OrdinalIgnoreCase);
            if (pairs == null)
            {
                return index;
            }

            foreach (var pair in pairs)
            {
                if (pair == null || !pair.IsActive || string.IsNullOrWhiteSpace(pair.SecurityName))
                {
                    continue;
                }

                index[pair.SecurityName.Trim()] = pair;
            }

            return index;
        }
    }

    /// <summary>
    /// Вход для ранжирования Max Warm Coins (чистая логика — unit-тесты без ConnectionManager).
    /// </summary>
    public sealed class WarmPairRankInput
    {
        public string Coin { get; set; } = string.Empty;
        public DateTime NextFundingTimeLong { get; set; }
        public DateTime NextFundingTimeShort { get; set; }
        public decimal FundingLong { get; set; }
        public decimal FundingShort { get; set; }
        public bool HasOpenLegs { get; set; }
        public bool IsAlreadyWarm { get; set; }
        public bool BothLegsReady { get; set; }
        public bool PreferPredictiveGate { get; set; }
        public decimal AbsSpreadVelocity { get; set; }
    }

    /// <summary>
    /// Результат SelectWarmPairs: выбранные монеты и монеты в imminent-окне, не попавшие в cap.
    /// </summary>
    public sealed class WarmPairSelectionResult
    {
        public IReadOnlyList<WarmPairRankInput> Selected { get; }
        public int CarriedOverCount { get; }
        public IReadOnlyList<string> ImminentExcludedCoins { get; }

        public WarmPairSelectionResult(
            IReadOnlyList<WarmPairRankInput> selected,
            int carriedOverCount,
            IReadOnlyList<string> imminentExcludedCoins)
        {
            Selected = selected ?? Array.Empty<WarmPairRankInput>();
            CarriedOverCount = carriedOverCount;
            ImminentExcludedCoins = imminentExcludedCoins ?? Array.Empty<string>();
        }
    }

    /// <summary>
    /// Лимит Max Warm Coins и ранжирование прогрева: imminent in-window → funding bucket → липкость → spread.
    /// </summary>
    public static class WarmPairSelectionLogic
    {
        public const int DefaultImminentBufferMinutes = 10;

        /// <summary>
        /// Приоритет прогрева: settlement в ближайшие openAt+buffer минут (напр. 5+10=15 при Open At=5).
        /// </summary>
        public static bool IsImminentEntryPriority(
            DateTime nowUtc,
            DateTime longFundingUtc,
            DateTime shortFundingUtc,
            int openAtMinutesBeforeFunding,
            int imminentBufferMinutes = DefaultImminentBufferMinutes)
        {
            if (openAtMinutesBeforeFunding <= 0)
            {
                return false;
            }

            double mins = FundingTimingLogic.MinutesToNearestFunding(nowUtc, longFundingUtc, shortFundingUtc);
            return mins > 0 && mins <= openAtMinutesBeforeFunding + imminentBufferMinutes;
        }

        /// <summary>
        /// Корзина окна ближайшего funding (шаг 5 мин). Неизвестное время → в конец.
        /// </summary>
        public static double FundingWindowBucket(
            DateTime nowUtc,
            DateTime longFundingUtc,
            DateTime shortFundingUtc)
        {
            double mins = FundingTimingLogic.MinutesToNearestFunding(nowUtc, longFundingUtc, shortFundingUtc);
            return mins < 0 ? double.MaxValue : Math.Ceiling(mins / 5.0);
        }

        public static IReadOnlyList<WarmPairRankInput> RankForWarmCap(
            IReadOnlyList<WarmPairRankInput> pairs,
            DateTime nowUtc,
            int openAtMinutesBeforeFunding,
            int imminentBufferMinutes = DefaultImminentBufferMinutes)
        {
            if (pairs == null || pairs.Count == 0)
            {
                return Array.Empty<WarmPairRankInput>();
            }

            return pairs
                .OrderByDescending(p => IsImminentEntryPriority(
                    nowUtc,
                    p.NextFundingTimeLong,
                    p.NextFundingTimeShort,
                    openAtMinutesBeforeFunding,
                    imminentBufferMinutes))
                .ThenByDescending(p => p.PreferPredictiveGate)
                .ThenByDescending(p => p.AbsSpreadVelocity)
                .ThenBy(p => FundingWindowBucket(nowUtc, p.NextFundingTimeLong, p.NextFundingTimeShort))
                .ThenByDescending(p => p.BothLegsReady)
                .ThenByDescending(p => p.IsAlreadyWarm)
                .ThenByDescending(p => Math.Abs(p.FundingShort - p.FundingLong))
                .ToList();
        }

        /// <summary>
        /// Топ-N уникальных монет для прогрева. Пары с открытыми ногами всегда в результате (вне cap).
        /// </summary>
        public static WarmPairSelectionResult Select(
            IReadOnlyList<WarmPairRankInput> pairs,
            int cap,
            DateTime nowUtc,
            int openAtMinutesBeforeFunding,
            int imminentBufferMinutes = DefaultImminentBufferMinutes)
        {
            if (pairs == null || pairs.Count == 0)
            {
                return new WarmPairSelectionResult(Array.Empty<WarmPairRankInput>(), 0, Array.Empty<string>());
            }

            if (cap <= 0)
            {
                return new WarmPairSelectionResult(pairs.ToList(), 0, Array.Empty<string>());
            }

            var withOpenLegs = pairs.Where(p => p.HasOpenLegs).ToList();
            var rest = pairs.Where(p => !p.HasOpenLegs).ToList();
            var imminent = rest
                .Where(p => IsImminentEntryPriority(
                    nowUtc,
                    p.NextFundingTimeLong,
                    p.NextFundingTimeShort,
                    openAtMinutesBeforeFunding,
                    imminentBufferMinutes))
                .ToList();
            var discretionary = rest
                .Where(p => !IsImminentEntryPriority(
                    nowUtc,
                    p.NextFundingTimeLong,
                    p.NextFundingTimeShort,
                    openAtMinutesBeforeFunding,
                    imminentBufferMinutes))
                .ToList();
            var ranked = RankForWarmCap(discretionary, nowUtc, openAtMinutesBeforeFunding, imminentBufferMinutes);

            var result = new List<WarmPairRankInput>(withOpenLegs);
            var selectedCoins = new HashSet<string>(
                withOpenLegs.Select(p => p.Coin),
                StringComparer.OrdinalIgnoreCase);

            int carriedOver = 0;

            foreach (var pair in imminent)
            {
                if (!selectedCoins.Add(pair.Coin))
                {
                    continue;
                }

                if (pair.IsAlreadyWarm)
                {
                    carriedOver++;
                }

                result.Add(pair);
            }

            foreach (var pair in ranked)
            {
                if (selectedCoins.Count >= cap)
                {
                    break;
                }

                if (!selectedCoins.Add(pair.Coin))
                {
                    continue;
                }

                if (pair.IsAlreadyWarm)
                {
                    carriedOver++;
                }

                result.Add(pair);
            }

            var imminentCoins = pairs
                .Where(p => IsImminentEntryPriority(
                    nowUtc,
                    p.NextFundingTimeLong,
                    p.NextFundingTimeShort,
                    openAtMinutesBeforeFunding,
                    imminentBufferMinutes))
                .Select(p => p.Coin)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var selectedCoinSet = result
                .Select(p => p.Coin)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var imminentExcluded = imminentCoins
                .Except(selectedCoinSet, StringComparer.OrdinalIgnoreCase)
                .OrderBy(c => c, StringComparer.OrdinalIgnoreCase)
                .ToList();

            return new WarmPairSelectionResult(result, carriedOver, imminentExcluded);
        }
    }

    /// <summary>
    /// Сборка warm-списка при cap: open/armed пары (включая recovery + CSV на одну монету) всегда в результате;
    /// discretionary — только из Select без дублей по монете.
    /// </summary>
    public static class CarryTradeWarmPairResolutionLogic
    {
        public static List<CarryTradePair> MergePreservedAndSelectedWarmPairs(
            IReadOnlyList<CarryTradePair> eligible,
            IReadOnlyList<WarmPairRankInput> selectedRanked)
        {
            var result = new List<CarryTradePair>();
            var inResult = new HashSet<CarryTradePair>();

            if (eligible != null)
            {
                foreach (CarryTradePair pair in eligible)
                {
                    if (pair == null ||
                        !OpenPositionConnectionPolicy.RequiresLegPreservationForConnection(pair) ||
                        !inResult.Add(pair))
                    {
                        continue;
                    }

                    result.Add(pair);
                }
            }

            if (selectedRanked == null)
            {
                return result;
            }

            foreach (WarmPairRankInput selected in selectedRanked)
            {
                if (selected == null || selected.HasOpenLegs || string.IsNullOrWhiteSpace(selected.Coin))
                {
                    continue;
                }

                CarryTradePair pair = FindDiscretionaryPair(eligible, selected.Coin);
                if (pair != null && inResult.Add(pair))
                {
                    result.Add(pair);
                }
            }

            return result;
        }

        public static int CountDistinctWarmCoins(IReadOnlyList<CarryTradePair> pairs)
        {
            if (pairs == null || pairs.Count == 0)
            {
                return 0;
            }

            var coins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (CarryTradePair pair in pairs)
            {
                if (pair != null && !string.IsNullOrWhiteSpace(pair.SecurityName))
                {
                    coins.Add(pair.SecurityName.Trim());
                }
            }

            return coins.Count;
        }

        private static CarryTradePair FindDiscretionaryPair(IReadOnlyList<CarryTradePair> eligible, string coin)
        {
            if (eligible == null || string.IsNullOrWhiteSpace(coin))
            {
                return null;
            }

            CarryTradePair best = null;
            foreach (CarryTradePair pair in eligible)
            {
                if (pair == null ||
                    !string.Equals(pair.SecurityName, coin, StringComparison.OrdinalIgnoreCase) ||
                    OpenPositionConnectionPolicy.RequiresLegPreservationForConnection(pair))
                {
                    continue;
                }

                if (best == null || PreferDiscretionaryPair(pair, best))
                {
                    best = pair;
                }
            }

            return best;
        }

        private static bool PreferDiscretionaryPair(CarryTradePair candidate, CarryTradePair current)
        {
            if (candidate.IsRecoveryOnly != current.IsRecoveryOnly)
            {
                return !candidate.IsRecoveryOnly;
            }

            return Math.Abs(candidate.FundingShort - candidate.FundingLong) >
                   Math.Abs(current.FundingShort - current.FundingLong);
        }
    }

    /// <summary>
    /// Watchdog зависшего цикла сканера (CoinGlass / REST funding) для FundingShortListSignalCarryTradeBot.
    /// Таймер — «время с последнего heartbeat», не wall-clock от старта CoinGlass.
    /// </summary>
    public static class ShortListScanWatchdogLogic
    {
        public static bool ShouldAbortHang(
            DateTime fetchStartedUtc,
            DateTime nowUtc,
            int hangTimeoutMinutes)
        {
            if (hangTimeoutMinutes <= 0 || fetchStartedUtc.Year <= 1970)
            {
                return false;
            }

            return (nowUtc - fetchStartedUtc).TotalMinutes >= hangTimeoutMinutes;
        }

        /// <summary>Сброс таймера hang (phase transition / REST progress heartbeat).</summary>
        public static void TouchHeartbeat(ref DateTime fetchStartedUtc, DateTime nowUtc)
        {
            if (nowUtc.Year > 1970)
            {
                fetchStartedUtc = nowUtc;
            }
        }

        public static string FormatAbortMessage(string phase, double elapsedMinutes, int timeoutMinutes) =>
            FormatAbortMessage(phase, elapsedMinutes, timeoutMinutes, done: 0, total: 0);

        public static string FormatAbortMessage(
            string phase,
            double elapsedMinutes,
            int timeoutMinutes,
            int done,
            int total)
        {
            string progress = total > 0
                ? $", прогресс {done}/{total} ({100.0 * done / total:F0}%)"
                : string.Empty;

            return $"⏱️ Scan hang watchdog: {phase} без прогресса {elapsedMinutes:F0} мин " +
                   $"(лимит {timeoutMinutes} мин){progress} — принудительный сброс после 📡 Запрос shortlist";
        }

        /// <summary>
        /// После hang abort: обычный catch-up уже не проходит (мало минут до funding),
        /// но до settlement ещё есть окно — запускаем emergency funding-only (без CoinGlass / без OI).
        /// </summary>
        public static bool ShouldScheduleEmergencyFundingOnly(
            double minutesToNearestFunding,
            int openAtMinutesBeforeFunding,
            int warmLeadMinutes,
            int maxMinutesBeforeFunding)
        {
            if (minutesToNearestFunding <= 0 || minutesToNearestFunding > maxMinutesBeforeFunding)
            {
                return false;
            }

            // Обычный catch-up ещё возможен — emergency не нужен.
            if (FundingTimingLogic.ShouldAllowCatchUpScan(
                    minutesToNearestFunding,
                    openAtMinutesBeforeFunding,
                    maxMinutesBeforeFunding,
                    warmLeadMinutes))
            {
                return false;
            }

            // Есть хотя бы 1 мин до funding — успеем funding-only CSV.
            return minutesToNearestFunding >= 1;
        }
    }

    public static class CarryTradePnlLogic
    {
        /// <summary>
        /// OsEngine-коннекторы пишут в Funding.CurrentValue долю rate×100 (0.05 = 0.05%).
        /// Scanner/CSV хранят сырую долю (0.0005). В кэше executor — сырая доля.
        /// </summary>
        public static decimal FromOsEngineValue(decimal osEngineValue) => osEngineValue / 100m;

        /// <summary>
        /// Short-нога учитывается в PnL только если settlement в пределах tolerance от long.
        /// Иначе модель: одна нога — funding, вторая — хедж без funding-выплаты.
        /// </summary>
        public static bool ShouldSubtractShortLegFunding(
            DateTime longFundingUtc,
            DateTime shortFundingUtc,
            int toleranceMinutes)
        {
            if (longFundingUtc.Year <= 1970 || shortFundingUtc.Year <= 1970)
            {
                return true;
            }

            double diffMinutes = Math.Abs((longFundingUtc.ToUniversalTime() - shortFundingUtc.ToUniversalTime()).TotalMinutes);
            return diffMinutes < toleranceMinutes;
        }

        /// <summary>
        /// Funding PnL в валюте котировки: long платит rate×notional, short получает rate×notional.
        /// <paramref name="fundingRateLong"/> и <paramref name="fundingRateShort"/> — доли (0.001 = 0.1%).
        /// </summary>
        public static decimal CalculateFundingProfit(
            decimal fundingRateLong,
            decimal fundingRateShort,
            decimal volume,
            decimal askLong,
            decimal bidShort,
            bool includeShortLegFunding)
        {
            decimal fundingProfit = -fundingRateLong * volume * askLong;
            if (includeShortLegFunding)
            {
                fundingProfit += fundingRateShort * volume * bidShort;
            }

            return fundingProfit;
        }

        /// <summary>
        /// PnL% после funding и round-trip комиссий; знак и масштаб как у FundingPnlCalculator.
        /// </summary>
        public static decimal CalculatePairPnlPercent(
            decimal fundingRateLong,
            decimal fundingRateShort,
            decimal volume,
            decimal askLong,
            decimal bidShort,
            decimal bidLong,
            decimal askShort,
            decimal commissionLongFraction,
            decimal commissionShortFraction,
            bool includeShortLegFunding)
        {
            decimal fundingProfit = CalculateFundingProfit(
                fundingRateLong,
                fundingRateShort,
                volume,
                askLong,
                bidShort,
                includeShortLegFunding);

            decimal totalCommissions =
                askLong * volume * commissionLongFraction +
                bidShort * volume * commissionShortFraction +
                bidLong * volume * commissionLongFraction +
                askShort * volume * commissionShortFraction;

            decimal totalTrade = (askLong + bidLong) * volume;
            if (totalTrade <= 0)
            {
                return 0m;
            }

            return (fundingProfit - totalCommissions) / totalTrade * 100m;
        }

        /// <summary>
        /// Разложение PnL% для отладочных логов (📐 PNL CHECK) и unit-тестов.
        /// </summary>
        public static CarryTradePnlBreakdown CalculatePnlBreakdown(
            decimal fundingRateLong,
            decimal fundingRateShort,
            decimal volume,
            decimal askLong,
            decimal bidShort,
            decimal bidLong,
            decimal askShort,
            decimal commissionLongFraction,
            decimal commissionShortFraction,
            bool includeShortLegFunding)
        {
            decimal fundingProfit = CalculateFundingProfit(
                fundingRateLong,
                fundingRateShort,
                volume,
                askLong,
                bidShort,
                includeShortLegFunding);

            decimal totalCommissions =
                askLong * volume * commissionLongFraction +
                bidShort * volume * commissionShortFraction +
                bidLong * volume * commissionLongFraction +
                askShort * volume * commissionShortFraction;

            decimal totalTrade = (askLong + bidLong) * volume;
            decimal pnlPercent = totalTrade <= 0m
                ? 0m
                : (fundingProfit - totalCommissions) / totalTrade * 100m;

            return new CarryTradePnlBreakdown(
                fundingProfit,
                totalCommissions,
                totalTrade,
                pnlPercent,
                includeShortLegFunding,
                fundingRateLong,
                fundingRateShort);
        }
    }

    /// <summary>
    /// Компоненты расчёта executor-PnL% перед входом.
    /// </summary>
    public readonly struct CarryTradePnlBreakdown
    {
        public decimal FundingProfit { get; }
        public decimal Commissions { get; }
        public decimal TotalTradeNotional { get; }
        public decimal PnlPercent { get; }
        public bool IncludeShortLegFunding { get; }
        public decimal FundingRateLong { get; }
        public decimal FundingRateShort { get; }

        public CarryTradePnlBreakdown(
            decimal fundingProfit,
            decimal commissions,
            decimal totalTradeNotional,
            decimal pnlPercent,
            bool includeShortLegFunding,
            decimal fundingRateLong,
            decimal fundingRateShort)
        {
            FundingProfit = fundingProfit;
            Commissions = commissions;
            TotalTradeNotional = totalTradeNotional;
            PnlPercent = pnlPercent;
            IncludeShortLegFunding = includeShortLegFunding;
            FundingRateLong = fundingRateLong;
            FundingRateShort = fundingRateShort;
        }

        /// <summary>
        /// csvSpreadFraction — разница ставок funding из CSV (доля, не %).
        /// </summary>
        public string FormatCheckLog(string coin, decimal csvSpreadFraction)
        {
            return
                $"📐 PNL CHECK {coin} csvSpread={csvSpreadFraction * 100m:F4}% execPnl={PnlPercent:F3}% " +
                $"fundingUSDT={FundingProfit:F4} commUSDT={Commissions:F4} notional={TotalTradeNotional:F2} " +
                $"includeShort={IncludeShortLegFunding} rateL={FundingRateLong:F4} rateS={FundingRateShort:F4}";
        }
    }

    /// <summary>
    /// Логика закрытия позиций для FundingSignalCarryTradePNLBot (v1.1+):
    /// двухфазный выход — после funding settlement проверяется PNL_funding; при PNL_funding &lt; 0
    /// включается armed-режим и позиция закрывается по PNL_trading &gt; 0 (или по таймауту armed).
    /// Чистая логика без UI/коннекторов — покрывается unit-тестами.
    /// </summary>
    public static class CarryTradeClosePnlLogic
    {
        /// <summary>
        /// PNL_trading в валюте котировки (USDT):
        ///   (ВыходЛонг − ВходЛонг)·qtyLong + (ВходШорт − ВыходШорт)·qtyShort − Комиссии4Сделки.
        /// Комиссии4Сделки = (ВходЛонг + ВыходЛонг)·qtyLong·feeLong + (ВыходШорт + ВходШорт)·qtyShort·feeShort.
        /// Комиссии задаются долей (0.001 = 0.1%).
        /// </summary>
        public static decimal CalculateTradePnl(
            decimal entryPriceLong,
            decimal exitPriceLong,
            decimal qtyLong,
            decimal commissionLongFraction,
            decimal entryPriceShort,
            decimal exitPriceShort,
            decimal qtyShort,
            decimal commissionShortFraction)
        {
            decimal pricePnl =
                (exitPriceLong - entryPriceLong) * qtyLong +
                (entryPriceShort - exitPriceShort) * qtyShort;

            decimal fees = CalculateRoundTripCommissions(
                entryPriceLong, exitPriceLong, qtyLong, commissionLongFraction,
                entryPriceShort, exitPriceShort, qtyShort, commissionShortFraction);

            return pricePnl - fees;
        }

        /// <summary>
        /// Комиссии за 4 сделки (открытие+закрытие обеих ног).
        /// </summary>
        public static decimal CalculateRoundTripCommissions(
            decimal entryPriceLong,
            decimal exitPriceLong,
            decimal qtyLong,
            decimal commissionLongFraction,
            decimal entryPriceShort,
            decimal exitPriceShort,
            decimal qtyShort,
            decimal commissionShortFraction)
        {
            return (entryPriceLong + exitPriceLong) * qtyLong * commissionLongFraction +
                   (exitPriceShort + entryPriceShort) * qtyShort * commissionShortFraction;
        }

        /// <summary>
        /// Решение о закрытии позиции (legacy v1.0 — от EntryTime):
        /// 1) если с момента открытия прошло ≥ maxHoldMinutes — закрыть безусловно;
        /// 2) иначе закрыть, только если pnl &gt; 0.
        /// v1.1+ PNL-бот использует ShouldCloseWhenArmed вместо этого метода.
        /// </summary>
        public static bool ShouldClose(
            DateTime entryTimeUtc,
            DateTime nowUtc,
            int maxHoldMinutes,
            decimal pnl,
            bool pnlIsKnown,
            out string reason)
        {
            reason = string.Empty;

            if (entryTimeUtc == DateTime.MinValue)
            {
                return false;
            }

            double heldMinutes = (nowUtc.ToUniversalTime() - entryTimeUtc.ToUniversalTime()).TotalMinutes;

            if (maxHoldMinutes > 0 && heldMinutes >= maxHoldMinutes)
            {
                reason = $"истекло {maxHoldMinutes} мин удержания (держим {heldMinutes:F0} мин) — закрытие без учёта PnL";
                return true;
            }

            if (pnlIsKnown && pnl > 0m)
            {
                reason = $"PNL_trading={pnl:F4} USDT > 0 (держим {heldMinutes:F0} мин)";
                return true;
            }

            return false;
        }

        /// <summary>
        /// Снимок «полученного фандинга» по ТЗ PNL-бота (обе ноги × (−1)):
        /// AskЛонг·qty·rateЛонг·(−1) + BidШорт·qty·rateШорт·(−1).
        /// Ставки — доли (0.0005 = 0.05%).
        /// </summary>
        public static decimal CalculateFundingSnapshot(
            decimal askLong,
            decimal qtyLong,
            decimal fundingRateLong,
            decimal bidShort,
            decimal qtyShort,
            decimal fundingRateShort)
        {
            return askLong * qtyLong * fundingRateLong * (-1m) +
                   bidShort * qtyShort * fundingRateShort * (-1m);
        }

        /// <summary>
        /// PNL_funding = ПолученныйФандинг − Комиссии4Сделки.
        /// Комиссии оцениваются по Ask лонг + Bid шорт (round-trip estimate).
        /// </summary>
        public static decimal CalculateFundingPnl(
            decimal entryPriceLong,
            decimal askLong,
            decimal qtyLong,
            decimal fundingRateLong,
            decimal commissionLongFraction,
            decimal entryPriceShort,
            decimal bidShort,
            decimal qtyShort,
            decimal fundingRateShort,
            decimal commissionShortFraction)
        {
            decimal received = CalculateFundingSnapshot(
                askLong, qtyLong, fundingRateLong,
                bidShort, qtyShort, fundingRateShort);

            decimal fees = CalculateRoundTripCommissions(
                entryPriceLong, askLong, qtyLong, commissionLongFraction,
                bidShort, entryPriceShort, qtyShort, commissionShortFraction);

            return received - fees;
        }

        /// <summary>true → включаем armed-режим (охота за PNL_trading &gt; 0).</summary>
        public static bool ShouldArmTradingExit(decimal fundingPnl) => fundingPnl < 0m;

        /// <summary>
        /// Settlement прошёл и ещё не обработан для funding-gate.
        /// </summary>
        public static bool IsSettlementReadyForFundingGate(
            DateTime nowUtc,
            DateTime targetFundingUtc,
            DateTime lastProcessedSettlementUtc)
        {
            if (targetFundingUtc.Year <= 1970)
            {
                return false;
            }

            DateTime target = targetFundingUtc.ToUniversalTime();
            if (nowUtc.ToUniversalTime() < target)
            {
                return false;
            }

            return lastProcessedSettlementUtc.ToUniversalTime() < target;
        }

        /// <summary>
        /// Settled rate по ноге стабильно не приходит (TradFi/односторонний перп): по истечении
        /// grace-периода от settlement переходим на fallback (missing leg = 0), чтобы funding-gate
        /// не залипал вечно и позиция обрабатывалась по доступной ноге.
        /// </summary>
        public static bool ShouldFallbackSettlementRates(
            DateTime nowUtc,
            DateTime settledUtc,
            int graceMinutes)
        {
            if (settledUtc.Year <= 1970 || graceMinutes <= 0)
            {
                return false;
            }

            return nowUtc.ToUniversalTime() >= settledUtc.ToUniversalTime().AddMinutes(graceMinutes);
        }

        /// <summary>
        /// Следующий funding после только что прошедшего settlement.
        /// </summary>
        public static DateTime GetNextFundingUtcAfterSettlement(
            DateTime settledFundingUtc,
            DateTime longFundingUtc,
            DateTime shortFundingUtc)
        {
            DateTime searchFrom = settledFundingUtc.ToUniversalTime().AddMinutes(1);
            return FundingTimingLogic.GetNearestFutureFundingUtc(
                searchFrom,
                longFundingUtc,
                shortFundingUtc);
        }

        /// <summary>
        /// Следующий TargetFundingUtc после hold: pair times, затем tab/cache times, затем hourly fallback.
        /// Закрывает race, когда settlement gate срабатывает до обновления NextFundingTime на паре.
        /// </summary>
        public static DateTime ResolveNextTargetFundingAfterHold(
            DateTime settledUtc,
            DateTime nextFundingLong,
            DateTime nextFundingShort,
            DateTime alternateLongUtc = default,
            DateTime alternateShortUtc = default)
        {
            DateTime settled = settledUtc.ToUniversalTime();
            DateTime next = GetNextFundingUtcAfterSettlement(settled, nextFundingLong, nextFundingShort);
            if (CarryTradeFundingTimeLogic.IsKnownFundingTime(next))
            {
                return next;
            }

            next = GetNextFundingUtcAfterSettlement(settled, alternateLongUtc, alternateShortUtc);
            if (CarryTradeFundingTimeLogic.IsKnownFundingTime(next))
            {
                return next;
            }

            DateTime bestLong = BestKnownFundingUtc(nextFundingLong, alternateLongUtc);
            DateTime bestShort = BestKnownFundingUtc(nextFundingShort, alternateShortUtc);
            next = FundingTimingLogic.GetNearestFutureFundingUtc(
                settled.AddMinutes(1),
                bestLong,
                bestShort);
            if (CarryTradeFundingTimeLogic.IsKnownFundingTime(next))
            {
                return next;
            }

            return settled.AddHours(1);
        }

        /// <summary>
        /// TargetFundingUtc залип после hold: settlement обработан, но target не сдвинут.
        /// </summary>
        public static bool ShouldResyncStuckTargetFundingUtc(
            DateTime nowUtc,
            DateTime targetFundingUtc,
            DateTime lastProcessedSettlementUtc,
            int staleMinutesAfterTarget = 5)
        {
            if (!CarryTradeFundingTimeLogic.IsKnownFundingTime(targetFundingUtc))
            {
                return false;
            }

            DateTime target = targetFundingUtc.ToUniversalTime();
            if (lastProcessedSettlementUtc.ToUniversalTime() < target)
            {
                return false;
            }

            if (staleMinutesAfterTarget <= 0)
            {
                return false;
            }

            return nowUtc.ToUniversalTime() >= target.AddMinutes(staleMinutesAfterTarget);
        }

        /// <summary>
        /// Восстанавливает залипший TargetFundingUtc из обновлённых funding times.
        /// </summary>
        public static DateTime ResolveStuckTargetFundingUtc(
            DateTime stuckTargetUtc,
            DateTime nextFundingLong,
            DateTime nextFundingShort,
            DateTime alternateLongUtc = default,
            DateTime alternateShortUtc = default)
        {
            return ResolveNextTargetFundingAfterHold(
                stuckTargetUtc,
                nextFundingLong,
                nextFundingShort,
                alternateLongUtc,
                alternateShortUtc);
        }

        private static DateTime BestKnownFundingUtc(DateTime primary, DateTime alternate)
        {
            DateTime primaryUtc = primary.ToUniversalTime();
            DateTime alternateUtc = alternate.ToUniversalTime();
            bool primaryKnown = CarryTradeFundingTimeLogic.IsKnownFundingTime(primaryUtc);
            bool alternateKnown = CarryTradeFundingTimeLogic.IsKnownFundingTime(alternateUtc);

            if (!primaryKnown)
            {
                return alternateKnown ? alternateUtc : DateTime.MinValue;
            }

            if (!alternateKnown)
            {
                return primaryUtc;
            }

            return primaryUtc >= alternateUtc ? primaryUtc : alternateUtc;
        }

        /// <summary>
        /// Дедлайн armed-выхода: текущая минута UTC-часа достигла exitBeforeMinuteOfHour (например 50 → :50).
        /// </summary>
        public static bool IsArmedExitDeadlineReached(DateTime nowUtc, int exitBeforeMinuteOfHour)
        {
            if (exitBeforeMinuteOfHour <= 0)
            {
                return false;
            }

            return nowUtc.ToUniversalTime().Minute >= exitBeforeMinuteOfHour;
        }

        /// <summary>
        /// Armed включился уже после дедлайна (например armed в :52 при exitBeforeMinuteOfHour=50).
        /// </summary>
        public static bool WasArmedAfterExitDeadline(DateTime armedAtUtc, int exitBeforeMinuteOfHour)
        {
            if (armedAtUtc == DateTime.MinValue || exitBeforeMinuteOfHour <= 0)
            {
                return false;
            }

            return armedAtUtc.ToUniversalTime().Minute >= exitBeforeMinuteOfHour;
        }

        /// <summary>
        /// Убыток от немедленного close по цене: −min(0, PNL_trading).
        /// </summary>
        public static decimal CloseLossFromTradingPnl(decimal tradingPnl) =>
            tradingPnl < 0m ? -tradingPnl : 0m;

        /// <summary>
        /// Убыток от ожидаемой выплаты funding на след. settlement: −min(0, expectedNet).
        /// </summary>
        public static decimal FundingLossFromExpectedNet(decimal expectedNextFundingNet) =>
            expectedNextFundingNet < 0m ? -expectedNextFundingNet : 0m;

        /// <summary>
        /// Переносим в новый час только если есть реальный funding-убыток и close дороже него.
        /// fundLoss=0 (следующий funding ≥0 / нулевые ставки) — не defer: иначе :50 крутится вечно.
        /// </summary>
        public static bool ShouldDeferArmedDeadlineForFunding(
            decimal closeLossUsdt,
            decimal nextFundingLossUsdt) =>
            nextFundingLossUsdt > 0m && closeLossUsdt > nextFundingLossUsdt;

        /// <summary>
        /// Следующий :N UTC (exitBeforeMinute) строго после now — точка, до которой deadline подавлен после defer.
        /// </summary>
        public static DateTime GetNextArmedDeadlineUtc(DateTime nowUtc, int exitBeforeMinuteOfHour)
        {
            if (exitBeforeMinuteOfHour <= 0 || exitBeforeMinuteOfHour > 59)
            {
                return DateTime.MinValue;
            }

            DateTime now = nowUtc.ToUniversalTime();
            var candidate = new DateTime(
                now.Year, now.Month, now.Day, now.Hour, exitBeforeMinuteOfHour, 0, DateTimeKind.Utc);
            if (now < candidate)
            {
                return candidate;
            }

            return candidate.AddHours(1);
        }

        public static bool IsArmedDeadlineSuppressed(DateTime nowUtc, DateTime deferUntilUtc) =>
            deferUntilUtc.Year > 1970
            && nowUtc.ToUniversalTime() < deferUntilUtc.ToUniversalTime();

        public static string FormatArmedDeadlineDeferReason(
            decimal closeLossUsdt,
            decimal fundingLossUsdt,
            DateTime deferUntilUtc) =>
            $"armed :deadline defer — closeLoss={closeLossUsdt:F4} > fundLoss={fundingLossUsdt:F4}; " +
            $"перенос hunting б/у до {deferUntilUtc:HH:mm} UTC";

        public static string FormatArmedDeadlineCloseReason(
            int exitBeforeMinuteOfHour,
            decimal closeLossUsdt,
            decimal fundingLossUsdt) =>
            $"достигнута :{exitBeforeMinuteOfHour:D2} UTC — closeLoss={closeLossUsdt:F4} ≤ fundLoss={fundingLossUsdt:F4} (лимит-close)";

        /// <summary>
        /// Начатый TryClosePair (ClosingSinceUtc) при живых ногах — продолжать close
        /// независимо от armed PNL_trading / :50. Иначе half-close + PnL≤0 → сирота до дедлайна.
        /// </summary>
        public static bool ShouldContinueIncompleteClose(
            DateTime closingSinceUtc,
            bool pairHasOpenLegs,
            out string reason)
        {
            reason = string.Empty;

            if (!pairHasOpenLegs || closingSinceUtc.Year <= 1970)
            {
                return false;
            }

            reason =
                $"close in progress — residual leg (since {closingSinceUtc.ToUniversalTime():HH:mm} UTC)";
            return true;
        }

        /// <summary>
        /// Закрытие в armed-режиме: PNL_trading &gt; 0 до дедлайна;
        /// на :N — сравнить убыток close vs убыток next funding (иначе close; если close&gt;fund — defer).
        /// </summary>
        public static bool ShouldCloseWhenArmed(
            DateTime armedAtUtc,
            DateTime nowUtc,
            int exitBeforeMinuteOfHour,
            decimal tradingPnl,
            bool tradingPnlKnown,
            out string reason) =>
            ShouldCloseWhenArmed(
                armedAtUtc,
                nowUtc,
                exitBeforeMinuteOfHour,
                tradingPnl,
                tradingPnlKnown,
                expectedNextFundingNet: 0m,
                nextFundingKnown: false,
                deadlineDeferUntilUtc: DateTime.MinValue,
                out reason,
                out _);

        public static bool ShouldCloseWhenArmed(
            DateTime armedAtUtc,
            DateTime nowUtc,
            int exitBeforeMinuteOfHour,
            decimal tradingPnl,
            bool tradingPnlKnown,
            decimal expectedNextFundingNet,
            bool nextFundingKnown,
            DateTime deadlineDeferUntilUtc,
            out string reason,
            out bool deferredDeadline) =>
            ShouldCloseWhenArmed(
                armedAtUtc,
                nowUtc,
                exitBeforeMinuteOfHour,
                tradingPnl,
                tradingPnlKnown,
                expectedNextFundingNet,
                nextFundingKnown,
                deadlineDeferUntilUtc,
                allowArmedProfitClose: true,
                out reason,
                out deferredDeadline);

        /// <summary>
        /// <paramref name="allowArmedProfitClose"/>=false — не закрывать по PNL_trading&gt;0
        /// (fallback short/long=entry/center: фейковый плюс при мёртвом стакане). Дедлайн :N жив.
        /// </summary>
        public static bool ShouldCloseWhenArmed(
            DateTime armedAtUtc,
            DateTime nowUtc,
            int exitBeforeMinuteOfHour,
            decimal tradingPnl,
            bool tradingPnlKnown,
            decimal expectedNextFundingNet,
            bool nextFundingKnown,
            DateTime deadlineDeferUntilUtc,
            bool allowArmedProfitClose,
            out string reason,
            out bool deferredDeadline)
        {
            reason = string.Empty;
            deferredDeadline = false;

            if (armedAtUtc == DateTime.MinValue)
            {
                return false;
            }

            DateTime armed = armedAtUtc.ToUniversalTime();
            DateTime now = nowUtc.ToUniversalTime();

            if (allowArmedProfitClose && tradingPnlKnown && tradingPnl > 0m)
            {
                reason =
                    $"PNL_trading={tradingPnl:F4} USDT > 0 (armed, до :{exitBeforeMinuteOfHour:D2} UTC)";
                return true;
            }

            bool rawDeadline = WasArmedAfterExitDeadline(armed, exitBeforeMinuteOfHour)
                || IsArmedExitDeadlineReached(now, exitBeforeMinuteOfHour);

            if (!rawDeadline || IsArmedDeadlineSuppressed(now, deadlineDeferUntilUtc))
            {
                return false;
            }

            if (!tradingPnlKnown || !nextFundingKnown)
            {
                reason =
                    $"достигнута :{exitBeforeMinuteOfHour:D2} UTC — закрытие (нет оценки close/funding)";
                return true;
            }

            decimal closeLoss = CloseLossFromTradingPnl(tradingPnl);
            decimal fundLoss = FundingLossFromExpectedNet(expectedNextFundingNet);

            if (ShouldDeferArmedDeadlineForFunding(closeLoss, fundLoss))
            {
                DateTime deferUntil = GetNextArmedDeadlineUtc(now, exitBeforeMinuteOfHour);
                deferredDeadline = true;
                reason = FormatArmedDeadlineDeferReason(closeLoss, fundLoss, deferUntil);
                return false;
            }

            reason = fundLoss <= 0m
                ? $"достигнута :{exitBeforeMinuteOfHour:D2} UTC — fundLoss=0, limit-close (closeLoss={closeLoss:F4})"
                : FormatArmedDeadlineCloseReason(exitBeforeMinuteOfHour, closeLoss, fundLoss);
            return true;
        }

        /// <summary>
        /// Armed без известного PNL_trading дольше timeoutMinutes — принудительное закрытие (до :50 UTC).
        /// </summary>
        public static bool ShouldForceCloseArmedPriceUnknown(
            DateTime priceUnknownSinceUtc,
            DateTime nowUtc,
            int timeoutMinutes,
            out string reason)
        {
            reason = string.Empty;

            if (!ShouldForceClosePriceUnknown(
                    priceUnknownSinceUtc,
                    nowUtc,
                    timeoutMinutes,
                    out double unknownMin))
            {
                return false;
            }

            reason = FormatArmedTimeoutForceCloseReason(unknownMin);
            return true;
        }

        /// <summary>
        /// HOLD/open: стакан мёртв дольше timeoutMinutes — force close
        /// (иначе при PNL_funding≥0 пара висит сутками, как TLM 25–28.07).
        /// timeoutMinutes ≤ 0 → выкл.
        /// </summary>
        public static bool ShouldForceCloseHoldPriceUnknown(
            DateTime priceUnknownSinceUtc,
            DateTime nowUtc,
            int timeoutMinutes,
            out string reason)
        {
            reason = string.Empty;

            if (!ShouldForceClosePriceUnknown(
                    priceUnknownSinceUtc,
                    nowUtc,
                    timeoutMinutes,
                    out double unknownMin))
            {
                return false;
            }

            reason = FormatHoldDeadBookForceCloseReason(unknownMin);
            return true;
        }

        /// <summary>
        /// Max Hold с EntryTime: hours ≤ 0 → выкл. Закрытие без учёта PNL_funding/armed.
        /// </summary>
        public static bool ShouldForceCloseMaxHoldHours(
            DateTime entryTimeUtc,
            DateTime nowUtc,
            int maxHoldHours,
            out string reason)
        {
            reason = string.Empty;

            if (maxHoldHours <= 0 || entryTimeUtc.Year <= 1970)
            {
                return false;
            }

            double heldHours =
                (nowUtc.ToUniversalTime() - entryTimeUtc.ToUniversalTime()).TotalHours;
            if (heldHours < maxHoldHours)
            {
                return false;
            }

            reason = FormatMaxHoldForceCloseReason(heldHours, maxHoldHours);
            return true;
        }

        public static bool ShouldForceClosePriceUnknown(
            DateTime priceUnknownSinceUtc,
            DateTime nowUtc,
            int timeoutMinutes,
            out double unknownMinutes)
        {
            unknownMinutes = 0;

            if (priceUnknownSinceUtc.Year <= 1970 || timeoutMinutes <= 0)
            {
                return false;
            }

            unknownMinutes =
                (nowUtc.ToUniversalTime() - priceUnknownSinceUtc.ToUniversalTime()).TotalMinutes;
            return unknownMinutes > timeoutMinutes;
        }

        public static string FormatArmedTimeoutForceCloseReason(double unknownMinutes) =>
            $"armed timeout — force close (PNL_trading неизвестен {unknownMinutes:F0} мин)";

        public static string FormatHoldDeadBookForceCloseReason(double unknownMinutes) =>
            $"dead book — force close (стакан пуст {unknownMinutes:F0} мин в HOLD/open)";

        public static string FormatMaxHoldForceCloseReason(double heldHours, int maxHoldHours) =>
            $"Max Hold — force close (держим {heldHours:F1}h ≥ {maxHoldHours}h)";
        /// <summary>
        /// Цены выхода для PNL_trading: long по bid; short по ask, при ask=0 — fallback на bid
        /// (консервативная оценка, чтобы armed не зависал без PNL при пустом ask).
        /// </summary>
        public static bool TryResolveExitPrices(
            decimal bidLong,
            decimal askShort,
            decimal bidShort,
            out decimal exitLong,
            out decimal exitShort,
            out bool usedShortAskFallback) =>
            TryResolveExitPrices(
                bidLong,
                askShort,
                bidShort,
                centerLong: 0m,
                centerShort: 0m,
                entryLong: 0m,
                entryShort: 0m,
                out exitLong,
                out exitShort,
                out usedShortAskFallback,
                out _);

        /// <summary>
        /// Как базовая ResolveExitPrices, плюс fallback mid стакана → цена входа (пустой Bybit/оффлайн стакан).
        /// </summary>
        public static bool TryResolveExitPrices(
            decimal bidLong,
            decimal askShort,
            decimal bidShort,
            decimal centerLong,
            decimal centerShort,
            decimal entryLong,
            decimal entryShort,
            out decimal exitLong,
            out decimal exitShort,
            out bool usedShortAskFallback,
            out string fallbackKind)
        {
            usedShortAskFallback = false;
            fallbackKind = string.Empty;

            exitLong = FirstPositive(bidLong, centerLong, entryLong);
            if (exitLong <= 0m)
            {
                exitShort = 0m;
                return false;
            }

            if (bidLong <= 0m)
            {
                fallbackKind = centerLong > 0m ? "long=center" : "long=entry";
            }

            if (askShort > 0m)
            {
                exitShort = askShort;
                return true;
            }

            if (bidShort > 0m)
            {
                exitShort = bidShort;
                usedShortAskFallback = true;
                fallbackKind = string.IsNullOrEmpty(fallbackKind)
                    ? "short=bid"
                    : fallbackKind + ",short=bid";
                return true;
            }

            exitShort = FirstPositive(centerShort, entryShort);
            if (exitShort <= 0m)
            {
                return false;
            }

            usedShortAskFallback = true;
            string shortKind = centerShort > 0m ? "short=center" : "short=entry";
            fallbackKind = string.IsNullOrEmpty(fallbackKind)
                ? shortKind
                : fallbackKind + "," + shortKind;
            return true;
        }

        /// <summary>
        /// Fallback на цену входа / mid стакана — нельзя считать PNL_trading&gt;0 основанием close.
        /// short=bid при живом bid допустим (реальная котировка).
        /// </summary>
        public static bool IsEntryOrCenterFallback(string fallbackKind)
        {
            if (string.IsNullOrEmpty(fallbackKind))
            {
                return false;
            }

            return fallbackKind.IndexOf("entry", StringComparison.OrdinalIgnoreCase) >= 0
                || fallbackKind.IndexOf("center", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static decimal FirstPositive(params decimal[] values)
        {
            if (values == null)
            {
                return 0m;
            }

            for (int i = 0; i < values.Length; i++)
            {
                if (values[i] > 0m)
                {
                    return values[i];
                }
            }

            return 0m;
        }

        /// <summary>
        /// Цены для оценки следующего funding: ask long / bid short с mid→entry fallback.
        /// </summary>
        public static bool TryResolveFundingMarkPrices(
            decimal askLong,
            decimal bidShort,
            decimal centerLong,
            decimal centerShort,
            decimal entryLong,
            decimal entryShort,
            out decimal markLong,
            out decimal markShort,
            out string fallbackKind)
        {
            fallbackKind = string.Empty;
            markLong = FirstPositive(askLong, centerLong, entryLong);
            markShort = FirstPositive(bidShort, centerShort, entryShort);
            if (markLong <= 0m || markShort <= 0m)
            {
                return false;
            }

            if (askLong <= 0m)
            {
                fallbackKind = centerLong > 0m ? "long=center" : "long=entry";
            }

            if (bidShort <= 0m)
            {
                string shortKind = centerShort > 0m ? "short=center" : "short=entry";
                fallbackKind = string.IsNullOrEmpty(fallbackKind)
                    ? shortKind
                    : fallbackKind + "," + shortKind;
            }

            return true;
        }

        public static bool ShouldLogArmedStuck(
            DateTime priceUnknownSinceUtc,
            DateTime nowUtc,
            int stuckAfterMinutes,
            DateTime lastLoggedUtc,
            int logThrottleMinutes = 5)
        {
            if (priceUnknownSinceUtc.Year <= 1970 || stuckAfterMinutes <= 0)
            {
                return false;
            }

            double unknownMin = (nowUtc - priceUnknownSinceUtc).TotalMinutes;
            if (unknownMin < stuckAfterMinutes)
            {
                return false;
            }

            if (lastLoggedUtc.Year > 1970 &&
                (nowUtc - lastLoggedUtc).TotalMinutes < logThrottleMinutes)
            {
                return false;
            }

            return true;
        }
    }

    /// <summary>
    /// Защита от скрещённого/устаревшего стакана (bid выше ask на одной бирже —
    /// невозможно на живом рынке) при расчёте price-PnL снапшота.
    /// </summary>
    public static class CarryTradeBookSanity
    {
        public static bool IsBookCrossed(decimal ask, decimal bid)
        {
            return ask > 0m && bid > 0m && bid > ask;
        }

        /// <summary>
        /// Price-PnL ноги = (bid − ask) · vol. На нормальном стакане это всегда стоимость
        /// (bid &lt; ask → минус). При скрещённом стакане сырая формула даёт фантомную прибыль —
        /// клэмпим её к стоимости спреда (никогда не плюс).
        /// </summary>
        public static decimal SafeLegPricePnl(decimal ask, decimal bid, decimal volume)
        {
            decimal raw = (bid - ask) * volume;
            return IsBookCrossed(ask, bid) ? -Math.Abs(raw) : raw;
        }
    }

    public sealed class CarryTradeOpenSnapshotLeg
    {
        public decimal FundingRateFraction { get; set; }
        public decimal FundingUsdt { get; set; }
        public decimal Ask { get; set; }
        public decimal Bid { get; set; }
        public decimal PricePnlUsdt { get; set; }
        public decimal CommissionOpenUsdt { get; set; }
        public decimal CommissionCloseUsdt { get; set; }
        public decimal TradePnlUsdt { get; set; }
        public bool BookCrossed { get; set; }

        /// <summary>Глубина стакана в USDT в пределах slip-limit при открытии (0 = не измеряли / нет стакана).</summary>
        public decimal BookDepthUsdt { get; set; }
    }

    public sealed class CarryTradeOpenSnapshot
    {
        public string SymbolDisplay { get; set; } = string.Empty;
        public string PriorityText { get; set; } = string.Empty;
        public decimal Volume { get; set; }
        public string LongExchange { get; set; } = string.Empty;
        public string ShortExchange { get; set; } = string.Empty;
        public CarryTradeOpenSnapshotLeg LongLeg { get; set; } = new CarryTradeOpenSnapshotLeg();
        public CarryTradeOpenSnapshotLeg ShortLeg { get; set; } = new CarryTradeOpenSnapshotLeg();
        public decimal TotalPnlUsdt { get; set; }
        public decimal RoiPercent { get; set; }
        public decimal ExecutorPnlPercent { get; set; }
        public bool IncludeShortLegFunding { get; set; }
        public bool HasCrossedBook { get; set; }
        public bool PriceDataReliable => !HasCrossedBook;
        public DateTime OpenTimeUtc { get; set; }
        public DateTime? NextFundingUtc { get; set; }

        /// <summary>True, если при открытии измерили глубину стакана @slip.</summary>
        public bool HasBookDepth { get; set; }

        /// <summary>Slippage % использованный для окна глубины.</summary>
        public decimal BookDepthSlippagePct { get; set; }

        /// <summary>Notional ордера long+short (USDT) при открытии.</summary>
        public decimal OrderNotionalUsdt { get; set; }

        /// <summary>Заполнено в post-settlement отчёте (PNL-бот).</summary>
        public DateTime? SettlementUtc { get; set; }

        /// <summary>Текущий settlement — модельная оценка funding cash-flow (USDT).</summary>
        public decimal CurrentSettlementFundingLongUsdt { get; set; }
        public decimal CurrentSettlementFundingShortUsdt { get; set; }
        public decimal CurrentSettlementFundingNetUsdt { get; set; }

        /// <summary>Накопленный funding с момента открытия позиции (USDT).</summary>
        public decimal AccumulatedFundingLongUsdt { get; set; }
        public decimal AccumulatedFundingShortUsdt { get; set; }
        public decimal AccumulatedFundingNetUsdt { get; set; }
        public int FundingSettlementCount { get; set; }
    }

    /// <summary>Сводный post-settlement отчёт по всем открытым позициям за один settlement.</summary>
    public sealed class CarryTradeSettlementSummary
    {
        public DateTime SettlementUtc { get; set; }
        public DateTime? NextFundingUtc { get; set; }
        public int PositionCount { get; set; }
        public decimal CurrentSettlementFundingLongUsdt { get; set; }
        public decimal CurrentSettlementFundingShortUsdt { get; set; }
        public decimal CurrentSettlementFundingNetUsdt { get; set; }
        public decimal AccumulatedFundingLongUsdt { get; set; }
        public decimal AccumulatedFundingShortUsdt { get; set; }
        public decimal AccumulatedFundingNetUsdt { get; set; }
        public int SettlementEventCount { get; set; }
        public decimal TotalPnlUsdt { get; set; }
        public decimal RoiPercent { get; set; }
        public decimal ExecutorPnlPercent { get; set; }
        public bool HasCrossedBook { get; set; }
    }

    public static class CarryTradeSettlementSummaryBuilder
    {
        public static CarryTradeSettlementSummary Build(IReadOnlyList<CarryTradeOpenSnapshot> snapshots)
        {
            if (snapshots == null || snapshots.Count == 0)
            {
                throw new ArgumentException("Нет snapshot для сводного settlement-отчёта", nameof(snapshots));
            }

            var settlementUtc = CarryTradeSnapshotTime.NormalizeUtc(snapshots[0].SettlementUtc ?? DateTime.MinValue);
            DateTime? nearestFunding = null;
            decimal totalCapital = 0m;
            decimal weightedExecutorPnl = 0m;
            bool hasCrossedBook = false;

            var summary = new CarryTradeSettlementSummary
            {
                SettlementUtc = settlementUtc,
                PositionCount = snapshots.Count
            };

            foreach (var snapshot in snapshots)
            {
                summary.CurrentSettlementFundingLongUsdt += snapshot.CurrentSettlementFundingLongUsdt;
                summary.CurrentSettlementFundingShortUsdt += snapshot.CurrentSettlementFundingShortUsdt;
                summary.CurrentSettlementFundingNetUsdt += snapshot.CurrentSettlementFundingNetUsdt;
                summary.AccumulatedFundingLongUsdt += snapshot.AccumulatedFundingLongUsdt;
                summary.AccumulatedFundingShortUsdt += snapshot.AccumulatedFundingShortUsdt;
                summary.AccumulatedFundingNetUsdt += snapshot.AccumulatedFundingNetUsdt;
                summary.SettlementEventCount += snapshot.FundingSettlementCount;
                summary.TotalPnlUsdt += snapshot.TotalPnlUsdt;
                hasCrossedBook |= snapshot.HasCrossedBook;

                decimal capital = SnapshotCapital(snapshot);
                if (capital > 0m)
                {
                    totalCapital += capital;
                    weightedExecutorPnl += snapshot.ExecutorPnlPercent * capital;
                }

                if (snapshot.NextFundingUtc.HasValue &&
                    CarryTradeFundingTimeLogic.IsKnownFundingTime(snapshot.NextFundingUtc.Value))
                {
                    DateTime next = CarryTradeSnapshotTime.NormalizeUtc(snapshot.NextFundingUtc.Value);
                    if (!nearestFunding.HasValue || next < nearestFunding.Value)
                    {
                        nearestFunding = next;
                    }
                }
            }

            summary.NextFundingUtc = nearestFunding;
            summary.HasCrossedBook = hasCrossedBook;
            summary.RoiPercent = totalCapital > 0m ? summary.TotalPnlUsdt / totalCapital * 100m : 0m;
            summary.ExecutorPnlPercent = totalCapital > 0m ? weightedExecutorPnl / totalCapital : 0m;
            return summary;
        }

        private static decimal SnapshotCapital(CarryTradeOpenSnapshot snapshot)
        {
            if (snapshot == null)
            {
                return 0m;
            }

            return snapshot.LongLeg.Ask * snapshot.Volume + snapshot.ShortLeg.Bid * snapshot.Volume;
        }
    }

    /// <summary>
    /// Модельный cash-flow funding на один settlement (та же формула, что settlement snapshot / PNL_funding).
    /// </summary>
    public readonly struct CarryTradeFundingSettlementAmounts
    {
        public CarryTradeFundingSettlementAmounts(
            decimal longUsdt,
            decimal shortUsdt,
            bool includeShortLegFunding)
        {
            LongUsdt = longUsdt;
            ShortUsdt = shortUsdt;
            IncludeShortLegFunding = includeShortLegFunding;
            NetUsdt = longUsdt + shortUsdt;
        }

        public decimal LongUsdt { get; }
        public decimal ShortUsdt { get; }
        public decimal NetUsdt { get; }
        public bool IncludeShortLegFunding { get; }
    }

    public static class CarryTradeFundingAccumulatorLogic
    {
        public static CarryTradeFundingSettlementAmounts ComputeSettlementAmounts(
            decimal volume,
            decimal fundingRateLong,
            decimal fundingRateShort,
            decimal askLong,
            decimal bidShort,
            bool includeShortLegFunding)
        {
            decimal longUsdt = -fundingRateLong * volume * askLong;
            decimal shortUsdt = includeShortLegFunding
                ? fundingRateShort * volume * bidShort
                : 0m;
            return new CarryTradeFundingSettlementAmounts(longUsdt, shortUsdt, includeShortLegFunding);
        }

        public static void ApplySettlementToPair(CarryTradePair pair, CarryTradeFundingSettlementAmounts amounts)
        {
            if (pair == null)
            {
                return;
            }

            pair.LastSettlementFundingLongUsdt = amounts.LongUsdt;
            pair.LastSettlementFundingShortUsdt = amounts.ShortUsdt;
            pair.LastSettlementFundingNetUsdt = amounts.NetUsdt;
            pair.AccumulatedFundingLongUsdt += amounts.LongUsdt;
            pair.AccumulatedFundingShortUsdt += amounts.ShortUsdt;
            pair.AccumulatedFundingNetUsdt += amounts.NetUsdt;
            pair.FundingSettlementCount++;
        }

        public static void CopyFundingTotalsToSnapshot(CarryTradeOpenSnapshot snapshot, CarryTradePair pair)
        {
            if (snapshot == null || pair == null)
            {
                return;
            }

            snapshot.CurrentSettlementFundingLongUsdt = pair.LastSettlementFundingLongUsdt;
            snapshot.CurrentSettlementFundingShortUsdt = pair.LastSettlementFundingShortUsdt;
            snapshot.CurrentSettlementFundingNetUsdt = pair.LastSettlementFundingNetUsdt;
            snapshot.AccumulatedFundingLongUsdt = pair.AccumulatedFundingLongUsdt;
            snapshot.AccumulatedFundingShortUsdt = pair.AccumulatedFundingShortUsdt;
            snapshot.AccumulatedFundingNetUsdt = pair.AccumulatedFundingNetUsdt;
            snapshot.FundingSettlementCount = pair.FundingSettlementCount;
        }

        public static void ResetPairFundingTotals(CarryTradePair pair)
        {
            if (pair == null)
            {
                return;
            }

            pair.LastSettlementFundingLongUsdt = 0m;
            pair.LastSettlementFundingShortUsdt = 0m;
            pair.LastSettlementFundingNetUsdt = 0m;
            pair.AccumulatedFundingLongUsdt = 0m;
            pair.AccumulatedFundingShortUsdt = 0m;
            pair.AccumulatedFundingNetUsdt = 0m;
            pair.FundingSettlementCount = 0;
        }
    }

    /// <summary>
    /// CSV-ledger funding settlement per open position (key = UniqueComment). Переживает рестарт OsEngine.
    /// </summary>
    public static class CarryTradeFundingLedgerStore
    {
        public const string DefaultDirectory = @"Engine\Log\FundingLedger";
        private const string Header =
            "settlement_utc,rate_long,rate_short,funding_long_usdt,funding_short_usdt,funding_net_usdt," +
            "accumulated_long_usdt,accumulated_short_usdt,accumulated_net_usdt";

        private static readonly object FileSync = new object();

        public static string BuildLedgerFilePath(string ledgerDirectory, string uniqueComment)
        {
            string fileName = SanitizeFileName(uniqueComment);
            if (string.IsNullOrEmpty(fileName))
            {
                return string.Empty;
            }

            return Path.Combine(ledgerDirectory ?? DefaultDirectory, fileName + ".csv");
        }

        public static bool TryRestorePair(CarryTradePair pair, string ledgerDirectory)
        {
            if (pair == null || string.IsNullOrWhiteSpace(pair.UniqueComment))
            {
                return false;
            }

            string path = BuildLedgerFilePath(ledgerDirectory, pair.UniqueComment);
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                return false;
            }

            lock (FileSync)
            {
                if (!TryReadLastRow(path, out CarryTradeFundingLedgerRow last))
                {
                    return false;
                }

                pair.LastSettlementFundingLongUsdt = last.FundingLongUsdt;
                pair.LastSettlementFundingShortUsdt = last.FundingShortUsdt;
                pair.LastSettlementFundingNetUsdt = last.FundingNetUsdt;
                pair.AccumulatedFundingLongUsdt = last.AccumulatedLongUsdt;
                pair.AccumulatedFundingShortUsdt = last.AccumulatedShortUsdt;
                pair.AccumulatedFundingNetUsdt = last.AccumulatedNetUsdt;
                pair.FundingSettlementCount = CountDataRows(path);
                if (last.SettlementUtc.Year > 1970)
                {
                    pair.LastProcessedSettlementUtc = last.SettlementUtc;
                }

                return true;
            }
        }

        public static bool TryAppendSettlement(
            CarryTradePair pair,
            DateTime settlementUtc,
            decimal rateLong,
            decimal rateShort,
            CarryTradeFundingSettlementAmounts amounts,
            string ledgerDirectory)
        {
            if (pair == null || string.IsNullOrWhiteSpace(pair.UniqueComment))
            {
                return false;
            }

            DateTime settled = settlementUtc.ToUniversalTime();
            if (pair.LastProcessedSettlementUtc.ToUniversalTime() >= settled)
            {
                return false;
            }

            string path = BuildLedgerFilePath(ledgerDirectory, pair.UniqueComment);
            if (string.IsNullOrEmpty(path))
            {
                return false;
            }

            string directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            lock (FileSync)
            {
                if (File.Exists(path) &&
                    TryReadLastRow(path, out CarryTradeFundingLedgerRow existing) &&
                    existing.SettlementUtc.ToUniversalTime() >= settled)
                {
                    return false;
                }

                CarryTradeFundingAccumulatorLogic.ApplySettlementToPair(pair, amounts);

                var row = new CarryTradeFundingLedgerRow
                {
                    SettlementUtc = settled,
                    RateLong = rateLong,
                    RateShort = rateShort,
                    FundingLongUsdt = amounts.LongUsdt,
                    FundingShortUsdt = amounts.ShortUsdt,
                    FundingNetUsdt = amounts.NetUsdt,
                    AccumulatedLongUsdt = pair.AccumulatedFundingLongUsdt,
                    AccumulatedShortUsdt = pair.AccumulatedFundingShortUsdt,
                    AccumulatedNetUsdt = pair.AccumulatedFundingNetUsdt
                };

                if (!File.Exists(path))
                {
                    File.WriteAllText(path, Header + Environment.NewLine, Encoding.UTF8);
                }

                File.AppendAllText(path, FormatRow(row) + Environment.NewLine, Encoding.UTF8);
            }

            return true;
        }

        public static void TryDelete(string uniqueComment, string ledgerDirectory)
        {
            string path = BuildLedgerFilePath(ledgerDirectory, uniqueComment);
            if (string.IsNullOrEmpty(path))
            {
                return;
            }

            lock (FileSync)
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
        }

        private static string SanitizeFileName(string uniqueComment)
        {
            if (string.IsNullOrWhiteSpace(uniqueComment))
            {
                return string.Empty;
            }

            char[] invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(uniqueComment.Trim().Length);
            foreach (char ch in uniqueComment.Trim())
            {
                sb.Append(invalid.Contains(ch) ? '_' : ch);
            }

            string name = sb.ToString();
            return string.IsNullOrWhiteSpace(name) ? string.Empty : name;
        }

        private static int CountDataRows(string path)
        {
            string[] lines = File.ReadAllLines(path);
            int count = 0;
            for (int i = 0; i < lines.Length; i++)
            {
                if (string.IsNullOrWhiteSpace(lines[i]) || lines[i].StartsWith("settlement_utc", StringComparison.Ordinal))
                {
                    continue;
                }

                count++;
            }

            return count;
        }

        private static bool TryReadLastRow(string path, out CarryTradeFundingLedgerRow row)
        {
            row = default;
            if (!File.Exists(path))
            {
                return false;
            }

            string[] lines = File.ReadAllLines(path);
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                if (string.IsNullOrWhiteSpace(lines[i]) || lines[i].StartsWith("settlement_utc", StringComparison.Ordinal))
                {
                    continue;
                }

                return TryParseRow(lines[i], out row);
            }

            return false;
        }

        private static bool TryParseRow(string line, out CarryTradeFundingLedgerRow row)
        {
            row = default;
            if (string.IsNullOrWhiteSpace(line))
            {
                return false;
            }

            string[] parts = line.Split(',');
            if (parts.Length < 9)
            {
                return false;
            }

            if (!DateTime.TryParse(parts[0], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime settlementUtc))
            {
                return false;
            }

            row = new CarryTradeFundingLedgerRow
            {
                SettlementUtc = settlementUtc.ToUniversalTime(),
                RateLong = ParseDecimal(parts[1]),
                RateShort = ParseDecimal(parts[2]),
                FundingLongUsdt = ParseDecimal(parts[3]),
                FundingShortUsdt = ParseDecimal(parts[4]),
                FundingNetUsdt = ParseDecimal(parts[5]),
                AccumulatedLongUsdt = ParseDecimal(parts[6]),
                AccumulatedShortUsdt = ParseDecimal(parts[7]),
                AccumulatedNetUsdt = ParseDecimal(parts[8])
            };
            return true;
        }

        private static string FormatRow(CarryTradeFundingLedgerRow row)
        {
            return string.Join(",",
                row.SettlementUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                row.RateLong.ToString(CultureInfo.InvariantCulture),
                row.RateShort.ToString(CultureInfo.InvariantCulture),
                row.FundingLongUsdt.ToString(CultureInfo.InvariantCulture),
                row.FundingShortUsdt.ToString(CultureInfo.InvariantCulture),
                row.FundingNetUsdt.ToString(CultureInfo.InvariantCulture),
                row.AccumulatedLongUsdt.ToString(CultureInfo.InvariantCulture),
                row.AccumulatedShortUsdt.ToString(CultureInfo.InvariantCulture),
                row.AccumulatedNetUsdt.ToString(CultureInfo.InvariantCulture));
        }

        private static decimal ParseDecimal(string value) =>
            decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal result)
                ? result
                : 0m;

        private struct CarryTradeFundingLedgerRow
        {
            public DateTime SettlementUtc;
            public decimal RateLong;
            public decimal RateShort;
            public decimal FundingLongUsdt;
            public decimal FundingShortUsdt;
            public decimal FundingNetUsdt;
            public decimal AccumulatedLongUsdt;
            public decimal AccumulatedShortUsdt;
            public decimal AccumulatedNetUsdt;
        }
    }

    /// <summary>
    /// Архив закрытых carry-сделок PNL-бота (append-only CSV). Ledger при close переносится в LedgerArchive.
    /// </summary>
    public static class CarryTradeTradeHistoryStore
    {
        public const string DefaultDirectory = @"Engine\Log\TradeHistory";
        public const string LedgerArchiveDirectory = @"Engine\Log\TradeHistory\LedgerArchive";
        /// <summary>
        /// Append-only зеркало закрытых сделок для PnL-аналитики.
        /// Не зависит от numbered DealController и переживает screener Clear→Delete.
        /// </summary>
        public const string AnalysisDirectory = @"Engine\Log\TradeHistory\Analysis";
        public const string DurableCsvFileName = "carry_trades_durable.csv";
        public const string CsvFileName = "carry_trades.csv";
        public const string BasisCsvFileName = "basis_trades.csv";

        private const string Header =
            "unique_comment,coin,long_exchange,short_exchange,open_time_utc,close_time_utc,hold_minutes,volume," +
            "entry_pnl_pct,spread_fund,price_spread_pct,priority_score,priority_tier,has_book_liquidity," +
            "entry_price_long,entry_price_short,exit_price_long,exit_price_short," +
            "pnl_trading_usdt,pnl_funding_usdt,pnl_total_usdt,roi_pct," +
            "funding_settlement_count,trading_exit_armed,exit_kind,exit_reason_detail,is_paper," +
            "time_armed_utc,ls_accounts_short,is_tradfi,is_best_pnl_entry,price_spread_close_pct";

        private const int MinColumnCount = 27;

        private static readonly object FileSync = new object();

        public static string BuildCsvPath(string directory = null) =>
            Path.Combine(directory ?? DefaultDirectory, CsvFileName);

        public static string BuildCsvPath(string directory, string fileName) =>
            Path.Combine(
                directory ?? DefaultDirectory,
                string.IsNullOrWhiteSpace(fileName) ? CsvFileName : fileName);

        public static bool TryAppend(CarryTradeTradeHistoryRow row, string directory = null) =>
            TryAppend(row, directory, CsvFileName);

        public static bool TryAppend(
            CarryTradeTradeHistoryRow row,
            string directory,
            string fileName)
        {
            if (row == null || string.IsNullOrWhiteSpace(row.UniqueComment))
            {
                return false;
            }

            string path = BuildCsvPath(directory, fileName);
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            lock (FileSync)
            {
                EnsureHeader(path);

                if (ContainsComment(path, row.UniqueComment))
                {
                    // Primary уже есть — всё равно добить durable-зеркало (если его ещё нет).
                    TryAppendDurableMirror(row, fileName, directory);
                    return false;
                }

                File.AppendAllText(path, FormatRow(row) + Environment.NewLine, Encoding.UTF8);
                TryAppendDurableMirror(row, fileName, directory);
            }

            return true;
        }

        /// <summary>
        /// Дублирует строку в Analysis/carry_trades_durable.csv (или basis_*),
        /// чтобы история закрытий не зависела от UI-журнала вкладок.
        /// </summary>
        private static void TryAppendDurableMirror(
            CarryTradeTradeHistoryRow row,
            string primaryFileName,
            string primaryDirectory)
        {
            try
            {
                string durableName = ResolveDurableFileName(primaryFileName);
                string analysisDir = ResolveAnalysisDirectory(primaryDirectory);
                string durablePath = Path.Combine(analysisDir, durableName);
                Directory.CreateDirectory(analysisDir);
                EnsureHeader(durablePath);
                if (ContainsComment(durablePath, row.UniqueComment))
                {
                    return;
                }

                File.AppendAllText(durablePath, FormatRow(row) + Environment.NewLine, Encoding.UTF8);
            }
            catch
            {
                // secondary analytics path — не ломаем close
            }
        }

        private static string ResolveAnalysisDirectory(string primaryDirectory)
        {
            if (string.IsNullOrWhiteSpace(primaryDirectory)
                || string.Equals(
                    Path.GetFullPath(primaryDirectory),
                    Path.GetFullPath(DefaultDirectory),
                    StringComparison.OrdinalIgnoreCase))
            {
                return AnalysisDirectory;
            }

            // Custom/test directory: keep durable mirror sandboxed next to primary.
            return Path.Combine(primaryDirectory, "Analysis");
        }

        private static string ResolveDurableFileName(string primaryFileName)
        {
            if (string.Equals(primaryFileName, BasisCsvFileName, StringComparison.OrdinalIgnoreCase))
            {
                return "basis_trades_durable.csv";
            }

            return DurableCsvFileName;
        }

        /// <summary>
        /// Создаёт файл с актуальным header или обновляет устаревший header (v1 → extended).
        /// </summary>
        private static void EnsureHeader(string path)
        {
            if (!File.Exists(path))
            {
                File.WriteAllText(path, Header + Environment.NewLine, Encoding.UTF8);
                return;
            }

            string[] lines = File.ReadAllLines(path);
            if (lines.Length == 0)
            {
                File.WriteAllText(path, Header + Environment.NewLine, Encoding.UTF8);
                return;
            }

            if (lines[0].IndexOf("time_armed_utc", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return;
            }

            lines[0] = Header;
            File.WriteAllLines(path, lines, Encoding.UTF8);
        }

        public static List<CarryTradeTradeHistoryRow> ReadAll(string directory = null)
        {
            string path = BuildCsvPath(directory);
            var result = new List<CarryTradeTradeHistoryRow>();
            if (!File.Exists(path))
            {
                return result;
            }

            string[] lines;
            lock (FileSync)
            {
                lines = File.ReadAllLines(path);
            }

            for (int i = 0; i < lines.Length; i++)
            {
                if (string.IsNullOrWhiteSpace(lines[i]) ||
                    lines[i].StartsWith("unique_comment", StringComparison.Ordinal))
                {
                    continue;
                }

                if (TryParseRow(lines[i], out CarryTradeTradeHistoryRow row))
                {
                    result.Add(row);
                }
            }

            return result;
        }

        public static void TryArchiveLedger(string uniqueComment, string sourceDirectory = null, string archiveDirectory = null)
        {
            string sourcePath = CarryTradeFundingLedgerStore.BuildLedgerFilePath(
                sourceDirectory ?? CarryTradeFundingLedgerStore.DefaultDirectory,
                uniqueComment);
            if (string.IsNullOrEmpty(sourcePath) || !File.Exists(sourcePath))
            {
                return;
            }

            string archiveDir = archiveDirectory ?? LedgerArchiveDirectory;
            Directory.CreateDirectory(archiveDir);
            string destPath = CarryTradeFundingLedgerStore.BuildLedgerFilePath(archiveDir, uniqueComment);
            if (string.IsNullOrEmpty(destPath))
            {
                return;
            }

            lock (FileSync)
            {
                if (File.Exists(destPath))
                {
                    File.Delete(destPath);
                }

                File.Move(sourcePath, destPath);
            }
        }

        private static bool ContainsComment(string path, string uniqueComment)
        {
            string[] lines = File.ReadAllLines(path);
            for (int i = 0; i < lines.Length; i++)
            {
                if (string.IsNullOrWhiteSpace(lines[i]) ||
                    lines[i].StartsWith("unique_comment", StringComparison.Ordinal))
                {
                    continue;
                }

                int comma = lines[i].IndexOf(',');
                if (comma > 0 &&
                    string.Equals(lines[i].Substring(0, comma), uniqueComment, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        public static bool TryParseRow(string line, out CarryTradeTradeHistoryRow row)
        {
            row = null;
            if (string.IsNullOrWhiteSpace(line))
            {
                return false;
            }

            string[] parts = line.Split(',');
            if (parts.Length < MinColumnCount)
            {
                return false;
            }

            if (!DateTime.TryParse(parts[4], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime openUtc))
            {
                openUtc = DateTime.MinValue;
            }

            if (!DateTime.TryParse(parts[5], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime closeUtc))
            {
                closeUtc = DateTime.MinValue;
            }

            DateTime timeArmed = DateTime.MinValue;
            if (parts.Length > 27 &&
                !string.IsNullOrWhiteSpace(parts[27]) &&
                DateTime.TryParse(parts[27], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime armedParsed))
            {
                timeArmed = armedParsed;
            }

            row = new CarryTradeTradeHistoryRow
            {
                UniqueComment = parts[0],
                Coin = parts[1],
                LongExchange = parts[2],
                ShortExchange = parts[3],
                OpenTimeUtc = openUtc,
                CloseTimeUtc = closeUtc,
                HoldMinutes = ParseDecimal(parts[6]),
                Volume = ParseDecimal(parts[7]),
                EntryPnlPct = ParseDecimal(parts[8]),
                SpreadFund = ParseDecimal(parts[9]),
                PriceSpreadPct = ParseDecimal(parts[10]),
                PriorityScore = (int)ParseDecimal(parts[11]),
                PriorityTier = parts[12],
                HasBookLiquidity = parts[13] == "1",
                EntryPriceLong = ParseDecimal(parts[14]),
                EntryPriceShort = ParseDecimal(parts[15]),
                ExitPriceLong = ParseDecimal(parts[16]),
                ExitPriceShort = ParseDecimal(parts[17]),
                PnlTradingUsdt = ParseDecimal(parts[18]),
                PnlFundingUsdt = ParseDecimal(parts[19]),
                PnlTotalUsdt = ParseDecimal(parts[20]),
                RoiPercent = ParseDecimal(parts[21]),
                FundingSettlementCount = (int)ParseDecimal(parts[22]),
                TradingExitArmed = parts[23] == "1",
                ExitKind = parts[24],
                ExitReasonDetail = parts[25],
                IsPaper = parts[26] == "1",
                TimeArmedUtc = timeArmed,
                LsAccountsShort = parts.Length > 28 ? ParseDecimal(parts[28]) : 0m,
                IsTradFi = parts.Length > 29 && parts[29] == "1",
                IsBestPnlEntry = parts.Length > 30 && parts[30] == "1",
                PriceSpreadClosePct = parts.Length > 31 ? ParseDecimal(parts[31]) : 0m
            };

            return true;
        }

        private static string FormatRow(CarryTradeTradeHistoryRow row) =>
            string.Join(",",
                Escape(row.UniqueComment),
                Escape(row.Coin),
                Escape(row.LongExchange),
                Escape(row.ShortExchange),
                row.OpenTimeUtc.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture),
                row.CloseTimeUtc.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture),
                row.HoldMinutes.ToString(CultureInfo.InvariantCulture),
                row.Volume.ToString(CultureInfo.InvariantCulture),
                row.EntryPnlPct.ToString(CultureInfo.InvariantCulture),
                row.SpreadFund.ToString(CultureInfo.InvariantCulture),
                row.PriceSpreadPct.ToString(CultureInfo.InvariantCulture),
                row.PriorityScore.ToString(CultureInfo.InvariantCulture),
                Escape(row.PriorityTier),
                row.HasBookLiquidity ? "1" : "0",
                row.EntryPriceLong.ToString(CultureInfo.InvariantCulture),
                row.EntryPriceShort.ToString(CultureInfo.InvariantCulture),
                row.ExitPriceLong.ToString(CultureInfo.InvariantCulture),
                row.ExitPriceShort.ToString(CultureInfo.InvariantCulture),
                row.PnlTradingUsdt.ToString(CultureInfo.InvariantCulture),
                row.PnlFundingUsdt.ToString(CultureInfo.InvariantCulture),
                row.PnlTotalUsdt.ToString(CultureInfo.InvariantCulture),
                row.RoiPercent.ToString(CultureInfo.InvariantCulture),
                row.FundingSettlementCount.ToString(CultureInfo.InvariantCulture),
                row.TradingExitArmed ? "1" : "0",
                Escape(row.ExitKind),
                Escape(row.ExitReasonDetail),
                row.IsPaper ? "1" : "0",
                row.TimeArmedUtc.Year > 1970
                    ? row.TimeArmedUtc.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture)
                    : string.Empty,
                row.LsAccountsShort.ToString(CultureInfo.InvariantCulture),
                row.IsTradFi ? "1" : "0",
                row.IsBestPnlEntry ? "1" : "0",
                row.PriceSpreadClosePct.ToString(CultureInfo.InvariantCulture));

        private static string Escape(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            return value.Contains(',') ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
        }

        private static decimal ParseDecimal(string value) =>
            decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal result)
                ? result
                : 0m;
    }

    public sealed class CarryTradeTradeHistoryRow
    {
        public string UniqueComment { get; set; } = string.Empty;
        public string Coin { get; set; } = string.Empty;
        public string LongExchange { get; set; } = string.Empty;
        public string ShortExchange { get; set; } = string.Empty;
        public DateTime OpenTimeUtc { get; set; }
        public DateTime CloseTimeUtc { get; set; }
        public decimal HoldMinutes { get; set; }
        public decimal Volume { get; set; }
        public decimal EntryPnlPct { get; set; }
        public decimal SpreadFund { get; set; }
        public decimal PriceSpreadPct { get; set; }
        public int PriorityScore { get; set; }
        public string PriorityTier { get; set; } = string.Empty;
        public bool HasBookLiquidity { get; set; }
        public decimal EntryPriceLong { get; set; }
        public decimal EntryPriceShort { get; set; }
        public decimal ExitPriceLong { get; set; }
        public decimal ExitPriceShort { get; set; }
        public decimal PnlTradingUsdt { get; set; }
        public decimal PnlFundingUsdt { get; set; }
        public decimal PnlTotalUsdt { get; set; }
        public decimal RoiPercent { get; set; }
        public int FundingSettlementCount { get; set; }
        public bool TradingExitArmed { get; set; }
        public string ExitKind { get; set; } = string.Empty;
        public string ExitReasonDetail { get; set; } = string.Empty;
        public bool IsPaper { get; set; }
        public DateTime TimeArmedUtc { get; set; }
        public decimal LsAccountsShort { get; set; }
        public bool IsTradFi { get; set; }
        public bool IsBestPnlEntry { get; set; }
        public decimal PriceSpreadClosePct { get; set; }
    }

    /// <summary>
    /// Ставка funding, применённая на settlement: tab.Funding (PreviousValue / CurrentValue) или кэш пары.
    /// Значения CurrentValue/PreviousValue — как в OsEngine (проценты: 0.05 = 0.05%).
    /// </summary>
    public static class CarryTradeSettledFundingRateResolver
    {
        private const double SettlementMatchToleranceMinutes = 90;

        public static bool TryResolveRateFraction(
            decimal tabCurrentValuePercent,
            decimal tabPreviousValuePercent,
            DateTime tabPreviousFundingTimeUtc,
            DateTime tabNextFundingTimeUtc,
            decimal cacheRateFraction,
            decimal pairRateFraction,
            DateTime settledUtc,
            out decimal rateFraction)
        {
            rateFraction = 0m;
            DateTime settled = settledUtc.ToUniversalTime();

            if (tabPreviousValuePercent != 0m &&
                MatchesSettlement(tabPreviousFundingTimeUtc, settled))
            {
                rateFraction = CarryTradePnlLogic.FromOsEngineValue(tabPreviousValuePercent);
                return true;
            }

            if (tabCurrentValuePercent != 0m)
            {
                DateTime nextFunding = tabNextFundingTimeUtc.ToUniversalTime();
                if (nextFunding.Year > 1970 && nextFunding > settled.AddMinutes(1) &&
                    tabPreviousValuePercent != 0m)
                {
                    rateFraction = CarryTradePnlLogic.FromOsEngineValue(tabPreviousValuePercent);
                    return true;
                }

                rateFraction = CarryTradePnlLogic.FromOsEngineValue(tabCurrentValuePercent);
                return true;
            }

            if (cacheRateFraction != 0m)
            {
                rateFraction = cacheRateFraction;
                return true;
            }

            if (pairRateFraction != 0m)
            {
                rateFraction = pairRateFraction;
                return true;
            }

            return false;
        }

        private static bool MatchesSettlement(DateTime fundingTimeUtc, DateTime settledUtc)
        {
            if (fundingTimeUtc.Year <= 1970)
            {
                return false;
            }

            return Math.Abs((fundingTimeUtc.ToUniversalTime() - settledUtc).TotalMinutes) <
                   SettlementMatchToleranceMinutes;
        }
    }

    public sealed class CarryTradeSettlementSnapshotInput
    {
        public string Coin { get; set; } = string.Empty;
        public string LongExchange { get; set; } = string.Empty;
        public string ShortExchange { get; set; } = string.Empty;
        public decimal Volume { get; set; }
        public decimal EntryPriceLong { get; set; }
        public decimal EntryPriceShort { get; set; }
        public decimal FundingRateLong { get; set; }
        public decimal FundingRateShort { get; set; }
        public decimal AskLong { get; set; }
        public decimal BidLong { get; set; }
        public decimal AskShort { get; set; }
        public decimal BidShort { get; set; }
        public decimal CommissionLongFraction { get; set; }
        public decimal CommissionShortFraction { get; set; }
        public bool IncludeShortLegFunding { get; set; }
        public string PriorityText { get; set; } = string.Empty;
        public DateTime OpenTimeUtc { get; set; } = DateTime.UtcNow;
        public DateTime SettlementUtc { get; set; }
        public DateTime? NextFundingUtc { get; set; }
    }

    public static class CarryTradeSettlementSnapshotBuilder
    {
        public static CarryTradeOpenSnapshot Build(CarryTradeSettlementSnapshotInput input)
        {
            if (input == null)
            {
                throw new ArgumentNullException(nameof(input));
            }

            decimal volume = input.Volume;
            decimal longFundingUsdt = -input.FundingRateLong * volume * input.AskLong;
            decimal shortFundingUsdt = input.IncludeShortLegFunding
                ? input.FundingRateShort * volume * input.BidShort
                : 0m;

            decimal longCommOpen = input.EntryPriceLong * volume * input.CommissionLongFraction;
            decimal longCommClose = input.BidLong * volume * input.CommissionLongFraction;
            decimal shortCommOpen = input.EntryPriceShort * volume * input.CommissionShortFraction;
            decimal shortCommClose = input.AskShort * volume * input.CommissionShortFraction;

            bool longBookCrossed = CarryTradeBookSanity.IsBookCrossed(input.AskLong, input.BidLong);
            bool shortBookCrossed = CarryTradeBookSanity.IsBookCrossed(input.AskShort, input.BidShort);

            decimal longPricePnl = (input.BidLong - input.EntryPriceLong) * volume;
            decimal shortPricePnl = (input.EntryPriceShort - input.AskShort) * volume;

            decimal longTradePnl = longPricePnl - longCommOpen - longCommClose;
            decimal shortTradePnl = shortPricePnl - shortCommOpen - shortCommClose;

            decimal totalPnlUsdt = longFundingUsdt + shortFundingUsdt + longTradePnl + shortTradePnl;
            decimal capital = input.AskLong * volume + input.BidShort * volume;
            decimal roiPercent = capital > 0m ? totalPnlUsdt / capital * 100m : 0m;

            decimal executorPnlPercent = CarryTradePnlLogic.CalculatePairPnlPercent(
                input.FundingRateLong,
                input.FundingRateShort,
                volume,
                input.AskLong,
                input.BidShort,
                input.BidLong,
                input.AskShort,
                input.CommissionLongFraction,
                input.CommissionShortFraction,
                input.IncludeShortLegFunding);

            return new CarryTradeOpenSnapshot
            {
                SymbolDisplay = $"{input.Coin}/USDT",
                PriorityText = input.PriorityText ?? string.Empty,
                Volume = volume,
                LongExchange = input.LongExchange ?? string.Empty,
                ShortExchange = input.ShortExchange ?? string.Empty,
                IncludeShortLegFunding = input.IncludeShortLegFunding,
                LongLeg = new CarryTradeOpenSnapshotLeg
                {
                    FundingRateFraction = input.FundingRateLong,
                    FundingUsdt = longFundingUsdt,
                    Ask = input.AskLong,
                    Bid = input.BidLong,
                    PricePnlUsdt = longPricePnl,
                    CommissionOpenUsdt = longCommOpen,
                    CommissionCloseUsdt = longCommClose,
                    TradePnlUsdt = longTradePnl,
                    BookCrossed = longBookCrossed
                },
                ShortLeg = new CarryTradeOpenSnapshotLeg
                {
                    FundingRateFraction = input.FundingRateShort,
                    FundingUsdt = shortFundingUsdt,
                    Ask = input.AskShort,
                    Bid = input.BidShort,
                    PricePnlUsdt = shortPricePnl,
                    CommissionOpenUsdt = shortCommOpen,
                    CommissionCloseUsdt = shortCommClose,
                    TradePnlUsdt = shortTradePnl,
                    BookCrossed = shortBookCrossed
                },
                TotalPnlUsdt = totalPnlUsdt,
                RoiPercent = roiPercent,
                ExecutorPnlPercent = executorPnlPercent,
                HasCrossedBook = longBookCrossed || shortBookCrossed,
                OpenTimeUtc = CarryTradeSnapshotTime.NormalizeUtc(input.OpenTimeUtc),
                NextFundingUtc = CarryTradeSnapshotTime.NormalizeUtc(input.NextFundingUtc),
                SettlementUtc = CarryTradeSnapshotTime.NormalizeUtc(input.SettlementUtc)
            };
        }
    }

    public sealed class CarryTradeOpenSnapshotInput
    {
        public string Coin { get; set; } = string.Empty;
        public string LongExchange { get; set; } = string.Empty;
        public string ShortExchange { get; set; } = string.Empty;
        public decimal Volume { get; set; }
        public decimal FundingRateLong { get; set; }
        public decimal FundingRateShort { get; set; }
        public decimal AskLong { get; set; }
        public decimal BidLong { get; set; }
        public decimal AskShort { get; set; }
        public decimal BidShort { get; set; }
        public decimal CommissionLongFraction { get; set; }
        public decimal CommissionShortFraction { get; set; }
        public bool IncludeShortLegFunding { get; set; }
        public string PriorityText { get; set; } = string.Empty;
        public DateTime OpenTimeUtc { get; set; } = DateTime.UtcNow;
        public DateTime? NextFundingUtc { get; set; }

        /// <summary>Опционально: глубина стакана @slip при открытии (для логов / sizing).</summary>
        public bool HasBookDepth { get; set; }
        public decimal BookDepthSlippagePct { get; set; }
        public decimal LongBookDepthUsdt { get; set; }
        public decimal ShortBookDepthUsdt { get; set; }
        public decimal OrderNotionalUsdt { get; set; }
    }

    public static class TabEventThrottle
    {
        public static bool ShouldProcess<TKey>(
            object syncRoot,
            Dictionary<TKey, DateTime> lastCallByKey,
            TKey key,
            TimeSpan interval,
            DateTime nowUtc)
            where TKey : class
        {
            if (syncRoot == null)
            {
                throw new ArgumentNullException(nameof(syncRoot));
            }

            if (key == null || lastCallByKey == null)
            {
                return false;
            }

            lock (syncRoot)
            {
                if (lastCallByKey.TryGetValue(key, out DateTime last) && (nowUtc - last) < interval)
                {
                    return false;
                }

                lastCallByKey[key] = nowUtc;
                return true;
            }
        }

        public static void PruneInactiveKeys<TKey>(
            object syncRoot,
            Dictionary<TKey, DateTime> lastCallByKey,
            IReadOnlyCollection<TKey> retainKeys)
            where TKey : class
        {
            if (syncRoot == null)
            {
                throw new ArgumentNullException(nameof(syncRoot));
            }

            if (lastCallByKey == null || lastCallByKey.Count == 0)
            {
                return;
            }

            var retain = retainKeys == null
                ? new HashSet<TKey>()
                : new HashSet<TKey>(retainKeys.Where(key => key != null));

            lock (syncRoot)
            {
                if (lastCallByKey.Count == 0)
                {
                    return;
                }

                if (lastCallByKey.Keys.Any(key => key == null))
                {
                    var retained = lastCallByKey
                        .Where(kv => kv.Key != null && retain.Contains(kv.Key))
                        .ToList();
                    lastCallByKey.Clear();
                    foreach (var kv in retained)
                    {
                        lastCallByKey[kv.Key] = kv.Value;
                    }

                    return;
                }

                foreach (var key in lastCallByKey.Keys.ToList())
                {
                    if (!retain.Contains(key))
                    {
                        lastCallByKey.Remove(key);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Throttle/prune для string-key словарей (funding-pin log, connect log).
    /// Потокобезопасно; null/пустые ключи отбрасываются (Dictionary.Remove(null) бросает).
    /// </summary>
    public static class StringLogThrottle
    {
        public static bool ShouldProcess(
            object syncRoot,
            Dictionary<string, DateTime> lastCallByKey,
            string key,
            TimeSpan interval,
            DateTime nowUtc)
        {
            if (syncRoot == null)
            {
                throw new ArgumentNullException(nameof(syncRoot));
            }

            if (lastCallByKey == null || string.IsNullOrEmpty(key))
            {
                return false;
            }

            lock (syncRoot)
            {
                if (lastCallByKey.TryGetValue(key, out DateTime last) && (nowUtc - last) < interval)
                {
                    return false;
                }

                lastCallByKey[key] = nowUtc;
                return true;
            }
        }

        public static void PruneInactiveKeys(
            object syncRoot,
            Dictionary<string, DateTime> lastCallByKey,
            IReadOnlyCollection<string> retainKeys)
        {
            PruneInactiveKeys(syncRoot, lastCallByKey, retainKeys, static _ => true);
        }

        public static void PruneInactiveKeys<TValue>(
            object syncRoot,
            Dictionary<string, TValue> dictionary,
            IReadOnlyCollection<string> retainKeys,
            Func<TValue, bool> shouldRetainValue)
        {
            if (syncRoot == null)
            {
                throw new ArgumentNullException(nameof(syncRoot));
            }

            if (dictionary == null || dictionary.Count == 0)
            {
                return;
            }

            shouldRetainValue ??= static _ => true;

            var retain = retainKeys == null
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(
                    retainKeys.Where(key => !string.IsNullOrEmpty(key)),
                    StringComparer.OrdinalIgnoreCase);

            lock (syncRoot)
            {
                if (dictionary.Count == 0)
                {
                    return;
                }

                if (dictionary.Keys.Any(key => string.IsNullOrEmpty(key)))
                {
                    var retained = dictionary
                        .Where(kv => !string.IsNullOrEmpty(kv.Key) &&
                                     retain.Contains(kv.Key) &&
                                     shouldRetainValue(kv.Value))
                        .ToList();
                    dictionary.Clear();
                    foreach (var kv in retained)
                    {
                        dictionary[kv.Key] = kv.Value;
                    }

                    return;
                }

                foreach (string key in dictionary.Keys.ToList())
                {
                    if (!retain.Contains(key))
                    {
                        dictionary.Remove(key);
                    }
                }
            }
        }
    }

    public static class CarryTradeSnapshotTime
    {
        private static readonly TimeSpan MoscowOffset = TimeSpan.FromHours(3);

        public static DateTime NormalizeUtc(DateTime value)
        {
            if (value == DateTime.MinValue)
            {
                return value;
            }

            return value.Kind switch
            {
                DateTimeKind.Utc => value,
                DateTimeKind.Local => value.ToUniversalTime(),
                _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
            };
        }

        public static DateTime? NormalizeUtc(DateTime? value)
        {
            if (!value.HasValue)
            {
                return null;
            }

            return NormalizeUtc(value.Value);
        }

        public static DateTime ToMoscow(DateTime utc)
        {
            DateTime normalized = NormalizeUtc(utc);
            return DateTime.SpecifyKind(normalized.Add(MoscowOffset), DateTimeKind.Unspecified);
        }

        public static string FormatUtcAndMsk(DateTime utc)
        {
            DateTime normalized = NormalizeUtc(utc);
            DateTime msk = normalized.Add(MoscowOffset);
            return $"{normalized:dd.MM.yyyy HH:mm:ss} UTC / {msk:dd.MM.yyyy HH:mm:ss} MSK";
        }

        public static string FormatUserTimeLine(DateTime utc, string label = "🕐")
        {
            return $"{label} {FormatUtcAndMsk(utc)}";
        }
    }

    public static class CarryTradeSnapshotFormatting
    {
        public static string FormatExchangeId(string exchangeId, string fallbackTabName = "")
        {
            if (!string.IsNullOrWhiteSpace(exchangeId))
            {
                return exchangeId.Trim().ToUpperInvariant();
            }

            return string.IsNullOrWhiteSpace(fallbackTabName)
                ? "?"
                : fallbackTabName.Trim();
        }

        /// <summary>
        /// Имя биржи для user-отчётов: Exchange Id N из параметров бота, не TabName (PricePNLtab0).
        /// </summary>
        public static string ResolveExchangeName(
            IReadOnlyList<string> exchangeIdsByScreenerIndex,
            int screenerIdx,
            string fallbackTabName)
        {
            string exchangeId = string.Empty;
            if (exchangeIdsByScreenerIndex != null
                && screenerIdx >= 0
                && screenerIdx < exchangeIdsByScreenerIndex.Count)
            {
                exchangeId = exchangeIdsByScreenerIndex[screenerIdx] ?? string.Empty;
            }

            return FormatExchangeId(exchangeId, fallbackTabName);
        }

        /// <summary>
        /// Нормализует сохранённое имя (в т.ч. legacy TabName из TradeHistory) в Exchange Id.
        /// </summary>
        public static string ResolveStoredExchangeName(
            IReadOnlyList<string> exchangeIdsByScreenerIndex,
            IReadOnlyList<string> screenerTabNames,
            string storedName)
        {
            if (string.IsNullOrWhiteSpace(storedName))
            {
                return "?";
            }

            string trimmed = storedName.Trim();
            if (!LooksLikeScreenerTabName(trimmed))
            {
                return trimmed.ToUpperInvariant();
            }

            if (screenerTabNames != null && exchangeIdsByScreenerIndex != null)
            {
                for (int i = 0; i < screenerTabNames.Count && i < exchangeIdsByScreenerIndex.Count; i++)
                {
                    if (string.Equals(screenerTabNames[i], trimmed, StringComparison.OrdinalIgnoreCase))
                    {
                        return FormatExchangeId(exchangeIdsByScreenerIndex[i], trimmed);
                    }
                }
            }

            return trimmed;
        }

        private static bool LooksLikeScreenerTabName(string value) =>
            value.IndexOf("tab", StringComparison.OrdinalIgnoreCase) >= 0;

        public static string PnlEmoji(decimal value) => value >= 0m ? "🟢" : "🔴";
    }

    /// <summary>Форматирование полей PNL Report (UI).</summary>
    public static class CarryTradePnlReportFormatting
    {
        /// <summary>Меньше 60 мин — «43m»; иначе «7h 44m».</summary>
        public static string FormatHoldDuration(double totalMinutes)
        {
            if (totalMinutes < 60d)
            {
                return $"{totalMinutes:F0}m";
            }

            int hours = (int)(totalMinutes / 60d);
            int minutes = (int)Math.Round(totalMinutes - hours * 60d);
            if (minutes >= 60)
            {
                hours += minutes / 60;
                minutes %= 60;
            }

            return $"{hours}h {minutes}m";
        }
    }

    public static class CarryTradeOpenSnapshotBuilder
    {
        public static CarryTradeOpenSnapshot Build(CarryTradeOpenSnapshotInput input)
        {
            if (input == null)
            {
                throw new ArgumentNullException(nameof(input));
            }

            decimal volume = input.Volume;
            decimal longFundingUsdt = -input.FundingRateLong * volume * input.AskLong;
            decimal shortFundingUsdt = input.IncludeShortLegFunding
                ? input.FundingRateShort * volume * input.BidShort
                : 0m;

            decimal longCommOpen = input.AskLong * volume * input.CommissionLongFraction;
            decimal longCommClose = input.BidLong * volume * input.CommissionLongFraction;
            decimal shortCommOpen = input.BidShort * volume * input.CommissionShortFraction;
            decimal shortCommClose = input.AskShort * volume * input.CommissionShortFraction;

            bool longBookCrossed = CarryTradeBookSanity.IsBookCrossed(input.AskLong, input.BidLong);
            bool shortBookCrossed = CarryTradeBookSanity.IsBookCrossed(input.AskShort, input.BidShort);

            decimal longPricePnl = CarryTradeBookSanity.SafeLegPricePnl(input.AskLong, input.BidLong, volume);
            decimal shortPricePnl = CarryTradeBookSanity.SafeLegPricePnl(input.AskShort, input.BidShort, volume);

            decimal longTradePnl = longPricePnl - longCommOpen - longCommClose;
            decimal shortTradePnl = shortPricePnl - shortCommOpen - shortCommClose;

            decimal totalPnlUsdt = longFundingUsdt + shortFundingUsdt + longTradePnl + shortTradePnl;
            decimal capital = input.AskLong * volume + input.BidShort * volume;
            decimal roiPercent = capital > 0m ? totalPnlUsdt / capital * 100m : 0m;

            decimal executorPnlPercent = CarryTradePnlLogic.CalculatePairPnlPercent(
                input.FundingRateLong,
                input.FundingRateShort,
                volume,
                input.AskLong,
                input.BidShort,
                input.BidLong,
                input.AskShort,
                input.CommissionLongFraction,
                input.CommissionShortFraction,
                input.IncludeShortLegFunding);

            return new CarryTradeOpenSnapshot
            {
                SymbolDisplay = $"{input.Coin}/USDT",
                PriorityText = input.PriorityText ?? string.Empty,
                Volume = volume,
                LongExchange = input.LongExchange ?? string.Empty,
                ShortExchange = input.ShortExchange ?? string.Empty,
                IncludeShortLegFunding = input.IncludeShortLegFunding,
                LongLeg = new CarryTradeOpenSnapshotLeg
                {
                    FundingRateFraction = input.FundingRateLong,
                    FundingUsdt = longFundingUsdt,
                    Ask = input.AskLong,
                    Bid = input.BidLong,
                    PricePnlUsdt = longPricePnl,
                    CommissionOpenUsdt = longCommOpen,
                    CommissionCloseUsdt = longCommClose,
                    TradePnlUsdt = longTradePnl,
                    BookCrossed = longBookCrossed,
                    BookDepthUsdt = input.LongBookDepthUsdt
                },
                ShortLeg = new CarryTradeOpenSnapshotLeg
                {
                    FundingRateFraction = input.FundingRateShort,
                    FundingUsdt = shortFundingUsdt,
                    Ask = input.AskShort,
                    Bid = input.BidShort,
                    PricePnlUsdt = shortPricePnl,
                    CommissionOpenUsdt = shortCommOpen,
                    CommissionCloseUsdt = shortCommClose,
                    TradePnlUsdt = shortTradePnl,
                    BookCrossed = shortBookCrossed,
                    BookDepthUsdt = input.ShortBookDepthUsdt
                },
                TotalPnlUsdt = totalPnlUsdt,
                RoiPercent = roiPercent,
                ExecutorPnlPercent = executorPnlPercent,
                HasCrossedBook = longBookCrossed || shortBookCrossed,
                HasBookDepth = input.HasBookDepth,
                BookDepthSlippagePct = input.BookDepthSlippagePct,
                OrderNotionalUsdt = input.OrderNotionalUsdt > 0m
                    ? input.OrderNotionalUsdt
                    : capital,
                OpenTimeUtc = CarryTradeSnapshotTime.NormalizeUtc(input.OpenTimeUtc),
                NextFundingUtc = CarryTradeSnapshotTime.NormalizeUtc(input.NextFundingUtc)
            };
        }

        public static string BuildPriorityText(CarryTradePair pair, string priorityMode)
        {
            if (pair == null)
            {
                return "off";
            }

            if (priorityMode == CarryTradeOpenPriorityModes.Pnl)
            {
                return $"best pnl {pair.EstimatedPnl:F3}%";
            }

            if (!string.IsNullOrEmpty(pair.OpenPriorityTier))
            {
                return $"tier {pair.OpenPriorityTier}, score {pair.OpenPriorityScore}";
            }

            if (pair.OpenPriorityScore > 0 ||
                pair.PnlPriorityScore > 0 ||
                pair.SpreadPriorityScore > 0 ||
                pair.LiquidityPriorityScore > 0)
            {
                return
                    $"score {pair.OpenPriorityScore} (pnl {pair.PnlPriorityScore}, spread {pair.SpreadPriorityScore}, liq {pair.LiquidityPriorityScore})";
            }

            return "off";
        }

        public static string FormatTelegramMessage(CarryTradeOpenSnapshot snapshot)
        {
            if (snapshot == null)
            {
                return string.Empty;
            }

            var sb = new StringBuilder();
            sb.AppendLine($"💰 {snapshot.SymbolDisplay} Funding Arbitrage");
            if (snapshot.SettlementUtc.HasValue)
            {
                sb.AppendLine("📋 отчёт после funding settlement");
            }

            sb.AppendLine($"⭐ приоритет: {snapshot.PriorityText}");
            sb.AppendLine($"📦 объём: {FormatQty(snapshot.Volume)}");
            if (snapshot.HasBookDepth)
            {
                string longDepth = snapshot.LongLeg.BookDepthUsdt > 0m
                    ? $"{FormatUsd(snapshot.LongLeg.BookDepthUsdt)} USDT"
                    : "n/a";
                string shortDepth = snapshot.ShortLeg.BookDepthUsdt > 0m
                    ? $"{FormatUsd(snapshot.ShortLeg.BookDepthUsdt)} USDT"
                    : "n/a";
                sb.AppendLine(
                    $"📊 глубина стакана @slip {FormatPct(snapshot.BookDepthSlippagePct)}%: " +
                    $"long {longDepth} | short {shortDepth} | " +
                    $"order≈{FormatUsd(snapshot.OrderNotionalUsdt)} USDT");
            }

            sb.AppendLine($"🕐 время открытия: {CarryTradeSnapshotTime.FormatUtcAndMsk(snapshot.OpenTimeUtc)}");

            if (snapshot.SettlementUtc.HasValue)
            {
                sb.AppendLine(
                    $"⏱ settlement: {CarryTradeSnapshotTime.FormatUtcAndMsk(snapshot.SettlementUtc.Value)}");
            }

            if (snapshot.NextFundingUtc.HasValue &&
                CarryTradeFundingTimeLogic.IsKnownFundingTime(snapshot.NextFundingUtc.Value))
            {
                sb.AppendLine(
                    $"⏰ ближайший funding: {CarryTradeSnapshotTime.FormatUtcAndMsk(snapshot.NextFundingUtc.Value)}");
            }
            else
            {
                sb.AppendLine("⏰ ближайший funding: нет точного времени (ждём OsEngine)");
            }

            bool isSettlementReport = snapshot.SettlementUtc.HasValue;

            sb.AppendLine();
            AppendLeg(sb, snapshot.LongExchange, snapshot.LongLeg, isLongLeg: true, isSettlementReport: isSettlementReport);
            sb.AppendLine();
            AppendLeg(sb, snapshot.ShortExchange, snapshot.ShortLeg, isLongLeg: false, isSettlementReport: isSettlementReport);

            if (!snapshot.IncludeShortLegFunding)
            {
                sb.AppendLine("ℹ️ short funding: hedge-only (не в расчёте)");
            }

            if (isSettlementReport && snapshot.FundingSettlementCount > 0)
            {
                sb.AppendLine();
                sb.AppendLine("💸 Текущий settlement (модель):");
                sb.AppendLine(
                    $"   Long {FormatSignedUsd(snapshot.CurrentSettlementFundingLongUsdt)} | " +
                    $"Short {FormatSignedUsd(snapshot.CurrentSettlementFundingShortUsdt)} | " +
                    $"Net {FormatSignedUsd(snapshot.CurrentSettlementFundingNetUsdt)} USDT");
                sb.AppendLine("📊 Накопленный funding (с открытия):");
                sb.AppendLine(
                    $"   Long {FormatSignedUsd(snapshot.AccumulatedFundingLongUsdt)} | " +
                    $"Short {FormatSignedUsd(snapshot.AccumulatedFundingShortUsdt)} | " +
                    $"Net {FormatSignedUsd(snapshot.AccumulatedFundingNetUsdt)} USDT " +
                    $"({snapshot.FundingSettlementCount} settlement)");
            }

            if (snapshot.HasCrossedBook)
            {
                sb.AppendLine();
                sb.AppendLine("⚠️ инвертированный стакан (bid > ask) — цены ненадёжны");
                sb.AppendLine("⚠️ price-PnL занижен до стоимости спреда; ориентир — модель бота ниже");
            }

            sb.AppendLine();
            string totalPnlLabel = isSettlementReport ? "Нереализованный PNL" : "Итоговый PNL";
            string roiLabel = isSettlementReport ? "Нереализованный ROI" : "ROI";
            sb.AppendLine(
                $"{CarryTradeSnapshotFormatting.PnlEmoji(snapshot.TotalPnlUsdt)} {totalPnlLabel}: {FormatSignedUsd(snapshot.TotalPnlUsdt)} USDT" +
                (isSettlementReport ? " (позиция открыта)" : string.Empty) +
                (snapshot.HasCrossedBook ? " ⚠️ ненадёжно" : string.Empty));
            sb.AppendLine(
                $"{CarryTradeSnapshotFormatting.PnlEmoji(snapshot.RoiPercent)} {roiLabel}: {FormatPct(snapshot.RoiPercent)}%" +
                (snapshot.HasCrossedBook ? " ⚠️ ненадёжно" : string.Empty));
            sb.AppendLine($"📊 PNL% (funding+fees, модель бота): {FormatPct(snapshot.ExecutorPnlPercent)}%");
            return sb.ToString().TrimEnd();
        }

        /// <summary>Сводный Telegram post-settlement без детализации по монетам/ногам.</summary>
        public static string FormatSettlementSummaryMessage(CarryTradeSettlementSummary summary)
        {
            if (summary == null)
            {
                return string.Empty;
            }

            var sb = new StringBuilder();
            sb.AppendLine("📋 сводный отчёт после funding settlement");
            sb.AppendLine(
                $"⏱ settlement: {CarryTradeSnapshotTime.FormatUtcAndMsk(summary.SettlementUtc)}");

            if (summary.NextFundingUtc.HasValue &&
                CarryTradeFundingTimeLogic.IsKnownFundingTime(summary.NextFundingUtc.Value))
            {
                sb.AppendLine(
                    $"⏰ ближайший funding: {CarryTradeSnapshotTime.FormatUtcAndMsk(summary.NextFundingUtc.Value)}");
            }
            else
            {
                sb.AppendLine("⏰ ближайший funding: нет точного времени (ждём OsEngine)");
            }

            sb.AppendLine();
            sb.AppendLine(
                $"{CarryTradeSnapshotFormatting.PnlEmoji(summary.CurrentSettlementFundingNetUsdt)} Текущий settlement (модель):");
            sb.AppendLine(
                $"   Long {FormatSignedUsd(summary.CurrentSettlementFundingLongUsdt)} | " +
                $"Short {FormatSignedUsd(summary.CurrentSettlementFundingShortUsdt)} | " +
                $"Net {FormatSignedUsd(summary.CurrentSettlementFundingNetUsdt)} USDT");
            sb.AppendLine("📊 Накопленный funding (с открытия):");
            string positionLabel = summary.PositionCount == 1 ? "1 поз." : $"{summary.PositionCount} поз.";
            sb.AppendLine(
                $"   Long {FormatSignedUsd(summary.AccumulatedFundingLongUsdt)} | " +
                $"Short {FormatSignedUsd(summary.AccumulatedFundingShortUsdt)} | " +
                $"Net {FormatSignedUsd(summary.AccumulatedFundingNetUsdt)} USDT ({positionLabel})");
            sb.AppendLine("ℹ️ накопленный funding — оценка по модели; возможны расхождения после рестарта");

            if (summary.HasCrossedBook)
            {
                sb.AppendLine();
                sb.AppendLine("⚠️ инвертированный стакан (bid > ask) — цены ненадёжны");
                sb.AppendLine("⚠️ price-PnL занижен до стоимости спреда; ориентир — модель бота ниже");
            }

            string openLabel = summary.PositionCount == 1 ? "позиция открыта" : "позиции открыты";
            sb.AppendLine();
            sb.AppendLine(
                $"{CarryTradeSnapshotFormatting.PnlEmoji(summary.TotalPnlUsdt)} Нереализованный PNL: " +
                $"{FormatSignedUsd(summary.TotalPnlUsdt)} USDT ({openLabel})" +
                (summary.HasCrossedBook ? " ⚠️ ненадёжно" : string.Empty));
            sb.AppendLine(
                $"{CarryTradeSnapshotFormatting.PnlEmoji(summary.RoiPercent)} Нереализованный ROI: " +
                $"{FormatPct(summary.RoiPercent)}%" +
                (summary.HasCrossedBook ? " ⚠️ ненадёжно" : string.Empty));
            sb.AppendLine($"📊 PNL% (funding+fees, модель бота): {FormatPct(summary.ExecutorPnlPercent)}%");
            return sb.ToString().TrimEnd();
        }

        private static void AppendLeg(
            StringBuilder sb,
            string exchange,
            CarryTradeOpenSnapshotLeg leg,
            bool isLongLeg,
            bool isSettlementReport)
        {
            string legEmoji = isLongLeg ? "📈" : "📉";
            string legTitle = isLongLeg ? "Long" : "Short";
            string fundingLabel = isLongLeg ? "funding получено" : "funding выплачено";

            sb.AppendLine($"{legEmoji} {legTitle}: {exchange}");
            sb.AppendLine($"📊 funding rate: {FormatFundingRatePct(leg.FundingRateFraction)}%");
            sb.AppendLine($"💵 {fundingLabel}: {FormatSignedUsd(leg.FundingUsdt)} USDT");
            sb.AppendLine($"🔼 цена ask: {FormatPrice(leg.Ask)}");
            sb.AppendLine(
                $"🔽 цена bid: {FormatPrice(leg.Bid)}" +
                (leg.BookCrossed ? " ⚠️ bid > ask (стакан скрещён)" : string.Empty));
            string tradePnlLabel = isSettlementReport ? "PNL нереализ. (mark-to-market)" : "PNL открытие/закрытие";
            sb.AppendLine(
                $"{CarryTradeSnapshotFormatting.PnlEmoji(leg.TradePnlUsdt)} {tradePnlLabel}: {FormatSignedUsd(leg.TradePnlUsdt)} USDT");
            sb.AppendLine(
                $"💸 комиссии открытие/закрытие: {FormatUsd(leg.CommissionOpenUsdt)} / {FormatUsd(leg.CommissionCloseUsdt)} USDT");
        }

        private static string FormatFundingRatePct(decimal rateFraction) =>
            (rateFraction * 100m).ToString("F4", CultureInfo.InvariantCulture);

        private static string FormatPrice(decimal price) =>
            price.ToString("F6", CultureInfo.InvariantCulture).TrimEnd('0').TrimEnd('.');

        private static string FormatQty(decimal qty) =>
            qty.ToString("F4", CultureInfo.InvariantCulture).TrimEnd('0').TrimEnd('.');

        private static string FormatUsd(decimal value) =>
            value.ToString("F2", CultureInfo.InvariantCulture);

        private static string FormatSignedUsd(decimal value) =>
            value.ToString("+0.00;-0.00;0.00", CultureInfo.InvariantCulture);

        private static string FormatPct(decimal value) =>
            value.ToString("F3", CultureInfo.InvariantCulture);
    }

    public static class CarryTradeSignalComment
    {
        public static bool IsCarryTradeOpenSignal(string signalTypeOpen)
        {
            if (string.IsNullOrWhiteSpace(signalTypeOpen))
            {
                return false;
            }

            int first = signalTypeOpen.IndexOf('_');
            int second = first >= 0 ? signalTypeOpen.IndexOf('_', first + 1) : -1;
            return first > 0 && second > first + 1;
        }
    }

    /// <summary>
    /// Мониторинг целостности carry-пары: если одна нога исчезла (ликвидация, форс-закрытие биржи,
    /// ручное закрытие), немедленно закрыть выжившую ногу (hedge).
    /// </summary>
    public static class CarryTradeLegIntegrityLogic
    {
        public const string HedgeCloseSignal = "CarryTradeLegHedge";

        public enum IntegrityAction
        {
            None,
            CloseLongSurvivor,
            CloseShortSurvivor,
            ClearBothGone
        }

        public static bool IsBotInitiatedClose(string signalTypeClose)
        {
            if (string.IsNullOrWhiteSpace(signalTypeClose))
            {
                return false;
            }

            return signalTypeClose.StartsWith("CarryTrade", StringComparison.Ordinal);
        }

        public static IntegrityAction Evaluate(bool expectLong, bool expectShort, bool longLive, bool shortLive)
        {
            if (!expectLong && !expectShort)
            {
                return IntegrityAction.None;
            }

            // Recovery может поднять только одну ногу (или дубль на remapped-вкладках) —
            // не hedge-ить «пропавшую» ногу, которую мы не ожидаем.
            if (expectLong && !expectShort)
            {
                return longLive ? IntegrityAction.None : IntegrityAction.ClearBothGone;
            }

            if (!expectLong && expectShort)
            {
                return shortLive ? IntegrityAction.None : IntegrityAction.ClearBothGone;
            }

            if (longLive && shortLive)
            {
                return IntegrityAction.None;
            }

            if (!longLive && !shortLive)
            {
                return IntegrityAction.ClearBothGone;
            }

            if (!longLive && shortLive)
            {
                return IntegrityAction.CloseShortSurvivor;
            }

            if (longLive && !shortLive)
            {
                return IntegrityAction.CloseLongSurvivor;
            }

            return IntegrityAction.None;
        }

        /// <summary>
        /// Снимок journal по ногам пары — для отличия штатного close/rollback от ликвидации.
        /// </summary>
        public sealed class PairLegJournalSnapshot
        {
            public bool LongDoneBotClosed { get; set; }
            public bool ShortDoneBotClosed { get; set; }
            public bool LongClosingBotInitiated { get; set; }
            public bool ShortClosingBotInitiated { get; set; }
        }

        /// <summary>
        /// Не hedge-ить выжившую ногу, пока её уже закрывает бот (Closing) или идёт
        /// штатный TryClosePair (ClosingSinceUtc). Пропавшая нога Done (rollback/close)
        /// сама по себе не suppress: иначе остаток opening-rollback (BICO 24.08 —
        /// short закрыт, long остался) никогда не хеджируется.
        /// </summary>
        public static bool ShouldSuppressSurvivorHedge(
            IntegrityAction action,
            bool pairCloseInProgress,
            PairLegJournalSnapshot journal)
        {
            if (journal == null)
            {
                return false;
            }

            if (action != IntegrityAction.CloseLongSurvivor &&
                action != IntegrityAction.CloseShortSurvivor)
            {
                return false;
            }

            if (pairCloseInProgress)
            {
                return true;
            }

            if (action == IntegrityAction.CloseShortSurvivor)
            {
                return journal.ShortClosingBotInitiated;
            }

            return journal.LongClosingBotInitiated;
        }

        /// <summary>
        /// Не сбрасывать state пары (ClearBothGone), если journal всё ещё содержит recoverable ноги.
        /// </summary>
        public static bool ShouldSuppressClearBothGone(bool pairHasRecoverableJournalLegs)
        {
            return pairHasRecoverableJournalLegs;
        }

        /// <summary>
        /// Unit-testable scan: есть ли в journal Open/Opening/Closing ноги, привязанные к паре.
        /// </summary>
        public static bool PairHasRecoverableJournalLegs(
            CarryTradePair pair,
            IEnumerable<JournalLegProbe> legs)
        {
            if (pair == null || legs == null)
            {
                return false;
            }

            foreach (JournalLegProbe leg in legs)
            {
                if (!leg.IsRecoverable)
                {
                    continue;
                }

                if (!CarryTradeJournalLegTabPolicy.IsCarryTradeOpenComment(leg.SignalTypeOpen))
                {
                    continue;
                }

                if (CarryTradeJournalLegTabPolicy.MatchesPairLeg(
                        leg.SignalTypeOpen,
                        leg.PositionNumber,
                        pair))
                {
                    return true;
                }
            }

            return false;
        }

        public readonly struct JournalLegProbe
        {
            public string SignalTypeOpen { get; init; }
            public int PositionNumber { get; init; }
            public bool IsRecoverable { get; init; }
        }
    }

    /// <summary>
    /// Генератор гарантированно уникального комментария carry-пары для контроля открытых позиций.
    /// Формат: COIN_yyyyMMdd_HHmmssfff_SEQ — момент открытия (до мс) + монотонный счётчик процесса.
    /// Счётчик исключает коллизию даже при одинаковом created_at в CSV или входе в одну мс.
    /// </summary>
    /// <summary>
    /// Восстановление carry-позиций из journal OsEngine после рестарта процесса.
    /// Группирует ноги по SignalTypeOpen и маппит обратно в CarryTradePair.
    /// </summary>
    public static class CarryTradePositionRecoveryLogic
    {
        public sealed class RecoveredLegSnapshot
        {
            public int PositionNumber { get; init; }
            public int ScreenerIdx { get; init; }
            public bool IsLong { get; init; }
            public decimal EntryPrice { get; init; }
            public decimal OpenVolume { get; init; }
            public DateTime TimeOpen { get; init; }
        }

        public sealed class RecoveredPairSnapshot
        {
            public string UniqueComment { get; init; } = string.Empty;
            public string Coin { get; init; } = string.Empty;
            public List<RecoveredLegSnapshot> Legs { get; } = new List<RecoveredLegSnapshot>();
        }

        public static bool TryParseCoinFromComment(string comment, out string coin)
        {
            coin = string.Empty;
            if (!CarryTradeSignalComment.IsCarryTradeOpenSignal(comment))
            {
                return false;
            }

            int underscore = comment.IndexOf('_');
            if (underscore <= 0)
            {
                return false;
            }

            coin = comment.Substring(0, underscore).Trim();
            return coin.Length > 0;
        }

        public static bool IsAlreadyOwned(CarryTradePair pair, string uniqueComment, IReadOnlyCollection<int> positionNumbers)
        {
            if (pair == null || string.IsNullOrEmpty(uniqueComment))
            {
                return false;
            }

            if (!OpenPositionConnectionPolicy.PairHasOpenLegs(pair))
            {
                return false;
            }

            if (string.Equals(pair.UniqueComment, uniqueComment, StringComparison.Ordinal))
            {
                return true;
            }

            foreach (int number in positionNumbers)
            {
                if (number == pair.PosLong || number == pair.PosShort)
                {
                    return true;
                }
            }

            return false;
        }

        public enum RecoveryTargetDisposition
        {
            AlreadyOwned,
            CreateIsolated
        }

        /// <summary>
        /// Recovery не сливает journal в CSV-пару по имени монеты — только comment/pos# ownership.
        /// </summary>
        public static RecoveryTargetDisposition ClassifyRecoveryTarget(
            RecoveredPairSnapshot group,
            IReadOnlyCollection<CarryTradePair> pairs,
            out CarryTradePair ownedPair)
        {
            ownedPair = null;
            if (group == null || group.Legs.Count == 0 || pairs == null)
            {
                return RecoveryTargetDisposition.CreateIsolated;
            }

            var numbers = group.Legs.Select(l => l.PositionNumber).ToList();
            foreach (CarryTradePair pair in pairs)
            {
                if (IsAlreadyOwned(pair, group.UniqueComment, numbers))
                {
                    ownedPair = pair;
                    return RecoveryTargetDisposition.AlreadyOwned;
                }
            }

            return RecoveryTargetDisposition.CreateIsolated;
        }

        public static bool ShouldPreserveOnCsvReload(CarryTradePair pair)
        {
            return pair != null
                && pair.IsRecoveryOnly
                && OpenPositionConnectionPolicy.PairHasOpenLegs(pair);
        }

        public static void ApplyRecoveredSnapshot(CarryTradePair pair, RecoveredPairSnapshot group, DateTime nowUtc)
        {
            if (pair == null || group == null || group.Legs.Count == 0)
            {
                return;
            }

            DeduplicateLegs(group);

            pair.UniqueComment = group.UniqueComment;
            pair.HasOpenPosition = true;
            pair.PosLong = 0;
            pair.PosShort = 0;
            pair.EntryPriceLong = 0;
            pair.EntryPriceShort = 0;
            pair.OpenVolume = 0;
            pair.EntryTime = DateTime.MaxValue;

            foreach (RecoveredLegSnapshot leg in group.Legs)
            {
                if (leg.IsLong)
                {
                    pair.LongExIdx = leg.ScreenerIdx;
                    pair.PosLong = leg.PositionNumber;
                    pair.EntryPriceLong = leg.EntryPrice;
                }
                else
                {
                    pair.ShortExIdx = leg.ScreenerIdx;
                    pair.PosShort = leg.PositionNumber;
                    pair.EntryPriceShort = leg.EntryPrice;
                }

                if (pair.OpenVolume <= 0 && leg.OpenVolume > 0)
                {
                    pair.OpenVolume = leg.OpenVolume;
                }

                if (leg.TimeOpen.Year > 1970 && leg.TimeOpen < pair.EntryTime)
                {
                    pair.EntryTime = leg.TimeOpen;
                }
            }

            if (pair.EntryTime == DateTime.MaxValue)
            {
                pair.EntryTime = nowUtc;
            }

            if (pair.TargetFundingUtc.Year <= 1970)
            {
                pair.TargetFundingUtc = FundingTimingLogic.GetNearestFutureFundingUtc(
                    nowUtc,
                    pair.NextFundingTimeLong,
                    pair.NextFundingTimeShort);
            }

            pair.IsActive = true;
            pair.ClosingSinceUtc = DateTime.MinValue;
            pair.OrphanAlerted = false;
        }

        /// <summary>
        /// Убирает дубли одной journal-ноги на нескольких remapped-вкладках (один pos# × сторона).
        /// </summary>
        public static void DeduplicateLegs(RecoveredPairSnapshot group)
        {
            if (group?.Legs == null || group.Legs.Count <= 1)
            {
                return;
            }

            var seen = new HashSet<(int Number, bool IsLong)>();
            for (int i = group.Legs.Count - 1; i >= 0; i--)
            {
                RecoveredLegSnapshot leg = group.Legs[i];
                if (!seen.Add((leg.PositionNumber, leg.IsLong)))
                {
                    group.Legs.RemoveAt(i);
                }
            }
        }
    }

    /// <summary>
    /// Poll tick: skip overlap не сбрасывает stuck-детектор; метка живости — только после завершённого RunPollTickWork.
    /// Зависший тик (CSV/ReloadSecurities) снимается generation-abandon: сброс running-слота без ожидания hung-потока.
    /// </summary>
    public static class CarryTradePollTickPolicy
    {
        public static readonly TimeSpan DefaultStuckThreshold = TimeSpan.FromMinutes(3);
        public static readonly TimeSpan DefaultHardWorkTimeout = TimeSpan.FromMinutes(2);

        public static bool ShouldSkipOverlappingTick(bool lockTaken) => !lockTaken;

        public static bool ShouldTouchPollWorkUtc(bool monitoringActive, bool disposed, bool pollWorkCompleted) =>
            monitoringActive && !disposed && pollWorkCompleted;

        /// <summary>
        /// Во время screener refresh journal enumerate (integrity/sweep/recovery) откладывается на следующий poll.
        /// </summary>
        public static bool ShouldDeferJournalHeavySteps(bool screenerRefreshInProgress) =>
            screenerRefreshInProgress;

        public static bool ShouldAbandonStuckPoll(
            DateTime lastPollWorkUtc,
            DateTime nowUtc,
            TimeSpan stuckThreshold,
            DateTime lastRecoveryUtc,
            bool monitoringActive,
            bool disposed)
        {
            if (disposed || !monitoringActive)
            {
                return false;
            }

            if (lastPollWorkUtc == DateTime.MinValue || stuckThreshold <= TimeSpan.Zero)
            {
                return false;
            }

            if ((nowUtc - lastPollWorkUtc) < stuckThreshold)
            {
                return false;
            }

            if (lastRecoveryUtc != DateTime.MinValue && (nowUtc - lastRecoveryUtc) < stuckThreshold)
            {
                return false;
            }

            return true;
        }

        public static bool IsWorkerGenerationCurrent(int workerGeneration, int currentGeneration) =>
            workerGeneration == currentGeneration;

        public static bool IsHardWorkTimeoutExceeded(
            DateTime workStartedUtc,
            DateTime nowUtc,
            TimeSpan hardWorkTimeout)
        {
            if (hardWorkTimeout <= TimeSpan.Zero || workStartedUtc == DateTime.MinValue)
            {
                return false;
            }

            return (nowUtc - workStartedUtc) >= hardWorkTimeout;
        }

        public static bool ShouldAbortPollWork(
            int workerGeneration,
            int currentGeneration,
            DateTime workStartedUtc,
            DateTime nowUtc,
            TimeSpan hardWorkTimeout)
        {
            if (!IsWorkerGenerationCurrent(workerGeneration, currentGeneration))
            {
                return true;
            }

            return IsHardWorkTimeoutExceeded(workStartedUtc, nowUtc, hardWorkTimeout);
        }

        /// <summary>
        /// Atomically bump generation and clear running slot so a new poll tick can enter
        /// while the hung worker (if any) is ignored when it resumes.
        /// </summary>
        public static int AbandonStuckPollSlot(ref int pollGeneration, ref int pollRunning)
        {
            int newGeneration = Interlocked.Increment(ref pollGeneration);
            Interlocked.Exchange(ref pollRunning, 0);
            return newGeneration;
        }

        public static bool TryAcquirePollSlot(ref int pollRunning) =>
            Interlocked.CompareExchange(ref pollRunning, 1, 0) == 0;

        public static void ReleasePollSlotIfCurrent(
            ref int pollRunning,
            int workerGeneration,
            int currentGeneration)
        {
            if (IsWorkerGenerationCurrent(workerGeneration, currentGeneration))
            {
                Interlocked.Exchange(ref pollRunning, 0);
            }
        }

        public static string FormatPollAbandonLog(
            double stuckMinutes,
            string source,
            int newGeneration)
        {
            return
                $"♻️ poll-цикл не отрабатывал {stuckMinutes:F1} мин при Regime=On " +
                $"(источник: {source}) — abandon gen={newGeneration}, сброс poll-слота + пересоздание таймера";
        }
    }

    /// <summary>
    /// A1: штатные/rollback/hedge/orphan закрытия — limit + chase за лучшей ценой;
    /// market — только force/offline или после chase-timeout / flatten без journal.
    /// </summary>
    public static class CarryTradeLimitCloseLogic
    {
        public static readonly TimeSpan DefaultRepriceInterval = TimeSpan.FromSeconds(3);
        public static readonly TimeSpan DefaultChaseTimeout = TimeSpan.FromSeconds(90);

        public static bool ShouldUseMarketClose(
            bool forceClose,
            bool chaseTimedOut,
            bool allowMarketFallback) =>
            forceClose || (allowMarketFallback && chaseTimedOut);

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

        public static string FormatLimitCloseLog(
            string securityName,
            string signalType,
            decimal volume,
            decimal limitPrice,
            bool isReprice) =>
            isReprice
                ? $"♻️ close reprice {securityName}: {signalType} vol={volume:F4} @ {limitPrice}"
                : $"📤 close limit {securityName}: {signalType} vol={volume:F4} @ {limitPrice}";

        public static string FormatMarketFallbackLog(
            string securityName,
            string signalType,
            string reason) =>
            $"⚡ close market fallback {securityName}: {signalType} ({reason})";
    }

    /// <summary>
    /// Пробуждение «спящих» warm-вкладок: EventsIsOn=true, но стакан пуст / не Connected
    /// (типично OKX после WS reconnect без re-subscribe).
    /// </summary>
    public static class CarryTradeStaleTabWakeLogic
    {
        public static readonly TimeSpan DefaultWakeThrottle = TimeSpan.FromMinutes(2);
        /// <summary>OKX: реже будим — ReconnectHard storm рвёт public WS (инцидент 14.08).</summary>
        public static readonly TimeSpan OkxWakeThrottle = TimeSpan.FromMinutes(3);
        public const int DefaultMaxTabsPerWake = 25;
        /// <summary>Жёсткий cap на OKX за один soft-wake цикл (не force UI).</summary>
        public const int OkxMaxTabsPerWake = 8;
        public const int OkxMaxTabsPerForceWake = 20;

        public static bool TabBookLooksEmpty(decimal bestBid, decimal bestAsk) =>
            bestBid <= 0m && bestAsk <= 0m;

        public static bool ShouldWakeTab(
            bool eventsIsOn,
            bool isConnected,
            decimal bestBid,
            decimal bestAsk,
            bool forceWake)
        {
            if (!eventsIsOn)
            {
                return false;
            }

            if (forceWake)
            {
                return true;
            }

            return !isConnected || TabBookLooksEmpty(bestBid, bestAsk);
        }

        public static bool ShouldRunWakeCycle(
            bool bypassThrottle,
            DateTime lastWakeUtc,
            DateTime nowUtc,
            TimeSpan throttle)
        {
            if (bypassThrottle)
            {
                return true;
            }

            if (throttle <= TimeSpan.Zero || lastWakeUtc.Year <= 1970)
            {
                return true;
            }

            return (nowUtc - lastWakeUtc) >= throttle;
        }

        public static TimeSpan ResolveWakeThrottle(string exchangeFilter)
        {
            if (!string.IsNullOrWhiteSpace(exchangeFilter) &&
                exchangeFilter.Trim().Equals("okx", StringComparison.OrdinalIgnoreCase))
            {
                return OkxWakeThrottle;
            }

            return DefaultWakeThrottle;
        }

        public static int ResolveMaxTabsPerWake(string exchangeFilter, bool wakeAllEventsOn)
        {
            bool isOkx = !string.IsNullOrWhiteSpace(exchangeFilter) &&
                         exchangeFilter.Trim().Equals("okx", StringComparison.OrdinalIgnoreCase);
            if (isOkx)
            {
                return wakeAllEventsOn ? OkxMaxTabsPerForceWake : OkxMaxTabsPerWake;
            }

            return wakeAllEventsOn
                ? Math.Max(DefaultMaxTabsPerWake, 80)
                : DefaultMaxTabsPerWake;
        }

        public static bool ExchangeMatchesFilter(string exchangeId, string exchangeFilter)
        {
            if (string.IsNullOrWhiteSpace(exchangeFilter))
            {
                return true;
            }

            if (string.IsNullOrWhiteSpace(exchangeId))
            {
                return false;
            }

            return string.Equals(
                exchangeId.Trim(),
                exchangeFilter.Trim(),
                StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Сторож здоровья биржи: zombie Connect (зелёный статус, пустые стаканы warm-вкладок)
    /// или Disconnect → soft wake tabs → hard StopServer/StartServer. Без рестарта процесса.
    /// </summary>
    public enum ExchangeHealthAction
    {
        None = 0,
        SoftWakeTabs = 1,
        StartServer = 2,
        HardReconnectServer = 3,
    }

    public static class CarryTradeExchangeHealthLogic
    {
        public static readonly TimeSpan DefaultProbeThrottle = TimeSpan.FromMinutes(1);
        public static readonly TimeSpan UnhealthyBeforeSoft = TimeSpan.FromMinutes(2);
        public static readonly TimeSpan SoftToHardGrace = TimeSpan.FromMinutes(3);
        public static readonly TimeSpan HardReconnectThrottle = TimeSpan.FromMinutes(10);
        public static readonly TimeSpan StartServerThrottle = TimeSpan.FromMinutes(2);
        /// <summary>
        /// Сколько Disconnect держать после soft StartServer, прежде чем эскалировать в
        /// Stop→Start. Soft StartServer при уже `_serverStatusNeed=Connect` был no-op —
        /// hung reconnect (BitGet 09.08) не поднимался сутками.
        /// </summary>
        public static readonly TimeSpan DisconnectHardGrace = TimeSpan.FromMinutes(5);
        public static readonly TimeSpan UserAlertThrottle = TimeSpan.FromMinutes(30);
        public const int DefaultMinStaleWarmTabs = 2;

        public static bool IsWarmTabStale(
            bool eventsIsOn,
            bool isConnected,
            decimal bestBid,
            decimal bestAsk)
        {
            if (!eventsIsOn)
            {
                return false;
            }

            return !isConnected || CarryTradeStaleTabWakeLogic.TabBookLooksEmpty(bestBid, bestAsk);
        }

        /// <summary>
        /// Биржа «больна», если среди warm (EventsIsOn) достаточно пустых/offline вкладок (>= min и >= 50%).
        /// eventsOn=0 → не судим (нет данных).
        /// </summary>
        public static bool IsExchangeUnhealthy(
            int eventsOnCount,
            int staleWarmCount,
            int minStaleAbsolute = DefaultMinStaleWarmTabs)
        {
            if (eventsOnCount <= 0 || staleWarmCount <= 0)
            {
                return false;
            }

            int minAbs = Math.Min(Math.Max(1, minStaleAbsolute), eventsOnCount);
            if (staleWarmCount < minAbs)
            {
                return false;
            }

            return staleWarmCount * 2 >= eventsOnCount;
        }

        public static DateTime UpdateUnhealthySince(
            bool isUnhealthy,
            DateTime previousUnhealthySinceUtc,
            DateTime nowUtc)
        {
            if (!isUnhealthy)
            {
                return DateTime.MinValue;
            }

            return previousUnhealthySinceUtc.Year > 1970
                ? previousUnhealthySinceUtc
                : nowUtc;
        }

        public static bool ShouldRunProbe(
            DateTime lastProbeUtc,
            DateTime nowUtc,
            TimeSpan throttle)
        {
            if (throttle <= TimeSpan.Zero || lastProbeUtc.Year <= 1970)
            {
                return true;
            }

            return (nowUtc - lastProbeUtc) >= throttle;
        }

        public static DateTime UpdateDisconnectSince(
            bool serverConnected,
            DateTime previousDisconnectSinceUtc,
            DateTime nowUtc)
        {
            if (serverConnected)
            {
                return DateTime.MinValue;
            }

            return previousDisconnectSinceUtc.Year > 1970
                ? previousDisconnectSinceUtc
                : nowUtc;
        }

        public static ExchangeHealthAction DecideAction(
            bool watchdogEnabled,
            bool serverConnected,
            bool isUnhealthy,
            DateTime unhealthySinceUtc,
            DateTime lastSoftWakeUtc,
            DateTime lastHardReconnectUtc,
            DateTime lastStartServerUtc,
            DateTime nowUtc,
            TimeSpan unhealthyBeforeSoft,
            TimeSpan softToHardGrace,
            TimeSpan hardReconnectThrottle,
            TimeSpan startServerThrottle,
            DateTime disconnectSinceUtc = default,
            TimeSpan disconnectHardGrace = default)
        {
            if (!watchdogEnabled)
            {
                return ExchangeHealthAction.None;
            }

            if (!serverConnected)
            {
                if (disconnectHardGrace <= TimeSpan.Zero)
                {
                    disconnectHardGrace = DisconnectHardGrace;
                }

                bool hardThrottleOk = lastHardReconnectUtc.Year <= 1970
                    || hardReconnectThrottle <= TimeSpan.Zero
                    || (nowUtc - lastHardReconnectUtc) >= hardReconnectThrottle;

                if (hardThrottleOk
                    && disconnectSinceUtc.Year > 1970
                    && (nowUtc - disconnectSinceUtc) >= disconnectHardGrace)
                {
                    return ExchangeHealthAction.HardReconnectServer;
                }

                if (lastStartServerUtc.Year > 1970
                    && startServerThrottle > TimeSpan.Zero
                    && (nowUtc - lastStartServerUtc) < startServerThrottle)
                {
                    return ExchangeHealthAction.None;
                }

                return ExchangeHealthAction.StartServer;
            }

            if (!isUnhealthy || unhealthySinceUtc.Year <= 1970)
            {
                return ExchangeHealthAction.None;
            }

            if ((nowUtc - unhealthySinceUtc) < unhealthyBeforeSoft)
            {
                return ExchangeHealthAction.None;
            }

            bool softDone = lastSoftWakeUtc.Year > 1970
                && lastSoftWakeUtc >= unhealthySinceUtc;

            if (!softDone)
            {
                return ExchangeHealthAction.SoftWakeTabs;
            }

            if ((nowUtc - lastSoftWakeUtc) < softToHardGrace)
            {
                return ExchangeHealthAction.None;
            }

            if (lastHardReconnectUtc.Year > 1970
                && hardReconnectThrottle > TimeSpan.Zero
                && (nowUtc - lastHardReconnectUtc) < hardReconnectThrottle)
            {
                return ExchangeHealthAction.None;
            }

            return ExchangeHealthAction.HardReconnectServer;
        }

        public static bool ShouldSendUserAlert(
            DateTime lastAlertUtc,
            DateTime nowUtc,
            TimeSpan alertThrottle)
        {
            if (lastAlertUtc.Year <= 1970 || alertThrottle <= TimeSpan.Zero)
            {
                return true;
            }

            return (nowUtc - lastAlertUtc) >= alertThrottle;
        }

        /// <summary>Макс. из меток soft/hard/StartServer для open-gate cooldown.</summary>
        public static DateTime MaxHealthActionUtc(
            DateTime lastSoftWakeUtc,
            DateTime lastHardReconnectUtc,
            DateTime lastStartServerUtc)
        {
            DateTime max = DateTime.MinValue;
            if (lastSoftWakeUtc > max)
            {
                max = lastSoftWakeUtc;
            }

            if (lastHardReconnectUtc > max)
            {
                max = lastHardReconnectUtc;
            }

            if (lastStartServerUtc > max)
            {
                max = lastStartServerUtc;
            }

            return max;
        }
    }

    /// <summary>
    /// Orphan / offline close: ждать reconnect перед market force; длинный throttle offline.
    /// </summary>
    public static class CarryTradeOrphanForceCloseLogic
    {
        /// <summary>Онлайн-stuck close → market (как раньше).</summary>
        public static readonly TimeSpan OnlineForceCloseAfter = TimeSpan.FromMinutes(3);

        /// <summary>Half-close: оставшаяся нога — market flatten, когда вкладка connected.</summary>
        public static readonly TimeSpan ResidualLegFlattenAfter = TimeSpan.FromSeconds(30);

        /// <summary>Offline: сначала reconnect, market только после этой паузы.</summary>
        public static readonly TimeSpan OfflineReconnectGrace = TimeSpan.FromMinutes(8);

        public static readonly TimeSpan OnlineForceAttemptThrottle = TimeSpan.FromSeconds(30);
        public static readonly TimeSpan OfflineForceAttemptThrottle = TimeSpan.FromMinutes(2);

        /// <summary>
        /// Одиночная неликвидная нога (напр. tokenized-stock перп) может залипнуть offline, пока
        /// биржа в целом «здорова» → exchange-level watchdog её не трогает. После длинной паузы —
        /// server-level reconnect биржи этой ноги (крайняя мера, сильно throttled).
        /// </summary>
        public static readonly TimeSpan OfflineLegServerReconnectAfter = TimeSpan.FromMinutes(15);
        public static readonly TimeSpan OfflineLegServerReconnectThrottle = TimeSpan.FromMinutes(15);

        /// <summary>
        /// Отправлять close-ордер можно только по подключённой ноге: на offline-вкладке
        /// CloseAtMarket лишь даёт «Подключение к торговой площадке отсутствует» и спамит лог.
        /// </summary>
        public static bool CanSubmitCloseOrder(bool tabConnected)
        {
            return tabConnected;
        }

        public static bool ShouldEscalateOfflineLegServerReconnect(
            DateTime offlineSinceUtc,
            DateTime nowUtc,
            DateTime lastEscalationUtc,
            TimeSpan escalateAfter,
            TimeSpan throttle)
        {
            if (offlineSinceUtc.Year <= 1970 || escalateAfter <= TimeSpan.Zero)
            {
                return false;
            }

            if ((nowUtc - offlineSinceUtc) < escalateAfter)
            {
                return false;
            }

            if (lastEscalationUtc.Year > 1970
                && throttle > TimeSpan.Zero
                && (nowUtc - lastEscalationUtc) < throttle)
            {
                return false;
            }

            return true;
        }

        public static bool ShouldForceMarketWhileOffline(
            DateTime closingOrFirstSeenUtc,
            DateTime nowUtc,
            TimeSpan offlineGrace)
        {
            if (closingOrFirstSeenUtc.Year <= 1970 || offlineGrace <= TimeSpan.Zero)
            {
                return false;
            }

            return (nowUtc - closingOrFirstSeenUtc) >= offlineGrace;
        }

        public static TimeSpan ForceAttemptThrottle(bool tabConnected)
        {
            return tabConnected ? OnlineForceAttemptThrottle : OfflineForceAttemptThrottle;
        }

        /// <summary>
        /// Online: force после OnlineForceCloseAfter.
        /// Offline: force только после OfflineReconnectGrace (игнорируем короткий online deadline).
        /// </summary>
        public static bool ShouldForceCloseNow(
            bool tabConnected,
            DateTime closingSinceUtc,
            DateTime nowUtc,
            TimeSpan onlineForceAfter,
            TimeSpan offlineGrace)
        {
            if (closingSinceUtc.Year <= 1970)
            {
                return false;
            }

            if (!tabConnected)
            {
                return ShouldForceMarketWhileOffline(closingSinceUtc, nowUtc, offlineGrace);
            }

            return (nowUtc - closingSinceUtc) >= onlineForceAfter;
        }

        /// <summary>
        /// Обе ноги ещё открыты, одна вкладка offline — не закрывать живую (голый хвост GWEI).
        /// </summary>
        public static bool ShouldHoldHedgeWhilePeerOffline(
            bool expectBothLegs,
            int tabsWithPositionsCount,
            int disconnectedTabsWithPositions,
            bool alreadyHalfClosed)
        {
            if (!expectBothLegs || alreadyHalfClosed)
            {
                return false;
            }

            return tabsWithPositionsCount >= 2 && disconnectedTabsWithPositions > 0;
        }

        public static bool IsResidualHalfClosed(bool expectBothLegs, int tabsWithPositionsCount)
        {
            return expectBothLegs && tabsWithPositionsCount == 1;
        }

        public static TimeSpan ResolveOnlineForceAfter(bool residualHalfClosed)
        {
            return residualHalfClosed ? ResidualLegFlattenAfter : OnlineForceCloseAfter;
        }
    }

    /// <summary>
    /// Не открывать batch сразу после health StartServer/Wake/HARD или при активном REST 429 backoff.
    /// </summary>
    public static class CarryTradeOpenHealthGateLogic
    {
        public static readonly TimeSpan CoolDownAfterHealthAction = TimeSpan.FromSeconds(60);

        public static bool ShouldBlockAfterHealthAction(
            DateTime lastHealthActionUtc,
            DateTime nowUtc,
            TimeSpan coolDown,
            out string reason)
        {
            reason = string.Empty;
            if (lastHealthActionUtc.Year <= 1970 || coolDown <= TimeSpan.Zero)
            {
                return false;
            }

            TimeSpan elapsed = nowUtc - lastHealthActionUtc;
            if (elapsed >= coolDown)
            {
                return false;
            }

            double left = Math.Max(0, (coolDown - elapsed).TotalSeconds);
            reason = $"exchange health cooldown {left:F0}s";
            return true;
        }

        public static bool ShouldBlockWhileRateLimited(
            bool hostInBackoff,
            DateTime backoffUntilUtc,
            DateTime nowUtc,
            out string reason)
        {
            reason = string.Empty;
            if (!hostInBackoff || backoffUntilUtc.Year <= 1970 || nowUtc >= backoffUntilUtc)
            {
                return false;
            }

            double left = Math.Max(0, (backoffUntilUtc - nowUtc).TotalSeconds);
            reason = $"REST 429 backoff {left:F0}s";
            return true;
        }

        public static bool IsBitgetExchange(string exchangeId)
        {
            return string.Equals(exchangeId?.Trim(), "bitget", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Bitget 429 не блокирует open, если оба стакана живы (WS). 429 на других биржах
        /// по-прежнему режет пару.
        /// </summary>
        public static bool ShouldBypassBitgetBackoff(
            bool longInBackoff,
            string longExchangeId,
            bool shortInBackoff,
            string shortExchangeId,
            bool bothBooksAlive)
        {
            if (!bothBooksAlive || (!longInBackoff && !shortInBackoff))
            {
                return false;
            }

            bool nonBitgetBackoff =
                (longInBackoff && !IsBitgetExchange(longExchangeId))
                || (shortInBackoff && !IsBitgetExchange(shortExchangeId));
            if (nonBitgetBackoff)
            {
                return false;
            }

            return true;
        }

        public static DateTime MaxUtc(DateTime a, DateTime b)
        {
            return a >= b ? a : b;
        }
    }

    /// <summary>
    /// In-flight открытие: PosLong/PosShort зарегистрированы, HasOpenPosition — только после confirm.
    /// </summary>
    public static class CarryTradeOpeningInProgressLogic
    {
        public static readonly TimeSpan OpeningTimeout = TimeSpan.FromSeconds(120);

        public static bool IsOpeningInProgress(CarryTradePair pair)
        {
            return pair != null
                && pair.OpenInProgressUtc != DateTime.MinValue
                && !pair.HasOpenPosition;
        }

        public static bool BlocksNewEntry(CarryTradePair pair)
        {
            if (pair == null)
            {
                return false;
            }

            return OpenPositionConnectionPolicy.PairHasOpenLegs(pair) || IsOpeningInProgress(pair);
        }

        public static bool IsTimedOut(CarryTradePair pair, DateTime nowUtc)
        {
            return IsOpeningInProgress(pair)
                && (nowUtc - pair.OpenInProgressUtc) >= OpeningTimeout;
        }

        public static void MarkOpeningStarted(CarryTradePair pair, DateTime nowUtc)
        {
            if (pair == null)
            {
                return;
            }

            pair.OpenInProgressUtc = nowUtc;
            pair.OpenRollbackAttemptedUtc = DateTime.MinValue;
            pair.HasOpenPosition = false;
        }

        public static void ConfirmOpen(CarryTradePair pair)
        {
            if (pair == null)
            {
                return;
            }

            pair.HasOpenPosition = true;
            pair.OpenInProgressUtc = DateTime.MinValue;
        }

        public static void ClearOpeningState(CarryTradePair pair)
        {
            if (pair == null)
            {
                return;
            }

            pair.OpenInProgressUtc = DateTime.MinValue;
            pair.OpenRollbackAttemptedUtc = DateTime.MinValue;
            pair.HasOpenPosition = false;
            pair.PosLong = 0;
            pair.PosShort = 0;
            // Armed/close residual must die with ownership — иначе CSV remap
            // «с позициями» залипает после :50 close (HOME 20.07.2026).
            pair.TradingExitArmed = false;
            pair.TradingExitArmedUtc = DateTime.MinValue;
            pair.ArmedDeadlineDeferUntilUtc = DateTime.MinValue;
            pair.ClosingSinceUtc = DateTime.MinValue;
            // Следующее открытие той же монеты должно снова залогировать slippage.
            pair.SlippageLogged = false;
            pair.CloseRefLong = 0m;
            pair.CloseRefShort = 0m;
            pair.CloseSlippageLoggedLong = false;
            pair.CloseSlippageLoggedShort = false;
            pair.LastSettlementRateWaitLogUtc = DateTime.MinValue;
            pair.DepthCoverPassStreak = 0;
        }

        public static void ClearOpeningInProgressFlagsOnly(CarryTradePair pair)
        {
            if (pair == null)
            {
                return;
            }

            pair.OpenInProgressUtc = DateTime.MinValue;
            pair.HasOpenPosition = false;
        }

        public static bool ShouldRollbackOnOpeningTimeout(CarryTradePair pair, DateTime nowUtc) =>
            IsOpeningInProgress(pair) && IsTimedOut(pair, nowUtc);

        /// <summary>
        /// После ClearOpeningInProgressFlagsOnly rollback может оставить живую ногу
        /// (BICO 24.08: short Done, long Open). Sweep должен продолжаться.
        /// </summary>
        public static bool NeedsRollbackResidualSweep(CarryTradePair pair)
        {
            return pair != null && pair.OpenRollbackAttemptedUtc != DateTime.MinValue;
        }
    }

    /// <summary>
    /// Подтверждение открытия: State=Open обеих ног + совпадение объёма; mismatch → немедленный откат.
    /// </summary>
    public static class CarryTradeOpeningConfirmLogic
    {
        public static readonly TimeSpan PartialFillGracePeriod = TimeSpan.FromSeconds(60);

        public enum ConfirmStatus
        {
            Pending,
            VolumeMismatch,
            Confirmed
        }

        public static ConfirmStatus Evaluate(
            bool longFound,
            bool longIsOpen,
            decimal longOpenVolume,
            bool shortFound,
            bool shortIsOpen,
            decimal shortOpenVolume,
            decimal expectedAlignedVolume,
            out string reason)
        {
            return Evaluate(
                longFound,
                longIsOpen,
                longOpenVolume,
                shortFound,
                shortIsOpen,
                shortOpenVolume,
                expectedAlignedVolume,
                out reason,
                longHasActiveOpenOrder: false,
                shortHasActiveOpenOrder: false,
                openInProgressUtc: default,
                nowUtc: default);
        }

        public static ConfirmStatus Evaluate(
            bool longFound,
            bool longIsOpen,
            decimal longOpenVolume,
            bool shortFound,
            bool shortIsOpen,
            decimal shortOpenVolume,
            decimal expectedAlignedVolume,
            out string reason,
            bool longHasActiveOpenOrder,
            bool shortHasActiveOpenOrder,
            DateTime openInProgressUtc,
            DateTime nowUtc,
            decimal longEntryPrice = 0m,
            decimal shortEntryPrice = 0m,
            decimal longPortfolioVolume = 0m,
            decimal shortPortfolioVolume = 0m)
        {
            reason = string.Empty;

            if (!longFound || !shortFound)
            {
                reason = "позиции не найдены в journal";
                return ConfirmStatus.Pending;
            }

            if (!longIsOpen || !shortIsOpen)
            {
                reason = "ноги не в State=Open";
                return ConfirmStatus.Pending;
            }

            if (!CarryTradeVolumeValidator.OpenedLegExposureMatch(
                    longOpenVolume,
                    shortOpenVolume,
                    expectedAlignedVolume,
                    longEntryPrice,
                    shortEntryPrice,
                    longPortfolioVolume,
                    shortPortfolioVolume,
                    out string exposureReason))
            {
                if (CarryTradeOpeningRollbackLogic.ShouldDeferVolumeMismatchRollback(
                        longOpenVolume,
                        shortOpenVolume,
                        expectedAlignedVolume,
                        longHasActiveOpenOrder,
                        shortHasActiveOpenOrder,
                        openInProgressUtc,
                        nowUtc,
                        PartialFillGracePeriod,
                        out string deferReason))
                {
                    reason = deferReason;
                    return ConfirmStatus.Pending;
                }

                reason = string.IsNullOrWhiteSpace(exposureReason)
                    ? $"объём ног не совпадает (long={longOpenVolume}, short={shortOpenVolume}, " +
                      $"ожидали={expectedAlignedVolume})"
                    : exposureReason;
                return ConfirmStatus.VolumeMismatch;
            }

            return ConfirmStatus.Confirmed;
        }

        public static bool ShouldRollbackOnVolumeMismatch(ConfirmStatus status) =>
            status == ConfirmStatus.VolumeMismatch;

        public static string FormatVolumeMismatchRollbackMessage(
            string securityName,
            decimal longOpenVolume,
            decimal shortOpenVolume)
        {
            string coin = string.IsNullOrWhiteSpace(securityName) ? "PAIR" : securityName.Trim();
            return $"↩️ {coin}: объём ног разошёлся (long={longOpenVolume}, short={shortOpenVolume}) — откат";
        }
    }

    /// <summary>
    /// Откат in-flight open: объём закрытия, grace partial fill, post-rollback verify.
    /// </summary>
    public static class CarryTradeOpeningRollbackLogic
    {
        public const string OpeningTimeoutCloseSignal = "CarryTradeOpeningTimeout";
        public const string VolumeMismatchCloseSignal = "CarryTradeVolumeMismatchRollback";
        public const string ResidualSweepCloseSignal = "CarryTradeOpeningResidualSweep";

        // OsEngine OrderStateType codes (без зависимости от Entity в unit-тестах).
        public const int OrderStateActive = 2;
        public const int OrderStatePending = 3;
        public const int OrderStatePartial = 5;

        public static string ResolveCloseSignal(bool volumeMismatch) =>
            volumeMismatch ? VolumeMismatchCloseSignal : OpeningTimeoutCloseSignal;

        /// <summary>
        /// Opening-rollback не добил ногу: PNL HOLD не должен держать сироту.
        /// </summary>
        public static bool ShouldCloseRollbackResidual(
            DateTime openRollbackAttemptedUtc,
            int posLong,
            int posShort,
            bool hasOpenPosition)
        {
            if (openRollbackAttemptedUtc == DateTime.MinValue)
            {
                return false;
            }

            return hasOpenPosition || posLong > 0 || posShort > 0;
        }

        public static bool IsActiveOpenOrderState(int orderStateCode) =>
            orderStateCode == OrderStateActive
            || orderStateCode == OrderStatePending
            || orderStateCode == OrderStatePartial;

        public static bool HasActiveOpenOrder(bool positionFound, IReadOnlyList<int> openOrderStateCodes)
        {
            if (!positionFound || openOrderStateCodes == null || openOrderStateCodes.Count == 0)
            {
                return false;
            }

            for (int i = 0; i < openOrderStateCodes.Count; i++)
            {
                if (IsActiveOpenOrderState(openOrderStateCodes[i]))
                {
                    return true;
                }
            }

            return false;
        }

        public static bool ShouldDeferVolumeMismatchRollback(
            decimal longOpenVolume,
            decimal shortOpenVolume,
            decimal expectedAlignedVolume,
            bool longHasActiveOpenOrder,
            bool shortHasActiveOpenOrder,
            DateTime openInProgressUtc,
            DateTime nowUtc,
            TimeSpan gracePeriod,
            out string reason)
        {
            reason = string.Empty;

            if (longHasActiveOpenOrder || shortHasActiveOpenOrder)
            {
                reason = "ожидание исполнения open-ордера (partial fill)";
                return true;
            }

            // Экстремальный разрыв (напр. 3210 vs 166) — не ждём grace: immediate rollback.
            if (IsExtremeOpenVolumeMismatch(longOpenVolume, shortOpenVolume))
            {
                reason =
                    $"extreme volume mismatch long={longOpenVolume} short={shortOpenVolume} " +
                    $"(ratio>{ExtremeOpenVolumeMismatchRatio:F1}x) — без grace";
                return false;
            }

            if (openInProgressUtc == default || nowUtc == default || gracePeriod <= TimeSpan.Zero)
            {
                return false;
            }

            TimeSpan elapsed = nowUtc - openInProgressUtc;
            if (elapsed < gracePeriod && expectedAlignedVolume > 0)
            {
                if (longOpenVolume != shortOpenVolume)
                {
                    reason =
                        $"ожидание выравнивания объёма ног (grace {gracePeriod.TotalSeconds:F0}s, " +
                        $"elapsed={elapsed.TotalSeconds:F0}s, long={longOpenVolume}, short={shortOpenVolume})";
                    return true;
                }

                if (longOpenVolume < expectedAlignedVolume || shortOpenVolume < expectedAlignedVolume)
                {
                    reason =
                        $"ожидание дозаполнения ног (grace {gracePeriod.TotalSeconds:F0}s, elapsed={elapsed.TotalSeconds:F0}s)";
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Ratio max/min объёмов ног выше порога (или одна нога = 0 при другой &gt; 0).
        /// </summary>
        public const decimal ExtremeOpenVolumeMismatchRatio = 2m;

        public static bool IsExtremeOpenVolumeMismatch(
            decimal longOpenVolume,
            decimal shortOpenVolume,
            decimal maxRatio = ExtremeOpenVolumeMismatchRatio)
        {
            if (maxRatio < 1m)
            {
                maxRatio = 1m;
            }

            decimal longAbs = Math.Abs(longOpenVolume);
            decimal shortAbs = Math.Abs(shortOpenVolume);
            if (longAbs <= 0m || shortAbs <= 0m)
            {
                return longAbs != shortAbs;
            }

            decimal max = Math.Max(longAbs, shortAbs);
            decimal min = Math.Min(longAbs, shortAbs);
            return max > min * maxRatio;
        }

        /// <summary>
        /// True после фактического submit Best-PNL-with-open входа на данный settlement.
        /// </summary>
        public static bool IsBestPnlSettlementSlotTaken(DateTime lastOpenSettlementUtc, DateTime settlementUtc)
        {
            if (lastOpenSettlementUtc.Year <= 1970 || settlementUtc.Year <= 1970)
            {
                return false;
            }

            return lastOpenSettlementUtc.ToUniversalTime() == settlementUtc.ToUniversalTime();
        }

        /// <summary>
        /// True если для данного settlement уже открыто >= maxEntries relaxed Best-PNL-with-open входов.
        /// maxEntries&lt;=1 — прежнее поведение (ровно 1 вход в settlement). Если settlement другой/новый —
        /// счётчик неактуален (false), новый settlement стартует с чистого лимита.
        /// </summary>
        public static bool IsBestPnlSettlementSlotFull(
            DateTime lastOpenSettlementUtc,
            int openCountInSettlement,
            DateTime settlementUtc,
            int maxEntries)
        {
            if (maxEntries < 1)
            {
                maxEntries = 1;
            }

            if (!IsBestPnlSettlementSlotTaken(lastOpenSettlementUtc, settlementUtc))
            {
                return false;
            }

            return openCountInSettlement >= maxEntries;
        }

        /// <param name="protectForeignPortfolioResidual">
        /// true — на монете есть другой open comment: закрываем только journal-ногу,
        /// не max(journal, portfolio) (иначе можно срезать чужой stacked объём и перевернуть сторону).
        /// </param>
        public static decimal ResolveRollbackCloseVolume(
            decimal journalOpenVolume,
            decimal portfolioResidualVolume,
            bool protectForeignPortfolioResidual = false)
        {
            decimal journal = Math.Abs(journalOpenVolume);
            if (protectForeignPortfolioResidual)
            {
                return journal;
            }

            decimal portfolio = Math.Abs(portfolioResidualVolume);
            return Math.Max(journal, portfolio);
        }

        /// <summary>
        /// Residual flatten (CloseAtMarket / reduceOnly) запрещён, если на монете жив другой UniqueComment.
        /// </summary>
        public static bool ShouldSkipPortfolioResidualSweep(bool hasOtherOpenCommentOnCoin) =>
            hasOtherOpenCommentOnCoin;

        /// <summary>
        /// Другой open carry-comment на той же монете (TradePairs или journal legs).
        /// </summary>
        public static bool TryGetOtherOpenCommentOnCoin(
            string ownUniqueComment,
            string pairCoin,
            IEnumerable<(string UniqueComment, string Coin, bool HasOpenLegs)> pairCandidates,
            out string foreignComment)
        {
            foreignComment = null;
            if (string.IsNullOrWhiteSpace(pairCoin) || pairCandidates == null)
            {
                return false;
            }

            foreach ((string UniqueComment, string Coin, bool HasOpenLegs) candidate in pairCandidates)
            {
                if (!candidate.HasOpenLegs
                    || string.IsNullOrWhiteSpace(candidate.UniqueComment)
                    || string.IsNullOrWhiteSpace(candidate.Coin))
                {
                    continue;
                }

                if (string.Equals(candidate.UniqueComment, ownUniqueComment, StringComparison.Ordinal))
                {
                    continue;
                }

                if (!string.Equals(candidate.Coin, pairCoin, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                foreignComment = candidate.UniqueComment;
                return true;
            }

            return false;
        }

        /// <summary>
        /// Журнальные ноги на табах: carry SignalTypeOpen той же монеты, но не own UniqueComment.
        /// </summary>
        public static bool TryGetOtherOpenCommentFromLegs(
            string ownUniqueComment,
            string pairCoin,
            IEnumerable<(string SignalTypeOpen, bool IsLive)> legs,
            out string foreignComment)
        {
            foreignComment = null;
            if (string.IsNullOrWhiteSpace(pairCoin) || legs == null)
            {
                return false;
            }

            foreach ((string SignalTypeOpen, bool IsLive) leg in legs)
            {
                if (!leg.IsLive || string.IsNullOrWhiteSpace(leg.SignalTypeOpen))
                {
                    continue;
                }

                if (!CarryTradeSignalComment.IsCarryTradeOpenSignal(leg.SignalTypeOpen))
                {
                    continue;
                }

                if (CarryTradeJournalLegTabPolicy.MatchesUniqueComment(leg.SignalTypeOpen, ownUniqueComment))
                {
                    continue;
                }

                if (!CarryTradeJournalLegTabPolicy.TryParsePairCoin(leg.SignalTypeOpen, out string commentCoin)
                    || !string.Equals(commentCoin, pairCoin, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                foreignComment = leg.SignalTypeOpen;
                return true;
            }

            return false;
        }

        public static string FormatResidualSweepBlockedAlert(
            string coin,
            string foreignComment,
            bool isLong,
            decimal portfolioResidual)
        {
            string side = isLong ? "long" : "short";
            return
                $"⛔ {coin ?? "?"}: residual sweep пропущен — на монете другой open comment=" +
                $"{foreignComment ?? "?"}; portfolio≠journal ({side} port={portfolioResidual:F4})";
        }

        public static string FormatPortfolioJournalMismatchAlert(
            string coin,
            string uniqueComment,
            decimal longJournal,
            decimal shortJournal,
            decimal longPortfolio,
            decimal shortPortfolio)
        {
            return
                $"⛔ {coin ?? "?"}: portfolio≠journal comment={uniqueComment ?? "?"} " +
                $"(long j={longJournal:F4}/p={longPortfolio:F4}, short j={shortJournal:F4}/p={shortPortfolio:F4})";
        }

        public static bool IsPortfolioJournalMismatch(
            decimal longJournal,
            decimal shortJournal,
            decimal longPortfolio,
            decimal shortPortfolio,
            decimal residualTolerance = 0m)
        {
            return Math.Abs(longJournal - longPortfolio) > residualTolerance
                || Math.Abs(shortJournal - shortPortfolio) > residualTolerance;
        }

        /// <summary>
        /// Не слать portfolio≠journal, если доска одной из ног недоступна (reconnect / Security=null).
        /// Иначе p=0 ложно шумит при живой позиции на бирже.
        /// </summary>
        public static bool ShouldSkipPortfolioJournalAudit(
            bool longBoardAvailable,
            bool shortBoardAvailable) =>
            !longBoardAvailable || !shortBoardAvailable;

        /// <summary>
        /// Grace после входа: journal (State=Open) обновляется раньше PositionsOnBoard —
        /// иначе long j&gt;0 / p=0 шумит Error сразу после confirm (HOME/ALICE 20.07.2026).
        /// </summary>
        public static readonly TimeSpan PortfolioJournalAuditPostOpenGrace = TimeSpan.FromSeconds(60);

        public static bool ShouldSkipPortfolioJournalAuditPostOpen(
            DateTime entryTimeUtc,
            DateTime nowUtc)
        {
            return ShouldSkipPortfolioJournalAuditPostOpen(
                entryTimeUtc,
                nowUtc,
                PortfolioJournalAuditPostOpenGrace);
        }

        public static bool ShouldSkipPortfolioJournalAuditPostOpen(
            DateTime entryTimeUtc,
            DateTime nowUtc,
            TimeSpan grace)
        {
            if (grace <= TimeSpan.Zero)
            {
                return false;
            }

            // Нет EntryTime — fail-safe: не аудитить (как OI post-open grace).
            if (entryTimeUtc.Year <= 1970)
            {
                return true;
            }

            DateTime entry = entryTimeUtc.Kind == DateTimeKind.Utc
                ? entryTimeUtc
                : DateTime.SpecifyKind(entryTimeUtc, DateTimeKind.Utc);
            DateTime now = nowUtc.Kind == DateTimeKind.Utc
                ? nowUtc
                : DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc);

            return (now - entry) < grace;
        }

        /// <summary>
        /// Строка PositionsOnBoard относится к инструменту вкладки (bare / _LONG / _SHORT / _BOTH).
        /// </summary>
        public static bool IsBoardRowForSecurity(string securityNameCode, string securityName)
        {
            if (string.IsNullOrWhiteSpace(securityNameCode))
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(securityName))
            {
                return true;
            }

            string code = securityNameCode.Trim();
            string name = securityName.Trim();
            if (code.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (code.Equals(name + "_LONG", StringComparison.OrdinalIgnoreCase) ||
                code.Equals(name + "_SHORT", StringComparison.OrdinalIgnoreCase) ||
                code.Equals(name + "_BOTH", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        public static bool IsJournalLegFullyClosed(int? positionStateCode)
        {
            if (!positionStateCode.HasValue)
            {
                return true;
            }

            const int done = 2;
            const int openingFail = 3;
            return positionStateCode.Value == done || positionStateCode.Value == openingFail;
        }

        public static bool CanClearOpeningStateAfterRollback(
            int posLong,
            int posShort,
            bool longJournalClosed,
            bool shortJournalClosed,
            decimal longPortfolioResidual,
            decimal shortPortfolioResidual,
            decimal residualTolerance = 0m)
        {
            bool longOk = posLong <= 0 || (longJournalClosed && longPortfolioResidual <= residualTolerance);
            bool shortOk = posShort <= 0 || (shortJournalClosed && shortPortfolioResidual <= residualTolerance);
            return longOk && shortOk;
        }

        public static decimal ReadPortfolioResidualVolume(
            IReadOnlyList<PortfolioLegBoardRow> rows,
            bool isLongLeg)
        {
            return ReadPortfolioResidualVolume(rows, isLongLeg, securityName: null);
        }

        /// <summary>
        /// Остаток на доске портфеля для long/short ноги.
        /// Hedge (Binance/OKX/Bitget/Bybit): предпочитает суффикс _LONG/_SHORT (объём по Abs),
        /// игнорирует противоположную сторону; иначе signed bare/_BOTH.
        /// </summary>
        public static decimal ReadPortfolioResidualVolume(
            IReadOnlyList<PortfolioLegBoardRow> rows,
            bool isLongLeg,
            string securityName)
        {
            if (rows == null || rows.Count == 0)
            {
                return 0m;
            }

            string wantSuffix = isLongLeg ? "_LONG" : "_SHORT";
            string ignoreSuffix = isLongLeg ? "_SHORT" : "_LONG";
            decimal suffixResidual = 0m;
            decimal signedResidual = 0m;
            bool hasSuffixMatch = false;

            for (int i = 0; i < rows.Count; i++)
            {
                PortfolioLegBoardRow row = rows[i];
                if (row == null || row.ValueCurrent == 0m)
                {
                    continue;
                }

                string code = row.SecurityNameCode ?? string.Empty;
                if (!IsBoardRowForSecurity(code, securityName))
                {
                    continue;
                }

                decimal abs = Math.Abs(row.ValueCurrent);
                if (code.EndsWith(ignoreSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (code.EndsWith(wantSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    hasSuffixMatch = true;
                    if (abs > suffixResidual)
                    {
                        suffixResidual = abs;
                    }

                    continue;
                }

                // bare / _BOTH / без суффикса: знак объёма
                if (isLongLeg && row.ValueCurrent > 0m)
                {
                    if (row.ValueCurrent > signedResidual)
                    {
                        signedResidual = row.ValueCurrent;
                    }
                }
                else if (!isLongLeg && row.ValueCurrent < 0m)
                {
                    if (abs > signedResidual)
                    {
                        signedResidual = abs;
                    }
                }
            }

            if (hasSuffixMatch)
            {
                return suffixResidual;
            }

            return signedResidual;
        }
    }

    /// <summary>
    /// Flatten биржевого остатка: Close / reduceOnly по фактическому слоту.
    /// Journal + один слот — limit chase; оба слота / нет journal — CloseAtMarket.
    /// BuyAtMarket/SellAtMarket — Open-ордера (Bybit hedge reduceOnly=false) и открывают
    /// противоположную сторону на той же бирже.
    /// </summary>
    public static class CarryTradeResidualFlattenLogic
    {
        public const string ExchangeResidualFlattenSignal = "CarryTradeExchangeResidualFlatten";

        /// <summary>Journal + один слот: короткий chase, затем market. Штатный close — 90 с.</summary>
        public static readonly TimeSpan FlattenLimitChaseTimeout = TimeSpan.FromSeconds(20);

        // OsEngine PositionStateType без зависимости от Entity в unit-тестах.
        public const int StateOpening = 1;
        public const int StateDone = 2;
        public const int StateOpeningFail = 3;
        public const int StateOpen = 4;
        public const int StateClosing = 5;
        public const int StateClosingFail = 6;
        public const int StateClosingSurplus = 7;

        public struct ResidualFlattenPlan
        {
            public bool Skip;
            public bool CloseJournalReduceOnly;
            public bool CloseJournalLimitChase;
            public bool CloseSyntheticReduceOnly;
            public string Reason;
        }

        public static bool IsLiveJournalState(int stateCode) =>
            stateCode == StateOpening
            || stateCode == StateOpen
            || stateCode == StateClosing
            || stateCode == StateClosingFail
            || stateCode == StateClosingSurplus;

        public static bool JournalPositionMatchesResidualSlot(
            bool residualIsLong,
            bool positionIsBuy,
            decimal openVolume,
            int stateCode)
        {
            if (openVolume <= 0m || !IsLiveJournalState(stateCode))
            {
                return false;
            }

            return residualIsLong == positionIsBuy;
        }

        public static ResidualFlattenPlan Plan(
            bool tabConnected,
            decimal residualVolume,
            bool hasMatchingJournalPosition,
            bool bothSlotsOnSameTab = false)
        {
            var plan = new ResidualFlattenPlan();
            if (residualVolume <= 0m)
            {
                plan.Skip = true;
                plan.Reason = "no residual";
                return plan;
            }

            if (!tabConnected)
            {
                plan.Skip = true;
                plan.Reason = "offline";
                return plan;
            }

            if (ShouldUseFlattenLimitChase(
                    tabConnected,
                    residualVolume,
                    hasMatchingJournalPosition,
                    bothSlotsOnSameTab))
            {
                plan.CloseJournalReduceOnly = true;
                plan.CloseJournalLimitChase = true;
                plan.Reason = "CloseAtLimit journal chase 20s";
                return plan;
            }

            if (hasMatchingJournalPosition)
            {
                plan.CloseJournalReduceOnly = true;
                plan.Reason = "CloseAtMarket journal reduceOnly (both slots)";
                return plan;
            }

            plan.CloseSyntheticReduceOnly = true;
            plan.Reason = "CloseAtMarket synthetic reduceOnly";
            return plan;
        }

        public static bool BothSlotsHaveResidual(decimal longResidual, decimal shortResidual) =>
            longResidual > 0m && shortResidual > 0m;

        public static bool BothSlotsOnSameTab(
            decimal longResidual,
            decimal shortResidual,
            bool journalLong,
            bool journalShort) =>
            BothSlotsHaveResidual(longResidual, shortResidual) || (journalLong && journalShort);

        public static bool ShouldUseFlattenLimitChase(
            bool tabConnected,
            decimal residualVolume,
            bool hasMatchingJournalPosition,
            bool bothSlotsOnSameTab)
        {
            if (!tabConnected || residualVolume <= 0m || !hasMatchingJournalPosition)
            {
                return false;
            }

            return !bothSlotsOnSameTab;
        }

        public static decimal ResolveJournalCloseVolume(decimal residualVolume, decimal journalOpenVolume)
        {
            if (residualVolume <= 0m || journalOpenVolume <= 0m)
            {
                return 0m;
            }

            return residualVolume < journalOpenVolume ? residualVolume : journalOpenVolume;
        }

        public static decimal RemainingAfterJournalCloses(decimal residualVolume, decimal journalClosedVolume)
        {
            decimal left = residualVolume - journalClosedVolume;
            return left > 0m ? left : 0m;
        }

        public static bool NeedsSyntheticRemainder(bool tabConnected, decimal remainingAfterJournal) =>
            tabConnected && remainingAfterJournal > 0m;

        /// <summary>
        /// Bybit hedge Linear: Close + сторона против слота → reduceOnly на фактический positionIdx.
        /// Long residual: Sell Close idx=1; short residual: Buy Close idx=2.
        /// </summary>
        public static void ResolveBybitHedgeCloseSlot(
            bool residualIsLong,
            out bool closeOrderIsBuy,
            out int positionIdx,
            out bool reduceOnly)
        {
            reduceOnly = true;
            if (residualIsLong)
            {
                closeOrderIsBuy = false;
                positionIdx = 1;
            }
            else
            {
                closeOrderIsBuy = true;
                positionIdx = 2;
            }
        }
    }

    /// <summary>
    /// Аварийный flatten leftover long+short на одной вкладке (не UniqueComment).
    /// Не расширяет IsCarryTradeOpenSignal: recovery группирует по SignalTypeOpen.
    /// </summary>
    public static class CarryTradeEmergencySameExchangeFlattenLogic
    {
        public static bool IsFlattenOpenSignal(string signalTypeOpen) =>
            string.Equals(
                signalTypeOpen,
                CarryTradeResidualFlattenLogic.ExchangeResidualFlattenSignal,
                StringComparison.Ordinal);

        public static bool IsNonCarryLiveLeg(bool isLive, decimal openVolume, string signalTypeOpen)
        {
            if (!isLive || openVolume <= 0m)
            {
                return false;
            }

            return !CarryTradeSignalComment.IsCarryTradeOpenSignal(signalTypeOpen);
        }

        public static void AccumulateTabFlags(
            bool isLive,
            bool isBuy,
            decimal openVolume,
            string signalTypeOpen,
            ref bool flattenAny,
            ref bool nonCarryBuy,
            ref bool nonCarrySell)
        {
            if (isLive && IsFlattenOpenSignal(signalTypeOpen))
            {
                flattenAny = true;
            }

            if (!IsNonCarryLiveLeg(isLive, openVolume, signalTypeOpen))
            {
                return;
            }

            if (isBuy)
            {
                nonCarryBuy = true;
            }
            else
            {
                nonCarrySell = true;
            }
        }

        public static bool ShouldEmergencyFlattenTab(
            bool flattenAny,
            bool nonCarryBuy,
            bool nonCarrySell) =>
            flattenAny || (nonCarryBuy && nonCarrySell);

        public enum EmergencyJournalAction
        {
            Skip = 0,
            ExchangeReduceOnly = 1,
            LocalDeleteJournalGhost = 2
        }

        /// <summary>
        /// Board прочитан и нулевой — journal leftover фейковый, ордер на биржу не слать.
        /// Board не прочитан — не удалять journal (мог остаться слот).
        /// </summary>
        public static EmergencyJournalAction ResolveJournalAction(
            bool boardReadOk,
            decimal longBoardResidual,
            decimal shortBoardResidual,
            bool isLiveLeftover)
        {
            if (!isLiveLeftover)
            {
                return EmergencyJournalAction.Skip;
            }

            if (!boardReadOk)
            {
                return EmergencyJournalAction.Skip;
            }

            if (longBoardResidual > 0m || shortBoardResidual > 0m)
            {
                return EmergencyJournalAction.ExchangeReduceOnly;
            }

            return EmergencyJournalAction.LocalDeleteJournalGhost;
        }

        public static decimal ResolveEmergencyCloseVolume(
            decimal nonCarryJournalVolume,
            decimal boardResidual,
            bool hasOwnedCarryLegOnSameSlot)
        {
            if (nonCarryJournalVolume < 0m)
            {
                nonCarryJournalVolume = 0m;
            }

            if (boardResidual < 0m)
            {
                boardResidual = 0m;
            }

            if (hasOwnedCarryLegOnSameSlot)
            {
                return nonCarryJournalVolume;
            }

            return nonCarryJournalVolume > boardResidual ? nonCarryJournalVolume : boardResidual;
        }
    }

    public sealed class PortfolioLegBoardRow
    {
        public string SecurityNameCode { get; set; } = string.Empty;
        public decimal ValueCurrent { get; set; }
    }

    /// <summary>
    /// Recovery-пары живут отдельно от CSV и не участвуют в funding-open.
    /// </summary>
    public static class CarryTradeRecoveryOpenPolicy
    {
        public static bool CanParticipateInFundingOpen(CarryTradePair pair)
        {
            return pair != null && !pair.IsRecoveryOnly;
        }
    }

    public static class CarryTradeUniqueComment
    {
        private static long _sequence;

        public static string Build(string coin)
        {
            return Build(coin, DateTime.UtcNow);
        }

        public static string Build(string coin, DateTime momentUtc)
        {
            string safeCoin = string.IsNullOrWhiteSpace(coin) ? "PAIR" : coin.Trim();
            long seq = System.Threading.Interlocked.Increment(ref _sequence);
            return $"{safeCoin}_{momentUtc:yyyyMMdd_HHmmssfff}_{seq}";
        }
    }

    /// <summary>
    /// Ключ временного списка исключений: монета не найдена на бирже в текущей сессии OsEngine.
    /// </summary>
    public static class SessionCoinExclusionKey
    {
        public static string Build(string exchangeId, string baseCoin)
        {
            string exchange = exchangeId?.Trim().ToLowerInvariant() ?? string.Empty;
            string coin = baseCoin?.Trim().ToUpperInvariant() ?? string.Empty;
            return $"{exchange}|{coin}";
        }
    }

    /// <summary>
    /// Блокировка нового входа при непривязанных carry-ногах на вкладках.
    /// Owned/in-flight ноги активных пар (см. <see cref="FundingSignalPositionLifecycle.HasUnownedCarryLegs"/>)
    /// не считаются сиротами — иначе вторая пара в том же funding-окне ложно блокируется.
    /// </summary>
    public static class CarryTradeOrphanOpenGuard
    {
        public static bool ShouldBlockNewOpen(bool positionsOpened, bool hasUnownedCarryLegs)
        {
            return !positionsOpened && hasUnownedCarryLegs;
        }

        /// <summary>
        /// Блок только если unowned-сирота на той же монете (не глобально по всем сиротам).
        /// </summary>
        public static bool ShouldBlockNewOpenForCoin(
            string targetCoin,
            bool positionsOpened,
            bool hasUnownedCarryLegsForCoin,
            bool hasEmergencySameExchangeLeftoverForCoin = false)
        {
            if (positionsOpened || string.IsNullOrWhiteSpace(targetCoin))
            {
                return false;
            }

            return hasUnownedCarryLegsForCoin || hasEmergencySameExchangeLeftoverForCoin;
        }
    }

    /// <summary>
    /// Orphan sweep: закрывать только truly-unowned ноги; CSV-пара без state → recovery, не sweep.
    /// </summary>
    public static class CarryTradeOrphanSweepLogic
    {
        public enum OrphanSweepDisposition
        {
            SkipOwned,
            DeferRecovery,
            Sweep
        }

        public static OrphanSweepDisposition ClassifyPosition(
            string signalTypeOpen,
            int positionNumber,
            IReadOnlyCollection<CarryTradePair> pairs)
        {
            if (!CarryTradeJournalLegTabPolicy.IsCarryTradeOpenComment(signalTypeOpen))
            {
                return OrphanSweepDisposition.SkipOwned;
            }

            CarryTradePair matched = FindMatchingActivePair(signalTypeOpen, positionNumber, pairs);
            if (matched == null)
            {
                return OrphanSweepDisposition.Sweep;
            }

            if (OpenPositionConnectionPolicy.PairHasOpenLegs(matched) || matched.TradingExitArmed)
            {
                return OrphanSweepDisposition.SkipOwned;
            }

            return OrphanSweepDisposition.DeferRecovery;
        }

        public static bool IsUnownedCarryLeg(
            string signalTypeOpen,
            int positionNumber,
            IReadOnlyCollection<CarryTradePair> pairs)
        {
            return ClassifyPosition(signalTypeOpen, positionNumber, pairs) != OrphanSweepDisposition.SkipOwned;
        }

        public static bool ShouldSweepCarryLeg(
            string signalTypeOpen,
            int positionNumber,
            IReadOnlyCollection<CarryTradePair> pairs)
        {
            return ClassifyPosition(signalTypeOpen, positionNumber, pairs) == OrphanSweepDisposition.Sweep;
        }

        private static CarryTradePair FindMatchingActivePair(
            string signalTypeOpen,
            int positionNumber,
            IReadOnlyCollection<CarryTradePair> pairs)
        {
            if (pairs == null)
            {
                return null;
            }

            foreach (CarryTradePair pair in pairs)
            {
                if (pair == null || !pair.IsActive)
                {
                    continue;
                }

                if (CarryTradeJournalLegTabPolicy.MatchesPairLeg(signalTypeOpen, positionNumber, pair))
                {
                    return pair;
                }
            }

            return null;
        }
    }

    /// <summary>
    /// Защита от шторма повторных входов после OpeningFail. Если одна нога открылась, а вторую
    /// биржа отвергла (например OKX: «Максимальный объём: 0»), откат оставляет пару «без ног»,
    /// и без этой защиты бот заново входит каждые 10 с, плодя сирот. Логика чистая — тестируется.
    /// </summary>
    public static class CarryTradeReentryGuard
    {
        // Минимальная пауза между попытками входа после фейла: даёт async-открытию/откату завершиться
        // и не плодит десятки ног при отклонении биржей.
        public static readonly TimeSpan FailCooldown = TimeSpan.FromSeconds(60);

        // После стольких фейлов в одном settlement монета пропускается до следующего funding-окна.
        public const int MaxFailsPerSettlement = 2;

        /// <summary>
        /// Привязывает счётчики к текущему settlement; при смене окна обнуляет их.
        /// </summary>
        public static void RegisterAttempt(CarryTradePair pair, DateTime settlementUtc)
        {
            if (pair == null)
            {
                return;
            }

            if (pair.OpenAttemptSettlementUtc != settlementUtc)
            {
                pair.OpenAttemptSettlementUtc = settlementUtc;
                pair.OpenFailCount = 0;
                pair.ReentryBlockedUntilUtc = DateTime.MinValue;
            }
        }

        /// <summary>
        /// Регистрирует неуспех открытия (OpeningFail/откат): ставит cooldown и, при превышении лимита
        /// фейлов в окне, помечает окно пропущенным (FundingOpenWindowMissed).
        /// </summary>
        public static void RegisterFail(CarryTradePair pair, DateTime nowUtc)
        {
            if (pair == null)
            {
                return;
            }

            pair.OpenFailCount++;
            pair.ReentryBlockedUntilUtc = nowUtc + FailCooldown;

            if (pair.OpenFailCount >= MaxFailsPerSettlement)
            {
                pair.FundingOpenWindowMissed = true;
            }
        }

        /// <summary>
        /// true → вход сейчас запрещён (активен cooldown после фейла).
        /// </summary>
        public static bool IsReentryBlocked(CarryTradePair pair, DateTime nowUtc, out string reason)
        {
            reason = string.Empty;
            if (pair == null)
            {
                return false;
            }

            if (pair.ReentryBlockedUntilUtc > nowUtc)
            {
                double sec = (pair.ReentryBlockedUntilUtc - nowUtc).TotalSeconds;
                reason = $"cooldown после OpeningFail ({sec:F0}s, фейлов {pair.OpenFailCount}/{MaxFailsPerSettlement})";
                return true;
            }

            return false;
        }
    }

    /// <summary>
    /// Блоклист ноги (биржа×монета) после отказа биржи, который не лечится повтором
    /// (Bybit 110126: «sign the required agreement»). Чистая логика — unit-тесты.
    /// </summary>
    public static class CarryTradeExchangeLegBlockLogic
    {
        public static readonly TimeSpan AgreementBlockDuration = TimeSpan.FromHours(24);

        public static string NormalizeExchangeId(string exchangeId) =>
            string.IsNullOrWhiteSpace(exchangeId) ? string.Empty : exchangeId.Trim().ToLowerInvariant();

        public static string NormalizeCoin(string coin) =>
            string.IsNullOrWhiteSpace(coin) ? string.Empty : coin.Trim().ToUpperInvariant();

        public static string BuildKey(string exchangeId, string coin)
        {
            string ex = NormalizeExchangeId(exchangeId);
            string c = NormalizeCoin(coin);
            if (ex.Length == 0 || c.Length == 0)
            {
                return string.Empty;
            }

            return ex + "|" + c;
        }

        /// <summary>
        /// true если отказ биржи — «нужно подписать agreement» (Bybit 110126 и аналоги).
        /// </summary>
        public static bool IsAgreementRequiredReject(string reason)
        {
            if (string.IsNullOrWhiteSpace(reason))
            {
                return false;
            }

            if (reason.IndexOf("110126", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            if (reason.IndexOf("required agreement", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            if (reason.IndexOf("sign the required agreement", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            return false;
        }

        public static void RegisterAgreementBlock(
            IDictionary<string, DateTime> blockedUntilUtcByExCoin,
            IDictionary<string, string> reasonByExCoin,
            string exchangeId,
            string coin,
            string rejectReason,
            DateTime nowUtc)
        {
            if (blockedUntilUtcByExCoin == null)
            {
                return;
            }

            string key = BuildKey(exchangeId, coin);
            if (key.Length == 0)
            {
                return;
            }

            DateTime until = nowUtc.ToUniversalTime() + AgreementBlockDuration;
            if (blockedUntilUtcByExCoin.TryGetValue(key, out DateTime existing) &&
                existing.ToUniversalTime() > until)
            {
                until = existing.ToUniversalTime();
            }

            blockedUntilUtcByExCoin[key] = until;
            if (reasonByExCoin != null)
            {
                reasonByExCoin[key] = string.IsNullOrWhiteSpace(rejectReason)
                    ? "exchange agreement required"
                    : rejectReason.Trim();
            }
        }

        public static bool IsBlocked(
            IDictionary<string, DateTime> blockedUntilUtcByExCoin,
            IDictionary<string, string> reasonByExCoin,
            string exchangeId,
            string coin,
            DateTime nowUtc,
            out string reason)
        {
            reason = string.Empty;
            if (blockedUntilUtcByExCoin == null || blockedUntilUtcByExCoin.Count == 0)
            {
                return false;
            }

            string key = BuildKey(exchangeId, coin);
            if (key.Length == 0 ||
                !blockedUntilUtcByExCoin.TryGetValue(key, out DateTime until))
            {
                return false;
            }

            if (until.ToUniversalTime() <= nowUtc.ToUniversalTime())
            {
                blockedUntilUtcByExCoin.Remove(key);
                reasonByExCoin?.Remove(key);
                return false;
            }

            string detail = null;
            reasonByExCoin?.TryGetValue(key, out detail);
            double hoursLeft = (until.ToUniversalTime() - nowUtc.ToUniversalTime()).TotalHours;
            reason = string.IsNullOrWhiteSpace(detail)
                ? $"exchange-block {NormalizeExchangeId(exchangeId)} ({hoursLeft:F1}h left)"
                : $"exchange-block {NormalizeExchangeId(exchangeId)}: {detail} ({hoursLeft:F1}h left)";
            return true;
        }

        public static bool IsPairBlocked(
            IDictionary<string, DateTime> blockedUntilUtcByExCoin,
            IDictionary<string, string> reasonByExCoin,
            string longExchangeId,
            string shortExchangeId,
            string coin,
            DateTime nowUtc,
            out string reason)
        {
            if (IsBlocked(blockedUntilUtcByExCoin, reasonByExCoin, longExchangeId, coin, nowUtc, out reason))
            {
                return true;
            }

            if (IsBlocked(blockedUntilUtcByExCoin, reasonByExCoin, shortExchangeId, coin, nowUtc, out reason))
            {
                return true;
            }

            reason = string.Empty;
            return false;
        }

        public static void Prune(
            IDictionary<string, DateTime> blockedUntilUtcByExCoin,
            IDictionary<string, string> reasonByExCoin,
            DateTime nowUtc)
        {
            if (blockedUntilUtcByExCoin == null || blockedUntilUtcByExCoin.Count == 0)
            {
                return;
            }

            DateTime now = nowUtc.ToUniversalTime();
            var stale = new List<string>();
            foreach (var kv in blockedUntilUtcByExCoin)
            {
                if (kv.Value.ToUniversalTime() <= now)
                {
                    stale.Add(kv.Key);
                }
            }

            for (int i = 0; i < stale.Count; i++)
            {
                blockedUntilUtcByExCoin.Remove(stale[i]);
                reasonByExCoin?.Remove(stale[i]);
            }
        }
    }

    /// <summary>
    /// Лимит повторных входов в монету после успешного/любого закрытия пары:
    /// cooldown N минут + max K входов за скользящие 24ч UTC.
    /// Отдельно от <see cref="CarryTradeReentryGuard"/> (тот — только OpeningFail).
    /// </summary>
    public static class CarryTradeCoinCloseReentryLogic
    {
        public static readonly TimeSpan EntryWindow = TimeSpan.FromHours(24);
        /// <summary>После OI cascade / opening-rollback residual — блок монеты 24ч (не 90 мин cooldown).</summary>
        public const int IncidentBlockMinutes = 24 * 60;

        public static string NormalizeCoin(string coin) =>
            string.IsNullOrWhiteSpace(coin) ? string.Empty : coin.Trim().ToUpperInvariant();

        public static void Prune(
            IDictionary<string, DateTime> lastCloseUtcByCoin,
            IDictionary<string, List<DateTime>> openTimesUtcByCoin,
            DateTime nowUtc)
        {
            if (lastCloseUtcByCoin != null)
            {
                var staleCloses = new List<string>();
                foreach (var kv in lastCloseUtcByCoin)
                {
                    // kv.Value = blocked-until (не TimeClose). Prune 48ч после until, чтобы map не рос.
                    if ((nowUtc.ToUniversalTime() - kv.Value.ToUniversalTime()).TotalHours > 48)
                    {
                        staleCloses.Add(kv.Key);
                    }
                }

                for (int i = 0; i < staleCloses.Count; i++)
                {
                    lastCloseUtcByCoin.Remove(staleCloses[i]);
                }
            }

            if (openTimesUtcByCoin == null)
            {
                return;
            }

            DateTime cutoff = nowUtc.ToUniversalTime() - EntryWindow;
            var emptyCoins = new List<string>();
            foreach (var kv in openTimesUtcByCoin)
            {
                List<DateTime> times = kv.Value;
                if (times == null)
                {
                    emptyCoins.Add(kv.Key);
                    continue;
                }

                times.RemoveAll(t => t.ToUniversalTime() < cutoff);
                if (times.Count == 0)
                {
                    emptyCoins.Add(kv.Key);
                }
            }

            for (int i = 0; i < emptyCoins.Count; i++)
            {
                openTimesUtcByCoin.Remove(emptyCoins[i]);
            }
        }

        public static bool IsIncidentCloseReason(string closeReason)
        {
            if (string.IsNullOrWhiteSpace(closeReason))
            {
                return false;
            }

            if (CarryTradeTradeHistoryArchiveLogic.IsOiCascadeDetail(closeReason))
            {
                return true;
            }

            return closeReason.IndexOf("opening rollback residual", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static int ResolveCloseCooldownMinutes(
            int defaultCooldownMinutes,
            string closeReason,
            bool incidentFlag)
        {
            int minutes = defaultCooldownMinutes;
            if (incidentFlag || IsIncidentCloseReason(closeReason))
            {
                minutes = Math.Max(minutes, IncidentBlockMinutes);
            }

            return minutes;
        }

        public static void RegisterClose(
            IDictionary<string, DateTime> lastCloseUtcByCoin,
            string coin,
            DateTime nowUtc,
            int cooldownMinutes)
        {
            if (lastCloseUtcByCoin == null || cooldownMinutes <= 0)
            {
                return;
            }

            string key = NormalizeCoin(coin);
            if (string.IsNullOrEmpty(key))
            {
                return;
            }

            DateTime until = nowUtc.ToUniversalTime().AddMinutes(cooldownMinutes);
            if (!lastCloseUtcByCoin.TryGetValue(key, out DateTime existing) ||
                until > existing.ToUniversalTime())
            {
                lastCloseUtcByCoin[key] = until;
            }
        }

        public static void RegisterOpen(
            IDictionary<string, List<DateTime>> openTimesUtcByCoin,
            string coin,
            DateTime openUtc)
        {
            if (openTimesUtcByCoin == null)
            {
                return;
            }

            string key = NormalizeCoin(coin);
            if (string.IsNullOrEmpty(key))
            {
                return;
            }

            if (!openTimesUtcByCoin.TryGetValue(key, out List<DateTime> times) || times == null)
            {
                times = new List<DateTime>();
                openTimesUtcByCoin[key] = times;
            }

            times.Add(openUtc.ToUniversalTime());
        }

        public static bool IsBlocked(
            IDictionary<string, DateTime> lastCloseUtcByCoin,
            IDictionary<string, List<DateTime>> openTimesUtcByCoin,
            string coin,
            DateTime nowUtc,
            int cooldownMinutes,
            int maxEntriesPer24h,
            out string reason)
        {
            reason = string.Empty;
            string key = NormalizeCoin(coin);
            if (string.IsNullOrEmpty(key))
            {
                return false;
            }

            DateTime now = nowUtc.ToUniversalTime();

            if (lastCloseUtcByCoin != null &&
                lastCloseUtcByCoin.TryGetValue(key, out DateTime blockedUntil))
            {
                DateTime until = blockedUntil.ToUniversalTime();
                if (until > now)
                {
                    double left = (until - now).TotalMinutes;
                    reason = $"coin cooldown после close ({left:F0} мин)";
                    return true;
                }
            }

            if (maxEntriesPer24h > 0 && openTimesUtcByCoin != null)
            {
                int count = 0;
                if (openTimesUtcByCoin.TryGetValue(key, out List<DateTime> times) && times != null)
                {
                    DateTime cutoff = now - EntryWindow;
                    for (int i = 0; i < times.Count; i++)
                    {
                        if (times[i].ToUniversalTime() >= cutoff)
                        {
                            count++;
                        }
                    }
                }

                if (count >= maxEntriesPer24h)
                {
                    reason = $"лимит входов в монету {count}/{maxEntriesPer24h} за 24ч";
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// Pre-check объёма каждой ноги до выставления ордеров: если объём округляется до 0 или ниже
    /// минимального лота биржи, ордер всё равно будет отвергнут («Максимальный объём: 0») — лучше
    /// не открывать пару вовсе. Логика чистая — тестируется.
    /// </summary>
    public static class CarryTradeVolumeValidator
    {
        public static decimal NormalizeToSecurityStep(decimal volume, decimal volumeStep, int decimalsVolume)
        {
            if (volume <= 0)
            {
                return volume;
            }

            if (volumeStep > 0)
            {
                volume = Math.Floor(volume / volumeStep) * volumeStep;
            }

            if (decimalsVolume >= 0)
            {
                volume = Math.Round(volume, decimalsVolume, MidpointRounding.ToZero);
            }

            return volume;
        }

        /// <summary>
        /// Округление объёма по правилам одной ноги (VolumeStep + DecimalsVolume).
        /// </summary>
        public static decimal RoundVolumeForLeg(
            decimal volume,
            decimal volumeStep,
            int decimalsVolume)
        {
            return NormalizeToSecurityStep(volume, volumeStep, decimalsVolume);
        }

        /// <summary>
        /// Проверяет, что после независимого округления по правилам каждой биржи объёмы совпадают.
        /// </summary>
        public static bool LegVolumesMatchAfterRounding(
            decimal volume,
            decimal longVolumeStep,
            int longDecimalsVolume,
            decimal shortVolumeStep,
            int shortDecimalsVolume,
            out decimal longRounded,
            out decimal shortRounded)
        {
            longRounded = RoundVolumeForLeg(volume, longVolumeStep, longDecimalsVolume);
            shortRounded = RoundVolumeForLeg(volume, shortVolumeStep, shortDecimalsVolume);
            return longRounded > 0 && longRounded == shortRounded;
        }

        /// <summary>
        /// Подбирает общий объём carry-пары: итеративное floor по обеим ногам до фиксированной точки,
        /// затем контроль совпадения независимого округления long/short.
        /// </summary>
        public static bool TryAlignPairVolume(
            decimal rawVolume,
            decimal longVolumeStep,
            int longDecimalsVolume,
            decimal shortVolumeStep,
            int shortDecimalsVolume,
            out decimal alignedVolume,
            out string reason)
        {
            alignedVolume = 0m;
            reason = string.Empty;

            if (rawVolume <= 0)
            {
                reason = "объём ≤ 0";
                return false;
            }

            decimal volume = rawVolume;
            for (int i = 0; i < 16; i++)
            {
                decimal next = RoundVolumeForLeg(volume, longVolumeStep, longDecimalsVolume);
                next = RoundVolumeForLeg(next, shortVolumeStep, shortDecimalsVolume);
                if (next <= 0)
                {
                    reason =
                        $"объём {rawVolume} не выравнивается под обе ноги " +
                        $"(long step={longVolumeStep}, short step={shortVolumeStep})";
                    return false;
                }

                if (next == volume)
                {
                    break;
                }

                volume = next;
            }

            if (!LegVolumesMatchAfterRounding(
                    volume,
                    longVolumeStep,
                    longDecimalsVolume,
                    shortVolumeStep,
                    shortDecimalsVolume,
                    out decimal longRounded,
                    out decimal shortRounded))
            {
                reason =
                    $"объём ног не совпадает после округления " +
                    $"(raw={rawVolume}, long={longRounded}, short={shortRounded}, " +
                    $"steps {longVolumeStep}/{shortVolumeStep})";
                return false;
            }

            alignedVolume = longRounded;
            return alignedVolume > 0;
        }

        /// <summary>
        /// Нормализует объём под lot size обеих ног; возвращает общий объём, приемлемый для long и short.
        /// </summary>
        public static decimal NormalizeVolumeForBothLegs(
            decimal volume,
            decimal longVolumeStep,
            int longDecimalsVolume,
            decimal shortVolumeStep,
            int shortDecimalsVolume,
            out string reason)
        {
            reason = string.Empty;

            if (TryAlignPairVolume(
                    volume,
                    longVolumeStep,
                    longDecimalsVolume,
                    shortVolumeStep,
                    shortDecimalsVolume,
                    out decimal aligned,
                    out reason))
            {
                return aligned;
            }

            return 0m;
        }

        /// <summary>Допуск notional USDT при post-fill confirm (ANKR-like partial fill).</summary>
        public const decimal OpenedLegNotionalToleranceFraction = 0.02m;

        /// <summary>Минимальный допуск notional USDT независимо от доли.</summary>
        public const decimal MinOpenedLegNotionalToleranceUsdt = 0.50m;

        /// <summary>Допуск journal vs portfolio board по объёму контрактов.</summary>
        public const decimal JournalPortfolioVolumeToleranceFraction = 0.01m;

        public static decimal CalculateLegNotional(decimal volume, decimal price)
        {
            if (volume <= 0 || price <= 0)
            {
                return 0m;
            }

            return volume * price;
        }

        public static decimal ResolveNotionalToleranceUsdt(
            decimal longNotional,
            decimal shortNotional,
            decimal toleranceFraction = OpenedLegNotionalToleranceFraction,
            decimal minToleranceUsdt = MinOpenedLegNotionalToleranceUsdt)
        {
            decimal avg = (longNotional + shortNotional) / 2m;
            if (avg <= 0)
            {
                return minToleranceUsdt;
            }

            return Math.Max(minToleranceUsdt, avg * toleranceFraction);
        }

        public static bool OpenedLegNotionalMatch(
            decimal longOpenVolume,
            decimal shortOpenVolume,
            decimal longEntryPrice,
            decimal shortEntryPrice,
            decimal toleranceFraction = OpenedLegNotionalToleranceFraction,
            decimal minToleranceUsdt = MinOpenedLegNotionalToleranceUsdt)
        {
            decimal longNotional = CalculateLegNotional(longOpenVolume, longEntryPrice);
            decimal shortNotional = CalculateLegNotional(shortOpenVolume, shortEntryPrice);
            if (longNotional <= 0 || shortNotional <= 0)
            {
                return true;
            }

            decimal tolerance = ResolveNotionalToleranceUsdt(
                longNotional,
                shortNotional,
                toleranceFraction,
                minToleranceUsdt);
            return Math.Abs(longNotional - shortNotional) <= tolerance;
        }

        public static bool JournalVolumeMatchesPortfolio(
            decimal journalVolume,
            decimal portfolioVolume,
            decimal toleranceFraction = JournalPortfolioVolumeToleranceFraction)
        {
            if (portfolioVolume <= 0)
            {
                return true;
            }

            if (journalVolume <= 0)
            {
                return false;
            }

            decimal tolerance = Math.Max(1m, journalVolume * toleranceFraction);
            return Math.Abs(journalVolume - portfolioVolume) <= tolerance;
        }

        /// <summary>
        /// Post-fill: contract count + notional USDT + journal vs portfolio board.
        /// </summary>
        public static bool OpenedLegExposureMatch(
            decimal longOpenVolume,
            decimal shortOpenVolume,
            decimal expectedAlignedVolume,
            decimal longEntryPrice,
            decimal shortEntryPrice,
            decimal longPortfolioVolume,
            decimal shortPortfolioVolume,
            out string mismatchReason)
        {
            mismatchReason = string.Empty;

            if (!OpenedLegVolumesMatch(longOpenVolume, shortOpenVolume, expectedAlignedVolume))
            {
                mismatchReason =
                    $"объём контрактов не совпадает (long={longOpenVolume}, short={shortOpenVolume}, " +
                    $"ожидали={expectedAlignedVolume})";
                return false;
            }

            if (longEntryPrice > 0
                && shortEntryPrice > 0
                && !OpenedLegNotionalMatch(
                    longOpenVolume,
                    shortOpenVolume,
                    longEntryPrice,
                    shortEntryPrice))
            {
                decimal longNotional = CalculateLegNotional(longOpenVolume, longEntryPrice);
                decimal shortNotional = CalculateLegNotional(shortOpenVolume, shortEntryPrice);
                mismatchReason =
                    $"notional USDT не совпадает (long={longNotional:F2}, short={shortNotional:F2})";
                return false;
            }

            if (!JournalVolumeMatchesPortfolio(longOpenVolume, longPortfolioVolume))
            {
                mismatchReason =
                    $"long journal≠portfolio (journal={longOpenVolume}, portfolio={longPortfolioVolume})";
                return false;
            }

            if (!JournalVolumeMatchesPortfolio(shortOpenVolume, shortPortfolioVolume))
            {
                mismatchReason =
                    $"short journal≠portfolio (journal={shortOpenVolume}, portfolio={shortPortfolioVolume})";
                return false;
            }

            return true;
        }

        /// <summary>
        /// Контроль фактических объёмов открытых ног в journal (после исполнения ордеров).
        /// </summary>
        public static bool OpenedLegVolumesMatch(
            decimal longOpenVolume,
            decimal shortOpenVolume,
            decimal expectedAlignedVolume)
        {
            if (longOpenVolume <= 0 || shortOpenVolume <= 0)
            {
                return false;
            }

            if (longOpenVolume != shortOpenVolume)
            {
                return false;
            }

            return expectedAlignedVolume <= 0 || longOpenVolume == expectedAlignedVolume;
        }

        public static bool LegAcceptsVolume(
            decimal volume,
            int decimalsVolume,
            decimal minTradeAmount,
            bool minInContractCurrency,
            decimal price,
            out string reason,
            decimal volumeStep = 0m)
        {
            reason = string.Empty;

            if (volume <= 0)
            {
                reason = "объём ≤ 0";
                return false;
            }

            if (volumeStep > 0)
            {
                volume = Math.Floor(volume / volumeStep) * volumeStep;
            }

            decimal rounded = decimalsVolume >= 0
                ? Math.Round(volume, decimalsVolume, MidpointRounding.ToZero)
                : volume;

            if (rounded <= 0)
            {
                reason = $"объём {volume} округляется до 0 (decimals={decimalsVolume})";
                return false;
            }

            if (minTradeAmount > 0)
            {
                if (minInContractCurrency)
                {
                    if (price > 0)
                    {
                        decimal notional = rounded * price;
                        if (notional < minTradeAmount)
                        {
                            reason = $"notional {notional:F4} < min {minTradeAmount} (валюта контракта)";
                            return false;
                        }
                    }
                }
                else if (rounded < minTradeAmount)
                {
                    reason = $"объём {rounded} < min {minTradeAmount} контрактов";
                    return false;
                }
            }

            return true;
        }
    }

    public class CarryTradePair
    {
        public string SecurityName { get; set; } = string.Empty;
        public int LongExIdx { get; set; }
        public int ShortExIdx { get; set; }
        public string LongExName { get; set; } = string.Empty;
        public string ShortExName { get; set; } = string.Empty;
        public decimal FundingLong { get; set; }
        public decimal FundingShort { get; set; }
        public decimal EstimatedPnl { get; set; }
        /// <summary>Snapshot forecast PNL% at open (для TradeHistory; не затирать CSV reload).</summary>
        public decimal EntryForecastPnlPct { get; set; }
        public bool IsActive { get; set; }
        public bool HasOpenPosition { get; set; }
        public decimal EntryPriceLong { get; set; }
        public decimal EntryPriceShort { get; set; }

        // Realized-slippage лог (факт исполнения vs опорная ask/bid) пишется один раз на пару
        // при подтверждении открытия обеих ног. Сбрасывается в ClearOpeningState.
        public bool SlippageLogged { get; set; }

        // Close-slippage: опорный touch, зафиксированный в момент старта закрытия пары
        // (long закрывается продажей → best bid; short закрывается покупкой → best ask).
        // Факт исполнения (ClosePrice) сравнивается с ним в OnPositionClosed. Логируется
        // один раз на ногу; всё сбрасывается в ClearOpeningState перед новым циклом.
        public decimal CloseRefLong { get; set; }
        public decimal CloseRefShort { get; set; }
        public bool CloseSlippageLoggedLong { get; set; }
        public bool CloseSlippageLoggedShort { get; set; }

        // Троттлинг диагностики «settled rate не получен»: не спамить каждый poll,
        // пока ждём settled rate ноги (или до fallback). Runtime-only.
        public DateTime LastSettlementRateWaitLogUtc { get; set; }

        // Объём (qty) в монетах, зафиксированный при открытии. Нужен боту-наследнику
        // FundingSignalCarryTradePNLBot для расчёта PNL_trading при закрытии (в т.ч. в paper-режиме,
        // где реальных позиций на вкладках нет). Одинаков для обеих ног.
        public decimal OpenVolume { get; set; }
        public DateTime EntryTime { get; set; }
        public int PosLong { get; set; }
        public int PosShort { get; set; }
        public DateTime NextFundingTimeLong { get; set; }
        public DateTime NextFundingTimeShort { get; set; }
        public DateTime TargetFundingUtc { get; set; }
        public bool FundingOpenWindowMissed { get; set; }

        // Runtime-only (FundingSignalCarryTradePNLBot v1.1): двухфазный выход — сначала PNL_funding
        // после settlement, затем (если PNL_funding < 0) охота за PNL_trading > 0.
        public bool TradingExitArmed { get; set; }
        public DateTime TradingExitArmedUtc { get; set; }
        public DateTime LastProcessedSettlementUtc { get; set; }
        public DateTime LastSettlementReportUtc { get; set; }

        // Runtime-only: после defer :50 — не повторять deadline-close до следующего :N UTC.
        public DateTime ArmedDeadlineDeferUntilUtc { get; set; }

        // Runtime-only (PNL-бот): учёт модельного funding cash-flow по settlement + CSV ledger.
        public decimal LastSettlementFundingLongUsdt { get; set; }
        public decimal LastSettlementFundingShortUsdt { get; set; }
        public decimal LastSettlementFundingNetUsdt { get; set; }
        public decimal AccumulatedFundingLongUsdt { get; set; }
        public decimal AccumulatedFundingShortUsdt { get; set; }
        public decimal AccumulatedFundingNetUsdt { get; set; }
        public int FundingSettlementCount { get; set; }

        // Runtime-only (не сериализуется в SaveStr): отслеживание зависшего закрытия и алерта о сироте.
        public DateTime ClosingSinceUtc { get; set; }
        public bool OrphanAlerted { get; set; }

        // Runtime-only: защита от шторма повторных входов после OpeningFail (одна нога открылась,
        // вторую биржа отвергла → откат → пара снова «без ног» → повторный вход каждые 10 с).
        // Счётчики привязаны к конкретному settlement (OpenAttemptSettlementUtc); при смене окна сбрасываются.
        public DateTime OpenAttemptSettlementUtc { get; set; }
        public int OpenFailCount { get; set; }
        public DateTime ReentryBlockedUntilUtc { get; set; }

        public string UniqueComment { get; set; } = string.Empty;

        // Runtime-only: причина инициированного закрытия (для TradeHistory / PNL Report).
        public string LastCloseReason { get; set; } = string.Empty;

        // Runtime-only: in-flight open до State=Open обеих ног (не в SaveStr).
        public DateTime OpenInProgressUtc { get; set; }

        // Runtime-only: откат уже отправлен — следующие poll только verify/sweep, не повторный mismatch-откат.
        public DateTime OpenRollbackAttemptedUtc { get; set; }

        // Runtime-only: journal-recovery без CSV-строки; не участвует в funding-open.
        public bool IsRecoveryOnly { get; set; }
        public int OpenPriorityScore { get; set; }
        public string OpenPriorityTier { get; set; } = string.Empty;
        public decimal PriceLegSpreadPct { get; set; }
        public bool HasBookLiquidity { get; set; }
        public int PnlPriorityScore { get; set; }
        public int SpreadPriorityScore { get; set; }
        public int LiquidityPriorityScore { get; set; }

        // Из scanner CSV: min(OI_usdt/volume24h) по ногам пары.
        public decimal LiquidityScore { get; set; }

        // Метрики L/S и OI с scanner CSV (по leg_long / leg_short до live swap).
        public decimal OiChange24hPctLong { get; set; }
        public decimal LsRatioAccountsLong { get; set; }
        public decimal LsRatioTopLong { get; set; }
        public decimal OiChange24hPctShort { get; set; }
        public decimal LsRatioAccountsShort { get; set; }
        public decimal LsRatioTopShort { get; set; }
        /// <summary>L/S accounts short на момент входа (snapshot для TradeHistory).</summary>
        public decimal EntryLsAccountsShort { get; set; }
        public bool IsTradFiEntry { get; set; }
        public bool IsBestPnlEntry { get; set; }
        /// <summary>Runtime: с какого момента TradFi-нога без стакана/offline (halt force-close).</summary>
        public DateTime TradFiHaltSinceUtc { get; set; }

        // Runtime-only (PNL OI cascade exit): live ΔOI (entry-anchored если EntryOi задан).
        public DateTime LastOiCascadeSampleUtc { get; set; }
        public bool OiChangeLookbackLongKnown { get; set; }
        public bool OiChangeLookbackShortKnown { get; set; }
        public decimal OiChangeLookbackPctLong { get; set; }
        public decimal OiChangeLookbackPctShort { get; set; }
        /// <summary>OI USDT long на момент входа (якорь cascade exit). 0 = неизвестно → rolling lookback.</summary>
        public decimal EntryOiUsdtLong { get; set; }
        /// <summary>OI USDT short на момент входа. 0 = неизвестно → rolling lookback.</summary>
        public decimal EntryOiUsdtShort { get; set; }
        /// <summary>true если OiChangeLookback* посчитаны от EntryOi (не rolling).</summary>
        public bool OiChangeFromEntryBaseline { get; set; }

        /// <summary>
        /// Runtime: сколько poll подряд depth-gate cover ≥ k (сброс при fail / ClearOpeningState).
        /// </summary>
        public int DepthCoverPassStreak { get; set; }

        /// <summary>
        /// Runtime: close по OI cascade / opening-rollback residual → 24h coin block.
        /// Не сериализуется; не сбрасывать в ClearOpeningState до RegisterClose.
        /// </summary>
        public bool IncidentReentryBlock { get; set; }

        public string SaveStr() => string.Join("%",
            SecurityName, LongExIdx, ShortExIdx, LongExName, ShortExName,
            FundingLong, FundingShort, EstimatedPnl,
            IsActive, HasOpenPosition, EntryPriceLong, EntryPriceShort,
            EntryTime.Ticks, PosLong, PosShort, NextFundingTimeLong.Ticks, NextFundingTimeShort.Ticks, UniqueComment, OpenVolume);
    }

    /// <summary>
    /// Режимы Regime executor'а: Off / On / OnlyClose (только закрытие открытых позиций).
    /// </summary>
    public static class CarryTradeRegimeLogic
    {
        public const string Off = "Off";
        public const string On = "On";
        public const string OnlyClose = "OnlyClose";

        public static readonly string[] All = { Off, On, OnlyClose };

        public static bool IsMonitoringActive(string regime) =>
            string.Equals(regime, On, StringComparison.OrdinalIgnoreCase)
            || string.Equals(regime, OnlyClose, StringComparison.OrdinalIgnoreCase);

        public static bool IsOnlyClose(string regime) =>
            string.Equals(regime, OnlyClose, StringComparison.OrdinalIgnoreCase);

        public static bool CanOpenPositions(string regime) =>
            string.Equals(regime, On, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Плановый refresh screener (листинг/делистинг, TryReLoadTabs) сдвигает строки grid:
    /// journal остаётся на BotTabSimple, но connector строки меняется — закрытие уходит не на ту монету.
    /// </summary>
    public static class CarryTradeScreenerRefreshPolicy
    {
        public enum RefreshMode
        {
            /// <summary>Полный цикл: ReloadSecurities, merge, TryReLoadTabs с удалением «мёртвых» вкладок.</summary>
            Full,
            /// <summary>Open carry-ноги: pin securities вкладок с позициями, TryReLoadTabs add-only.</summary>
            SafeWithOpenLegs
        }

        public static RefreshMode GetRefreshMode(bool hasOpenCarryLegs)
        {
            return hasOpenCarryLegs ? RefreshMode.SafeWithOpenLegs : RefreshMode.Full;
        }

        public static bool UsesAddOnlyTabReload(RefreshMode mode) =>
            mode == RefreshMode.SafeWithOpenLegs;

        public static bool ShouldClearSessionExclusions(RefreshMode mode) =>
            mode == RefreshMode.Full;

        public static bool CanRunScheduledRefresh(bool hasOpenCarryLegs) => true;

        public static bool TryCanRunScheduledRefresh(bool hasOpenCarryLegs, out string blockReason)
        {
            blockReason = hasOpenCarryLegs
                ? "safe mode: pin open-leg securities, add-only TryReLoadTabs"
                : string.Empty;
            return true;
        }
    }

    /// <summary>
    /// Вкладки с открытыми carry-ногами в journal нельзя отключать (EventsIsOn=false):
    /// иначе бот теряет управление позицией («сироты»), даже если GetTabOrFind указывает на другую вкладку.
    /// </summary>
    public static class CarryTradeJournalLegTabPolicy
    {
        public static bool IsCarryTradeOpenComment(string signalTypeOpen)
        {
            return CarryTradeSignalComment.IsCarryTradeOpenSignal(signalTypeOpen);
        }

        /// <summary>
        /// Монета арбитражной пары из комментария открытия (COIN_yyyyMMdd_HHmmssfff_SEQ).
        /// </summary>
        public static bool TryParsePairCoin(string signalTypeOpen, out string coin)
        {
            return CarryTradePositionRecoveryLogic.TryParseCoinFromComment(signalTypeOpen, out coin);
        }

        public static bool MatchesUniqueComment(string signalTypeOpen, string uniqueComment)
        {
            return !string.IsNullOrEmpty(uniqueComment)
                && string.Equals(signalTypeOpen, uniqueComment, StringComparison.Ordinal);
        }

        public static bool MatchesPairCoin(string pairCoin, string signalTypeOpen)
        {
            if (string.IsNullOrWhiteSpace(pairCoin)
                || !TryParsePairCoin(signalTypeOpen, out string commentCoin))
            {
                return false;
            }

            return string.Equals(pairCoin, commentCoin, StringComparison.OrdinalIgnoreCase);
        }

        public static string FormatLegBinding(string signalTypeOpen, int positionNumber)
        {
            string coin = TryParsePairCoin(signalTypeOpen, out string parsed) ? parsed : "?";
            return $"{coin}#{positionNumber}";
        }

        public static bool MatchesPairLeg(string signalTypeOpen, int positionNumber, CarryTradePair pair)
        {
            if (pair == null)
            {
                return false;
            }

            if (MatchesUniqueComment(signalTypeOpen, pair.UniqueComment))
            {
                return true;
            }

            // UniqueComment задан — не матчить чужие сделки той же монеты (GWEI archive
            // подхватывал ClosePrice старого GWEI Sell при includeDone=true).
            if (string.IsNullOrWhiteSpace(pair.UniqueComment)
                && MatchesPairCoin(pair.SecurityName, signalTypeOpen))
            {
                return true;
            }

            return (pair.PosLong > 0 && positionNumber == pair.PosLong)
                || (pair.PosShort > 0 && positionNumber == pair.PosShort);
        }
    }

    public static class OpenPositionConnectionPolicy
    {
        public static bool PairHasOpenLegs(CarryTradePair pair)
        {
            return pair != null && (pair.HasOpenPosition || pair.PosLong > 0 || pair.PosShort > 0);
        }

        /// <summary>
        /// Armed-режим PNL-бота: ноги нельзя отключать тирингом, даже если флаги позиции рассинхронизированы.
        /// </summary>
        public static bool RequiresLegPreservationForConnection(CarryTradePair pair)
        {
            return PairHasOpenLegs(pair) || (pair?.TradingExitArmed ?? false);
        }

        public static bool RequiresLegPreservation(SignalBotState state, bool positionsOpened)
        {
            return positionsOpened ||
                   state == SignalBotState.PositionsOpen ||
                   state == SignalBotState.Closing;
        }

        /// <summary>
        /// Переносит состояние открытой позиции со старого объекта пары на новый (после CSV reload).
        /// Без этого OrphanSweep не опознает позиции как "свои" и закроет их.
        /// </summary>
        public static void CarryOverPositionState(CarryTradePair source, CarryTradePair target)
        {
            if (source == null || target == null) return;
            if (!PairHasOpenLegs(source) && !source.TradingExitArmed) return;

            target.HasOpenPosition = source.HasOpenPosition;
            target.PosLong = source.PosLong;
            target.PosShort = source.PosShort;
            target.UniqueComment = source.UniqueComment;
            target.EntryTime = source.EntryTime;
            target.EntryPriceLong = source.EntryPriceLong;
            target.EntryPriceShort = source.EntryPriceShort;
            target.OpenVolume = source.OpenVolume;
            target.TargetFundingUtc = source.TargetFundingUtc;
            target.TradingExitArmed = source.TradingExitArmed;
            target.TradingExitArmedUtc = source.TradingExitArmedUtc;
            target.ArmedDeadlineDeferUntilUtc = source.ArmedDeadlineDeferUntilUtc;
            target.OpenInProgressUtc = source.OpenInProgressUtc;
            target.OpenRollbackAttemptedUtc = source.OpenRollbackAttemptedUtc;
            target.LastProcessedSettlementUtc = source.LastProcessedSettlementUtc;
            target.LastSettlementReportUtc = source.LastSettlementReportUtc;
            target.LastSettlementFundingLongUsdt = source.LastSettlementFundingLongUsdt;
            target.LastSettlementFundingShortUsdt = source.LastSettlementFundingShortUsdt;
            target.LastSettlementFundingNetUsdt = source.LastSettlementFundingNetUsdt;
            target.AccumulatedFundingLongUsdt = source.AccumulatedFundingLongUsdt;
            target.AccumulatedFundingShortUsdt = source.AccumulatedFundingShortUsdt;
            target.AccumulatedFundingNetUsdt = source.AccumulatedFundingNetUsdt;
            target.FundingSettlementCount = source.FundingSettlementCount;
            target.EntryForecastPnlPct = source.EntryForecastPnlPct;
            target.EntryLsAccountsShort = source.EntryLsAccountsShort;
            target.IsTradFiEntry = source.IsTradFiEntry;
            target.IsBestPnlEntry = source.IsBestPnlEntry;
            target.TradFiHaltSinceUtc = source.TradFiHaltSinceUtc;
            target.EntryOiUsdtLong = source.EntryOiUsdtLong;
            target.EntryOiUsdtShort = source.EntryOiUsdtShort;
            target.OiChangeFromEntryBaseline = source.OiChangeFromEntryBaseline;
            target.DepthCoverPassStreak = source.DepthCoverPassStreak;
            target.IncidentReentryBlock = source.IncidentReentryBlock;
            if (source.EstimatedPnl != 0m && target.EstimatedPnl == 0m)
            {
                target.EstimatedPnl = source.EstimatedPnl;
            }
            if (source.LsRatioAccountsShort != 0m)
            {
                target.LsRatioAccountsShort = source.LsRatioAccountsShort;
            }
        }
    }

    /// <summary>
    /// Единый выбор вкладки ноги: journal-binding (comment/pos#) приоритетнее coin-based GetTabOrFind.
    /// </summary>
    public static class CarryTradeLegTabResolver
    {
        public static bool ShouldPreferJournal(CarryTradePair pair)
        {
            if (pair == null)
            {
                return false;
            }

            return OpenPositionConnectionPolicy.PairHasOpenLegs(pair)
                || pair.TradingExitArmed
                || !string.IsNullOrEmpty(pair.UniqueComment);
        }

        public static bool TrySelectBinding(
            CarryTradePair pair,
            bool isLong,
            IReadOnlyList<CarryTradeLegTabBinding> bindings,
            out CarryTradeLegTabBinding selected)
        {
            selected = default;
            if (pair == null || bindings == null || bindings.Count == 0)
            {
                return false;
            }

            int targetScreener = isLong ? pair.LongExIdx : pair.ShortExIdx;
            int targetPos = isLong ? pair.PosLong : pair.PosShort;

            CarryTradeLegTabBinding? byScreener = null;
            CarryTradeLegTabBinding? any = null;

            foreach (CarryTradeLegTabBinding binding in bindings)
            {
                if (binding.IsLong != isLong)
                {
                    continue;
                }

                if (!CarryTradeJournalLegTabPolicy.MatchesPairLeg(
                        binding.UniqueComment,
                        binding.PositionNumber,
                        pair))
                {
                    continue;
                }

                if (targetPos > 0 && binding.PositionNumber == targetPos)
                {
                    selected = binding;
                    return true;
                }

                if (byScreener == null && binding.ScreenerIdx == targetScreener)
                {
                    byScreener = binding;
                }

                any ??= binding;
            }

            if (byScreener.HasValue)
            {
                selected = byScreener.Value;
                return true;
            }

            if (any.HasValue)
            {
                selected = any.Value;
                return true;
            }

            return false;
        }
    }

    public readonly struct CarryTradeLegTabBinding
    {
        public string UniqueComment { get; init; }
        public int ScreenerIdx { get; init; }
        public int PositionNumber { get; init; }
        public bool IsLong { get; init; }
    }

    public static class CarryTradeLegMetricsLogic
    {
        public static void ApplyCsvRecord(CarryTradePair pair, SignalCsvRecord record)
        {
            if (pair == null || record == null)
            {
                return;
            }

            pair.OiChange24hPctLong = record.OiChange24hPctLong;
            pair.LsRatioAccountsLong = record.LsRatioAccountsLong;
            pair.LsRatioTopLong = record.LsRatioTopLong;
            pair.OiChange24hPctShort = record.OiChange24hPct;
            pair.LsRatioAccountsShort = record.LsRatioAccounts;
            pair.LsRatioTopShort = record.LsRatioTop;
            pair.LiquidityScore = record.LiquidityScore;
        }

        public static void SwapLegMetrics(CarryTradePair pair)
        {
            if (pair == null)
            {
                return;
            }

            (pair.OiChange24hPctLong, pair.OiChange24hPctShort) = (pair.OiChange24hPctShort, pair.OiChange24hPctLong);
            (pair.LsRatioAccountsLong, pair.LsRatioAccountsShort) = (pair.LsRatioAccountsShort, pair.LsRatioAccountsLong);
            (pair.LsRatioTopLong, pair.LsRatioTopShort) = (pair.LsRatioTopShort, pair.LsRatioTopLong);
        }

        public static decimal GetShortLegLsAccounts(CarryTradePair pair)
        {
            return pair?.LsRatioAccountsShort ?? 0m;
        }

        /// <summary>
        /// Live L/S short-ноги перед squeeze gate; при ошибке REST — fallback на CSV (fail-open при 0).
        /// </summary>
        public static decimal ResolveShortLegLsAccountsForEntry(CarryTradePair pair, decimal liveLsAccounts)
        {
            if (liveLsAccounts > 0m)
            {
                pair.LsRatioAccountsShort = liveLsAccounts;
                return liveLsAccounts;
            }

            return GetShortLegLsAccounts(pair);
        }
    }

    /// <summary>
    /// Гейт live-REST для метрик входа: не добивать биржу при 429-backoff и в funding open-window.
    /// В окне открытия live L/S не зовём — только hub/CSV (убрать storm entry-squeeze-ls → open-gate).
    /// Чистая функция — unit-тесты.
    /// </summary>
    public static class CarryTradeLiveMetricFetchGate
    {
        /// <summary>
        /// true → пропускаем live REST (caller берёт hub/CSV / 0).
        /// </summary>
        public static bool ShouldSkipLiveRest(
            bool hubHit,
            bool hostInBackoff,
            bool inOpenWindow,
            bool hasCsvFallback)
        {
            if (hubHit)
            {
                return true;
            }

            if (hostInBackoff)
            {
                return true;
            }

            // В funding open-window — никогда не live-fetch L/S (даже если CSV=0 → fail-open squeeze).
            // Раньше: skip только при CSV>0; без CSV всё равно били BitGet → 429 → open-gate.
            _ = hasCsvFallback;
            return inOpenWindow;
        }
    }

    /// <summary>
    /// Пустой стакан на любой ноге: не ARM, не новый вход (GWEI: fallback entry → фейковый PNL_trading).
    /// </summary>
    public static class CarryTradeDeadBookLogic
    {
        public static bool IsBookAlive(
            decimal askLong,
            decimal bidLong,
            decimal askShort,
            decimal bidShort)
        {
            return askLong > 0m && bidLong > 0m && askShort > 0m && bidShort > 0m;
        }

        public static bool ShouldSkipArm(bool bookAlive) => !bookAlive;

        public static bool ShouldBlockEntry(
            decimal askLong,
            decimal bidLong,
            decimal askShort,
            decimal bidShort,
            out string reason)
        {
            reason = string.Empty;
            if (IsBookAlive(askLong, bidLong, askShort, bidShort))
            {
                return false;
            }

            reason =
                $"dead book (askL={askLong}, bidL={bidLong}, askS={askShort}, bidS={bidShort})";
            return true;
        }
    }

    /// <summary>
    /// Архив: не персистить exit, далёкий от entry, и close-spread-выброс (GWEI 0.08532 vs 0.0364).
    /// </summary>
    public static class CarryTradeArchiveExitSanityLogic
    {
        public const decimal MaxExitVsEntryMovePct = 20m;
        public const decimal MaxCloseSpreadPct = 5m;

        public static bool IsExitMoveExcessive(decimal entry, decimal exit)
        {
            if (entry <= 0m || exit <= 0m)
            {
                return false;
            }

            return Math.Abs(exit - entry) / entry * 100m > MaxExitVsEntryMovePct;
        }

        public static bool IsCloseSpreadExcessive(decimal exitLong, decimal exitShort)
        {
            if (exitLong <= 0m || exitShort <= 0m)
            {
                return false;
            }

            decimal mid = (exitLong + exitShort) / 2m;
            return mid > 0m && Math.Abs(exitLong - exitShort) / mid * 100m > MaxCloseSpreadPct;
        }

        public static void SanitizeExitPrices(
            decimal entryLong,
            decimal entryShort,
            ref decimal exitLong,
            ref decimal exitShort,
            out string reason)
        {
            reason = string.Empty;

            if (IsExitMoveExcessive(entryLong, exitLong))
            {
                reason = $"exit_long {exitLong} vs entry {entryLong} >{MaxExitVsEntryMovePct:F0}% → entry";
                exitLong = entryLong;
            }

            if (IsExitMoveExcessive(entryShort, exitShort))
            {
                string note =
                    $"exit_short {exitShort} vs entry {entryShort} >{MaxExitVsEntryMovePct:F0}% → entry";
                reason = string.IsNullOrEmpty(reason) ? note : reason + "; " + note;
                exitShort = entryShort;
            }

            if (!IsCloseSpreadExcessive(exitLong, exitShort))
            {
                return;
            }

            decimal moveLong = entryLong > 0m && exitLong > 0m
                ? Math.Abs(exitLong - entryLong) / entryLong
                : 0m;
            decimal moveShort = entryShort > 0m && exitShort > 0m
                ? Math.Abs(exitShort - entryShort) / entryShort
                : 0m;

            if (moveShort >= moveLong)
            {
                string note = $"close spread >{MaxCloseSpreadPct:F0}% → exit_short=entry";
                reason = string.IsNullOrEmpty(reason) ? note : reason + "; " + note;
                exitShort = entryShort;
            }
            else
            {
                string note = $"close spread >{MaxCloseSpreadPct:F0}% → exit_long=entry";
                reason = string.IsNullOrEmpty(reason) ? note : reason + "; " + note;
                exitLong = entryLong;
            }
        }
    }

    /// <summary>
    /// Архивный trading PnL только при известных exit обеих ног.
    /// Не подставлять entry вместо missing exit (инцидент «4»: +1.36 при exit_short=0).
    /// </summary>
    public static class CarryTradeArchiveTradingPnlLogic
    {
        public const string UnknownPrefix = "pnl_unknown";

        public static bool TryCalculate(
            decimal entryLong,
            decimal entryShort,
            decimal exitLong,
            decimal exitShort,
            decimal volume,
            decimal commissionLongFraction,
            decimal commissionShortFraction,
            out decimal pnlTrading,
            out string unknownReason)
        {
            pnlTrading = 0m;
            unknownReason = string.Empty;

            if (volume <= 0m || entryLong <= 0m || entryShort <= 0m)
            {
                unknownReason = UnknownPrefix + ": missing entry/volume";
                return false;
            }

            if (exitLong <= 0m || exitShort <= 0m)
            {
                unknownReason = UnknownPrefix + ": missing exit price";
                return false;
            }

            pnlTrading = CarryTradeClosePnlLogic.CalculateTradePnl(
                entryLong,
                exitLong,
                volume,
                commissionLongFraction,
                entryShort,
                exitShort,
                volume,
                commissionShortFraction);
            return true;
        }

        public static string AppendUnknownFlag(string exitDetail, string unknownReason)
        {
            if (string.IsNullOrWhiteSpace(unknownReason))
            {
                return exitDetail ?? string.Empty;
            }

            if (string.IsNullOrWhiteSpace(exitDetail))
            {
                return unknownReason;
            }

            return unknownReason + "; " + exitDetail;
        }
    }

    /// <summary>
    /// Soft depth-gate: не открывать, если глубина стакана @slip &lt; k×notional ордера на любой ноге.
    /// </summary>
    public static class CarryTradeBookDepthGateLogic
    {
        /// <param name="minCoverRatio">0 = выкл. Иначе требуем AvailableUsdt/OrderUsdt ≥ k на обеих ногах.</param>
        public static bool ShouldBlockEntry(
            decimal minCoverRatio,
            OrderBookPairDepth depth,
            out string blockReason)
        {
            blockReason = string.Empty;
            if (minCoverRatio <= 0m || depth == null)
            {
                return false;
            }

            // Нет данных стакана — fail-open (не режем вход вслепую).
            if (!depth.Long.HasDepth && !depth.Short.HasDepth)
            {
                return false;
            }

            if (depth.OrderLongUsdt > 0m && depth.Long.HasDepth &&
                depth.LongCoverRatio < minCoverRatio)
            {
                blockReason =
                    $"depth-gate long cover {depth.LongCoverRatio:F2}× < {minCoverRatio:F2}× " +
                    $"(avail={depth.Long.AvailableUsdt:F1} order={depth.OrderLongUsdt:F1} USDT)";
                return true;
            }

            if (depth.OrderShortUsdt > 0m && depth.Short.HasDepth &&
                depth.ShortCoverRatio < minCoverRatio)
            {
                blockReason =
                    $"depth-gate short cover {depth.ShortCoverRatio:F2}× < {minCoverRatio:F2}× " +
                    $"(avail={depth.Short.AvailableUsdt:F1} order={depth.OrderShortUsdt:F1} USDT)";
                return true;
            }

            return false;
        }

        /// <summary>
        /// Cover ≥ k должен держаться <paramref name="requiredConsecutivePasses"/> подряд poll'ов.
        /// Нет стакана — fail-open (стрик не трогаем). Cover ниже k — стрик в 0.
        /// required ≤ 1 — прежнее поведение (один poll).
        /// </summary>
        public static bool ShouldBlockEntryWithStreak(
            decimal minCoverRatio,
            OrderBookPairDepth depth,
            int requiredConsecutivePasses,
            ref int passStreak,
            out string blockReason)
        {
            if (ShouldBlockEntry(minCoverRatio, depth, out blockReason))
            {
                passStreak = 0;
                return true;
            }

            blockReason = string.Empty;
            if (minCoverRatio <= 0m || depth == null)
            {
                return false;
            }

            if (!depth.Long.HasDepth && !depth.Short.HasDepth)
            {
                return false;
            }

            int required = requiredConsecutivePasses < 1 ? 1 : requiredConsecutivePasses;
            passStreak++;
            if (passStreak < required)
            {
                blockReason =
                    $"depth-gate consecutive {passStreak}/{required} " +
                    $"(long {depth.LongCoverRatio:F1}× short {depth.ShortCoverRatio:F1}×)";
                return true;
            }

            return false;
        }
    }

    /// <summary>
    /// Auto-volume: notional = min(UI, floor(min(freeLong,freeShort)×fraction)).
    /// fraction=0 → выкл (вернуть UI).
    /// </summary>
    public static class CarryTradeAutoVolumeLogic
    {
        public static decimal CapNotionalUsdt(
            decimal uiNotionalUsdt,
            decimal freeLongUsdt,
            decimal freeShortUsdt,
            decimal freeFraction)
        {
            if (uiNotionalUsdt <= 0m)
            {
                return 0m;
            }

            if (freeFraction <= 0m)
            {
                return uiNotionalUsdt;
            }

            decimal freeMin = Math.Min(freeLongUsdt, freeShortUsdt);
            if (freeMin <= 0m)
            {
                return 0m;
            }

            decimal cap = Math.Floor(freeMin * freeFraction);
            if (cap <= 0m)
            {
                return 0m;
            }

            return Math.Min(uiNotionalUsdt, cap);
        }

        /// <summary>
        /// Жёсткий верх notional (USDT). 0 = выкл. Не вместо auto-volume: auto — пол от free, это потолок.
        /// </summary>
        public static decimal CapHardMaxNotionalUsdt(decimal notionalUsdt, decimal maxNotionalUsdt)
        {
            if (notionalUsdt <= 0m)
            {
                return 0m;
            }

            if (maxNotionalUsdt <= 0m)
            {
                return notionalUsdt;
            }

            return Math.Min(notionalUsdt, maxNotionalUsdt);
        }

        public static decimal CapContractsByMaxNotionalUsdt(
            decimal contracts,
            decimal price,
            decimal lot,
            decimal maxNotionalUsdt)
        {
            if (maxNotionalUsdt <= 0m || contracts <= 0m || price <= 0m)
            {
                return contracts;
            }

            decimal unit = lot > 1m ? price * lot : price;
            if (unit <= 0m)
            {
                return contracts;
            }

            decimal notional = contracts * unit;
            if (notional <= maxNotionalUsdt)
            {
                return contracts;
            }

            return maxNotionalUsdt / unit;
        }
    }

    /// <summary>
    /// Депозитная защита HOLD: стоп по ходу ноги от входа и adverse basis,
    /// даже если PNL_funding ≥ 0 (зелёный funding не ARM'ит trading-exit).
    /// </summary>
    public static class CarryTradeDepositGuardLogic
    {
        public const decimal DefaultMaxNotionalUsdt = 80m;
        public const int DefaultDepthCoverPassPolls = 3;
        public const decimal DefaultMarkMoveStopPct = 6m;
        public const decimal DefaultAdverseBasisStopPct = 1.0m;

        /// <summary>
        /// |Δmark/entry| ≥ порога на любой ноге. 0 порог = выкл. Нет цен — fail-open.
        /// STORJ 25.08 long −10.9% при isolated liq ~10% @10x.
        /// </summary>
        public static bool ShouldForceCloseMarkMove(
            decimal entryPriceLong,
            decimal entryPriceShort,
            decimal markPriceLong,
            decimal markPriceShort,
            decimal maxMovePct,
            out string reason)
        {
            reason = string.Empty;
            if (maxMovePct <= 0m)
            {
                return false;
            }

            if (entryPriceLong <= 0m || entryPriceShort <= 0m ||
                markPriceLong <= 0m || markPriceShort <= 0m)
            {
                return false;
            }

            decimal longMovePct = (markPriceLong - entryPriceLong) / entryPriceLong * 100m;
            decimal shortMovePct = (markPriceShort - entryPriceShort) / entryPriceShort * 100m;

            if (Math.Abs(longMovePct) >= maxMovePct)
            {
                reason =
                    $"mark-move stop long {longMovePct:F1}% (порог {maxMovePct:F1}% от входа)";
                return true;
            }

            if (Math.Abs(shortMovePct) >= maxMovePct)
            {
                reason =
                    $"mark-move stop short {shortMovePct:F1}% (порог {maxMovePct:F1}% от входа)";
                return true;
            }

            return false;
        }

        /// <summary>
        /// Close-spread vs entry-spread ушёл против хеджа больше порога (доля от mid входа).
        /// trading unit = (exitL−exitS)−(entryL−entryS); adverse = отрицательный.
        /// STORJ 25.08 basis в плюс (~+1.8%) — не режем; зеркало −1% — режем.
        /// </summary>
        public static bool ShouldForceCloseAdverseBasis(
            decimal entryPriceLong,
            decimal entryPriceShort,
            decimal exitPriceLong,
            decimal exitPriceShort,
            decimal maxAdversePct,
            out string reason)
        {
            reason = string.Empty;
            if (maxAdversePct <= 0m)
            {
                return false;
            }

            if (entryPriceLong <= 0m || entryPriceShort <= 0m ||
                exitPriceLong <= 0m || exitPriceShort <= 0m)
            {
                return false;
            }

            decimal entryMid = (entryPriceLong + entryPriceShort) / 2m;
            if (entryMid <= 0m)
            {
                return false;
            }

            decimal unit = (exitPriceLong - exitPriceShort) - (entryPriceLong - entryPriceShort);
            decimal unitPct = unit / entryMid * 100m;
            if (unitPct <= -maxAdversePct)
            {
                reason =
                    $"adverse-basis stop {unitPct:F2}% (порог −{maxAdversePct:F1}% vs entry lock)";
                return true;
            }

            return false;
        }
    }

    /// <summary>
    /// Блокирует carry-вход при риске short squeeze: мало шортов (L/S accounts) при высоком funding short-ноги.
    /// </summary>
    public static class CarryTradeShortLegSqueezeFilterLogic
    {
        public static bool ShouldBlockEntry(
            bool filterEnabled,
            decimal minShortLsAccounts,
            decimal maxShortFundingOsEnginePct,
            decimal shortLegLsAccounts,
            decimal shortLegFundingOsEngine,
            out string blockReason)
        {
            blockReason = string.Empty;

            if (!filterEnabled)
            {
                return false;
            }

            if (shortLegLsAccounts <= 0m)
            {
                return false;
            }

            if (shortLegLsAccounts >= minShortLsAccounts)
            {
                return false;
            }

            if (shortLegFundingOsEngine <= maxShortFundingOsEnginePct)
            {
                return false;
            }

            blockReason =
                $"L/S short={shortLegLsAccounts:F2} < {minShortLsAccounts:F2} и funding short={shortLegFundingOsEngine:F4}% > {maxShortFundingOsEnginePct:F4}%";
            return true;
        }
    }

    /// <summary>
    /// Досрочный выход при падении OI на ноге за lookback-окно (риск ликвидационного каскада).
    /// </summary>
    public static class CarryTradeOiCascadeExitLogic
    {
        /// <summary>
        /// Не закрывать по OI cascade сразу после входа — нога может ещё Opening;
        /// иначе CloseAtMarket бьёт только готовую ногу → сирота (1000XEC 14.07).
        /// </summary>
        public static readonly TimeSpan PostOpenGrace = TimeSpan.FromSeconds(120);

        public static bool ShouldSample(DateTime lastSampleUtc, DateTime nowUtc, int minIntervalMinutes)
        {
            if (minIntervalMinutes <= 0)
            {
                return true;
            }

            if (lastSampleUtc.Year <= 1970)
            {
                return true;
            }

            return (nowUtc.ToUniversalTime() - lastSampleUtc.ToUniversalTime()).TotalMinutes >= minIntervalMinutes;
        }

        /// <summary>
        /// Блок cascade: opening-in-progress или возраст позиции &lt; <see cref="PostOpenGrace"/>.
        /// </summary>
        public static bool IsWithinPostOpenGrace(
            bool openingInProgress,
            DateTime entryTimeUtc,
            DateTime nowUtc,
            TimeSpan? grace = null)
        {
            if (openingInProgress)
            {
                return true;
            }

            if (entryTimeUtc.Year <= 1970)
            {
                // Без EntryTime нельзя оценить возраст — fail-safe: grace активен.
                // Иначе OI режет пару в ту же секунду, что и open (VANRY/TLM/1000XEC 13–14.07).
                return true;
            }

            TimeSpan window = grace ?? PostOpenGrace;
            return (nowUtc.ToUniversalTime() - entryTimeUtc.ToUniversalTime()) < window;
        }

        public static bool ShouldForceExit(
            bool filterEnabled,
            decimal dropThresholdPct,
            bool longKnown,
            decimal oiChangeLongPct,
            bool shortKnown,
            decimal oiChangeShortPct,
            string lookbackLabel,
            out string reason)
        {
            reason = string.Empty;

            if (!filterEnabled || dropThresholdPct <= 0m)
            {
                return false;
            }

            decimal threshold = -Math.Abs(dropThresholdPct);
            string window = string.IsNullOrWhiteSpace(lookbackLabel) ? "lookback" : lookbackLabel.Trim();

            if (longKnown && oiChangeLongPct <= threshold)
            {
                reason =
                    $"OI long {oiChangeLongPct:F1}% {window} ≤ {threshold:F1}% (каскад)";
                return true;
            }

            if (shortKnown && oiChangeShortPct <= threshold)
            {
                reason =
                    $"OI short {oiChangeShortPct:F1}% {window} ≤ {threshold:F1}% (каскад)";
                return true;
            }

            return false;
        }

        /// <summary>Entry filter: тот же порог, что exit. Fail-open если ΔOI неизвестен.</summary>
        public static bool ShouldBlockEntry(
            bool filterEnabled,
            decimal dropThresholdPct,
            bool longKnown,
            decimal oiChangeLongPct,
            bool shortKnown,
            decimal oiChangeShortPct,
            int lookbackHours,
            out string reason) =>
            ShouldForceExit(
                filterEnabled,
                dropThresholdPct,
                longKnown,
                oiChangeLongPct,
                shortKnown,
                oiChangeShortPct,
                lookbackHours > 0 ? $"за {lookbackHours}h" : "lookback",
                out reason);

        /// <summary>Δ% относительно baseline (entry OI). null если нет данных.</summary>
        public static decimal? ChangePctFromBaseline(decimal currentOiUsdt, decimal baselineOiUsdt)
        {
            if (currentOiUsdt <= 0m || baselineOiUsdt <= 0m)
            {
                return null;
            }

            return (currentOiUsdt - baselineOiUsdt) / baselineOiUsdt * 100m;
        }

        public static string FormatLookbackLabel(bool usesEntryBaseline, int lookbackHours) =>
            usesEntryBaseline
                ? "since entry"
                : (lookbackHours > 0 ? $"за {lookbackHours}h" : "lookback");

        /// <summary>
        /// Не форсить OI-exit до первого funding settlement — иначе режем carry без оплаты.
        /// </summary>
        public static bool ShouldDeferOiExitUntilFirstSettlement(
            bool oiExitTriggered,
            int fundingSettlementCount) =>
            oiExitTriggered && fundingSettlementCount <= 0;

        public static bool ShouldApplyOiCascadeExit(
            bool oiExitTriggered,
            int fundingSettlementCount) =>
            oiExitTriggered
            && !ShouldDeferOiExitUntilFirstSettlement(oiExitTriggered, fundingSettlementCount);
    }

    /// <summary>
    /// Классификация exit_kind для TradeHistory + корректный close_time/hold.
    /// </summary>
    public static class CarryTradeTradeHistoryArchiveLogic
    {
        public const string ExitKindOiCascade = "OiCascade";
        public const string ExitKindArmedProfit = "ArmedProfit";
        public const string ExitKindArmedDeadline = "ArmedDeadline";
        public const string ExitKindForcePriceUnknown = "ForcePriceUnknown";
        public const string ExitKindMaxHold = "MaxHold";
        public const string ExitKindHedge = "Hedge";
        public const string ExitKindTimeExit = "TimeExit";
        public const string ExitKindArmedOther = "ArmedOther";
        public const string ExitKindHold = "Hold";
        public const string ExitKindOrphanRecovery = "OrphanRecovery";
        public const string ExitKindTradFiHalt = "TradFiHalt";
        public const string ExitKindUnknown = "Unknown";

        public static string ClassifyExitKind(
            string exitDetail,
            bool tradingExitArmed,
            int fundingSettlementCount)
        {
            string detail = exitDetail ?? string.Empty;

            if (detail.IndexOf(CarryTradeLegIntegrityLogic.HedgeCloseSignal, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return ExitKindHedge;
            }

            if (IsOiCascadeDetail(detail))
            {
                return ExitKindOiCascade;
            }

            if (detail.IndexOf("tradfi-halt", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return ExitKindTradFiHalt;
            }

            if (detail.IndexOf("recovery", StringComparison.OrdinalIgnoreCase) >= 0 ||
                detail.IndexOf("orphan", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return ExitKindOrphanRecovery;
            }

            if (detail.IndexOf("PNL_trading", StringComparison.OrdinalIgnoreCase) >= 0 &&
                detail.IndexOf("> 0", StringComparison.Ordinal) >= 0)
            {
                return ExitKindArmedProfit;
            }

            if (detail.IndexOf("достигнута", StringComparison.OrdinalIgnoreCase) >= 0 ||
                detail.IndexOf("без учёта PNL_trading", StringComparison.OrdinalIgnoreCase) >= 0 ||
                detail.IndexOf("немедленное закрытие", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return ExitKindArmedDeadline;
            }

            if (detail.IndexOf("Max Hold", StringComparison.OrdinalIgnoreCase) >= 0 ||
                (detail.IndexOf("истекло", StringComparison.OrdinalIgnoreCase) >= 0 &&
                 detail.IndexOf("удержания", StringComparison.OrdinalIgnoreCase) >= 0))
            {
                return ExitKindMaxHold;
            }

            if (detail.IndexOf("price unknown", StringComparison.OrdinalIgnoreCase) >= 0 ||
                detail.IndexOf("неизвестен", StringComparison.OrdinalIgnoreCase) >= 0 ||
                detail.IndexOf("dead book", StringComparison.OrdinalIgnoreCase) >= 0 ||
                detail.IndexOf("стакан пуст", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return ExitKindForcePriceUnknown;
            }

            if (detail.IndexOf("дедлайн", StringComparison.OrdinalIgnoreCase) >= 0 &&
                detail.IndexOf("UTC", StringComparison.Ordinal) >= 0)
            {
                return ExitKindTimeExit;
            }
            if (tradingExitArmed)
            {
                return ExitKindArmedOther;
            }

            if (fundingSettlementCount > 0)
            {
                return ExitKindHold;
            }

            return ExitKindUnknown;
        }

        public static bool IsOiCascadeDetail(string exitDetail)
        {
            string detail = exitDetail ?? string.Empty;
            return detail.IndexOf("OI long", StringComparison.OrdinalIgnoreCase) >= 0
                || detail.IndexOf("OI short", StringComparison.OrdinalIgnoreCase) >= 0
                || detail.IndexOf("(каскад)", StringComparison.OrdinalIgnoreCase) >= 0
                || detail.IndexOf("OI cascade", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// Journal TimeClose часто равен TimeOpen в момент archive (ещё не проставлен Done) —
        /// тогда hold=0 при реальных settlement. Fallback: ClosingSinceUtc / UtcNow.
        /// </summary>
        public static DateTime ResolveCloseTimeUtc(
            DateTime entryUtc,
            DateTime journalMaxCloseUtc,
            DateTime closingSinceUtc,
            DateTime nowUtc,
            int fundingSettlementCount)
        {
            DateTime entry = NormalizeUtc(entryUtc);
            DateTime now = NormalizeUtc(nowUtc);
            DateTime close = NormalizeUtc(journalMaxCloseUtc);

            if (close.Year <= 1970)
            {
                close = closingSinceUtc.Year > 1970 ? NormalizeUtc(closingSinceUtc) : now;
            }

            if (entry.Year <= 1970)
            {
                return close.Year > 1970 ? close : now;
            }

            double holdMin = (close - entry).TotalMinutes;
            bool implausibleZeroHold = holdMin < 0.5d
                && (fundingSettlementCount > 0
                    || (closingSinceUtc.Year > 1970 && NormalizeUtc(closingSinceUtc) > entry));

            if (close <= entry || implausibleZeroHold)
            {
                if (closingSinceUtc.Year > 1970 && NormalizeUtc(closingSinceUtc) > entry)
                {
                    close = now > NormalizeUtc(closingSinceUtc) ? now : NormalizeUtc(closingSinceUtc);
                }
                else
                {
                    close = now;
                }
            }

            if (close < entry)
            {
                close = now;
            }

            return close;
        }

        public static decimal CalculateHoldMinutes(DateTime openUtc, DateTime closeUtc)
        {
            DateTime open = NormalizeUtc(openUtc);
            DateTime close = NormalizeUtc(closeUtc);
            if (open.Year <= 1970 || close.Year <= 1970 || close < open)
            {
                return 0m;
            }

            return (decimal)(close - open).TotalMinutes;
        }

        private static DateTime NormalizeUtc(DateTime value)
        {
            if (value.Year <= 1970)
            {
                return value;
            }

            if (value.Kind == DateTimeKind.Utc)
            {
                return value;
            }

            if (value.Kind == DateTimeKind.Local)
            {
                return value.ToUniversalTime();
            }

            return DateTime.SpecifyKind(value, DateTimeKind.Utc);
        }
    }

    /// <summary>
    /// Recovery-пара с одной ногой — это сирота; штатный hedge не закрывает
    /// (IntegrityAction.None при expectLong-only). Форс-close на poll.
    /// </summary>
    public static class CarryTradeRecoveryCloseLogic
    {
        public static bool ShouldForceCloseSingleLeg(
            bool isRecoveryOnly,
            int posLong,
            int posShort)
        {
            if (!isRecoveryOnly)
            {
                return false;
            }

            bool hasLong = posLong > 0;
            bool hasShort = posShort > 0;
            return hasLong != hasShort;
        }

        /// <summary>
        /// WAL/OKX 15.08: journal short исчез после Connect batch, PosShort=0, а на бирже
        /// short остался. Не форсить single-leg close, пока missing-нога не перепривязана.
        /// </summary>
        public static bool ShouldDeferSingleLegForceClose(
            bool wouldForceCloseSingleLeg,
            bool missingLegReboundFromJournal)
        {
            return wouldForceCloseSingleLeg && missingLegReboundFromJournal;
        }

        /// <summary>
        /// Missing journal-нога, но PositionsOnBoard ещё ненулевой — закрывать known + flatten residual.
        /// </summary>
        public static bool HasMissingSideExchangeResidual(
            int posLong,
            int posShort,
            decimal longPortfolioResidual,
            decimal shortPortfolioResidual,
            decimal tolerance = 0m)
        {
            bool hasLong = posLong > 0;
            bool hasShort = posShort > 0;
            if (hasLong == hasShort)
            {
                return false;
            }

            if (hasLong && !hasShort)
            {
                return shortPortfolioResidual > tolerance;
            }

            return longPortfolioResidual > tolerance;
        }

        /// <summary>
        /// После CloseAtMarket не сбрасывать ownership, пока journal ещё имеет
        /// Open/Opening/Closing по паре или обе ноги ожидались и close ещё «молодой».
        /// Если journal уже без recoverable ног (обе Done) — grace не нужен: иначе
        /// integrity ClearBothGone сотрёт пару до TryArchiveOnClose (OI cascade ALICE 15.08).
        /// </summary>
        public static bool ShouldKeepPairOwnershipAfterCloseAttempt(
            bool closeOrdersSentOk,
            bool residualLiveLegsFound,
            bool expectBothLegs,
            DateTime closingSinceUtc,
            DateTime nowUtc,
            TimeSpan? settleGrace = null,
            bool journalHasRecoverableLegs = true)
        {
            if (!closeOrdersSentOk)
            {
                return true;
            }

            if (residualLiveLegsFound)
            {
                return true;
            }

            if (!journalHasRecoverableLegs)
            {
                return false;
            }

            if (!expectBothLegs)
            {
                return false;
            }

            if (closingSinceUtc.Year <= 1970)
            {
                return true;
            }

            TimeSpan grace = settleGrace ?? TimeSpan.FromSeconds(15);
            return (nowUtc.ToUniversalTime() - closingSinceUtc.ToUniversalTime()) < grace;
        }

        /// <summary>
        /// Не сбрасывать ownership / ClearBothGone, пока на любой вкладке бота
        /// по монете ещё есть portfolio residual (журнал мог потерять ногу).
        /// </summary>
        public static bool ShouldBlockClearBothGoneForExchangeResidual(
            bool coinHasPortfolioResidual)
        {
            return coinHasPortfolioResidual;
        }

        public static string FormatExchangeResidualBlockAlert(
            string coin,
            string uniqueComment,
            decimal longPortfolioResidual,
            decimal shortPortfolioResidual,
            string context)
        {
            return
                $"🚨 ORPHAN exchange residual: {coin ?? "?"} comment={uniqueComment ?? "?"} " +
                $"(long p={longPortfolioResidual:F4}, short p={shortPortfolioResidual:F4}) — {context ?? "block clear"}";
        }

        /// <summary>
        /// Integrity ClearBothGone — второй путь «пара закрыта». Архив обязателен,
        /// если это была реальная сделка, а не opening-in-progress.
        /// </summary>
        public static bool ShouldArchiveOnIntegrityBothGone(
            string uniqueComment,
            bool openingInProgress,
            DateTime closingSinceUtc,
            string lastCloseReason,
            DateTime entryTime)
        {
            if (string.IsNullOrWhiteSpace(uniqueComment) || openingInProgress)
            {
                return false;
            }

            return closingSinceUtc.Year > 1970
                || !string.IsNullOrWhiteSpace(lastCloseReason)
                || entryTime.Year > 1970;
        }
    }

    public static class CarryTradeLegResolver
    {
        /// <summary>
        /// Переставляет long/short по live funding: long на низком rate, short на высоком.
        /// Scanner экспортирует пары без funding-ориентации — executor делает это перед входом.
        /// </summary>
        public static void EnsureFundingOrientation(
            CarryTradePair pair,
            decimal fundingOnLongLeg,
            decimal fundingOnShortLeg,
            IReadOnlyList<string> screenerTabNames)
        {
            if (pair == null || screenerTabNames == null)
            {
                return;
            }

            if (fundingOnLongLeg <= fundingOnShortLeg)
            {
                pair.FundingLong = fundingOnLongLeg;
                pair.FundingShort = fundingOnShortLeg;
                return;
            }

            (pair.LongExIdx, pair.ShortExIdx) = (pair.ShortExIdx, pair.LongExIdx);
            (pair.LongExName, pair.ShortExName) = (pair.ShortExName, pair.LongExName);
            pair.FundingLong = fundingOnShortLeg;
            pair.FundingShort = fundingOnLongLeg;
            (pair.NextFundingTimeLong, pair.NextFundingTimeShort) = (pair.NextFundingTimeShort, pair.NextFundingTimeLong);
            CarryTradeLegMetricsLogic.SwapLegMetrics(pair);

            if (pair.LongExIdx >= 0 && pair.LongExIdx < screenerTabNames.Count)
            {
                pair.LongExName = screenerTabNames[pair.LongExIdx];
            }

            if (pair.ShortExIdx >= 0 && pair.ShortExIdx < screenerTabNames.Count)
            {
                pair.ShortExName = screenerTabNames[pair.ShortExIdx];
            }
        }
    }

    /// <summary>
    /// Снимок velocity/accel по ring-buffer (без решения enter/skip).
    /// </summary>
    public readonly struct PredictiveCarrySnapshot
    {
        public decimal Spread { get; }
        public decimal SpreadVelocity { get; }
        public decimal SpreadAcceleration { get; }
        public decimal VelLong { get; }
        public decimal VelShort { get; }
        public decimal AccelLong { get; }
        public decimal AccelShort { get; }
        public int SecsToFunding { get; }
        public int PeriodSec { get; }
        public bool HistoryWarm { get; }
        public bool Warm15 { get; }
        public bool Warm30 { get; }

        public PredictiveCarrySnapshot(
            decimal spread,
            decimal spreadVelocity,
            decimal spreadAcceleration,
            decimal velLong,
            decimal velShort,
            decimal accelLong,
            decimal accelShort,
            int secsToFunding,
            int periodSec,
            bool historyWarm,
            bool warm15 = false,
            bool warm30 = false)
        {
            Spread = spread;
            SpreadVelocity = spreadVelocity;
            SpreadAcceleration = spreadAcceleration;
            VelLong = velLong;
            VelShort = velShort;
            AccelLong = accelLong;
            AccelShort = accelShort;
            SecsToFunding = secsToFunding;
            PeriodSec = periodSec;
            HistoryWarm = historyWarm;
            Warm15 = warm15;
            Warm30 = warm30;
        }
    }

    /// <summary>
    /// Phase 0: предиктивный вход по funding velocity — observe/shadow; bot-gate — EvaluateBotGate.
    /// </summary>
    public readonly struct PredictiveFundingSignalResult
    {
        public bool ShouldEnter { get; }
        public string Reason { get; }
        public decimal Confidence { get; }
        public decimal ExpectedEdgeBps { get; }

        public PredictiveFundingSignalResult(
            bool shouldEnter,
            string reason,
            decimal confidence = 0m,
            decimal expectedEdgeBps = 0m)
        {
            ShouldEnter = shouldEnter;
            Reason = reason ?? string.Empty;
            Confidence = confidence;
            ExpectedEdgeBps = expectedEdgeBps;
        }

        public static PredictiveFundingSignalResult Enter(decimal confidence, decimal edgeBps) =>
            new PredictiveFundingSignalResult(true, "OK", confidence, edgeBps);

        public static PredictiveFundingSignalResult NoEntry(string reason) =>
            new PredictiveFundingSignalResult(false, reason ?? "no entry");
    }

    public static class PredictiveFundingSignalLogic
    {
        public static readonly decimal DefaultMinVelocity = 0.000005m;   // 0.05 bp / 15m
        public static readonly decimal DefaultMaxVelocity = 0.00005m;    // 0.50 bp / 15m
        public static readonly decimal DefaultMinAcceleration = 0m;
        public static readonly decimal DefaultMinVelocityBp = 0.05m;
        public static readonly decimal DefaultMaxVelocityBp = 0.50m;
        public static readonly decimal DefaultMinAccelerationBp = 0m;
        public static readonly decimal DefaultMinTimeNormalizedEdge = 0.0002m; // 2 bp
        public const decimal RateToBpFactor = 10000m;
        public const int DefaultKillZoneBeforeSec = 30 * 60;
        public const int DefaultKillZoneAfterSec = 15 * 60;
        public const int DefaultLookbackMinutes = 15;
        public const int DefaultPeriodSeconds = 8 * 3600;

        public static decimal BpToRate(decimal bp) => bp / RateToBpFactor;

        public static decimal RateToBp(decimal rate) => rate * RateToBpFactor;

        /// <summary>
        /// Гейт: 15м достаточно для velocity. 30м — только если Min Accel &gt; 0.
        /// </summary>
        public static bool IsGateHistoryWarm(bool warm15, bool warm30, decimal minAcceleration) =>
            warm15 && (minAcceleration <= 0m || warm30);

        public static decimal ResolveGateMaxVelocity(decimal maxVelocity) =>
            maxVelocity <= 0m ? decimal.MaxValue : maxVelocity;

        public static int ResolvePeriodSeconds(int fundingIntervalHours)
        {
            if (fundingIntervalHours <= 0)
            {
                return DefaultPeriodSeconds;
            }

            return fundingIntervalHours * 3600;
        }

        public static int SecondsToFunding(DateTime nowUtc, DateTime nextFundingUtc)
        {
            if (nextFundingUtc.Year <= 1970)
            {
                return -1;
            }

            return (int)Math.Round((nextFundingUtc.ToUniversalTime() - nowUtc.ToUniversalTime()).TotalSeconds);
        }

        /// <summary>
        /// Kill zone: &lt; beforeSec до tick ИЛИ &lt; afterSec после tick.
        /// </summary>
        public static bool IsInKillZone(
            int secondsToFunding,
            int periodSeconds,
            int killZoneBeforeSec,
            int killZoneAfterSec)
        {
            if (secondsToFunding < 0 || periodSeconds <= 0)
            {
                return false;
            }

            int secsTo = secondsToFunding % periodSeconds;
            if (secsTo < 0)
            {
                secsTo += periodSeconds;
            }

            int secsSince = (periodSeconds - secsTo) % periodSeconds;
            return secsTo < killZoneBeforeSec || secsSince < killZoneAfterSec;
        }

        public static decimal TimeNormalizedEdge(decimal fundingRate, int secondsToFunding, int periodSeconds)
        {
            if (periodSeconds <= 0 || secondsToFunding < 0)
            {
                return 0m;
            }

            return fundingRate * ((decimal)secondsToFunding / periodSeconds);
        }

        /// <summary>
        /// Carry: смотрим разгон спреда (short−long) и kill-zone ближайшего settlement.
        /// </summary>
        public static PredictiveFundingSignalResult EvaluateCarry(
            decimal spreadNow,
            decimal spreadVelocity,
            decimal spreadAcceleration,
            int secondsToNearestFunding,
            int periodSeconds,
            bool historyWarm,
            decimal minVelocity = default,
            decimal maxVelocity = default,
            decimal minAcceleration = default,
            decimal minTimeNormalizedEdge = default,
            int killZoneBeforeSec = DefaultKillZoneBeforeSec,
            int killZoneAfterSec = DefaultKillZoneAfterSec,
            bool applyEdgeFloor = true)
        {
            if (minVelocity == default) minVelocity = DefaultMinVelocity;
            if (maxVelocity == default) maxVelocity = DefaultMaxVelocity;
            if (minTimeNormalizedEdge == default) minTimeNormalizedEdge = DefaultMinTimeNormalizedEdge;

            if (!historyWarm)
            {
                return PredictiveFundingSignalResult.NoEntry("warmup");
            }

            if (IsInKillZone(secondsToNearestFunding, periodSeconds, killZoneBeforeSec, killZoneAfterSec))
            {
                return PredictiveFundingSignalResult.NoEntry("kill_zone");
            }

            if (spreadVelocity < minVelocity)
            {
                return PredictiveFundingSignalResult.NoEntry("velocity_low");
            }

            if (maxVelocity > 0m && spreadVelocity > maxVelocity)
            {
                return PredictiveFundingSignalResult.NoEntry("velocity_hot");
            }

            if (spreadAcceleration < minAcceleration)
            {
                return PredictiveFundingSignalResult.NoEntry("accel_neg");
            }

            decimal edge = TimeNormalizedEdge(spreadNow, secondsToNearestFunding, periodSeconds);
            if (applyEdgeFloor && edge < minTimeNormalizedEdge)
            {
                return PredictiveFundingSignalResult.NoEntry("edge_thin");
            }

            decimal confidence = maxVelocity > 0m
                ? Math.Min(1m, Math.Abs(spreadVelocity) / maxVelocity)
                : 0m;
            return PredictiveFundingSignalResult.Enter(confidence, edge * 10000m);
        }

        /// <summary>
        /// Long-low / short-high: short velocity растёт быстрее long. Off = всегда pass.
        /// </summary>
        public static bool PassesCrossExDeltaVelocity(
            decimal velLong,
            decimal velShort,
            bool requireDivergence)
        {
            if (!requireDivergence)
            {
                return true;
            }

            return velShort - velLong > 0m;
        }

        /// <summary>
        /// Trade-gate v1: velocity + kill + accel; TimeNormalizedEdge только в лог (applyEdgeFloor=false).
        /// </summary>
        public static PredictiveFundingSignalResult EvaluateBotGate(
            decimal spreadNow,
            decimal spreadVelocity,
            decimal spreadAcceleration,
            decimal velLong,
            decimal velShort,
            int secondsToNearestFunding,
            int periodSeconds,
            bool historyWarm,
            decimal minVelocity,
            decimal maxVelocity,
            decimal minAcceleration,
            int killZoneBeforeSec,
            int killZoneAfterSec,
            bool requireCrossExDeltaVelocity)
        {
            PredictiveFundingSignalResult core = EvaluateCarry(
                spreadNow,
                spreadVelocity,
                spreadAcceleration,
                secondsToNearestFunding,
                periodSeconds,
                historyWarm,
                minVelocity,
                ResolveGateMaxVelocity(maxVelocity),
                minAcceleration,
                minTimeNormalizedEdge: DefaultMinTimeNormalizedEdge,
                killZoneBeforeSec,
                killZoneAfterSec,
                applyEdgeFloor: false);

            if (!core.ShouldEnter)
            {
                return core;
            }

            if (!PassesCrossExDeltaVelocity(velLong, velShort, requireCrossExDeltaVelocity))
            {
                return PredictiveFundingSignalResult.NoEntry("div_velocity");
            }

            return core;
        }

        public static PredictiveCarrySnapshot BuildSnapshot(
            PredictiveFundingHistoryStore history,
            string longExchange,
            string shortExchange,
            string securityName,
            decimal rateLong,
            decimal rateShort,
            DateTime nextFundingUtc,
            int periodSeconds,
            DateTime nowUtc,
            bool recordNow = true)
        {
            if (history == null)
            {
                return new PredictiveCarrySnapshot(
                    rateShort - rateLong, 0m, 0m, 0m, 0m, 0m, 0m, -1,
                    periodSeconds > 0 ? periodSeconds : DefaultPeriodSeconds,
                    historyWarm: false,
                    warm15: false,
                    warm30: false);
            }

            string keyLong = PredictiveFundingHistoryStore.MakeKey(longExchange, securityName);
            string keyShort = PredictiveFundingHistoryStore.MakeKey(shortExchange, securityName);
            int lookback = DefaultLookbackMinutes;

            if (recordNow)
            {
                history.Add(keyLong, nowUtc, rateLong);
                history.Add(keyShort, nowUtc, rateShort);
            }

            bool warmLong = history.TryGetRateMinutesAgo(keyLong, nowUtc, lookback, out decimal rateLongAgo);
            bool warmShort = history.TryGetRateMinutesAgo(keyShort, nowUtc, lookback, out decimal rateShortAgo);
            bool warmLong30 = history.TryGetRateMinutesAgo(keyLong, nowUtc, lookback * 2, out decimal rateLongAgo30);
            bool warmShort30 = history.TryGetRateMinutesAgo(keyShort, nowUtc, lookback * 2, out decimal rateShortAgo30);

            decimal velLong = warmLong ? rateLong - rateLongAgo : 0m;
            decimal velShort = warmShort ? rateShort - rateShortAgo : 0m;
            decimal velLongPrev = warmLong && warmLong30 ? rateLongAgo - rateLongAgo30 : 0m;
            decimal velShortPrev = warmShort && warmShort30 ? rateShortAgo - rateShortAgo30 : 0m;
            decimal accelLong = warmLong && warmLong30 ? velLong - velLongPrev : 0m;
            decimal accelShort = warmShort && warmShort30 ? velShort - velShortPrev : 0m;

            decimal spread = rateShort - rateLong;
            decimal spreadAgo = warmLong && warmShort ? rateShortAgo - rateLongAgo : 0m;
            decimal spreadAgo30 = warmLong30 && warmShort30 ? rateShortAgo30 - rateLongAgo30 : 0m;
            decimal spreadVel = warmLong && warmShort ? spread - spreadAgo : 0m;
            decimal spreadVelPrev = warmLong && warmShort && warmLong30 && warmShort30
                ? spreadAgo - spreadAgo30
                : 0m;
            decimal spreadAccel = warmLong && warmShort && warmLong30 && warmShort30
                ? spreadVel - spreadVelPrev
                : 0m;

            int secsTo = SecondsToFunding(nowUtc, nextFundingUtc);
            int period = periodSeconds > 0 ? periodSeconds : DefaultPeriodSeconds;
            bool warm15 = warmLong && warmShort;
            bool warm30 = warmLong && warmShort && warmLong30 && warmShort30;

            return new PredictiveCarrySnapshot(
                spread,
                spreadVel,
                spreadAccel,
                velLong,
                velShort,
                accelLong,
                accelShort,
                secsTo,
                period,
                historyWarm: warm30,
                warm15: warm15,
                warm30: warm30);
        }

        public static bool TryAbsVelocityPercentiles(
            IReadOnlyList<decimal> absVelocities,
            out decimal p50,
            out decimal p90)
        {
            p50 = 0m;
            p90 = 0m;
            if (absVelocities == null || absVelocities.Count == 0)
            {
                return false;
            }

            decimal[] sorted = absVelocities.OrderBy(v => v).ToArray();
            p50 = sorted[(sorted.Length - 1) / 2];
            p90 = sorted[(int)Math.Min(sorted.Length - 1, Math.Floor(sorted.Length * 0.9m))];
            return true;
        }
    }

    /// <summary>
    /// Bounded ring of funding rates per exchange|security. Prune by age + keep-set.
    /// </summary>
    public sealed class PredictiveFundingHistoryStore
    {
        private readonly object _sync = new object();
        private readonly Dictionary<string, Queue<(DateTime Utc, decimal Rate)>> _buffers =
            new Dictionary<string, Queue<(DateTime, decimal)>>(StringComparer.OrdinalIgnoreCase);

        public TimeSpan KeepWindow { get; }
        public int MaxSamplesPerKey { get; }

        public PredictiveFundingHistoryStore(
            TimeSpan? keepWindow = null,
            int maxSamplesPerKey = 60)
        {
            KeepWindow = keepWindow ?? TimeSpan.FromMinutes(45);
            MaxSamplesPerKey = maxSamplesPerKey > 0 ? maxSamplesPerKey : 60;
        }

        public static string MakeKey(string exchange, string securityName) =>
            (exchange ?? string.Empty).Trim() + "|" + (securityName ?? string.Empty).Trim();

        public void Clear()
        {
            lock (_sync)
            {
                _buffers.Clear();
            }
        }

        public int KeyCount
        {
            get
            {
                lock (_sync)
                {
                    return _buffers.Count;
                }
            }
        }

        public void Add(string key, DateTime utc, decimal rate)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                return;
            }

            utc = utc.ToUniversalTime();
            lock (_sync)
            {
                if (!_buffers.TryGetValue(key, out Queue<(DateTime Utc, decimal Rate)> q))
                {
                    q = new Queue<(DateTime, decimal)>();
                    _buffers[key] = q;
                }

                q.Enqueue((utc, rate));
                PruneQueue(q, utc);
            }
        }

        public bool TryGetRateMinutesAgo(string key, DateTime nowUtc, int minutesAgo, out decimal rate)
        {
            rate = 0m;
            if (string.IsNullOrWhiteSpace(key) || minutesAgo < 0)
            {
                return false;
            }

            nowUtc = nowUtc.ToUniversalTime();
            DateTime target = nowUtc.AddMinutes(-minutesAgo);
            // допускаем ±2 мин к цели (poll jitter)
            DateTime earliest = target.AddMinutes(-2);

            lock (_sync)
            {
                if (!_buffers.TryGetValue(key, out Queue<(DateTime Utc, decimal Rate)> q) || q.Count == 0)
                {
                    return false;
                }

                bool found = false;
                decimal bestRate = 0m;
                DateTime bestTime = DateTime.MinValue;
                foreach ((DateTime Utc, decimal Rate) sample in q)
                {
                    if (sample.Utc > target)
                    {
                        break;
                    }

                    if (sample.Utc >= earliest && sample.Utc >= bestTime)
                    {
                        bestTime = sample.Utc;
                        bestRate = sample.Rate;
                        found = true;
                    }
                }

                if (!found)
                {
                    // fallback: самый поздний сэмпл ≤ target (если буфер старше lookback)
                    foreach ((DateTime Utc, decimal Rate) sample in q)
                    {
                        if (sample.Utc <= target && sample.Utc >= bestTime)
                        {
                            bestTime = sample.Utc;
                            bestRate = sample.Rate;
                            found = true;
                        }
                    }
                }

                if (!found)
                {
                    return false;
                }

                rate = bestRate;
                return true;
            }
        }

        public bool IsWarm(string key, DateTime nowUtc, int lookbackMinutes)
        {
            return TryGetRateMinutesAgo(key, nowUtc, lookbackMinutes, out _);
        }

        public void PruneKeysNotIn(HashSet<string> keepKeys)
        {
            if (keepKeys == null)
            {
                return;
            }

            lock (_sync)
            {
                if (_buffers.Count == 0)
                {
                    return;
                }

                List<string> remove = null;
                foreach (string key in _buffers.Keys)
                {
                    if (!keepKeys.Contains(key))
                    {
                        remove ??= new List<string>();
                        remove.Add(key);
                    }
                }

                if (remove == null)
                {
                    return;
                }

                for (int i = 0; i < remove.Count; i++)
                {
                    _buffers.Remove(remove[i]);
                }
            }
        }

        private void PruneQueue(Queue<(DateTime Utc, decimal Rate)> q, DateTime nowUtc)
        {
            DateTime minKeep = nowUtc - KeepWindow;
            while (q.Count > 0 && q.Peek().Utc < minKeep)
            {
                q.Dequeue();
            }

            while (q.Count > MaxSamplesPerKey)
            {
                q.Dequeue();
            }
        }
    }

    public sealed class PredictiveFundingShadowRow
    {
        public DateTime EventUtc { get; set; }
        public string Coin { get; set; } = string.Empty;
        public string LongExchange { get; set; } = string.Empty;
        public string ShortExchange { get; set; } = string.Empty;
        public string SecurityName { get; set; } = string.Empty;
        public decimal RateLong { get; set; }
        public decimal RateShort { get; set; }
        public decimal SpreadFund { get; set; }
        public decimal VelLong { get; set; }
        public decimal VelShort { get; set; }
        public decimal AccelLong { get; set; }
        public decimal AccelShort { get; set; }
        public decimal SpreadVelocity { get; set; }
        public decimal SpreadAcceleration { get; set; }
        public int SecsToFunding { get; set; }
        public int PeriodSec { get; set; }
        public bool InKillZone { get; set; }
        public bool HistoryWarm { get; set; }
        public bool SignalEnter { get; set; }
        public string SignalReason { get; set; } = string.Empty;
        public bool GateEnter { get; set; }
        public string GateReason { get; set; } = string.Empty;
        public decimal Confidence { get; set; }
        public decimal ExpectedEdgeBps { get; set; }
    }

    /// <summary>
    /// Append-only daily CSV: Engine/Log/PredictiveShadow/shadow_yyyyMMdd.csv
    /// </summary>
    public static class PredictiveFundingShadowStore
    {
        public const string DefaultDirectory = @"Engine\Log\PredictiveShadow";

        private const string Header =
            "event_utc,coin,long_exchange,short_exchange,security," +
            "rate_long,rate_short,spread_fund," +
            "vel_long,vel_short,accel_long,accel_short," +
            "spread_velocity,spread_acceleration," +
            "secs_to_funding,period_sec,in_kill_zone,history_warm," +
            "signal_enter,signal_reason,confidence,expected_edge_bps," +
            "gate_enter,gate_reason";

        private static readonly object FileSync = new object();

        public static string BuildCsvPath(DateTime utc, string directory = null) =>
            Path.Combine(
                directory ?? DefaultDirectory,
                "shadow_" + utc.ToUniversalTime().ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".csv");

        public static bool TryAppend(PredictiveFundingShadowRow row, string directory = null)
        {
            if (row == null || string.IsNullOrWhiteSpace(row.Coin))
            {
                return false;
            }

            string path = BuildCsvPath(row.EventUtc, directory);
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

                File.AppendAllText(
                    path,
                    FormatRow(row, includeGateColumns: HeaderHasGateColumns(path)) + Environment.NewLine,
                    Encoding.UTF8);
            }

            return true;
        }

        public static int TryAppendMany(IReadOnlyList<PredictiveFundingShadowRow> rows, string directory = null)
        {
            if (rows == null || rows.Count == 0)
            {
                return 0;
            }

            int written = 0;
            for (int i = 0; i < rows.Count; i++)
            {
                if (TryAppend(rows[i], directory))
                {
                    written++;
                }
            }

            return written;
        }

        public static bool HeaderHasGateColumns(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return true;
            }

            try
            {
                using var reader = new StreamReader(path, Encoding.UTF8);
                string first = reader.ReadLine() ?? string.Empty;
                return first.IndexOf("gate_reason", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch
            {
                return false;
            }
        }

        public static string FormatRow(PredictiveFundingShadowRow row, bool includeGateColumns = true)
        {
            string Esc(string s) =>
                string.IsNullOrEmpty(s) ? string.Empty : s.Replace(',', ';').Replace('\n', ' ');

            string D(decimal v) => v.ToString(CultureInfo.InvariantCulture);
            string T(DateTime utc) =>
                utc.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

            string core = string.Join(",",
                T(row.EventUtc),
                Esc(row.Coin),
                Esc(row.LongExchange),
                Esc(row.ShortExchange),
                Esc(row.SecurityName),
                D(row.RateLong),
                D(row.RateShort),
                D(row.SpreadFund),
                D(row.VelLong),
                D(row.VelShort),
                D(row.AccelLong),
                D(row.AccelShort),
                D(row.SpreadVelocity),
                D(row.SpreadAcceleration),
                row.SecsToFunding.ToString(CultureInfo.InvariantCulture),
                row.PeriodSec.ToString(CultureInfo.InvariantCulture),
                row.InKillZone ? "1" : "0",
                row.HistoryWarm ? "1" : "0",
                row.SignalEnter ? "1" : "0",
                Esc(row.SignalReason),
                D(row.Confidence),
                D(row.ExpectedEdgeBps));

            if (!includeGateColumns)
            {
                return core;
            }

            return core + "," + (row.GateEnter ? "1" : "0") + "," + Esc(row.GateReason);
        }

        public static PredictiveFundingShadowRow BuildRow(
            PredictiveFundingHistoryStore history,
            string coin,
            string securityName,
            string longExchange,
            string shortExchange,
            decimal rateLong,
            decimal rateShort,
            DateTime nextFundingUtc,
            int periodSeconds,
            DateTime nowUtc,
            PredictiveBotGateParams? gateParams = null)
        {
            PredictiveCarrySnapshot snap = PredictiveFundingSignalLogic.BuildSnapshot(
                history,
                longExchange,
                shortExchange,
                securityName,
                rateLong,
                rateShort,
                nextFundingUtc,
                periodSeconds,
                nowUtc);

            PredictiveBotGateParams gate = gateParams ?? PredictiveBotGateParams.Default;

            bool kill = PredictiveFundingSignalLogic.IsInKillZone(
                snap.SecsToFunding,
                snap.PeriodSec,
                gate.KillBeforeSec,
                gate.KillAfterSec);

            PredictiveFundingSignalResult signal = PredictiveFundingSignalLogic.EvaluateCarry(
                snap.Spread,
                snap.SpreadVelocity,
                snap.SpreadAcceleration,
                snap.SecsToFunding,
                snap.PeriodSec,
                snap.HistoryWarm);

            bool gateWarm = PredictiveFundingSignalLogic.IsGateHistoryWarm(
                snap.Warm15,
                snap.Warm30,
                gate.MinAcceleration);

            PredictiveFundingSignalResult botGate = PredictiveFundingSignalLogic.EvaluateBotGate(
                snap.Spread,
                snap.SpreadVelocity,
                snap.SpreadAcceleration,
                snap.VelLong,
                snap.VelShort,
                snap.SecsToFunding,
                snap.PeriodSec,
                gateWarm,
                gate.MinVelocity,
                gate.MaxVelocity,
                gate.MinAcceleration,
                gate.KillBeforeSec,
                gate.KillAfterSec,
                gate.RequireDiv);

            return new PredictiveFundingShadowRow
            {
                EventUtc = nowUtc,
                Coin = coin ?? string.Empty,
                LongExchange = longExchange ?? string.Empty,
                ShortExchange = shortExchange ?? string.Empty,
                SecurityName = securityName ?? string.Empty,
                RateLong = rateLong,
                RateShort = rateShort,
                SpreadFund = snap.Spread,
                VelLong = snap.VelLong,
                VelShort = snap.VelShort,
                AccelLong = snap.AccelLong,
                AccelShort = snap.AccelShort,
                SpreadVelocity = snap.SpreadVelocity,
                SpreadAcceleration = snap.SpreadAcceleration,
                SecsToFunding = snap.SecsToFunding,
                PeriodSec = snap.PeriodSec,
                InKillZone = kill,
                HistoryWarm = snap.HistoryWarm,
                SignalEnter = signal.ShouldEnter,
                SignalReason = signal.Reason,
                GateEnter = botGate.ShouldEnter,
                GateReason = botGate.Reason,
                Confidence = signal.Confidence,
                ExpectedEdgeBps = signal.ExpectedEdgeBps
            };
        }

        /// <summary>
        /// Досев ring из shadow CSV (file-only, без REST). Ключи как в файле (LongEx|security).
        /// </summary>
        public static int TrySeedHistory(
            PredictiveFundingHistoryStore store,
            string directory,
            DateTime nowUtc,
            TimeSpan lookback)
        {
            if (store == null || lookback <= TimeSpan.Zero)
            {
                return 0;
            }

            DateTime fromUtc = nowUtc.ToUniversalTime() - lookback;
            int added = 0;
            DateTime[] days = { fromUtc.Date, nowUtc.ToUniversalTime().Date };
            var seenDays = new HashSet<DateTime>();

            foreach (DateTime day in days)
            {
                if (!seenDays.Add(day))
                {
                    continue;
                }

                string path = BuildCsvPath(day, directory);
                if (!File.Exists(path))
                {
                    continue;
                }

                try
                {
                    using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var reader = new StreamReader(fs, Encoding.UTF8);
                    string header = reader.ReadLine();
                    if (string.IsNullOrEmpty(header))
                    {
                        continue;
                    }

                    string[] names = header.Split(',');
                    int iUtc = IndexOf(names, "event_utc");
                    int iLong = IndexOf(names, "long_exchange");
                    int iShort = IndexOf(names, "short_exchange");
                    int iSec = IndexOf(names, "security");
                    int iRl = IndexOf(names, "rate_long");
                    int iRs = IndexOf(names, "rate_short");
                    if (iUtc < 0 || iLong < 0 || iShort < 0 || iSec < 0 || iRl < 0 || iRs < 0)
                    {
                        continue;
                    }

                    while (!reader.EndOfStream)
                    {
                        string line = reader.ReadLine();
                        if (string.IsNullOrWhiteSpace(line))
                        {
                            continue;
                        }

                        string[] parts = line.Split(',');
                        if (parts.Length <= Math.Max(iUtc, Math.Max(iRs, iSec)))
                        {
                            continue;
                        }

                        if (!DateTime.TryParse(
                                parts[iUtc],
                                CultureInfo.InvariantCulture,
                                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                                out DateTime eventUtc)
                            || eventUtc < fromUtc)
                        {
                            continue;
                        }

                        string security = parts[iSec].Trim();
                        if (string.IsNullOrEmpty(security))
                        {
                            continue;
                        }

                        decimal.TryParse(parts[iRl], NumberStyles.Float, CultureInfo.InvariantCulture, out decimal rateLong);
                        decimal.TryParse(parts[iRs], NumberStyles.Float, CultureInfo.InvariantCulture, out decimal rateShort);
                        store.Add(PredictiveFundingHistoryStore.MakeKey(parts[iLong], security), eventUtc, rateLong);
                        store.Add(PredictiveFundingHistoryStore.MakeKey(parts[iShort], security), eventUtc, rateShort);
                        added += 2;
                    }
                }
                catch
                {
                    // файл занят / битая строка — не валим старт
                }
            }

            return added;
        }

        private static int IndexOf(string[] names, string column)
        {
            for (int i = 0; i < names.Length; i++)
            {
                if (string.Equals(names[i].Trim(), column, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }

            return -1;
        }
    }

    public readonly struct PredictiveBotGateParams
    {
        public decimal MinVelocity { get; init; }
        public decimal MaxVelocity { get; init; }
        public decimal MinAcceleration { get; init; }
        public int KillBeforeSec { get; init; }
        public int KillAfterSec { get; init; }
        public bool RequireDiv { get; init; }

        public static PredictiveBotGateParams Default => new PredictiveBotGateParams
        {
            MinVelocity = PredictiveFundingSignalLogic.DefaultMinVelocity,
            MaxVelocity = PredictiveFundingSignalLogic.DefaultMaxVelocity,
            MinAcceleration = PredictiveFundingSignalLogic.DefaultMinAcceleration,
            KillBeforeSec = PredictiveFundingSignalLogic.DefaultKillZoneBeforeSec,
            KillAfterSec = PredictiveFundingSignalLogic.DefaultKillZoneAfterSec,
            RequireDiv = false
        };
    }
}
