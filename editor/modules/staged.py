"""modules/staged.py - Server > Staged changes: saves kept as drafts, dated, or queued for the next release (editor
overhaul, Phase 1). Engine and rules: modules/_staging.py. Page: static/modules/staged.js.
Applying replays the save through its own page's route, so every check and the version guard run again."""
from . import common, _staging as SG
from .common import Bad

M = common.module(
    "staged", "Staged changes", icon={"sprite": 664}, order=69, status="ready", needs_character=False, parent="server",
    description="Saves kept back: drafts, saves set for a date and time, and saves queued for the next release. "
                "Apply, move or cancel them here.")


def _actor():
    return getattr(common.ACTOR, "name", None) or "editor"


@M.get("list")
def list_items(ctx):
    show = ctx.q("show", "open")
    items = [SG.public(i) for i in SG.load_all(ctx.app)]
    if show == "open":
        items = [i for i in items if i["status"] in SG.OPEN or i["status"] in ("failed", "stale")]
    items.sort(key=lambda i: (i["status"] not in SG.OPEN, i.get("at") or "9999", i["created"]))
    recent_client = [common.public_change(c) for c in ctx.app.changes[-300:]
                     if c.get("applies") == "next_client_update" and not c.get("undone")]
    return {"items": items, "zone": "AEST (Australia/Brisbane)", "job": {"last": SG.JOB.last, "error": SG.JOB.error,
            "running": bool(SG.JOB.thread and SG.JOB.thread.is_alive())},
            "counts": {s: sum(1 for i in items if i["status"] == s) for s in SG.STATUSES},
            "client_changes": recent_client[-50:]}


def _id(ctx):
    sid = str(ctx.body.get("id") or "")
    if not sid:
        raise Bad("Which staged change?")
    return sid


@M.get(r"item/([a-z0-9\-]{1,64})")
def item(ctx, sid):
    it = SG.get(ctx.app, sid)
    out = SG.public(it)
    out["body"] = it.get("body")
    return out


@M.post("apply")
def apply_one(ctx):
    return {"item": SG.apply(ctx.app, _id(ctx), actor=_actor())}


@M.post("cancel")
def cancel(ctx):
    return {"item": SG.cancel(ctx.app, _id(ctx), actor=_actor())}


@M.post("move")
def move(ctx):
    return {"item": SG.reschedule(ctx.app, _id(ctx), ctx.body.get("when"), ctx.body.get("at"), actor=_actor())}


@M.post("apply-queued")
def apply_queued(ctx):
    """Apply every queued item, oldest first (for a zero-player release). Stops at nothing: each item's own result."""
    lane = ctx.body.get("lane")
    items = [i for i in SG.load_all(ctx.app) if i.get("status") == "queued" and (not lane or i.get("lane") == lane)]
    items.sort(key=lambda i: i["created"])
    return {"results": [SG.apply(ctx.app, i["id"], actor=_actor()) for i in items]}


@M.get("summary")
def summary(ctx):
    """For the top bar: how many saves are waiting, and how many were not applied (failed or changed since staged)."""
    items = SG.load_all(ctx.app)
    return {"waiting": sum(1 for i in items if i.get("status") in SG.OPEN),
            "problems": sum(1 for i in items if i.get("status") in ("failed", "stale"))}
