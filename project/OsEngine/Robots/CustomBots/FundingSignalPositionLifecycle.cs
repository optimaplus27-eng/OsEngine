using System;
using System.Collections.Generic;
using System.Linq;
using OsEngine.Entity;
using OsEngine.Logging;
using OsEngine.OsTrader.Panels.Tab;

namespace OsEngine.Robots.Arbitrage
{
    /// <summary>
    /// Отслеживание carry-позиций: откат при OpeningFail, закрытие по SignalTypeOpen, блок нового цикла.
    /// </summary>
    internal sealed class FundingSignalPositionLifecycle
    {
        private readonly FundingSignalCarryTradeBot _bot;
        private readonly FundingSignalBotSharedState _shared;
        private readonly FundingSignalConnectionManager _connections;
        private readonly HashSet<BotTabSimple> _wiredTabs = new HashSet<BotTabSimple>();

        public FundingSignalPositionLifecycle(
            FundingSignalCarryTradeBot bot,
            FundingSignalBotSharedState shared,
            FundingSignalConnectionManager connections)
        {
            _bot = bot;
            _shared = shared;
            _connections = connections;
        }

        public void WireTab(BotTabSimple tab)
        {
            if (tab == null || _wiredTabs.Contains(tab))
            {
                return;
            }

            tab.PositionOpeningFailEvent += OnPositionOpeningFail;
            _wiredTabs.Add(tab);
        }

        public void WireSignalTabs()
        {
            foreach (var tab in EnumerateSignalTabs())
            {
                WireTab(tab);
            }
        }

        public void UnwireAll()
        {
            foreach (var tab in _wiredTabs.ToList())
            {
                if (tab != null)
                {
                    tab.PositionOpeningFailEvent -= OnPositionOpeningFail;
                }
            }

            _wiredTabs.Clear();
        }

        public void RegisterLiveOpen(CarryTradePair pair, BotTabSimple tLong, BotTabSimple tShort, int posLong, int posShort)
        {
            if (pair == null)
            {
                return;
            }

            pair.HasOpenPosition = true;
            pair.PosLong = posLong;
            pair.PosShort = posShort;
        }

