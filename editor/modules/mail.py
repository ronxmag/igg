"""modules/mail.py - MAIL-PARCEL step B: the GM page for player letters. Page: static/modules/mail.js.
Unit test: tests/test_mail_unit.py; page test: tests/test_mail_ui.cjs.

Server side (godswar-dev/server, migration 20261205_262_mail_letters; Infrastructure/Mail/MailStore.cs):
  * mail_letters: one row per letter, owned by the recipient. sender_character_id is NULL for GM and system letters and
    sender_name is kept as written. MAIL-RULES (7 Dec 2026): letters never expire (expires_at is 100 years ahead; the
    old 30-day ones were lifted by migration 265), soft-deleted (deleted_at + deleted_by player|gm|expiry|recall,
    both set or both NULL). At most 30 unread sent letters per account (the game's /mail recall frees one). The game lists only rows with deleted_at IS NULL AND expires_at > now().
  * mail_blocks: character_id does not accept letters from blocked_character_id.
  * Step C (migration 20261205_264_mail_attachments; MailStore.Parcels.cs): mail_letters.silver (silver sent) and
    returned_at; each attachment is a prize_chest_entries row with mail_letter_id (kind 'silver', or 'mail_item' pointing
    at the posted character_items row, location 5 = in the post, still the sender's). Collected = claimed_at set. A
    return re-points the waiting rows to the new 'returned' letter with source 'mail-return:<original id>'; a parcel
    row the sweep closes gets '[closed: ...' in its note. The page shows these read-only (parcels flag in readiness).
The game reads the table on /mail and at world entry, so there is no push from here: a GM letter shows at the player's
next /mail or world entry. Switch: the hot rate mail.letters (Server rates page).

Text must be printable ASCII without '|' (the game channel is 7-bit and '|' is the client's colour escape): clean() is the
same rule as MailRules.Clean (each character of the first <limit> becomes itself or a space, then trimmed).

Writes go through world._write (rows_write: backup, change log with the editor account, Undo). Sending inserts one row
(Undo deletes it); deleting sets deleted_at/deleted_by (Undo clears them). Neither needs a re-insert, which an identity
column would refuse.
"""
import datetime

from . import common, world as W, _account_holds as AH
from .common import Bad, NotFound, Refused, lit

M = common.module(
    "mail", "Mail",
    icon={"sprite": 1063},
    order=86,
    status="ready",
    parent="players",
    description="Player letters: search who wrote to whom, read and delete a letter, send a GM letter, and see who sent "
                "the most this week.",
    needs_character=False,
)

TABLE = "mail_letters"
BLOCKS = "mail_blocks"
KEEP_YEARS = 100          # MailRules.KeepYears (MAIL-RULES: letters never expire)
SUBJECT_MAX = 40          # MailRules.MaxSubjectLength
BODY_MAX = 400            # MailRules.MaxBodyLength
SENDER_MAX = 32           # mail_letters.sender_name varchar(32)
NAME_MAX = 32             # character names are shorter; anything longer cannot match
MAILBOX_SIZE = 50         # MailRules.MailboxSize (the game refuses player letters past it; a GM letter still goes in)
PAGE_SIZE = 50
TOP_DAYS = 7
RAW_MAX = 4000            # refuse silly request sizes before cleaning
BRISBANE = datetime.timezone(datetime.timedelta(hours=10))
SWITCH = "mail.letters"
NO_PUSH = ("Players are not told straight away: the game reads letters when the player types /mail or enters the world, "
           "so a GM letter shows at their next /mail or login.")


# =========================================================================== text
def clean(text, limit):
    """MailRules.Clean: printable ASCII only; '|', tabs, line breaks and anything else become spaces; cut to limit, then
    trimmed."""
    s = "" if text is None else str(text)
    return "".join(ch if " " <= ch <= "~" and ch != "|" else " " for ch in s[:limit]).strip()


