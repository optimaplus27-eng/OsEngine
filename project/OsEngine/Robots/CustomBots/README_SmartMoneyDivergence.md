# Smart Money Divergence — OsEngine CustomBots

Торговля **single-leg** по дивергенции L/S top-trader vs accounts. Отдельная схема от carry-trade (`current.csv`).

| Роль | Бот | CSV |
|------|-----|-----|
| **Scanner (writer)** | `SmartMoneyDivergenceScannerBot` v1.4.8 | `smart_money_signals.csv` |
| **Executor (reader)** | `SmartMoneyDivergenceExecutorBot` v1.9.7 | читает тот же файл |

Связь — только через CSV. Не смешивать с `FundingSignalCarryTradeBot` / `current.csv`.

> **v1.4.8** — Scanner: воронка drop-причин по бирже; `SmartMoneyVenueConfigResolver` (Bybit/Bitget мягче Binance). Bitget owner ~2 с/монета + round-robin. Память: funnel GC со сканом; owner cap 400.  
> **v1.9.7** — Executor: контроль live после RAM-kill — restore Done+объём, не ClearOpenState при остатке на бирже, persist TP1 каждый poll, live-store не wipe при пустых слотах. Память: `_lastLiveKeepSlotLogUtc` DateTime; SnapshotBoardRows эфемерный. Finalize: утечек нет.  
> **v1.9.6** — Executor: confirm 1/мин; live-слоты в open-store (`IsLive`); leftover — лог flatten. Память: DateTime throttle, тот же файл. Finalize: утечек нет.  
> **v1.9.5** — Executor: live-entry тот же `Resolve` + Min OI 1M (не дефолт 5M). Память: чисто, без коллекций.  
> **v1.4.7** — Scanner: Bitget L/S только `BitgetLsOwner` (пакет E). Без новых полей сканера.  
> **v1.9.4** — Executor: restore/exit `Closing`+OpenVolume (остаток TP1); Tp1Done на restore. Без новых коллекций.  
> **v1.9.2** — Executor: persist reentry cooldown; ATR fail-open/pass лог; CSV remainder после TP1.  
> **v1.9.1** — Executor: chop-часы не идут при Stale; порог пилы max(0.25R, 0.50%). `ChopClockUtc` на слоте. Без новых таймеров.  
> **v1.9.0** — Executor: BE-buffer после TP1, chop 20м/0.25R (не Intact), urgency close + slice, ATR-фильтр входа. Без новых таймеров.  
> **v1.8.0** — Executor: динамический SL (ATR × OI × тезис), SM Exit до ценового стопа, TP в долях R. Память: кольцо mark на open slot.  
> **v1.4.6** — Scanner: Min Composite **0.55**, Top Min L/S **1.3**, catalog `00:20,12:20`; Snapshot offset default **8**. Память: только defaults.  
> **v1.4.5** — FundingSignals 1.3.3: partial hub enrich (не дублировать BitGet L/S); catalog default `00:20,12:20` + shared Refresh debounce.  
> **v1.4.4** — Scanner: `Scan Phase Offset (min)` default 0 (:00/:15/:30/:45 UTC); разнос deep-L/S с PD (+7) / Snapshot (+12).  
> **v1.4.3** — Scanner: N `BotTabScreener` = Exchange Count (паттерн v140) — вкладки Server в UI; скан монет по REST Catalog, Select All не нужен. Память: `_screeners` Clear в DeleteBot.  
> **v1.7.5** — ужесточение entry defaults (меньше массовых SL): Max Open 1, Composite ≥0.70, Confirm 3, Age 5, Cooldown 120, Priority `< 4`, Global One coin, Volume 25, Exposure 25%. **Память: чисто.**
> **v1.7.4 / 1.4.2** — API load P3: `🔬 429 sources` в лог (Throttle429LogReporter) + интеграционные тесты enrich↔hub.  
> **v1.7.3 / 1.4.1** — API load P2: 429-теги `sm-scan-light`/`sm-scan-deep`/`sm-entry-refetch`/`sm-exit-metrics`; entry-refetch использует shared catalog Snapshot (без лишнего exchangeInfo).  
> **v1.7.2** — `MarketDataHub` single-instance: `BackgroundQuietFactor` 4.0→2.0; доки без TEST↔live. Память: без новых коллекций.  
> **v1.7.1** — Offline-connector close hardening (порт FundingSignal v1.6.125 / Fix B): `SubmitCloseOrder` не шлёт `CloseAtMarket`/`CloseAtLimit` на офлайн-вкладку (`tab.IsConnected==false`), ждёт reconnect, лог 1/мин. Плюс обновлён общий REST-слой (`MarketDataHub`/`FundingRestFetcher`: open-batch smoothing 429 + инструментирование) и фреймворк `BotTabSimple.Delete()` (anti-race, фикс NRE).  
> **v1.6.1** — `_screeners.Clear` + BotTabScreener null-safe (гонка Delete→TryCreateTab при provision).  
> **v1.6.0** — Executor создаёт **один `BotTabScreener` на биржу** (N = `Exchange Count`, паттерн PricePNL / FundingSignalCarryTradeBot). Нельзя смешивать Binance+Bybit в одном screener. On-demand provision монет из CSV идёт на `_screeners[exchangeIndex]`.

---

## Архитектура

```mermaid
flowchart LR
    subgraph Scanner["SmartMoneyDivergenceScannerBot v1.3.1"]
        CAT[TradableInstrumentsCache\nExchange Catalog]
        LIGHT[SmartMoneyLightMetricsFetcher\nbulk OI/volume]
        REST[FundingRestFetcher\nparallel deep fetch]
        OI[OiSnapshotStore\nbatch OI 24h]
        LOGIC[SmartMoneyDivergenceLogic]
        CSVW[SmartMoneySignalCsvWriter]
        CAT --> LIGHT --> REST --> OI --> LOGIC --> CSVW
    end

    CSV[(smart_money_signals.csv)]

    subgraph Executor["SmartMoneyDivergenceExecutorBot v1.5.10"]
        CSVR[SmartMoneySignalCsvParser]
        CONF[Confirm cycles]
        FILT[Open Filters\nPriority / coin limits]
        REF[Live L/S re-fetch]
        OPEN[Multi-position open\npaper or live]
        EXIT[SM Exit / dyn SL / TP]
        COOL[Reentry cooldown]
        UI[Paper Positions tab]
        CSVR --> CONF --> FILT --> REF --> OPEN --> EXIT
        EXIT --> COOL
        OPEN --> UI
    end

    CSVW --> CSV --> CSVR
```

---

## Файлы

