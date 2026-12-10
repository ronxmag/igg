#!/usr/bin/env python3
"""Read the game server's source -> data/npc_functions.json: which NPC runs which function in CODE.

Most of what an NPC does is not in the database. The server decides it in C#:
  * scripted dialogues   Game/ScriptedNpcDialogueCatalog.Routing.cs  npc key -> one dialogue per client function number
  * capital services     Domain/World/Content/CapitalNpcServiceProtocol.cs TryResolve  npc key -> shop / service kind
  * world teleporters    Domain/World/Content/TransporterProtocol.cs  the compiled teleporter buttons
  * a few one-off NPCs   (OTHER below) each pinned to the file that names it
The dialogue routes in the database (npc_dialogue_bindings), quests, greetings, shop and teleporter overrides are read
by the editor at run time (modules/_hub_npc.py); only the code half is baked here, because the VPS editor has no
server source. Rebuild after a server change that adds or moves an NPC function:

  python3 -I build_npc_functions.py [SERVER_SRC]    (default: ../server/src/Godswar.Server)

tests/test_hub_npc_unit.py re-parses the source and fails when this file is stale.
Keys only: TryResolve also checks the interaction id (+-1); the editor matches by npc key, which is the same in practice.
"""
import json
import os
import re
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
DEFAULT_SRC = os.path.join(os.path.dirname(HERE), "server", "src", "Godswar.Server")
OUT = os.path.join(HERE, "data", "npc_functions.json")
# How each server switch applies, from the B10 catalogue (Mac only; optional: without it the file keeps its old values).
B10 = os.path.join(os.path.dirname(os.path.dirname(HERE)), "Development", "admin-requests-2026-12-08", "B10-catalogue.json")

ROUTING = "Game/ScriptedNpcDialogueCatalog.Routing.cs"
CAPITAL = "Domain/World/Content/CapitalNpcServiceProtocol.cs"
TRANSPORTER = "Domain/World/Content/TransporterProtocol.cs"

# Server switches (server_rates rows, live) that turn a scripted function or a service on or off or set its price.
# Keyed by dialogue name or service kind. Checked against the server source by the unit test (each key must appear
# in the file of its rate).
SWITCHES = {
    "ApothecaryDialogue": ["npc.apothecary"],
    "BGoldTraderDialogue": ["npc.bgold_trader", "npc.bgold_trader_amount"],
    "CadianGeneralDialogue": ["npc.cadian_plates", "npc.cadian_plate_exp"],
    "ClassShifterDialogue": ["npc.class_change", "npc.class_change_free_level", "npc.class_change_refresh",
                             "npc.class_shift_equipment"],
    "FactionChangerDialogue": ["npc.faction_change_teleport"],
    "PlasticSurgeonDialogue": ["npc.gender_change_teleport"],
    "FortuneTellerDialogue": ["npc.fortune_teller", "npc.fortune_teller_gold"],
    "KelsisDialogue": ["npc.kelsis_contest"],
    "RichManEnvoyDialogue": ["npc.lottery", "npc.lottery_prize_gold"],
    "WeddingPriestDialogue": ["npc.marriage", "npc.marriage_booking_gold", "npc.marriage_engage_silver", "npc.marriage_necklace"],
    "CupidDialogue": ["npc.cupid_necklace_gold", "npc.marriage"],
    "MountFeederDialogue": ["npc.mount_feeder"],
    "MysteryMerchantDialogue": ["npc.mystery_merchant"],
    "PersonalHelperDialogue": ["npc.personal_helper"],
    "SacredSealerDialogue": ["npc.sacred_sealer"],
    "TitleIdentificationDialogue": ["npc.title_expert"],
    "TitleRewardDialogue": ["npc.title_rewards"],
    "WarSupplierDialogue": ["npc.war_supplier_buyback"],
    "HolyStoneRedeemerDialogue": ["npc.holy_stone_refund"],
    "ParcelClerkDialogue": ["mail.parcel_clerk", "mail.attachments"],
    "TroyEventAwarderDialogue": ["troy.awards"],
    "TrojanWarCoordinatorDialogue": ["troy.coordinator", "troy.entry"],
    "ExchangeMentor": ["npc.reputation_exchange"],
    "SacredSealer": ["npc.sacred_sealer"],
    "HolyStoneRedeemer": ["npc.holy_stone_refund"],
    "PrizeChest": ["mail.postman_prize_chest"],
}

