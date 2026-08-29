# Funding Carry Trade — гибридная схема OsEngine

Межбиржевой керри-трейдинг (арбитраж ставок финансирования) реализован как **разделение ответственности**:

| Роль | Бот | Задача |
|------|-----|--------|
| **Scanner (writer)** | `FundingShortListSignalCarryTradeBot` | Сканирует рынки → пишет `current.csv` |
| **Executor (reader)** | `FundingSignalCarryTradePNLBot` | Production: двухфазный PNL-выход + post-settlement отчёт |
| **Executor (paper sibling)** | `FundingSignalPredictiveCarryTradeBot` | Predictive-вход + PNL-выход. Тот же `current.csv`; Paper XOR Live с PricePNL |
| **Core** | `FundingSignalCarryTradeBot` / **CarryTradeCore** | CSV, connect, open, lifecycle; `[Bot]` сохранён, закрытие — override в PNL |

Один бот **не торгует**, другой **не сканирует**. Связь — только через CSV-файл.

> **Production (ваша схема):** `FundingShortListSignalCarryTradeBot` (scanner) + **`FundingSignalCarryTradePNLBot`** (executor PricePNL). Ядро — **`FundingSignalCarryTradeBot`** (CarryTradeCore); PNL наследует его и переопределяет закрытие. В ядре сохранён fallback time-exit (`Exit After Hour`); FullBot удалён.

> **Платформа:** OsEngine `2.0.1.8` (`net10.0-windows`). Версии: Scanner `v1.8.12`, **Executor PNL `v1.3.147`** (CarryTradeCore `v1.6.161`), **Predictive `v0.1.6`** (paper XOR live), **BasisSpread `v1.0.7`**, FundingSignals `v1.3.3`, **Smart Money Scanner `v1.4.8` / Executor `v1.9.6`**, **PumpDump Scanner `v0.4.7`**, **ManagerBot `v1.0.9`**. MCP health: `server_management_get_health`.

### Разработка и правки кода

| Файл | Статус |
|------|--------|
| `FundingSignalCarryTradeBot.cs` | **Production executor — оркестрация** (параметры, CSV poll, lifecycle); закрытие вынесено в `protected virtual ShouldCloseOpenPair` |
| `FundingSignalCarryTradePNLBot.cs` | **Executor-наследник:** двухфазный выход + post-settlement Telegram-отчёт (v1.3) |
| `FundingSignalPredictiveCarryTradeBot.cs` | **Sibling:** predictive-вход + PNL-выход; тот же `current.csv`; один Live |
| `FundingSignalCarryTradePnlReportSupport.cs` | PNL Report: сбор сделок, фильтры, агрегации, CSV |
| `FundingSignalCarryTradePnlReportUi.cs` | WinForms: вкладка **PNL Report** + окно отчёта (таблицы, диаграммы) |
| `FundingSignalCarryTradeTradeHistoryArchiver.cs` | Архив закрытых сделок в TradeHistory + перенос funding ledger |
| `FundingSignalConnectionManager.cs` | Connect/Disconnect, кэши, funding, ready |
| `FundingSignalCarryTradeUi.cs` | WinForms: Coin Connect + Signal Carry Pairs |
| `FundingSignalTradeExecutor.cs` | **Торговая логика** open/close/PnL (редактируемый production-код) |
| `FundingSignalPositionLifecycle.cs` | OpeningFail-откат, закрытие по `UniqueComment`, блок нового цикла при сиротах |
| `FundingSignalCarryTradeSupport.cs` | CSV, тайминг, `CarryTradePair`, `CarryTradeClosePnlLogic` — unit-тестируемая логика |
| `FundingShortListSignalCarryTradeBot.cs` | Production scanner — правится по необходимости |
| `SmartMoneyDivergenceScannerBot.cs` / `SmartMoneyDivergenceExecutorBot.cs` | Отдельная схема Smart Money Divergence (single-leg, `smart_money_signals.csv`) |
| `SmartMoneyDivergenceSupport.cs` | Логика divergence, CSV writer/parser |
| `FundingSignals/ExchangeMarketMetricsFetcher.cs` | OI, volume24h, L/S ratios (REST) |
| `FundingSignals/BitgetLsOwner.cs` | Process-wide Bitget L/S REST (пакет E): очередь cap 400, 2 с, пауза в funding-окне |
| `FundingSignals/OiSnapshotStore.cs` | Снимки OI → `oi_24h_change` (batch на цикл скана) |
| `ManagerBot.cs` / `ManagerBotSupportCore.cs` (+ `ManagerBotSupport.cs` OsTrader adapter) | Управление OsEngine/сервером (не торгует): Telegram/UI СТОП, РЕ-СТАРТ, СЕРВЕР, СТАТУС, **БОТЫ** (краткий отчёт carry-trade) |
| `DynamicCarryTradeBot.cs` | **НЕ эталон кода.** Legacy-монолит (скан + торговля в одном боте); только для ручной отладки и сравнения поведения, не для копирования логики в executor |

---

## Архитектура (production)

```mermaid
flowchart LR
    subgraph Scanner["FundingShortListSignalCarryTradeBot v1.6.3"]
        CG[CoinGlass FrArbitrage\nPlaywright .NET]
        SL[Полный список монет]
        REST[REST funding API\nbinance bybit okx bitget]
        ENG[FundingSignalEngine\nвсе пары без PnL-фильтров]
        CSVW[SignalCsvWriter]
        CG --> SL --> REST --> ENG --> CSVW
    end

    CSV[(current.csv)]

    subgraph Executor["FundingSignalCarryTradeBot v1.6.2"]
        CSVR[SignalCsvParser\nFileSystemWatcher]
        CON[ConnectionManager\nConnect монет]
        LIFE[PositionLifecycle\nOpeningFail / orphans]
        OPEN[TradeExecutor\nOpen LONG + SHORT]
        CLOSE[TradeExecutor\nClose + Disconnect]
        CSVR --> CON --> OPEN --> CLOSE
        OPEN --> LIFE
        CLOSE --> LIFE
    end

    CSVW --> CSV --> CSVR

    subgraph Exchanges["OsEngine Screeners"]
        B[binance]
        Y[bybit]
        O[okx]
        G[bitget]
    end

    CON --- Exchanges
    OPEN --- Exchanges
```

### Поток данных

```
CoinGlass (полный список монет со страницы; ограничение снято)
    → публичные REST API бирж (funding + mark price, только shortlist)
    → все кросс-биржевые пары (без PnL/liquidity/spread-фильтров)
    → все пары в current.csv (по умолчанию без лимита; Top Signals To Export=0)
    → executor: ориентация long/short по live funding → Min PNL % → вход за N мин до funding
```

> **Scanner v1.6.1** — атомарная запись `current.csv` (File.Replace на NTFS вместо Delete+Move): исполнитель всегда читает старый или новый файл целиком, без окна «файла нет» и без риска получастичного чтения; v1.6.0 — расширен список получателей Telegram: до 3 доп. chat id для основного бота OsEngine (переиспользуется его токен) и до 3 для доп. бота, у каждого свой фильтр типов (Off / User / User+Error / Все); вкладки «Telegram (осн.)» / «Telegram (доп.)»; v1.5.6 — Balance Report: оформление отчётов и кнопок (emoji-шапка 💰/📋/🕐, блоки 🏦/💼, тренд 🟢/🔴/⚪, «было → стало» без зависимости от моноширинного выравнивания; названия отчётов согласованы с кнопками; reply-кнопки с иконками 📄/📊/🗓/📈); v1.5.5 — Balance Report: визуализация «было/стало» бар-графиком из emoji (🟦 было=100%, 🟩 стало↑, 🟥 стало↓); v1.5.4 — кнопки Telegram всегда отвечают (ack + live-фоллбэк текущих балансов + доставка ошибок); v1.5.3 — меню команд во втором Telegram-боте (/command1../command4 + reply-клавиатура → Balance Report); v1.5.2 — дополнительный Telegram-канал из UI (свой bot-token/chat id, независимый от OsEngine); v1.5.1 — Balance Report UI в фирменном стиле; v1.4.1 — Regime Off останавливает poll timer и async-скан.  
> **Executor v1.6.2** — в уведомлениях о позиции добавлена биржа второй строкой (между «Источник» и «Номер») БЕЗ правки ядра: бот подписывается на события позиций своих вкладок и сам публикует обогащённое уведомление (тип User); чтобы не было дубля, отключите тип «Trade» в Telegram-настройках бота. v1.6.1 — устранён медленный рост памяти за длинную сессию (очистка троттл-словарей по номеру позиции/монете); аудит без утечек по событиям/таймерам/потокам/UI. v1.6.0 — фикс осиротевших ног: надёжное закрытие с форс-переподключением и форс-закрытием по рынку ≥3 мин + ORPHAN-алерт; дедупликация пар по монете при загрузке CSV; усиленная защита от сирот (скан всех вкладок); сканер сирот self-heal (60 сек); корректность paper-режима; троттлинг логов. v1.5.9 — дополнительный Telegram-канал из UI (свой bot-token/chat id, независимый от OsEngine); v1.5.8 — UI-вкладки в фирменном стиле OsEngine (тёмная палитра, оранжевый акцент, шапки, плоские кнопки); v1.5.7 — watchdog-heartbeat (раз в 5 мин: жив / пар / ближайший funding); v1.5.7 — watchdog-heartbeat (раз в 5 мин: жив / пар / ближайший funding); v1.5.6 — гарантированно уникальный комментарий пары (контроль/закрытие без коллизий); v1.5.5 — фикс закрытия (по фактическим позициям, очистка «зомби»-пар, троттлинг алертов); v1.5.4 — диагностика окна funding (монет в окне / открыто / отсеяно); v1.5.3 — защита снапшота от скрещённого стакана (bid > ask); v1.5.2 — вход/выход **по funding каждой пары**; v1.5.1 — не отключать ноги при открытых позициях.

---

## Основные боты

### 1. Scanner — `FundingShortListSignalCarryTradeBot` v1.6.3

**Роль:** единственный источник сигналов в production-паре (широкий экспорт пар). Дополнительно — модуль **Balance Report** (слепки балансов бирж + отчёты в Telegram, см. ниже).

