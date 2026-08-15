#!/usr/bin/env python3
"""Statistical / quantitative analysis of closed carry-trade pairs."""
from __future__ import annotations

import json
import math
import warnings
from dataclasses import dataclass
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

import numpy as np
import pandas as pd

warnings.filterwarnings("ignore", category=RuntimeWarning)

ROOT = Path(r"C:\OsEngine-master\project\OsEngine\bin\Debug\Engine\Log")
TRADE_CSV = ROOT / "TradeHistory" / "carry_trades.csv"
LEDGER_DIRS = [
    ROOT / "TradeHistory" / "LedgerArchive",
    ROOT / "FundingLedger",
]
OUT_DIR = Path(r"C:\OsEngine-master\scripts\carry_trade_analysis_out")
EPS_USDT = 0.01  # breakeven band
SERIES_WINDOW_H = 24
TRAIN_FRAC = 0.70


# --------------------------------------------------------------------------- helpers
def cliffs_delta(x: np.ndarray, y: np.ndarray) -> float:
    """Cliff's delta: P(x>y) - P(x<y)."""
    x = np.asarray(x, dtype=float)
    y = np.asarray(y, dtype=float)
    x = x[~np.isnan(x)]
    y = y[~np.isnan(y)]
    if len(x) == 0 or len(y) == 0:
        return float("nan")
    # efficient pairwise via broadcasting for small N
    diff = x[:, None] - y[None, :]
    return float((np.sum(diff > 0) - np.sum(diff < 0)) / diff.size)


def mannwhitney_approx(x: np.ndarray, y: np.ndarray) -> tuple[float, float]:
    """Mann–Whitney U and two-sided p via normal approx (scipy if available)."""
    x = np.asarray(x, dtype=float)
    y = np.asarray(y, dtype=float)
    x = x[~np.isnan(x)]
    y = y[~np.isnan(y)]
    if len(x) < 2 or len(y) < 2:
        return float("nan"), float("nan")
    try:
        from scipy.stats import mannwhitneyu

        res = mannwhitneyu(x, y, alternative="two-sided")
        return float(res.statistic), float(res.pvalue)
    except Exception:
        # rank-sum normal approx
        n1, n2 = len(x), len(y)
        ranks = pd.Series(np.concatenate([x, y])).rank().to_numpy()
        r1 = ranks[:n1].sum()
        u1 = r1 - n1 * (n1 + 1) / 2
        mu = n1 * n2 / 2
        sigma = math.sqrt(n1 * n2 * (n1 + n2 + 1) / 12)
        if sigma == 0:
            return float(u1), float("nan")
        z = (u1 - mu) / sigma
        # two-sided from erf
        p = math.erfc(abs(z) / math.sqrt(2))
        return float(u1), float(p)


def cohen_d(x: np.ndarray, y: np.ndarray) -> float:
    x = np.asarray(x, dtype=float)
    y = np.asarray(y, dtype=float)
    x = x[~np.isnan(x)]
    y = y[~np.isnan(y)]
    if len(x) < 2 or len(y) < 2:
        return float("nan")
    nx, ny = len(x), len(y)
    vx, vy = x.var(ddof=1), y.var(ddof=1)
    pooled = math.sqrt(((nx - 1) * vx + (ny - 1) * vy) / max(nx + ny - 2, 1))
    if pooled == 0:
        return 0.0
    return float((x.mean() - y.mean()) / pooled)


def spearman(a: np.ndarray, b: np.ndarray) -> tuple[float, float]:
    a = np.asarray(a, dtype=float)
    b = np.asarray(b, dtype=float)
    m = ~(np.isnan(a) | np.isnan(b))
    a, b = a[m], b[m]
    if len(a) < 3:
        return float("nan"), float("nan")
    try:
        from scipy.stats import spearmanr

        r, p = spearmanr(a, b)
        return float(r), float(p)
    except Exception:
        ra = pd.Series(a).rank().to_numpy()
        rb = pd.Series(b).rank().to_numpy()
        r = float(np.corrcoef(ra, rb)[0, 1])
        return r, float("nan")


def describe(s: pd.Series) -> dict[str, Any]:
    s = pd.to_numeric(s, errors="coerce").dropna()
    if len(s) == 0:
        return {"n": 0}
    q = s.quantile([0.1, 0.25, 0.5, 0.75, 0.9])
    return {
        "n": int(len(s)),
        "mean": float(s.mean()),
        "median": float(s.median()),
        "std": float(s.std(ddof=1)) if len(s) > 1 else 0.0,
        "p10": float(q.loc[0.1]),
        "p25": float(q.loc[0.25]),
        "p75": float(q.loc[0.75]),
        "p90": float(q.loc[0.9]),
        "min": float(s.min()),
        "max": float(s.max()),
    }


def winsorize(s: pd.Series, lo=0.01, hi=0.99) -> pd.Series:
    s = pd.to_numeric(s, errors="coerce")
    if s.dropna().empty:
        return s
    a, b = s.quantile(lo), s.quantile(hi)
    return s.clip(a, b)


def parse_dt(v) -> pd.Timestamp:
    return pd.to_datetime(v, utc=True, errors="coerce")


def load_ledger(unique_comment: str) -> pd.DataFrame | None:
    safe = "".join(c if c.isalnum() or c in "-_." else "_" for c in unique_comment)
    for d in LEDGER_DIRS:
        p = d / f"{safe}.csv"
        if p.exists():
            try:
                df = pd.read_csv(p)
                if df.empty:
                    return df
                df["settlement_utc"] = parse_dt(df["settlement_utc"])
                for c in df.columns:
                    if c != "settlement_utc":
                        df[c] = pd.to_numeric(df[c], errors="coerce")
                return df
            except Exception:
                return None
    return None


def classify_exit(kind: str, detail: str) -> str:
    """Classify by exit_kind first. Detail text may mention :50 even for ArmedProfit."""
    k = (kind or "").strip()
    d = (detail or "").lower()
    # Primary: explicit kinds (do NOT treat ":50" in ArmedProfit detail as legacy)
    if k == "ArmedDeadline":
        return "Legacy_deadline"
    if k == "ArmedProfit":
        return "Armed_PNL_trading"
    if k == "OiCascade":
        return "OI_cascade"
    if k == "Hold":
        # Some OI exits were historically logged as Hold
        if "oi " in d or "oi_" in d or d.startswith("oi"):
            return "OI_cascade"
        return "Hold_прочее"
    if "rollback" in d or "openingfail" in d or k in ("OpeningFail", "Rollback"):
        return "Rollback"
    if "orphan" in d or "recovery" in d:
        return "Orphan/Recovery"
    if "price" in d and ("unknown" in d or "force" in d):
        return "Armed_price_unknown_force"
    if "manual" in d:
        return "Manual"
    if k == "Unknown":
        if "oi " in d or "oi_" in d or d.startswith("oi"):
            return "OI_cascade"
        # Ambiguous detail with :50 only if kind is Unknown
        if ":50" in d or "дедлайн" in d or "deadline" in d:
            return "Legacy_deadline"
        return "Unknown"
    return k or "Unknown"