# One-off NPCs whose function lives in its own file. (keys, label, what, file); the unit test checks every key still
# appears in its file.
OTHER = [
    (["Athens_049", "Sparta_049"], "Guild registrar", "Creates guilds (the client opens its own guild window).",
     "Game/GameClientHandler.NpcDialogOpen.cs"),
    (["Athens_038", "Sparta_039", "Athens_050", "Sparta_050", "Athens_051", "Sparta_051"], "Guild welfare",
     "Guild welfare and guild services.", "Game/GameClientHandler.GuildWelfare.cs"),
    (["Athens_057", "Sparta_057"], "Village leader", "Replaces lost portal and riding skill books.",
     "Application/Villagers/VillagersRules.cs"),
    (["Athens_018", "Sparta_018"], "Postman prize chest", "Opens the Prize Chest from the Postman.",
     "Application/Npc/PostmanPrizeChest.cs"),
    (["Athens_113", "Sparta_113", "Athens_114", "Sparta_114"], "Zeus gift event", "The two ends of the Zeus gift event.",
     "Game/GameClientHandler.NpcDialogOpen.cs"),
    (["Athens_056", "Sparta_056"], "Battlefield teleporter", "Sends players to the battlefields when they are open.",
     "Domain/World/Content/BattlefieldTransporterProtocol.cs"),
    (["Athens_060", "Sparta_060"], "Instance caller", "Entry to Atlantis, Wonderland, the harbour and the training grounds.",
     "Domain/World/Content/InstanceCallerProtocol.cs"),
    (["Athens_088", "Sparta_088"], "Pet manager", "Pet services.", "Domain/World/Content/PetManagerProtocol.cs"),
    (["Athens_055", "Sparta_055"], "Faction crier", "Faction announcements.", "Domain/World/Content/FactionCrierProtocol.cs"),
    (["Athens_072", "Sparta_072"], "Event teleporter", "Cursed Land, Hera's Labyrinth and Troy entries.",
     "Domain/World/Content/CursedLandTransportProtocol.cs"),
    (["Fane_001", "Fane_002", "Fane_017"], "Wonderland transport", "Moves players around Wonderland.",
     "Domain/World/Content/WonderlandTransportProtocol.cs"),
    (["Execrativelys3_014"], "Cursed Land return", "Takes players home from the Cursed Land.",
     "Domain/World/Content/CursedLandTransportProtocol.cs"),
    (["Parnassus_003", "Parnassus_004"], "Parnassus return", "Takes players back to their capital from Parnassus.",
     "Domain/World/Content/ParnassusProtocol.cs"),
    (["Execrativelys_017"], "Hercules trial teleporter", "Entry to the Hercules trial.",
     "Application/WorldInstances/HerculesTrialPolicy.cs"),
    (["Argolis_All_010"], "Titan ferry", "The boatman to the Isles of the Titans.",
     "Application/WorldInstances/TitanFerryPolicy.cs"),
    (["Lelantine_Farm_005"], "Wonderland exit", "The last exit out of Wonderland.", "Game/WonderlandTraversalPolicy.cs"),
    (["Arena_001", "Arena_002", "Arena_003", "Arena_004", "Arena_005", "Arena_006"], "Duel Arena",
     "Duel Arena vendor, doors, teleporters, physician and air drop.", "Domain/World/Content/DuelArenaCapturedLayout.cs"),
]

NAMES = {   # nicer words than the split class name
    "BGoldTrader": "B-Gold trader", "RichManEnvoy": "Lottery (Rich Man Envoy)", "PlasticSurgeon": "Gender change",
    "TitleIdentification": "Title expert: grant titles", "TitleReward": "Title expert: title rewards",
    "HolyStoneRedeemer": "Holy stone redeemer", "IggAnniversaryEnvoy": "Anniversary envoy",
    "ProfessionMentor": "Life skills (profession mentor)", "RandomQuestManager": "Random quests",
    "BindingGoldShop": "B-Gold shop", "BoundGoldVendor": "Gold shop", "PointExchanger": "Point exchanger",
    "PrizeChest": "Prize chest", "LevelSealer": "Level sealer", "ExchangeMentor": "Reputation exchange",
    "TeachingManager": "Teaching manager", "Mall": "Item mall",
}


# The routing table's "when" guards in plain words (the editor shows these; class names stay out of the page).
WHEN = [
    (r"KelsisContestOn", "only while the Kelsis contest switch is on"),
    (r"HolyStoneRedeemerPagesOn", "only while the redeemer's three pages are switched on"),
    (r"ParcelClerk\.On", "only while the Parcel Clerk switch is on"),
    (r"AwardsOn", "only while Troy awards are switched on"),
    (r"CursedEnvoyEnabled", "only while the Pan Cursed Zone envoy event is on (server start setting)"),
    (r"EnvoyEnabled", "only while the Pan envoy event is on (server start setting)"),
    (r"TrainerNumber", "event fitness trainers 1-5, only while their event is on"),
    (r"RelicNumber", "event Ancient Relics, only while their event is on"),
]


