using System.Collections.Generic;
using OsEngine.Entity;
using OsEngine.OsTrader.Panels.Tab;

namespace OsEngine.Robots.Arbitrage
{
    internal static class OrderBookLiquidityAdapter
    {
        public static bool HasPairLiquidity(
            decimal askLong,
            decimal bidShort,
            decimal slippagePct,
            decimal volume,
            BotTabSimple tLong,
            BotTabSimple tShort)
        {
            return OrderBookLiquidityHelper.HasPairLiquidity(
                askLong,
                bidShort,
                slippagePct,
                volume,
                ToAskLevels(tLong?.MarketDepth),
                ToBidLevels(tShort?.MarketDepth));
        }

        public static OrderBookPairDepth MeasurePairDepth(
            decimal askLong,
            decimal bidShort,
            decimal slippagePct,
            decimal volume,
            BotTabSimple tLong,
            BotTabSimple tShort)
        {
            return OrderBookLiquidityHelper.MeasurePairDepth(
                askLong,
                bidShort,
                slippagePct,
                volume,
                ToAskLevels(tLong?.MarketDepth),
                ToBidLevels(tShort?.MarketDepth));
        }

        private static List<(decimal Price, decimal Volume)> ToAskLevels(MarketDepth depth)
        {
            if (depth?.Asks == null)
            {
                return null;
            }

            var levels = new List<(decimal Price, decimal Volume)>(depth.Asks.Count);
            foreach (var level in depth.Asks)
            {
                levels.Add(((decimal)level.Price, (decimal)level.Ask));
            }

            return levels;
        }

        private static List<(decimal Price, decimal Volume)> ToBidLevels(MarketDepth depth)
        {
            if (depth?.Bids == null)
            {
                return null;
            }

            var levels = new List<(decimal Price, decimal Volume)>(depth.Bids.Count);
            foreach (var level in depth.Bids)
            {
                levels.Add(((decimal)level.Price, (decimal)level.Bid));
            }

            return levels;
        }
    }
}