| Файл | Назначение |
|------|------------|
| `SmartMoneyDivergenceSupport.cs` | Логика, скоринг, CSV writer/parser, paper PNL/exit |
| `SmartMoneyDivergenceScannerBot.cs` | REST → сигналы |
| `SmartMoneyDivergenceExecutorBot.cs` | Multi-exchange single-leg long/short, multi-position, paper mode |
| `SmartMoneyDivergenceExecutorUi.cs` | Signals, Paper Positions |
| `SmartMoneyPnlReportUi.cs` | PNL Report |
| `VERSION_SmartMoneyDivergence.txt` | Версии |
| Переиспользуется | `FundingRestFetcher`, `ExchangeMarketMetricsFetcher`, `OiSnapshotStore`, `SmartMoneyLightMetricsFetcher`, `TradableInstrumentsCache` |

---

## CSV

**Путь по умолчанию:** `C:\FundingArbitrageSignalsBot\data\signals\smart_money_signals.csv`

**Колонки:** `symbol`, `exchange`, `direction`, `div_score`, `ls_ratio_accounts`, `ls_ratio_top`, `funding_rate`, `oi_24h_change`, `composite_score`, `mark_price`, `created_at`, `valid_until_utc`

Запись атомарная: `File.Replace` в `SmartMoneySignalCsvWriter`.

---

## Логика входа (`SmartMoneyDivergenceLogic`)

UI-пороги сканера = **Binance**. Bybit/Bitget — `SmartMoneyVenueConfigResolver` (top ≥ 1.10, accounts ≤ 0.98, |div| ≥ 0.12). OKX без оверлея.

**LONG (Binance):** `ls_top ≥ 1.2`, `ls_accounts ≤ 0.95`, `div_score ≥ 0.18`

**SHORT (Binance):** `ls_top ≤ 0.83`, `ls_accounts ≥ 1.05`, `div_score ≤ -0.18`

`div_score = ln(ls_top) - ln(ls_accounts)`

`composite = 0.45·div + 0.30·funding_align + 0.25·oi_align`

**Фильтры:** OI_usdt ≥ Min OI сканера (live 1M; UI default 5M), |funding| ≤ 0.15%, min composite ≥ UI. Live-entry исполнителя — тот же Resolve + Min OI 1M.

---

## Выход executor

| Триггер | Параметр (default) |
|---------|-------------------|
| **SM Exit** (live L/S) | **true** — Full close при collapse / live composite &lt; 0.40 (**до** ценового SL) |
| **Dynamic Stop** | **true** — ATR×OI×тезис; fallback Stop Loss % пока vol не armed |
| Stop Loss % | 2.0 — fallback / Dyn Stop=Off |
| ATR Period / Mult | 14 / 1.5 |
| Dyn Stop Min / Max / Hard Cap | 1.2 / 4.5 / 5.0 |
| OI Widen Max | 0.25 (intact: base·(1+N·oi_align)) |
| Fade Stop Mult | 0.70 (composite между exit-floor и Min Composite входа) |
| Scale TP with Stop | **true** — TP1=0.6R, TP2 trail=0.45R, полный TP=1.5R |
| **TP1** — часть позиции | Volume 50% при Trigger (UI 1.2% если Scale Off) |
| **TP2** — трейлинг остатка | Trailing UI 1% если Scale Off |
| Take Profit (полный) | 3% — только если **TP1 Volume % = 0** и Scale Off |
| Trailing Stop (полный) | 0% (off) — только если TP1 выключен |
| **BE Buffer After TP1** | **true** — пол остатка = +Fee% + Buffer% (default 0.05+0.08) |
| **Chop Exit** | **true** — 20 мин после не-Stale и range &lt; max(0.25R, 0.50%) |
| Chop Min Range % | **0.50** — пол порога (на R=1.20% не резать при 0.30%) |
| Close Book Frac | 0.30 — макс. доля стакана за poll |
| Funding Flip Exit | off |
| Max Hold | 12 ч |
| Divergence collapse (legacy) | entry L/S — только если **SM Exit Enabled = false** |

Staged exit (v1.5.7): при `TP1 Volume %` ∈ (0; 100) сначала частичный TP1, затем на остатке только TP2 trailing (полный Take Profit не срабатывает). `TP1 Volume % = 0` — прежний режим SL / Take Profit / Trailing Stop %.

SM Exit (v1.5.8, фаза A): при `SM Exit Enabled` — периодический REST L/S по открытым слотам; Full exit если live div collapse или live composite &lt; Min Composite.

Динамический стоп (v1.8.0): vol-base = clamp(1.5·ATR% по finished-свечам, иначе realized high-low mark слота за 20 мин, 1.2–4.5); ratchet вверх. Тезис цел → ×(1+0.25·oi_align); слабеет → ×0.70; L/S stale → base. Hard cap 5%.

Пакет A (v1.9.0 / 1.9.1): после TP1 полный SL заменяется на breakeven floor (+fee+0.08%). Chop до Max Hold, если 20 мин после **не-Stale** тезиса range &lt; max(0.25R, Chop Min Range % default 0.50) и тезис не Intact. Пока L/S stale — часы не идут. Live close: slip ramp, нарезка по стакану; opening-timeout — limit chase. Вход: ATR/median &gt; 2.5 → блок (нет свечей — не блокирует). Приоритет Evaluate: OnlyClose → **SM Exit** → BE (после TP1) / dyn SL → TP1/TP2 → chop → max hold.

`Regime = OnlyClose` — закрыть открытую позицию без новых входов.

Offline-connector close hardening (v1.7.1): если вкладка биржи offline (`tab.IsConnected==false`), `SubmitCloseOrder` не отправляет ордер (иначе только «Подключение к торговой площадке отсутствует» + спам в лог), а ждёт reconnect и повторяет закрытие на следующем poll. Предупреждение троттлится 1/мин на вкладку.

---

## Paper Trading (v1.1.0+)

Параметр **`Paper Trading`** (default `true`) — как в carry-trade.

| Режим | Поведение |
|-------|-----------|
| Paper `true` | Виртуальная позиция в памяти; ордера **не** отправляются |
| Paper `false` | Реальные limit-ордера на вкладке screener |
| Fix E | При paper-close: если на вкладке есть реальные позиции с комментарием `SM_*` / `SmartMoneyDiv` — закрываются по рынку |

**Логи:**
- Вход: `[PAPER] LONG/SHORT SYMBOL @ exchange score=… div=…` (Trade)
- Выход: `[PAPER] CLOSED SYMBOL — reason` (Trade)
- Live вход: `⚡ SmartMoney EXECUTE …` (User)