def plain_when(cond):
    if not cond:
        return None
    for rx, text in WHEN:
        if re.search(rx, cond):
            return text
    return "only while its event or switch is on"


def words(name):
    base = re.sub(r"Dialogues?$", "", name)
    if base in NAMES:
        return NAMES[base]
    base = re.sub(r"^(Athens|Sparta)(?=[A-Z])", lambda m: m.group(1) + " ", base)
    s = re.sub(r"(?<=[a-z])(?=[A-Z])", " ", base)
    return s[:1] + s[1:].lower()


def strip_comments(src):
    return re.sub(r"//[^\n]*", "", src)


def consts(root):
    """const string / const int values across the source, by short name and by Class.Name (for keys and numbers
    written as names). A short name used by two classes keeps only its qualified forms."""
    strings, ints, seen = {}, {}, {}
    for dp, _, fs in os.walk(root):
        for f in sorted(fs):
            if not f.endswith(".cs"):
                continue
            src = strip_comments(open(os.path.join(dp, f), encoding="utf-8", errors="replace").read())
            classes = [(m.start(), m.group(1)) for m in re.finditer(r"\b(?:class|struct|record)\s+(\w+)", src)]
            for m in re.finditer(r"const (string|int|short|uint|ushort|byte) (\w+) = (\"[^\"]*\"|-?[\d_]+)u?;", src):
                kind, name, raw = m.groups()
                cls = next((c for pos, c in reversed(classes) if pos < m.start()), "")
                val = raw[1:-1] if kind == "string" else int(raw.replace("_", ""))
                table = strings if kind == "string" else ints
                table[cls + "." + name] = val
                if name in seen and seen[name] != val:
                    table.pop(name, None)
                    seen[name] = object()
                elif name not in seen:
                    seen[name] = val
                    table[name] = val
    return strings, ints


def resolve(table, name):
    """X, Class.X or Namespace.Class.X -> the value (qualified first)."""
    parts = name.split(".")
    if len(parts) >= 2 and ".".join(parts[-2:]) in table:
        return table[".".join(parts[-2:])]
    return table.get(parts[-1])


def split_top(body):
    """Split at commas outside brackets/parentheses."""
    out, depth, cur = [], 0, []
    for ch in body:
        if ch in "([{":
            depth += 1
        elif ch in ")]}":
            depth -= 1
        if ch == "," and depth == 0:
            out.append("".join(cur))
            cur = []
        else:
            cur.append(ch)
    if "".join(cur).strip():
        out.append("".join(cur))
    return [x.strip() for x in out if x.strip()]


def function_numbers(root, ints):
    fn = {}
    for sub in ("Game", "Application"):
        for dp, _, fs in os.walk(os.path.join(root, sub)):
            for f in fs:
                if not f.endswith(".cs"):
                    continue
                src = strip_comments(open(os.path.join(dp, f), encoding="utf-8").read())
                for m in re.finditer(r"ScriptedNpcDialogue (\w+Dialogue) = new\(\s*FunctionNumber:\s*([\w.]+)"
                                     r"(?:,\s*OpeningMenu:\s*\[([^\]]*)\])?", src):
                    num = m.group(2)
                    num = int(num) if num.isdigit() else resolve(ints, num)
                    menu = []
                    for t in re.findall(r"[\w.]+", m.group(3) or ""):
                        v = int(t) if t.isdigit() else resolve(ints, t)
                        if isinstance(v, int):
                            menu.append(v)
                    fn[m.group(1)] = {"fn": num if isinstance(num, int) else None, "menu": menu}
    return fn


def parse_routing(root, strings, ints):
    src = strip_comments(open(os.path.join(root, ROUTING), encoding="utf-8").read())
    body = src[src.index("npc.NpcKey switch"):]
    body = body[body.index("{") + 1:body.index("};")]
    fns = function_numbers(root, ints)
    by_key, rules = {}, []
    for arm in split_top(body):
        if "=>" not in arm:
            continue
        pat, expr = arm.split("=>", 1)
        if expr.strip() == "null":
            continue
        cond = None
        if " when " in " " + pat:
            pat, cond = re.split(r"\bwhen\b", pat, maxsplit=1)
            cond = plain_when(" ".join(cond.split()))
        keys = re.findall(r"\"([A-Za-z0-9_]+)\"", pat)
        for name in re.findall(r"[\w.]+NpcKey\b", pat):
            v = resolve(strings, name)
            if v:
                keys.append(v)
        dialogues = re.findall(r"\b(\w+Dialogues?)\b", expr)
        entries = []
        for d in dialogues:
            info = fns.get(d) or {}
            entries.append({"dialogue": d, "name": words(d), "fn": info.get("fn"), "menu": info.get("menu") or [],
                            "only_while": cond})
        if not keys:
            rules.append({"rule": cond, "functions": entries})
            continue
        for k in keys:
            have = by_key.setdefault(k, [])
            for e in entries:
                if not any(x["dialogue"] == e["dialogue"] for x in have):
                    have.append(e)
                elif e["only_while"] is None:     # an unconditional arm wins over a gated one for the same dialogue
                    for x in have:
                        if x["dialogue"] == e["dialogue"]:
                            x["only_while"] = None
    return by_key, rules