def _raw(v, what):
    if v is None:
        return ""
    if not isinstance(v, str):
        raise Bad("%s must be text" % what)
    if len(v) > RAW_MAX:
        raise Bad("%s is far too long" % what)
    return v


def _when(value):
    if value is None:
        return None
    if isinstance(value, str):
        value = datetime.datetime.fromisoformat(value.replace("Z", "+00:00"))
    return value.astimezone(BRISBANE).strftime("%Y-%m-%d %H:%M")


# =========================================================================== readiness
PARCEL_COLUMNS = (("public.mail_letters", ("silver", "returned_at")),
                  ("public.prize_chest_entries", ("mail_letter_id", "item_instance_id")))


def ready_sql():
    """json {table, read, write, blocks, parcels}: the letters table exists, and the editor's role may read / change it
    (the live editor runs as its own role gweditor; server migration 262 grants it these rights,
    sql/mail-editor-grants.sql is the fallback for a role created later). parcels: migration 264's columns are there and
    the role may read the Prize Chest and items (attachments are shown only then)."""
    def priv(rel, privs):
        return ("coalesce((SELECT bool_and(has_table_privilege(current_user, x.c, p)) FROM (SELECT to_regclass('%s') AS c) x, "
                "unnest(ARRAY[%s]) p WHERE x.c IS NOT NULL), false)" % (rel, ", ".join(lit(p) for p in privs)))
    want = sum(len(cols) for _, cols in PARCEL_COLUMNS)
    cols = " OR ".join("(a.attrelid = to_regclass(%s) AND a.attname IN (%s))" % (lit(rel), ", ".join(lit(c) for c in names))
                       for rel, names in PARCEL_COLUMNS)
    parcels = ("((SELECT count(*) FROM pg_attribute a WHERE a.attnum > 0 AND NOT a.attisdropped AND (%s)) = %d AND %s AND %s)"
               % (cols, want, priv("public.prize_chest_entries", ["SELECT"]), priv("public.character_items", ["SELECT"])))
    return ("json_build_object('table', to_regclass('public.%s') IS NOT NULL, 'read', %s, 'write', %s, 'blocks', %s, 'parcels', %s)"
            % (TABLE, priv("public." + TABLE, ["SELECT"]), priv("public." + TABLE, ["SELECT", "INSERT", "UPDATE"]),
               priv("public." + BLOCKS, ["SELECT"]), parcels))


MISSING = ("This database has no letters table yet. It arrives with the game server release that adds player mail; "
           "until then there is nothing to show here.")
NO_READ = ("The letters table is in this database, but the editor's database account may not read it yet. The server "
           "administrator needs to run the editor grants for mail first.")
NO_WRITE = ("The editor's database account may read letters but not change them yet, so sending and deleting are off "
            "until the editor grants for mail are run.")


def readiness(ctx):
    r = W._q(ctx, ready_sql()) or {}
    if not r.get("table"):
        return {"ready": False, "writable": False, "reason": MISSING}
    if not r.get("read"):
        return {"ready": False, "writable": False, "reason": NO_READ}
    return {"ready": True, "writable": bool(r.get("write")), "blocks": bool(r.get("blocks")),
            "parcels": bool(r.get("parcels")), "reason": None if r.get("write") else NO_WRITE}


def _need_ready(ctx, write=False):
    r = readiness(ctx)
    if not r["ready"]:
        raise Refused(r["reason"])
    if write and not r["writable"]:
        raise Refused(NO_WRITE)
    return r


# =========================================================================== SQL builders (pure; unit-tested)
LETTER_COLS = """'id', m.id, 'created_at', m.created_at, 'expires_at', m.expires_at, 'read_at', m.read_at,
    'deleted_at', m.deleted_at, 'deleted_by', m.deleted_by, 'kind', m.kind, 'subject', m.subject, 'postage', m.postage,
    'sender_name', m.sender_name, 'sender_id', m.sender_character_id, 'sender_now', s.name,
    'recipient_id', m.recipient_character_id, 'recipient', r.name,
    'shown', m.deleted_at IS NULL AND m.expires_at > now(),
    'days_left', CASE WHEN m.expires_at > now() THEN ceil(extract(epoch FROM m.expires_at - now()) / 86400)::int ELSE 0 END"""
