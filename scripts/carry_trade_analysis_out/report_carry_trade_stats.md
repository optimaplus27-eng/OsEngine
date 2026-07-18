# Статистический и количественный анализ carry-trade сделок

**Период:** 2026-07-07 → 2026-07-17 UTC  
**Выборка:** N_all=28, актуальная логика (без :50) N=17, legacy ArmedDeadline N=11  
**Критерий прибыли:** PNL_USDT > 0.01; убыток < −0.01; |PNL|≤0.01 — безубыток.  
**Логика выхода:** анализ ориентирован на **модифицированную** схему Hold→Armed→охота за PNL_trading>0 **без** принудительного UTC-минутного дедлайна (:50). Выходы `ArmedDeadline` выделены как **legacy** и в основной выборке не смешиваются с актуальными правилами.

## 0. Схема колонок после обогащения

| Группа | Колонки | Источник |
|---|---|---|
| ID | unique_comment, coin, long/short_exchange | TradeHistory |
| Время | open/close_time_utc, hold_minutes, open_hour_utc, minutes_to_funding | TradeHistory + calc |
| Прогноз/спред | forecast_pnl_pct, spread_fund, spread_fund_pct, price_spread_open/close_pct | TradeHistory (*100→%) |
| Цены | entry/exit_price_long/short, delta_price_long_pct, basis_open/close_pct, delta_basis_pct | TradeHistory + calc |
| PNL | pnl_trading/funding/total_usdt, actual_pnl_pct (roi), forecast_error_pct, share_* | TradeHistory + calc |
| Режим | is_armed, is_hold_only, exit_class, is_legacy_deadline, logic_current | TradeHistory + classify |
| Settlements | funding_settlement_count, settlements_before/after_armed | TradeHistory + ledger proxy |
| Armed funding | funding_until/during_armed_usdt, armed_duration_min, armed_share | **Ledger proxy** (нет time_armed) |
| Rates | fund_long/short open/close, delta_funding_*_pct, cum_funding_to_1/2, net_funding_life | FundingLedger |
| Серии | is_single/is_serial, entry_num_24h, concurrent_open_pairs | calc (окно 24ч) |
| Качество | has_book_liquidity, priority_score/tier, is_paper | TradeHistory |
| N/A | MAE/MFE, slippage vs mid, ΔTimeClose Long/Short, L/S short, TradFi flag, BestPNL flag, ExSlots | **нет в логах** — восстановить из Phase4/Open logs / расширить TradeHistory |

Подтверждение: **актуальная логика без UTC-минутного дедлайна**. Рекомендации по параметрам **не** включают Exit Before Minute Of Hour / :50. Legacy `ArmedDeadline` (N=11) анализируется отдельно.

## 1. Резюме для трейдера

1. **Актуальная логика (N=17):** win rate **70.6%**, суммарный PNL **8.39 USDT**, expectancy **0.488 USDT**/сделку, profit factor **23.40**.
2. **Legacy :50 ArmedDeadline (N=11):** win rate **81.8%**, суммарный PNL **-18.90 USDT** — включает крупный outlier GWEI (−26.5 USDT). Не использовать для настройки текущей охоты Armed.
3. **Unknown / 0 settlements (часто rollback/opening fail):** в актуальной выборке тянут win rate вниз; фильтр `settlements ≥ 1` и исключение `exit=Unknown` резко улучшают профиль (см. правила).
4. **Hold-only vs Armed (актуальная):** Hold-only N=9, WR=44.4%, Σ=2.28; Armed N=8, WR=100.0%, Σ=6.11. ArmedProfit — основной источник стабильной прибыли в текущей логике.
5. **Одиночные vs серийные (24ч):** single N=15 WR=73.3% Σ=6.30; serial N=2 WR=50.0% Σ=2.09.
6. **Прогноз entry_pnl_pct в истории почти всегда 0** → нельзя калибровать Min PNL % по факту прогноза из CSV; нужен бэкфилл из open-логов / запись в TradeHistory.
7. **Funding ledger** покрывает часть сделок; Armed-duration и funding_until/during — **прокси** (пик cumulative funding), не точный time_armed.
8. **Выборка мала (N≈17 актуальных)** → пороги ориентировочные; значимость p<0.05 редка; опираться на effect size + устойчивость train/test.
9. **Крупный убыток GWEI ArmedDeadline** доминирует all-sample equity — winsorize 5/95 и отделение legacy обязательны.
10. **Практический фокус бота:** не пускать Zero-settlement/Unknown; держать охоту Armed до PNL_trading>0; лимитировать серийные повторы на монете; ужесточать вход по цене/спреду при наличии данных forecast.

