/**
 * SmartMoneyDivergenceExecutorBot — reader: smart_money_signals.csv → single-leg perp.
 */
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using OsEngine;
using OsEngine.Entity;
using OsEngine.Logging;
using OsEngine.OsTrader.Panels;
using OsEngine.OsTrader.Panels.Attributes;
using OsEngine.OsTrader.Panels.Tab;

namespace OsEngine.Robots.Arbitrage
{
    [Bot("SmartMoneyDivergenceExecutorBot")]
    public class SmartMoneyDivergenceExecutorBot : BotPanel
    {
        private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

        private BotTabScreener _screener;
        private StrategyParameterString _regime;
        private StrategyParameterString _signalsPath;
        private StrategyParameterString _exchangeId;
        private StrategyParameterDecimal _minCompositeScore;
        private StrategyParameterDecimal _stopLossPct;
        private StrategyParameterDecimal _takeProfitPct;
        private StrategyParameterInt _maxHoldHours;
        private StrategyParameterDecimal _slippagePct;
        private StrategyParameterString _volumeType;
        private StrategyParameterDecimal _volumeValue;

        private System.Threading.Timer _pollTimer;
        private string _lastFingerprint = string.Empty;
        private SmartMoneySignalRecord _activeSignal;
        private Position _activePosition;
        private BotTabSimple _activeTab;
        private DateTime _entryUtc = DateTime.MinValue;
        private bool _isDisposed;

        public SmartMoneyDivergenceExecutorBot(string name, StartProgram startProgram) : base(name, startProgram)
        {
            if (startProgram is StartProgram.IsOsOptimizer or StartProgram.IsTester)
            {
                return;
            }

            TabCreate(BotTabType.Screener);
            _screener = TabsScreener[0];

            _regime = CreateParameter("Regime", "Off", new[] { "Off", "On", "OnlyClose" }, "Settings");
            _signalsPath = CreateParameter(
                "Signals Path",
                @"C:\FundingArbitrageSignalsBot\data\signals\smart_money_signals.csv",
                "Settings");
            _exchangeId = CreateParameter("Exchange Id", "binance", "Settings");
            _minCompositeScore = CreateParameter("Min Composite Score", 0.45m, 0.1m, 1m, 0.05m, "Open Filters");
            _slippagePct = CreateParameter("Slippage %", 0.05m, 0m, 2m, 0.01m, "Open Filters");
            _stopLossPct = CreateParameter("Stop Loss %", 2m, 0.1m, 20m, 0.1m, "Exit");
            _takeProfitPct = CreateParameter("Take Profit %", 4m, 0.1m, 50m, 0.1m, "Exit");
            _maxHoldHours = CreateParameter("Max Hold (hours)", 48, 1, 240, 1, "Exit");
            _volumeType = CreateParameter(
                "Volume type",
                "Deposit percent",
                new[] { "Contracts", "Contract currency", "Deposit percent" },
                "Volume");
            _volumeValue = CreateParameter("Volume", 1m, 0.01m, 100m, 0.01m, "Volume");

            SendNewLogMessage(
                $"✅ {SmartMoneyDivergenceVersion.ExecutorBotName} v{SmartMoneyDivergenceVersion.ExecutorVersion} инициализирован",
                LogMessageType.System);
            DeleteEvent += DeleteBot;
            _pollTimer = new System.Threading.Timer(_ => PollTick(), null, PollInterval, PollInterval);
        }

        private void PollTick()
        {
            if (_isDisposed)
            {
                return;
            }

            try
            {
                if (_activePosition != null)
                {
                    TryManageExit();
                    return;
                }

                if (_regime.ValueString != "On")
                {
                    return;
                }

                TryLoadAndOpen();
            }
            catch (Exception ex)
            {
                SendNewLogMessage($"⚠️ SmartMoney executor: {ex.Message}", LogMessageType.Error);
            }
        }

        private void TryLoadAndOpen()
        {
            var records = SmartMoneySignalCsvParser.ParseFile(_signalsPath.ValueString);
            string fingerprint = SmartMoneySignalCsvParser.BuildFingerprint(records);
            if (string.IsNullOrEmpty(fingerprint) || fingerprint == _lastFingerprint)
            {
                return;
            }

            _lastFingerprint = fingerprint;
            DateTime now = DateTime.UtcNow;
            SmartMoneySignalRecord best = records
                .Where(r =>
                    r.ValidUntilUtc.ToUniversalTime() > now &&
                    string.Equals(r.ExchangeId, _exchangeId.ValueString.Trim(), StringComparison.OrdinalIgnoreCase) &&
                    r.CompositeScore >= _minCompositeScore.ValueDecimal)
                .OrderByDescending(r => r.CompositeScore)
                .FirstOrDefault();

            if (best == null)
            {
                return;
            }

            BotTabSimple tab = ResolveTab(best.Symbol);
            if (tab == null)
            {
                SendNewLogMessage($"⚠️ SmartMoney: вкладка не найдена для {best.Symbol}", LogMessageType.System);
                return;
            }

            if (!tab.IsConnected || tab.PriceBestAsk <= 0 || tab.PriceBestBid <= 0)
            {
                return;
            }

            decimal volume = ResolveVolume(tab);
            if (volume <= 0m)
            {
                return;
            }

            Side side = string.Equals(best.Direction, "Short", StringComparison.OrdinalIgnoreCase)
                ? Side.Sell
                : Side.Buy;
            decimal price = side == Side.Buy
                ? tab.PriceBestAsk * (1m + _slippagePct.ValueDecimal / 100m)
                : tab.PriceBestBid * (1m - _slippagePct.ValueDecimal / 100m);

            Position pos = side == Side.Buy
                ? tab.BuyAtLimit(volume, price, "SmartMoneyDiv")
                : tab.SellAtLimit(volume, price, "SmartMoneyDiv");
            if (pos == null)
            {
                return;
            }

            _activeSignal = best;
            _entryUtc = DateTime.UtcNow;
            _activePosition = pos;
            _activeTab = tab;

            SendNewLogMessage(
                $"⚡ SmartMoney EXECUTE {best.Symbol} {best.Direction} score={best.CompositeScore:F2} div={best.DivScore:F2}",
                LogMessageType.User);
        }

