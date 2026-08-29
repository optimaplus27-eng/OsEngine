# ManagerBot — управление OsEngine и Windows-сервером

Сервисный бот **не торгует**. Принимает команды из Telegram и UI OsEngine, выполняет bat-скрипты и отдаёт статус сервера.

| Версия | Файл |
|--------|------|
| **ManagerBot `v1.0.9`** | `ManagerBot.cs`, `ManagerBotSupportCore.cs`, `ManagerBotSupport.cs` (OsTrader adapter) |

> **Платформа:** OsEngine `2.0.1.8` (`net10.0-windows`). MCP health: `server_management_get_health`. Вся логика в `CustomBots`, ядро не модифицируется.

---

## Команды

| Кнопка / Telegram | Действие | По умолчанию |
|-------------------|----------|--------------|
| **СТОП** | Штатное завершение OsEngine | `MainWindow.Close()` (~5–12 сек сохранение) |
| **РЕ-СТАРТ** | Штатное завершение + повторный запуск | PowerShell-watcher: ждёт выход `OsEngine.exe`, пауза **Restart Start Delay Sec**, `OsEngine.exe -robotslight` |
| **СЕРВЕР** | Штатное завершение + перезагрузка Windows | Как РЕ-СТАРТ: `MainWindow.Close()`, watcher ждёт выход `OsEngine.exe`, затем `shutdown /r` (**Reboot Delay Sec**) |
| **СТАТУС** | Сводка OsEngine + RAM/CPU/диск/uptime | — |

Telegram-клавиатура: `⏹ СТОП` | `🔄 РЕ-СТАРТ` / `🖥 СЕРВЕР` | `📊 СТАТУС`

---

## Настройка

1. Создать робота **ManagerBot** в OsEngine.
2. **Regime = On** — иначе команды не принимаются.
3. Вкладка **Telegram (доп.)**: токен и chat id отдельного бота-менеджера.
4. Вкладка **Security**: `Whitelist chat id вкл.` (рекомендуется **On**) + доп. chat id при необходимости.
5. Вкладка **Scripts**: пути к bat-файлам; **Start OsEngine Light Bat** — скрипт повторного запуска после рестарта.
6. **Restart Start Delay Sec** (Settings) — пауза **после выхода процесса** OsEngine перед стартом (default 15 сек).
7. **Reboot Delay Sec** (Settings) — задержка `shutdown /r` **после выхода** OsEngine (default 60 сек).
8. UI: вкладка **«Управление»** — те же команды с подсказками (ToolTip).
9. Вкладка **Watchdog** — плановый РЕ-СТАРТ по памяти / zombie Connect (см. ниже). Требует **Regime = On**.

### Planned Restart Watchdog (v1.0.9)

Автоматический штатный РЕ-СТАРТ (тот же путь, что кнопка **РЕ-СТАРТ**), если процесс деградирует. **Не** рестартует при живых ногах и в окне hourly funding.

| Параметр | Default | Смысл |
|----------|---------|--------|
| Planned Restart Watchdog | On | Вкл/выкл контроля |
| Memory Restart Threshold MB | 2800 | WorkingSet ≥ порога |
| Memory Sustain (min) | 20 | Порог должен держаться N минут |
| Zombie HARD Restart Count | 6 | Число `HARD … zombie Connect` в логах |
| Zombie Window (min) | 30 | Окно подсчёта HARD |
| Min Uptime Before Restart (min) | 45 | Не рестартить сразу после старта |
| Watchdog Probe (sec) | 60 | Интервал проверки |

Перед kill: defer если journal Open/Opening/Closing **или** минута UTC &lt;10 / ≥50; на Memory — LOH CompactOnce + GC, повторный WS, отмена если уже ниже порога. Defer-лог ≤1/5 мин.

Источники zombie: tail дневных `PricePNLLog_*.txt` / `BasisSpreadBotLog_*.txt` (`Engine\Log`). Перед рестартом — лог + Telegram (если доп. TG настроен).

