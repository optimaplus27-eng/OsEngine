#!/usr/bin/env python3
# -*- coding: utf-8 -*-
r"""
Set unified leverage (default x10, cross margin) across all 4 connected
exchanges (Binance Futures, Bybit, OKX, BitGet Futures).

- API keys are read from OsEngine server param files (Engine\<Server>Params.txt),
  plaintext "Type^Name^Value" lines. Keys are parsed positionally by Type
  (first String = public key, Password(s) = secret [, passphrase]) so it is
  independent of the UI language.
- Scope is either carry coins from the signals CSV (column 0 "BASE/USDT") or the
  full USDT-perp universe of each exchange (--all).
- Per-symbol max leverage is fetched from each exchange (public) and the target
  is clamped to min(LEVERAGE, max) so symbols with a lower cap don't error.

New-listing automation:
- --init-state : seed a state file with the CURRENT universe (no API writes).
- --once       : single scan; apply leverage to NEW listings only, then exit
                 (ideal for Windows Task Scheduler).
- --watch      : same as --once but loops forever every --interval seconds.

SAFETY: dry-run by default. Nothing is sent to exchanges unless you pass --apply.

Usage:
  python set_leverage_x10.py                 # dry-run: carry coins from CSV
  python set_leverage_x10.py --apply --all   # set x10 on ALL USDT perps
  python set_leverage_x10.py --init-state    # seed state with current universe
  python set_leverage_x10.py --once --apply  # apply to new listings only (cron)
  python set_leverage_x10.py --watch --apply --interval 600
"""
import argparse
import base64
import hashlib
import hmac
import json
import os
import sys
import time
import urllib.parse
import urllib.request
from datetime import datetime, timezone

__version__ = "1.0.0"

ENGINE_DIR = r"C:\OsEngine-master\project\OsEngine\bin\Debug\Engine"
SIGNALS_CSV = r"C:\FundingArbitrageSignalsBot\data\signals\current.csv"
STATE_FILE = r"C:\OsEngine-master\scripts\leverage_state.json"

PARAM_FILES = {
    "binance": "BinanceFuturesParams.txt",
    "bybit": "BybitParams.txt",
    "okx": "OKXParams.txt",
    "bitget": "BitGetFuturesParams.txt",
}

HTTP_TIMEOUT = 20


# --------------------------------------------------------------------------- #
# Helpers
# --------------------------------------------------------------------------- #
try:
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
except Exception:  # noqa
    pass


def log(msg):
    try:
        print(msg, flush=True)
    except Exception:  # noqa
        print(msg.encode("ascii", "replace").decode("ascii"), flush=True)


def mask(secret):
    if not secret:
        return "<empty>"
    if len(secret) <= 6:
        return "*" * len(secret)
    return secret[:3] + "*" * (len(secret) - 6) + secret[-3:]


def http(method, url, headers=None, data=None):
    body = None
    if data is not None:
        body = data.encode("utf-8") if isinstance(data, str) else data
    headers = dict(headers or {})
    headers.setdefault(
        "User-Agent",
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36",
    )
    req = urllib.request.Request(url, data=body, method=method, headers=headers)
    try:
        with urllib.request.urlopen(req, timeout=HTTP_TIMEOUT) as resp:
            return resp.status, resp.read().decode("utf-8")
    except urllib.error.HTTPError as e:
        return e.code, e.read().decode("utf-8")
    except Exception as e:  # noqa
        return -1, str(e)


def parse_params(path):
    """Return dict: public, secret, passphrase (positional by Type token)."""
    pub, passwords = None, []
    with open(path, "r", encoding="utf-8-sig") as f:
        for line in f:
            line = line.rstrip("\n").rstrip("\r")
            if not line:
                continue
            parts = line.split("^")
            if len(parts) < 3:
                continue
            ptype, _name, value = parts[0], parts[1], parts[2]
            if ptype == "String" and pub is None:
                pub = value
            elif ptype == "Password":
                passwords.append(value)
    return {
        "public": pub,
        "secret": passwords[0] if len(passwords) >= 1 else None,
        "passphrase": passwords[1] if len(passwords) >= 2 else None,
    }


