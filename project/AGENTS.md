# AGENTS.md — среда этого репозитория

> Действует на корень и подкаталоги. Свой `AGENTS.md` в подкаталоге имеет приоритет.

## Боты (CustomBots)

Это **твои** торговые схемы. Перед правками читай доменный rule + README, не карту всего OsEngine.

| Схема | Rule | README |
|-------|------|--------|
| Carry / PricePNL / Predictive / Basis | [`.cursor/rules/carry-trade-new-bot.mdc`](../.cursor/rules/carry-trade-new-bot.mdc) | `README_FundingCarryTradeBots.md` |
| Smart Money Divergence | [`.cursor/rules/smart-money-divergence.mdc`](../.cursor/rules/smart-money-divergence.mdc) | `README_SmartMoneyDivergence.md` |
| Pump/Dump Leading | [`.cursor/rules/pump-dump-leading.mdc`](../.cursor/rules/pump-dump-leading.mdc) | `README_PumpDumpLeading.md` |
| Structure Break Squeeze | [`.cursor/rules/structure-break-squeeze.mdc`](../.cursor/rules/structure-break-squeeze.mdc) | `README_StructureBreakSqueeze.md` |

Движок OsEngine (не CustomBots): `CONTEXT.md` и нужный `CONTEXT_*.md` по задаче.

## Процесс OsEngine

Единственное дерево: **`C:\OsEngine-master`**. Один `OsEngine.exe` (общий публичный IP → 429). Отдельного TEST-дерева нет.

```powershell
.\scripts\Stop-TestOsEngine.ps1          # перед rebuild; по пути этого дерева
dotnet build OsEngine.sln
.\scripts\Start-TestOsEngine.ps1         # cwd=bin\Debug, -robotslight; отказ если уже запущен другой OsEngine.exe
```

Exe: `project\OsEngine\bin\Debug\OsEngine.exe`.  
**Не** `taskkill /F /IM OsEngine.exe`. **Не** штатный `start_osengine_robots_light.bat` (глобальный tasklist).

## Git и границы

Без явной просьбы пользователя: не `git commit` / `push` / `reset` / `rebase`.  
Не ставить ПО и не менять файлы вне рабочей директории.
