# -*- coding: utf-8 -*-
"""
Phase 0 shadow: cash-and-carry counterfactual (long spot + short perp).

Does NOT place orders. Uses:
  1) enriched_trades.csv — historical funding forfeiture + fee haircut
  2) current.csv — opportunity scan (funding-only CF; optional live Binance basis)

Outputs: scripts/spot_fut_shadow_out/
"""
from __future__ import annotations

import csv
import json
import math
import statistics as st
import urllib.request
from collections import Counter
from dataclasses import asdict, dataclass
from datetime import datetime, timezone
from pathlib import Path

ROOT = Path(r"C:\OsEngine-master")
ENRICHED = ROOT / "scripts" / "carry_trade_analysis_out" / "enriched_trades.csv"
CURRENT = Path(r"C:\FundingArbitrageSignalsBot\data\signals\current.csv")
OUT = ROOT / "scripts" / "spot_fut_shadow_out"

# Fee assumptions (one-way, fraction of notional)
FEE_FUT = 0.0005  # ~PricePNL Ex ~0.05%
FEE_SPOT = 0.0010  # conservative spot taker 0.10%
# Round-trip legs
RT_FUT_FUT = 4 * FEE_FUT  # 0.20%
RT_SPOT_FUT = 2 * FEE_SPOT + 2 * FEE_FUT  # 0.30%
EXTRA_RT_FEE = RT_SPOT_FUT - RT_FUT_FUT  # 0.10%

MIN_PNL_GATE_USDT = 0.01
VOLUME_DEFAULT = 45.0  # PricePNL contract-currency default


def fnum(x, default=0.0) -> float:
    if x is None:
        return default
    s = str(x).strip().replace(",", ".")
    if not s or s.lower() in ("nan", "none", ""):
        return default
    try:
        return float(s)
    except ValueError:
        return default


def truthy_logic_current(row: dict) -> bool:
    v = str(row.get("logic_current", "")).strip().lower()
    return v in ("1", "true", "yes")


@dataclass
class HistShadowRow:
    unique_comment: str
    coin: str
    long_ex: str
    short_ex: str
    volume: float
    settlements: int
    fund_long_open: float
    fund_short_open: float
    pnl_funding_usdt: float
    pnl_trading_usdt: float
    pnl_total_usdt: float
    cf_funding_usdt: float
    funding_delta_usdt: float
    extra_fee_usdt: float
    cf_total_vs_actual_usdt: float
    cf_standalone_usdt: float
    basis_open_pct: float
    note: str


def cf_funding_from_rates(
    pnl_funding: float, fund_long: float, fund_short: float
) -> tuple[float, str]:
    """
    Actual net rate edge ~ (fund_short - fund_long) per settlement (OsEngine %-units).
    Spot long => long rate 0 => CF edge ~ fund_short.
    Scale historical funding USDT by fund_short / (fund_short - fund_long).
    """
    denom = fund_short - fund_long
    if abs(denom) < 1e-12:
        if abs(fund_short) < 1e-12:
            return 0.0, "both_rates_near_0"
        # degenerate: treat all funding as short-side
        return pnl_funding, "denom0_keep_funding"
    scale = fund_short / denom
    return pnl_funding * scale, f"scale={scale:.3f}"


def notional_usdt(row: dict) -> float:
    """TradeHistory volume is coin qty; notional ≈ qty * entry price."""
    qty = fnum(row.get("volume"))
    px = fnum(row.get("entry_price_long"))
    if px <= 0:
        px = fnum(row.get("entry_price_short"))
    if qty > 0 and px > 0:
        n = qty * px
        # Sanity: PricePNL targets ~tens of USDT; if crazy, fall back
        if 1.0 <= n <= 5000.0:
            return n
    return VOLUME_DEFAULT


