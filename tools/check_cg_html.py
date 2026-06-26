import re
import sys

path = sys.argv[1]
h = open(path, encoding="utf-8", errors="ignore").read()
keys = re.findall(r"data-row-key", h)
syms = re.findall(r'data-row-key="([^"]+)"', h)
print("data-row-key count:", len(keys))
print("symbols:", syms[:20])
print("TNSR in html:", "TNSR" in h)
print("ant-table-tbody in html:", "ant-table-tbody" in h)
