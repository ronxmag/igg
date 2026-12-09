"""Editor roles (the admin, console er1 "yes", 8 Dec 2026): GM and server controller.

Every route has a tier. The rule is fail-safe:
  - GET (a lookup) is "gm" unless it is listed in CONTROLLER_GET (reading player mail).
  - POST (a write) is "controller" unless it is listed in GM_POST (support work: lookups, logged item grants, bans,
    per-character fixes, previews).
So a new write route is controller-only until someone classifies it here, and tests/test_roles_unit.py fails on a
listed pattern that no longer matches a registered route (a typo or a renamed route must not silently widen nothing).

Roles: "controller" sees and does everything. "gm" gets 403 on controller routes. No signed-in account (a local
editor started without --account-auth) and the owner recovery login are controller.
er1's controller list: server rates and switches, granting GM or editor rights, account deletes and password resets,
mail to everyone, reading player mail, backup, restore, release and server controls; plus game-data design edits
(world, curves, drops, NPCs, events...), which er1 left out of the GM list ("lookups, logged item grants, bans and
support tools").
"""
ROLES = ("gm", "controller")

# (module, POST pattern as registered): writes a GM may make.
GM_POST = {
    ("accounts", "create"), ("accounts", r"(\d+)/edit"), ("accounts", r"(\d+)/ban"),
    ("account_tools", "renumber/preview"),
    ("all_titles", r"apply/(\d+)"),
    ("awards", "check"), ("awards", "item"),
    ("buffs", r"apply/(\d+)"), ("buffs", r"remove/(\d+)"), ("buffs", r"queue/(\d+)"),
    ("character", r"save/(\d+)"), ("character", "account/create"), ("character", r"account/(\d+)/rename"),
    ("character", r"account/(\d+)/edit"), ("character", r"account/(\d+)/email"), ("character", r"account/(\d+)/ban"),
    ("character", r"lifecycle/(\d+)/(delete|restore)"), ("character", r"lifecycle/(\d+)/swap"),
    ("character", r"identity/(\d+)"), ("character", "holds/release"), ("character", "holds/reserve"),
    ("curves", "preview"), ("drops", "scale/preview"), ("npc_dialogue", "preview"),
    ("favourites", "capture"), ("favourites", "preview"), ("favourites", "apply"), ("favourites", "give"),
    ("favourites", "give-chest"),
    ("gear_presets", r"preview/(\d+)"), ("gear_presets", r"apply/(\d+)"),
    ("gear_presets", r"loadout/preview/(\d+)"), ("gear_presets", r"loadout/apply/(\d+)"),
    ("gearstats", r"apply/(\d+)"),
    ("guild", "create"), ("guild", r"g/(\d+)/edit"), ("guild", r"g/(\d+)/member/add"),
    ("guild", r"g/(\d+)/member/(\d+)/edit"), ("guild", r"g/(\d+)/member/(\d+)/remove"), ("guild", r"g/(\d+)/leader"),
    ("guild", r"repair/(\d+)"),
    ("inventory", r"set/(\d+)"), ("inventory", r"delete/(\d+)"), ("inventory", r"move/(\d+)"),
    ("inventory", r"warehouse-keys/(\d+)"), ("inventory", r"change/(\d+)"),
    ("legality", r"fix/(\d+)"),
    ("library", r"give/(\d+)"),
    ("mail", "send"),
    ("maxer", r"preview/(\d+)"), ("maxer", r"apply/(\d+)"), ("maxer", r"invalid-skills/(\d+)"),
    ("maxer", r"autoskill/(\d+)"),
    ("mount_gear", r"preview/(\d+)"), ("mount_gear", r"apply/(\d+)"), ("mount_gear", r"adder/preview/(\d+)"),
    ("mount_gear", r"adder/apply/(\d+)"),
    ("pets", "sim/merge"), ("pets", "sim/rebirth"), ("pets", "sim/fictitious"), ("pets", "sim/plan"),
    ("pets", r"legal/(\d+)"), ("pets", r"pet/(\d+)/apply-sim"), ("pets", r"pet/(\d+)/add"), ("pets", r"pet/(\d+)/delete"),
    ("pets", r"pet/(\d+)/edit"), ("pets", r"pet/(\d+)/skill"), ("pets", r"pet/(\d+)/autoskill-plan"),
    ("pets", r"pet/(\d+)/max"), ("pets", r"pet/(\d+)/appearance"), ("pets", r"shed/(\d+)"),
    ("pets", r"mount/(\d+)/add"), ("pets", r"mount/(\d+)/ride"), ("pets", r"mount/(\d+)/unequip"),
    ("pets", r"mount/(\d+)/set"), ("pets", r"mount/(\d+)/delete"),
    ("player_health", "check"), ("player_health", "fix"),
    ("skills", r"skills/(\d+)"), ("skills", r"talents/(\d+)"), ("skills", r"grids/(\d+)"), ("skills", r"base/(\d+)"),
    ("skills", r"quests/(\d+)"), ("skills", r"questchain/(\d+)"), ("skills", r"daily/(\d+)"),
    ("skills", r"appraisal/(\d+)"), ("skills", r"title-grants/(\d+)"),
    ("staged", "cancel"),
    ("title_giver", r"apply/(\d+)"),
    ("world", "targets"), ("hub", "spawns/fill/preview"),
}

# (module, GET pattern as registered): lookups only a controller may make.
CONTROLLER_GET = {
    ("mail", "search"), ("mail", r"letter/(\d+)"),
}

# Core routes (common._core, no module): POST edit/<cid>/<field> and kick/<cid> are character support work.
CORE_GM_POST = {"edit", "kick"}


def route_tier(module, method, pattern):
    if method == "GET":
        return "controller" if (module, pattern) in CONTROLLER_GET else "gm"
    return "gm" if (module, pattern) in GM_POST else "controller"


def core_tier(method, head):
    if method == "GET":
        return "gm"
    return "gm" if head in CORE_GM_POST else "controller"


def legacy_tier(method, path, body):
    """server.py's own /api/... routes (outside /api/m)."""
    if method == "GET":
        return "gm"
    if path.startswith("/api/rates/"):
        return "controller"
    if path == "/api/account":
        return "controller" if (body or {}).get("sub") == "set-password" else "gm"
    if path.startswith("/api/character/") or path.startswith("/api/reborn/character/"):
        return "gm"
    if path == "/api/undo":
        return "gm"       # server.py re-checks: a GM may undo a character's change only
    return "controller"


def normalise(role):
    """The stored editor_role -> "gm" | "controller". Missing column, NULL or anything unknown = controller: today's
    editor_admin accounts keep full rights until a controller marks someone GM."""
    return "gm" if role == "gm" else "controller"


def allowed(role, tier):
    return tier == "gm" or role == "controller"


REFUSED = "Your editor role is GM; this needs the server controller role (ask a controller)."
