# -*- coding: utf-8 -*-
"""Разбор окон открытия по всем PricePNL-логам:
   - потери из-за PNL-порога vs правила "1 вход в settlement"
   - оптимальный Min PNL % (sweep по фактическим PNL кандидатов)
"""
import re, glob, os, statistics
from collections import defaultdict, Counter

LOG_DIR = r"c:\OsEngine-master\project\OsEngine\bin\Debug\Engine\Log"
files = sorted(glob.glob(os.path.join(LOG_DIR, "PricePNLLog_2026_*.txt")))

def num(s):
    return float(s.replace('\u00a0','').replace(' ','').replace(',', '.'))

# timestamp -> settlement key
re_ts = re.compile(r"^(\d{1,2})\.(\d{1,2})\.(\d{4}) (\d{1,2}):(\d{2}):(\d{2})")
def settlement_key(line):
    m = re_ts.match(line)
    if not m: return None
    d, mo, y, hh, mm, ss = (int(x) for x in m.groups())
    hh_i, mm_i = hh, mm
    if mm_i >= 45:
        sh = (hh_i + 1) % 24
        # если перескок через полночь — оставим тот же день для группировки грубо
    else:
        sh = hh_i
    return (y, mo, d, hh_i if mm_i>=45 else hh_i, sh), (d, mo, y)

re_open = re.compile(r"\u2705 (\S+) PNL ([\-\d.,]+)% \u2014 \u0433\u043e\u0442\u043e\u0432\u0430 \u043a \u043e\u0442\u043a\u0440\u044b\u0442\u0438\u044e")
re_rej  = re.compile(r"\u274c (\S+) PNL ([\-\d.,]+)% < ([\-\d.,]+)%")
re_diag = re.compile(r"\ud83d\udcca \u041e\u043a\u043d\u043e funding (\d{2}):(\d{2}) UTC")

# По settlement: opens, threshold-rejected {coin:(pnl,thr)}, diag reasons
opens = defaultdict(dict)         # skey -> {coin: pnl}
rej_thr = defaultdict(dict)       # skey -> {coin: (pnl, thr)}
diag_last = {}                    # skey -> raw diag tail (last seen)
thr_values = Counter()

def skey_from_ts(line):
    m = re_ts.match(line)
    if not m: return None
    d, mo, y, hh, mm, ss = (int(x) for x in m.groups())
    if mm >= 45:
        return (y, mo, d, (hh+1))
    else:
        return (y, mo, d, hh)

for fp in files:
    with open(fp, encoding='utf-8', errors='replace') as f:
        for line in f:
            sk = skey_from_ts(line)
            if sk is None:
                continue
            mo = re_open.search(line)
            if mo:
                opens[sk][mo.group(1)] = num(mo.group(2))
                continue
            mr = re_rej.search(line)
            if mr:
                rej_thr[sk][mr.group(1)] = (num(mr.group(2)), num(mr.group(3)))
                thr_values[mr.group(3)] += 1
                continue
            if '\u041e\u043a\u043d\u043e funding' in line and '\u043e\u0442\u0441\u0435\u044f\u043d\u043e' in line:
                # хвост после "отсеяно:" содержит per-coin причины
                diag_last[sk] = line.strip()

# Разобрать причины из финального diag каждого settlement
reason_cats = Counter()
settle_reasons = defaultdict(Counter)   # skey -> Counter(cat->n)
def classify(reason):
    r = reason.lower()
    if 'pnl \u043d\u0438\u0436\u0435' in r or 'pnl ниже' in r: return 'pnl_low'
    if '429' in r: return 'rate429'
    if 'tradfi' in r: return 'tradfi'
    if '\u043a\u0430\u0441\u043a\u0430\u0434' in r: return 'oi_cascade'
    if '\u0441\u043f\u0440\u0435\u0434' in r: return 'spread'
    if 'priority \u0432 batch' in r or 'priority в batch' in r: return 'batch_loser'
    if '\u0443\u0436\u0435 1 \u0432\u0445\u043e\u0434' in r: return 'one_entry_block'
    if '\u0443\u0436\u0435 \u0441 \u043e\u0442\u043a\u0440\u044b\u0442' in r: return 'already_open'
    if 'bid=0' in r or 'ask=0' in r or '\u043d\u0435\u0442 \u0446\u0435\u043d\u044b' in r: return 'no_price'
    if '\u043d\u043e\u0433\u0430 \u043d\u0435 ready' in r: return 'not_ready'
    if 'funding' in r: return 'funding'
    return 'other'

re_pair = re.compile(r"([^:;()]+): ([^;]+)")
for sk, line in diag_last.items():
    idx = line.find('\u043e\u0442\u0441\u0435\u044f\u043d\u043e:')  # "отсеяно:"
    tail = line[idx:] if idx>=0 else line
    seen = set()
    for m in re_pair.finditer(tail):
        coin = m.group(1).strip()
        reason = m.group(2).strip()
        if coin in seen or len(coin) > 12: 
            continue
        seen.add(coin)
        cat = classify(reason)
        reason_cats[cat] += 1
        settle_reasons[sk][cat] += 1

