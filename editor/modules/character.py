"""modules/character.py - the "Character" editor: the in-game character window (C) with every stored value editable,
plus the character's ACCOUNT (create, rename, password, e-mail, donator tier, ban, entitlements, characters,
delete). Contract: ../MODULES.md. Owned by the character module (this file, static/modules/character.js/.css).

Where the rules come from (reborn source src/Godswar.Server, commit b85a1244, and schema/write_rules.json):
  * level 1..200 and the EXP each level needs: State/PlayerExperienceCatalog.cs (NextLevelExperience, MaximumLevel).
    EXP must stay below the next level's cost, or the next kill levels the character up (Apply); a sealed level or
    level 200 stores up to the UInt32 ceiling.
  * zodiac level 1..30 and the energy each level can hold: State/ZodiacEnergyCatalog.cs (StorageLimits).
  * talent EXP 0..99 (100 = one point): State/TalentExperienceCatalog.cs.
  * selected title: 0 or a title the character owns (Infrastructure/Characters/PostgresCharacterTitleSelectionStore.cs
    reads character_title_ownership + atlantis_character_title_ownership; Wonderland titles have their own table).
  * map must exist in map_templates; positions are the game's -256..256 world square (Client-RE/origin/MAP-FORMATS.md s.9).
  * pet shed cells must hold the owned pets (PacketBuilder.Pets.cs:160-185).
  * accounts: the reborn registration insert (Infrastructure/Accounts/PostgresAccountStore.cs
    TryCreateAccountWithCredentialAsync) is done by modules/accounts.py (verifier = PBKDF2-SHA256 of the MD5 hex);
    this module adds the client's user-name rule (the 2.51 client scrambles capital letters in a way reborn's
    PacketText.DecodeLoginName does not undo, GodsWar-VPS/signup/README.md), rename, entitlements and deletion.
  * deleting a character the game's way = the server's own compatibility delete
    (State/PostgresGameStore.CharacterLifecycle.cs DeleteCharacterAsync): lifecycle_state 'deleted', restorable for
    30 days in the game's own terms (State/CharacterLifecycleState.cs), account_realm.character_lifecycle_version + 1,
    the accounts mirror for realm 1 (Tempest); refused when the durable lifecycle stream has started for the account.
    Restore mirrors PostgresCharacterLifecycleCommandExecutor.Mutations.cs RestoreCharacterAsync, but at ANY age
    (NODELETE, the admin 26 Nov: nothing deletes a character by itself; restore_until / purge_after are shown, not enforced).
    Only "Delete permanently" (a typed confirm, a full backup, Restore from Deleted completely) removes one for good.
  * deleting an ACCOUNT for good = the same cascade the server's purge uses (DELETE ... ON DELETE CASCADE); refused
    while the account is online and while evidence rows (settlements, claims, guild leadership, sealed pets, titles)
    reference it - those foreign keys are RESTRICT, and evidence is never deleted by the editor.

Every write goes through the framework (ctx.set_character_fields: live through the round-2 server when the character
is online and the server offers the field, else a guarded database write; ctx.rows_write for account rows):
backup first, one guarded transaction, change log, Undo.
"""
import datetime
import json
import os
import re

from . import common
from .common import Bad, Refused, NotFound, Conflict, NameTaken, OnlineRefused, lit, ident

from . import _account_holds as AH       # W4A: soft delete, user-name holds, e-mail verification reset
from . import _account_purge as AP       # W23: delete an account completely + Restore from its backup
from . import _character_identity as CI  # W4A: faction / gender / class change, hair + face, legal limits
from . import _character_base_stats as CBS  # B9: base max HP / MP, their defaults, what adds on top, reset
from . import _character_look3d as LOOK3D  # B8: 3D hair / face preview (client avatar parts)

try:
    from . import accounts as ACC          # the framework's Accounts module: verifier(), create/password/edit/ban
except Exception as _e:                    # noqa: BLE001 - the character sheet works without it
    ACC = None
    ACC_ERROR = str(_e)

M = common.module(
    "character", "Character",
    icon={"sprite": 248},          # catalog-icons.png tile
    order=10,
    status="ready",
    description="The character window (C): level, EXP, HP/MP, Silver/Gold/B-Gold, honour, faith, zodiac, position, title, "
                "plus the account: new accounts, rename, password, donator tier, ban, battle pass, delete.",
    needs_character=True,
)

# ------------------------------------------------------------------ game tables (copied from the reborn source)
LEVEL_CAP = 200                       # PlayerExperienceCatalog.MaximumLevel
UINT32_MAX = 4294967295               # PlayerExperienceCatalog.MaximumStoredExperience
# PlayerExperienceCatalog.NextLevelExperience: entry n-1 = EXP needed to advance from level n
EXP_NEXT = [
    200, 252, 286, 345, 432, 500, 598, 729, 840, 986,
    1170, 1408, 1650, 1904, 2205, 2556, 2923, 3382, 3861, 4400,
    5043, 5754, 6536, 7392, 8370, 9682, 10896, 12299, 13800, 15504,
    17368, 19451, 21708, 24696, 27474, 30566, 33984, 37740, 41785, 46252,
    51968, 57395, 63294, 69747, 76772, 84387, 94004, 103176, 113077, 123802,
    135450, 149996, 163800, 178619, 194720, 212058, 233562, 253932, 275910, 299452,
    328504, 356089, 385560, 417326, 456165, 492936, 532380, 574464, 625926, 674586,
    726500, 781942, 849441, 913120, 981015, 1053322, 1140912, 1223525, 1311420, 1404927,
    1517816, 1624158, 1737075, 1873053, 2001162, 2137002, 2280960, 2453664, 2616333, 2788636,
    2994516, 3188589, 3393792, 3638570, 3869216, 4112724, 4402570, 4675590, 4963456, 5266965,
    5627415, 5966660, 6323850, 6747169, 7145568, 7564650, 8060451, 8526724, 9016735, 9595295,
    10139464, 10780924, 11384130, 12017304, 12762292, 13462848, 14197280, 15060168, 15871473, 16721276,
    17718010, 18654902, 19635504, 20784030, 21863205, 23125429, 24311802, 25551750, 27000288, 28361096,
    29782557, 31440786, 32998056, 34812984, 36517520, 38296098, 40365668, 42309351, 44569086, 46690944,
    48902340, 51470250, 53880988, 56678094, 59303990, 62037400, 65205196, 68178565, 71621260, 74852778,
    78590928, 82099798, 85747200, 89962200, 93917664, 98485050, 102771288, 107222304, 112357074, 117174640,
    122727594, 127937553, 133938450, 139568334, 146048136, 152127219, 158430440, 165678624, 172477318, 180290120,
    187618112, 196033460, 203926272, 212984232, 221479852, 230275548, 240361170, 249818904, 260656928, 270819870,
    282458834, 293372604, 305863752, 317576235, 330973338, 343535256, 357895460, 371360196, 386743341, 401166744,
    416066165, 433077471, 449024084, 467220960, 484278355, 503732229, 521967534, 542754000, 562237703, 584435250,
]
assert len(EXP_NEXT) == LEVEL_CAP
# ZodiacEnergyCatalog.StorageLimits (ConstellationConfig.lua MaxPower1..30): energy a zodiac level can hold
ZODIAC_CAPS = [1000, 3000, 8000, 20000, 28000, 42000, 60000, 80000, 100000, 125000, 150000, 180000, 210000, 245000,
               280000, 315000, 355000, 400000, 445000, 500000, 555000, 610000, 665000, 725000, 785000, 845000, 905000,
               965000, 1025000, 1090000]
TALENT_EXP_PER_POINT = 100            # TalentExperienceCatalog.ExperiencePerPoint
WORLD = 256                           # game x / z run -256..256 (MAP-FORMATS.md s.9)
TEMPEST = 1                           # RealmId.Tempest (the realm with the accounts.character_lifecycle_version mirror)
RESTORE_DAYS, PURGE_DAYS = 30, 7      # CharacterLifecyclePolicy.DefaultRestoreWindow / DefaultPurgeDelay
I32 = 2 ** 31 - 1
# Domain/World/Instances/DynamicDungeonContentMapPolicy.cs: maps only an exact dungeon run can host. A character saved on
# one of them is moved back to its home town at the next login ("[instance] recovered unavailable saved instance").
DUNGEON_MAPS = {200: "Medusa's Island", 204: "Medusa's Island (second map)", 205: "Atlantis portal", 207: "Wonderland",
                208: "Harbour attack (first map)", 209: "Harbour attack (second map)"}
DUNGEON_WHY = ("a dungeon map: only a running dungeon instance can hold a character there, so the server moves the "
               "character back to its home town at the next login (DynamicDungeonContentMapPolicy). Enter it through its NPC in game.")
TIERS = {0: "none", 1: "Kijin Patron", 2: "Oni Patron", 3: "Demon Lord Seed", 4: "True Demon Lord", 5: "Octagram Patron"}
ENTITLEMENTS = {"battle_pass": "Battle pass: the Battle Pass EXP status while it lasts and no daily limit on Holy Suit EXP "
                               "storage (PostgresExperienceBoostStateReader.cs, PostgresHolySuitCommandExecutor.Quota.cs)."}
# The 2.51 client sends a user name through a letter/digit shift reborn undoes only for a-z and 0-9
# (Packets/PacketText.cs DecodeLoginName): capitals and other symbols would not match at login.
GAME_USER_RX = re.compile(r"^[a-z0-9]{4,16}$")
GAME_USER_RULE = "4-16 characters: lower-case letters a-z and digits 0-9 (the game client cannot log in with capitals)"
# Character names: ASCII only (PacketText.ReadFixedAscii / WriteFixedAscii). At most 31 characters: the server writes the
# name into 32-byte packet fields (PacketBuilder.WorldEntry/PlayerWorld/Utilities) and a 32-character name would leave
# no terminating zero for the client. No leading/trailing space: ReadFixedAscii trims, so the client could never send it
# back. The Origin client's own create box takes 8 characters (LoginUI.xml EditName MaxText="8"); longer names work
# but may be cut off in narrow windows - the page warns, it does not refuse.
CHAR_NAME_RX = re.compile(r"^[A-Za-z0-9_\-\.](?:[A-Za-z0-9_\-\. ]{0,29}[A-Za-z0-9_\-\.])?$")
CHAR_NAME_RULE = "1-31 ASCII letters, digits, _ - . or inner spaces"
# CHARNAMES (25 Nov): a NEW name given while restoring follows the game's create screen: 4-8 characters (the edit box
# takes 8, LoginUI.xml EditName MaxText="8"; GodsWar.exe 0x5ed622 refuses under 4 bytes with NameDemand "Name should be
# 4-8 letters"), the same characters as CHAR_NAME_RX, and no ACTIVE character may have it in any case
# (ux_character_base_active_name_ci). Deleted characters never hold a name.
CREATE_NAME_MIN, CREATE_NAME_MAX = 4, 8
CREATE_NAME_RULE = "4-8 ASCII letters, digits, _ - . or inner spaces (the game's create screen)"


def _active_holder(pg, name, exclude=()):
    """The ACTIVE character (any account) whose name equals `name` ignoring case, or None. Deleted characters do not
    count: the live index ux_character_base_active_name_ci covers active rows only. SOFTDEL-NAMES: nor do the characters
    of a soft-deleted account (name_released_at set)."""
    return pg.json("(SELECT json_build_object('id', c.id, 'name', c.name) FROM character_base c WHERE %s "
                   "AND lower(c.name) = lower(%s) AND c.id NOT IN (%s) ORDER BY c.id LIMIT 1)" % (
                       AH.name_held("c"), lit(name), _ids_or_none(exclude)))


def _ids_or_none(ids):
    """An id list for NOT IN (...); -1 when empty (NOT IN (NULL) would match nothing at all)."""
    return ", ".join(str(int(x)) for x in ids) or "-1"


def _new_name_problem(pg, name, exclude=()):
    """(clean name, None) when `name` may be given to a character being restored, else (clean name, why)."""
    s = str(name or "").strip()
    if not CREATE_NAME_MIN <= len(s) <= CREATE_NAME_MAX or not CHAR_NAME_RX.match(s):
        return s, "a new name is %s (got %r)" % (CREATE_NAME_RULE, name)
    hold = _active_holder(pg, s, exclude)
    if hold:
        return s, "the name %s is taken by character #%s %s (names are unique without regard to case)" % (s, hold["id"], hold["name"])
    return s, None


def _suggest_name(pg, base, exclude=(), also=()):
    """The first free name2, name3, ... (cut to fit 8 characters) that no ACTIVE character has in any case and that is not
    in `also` (names already chosen in the same restore)."""
    base = re.sub(r"[^A-Za-z0-9_\-\. ]", "", str(base or "")).strip() or "Hero"
    # every candidate starts with the first 3 characters of base (a 5-digit tail cuts base to 3), so this prefix
    # finds every active name a candidate could clash with
    pre = base[:CREATE_NAME_MAX - 5].rstrip().lower()
    like = pre.replace("\\", "\\\\").replace("%", "\\%").replace("_", "\\_") + "%"
    ex = _ids_or_none(exclude)
    used = set(pg.json("(SELECT coalesce(json_agg(lower(c.name)), '[]') FROM character_base c WHERE %s "
                       "AND lower(c.name) LIKE %s AND c.id NOT IN (%s))" % (AH.name_held("c"), lit(like), ex)) or [])
    used |= {str(x).lower() for x in also}
    for n in range(2, 100000):
        tail = str(n)
        cand = (base[:CREATE_NAME_MAX - len(tail)].rstrip() + tail)
        if len(cand) < CREATE_NAME_MIN:
            cand = (base + "0" * CREATE_NAME_MIN)[:CREATE_NAME_MIN - len(tail)] + tail
        if CHAR_NAME_RX.match(cand) and cand.lower() not in used:
            return cand
    return None
TEXT_COLS = {"name", "gender"}

# character_base columns this page edits: kind, and whether the field is "advanced" (edit_advanced in write_rules)
EDIT = {
    "name": "name", "gender": "gender",
    "fighter_job_lv": "int", "fighter_job_exp": "int", "fighter_level_sealed": "bool",
    "curHP": "int", "curMP": "int", "MaxHP": "int", "MaxMP": "int",
    "Money": "int", "Stone": "int", "BindingGold": "int",
    "medusa_honor_points": "int", "exchange_point": "int", "exchange_medal": "int",
    "SkillPoint": "int", "SkillExp": "int",
    "belief": "int", "zodiac_type": "int", "zodiac_level": "int", "zodiac_energy": "int",
    "Map": "int", "Pos_X": "float", "Pos_Z": "float",
    "hair_style": "int", "face_shap": "int", "pet_shed_capacity": "int", "selected_title_id": "int",
    "consortia_contribute": "int",
    "bag_num": "int",  # BAGS-RETAIL: open bag pages 1-4, applies at next login
}
ADVANCED = {"MaxHP", "MaxMP", "consortia_contribute"}


def exp_next(level, sealed=False):
    """EXP the client bar fills to at this level (PlayerExperienceCatalog.GetClientExperienceMaximum)."""
    level = int(level)
    if sealed or level >= LEVEL_CAP:
        return UINT32_MAX
    return EXP_NEXT[max(1, level) - 1]


def zodiac_cap(level):
    level = int(level)
    return ZODIAC_CAPS[min(30, max(1, level)) - 1]


def _rb(ctx):
    return ctx.need_rb()


def _num(v):
    """Decimal / str from psql JSON -> int or float."""
    if v is None:
        return None
    try:
        f = float(v)
    except (TypeError, ValueError):
        return v
    return int(f) if f.is_integer() and "." not in str(v) else f


# =========================================================================== character sheet
def _base(ctx, cid):
    rb = _rb(ctx)
    r = rb.pg.json("""(SELECT json_build_object(
        'base', to_jsonb(c) - 'quest_completed_ids',
        'account', (SELECT (to_jsonb(a) - 'password' - 'login_presence_token')
                           || jsonb_build_object('presence', a.login_presence_token IS NOT NULL,
                                                 'hashed', a.password LIKE 'gws$%%')
                    FROM accounts a WHERE a.id = c.account_id),
        'guild', (SELECT json_build_object('id', g.id, 'name', g.name, 'level', g.level, 'lord', g.lord_character_id)
                  FROM guilds g WHERE g.id = c.consortia),
        'titles_owned', (SELECT coalesce(json_agg(x.t ORDER BY x.t), '[]') FROM (
              SELECT title_id AS t FROM character_title_ownership WHERE character_id = c.id
              UNION SELECT title_id FROM atlantis_character_title_ownership WHERE character_id = c.id
              UNION SELECT title_id FROM wonderland_character_title_ownership WHERE character_id = c.id) x),
        'pets_owned', (SELECT count(*) FROM character_pets p WHERE p.user_id = c.id AND p.activity_state = 'owned'),
        'map_known', EXISTS (SELECT 1 FROM map_templates m WHERE m.map_id = c."Map"))
      FROM character_base c WHERE c.id = %d)""" % int(cid))
    if not r:
        raise NotFound("no character #%s in %s" % (cid, rb.db))
    return r


def _label(col):
    return common.GLOSSARY.field("character_base", col).get("label") or col


@M.get(r"sheet/(\d+)")
def sheet(ctx, cid):
    """GET /api/m/character/sheet/<cid> - the character window: every stored value, its English names, the level /
    EXP / zodiac rules, which fields are editable and which the running server can change live."""
    cid = int(cid)
    rb = _rb(ctx)
    r = _base(ctx, cid)
    b = r["base"]
    lv, sealed = int(b["fighter_job_lv"]), bool(b.get("fighter_level_sealed"))
    cat = ctx.catalog
    fields = {}
    for col in EDIT:
        f = common.GLOSSARY.field("character_base", col)
        fields[col] = {"label": f.get("label") or col, "editable": bool(f.get("editable")) or (col in ADVANCED and f.get("advanced")),
                       "advanced": col in ADVANCED, "why": f.get("why") or "", "live": col in common.LIVE_FIELDS,
                       "min": f.get("min"), "max": f.get("max")}
    for col in ("profession", "camp", "prestige", "earl_rank", "consortia", "guild_duty", "consortia_job", "warehouse_capacity",
                "holy_suit_points", "GM", "Register_time", "LastLogin_time", "lifecycle_state", "store_num"):
        f = common.GLOSSARY.field("character_base", col)
        fields[col] = {"label": f.get("label") or col, "editable": False, "why": f.get("why") or "", "live": False}
    acct = r.get("account") or {}
    return {
        "cid": cid, "database": rb.db, "writable": bool(rb.writable), "live_db": bool(rb.live),
        "base": b, "account": dict(acct, tier_name=TIERS.get(acct.get("donator_tier"), "?")),
        "guild": r.get("guild"), "titles_owned": r.get("titles_owned") or [], "pets_owned": r.get("pets_owned") or 0,
        "map_known": r.get("map_known"),
        "names": {"class": cat.name("class", b["profession"]), "camp": cat.name("camp", b["camp"]),
                  "faith": cat.name("faith", b["belief"]), "zodiac": cat.name("zodiac_sign", b["zodiac_type"]),
                  "map": cat.name("map", b["Map"]), "title": cat.name("title", b["selected_title_id"]) if b["selected_title_id"] else "",
                  "guild_duty": cat.name("guild_duty", b["guild_duty"]) if b.get("guild_duty") is not None else ""},
        "level": {"cap": LEVEL_CAP, "next": exp_next(lv, sealed), "sealed": sealed, "uint32": UINT32_MAX},
        "zodiac": {"cap": zodiac_cap(b["zodiac_level"] or 1), "caps": ZODIAC_CAPS, "levels": len(ZODIAC_CAPS)},
        "talent_exp_per_point": TALENT_EXP_PER_POINT,
        "exp_table": EXP_NEXT, "world": WORLD,
        "fields": fields, "online": common.online_info(ctx.app, cid),
        "tiers": TIERS, "entitlement_keys": ENTITLEMENTS,
        "gm": {"supported": ctx.caps.get("gm_authority") == "character_flag", "enabled": b.get("GM") == 1},
        # W4A: the legal range of every number field (sources in modules/_character_identity.py), the hair / face
        # pickers, and the identity changes (faction, gender, class)
        "limits": _limits(ctx, b),
        "looks": {"hair": CI.hair_sets(b.get("gender")), "hair_by_gender": {g: CI.hair_sets(g) for g in ("male", "female")},
                  "faces": CI.FACES, "sheet": CI.SHEET, "male_only_hair": sorted(CI.MALE_ONLY_HAIR),
                  "female_only_hair": sorted(CI.FEMALE_ONLY_HAIR), "in_game_set": _in_game_set(),
                  "can_build_3d": LOOK3D.can_build()},
        # B9: base stats, their creation defaults (same for every class), what the game adds on top, reset values
        "base_stats": CBS.describe(b),
        "identity": {"classes": CI.CLASSES, "camps": CI.CAMPS},
    }


