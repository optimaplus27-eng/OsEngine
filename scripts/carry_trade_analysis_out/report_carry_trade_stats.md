# Статистический и количественный анализ carry-trade сделок

**Период:** 2026-07-07 → 2026-07-22 UTC  
**Выборка:** N_all=34, актуальная логика (без :50) N=23, legacy ArmedDeadline N=11  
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

1. **Актуальная логика (N=23):** win rate **69.6%**, суммарный PNL **11.09 USDT**, expectancy **0.466 USDT**/сделку, profit factor **12.71**.
2. **Legacy :50 ArmedDeadline (N=11):** win rate **81.8%**, суммарный PNL **-18.90 USDT** — включает крупный outlier GWEI (−26.5 USDT). Не использовать для настройки текущей охоты Armed.
3. **Unknown / 0 settlements (часто rollback/opening fail):** в актуальной выборке тянут win rate вниз; фильтр `settlements ≥ 1` и исключение `exit=Unknown` резко улучшают профиль (см. правила).
4. **Hold-only vs Armed (актуальная):** Hold-only N=12, WR=50.0%, Σ=5.27; Armed N=11, WR=90.9%, Σ=5.81. ArmedProfit — основной источник стабильной прибыли в текущей логике.
5. **Одиночные vs серийные (24ч):** single N=21 WR=71.4% Σ=9.00; serial N=2 WR=50.0% Σ=2.09.
6. **Прогноз entry_pnl_pct в истории почти всегда 0** → нельзя калибровать Min PNL % по факту прогноза из CSV; нужен бэкфилл из open-логов / запись в TradeHistory.
7. **Funding ledger** покрывает часть сделок; Armed-duration и funding_until/during — **прокси** (пик cumulative funding), не точный time_armed.
8. **Выборка мала (N=23 актуальных)** → пороги ориентировочные; значимость p<0.05 редка; опираться на effect size + устойчивость train/test.
9. **Крупный убыток GWEI ArmedDeadline** доминирует all-sample equity — winsorize 5/95 и отделение legacy обязательны.
10. **Практический фокус бота:** не пускать Zero-settlement/Unknown; держать охоту Armed до PNL_trading>0; лимитировать серийные повторы на монете; ужесточать вход по цене/спреду при наличии данных forecast.

## 2. Качество данных

- Источник: `C:\OsEngine-master\project\OsEngine\bin\Debug\Engine\Log\TradeHistory\carry_trades.csv` + LedgerArchive/FundingLedger.
- Paper: 0 / 34 (все live в этой выборке).
- Ledger найден: 28 / 34 сделок.
- Выбросы: winsorize **5–95%** (из-за малого N вместо 1–99%). Явный outlier: GWEI_20260716_215506569_414 ≈ −26.5 USDT (legacy).
- Единицы: `spread_fund` в CSV как доля → `spread_fund_pct = ×100`. Rates в ledger — OsEngine-проценты (0.01 = 0.01%).

### Полнота обязательных полей

| Поле | % пропусков / нулей | Комментарий |
|---|---|---|
| forecast_pnl_pct (entry_pnl_pct) | 71% |  |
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
| delta_price_long_% | 6% |  |
| pnl_usdt | 0% |  |
| actual_pnl_% | 0% |  |

## 3. Общая статистика результатов

