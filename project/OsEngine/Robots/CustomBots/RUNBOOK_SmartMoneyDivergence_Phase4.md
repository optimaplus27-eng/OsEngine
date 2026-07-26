# Phase 4 Runbook — Smart Money Divergence (24h paper)

Операционный прогон для **SmartMoneyDivergenceScannerBot** v1.3.0 + **SmartMoneyDivergenceExecutorBot** v1.5.5.

Конфигурация под **4 биржи** (Binance Futures, Bybit, OKX, BitGet) + дефолты ботов.

См. также: [`README_SmartMoneyDivergence.md`](README_SmartMoneyDivergence.md), [`VERSION_SmartMoneyDivergence.txt`](VERSION_SmartMoneyDivergence.txt), [`PHASE4_SESSION.md`](PHASE4_SESSION.md).

**Результат сессии 2026-07-13 → 2026-07-16:** **PASS** (paper). Детали — в `PHASE4_SESSION.md`.

---

## 0. Цель Phase 4

Подтвердить end-to-end pipeline за 24 часа **без реальных ордеров**:

```
Scanner (REST) → smart_money_signals.csv → Executor (paper) → UI + TradeHistory
```

**Pass:** ≥1 полный цикл `[PAPER] LONG/SHORT` → `[PAPER] CLOSED`, CSV свежий, UI корректен, нет утечек таймеров.

**Сессия TEST (PASS):** confirm 2/2; multi-position paper; SL/TP/OnlyClose; restart `♻️ paper restored`; provision IsOn (v1.5.5); Exchange Catalog + Min Composite 0.45; 24h+ без crash.

---

## 1. Pre-flight (T−30 мин)

### 1.1 Сборка и каталоги

