#!/usr/bin/env python3
"""RANK-DISPLAY client patch: lets the server's /rank command cap the armour / weapon rank effect a player shows.
Usage: rank_display_patch.py IN.exe OUT.exe      a clean exe or one with version 1 (clients 1.5.2 to 1.5.40) -> version 2; idempotent
       rank_display_patch.py --check FILE.exe     says which version is in; exit code 0 only for version 2
Stubs: patches/rank_display.bin (assembled from rank_display.s) at VA 0x9C3500 (.rdata slack, section is executable; the GWX1
decoder stub sits at 0x9C3270, other stubs at 0x9C3300-0x9C341f, the skill bar's from 0x9C3680). Version 2 (client 1.5.41) keeps
the caps in 8 new bytes at the end of the player object; version 1 kept them in the title text, which the client wipes."""
import os, sys
HERE = os.path.dirname(os.path.abspath(__file__))
rd = lambda n: open(os.path.join(HERE, "..", "patches", n), "rb").read()
STUBS, V1 = rd("rank_display.bin"), rd("rank_display_v1.bin")
CAVE, END = 0x9C3500, 0x9C3680
OFF = {"wpn": 0x00, "arm": 0x60, "ttl": 0xC0, "miss": 0xE0, "new": 0x16D}
HOOKS = [  # (va, original bytes, stub, since version)
    (0x4A7168, bytes.fromhex("8be833ff8d642400"), "wpn", 1),          # mov ebp,eax; xor edi,edi; lea esp,[esp]
    (0x4A7615, bytes.fromhex("33ffeb078da42400000000"), "arm", 1),  # xor edi,edi; jmp +7; lea esp,[esp] (7)
    (0x4ECCD9, bytes.fromhex("8b475089869c090000"), "ttl", 1),  # mov eax,[edi+0x50]; mov [esi+0x99c],eax
    (0x4ECCC0, bytes.fromhex("0f84cffcffff"), "miss", 1),  # je 0x4ec995 (player not found) -> je miss
    (0x4A6BB9, bytes.fromhex("d9055c169600"), "new", 2),  # fld [0x96165c], end of the player's creation
]
SIZE = (0x4A6B63, bytes.fromhex("68683a0200"), bytes.fromhex("68703a0200"))  # push 0x23a68 -> 0x23a70: the only allocation of a player

def hooked(va, orig, stub):
    if orig[0] == 0x0F: return orig[:2] + (CAVE + OFF[stub] - va - 6).to_bytes(4, "little", signed=True)
    return b"\xe9" + (CAVE + OFF[stub] - va - 5).to_bytes(4, "little", signed=True) + b"\x90" * (len(orig) - 5)

def parts(version):
    """[(va, bytes)] exactly as a clean exe (0), version 1 or version 2 has them"""
    body = {0: b"", 1: V1, 2: STUBS}[version]
    r = [(CAVE, body + bytes(END - CAVE - len(body))), (SIZE[0], SIZE[2] if version == 2 else SIZE[1])]
    return r + [(va, hooked(va, o, s) if 0 < since <= version else o) for va, o, s, since in HOOKS]

def version(d):  # .text and .rdata have file offset == RVA in this exe
    for v in (2, 1, 0):
        if all(d[va - 0x400000:va - 0x400000 + len(b)] == b for va, b in parts(v)): return v
    sys.exit("rank_display: unexpected bytes, neither clean nor version 1 or 2")

def main(src, dst):
    d = bytearray(open(src, "rb").read()); v = version(d)
    for va, b in parts(2): d[va - 0x400000:va - 0x400000 + len(b)] = b
    assert version(d) == 2; open(dst, "wb").write(d)
    print("already patched" if v == 2 else f"patched (was {'clean' if v == 0 else 'version 1'})", dst)

if __name__ == "__main__":
    if sys.argv[1] == "--check":
        v = version(open(sys.argv[2], "rb").read()); print(sys.argv[2] + ": rank display version %d" % v); sys.exit(v != 2)
    main(sys.argv[1], sys.argv[2])
