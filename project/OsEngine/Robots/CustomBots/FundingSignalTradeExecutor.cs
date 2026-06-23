using System;
using System.Collections.Generic;
using System.Linq;
using OsEngine.Entity;
using OsEngine.Logging;
using OsEngine.OsTrader.Panels.Tab;

namespace OsEngine.Robots.Arbitrage
{
    /// <summary>
    /// Открытие/закрытие позиций и расчёт PnL executor (отдельно от scanner FundingPnlCalculator).
    /// </summary>
    internal sealed class FundingSignalTradeExecutor
    {
        private const int MinConnections = 2;

        private readonly FundingSignalCarryTradeBot _bot;
        private readonly FundingSignalBotSharedState _shared;
        private readonly FundingSignalConnectionManager _connections;

        public FundingSignalTradeExecutor(
            FundingSignalCarryTradeBot bot,
            FundingSignalBotSharedState shared,
            FundingSignalConnectionManager connections)
        {
            _bot = bot;
            _shared = shared;
            _connections = connections;
        }

        public bool TryOpenCarryTradePositions()
        {
            if (_shared.IsDisposed)
            {
                return false;
            }

            lock (_bot.Sync)
            {
                _connections.UpdateReadyStatus();

                if (!_connections.CanTrade)
                {
                    int ready = _connections.ReadyCount;
                    _bot.SendBotLog(
                        $"⚠️ Недостаточно подключённых бирж для торговли (ready {ready}/{_bot.Screeners.Count}, нужно {MinConnections})",
                        LogMessageType.System);
                    return false;
                }

                _connections.RebuildTabCaches();
                var pairsToTrade = new List<CarryTradePair>();

                foreach (var pair in _shared.TradePairs)
                {
                    if (!_shared.IsReady[pair.LongExIdx] || !_shared.IsReady[pair.ShortExIdx])
                    {
                        LogDebug(
                            $"🔍 {pair.SecurityName}: пропуск — биржа не ready " +
                            $"(long {pair.LongExName}={_shared.IsReady[pair.LongExIdx]}, " +
                            $"short {pair.ShortExName}={_shared.IsReady[pair.ShortExIdx]})");
                        continue;
                    }

                    if (!_shared.FundingCaches[pair.LongExIdx].ContainsKey(pair.SecurityName))
                    {
                        LogDebug($"🔍 {pair.SecurityName}: пропуск — нет funding в кэше long ({pair.LongExName})");
                        continue;
                    }

                    var lastUpdate = _shared.FundingCaches[pair.LongExIdx][pair.SecurityName].TimeUpdate;
                    if ((DateTime.UtcNow - lastUpdate).TotalMinutes > 30 && !_bot.UsePaperTrading.ValueBool)
                    {
                        _bot.SendBotLog($"⚠️ {pair.SecurityName}: funding устарел (>30 мин)", LogMessageType.System);
                        continue;
                    }

                    var tLongForVolume = _connections.GetTab(pair.LongExIdx, pair.SecurityName);
                    var volume = GetVolume(tLongForVolume);
                    if (volume <= 0)
                    {
                        LogDebug(
                            $"🔍 {pair.SecurityName}: пропуск — volume=0 " +
                            $"(long tab={(tLongForVolume == null ? "нет" : tLongForVolume.Connector?.SecurityName)}, " +
                            $"ask={tLongForVolume?.PriceBestAsk ?? 0})");
                        continue;
                    }

                    var pnl = CalculatePairPnlWithFees(pair, volume);
                    pair.EstimatedPnl = pnl;

                    if (pnl >= _bot.MinPnlPercent.ValueDecimal)
                    {
                        pairsToTrade.Add(pair);
                        _bot.SendBotLog($"✅ {pair.SecurityName} PNL {pnl:F3}% — готова", LogMessageType.System);
                    }
                    else
                    {
                        _bot.SendBotLog($"❌ {pair.SecurityName} PNL {pnl:F3}% < {_bot.MinPnlPercent.ValueDecimal}%", LogMessageType.System);
                    }
                }

                if (pairsToTrade.Count > 0)
                {
                    ExecuteOpenPositions(pairsToTrade);
                    int openedCount = pairsToTrade.Count(p => p.HasOpenPosition);
                    if (openedCount == 0)
                    {
                        _bot.SendBotLog(
                            $"⚠️ {pairsToTrade.Count} пар прошли PNL, но ни одна не открылась — см. логи «открытие пропущено» выше",
                            LogMessageType.System);
                    }
                    else if (openedCount < pairsToTrade.Count)
                    {
                        _bot.SendBotLog(
                            $"⚠️ Открыто {openedCount}/{pairsToTrade.Count} пар после PNL-фильтра",
                            LogMessageType.System);
                    }
                }
                else
                {
                    LogDebug("🔍 Ни одна пара не прошла фильтры до расчёта PNL");
                }

                return _shared.TradePairs.Any(p => p.HasOpenPosition);
            }
        }