| # | Этап | Что происходит |
|---|------|----------------|
| 1 | CoinGlass | Headless Chromium открывает [FrArbitrage](https://www.coinglass.com/ru/FrArbitrage), проходит страницы пагинации **в порядке CoinGlass (по PNL)** и парсит `tr[data-row-key]` |
| 2 | Shortlist | **Топ-N монет по PNL** (`Shortlist Size=30` по умолчанию; `0` = весь список) → нормализация `H` → `H/USDT` |
| 3 | REST funding | `FundingRestFetcher` — публичные API binance/bybit/okx/bitget |
| 4 | Экспорт | `GenerateExportSignals` — все пары бирж на монету, сортировка по \|spread\|, лимит **Top Signals To Export** (`0` = без лимита) |
| 5 | CSV | Перезаписывает `current.csv` (PnL в CSV = 0 — расчёт в executor) |

**Не делает:** PnL/liquidity/spread-фильтры, BestSignalPerSymbol, открытие/закрытие позиций.

**Screener на scanner:** только маппинг `Exchange Id` и комиссий — **монеты на вкладках не нужны** для сканирования.

**Зависимости:** только OsEngine + `Microsoft.Playwright` (.NET). **Python не нужен.**  
Chromium устанавливается **автоматически** при первом запросе CoinGlass.

**Состояния цикла:** `Idle` → `FetchingCoinGlass` → `FetchingFundingRest` (phase1 funding → CSV, phase2 enrich shortlist) → `GeneratingSignals` (fallback) → `Cooldown`; hang abort → optional emergency funding-only.

**Нагрузка API (пример):** полный список ≈ N монет × 4 биржи REST-запросов за цикл (раньше топ-15; теперь без лимита — нагрузка пропорциональна числу монет на странице CoinGlass).

#### Модуль Balance Report (v1.5.0)

Отдельный, независимый от funding-сканера модуль внутри того же бота. Снимает балансы со **всех подключённых бирж OsEngine** (`ServerMaster.GetServers()` → `IServer.Portfolios`), пишет ежечасные слепки в CSV и шлёт отчёты в Telegram через `SendNewLogMessage(..., LogMessageType.User)`.

**Расписание (UTC):**

| Время | Действие |
|-------|----------|
| `HH:00` | Слепок балансов всех бирж → CSV (append) |
| `HH:01` | Авто «Текущий кратко» (час-к-часу) → Telegram |
| `00:02` | Авто «Обзор кратко» (день-ко-дню) → Telegram |

**4 отчёта** (строятся из CSV-слепков, не из «живых» данных — для корректного сравнения):

| Отчёт | Содержимое | Сравнение |
|-------|------------|-----------|
| Текущий кратко | только итог | час-к-часу, Δ$ и Δ% |
| Текущий подробно | каждая биржа + итог | час-к-часу, Δ$ и Δ% |
| Обзор кратко | только итог | день-ко-дню, Δ$ и Δ% |
| Обзор подробно | каждая биржа + итог | день-ко-дню, Δ$ и Δ% |

**Визуализация изменений «было/стало» (v1.5.5):** в отчёты со сравнением добавлен бар-график из emoji (рендерится в Telegram):

- 🟦 **было** — опорная длина = 100% (10 ячеек);
- 🟩 **стало ↑** — баланс вырос (бар длиннее);
- 🟥 **стало ↓** — баланс снизился (бар короче).

Длина цветного бара пропорциональна `стало/было` (кап 30 ячеек при кратном росте; ненулевой остаток виден минимум одной ячейкой). В «кратко» бар строится для ИТОГО, в «подробно» — легенда + бар на каждую биржу и ИТОГО. Live-отчёт «текущие балансы» (без истории) баров не содержит.

```
ИТОГО
было  🟦🟦🟦🟦🟦🟦🟦🟦🟦🟦 $1,000.00 (100%)
стало 🟩🟩🟩🟩🟩🟩🟩🟩🟩🟩🟩 $1,050.00 (+5.00%)
```

**Ручной запуск:** 4 кнопки на кастомной WinForms-вкладке **Balance Report** (ядро OsEngine/`ServerTelegram` не модифицируется — отправляется только готовый текст отчёта). Длинные отчёты бьются на части по лимиту Telegram (~4000 симв). Вкладка оформлена в фирменном стиле OsEngine (тёмная панель, плоские кнопки с оранжевым hover/press).

**Параметры (вкладка Balance Report):**

| Параметр | Значение по умолчанию |
|----------|----------------------|
| Balance Report Regime | `Off` |
| Balance Snapshots Path | `C:\FundingArbitrageSignalsBot\data\balances\snapshots.csv` |
| Snapshot At Hour Minute (UTC) | `0` |
| Auto Send Current Brief | `true`, минута `1` |
| Auto Send Overview Brief | `true`, `00:02` |
| Overview Compare Hours | `24` |
| Excluded Exchanges | *(пусто)* |

> Telegram-доставка работает при включённых в настройках рассылки OsEngine **Telegram Send On** + **Telegram User Send On**. Слепки и автоотправка активны только при **Balance Report Regime = On**; кнопки доступны всегда. Суммы трактуются в валюте счёта ($); при разных валютах серверов значения суммируются как есть.

**Формат CSV слепков** (`;`-разделитель, UTF-8, накопительный):

```csv
timestamp_utc;exchange;balance_usd
2026-06-25T22:00:00Z;Binance;15234.50
2026-06-25T22:00:00Z;Bybit;8120.10
2026-06-25T22:00:00Z;TOTAL;23354.60
```

**Реализация:** `BalanceReportSupport.cs` — `BalanceSnapshotCollector`, `BalanceSnapshotStore`, `BalanceReportBuilder`, `BalanceReportTiming`, `BalanceReportMessenger`.

---

### 2. Executor — `FundingSignalCarryTradeBot` v1.6.19

**Роль:** тонкий исполнитель carry-сделок по CSV. Оркестрация в `FundingSignalCarryTradeBot.cs`; Connect — `FundingSignalConnectionManager`; торговля — `FundingSignalTradeExecutor`.

| # | Этап | Что происходит |
|---|------|----------------|
| 1 | Мониторинг | `FileSystemWatcher` + poll — **при Regime=On**; poll без CSV — **при Regime=OnlyClose** (только закрытие) |
| 2 | Загрузка | Парсит CSV → создаёт `CarryTradePair` |
| 3 | Connect | Включает `EventsIsOn` **только** для монет из CSV (остальные Disconnect) |
| 4 | Вход | Точное **NextFundingTime** (OsEngine) + settlement в ближайший час + окно **Open At … – Max Minutes Before Funding** + Min PNL % + **Open Filters** |
| 5 | Выход | Через **Exit After Hour** мин после фактического settlement funding |
| 6 | Ожидание | `Idle` → ждёт новый fingerprint CSV |

**Не делает:** сканирование CoinGlass, формирование shortlist, запись CSV.

Торговая логика (open/close/PnL/комиссии) — в **`FundingSignalTradeExecutor.cs`**; оркестрация — в `FundingSignalCarryTradeBot.cs`. Код executor **редактируемый**, не привязан к `DynamicCarryTradeBot.cs`. Модель `CarryTradePair` — в `FundingSignalCarryTradeSupport.cs`.

**UI:** вкладка **Coin Connect** — чекбокс Connect/Disconnect только для монет из CSV и уже подключённых вкладок (не все 800+ инструментов Screener). Полная пересборка таблицы каждые 15–60 с.

**Память:** `_fundingCaches` и `_tabCaches` очищаются после цикла и при `Regime=Off`; UI-таблицы освобождаются при `DeleteBot`; `TrimFundingCaches` / `TrimTabCaches` удаляют неактивные монеты.

**Отладка входа (v1.3.1+):** при пропуске открытия — `⚠️ … открытие пропущено — {причина}`. **v1.3.2:** per-leg ready, атомарное открытие long→short с откатом, блок при ask/bid=0.

**Защита от сирот (v1.4.0):** `FundingSignalPositionLifecycle` — подписка на `PositionOpeningFailEvent`, откат противоположной ноги; закрытие всех позиций с тем же `UniqueComment`; не более **1 пары на монету** за цикл открытия; новый CSV и завершение цикла блокируются, пока на вкладках есть carry-ноги; при ошибке close состояние цикла сохраняется для повтора.

**Слепок PNL (v1.4.1+):** перед открытием — сообщение **User** в лог (OsEngine → Telegram). **v1.4.2:** биржи по **Exchange Id**, UTC/MSK, эмодзи.

**Потокобезопасность (v1.4.7):** snapshot `TradePairs` под lock; `OnScreenerNewTabCreated` без рекурсивного `GetAllowedSignalTabs` / `TryLoadTabs`.

**Recovery (v1.4.6):** новый CSV в `WaitingFunding` без ног; `Stale Cycle Recovery (min)` (default 30) → `Idle` + reload.

**Память (v1.4.5+):** `TrimTabThrottleCaches`, `UnwireAll`, `FundingTabSubscription`; `DisposeUi` сбрасывает pending UI-rebuild; `UpdateConnectionsTable` не выполняется после `IsDisposed`.

**Enable Debug Logs** — детали до расчёта PnL (ready, funding, volume) и **priority breakdown** (score/tier, порог, coin-limit, очередь открытия).

**Open Filters (v1.3.7, вкладка параметров):**

| Параметр | Значения | Назначение |
|----------|----------|------------|
| Priority Mode | Off / Score / Tier / **Best PNL** | Off — без приоритета; Score — сумма 0–15; Tier — классы A/B/C; **Best PNL** — сортировка по максимальному PNL% (порог score не применяется; **v1.6.86:** liq=bad → runner-up в funding-окне) |
| Max Open Priority Score | < 6 … < 0 | Порог (только при Score/Tier); плохой стакан → +15 → не проходит < 6 |
| Per Exchange Coin Mode | One coin only / Any coins | На бирже — одна монета (жадно после сортировки) |
| Global Coin Mode | One coin only / Any coins | Глобально — лучшая монета по priority |
| **Exchange Direction Slots (1L+1S)** | вкл. (default) / выкл. | На каждой бирже не более **1 Long + 1 Short**; слоты заняты → skip открытия |
| Allow Best PNL With Open Position | вкл./выкл. | При открытых позициях — 1 доп. вход / settlement (Best PNL) |
| **Max Entry Price Spread Filter** | вкл./выкл. (чекбокс) | Блокировать вход, если long-нога дороже short (`askLong > bidShort`) и спред цены ног превышает порог — даже при хорошем funding PNL |
| **Max Entry Price Spread %** | 0.1–20 (по умолч. **1.5**) | Порог спреда цены ног: `|askLong − bidShort| / mid × 100`; действует только при включённом фильтре |
| **Basis Shadow Log** | вкл. (default On) | При блоке Max Entry Price Spread писать skip + counterfactual (price-orient net) в `Engine/Log/BasisShadow/basis_shadow.csv` (E→C Phase 0) |
| **Basis Shadow Max Sanity %** | 1–50 (default **8**) | Помечать garbage basis (разные инструменты и т.п.), если \|spread\| выше порога |
| **FundingSignalBasisSpreadBot** | отдельный бот **v1.0.7** | Зеркало PricePNL: long дешёвая / short дорогая; edge = basis − fees ± funding; **paper first**. Exit: TP / converge@известный PnL≥0 / soft hold flat+ / **adverse signed stop** / hard 180м только thesis-dead / **absolute 12h**. CSV: `TradeHistory/basis_trades.csv` |

**BasisSpread v1.0.2 calibration (2026-08-12, paper N≈135 WR 16.7% → retune):**

| Параметр | Было | Стало | Зачем |
|----------|------|-------|-------|
| Basis Min Entry % | 0.20 | **0.65** (было 0.50 в v1.0.2) | TP cluster ACE/TREE; thin 0.38–0.54% = hard-loss |
| Basis Max Sanity % | 8 | **2** (было 5 в v1.0.2) | меньше garbage (COW 2–5%) |
| Basis Exit % | 0.08 | **0.05** | tighter converge |
| Basis Stop Abs % | 2.0 | **1.5** | adverse signed, не \|basis\| |
| Basis Max Hold (min) | 60 (всегда) | **45 soft (только PnL≥0)** | time-stop кристаллизовал −4 USDT |
| Basis Hard Max Hold (min) | — | **180** (только thesis-dead / no quotes) | не кристаллизовать still-favorable |
| Basis Absolute Max Hold (min) | — | **720** | слот MaxCoin |
| Basis Min Trading Profit | 0.015 | **0.04** (+ Close Slippage в оценке) | TP после fees и slip |
| Min PNL % (net) | 0.03 | **0.10** | net ≥ fees≈0.11% |
| Coin Reentry (min) | 120 | **180** | меньше churn |

Логика: converge и soft time-stop **не** закрывают при `trading PnL &lt; 0` (основной paper bleed). Live — только после paper WR/PF gate.

**BasisSpread v1.0.7 (2026-08-22):** estimate trading PnL с Close Slippage % (long bid×(1−slip), short ask×(1+slip)) — soft/TP не закрывают по голому MTM (ONG). **Память: чисто.**

**BasisSpread v1.0.6 (2026-08-22):** post-fix eval. Hard 180м — только если signed ≤ Exit или нет котировок (не кристаллизовать fees на still-favorable). Absolute hold **720м**. Min Entry **0.65%**. Skip тикеров вроде `4`. Archive: `pnl_unknown` вместо фейкового PnL при `exit=0`. Closing → WaitingFunding при 0 owned ног. Sanity **2%**. Best-PNL-with-open Off / MaxCoin=1. inherit core **v1.6.155**. **Память: чисто** (static helpers, без новых коллекций).

**BasisSpread v1.0.5 (2026-08-17):** inherit core v1.6.152 (Bitget 429 open-gate bypass + hub L/S last-good). Sanity **2%**. `Allow Best PNL With Open Position=Off`, Max Best-PNL Entries=1 — MaxCoin/24h=1 не обходится extra-входами.

**BasisSpread v1.0.3 (2026-08-17):** стоп — `signed ≤ −StopAbs`, не `|basis| ≥ StopAbs` (ложные instant-stop на wide favorable, COW). Вход skip, если signed уже ≥ StopAbs. Converge/soft-hold только при **известном** trading PnL (нет bid/ask ноги → не закрывать как flat 0). ATR/SM DynamicStop не переносился.

**Score (0–15):** PNL после комиссий (0–5, выше PNL → ниже score) + spread цены ног (0–5) + ликвидность стакана (0 или 15). Ликвидность — объём в `MarketDepth` до цены с **Slippage %** vs `GetVolume()`. При равном PNL/spread/score — tie-breaker по CSV `liquidity_score` (v1.6.82).

**Tier:** A (liq ok, PNL ≥ 2× min) → score 0; B (liq ok, PNL ≥ min) → 5; C → 10.

**UI grid:** колонки **Priority**, **Spread%**.

**Платформа (v1.2.6):** исправлен `NullReferenceException` в `RiskManager.SetNewJournal` — синхронизация доступа к `_journals` при старте бота.

**Потокобезопасность Screener:** обход `Tabs` только через `SnapshotScreenerTabs()` (копия списка) — защита от `Collection was modified` при загрузке вкладок.

**Маппинг имён:** CSV даёт базовую монету (`H`, `FIDA`); executor строит имя инструмента по **Symbol Example Ex N** и маске биржи (`Exchange Id`):

| Exchange Id | Symbol Example | Монета `H` → инструмент |
|-------------|----------------|---------------------------|
| binance | `BTCUSDT` | `HUSDT` |
| bybit | `BTCUSDT` | `HUSDT` |
| okx | `BTC-USDT-SWAP` | `H-USDT-SWAP` |
| bitget | `BTCUSDT` | `HUSDT` |

Инструменты должны быть **заранее добавлены** на вкладки Screener executor (бот не создаёт вкладки сам).

**Сессионные исключения:** если монета не найдена на бирже (инструмент не добавлен на Screener), она попадает во временный список до перезапуска OsEngine — повторные ошибки в лог не пишутся.

**Состояния:** `Idle` → `SignalLoaded` → `WaitingFunding` → `PositionsOpen` → `Closing` → `Cooldown`

**Recovery (v1.4.6):** при `WaitingFunding` без открытых ног — перезагрузка CSV при новом `created_at`; если все пары N мин без входа (`Stale Cycle Recovery`, default 30) → `Idle` и повторное чтение CSV.

---

### 3. Executor (production) — `FundingSignalCarryTradePNLBot` v1.3.2

**Роль:** клон executor'а `FundingSignalCarryTradeBot` с **другой логикой закрытия позиций**. Реализован **наследованием** (`: FundingSignalCarryTradeBot`) — переопределён только метод `ShouldCloseOpenPair`. Весь остальной код (CSV, вход, подключения, приоритеты, orphan-sweep, paper-trading, UI, Telegram) наследуется без дублирования.

**Отличие — только выход (двухфазная логика v1.1):**

| Фаза | Условие |
|------|---------|
| **HOLD** | После каждого funding settlement считаем `PNL_funding`. Если ≥ 0 — держим (может пережить несколько часов), пока не сработает **Max Hold** / **Dead Book Force Close**. |
| **ARMED** | Если `PNL_funding < 0` — охота за выходом: `PNL_trading > 0` или дедлайн `PNL Exit Before Minute Of Hour` UTC (**:50** по умолчанию) |

| Бот | Условие закрытия |
|-----|------------------|
| `FundingSignalCarryTradeBot` | **по времени:** `Exit After Hour` мин после settlement funding |
| `FundingSignalCarryTradePNLBot` | **двухфазно:** funding gate → armed `PNL_trading > 0` / дедлайн **:50 UTC** |

**Формула `PNL_funding`** (после settlement, gate):

```
ПолученныйФандинг = AskЛонг·qty·rateЛонг·(−1) + BidШорт·qty·rateШорт·(−1)
PNL_funding = ПолученныйФандинг − Комиссии4Сделки
Комиссии4Сделки = (ВходЛонг + AskЛонг)·qty·feeLong + (BidШорт + ВходШорт)·qty·feeShort
```

**Формула `PNL_trading`** (только в armed-режиме):

```
PNL_trading = (BidЛонг − ВходЛонг)·qty + (ВходШорт − AskШорт)·qty − Комиссии4Сделки
Комиссии4Сделки = (ВходЛонг + BidЛонг)·qty·feeLong + (AskШорт + ВходШорт)·qty·feeShort
```

- **qty** — объём при открытии (`CarryTradePair.OpenVolume`)
- **fee** — комиссия биржи (`Commission ExN%` / 100)
- **rate** — live-ставка фандинга (`pair.FundingLong` / `pair.FundingShort`)

**Логика закрытия (`ShouldCloseOpenPair` override):**
1. **HOLD:** после settlement (`now >= TargetFundingUtc`) — расчёт `PNL_funding`; при ≥ 0 — `RefreshPairFundingTimes` + `ResolveNextTargetFundingAfterHold` (pair/tab times, hourly fallback) → сдвиг `TargetFundingUtc`; `TryResyncStuckTargetFundingIfNeeded` (grace **5 мин**) при залипании после hold; закрытия нет;
2. **ARMED:** при `PNL_funding < 0` — `TradingExitArmed = true`; закрытие при `PNL_trading > 0` или при достижении `PNL Exit Before Minute Of Hour` UTC (default **:50**); armed после дедлайна — **немедленно**;
3. при закрытии пара помечается `FundingOpenWindowMissed`;
4. если цены/объём недоступны — расчёт/gate откладывается до следующего poll.

**Параметры:** `PNL Exit Before Minute Of Hour` (Settings, default **50** — закрыть до :50 UTC-часа). `Max Hold (hours)` (default **24**, **0=off**) — force close от EntryTime даже при плюсовом funding. `Dead Book Force Close (min)` (default **15**, **0=off**) — force close в HOLD при пустом стакане. `Exit After Hour` унаследован, но **не используется**.

**Чистая логика** — `CarryTradeClosePnlLogic` в `FundingSignalCarryTradeSupport.cs` (`CalculateFundingPnl`, `ShouldCloseWhenArmed`, `IsSettlementReadyForFundingGate`, …), покрыта unit-тестами в `OsEngine.Tests`.

**Post-settlement отчёт (v1.3, только PNL-бот):** после каждого funding settlement — Telegram **User**-сообщение в формате open-snapshot:
- **settled rate** — `tab.Funding.PreviousValue` / `CurrentValue` (OsEngine) с fallback на кэш пары;
- **funding получено/выплачено** — settled rate × notional (ask лонг / bid шорт);
- **💸 Текущий settlement (модель)** — net long/short за прошедший settlement (в сводном отчёте — сумма по позициям);
- **📊 Накопленный funding (с открытия)** — сумма по открытым позициям (оценка по модели; ledger `Engine/Log/FundingLedger/{UniqueComment}.csv`; после рестарта возможны расхождения);
- **PNL нереализ. (mark-to-market)** — по `EntryPrice` и текущему стакану (bid лонг / ask шорт), минус оценка комиссий закрытия; позиция ещё открыта;
- **Нереализованный PNL (позиция открыта)** — funding settlement + mark-to-market по ногам (не итог закрытой сделки);
- один **сводный** Telegram-отчёт на settlement (без детализации по монетам; `LastSettlementReportUtc` на пару).

**PNL Report (v1.3.57+, только PNL-бот):** вкладка **PNL Report** → кнопка **Открыть отчёт** (WinForms-окно, без Telegram в v1).

| Элемент | Описание |
|---------|----------|
| **Фильтры** | интервал дат (база: **дата закрытия**), PNL (любой / >0 / <0), монета, открытые/закрытые |
| **KPI** | сделки, win rate, Σ PNL (trading/funding), ROI, hold, settlements, armed/force |
| **Таблицы** | сделки + группировки (монета, биржи, причина выхода) |
| **Диаграммы** | кумулятивный PNL, по монетам/биржам, trading vs funding, вход vs факт, выход, hold, settlements |
| **Экспорт** | CSV (сделки + группировки) |

**Отображение (v1.3.59+):** long/short биржи — **Exchange Id** (`BINANCE`), не TabName (`PricePNLtab0`); legacy TradeHistory нормализуется при чтении. **Hold (v1.3.60):** &lt;60 мин — `43m`; ≥60 мин — `7h 44m`.

**Источники данных:** закрытые — `Engine/Log/TradeHistory/carry_trades.csv`; открытые — runtime `CarryTradePair` + live bid/ask. При закрытии пары: append в TradeHistory, funding ledger → `Engine/Log/TradeHistory/LedgerArchive/{UniqueComment}.csv`, активный ledger удаляется.

**Память:** окно отчёта — on-demand (без фонового poll); `DisposeUi` при `DeleteBot` (закрытие формы, отписка `FormClosed`); TradeHistory — append-only CSV на диске; без новых таймеров и неограниченных RAM-коллекций в poll-цикле.

**Память:** новых событий/таймеров/коллекций не вводит; `TradingExitArmed*` / `LastSettlementReportUtc` — runtime-only на `CarryTradePair` (не в `SaveStr`), очистка через базовый `DeleteBot()`.

---

## Вспомогательные боты

Не участвуют в цепочке CSV → trade. Используются для отладки.

| Бот | Роль | Когда запускать |
|-----|------|-----------------|
| `DynamicCarryTradeBot` | Legacy-монолит — сканирует и торгует в одном боте (**не эталон кода**) | Ручное сравнение PnL/тайминга; не копировать логику в executor |
| `FundingDataTester` | Вывод funding-полей с 4 бирж | Проверка, что коннектор отдаёт `NextFundingTime`, rate |
| `FundingRateRawTester` | Сырые funding rate со всех вкладок | Сравнение форматов между биржами |
| `NormalizationTester` | Сопоставление имён монет | `BTCUSDT` vs `BTC-USDT-SWAP` не матчится |
| `CarryTradeDebugTester` | Почему не открываются сделки | Диагностика условий входа |

---

## Общие модули (не боты)

| Модуль | Назначение |
|--------|------------|
| `FundingSignalsService.cs` | Export engine (`GenerateExportSignals`), legacy filters, shortlist, `SignalCsvWriter` |
| `FundingRestFetcher.cs` | Публичные REST API funding/mark price (binance, bybit, okx, bitget) |
| `CoinGlassPlaywrightScraper.cs` | Playwright .NET → `data-row-key` |
| `CoinGlassShortlistClient.cs` | Кэш, fallback-монеты, отмена через CTS |
| `PlaywrightBootstrap.cs` | Автоустановка Chromium |
| `FundingSignalCarryTradeSupport.cs` | `SignalCsvParser`, тайминг funding, `CarryTradePair`, нормализация символов |

---

## Формат CSV

Путь по умолчанию: `C:\FundingArbitrageSignalsBot\data\signals\current.csv`

```csv
symbol,leg_long_exchange,leg_short_exchange,funding_rate_long,funding_rate_short,spread_fund,net_profit,pnl_pct,capital,total_commissions,liquidity_score,funding_interval_minutes,long_funding_in,short_funding_in,next_funding_long_time,next_funding_short_time,created_at,oi_24h_change,ls_ratio_accounts,ls_ratio_top,oi_24h_change_long,ls_ratio_accounts_long,ls_ratio_top_long
BTC/USDT,binance,bybit,0.0,0.001,0.001,0,0,0,0,2.0,480,1h 9m,1h 9m,2026-06-22T08:00:00+00:00,2026-06-22T08:00:00+00:00,2026-06-22T06:50:33+00:00,4.5,0.88,1.35,2.1,1.05,1.15
```

Колонки `oi_24h_change`, `ls_ratio_*` — опциональны (старый CSV читается; поля = 0). Метрики short-ноги — без суффикса; long-ноги — `*_long` (для gate после live swap ориентации).

Совместим с внешним `FundingArbitrageSignalsBot` (базовые колонки без изменений).

---

# Настройка пары основных ботов

## Что нужно заранее

1. **OsEngine** собран и запускается.
2. Коннекторы **Binance, Bybit, OKX, Bitget** (futures/swap) подключены.
3. **Executor:** монеты из CSV должны быть на Screener (scanner REST не требует монет на вкладках).
4. **Python не требуется** — только OsEngine.
5. **Интернет** для CoinGlass + REST API бирж.

Chromium для CoinGlass ставится автоматически при первом сканировании.  
Ручная установка (опционально):

```powershell
dotnet build C:\OsEngine-master\project\OsEngine\OsEngine.csproj -c Debug
powershell -ExecutionPolicy Bypass -File C:\OsEngine-master\scripts\install_coinglass_playwright.ps1
```

---

## Шаг 1. Создать два бота в OsEngine

| # | Тип бота | Имя (пример) |
|---|----------|--------------|
| 1 | `FundingShortListSignalCarryTradeBot` | `ShortList Scanner` |
| 2 | `FundingSignalCarryTradeBot` | `Carry Executor` |

---

## Шаг 2. Screener

### Scanner — только Exchange Mapping

| Параметр | Значение |
|----------|----------|
| Screener Count | `4` |
| Exchange Id 1 | `binance` |
| Exchange Id 2 | `bybit` |
| Exchange Id 3 | `okx` |
| Exchange Id 4 | `bitget` |
| Commission Ex1–4% | `0.1` *(по умолчанию)* |

Монеты на вкладках scanner **не обязательны** — funding берётся через REST.

### Executor — монеты + Symbol Example

Добавьте на каждый Screener инструменты, которые могут появиться в CSV (например `HUSDT` на binance, `H-USDT-SWAP` на okx).  
**EventsIsOn = Off** — executor сам включит Connect только для монет из сигнала.

| Параметр | Пример | Назначение |
|----------|--------|------------|
| Exchange Id 1–4 | `binance`, `bybit`, `okx`, `bitget` | Маска биржи, если Symbol Example пуст |
| Symbol Example Ex 1 | `BTCUSDT` | Шаблон для binance: `H` → `HUSDT` |
| Symbol Example Ex 2 | `BTCUSDT` | Шаблон для bybit |
| Symbol Example Ex 3 | `BTC-USDT-SWAP` | Шаблон для okx: `H` → `H-USDT-SWAP` |
| Symbol Example Ex 4 | `BTCUSDT` | Шаблон для bitget |

---

## Шаг 3. Scanner — `FundingShortListSignalCarryTradeBot`

| Параметр | Значение | Вкладка |
|----------|----------|---------|
| **Regime** | `On` | Settings |
| **Signals Output Path** | `C:\FundingArbitrageSignalsBot\data\signals\current.csv` | Settings |
| Scan At Hour Minute | `35` | Scan |
| Catch-up Scan Enabled | `true` | Scan |
| Catch-up Open At Minutes Before Funding | `5` | Scan (как у executor) |
| Catch-up Warm Lead Minutes | `15` | Scan (openAt+10 buffer на Connect/warm) |
| Shortlist Size (top by PNL, 0 = all) | `30` *(топ-30 по PNL; `0` = весь список)* | Scan |
| API Request Delay (ms) | `500` | Advanced |
| Top Signals To Export (0 = all) | `0` *(все пары)* | Export |
| CoinGlass URL | `https://www.coinglass.com/ru/FrArbitrage` | CoinGlass |
| CoinGlass Timeout (sec) | `120` | CoinGlass |
| Fallback Coin List | `BTC,ETH,SOL` | CoinGlass (v1.8.10: fallback не затирает существующий current.csv) |

**Ожидаемый лог:**

```
✅ FundingShortListSignalCarryTradeBot v1.4.1 инициализирован
⏱️ Скан по расписанию: :35 UTC каждый час
ℹ️ Screener не используется для сканирования — только Exchange Id / комиссии
📡 Запрос shortlist из CoinGlass FrArbitrage...
✅ CoinGlass [coinglass_dotnet]: 15 монет → REST funding
✅ REST funding: 52 строк, 60 запросов, 8 ошибок, 32.1s
📤 CSV экспорт: 8 сигналов → ...\current.csv
```

---

## Шаг 4. Executor — `FundingSignalCarryTradeBot`

| Параметр | Значение | Вкладка |
|----------|----------|---------|
| **Regime** | `On` / `OnlyClose` / `Off` | Settings |
| **Signals Path** | `C:\FundingArbitrageSignalsBot\data\signals\current.csv` | Settings |
| Max Minutes Before Funding | `60` | Settings |
| Open At Minutes Before Funding | `5` | Settings |
| Funding Leg Tolerance (min) | `60` | Settings |
| Signal Poll Interval (sec) | `10` | Settings |
| Exit After Hour (min) | `10` *(диапазон 10–15)* | Settings |
| Paper Trading | `true` *(сначала тест)* | Settings |
| Min PNL % (after fees) | `0.02` | Settings |
| Volume Type | `Contract currency` | Settings |
| Volume | `100` | Settings |
| Asset in portfolio | `Prime` | Settings (для Deposit percent) |
| Slippage % | `0.05` | Settings |

> **Критично:** `Signals Output Path` (scanner) = `Signals Path` (executor) — **один файл**.

**Ожидаемый лог:**

```
✅ FundingSignalCarryTradeBot v1.4.7 инициализирован
⏱️ Вход за 5–60 мин до funding (точное NextFundingTime обязательно), выход через 10 мин после settlement
🔌 Старт: все монеты Disconnect — Connect только по сигналу из CSV
📥 Загружено 8 пар из CSV
✅ Connect: H на binance (HUSDT), биржа=binance, маска=BTCUSDT
⏰ 18:55 UTC — до funding H 5 мин (окно 5–60, settlement 19:00 UTC). Открытие...
✅ Позиции открыты в 15:30:12 UTC, target funding 16:00 UTC
🎯 закрытие позиций
✅ Цикл завершён. Ожидание нового CSV-сигнала
```

---

## Шаг 5. Проверка связки (чеклист)

- [ ] Scanner `Regime = On`, executor `Regime = On`
- [ ] Один и тот же путь к `current.csv`
- [ ] На **executor** Screener есть монеты из CSV-сигнала
- [ ] Scanner пишет CSV (таблица ShortList Scan / лог)
- [ ] Executor видит новый CSV (`📥 Загружено N пар`)
- [ ] Paper Trading = true для первого прогона
- [ ] После funding-цикла executor в `Idle`, ждёт новый CSV

---

## Фаза 4 — 24ч paper-валидация (чеклист)

**Целевые версии (2026-07-08):**

| Компонент | Класс | Версия | Лог OsEngine |
|-----------|-------|--------|--------------|
| Scanner | `FundingShortListSignalCarryTradeBot` | **v1.8.5** | `{имя_экземпляра}Log_*.txt` (часто `v140`) |
| Executor (production) | `FundingSignalCarryTradePNLBot` | **v1.3.91** | `{имя_экземпляра}Log_*.txt` (часто `PricePNL`) |
| Core (CSV/connect/warm) | `CarryTradeCore` | **v1.6.105** | в init PricePNL: `CarryTradeCore v1.6.105` |

> Имена экземпляров в UI (`v140`, `PricePNL`) — это **папки логов/параметров**, не версии ботов. Скрипты Phase 4 по умолчанию ищут `v140Log_*` и `PricePNLLog_*`; при других именах передайте пути в `Invoke-Phase4Check.ps1`.

**Автоматизация (paper):** `scripts/Start-Phase4Validation.ps1` → baseline + первый чек; `Run-Phase4HourlyMonitor.ps1` — каждый час; `Invoke-Phase4Check.ps1 -WriteReport` — ручной чек; `Invoke-Phase4FinalSummary.ps1` — сводка после 24 ч.

**`Invoke-Phase4Check.ps1` (v1.6.78 tooling):** tail **3000**; CSV/diff/connect — **1 ч**; init + settlement `PNL_funding=` — `Find-LogMatch`; warm/HEDGE/ORPHAN — **2 ч**; soft-pass CSV reload; **`heartbeat_alive`** — **<5 мин**; HEDGE — `🚨`/`⚠️` only; ORPHAN — `🛑` only.

> **Live на малых объёмах** — см. **[Фаза 4L](#фаза-4l--24ч-live-валидация-чеклист)** и `Start-Phase4Validation.ps1 -Live`.

---

### Подготовка (до старта)

- [ ] `dotnet build OsEngine.sln -c Debug`; OsEngine.exe из `project/OsEngine/bin/Debug`
- [ ] Scanner **v1.8.7** `Regime = On`, PricePNL **v1.3.91** `Regime = On`
- [ ] В логе init: `FundingShortListSignalCarryTradeBot v1.8.7`, `FundingSignalCarryTradePNLBot v1.3.91`, `CarryTradeCore v1.6.105`, `funding ledger Engine\Log\FundingLedger`
- [ ] `Paper Trading = true` на executor (live balance filter **не** проверяется)
- [ ] Один путь `current.csv` у scanner и executor (`Signals Path`)
- [ ] Коннекторы Binance / Bybit / OKX / Bitget подключены, API валидны
- [ ] `Max Warm Coins` = 8–20 (production-значение)
- [ ] `Enable Debug Logs` = true на время валидации (для `♻️ Funding ledger` restore; потом можно Off)
- [ ] Зафиксировать стартовый WorkingSet OsEngine (Диспетчер задач)
- [ ] Запуск: `.\scripts\Start-Phase4Validation.ps1` (создаёт `Engine/Log/Phase4/phase4_manifest.txt`)

---

### Scanner (каждый час, :35 UTC)

- [ ] CSV появляется ≤ **3 мин** после :35 UTC (`created_at` / лог scanner)
- [ ] Цикл CoinGlass + REST завершается без watchdog abort (v1.8.5, timeout **20** мин default)
- [ ] В логе: `✅ Цикл shortlist-сканера завершён`, экспорт N сигналов
- [ ] Нет зависания >10 мин на одном скане
- [ ] Атомарная запись CSV (`File.Replace`) — нет окна «файла нет» при чтении executor'ом

---

### Executor — CSV reload (после :35)

- [ ] Лог `📥 Загружено N пар` + `diff +A −R =K ↺M` (diff-only warm, core v1.6.17+)
- [ ] `kept-warm` / `=K` ≥ **80%** монет из предыдущего списка (пересечение списков)
- [ ] Нет mass `Disconnect` при hot-reload в `WaitingFunding`
- [ ] `🔌 CSV diff-connect` — операций connect ≈ 2×(A+M), не 2×N
- [ ] Нет шторма `❌ Монета … не найдена на Screener` до готовности каталога (guard v1.6.69+)

---

### Warm / готовность к входу

- [ ] До :54 UTC: `✅ WARM READY` для imminent-монет (settlement в ближайший час)
- [ ] ≥ **80%** imminent-монет `ready` к :54 (обе ноги `IsReadyToTrade`)
- [ ] Нет массовых `long tab=False` на Binance в окне входа (TAIKO-инцидент)
- [ ] Binance-first warm: медленные биржи подключаются раньше (v1.6.67+)

---

### Entry window (:54–:56 UTC)

- [ ] `⏰ :5X UTC — до funding` для монет с settlement :00
- [ ] `📐 PNL CHECK` перед входом
- [ ] Входы при PNL ≥ min; отсев логируется (`⚠️ … открытие пропущено`, не шторм повторов)
- [ ] `[PAPER] LONG/SHORT` в Trade-логе при успешном входе
- [ ] Max Entry Price Spread Filter (если включён) — блоки логируются, не silent skip

---

### Settlement / hold / exit / funding ledger (v1.3.54)

- [ ] Post-settlement отчёт в Telegram (PNL-бот, тип User)
- [ ] В Telegram: `💸 Текущий settlement (модель)` — net + long/short за прошедший settlement
- [ ] В Telegram: `📊 Накопленный funding (с открытия)` — сумма с момента входа (не mark-to-market PNL)
- [ ] В логе после settlement: `PNL_funding=… USDT` → hold **или** `🎯 ARMED` при `< 0`
- [ ] Armed exit: закрытие при `PNL_trading > 0` или до `:50` UTC (параметр `PNL Exit Before Minute Of Hour`)
- [ ] Нет `🚨 ARMED STUCK` >5 мин (bid-fallback v1.3.1+)
- [ ] Orphan-sweep: нет накопления сирот после OpeningFail
- [ ] **Ledger CSV:** для каждой открытой paper-позиции после ≥1 settlement — файл `Engine/Log/FundingLedger/{UniqueComment}.csv`
- [ ] Строки ledger монотонны: `settlement_utc`, `rate_long`, `rate_short`, `amount_*`, `accumulated_*`; без дублей одного `settlement_utc`
- [ ] При полном закрытии пары (`[PAPER] CLOSED`) — ledger-файл **удалён** (`OnPairPositionFullyClosed`)
- [ ] **Рестарт-тест (1× за 24 ч, ручной):** при открытой paper-позиции перезапустить OsEngine → в логе `♻️ Funding ledger: … restored net=…`; накопленный net совпадает с последней строкой CSV

> Funding ledger — **модель** (та же формула, что settlement snapshot). Фактические выплаты биржи — Phase 3 (REST reconcile), в критерий фазы 4 **не входят**.

---

### Стабильность / UI / память

- [ ] Heartbeat каждые 5 мин: `💓 watchdog … жив` (Regime=On) или `💤 Heartbeat: бот жив` (Regime=Off/OnlyClose)
- [ ] OsEngine UI отвечает в :35 и :54 (нет freeze >30 с)
- [ ] WorkingSet стабилизируется < **3 GB** за 24 ч (рост <500 MB/ч без новых монет)
- [ ] При stuck: лог `♻️ … abandon gen=` и poll снова пишет watchdog ≤3–5 мин (v1.6.92); нет бесконечного hang `⏭️ poll tick пропущен`
- [ ] Settlement/armed обрабатываются **до** open в funding-цикле (v1.6.66+)
- [ ] Ledger на диске: число `FundingLedger/*.csv` ≈ числу открытых carry-пар (не растёт без открытых позиций)

---

### Артефакты по итогам 24 ч

- [ ] `v140Log_*.txt`, `PricePNLLog_*.txt` за сутки
- [ ] `Engine/Log/Phase4/check_*.txt` — ≥20 hourly reports
- [ ] `current.csv` timestamps (≥20 циклов)
- [ ] `Engine/Log/FundingLedger/*.csv` — снимок на конец прогона (или пусто, если все позиции закрыты)
- [ ] Profile A/B при необходимости (`scripts/Profile-OsEngine.ps1`)
- [ ] Сводка: `Invoke-Phase4FinalSummary.ps1` — входов / settlements / armed / ledger restore / инцидентов

---

### Критерий успеха фазы 4

| Уровень | Условие |
|---------|---------|
| **Pass** | Авточек `Invoke-Phase4Check` ≥ **20/24** часов с score ≥ **85%** checks OK |
| **Critical (fail)** | UI hang >30 с, пропущенный CSV >65 мин, mass disconnect storm, poll stuck >15 мин без recovery |
| **Funding ledger** | При ≥1 открытой позиции через settlement: Telegram-блоки + CSV append; после close — delete; рестарт-тест OK |
| **Paper scope** | Не требует live fills / фактический funding с биржи / margin stress |

После pass: `Paper Trading = false`, малый live-объём, мониторинг первых 3 settlement вручную — **или сразу [Фаза 4L](#фаза-4l--24ч-live-валидация-чеклист)**, если paper уже пройден / пропущен.

---

## Фаза 4L — 24ч live-валидация (чеклист)

**Когда:** реальные ордера на **малых** объёмах; допустим старт с **уже открытыми** carry-парами. Инфраструктурные пункты (scanner, CSV diff, warm, settlement, ledger, память) — те же, что в [Фазе 4](#фаза-4--24ч-paper-валидация-чеклист); ниже — **только отличия live**.

**Версии и скрипты:** Scanner v1.8.8, PNL v1.3.91, Core v1.6.105, FundingSignals v1.3.2. `Invoke-Phase4Check.ps1 -Live` — tail 3000, CSV 1 h, heartbeat <5 m.

```powershell
cd C:\OsEngine-master\scripts
.\Start-Phase4Validation.ps1 -Live          # manifest Mode: Live
.\Run-Phase4HourlyMonitor.ps1 -Live         # или читает Mode из manifest
.\Invoke-Phase4Check.ps1 -Live -WriteReport
.\Invoke-Phase4FinalSummary.ps1
```

---

### Подготовка (4L — отличия от paper)

- [ ] **`Paper Trading = false`** на executor
- [ ] **`MaxPoses`**, `Deposit percent` / `Contracts` — минимальные, но достаточные для прохождения фильтров
- [ ] USDT на **всех** биржах ног (live balance / exposure guard **активен**)
- [ ] Зафиксировать baseline: открытые пары, балансы, `FundingLedger/*.csv`, позиции на биржах
- [ ] `Enable Debug Logs = true` (ledger restore + диагностика hedge/orphan)
- [ ] Запуск: `Start-Phase4Validation.ps1 -Live`

---

### Entry window — live

- [ ] `✅ … готова к открытию` → `EXECUTE:` в Trade-логе и/или `… открыта в … UTC` в System
- [ ] User Telegram: `⚡ EXECUTE` с long/short биржами (не `[PAPER]`)
- [ ] Обе ноги исполнены; `OpenVolume` long = short; mismatch → rollback, не сирота
- [ ] Отказы логируются: `открытие пропущено`, `exposure … ≥ max`, `ликвидность`, `short ордер не создан — long откат`
- [ ] Limit fill в пределах `Slippage %`; нет зависших ордеров >3 мин в окне входа
- [ ] Позиции видны на **вкладках OsEngine**; вкладка Paper Positions пуста

---

### Settlement / exit / ledger — live

- [ ] Всё из [Фазы 4 — settlement/ledger](#settlement--hold--exit--funding-ledger-v1354), но:
- [ ] Закрытие — **реальные** ордера (не `[PAPER] CLOSED`); ledger удалён после полного close
- [ ] **Critical:** нет `HEDGE` (кроме `отложено`) и `ORPHAN` с реальными ногами
- [ ] **OpeningFail** → `↩️ … откат противоположной ноги`; нет накопления сирот
- [ ] Опционально: 1–2 settlement сверить с историей funding на бирже (Phase 3 lite, не блокер)

---

### Рестарт OsEngine (4L)

- [ ] **1× за 24 ч**, только в спокойное окно (не :54–:00, не armed, не OpeningFail)
- [ ] До рестарта: снимок ledger CSV + позиций на биржах
- [ ] После: `♻️ Funding ledger: … restored`; recovery ног; без лишнего hedge
- [ ] **Альтернатива:** отложить рестарт до закрытия текущих пар

---

### Критерий успеха фазы 4L

| Уровень | Условие |
|---------|---------|
| **Pass** | `Invoke-Phase4Check.ps1 -Live` ≥ **20/24** @ ≥ **85%** |
| **Critical (fail)** | Всё из Фазы 4 **+** недохедж, сирота с live-ногой, partial open без rollback, зависший armed с открытыми ордерами |
| **Execution** | ≥1 цикл open → settlement → hold/armed → close **без** HEDGE/ORPHAN (или только отложенный hedge) |
| **Funding ledger** | Как в Фазе 4 (модель + CSV + delete on close) |
| **Не в scope** | Полный REST-reconcile funding с биржей |

После pass: постепенное увеличение объёма; первые 3 live settlement — ручной мониторинг PNL и ledger.

---

## Временная шкала одного цикла (UTC)

```
:35       Scanner: CoinGlass → REST funding → CSV
          Executor: Idle, мониторит файл

:35–:59   Executor: новый CSV → Connect; вход когда до funding ≤ Max Minutes Before Funding

~:00–:08  Settlement funding на биржах (время может отличаться по ногам)

:10–:15   Executor: Close (после target funding + Exit After Hour) → Disconnect → Idle

:35       Scanner: следующий цикл
```

---

## Частые проблемы

| Симптом | Причина | Решение |
|---------|---------|---------|
| CSV не появляется | Scanner Off / CoinGlass error | `Regime=On`, лог CoinGlass, fallback `BTC,ETH,SOL` |
| REST funding 0 строк | Символ не на бирже / rate limit | Лог `REST funding`, увеличить `API Request Delay` |
| Chromium не установился | Нет интернета / нет прав | `install_coinglass_playwright.ps1` |
| Executor не видит сигнал | Разные пути к CSV | Сверить `Signals Path` = `Signals Output Path` |
| Монета не найдена | Нет инструмента на Screener / неверная маска | Добавить `HUSDT` / `H-USDT-SWAP`; проверить Symbol Example |
| Повтор `❌ RE на bybit` | Монета уже в сессионном исключении | Норма для v1.2.3+; перезапуск OsEngine сбросит список |
| «нет вкладок» в логе | Screener пуст или вкладки ещё грузятся | Добавить инструменты; бот повторит Connect до 10 мин |
| `NullReferenceException` в RiskManager | Гонка `ClearJournals` / `SetNewJournal` при старте | Обновите до v1.2.6+ (пересборка OsEngine) |
| Ошибка `Collection was modified` | Перечисление `Tabs`/`PositionsAll` во время screener refresh | Обновите до **v1.6.41+** (`CarryTradeJournalSnapshot`); для `Tabs` — v1.2.5+ |
| Шторм `HEDGE` после рестарта | Recovery + hedge до готовности вкладок | Обновите до **v1.6.41+** (`CanExecuteLegHedge`, dedup recovery) |
| `poll-цикл не отрабатывал` каждые 3 мин | Self-heal маскировал залипание (`_lastPollWorkUtc`) | Обновите до **v1.6.41+** |
| `✅ открыта` + `OpeningFail` (lot size) | Объём не кратен lot / ноги разного размера | Обновите до **v1.6.42+** (`TryAlignPairVolume`, `OpenedLegVolumesMatch`) |
| `carry-сироты` при открытии 2-й пары в том же окне | In-flight owned ноги ошибочно считались сиротами | Обновите до **v1.6.43+** (`CarryTradeOrphanOpenGuard` + `HasUnownedCarryLegs`) |
| Ошибка таблицы Connect | Race при одновременных `UpdateConnectionsTable` / перечислении `TradePairs` | Обновите до **v1.4.8+** |
| PNL < min, сделка не открыта | Фильтр executor | Проверить live spread (scanner log `spread=`); Min PNL %; комиссии Ex N% |
| PNL −10…−50% в логе (до v1.3.9) | Баг масштаба funding ×100 | Обновить до **v1.3.9+**; перезапустить бота |
| Сироты / незакрытые ноги (до v1.4.0) | OpeningFail без отката, дубли монеты в CSV | Обновить до **v1.4.0+**; закрыть вручную остатки |
| `Подключение к торговой площадке отсутствует` при close | Биржа disconnect | Цикл не сбрасывается — повтор close на poll; форс через ≥3 мин |
| Hedge при disconnect одной ноги | Ожидание немедленного hedge | **Не выполняется** — см. раздел «Дисконнект одной ноги» ниже |
| Два scanner | Конфликт записи | Один scanner на один CSV |

---

## Дисконнект одной ноги (монета / биржа)

**Важно:** потеря API-соединения и фактическая потеря позиции обрабатываются по-разному.

| Ситуация | Реакция бота |
|----------|--------------|
| **Потеря связи** (`IsConnected=false`, `EventsIsOn=false`) — позиция на бирже ещё жива | Переподключение, удержание вкладки (`open-leg` pinned), **hedge второй ноги не делается** |
| **Позиция исчезла** (ликвидация, ручное/внешнее закрытие) — в journal нет Open/Closing | **Leg Integrity Monitor** → hedge второй ноги (`CarryTradeLegHedge`) |

Leg Integrity смотрит на **journal** (`PositionsAll`), а не на `IsConnected`. Пока позиция в состоянии Open/Opening/Closing — нога считается живой, даже если вкладка offline.

### Алгоритм при disconnect (poll ~каждые несколько секунд)

1. **Open-leg pinned:** `CollectOpenPositionLegTabs` — обе ноги остаются в `allowed`, тиринг Warm/Cold их не отключает.
2. **Reconnect:** `EnsureOpenLegTabsConnected` → `EventsIsOn=true`; при `IsConnected=false` → `ForceReconnectTab`.
3. **Защита от CSV-diff:** `DisconnectPairLegsIfUnused` / `DisconnectCoinsForCurrentPairs` пропускают пары с `PairHasOpenLegs`.
4. **Leg Integrity (5 с):** hedge только если одна нога пропала из journal **и** это не штатное закрытие бота (`CarryTradeClose`/`Rollback`, `ClosingSinceUtc`) → User `🚨 HEDGE`.
5. **Штатное закрытие пары** при offline-ноге: `ForceReconnectTab` + ожидание до **3 мин** → форс `CloseAtMarket` на **этой же** ноге + User `🛑 ORPHAN` (не hedge противоположной).

**Ручной disconnect** (`ManuallyDisconnectedTabs`): автопереподключение и `ForceReconnectTab` **не выполняются**; hedge — только после подтверждённого закрытия позиции на бирже.

**Дисконнект всей биржи:** тот же алгоритм для всех вкладок screener; hedge на другой бирже — только после исчезновения первой ноги из journal.

---

## Память и отмена (v1.3.0)

| Механизм | Назначение |
|----------|------------|
| `CancellationTokenSource` | Отмена CoinGlass/REST при DeleteBot, новом цикле или **Regime Off** (scanner) |
| `ApplyRegimeMonitoring` | Scanner: Regime Off → `StopPolling` + cancel CTS; Executor: Off → отписка свечей; **OnlyClose** → poll без CSV/входов, только закрытие open legs |
| `_fetchGeneration` | Отменённый async-цикл не сбрасывает флаг in-progress нового цикла |
| `JsonDocument` / `HttpResponseMessage` | `using` в `FundingRestFetcher` — без утечки на каждый запрос |
| Playwright | `DisposeAsync` на DOM handles, `browser`/`playwright` в `finally` |
| DeleteBot | Очистка коллекций, остановка timer, cancel CTS |

---

## Версии

| Компонент | Версия |
|-----------|--------|
| FundingShortListSignalCarryTradeBot | **1.8.12** |
| FundingSignalCarryTradeBot (CarryTradeCore) | **1.6.161** |
| FundingSignalCarryTradePNLBot | **1.3.147** |
| FundingSignalPredictiveCarryTradeBot | **0.1.6** |
| FundingSignalBasisSpreadBot | **1.0.7** |
| FundingSignalsService | **1.3.3** |
| SmartMoneyDivergenceScannerBot / ExecutorBot | **1.4.8 / 1.9.6** |
| ManagerBot | **1.0.9** |
| Microsoft.Playwright | 1.50.0 |

### Carry v1.6.161 (2026-08-29) — idle trim + TryReLoadTabs AOR

**Задача:** Tabs[] росли в idle (Select All / refresh), а `TryReLoadTabs` падал AOR после `Delete()` (список уже выбросил вкладку). Watchdog 2000×10 убивал процесс при живых ногах.

**Executor Core (v1.6.161):**
- Periodic **idle** full trim: tabs>180, нет open/unowned, throttle 15 мин.
- Trim (pending / safeMode / idle) **не** в ±10 мин hourly funding UTC.
- `TryReLoadTabs`: после Clear/Delete снимать вкладку по `ReferenceEquals`, не `RemoveAt(i)`.

**ManagerBot (v1.0.9):** defer kill при live Open/Opening/Closing и funding-окне; Memory — compact+remeasure; defaults 2800×20 / uptime 45.

**Память (аудит v1.6.161 / 1.0.9 / SM 1.9.6):** чисто.
- нет новых Dictionary / таймеров / event-подписок;
- reuse `_lastAutoTrimUtc`; Manager — DateTime defer-лог + эфемерный List на probe;
- SM confirm — DateTime; live persist в тот же open-store файл.
- Finalize: утечек нет.

### Carry v1.6.160 / PNL v1.3.147 (2026-08-26) — STORJ deposit-protection (×10)

**Инцидент:** STORJ 25.08 +4.83 при dump −10.9%/−12.7% (Bybit long / Binance short, плечо ×10 isolated liq ≈10%). HOLD потому что `PNL_funding ≥ 0` не ARM. Выход по OI cascade −22.6%, не по цене. Depth-gate: 20+ skip 0.03–1.4×, затем один tick ×6.8 → EXECUTE, notional **$180** (~47% от $382). 26.08 rollback leftover −0.69 — следующий UTC-день, cooldown 90 мин и Max Coin 2/24h не блокировали.

**Fix (A1+A2+A3+B*+B):**
1. **Max Notional USDT** default **80** (0=выкл). Auto Volume Free % 40 — пол от free; это верх. ~21% equity; isolated liq % тот же, wipe $18→$8.
2. **Depth Cover Pass Polls** default **3** — cover ≥ k три подряд poll (~20–30с). Нет стакана — fail-open. Стрик на `CarryTradePair` (CSV Unchanged copy).
3. **24h coin block** после OI cascade / opening-rollback residual. Reuse `_coinLastCloseUtc` (until = now+1440). Обычный close — по-прежнему Coin Reentry Cooldown 90 мин.
4. **Mark Move Stop %** default **6** — force close если `|Δmark|` любой ноги от входа ≥6%, даже при `PNL_funding ≥ 0` (до isolated liq ~10%).
5. **Adverse Basis Stop %** default **1.0** — close-spread vs entry-spread против хеджа >1%. 25.08 basis в плюс (~+1.8%) не режется.

Не меняли: mismatch tolerance 2%; REST; OI defer до 1-го settlement; Predictive 0.1.6.

> **Память (finalize):** чисто. Нет новых Dictionary/таймеров/подписок на боте. 4 StrategyParameter (Max Notional, Depth Polls, Mark Move, Adverse Basis). `DepthCoverPassStreak` / `IncidentReentryBlock` — int/bool на `CarryTradePair`, не в `SaveStr`. `_coinLastCloseUtc` хранит until (prune каждый poll, 48ч после until, Clear в DeleteBot). Helpers `CarryTradeDepositGuardLogic` / `ShouldBlockEntryWithStreak` stateless. `ResolvePairTabs` на close-poll без кэша.

### Predictive v0.1.6 / Carry v1.6.159 (2026-08-25) — NextFundingTime roll-forward + Warm Tier 480

**Инцидент:** Predictive без входов: лог «нет точного NextFundingTime (…:08:00 UTC)» в 08:16. Время не отсутствовало — просроченный слот. CSV 07:36 ещё с 08:00. Warm Tier: прошедшее → Cold → WS не обновляет next → пин отвергает прошлое.

**Fix (A+C, без REST):**
1. `TryObserveFundingTime` — прошедший более поздний слот (CSV 08:00) бьёт старый пин 04:00.
2. `TryRollForwardExpiredFundingTime` — interval 1/4/8h с вкладки/кэша, только если слот просрочен ≤60м. Не CSV `480`.
3. Warm-tier grace 20м после :00, если будущего слота ещё нет (вкладки остаются On, WS успевает прийти).
4. Predictive Warm Tier ctor/default **480** (8h цикл). PricePNL 120 без изменений.
5. Лог: `просрочен HH:mm` vs `нет`.

> **Память (finalize):** чисто. Нет новых полей на боте/ConnectionManager. Helpers stateless. `RefreshLegFundingTime` пишет в существующий `Funding` cache. `FilterByWarmTier` — прежний per-call `List`. Predictive — bump `WarmTierMinutes`, без Dictionary/таймеров/подписок.

### Predictive v0.1.5 (2026-08-23) — Warm Tier 240 + journal lock

**Warm Tier:** ctor ставит 240, если в файле &lt; 240 (буфер 15м + kill −30м).

**Journal:** `PositionController.Activate` без lock — `InvalidOperationException` (Task.Start дважды) при старте многих вкладок. Lock как у `Log.Activate`; snapshot списка в watcher.

> **Память (finalize):** чисто. `_lastPredictiveSkipReason` prune keep-set + Clear DeleteBot/cycle; ring Core; seed/hour/ToArray эфемерны; без новых таймеров.

### Carry v1.6.158 / PNL v1.3.146 (2026-08-24) — BICO opening-rollback leftover

**Инцидент 24.08 11:58 UTC:** PricePNL `EXECUTE BICO` long Bybit #3175 + short OKX #3176. Short partial 7447 vs long 9646 (grace 15 с истек). Rollback закрыл short (`CarryTradeVolumeMismatchRollback`, −0.37 USDT); long остался. Bybit Disconnect в 11:59:06; poll NRE `TabMayHaveOpenPositions`. Integrity suppress hedge: short Done ботом. Opening flags сброшены → residual sweep остановился. Settlement `PNL_funding≥0 → держим` naked long.

**Fix:**
1. `ShouldSuppressSurvivorHedge` — не suppress по Done пропавшей ноги; только Closing выжившей / `ClosingSinceUtc`.
2. `NeedsRollbackResidualSweep` — sweep после `ClearOpeningInProgressFlagsOnly`.
3. PNL `ShouldCloseRollbackResidual` — не HOLD остаток rollback.
4. Partial-fill grace 15→60 с.
5. `TabMayHaveOpenPositions` — один snapshot `PositionsAll`, catch любой Exception.

> **Память (finalize):** чисто. Нет новых Dictionary/List-полей, CTS, timer, event-подписок. `NeedsRollbackResidualSweep` / `ShouldCloseRollbackResidual` — stateless. `TabMayHaveOpenPositions` — локальный snapshot `PositionsAll`, не кэш. `MonitorOpeningInProgress` — per-tick `ToList` по существующему `TradePairs`, не удерживается. **Проверка памяти: чисто.**

### Carry v1.6.157 / Predictive v0.1.4 (2026-08-23) — warm/gate после 0 open

**Ночь 22–23.08:** гейт 245 batch, 0 paper open. Причины: clock-imminent внутри kill; `ready-бирж 0/4`; warmup 30м после рестарта; спам ⛔.

**Fix:** Predictive warm-cap без clock-imminent, rank `|velocity|`; gate warm 15м (30м только если Min Accel>0); seed ring из `PredictiveBotShadow`; shadow `gate_enter/gate_reason`; Max Velocity 0=off; cap 24; hourly p50/p90; ⛔ только смена причины. Порог 0.05 не меняли. PricePNL imminent 15м без изменений.

> **Память:** +1 Dictionary skip-reason (prune keep-set, Clear DeleteBot/cycle). Seed/hour — эфемерные списки. **Проверка памяти: чисто.**

### Predictive v0.1.3 (2026-08-22) — UI параметры

**Проблема после подключения:** вкладка Predictive показывала `0,000005` / `0,00005`; на Settings висели clock `Max/Open At Minutes` (вход по ним не идёт); Warm 8 / Tabs 6 — меньше вселенной PricePNL.

**Fix:** пороги в `bp/15m` (0.05–0.50 = те же 0.000005–0.00005); clock-параметры не создаются при `UsesPredictiveEntry`; checkbox `Require Cross-Ex Div Velocity`; one-shot 8→50 / 6→12 / 120→240. Volume/комиссии/Regime не трогаем.

> **Память:** без новых коллекций/таймеров. **Проверка памяти: чисто.**

### Carry v1.6.156 / PNL v1.3.145 / Predictive v0.1.2 (2026-08-22) — sibling Predictive

**Цель:** отдельный executor рядом с PricePNL. Вход — `EvaluateBotGate` (velocity/accel + kill-zone), не clock 5–60м. Выход — тот же PNL HOLD/ARMED.

**CSV:** оба читают один `current.csv` (scanner — единственный writer). Файл от двух reader'ов не портится.

**Запрет двух Live:** не про путь к файлу. Два Live на одном счёте откроют ту же пару дважды (два long+short), гонка UniqueComment/recovery, двойной Connect/API. Схема: Predictive Paper + PricePNL Live, или наоборот. Paper всё ещё греет вкладки (API), ордера на биржу не шлёт.

**Инварианты:** Warm Tier 240м; shadow `Engine/Log/PredictiveBotShadow`; TimeNormalizedEdge не в gate; Δvelocity checkbox Off; zero-new-REST. PricePNL вход не менялся (virtual hook default = clock).

> **Память (v0.1.2 finalize):** чисто. Нет своих Dictionary/таймеров/подписок; reuse `_predictiveFundingHistory` (prune keep-set+age, max 60/ключ, Clear в `DeleteBot`); `recordNow:false` на poll; ShadowStore file-only.

### Carry v1.6.155 / PNL v1.3.144 (2026-08-22) — restore Done не в Active

**Проблема:** после screener trim `ScreenerJournalArchive.TryRestoreIntoJournal` поднимал закрытые сделки через `SetNewDeal` → `SetNewPosition` всегда клал их в `_openPositions`. Done-нога (COTI #863, 13.08, vol=0) висела в «Активные».

**Fix:** `SetNewPosition` не добавляет `Done` / `OpeningFail` в OpenPositions (только ClosePositions); после restore — `NeedToUpdateStatePositions`.

> **Память:** чисто — без новых коллекций/таймеров/подписок; reuse `_openPositions` и `_close*Changed`. **Проверка памяти (finalize): чисто.**

### Carry v1.6.154 / PNL v1.3.143 (2026-08-22) — Predictive Shadow IC eval → keep_shadow_only

**Цель:** offline join shadow OK-эпизодов с funding ticks + clock@5m (~7 суток, ~700k rows).

**Результат (не код-gate):**
1. Trade gate / Dual **не** включать. Funding на settlement; early Pred print в 68.6% сжимается к tick.
2. Fair tradable (clock spread ≥ p70): Pred settle lift **отрицательный**; velocity/confidence Spearman IC ≈ 0.
3. Сырой edge→settle IC (+0.45) = persistence спреда, не alpha velocity. Shadow Log оставить On; следующий кандидат — residual `settle−clock`.

> **Память:** без новых коллекций/таймеров; `_predictiveFundingHistory` prune keep-set+age, Clear в `DeleteBot`; `PredictiveFundingShadowStore` file-only; per-sample List/HashSet эфемерны. **Проверка памяти (finalize): чисто.**

### Scanner v1.8.12 / Carry v1.6.153 / PNL v1.3.142 (2026-08-22) — Bitget L/S owner

**Проблема:** A–D не заполнили hub Bitget L/S: пять ботов stampede `account-long-short` → 429 → `Set(0)` no-op → C снова REST.

**Fix (пакет E):** один `BitgetLsOwner` на процесс (2 с/запрос, пауза в funding-окне, очередь cap 400). SM/PD/v140/snapshot/squeeze только hub + enqueue. Тег 429: `bitget-ls-owner`.

> **Память:** Queue+Dictionary cap 400; один LongRunning Task + CTS на процесс (не Dispose в DeleteBot). AutoStart=false в тестах. **Проверка памяти: чисто.**

### Scanner v1.8.11 / Carry v1.6.152 / PNL v1.3.141 (2026-08-17) — stale L/S keep-last-good

**Проблема:** оптимизация API (hub TTL, phase1 CSV без OI/L/S, Bitget 429) оставляла фильтры с нулями: squeeze fail-open, SM/PD bias на Binance, Basis open-gate резал пары с ногой Bitget.

**Fix:**
1. v140 phase1: `SignalCsvKeepLastGoodMetricsLogic` — нули OI/L/S не затирают предыдущие метрики той же пары.
2. Hub: Bitget/OKX L/S last-good до 15 мин при 429 (`TryGetAllowStale`); Set(0) по-прежнему no-op.
3. PD Snapshot: не REST OKX L/S; Bitget L/S только если hub пуст >15 мин. Offset 12 уже был.
4. Open-gate: Bitget 429 не блокирует пару, если оба стакана живы (WS).

> **Память:** чисто — эфемерный Dictionary на CSV export; hub тот же ConcurrentDictionary; prune cutoff = 15 мин. Без новых таймеров/полей. **Проверка памяти (finalize): чисто.**

### Carry v1.6.151 / PNL v1.3.140 (2026-08-17) — Journal leftover без биржевого слота

После flatten 16–17.08 журнал держал `Opening` + `Fail` (vol=0) при пустом `PositionsOnBoard`. `CloseAtMarket` на фейк слать нельзя.

**Защита:** board прочитан и оба слота 0 → `DeletePosition` leftover (не UniqueComment), ордер не отправляем. Board > 0 — по-прежнему market reduceOnly. Board не прочитан / offline — reconnect, journal не трогаем.

> **Память:** без новых Dictionary/таймеров. Throttle ghost-log — `_lastForceCloseAttempt`. **Проверка памяти: чисто.**

### Carry v1.6.150 / PNL v1.3.139 (2026-08-17) — Emergency same-exchange leftover flatten

После flatten-шторма 16.08 DealController держал **Buy и Sell Open** на одной вкладке с `SignalTypeOpen=CarryTradeExchangeResidualFlatten` (не UniqueComment). Recovery/SweepOrphans/OnlyClose pin их игнорировали → `EventsIsOn=false`, flatten не вызывался.

**Защита:**
1. Detect: на вкладке live non-carry Buy **и** Sell, либо любой live flatten-signal. UniqueComment dual-exchange не трогаем. Одна non-carry нога без flatten — не трогаем.
2. Pin этих вкладок в `GetAllowedSignalTabs` (OnlyClose и On), иначе Enforce гасит EventsIsOn до journal-шагов.
3. `SweepEmergencySameExchangeResiduals` после SweepOrphans: connect → стакан → `CloseAtMarket` reduceOnly оба слота. UniqueComment не закрываем; volume = journal leftover, board только если нет owned-ноги на слоте. Без recovery-пары.
4. Оба слота = board **или** journal Buy+Sell → market, не 20s chase.
5. Open-guard: та же монета не открывается поверх leftover.

> **Память (аудит v1.6.150):** без новых Dictionary/таймеров/подписок. Pin и sweep — per-tick scan journal (как SnapshotJournalLegBindings). Throttle — существующий `_lastForceCloseAttempt` (prune 10 мин). Per-call List в CollectMatching не удерживаются. **Проверка памяти: чисто.**

### Carry v1.6.149 / PNL v1.3.138 (2026-08-17) — Flatten hybrid limit chase

**Гибрид residual flatten:**
1. Journal той же стороны **и** на вкладке только один слот → `SubmitCloseOrder` (CloseAtLimit + reprice), chase **20 с** (не штатные 90 с), затем market reduceOnly.
2. Оба слота на вкладке / нет journal / synthetic remainder → сразу `CloseAtMarket` reduceOnly.
3. Limit-ветка без throttle 30 с (иначе reprice не успевает); market-ветка — 30 с как раньше.

> **Память (аудит v1.6.149):** без новых Dictionary/таймеров/подписок. Limit-chase пишет в уже существующие `_limitCloseSinceUtc` / `_lastCloseRepriceUtc` (prune 10 мин). Лог/remainder throttle — доп. ключи в `_lastForceCloseAttempt` (тот же prune). Per-call `List` в CollectMatching / PositionsOnBoard — не удерживаются. Synthetic `Position` не в journal. **Проверка памяти: чисто.**

### Carry v1.6.148 / PNL v1.3.137 (2026-08-17) — Flatten residual reduceOnly

**Инцидент 16.08:** `CarryTradeExchangeResidualFlatten` слал `SellAtMarket`/`BuyAtMarket` (Open, Bybit `reduceOnly=false`). Hedge: close short через Buy open открывал long на той же бирже → long+short на одном слоте (COW/WAL).

**Защита:**
1. Flatten только `CloseAtMarket` (`PositionConditionType.Close` → `reduceOnly` на фактический `positionIdx`).
2. Живой journal той же стороны → `CloseAtMarket` по позиции; остаток без journal — synthetic Close (не в журнал).
3. Противоположный journal-слот не трогаем. Offline — reconnect, ордер не шлём.
4. Pure logic + tests: `CarryTradeResidualFlattenLogic`.

> **Память:** без новых Dictionary/таймеров; throttle 30s через существующий `_lastForceCloseAttempt`. **Проверка памяти: чисто.**

### Carry v1.6.147 / PNL v1.3.136 (2026-08-16) — ComparePositions orphan → Telegram

**Платформа — ComparePositionsModule:**
- Сирота = robots L/S/T = 0 и portfolio ≠ 0 (WAL-USD Error в UI сравнения).
- Без галочки «Автоматическое сообщение» — orphan-only scan всех портфелей сервера.
- С галочкой — полный compare + orphan alerts.
- На подтверждённый orphan: `LogMessageType.Error` (лог) + `LogMessageType.User` (Telegram при User Send On); User throttle 15м/security.
- Задержка UI «в секундах» = `Sleep(sec*1000)`.

> **Память:** +1 Dictionary throttle на ComparePositionsModule (prune age 2h). **Проверка памяти (finalize): чисто.**

### Carry v1.6.146 / PNL v1.3.135 (2026-08-16) — WAL/OKX exchange residual orphan

**Инцидент:** WAL 15.08 11:59 Bybit long + OKX short; после Connect batch journal short (#876) пропал; recovery single-leg закрыл только Bybit; `ClearBothGone` сбросил ownership при живом OKX short → equity drift / ручное закрытие.

**Защита (carry):**
1. `TryRebindMissingJournalLegs` по `UniqueComment` перед force-close recovery single-leg (+ orphan sweep).
2. `ClearBothGone` / complete-close **блокируются**, пока `PositionsOnBoard` residual по монете ≠ 0; alert `ORPHAN exchange residual`.
3. Flatten residual market (`CarryTradeExchangeResidualFlatten`) на вкладках монеты.
4. Pure logic + unit tests: `ShouldDeferSingleLegForceClose`, `HasMissingSideExchangeResidual`, `ShouldBlockClearBothGoneForExchangeResidual`.

> **Память:** без новых Dictionary/таймеров на carry; scan существующих вкладок. **Проверка памяти: чисто.**

### Carry v1.6.145 / PNL v1.3.134 (2026-08-16) — DealController Load/Save sharing violation

**Инцидент 16.08 05:38:** `System.IO.IOException` — `The process cannot access the file '…\63 PricePNLtab0DealController.txt' because it is being used by another process` в `PositionController.Load` line 128. Screener recreate вкладки: Watcher `SavePositions()` держит `StreamWriter`, конструктор новой вкладки читает тот же файл через `new StreamReader(path)` (`FileShare.Read` vs writer). Файл был пустой журнал (`Percent` / `0,05`, 15 байт) — сделок не потеряно; на вкладке с позициями `Load` fail → пустая память → следующий Save мог затереть DealController.

**Fix:**
1. `PositionController.Load` / `LoadStopLimits`: повтор открытия файла (до 8 попыток, backoff Sleep) пока writer не закроется. `FileShare.Read`, не `ReadWrite` — иначе можно прочитать недописанный файл.
2. `SavePositions` / stop-limits: тот же retry на `StreamWriter`; при residual `cannot access` вернуть `_needToSave = true` (раньше флаг сбрасывался и запись терялась до следующего изменения).

> **Память:** чисто — два static helper; `FileStream`/`StreamReader` в `using`; Sleep на стеке конструктора вкладки; без новых коллекций/таймеров/подписок. **Проверка памяти (finalize): чисто.**

### Carry v1.6.144 / PNL v1.3.133 (2026-08-15) — GWEI archive lie + naked-leg harden

Инцидент GWEI (16–17.07): CSV `exit_short=0.08532` → фейковый trading **−26.62**; журнал/кошелёк ≈ **−0.11**. Armed close по fallback `short=entry` закрыл только long при offline short → 13 мин голой ноги.

1. **A1 journal match:** `MatchesPairLeg` при заданном `UniqueComment` — только comment + PosLong/PosShort, без `MatchesPairCoin` (архив больше не берёт чужой GWEI Sell).
2. **A2 archive sanity:** `|exit−entry|/entry > 20%` или close-spread `> 5%` → не персистить выброс, fallback на entry + лог.
3. **B1:** ArmedProfit close запрещён, если exit = entry/center fallback; дедлайн `:50` жив.
4. **B2:** обе ноги открыты + peer offline → hedge hold (не закрывать живую); half-close → flatten **30s** когда вкладка connected; `CloseAtMarket` при `IsConnected==false` по-прежнему нет.
5. **B3:** dead book — skip ARM, skip новый вход; Dead Book Force Close default **15** мин (PricePNL: Max Coin Entries/24h **2**, Allow Best PNL With Open **False**).

> **Память:** чисто — stateless `CarryTradeDeadBookLogic` / `CarryTradeArchiveExitSanityLogic` / методы orphan-close; без новых коллекций/таймеров. **Проверка памяти (finalize): чисто.**

### Carry v1.6.136 / PNL v1.3.124 (2026-07-28) — open-path: L/S CSV, depth-gate, auto-volume

Цель: чуть больше успешных входов и меньше «номинально плюс / реально минус» при Volume↑ / балансе ~$390.

1. **Live L/S в open-window → только CSV/hub:** `CarryTradeLiveMetricFetchGate.ShouldSkipLiveRest` теперь всегда skip при `inOpenWindow` (даже CSV=0 → fail-open squeeze). Убирает BitGet `entry-squeeze-ls` 429 storm → open-gate.
2. **Soft depth-gate:** UI `Min Book Depth Cover (×)` default **3** (0=выкл). Перед ордером `MeasurePairDepth` → skip если cover &lt; k на любой ноге с данными стакана; нет стакана → fail-open.
3. **Auto-volume:** UI `Auto Volume Free %` default **40** (0=выкл). `notional = min(UI Volume, floor(min(freeLong,freeShort)×frac))` — бедная нога; лог `📉 auto-volume notional …`.

> **Память:** чисто — 2 StrategyParameter + stateless `CarryTradeBookDepthGateLogic` / `CarryTradeAutoVolumeLogic`; `MeasurePairDepth`/`TryGetFreeUsdt` — эфемерные списки на вызов; без новых коллекций/таймеров/event-подписок. **Проверка памяти (finalize): чисто.**

### Carry v1.6.143 / PNL v1.3.132 (2026-08-15) — Predictive Shadow Phase 0 (funding velocity observe)

**Цель:** собрать датасет для калибровки «вход на разгоне funding, не на пике» без влияния на торговлю.

**Fix / feature:**
1. UI `Predictive Shadow Log` (default On) — 1×/мин сэмпл active CSV-пар → `Engine/Log/PredictiveShadow/shadow_yyyyMMdd.csv`.
2. Ring history per `exchange|security` (45м / max 60 samples) → velocity/accel spread (short−long); kill-zone −30м/+15м; signal reason без trade gate.
3. Zero-new-REST: только `FundingCaches` / `pair.Funding*`.

> **Память:** +1 `PredictiveFundingHistoryStore` Dictionary на бот; prune keep-set + age; Clear в `DeleteBot`; без новых таймеров/подписок. **Проверка памяти (finalize): чисто.**

### Carry v1.6.142 / PNL v1.3.131 (2026-08-15) — CandleSeries NRE на screener refresh + OkxServer SoftWake wiring

**Инцидент 14.08 06:04:** `NullReferenceException` в `CandleSeries..ctor` line 29 ← `AServer.StartThisSecurity` во время PricePNL reinit + Wake ×25 + OKX reconnect + **Screener refresh (full)** 06:04:04. `BotTabSimple.Delete` → `TimeFrameBuilder.Delete()` обнуляет `CandleSeriesRealization`, пока фоновый Subscribe ещё зовёт `StartThisSecurity`. Тот же стек на Binance/Bybit (не OKX-only).

**Fix:**
1. `AServer` / Tester / Optimizer `StartThisSecurity`: если `timeFrameBuilder` / `CandleSeriesRealization` null → silent `return null` (как другие early-exit); `ArgumentNullException` TOCTOU не логировать как Error.
2. `CandleSeries` ctor: явный `ArgumentNullException`.
3. `ConnectorCandles.Subscribe`: не вызывать `StartThisSecurity` на мёртвом builder.
4. Докоммит OkxServer SoftWake wiring (Open-wait / clear subscribed / unsubscribe `trades` / demote bogus missing) из v1.6.140.

> **Память:** чисто — только null-check; без новых коллекций/таймеров/подписок. OkxServer: +1 `DateTime` + sync (с v1.6.140). **Проверка памяти (finalize): чисто.**

### Carry v1.6.141 / PNL v1.3.130 (2026-08-15) — TradeHistory archive на OI cascade / fast both-leg fill

**Инцидент 15.08 ALICE:** OI cascade 02:30:11 → limit fill обеих ног за 2с → poll 02:30:21 ещё внутри 15s `ShouldKeepPairOwnership` grace → `TryClosePair` не архивирует → `MonitorLegIntegrity` `ClearBothGone` сбрасывает state без `OnPairPositionFullyClosed`. В логе «Позиция закрыта» + «обе ноги отсутствуют», строки `CLOSED ALICE` / `carry_trades.csv` нет (funding +0.74, trading ≈ −0.04).

**Fix:**
1. `ShouldKeepPairOwnershipAfterCloseAttempt`: если journal уже без recoverable ног (обе Done) — не ждать grace, сразу archive.
2. `ClearBothGone` / hedge both-gone: `OnPairPositionFullyClosed` (TryArchiveOnClose) **до** `ClearPairOpenState`, если `ShouldArchiveOnIntegrityBothGone` (есть UniqueComment, не opening-in-progress).
3. `TryAppend` по-прежнему идемпотентен по `unique_comment`.

> **Память:** чисто — два stateless predicate; без новых коллекций/таймеров. **Проверка памяти (finalize): чисто.**

### Scanner v1.8.10 (2026-08-15) — CoinGlass fallback не затирает предыдущий CSV

**Инцидент 15.08:** CoinGlass timeout 30s → fallback BTC/ETH/SOL → `current.csv` 18 строк → PricePNL `нет монет в CSV` (diff −41). После восстановления CoinGlass shortlist вернулся.

**Fix:** если `source=fallback` и `current.csv` уже есть — не REST и не `WriteFile`; лог `CoinGlass fallback — предыдущий CSV не трогаем`. Дополнительный гейт в экспорте: baseline-only shortlist не перезаписывает существующий файл. Cold start (файла нет) — fallback CSV по-прежнему пишется.

> **Память:** чисто — три stateless predicate (`IsCoinGlassFallbackSource`, `PreviousCsvExists`, `ShouldSkipCsvExportToPreservePrevious`); без новых полей/коллекций/таймеров/CTS/event-подписок. `ContainsOnlyBaselineCoins` — эфемерный HashSet на вызов (уже был). **Проверка памяти (finalize): чисто.**

### Carry v1.6.140 / PNL v1.3.129 (2026-08-14) — OKX reconnect race (SoftWake storm + fake "doesn't exist")

**Инцидент 14.08:** SoftWake health с `forceWake:true` → ReconnectHard по всем EventsIsOn → OKX remote close → subscribe storm → массовые `channel:trade … doesn't exist` (в т.ч. BTC). Unsubscribe слал `channel:trade`, subscribe — `trades`.

**Fix:**
1. SoftWake health: `forceWake:false` + `bypassThrottle:true` (только stale books); OKX throttle 3м / soft max **8** tabs (force UI max 20).
2. `OkxServer`: wait public WS **Open** before subscribe; не помечать subscribed при fail; clear `_subscribedSecurities` on public Close; unsubscribe **`trades`**; demote bogus missing-channel → System в течение 8s после close; null-safe `arg.channel`/`instId`.

> **Память:** OkxServer +1 `DateTime` + sync object; CarryTrade без новых таймеров/коллекций. **Проверка памяти (finalize): чисто.**

### Carry v1.6.139 / PNL v1.3.128 (2026-08-12) — analytics durable TradeHistory (анти-паттерн DealController)

**Инцидент:** screener auto-trim / refresh → `Clear()`→`Delete()` стирает numbered `DealController`; UI-журнал «дырявый», COTI и др. закрытия пропадают из журнала позиций при живых `carry_trades.csv` / FundingLedger.

**Анти-паттерн:** не использовать UI/`DealController` screener-вкладки как источник истории для PnL-аналитики.

**Fix:**
1. Dual-write при close: `carry_trades.csv` **и** append-only `Engine/Log/TradeHistory/Analysis/carry_trades_durable.csv` (basis → `basis_trades_durable.csv`).
2. `ScreenerJournalArchive` дополнительно пишет Done в `Analysis/JournalSnapshots/{screener}__{security}.deal.txt`.
3. После screener `journal.Clear()` — `CancelPendingSave()` (не успеть сохранить пустой DealController до `File.Delete`).

> **Память:** file-only под `TradeHistory/Analysis`; без новых коллекций/таймеров/event-подписок. **Проверка памяти (finalize): чисто.**

### Carry v1.6.138 / PNL v1.3.127 (2026-08-12) — BitGet reconnect harden + screener journal archive

**Инцидент 09.08 (доп. к Log 15000):** (A) BitGet WS closed 20:30 UTC → Message101/102 → Disconnect → **тишина 2.7 суток** без Message8 (reconnect loop), soft `StartServer` watchdog был no-op при уже `_serverStatusNeed=Connect`. ELSA short на BitGet остался без хеджа (Bybit-нога закрыта в 20:31). (B) История Done-сделок «пропадала» в UI: screener trim `Clear()`→`Delete()` стирает `N TabNameDealController.txt`, новая вкладка получает другой номер и пустой журнал.

**Fix reconnect (#2):**
1. `AServer.PrimeThreadArea`: `Dispose`+`Connect` в `Task.Run` + **timeout 60s** — hung REST/CloseAsync больше не убивает reconnect-цикл навсегда.
2. `AServer.StartServer`: при need=Connect но факт Disconnect ≥120с — poke `LastStartServerTime` (раньше полный no-op).
3. Exchange health: track `disconnectSince` → после **5м** Disconnect эскалация **HARD Stop→Start** (не soft StartServer).
4. BitGet: `CheckSocketsActivate` не `Disconnect()` пока сокет `Connecting`/null; REST `/time` timeout 15s.

**Fix journal (#3):** `ScreenerJournalArchive` — перед `Clear()` у `IsCreatedByScreener` архивирует Done в `Engine/JournalArchive/{screener}__{security}.deal.txt`; `TryCreateTab` восстанавливает в новый журнал (+ scan orphan `*DealController.txt`).

> **Память:** +1 Dictionary `_exchangeDisconnectSinceUtc` (~4 биржи, без age-prune пока Disconnect); archive files на диске bounded по security; без новых таймеров/подписок. **Проверка памяти (finalize): чисто.**

### Framework / PNL v1.3.126 (2026-08-12) — Log file persistence unhooked from UI grid cap (лог «слепнет» после 15000 строк)

**Инцидент 09.08:** `PricePNLLog` оборвался на штатной строке в **09:04:01 UTC** без единого исключения; файлы `PricePNLLog_2026_8_10/11/12` не создавались вовсе. При этом бот **продолжал торговать** (COTI закрыт 10.08, KAITO открыт 11.08, STORJ открыт/закрыт 12.08 — подтверждено серверными логами и `DealController`). Т.е. умер не бот, а **файл-логирование** конкретно этого (болтливого) экземпляра.

**Root cause:** в `OsEngine/Logging/Log.cs` единственный runtime-путь постановки сообщения в очередь записи в файл (`_messagesToSaveInFile`) жил внутри `PaintMessage` — **после** ранней отсечки по размеру UI-таблицы:

```csharp
if (_grid != null && _grid.Rows != null && _grid.Rows.Count > 15000)
{
    return;   // выходим ДО _messagesToSaveInFile.Enqueue(...)
}
```

Как только экранный грид лога набирал >15000 строк, сообщения переставали попадать в файл. PNL-executor пишет сотни строк/час (скан funding-окна каждые ~10с + тиринг + watchdog + enforce), и за ~25.5 ч работы (процесс с 08.08 07:29) грид добрал 15000 строк ровно к 09:04 → файл-лог замолчал навсегда (грид ниже лимита не опускается). Механизм самовосстановления poll (`_heartbeatTimer`/abandon) не при чём — poll жил.

**Fix:** постановка в `_messagesToSaveInFile` вынесена в `TryPaintLog` (при разборе `_incomingMessages`), **до** `PaintMessage`; из `PaintMessage` убрана (иначе двойная запись из-за реэнтрантного `_grid.Invoke`). Теперь файл-персист не зависит от размера грида; лимит 15000 остаётся только для отрисовки UI. Guard `Type != OldSession` сохранён (не переписывать подгруженные при старте строки). Фикс общий — защищает любой болтливый бот, не только Carry PNL.

> **Память:** чисто — та же очередь `_messagesToSaveInFile`, постановка лишь перенесена; без новых коллекций/таймеров/подписок.

### Carry v1.6.137 / PNL v1.3.125 (2026-07-28) — Dead Book prune fix

`PruneArmedExitDiagnostics` оставлял только `TradingExitArmed` → в HOLD таймер `PriceUnknownSinceUtc` для **Dead Book Force Close** сбрасывался каждый poll (фича не копила 60 мин).

**Fix:** keep keys = armed **или** `HasOpenPosition`.

> **Память:** чисто — тот же `_armedExitDiagnostics`; эфемерный `HashSet` keep на prune; `Clear` в `DeleteBot`; без новых коллекций/таймеров. **Проверка памяти (finalize): чисто.**

### Carry v1.6.135 / PNL v1.3.123 (2026-07-28) — Max Hold + Dead Book force-close

Залипший HOLD (TLM 25–28.07): funding ≥0 → вечное держание. UI `Max Hold (hours)` default **24** (0=off) от `EntryTime`; `Dead Book Force Close (min)` default **60** (0=off) при пустом ask/bid в HOLD.

> **Память:** чисто — reuse `_armedExitDiagnostics.PriceUnknownSinceUtc` + prune; без новых коллекций/таймеров.

### Carry v1.6.134 / PNL v1.3.122 (2026-07-28) — Bybit OpeningFail: диагностика + блоклист agreement

Разбор логов 08:00 UTC: AMC/POET OpeningFail на Bybit long — `Code:110126. Message: You must sign the required agreement before trading this contract.` (не Volume/slip). Short BitGet открывался → откат.

- `BybitServer.CreateOrderFail`: `Order.Comment = "Code:… Message:…"`
- PricePNL: `❌ отказ биржи (…): Code:110126…` + `🚫 COIN@bybit: блоклист 24ч — …`
- `CarryTradeExchangeLegBlockLogic`: детект 110126/agreement → блоклист `exchange|coin` 24ч; `TryBuildOpenCandidate` skip `exchange-block bybit: …`
- Unit-тесты детекта/блоклиста

> **Память:** чисто — +2 Dictionary на shared (`ExchangeLegBlockedUntilUtc` / `ExchangeLegBlockReason`), ключи ограничены монетами с 110126 (~десятки), prune по expiry 24ч; `Order.Comment` эфемерен; без таймеров/event-подписок.

### Carry v1.6.130 / PNL v1.3.118 (2026-07-25) — skip live L/S в open-window / backoff

Hotspot `🔬 429 sources`: `entry-squeeze-ls|bitget|/api/v2/mix/market/account-long-short` → host backoff → open-gate `REST 429 backoff`.

- `CarryTradeLiveMetricFetchGate`: hub / backoff / (open-window ∧ CSV>0) → без live REST
- `TryFetchLs*` / `TryFetchOI*`: early-return при `IsInBackoff`
- Squeeze filter использует hub или CSV

> **Память:** чисто — stateless helper, без новых коллекций.

### Carry v1.6.129 / PNL v1.3.116 (2026-07-25) — MarketDataHub single-instance

После удаления TEST-дерева топология — один `OsEngine.exe`. Актуализация общего слоя:

- `ExchangeRestThrottle.BackgroundQuietFactor` **4.0 → 2.0** (тихое окно у funding-границы мягче: всплеска второго процесса на том же IP больше нет).
- Шапка `MarketDataHub.cs` и ops-доки: убрана модель TEST↔live / Phase-3 межпроцессный staggering; оставлено in-process разнесение сканов + single-instance guard скриптов `*-TestOsEngine.ps1`.

> **Проверка памяти (v1.6.129):** чисто. Только смена статического `double` и комментарии; новых коллекций / таймеров / event-подписок нет. Bounds без изменений: `Gates` ≤ 5 хостов, `MarketMetricsHub` cap 20000 + prune, `_throttleHits` Drain 1/60с.

### Framework (2026-07-25) — `BotTabSimple.Delete()` anti-race teardown (NRE fix)

**Инцидент:** при массовом auto-trim скринера (`🧹 Auto-trim queued (pair fully closed (ORDER))`, `tabs 1045→173`) в лог падал `System.NullReferenceException` из `BotTabSimple.Delete()` (стр. 433, `ManualPositionSupport.LogMessageEvent -=`). Не фатальна (весь метод в `try/catch` → лог `Error`), но замусоривала лог и указывала на гонку.

**Первопричина:** `Delete()` выполняется на **UI-потоке** (`TrimScreenerToActiveCoins` → `Dispatcher.BeginInvoke` → `tab.Delete()`), а poll-циклы ботов читают те же поля вкладки (`_connector`, `_journal`, `ManualPositionSupport` и т.д.) на **фоновых потоках**. Исходный check-then-act (`if (field != null) { field.X(); field = null; }`) — TOCTOU: повторный/гоночный `Delete()` или реентранси из вложенного `field.Delete()` обнуляли поле между null-check и разыменованием → NRE.

**Сделано** (`OsTrader/Panels/Tab/BotTabSimple.cs`): единый anti-race паттерн для **всех** дочерних структур в `Delete()` — читаем поле один раз в локальную ссылку, **сразу** гасим поле (параллельные читатели видят null и не трогают удаляемый объект), далее работаем только с локальной копией. Применено к `_connector`, `_journal`, `_alerts`, `_icebergMaker`, `ManualPositionSupport`, `_chartMaster`, `GridsMaster`, `_marketDepthPainter`, `PositionOpenerToStop`. Память: без новых аллокаций (локальные ссылки на стеке).

### PNL v1.3.115 (2026-07-24) — settlement gate fallback при обеих нулевых ногах (RDDT unstuck)

**Инцидент:** позиция RDDT (pos#711/712, открыта 22.07) висела бесконечно. Пара — OKX `RDDT-USDT-SWAP` + BitGet `RDDTUSDT` (токенизированная акция, funding = 0 на **обеих** биржах). `CarryTradeSettledFundingRateResolver.TryResolveRateFraction` трактует нулевую ставку как «данных нет» → каждый poll `long=False, short=False`.

Fallback из v1.3.109 требовал `(longRateOk || shortRateOk)` — хотя бы одну валидную ногу. При двух нулях условие `canFallback` было навсегда `false`, поэтому `LastProcessedSettlementUtc` не двигался, settlement не записывался, а лог спамил `🔍 RDDT: … (ждём до fallback +10м)` бесконечно. Подтверждено циклами settlement 08:00 и 16:00 UTC 24.07 (на 16:25 всё ещё «ждём»).

**Сделано** (`TryProcessFundingSettlementGate`):
- Из `canFallback` убрано требование `(longRateOk || shortRateOk)` — теперь это только `ShouldFallbackSettlementRates(now, settledUtc, 10м)`. После grace обе отсутствующие ноги обнуляются (`rate=0`), settlement записывается, gate двигается, позиция обрабатывается штатно (hold/arm).
- Текст `⚠️`-предупреждения теперь корректно указывает пропавшие ноги: `long+short (обе ноги)` / `long` / `short`.

Ожидаемый лог после перезапуска (вместо бесконечного `🔍 …`):
```
⚠️ RDDT: settled rate по long+short (обе ноги) не пришёл +10м после HH:00 UTC → fallback rate=0 (TradFi/односторонний перп); funding по доступным ногам (long=0.000000, short=0.000000)
```

> **Проверка памяти (v1.3.115):** чисто. Изменение не вводит новых коллекций / event-подписок / таймеров; `_armedExitDiagnostics` чистится `PruneArmedExitDiagnostics`, `_pendingSettlementSnapshots` очищается на flush. Фикс, наоборот, устраняет бесконечное переоткрытие gate по RDDT.

### Carry v1.6.128 / PNL v1.3.114 (2026-07-24) — multi-entry per settlement (ловим больше окон)

**Разбор 25 дней логов** (474 settlement-окна, скрипт `.cursor/log_extract/analyze_windows.py`):

| Метрика | Значение |
|---|---|
| Открытий | 178 (0.38/окно, 31% окон с открытием) |
| PNL открытых сделок | медиана 0.109%, среднее 0.190%, max 1.147% |
| Отсев `PNL ниже минимума` | **58.4%** — из них **98% реально убыточны** (медиана −0.085%) |
| Отсев `REST 429 backoff` | 10.1% (маргинально: дубли убыточных + один BitGet L/S endpoint) |
| Отсев `1 вход в settlement` | 0.8% (37 случаев за 25 дней) |

**Выводы:**
- **`Min PNL %` снижать нельзя** — 98% отсеянных порогом убыточны; даже обнуление порога добавит кандидата лишь в ~30 из 326 пустых окон, и все с PNL ≈ 0 (после проскальзывания — минус).
- **429 — косметика** по деньгам.
- **Единственный резерв окон** — правило «1 вход в settlement» при открытых позициях (37 прошедших порог кандидатов заблокированы). Упирается в **капитал** (баланс ≈ $390 на 4 биржи).

**Сделано (опт-ин, торговочувствительно):** параметр **`Max Best-PNL Entries With Open`** (Open Filters, default **1** = прежнее поведение, диапазон 1..10). Булев «слот занят» заменён счётчиком:
- `_shared.BestPnlOpenCountInSettlement` + `IsBestPnlSettlementSlotFull(last, count, settlement, maxEntries)`;
- `RegisterBestPnlOpen(settlementUtc)` — сброс счётчика на новом settlement / инкремент.

До N разных монет за settlement открываются на последующих поллингах (~9с): уже открытые монеты исключаются из `passed/ranked` ещё до relaxed-пути, поэтому каждый следующий poll берёт следующего лучшего кандидата со свежими guard'ами. Реальный потолок ограничен свободным капиталом — `ExecuteOpenPositions` → `TryGetBalanceFilterReason` безопасно скипает входы без баланса (не падают). **При default=1 поведение не меняется** — чтобы ловить больше окон, поднимите параметр (напр. 2–3) с учётом капитала.

> **Проверка памяти (v1.6.128):** чисто. Правки сессии (429-инструментирование + multi-entry) не вводят неограниченно растущих структур: `_throttleHits` ограничен ключами `tag|host|endpoint` (≤ пары сотен) и очищается каждые 60с; `Gates` ≤ 5 хостов; multi-entry — только скаляры. Рантайм-снимок RAM не снят (бот был остановлен для пересборки).

### Carry v1.6.127 / PNL v1.3.113 (2026-07-24) — инструментирование источников 429

**Зачем:** проверка окна 08:00 UTC на v1.6.126 показала, что сглаживание (A+B+C) **не снизило 429** — в окне 07:59 из 50 монет 29 отсеяно по `REST 429 backoff`. Разбор логов:

- Скан v140 идёт по расписанию **:35**, phase2 enrich завершается к **:42** — в окне 07:55–08:00 сканер **не работает** (следующий :36 след. часа), catch-up-скана нет.
- Плановый refresh каталогов (Background) в окно **не попадает**.
- **Второго процесса нет** (OsEngine один) → 429 генерирует **сам процесс**.

Значит `A/B/C` целили в скан/фон, а реальный источник — **live-REST executor'а во время оценки кандидатов в самом окне**: `ResolveShortLegLsAccountsForSqueeze` → `TryFetchLsRatioAccounts` (L/S squeeze) и `TryRefreshOiCascadeForOpenPairs` → `TryFetchOpenInterestContracts` (OI cascade exit). Entry OI-cascade читает OI **из CSV** (`oi_24h_change_long`), не live.

**Сделано — диагностический слой в `ExchangeRestThrottle`** (чинить прицельно по факту):

- `BeginSource(tag)` — AsyncLocal тег операции (протекает по await/Task.Run).
- `RecordThrottleHit` в `NotifyThrottled` агрегирует 429 по `tag|host|ExtractEndpoint(url)`.
- `DrainThrottleReport()` — топ источников одной строкой + очистка.
- Теги расставлены: `scan-p1` / `scan-p2-enrich` (сканер), `catalog` (refresh каталогов), `entry-squeeze-ls` (executor L/S), `oi-exit` (executor OI refresh).
- PNL-бот в `OnBeforeClosePairsCheck` → `ReportThrottle429Sources` раз в 60с пишет `🔬 429 sources: …`.

После следующего окна в логе будет видно точное распределение 429 по источникам → тогда точечный фикс (кэш вместо live / throttle / Background для конкретного пути). Примечание: большинство 429-монет в 08:00 UTC — TradFi (акции), которые всё равно отсеяны по `tradfi-session` (рынок США закрыт); реальные потери — несколько крипто-альтов. Чистые функции (`ExtractEndpoint`, `DrainThrottleReport`) покрыты unit-тестами. Память: +1 `ConcurrentDictionary` (очищается при Drain) + AsyncLocal `string`.

### Carry v1.6.126 / PNL v1.3.112 (2026-07-23) — сглаживание open-batch (ловим больше окон открытия)

**Проблема:** в момент settlement монеты отсеивались из окна открытия с `REST 429 backoff Ns`. Разбор: в самом пути открытия публичного REST нет (вход идёт по торговому WS-каналу) — это **отсев по host-backoff** (`ShouldBlockOpenAfterHealthOrRateLimit`). Backoff ставит 429, а 429 порождает **фоновый** REST процесса: сигнальный скан v140 + метрики L/S·OI + плановый refresh каталогов + второй процесс (TEST/live) с общим IP. Пик всех запросов сходится к границе funding → 429 → open-gate блокирует часть монет → пропущенные окна.

**Решение (A+B+C в `ExchangeRestThrottle`, единая точка `FundingRestFetcher.GetJsonDocumentAsync`):**

- **(C) Джиттер.** `ComputeJitterMs` добавляет к каждому зарезервированному слоту положительный случайный джиттер (`JitterFraction = 0.25` от min-интервала). Рассинхронизирует параллельные всплески внутри процесса и статистически разводит во времени два процесса на общем IP.
- **(A) «Тихое окно» у funding-границы.** `IsInOpenWindow` / `MinutesToNearestFundingBoundary` (сетка `FundingIntervalHours = 8` → 0/8/16 UTC, `OpenWindowPre = 7м` до / `OpenWindowPost = 3м` после). `IntervalFactor` в окне растягивает min-интервал **фона ×`BackgroundQuietFactor = 4`** и **сигнального пути ×`NormalQuietFactor = 1.5`**. Так пик у settlement разглаживается, не пробивая лимит /IP. Вне окна множитель = 1.0 (поведение как раньше).
- **(B) Приоритет через амбиентный scope.** `BeginBackgroundScope()` (AsyncLocal, протекает по await-цепочке и в `Task.Run`) помечает вложенный REST фоновым. `TradableInstrumentsCache.RefreshAsync` (крупные ответы `exchangeInfo`/`instruments-info` всех стратегий) теперь фоновый и у funding-границы уступает бюджет хоста сигнальному сканеру/executor.

**Что НЕ трогали:** funding-скан (phase1/phase2) остаётся `Normal` — он **не паузится** (только мягкий ×1.5), т.к. именно он генерирует сигналы для окна. Вариант **D (смягчение open-gate по свежему кэшу)** сознательно не реализован — защитный тормоз оставлен. Настройки вынесены в статические свойства (`OpenWindowGuardEnabled` и др.) — можно отключить без пересборки. Чистые функции покрыты unit-тестами (`MarketDataHubTests`). Память: без новых коллекций (AsyncLocal bool + статические поля-настройки).

### Carry v1.6.125 / PNL v1.3.111 (2026-07-23) — offline-leg close hardening (RDDT)

**Первопричина (23.07, разбор логов):** пара RDDT = long `RDDT-USDT-SWAP` (OKX) + short `RDDTUSDT` (**BitGet**). BitGet перестал отдавать market-data (~13:00; последняя строка server-лога 13:00:24), в `14:53` health-чек показал **bitget 7/7 stale**. RDDTUSDT (tokenized-stock перп, тонкая ликвидность, 5 переподписок за час) в `14:45` ушёл offline. Через 8 мин orphan-grace бот слал market force-close **на offline-вкладку** → OsEngine отбивал `Операция не возможна. Подключение к торговой площадке отсутствует` каждые 2 мин, а сама пара висела в `close in progress` (спам трёх диагностик — троттлится с v1.6.124).

**Что сделано (полный фикс):**
- **(B) Не отправляем ордер по offline-ноге.** В `FundingSignalPositionLifecycle.CloseTabPositions` при `!tab.IsConnected` `CloseAtMarket` больше **не вызывается** (он лишь плодил `Error`): бот переподключает вкладку и ждёт reconnect; ордер уходит, как только нога снова online. Пользователю — один `🛑 ORPHAN`-алерт для ручной проверки (переформулирован: без ложного «форс-закрытие по рынку»). Хелпер `CarryTradeOrphanForceCloseLogic.CanSubmitCloseOrder(tabConnected)`.
- **(A) Эскалация залипшей одиночной ноги.** Exchange-level watchdog поднимает биржу только при ≥50% stale-вкладок — один неликвид (RDDT) под порог не попадает и висит бесконечно. Новый `ConnectionManager.MaybeEscalateOfflineLegServerReconnect(tab, offlineSince)`: если нога с открытой позицией offline ≥**15 мин**, делает `StopServer→StartServer` биржи этой ноги (крайняя мера, throttle **15 мин/биржа**, ключ = имя сервера — bounded). Решение чистое: `CarryTradeOrphanForceCloseLogic.ShouldEscalateOfflineLegServerReconnect(...)` (unit-тесты).
- **(C) Детектор staleness не трогали** намеренно — правка порога маскировала бы реальные обрывы; проблему одиночного неликвида решает таргет-эскалация (A).

**Память:** +1 `Dictionary<string,DateTime>` в ConnectionManager (ключ = биржа, ~4-5 записей, как соседние health-словари) — без таймеров/подписок.

### Carry v1.6.124 / PNL v1.3.110 (2026-07-23) — offline-leg diag throttle

**Инцидент (23.07):** после fix settlement-gate у RDDT рынок-дата коннектор residual-ноги ушёл в offline. Пара застряла в закрытии, и три диагностики повторялись каждый poll (~10с): `🎯 … закрытие RDDT (close in progress — residual leg)` (79+ строк), `ℹ️ ERA: funding mark fallback` (585), `ℹ️ ERA: armed exit — fallback` (584), `ℹ️ RDDT: funding mark fallback` (232) — журнал забивался.

**Что сделано (только логи, поведение close/PNL не тронуто):**
- **Close-deadline** `🎯 {HH:mm} UTC — закрытие {coin} ({reason})` — троттл **1 раз / 1 мин** на пару через существующий `LogThrottlePassed` + новый словарь `_lastCloseDeadlineLog` (base-бот). Сам `TryCloseSinglePair` вызывается **каждый** poll — троттлится только строка лога.
- **Armed** `ℹ️ … funding mark fallback` и `ℹ️ … armed exit — fallback` — троттл **1 раз / 5 мин** на монету через существующий pruned-словарь `_armedExitDiagnostics` (+2 поля `LastFundingMarkFallbackLogUtc` / `LastArmedExitFallbackLogUtc`, helper `GetArmedDiag` + `ThrottlePassed`). Обе строки по-прежнему под `ShouldLogDebug`.

**Память:** +1 `Dictionary<string,DateTime>` в base-боте (чистится в reset, как соседние) + 2 `DateTime`-поля на уже существующем pruned-diag; новых таймеров/подписок нет.

### Carry v1.6.123 / PNL v1.3.109 (2026-07-23) — settlement gate throttle + fallback

**Инцидент (23.07):** открытая пара RDDT (TradFi-перп, short-нога без settled funding rate) → `TryResolveSettlementRates` каждый poll возвращал `short=False`, `LastProcessedSettlementUtc` не двигался, funding-gate залипал: **2268 строк** `🔍 RDDT: settled rate не получен` за день + позиция не арм-илась.

**Что сделано:**
- **Throttle** диагностики ожидания: `ShouldLogSettlementRateWait` пишет `🔍 … settled rate не получен` не чаще **1 раз / 5 мин** на пару (поле `CarryTradePair.LastSettlementRateWaitLogUtc`, по-прежнему под `ShouldLogDebug`).
- **Fallback** для gate: как только прошло **≥10 мин** от settlement (`CarryTradeClosePnlLogic.ShouldFallbackSettlementRates`) — принимаем доступные ноги, отсутствующие обнуляем (`rate=0`), пишем **видимое** `⚠️ … fallback rate=0 (TradFi/односторонний перп)` один раз на settlement, записываем settlement и двигаем `LastProcessedSettlementUtc` → gate перестаёт крутиться, позиция обрабатывается (hold/arm). Покрывает и случай, когда **обе** ноги нулевые (напр. RDDT — токенизированная акция с funding=0 на обеих биржах: `long=False+short=False` каждый poll); ранее требование `(longRateOk || shortRateOk)` блокировало fallback навсегда и gate висел бесконечно.
- Порог `SettlementRateFallbackGraceMinutes=10`, троттл `SettlementRateWaitLogThrottle=5м` — константы PNL-бота; `ShouldFallbackSettlementRates` покрыт unit-тестами.

**Память:** +1 `DateTime` на паре; без новых коллекций/таймеров/подписок.

### Carry v1.6.122 / PNL v1.3.108 (2026-07-22) — realized close-slippage log

**Задача:** симметрично входу собрать статистику реального проскальзывания **закрытия** для оптимизации стратегии.

**Что добавлено:** на `PositionClosingSuccesEvent` (`OnPositionClosed`) по каждой закрытой ноге carry-пары в System-лог пишется одна строка:
`📉 {coin}: close slippage реализ {x}% | long/sell (ref→fill) | толеранс UI {CloseSlippagePct}%` (для short — `short/buy`).
- **Опорный touch** фиксируется в `TryClosePair` при первом входе в закрытие (`ClosingSinceUtc == MinValue`): `CloseRefLong`=best bid (long закрывается продажей), `CloseRefShort`=best ask (short закрывается покупкой).
- **Реализованный слиппедж** = факт `Position.ClosePrice` vs опорный touch. Знак adverse: `+` = хуже (long продали ниже bid / short купили выше ask).
- **Толеранс из UI** = параметр `Close Slippage %` рядом.
- Пишется **один раз на ногу** (флаги `CloseSlippageLoggedLong/Short`, сброс в `ClearOpeningState`). Paper-режим пропускается (нет fill-цен). Логирование по ногам (а не одной строкой на пару), т.к. ноги закрываются асинхронно (chase-reprice).
- Хелпер `CarryTradeCloseSlippageLog.MeasureLeg/Format` (InvariantCulture) в `CarryTradeOpenPriority.cs`; покрыт unit-тестами.

### Carry v1.6.121 / PNL v1.3.107 (2026-07-22) — realized open-slippage log

**Задача:** собрать статистику реального проскальзывания входа для оптимизации стратегии (слиппедж — главная утечка: ~50% funding по логам 30.06–22.07).

**Что добавлено:** при подтверждении открытия обеих ног (`ConfirmStatus.Confirmed`) в System-лог пишется одна строка на пару:
`📉 {coin}: slippage реализ {total}% | long {x}% (ask→fill) | short {y}% (bid→fill) | толеранс UI {SlippagePct}%`.
- **Реализованный слиппедж** = факт `Position.EntryPrice` vs опорная цена решения (`EntryPriceLong`=ask, `EntryPriceShort`=bid). Знак adverse: `+` = хуже (long купили дороже ask / short продали дешевле bid).
- **Толеранс из UI** = параметр `Slippage %` рядом, для корреляции «настройка → факт».
- Пишется **один раз на пару** (флаг `SlippageLogged`, сбрасывается в `ClearOpeningState`). Paper-режим пропускается (нет fill-цен).
- Хелпер `CarryTradeOpenSlippageLog.Measure/Format` (InvariantCulture) в `CarryTradeOpenPriority.cs`; покрыт unit-тестами.
- **Память:** без новых коллекций — только `bool` на паре.

### Carry v1.6.120 / PNL v1.3.106 (2026-07-20) — portfolio≠journal post-open grace

**Инцидент:** сразу после `ноги подтверждены` — `⛔ HOME/ALICE: portfolio≠journal (long j=…/p=0, short ok)`: journal Open раньше, чем PositionsOnBoard long-биржи.

**Fix:** `AuditOpenPairsPortfolioJournalMatch` пропускает пару при `OpeningInProgress` и **60 с** после `EntryTime` (`ShouldSkipPortfolioJournalAuditPostOpen`). Реальные mismatch после grace по-прежнему Error (throttle 5 мин).

**Память:** без новых коллекций/полей/таймеров.

### Carry v1.6.119 / PNL v1.3.105 (2026-07-20) — Clear TradingExitArmed on close

**Инцидент:** после armed `:50` close HOME ноги сброшены (`ClearOpeningState`), watchdog «с позициями 0», но CSV remap часами писал `remap заблокирован … HOME` — `TradingExitArmed` оставался `true`, а remap смотрит `PairHasOpenLegs || TradingExitArmed`.

**Fix:** `ClearOpeningState` сбрасывает `TradingExitArmed`, `TradingExitArmedUtc`, `ArmedDeadlineDeferUntilUtc`, `ClosingSinceUtc` вместе с Pos/HasOpenPosition.

**Память:** без новых коллекций/полей/таймеров.

### Carry v1.6.118 / PNL v1.3.104 (2026-07-20) — Book depth USDT @slip on open

**Цель:** по логам подобрать оптимальный размер позиции по монетам/биржам.

**Что пишется при открытии** (`LogOpenSnapshot` / EXECUTE):
- System: `📊 COIN: book depth @slip 0.05% long=… USDT ×cover | short=… USDT ×cover | order≈… USDT`
- User/Telegram слепок: строка `📊 глубина стакана @slip …`

Глубина = сумма `price×volume` уровней стакана **в пределах slip-limit** (те же границы, что у `HasPairLiquidity`): long asks ≤ ask×(1+slip), short bids ≥ bid×(1−slip). `×cover` = depth/order notional по ноге.

**Память:** только локальный measure при open; без новых коллекций/полей на паре.

### Carry v1.6.117 / PNL v1.3.103 (2026-07-19) — Incomplete close gate (half-close residual)

**Инцидент:** armed close закрыл одну ногу; вторая отложена (reconnect); после online `PNL_trading≤0` → armed-гейт перестал звать `TryClosePair` до `:50` → сирота.

**Fix:** `CarryTradeClosePnlLogic.ShouldContinueIncompleteClose` — если `ClosingSinceUtc` задан и есть open legs, poll продолжает close **без** ожидания `PNL_trading>0` / `:50`. Лог: `close in progress — residual leg`.

**Память:** stateless helper; без новых коллекций/таймеров/полей.

### Carry v1.6.116 / PNL v1.3.102 (2026-07-19) — Ops harden (rate-limit / orphan / open-gate)

**P0:** `scripts/Start-TestOsEngine.ps1` — refuse старт, если уже запущен другой `OsEngine.exe` (другой path); same-dir → idempotent exit 0.

**P1:** orphan/offline close — ждать reconnect **8 мин** перед market; throttle force **2 мин** offline / 30с online.

**P2:** блок open 60с после Exchange Health soft/HARD/StartServer; блок при активном REST 429 backoff на ногах.

**P3:** лог `OI Cascade Entry` — throttle 30 мин / монета.

**P4:** `ExchangeRestThrottle` — default backoff 20с, escalate ×1..4, max 5 мин; `IsInBackoff` для open-gate.

**Память:** +1 Dictionary orphan first-seen (prune 6h); +1 Dictionary OI skip log; HostGate hit counters (static).

### Carry v1.6.115 / PNL v1.3.101 (2026-07-19) — OI Entry Filter UI → Open Filters

**PNL:** `Enable OI Cascade Entry Filter` перенесён с вкладки Exit на **Open Filters**. Логика и пороги без изменений. Память: без изменений.

### Carry v1.6.114 / PNL v1.3.100 (2026-07-19) — OI cascade entry filter + since-entry exit

**PNL / Core:**
- **A Entry filter** (Open Filters `Enable OI Cascade Entry Filter`, default On): skip вход, если rolling ΔOI ≤ −Drop% за Lookback на long/short (fail-open без данных).
- **B Exit since-entry:** при open пишется `EntryOiUsdtLong/Short`; cascade exit считает ΔOI от entry (не от rolling 1h до входа). Без baseline — fallback rolling.
- Порог/lookback те же: Drop % / Lookback hours.

**Память:** 2 decimal + 1 bool на `CarryTradePair` (+ CarryOver); REST/batch эфемерны; без новых коллекций/таймеров.

### Carry v1.6.113 / PNL v1.3.99 (2026-07-18) — Exchange Health Watchdog

**Core:** сторож бирж (Advanced `Exchange Health Watchdog`, default On):
- `Disconnect` → `StartServer` (throttle 2 мин);
- zombie `Connect` (≥50% warm вкладок пустой стакан/offline, ≥2 мин) → force Wake tabs биржи → через 3 мин `StopServer`→`StartServer` (hard throttle 10 мин);
- User TG alert на Start/Hard (throttle 30 мин/биржа);
- без рестарта процесса OsEngine.

**Память:** 5 Dictionary×exchangeId (+ DateTime probe); prune >24h; без таймеров/event-подписок.

### Carry v1.6.112 / PNL v1.3.98 (2026-07-18) — TradFi allow with other pairs open

**Core:** снят блок `blocked while other pairs open` (live TradFi + crypto одновременно). Остаётся `Max TradFi Open Positions`. Память: без изменений.

### Carry v1.6.111 / PNL v1.3.97 (2026-07-18) — Skip TradFi UI On/Off

**Core:** `Skip TradFi Perps` — string On/Off (вместо bool True/False); legacy True/False читаются через `TradFiSkipParamLogic`. Память: без новых коллекций.

### Carry v1.6.110 / PNL v1.3.96 (2026-07-18) — per-exchange TradFi session + Activ/book

**Core:**
- `TradFiExchangeSessionMap`: binance equity=RTH, bybit=WeekdayEt, okx/bitget=AlwaysOpen; commodity — WeekdayEt / AlwaysOpen; unknown → RTH.
- Вход = **US clock AND** обе биржи в map-сессии AND `Activ+book` (Unknown+book fail-open; Close блок).
- Не расширяет US RTH для equity — map только ужесточает.

**Память:** static Dictionary defaults (4 ключа ×2); без instance-коллекций/таймеров.

### Carry v1.6.109 / PNL v1.3.95 (2026-07-18) — TradFi harden (TRADING / TG halt / Purge preserve)

**Core:**
- Pre-order: TradFi skip если `Security.State=Close` на ноге (`ShouldBlockByLegNotTrading`; UnKnown = fail-open).
- Purge TradFi: open / OpeningInProgress / armed **сохраняются**; Purge также при переключении Skip On.
- `TradFiPairPurgeLogic` — unit-тесты.

**PNL:**
- TG User: `⚠️ TRADFI HALT` при старте halt; `🛑 TRADFI HALT FORCE-CLOSE` вместе с force close.

**Память:** без новых коллекций/таймеров (stateless helpers + существующий `SendUserLog`).

### Carry v1.6.108 / PNL v1.3.94 (2026-07-18) — UI вкладка TradFi

**Core:** все TradFi-параметры перенесены с Open Filters на вкладку **TradFi** (`Skip`, buffers, Max Open, spread, halt, Auto Update, Coins CSV). Логика без изменений.

**Память:** без изменений (только tab string у `CreateParameter`).

### Carry v1.6.107 / PNL v1.3.93 (2026-07-18) — TradFi session trading + halt force-close

**Согласовано:** equity + commodities; halt на открытой позиции → force close; Max TradFi Open=1; буферы 30/5; TradFi spread ≤1.0%.

**Core (v1.6.107):**
- `TradFiSessionClock` / `TradFiTradabilityGate`: equity US RTH 09:30–16:00 ET (+buffer after open / −buffer before close); commodities (XAU/XAG/…) — будни ET, не праздник.
- Вкладка **TradFi**: `TradFi Entry Buffer After/Before Close`, `Max TradFi Open Positions`, `TradFi Max Entry Price Spread %`, `TradFi Halt Force Close` + `(min)`.
- `Skip TradFi Perps=Off` → загрузка TradFi + session/spread/max-1 gates; блок входа если уже есть любая другая open-пара.
- Runtime `TradFiHaltSinceUtc` на паре (CarryOver).

**PNL (v1.3.93):**
- `ShouldCloseOpenPair`: empty book / offline ноги ≥ N мин → force close; `exit_kind=TradFiHalt`.

**Память:** 6 StrategyParameter; 1 DateTime на пару; без новых коллекций/таймеров.

### Carry v1.6.106 / PNL v1.3.92 (2026-07-18) — zero-settlement, coin cooldown, TradeHistory

**Разбор:** 5 сделок с `funding_settlement_count=0` — 3× OI cascade до 1-го settlement (13–14.07, до/в обход раннего gate), 2× recovery orphan (AEHR, UNH TradFi).

**Core (v1.6.106):**
- OI grace: `EntryTime` missing → fail-safe in grace (не рубить open в ту же секунду).
- Gate `FundingSettlementCount ≥ 1` для OI — без изменений (v1.6.94), подтверждён в PNL `ShouldCloseOpenPair`.
- Open Filters: `Coin Reentry Cooldown (min)` default **90**, `Max Coin Entries / 24h` default **2**; Best PNL with open остаётся **Off** + блок той же монеты.
- TradeHistory: `time_armed_utc`, `ls_accounts_short`, `is_tradfi`, `is_best_pnl_entry`, `price_spread_close_pct`; snapshot `EntryForecastPnlPct` при open; header auto-upgrade.
- `ClassifyExitKind` → `OrphanRecovery` для recovery/orphan detail.

**Память:** `_coinLastCloseUtc` + `_coinOpenTimesUtc` (prune 48h/24h); Clear в `DeleteBot`; без новых таймеров/event-подписок.

### Carry v1.6.105 / PNL v1.3.91 (2026-07-17) — Portfolio board hedge read

**Инцидент:** `portfolio≠journal` short p=0 при живом Binance `SYMBOL_SHORT` (PositionsOnBoard null после reconnect → ложный p=0).

**Core (v1.6.105):**
- `ReadPortfolioResidualVolume` — приоритет `_LONG`/`_SHORT` (Abs), игнор opposite side; filter по Security.Name.
- `TryReadPortfolioLegResidual` — fallback на `Portfolio.GetPositionOnBoard` если вкладка null/пуста.
- Audit: `ShouldSkipPortfolioJournalAudit` если доска недоступна (не слать p=0).

**Память:** эфемерные List на audit-tick; без новых коллекций/таймеров/event-подписок.

### Carry v1.6.104 / PNL v1.3.90 (2026-07-17) — Auto Update TradFi Coins

**Задача:** поле Open Filters «TradFi Coins (CSV)» устаревало — динамика Binance жила только в RAM.

**Core (v1.6.104):**
- Параметр **`Auto Update TradFi Coins`** (default On).
- При `RefreshTradFiCoinsFromBinance` (Regime On / Screener Refresh) пишет `BuildAutoUpdateCsv` = union(param + Default + Binance) в «TradFi Coins (CSV)»; ручные extras (UNH…) сохраняются.
- Off — параметр не трогается (как раньше).
- Лог: `🧾 TradFi Coins (CSV) автообновлён: N монет (было M)`.

**Память:** bool-параметр; эфемерные string/HashSet; reuse `_tradFiRefreshCts` Cancel+Dispose; без новых таймеров/event-подписок.

### Carry v1.6.103 / PNL v1.3.89 (2026-07-17) — TradFi list + tooltip edit fix

**Задачи:** (1) UNH и новые Binance TradFi пропускались блоком; (2) клик по «Текущее значение» открывал popup вместо редактирования.

**Core (v1.6.103):**
- `TradFiCoinRegistry.DefaultTradFiCoins` — live Binance `TRADIFI_PERPETUAL` на 2026-07-16 (+26) + **UNH** (OKX/Bitget).
- `StrategyParametersUi`: hover/клик popup **только колонка «Название параметра»**; «Текущее значение» редактируется; `CloseOpen` при клике на value.

**Память:** const CSV + эфемерный HashSet merge; popup без новых коллекций/таймеров (reuse CloseOpen на dispose).

### Carry v1.6.102 / PNL v1.3.88 (2026-07-16) — BotTabScreener NRE on TryCreateTab

**Инцидент:** PricePNL `NullReferenceException` в `BotTabScreener.TryCreateTab` (Find → `tab.Connector.SecurityName`) при provision/`TryReLoadTabs` — после `Delete()` Connector уже null.

**Платформа (BotTabScreener):**
- null-safe Find / TabName; early-return в `UpdateTabSettings`/`TabIsAlive`.
- Purge вкладок с `Connector==null` всегда (в т.ч. safe mode).
- Skip null `SecuritiesNames[i]`.

**Память:** без новых коллекций/таймеров/event-подписок.

### Carry v1.6.101 / PNL v1.3.87 (2026-07-16) — RU UI parameter hints

**Задача:** краткие пояснения к параметрам в окне настроек.

**Платформа + Core (v1.6.101):**
- `ParamGuiSettings.SetParameterTooltip` / `ParameterTooltips` (платформа Smart Money v1.5.9).
- Параметры: hover → ToolTip; клик по строке → `ParameterTooltipPopup`.
- `CarryTradeParameterUiHints` — русские тексты для Settings / Open Filters / Telegram / PNL Exit.

**Память:** Dictionary tooltips bounded числом параметров; popup Dispose; без таймеров/event-подписок.

### Carry v1.6.100 / PNL v1.3.86 (2026-07-16) — Exchange direction slots 1L+1S

**Задача:** на Bybit накопилось 5 Long — нужен жёсткий слот: на бирже только 1 Long + 1 Short.

**Executor Core (v1.6.100):**
- Open Filters: **`Exchange Direction Slots (1L+1S)`** (default On).
- `CarryTradeExchangeDirectionSlotLogic` — занятость по `LongExIdx`/`ShortExIdx` из open + OpeningInProgress.
- Skip: `ex-slots: long busy ex=N` / `short busy ex=N`; лог `⛔ … открытие пропущено`.
- Batch: жадный `ApplyDirectionSlots` / `FilterPairsByDirectionSlots`.

**Память (аудит v1.6.100):**
- один bool-параметр; эфемерные `HashSet<int>` на tick; без новых коллекций/таймеров.

### Carry v1.6.99 / PNL v1.3.85 (2026-07-16) — Wake Tabs all exchanges

**Задача:** кнопка Wake OKX только для OKX — нужна для всех бирж после WS reconnect.

**Executor Core (v1.6.99):**
- Coin Connect: **Wake Tabs** → `WakeStaleWarmTabs(null, forceWake: true)`.

**Память (аудит v1.6.99):**
- без новых полей/коллекций/таймеров (reuse v1.6.98).

### Carry v1.6.98 / PNL v1.3.84 (2026-07-16) — Wake stale warm tabs

**Задача:** Connect зелёный, но warm-вкладки без стакана после WS reconnect (EventsIsOn без re-subscribe).

**Executor Core (v1.6.98):**
- `ForceReconnectTab` → `Connector.ReconnectHard()` (не только EventsIsOn).
- Poll `WakeStaleWarmTabs` (пустой book / !IsConnected, throttle 2 мин, max 25).
- Coin Connect: кнопка **Wake Tabs** (`forceWake`, все биржи).
- `CarryTradeStaleTabWakeLogic` — unit-тесты.

**Память (аудит v1.6.98):**
- `_lastStaleTabWakeUtc` (DateTime); без новых коллекций/таймеров.

### Carry v1.6.97 / PNL v1.3.83 (2026-07-16) — armed :50 fundLoss=0 + book fallback

**Задача:** `fundLoss=0` на :50 давал бесконечный defer; пустой стакан short/long (Bybit) — нет PNL_trading.

**Executor Core (v1.6.97):**
- `ShouldDeferArmedDeadlineForFunding` только при `fundLoss > 0` и `closeLoss > fundLoss`.
- `TryResolveExitPrices` / `TryResolveFundingMarkPrices`: mid → entry fallback.
- Лог close: `fundLoss=0, limit-close`.

**Executor PNL (v1.3.83):**
- `EnsureArmedPairMarketData` перед trade/funding estimate; ForceReconnect при пустом book (60s).

**Память (аудит v1.6.97):**
- `ArmedExitDiagnostics.LastBookReconnectUtc`; без новых коллекций/таймеров.

### Carry v1.6.133 / PNL v1.3.121 (2026-07-28) — safeMode trim (orphan-delete)

**Задача:** при open legs резать screener и память без потери контроля ног / путаницы символов.

**Executor Core (v1.6.133 / 1.6.132):**
- `TryRunPeriodicSafeModeTrim` на poll: tabs&gt;500 + open/unowned + throttle 30 мин.
- safeMode: pin open legs → SecuritiesNames remove/dedup → tabs dedup → **`RemoveOrphanScreenerTabsSafeMode`** (drop только вкладки без open legs и без security в актуальном списке).
- **Без** `TryReLoadTabs` в safeMode (платформа иначе чистит Connector=null и может сорвать open-ногу).
- Preflight: comment-coin ↔ connector; mismatch/`?` → abort. Postflight binding drift → Error + re-wire.
- Full auto-trim — только когда нет open/unowned.

**Память (аудит v1.6.133):** чисто.
- эфемерный `HashSet` keepKeys + leg snapshots на вызов; reuse `_lastAutoTrimUtc` / `_autoTrimPending`;
- orphan `Delete()` уменьшает `Tabs[]` (основной драйвер RAM при Select All);
- без новых instance Dictionary / таймеров / event-подписок;
- full trim после закрытия ног по-прежнему чистит остаток.

### Carry v1.6.96 / PNL v1.3.82 (2026-07-15) — auto-trim after all legs closed

**Задача:** после закрытия всех open carry-ног автоматически Trim Screener (без ручной кнопки), в full mode (не safe).

**Executor Core (v1.6.96):**
- `RequestAutoTrimScreener` + pending flag; `TryRunPendingAutoTrim` на каждом poll.
- Триггер: `OnPairPositionFullyClosed`, integrity both-gone, hedge clear, opening-fail clear.
- `ShouldAutoTrimWhenNoOpenLegs` / `ShouldRunPendingAutoTrim` — ждём пустой inventory (в т.ч. Closing) + throttle 2 мин.
- Лог: `🧹 Auto-trim queued (…)`.

**Executor PNL (v1.3.82):**
- `OnPairPositionFullyClosed` → `base` (очередь auto-trim) после TradeHistory/ledger.

**Память (аудит v1.6.96):**
- `_autoTrimPending` (bool), `_autoTrimReason` (string), `_lastAutoTrimUtc` (DateTime); без новых коллекций/таймеров.

### Carry v1.6.95 / PNL v1.3.81 (2026-07-15) — Armed :50 close vs next funding

**Задача:** на :50 не закрывать вслепую — сравнить убыток close с убытком следующего funding.

**Executor Core (v1.6.95):**
- `ShouldDeferArmedDeadlineForFunding(closeLoss, fundLoss)`; `ArmedDeadlineDeferUntilUtc`; PNL_trading>0 до дедлайна.
- Нет оценки close/funding → close (fail-safe).

**Executor PNL (v1.3.81):**
- `TryEstimateUpcomingFundingNet` (live rates); log `↪️ … defer` / limit-close path.

**Память (аудит v1.6.95):**
- Одно runtime DateTime на пару; без новых коллекций/таймеров.

### Carry v1.6.94 / PNL v1.3.80 (2026-07-15) — OI after settlement + TradeHistory

**Задача:** не резать OI-exit до 1-го funding; починить `exit_kind=Unknown` и `hold_minutes=0`.

**Executor Core (v1.6.94):**
- `ShouldDeferOiExitUntilFirstSettlement` / `ShouldApplyOiCascadeExit`.
- `CarryTradeTradeHistoryArchiveLogic`: `OiCascade` classify; `ResolveCloseTimeUtc` (fallback UtcNow/ClosingSince при bogus journal close).

**Executor PNL (v1.3.80):**
- Наследует core; OI gate в `ShouldCloseOpenPair`.

**Память (аудит v1.6.94):**
- Без новых коллекций/таймеров; pure static helpers.

### Carry v1.6.93 / PNL v1.3.79 (2026-07-15) — limit close + chase (A1)

**Задача:** закрытие штатных/rollback/hedge/orphan — только limit с перестановкой за ценой; market — emergency.

**Executor Core (v1.6.93):**
- `Close Slippage %` (отдельно от entry), `Close Reprice Interval (sec)` (default 3), `Close Chase Timeout (sec)` (default 90 → market fallback).
- `SubmitCloseOrder`: `CloseAtLimit` (safe cancel+replace) / reprice по best bid/ask; force offline ≥3 мин и flatten без journal — market.
- `CarryTradeLimitCloseLogic` + unit-тесты.

**Executor PNL (v1.3.79):**
- Наследует core v1.6.93.

**Память (аудит v1.6.93):**
- Два throttle-dictionary (`_lastCloseRepriceUtc`, `_limitCloseSinceUtc`) с prune 10 мин; без static/таймеров/event-подписок.

### Carry v1.6.92 / PNL v1.3.78 (2026-07-15) — poll abandon self-heal

**Инцидент:** 15.07 — poll hung ~5 ч на CSV/`ReloadSecurities` под `Monitor(_pollSync)`: self-heal только пересоздавал timer, слот оставался занят → вечный `⏭️ poll tick пропущен`.

**Executor Core (v1.6.92):**
- Interlocked `_pollRunning` + `_pollGeneration` вместо `Monitor.TryEnter`.
- Stuck ≥3 мин: `AbandonStuckPollSlot` (bump gen, force running=0) + restart timer + touch `_lastPollWorkUtc`.
- Hard-timeout ~2 мин между checkpoint в `RunPollTickWork`; stale worker не `Release` нового слота.
- Generation читается после acquire (нет orphan running=1).

**Executor PNL (v1.3.78):**
- Наследует core v1.6.92.

**Память (аудит v1.6.92):**
- Без новых коллекций/таймеров; два `int` вместо `object _pollSync`.

### Carry v1.6.91 / PNL v1.3.77 (2026-07-15) — Best PNL 1/settlement + extreme volume

**Инцидент:** 15.07 03:55 — Best PNL with open пустил **два** входа (1000XEC затем SKL) в одном settlement: `LastBestPnlBatchOpenSettlementUtc` не ставилась при live OpeningInProgress. Лог 1000XEC open: journal 3210 vs 166 без rollback в grace.

**Executor Core (v1.6.91):**
- `LastBestPnlBatchOpenSettlementUtc` — **сразу после** `ExecuteOpenPositions` (live+paper).
- `openPairs` для Best PNL / coin-limit включает `OpeningInProgress`.
- Extreme volume mismatch (≥2×, `IsExtremeOpenVolumeMismatch`) — **без grace** → `VolumeMismatch` rollback.

**Executor PNL (v1.3.77):**
- Наследует core v1.6.91.

**Память (аудит v1.6.91):**
- Без новых коллекций/таймеров; pure helpers + reuse shared DateTime slot.

### Carry v1.6.90 / PNL v1.3.76 (2026-07-14) — residual sweep foreign-comment guard

**Инцидент:** SKL 11.07 — повторный open поверх живой пары → timeout rollback residual sweep `FlattenMarketExposure` по portfolio 7287 срезал stacked объём чужого comment → flip ног (Bybit SHORT / Binance LONG); journal потерял одну ногу.

**Executor Core (v1.6.90):**
- Residual sweep: если на монете другой open UniqueComment (TradePairs или journal legs) — **не** `FlattenMarketExposure`; close только `journal` volume (`protectForeignPortfolioResidual`).
- Алерты `⛔ … residual sweep пропущен … portfolio≠journal` / poll `AuditOpenPairsPortfolioJournalMatch` (5 мин throttle).

**Executor PNL (v1.3.76):**
- Наследует core v1.6.90.

**Память (аудит v1.6.90):**
- Без новых static-коллекций/таймеров/event-подписок; instance throttle `_lastPortfolioJournalMismatchLog` + prune 6h вместе с `_lastLegNotReadyLog`; эфемерные `List` в `TryResolveForeignOpenComment`.

### Carry v1.6.89 / PNL v1.3.75 (2026-07-14) — Legacy Debug Logs

**Задача:** снизить ЦП от диагностического шума при `Enable Debug Logs = True` (ошибки ещё расследуют).

**Executor Core (v1.6.89):**
- Параметр **`Enable Legacy Debug Logs`** (default Off), **независимо** от Debug.
- Legacy: WARM START/READY (+ не вызывать track при Off), Funding pinned / time-unchanged pin, `📐 PNL CHECK`, CSV-diff disconnect, journal/provision debug.
- Debug: funding wait, reentry block detail, L/S live≠CSV, очередь/priority `🔍`, PNL exit probes.
- `CarryTradeDebugLogGate` — unit-testable.

**Executor PNL (v1.3.75):**
- `📉 OI Δ1h` → Legacy; exit `🌊` / `🔍` PNL_funding/trading — без изменений гейта (Debug).

**Память (аудит v1.6.89):**
- Один `StrategyParameterBool`; без static/таймеров/event-подписок.

### Carry v1.6.88 / PNL v1.3.74 (2026-07-14) — OI cascade anti-orphan

**Инцидент:** PricePNL — `EXECUTE 1000XEC` → через 1с OI cascade → закрыт только short Binance #552; long Bybit #551 остался сиротой (`Recovery … long #551`).

**Executor Core (v1.6.88):**
- `CarryTradeOiCascadeExitLogic.IsWithinPostOpenGrace` — 120s после `EntryTime` + `OpeningInProgress` → не cascade.
- `TryClosePair` — не `ClearPairOpenState`, пока residual Open/Opening/Closing или expect-both &lt;15s (late-opening race).
- `CarryTradeRecoveryCloseLogic.ShouldForceCloseSingleLeg` — `IsRecoveryOnly` с одной ногой → форс-close на poll.

**Executor PNL (v1.3.74):**
- `ShouldCloseOpenPair`: recovery single-leg → close; OI cascade только вне grace.

**Память (аудит v1.6.88):**
- Stateless helpers; без новых полей/static-коллекций/таймеров/event-подписок.

### Carry v1.6.87 / PNL v1.3.73 (2026-07-13) — warm-state thread safety

**Инцидент:** PricePNL — `⚠️ Ошибка poll tick: Operations that change non-concurrent collections…` в `AllowWarmTab` (`_tabWarmReasons.ContainsKey`) при Connect batch (44) + journal-pin после рестарта v1.6.86.

**Executor Core (v1.6.87):**
- `lock(_bot.Sync)` на `_tabWarmReasons`, `_warmLegDiagnostics`, `_coinTradeReadyLogged` — `AllowWarmTab`, `GetAllowedSignalTabs` (Clear), `OnWarmTabConnectionChanged`, `TrackWarmReadyTransitions`, `PruneWarmDiagnostics`.
- Логи `🔥 WARM START` / `✅ WARM READY` — вне lock (без I/O под mutex).

**Executor PNL (v1.3.73):**
- Наследует core v1.6.87.

**Память (аудит v1.6.87):**
- Без новых полей/static-коллекций/таймеров/event-подписок.
- `_tabWarmReasons` — `Clear()` каждый `GetAllowedSignalTabs` (bounded per tick).
- `_warmLegDiagnostics` / `_coinTradeReadyLogged` — существующий `PruneWarmDiagnostics` (active legs; clear при debug off).

### Carry v1.6.86 / PNL v1.3.72 (2026-07-13) — Best PNL: book-walk fallback

**Задача:** если топ по PNL не проходит стакан (`liq=bad`) — не повторять в этом funding-окне, открыть runner-up.

**Executor Core (v1.6.86):**
- `SelectBestPnlWithBookLiquidityWalk` — только `Priority Mode = Best PNL`; walk по PNL; `liq=bad` → `bookRejectedCoins` до конца settlement-окна.
- Relaxed **Best PNL with open** — тот же walk (не только `ranked[0]`).
- Причина в diagnostics: `стакан: недостаточная ликвидность (Best PNL fallback)`.

**Executor PNL (v1.3.72):**
- Наследует core v1.6.86.

**Память (аудит v1.6.86):**
- `_bookRejectedBySettlementUtc` — bounded по числу settlement; prune >6h; эфемерные списки в walk; без static/event-подписок.

### Carry v1.6.85 / PNL v1.3.71 (2026-07-13) — StringLogThrottle: fix poll tick Remove(null)

**Инцидент:** PricePNL — `⚠️ Ошибка poll tick: Value cannot be null. (Parameter 'key')` в `PruneFundingPinLogKeys` после burst `💰 Funding pinned` (27× за ночь 13.07).

**Executor Core (v1.6.85):**
- `StringLogThrottle` — потокобезопасный throttle/prune string-key словарей под `lock(_bot.Sync)`; null/пустые ключи отбрасываются (без `Dictionary.Remove(null)`).
- `PruneFundingPinLogKeys` / `PruneConnectLogKeys` / `FundingCaches` trim — через `StringLogThrottle`.
- Pin keys — `TryGetTabCacheKey` (нормализованный coin, согласован с prune).

**Executor PNL (v1.3.71):**
- Наследует core v1.6.85 (poll tick не падает на memory cleanup).

**Память (аудит v1.6.85):**
- Prune удаляет stale keys; эфемерный `HashSet` activeKeys на вызов; без новых static-коллекций/таймеров/event-подписок.

### Carry v1.6.84 / PNL v1.3.70 (2026-07-12) — Best PNL with open: блок re-entry

**Инцидент:** VANRY — повторный EXECUTE при open legs 2907 → portfolio 6023 (2907+3116), rollback ClosingFail.

**Executor Core (v1.6.84):**
- `CoinAlreadyHasOpenLegs` — relaxed Best PNL with open: другая монета OK, **та же монета с open legs — блок**.
- `BlocksNewEntry` через `PairHasOpenLegs` (PosLong/PosShort), не только `HasOpenPosition`.
- Лог: `⛔ Best PNL with open: {coin} — повторный вход заблокирован`.

**Executor PNL (v1.3.70):**
- Наследует core v1.6.84 (re-entry guard; close-логика без изменений).

**Память (аудит v1.6.84):**
- `CoinAlreadyHasOpenLegs` — stateless scan `alreadyOpenPairs`; без static-коллекций/таймеров/event-подписок; эфемерные списки в batch-open path.

### Carry v1.6.83 / PNL v1.3.69 (2026-07-11) — post-fill exposure confirm

**Executor Core (v1.6.83):**
- **Post-fill exposure confirm:** `OpenedLegExposureMatch` — contract count + **notional USDT** (допуск 2% / min $0.50) + **journal vs portfolio board** (ловит stale journal, инцидент ANKR 5122 vs 3356).
- **Grace 15s:** откладывает откат при **любом** `long≠short` (не только partial &lt; expected).
- **Confirm только poll:** убран мгновенный `TryConfirmRegisteredOpen` сразу после `ExecuteOpenPositions` — ждём `MonitorOpeningInProgress`.
- Unit-тесты: `AnkrLikeNotionalMismatch`, `JournalPortfolioMismatch`, grace/after-grace rollback.

**Executor PNL (v1.3.69):**
- Наследует core v1.6.83 (exposure confirm; close-логика без изменений).

**Память (аудит v1.6.83):**
- `OpenedLegNotionalMatch` / `JournalVolumeMatchesPortfolio` — stateless static; const-допуски.
- Portfolio probe — чтение `PositionsOnBoard` на confirm-tick, без кэша.
- Без новых полей на `CarryTradePair`, static-коллекций, таймеров, event-подписок.

### Carry v1.6.82 / PNL v1.3.68 / Scanner v1.8.7 / FundingSignals v1.3.1 (2026-07-11)

**Executor Core (v1.6.82):**
- **liquidity_score tie-breaker:** CSV `liquidity_score` → `CarryTradePair.LiquidityScore`; при равном PNL/spread/score очередь открытия предпочитает более ликвидную пару.
- `SortByPnl` / `SortByPriority` / дедупликация по монете (`IsBetterPairForCoin`).
- Debug-лог очереди: `liq=0.1234`. Вход по **стакану** (`HasBookLiquidity`) не заменяется.

**Executor PNL (v1.3.68):**
- Наследует core v1.6.82 (tie-breaker без изменений close-логики).

**Scanner (v1.8.7) / FundingSignalsService (v1.3.1):**
- **liquidity_score формула USDT/USDT:** `(OI × markPrice) / volume24h` (ранее OI/volume24h — несогласованные единицы).
- Unit-тесты `CalculateLiquidityScore`, `EnrichLiquidity`.

**Память (аудит v1.6.82 / v1.8.7):**
- `LiquidityScore` — один `decimal` на `CarryTradePair` (из CSV, не SaveStr).
- Сортировка кандидатов — эфемерные `List` на poll-tick; без static-коллекций/таймеров/event-подписок.
- `CalculateLiquidityScore` / `EnrichLiquidity` — stateless; клоны строк эфемерны на вызов.

### Carry v1.6.81 / PNL v1.3.67 / Scanner v1.8.6 / Smart Money v1.1.0–1.4.2 (2026-07-11)

**Executor Core (v1.6.81):**
- **Short Leg Squeeze Filter:** L/S short-ноги — **live REST** перед входом (после `EnsureFundingOrientation`); REST fail → CSV fallback; L/S=0 → fail-open.
- `TryFetchLsRatioAccounts` — только L/S accounts (4 биржи), без OI/volume.
- Debug: `📊 … L/S short live=… (CSV=…) @ exchange` при `Enable Debug Logs`.

**Executor PNL (v1.3.67):**
- **OI cascade exit** (default on): в HOLD и ARMED — принудительное закрытие, если OI long **или** short упал >15% за 1h.
- Live REST OI + `oi_snapshots.csv` (общий store со сканером); sample interval 5 мин (параметр).
- Параметры на вкладке **Exit**: Enable OI Cascade Exit, Drop %, Lookback (hours), Sample Interval (min).
- Лог: `🌊 … OI cascade exit`.

**Scanner (v1.8.6):**
- REST enrich: OI, volume24h, `liquidity_score`, L/S accounts + top (4 биржи).
- CSV: `oi_24h_change`, `ls_ratio_accounts`, `ls_ratio_top` (+ `*_long` для long-ноги).
- `OiSnapshotStore` batch-сессия: один read/write OI CSV на цикл скана (не на символ); dedup 10 мин; prune 2 дня.

**Smart Money Divergence (v1.1.0 / v1.4.2, отдельная схема):**
- Scanner → `smart_money_signals.csv`; Executor — single-leg long/short.
- v1.4.2: Telegram (Smart Money) — уровни оповещений + 3 доп. получателя (`SmartMoneyTelegramNotifier`).
- v1.4.1: отдельный TG-бот, `[PAPER] CLOSED`.
- v1.4.0: CoinGlass universe, trailing stop, funding flip exit, Bybit/OKX/Bitget L/S normalization.
- v1.3.0+: Signals UI, TradeHistory, PNL Report (`README_SmartMoneyDivergence.md`).

**Память (аудит v1.6.81 / v1.3.67):**
- Live L/S fetch — stateless; `using JsonDocument`; без static-коллекций/таймеров.
- OI cascade — `OiSnapshotBatchSession` на close-poll tick (`using` + commit в Dispose); throttle `LastOiCascadeSampleUtc` на `CarryTradePair` (runtime, не SaveStr); OI-поля pair сбрасываются каждый sample.
- SmartMoney — один `_pollTimer`, `SmartMoneyTelegramNotifier` Dispose в `DeleteBot`, `DisposeUi`; без static-коллекций.

### Carry v1.6.80 / Scanner v1.8.6 / Smart Money v1.0.0 (2026-07-11)

**Scanner (v1.8.6):**
- REST enrich: OI, volume24h, `liquidity_score`, L/S accounts + top (4 биржи).
- CSV: `oi_24h_change`, `ls_ratio_accounts`, `ls_ratio_top` (+ `*_long` для long-ноги).
- `OiSnapshotStore` batch-сессия: один read/write OI CSV на цикл скана (не на символ); dedup 10 мин; prune 2 дня.

**Executor Core (v1.6.80):**
- **Short Leg Squeeze Filter** (default on): блок carry, если `ls_accounts_short < 0.8` и `funding_short > 0.1%` (OsEngine-единицы). L/S — **live REST** short-ноги перед входом (после `EnsureFundingOrientation`); при ошибке REST — CSV fallback; L/S=0 → fail-open.
- `CarryTradeLegMetricsLogic` + swap метрик при `EnsureFundingOrientation`.
- Лог: `⛔ … фильтр Short Leg Squeeze`.

**Smart Money Divergence (v1.0.0, отдельная схема):**
- `SmartMoneyDivergenceScannerBot` → `smart_money_signals.csv`
- `SmartMoneyDivergenceExecutorBot` — single-leg long/short по composite score
- Логика: `SmartMoneyDivergenceLogic` (top vs accounts divergence + funding/OI score)

**Память:** SmartMoney bots — один `_pollTimer`, dispose в `DeleteBot`; OI batch — эфемерный `List` на сессию; `ExchangeMarketMetricsFetcher` stateless + `using JsonDocument`; fail-open при L/S=0.

### Executor PnL v1.3.13 (2026-07-05) — `FundingSignalCarryTradePNLBot` (production)

- **Удалён мёртвый код:** time-exit (`Exit After Hour`, `ShouldCloseExit`), `FundingSignalCarryTradeFullBot`, `CarryTradeFullClosePnlLogic`.
- **Ядро сохранено:** `FundingSignalCarryTradeBot` — concrete `[Bot]`, PNL наследует; `ShouldCloseOpenPair` в ядре — no-op (false), логика закрытия только в PNL.
- UI Version: `1.3.13 (CarryTradeCore 1.6.28)`.

### Executor PnL v1.3.12 (2026-07-05) — `FundingSignalCarryTradePNLBot` (production)

- **Лог CarryTradeCore:** core-слой в логах переименован из `FundingSignalCarryTradeBot` в **`CarryTradeCore`** (`FundingSignalBotVersion.LogName`) — устраняет впечатление «запустились два бота» при инициализации PNL-наследника. Класс/`[Bot]`/`GetNameStrategyType` без изменений.
- **Память:** const string, без новых коллекций/таймеров.
- UI Version: `1.3.12 (CarryTradeCore 1.6.27)`.

### Executor PnL v1.3.11 (2026-07-05) — `FundingSignalCarryTradePNLBot` (production)

- **Volume pre-check обеих ног:** `CarryTradeVolumeValidator` вызывается для long и short в `TryBuildOpenCandidate` и `ExecuteOpenPositions`. Ранее проверялась только short — при «Максимальный объём: 0» на long (LAB OKX) открывалась только short-нога.
- **Память:** без новых коллекций/таймеров (`LegAcceptsVolumeOnTab` — stack-only).
- UI Version: `1.3.11 (core 1.6.26)`.

### Executor PnL v1.3.10 (2026-07-05) — `FundingSignalCarryTradePNLBot` (production)

- **Leg Integrity fix:** poll-path не hedge-ит выжившую ногу при штатном закрытии пары (`CarryTradeClose`, `CarryTradeRollback`) или пока `ClosingSinceUtc` активен. `ShouldSuppressSurvivorHedge` по journal (Done/Closing с `CarryTrade*`).
- **Память:** `BuildLegJournalSnapshot` — stack-only, без новых коллекций/таймеров; `_lastLegHedgeAttempt` pruned в `PruneThrottleMaps`.
- UI Version: `1.3.10 (core 1.6.25)`.

### Executor PnL v1.3.9 (2026-07-04) — `FundingSignalCarryTradePNLBot` (production)

- **Документация disconnect vs hedge:** при потере связи одной ноги/биржи бот переподключает вкладку и держит `open-leg` pinned; hedge (`CarryTradeLegHedge`) — только при фактическом исчезновении позиции из journal (ликвидация/внешнее закрытие). При штатном close offline-ноги — форс через ≥3 мин (`ORPHAN`).
- **Память:** `_lastLegHedgeAttempt` pruned в `PruneThrottleMaps` (retention 10 мин, вызов из OrphanSweep).
- UI Version: `1.3.9 (core 1.6.24)`.

### Executor PnL v1.3.8 (2026-07-04) — `FundingSignalCarryTradePNLBot` (production)

- **Leg Integrity Monitor:** постоянный контроль carry-пар. При ликвидации или внешнем закрытии одной ноги — немедленный hedge-close второй (`CarryTradeLegHedge`).
- **Event-path:** `PositionClosingSuccesEvent` (если `SignalTypeClose` не начинается с `CarryTrade`).
- **Poll-path:** `MonitorLegIntegrity()` каждые 5 с в poll-цикле.
- UI Version: `1.3.8 (core 1.6.23)`.

### Executor PnL v1.3.7 (2026-07-04) — `FundingSignalCarryTradePNLBot` (production)

- **Position Recovery on Startup:** после рестарта OsEngine бот сканирует journal (`PositionsAll`), группирует carry-ноги по `SignalTypeOpen`/`UniqueComment` и восстанавливает `CarryTradePair` (PosLong/PosShort, EntryTime, TargetFundingUtc). OrphanSweep больше не закрывает живые позиции.
- **Poll-порядок:** `ProcessSignalFile` → recovery → `SweepOrphans`.
- UI Version: `1.3.7 (core 1.6.22)`.

### Executor PnL v1.3.6 (2026-07-04) — `FundingSignalCarryTradePNLBot` (production)

- **Telegram reliability fix:** устранена потеря User-уведомлений в основной Telegram из-за HTTP 429 (rate limit).
- **ServerTelegram.SendMessageAsync:** retry до 3 раз с `Retry-After` + throttle 1.1 с/сообщение (ранее 429 поглощалась `catch` без retry).
- **ServerTelegram.PollAndHandleUpdatesAsync:** при `ProcessingCommand=False` polling `getUpdates` отключён (экономия ~30 API-запросов/мин).
- **SecondaryTelegramNotifier.SendNow:** аналогичный retry + throttle для доп. Telegram-канала.
- UI Version: `1.3.6 (core 1.6.21)`.

### Executor PnL v1.3.5 (2026-07-04) — `FundingSignalCarryTradePNLBot` (production)

- **Критический фикс:** CSV hot-reload больше не уничтожает состояние открытых позиций (ранее OrphanSweep закрывал прибыльные HOLD/ARMED позиции через 60 с после прихода нового CSV).
- **CarryOverPositionState:** для Unchanged-пар переносятся `HasOpenPosition`, `PosLong/PosShort`, `UniqueComment`, `EntryTime`, `TargetFundingUtc`, `TradingExitArmed` со старого объекта на новый.
- **Blocked remap:** если пара с открытой позицией меняет биржу ног (Remapped) — remap блокируется, старая пара с позицией остаётся в TradePairs. Remap произойдёт автоматически после закрытия.
- **Guard в `ApplyCsvPairDiff`:** `DisconnectPairLegsIfUnused` пропускает Removed/Remapped пары с `PairHasOpenLegs` или `TradingExitArmed`.
- UI Version: `1.3.5 (core 1.6.20)`.

### Executor PnL v1.3.4 (2026-07-04) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.19:** Paper Positions UI — отдельная вкладка для отображения виртуальных carry-позиций (coin, entry, volume, duration, target funding).
- UI Version: `1.3.4 (core 1.6.19)`.

### Executor PnL v1.3.3 (2026-07-04) — `FundingSignalCarryTradePNLBot`

- **Наследует core v1.6.18:** CSV reload при открытых позициях + гибридный прогрев (ready-boost, per-screener cap, staged connect).
- UI Version: `1.3.3 (core 1.6.18)`.

### Executor PnL v1.3.2 (2026-07-02) — `FundingSignalCarryTradePNLBot`

- **Наследует core v1.6.17:** post-CSV diff-only connect (`SignalCsvPairDiffLogic`, `ApplyCsvPairDiff`) — warm overlap после :35 не переподключается. Лог: `diff +A −R =K ↺M`, `CSV diff-connect`.
- UI Version: `1.3.2 (core 1.6.17)`. Профилирование сценариев B/C — при запущенном **PricePNL** (`PricePNLLog_*`).

### Executor PnL v1.3.1 (2026-07-01) — `FundingSignalCarryTradePNLBot`

- **Armed-close:** `TryResolveExitPrices` — при `askShort=0` fallback на `bidShort` (фикс TAIKO: armed без выхода из-за пустого ask шорта).
- **🚨 ARMED STUCK:** после 5 мин в armed без известного `PNL_trading` — диагностический лог (троттл 5 мин).
- **Память:** `PruneArmedExitDiagnostics` на каждом poll close-check; `_armedExitDiagnostics.Clear()` в `DeleteBot`.

### Executor PnL v1.3.0 (2026-07-01) — `FundingSignalCarryTradePNLBot`

- **Post-settlement Telegram-отчёт** после каждого funding settlement (формат как open-snapshot).
- **Settled rate:** `CarryTradeSettledFundingRateResolver` — `tab.Funding` PreviousValue/CurrentValue, fallback кэш пары.
- **PNL по стакану:** `CarryTradeSettlementSnapshotBuilder` — вход из `EntryPrice`, выход bid/ask; funding по settled rate.
- **Только PNL-бот;** `LastSettlementReportUtc` — не дублировать отчёт.
- **Память:** новых событий/таймеров/коллекций не вводит; `LastSettlementReportUtc` — runtime-only на `CarryTradePair` (не в `SaveStr`), очистка через базовый `DeleteBot()`.

### Executor PnL v1.2.0 (2026-07-01) — `FundingSignalCarryTradePNLBot`

- **`PNL Exit Max Minutes` → `PNL Exit Before Minute Of Hour`** (default 50): armed-выход до **:50 UTC-часа**, не таймер от armed.
- **Цель дедлайна:** не мешать новому входу (~:55), не переносить позицию в следующий funding-час, не платить убыточный фандинг повторно.
- **Armed после :50** — немедленное закрытие на том же poll.
- **Support:** `IsArmedExitDeadlineReached`, `WasArmedAfterExitDeadline`; обновлён `ShouldCloseWhenArmed`.
- **Память:** новых событий/таймеров/коллекций не вводит; `TradingExitArmed*` — runtime-only на `CarryTradePair` (не в `SaveStr`), очистка через базовый `DeleteBot()`.

### Executor PnL v1.1.0 (2026-07-01) — `FundingSignalCarryTradePNLBot`

- **Двухфазный выход вместо v1.0 «PNL_trading>0 от EntryTime».**
  - **HOLD:** после каждого funding settlement — расчёт `PNL_funding`; при ≥ 0 позиция держится (несколько settlement'ов).
  - **ARMED:** при `PNL_funding < 0` — закрытие при `PNL_trading > 0` или по `PNL Exit Max Minutes` **с момента armed** (не от входа).
- **Комиссии в `PNL_funding`:** Ask лонг + Bid шорт (как FullBot).
- **Формулы:** `ПолученныйФандинг = Ask·qty·rate·(−1) + Bid·qty·rate·(−1)`; `PNL_trading` — bid лонг / ask шорт.
- **Support:** `CarryTradePair.TradingExitArmed`, `TradingExitArmedUtc`, `LastProcessedSettlementUtc`; `CarryTradeClosePnlLogic.CalculateFundingPnl`, `ShouldCloseWhenArmed`, `IsSettlementReadyForFundingGate`.
- **Тесты:** +8 unit-тестов для funding gate / armed-режима.

### Executor PnL v1.0.0 (2026-06-30) — `FundingSignalCarryTradePNLBot`

- **Новый бот: клон executor'а с выходом по реализованному торговому PnL** вместо выхода по времени. Реализован наследованием от `FundingSignalCarryTradeBot` — переопределён только `ShouldCloseOpenPair`; вход/подключения/UI/Telegram наследуются без дублирования кода.
- **Логика выхода:** в окне `PNL Exit Max Minutes` (default 50) позиция закрывается при `PNL_trading > 0`; по истечении окна — безусловно. При закрытии по PnL до funding settlement пара помечается `FundingOpenWindowMissed` (без переоткрытия в том же окне).
- **Формула:** `PNL_trading = (ВыходЛонг−ВходЛонг)·qty + (ВходШорт−ВыходШорт)·qty − Комиссии4Сделки`; выход лонга = bid, выход шорта = ask; qty из `CarryTradePair.OpenVolume`.
- **Чистая логика** `CarryTradeClosePnlLogic` (CalculateTradePnl / CalculateRoundTripCommissions / ShouldClose) покрыта unit-тестами.

### Executor v1.6.32 (2026-07-05) — `FundingSignalCarryTradeBot` / CarryTradeCore

- **Telegram UI как у сканера:** вкладки **«Telegram (осн.)»** и **«Telegram (доп.)»** с до 3 дополнительных получателей (chat id + уровень `Off` / `User` / `User+Error` / `User+System+Error`).
- **Fanout:** `TelegramFanoutNotifier` рассылает копии из `SendBotLog` / `SendUserLog` на доп. chat id основного токена OsEngine и доп. бота.
- **Память:** фиксированные списки параметров (3 слота × 2 вкладки); `Dispose` fanout в `DeleteBot`; общий класс с сканером, без новых таймеров в executor.

### Executor PnL v1.3.16 (2026-07-05) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.32:** Telegram fanout UI. Post-settlement отчёты и сделки дублируются на доп. получателей по фильтру уровня.
- UI Version: `1.3.16 (core 1.6.32)`.

### Executor v1.6.31 (2026-07-05) — `FundingSignalCarryTradeBot` / CarryTradeCore

- **Dead-code cleanup:** удалены `FundingSignalCarryTradeFullBot` (не был в production), `CarryTradeFullClosePnlLogic`, `FundingSignalFullBotVersion`. Формула `CalculateRoundTripCommissions` перенесена в `CarryTradeClosePnlLogic` (используется PNL-executor).
- **Fallback time-exit сохранён в ядре:** параметр `Exit After Hour (min)`, `ShouldCloseOpenPair` → `FundingTimingLogic.ShouldCloseExit`. Production (`FundingSignalCarryTradePNLBot`) переопределяет закрытие — поведение PNL не меняется.
- **Память:** без новых коллекций, таймеров, event-подписок; восстановлен только существующий `StrategyParameterInt`; удаление FullBot-логики уменьшает кодовую базу.

### Executor PnL v1.3.15 (2026-07-05) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.31:** dead-code cleanup + сохранён fallback time-exit в ядре. Логика двухфазного PNL-выхода без изменений.
- UI Version: `1.3.15 (core 1.6.31)`.

### ManagerBot v1.0.9 (2026-08-29) — watchdog без вреда торговле

- Defer РЕ-СТАРТ при live Open/Opening/Closing и ±10 мин hourly funding UTC.
- Перед Memory-kill: LOH CompactOnce + `GC.Collect`, повторный WS; отмена если уже ниже порога.
- Defaults: **2800 MB × 20 мин**, min uptime **45**.
- **Память:** `_lastWatchdogDeferLogUtc`; Count журналов эфемерен на probe; тот же Timer. Утечек нет.

### ManagerBot v1.0.7 (2026-07-12) — отчёт БОТЫ: пустые поля

- **Heartbeat / сканер:** возраст по raw-строке лога (timestamp до `ExtractMessage`) — исправлено «нет данных» при живом watchdog.
- **Версии:** PNL/core init — поиск по всему дневному логу; SmScanner/SmExecutor + compiled fallback.
- **`ManagerBotLogMatch`:** raw line + message + age; эфемерен на команду.
- **Память:** `File.ReadLines` без накопления; без static-коллекций/таймеров/event-подписок; 28 unit-тестов ManagerBot.

### ManagerBot v1.0.6 (2026-07-11) — testable core split

- **`ManagerBotSupportCore.cs`:** router, status, script executor, report formatter, `ManagerBotsReportCollectorCore.BuildSnapshot` — unit-тесты без OsTrader.
- **`ManagerBotSupport.cs`:** OsTrader-адаптер (`ServerMaster` + `BotPanel` → `ManagerBotInstanceDescriptor`).
- **`OsEngine.Tests`:** собирается и проходит 27 тестов ManagerBot.
- **Память:** эфемерный `List` дескрипторов на `Collect()`; без static-коллекций/таймеров/event-подписок.

### ManagerBot v1.0.5 (2026-07-11) — платформа / Telegram

- **Кнопка 🤖 БОТЫ** в reply-клавиатуре (отдельная строка) и на вкладке UI «Управление».
- **Краткий отчёт carry-trade:** regime и версии экземпляров (Scanner/PNL/Manager), свежесть сканера и CSV, heartbeat PNL, открытые пары, ledger, последний `PNL_funding=`, HEDGE/ORPHAN за 2 ч.
- **Сбор:** `ServerMaster.GetAllBotsFromBotStation` + tail логов `Engine/Log/{instance}Log_*.txt` (on-demand, без фонового polling).
- **Память:** без новых таймеров/event-подписок; static compiled Regex; эфемерный snapshot на команду; `DeleteBot`/`Dispose` без изменений.

### Executor v1.6.78 (2026-07-11) — TabEventThrottle thread-safety (core)

- **`TabEventThrottle`:** `ShouldProcess` / `PruneInactiveKeys` под `lock(_sync)`; null-safe prune (без `Remove(null)`).
- **Инцидент:** poll tick `PruneInactiveKeys` vs candle/funding events — concurrent Dictionary + null key.
- **Память:** без новых коллекций/таймеров/event-подписок; reuse существующего `_sync`.

### Executor PnL v1.3.91 (2026-07-17) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.105** (portfolio board hedge read / skip stale audit).
- UI Version: `1.3.91 (core 1.6.105)`.

### Executor v1.6.105 (2026-07-17) — Portfolio board hedge read (core)

- `_LONG`/`_SHORT` Abs; Portfolio fallback; skip audit если доска недоступна.
- UI Version: `1.3.91 (core 1.6.105)`.

### Executor PnL v1.3.90 (2026-07-17) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.104** (Auto Update TradFi Coins).
- UI Version: `1.3.90 (core 1.6.104)`.

### Executor v1.6.104 (2026-07-17) — Auto Update TradFi Coins (core)

- Вкладка TradFi `Auto Update TradFi Coins`; пишет CSV при Binance refresh.
- UI Version: `1.3.90 (core 1.6.104)`.

### Executor PnL v1.3.89 (2026-07-17) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.103** (TradFi list + tooltip edit fix).
- UI Version: `1.3.89 (core 1.6.103)`.

### Executor v1.6.103 (2026-07-17) — TradFi default + ParameterTooltip edit (core/platform)

- DefaultTradFiCoins refresh; popup только по названию параметра.
- UI Version: `1.3.89 (core 1.6.103)`.

### Executor PnL v1.3.88 (2026-07-16) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.102** (BotTabScreener NRE / zombie Connector purge).
- UI Version: `1.3.88 (core 1.6.102)`.

### Executor v1.6.102 (2026-07-16) — BotTabScreener TryCreateTab NRE (platform)

- null-safe Find; purge `Connector==null` zombies.
- UI Version: `1.3.88 (core 1.6.102)`.

### Executor PnL v1.3.87 (2026-07-16) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.101** (RU UI parameter hints).
- UI Version: `1.3.87 (core 1.6.101)`.

### Executor v1.6.101 (2026-07-16) — RU UI parameter hints (core)

- Hover ToolTip + клик по **названию** параметра → `ParameterTooltipPopup` (v1.6.103: не по значению).
- UI Version: `1.3.87 (core 1.6.101)`.

### Executor PnL v1.3.86 (2026-07-16) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.100** (Exchange Direction Slots 1L+1S).
- UI Version: `1.3.86 (core 1.6.100)`.

### Executor v1.6.100 (2026-07-16) — Exchange direction slots 1L+1S (core)

- Open Filters `Exchange Direction Slots (1L+1S)`; skip при занятых слотах.
- UI Version: `1.3.86 (core 1.6.100)`.

### Executor PnL v1.3.85 (2026-07-16) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.99** (Wake Tabs все биржи).
- UI Version: `1.3.85 (core 1.6.99)`.

### Executor v1.6.99 (2026-07-16) — Wake Tabs all exchanges (core)

- UI **Wake Tabs** без exchange filter (`forceWake`).
- UI Version: `1.3.85 (core 1.6.99)`.

### Executor PnL v1.3.84 (2026-07-16) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.98** (Wake Tabs / stale warm ReconnectHard).
- UI Version: `1.3.84 (core 1.6.98)`.

### Executor v1.6.98 (2026-07-16) — Wake stale warm tabs (core)

- `ForceReconnectTab` → ReconnectHard; poll + UI **Wake Tabs** (все биржи).
- UI Version: `1.3.84 (core 1.6.98)`.

### Executor PnL v1.3.83 (2026-07-16) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.97** (fundLoss=0 no defer + book fallback).
- `EnsureArmedPairMarketData` / ForceReconnect при пустом стакане.
- UI Version: `1.3.83 (core 1.6.97)`.

### Executor v1.6.97 (2026-07-16) — armed fundLoss=0 + exit price fallback (core)

- Defer только при fundLoss&gt;0; mid/entry fallback для exit и funding mark.
- UI Version: `1.3.83 (core 1.6.97)`.

### Executor PnL v1.3.82 (2026-07-15) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.96** (auto-trim after all legs closed).
- UI Version: `1.3.82 (core 1.6.96)`.

### Executor v1.6.96 (2026-07-15) — auto-trim screener after legs cleared (core)

- `RequestAutoTrimScreener` / poll `TryRunPendingAutoTrim`; full trim когда нет open/unowned.
- UI Version: `1.3.82 (core 1.6.96)`.

### Executor PnL v1.3.81 (2026-07-15) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.95** (Armed :50 close vs next funding defer).
- UI Version: `1.3.81 (core 1.6.95)`.

### Executor PnL v1.3.80 (2026-07-15) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.94** (OI after first settlement + TradeHistory OiCascade/hold fix).
- UI Version: `1.3.80 (core 1.6.94)`.

### Executor PnL v1.3.79 (2026-07-15) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.93** (limit close + chase A1).
- UI Version: `1.3.79 (core 1.6.93)`.

### Executor PnL v1.3.78 (2026-07-15) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.92** (poll abandon self-heal).
- UI Version: `1.3.78 (core 1.6.92)`.

### Executor PnL v1.3.77 (2026-07-15) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.91** (Best PNL 1/settlement on submit + extreme volume rollback).
- UI Version: `1.3.77 (core 1.6.91)`.

### Executor PnL v1.3.76 (2026-07-14) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.90** (residual sweep foreign-comment guard + portfolio≠journal alert).
- UI Version: `1.3.76 (core 1.6.90)`.

### Executor v1.6.95 (2026-07-15) — Armed :50 close vs funding (core)

- Deadline: closeLoss vs fundLoss → defer или limit-close; PNL_trading>0 first.
- UI Version: `1.3.81 (core 1.6.95)`.

### Executor v1.6.94 (2026-07-15) — OI after settlement + TradeHistory fix (core)

- OI cascade не до 1-го settlement; exit_kind=OiCascade; ResolveCloseTimeUtc для hold_minutes.
- UI Version: `1.3.80 (core 1.6.94)`.

### Executor v1.6.93 (2026-07-15) — limit close + chase A1 (core)

- CloseAtLimit + reprice; market только force/chase-timeout/flatten.
- UI Version: `1.3.79 (core 1.6.93)`.

### Executor v1.6.92 (2026-07-15) — poll abandon self-heal (core)

- Interlocked poll slot + generation abandon / hard-timeout; нет бесконечного hang на `Monitor`.
- UI Version: `1.3.78 (core 1.6.92)`.

### Executor v1.6.91 (2026-07-15) — Best PNL settlement slot + extreme volume (core)

- Settlement-слот Best PNL with open при submit; OpeningInProgress в openPairs; ≥2× volume → rollback без grace.
- UI Version: `1.3.77 (core 1.6.91)`.

### Executor v1.6.90 (2026-07-14) — residual sweep foreign-comment guard (core)

- Residual sweep не трогает portfolio при чужом open comment; journal-only close; poll alert `portfolio≠journal`.
- UI Version: `1.3.76 (core 1.6.90)`.

### Executor v1.6.89 (2026-07-14) — Legacy Debug Logs (core)

- `Enable Legacy Debug Logs` независим; WARM/pin/PNL CHECK/CSV-diff → Legacy.
- UI Version: `1.3.75 (core 1.6.89)`.

### Executor v1.6.88 (2026-07-14) — OI cascade anti-orphan (core)

- Post-open grace + TryClosePair residual ownership + recovery single-leg force close.
- UI Version: `1.3.74 (core 1.6.88)`.

### Executor v1.6.87 (2026-07-13) — warm-state thread safety (core)

- `FundingSignalConnectionManager`: lock на warm dicts; фикс race poll tick vs `EnforceSelectiveConnection`.
- UI Version: `1.3.73 (core 1.6.87)`.

### Executor v1.6.86 (2026-07-13) — Best PNL book-walk (core)

- `SelectBestPnlWithBookLiquidityWalk`; `_bookRejectedBySettlementUtc` + prune 6h.
- Тесты: `SelectBestPnlWithBookLiquidityWalk_*`.

### Executor PnL v1.3.71 (2026-07-13) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.85** (StringLogThrottle: fix poll tick `Remove(null)` в `PruneFundingPinLogKeys`).
- UI Version: `1.3.71 (core 1.6.85)`.

### Executor v1.6.85 (2026-07-13) — StringLogThrottle (core)

- `StringLogThrottle` — lock + null-safe prune для `_lastFundingPinLog`, `_lastConnectLog`, `FundingCaches`.
- Pin keys через `TryGetTabCacheKey`; тесты `StringLogThrottle_*`.

### Executor PnL v1.3.70 (2026-07-12) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.84** (Best PNL with open: блок re-entry на coin с open legs).
- UI Version: `1.3.70 (core 1.6.84)`.

### Executor v1.6.84 (2026-07-12) — Best PNL with open re-entry guard (core)

- `CarryTradeOpenSelection.CoinAlreadyHasOpenLegs`; `BlocksNewEntry` → `PairHasOpenLegs`.
- Тесты: `CanOpenPairWithCoinLimits_Relaxed_BlocksSameCoinWithOpenLegs`, `BlocksNewEntry_WhenPosNumbersSetWithoutHasOpenPositionFlag`.

### Executor PnL v1.3.69 (2026-07-11) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.83** (post-fill exposure confirm: notional + journal≠portfolio; ANKR-like mismatch → rollback).
- UI Version: `1.3.69 (core 1.6.83)`.

### Executor v1.6.83 (2026-07-11) — post-fill exposure confirm (core)

- `OpenedLegExposureMatch`, grace при `long≠short`, confirm только через poll.
- Тесты в `FundingSignalCarryTradeSupportTests.cs`.

### Executor PnL v1.3.68 (2026-07-11) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.82** (liquidity_score tie-breaker очереди открытия).
- UI Version: `1.3.68 (core 1.6.82)`.

### Executor v1.6.82 (2026-07-11) — liquidity_score tie-breaker (core)

- CSV `liquidity_score` → `CarryTradePair.LiquidityScore`; `ApplyCsvRecord`.
- `SortByPnl` / `SortByPriority` / `IsBetterPairForCoin` — при равном PNL/spread/score выше `liquidity_score`.
- Debug-лог: `liq=` в очереди открытия и batch settlement.
- **Память:** один `decimal` на pair; эфемерные списки кандидатов; без static-коллекций/таймеров/event-подписок.

### Scanner v1.8.8 / FundingSignals v1.3.2 (2026-07-19)

- **Hang watchdog heartbeat:** `_scanFetchStartedUtc` сбрасывается на входе в `FetchingFundingRest` и каждые N символов REST (`OnProgress`); abort показывает фазу + `done/total (%)`.
- **Parallel REST:** `FetchAllExchangesParallelAsync` (4 биржи) вместо последовательного обхода.
- **Two-phase scan:** phase1 funding-only → CSV сразу для executor; phase2 OI/L/S enrich только shortlist → CSV update.
- **Emergency funding-only:** после hang abort, если обычный catch-up уже поздно (`< openAt+warm`), но до funding ≥1 мин — повторный funding-only по сохранённым монетам (без CoinGlass/OI).
- **Scan Hang Timeout** default **35** (было 20).
- **Память:** `_emergencyFundingOnlyCoins` Clear в Cancel/DeleteBot (bounded); progress int; `OnProgress`/`FundingRestProgress` эфемерны; `_scanCts` Dispose; SemaphoreSlim using; без новых таймеров/static-коллекций. Утечек не найдено.

### Scanner v1.8.7 / FundingSignals v1.3.1 (2026-07-11)

- **liquidity_score:** `(OI × markPrice) / volume24h` (USDT/USDT); unit-тесты.
- **Память:** stateless `CalculateLiquidityScore`; `EnrichLiquidity` — эфемерные клоны строк.

### Executor PnL v1.3.67 (2026-07-11) — `FundingSignalCarryTradePNLBot` (production)

- **OI cascade exit:** в HOLD и ARMED — закрытие, если OI long или short упал >15% за 1h (live REST + `oi_snapshots.csv`).
- Параметры Exit: Enable OI Cascade Exit, Drop %, Lookback (hours), Sample Interval (min).
- **Наследует core v1.6.81** (live L/S squeeze + OI fetch infra).
- UI Version: `1.3.67 (core 1.6.81)`.

### Executor v1.6.81 (2026-07-11) — live L/S squeeze (core)

- **`TryFetchLsRatioAccounts`:** REST re-fetch L/S accounts short-ноги перед squeeze gate; CSV fallback; fail-open при L/S=0.
- **Память:** stateless fetch; `using JsonDocument`; без static-коллекций/таймеров/event-подписок.

### Executor PnL v1.3.66 (2026-07-11) — `FundingSignalCarryTradePNLBot` (production)

- **Settlement summary:** 🟢/🔴 emoji на «Текущий settlement (модель)» по Net funding.
- **UI cleanup:** `Exit After Hour (min)` скрыт для PNL; scanner — удалены мёртвые `Suffixes to Strip` / `Enable Debug Logs`.
- **`Invoke-Phase4Check.ps1`:** HEDGE/ORPHAN — только critical emoji-строки.
- **Наследует core v1.6.78.**
- UI Version: `1.3.66 (core 1.6.78)`.

### Executor v1.6.77 (2026-07-10) — partial-fill opening rollback (core)

- **`CarryTradeOpeningConfirmLogic`:** grace **15s** + defer при active open-order перед volume-mismatch rollback.
- **`CarryTradeOpeningRollbackLogic`:** close `max(journal, portfolio)`; сигналы `CarryTradeVolumeMismatchRollback` / `CarryTradeOpeningTimeout` / `CarryTradeOpeningResidualSweep`; post-rollback verify/sweep; `ClearOpeningState` только при journal closed + portfolio residual 0.
- **Инцидент:** SLX OKX +40 после partial-fill mismatch rollback (close по `OpenVolume` journal, не portfolio).
- **Память:** `OpenRollbackAttemptedUtc` — runtime `DateTime` на pair (не `SaveStr`); stateless helpers; эфемерные `List` на poll-tick; без static-коллекций/таймеров/event-подписок.

### Executor PnL v1.3.65 (2026-07-10) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.77:** `ExecuteOpeningRollback`, `TryCompleteOpeningRollbackCleanup`, `VerifyAndSweepOpeningRollback` в executor.
- UI Version: `1.3.65 (core 1.6.77)`.

### Executor v1.6.76 (2026-07-10) — Best PNL with open position (core)

- **`Allow Best PNL With Open Position`:** параметр Open Filters; relaxed `CanOpenPairWithCoinLimits` vs portfolio; `LastBestPnlBatchOpenSettlementUtc`.
- **Память:** одно поле `DateTime` на shared state; эфемерные списки на poll-tick; без таймеров/event-подписок.

### Executor PnL v1.3.64 (2026-07-10) — `FundingSignalCarryTradePNLBot` (production)

- **Relaxed batch pipeline:** `TryExecuteRelaxedBestPnlBatchOpen` — 1 победитель/settlement при открытых позициях; лог `🔓 Best PNL with open`.
- **Наследует core v1.6.76.**
- UI Version: `1.3.64 (core 1.6.76)`.

### Executor v1.6.75 (2026-07-10) — settlement TargetFunding resync (support)

- **`CarryTradeClosePnlLogic`:** `ResolveNextTargetFundingAfterHold` (pair → tab/cache → hourly fallback); `ShouldResyncStuckTargetFundingUtc` + `ResolveStuckTargetFundingUtc` (grace 5 мин).
- **Инцидент:** hold при `:00:08` до обновления `NextFundingTime` оставлял `TargetFundingUtc` = прошедший settlement → gate молчал (GWEI hourly).
- **Память:** stateless static; без новых полей класса/коллекций/таймеров/event-подписок.

### Executor PnL v1.3.63 (2026-07-10) — `FundingSignalCarryTradePNLBot` (production)

- **`TryProcessFundingSettlementGate`:** `RefreshPairFundingTimes` + tab `NextFundingTime` после hold; всегда `след. funding HH:mm` в логе.
- **`TryResyncStuckTargetFundingIfNeeded`:** до gate-check; debug-лог `♻️ resync TargetFunding`.
- **Наследует core v1.6.75.**
- UI Version: `1.3.63 (core 1.6.75)`.

### Executor v1.6.74 (2026-07-09) — batch funding-window open (core)

- **`TryOpenFundingWindowBatch`:** полный список пар одного `targetFunding` → spread/Min PNL/liquidity → `SelectPairsToOpen` (все Priority Mode).
- **`GroupByTargetFunding`:** PNL сравнивается только внутри settlement-часа.
- **Connect:** `EnsureFundingWindowLegsConnected` для всех пар группы до сравнения.
- **Лог:** `⭐ Settlement HH:mm UTC — batch N/M прошли фильтры; выбрано …`.
- **Память:** эфемерные списки на poll-tick; без новых полей класса/таймеров/event-подписок; `GroupByTargetFunding` stateless.

### Executor PnL v1.3.62 (2026-07-09) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.74** (batch open в funding-окне).
- UI Version: `1.3.62 (core 1.6.74)`.

### Executor v1.6.73 (2026-07-09) — settlement summary (core)

- **`CarryTradeSettlementSummaryBuilder`:** агрегация post-settlement по всем позициям; `FormatSettlementSummaryMessage` — без детализации по монетам/ногам.
- **`OnAfterClosePairsCheck`:** хук в poll-tick после проверки закрытия пар.
- **Память:** batch `_pendingSettlementSnapshots` очищается каждый poll; без новых таймеров/event-подписок.

### Executor PnL v1.3.61 (2026-07-09) — `FundingSignalCarryTradePNLBot` (production)

- **Сводный Telegram post-settlement:** один отчёт на settlement (long/short/net, накопленный funding, нереализ. PNL/ROI); per-coin leg-report убран.
- **Наследует core v1.6.73.**
- UI Version: `1.3.61 (core 1.6.73)`.

### Executor v1.6.72 (2026-07-09) — Phase 4L check script (packaging)

- **Скрипт:** `Invoke-Phase4Check.ps1` — `heartbeat_alive` свежесть **<5 мин** (`-HeartbeatMaxMinutes`); settlement `PNL_funding=` через `Find-LogMatch`; парсинг времени лога без ведущих нулей.
- **Core/бот:** логика без изменений (наследует v1.6.71).
- **Память:** скрипт read-only; у бота без новых коллекций/таймеров.

### Executor PnL v1.3.60 (2026-07-09) — `FundingSignalCarryTradePNLBot` (production)

- **PNL Report Hold:** удержание ≥60 мин — формат `7h 44m` (таблица, KPI, группировки); &lt;60 мин — `43m`.
- **Память:** `FormatHoldDuration` — чистая функция; без новых таймеров/коллекций.
- UI Version: `1.3.60 (core 1.6.72)`.

### Executor PnL v1.3.59 (2026-07-09) — `FundingSignalCarryTradePNLBot` (production)

- **Биржи в отчётах:** Exchange Id (`BINANCE`), не TabName (`PricePNLtab0`); TradeHistory + legacy CSV при чтении.
- UI Version: `1.3.59 (core 1.6.72)`.

### Executor PnL v1.3.58 (2026-07-09) — `FundingSignalCarryTradePNLBot` (production)

- **PNL Report UI:** вкладка **PNL Report** → окно с фильтрами (дата закрытия по умолчанию, PNL, монета), KPI, таблицами, 9 диаграммами, выводами/рекомендациями, экспорт CSV.
- **TradeHistory:** при закрытии пары — `Engine/Log/TradeHistory/carry_trades.csv`; funding ledger → `LedgerArchive/`, активный ledger удаляется.
- **Память:** `DisposeUi` при `DeleteBot` (закрытие окна отчёта, отписка событий); отчёт on-demand без фоновых таймеров; без неограниченных RAM-коллекций.
- UI Version: `1.3.58 (core 1.6.72)`.

### Executor PnL v1.3.57 (2026-07-09) — `FundingSignalCarryTradePNLBot` (production)

- **PNL Report (первая версия):** см. v1.3.58 (финальный packaging + memory audit).
- UI Version: `1.3.57 (core 1.6.72)`.

### Executor PnL v1.3.56 (2026-07-09) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.72:** packaging Phase 4 check script heartbeat/settlement.
- UI Version: `1.3.56 (core 1.6.72)`.

### Executor v1.6.71 (2026-07-08) — Phase 4L check script (packaging)

- **Скрипт:** `Invoke-Phase4Check.ps1` — tail 3000, CSV/diff/connect за 1 ч, `Find-LogMatch` для init, warm/HEDGE/ORPHAN за 2 ч, soft-pass при неизменном CSV fingerprint.
- **Core/бот:** логика без изменений (наследует v1.6.70 funding ledger).
- **Память:** скрипт read-only; эфемерные массивы на вызов; у бота без новых коллекций/таймеров/event-подписок.

### Executor PnL v1.3.55 (2026-07-08) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.71:** packaging Phase 4L check script.
- UI Version: `1.3.55 (core 1.6.71)`.

### Executor v1.6.70 (2026-07-08) — funding ledger + накопленный settlement в Telegram

- **Учёт funding cash-flow** для открытых позиций (модель, та же формула что settlement snapshot): текущий settlement + накопленный с момента открытия (net и по ногам).
- **CSV ledger:** `Engine/Log/FundingLedger/{UniqueComment}.csv` — переживает рестарт OsEngine; restore при старте; delete при полном закрытии пары.
- **Telegram post-settlement:** сводный отчёт без детализации по монетам (`FormatSettlementSummaryMessage`).
- **Память:** ledger на диске; runtime-поля на `CarryTradePair`; static lock на append; без новых таймеров/event-подписок.

### Executor PnL v1.3.54 (2026-07-08) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.70:** funding ledger + accumulated settlement в User-отчёте.
- UI Version: `1.3.54 (core 1.6.70)`.

### Executor v1.6.69 (2026-07-08) — connect: server.Securities catalog-ready guard

- **Симптом:** при старте OsEngine спам `❌ Монета BARD не найдена на Screener … (bybit). Инструмент отсутствует в server.Securities` + ложное session-exclusion до перезапуска (регрессия v1.6.61: tab-count эвристика заменена без guard готовности каталога).
- **Фикс A:** `CarryTradeCoinProvisionLogic.IsExchangeSecuritiesCatalogReady` — пока `server.Securities` пустой / BTC не в каталоге / count &lt; порога (50 default, 150 major) — монета уходит в `pending-retry` без Error и без exclusion.
- **Фикс B:** подтверждённое отсутствие — `LogMessageType.System` (не Error/Telegram).
- **Фикс C:** лог «не найдена» только при первом `AddSessionCoinExclusion` (dedup по `SessionCoinExclusions`).
- **Память:** только static-константы порогов; без новых коллекций, таймеров, event-подписок; меньше ложных exclusion → меньше бесполезных retry.

### Executor PnL v1.3.53 (2026-07-08) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.69:** server.Securities catalog-ready guard + connect log dedup.
- UI Version: `1.3.53 (core 1.6.69)`.

### Executor v1.6.68 (2026-07-08) — memory audit (release packaging)

- **Аудит v1.6.67:** `_fundingPinBatchLines` / `_connectBatchLines` — `Clear()` на каждый poll/connect batch (не накапливаются); `CarryTradePairCoinGuard` — stateless; batch-флаги bool; без новых таймеров/event-подписок.
- **Фикс:** `PruneConnectLogKeys` в `TrimTabThrottleCaches` — `_lastConnectLog` чистится по активным coin@screener (как `_lastFundingPinLog`), без роста при смене warm-списка.
- **Память:** один проход prune рядом с `PruneFundingPinLogKeys`; эфемерный `HashSet` activeKeys на вызов trim.

### Executor PnL v1.3.52 (2026-07-08) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.68:** packaging release (memory audit + connect-log prune).
- UI Version: `1.3.52 (core 1.6.68)`.

### Executor v1.6.67 (2026-07-08) — SecurityName guards + Binance-first warm + log throttle

- **Poll-path null key (хвост):** `CarryTradePairCoinGuard` — guard `SecurityName` в `TryOpenPairsInFundingWindow`, `TryBuildOpenCandidate`, `RefreshPairFundingTimes`, `TryGetFundingDiagnostics`, `GetTab`, connect/seed funding caches.
- **Binance-first warm:** `CarryTradeExchangeWarmPriority` — медленные биржи (binance → bitget → okx → bybit) подключаются первыми в `EnsureFundingWindowLegsConnected`, `EnforceSelectiveConnection`, `RetryPendingConnects`, CSV connect.
- **Лог-спам funding/connect:** `💰 (pinned)` — throttle 5 мин/ключ + batch-сводка при ≥2 legs за poll; `✅ Connect` — throttle 5 мин + batch при staged/CSV connect.
- **Тесты:** `PairCoinGuard_*`, `ExchangeWarmPriority_*`.
- **Память:** `_lastConnectLog` + эфемерные batch-списки на poll/connect; без новых таймеров/event-подписок.

### Executor PnL v1.3.51 (2026-07-08) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.67:** SecurityName guards, Binance-first warm, funding/connect log throttle.
- UI Version: `1.3.51 (core 1.6.67)`.

### Executor v1.6.66 (2026-07-08) — poll freeze fix + settlement-first

- **Симптом (08.07):** poll завис на `EnsureFundingWindowLegsConnected` / входе LAB в 02:58 UTC; settlement 03:00 не обработан; watchdog молчал 4+ ч; UI Not Responding.
- **Причина stuck self-heal:** `_lastPollWorkUtc` обновлялся при skip overlap — `MaybeRecoverStuckPoll` не срабатывал, пока зависший поток держал `_pollSync`.
- **Фикс poll:** метка живости только после **завершённого** `RunPollTickWork` (`CarryTradePollTickPolicy.ShouldTouchPollWorkUtc(..., pollWorkCompleted)`); в лог ошибки poll — stack trace.
- **Фикс funding-цикла:** `TryClosePairsPastExitDeadline` **до** `TryOpenPairsInFundingWindow` — settlement/armed не блокируются долгим входом.
- **Фикс null key:** `CoinNameNormalizer.TryGetTabCacheKey`, guard в `RebuildTabCaches` / `UpdateFundingFromOsEngine` / trim caches (`Value cannot be null. (Parameter 'key')` каждые ~5 мин).
- **Тесты:** `PollTickPolicy_TouchesWorkUtc_OnlyWhenPollCompleted`, `TabCacheKey_SkipsNullOrEmptySecurityName`.
- **Память:** без новых коллекций, таймеров и event-подписок; только условия и порядок вызовов.

### Executor PnL v1.3.50 (2026-07-08) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.66:** poll stuck self-heal, settlement-first, null cache key guard.
- UI Version: `1.3.50 (core 1.6.66)`.

### Executor v1.6.65 (2026-07-07) — post-settlement: нереализованный PNL в Telegram

- **Подписи в post-settlement отчёте:** при открытой позиции после settlement — **«Нереализованный PNL (позиция открыта)»** и **«Нереализованный ROI»** вместо «Итоговый PNL»; по ногам — **«PNL нереализ. (mark-to-market)»** вместо «открытие/закрытие».
- **Расчёт без изменений:** price PNL = mark-to-market по стакану; funding — по settled rate; short hedge-only как раньше.
- **Тесты:** `SettlementSnapshot_Format_ContainsSettlementHeader`, `SettlementSnapshot_GweiLikeReport_TradePnlMatchesMarkToMarket`.
- **Память:** только условные строки в `FormatTelegramMessage`; без новых коллекций, таймеров и event-подписок.

### Executor PnL v1.3.49 (2026-07-07) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.65:** нереализованный PNL в post-settlement Telegram.
- UI Version: `1.3.49 (core 1.6.65)`.

### Executor v1.6.64 (2026-07-07) — Max Entry Price Spread Filter

- **Фильтр входа (Open Filters):** параметры **Max Entry Price Spread Filter** (чекбокс, по умолч. выкл.) и **Max Entry Price Spread %** (по умолч. 1.5). Если `askLong > bidShort` и спред цены ног `|askLong − bidShort| / mid × 100` превышает порог — вход блокируется, даже при хорошем funding PNL (защита от mean-reversion спреда).
- **Лог:** `⛔ COIN: фильтр Max Entry Price Spread — askLong > bidShort, спред X.XXX% > лимита Y.YYY% (askLong=…, bidShort=…)`.
- **Логика:** `CarryTradeEntrySpreadFilterLogic` в `TryBuildOpenCandidate` (до проверки Min PNL %); переиспользует `CalculatePriceLegSpreadPct`.
- **Память:** stateless static-логика; два `StrategyParameter` без новых коллекций, таймеров и event-подписок.

### Executor PnL v1.3.48 (2026-07-07) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.64:** Max Entry Price Spread Filter на входе.
- UI Version: `1.3.48 (core 1.6.64)`.

### Executor v1.6.63 (2026-07-07) — warm cap: recovery + CSV на одну монету

- **Симптом:** после OpeningFail + recovery + повторного входа в `TradePairs` две LAB-пары с open legs; poll падал `An item with the same key has already been added` в `SelectWarmPairs` → не работали integrity, settlement PNL, закрытие.
- **Причина:** при превышении `Max Warm Coins` мёртвый `ToDictionary(p => p.Coin)` на `selection.Selected`, куда попадали **две** open-leg записи на одну монету (recovery + CSV).
- **Фикс:** open/armed пары всегда в warm-списке вне cap; cap только на discretionary; `CarryTradeWarmPairResolutionLogic.MergePreservedAndSelectedWarmPairs` — все preserved + выбранные без `ToDictionary`.
- **Тесты:** `WarmPairSelection_TwoOpenLegPairsSameCoin`, `WarmPairResolution_MergesRecoveryAndCsvOpenLegPairs_ForSameCoin`.
- **Память:** `MergePreservedAndSelectedWarmPairs` / `CountDistinctWarmCoins` — эфемерные `List`/`HashSet` на вызов `SelectWarmPairs` (poll); удалён неиспользуемый `ToDictionary`; без новых таймеров, static-словарей и event-подписок.

### Executor PnL v1.3.47 (2026-07-07) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.63:** fix poll crash при recovery + CSV duplicate coin в warm cap.
- UI Version: `1.3.47 (core 1.6.63)`.

### Executor v1.6.62 (2026-07-07) — Trim open-leg snapshot

- **Trim log before/after:** при open carry-ногах — снимок journal legs до и после Trim (`📸 Trim before/after`): screener#row, PairCoin, pos#, comment, connector, bid/ask/last, EventsIsOn.
- **Binding drift:** `CarryTradeTrimLegSnapshotLogic` сравнивает comment/connector/монету; при расхождении — Error + User-log `⚠️ Trim diff: binding drift`; смена только row# — info, не drift.
- **Память:** `CollectTrimOpenLegSnapshots` — эфемерный List на вызов Trim; diff-map на stack; без новых таймеров/event-подписок.

### Executor PnL v1.3.46 (2026-07-07) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.62:** Trim before/after open-leg snapshot.
- UI Version: `1.3.46 (core 1.6.62)`.

### Executor v1.6.61 (2026-07-07) — trim dedup + baseline screener + connect fix

- **Trim dedup:** `DeduplicateSecurityEntries` + `RemoveDuplicateScreenerTabs` — схлопывает дубликаты `SecuritiesNames` и вкладок после Select All (лог `dedup −N`).
- **Baseline screener:** на каждой бирже всегда **BTC, ETH, SOL** (`EnsureBaselineCoinsOnAllScreeners` при старте; `MergeBaselineCoinsInto` в trim/refresh). Вкладки создаются, auto-connect не включается.
- **Connect listing check:** убран `ScreenerLoadThresholds` (эвристика ≥150 вкладок); делистинг/отсутствие — через `server.Securities` (`IsCoinListedOnExchange`) после `EnsureCoinProvisioned`.
- **Память:** удалены `_lastScreenerLoadingLog` / `ScreenerLoadThresholds`; dedup/baseline — эфемерные коллекции на trim/старт; `BaselineCoins` — static HashSet (3); без новых таймеров/event-подписок.

### Executor PnL v1.3.45 (2026-07-07) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.61:** trim dedup, baseline BTC/ETH/SOL, server.Securities connect.
- UI Version: `1.3.45 (core 1.6.61)`.

### Executor v1.6.60 (2026-07-07) — Trim Screener (фаза C CPU)

- **Кнопка «Trim Screener»** на вкладке Coin Connect: удаляет из `SecuritiesNames` инструменты вне CSV / open legs / warm / pending; `TryReLoadTabs` пересобирает вкладки.
- **Safe mode:** при open carry-ногах — pin journal legs + `allowDeleteOrphanTabs: false`.
- **Startup warning:** при `>500` вкладок screener — User-лог с рекомендацией Trim (Select All не нужен).
- **`CarryTradeScreenerTrimLogic`** — unit-тесты threshold / pin / active coins.
- **Память:** `_largeScreenerTrimWarningSent` (bool, once); `PruneEnforceEventsOnTabs` после trim; без новых таймеров/event-подписок.
- **Операционно:** не используйте Select All на screener — коннекторы бирж живы, screener минимален, бот досоздаёт монеты из CSV через `EnsureCoinProvisioned`.

### Executor PnL v1.3.44 (2026-07-07) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.60:** Trim Screener + startup warning (фаза C).
- UI Version: `1.3.44 (core 1.6.60)`.

### Executor v1.6.59 (2026-07-07) — selective Enforce (фаза B CPU)

- **`EnforceSelectiveConnection(selective)`:** poll обходит только managed-вкладки (`allowed` + journal + connected + pending + tracked EventsIsOn), не весь screener (~2400 tabs). Full scan — раз в 60 мин (страховка).
- **`PinJournalOpenLegTabs` / `EnsureJournalLegTabsConnected` / `AuditDisabledJournalLegTabs`:** через `SnapshotJournalLegBindings`, без `EnumerateAllScreenerTabs` + `TabHasOpenCarryLegs` на каждой cold-вкладке.
- **Journal scan:** skip вкладок с пустым `PositionsAll` (`TabMayHaveOpenPositions`).
- **Лог:** `🔧 Enforce (selective): processed=N, screener tabs=M` раз в 5 мин.
- **`CarryTradeSelectiveEnforceLogic`** — unit-тесты.
- **Память:** `_enforceEventsOnTabs` (HashSet, размер ≈ число активных EventsIsOn, prune при disconnect); `_lastReloadSecuritiesUtc` (≤4 бирж); `_lastFullEnforceScanUtc` / `_lastEnforceStatsLogUtc` (DateTime); journal-bindings — эфемерный List на enforce; без новых таймеров/event-подписок.

### Executor PnL v1.3.43 (2026-07-07) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.59:** selective enforce + on-demand provision (фазы A+B).
- UI Version: `1.3.43 (core 1.6.59)`.

### Executor v1.6.58 (2026-07-07) — on-demand coin provision (без Select All)

- **`EnsureCoinProvisioned`:** при connect из CSV/pending/funding-window — `ReloadSecurities` (throttle 5 мин) → merge монеты в `SecuritiesNames` из `server.Securities` → `TryReLoadTabs` add-only → connect. Select All на screener не нужен.
- **`CarryTradeCoinProvisionLogic`** — unit-тесты throttle/skip/reload.
- **Память:** `_lastReloadSecuritiesUtc` (4 записи max); без новых таймеров/подписок.

### Executor PnL v1.3.42 (2026-07-07) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.58:** on-demand screener provision для монет из CSV.
- UI Version: `1.3.42 (core 1.6.58)`.

### Executor v1.6.57 (2026-07-07) — baseline-only CSV User-лог

- **`SignalCsvBaselineFallbackLogic`:** при обработке CSV, если уникальные монеты ⊆ {BTC, ETH, SOL}, User-лог `нет монет в CSV` (scanner fallback / пустой shortlist).
- **Память:** `BaselineCoins` — static readonly HashSet (3 элемента); проверка — эфемерный HashSet на reload; новых таймеров, event-подписок и накопительных словарей нет.

### Executor PnL v1.3.41 (2026-07-07) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.57:** User-лог при baseline-only CSV.
- UI Version: `1.3.41 (core 1.6.57)`.

### Scanner v1.8.5 (2026-07-07)

- **`Scan Hang Timeout (min)` default 20** (было 5) — полный цикл CoinGlass (~4 мин) + REST 460+ монет укладывается без watchdog abort.
- **CoinGlass fallback:** System-лог `⚠️ CoinGlass fallback: {error}` — видна причина. **v1.8.10:** если `current.csv` уже есть, fallback **не перезаписывает** файл (лог `предыдущий CSV не трогаем`); REST по BTC/ETH/SOL не запускается.
- **Память:** только SendLog на fallback-пути; без новых коллекций, таймеров и подписок.

### Executor v1.6.56 (2026-07-06) — release packaging (fix plan complete)

- **Память (v1.6.55–v1.6.56):** `HasUnownedCarryLegsForCoin` — эфемерный journal-scan на tick (`pairsSnapshot` на stack, без накопления); `ShouldBlockNewOpenForCoin` / rollback-хелперы — stateless static; новых таймеров, event-подписок и static-словарей нет.
- **Production:** Scanner v1.8.5 + **`FundingSignalCarryTradePNLBot`** v1.3.54 (core v1.6.70).

### Executor PnL v1.3.40 (2026-07-06) — `FundingSignalCarryTradePNLBot` (production)

- **Release:** наследует core v1.6.56 (fix plan complete, memory-audited).
- UI Version: `1.3.40 (core 1.6.56)`.

### Executor v1.6.55 (2026-07-06) — фаза 6: тесты плана + per-coin orphan guard

- **`ShouldBlockNewOpenForCoin`:** unowned-сирота блокирует вход только на **той же монете** (SLX-сирота не блокирует HOT).
- **`HasUnownedCarryLegsForCoin`:** scan journal по монете.
- **Тесты плана:** `UnownedBlocksOnlySameCoin`, `ClearBothGone_SuppressedWhenJournalLive`, `Recovery_DoesNotOverwriteCsvPair`, `OpeningTimeout_Rollback`, `OpenedLegVolumeMismatch_Rollback`, `TryAlignPairVolume_IncompatibleSteps`.

### Executor PnL v1.3.39 (2026-07-06) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.55:** phase 6 tests + per-coin orphan guard.
- UI Version: `1.3.39 (core 1.6.55)`.

### Executor v1.6.54 (2026-07-06) — release: fix plan phases 1–5 complete

Сводка релиза **v1.6.43 → v1.6.54** (PNL **v1.3.27 → v1.3.38**):

| Фаза | Версия | Суть |
|------|--------|------|
| 1.1 | v1.6.43 | Orphan-open guard — in-flight owned ноги не блокируют 2-ю пару |
| 1.2 | v1.6.44 | ClearBothGone guard при живом journal |
| 1.3 | v1.6.45 | Orphan sweep — только truly-unowned |
| 2.1 | v1.6.46 | LegTabResolver: journal-pin перед GetTabOrFind |
| 2.2 | v1.6.47 | Recovery isolation — не вливать в CSV-пару по монете |
| 3.1 | v1.6.48 | Opening in progress (120 s timeout) |
| 3.2 | v1.6.49 | Volume mismatch rollback после fill |
| 4.1 | v1.6.50 | Poll lock shrink (`Monitor.TryEnter`) |
| 4.2 | v1.6.51 | Defer journal heavy steps при screener refresh |
| 5.1 | v1.6.52 | Armed timeout force close без PNL_trading |
| 5.2 | v1.6.53 | Cycle complete при unowned-only + auto OnlyClose |

**Production:** `FundingShortListSignalCarryTradeBot` v1.8.4 + **`FundingSignalCarryTradePNLBot`** v1.3.38.

### Executor PnL v1.3.38 (2026-07-06) — `FundingSignalCarryTradePNLBot` (production)

- **Release:** наследует core v1.6.54 (fix plan 1–5 complete).
- UI Version: `1.3.38 (core 1.6.54)`.

### Executor v1.6.53 (2026-07-06) — cycle complete при unowned-only + auto OnlyClose

- **`TryCompleteSignalCycle`:** блок только при `HasOwnedOpenCarryLegs()`; unowned сироты не держат цикл.
- **Auto `Regime=OnlyClose`:** после завершения owned-цикла при оставшихся unowned — sweep без новых входов.
- **`SignalCycleCompletionLogic`**, **`HasOwnedOpenCarryLegs`** — unit-тесты.

### Executor PnL v1.3.37 (2026-07-06) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.53:** cycle complete unowned-only + auto OnlyClose.
- UI Version: `1.3.37 (core 1.6.53)`.

### Executor v1.6.52 (2026-07-06) — armed timeout force close без PNL_trading

- **`ShouldForceCloseArmedPriceUnknown`:** после **5 мин** armed без известного `PNL_trading` → принудительное закрытие (до дедлайна :50 UTC).
- **PNL bot:** лог `⏰ HOT: armed timeout — force close (PNL_trading неизвестен N мин)`; `CloseAtMarket` через базовый close path.
- **Память:** без новых таймеров; reuse `_armedExitDiagnostics.PriceUnknownSinceUtc`.

### Executor PnL v1.3.36 (2026-07-06) — `FundingSignalCarryTradePNLBot` (production)

- **Armed fallback:** force close при 5 мин без цен/PNL_trading.
- UI Version: `1.3.36 (core 1.6.52)`.

### Executor v1.6.51 (2026-07-06) — poll defer integrity/sweep при screener refresh

- **`IsScreenerRefreshInProgress`:** флаг из `ConnectionManager` на время `MaybeScheduledScreenerRefresh`.
- **Poll:** `RunPollJournalHeavySteps` (recovery, integrity, sweep, journal grid) пропускается на 1+ tick; лог `⏸️ poll: journal integrity/sweep/recovery отложены`.
- **Лёгкие шаги poll** (connect, funding, open, CSV) — без изменений.
- **Память:** один `DateTime` throttle для defer-лога; без новых таймеров/event-подписок.

### Executor PnL v1.3.35 (2026-07-06) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.51:** defer journal-heavy poll steps при screener refresh.
- UI Version: `1.3.35 (core 1.6.51)`.

### Executor v1.6.50 (2026-07-06) — poll lock shrink: TryEnter + touch work UTC on skip

- **`OnPollTick`:** `Monitor.TryEnter(_pollSync)` — не блокировать следующий тик при долгом предыдущем; лог `⏭️ poll tick пропущен`.
- **`RunPollTickWork`:** тяжёлая работа вынесена из lock-обёртки; `_lastPollWorkUtc` — только после завершённого tick (v1.6.66).
- **`CarryTradePollTickPolicy`:** метка `_lastPollWorkUtc` только после завершённого `RunPollTickWork` (skip overlap не маскирует зависший poll).
- **Память:** один `DateTime` throttle для overlap-лога; без новых таймеров/event-подписок.

### Executor PnL v1.3.34 (2026-07-06) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.50:** poll TryEnter + work UTC on skip.
- UI Version: `1.3.34 (core 1.6.50)`.

### Executor v1.6.49 (2026-07-06) — rollback при mismatch объёма после fill

- **`CarryTradeOpeningConfirmLogic`:** при `State=Open` обеих ног и `!OpenedLegVolumesMatch` → `VolumeMismatch`.
- **`HandleVolumeMismatchRollback`:** немедленный откат обеих ног + `RegisterFail` (как OpeningFail), без ожидания 120s timeout.
- **Лог:** `↩️ HOT: объём ног разошёлся (long=90, short=99) — откат`.
- **Память:** stateless static evaluate; без новых таймеров/event-подписок.

### Executor PnL v1.3.33 (2026-07-06) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.49:** volume mismatch rollback при confirm.
- UI Version: `1.3.33 (core 1.6.49)`.

### Executor v1.6.48 (2026-07-06) — Opening in progress: confirm перед HasOpenPosition

- **`OpenInProgressUtc`:** `RegisterLiveOpen` ставит pos#, но `HasOpenPosition=true` только после `TryConfirmRegisteredOpen` (State=Open обеих ног).
- **`CarryTradeOpeningInProgressLogic`:** `BlocksNewEntry`, таймаут **120 с** → `MonitorOpeningInProgress` откат + `RegisterFail`.
- **Poll:** `Trade.MonitorOpeningInProgress()` до integrity/sweep; лог `⏳ … открытие в процессе`.
- **Память:** runtime-only `OpenInProgressUtc` (не в `SaveStr`); без новых таймеров/event-подписок.

### Executor PnL v1.3.32 (2026-07-06) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.48:** opening in progress + confirm path.
- UI Version: `1.3.32 (core 1.6.48)`.

### Executor v1.6.47 (2026-07-06) — Recovery isolation: не вливать в CSV-пару по монете

- **`ClassifyRecoveryTarget`:** recovery только по comment/pos# ownership; CSV-пара с той же монетой не перезаписывается.
- **`IsRecoveryOnly`:** отдельная recovery-пара; `CarryTradeRecoveryOpenPolicy` исключает её из funding-open.
- **CSV reload:** recovery-пары с открытыми ногами сохраняются; `CarryOver` не берёт state из recovery-only.
- **Лог:** `♻️ Recovery: HOT orphan comment=… [отдельная recovery-пара]`.
- **Память:** runtime-only флаг `IsRecoveryOnly` (не в `SaveStr`); без новых таймеров/event-подписок.

### Executor PnL v1.3.31 (2026-07-06) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.47:** recovery isolation + закрытие recovery-пар по journal comment.
- UI Version: `1.3.31 (core 1.6.47)`.

### Executor v1.6.46 (2026-07-06) — LegTabResolver: journal-pin перед GetTabOrFind

- **`CarryTradeLegTabResolver`:** `ResolveLegTab` / `ResolvePairTabs` — сначала journal-binding (`MatchesPairLeg`, pos#), затем `GetTabOrFind(coin)`.
- **`JournalLegBinding.IsLong`:** сторона ноги в snapshot для точного выбора long/short после remap.
- **Замена в:** open (`ExecuteOpenPositions`, `TryBuildOpenCandidate`), PNL exit prices, rollback/hedge warm paths, `EnsureOpenLegTabsConnected`.
- **Память:** эфемерные списки bindings на resolve; без новых таймеров/event-подписок.

### Executor PnL v1.3.30 (2026-07-06) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.46:** `ResolvePairTabs` для funding/trading PNL и settlement snapshot.
- UI Version: `1.3.30 (core 1.6.46)`.

### Executor v1.6.45 (2026-07-06) — orphan sweep: только truly-unowned ноги

- **`CarryTradeOrphanSweepLogic`:** `ClassifyPosition` → `SkipOwned` / `DeferRecovery` / `Sweep` по `MatchesPairLeg` и state CSV-пары.
- **Sweep:** закрывает только `Sweep`; CSV-пара без `PosLong/PosShort` → `RecoverOpenPositionsFromJournal`, не `CarryTradeOrphanSweep`.
- **`HasUnownedCarryLegs`:** унифицирован с той же классификацией.
- **Память:** эфемерный snapshot пар на tick; без новых коллекций/таймеров.

### Executor PnL v1.3.29 (2026-07-06) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.45:** orphan sweep только unowned.
- UI Version: `1.3.29 (core 1.6.45)`.

### Executor v1.6.44 (2026-07-06) — ClearBothGone guard при живом journal

- **Integrity:** перед `ClearBothGone` — scan journal по `MatchesPairLeg` (comment/coin/pos#). Если есть `Open/Opening/Closing` → state не сбрасывается, лог `⏸️ integrity — journal жив`.
- **HEDGE path:** `ClearPairOpenState` после hedge только если journal пуст по паре.
- **Память:** эфемерный scan на tick; throttle лога через `_lastLegHedgeAttempt`; без новых коллекций/таймеров.

### Executor PnL v1.3.28 (2026-07-06) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.44:** ClearBothGone guard при живом journal.
- UI Version: `1.3.28 (core 1.6.44)`.

### Executor v1.6.43 (2026-07-06) — orphan-open guard: in-flight owned ноги не блокируют вход

- **`CarryTradeOrphanOpenGuard`:** блок нового входа только при `HasUnownedCarryLegs()` (непривязанные carry-ноги). Раньше `HasOpenCarryLegs()` ложно блокировал вторую пару в том же funding-окне, пока первая ещё подтверждалась (`State=Opening`).
- **`HasUnownedCarryLegs`:** `UniqueComment` учитывается для всех пар (в т.ч. in-flight до полного `RegisterLiveOpen`).
- **Память:** stateless static guard; только перестановка логики в существующих эфемерных `HashSet` — без новых коллекций/таймеров/event-подписок.

### Executor PnL v1.3.27 (2026-07-06) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.43:** orphan-open guard не блокирует in-flight owned ноги.
- UI Version: `1.3.27 (core 1.6.43)`.

### Executor v1.6.42 (2026-07-06) — выравнивание объёма carry-ног (VolumeStep всех бирж)

- **`GetVolume` + `ApplyVolumeStep`:** `Security.VolumeStep` (lot size биржи) в расчёте объёма long-вкладки для всех режимов (Contracts / Contract currency / Deposit percent). `Security.Lot` — отдельно (множитель OsEngine/Moex).
- **`TryGetPairVolume`:** единая точка объёма пары — расчёт + `TryAlignPairVolume` под обе ноги; лог `📐 объём выровнен raw→aligned`.
- **`TryAlignPairVolume`:** итеративное floor по `VolumeStep` + `DecimalsVolume` long и short до совпадения; `LegVolumesMatchAfterRounding` — независимая проверка округления каждой биржи.
- **`OpenedLegVolumesMatch`:** после `State=Open` — `long.OpenVolume == short.OpenVolume == pair.OpenVolume`, иначе вход не подтверждается.
- **Память:** только stack/ephemeral `decimal` и локальные строки; без новых коллекций/таймеров/event-подписок.

### Executor PnL v1.3.26 (2026-07-06) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.42:** выравнивание и контроль совпадения объёма ног на всех биржах.
- UI Version: `1.3.26 (core 1.6.42)`.

### Executor v1.6.41 (2026-07-06) — journal snapshot, HEDGE guard, lot-size, poll fix

- **`CarryTradeJournalSnapshot`:** снимок `PositionsAll` перед enumerate — fix `Collection was modified` при concurrent screener refresh + poll.
- **HEDGE guard:** `CanExecuteLegHedge` — hedge только при `EventsIsOn + Connected + ReadyToTrade`; иначе `⏳ HEDGE … отложено`.
- **Recovery dedup:** дубли `(pos#, сторона)` на remapped-вкладках; `Evaluate` не hedge-ит «пропавшую» ногу при single-leg recovery.
- **Lot size:** `NormalizeVolumeForBothLegs` / `VolumeStep` до ордера (fix SLX OKX `lot size`).
- **Open confirmation:** `TryOpenSinglePair` → `true` только при `State=Open` обеих ног (не логировать «открыта» при OpeningFail).
- **Poll self-heal:** `RestartPollTimer` не сбрасывает `_lastPollWorkUtc` (метка только после успешного poll tick).
- **Память:** эфемерные `List` на snapshot (GC, без накопления); `_lastLegHedgeAttempt` pruned в `PruneThrottleMaps` (вкл. ключи `hedge-wait`); без новых таймеров/event-подписок.

### Executor PnL v1.3.25 (2026-07-06) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.41:** journal snapshot, HEDGE guard, recovery dedup, lot-size, poll self-heal fix, open confirmation.
- UI Version: `1.3.25 (core 1.6.41)`.

### Executor v1.6.40 (2026-07-06) — safe screener refresh при open legs (шаг 2)

- **Safe mode** при `HasOpenCarryLegs()`: `PinOpenLegSecurities` закрепляет connector вкладок с open carry-ногами в `SecuritiesNames` (по journal/comment); `TryReLoadTabs(allowDeleteOrphanTabs: false)` — только досоздание вкладок, без удаления.
- **ReloadSecurities** + merge новых листингов продолжают работать; session-exclusions **не сбрасываются** в safe mode.
- После safe refresh: `EnsureJournalLegTabsConnected`, `WireSignalTabs`, `RefreshJournalLegScreenerGrids`.
- **OsEngine:** `BotTabScreener.TryReLoadTabs(bool allowDeleteOrphanTabs = true)`.
- **Память:** эфемерные `HashSet`/`List` на refresh; без новых таймеров.

### Executor PnL v1.3.24 (2026-07-06) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.40:** safe screener refresh при open legs.
- UI Version: `1.3.24 (core 1.6.40)`.

### Executor v1.6.39 (2026-07-06) — блок screener refresh при open legs (шаг 1, заменён v1.6.40)

- **Проблема:** плановый `MaybeScheduledScreenerRefresh` → `ReloadSecurities` + `TryReLoadTabs` сдвигает строки screener grid; journal остаётся на `Tabs[i]`, connector меняется → ордер на другую монету/цену.
- **Fix (шаг 1, superseded v1.6.40):** полный блок refresh при open legs.

### Executor v1.6.38 (2026-07-05) — comment-based leg binding

- **Сопоставление вкладка↔монета↔позиция по `SignalTypeOpen`:** `TryParsePairCoin`, `MatchesPairCoin`, `SnapshotJournalLegBindings` — монета пары из комментария `COIN_yyyyMMdd_…`, не из connector.
- **Coin Connect:** одна строка на каждую open-ногу — PairCoin, Leg (`HOT#430`), Comment, Row#.
- **Log:** `📍 Open carry legs by comment: … HOT pos#430 comment=HOT_… connector=GLMUSDT.P`.
- **Память:** `SnapshotJournalLegBindings` — эфемерный `List` на вызов; без новых таймеров/накопительных словарей.

### Executor PnL v1.3.22 (2026-07-05) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.38:** comment-based leg binding в Coin Connect и логах.
- UI Version: `1.3.22 (core 1.6.38)`.

### Executor v1.6.37 (2026-07-05) — `FundingSignalCarryTradeBot` / CarryTradeCore

- **Позиции на строке скринера, не на символе:** carry-ноги привязаны к `Tabs[row#]`; после reload скринера connector строки может отличаться от монеты в позиции (HOT на `#362`, в grid — GLMUSDT). `RefreshJournalLegScreenerGrids` обновляет колонку «Поз.»; `LogJournalLegTabMap` пишет карту `PricePNLtab0#362 GLMUSDT→HOT`.
- **Coin Connect UI:** колонки Row#, Legs, LegCoins — вкладки с open legs видны даже вне CSV.
- **WireTab** на journal-leg вкладках при pin.
- **Память:** `_lastJournalMapLogUtc`, `_lastJournalGridRefreshUtc` (DateTime); без новых коллекций/таймеров.

### Executor PnL v1.3.21 (2026-07-05) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.37:** карта open legs + refresh grid скринера.
- UI Version: `1.3.21 (core 1.6.37)`.

### Executor v1.6.36 (2026-07-05) — `FundingSignalCarryTradeBot` / CarryTradeCore

- **Journal-pin (защита от «сирот»):** вкладки с открытыми carry-ногами в journal больше не остаются с `EventsIsOn=false` после тиринга/CSV-diff/startup. `EnsureJournalLegTabsConnected` вызывается **до** `EnforceSelectiveConnection`; `PinJournalOpenLegTabs` во всех ветках `GetAllowedSignalTabs`; override в `EnforceSelectiveConnection` и guard в `DisconnectAllCoins` / CSV `DisconnectLegIfUnused`.
- **`EnsureOpenLegTabsConnected`:** подключает **фактические** вкладки позиций (по comment/номеру в journal), а не только `GetTabOrFind` — устраняет рассинхрон когда индекс вкладки сменился (HOT на tab362, в grid уже GLM).
- **`AuditDisabledJournalLegTabs`:** периодический аудит (5 мин) + принудительное подключение.
- `CarryTradeJournalLegTabPolicy` — unit-тесты.
- **Память:** `_lastJournalPinAuditUtc` (DateTime); эфемерные `List`/`HashSet` на poll; без новых таймеров/подписок/накопительных словарей.

### Executor PnL v1.3.20 (2026-07-05) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.36:** journal-pin для закрытия сирот на отключённых вкладках.
- UI Version: `1.3.20 (core 1.6.36)`.

### Executor v1.6.35 (2026-07-05) — `FundingSignalCarryTradeBot` / CarryTradeCore

- **Regime OnlyClose:** новый режим — новые позиции не открываются, poll-цикл продолжает закрытие открытых (PNL/time-exit, leg integrity, orphan sweep, recovery из journal). CSV и прогрев новых монет отключены; подключены только вкладки с open legs.
- `CarryTradeRegimeLogic` — Off / On / OnlyClose; unit-тесты.
- **Память:** `_activeRegime` (одна строка); без новых таймеров/коллекций/подписок.

### Executor PnL v1.3.19 (2026-07-05) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.35:** Regime OnlyClose.
- UI Version: `1.3.19 (core 1.6.35)`.

### Executor v1.6.34 (2026-07-05) — `FundingSignalCarryTradeBot` / CarryTradeCore + OKX connector

- **Проброс текста ошибки биржи при OpeningFail.** OKX `SendOrderSwap`/`SendOrderSpot` записывает `sMsg` в `order.Comment`; `Position.SetOrder` сохраняет comment в journal; `PositionSpecification` добавляет строку **«Причина отказа биржи: …»** (вместо только «Максимальный объём: 0»).
- **Лог executor:** `FundingSignalPositionLifecycle` пишет `❌ {coin}: отказ биржи ({instrument}): {reason}` (`LogMessageType.Error`) — видно в PricePNLLog и Telegram.
- **Инцидент OKX 51010** (`You can't complete this request under your current account mode`) теперь диагностируется сразу, без поиска в `OKXServerLog`.
- **Память:** строки на пути ошибки ордера; без новых коллекций, таймеров, event-подписок.

### Executor PnL v1.3.18 (2026-07-05) — `FundingSignalCarryTradePNLBot` (production)

- **Наследует core v1.6.34:** проброс ошибки биржи в OpeningFail-лог.
- UI Version: `1.3.18 (core 1.6.34)`.

### Executor v1.6.33 (2026-07-05)

- **Thread-safe `SyncFundingEventSubscriptions`.** Lock `_fundingSubscriptionsSync` на snapshot/subscribe/unsubscribe словаря `_fundingSubscriptions`; `SnapshotFundingSubscriptionKeys()` вместо прямого `Keys.ToList()` без синхронизации. Snapshot `ConnectedTabs` под `lock (_bot.Sync)`.
- **Крэш PricePNL при `TryLoadTabs`.** `IndexOutOfRangeException` при параллельном startup timer и `OnScreenerNewTabCreated` — устранён. `try/catch` в `OnScreenerNewTabCreated` и startup enforcement.
- **Память:** только lock-объект и эфемерные `ToList()`-снимки; новых таймеров/словарей/событий не добавлено.

### Executor v1.6.19 (2026-07-04)

- **Paper Positions UI.** Вкладка «Paper Positions»: отображает виртуальные carry-позиции (coin, side, exchanges, entry prices, volume, open time, target funding, duration). Обновляется каждый poll-цикл. Ядро OsEngine не затронуто. Решает проблему 0/0 в стандартном столбце OsEngine (paper-позиции не создают реальных Position на вкладках).

### Executor v1.6.18 (2026-07-04)

- **CSV reload при открытых позициях.** `ProcessSignalFile` больше не блокируется `CanReloadSignalWithoutOpenLegs`. Пары с open legs защищены от удаления (`🛡️ protected`): diff пересчитывается без них. State восстанавливается в `PositionsOpen` после reload.
- **Ready-boost.** `WarmPairRankInput.BothLegsReady` — монеты с готовыми ногами ранжируются выше в `RankForWarmCap` (imminent → bucket → **ready** → warm → spread).
- **Per-screener cap.** Параметр `Max Tabs Per Exchange (0=off)` (default 6): не более K вкладок с `EventsIsOn` на каждой бирже. Open-leg пары не ограничиваются.
- **Staged connect.** `RetryPendingConnects` подключает не более 4 монет за poll-цикл (backpressure для REST rate-limit).
- **OverflowException / IndexOutOfRangeException robustness.** `try-catch` в `SnapshotScreenerTabs`, `SyncFundingEventSubscriptions`, `UnsubscribeAllFundingEvents`, `StartStartupConnectionEnforcement`, `OnScreenerNewTabCreated` — предотвращает крэш при повреждённых/конкурентных коллекциях. С v1.6.33 funding-словарь защищён lock.

### Executor v1.6.17 (2026-07-02)

- **Post-CSV diff-only connect.** `SignalCsvPairDiffLogic` + `ApplyCsvPairDiff`: при hot-reload CSV пересекающиеся монеты с теми же ногами не отключаются; connect только для `+added` и `↺remapped`; disconnect только для `−removed`. Лог: `diff +A −R =K ↺M` и `CSV diff-connect`. Снижает subscribe storm после :35 (профиль: ~17% inclusive на `ConnectorCandles+<Subscribe>`).

### Executor v1.6.16 (2026-07-01)

- **Debug logs** (`Enable Debug Logs = On`): WARM START/READY по ногам, 📐 PNL CHECK перед входом; улучшенный 🎯 ARMED в PNL-наследнике.
- **`WarmPairSelectionLogic`:** ранжирование `Max Warm Coins` — imminent in-window (Open At + 10 мин) → ближайший funding bucket → carryover → spread.
- **Armed/открытые ноги** не уходят в Cold tier (`RequiresLegPreservationForConnection`).
- **Память:** `PruneWarmDiagnostics` для `_warmLegDiagnostics` / `_coinTradeReadyLogged`; хук `OnBeforeClosePairsCheck` для наследников.

### Executor v1.6.15 (2026-06-30)

- **Аддитивная подготовка под бота-наследника `FundingSignalCarryTradePNLBot`.** Поведение базового executor'а **не изменено**.
  - Условие закрытия открытой пары вынесено в `protected virtual ShouldCloseOpenPair(pair, now, out reason)` — базовая реализация прежняя (выход по `Exit After Hour`).
  - В `CarryTradePair` добавлено поле `OpenVolume` (qty при входе), проставляется в `TradeExecutor.ExecuteOpenPositions` — нужно наследнику для расчёта `PNL_trading`, в т.ч. в paper-режиме.
  - Утечек не вносит (нет новых событий/таймеров/коллекций).

### Executor v1.6.14 (2026-06-30)

- **Фикс шторма осиротевших ног при частичном открытии пары.** Анализ логов v134 (30.06): LAB long на Bybit открывался, short на OKX отвергался биржей (`Максимальный объём: 0`), откат оставлял пару «без ног» → бот заново входил **каждые 10 с**, плодя десятки сирот (122 `EXECUTE`, 122 `OpeningFail`, 53+ orphan-sweep за ночь).
  - **`CarryTradeReentryGuard`** (тестируемый): после `OpeningFail` монета блокируется на **cooldown 60 с**; после **2 фейлов** в одном settlement окно помечается `FundingOpenWindowMissed` (вход до следующего funding-окна прекращается). Счётчики привязаны к settlement и сбрасываются на новом окне.
  - **`CarryTradeVolumeValidator`** (тестируемый): **pre-check объёма обеих ног (long + short)** до выставления ордеров — если объём округляется до 0 или ниже `MinTradeAmount` (в контрактах или валюте контракта), пара **не открывается** (v1.6.26; ранее v1.6.14 проверяла только short).
  - `OnPositionOpeningFail` регистрирует фейл в guard и пишет счётчик `фейлов N/2` в лог.
  - В лог при блокировке: `⛔ {coin}: вход заблокирован — cooldown после OpeningFail (Ns, фейлов k/2)`.

### Executor v1.6.13 (2026-06-29)

- **TradFi-фильтр при каждом обновлении CSV.** `IsTradFiCoin` теперь использует объединённый блок-лист (`TradFiCoinRegistry`): параметр `TradFi Coins (CSV)` + динамика с Binance + базовый дефолт. После hot-reload CSV и после фонового обновления списка с Binance вызывается `PurgeTradFiPairsFromState` — TradFi-пары удаляются из `TradePairs` / `WarmCarryover`, лишние вкладки отключаются. При `Regime On` сразу запускается `RefreshTradFiCoinsFromBinance`.
- **Троттлинг debug-лога `funding time unchanged (pin)`** — не чаще 1 раза в 5 мин на монету/биржу (вместо каждые ~10 с на десятках warm-монет).
- **Отложенный connect при неполном Screener.** Порог «список загружен» для major-бирж (binance/bybit/okx/bitget) поднят с 50 до **150** вкладок (`ScreenerLoadThresholds`). Пока список не догружен — монета уходит в `pending-retry` без `Error` «не найдена на Screener».

### Executor v1.6.12 (2026-06-29)

- **Трёхтировый прогрев по времени до фандинга — экономия ресурсов и нагрузки на API.** Раньше executor держал подключёнными топ-N монет (`Max Warm Coins`, по умолч. 8) независимо от того, когда у них settlement — в «мёртвой зоне» часа (:10–:35) и между funding-окнами вкладки оставались тёплыми и тратили rate-limited REST-загрузку candle-series + funding-чтения.
  - **Новый параметр `Warm Tier Minutes (0=off)`** (вкладка Open Filters, по умолч. **120**). Прогреваем (держим `EventsIsOn=true`) только монеты, у которых ближайший settlement наступит в пределах warm-тира. Остальные — **Cold** (`Disconnect`, ждут новый `.csv` или своё окно). `0` = тиринг выключен (поведение как v1.6.11).
  - **Hot-тир** (≤ `Max Minutes Before Funding`, по умолч. 60) — подмножество warm: монеты, готовые к входу в ближайшем окне. Отдельного параметра нет — hot определяется существующим окном входа.
  - Решение о тире берётся по **`next_funding_*_time`** (реальные ISO-времена биржи из CSV + live `tab.Funding` для подключённых). `funding_interval_minutes` из CSV **не используется** (сканер пишет туда константу 480).
  - Внутри warm-тира по-прежнему действуют **кап `Max Warm Coins`** и ранжирование (ближайший funding → липкость → спред). Пары с **открытыми ногами** не отключаются (защита позиции).
  - **Idle-прогрев** (`WarmCarryoverPairs` в «мёртвой зоне») тоже фильтруется по warm-тиру — вне окна ±2 ч бот держит 0 вкладок.
  - **Cold-drop:** при включённом тиринге липкое пере-добавление всех подключённых вкладок отключено — монеты, вышедшие за warm-окно, реально отключаются.
  - В лог (раз в мин): `❄️ Тиринг: прогреваем N монет (settlement ≤ 120 мин), M — Cold`.
  - Реализация: `FundingTimingLogic.IsWithinWarmTier`, `FilterByWarmTier` / `SelectWarmPairs` в `FundingSignalConnectionManager`.

### Executor v1.6.11 (2026-06-29)

- **Автообновление списка TradFi-монет с Binance в плановом screener-refresh — блок-лист больше не устаревает.** Список TradFi (v1.6.10) был статичным дефолтом и устаревал по мере добавления Binance новых equity-перпов. Теперь в плановом screener-refresh (`Screener Refresh Times (UTC)`, по умолч. 01:45/09:45/17:45) executor подтягивает актуальные базовые монеты TradFi с Binance:
  - `FundingRestFetcher.FetchBinanceTradFiBaseCoinsAsync` — `GET /fapi/v1/exchangeInfo`, отбор `contractType=TRADIFI_PERPETUAL` + `quoteAsset=USDT` + `status=TRADING`, возвращает базовые монеты (TSLA, NVDA, XAU, SKHYNIX…).
  - Фоновая задача (fire-and-forget, не блокирует refresh/UI), `Interlocked`-guard от наложения, отдельный `CancellationTokenSource` (отменяется в `DeleteBot`).
  - **keep-last-good:** при ошибке сети прошлый набор сохраняется. При **`Auto Update TradFi Coins`** (v1.6.104, default On) параметр `TradFi Coins (CSV)` перезаписывается union(param+Default+Binance); при Off — только RAM-динамика как раньше.
  - В лог: `🧾 Список TradFi-монет обновлён с Binance: N` (+ при auto: `TradFi Coins (CSV) автообновлён: N`).

### Executor v1.6.10 (2026-06-29)

- **Фильтр TradFi-перпов на стороне executor — защита от риска незакрытой ноги вне торговой сессии.** После фикса сканера v1.8.1 в CSV приходят TradFi-перпы Binance (акции/товары/pre-market: TSLA, NVDA, XAU, SKHYNIX, BRKB…). Они торгуются только в часы соответствующего рынка (US/KR equity, товарные сессии), встают на halt и на выходных, и окна торгов/стопы у разных бирж расходятся — открытая carry-пара рискует остаться с одной ногой.
  - **Параметр `Skip TradFi Perps`** (вкладка TradFi, по умолчанию **вкл.**) — пары, чья монета в списке TradFi, не загружаются из CSV (фильтр в `LoadPairsFromSignals` до создания пар/подключения).
  - **Параметр `TradFi Coins (CSV)`** — редактируемый список базовых монет (дефолт = TradFi Binance на 2026-07-16 + кросс-биржевые вроде UNH). При Auto Update актуализируется с Binance. Сверяется с базовой монетой сигнала (как в CSV/Screener), регистронезависимо.
  - **Параметр `Auto Update TradFi Coins`** (Open Filters, default On) — писать объединённый список в CSV при refresh.
  - В лог: `🚫 Пропущено TradFi-перпов: N монет (…)`.
  - **Чтобы торговать TradFi** — снять галку `Skip TradFi Perps` (на свой риск) или убрать нужные монеты из списка. Список со временем устаревает (Binance добавляет equity-перпы) — при необходимости дополнить вручную.

### Executor v1.6.9 (2026-06-29)

- **Лёгкое плановое обновление screener — новые листинги и повтор после session-exclusions без перезапуска OsEngine.** По расписанию `Screener Refresh Times (UTC)` (по умолчанию `01:45, 09:45, 17:45` — через час после обновления кэша торгуемых инструментов сканера):
  - сбрасывает `SessionCoinExclusions` (монеты, ошибочно исключённые как «нет на Screener», снова участвуют в Connect);
  - вызывает `AServer.ReloadSecurities()` для каждой биржи screener'а (best-effort подтягивание новых бумаг в `server.Securities`);
  - добавляет в `SecuritiesNames` только монеты из текущего CSV / pending / warm-carryover, если они уже есть в списке сервера (не «Select All» — без раздувания вкладок);
  - `NeedToReloadTabs` + `TryReLoadTabs()` досоздаёт вкладки; затем `RetryPendingConnects` + `EnforceSelectiveConnection`.
  - Работает при любом `Regime` (вызывается из heartbeat, не из poll). Пустая строка в параметре = отключено.
  - Реализация: `FundingSignalConnectionManager.MaybeScheduledScreenerRefresh`, расписание — `TradableInstrumentsCache.ParseRefreshTimes` / `IsScheduledRefreshDue` (как у сканера).

### Executor v1.6.8 (2026-06-29)

- **Глобальный перехват необработанных исключений — «тихий» обрыв больше не останется без причины.** Инцидент 28.06: процесс executor'а завершился прямо в середине poll-тика (лог оборван на полуслове в 20:38:35, на 29-е лога нет). Разбор показал: в журнале Windows нет ни `Application Error`/`.NET Runtime`/WER, ни событий выключения/сна — то есть управляемого краша не было, машина работала. Процесс завершился штатным выходом (закрытие окна OsEngine или снятие процесса). Но чтобы будущий *управляемый* краш фиксировался, добавлена страховка:
  - `AppDomain.CurrentDomain.UnhandledException` — ловит терминальные исключения на любом потоке.
  - `TaskScheduler.UnobservedTaskException` — ловит необработанные исключения «забытых» Task (и помечает их обработанными, чтобы они не валили процесс).
  - Запись **синхронно прямо на диск** в `Engine\Log\FatalErrors_<дата>.txt` (полный тип/сообщение/стек + все inner-исключения), т.к. штатная очередь логов OsEngine при гибели процесса может не успеть сброситься.
  - Обработчики ставятся **один раз на процесс** (idempotent, `Interlocked`), несколько экземпляров бота их не дублируют; они статические и не держат ссылку на экземпляр (без утечек).

### Scanner v1.8.4 (2026-07-05)

- **Telegram «📋 Показать позиции»:** 5-я кнопка в reply-клавиатуре доп. бота (отдельная строка). Live-отчёт по подключённым биржам и открытым позициям — данные напрямую из `ServerMaster.GetServers()` → `Portfolio.GetPositionOnBoard()` (как вкладка «Портфель» OsEngine), **не из журнала бота**. Фильтр нулевых строк — как в `ServerMasterPortfoliosPainter`. Учитывается `Excluded Exchanges` (Balance Report).
- Реализация: `PortfolioPositionsCollector`, `PortfolioPositionsReportBuilder` в `BalanceReportSupport.cs`; обработчик `command5` → `SendPositionsReportAsync()`.
- **Память:** снимок создаётся on-demand в `Task.Run`, без статических коллекций/таймеров/подписок; после отправки отчёта snapshot GC-собирается.

### Scanner v1.8.3 (2026-07-05)

- **Catch-up CSV export:** если основной скан (`Scan At Hour Minute`, default :35) пропущен (ре-старт OsEngine), scanner повторно экспортирует `current.csv`, **только если** до ближайшего funding settlement остаётся ≥ `Catch-up Open At + Catch-up Warm Lead` мин (default 5+15=20). Primary grace :35–:39 без ограничения окна.
- **Восстановление `lastScan` из `created_at` CSV** — не дублирует экспорт, если файл уже актуален для текущего часа.
- **`ShortListScanScheduleLogic`** — unit-тесты. Память: без новых коллекций.

### Scanner v1.8.2 (2026-07-01)

- **Watchdog зависшего скана:** параметр `Scan Hang Timeout (min)` (default **5**). Если CoinGlass/REST-цикл не завершился за N минут — отмена через CTS (`TryAbortHungScan`), сброс in-progress, предупреждение в лог. `ShortListScanWatchdogLogic` — unit-тесты.

### Scanner v1.8.1 (2026-06-29)

- **Захват TradFi-перпов Binance (акции/товары/pre-market) — перестали теряться монеты с Binance-ногой.** Сверка с CoinGlass показала: equity-тикеры (SKHYNIX, SAMSUNG, LRCX, BRKB…) попадали в CSV только с ногами bybit/okx/bitget, а LAB/RE/BRKB пропадали целиком — везде, где CoinGlass рекомендовал ногу Binance, её у нас не было.
  - **Причина:** tradable-фильтр Binance (`FetchBinanceTradableAsync`) принимал только `contractType == "PERPETUAL"`. Но Binance листит TradFi-перпы под `contractType == "TRADIFI_PERPETUAL"` (`underlyingType` = EQUITY/COMMODITY/KR_EQUITY/PREMARKET). По ним `premiumIndex` штатно отдаёт funding, но из-за фильтра символ не попадал в tradable-набор → пара с Binance-ногой отбрасывалась до запроса funding. Терялось **107** инструментов (94 EQUITY + 8 COMMODITY + 3 KR_EQUITY + 2 PREMARKET).
  - **Фикс:** фильтр принимает `PERPETUAL` **и** `TRADIFI_PERPETUAL`. Квартальные `CURRENT_QUARTER`/`NEXT_QUARTER` (срочные, не перпы) по-прежнему отсекаются.
  - **⚠️ Внимание для executor:** TradFi-перпы торгуются только в часы соответствующего рынка (US/KR equity, товарные сессии) и стоят на выходных/праздниках. Кросс-биржевой carry по ним возможен, но окна торгов и halt у разных бирж могут расходиться — риск незакрытой ноги. При необходимости отключить их в исполнении — нужен отдельный фильтр на стороне executor (пока не добавлен).

### Scanner v1.8.0 (2026-06-28)

- **Полная вселенная скана + собственная сортировка по спреду — перестали теряться топ-доходные монеты.** Раньше `Shortlist Size` (по умолч. 30) служил одновременно лимитом скрейпа CoinGlass: сканер забирал только первые 30 строк **в том порядке, в каком их отдаёт headless-страница** (это НЕ сортировка по APR/спреду). Из-за этого самые доходные пары (напр. `ACT` с APR ~1050%) не попадали в выборку, а CSV заполнялся монетами со спредом ≈ 0.
  - **Новый параметр `Scan Universe Size (CoinGlass scrape, 0 = all)`** (вкладка Scan, по умолчанию `0` = вся страница) — управляет размером скрейпа CoinGlass отдельно от shortlist.
  - **`Shortlist Size`** теперь применяется **после** получения funding и расчёта спреда: набор ранжируется по `SpreadFund ↓` (`FundingShortlistBuilder.BuildRanked`) и обрезается до `Shortlist Size`. Экспортные пары дополнительно сортируются по `|SpreadFund| ↓` (`GenerateExportSignals`).
  - **Итог:** сначала забираем всю вселенную монет с CoinGlass, считаем по ним funding/спред, и только потом сами выбираем топ по спреду — топовые монеты (ACT и т.п.) гарантированно доходят до executor.
  - Кэш торгуемых инструментов (v1.7.0) по-прежнему отсекает мёртвые `(монета, биржа)`-комбинации до REST-запросов funding, поэтому рост вселенной не приводит к лишним запросам по делистнутым парам.
  - В лог добавлено: `🎯 Shortlist по спреду: N монет из M (вселенная скана), топ: COIN spread=…%`.

### Scanner v1.7.0 (2026-06-28)

- **Кэширование списка торгуемых инструментов — снижение нагрузки на API.** Валидация листинга (v1.6.9) тянула `exchangeInfo`/`instruments` каждый цикл скана (~4 запроса/час = ~96/день). Теперь список кэшируется:
  - **Первичная загрузка** — один раз при первом цикле скана после старта бота (`EnsureTradableCacheLoadedAsync`).
  - **Плановое обновление** — по расписанию `Tradable Refresh Times (UTC)` (по умолчанию `00:45, 08:45, 16:45` — за 15 мин до funding-сеттлментов). Фоновая задача, не блокирует poll. Итого ~3 обновления × 4 биржи = **~12 запросов/день** вместо ~96.
  - **Очистка при новом старте** — кэш живёт в экземпляре бота: при перезапуске создаётся пустым; явный `Clear()` в `DeleteBot`.
  - **keep-last-good / fail-open** — если по бирже список получить не удалось, остаётся предыдущий удачный набор; funding-валидация для неё временно не применяется, сигналы не теряются.
  - Параметры: `Tradable Refresh Times (UTC)` (Advanced). Реализация: `TradableInstrumentsCache`; `FundingRestFetcher.FetchAllExchangesAsync` принимает готовый снимок кэша (`tradableByExchange`), on-demand fetch остаётся фолбэком.

### Scanner v1.6.9 (2026-06-28)

- **Отсев делистнутых / не торгуемых инструментов до экспорта в CSV.** Раньше сканер мог сформировать пару с биржевой ногой, которой по факту нет (напр. `LRC binance/bybit`: Binance делистил LRCUSDT-перп 2026-03-24, но `premiumIndex` ещё отдавал stale mark price → пара уходила в CSV → executor каждую сессию писал `❌ Монета LRC не найдена на Screener (binance)` и слал Error в Telegram).
  - **Фикс:** перед запросом funding сканер один раз за цикл подтягивает список **реально торгуемых** USDT-перпов биржи и сравнивает с ним каждый символ:
    - Binance — `GET /fapi/v1/exchangeInfo`, `status=TRADING` + `contractType=PERPETUAL` + `quoteAsset=USDT`;
    - Bybit — `GET /v5/market/instruments-info?category=linear` (с пагинацией по cursor), `status=Trading` + `quoteCoin=USDT`;
    - OKX — `GET /api/v5/public/instruments?instType=SWAP`, `state=live` + `settleCcy=USDT`;
    - Bitget — `GET /api/v2/mix/market/contracts?productType=USDT-FUTURES`, `symbolStatus=normal`.
  - Символы, которых нет в списке торгуемых, **не запрашиваются** (экономия REST-запросов) и не попадают в метрики/CSV. В лог добавлено `… N отсеяно (не торгуется)`.
  - **Fail-open:** если список инструментов биржи получить не удалось (сбой endpoint) — фильтр для этой биржи не применяется, чтобы временный сбой не обнулил все сигналы.
  - Переключатель: параметр `Validate Tradable Instruments` (вкладка Advanced, по умолчанию `true`).

### Executor v1.6.7 (2026-06-28)

- **Устранён флуд ошибок таблицы `Object reference not set to an instance of an object` (524 шт/сессию) и `Index was out of range` в таблице Signal Carry Pairs.**
  - **Корневая причина:** `DataGridView` с `AutoSizeRowsMode = AllCellsExceptHeaders` пересчитывает высоту строк на каждый `Rows.Clear()`/`Rows.Add()`. Во время промежуточного состояния (строки/колонки в движении) этот авторазмер роняет грид то `Index out of range`, то NRE. Лок-снимок из v1.6.6 убрал гонку перечисления — но тем самым «снял маску»: код стал стабильно доходить до `Rows.Add`, где и срабатывал авторазмер, → NRE на каждом обновлении.
  - **Фикс:** на время перестроения таблицы авторазмер строк выключается (`AutoSizeRowsMode.None`) + `SuspendLayout`, после — восстанавливается одним проходом по уже согласованному состоянию (колонок 11, у каждой строки 11 ячеек). Применено к обеим таблицам — Signal Carry Pairs и Coin Connect.
  - Дополнительно в `UpdatePairsTable`: локальная копия ссылки на грид (защита от гонки с `DisposeUi`), проверка `_shared.IsDisposed`, реентранси-гард `_pairsTableUpdateRunning`, `BeginInvoke` вместо `Invoke`, null-guard для пар и строковых полей. Логика/расчёты не изменены.

### Executor v1.6.6 (2026-06-28)

- **Исправлена ошибка таблицы `Index was out of range. Must be non-negative and less than the size of the collection (Parameter 'index')`** в Telegram-логе при обновлении вкладки Signal Carry Pairs.
  - **Симптом (лог 28.06):** периодические `__v134 FundingSignalCarryTradeBot Ошибка таблицы: Index was out of range...` — косметика (на торговлю не влияла), но засоряла лог/уведомления.
  - **Причина:** `UpdatePairsTable` (UI-поток) перечислял `_shared.TradePairs` без синхронизации, пока поток бота параллельно мутировал список (`Clear()`/`AddRange()` при загрузке нового CSV). Конкурентная модификация `List<T>` во время перечисления роняла индексатор.
  - **Фикс:** снимок активных пар берётся под общим локом `_bot.Sync` (тем же, что используют все писатели), строки таблицы строятся из снимка. Таблица Connect уже была защищена снапшот-хелперами. Логика/расчёты не изменены.

### Executor v1.6.5 (2026-06-28)

- **Исправлено ложное перманентное исключение монеты, когда биржа ещё не догрузила список инструментов.** Из-за этого `short`-нога «умирала» на весь сеанс и каждое окно входа падало по «нога не ready» — за день 0 сделок.
  - **Симптом (лог 28.06):** после перезапуска OsEngine в 6:16 OKX отдал лишь начало алфавита (`0G…ACH`), `available.Count > 0`, LAB там ещё не было → `⏭️ LAB на okx: добавлена в список исключений до перезапуска`. Далее каждое окно 07:00 → `⚠️ LAB: нога не ready (long bybit=True, short okx=False)`.
  - **Причина:** `TryConnectCoinOnScreener` исключал монету навсегда при `available.Count > 0`, не отличая «биржа догружает список» от «монеты реально нет». Список инструментов после старта/реконнекта приходит частями (по алфавиту).
  - **Фикс:** монету исключаем только если список инструментов скринера реально загружен (`available.Count >= 50` — major-биржи листят сотни перпов). Если вкладок мало — скринер ещё грузится: не исключаем и не шумим Error, отдаём в pending-retry (у него есть бэкстоп-таймаут 10 мин). Подключение происходит, как только список доходит до нужной монеты.
  - Реализация: `TryConnectCoinOnScreener`, константа `LoadedScreenerMinTabs`. Логика входа/выхода и расчёты не изменены.

### Scanner v1.6.8 (2026-06-28)

- **Убрана графическая визуализация баланса (бар-графики) из отчётов и сводок.** Блок «📊 Визуализация изменений» с барами 🟦/🟩/🟥 («было/стало») удалён из подробного отчёта, бар под ИТОГО — из краткого.
- Вместо баров — только индикатор изменения рядом с дельтой: 🟢 баланс вырос, 🔴 баланс упал, 🔵 без изменений (раньше «без изменений» был ⚪).
- Удалён неиспользуемый код визуализации: `AppendBarLegend`, `AppendChangeBars`, `ComputeNowCells`, `BuildBar` и константы баров. Расчёт сумм/процентов и «было → стало» не изменены.

### Scanner v1.6.7 (2026-06-28)

- **Повторно исправлено расхождение баланса в отчёте час-к-часу («потерял деньги»).** Live-сводка корректна (4 биржи ~$100, итого $401), а отчёт час-к-часу показывал «BitGet было $0.00», «Bybit стало $0.00» и заниженный TOTAL ~$300.
  - **Причина:** `CollectLive` добавляет биржу в слепок даже когда она в статусе `Connect`, но портфель ещё не прогружен (баланс `0`). Метрика полноты `CountConnectedExchanges` считала такую нулевую биржу подключённой, поэтому когда биржа реально прогружалась позже в том же часе, число бирж не росло (`4 ≤ 4`) и дополнение слепка **пропускалось** — нулевое значение фиксировалось навсегда.
  - **Фикс 1 — метрика полноты по деньгам:** `CountConnectedExchanges` считает только биржи с **положительным** балансом. Теперь `0 → положительное` увеличивает счёт и запускает дополнение слепка.
  - **Фикс 2 — слияние «лучшее за час по каждой бирже»:** `UpsertSnapshot` сливает с уже записанным слотом по каждой бирже: свежее положительное значение замещает старое, а `0` (биржа не прогрузилась/реконнект) НЕ затирает ранее снятый положительный баланс. TOTAL пересчитывается из слитых значений. Строки других слотов не трогаются.
  - Реализация: `BalanceSnapshotStore.UpsertSnapshot`, `CountConnectedExchanges`. Историю CSV не правим — исправление действует на новые слепки.

### Scanner v1.6.6 (2026-06-27)

- **Исправлено расхождение отчёта час-к-часу с реальным балансом.** Live-сводка показывала $300 (4 биржи), а отчёт час-к-часу — $100 (только OKX).
  - **Причина:** ЧАСТИЧНЫЙ слепок. Снимок брался один раз в `HH:00`; если к этому моменту успела подняться лишь часть бирж (после старта/реконнекта), в CSV фиксировался заниженный итог, и до следующего часа он не обновлялся.
  - **Решение — «лучший слепок за час»:** снимок пишется, как только наступила минута снятия, и **дополняется** в течение часа по мере подключения остальных бирж. Обновление срабатывает, когда число подключённых бирж в слепке выросло.
  - **Без дублей в CSV:** `BalanceSnapshotStore.UpsertSnapshot` перезаписывает строки того же слота (timestamp), а не добавляет новые. На рестарте текущий час самовосстанавливается (первый снимок часа перезаписывает прежний частичный).
  - Реализация: `BalanceSnapshotStore.UpsertSnapshot`, `TryUpdateBalanceSnapshot`, `CountConnectedExchanges`.

### Scanner v1.6.5 (2026-06-27)

- **Исправлен повторный ложный «стало $0.00 (-100%)»** в Balance Report (отчёт час-к-часу), хотя на счетах реально были деньги (~$300).
  - **Причина:** критерий «годности» слепка проверял лишь наличие *ключа* биржи. После старта/реконнекта сервер бывает в статусе `Connect`, но портфели ещё не прогружены (баланс `0`). Такой нулевой слепок (`BinanceFutures=0, BitGet=0, OKX=0`, `TOTAL=0`) проходил проверку `v1.6.2`, записывался в CSV и становился «текущим» → ложное обнуление «стало».
  - **Фикс критерия:** `BalanceSnapshot.HasExchangeData → HasFunds` — слепок осмыслен ТОЛЬКО если есть хотя бы одна биржа с **положительным** балансом. Нулевые слепки не пишутся в CSV (`SaveBalanceSnapshot`) и игнорируются при построении отчёта (`BalanceReportBuilder.Build`).
  - **Защита по бирже:** «было > 0 → стало ровно 0» трактуется как недоступность биржи в момент снимка (реконнект), показывается «н/д» вместо «-100%».
- **Уменьшены вертикальные промежутки** между блоками отчёта: убраны пустые строки-разделители в визуализации баров (детальный отчёт) и в кратком отчёте — блоки идут компактно, разделяясь только заголовком.
- Реализация: `BalanceReportSupport.cs`, `FundingShortListSignalCarryTradeBot.SaveBalanceSnapshot`; funding-сканер и исполнение не затронуты.

### Scanner v1.6.4 (2026-06-27)

- **Пагинация таблицы CoinGlass.** Таблица FrArbitrage отдаёт по 20 монет на страницу; парсер проходит страницы Ant Design pagination и сохраняет порядок CoinGlass (иерархия PNL). Исправлено: `SLX`, `AMAT`, `POWR` и другие топовые монеты не попадали в shortlist/CSV.
- **Топ-N по PNL.** По умолчанию берётся **топ-30** монет (`Shortlist Size (top by PNL, 0 = all)` = 30); при `TopN>0` пагинация останавливается, как только набрано нужное число — не обходит все ~24 страницы. `0` = весь список. Экспорт всех пар из shortlist в CSV (`Top Signals To Export = 0`).
- **Аудит памяти.** Парсер использует `EvaluateAsync<string[]>` вместо `QuerySelectorAllAsync` — без накопления `IElementHandle` в driver-процессе; `browser` освобождается через `await using`. В `PlaywrightBootstrap.IsChromiumAvailableAsync` `playwright` освобождается в `finally` (устранена утечка driver-процесса при сбое запуска браузера).
- Реализация: `CoinGlassPlaywrightScraper.CollectAllRowKeysAsync` (пагинация + ранняя остановка по TopN), `ParseRowKeys` сохраняет порядок первого появления.

### Scanner v1.6.3 (2026-06-27)

- **Снято ограничение на количество монет** — сканер использует **полный список** монет со страницы CoinGlass FrArbitrage, а не топ-N.
  - **Парсер** (`CoinGlassPlaywrightScraper.ParseRowKeys`): при `TopN <= 0` берутся все строки `tr[data-row-key]` (дефолт `CoinGlassScrapeOptions.TopN = 0`).
  - **Shortlist-клиент** (`CoinGlassShortlistClient`): убран внутренний кап `.Take(100)`; дефолт `TopN = 0`.
  - **Формирование shortlist** (`FundingShortlistBuilder.BuildShortlist`): при `ShortlistSize <= 0` возвращается весь список без обрезки.
  - **Экспорт пар:** `Top Signals To Export = 0` экспортирует все пары без лимита.
  - **Параметры UI:** «Shortlist Size (0 = all)» и «Top Signals To Export (0 = all)» по умолчанию `0` (без ограничения); значение `>0` по-прежнему задаёт жёсткий лимит.
  - Реализация: `CoinGlassPlaywrightScraper.cs`, `CoinGlassShortlistClient.cs`, `FundingSignalsService.cs`, `FundingShortListSignalCarryTradeBot.cs`; ядро OsEngine не модифицируется.

### Scanner v1.6.2 (2026-06-27)

- **Исправлена ошибка отображения баланса** в отчёте «час-к-часу» (ложное «стало $0.00 (-100%)»).
  - **Причина:** при кратком отключении бирж в момент ежечасного снимка (HH:00) `CollectLive` не находил подключённых серверов и в CSV писался «пустой» слепок (только `TOTAL=0`, без бирж). Такой слепок становился «текущим» в сравнении и обнулял колонку «стало».
  - **Запись:** пустой слепок больше не сохраняется; `_lastBalanceSnapshotUtc` не обновляется → снимок повторяется на следующем тике, пока биржи не подключатся (self-heal в пределах часа).
  - **Построение отчёта:** `BalanceReportBuilder.Build` игнорирует пустые слепки (новое свойство `BalanceSnapshot.HasExchangeData`), поэтому уже записанные «битые» строки не используются.
  - Реализация: `BalanceReportSupport.cs`, `FundingShortListSignalCarryTradeBot.SaveBalanceSnapshot`; funding-сканер и исполнение не затронуты.

### Scanner v1.5.5 (2026-06-27)

- **Визуализация изменений «было/стало» в отчёте по балансу.** В отчёты со сравнением (Текущий/Обзор) добавлен бар-график из emoji, корректно отображающийся в Telegram:
  - 🟦 **было** — опорная длина = 100% (10 ячеек);
  - 🟩 **стало ↑** — рост баланса (бар длиннее), 🟥 **стало ↓** — снижение (бар короче);
  - длина цветного бара пропорциональна `стало/было` (кап 30 ячеек при кратном росте; ненулевой остаток виден минимум одной ячейкой).
- В «кратко» бар строится для ИТОГО; в «подробно» — легенда + бар на каждую биржу и ИТОГО. Live-отчёт без истории баров не содержит.
- Реализация: `BalanceReportBuilder.AppendChangeBars/BuildBar/ComputeNowCells` (`BalanceReportSupport.cs`); funding-сканер и исполнение не затронуты.

### Scanner v1.5.4 (2026-06-26)

- **Кнопки Telegram теперь всегда отвечают.** Раньше нажатие кнопки при пустой истории CSV не давало ответа (ошибка уходила только в `System`-лог и не зеркалилась во второй бот).
  - **Мгновенный ack** в тот же бот: «⏳ <Отчёт>: готовлю отчёт…».
  - **Live-фоллбэк:** если в CSV ещё нет двух слепков для дельт, отправляется отчёт по **текущим балансам «сейчас»** (`BalanceSnapshotCollector.CollectLive` → `ServerMaster.GetServers()`), с пометкой что сравнение с историей недоступно.
  - Ошибки доставляются во второй бот (а не только в лог).
  - Работает **без накопленной истории и без Balance Report Regime** — достаточно подключённых бирж в OsEngine.
- Реализация: `BalanceReportBuilder.BuildLiveCurrent(...)`, обновлён `SendBalanceReportAsync` (ветка ошибки → live), `OnSecondaryTelegramCommand` (ack).

### Scanner v1.5.3 (2026-06-26)

- **Меню команд во втором Telegram-боте.** Дополнительный бот (токен из вкладки «Telegram (доп.)») при старте автоматически регистрирует меню команд (`setMyCommands`) и показывает reply-клавиатуру:
  - `/command1` — Отчёт кратко → `CurrentBrief`
  - `/command2` — Отчёт подробно → `CurrentDetailed`
  - `/command3` — Сводка кратко → `OverviewBrief`
  - `/command4` — Сводка подробно → `OverviewDetailed`
  - `/command5` — Показать позиции → live-отчёт по биржам/позициям (v1.8.4)
- Приём команд — отдельный фоновый поток `getUpdates` (long-poll). Принимаются и слэш-команды, и нажатия кнопок (по тексту). Команда запускает `SendBalanceReportAsync(kind)`.
- Команды работают **только на дополнительном боте** (ядро `ServerTelegram` OsEngine не модифицируется). Нельзя использовать тот же токен, что и у основного бота OsEngine — будет конфликт `getUpdates` (409).
- Реализация в `SecondaryTelegramNotifier` (`FundingSignalCarryTradeSupport.cs`): `ConfigureCommands`, `CommandReceived`, `setMyCommands`, reply-клавиатура.

### Scanner v1.5.2 (2026-06-26)

- **Дополнительный (второй) Telegram-канал из UI.** Новая вкладка параметров **«Telegram (доп.)»**: `Доп. Telegram вкл.`, `Доп. Telegram Bot Token`, `Доп. Telegram Chat Id`, `Доп. Telegram уровень` (`User` / `User+Error` / `User+System+Error`).
- Работает **независимо** от основного бота OsEngine (`Engine\telegramSet.txt`): свой bot-token и chat id, отдельный фоновый поток отправки. Основной токен по-прежнему настраивается в OsEngine, дополнительный — прямо в роботе.
- Balance Report и логи (по выбранному уровню) дублируются во второй бот. Сообщения уходят plain text (без MarkdownV2), чтобы спецсимволы не ломали доставку; длинные режутся на части ≤3900.
- Реализация в общем классе `SecondaryTelegramNotifier` (`FundingSignalCarryTradeSupport.cs`); ядро OsEngine не модифицируется.

### Scanner v1.5.1 (2026-06-26)

- **Balance Report UI в стиле OsEngine:** вкладка оформлена в фирменной тёмной теме — фон `#111217`, кнопки `#151a1e` со светлым текстом, оранжевый акцент `#FF5500` на hover (рамка + текст) и press (заливка); заголовок «ОТЧЁТЫ ПО БАЛАНСУ» + подпись-описание.
- Палитра взята из `DataGridFactory` OsEngine; ядро/`ServerTelegram` не модифицируются.
- Корректная отписка от событий кнопок (`MouseEnter/Leave`, `EnabledChanged`, `Click`) в `DisposeBalanceReportUi`.

### Scanner v1.5.0 (2026-06-25)

- **Balance Report:** новый модуль отчётов по балансам подключённых бирж OsEngine (см. раздел «Модуль Balance Report»).
- Ежечасный слепок балансов (`HH:00 UTC`) в CSV через `ServerMaster.GetServers()` / `IServer.Portfolios`.
- 4 отчёта (текущий/обзор × кратко/подробно) с Δ$ и Δ% (час-к-часу / день-ко-дню), строятся из CSV-слепков.
- Ручной запуск — 4 кнопки на WinForms-вкладке **Balance Report** (без правки ядра OsEngine/`ServerTelegram`).
- Авто-отправка «Текущий кратко» (`HH:01 UTC`) и «Обзор кратко» (`00:02 UTC`) в Telegram через `LogMessageType.User`.
- Poll-таймер бота теперь запускается, если активен сканер **или** модуль балансов; funding-логика не изменена.
- Реализация вынесена в `BalanceReportSupport.cs`.

### Scanner v1.4.2 (2026-06-25)

- **Top Signals To Export = 20** (было 10) — больше уникальных монет в CSV, чтобы в funding-окно попадало несколько монет.

### Executor v1.6.4 (2026-06-28)

**Лечение «нога не ready»: за окно открывалась ~1 монета из 24.**

- **Анализ.** Нога «ready» = у вкладки монеты создан candle-series (`ConnectorCandles.IsConnected` → `_mySeries != null`) + сервер подключён (`IsReadyToTrade`). Глубокая история/стакан НЕ требуются. Узкое место — массовое включение `EventsIsOn` на ~50 инструментах (4 биржи × ~27 монет): каждый запускает rate-limited REST-загрузку серии, и к окну входа (5–10 мин) большинство ног не успевают подняться. Усугубляет churn: top-30 по PNL меняется каждый час. Дополнительно `GetAllowedSignalTabs` бесконечно пере-добавлял все «уже подключённые» вкладки → набор подключений рос неограниченно.
- **Логика капитала.** При `Volume=100$/нога` и `Max Portfolio Exposure 70%` от ~$300 бот физически открывает 1–2 пары за окно — держать «тёплыми» все 24 монеты не нужно и вредно.
- **Фикс.** Новый параметр **`Max Warm Coins (0=all)`** (по умолчанию `8`): прогреваются только топ-N монет. При активном лимите отключено бесконечное пере-добавление подключённых вкладок — вкладки вне топ-N отключаются, освобождая пропускную способность коннекторов для приоритетных монет. Так лучшие монеты надёжно `ready` к окну и открываются именно они, а не случайная одна.
- **Липкий прогрев (без churn между .csv).** Часть монет повторяется из почасового списка в список — их нет смысла отключать и заново подписывать. Набор «тёплых» делаем липким: ранжирование = окно ближайшего funding (корзины по 5 мин) → уже прогретые монеты вперёд → больший funding-спред. Монеты, перешедшие из прошлого `.csv` и оставшиеся активными, переносятся без переподключения; новыми добиваем только свободные слоты до лимита. В лог пишем, сколько монет перенесено без переподключения.
- **Прогрев в «мёртвом» окне часа.** Позиции закрываются ~:10, новый `.csv` появляется ~:35 — между ними бот в `Idle/Cooldown`, нагрузки нет, всё отключалось и потом подключалось с нуля. Теперь снимок последнего списка (`WarmCarryoverPairs`) переживает очистку `TradePairs`, и в простое прогреваются монеты из старого списка (тем же лимитом/липкостью). К моменту нового `.csv` пересекающиеся монеты уже подписаны и `ready` к окну входа. Включается только при `Regime=On` и при отсутствии открытых позиций.
- Реализация: `SelectWarmPairs`/`FundingWindowBucket`/`IsPairWarm`/`AddIdlePrewarmTabs` в `FundingSignalConnectionManager`, `WarmCarryoverPairs` в shared-state, параметр `_maxWarmCoins`. Логика входа/выхода, расчёт PNL и приоритетов не изменены.

### Executor v1.6.3 (2026-06-28)

**Самовосстановление poll-цикла + heartbeat (после инцидента «бот не торгует, сделок нет»).**

- **Диагностика инцидента 28.06.** Торговый цикл `v134` замолчал в `02:36` и 1.5 ч не входил/не выходил → пропущены funding-окна. Снят срез потоков (`dotnet-stack`) и полный дамп памяти (`dotnet-dump` + SOS): процесс и все коннекторы (Binance/Bybit/OKX/BitGet) живы; `_regime="On"`, `IsDisposed=False`, poll-таймер армирован (`_canceled=False`, `_callbacksRunning=0`), лок `_pollSync` свободен, исключений нет. Вывод: тик `System.Threading.Timer` перестал выполнять полезную работу (редкий сбой выполнения колбэка), а не ошибка в логике входа.
- **Защита от «тихой остановки».** Добавлена метка живости `_lastPollWorkUtc` (обновляется по завершении каждого успешного тика) и пересоздание poll-таймера (`RestartPollTimer`, без сброса подключений/состояния), если цикл при `Regime=On` молчит дольше `PollStuckThreshold` (3 мин).
- **Два независимых сторожа** запускают восстановление: отдельный `heartbeat`-таймер (раз в 5 мин, живёт всё время работы бота) и обработчик свечей `HandleCandle` (управляется рыночными данными от живых коннекторов — надёжен даже при сбое планировщика таймеров).
- **Heartbeat в лог даже при `Regime=Off`** («бот жив, торговля выключена») — тишина в журнале больше не двусмысленна.
- Реализация: `OnHeartbeatTick`, `MaybeRecoverStuckPoll`, `RestartPollTimer`, `_lastPollWorkUtc`/`_lastPollRecoveryUtc`, `_heartbeatTimer`; логика входа/выхода и расчёты не затронуты.

### Executor v1.6.1 (2026-06-27)

**Аудит утечек памяти + устранение медленного роста за длинную сессию (24/7).**

- **Троттл-словари с ключами по номеру позиции/бирже** (`_lastOrphanSweepClose`, `_lastForceCloseAttempt`, `_lastCloseWarn`) ранее накапливали записи по постоянно растущим номерам позиций и не очищались. Добавлен `PruneThrottleMaps` (удаление записей старше 10 мин), вызывается раз в 60 c в `SweepOrphans`.
- **Лог-троттлеры по монете** (`_lastEntryWaitLog`, `_lastCloseIncompleteLog`) теперь очищаются при завершении цикла (`TryCompleteSignalCycle`) и в `DeleteBot`.
- Аудит подтвердил отсутствие утечек: все `+=` имеют парные `-=`, таймеры/`FileSystemWatcher`/`CancellationTokenSource` корректно `Dispose`, фоновые потоки второго Telegram — `IsBackground` + флаг `_disposed` + один переиспользуемый `HttpClient`, WinForms UI освобождается в `DisposeUi`/`DisposeBalanceReportUi`, кэши funding/вкладок подрезаются `TrimFundingCaches`.

### Executor v1.6.0 (2026-06-27)

**Фикс осиротевших ног и незакрытых позиций** (по анализу логов v134 за 26.06 — короткая нога `LABUSDT.P` на bybit зависала в бесконечном «закрытие не завершено» из-за `IsConnected=false`, накапливая сирот по одной в час).

- **A. Надёжное и ограниченное по времени закрытие.** При `IsConnected=false` (нет серии свечей у ноги) вкладка форс-переподключается; если закрытие застряло **≥3 мин** — форс-закрытие по рынку (`CloseAtMarket`) несмотря на статус, с троттлингом попыток **30 сек** и одноразовым **ORPHAN-алертом** в Telegram. Закрытие ищет позиции по **всем** вкладкам скринеров (даже отключённым), строго по комментарию/номеру.
- **B. Дедупликация пар по монете при загрузке CSV.** Одна монета → одна пара (максимальный `|funding spread|`, при равенстве — наименьшее расхождение времени фандинга ног). Устраняет несколько коротких ног на общей вкладке (в CSV были `AGLD×3`, `LSK×2`, `WAXP×2`, `US×2`).
- **C. Усиленная защита от сирот.** `HasOpenCarryLegs` сканирует все вкладки скринеров — сирота на отключённой вкладке больше не «невидима» и не разблокирует reload нового CSV.
- **D. Сканер сирот (self-heal, раз в 60 сек).** Закрывает carry-позиции, не принадлежащие ни одной активной паре (остаются после reload/очистки состояния), с переподключением и алертом.
- **E. Корректность paper-режима.** «Виртуальное» закрытие — только когда реальных позиций на вкладках нет; иначе закрытие по-настоящему (эмулятор/боевой коннектор).
- **F. Троттлинг логов** «вход ждёт funding» и «закрытие не завершено» (раз в минуту на монету) — журнал больше не засоряется десятками тысяч повторов.
- **G. Sanity по расхождению settlement ног** — дедупликация предпочитает пары с выровненным временем фандинга.

### Executor v1.5.9 (2026-06-26)

- **Дополнительный (второй) Telegram-канал из UI.** Новая вкладка параметров **«Telegram (доп.)»**: `Доп. Telegram вкл.`, `Доп. Telegram Bot Token`, `Доп. Telegram Chat Id`, `Доп. Telegram уровень` (`User` / `User+Error` / `User+System+Error`).
- Работает **независимо** от основного бота OsEngine (`Engine\telegramSet.txt`): свой bot-token и chat id, отдельный фоновый поток отправки. Основной токен — в OsEngine, дополнительный — прямо в роботе.
- Снапшоты сделок (`SendUserLog`) и логи (по выбранному уровню) дублируются во второй бот. Plain text без MarkdownV2; длинные сообщения режутся на части ≤3900.
- Общий класс `SecondaryTelegramNotifier` (`FundingSignalCarryTradeSupport.cs`), используется и сканером, и executor'ом; ядро OsEngine не модифицируется.

### Executor v1.5.8 (2026-06-26)

- **UI-вкладки в фирменном стиле OsEngine.** Вкладки `Coin Connect` и `Signal Carry Pairs` оформлены в палитре движка (взято из `DataGridFactory` / сканера v140):
  - фон панели `#111217`, кнопки `#151a1e`, рамки `#353943`, текст `#EEEFFF` / серый `#9A9C9E`, акцент оранжевый `#FF5500`;
  - **шапка вкладки** — оранжевый жирный заголовок + серое описание;
  - **кнопка «Обновить»** на каждой вкладке: `FlatStyle.Flat`, тёмный фон, светлый текст с левым выравниванием, курсор-рука; hover — оранжевая рамка и текст; press — оранжевая заливка; при `Disabled` — приглушённые цвета;
  - тёмные цвета строк таблицы пар (открытая позиция — тёмно-зелёная, статус-строка — оранжевый акцент) вместо прежних светлых.

### Executor v1.5.7 (2026-06-26)

- **Watchdog-heartbeat.** В конце каждого poll-tick, но не чаще **1 раза в 5 мин**, пишется строка `💓 watchdog HH:mm:ss UTC — жив, state=..., пар активно N (с позициями M); ближайший funding COIN в HH:mm UTC (через K мин)`.
- Назначение: **тихое зависание** poll-цикла видно сразу — если heartbeat перестал поступать, значит executor встал (а не «просто нет окон»). Помогает отделить «завис» от «нет подходящих монат».

### Executor v1.5.6 (2026-06-25)

- **Гарантированно уникальный `UniqueComment`.** Раньше комментарий строился из `created_at` CSV (`COIN_yyyyMMdd_HHmmss`) при загрузке — при повторном открытии монеты с тем же `created_at` два цикла могли получить одинаковый `SignalTypeOpen`, что грозило путаницей при контроле/закрытии позиций.
- Теперь `CarryTradeUniqueComment.Build()` формирует `COIN_yyyyMMdd_HHmmssfff_SEQ` (момент входа до мс + монотонный счётчик процесса) и присваивается **в момент входа** (`FundingSignalTradeExecutor`), а не при загрузке CSV.
- Контроль и закрытие по-прежнему идут по `SignalTypeOpen == UniqueComment`, но теперь без риска коллизии. Формат проходит `CarryTradeSignalComment.IsCarryTradeOpenSignal`.

### Executor v1.5.5 (2026-06-25)

- **Фикс закрытия позиций.** Причина бага: при выходе нога искалась строго по `LongExIdx`/`ShortExIdx` из CSV; если эта вкладка была не `IsConnected` (или индекс указывал на дубликат/переставленную ногу), закрытие падало и в Telegram уходил спам `закрытие пропущено — … не подключена` каждые ~10 сек.
- Теперь `TryClosePair` закрывает по **фактическим** carry-позициям на вкладках (поиск по `UniqueComment` + номерам ног), а не по индексам CSV.
- **Очистка «зомби»-пар:** если живых carry-позиций пары нет ни на одной вкладке, состояние сбрасывается (`HasOpenPosition=false`) — устаревший дедлайн больше не крутится бесконечно (было видно `дедлайн 19:10` в 21:30).
- **Троттлинг алерта:** предупреждение о переподключении ноги пишется **1 раз в 2 минуты** на пару/биржу как `System` (не `Error`), без спама в Telegram.

### Executor v1.5.4 (2026-06-25)

- **Диагностика окна funding:** в конце каждого poll-тика с активным окном — сводка `📊 Окно funding HH:mm — уникальных монет в окне: N (...); открыто: M (...); отсеяно: K (монета: причина)`.
- Причины отсева берутся из `TryOpenSinglePair` (ready-биржи, coin-limit, PNL ниже минимума, priority, ордера не исполнены и т.д.).
- Сводка троттлится: пишется только при изменении состава окна/результата (без спама каждые 2 сек).

### Executor v1.5.3 (2026-06-25)

- **Защита снапшота от скрещённого стакана:** `CarryTradeBookSanity` определяет `bid > ask` (устаревший/битый тик); фантомный price-PnL клэмпится до стоимости спреда (никогда не плюс).
- Снапшот помечается `HasCrossedBook`; в Telegram добавляется предупреждение «инвертированный стакан», «Итоговый PNL»/ROI помечаются ⚠️ ненадёжно, ориентир — `PNL% модель бота` (funding + fees).
- Решение об открытии и так использует модель бота (`CalculatePairPnlPercent`), price-PnL — только справочно в снапшоте.

### Executor v1.5.2 (2026-06-25)

- **Per-pair funding:** каждая пара CSV открывается **только в своём** funding-окне (`NextFundingTimeLong/Short`); закрывается по **своему** `TargetFundingUtc` + Exit After Hour Minutes.
- Цикл CSV завершается, когда нет открытых ног и ни одна пара не ждёт своё funding-окно (пропущенные помечаются `FundingOpenWindowMissed`).
- `TryOpenSinglePair` / `TryCloseSinglePair`; coin-limit учитывает уже открытые пары при поочерёдном входе.

### Executor v1.5.1 (2026-06-25)

- **Открытые ноги:** `EnforceSelectiveConnection` не отключает вкладки с открытыми carry-позициями; `GetTabOrFind` для pinned legs; `EnsureOpenLegTabsConnected` перед закрытием; guard на `DisconnectCoinsForCurrentPairs`.

### Executor v1.5.0 (2026-06-25)

- **Priority Mode Best PNL:** сортировка пар по максимальному PNL%; порог `Max Open Priority Score` не применяется.
- **Coin Connect UI:** защита от реентрантного rebuild (coalesce); snapshot строк до обновления грида; `ConnectedTabs` под `lock`.
- **Память:** `UpdateConnectionsTable` игнорирует вызовы после `IsDisposed`; сброс pending-флагов в `DisposeUi`.

### Executor v1.4.9 (2026-06-25)

- **Priority Mode Best PNL** (вошло в v1.5.0 релиз).

### Executor v1.4.8 (2026-06-25)

- **Coin Connect UI** (вошло в v1.5.0 релиз).

### Executor v1.4.7 (2026-06-25)

- **Thread-safety:** snapshot `TradePairs` под `lock`; исправлен `InvalidOperationException: Collection was modified` при `OnScreenerNewTabCreated` / poll reload.
- **`ShouldTabBeConnectedForSignal`:** подключение новой вкладки без рекурсивного `FindTabForCoin` → `TryLoadTabs`.
- **`GetAllowedSignalTabs`:** только `TabCaches` + `ConnectedTabs`, без загрузки Screener во время перечисления.

### Executor v1.4.6 (2026-06-25)

- **CSV reload в WaitingFunding:** новый `created_at` → перезагрузка пар без открытых ног.
- **Stale cycle recovery:** все пары без входа ≥ `Stale Cycle Recovery (min)` (default 30) → `Idle`, сброс fingerprint, повторное чтение CSV.
- **Poll:** `CheckFundingCycle` перед `ProcessSignalFile` (recovery → reload в одном tick).
- **Тесты:** `SignalCycleRecoveryLogic_*`.

### Executor v1.4.5 (2026-06-24)

- **FundingChangedEvent:** подписка на `Connector.FundingChangedEvent` для подключённых вкладок; poll `RefreshFundingFromSignalPairs` — fallback.
- **Throttle:** per-tab на `HandleCandle` (5 с) и funding-события (2 с), `TabEventThrottle`.
- **User/Telegram время:** `CarryTradeSnapshotTime` — UTC/MSK в User-сообщениях (слепок PNL, EXECUTE).
- **Память:** `TrimTabThrottleCaches`, `UnwireAll` после цикла, `FundingTabSubscription` (connector-safe unsubscribe).
- **Тесты:** `TabEventThrottle_*`, `CarryTradeSnapshotTime_*`.

### Executor v1.4.4 (2026-06-24)

- **FundingChangedEvent:** подписка на `Connector.FundingChangedEvent` для подключённых вкладок; poll `RefreshFundingFromSignalPairs` — fallback.
- **Throttle:** per-tab на `HandleCandle` и funding-события (`TabEventThrottle`), не глобальный.
- **User/Telegram время:** `CarryTradeSnapshotTime.NormalizeUtc` + `FormatUserTimeLine` — всегда UTC/MSK в User-сообщениях (слепок PNL, EXECUTE).
- **Тесты:** `TabEventThrottle_*`, `CarryTradeSnapshotTime_*`.

### Executor v1.4.3 (2026-06-24)

- **NextFundingTime:** из `tab.Funding` OsEngine без требования `FundingIntervalHours`; poll `RefreshFundingFromSignalPairs`.
- **Pin:** `CarryTradeFundingTimeLogic` — время settlement не меняется в течение часа.
- **Вход:** settlement в ближайшие 60 мин (≥1 нога) + **Open At Minutes Before Funding** (default 5).
- **CSV:** без fallback `+8h` — без точного времени сделка не открывается.
- **Тесты:** pin funding time, `HasFundingSettlementInNearestHour`.

### Executor v1.4.2 (2026-06-24)

- **Telegram:** эмодзи в слепке PNL и `EXECUTE` (📈/📉, 🟢/🔴, 💰 и др.).
- **Биржи:** в сообщении — **Exchange Id** из настроек (BYBIT, OKX…), не имя вкладки Screener.
- **Время:** `время открытия` и `ближайший funding` в формате **UTC / MSK (+3)**.

### Executor v1.4.1 (2026-06-24)

- **Слепок PNL:** `CarryTradeOpenSnapshotBuilder` — расчёт long/short (funding, bid/ask, PNL round-trip, 4 комиссии) по объёму из UI.
- **Telegram:** `SendUserLog` / `LogMessageType.User` перед открытием каждой выбранной пары.
- **Тесты:** `CarryTradeOpenSnapshot_*`.

### Scanner v1.4.1 (2026-06-24)

- **Regime Off:** `StopPolling()` + `CancelActiveScan()` — отмена CoinGlass/REST через CTS, сброс state.
- **Regime On:** `StartPolling()`; при старте бота polling не запускается, пока Regime Off.

### Executor v1.4.0 (2026-06-24)

- **OpeningFail:** `FundingSignalPositionLifecycle` — подписка на `PositionOpeningFailEvent`, откат противоположной ноги по `UniqueComment` / номеру позиции.
- **Close:** все открытые позиции с тем же `SignalTypeOpen`, не только `PosLong`/`PosShort`; `CloseCarryTradePositions()` возвращает `bool`.
- **Цикл:** при failed close или остаточных carry-ногах не переход в `Idle`; повтор на следующем poll.
- **Лимит:** `ApplyOnePairPerSymbol` — не более одной пары на монету за цикл открытия (независимо от coin limits UI).
- **Блок CSV:** новый сигнал не загружается, пока `HasOpenCarryLegs()` на вкладках.
- **Тесты:** `ApplyOnePairPerSymbol`, `CarryTradeSignalComment`.

### v1.3.9 (2026-06-24)

- **Fix PnL:** `CarryTradePnlLogic` — funding из OsEngine нормализуется `/100` (коннекторы хранят rate×100); формула `-rate_long×ask + rate_short×bid`, как `FundingPnlCalculator`.
- **Hedge-only:** при Δ settlement ≥ tolerance в PnL только выплата long (`-rate_long×ask`), не ложный плюс от `+rate_long`.
- **Кэш:** `UpdateFundingFromOsEngine` пишет долю rate; CSV seed без изменений.
- **Тесты:** HYUNDAI/SKHYNIX регрессия (−6% / −10% → порядка ±0.1%), сверка с scanner.

### v1.3.8 (2026-06-24)

- **Regime Off:** временная отписка от `CandleFinishedEvent` — меньше CPU при простое.
- **Regime On:** повторная подписка на свечи вместе с мониторингом CSV.

### v1.3.7 (2026-06-24)

- **Open Filters:** Priority Mode Off / Score / Tier; Max Open Priority Score; Per Exchange / Global Coin Mode (жадный отбор после сортировки).
- **Score 0–15:** PNL (0–5) + spread ног (0–5) + ликвидность стакана (0 или 15); плохой стакан не проходит порог < 6.
- **Tier:** A/B/C как альтернатива Score без смены архитектуры.
- **Логи:** priority breakdown, отсев по порогу/coin-limit, итоговая очередь (Enable Debug Logs).
- **Тесты:** `CarryTradeOpenPriorityTests` — score, tier, liquidity, greedy coin limits.

### v1.3.6 (2026-06-24)

- **GetVolume:** эталонная реализация OsEngine (Lot, DecimalsVolume, Deposit percent + Asset in portfolio, Moex PriceStepCost).
- **Fix:** восстановлен `if (volume <= 0)` перед расчётом PNL — устраняет ложный `volume=0` при Volume=1000.

### v1.3.5 (2026-06-23)

- **Coin Connect UI:** таблица показывает только монеты из CSV и вкладки с `EventsIsOn=true`; инкрементальное обновление отключено — устраняет `rowIndex` / `Index out of range` при 800+ инструментах на Screener.

### v1.3.4 (2026-06-23)

- **Вход:** `Max Minutes Before Funding` (default 60) — открытие при `0 < minutesToFunding ≤ N`, не по фиксированной минуте часа.
- **PnL:** `Funding Leg Tolerance (min)` (default 60) — short leg не вычитается при расхождении settlement; лог `short leg funding ignored in PnL`.
- **Выход:** дедлайн от **фактического** `TargetFundingUtc`, не от :00 UTC.
- **FundingDataTester:** Signals Path + приоритет монет из CSV; summary valid/invalid.
- **Тест:** `FundingNextFundingTimeVerificationTests` — REST 4 бирж, NextFundingTime ≠ 1970.

### v1.4.0 / v1.3.3 (2026-06-23)

- **Scanner:** удалены PnL/liquidity/spread-фильтры, BestSignalPerSymbol, Require Positive PNL, Min Net Profit; экспорт всех пар через `GenerateExportSignals`, лимит только **Top Signals To Export**.
- **Executor:** `CarryTradeLegResolver` — long на низком funding / short на высоком по live `tab.Funding` перед расчётом PnL и входом.

### v1.3.2 (2026-06-23)

- **Fix:** per-leg ready — `IsLegReady` по конкретной монете на бирже (не `FirstOrDefault` на Screener).
- **Fix:** атомарное открытие live — сначала long, short только после успеха long; откат long при fail short.
- **Fix:** вход запрещён при `ask/bid=0` — нет ложного PnL из CSV и частичных ног (как LAYER 07:59:38).
- **Fix:** закрытие orphan-ног (`PosLong`/`PosShort` без `HasOpenPosition`).

### v1.3.1 (2026-06-23)

- **Отладка входа:** явные логи при пропуске открытия после PNL-фильтра (вкладка не найдена, volume=0, balance/exposure, fail ордера).
- **Итог попытки:** `N пар прошли PNL, но ни одна не открылась` / `Открыто X/N пар`.
- **Enable Debug Logs:** детали до PnL (ready, funding, volume, PnL из CSV при bid/ask=0).

### v1.3.0 (2026-06-23)

- **Архитектура:** разделение executor на `FundingSignalConnectionManager`, `FundingSignalCarryTradeUi`, `FundingSignalTradeExecutor`; общее состояние — `FundingSignalBotSharedState`.
- **Модель:** `CarryTradePair` перенесён в `FundingSignalCarryTradeSupport.cs` (executor не зависит от `DynamicCarryTradeBot`).
- **Поведение:** без изменений контракта CSV, тайминга, selective connect, двойного фильтра PnL (scanner vs executor).

### v1.2.9 (2026-06-23)

- **Память:** `ReleaseMonitoringResources()` при `Regime=Off` — Disconnect, очистка пар/funding/pending.
- **Память:** `TrimTabCaches()` вместе с `TrimFundingCaches()` — снятие ссылок на неактивные вкладки.
- **Память:** `ClearUiGridRows()` при `DeleteBot` — освобождение `DataGridViewRow.Tag` → `BotTabSimple`.

### v1.2.8 (2026-06-23)

- **Fix:** `UpdateReadyStatus()` в poll перед входом; проверка ready по ногам long/short.
- **Fix:** `_positionsOpened = true` только если хотя бы одна позиция открыта; иначе retry на poll.
- **Fix:** выход после funding (`:00` следующего часа + `Exit After Hour`), без open+close в одном tick.

### v1.3.1 / v1.2.7 (2026-06-23)

- **Scanner:** `Scan At Hour Minute` — скан в **:35 UTC** каждый час (вместо интервала в минутах).
- **Executor:** `Entry At Hour Minute` — вход в **:45 UTC** (вместо «за N мин до funding»).
- **Executor:** `Exit After Hour (min)` — диапазон **10–15**, default **10**.
- **Документация:** `DynamicCarryTradeBot.cs` — не эталон кода; executor редактируемый.

---

## Файлы проекта

```
CustomBots/
├── FundingShortListSignalCarryTradeBot.cs   # Scanner (CoinGlass + REST) + Balance Report
├── BalanceReportSupport.cs                  # Слепки балансов бирж, CSV, отчёты
├── FundingSignalCarryTradeBot.cs            # Executor — оркестрация (выход по времени)
├── FundingSignalCarryTradePNLBot.cs         # Executor-наследник — PNL gate + armed + settlement-отчёт
├── FundingSignalPredictiveCarryTradeBot.cs  # Paper sibling — predictive entry + PNL exit
├── FundingSignalConnectionManager.cs        # Connect, caches, funding
├── FundingSignalCarryTradeUi.cs             # WinForms UI
├── FundingSignalTradeExecutor.cs            # Open/close/PnL
├── FundingSignalPositionLifecycle.cs        # OpeningFail, close by comment, orphan guard
├── FundingSignalBotSharedState.cs           # Общее состояние executor
├── FundingSignalCarryTradeSupport.cs        # CSV parser, timing, CarryTradePair
├── DynamicCarryTradeBot.cs                  # Legacy-монолит (не эталон; только отладка)
├── FundingSignals/
│   ├── FundingSignalsService.cs
│   ├── FundingRestFetcher.cs
│   ├── ExchangeMarketMetricsFetcher.cs
│   ├── OiSnapshotStore.cs
│   ├── CoinGlassPlaywrightScraper.cs
│   ├── CoinGlassShortlistClient.cs
│   └── PlaywrightBootstrap.cs
├── SmartMoneyDivergenceSupport.cs
├── SmartMoneyDivergenceScannerBot.cs
├── SmartMoneyDivergenceExecutorBot.cs
├── README_FundingCarryTradeBots.md          # этот файл
└── VERSION_*.txt

scripts/
└── install_coinglass_playwright.ps1
```
