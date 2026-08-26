using System;
using OsEngine.OsTrader.Panels;

namespace OsEngine.Robots.Arbitrage
{
    /// <summary>
    /// Краткие русские пояснения к параметрам UI
    /// (hover/клик по колонке «Название параметра» → ToolTip / ParameterTooltipPopup;
    /// колонка «Текущее значение» остаётся для редактирования).
    /// </summary>
    public static class CarryTradeParameterUiHints
    {
        public static void Apply(ParamGuiSettings settings, bool isPnlExecutor)
        {
            if (settings == null)
            {
                return;
            }

            void Hint(string name, string text) => settings.SetParameterTooltip(name, text);

            // Settings
            Hint("Screener Count", "Число вкладок Screener (бирж) у бота. Обычно 4: Binance, Bybit, OKX, Bitget.");
            Hint("Regime", "Off — бот не торгует. On — мониторинг CSV и торговля по правилам.");
            Hint("Signals Path", "Путь к current.csv сканера. Должен совпадать со сканером.");
            Hint("Signal Poll Interval (sec)", "Как часто читать CSV и обновлять состояние (сек).");
            Hint("Min PNL % (after fees)", "Минимальный ожидаемый PNL% после комиссий для входа. Ниже — пропуск.");
            Hint("Max Minutes Before Funding", "Верхняя граница окна входа до settlement (мин).");
            Hint("Open At Minutes Before Funding", "Нижняя граница окна: открывать не раньше чем за N мин до funding.");
            Hint("Funding Leg Tolerance (min)", "Допуск рассинхрона времени funding между ногами пары (мин).");
            Hint("Exit After Hour (min)", "Выход через N минут после settlement (базовый executor, не PNL).");
            Hint("Stale Cycle Recovery (min)", "Если цикл без входа дольше N мин — сброс и перечитывание CSV.");
            Hint("Volume Type", "Как считать объём: контракты / валюта контракта / % депозита.");
            Hint("Volume", "Размер позиции в единицах Volume Type.");
            Hint("Auto Volume Free %",
                "Cap notional = min(Volume, floor(min(freeLong,freeShort)×N/100)). 0=выкл. При перекосе бирж снижает skip balance-filter.");
            Hint("Max Notional USDT",
                "Жёсткий потолок notional ордера (USDT). 0=выкл. Default 80. Auto Volume — пол от free, это верх (~21% от $382 вместо 47%).");
            Hint("Min Book Depth Cover (×)",
                "Не открывать, если AvailableUsdt @slip < k×order на любой ноге. 0=выкл. Режет тонкие альты при Volume↑.");
            Hint("Depth Cover Pass Polls",
                "Cover ≥ k должен пройти N подряд poll (~20–30с при N=3). 1 = один poll. Нет стакана — fail-open.");
            Hint("Asset in portfolio", "Имя актива в портфеле для расчёта Deposit percent (часто USDT/Prime).");
            Hint("Slippage %", "Допуск цены лимитного входа относительно ask/bid.");
            Hint("Close Slippage %", "Допуск цены лимитного закрытия + chase.");
            Hint("Close Reprice Interval (sec)", "Интервал перестановки close-лимита за рынком (сек).");
            Hint("Close Chase Timeout (sec)", "Если close-лимит не исполнился за N сек — market.");
            Hint("Paper Trading", "Бумажная торговля без реальных ордеров.");
            Hint("Max Portfolio Exposure %", "Макс. суммарная экспозиция на бирже (% портфеля).");
            Hint("Suffixes to Strip", "Суффиксы имён инструментов, которые снимаются при сопоставлении с CSV.");
            Hint("Enable Debug Logs", "Подробные оперативные логи (вход, priority, funding wait).");
            Hint("Enable Legacy Debug Logs", "Старые диагностические логи (WARM, pin, PNL CHECK). Независимо от Debug.");

            // Advanced
            Hint("API Request Delay (ms)", "Пауза между API-запросами (снижение rate-limit).");
            Hint(
                "Exchange Health Watchdog",
                "Сторож бирж: Disconnect→Start; zombie Connect (пустые warm-стаканы)→Wake tabs→Stop/Start сервера. Без рестарта OsEngine.");
            Hint("Screener Refresh Times (UTC)", "Времена UTC перезагрузки списка бумаг Screener (через запятую).");

            // Open Filters
            Hint("Priority Mode",
                "Off — без ранжирования. Score/Tier — приоритет по баллам. Best PNL — брать лучший PNL%.");
            Hint("Max Open Priority Score",
                "Порог для Score/Tier: пара проходит, если score меньше выбранного значения. Плохой стакан даёт +15.");
            Hint("Per Exchange Coin Mode",
                "One coin only — на бирже одна монета. Any coins — несколько монет на одной бирже.");
            Hint("Global Coin Mode",
                "One coin only — глобально одна лучшая монета. Any coins — несколько монет.");
            Hint("Allow Best PNL With Open Position",
                "При уже открытых позициях разрешить ещё 1 вход Best PNL на settlement (другая монета; та же — блок). Default Off.");
            Hint("Coin Reentry Cooldown (min)",
                "Пауза после закрытия пары перед новым входом в ту же монету. 0 — выкл. Рекомендуется 60–120.");
            Hint("Max Coin Entries / 24h",
                "Макс. число открытий одной монеты за скользящие 24ч UTC. 0 — без лимита. Рекомендуется 1–2.");
            Hint("Exchange Direction Slots (1L+1S)",
                "На каждой бирже не больше 1 Long и 1 Short. Слот занят — новое открытие пропускается.");
            Hint("Max Warm Coins (0=all)",
                "Сколько монет держать подключёнными (EventsIsOn). 0 = без лимита. Экономит API/стакан.");
            Hint("Warm Tier Minutes (0=off)",
                "Прогревать только монеты с funding в ближайшие N мин. 0 = выкл (только Max Warm Coins).");
            Hint("Max Tabs Per Exchange (0=off)",
                "Макс. число прогретых вкладок на одну биржу. Открытые ноги не ограничиваются. 0 = выкл.");
            Hint("Skip TradFi Perps",
                "On = не торговать TradFi (open/armed пары при purge сохраняются). Off = торговать с сессией, Max TradFi Open, спредом и halt force-close. UI: On/Off.");
            Hint("TradFi Entry Buffer After Open (min)",
                "Минут после 09:30 ET до первого входа в equity TradFi. Default 5.");
            Hint("TradFi Entry Buffer Before Close (min)",
                "Минут до 16:00 ET — стоп новых входов equity TradFi. Default 30.");
            Hint("Max TradFi Open Positions",
                "Макс. одновременно открытых TradFi-пар (OpeningInProgress/open/armed). 0 = без лимита. Default 1.");
            Hint("TradFi Max Entry Price Spread %",
                "Отдельный порог спреда цены для TradFi (всегда при Skip=Off). Default 1.0%. Pre-order также блок при State=Close.");
            Hint("TradFi Halt Force Close",
                "При пустом стакане/offline ноги TradFi дольше порога — Telegram-алерт и принудительное закрытие пары.");
            Hint("TradFi Halt Force Close (min)",
                "Сколько минут ждать halt/empty book перед force-close. Default 3.");
            Hint("Auto Update TradFi Coins",
                "При refresh с Binance перезаписывать «TradFi Coins (CSV)» (union с ручными и Default).");
            Hint("Max Entry Price Spread Filter",
                "Блокировать вход, если long дороже short и спред цены ног выше порога.");
            Hint("Max Entry Price Spread %",
                "Порог спреда цены ног: |askLong−bidShort|/mid×100. Действует при включённом фильтре.");
            Hint("Basis Shadow Log",
                "При блоке Max Entry Price Spread писать skip + counterfactual price-orient в Engine/Log/BasisShadow.");
            Hint("Basis Shadow Max Sanity %",
                "Помечать garbage basis (разные инструменты и т.п.), если |spread| выше порога. Default 8.");
            Hint("Short Leg Squeeze Filter",
                "Блок входа при слабом L/S short-ноги и высоком положительном funding short.");
            Hint("Short Leg Squeeze Min L/S Accounts",
                "Минимальный L/S accounts short-ноги. Ниже + высокий funding → блок.");
            Hint("Short Leg Squeeze Max Funding %",
                "Порог funding short (%) для squeeze-фильтра (OsEngine-шкала).");
            Hint("Enable OI Cascade Entry Filter",
                "Не открывать, если rolling ΔOI ≤ порога (OI Cascade Drop % / Lookback на Exit) уже до входа. Fail-open без данных.");
            Hint("TradFi Coins (CSV)",
                "Список TradFi-монет. При Auto Update — актуализируется с Binance (ручные тикеры сохраняются).");

            // Exchange mapping / commissions (шаблоны имён)
            for (int i = 1; i <= 8; i++)
            {
                Hint($"Exchange Id {i}", $"Идентификатор биржи для Screener {i} (binance, bybit, okx, bitget).");
                Hint($"Symbol Example Ex {i}", $"Пример символа биржи {i} для построения имени инструмента из монеты CSV.");
                Hint($"Commission Ex{i}%", $"Комиссия биржи {i} в % на сделку (учитывается в PNL).");
            }

            // Telegram
            Hint("Доп. Telegram вкл.", "Включить второй Telegram-бот для копий оповещений.");
            Hint("Доп. Telegram Bot Token", "Токен дополнительного Telegram-бота.");
            Hint("Доп. Telegram Chat Id", "Chat Id основного получателя доп. бота.");
            Hint("Доп. Telegram уровень", "Фильтр типов сообщений для доп. бота (User / Error / All).");

            for (int i = 1; i <= 3; i++)
            {
                Hint($"Доп. получатель {i} Chat Id", $"Доп. chat id #{i} на токене дополнительного бота.");
                Hint($"Доп. получатель {i} уровень", $"Фильтр типов для доп. получателя #{i} (Off = выкл).");
                Hint($"Осн. получатель {i} Chat Id", $"Доп. chat id #{i} на токене основного бота OsEngine.");
                Hint($"Осн. получатель {i} уровень", $"Фильтр типов для осн. получателя #{i} (Off = выкл).");
            }

            if (!isPnlExecutor)
            {
                return;
            }

            // PNL / Exit
            Hint("PNL Exit Before Minute Of Hour",
                "Минута часа UTC дедлайна armed-выхода (по умолчанию :50). После funding-gate.");
            Hint("Max Hold (hours)",
                "Принудительно закрыть пару через N часов с EntryTime (0=выкл). Защита от вечного HOLD при плюсовом funding.");
            Hint("Dead Book Force Close (min)",
                "Если ask/bid обеих ног нули дольше N мин в HOLD — force close (0=выкл). Не путать с armed timeout 5м.");
            Hint("Enable OI Cascade Exit",
                "Закрывать пару при резком падении OI после входа (since entry). Без EntryOi — rolling lookback.");
            Hint("OI Cascade Drop %",
                "Порог падения OI (%) для entry-filter (rolling) и exit (since entry).");
            Hint("OI Cascade Lookback (hours)",
                "Окно rolling OI для entry-filter и fallback exit без EntryOi.");
            Hint("OI Cascade Sample Interval (min)",
                "Как часто обновлять снимок OI для cascade-фильтра (мин).");
            Hint("Mark Move Stop %",
                "Force close если |Δmark| любой ноги от входа ≥ N% (даже при PNL_funding≥0). 0=выкл. Default 6 — до isolated liq ~10% @10x.");
            Hint("Adverse Basis Stop %",
                "Force close если close-spread vs entry-spread ушёл против хеджа > N% (даже при зелёном funding). 0=выкл. Default 1.0.");
        }

