# Разбор сделок с funding_settlement_count = 0

Период выборки: 2026-07-07 … 2026-07-17. Источник: `carry_trades.csv`.
Цель: понять, почему позиция не дожила до ≥1 settlement, и что чинить.

Критерий: `funding_settlement_count = 0` **и** сделка не `ArmedDeadline` (в актуальной логике все 5 таких — главные убытки/нулевые).

---

## Сводка

| # | UniqueComment | Монета | Класс причины | hold | Σ PNL | Вердикт |
|---:|---|---|---|---:|---:|---|
| 1 | VANRY_20260713_085512331_299 | VANRY | **OI cascade до 1-го settlement** | ~0 | −0.045 | Legacy до фикса v1.6.94 |
| 2 | TLM_20260713_115505476_340 | TLM | **OI cascade до 1-го settlement** | ~0 | −0.048 | Legacy до фикса v1.6.94 |
| 3 | 1000XEC_20260714_035510021_167 | 1000XEC | **OI cascade до 1-го settlement** | ~0 | −0.062 | Legacy до фикса v1.6.94 (+ анти-сирота grace) |
| 4 | AEHR_20260717_075511482_150 | AEHR | **Orphan / recovery single-leg** | 0.4м | 0.00 | Не carry: сирота одной ноги |
| 5 | UNH_20260716_155510279_201 | UNH | **Orphan / recovery single-leg** (TradFi) | ~17ч | −0.219 | Сирота; TradFi-риск |

**Итог:** 3/5 = OI до первого funding (баг старой логики, уже закрыт gate’ом ≥1 settlement). 2/5 = recovery orphan (не «плохой carry», а недохедж/сирота). OpeningFail/rollback в этой пятёрке **не найдены**.

---

## 1. VANRY — OI cascade pre-settlement

- Open/close: `2026-07-13 08:55:12` UTC (hold ≈ 0.1 с в журнале).
- `exit_kind=Unknown`, detail: `OI short -18,4% за 1h ≤ -15,0% (каскад)`.
- Armed=0, funding=0, trading PnL ≈ −0.045 (комиссии/спред).
- **Класс:** OI cascade **до** 1-го settlement.
- **Не** OpeningFail / rollback (есть обе ноги в истории цен, мгновенное каскад-закрытие).

## 2. TLM — OI cascade pre-settlement

- Open/close: `2026-07-13 11:55:05` UTC.
- Detail: `OI long -24,2% за 1h ≤ -15,0% (каскад)`.
- **Класс:** тот же — OI до settlement.

## 3. 1000XEC — OI cascade pre-settlement

- Open/close: `2026-07-14 03:55:10` UTC.
- Detail: `OI short -27,6% за 1h ≤ -15,0% (каскад)`.
- Известный инцидент в README (сирота при CloseAtMarket на одну ногу) → grace 120s + defer OI до 1-го settlement (v1.6.88 / v1.6.94).

## 4. AEHR — recovery single-leg orphan

- Open `07:55:11` → close `07:55:35` (≈24 с).
- Detail: `recovery single-leg orphan`.
- Long=Short=BITGET (одна биржа), volume 0.25, PNL 0.
- **Класс:** Orphan/Recovery — позиция не была полноценной carry-парой.
- **Действие:** не считать торговым сигналом; следить за recovery/orphan sweep.

## 5. UNH — recovery single-leg orphan (TradFi)

- Open `2026-07-16 15:55` → close `2026-07-17 09:45` (~17 ч).
- Detail: `recovery single-leg orphan`.
- UNH ∈ TradFi; Skip TradFi должен был блокировать (если был On и список актуален).
- **Класс:** Orphan + TradFi-риск; убыток −0.22 без единого settlement.

---

## Проверка OI-cascade gate (код)

В `FundingSignalCarryTradePNLBot.ShouldCloseOpenPair`:

1. `IsWithinPostOpenGrace` (120 с / OpeningInProgress)
2. `ShouldDeferOiExitUntilFirstSettlement` при `FundingSettlementCount <= 0`
3. Иначе `ShouldApplyOiCascadeExit` → close

Сделки 13–14.07 закрыты **до** (или в обход ранней версии) gate v1.6.94.  
Дополнительный fail-safe в этой итерации: если `EntryTime` не проставлен (`Year<=1970`), grace считается **активным** (раньше → grace=false → OI мог рубить мгновенно).

Ожидаемое поведение **сейчас:** при `settlement_count=0` + OI в detail новые архивы должны иметь `exit_kind=OiCascade` **только если** gate обойдён; штатно OI до 1-го settlement **не закрывает**.

---

## Что сделано в коде (эта же задача)

1. Fail-safe OI grace при пустом EntryTime.
2. Параметры: Coin Reentry Cooldown (min)=90, Max Coin Entries / 24h=2; Best PNL with open остаётся default **Off** + блок той же монеты при On.
3. TradeHistory: `time_armed_utc`, `ls_accounts_short`, `is_tradfi`, `is_best_pnl_entry`, `price_spread_close_pct`; snapshot forecast при open (`EntryForecastPnlPct`).
4. Классификация `OrphanRecovery` в `ClassifyExitKind`.
