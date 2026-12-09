"""modules/maxer.py - bring one offline character to the top in a single change with one Undo. Backend for static/modules/maxer.js.

Preview first. Apply needs the character's name typed back. It stays within what the game can load: skills the class
may learn at the chosen level, talents up to the client's rank, gear up to what each item forges to, main quests of the
character's camp up to the level. Zodiac grids stay a player choice. Since 25 Nov it is also the one-click "max this
character" (see SECTIONS / _quick_hooks): best class gear through Worn gear presets, the mount through the Mount gear
adder, pets, and the warehouse through Storage Box Keys (a database trigger only accepts a capacity increase with the
server's own warehouse_expansion_settlements row, so the player opens the boxes at the Warehouse Manager).

W23 (the admin 2026-11-24):
  * "For main quest finisher in the editor, add all awards to the prize chest / to character." Every main quest the
    finisher marks done also pays what its hand-in pays (GameClientHandler.Quests.cs, in the same order): the quest's
    EXP / Talent EXP / Silver / Gold (quest_reward_values when the GM tool has a row, else the quest's own values from
    StarterQuestChain), the quest EXP appraisal bonus, the server_rates quest multipliers with the hand-in caps; the
    reward item (one slot per quest, as the game pays one; the class's own item where the menu offers a choice), the
    Mycenae boss crystals, and the quest title (TitleExpertPolicy.QuestTitles). Items go into the bag the way the
    server grants items (GrantVariantAsync: top up matching stacks, then free cells 0-95, never above 99); what does
    not fit goes to the Prize Chest (prize_chest_entries). Quests carry no skills. Already finished quests pay nothing.
  * "check account maxer - stats class appropriate? sanity checking gear that gets maxed." The plan is applied to a
    copy of the character's rows and checked with the Natural check and Item legality rules before anything is
    written; a change that would add a finding is refused. Worn gear the class cannot use, or above the level, is left
    alone; quality / grade go exactly to what the item forges to (never kept above it). The maxer never lowers a level.
"""
import copy
import json
import os
import re

from . import character, common, inventory, skills
from .common import Bad, NotFound, Refused, update_sql

M = common.module("maxer", "Character maxer", icon={"sprite": 684}, order=28, status="ready", needs_character=True,
                  description="Max one offline character from a checklist: level, skills, talents, zodiac, class-best gear with stats and quality, mount, pets, pet shed, warehouse keys and main quests with their rewards. One Undo; the save can be kept back.")

PET_SHED_MAX = 8                    # ck_character_base_pet_shed_capacity
MAX_STACK = 99                      # the admin's rule: no stack above 99 (also GrantVariantAsync DefaultStackCap)
BAG_SLOTS = 96                      # KitBagSlotCount (all 4 pages)
BAG_PAGES = 4                       # BAGS-RETAIL: character_base.bag_num maximum
TITLE_LIMIT = 128                   # CharacterSnapshotLimits.OwnedTitleCount (title_grants ownedLimit)
QUEST_RATE_CAP = 100_000_000        # GameClientHandler.Quests.cs QuestRateCap (Talent / Silver / Gold)
QUEST_EXP_CAP = 500_000_000         # GameClientHandler.Quests.cs QuestExperienceCap
I32 = 2 ** 31 - 1
RATE_KEYS = {"exp": "exp.quest", "tp": "tp.quest", "silver": "money.quest_silver", "gold": "money.quest_gold"}
TITLE_SWITCH = "npc.title_expert"
FIELDS = ["character_base.fighter_job_lv", "character_base.fighter_job_exp", "character_base.zodiac_level", "character_base.zodiac_energy",
          "character_base.pet_shed_capacity", "character_base.Money", "character_base.Stone", "character_base.SkillPoint",
          "character_base.SkillExp", "character_base.bag_num", "character_skills.*", "character_talents.*", "character_items.*", "character_quests.*"]
CHEST_FIELD, TITLE_FIELD = "prize_chest_entries.*", "character_title_grants.*"
DEFAULTS = {"level": character.LEVEL_CAP, "skills": True, "talent_rank": skills.CLIENT_TALENT_CAP, "zodiac": True, "gear": True,
            "capacity": True, "quests": True, "rewards": True, "preset": True, "swap": True, "mount": True, "pets": True, "warehouse": True,
            "bags": True, "gear_mode": "fit"}
# 26 Nov (the admin, maxer item 4): what happens to worn gear that needs a higher level than the chosen one (a Lv140 Mage
# maxed to 147 wore Astral gear for Lv150-160 and Apply stayed off). "fit" is the default (the admin confirmed).
#   fit    (b) best gear that fits the level: those pieces go to the bag and the worn-gear preset fills the slots with
#              the class's best gear for the level
#   raise  (a) the level goes up to the highest requirement of the worn set (at most 200), so it all fits
#   skip   (c) those pieces stay exactly as they are (no stats, quality or grade) and everything else is applied
GEAR_MODES = {"fit": "Best gear that fits the level", "raise": "Raise the level to fit the worn gear",
              "skip": "Leave that gear as it is, apply the rest"}
GEAR_SLOTS = range(12)              # the ordinary armour and weapon slots (mount gear has its own adder)
BOOLS = ("skills", "zodiac", "gear", "capacity", "quests", "rewards", "preset", "swap", "mount", "pets", "warehouse", "bags")
# 25 Nov (the admin): "one-click max this character", merged into this page. The quick-max lines next to the maxer's own:
#   preset    Worn gear presets ('standard': fill empty slots with the class's best item for the level, four class
#             stats, holy stones and suit) - the class decides physical or magic; quality / grade then go to what each
#             item forges to (the 'gear' line), within this server's limits.
#   swap      worn pieces below the class's best item for the level go to free bag cells first, so the preset fills
#             those slots too (a level-200 character keeps no level-1 starter armour; stones need level 100+ gear).
#   mount     the Mount gear adder, auto best stats for the class, mount and gear at the level rounded down to 10
#             (40-120), quality / grade at this server's limits.
#   pets      every owned pet to the server's top pet level (pet_settings maximum_level, 120), Added savvy as the
#             server's level-up writes it, satiety and amity full. No pet is created; merges and rebirths stay player
#             choices (random rolls).
#   warehouse the Storage Box Keys that open every box the published policy allows (the warehouse capacity itself
#             cannot be written: a trigger requires the server's own expansion row); the player opens the boxes at
#             the Warehouse Manager.
#   bags      BAGS-RETAIL (the admin 25 Nov, console eo7): open all 4 bag pages (bag_num 4, 96 cells), done first so later
#             lines place into them. Unticked, the pages stay as they are and items go only into the open cells.
SECTIONS = ["level", "fit", "skills", "talents", "zodiac", "swap", "preset", "gear", "mount", "pets", "capacity", "warehouse", "bags", "quests", "rewards"]
PET_TABLE_FIELDS = ["character_pets.*", "character_pet_stat_values.*"]
PET_SAVVY_VERSION = "basic-plus-scaled-growth-v3"   # PetSavvyPersistenceContract.SourceVersion (the level-up checks it)
HERE = os.path.dirname(os.path.abspath(__file__))
_REWARDS = {}


def options(raw):
    o = dict(DEFAULTS)
    for k, v in (raw or {}).items():
        if k not in DEFAULTS:
            raise Bad("unknown option %s" % k)
        o[k] = v
    o["level"] = common.to_int(o["level"], 1, character.LEVEL_CAP, "level")
    o["talent_rank"] = common.to_int(o["talent_rank"], 0, skills.TALENT_RANK_CAP, "talent rank")
    for k in BOOLS:
        o[k] = bool(o[k])
    if o["gear_mode"] not in GEAR_MODES:
        raise Bad("gear choice must be one of %s" % ", ".join(GEAR_MODES))
    return o


def talent_rank_for_level(level):
    """The highest talent rank a character of this level may hold: the largest r with talent_required_level(r - 1) <=
    level (TalentProgression.CalculateRequiredPlayerLevel; rank 40 needs Lv120, 60 Lv140, 61 Lv141, 100 Lv160)."""
    level, r = int(level), 0
    while r < skills.TALENT_RANK_CAP and skills.talent_required_level(r) <= level:
        r += 1
    return r


def unfit_worn(rows, level, meta_of, profession):
    """Worn rows in the ordinary gear slots that the class may use but that need a higher level than `level`, by slot."""
    out = []
    for r in rows or []:
        if int(r["item_location"]) != inventory.LOC_EQUIP or int(r["slot_index"]) not in GEAR_SLOTS:
            continue
        meta = meta_of(int(r["prop_id"]))
        if meta.get("classes") and int(profession) not in meta["classes"]:
            continue
        if int(meta.get("minlv") or 0) > int(level):
            out.append(r)
    return sorted(out, key=lambda r: int(r["slot_index"]))


def raise_level(d, level, meta_of):
    """Mode "raise": (level, [(name, minlv)]) - the chosen level, or the highest requirement of the worn set when that is
    higher (at most 200), and the pieces that set it."""
    b = d["character_base"][0]
    rows = unfit_worn(d.get("character_items"), level, meta_of, b["profession"])
    if not rows:
        return int(level), []
    top = min(character.LEVEL_CAP, max(int(meta_of(int(r["prop_id"])).get("minlv") or 0) for r in rows))
    return top, [(_item_name(meta_of, r), int(meta_of(int(r["prop_id"])).get("minlv") or 0)) for r in rows]


def _item_name(meta_of, r):
    """The item's name, or 'item #id' for one the client has no name for (2444, the Mage's Lv160 helmet, is blank)."""
    m = meta_of(int(r["prop_id"]))
    name = str(m.get("name") or "").strip()
    if not name or re.fullmatch(r"[A-Za-z]*\s*%d" % int(r["prop_id"]), name):
        return "%s (no name in the client)" % (name or "item %d" % int(r["prop_id"]))
    return name