        public static void ApplyPredictive(ParamGuiSettings settings)
        {
            if (settings == null)
            {
                return;
            }

            void Hint(string name, string text) => settings.SetParameterTooltip(name, text);

            Hint("Signals Path",
                "Тот же current.csv, что у сканера и PricePNL. Файл читают оба — это нормально. " +
                "Запрет: два Live сразу (двойные ордера на ту же пару / тот же счёт). " +
                "Схема: Predictive Paper + PricePNL Live, или наоборот.");
            Hint("Paper Trading",
                "Predictive по умолчанию Paper. Live — только если PricePNL не Live.");
            Hint("Max Warm Coins (0=all)",
                "Predictive paper: 24 (PricePNL Live уже 50). Rank по velocity, не clock-imminent.");
            Hint("Warm Tier Minutes (0=off)",
                "Predictive: 480 мин (полный 8h цикл). Нужны буфер 15м + kill −30м, иначе velocity не успеет.");
            Hint("Max Tabs Per Exchange (0=off)",
                "Predictive: 12, как у PricePNL. 6 вкладок режут те же монеты, что смотрит Live.");
            Hint("Min Velocity (bp/15m)",
                "Минимальный разгон спреда funding за 15 мин, в bp (1 bp = 0.01%). Default 0.05. Ниже — velocity_low.");
            Hint("Max Velocity (bp/15m)",
                "Верх разгона в bp/15м. 0 = выкл (не резать velocity_hot). Default 0.50.");
            Hint("Min Accel (bp/15m)",
                "Δvelocity за 15 мин, в bp. Ниже порога — accel_neg. Default 0.");
            Hint("Kill Zone Before (min)",
                "Не входить за N минут до funding tick.");
            Hint("Kill Zone After (min)",
                "Не входить N минут после tick.");
            Hint("Require Cross-Ex Div Velocity",
                "AND: velocity short > velocity long (дивергенция формируется). Default Off.");
            Hint("Predictive Shadow Log",
                "1×/мин active пар → Engine/Log/PredictiveBotShadow. Только лог, не буфер warm-up.");
        }
    }
}