**UI:** вкладка **Paper Positions** — symbol, exchange, side, entry, volume, score, div, PnL%, duration. Обновляется каждый poll (5 сек).

**Объём в paper:** balance filter не применяется. Для `Deposit percent` без портфеля — fallback как `Contract currency` (Volume = USDT-эквивалент). Рекомендация для тестов: `Volume type = Contracts`.

---

## Вход executor (v1.5.0)

Каждый poll (5 сек), `Regime = On`:

1. Управление выходом **всех** открытых позиций (до `Max Open Positions`)
2. Читает CSV → кандидаты по **Exchange Id 1–N** + `Min Composite Score` + TTL
3. **Max Signal Age**, **Reentry Cooldown**, **Confirm Cycles** (per-signal key)
4. **Open Filters** — Priority Mode / Global Coin Mode / Per Exchange Coin Mode → batch open
5. **Re-fetch L/S** (если on) — очередь, по одному сигналу
6. Объём через `SmartMoneyVolumeLogic` (VolumeStep/Lot, как PricePNL)
7. Open paper или live

Логи блокировки: `⛔ SmartMoney entry blocked: …`

---

## Параметры Scanner

| Параметр | Default |
|----------|---------|
| Exchange Count | 4 (REST, без UI-screener) |
| Coin Source | **Exchange Catalog** / Manual / CoinGlass (legacy) |
| Catalog Min Exchanges | 2 |
| Skip TradFi Perps | **On** (On/Off; legacy True/False) |
| TradFi Coins (CSV) | Default 2026-07-16 + UNH (как carry LIVE) |
| Auto Update TradFi Coins | **true** |
| Catalog Refresh Times (UTC) | 00:30, 12:30 |
| Min OI USDT (light pass) | 5_000_000 |
| Min Volume 24h USDT (0=off) | 0 |
| Max Deep Coins (0=all) | 0 |
| Parallel Exchanges | 4 |
| Light Pass (bulk OI) | true |
| Coin List (CSV) | BTC,ETH,SOL (manual + CoinGlass fallback) |
| CoinGlass Top N (0 = all) | 30 (legacy) |
| CoinGlass URL | CoinGlass FrArbitrage |
| CoinGlass Timeout (sec) | 120 |
| CoinGlass Cache TTL (min) | 30 |
| Scan Hang Timeout (min) | 20 |
| Scan Interval (min) | 15 |
| Exchange Id 1–4 | binance / bybit / okx / bitget |
| Min Composite Score | 0.45 |
| Top Min L/S Ratio | 1.2 |
| Signal TTL (min) | 60 |

---

## Параметры Executor

| Параметр | Default |
|----------|---------|
| Paper Trading | **true** |
| Max Open Positions | **1** (0 = без лимита) |
| Re-fetch L/S Before Entry | **true** |
| Max Signal Age (min) | **5** |
| Confirm Cycles | **3** |
| Reentry Cooldown (min) | **120** |
| Priority Mode | Score |
| Max Open Priority Score | **< 4** |
| Per Exchange Coin Mode | Any coins |
| Global Coin Mode | **One coin only** |
| API Request Delay (ms) | 300 |
| Exchange Count | 4 |
| Exchange Id 1–4 | binance / bybit / okx / bitget |
| Symbol Example Ex 1–4 | BTCUSDT / BTCUSDT / BTC-USDT-SWAP / BTCUSDT |
| Suffixes to Strip | .P, -USDT-SWAP, USDT, /USDT |
| Regime | Off / On / OnlyClose |
| Min Composite Score | **0.70** |
| Skip Coins (CSV) | **INJ, HOME** |
| ATR Entry Filter | **true** |
| ATR Entry Max Ratio | 2.5 |
| ATR Median Window | 20 |
| Stop Loss % | **2.0** (fallback; Dynamic Stop On) |
| **Dynamic Stop** | **true** |
| ATR Period | 14 |
| ATR Mult | 1.5 |
| Dyn Stop Min % | 1.2 |
| Dyn Stop Max % | 4.5 |
| Dyn Stop Hard Cap % | 5.0 |
| OI Widen Max | 0.25 |
| Fade Stop Mult | 0.70 |
| Scale TP with Stop | **true** |
| TP1 R Multiple | 0.6 |
| TP2 Trail R Multiple | 0.45 |
| Take Profit % | 3 (если TP1 Volume = 0 и Scale Off) |
| Trailing Stop % | 0 (off; если TP1 Volume = 0) |
| TP1 Volume % | 50 (0 = staged off) |
| TP1 Trigger % | **1.5** |
| TP2 Trailing % | 1 (после TP1) |
| SM Exit Enabled | **true** |
| SM Exit Poll (sec) | 90 |
| SM Exit Div Factor | 0.5 |
| SM Exit Min Composite | **0.40** |
| BE Buffer After TP1 | **true** |
| BE Buffer % | 0.08 |
| BE Fee % | 0.05 |
| Chop Exit | **true** |
| Chop Minutes | 20 |
| Chop Range Frac | 0.25 |
| Chop Min Range % | **0.50** |
| Close Book Frac | 0.30 |
| Funding Flip Exit | false |
| Max Hold (hours) | 12 |
| Volume | **25** (Contract currency) |
| Max Portfolio Exposure % | **25** |
| Smart Money TG вкл. | false |
| Smart Money TG Bot Token | (отдельный бот) |
| Smart Money TG Chat Id | (основной chat id) |
| Smart Money TG уровень | Paper Close (см. ниже) |
| Доп. получатель 1–3 Chat Id | (другие пользователи, тот же токен) |
| Доп. получатель 1–3 уровень | Off / Paper Close / … |
| Slippage % | 0.05 |
| Volume type | Deposit percent |
| Volume | 1 |
| Asset in portfolio | Prime |
| Max Portfolio Exposure % | 70 (live only) |
| Skip TradFi Perps | **On** (вкладка TradFi) |
| TradFi Coins (CSV) | Default 2026-07-16 + UNH |
| Auto Update TradFi Coins | true |
| TradFi Entry Buffer After Open (min) | 5 |
| TradFi Entry Buffer Before Close (min) | 30 |
| Max TradFi Open Positions | 1 (0 = unlimited; crypto+TradFi вместе OK) |
| TradFi Halt Force Close | **true** |
| TradFi Halt Force Close (min) | 3 |

---

## Telegram (Smart Money) v1.4.2

Отдельный бот/token — **не** OsEngine и **не** carry `Telegram (осн./доп.)`.

