using OsEngine.Robots.Arbitrage;
using Xunit;

namespace OsEngine.Tests;

public class FundingSignalBasisSpreadSlippageTests
{
    [Fact]
    public void Version_Is107()
    {
        Assert.Equal("1.0.7", FundingSignalBasisBotVersion.Version);
    }

    [Fact]
    public void CloseSlippageMarks_WorsenBothLegs()
    {
        Assert.True(CarryTradeBasisSpreadLogic.TryApplyCloseSlippageMarks(
            bestBidLong: 100m,
            bestAskShort: 101m,
            closeSlippagePercent: 0.05m,
            out decimal exitLong,
            out decimal exitShort));
        Assert.Equal(99.95m, exitLong);
        Assert.Equal(101.0505m, exitShort);
        Assert.False(CarryTradeBasisSpreadLogic.TryApplyCloseSlippageMarks(
            0m, 101m, 0.05m, out _, out _));
    }

    [Fact]
    public void CloseSlippage_TurnsBarelyPositiveMtmIntoLoss()
    {
        const decimal entryLong = 1.0000m;
        const decimal entryShort = 1.0065m;
        const decimal volume = 50m;
        const decimal fee = 0.001m;
        const decimal bidLong = 1.0022m;
        const decimal askShort = 1.0043m;

        decimal mtm = CarryTradeClosePnlLogic.CalculateTradePnl(
            entryLong, bidLong, volume, fee,
            entryShort, askShort, volume, fee);
        Assert.True(mtm > 0m);

        Assert.True(CarryTradeBasisSpreadLogic.TryApplyCloseSlippageMarks(
            bidLong, askShort, 0.05m, out decimal exitLong, out decimal exitShort));
        decimal conservative = CarryTradeClosePnlLogic.CalculateTradePnl(
            entryLong, exitLong, volume, fee,
            entryShort, exitShort, volume, fee);
        Assert.True(conservative < mtm);
        Assert.True(conservative < 0m);
    }
}
