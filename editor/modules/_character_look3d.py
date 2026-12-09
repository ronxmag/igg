"""modules/_character_look3d.py - B8 (the admin 2026-12-08): a real 3D preview of a character's hair and face, like the
game's character-creation screen. Used by modules/character.py route look3d; prebuild with editor/tools/build_looks.py.

What it shows: the client's own avatar parts, assembled the way tools/graphics/build_models.py assembles dressed NPCs
(gwx.assemble_avatar on Characters[_New]/base/<gender>.jcs): the starting outfit (body / boots / gloves 0000, what a
new character wears), the face <gender>_head_000N and the hair <gender>_hair_NNNN (top + bottom where the client
splits it), with the "normal_stand_01" idle animation. Old set = Characters/ (what this client draws, config.ini
Avatar != 2), new set = Characters_New/.

Where the .glb comes from, in order:
  1. the cache GW_GRAPHICS_OUT/models/looks/<set>/<gender>_hair<NNNN>_head<N>.glb (prebuilt, or built earlier);
  2. built now from the client (needs GW_CLIENT + GW_CLIENT_MODS + Pillow; ~1 s), then cached.
A server without the client (the VPS: only GW_GRAPHICS_OUT) serves only what was prebuilt and says so otherwise.
Every hair x face pair of both sets is ~1,900 files x ~260 KB (~500 MB), so the prebuild tool can build a subset.
"""
import os
import re
import threading

from .common import Bad, NotFound

SETS = {"old": "Characters", "new": "Characters_New"}
CLIPS = ["normal_stand_01"]
_lock = threading.Lock()


def _g():
    from . import graphics          # paths + format readers of the Graphics module (read-only use)
    return graphics


def rel_for(set_, gender, hair, face):
    if set_ not in SETS:
        raise Bad("set must be old or new")
    if gender not in ("male", "female"):
        raise Bad("gender must be male or female")
    hair, face = int(hair), int(face)
    if not 0 <= hair <= 9999 or not 0 <= face <= 9:
        raise Bad("hair 0..9999, face 0..9")
    return "looks/%s/%s_hair%04d_head%d.glb" % (set_, gender, hair, face)


def cache_path(rel):
    if not re.match(r"^looks/(old|new)/(male|female)_hair\d{4}_head\d\.glb$", rel):
        raise Bad("bad look name")
    return os.path.join(_g().OUT, "models", rel)


def can_build():
    g = _g()
    return g._have_client() and os.path.isfile(os.path.join(g.CLIENT_MODS, "gwx.py"))


def _find_ci(folder, name):
    low = name.lower()
    try:
        for fn in os.listdir(folder):
            if fn.lower() == low:
                return os.path.join(folder, fn)
    except OSError:
        pass
    return None


