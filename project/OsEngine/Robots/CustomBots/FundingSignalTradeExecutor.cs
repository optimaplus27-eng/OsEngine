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
                        if (_bot.EnableDebugLogs.ValueBool)
                        {
                            _bot.SendBotLog(
                                $"⚠️ {pair.SecurityName}: биржа не ready (long={_shared.IsReady[pair.LongExIdx]}, short={_shared.IsReady[pair.ShortExIdx]})",
                                LogMessageType.System);
                        }

                        continue;
                    }

                    if (!_shared.FundingCaches[pair.LongExIdx].ContainsKey(pair.SecurityName))
                    {
                        continue;
                    }

                    var lastUpdate = _shared.FundingCaches[pair.LongExIdx][pair.SecurityName].TimeUpdate;
                    if ((DateTime.UtcNow - lastUpdate).TotalMinutes > 30 && !_bot.UsePaperTrading.ValueBool)
                    {
                        _bot.SendBotLog($"⚠️ {pair.SecurityName}: funding устарел (>30 мин)", LogMessageType.System);
                        continue;
                    }

                    var volume = GetVolume(_connections.GetTab(pair.LongExIdx, pair.SecurityName));
                    if (volume <= 0)
                    {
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
                        continue;
                    }

                    decimal volume = GetVolume(tLong);

                    if (IsBalanceFiltered(tLong) || IsBalanceFiltered(tShort))
                    {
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
                return 0m;
            }

            decimal askLong = tLong.PriceBestAsk;
            decimal bidShort = tShort.PriceBestBid;
            decimal bidLong = tLong.PriceBestBid;
            decimal askShort = tShort.PriceBestAsk;

            if (askLong == 0 || bidShort == 0 || bidLong == 0 || askShort == 0)
            {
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
            if (tab == null || !tab.IsConnected || !tab.IsReadyToTrade)
            {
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
                    return true;
                }

                decimal exposure = 100m * usdt.ValueBlocked / usdt.ValueCurrent;
                return exposure >= _bot.MaxPoses.ValueDecimal;
            }
            catch
            {
                return true;
            }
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