def read_carry_coins(path):
    coins = []
    seen = set()
    with open(path, "r", encoding="utf-8-sig") as f:
        first = True
        for line in f:
            if first:
                first = False
                continue
            line = line.strip()
            if not line:
                continue
            sym = line.split(",")[0].strip()  # e.g. RAVE/USDT
            base = sym.split("/")[0].strip().upper()
            if base and base not in seen:
                seen.add(base)
                coins.append(base)
    return coins


# --------------------------------------------------------------------------- #
# Symbol builders
# --------------------------------------------------------------------------- #
def market_symbol(exchange, base):
    if exchange == "okx":
        return f"{base}-USDT-SWAP"
    return f"{base}USDT"  # binance / bybit / bitget


def exchange_symbols(exchange, coins, maxmap):
    """Symbols to process: either carry coins mapped per exchange, or (coins=None)
    the full USDT-perp universe from the exchange max-leverage map."""
    if coins is not None:
        return [market_symbol(exchange, b) for b in coins]
    # --all: full universe, filtered to USDT perps
    syms = list(maxmap.keys())
    if exchange == "okx":
        return sorted(s for s in syms if s.endswith("-USDT-SWAP"))
    return sorted(s for s in syms if s.endswith("USDT"))


def _is_auth_error(bad_results):
    """True if a failed result looks like a permission/auth/IP problem."""
    for _p, _st, body in bad_results:
        b = (body or "").lower()
        if ("10005" in body or "permission denied" in b or "unauthorized" in b
                or "api key" in b or "ip" in b and "white" in b):
            return True
    return False


# --------------------------------------------------------------------------- #
# Max-leverage maps (public endpoints)
# --------------------------------------------------------------------------- #
def binance_max_leverage():
    status, txt = http("GET", "https://fapi.binance.com/fapi/v1/exchangeInfo")
    out = {}
    if status == 200:
        for s in json.loads(txt).get("symbols", []):
            # exchangeInfo has no max leverage; use leverageBracket below.
            out[s["symbol"]] = None
    return out


def binance_bracket_max(api_key, secret):
    """Signed: max leverage per symbol from leverageBracket."""
    ts = int(time.time() * 1000)
    query = f"timestamp={ts}"
    sig = hmac.new(secret.encode(), query.encode(), hashlib.sha256).hexdigest()
    url = f"https://fapi.binance.com/fapi/v1/leverageBracket?{query}&signature={sig}"
    status, txt = http("GET", url, headers={"X-MBX-APIKEY": api_key})
    out = {}
    if status == 200:
        for item in json.loads(txt):
            sym = item.get("symbol")
            brs = item.get("brackets", [])
            if sym and brs:
                out[sym] = max(int(b.get("initialLeverage", 1)) for b in brs)
    return out, status, txt


def bybit_max_leverage():
    out = {}
    cursor = ""
    for _ in range(10):
        url = "https://api.bybit.com/v5/market/instruments-info?category=linear&limit=1000"
        if cursor:
            url += f"&cursor={urllib.parse.quote(cursor)}"
        status, txt = http("GET", url)
        if status != 200:
            break
        d = json.loads(txt)
        res = d.get("result", {})
        for it in res.get("list", []):
            lf = it.get("leverageFilter", {})
            try:
                out[it["symbol"]] = float(lf.get("maxLeverage", "0"))
            except Exception:  # noqa
                pass
        cursor = res.get("nextPageCursor") or ""
        if not cursor:
            break
    return out


def okx_max_leverage():
    out = {}
    status, txt = http("GET", "https://www.okx.com/api/v5/public/instruments?instType=SWAP")
    if status == 200:
        for it in json.loads(txt).get("data", []):
            try:
                out[it["instId"]] = float(it.get("lever", "0"))
            except Exception:  # noqa
                pass
    return out


def bitget_max_leverage():
    out = {}
    status, txt = http(
        "GET",
        "https://api.bitget.com/api/v2/mix/market/contracts?productType=USDT-FUTURES",
    )
    if status == 200:
        for it in json.loads(txt).get("data", []):
            try:
                out[it["symbol"]] = float(it.get("maxLever", "0"))
            except Exception:  # noqa
                pass
    return out