| Уровень | События |
|---------|---------|
| **Paper Close** | только `[PAPER] CLOSED` (default) |
| **Paper Open+Close** | paper open + paper close |
| **All Trades** | + live open/close |
| **All Events** | + confirm, entry blocked |
| **Off** | для доп. получателей — отключить |

До **3 доп. получателей** (chat id + свой уровень) на том же Smart Money bot token — как carry `Доп. получатель N`.

События: `SmartMoneyTelegramNotifier` + `SmartMoneyTelegramLevels.ShouldNotify`; outbound only, без command poll.

---

## Быстрый старт (paper)

1. Добавить **SmartMoneyDivergenceScannerBot** → `Regime = On`, `Coin Source = Exchange Catalog` (default), настроить биржи.
2. Добавить **SmartMoneyDivergenceExecutorBot** → `Exchange Count = N`, у каждого screener свой Server (Binance/Bybit/…); Select All не обязателен — монеты из CSV provision on-demand; `Paper Trading = true`, `Regime = On`.
   - **Важно:** число screener'ов фиксируется при создании бота (= Exchange Count). Чтобы сменить N — удалить и добавить бота заново.
3. Убедиться, что пути CSV совпадают.
4. Дождаться `📤 SmartMoney CSV: N сигналов` в логе scanner.
5. При срабатывании — `[PAPER] LONG/SHORT` в Trade-логе и строка на вкладке Paper Positions.

---

## Фаза 4 — 24ч paper-валидация (чеклист)

Пошаговый runbook с параметрами под 4 биржи: [`RUNBOOK_SmartMoneyDivergence_Phase4.md`](RUNBOOK_SmartMoneyDivergence_Phase4.md)

- [ ] Scanner `Regime = On`, executor `Paper Trading = true`, `Regime = On`
- [ ] CSV обновляется каждые ≤ `Scan Interval` мин
- [ ] Executor читает fingerprint (лог при новом CSV)
- [ ] `[PAPER] LONG/SHORT` при входе (если сигнал прошёл фильтры)
- [ ] Paper Positions UI показывает открытую позицию и PnL%
- [ ] Выход по SL / TP / max hold / divergence collapse — `[PAPER] CLOSED`
- [ ] `Regime = OnlyClose` закрывает без re-entry
- [ ] Нет утечек памяти: один `_pollTimer`, dispose в `DeleteBot`
- [ ] `dotnet build OsEngine.sln` + unit-тесты Smart Money

После pass: `Paper Trading = false`, малый live-объём.

---

## Roadmap (не в v1.4.0)

1. ~~UI вкладка сигналов / статус~~ ✅ v1.3.0
2. ~~PNL Report / TradeHistory для single-leg~~ ✅ v1.3.0
3. ~~CoinGlass universe вместо ручного Coin List~~ ✅ v1.4.0
4. ~~Funding flip exit~~ ✅ v1.4.0
5. ~~Trailing stop~~ ✅ v1.4.0
6. ~~Bybit/OKX/Bitget нормализация top-trader ratio~~ ✅ v1.4.0

Следующий шаг: **Фаза 4** — 24ч paper-валидация (чеклист ниже).

---

## Разработка

- Правила: [`.cursor/rules/smart-money-divergence.mdc`](../../.cursor/rules/smart-money-divergence.mdc)
- Carry-trade (отдельно): [`README_FundingCarryTradeBots.md`](README_FundingCarryTradeBots.md)
- Логика + тесты: `SmartMoneyDivergenceSupport.cs`, `FundingSignalCarryTradeSupportTests.cs`
- Phase 4 runbook: [`RUNBOOK_SmartMoneyDivergence_Phase4.md`](RUNBOOK_SmartMoneyDivergence_Phase4.md)
- Сборка: `dotnet build OsEngine.sln`

### Память (аудит v1.7.5 executor / v1.4.6 scanner)

| Компонент | Политика |
|-----------|----------|
| Scanner | один `_pollTimer`; `_scanCts` + `_catalogRefreshCts` cancel+Dispose; **`DeleteEvent` unsubscribe**; **N `_screeners`** = Exchange Count (v1.4.3, паттерн v140) — **Clear** в `DeleteBot` |
| `TradableInstrumentsCache` (v1.3.1) | **общий на процесс** (`SharedTradableInstrumentsRegistry.Global`); **не** чистится при `DeleteBot` |
| `MarketMetricsHub` / `ExchangeRestThrottle` | static; Hub prune + cap 20000; throttle ≤5 хостов |
| `_dynamicTradFiBaseCoins` | instance `HashSet`; **null** в `DeleteBot` |
| TradFi shared maps | `TradFiSessionClock` holidays + `TradFiExchangeSessionMap` defaults — **fixed-size**, без роста |
| `SmartMoneyTradFiLogic` | stateless; `BuildMergedSet` — эфемерный HashSet на вызов |
| Light / pipeline | stateless; эфемерные `Dictionary`/`Task` на цикл скана |
| Executor | один `_pollTimer`; **`DeleteEvent` + `ParametrsChangeByUser` unsubscribe**; все instance Dictionary/Queue **Clear** в `DeleteBot` |
| `_screeners` (executor + scanner) | List N ≤ Exchange Count; **Clear** в `DeleteBot` (executor v1.6.1 / scanner v1.4.3) |
| `_lastReloadSecuritiesUtc` | `Dictionary<int,DateTime>` per screener; **Clear** в `DeleteBot` |
| `_lastOfflineCloseWarnUtc` (v1.7.1) | `Dictionary<tabName,DateTime>` — bounded числом вкладок; **Clear** в `DeleteBot` |
| Confirm-log / ATR-regime log / refetch / SM-exit queues | Clear в `DeleteBot`; `_isDisposed` guard; ATR keys prune по live CSV seenKeys (не только confirm.Keys) |
| `_openSlots` / `TradFiHaltSinceUtc` | Clear в `DeleteBot` — halt-таймер живёт только на слоте |
| Reentry persist (v1.9.2) | `smart_money_reentry_{bot}.txt`; DeleteBot **не** удаляет файл |
| Telegram / UI / tooltips | Dispose / GC с ботом |

Аудит v1.4.3 scanner: утечек не найдено — `_screeners` bounded Exchange Count (≤8), Clear в DeleteBot; TabCreate без новых таймеров/подписок; скан по-прежнему REST Catalog. Аудит v1.7.2 executor: утечек не найдено (v1.7.1 bounds сохранены; v1.7.2 — только статический `BackgroundQuietFactor`). Аудит v1.9.2 executor: утечек не найдено — reentry тот же Dictionary + prune expired + один файл; ATR-log bounded live CSV fingerprint, prune по seenKeys. Общий throttle-агрегат `_throttleHits` в `MarketDataHub` ограничен конечным набором ключей `tag|host|endpoint` (даже без `DrainThrottleReport`).

