# Pump/Dump Leading Signals — OsEngine CustomBots

Опережающие сигналы **pump/dump** на crypto perp (OI + funding + L/S + volume). Отдельная схема от carry-trade и Smart Money.

| Роль | Бот | Версия | Данные |
|------|-----|--------|--------|
| **Scanner (writer)** | `PumpDumpLeadingScannerBot` | **0.4.7** | `pump_dump_signals.csv` |
| **Executor (reader)** | `PumpDumpLeadingExecutorBot` | **0.5.5** | читает тот же CSV |
| **Snapshot collector** | `PumpDumpSnapshotCollectorBot` | **0.1.7** | `snapshots_yyyyMMdd.csv` |

> **v0.1.7 / 0.4.7** — пакет E: Bitget L/S не REST из snapshot/deep; очередь `BitgetLsOwner`.
> **v0.1.6** — Snapshot: не REST OKX L/S; Bitget L/S только если hub пуст >15 мин.
> **v0.1.5** — Snapshot API load: Phase Offset **12** (:12/:27/…) + Max Deep Coins **80**.
> **v0.1.4** — Snapshot: `Coin Source=Exchange Catalog` (default) + Light Pass + Max Deep — universe как у PD Scanner, не только Manual majors.
> **v0.4.5** — FundingSignals 1.3.3 partial hub + catalog `00:25,12:25`; Snapshot offset **12** + Background.
> **v0.4.4** — Scanner: `Scan Phase Offset (min)` default **7** (UTC :07/:22/…) — разнос deep-L/S с SmartMoney (:00/:15).
> **v0.4.3** — Scanner: N `BotTabScreener` = Exchange Count (паттерн v140) — вкладки Server в UI; скан монет по REST Catalog, Select All не нужен. Память: `_screeners` Clear в DeleteBot.  
> **v0.5.4 / 0.4.2** — API load P3: `🔬 429 sources` в лог scanner + интеграционные hub-тесты.  
> **v0.5.3 / 0.4.1** — API load P2: 429-теги `pd-scan-light`/`pd-scan-deep`/`pd-snapshot` + shared catalog Snapshot в collector.  
> **v0.5.2** — `MarketDataHub` single-instance: `BackgroundQuietFactor` 4.0→2.0; доки без TEST↔live. Память: без новых коллекций.  
> **v0.5.1** — Offline-connector close hardening (порт FundingSignal v1.6.125 / Fix B): перед `CloseAtMarket` во всех путях (exit, TradFi halt, paper-sync) проверка `tab.IsConnected`; на офлайн-вкладке ордер не шлём (пропускаем close+`ClearOpenState`), ждём reconnect, лог 1/мин. Плюс обновлён общий REST-слой (`MarketDataHub`/`FundingRestFetcher`) и фреймворк `BotTabSimple.Delete()` (anti-race, фикс NRE).  
> **v0.5.0 / 0.4.0** — TradFi trading (порт PricePNL / Smart Money single-leg): Skip On/Off, Auto Update, session/halt на executor. Default Skip=On.  
> **v0.4.1** — memory `_screeners.Clear`; BotTabScreener null-safe (гонка Delete→TryCreateTab).  
> **v0.4.0** — Executor: **N screener'ов** = `Exchange Count` (1 на биржу, паттерн PricePNL) + on-demand `EnsureCoinProvisioned` монет из CSV на `_screeners[exchangeIndex]`. Select All не нужен.

Связь scanner↔executor — только через CSV. Не смешивать с `current.csv` / `smart_money_signals.csv`.

---

## Архитектура