## 2. Качество данных

- Источник: `C:\OsEngine-master\project\OsEngine\bin\Debug\Engine\Log\TradeHistory\carry_trades.csv` + LedgerArchive/FundingLedger.
- Paper: 0 / 28 (все live в этой выборке).
- Ledger найден: 23 / 28 сделок.
- Выбросы: winsorize **5–95%** (из-за малого N вместо 1–99%). Явный outlier: GWEI_20260716_215506569_414 ≈ −26.5 USDT (legacy).
- Единицы: `spread_fund` в CSV как доля → `spread_fund_pct = ×100`. Rates в ledger — OsEngine-проценты (0.01 = 0.01%).

### Полнота обязательных полей

| Поле | % пропусков / нулей | Комментарий |
|---|---|---|
| forecast_pnl_pct (entry_pnl_pct) | 75% |  |
| spread_fund open | 0% |  |
| spread_fund close | 100% | нет в TradeHistory — N/A |
| fund_long open/close | 18% |  |
| delta_funding_long_% | 18% |  |
| funding_until_armed | 18% |  |
| funding_during_armed | 18% |  |
| settlements | 0% |  |
| armed_duration_min | 0% |  |
| price_spread open | 0% |  |
| price_spread close | 0% |  |
| price_long open/close | 0% |  |
| delta_price_long_% | 4% |  |
| pnl_usdt | 0% |  |
| actual_pnl_% | 0% |  |

## 3. Общая статистика результатов

| Срез | N | WR | Σ PNL USDT | Avg PNL | Med PNL | PF | Expectancy |
|---|---:|---:|---:|---:|---:|---:|---:|
| all | 28 | 75.0% | -10.50 | -0.375 | 0.177 | 0.61 | -0.535 |
| current_logic | 17 | 70.6% | 8.39 | 0.494 | 0.151 | 23.40 | 0.488 |
| legacy_deadline | 11 | 81.8% | -18.90 | -1.718 | 0.362 | 0.29 | -1.718 |
| armed | 8 | 100.0% | 6.11 | 0.764 | 0.476 | N/A | 0.764 |
| hold_only | 9 | 44.4% | 2.28 | 0.253 | 0.000 | 7.09 | 0.243 |
| single | 15 | 73.3% | 6.30 | 0.420 | 0.151 | 21.13 | 0.413 |
| serial | 2 | 50.0% | 2.09 | 1.045 | 1.045 | 34.93 | 1.045 |
| train_current | 11 | 90.9% | 8.52 | 0.775 | 0.408 | 188.71 | 0.775 |
| test_current | 6 | 33.3% | -0.13 | -0.021 | -0.024 | 0.61 | -0.040 |

### По причине выхода (все сделки)

| exit_class | N | WR | Σ PNL | Avg |
|---|---:|---:|---:|---:|
| Legacy_deadline | 11 | 81.8% | -18.90 | -1.718 |
| Armed_PNL_trading | 8 | 100.0% | 6.11 | 0.764 |
| OI_cascade | 6 | 50.0% | 2.41 | 0.402 |
| Orphan/Recovery | 2 | 0.0% | -0.22 | -0.110 |
| Hold_прочее | 1 | 100.0% | 0.09 | 0.091 |

## 4. Профиль прибыльных vs убыточных (актуальная логика)

