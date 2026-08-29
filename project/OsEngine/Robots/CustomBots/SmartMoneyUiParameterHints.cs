/*
 * Русские пояснения параметров Smart Money (всплывающие подсказки в окне Parameters).
*/

using OsEngine.OsTrader.Panels;

namespace OsEngine.Robots.Arbitrage
{
    public static class SmartMoneyUiParameterHints
    {
        public static void ApplyExecutor(ParamGuiSettings settings, int exchangeCount)
        {
            if (settings == null)
            {
                return;
            }

            void T(string name, string tip) => settings.SetParameterTooltip(name, tip);

            T("Regime", "Режим работы: Off — стоп; On — входы и выходы; OnlyClose — только закрытие открытых позиций.");
            T("Paper Trading", "Бумажная торговля: сделки виртуальные, ордера на биржу не отправляются (удобно для теста).");
            T("Signals Path", "Путь к CSV сигналов сканера (smart_money_signals.csv).");
            T("Max Open Positions", "Максимум одновременных открытых позиций. 0 — без лимита. v1.7.5 default 1 — меньше параллельных слабых входов.");
            T("Re-fetch L/S Before Entry", "Перед входом заново запросить L/S и пересчитать сигнал; при провале — блок входа.");
            T("ATR Entry Filter", "Не входить, если текущий ATR% сильно выше медианы ATR (вертолёт CPI/FOMC). Нет свечей — не блокирует.");
            T("ATR Entry Max Ratio", "Порог ATR_now / ATR_median. Default 2.5 — блок входа при режиме ×2.5 и выше.");
            T("ATR Median Window", "Сколько последних ATR-значений для медианы (default 20). Нужно period+window свечей.");
            T("Min Composite Score", "Минимальный composite для входа (0–1). Выше = строже селекция. v1.7.5 default 0.70.");
            T("Skip Coins (CSV)", "Базы монет через запятую — не открывать (INJ, HOME). Пусто = без бана. v1.9.3.");
            T("Max Signal Age (min)", "Макс. возраст сигнала CSV в минутах. Старые строки игнорируются. v1.7.5 default 5.");
            T("Confirm Cycles", "Сколько poll-циклов сигнал должен подтвердиться перед входом. v1.7.5 default 3.");
            T("Reentry Cooldown (min)", "Пауза после закрытия перед новым входом в ту же монету@биржу. v1.7.5 default 120.");
            T("API Request Delay (ms)", "Пауза между REST-запросами (L/S refetch, SM Exit poll), чтобы не упираться в лимиты.");
            T("Slippage %", "Допуск проскальзывания при лимитном входе (ask/bid ± %).");
            T("Priority Mode", "Приоритет очереди входов: Off / Score / Tier / Best PNL.");
            T("Max Open Priority Score", "Порог приоритета: открывать только если score лучше выбранного порога. v1.7.5 default < 4.");
            T("Per Exchange Coin Mode", "One coin only — не больше одной позиции на бирже; Any coins — без ограничения.");
            T("Global Coin Mode", "One coin only — одна база монеты глобально; Any coins — можно несколько. v1.7.5 default One coin only.");
            T("Stop Loss %", "Fallback SL, если Dynamic Stop выключен или vol ещё не armed (нет ATR/range). v1.8.0: при Dynamic Stop=On не единственный порог.");
            T("Dynamic Stop", "ATR×OI×тезис: ширина SL от волатильности монеты и live L/S. On = default v1.8.0.");
            T("ATR Period", "Период ATR по finished-свечам вкладки. Мало свечей → realized range слота.");
            T("ATR Mult", "Множитель ATR%/range% → vol-base (default 1.5).");
            T("Dyn Stop Min %", "Пол vol-base после ATR×mult (default 1.2).");
            T("Dyn Stop Max %", "Потолок vol-base до thesis-множителя (default 4.5).");
            T("Dyn Stop Hard Cap %", "Жёсткий потолок итогового SL после OI/fade (default 5.0).");
            T("OI Widen Max", "Макс. расширение при живом тезисе: stop = base·(1 + N·oi_align). Default 0.25.");
            T("Fade Stop Mult", "Сжатие стопа, если live composite между SM Exit floor и Min Composite входа. Default 0.70.");
            T("Scale TP with Stop", "TP1/TP2 в долях R (замороженный vol-base), а не фиксированные %.");
            T("TP1 R Multiple", "TP1 Trigger = R × N. Default 0.6. Игнорируется, если Scale TP = Off.");
            T("TP2 Trail R Multiple", "TP2 trailing = R × N. Default 0.45. Игнорируется, если Scale TP = Off.");
            T("Take Profit %", "Полный тейк-профит по цене. Работает только если TP1 Volume % = 0. При Scale TP — R×1.5.");
            T("Trailing Stop %", "Трейлинг всей позиции (отступ от peak PnL). Только если TP1 выключен. 0 — off.");
            T("TP1 Volume %", "Доля позиции для первого тейка (N%). 0 — staged exit выключен.");
            T("TP1 Trigger %", "Fallback TP1 в % PnL, если Scale TP выключен или R ещё 0. v1.9.3 default 1.5.");
            T("TP2 Trailing %", "Fallback трейлинг остатка после TP1, если Scale TP выключен.");
            T("SM Exit Enabled", "Выход по live Smart Money (L/S). При включении — Full close при ослаблении тезиса.");
            T("SM Exit Poll (sec)", "Как часто опрашивать live L/S для открытых позиций (сек).");
            T("SM Exit Div Factor", "Множитель порога div для collapse (порог = 0.18 × factor).");
            T("SM Exit Min Composite", "Минимальный live composite; ниже — SM Exit. v1.7.5 default 0.40.");
            T("Funding Flip Exit", "Выход, если знак funding развернулся против позиции (live funding вкладки).");
            T("BE Buffer After TP1", "После TP1 пол SL = +комиссия + буфер, а не полный динамический стоп. Остаток не отдаёт целый R.");
            T("BE Buffer %", "Микро-отступ безубытка после TP1 (default 0.08). Итог floor = Fee + Buffer.");
            T("BE Fee %", "Оценка комиссии закрытия в % (default 0.05). Вместе с Buffer даёт пол после TP1.");
            T("Chop Exit", "Выход из «пилы»: нет хода относительно max(0.25R, пол %) за N минут после не-Stale тезиса. Intact не режет.");
            T("Chop Minutes", "Сколько минут после появления live L/S (не Stale) ждать ход. Default 20. Пока thesis=Stale часы не идут.");
            T("Chop Range Frac", "Пила, если range mark < N × vol-base (R). Default 0.25. Итог порог = max(Frac×R, Chop Min Range %).");
            T("Chop Min Range %", "Пол порога пилы в %. На R=1.20% доля 0.25R=0.30% слишком узкая — default 0.50. 0 = только доля R.");
            T("Close Book Frac", "Макс. доля top-of-book за один poll при close. 0.30 = не съедать весь стакан PENGU/WLFI.");
            T("Max Hold (hours)", "Максимальное время удержания позиции в часах.");
            T("Close Slippage %", "Базовое проскальзывание лимитного close. Дальше urgency ramp 0.05→0.15→0.30 до chase timeout.");
            T("Close Reprice Interval (sec)", "Интервал перестановки лимитного close-ордера.");
            T("Close Chase Timeout (sec)", "Через сколько секунд chase перейти на market fallback. До этого — ramp slip.");
            T("Volume type", "Способ расчёта объёма: Contracts / Contract currency / Deposit percent.");
            T("Volume", "Значение объёма в выбранных единицах Volume type. v1.7.5 default 25 — меньше размер на калибровку.");
            T("Asset in portfolio", "Имя актива портфеля для расчёта Deposit percent (например USDT / Prime).");
            T("Max Portfolio Exposure %", "Лимит суммарной экспозиции портфеля (live). v1.7.5 default 25.");
            T("Skip TradFi Perps", "On — не брать TradFi-сигналы из CSV. Off — торговать TradFi с сессией/halt (default On).");
            T("TradFi Coins (CSV)", "Список TradFi-тикеров для Skip/сессии (union с Default + Auto Update).");
            T("Auto Update TradFi Coins", "Обновлять CSV из Default (scanner также тянет Binance).");
            T("TradFi Entry Buffer After Open (min)", "Минут после открытия US RTH (09:30 ET), пока вход в equity TradFi закрыт.");
            T("TradFi Entry Buffer Before Close (min)", "Минут до закрытия RTH (16:00 ET), когда вход в equity TradFi уже закрыт.");
            T("Max TradFi Open Positions", "Лимит одновременных TradFi-позиций. 0 — без лимита. Crypto+TradFi вместе разрешены.");
            T("TradFi Halt Force Close", "Force-close TradFi при пустом стакане/offline дольше порога.");
            T("TradFi Halt Force Close (min)", "Минут пустого стакана до force-close TradFi.");
            T("Exchange Count", "Сколько бирж в Exchange Mapping (создаёт пары Id + Symbol Example).");
            T("Suffixes to Strip", "Суффиксы символа для нормализации базовой монеты (.P, -USDT-SWAP и т.п.).");
            T("Smart Money TG вкл.", "Включить отдельный Telegram для Smart Money-событий.");
            T("Smart Money TG Bot Token", "Токен Telegram-бота (отдельный от основного OsEngine).");
            T("Smart Money TG Chat Id", "Основной chat id получателя Smart Money-уведомлений.");
            T("Smart Money TG уровень", "Минимальный уровень событий для основной рассылки.");

            int n = exchangeCount < 1 ? 1 : exchangeCount;
            for (int i = 1; i <= n; i++)
            {
                T($"Exchange Id {i}", $"Идентификатор биржи #{i} (binance / bybit / okx / bitget) — должен совпадать с CSV exchange.");
                T($"Symbol Example Ex {i}", $"Пример символа биржи #{i} для шаблона имени инструмента на вкладке screener.");
            }

            for (int i = 1; i <= 3; i++)
            {
                T($"Доп. получатель {i} Chat Id", $"Дополнительный Telegram chat id #{i} (тот же bot token).");
                T($"Доп. получатель {i} уровень", $"Уровень оповещений для доп. получателя #{i}. Off — не слать.");
            }
        }