def _in_game_set():
    """"old" or "new": the avatar set the game client draws (static/graphics/models.json avatar_set, from config.ini)."""
    try:
        from . import graphics
        return ((graphics._static_json("models.json") or {}).get("avatar_set") or {}).get("in_game") or "old"
    except Exception:          # noqa: BLE001 - no models.json: the shipped client draws the old set
        return "old"


@M.get("look3d")
def look3d(ctx):
    """GET /api/m/character/look3d?set=old|new&gender=male|female&hair=N&face=N - B8: the 3D model (.glb, base64) of a
    new character's starting outfit with this hair and face, for the hair / face pop-up. Read-only; built from the
    client's avatar parts on first use and cached (modules/_character_look3d.py)."""
    set_ = (ctx.q("set") or "old").strip().lower()
    gender = (ctx.q("gender") or "male").strip().lower()
    hair, face = ctx.qint("hair", 0, 0, 9999), ctx.qint("face", 0, 0, 9)
    note = None
    try:
        rel, p, built = LOOK3D.get(set_, gender, hair, face)
    except NotFound as e:          # not prebuilt and no client here: the nearest prebuilt look, else pictures + why
        near = LOOK3D.nearest(set_, gender, hair, face)
        if not near:
            return {"available": False, "why": str(e)}
        rel, p, note = near
        built = False
    with open(p, "rb") as f:
        data = f.read()
    import base64
    return {"available": True, "glb": rel, "bytes": len(data), "built_now": built, "note": note, "data": base64.b64encode(data).decode("ascii")}


def _talent_rate(ctx):
    try:
        r = _rb(ctx).pg.json("(SELECT to_jsonb(r) FROM public.server_rates r WHERE r.rate_key = 'cost.talent')")
        return float((r or {}).get("value") or 1)
    except Exception:          # noqa: BLE001 - a database without the RATES table prices at stock
        return 1.0


def _class_talents(ctx, profession):
    try:
        return int(_rb(ctx).pg.json("(SELECT to_jsonb(count(*)) FROM gameplay_talent_definitions t WHERE t.class_id = %d AND "
                                    "t.revision = %s)" % (int(profession), CI.GAMEPLAY_REVISION)) or 0)
    except Exception:          # noqa: BLE001
        return 0


def _limits(ctx, b):
    """{col: {min, max, why}} - the legal range of each number field; a GM-flagged character may go past the game
    limits of base max HP / MP and talent points."""
    gm = b.get("GM") == 1
    out = {c: {"min": lo, "max": (CI.I32 if gm and c in ("MaxHP", "MaxMP") else hi), "why": why} for c, (lo, hi, why) in CI.LIMITS.items()}
    n = _class_talents(ctx, b.get("profession") or 0)
    if n:
        cap = CI.talent_point_ceiling(n, _talent_rate(ctx))
        out["SkillPoint"] = {"min": 0, "max": CI.I32 if gm else cap, "why": "every one of the class's %d talents to rank 100 at today's "
                             "price needs %s points; more cannot be spent" % (n, format(cap, ","))}
    out["_gm"] = gm
    return out


@M.get(r"map/(\d+)")
def map_points(ctx, mid):
    """GET /api/m/character/map/<id> - named points, safe areas and exits of one map (database + client), for the
    coordinate picker; plus the minimap picture when the client has one."""
    mid = int(mid)
    rb = _rb(ctx)
    db = rb.pg.json("""json_build_object(
        'template', (SELECT json_build_object('id', map_id, 'scene', scene_key, 'mode', map_mode) FROM map_templates WHERE map_id = %d),
        'points', (SELECT coalesce(json_agg(json_build_object('group', group_name, 'name', name, 'x', pos_x, 'z', pos_z)
                    ORDER BY group_index, point_index), '[]') FROM map_address_points WHERE map_id = %d),
        'safe', (SELECT coalesce(json_agg(json_build_object('x1', x1, 'z1', z1, 'x2', x2, 'z2', z2) ORDER BY area_index), '[]')
                 FROM map_safe_areas WHERE map_id = %d))""" % (mid, mid, mid))
    try:
        e = ctx.catalog.entry("map", mid)
    except NotFound:
        e = {}
    scene = (e.get("scene") or ((db or {}).get("template") or {}).get("scene") or "").lower()
    import os
    png = os.path.join(common.HERE, "static", "modules", "character-minimaps", scene + ".png") if scene else ""
    pts = [{"group": p["group"], "name": p["name"], "x": _num(p["x"]), "z": _num(p["z"]), "src": "server"} for p in (db or {}).get("points") or []]
    if not pts:
        pts = [{"group": x.get("group_name") or "", "name": x.get("name"), "x": x.get("x"), "z": x.get("z"), "src": "client"}
               for x in e.get("regions") or []]
    links = [{"to": l.get("to"), "to_name": ctx.catalog.name("map", l.get("to")), "x": l.get("x"), "z": l.get("z")}
             for l in e.get("links") or []]
    return {"id": mid, "name": e.get("name") or ctx.catalog.name("map", mid), "scene": scene,
            "in_server": bool((db or {}).get("template")),
            "dungeon": DUNGEON_WHY if mid in DUNGEON_MAPS else None,
            "minimap": "/static/modules/character-minimaps/%s.png" % scene if png and os.path.exists(png) else None,
            "points": pts, "safe": [{k: _num(v) for k, v in s.items()} for s in (db or {}).get("safe") or []], "links": links,
            "world": WORLD}


def _validate(ctx, cid, vals, base, extra):
    """Game rules on top of the glossary ranges (set_character_fields checks min / max / read-only)."""
    out = {}
    for col, v in vals.items():
        kind = EDIT.get(col)
        if not kind:
            raise Refused("%s (%s) is not edited on this page%s" % (_label(col), col,
                          ": " + (common.GLOSSARY.field("character_base", col).get("why") or "") if col in base else ""))
        if kind == "name":
            s = str(v or "").strip()
            if not CHAR_NAME_RX.match(s):
                raise Bad("a character name is %s (got %r)" % (CHAR_NAME_RULE, v))
            if s != base["name"]:
                # ux_character_base_active_name_ci: lower(name) unique among ACTIVE characters (the live index; the
                # older ux_character_base_name in schema/live-schema-meta.json is gone). CHARNAMES (the admin, 25 Nov):
                # deleted characters do not hold their names; restoring one whose name was reused asks for a new name.
                hold = _active_holder(ctx.rb.pg, s, [cid])
                if hold:
                    raise Bad("the name %s is taken by character #%s %s (names are unique without regard to case)" % (s, hold["id"], hold["name"]))
            v = s
        elif kind == "gender":
            v = str(v).strip().lower()
            if v not in ("male", "female"):
                raise Bad("gender must be male or female")
            if v != base.get("gender"):
                # W4A: the plain write skipped the game's guard (fashion / one-gender models worn) and its hair remap
                raise Refused("change the gender with the Gender change button (identity/<cid>): it checks the worn "
                              "gear and keeps a hair style the new gender has, like the game's plastic surgeon")
        elif kind == "bool":
            if not isinstance(v, bool):
                v = str(v).strip().lower() in ("1", "true", "yes", "on")
        elif kind == "float":
            try:
                v = round(float(v), 2)
            except (TypeError, ValueError):
                raise Bad("%s must be a number" % _label(col))
            if not -WORLD <= v <= WORLD:
                raise Bad("%s must be inside the map square %d..%d (got %s)" % (_label(col), -WORLD, WORLD, v))
        else:
            v = common.to_int(v, None, None, _label(col))
        out[col] = v
    nb = dict(base)
    nb.update(out)
    # W4A: legal game limits (modules/_character_identity.py LIMITS, with their sources)
    gm = base.get("GM") == 1
    ceiling = extra.get("talent_ceiling")
    for col in list(out):
        if col in CI.LIMITS or (col == "SkillPoint" and ceiling):
            CI.check_limit(col, out[col], gm=gm, ceiling=ceiling, current=base.get(col))
    if "hair_style" in out:
        CI.check_hair(nb.get("gender"), out["hair_style"], allow_new=bool(extra.get("allow_new_models")))
    if "face_shap" in out:
        CI.check_face(out["face_shap"])
    lv = int(nb["fighter_job_lv"])
    if "fighter_job_lv" in out and not 1 <= lv <= LEVEL_CAP:
        raise Bad("level must be 1..%d (PlayerExperienceCatalog.MaximumLevel)" % LEVEL_CAP)
    if {"fighter_job_lv", "fighter_job_exp", "fighter_level_sealed"} & set(out):
        sealed = bool(nb.get("fighter_level_sealed"))
        exp = int(nb["fighter_job_exp"]) if not ("fighter_job_lv" in out and "fighter_job_exp" not in out and extra.get("live")) else 0
        cap = exp_next(lv, sealed)
        if cap == UINT32_MAX:
            if exp > UINT32_MAX:
                raise Bad("EXP must be at most %s" % format(UINT32_MAX, ","))
        elif exp >= cap:
            raise Bad("EXP %s is not below the %s EXP level %d needs: the next kill would level the character up. "
                      "Raise the level instead, or seal the level first." % (format(exp, ","), format(cap, ","), lv))
    if "zodiac_level" in out and not 1 <= out["zodiac_level"] <= len(ZODIAC_CAPS):
        raise Bad("zodiac level must be 1..%d (ZodiacEnergyCatalog)" % len(ZODIAC_CAPS))
    if {"zodiac_level", "zodiac_energy"} & set(out):
        cap = zodiac_cap(nb["zodiac_level"] or 1)
        if not 0 <= int(nb["zodiac_energy"]) <= cap:
            raise Bad("zodiac energy %s is more than zodiac level %s can hold (%s, ZodiacEnergyCatalog.StorageLimits)" % (
                format(int(nb["zodiac_energy"]), ","), nb["zodiac_level"], format(cap, ",")))
    if "zodiac_type" in out and not ctx.catalog.name("zodiac_sign", out["zodiac_type"]):
        raise Bad("zodiac sign %s is not one of the 12 signs" % out["zodiac_type"])
    if "belief" in out:
        try:
            ctx.catalog.entry("faith", out["belief"])
        except NotFound:
            raise Bad("faith %s is not one of the client's faiths" % out["belief"])
    if "SkillExp" in out and not 0 <= out["SkillExp"] < TALENT_EXP_PER_POINT:
        raise Bad("talent EXP must be 0..%d (100 talent EXP becomes one talent point)" % (TALENT_EXP_PER_POINT - 1))
    if "Map" in out:
        if not ctx.rb.pg.json("(SELECT to_jsonb(count(*)) FROM map_templates WHERE map_id = %d)" % out["Map"]):
            raise Bad("map %s is not in map_templates: the server could not load the character there" % out["Map"])
        if out["Map"] in DUNGEON_MAPS and out["Map"] != int(base.get("Map") or -1):
            raise Bad("map %s (%s) is %s" % (out["Map"], DUNGEON_MAPS[out["Map"]], DUNGEON_WHY))
        if "Pos_X" not in out or "Pos_Z" not in out:
            raise Bad("moving to another map needs the X and Z position too (pick a point on the map)")
    if "selected_title_id" in out and out["selected_title_id"] and out["selected_title_id"] not in (extra.get("titles") or []):
        raise Bad("the character does not own title %s; the server only shows owned titles (titles are earned in Medusa, "
                  "Atlantis and Wonderland runs)" % out["selected_title_id"])
    if "pet_shed_capacity" in out and out["pet_shed_capacity"] < int(extra.get("pets") or 0):
        raise Bad("the character owns %s pets; the pet shed needs at least that many cells" % extra.get("pets"))
    if "bag_num" in out and int(out["bag_num"]) < common.open_bag_slots(base) // common.BAG_PAGE:
        # BAGS-RETAIL: the database refuses closing a page that still holds items; say so plainly, naming the character
        keep = int(out["bag_num"]) * common.BAG_PAGE
        held = ctx.rb.pg.json("(SELECT json_build_object('n', count(*), 'last', max(slot_index)) FROM character_items "
                              "WHERE user_id = %d AND item_location = 1 AND slot_index BETWEEN %d AND 95)" % (int(cid), keep)) or {}
        if int(held.get("n") or 0):
            raise Bad("%s still has %d item%s on the bag pages you are closing (cells %d-%d). Move or remove them "
                      "(Inventory) first, then close the pages." % (base["name"], int(held["n"]), "" if int(held["n"]) == 1 else "s",
                                                                    keep + 1, int(held["last"]) + 1))
    for col in ("curHP", "curMP", "MaxHP", "MaxMP"):
        if col in out and not 0 <= out[col] <= I32:
            raise Bad("%s must be 0..%s" % (_label(col), format(I32, ",")))
    # The server clamps the stored HP / MP to the character's real maximum when it loads it
    # (CharacterSnapshotContract.cs: CurrentHp == Clamp(curHP, 0, MaxHp)) but keeps vitals_revision, so a stored value
    # above that maximum makes every logout's vitals flush fail (RevisionConflict, "[checkpoint] final vitals flush
    # failed") until the HP changes in game. The real maximum is (base Max HP + gear) x bonuses
    # (PostgresCharacterRuntimeItemProjectionSql.DonatorBenefits.cs), never below the base, so the base is a safe bound.
    for cur, mx, floor in (("curHP", "MaxHP", 1), ("curMP", "MaxMP", 1)):
        if {cur, mx} & set(out):
            c, m = int(nb[cur] or 0), max(floor, int(nb[mx] or 0))
            if c > m and (cur in out or c > int(base.get(cur) or 0) or m < int(base.get(mx) or 0)):
                raise Bad("%s %s is above the base %s %s: the server would clamp it at login and then fail to save HP / MP at "
                          "every logout. Set %s at most %s (gear and bonuses only raise the maximum)." % (
                              _label(cur), format(c, ","), _label(mx), format(m, ","), _label(cur), format(m, ",")))
    return out


@M.post(r"save/(\d+)")
def save(ctx, cid):
    """POST /api/m/character/save/<cid> {values: {col: v}, expected: {col: shown}, label?, advanced?} - one guarded
    save of character_base values. Online + the round-2 server offers every field -> applied live (the player sees it
    now); offline -> one database transaction (next login); otherwise 423 with what needs a logout."""
    cid = int(cid)
    b = ctx.body or {}
    vals = b.get("values") or {}
    if not isinstance(vals, dict) or not vals:
        raise Bad("nothing to save")
    r = _base(ctx, cid)
    base = r["base"]
    on = common.online_info(ctx.app, cid)
    lim = _limits(ctx, base)
    clean = _validate(ctx, cid, vals, base, {"titles": r.get("titles_owned") or [], "pets": r.get("pets_owned"),
                                             "live": bool(on.get("online")), "allow_new_models": bool(b.get("allow_new_models")),
                                             "talent_ceiling": (lim.get("SkillPoint") or {}).get("max") if "SkillPoint" in lim else None})
    # drop values equal to what is stored (a no-op write would only bump revision counters)
    same = [c for c, v in clean.items() if base.get(c) == v or (c in TEXT_COLS and str(base.get(c)) == str(v))
            or (c not in TEXT_COLS and str(_num(base.get(c))) == str(_num(v)))]
    for c in same:
        clean.pop(c)
    if not clean:
        return {"mode": "none", "note": "nothing changed (the values are already stored)"}
    if on.get("online") and "fighter_job_lv" in clean and "fighter_job_exp" not in clean and int(base.get("fighter_job_exp") or 0):
        # the live level call resets EXP to 0 (round-2 /admin/progression: "resets EXP unless experience is given"); say
        # so in the change, and give Undo the old EXP to put back (without it Undo restored the level with EXP 0)
        clean["fighter_job_exp"] = 0
    adv = bool(b.get("advanced")) or bool(set(clean) & ADVANCED)
    exp = b.get("expected") or {}
    exp = {c: exp[c] for c in clean if c in exp} or None
    label = b.get("label") or None
    if not label:
        label = "%s: %s" % (base["name"], ", ".join("%s %s -> %s" % (_label(c), _fmt(base.get(c)), _fmt(v)) for c, v in clean.items()))
    return ctx.set_character_fields(cid, clean, expected=exp, advanced=adv, label=label)


def _fmt(v):
    v = _num(v)
    if isinstance(v, bool) or v is None:
        return str(v)
    if isinstance(v, int):
        return format(v, ",")
    return str(v)


# =========================================================================== accounts
def _need_acc():
    if ACC is None:
        raise Bad("the Accounts module did not load (%s)" % ACC_ERROR)
    return ACC


def _account(ctx, aid):
    rb = _rb(ctx)
    a = rb.pg.json("""(SELECT (to_jsonb(a) - 'password' - 'login_presence_token') || jsonb_build_object(
          'presence', a.login_presence_token IS NOT NULL, 'hashed', a.password LIKE 'gws$%%',
          'realms', (SELECT coalesce(json_agg(to_jsonb(r) ORDER BY r.realm_id), '[]') FROM account_realm r WHERE r.account_id = a.id),
          'entitlements', (SELECT coalesce(json_agg(to_jsonb(e) ORDER BY e.id), '[]') FROM account_entitlements e WHERE e.account_id = a.id),
          'characters', (SELECT coalesce(json_agg(json_build_object('id', c.id, 'name', c.name, 'level', c.fighter_job_lv,
                'profession', c.profession, 'camp', c.camp, 'realm', c.server_id, 'state', c.lifecycle_state,
                'deleted_at', c.deleted_at, 'restore_until', c.restore_until, 'purge_after', c.purge_after,
                'restorable', c.lifecycle_state = 'deleted',
                'deleted_days', CASE WHEN c.lifecycle_state = 'deleted' AND c.deleted_at IS NOT NULL
                                     THEN floor(extract(epoch FROM now() - c.deleted_at) / 86400)::int END,
                'online', c.checkpoint_owner_id IS NOT NULL, 'last_login', c."LastLogin_time", 'slot', c.character_slot,
                'name_released', (to_jsonb(c) ->> 'name_released_at') IS NOT NULL) ORDER BY c.id), '[]')
              FROM character_base c WHERE c.account_id = a.id))
        FROM accounts a WHERE a.id = %d)""" % int(aid))
    if not a:
        raise NotFound("no account #%s" % aid)
    for c in a["characters"]:
        c["class"] = common.CLASS_NAMES.get(c["profession"], str(c["profession"]))
        c["camp_name"] = common.CAMP_NAMES.get(c["camp"], str(c["camp"]))
    a["online"] = bool(a["login_status"] or a["presence"] or any(c["online"] for c in a["characters"]))
    a["banned"] = a["status"] == 1
    a["ban_effective"] = bool(ctx.caps.get("available"))
    # W4A: soft delete (status 2) and the user names held for this account
    ready = _w4_ready(ctx)
    a["w4"] = ready
    a["deleted"] = a["status"] == AH.STATUS_DELETED
    a["deletion"] = rb.pg.json("(SELECT to_jsonb(d) FROM public.account_deletions d WHERE d.account_id = %d)" % int(aid)) \
        if ready.get("deletions") else None
    a["holds"] = rb.pg.json("(SELECT coalesce(json_agg(to_jsonb(h) ORDER BY h.held_at), '[]') FROM public.account_username_holds h "
                            "WHERE h.account_id = %d)" % int(aid)) if ready.get("holds") else []
    a["signup_email"] = rb.pg.json("(SELECT json_build_object('email', email, 'verified_at', verified_at) FROM signup.account_emails "
                                   "WHERE account_id = %d)" % int(aid)) if ready.get("signup") else None
    a["character_slots"] = _slot_limit(rb.pg)      # MULTICHAR: the server's effective limit per account and realm
    a["tier_name"] = TIERS.get(a["donator_tier"], "?")
    a["game_safe_name"] = bool(GAME_USER_RX.match(a["username"]))
    return a


def _w4_ready(ctx):
    """Which W4A tables this database has (server migration 240 + the sign-up site's schema)."""
    try:
        return _rb(ctx).pg.json(AH.ready_sql()) or {}
    except Exception:          # noqa: BLE001 - an old database simply has none
        return {}


def _holds(ctx, *names):
    if not _w4_ready(ctx).get("holds"):
        return []
    return _rb(ctx).pg.json(AH.hold_lookup_sql(names)) or []


def _hold_scope(*names):
    keys = sorted({AH.key(n) for n in names if AH.key(n)})
    return common.scope(AH.HOLDS, "username_key IN (%s)" % ", ".join(lit(k) for k in keys), pk=["username_key"], counters=[], ignore=[])


def _refuse_deleted(a, what):
    if a.get("deleted"):
        raise Refused("%s: account %s is deleted (since %s). Restore it first." % (
            what, a["username"], str((a.get("deletion") or {}).get("deleted_at") or "")[:16]))


def _online_refuse(a, what):
    if a["online"]:
        raise OnlineRefused("%s: the account %s is logged in (%s). Log it out first." % (
            what, a["username"], ", ".join(c["name"] for c in a["characters"] if c["online"]) or "at the login / character screen"),
            {"name": a["username"], "online": True, "reasons": ["accounts.login_status=%s" % a["login_status"]] +
             (["accounts.login_presence_token is set"] if a["presence"] else []), "live": [], "kick": False})


