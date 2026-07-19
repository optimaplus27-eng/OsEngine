/*
 * Общий слой рыночных данных для всех Smart Money / Carry / PumpDump ботов ОДНОГО процесса OsEngine.
 *
 * Три статических компонента (см. согласованные Фазы 1–3 оптимизации API):
 *   1. ExchangeRestThrottle        — глобальный per-host троттл + backoff на 429/418.
 *                                    Единая точка: FundingRestFetcher.GetJsonDocumentAsync проходит здесь,
 *                                    поэтому все боты процесса автоматически делят бюджет лимитов биржи.
 *   2. MarketMetricsHub            — общий кэш метрик (L/S, OI, funding) с TTL по типу метрики.
 *                                    Убирает дубли live-запросов executor-ов к данным, которые сканер
 *                                    уже получил (данные L/S на биржах обновляются раз в ~5 мин).
 *   3. SharedTradableInstrumentsRegistry — один общий TradableInstrumentsCache на процесс
 *                                    (каталоги инструментов тянутся 1×, а не 3× по числу сканеров).
 *
 * ВАЖНО про межпроцессность: этот слой координирует только боты ВНУТРИ одного OsEngine.exe.
 * Второй инстанс (TEST/live) — отдельный процесс с тем же публичным IP; для него согласовано
 * разнесение расписаний сканов (staggering) + этот же троттл в каждом процессе, без прокси.
 */
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace OsEngine.Robots.Arbitrage.FundingSignals
{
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
        public static async Task WaitAsync(string url, CancellationToken cancellationToken)
        {
            if (!Enabled)
            {
                return;
            }

            HostGate gate = GetGate(ResolveHostKey(url));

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
                gate.NextAllowedUtc = earliest.AddMilliseconds(gate.MinIntervalMs);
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
            DateTime cutoff = DateTime.UtcNow.AddSeconds(-Math.Max(TtlLsRatioSec, TtlOpenInterestSec) - 60);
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
}