# Step C attachment rows of a letter: its own, and those a return re-pointed to the 'returned' letter (source
# 'mail-return:<id>'). The bare 'mail-return' rows the sweep makes for orphaned items belong to no letter.
def _chest_rows(letter):
    return "(e.mail_letter_id = %s OR e.source = 'mail-return:' || %s::text)" % (letter, letter)


# One letter's attachments in short, for the list (only with parcels): silver sent, item rows, and how many rows are
# still waiting, collected, or closed by the sweep.
POST_COLS = (""", 'silver', m.silver, 'returned_at', m.returned_at, 'post', (SELECT json_build_object(
    'items', count(*) FILTER (WHERE e.kind = 'mail_item'), 'silver_rows', count(*) FILTER (WHERE e.kind = 'silver'),
    'silver_sum', coalesce(sum(e.quantity) FILTER (WHERE e.kind = 'silver'), 0),
    'waiting', count(*) FILTER (WHERE e.claimed_at IS NULL),
    'closed', count(*) FILTER (WHERE e.claimed_at IS NOT NULL AND strpos(coalesce(e.note, ''), '[closed:') > 0),
    'collected', count(*) FILTER (WHERE e.claimed_at IS NOT NULL AND strpos(coalesce(e.note, ''), '[closed:') = 0),
    'returned', count(*) FILTER (WHERE starts_with(coalesce(e.source, ''), 'mail-return:')))
    FROM public.prize_chest_entries e WHERE %s)""" % _chest_rows("m.id"))
JOINS = ("FROM public.mail_letters m LEFT JOIN public.character_base r ON r.id = m.recipient_character_id "
         "LEFT JOIN public.character_base s ON s.id = m.sender_character_id")


def _has(col, needle):
    """Case-insensitive substring test with no LIKE wildcards in user text."""
    return "strpos(lower(coalesce(%s, '')), lower(%s)) > 0" % (col, lit(needle))


def search_sql(name="", who="any", include_hidden=False, page=1, size=PAGE_SIZE, parcels=False):
    """json {total, rows[]}: letters newest first. name matches the sender's name as written, the sender's current
    character name, or the recipient's name (who = from | to | any). parcels adds silver / items / post per row."""
    if who not in ("any", "from", "to"):
        raise Bad("search by sender, recipient or either")
    where = []
    if name:
        sent = "(%s OR %s)" % (_has("m.sender_name", name), _has("s.name", name))
        to = _has("r.name", name)
        where.append({"from": sent, "to": to}.get(who, "(%s OR %s)" % (sent, to)))
    if not include_hidden:
        where.append("m.deleted_at IS NULL AND m.expires_at > now()")
    cond = ("WHERE " + " AND ".join(where)) if where else ""
    page = max(1, int(page))
    size = max(1, min(200, int(size)))
    return ("(SELECT json_build_object('total', (SELECT count(*) %s %s), 'rows', coalesce((SELECT json_agg(x.j ORDER BY x.id DESC) "
            "FROM (SELECT m.id, json_build_object(%s) AS j %s %s ORDER BY m.id DESC LIMIT %d OFFSET %d) x), '[]'::json)))"
            % (JOINS, cond, LETTER_COLS + (POST_COLS if parcels else ""), JOINS, cond, size, (page - 1) * size))


def letter_sql(letter_id, parcels=False):
    return ("(SELECT json_build_object(%s, 'body', m.body, 'recipient_account', r.account_id, 'sender_account', s.account_id) "
            "%s WHERE m.id = %d)" % (LETTER_COLS + (POST_COLS if parcels else ""), JOINS, int(letter_id)))


