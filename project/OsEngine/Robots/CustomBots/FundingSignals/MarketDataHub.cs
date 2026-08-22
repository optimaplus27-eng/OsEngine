/*
 * Общий слой рыночных данных для всех Smart Money / Carry / PumpDump ботов ОДНОГО процесса OsEngine.
 *
 * Три статических компонента (оптимизация нагрузки на API, Фазы 1–2):
 *   1. ExchangeRestThrottle        — глобальный per-host троттл + backoff на 429/418.
 *                                    Единая точка: FundingRestFetcher.GetJsonDocumentAsync проходит здесь,
 *                                    поэтому все боты процесса автоматически делят бюджет лимитов биржи.
 *   2. MarketMetricsHub            — общий кэш метрик (L/S, OI, volume) с TTL по типу метрики.
 *                                    L/S fresh 300с; Bitget/OKX при 429 — last-good 15 мин (не писать 0).
 *                                    Убирает дубли live-запросов executor-ов к данным, которые сканер
 *                                    уже получил (данные L/S на биржах обновляются раз в ~5 мин).
 *   3. BitgetLsOwner               — один crawler Bitget L/S (2 с/запрос, вне funding-окна).
 *                                    Остальные боты только hub + очередь, без account-long-short.
 *   4. SharedTradableInstrumentsRegistry — один общий TradableInstrumentsCache на процесс
 *                                    (каталоги инструментов тянутся 1×, а не 3× по числу сканеров).
 *
 * Топология: single-instance — координируются только боты ВНУТРИ одного процесса OsEngine.exe.
 * Троттл + backoff рассчитаны на общий бюджет лимитов /IP всех ботов процесса и на всплески
 * вокруг funding-границы (settlement) от одновременных сканеров/executor-ов ЭТОГО процесса.
 */
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace OsEngine.Robots.Arbitrage.FundingSignals
{
    /// <summary>Приоритет REST-запроса для «сглаживания» батча вокруг funding-окна.</summary>
    public enum RestPriority
    {
        /// <summary>Сигнальный/критичный путь (funding-скан, live-оценка) — приоритет у границы.</summary>
        Normal = 0,

        /// <summary>Фон (каталоги инструментов, чужие сканеры) — уступает бюджет у funding-границы.</summary>
        Background = 1
    }

    /// <summary>
    /// Глобальный (на процесс) троттл публичного REST по хостам бирж + адаптивный backoff на 429/418.
    /// Ограничивает суммарную частоту запросов ВСЕХ ботов процесса к каждой бирже, чтобы не словить бан
    /// при общем IP. Не держит блокировок во время сетевого I/O — только резервирует «слот» времени.
    /// </summary>
    public static class ExchangeRestThrottle
    {
        private sealed class HostGate
        {
            public readonly SemaphoreSlim Sync = new SemaphoreSlim(1, 1);
            public readonly int MinIntervalMs;
            public DateTime NextAllowedUtc = DateTime.MinValue;
            public DateTime BackoffUntilUtc = DateTime.MinValue;
            public DateTime LastThrottleUtc = DateTime.MinValue;
            public int ConsecutiveThrottleHits;

            public HostGate(int minIntervalMs)
            {
                MinIntervalMs = minIntervalMs;
            }
        }

        // Минимальный интервал между запросами к хосту (мс), общий для всех ботов процесса.
        // Подобран с запасом под самые жёсткие публичные лимиты /IP (2026):
        //   binance ~40 req/s, bybit ~120 req/s, okx ~10 req/s (узкое место), bitget ~20 req/s.
        private static readonly ConcurrentDictionary<string, HostGate> Gates =
            new ConcurrentDictionary<string, HostGate>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Глобальный выключатель (на случай отладки). По умолчанию троттл включён.</summary>
        public static bool Enabled { get; set; } = true;

        // ── Сглаживание батча вокруг funding-окна (A+B+C) ───────────────────────────────
        // Цель: не ловить 429 в момент settlement (общий бюджет лимитов /IP одновременных
        // сканеров и executor-ов ЭТОГО процесса), из-за которого open-gate отсеивает монеты
        // («REST 429 backoff Ns») и мы пропускаем окна открытия. Три механизма: (C) джиттер
        // рассинхронизирует всплески, (A) фон притормаживается у funding-границы, (B) фон
        // уступает приоритетному пути. Калибровка — под single-instance (второго процесса нет).

        /// <summary>Включить «тихое окно» у funding-границы (A). true — по умолчанию.</summary>
        public static bool OpenWindowGuardEnabled { get; set; } = true;

        /// <summary>Период funding в часах (сетка границ 00/08/16 UTC при 8h).</summary>
        public static int FundingIntervalHours { get; set; } = 8;

        /// <summary>За сколько до границы начинается «тихое окно».</summary>
        public static TimeSpan OpenWindowPre { get; set; } = TimeSpan.FromMinutes(7);

        /// <summary>Сколько после границы длится «тихое окно».</summary>
        public static TimeSpan OpenWindowPost { get; set; } = TimeSpan.FromMinutes(3);

        /// <summary>
        /// Во сколько раз растягивается min-интервал ФОНА в «тихом окне».
        /// Калибровка single-instance: 2.0 (при удалённом втором процессе всплеск у границы
        /// вдвое меньше, чем при двух процессах на одном IP, — фон тормозим мягче).
        /// </summary>
        public static double BackgroundQuietFactor { get; set; } = 2.0;

        /// <summary>Мягкое растягивание min-интервала ПРИОРИТЕТНОГО пути в «тихом окне».</summary>
        public static double NormalQuietFactor { get; set; } = 1.5;

        /// <summary>Доля min-интервала, добавляемая как случайный джиттер (рассинхрон всплесков).</summary>
        public static double JitterFraction { get; set; } = 0.25;

        // Амбиентный приоритет: код внутри BeginBackgroundScope() считается фоновым.
        // AsyncLocal протекает вниз по await-цепочке и в Task.Run-продолжения.
        private static readonly AsyncLocal<bool> _backgroundScope = new AsyncLocal<bool>();

        /// <summary>true, если текущий поток исполнения — внутри фонового scope.</summary>
        public static bool IsBackgroundScope => _backgroundScope.Value;

        /// <summary>
        /// Пометить всю вложенную REST-активность как фоновую (каталоги инструментов, чужие
        /// сканеры). У funding-границы такие запросы уступают бюджет хоста сигнальному пути.
        /// </summary>
        public static IDisposable BeginBackgroundScope()
        {
            bool prev = _backgroundScope.Value;
            _backgroundScope.Value = true;
            return new BackgroundScopeToken(prev);
        }

        private sealed class BackgroundScopeToken : IDisposable
        {
            private readonly bool _previous;
            private bool _disposed;

            public BackgroundScopeToken(bool previous)
            {
                _previous = previous;
            }

            public void Dispose()
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _backgroundScope.Value = _previous;
            }
        }

        /// <summary>Минуты до/от ближайшей funding-границы (0/8/16 UTC при 8h), &gt;= 0.</summary>
        public static double MinutesToNearestFundingBoundary(DateTime nowUtc, int intervalHours)
        {
            if (intervalHours <= 0)
            {
                intervalHours = 8;
            }

            double periodMin = intervalHours * 60.0;
            double mod = nowUtc.TimeOfDay.TotalMinutes % periodMin;
            return Math.Min(mod, periodMin - mod);
        }

        /// <summary>true, если now в «тихом окне» [граница-pre, граница+post].</summary>
        public static bool IsInOpenWindow(DateTime nowUtc, int intervalHours, TimeSpan pre, TimeSpan post)
        {
            if (intervalHours <= 0)
            {
                return false;
            }

            double periodMin = intervalHours * 60.0;
            double mod = nowUtc.TimeOfDay.TotalMinutes % periodMin;
            double afterBoundary = mod;              // прошло после прошлой границы
            double beforeBoundary = periodMin - mod; // осталось до следующей границы
            return beforeBoundary <= pre.TotalMinutes || afterBoundary <= post.TotalMinutes;
        }

        /// <summary>Множитель min-интервала с учётом приоритета и «тихого» окна (&gt;= 1.0).</summary>
        public static double IntervalFactor(bool background, bool inOpenWindow, double bgQuiet, double normalQuiet)
        {
            if (!inOpenWindow)
            {
                return 1.0;
            }

            return background ? Math.Max(1.0, bgQuiet) : Math.Max(1.0, normalQuiet);
        }

        /// <summary>Случайный джиттер (0..intervalMs*fraction) мс — только положительная добавка.</summary>
        public static int ComputeJitterMs(int intervalMs, double fraction)
        {
            if (intervalMs <= 0 || fraction <= 0)
            {
                return 0;
            }

            int max = (int)Math.Round(intervalMs * fraction);
            return max <= 0 ? 0 : Random.Shared.Next(0, max + 1);
        }

        // ── Инструментирование источников 429 ───────────────────────────────────────────
        // Цель: точно понять, КТО ловит 429 в окне открытия (scan / entry-squeeze L/S /
        // oi-exit refresh / catalog), чтобы чинить прицельно. Тег операции протекает через
        // AsyncLocal; при 429 агрегируем хиты по «tag|host|endpoint». Бот периодически
        // сбрасывает отчёт в лог через DrainThrottleReport().

        private static readonly AsyncLocal<string> _sourceTag = new AsyncLocal<string>();

        private static readonly ConcurrentDictionary<string, int> _throttleHits =
            new ConcurrentDictionary<string, int>(StringComparer.Ordinal);

        /// <summary>Текущий тег источника REST (для диагностики 429). Пусто → "untagged".</summary>
        public static string CurrentSourceTag => _sourceTag.Value;

        /// <summary>
        /// Пометить вложенную REST-активность тегом источника (scan / entry-squeeze / oi-exit …)
        /// для диагностики 429. Не влияет на приоритет (см. BeginBackgroundScope).
        /// </summary>
        public static IDisposable BeginSource(string tag)
        {
            string prev = _sourceTag.Value;
            _sourceTag.Value = tag;
            return new SourceTagToken(prev);
        }

        private sealed class SourceTagToken : IDisposable
        {
            private readonly string _previous;
            private bool _disposed;

            public SourceTagToken(string previous)
            {
                _previous = previous;
            }

            public void Dispose()
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _sourceTag.Value = _previous;
            }
        }

        /// <summary>Путь URL без query/хоста (для группировки 429 по типу эндпоинта).</summary>
        public static string ExtractEndpoint(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                return "?";
            }

            string s = url;
            int scheme = s.IndexOf("://", StringComparison.Ordinal);
            if (scheme >= 0)
            {
                int pathStart = s.IndexOf('/', scheme + 3);
                s = pathStart >= 0 ? s.Substring(pathStart) : "/";
            }

            int q = s.IndexOf('?');
            if (q >= 0)
            {
                s = s.Substring(0, q);
            }

            return string.IsNullOrEmpty(s) ? "/" : s;
        }

        /// <summary>Зафиксировать 429-хит по (tag|host|endpoint) для отчёта.</summary>
        private static void RecordThrottleHit(string url)
        {
            string tag = string.IsNullOrEmpty(_sourceTag.Value) ? "untagged" : _sourceTag.Value;
            string key = string.Concat(tag, "|", ResolveHostKey(url), "|", ExtractEndpoint(url));
            _throttleHits.AddOrUpdate(key, 1, (_, v) => v + 1);
        }

        /// <summary>
        /// Забрать и очистить агрегат 429 (топ источников по числу хитов, одной строкой).
        /// Пусто — если 429 не было. Бот вызывает периодически и пишет в лог.
        /// </summary>
        public static string DrainThrottleReport(int topN = 12)
        {
            if (_throttleHits.IsEmpty)
            {
                return string.Empty;
            }

            KeyValuePair<string, int>[] items = _throttleHits.ToArray();
            _throttleHits.Clear();
            Array.Sort(items, (a, b) => b.Value.CompareTo(a.Value));

            var parts = new List<string>();
            int total = 0;
            for (int i = 0; i < items.Length; i++)
            {
                total += items[i].Value;
                if (i < topN)
                {
                    parts.Add($"{items[i].Key}={items[i].Value}");
                }
            }

            return $"всего {total} за период; " + string.Join("; ", parts);
        }

        private static int MinIntervalForHost(string host)
        {
            switch (host)
            {
                case "binance": return 40;   // ~25 req/s из общего бюджета 40 req/s
                case "bybit": return 50;     // ~20 req/s из 120 req/s
                case "okx": return 130;      // ~7.7 req/s из 10 req/s (rubik L/S сюда же)
                case "bitget": return 60;    // ~16 req/s из 20 req/s
                default: return 100;
            }
        }

        /// <summary>binance/bybit/okx/bitget по хосту URL; иначе "other".</summary>
        public static string ResolveHostKey(string url)
        {
            if (string.IsNullOrEmpty(url))
            {
                return "other";
            }

            if (url.IndexOf("binance", StringComparison.OrdinalIgnoreCase) >= 0) return "binance";
            if (url.IndexOf("bybit", StringComparison.OrdinalIgnoreCase) >= 0) return "bybit";
            if (url.IndexOf("okx", StringComparison.OrdinalIgnoreCase) >= 0) return "okx";
            if (url.IndexOf("bitget", StringComparison.OrdinalIgnoreCase) >= 0) return "bitget";
            return "other";
        }

        private static HostGate GetGate(string host)
        {
            return Gates.GetOrAdd(host, h => new HostGate(MinIntervalForHost(h)));
        }

        /// <summary>Дождаться разрешённого «слота» для запроса к хосту URL (учитывает min-интервал и backoff).</summary>
        public static Task WaitAsync(string url, CancellationToken cancellationToken)
        {
            return WaitAsync(url, RestPriority.Normal, cancellationToken);
        }

        /// <summary>
        /// То же, но с явным приоритетом. У funding-границы фон растягивается сильнее (A),
        /// а каждый слот получает положительный джиттер (C) для рассинхронизации всплесков.
        /// Явный Background либо амбиентный BeginBackgroundScope() → фоновый путь.
        /// </summary>
        public static async Task WaitAsync(string url, RestPriority priority, CancellationToken cancellationToken)
        {
            if (!Enabled)
            {
                return;
            }

            HostGate gate = GetGate(ResolveHostKey(url));

            bool background = priority == RestPriority.Background || _backgroundScope.Value;
            bool inWindow = OpenWindowGuardEnabled &&
                IsInOpenWindow(DateTime.UtcNow, FundingIntervalHours, OpenWindowPre, OpenWindowPost);
            double factor = IntervalFactor(background, inWindow, BackgroundQuietFactor, NormalQuietFactor);
            int effectiveInterval = (int)Math.Round(gate.MinIntervalMs * factor);
            int jitter = ComputeJitterMs(effectiveInterval, JitterFraction);

            TimeSpan wait;
            await gate.Sync.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                DateTime now = DateTime.UtcNow;
                DateTime earliest = now;
                if (gate.BackoffUntilUtc > earliest)
                {
                    earliest = gate.BackoffUntilUtc;
                }

                if (gate.NextAllowedUtc > earliest)
                {
                    earliest = gate.NextAllowedUtc;
                }

                wait = earliest - now;
                gate.NextAllowedUtc = earliest.AddMilliseconds(effectiveInterval + jitter);
            }
            finally
            {
                gate.Sync.Release();
            }

            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>Дефолтный штраф без Retry-After (Binance/Bitget часто не шлют header).</summary>
        public static readonly TimeSpan DefaultBackoff = TimeSpan.FromSeconds(20);

        /// <summary>Потолок одного backoff-окна.</summary>
        public static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(5);

        /// <summary>Зарегистрировать 429/418: отодвинуть окно запросов к хосту на retryAfter (или дефолт).</summary>
        public static void NotifyThrottled(string url, TimeSpan? retryAfter)
        {
            // Диагностика: зафиксировать источник 429 (tag|host|endpoint) для отчёта.
            RecordThrottleHit(url);

            HostGate gate = GetGate(ResolveHostKey(url));
            TimeSpan penalty = retryAfter.HasValue && retryAfter.Value > TimeSpan.Zero
                ? retryAfter.Value
                : DefaultBackoff;

            // Повторные 429 подряд — эскалация ×1..4 (без роста бесконечно).
            int hits = Interlocked.Increment(ref gate.ConsecutiveThrottleHits);
            int factor = hits < 1 ? 1 : (hits > 4 ? 4 : hits);
            penalty = TimeSpan.FromMilliseconds(penalty.TotalMilliseconds * factor);

            if (penalty > MaxBackoff)
            {
                penalty = MaxBackoff;
            }

            DateTime until = DateTime.UtcNow.Add(penalty);
            // Не держим лок надолго: backoff-поле читается/пишется атомарно достаточно для наших целей.
            if (until > gate.BackoffUntilUtc)
            {
                gate.BackoffUntilUtc = until;
            }

            gate.LastThrottleUtc = DateTime.UtcNow;
        }

        /// <summary>true, если host/url сейчас в 429-backoff (для open-gate / skip REST).</summary>
        public static bool IsInBackoff(string hostOrUrl, DateTime nowUtc, out DateTime backoffUntilUtc)
        {
            backoffUntilUtc = DateTime.MinValue;
            if (string.IsNullOrWhiteSpace(hostOrUrl))
            {
                return false;
            }

            string host = hostOrUrl.IndexOf("://", StringComparison.Ordinal) >= 0
                ? ResolveHostKey(hostOrUrl)
                : hostOrUrl.Trim().ToLowerInvariant();

            HostGate gate = GetGate(host);
            backoffUntilUtc = gate.BackoffUntilUtc;
            if (backoffUntilUtc.Year <= 1970 || nowUtc >= backoffUntilUtc)
            {
                // Окно истекло — сбрасываем счётчик эскалации.
                Interlocked.Exchange(ref gate.ConsecutiveThrottleHits, 0);
                return false;
            }

            return true;
        }

        /// <summary>Самый поздний BackoffUntil среди известных хостов (для batch open-gate).</summary>
        public static DateTime GetLatestBackoffUntilUtc()
        {
            DateTime max = DateTime.MinValue;
            foreach (KeyValuePair<string, HostGate> kv in Gates)
            {
                if (kv.Value.BackoffUntilUtc > max)
                {
                    max = kv.Value.BackoffUntilUtc;
                }
            }

            return max;
        }
    }

    /// <summary>
    /// Общий (на процесс) кэш рыночных метрик с TTL по типу. Ключ: "{exchange}|{metric}|{symbol}".
    /// Используется live-путями executor-ов, чтобы не дублировать REST-запросы к данным,
    /// которые на биржах и так обновляются с шагом ~5 мин (L/S) / реже.
    /// </summary>
    public static class MarketMetricsHub
    {
        private readonly struct Entry
        {
            public readonly decimal Value;
            public readonly DateTime Utc;

            public Entry(decimal value, DateTime utc)
            {
                Value = value;
                Utc = utc;
            }
        }

        // Стандартные TTL по типам метрик (совпадают с гранулярностью данных на биржах).
        public const int TtlLsRatioSec = 300;   // L/S период 5m
        public const int TtlOpenInterestSec = 120;
        public const int TtlFundingSec = 60;
        /// <summary>Last-good L/S на Bitget/OKX при 429 (длиннее нативного 5m шага).</summary>
        public const int TtlLsStaleWhileRevalidateSec = 900;

        private const int MaxEntries = 20000;

        private static readonly ConcurrentDictionary<string, Entry> Cache =
            new ConcurrentDictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);

        public static bool Enabled { get; set; } = true;

        private static string Key(string exchange, string metric, string symbol)
        {
            return string.Concat(
                exchange?.Trim().ToLowerInvariant(),
                "|",
                metric,
                "|",
                symbol?.Trim().ToUpperInvariant());
        }

        /// <summary>Достать свежее (не старше ttlSeconds) значение метрики. false — промах/просрочка.</summary>
        public static bool TryGet(string exchange, string metric, string symbol, int ttlSeconds, out decimal value)
        {
            value = 0m;
            if (!Enabled || string.IsNullOrWhiteSpace(exchange) || string.IsNullOrWhiteSpace(symbol))
            {
                return false;
            }

            if (!Cache.TryGetValue(Key(exchange, metric, symbol), out Entry entry))
            {
                return false;
            }

            if ((DateTime.UtcNow - entry.Utc).TotalSeconds > ttlSeconds)
            {
                return false;
            }

            value = entry.Value;
            return true;
        }

        /// <summary>
        /// Свежее значение, иначе last-good не старше staleTtlSeconds (isStale=true).
        /// false — нет записи или оба TTL просрочены. 0 не хранится.
        /// </summary>
        public static bool TryGetAllowStale(
            string exchange,
            string metric,
            string symbol,
            int freshTtlSeconds,
            int staleTtlSeconds,
            out decimal value,
            out bool isStale)
        {
            value = 0m;
            isStale = false;
            if (!Enabled || string.IsNullOrWhiteSpace(exchange) || string.IsNullOrWhiteSpace(symbol))
            {
                return false;
            }

            if (!Cache.TryGetValue(Key(exchange, metric, symbol), out Entry entry))
            {
                return false;
            }

            double ageSec = (DateTime.UtcNow - entry.Utc).TotalSeconds;
            if (freshTtlSeconds >= 0 && ageSec <= freshTtlSeconds)
            {
                value = entry.Value;
                return true;
            }

            if (staleTtlSeconds >= 0 && ageSec <= staleTtlSeconds)
            {
                value = entry.Value;
                isStale = true;
                return true;
            }

            return false;
        }

        public static bool IsLsStaleRevalidateExchange(string exchangeId)
        {
            if (string.IsNullOrWhiteSpace(exchangeId))
            {
                return false;
            }

            string ex = exchangeId.Trim().ToLowerInvariant();
            return ex == "bitget" || ex == "okx";
        }

        /// <summary>Положить значение в кэш (только валидное &gt; 0).</summary>
        public static void Set(string exchange, string metric, string symbol, decimal value)
        {
            if (!Enabled || value <= 0m || string.IsNullOrWhiteSpace(exchange) || string.IsNullOrWhiteSpace(symbol))
            {
                return;
            }

            if (Cache.Count > MaxEntries)
            {
                Prune();
            }

            Cache[Key(exchange, metric, symbol)] = new Entry(value, DateTime.UtcNow);
        }

        private static void Prune()
        {
            DateTime cutoff = DateTime.UtcNow.AddSeconds(
                -Math.Max(TtlLsStaleWhileRevalidateSec, TtlOpenInterestSec) - 60);
            foreach (var kv in Cache)
            {
                if (kv.Value.Utc < cutoff)
                {
                    Cache.TryRemove(kv.Key, out _);
                }
            }

            // Если после чистки по возрасту всё ещё переполнено — сбрасываем целиком (защита от роста).
            if (Cache.Count > MaxEntries)
            {
                Cache.Clear();
            }
        }

        public static void Clear()
        {
            Cache.Clear();
        }
    }

    /// <summary>
    /// Partial hub hit для EnrichRowAsync: применяем свежие поля, REST только для промахов.
    /// Главный win — не перетягивать BitGet L/S (TTL 300с), когда протух только OI (TTL 120с).
    /// </summary>
    public readonly struct MarketMetricsEnrichNeeds
    {
        public MarketMetricsEnrichNeeds(bool needOiVol, bool needLs)
        {
            NeedOiVol = needOiVol;
            NeedLs = needLs;
        }

        public bool NeedOiVol { get; }
        public bool NeedLs { get; }
        public bool NeedAny => NeedOiVol || NeedLs;

        public static MarketMetricsEnrichNeeds All => new MarketMetricsEnrichNeeds(true, true);
        public static MarketMetricsEnrichNeeds None => new MarketMetricsEnrichNeeds(false, false);
    }

    /// <summary>
    /// PD Snapshot (BeginBackgroundScope): не бить OKX rubik L/S (всегда пусто).
    /// Bitget L/S REST — только <see cref="BitgetLsOwner"/> (пакет E); здесь NeedLs всегда false.
    /// </summary>
    public static class MarketMetricsSnapshotLsPolicy
    {
        public static MarketMetricsEnrichNeeds Apply(
            string exchangeId,
            bool isBackground,
            bool haveAcct,
            bool haveTop,
            MarketMetricsEnrichNeeds needs)
        {
            _ = haveAcct;
            _ = haveTop;
            if (!needs.NeedLs)
            {
                return needs;
            }

            string ex = exchangeId?.Trim().ToLowerInvariant();
            if (ex == "bitget")
            {
                return new MarketMetricsEnrichNeeds(needs.NeedOiVol, needLs: false);
            }

            if (isBackground && ex == "okx")
            {
                return new MarketMetricsEnrichNeeds(needs.NeedOiVol, needLs: false);
            }

            return needs;
        }
    }

    public static class MarketMetricsHubEnrichLogic
    {
        public static MarketMetricsEnrichNeeds ComputeNeeds(
            bool haveOi,
            bool haveVol,
            bool haveAcct,
            bool haveTop) =>
            new MarketMetricsEnrichNeeds(
                needOiVol: !haveOi || !haveVol,
                needLs: !haveAcct || !haveTop);

        public static void ApplyHubHits(
            FundingMetricsRow row,
            bool haveOi,
            decimal oi,
            bool haveVol,
            decimal vol,
            bool haveAcct,
            decimal acct,
            bool haveTop,
            decimal top)
        {
            if (row == null)
            {
                return;
            }

            if (haveOi)
            {
                row.OpenInterest = oi;
            }

            if (haveVol)
            {
                row.Volume24h = vol;
            }

            if (haveAcct)
            {
                row.LsRatioAccounts = acct;
            }

            if (haveTop)
            {
                row.LsRatioTop = top;
            }
        }
    }

    /// <summary>
    /// Общий на процесс реестр кэшей торгуемых инструментов. Все сканеры используют один и тот же
    /// экземпляр (кэш и так разбит по биржам внутри), поэтому каталоги подтягиваются один раз,
    /// а не по разу на каждого сканер-бота.
    /// </summary>
    public static class SharedTradableInstrumentsRegistry
    {
        private static readonly Lazy<TradableInstrumentsCache> _global =
            new Lazy<TradableInstrumentsCache>(() => new TradableInstrumentsCache(), LazyThreadSafetyMode.ExecutionAndPublication);

        /// <summary>Единый общий кэш инструментов для всех ботов процесса.</summary>
        public static TradableInstrumentsCache Global => _global.Value;
    }

    /// <summary>
    /// Общий helper для периодического сброса агрегата 429 в лог бота.
    /// Агрегат process-wide: первый бот, прошедший throttle-интервал, забирает отчёт через
    /// <see cref="ExchangeRestThrottle.DrainThrottleReport"/>; остальные в том же окне получают пусто.
    /// </summary>
    public static class Throttle429LogReporter
    {
        public static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(60);

        /// <summary>
        /// Если прошёл interval с прошлого вызова и есть 429-хиты — формирует строку
        /// «🔬 429 sources: …» и возвращает true. Иначе false (без спама).
        /// </summary>
        public static bool TryBuild(
            DateTime nowUtc,
            ref DateTime lastReportUtc,
            out string message,
            TimeSpan? interval = null)
        {
            message = null;
            TimeSpan gap = interval ?? DefaultInterval;
            if (lastReportUtc != DateTime.MinValue && (nowUtc - lastReportUtc) < gap)
            {
                return false;
            }

            lastReportUtc = nowUtc;
            string report = ExchangeRestThrottle.DrainThrottleReport();
            if (string.IsNullOrEmpty(report))
            {
                return false;
            }

            message = "🔬 429 sources: " + report;
            return true;
        }
    }
}
