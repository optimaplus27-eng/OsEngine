/*
 * Screener tab churn archives closed deals so history survives Clear()+Delete()
 * when tab numbers change (e.g. "94 PricePNLtab0" → "101 PricePNLtab0").
*/

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using OsEngine.Entity;
using JournalClass = OsEngine.Journal.Journal;

namespace OsEngine.Journal.Internal
{
    /// <summary>
    /// Архив закрытых сделок screener-вкладок: ключ = screenerBaseName + security,
    /// а не порядковый номер вкладки. При trim Clear() стирает журнал в памяти до Delete();
    /// поэтому архивируем из памяти в Clear() (IsCreatedByScreener), восстанавливаем в TryCreateTab.
    /// </summary>
    public static class ScreenerJournalArchive
    {
        public const string ArchiveFolder = @"Engine\JournalArchive";

        /// <summary>
        /// Вторичный снимок под TradeHistory (не зависит от numbered DealController).
        /// Для PnL-аналитики / recovery после trim.
        /// </summary>
        public const string AnalysisSnapshotFolder = @"Engine\Log\TradeHistory\Analysis\JournalSnapshots";

        public static string ResolveScreenerBaseName(string tabName)
        {
            if (string.IsNullOrWhiteSpace(tabName))
            {
                return string.Empty;
            }

            int sp = tabName.IndexOf(' ');
            return sp > 0 ? tabName.Substring(sp + 1).Trim() : tabName.Trim();
        }

        public static string SanitizeFileToken(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return "unknown";
            }

            char[] invalid = Path.GetInvalidFileNameChars();
            StringBuilder sb = new StringBuilder(value.Length);
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                bool bad = false;
                for (int j = 0; j < invalid.Length; j++)
                {
                    if (c == invalid[j])
                    {
                        bad = true;
                        break;
                    }
                }

                sb.Append(bad || c == ' ' ? '_' : c);
            }