        public bool HasOpenCarryLegs()
        {
            if (_shared.TradePairs.Any(p => p.HasOpenPosition || p.PosLong > 0 || p.PosShort > 0))
            {
                return true;
            }

            foreach (var tab in EnumerateSignalTabs())
            {
                if (tab?.PositionsAll == null)
                {
                    continue;
                }

                foreach (var pos in tab.PositionsAll)
                {
                    if (pos == null)
                    {
                        continue;
                    }

                    if (pos.State != PositionStateType.Open && pos.State != PositionStateType.Opening)
                    {
                        continue;
                    }

                    if (CarryTradeSignalComment.IsCarryTradeOpenSignal(pos.SignalTypeOpen))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        public bool TryClosePair(CarryTradePair pair, bool paperMode)
        {
            if (pair == null)
            {
                return true;
            }

            if (!pair.HasOpenPosition && pair.PosLong <= 0 && pair.PosShort <= 0)
            {
                return true;
            }

            if (paperMode)
            {
                ClearPairOpenState(pair);
                return true;
            }

            var tLong = _connections.GetTabOrFind(pair.LongExIdx, pair.SecurityName);
            var tShort = _connections.GetTabOrFind(pair.ShortExIdx, pair.SecurityName);

            bool longOk = TryCloseLeg(tLong, pair, pair.PosLong);
            bool shortOk = TryCloseLeg(tShort, pair, pair.PosShort);

            if (longOk && shortOk)
            {
                ClearPairOpenState(pair);
                return true;
            }

            return false;
        }

        private bool TryCloseLeg(BotTabSimple tab, CarryTradePair pair, int positionNumber)
        {
            if (tab == null)
            {
                return positionNumber <= 0;
            }

            if (!tab.IsConnected)
            {
                _bot.SendBotLog(
                    $"⚠️ {pair.SecurityName}: закрытие пропущено — {tab.Connector?.SecurityName} не подключена",
                    LogMessageType.Error);
                return false;
            }

            bool allOk = true;
            var positions = FindOpenPositionsForPair(tab, pair, positionNumber);

            if (positions.Count == 0)
            {
                return positionNumber <= 0;
            }

            foreach (var pos in positions)
            {
                try
                {
                    tab.CloseAtMarket(pos, pos.OpenVolume, "CarryTradeClose");
                }
                catch (Exception ex)
                {
                    allOk = false;
                    _bot.SendBotLog(
                        $"⚠️ {pair.SecurityName}: ошибка закрытия #{pos.Number} на {tab.Connector?.SecurityName}: {ex.Message}",
                        LogMessageType.Error);
                }
            }

            return allOk;
        }

        private static List<Position> FindOpenPositionsForPair(BotTabSimple tab, CarryTradePair pair, int positionNumber)
        {
            var result = new List<Position>();
            if (tab?.PositionsAll == null)
            {
                return result;
            }

            foreach (var pos in tab.PositionsAll)
            {
                if (pos == null || pos.State != PositionStateType.Open)
                {
                    continue;
                }

                if (string.Equals(pos.SignalTypeOpen, pair.UniqueComment, StringComparison.Ordinal))
                {
                    result.Add(pos);
                    continue;
                }

                if (positionNumber > 0 && pos.Number == positionNumber)
                {
                    result.Add(pos);
                }
            }

            return result
                .GroupBy(p => p.Number)
                .Select(g => g.First())
                .ToList();
        }

        private void OnPositionOpeningFail(Position position)
        {
            if (position == null || _shared.IsDisposed || _bot.UsePaperTrading.ValueBool)
            {
                return;
            }

            lock (_bot.Sync)
            {
                CarryTradePair pair = FindPairForPosition(position);
                if (pair == null)
                {
                    return;
                }

                bool failedLong = position.Number == pair.PosLong;
                bool failedShort = position.Number == pair.PosShort;

                if (!failedLong && !failedShort)
                {
                    failedLong = position.Direction == Side.Buy;
                    failedShort = !failedLong;
                }

                if (failedLong)
                {
                    TryRollbackLeg(pair, isLongLeg: false);
                }
                else if (failedShort)
                {
                    TryRollbackLeg(pair, isLongLeg: true);
                }

                ClearPairOpenState(pair);
                _bot.SendBotLog(
                    $"↩️ {pair.SecurityName}: OpeningFail #{position.Number} — откат противоположной ноги",
                    LogMessageType.System);
                _bot.Ui.UpdatePairsTable();
                _bot.SavePairsTable();
            }
        }

        private CarryTradePair FindPairForPosition(Position position)
        {
            if (!string.IsNullOrEmpty(position.SignalTypeOpen))
            {
                var byComment = _shared.TradePairs.FirstOrDefault(p =>
                    string.Equals(p.UniqueComment, position.SignalTypeOpen, StringComparison.Ordinal));
                if (byComment != null)
                {
                    return byComment;
                }
            }

            return _shared.TradePairs.FirstOrDefault(p =>
                p.PosLong == position.Number || p.PosShort == position.Number);
        }

        private void TryRollbackLeg(CarryTradePair pair, bool isLongLeg)
        {
            var tab = isLongLeg
                ? _connections.GetTabOrFind(pair.LongExIdx, pair.SecurityName)
                : _connections.GetTabOrFind(pair.ShortExIdx, pair.SecurityName);

            if (tab == null)
            {
                return;
            }

            foreach (var pos in FindRollbackCandidates(tab, pair))
            {
                try
                {
                    tab.CloseAtMarket(pos, pos.OpenVolume, "CarryTradeRollback");
                }
                catch (Exception ex)
                {
                    _bot.SendBotLog(
                        $"⚠️ {pair.SecurityName}: не удалось откатить #{pos.Number} — {ex.Message}",
                        LogMessageType.Error);
                }
            }
        }

        private static IEnumerable<Position> FindRollbackCandidates(BotTabSimple tab, CarryTradePair pair)
        {
            if (tab?.PositionsAll == null)
            {
                yield break;
            }

            foreach (var pos in tab.PositionsAll)
            {
                if (pos == null)
                {
                    continue;
                }

                if (pos.State != PositionStateType.Open && pos.State != PositionStateType.Opening)
                {
                    continue;
                }

                if (string.Equals(pos.SignalTypeOpen, pair.UniqueComment, StringComparison.Ordinal) ||
                    pos.Number == pair.PosLong ||
                    pos.Number == pair.PosShort)
                {
                    yield return pos;
                }
            }
        }

        private static void ClearPairOpenState(CarryTradePair pair)
        {
            pair.HasOpenPosition = false;
            pair.PosLong = 0;
            pair.PosShort = 0;
        }

        private IEnumerable<BotTabSimple> EnumerateSignalTabs()
        {
            foreach (var tab in _shared.ConnectedTabs)
            {
                if (tab != null)
                {
                    yield return tab;
                }
            }

            foreach (var pair in _shared.TradePairs.Where(p => p.IsActive))
            {
                var tLong = _connections.GetTabOrFind(pair.LongExIdx, pair.SecurityName);
                var tShort = _connections.GetTabOrFind(pair.ShortExIdx, pair.SecurityName);
                if (tLong != null)
                {
                    yield return tLong;
                }

                if (tShort != null)
                {
                    yield return tShort;
                }
            }
        }
    }

    internal static class CarryTradeSignalComment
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
}
