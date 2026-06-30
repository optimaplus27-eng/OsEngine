/**
 * FundingSignalCarryTradePNLBot — наследник FundingSignalCarryTradeBot.
 *
 * Отличие от базового бота — ТОЛЬКО логика закрытия открытых позиций:
 *  - выход по фиксированному времени (Exit After Hour) НЕ используется;
 *  - позиция закрывается, когда реализованный торговый PnL по ценам стакана
 *    PNL_trading > 0;
 *  - условие PNL_trading > 0 действует "PNL Exit Max Minutes" минут (по умолчанию 50)
 *    от времени открытия позиции; по истечении этого времени позиция закрывается
 *    безусловно (без учёта PnL).
 *
 * Вся остальная логика (чтение CSV-сигналов, вход в funding-окне, подключения,
 * приоритеты, orphan-sweep, paper-trading, UI, Telegram) наследуется без изменений.
 *
 * Формула:
 *   PNL_trading = (ВыходЛонг − ВходЛонг)·qty + (ВходШорт − ВыходШорт)·qty − Комиссии4Сделки
 *   Комиссии4Сделки = (ВходЛонг + ВыходЛонг)·qty·feeLong + (ВыходШорт + ВходШорт)·qty·feeShort
 * где ВыходЛонг = текущий bid лонг-ноги, ВыходШорт = текущий ask шорт-ноги.
 */
using System;
using OsEngine.Entity;
using OsEngine.Logging;
using OsEngine.OsTrader.Panels;
using OsEngine.OsTrader.Panels.Attributes;
using OsEngine.OsTrader.Panels.Tab;

namespace OsEngine.Robots.Arbitrage
{
    [Bot("FundingSignalCarryTradePNLBot")]
    public class FundingSignalCarryTradePNLBot : FundingSignalCarryTradeBot
    {
        private const string PnlBotName = "FundingSignalCarryTradePNLBot";

        private StrategyParameterInt _pnlExitMaxMinutes;

        public FundingSignalCarryTradePNLBot(string name, StartProgram startProgram)
            : base(name, startProgram)
        {
            // В оптимизаторе/тестере базовый конструктор завершает работу досрочно (без UI/параметров).
            if (startProgram is StartProgram.IsOsOptimizer or StartProgram.IsTester)
            {
                return;
            }

            _pnlExitMaxMinutes = CreateParameter("PNL Exit Max Minutes", 50, 5, 240, 5, "Settings");

            // Все параметры/вкладки настроек наследуются от FundingSignalCarryTradeBot
            // (InitializeParameters вызывается в базовом конструкторе). Здесь только меняем
            // заголовок окна, чтобы визуально отличать PNL-версию бота.
            ParamGuiSettings.Title = "Funding Signal Carry Trade PNL Bot";

            SendBotLog(
                $"✅ {FundingSignalPnlBotVersion.BotName} v{FundingSignalPnlBotVersion.Version} инициализирован — " +
                $"выход по PNL_trading>0 (окно {_pnlExitMaxMinutes.ValueInt} мин, далее закрытие безусловно)",
                LogMessageType.System);
        }

        /// <summary>
        /// Переопределённая логика выхода: закрытие по PNL_trading>0 в пределах окна,
        /// затем — безусловное закрытие по истечении лимита удержания.
        /// </summary>
        protected override bool ShouldCloseOpenPair(CarryTradePair pair, DateTime now, out string reason)
        {
            reason = string.Empty;

            int maxHoldMinutes = _pnlExitMaxMinutes?.ValueInt ?? 50;

            bool pnlIsKnown = TryCalculateTradePnl(pair, out decimal pnl, out string pnlReason);

            if (!pnlIsKnown && EnableDebugLogs.ValueBool)
            {
                SendBotLog($"🔍 {pair.SecurityName}: PNL_trading не рассчитан — {pnlReason}", LogMessageType.System);
            }

            bool shouldClose = CarryTradeClosePnlLogic.ShouldClose(
                pair.EntryTime,
                now,
                maxHoldMinutes,
                pnl,
                pnlIsKnown,
                out reason);

            if (shouldClose)
            {
                // Выход по PnL может произойти ДО funding settlement. Помечаем окно входа
                // пройденным, чтобы пара не переоткрылась в том же funding-окне на следующем poll.
                pair.FundingOpenWindowMissed = true;
            }

            return shouldClose;
        }

        /// <summary>
        /// Считает PNL_trading по текущим ценам стакана (выход) и ценам входа из пары.
        /// Возвращает false, если данных недостаточно (нет вкладок/цен/объёма) — тогда
        /// закрытие по PnL откладывается до следующего poll (время-выход продолжает действовать).
        /// </summary>
        private bool TryCalculateTradePnl(CarryTradePair pair, out decimal pnl, out string reason)
        {
            pnl = 0m;
            reason = string.Empty;

            if (pair.OpenVolume <= 0m || pair.EntryPriceLong <= 0m || pair.EntryPriceShort <= 0m)
            {
                reason = "нет данных входа (объём/цены входа)";
                return false;
            }

            BotTabSimple tLong = Connections.GetTabOrFind(pair.LongExIdx, pair.SecurityName);
            BotTabSimple tShort = Connections.GetTabOrFind(pair.ShortExIdx, pair.SecurityName);

            if (tLong == null || tShort == null)
            {
                reason = $"вкладка не найдена (long={tLong != null}, short={tShort != null})";
                return false;
            }

            decimal exitLong = tLong.PriceBestBid;   // выход лонга — продаём по bid
            decimal exitShort = tShort.PriceBestAsk;  // выход шорта — выкупаем по ask

            if (exitLong <= 0m || exitShort <= 0m)
            {
                reason = $"нет цены выхода (bidLong={exitLong}, askShort={exitShort})";
                return false;
            }

            decimal feeLong = CommissionPercents[pair.LongExIdx].ValueDecimal / 100m;
            decimal feeShort = CommissionPercents[pair.ShortExIdx].ValueDecimal / 100m;

            pnl = CarryTradeClosePnlLogic.CalculateTradePnl(
                pair.EntryPriceLong,
                exitLong,
                pair.OpenVolume,
                feeLong,
                pair.EntryPriceShort,
                exitShort,
                pair.OpenVolume,
                feeShort);

            return true;
        }

        public override string GetNameStrategyType() => PnlBotName;
    }
}