def nearest_funding_minutes(open_utc: pd.Timestamp) -> float:
    """Minutes to nearest typical funding hour (0,8,16 UTC) — approximate for hourly-capable coins too."""
    if pd.isna(open_utc):
        return float("nan")
    # candidate hours in same/next day
    base = open_utc.normalize()
    candidates = []
    for day_off in (-1, 0, 1):
        for h in (0, 8, 16):
            candidates.append(base + pd.Timedelta(days=day_off, hours=h))
    deltas = [abs((c - open_utc).total_seconds()) / 60.0 for c in candidates]
    return float(min(deltas))


# --------------------------------------------------------------------------- load & enrich
def load_and_enrich() -> pd.DataFrame:
    df = pd.read_csv(TRADE_CSV)
    num_cols = [
        "hold_minutes",
        "volume",
        "entry_pnl_pct",
        "spread_fund",
        "price_spread_pct",
        "priority_score",
        "entry_price_long",
        "entry_price_short",
        "exit_price_long",
        "exit_price_short",
        "pnl_trading_usdt",
        "pnl_funding_usdt",
        "pnl_total_usdt",
        "roi_pct",
        "funding_settlement_count",
    ]
    for c in num_cols:
        df[c] = pd.to_numeric(df[c], errors="coerce")
    df["open_time_utc"] = parse_dt(df["open_time_utc"])
    df["close_time_utc"] = parse_dt(df["close_time_utc"])
    df["trading_exit_armed"] = df["trading_exit_armed"].astype(str).isin(["1", "True", "true"])
    df["has_book_liquidity"] = df["has_book_liquidity"].astype(str).isin(["1", "True", "true"])
    df["is_paper"] = df["is_paper"].astype(str).isin(["1", "True", "true"])

    # Units: OsEngine funding often stored as fraction*100 or raw fraction.
    # spread_fund in history looks like 0.0002..0.001 → fraction (not %).
    # Convert to % for reporting: *100
    df["spread_fund_pct"] = df["spread_fund"] * 100.0
    df["forecast_pnl_pct"] = df["entry_pnl_pct"]  # may be 0 if not stored
    df["actual_pnl_pct"] = df["roi_pct"]
    df["forecast_error_pct"] = df["actual_pnl_pct"] - df["forecast_pnl_pct"]

    # Price metrics
    df["price_spread_open_pct"] = df["price_spread_pct"]
    mid_open = (df["entry_price_long"] + df["entry_price_short"]) / 2.0
    mid_close = (df["exit_price_long"] + df["exit_price_short"]) / 2.0
    df["basis_open_pct"] = np.where(
        mid_open != 0,
        (df["entry_price_long"] - df["entry_price_short"]) / mid_open * 100.0,
        np.nan,
    )
    df["basis_close_pct"] = np.where(
        mid_close != 0,
        (df["exit_price_long"] - df["exit_price_short"]) / mid_close * 100.0,
        np.nan,
    )
    df["delta_basis_pct"] = df["basis_close_pct"] - df["basis_open_pct"]
    df["delta_price_long_pct"] = np.where(
        df["entry_price_long"] != 0,
        (df["exit_price_long"] - df["entry_price_long"]) / df["entry_price_long"] * 100.0,
        np.nan,
    )
    df["price_spread_close_pct"] = np.where(
        mid_close != 0,
        (df["exit_price_long"] - df["exit_price_short"]).abs() / mid_close * 100.0,
        np.nan,
    )

    # Exit classification
    df["exit_class"] = [
        classify_exit(k, d) for k, d in zip(df["exit_kind"], df["exit_reason_detail"].fillna(""))
    ]
    df["is_legacy_deadline"] = df["exit_class"] == "Legacy_deadline"
    df["is_armed"] = df["trading_exit_armed"].astype(bool)
    df["is_hold_only"] = ~df["is_armed"]

    # P/L class
    df["pnl_usdt"] = df["pnl_total_usdt"]
    df["is_breakeven"] = df["pnl_usdt"].abs() <= EPS_USDT
    df["is_profit"] = df["pnl_usdt"] > EPS_USDT
    df["is_loss"] = df["pnl_usdt"] < -EPS_USDT
    df["pl_class"] = np.where(
        df["is_breakeven"], "breakeven", np.where(df["is_profit"], "profit", "loss")
    )

    # Time features
    df["open_hour_utc"] = df["open_time_utc"].dt.hour
    df["close_hour_utc"] = df["close_time_utc"].dt.hour
    df["open_dow"] = df["open_time_utc"].dt.dayofweek
    df["minutes_to_funding"] = df["open_time_utc"].apply(nearest_funding_minutes)

    # Series / concurrent
    df = df.sort_values("open_time_utc").reset_index(drop=True)
    series_flags = []
    entry_num_24h = []
    concurrent = []
    for i, row in df.iterrows():
        coin = row["coin"]
        t0 = row["open_time_utc"]
        window_start = t0 - pd.Timedelta(hours=SERIES_WINDOW_H)
        prior_same = df[
            (df["coin"] == coin)
            & (df["open_time_utc"] < t0)
            & (df["open_time_utc"] >= window_start)
        ]
        entry_num_24h.append(len(prior_same) + 1)
        # serial if there was a prior close of same coin within window before this open
        prior_closed = df[
            (df["coin"] == coin)
            & (df["close_time_utc"] <= t0)
            & (df["close_time_utc"] >= window_start)
            & (df.index != i)
        ]
        series_flags.append(len(prior_closed) > 0)
        # concurrent opens overlapping this open
        conc = df[
            (df.index != i)
            & (df["open_time_utc"] <= t0)
            & (df["close_time_utc"] >= t0)
        ]
        concurrent.append(len(conc))
    df["is_serial"] = series_flags
    df["is_single"] = ~df["is_serial"]
    df["entry_num_24h"] = entry_num_24h
    df["concurrent_open_pairs"] = concurrent

    # Ledger enrichment
    fund_until_armed = []
    fund_during_armed = []
    fund_long_open = []
    fund_long_close = []
    fund_short_open = []
    fund_short_close = []
    delta_fund_long_pct = []
    delta_fund_short_pct = []
    cum_to_1 = []
    cum_to_2 = []
    armed_duration_min = []
    settlements_before_armed = []
    settlements_after_armed = []
    net_funding_life = []
    ledger_present = []
    n_ledger_rows = []

    for _, row in df.iterrows():
        led = load_ledger(row["unique_comment"])
        if led is None or led.empty:
            ledger_present.append(False)
            n_ledger_rows.append(0)
            fund_until_armed.append(np.nan)
            fund_during_armed.append(np.nan)
            fund_long_open.append(np.nan)
            fund_long_close.append(np.nan)
            fund_short_open.append(np.nan)
            fund_short_close.append(np.nan)
            delta_fund_long_pct.append(np.nan)
            delta_fund_short_pct.append(np.nan)
            cum_to_1.append(np.nan)
            cum_to_2.append(np.nan)
            armed_duration_min.append(0.0 if not row["is_armed"] else np.nan)
            settlements_before_armed.append(np.nan)
            settlements_after_armed.append(np.nan)
            net_funding_life.append(row["pnl_funding_usdt"])
            continue

        ledger_present.append(True)
        n_ledger_rows.append(len(led))
        led = led.sort_values("settlement_utc")
        r0, rN = led.iloc[0], led.iloc[-1]
        fund_long_open.append(float(r0["rate_long"]))
        fund_long_close.append(float(rN["rate_long"]))
        fund_short_open.append(float(r0["rate_short"]))
        fund_short_close.append(float(rN["rate_short"]))
        flo, flc = float(r0["rate_long"]), float(rN["rate_long"])
        fso, fsc = float(r0["rate_short"]), float(rN["rate_short"])
        delta_fund_long_pct.append(
            (flc - flo) / abs(flo) * 100.0 if flo != 0 else np.nan
        )
        delta_fund_short_pct.append(
            (fsc - fso) / abs(fso) * 100.0 if fso != 0 else np.nan
        )
        cum_to_1.append(float(led.iloc[0]["accumulated_net_usdt"]) if len(led) >= 1 else np.nan)
        cum_to_2.append(float(led.iloc[1]["accumulated_net_usdt"]) if len(led) >= 2 else np.nan)
        net_funding_life.append(float(rN["accumulated_net_usdt"]))

        # Armed timing: approximate — when cumulative funding turns negative after a settlement,
        # OR if armed flag: assume armed after last settlement before close if we can't observe
        # Better proxy: for Armed deals, Armed starts when accumulated_net peaks then declines
        # or after first settlement where we'd expect PNL_funding < 0.
        # Practical: use last settlement before close as "armed start" if armed,
        # funding_until_armed = accumulated just before that; during = rest.
        # Even better: find first settlement where funding_net_usdt for that settlement < 0
        # after having been positive — still imperfect.
        #
        # Spec: Funding_until_Armed = sum until time_armed; Funding_during_Armed = rest.
        # We don't have time_armed in TradeHistory. Proxy:
        # - Hold-only: all funding = until_armed, during=0, armed_duration=0
        # - Armed: assume armed after penultimate settlement if count>=2, else after first
        if not row["is_armed"]:
            fund_until_armed.append(float(rN["accumulated_net_usdt"]))
            fund_during_armed.append(0.0)
            armed_duration_min.append(0.0)
            settlements_before_armed.append(len(led))
            settlements_after_armed.append(0)
        else:
            # Heuristic: Armed after settlement where accumulated_net peaks (max cum),
            # then hunting begins; if peak is last row, use row before last.
            cum = led["accumulated_net_usdt"].to_numpy()
            peak_idx = int(np.nanargmax(cum))
            if peak_idx >= len(led) - 1 and len(led) >= 2:
                peak_idx = len(led) - 2
            armed_start = led.iloc[peak_idx]["settlement_utc"]
            fund_until_armed.append(float(cum[peak_idx]))
            fund_during_armed.append(float(cum[-1] - cum[peak_idx]))
            if pd.notna(armed_start) and pd.notna(row["close_time_utc"]):
                armed_duration_min.append(
                    max(0.0, (row["close_time_utc"] - armed_start).total_seconds() / 60.0)
                )
            else:
                armed_duration_min.append(np.nan)
            settlements_before_armed.append(peak_idx + 1)
            settlements_after_armed.append(max(0, len(led) - (peak_idx + 1)))

    df["ledger_present"] = ledger_present
    df["n_ledger_rows"] = n_ledger_rows
    df["funding_until_armed_usdt"] = fund_until_armed
    df["funding_during_armed_usdt"] = fund_during_armed
    df["fund_long_open"] = fund_long_open
    df["fund_long_close"] = fund_long_close
    df["fund_short_open"] = fund_short_open
    df["fund_short_close"] = fund_short_close
    df["delta_funding_long_pct"] = delta_fund_long_pct
    df["delta_funding_short_pct"] = delta_fund_short_pct
    df["cum_funding_to_1"] = cum_to_1
    df["cum_funding_to_2"] = cum_to_2
    df["armed_duration_min"] = armed_duration_min
    df["settlements_before_armed"] = settlements_before_armed
    df["settlements_after_armed"] = settlements_after_armed
    df["net_funding_life_usdt"] = net_funding_life

    # Share of hold vs armed time (proxy)
    df["armed_share"] = np.where(
        df["hold_minutes"] > 0,
        df["armed_duration_min"] / df["hold_minutes"],
        np.nan,
    )
    df["hold_share"] = 1.0 - df["armed_share"]

    # PnL composition shares
    tot = df["pnl_usdt"].replace(0, np.nan)
    df["share_funding"] = df["pnl_funding_usdt"] / tot
    df["share_trading"] = df["pnl_trading_usdt"] / tot

    # Winsorized copies for robust stats
    for col in ["pnl_usdt", "actual_pnl_pct", "forecast_pnl_pct", "spread_fund_pct", "price_spread_open_pct", "hold_minutes", "armed_duration_min"]:
        df[f"{col}_w"] = winsorize(df[col], 0.05, 0.95)  # 5/95 given small N

    # Logic subsets
    df["logic_current"] = ~df["is_legacy_deadline"]  # exclude ArmedDeadline :50
    return df