```powershell
# Только TEST-инстанс (live C:\OsEngine-master не трогать):
cd C:\OsEngine-master` — TEST
.\scripts\Stop-TestOsEngine.ps1
dotnet build project\OsEngine\OsEngine.csproj -c Debug
.\scripts\Start-TestOsEngine.ps1
```

Или bat: `project\OsEngine\bin\Debug\start_test_osengine_robots_light.bat`  
Или: `.\scripts\Start-SmartMoneyPhase4.ps1` (build + Start-TestOsEngine).

**Не использовать** `taskkill /F /IM OsEngine.exe` — грубое снятие процесса; используйте `Stop-TestOsEngine.ps1` (по пути дерева).

Создать каталоги (если нет):

```
C:\FundingArbitrageSignalsBot\data\signals\
C:\FundingArbitrageSignalsBot\data\snapshots\
```

### 1.2 Коннекторы OsEngine

| Screener | Коннектор | Статус |
|----------|-----------|--------|
| Scanner Ex 1 | **Binance Futures** (USDT-M) | Connect, API ok |
| Scanner Ex 2 | **Bybit** (linear USDT) | Connect, API ok |
| Scanner Ex 3 | **OKX** (SWAP) | Connect, API ok |
| Scanner Ex 4 | **BitGet** (USDT-FUTURES) | Connect, API ok |

> Scanner использует **только REST** для метрик; коннекторы нужны для OI batch и общей инфраструктуры OsEngine. Executor **обязательно** нужен connect + bid/ask на своей бирже.

### 1.3 Playwright (если CoinGlass)

Первый запуск CoinGlass может установить Playwright автоматически. Для Phase 4 рекомендуется **Manual** universe (см. §3) — меньше шума, быстрее старт.

---

## 2. Архитектура на Phase 4

### Вариант A — минимальный (рекомендуется для Day 1)

| Бот | Кол-во | Биржа |
|-----|--------|-------|
| `SmartMoneyDivergenceScannerBot` | 1 | все 4 (REST) |
| `SmartMoneyDivergenceExecutorBot` | 1 | **binance** |

### Вариант B — полная матрица (Day 2–3, опционально)

| Бот | Exchange Id |
|-----|-------------|
| `SmartMoneyDivergenceExecutorBot` #1 | binance |
| `SmartMoneyDivergenceExecutorBot` #2 | bybit |
| `SmartMoneyDivergenceExecutorBot` #3 | okx |
| `SmartMoneyDivergenceExecutorBot` #4 | bitget |

Каждый executor — **свой screener** на соответствующем коннекторе. Max 1 позиция **на бота** (итого до 4 paper-позиций).

---

## 3. Scanner — параметры

**Бот:** `SmartMoneyDivergenceScannerBot`  
**Имя:** `SM-Scanner-Phase4`

### Settings

| Параметр | Значение Phase 4 | Комментарий |
|----------|------------------|-------------|
| **Regime** | `On` | |
| **Exchange Count** | `4` | N screener-вкладок (Server mapping, как v140); скан — REST Catalog |
| **Signals Output Path** | `C:\FundingArbitrageSignalsBot\data\signals\smart_money_signals.csv` | |
| **Scan Interval (min)** | `15` | CSV обновляется ≤15 мин |
| **API Request Delay (ms)** | `300` | 4 биржи × N монет |
| **Scan Hang Timeout (min)** | `20` | |

### Coin Universe (Phase 4 — Manual)

| Параметр | Значение |
|----------|----------|
| **Coin Source** | `Manual` |
| **Coin List (CSV)** | `BTC,ETH,SOL,BNB,XRP,DOGE,AVAX,LINK` |

> 8 ликвидных монет — достаточно для сигналов на всех 4 биржах без перегрузки REST.

*(После pass Manual → переключить на CoinGlass, Top N = 30.)*

### Exchange Mapping

| Параметр | Значение |
|----------|----------|
| **Exchange Id 1** | `binance` |
| **Exchange Id 2** | `bybit` |
| **Exchange Id 3** | `okx` |
| **Exchange Id 4** | `bitget` |
| **Commission Ex 1–4 %** | `0.05` | |

### Signal Filters

| Параметр | Значение |
|----------|----------|
| **Min Composite Score** | `0.45` |
| **Top Min L/S Ratio** | `1.2` |
| **Signal TTL (min)** | `60` |

### Ожидаемые логи (System/User)

```
✅ SmartMoneyDivergenceScannerBot v1.2.0 инициализирован
📤 SmartMoney CSV: N сигналов → C:\...\smart_money_signals.csv (… universe=Manual/manual)
```

Первый scan — через ≤15 мин после `Regime=On`.

---

## 4. Executor — параметры (Вариант A, binance)

**Бот:** `SmartMoneyDivergenceExecutorBot`  
**Имя:** `SM-Executor-Binance-Phase4`

### Settings

| Параметр | Значение Phase 4 |
|----------|------------------|
| **Regime** | `On` |
| **Paper Trading** | `true` |
| **Signals Path** | `C:\FundingArbitrageSignalsBot\data\signals\smart_money_signals.csv` |
| **Exchange Id** | `binance` |

### Open Filters

| Параметр | Значение |
|----------|----------|
| **Re-fetch L/S Before Entry** | `true` |
| **Min Composite Score** | `0.45` |
| **Max Signal Age (min)** | `10` |
| **Confirm Cycles** | `2` |
| **Reentry Cooldown (min)** | `60` |
| **API Request Delay (ms)** | `300` |
| **Slippage %** | `0.05` |

### Exit

| Параметр | Значение Phase 4 | Комментарий |
|----------|------------------|-------------|
| **Stop Loss %** | `2` | |
| **Take Profit %** | `4` | |
| **Trailing Stop %** | `0` | off на первый прогон |
| **Funding Flip Exit** | `false` | off на первый прогон |
| **Max Hold (hours)** | `48` | за 24h вряд ли сработает |

### Volume (paper)

| Параметр | Значение |
|----------|----------|
| **Volume type** | `Contracts` |
| **Volume** | `1` |

> `Contracts` — предсказуемый paper PnL без зависимости от портфеля.

### Screener executor (Binance Futures)

На screener добавить вкладки (те же монеты, что в scanner):

```
BTC/USDT, ETH/USDT, SOL/USDT, BNB/USDT, XRP/USDT, DOGE/USDT, AVAX/USDT, LINK/USDT
```

**Connect** → дождаться bid/ask на каждой вкладке.

---

## 5. Executor — Вариант B (bybit / okx / bitget)

Для каждого дополнительного executor — **только** меняется `Exchange Id` и screener:

| Executor | Exchange Id | Коннектор screener | Symbol format |
|----------|-------------|-------------------|---------------|
| #2 | `bybit` | Bybit linear | `BTC/USDT` … |
| #3 | `okx` | OKX SWAP | `BTC/USDT` … |
| #4 | `bitget` | BitGet USDT-FUTURES | `BTC/USDT` … |

Остальные параметры — **идентичны** §4.

---

## 6. Порядок запуска (T+0)

```
1. OsEngine → Connect коннектор **executor** screener (scanner screener не нужен с v1.2.0)
2. SM-Scanner-Phase4 → Regime = On
3. Дождаться первого 📤 SmartMoney CSV (≤15 мин)
4. Проверить файл smart_money_signals.csv (не пустой, есть exchange=binance)
5. SM-Executor-Binance-Phase4 → Connect screener → Regime = On
6. Открыть вкладки UI: Signals | Paper Positions | PNL Report
```

**Не запускать** carry-trade боты на тот же CSV — Smart Money использует отдельный файл (`smart_money_signals.csv`, не `current.csv`).

---

## 7. Таймлайн проверок

### T+15 мин — Scanner alive

| Check | Как |
|-------|-----|
| CSV создан/обновлён | `smart_money_signals.csv` mtime ≤ 15 мин |
| Есть строки `exchange=binance` | открыть CSV |
| Лог scanner | `📤 SmartMoney CSV: N сигналов` |

### T+30 мин — Executor читает CSV

| Check | Лог / UI |
|-------|----------|
| Fingerprint | `📥 SmartMoney CSV: N сигналов` (System) |
| Signals tab | строки со статусами `OK` / `LOW` / `STALE` |
| Status bar | `regime=On`, `paper=true`, `confirm=0/2` |

### T+0…24h — Entry pipeline

Цепочка при валидном сигнале (poll 5 сек):

```
OK → CONFIRM 1/2 → CONFIRM 2/2 → READY → [PAPER] LONG/SHORT
```

| Этап | Лог | Время |
|------|-----|-------|
| Confirm | `⏳ SmartMoney confirm 1/2` | ~5 сек |
| Confirm | `⏳ SmartMoney confirm 2/2` | ~10 сек |
| Entry | `[PAPER] LONG BTC/USDT @ binance score=…` (Trade) | |
| Block | `⛔ SmartMoney entry blocked: …` | нормально, если L/S устарел |

### T+… — Exit pipeline

| Триггер | Лог |
|---------|-----|
| SL / TP / collapse | `[PAPER] CLOSED SYMBOL — stop loss …` / `take profit …` / `divergence collapse` |
| TradeHistory | `📊 SmartMoney TradeHistory: …` |
| PNL Report | новая строка в отчёте |

### T+24h — Stability

| Check | Критерий |
|-------|----------|
| Scan cycles | ≥96 обновлений CSV (24h / 15min) или ≥1 успешный scan/час |
| Memory | OsEngine стабилен, нет роста RAM |
| Timers | после DeleteBot бота — нет зависших процессов |
| OnlyClose test | `Regime=OnlyClose` → закрывает paper, не открывает новых |

---

## 8. Чеклист Phase 4

### 8.1 Сессия 2026-07-13 → 2026-07-16 (TEST) — **PASS**

```
Дата начала: 2026-07-13   Завершение: 2026-07-16 ~04:40 UTC
Версии: Scanner 1.3.0 / Executor 1.5.5
Боты UI: SmScanner + SmExecutor

