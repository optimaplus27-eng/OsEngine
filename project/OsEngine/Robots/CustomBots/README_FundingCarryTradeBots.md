# Funding Carry Trade — гибридная схема OsEngine

Межбиржевой керри-трейдинг (арбитраж ставок финансирования) реализован как **два независимых бота**:
один генерирует сигналы в CSV, второй читает CSV и исполняет сделки.

```
┌─────────────────────────────────────┐     current.csv      ┌──────────────────────────────────┐
│  SCANNER (writer)                   │  ─────────────────►  │  EXECUTOR (reader + trader)      │
│  FundingShortListSignalCarryTradeBot│                      │  FundingSignalCarryTradeBot      │
│  или FundingSignalScannerBot        │                      │                                  │
└─────────────────────────────────────┘                      └──────────────────────────────────┘
         │                                                              │
         │ CoinGlass / Screener scan                                    │ Connect → Entry → Exit
         ▼                                                              ▼
   OsEngine Screeners (binance, bybit, okx, bitget)              Реальные / paper-сделки
```

---

## Основные боты (production)

### 1. Scanner — `FundingShortListSignalCarryTradeBot` v1.2.0 *(рекомендуется)*

**Роль:** источник сигналов на базе короткого списка монет с CoinGlass.

| Этап | Действие |
|------|----------|
| 1 | Парсит [CoinGlass FrArbitrage](https://www.coinglass.com/ru/FrArbitrage) через **Microsoft.Playwright .NET** (headless Chromium) |
| 2 | Читает `tr[data-row-key]` → нормализует в `BTC/USDT` |
| 3 | Батч-сканирует funding только по shortlist через OsEngine |
| 4 | Формирует арбитражные пары, считает PnL, применяет фильтры |
| 5 | Пишет `current.csv` (формат совместим с FundingArbitrageSignalsBot) |

**Не торгует.** Только CSV. **Python не требуется.**

### 2. Executor — `FundingSignalCarryTradeBot` v1.1.1

**Роль:** тонкий исполнитель carry-сделок.

| Этап | Действие |
|------|----------|
| 1 | Следит за `current.csv` (FileSystemWatcher + poll) |
| 2 | При новом сигнале — Connect нужных монет на Screener |
| 3 | За N минут до funding — открывает LONG/SHORT пару |
| 4 | Через M минут после часа — закрывает позиции, Disconnect |
| 5 | Ожидает следующий CSV |

**Не сканирует рынки.** Только читает CSV и торгует.

Торговая логика (open/close/PnL/fees) — по образцу `DynamicCarryTradeBot.cs`.

---

## Альтернативный scanner

### `FundingSignalScannerBot` v1.0.0

Тот же executor (`FundingSignalCarryTradeBot`), но другой источник shortlist:

| | ShortList Bot | Scanner Bot |
|---|---------------|-------------|
| Shortlist | CoinGlass FrArbitrage | Все монеты на Screener |
| Внешние зависимости | Microsoft.Playwright (.NET) | Нет |
| Скорость цикла | Быстрее (меньше монет) | Медленнее (полный обход) |

Оба пишут один и тот же формат CSV. **Не запускайте два scanner одновременно** в один файл.

---

## Вспомогательные боты (диагностика)

| Бот | Назначение |
|-----|------------|
| `DynamicCarryTradeBot` | Эталон полной торговой логики carry (сканирует + торгует в одном боте). Референс для executor. |
| `FundingDataTester` | Проверка получения funding с до 4 бирж, вывод полей funding в лог |
| `FundingRateRawTester` | Сбор сырых funding rate со всех вкладок для сравнения форматов |
| `NormalizationTester` | Диагностика сопоставления имён монет между биржами (BTCUSDT vs BTC-USDT-SWAP) |
| `CarryTradeDebugTester` | Отладка причин, по которым не открываются сделки |

Вспомогательные боты **не участвуют** в production-цепочке CSV → trade.

---

## Общие модули (не боты)

| Модуль | Файл | Роль |
|--------|------|------|
| FundingSignalsService | `FundingSignals/FundingSignalsService.cs` | PnL, фильтры, shortlist, запись CSV (порт Python signal_engine) |
| CoinGlassShortlistClient | `FundingSignals/CoinGlassShortlistClient.cs` | Кэш, fallback, оркестрация scrape |
| CoinGlassPlaywrightScraper | `FundingSignals/CoinGlassPlaywrightScraper.cs` | Headless Chromium → `data-row-key` |
| PlaywrightBootstrap | `FundingSignals/PlaywrightBootstrap.cs` | Автоустановка Chromium (Microsoft.Playwright) |
| SignalCsvParser | `FundingSignalCarryTradeSupport.cs` | Чтение CSV executor-ом |

---

## Формат CSV (`current.csv`)

Совместим с [FundingArbitrageSignalsBot](C:\FundingArbitrageSignalsBot):

```csv
symbol,leg_long_exchange,leg_short_exchange,funding_rate_long,funding_rate_short,spread_fund,net_profit,pnl_pct,capital,total_commissions,liquidity_score,funding_interval_minutes,long_funding_in,short_funding_in,next_funding_long_time,next_funding_short_time,created_at
BTC/USDT,binance,bybit,0.0,0.001,0.001,10.0,0.05,20000.0,0.0,2.0,480,1h 9m,1h 9m,2026-06-22T08:00:00+00:00,2026-06-22T08:00:00+00:00,2026-06-22T06:50:33+00:00
```

Путь по умолчанию: `C:\FundingArbitrageSignalsBot\data\signals\current.csv`

---

## Настройка пары основных ботов

### Предварительные требования

1. **OsEngine** с подключёнными коннекторами: Binance, Bybit, OKX, Bitget (futures/swap).
2. **Microsoft.Playwright** (NuGet в OsEngine) + Chromium — **устанавливается автоматически** при первом запросе CoinGlass (вручную, при необходимости):

```powershell
# Соберите OsEngine, затем:
powershell -ExecutionPolicy Bypass -File C:\OsEngine-master\scripts\install_coinglass_playwright.ps1
```

3. Папка для CSV (создаётся автоматически при первом экспорте).

**Python не требуется** — CoinGlass парсится средствами C# (headless Chromium).

---

### Шаг 1. Подготовка Screener (общая для обоих ботов)

Создайте **два бота** в OsEngine. На каждом — одинаковая конфигурация Screener.

| Параметр | Значение |
|----------|----------|
| Screener Count | `4` |
| Exchange Id 1 | `binance` |
| Exchange Id 2 | `bybit` |
| Exchange Id 3 | `okx` |
| Exchange Id 4 | `bitget` |

**На каждом Screener** заранее добавьте монеты (BTC, ETH, SOL и др. из shortlist).
**EventsIsOn = Off** по умолчанию — боты сами включают Connect только для монет из сигнала.

Для executor дополнительно (вкладка Exchange Mapping):

| Параметр | Пример |
|----------|--------|
| Symbol Example Ex 1 | `BTCUSDT` |
| Symbol Example Ex 2 | `BTCUSDT` |
| Symbol Example Ex 3 | `BTC-USDT-SWAP` |
| Symbol Example Ex 4 | `BTCUSDT` |

---

### Шаг 2. Scanner — `FundingShortListSignalCarryTradeBot`

| Параметр | Значение | Вкладка |
|----------|----------|---------|
| Regime | `On` | Settings |
| Signals Output Path | `C:\FundingArbitrageSignalsBot\data\signals\current.csv` | Settings |
| Scan Interval (min) | `30` | Scan |
| Shortlist Size | `15` | Scan |
| Top Signals To Export | `10` | Filters |
| CoinGlass URL | `https://www.coinglass.com/ru/FrArbitrage` | CoinGlass |
| Fallback Coin List | `BTC,ETH,SOL` | CoinGlass |

Chromium устанавливается **автоматически** при первом запросе CoinGlass (параметр всегда включён).

Запустите бота. В логе должно появиться:
```
✅ FundingShortListSignalCarryTradeBot v1.2.0 инициализирован
📡 Запрос shortlist из CoinGlass FrArbitrage...
📤 CSV экспорт: N сигналов → ...\current.csv
```

---

### Шаг 3. Executor — `FundingSignalCarryTradeBot`

| Параметр | Значение | Вкладка |
|----------|----------|---------|
| Regime | `On` | Settings |
| Signals Path | `C:\FundingArbitrageSignalsBot\data\signals\current.csv` | Settings |
| Signal Poll Interval (sec) | `10` | Settings |
| Check Before Funding (min) | `5` | Settings |
| Exit After Hour (min) | `10` | Settings |
| Paper Trading | `true` *(для теста)* | Settings |
| Min PNL % (after fees) | `0.02` | Settings |
| Volume / Volume Type | по депозиту | Settings |

**Важно:** `Signals Path` scanner = `Signals Output Path` executor (один файл).

Запустите executor **после** scanner или одновременно — executor ждёт новый CSV.

---

### Шаг 4. Проверка связки

1. Scanner пишет CSV → в логе executor: `📥 Загружено N пар из CSV`.
2. Executor делает Connect монет из сигнала.
3. За 5 мин до funding — попытка открытия (paper или live).
4. После часа + 10 мин — закрытие, Disconnect, ожидание нового CSV.

---

## Типовой цикл (временная шкала)

```
T-30min   Scanner: CoinGlass → shortlist → batch scan → CSV
T-5min    Executor: Connect монет, ожидание funding
T-5min    Executor: Open LONG (low funding) + SHORT (high funding)
T+0       Funding начисление
T+10min   Executor: Close позиции, Disconnect
          Executor: Idle, ждёт новый CSV от scanner
```

---

## Частые проблемы

| Симптом | Решение |
|---------|---------|
| CSV не обновляется | Scanner Regime=On, проверьте Playwright/Chromium, смотрите лог CoinGlass |
| Executor не видит сигнал | Одинаковый путь к CSV, проверьте права на файл |
| Монета не найдена на Screener | Добавьте инструмент на нужный Screener, проверьте Symbol Example |
| CoinGlass timeout | Увеличьте CoinGlass Timeout (sec), запустите install script |
| Два scanner пишут в один файл | Используйте только один scanner |

---

## Версии (2026-06-22)

| Компонент | Версия |
|-----------|--------|
| FundingShortListSignalCarryTradeBot | 1.2.0 |
| FundingSignalCarryTradeBot | 1.1.1 |
| FundingSignalScannerBot | 1.0.0 |
| FundingSignalsService | 1.1.0 |
| Microsoft.Playwright | 1.50.0 |

---

## Файлы

```
CustomBots/
├── FundingShortListSignalCarryTradeBot.cs   # Scanner (CoinGlass shortlist)
├── FundingSignalScannerBot.cs               # Scanner (полный Screener)
├── FundingSignalCarryTradeBot.cs            # Executor
├── FundingSignalCarryTradeSupport.cs        # CSV parser, timing, symbols
├── DynamicCarryTradeBot.cs                  # Эталон торговой логики
├── FundingSignals/
│   ├── FundingSignalsService.cs
│   ├── CoinGlassShortlistClient.cs
│   ├── CoinGlassPlaywrightScraper.cs
│   └── PlaywrightBootstrap.cs
└── README_FundingCarryTradeBots.md          # этот файл

scripts/
└── install_coinglass_playwright.ps1         # установка Playwright
```