        public void CloseCarryTradePositions()
        {
            lock (_bot.Sync)
            {
                foreach (var pair in _shared.TradePairs.Where(p => p.HasOpenPosition).ToList())
                {
                    try
                    {
                        if (_bot.UsePaperTrading.ValueBool)
                        {
                            pair.HasOpenPosition = false;
                            _shared.SuccessfulTrades++;
                            _bot.SendBotLog($"[PAPER] CLOSED {pair.SecurityName}", LogMessageType.Trade);
                        }
                        else
                        {
                            var tLong = _connections.GetTab(pair.LongExIdx, pair.SecurityName);
                            var tShort = _connections.GetTab(pair.ShortExIdx, pair.SecurityName);

                            if (tLong == null || tShort == null)
                            {
                                continue;
                            }

                            if (pair.PosLong > 0)
                            {
                                var pos1 = tLong.PositionsAll?.FirstOrDefault(x => x.Number == pair.PosLong);
                                if (pos1 != null)
                                {
                                    tLong.CloseAtMarket(pos1, pos1.OpenVolume, "CarryTradeClose");
                                }
                            }

                            if (pair.PosShort > 0)
                            {
                                var pos2 = tShort.PositionsAll?.FirstOrDefault(x => x.Number == pair.PosShort);
                                if (pos2 != null)
                                {
                                    tShort.CloseAtMarket(pos2, pos2.OpenVolume, "CarryTradeClose");
                                }
                            }

                            pair.HasOpenPosition = false;
                            _shared.SuccessfulTrades++;
                            _bot.SendBotLog($"CLOSED {pair.SecurityName}", LogMessageType.Trade);
                        }
                    }
                    catch (Exception ex)
                    {
                        _bot.SendBotLog($"Ошибка закрытия {pair.SecurityName}: {ex.Message}", LogMessageType.Error);
                    }
                }

                _bot.Ui.UpdatePairsTable();
                _bot.SavePairsTable();
            }
        }

        private void ExecuteOpenPositions(List<CarryTradePair> pairs)
        {
            decimal slip = _bot.SlippagePct.ValueDecimal / 100m;

            foreach (var pair in pairs)
            {
                try
                {
                    var tLong = _connections.GetTab(pair.LongExIdx, pair.SecurityName);
                    var tShort = _connections.GetTab(pair.ShortExIdx, pair.SecurityName);

                    if (tLong == null || tShort == null)
                    {
                        LogOpenSkip(
                            pair.SecurityName,
                            $"вкладка не найдена (long={FormatTabRef(pair.LongExName, tLong)}, " +
                            $"short={FormatTabRef(pair.ShortExName, tShort)})");
                        continue;
                    }

                    decimal volume = GetVolume(tLong);
                    if (volume <= 0)
                    {
                        LogOpenSkip(pair.SecurityName, $"volume=0 при открытии (ask={tLong.PriceBestAsk})");
                        continue;
                    }

                    if (TryGetBalanceFilterReason(tLong, out string longFilterReason))
                    {
                        LogOpenSkip(pair.SecurityName, $"long {pair.LongExName}: {longFilterReason}");
                        continue;
                    }

                    if (TryGetBalanceFilterReason(tShort, out string shortFilterReason))
                    {
                        LogOpenSkip(pair.SecurityName, $"short {pair.ShortExName}: {shortFilterReason}");
                        continue;
                    }

                    pair.EntryPriceLong = tLong.PriceBestAsk;
                    pair.EntryPriceShort = tShort.PriceBestBid;
                    pair.EntryTime = DateTime.UtcNow;

                    if (_bot.UsePaperTrading.ValueBool)
                    {
                        pair.HasOpenPosition = true;
                        _bot.SendBotLog($"[PAPER] LONG {pair.SecurityName} @ {pair.LongExName} | SHORT @ {pair.ShortExName}", LogMessageType.Trade);
                    }
                    else
                    {
                        var posLong = tLong.BuyAtLimit(volume, pair.EntryPriceLong * (1m + slip), pair.UniqueComment);
                        var posShort = tShort.SellAtLimit(volume, pair.EntryPriceShort * (1m - slip), pair.UniqueComment);

                        if (posLong != null && posShort != null)
                        {
                            pair.HasOpenPosition = true;
                            pair.PosLong = posLong.Number;
                            pair.PosShort = posShort.Number;
                            _bot.SendBotLog($"EXECUTE: {pair.SecurityName}", LogMessageType.Trade);
                        }
                        else
                        {
                            LogOpenSkip(
                                pair.SecurityName,
                                $"ордер не создан (long={(posLong == null ? "fail" : "ok")}, " +
                                $"short={(posShort == null ? "fail" : "ok")}, vol={volume:F4})");
                        }
                    }
                }
                catch (Exception ex)
                {
                    _bot.SendBotLog($"Ошибка открытия {pair.SecurityName}: {ex.Message}", LogMessageType.Error);
                }
            }

            _bot.Ui.UpdatePairsTable();
            _bot.SavePairsTable();
        }