def quest_reward_data():
    """skills_data/quest_rewards.json (build_quest_rewards.py): reward item menus, quest titles, Mycenae crystals."""
    if "data" not in _REWARDS:
        try:
            with open(os.path.join(HERE, "skills_data", "quest_rewards.json"), encoding="utf-8") as f:
                _REWARDS["data"] = json.load(f)
        except (OSError, ValueError) as e:
            _REWARDS["data"] = {"items": {}, "titles": {}, "mycenae": {"quests": [], "item": 0, "quantity": 0},
                                "error": "skills_data/quest_rewards.json: %s" % e}
    return _REWARDS["data"]


# =========================================================================== pure game rules (ported, unit-tested)
def skill_targets(families, level):
    """{family: top member usable at this level}. A family the level can't reach yet has no target. The one rule lives
    in skills.top_skills (CLASS-AUTOSKILL), which also honours the book's max_level."""
    return skills.top_skills(families, level)


def main_quests(rules, camp, level):
    """Ids of the main-line quests of this camp up to this level. Daily and repeatable ones never count as finished."""
    return sorted(int(q["id"]) for q in rules.values()
                  if q.get("main") and not q.get("daily") and not q.get("repeat") and (q.get("minlv") or 1) <= level
                  and (not q.get("camp") or q["camp"] == camp))


def rate_multiply(value, rate, maximum):
    """ServerRates.Multiply: value x rate, truncated; a rate of 1 or a value <= 0 passes unchanged; capped."""
    value = int(value)
    rate = float(rate if rate is not None else 1)
    if rate == 1 or value <= 0:
        return value
    scaled = int(value * rate)
    if scaled <= 0:
        return 0
    return maximum if scaled >= maximum else scaled


