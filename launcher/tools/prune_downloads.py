#!/usr/bin/env python3
"""Download retention for /var/www/gwdownloads/files (RETENTION, 17 Dec 2026: 19 GB of old client zips, disk 79%).

Runs ON THE VPS (publish_downloads.sh pipes it over ssh after the new manifest is installed):

    ssh vps 'sudo -n python3 -I - [--apply]' < tools/prune_downloads.py

Dry run by default: prints what it would remove. --apply removes.

Rules, per channel (Mac client zip, Windows client zip, Native app zip, Mac launcher, Windows launcher):
  * keep the version the live signed manifest.json names (current), every newer one (staged, not yet live) and the
    previous one (--keep 2 = current + 1 older);
  * never remove a file whose name appears in the live manifest, in the player site (downloads/files/<name> anywhere
    under /opt/gwsignup: app, templates, static) or in the gwupdate channel (/var/www/gwupdates/**/*.json);
  * never remove a file that does not match a channel pattern (GodsWar-Launcher-mac.zip, GodsWar-Launcher-windows.exe and
    anything else unknown stay);
  * a channel is left alone if the manifest cannot be read, lacks that channel, or its current file is missing;
  * with --apply, a file some process has open (lsof) is skipped.
Launchers fetch only the URLs in the signed manifest (launcher.go Download), so files the manifest no longer names are
reached only by a download that started before the switch; keeping the previous release covers that.
"""
import argparse
import json
import os
import re
import subprocess
import sys
from pathlib import Path

VER = r"(\d+(?:\.\d+)*)"
CHANNELS = [  # (name, filename pattern, manifest path)
    ("mac client", re.compile(rf"^GodsWar-mac-{VER}\.zip$"), ("client", "mac")),
    ("windows client", re.compile(rf"^GodsWar-windows-{VER}\.zip$"), ("client", "windows")),
    ("native mac", re.compile(rf"^GodsWar-Native-mac-{VER}\.zip$"), ("native", "mac")),
    ("mac launcher", re.compile(rf"^gwlauncher-mac-{VER}$"), ("launcher", "mac")),
    ("windows launcher", re.compile(rf"^gwlauncher-windows-{VER}\.exe$"), ("launcher", "windows")),
]
REF_RE = re.compile(r"downloads/files/([A-Za-z0-9._+-]+)")
TEXT_SUFFIXES = {".html", ".htm", ".py", ".js", ".json", ".txt", ".md", ".css", ".xml", ".toml", ".conf", ".j2"}


def vkey(v):
    return tuple(int(x) for x in v.split("."))


def manifest_names(doc):
    """Basenames of every "url" value anywhere in the manifest."""
    out = set()
    if isinstance(doc, dict):
        for k, v in doc.items():
            if k == "url" and isinstance(v, str):
                out.add(v.rstrip("/").rsplit("/", 1)[-1])
            else:
                out |= manifest_names(v)
    elif isinstance(doc, list):
        for v in doc:
            out |= manifest_names(v)
    return out


def referenced_names(roots, suffixes=TEXT_SUFFIXES, max_bytes=8 << 20):
    """downloads/files/<name> references in text files under the given folders (player site, update channel)."""
    out = {}
    for root in roots:
        root = Path(root)
        if not root.is_dir():
            continue
        for dirpath, _dirs, files in os.walk(root):
            for f in files:
                p = Path(dirpath, f)
                if p.suffix.lower() not in suffixes:
                    continue
                try:
                    if p.stat().st_size > max_bytes:
                        continue
                    text = p.read_text(errors="replace")
                except OSError:
                    continue
                for m in REF_RE.finditer(text):
                    out.setdefault(m.group(1), str(p))
    return out


def plan(files, manifest, protected, keep=2):
    """files: {name: size}. manifest: parsed dict or None. protected: {name: reason}.
    Returns (remove [(name, size, channel)], notes [str]). Pure: no file access."""
    if keep < 2:
        raise SystemExit("refused: --keep must be at least 2 (current + previous)")
    remove, notes = [], []
    for chan, rx, path in CHANNELS:
        versions = {}
        for n in files:
            m = rx.match(n)
            if m:
                versions.setdefault(vkey(m.group(1)), []).append(n)
        if not versions:
            continue
        entry = manifest
        for k in path:
            entry = entry.get(k) if isinstance(entry, dict) else None
        cur_name = entry.get("url", "").rsplit("/", 1)[-1] if isinstance(entry, dict) else ""
        cm = rx.match(cur_name)
        if not cm or cur_name not in files:
            notes.append(f"{chan}: left alone (manifest names {cur_name or 'nothing'!r}"
                         f"{'' if cur_name in files else ', not on disk'})")
            continue
        cur = vkey(cm.group(1))
        older = sorted((v for v in versions if v < cur), reverse=True)
        keep_set = {v for v in versions if v >= cur} | set(older[:keep - 1])
        kept = sorted(n for v in keep_set for n in versions[v])
        notes.append(f"{chan}: current {cm.group(1)}; keeping {', '.join(kept)}")
        for v in sorted(versions):
            if v in keep_set:
                continue
            for n in versions[v]:
                if n in protected:
                    notes.append(f"{chan}: keeping {n} ({protected[n]})")
                else:
                    remove.append((n, files[n], chan))
    return remove, notes


def open_by_process(path):
    r = subprocess.run(["lsof", "-t", "--", str(path)], capture_output=True, text=True)
    return r.returncode == 0 and r.stdout.strip() != ""


def main(argv=None):
    a = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    a.add_argument("--files", default="/var/www/gwdownloads/files")
    a.add_argument("--manifest", default="/var/www/gwdownloads/manifest.json")
    a.add_argument("--site", action="append", default=None, help="folder scanned for downloads/files/<name> links")
    a.add_argument("--channel", default="/var/www/gwupdates")
    a.add_argument("--keep", type=int, default=2)
    a.add_argument("--apply", action="store_true")
    a = a.parse_args(argv)
    files_dir = Path(a.files)
    files = {p.name: p.stat().st_size for p in files_dir.iterdir() if p.is_file() and not p.is_symlink()}
    try:
        manifest = json.loads(Path(a.manifest).read_text())
    except (OSError, ValueError) as e:
        print(f"download retention: manifest unreadable ({e}); nothing removed")
        return 0
    protected = {n: "named by the live manifest" for n in manifest_names(manifest)}
    for n, src in referenced_names(a.site or ["/opt/gwsignup"]).items():
        protected.setdefault(n, f"linked from {src}")
    for n, src in referenced_names([a.channel], suffixes={".json"}).items():
        protected.setdefault(n, f"named by the update channel {src}")
    remove, notes = plan(files, manifest, protected, a.keep)
    for line in notes:
        print("download retention:", line)
    verb = "removed" if a.apply else "would remove"
    done = 0
    for n, size, chan in remove:
        p = files_dir / n
        if a.apply:
            if open_by_process(p):
                print(f"download retention: skipped {p} (open by a process)")
                continue
            p.unlink()
        done += size
        print(f"download retention: {verb} {p} ({size / 1e6:.0f} MB, {chan})")
    print(f"download retention: {verb} {done / 1e9:.2f} GB" + ("" if a.apply else " (dry run; --apply removes)"))
    return 0


if __name__ == "__main__":
    sys.exit(main())
