#!/usr/bin/env python3
"""fastx_list.py REPORT... > host/fastx_ok.h : the proven list for fast model loading.

REPORT files come from the two-loader check (host/d3dx_check.h): GW_HOSTD3DX=trace GW_XCHECK=<list of model files> GW_XCHECK_OUT=<report>.
Only files whose every buffer was byte for byte the same are listed, by the FNV-1a hash of the file's content. A model that is not
listed (new, changed, different, animated) is loaded by Microsoft's DLL as before, so an old list is slow, never wrong.
"""
import re, sys
ok = {}
for f in sys.argv[1:]:
    for l in open(f, errors='replace'):
        m = re.match(r'OK ([0-9a-f]{16}) (.*)', l)
        if m: ok[m[1]] = m[2]
k = sorted(ok)
print('// made by tools/fastx_list.py from the two-loader check: %d model contents, sorted. Do not edit.' % len(k))
print('static const uint64_t fastx_ok[] = {')
for i in range(0, len(k), 6): print(''.join('0x%s,' % x for x in k[i:i + 6]))
print('};')