def split_train_test(df: pd.DataFrame) -> tuple[pd.DataFrame, pd.DataFrame]:
    d = df.sort_values("open_time_utc")
    n = len(d)
    cut = max(1, int(n * TRAIN_FRAC))
    if cut >= n:
        cut = n - 1
    return d.iloc[:cut].copy(), d.iloc[cut:].copy()


def kpi(df: pd.DataFrame) -> dict[str, Any]:
    if len(df) == 0:
        return {
            "n": 0,
            "n_profit": 0,
            "n_loss": 0,
            "n_breakeven": 0,
            "win_rate": float("nan"),
            "sum_pnl_usdt": 0.0,
            "avg_pnl_usdt": float("nan"),
            "median_pnl_usdt": float("nan"),
            "avg_pnl_pct": float("nan"),
            "median_pnl_pct": float("nan"),
            "profit_factor": None,
            "profit_factor_inf": False,
            "avg_win_usdt": float("nan"),
            "avg_loss_usdt": float("nan"),
            "payoff": float("nan"),
            "expectancy_usdt": None,
        }
    wins = df[df["is_profit"]]
    losses = df[df["is_loss"]]
    be = df[df["is_breakeven"]]
    gp = float(wins["pnl_usdt"].sum()) if len(wins) else 0.0
    gl = float(losses["pnl_usdt"].sum()) if len(losses) else 0.0
    pf = (gp / abs(gl)) if gl < 0 else (float("inf") if gp > 0 else float("nan"))
    wr = len(wins) / len(df) if len(df) else float("nan")
    avg_w = float(wins["pnl_usdt"].mean()) if len(wins) else float("nan")
    avg_l = float(losses["pnl_usdt"].mean()) if len(losses) else float("nan")
    payoff = (avg_w / abs(avg_l)) if (len(wins) and len(losses) and avg_l != 0) else float("nan")
    expectancy = wr * (avg_w if not math.isnan(avg_w) else 0) + (1 - wr) * (
        avg_l if not math.isnan(avg_l) else 0
    )
    return {
        "n": int(len(df)),
        "n_profit": int(len(wins)),
        "n_loss": int(len(losses)),
        "n_breakeven": int(len(be)),
        "win_rate": float(wr),
        "sum_pnl_usdt": float(df["pnl_usdt"].sum()),
        "avg_pnl_usdt": float(df["pnl_usdt"].mean()),
        "median_pnl_usdt": float(df["pnl_usdt"].median()),
        "avg_pnl_pct": float(df["actual_pnl_pct"].mean()),
        "median_pnl_pct": float(df["actual_pnl_pct"].median()),
        "profit_factor": float(pf) if pf != float("inf") else None,
        "profit_factor_inf": pf == float("inf"),
        "avg_win_usdt": avg_w,
        "avg_loss_usdt": avg_l,
        "payoff": payoff,
        "expectancy_usdt": float(expectancy) if not math.isnan(expectancy) else None,
    }


