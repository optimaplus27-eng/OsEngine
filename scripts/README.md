# Leverage automation (`set_leverage_x10.py`)

Sets a unified **x10 cross** leverage across all connected futures exchanges
(Binance Futures, Bybit, OKX, BitGet Futures) and keeps **new listings** at x10
automatically.

- Version: **1.0.0**
- Default target: **x10**, **cross** margin
- Safe by default: **dry-run** unless you pass `--apply`

## How it works

1. **Credentials** are read straight from OsEngine server param files in
   `project/OsEngine/bin/Debug/Engine/<Server>Params.txt` (plaintext
   `Type^Name^Value` lines, parsed positionally: first `String` = public key,
   `Password`(s) = secret [, passphrase]). Language-independent.
2. **Scope**: either carry coins from the signals CSV (default) or the full
   USDT-perp universe of each exchange (`--all`).
3. **Max leverage** per symbol is fetched from each exchange and the target is
   clamped to `min(leverage, exchange_max)` so low-cap symbols never error.
4. Margin mode is set to **cross**, then leverage is set. Benign responses
   (`not modified`, `no need to change`, delisted/closed symbols) are treated as
   success. Transient `HTTP 429` is retried with backoff. Repeated permission
   errors abort that exchange early.

## New-listing automation

A small JSON **state file** (`leverage_state.json`, gitignored) tracks the
symbols already processed per exchange. New listings = current universe minus
state.

| Mode | What it does |
|------|--------------|
| `--init-state` | Seed state with the CURRENT universe (no API writes), then exit. Run once so existing listings aren't re-touched. |
| `--once` | Single scan: apply x10 to NEW listings only, persist state, exit. Ideal for Task Scheduler. |
| `--watch` | Same as `--once` but loops forever every `--interval` seconds. |

`--all`, `--watch`, `--once`, `--init-state` all operate on the full exchange
universe automatically.

## Usage

```powershell
python set_leverage_x10.py                  # dry-run, carry coins from CSV
python set_leverage_x10.py --apply --all    # set x10 on ALL USDT perps
python set_leverage_x10.py --init-state     # seed state with current universe
python set_leverage_x10.py --once  --apply  # apply to new listings only
python set_leverage_x10.py --watch --apply --interval 600
```

Key flags: `--leverage N` (default 10), `--exchanges binance,bybit,okx,bitget`,
`--state PATH`, `--engine-dir PATH`, `--csv PATH`.

## Scheduled task (Windows)

`set_leverage_new_listings.bat` runs `--once --apply` and logs to
`scripts/logs/leverage_YYYY-MM-DD.log`. It is wired into Task Scheduler via
`leverage_task.xml` as task **`OsEngine\SetLeverageNewListings`**, running daily
at **02:45 / 10:45 / 18:45** under the `SYSTEM` account (no login/password
required).

```powershell
# (re)install the task
schtasks /Create /TN "OsEngine\SetLeverageNewListings" /XML "C:\OsEngine-master\scripts\leverage_task.xml" /F
# run now / inspect / remove
schtasks /Run    /TN "OsEngine\SetLeverageNewListings"
schtasks /Query  /TN "OsEngine\SetLeverageNewListings" /V /FO LIST
schtasks /Delete /TN "OsEngine\SetLeverageNewListings" /F
```

## Files

| File | Purpose |
|------|---------|
| `set_leverage_x10.py` | Main script (all modes). |
| `set_leverage_new_listings.bat` | Task Scheduler wrapper (`--once --apply` + logging). |
| `leverage_task.xml` | Task definition (3 daily triggers, SYSTEM). |
| `leverage_state.json` | Processed-symbols state (generated, gitignored). |
| `logs/` | Daily run logs (generated, gitignored). |

## OsEngine profiling (`Profile-OsEngine.ps1`)

CPU trace для carry-trade. **Production executor:** `FundingSignalCarryTradePNLBot` (лог `PricePNLLog_*`); сценарии B/C снимать при Regime=On на PricePNL.

```powershell
dotnet tool install -g dotnet-trace
.\Profile-OsEngine.ps1 -Scenario B -DurationSec 180   # PricePNL entry window
.\Profile-OsEngine.ps1 -Scenario A -DurationSec 120   # scanner :35 UTC
.\Profile-OsEngine.ps1 -Scenario C -DurationSec 120   # armed position
```

Output: `project/OsEngine/bin/Debug/Engine/Log/Profile/`. See `PROFILING_STEP6_README.txt` there.

## Notes

- Idempotent: re-running is safe; already-set leverage/margin is reported as
  "not modified".
- Bybit requires the API key to have **Unified Trading → Trade/Positions**
  permission (and IP allow-list if enabled), otherwise it returns `10005`.