        private void TryManageExit()
        {
            if (_activePosition == null || _activePosition.State != PositionStateType.Open)
            {
                _activePosition = null;
                _activeSignal = null;
                _activeTab = null;
                return;
            }

            BotTabSimple tab = _activeTab ?? ResolveTab(_activeSignal?.Symbol);
            if (tab == null)
            {
                return;
            }

            decimal entry = _activePosition.EntryPrice;
            decimal mark = _activePosition.Direction == Side.Buy ? tab.PriceBestBid : tab.PriceBestAsk;
            if (entry <= 0m || mark <= 0m)
            {
                return;
            }

            decimal pnlPct = _activePosition.Direction == Side.Buy
                ? (mark - entry) / entry * 100m
                : (entry - mark) / entry * 100m;

            string exitReason = null;
            if (pnlPct <= -_stopLossPct.ValueDecimal)
            {
                exitReason = $"stop loss {pnlPct:F2}%";
            }
            else if (pnlPct >= _takeProfitPct.ValueDecimal)
            {
                exitReason = $"take profit {pnlPct:F2}%";
            }
            else if ((DateTime.UtcNow - _entryUtc).TotalHours >= _maxHoldHours.ValueInt)
            {
                exitReason = "max hold";
            }
            else if (_activeSignal != null &&
                     SmartMoneyDivergenceLogic.ShouldExitOnDivergenceCollapse(
                         ParseDirection(_activeSignal.Direction),
                         _activeSignal.LsRatioTop,
                         _activeSignal.LsRatioAccounts))
            {
                exitReason = "divergence collapse";
            }

            if (_regime.ValueString == "OnlyClose" || !string.IsNullOrEmpty(exitReason))
            {
                tab.CloseAtMarket(_activePosition, _activePosition.OpenVolume, "SmartMoneyClose");
                SendNewLogMessage(
                    $"🔻 SmartMoney CLOSE {_activeSignal?.Symbol} — {exitReason ?? "OnlyClose"}",
                    LogMessageType.User);
                _activePosition = null;
                _activeSignal = null;
                _activeTab = null;
            }
        }

        private BotTabSimple ResolveTab(string symbol)
        {
            string coin = CoinNameNormalizer.GetBaseCoinFromSignalSymbol(symbol, "/USDT,USDT");
            foreach (BotTabSimple tab in _screener.Tabs)
            {
                if (tab.Security == null)
                {
                    continue;
                }

                string tabCoin = CoinNameNormalizer.GetBaseCoinName(tab.Security.Name, "/USDT,USDT");
                if (string.Equals(tabCoin, coin, StringComparison.OrdinalIgnoreCase))
                {
                    return tab;
                }
            }

            return null;
        }

        private decimal ResolveVolume(BotTabSimple tab)
        {
            if (tab?.Security == null)
            {
                return 0m;
            }

            string type = _volumeType.ValueString;
            if (type == "Contracts")
            {
                return _volumeValue.ValueDecimal;
            }

            if (type == "Contract currency")
            {
                decimal price = tab.PriceBestAsk > 0 ? tab.PriceBestAsk : tab.PriceBestBid;
                return price > 0 ? _volumeValue.ValueDecimal / price : 0m;
            }

            decimal portfolio = tab.Portfolio?.ValueCurrent ?? 0m;
            decimal priceDp = tab.PriceBestAsk > 0 ? tab.PriceBestAsk : tab.PriceBestBid;
            if (portfolio <= 0m || priceDp <= 0m)
            {
                return 0m;
            }

            return portfolio * (_volumeValue.ValueDecimal / 100m) / priceDp;
        }

        private static SmartMoneyDirection ParseDirection(string direction)
        {
            return string.Equals(direction, "Short", StringComparison.OrdinalIgnoreCase)
                ? SmartMoneyDirection.Short
                : SmartMoneyDirection.Long;
        }

        private void DeleteBot()
        {
            _isDisposed = true;
            _pollTimer?.Dispose();
            _pollTimer = null;
        }

        public override string GetNameStrategyType() => SmartMoneyDivergenceVersion.ExecutorBotName;
    }
}
