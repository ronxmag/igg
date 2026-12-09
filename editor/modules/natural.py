"""modules/natural.py - read-only report: what on a character could not come from normal play. Backend for static/modules/natural.js.

The writing pages keep their own limits. This one looks at a whole character at once and changes nothing, so a GM's
deliberate edit shows up here without being refused anywhere. Every rule names where its number comes from.
Severity "impossible": the server or client cannot produce or show it. "unnatural": it works, but play can't reach it.

B7 (the admin 8 Dec 2026): every finding carries what to do about it, for static/modules/natural.js:
  * "fix": {api, body, label, confirm?}: a button that POSTs to an EXISTING route of the right editor (legality/fix,
    pets/pet/<cid>/edit, skills/talents|skills|base, character/save), so every check, change record and Undo still applies;
  * "fixes": extra buttons (e.g. Remove an item), same shape;
  * "open": {href, label}: the right editor page with the character (and the pet / tab) selected.
Item findings come from modules/legality.item_findings (the same rules, so its fix route accepts them unchanged).
"""
from . import character, common, inventory, skills, _attribute_families as AF
from .common import Bad

M = common.module("natural", "Natural check", icon={"sprite": 684}, order=27, status="ready",
                  description="Read-only. Finds levels, skills, gear and pets on a character that normal play could not produce.")

REPORT_MAX = 200
PET_LEVEL_MAX = 120                 # PetManagerPlanner.MaximumPetLevel
PET_EXP_MAX = 252947820             # PetExperienceCatalog.TotalExperienceToMaximumLevel
TALENT_RANK_MAX = 100               # Q20 client exe cap (AUTONOMOUS-QUEUE item 4)
HOLY_LEVEL_MAX = 10                 # HolyStoneUpgradePolicy.MaximumLevel
SOCKETS_MAX = inventory.CLIENT_SOCKETS
SERVER_GRANTED = ("starter", "faction-starter", "mount-compatibility")   # character_skills.source: the server adds these at creation
NOT_CHECKED = [
    "Total talent points: the game has no fixed formula for what play earns, so they are not checked.",
    "A talent's required total rank: how the server counts it was not confirmed.",
    "Money, gold and other currencies: there is no natural maximum.",
    "Pet savvy and growth beyond the server's own start-up checks.",
    "Calculated combat stats: these come from the running server (Character page, Stats).",
]


def _attr_name(a):
    """B21: 'Damage Absorbed (attribute 104)' instead of 'attribute 104'."""
    try:
        n = common.CATALOG.name("appendattr", int(a))
    except Exception:      # noqa: BLE001 - an id the client does not know
        n = None
    return "%s (attribute %s)" % (n, a) if n and not str(n).startswith("#") else "Unknown attribute %s" % a


def _f(out, severity, rule, where, message, fix=None, open_=None, fixes=None, **extra):
    f = {"severity": severity, "rule": rule, "where": where, "message": message}
    if fix:
        f["fix"] = fix
    if fixes:
        f["fixes"] = fixes
    if open_:
        f["open"] = open_
    f.update(extra)
    out.append(f)
    return f


def _open(page, cid, sub="", label=None, query=""):
    """A link to an editor page with the character selected: #/<page>/<cid>[/<sub>][?query]."""
    return {"href": "#/%s/%s%s%s" % (page, cid, ("/" + sub) if sub else "", ("?" + query) if query else ""),
            "label": label or "Open"}


def _fix(api, body, label, confirm=None):
    d = {"api": api, "body": body, "label": label}
    if confirm:
        d["confirm"] = confirm
    return d


def _base_checks(b, out):
    cid = int(b.get("id") or 0)
    sheet = _open("character", cid, "sheet", "Character sheet")
    level = int(b["fighter_job_lv"])
    if not 1 <= level <= character.LEVEL_CAP:
        _f(out, "impossible", "level", "character", "Level %d is outside 1-%d." % (level, character.LEVEL_CAP), open_=sheet)
    cap = character.exp_next(level, bool(b.get("fighter_level_sealed")))
    exp = int(b["fighter_job_exp"])
    if exp >= cap and level < character.LEVEL_CAP and not b.get("fighter_level_sealed"):
        _f(out, "unnatural", "exp", "character", "EXP %s is at or above the %s that level %d needs; play would have levelled up." % (
            format(exp, ","), format(cap, ","), level),
           fix=_fix("character/save/%d" % cid, {"values": {"fighter_job_exp": cap - 1}, "expected": {"fighter_job_exp": exp},
                                                 "label": "natural check: EXP below the level-up mark"},
                    "Set EXP to %s" % format(cap - 1, ",")), open_=sheet)
    zodiac = int(b["zodiac_level"])
    zod = _open("skills", cid, "zodiac", "Zodiac")
    if not 1 <= zodiac <= len(character.ZODIAC_CAPS):
        _f(out, "impossible", "zodiac", "character", "Zodiac level %d is outside 1-%d." % (zodiac, len(character.ZODIAC_CAPS)), open_=zod)
    elif int(b["zodiac_energy"]) > character.zodiac_cap(zodiac):
        zc = character.zodiac_cap(zodiac)
        _f(out, "unnatural", "zodiac", "character", "Zodiac energy %s is above the %s cap of zodiac level %d." % (
            format(int(b["zodiac_energy"]), ","), format(zc, ","), zodiac),
           fix=_fix("skills/base/%d" % cid, {"values": {"zodiac_energy": zc}, "expected": {"zodiac_energy": int(b["zodiac_energy"])},
                                              "label": "natural check: zodiac energy to the cap"}, "Set energy to %s" % format(zc, ",")),
           open_=zod)