---

## Общий слой рыночных данных (v1.3.1 / v1.5.10) — оптимизация API

`FundingSignals/MarketDataHub.cs` координирует REST-нагрузку **всех** ботов ОДНОГО процесса OsEngine (Smart Money / Carry / PumpDump), чтобы не словить бан при общем публичном IP.

| Компонент | Что делает |
|-----------|-----------|
| `ExchangeRestThrottle` | Глобальный per-host троттл в единой точке `FundingRestFetcher.GetJsonDocumentAsync` + backoff на 429/418. Min-интервалы: binance 40мс (~25/s), bybit 50мс (~20/s), **okx 130мс (~7.7/s — узкое место, лимит 10/s IP)**, bitget 60мс (~16/s). |
| `MarketMetricsHub` | Общий кэш L/S / OI / volume. Fresh TTL: L/S **300с**, OI/vol **120с**. Bitget/OKX L/S при 429 — last-good до **15 мин** (`TryGetAllowStale`). Bitget L/S REST — только `BitgetLsOwner` (~2 с/монета, зазор acct/top 80мс, round-robin в хвост очереди, вне funding-окна). `Set(≤0)` no-op. Prune cutoff ≥ stale TTL, cap 20000. |
| `SharedTradableInstrumentsRegistry` | Один общий `TradableInstrumentsCache` на процесс — каталоги инструментов тянутся 1×, а не по разу на каждого сканера. |

### Разнесение расписаний сканов (single-instance)

Штатная топология — **один** `OsEngine.exe`; слой координирует REST только внутри этого процесса. Чтобы deep-L/S окна разных сканеров ЭТОГО процесса не совпадали и не давали всплеск 429 у общего IP, разносим их по времени, а суммарный бюджет держит per-host троттл `ExchangeRestThrottle`.

Рекомендуемые смещения (UTC), чтобы deep-L/S окна сканеров не пересекались:

| Бот / сканер | Scan Interval | Scan Phase Offset | Слоты UTC |
|---------------|---------------|-------------------|-----------|
| SmartMoney Scanner | 15 мин | **0** (default) | :00 / :15 / :30 / :45 |
| PumpDump Scanner | 15 мин | **7** (default) | :07 / :22 / :37 / :52 |
| PD Snapshot | 15 мин | **12** (default) | :12 / :27 / :42 / :57 |
| Carry Scanner | 1 час | — | :35 |
| Catalog SM / PD | — | — | **00:20/12:20** / **00:25/12:25** (не :30) |

### «Все монеты на 4 биржах» — согласованный режим (filtered)

- **Сканер** видит всю вселенную, но deep-L/S тянет только по монетам, прошедшим `Min OI USDT` / `Min Volume 24h` (иначе OKX не успевает пройти вселенную за интервал при лимите 10/s).
- **Executor** открывает websocket-вкладки **только под сигналы** из CSV (on-demand provision), а не сразу под все ~1500–1800 инструментов 4 бирж.

---

## Changelog

### Executor v1.9.7 (2026-08-29) — не терять контроль live-ног после restart

- Инцидент 29.08: RAM-kill при живых Binance-ногах → журнал `Done` / mid-TP1, `ClearOpenState` снимал слот, пустой persist стирал `smart_money_open_*.txt`, ComparePositions видел `robots=0`.
- Restore: `Done` + `OpenVolume>0` — живая нога (не Opening). Overlay из store: Peak / VolBase / TpR / Chop / Tp1 / InitialVolume.
- `TryClearLiveOpenState`: не сбрасывать слот, пока журнал или `PositionsOnBoard` держат объём; `PositionsOnBoard==null` (reconnect) ≠ ноль.
- Live persist каждый poll (остаток после TP1 не пропадает из store, как NIL). Пустой RAM-снимок **не** стирает live-файл (вкладки ещё не готовы). Paper по-прежнему wipe при нуле слотов.
- `IsLivePositionStillOpen`: `Done` с объёмом — ещё открыта (exit/chase продолжается).
- **Память (finalize):** чисто — `_lastLiveKeepSlotLogUtc` DateTime (1/мин, reset DeleteBot); `SnapshotBoardRows` — локальный List на вызов; без новых Dictionary/таймеров; тот же `smart_money_open_{bot}.txt`. Finalize: утечек нет.

### Executor v1.9.6 (2026-08-29) — confirm throttle + live open-store

- Confirm-лог и Telegram ConfirmProgress — **не чаще 1/мин** на процесс (`_lastConfirmProgressLogUtc`), не на каждый `signalKey:cycles`.
- `smart_money_open_{bot}.txt` сохраняет **live** слоты (`IsLive=1`). Paper restore пропускает live-строки. После journal-restore leftover в store без ноги на бирже — лог flatten, без fake-open.
- **Память (finalize):** чисто — один DateTime; без нового Dictionary; DeleteBot сбрасывает throttle. Утечек нет.

### Scanner v1.4.8 / Executor v1.9.5 (2026-08-29) — Bybit/OKX/Bitget сигналы

- Воронка скана: `ls_missing` / `oi_low` / `funding` / `no_div` / `composite` / `sig` по бирже → лог `📊 SmartMoney funnel …`. Эфемерный `ScanResult.Funnel`, без файла дампа.
- `SmartMoneyVenueConfigResolver`: Binance/OKX = UI; Bybit/Bitget мягче (account vs position). Тот же Resolve на live-entry.
- Executor live OI min **1M** (`ForLiveEntry`), не класс-дефолт 5M.
- BitgetLsOwner: зазор acct/top 80мс (не 2с), после refresh символ в хвост очереди (round-robin, cap 400). Deep-scan по-прежнему без прямого Bitget L/S REST.
- **Память:** funnel Dictionary ≤4 ключа, GC с `ScanResult`; Clone на строку эфемерный; Bitget owner round-robin — тот же cap 400, без нового Task/таймера. Finalize: утечек нет.

### Executor v1.9.4 (2026-08-28) — restore/exit для Closing после TP1

- После TP1 OsEngine ставит `State=Closing` при OpenVolume>0. Executor больше не делает `ClearOpenState` на Closing — exit (SL/TP2/chop/SM Exit) и chase TP1 продолжают работать.
- Live restore подхватывает Closing/ClosingFail с объёмом, не только `Open`. Если уже был частичный close (`SmartMoneyTp1` или MaxVolume>OpenVolume) — `Tp1Done=true`, чтобы TP1 не стрельнул по остатку.
- **Память: чисто** — без новых коллекций/таймеров; тот же `_openSlots`.

