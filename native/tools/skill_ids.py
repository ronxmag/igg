#!/usr/bin/env python3
"""skill_ids.py MAGIC_INI [--check]: the skill ids the client knows (section numbers of Localization/en_us/Settings/Sys/Magic.ini,
UTF-16) as inclusive ranges, the list the SKILL-BAR GUARD uses (gwsignup.py SKILL_RANGES, launcher setsync.go skillRanges,
Native setsync.c SKILL_RANGES). A skill-bar slot (skillN / rskill) holding an id the client does not know crashes the client
when it enters the world (GodsWar.exe+0x265372, NULL skill record), as does an element without ritem (+0x2ebf80).
--check: exit 1 unless the three sources hold exactly these ranges (run after any client change to Magic.ini)."""
import os, re, sys

def ranges(path):
    raw = open(path, "rb").read()
    t = raw.decode("utf-16") if raw[:2] in (b"\xff\xfe", b"\xfe\xff") else raw.decode("utf-8")
    ids = sorted({int(m) for m in re.findall(r"^\[(\d+)\]", t, re.M)})
    out, s = [], ids[0]
    for a, b in zip(ids, ids[1:] + [None]):
        if b != a + 1:
            out.append((s, a)); s = b
    return out

def in_source(path, pat):
    t = open(path).read(); m = re.search(pat, t, re.S)
    return [(int(a), int(b)) for a, b in re.findall(r"(\d+)\s*,\s*(\d+)", m.group(1))] if m else None

if __name__ == "__main__":
    r = ranges(sys.argv[1])
    if "--check" not in sys.argv:
        print(len(r), "ranges:", ", ".join("%d,%d" % p for p in r)); sys.exit(0)
    root = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..")
    bad = 0
    for f, pat in (("signup/app/gwsignup.py", r"SKILL_RANGES = \((.*?)\)\n"),
                   ("launcher/setsync_skill.go", r"skillRanges = \[\]\[2\]int\{(.*?)\}\n"),
                   ("native/host/setsync.c", r"SKILL_RANGES\[\]\[2\] = \{(.*?)\};")):
        got = in_source(os.path.join(root, f), pat)
        if got is None:
            print("none", f); continue
        ok = got == r; bad += not ok
        print("ok  " if ok else "FAIL", f, "(%s ranges)" % (len(got) if got else "no"))
    sys.exit(1 if bad else 0)
