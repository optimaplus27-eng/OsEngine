# Pump/Dump Leading — подключение бирж / screener / калибровка

Версии: Scanner/Executor **0.3.0**, Collector **0.1.1**.  
Старт OsEngine: `.\scripts\Start-TestOsEngine.ps1` (single-instance guard — откажет, если уже запущен другой `OsEngine.exe`).

---

## A. Серверы (биржи) в OsEngine

Нужны **futures/perp** коннекторы (не spot):

| Exchange Id (в ботах) | Сервер OsEngine (типично) |
|----------------------|---------------------------|
| `binance` | Binance Futures |
| `bybit` | Bybit |
| `okx` | OKX |
| `bitget` | Bitget |

1. Market → подключить серверы → статус Connected.
2. Для paper executor нужны котировки (стакан) на вкладках screener — API keys с правом market data (торговля не обязательна при `Paper Trading = true`).
3. Scanner и Collector ходят в **публичный REST** — серверы OsEngine им не обязательны, но Exchange Id должны совпадать с CSV (`binance` / `bybit` / …).

---

## B. Три бота — роли

| Бот | Screener? | Пишет | Читает |
|-----|-----------|-------|--------|
| `PumpDumpLeadingScannerBot` | да (N=Exchange Count, только Server mapping как v140; скан REST) | `pump_dump_signals.csv` | — |
| `PumpDumpLeadingExecutorBot` | **да** | paper open store | тот же CSV |
| `PumpDumpSnapshotCollectorBot` | нет (REST) | `snapshots_yyyyMMdd.csv` | — |

Пути по умолчанию:

- Signals: `C:\FundingArbitrageSignalsBot\data\signals\pump_dump_signals.csv`
- Snapshots: `C:\FundingArbitrageSignalsBot\data\snapshots\pump_dump\`

Не путать с `current.csv` (carry) и `smart_money_signals.csv`.

---

## C. Scanner (writer)

1. Добавить бота **PumpDumpLeadingScannerBot**.
2. **Exchange Mapping:** `Exchange Count` = 2–4; `Exchange Id 1..N` = `binance`, `bybit`, … (как в таблице A).
3. **Coin Source:** `Exchange Catalog` (рекомендуется) или `Manual` + `Coin List (CSV)`.
4. `Signals Output Path` — путь выше.
5. `Scan Interval (min)` = 15.
6. `Regime = On`.
7. Логи: init `✅ PumpDumpLeadingScannerBot v0.4.0`, затем циклы скана.  
   CSV может оставаться только с header, пока нет `IsTradeable` сетапов — это нормально.
   TradFi: `Skip TradFi Perps = On` (default) + Auto Update; Manual list тоже фильтруется.

---

## D. Executor + screener (paper) — multi-screener v0.5.0

**Важно:** один `BotTabScreener` = **один** Server. В боте создаётся **N screener'ов** = `Exchange Count` (паттерн PricePNL). Смешивать Binance+Bybit в одном screener UI по-прежнему нельзя — поэтому вкладки разные.

### Один executor на все биржи

| Screener вкладка бота | Server в UI | Exchange Id |
|----------------------|-------------|-------------|
| Screener 1 | Binance Futures | `binance` |
| Screener 2 | Bybit | `bybit` |
| Screener 3 | OKX | `okx` |
| Screener 4 | Bitget | `bitget` |

Все читают **один** `pump_dump_signals.csv`. Сигнал `exchange=bybit` → provision/открытие только на Screener 2.

### Настройка

1. Добавить **PumpDumpLeadingExecutorBot** (пересоздать бота, если был старый с 1 screener).
2. **До** первого Accept: `Exchange Count = 2..4` (число screener'ов фиксируется при создании бота).
3. Exchange Mapping: `Exchange Id 1=binance`, `Id 2=bybit`, … + Symbol Example (`BTCUSDT` / OKX `BTC-USDT-SWAP`).
4. **Settings:** `Paper Trading = true`, общий Signals Path, `Regime = Off`.
5. **TradFi** (вкладка): default `Skip TradFi Perps = On`. Для торговли TradFi — `Off` + buffers / Max TradFi Open / Halt force-close (не отключать halt).
6. Для **каждого** screener в UI бота: выбрать свой Server → Accept (бумаги Select All **не** обязательны).
7. `Regime = On`. Монеты из CSV подтянутся on-demand (`📎 Provision: COIN → exchange`).

### Если в логе `вкладка не найдена`

- Screener N не привязан к Server биржи `Exchange Id N`
- Или инструмент отсутствует в `server.Securities` (delist) → session exclusion

**Как матчится:** `exchange` из CSV → индекс screener → `EnsureCoinProvisioned` → вкладка на этом screener.

---

## E. Snapshot Collector (для hit-rate)

Без снапшотов калибровка невозможна. Сейчас каталог может быть пустым — collector нужно крутить **7–14 дней**.

1. Добавить **PumpDumpSnapshotCollectorBot** (или `.\scripts\Setup-PumpDumpSnapshotCollector.ps1`).
2. `Snapshot Output Dir` = `C:\FundingArbitrageSignalsBot\data\snapshots\pump_dump`
3. `Exchange Count` / `Exchange Id` — те же, что исследуете (часто binance+bybit+okx+bitget).
4. **`Coin Source` = Exchange Catalog** (default v0.1.4+) — universe как у PD Scanner (`Catalog Min Exchanges=2`, Skip TradFi On, Light Pass On). Manual CSV — только fallback. **Max Deep Coins=80**, Phase Offset **12**.
5. `Fetch Market Metrics (OI/L/S) = true`
6. `Scan Interval (min)` = 15 (для калибровки 60/240 мин лучше ≤15); Phase Offset = **12**.
7. `Regime = On`.
8. Проверка: в логе `📋 PumpDump snapshot universe: N монет` и `📥 … deep≤80 … source=catalog/minEx=2`; слоты `:12/:27/:42/:57`.

На collect: `price_change_pct=0`, `volume_spike_ratio=1.0` — forward return считается по серии `mark_price`.

---

## F. Калибровка hit-rate (offline)

Когда есть ≥1–2 суток снапшотов (лучше 7–14):

```powershell
cd "C:\OsEngine-master"
.\scripts\Invoke-PumpDumpCalibration.ps1
# опции:
.\scripts\Invoke-PumpDumpCalibration.ps1 -LookbackDays 14 -HorizonMinutes 60 -MinMovePct 1.5
.\scripts\Invoke-PumpDumpCalibration.ps1 -LookbackDays 14 -HorizonMinutes 240 -Sweep
```

Скрипт:

1. Грузит `LoadLastDays` из archive.
2. Считает `Calibrate` (hit-rate overall / by pattern / by bias / by exchange).
3. Опционально `SweepThresholds` (MinCompositeScore × ExtremeFundingAbs).
4. Пишет analysis CSV в  
   `C:\FundingArbitrageSignalsBot\data\snapshots\pump_dump\analysis_hitrate_*.csv`

**Критерий «паттерн живой» (ориентир):** hit-rate ≥ 55–60% при `|move| ≥ MinMovePct`, отдельно majors vs альты.

Пороги из Best sweep можно перенести в параметры Scanner (`Min Composite Score`, `Extreme Funding Abs`).

---

## G. Чеклист «почему нет сделок»

| Симптом | Что проверить |
|---------|----------------|
| CSV только header | Scanner Regime On? REST OK? пороги слишком жёсткие? |
| `вкладка не найдена` | Screener: монета + сервер биржи; Symbol Example; Exchange Id |
| CSV есть, paper нет | Confirm Cycles; Max Signal Age; Min Composite; Paper=true; Regime On |
| Нет снапшотов | Collector Regime On; путь Output Dir; Coin List не пустой |
| Hit-rate = 0 / нет tradeable | мало данных; горизонт больше длины архива; пороги режут всё |

---

## H. Безопасность процессов

```powershell
.\scripts\Stop-TestOsEngine.ps1   # только TEST
.\scripts\Start-TestOsEngine.ps1
```

Не использовать `taskkill /F /IM OsEngine.exe` — убьёт live.