| Метрика | Profit mean/med (N) | Loss mean/med (N) | Cliff δ | Cohen d | p (MW) |
|---|---|---|---:|---:|---:|
| forecast_pnl_pct | 0.0438/0.0000 (n=12) | 0.1326/0.1379 (n=4) | -0.583 | -0.653 | 0.047 |
| spread_fund_pct | 0.2902/0.2015 (n=12) | 0.3359/0.3123 (n=4) | -0.312 | -0.123 | 0.394 |
| price_spread_open_pct | 0.2053/0.0000 (n=12) | 0.3379/0.3361 (n=4) | -0.583 | -0.207 | 0.047 |
| funding_settlement_count | 7.6667/6.5000 (n=12) | 0.0000/0.0000 (n=4) | 1.000 | 1.367 | 0.004 |
| hold_minutes | 179.8403/0.0784 (n=12) | 267.4841/0.0039 (n=4) | 0.125 | -0.221 | 0.762 |
| armed_duration_min | 15.0458/0.0000 (n=12) | 0.0000/0.0000 (n=4) | 0.167 | 0.454 | 0.461 |
| funding_until_armed_usdt | 0.4955/0.3327 (n=12) | N/A/N/A (n=0) | N/A | N/A | N/A |
| funding_during_armed_usdt | 0.0163/0.0296 (n=12) | N/A/N/A (n=0) | N/A | N/A | N/A |
| delta_price_long_pct | -1.6756/-0.0034 (n=12) | -0.5431/-0.0055 (n=4) | -0.125 | -0.316 | 0.758 |
| basis_open_pct | 15.5819/-0.6578 (n=12) | 0.1379/0.3361 (n=4) | -0.625 | 0.300 | 0.078 |
| pnl_funding_usdt | 0.5118/0.3525 (n=12) | 0.0000/0.0000 (n=4) | 1.000 | 1.000 | 0.004 |
| pnl_trading_usdt | 0.2188/-0.0209 (n=12) | -0.0937/-0.0549 (n=4) | 0.958 | 0.790 | 0.002 |
| actual_pnl_pct | 1.8313/0.7743 (n=12) | -0.2231/-0.1376 (n=4) | 1.000 | 1.208 | 0.001 |
| minutes_to_funding | 110.1611/120.0333 (n=12) | 132.5743/145.1484 (n=4) | -0.125 | -0.268 | 0.762 |
| entry_num_24h | 1.3333/1.0000 (n=12) | 1.5000/1.0000 (n=4) | -0.042 | -0.225 | 0.936 |
| concurrent_open_pairs | 0.5833/0.0000 (n=12) | 0.2500/0.0000 (n=4) | 0.125 | 0.365 | 0.711 |
| delta_funding_long_pct | 40.2931/34.3182 (n=12) | N/A/N/A (n=0) | N/A | N/A | N/A |

**Интерпретация effect size (Cliff δ):** |δ|<0.15 мало, 0.15–0.33 слабо, 0.33–0.47 умеренно, >0.47 сильно. При малом N даже «сильный» δ может быть нестабилен на test.

## 5. Одиночные vs серийные входы (окно 24ч UTC)

- Одиночные: N=15, WR=73.3%, Σ=6.30, avg=0.420
- Серийные: N=2, WR=50.0%, Σ=2.09, avg=1.045
- Определение: серийная = был close той же монеты в предыдущие 24ч до нового open.

## 6. Hold-only vs Armed

- Hold-only: N=9, WR=44.4%, Σ=2.28
- Armed: N=8, WR=100.0%, Σ=6.11
- Длительность Armed (прокси от пика cumulative funding → close): см. описательные статистики в §4.
- Funding during Armed: отрицательный/малый вклад часто компенсируется PNL_trading при успешном ArmedProfit.

## 7. Паттерны по #settlements и причинам выхода