            return sb.ToString();
        }

        public static string BuildArchivePath(string screenerBaseName, string securityName)
        {
            return Path.Combine(
                ArchiveFolder,
                SanitizeFileToken(screenerBaseName) + "__" + SanitizeFileToken(securityName) + ".deal.txt");
        }

        /// <summary>
        /// Сохранить Done-позиции в архив (merge по Number). Возвращает число добавленных строк.
        /// </summary>
        public static int TryArchiveClosedPositions(
            string tabName,
            string securityName,
            IList<Position> positions)
        {
            if (string.IsNullOrWhiteSpace(securityName) || positions == null || positions.Count == 0)
            {
                return 0;
            }

            string screenerBase = ResolveScreenerBaseName(tabName);
            if (string.IsNullOrWhiteSpace(screenerBase))
            {
                return 0;
            }

            try
            {
                if (!Directory.Exists(ArchiveFolder))
                {
                    Directory.CreateDirectory(ArchiveFolder);
                }

                string path = BuildArchivePath(screenerBase, securityName);
                Dictionary<int, string> byNumber = LoadArchiveDealLines(path);

                int added = 0;
                for (int i = 0; i < positions.Count; i++)
                {
                    Position pos = positions[i];
                    if (pos == null || pos.State != PositionStateType.Done)
                    {
                        continue;
                    }

                    if (!SecurityMatches(pos, securityName))
                    {
                        continue;
                    }

                    if (byNumber.ContainsKey(pos.Number))
                    {
                        continue;
                    }

                    byNumber[pos.Number] = pos.GetStringForSave().ToString();
                    added++;
                }

                if (added == 0 && File.Exists(path))
                {
                    // Даже без новых строк — освежить analytics-снимок (merge уже в byNumber).
                    TryWriteAnalysisSnapshot(screenerBase, securityName, byNumber);
                    return 0;
                }

                WriteArchiveDealLines(path, byNumber);
                TryWriteAnalysisSnapshot(screenerBase, securityName, byNumber);
                return added;
            }
            catch
            {
                return 0;
            }
        }

        private static void TryWriteAnalysisSnapshot(
            string screenerBaseName,
            string securityName,
            Dictionary<int, string> byNumber)
        {
            if (byNumber == null || byNumber.Count == 0)
            {
                return;
            }

            try
            {
                if (!Directory.Exists(AnalysisSnapshotFolder))
                {
                    Directory.CreateDirectory(AnalysisSnapshotFolder);
                }

                string path = Path.Combine(
                    AnalysisSnapshotFolder,
                    SanitizeFileToken(screenerBaseName) + "__" + SanitizeFileToken(securityName) + ".deal.txt");
                WriteArchiveDealLines(path, byNumber);
            }
            catch
            {
                // analytics secondary path — не роняем trim
            }
        }

        /// <summary>
        /// Восстановить Done-сделки из архива (+ осиротевших DealController) в живой журнал.
        /// </summary>
        public static int TryRestoreIntoJournal(
            JournalClass journal,
            string tabName,
            string securityName)
        {
            if (journal == null || string.IsNullOrWhiteSpace(securityName))
            {
                return 0;
            }

            string screenerBase = ResolveScreenerBaseName(tabName);
            if (string.IsNullOrWhiteSpace(screenerBase))
            {
                return 0;
            }

            try
            {
                HashSet<int> existing = CollectExistingNumbers(journal);
                List<string> dealLines = new List<string>();

                string archivePath = BuildArchivePath(screenerBase, securityName);
                Dictionary<int, string> archived = LoadArchiveDealLines(archivePath);
                foreach (KeyValuePair<int, string> kv in archived)
                {
                    dealLines.Add(kv.Value);
                }

                AppendOrphanDealControllerLines(screenerBase, securityName, dealLines);

                int restored = 0;
                for (int i = 0; i < dealLines.Count; i++)
                {
                    string line = dealLines[i];
                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue;
                    }

                    Position pos;
                    try
                    {
                        pos = new Position();
                        pos.SetDealFromString(line);
                    }
                    catch
                    {
                        continue;
                    }

                    if (pos.State != PositionStateType.Done)
                    {
                        continue;
                    }

                    if (!SecurityMatches(pos, securityName))
                    {
                        continue;
                    }

                    if (existing.Contains(pos.Number))
                    {
                        continue;
                    }

                    journal.SetNewDeal(pos);
                    existing.Add(pos.Number);
                    restored++;
                }

                if (restored > 0)
                {
                    // SetNewDeal used to put Done deals into OpenPositions (Active grid).
                    journal.NeedToUpdateStatePositions();
                    journal.Save();
                }

                return restored;
            }
            catch
            {
                return 0;
            }
        }

        public static bool SecurityMatches(Position position, string securityName)
        {
            if (position == null || string.IsNullOrWhiteSpace(securityName))
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(position.SecurityName)
                && string.Equals(position.SecurityName, securityName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // Fallback: serialised deal line embeds security name.
            try
            {
                string saved = position.GetStringForSave()?.ToString();
                return saved != null
                    && saved.IndexOf(securityName, StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch
            {
                return false;
            }
        }

        private static HashSet<int> CollectExistingNumbers(JournalClass journal)
        {
            HashSet<int> existing = new HashSet<int>();
            List<Position> all = journal.AllPosition;
            if (all == null)
            {
                return existing;
            }

            for (int i = 0; i < all.Count; i++)
            {
                if (all[i] != null)
                {
                    existing.Add(all[i].Number);
                }
            }

            return existing;
        }

        private static Dictionary<int, string> LoadArchiveDealLines(string path)
        {
            Dictionary<int, string> byNumber = new Dictionary<int, string>();
            if (!File.Exists(path))
            {
                return byNumber;
            }

            try
            {
                string[] lines = File.ReadAllLines(path);
                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i];
                    if (string.IsNullOrWhiteSpace(line)
                        || line.Equals("Percent", StringComparison.OrdinalIgnoreCase)
                        || line.Equals("None", StringComparison.OrdinalIgnoreCase)
                        || IsCommissionValueLine(line))
                    {
                        continue;
                    }

                    try
                    {
                        Position pos = new Position();
                        pos.SetDealFromString(line);
                        if (!byNumber.ContainsKey(pos.Number))
                        {
                            byNumber[pos.Number] = line;
                        }
                    }
                    catch
                    {
                        // skip corrupt line
                    }
                }
            }
            catch
            {
                // ignore
            }

            return byNumber;
        }

        private static void WriteArchiveDealLines(string path, Dictionary<int, string> byNumber)
        {
            StringBuilder sb = new StringBuilder();
            foreach (KeyValuePair<int, string> kv in byNumber)
            {
                sb.Append(kv.Value);
                sb.Append("\r\n");
            }

            File.WriteAllText(path, sb.ToString());
        }

        private static bool IsCommissionValueLine(string line)
        {
            // DealController header line 2 is decimal commission value.
            return decimal.TryParse(
                line.Replace(',', '.'),
                System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture,
                out _);
        }

        private static void AppendOrphanDealControllerLines(
            string screenerBaseName,
            string securityName,
            List<string> dealLines)
        {
            if (!Directory.Exists(@"Engine"))
            {
                return;
            }

            string suffix = " " + screenerBaseName + "DealController.txt";
            string[] files;
            try
            {
                files = Directory.GetFiles(@"Engine", "*" + screenerBaseName + "DealController.txt");
            }
            catch
            {
                return;
            }

            for (int f = 0; f < files.Length; f++)
            {
                string file = files[f];
                string name = Path.GetFileName(file) ?? string.Empty;
                if (!name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                    && !name.Equals(screenerBaseName + "DealController.txt", StringComparison.OrdinalIgnoreCase))
                {
                    // Accept "N ScreenerNameDealController.txt"
                    if (!name.EndsWith("DealController.txt", StringComparison.OrdinalIgnoreCase)
                        || name.IndexOf(screenerBaseName, StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        continue;
                    }
                }

                try
                {
                    string[] lines = File.ReadAllLines(file);
                    for (int i = 0; i < lines.Length; i++)
                    {
                        string line = lines[i];
                        if (string.IsNullOrWhiteSpace(line)
                            || line.IndexOf(securityName, StringComparison.OrdinalIgnoreCase) < 0)
                        {
                            continue;
                        }

                        if (line.IndexOf("#Done#", StringComparison.OrdinalIgnoreCase) < 0
                            && line.IndexOf("Done#", StringComparison.OrdinalIgnoreCase) < 0)
                        {
                            // Position serialisation embeds state; Done deals contain Done token.
                            if (!line.Contains("Done"))
                            {
                                continue;
                            }
                        }

                        dealLines.Add(line);
                    }
                }
                catch
                {
                    // skip unreadable orphan
                }
            }
        }
    }
}
