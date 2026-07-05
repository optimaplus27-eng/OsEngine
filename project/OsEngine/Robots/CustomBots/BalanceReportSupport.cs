/**
 * Слепки балансов подключённых бирж OsEngine, CSV-хранилище и формирование отчётов.
 */
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using OsEngine.Entity;
using OsEngine.Market;
using OsEngine.Market.Servers;

namespace OsEngine.Robots.Arbitrage
{
    public enum BalanceReportKind
    {
        CurrentBrief,
        CurrentDetailed,
        OverviewBrief,
        OverviewDetailed
    }

    public sealed class BalanceSnapshot
    {
        public DateTime TimestampUtc { get; set; }
        public Dictionary<string, decimal> ExchangeBalances { get; } =
            new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);

        public decimal Total =>
            ExchangeBalances.TryGetValue(BalanceSnapshotStore.TotalExchangeKey, out decimal total)
                ? total
                : ExchangeBalances.Values.Sum();

        // Слепок «осмысленный», только если хотя бы одна биржа имеет ПОЛОЖИТЕЛЬНЫЙ баланс.
        // Недостаточно наличия ключа биржи: после старта/реконнекта сервер бывает в статусе
        // Connect, но портфели ещё не прогружены (баланс 0) — такой нулевой слепок нельзя
        // ни записывать, ни использовать в сравнении «было/стало» (даёт ложный «стало $0.00 (-100%)»).
        public bool HasFunds =>
            ExchangeBalances.Any(kv =>
                !string.Equals(kv.Key, BalanceSnapshotStore.TotalExchangeKey, StringComparison.OrdinalIgnoreCase)
                && kv.Value > 0m);
    }

    public static class BalanceSnapshotCollector
    {
        public static BalanceSnapshot CollectLive(IEnumerable<string> excludedExchanges = null)
        {
            var excluded = BuildExclusionSet(excludedExchanges);
            var snapshot = new BalanceSnapshot
            {
                TimestampUtc = DateTime.UtcNow
            };

            List<IServer> servers = ServerMaster.GetServers();
            if (servers == null || servers.Count == 0)
            {
                snapshot.ExchangeBalances[BalanceSnapshotStore.TotalExchangeKey] = 0m;
                return snapshot;
            }

            decimal grandTotal = 0m;

            foreach (IServer server in servers)
            {
                if (server == null || server.ServerStatus != ServerConnectStatus.Connect)
                {
                    continue;
                }

                string exchangeName = GetExchangeName(server);
                if (excluded.Contains(exchangeName))
                {
                    continue;
                }

                decimal serverTotal = 0m;
                List<Portfolio> portfolios = server.Portfolios;
                if (portfolios != null)
                {
                    foreach (Portfolio portfolio in portfolios)
                    {
                        serverTotal += GetPortfolioBalanceUsd(portfolio);
                    }
                }

                if (snapshot.ExchangeBalances.ContainsKey(exchangeName))
                {
                    snapshot.ExchangeBalances[exchangeName] += serverTotal;
                }
                else
                {
                    snapshot.ExchangeBalances[exchangeName] = serverTotal;
                }

                grandTotal += serverTotal;
            }

            snapshot.ExchangeBalances[BalanceSnapshotStore.TotalExchangeKey] = grandTotal;
            return snapshot;
        }

        private static HashSet<string> BuildExclusionSet(IEnumerable<string> excludedExchanges)
        {
            var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (excludedExchanges == null)
            {
                return excluded;
            }

            foreach (string item in excludedExchanges)
            {
                if (!string.IsNullOrWhiteSpace(item))
                {
                    excluded.Add(item.Trim());
                }
            }

            return excluded;
        }

        public static string GetExchangeName(IServer server)
        {
            if (!string.IsNullOrWhiteSpace(server.ServerNameAndPrefix))
            {
                return server.ServerNameAndPrefix.Trim();
            }

            return server.ServerType.ToString();
        }

        public static decimal GetPortfolioBalanceUsd(Portfolio portfolio)
        {
            if (portfolio == null)
            {
                return 0m;
            }

            decimal equity = portfolio.ValueCurrent + portfolio.UnrealizedPnl;
            if (equity > 1m)
            {
                return equity;
            }

            List<PositionOnBoard> positions = portfolio.GetPositionOnBoard();
            if (positions == null || positions.Count == 0)
            {
                return equity;
            }

            PositionOnBoard usdt = positions.FirstOrDefault(p =>
                string.Equals(p.SecurityNameCode, "USDT", StringComparison.OrdinalIgnoreCase));

            if (usdt != null)
            {
                return usdt.ValueCurrent + usdt.ValueBlocked + portfolio.UnrealizedPnl;
            }

            return positions.Sum(p => p.ValueCurrent + p.ValueBlocked) + portfolio.UnrealizedPnl;
        }
    }

    public static class BalanceSnapshotStore
    {
        public const string TotalExchangeKey = "TOTAL";
        private const string CsvHeader = "timestamp_utc;exchange;balance_usd";

        public static void AppendSnapshot(string path, BalanceSnapshot snapshot)
        {
            if (snapshot == null)
            {
                return;
            }

            EnsureDirectory(path);

            bool writeHeader = !File.Exists(path) || new FileInfo(path).Length == 0;
            var lines = new List<string>();
            if (writeHeader)
            {
                lines.Add(CsvHeader);
            }

            lines.AddRange(BuildSnapshotLines(snapshot));
            File.AppendAllLines(path, lines, Encoding.UTF8);
        }

        /// <summary>
        /// Записывает «лучший слепок за час», СЛИВАЯ с ранее записанными строками этого же момента
        /// (timestamp) по каждой бирже: положительное новое значение замещает старое, а ноль
        /// (биржа в статусе Connect, но портфель ещё не прогружен / реконнект) НЕ затирает ранее
        /// снятый положительный баланс. Так частичный нулевой баланс одной биржи не попадает в
        /// отчёт и не даёт ложных «потерь»/заниженного TOTAL. Строки других слотов не трогаются.
        /// </summary>
        public static void UpsertSnapshot(string path, BalanceSnapshot snapshot)
        {
            if (snapshot == null)
            {
                return;
            }

            EnsureDirectory(path);

            string timestamp = FormatTimestamp(snapshot.TimestampUtc);
            var merged = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
            var preserved = new List<string>();

            if (File.Exists(path))
            {
                foreach (string rawLine in File.ReadLines(path, Encoding.UTF8))
                {
                    string line = rawLine?.Trim();
                    if (string.IsNullOrEmpty(line)
                        || line.StartsWith("timestamp_utc", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string[] parts = line.Split(';');
                    if (parts.Length < 3)
                    {
                        continue;
                    }

                    if (!string.Equals(parts[0].Trim(), timestamp, StringComparison.Ordinal))
                    {
                        preserved.Add(line); // строки других слотов сохраняем как есть
                        continue;
                    }

                    string existingExchange = UnescapeCsv(parts[1]);
                    if (string.Equals(existingExchange, TotalExchangeKey, StringComparison.OrdinalIgnoreCase))
                    {
                        continue; // TOTAL пересчитаем заново
                    }

                    if (decimal.TryParse(parts[2], NumberStyles.Any, CultureInfo.InvariantCulture, out decimal existingValue))
                    {
                        merged[existingExchange] = existingValue;
                    }
                }
            }

            foreach (KeyValuePair<string, decimal> pair in snapshot.ExchangeBalances)
            {
                if (string.Equals(pair.Key, TotalExchangeKey, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (pair.Value > 0m)
                {
                    merged[pair.Key] = pair.Value;            // свежее положительное значение замещает
                }
                else if (!merged.ContainsKey(pair.Key))
                {
                    merged[pair.Key] = 0m;                    // ноль лишь добавляет ключ, но не затирает
                }
            }

            var mergedSnapshot = new BalanceSnapshot { TimestampUtc = snapshot.TimestampUtc };
            foreach (KeyValuePair<string, decimal> pair in merged)
            {
                mergedSnapshot.ExchangeBalances[pair.Key] = pair.Value;
            }
            mergedSnapshot.ExchangeBalances[TotalExchangeKey] = merged.Values.Sum();

            var output = new List<string> { CsvHeader };
            output.AddRange(preserved);
            output.AddRange(BuildSnapshotLines(mergedSnapshot));
            File.WriteAllLines(path, output, Encoding.UTF8);
        }

        private static void EnsureDirectory(string path)
        {
            string directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }
        }

        private static string FormatTimestamp(DateTime utc) =>
            utc.ToString("yyyy-MM-ddTHH:mm:ss'Z'", CultureInfo.InvariantCulture);

        private static List<string> BuildSnapshotLines(BalanceSnapshot snapshot)
        {
            string timestamp = FormatTimestamp(snapshot.TimestampUtc);
            var lines = new List<string>();

            foreach (KeyValuePair<string, decimal> pair in snapshot.ExchangeBalances
                         .Where(p => !string.Equals(p.Key, TotalExchangeKey, StringComparison.OrdinalIgnoreCase))
                         .OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
            {
                lines.Add($"{timestamp};{EscapeCsv(pair.Key)};{pair.Value.ToString(CultureInfo.InvariantCulture)}");
            }

            lines.Add($"{timestamp};{TotalExchangeKey};{snapshot.Total.ToString(CultureInfo.InvariantCulture)}");
            return lines;
        }

        public static List<BalanceSnapshot> LoadSnapshots(string path)
        {
            var result = new List<BalanceSnapshot>();
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return result;
            }

            var grouped = new Dictionary<DateTime, BalanceSnapshot>();

            foreach (string rawLine in File.ReadLines(path, Encoding.UTF8))
            {
                string line = rawLine?.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith("timestamp_utc", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string[] parts = line.Split(';');
                if (parts.Length < 3)
                {
                    continue;
                }

                if (!DateTime.TryParse(parts[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTime timestamp))
                {
                    continue;
                }

                if (!decimal.TryParse(parts[2], NumberStyles.Any, CultureInfo.InvariantCulture, out decimal balance))
                {
                    continue;
                }

                timestamp = DateTime.SpecifyKind(timestamp, DateTimeKind.Utc);

                if (!grouped.TryGetValue(timestamp, out BalanceSnapshot snapshot))
                {
                    snapshot = new BalanceSnapshot { TimestampUtc = timestamp };
                    grouped[timestamp] = snapshot;
                }

                snapshot.ExchangeBalances[UnescapeCsv(parts[1])] = balance;
            }

            result.AddRange(grouped.Values.OrderBy(s => s.TimestampUtc));
            return result;
        }

        private static string EscapeCsv(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            return value.Contains(';') ? value.Replace(";", ",") : value;
        }

        private static string UnescapeCsv(string value) => value ?? string.Empty;
    }

    public static class BalanceReportBuilder
    {
        public static string Build(
            BalanceReportKind kind,
            string csvPath,
            int compareHoursAgo,
            out string error)
        {
            error = null;
            List<BalanceSnapshot> snapshots = BalanceSnapshotStore.LoadSnapshots(csvPath);

            // Игнорируем «нулевые» слепки (нет ни одной биржи с положительным балансом —
            // биржи были отключены либо портфели не успели прогрузиться). Иначе такой слепок
            // становится «текущим» и портит сравнение ложным «стало $0.00 (-100%)».
            snapshots = snapshots.Where(s => s.HasFunds).ToList();

            if (snapshots.Count == 0)
            {
                error = "Нет валидных слепков баланса в CSV. Дождитесь снимка с подключёнными биржами (HH:00 UTC).";
                return null;
            }

            BalanceSnapshot current = snapshots[snapshots.Count - 1];
            bool isHourly = kind is BalanceReportKind.CurrentBrief or BalanceReportKind.CurrentDetailed;
            int hoursBack = isHourly ? 1 : compareHoursAgo;
            BalanceSnapshot previous = FindSnapshotHoursAgo(snapshots, current, hoursBack);

            if (previous == null)
            {
                string period = isHourly ? "час" : $"{compareHoursAgo} ч";
                error = $"Недостаточно истории для сравнения ({period} назад).";
                return null;
            }

            bool detailed = kind is BalanceReportKind.CurrentDetailed or BalanceReportKind.OverviewDetailed;
            string periodLabel = isHourly ? "час-к-часу" : "день-ко-дню";

            var sb = new StringBuilder();
            AppendHeader(sb, TitleFor(kind), periodLabel, current.TimestampUtc, previous.TimestampUtc);

            if (detailed)
            {
                AppendDetailedComparison(sb, current, previous);
            }
            else
            {
                AppendBriefComparison(sb, current, previous);
            }

            return sb.ToString().TrimEnd();
        }

        // Названия согласованы с кнопками второго Telegram-бота (Отчёт/Сводка × кратко/подробно).
        private static string TitleFor(BalanceReportKind kind) => kind switch
        {
            BalanceReportKind.CurrentBrief => "Отчёт кратко",
            BalanceReportKind.CurrentDetailed => "Отчёт подробно",
            BalanceReportKind.OverviewBrief => "Сводка кратко",
            BalanceReportKind.OverviewDetailed => "Сводка подробно",
            _ => "Отчёт"
        };

        private static void AppendHeader(
            StringBuilder sb,
            string title,
            string periodLabel,
            DateTime nowUtc,
            DateTime beforeUtc)
        {
            sb.AppendLine("💰 BALANCE REPORT");
            sb.AppendLine($"📋 {title} · {periodLabel}");
            sb.AppendLine($"🕐 сейчас: {FormatTimestampShort(nowUtc)} UTC");
            sb.AppendLine($"🕖 было:   {FormatTimestampShort(beforeUtc)} UTC");
            sb.AppendLine(Separator);
        }

        private const string Separator = "━━━━━━━━━━━━━━━━━━━━━";

        /// <summary>
        /// Отчёт по текущим балансам «здесь и сейчас» (live, без сравнения с историей).
        /// Используется как ответ на кнопку/команду, когда в CSV ещё нет двух слепков для дельт.
        /// </summary>
        public static string BuildLiveCurrent(
            BalanceReportKind kind,
            IEnumerable<string> excludedExchanges,
            string note = null)
        {
            BalanceSnapshot live = BalanceSnapshotCollector.CollectLive(excludedExchanges);
            bool detailed = kind is BalanceReportKind.CurrentDetailed or BalanceReportKind.OverviewDetailed;

            var sb = new StringBuilder();
            sb.AppendLine("💰 BALANCE REPORT");
            sb.AppendLine($"📋 {TitleFor(kind)} · live");
            sb.AppendLine($"🕐 сейчас: {FormatTimestampShort(live.TimestampUtc)} UTC");
            if (!string.IsNullOrEmpty(note))
            {
                sb.AppendLine(note);
            }
            sb.AppendLine(Separator);

            decimal total = GetExchangeBalance(live, BalanceSnapshotStore.TotalExchangeKey);

            if (detailed)
            {
                IEnumerable<string> exchanges = live.ExchangeBalances.Keys
                    .Where(k => !string.Equals(k, BalanceSnapshotStore.TotalExchangeKey, StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(k => k, StringComparer.OrdinalIgnoreCase);

                foreach (string exchange in exchanges)
                {
                    sb.AppendLine($"🏦 {exchange}");
                    sb.AppendLine($"   ${FormatMoney(GetExchangeBalance(live, exchange))}");
                }

                sb.AppendLine(Separator);
            }

            sb.AppendLine($"💼 ИТОГО: ${FormatMoney(total)}");

            return sb.ToString().TrimEnd();
        }

        public static BalanceSnapshot FindSnapshotHoursAgo(
            IReadOnlyList<BalanceSnapshot> snapshots,
            BalanceSnapshot current,
            int hoursAgo)
        {
            if (snapshots == null || snapshots.Count == 0 || current == null || hoursAgo <= 0)
            {
                return null;
            }

            DateTime target = current.TimestampUtc.AddHours(-hoursAgo);
            const double toleranceMinutes = 45;

            return snapshots
                .Where(s => s.TimestampUtc < current.TimestampUtc
                            && Math.Abs((s.TimestampUtc - target).TotalMinutes) <= toleranceMinutes)
                .OrderBy(s => Math.Abs((s.TimestampUtc - target).TotalMinutes))
                .ThenByDescending(s => s.TimestampUtc)
                .FirstOrDefault();
        }

        private static void AppendBriefComparison(StringBuilder sb, BalanceSnapshot current, BalanceSnapshot previous)
        {
            BalanceChange total = BuildChange(
                BalanceSnapshotStore.TotalExchangeKey,
                GetExchangeBalance(current, BalanceSnapshotStore.TotalExchangeKey),
                GetExchangeBalance(previous, BalanceSnapshotStore.TotalExchangeKey));

            AppendEntityBlock(sb, "💼", "ИТОГО", total);
        }

        private static void AppendDetailedComparison(StringBuilder sb, BalanceSnapshot current, BalanceSnapshot previous)
        {
            IEnumerable<string> exchanges = current.ExchangeBalances.Keys
                .Concat(previous.ExchangeBalances.Keys)
                .Where(k => !string.Equals(k, BalanceSnapshotStore.TotalExchangeKey, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (string exchange in exchanges)
            {
                BalanceChange change = BuildChange(
                    exchange,
                    GetExchangeBalance(current, exchange),
                    GetExchangeBalance(previous, exchange));
                AppendEntityBlock(sb, "🏦", change.Name, change);
            }

            sb.AppendLine(Separator);
            BalanceChange total = BuildChange(
                BalanceSnapshotStore.TotalExchangeKey,
                GetExchangeBalance(current, BalanceSnapshotStore.TotalExchangeKey),
                GetExchangeBalance(previous, BalanceSnapshotStore.TotalExchangeKey));
            AppendEntityBlock(sb, "💼", "ИТОГО", total);
        }

        /// <summary>
        /// Блок одной сущности (биржа/итог): «было → стало» + дельта с трендовым emoji.
        /// Формат не зависит от моноширинного выравнивания — читается одинаково в любом Telegram-клиенте.
        /// </summary>
        private static void AppendEntityBlock(StringBuilder sb, string icon, string name, BalanceChange change)
        {
            string display = string.Equals(name, BalanceSnapshotStore.TotalExchangeKey, StringComparison.OrdinalIgnoreCase)
                ? "ИТОГО"
                : name;

            sb.AppendLine($"{icon} {display}");
            sb.AppendLine(
                $"   ${FormatMoney(change.BeforeUsd)} → ${FormatMoney(change.NowUsd)}   " +
                $"{TrendDot(change.DeltaUsd)} {SignedMoney(change.DeltaUsd)} {FormatDelta(change)}");
        }

        // Индикатор изменения баланса: 🟢 рост, 🔴 падение, 🔵 без изменений.
        private static string TrendDot(decimal delta) =>
            delta > 0m ? "🟢" : delta < 0m ? "🔴" : "🔵";

        // База ниже этого порога считается «стартовой заглушкой» (слепок без полного коннекта),
        // а процент при кратном росте — неинформативным. В обоих случаях показываем «н/д».
        private const decimal MinBaselineForPercentUsd = 1m;
        private const decimal MaxMeaningfulPercent = 1000m;

        private static bool IsPercentMeaningful(BalanceChange change) =>
            change.BeforeUsd > MinBaselineForPercentUsd &&
            // «было > 0 → стало 0» почти всегда означает недоступность биржи в момент снимка
            // (реконнект/портфель не прогружен), а не реальную потерю всех денег → показываем «н/д».
            change.NowUsd > 0m &&
            Math.Abs(change.DeltaPercent) <= MaxMeaningfulPercent;

        private static string FormatDelta(BalanceChange change) =>
            IsPercentMeaningful(change) ? $"({SignedPercent(change.DeltaPercent)})" : "(н/д)";

        private static string SignedMoney(decimal value)
        {
            string sign = value > 0m ? "+" : value < 0m ? "-" : string.Empty;
            return $"{sign}${FormatMoney(value)}";
        }

        private static string SignedPercent(decimal percent)
        {
            string sign = percent > 0m ? "+" : percent < 0m ? "-" : string.Empty;
            return $"{sign}{Math.Abs(percent).ToString("F2", CultureInfo.InvariantCulture)}%";
        }

        private static decimal GetExchangeBalance(BalanceSnapshot snapshot, string exchange)
        {
            if (snapshot?.ExchangeBalances == null)
            {
                return 0m;
            }

            return snapshot.ExchangeBalances.TryGetValue(exchange, out decimal value) ? value : 0m;
        }

        private static BalanceChange BuildChange(string name, decimal now, decimal before)
        {
            decimal delta = now - before;
            decimal percent = before != 0m ? delta / before * 100m : 0m;
            return new BalanceChange(name, now, before, delta, percent);
        }

        private static string FormatMoney(decimal value) =>
            Math.Abs(value).ToString("N2", CultureInfo.InvariantCulture);

        private static string FormatTimestampShort(DateTime utc) =>
            utc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

        private readonly struct BalanceChange
        {
            public BalanceChange(string name, decimal nowUsd, decimal beforeUsd, decimal deltaUsd, decimal deltaPercent)
            {
                Name = name;
                NowUsd = nowUsd;
                BeforeUsd = beforeUsd;
                DeltaUsd = deltaUsd;
                DeltaPercent = deltaPercent;
            }

            public string Name { get; }
            public decimal NowUsd { get; }
            public decimal BeforeUsd { get; }
            public decimal DeltaUsd { get; }
            public decimal DeltaPercent { get; }
        }
    }

    public static class BalanceReportTiming
    {
        public static bool IsScheduledDayTimeReached(
            DateTime nowUtc,
            int scheduledHour,
            int scheduledMinute,
            DateTime lastCompletedUtc)
        {
            if (nowUtc.Hour < scheduledHour || (nowUtc.Hour == scheduledHour && nowUtc.Minute < scheduledMinute))
            {
                return false;
            }

            if (lastCompletedUtc == DateTime.MinValue)
            {
                return true;
            }

            return lastCompletedUtc.Date < nowUtc.Date;
        }
    }

    public static class BalanceReportMessenger
    {
        public const int TelegramMaxMessageLength = 4000;

        public static IEnumerable<string> SplitForTelegram(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                yield break;
            }

            if (text.Length <= TelegramMaxMessageLength)
            {
                yield return text;
                yield break;
            }

            string[] lines = text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
            var chunk = new StringBuilder();

            foreach (string line in lines)
            {
                string candidate = chunk.Length == 0 ? line : chunk + Environment.NewLine + line;
                if (candidate.Length > TelegramMaxMessageLength && chunk.Length > 0)
                {
                    yield return chunk.ToString();
                    chunk.Clear();
                    chunk.Append(line);
                }
                else
                {
                    if (chunk.Length > 0)
                    {
                        chunk.AppendLine();
                    }

                    chunk.Append(line);
                }
            }

            if (chunk.Length > 0)
            {
                yield return chunk.ToString();
            }
        }
    }

    /// <summary>
    /// Снимок позиций на board-портфелях подключённых бирж (live, как вкладка «Портфель»).
    /// </summary>
    public sealed class PortfolioPositionsSnapshot
    {
        public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;

        public List<PortfolioPositionsRow> Rows { get; } = new List<PortfolioPositionsRow>();
    }

    public sealed class PortfolioPositionsRow
    {
        public string ServerName { get; set; } = string.Empty;

        public string PortfolioNumber { get; set; } = string.Empty;

        public decimal ValueBegin { get; set; }

        public decimal ValueCurrent { get; set; }

        public decimal ValueBlocked { get; set; }

        public decimal UnrealizedPnl { get; set; }

        public List<PositionOnBoard> Positions { get; } = new List<PositionOnBoard>();
    }

    /// <summary>
    /// Сбор позиций напрямую из ServerMaster / IServer.Portfolios (не из journal бота).
    /// Логика видимости строк — как в ServerMasterPortfoliosPainter.PaintPortfolio.
    /// </summary>
    public static class PortfolioPositionsCollector
    {
        public static PortfolioPositionsSnapshot CollectLive(IEnumerable<string> excludedExchanges = null)
        {
            var excluded = BuildExclusionSet(excludedExchanges);
            var snapshot = new PortfolioPositionsSnapshot
            {
                TimestampUtc = DateTime.UtcNow
            };

            List<IServer> servers = ServerMaster.GetServers();
            if (servers == null || servers.Count == 0)
            {
                return snapshot;
            }

            foreach (IServer server in servers)
            {
                if (server == null || server.ServerStatus != ServerConnectStatus.Connect)
                {
                    continue;
                }

                string exchangeName = BalanceSnapshotCollector.GetExchangeName(server);
                if (excluded.Contains(exchangeName))
                {
                    continue;
                }

                List<Portfolio> portfolios = server.Portfolios;
                if (portfolios == null)
                {
                    continue;
                }

                foreach (Portfolio portfolio in portfolios)
                {
                    if (portfolio == null || string.Equals(portfolio.Number, "FinamVirtual", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (!ShouldIncludePortfolio(portfolio))
                    {
                        continue;
                    }

                    var row = new PortfolioPositionsRow
                    {
                        ServerName = !string.IsNullOrWhiteSpace(portfolio.ServerUniqueName)
                            ? portfolio.ServerUniqueName.Trim()
                            : exchangeName,
                        PortfolioNumber = portfolio.Number ?? string.Empty,
                        ValueBegin = portfolio.ValueBegin,
                        ValueCurrent = portfolio.ValueCurrent,
                        ValueBlocked = portfolio.ValueBlocked,
                        UnrealizedPnl = portfolio.UnrealizedPnl
                    };

                    List<PositionOnBoard> positions = portfolio.GetPositionOnBoard();
                    if (positions != null)
                    {
                        foreach (PositionOnBoard pos in positions)
                        {
                            if (pos != null && IsPositionVisible(pos))
                            {
                                row.Positions.Add(pos);
                            }
                        }
                    }

                    snapshot.Rows.Add(row);
                }
            }

            snapshot.Rows.Sort((a, b) =>
                string.Compare(a.ServerName, b.ServerName, StringComparison.OrdinalIgnoreCase));

            return snapshot;
        }

        public static bool ShouldIncludePortfolio(Portfolio portfolio)
        {
            if (portfolio == null)
            {
                return false;
            }

            if (portfolio.ValueBegin != 0m || portfolio.ValueCurrent != 0m || portfolio.ValueBlocked != 0m)
            {
                return true;
            }

            List<PositionOnBoard> positions = portfolio.GetPositionOnBoard();
            if (positions == null)
            {
                return false;
            }

            for (int i = 0; i < positions.Count; i++)
            {
                if (positions[i] != null && IsPositionVisible(positions[i]))
                {
                    return true;
                }
            }

            return false;
        }

        public static bool IsPositionVisible(PositionOnBoard position)
        {
            if (position == null)
            {
                return false;
            }

            return position.ValueBegin != 0m
                || position.ValueCurrent != 0m
                || position.ValueBlocked != 0m;
        }

        private static HashSet<string> BuildExclusionSet(IEnumerable<string> excludedExchanges)
        {
            var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (excludedExchanges == null)
            {
                return excluded;
            }

            foreach (string item in excludedExchanges)
            {
                if (!string.IsNullOrWhiteSpace(item))
                {
                    excluded.Add(item.Trim());
                }
            }

            return excluded;
        }
    }

    public static class PortfolioPositionsReportBuilder
    {
        private const string Separator = "━━━━━━━━━━━━━━━━━━━━━";

        public static string Build(PortfolioPositionsSnapshot snapshot)
        {
            if (snapshot == null)
            {
                return "⚠️ Нет данных портфеля.";
            }

            var sb = new StringBuilder();
            sb.AppendLine("📋 ПОЗИЦИИ НА БИРЖАХ");
            sb.AppendLine($"🕐 {FormatTimestamp(snapshot.TimestampUtc)} UTC");
            sb.AppendLine(Separator);

            if (snapshot.Rows.Count == 0)
            {
                sb.AppendLine("⚠️ Нет подключённых бирж или портфели пусты.");
                return sb.ToString().TrimEnd();
            }

            foreach (PortfolioPositionsRow row in snapshot.Rows)
            {
                sb.AppendLine($"🏦 {row.ServerName} · {row.PortfolioNumber}");
                sb.AppendLine(
                    $"   Сейчас: {FormatDecimal(row.ValueCurrent)} | " +
                    $"Блок: {FormatDecimal(row.ValueBlocked)} | " +
                    $"uPnL: {FormatSignedDecimal(row.UnrealizedPnl)}");

                if (row.Positions.Count == 0)
                {
                    sb.AppendLine("   (нет открытых позиций)");
                    sb.AppendLine();
                    continue;
                }

                foreach (PositionOnBoard pos in row.Positions
                             .OrderBy(p => p.SecurityNameCode, StringComparer.OrdinalIgnoreCase))
                {
                    sb.AppendLine(
                        $"   · {pos.SecurityNameCode}  vol {FormatDecimal(pos.ValueCurrent)}  " +
                        $"uPnL {FormatSignedDecimal(pos.UnrealizedPnl)}");
                }

                sb.AppendLine();
            }

            return sb.ToString().TrimEnd();
        }

        private static string FormatTimestamp(DateTime utc) =>
            utc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

        private static string FormatDecimal(decimal value) =>
            value.ToString("0.########", CultureInfo.InvariantCulture);

        private static string FormatSignedDecimal(decimal value)
        {
            if (value > 0m)
            {
                return "+" + FormatDecimal(value);
            }

            if (value < 0m)
            {
                return FormatDecimal(value);
            }

            return "0";
        }
    }
}