```mermaid
flowchart LR
  subgraph Scanner["PumpDumpLeadingScannerBot 0.4.1"]
    CAT[TradableInstrumentsCache]
    LIGHT[Light OI/volume]
    REST[FundingRestFetcher + metrics]
    LOGIC[PumpDumpLeadingSignalLogic]
    CSVW[PumpDumpSignalCsvWriter]
    CAT --> LIGHT --> REST --> LOGIC --> CSVW
  end

  CSV[(pump_dump_signals.csv)]

  subgraph Executor["PumpDumpLeadingExecutorBot 0.5.3"]
    SCR[N screeners\n1 per exchange]
    CSVR[CsvParser]
    PROV[EnsureCoinProvisioned]
    TRADFI[TradFi gates / halt]
    CONF[Confirm]
    OPEN[Paper / live single-leg]
    EXIT[SL TP hold collapse]
    CSVR --> PROV --> TRADFI --> CONF --> OPEN --> EXIT
    SCR --> PROV
  end

  subgraph Calib["Collector 0.1.5"]
    SNAP[Snapshot archive]
    CAL[CalibrationLogic hit-rate]
    SNAP --> CAL
  end

  CSVW --> CSV --> CSVR
```

---

## Файлы

| Файл | Назначение |
|------|------------|
| `PumpDumpLeadingSignalSupport.cs` | Паттерны, score, CSV writer/parser, scan pipeline |
| `PumpDumpExecutorSupport.cs` | Paper, exit, confirm, reentry, volume, open store |
| `PumpDumpLeadingScannerBot.cs` | REST → signals CSV |
| `PumpDumpLeadingExecutorBot.cs` | Single-leg Long/Short, paper-first |
| `PumpDumpSnapshotArchive.cs` | Append-only daily snapshots |
| `PumpDumpCalibrationLogic.cs` | Forward return, hit-rate, threshold sweep |
| `PumpDumpSnapshotCollectorBot.cs` | REST → snapshot archive |
| `VERSION_PumpDumpLeading.txt` / `VERSION_PumpDumpSnapshot.txt` / `VERSION_PumpDumpExecutor.txt` | Версии |
| Переиспользуется | `FundingRestFetcher`, `ExchangeMarketMetricsFetcher`, `OiSnapshotStore`, `SmartMoneyLightMetricsFetcher`, `TradableInstrumentsCache` |

Правила агентов: [`.cursor/rules/pump-dump-leading.mdc`](../../../.cursor/rules/pump-dump-leading.mdc)

Операционный runbook (биржи / screener / hit-rate): [`RUNBOOK_PumpDumpLeading_Wire.md`](RUNBOOK_PumpDumpLeading_Wire.md)

---

## CSV сигналов

**Путь:** `C:\FundingArbitrageSignalsBot\data\signals\pump_dump_signals.csv`

**Колонки:** `symbol,exchange,bias,direction,pattern,composite_score,div_score,funding_rate,oi_24h_change,ls_ratio_accounts,ls_ratio_top,mark_price,volume_spike_ratio,price_change_pct,created_at,valid_until_utc`

- `bias`: `PumpLeading` / `DumpLeading`
- `direction`: `Long` / `Short`
- Atomic write: `File.Replace`

---

## Логика (`PumpDumpLeadingSignalLogic`)

| Паттерн | Условия (defaults) | Bias |
|---------|-------------------|------|
| ShortSqueezeSetup | OI↑ ≥5%, funding ≤ −0.05%, L/S accounts ≤ 0.7 | PumpLeading |
| LongCrowdingSetup | OI↑, funding ≥ +0.05%, L/S accounts ≥ 1.8 | DumpLeading |
| DistributionSetup | OI↑, funding+, цена flat/↑, volume spike ≥1.5 | DumpLeading |
| WeakPumpTrap / WeakDumpCover | цена↔OI дивергенция вниз по OI | WeakMove (не торгуем) |
| SmartMoneyConfirm | \|ln(top)−ln(accounts)\| ≥ 0.18 | усилитель score |

`FundingRate` — raw (REST). Composite ≥ `MinCompositeScore` (default 0.45), OI×mark ≥ 5M USDT.

---

## Snapshot / калибровка