def attachments_sql(letter_id):
    """json [rows]: the Prize Chest rows of one letter (read-only): what, how many, whose chest, collected when, and
    whether a posted item is still in the post (character_items location 5)."""
    return ("(SELECT coalesce(json_agg(json_build_object('id', e.id, 'kind', e.kind, 'item_id', e.item_id, "
            "'quantity', e.quantity, 'quality', e.item_quality, 'grade', e.item_grade, 'character_id', e.character_id, "
            "'holder', c.name, 'claimed_at', e.claimed_at, 'source', e.source, 'note', e.note, "
            "'instance_id', e.item_instance_id, 'in_post', coalesce(i.item_location = 5, false)) ORDER BY e.id), '[]'::json) "
            "FROM public.prize_chest_entries e LEFT JOIN public.character_base c ON c.id = e.character_id "
            "LEFT JOIN public.character_items i ON i.id = e.item_instance_id WHERE %s)" % _chest_rows(int(letter_id)))


def top_senders_sql(days=TOP_DAYS, limit=10):
    return ("(SELECT coalesce(json_agg(json_build_object('sender_name', t.sender_name, 'kind', t.kind, 'letters', t.n, "
            "'recipients', t.r) ORDER BY t.n DESC, t.sender_name), '[]'::json) FROM (SELECT m.sender_name, m.kind, count(*) AS n, "
            "count(DISTINCT m.recipient_character_id) AS r FROM public.mail_letters m WHERE m.created_at > now() - "
            "make_interval(days => %d) GROUP BY m.sender_name, m.kind ORDER BY count(*) DESC, m.sender_name LIMIT %d) t)"
            % (int(days), int(limit)))


def recipient_sql(name):
    """json {id, name, inbox} of the live character with this name (case-insensitive), or null."""
    return ("(SELECT json_build_object('id', c.id, 'name', c.name, 'inbox', (SELECT count(*) FROM public.mail_letters m "
            "WHERE m.recipient_character_id = c.id AND m.deleted_at IS NULL AND m.expires_at > now())) "
            "FROM public.character_base c WHERE lower(c.name) = lower(%s) AND %s ORDER BY c.id LIMIT 1)"
            % (lit(name), AH.name_held("c")))


def send_sql(recipient_id, sender_name, subject, body):
    """The GM letter: kind 'gm', no sender character, no postage, never expires (as MailStore.SendAsync)."""
    return ("INSERT INTO public.mail_letters (recipient_character_id, sender_character_id, sender_name, kind, subject, body, "
            "postage, expires_at) VALUES (%d, NULL, %s, 'gm', %s, %s, 0, transaction_timestamp() + make_interval(years => %d))"
            % (int(recipient_id), lit(sender_name), lit(subject), lit(body), KEEP_YEARS))


def delete_sql(letter_id):
    """[guard, update]: only a letter that is not deleted yet; both columns in one statement (the table's CHECK)."""
    i = int(letter_id)
    return ["DO $gwml$ BEGIN IF NOT EXISTS (SELECT 1 FROM public.mail_letters WHERE id = %d AND deleted_at IS NULL) THEN "
            "RAISE EXCEPTION 'gwadmin-conflict: this letter was already deleted (or is gone)'; END IF; END $gwml$" % i,
            "UPDATE public.mail_letters SET deleted_at = now(), deleted_by = 'gm' WHERE id = %d AND deleted_at IS NULL" % i]


def check_send(b):
    """Cleaned {to, sender_name, subject, body} of a send request; Bad when something required is empty."""
    if not isinstance(b, dict):
        raise Bad("the letter is malformed")
    to = _raw(b.get("to"), "The recipient").strip()
    if not to:
        raise Bad("type the name of the character to write to")
    if len(to) > NAME_MAX:
        raise Bad("no character has a name that long")
    sender = clean(_raw(b.get("sender_name"), "From"), SENDER_MAX) or "GM"
    subject = clean(_raw(b.get("subject"), "The subject"), SUBJECT_MAX)
    body = clean(_raw(b.get("body"), "The text"), BODY_MAX)
    if not subject:
        raise Bad("the subject is empty (only plain letters, numbers and punctuation count)")
    if not body:
        raise Bad("the text is empty (only plain letters, numbers and punctuation count)")
    return {"to": to, "sender_name": sender, "subject": subject, "body": body}