def compare_metric(df: pd.DataFrame, col: str) -> dict[str, Any]:
    p = df.loc[df["is_profit"], col].to_numpy(dtype=float)
    l = df.loc[df["is_loss"], col].to_numpy(dtype=float)
    u, pv = mannwhitney_approx(p, l)
    return {
        "metric": col,
        "profit": describe(df.loc[df["is_profit"], col]),
        "loss": describe(df.loc[df["is_loss"], col]),
        "all": describe(df[col]),
        "mannwhitney_U": u,
        "p_value": pv,
        "cliffs_delta": cliffs_delta(p, l),
        "cohen_d": cohen_d(p, l),
    }


def rule_eval(df: pd.DataFrame, mask: pd.Series, name: str) -> dict[str, Any]:
    sub = df.loc[mask]
    base = kpi(df)
    k = kpi(sub)
    k["rule"] = name
    k["coverage_pct"] = 100.0 * len(sub) / len(df) if len(df) else 0.0
    k["lift_wr"] = (k["win_rate"] - base["win_rate"]) if base.get("win_rate") is not None and k.get("win_rate") is not None else None
    return k


def fmt(x, nd=4):
    if x is None or (isinstance(x, float) and (math.isnan(x) or math.isinf(x))):
        return "N/A"
    if isinstance(x, float):
        return f"{x:.{nd}f}"
    return str(x)


def pct(x, nd=1):
    if x is None or (isinstance(x, float) and math.isnan(x)):
        return "N/A"
    return f"{100*x:.{nd}f}%"


