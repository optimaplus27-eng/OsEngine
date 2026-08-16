/*
 *Your rights to use the code are governed by this license https://github.com/AlexWan/OsEngine/blob/master/LICENSE
 *Ваши права на использование кода регулируются данной лицензией http://o-s-a.net/doc/license_simple_engine.pdf
*/

using OsEngine.Logging;
using OsEngine.OsTrader.Panels;
using OsEngine.OsTrader;
using System;
using System.Collections.Generic;
using System.Threading;
using OsEngine.Entity;
using System.IO;

namespace OsEngine.Market.Servers
{
    public class ComparePositionsModule
    {
        public ComparePositionsModule(AServer server)
        {
            Server = server;

            Load();

            LoadIgnoredSecurities();

            Thread worker = new Thread(UpdaterThreadWorker);
            worker.Start();
        }

        public AServer Server;

        public ComparePositionsVerificationPeriod VerificationPeriod
        {
            get
            {
                return _verificationPeriod;
            }
            set
            {
                if (_verificationPeriod == value)
                {
                    return;
                }

                _verificationPeriod = value;
                Save();
            }
        }
        private ComparePositionsVerificationPeriod _verificationPeriod;

        public int TimeDelaySeconds = 20;

        public List<string> PortfoliosToWatch = new List<string>();