def quest_payout(rule, override, rates, appraisal_bp=0):
    """What one hand-in pays in EXP / Talent EXP / Silver / Gold (GameClientHandler.Quests.cs): the GM override row when
    there is one, else the quest's own values; the rates on Talent / Silver / Gold; the appraisal bonus, then the rate,
    on EXP."""
    src = override or rule
    base = {k: max(0, int(src.get(k) or 0)) for k in ("exp", "tp", "silver", "gold")}
    out = {k: rate_multiply(base[k], rates.get(RATE_KEYS[k], 1), QUEST_RATE_CAP) for k in ("tp", "silver", "gold")}
    exp = base["exp"]
    if exp > 0 and appraisal_bp > 0:
        exp = min(I32, exp * (10000 + int(appraisal_bp)) // 10000)
    out["exp"] = rate_multiply(exp, rates.get(RATE_KEYS["exp"], 1), QUEST_EXP_CAP)
    return out


def apply_exp(level, exp, gained, sealed=False, cap_level=character.LEVEL_CAP):
    """PlayerExperienceCatalog.Apply, with the maxer's own ceiling: levels never pass cap_level (the level chosen on the
    page) and EXP stops one short of the next level there. Returns (level, exp)."""
    level = min(max(1, int(level)), character.LEVEL_CAP)
    exp = min(max(0, int(exp)), character.UINT32_MAX)
    gained = max(0, int(gained))
    if sealed:
        return level, exp + min(gained, character.UINT32_MAX - exp)
    if level >= character.LEVEL_CAP or gained == 0:
        return level, exp
    cap_level = min(max(level, int(cap_level)), character.LEVEL_CAP)
    acc = exp + gained
    while level < cap_level and acc >= character.EXP_NEXT[level - 1]:
        acc -= character.EXP_NEXT[level - 1]
        level += 1
    if level >= character.LEVEL_CAP:
        acc = 0                                             # the server keeps no EXP at the top level
    elif level >= cap_level:
        acc = min(acc, character.EXP_NEXT[level - 1] - 1)
    return level, min(acc, character.UINT32_MAX)


def apply_talent_exp(talent_exp, points, gained):
    """TalentExperienceCatalog.Apply: 100 Talent EXP make one talent point. Returns (talent_exp, points)."""
    talent_exp, points, gained = int(talent_exp), int(points), max(0, int(gained))
    cap = (I32 - points) * 100 + 99 - talent_exp
    acc = talent_exp + min(gained, cap)
    return acc % 100, points + acc // 100


def reward_menu(qid, static_items, db_slots):
    """[{slot, item, quality, grade, attrs}] one hand-in offers: the GM override (quest_reward_slots) replaces the whole
    menu (PacketBuilder.ApplyRewardSlotOverrides), else the quest's own captured menu."""
    rows = db_slots.get(qid) if db_slots else None
    if rows:
        return [{"slot": int(r["slot_index"]), "item": int(r["item_id"]),
                 "quality": r.get("item_quality"), "grade": r.get("item_grade"),
                 "attrs": [(r.get("attribute%d" % i), r.get("attribute_level%d" % i)) for i in range(1, 6)]}
                for r in sorted(rows, key=lambda r: int(r["slot_index"]))]
    return [{"slot": int(x["slot"]), "item": int(x["item"]), "quality": None, "grade": None, "attrs": []}
            for x in static_items.get(str(qid)) or []]


def pick_slot(menu, profession, meta_of):
    """The game pays ONE slot per hand-in (the client's pick; the offer is cleared after one claim). A one-item menu
    pays that item; a choice pays the first item this class may use (quest 519 = the four class weapons), else slot 0.
    Returns (chosen or None, [skipped])."""
    if not menu:
        return None, []
    pick = next((m for m in menu if profession in (meta_of(m["item"]).get("classes") or [])
                 and len(meta_of(m["item"]).get("classes") or []) < 4), None) \
        or next((m for m in menu if not meta_of(m["item"]).get("classes") or profession in meta_of(m["item"])["classes"]), None) \
        or menu[0]
    return pick, [m for m in menu if m is not pick]


def place_items(rows, grants, policy, open_cells):
    """GrantVariantAsync for the editor: top up bag stacks of exactly that item, binding, quality and grade (no added
    attributes) to min(Overlap, 99), then free open cells (BAGS-RETAIL: 0 .. open_cells-1 = 24 x bag_num, required). What does not fit goes to the Prize Chest in stacks of at
    most 99. rows = the character's item rows; policy(item) -> {"overlap", "bound"}.
    Returns {"updates": [(row, new_stack, added, grant)], "inserts": [(slot, grant, stack)], "chest": [(grant, qty)]}."""
    bag = [r for r in rows if int(r["item_location"]) == inventory.LOC_BAG]
    occupied = {int(r["slot_index"]) for r in bag}
    stacks = {int(r["id"]): int(r["stack"]) for r in bag}
    out = {"updates": [], "inserts": [], "chest": []}
    for g in grants:
        cap = max(1, min(int(policy(g["item"])["overlap"] or 1), MAX_STACK))
        left = int(g["qty"])
        if not any(a for a, _ in g["attrs"] if a is not None):
            for r in bag:
                if left <= 0:
                    break
                if (int(r["prop_id"]), int(r["bound"]), int(r["item_quality"]), int(r["item_grade"])) != \
                        (g["item"], g["bound"], g["quality"], g["grade"]) or any(r.get("attribute%d" % i) is not None for i in range(1, 6)):
                    continue
                room = cap - stacks[int(r["id"])]
                if room <= 0:
                    continue
                add = min(room, left)
                stacks[int(r["id"])] += add
                left -= add
                out["updates"].append((r, stacks[int(r["id"])], add, g))
        for slot in range(min(BAG_SLOTS, int(open_cells))):
            if left <= 0:
                break
            if slot in occupied:
                continue
            occupied.add(slot)
            n = min(left, cap)
            left -= n
            out["inserts"].append((slot, g, n))
        while left > 0:
            n = min(left, MAX_STACK)
            left -= n
            out["chest"].append((g, n))
    return out


def gear_target(current, max_quality, max_grade, caps):
    """(quality, grade) the maxer gives one worn item. Each goes to what the item forges to (the client's max_quality /
    max_grade) but not past this server's end-game limits (caps); one the client gives no limit for stays. A value
    above the item's own forge limit is brought down to it (impossible otherwise); a value above only the server's
    limit is kept (the game keeps items that went past the limits while they were open)."""
    out = []
    for cur, mx, cap in ((current[0], max_quality, caps["quality"]), (current[1], max_grade, caps["grade"])):
        if mx is None:
            out.append(cur)
        elif cur > int(mx):
            out.append(int(mx))
        else:
            out.append(max(cur, min(int(mx), int(cap))))
    return tuple(out)


def gear_caps(rates):
    """The forge limits the running server enforces (Application/Limits/EndgameSwitch.cs, GameLimitProfile.cs):
    endgame.enabled 0 = Original limits, 1 = Origin limits, 2 (default) = limits.original_gw decides. With the Origin
    limits but no god gems, +25 cannot be made (the Olympian gem is its only material), so grades stop at +24."""
    mode = int(float(rates.get("endgame.enabled", 2)))
    original = mode == 0 or (mode not in (0, 1) and float(rates.get("limits.original_gw", 0)) == 1)
    god_gems = mode == 1 or (mode not in (0, 1) and float(rates.get("gem.god_gem_drops", 0)) >= 1)
    if original:
        return {"quality": 10, "grade": 12, "why": "Original GodsWar limits (limits.original_gw)"}
    return {"quality": inventory.CLIENT_Q, "grade": inventory.CLIENT_G if god_gems else inventory.CLIENT_G - 1,
            "why": "Origin limits" + ("" if god_gems else "; no god gems, so no +25")}


def pay_rewards(after, todo, rules, rw, meta_of, cap_level, level, exp):
    """What the hand-ins of `todo` pay, applied to `after` (a copy of one character's rows, changed in place).
    Returns (rewards, SQL, character_base values). Shared by the maxer and the Skills page's main-chain finisher."""
    b = after["character_base"][0]
    cid = int(b["id"])
    sql, values = [], {}
    items = after.setdefault("character_items", [])
    rewards = _quest_rewards(b, todo, rules, rw, meta_of, cap_level, level, exp)
    if rewards["tp_points"] or rewards["talent_exp"] != int(b.get("SkillExp") or 0):
        values.update(SkillPoint=rewards["points_after"], SkillExp=rewards["talent_exp"])
    if rewards["silver"]:
        values["Money"] = min(I32, int(b.get("Money") or 0) + rewards["silver"])
    if rewards["gold"]:
        values["Stone"] = min(I32, int(b.get("Stone") or 0) + rewards["gold"])
    placed = place_items(items, rewards["grants"], rw.get("policy") or _default_policy(meta_of), common.open_bag_slots(after))
    _item_sql(cid, placed, sql, items, rw)
    rewards["bag"] = [{"item": g["item"], "name": g["name"], "qty": add, "quest": g["quest"]} for _r, _s, add, g in placed["updates"]] + \
                     [{"item": g["item"], "name": g["name"], "qty": n, "quest": g["quest"]} for _s, g, n in placed["inserts"]]
    rewards["chest"] = [{"item": g["item"], "name": g["name"], "qty": n, "quest": g["quest"]} for g, n in placed["chest"]]
    if placed["chest"] and not rw.get("chest_ready"):
        raise Refused("the bag is full and this database has no Prize Chest (prize_chest_entries); make room in the bag first")
    for t in rewards["titles"]:
        sql.append("INSERT INTO character_title_grants (character_id, title_id, granted_by, note) VALUES (%d, %d, 'quest-title', %s) "
                   "ON CONFLICT (character_id, title_id) DO NOTHING" % (cid, t["id"], common.lit("editor: quest %d finished" % t["quest"])))
        after.setdefault("character_title_grants", []).append({"character_id": cid, "title_id": t["id"]})
    if rewards["titles"]:
        lim = int(((rw.get("titles") or {}).get("limit")) or TITLE_LIMIT)
        sql.append("DO $gwtitle$ BEGIN IF (SELECT count(*) FROM character_title_entitlements WHERE character_id = %d) > %d "
                   "THEN RAISE EXCEPTION 'gwadmin: title ownership exceeds the compatible reader limit'; END IF; END $gwtitle$" % (cid, lim))
    return rewards, sql, values


# =========================================================================== the plan
def _finding_key(f):
    """Item findings (Item legality: key "item <name>") match by rule and item, with the character's level masked:
    "Worn at level 140; it needs level 160" is the same problem as "Worn at level 147; ..." once the maxer raises the
    level (26 Nov: a Lv140 Mage's worn Lv150-160 gear counted as new, so Apply stayed off). Other findings match exactly."""
    msg = f.get("message")
    if str(f.get("key") or "").startswith("item ") and msg:
        msg = re.sub(r"(Worn at level )\d+", r"\1#", msg)     # only the character's level: other numbers still count
    return (f.get("rule"), f.get("key") or f.get("where"), msg)


def merge_findings(nat, leg):
    """Natural check + Item legality as one list without doubles. Both run the same item rules (legality.item_findings
    is natural._item_checks with names and fixes), so every item problem came twice: once as "Astral Wand" (Natural)
    and once as "Astral Wand (worn: Weapon)" (Item legality) - what the admin saw as each item "listed twice (bag and
    worn)" on 26 Nov. The Item legality copy says where the item is, so it is the one kept."""
    left = {}
    for f in leg:
        k = (f.get("rule"), str(f.get("key") or "")[5:])
        left[k] = left.get(k, 0) + 1
    out = []
    for f in nat:
        k = (f.get("rule"), f.get("where"))
        if left.get(k):
            left[k] -= 1
            continue
        out.append(f)
    return out + list(leg)


def _new_findings(before, after):
    """Findings the plan adds. Item findings match by item, rule and message, not by place: a piece the plan only
    moves (worn -> bag) keeps its old problem, which is not new (review 25 Nov: a player's 6-socket GM pieces)."""
    left = {}
    for f in before:
        left[_finding_key(f)] = left.get(_finding_key(f), 0) + 1
    out = []
    for f in after:
        k = _finding_key(f)
        if left.get(k):
            left[k] -= 1
        else:
            out.append(f)
    return out


def build_plan(d, o, families, talents, rules, client_items, meta_of, rw=None, checker=None, hooks=None):
    """Everything one Apply would do, computed on the rows of one rb.dump(). Nothing is written here.
    rw: the reward inputs (_reward_inputs); checker(d) -> findings (Natural check + Item legality) for the validator.
    hooks: the quick-max sections (_quick_hooks): "preset"(after, level) runs before the worn-gear step, "tail"(after,
    level) after the quest rewards; each returns {sql, lines: [(section, text)], warnings} or None and changes `after`.
    Returns {sql, changes, sections, rewards, warnings, findings, after}."""
    rw = rw or {}
    hooks = hooks or {}
    by, notes = {}, {}

    def line(sec, text, first=False):
        by.setdefault(sec, []).append(text)
        if first:
            changes.insert(0, text)
        else:
            changes.append(text)

    def run_hook(name, lvl):
        r = hooks.get(name) and hooks[name](after, lvl)
        if not r:
            return r
        sql.extend(r.get("sql") or [])
        for sec, text in r.get("lines") or []:
            line(sec, text)
        for sec, text in r.get("notes") or []:
            notes.setdefault(sec, []).append(text)
        warnings.extend(r.get("warnings") or [])
        return r
    b = d["character_base"][0]
    cid = int(b["id"])
    prof = int(b["profession"])
    after = copy.deepcopy(d)
    ab = after["character_base"][0]
    sql, changes, warnings = [], [], []
    cur_level = int(b["fighter_job_lv"])
    if o["level"] < cur_level:
        raise Bad("%s is level %d; the maxer only raises a level (lower it on the Character page if you mean to)" % (b["name"], cur_level))
    values = {}
    # BAGS-RETAIL (the admin 2026-11-25): new characters start with 1 bag page; the maxer opens all 4 (96 cells) first, so
    # every later step (swapped gear, quest rewards, warehouse keys) places into open cells. The character_base update
    # runs first in the Apply, before any item statement, so the database trigger sees the pages open.
    pages = int(b.get("bag_num") or BAG_PAGES)
    if o.get("bags", True) and pages < BAG_PAGES:
        values["bag_num"] = ab["bag_num"] = BAG_PAGES
    level, exp = int(b["fighter_job_lv"]), int(b["fighter_job_exp"])
    if level != o["level"]:
        level, exp = o["level"], 0
    if o["zodiac"]:
        top = len(character.ZODIAC_CAPS)
        if int(b["zodiac_level"]) != top or int(b["zodiac_energy"]) != character.zodiac_cap(top):
            values.update(zodiac_level=top, zodiac_energy=character.zodiac_cap(top))
            line("zodiac", "Zodiac level %d, energy full" % top)
    if o["capacity"]:
        if int(b.get("pet_shed_capacity") or 0) != PET_SHED_MAX:
            values["pet_shed_capacity"] = PET_SHED_MAX
            line("capacity", "Pet shed %d" % PET_SHED_MAX)
    # ---- skills
    if o["skills"]:
        rows = after.setdefault("character_skills", [])
        have = {int(r["skill_id"]) for r in rows}
        learned, names = 0, []
        for base, s in sorted(skill_targets(families, o["level"]).items()):
            ids = {m["id"] for m in families[base]}
            if have & ids == {s["id"]}:
                continue
            if have & ids:
                sql.append("DELETE FROM character_skills WHERE user_id = %d AND skill_id IN (%s)" % (cid, ",".join(map(str, sorted(ids)))))
                rows[:] = [r for r in rows if int(r["skill_id"]) not in ids]
            lv = max(1, int(s.get("level") or 1))
            sql.append("INSERT INTO character_skills (user_id, skill_id, skill_level, source) VALUES (%d, %d, %d, 'gwadmin-web')" % (cid, s["id"], lv))
            rows.append({"user_id": cid, "skill_id": s["id"], "skill_level": lv, "source": "gwadmin-web"})
            learned += 1
            names.append(str(s.get("name") or base).replace("Book:", "").strip())
        if learned:
            # MAXER-SKILLS: name them, so a skill that should not be there is visible in the preview
            line("skills", "%d skill families to their top rank: %s" % (learned, ", ".join(names)))
    # ---- talents (only the class's own; a talent whose prefix needs a higher rank than the target is left out)
    # 8 Dec (request E): the server's level gate (TalentProgression.CalculateRequiredPlayerLevel): rank 60 needs Lv140,
    # rank 100 Lv160. The rank is cut to what the plan's level allows (o["level"] is already lifted in "raise" mode).
    want_rank = o["talent_rank"]
    if want_rank:
        allowed = talent_rank_for_level(o["level"])
        if want_rank > allowed:
            warnings.append("Talents go to rank %d, not %d: rank %d needs level %d and the character will be level %d." % (
                allowed, want_rank, want_rank, skills.talent_required_level(want_rank - 1), o["level"]))
            want_rank = allowed
    o = dict(o, talent_rank=want_rank)
    if o["talent_rank"]:
        rows = after.setdefault("character_talents", [])
        cur = {int(r["talent_id"]): int(r["rank"]) for r in rows}
        ok, moved = set(), 0
        for t in talents:
            if int(t.get("class", prof)) != prof:
                continue
            pre = int(t.get("prefix") or 0)
            if pre and (int(t.get("prefix_rank") or 0) > o["talent_rank"] or (pre not in ok and cur.get(pre, 0) < int(t.get("prefix_rank") or 0))):
                warnings.append("Talent %s left alone: it needs talent %d at rank %s first." % (t.get("name") or t["id"], pre, t.get("prefix_rank")))
                continue
            ok.add(t["id"])
            if cur.get(t["id"], 0) >= o["talent_rank"]:
                continue
            sql.append("INSERT INTO character_talents (user_id, talent_id, rank, updated_at) VALUES (%d, %d, %d, now()) "
                       "ON CONFLICT (user_id, talent_id) DO UPDATE SET rank = EXCLUDED.rank, updated_at = now()" % (cid, t["id"], o["talent_rank"]))
            rows[:] = [r for r in rows if int(r["talent_id"]) != t["id"]] + [{"user_id": cid, "talent_id": t["id"], "rank": o["talent_rank"]}]
            moved += 1
        if moved:
            line("talents", "%d talents to rank %d" % (moved, o["talent_rank"]))
    # ---- worn gear that needs a higher level than the chosen one (26 Nov, GEAR_MODES)
    items = after.setdefault("character_items", [])
    mode = o.get("gear_mode", "fit")
    asked = int(o.get("asked_level") or o["level"])
    if mode == "raise" and o["level"] > asked:
        line("fit", "Level %d instead of %d, so the worn gear fits: %s" % (o["level"], asked, ", ".join(
            "%s (Lv%d)" % (_item_name(meta_of, r), int(meta_of(int(r["prop_id"])).get("minlv") or 0))
            for r in unfit_worn(items, asked, meta_of, prof))))
    unfit = unfit_worn(items, o["level"], meta_of, prof)
    fit_sql, fit_line, fit_keep = [], None, None
    if unfit and mode == "fit" and o["preset"]:
        # the pieces come off only when the worn-gear line refills their slots (review 26 Nov); the statements are put
        # in front of the preset's after it ran, and dropped again (rows restored) if the preset cannot run
        fit_keep = copy.deepcopy(items)
        used = {int(r["slot_index"]) for r in items if int(r["item_location"]) == inventory.LOC_BAG}
        free = [x for x in range(common.open_bag_slots(after)) if x not in used]
        moved, full, fit_slots = [], [], []
        for r in unfit:
            name = "%s (Lv%s)" % (_item_name(meta_of, r), meta_of(int(r["prop_id"])).get("minlv"))
            if r.get("id") is None or not free:
                full.append(name)
                continue
            cell = free.pop(0)
            fit_slots.append(int(r["slot_index"]))
            fit_sql.append("UPDATE character_items SET item_location = %d, slot_index = %d, updated_at = now() WHERE id = %d AND user_id = %d"
                           % (inventory.LOC_BAG, cell, int(r["id"]), cid))
            fit_sql.append(_audit(cid, "move", r, {"prop_id": int(r["prop_id"]), "item_quality": r["item_quality"], "item_grade": r["item_grade"],
                                                    "item_exp": r.get("item_exp")}))
            r["item_location"], r["slot_index"] = inventory.LOC_BAG, cell
            moved.append(name)
        if moved:
            fit_line = "%d worn piece%s need a higher level than %d and go to the bag as they are, then the next lines fill the slots with the class's best gear for the level: %s" % (
                len(moved), "" if len(moved) == 1 else "s", o["level"], ", ".join(moved))
        if full:
            notes.setdefault("fit", []).append("Kept on and left as they are, the bag is full: %s" % ", ".join(full))
    elif unfit and mode == "skip":
        notes.setdefault("fit", []).append("Left exactly as they are (need a higher level than %d): %s" % (o["level"], ", ".join(
            "%s (Lv%s)" % (_item_name(meta_of, r), meta_of(int(r["prop_id"])).get("minlv")) for r in unfit)))
    elif unfit and mode == "fit":
        notes.setdefault("fit", []).append("Left on as they are: tick \"Worn gear: fill empty slots\" to swap them for gear that fits level %d" % o["level"])
    elif unfit and mode == "raise":
        notes.setdefault("fit", []).append("Still above level %d (the top level), left as they are: %s" % (o["level"], ", ".join(
            "%s (Lv%s)" % (_item_name(meta_of, r), meta_of(int(r["prop_id"])).get("minlv")) for r in unfit)))
    # ---- worn gear: quality / grade exactly to what the item forges to, never on gear the class or level cannot wear
    at = len(sql)
    pr = run_hook("preset", level)
    if fit_sql and pr and pr.get("failed"):
        after["character_items"][:] = fit_keep
        notes.setdefault("fit", []).append("Left on as they are: the worn-gear line could not run (its note says why)")
    elif fit_sql:
        sql[at:at] = fit_sql
        line("fit", fit_line)
        worn_now = {int(r["slot_index"]) for r in after["character_items"] if int(r["item_location"]) == inventory.LOC_EQUIP}
        empty = [inventory.SLOTS[x][0] for x in fit_slots if x not in worn_now]
        if empty:
            notes.setdefault("fit", []).append("Left empty by the worn-gear line (nothing it could fit at level %d): %s" % (o["level"], ", ".join(empty)))
    items = after["character_items"]
    if o["gear"]:
        caps = rw.get("gear_caps") or {"quality": inventory.CLIENT_Q, "grade": inventory.CLIENT_G}
        raised = 0
        for r in items:
            if int(r["item_location"]) != inventory.LOC_EQUIP:
                continue
            meta = meta_of(int(r["prop_id"]))
            if meta["slot"] < 0:
                continue
            if meta.get("classes") and prof not in meta["classes"]:
                warnings.append("%s is worn but a %s cannot use it: not maxed (Item legality can remove it)." % (meta["name"], common.CLASS_NAMES.get(prof, prof)))
                continue
            if (meta.get("minlv") or 0) > o["level"]:
                # the "fit" line above says what happened to it (skip mode, or a full bag); no second note here
                continue
            cli = client_items.get(str(r["prop_id"])) or {}
            old = (int(r["item_quality"]), int(r["item_grade"]))
            q, g = gear_target(old, cli.get("max_quality"), cli.get("max_grade"), caps)
            if cli.get("max_quality") is None and cli.get("max_grade") is None:
                warnings.append("%s: the client gives no forge limits for it, so it is not maxed." % meta["name"])
                continue
            if (q, g) == old:
                continue
            # by place, not id: a slot the worn-gear preset fills has no id until this transaction inserts it
            sql.append("UPDATE character_items SET item_quality = %d, item_grade = %d, updated_at = now() WHERE user_id = %d AND "
                       "item_location = %d AND slot_index = %d" % (q, g, cid, inventory.LOC_EQUIP, int(r["slot_index"])))
            sql.append(_audit(cid, "update", r, {"prop_id": int(r["prop_id"]), "item_quality": q, "item_grade": g, "item_exp": r.get("item_exp")}))
            r["item_quality"], r["item_grade"] = q, g
            raised += 1
        if raised:
            line("gear", "%d worn items to their top quality and grade (this server: Q%d, +%d)" % (raised, caps["quality"], caps["grade"]))
    # ---- main quests, and what their hand-ins pay
    rewards = None
    if o["quests"]:
        camp = skills.CAMP_KEYS.get(int(b["camp"]))
        done = {int(r["quest_id"]) for r in d.get("character_quests") or [] if int(r["state"]) == 1}
        todo = [q for q in main_quests(rules, camp, o["level"]) if q not in done]
        qrows = after.setdefault("character_quests", [])
        for q in todo:
            sql.append("INSERT INTO character_quests (character_id, quest_id, state, progress) VALUES (%d, %d, 1, 0) "
                       "ON CONFLICT (character_id, quest_id) DO UPDATE SET state = 1, progress = 0" % (cid, q))
            qrows[:] = [r for r in qrows if int(r["quest_id"]) != q] + [{"character_id": cid, "quest_id": q, "state": 1, "progress": 0}]
        if todo:
            line("quests", "%d main quests marked done" % len(todo))
        if o["rewards"] and todo:
            rewards, rsql, rvalues = pay_rewards(after, todo, rules, rw, meta_of, o["level"], level, exp)
            level, exp = rewards["level"], rewards["exp_after"]
            sql += rsql
            values.update(rvalues)
            for t in _reward_lines(rewards):
                line("rewards", t)
    run_hook("tail", level)
    if pages < BAG_PAGES and not o.get("bags", True):
        notes.setdefault("bags", []).append("Bag pages left at %d (%d cells): items go only into the open cells" % (
            pages, pages * inventory.BAG_PAGE))
    elif pages < BAG_PAGES:
        line("bags", "Bags: all %d pages open (was %d, now %d cells; applies at next login)" % (BAG_PAGES, pages, BAG_SLOTS))
    elif "bags" not in notes:
        notes["bags"] = ["All %d bag pages (%d cells) are already open" % (BAG_PAGES, BAG_SLOTS)]
    if level != int(b["fighter_job_lv"]) or exp != int(b["fighter_job_exp"]):
        values.update(fighter_job_lv=level, fighter_job_exp=exp)
        line("level", "Level %s to %d, EXP %s" % (b["fighter_job_lv"], level, format(exp, ",")), first=True)
    if any("character_items" in x for x in sql):
        # once, after every item statement (gear step, preset, mount): the holy-suit points follow the worn pieces
        sql.append("SELECT public.recompute_character_holy_suit_points(%d)" % cid)
    if values:
        sql.insert(0, update_sql("character_base", {"id": cid}, values))
        ab.update(values)
    # the same advice for several pieces once, with a count (review: four identical socket lines)
    seen = {}
    for w in warnings:
        seen[w] = seen.get(w, 0) + 1
    warnings[:] = [w if k == 1 else "%s (%d pieces)" % (w, k) for w, k in seen.items()]
    findings = []
    if checker and sql:
        findings = _new_findings(checker(d), checker(after))
    return {"sql": sql, "changes": changes, "sections": by, "notes": notes, "rewards": rewards, "warnings": warnings, "findings": findings, "after": after}


def plan(d, o, families, talents, rules, client_items, meta_of, rw=None):
    """(SQL statements, what changes) for one rb.dump(). Nothing is written here."""
    p = build_plan(d, o, families, talents, rules, client_items, meta_of, rw)
    return p["sql"], p["changes"]


def _audit(cid, action, row, vals):
    return ("INSERT INTO character_item_audit (source, action, user_id, item_location, slot_index, prop_id, item_quality, "
            "item_grade, item_exp, old_item) VALUES ('gwadmin-web', %s, %d, %d, %d, %s, %s, %s, %s, %s)" % (
                common.lit(action), cid, int(row["item_location"]), int(row["slot_index"]), common.lit(vals.get("prop_id")),
                common.lit(vals.get("item_quality")), common.lit(vals.get("item_grade")), common.lit(vals.get("item_exp")),
                ("%s::jsonb" % common.lit(json.dumps({k: row[k] for k in sorted(row)}, default=str))) if row.get("id") else "NULL"))


def _default_policy(meta_of):
    def pol(item):
        m = meta_of(item)
        return {"overlap": m.get("overlap") or 1, "bound": 1 if (m.get("defaults") or {}).get("bound") else 0}
    return pol


def _quest_rewards(b, todo, rules, rw, meta_of, cap_level, level, exp):
    """Sum what every hand-in of `todo` pays, in quest order, starting from (level, exp) after the level step."""
    data = rw.get("data") or quest_reward_data()
    rates, overrides, slots = rw.get("rates") or {}, rw.get("values") or {}, rw.get("slots") or {}
    policy = rw.get("policy") or _default_policy(meta_of)
    prof = int(b["profession"])
    sealed = bool(b.get("fighter_level_sealed"))
    out = {"quests": len(todo), "exp": 0, "exp_paid": 0, "tp": 0, "silver": 0, "gold": 0, "grants": [], "skipped": [],
           "titles": [], "notes": [], "start_level": level}
    myc = data.get("mycenae") or {}
    start = _exp_total(level, exp)
    for q in todo:
        pay = quest_payout(rules.get(str(q)) or {}, overrides.get(q), rates, rw.get("appraisal_bp") or 0)
        out["exp"] += pay["exp"]
        level, exp = apply_exp(level, exp, pay["exp"], sealed, cap_level)
        out["tp"] += pay["tp"]
        out["silver"] += pay["silver"]
        out["gold"] += pay["gold"]
        if q in (myc.get("quests") or []) and myc.get("item"):
            out["grants"].append(_grant(q, {"item": int(myc["item"]), "quality": None, "grade": None, "attrs": []},
                                        int(myc.get("quantity") or 1), policy, meta_of))
        menu = reward_menu(q, data.get("items") or {}, slots)
        if rw.get("all_choices") and len(menu) > 1:
            # W24 (the admin d154): the quest finisher pays EVERY item a choice menu offers, not only the class's own pick
            for m in menu:
                out["grants"].append(_grant(q, m, 1, policy, meta_of))
            continue
        chosen, skipped = pick_slot(menu, prof, meta_of)
        if chosen:
            out["grants"].append(_grant(q, chosen, 1, policy, meta_of))
            out["skipped"] += [{"quest": q, "item": s["item"], "name": meta_of(s["item"])["name"]} for s in skipped]
    out["level"], out["exp_after"] = level, exp
    out["exp_paid"] = max(0, _exp_total(level, exp) - start)
    out["silver"], out["gold"] = min(out["silver"], I32), min(out["gold"], I32)
    pts0, tx0 = int(b.get("SkillPoint") or 0), int(b.get("SkillExp") or 0)
    tx, pts = apply_talent_exp(min(max(tx0, 0), 99), pts0, out["tp"])
    ceiling = rw.get("talent_ceiling")
    if ceiling and pts > max(ceiling, pts0) and str(b.get("GM")) != "1":
        out["notes"].append("Talent points stop at %s: every talent of the class at rank 100 needs no more." % format(ceiling, ","))
        pts, tx = max(ceiling, pts0), 0
    out["tp_points"], out["points_after"], out["talent_exp"] = pts - pts0, pts, tx
    if out["exp"] and out["exp_paid"] < out["exp"]:
        out["notes"].append("Quest EXP above the chosen level %d is not kept (at level 200 the game keeps no EXP)." % cap_level)
    # quest titles: granted on hand-in when the Title Expert is on (TitleExpertPolicy.IsEnabled), within the catalogue,
    # not already owned, at most 128 owned titles
    tmap = data.get("titles") or {}
    want = [(q, int(tmap[str(q)])) for q in todo if str(q) in tmap]
    tr = rw.get("titles") or {}
    if want:
        if not rw.get("title_expert"):
            out["notes"].append("Quest titles are off on this server (%s); none granted." % TITLE_SWITCH)
        elif not tr.get("available"):
            out["notes"].append("Quest title %s not granted here (%s); the Title Expert grants it at the next visit." % (
                ", ".join(str(t) for _, t in want), tr.get("reason") or "title grants unavailable"))
        else:
            owned, room = set(tr.get("owned") or []), int(tr.get("limit") or TITLE_LIMIT) - len(tr.get("owned") or [])
            for q, t in want:
                if t in owned or t in {x["id"] for x in out["titles"]}:
                    continue
                if t not in set(tr.get("catalog") or []):
                    out["notes"].append("Quest title %d is not in the title catalogue; not granted." % t)
                    continue
                if room <= 0:
                    out["notes"].append("Quest title %d not granted: the character already owns the most titles the game shows." % t)
                    continue
                room -= 1
                out["titles"].append({"id": t, "quest": q, "name": (tr.get("names") or {}).get(t) or "title %d" % t})
    return out


def _exp_total(level, exp):
    return sum(character.EXP_NEXT[:max(0, int(level) - 1)]) + int(exp)


def _grant(q, entry, qty, policy, meta_of):
    pol = policy(entry["item"])
    meta = meta_of(entry["item"])
    return {"quest": q, "item": entry["item"], "name": meta["name"], "qty": qty, "bound": int(pol["bound"]),
            "quality": int(entry["quality"]) if entry.get("quality") is not None else 1,
            "grade": int(entry["grade"]) if entry.get("grade") is not None else 1,
            "attrs": [(a, lv) for a, lv in entry.get("attrs") or []]}


def _item_sql(cid, placed, sql, items, rw):
    for r, stack, _add, _g in placed["updates"]:
        sql.append("UPDATE character_items SET stack = %d, updated_at = now() WHERE id = %d AND user_id = %d" % (stack, int(r["id"]), cid))
        sql.append(_audit(cid, "update", r, {"prop_id": int(r["prop_id"]), "item_quality": r["item_quality"], "item_grade": r["item_grade"],
                                             "item_exp": r.get("item_exp")}))
        r["stack"] = stack
    base_id = 1 + sum(1 for r in items if r.get("id") is not None and int(r["id"]) < 0)
    for n, (slot, g, stack) in enumerate(placed["inserts"]):
        vals = {"user_id": cid, "item_location": inventory.LOC_BAG, "slot_index": slot, "prop_id": g["item"], "stack": stack,
                "bound": g["bound"], "item_quality": g["quality"], "item_grade": g["grade"], "item_exp": 0, "holy_suit_code": 0}
        for i, (a, lv) in enumerate(g["attrs"][:5], 1):
            if a is not None:
                vals["attribute%d" % i], vals["attribute_level%d" % i] = int(a), int(lv if lv is not None else 1)
        sql.append(common.insert_sql("character_items", vals))
        sql.append(_audit(cid, "create", vals, vals))
        items.append(dict(vals, id=-(base_id + n)))
    for g, n in placed["chest"]:
        sql.append(common.insert_sql("prize_chest_entries", {
            "character_id": cid, "kind": "item", "item_id": g["item"], "quantity": n, "item_quality": g["quality"],
            "item_grade": g["grade"], "bound": g["bound"], "source": "editor:maxer quest %d" % g["quest"],
            "note": "Quest reward (the bag was full when the maxer finished the quest)"}))


def _reward_lines(r):
    out = []
    bits = []
    if r["exp"]:
        bits.append("%s EXP%s" % (format(r["exp"], ","), "" if r["exp_paid"] >= r["exp"] else
                                  " (%s kept: the level stops at %d)" % (format(r["exp_paid"], ","), r["level"])))
    if r["tp"]:
        bits.append("%s Talent EXP (%d talent points)" % (format(r["tp"], ","), r["tp_points"]))
    if r["silver"]:
        bits.append("%s Silver" % format(r["silver"], ","))
    if r["gold"]:
        bits.append("%s Gold" % format(r["gold"], ","))
    if bits:
        out.append("Quest rewards: " + ", ".join(bits))
    if r.get("bag"):
        out.append("Into the bag: " + ", ".join("%s x%d" % (x["name"], x["qty"]) for x in r["bag"]))
    if r.get("chest"):
        out.append("To the Prize Chest (bag full): " + ", ".join("%s x%d" % (x["name"], x["qty"]) for x in r["chest"]))
    if r["titles"]:
        out.append("Quest titles: " + ", ".join(t["name"] for t in r["titles"]))
    return out


# =========================================================================== database inputs
def _rows(rb, sql):
    try:
        return rb.pg.json(sql) or []
    except Exception:          # noqa: BLE001 - an older database without the table: no override
        return []


LIMIT_KEYS = ["endgame.enabled", "limits.original_gw", "gem.god_gem_drops"]


def read_rates(rb):
    return {r["rate_key"]: float(r["value"]) for r in _rows(
        rb, "(SELECT coalesce(json_agg(json_build_object('rate_key', rate_key, 'value', value)), '[]') FROM server_rates "
            "WHERE rate_key IN (%s))" % ",".join(common.lit(k) for k in list(RATE_KEYS.values()) + [TITLE_SWITCH] + LIMIT_KEYS))}


def _reward_inputs(ctx, rb, d, quest_ids):
    """Everything the payout reads from the database, gathered once (pure plan afterwards)."""
    b = d["character_base"][0]
    cid = int(b["id"])
    ids = ",".join(str(int(q)) for q in quest_ids) or "0"
    data = quest_reward_data()
    values = {int(r["quest_id"]): {"exp": r["experience"], "tp": r["talent_points"], "silver": r["silver"], "gold": r["gold"]}
              for r in _rows(rb, "(SELECT coalesce(json_agg(v), '[]') FROM quest_reward_values v WHERE quest_id IN (%s))" % ids)}
    slots = {}
    for r in _rows(rb, "(SELECT coalesce(json_agg(s), '[]') FROM quest_reward_slots s WHERE quest_id IN (%s))" % ids):
        slots.setdefault(int(r["quest_id"]), []).append(r)
    rates = read_rates(rb)
    appraisal = _rows(rb, "(SELECT coalesce(json_agg(bonus_basis_points), '[]') FROM character_quest_appraisal WHERE character_id = %d)" % cid)
    item_ids = {int(x["item"]) for v in (data.get("items") or {}).values() for x in v}
    item_ids |= {int(r["item_id"]) for v in slots.values() for r in v}
    if (data.get("mycenae") or {}).get("item"):
        item_ids.add(int(data["mycenae"]["item"]))
    pol = {}
    for r in _rows(rb, "(SELECT coalesce(json_agg(json_build_object('id', id, 'overlap', stats->>'Overlap', 'bind', stats ? 'BindType')), '[]') "
                       "FROM item_templates WHERE id IN (%s))" % (",".join(map(str, sorted(item_ids))) or "0")):
        try:
            ov = max(1, int(r.get("overlap") or 1))
        except ValueError:
            ov = 1
        pol[int(r["id"])] = {"overlap": ov, "bound": 1 if r.get("bind") else 0}
    fallback = _default_policy(rb.item_meta)
    chest_ready = bool(_rows(rb, "(SELECT to_jsonb(to_regclass('public.prize_chest_entries') IS NOT NULL))"))
    try:
        from . import title_grants as TG
        tr = TG.support(ctx)
    except Exception as e:     # noqa: BLE001
        tr = {"available": False, "reason": str(e)}
    if tr.get("available"):
        tr["owned"] = [int(x) for x in _rows(rb, "(SELECT coalesce(json_agg(title_id), '[]') FROM character_title_entitlements WHERE character_id = %d)" % cid)]
        cat = _rows(rb, "(SELECT coalesce(json_agg(json_build_object('id', title_id, 'name', display_name)), '[]') FROM editor_title_catalog)")
        tr["catalog"] = [int(t["id"]) for t in cat]
        tr["names"] = {int(t["id"]): t["name"] for t in cat}
        tr["limit"] = min(TITLE_LIMIT, int(tr.get("owned_limit") or TITLE_LIMIT))
    ceiling = None
    try:
        n = len(skills.talents_for(ctx, int(b["profession"])))
        if n:
            ceiling = character.CI.talent_point_ceiling(n, character._talent_rate(ctx))
    except Exception:          # noqa: BLE001
        ceiling = None
    return {"data": data, "values": values, "slots": slots, "rates": rates, "appraisal_bp": int(appraisal[0]) if appraisal else 0,
            "policy": lambda item: pol.get(int(item)) or fallback(item), "chest_ready": chest_ready,
            "title_expert": float(rates.get(TITLE_SWITCH, 0)) == 1, "titles": tr, "talent_ceiling": ceiling}


# ---- the Skills page's "Finish main chains through Lv" (modules/skills.py quest_chain) pays the same rewards
def finisher_inputs(ctx, cid):
    """The reward inputs for one character's main-chain finisher (read once, before the write)."""
    rb = ctx.need_rb()
    d = rb.dump(int(cid))
    b = d["character_base"][0]
    rules = skills.quest_rules()["quests"]
    camp = skills.CAMP_KEYS.get(int(b["camp"]))
    rw = _reward_inputs(ctx, rb, d, main_quests(rules, camp, character.LEVEL_CAP))
    # W24 (the admin d155): the finisher pays each quest's BASE values (its own or the GM override row), not scaled by the
    # server rates; (d154) every item of a choice menu. The account maxer keeps the hand-in rules (rates, one pick).
    rw["rates"] = {}
    rw["all_choices"] = True
    return {"rw": rw, "meta_of": rb.item_meta}


def finisher_rewards(inputs, d, quest_ids, rules):
    """(rewards, SQL, base values) for finishing quest_ids on the character `d` as the server's hand-ins would: EXP
    levels the character up like the game does (up to 200), the rest as in the maxer. The SQL includes the
    character_base UPDATE (with its revision counters)."""
    after = copy.deepcopy(d)
    b = d["character_base"][0]
    rewards, sql, values = pay_rewards(after, sorted(int(q) for q in quest_ids), rules, inputs["rw"], inputs["meta_of"],
                                       character.LEVEL_CAP, int(b["fighter_job_lv"]), int(b["fighter_job_exp"]))
    if (rewards["level"], rewards["exp_after"]) != (int(b["fighter_job_lv"]), int(b["fighter_job_exp"])):
        values.update(fighter_job_lv=rewards["level"], fighter_job_exp=rewards["exp_after"])
    if values:
        sql.insert(0, update_sql("character_base", {"id": int(b["id"])}, values))
    return rewards, sql, values


def finisher_fields(rewards):
    f = ["character_quests.*", "character_base.fighter_job_lv", "character_base.fighter_job_exp", "character_base.Money",
         "character_base.Stone", "character_base.SkillPoint", "character_base.SkillExp", "character_items.*"]
    return f + [x for x in _fields({"rewards": rewards}) if x in (CHEST_FIELD, TITLE_FIELD)]


def _inputs(ctx, cid):
    rb = ctx.need_rb()
    d = rb.dump(cid)
    if not d.get("character_base"):
        raise NotFound("no such character")
    b = d["character_base"][0]
    if b.get("lifecycle_state") != "active":
        raise Refused("%s is deleted" % b["name"])
    prof = int(b["profession"])
    # MAXER-SKILLS: only real skills of the character's own faction (no Sparta portals for an Athenian, no "Portal: Newbie")
    return rb, d, skills.families_for(ctx, prof, int(b.get("camp") or 0)), skills.talents_for(ctx, prof), skills.quest_rules()["quests"]


def _checker(ctx, rb):
    """Natural check (level / EXP / zodiac / skills / talents / items) and Item legality (gear rules), as one list."""
    from . import natural, legality
    content = skills.content(ctx)
    cat, cli = rb.cat(), rb.client()["items"]

    def check(d):
        b = d["character_base"][0]
        nat = [f for f in natural.check(rb, d, content) if f.get("rule") != "structure"]
        leg = [{"rule": f["rule"], "where": "%s (%s)" % (f["item"], f["where"]), "key": "item %s" % f["item"], "message": f["message"],
                "severity": f["severity"]}
               for f in legality.item_findings(b, d.get("character_items") or [], rb.item_meta, cli, cat["attributes"])]
        return merge_findings(nat, leg)
    return check


def _project(after, cid, slot, vals):
    """Put one worn row's new values into the projected rows (insert when the slot is empty)."""
    items = after.setdefault("character_items", [])
    row = next((r for r in items if int(r["item_location"]) == inventory.LOC_EQUIP and int(r["slot_index"]) == slot), None)
    if row is None:
        items.append(dict(vals, id=None, user_id=cid, item_location=inventory.LOC_EQUIP, slot_index=slot))
    else:
        row.update(vals)


def _at_level(after, level):
    """A view of the projected rows with the level the maxer sets (character_base is only written at the end)."""
    v = dict(after)
    v["character_base"] = [dict(after["character_base"][0], fighter_job_lv=max(int(after["character_base"][0]["fighter_job_lv"]), int(level)))]
    return v


def socket_trim(item, item_level):
    """Keep only the holy sockets the game can drill on an item of this level (inventory.SOCKET_LEVEL:
    HolyStoneDrillEligibilityPolicy, socket 1 at 100+, 2 at 120+, 3 and 4 at 140+); clears the rest. Returns the count."""
    n = int(item.get("holy_socket_count") or 0)
    keep = 0
    while keep < n and item_level >= inventory.SOCKET_LEVEL.get(keep + 1, 140):
        keep += 1
    for i in range(keep + 1, 7):
        for f in ("holy_socket%d_effect_id", "holy_socket%d_level", "holy_socket%d_value"):
            if (f % i) in item:
                item[f % i] = None
    item["holy_socket_count"] = keep
    return keep


def mount_level(level):
    """The mount and mount-gear level the quick-max picks: the character's level rounded down to 10, 40..120; None
    below 40 (no mount gear exists there)."""
    lv = min(120, int(level) // 10 * 10)
    return lv if lv >= 40 else None


def pet_targets(pets, stats, sealed, max_level):
    """[(pet, [stat rows])] the pets line raises: owned, not sealed in an item, below the top level or not full."""
    out = []
    for p in pets:
        if p.get("activity_state") not in (None, "owned") or int(p["id"]) in sealed:
            continue
        if int(p["level"]) >= max_level and int(p.get("satiety") or 0) >= 100 and int(p.get("amity") or 0) >= 100:
            continue
        out.append((p, sorted([x for x in stats if int(x["pet_id"]) == int(p["id"])], key=lambda x: int(x["stat_code"]))))
    return out


def _quick_hooks(ctx, rb, cid, o, rw, quick):
    """The quick-max sections as build_plan hooks (see SECTIONS). quick = the database inputs read once (_prepare)."""
    from . import gear_presets as GP, mount_gear as MG
    from decimal import Decimal

    def swap(after, level):
        """Worn pieces below the class's best item for the level -> free bag cells (SQL + projection)."""
        items = after.setdefault("character_items", [])
        b = after["character_base"][0]
        picks = GP.loadout_pick(common.CATALOG.file("items"), int(b["profession"]), int(level))
        used = {int(r["slot_index"]) for r in items if int(r["item_location"]) == inventory.LOC_BAG}
        free = [x for x in range(common.open_bag_slots(after)) if x not in used]     # BAGS-RETAIL
        sql, moved, full = [], [], []
        for r in sorted(items, key=lambda r: int(r["slot_index"])):
            if int(r["item_location"]) != inventory.LOC_EQUIP or int(r["slot_index"]) not in picks:
                continue
            pick = picks[int(r["slot_index"])]
            meta = rb.item_meta(int(r["prop_id"]))
            if int(pick["id"]) == int(r["prop_id"]) or int(meta.get("minlv") or 1) >= int(pick.get("minlv") or 1):
                continue
            if o.get("gear_mode") == "raise" and int(meta.get("minlv") or 1) > int(o.get("asked_level") or o["level"]):
                continue                  # the worn set the level was raised for stays on (mode "raise")
            if r.get("id") is None:
                continue
            if not free:
                full.append(meta["name"])
                continue
            cell = free.pop(0)
            sql.append("UPDATE character_items SET item_location = %d, slot_index = %d, updated_at = now() WHERE id = %d AND user_id = %d"
                       % (inventory.LOC_BAG, cell, int(r["id"]), cid))
            sql.append(_audit(cid, "move", r, {"prop_id": int(r["prop_id"]), "item_quality": r["item_quality"], "item_grade": r["item_grade"],
                                                "item_exp": r.get("item_exp")}))
            r["item_location"], r["slot_index"] = inventory.LOC_BAG, cell
            moved.append("%s (Lv%s)" % (meta["name"], meta.get("minlv") or 1))
        out = {"sql": sql, "lines": [], "notes": [], "warnings": []}
        if moved:
            out["lines"].append(("swap", "%d worn pieces below the best for level %d moved to the bag: %s" % (len(moved), level, ", ".join(moved))))
        if full:
            out["notes"].append(("swap", "Kept on, the bag is full: %s" % ", ".join(full)))
        return out

    def preset(after, level):
        # the swap only empties slots the preset then fills (review 25 Nov): it never runs without the preset, and a
        # preset that cannot run puts the swapped pieces back
        if not o["preset"]:
            return None
        keep = copy.deepcopy(after.get("character_items") or []) if o["swap"] else None
        out = swap(after, level) if o["swap"] else {"sql": [], "lines": [], "notes": [], "warnings": []}
        r = _preset(after, level)
        if r and r.get("failed"):
            if keep is not None:
                # only the item rows go back (the swap touches nothing else; character_base must stay the same object)
                after["character_items"][:] = keep
            return {"notes": [("preset", r["failed"])], "failed": True}
        if r:
            for k in ("sql", "lines", "notes", "warnings"):
                out[k] = (out.get(k) or []) + (r.get(k) or [])
        return out

    def _preset(after, level):
        try:
            # 26 Nov: four holy stones, the client's most; socket_trim below keeps what the item level can drill. The
            # standard preset's two stones took drilled Lv150+ gear from 4 sockets down to 2.
            body = {"preset": "standard", "fill_empty": True, "stones": 4}
            # worn gear that still needs a higher level (mode "skip", or a full bag) is left exactly as it is
            keep = {int(r["slot_index"]) for r in unfit_worn(after.get("character_items"), level, rb.item_meta,
                                                              after["character_base"][0]["profession"])}
            if keep:
                body["slots"] = [x for x in GEAR_SLOTS if x not in keep]
            view, _exp = GP.plan(ctx, cid, body, d=_at_level(after, level))
        except Bad as e:
            if keep and "no worn armor" in str(e):
                # every worn piece is one the gear choice leaves alone (the "fit" line names them)
                return {"notes": [("preset", "Nothing to set: every worn piece is left as it is (the line above)")]}
            return {"failed": "Left out: %s" % e}
        stones = 0
        for r in view["items"]:
            stones += socket_trim(r["after"], int(rb.item_meta(int(r["after"]["prop_id"])).get("minlv") or 0))
            # socket_trim decides the count here, so the preset's own socket notes do not apply
            r["warnings"] = [w for w in r["warnings"] if "can be drilled" not in w and not w.startswith("holy sockets ")]
            if r["new"]:
                r["after"]["bound"] = 1        # gear the maxer makes is bound: a maxed character is not a gear shop
            if r["before"] is not None:
                r["changed"] = any(r["before"].get(k) != v for k, v in r["after"].items() if k in r["before"])
        rows = [r for r in view["items"] if r["changed"]]
        if not rows:
            return None
        sql = GP.rows_sql(rb, after, cid, rows)
        for r in rows:
            _project(after, cid, r["slot"], dict(r["after"]))
        filled = [r["name"] for r in rows if r["new"]]
        kind = "magic" if int(after["character_base"][0]["profession"]) in (2, 3) else "physical"
        lines = []
        if filled:
            lines.append(("preset", "%d empty gear slots filled with the class's best gear for level %d: %s" % (len(filled), level, ", ".join(filled))))
        lines.append(("preset", "%d worn pieces: four %s class stats, %s and holy suit (Worn gear presets, standard, four stones)" % (
            len(rows), kind, "%d holy stones where the game can drill them" % stones if stones else "no holy stones (the game drills level 100+ gear only)")))
        return {"sql": sql, "lines": lines, "warnings": [w for r in rows for w in r["warnings"]]}

    def tail(after, level):
        out = {"sql": [], "lines": [], "notes": [], "warnings": []}
        b = after["character_base"][0]
        if o["mount"]:
            mlv = mount_level(level)
            if mlv is None:
                out["notes"].append(("mount", "Left out: mount gear starts at level 40"))
            else:
                caps = rw.get("gear_caps") or {"quality": inventory.CLIENT_Q, "grade": inventory.CLIENT_G}
                body = {"mount_level": mlv, "gear_level": mlv, "quality": min(caps["quality"], inventory.CLIENT_Q),
                        "grade": min(caps["grade"], inventory.CLIENT_G), "mode": "auto"}
                try:
                    view, _exp = MG.adder_plan(ctx, cid, body, d=_at_level(after, level))
                except Bad as e:
                    view = None
                    out["notes"].append(("mount", "Left out: %s" % e))
                if view and view["changed"]:
                    out["sql"] += MG.pieces_sql(after, cid, view["pieces"])
                    for pc in view["pieces"]:
                        if pc.get("move_to") is not None:
                            for r in after["character_items"]:
                                if int(r["item_location"]) == inventory.LOC_EQUIP and int(r["slot_index"]) == pc["slot"]:
                                    r.update(item_location=inventory.LOC_BAG, slot_index=pc["move_to"])
                        _project(after, cid, pc["slot"], dict(pc["after"]))
                    m = view["pieces"][0]
                    out["lines"].append(("mount", "Mount %s Lv%d (%s); five gear pieces Lv%d at Q%d +%d, %s set for a %s: %s" % (
                        m["name"], m["level"], "kept" if m["what"].endswith("(kept)") else "new" if m["before"] is None or m.get("move_to") is not None
                        else "same mount line, raised to this level", view["pieces"][1]["level"], body["quality"], body["grade"],
                        view["set"], common.CLASS_NAMES.get(int(b["profession"])), ", ".join(view["stat_names"]))))
                    out["warnings"] += view["warnings"]
        if o["pets"]:
            top = quick["pet_max_level"]
            todo = pet_targets(after.get("character_pets") or [], after.get("character_pet_stat_values") or [], quick["sealed_pets"], top)
            names, topped = [], []
            for pet, stats in todo:
                if len(stats) != 6 or pet.get("initial_savvy_source_version") != PET_SAVVY_VERSION:
                    out["notes"].append(("pets", "%s left alone: its savvy rows are not in the server's current form" % pet["name"]))
                    continue
                if pet.get("contributes_to_character"):
                    # the server refuses to level a pet merged into its owner (PetDurableReceiptStatus.PetUnavailable)
                    out["notes"].append(("pets", "%s left alone: it is merged into the character (Pet Unite)" % pet["name"]))
                    continue
                lv = max(int(pet["level"]), top)
                (names if lv != int(pet["level"]) else topped).append(pet["name"])
                for st in (stats if lv != int(pet["level"]) else []):     # Added savvy only moves with the level
                    added = (Decimal(str(st["base_growth_rate"])) + Decimal(str(st["growth_acceleration"]))) * lv
                    out["sql"].append("UPDATE character_pet_stat_values SET added_savvy = (base_growth_rate + growth_acceleration) * %d, "
                                      "revision = revision + 1 WHERE pet_id = %d AND stat_code = %d" % (lv, int(pet["id"]), int(st["stat_code"])))
                    st["added_savvy"] = str(added)
                out["sql"].append("UPDATE character_pets SET level = %d, satiety = 100, amity = 100, revision = revision + 1, updated_at = now() "
                                  "WHERE id = %d AND user_id = %d" % (lv, int(pet["id"]), cid))
                pet.update(level=lv, satiety=100, amity=100)
            if names:
                out["lines"].append(("pets", "%d pet%s to level %d, satiety and amity full: %s" % (len(names), "" if len(names) == 1 else "s", top, ", ".join(names))))
            if topped:
                out["lines"].append(("pets", "Satiety and amity full: %s" % ", ".join(topped)))
            if not after.get("character_pets"):
                out["notes"].append(("pets", "No pet to raise: hatch or add one on Pets & mounts first"))
        if o["warehouse"]:
            wh = quick["warehouse"]
            items = after.setdefault("character_items", [])
            # keys already held count wherever they are, bag or warehouse (review round 4)
            held = sum(int(r["stack"]) for r in items if int(r["prop_id"]) == inventory.STORAGE_KEY
                       and int(r["item_location"]) in (inventory.LOC_BAG, inventory.LOC_WH))
            cap = int(b.get("warehouse_capacity") or inventory.WH_BOX)
            if wh["max_boxes"] * inventory.WH_BOX <= cap:
                out["notes"].append(("warehouse", "Already has every box the published policy opens (%d cells)" % cap))
            else:
                try:
                    plan = inventory.keys_needed(wh["levels"], cap, wh["max_boxes"], held)
                except Bad as e:
                    plan = None
                    out["notes"].append(("warehouse", "Left out: %s" % e))
                if plan and plan["give"]:
                    meta = rb.item_meta(plan["item"])
                    grant = {"quest": 0, "item": plan["item"], "name": meta["name"], "qty": plan["give"], "bound": 1, "quality": 1, "grade": 1, "attrs": []}
                    # rows this plan inserted (negative ids) hold their cells but are never topped up
                    view = [dict(r, prop_id=-1) if r.get("id") is not None and int(r["id"]) < 0 else r for r in items]
                    placed = place_items(view, [grant], rw.get("policy") or _default_policy(rb.item_meta), common.open_bag_slots(after))
                    if placed["chest"]:
                        out["notes"].append(("warehouse", "Left out: the bag has no room for %d %s" % (plan["give"], meta["name"])))
                    else:
                        placed["updates"] = [(next(x for x in items if x.get("id") == r.get("id")), st, add, g) for r, st, add, g in placed["updates"]]
                        _item_sql(cid, placed, out["sql"], items, rw)
                        out["lines"].append(("warehouse", "%s x%d into the bag: the player opens boxes %d-%d at the Warehouse Manager (%d cells). "
                                             "The game allows no other way to open them." % (meta["name"], plan["give"], plan["steps"][0]["box"],
                                                                                              plan["steps"][-1]["box"], plan["target"])))
                elif plan:
                    out["notes"].append(("warehouse", "The character already holds the %s x%d that open every box; the player opens them at the Warehouse Manager"
                                         % (rb.item_meta(plan["item"])["name"], plan["total"])))
        return out
    return {"preset": preset, "tail": tail}


def _quick_inputs(rb):
    from . import pets as P
    pol = rb.pg.json(inventory.POLICY_SQL) or {"revision": None, "levels": []}
    levels = pol.get("levels") or []
    sealed = {int(x) for x in _rows(rb, "(SELECT coalesce(json_agg(pet_id), '[]') FROM sealed_pet_items)")}
    return {"warehouse": {"levels": levels, "max_boxes": (max([int(l["capacity"]) for l in levels] or [inventory.WH_BOX]) // inventory.WH_BOX)},
            "pet_max_level": int(P.sim_content(rb)["max_level"]), "sealed_pets": sealed}


def effective(o, d, meta_of):
    """The options the plan runs with: mode "raise" lifts the level to the worn set's highest requirement (asked_level
    keeps the level chosen on the page). The level never goes below the character's own (build_plan refuses that)."""
    if o.get("gear_mode") != "raise":
        return o
    lvl, _why = raise_level(d, max(int(o["level"]), int(d["character_base"][0]["fighter_job_lv"])), meta_of)
    return dict(o, level=max(lvl, int(o["level"])), asked_level=int(o["level"]))


def _prepare(ctx, cid, o):
    """The plan's inputs (read once) and a function that plans against any dump of the character."""
    rb, d, fams, talents, rules = _inputs(ctx, cid)
    b = d["character_base"][0]
    o = effective(o, d, rb.item_meta)
    camp = skills.CAMP_KEYS.get(int(b["camp"]))
    rw = _reward_inputs(ctx, rb, d, main_quests(rules, camp, o["level"])) if o["quests"] and o["rewards"] else {}
    rw["gear_caps"] = gear_caps(rw.get("rates") or read_rates(rb))
    check = _checker(ctx, rb)
    hooks = _quick_hooks(ctx, rb, int(cid), o, rw, _quick_inputs(rb)) if (o["preset"] or o["mount"] or o["pets"] or o["warehouse"]) else {}
    return d, o, lambda dump: build_plan(dump, o, fams, talents, rules, rb.client()["items"], rb.item_meta, rw, check, hooks)


def _fields(p, o=None):
    f = list(FIELDS)
    if o and o.get("pets"):
        f += PET_TABLE_FIELDS
    if p.get("rewards"):            # a fresh bag at Apply time may send items to the chest even when the preview did not
        f += [CHEST_FIELD, TITLE_FIELD]
    return f


def _public(p):
    r = p.get("rewards")
    if r:
        r = {k: v for k, v in r.items() if k != "grants"}
    return {"changes": p["changes"], "sections": p.get("sections") or {}, "notes": p.get("notes") or {}, "rewards": r,
            "warnings": p["warnings"], "findings": p["findings"], "token": _token(p), "can_apply": bool(p["sql"])}


def _token(p):
    """The preview's fingerprint: Apply (and a staged save when it is applied) answers 409 when the plan it would
    write now differs from the one the page showed."""
    import hashlib
    return hashlib.sha256(json.dumps(p["sql"], default=str).encode()).hexdigest()


@M.post(r"preview/(\d+)")
def preview(ctx, cid):
    cid = int(cid)
    o = options(ctx.body.get("options"))
    d, o, run = _prepare(ctx, cid, o)
    p = run(d)
    b = d["character_base"][0]
    return dict(_public(p), name=b["name"], level=b["fighter_job_lv"], target_level=o["level"], gear_mode=o["gear_mode"],
                gear_modes=GEAR_MODES, **{"class": common.CLASS_NAMES.get(b["profession"]),
                "online": common.online_info(ctx.app, cid)["online"]})


@M.post(r"apply/(\d+)")
def apply(ctx, cid):
    cid = int(cid)
    o = options(ctx.body.get("options"))
    d, o, run = _prepare(ctx, cid, o)
    p = run(d)
    name = d["character_base"][0]["name"]
    if ctx.body.get("confirm") != name:
        raise Bad("type the character's name, %s, to confirm" % name)
    if p["findings"]:
        raise Refused("refused: the result would not pass the editor's own checks - " +
                      "; ".join("%s: %s" % (f["where"], f["message"]) for f in p["findings"][:8]))
    if ctx.body.get("token") != _token(p):
        raise common.Conflict("%s or this server changed since the preview: preview again" % name)
    if not p["sql"]:
        raise Bad("nothing to change: %s is already there" % name)
    # the History line names every section first, so a long item list never hides one (review 25 Nov)
    secs = [k for k in SECTIONS if (p.get("sections") or {}).get(k)]
    action = ("maxer [%s]: " % ", ".join(secs) + "; ".join(p["changes"]))[:400]
    # 25 Nov: the quick-max may be kept back (Save: draft / at a time). Every check above runs again when it is applied.
    common.stage_point("character", "character_login", target=name, action=action,
                       tables=sorted({f.partition(".")[0] for f in _fields(p, o)}))

    def build(now):
        p2 = run(now)
        if _token(p2) != ctx.body.get("token"):
            # checked again inside the write: the rows the transaction sees must give exactly the previewed plan
            raise common.Conflict("%s changed since the preview: preview again" % name)
        if not p2["sql"]:
            raise Bad("nothing to change: %s is already there" % name)
        if p2["findings"]:
            raise Refused("refused: the character changed and the result would no longer pass the editor's checks")
        return p2["sql"]
    # titles: database triggers own those revisions (title_grants writes with cross_bumps=False); inventory_revision is
    # added once by char_write for character_items.
    r = ctx.char_write(cid, action, build, fields=_fields(p, o))
    r.update(_public(p))
    return r


# MAXER-SKILLS (the admin 26 Nov): "Remove invalid skills" for characters already maxed. The rule and the write live in
# skills.invalid_remove (the Skills page shows the list); the route is here because the maxer's saves may be kept back
# (lane "login"), like the maxer itself, while other character edits apply at once.
@M.post(r"invalid-skills/(\d+)")
def invalid_skills(ctx, cid):
    return skills.invalid_remove(ctx, cid)


# CLASS-AUTOSKILL (the admin 26 Nov): "Auto-skill (best for class)" on the Skills page. The rule and the write live in
# skills.autoskill_apply; the route is here so the save may be kept back (lane "login"), like invalid-skills above.
@M.post(r"autoskill/(\d+)")
def autoskill(ctx, cid):
    return skills.autoskill_apply(ctx, cid)