[x] Scanner Regime=On, REST 4 биржи (Exchange Catalog)
[x] CSV путь совпадает у scanner и executor
[x] Scan: ~22–24 сигнала, composite ≥ 0.45
[x] Executor Regime=On, Paper=true, Exchange Id=binance
[x] Screener + on-demand provision (v1.5.4/1.5.5 IsOn)
[x] Confirm 1/2 → 2/2 в логе
[x] [PAPER] LONG (много символов)
[x] Paper Positions / Max Open=4
[x] [PAPER] CLOSED: SL / TP / OnlyClose
[x] TradeHistory: smart_money_trades.csv
[ ] Signals UI / PNL Report UI — не блокирует PASS (логика по логам)
[x] OnlyClose: закрыл без re-entry
[x] Restart: ♻️ paper restored (multi-position)
[x] Smart Money unit-тесты green
[x] 24h+ без crash / hang scan

PASS / FAIL: PASS (paper)
Заметки: smoke 0.40 снят → 0.45; live smoke не входил в Phase 4
```

Полный лог сессии: [`PHASE4_SESSION.md`](PHASE4_SESSION.md).

### 8.2 Шаблон для повторного прогона

```
Дата начала: ___________   Оператор: ___________

[ ] Scanner Regime=On, 4 биржи подключены
[ ] CSV путь совпадает у scanner и executor
[ ] Первый scan: ___:___ UTC, N сигналов = ___
[ ] Executor Regime=On, Paper=true, Exchange Id=binance
[ ] Screener / provision: вкладки готовы
[ ] Signals UI: статусы отображаются
[ ] Confirm 1/2 → 2/2 в логе
[ ] [PAPER] LONG или SHORT: символ=___ время=___
[ ] Paper Positions: PnL% обновляется
[ ] [PAPER] CLOSED: причина=___ время=___
[ ] TradeHistory: smart_money_trades.csv запись есть
[ ] PNL Report: сделка в таблице
[ ] OnlyClose: закрыл без re-entry
[ ] Restart: ♻️ paper restored
[ ] dotnet build + Smart Money unit-тесты green
[ ] 24h без crash / hang scan