def _forget(cid, s):
    """The Skills page's own 'forget this skill family' write, or None when the skill has no family the route knows."""
    if not s.get("base"):
        return None
    return _fix("skills/skills/%d" % cid, {"set": {s["base"]: None}, "expected": {s["base"]: int(s["id"])}}, "Forget it",
                confirm="Forget %s? The character loses this skill family (it can be learned again from its book)." % s["name"])


def _skill_checks(b, rows, content, out):
    known = {s["id"]: s for s in content["skills"]}
    level, prof, cid = int(b["fighter_job_lv"]), int(b["profession"]), int(b.get("id") or 0)
    camps = skills.book_camps(content)
    page = _open("skills", cid, "skills", "Skills")
    for r in rows:
        s = known.get(int(r["skill_id"]))
        where = "skill %s" % r["skill_id"]
        if s is None:
            _f(out, "impossible", "skill", where, "This skill is not in the server's published list.", open_=page, skill=int(r["skill_id"]))
            continue
        where = "skill %s (%s)" % (s["name"], s["id"])
        # MAXER-SKILLS: a skill no book teaches, or another faction's, is flagged whoever added it
        bad = skills.invalid_skill(s, prof, b.get("camp"), camps)
        if bad and bad[0] in ("skill-retail", "skill-faction"):
            _f(out, "impossible" if bad[0] == "skill-retail" else "unnatural", bad[0], where, bad[1], fix=_forget(cid, s), open_=page,
               skill=int(s["id"]))
            continue
        if r.get("source") in SERVER_GRANTED:
            continue
        if s.get("classes") and prof not in s["classes"]:
            _f(out, "unnatural", "skill-class", where, "This class can't learn it.", fix=_forget(cid, s), open_=page, skill=int(s["id"]))
        if (s.get("minlv") or 1) > level:
            _f(out, "unnatural", "skill-level", where, "Needs level %d; the character is level %d." % (s["minlv"], level),
               fix=_forget(cid, s), open_=page, skill=int(s["id"]))


def _talent_checks(b, rows, content, out):
    known = {t["id"]: t for t in content["talents"]}
    ranks = {int(r["talent_id"]): int(r["rank"]) for r in rows}
    prof, cid = int(b["profession"]), int(b.get("id") or 0)
    page = _open("skills", cid, "talents", "Talents")
    for tid, rank in ranks.items():
        if rank <= 0:
            continue
        t = known.get(tid)
        if t is None:
            _f(out, "impossible", "talent", "talent %d" % tid, "This talent is not in the server's published list.", open_=page, talent=tid)
            continue
        where = "talent %s (%d)" % (t["name"], tid)
        if t["class"] != prof:
            # the Talents route only writes the class's own talents, so this one is a link (the database row needs a GM)
            _f(out, "unnatural", "talent-class", where, "This talent belongs to another class.", open_=page, talent=tid)
        if rank > TALENT_RANK_MAX:
            _f(out, "impossible", "talent-rank", where, "Rank %d is above the client's %d." % (rank, TALENT_RANK_MAX),
               fix=_fix("skills/talents/%d" % cid, {"ranks": {str(tid): TALENT_RANK_MAX}, "expected": {str(tid): rank}},
                        "Set rank %d" % TALENT_RANK_MAX) if t["class"] == prof else None, open_=page, talent=tid)
        if t.get("prefix") and ranks.get(int(t["prefix"]), 0) < int(t.get("prefix_rank") or 0):
            _f(out, "unnatural", "talent-prefix", where, "Needs talent %s at rank %s first." % (t["prefix"], t["prefix_rank"]),
               open_=page, talent=tid)


FIX_TEXT = {"clamp": "Fix", "clamp_sockets": "Keep 4 sockets", "clear_attribute": "Clear the attribute",
            "clear_class_stone": "Clear the class stone"}