def parse_capital(root):
    src = strip_comments(open(os.path.join(root, CAPITAL), encoding="utf-8").read())
    body = src[src.index("var resolved = (npcKey, interactionId) switch"):]
    body = body[body.index("{") + 1:body.index("};")]
    out = {}
    for arm in split_top(body):
        if "=>" not in arm:
            continue
        pat, expr = arm.split("=>", 1)
        m = re.search(r"CapitalNpcServiceKind\.(\w+)", expr)
        if not m:
            continue
        for k in re.findall(r"\(\"([A-Za-z0-9_]+)\",", pat):
            out[k] = m.group(1)
    shops = re.search(r"IsShop\(CapitalNpcServiceKind service\) =>(.*?);", src, re.S).group(1)
    return out, sorted(set(re.findall(r"CapitalNpcServiceKind\.(\w+)", shops)))


def parse_transporters(root, ints):
    src = strip_comments(open(os.path.join(root, TRANSPORTER), encoding="utf-8").read())
    out = {}
    for m in re.finditer(r"new\(\"(\w+)\",\s*\w+,\s*(\w+),\s*(\w+),\s*(\w+),\s*(\w+),\s*(\w+),\s*\w+,\s*\"([^\"]*)\"\)", src):
        key, src_map, sub, target, _anchor, level, name = m.groups()
        val = lambda t: int(t) if t.lstrip("-").isdigit() else resolve(ints, t)
        out.setdefault(key, []).append({"sub": val(sub), "target_map": val(target), "level": val(level), "name": name,
                                         "source_map": val(src_map)})
    return out


def switch_applies(keys):
    """rate key -> B10 'applies' ('Live', 'Client publish' ...) for the switches above; {} without the catalogue."""
    try:
        rows = json.load(open(B10, encoding="utf-8"))
    except (OSError, ValueError):
        try:
            return json.load(open(OUT, encoding="utf-8")).get("switch_applies") or {}
        except (OSError, ValueError):
            return {}
    by = {r.get("key"): r.get("applies") for r in rows if isinstance(r, dict)}
    return {k: by[k] for k in sorted(keys) if by.get(k)}


def build(root):
    strings, ints = consts(root)
    scripted, rules = parse_routing(root, strings, ints)
    services, shop_kinds = parse_capital(root)
    for k, e in scripted.items():
        for x in e:
            x["switches"] = SWITCHES.get(x["dialogue"], [])
    for r in rules:
        for x in r["functions"]:
            x["switches"] = SWITCHES.get(x["dialogue"], [])
    return {
        "source": "server/src/Godswar.Server",
        "scripted": dict(sorted(scripted.items())),
        "scripted_rules": rules,
        "services": dict(sorted(services.items())),
        "service_names": {k: words(k) for k in sorted(set(services.values()))},
        "shop_kinds": shop_kinds,
        "service_switches": {k: v for k, v in SWITCHES.items() if not k.endswith("Dialogue")},
        "transporters": parse_transporters(root, ints),
        "other": [{"keys": k, "name": n, "what": w, "file": f} for k, n, w, f in OTHER],
        "switch_applies": switch_applies({k for v in SWITCHES.values() for k in v}),
    }


def main():
    root = sys.argv[1] if len(sys.argv) > 1 else DEFAULT_SRC
    doc = build(root)
    os.makedirs(os.path.dirname(OUT), exist_ok=True)
    with open(OUT, "w", encoding="utf-8") as f:
        json.dump(doc, f, ensure_ascii=False, indent=1, sort_keys=True)
        f.write("\n")
    print("%s: %d scripted NPCs, %d rule-based, %d service NPCs, %d teleporters, %d one-off groups" % (
        OUT, len(doc["scripted"]), len(doc["scripted_rules"]), len(doc["services"]), len(doc["transporters"]), len(doc["other"])))


if __name__ == "__main__":
    main()