# ---- Агрегаты ----
all_settlements = set(opens) | set(rej_thr) | set(diag_last)
n_settle = len(all_settlements)
n_with_open = sum(1 for sk in all_settlements if opens.get(sk))
open_pnls = [p for sk in opens for p in opens[sk].values()]
n_opens = len(open_pnls)

def quant(xs, q):
    if not xs: return float('nan')
    xs = sorted(xs); i = min(len(xs)-1, int(q*(len(xs)-1)+0.5)); return xs[i]

out = []
def w(s=''): out.append(s)

w("="*70)
w("РАЗБОР ОКОН ОТКРЫТИЯ — все PricePNL-логи")
w("="*70)
w(f"Файлов: {len(files)}  ({os.path.basename(files[0])} .. {os.path.basename(files[-1])})")
w(f"Порог Min PNL % в логах (частоты): {dict(thr_values.most_common(5))}")
w(f"Уникальных settlement-окон: {n_settle}")
w(f"Окон с открытием: {n_with_open}  ({100*n_with_open/max(n_settle,1):.1f}%)")
w(f"Всего открытий: {n_opens}  (в среднем {n_opens/max(n_settle,1):.2f} на окно)")
multi = sum(1 for sk in opens if len(opens[sk])>=2)
w(f"Окон с >=2 открытиями (значит лимит '1 вход' НЕ жёсткий): {multi}")
w()
w("--- Распределение PNL ОТКРЫТЫХ сделок (%) ---")
if open_pnls:
    w(f"  min={min(open_pnls):.3f}  p25={quant(open_pnls,.25):.3f}  median={statistics.median(open_pnls):.3f}"
      f"  mean={statistics.mean(open_pnls):.3f}  p75={quant(open_pnls,.75):.3f}  max={max(open_pnls):.3f}")

# ---- Порог: sweep по фактическим PNL отсеянных ----
# rej-by-threshold: фактический pnl кандидатов, отсеянных именно порогом
rej_pnls = [pnl for sk in rej_thr for (pnl,thr) in rej_thr[sk].values()]
w()
w(f"--- Отсев по PNL-порогу: {len(rej_pnls)} случаев (coin×settlement) ---")
if rej_pnls:
    w(f"  распределение PNL отсеянных: min={min(rej_pnls):.3f} p50={statistics.median(rej_pnls):.3f}"
      f" p90={quant(rej_pnls,.90):.3f} max={max(rej_pnls):.3f}")
    pos = [p for p in rej_pnls if p>0]
    w(f"  из них с положительным PNL: {len(pos)} ({100*len(pos)/len(rej_pnls):.0f}%)")

# ---- Ключевой per-settlement анализ барьеров ----
# Для каждого settlement: было ли открытие; сколько прошло бы порог при разных Min PNL
cur_thr = 0.02
if thr_values:
    cur_thr = num(thr_values.most_common(1)[0][0])

# settlements без открытия
no_open_settles = [sk for sk in all_settlements if not opens.get(sk)]
w()
w(f"--- Барьеры (per-settlement), текущий порог = {cur_thr:.3f}% ---")
w(f"Окон без открытия: {len(no_open_settles)}")

# сколько окон без открытия можно 'спасти' снижением порога:
# среди отсеянных-порогом в этих окнах есть ли кандидат с pnl в (X, cur_thr)
for test_thr in [0.015, 0.01, 0.005, 0.0]:
    recover = 0
    extra_candidates = 0
    for sk in no_open_settles:
        best = None
        for coin,(pnl,thr) in rej_thr.get(sk, {}).items():
            if pnl >= test_thr:
                extra_candidates += 1
                if best is None or pnl>best: best = pnl
        if best is not None:
            recover += 1
    w(f"  при Min PNL % = {test_thr:.3f}: окон-без-открытия стало бы с кандидатом = {recover}"
      f"  (доп.проходящих coin×settle = {extra_candidates})")

# ---- Потери из-за правила '1 вход в settlement' ----
batch_losers = reason_cats.get('batch_loser',0)
one_entry = reason_cats.get('one_entry_block',0)
w()
w("--- Правило '1 вход в settlement' (best-pnl-with-open) ---")
w(f"  'ниже priority в batch' (прошли порог, но проиграли победителю): {batch_losers}")
w(f"  'уже 1 вход в settlement' (заблокирован доп.вход): {one_entry}")
w(f"  → это верхняя оценка ДОП. открытий, если снять лимит одного входа: ~{batch_losers+one_entry}")

# ---- Гистограмма причин отсева (по финальным diag) ----
w()
w("--- Гистограмма причин отсева (уникально coin×settlement, финальный diag) ---")
tot = sum(reason_cats.values()) or 1
for cat,n in reason_cats.most_common():
    w(f"  {cat:16s}: {n:6d}  ({100*n/tot:.1f}%)")

report = "\n".join(out)
with open(os.path.join(os.path.dirname(__file__), "windows_analysis_out.txt"), "w", encoding="utf-8") as f:
    f.write(report)
print(report)
