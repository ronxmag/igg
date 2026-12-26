#!/usr/bin/env python3 -I
"""O90 build check: no INI value may overrun the game's INI reader buffer.

The 2008 exe's INI reader (0x6de230) copies each value into a 512-byte buffer with no length check (511 bytes plus the
end zero). A longer value breaks the error-text table behind it and the game faults at quit (Skill.ini target_ak, 672,
found 24 Dec 2026). The Mac Wine / Windows clients move that buffer to 64 KB in gwdisplay.dll (ini_fix) and GodsWar
Native gives it its own 65,000-byte block, so a client that carries that fix may have the named EXCEPTIONS below up to
64,999 bytes; every other value must stay at 511 or less.

Counts bytes as the reader sees them: UTF-16 files (BOM) are counted after conversion to the game's code page (GBK:
ASCII 1 byte, others 2), ANSI files as raw bytes. The whole text after '=' counts, comments included (the reader keeps them).

usage: check_ini_values.py CLIENT_DIR [--fixed]      --fixed = this build carries the buffer fix (gwdisplay ini_fix / Native)
exit 0 = fine (prints INI-VALUES-OK), 1 = a value too long or no INI file found (each printed as a line starting "("),
2 = bad arguments
"""
import os, sys

LIMIT = 511
FIXED_LIMIT = 64999
# (path relative to the client, lower case, '/' separators; section; key) -> allowed only with --fixed
EXCEPTIONS = {
    ("localization/en_us/settings/sys/skill.ini", "magic", "target_ak"),
    ("localization/en_us/settings/sys/skill.ini", "magic", "target_ak1"),
    ("localization/en_us/settings/sys/skill.ini", "magic", "ground_ak"),
    ("localization/en_us/settings/sys/skill.ini", "magic", "add_self"),
    ("localization/zh_cn/settings/sys/skill.ini", "magic", "target_ak"),
    ("localization/zh_cn/settings/sys/skill.ini", "magic", "target_ak1"),
    ("localization/zh_cn/settings/sys/skill.ini", "magic", "ground_ak"),
    ("localization/zh_cn/settings/sys/skill.ini", "magic", "add_self"),
}


def read_lines(path):
    raw = open(path, "rb").read()
    if raw[:2] in (b"\xff\xfe", b"\xfe\xff"):
        text = raw.decode("utf-16")
        return [(ln, len(ln.encode("gbk", errors="replace"))) for ln in text.splitlines()], "utf-16"
    if raw[:3] == b"\xef\xbb\xbf":
        raw = raw[3:]
    return [(ln.decode("latin-1"), None) for ln in raw.splitlines()], "ansi"


def value_bytes(line, enc):
    k, v = line.split("=", 1)
    if enc == "utf-16":
        return k.strip(), len(v.rstrip("\r\n").encode("gbk", errors="replace"))
    return k.strip(), len(v.rstrip("\r\n").encode("latin-1"))


def main(argv):
    args = [a for a in argv if not a.startswith("--")]
    fixed = "--fixed" in argv
    if len(args) != 1 or not os.path.isdir(args[0]):
        print(__doc__.strip().splitlines()[-3]); return 2
    root = args[0]; bad = 0; files = 0; longest = (0, "")
    for d, _, names in os.walk(root):
        for n in names:
            if not n.lower().endswith(".ini"):
                continue
            p = os.path.join(d, n); rel = os.path.relpath(p, root).replace(os.sep, "/").lower(); files += 1
            lines, enc = read_lines(p); sec = ""
            for ln, _ in lines:
                s = ln.strip()
                if s.startswith("[") and "]" in s:
                    sec = s[1:s.index("]")].strip().lower(); continue
                if "=" not in ln or s.startswith(";") or s.startswith("//"):
                    continue
                key, nb = value_bytes(ln, enc)
                named = (rel, sec, key.lower()) in EXCEPTIONS
                limit = FIXED_LIMIT if (named and fixed) else LIMIT
                if nb > longest[0] and not named:
                    longest = (nb, "%s [%s] %s" % (rel, sec, key))
                if nb > limit:
                    bad += 1
                    why = "named exception, but this build has no buffer fix (--fixed)" if named and not fixed else "over the limit"
                    print("(%s [%s] %s: %d bytes, limit %d: %s)" % (rel, sec, key, nb, limit, why))
    if files == 0:
        print("(no INI files under %s: wrong client folder?)" % root); print("INI-VALUES-TOO-LONG: no files checked"); return 1
    if bad:
        print("INI-VALUES-TOO-LONG: %d value(s) in %d INI files" % (bad, files)); return 1
    print("INI-VALUES-OK: %d INI files; longest ordinary value %d bytes (%s)%s" % (
        files, longest[0], longest[1], "; named exceptions allowed up to %d" % FIXED_LIMIT if fixed else ""))
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