def analyze_history() -> list[HistShadowRow]:
    rows_out: list[HistShadowRow] = []
    with ENRICHED.open(encoding="utf-8") as f:
        for row in csv.DictReader(f):
            if not truthy_logic_current(row):
                continue
            notion = notional_usdt(row)
            fl = fnum(row.get("fund_long_open"))
            fs = fnum(row.get("fund_short_open"))
            pnl_f = fnum(row.get("pnl_funding_usdt"))
            pnl_t = fnum(row.get("pnl_trading_usdt"))
            pnl_tot = fnum(row.get("pnl_total_usdt"))
            cf_f, note = cf_funding_from_rates(pnl_f, fl, fs)
            extra_fee = notion * EXTRA_RT_FEE
            funding_delta = cf_f - pnl_f
            # Counterfactual total if we kept same trading PnL but spot fees + CF funding
            cf_vs_actual = pnl_tot + funding_delta - extra_fee
            # Standalone CF (ignore cross-ex trading): funding CF - RT spot+fut fees
            cf_standalone = cf_f - notion * RT_SPOT_FUT
            rows_out.append(
                HistShadowRow(
                    unique_comment=row.get("unique_comment", ""),
                    coin=row.get("coin", ""),
                    long_ex=row.get("long_exchange", ""),
                    short_ex=row.get("short_exchange", ""),
                    volume=notion,
                    settlements=int(fnum(row.get("funding_settlement_count"))),
                    fund_long_open=fl,
                    fund_short_open=fs,
                    pnl_funding_usdt=pnl_f,
                    pnl_trading_usdt=pnl_t,
                    pnl_total_usdt=pnl_tot,
                    cf_funding_usdt=cf_f,
                    funding_delta_usdt=funding_delta,
                    extra_fee_usdt=extra_fee,
                    cf_total_vs_actual_usdt=cf_vs_actual,
                    cf_standalone_usdt=cf_standalone,
                    basis_open_pct=fnum(row.get("basis_open_pct")),
                    note=note,
                )
            )
    return rows_out


def summarize_hist(rows: list[HistShadowRow]) -> dict:
    if not rows:
        return {"n": 0}

    def stats(vals: list[float]) -> dict:
        return {
            "n": len(vals),
            "sum": round(sum(vals), 4),
            "mean": round(st.mean(vals), 4),
            "median": round(st.median(vals), 4),
            "wr": round(100 * sum(1 for v in vals if v > MIN_PNL_GATE_USDT) / len(vals), 1),
        }

    actual = [r.pnl_total_usdt for r in rows]
    cf_adj = [r.cf_total_vs_actual_usdt for r in rows]
    cf_alone = [r.cf_standalone_usdt for r in rows]
    fund_delta = [r.funding_delta_usdt for r in rows]
    # When is spot CF better on funding? fund_long > 0 (avoid paying)
    long_pos = [r for r in rows if r.fund_long_open > 0]
    long_neg = [r for r in rows if r.fund_long_open < 0]

    return {
        "n": len(rows),
        "actual_total": stats(actual),
        "cf_adj_keep_trading": stats(cf_adj),
        "cf_standalone_funding_minus_spotfut_fees": stats(cf_alone),
        "funding_delta_spot_vs_futlong": stats(fund_delta),
        "n_long_funding_positive": len(long_pos),
        "n_long_funding_negative": len(long_neg),
        "mean_funding_delta_when_long_neg": round(
            st.mean([r.funding_delta_usdt for r in long_neg]), 4
        )
        if long_neg
        else None,
        "mean_funding_delta_when_long_pos": round(
            st.mean([r.funding_delta_usdt for r in long_pos]), 4
        )
        if long_pos
        else None,
        "extra_fee_mean_usdt": round(st.mean([r.extra_fee_usdt for r in rows]), 4),
        "gate_cf_adj_sum_gt0": sum(cf_adj) > 0,
        "gate_cf_alone_sum_gt0": sum(cf_alone) > 0,
        "gate_cf_adj_beats_actual": sum(cf_adj) > sum(actual),
    }