def _offline_sql(aid):
    """DO-block run inside the write transaction after the scope rows are locked: abort if the account is online."""
    return ("DO $gwc$ BEGIN IF EXISTS (SELECT 1 FROM accounts a WHERE a.id = %d AND (a.login_status <> 0 OR "
            "a.login_presence_token IS NOT NULL)) OR EXISTS (SELECT 1 FROM character_base c WHERE c.account_id = %d AND "
            "c.checkpoint_owner_id IS NOT NULL) THEN RAISE EXCEPTION 'gwadmin: account #%d is online (login_status / presence "
            "token / a character owned by a game session); nothing written'; END IF; END $gwc$" % (int(aid), int(aid), int(aid)))


def _acc_scope(aid, ignore=None):
    return common.scope("accounts", "id = %d" % int(aid), pk=["id"], counters=[],
                        ignore=ignore if ignore is not None else ["last_login_time", "last_logout_time", "last_login_ip",
                                                                  "last_login_mac", "total_online_time", "login_status",
                                                                  "login_presence_token"])


@M.get("accounts")
def accounts_list(ctx):
    """GET /api/m/character/accounts?q= - every account with its characters (the Accounts module's list) plus
    whether each user name can log in from the game client."""
    r = _need_acc().list_accounts(ctx)
    total = len(r["accounts"])
    r["accounts"] = AH.hide_deleted(r["accounts"], bool(ctx.q("deleted")))
    r["hidden_deleted"] = total - len(r["accounts"])
    for a in r["accounts"]:
        a["game_safe_name"] = bool(GAME_USER_RX.match(a["username"]))
        a["tier_name"] = TIERS.get(a["donator_tier"], "?")
    r["user_rule"] = GAME_USER_RULE
    return r


@M.get(r"account/(\d+)")
def account(ctx, aid):
    """GET /api/m/character/account/<id> - one account: details, realms, entitlements, characters (also deleted ones),
    and what a permanent delete would remove or what blocks it."""
    a = _account(ctx, aid)
    a["tiers"] = TIERS
    a["entitlement_keys"] = ENTITLEMENTS
    a["user_rule"] = GAME_USER_RULE
    return a


@M.get(r"account/(\d+)/delete-plan")
def account_delete_plan(ctx, aid):
    """GET /api/m/character/account/<id>/delete-plan - what a permanent delete would remove, and what blocks it."""
    _account(ctx, aid)
    return _delete_plan(ctx, int(aid), preview=True)


@M.post("account/create")
def account_create(ctx):
    """POST /api/m/character/account/create {username, password, email?, donator_tier?} - a new account exactly as the
    server's own first-login registration writes it (modules/accounts.py), with the game client's user-name rule."""
    user = str((ctx.body or {}).get("username") or "").strip()
    if not GAME_USER_RX.match(user):
        raise Bad("the user name must be " + GAME_USER_RULE)
    rb = _rb(ctx)
    if rb.pg.json("(SELECT to_jsonb(count(*)) FROM accounts WHERE lower(username) = lower(%s))" % lit(user)):
        raise Bad("the user name %s is taken" % user)
    why = AH.hold_refusal(user, _holds(ctx, user))
    if why:
        raise Bad(why)
    ctx.body["username"] = user
    r = _need_acc().create(ctx)
    return r


@M.post(r"account/(\d+)/rename")
def account_rename(ctx, aid):
    """POST /api/m/character/account/<id>/rename {username, expected} - a new login name (refused while online; the
    player logs in with the new name next time)."""
    a = _account(ctx, aid)
    new = str((ctx.body or {}).get("username") or "").strip()
    if not GAME_USER_RX.match(new):
        raise Bad("the user name must be " + GAME_USER_RULE)
    if new == a["username"]:
        return {"account": a, "note": "the name is unchanged"}
    rb = _rb(ctx)
    if rb.pg.json("(SELECT to_jsonb(count(*)) FROM accounts WHERE lower(username) = lower(%s) AND id <> %d)" % (lit(new), int(aid))):
        raise Bad("the user name %s is taken" % new)
    _refuse_deleted(a, "rename")
    # W4A: a held name (another account's old or deleted name) is refused; the old name is held from now on, so
    # neither first-login registration nor the sign-up site can create a new account with it. Renaming back to this
    # account's own old name releases that hold.
    holds_on = bool(_w4_ready(ctx).get("holds"))
    why = AH.hold_refusal(new, _holds(ctx, new), account_id=aid)
    if why:
        raise Bad(why)
    _online_refuse(a, "rename")
    exp = (ctx.body or {}).get("expected") or a["username"]
    old = a["username"]

    def build(before):
        out = [_offline_sql(aid), "UPDATE accounts SET username = %s WHERE id = %d" % (lit(new), int(aid))]
        if holds_on:
            if AH.key(new) != AH.key(old):
                out.append(AH.hold_release_sql(new, aid))
                out.append(AH.hold_insert_sql(old, aid, "renamed", "renamed to %s in the editor" % new))
        return out
    scope = [_acc_scope(aid)] + ([_hold_scope(old, new)] if holds_on else [])
    r = ctx.rows_write(scope, "rename account %s -> %s" % (old, new), build,
                       fields=["accounts.username"], advanced=True,
                       expected=[{"table": "accounts", "where": {"id": int(aid)}, "values": {"username": exp}}],
                       applies="next_login", target="account " + old)
    r["account"] = _account(ctx, aid)
    r["note"] = "Log in as %s from now on (the password is unchanged).%s" % (
        new, " The old name %s is held: nobody can register it again." % old if holds_on and AH.key(new) != AH.key(old) else
        "" if holds_on else " (This database has no name holds yet - server migration 240 - so the old name is free again.)")
    return r


@M.post(r"account/(\d+)/password")
def account_password(ctx, aid):
    """POST /api/m/character/account/<id>/password {password} - the Accounts module's password change."""
    r = _need_acc().set_password(ctx, aid)
    r["account"] = _account(ctx, aid)
    return r


@M.post(r"account/(\d+)/edit")
def account_edit(ctx, aid):
    """POST /api/m/character/account/<id>/edit {email?, donator_tier?, donator_expires_at?, expected} - Accounts module.
    W4A: a changed e-mail goes through account_email (it also resets the sign-up site's verification)."""
    b = ctx.body or {}
    out = None
    if "email" in b:
        a = _account(ctx, aid)
        if str(b.get("email") or "").strip() != (a.get("email") or ""):
            out = account_email(ctx, aid)
        b.pop("email", None)
        if isinstance(b.get("expected"), dict):
            b["expected"].pop("email", None)
    if set(b) - {"expected"}:
        r = _need_acc().edit(ctx, aid)
        if out:
            r["email_change"] = out.get("change")
    elif out:
        r = out
    else:
        raise Bad("nothing to change")
    r["account"] = _account(ctx, aid)
    return r


@M.post(r"account/(\d+)/email")
def account_email(ctx, aid):
    """POST /api/m/character/account/<id>/email {email, expected?} - change the e-mail (W4A). The sign-up site's row
    (signup.account_emails) gets the new address with verified_at = NULL: the address must be verified again. Works
    while the player is online (nothing in the game reads it)."""
    a = _account(ctx, aid)
    b = ctx.body or {}
    e = AH.check_email(b.get("email"))
    if e == (a.get("email") or ""):
        return {"account": a, "note": "the e-mail is unchanged"}
    rb = _rb(ctx)
    other = rb.pg.json(AH.email_conflict_sql(aid, e))
    if other:
        raise Bad("account #%s %s already uses %s" % (other["id"], other["username"], e))
    ready = _w4_ready(ctx)
    if ready.get("signup"):
        other = rb.pg.json(AH.signup_email_conflict_sql(aid, e))
        if other:
            raise Bad("the sign-up site has %s for account #%s" % (e, other["id"]))
    exp = b.get("expected")
    exp = exp if isinstance(exp, str) else a.get("email") or ""
    r = ctx.rows_write([_acc_scope(aid)], "account %s: e-mail %s -> %s (verification reset)" % (a["username"], a.get("email") or "(none)", e or "(none)"),
                       lambda before: AH.email_sql(aid, e, ready.get("signup")),
                       fields=["accounts.email"], expected=[{"table": "accounts", "where": {"id": int(aid)}, "values": {"email": exp}}],
                       applies="now", target="account " + a["username"])
    r["account"] = _account(ctx, aid)
    r["note"] = ("E-mail changed%s. Undo puts the old address back in the account, but the sign-up site's row stays "
                 "unverified." % (" and the sign-up site's verification reset" if ready.get("signup") else ""))
    return r


@M.post(r"account/(\d+)/ban")
def account_ban(ctx, aid):
    """POST /api/m/character/account/<id>/ban {banned} - accounts.status 1 / 0 (Accounts module; round-2 honours it)."""
    _refuse_deleted(_account(ctx, aid), "ban / unban")        # W4A: unban would silently undelete (status 2 -> 0)
    r = _need_acc().ban(ctx, aid)
    r["account"] = _account(ctx, aid)
    return r


@M.post(r"account/(\d+)/entitlement")
def account_entitlement(ctx, aid):
    """POST /api/m/character/account/<id>/entitlement {op: grant|revoke|expiry, key, id?, expires_at?} - account perks
    (account_entitlements, read by the server at the next use)."""
    a = _account(ctx, aid)
    b = ctx.body or {}
    op = b.get("op")
    exp_at = b.get("expires_at")
    if exp_at in ("", None):
        exp_at = None
    elif not (isinstance(exp_at, str) and re.match(r"^\d{4}-\d{2}-\d{2}([ T]\d{2}:\d{2}(:\d{2})?)?$", exp_at)):
        raise Bad("the end date must be YYYY-MM-DD (empty = never ends)")
    if exp_at and exp_at[:10] <= datetime.date.today().isoformat():
        raise Bad("the end date must be in the future")
    scope = [common.scope("account_entitlements", "account_id = %d" % int(aid), pk=["id"], counters=[], ignore=["updated_at"])]
    if op == "grant":
        key = b.get("key") or "battle_pass"
        if key not in ENTITLEMENTS:
            raise Bad("unknown entitlement %r (the server reads: %s)" % (key, ", ".join(ENTITLEMENTS)))
        ref = "gwadmin-web:%s:%s" % (int(aid), datetime.datetime.now().strftime("%Y%m%d%H%M%S%f"))
        sql = ("INSERT INTO account_entitlements (account_id, entitlement_key, scope_key, starts_at, expires_at, revoked_at, "
               "source, source_reference, metadata) VALUES (%d, %s, 'global', now(), %s, NULL, 'gwadmin-web', %s, "
               "jsonb_build_object('granted_by', 'gwadmin-web character editor'))" % (int(aid), lit(key), lit(exp_at), lit(ref)))
        what = "grant %s to %s%s" % (key, a["username"], " until %s" % exp_at if exp_at else " (never ends)")
    elif op in ("revoke", "expiry"):
        eid = common.to_int(b.get("id"), 1, None, "entitlement id")
        row = next((e for e in a["entitlements"] if e["id"] == eid), None)
        if not row:
            raise NotFound("account %s has no entitlement #%d" % (a["username"], eid))
        if op == "revoke":
            if row.get("revoked_at"):
                return {"account": a, "note": "already revoked"}
            sql = "UPDATE account_entitlements SET revoked_at = now(), updated_at = now() WHERE id = %d AND account_id = %d" % (eid, int(aid))
            what = "revoke %s #%d of %s" % (row["entitlement_key"], eid, a["username"])
        else:
            sql = "UPDATE account_entitlements SET expires_at = %s, updated_at = now() WHERE id = %d AND account_id = %d" % (
                lit(exp_at), eid, int(aid))
            what = "%s #%d of %s ends %s" % (row["entitlement_key"], eid, a["username"], exp_at or "never")
    else:
        raise Bad("op must be grant, revoke or expiry")
    r = ctx.rows_write(scope, what, lambda before: [sql], fields=["account_entitlements.*"], advanced=True,
                       applies="now", target="account " + a["username"])
    r["account"] = _account(ctx, aid)
    return r


# ------------------------------------------------------------------ character delete / restore (the game's rules)
# MULTICHAR: the server's hot limit (Application/Characters/CharacterSlotLimits.cs): min(account.character_slots,
# account.character_slots_client_max). The server writes both rows at start-up; the defaults match its catalog.
SLOTS_DEFAULT, SLOTS_CLIENT_DEFAULT = 4, 1
SLOT_LIMIT_SQL = ("trunc(LEAST(COALESCE((SELECT value FROM server_rates WHERE rate_key = 'account.character_slots'), %d), "
                  "COALESCE((SELECT value FROM server_rates WHERE rate_key = 'account.character_slots_client_max'), %d)))::int"
                  % (SLOTS_DEFAULT, SLOTS_CLIENT_DEFAULT))


def _slot_limit(pg):
    try:
        v = pg.json("(SELECT to_jsonb(GREATEST(1, LEAST(16, %s))))" % SLOT_LIMIT_SQL)
        return int(v) if v is not None else 1
    except Exception:
        return 1


def _lifecycle_scope(aid, cids):
    ids = ", ".join(str(int(x)) for x in cids) or "NULL"
    return [
        common.scope("accounts", "id = %d" % int(aid), pk=["id"], counters=["character_lifecycle_version"],
                     ignore=["last_login_time", "last_logout_time", "last_login_ip", "last_login_mac", "total_online_time",
                             "login_status", "login_presence_token"]),
        common.scope("account_realm", "account_id = %d" % int(aid), pk=["account_id", "realm_id"],
                     counters=["character_lifecycle_version"], ignore=[]),
        # literal ids: a character the player creates after this write is never touched by its Undo
        common.scope("character_base", "id IN (%s)" % ids, pk=["id"], counters=["lifecycle_version"], ignore=[]),
    ]


def _tombstone_sql(aid, cid):
    """The server's compatibility delete (PostgresGameStore.CharacterLifecycle.cs) for one character, as one statement
    block: durable-stream guard, account_realm version + 1, the tombstone, the Tempest mirror. RAISEs if not exact."""
    aid, cid = int(aid), int(cid)
    return ("DO $gwt$ DECLARE v bigint; n int; realm int; BEGIN\n"
            "  SELECT server_id INTO realm FROM character_base WHERE id = %(cid)d AND account_id = %(aid)d;\n"
            "  IF EXISTS (SELECT 1 FROM outbox_consumer_positions WHERE consumer_key = CASE WHEN realm = %(t)d THEN 'character_lifecycle_v1' "
            "ELSE 'character_lifecycle_v2' END AND aggregate_type = CASE WHEN realm = %(t)d THEN 'account_character_slot' ELSE "
            "'account_realm_character_slot' END AND aggregate_key = CASE WHEN realm = %(t)d THEN '%(aid)d:0' ELSE '%(aid)d:' || realm || ':0' END\n"
            "     UNION ALL SELECT 1 FROM outbox_events WHERE consumer_key = CASE WHEN realm = %(t)d THEN 'character_lifecycle_v1' "
            "ELSE 'character_lifecycle_v2' END AND aggregate_type = CASE WHEN realm = %(t)d THEN 'account_character_slot' ELSE "
            "'account_realm_character_slot' END AND aggregate_key = CASE WHEN realm = %(t)d THEN '%(aid)d:0' ELSE '%(aid)d:' || realm || ':0' END) THEN\n"
            "    RAISE EXCEPTION 'gwadmin: the durable character lifecycle stream has started for account #%(aid)d; the server only "
            "deletes through it (CharacterLifecycleDurableStreamActiveException); nothing written';\n"
            "  END IF;\n"
            "  INSERT INTO account_realm (account_id, realm_id) SELECT %(aid)d, realm WHERE realm IS NOT NULL ON CONFLICT DO NOTHING;\n"
            "  UPDATE account_realm SET character_lifecycle_version = character_lifecycle_version + 1 WHERE account_id = %(aid)d "
            "AND realm_id = realm RETURNING character_lifecycle_version INTO v;\n"
            "  UPDATE character_base SET lifecycle_state = 'deleted', lifecycle_version = v, deleted_at = transaction_timestamp(), "
            "restore_until = transaction_timestamp() + interval '%(rd)d days', purge_after = transaction_timestamp() + "
            "interval '%(rd)d days' + interval '%(pd)d days' WHERE id = %(cid)d AND account_id = %(aid)d AND server_id = realm "
            "AND lifecycle_state = 'active' AND checkpoint_owner_id IS NULL;\n"
            "  GET DIAGNOSTICS n = ROW_COUNT;\n"
            "  IF n <> 1 THEN RAISE EXCEPTION 'gwadmin: character #%(cid)d is not an active, offline character of account #%(aid)d; "
            "nothing written'; END IF;\n"
            "  IF realm = %(t)d THEN UPDATE accounts SET character_lifecycle_version = v WHERE id = %(aid)d; END IF;\n"
            "END $gwt$" % {"aid": aid, "cid": cid, "t": TEMPEST, "rd": RESTORE_DAYS, "pd": PURGE_DAYS})


def _restore_sql(aid, cid, new_name=None):
    """PostgresCharacterLifecycleCommandExecutor RestoreCharacterAsync + AdvanceAccountVersionAsync. CHARNAMES: with
    new_name the deleted row is renamed first, in the same block, so the name check below and the restore see the new
    name and a failure leaves the old one."""
    aid, cid = int(aid), int(cid)
    rename = ("  UPDATE character_base SET name = %s WHERE id = %d AND account_id = %d AND lifecycle_state = 'deleted';\n" % (
        lit(new_name), cid, aid)) if new_name else ""
    return (("DO $gwr$ DECLARE v bigint; n int; realm int; used int; lim int; slot int; BEGIN\n"
            "  SELECT server_id INTO realm FROM character_base WHERE id = %(cid)d AND account_id = %(aid)d;\n"
            + rename.replace("%", "%%") +
            # MULTICHAR: lock the account's realm row first (as the server's create does), then room under the
            # server's slot limit, then the lowest free slot (0..15)
            "  PERFORM 1 FROM account_realm WHERE account_id = %(aid)d AND realm_id = realm FOR UPDATE;\n"
            "  SELECT count(*) INTO used FROM character_base WHERE account_id = %(aid)d AND server_id = realm "
            "AND lifecycle_state = 'active';\n"
            "  lim := GREATEST(1, LEAST(16, " + SLOT_LIMIT_SQL.replace("%", "%%") + "));\n"
            "  IF used >= lim THEN RAISE EXCEPTION USING MESSAGE = 'gwadmin: the account already has ' || used || ' of ' || lim "
            "|| ' characters in this realm (the server limit: account.character_slots / account.character_slots_client_max); "
            "delete one first or use Swap; nothing written'; END IF;\n"
            "  SELECT min(s) INTO slot FROM generate_series(0, 15) s WHERE NOT EXISTS (SELECT 1 FROM character_base o "
            "WHERE o.account_id = %(aid)d AND o.server_id = realm AND o.lifecycle_state = 'active' AND o.character_slot = s);\n"
            "  IF EXISTS (SELECT 1 FROM character_base o, character_base d WHERE d.id = %(cid)d AND o.id <> d.id "
            "AND " + AH.name_held("o") + " AND lower(o.name) = lower(d.name)) THEN RAISE EXCEPTION 'gwadmin: an active "
            "character already has this name (ux_character_base_active_name_ci); rename one of them first; nothing written'; END IF;\n"
            "  UPDATE account_realm SET character_lifecycle_version = character_lifecycle_version + 1 WHERE account_id = %(aid)d "
            "AND realm_id = realm RETURNING character_lifecycle_version INTO v;\n"
            "  UPDATE character_base SET lifecycle_state = 'active', lifecycle_version = v, deleted_at = NULL, restore_until = NULL, "
            "purge_after = NULL, character_slot = slot WHERE id = %(cid)d AND account_id = %(aid)d AND server_id = realm "
            "AND lifecycle_state = 'deleted';\n"
            "  GET DIAGNOSTICS n = ROW_COUNT;\n"
            "  IF n <> 1 THEN RAISE EXCEPTION 'gwadmin: character #%(cid)d is not a deleted character of account #%(aid)d; "
            "nothing written'; END IF;\n"
            "  IF realm = %(t)d THEN UPDATE accounts SET character_lifecycle_version = v WHERE id = %(aid)d; END IF;\n"
            "END $gwr$") % {"aid": aid, "cid": cid, "t": TEMPEST, "rd": RESTORE_DAYS})


def _char_account(ctx, cid):
    row = _rb(ctx).pg.json("(SELECT json_build_object('id', id, 'account_id', account_id, 'name', name, 'state', lifecycle_state) "
                           "FROM character_base WHERE id = %d)" % int(cid))
    if not row:
        raise NotFound("no character #%s" % cid)
    return row


def _name_info(pg, cid, name, exclude):
    """CHARNAMES: {id, name, taken_by, suggestion} for a character about to be restored (taken_by None = name is free)."""
    hold = _active_holder(pg, name, exclude)
    return {"id": int(cid), "name": name, "taken_by": hold,
            "suggestion": _suggest_name(pg, name, exclude) if hold else None}