def _decorate(r):
    r["created"], r["expires"] = _when(r.get("created_at")), _when(r.get("expires_at"))
    r["read"], r["deleted"] = _when(r.get("read_at")), _when(r.get("deleted_at"))
    if "post" in r:
        r["returned"] = _when(r.get("returned_at"))
        r["post_state"] = post_state(r.get("post"), r.get("silver"), r.get("returned_at"))
    return r


def post_state(post, silver=0, returned_at=None):
    """One word or two for the list: what happened to a letter's attachments ('' when it carried none)."""
    p = post or {}
    rows = int(p.get("items") or 0) + int(p.get("silver_rows") or 0)
    if not rows:
        return "missing" if silver else ""
    lost = ", silver row missing" if silver and not int(p.get("silver_rows") or 0) else ""
    waiting, collected, closed = int(p.get("waiting") or 0), int(p.get("collected") or 0), int(p.get("closed") or 0)
    returned = bool(returned_at) or int(p.get("returned") or 0) > 0
    if waiting == rows:
        state = "returned, waiting" if returned else "waiting"
    elif collected == rows:
        state = "returned, collected" if returned else "collected"
    elif closed == rows:
        state = "closed"
    else:
        state = "part collected" + (", returned" if returned else "")
    return state + lost


def _item_name(ctx, item_id):
    try:
        return ctx.catalog.name("item", item_id) or "Item %s" % item_id
    except Exception:      # noqa: BLE001 - no catalogue (tests, a bare copy): show the number
        return "Item %s" % item_id


def attachment_state(e):
    """Plain words for one Prize Chest row of a letter: waiting / collected / returned / closed."""
    returned = str(e.get("source") or "").startswith("mail-return:")
    holder = e.get("holder") or "#%s" % e.get("character_id")
    if e.get("claimed_at"):
        if "[closed:" in str(e.get("note") or ""):
            return "closed: the item was no longer in the post (" + _when(e["claimed_at"]) + ")"
        when = _when(e["claimed_at"])
        return "returned and collected by the sender, " + when if returned else "collected by %s, %s" % (holder, when)
    where = ("returned: waiting in %s's Prize Chest" if returned else "waiting in %s's Prize Chest") % holder
    if e.get("kind") == "mail_item":
        where += " (item in the post)" if e.get("in_post") else " (item no longer in the post)"
    return where


def describe_attachments(ctx, rows, silver):
    """The letter page's 'In the post' list: each row named and given its state; a silver amount with no row is flagged."""
    out = []
    for e in rows or []:
        if e.get("kind") == "silver":
            what = "%s Silver" % format(int(e.get("quantity") or 0), ",")
        else:
            what = _item_name(ctx, e.get("item_id"))
            if int(e.get("quantity") or 1) > 1:
                what += " x%d" % int(e["quantity"])
        out.append(dict(e, what=what, state=attachment_state(e), collected=_when(e.get("claimed_at"))))
    if silver and not any(e.get("kind") == "silver" for e in rows or []):
        out.append({"kind": "silver", "what": "%s Silver" % format(int(silver), ","), "quantity": int(silver),
                    "state": "no Prize Chest row found (taken back by a GM, or the letter is older than the chest link)"})
    return out


def _switch(ctx):
    try:
        v = W._q(ctx, "(SELECT to_jsonb(value) FROM server_rates WHERE rate_key = %s)" % lit(SWITCH))
    except Exception:      # noqa: BLE001 - an older database or no rights: the page just does not show it
        return None
    return None if v is None else float(v) == 1


