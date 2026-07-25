# Phase 4 Session Log

**Старт:** 2026-07-13 10:30 UTC  
**Завершение:** 2026-07-16 ~04:40 UTC  
**Runbook:** [RUNBOOK_SmartMoneyDivergence_Phase4.md](RUNBOOK_SmartMoneyDivergence_Phase4.md)  
**Вариант:** A (scanner 4 биржи REST + executor binance)  
**Версии:** Scanner **1.3.0** / Executor **1.5.5**  
**Репо:** `C:\OsEngine-master — TEST` (ветка `feat/smart-money-executor-v1.5.1`)  
**Live-репо (не трогать):** `C:\OsEngine-master` — отдельный `OsEngine.exe` для pricePNL  
**Статус:** **PASS** (paper)

---

## Два OsEngine.exe (обязательно)

| Репо | Exe | При отладке / Phase 4 |
|------|-----|------------------------|
| **TEST** | `C:\OsEngine-master — TEST\project\OsEngine\bin\Debug\OsEngine.exe` | **останавливать** перед rebuild (`Stop-TestOsEngine.ps1`) |
| **Live** | `C:\OsEngine-master\project\OsEngine\bin\Debug\OsEngine.exe` | **не останавливать** |

**Старт TEST** (live из `C:\OsEngine-master` может работать параллельно):

```powershell
.\scripts\Start-TestOsEngine.ps1
```

```bat
project\OsEngine\bin\Debug\start_test_osengine_robots_light.bat
```

Остановка TEST: `.\scripts\Stop-TestOsEngine.ps1`

---

## Pre-flight

- [x] Каталоги `C:\FundingArbitrageSignalsBot\data\signals` и `snapshots`
- [x] Init-лог: `SmartMoneyDivergenceScannerBot v1.3.0` + `SmartMoneyDivergenceExecutorBot v1.5.5`
- [x] Smart Money unit-тесты green (48+ passed)
- [x] Start/Stop TEST без kill live (`Start-TestOsEngine` / `Stop-TestOsEngine`)

---

## Боты в OsEngine

| Бот | Имя в UI | Regime | Создан |
|-----|----------|--------|--------|
| Scanner | `SmScanner` | **On** | [x] |
| Executor | `SmExecutor` | **On** (paper) | [x] |

### Scanner — итоговые параметры (PASS)

| Параметр | Значение |
|----------|----------|
| Regime | On |
| Exchange Count | 4 |
| Signals Output Path | `C:\FundingArbitrageSignalsBot\data\signals\smart_money_signals.csv` |
| Scan Interval (min) | 15 |
| Coin Source | **Exchange Catalog** (после smoke Manual) |
| Min Composite Score | **0.45** (smoke 0.40 снят 2026-07-15) |
| Exchange Id 1–4 | binance, bybit, okx, bitget |

### Executor — итоговые параметры (PASS)

| Параметр | Значение |
|----------|----------|
| Regime | On |
| Paper Trading | **true** |
| Signals Path | тот же CSV |
| Exchange Count | **1** |
| Exchange Id 1 | binance |
| Symbol Example Ex 1 | BTCUSDT |
| Max Open Positions | 4 |
| Confirm Cycles | 2 |
| Min Composite Score | **0.45** |
| Volume type | **Contracts** |
| Volume | 1 |
| Screener | Binance Futures + on-demand provision (v1.5.4/1.5.5) |

---

## Чеклист Phase 4 (v1.5.5) — PASS

```
Дата начала: 2026-07-13   Завершение: 2026-07-16 ~04:40 UTC

[x] Scanner Regime=On, REST 4 биржи
[x] CSV путь совпадает у scanner и executor
[x] Scan: catalog universe≈535, ~22–24 сигнала при composite≥0.45
[x] Executor Regime=On, Paper=true, Exchange Count=1, binance
[x] Screener + provision: вкладки досоздаются / IsOn=true
[x] Confirm 1/2 → 2/2 в логе
[x] [PAPER] LONG (много символов: ALLO, ZBT, BONK, PENGU, …)
[x] Paper Positions / runtime slots (Max Open=4)
[x] [PAPER] CLOSED: stop loss / take profit / OnlyClose
[x] TradeHistory: smart_money_trades.csv
[ ] Signals UI / PNL Report UI — не блокирует (логика подтверждена логами)
[x] OnlyClose: закрыл без re-entry (14.07, 15.07)
[x] Restart executor: ♻️ paper restored (multi-position, многократно)
[x] v1.5.5: provision IsOn=true (📎 … IsOn=true)
[x] v1.5.4: on-demand provision из CSV
[x] v1.5.3: нет poll overlap storm (⏭️ редко OK)
[x] 24h+ без crash / hang scan (13→16.07)
[x] Smoke снят: Min Composite 0.45 (scanner + executor)

PASS / FAIL: PASS
```

**Быстрая проверка:** `.\scripts\Invoke-SmartMoneyPhase4Check.ps1` (опционально; emoji-encoding может ломать script)

---

## Milestones

| Время (UTC) | Событие | OK |
|-------------|---------|-----|
| 2026-07-11 | Prev session: CSV + `[PAPER] LONG GPS` | [x] |
| 2026-07-13 | v1.5.3 / v1.5.4 build + commit | [x] |
| 2026-07-14 | Catalog smoke: 23 сигнала; provision IsOn fix v1.5.5 | [x] |
| 2026-07-14 | `[PAPER]` open/close SL; OnlyClose ×4 | [x] |
| 2026-07-14–16 | Restart `♻️ paper restored` (multi) | [x] |
| 2026-07-15 | Smoke снят (composite 0.45); OnlyClose ×4 | [x] |
| 2026-07-15 | TP +4% (M, US, ETHFI, BANK) | [x] |
| 2026-07-16 ~04:40 | Phase 4 paper **PASS** | [x] |

---

## Заметки

```
2026-07-13 — SMOKE Min Composite 0.40 (временно)
2026-07-14 — Exchange Catalog; provision IsOn=false → v1.5.5 fix
2026-07-15 — smoke снят → Min Composite 0.45
2026-07-16 — PASS paper; live smoke не входил в Phase 4
```

---

## Итог

**PASS / FAIL:** **PASS** (paper)  
**Завершение:** 2026-07-16 ~04:40 UTC  

Опционально далее: короткий live smoke (`Paper Trading=false`, 1 контракт) или оставить paper на наблюдение.