def load_current() -> list[dict]:
    if not CURRENT.exists():
        return []
    with CURRENT.open(encoding="utf-8-sig") as f:
        return list(csv.DictReader(f))


def analyze_current_opportunities(rows: list[dict]) -> list[dict]:
    """
    Per CSV row: CF net % if long spot (funding_long=0), short futures.
    net_cf_pct = fund_short - RT_SPOT_FUT*100  (OsEngine-ish % for one settlement)
    Rates in current.csv appear as fractions (spread_fund) — check magnitudes.
    """
    out = []
    for row in rows:
        # rates: funding_rate_* often raw fraction; pnl_pct already after fees
        fr_l = fnum(row.get("funding_rate_long"))
        fr_s = fnum(row.get("funding_rate_short"))
        # Detect units: if abs < 0.01 treat as fraction → *100 to %
        def to_pct(r: float) -> float:
            return r * 100.0 if abs(r) < 0.05 else r

        fl = to_pct(fr_l)
        fs = to_pct(fr_s)
        # Commission in CSV
        comm = fnum(row.get("total_commissions"))
        # If commissions look like fraction of capital
        capital = fnum(row.get("capital"), VOLUME_DEFAULT)
        # CF: only short funding income (positive rate → short receives in standard crypto)
        # Edge for one settlement in % of notional:
        cf_fund_pct = fs  # long spot contributes 0
        actual_fund_pct = fs - fl
        fee_spot_fut_pct = RT_SPOT_FUT * 100.0
        fee_fut_fut_pct = RT_FUT_FUT * 100.0
        # Prefer CSV commissions if present and plausible for fut-fut
        if 0 < comm < 1 and capital > 0:
            # total_commissions as absolute USDT
            fee_fut_fut_pct = (comm / capital) * 100.0
            fee_spot_fut_pct = fee_fut_fut_pct + EXTRA_RT_FEE * 100.0

        net_cf_pct = cf_fund_pct - fee_spot_fut_pct
        net_actual_pct = actual_fund_pct - fee_fut_fut_pct
        out.append(
            {
                "symbol": (row.get("symbol") or row.get("\ufeffsymbol") or "").strip(),
                "long_ex": row.get("leg_long_exchange", ""),
                "short_ex": row.get("leg_short_exchange", ""),
                "fund_long_pct": round(fl, 6),
                "fund_short_pct": round(fs, 6),
                "actual_net_fund_minus_fees_pct": round(net_actual_pct, 6),
                "cf_spot_net_fund_minus_fees_pct": round(net_cf_pct, 6),
                "cf_minus_actual_pct": round(net_cf_pct - net_actual_pct, 6),
                "pnl_pct_csv": fnum(row.get("pnl_pct")),
                "passes_min_005": net_cf_pct >= 0.05,
            }
        )
    return out


def coin_from_symbol(symbol: str) -> str:
    s = (symbol or "").strip().upper()
    if s.endswith("/USDT"):
        s = s[: -len("/USDT")]
    elif s.endswith("USDT"):
        s = s[: -len("USDT")]
    return s


def try_binance_basis(symbols: list[str], limit: int = 15) -> list[dict]:
    """Live Binance spot vs USDT-M futures mid for a few coins (optional)."""
    results = []
    for coin in symbols[:limit]:
        base = coin_from_symbol(coin)
        if not base or not base.replace("1000", "").isalnum():
            continue
        spot_sym = f"{base}USDT"
        try:
            spot_url = f"https://api.binance.com/api/v3/ticker/bookTicker?symbol={spot_sym}"
            fut_url = f"https://fapi.binance.com/fapi/v1/ticker/bookTicker?symbol={spot_sym}"
            with urllib.request.urlopen(spot_url, timeout=8) as resp:
                spot = json.loads(resp.read().decode())
            with urllib.request.urlopen(fut_url, timeout=8) as resp:
                fut = json.loads(resp.read().decode())
            spot_mid = (float(spot["bidPrice"]) + float(spot["askPrice"])) / 2
            fut_mid = (float(fut["bidPrice"]) + float(fut["askPrice"])) / 2
            if spot_mid <= 0:
                continue
            basis_pct = (fut_mid - spot_mid) / spot_mid * 100.0
            # Enter CAC when fut premium: buy spot ask, short fut bid approx
            spot_ask = float(spot["askPrice"])
            fut_bid = float(fut["bidPrice"])
            exec_basis_pct = (fut_bid - spot_ask) / spot_ask * 100.0 if spot_ask else 0
            results.append(
                {
                    "coin": base,
                    "spot_mid": spot_mid,
                    "fut_mid": fut_mid,
                    "basis_mid_pct": round(basis_pct, 4),
                    "exec_basis_pct": round(exec_basis_pct, 4),
                }
            )
        except Exception as ex:  # noqa: BLE001 — shadow best-effort
            results.append({"coin": base, "error": str(ex)[:120]})
    return results


