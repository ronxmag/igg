"""Editor roles (modules/_roles.py): every route has a tier, the gate refuses GM on controller routes, and the
classification lists do not rot. Pure unit test, no database: `python3 -m pytest editor/tests/test_roles_unit.py`."""
import os
import sys
import threading

HERE = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, HERE)
import modules as gm               # noqa: E402
from modules import common as C    # noqa: E402
from modules import _roles as R    # noqa: E402

assert not gm.load_all(), gm.LOAD_ERRORS


def _routes():
    for name, m in C.REGISTRY.items():
        for meth, rx, fn in m.routes:
            yield name, meth, rx.pattern.strip("^$"), fn


def test_every_route_has_a_tier():
    n = 0
    for name, meth, pat, _ in _routes():
        assert R.route_tier(name, meth, pat) in R.ROLES, (name, meth, pat)
        n += 1
    assert n > 300


def test_lists_match_real_routes():
    real = {(name, meth, pat) for name, meth, pat, _ in _routes()}
    stale = [x for x in R.GM_POST if (x[0], "POST", x[1]) not in real]
    stale += [x for x in R.CONTROLLER_GET if (x[0], "GET", x[1]) not in real]
    assert not stale, "classified routes that do not exist (renamed?): %s" % stale


def test_er1_controller_routes():
    must = [("rates", "POST", "save"), ("rates", "POST", "reload"), ("accounts", "POST", r"(\d+)/editor-admin"),
            ("accounts", "POST", r"(\d+)/editor-role"), ("accounts", "POST", r"(\d+)/password"),
            ("character", "POST", r"account/(\d+)/password"), ("character", "POST", r"account/(\d+)/delete"),
            ("character", "POST", r"account/(\d+)/full-delete"), ("character", "POST", r"gm/(\d+)"),
            ("gm_powers", "POST", "grant"), ("operations", "POST", "control"), ("world", "POST", "server/control"),
            ("mail", "GET", "search"), ("mail", "GET", r"letter/(\d+)"), ("staged", "POST", "apply"),
            ("gm_console", "POST", "run"), ("world", "POST", "gm/spawn/create"), ("world", "POST", "events/gift"),
            ("login_awards", "POST", "chest/send")]
    for name, meth, pat in must:
        assert R.route_tier(name, meth, pat) == "controller", (name, meth, pat)
    for name, meth, pat in [("accounts", "POST", r"(\d+)/ban"), ("inventory", "POST", r"set/(\d+)"),
                            ("mail", "POST", "send"), ("character", "GET", r"(\d+)")]:
        assert R.route_tier(name, meth, pat) == "gm", (name, meth, pat)


def test_legacy_and_core():
    assert R.legacy_tier("POST", "/api/rates/save", {}) == "controller"
    assert R.legacy_tier("POST", "/api/account", {"sub": "set-password"}) == "controller"
    assert R.legacy_tier("POST", "/api/account", {"sub": "ban"}) == "gm"
    assert R.legacy_tier("POST", "/api/character/5/item", {}) == "gm"
    assert R.legacy_tier("POST", "/api/something-new", {}) == "controller"
    assert R.core_tier("POST", "edit") == "gm" and R.core_tier("POST", "nope") == "controller"
    assert R.normalise(None) == "controller" and R.normalise("gm") == "gm" and R.normalise("x") == "controller"


def _hit(role, method, path, body=None):
    """dispatch with a fake route registered on a throwaway module; returns status."""
    C.ROLE.name = role
    try:
        return C.dispatch(None, method, path, {}, body if body is not None else {})[0]
    finally:
        C.ROLE.name = None


class _App:
    reborn = None


def test_gate_in_dispatch():
    m = C.REGISTRY.get("zz_roles_probe") or C.module("zz_roles_probe", "probe")
    if not m.routes:
        m.get("look")(lambda ctx: {"ok": 1})
        m.post("write")(lambda ctx: {"ok": 1})
        m.post("allowed")(lambda ctx: {"ok": 1})
    R.GM_POST.add(("zz_roles_probe", "allowed"))
    try:
        st = {}
        for role in ("gm", "controller", None):
            C.ROLE.name = role
            st[role] = [C.dispatch(_App(), meth, "zz_roles_probe/" + p, {}, {})[0]
                        for meth, p in (("GET", "look"), ("POST", "write"), ("POST", "allowed"))]
        C.ROLE.name = None
        assert st["gm"] == [200, 403, 200], st
        assert st["controller"] == [200, 200, 200], st
        assert st[None] == [200, 200, 200], st          # no session = local editor = controller
    finally:
        R.GM_POST.discard(("zz_roles_probe", "allowed"))
        C.REGISTRY.pop("zz_roles_probe", None)


def test_role_is_per_thread():
    C.ROLE.name = "gm"
    seen = []
    t = threading.Thread(target=lambda: seen.append(C.current_role()))
    t.start(); t.join()
    C.ROLE.name = None
    assert seen == ["controller"]


def test_auth_role_of():
    import editor_auth as A
    assert A.role_of({"editor_role": "gm"}) == "gm"
    assert A.role_of({"editor_role": None}) == "controller"
    assert A.role_of({}) == "controller"