# =========================================================================== routes
@M.get("overview")
def overview(ctx):
    r = readiness(ctx)
    out = dict(r, limits={"subject": SUBJECT_MAX, "body": BODY_MAX, "sender": SENDER_MAX, "keep_years": KEEP_YEARS,
                          "mailbox": MAILBOX_SIZE, "page": PAGE_SIZE, "top_days": TOP_DAYS},
               note=NO_PUSH, switch=_switch(ctx), time_zone="Australia/Brisbane (AEST, UTC+10)")
    if r["ready"]:
        out["top"] = W._q(ctx, top_senders_sql()) or []
        out["counts"] = W._q(ctx, "(SELECT json_build_object('shown', count(*) FILTER (WHERE deleted_at IS NULL AND expires_at > now()), "
                                  "'all', count(*), 'week', count(*) FILTER (WHERE created_at > now() - interval '7 days')) "
                                  "FROM public.mail_letters)") or {}
    return out


@M.get("search")
def search(ctx):
    name = clean(ctx.q("name"), NAME_MAX)
    who = ctx.q("who") or "any"
    hidden = str(ctx.q("all") or "") in ("1", "true", "yes")
    page = W._int(ctx.q("page") or 1, 1, 100000, "page")
    r = _need_ready(ctx)
    res = W._q(ctx, search_sql(name, who, hidden, page, parcels=r.get("parcels"))) or {"total": 0, "rows": []}
    for row in res.get("rows") or []:
        _decorate(row)
    res.update(page=page, size=PAGE_SIZE, name=name, who=who, all=hidden, parcels=bool(r.get("parcels")))
    return res


@M.get(r"letter/(\d+)")
def letter(ctx, letter_id):
    r = _need_ready(ctx)
    i = W._int(letter_id, 1, 2 ** 63 - 1, "letter")
    parcels = bool(r.get("parcels"))
    row = W._q(ctx, letter_sql(i, parcels))
    if not row:
        raise NotFound("letter #%d does not exist" % i)
    row = _decorate(row)
    if parcels:
        row["attachments"] = describe_attachments(ctx, W._q(ctx, attachments_sql(i)) or [], row.get("silver"))
    row["parcels"] = parcels
    return row


@M.post(r"letter/(\d+)/delete")
def delete(ctx, letter_id):
    _need_ready(ctx, write=True)
    i = W._int(letter_id, 1, 2 ** 63 - 1, "letter")
    row = W._q(ctx, letter_sql(i))
    if not row:
        raise NotFound("letter #%d does not exist" % i)
    if row.get("deleted_at"):
        raise Bad("letter #%d is already deleted (by %s)" % (i, row.get("deleted_by")))
    out = W._write(ctx, [common.scope(TABLE, "id = %d" % i, pk=["id"])],
                   "mail: letter #%d from %s to %s deleted" % (i, row.get("sender_name"), row.get("recipient") or "#%s" % row.get("recipient_id")),
                   delete_sql(i), [TABLE + ".*"], applies="now", target="mail")
    out["letter_id"] = i
    return out


@M.post("send")
def send(ctx):
    _need_ready(ctx, write=True)
    s = check_send(ctx.body)
    who = W._q(ctx, recipient_sql(s["to"]))
    if not who:
        raise NotFound("there is no character called %s (or it was deleted)" % s["to"])
    cid = int(who["id"])
    out = W._write(ctx, [common.scope(TABLE, "recipient_character_id = %d AND kind = 'gm'" % cid, pk=["id"])],
                   "mail: GM letter '%s' to %s from %s" % (s["subject"], who["name"], s["sender_name"]),
                   [send_sql(cid, s["sender_name"], s["subject"], s["body"])], [TABLE + ".*"], applies="now", target="mail")
    inbox = int(who.get("inbox") or 0) + 1
    out.update(recipient={"id": cid, "name": who["name"]}, sent=s, inbox=inbox, note=NO_PUSH,
               full=inbox > MAILBOX_SIZE)
    return out
