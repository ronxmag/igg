#!/usr/bin/env python3
"""Point a GodsWar game client at your server: sets [SERVER] IP and PORT in the client's config.ini.

    python3 tools/point-client.py "C:/Games/GodsWar/Client" 203.0.113.5          (port 6999)
    python3 tools/point-client.py ~/GodsWar/Client 192.168.1.20 --port 6999

IP is the address setup.sh printed ("Players connect to"); PORT its login port. A backup config.ini.before-point
is kept the first time. Players who use your launcher do not need this: the launcher's client comes from you.
"""
import argparse, os, re, shutil, sys


def main():
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("client", help="the client folder (the one holding GodsWar.exe and config.ini)")
    ap.add_argument("ip", help="your server's address (IPv4, e.g. 203.0.113.5)")
    ap.add_argument("--port", default="6999", help="login port (default 6999)")
    a = ap.parse_args()
    if not re.fullmatch(r"(\d{1,3}\.){3}\d{1,3}", a.ip):
        sys.exit("Use the server's IPv4 address (four numbers with dots): the game client cannot use a name.")
    if not a.port.isdigit():
        sys.exit("The port is a number, e.g. 6999.")
    ini = os.path.join(os.path.expanduser(a.client), "config.ini")
    if not os.path.isfile(ini):
        sys.exit(f"No config.ini in {a.client}: pick the folder that holds GodsWar.exe.")
    raw = open(ini, "rb").read()
    nl = "\r\n" if b"\r\n" in raw else "\n"
    lines = raw.decode("latin-1").splitlines()
    out, section, done = [], "", set()
    for line in lines:
        m = re.match(r"\s*\[([^\]]+)\]", line)
        if m:
            if section.upper() == "SERVER":
                for k, v in (("PORT", a.port), ("IP", a.ip)):
                    if k not in done:
                        out.append(f"{k}={v}")
                        done.add(k)
            section = m.group(1)
        elif section.upper() == "SERVER":
            k = line.split("=", 1)[0].strip().upper()
            if k in ("IP", "PORT"):
                line = f"{k}={a.ip if k == 'IP' else a.port}"
                done.add(k)
        out.append(line)
    if section.upper() == "SERVER":
        out += [f"{k}={v}" for k, v in (("PORT", a.port), ("IP", a.ip)) if k not in done]
        done |= {"IP", "PORT"}
    if "IP" not in done:  # no [SERVER] section at all
        out = ["[SERVER]", f"PORT={a.port}", f"IP={a.ip}", ""] + out
    if not os.path.exists(ini + ".before-point"):
        shutil.copy2(ini, ini + ".before-point")
    open(ini, "wb").write((nl.join(out) + nl).encode("latin-1"))
    print(f"Done: {ini} now connects to {a.ip}:{a.port}")


if __name__ == "__main__":
    main()