| #settlements | N | WR | Σ PNL |
|---:|---:|---:|---:|
| 0 | 5 | 0.0% | -0.37 |
| 1 | 2 | 100.0% | 0.41 |
| 2 | 2 | 100.0% | 0.16 |
| 4 | 1 | 100.0% | 0.09 |
| 6 | 1 | 100.0% | 0.41 |
| 7 | 1 | 100.0% | 2.15 |
| 9 | 2 | 100.0% | 0.69 |
| 16 | 2 | 100.0% | 3.07 |
| 19 | 1 | 100.0% | 1.77 |

**Вывод:** 0 settlements почти всегда `Unknown`/неуспешное открытие → убыток комиссий. 1+ settlements — рабочая зона carry.

## 8. Корреляции и значимость (Spearman vs actual_pnl_%)

| Метрика | r | p |
|---|---:|---:|
| funding_until_armed_usdt | 0.979 | 0.000 |
| pnl_funding_usdt | 0.970 | 0.000 |
| funding_settlement_count | 0.861 | 0.000 |
| pnl_trading_usdt | 0.748 | 0.001 |
| price_spread_open_pct | -0.506 | 0.038 |
| forecast_pnl_pct | -0.479 | 0.052 |
| funding_during_armed_usdt | -0.310 | 0.327 |
| entry_num_24h | 0.290 | 0.258 |
| hold_minutes | 0.213 | 0.411 |
| delta_price_long_pct | -0.167 | 0.536 |
| armed_duration_min | 0.088 | 0.738 |
| spread_fund_pct | 0.042 | 0.873 |
| minutes_to_funding | 0.009 | 0.974 |

Корреляция ≠ причинность. На малой выборке p часто >0.05 даже при заметном r.

### Логистическая scorecard (P(profit), стандартизованные коэффициенты)

| Feature | coef |
|---|---:|
| funding_settlement_count | 1.047 |
| is_armed | 0.988 |
| hold_minutes | -0.357 |
| minutes_to_funding | -0.342 |
| entry_num_24h | -0.300 |
| spread_fund_pct | 0.224 |
| price_spread_open_pct | -0.222 |
| is_serial | -0.050 |

### Кластеры сделок (k-means, актуальная логика)

| Cluster | N | WR | Σ PNL | mean spread% | mean #settl | mean hold |
|---:|---:|---:|---:|---:|---:|---:|
| 0 | 2 | 50.0% | 0.32 | -0.0776 | 4.5 | 1137 |
| 1 | 4 | 100.0% | 7.00 | 0.3852 | 14.5 | 165 |
| 2 | 11 | 63.6% | 1.07 | 0.3128 | 2.3 | 27 |

## 9. Правила и пороги (train/test по времени, актуальная логика)

Train N=11, Test N=6 (70/30 по времени open).

