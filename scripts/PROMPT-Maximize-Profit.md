# Промпт: максимизация прибыли carry-trade бота

Скопируйте блок ниже в Cursor Agent (или другой AI-ассистент) для анализа результатов и подбора настроек UI.

---

## PROMPT (копировать отсюда)

```
# ЦЕЛЬ
Максимизация прибыли carry-trade бота FundingSignalCarryTradePNLBot на основе реальных финансовых результатов.

# КОНТЕКСТ
- Scanner: FundingShortListSignalCarryTradeBot → CSV сигналов
- Executor: FundingSignalCarryTradePNLBot (PricePNL) — ядро CarryTradeCore
- Стратегия: funding arbitrage (long spot/perp + short perp), settlement gate :55/:50 UTC
- Основной источник прибыли — модельный funding cash-flow (hold), не trading PNL при закрытии
- Версии: Core v1.6.74+, PNL v1.3.62+ (batch funding-window open, PNL Report, settlement summary)

# ЗАДАЧА
1. Собери и проанализируй финансовые результаты торговли за указанный период (по умолчанию — последние 7–14 дней).
2. На основании данных выбери 2–4 комбинации параметров UI с максимальной ожидаемой прибылью.
3. Для каждой комбинации укажи: значения параметров, ожидаемый эффект, риски, когда применять.
4. Выдели одну **рекомендуемую** комбинацию и одну **консервативную** (меньше armed/deadline).
5. Если данных недостаточно — явно укажи пробелы и что собрать дальше.

# ПАРАМЕТРЫ UI ДЛЯ ОПТИМИЗАЦИИ (только эти)
| Параметр | Допустимые значения |
|----------|---------------------|
| Min PNL % (after fees) | 0.01 – 0.05% (шаг 0.01) |
| Max Portfolio Exposure % | 50 – 80% |
| Priority Mode | Off / Score / Tier / **Best PNL** |
| Per Exchange Coin Mode | One coin only / Any coins |
| Global Coin Mode | One coin only / Any coins |
| Max Entry Price Spread Filter | On / Off |
| Max Entry Price Spread % | 0.8 – 2.0% (если фильтр On) |

Не меняй без отдельного запроса: Volume, Paper Trading, Exit After Hour, PNL Exit Before Minute Of Hour, Screener Count.

# ИСТОЧНИКИ ДАННЫХ (читать в указанном порядке)
1. **Текущие настройки UI**
   - `project/OsEngine/bin/Debug/Engine/PricePNLParametrs.txt`

2. **Закрытые сделки (приоритет)**
   - `project/OsEngine/bin/Debug/Engine/Log/TradeHistory/carry_trades.csv`
   - PNL Report UI в боте (если CSV есть): KPI, by_coin, by_exit_kind, recommendations

3. **Логи executor**
   - `project/OsEngine/bin/Debug/Engine/Log/PricePNLLog_*.txt`
   - Искать: `EXECUTE:`, `закрытие`, `settlement`, `PNL_funding=`, `PNL_trading=`, `Окно funding`, `отсеяно`, `фильтр Max Entry Price Spread`, `CarryTradeOpeningTimeout`, `OpeningFail`

4. **Funding ledger (открытые позиции)**
   - `project/OsEngine/bin/Debug/Engine/Log/FundingLedger/*.csv`
   - Агрегировать net funding USDT по монете и position_id

5. **Баланс**
   - `C:\FundingArbitrageSignalsBot\data\balances\snapshots.csv` (строки exchange=TOTAL)

6. **Сигналы скринера (опционально)**
   - `C:\FundingArbitrageSignalsBot\data\signals\current.csv`

# МЕТОД АНАЛИЗА
Выполни и зафиксируй в отчёте:

**A. Сводка PNL**
- Δ баланса TOTAL за период
- Σ funding PNL vs Σ trading PNL (closed + open model)
- Win rate закрытых сделок
- Доля exit: Hold / ArmedWin / ArmedDeadline / Forced

**B. По монетам**
- Топ-3 прибыльных и топ-3 убыточных (Σ PNL, count, hold/armed ratio)
- Монеты с churn (много OpeningFail / timeout / re-entry)

**C. По фильтрам входа**
- Сколько окон отсеяно: «PNL ниже минимума», «спред выше лимита», «нога не ready»
- Средний спред отсечённых vs прошедших (если есть в логах)

**D. По exposure**
- Сколько параллельных позиций в пике
- Коррелированные стеки (несколько SLX/GWEI одновременно)

# ПРАВИЛА ПОДБОРА ПАРАМЕТРОВ
Применяй эвристики на основе данных (не «на глаз»):

| Сигнал в данных | Направление настройки |
|-----------------|----------------------|
| funding >> trading, hold rate > 80% | можно ↑ Exposure; Priority → Best PNL |
| много armed-deadline (>30% закрытий) | ↑ Min PNL %; One coin only; Tier/Score |
| много «PNL ниже минимума» на прибыльных монетах | ↓ Min PNL % или ↑ Max Entry Spread % |
| отрицательный trading PNL при открытии | ↑ Min PNL %; Spread filter On |
| блокировки спредом на прибыльных (GWEI и т.п.) | ↑ Max Entry Spread % (осторожно, не >2%) |
| блокировки спредом на убыточных (LAB 4–6%) | Spread filter On, лимит 1.0–1.5% |
| дубли одной монеты / churn | Global + Per Exchange → One coin only |
| Priority Off + много кандидатов в окне | Priority → Best PNL |
| мало сделок при положительном PNL | ↓ Min PNL или ↑ Exposure |

# ФОРМАТ ВЫВОДА

## 1. Краткая сводка (3–5 предложений)
Период, Δ баланса, главный драйвер прибыли, главная проблема.

## 2. Таблица комбинаций

| # | Min PNL % | Exposure % | Priority | Per Exch | Global | Spread Filter | Spread % | Профиль |
|---|-----------|------------|----------|----------|--------|---------------|----------|---------|
| 1 | … | … | … | … | … | … | … | Рекомендуемый |
| 2 | … | … | … | … | … | … | … | Агрессивный |
| 3 | … | … | … | … | … | … | … | Консервативный |

## 3. Для каждой комбинации
- **Ожидаемый эффект** (1–2 предложения)
- **Риски**
- **Когда выбрать** (условие по метрикам)

## 4. Рекомендация №1
Точные значения всех 6–7 параметров + обоснование по цифрам из логов/ledger.

## 5. План A/B (опционально)
- Неделя 1: комбинация X → метрики для сравнения
- Неделя 2: комбинация Y
- Критерий победы: Σ PNL, win rate, armed %, сделок/день

## 6. Пробелы данных
Что отсутствует (например, пустой carry_trades.csv) и как закрыть пробел.

# ОГРАНИЧЕНИЯ
- Не предлагай менять код бота, если пользователь явно не просит.
- Не выдумывай цифры — только из файлов или явно помечай как оценку.
- Учитывай live capital (~$300–400) и Volume 20 USDT/leg при оценке exposure.
- Ответ на русском языке.

# ПАРАМЕТРЫ ЗАПУСКА (заполни при необходимости)
Период анализа: [например, 2026-06-27 — 2026-07-09]
Приоритет: [макс. прибыль / мин. риск / баланс]
Применить в PricePNLParametrs.txt: [да / нет]
```

---

## Быстрый вариант (одна строка)

```
Проанализируй PricePNLLog, FundingLedger, carry_trades.csv и snapshots.csv за последние 14 дней; подбери 3 комбинации UI (Min PNL %, Max Portfolio Exposure %, Priority Mode, Per Exchange Coin Mode, Global Coin Mode, Max Entry Price Spread %) для максимизации прибыли carry-trade бота; выведи таблицу + рекомендацию №1 с обоснованием по цифрам. Промпт: scripts/PROMPT-Maximize-Profit.md
```

## Связанные файлы

| Файл | Назначение |
|------|------------|
| `PricePNLParametrs.txt` | Текущие настройки UI |
| `FundingSignalCarryTradePnlReportSupport.cs` | Встроенные рекомендации PNL Report |
| `README_FundingCarryTradeBots.md` | Документация ботов |
| `Invoke-Phase4Check.ps1` | Валидация live-прогона |
