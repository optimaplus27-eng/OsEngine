# Structure Break Squeeze — OsEngine CustomBots

Контрарианский сквиз: перегрев OI/L/S + FRVP + MSS. Отдельная схема от carry / Smart Money / PumpDump.

| Роль | Бот | CSV |
|------|-----|-----|
| **Scanner (writer)** | `StructureBreakSqueezeScannerBot` v0.3.2 | `structure_break_signals.csv` |
| **Executor (reader)** | `StructureBreakSqueezeExecutorBot` v0.4.1 | тот же файл |

Связь — только через свой CSV. Не писать в `current.csv` / `pump_dump_signals.csv` / `smart_money_signals.csv`.

**Путь по умолчанию:** `C:\FundingArbitrageSignalsBot\data\signals\structure_break_signals.csv`

> **v0.4.2 / 0.3.2 / 0.4.1** — проверка памяти: чисто (один poll-timer; CTS/timer Dispose; maps Prune+Clear; hub/catalog не Clear).
> **v0.4.1** — `Funding Abs Floor` default **0** (фильтр экстремального funding выключен; знак funding для направления сквиза остаётся).
> **v0.4.0** — paper executor: лимит POC, TTL 90m, SL/TP, collision PD/SM/carry, Fix B offline.
> **v0.3.0** — scanner: light → cap 40 → deep + H1 → M5 MSS → CSV только Armed. Offset UTC **:04**.

## Скан

1. Light OI/volume (как PD/SM).
2. Rank by OI, **Max Deep Coins = 40**.
3. Deep REST metrics + H1 klines (price %, spike, wick).
4. Overheat (квадрант цена×OI + L/S + climax; funding-floor опционален).
5. M5 klines → swing/FRVP/MSS. В CSV только **Armed**.

Screener: N вкладок = Exchange Count, только Server mapping. Select All не нужен.

Scan Phase Offset default **4** (UTC :04/:19/:34/:49). Не ставить на :00 (SM), :07 (PD), :12 (Snapshot).

## Executor (paper)

Paper Trading default **On**. Лимит на **POC**, без chase (`Allow Stop Entry` в v1 не используется).

- Fill: long mark≤POC, short mark≥POC. Нет fill за **TTL 90m** → Dead + cooldown 180m.
- SL — `stop_px` сигнала (не %). TP1 50% → BE + fee buffer. TP2 remainder. Max hold **360m**.
- Thesis (если CSV той же монеты обновил funding/L/S): funding flip, L/S ушёл из crowding, OI back to extreme.
- MaxOpen default **1**, Volume Deposit percent **25%**. Skip TradFi default On.
- UniqueComment `SBS_`. Не открывать, если монета уже в PD (`PD_`) / SM (`SM_`) / carry (journal) или в их paper-persist.
- Offline: не `CloseAtMarket` / не limit, **не** `ClearOpenState`. Лог 1/мин.
- Persist: `Engine/Log/TradeHistory/structure_break_open_{bot}.txt`.

## Файлы

| Файл | Назначение |
|------|------------|
| `StructureBreakSqueezeSupport.cs` | Swing, FRVP, MSS, overheat, R:R, FSM, CSV |
| `StructureBreakSqueezeScanSupport.cs` | Pipeline light→deep→H1→Armed |
| `StructureBreakSqueezeExecutorSupport.cs` | Paper, limit POC, SL/TP, collision, persist |
| `StructureBreakSqueezeScannerBot.cs` | REST + klines → CSV |
| `StructureBreakSqueezeExecutorBot.cs` | Paper-first reader |
| `FundingSignals/FundingKlineFetcher.cs` | H1/M5 klines |
| `VERSION_StructureBreakSqueeze.txt` | Версии |
| `.cursor/rules/structure-break-squeeze.mdc` | Инварианты |

## Память

Один poll-timer на бота. CTS/timer Dispose в `DeleteBot`. `_screeners.Clear`. Maps executor: prune на poll + Clear в `DeleteBot`. `MarketDataHub` / catalog — **не** Clear.