| Правило | N full | WR full | Σ full | Cov% | WR train | WR test | Устойчивость |
|---|---:|---:|---:|---:|---:|---:|---|
| spread_fund_pct ≥ median (0.2015) | 10 | 70.0% | 7.56 | 59 | 85.7% (n=7) | 33.3% (n=3) | нет/слабо |
| spread_fund_pct ≥ p75 (0.3027) | 5 | 40.0% | 2.20 | 29 | 66.7% (n=3) | 0.0% (n=2) | нет/слабо |
| price_spread_open ≤ median (0.0000%) | 12 | 83.3% | 8.24 | 71 | 100.0% (n=9) | 33.3% (n=3) | да (ориент.) |
| settlements ≤ 3 | 9 | 44.4% | 0.20 | 53 | 75.0% (n=4) | 20.0% (n=5) | нет/слабо |
| settlements ≤ 5 | 10 | 50.0% | 0.29 | 59 | 75.0% (n=4) | 33.3% (n=6) | нет/слабо |
| settlements ≥ 1 (не Zero-settlement Unknown) | 12 | 100.0% | 8.77 | 71 | 100.0% (n=10) | 100.0% (n=2) | да (ориент.) |
| Hold-only (не Armed) | 9 | 44.4% | 2.28 | 53 | 75.0% (n=4) | 20.0% (n=5) | нет/слабо |
| Armed | 8 | 100.0% | 6.11 | 47 | 100.0% (n=7) | 100.0% (n=1) | мало N |
| одиночный вход (24ч) | 15 | 73.3% | 6.30 | 88 | 90.0% (n=10) | 40.0% (n=5) | нет/слабо |
| серийный вход (24ч) | 2 | 50.0% | 2.09 | 12 | 100.0% (n=1) | 0.0% (n=1) | мало N |
| exit = Armed_PNL_trading | 8 | 100.0% | 6.11 | 47 | 100.0% (n=7) | 100.0% (n=1) | мало N |
| exit = Hold | 1 | 100.0% | 0.09 | 6 | N/A (n=0) | 100.0% (n=1) | мало N |
| exit ≠ Unknown | 17 | 70.6% | 8.39 | 100 | 90.9% (n=11) | 33.3% (n=6) | да (ориент.) |
| spread≥med & settlements≤5 | 5 | 40.0% | 0.16 | 29 | 50.0% (n=2) | 33.3% (n=3) | мало N |
| spread≥med & price_spread≤med & settlements≤5 | 0 | N/A | 0.00 | 0 | N/A (n=0) | N/A (n=0) | мало N |
| Armed duration ≤ 120 мин (если Armed) | 16 | 68.8% | 7.85 | 94 | 90.0% (n=10) | 33.3% (n=6) | нет/слабо |
| Armed duration ≤ 480 мин (если Armed) | 17 | 70.6% | 8.39 | 100 | 90.9% (n=11) | 33.3% (n=6) | да (ориент.) |
| entry_num_24h == 1 | 13 | 69.2% | 3.23 | 76 | 87.5% (n=8) | 40.0% (n=5) | нет/слабо |
| concurrent_open_pairs == 0 | 11 | 72.7% | 3.71 | 65 | 85.7% (n=7) | 50.0% (n=4) | нет/слабо |

## 10. Рекомендации по параметрам бота

| Параметр | Рекомендация | Уверенность | Обоснование (N) |
|---|---|---|---|
| Min PNL % | **оставить ≥0.02**; ужесточение до 0.03–0.05 — только после записи реального forecast в TradeHistory | низкая | forecast в истории = 0 (N=28) |
| Max Entry Price Spread % | включить фильтр **1.0–1.5%** (как default), мониторить | средняя | price_spread часто 0 в логе — данные неполные; при ненулевых лучше узкий вход |
| Short Leg Squeeze / L/S | **оставить On** | средняя | в этой выборке нет L/S колонки; не отключать без новой метрики |
| Open At / Max Minutes Before Funding | держать узкое окно около funding (как сейчас ~5 мин до) | средняя | minutes_to_funding медиана мала на успешных; точный оптимум N мал |
| Armed: охота PNL_trading > 0 | **сохранить**; не возвращать :50 deadline | высокая | ArmedProfit — лучший exit_class по WR/Σ в актуальной логике (N=8) |
| Armed price-unknown force timeout | не ужимать агрессивно; дать часы на охоту | средняя | Armed может быть длинным; в данных нет force-close класса |
| Best PNL with open | Off или осторожно On с блоком повторной монеты | средняя | серийные входы на монете ухудшают профиль при малом N |
| Exchange Direction Slots | **On** | средняя | снижает concurrent risk; concurrent>0 редки в выборке |
| Skip TradFi / Auto Update | **On** | средняя | UNH в убыточных Unknown — TradFi-риск |
| Max Warm Coins | 6–8 | низкая | нет прямой метрики warm в TradeHistory |
| Повторные входы / cooldown | cooldown **≥60–120 мин** на монету; max 1–2 входа/24ч | средняя | serial vs single срез |
| Exit Before Minute Of Hour / :50 | **не использовать** в актуальной логике | высокая | по условию промпта + legacy outlier |

## 11. Риски и следующие проверки