PASS / FAIL: ___
Заметки: ___________________________________________
```

---

## 9. Типичные проблемы

| Симптом | Причина | Действие |
|---------|---------|----------|
| `вкладка не найдена для SYMBOL` | Нет вкладки / `IsOn=false` в SecuritiesNames | v1.5.5 provision включает IsOn; иначе Connect Binance + дождаться Securities |
| `entry blocked: stale` | Сигнал старше 10 мин | Уменьшить Scan Interval или поднять Max Signal Age до 15 (только для теста) |
| `entry blocked: live direction mismatch` | L/S изменился после CSV | Ожидаемо — анти-шум работает |
| CSV пустой / 0 сигналов | Нет дивергенции на монетах | Расширить Coin List (Phase4: 8 монет; расширенный smoke: +ADA,LTC,UNI,AAVE,APT,ARB,OP,SUI,NEAR) или подождать следующий scan |
| CoinGlass пуст | Playwright / сеть | Fallback на Manual list |
| `scan watchdog: abort` | Долгий REST | Увеличить Scan Hang Timeout до 30 |
| Нет `[PAPER]` за 24h | Строгие фильтры | Проверить CSV: есть ли `exchange=binance` + composite ≥ 0.45 |

### Ускоренный smoke-test (опционально, 1–2 ч)

Если за 6+ часов нет входа — **временно** для одного прогона:

| Параметр | Smoke | Вернуть после |
|----------|-------|---------------|
| Min Composite Score | `0.40` | `0.45` |
| Coin List | `BTC,ETH` only | полный список |

Не снижать Confirm Cycles ниже 2 — это часть валидации.

---

## 10. Файлы для мониторинга

| Файл | Назначение |
|------|------------|
| `C:\FundingArbitrageSignalsBot\data\signals\smart_money_signals.csv` | Сигналы scanner |
| `C:\FundingArbitrageSignalsBot\data\snapshots\oi_snapshots.csv` | OI 24h change |
| `project\OsEngine\bin\Debug\Engine\Log\TradeHistory\smart_money_trades.csv` | Закрытые paper/live сделки |
| Лог бота в OsEngine UI | Confirm, entry, exit, blocks |

---

## 11. После PASS → осторожный live

1. `Paper Trading = false` на **одном** executor (binance)
2. `Volume type = Contracts`, `Volume = 1` (минимум)
3. `Trailing Stop % = 1.5`, `Funding Flip Exit = true` — по желанию
4. Scanner → `Coin Source = CoinGlass`, `Top N = 30`
5. Мониторить 48h: TradeHistory + PNL Report + биржевые позиции

---

## 12. Рекомендуемый план на 3 дня

| День | Scope |
|------|-------|
| **Day 1** | Вариант A: scanner (4 биржи REST) + 1 executor (binance), Manual 8 монет |
| **Day 2** | Вариант B: +3 executor (bybit, okx, bitget) — если Day 1 PASS |
| **Day 3** | CoinGlass universe + повтор 24h paper |