        private decimal CalculatePairPnlWithFees(CarryTradePair pair, decimal volume)
        {
            var tLong = _connections.GetTab(pair.LongExIdx, pair.SecurityName);
            var tShort = _connections.GetTab(pair.ShortExIdx, pair.SecurityName);

            if (tLong == null || tShort == null)
            {
                LogDebug(
                    $"🔍 {pair.SecurityName}: PnL=0 — вкладка не в кэше " +
                    $"(long={pair.LongExName} found={tLong != null}, short={pair.ShortExName} found={tShort != null})");
                return 0m;
            }

            decimal askLong = tLong.PriceBestAsk;
            decimal bidShort = tShort.PriceBestBid;
            decimal bidLong = tLong.PriceBestBid;
            decimal askShort = tShort.PriceBestAsk;

            if (askLong == 0 || bidShort == 0 || bidLong == 0 || askShort == 0)
            {
                LogDebug(
                    $"🔍 {pair.SecurityName}: PnL из CSV ({pair.EstimatedPnl:F3}%) — bid/ask=0 " +
                    $"(askL={askLong}, bidS={bidShort}, bidL={bidLong}, askS={askShort})");
                return pair.EstimatedPnl;
            }

            decimal commissionLong = _bot.CommissionPercents[pair.LongExIdx].ValueDecimal / 100m;
            decimal commissionShort = _bot.CommissionPercents[pair.ShortExIdx].ValueDecimal / 100m;

            decimal fundingLong = _shared.FundingCaches[pair.LongExIdx].TryGetValue(pair.SecurityName, out var fl) ? fl.CurrentValue : pair.FundingLong;
            decimal fundingShort = _shared.FundingCaches[pair.ShortExIdx].TryGetValue(pair.SecurityName, out var fs) ? fs.CurrentValue : pair.FundingShort;

            decimal fundingProfit = fundingLong * volume * askLong;

            if (Math.Abs((pair.NextFundingTimeLong - pair.NextFundingTimeShort).TotalHours) < 2.0)
            {
                fundingProfit -= fundingShort * volume * bidShort;
            }

            decimal totalCommissions =
                askLong * volume * commissionLong +
                bidShort * volume * commissionShort +
                bidLong * volume * commissionLong +
                askShort * volume * commissionShort;

            decimal totalTrade = (askLong + bidLong) * volume;
            decimal netProfit = fundingProfit - totalCommissions;

            return totalTrade > 0 ? (netProfit / totalTrade) * 100m : 0m;
        }

        private bool IsBalanceFiltered(BotTabSimple tab)
        {
            return TryGetBalanceFilterReason(tab, out _);
        }

        private bool TryGetBalanceFilterReason(BotTabSimple tab, out string reason)
        {
            reason = string.Empty;

            if (tab == null)
            {
                reason = "вкладка null";
                return true;
            }

            if (!tab.IsConnected)
            {
                reason = "не подключена";
                return true;
            }

            if (!tab.IsReadyToTrade)
            {
                reason = "не ready to trade";
                return true;
            }

            if (_bot.UsePaperTrading.ValueBool || tab.EmulatorIsOn)
            {
                return false;
            }

            try
            {
                var poses = tab.Portfolio.GetPositionOnBoard();
                var usdt = poses?.FirstOrDefault(p => p.SecurityNameCode == "USDT");
                if (usdt == null || usdt.ValueCurrent == 0)
                {
                    reason = "нет USDT на счёте";
                    return true;
                }

                decimal exposure = 100m * usdt.ValueBlocked / usdt.ValueCurrent;
                if (exposure >= _bot.MaxPoses.ValueDecimal)
                {
                    reason = $"exposure {exposure:F1}% ≥ max {_bot.MaxPoses.ValueDecimal}%";
                    return true;
                }

                return false;
            }
            catch (Exception ex)
            {
                reason = $"ошибка портфеля: {ex.Message}";
                return true;
            }
        }

        private void LogDebug(string message)
        {
            if (_bot.EnableDebugLogs.ValueBool)
            {
                _bot.SendBotLog(message, LogMessageType.System);
            }
        }

        private void LogOpenSkip(string coin, string reason)
        {
            _bot.SendBotLog($"⚠️ {coin}: открытие пропущено — {reason}", LogMessageType.System);
        }

        private static string FormatTabRef(string exchangeName, BotTabSimple tab)
        {
            if (tab?.Connector == null)
            {
                return $"{exchangeName}:нет";
            }

            return $"{exchangeName}:{tab.Connector.SecurityName}";
        }

        private decimal GetVolume(BotTabSimple tab)
        {
            if (tab == null)
            {
                return 0m;
            }

            return _bot.VolumeType.ValueString switch
            {
                "Contracts" => _bot.Volume.ValueDecimal,
                "Contract currency" => _bot.Volume.ValueDecimal / (tab.PriceBestAsk > 0 ? tab.PriceBestAsk : 1m),
                "Deposit percent" => (tab.Portfolio?.ValueCurrent ?? 0m) * _bot.Volume.ValueDecimal / 100m / (tab.PriceBestAsk > 0 ? tab.PriceBestAsk : 1m),
                _ => 0m
            };
        }
    }
}