        public static void ApplyScanner(ParamGuiSettings settings, int exchangeCount)
        {
            if (settings == null)
            {
                return;
            }

            void T(string name, string tip) => settings.SetParameterTooltip(name, tip);

            T("Exchange Count", "Число бирж / screener-вкладок (1 на биржу, как v140). Задать до первого Accept. Скан монет — REST Catalog, не Select All.");
            T("Regime", "Off — сканер не пишет сигналы; On — периодический скан в CSV.");
            T("Signals Output Path", "Куда писать smart_money_signals.csv (этот же путь читает Executor).");
            T("Scan Interval (min)", "Интервал полного скана в минутах.");
            T("Scan Phase Offset (min)",
                "Смещение UTC-слота скана внутри часа (0→:00/:15/:30/:45). " +
                "PD Scanner default 7 (:07/:22/…). Разносит deep-L/S с PumpDump/Snapshot.");
            T("Coin Source", "Источник вселенной монет: Exchange Catalog / Manual / CoinGlass (legacy).");
            T("Coin List (CSV)", "Ручной список монет через запятую (режим Manual).");
            T("Catalog Min Exchanges", "Минимум бирж, на которых монета должна быть в каталоге.");
            T("Skip TradFi Perps", "On — не сканировать TradFi (акции/металлы). Off — включать в universe (с сессионными гейтами на executor).");
            T("TradFi Coins (CSV)", "Список TradFi-тикеров (union с Default + Binance при Auto Update).");
            T("Auto Update TradFi Coins", "При catalog refresh дописать TradFi Coins из Binance TRADIFI_PERPETUAL + Default.");
            T("Catalog Refresh Times (UTC)",
                "Время UTC обновления exchange-каталога. Default SM 00:20/12:20, PD 00:25/12:25 — не совпадать с deep :30.");
            T("Min OI USDT (light pass)", "Минимальный open interest (USDT) на light-pass отборе.");
            T("Min Volume 24h USDT (0=off)", "Минимальный 24h volume (USDT). 0 — фильтр выключен.");
            T("Max Deep Coins (0=all)", "Сколько монет брать в deep L/S-проход. 0 — все прошедшие light.");
            T("Parallel Exchanges", "Параллелизм запросов к биржам в deep-fetch.");
            T("Light Pass (bulk OI)", "Включить быстрый light-pass по bulk OI/volume перед deep L/S.");
            T("CoinGlass Top N (0 = all)", "Legacy CoinGlass: топ N монет. 0 — все.");
            T("CoinGlass URL", "URL страницы CoinGlass (legacy).");
            T("CoinGlass Timeout (sec)", "Таймаут скрапинга CoinGlass.");
            T("CoinGlass Cache TTL (min)", "TTL кэша CoinGlass shortlist.");
            T("Scan Hang Timeout (min)", "Watchdog: если скан висит дольше — отмена/перезапуск.");
            T("API Request Delay (ms)", "Пауза между REST-вызовами сканера.");
            T("Min Composite Score", "Минимальный composite для записи сигнала в CSV.");
            T("Top Min L/S Ratio", "Минимальный L/S top-trader для long-дивергенции (и зеркально short).");
            T("Signal TTL (min)", "Срок жизни сигнала в CSV (valid_until).");

            int n = exchangeCount < 1 ? 1 : exchangeCount;
            for (int i = 1; i <= n; i++)
            {
                T($"Exchange Id {i}", $"Биржа #{i} для скана (binance / bybit / okx / bitget).");
                T($"Commission Ex {i} %", $"Комиссия биржи #{i} (%) для расчётов/метрик скана.");
            }
        }
    }
}