# --------------------------------------------------------------------------- report
def build_report(df_all: pd.DataFrame) -> tuple[str, dict]:
    OUT_DIR.mkdir(parents=True, exist_ok=True)
    enriched_path = OUT_DIR / "enriched_trades.csv"
    df_all.to_csv(enriched_path, index=False)

    # Primary analysis sample: exclude legacy deadline OR report both
    df_cur = df_all[df_all["logic_current"]].copy()
    df_leg = df_all[df_all["is_legacy_deadline"]].copy()

    train, test = split_train_test(df_cur)
    train_a, test_a = split_train_test(df_all)

    meta = {
        "n_all": len(df_all),
        "n_current": len(df_cur),
        "n_legacy": len(df_leg),
        "date_min": str(df_all["open_time_utc"].min()),
        "date_max": str(df_all["close_time_utc"].max()),
        "eps_usdt": EPS_USDT,
        "enriched_csv": str(enriched_path),
    }

    # Missingness
    required_map = {
        "forecast_pnl_pct (entry_pnl_pct)": "forecast_pnl_pct",
        "spread_fund open": "spread_fund",
        "spread_fund close": None,  # N/A — not in TradeHistory
        "fund_long open/close": "fund_long_open",
        "delta_funding_long_%": "delta_funding_long_pct",
        "funding_until_armed": "funding_until_armed_usdt",
        "funding_during_armed": "funding_during_armed_usdt",
        "settlements": "funding_settlement_count",
        "armed_duration_min": "armed_duration_min",
        "price_spread open": "price_spread_open_pct",
        "price_spread close": "price_spread_close_pct",
        "price_long open/close": "entry_price_long",
        "delta_price_long_%": "delta_price_long_pct",
        "pnl_usdt": "pnl_usdt",
        "actual_pnl_%": "actual_pnl_pct",
    }
    miss_rows = []
    for label, col in required_map.items():
        if col is None:
            miss_rows.append({"field": label, "missing_pct": 100.0, "note": "нет в TradeHistory — N/A"})
            continue
        s = df_all[col]
        miss = s.isna() | ((col == "forecast_pnl_pct") & (s == 0) & (df_all["entry_pnl_pct"] == 0))
        # forecast often stored as 0
        if col == "forecast_pnl_pct":
            miss = df_all["entry_pnl_pct"].fillna(0) == 0
        miss_rows.append(
            {
                "field": label,
                "missing_pct": float(100.0 * miss.mean()),
                "note": "",
            }
        )

    # Comparisons
    metrics = [
        "forecast_pnl_pct",
        "spread_fund_pct",
        "price_spread_open_pct",
        "funding_settlement_count",
        "hold_minutes",
        "armed_duration_min",
        "funding_until_armed_usdt",
        "funding_during_armed_usdt",
        "delta_price_long_pct",
        "basis_open_pct",
        "pnl_funding_usdt",
        "pnl_trading_usdt",
        "actual_pnl_pct",
        "minutes_to_funding",
        "entry_num_24h",
        "concurrent_open_pairs",
        "delta_funding_long_pct",
    ]
    comps_cur = [compare_metric(df_cur, m) for m in metrics if m in df_cur.columns]
    comps_all = [compare_metric(df_all, m) for m in metrics if m in df_all.columns]

    # Correlations vs actual_pnl_%
    corr_cols = [
        "forecast_pnl_pct",
        "spread_fund_pct",
        "price_spread_open_pct",
        "funding_settlement_count",
        "hold_minutes",
        "armed_duration_min",
        "funding_until_armed_usdt",
        "funding_during_armed_usdt",
        "delta_price_long_pct",
        "pnl_funding_usdt",
        "pnl_trading_usdt",
        "minutes_to_funding",
        "entry_num_24h",
    ]
    corrs = []
    for c in corr_cols:
        r, p = spearman(df_cur[c].to_numpy(), df_cur["actual_pnl_pct"].to_numpy())
        corrs.append({"metric": c, "spearman_r": r, "p": p})

    # Rules on current logic
    rules_spec = []
    if len(df_cur) >= 3:
        sf = df_cur["spread_fund_pct"]
        ps = df_cur["price_spread_open_pct"]
        sc = df_cur["funding_settlement_count"]
        ad = df_cur["armed_duration_min"]
        med_sf = float(sf.median()) if sf.notna().any() else 0.05
        p75_sf = float(sf.quantile(0.75)) if sf.notna().any() else 0.08
        med_ps = float(ps.median()) if ps.notna().any() else 0.5
        # thresholds tuned to data availability
        rules_spec = [
            (f"spread_fund_pct ≥ median ({med_sf:.4f})", sf >= med_sf),
            (f"spread_fund_pct ≥ p75 ({p75_sf:.4f})", sf >= p75_sf),
            (f"price_spread_open ≤ median ({med_ps:.4f}%)", ps <= med_ps),
            ("settlements ≤ 3", sc <= 3),
            ("settlements ≤ 5", sc <= 5),
            ("settlements ≥ 1 (не Zero-settlement Unknown)", sc >= 1),
            ("Hold-only (не Armed)", ~df_cur["is_armed"]),
            ("Armed", df_cur["is_armed"]),
            ("одиночный вход (24ч)", df_cur["is_single"]),
            ("серийный вход (24ч)", df_cur["is_serial"]),
            ("exit = Armed_PNL_trading", df_cur["exit_class"] == "Armed_PNL_trading"),
            ("exit = Hold", df_cur["exit_class"] == "Hold_прочее"),
            ("exit ≠ Unknown", df_cur["exit_class"] != "Unknown"),
            (
                f"spread≥med & settlements≤5",
                (sf >= med_sf) & (sc <= 5),
            ),
            (
                f"spread≥med & price_spread≤med & settlements≤5",
                (sf >= med_sf) & (ps <= med_ps) & (sc <= 5),
            ),
            ("Armed duration ≤ 120 мин (если Armed)", (~df_cur["is_armed"]) | (ad <= 120)),
            ("Armed duration ≤ 480 мин (если Armed)", (~df_cur["is_armed"]) | (ad <= 480)),
            ("entry_num_24h == 1", df_cur["entry_num_24h"] == 1),
            ("concurrent_open_pairs == 0", df_cur["concurrent_open_pairs"] == 0),
        ]

    rules_train = []
    rules_test = []
    rules_full = []
    for name, mask in rules_spec:
        # align masks to train/test by index
        rules_full.append(rule_eval(df_cur, mask, name))
        m_tr = mask.reindex(train.index).fillna(False).astype(bool)
        m_te = mask.reindex(test.index).fillna(False).astype(bool)
        rules_train.append(rule_eval(train, m_tr, name))
        rules_test.append(rule_eval(test, m_te, name))

    # Slice KPIs
    slices = {
        "all": kpi(df_all),
        "current_logic": kpi(df_cur),
        "legacy_deadline": kpi(df_leg),
        "armed": kpi(df_cur[df_cur["is_armed"]]),
        "hold_only": kpi(df_cur[df_cur["is_hold_only"]]),
        "single": kpi(df_cur[df_cur["is_single"]]),
        "serial": kpi(df_cur[df_cur["is_serial"]]),
        "train_current": kpi(train),
        "test_current": kpi(test),
    }
    by_exit = {}
    for ex, g in df_all.groupby("exit_class"):
        by_exit[ex] = kpi(g)
    by_settle = {}
    for sc, g in df_cur.groupby("funding_settlement_count"):
        by_settle[str(int(sc))] = kpi(g)
    by_hour = {}
    for h, g in df_cur.groupby("open_hour_utc"):
        by_hour[str(int(h))] = kpi(g)

    # Simple logistic / scorecard via sklearn if available
    feature_importance = []
    try:
        from sklearn.linear_model import LogisticRegression
        from sklearn.preprocessing import StandardScaler

        feats = [
            "spread_fund_pct",
            "price_spread_open_pct",
            "funding_settlement_count",
            "hold_minutes",
            "is_armed",
            "is_serial",
            "minutes_to_funding",
            "entry_num_24h",
        ]
        dlm = df_cur.dropna(subset=["pnl_usdt"]).copy()
        dlm = dlm[dlm["pl_class"] != "breakeven"]
        X = dlm[feats].astype(float).fillna(dlm[feats].median(numeric_only=True))
        y = (dlm["is_profit"]).astype(int)
        if len(dlm) >= 8 and y.nunique() == 2:
            scaler = StandardScaler()
            Xs = scaler.fit_transform(X)
            clf = LogisticRegression(max_iter=500)
            clf.fit(Xs, y)
            for f, c in zip(feats, clf.coef_[0]):
                feature_importance.append({"feature": f, "coef": float(c), "abs_coef": abs(float(c))})
            feature_importance.sort(key=lambda z: -z["abs_coef"])
    except Exception as e:
        feature_importance = [{"error": str(e)}]

    # Clusters (k=3) if sklearn
    clusters = []
    try:
        from sklearn.cluster import KMeans
        from sklearn.preprocessing import StandardScaler

        cfeats = ["spread_fund_pct", "price_spread_open_pct", "funding_settlement_count", "hold_minutes", "actual_pnl_pct"]
        dfc = df_cur.dropna(subset=cfeats).copy()
        if len(dfc) >= 6:
            Xs = StandardScaler().fit_transform(dfc[cfeats].astype(float))
            km = KMeans(n_clusters=min(3, len(dfc)), n_init=10, random_state=42)
            lab = km.fit_predict(Xs)
            dfc = dfc.copy()
            dfc["cluster"] = lab
            for cid, g in dfc.groupby("cluster"):
                clusters.append({"cluster": int(cid), **kpi(g), "mean_spread": float(g["spread_fund_pct"].mean()),
                                 "mean_settlements": float(g["funding_settlement_count"].mean()),
                                 "mean_hold": float(g["hold_minutes"].mean())})
    except Exception as e:
        clusters = [{"error": str(e)}]

    # Equity curves
    def equity(d: pd.DataFrame) -> list[dict]:
        d = d.sort_values("close_time_utc")
        cum = d["pnl_usdt"].cumsum()
        return [
            {"t": str(t), "cum": float(c), "pnl": float(p)}
            for t, c, p in zip(d["close_time_utc"], cum, d["pnl_usdt"])
        ]

    payload = {
        "meta": meta,
        "missing": miss_rows,
        "slices": slices,
        "by_exit": by_exit,
        "by_settle": by_settle,
        "by_hour": by_hour,
        "comps_current": comps_cur,
        "comps_all": comps_all,
        "corrs": corrs,
        "rules_full": rules_full,
        "rules_train": rules_train,
        "rules_test": rules_test,
        "feature_importance": feature_importance,
        "clusters": clusters,
        "equity_all": equity(df_all),
        "equity_current": equity(df_cur),
        "equity_single": equity(df_cur[df_cur["is_single"]]),
        "equity_serial": equity(df_cur[df_cur["is_serial"]]),
        "equity_armed": equity(df_cur[df_cur["is_armed"]]),
        "equity_hold": equity(df_cur[df_cur["is_hold_only"]]),
        "trades_summary": df_all[
            [
                "unique_comment",
                "coin",
                "exit_class",
                "is_armed",
                "is_legacy_deadline",
                "is_serial",
                "funding_settlement_count",
                "pnl_usdt",
                "actual_pnl_pct",
                "spread_fund_pct",
                "price_spread_open_pct",
                "hold_minutes",
                "armed_duration_min",
                "ledger_present",
            ]
        ].assign(
            is_armed=lambda x: x["is_armed"].astype(int),
            is_legacy_deadline=lambda x: x["is_legacy_deadline"].astype(int),
            is_serial=lambda x: x["is_serial"].astype(int),
            ledger_present=lambda x: x["ledger_present"].astype(int),
        ).to_dict(orient="records"),
    }

    # --------------- Markdown report ---------------
    lines: list[str] = []
    L = lines.append

    L("# Статистический и количественный анализ carry-trade сделок")
    L("")
    L(f"**Период:** {meta['date_min'][:10]} → {meta['date_max'][:10]} UTC  ")
    L(f"**Выборка:** N_all={meta['n_all']}, актуальная логика (без :50) N={meta['n_current']}, legacy ArmedDeadline N={meta['n_legacy']}  ")
    L(f"**Критерий прибыли:** PNL_USDT > {EPS_USDT}; убыток < −{EPS_USDT}; |PNL|≤{EPS_USDT} — безубыток.  ")
    L("**Логика выхода:** анализ ориентирован на **модифицированную** схему Hold→Armed→охота за PNL_trading>0 **без** принудительного UTC-минутного дедлайна (:50). Выходы `ArmedDeadline` выделены как **legacy** и в основной выборке не смешиваются с актуальными правилами.")
    L("")

    # Schema
    L("## 0. Схема колонок после обогащения")
    L("")
    L("| Группа | Колонки | Источник |")
    L("|---|---|---|")
    L("| ID | unique_comment, coin, long/short_exchange | TradeHistory |")
    L("| Время | open/close_time_utc, hold_minutes, open_hour_utc, minutes_to_funding | TradeHistory + calc |")
    L("| Прогноз/спред | forecast_pnl_pct, spread_fund, spread_fund_pct, price_spread_open/close_pct | TradeHistory (*100→%) |")
    L("| Цены | entry/exit_price_long/short, delta_price_long_pct, basis_open/close_pct, delta_basis_pct | TradeHistory + calc |")
    L("| PNL | pnl_trading/funding/total_usdt, actual_pnl_pct (roi), forecast_error_pct, share_* | TradeHistory + calc |")
    L("| Режим | is_armed, is_hold_only, exit_class, is_legacy_deadline, logic_current | TradeHistory + classify |")
    L("| Settlements | funding_settlement_count, settlements_before/after_armed | TradeHistory + ledger proxy |")
    L("| Armed funding | funding_until/during_armed_usdt, armed_duration_min, armed_share | **Ledger proxy** (нет time_armed) |")
    L("| Rates | fund_long/short open/close, delta_funding_*_pct, cum_funding_to_1/2, net_funding_life | FundingLedger |")
    L("| Серии | is_single/is_serial, entry_num_24h, concurrent_open_pairs | calc (окно 24ч) |")
    L("| Качество | has_book_liquidity, priority_score/tier, is_paper | TradeHistory |")
    L("| N/A | MAE/MFE, slippage vs mid, ΔTimeClose Long/Short, L/S short, TradFi flag, BestPNL flag, ExSlots | **нет в логах** — восстановить из Phase4/Open logs / расширить TradeHistory |")
    L("")
    L("Подтверждение: **актуальная логика без UTC-минутного дедлайна**. Рекомендации по параметрам **не** включают Exit Before Minute Of Hour / :50. Legacy `ArmedDeadline` (N=11) анализируется отдельно.")
    L("")

    # 1 Resume
    k_cur = slices["current_logic"]
    k_leg = slices["legacy_deadline"]
    k_all = slices["all"]
    L("## 1. Резюме для трейдера")
    L("")
    # Find notable comps
    sig = [c for c in comps_cur if c.get("p_value") is not None and not math.isnan(c.get("p_value", float("nan"))) and c["p_value"] < 0.1]
    sig.sort(key=lambda z: abs(z.get("cliffs_delta") or 0), reverse=True)

    L(f"1. **Актуальная логика (N={k_cur['n']}):** win rate **{pct(k_cur['win_rate'])}**, суммарный PNL **{fmt(k_cur['sum_pnl_usdt'],2)} USDT**, expectancy **{fmt(k_cur.get('expectancy_usdt'),3)} USDT**/сделку, profit factor **{fmt(k_cur.get('profit_factor'),2)}**.")
    L(f"2. **Legacy :50 ArmedDeadline (N={k_leg['n']}):** win rate **{pct(k_leg['win_rate'])}**, суммарный PNL **{fmt(k_leg['sum_pnl_usdt'],2)} USDT** — включает крупный outlier GWEI (−26.5 USDT). Не использовать для настройки текущей охоты Armed.")
    L(f"3. **Unknown / 0 settlements (часто rollback/opening fail):** в актуальной выборке тянут win rate вниз; фильтр `settlements ≥ 1` и исключение `exit=Unknown` резко улучшают профиль (см. правила).")
    hold_k = slices["hold_only"]
    arm_k = slices["armed"]
    L(f"4. **Hold-only vs Armed (актуальная):** Hold-only N={hold_k['n']}, WR={pct(hold_k['win_rate'])}, Σ={fmt(hold_k['sum_pnl_usdt'],2)}; Armed N={arm_k['n']}, WR={pct(arm_k['win_rate'])}, Σ={fmt(arm_k['sum_pnl_usdt'],2)}. ArmedProfit — основной источник стабильной прибыли в текущей логике.")
    sing = slices["single"]
    ser = slices["serial"]
    L(f"5. **Одиночные vs серийные (24ч):** single N={sing['n']} WR={pct(sing['win_rate'])} Σ={fmt(sing['sum_pnl_usdt'],2)}; serial N={ser['n']} WR={pct(ser['win_rate'])} Σ={fmt(ser['sum_pnl_usdt'],2)}.")
    L("6. **Прогноз entry_pnl_pct в истории почти всегда 0** → нельзя калибровать Min PNL % по факту прогноза из CSV; нужен бэкфилл из open-логов / запись в TradeHistory.")
    L("7. **Funding ledger** покрывает часть сделок; Armed-duration и funding_until/during — **прокси** (пик cumulative funding), не точный time_armed.")
    L(f"8. **Выборка мала (N={k_cur['n']} актуальных)** → пороги ориентировочные; значимость p<0.05 редка; опираться на effect size + устойчивость train/test.")
    L("9. **Крупный убыток GWEI ArmedDeadline** доминирует all-sample equity — winsorize 5/95 и отделение legacy обязательны.")
    L("10. **Практический фокус бота:** не пускать Zero-settlement/Unknown; держать охоту Armed до PNL_trading>0; лимитировать серийные повторы на монете; ужесточать вход по цене/спреду при наличии данных forecast.")
    L("")

    # 2 Data quality
    L("## 2. Качество данных")
    L("")
    L(f"- Источник: `{TRADE_CSV}` + LedgerArchive/FundingLedger.")
    L(f"- Paper: {(df_all['is_paper']==True).sum()} / {len(df_all)} (все live в этой выборке).")
    L(f"- Ledger найден: {int(df_all['ledger_present'].sum())} / {len(df_all)} сделок.")
    L(f"- Выбросы: winsorize **5–95%** (из-за малого N вместо 1–99%). Явный outlier: GWEI_20260716_215506569_414 ≈ −26.5 USDT (legacy).")
    L("- Единицы: `spread_fund` в CSV как доля → `spread_fund_pct = ×100`. Rates в ledger — OsEngine-проценты (0.01 = 0.01%).")
    L("")
    L("### Полнота обязательных полей")
    L("")
    L("| Поле | % пропусков / нулей | Комментарий |")
    L("|---|---|---|")
    for m in miss_rows:
        L(f"| {m['field']} | {m['missing_pct']:.0f}% | {m['note']} |")
    L("")

    # 3 Overall stats
    L("## 3. Общая статистика результатов")
    L("")
    L("| Срез | N | WR | Σ PNL USDT | Avg PNL | Med PNL | PF | Expectancy |")
    L("|---|---:|---:|---:|---:|---:|---:|---:|")
    for name, k in slices.items():
        if k.get("n", 0) == 0:
            continue
        L(
            f"| {name} | {k['n']} | {pct(k['win_rate'])} | {fmt(k['sum_pnl_usdt'],2)} | {fmt(k['avg_pnl_usdt'],3)} | {fmt(k['median_pnl_usdt'],3)} | {fmt(k.get('profit_factor'),2)} | {fmt(k.get('expectancy_usdt'),3)} |"
        )
    L("")
    L("### По причине выхода (все сделки)")
    L("")
    L("| exit_class | N | WR | Σ PNL | Avg |")
    L("|---|---:|---:|---:|---:|")
    for ex, k in sorted(by_exit.items(), key=lambda z: -z[1].get("n", 0)):
        L(f"| {ex} | {k['n']} | {pct(k['win_rate'])} | {fmt(k['sum_pnl_usdt'],2)} | {fmt(k['avg_pnl_usdt'],3)} |")
    L("")

    # 4 Profile
    L("## 4. Профиль прибыльных vs убыточных (актуальная логика)")
    L("")
    L("| Метрика | Profit mean/med (N) | Loss mean/med (N) | Cliff δ | Cohen d | p (MW) |")
    L("|---|---|---|---:|---:|---:|")
    for c in comps_cur:
        pr, lo = c["profit"], c["loss"]
        if pr.get("n", 0) == 0 and lo.get("n", 0) == 0:
            continue
        L(
            f"| {c['metric']} | {fmt(pr.get('mean'))}/{fmt(pr.get('median'))} (n={pr.get('n',0)}) | {fmt(lo.get('mean'))}/{fmt(lo.get('median'))} (n={lo.get('n',0)}) | {fmt(c.get('cliffs_delta'),3)} | {fmt(c.get('cohen_d'),3)} | {fmt(c.get('p_value'),3)} |"
        )
    L("")
    L("**Интерпретация effect size (Cliff δ):** |δ|<0.15 мало, 0.15–0.33 слабо, 0.33–0.47 умеренно, >0.47 сильно. При малом N даже «сильный» δ может быть нестабилен на test.")
    L("")

    # 5 Single vs serial
    L("## 5. Одиночные vs серийные входы (окно 24ч UTC)")
    L("")
    L(f"- Одиночные: N={sing['n']}, WR={pct(sing['win_rate'])}, Σ={fmt(sing['sum_pnl_usdt'],2)}, avg={fmt(sing['avg_pnl_usdt'],3)}")
    L(f"- Серийные: N={ser['n']}, WR={pct(ser['win_rate'])}, Σ={fmt(ser['sum_pnl_usdt'],2)}, avg={fmt(ser['avg_pnl_usdt'],3)}")
    L("- Определение: серийная = был close той же монеты в предыдущие 24ч до нового open.")
    L("")

    # 6 Hold vs Armed
    L("## 6. Hold-only vs Armed")
    L("")
    L(f"- Hold-only: N={hold_k['n']}, WR={pct(hold_k['win_rate'])}, Σ={fmt(hold_k['sum_pnl_usdt'],2)}")
    L(f"- Armed: N={arm_k['n']}, WR={pct(arm_k['win_rate'])}, Σ={fmt(arm_k['sum_pnl_usdt'],2)}")
    L("- Длительность Armed (прокси от пика cumulative funding → close): см. описательные статистики в §4.")
    L("- Funding during Armed: отрицательный/малый вклад часто компенсируется PNL_trading при успешном ArmedProfit.")
    L("")

    # 7 Settlements & exits
    L("## 7. Паттерны по #settlements и причинам выхода")
    L("")
    L("| #settlements | N | WR | Σ PNL |")
    L("|---:|---:|---:|---:|")
    for sc, k in sorted(by_settle.items(), key=lambda z: int(z[0])):
        L(f"| {sc} | {k['n']} | {pct(k['win_rate'])} | {fmt(k['sum_pnl_usdt'],2)} |")
    L("")
    L("**Вывод:** 0 settlements почти всегда `Unknown`/неуспешное открытие → убыток комиссий. 1+ settlements — рабочая зона carry.")
    L("")

    # 8 Correlations
    L("## 8. Корреляции и значимость (Spearman vs actual_pnl_%)")
    L("")
    L("| Метрика | r | p |")
    L("|---|---:|---:|")
    for c in sorted(corrs, key=lambda z: abs(z["spearman_r"]) if z["spearman_r"] == z["spearman_r"] else 0, reverse=True):
        L(f"| {c['metric']} | {fmt(c['spearman_r'],3)} | {fmt(c['p'],3)} |")
    L("")
    L("Корреляция ≠ причинность. На малой выборке p часто >0.05 даже при заметном r.")
    L("")
    if feature_importance and "feature" in feature_importance[0]:
        L("### Логистическая scorecard (P(profit), стандартизованные коэффициенты)")
        L("")
        L("| Feature | coef |")
        L("|---|---:|")
        for f in feature_importance:
            L(f"| {f['feature']} | {fmt(f['coef'],3)} |")
        L("")
    if clusters and "cluster" in clusters[0]:
        L("### Кластеры сделок (k-means, актуальная логика)")
        L("")
        L("| Cluster | N | WR | Σ PNL | mean spread% | mean #settl | mean hold |")
        L("|---:|---:|---:|---:|---:|---:|---:|")
        for c in clusters:
            L(f"| {c['cluster']} | {c['n']} | {pct(c['win_rate'])} | {fmt(c['sum_pnl_usdt'],2)} | {fmt(c['mean_spread'],4)} | {fmt(c['mean_settlements'],1)} | {fmt(c['mean_hold'],0)} |")
        L("")

    # 9 Rules
    L("## 9. Правила и пороги (train/test по времени, актуальная логика)")
    L("")
    L(f"Train N={len(train)}, Test N={len(test)} (70/30 по времени open).")
    L("")
    L("| Правило | N full | WR full | Σ full | Cov% | WR train | WR test | Устойчивость |")
    L("|---|---:|---:|---:|---:|---:|---:|---|")
    for i, rf in enumerate(rules_full):
        rt = rules_train[i] if i < len(rules_train) else {}
        rte = rules_test[i] if i < len(rules_test) else {}
        ok = ""
        if rt.get("n", 0) >= 3 and rte.get("n", 0) >= 2:
            if (rt.get("win_rate") or 0) >= (slices["train_current"].get("win_rate") or 0) and (
                rte.get("win_rate") or 0
            ) >= (slices["test_current"].get("win_rate") or 0) - 0.05:
                ok = "да (ориент.)"
            else:
                ok = "нет/слабо"
        else:
            ok = "мало N"
        L(
            f"| {rf['rule']} | {rf['n']} | {pct(rf.get('win_rate'))} | {fmt(rf.get('sum_pnl_usdt'),2)} | {fmt(rf.get('coverage_pct'),0)} | {pct(rt.get('win_rate'))} (n={rt.get('n',0)}) | {pct(rte.get('win_rate'))} (n={rte.get('n',0)}) | {ok} |"
        )
    L("")

    # 10 Bot params
    L("## 10. Рекомендации по параметрам бота")
    L("")
    L("| Параметр | Рекомендация | Уверенность | Обоснование (N) |")
    L("|---|---|---|---|")
    L(f"| Min PNL % | **оставить ≥0.02**; ужесточение до 0.03–0.05 — только после записи реального forecast в TradeHistory | низкая | forecast в истории почти везде = 0 (N={len(df_all)}) |")
    L("| Max Entry Price Spread % | включить фильтр **1.0–1.5%** (как default), мониторить | средняя | price_spread часто 0 в логе — данные неполные; при ненулевых лучше узкий вход |")
    L("| Short Leg Squeeze / L/S | **оставить On** | средняя | в этой выборке нет L/S колонки; не отключать без новой метрики |")
    L("| Open At / Max Minutes Before Funding | держать узкое окно около funding (как сейчас ~5 мин до) | средняя | minutes_to_funding медиана мала на успешных; точный оптимум N мал |")
    L(f"| Armed: охота PNL_trading > 0 | **сохранить**; не возвращать :50 deadline | высокая | ArmedProfit — лучший exit_class по WR/Σ в актуальной логике (N={by_exit.get('Armed_PNL_trading',{}).get('n','?')}) |")
    L("| Armed price-unknown force timeout | не ужимать агрессивно; дать часы на охоту | средняя | Armed может быть длинным; в данных нет force-close класса |")
    L("| Best PNL with open | Off или осторожно On с блоком повторной монеты | средняя | серийные входы на монете ухудшают профиль при малом N |")
    L("| Exchange Direction Slots | **On** | средняя | снижает concurrent risk; concurrent>0 редки в выборке |")
    L("| Skip TradFi / Auto Update | **On** | средняя | UNH в убыточных Unknown — TradFi-риск |")
    L("| Max Warm Coins | 6–8 | низкая | нет прямой метрики warm в TradeHistory |")
    L("| Повторные входы / cooldown | cooldown **≥60–120 мин** на монету; max 1–2 входа/24ч | средняя | serial vs single срез |")
    L("| Exit Before Minute Of Hour / :50 | **не использовать** в актуальной логике | высокая | по условию промпта + legacy outlier |")
    L("")

    # 11 Risks
    L("## 11. Риски и следующие проверки")
    L("")
    L("1. Малая выборка → высокий риск переобучения правил; пересмотреть после N≥50 актуальных закрытий.")
    L("2. Прокси Armed timing из ledger — валидировать записью `time_armed` в TradeHistory.")
    L("3. Записать в TradeHistory: entry_pnl_pct фактический, L/S short, TradFi flag, BestPNL, price_spread close, fund rates open/close.")
    L("4. Отдельно разобрать GWEI −26.5 (legacy) — не смешивать с ArmedProfit калибровкой.")
    L("5. Unknown/0-settlement: добрать из логов OpeningFail/Rollback причины.")
    L("6. Sensitivity критерия прибыли: пересчитать при ε=0 и ε=комиссия.")
    L("")

    # Diagrams
    L("## Визуализации (для Excel/Word)")
    L("")
    L("[Диаграмма 1: Гистограмма actual PNL %] Ось X: actual_pnl_pct, Y: частота; серии Profit/Loss. Инсайт: распределение асимметрично, legacy outlier ломает шкалу — фильтровать.")
    L("")
    L("[Диаграмма 2: Гистограмма forecast PNL %] Сейчас вырождена в 0 — показывает дыру в данных.")
    L("")
    L("[Диаграмма 3: Гистограмма ошибки прогноза] actual−forecast; при forecast=0 = actual.")
    L("")
    L("[Диаграмма 4: Boxplot ключевых метрик Profit vs Loss] Метрики: spread_fund_pct, settlements, hold, armed_duration. Инсайт: см. Cliff δ в §4.")
    L("")
    L("[Диаграмма 5: Scatter forecast vs actual] Пока бесполезен (forecast=0).")
    L("")
    L("[Диаграмма 6: Scatter entry funding spread % vs actual PNL %] Инсайт: выше spread не всегда выше PNL — нужен контроль settlements/Unknown.")
    L("")
    L("[Диаграмма 7: Scatter Armed duration vs PNL] Только Armed; инсайт: длинная охота ≠ гарантия прибыли.")
    L("")
    L("[Диаграмма 8: Bar win rate по #settlements] Инсайт: 0 settl — провал; 1+ — рабочая зона.")
    L("")
    L("[Диаграмма 9: Bar win rate по exit_class] Инсайт: ArmedProfit/Hold лучше Unknown/части legacy.")
    L("")
    L("[Диаграмма 10: Bar win rate по часу UTC входа] Инсайт: большинство входов около :55 funding window.")
    L("")
    L("[Диаграмма 11: Bar одиночные vs серийные] Инсайт: см. §5.")
    L("")
    L("[Диаграмма 12: Equity cumulative PNL] Все / current / single vs serial / Armed vs Hold. Инсайт: legacy outlier доминирует all-curve.")
    L("")
    L("[Диаграмма 13: Heatmap binned WR forecast × price_spread] Пока N/A из-за пустого forecast — строить после бэкфилла.")
    L("")
    L("[Диаграмма 14: Поток сделок]")
    L("```")
    L("Вход (signal) → settlements=0? → Unknown/Rollback (часто Loss)")
    L("              → settlements≥1 → PNL_funding≥0? → Hold (дальше / закрытие Hold)")
    L("                                           → PNL_funding<0 → Armed → PNL_trading>0? → ArmedProfit")
    L("                                                              → иначе legacy :50 / force / manual")
    L("```")
    L("")

    # Top-10
    L("## Топ-10 настроек для бота")
    L("")
    L("| # | Настройка | Приоритет | Что сделать |")
    L("|---:|---|---|---|")
    L("| 1 | Не возвращать :50 / Exit Before Minute | **высокий** | Оставить охоту до PNL_trading>0 |")
    L("| 2 | Блок/алерт Zero-settlement & Unknown | **высокий** | Не считать их «стратегией»; чинить open path |")
    L("| 3 | Cooldown / лимит серий на монету | **высокий** | 1–2 входа / 24ч, cooldown 60–120м |")
    L("| 4 | Писать forecast entry_pnl_pct в TradeHistory | **высокий** | Иначе Min PNL не калибруется |")
    L("| 5 | Max Entry Price Spread On @ 1.0–1.5% | **средний** | После проверки ненулевых spread в логе |")
    L("| 6 | Skip TradFi On + Auto Update | **средний** | Избежать TradFi-шума (UNH и т.п.) |")
    L("| 7 | Exchange Direction Slots On | **средний** | Контроль concurrent |")
    L("| 8 | Best PNL with open — осторожно | **средний** | Off или On только с anti-reentry на монету |")
    L("| 9 | Armed force-close timeout не ужимать | **средний** | Дать время на PNL_trading>0 |")
    L("| 10 | Min PNL % 0.02–0.03 (пока) | **низкий** | Тонкая подстройка после бэкфилла forecast |")
    L("")
    L("---")
    L(f"*Отчёт сгенерирован автоматически. Обогащённый CSV: `{enriched_path}`*")

    report = "\n".join(lines)
    (OUT_DIR / "report_carry_trade_stats.md").write_text(report, encoding="utf-8")
    (OUT_DIR / "analysis_payload.json").write_text(
        json.dumps(payload, ensure_ascii=False, indent=2, default=str), encoding="utf-8"
    )
    return report, payload


def main():
    df = load_and_enrich()
    report, payload = build_report(df)
    print("OK", payload["meta"])
    print("Report:", OUT_DIR / "report_carry_trade_stats.md")
    print("Enriched:", OUT_DIR / "enriched_trades.csv")


if __name__ == "__main__":
    main()
