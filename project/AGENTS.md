# AGENTS.md — Правила для ИИ-агентов

> Действует на корень проекта и подкаталоги. Собственный `AGENTS.md` в подкаталоге имеет приоритет.

## Перед работой

1. [`CONTEXT.md`](CONTEXT.md) — карта проекта.
2. [`CONTEXT_CODING_GUIDELINES.md`](CONTEXT_CODING_GUIDELINES.md) — стиль кода.
3. Доменный `CONTEXT_*.md` по задаче.
4. Новые funding/carry-trade боты — [`.cursor/rules/carry-trade-new-bot.mdc`](../.cursor/rules/carry-trade-new-bot.mdc) + [`README_FundingCarryTradeBots.md`](OsEngine/Robots/CustomBots/README_FundingCarryTradeBots.md).
5. Smart Money Divergence — [`.cursor/rules/smart-money-divergence.mdc`](../.cursor/rules/smart-money-divergence.mdc) + [`README_SmartMoneyDivergence.md`](OsEngine/Robots/CustomBots/README_SmartMoneyDivergence.md).
6. Pump/Dump Leading — [`.cursor/rules/pump-dump-leading.mdc`](../.cursor/rules/pump-dump-leading.mdc) + [`README_PumpDumpLeading.md`](OsEngine/Robots/CustomBots/README_PumpDumpLeading.md).

## Принципы

- Код изменяется только через инструменты (`WriteFile`, `StrReplaceFile`, `Shell`). Показать код в чате — не замена.
- Минимальные изменения. Сохраняй стиль и сигнатуры.
- Не ломай обратную совместимость без необходимости.
- Собирай и тестируй после правок.

## Сборка и тесты

Репозиторий: **`C:\OsEngine-master`** — единственное дерево OsEngine (single-instance; отдельного TEST-дерева больше нет). Скрипты Stop/Start работают с `OsEngine.exe` этого дерева по пути (не глобальный taskkill).

```powershell
# Перед rebuild — остановить OsEngine этого дерева (по пути):
.\scripts\Stop-TestOsEngine.ps1

# Сборка
dotnet build OsEngine.sln

# Старт OsEngine (-robotslight); single-instance guard откажет, если уже запущен другой OsEngine.exe:
.\scripts\Start-TestOsEngine.ps1
# или: project\OsEngine\bin\Debug\start_test_osengine_robots_light.bat
```

Exe: `project\OsEngine\bin\Debug\OsEngine.exe`.  
**Не** штатный `start_osengine_robots_light.bat` (глобальный tasklist). **Не** `taskkill /F /IM OsEngine.exe`.

```bash
# Тестовый стенд MCP
cd Tests/McpTestStand/OsEngine.McpApi.TestStand/bin/Debug/net10.0
./OsEngine.McpApi.TestStand.exe
```

Цель стенда: **78/78 passed**.

## Исследование кода

- Известный путь / 1–2 запроса: `ReadFile`, `Grep`.
- Больше 3 запросов или незнакомый модуль: `Agent(subagent_type="explore")`.
- Планирование: `Agent(subagent_type="plan")`.
- Сложная задача: `Agent(subagent_type="coder")`.

## Запрещено без разрешения пользователя

- `git commit`, `git push`, `git reset`, `git rebase`.
- Изменения файлов за пределами рабочей директории.
- Установка ПО за пределами рабочей директории.
- Операции с правами администратора.

## Обновляй документацию

Если меняешь:

- MCP API → `CONTEXT_MCP.md`, `CONTEXT_MCP_API_DEVELOPMENT.md`.
- Сценарии MCP → `CONTEXT_MCP_SCENARIO.md`.
- Соглашения → `CONTEXT_CODING_GUIDELINES.md`.
- Карту проекта → `CONTEXT.md`.
- Правила агентов → этот файл.

## Среда

- Windows, Git Bash.
- Пути в Shell: используй относительные пути от рабочей директории проекта (`./OsEngine/...`, `./Tests/...`).
- Долгие операции — с `run_in_background=true`.

## Спрашивай пользователя

- Несколько валидных подходов.
- Неясный масштаб или требования.
- Нужны реальные учётные данные для тестов.

## Чек-лист перед ответом

- [ ] Код записан в файловую систему.
- [ ] `dotnet build OsEngine.sln` успешно.
- [ ] Релевантные тесты пройдены.
- [ ] Документация обновлена при необходимости.
- [ ] Git не мутировал без разрешения.