### Executor v1.9.2 (2026-08-22) — persist cooldown + ATR лог + CSV remainder

- Reentry cooldown 120 мин пишется в `Engine/Log/TradeHistory/smart_money_reentry_{bot}.txt` (`key|untilIso`). Reload на старте; prune expired. `DeleteBot` чистит map в RAM, **файл не удаляет**.
- ATR-фильтр: лог fail-open (`candles`/`need`) и pass (`ratio × median`); троттл пока текст не сменится.
- TradeHistory: идемпотентность = `unique_comment` + `close_time_utc`. Строка TP1 не считается полным close — remainder (TP2/stop/chop) пишется второй строкой; paper restore после TP1+restart не дропает остаток.
- **Память: чисто** — тот же `_reentryBlockedUntilByCoin` + overwrite одного файла (DeleteBot Clear map, файл не удаляет); `_lastAtrRegimeLogKeys` prune по live CSV seenKeys + ResetConfirm + Clear DeleteBot; CSV без новых коллекций/таймеров/static.

### Executor v1.9.1 (2026-08-17) — chop: часы не Stale + пол порога

- Chop-часы не стартуют, пока `thesis=Stale` (нет live L/S). Intact/Fading/Dead — старт часов; Intact по-прежнему не режется.
- Порог пилы = max(0.25R, Chop Min Range %); default пол **0.50%**, чтобы на R=1.20% не закрывать шум 0.30%.
- Paper persist: `ChopClockUtc` (старые строки без поля = часы не armed).
- **Память:** `ChopClockUtc` на open slot / paper; без таймеров/static.

### Executor v1.9.0 (2026-08-15) — пакет A + ATR-фильтр входа

- После TP1: пол SL = +BE Fee % + BE Buffer % (остаток не отдаёт полный R).
- Chop: hold ≥ 20 мин и mark-range &lt; 0.25×vol-base, если тезис не Intact.
- Close: urgency slip 0.05→0.15→0.30; slice ≤ Close Book Frac top-of-book за poll; opening-timeout — limit chase.
- Вход: блок при ATR_now / ATR_median &gt; 2.5; мало свечей — fail-open.
- **Память:** stateless helpers; без новых таймеров/static.

### Executor v1.8.0 (2026-08-14) — динамический стоп ATR × OI × тезис

- Цель: массовый SL на шуме альтов (paper avg loss ≈ фикс. стоп) при живом L/S.
- `SmartMoneyDynamicStopLogic`: ATR(finished candles) / realized mark-range слота → vol-base; Intact/Fading/Stale/Dead; OI-widen; hard cap.
- `SmartMoneyExitLogic`: SM Exit **до** ценового SL.
- TP1/TP2 масштабируются в R при `Scale TP with Stop`.
- Paper persist: `VolBaseStopPct` / `TpRPct` (старые строки без полей валидны).
- **Память:** `SmartMoneyMarkSampleRing` ≤240 на open slot; GC вместе с `_openSlots`; без static/таймеров.

### Executor v1.7.5 (2026-08-12) — ужесточение entry defaults (anti mass SL)

- Цель: меньше массовых stop-loss от слабой селекции входа (paper sink ~−120 USDT на SL).
- Defaults: Max Open Positions **1**; Min Composite **0.70**; Skip Coins **INJ, HOME**; Max Signal Age **5**; Confirm Cycles **3**; Reentry Cooldown **120**; Max Open Priority Score **`< 4`**; Global Coin Mode **One coin only**; Stop Loss **2.0**; TP1 Trigger **1.5**; SM Exit Min Composite **0.40**; Volume **25**; Max Portfolio Exposure **25%**.
- Синхронизирован runtime `Engine/SmartMoneyParametrs.txt`.
- **Память: чисто** — без новых коллекций/таймеров/static; Max Open 1 снижает потолок `_openSlots`; DeleteBot без изменений.

### Scanner v1.4.6 (2026-08-12) — tighter CSV filters

- Min Composite Score **0.55**; Top Min L/S Ratio **1.3**; Catalog Refresh Times **00:20, 12:20**.
- Support: `DefaultPumpDumpSnapshotPhaseOffsetMin` **8**.
- **Память: чисто** — только CreateParameter defaults + const.

### Scanner v1.4.5 (2026-07-28) — API load P5 (partial hub + catalog)

- `EnrichRowAsync`: partial MarketMetricsHub hit — REST только для промахов (L/S TTL 300с часто жив при OI miss)
- Catalog default SM `00:20,12:20` (не `:30` deep); `TradableInstrumentsCache.RefreshAsync` SemaphoreSlim + debounce 90с
- Snapshot offset 8 + BackgroundScope
- Память: чисто — struct needs; 1 SemaphoreSlim на shared cache

### Scanner v1.4.4 (2026-07-28) — Scan Phase Offset

- Параметр **Scan Phase Offset (min)** + `ScannerScheduleLogic` (wall-clock UTC slots)
- Default SM=0 → :00/:15/:30/:45; PD Scanner default 7; Snapshot default 10
- Цель: не совмещать deep-L/S BitGet с PD в одном процессе
- Память: чисто — один `StrategyParameterInt` на бота; `ScannerScheduleLogic` stateless; без новых коллекций/таймеров/event-подписок

### Scanner v1.4.3 (2026-07-26) — UI screener tabs (v140)

- N `BotTabScreener` = `Exchange Count` (1 на биржу) — Server mapping в UI сканера
- Скан монет — REST Catalog; Select All не нужен
- Память: `_screeners` Clear в DeleteBot; List N ≤ Exchange Count; без новых таймеров

### Scanner v1.4.1 / Executor v1.7.3 (2026-07-25) — API load P2

- 429-source: `sm-scan-light` / `sm-scan-deep` / `sm-entry-refetch` / `sm-exit-metrics`
- Entry-refetch: `SharedTradableInstrumentsRegistry.Global.Snapshot()` → без exchangeInfo на каждый refetch
- Память: без новых коллекций (AsyncLocal + эфемерный Snapshot)

### Executor v1.7.2 (2026-07-25) — MarketDataHub single-instance

- `BackgroundQuietFactor` 4.0→2.0; шапка/доки без TEST↔live
- Память: без новых коллекций

### Scanner v1.4.0 / Executor v1.7.0 (2026-07-19) — TradFi trading

