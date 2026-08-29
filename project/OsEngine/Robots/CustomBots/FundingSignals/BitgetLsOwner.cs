/*
 * Пакет E: один владелец Bitget L/S на процесс.
 * Сканеры / snapshot / squeeze только читают hub и ставят символ в очередь.
 * REST account-long-short / position-long-short — только этот crawler, вне funding-окна.
 * После refresh символ кладётся в хвост (round-robin, cap 400) — ~2 с/монета (зазор acct/top AcctTopGapMs).
 *
 * Память: одна Queue+Dictionary (cap 400), один Task+CTS на процесс (как hub).
 * Не Clear в DeleteBot. AutoStart=false в тестах — цикл не стартует.
 */
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace OsEngine.Robots.Arbitrage.FundingSignals
{
    public static class BitgetLsOwnerLogic
    {
        public const int IntervalMs = 2000;
        /// <summary>Зазор acct→top внутри монеты (throttle bitget ~60мс). Цикл 2с/монета, не 4с.</summary>
        public const int AcctTopGapMs = 80;
        public const int MaxQueue = 400;
        public const int MaxQueuedAgeSec = 1800;

        public static bool IsBitget(string exchangeId)
        {
            return string.Equals(exchangeId?.Trim(), "bitget", StringComparison.OrdinalIgnoreCase);
        }

        public static bool ShouldAllowDirectLsRest(string exchangeId, bool isOwnerScope)
        {
            if (!IsBitget(exchangeId))
            {
                return true;
            }

            return isOwnerScope;
        }

        public static bool ShouldPauseCrawl(
            DateTime nowUtc,
            bool openWindowGuardEnabled,
            int intervalHours,
            TimeSpan pre,
            TimeSpan post)
        {
            if (!openWindowGuardEnabled)
            {
                return false;
            }

            return ExchangeRestThrottle.IsInOpenWindow(nowUtc, intervalHours, pre, post);
        }

        public static string NormalizeSymbol(string symbol)
        {
            return (symbol ?? string.Empty).Trim().ToUpperInvariant();
        }
    }

    /// <summary>FIFO очередь символов с cap и TTL. Без сети.</summary>
    public sealed class BitgetLsOwnerQueue
    {
        private readonly object _sync = new object();
        private readonly Queue<string> _order = new Queue<string>();
        private readonly Dictionary<string, DateTime> _enqueuedAt =
            new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        public int Count
        {
            get
            {
                lock (_sync)
                {
                    return _order.Count;
                }
            }
        }

        public bool Contains(string symbol)
        {
            string key = BitgetLsOwnerLogic.NormalizeSymbol(symbol);
            if (key.Length == 0)
            {
                return false;
            }

            lock (_sync)
            {
                return _enqueuedAt.ContainsKey(key);
            }
        }

        public bool Offer(string symbol, DateTime nowUtc, int maxQueue, int maxAgeSec)
        {
            string key = BitgetLsOwnerLogic.NormalizeSymbol(symbol);
            if (key.Length == 0)
            {
                return false;
            }

            lock (_sync)
            {
                PruneExpiredUnlocked(nowUtc, maxAgeSec);
                if (_enqueuedAt.ContainsKey(key))
                {
                    return false;
                }

                while (_order.Count >= Math.Max(1, maxQueue) && _order.Count > 0)
                {
                    string dropped = _order.Dequeue();
                    _enqueuedAt.Remove(dropped);
                }

                _order.Enqueue(key);
                _enqueuedAt[key] = nowUtc;
                return true;
            }
        }

        public bool TryTake(DateTime nowUtc, int maxAgeSec, out string symbol)
        {
            lock (_sync)
            {
                while (_order.Count > 0)
                {
                    string key = _order.Dequeue();
                    if (!_enqueuedAt.TryGetValue(key, out DateTime enqueuedUtc))
                    {
                        continue;
                    }

                    _enqueuedAt.Remove(key);
                    if ((nowUtc - enqueuedUtc).TotalSeconds > maxAgeSec)
                    {
                        continue;
                    }

                    symbol = key;
                    return true;
                }
            }

            symbol = null;
            return false;
        }

        public void Clear()
        {
            lock (_sync)
            {
                _order.Clear();
                _enqueuedAt.Clear();
            }
        }

        private void PruneExpiredUnlocked(DateTime nowUtc, int maxAgeSec)
        {
            if (_order.Count == 0)
            {
                return;
            }

            int n = _order.Count;
            for (int i = 0; i < n; i++)
            {
                string key = _order.Dequeue();
                if (!_enqueuedAt.TryGetValue(key, out DateTime enqueuedUtc))
                {
                    continue;
                }

                if ((nowUtc - enqueuedUtc).TotalSeconds > maxAgeSec)
                {
                    _enqueuedAt.Remove(key);
                    continue;
                }

                _order.Enqueue(key);
            }
        }
    }

    /// <summary>Process-wide crawler. REST только отсюда.</summary>
    public static class BitgetLsOwner
    {
        private static readonly BitgetLsOwnerQueue Queue = new BitgetLsOwnerQueue();
        private static readonly object StartLock = new object();
        private static readonly AsyncLocal<bool> OwnerScope = new AsyncLocal<bool>();
        private static readonly CancellationTokenSource Cts = new CancellationTokenSource();
        private static readonly FundingRestFetchOptions FetchOptions = new FundingRestFetchOptions
        {
            RequestDelayMs = 0,
            TimeoutSeconds = 15,
            FetchMarketMetrics = true,
            ValidateTradableInstruments = false
        };

        private static bool _started;

        /// <summary>false в unit-тестах — Enqueue не стартует HTTP-цикл.</summary>
        public static bool AutoStart { get; set; } = true;

        public static bool Enabled { get; set; } = true;

        public static bool IsOwnerScope => OwnerScope.Value;

        public static int PendingCount => Queue.Count;

        public static IDisposable BeginOwnerScope()
        {
            bool prev = OwnerScope.Value;
            OwnerScope.Value = true;
            return new OwnerScopeToken(prev);
        }

        public static bool Enqueue(string symbol)
        {
            if (!Enabled || string.IsNullOrWhiteSpace(symbol))
            {
                return false;
            }

            bool offered = Queue.Offer(
                symbol,
                DateTime.UtcNow,
                BitgetLsOwnerLogic.MaxQueue,
                BitgetLsOwnerLogic.MaxQueuedAgeSec);
            if (offered)
            {
                EnsureStarted();
            }

            return offered;
        }

        public static void ClearPending()
        {
            Queue.Clear();
        }

        private static void EnsureStarted()
        {
            if (!AutoStart || _started)
            {
                return;
            }

            lock (StartLock)
            {
                if (_started || !AutoStart)
                {
                    return;
                }

                _started = true;
                _ = Task.Factory.StartNew(
                    () => RunLoopAsync(Cts.Token),
                    Cts.Token,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default);
            }
        }

        private static async Task RunLoopAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    if (!Enabled)
                    {
                        await Task.Delay(BitgetLsOwnerLogic.IntervalMs, cancellationToken)
                            .ConfigureAwait(false);
                        continue;
                    }

                    DateTime now = DateTime.UtcNow;
                    if (BitgetLsOwnerLogic.ShouldPauseCrawl(
                            now,
                            ExchangeRestThrottle.OpenWindowGuardEnabled,
                            ExchangeRestThrottle.FundingIntervalHours,
                            ExchangeRestThrottle.OpenWindowPre,
                            ExchangeRestThrottle.OpenWindowPost))
                    {
                        await Task.Delay(BitgetLsOwnerLogic.IntervalMs, cancellationToken)
                            .ConfigureAwait(false);
                        continue;
                    }

                    if (ExchangeRestThrottle.IsInBackoff("bitget", now, out DateTime until))
                    {
                        int waitMs = (int)Math.Clamp(
                            (until - now).TotalMilliseconds,
                            BitgetLsOwnerLogic.IntervalMs,
                            30_000);
                        await Task.Delay(waitMs, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    if (!Queue.TryTake(
                            now,
                            BitgetLsOwnerLogic.MaxQueuedAgeSec,
                            out string symbol))
                    {
                        await Task.Delay(BitgetLsOwnerLogic.IntervalMs, cancellationToken)
                            .ConfigureAwait(false);
                        continue;
                    }

                    try
                    {
                        using (BeginOwnerScope())
                        using (ExchangeRestThrottle.BeginBackgroundScope())
                        using (ExchangeRestThrottle.BeginSource("bitget-ls-owner"))
                        {
                            await ExchangeMarketMetricsFetcher.RefreshBitgetLsOwnedAsync(
                                    symbol,
                                    FetchOptions,
                                    cancellationToken)
                                .ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        // Round-robin: держим universe в очереди (cap 400), не простаиваем до следующего scan Enqueue.
                        if (!cancellationToken.IsCancellationRequested)
                        {
                            Enqueue(symbol);
                        }
                    }

                    await Task.Delay(BitgetLsOwnerLogic.IntervalMs, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch
                {
                    try
                    {
                        await Task.Delay(BitgetLsOwnerLogic.IntervalMs, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                }
            }
        }

        private sealed class OwnerScopeToken : IDisposable
        {
            private readonly bool _previous;
            private bool _disposed;

            public OwnerScopeToken(bool previous)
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
                OwnerScope.Value = _previous;
            }
        }
    }
}