def _name_rules():
    return {"rule": CREATE_NAME_RULE, "min": CREATE_NAME_MIN, "max": CREATE_NAME_MAX}


def _restore_name(ctx, ch, exclude):
    """CHARNAMES (the admin, 25 Nov): the name a deleted character comes back under. body.new_name (when given and different)
    is checked like the game's create screen; without one, a name an active character now has stops the restore with
    409 name_taken (the page then asks for a new name, suggesting name2, name3...). Returns the new name or None."""
    pg = _rb(ctx).pg
    want = str((ctx.body or {}).get("new_name") or "").strip()
    if want and want != ch["name"]:
        clean, why = _new_name_problem(pg, want, exclude)
        if why:
            raise Bad(why)
        return clean
    info = _name_info(pg, ch["id"], ch["name"], exclude)
    if info["taken_by"]:
        t = info["taken_by"]
        raise NameTaken("%s cannot come back under its old name: active character #%s %s has it now. Give it a new name "
                        "(for example %s)." % (ch["name"], t["id"], t["name"], info["suggestion"] or "another name"),
                        dict(_name_rules(), characters=[info]))
    return None


def _name_race(e):
    """True when a write failed because an active character took the name after the check (the restore block's own
    check, or the unique index ux_character_base_active_name_ci)."""
    t = str(e)
    return "an active character already has this name" in t or "ux_character_base_active_name_ci" in t


def _restore_write(ctx, ch, exclude, write):
    """write(); when the name was taken between the check and the write, 409 name_taken like the check."""
    try:
        return write()
    except common.RebornError as e:
        if not _name_race(e):
            raise
        _restore_name(ctx, dict(ch, name=str((ctx.body or {}).get("new_name") or "").strip() or ch["name"]), exclude)
        raise


def _swap_partner(ctx, cid, name=None, with_id=None):
    """(character row, account, deleted character entry, active character in the same realm or None). MULTICHAR: with
    several active characters the partner is the one named (the swap's confirm) or given by id (?with=); else the only
    one, or the first by id."""
    ch = _char_account(ctx, cid)
    a = _account(ctx, ch["account_id"])
    me = next((c for c in a["characters"] if c["id"] == int(cid)), None)
    actives = [c for c in a["characters"] if c["state"] == "active" and me and c.get("realm") == me.get("realm")]
    act = next((c for c in actives if with_id and c["id"] == int(with_id)), None) or \
        next((c for c in actives if name and c["name"] == name), None) or (actives[0] if actives else None)
    return ch, a, me, act


@M.get(r"lifecycle/(\d+)/name-check")
def lifecycle_name_check(ctx, cid):
    """GET /api/m/character/lifecycle/<cid>/name-check[?swap=1] - CHARNAMES: can this deleted character come back under
    its name? {id, name, taken_by: {id, name} | null, suggestion, rule, min, max}. With swap=1 the account's active
    character (deleted by the swap in the same transaction) does not count."""
    w = ctx.q("with")
    ch, _a, me, act = _swap_partner(ctx, cid, with_id=int(w) if w and w.isdigit() else None)
    if w and (not w.isdigit() or not act or act["id"] != int(w)):
        raise Bad("character #%s is not an active character of this account in the realm" % w)
    if ch["state"] != "deleted":
        raise Bad("%s is not a deleted character" % ch["name"])
    exclude = [int(cid)] + ([act["id"]] if ctx.q("swap") == "1" and act else [])
    return dict(_name_rules(), **_name_info(_rb(ctx).pg, cid, ch["name"], exclude))


@M.post(r"lifecycle/(\d+)/(delete|restore)")
def lifecycle(ctx, cid, op):
    """POST /api/m/character/lifecycle/<cid>/delete|restore {confirm: name} - delete a character the game's way
    (kept, restorable at any age: NODELETE, nothing purges it) or restore it. Account must be logged out.
    CHARNAMES: restore takes {new_name}; when the old name is taken by an active character and no new name is given,
    409 {name_taken} (nothing written)."""
    ch = _char_account(ctx, cid)
    aid = ch["account_id"]
    a = _account(ctx, aid)
    if op == "delete" and str((ctx.body or {}).get("confirm") or "") != ch["name"]:
        raise Bad("type the character's name to confirm the delete")
    _refuse_deleted(a, "%s %s" % (op, ch["name"]))       # SOFTDEL-NAMES: Restore the account first (names, prompt)
    _online_refuse(a, "%s %s" % (op, ch["name"]))
    new_name = _restore_name(ctx, ch, [int(cid)]) if op == "restore" else None
    sql = _tombstone_sql(aid, cid) if op == "delete" else _restore_sql(aid, cid, new_name)
    what = ("delete character %s (kept, restorable any time)" % ch["name"] if op == "delete"
            else "restore deleted character %s as %s (renamed: its old name is taken)" % (ch["name"], new_name) if new_name
            else "restore deleted character %s" % ch["name"])
    # character_base.* / accounts.*: the table-level rule. The lifecycle columns are read-only for single edits; this
    # route writes them only with the server's own statements (module docstring).
    r = _restore_write(ctx, ch, [int(cid)], lambda: ctx.rows_write(
        _lifecycle_scope(aid, [cid]), what, lambda before: [_offline_sql(aid), sql],
        fields=["character_base.*", "accounts.*"], applies="next_login", target="character " + ch["name"]))
    r["account"] = _account(ctx, aid)
    if new_name:
        r["renamed"] = {"id": int(cid), "from": ch["name"], "to": new_name}
    return r


@M.post(r"lifecycle/(\d+)/swap")
def lifecycle_swap(ctx, cid):
    """POST /api/m/character/lifecycle/<cid>/swap {confirm: active character's name, new_name?} - W4A: restore a deleted
    character while the account has its slots full in the realm (MULTICHAR: the confirm names which active one): the
    active one is deleted the game's way first (kept, restorable any time), then this one is restored, in one transaction.
    CHARNAMES: the same name rules as Restore (the swapped-out character does not hold its name)."""
    ch, a, me, act = _swap_partner(ctx, cid, name=str((ctx.body or {}).get("confirm") or ""))
    aid = ch["account_id"]
    if not me or me["state"] != "deleted":
        raise Bad("%s is not a deleted character" % ch["name"])
    if not act:
        raise Bad("no active character to swap with: use Restore")
    if str((ctx.body or {}).get("confirm") or "") != act["name"]:
        names = [c["name"] for c in a["characters"] if c["state"] == "active" and c.get("realm") == me.get("realm")]
        raise Bad("type %s to confirm: it is deleted (kept, restorable any time) so %s can come back" % (
            act["name"] if len(names) == 1 else "the name of one of " + ", ".join(names), ch["name"]))
    _refuse_deleted(a, "swap %s for %s" % (act["name"], ch["name"]))     # SOFTDEL-NAMES
    _online_refuse(a, "swap %s for %s" % (act["name"], ch["name"]))
    new_name = _restore_name(ctx, ch, [int(cid), act["id"]])
    stmts = [_offline_sql(aid), _tombstone_sql(aid, act["id"]), _restore_sql(aid, cid, new_name)]
    r = _restore_write(ctx, ch, [int(cid), act["id"]], lambda: ctx.rows_write(
        _lifecycle_scope(aid, [act["id"], int(cid)]),
        "swap characters: delete %s (kept, restorable), restore %s%s" % (
            act["name"], ch["name"], " as %s (renamed: its old name is taken)" % new_name if new_name else ""),
        lambda before: stmts, fields=["character_base.*", "accounts.*"], applies="next_login",
        target="character " + ch["name"]))
    r["account"] = _account(ctx, aid)
    if new_name:
        r["renamed"] = {"id": int(cid), "from": ch["name"], "to": new_name}
    return r


# ------------------------------------------------------------------ account delete
_SCHEMA_CACHE = {}


def _fk_graph(ctx):
    """Every foreign key of the public schema: [(child, [cols], parent, [pcols], deltype)] (read from pg_constraint;
    cached per database for 10 minutes - the schema only changes with a server update)."""
    import time
    key = ("fk", _rb(ctx).db)
    hit = _SCHEMA_CACHE.get(key)
    if hit and time.time() - hit[0] < 600:
        return hit[1]
    rows = _rb(ctx).pg.json("""(SELECT coalesce(json_agg(json_build_object(
        'child', cl.relname, 'parent', pl.relname, 'del', c.confdeltype,
        'cols', (SELECT json_agg(a.attname ORDER BY k.n) FROM unnest(c.conkey) WITH ORDINALITY k(attnum, n)
                 JOIN pg_attribute a ON a.attrelid = c.conrelid AND a.attnum = k.attnum),
        'pcols', (SELECT json_agg(a.attname ORDER BY k.n) FROM unnest(c.confkey) WITH ORDINALITY k(attnum, n)
                  JOIN pg_attribute a ON a.attrelid = c.confrelid AND a.attnum = k.attnum))), '[]')
      FROM pg_constraint c JOIN pg_class cl ON cl.oid = c.conrelid JOIN pg_class pl ON pl.oid = c.confrelid
      JOIN pg_namespace n ON n.oid = cl.relnamespace WHERE c.contype = 'f' AND n.nspname = 'public')""")
    _SCHEMA_CACHE[key] = (time.time(), rows)
    return rows


def _table_meta(ctx, tables):
    """{table: {pk: [cols], always_identity: bool}}"""
    if not tables:
        return {}
    names = ", ".join(lit(t) for t in tables)
    rows = _rb(ctx).pg.json("""(SELECT coalesce(json_object_agg(c.relname, json_build_object(
        'pk', (SELECT json_agg(a.attname ORDER BY array_position(i.indkey::int2[], a.attnum)) FROM pg_index i
               JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = ANY(i.indkey) WHERE i.indrelid = c.oid AND i.indisprimary),
        'always_identity', EXISTS (SELECT 1 FROM pg_attribute a WHERE a.attrelid = c.oid AND (a.attidentity = 'a' OR a.attgenerated <> '')
                                   AND NOT a.attisdropped))), '{}')
      FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = 'public' AND c.relname IN (%s))""" % names)
    return rows or {}


def _jobj(pairs):
    """jsonb object from 'key, value' pairs, chunked (a PostgreSQL function takes at most 100 arguments)."""
    if not pairs:
        return "'{}'::jsonb"
    return " || ".join("jsonb_build_object(%s)" % ", ".join(pairs[i:i + 40]) for i in range(0, len(pairs), 40))


def _gtable(t):
    try:
        return common.GLOSSARY.table(t) or {}
    except NotFound:
        return {}


def _in(cols, pcols, parent, where):
    lhs = "(%s)" % ", ".join(ident(c) for c in cols) if len(cols) > 1 else ident(cols[0])
    rhs = ", ".join(ident(c) for c in pcols)
    return "%s IN (SELECT %s FROM %s WHERE %s)" % (lhs, rhs, parent, where)


# Evidence the server keeps per player, one row per settled kill, loot pick-up, claim or sealed pet. These are what stop
# a plain delete of any account that has ever killed a monster. A WIPE removes them with the account: nothing else
# reads them once the account is gone (they only stop a kill or a claim being paid twice). Anything NOT on this list
# (guild leadership, other players' rows) still blocks a wipe, so a wipe never touches another player's data.
WIPE_EVIDENCE = {
    "monster_death_reward_settlements", "monster_death_pet_experience", "monster_loot_pickup_claims",
    "online_award_claim_settlements", "faction_crier_daily_claims", "faction_crier_exchange_settlements",
    "faction_crier_weekly_reclaims", "medusa_completion_reward_members", "wonderland_boss_loot_claims",
    "character_title_ownership", "sealed_pet_items",
}
# Undo cannot put these back: a trigger rejects the insert (guard_online_award_claim_insert). They stay in the backup file.
WIPE_NO_UNDO = {"online_award_claim_settlements"}
WIPE_FUNCTION = "public.gwadmin_wipe_account_evidence(integer)"      # sql/wipe-account-evidence.sql; the editor's role cannot delete evidence itself


def _delete_plan(ctx, aid, preview=False):
    """What DELETE FROM accounts WHERE id = <aid> removes (the ON DELETE CASCADE closure, parents first), what keeps a
    row pointing at it (RESTRICT / NO ACTION = evidence: blocks the delete), and what only loses its link (SET NULL)."""
    fks = _fk_graph(ctx)
    where, seq = _cascade_closure(fks, aid)
    meta = _table_meta(ctx, seq)
    return _delete_plan_counts(ctx, fks, where, seq, meta, preview)


def _cascade_closure(fks, aid, root="accounts"):
    """W23: the ON DELETE CASCADE closure from accounts #aid (no row counts, so it needs no table rights):
    ({table: condition}, [tables parents first]). NODELETE: root="character_base" starts from character #aid instead."""
    where = {root: "id = %d" % int(aid)}
    parents = {root: []}
    changed = True
    while changed:                               # closure over ON DELETE CASCADE
        changed = False
        for f in fks:
            if f["del"] != "c" or f["parent"] not in where:
                continue
            cond = _in(f["cols"], f["pcols"], f["parent"], where[f["parent"]])
            if f["child"] not in where:
                where[f["child"]] = cond
                parents[f["child"]] = [f["parent"]]
                changed = True
            elif cond not in where[f["child"]] and f["child"] != f["parent"]:
                where[f["child"]] = "(%s) OR (%s)" % (where[f["child"]], cond)
                parents[f["child"]].append(f["parent"])
                changed = True
            if len(where[f["child"]]) > 6000:
                raise Bad("the cascade from %s is too deep to plan safely" % root)
    # parents first
    done, seq = set(), []
    pending = [t for t in where]
    for _ in range(len(pending) + 2):
        for t in list(pending):
            if all(p in done or p == t for p in parents.get(t, [])):
                seq.append(t)
                done.add(t)
                pending.remove(t)
    if pending:
        raise Bad("cannot order the cascade tables (%s)" % ", ".join(pending))
    return where, seq


def _delete_plan_counts(ctx, fks, where, seq, meta, preview):
    counts = _rb(ctx).pg.json(_jobj(["%s, (SELECT count(*) FROM %s WHERE %s)" % (lit(t), t, where[t]) for t in seq]))
    blockers, setnull = [], []
    for f in fks:
        if f["parent"] in where and f["del"] in ("r", "a") and f["child"] not in where:
            blockers.append(f)
        elif f["parent"] in where and f["del"] == "n":
            setnull.append(f)
    bc = _rb(ctx).pg.json(_jobj(["%s, (SELECT count(*) FROM %s WHERE %s)" % (lit(str(i)), f["child"], _in(f["cols"], f["pcols"], f["parent"], where[f["parent"]]))
                                 for i, f in enumerate(blockers)])) if blockers else {}
    bcounts = [bc.get(str(i), 0) for i in range(len(blockers))]
    block = []
    ev_conds = {}                                # evidence table -> every condition that ties its rows to this account
    for f, n in zip(blockers, bcounts or []):
        if f["child"] in WIPE_EVIDENCE:
            ev_conds.setdefault(f["child"], []).append(_in(f["cols"], f["pcols"], f["parent"], where[f["parent"]]))
        if n:
            g = _gtable(f["child"])
            block.append({"table": f["child"], "rows": n, "references": f["parent"],
                          "what": g.get("description") or g.get("label") or "", "why": "evidence the server keeps (FOREIGN KEY "
                          "... ON DELETE %s)" % ("RESTRICT" if f["del"] == "r" else "NO ACTION")})
    rows = {t: counts.get(t, 0) for t in seq}
    nr = [t for t in seq if meta.get(t, {}).get("always_identity") and rows.get(t)]
    nopk = [t for t in seq if not (meta.get(t) or {}).get("pk")]
    # ---- the wipe: the account plus its evidence rows
    ev_where = {t: " OR ".join("(%s)" % c for c in cs) for t, cs in ev_conds.items()}
    ev_tables = sorted(ev_where)
    ev_meta = _table_meta(ctx, ev_tables)
    ev_counts = _rb(ctx).pg.json(_jobj(["%s, (SELECT count(*) FROM %s WHERE %s)" % (lit(t), t, ev_where[t]) for t in ev_tables])) if ev_tables else {}
    hard = [x for x in block if x["table"] not in WIPE_EVIDENCE]
    # rows in other tables that point at the evidence rows would block deleting them
    for f in fks:
        if f["parent"] in ev_where and f["child"] not in where and f["child"] not in ev_where and f["del"] in ("r", "a", "c"):
            hard.append({"table": f["child"], "rows": 0, "references": f["parent"], "what": "points at evidence rows that a wipe removes",
                         "why": "unexpected foreign key; not wiped"})
    ev_nr = [t for t in ev_tables if ev_counts.get(t) and ((ev_meta.get(t) or {}).get("always_identity") or t in WIPE_NO_UNDO)]
    needs_fn = any(ev_counts.get(t) for t in ev_tables)
    fn_ok = bool(_rb(ctx).pg.json("to_json(to_regprocedure(%s) IS NOT NULL)" % lit(WIPE_FUNCTION))) if needs_fn else True
    ev_nopk = [t for t in ev_tables if ev_counts.get(t) and not (ev_meta.get(t) or {}).get("pk")]
    wipe = {"tables": [{"table": t, "rows": ev_counts.get(t, 0), "label": _gtable(t).get("description") or t, "undo": t not in ev_nr}
                       for t in ev_tables if ev_counts.get(t)],
            "hard_blockers": hard, "not_restorable": ev_nr, "no_pk": ev_nopk,
            "can_wipe": not hard and not nopk and not ev_nopk and fn_ok, "needs_function": needs_fn, "function_installed": fn_ok,
            "total_rows": sum(rows.values()) + sum(ev_counts.get(t, 0) for t in ev_tables)}
    plan = {"tables": [{"table": t, "rows": rows[t], "label": _gtable(t).get("description") or t,
                        "undo": t not in nr} for t in seq if rows[t]],
            "blockers": block, "set_null": [{"table": f["child"], "column": ", ".join(f["cols"])} for f in setnull],
            "not_restorable": nr, "no_pk": nopk, "can_delete": not block and not nopk,
            "total_rows": sum(rows.values()), "wipe": wipe}
    if preview:
        return plan
    plan["_where"], plan["_seq"], plan["_meta"] = where, seq, meta
    plan["_ev_where"], plan["_ev_meta"], plan["_ev_tables"] = ev_where, ev_meta, [t for t in ev_tables if ev_counts.get(t)]
    return plan


