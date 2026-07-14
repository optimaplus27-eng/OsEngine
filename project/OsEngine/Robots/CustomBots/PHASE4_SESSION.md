# Phase 4 Session Log

**Старт:** 2026-07-13 10:30 UTC  
**Runbook:** [RUNBOOK_SmartMoneyDivergence_Phase4.md](RUNBOOK_SmartMoneyDivergence_Phase4.md)  
**Вариант:** A (scanner 4 биржи REST + executor binance)  
**Версии:** Scanner **1.3.0** / Executor **1.5.5**  
**Репо:** `C:\OsEngine-master — TEST` (ветка `feat/smart-money-executor-v1.5.1`)  
**Live-репо (не трогать):** `C:\OsEngine-master` — отдельный `OsEngine.exe` для pricePNL  
**Статус:** IN PROGRESS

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
- [ ] `.\scripts\Start-SmartMoneyPhase4.ps1` (build + launch OsEngine из TEST)
- [ ] Init-лог: `SmartMoneyDivergenceScannerBot v1.3.0` + `SmartMoneyDivergenceExecutorBot v1.5.5`
- [ ] Smart Money unit-тесты green (43 passed)

---

## Боты в OsEngine

| Бот | Имя в UI | Regime | Создан |
|-----|----------|--------|--------|
| Scanner | `SM-Scanner-Phase4` | Off → **On** | [ ] |
| Executor | `SM-Executor-Binance-Phase4` | Off → **On** | [ ] |

### Scanner — ключевые параметры

| Параметр | Значение |
|----------|----------|
| Regime | On |
| Exchange Count | 4 |
| Signals Output Path | `C:\FundingArbitrageSignalsBot\data\signals\smart_money_signals.csv` |
| Scan Interval (min) | 15 |
| Coin Source | **Manual** (Phase 4 Day 1) |
| Coin List (CSV) | `BTC,ETH,SOL,BNB,XRP,DOGE,AVAX,LINK,ADA,LTC,UNI,AAVE,APT,ARB,OP,SUI,NEAR` (16) |
| Exchange Id 1–4 | binance, bybit, okx, bitget |

### Executor — ключевые параметры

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
| Volume type | **Contracts** |
| Volume | 1 |
| Screener | Binance Futures: **16 монет** (как Coin List), Connect, bid/ask > 0 |

---

## Чеклист Phase 4 (v1.5.5)

```
Дата начала: 2026-07-13   Оператор: ___________

[ ] Scanner Regime=On, REST 4 биржи
[ ] CSV путь совпадает у scanner и executor
[ ] Первый scan: ___:___ UTC, N сигналов = ___
[ ] Executor Regime=On, Paper=true, Exchange Count=1, binance
[ ] Screener: 8 монет, bid/ask > 0
[ ] Signals UI: статусы OK / CONFIRM / READY
[ ] Confirm 1/2 → 2/2 в логе
[ ] [PAPER] LONG или SHORT: символ=___ время=___
[ ] Paper Positions: несколько строк, PnL% обновляется
[ ] [PAPER] CLOSED: причина=___ время=___
[ ] TradeHistory: smart_money_trades.csv
[ ] PNL Report: сделка в таблице
[ ] OnlyClose: закрыл без re-entry
[ ] Restart executor: ♻️ paper restored (multi-position)
[ ] v1.5.5: provision IsOn=true для выключенных в SecuritiesNames (📎 … IsOn=true)
[ ] v1.5.4: provision из CSV без Select All (📎 SmartMoney provision в логе)
[ ] v1.5.3: нет poll overlap storm (⏭️ редко OK)
[ ] 24h без crash / hang scan

PASS / FAIL: ___
```

**Быстрая проверка:** `.\scripts\Invoke-SmartMoneyPhase4Check.ps1`

---

## Milestones

| Время (UTC) | Событие | OK |
|-------------|---------|-----|
| 2026-07-11 09:52 | Первый `📤 SmartMoney CSV` (2 сигнала, CoinGlass) — prev session | [x] |
| 2026-07-11 09:49 | `📥 SmartMoney CSV` в executor — prev session | [x] |
| 2026-07-11 09:54 | `[PAPER] LONG GPS/USDT` — prev session | [x] |
| 2026-07-14 | v1.5.5 IsOn provision fix + memory audit + build | [ ] |
| 2026-07-13 | v1.5.4 provision + memory audit + build | [x] |
| 2026-07-13 | v1.5.3 build + commit | [x] |
| | `⏳ confirm 2/2` | [ ] |
| | `[PAPER] CLOSED` | [ ] |
| | TradeHistory запись | [ ] |
| | OnlyClose test | [ ] |
| | Restart paper restore | [ ] |
| 2026-07-14 ~10:30 | 24h complete | [ ] |

---

## Заметки

```
2026-07-13 ~15:16 UTC — SMOKE (временно, вернуть после pass):
  Scanner: Regime=On, Coin Source=Manual, Min Composite 0.40
  Executor: Min Composite Score 0.40
  Confirm Cycles = 2 (не трогали)
2026-07-13 ~15:35 UTC — RUNBOOK §9: Coin List расширен до 16 монет
  (Phase4 base 8 + ADA,LTC,UNI,AAVE,APT,ARB,OP,SUI,NEAR)
  Executor screener: добавить вкладки для новых монет на Binance
  Подхват scanner: Regime Off → On (или перезапуск SmScanner)
  Вернуть после pass: composite 0.45; Coin List — по решению (8 или Catalog)
```

---

## Итог

**PASS / FAIL:** ___  
**Завершение:** ___ UTC