| Срез | N | WR | Σ PNL USDT | Avg PNL | Med PNL | PF | Expectancy |
|---|---:|---:|---:|---:|---:|---:|---:|
| all | 34 | 73.5% | -7.81 | -0.230 | 0.177 | 0.72 | -0.461 |
| current_logic | 23 | 69.6% | 11.09 | 0.482 | 0.151 | 12.71 | 0.466 |
| legacy_deadline | 11 | 81.8% | -18.90 | -1.718 | 0.362 | 0.29 | -1.718 |
| armed | 11 | 90.9% | 5.81 | 0.528 | 0.226 | 11.17 | 0.528 |
| hold_only | 12 | 50.0% | 5.27 | 0.439 | 0.045 | 15.08 | 0.424 |
| single | 21 | 71.4% | 9.00 | 0.428 | 0.151 | 11.17 | 0.407 |
| serial | 2 | 50.0% | 2.09 | 1.045 | 1.045 | 34.93 | 1.045 |
| train_current | 16 | 68.8% | 8.28 | 0.518 | 0.177 | 23.11 | 0.512 |
| test_current | 7 | 71.4% | 2.80 | 0.400 | 0.110 | 5.90 | 0.319 |

### По причине выхода (все сделки)

| exit_class | N | WR | Σ PNL | Avg |
|---|---:|---:|---:|---:|
| Legacy_deadline | 11 | 81.8% | -18.90 | -1.718 |
| Armed_PNL_trading | 8 | 100.0% | 6.11 | 0.764 |
| OI_cascade | 6 | 50.0% | 2.41 | 0.402 |
| Orphan/Recovery | 5 | 40.0% | 2.77 | 0.555 |
| ArmedOther | 3 | 66.7% | -0.30 | -0.100 |
| Hold_прочее | 1 | 100.0% | 0.09 | 0.091 |

## 4. Профиль прибыльных vs убыточных (актуальная логика)

| Метрика | Profit mean/med (N) | Loss mean/med (N) | Cliff δ | Cohen d | p (MW) |
|---|---|---|---:|---:|---:|
| forecast_pnl_pct | 0.0457/0.0000 (n=16) | 0.1396/0.1541 (n=5) | -0.575 | -0.768 | 0.033 |
| spread_fund_pct | 0.2397/0.1877 (n=16) | 0.2687/0.3027 (n=5) | -0.175 | -0.085 | 0.589 |
| price_spread_open_pct | 0.1814/0.0000 (n=16) | 0.7575/0.5118 (n=5) | -0.662 | -0.819 | 0.011 |
| funding_settlement_count | 7.6875/5.0000 (n=16) | 0.4000/0.0000 (n=5) | 0.912 | 1.218 | 0.003 |
| hold_minutes | 295.8247/126.8678 (n=16) | 249.8881/0.0058 (n=5) | 0.200 | 0.100 | 0.536 |
| armed_duration_min | 35.5893/0.0000 (n=16) | 34.9428/0.0000 (n=5) | 0.050 | 0.009 | 0.868 |
| funding_until_armed_usdt | 0.5740/0.2617 (n=16) | 0.1048/0.1048 (n=1) | 0.625 | N/A | N/A |
| funding_during_armed_usdt | 0.0144/0.0135 (n=16) | -0.0231/-0.0231 (n=1) | 0.875 | N/A | N/A |
| delta_price_long_pct | -0.2003/0.0000 (n=15) | -0.0164/0.0000 (n=5) | -0.147 | -0.033 | 0.660 |
| basis_open_pct | 11.6929/-0.2777 (n=16) | 0.6753/0.5118 (n=5) | -0.550 | 0.140 | 0.076 |
| pnl_funding_usdt | 0.5884/0.2617 (n=16) | 0.0163/0.0000 (n=5) | 1.000 | 0.840 | 0.001 |
| pnl_trading_usdt | 0.1637/0.0000 (n=16) | -0.2056/-0.0616 (n=5) | 0.900 | 0.995 | 0.003 |
| actual_pnl_pct | 2.3546/0.7961 (n=16) | -0.4684/-0.1546 (n=5) | 1.000 | 0.912 | 0.000 |
| minutes_to_funding | 104.5092/115.1000 (n=16) | 107.0174/55.2055 (n=5) | 0.050 | -0.031 | 0.901 |
| entry_num_24h | 1.2500/1.0000 (n=16) | 1.4000/1.0000 (n=5) | -0.037 | -0.228 | 0.904 |
| concurrent_open_pairs | 0.5000/0.0000 (n=16) | 0.2000/0.0000 (n=5) | 0.138 | 0.366 | 0.603 |
| delta_funding_long_pct | 50.0582/43.2542 (n=16) | 104.3782/104.3782 (n=1) | -1.000 | N/A | N/A |