@M.post(r"account/(\d+)/delete")
def account_delete(ctx, aid):
    """POST /api/m/character/account/<id>/delete {confirm: username, mode: "soft"|"delete"|"wipe"|"retire"}
    soft:   (W4A, the admin 2026-11-12, the default) hidden and unusable: accounts.status = 2 (login refused like a ban), the
            name is held, a row in account_deletions with purge_after = infinity (NODELETE, the admin 26 Nov: kept until
            someone deletes it by hand with Delete permanently = the complete delete). Restore brings it back any time.
    delete: the account and every row that cascades from it, for good (backup first; Undo re-inserts the rows). Refused
            while online or while evidence rows reference the account.
    wipe:   the same, plus the account's kill / loot / claim evidence rows (WIPE_EVIDENCE). Still refused while online
            or while anything outside that list points at the account (a guild it leads).
    retire: what the game itself allows: delete the active characters the game's way (kept, restorable) and ban
            the account (the ban needs the round-2 server). Works when evidence blocks a permanent delete."""
    aid = int(aid)
    a = _account(ctx, aid)
    b = ctx.body or {}
    if str(b.get("confirm") or "") != a["username"]:
        raise Bad("type the account's user name to confirm")
    _online_refuse(a, "delete account")
    mode = b.get("mode") or "delete"
    ready = _w4_ready(ctx)
    if mode == "soft":
        if not (ready.get("holds") and ready.get("deletions")):
            raise Refused("Delete (restorable) " + AH.NEEDS_SERVER)
        _refuse_deleted(a, "delete")
        # SOFTDEL-NAMES (the admin 25 Nov, eo8): the active characters' names are free at once (name_released_at); Undo
        # takes them back only while nobody has reused one (the name index stops it otherwise, nothing written)
        release = bool(ready.get("names"))
        freed = [c["name"] for c in a["characters"] if c["state"] == "active"] if release else []
        stmts = [_offline_sql(aid)] + AH.soft_delete_sql(aid, a["username"], a["status"], release_names=release)
        scope = [_acc_scope(aid), common.scope(AH.DELETIONS, "account_id = %d" % aid, pk=["account_id"], counters=[], ignore=[]),
                 _hold_scope(a["username"])] + ([_names_scope(a)] if release else [])
        r = ctx.rows_write(scope, "delete account %s (kept, restorable until deleted permanently)%s" % (
                               a["username"], "; character names freed: " + ", ".join(freed) if freed else ""),
                           lambda before: stmts, fields=["accounts.status"] + (["character_base.*"] if release else []),
                           applies="now", target="account " + a["username"])
        r["account"] = _account(ctx, aid)
        r["note"] = ("Account %s is deleted: nobody can log in with it and its name cannot be registered again.%s It is kept: "
                     "Restore it any time from the account list (Show deleted). Nothing removes it unless someone uses Delete "
                     "permanently on it.%s" % (
                         a["username"],
                         (" Its character names (%s) are free for new characters now; if one is taken before a Restore, the "
                          "Restore asks for a new name." % ", ".join(freed)) if freed else
                         "" if release else " Its characters keep their names (this database has no "
                         "migration 20261125_252 yet).", ""))
        r["names_freed"] = freed
        return r
    _refuse_deleted(a, "%s" % mode) if mode == "retire" else None
    if mode == "retire":
        active = [c["id"] for c in a["characters"] if c["state"] == "active"]
        stmts = [_offline_sql(aid)] + [_tombstone_sql(aid, c) for c in active] + ["UPDATE accounts SET status = 1 WHERE id = %d" % aid]
        r = ctx.rows_write(_lifecycle_scope(aid, [c["id"] for c in a["characters"]]),
                           "retire account %s: delete %d character%s the game's way (kept, restorable) and ban" % (
                               a["username"], len(active), "" if len(active) == 1 else "s"),
                           lambda before: stmts, fields=["character_base.*", "accounts.status"], applies="next_login",
                           target="account " + a["username"])
        r["account"] = _account(ctx, aid)
        r["note"] = ("" if a["ban_effective"] else "The server running now (stock) ignores the ban flag; the characters are "
                     "deleted, but the player could log in and make a new one until the round-2 update is installed.")
        return r
    if mode not in ("delete", "wipe"):
        raise Bad("mode must be delete, wipe or retire")
    plan = _delete_plan(ctx, aid)
    wipe = mode == "wipe"
    if wipe and not plan["wipe"]["can_wipe"]:
        hb = plan["wipe"]["hard_blockers"]
        if not hb and not plan["wipe"]["function_installed"]:
            raise Refused("Wipe needs one small database function that is not installed yet (sql/wipe-account-evidence.sql; "
                          "deploy-editor-changes.sh installs it). Nothing was changed.")
        raise Refused("account %s cannot be wiped: %s. Take that off the account first (for a guild: transfer or disband it in the "
                      "Guild editor), then wipe again." % (a["username"], "; ".join(
                          "%s: %d row%s" % (x["table"], x["rows"], "" if x["rows"] == 1 else "s") + (" (%s)" % x["what"] if x.get("what") else "")
                          for x in hb) or "tables without a primary key"))
    if not wipe and plan["blockers"]:
        raise Refused("account %s cannot be deleted for good: evidence rows point at it (%s). The editor never deletes "
                      "evidence. Use 'Retire' instead: it deletes the characters the game's way and bans the account." % (
                          a["username"], "; ".join("%s: %d row%s" % (x["table"], x["rows"], "" if x["rows"] == 1 else "s")
                                                    for x in plan["blockers"])))
    if plan["no_pk"]:
        raise Refused("tables without a primary key would cascade (%s): Undo could not restore them" % ", ".join(plan["no_pk"]))
    where, seq, meta = plan["_where"], plan["_seq"], plan["_meta"]
    ev_tables = plan["_ev_tables"] if wipe else []
    where = dict(where)
    meta = dict(meta)
    for t in ev_tables:                          # the evidence goes last in the scope: it points at the account and its characters
        where[t], meta[t] = plan["_ev_where"][t], plan["_ev_meta"][t]
    seq = seq + ev_tables
    not_restorable = plan["not_restorable"] + (plan["wipe"]["not_restorable"] if wipe else [])
    # tables whose identity column is GENERATED ALWAYS cannot be re-inserted by Undo; they are copied to an extra backup
    keep = [t for t in seq if t not in not_restorable]
    scope = []
    for t in keep:
        pk = meta[t]["pk"]
        if t == "accounts":
            scope.append(_acc_scope(aid, ignore=[]))
        else:
            scope.append(common.scope(t, where[t], pk=pk, counters=[], ignore=[]))
    extra = {}
    if not_restorable:
        rb = _rb(ctx)
        extra = rb.pg.json("json_build_object(%s)" % ", ".join(
            "%s, (SELECT coalesce(json_agg(to_jsonb(x)), '[]') FROM %s x WHERE %s)" % (lit(t), t, where[t])
            for t in not_restorable))
        rb._backup("account-%s-extra" % a["username"], extra, datetime.datetime.now())
    chars = ", ".join(c["name"] for c in a["characters"]) or "no characters"
    total = plan["wipe"]["total_rows"] if wipe else plan["total_rows"]
    stmts = ([_offline_sql(aid)] + (["SELECT %s" % WIPE_FUNCTION.replace("(integer)", "(%d)" % aid)] if ev_tables else []) +
             ["DELETE FROM accounts WHERE id = %d" % aid])
    if ready.get("holds"):
        # W4A: a deleted name can never be registered again (first-login registration and the sign-up site check it)
        stmts.append(AH.hold_insert_sql(a["username"], aid, "deleted", "%s in the editor" % mode))
        scope.append(_hold_scope(a["username"]))
    r = ctx.rows_write(scope, "%s account %s for good (%s; %d rows)" % ("WIPE" if wipe else "DELETE", a["username"], chars, total),
                       lambda before: stmts, fields=["accounts.*"], applies="now", target="account " + a["username"])
    r["deleted"] = {"tables": plan["tables"] + (plan["wipe"]["tables"] if wipe else []), "not_restorable": not_restorable,
                    "set_null": plan["set_null"]}
    r["note"] = ("Account %s and its rows are gone%s. Undo in the change log puts them back%s." % (
        a["username"], " (with its kill, loot and claim records)" if wipe else "",
        (" (except %s: kept in the backup folder)" % ", ".join(not_restorable)) if not_restorable else ""))
    return r


# ------------------------------------------------------------------ W23: delete an account COMPLETELY (+ one-click Restore)
def _full_plan(ctx, aid, a=None):
    """What a complete delete of account #aid removes (modules/_account_purge.py), what stays and why, what blocks it.
    Reads no row counts until the editor's rights are known, so a missing grant is reported, not a crash."""
    rb = _rb(ctx)
    a = a or _account(ctx, aid)
    aid = int(aid)
    fks = _fk_graph(ctx)
    cwhere, cseq = _cascade_closure(fks, aid)
    # the evidence tables point at the account / its characters with RESTRICT foreign keys (character.WIPE_EVIDENCE)
    ev = {}
    for f in fks:
        if f["parent"] in cwhere and f["child"] in WIPE_EVIDENCE and f["child"] not in cwhere:
            ev.setdefault(f["child"], []).append(_in(f["cols"], f["pcols"], f["parent"], cwhere[f["parent"]]))
    ev_where = {t: " OR ".join("(%s)" % c for c in cs) for t, cs in ev.items()}
    cids = [c["id"] for c in a["characters"]]
    pids = rb.pg.json("(SELECT coalesce(jsonb_agg(id ORDER BY id), '[]') FROM character_pets WHERE user_id IN (%s))"
                      % (", ".join(str(int(x)) for x in cids) or "NULL")) or []
    covered, kept, unreviewed = AP.classify(rb.pg.json(AP.columns_sql()) or [])
    id_where = AP.id_conditions(covered, aid, cids, pids)
    where, order = AP.merge_plan(cwhere, cseq, ev_where, id_where)
    rights = AP.missing_rights(rb, order + ["public.account_username_holds"])
    plan = {"account": {"id": aid, "username": a["username"], "characters": [c["name"] for c in a["characters"]],
                        "online": a["online"], "deleted": a.get("deleted")},
            "rights": rights, "kept": kept, "unreviewed": unreviewed, "archive_schemas": list(AP.ARCHIVE_SCHEMAS),
            "blockers": [], "tables": [], "total_rows": 0, "writable": bool(rb.writable)}
    if rights:
        plan["can_delete"] = False
        plan["blockers"].append("this editor's database login may not %s. The lead runs editor/sql/w23-account-delete-grants.sql "
                                "once (as postgres), then the complete delete works here." % "; ".join(rights))
        return plan, None
    # rows of OTHER tables that point at the set with a RESTRICT / NO ACTION key and are not part of it (a guild this
    # account's character leads): another player depends on them, so the delete is refused until they are moved
    for f in fks:
        pq, cq = AP.qualify(f["parent"]), AP.qualify(f["child"])
        if pq in where and cq not in where and f["del"] in ("r", "a"):
            n = rb.pg.json("(SELECT to_jsonb(count(*)) FROM %s WHERE %s)" % (AP.qsql(cq), _in(f["cols"], f["pcols"], AP.qsql(pq), where[pq])))
            if n:
                g = _gtable(f["child"])
                plan["blockers"].append("%s: %d row%s (%s) point at it. %s" % (
                    f["child"], n, "" if n == 1 else "s", g.get("description") or g.get("label") or "another player's data",
                    "Transfer or disband the guild in the Guild editor first." if f["child"] == "guilds" else "Remove that first."))
    lead = rb.pg.json("(SELECT coalesce(jsonb_agg(jsonb_build_object('id', id, 'name', name)), '[]') FROM guilds WHERE lord_character_id IN (%s))"
                      % (", ".join(str(int(x)) for x in cids) or "NULL")) if cids else []
    for gd in lead or []:
        msg = "a character of this account leads the guild %s (#%s): transfer or disband it in the Guild editor first." % (gd.get("name"), gd.get("id"))
        if msg not in plan["blockers"]:
            plan["blockers"].append(msg)
    if a["online"]:
        plan["blockers"].append("the account is logged in: log it out first.")
    ids = ", ".join(str(int(x)) for x in cids) or "NULL"
    # W23: rows shared with ANOTHER player go too (marriage, mentor, friend list); an online partner's game session holds
    # its copy in memory and could write it back, so the delete waits until those players are logged out
    partners = rb.pg.json("""(SELECT coalesce(jsonb_agg(DISTINCT c.name), '[]') FROM character_base c JOIN accounts pa ON pa.id = c.account_id
        WHERE c.account_id <> %d AND (c.checkpoint_owner_id IS NOT NULL OR pa.login_status <> 0 OR pa.login_presence_token IS NOT NULL)
          AND c.id IN (%s))""" % (aid, " UNION ".join(q % {"ids": ids} for q in AP.PARTNER_SQL if AP.exists(rb, q)) or "SELECT NULL::int")) if cids else []
    if partners:
        plan["blockers"].append("linked players are online (%s): the marriage, mentor or friend-list rows they share with this "
                                "account would be removed under them. Wait until they log out." % ", ".join(partners))
    # W23: server events for the account's characters not delivered yet (a dispatcher would keep retrying them)
    pending = rb.pg.json("""(SELECT to_jsonb(count(*)) FROM outbox_events WHERE delivered_at IS NULL AND poisoned_at IS NULL
        AND (aggregate_key ~ ('^character:(' || %s || ')(:|$)') OR aggregate_key ~ ('^%d:')))""" % (
        lit("|".join(str(int(x)) for x in cids) or "0"), aid)) if AP.exists(rb, "SELECT 1 FROM outbox_events") else 0
    if pending:
        plan["blockers"].append("%d server event%s for this account %s not delivered yet: start the game server and let it finish "
                                "them, then delete." % (pending, "" if pending == 1 else "s", "is" if pending == 1 else "are"))
    counts = rb.pg.json(_jobj(["%s, (SELECT count(*) FROM %s x WHERE %s)" % (lit(t), AP.qsql(t), where[t]) for t in order]))
    for t in order:
        n = int(counts.get(t) or 0)
        if n:
            g = _gtable(t.split(".", 1)[1]) if t.startswith("public.") else {}
            why = ("cascade" if t.split(".", 1)[1] in cwhere and t.startswith("public.") else
                   "evidence" if t.split(".", 1)[1] in ev_where else "sign-up site" if t.startswith("signup.") else "by number")
            plan["tables"].append({"table": t, "rows": n, "why": why, "label": g.get("description") or g.get("label") or ""})
    plan["total_rows"] = sum(x["rows"] for x in plan["tables"])
    plan["can_delete"] = not plan["blockers"] and bool(rb.writable)
    return plan, {"where": where, "order": order, "fks": fks}


@M.get(r"account/(\d+)/full-delete-plan")
def account_full_delete_plan(ctx, aid):
    """GET /api/m/character/account/<id>/full-delete-plan - W23: what Delete completely would remove (every table and
    row count), what it keeps and why, and what blocks it (logged in, a guild it leads, missing database rights)."""
    return _full_plan(ctx, aid)[0]


@M.post(r"account/(\d+)/full-delete")
def account_full_delete(ctx, aid):
    """POST /api/m/character/account/<id>/full-delete {confirm: username} - W23: remove the account, all its characters,
    everything that hangs off them and its sign-up site rows, after writing every row to one backup file. Refused
    while the account is logged in. Restore: POST full-deletes/restore {file}."""
    rb = ctx.need_rb()
    if not rb.writable:
        raise Refused("this editor is read-only")
    aid = int(aid)
    a = _account(ctx, aid)
    if str((ctx.body or {}).get("confirm") or "") != a["username"]:
        raise Bad("type the account's user name to confirm")
    _online_refuse(a, "delete account completely")
    plan, inner = _full_plan(ctx, aid, a)
    if not plan["can_delete"]:
        raise Refused("account %s cannot be deleted completely: %s Nothing was changed." % (a["username"], " ".join(plan["blockers"])))
    where, order, fks = inner["where"], inner["order"], inner["fks"]
    stamp = datetime.datetime.now()
    with rb.lock:
        snap = AP.raw_rows(rb, where, order)
        cols = AP.insert_columns(rb, order + ["public.account_username_holds"])
        hold_key = AH.key(a["username"])
        holds = AP.raw_rows(rb, {"public.account_username_holds": "username_key = %s" % lit(hold_key)}, ["public.account_username_holds"]) \
            if _w4_ready(ctx).get("holds") else {}
        doc = {"kind": AP.KIND, "version": AP.VERSION, "database": rb.db, "created": stamp.isoformat(), "account_id": aid,
               "username": a["username"], "characters": [{"id": c["id"], "name": c["name"], "state": c["state"]} for c in a["characters"]],
               "tables": [{"table": t, "rows": snap[t][0], "columns": cols.get(t) or [], "json": snap[t][1]} for t in order],
               "total_rows": sum(snap[t][0] for t in order), "hold_key": hold_key if holds else None,
               "holds_json": holds.get("public.account_username_holds", (0, "[]"))[1] if holds else "[]",
               "holds_columns": cols.get("public.account_username_holds") or []}
        path = AP.write_backup(rb.backup_dir, doc)
        hold = AH.hold_insert_sql(a["username"], aid, "deleted", "deleted completely in the editor") if holds is not None and _w4_ready(ctx).get("holds") else ""
        lines = ["BEGIN;", "SET LOCAL lock_timeout = '5s';", "SET LOCAL statement_timeout = '%ds';" % AP.TIMEOUT, rb.db_guard_sql(),
                 "SELECT 1 FROM public.accounts WHERE id = %d FOR UPDATE;" % aid,
                 "SELECT 1 FROM public.character_base WHERE account_id = %d ORDER BY id FOR UPDATE;" % aid,
                 AP.offline_sql(aid), AP.same_rows_guard_sql(where, {t: (snap[t][0], snap[t][2]) for t in order})]
        lines += AP.delete_statements(where, order, aid, a["username"], hold)
        lines += [AP.count_guard_sql(where, {t: 0 for t in order}, "rows of the account are still there"),
                  AP.fk_guard_sql(AP.fk_pairs(rb, order)), "COMMIT;"]
        try:
            rb.pg.run("\n".join(x for x in lines if x) + "\n", timeout=AP.TIMEOUT)
        except Exception:
            try:
                os.remove(path)
            except OSError:
                pass
            raise
    chars = ", ".join(c["name"] for c in a["characters"]) or "no characters"
    c = {"engine": "rows", "id": "rw-" + stamp.strftime("%Y%m%d-%H%M%S-%f"), "time": stamp.isoformat(timespec="seconds"),
         "database": rb.db, "character": "account " + a["username"], "cid": None, "action": "DELETE COMPLETELY account %s (%s; %d rows in %d tables)" % (
             a["username"], chars, doc["total_rows"], len([t for t in order if snap[t][0]])),
         "sql": [{"db": rb.db, "sql": "full delete of account #%d (backup %s)" % (aid, os.path.basename(path))}], "backup": path,
         "diff": {}, "output": "%d rows deleted" % doc["total_rows"], "undone": False, "module": "character", "applies": "now",
         "applies_text": common.APPLIES_TEXT.get("now", "now"), "tables": [t for t in order if snap[t][0]],
         "no_undo": "use Restore under Account > Deleted completely (backup %s)" % os.path.basename(path)}
    ctx.app.record_reborn_change(c)
    return {"change": common.public_change(c), "backup": os.path.basename(path), "rows": doc["total_rows"],
            "tables": [{"table": t, "rows": snap[t][0]} for t in order if snap[t][0]],
            "note": "Account %s%s and %d rows that belonged to it are gone, also from the sign-up site. The user name stays held. "
                    "Restore it any time from Deleted completely in the account list." % (
                        a["username"], (", its characters (%s)," % chars) if a["characters"] else " (no characters)", doc["total_rows"])}


@M.get("full-deletes")
def full_deletes(ctx):
    """GET /api/m/character/full-deletes - W23: the complete deletes this database has a backup for (newest first), and
    whether each account could be restored now."""
    rb = _rb(ctx)
    out = AP.list_backups(rb.backup_dir, rb.db)
    if out:
        ids = ", ".join(str(int(x["account_id"])) for x in out)
        exist = set(rb.pg.json("(SELECT coalesce(jsonb_agg(id), '[]') FROM accounts WHERE id IN (%s))" % ids) or [])
        cids = ", ".join(str(int(x["character_id"])) for x in out if x.get("character_id")) or "NULL"
        cexist = set(rb.pg.json("(SELECT coalesce(jsonb_agg(id), '[]') FROM character_base WHERE id IN (%s))" % cids) or [])
        for x in out:
            if x.get("kind") == AP.KIND_CHAR:       # NODELETE: one permanently deleted character
                x["restored"] = x["character_id"] in cexist
                x["account_exists"] = x["account_id"] in exist
            else:
                x["restored"] = x["account_id"] in exist
    return {"backups": out, "writable": bool(rb.writable)}