def _item_checks(b, rows, meta_of, client_items, attributes, equip_location, out):
    """The Item legality rules (modules/legality.item_findings): the same findings its Fix route accepts."""
    from . import legality as LG          # legality imports this module at the top
    cid = int(b.get("id") or 0)
    inv = _open("inventory", cid, "", "Inventory")
    for f in LG.item_findings(b, rows, meta_of, client_items, attributes):
        pick = {"row": f["row"], "rule": f["rule"]}
        if f.get("index") is not None:
            pick["index"] = f["index"]
        kind = LG._default_fix(f)
        fix = _fix("legality/fix/%d" % cid, {"picks": [dict(pick)]}, FIX_TEXT.get(kind, "Fix")) if kind else None
        extra = []
        if "remove" in f["fixes"]:
            extra.append(_fix("legality/fix/%d" % cid, {"picks": [dict(pick, kind="remove")]}, "Remove",
                              confirm="Remove %s (%s) from the character? Undo is on the change log." % (f["item"], f["where"])))
        _f(out, f["severity"], f["rule"], f["item"], f["message"], fix=fix, fixes=extra, open_=inv,   # where = the item name (maxer
           item_row=f["row"], slot=f["where"])                                                       # merge_findings keys on it)


def _pet_checks(rows, settings, out, cid=None):
    max_rank = float((settings or {}).get("maximum_rank") or 655.35)
    for p in rows:
        if p.get("activity_state") != "owned":
            continue
        where = "pet %s (#%s)" % (p.get("name"), p["id"])
        link = _open("pets", cid, "", "Pet editor", "pet=%s" % p["id"]) if cid is not None else None

        def fix(fields, label):
            if cid is None or p.get("revision") is None:
                return None
            return _fix("pets/pet/%d/edit" % cid, {"pet": int(p["id"]), "revision": int(p["revision"]), "fields": fields,
                                                   "simulate": False}, label)
        if int(p["level"]) > PET_LEVEL_MAX:
            _f(out, "impossible", "pet-level", where, "Level %s is above %d." % (p["level"], PET_LEVEL_MAX),
               fix=fix({"level": PET_LEVEL_MAX}, "Set level %d" % PET_LEVEL_MAX), open_=link, pet=int(p["id"]))
        if int(p["experience"]) > PET_EXP_MAX:
            _f(out, "unnatural", "pet-exp", where, "EXP %s is above the %s total to the top level." % (format(int(p["experience"]), ","), format(PET_EXP_MAX, ",")),
               fix=fix({"experience": PET_EXP_MAX}, "Set EXP to %s" % format(PET_EXP_MAX, ",")), open_=link, pet=int(p["id"]))
        if float(p["rank"]) > max_rank:
            _f(out, "impossible", "pet-rank", where, "Rank %s is above the server's %s." % (p["rank"], max_rank),
               fix=fix({"rank": ("%.2f" % max_rank)}, "Set rank %s" % max_rank), open_=link, pet=int(p["id"]))


def check(rb, d, content):
    """Every finding for one rb.dump() of a character."""
    out = []
    b = d["character_base"][0]
    cat = rb.cat()
    _base_checks(b, out)
    _skill_checks(b, d.get("character_skills") or [], content, out)
    _talent_checks(b, d.get("character_talents") or [], content, out)
    _item_checks(b, d.get("character_items") or [], rb.item_meta, rb.client()["items"], cat["attributes"], inventory.LOC_EQUIP, out)
    cid = int(b.get("id") or 0)
    _pet_checks(d.get("character_pets") or [], cat.get("pet_settings"), out, cid)
    for f in rb.check_character(d, validators={}):
        w = str(f["where"])
        link = (_open("pets", cid, "", "Pet editor") if w.startswith("pet") else
                _open("inventory", cid, "", "Inventory") if ("item" in w or "bag" in w or "slot" in w) else
                _open("character", cid, "diagnostics", "Login check"))
        _f(out, "impossible", "structure", w, f["msg"], open_=link)
    return out


def _summary(rb, d, content):
    b = d["character_base"][0]
    findings = check(rb, d, content)
    return {"id": b["id"], "name": b["name"], "level": b["fighter_job_lv"], "class": common.CLASS_NAMES.get(b["profession"], str(b["profession"])),
            "gm": str(b.get("GM")) == "1", "findings": findings}


@M.get("report")
def report(ctx):
    rb = ctx.need_rb()
    ids = rb.pg.json("(SELECT coalesce(json_agg(id ORDER BY id), '[]') FROM (SELECT id FROM character_base WHERE lifecycle_state = 'active' ORDER BY id LIMIT %d) c)" % REPORT_MAX)
    content = skills.content(ctx)
    return {"characters": [_summary(rb, rb.dump(int(c)), content) for c in ids], "not_checked": NOT_CHECKED}


@M.get(r"character/(\d+)")
def one(ctx, cid):
    rb = ctx.need_rb()
    d = rb.dump(int(cid))
    if not d.get("character_base"):
        raise Bad("no such character")
    return dict(_summary(rb, d, skills.content(ctx)), not_checked=NOT_CHECKED)