        public void Save()
        {
            try
            {
                using (StreamWriter writer = new StreamWriter(@"Engine\" + Server.ServerNameUnique + @"CompareModule.txt", false))
                {
                    writer.WriteLine(_verificationPeriod + "#" + TimeDelaySeconds);

                    for (int i = 0; i < PortfoliosToWatch.Count; i++)
                    {
                        writer.WriteLine(PortfoliosToWatch[i]);
                    }

                    writer.Close();
                }
            }
            catch
            {
                // ignore
            }
        }

        private void Load()
        {
            if (!File.Exists(@"Engine\" + Server.ServerNameUnique + @"CompareModule.txt"))
            {
                return;
            }
            try
            {
                using (StreamReader reader = new StreamReader(@"Engine\" + Server.ServerNameUnique + @"CompareModule.txt"))
                {
                    string[] firstSaveStr = reader.ReadLine().Split('#');

                    Enum.TryParse(firstSaveStr[0], out _verificationPeriod);

                    if (firstSaveStr.Length > 1
                        && string.IsNullOrEmpty(firstSaveStr[1]) == false)
                    {
                        TimeDelaySeconds = Convert.ToInt32(firstSaveStr[1]);
                    }

                    while (reader.EndOfStream == false)
                    {
                        string portfolio = reader.ReadLine();

                        if (string.IsNullOrEmpty(portfolio) == false)
                        {
                            PortfoliosToWatch.Add(portfolio);
                        }
                    }

                    reader.Close();
                }
            }
            catch
            {
                // ignore
            }
        }

        public List<ComparePositionsPortfolio> ComparePortfolios = new List<ComparePositionsPortfolio>();

        private DateTime _lastCheckTime = DateTime.MinValue;

        /// <summary>
        /// Throttle Telegram/User orphan alerts per portfolio|security (log Error still on each confirm).
        /// </summary>
        private static readonly TimeSpan OrphanAlertThrottle = TimeSpan.FromMinutes(15);

        private readonly Dictionary<string, DateTime> _lastOrphanAlertUtc =
            new Dictionary<string, DateTime>();

        private void UpdaterThreadWorker()
        {
            while (true)
            {
                try
                {
                    Thread.Sleep(3000);

                    if (MainWindow.ProccesIsWorked == false)
                    {
                        return;
                    }

                    if (Server.ServerStatus == ServerConnectStatus.Disconnect)
                    {
                        continue;
                    }

                    if (Server.LastStartServerTime.AddMinutes(1) > DateTime.Now)
                    {
                        continue;
                    }

                    int minutesAwait = 1;

                    if (_verificationPeriod == ComparePositionsVerificationPeriod.Min5)
                    {
                        minutesAwait = 5;
                    }
                    else if (_verificationPeriod == ComparePositionsVerificationPeriod.Min10)
                    {
                        minutesAwait = 10;
                    }
                    else if (_verificationPeriod == ComparePositionsVerificationPeriod.Min30)
                    {
                        minutesAwait = 30;
                    }

                    if (_lastCheckTime.AddMinutes(minutesAwait) > DateTime.Now)
                    {
                        continue;
                    }

                    _lastCheckTime = DateTime.Now;

                    List<string> watch = ResolvePortfoliosToCheck(out bool orphanOnlyFallback);
                    if (watch.Count == 0)
                    {
                        continue;
                    }

                    // 1 первая проверка. Пока не высылаем ошибку.

                    bool haveErrorInSomePortfolio = false;

                    List<ComparePositionsPortfolio> portfolios = UpdateCompareData();

                    for (int i = 0; portfolios != null && i < portfolios.Count; i++)
                    {
                        if (!IsPortfolioWatched(portfolios[i].PortfolioName, watch))
                        {
                            continue;
                        }

                        bool haveError = HaveErrorInPortfolio(
                            portfolios[i],
                            canSendErrorMessage: false,
                            orphanOnly: orphanOnlyFallback);

                        if (haveError)
                        {
                            haveErrorInSomePortfolio = true;
                        }
                    }

                    // 2 вторая проверка. Через N секунд. Если и тут ошибка - то высылаем

                    if (haveErrorInSomePortfolio == true)
                    {
                        Thread.Sleep(TimeDelaySeconds * 1000);

                        portfolios = UpdateCompareData();

                        for (int i = 0; portfolios != null && i < portfolios.Count; i++)
                        {
                            if (!IsPortfolioWatched(portfolios[i].PortfolioName, watch))
                            {
                                continue;
                            }

                            HaveErrorInPortfolio(
                                portfolios[i],
                                canSendErrorMessage: true,
                                orphanOnly: orphanOnlyFallback);
                        }
                    }

                    PruneOrphanAlertThrottle();
                }
                catch (Exception e)
                {
                    SendLogMessage(e.ToString(), LogMessageType.Error);
                    Thread.Sleep(10000);
                }
            }
        }

        /// <summary>
        /// Явный watch-list из UI; если пуст — все портфели сервера в orphan-only режиме
        /// (роботы 0, портфель ≠ 0), чтобы сироты вроде WAL/OKX ловились без галочки.
        /// </summary>
        private List<string> ResolvePortfoliosToCheck(out bool orphanOnlyFallback)
        {
            orphanOnlyFallback = false;

            if (PortfoliosToWatch.Count > 0)
            {
                return new List<string>(PortfoliosToWatch);
            }

            orphanOnlyFallback = true;
            return GetPortfolios();
        }

        private static bool IsPortfolioWatched(string portfolioName, List<string> watch)
        {
            if (string.IsNullOrEmpty(portfolioName) || watch == null)
            {
                return false;
            }

            for (int i = 0; i < watch.Count; i++)
            {
                if (watch[i] == portfolioName)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Сирота: у роботов нет позиции, на бирже есть (как WAL-USD short при robots=0).
        /// </summary>
        public static bool IsOrphanMismatch(ComparePositionsSecurity security)
        {
            if (security == null || security.Status != ComparePositionsStatus.Error)
            {
                return false;
            }

            bool robotsFlat =
                security.RobotsLong == 0m
                && security.RobotsShort == 0m
                && security.RobotsCommon == 0m;

            bool portfolioOpen =
                security.PortfolioLong != 0m
                || security.PortfolioShort != 0m
                || security.PortfolioCommon != 0m;

            return robotsFlat && portfolioOpen;
        }

        private bool HaveErrorInPortfolio(
            ComparePositionsPortfolio portfolio,
            bool canSendErrorMessage,
            bool orphanOnly)
        {
            if (portfolio == null)
            {
                return false;
            }

            if (portfolio.CompareSecurities == null
                || portfolio.CompareSecurities.Count == 0)
            {
                return false;
            }

            bool haveError = false;
            var orphanSecurities = new List<ComparePositionsSecurity>();
            var otherErrorSecurities = new List<ComparePositionsSecurity>();

            for (int i = 0; i < portfolio.CompareSecurities.Count; i++)
            {
                ComparePositionsSecurity security = portfolio.CompareSecurities[i];

                if (security.Status == ComparePositionsStatus.Normal)
                {
                    continue;
                }

                if (security.IsIgnored == true)
                {
                    continue;
                }

                if (IsOrphanMismatch(security))
                {
                    haveError = true;
                    orphanSecurities.Add(security);
                    continue;
                }

                if (orphanOnly)
                {
                    continue;
                }

                haveError = true;
                otherErrorSecurities.Add(security);
            }

            if (!haveError || !canSendErrorMessage)
            {
                return haveError;
            }

            for (int i = 0; i < orphanSecurities.Count; i++)
            {
                EmitOrphanAlert(portfolio.PortfolioName, orphanSecurities[i]);
            }

            if (otherErrorSecurities.Count > 0)
            {
                string message = Server.ServerNameUnique
                    + ". Error on compare securities in robot and portfolio \n";

                for (int i = 0; i < otherErrorSecurities.Count; i++)
                {
                    ComparePositionsSecurity security = otherErrorSecurities[i];
                    message += FormatSecurityCompareLine(security);
                }

                SendLogMessage(message, LogMessageType.Error);
            }

            return haveError;
        }

        private static string FormatSecurityCompareLine(ComparePositionsSecurity security)
        {
            string securityError = "Security: " + security.Security + "\n";
            securityError += "botsLong: " + security.RobotsLong;
            securityError += " botsShort: " + security.RobotsShort;
            securityError += " botsCommon: " + security.RobotsCommon + "\n";
            securityError += "portfolioLong: " + security.PortfolioLong;
            securityError += " portfolioShort: " + security.PortfolioShort;
            securityError += " portfolioCommon: " + security.PortfolioCommon + "\n";
            return securityError;
        }

        private void EmitOrphanAlert(string portfolioName, ComparePositionsSecurity security)
        {
            if (security == null)
            {
                return;
            }

            string throttleKey = (portfolioName ?? "") + "|" + (security.Security ?? "");
            DateTime nowUtc = DateTime.UtcNow;
            bool sendUserTelegram = true;

            if (_lastOrphanAlertUtc.TryGetValue(throttleKey, out DateTime last)
                && (nowUtc - last) < OrphanAlertThrottle)
            {
                sendUserTelegram = false;
            }
            else
            {
                _lastOrphanAlertUtc[throttleKey] = nowUtc;
            }

            string detail = FormatSecurityCompareLine(security);
            string errorMsg =
                "ORPHAN POSITION (robots=0, portfolio≠0)\n"
                + "Server: " + Server.ServerNameUnique + "\n"
                + "Portfolio: " + (portfolioName ?? "?") + "\n"
                + detail;

            SendLogMessage(errorMsg, LogMessageType.Error);

            if (!sendUserTelegram)
            {
                return;
            }

            // User → Telegram при включённом Telegram User Send On у лога сервера / Engine.
            string userMsg =
                "🚨 ORPHAN POSITION\n"
                + "Server: " + Server.ServerNameUnique + "\n"
                + "Portfolio: " + (portfolioName ?? "?") + "\n"
                + "Security: " + security.Security + "\n"
                + "Robots L/S/T: "
                + security.RobotsLong + " / " + security.RobotsShort + " / " + security.RobotsCommon + "\n"
                + "Portfolio L/S/T: "
                + security.PortfolioLong + " / " + security.PortfolioShort + " / " + security.PortfolioCommon + "\n"
                + "Закройте вручную или проверьте recovery/orphan-sweep.";

            SendLogMessage(userMsg, LogMessageType.User);
        }

        private void PruneOrphanAlertThrottle()
        {
            if (_lastOrphanAlertUtc.Count < 64)
            {
                return;
            }

            DateTime cutoff = DateTime.UtcNow - TimeSpan.FromHours(2);
            List<string> expired = null;

            foreach (KeyValuePair<string, DateTime> kv in _lastOrphanAlertUtc)
            {
                if (kv.Value < cutoff)
                {
                    if (expired == null)
                    {
                        expired = new List<string>();
                    }

                    expired.Add(kv.Key);
                }
            }

            if (expired == null)
            {
                return;
            }

            for (int i = 0; i < expired.Count; i++)
            {
                _lastOrphanAlertUtc.Remove(expired[i]);
            }
        }

        public List<ComparePositionsPortfolio> UpdateCompareData()
        {
            try
            {
                List<ComparePositionsPortfolio> result = new List<ComparePositionsPortfolio>();

                List<string> portfolios = GetPortfolios();

                if (portfolios.Count == 0)
                {
                    return result;
                }

                for (int i = 0; i < portfolios.Count; i++)
                {
                    ComparePositionsPortfolio newPortfolio = new ComparePositionsPortfolio();
                    newPortfolio.PortfolioName = portfolios[i];
                    newPortfolio.CompareSecurities = GetSecuritiesToPortfolio(newPortfolio.PortfolioName);

                    result.Add(newPortfolio);
                }

                return result;

            }
            catch (Exception e)
            {
                SendLogMessage(e.ToString(), LogMessageType.Error);
                return null;
            }
        }

        private List<string> GetPortfolios()
        {
            List<string> result = new List<string>();

            List<Portfolio> portfolios = Server.Portfolios;

            if (portfolios == null ||
                portfolios.Count == 0)
            {
                return result;
            }

            for (int i = 0; i < portfolios.Count; i++)
            {
                result.Add(portfolios[i].Number);
            }

            return result;
        }

        private List<ComparePositionsSecurity> GetSecuritiesToPortfolio(string portfolioName)
        {
            List<ComparePositionsSecurity> result = new List<ComparePositionsSecurity>();

            List<string> securities = GetSecuritiesWithPositions(portfolioName, Server.ServerNameUnique);

            IServerPermission permission = ServerMaster.GetServerPermission(Server.ServerType);

            if (permission != null)
            {
                string[] ignoreNames = permission.ManuallyClosePositionOnBoard_ExceptionPositionNames;

                for (int i = 0; ignoreNames != null && i < ignoreNames.Length; i++)
                {
                    for (int j = 0; j < securities.Count; j++)
                    {
                        if (securities[j] == ignoreNames[i])
                        {
                            securities.RemoveAt(j);
                            break;
                        }
                    }
                }
            }

            for (int i = 0; i < securities.Count; i++)
            {
                ComparePositionsSecurity newSecurity = CompareSecurity(securities[i], portfolioName);

                if (newSecurity.RobotsLong == 0 &&
                    newSecurity.RobotsShort == 0 &&
                    newSecurity.RobotsCommon == 0 &&
                    newSecurity.PortfolioLong == 0 &&
                    newSecurity.PortfolioShort == 0 &&
                    newSecurity.PortfolioCommon == 0)
                {
                    continue;
                }

                for (int j = 0; j < IgnoredSecurities.Count; j++)
                {
                    if (IgnoredSecurities[j].Security == newSecurity.Security)
                    {
                        newSecurity.IsIgnored = IgnoredSecurities[j].IsIgnored;
                    }
                }

                result.Add(newSecurity);
            }

            return result;
        }

        private ComparePositionsSecurity CompareSecurity(string securityName, string portfolioName)
        {
            ComparePositionsSecurity newSecurity = new ComparePositionsSecurity();
            newSecurity.Security = securityName;

            // 1 считаем позиции по роботам

            if (OsTraderMaster.Master == null)
            {
                return newSecurity;
            }

            List<BotPanel> bots = OsTraderMaster.Master.PanelsArray;

            List<Position> openPositions = new List<Position>();

            for (int i = 0; i < bots.Count; i++)
            {
                List<Position> curPositions = bots[i].OpenPositions;

                if (curPositions == null
                    || curPositions.Count == 0)
                {
                    continue;
                }

                for (int j = 0; j < curPositions.Count; j++)
                {
                    string pName = curPositions[j].PortfolioName;

                    if (string.IsNullOrEmpty(pName))
                    {
                        continue;
                    }

                    if (curPositions[j].SecurityName != securityName)
                    {
                        continue;
                    }

                    if (string.IsNullOrEmpty(curPositions[j].ServerName) == false
                        && curPositions[j].ServerName.Contains(Server.ServerNameUnique) == false)
                    {
                        continue;
                    }

                    if (pName == portfolioName
                        || portfolioName.Contains(pName))
                    {
                        openPositions.Add(curPositions[j]);
                    }
                }
            }

            decimal botsLongPoses = 0;
            decimal botsShortPoses = 0;

            for (int i = 0; i < openPositions.Count; i++)
            {
                if (openPositions[i].OpenVolume == 0)
                {
                    continue;
                }

                if (openPositions[i].Direction == Side.Buy)
                {
                    botsLongPoses += openPositions[i].OpenVolume;
                }
                else //if (openPositions[i].Direction == Side.Sell)
                {
                    botsShortPoses -= openPositions[i].OpenVolume;
                }
            }

            newSecurity.RobotsLong = botsLongPoses;
            newSecurity.RobotsShort = botsShortPoses;
            newSecurity.RobotsCommon = botsLongPoses - Math.Abs(botsShortPoses);

            // 2 считаем позиции по портфелям

            Portfolio myPortfolio = Server.GetPortfolioForName(portfolioName);

            decimal portfolioLongPoses = 0;
            decimal portfolioShortPoses = 0;
            decimal portfolioCommon = 0;

            if (myPortfolio != null)
            {
                List<PositionOnBoard> marketPositions = myPortfolio.GetPositionOnBoard();

                for (int i = 0; marketPositions != null && i < marketPositions.Count; i++)
                {
                    string curSecurity = marketPositions[i].SecurityNameCode;

                    if (curSecurity == securityName)
                    {
                        portfolioCommon = marketPositions[i].ValueCurrent;
                    }
                    else if (curSecurity.Replace("_SHORT", "") == securityName ||
                        curSecurity.Replace("_Short", "") == securityName)
                    {
                        portfolioShortPoses = marketPositions[i].ValueCurrent;
                    }
                    else if (curSecurity.Replace("_LONG", "") == securityName ||
                        curSecurity.Replace("_Long", "") == securityName)
                    {
                        portfolioLongPoses = marketPositions[i].ValueCurrent;
                    }
                    else if (curSecurity.Replace("_BOTH", "") == securityName ||
                         curSecurity.Replace("_Both", "") == securityName)
                    {
                        portfolioCommon = marketPositions[i].ValueCurrent;
                    }
                }

                newSecurity.PortfolioLong = portfolioLongPoses;
                newSecurity.PortfolioShort = portfolioShortPoses;
                newSecurity.PortfolioCommon = portfolioCommon;
            }

            // 3 сравниваем. Устанавливаем статусы

            if (newSecurity.PortfolioLong != 0
                || newSecurity.PortfolioShort != 0)
            { // биржа имеет внутри режим хеджирования, сверяем позиции учитывая это
                if (newSecurity.PortfolioShort != newSecurity.RobotsShort
                    || newSecurity.PortfolioLong != newSecurity.RobotsLong)
                {
                    newSecurity.Status = ComparePositionsStatus.Error;
                }
            }
            else
            {
                if (newSecurity.PortfolioCommon != newSecurity.RobotsCommon
                    || newSecurity.PortfolioCommon != newSecurity.RobotsCommon)
                {
                    newSecurity.Status = ComparePositionsStatus.Error;
                }
            }

            return newSecurity;
        }

        private List<string> GetSecuritiesWithPositions(string portfolioName, string serverName)
        {
            List<string> result = new List<string>();

            // 1 берём бумаги по которым есть позиции у роботов

            List<Position> botsPositions = GetPositionsInPortfolioByRobots(portfolioName, serverName);

            for (int i = 0; i < botsPositions.Count; i++)
            {
                bool isInArray = false;

                for (int j = 0; j < result.Count; j++)
                {
                    if (result[j] == botsPositions[i].SecurityName)
                    {
                        isInArray = true;
                    }
                }

                if (isInArray == false)
                {
                    result.Add(botsPositions[i].SecurityName);
                }
            }

            // 2 берём бумаги по которым есть позиции на бирже

            Portfolio myPortfolio = Server.GetPortfolioForName(portfolioName);

            if (myPortfolio != null)
            {
                List<PositionOnBoard> marketPositions = myPortfolio.GetPositionOnBoard();

                for (int i = 0; marketPositions != null && i < marketPositions.Count; i++)
                {
                    string curSecurity = marketPositions[i].SecurityNameCode;

                    curSecurity = curSecurity.Replace("_SHORT", "");
                    curSecurity = curSecurity.Replace("_Short", "");
                    curSecurity = curSecurity.Replace("_LONG", "");
                    curSecurity = curSecurity.Replace("_Long", "");
                    curSecurity = curSecurity.Replace("_Both", "");
                    curSecurity = curSecurity.Replace("_BOTH", "");

                    bool isInArray = false;

                    for (int j = 0; j < result.Count; j++)
                    {
                        if (result[j] == curSecurity)
                        {
                            isInArray = true;
                        }
                    }

                    if (isInArray == false)
                    {
                        result.Add(curSecurity);
                    }
                }
            }

            return result;
        }

        private List<Position> GetPositionsInPortfolioByRobots(string portfolioName, string serverName)
        {
            List<Position> openPositions = new List<Position>();

            if (OsTraderMaster.Master == null)
            {
                return openPositions;
            }

            List<BotPanel> bots = OsTraderMaster.Master.PanelsArray;

            if (bots == null)
            {
                return openPositions;
            }

            for (int i = 0; i < bots.Count; i++)
            {
                if (bots[i] == null)
                {
                    continue;
                }

                List<Position> curPositions = bots[i].OpenPositions;

                if (curPositions == null)
                {
                    continue;
                }

                for (int j = 0; j < curPositions.Count; j++)
                {
                    if (curPositions[j] == null)
                    {
                        continue;
                    }

                    if (string.IsNullOrEmpty(curPositions[j].ServerName) == true)
                    {
                        continue;
                    }

                    if (curPositions[j].ServerName.Contains(serverName) == false)
                    {
                        continue;
                    }

                    string pName = curPositions[j].PortfolioName;

                    if (string.IsNullOrEmpty(pName) == false
                        &&
                        (pName == portfolioName
                        || portfolioName.Contains(pName))
                        )
                    {
                        openPositions.Add(curPositions[j]);
                    }
                }
            }

            return openPositions;
        }

        #region Ignored securities selected by the user

        public List<ComparePositionsSecurity> IgnoredSecurities = new List<ComparePositionsSecurity>();

        public void SaveIgnoredSecurities()
        {
            try
            {
                using (StreamWriter writer = new StreamWriter(@"Engine\" + Server.ServerNameUnique + @"CompareModule_IgnoreSec.txt", false))
                {
                    for (int i = 0; i < IgnoredSecurities.Count; i++)
                    {
                        writer.WriteLine(IgnoredSecurities[i].GetSaveString());
                    }

                    writer.Close();
                }
            }
            catch
            {
                // ignore
            }
        }

        public void LoadIgnoredSecurities()
        {
            if (!File.Exists(@"Engine\" + Server.ServerNameUnique + @"CompareModule_IgnoreSec.txt"))
            {
                return;
            }

            try
            {
                using (StreamReader reader = new StreamReader(@"Engine\" + Server.ServerNameUnique + @"CompareModule_IgnoreSec.txt"))
                {
                    while (reader.EndOfStream == false)
                    {
                        string sec = reader.ReadLine();

                        if (string.IsNullOrEmpty(sec) == true)
                        {
                            continue;
                        }

                        ComparePositionsSecurity newCompareSecurity = new ComparePositionsSecurity();
                        newCompareSecurity.LoadFromString(sec);
                        IgnoredSecurities.Add(newCompareSecurity);
                    }

                    reader.Close();
                }
            }
            catch
            {
                // ignore
            }
        }

        #endregion

        #region Log

        /// <summary>
        /// add a new message in the log
        /// </summary>
        private void SendLogMessage(string message, LogMessageType type)
        {
            string messageUpdated = "ComparePositionsModule: " + message;

            if (LogMessageEvent != null)
            {
                LogMessageEvent(messageUpdated, type);
            }
        }

        /// <summary>
        /// outgoing messages for the log event
        /// </summary>
        public event Action<string, LogMessageType> LogMessageEvent;

        #endregion
    }

    public class ComparePositionsPortfolio
    {
        public string PortfolioName;

        public List<ComparePositionsSecurity> CompareSecurities = new List<ComparePositionsSecurity>();

    }

    public class ComparePositionsSecurity
    {
        public ComparePositionsStatus Status;

        public string Security;

        public decimal RobotsLong;

        public decimal RobotsShort;

        public decimal RobotsCommon;

        public decimal PortfolioLong;

        public decimal PortfolioShort;

        public decimal PortfolioCommon;

        public bool IsIgnored;

        public string GetSaveString()
        {
            string result = "";

            result += Security + "%";
            result += IsIgnored + "%";

            return result;
        }

        public void LoadFromString(string str)
        {
            string[] array = str.Split('%');

            Security = array[0];
            IsIgnored = Convert.ToBoolean(array[1]);
        }
    }

    public enum ComparePositionsStatus
    {
        Normal,

        Error
    }

    public enum ComparePositionsVerificationPeriod
    {
        Min5,
        Min1,
        Min10,
        Min30
    }
}