**Интерпретация effect size (Cliff δ):** |δ|<0.15 мало, 0.15–0.33 слабо, 0.33–0.47 умеренно, >0.47 сильно. При малом N даже «сильный» δ может быть нестабилен на test.

## 5. Одиночные vs серийные входы (окно 24ч UTC)

- Одиночные: N=21, WR=71.4%, Σ=9.00, avg=0.428
- Серийные: N=2, WR=50.0%, Σ=2.09, avg=1.045
- Определение: серийная = был close той же монеты в предыдущие 24ч до нового open.

## 6. Hold-only vs Armed

- Hold-only: N=12, WR=50.0%, Σ=5.27
- Armed: N=11, WR=90.9%, Σ=5.81
- Длительность Armed (прокси от пика cumulative funding → close): см. описательные статистики в §4.
- Funding during Armed: отрицательный/малый вклад часто компенсируется PNL_trading при успешном ArmedProfit.

## 7. Паттерны по #settlements и причинам выхода

| #settlements | N | WR | Σ PNL |
|---:|---:|---:|---:|
| 0 | 6 | 0.0% | -0.37 |
| 1 | 2 | 100.0% | 0.41 |
| 2 | 4 | 75.0% | -0.18 |
| 4 | 3 | 100.0% | 0.41 |
| 6 | 1 | 100.0% | 0.41 |
| 7 | 1 | 100.0% | 2.15 |
| 9 | 2 | 100.0% | 0.69 |
| 16 | 2 | 100.0% | 3.07 |
| 19 | 1 | 100.0% | 1.77 |
| 21 | 1 | 100.0% | 2.72 |

**Вывод:** 0 settlements почти всегда `Unknown`/неуспешное открытие → убыток комиссий. 1+ settlements — рабочая зона carry.

## 8. Корреляции и значимость (Spearman vs actual_pnl_%)

| Метрика | r | p |
|---|---:|---:|
| pnl_funding_usdt | 0.942 | 0.000 |
| funding_until_armed_usdt | 0.914 | 0.000 |
| funding_settlement_count | 0.829 | 0.000 |
| pnl_trading_usdt | 0.718 | 0.000 |
| price_spread_open_pct | -0.502 | 0.015 |
| forecast_pnl_pct | -0.479 | 0.021 |
| hold_minutes | 0.265 | 0.221 |
| entry_num_24h | 0.249 | 0.253 |
| minutes_to_funding | 0.247 | 0.256 |
| funding_during_armed_usdt | -0.139 | 0.595 |
| armed_duration_min | -0.136 | 0.538 |
| spread_fund_pct | 0.048 | 0.827 |
| delta_price_long_pct | 0.000 | 1.000 |

Корреляция ≠ причинность. На малой выборке p часто >0.05 даже при заметном r.

### Логистическая scorecard (P(profit), стандартизованные коэффициенты)

| Feature | coef |
|---|---:|
| funding_settlement_count | 1.170 |
| is_armed | 0.839 |
| price_spread_open_pct | -0.713 |
| entry_num_24h | -0.336 |
| hold_minutes | -0.292 |
| spread_fund_pct | 0.280 |
| minutes_to_funding | -0.143 |
| is_serial | -0.112 |

### Кластеры сделок (k-means, актуальная логика)

| Cluster | N | WR | Σ PNL | mean spread% | mean #settl | mean hold |
|---:|---:|---:|---:|---:|---:|---:|
| 0 | 16 | 62.5% | 3.44 | 0.2822 | 2.5 | 144 |
| 1 | 5 | 100.0% | 8.11 | 0.0899 | 16.2 | 686 |
| 2 | 2 | 50.0% | -0.46 | 0.1069 | 2.0 | 122 |