- Порт PricePNL TradFi (LIVE v1.6.107–112) на **single-leg**: `TradFiSessionClock`, `TradFiTradabilityGate`, registry Default 2026-07-16 + UNH
- Scanner: Skip On/Off, Auto Update TradFi Coins; Manual/CoinGlass фильтруются при Skip On
- Executor вкладка TradFi: Skip (default On), entry buffers, Max TradFi Open, Halt force-close + TG User
- Crypto и TradFi могут быть открыты одновременно; лимит только Max TradFi Open
- **Memory audit:** `TradFiHaltSinceUtc` на слоте; `_dynamicTradFiBaseCoins=null`; TradFi static maps fixed-size
- Не портировано: pair spread, AreBothExchangesInSession как две ноги, funding settlement

### Executor v1.6.1 (2026-07-16) — memory + BotTabScreener race

- `_screeners.Clear()` в DeleteBot
- Core `BotTabScreener`: null-safe TryCreateTab / UpdateTabSettings / TabIsAlive; всегда purge зомби `Connector==null` (даже при `allowDeleteOrphanTabs=false`)

### Executor v1.6.0 (2026-07-16) — multi-screener

- N = `Exchange Count` screener'ов (1 на биржу, паттерн PricePNL); on-demand provision на `_screeners[exchangeIndex]`

### Общий слой v1.3.1 / v1.5.10 (2026-07-16) — оптимизация API (Фазы 1–2)

- `MarketDataHub.cs`: `ExchangeRestThrottle` (per-host троттл + 429 backoff в единой точке REST), `MarketMetricsHub` (общий кэш L/S/OI/volume с TTL), `SharedTradableInstrumentsRegistry` (общий instrument-кэш на процесс)
- Wire: throttle в `FundingRestFetcher.GetJsonDocumentAsync`; read/write-through в `ExchangeMarketMetricsFetcher.EnrichRowAsync` + `TryFetch*`; 3 сканера → общий instrument-кэш (без `Clear` в `DeleteBot`)
- Разнесение расписаний сканов внутри процесса (док): окна сканеров не пересекаются, единый per-host троттл
- Unit-тесты: `MarketDataHubTests` (13) — TTL/промах/кейс-инсенситив/host-resolve/throttle-spacing/shared-instance

### Scanner v1.3.0 (2026-07-12)

- **Exchange Catalog universe** — `TradableInstrumentsCache` + `SmartMoneyUniverseResolver` (union, min exchanges, TradFi filter); default `Coin Source = Exchange Catalog`
- **Light pass** — `SmartMoneyLightMetricsFetcher` bulk ticker/OI/volume до deep L/S; `Min OI USDT` / optional volume
- **Parallel deep fetch** — `FundingRestFetcher.FetchAllExchangesParallelAsync` + `SmartMoneyScanPipeline`
- CoinGlass → **legacy** (`CoinGlass (legacy)`)
- **Memory audit:** `_catalogRefreshCts` Dispose; `TradableInstrumentsCache.Clear`; `_dynamicTradFiBaseCoins = null`; `_isDisposed` guard в async
- Unit-тесты: `SmartMoneyUniverseResolver_*`, `SmartMoneyLightMetricsFetcher_FilterUniverse_*`

### Executor v1.5.9 (2026-07-16) — подсказки параметров UI

- Русские пояснения в окне Parameters: наведение (ToolTip) + клик (всплывающее окно)
- `ParamGuiSettings.SetParameterTooltip` + `SmartMoneyUiParameterHints` (Executor и Scanner)

### Executor v1.5.8 (2026-07-16) — SM Exit фаза A (live metrics)

- **SM Exit Enabled** (default off) — Full close при live divergence collapse / composite floor
- REST L/S poll открытых слотов (`SM Exit Poll (sec)`), очередь `_smExitMetricsQueue`
- `SmartMoneySmExitLogic` + приоритет SL → SM Exit → TP1/TP2
- При Enabled legacy entry-signal collapse не используется

### Executor v1.5.7 (2026-07-16) — staged exit TP1 + TP2 trailing

- **TP1 Volume %** / **TP1 Trigger %** — закрыть N% позиции при +NN% PnL от входа
- **TP2 Trailing %** — трейлинг остатка после TP1 (peak − current ≥ NNN%)
- `TP1 Volume % = 0` — прежний полный Take Profit / Trailing Stop %
- Paper: мгновенный partial + persist `Tp1Done`/`InitialVolume`; live: `CloseAtLimit` partial + reprice (`SmartMoneyTp1`)

### Executor v1.5.6 (2026-07-16) — limit exit (PricePNL SubmitCloseOrder)

- Штатный live close: `CloseAtLimit` + **Close Slippage %** (long→bid×(1−slip), short→ask×(1+slip), round PriceStep)
- Reprice каждые **Close Reprice Interval (sec)** (default 3)
- Market только **Close Chase Timeout (sec)** (default 90) или force
- `CloseInProgressUtc` + `_lastCloseRepriceUtc` (prune 10 мин, Clear в DeleteBot)
- Paper: синтетический close; stray live — тот же SubmitCloseOrder
- Unit-тесты: `SmartMoneyExitOrderLogic_*`

### Executor v1.5.5 (2026-07-14) — provision IsOn=true

- Монеты уже в `SecuritiesNames` с **`IsOn=false`** (Select All / выключенные) не создавали вкладку; provision думал «уже есть» и молчал (без `📎`)
- Fix: `MergeCoinIntoScreenerSecurities` включает `IsOn=true` → `TryReLoadTabs` → лог `📎 … (IsOn=true)`
- **Memory audit:** без новых instance-коллекций; мутация существующего `ActivatedSecurity`
- Unit-тесты: `GetListedSecurityState` / `NeedsTabReloadAfterListChange`

### Executor v1.5.4 (2026-07-13) — on-demand coin provision

- **`EnsureCoinProvisioned`** (как PricePNL): при сигнале из CSV без вкладки — `ReloadSecurities` (throttle 5 мин) → merge монеты в `SecuritiesNames` из `server.Securities` → `TryReLoadTabs` add-only
- Select All на screener **не нужен** — достаточно подключённого коннектора биржи
- **Memory audit:** `_sessionExcludedCoinKeys` Clear в `DeleteBot`
- `SmartMoneyScreenerProvisionLogic` — unit-тесты match/class filter/exchange support

### Executor v1.5.3 (2026-07-13) — fix-pack E6–E8/E10

- **E6 Poll overlap** — `Monitor.TryEnter(_pollSync)` на scanner + executor; лог `⏭️ poll tick пропущен`
- **E7 Live restore** — после restart: scan screener tabs на `SM_*` / `SmartMoneyDiv` open legs → `♻️ live restored`
- **E8 Opening timeout** — live limit open: `OpenInProgressUtc` + rollback 120s (`↩️ opening timeout`); не сбрасывать slot при `State=Opening`
- **E10 Refetch CTS** — `_refetchCts` cancel+Dispose в `DeleteBot`; token в L/S re-fetch
- Scanner: poll overlap guard (E6)
- Unit-тесты: `SmartMoneyPositionCommentLogic_*`, `SmartMoneyOpeningInProgressLogic_*`, `SmartMoneyLiveRestoreLogic_*`