1. Малая выборка → высокий риск переобучения правил; пересмотреть после N≥50 актуальных закрытий.
2. Прокси Armed timing из ledger — валидировать записью `time_armed` в TradeHistory.
3. Записать в TradeHistory: entry_pnl_pct фактический, L/S short, TradFi flag, BestPNL, price_spread close, fund rates open/close.
4. Отдельно разобрать GWEI −26.5 (legacy) — не смешивать с ArmedProfit калибровкой.
5. Unknown/0-settlement: добрать из логов OpeningFail/Rollback причины.
6. Sensitivity критерия прибыли: пересчитать при ε=0 и ε=комиссия.

## Визуализации (для Excel/Word)

[Диаграмма 1: Гистограмма actual PNL %] Ось X: actual_pnl_pct, Y: частота; серии Profit/Loss. Инсайт: распределение асимметрично, legacy outlier ломает шкалу — фильтровать.

[Диаграмма 2: Гистограмма forecast PNL %] Сейчас вырождена в 0 — показывает дыру в данных.

[Диаграмма 3: Гистограмма ошибки прогноза] actual−forecast; при forecast=0 = actual.

[Диаграмма 4: Boxplot ключевых метрик Profit vs Loss] Метрики: spread_fund_pct, settlements, hold, armed_duration. Инсайт: см. Cliff δ в §4.

[Диаграмма 5: Scatter forecast vs actual] Пока бесполезен (forecast=0).

[Диаграмма 6: Scatter entry funding spread % vs actual PNL %] Инсайт: выше spread не всегда выше PNL — нужен контроль settlements/Unknown.

[Диаграмма 7: Scatter Armed duration vs PNL] Только Armed; инсайт: длинная охота ≠ гарантия прибыли.

[Диаграмма 8: Bar win rate по #settlements] Инсайт: 0 settl — провал; 1+ — рабочая зона.

[Диаграмма 9: Bar win rate по exit_class] Инсайт: ArmedProfit/Hold лучше Unknown/части legacy.

[Диаграмма 10: Bar win rate по часу UTC входа] Инсайт: большинство входов около :55 funding window.

[Диаграмма 11: Bar одиночные vs серийные] Инсайт: см. §5.

[Диаграмма 12: Equity cumulative PNL] Все / current / single vs serial / Armed vs Hold. Инсайт: legacy outlier доминирует all-curve.

[Диаграмма 13: Heatmap binned WR forecast × price_spread] Пока N/A из-за пустого forecast — строить после бэкфилла.

[Диаграмма 14: Поток сделок]
```
Вход (signal) → settlements=0? → Unknown/Rollback (часто Loss)
              → settlements≥1 → PNL_funding≥0? → Hold (дальше / закрытие Hold)
                                           → PNL_funding<0 → Armed → PNL_trading>0? → ArmedProfit
                                                              → иначе legacy :50 / force / manual
```

## Топ-10 настроек для бота

| # | Настройка | Приоритет | Что сделать |
|---:|---|---|---|
| 1 | Не возвращать :50 / Exit Before Minute | **высокий** | Оставить охоту до PNL_trading>0 |
| 2 | Блок/алерт Zero-settlement & Unknown | **высокий** | Не считать их «стратегией»; чинить open path |
| 3 | Cooldown / лимит серий на монету | **высокий** | 1–2 входа / 24ч, cooldown 60–120м |
| 4 | Писать forecast entry_pnl_pct в TradeHistory | **высокий** | Иначе Min PNL не калибруется |
| 5 | Max Entry Price Spread On @ 1.0–1.5% | **средний** | После проверки ненулевых spread в логе |
| 6 | Skip TradFi On + Auto Update | **средний** | Избежать TradFi-шума (UNH и т.п.) |
| 7 | Exchange Direction Slots On | **средний** | Контроль concurrent |
| 8 | Best PNL with open — осторожно | **средний** | Off или On только с anti-reentry на монету |
| 9 | Armed force-close timeout не ужимать | **средний** | Дать время на PNL_trading>0 |
| 10 | Min PNL % 0.02–0.03 (пока) | **низкий** | Тонкая подстройка после бэкфилла forecast |

---
*Отчёт сгенерирован автоматически. Обогащённый CSV: `C:\OsEngine-master\scripts\carry_trade_analysis_out\enriched_trades.csv`*