def main() -> None:
    OUT.mkdir(parents=True, exist_ok=True)
    hist = analyze_history()
    hist_sum = summarize_hist(hist)

    hist_path = OUT / "hist_shadow_rows.csv"
    with hist_path.open("w", encoding="utf-8", newline="") as f:
        if hist:
            w = csv.DictWriter(f, fieldnames=list(asdict(hist[0]).keys()))
            w.writeheader()
            for r in hist:
                w.writerow(asdict(r))

    current_rows = load_current()
    opp = analyze_current_opportunities(current_rows)
    # rank by CF net
    opp_sorted = sorted(opp, key=lambda r: r["cf_spot_net_fund_minus_fees_pct"], reverse=True)
    passers = [r for r in opp_sorted if r["passes_min_005"]]
    better_than_fut = [
        r for r in opp_sorted if r["cf_minus_actual_pct"] > 0.01
    ]

    opp_path = OUT / "current_cf_opportunities.csv"
    with opp_path.open("w", encoding="utf-8", newline="") as f:
        if opp_sorted:
            w = csv.DictWriter(f, fieldnames=list(opp_sorted[0].keys()))
            w.writeheader()
            w.writerows(opp_sorted)

    # Live basis: top positive short-funding coins + CF passers
    by_fs = sorted(opp, key=lambda r: r["fund_short_pct"], reverse=True)
    top_coins = []
    for r in by_fs[:25] + passers[:10]:
        sym = coin_from_symbol(r["symbol"])
        if sym and sym not in top_coins:
            top_coins.append(sym)
    # Liquid cryptos for basis context (TradFi perps often have no spot)
    for sym in ["BTC", "ETH", "SOL", "XRP", "DOGE", "HOME", "HOT", "SKL", "GWEI", "TLM"]:
        if sym not in top_coins:
            top_coins.append(sym)

    live_basis = try_binance_basis(top_coins, limit=20)
    # Merge: for passers with Binance basis, net = cf_fund - fees + exec_basis
    basis_by_coin = {b["coin"]: b for b in live_basis if "basis_mid_pct" in b}
    merged = []
    for r in passers[:40]:
        coin = coin_from_symbol(r["symbol"])
        b = basis_by_coin.get(coin)
        row = dict(r)
        if b:
            row["binance_basis_mid_pct"] = b["basis_mid_pct"]
            row["binance_exec_basis_pct"] = b["exec_basis_pct"]
            row["cf_plus_exec_basis_pct"] = round(
                r["cf_spot_net_fund_minus_fees_pct"] + max(0.0, b["exec_basis_pct"]), 6
            )
        merged.append(row)

    # Also score live basis + funding for same-exchange Binance CAC candidates
    live_cac = []
    for b in live_basis:
        if "error" in b:
            continue
        # find best current row with this coin and short=binance (or any) for fs
        coin = b["coin"]
        matches = [
            r
            for r in opp
            if coin_from_symbol(r["symbol"]) == coin and r["fund_short_pct"] > 0
        ]
        fs = max((r["fund_short_pct"] for r in matches), default=0.0)
        net = fs - RT_SPOT_FUT * 100.0 + max(0.0, b["exec_basis_pct"])
        live_cac.append(
            {
                "coin": coin,
                "fund_short_pct": round(fs, 6),
                "exec_basis_pct": b["exec_basis_pct"],
                "net_fund_basis_fees_pct": round(net, 6),
            }
        )
    live_cac.sort(key=lambda x: x["net_fund_basis_fees_pct"], reverse=True)

    payload = {
        "generated_utc": datetime.now(timezone.utc).isoformat(),
        "assumptions": {
            "fee_fut_one_way": FEE_FUT,
            "fee_spot_one_way": FEE_SPOT,
            "rt_fut_fut": RT_FUT_FUT,
            "rt_spot_fut": RT_SPOT_FUT,
            "extra_rt_fee": EXTRA_RT_FEE,
            "hist_filter": "logic_current=true",
            "note": "Standalone CF ignores basis; adj CF keeps historical trading PnL",
        },
        "history": hist_sum,
        "current": {
            "n_csv": len(current_rows),
            "n_scored": len(opp),
            "n_cf_pass_min_0_05pct": len(passers),
            "n_cf_better_than_futfut_by_0_01pct": len(better_than_fut),
            "top10_cf": opp_sorted[:10],
            "top10_better_than_fut": better_than_fut[:10],
        },
        "live_binance_basis": live_basis,
        "live_cac_binance": live_cac[:15],
        "passers_with_basis": merged[:20],
        "verdict": {},
    }

    # Gate verdict
    h = hist_sum
    verdict_parts = []
    if h.get("n", 0) == 0:
        verdict_parts.append("NO_HIST")
    else:
        if h.get("gate_cf_adj_sum_gt0"):
            verdict_parts.append("hist_cf_adj_sum>0")
        else:
            verdict_parts.append("hist_cf_adj_sum<=0")
        if h.get("gate_cf_alone_sum_gt0"):
            verdict_parts.append("hist_standalone_sum>0")
        else:
            verdict_parts.append("hist_standalone_sum<=0")
        if h.get("gate_cf_adj_beats_actual"):
            verdict_parts.append("cf_beats_actual")
        else:
            verdict_parts.append("cf_worse_than_actual")
        if (h.get("n_long_funding_negative") or 0) > (h.get("n_long_funding_positive") or 0):
            verdict_parts.append("mostly_long_neg_funding->spot_forfeits_income")

    if len(passers) == 0:
        verdict_parts.append("current_no_cf_passers")
    else:
        verdict_parts.append(f"current_passers={len(passers)}")

    recommend_b = False
    if h.get("n", 0) > 0 and h.get("gate_cf_alone_sum_gt0") and h.get("gate_cf_adj_beats_actual"):
        recommend_b = True
    pos_basis = [
        m
        for m in live_cac
        if m.get("exec_basis_pct", -1) > 0.05 and m.get("net_fund_basis_fees_pct", 0) > 0.05
    ]
    if len(pos_basis) >= 3:
        recommend_b = True
        verdict_parts.append(f"live_basis_candidates={len(pos_basis)}")
    elif live_cac and live_cac[0]["net_fund_basis_fees_pct"] > 0.15:
        verdict_parts.append(f"best_live_cac_net={live_cac[0]['net_fund_basis_fees_pct']}")

    payload["verdict"] = {
        "tags": verdict_parts,
        "recommend_phase_B": recommend_b,
        "summary_ru": (
            "Spot long usually forfeits negative long-funding income; "
            "standalone CF (funding_short - spot+fut fees) must clear fees. "
            + (
                "Phase B OK to consider."
                if recommend_b
                else "Phase B not justified yet - stay on shadow / tighten filters."
            )
        ),
    }

    out_json = OUT / "analysis_payload.json"
    out_json.write_text(json.dumps(payload, ensure_ascii=False, indent=2), encoding="utf-8")

    # Human report
    lines = [
        "# Spot+Futures Phase 0 Shadow",
        "",
        f"Generated: {payload['generated_utc']}",
        "",
        "## Assumptions",
        f"- Fut fee one-way: {FEE_FUT*100:.2f}%",
        f"- Spot fee one-way: {FEE_SPOT*100:.2f}%",
        f"- RT fut-fut: {RT_FUT_FUT*100:.2f}% | RT spot+fut: {RT_SPOT_FUT*100:.2f}% | extra: {EXTRA_RT_FEE*100:.2f}%",
        "",
        "## History (logic_current)",
        f"- N={h.get('n')}",
        f"- Actual total: {h.get('actual_total')}",
        f"- CF adj (keep trading, CF funding, +extra spot fee): {h.get('cf_adj_keep_trading')}",
        f"- CF standalone (CF funding - spot+fut RT fees): {h.get('cf_standalone_funding_minus_spotfut_fees')}",
        f"- Funding delta (spot vs fut-long): {h.get('funding_delta_spot_vs_futlong')}",
        f"- Long funding neg/pos: {h.get('n_long_funding_negative')}/{h.get('n_long_funding_positive')}",
        f"- Mean dFunding when long neg: {h.get('mean_funding_delta_when_long_neg')}",
        f"- Mean dFunding when long pos: {h.get('mean_funding_delta_when_long_pos')}",
        "",
        "## Current.csv opportunities",
        f"- Scored: {payload['current']['n_scored']}",
        f"- CF pass Min 0.05%: {payload['current']['n_cf_pass_min_0_05pct']}",
        f"- CF better than fut-fut by >0.01%: {payload['current']['n_cf_better_than_futfut_by_0_01pct']}",
        "",
        "## Verdict",
        f"- tags: {', '.join(verdict_parts)}",
        f"- recommend_phase_B: {recommend_b}",
        f"- {payload['verdict']['summary_ru']}",
        "",
        "## Top hist dFunding (worst forfeits first)",
    ]
    for r in sorted(hist, key=lambda x: x.funding_delta_usdt)[:8]:
        lines.append(
            f"- {r.coin} {r.long_ex}/{r.short_ex}: dFund={r.funding_delta_usdt:.4f} "
            f"fl={r.fund_long_open:.5f} fs={r.fund_short_open:.5f} "
            f"actual={r.pnl_total_usdt:.3f} cf_adj={r.cf_total_vs_actual_usdt:.3f}"
        )
    lines.append("")
    lines.append("## Top current CF passers")
    for r in passers[:10]:
        lines.append(
            f"- {r['symbol']} short={r['short_ex']}: cf_net={r['cf_spot_net_fund_minus_fees_pct']:.4f}% "
            f"actual_net={r['actual_net_fund_minus_fees_pct']:.4f}% "
            f"d={r['cf_minus_actual_pct']:.4f}% fl={r['fund_long_pct']} fs={r['fund_short_pct']}"
        )
    if live_basis:
        lines.append("")
        lines.append("## Live Binance spot-fut basis (sample)")
        for b in live_basis:
            if "error" in b:
                lines.append(f"- {b['coin']}: ERR {b['error']}")
            else:
                lines.append(
                    f"- {b['coin']}: mid_basis={b['basis_mid_pct']}% exec={b['exec_basis_pct']}%"
                )
    if live_cac:
        lines.append("")
        lines.append("## Live CAC net (fs - fees + max(0,exec_basis))")
        for b in live_cac[:10]:
            lines.append(
                f"- {b['coin']}: net={b['net_fund_basis_fees_pct']}% "
                f"fs={b['fund_short_pct']} basis={b['exec_basis_pct']}"
            )

    report_text = "\n".join(lines)
    (OUT / "report_spot_fut_shadow.md").write_text(report_text, encoding="utf-8")

    print(report_text.encode("ascii", "replace").decode())
    print("\nWrote", OUT)


if __name__ == "__main__":
    main()