### Executor v1.5.2 (2026-07-12) — memory audit

- **Memory audit pass:** утечек не найдено; scanner cleanup полный (`CTS` + cache + timer)
- **DeleteBot:** Clear `_lastConfirmLogKeys` / `_lastConfirmReadyLogKeys` (confirm throttle maps)
- Refetch async: stop по `_isDisposed`; очередь Clear в `DeleteBot` — без static-коллекций

### Executor v1.5.1 (2026-07-12) — fix-pack E1–E5

- **E1 MaxPoses** — `Max Portfolio Exposure %` guard на live (как PricePNL)
- **E2 Liquidity** — hard-block входа без depth стакана (все Priority Mode)
- **E3 Tradable filter** — `ValidateTradableInstruments = true` на L/S re-fetch
- **E4 Reentry** — cooldown по `symbol@exchange`, не только base coin
- **E5 One coin** — `SmartMoneyOpenEntryGuard` блокирует вторую ногу на ту же base coin

### Executor v1.5.0 (2026-07-12)

- **Multi-exchange** — `Exchange Count` + `Exchange Mapping` (binance/bybit/okx/bitget), `Symbol Example Ex N`, `Suffixes to Strip`
- **Multi-position** — `Max Open Positions`; runtime slots; paper `TrySaveAll`/`TryLoadAll`
- **Volume** — `SmartMoneyVolumeLogic` (carry/PricePNL: VolumeStep, Lot, Deposit percent + Asset in portfolio)
- **Open Filters** — Priority Mode, Max Open Priority Score, Global/Per-Exchange Coin Mode (`SmartMoneyOpenSelection`)
- UI: Paper Positions — несколько строк; PNL Report — все open deals

### Executor v1.4.4 (2026-07-12)

- **Confirm log:** `⏳ SmartMoney confirm 2/2` перед open (после достижения `Confirm Cycles`)
- **Paper restore:** `SmartMoneyOpenPositionStore` — persist open paper в `Engine/Log/TradeHistory/smart_money_open_{bot}.txt`; restore на старте (`♻️ paper restored`); блок повторного open после restart
- **Throttle:** `вкладка не найдена` — 1 раз на symbol за сессию (`_loggedMissingTabSymbols`)
- Unit-тест: `SmartMoneyOpenPositionStore_Roundtrip_PreservesPaperFields`

### Executor v1.4.3 (2026-07-11)

- **Memory audit:** `DeleteEvent -= DeleteBot` в `DeleteBot` (executor удерживал ссылку на панель после удаления)
- **OsEngine core:** `CandleFactory` / `TimeFrameBuilder` — fallback `"Simple"` при `null`/пустом типе свечей (orphan `ScreenerSet.txt`)

### Scanner v1.2.0 (2026-07-11)

- **Убран screener** — scan только через REST; `Exchange Count` вместо `Screener Count`
- Меньше вкладок OsEngine, нет лишних коннекторов; `DeleteEvent` unsubscribe в `DeleteBot`

### Executor v1.4.2 (2026-07-11)

- **Telegram (Smart Money)** — уровень оповещений для основного chat id + до 3 доп. получателей (chat id + уровень), паттерн как carry
- `SmartMoneyTelegramNotifier`, `SmartMoneyTelegramLevels`, `SmartMoneyTelegramEventKind`
- События: paper open/close, live open/close, entry blocked, confirm progress
- Unit-тесты `SmartMoneyTelegramLevels_ShouldNotify_FiltersByLevel`

### Executor v1.4.1 (2026-07-11)

- **Telegram (Smart Money)** — отдельный бот/token/chat id (вкладка параметров); оповещение только `[PAPER] CLOSED`
- `SmartMoneyTelegramMessages.FormatPaperClosed` + unit-тест
- Не затрагивает основной Telegram OsEngine и carry `Telegram (осн./доп.)`

### Scanner v1.1.0 / Executor v1.4.0 (2026-07-11)

- **CoinGlass universe** — `Coin Source = CoinGlass`, `CoinGlassShortlistClient`, fallback на `Coin List (CSV)`
- **Trailing Stop %** — `SmartMoneyTrailingStopLogic`, peak PnL tracking в executor
- **Funding Flip Exit** — `SmartMoneyFundingFlipLogic`, live `tab.Funding.CurrentValue`
- **Bybit/OKX/Bitget L/S normalization** — `SmartMoneyLsRatioNormalizer` + OKX position-ratio fallback + Bitget field mapping в fetcher
- Scan hang watchdog + CTS cancel в `DeleteBot`

### Executor v1.3.0 (2026-07-11)

- **Signals** UI — таблица CSV-сигналов + status bar (regime, confirm, reentry)
- **TradeHistory** — `Engine/Log/TradeHistory/smart_money_trades.csv` при close (v1.9.2: TP1 + remainder — две строки)
- **PNL Report** — вкладка + окно (KPI, таблица, export CSV)
- `SmartMoneyTradeHistoryStore`, `SmartMoneyPnlReportCollector`, `SmartMoneySignalsUiLogic`

### Executor v1.2.0 (2026-07-11)

- **Re-fetch L/S Before Entry** — live REST перед open; `SmartMoneyEntryValidationLogic`
- **Confirm Cycles** — анти-шум (default 2 poll-цикла × 5 сек)
- **Max Signal Age (min)** — отклонение устаревших CSV-сигналов (default 10)
- **Reentry Cooldown (min)** — пауза после close на ту же монету (default 60)
- Исправлен re-entry: вход больше не привязан только к смене CSV fingerprint
- Unit-тесты: confirm, reentry, validation, composite score

### Executor v1.1.0 (2026-07-11)

- **Paper Trading** + виртуальные single-leg позиции (`SmartMoneyPaperPosition`)
- Вкладка **Paper Positions** (`SmartMoneyDivergenceExecutorUi`)
- `SmartMoneyPnlLogic`, `SmartMoneyExitLogic`, `SmartMoneyUniqueComment` в Support
- Fix E: paper-close с реальными позициями на вкладке
- Unit-тесты: PNL, exit, CSV roundtrip

### v1.0.0 (2026-07-11)

- Scanner + Executor, CSV pipeline, базовый SL/TP/max hold/divergence collapse exit