# --------------------------------------------------------------------------- #
# Set-leverage calls (signed)
# --------------------------------------------------------------------------- #
def binance_set(api_key, secret, symbol, lev):
    results = []
    for path, params in (
        ("/fapi/v1/marginType", {"symbol": symbol, "marginType": "CROSSED"}),
        ("/fapi/v1/leverage", {"symbol": symbol, "leverage": int(lev)}),
    ):
        params["timestamp"] = int(time.time() * 1000)
        query = urllib.parse.urlencode(params)
        sig = hmac.new(secret.encode(), query.encode(), hashlib.sha256).hexdigest()
        url = f"https://fapi.binance.com{path}?{query}&signature={sig}"
        status, txt = http("POST", url, headers={"X-MBX-APIKEY": api_key})
        results.append((path, status, txt))
    return results


def bybit_set(api_key, secret, symbol, lev):
    ts = str(int(time.time() * 1000))
    recv = "5000"
    body = json.dumps(
        {"category": "linear", "symbol": symbol,
         "buyLeverage": str(int(lev)), "sellLeverage": str(int(lev))}
    )
    pre = ts + api_key + recv + body
    sign = hmac.new(secret.encode(), pre.encode(), hashlib.sha256).hexdigest()
    headers = {
        "X-BAPI-API-KEY": api_key,
        "X-BAPI-TIMESTAMP": ts,
        "X-BAPI-RECV-WINDOW": recv,
        "X-BAPI-SIGN": sign,
        "Content-Type": "application/json",
    }
    status, txt = http("POST", "https://api.bybit.com/v5/position/set-leverage",
                       headers=headers, data=body)
    return [("/v5/position/set-leverage", status, txt)]