@M.post("full-deletes/restore")
def full_delete_restore(ctx):
    """POST /api/m/character/full-deletes/restore {file} - W23: put a completely deleted account back from its backup
    (every row, with its own numbers), in one transaction. Refused when the account number, the user name or a
    character name has been taken since."""
    rb = ctx.need_rb()
    if not rb.writable:
        raise Refused("this editor is read-only")
    doc, path = AP.load_backup(rb.backup_dir, (ctx.body or {}).get("file"), rb.db)
    if doc.get("kind") == AP.KIND_CHAR:            # NODELETE: one permanently deleted character
        return _char_full_restore(ctx, rb, doc, path)
    aid, user = int(doc["account_id"]), doc["username"]
    taken = rb.pg.json("""(SELECT jsonb_build_object(
        'id', EXISTS (SELECT 1 FROM accounts WHERE id = %d),
        'name', (SELECT jsonb_agg(id) FROM accounts WHERE lower(username) = lower(%s))))""" % (aid, lit(user)))
    if taken.get("id"):
        raise Refused("account #%d exists again (restored already, or a new account got that number). Nothing was changed." % aid)
    if taken.get("name"):
        raise Refused("the user name %s is used by account #%s now. Nothing was changed." % (user, taken["name"][0]))
    renames = _full_restore_names(rb.pg, doc, (ctx.body or {}).get("names") or {})
    tables = [t["table"] for t in doc["tables"]]
    rights = AP.missing_rights(rb, tables + ["public.account_username_holds"])
    if rights:
        raise Refused("this editor's database login may not %s. The lead runs editor/sql/w23-account-delete-grants.sql once." % "; ".join(rights))
    cur = AP.insert_columns(rb, tables)
    for t in doc["tables"]:
        if t["rows"] and t["table"] not in cur:
            raise Refused("table %s is not in this database any more; the backup cannot go back as it was" % t["table"])
    # the conditions of a restore are the ids in the backup: the account, its characters, their pets
    cids = [c["id"] for c in doc.get("characters") or []]
    pets = next((t for t in doc["tables"] if t["table"] == "public.character_pets"), None)
    pids = [int(r["id"]) for r in json.loads(pets["json"])] if pets and pets["rows"] else []
    covered, _k, _u = AP.classify(rb.pg.json(AP.columns_sql()) or [])
    idw = AP.id_conditions(covered, aid, cids, pids)
    fks = _fk_graph(ctx)
    cwhere, _seq = _cascade_closure(fks, aid)
    where = {}
    for t in tables:
        conds = [c for c in (idw.get(t), cwhere.get(t.split(".", 1)[1]) if t.startswith("public.") else None) if c]
        ev = [_in(f["cols"], f["pcols"], f["parent"], cwhere[f["parent"]]) for f in fks
              if t == "public." + f["child"] and f["child"] in WIPE_EVIDENCE and f["parent"] in cwhere]
        where[t] = " OR ".join("(%s)" % c for c in conds + ev) or "false"
    # NODELETE review: rows of a guild disbanded since are left out (characters come back guildless), other gone
    # parents refuse with their name; a guard after the inserts checks every restored row's parents
    ptables, dropped, n_out = _prepare_restore(rb, fks, doc["tables"])
    doc = dict(doc, tables=ptables)
    expect = {t["table"]: t["rows"] for t in doc["tables"]}
    stamp = datetime.datetime.now()
    with rb.lock:
        lines = ["BEGIN;", "SET LOCAL lock_timeout = '5s';", "SET LOCAL statement_timeout = '%ds';" % AP.TIMEOUT, rb.db_guard_sql()]
        # CHARNAMES: characters whose names active characters took meanwhile go back in under the names chosen on the
        # page (the backup rows are renamed in memory; the file stays as it was). ux_character_base_active_name_ci
        # still stops the whole transaction on any clash.
        lines += AP.restore_statements(_rename_in_backup(doc, renames))
        lines += [AP.count_guard_sql(where, expect, "the restored rows do not match the backup"),
                  AP.fk_guard_sql(AP.fk_pairs(rb, tables)), _orphan_guard_sql(_outside_parent_fks(rb, fks, tables), where),
                  "COMMIT;"]
        try:
            rb.pg.run("\n".join(x for x in lines if x) + "\n", timeout=AP.TIMEOUT)
        except common.RebornError as e:       # CHARNAMES: a name taken after the check -> ask again (409)
            if _name_race(e):
                _full_restore_names(rb.pg, doc, (ctx.body or {}).get("names") or {})
            raise
    c = {"engine": "rows", "id": "rw-" + stamp.strftime("%Y%m%d-%H%M%S-%f"), "time": stamp.isoformat(timespec="seconds"),
         "database": rb.db, "character": "account " + user, "cid": None,
         "action": "RESTORE completely deleted account %s (%d rows from %s)%s" % (
             user, doc["total_rows"] - n_out, os.path.basename(path),
             ("; renamed (old names taken): " + ", ".join("%s -> %s" % v for _c, v in sorted(renames.items())) if renames else "") +
             ("; left out: " + "; ".join(dropped) if dropped else "")),
         "sql": [{"db": rb.db, "sql": "restore of account #%d from %s" % (aid, os.path.basename(path))}], "backup": path,
         "diff": {}, "output": "%d rows restored" % (doc["total_rows"] - n_out), "undone": False, "module": "character",
         "applies": "now", "applies_text": common.APPLIES_TEXT.get("now", "now"), "tables": [t for t in tables if expect.get(t)],
         "no_undo": "to remove it again use Delete completely on the account"}
    ctx.app.record_reborn_change(c)
    names = [renames[x["id"]][1] if x["id"] in renames else x["name"] for x in doc.get("characters") or []]
    return {"change": common.public_change(c), "account": _account(ctx, aid), "rows": doc["total_rows"] - n_out,
            "renamed": [{"id": k, "from": v[0], "to": v[1]} for k, v in sorted(renames.items())], "rows_left_out": dropped,
            "note": "Account %s is back with its characters (%s) and %s (%d). The old password works.%s%s" % (
                user, ", ".join(names) or "none", "the rows it had" if dropped else "every row it had", doc["total_rows"] - n_out,
                " Renamed because their old names are taken: " + ", ".join("%s -> %s" % v for _c, v in sorted(renames.items())) + "."
                if renames else "", (" Left out because what they belonged to is gone: %s." % "; ".join(dropped)) if dropped else "")}


def _rename_in_backup(doc, renames):
    """A copy of a full-delete backup whose public.character_base rows carry the new names {cid: (old, new)}."""
    if not renames:
        return doc
    out = dict(doc)
    out["tables"] = []
    for t in doc["tables"]:
        if t["table"] == "public.character_base" and t["rows"]:
            rows = json.loads(t["json"])
            for r in rows:
                if int(r["id"]) in renames:
                    r["name"] = renames[int(r["id"])][1]
            t = dict(t, json=json.dumps(rows, ensure_ascii=False))
        out["tables"].append(t)
    return out


def _full_restore_names(pg, doc, chosen):
    """CHARNAMES: {cid: (old, new)} for the backup's ACTIVE characters whose names an active character has now, from
    `chosen` ({cid: new name}); raises NameTaken (with suggestions) when one is missing and Bad when one breaks the
    create-screen rules, clashes with an active character or with another chosen name. Deleted characters in the
    backup come back deleted and hold no name."""
    chosen = {int(k): str(v or "").strip() for k, v in (chosen or {}).items() if str(v or "").strip()}
    # SOFTDEL-NAMES: a backup of a soft-deleted account (the nightly purge) brings its characters back with
    # name_released_at set and the account still deleted: they hold no name now; account Restore asks later
    cb = next((t for t in doc.get("tables") or [] if t.get("table") == "public.character_base" and t.get("rows")), None)
    released = {int(r["id"]) for r in (json.loads(cb["json"]) if cb else []) if r.get("name_released_at")}
    act = [c for c in doc.get("characters") or [] if c.get("state") == "active" and int(c["id"]) not in released]
    renaming = {int(c["id"]) for c in act if chosen.get(int(c["id"])) and chosen[int(c["id"])] != c["name"]}
    # names the account's other characters keep: a chosen name may not repeat one of them
    picked = [c["name"].lower() for c in act if int(c["id"]) not in renaming]
    out, need = {}, []
    for c in act:
        cid = int(c["id"])
        if cid in renaming:
            clean, why = _new_name_problem(pg, chosen[cid])
            if why:
                raise Bad("%s: %s" % (c["name"], why))
            if clean.lower() in picked:
                raise Bad("two characters cannot both have the name %s" % clean)
            picked.append(clean.lower())
            out[cid] = (c["name"], clean)
            continue
        hold = _active_holder(pg, c["name"])
        if hold:
            need.append({"id": cid, "name": c["name"], "taken_by": hold})
    if need:
        for x in need:
            x["suggestion"] = _suggest_name(pg, x["name"], also=picked + [x["name"].lower()])
            picked.append((x["suggestion"] or "").lower())
        raise NameTaken("active characters now use the name%s %s: give %s a new name to restore the account. Nothing was "
                        "changed." % ("" if len(need) == 1 else "s", ", ".join(x["name"] for x in need),
                                      "it" if len(need) == 1 else "them"), dict(_name_rules(), characters=need))
    return out


@M.get("full-deletes/name-check")
def full_delete_name_check(ctx):
    """GET /api/m/character/full-deletes/name-check?file= - CHARNAMES: which characters of a completely deleted account
    cannot come back under their names. {characters: [{id, name, taken_by, suggestion}], rule, min, max}."""
    rb = ctx.need_rb()
    doc, _path = AP.load_backup(rb.backup_dir, ctx.q("file"), rb.db)
    try:
        _full_restore_names(rb.pg, doc, {})
    except NameTaken as e:
        return e.info
    return dict(_name_rules(), characters=[])


# ------------------------------------------------------------------ NODELETE: delete ONE deleted character permanently
# the admin 26 Nov: "online editor should keep old character and not auto delete but allow manual delete". Nothing removes a
# deleted character by itself any more; this is the manual way. It is the complete delete (modules/_account_purge.py)
# narrowed to one character that the game (or the editor) has already deleted: every row that cascades from its
# character_base row, its kill / loot / claim evidence, and every row in a reviewed column that holds its number or one
# of its pets' numbers. Foreign keys declared ON DELETE SET NULL keep their rows with the link cleared, exactly as the
# database would do on DELETE FROM character_base (a per-account login award claim stays claimed for the account; a
# marriage or pet audit row stays as history). The account and its other characters are not touched. One backup file
# first (kind character-full-delete, listed under Deleted completely); Restore puts the character back, still deleted,
# exactly as it was (cleared links too); then Restore or Swap in brings it into play.
NULL_PARENTS = ("character_base", "character_pets")        # SET NULL keys emulated with literal ids (others: refused)


def _char_scope(ctx, rb, aid, cid, pids, fks):
    """The rows a permanent delete of character #cid touches: ({qt: delete condition}, [qt parents first],
    [set-null entries {qt, col, ids, parent}], cascade where, evidence where, kept, unreviewed, odd SET NULL keys)."""
    cwhere, cseq = _cascade_closure(fks, cid, root="character_base")
    ev = {}
    for f in fks:
        if f["parent"] in cwhere and f["child"] in WIPE_EVIDENCE and f["child"] not in cwhere:
            ev.setdefault(f["child"], []).append(_in(f["cols"], f["pcols"], f["parent"], cwhere[f["parent"]]))
    ev_where = {t: " OR ".join("(%s)" % c for c in cs) for t, cs in ev.items()}
    ids = {"character_base": [int(cid)], "character_pets": sorted({int(x) for x in pids})}
    setnull, odd = [], []
    for f in fks:
        if f["del"] not in ("n", "d") or f["parent"] not in cwhere:
            continue
        if (f["del"] == "d" or f["child"] in cwhere or f["child"] in WIPE_EVIDENCE or f["parent"] not in NULL_PARENTS
                or len(f["cols"]) != 1 or f["pcols"] != ["id"]):
            odd.append("%s(%s) -> %s" % (f["child"], ", ".join(f["cols"]), f["parent"]))
            continue
        setnull.append({"qt": AP.qualify(f["child"]), "col": f["cols"][0], "ids": ids[f["parent"]], "parent": f["parent"]})
    nulled = {x["qt"] for x in setnull}
    covered, kept, unreviewed = AP.classify(rb.pg.json(AP.columns_sql()) or [])
    # the account and its other characters stay; a table with a SET NULL key to the character keeps its rows (the
    # database's own rule: only the link is cleared), so none of its columns (snapshots included) selects rows to delete
    covered = [c for c in covered if c["by"] != "account" and c["qt"] not in nulled]
    id_where = AP.id_conditions(covered, aid, [cid], pids)
    where, order = AP.merge_plan(cwhere, cseq, ev_where, id_where)
    return where, order, setnull, cwhere, ev_where, kept, unreviewed, odd


def _null_rights(rb, setnull):
    """The column UPDATE rights a permanent delete / restore needs to clear and put back SET NULL links (a table-level
    check does not see column grants; editor/sql/nodelete-grants.sql gives them). Empty for a superuser."""
    if not setnull or rb.pg.json("(SELECT to_jsonb(rolsuper) FROM pg_roles WHERE rolname = current_user)"):
        return []
    q = ", ".join("(%s, %s)" % (lit(x["qt"]), lit(x["col"])) for x in setnull)
    bad = rb.pg.json("(SELECT coalesce(jsonb_agg(DISTINCT t || '.' || c ORDER BY t || '.' || c), '[]') FROM (VALUES %s) v(t, c) "
                     "WHERE NOT has_column_privilege(t, c, 'UPDATE'))" % q) or []
    return ["clear and put back the link column%s %s" % ("" if len(bad) == 1 else "s", ", ".join(bad))] if bad else []


def _null_cond(x):
    return "%s IN (%s)" % (ident(x["col"]), ", ".join(str(int(i)) for i in x["ids"]) or "NULL")


def _stream_sql(aid, cid):
    """DO-block: RAISE when the durable character lifecycle stream has started for this account's slot (the same guard
    as _tombstone_sql: the server then owns character deletes for that account)."""
    aid, cid = int(aid), int(cid)
    return ("DO $gws$ DECLARE realm int; BEGIN SELECT server_id INTO realm FROM character_base WHERE id = %(cid)d;\n"
            "  IF EXISTS (SELECT 1 FROM outbox_consumer_positions WHERE consumer_key = CASE WHEN realm = %(t)d THEN 'character_lifecycle_v1' "
            "ELSE 'character_lifecycle_v2' END AND aggregate_key = CASE WHEN realm = %(t)d THEN '%(aid)d:0' ELSE '%(aid)d:' || realm || ':0' END\n"
            "     UNION ALL SELECT 1 FROM outbox_events WHERE consumer_key = CASE WHEN realm = %(t)d THEN 'character_lifecycle_v1' "
            "ELSE 'character_lifecycle_v2' END AND aggregate_key = CASE WHEN realm = %(t)d THEN '%(aid)d:0' ELSE '%(aid)d:' || realm || ':0' END) THEN\n"
            "    RAISE EXCEPTION 'gwadmin: the durable character lifecycle stream has started for account #%(aid)d; nothing written';\n"
            "  END IF; END $gws$;" % {"aid": aid, "cid": cid, "t": TEMPEST})


def _online_partners(rb, aid, cids):
    """Names of OTHER accounts' characters among cids that are in the game now (their session holds shared rows)."""
    cids = sorted({int(x) for x in cids})
    if not cids:
        return []
    return rb.pg.json("""(SELECT coalesce(jsonb_agg(DISTINCT c.name), '[]') FROM character_base c JOIN accounts pa ON pa.id = c.account_id
        WHERE c.account_id <> %d AND c.id IN (%s)
          AND (c.checkpoint_owner_id IS NOT NULL OR pa.login_status <> 0 OR pa.login_presence_token IS NOT NULL))"""
                      % (int(aid), ", ".join(map(str, cids)))) or []


def _char_full_plan(ctx, cid):
    rb = _rb(ctx)
    ch = _char_account(ctx, cid)
    cid, aid = int(cid), int(ch["account_id"])
    a = _account(ctx, aid)
    me = next((c for c in a["characters"] if c["id"] == cid), None) or {}
    fks = _fk_graph(ctx)
    pids = rb.pg.json("(SELECT coalesce(jsonb_agg(id ORDER BY id), '[]') FROM character_pets WHERE user_id = %d)" % cid) or []
    where, order, setnull, cwhere, ev_where, kept, unreviewed, odd = _char_scope(ctx, rb, aid, cid, pids, fks)
    rights = AP.missing_rights(rb, order + sorted({x["qt"] for x in setnull})) + _null_rights(rb, setnull)
    plan = {"character": {"id": cid, "name": ch["name"], "state": ch["state"], "deleted_at": me.get("deleted_at"),
                          "deleted_days": me.get("deleted_days"), "level": me.get("level"), "class": me.get("class")},
            "account": {"id": aid, "username": a["username"], "online": a["online"]},
            "rights": rights, "kept": kept, "unreviewed": unreviewed, "blockers": [], "tables": [], "set_null": [],
            "total_rows": 0, "writable": bool(rb.writable)}
    if ch["state"] != "deleted":
        plan["blockers"].append("%s is not deleted. Delete it the game's way first (it is kept and can be restored); only "
                                "a deleted character can be deleted permanently." % ch["name"])
    if odd:
        plan["blockers"].append("foreign keys this editor has not reviewed would lose their link (%s). Nothing can be "
                                "deleted until the editor knows them." % "; ".join(odd))
    if rights:
        plan["blockers"].append("this editor's database login may not %s. The lead runs editor/sql/w23-account-delete-grants.sql "
                                "and then editor/sql/nodelete-grants.sql once (as postgres)." % "; ".join(rights))
        plan["can_delete"] = False
        return plan, None
    meta = _table_meta(ctx, sorted({x["qt"].split(".", 1)[1] for x in setnull}))
    for x in setnull:
        if not (meta.get(x["qt"].split(".", 1)[1]) or {}).get("pk"):
            plan["blockers"].append("%s has no primary key: its link to the character could not be put back by Restore." % x["qt"])
    for f in fks:
        pq, cq = AP.qualify(f["parent"]), AP.qualify(f["child"])
        if pq in where and cq not in where and f["del"] in ("r", "a"):
            n = rb.pg.json("(SELECT to_jsonb(count(*)) FROM %s WHERE %s)" % (AP.qsql(cq), _in(f["cols"], f["pcols"], AP.qsql(pq), where[pq])))
            if n:
                g = _gtable(f["child"])
                plan["blockers"].append("%s: %d row%s (%s) point at it. %s" % (
                    f["child"], n, "" if n == 1 else "s", g.get("description") or g.get("label") or "another player's data",
                    "Transfer or disband the guild in the Guild editor first." if f["child"] == "guilds" else "Remove that first."))
    for gd in rb.pg.json("(SELECT coalesce(jsonb_agg(jsonb_build_object('id', id, 'name', name)), '[]') FROM guilds "
                         "WHERE lord_character_id = %d)" % cid) or []:
        msg = "%s leads the guild %s (#%s): transfer or disband it in the Guild editor first." % (ch["name"], gd.get("name"), gd.get("id"))
        if msg not in plan["blockers"]:
            plan["blockers"].append(msg)
    if a["online"]:
        plan["blockers"].append("account %s is logged in: log it out first." % a["username"])
    linked = rb.pg.json("(SELECT coalesce(jsonb_agg(x), '[]') FROM (%s) q(x) WHERE x IS NOT NULL)"
                        % (" UNION ".join(q % {"ids": cid} for q in AP.PARTNER_SQL if AP.exists(rb, q)) or "SELECT NULL::int")) or []
    partners = _online_partners(rb, aid, linked)
    if partners:
        plan["blockers"].append("linked players are online (%s): the mentor or friend-list rows they share with %s would be "
                                "removed (a marriage row only loses its link) while their game holds a copy. Wait until "
                                "they log out." % (", ".join(partners), ch["name"]))
    if AP.exists(rb, "SELECT 1 FROM outbox_events"):
        pending = rb.pg.json("""(SELECT to_jsonb(count(*)) FROM outbox_events WHERE delivered_at IS NULL AND poisoned_at IS NULL
            AND (aggregate_key ~ ('^character:%d(:|$)') OR aggregate_key ~ ('^%d:')))""" % (cid, aid))
        if pending:
            plan["blockers"].append("%d server event%s for %s or its account %s not delivered yet: start the game server and let "
                                    "it finish them, then delete." % (pending, "" if pending == 1 else "s", ch["name"],
                                                                      "is" if pending == 1 else "are"))
        keys = lit("%d:0" % aid) + ", " + lit("%d:%s:0" % (aid, me.get("realm") or 1))
        stream = rb.pg.json("""(SELECT to_jsonb(EXISTS (SELECT 1 FROM outbox_consumer_positions WHERE aggregate_key IN (%s)
              AND consumer_key IN ('character_lifecycle_v1', 'character_lifecycle_v2')
            UNION ALL SELECT 1 FROM outbox_events WHERE aggregate_key IN (%s)
              AND consumer_key IN ('character_lifecycle_v1', 'character_lifecycle_v2'))))""" % (keys, keys)) \
            if AP.exists(rb, "SELECT 1 FROM outbox_consumer_positions") else False
        if stream:
            plan["blockers"].append("the server's durable character lifecycle stream has started for account %s: the server "
                                    "owns its character deletes, so the editor does not delete them." % a["username"])
    counts = rb.pg.json(_jobj(["%s, (SELECT count(*) FROM %s x WHERE %s)" % (lit(t), AP.qsql(t), where[t]) for t in order]))
    for t in order:
        n = int(counts.get(t) or 0)
        if n:
            g = _gtable(t.split(".", 1)[1]) if t.startswith("public.") else {}
            why = ("cascade" if t.split(".", 1)[1] in cwhere and t.startswith("public.") else
                   "evidence" if t.split(".", 1)[1] in ev_where else "by number")
            plan["tables"].append({"table": t, "rows": n, "why": why, "label": g.get("description") or g.get("label") or ""})
    for x in setnull:
        n = int(rb.pg.json("(SELECT to_jsonb(count(*)) FROM %s WHERE %s)" % (AP.qsql(x["qt"]), _null_cond(x))) or 0)
        if n:
            plan["set_null"].append({"table": x["qt"], "column": x["col"], "rows": n})
    plan["total_rows"] = sum(x["rows"] for x in plan["tables"])
    plan["can_delete"] = not plan["blockers"] and bool(rb.writable)
    return plan, {"where": where, "order": order, "fks": fks, "pids": pids, "setnull": setnull, "linked": linked}


@M.get(r"lifecycle/(\d+)/full-delete-plan")
def character_full_delete_plan(ctx, cid):
    """GET /api/m/character/lifecycle/<cid>/full-delete-plan - NODELETE: what Delete permanently would remove for this
    deleted character (every table and row count), which links are only cleared, what stays and why, what blocks it."""
    return _char_full_plan(ctx, cid)[0]