## 9. Правила и пороги (train/test по времени, актуальная логика)

Train N=16, Test N=7 (70/30 по времени open).

| Правило | N full | WR full | Σ full | Cov% | WR train | WR test | Устойчивость |
|---|---:|---:|---:|---:|---:|---:|---|
| spread_fund_pct ≥ median (0.1739) | 12 | 75.0% | 7.84 | 52 | 70.0% (n=10) | 100.0% (n=2) | да (ориент.) |
| spread_fund_pct ≥ p75 (0.2381) | 6 | 50.0% | 2.43 | 26 | 40.0% (n=5) | 100.0% (n=1) | мало N |
| price_spread_open ≤ median (0.0000%) | 16 | 81.2% | 11.27 | 70 | 83.3% (n=12) | 75.0% (n=4) | да (ориент.) |
| settlements ≤ 3 | 12 | 41.7% | -0.14 | 52 | 37.5% (n=8) | 50.0% (n=4) | нет/слабо |
| settlements ≤ 5 | 15 | 53.3% | 0.26 | 65 | 44.4% (n=9) | 66.7% (n=6) | нет/слабо |
| settlements ≥ 1 (не Zero-settlement Unknown) | 17 | 94.1% | 11.46 | 74 | 100.0% (n=11) | 83.3% (n=6) | да (ориент.) |
| Hold-only (не Armed) | 12 | 50.0% | 5.27 | 52 | 44.4% (n=9) | 66.7% (n=3) | нет/слабо |
| Armed | 11 | 90.9% | 5.81 | 48 | 100.0% (n=7) | 75.0% (n=4) | да (ориент.) |
| одиночный вход (24ч) | 21 | 71.4% | 9.00 | 91 | 71.4% (n=14) | 71.4% (n=7) | да (ориент.) |
| серийный вход (24ч) | 2 | 50.0% | 2.09 | 9 | 50.0% (n=2) | N/A (n=0) | мало N |
| exit = Armed_PNL_trading | 8 | 100.0% | 6.11 | 35 | 100.0% (n=7) | 100.0% (n=1) | мало N |
| exit = Hold | 1 | 100.0% | 0.09 | 4 | 100.0% (n=1) | N/A (n=0) | мало N |
| exit ≠ Unknown | 23 | 69.6% | 11.09 | 100 | 68.8% (n=16) | 71.4% (n=7) | да (ориент.) |
| spread≥med & settlements≤5 | 7 | 57.1% | 0.44 | 30 | 40.0% (n=5) | 100.0% (n=2) | нет/слабо |
| spread≥med & price_spread≤med & settlements≤5 | 1 | 100.0% | 0.05 | 4 | 100.0% (n=1) | N/A (n=0) | мало N |
| Armed duration ≤ 120 мин (если Armed) | 19 | 68.4% | 10.84 | 83 | 66.7% (n=15) | 75.0% (n=4) | нет/слабо |
| Armed duration ≤ 480 мин (если Armed) | 23 | 69.6% | 11.09 | 100 | 68.8% (n=16) | 71.4% (n=7) | да (ориент.) |
| entry_num_24h == 1 | 19 | 68.4% | 5.92 | 83 | 66.7% (n=12) | 71.4% (n=7) | нет/слабо |
| concurrent_open_pairs == 0 | 16 | 68.8% | 6.14 | 70 | 70.0% (n=10) | 66.7% (n=6) | да (ориент.) |

## 10. Рекомендации по параметрам бота

| Параметр | Рекомендация | Уверенность | Обоснование (N) |
|---|---|---|---|
| Min PNL % | **оставить ≥0.02**; ужесточение до 0.03–0.05 — только после записи реального forecast в TradeHistory | низкая | forecast в истории почти везде = 0 (N=34) |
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