def okx_set(api_key, secret, passphrase, inst_id, lev):
    ts = datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.") + \
        f"{datetime.now(timezone.utc).microsecond // 1000:03d}Z"
    path = "/api/v5/account/set-leverage"
    body = json.dumps({"instId": inst_id, "lever": str(int(lev)), "mgnMode": "cross"})
    pre = ts + "POST" + path + body
    sign = base64.b64encode(
        hmac.new(secret.encode(), pre.encode(), hashlib.sha256).digest()
    ).decode()
    headers = {
        "OK-ACCESS-KEY": api_key,
        "OK-ACCESS-SIGN": sign,
        "OK-ACCESS-TIMESTAMP": ts,
        "OK-ACCESS-PASSPHRASE": passphrase,
        "Content-Type": "application/json",
    }
    status, txt = http("POST", f"https://www.okx.com{path}", headers=headers, data=body)
    return [(path, status, txt)]


def bitget_sign(secret, ts, method, path, body):
    pre = ts + method + path + body
    return base64.b64encode(
        hmac.new(secret.encode(), pre.encode(), hashlib.sha256).digest()
    ).decode()


def bitget_set(api_key, secret, passphrase, symbol, lev):
    results = []
    for path, payload in (
        ("/api/v2/mix/account/set-margin-mode",
         {"symbol": symbol, "productType": "USDT-FUTURES",
          "marginCoin": "USDT", "marginMode": "crossed"}),
        ("/api/v2/mix/account/set-leverage",
         {"symbol": symbol, "productType": "USDT-FUTURES",
          "marginCoin": "USDT", "leverage": str(int(lev))}),
    ):
        ts = str(int(time.time() * 1000))
        body = json.dumps(payload)
        sign = bitget_sign(secret, ts, "POST", path, body)
        headers = {
            "ACCESS-KEY": api_key,
            "ACCESS-SIGN": sign,
            "ACCESS-TIMESTAMP": ts,
            "ACCESS-PASSPHRASE": passphrase,
            "Content-Type": "application/json",
            "locale": "en-US",
        }
        status, txt = http("POST", f"https://api.bitget.com{path}",
                           headers=headers, data=body)
        results.append((path, status, txt))
    return results


# --------------------------------------------------------------------------- #
# Universe + apply helpers (shared by single-run and watch modes)
# --------------------------------------------------------------------------- #
def fetch_maxlev(creds):
    """Per-exchange {symbol: max_leverage} map (public/signed endpoints)."""
    maxlev = {}
    if "binance" in creds:
        bmap, st, _ = binance_bracket_max(creds["binance"]["public"], creds["binance"]["secret"])
        maxlev["binance"] = bmap
        log(f"[binance] leverageBracket loaded: {len(bmap)} symbols (http {st})")
    if "bybit" in creds:
        maxlev["bybit"] = bybit_max_leverage()
        log(f"[bybit] instruments loaded: {len(maxlev['bybit'])} symbols")
    if "okx" in creds:
        maxlev["okx"] = okx_max_leverage()
        log(f"[okx] instruments loaded: {len(maxlev['okx'])} symbols")
    if "bitget" in creds:
        maxlev["bitget"] = bitget_max_leverage()
        log(f"[bitget] contracts loaded: {len(maxlev['bitget'])} symbols")
    return maxlev


def apply_to_symbols(ex, creds, maxlev, symbols, leverage, apply, verbose=True):
    """Set cross + leverage for each symbol of one exchange.
    Returns (ok, clamped, skipped, errors, aborted, done_symbols)."""
    ok = clamped = skipped = errors = 0
    aborted = False
    done = []
    consecutive_auth_err = 0

    for sym in symbols:
        mx = maxlev.get(ex, {}).get(sym)
        if mx is None or mx <= 0:
            skipped += 1
            continue
        target = min(leverage, int(mx))
        tag = "" if target == leverage else f" (clamped from {leverage}, max {int(mx)})"
        if target < leverage:
            clamped += 1

        if not apply:
            ok += 1
            done.append(sym)
            if verbose:
                log(f"[{ex}] {sym}: set x{target}{tag}  [dry-run]")
            continue

        def _do_set():
            if ex == "binance":
                return binance_set(creds[ex]["public"], creds[ex]["secret"], sym, target)
            if ex == "bybit":
                return bybit_set(creds[ex]["public"], creds[ex]["secret"], sym, target)
            if ex == "okx":
                return okx_set(creds[ex]["public"], creds[ex]["secret"],
                               creds[ex]["passphrase"], sym, target)
            if ex == "bitget":
                return bitget_set(creds[ex]["public"], creds[ex]["secret"],
                                  creds[ex]["passphrase"], sym, target)
            return []

        try:
            res = _do_set()
            bad = [r for r in res if not _is_ok(ex, r)]
            # retry on transient rate-limit (HTTP 429) with backoff
            for attempt in range(3):
                if not any(stt == 429 for _p, stt, _b in bad):
                    break
                time.sleep(1.0 + attempt)
                res = _do_set()
                bad = [r for r in res if not _is_ok(ex, r)]
            if bad:
                errors += 1
                if _is_auth_error(bad):
                    consecutive_auth_err += 1
                else:
                    consecutive_auth_err = 0
                for p, stt, body in bad:
                    log(f"[{ex}] {sym} {p}: ERR http {stt} {body[:160]}")
                if consecutive_auth_err >= 3:
                    log(f"[{ex}] ABORT: repeated permission/auth errors "
                        f"(API key lacks rights or IP not whitelisted). "
                        f"Fix the key and re-run --exchanges {ex}.")
                    aborted = True
                    break
            else:
                ok += 1
                consecutive_auth_err = 0
                done.append(sym)
                if verbose:
                    log(f"[{ex}] {sym}: OK x{target}{tag}")
        except Exception as e:  # noqa
            errors += 1
            log(f"[{ex}] {sym}: EXC {e}")
        time.sleep(0.10)  # rate-limit courtesy

    return ok, clamped, skipped, errors, aborted, done


# --------------------------------------------------------------------------- #
# State file (tracks already-processed symbols, for new-listing detection)
# --------------------------------------------------------------------------- #
def load_state(path):
    try:
        with open(path, "r", encoding="utf-8") as f:
            d = json.load(f)
        return {k: set(v) for k, v in d.get("symbols", {}).items()}
    except FileNotFoundError:
        return {}
    except Exception as e:  # noqa
        log(f"WARN: could not read state {path}: {e}")
        return {}


def save_state(path, state):
    payload = {
        "updated": datetime.now(timezone.utc).isoformat(),
        "symbols": {k: sorted(v) for k, v in state.items()},
    }
    tmp = path + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(payload, f, indent=1)
    os.replace(tmp, path)


def init_state(args, creds, coins):
    """Seed state with the CURRENT universe so only future listings count as new."""
    maxlev = fetch_maxlev(creds)
    state = {}
    for ex in creds:
        universe = set(exchange_symbols(ex, coins, maxlev.get(ex, {})))
        state[ex] = universe
        log(f"[{ex}] state seeded with {len(universe)} symbols")
    save_state(args.state, state)
    log(f"\nState written: {args.state}")
    log("Future --watch runs will only act on symbols NOT in this state.")


def scan_new_listings(args, creds, coins, state):
    """One scan: apply leverage to NEW listings only; persists state. Returns count."""
    scan_start = datetime.now(timezone.utc).strftime("%Y-%m-%d %H:%M:%SZ")
    log(f"\n--- scan {scan_start} ---")
    maxlev = fetch_maxlev(creds)
    total_new = 0
    for ex in creds:
        universe = set(exchange_symbols(ex, coins, maxlev.get(ex, {})))
        known = state.get(ex, set())
        new_syms = sorted(universe - known)
        if not new_syms:
            log(f"[{ex}] no new listings ({len(universe)} known)")
            # keep state in sync with current universe (handles first run/seed)
            if not known:
                state[ex] = universe
                save_state(args.state, state)
            continue
        total_new += len(new_syms)
        log(f"[{ex}] NEW listings: {len(new_syms)} -> {', '.join(new_syms)}")
        ok, clamped, skipped, errors, aborted, done = apply_to_symbols(
            ex, creds, maxlev, new_syms, args.leverage, args.apply, verbose=True)
        log(f"[{ex}] new applied: ok={ok} clamped={clamped} errors={errors}"
            + ("  [ABORTED]" if aborted else ""))
        if args.apply and done:
            # only persist symbols we actually set successfully
            state[ex] = known | set(done)
            save_state(args.state, state)
    if total_new == 0:
        log("No new listings across exchanges.")
    return total_new


def scan_once(args, creds, coins):
    """Single scan then exit (for Task Scheduler)."""
    log(f"ONCE mode: target x{args.leverage} (cross), "
        f"{'APPLY' if args.apply else 'DRY-RUN'}")
    state = load_state(args.state)
    if not state:
        log("No state file yet -> first scan will treat the whole universe as 'new'.")
        log("Tip: run --init-state once to avoid re-touching existing listings.")
    scan_new_listings(args, creds, coins, state)
    return 0


def watch_loop(args, creds, coins):
    """Poll exchanges; apply leverage to NEW listings only."""
    log(f"WATCH mode: every {args.interval}s, target x{args.leverage} (cross), "
        f"{'APPLY' if args.apply else 'DRY-RUN'}")
    state = load_state(args.state)
    if not state:
        log("No state file yet -> first scan will treat the whole universe as 'new'.")
        log("Tip: run --init-state once to avoid re-touching existing listings.\n")

    while True:
        scan_new_listings(args, creds, coins, state)
        log(f"sleeping {args.interval}s ...")
        try:
            time.sleep(args.interval)
        except KeyboardInterrupt:
            log("\nStopped by user.")
            return 0


# --------------------------------------------------------------------------- #
# Main
# --------------------------------------------------------------------------- #
def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--apply", action="store_true",
                    help="Actually send set-leverage (default: dry-run)")
    ap.add_argument("--leverage", type=int, default=10)
    ap.add_argument("--exchanges", default="binance,bybit,okx,bitget")
    ap.add_argument("--engine-dir", default=ENGINE_DIR)
    ap.add_argument("--csv", default=SIGNALS_CSV)
    ap.add_argument("--all", action="store_true",
                    help="All USDT-perp symbols per exchange (superset of all tabs), "
                         "instead of carry coins from CSV")
    ap.add_argument("--watch", action="store_true",
                    help="Run forever; auto-apply leverage to NEW listings only "
                         "(diff against state file). Implies --all unless --csv scope wanted.")
    ap.add_argument("--once", action="store_true",
                    help="Single new-listing scan (diff vs state) then exit. "
                         "Ideal for Task Scheduler. Implies --all.")
    ap.add_argument("--interval", type=int, default=600,
                    help="Seconds between scans in --watch mode (default 600).")
    ap.add_argument("--state", default=STATE_FILE,
                    help="JSON file tracking already-processed symbols per exchange.")
    ap.add_argument("--init-state", action="store_true",
                    help="Seed the state file with the CURRENT universe (no API writes) "
                         "so only future listings are treated as new, then exit.")
    args = ap.parse_args()

    log(f"set_leverage_x10 v{__version__}")
    targets = [e.strip().lower() for e in args.exchanges.split(",") if e.strip()]
    # new-listing detection works against the full exchange universe
    if args.watch or args.init_state or args.once:
        args.all = True
    if args.all:
        coins = None
        log("Scope: ALL USDT-perp symbols on each exchange")
    else:
        coins = read_carry_coins(args.csv)
        log(f"Carry coins from CSV: {len(coins)} -> {', '.join(coins)}")
    log(f"Target leverage: x{args.leverage} (cross)   Mode: "
        f"{'APPLY' if args.apply else 'DRY-RUN'}\n")

    creds = {}
    for ex in targets:
        pf = f"{args.engine_dir}\\{PARAM_FILES[ex]}"
        try:
            c = parse_params(pf)
            creds[ex] = c
            log(f"[{ex}] keys: pub={mask(c['public'])} secret={mask(c['secret'])}"
                + (f" pass={mask(c['passphrase'])}" if c["passphrase"] else ""))
        except FileNotFoundError:
            log(f"[{ex}] SKIP: params file not found: {pf}")

    log("")

    if args.init_state:
        init_state(args, creds, coins)
        return 0

    if args.once:
        return scan_once(args, creds, coins)

    if args.watch:
        return watch_loop(args, creds, coins)

    # ---- single run (existing behaviour) ----
    maxlev = fetch_maxlev(creds)
    log("")
    summary = {}
    for ex in creds:
        symbols = exchange_symbols(ex, coins, maxlev.get(ex, {}))
        log(f"[{ex}] symbols to process: {len(symbols)}")
        ok, clamped, skipped, errors, aborted, _done = apply_to_symbols(
            ex, creds, maxlev, symbols, args.leverage, args.apply, verbose=True)
        summary[ex] = (ok, clamped, skipped, errors, aborted)

    log("\n==== SUMMARY ====")
    for ex, (ok, clamped, skipped, errors, aborted) in summary.items():
        ab = "  [ABORTED]" if aborted else ""
        log(f"[{ex}] ok={ok} clamped={clamped} skipped(not listed)={skipped} errors={errors}{ab}")
    if not args.apply:
        log("\nDRY-RUN only. Re-run with --apply to send changes.")
    return 0


def _is_ok(exchange, result):
    """True if an exchange response means success or a benign 'not modified'."""
    path, status, body = result
    if status == 200:
        if exchange == "bybit":
            try:
                d = json.loads(body)
                # 0 ok; 110043 leverage not modified; 34036 margin mode not modified
                return d.get("retCode") in (0, 110043, 34036)
            except Exception:  # noqa
                return False
        if exchange == "okx":
            try:
                d = json.loads(body)
                return d.get("code") == "0" or d.get("code") == "59000"
            except Exception:  # noqa
                return False
        if exchange == "bitget":
            try:
                d = json.loads(body)
                # 00000 ok; 45117 margin mode not modified; 45000 no change
                return str(d.get("code")) in ("00000", "0", "45117", "45000", "45110")
            except Exception:  # noqa
                return False
        return True
    # Binance benign cases:
    #  -4046 no need to change margin type; -4048 cannot change with open position
    #  (leverage still applied by the separate /leverage call);
    #  -1121 invalid symbol / -4141 symbol closed (delisted, nothing to do).
    if exchange == "binance" and status in (400,):
        for code in ("-4046", "-4048", "-1121", "-4141"):
            if code in body:
                return True
    return False


if __name__ == "__main__":
    sys.exit(main())