@M.post(r"lifecycle/(\d+)/full-delete")
def character_full_delete(ctx, cid):
    """POST /api/m/character/lifecycle/<cid>/full-delete {confirm: character name} - NODELETE: remove ONE deleted
    character and everything that belongs to it for good, after writing every row to one backup file. The account and
    its other characters stay. Restore: POST full-deletes/restore {file} (the character comes back still deleted)."""
    rb = ctx.need_rb()
    if not rb.writable:
        raise Refused("this editor is read-only")
    cid = int(cid)
    ch = _char_account(ctx, cid)
    if str((ctx.body or {}).get("confirm") or "") != ch["name"]:
        raise Bad("type the character's name to confirm")
    plan, inner = _char_full_plan(ctx, cid)
    if not plan["can_delete"]:
        raise Refused("character %s cannot be deleted permanently: %s Nothing was changed." % (ch["name"], " ".join(plan["blockers"])))
    aid, user = plan["account"]["id"], plan["account"]["username"]
    where, order, setnull = inner["where"], inner["order"], inner["setnull"]
    nwhere = {"%s#%s" % (x["qt"], x["col"]): _null_cond(x) for x in setnull}
    stamp = datetime.datetime.now()
    with rb.lock:
        snap = AP.raw_rows(rb, where, order)
        nsnap = {k: AP.raw_rows(rb, {x["qt"]: nwhere[k]}, [x["qt"]])[x["qt"]] for x in setnull
                 for k in ["%s#%s" % (x["qt"], x["col"])]}
        cols = AP.insert_columns(rb, order + sorted({x["qt"] for x in setnull}))
        meta = _table_meta(ctx, sorted({x["qt"].split(".", 1)[1] for x in setnull}))
        doc = {"kind": AP.KIND_CHAR, "version": AP.VERSION, "database": rb.db, "created": stamp.isoformat(), "account_id": aid,
               "username": user, "character_id": cid, "character_name": ch["name"],
               "characters": [{"id": cid, "name": ch["name"], "state": ch["state"]}], "pet_ids": inner["pids"],
               "tables": [{"table": t, "rows": snap[t][0], "columns": cols.get(t) or [], "json": snap[t][1]} for t in order],
               "set_null": [{"table": x["qt"], "column": x["col"], "ids": x["ids"], "pk": (meta.get(x["qt"].split(".", 1)[1]) or {}).get("pk"),
                             "rows": nsnap[k][0], "columns": cols.get(x["qt"]) or [], "json": nsnap[k][1]}
                            for x in setnull for k in ["%s#%s" % (x["qt"], x["col"])]],
               "total_rows": sum(snap[t][0] for t in order), "hold_key": None, "holds_json": "[]", "holds_columns": []}
        path = AP.write_backup(rb.backup_dir, doc)
        guard_rows = dict({t: (snap[t][0], snap[t][2]) for t in order})
        guard_where = dict(where)
        for x in setnull:
            k = "%s#%s" % (x["qt"], x["col"])
            guard_rows[k], guard_where[k] = (nsnap[k][0], nsnap[k][2]), nwhere[k]
        lines = ["BEGIN;", "SET LOCAL lock_timeout = '5s';", "SET LOCAL statement_timeout = '%ds';" % AP.TIMEOUT, rb.db_guard_sql(),
                 "SELECT 1 FROM public.accounts WHERE id = %d FOR UPDATE;" % aid,
                 "SELECT 1 FROM public.character_base WHERE id = %d FOR UPDATE;" % cid,
                 "DO $gwd$ BEGIN IF NOT EXISTS (SELECT 1 FROM public.character_base WHERE id = %d AND account_id = %d AND "
                 "lifecycle_state = 'deleted') THEN RAISE EXCEPTION 'gwadmin: character #%d is not a deleted character of account "
                 "#%d any more; nothing written'; END IF; END $gwd$;" % (cid, aid, cid, aid),
                 _stream_sql(aid, cid), AP.offline_sql(aid),
                 _same_rows_keyed_sql(guard_where, guard_rows)]
        # SET NULL links first (literal ids; the same statement the database runs on DELETE ... ON DELETE SET NULL)
        lines += ["UPDATE %s SET %s = NULL WHERE %s;" % (AP.qsql(x["qt"]), ident(x["col"]), _null_cond(x)) for x in setnull]
        lines += AP.delete_statements(where, order, aid, user, "")
        lines += [AP.count_guard_sql(where, {t: 0 for t in order}, "rows of the character are still there"),
                  _count_keyed_sql(nwhere, {k: 0 for k in nwhere}, "a link to the character is still there"),
                  AP.fk_guard_sql(AP.fk_pairs(rb, order)), "COMMIT;"]
        try:
            rb.pg.run("\n".join(x for x in lines if x) + "\n", timeout=AP.TIMEOUT)
        except Exception:
            # remove the backup only when the delete certainly did not happen (the row is still there); after a lost
            # connection or a timeout past COMMIT the file is the only copy
            try:
                still = rb.pg.json("(SELECT to_jsonb(EXISTS (SELECT 1 FROM character_base WHERE id = %d)))" % cid)
            except Exception:  # noqa: BLE001 - cannot tell: keep the file
                still = False
            if still:
                try:
                    os.remove(path)
                except OSError:
                    pass
            raise
    n_tables = len([t for t in order if snap[t][0]])
    nulls = sum(x["rows"] for x in doc["set_null"])
    c = {"engine": "rows", "id": "rw-" + stamp.strftime("%Y%m%d-%H%M%S-%f"), "time": stamp.isoformat(timespec="seconds"),
         "database": rb.db, "character": "character %s (account %s)" % (ch["name"], user), "cid": cid,
         "action": "DELETE PERMANENTLY deleted character %s #%d of account %s (%d rows in %d tables%s)" % (
             ch["name"], cid, user, doc["total_rows"], n_tables, "; %d links cleared" % nulls if nulls else ""),
         "sql": [{"db": rb.db, "sql": "permanent delete of character #%d (backup %s)" % (cid, os.path.basename(path))}], "backup": path,
         "diff": {}, "output": "%d rows deleted" % doc["total_rows"], "undone": False, "module": "character", "applies": "now",
         "applies_text": common.APPLIES_TEXT.get("now", "now"), "tables": [t for t in order if snap[t][0]],
         "no_undo": "use Restore under Account > Deleted completely (backup %s)" % os.path.basename(path)}
    ctx.app.record_reborn_change(c)
    return {"change": common.public_change(c), "backup": os.path.basename(path), "rows": doc["total_rows"], "links_cleared": nulls,
            "tables": [{"table": t, "rows": snap[t][0]} for t in order if snap[t][0]], "account": _account(ctx, aid),
            "note": "Character %s of account %s and %d rows that belonged to it are gone. The account and its other characters "
                    "are unchanged. Restore it any time from Deleted completely in the account list (it comes back deleted, "
                    "then Restore or Swap in brings it into play)." % (ch["name"], user, doc["total_rows"])}


def _same_rows_keyed_sql(where, expect):
    """AP.same_rows_guard_sql for keys that may be 'schema.table#column' (a set-null entry of that table)."""
    parts = ["SELECT %s AS t, (SELECT count(*) || '|' || %s FROM %s x WHERE %s) AS got, %s AS want" % (
        lit(k), AP.ROWS_MD5, AP.qsql(k.split("#", 1)[0]), where[k], lit("%d|%s" % (n, md5))) for k, (n, md5) in expect.items()]
    if not parts:
        return ""
    return ("DO $gws2$ DECLARE bad text; BEGIN SELECT string_agg(t, ', ') INTO bad FROM (%s) x WHERE got <> want; IF bad IS NOT NULL "
            "THEN RAISE EXCEPTION 'gwadmin: rows changed since the backup was read (%%); nothing written', bad; END IF; END $gws2$;"
            % " UNION ALL ".join(parts))


def _count_keyed_sql(where, expect, what):
    """AP.count_guard_sql for keys that may be 'schema.table#column'."""
    parts = ["SELECT %s AS t, (SELECT count(*) FROM %s x WHERE %s) AS n, %d AS want" % (
        lit(k), AP.qsql(k.split("#", 1)[0]), where[k], int(n)) for k, n in expect.items()]
    if not parts:
        return ""
    return ("DO $gwn2$ DECLARE bad text; BEGIN SELECT string_agg(t || ' ' || n || '/' || want, ', ') INTO bad FROM (%s) x "
            "WHERE n <> want; IF bad IS NOT NULL THEN RAISE EXCEPTION 'gwadmin: %s (%%); nothing written', bad; END IF; END $gwn2$;"
            % (" UNION ALL ".join(parts), what.replace("'", "")))


def _outside_parent_fks(rb, fks, tables):
    """Foreign keys whose CHILD is one of these (restored) tables and whose parent is not: [{child, parent, cols, pcols}]
    (schema-qualified). A restore inserts with the key checks off, so these are checked after. Only parents this login
    may read: the others are server records the editor cannot delete either (battlefield rounds, instance runs ...)."""
    names = set(tables)
    out = [{"child": AP.qualify(f["child"]), "parent": AP.qualify(f["parent"]), "cols": f["cols"], "pcols": f["pcols"]}
           for f in fks if AP.qualify(f["child"]) in names and AP.qualify(f["parent"]) not in names]
    parents = sorted({f["parent"] for f in out})
    if not parents:
        return []
    ok = set(rb.pg.json("(SELECT coalesce(jsonb_agg(t), '[]') FROM unnest(ARRAY[%s]) t WHERE has_table_privilege(t, 'SELECT'))"
                        % ", ".join(lit(p) for p in parents)) or [])
    return [f for f in out if f["parent"] in ok]


def _orphan_guard_sql(outside, where):
    """DO-block: RAISE when a restored row (where[child]) points at a parent row that does not exist."""
    checks = []
    for f in outside:
        if f["child"] not in where:
            continue
        on = " AND ".join("p.%s = c.%s" % (ident(pc), ident(cc)) for cc, pc in zip(f["cols"], f["pcols"]))
        nn = " AND ".join("c.%s IS NOT NULL" % ident(cc) for cc in f["cols"])
        checks.append("SELECT %s AS what FROM %s c WHERE (%s) AND %s AND NOT EXISTS (SELECT 1 FROM %s p WHERE %s)" % (
            lit("%s(%s) -> %s" % (f["child"], ", ".join(f["cols"]), f["parent"])), AP.qsql(f["child"]), where[f["child"]], nn,
            AP.qsql(f["parent"]), on))
    if not checks:
        return ""
    return ("DO $gwo$ DECLARE bad text; BEGIN SELECT string_agg(DISTINCT what, '; ') INTO bad FROM (%s) x; IF bad IS NOT NULL THEN "
            "RAISE EXCEPTION 'gwadmin: a restored row points at a row that is gone (%%); nothing written', bad; END IF; END $gwo$;"
            % " UNION ALL ".join(checks))


GUILD_RESET = {"consortia": 0, "consortia_job": 0, "guild_duty": 0, "consortia_contribute": 0}   # RemoveMember's reset


def _orphan_filter(t, fk):
    """SQL pieces over the backup rows of table t (jsonb array elements e, typed as r): the condition 'r points at a
    parent row of fk that is gone'."""
    on = " AND ".join("p.%s = r.%s" % (ident(pc), ident(cc)) for cc, pc in zip(fk["cols"], fk["pcols"]))
    nn = " AND ".join("r.%s IS NOT NULL" % ident(cc) for cc in fk["cols"])
    src = ("jsonb_array_elements(%s::jsonb) WITH ORDINALITY x(e, o) CROSS JOIN LATERAL jsonb_populate_record(NULL::%s, x.e) r"
           % (lit(t["json"]), AP.qsql(t["table"])))
    return "(%s AND NOT EXISTS (SELECT 1 FROM %s p WHERE %s))" % (nn, AP.qsql(fk["parent"]), on), src


def _prepare_restore(rb, fks, tables):
    """Before a restore (W23 account or NODELETE character): backup rows that point at a parent OUTSIDE the backup that
    is gone now. Rows of a guild disbanded since are left out (the character comes back guildless: its guild columns
    are reset like the server's RemoveMember); anything else is refused with its name. Works on the backup's JSON text
    in SQL, so numbers keep their exact form. Returns (tables, left-out notes, rows left out)."""
    out = [dict(t) for t in tables]
    outside = _outside_parent_fks(rb, fks, [t["table"] for t in out if t["rows"]])
    dropped, missing, n_out, reset = [], [], 0, set()   # noqa: F841 (reset is set below)
    for i, t in enumerate(out):
        for fk in [f for f in outside if f["child"] == t["table"]]:
            if not t["rows"]:
                break
            orphan, src = _orphan_filter(t, fk)
            n = int(rb.pg.json("(SELECT to_jsonb(count(*)) FROM %s WHERE %s)" % (src, orphan)) or 0)
            if not n:
                continue
            if fk["parent"] != "public.guilds":
                missing.append("%s(%s) -> %s: %d row%s" % (t["table"], ", ".join(fk["cols"]), fk["parent"], n, "" if n == 1 else "s"))
                continue
            keep = rb.pg.json("to_jsonb((SELECT coalesce(jsonb_agg(x.e ORDER BY x.o) FILTER (WHERE NOT %s), '[]')::text FROM %s))"
                              % (orphan, src))
            t = dict(t, json=keep, rows=t["rows"] - n)
            out[i] = t
            n_out += n
            dropped.append("%s: %d row%s (guild gone)" % (t["table"], n, "" if n == 1 else "s"))
    if missing:
        raise Refused("rows of the backup point at rows that are gone now (%s); restore those first. Nothing was changed."
                      % "; ".join(missing))
    # a character whose OWN guild (consortia) is gone comes back guildless (the server's RemoveMember reset). Decided by
    # consortia, not by left-out rows: altar offerings to a guild it left long ago say nothing about its guild now.
    for i, t in enumerate(out):
        if t["table"] != "public.character_base" or not t["rows"] or not AP.exists(rb, "SELECT 1 FROM guilds"):
            continue
        gone = ("COALESCE((x.e->>'consortia')::bigint, 0) <> 0 AND NOT EXISTS (SELECT 1 FROM public.guilds g "
                "WHERE g.id = (x.e->>'consortia')::bigint)")
        reset = set(rb.pg.json("(SELECT coalesce(jsonb_agg((x.e->>'id')::int), '[]') FROM jsonb_array_elements(%s::jsonb) "
                               "WITH ORDINALITY x(e, o) WHERE %s)" % (lit(t["json"]), gone)) or [])
        if reset:
            out[i] = dict(t, json=rb.pg.json(
                "to_jsonb((SELECT coalesce(jsonb_agg(CASE WHEN %s THEN x.e || %s::jsonb ELSE x.e END ORDER BY x.o), '[]')::text "
                "FROM jsonb_array_elements(%s::jsonb) WITH ORDINALITY x(e, o)))" % (gone, lit(json.dumps(GUILD_RESET)), lit(t["json"]))))
    if reset:
        dropped.append("guild columns cleared on character%s %s" % ("" if len(reset) == 1 else "s", ", ".join("#%d" % int(x) for x in sorted(reset))))
    return out, dropped, n_out


def _char_full_restore(ctx, rb, doc, path):
    """NODELETE: put a permanently deleted character back from its backup (kind character-full-delete), still deleted."""
    aid, cid, name = int(doc["account_id"]), int(doc["character_id"]), doc["character_name"]
    taken = rb.pg.json("""(SELECT jsonb_build_object('account', EXISTS (SELECT 1 FROM accounts WHERE id = %d),
        'character', EXISTS (SELECT 1 FROM character_base WHERE id = %d)))""" % (aid, cid))
    if taken.get("character"):
        raise Refused("character #%d exists again (restored already). Nothing was changed." % cid)
    if not taken.get("account"):
        raise Refused("account #%d (%s) is gone (deleted completely since). Restore the account from Deleted completely first, "
                      "then this character. Nothing was changed." % (aid, doc.get("username")))
    nulls = doc.get("set_null") or []
    tables = [t["table"] for t in doc["tables"]]
    rights = AP.missing_rights(rb, tables + sorted({x["table"] for x in nulls})) + _null_rights(
        rb, [{"qt": x["table"], "col": x["column"]} for x in nulls if x["rows"]])
    if rights:
        raise Refused("this editor's database login may not %s. The lead runs editor/sql/w23-account-delete-grants.sql and "
                      "editor/sql/nodelete-grants.sql once." % "; ".join(rights))
    cur = AP.insert_columns(rb, tables + sorted({x["table"] for x in nulls}))
    for t in doc["tables"] + nulls:
        if t["rows"] and t["table"] not in cur:
            raise Refused("table %s is not in this database any more; the backup cannot go back as it was" % t["table"])
    # players who share rows with the character (marriage, mentor, friend list): an online one would overwrite them
    linked = set()
    for t in doc["tables"] + [dict(x, table=x["table"]) for x in nulls]:
        if t["rows"] and t["table"] in ("public.character_marriages", "public.mentor_relations", "public.character_relations"):
            for r in json.loads(t["json"]):
                for col in ("groom_id", "bride_id", "master_id", "apprentice_id", "owner_character_id", "target_character_id"):
                    if r.get(col) and int(r[col]) != cid:
                        linked.add(int(r[col]))
    partners = _online_partners(rb, aid, linked)
    if partners:
        raise Refused("linked players are online (%s): wait until they log out, then restore. Nothing was changed." % ", ".join(partners))
    fks = _fk_graph(ctx)
    where, _order, _setnull, _cw, _ew, _k, _u, _odd = _char_scope(ctx, rb, aid, cid, doc.get("pet_ids") or [], fks)
    present = [t for t in doc["tables"] if t["table"] in cur]
    present, dropped, n_out = _prepare_restore(rb, fks, present)   # a guild disbanded since: left out, reported
    outside = _outside_parent_fks(rb, fks, [t["table"] for t in present if t["rows"]])
    expect = {t["table"]: t["rows"] for t in present}
    where = {t: where.get(t) or "false" for t in expect}
    # a kept row may have gone since (e.g. the partner's account was deleted completely): re-link the rows that still
    # exist (by primary key) and say which could not come back, instead of refusing the restore for ever
    nwhere, nexpect, gone = {}, {}, []
    for x in nulls:
        if x["table"] not in cur or not x["rows"]:
            continue
        pk = x.get("pk") or []
        if not pk:
            raise Refused("%s has no primary key in the backup: its link cannot be put back. Nothing was changed." % x["table"])
        rows = json.loads(x["json"])
        keys = " OR ".join("(%s)" % " AND ".join("%s = %s" % (ident(c), lit(str(r[c]))) for c in pk) for r in rows) or "false"
        alive = int(rb.pg.json("(SELECT to_jsonb(count(*)) FROM %s WHERE (%s) AND %s IS NULL)" % (
            AP.qsql(x["table"]), keys, ident(x["column"]))) or 0)
        if alive < len(rows):
            gone.append("%s: %d of %d (removed or linked elsewhere since)" % (x["table"], len(rows) - alive, len(rows)))
        k = "%s#%s" % (x["table"], x["column"])
        nwhere[k] = "(%s) AND (%s)" % (_null_cond({"col": x["column"], "ids": x["ids"]}), keys)   # after the UPDATE
        nexpect[k] = alive
    stamp = datetime.datetime.now()
    with rb.lock:
        lines = ["BEGIN;", "SET LOCAL lock_timeout = '5s';", "SET LOCAL statement_timeout = '%ds';" % AP.TIMEOUT, rb.db_guard_sql(),
                 "SELECT 1 FROM public.accounts WHERE id = %d FOR UPDATE;" % aid, AP.offline_sql(aid)]
        lines += AP.restore_statements(dict(doc, tables=present))
        lines.append(_stream_sql(aid, cid))
        for x in nulls:            # put the cleared links back on the same rows (by primary key), only where still empty
            if not x["rows"] or x["table"] not in cur:
                continue
            pk = x["pk"]
            on = " AND ".join("t.%s = r.%s" % (ident(c), ident(c)) for c in pk)
            lines.append("UPDATE %s t SET %s = r.%s FROM jsonb_populate_recordset(NULL::%s, %s::jsonb) r WHERE %s AND t.%s IS NULL;" % (
                AP.qsql(x["table"]), ident(x["column"]), ident(x["column"]), AP.qsql(x["table"]), lit(x["json"]), on, ident(x["column"])))
        lines += [AP.count_guard_sql(where, expect, "the restored rows do not match the backup"),
                  _count_keyed_sql(nwhere, nexpect, "the restored links do not match the backup"),
                  AP.fk_guard_sql(AP.fk_pairs(rb, list(expect))), _orphan_guard_sql(outside, where), "COMMIT;"]
        rb.pg.run("\n".join(x for x in lines if x) + "\n", timeout=AP.TIMEOUT)
    c = {"engine": "rows", "id": "rw-" + stamp.strftime("%Y%m%d-%H%M%S-%f"), "time": stamp.isoformat(timespec="seconds"),
         "database": rb.db, "character": "character %s (account %s)" % (name, doc.get("username")), "cid": cid,
         "action": "RESTORE permanently deleted character %s #%d of account %s (%d rows from %s; it is back as a deleted "
                   "character%s)" % (name, cid, doc.get("username"), doc["total_rows"] - n_out, os.path.basename(path),
                                     "; left out: " + "; ".join(dropped) if dropped else ""),
         "sql": [{"db": rb.db, "sql": "restore of character #%d from %s" % (cid, os.path.basename(path))}], "backup": path,
         "diff": {}, "output": "%d rows restored" % (doc["total_rows"] - n_out), "undone": False, "module": "character",
         "applies": "now", "applies_text": common.APPLIES_TEXT.get("now", "now"), "tables": [t for t in expect if expect[t]],
         "no_undo": "to remove it again use Delete permanently on the character"}
    ctx.app.record_reborn_change(c)
    return {"change": common.public_change(c), "account": _account(ctx, aid), "rows": doc["total_rows"] - n_out, "renamed": [],
            "links_not_restored": gone, "rows_left_out": dropped,
            "note": "Character %s is back in account %s with the rows it had (%d). It is still deleted: use Restore (or Swap "
                    "in) on the account page to bring it into play.%s" % (name, doc.get("username"), doc["total_rows"] - n_out,
                    ((" Some kept rows that pointed at it were removed since, so their link could not come back (%s)."
                      % "; ".join(gone)) if gone else "") +
                    ((" Left out because what they belonged to is gone: %s." % "; ".join(dropped)) if dropped else ""))}

