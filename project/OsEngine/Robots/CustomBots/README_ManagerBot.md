# ManagerBot — управление OsEngine и Windows-сервером

Сервисный бот **не торгует**. Принимает команды из Telegram и UI OsEngine, выполняет bat-скрипты и отдаёт статус сервера.

| Версия | Файл |
|--------|------|
| **ManagerBot `v1.0.0`** | `ManagerBot.cs`, `ManagerBotSupport.cs` |

> **Платформа:** OsEngine `2.0.1.7` (`net10.0-windows`). Вся логика в `CustomBots`, ядро не модифицируется.

---

## Команды

| Кнопка / Telegram | Действие | По умолчанию |
|-------------------|----------|--------------|
| **СТОП** | Остановить OsEngine | `stop_osengine_robots.bat` |
| **РЕ-СТАРТ** | Перезапуск OsEngine | `restart_osengine_robots_light.bat` |
| **СЕРВЕР** | Stop OsEngine + перезагрузка Windows | `Reboot Delay Sec` (60 с) |
| **СТАТУС** | Сводка OsEngine + RAM/CPU/диск/uptime | — |

Telegram-клавиатура: `⏹ СТОП` | `🔄 РЕ-СТАРТ` / `🖥 СЕРВЕР` | `📊 СТАТУС`

---

## Настройка

1. Создать робота **ManagerBot** в OsEngine.
2. **Regime = On** — иначе команды не принимаются.
3. Вкладка **Telegram (доп.)**: токен и chat id отдельного бота-менеджера.
4. Вкладка **Security**: `Whitelist chat id вкл.` (рекомендуется **On**) + доп. chat id при необходимости.
5. Вкладка **Scripts**: пути к bat-файлам (при необходимости).
6. UI: вкладка **«Управление»** — те же команды с подсказками (ToolTip).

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
| `ManagerBotSupport.cs` | Статус, bat, reboot, whitelist, маршрутизация |
| `ManagerBotSupportTests.cs` | Unit-тесты (OsEngine.Tests) |
| `VERSION_ManagerBot.txt` | История версий |

---

## Тесты

```powershell
dotnet test project/OsEngine.Tests/OsEngine.Tests.csproj --filter "FullyQualifiedName~ManagerBotSupportTests"
```

---

## Память и lifecycle

- `DeleteBot`: отписка от событий, `Dispose` UI, `SecondaryTelegramNotifier`, `TelegramFanoutNotifier` (осн./доп.).
- Worker-потоки команд — `IsBackground`, без бесконечных таймеров в боте.
- `SecondaryTelegramNotifier` — единственный long-poll поток Telegram.

---

## Важно

- **СЕРВЕР** требует прав администратора для `shutdown /r`.
- **СТОП / РЕ-СТАРТ / СЕРВЕР** через Telegram останавливают OsEngine — ManagerBot тоже завершится (кроме сценария reboot: stop+shutdown в отдельном `cmd`).