### Whitelist chat id

- В whitelist входят **Доп. Telegram Chat Id** + слоты `Whitelist Chat Id 1..3`.
- Команды от чужих chat id **отклоняются**, попытка пишется в лог.
- `Whitelist chat id вкл. = Off` — только для отладки (небезопасно).

### Доп. получатели Telegram

Как у FundingShortList: вкладки **Telegram (осн.)** и **(доп.)** — до 3 получателей (chat id + уровень User/User+Error/All).

---

## Файлы

| Файл | Назначение |
|------|------------|
| `ManagerBot.cs` | BotPanel: UI, Telegram, делегирование команд |
| `ManagerBotSupportCore.cs` | Testable-логика: статус, bat, reboot, whitelist, маршрутизация, отчёт |
| `ManagerBotSupport.cs` | OsTrader-адаптер: `ManagerBotsReportCollector`, `ManagerLivePositionCounter` |
| `ManagerBotSupportTests.cs` | Unit-тесты (OsEngine.Tests, линк на Core) |
| `VERSION_ManagerBot.txt` | История версий |

---

## Тесты

```powershell
dotnet test project/OsEngine.Tests/OsEngine.Tests.csproj --filter "FullyQualifiedName~ManagerBotSupportTests"
```

---

## Память и lifecycle

- `DeleteBot`: отписка от событий, `Dispose` UI, `SecondaryTelegramNotifier`, `TelegramFanoutNotifier` (осн./доп.), `_watchdogTimer`.
- Worker-потоки команд — `IsBackground`.
- `SecondaryTelegramNotifier` — long-poll Telegram; `_watchdogTimer` — probe планового рестарта.
- **v1.0.9:** Watchdog defer live/funding + GC compact перед Memory-kill; defaults 2800×20 / uptime 45. `_lastWatchdogDeferLogUtc`; Count журналов эфемерен. Утечек нет.
- **v1.0.8:** Planned Restart Watchdog — Timer + `ManagerPlannedRestartLogic`; чтение логов `TakeLast` без накопления. Утечек не добавлено.
- **v1.0.7:** отчёт БОТЫ — `ManagerBotLogMatch` (raw line + age); Heartbeat/сканер age по timestamp; версии PNL/SmartMoney — init по всему дневному логу + fallback; `File.ReadLines` без накопления. Утечек не добавлено.
- **v1.0.6:** `ManagerBotSupportCore` + тонкий OsTrader-адаптер; unit-тесты без `ProjectReference` на OsEngine.dll; эфемерный `List` на `Collect()`. Утечек не добавлено.
- **v1.0.4:** **СТАТУС** и ответы команд из Telegram — одно сообщение (`DeliverUserFacingMessage`: Telegram → `NotifyUser` + лог OsEngine; UI → `SendLog`). Утечек не добавлено.
- **v1.0.3:** **СЕРВЕР** — как **РЕ-СТАРТ**: сначала штатное закрытие OsEngine, PowerShell-watcher ждёт выход процесса, затем `shutdown /r`. Без `taskkill`/stop.bat. Ошибки shutdown: `%TEMP%\ManagerBot-reboot.log`. Требуются права администратора.
- **v1.0.2:** рестарт — PowerShell-watcher ждёт завершения `OsEngine.exe`, затем `Start-Process` (не зависит от бага `ERRORLEVEL` в start.bat). Утечек не добавлено.
- **v1.0.1:** рестарт — detached `cmd.exe` (fire-and-forget, без `WaitForExit`); стоп/рестарт не держат дочерние процессы OsEngine. Утечек не добавлено.

---

## Важно

- **СЕРВЕР** требует прав администратора для `shutdown /r` (иначе watcher пишет код в `%TEMP%\ManagerBot-reboot.log`).
- **СТОП / РЕ-СТАРТ / СЕРВЕР** через Telegram вызывают штатное закрытие OsEngine (с сохранением). **СЕРВЕР** сначала закрывает OsEngine, перезагрузка Windows — после выхода процесса.