# ------------------------------------------------------------------ W4A: faction / gender / class change
def _identity_state(ctx, cid):
    rb = _rb(ctx)
    return rb.pg.json("""(SELECT json_build_object(
        'base', (SELECT json_build_object('id', c.id, 'account_id', c.account_id, 'name', c.name, 'gender', c.gender, 'camp', c.camp,
                 'profession', c.profession, 'level', c.fighter_job_lv, 'hair', c.hair_style, 'consortia', c.consortia,
                 'points', c."SkillPoint", 'state', c.lifecycle_state, 'map', c."Map")),
        'worn', (SELECT coalesce(json_agg(json_build_object('slot_index', i.slot_index, 'prop_id', i.prop_id, 'item_location', i.item_location)
                 ORDER BY i.slot_index), '[]') FROM character_items i WHERE i.user_id = c.id AND i.item_location = 0),
        'guild_member', EXISTS (SELECT 1 FROM guild_members g WHERE g.character_id = c.id),
        'quests', (SELECT count(*) FROM character_quests q WHERE q.character_id = c.id),
        'grids', (SELECT coalesce(json_agg(json_build_object('grid_index', z.grid_index, 'selected_skill_id', z.selected_skill_id)), '[]')
                  FROM character_zodiac_skill_grids z WHERE z.user_id = c.id),
        'class_tables', %s AND %s)
      FROM character_base c WHERE c.id = %%d)""" % (AH._writable("public.character_sealed_skills"),
                                                   AH._writable("public.character_class_change_receipts")) % int(cid))


def _identity_plan(ctx, cid, op, target):
    st = _identity_state(ctx, cid)
    if not st:
        raise NotFound("no character #%s" % cid)
    b = st["base"]
    if b["state"] != "active":
        raise Refused("%s is deleted; restore it first" % b["name"])
    worn = st["worn"] or []
    plan = {"op": op, "name": b["name"], "warnings": [], "blockers": [], "expected": {}}
    if op == "faction":
        new = 1 - int(b["camp"])
        plan.update(before=CI.CAMPS.get(b["camp"]), after=CI.CAMPS.get(new), expected={"camp": b["camp"]})
        if int(b.get("consortia") or 0) or st.get("guild_member"):
            plan["blockers"].append("in a guild: the game refuses a faction change in a guild; remove the character from it "
                                    "first (Guild editor)")
        plan["what"] = ["camp %s -> %s" % (plan["before"], plan["after"]),
                        "moved to %s's capital (map %d, %s, %s)" % (plan["after"], new, CI.CAPITAL_X, CI.CAPITAL_Z),
                        "the 'return to capital / suburb' skills swapped for the new faction's"]
        if st.get("quests"):
            plan["warnings"].append("%d quest%s carried: the game's Faction Changer keeps them, so does this; quests whose "
                                    "giver is in the old capital may need finishing or dropping" % (st["quests"], "" if st["quests"] == 1 else "s"))
        plan["warnings"].append("no Gold is charged and the in-game Faction Changer cooldown does not start")
    elif op == "gender":
        cur = b["gender"]
        tgt = "female" if cur == "male" else "male"
        hair = CI.hair_for(b["hair"], tgt == "male")
        plan.update(before=cur, after=tgt, expected={"gender": cur})
        bad = CI.gender_worn_conflicts(worn, tgt == "male")
        if bad:
            plan["blockers"].append("worn: %s - the %s model does not exist; take %s off first" % (
                ", ".join("%s (slot %s)" % (ctx.catalog.name("item", r["prop_id"]) or r["prop_id"], r["slot_index"]) for r in bad),
                tgt, "them" if len(bad) > 1 else "it"))
        plan["what"] = ["gender %s -> %s" % (cur, tgt)] + (["hair %s -> %s (the old style has no %s model)" % (b["hair"], hair, tgt)]
                                                           if hair != int(b["hair"]) else [])
    elif op == "class":
        try:
            tgt = int(target)
        except (TypeError, ValueError):
            raise Bad("choose the new class (0 Warrior, 1 Champion, 2 Priest, 3 Mage)")
        if tgt not in CI.CLASSES:
            raise Bad("class must be 0 Warrior, 1 Champion, 2 Priest or 3 Mage")
        if tgt == int(b["profession"]):
            raise Bad("%s is a %s already" % (b["name"], CI.CLASSES[tgt]))
        if not st.get("class_tables"):
            plan["blockers"].append("the server's class-change tables (character_sealed_skills, character_class_change_receipts) "
                                    "are missing or the editor's role may not write them: the server creates them at the "
                                    "first class change; then run editor/sql/w4a-editor-grants.sql")
        plan.update(before=CI.CLASSES.get(b["profession"]), after=CI.CLASSES[tgt], expected={"profession": b["profession"]}, target=tgt)
        on = [r for r in worn if int(r["slot_index"]) <= CI.LAST_CHARACTER_SLOT]
        if on:
            plan["blockers"].append("%d item%s worn (slots 0-14): the game requires nothing worn for a class change; move them "
                                    "to the bag first (Inventory)" % (len(on), "" if len(on) == 1 else "s"))
        rate = _talent_rate(ctx)
        z = CI.zodiac_to_clear(st.get("grids"), tgt)
        refund = _rb(ctx).pg.json("""(SELECT json_build_object('n', count(*), 'ranks', coalesce(json_agg(ct.rank), '[]'))
            FROM character_talents ct JOIN gameplay_talent_definitions tt ON tt.id = ct.talent_id AND tt.revision = %s
            WHERE ct.user_id = %d AND tt.class_id <> %d AND ct.rank > 0)""" % (CI.GAMEPLAY_REVISION, int(cid), tgt)) or {}
        cum = CI.talent_refunds(rate)
        pts = sum(cum[min(CI.TALENT_RANK_CAP, int(r))] for r in refund.get("ranks") or [])
        plan.update(zodiac=z, rate=rate, refund=pts)
        plan["what"] = ["class %s -> %s" % (plan["before"], plan["after"]),
                        "%d talent%s of the old class back to rank 0: +%s talent points (today's price, cost.talent %s)" % (
                            refund.get("n") or 0, "" if refund.get("n") == 1 else "s", format(pts, ","), rate),
                        "skills the new class cannot use are sealed (kept, they come back after a shift back); the new class's "
                        "start skills are granted",
                        "%d attack zodiac grid selection%s of another class cleared" % (len(z), "" if len(z) == 1 else "s")]
        plan["warnings"].append("no Class Shift Permit is used; the server refunds the price actually paid when its receipts "
                                "prove it, the editor always uses today's price")
    else:
        raise Bad("op must be faction, gender or class")
    plan["base"] = b
    return plan


@M.post(r"identity/(\d+)")
def identity(ctx, cid):
    """POST /api/m/character/identity/<cid> {op: faction|gender|class, target?, apply?: true} - W4A: change faction,
    gender or class the way the game does (PostgresCharacterIdentityStore / PostgresCharacterClassChangeStore), with
    the game's own refusals (guild, worn gear). Without apply: the plan. The character must be logged out."""
    cid = int(cid)
    b = ctx.body or {}
    op = b.get("op")
    plan = _identity_plan(ctx, cid, op, b.get("target"))
    base = plan.pop("base")
    if not b.get("apply"):
        return plan
    if plan["blockers"]:
        raise Refused("; ".join(plan["blockers"]))
    exp = b.get("expected") or plan["expected"]
    expected = [{"table": "character_base", "where": {"id": cid}, "values": exp}]
    label = "%s: %s %s -> %s" % (base["name"], op, plan["before"], plan["after"])
    if op == "faction":
        new, stmts = CI.faction_sql(cid, base["camp"])
        r = ctx.char_write(cid, label, lambda d: stmts, fields=["character_base.*", "character_skills.*"], expected=expected,
                           cross_bumps=False)
    elif op == "gender":
        hair, stmts = CI.gender_sql(cid, base["gender"], plan["after"], base["hair"])
        r = ctx.char_write(cid, label, lambda d: stmts, fields=["character_base.*"], expected=expected, cross_bumps=False)
    else:
        tgt = plan["target"]
        scope = [common.scope("character_base", "id = %d" % cid),
                 common.scope("character_skills", "user_id = %d" % cid, pk=["user_id", "skill_id"], counters=[], ignore=[]),
                 common.scope("character_sealed_skills", "user_id = %d" % cid, pk=["user_id", "skill_id"], counters=[], ignore=[]),
                 common.scope("character_talents", "user_id = %d" % cid, pk=["user_id", "talent_id"], counters=[], ignore=[]),
                 common.scope("character_zodiac_skill_grids", "user_id = %d" % cid, pk=["user_id", "grid_index"], counters=[], ignore=[]),
                 common.scope("character_class_change_receipts", "character_id = %d" % cid, pk=["id"], counters=[], ignore=[])]
        sql = CI.class_sql(cid, base["account_id"], base["profession"], tgt, base["level"], plan["rate"], plan["zodiac"])
        r = ctx.rows_write(scope, label, lambda before: [sql], fields=["character_base.*", "character_skills.*", "character_talents.*"],
                           lock_cids=[cid], expected=expected, applies="next_login", target="character " + base["name"])
    r["plan"] = plan
    return r


def _names_scope(a):
    """SOFTDEL-NAMES: the account's character rows (literal ids, like _lifecycle_scope) for the snapshot and Undo of
    name_released_at and a restore rename."""
    ids = ", ".join(str(int(c["id"])) for c in a["characters"]) or "NULL"
    return common.scope("character_base", "id IN (%s)" % ids, pk=["id"], counters=["lifecycle_version"], ignore=[])


def _account_restore_names(pg, a, chosen):
    """SOFTDEL-NAMES: {cid: (old, new)} for the soft-deleted account's characters whose names an active character took
    while the account was deleted, from `chosen` ({cid: new name}); NameTaken (409, with name2, name3... suggestions)
    when one is missing, Bad when one breaks the create-screen rules or repeats a name. Same rules as _full_restore_names."""
    chosen = {int(k): str(v or "").strip() for k, v in (chosen or {}).items() if str(v or "").strip()}
    back = [c for c in a["characters"] if c["state"] == "active" and c.get("name_released")]
    ids = [int(c["id"]) for c in a["characters"]]
    renaming = {int(c["id"]) for c in back if chosen.get(int(c["id"])) and chosen[int(c["id"])] != c["name"]}
    picked = [c["name"].lower() for c in a["characters"] if c["state"] == "active" and int(c["id"]) not in renaming]
    out, need = {}, []
    for c in back:
        cid = int(c["id"])
        if cid in renaming:
            clean, why = _new_name_problem(pg, chosen[cid], ids)
            if why:
                raise Bad("%s: %s" % (c["name"], why))
            if clean.lower() in picked:
                raise Bad("two characters cannot both have the name %s" % clean)
            picked.append(clean.lower())
            out[cid] = (c["name"], clean)
            continue
        hold = _active_holder(pg, c["name"], ids)
        if hold:
            need.append({"id": cid, "name": c["name"], "taken_by": hold})
    if need:
        for x in need:
            x["suggestion"] = _suggest_name(pg, x["name"], ids, also=picked + [x["name"].lower()])
            picked.append((x["suggestion"] or "").lower())
        raise NameTaken("while account %s was deleted, active characters took the name%s %s: give %s a new name to restore "
                        "the account. Nothing was changed." % (a["username"], "" if len(need) == 1 else "s",
                                                               ", ".join(x["name"] for x in need), "it" if len(need) == 1 else "them"),
                        dict(_name_rules(), characters=need))
    return out


@M.get(r"account/(\d+)/restore/name-check")
def account_restore_name_check(ctx, aid):
    """GET /api/m/character/account/<id>/restore/name-check - SOFTDEL-NAMES: which characters of a soft-deleted account
    cannot come back under their names. {characters: [{id, name, taken_by, suggestion}], rule, min, max}."""
    a = _account(ctx, int(aid))
    if not a.get("deleted"):
        return dict(_name_rules(), characters=[])
    try:
        _account_restore_names(_rb(ctx).pg, a, {})
    except NameTaken as e:
        return e.info
    return dict(_name_rules(), characters=[])


@M.post(r"account/(\d+)/restore")
def account_restore(ctx, aid):
    """POST /api/m/character/account/<id>/restore {names?: {cid: new name}} - W4A: undo a soft delete (status back to
    what it was, the deletion row and the 'deleted' name hold removed). Any time (NODELETE: nothing purges a soft-deleted
    account; only Delete permanently removes it). SOFTDEL-NAMES: the characters reserve their names again; a name an active character took meanwhile needs a
    new one (409 name_taken with suggestions, nothing written, when it is missing). Rename and restore are one change."""
    aid = int(aid)
    a = _account(ctx, aid)
    if not a.get("deleted"):
        return {"account": a, "note": "account %s is not deleted" % a["username"]}
    d = a.get("deletion") or {}
    prev = d.get("previous_status", 0)
    pg = _rb(ctx).pg
    names = (ctx.body or {}).get("names") or {}
    reclaim = any(c.get("name_released") for c in a["characters"])
    renames = _account_restore_names(pg, a, names) if reclaim else {}
    scope = [_acc_scope(aid), common.scope(AH.DELETIONS, "account_id = %d" % aid, pk=["account_id"], counters=[], ignore=[]),
             _hold_scope(a["username"])] + ([_names_scope(a)] if reclaim else [])
    stmts = AH.restore_sql(aid, a["username"], prev, reclaim_names=reclaim, renames={k: v[1] for k, v in renames.items()})
    ren = ", ".join("%s -> %s" % v for _c, v in sorted(renames.items()))
    try:
        r = ctx.rows_write(scope, "restore deleted account %s%s" % (a["username"], "; renamed (old names taken): " + ren if ren else ""),
                           lambda before: stmts, fields=["accounts.status"] + (["character_base.*"] if reclaim else []),
                           applies="now", target="account " + a["username"])
    except common.RebornError as e:     # a name taken between the check and the write -> ask again (409)
        if _name_race(e):
            _account_restore_names(pg, _account(ctx, aid), names)
        raise
    r["account"] = _account(ctx, aid)
    r["renamed"] = [{"id": k, "from": v[0], "to": v[1]} for k, v in sorted(renames.items())]
    r["note"] = "Account %s is back%s.%s" % (a["username"], " (still banned, as before the delete)" if prev == 1 else "",
                                            " Renamed because their old names are taken: " + ren + "." if ren else "")
    return r


@M.get("holds")
def holds_list(ctx):
    """GET /api/m/character/holds - every held user name (W4A)."""
    if not _w4_ready(ctx).get("holds"):
        return {"holds": [], "ready": False, "note": AH.NEEDS_SERVER}
    return {"ready": True, "holds": _rb(ctx).pg.json(
        "(SELECT coalesce(json_agg(to_jsonb(h) || jsonb_build_object('account_exists', EXISTS (SELECT 1 FROM accounts a WHERE "
        "a.id = h.account_id)) ORDER BY h.held_at DESC), '[]') FROM public.account_username_holds h)")}


@M.post("holds/release")
def holds_release(ctx):
    """POST /api/m/character/holds/release {username} - let a held name be registered again (W4A). A deleted account
    that still exists keeps its name anyway (accounts.username is unique)."""
    name = str((ctx.body or {}).get("username") or "").strip()
    if not name:
        raise Bad("which name?")
    if not _w4_ready(ctx).get("holds"):
        raise Refused("Release " + AH.NEEDS_SERVER)
    h = _holds(ctx, name)
    if not h:
        raise NotFound("the name %s is not held" % name)
    return ctx.rows_write([_hold_scope(name)], "release held user name %s" % name, lambda before: [AH.hold_release_sql(name)],
                          fields=["accounts.*"], applies="now", target="name " + name)


@M.post("holds/reserve")
def holds_reserve(ctx):
    """POST /api/m/character/holds/reserve {username, note?} - hold a name nobody has (W4A)."""
    name = str((ctx.body or {}).get("username") or "").strip()
    if not GAME_USER_RX.match(name):
        raise Bad("the user name must be " + GAME_USER_RULE)
    if not _w4_ready(ctx).get("holds"):
        raise Refused("Reserve " + AH.NEEDS_SERVER)
    if _rb(ctx).pg.json("(SELECT to_jsonb(count(*)) FROM accounts WHERE lower(username) = lower(%s))" % lit(name)):
        raise Bad("an account is called %s already" % name)
    note = str((ctx.body or {}).get("note") or "reserved in the editor")[:200]
    return ctx.rows_write([_hold_scope(name)], "reserve user name %s" % name,
                          lambda before: [AH.hold_insert_sql(name, None, "reserved", note)],
                          fields=["accounts.*"], applies="now", target="name " + name)


@M.post(r"gm/(\d+)")
def set_gm(ctx, cid):
    cid = int(cid)
    if ctx.caps.get("gm_authority") != "character_flag":
        raise Refused("The running server does not yet use character GM flags")
    enabled = ctx.body.get("enabled")
    if not isinstance(enabled, bool):
        raise Bad("enabled must be true or false")
    expected = common.to_int(ctx.body.get("expected"), 0, 1, "expected GM flag")
    base = _base(ctx,cid)["base"]
    if enabled and base.get("lifecycle_state") != "active":
        raise Refused("Restore the character before enabling GM powers")
    return ctx.char_write(cid, "GM powers %s" % ("enabled" if enabled else "disabled"),
        lambda before: [common.update_sql("character_base", {"id":cid}, {"GM":int(enabled)}, bump=False)],
        fields=["character_base.*"], applies="next_login", cross_bumps=False,
        expected=[{"table":"character_base", "where":{"id":cid}, "values":{"GM":expected}}])


@M.get(r"diagnostics/(\d+)")
def diagnostics(ctx, cid):
    """Read-only character validation and bounded recent session-end metadata."""
    from .login_diagnostics import recent_sessions
    cid = int(cid)
    rb = _rb(ctx)
    _base(ctx, cid)  # Preserve the normal not-found handling.
    data = rb.dump(cid)
    findings = rb.check_character(data, validators={})
    ctx.app.refresh_gamelog()
    sessions = recent_sessions(ctx.app.ctx.gamelog, cid)
    recent_edits = []
    for change in sorted(ctx.app.changes, key=lambda c: c.get("time", ""), reverse=True):
        if change.get("database") != rb.db or change.get("cid") != cid:
            continue
        recent_edits.append({"id": change["id"], "time": change.get("time"),
                             "action": str(change.get("action", ""))[:1200],
                             "undone": bool(change.get("undone")),
                             "can_undo": change.get("engine") == "reborn" and not change.get("undone") and not change.get("no_undo")})
        if len(recent_edits) >= 12:
            break
    return {"cid": cid, "findings": findings[:120], "sessions": sessions, "recent_edits": recent_edits,
            "note": "Recent logins appear here once the game server records them. Where a login stopped is shown; it does not prove which edit caused it.",
            "recovery": "Use History to Undo the specific recent edit. Undo preserves a backup, checks for later changes and requires the character offline. Avoid restoring an entire character unless necessary."}


# ---- editor overhaul P2: every stat as the game server works it out (POST /admin/character/stats, W26), read-only.
@M.get(r"stats/(\d+)")
def stats(ctx, cid):
    """GET /api/m/character/stats/<cid> - the game server's own numbers: online = the live session (without buffs),
    offline = the server's calculation from level, gear, talents and pets. Never a copy of the formula."""
    cid = int(cid)
    name = _rb(ctx).pg.json("(SELECT to_jsonb(name) FROM character_base WHERE id = %d)" % cid)
    if not name:
        raise NotFound("no character %d" % cid)
    port = common.mgmt_port(ctx.app)
    if not port:
        return {"available": False, "why": "No game server is connected to this editor, so its numbers cannot be read."}
    try:
        st, doc = common._http("POST", port, "/admin/character/stats", {"actor": "web:character", "character": name}, timeout=8.0)
    except Exception as e:  # noqa: BLE001
        return {"available": False, "why": "The game server did not answer (%s)." % str(e)[:120]}
    if st == 404 and not (isinstance(doc, dict) and doc.get("error") == "not_found"):
        return {"available": False, "why": "This game server is older than the stats read-out (W26)."}
    if st != 200 or not isinstance(doc, dict) or not doc.get("ok"):
        return {"available": False, "why": (doc.get("message") if isinstance(doc, dict) else str(doc))[:200] or "HTTP %s" % st}
    return {"available": True, "online": doc.get("online"), "source": doc.get("source"), "stats": doc.get("stats") or {},
            "computed": doc.get("computed") or {}}