**Dir:** `C:\FundingArbitrageSignalsBot\data\snapshots\pump_dump\`  
**Files:** `snapshots_yyyyMMdd.csv`

**Universe (v0.1.4+):** `Coin Source` = **Exchange Catalog** (default) — тот же `SharedTradableInstrumentsRegistry` + `Catalog Min Exchanges` / Skip TradFi, что у PD Scanner. Light Pass (bulk OI) режет deep REST; **Max Deep Coins=80** (v0.1.5, cap после light; 0=all). Phase Offset **12** → UTC `:12/:27/:42/:57` (дальше от PD `:07`). Manual Coin List — fallback / offline.

На collect: `price_change_pct=0`, `volume_spike_ratio=1.0`. Forward return — join по `mark_price` в `PumpDumpCalibrationLogic` (горизонты 60/240 мин), `HitRate`, `SweepThresholds`.

Рекомендуемый сбор: Regime On на collector **7–14 дней**, затем offline calibrate.

---

## Executor (paper)

| Параметр | Default |
|----------|---------|
| Paper Trading | true |
| Regime | Off / On / OnlyClose |
| Confirm Cycles | 2 |
| Max Signal Age (min) | 10 |
| SL / TP / Max Hold | 2% / 4% / 48h |
| Reentry cooldown | 60 min |

Логи: `[PAPER] LONG/SHORT`, `[PAPER] CLOSED`. Persist: `Engine/Log/TradeHistory/pump_dump_open_{bot}.txt`.

---

## Paper runbook

1. `.\scripts\Stop-TestOsEngine.ps1` → `dotnet build` → `.\scripts\Start-TestOsEngine.ps1`
2. Добавить **PumpDumpLeadingScannerBot** — биржи, Regime On, путь CSV.
3. Добавить **PumpDumpLeadingExecutorBot** — тот же CSV, Paper=true, screener + Exchange Mapping, Regime On.
4. Опционально **PumpDumpSnapshotCollectorBot** — Snapshot Output Dir, Regime On.
5. Проверить логи init / `📥 PumpDump CSV` / `[PAPER]`.

---

## Тесты

```powershell
dotnet test project/OsEngine.Tests/OsEngine.Tests.csproj --filter "FullyQualifiedName~PumpDump"
```

---

## Память (v0.5.4 / scanner 0.4.3)

- Scanner/Collector/Executor: один poll timer; CTS cancel+Dispose; maps Clear в `DeleteBot`.
- Scanner **v0.4.3**: N `_screeners` = Exchange Count (паттерн v140) — **Clear** в `DeleteBot`; скан REST Catalog.
- Executor: `PumpDumpReentryGuard.Prune`, prune `_confirmStates`; `_openSlots.Clear` (включая `TradFiHaltSinceUtc`); `_screeners.Clear`.
- Executor: `_lastOfflineCloseWarnUtc` (v0.5.1) — `Dictionary<tabName,DateTime>`, bounded числом вкладок, Clear в `DeleteBot`.
- Scanner: `_dynamicTradFiBaseCoins = null`; TradFi static maps — fixed size.
- Нет static Dictionary метрик; `FileSync` только I/O. Общий `_throttleHits` в `MarketDataHub` ограничен конечным набором ключей `tag|host|endpoint`.
- Аудит v0.4.3 scanner: утечек не найдено — `_screeners` ≤ Exchange Count, Clear в DeleteBot. Аудит v0.5.2 executor: bounds v0.5.1 сохранены.

---

## Changelog

### 0.1.7 (2026-08-22) — Bitget L/S owner

- Snapshot больше не REST Bitget `account-long-short`; enqueue в process-wide crawler
- Память: без новых коллекций коллектора

### 0.1.6 (2026-08-17) — Snapshot L/S не долбить OKX/Bitget зря

- Background collect: **не** REST OKX rubik L/S (цикл был 100% пустой)
- Bitget L/S REST только если hub пуст дольше 15 мин (last-good)
- Phase Offset **12** без изменений (уже v0.1.5)
- Память: без новых коллекций

### 0.1.5 (2026-08-14) — Snapshot API load quick-fix

- Phase Offset default **8→12** (`:12/:27/:42/:57`) — разнос от PD Scanner `:07`
- Max Deep Coins default **0→80** после light-pass
- Память: без новых коллекций

### 0.1.4 (2026-08-14) — Snapshot Catalog universe

- Collector: `Coin Source=Exchange Catalog` (default) + Light Pass + Max Deep + Parallel Exchanges
- Shared `TradableInstrumentsCache` / TradFi Skip+Auto Update — coverage как у PD Scanner
- Память: `_catalogRefreshCts` Dispose; `_dynamicTradFiBaseCoins=null`; shared cache не Clear

### 0.4.5 (2026-07-28) — API load P5

- Partial hub enrich; catalog default 00:25/12:25; Snapshot :08 + BackgroundScope
- Память: shared catalog SemaphoreSlim; без новых instance-коллекций

### 0.4.4 (2026-07-28) — Scan Phase Offset

- Параметр **Scan Phase Offset (min)** default 7; wall-clock UTC slots через `ScannerScheduleLogic`
- Цель: не совмещать BitGet deep-L/S с SmartMoney Scanner
- Память: чисто — один int-параметр; без новых коллекций/таймеров/event-подписок

### 0.4.3 (2026-07-26) — Scanner UI screener tabs (v140)

- N `BotTabScreener` = Exchange Count; MaxExchanges слотов Exchange Id/Commission
- Скан монет — REST Catalog; Select All не нужен
- Память: `_screeners` Clear в DeleteBot

### 0.5.3 / 0.4.1 (2026-07-25) — API load P2

- 429-source: `pd-scan-light` / `pd-scan-deep` / `pd-snapshot`
- Collector: shared catalog Snapshot
- Память: без новых коллекций

### 0.5.2 (2026-07-25) — MarketDataHub single-instance

- `BackgroundQuietFactor` 4.0→2.0; доки без TEST↔live
- Память: без новых коллекций

### 0.5.1 (2026-07-25) — offline-connector close hardening
- Порт FundingSignal v1.6.125 / Fix B: перед `CloseAtMarket` во всех путях закрытия (обычный exit, TradFi halt force-close, paper-sync чужих `PD_`-позиций) — проверка `tab.IsConnected`. На офлайн-вкладке ордер лишь давал «Подключение к торговой площадке отсутствует» + спам; теперь close (и связанный `ClearOpenState`) пропускается, ждём reconnect, повтор на следующем poll. Лог троттлится 1/мин на вкладку (`MaybeLogOfflineCloseSkip`, `_lastOfflineCloseWarnUtc`, Clear в `DeleteBot`).
- Обновлён общий REST-слой (`MarketDataHub`/`FundingRestFetcher`: open-batch smoothing 429 + инструментирование источников) и фреймворк `BotTabSimple.Delete()` (anti-race teardown, фикс NRE) — перенос из FundingSignal (все боты процесса).

### 0.5.0 / Scanner 0.4.0 (2026-07-19) — TradFi trading
- Порт PricePNL / Smart Money single-leg: `TradFiSessionClock`, `TradFiTradabilityGate`, registry Default + UNH.
- Scanner: Skip On/Off; Auto Update TradFi Coins; Manual и catalog_empty фильтруются при Skip On.
- Executor вкладка **TradFi**: Skip (default On), entry buffers, Max TradFi Open, Halt force-close.
- Crypto и TradFi могут быть открыты одновременно; лимит только Max TradFi Open.
- Анти-паттерн: не торговать TradFi при Skip=Off без session/halt.

### 0.4.1 (2026-07-16)
- Executor memory: `_screeners.Clear` в DeleteBot.
- Core: `BotTabScreener` null-safe TryCreateTab / UpdateTabSettings / TabIsAlive; purge зомби Connector==null даже при `allowDeleteOrphanTabs=false`.

### 0.4.0 (2026-07-16)
- Executor multi-screener (N=`Exchange Count`) + CSV on-demand provision (PricePNL pattern).
- RUNBOOK §D обновлён: один бот, N screener'ов вместо N инстансов.

### 0.3.0 (2026-07-14)
- Интеграция parallel deliverables: scanner + executor + snapshot/calibration.
- Memory audit; compact ScannerBot source; versions/README/rules.
- Unit tests: pattern logic, CSV, executor support, calibration.

### 0.2.0
- Scanner REST → CSV; Executor paper; Support Evaluate/CSV.

### 0.1.0
- Pure `PumpDumpLeadingSignalLogic` + event-study helpers.