def _uv_region(uvs, tex_size, atlas):
    """tools/graphics/build_models.py avatar_uv_region: map a part's atlas UVs back into its own texture file."""
    if not uvs:
        return uvs
    w, h = tex_size[0] / atlas, tex_size[1] / atlas
    if w >= 1 and h >= 1:
        return uvs
    us = sorted(u for u, _ in uvs)
    vs = sorted(v for _, v in uvs)
    um, vm = us[len(us) // 2], vs[len(vs) // 2]
    u0 = min(int(um / w), int(round(1 / w)) - 1) * w
    v0 = min(int(vm / h), int(round(1 / h)) - 1) * h
    return [(min(max((u - u0) / w, 0.0), 1.0), min(max((v - v0) / h, 0.0), 1.0)) for u, v in uvs]


def build(set_, gender, hair, face, out):
    """Assemble the starting outfit + face + hair into out (.glb). Raises NotFound when the client lacks the part."""
    g = _g()
    gwx = g._libs()
    from PIL import Image
    folder = os.path.join(g.CLIENT, SETS[set_])
    base = os.path.join(folder, "base", "%s.jcs" % gender)
    if not os.path.isfile(base):
        raise NotFound("the client has no %s skeleton in %s" % (gender, SETS[set_]))
    hid, fid = "%04d" % int(hair), "%04d" % int(face)
    spec = [(p, 0, True) for p in gwx.GROUP_PARTS["body"]]
    if _find_ci(folder, "%s_hair_%s_top.jcs" % (gender, hid)):
        spec += [("hair_top", int(hair)), ("hair_bottom", int(hair))]
    elif _find_ci(folder, "%s_hair_%s.jcs" % (gender, hid)):
        spec.append(("hair", int(hair)))
    else:
        raise NotFound("the %s set has no %s hair %d (%s/%s_hair_%s.jcs)" % (set_, gender, int(hair), SETS[set_], gender, hid))
    if not _find_ci(folder, "%s_head_%s.jcs" % (gender, fid)):
        raise NotFound("the %s set has no %s face %d" % (set_, gender, int(face)))
    spec.append(("head", int(face)))
    usable = [p for p in spec if _find_ci(folder, gwx.AVATAR_PARTS[p[0]][0].format(s=gender, id="%04d" % p[1]))]
    sc, textures, _log, _names = gwx.assemble_avatar(base, gender, usable)
    base_body = _find_ci(folder, "%s_body_0000.gwo" % gender)
    atlas = 2 * Image.open(base_body).size[0]
    sizes, tex_of = {}, {}
    for m in gwx.mesh_slots(sc):
        p = textures.get(id(m))
        if not p:
            slot = gwx.slot_name(m)
            kind = "gloves" if "gloves" in slot else "boots" if "boots" in slot else "head" if slot == "head" else "body"
            p = _find_ci(folder, "%s_%s_0000.gwo" % (gender, kind)) or base_body
        tex_of[id(m)] = p
        if m.uvs:
            if p not in sizes:
                sizes[p] = Image.open(p).size
            m.uvs = _uv_region(m.uvs, sizes[p], atlas)
    have = {a.name for a in sc.anim_sets}
    conv = gwx.Converter(clips=[c for c in CLIPS if c in have] or None)
    conv.texture_for_mesh = lambda mesh: (tex_of.get(id(mesh)) or base_body, "avatar part", {})
    conv.add_scene(sc, base)
    blob = conv.g.glb()
    os.makedirs(os.path.dirname(out), exist_ok=True)
    tmp = out + ".tmp%d" % os.getpid()
    with open(tmp, "wb") as f:
        f.write(blob)
    os.replace(tmp, out)
    return len(blob)


def nearest(set_, gender, hair, face):
    """A prebuilt look close to the one asked for, when the exact one is missing and cannot be built here:
    -> (rel, path, note) or None. Same hair with face 0 first (the default prebuild has every hair at face 0), then
    the same face with the set's first hair."""
    from . import _character_identity as CI
    first = (CI.HAIR.get(set_, {}).get(gender) or [0])[0]
    for h, f, note in ((hair, 0, "face shown: 0 (only part of the looks is prebuilt on this server)"),
                       (first, face, "hair shown: %d (only part of the looks is prebuilt on this server)" % first)):
        if (h, f) == (int(hair), int(face)):
            continue
        rel = rel_for(set_, gender, h, f)
        p = cache_path(rel)
        if os.path.isfile(p):
            return rel, p, note
    return None


def get(set_, gender, hair, face, build_missing=True):
    """-> (rel, path, built_now). NotFound with a plain reason when it is neither cached nor buildable here."""
    rel = rel_for(set_, gender, hair, face)
    p = cache_path(rel)
    if os.path.isfile(p):
        return rel, p, False
    if not build_missing or not can_build():
        # prebuild: editor/tools/build_looks.py (the text is shown on the page, so it names no files)
        raise NotFound("this look's 3D model was not prebuilt for this server, and the game client is not here to "
                       "build it")
    with _lock:                       # one build at a time: each uses ~1 s of CPU and the readers are not re-entrant
        if not os.path.isfile(p):
            build(set_, gender, hair, face, p)
    return rel, p, True
