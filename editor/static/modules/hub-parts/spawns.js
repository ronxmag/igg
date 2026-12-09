/* static/modules/hub-parts/spawns.js - Map hub part "spawns" (editor overhaul B1). Backend modules/_hub_spawns.py.

   Replaces the hub's "monster" and "selection" drawers and adds "area" (a box with no monster in it) and "transporter":
     Move      an offset, or drag the selected monsters on the map (press "Drag on the map", then drag one of them)
     Change    level, max HP, on/off for every selected monster at once
     Fill      new monsters of one type spread over the box, previewed on the map before anything is saved
     Safe zones  the two radius server rates (camp NPCs, arrival points)
   Every save is ONE write with one Undo (Change log), checked against the map's version like World > GM monsters.
   Layers: "spawn-preview" (fill preview, move ghost, the fill box) and "transporters" (NPC teleporters, needs the game server).
*/
(function () {
  "use strict";
  const GW = window.GW, h = GW.h, HUB = window.GWHub;
  if (!HUB) return;
  const fmt = n => (n == null || n === "" ? "" : Number(n).toLocaleString());
  const kv = (k, v) => v === null || v === undefined || v === "" ? null : h("div", { class: "kv" }, h("span", { class: "k" }, k), h("span", { class: "v" }, v));
  const link = (text, href, help) => h("a", { class: "gw-btnx small", href, "data-help": help || null }, text);
  const RANK = { normal: "Normal", elite: "Elite", boss: "Boss" };
  const S = { box: null, preview: null, move: null, armed: false, fill: {} };   // box/preview: {mid, ...}
  const hubRef = () => GW.modules && GW.modules.hub;

  // ------------------------------------------------------------------ styles (this part has no CSS file of its own)
  if (!document.getElementById("gw-hub-spawns-css")) {
    const st = document.createElement("style"); st.id = "gw-hub-spawns-css";
    st.textContent = [
      ".gw-mod-hub .hs-sec { margin-top: 10px; border-top: 1px solid #23465a; padding-top: 6px; }",
      ".gw-mod-hub .hs-sec > h5 { margin: 0 0 4px; font-size: 12px; color: #ffd36b; text-transform: uppercase; letter-spacing: .04em; }",
      ".gw-mod-hub .hs-row { display: flex; gap: 6px; align-items: center; margin: 3px 0; flex-wrap: wrap; }",
      ".gw-mod-hub .hs-row label { color: #8aa3b0; font-size: 12px; display: flex; gap: 4px; align-items: center; }",
      ".gw-mod-hub .hs-row input[type=number] { width: 72px; }",
      ".gw-mod-hub .hs-row select { max-width: 190px; }",
      ".gw-mod-hub .hs-msg { font-size: 12px; margin: 4px 0; }",
      ".gw-mod-hub .hs-bad { color: #ff8f8f; }",
      ".gw-mod-hub .hs-ok { color: #9fe39f; }",
      ".gw-mod-hub .gw-btnx.on { outline: 2px solid #ffff00; }",
    ].join("\n");
    document.head.append(st);
  }

  // ------------------------------------------------------------------ helpers
  const num = (v) => (v === "" || v == null ? null : Number(v));
  const input = (attrs) => h("input", Object.assign({ type: "number" }, attrs));
  const sec = (title, help, ...kids) => h("div", { class: "hs-sec" }, h("h5", { "data-help": help || null }, title), ...kids);
  const msg = () => h("div", { class: "hs-msg gw-dim" });
  const say = (el, text, kind) => { el.className = "hs-msg " + (kind === "bad" ? "hs-bad" : kind === "ok" ? "hs-ok" : "gw-dim"); el.textContent = text; };
  const boundsOf = pts => { const xs = pts.map(p => Number(p.x)), zs = pts.map(p => Number(p.z)); return [Math.min(...xs), Math.min(...zs), Math.max(...xs), Math.max(...zs)]; };
  const layerData = (hub, name) => (hub.data && hub.data.layers && hub.data.layers[name]) || {};

  async function reloadKeepView(hub) {      // hub.reload() fits the whole map again: keep where the admin was looking
    const v = { cx: hub.view.cx, cz: hub.view.cz, scale: hub.view.scale }, mid = hub.mid;
    await hub.reload();
    if (hub.mid === mid) { Object.assign(hub.view, v); hub.paint(); }
  }
  async function afterWrite(hub, r, label, ids) {
    GW.writeDone(r, label);
    S.preview = null; S.move = null; S.armed = false;
    await reloadKeepView(hub);
    if (ids && ids.size) {
      hub.st.sel = new Set(hub.data._pts.filter(p => ids.has(Number(p.object_id))));
      hub.st.cur = hub.st.sel.size === 1 ? { kind: "monster", item: [...hub.st.sel][0] } : hub.st.sel.size ? { kind: "selection" } : null;
      hub.showDrawer(); hub.paint();
    }
  }
  async function failed(hub, e, out) {
    if (out) say(out, e.message || String(e), "bad");
    const kind = await GW.writeError(e);
    if (e && e.status === 409) await reloadKeepView(hub);
    return kind;
  }

  // ------------------------------------------------------------------ Move + Change (one or many monsters)
  function moveEditPanel(sel, hub) {
    const ids = sel.map(p => Number(p.object_id));
    const dx = input({ step: "0.5", value: "0", "aria-label": "Move east-west by" }), dz = input({ step: "0.5", value: "0", "aria-label": "Move north-south by" });
    const walls = h("input", { type: "checkbox" });
    const out = msg();
    S.move = S.move && S.move.key === ids.join(",") ? S.move : { key: ids.join(","), dx: 0, dz: 0, ids: new Set(ids) };
    dx.value = S.move.dx; dz.value = S.move.dz;
    const sync = () => { S.move.dx = Number(dx.value) || 0; S.move.dz = Number(dz.value) || 0; hub.paint(); };
    dx.addEventListener("input", sync); dz.addEventListener("input", sync);
    S.move.onDrag = (x, z) => { dx.value = x.toFixed(1); dz.value = z.toFixed(1); sync(); };
    const arm = h("button", { class: "gw-btnx small" + (S.armed ? " on" : ""), type: "button",
      "data-help": "Then press on one of the selected monsters and drag: all of them follow. Let go, check the ghost markers, and press Move." },
      "Drag on the map");
    arm.onclick = () => { S.armed = !S.armed; arm.classList.toggle("on", S.armed); say(out, S.armed ? "Drag one of the selected monsters (yellow rings) on the map." : ""); };
    const doMove = h("button", { class: "gw-btnx small", type: "button" }, "Move " + sel.length);
    doMove.onclick = async () => {
      const ddx = Number(dx.value) || 0, ddz = Number(dz.value) || 0;
      if (!ddx && !ddz) return say(out, "Give an offset first (or drag them on the map).", "bad");
      if (sel.length > 20 && !(await GW.confirm({ title: "Move " + sel.length + " monsters?", message: "Move " + sel.length + " monsters by " + ddx + " east, " + ddz + " north. One Undo puts them all back.", ok: "Move" }))) return;
      try {
        const r = await hub.api("spawns/batch", { map_id: hub.mid, version: hub.data.version, object_ids: ids, move: { dx: ddx, dz: ddz }, allow_walls: walls.checked });
        await afterWrite(hub, r, "Moved " + r.changed + " monsters", new Set(ids));
      } catch (e) { await failed(hub, e, out); }
    };
    const lv = input({ min: 1, max: 10000, placeholder: "keep", "aria-label": "Level" });
    const hp = input({ min: 1, placeholder: "keep", "aria-label": "Max HP" });
    const en = h("select", { "aria-label": "On or off" }, h("option", { value: "" }, "keep"), h("option", { value: "on" }, "on"), h("option", { value: "off" }, "off"));
    const lvs = sel.map(p => p.level).filter(x => x != null), hps = sel.map(p => p.maximum_health).filter(x => x != null);
    const doSet = h("button", { class: "gw-btnx small", type: "button" }, "Apply to " + sel.length);
    doSet.onclick = async () => {
      const set = { level: num(lv.value), maximum_health: num(hp.value), enabled: en.value === "" ? null : en.value === "on" };
      if (set.level == null && set.maximum_health == null && set.enabled == null) return say(out, "Set a level, a max HP or on/off first.", "bad");
      try {
        const r = await hub.api("spawns/batch", { map_id: hub.mid, version: hub.data.version, object_ids: ids, set });
        await afterWrite(hub, r, "Changed " + r.changed + " monsters", new Set(ids));
      } catch (e) { await failed(hub, e, out); }
    };
    return h("div", null,
      sec("Move", "Moves the spawn points. Game monsters get an edit (the original stays in the game data); added monsters move themselves. Takes effect after a server restart.",
        h("div", { class: "hs-row" }, h("label", null, "East", dx), h("label", null, "North", dz), doMove),
        h("div", { class: "hs-row" }, arm, h("label", { "data-help": "Normally a move onto unwalkable ground (walls, water, cliffs) is refused." }, walls, "allow walls"))),
      sec("Change", "Sets the same value on every selected monster; empty = keep each one's own value. HP at spawn follows max HP. Takes effect after a server restart.",
        h("div", { class: "hs-row" }, h("label", null, "Level", lv), h("label", null, "Max HP", hp), h("label", null, "State", en), doSet),
        lvs.length ? h("div", { class: "gw-dim hs-msg" }, "Now: level " + Math.min(...lvs) + (Math.max(...lvs) !== Math.min(...lvs) ? "–" + Math.max(...lvs) : "") +
          ", max HP " + fmt(Math.min(...hps)) + (Math.max(...hps) !== Math.min(...hps) ? "–" + fmt(Math.max(...hps)) : "")) : null),
      out);
  }

  // ------------------------------------------------------------------ Fill
  function fillPanel(box, hub) {
    const L = layerData(hub, "spawns"), d = hub.data;
    const fillable = (L.fillable || []).map(k => ({ key: k, name: (d._types[k] || {}).name || k, n: (d._types[k] || {}).n || 0 })).sort((a, b) => b.n - a.n);
    if (!fillable.length) return sec("Fill", null, h("p", { class: "gw-dim" }, "No monster lives on this map in the game data, so there is no look to copy for new ones."));
    const F = S.fill;
    const type = h("select", { "aria-label": "Monster type" }, fillable.map(t => h("option", { value: t.key, selected: t.key === F.key || null }, t.name + " (" + t.n + " here)")));
    const mode = h("select", { "aria-label": "How many" }, h("option", { value: "count", selected: F.mode !== "spacing" || null }, "how many"), h("option", { value: "spacing", selected: F.mode === "spacing" || null }, "one every N units"));
    const amount = input({ min: 1, max: 500, value: F.amount || 10, "aria-label": "Number" });
    const gap = input({ min: 0, max: 100, step: "0.5", value: F.gap ?? 3, "aria-label": "Least distance" });
    const walls = h("input", { type: "checkbox", checked: F.walls !== false || null }), clear = h("input", { type: "checkbox", checked: F.clear !== false || null });
    const lv = input({ min: 1, max: 10000, placeholder: "own", value: F.level || "" }), hp = input({ min: 1, placeholder: "own", value: F.hp || "" });
    const out = msg();
    const add = h("button", { class: "gw-btnx small", type: "button", disabled: true }, "Add");
    const body = () => {
      Object.assign(F, { key: type.value, mode: mode.value, amount: amount.value, gap: gap.value, walls: walls.checked, clear: clear.checked, level: lv.value, hp: hp.value });
      return { map_id: hub.mid, template_key: type.value, box, mode: mode.value, count: mode.value === "count" ? num(amount.value) : null,
        spacing: mode.value === "spacing" ? num(amount.value) : null, gap: num(gap.value), avoid_walls: walls.checked, keep_clear: clear.checked,
        shuffle: F.shuffle || 0, level: num(lv.value), maximum_health: num(hp.value) };
    };
    const preview = async () => {
      add.disabled = true; say(out, "working out the spots ...");
      try {
        const r = await hub.api("spawns/fill/preview", body());
        S.preview = { mid: hub.mid, d: hub.data, box, points: r.points, body: body(), placed: r.placed, version: r.version };
        const skipped = [r.walls ? r.walls + " spots on unwalkable ground" : "", r.crowded ? r.crowded + " too close to another monster" : ""].filter(Boolean).join(", ");
        if (r.refused) { say(out, r.refused, "bad"); }
        else if (!r.placed) say(out, "No free walkable spot in the box" + (skipped ? " (" + skipped + ")" : "") + ".", "bad");
        else {
          say(out, r.placed + " new " + r.name + (r.wanted && r.placed < r.wanted ? " (of " + r.wanted + " asked; the box is full)" : "") + (skipped ? ". Skipped " + skipped : "") + ". " +
            (r.note ? r.note + " " : "") + "Room left: " + fmt(r.room.gm_left) + " of " + fmt(r.room.gm_max) + " added monsters, " + r.room.free_ids + " spare numbers on this map.", "ok");
          add.disabled = false; add.textContent = "Add " + r.placed;
        }
        hub.paint();
      } catch (e) { S.preview = null; hub.paint(); say(out, e.message, "bad"); }
    };
    for (const el of [type, mode, amount, gap, walls, clear]) el.addEventListener("change", preview);
    add.onclick = async () => {
      const p = S.preview; if (!p) return;
      if (!(await GW.confirm({ title: "Add " + p.placed + " monsters?", message: "Adds " + p.placed + " " + ((d._types[p.body.template_key] || {}).name || p.body.template_key) +
        " where the preview shows them. They appear after the next server restart. One Undo removes them all.", ok: "Add " + p.placed }))) return;
      try {
        const r = await hub.api("spawns/fill/apply", Object.assign({}, p.body, { version: p.version, expect: p.placed }));
        await afterWrite(hub, r, "Added " + r.added + " monsters", new Set(r.object_ids));
      } catch (e) { await failed(hub, e, out); }
    };
    const shuffle = h("button", { class: "gw-btnx small", type: "button", "data-help": "Another random spread with the same settings." }, "Shuffle");
    shuffle.onclick = () => { F.shuffle = (F.shuffle || 0) + 1; preview(); };
    const prev = h("button", { class: "gw-btnx small", type: "button" }, "Preview");
    prev.onclick = preview;
    if (S.preview && S.preview.mid === hub.mid && S.preview.box === box) setTimeout(preview, 0);
    return sec("Fill this area", "Adds new monsters of one type, spread over the box (dashed). The preview shows where; nothing is saved until you press Add. New monsters copy the look of one already on this map, and appear after a server restart.",
      h("div", { class: "hs-row" }, type),
      h("div", { class: "hs-row" }, mode, amount, h("label", { "data-help": "The least distance between two new monsters, and to the monsters already there." }, "apart", gap)),
      h("div", { class: "hs-row" }, h("label", null, walls, "skip unwalkable spots"), h("label", null, clear, "keep clear of monsters already there")),
      h("div", { class: "hs-row" }, h("label", { "data-help": "Empty = the level and HP of that monster in the game data." }, "Level", lv), h("label", null, "Max HP", hp)),
      h("div", { class: "hs-row" }, prev, shuffle, add), out);
  }

  // ------------------------------------------------------------------ Safe zones (two server rates)
  function safePanel(hub) {
    const s = layerData(hub, "spawns").safe || {};
    const out = msg();
    const row = (key, label, help) => {
      const r = s[key]; if (!r) return null;
      const inp = input({ min: r.min, max: r.max, step: "0.5", value: r.value, "aria-label": label });
      const save = h("button", { class: "gw-btnx small", type: "button" }, "Save");
      save.onclick = async () => {
        const v = Number(inp.value);
        if (!(v >= r.min && v <= r.max)) return say(out, label + " must be " + r.min + " to " + r.max + ".", "bad");
        try {
          const res = await GW.api("/api/m/rates/save", { values: { [key]: v }, expected: { [key]: r.value }, note: "Map hub" });
          GW.writeDone(res, label + " " + r.value + " → " + v);
          await reloadKeepView(hub);
        } catch (e) { await failed(hub, e, out); }
      };
      return h("div", { class: "hs-row", "data-help": help }, h("label", null, label, inp), save);
    };
    const rows = [row("pvp.npc_safe_radius", "Camp NPC radius", "Only a circle round the camp NPCs a GM placed. One radius for every such NPC. Applies within seconds, no restart."),
      row("pvp.arrival_safe_radius", "Arrival radius", "Covers the arrival points on Ni Mini Valley, Troy and the Cursed Zone. One radius for every arrival point. Applies within seconds, no restart.")].filter(Boolean);
    if (!rows.length) return null;
    return sec("Safe zones", "The rectangles on the map are the game's own safe areas, fixed in the client and server: shown, not editable. These two radii are server settings.",
      ...rows, h("div", { class: "gw-dim hs-msg" }, "Camp NPC radius: only a circle round the GM-placed camp NPCs. Arrival radius: arrival points on Ni Mini Valley, Troy and the Cursed Zone. Each is one radius for all of them."), out);
  }

  // ------------------------------------------------------------------ drawers
  HUB.drawer({ kind: "monster", title: p => p.name,
    render(p, hub) {
      const t = hub.data._types[p.template_key] || {};
      return h("div", null,
        kv("Type", t.name || p.template_key), kv("Rank", RANK[p.rank] || p.rank), kv("Level", p.level), kv("Max HP", fmt(p.maximum_health)),
        kv("Where", "X " + Number(p.x).toFixed(1) + "  Z " + Number(p.z).toFixed(1)),
        kv("Kind", p.gm ? "GM-added spawn" : p.edited ? "Game spawn (edited)" : "Game spawn"), p.off ? kv("State", "switched off") : null,
        kv("On this map", (t.n || 0) + " of this type"),
        moveEditPanel([p], hub),
        h("div", { class: "acts" },
          link("GM monsters page", "#/world/gm?map=" + hub.mid, "Every edit of this spawn, its note, combat stats, and removing an added monster."),
          link("Monster list", "#/monsters", "Every monster's stats, levels and the maps it lives on (find " + (t.name || p.template_key) + " there)."),
          link("Loot", "#/world/loot", "What each monster drops (find " + (t.name || p.template_key) + " there)."),
          link("Respawn time", "#/respawn_tiers", "How fast it comes back.")));
    } });

  HUB.drawer({ kind: "selection", title: s => s.length + " selected",
    render(sel, hub) {
      const d = hub.data, by = new Map(); for (const p of sel) by.set(p.template_key, (by.get(p.template_key) || 0) + 1);
      const list = h("div", { class: "selist" }, [...by].sort((a, b) => b[1] - a[1]).map(([k, n]) => h("div", { class: "kv" },
        h("span", { class: "k" }, h("span", { class: "sw", style: "background:" + (d._colour[k] || "#999") }), (d._types[k] || {}).name || k), h("span", { class: "v" }, n))));
      const b = boundsOf(sel);
      // the fill box: the box just dragged when it holds the selection, else the selection's own bounds (+5 around)
      const lb = S.box && S.box.mid === hub.mid && S.box.box;
      const box = lb && lb[0] <= b[0] && lb[1] <= b[1] && lb[2] >= b[2] && lb[3] >= b[3] ? lb : [b[0] - 5, b[1] - 5, b[2] + 5, b[3] + 5].map(v => Math.max(-255, Math.min(255, Math.round(v * 10) / 10)));
      if (!lb || lb !== box) S.box = { mid: hub.mid, box };
      return h("div", null, list,
        kv("Area", "X " + Math.round(b[0]) + " … " + Math.round(b[2]) + ", Z " + Math.round(b[1]) + " … " + Math.round(b[3])),
        kv("Kinds", sel.filter(p => p.gm).length + " added, " + sel.filter(p => !p.gm).length + " game"),
        moveEditPanel(sel, hub), fillPanel(S.box.box, hub), safePanel(hub),
        h("div", { class: "acts" }, link("GM monsters page", "#/world/gm?map=" + hub.mid)));
    } });

  HUB.drawer({ kind: "area", title: () => "Empty area",
    render(box, hub) {
      return h("div", null, kv("Area", "X " + Math.round(box[0]) + " … " + Math.round(box[2]) + ", Z " + Math.round(box[1]) + " … " + Math.round(box[3])),
        h("p", { class: "gw-dim" }, "No monster in this box. Fill it with new ones below, or drag a box around monsters to move or change them."),
        fillPanel(box, hub), safePanel(hub));
    } });

  HUB.drawer({ kind: "transporter", title: n => n.name + " (teleporter)",
    render(n, hub) {
      return h("div", null, kv("Where", "X " + Number(n.x).toFixed(1) + "  Z " + Number(n.z).toFixed(1)),
        h("div", { class: "selist" }, (n.teleports || []).map(t => h("div", { class: "kv" }, h("span", { class: "k" }, "Button " + t.sub),
          h("span", { class: "v" }, h("button", { class: "gw-linkbtn", type: "button", onclick: () => hub.goMap(t.target_map) }, "→ " + (t.target_name || t.target_map)),
            t.level ? " (level " + t.level + "+)" : "")))),
        h("div", { class: "acts" }, link("Edit the buttons", "#/npcs?npc=" + encodeURIComponent(n.key) + "&map=" + hub.mid, "Where each button goes, the level it needs and its price.")));
    } });

  // the NPC drawer keeps whatever another part (or hub.js) shows and adds the safe-zone radius below it
  const baseNpc = HUB._reg.drawers.npc;
  if (baseNpc && !baseNpc._spawnsWrapped) {
    HUB.drawer(Object.assign({}, baseNpc, { _spawnsWrapped: true,
      render(n, hub) {
        const el = baseNpc.render(n, hub), s = safePanel(hub);
        if (s) el.append(h("p", { class: "gw-dim hs-msg" }, "This NPC has no safe circle of its own: only the camp NPCs a GM placed have one."), s);
        return el;
      } }));
  }

  // ------------------------------------------------------------------ layers
  HUB.layer({ id: "transporters", title: "Teleporters", order: 45, on: true,
    help: "NPCs that send players to other maps. Needs the running game server; without it this layer is empty.",
    draw(c, v, d, st) {
      bind();
      const L = (d.layers || {}).transporters; if (!L || !L.npcs) return;
      c.font = "bold 10px Consolas, monospace";
      for (const n of L.npcs) {
        const [x, y] = v.toS(n.x, n.z);
        c.strokeStyle = "#3ee0ff"; c.lineWidth = 2; c.beginPath(); c.moveTo(x, y - 8); c.lineTo(x + 7, y); c.lineTo(x, y + 8); c.lineTo(x - 7, y); c.closePath(); c.stroke();
        if (v.scale > 1.5) { const t = "⇢ " + (n.teleports || []).length; c.strokeStyle = "#04121a"; c.lineWidth = 3; c.strokeText(t, x + 9, y + 12); c.fillStyle = "#bff6ff"; c.fillText(t, x + 9, y + 12); }
        if (st.cur && st.cur.item === n) { c.strokeStyle = "#ffff00"; c.lineWidth = 2; c.beginPath(); c.arc(x, y, 11, 0, 7); c.stroke(); }
      }
    },
    hit(v, d, sx, sy) { const L = (d.layers || {}).transporters; let best = null, bd = 100; for (const n of (L && L.npcs) || []) { const [x, y] = v.toS(n.x, n.z), dd = (x - sx) ** 2 + (y - sy) ** 2; if (dd < bd) { bd = dd; best = n; } } return best ? { kind: "transporter", item: best, d2: bd - 40 } : null; } });

  HUB.layer({ id: "spawn-preview", title: "Fill preview", order: 70, on: true, help: "The box being filled (dashed), new monsters before they are saved (hollow cyan), and selected monsters being dragged (ghosts).",
    draw(c, v, d, st) {
      bind();
      const hub = hubRef(); if (!hub) return;
      const cur = st.cur && st.cur.kind;
      if (S.box && S.box.mid === v.mid && (cur === "selection" || cur === "area")) {
        const b = cur === "area" ? st.cur.item : S.box.box, [x1, y1] = v.toS(b[0], b[3]), [x2, y2] = v.toS(b[2], b[1]);
        c.strokeStyle = "#3ee0ff"; c.setLineDash([6, 4]); c.lineWidth = 2; c.fillStyle = "rgba(62,224,255,0.06)"; c.fillRect(x1, y1, x2 - x1, y2 - y1); c.strokeRect(x1, y1, x2 - x1, y2 - y1); c.setLineDash([]);
      }
      const p = S.preview;
      if (p && p.d === d) {
        c.strokeStyle = "#3ee0ff"; c.fillStyle = "rgba(62,224,255,0.25)"; c.lineWidth = 1.5;
        for (const [x, z] of p.points) { const [sx, sy] = v.toS(x, z); c.beginPath(); c.arc(sx, sy, 5, 0, 7); c.fill(); c.stroke(); }
      }
      const m = S.move;
      if (m && (m.dx || m.dz) && st.sel.size) {
        c.strokeStyle = "rgba(255,255,0,0.9)"; c.fillStyle = "rgba(255,255,0,0.35)"; c.lineWidth = 1.5;
        for (const q of st.sel) {
          if (!m.ids.has(Number(q.object_id))) continue;
          const [ax, ay] = v.toS(q.x, q.z), [bx, by] = v.toS(Number(q.x) + m.dx, Number(q.z) + m.dz);
          c.setLineDash([3, 3]); c.beginPath(); c.moveTo(ax, ay); c.lineTo(bx, by); c.stroke(); c.setLineDash([]); c.beginPath(); c.arc(bx, by, 6, 0, 7); c.fill(); c.stroke();
        }
        c.setLineDash([]);
      }
    } });

  // ------------------------------------------------------------------ map input: drag-to-move and "empty box" (no hub.js change:
  // listeners on the canvas's parent; the capture phase runs before the hub's own canvas handlers)
  function bind() {
    const hub = hubRef(); if (!hub || !hub.stage || hub.stage._spawnsBound) return;
    const stage = hub.stage; stage._spawnsBound = true;
    const pos = ev => { const r = hub.canvas.getBoundingClientRect(); return [ev.clientX - r.left, ev.clientY - r.top]; };
    let drag = null, down = null;
    stage.addEventListener("pointerdown", ev => {
      down = null;
      if (ev.button !== 0 || ev.target !== hub.canvas) return;
      const [sx, sy] = pos(ev);
      if (S.armed && S.move && hub.st.sel.size) {
        let hit = null;
        for (const p of hub.st.sel) { const [x, y] = hub.toS(p.x, p.z); if ((x - sx) ** 2 + (y - sy) ** 2 < 100) { hit = p; break; } }
        if (hit) {
          ev.stopPropagation(); ev.preventDefault();
          const [wx, wz] = hub.toW(sx, sy); drag = { wx, wz, dx0: S.move.dx || 0, dz0: S.move.dz || 0 };
          return;
        }
      }
      down = { sx, sy, cx: hub.view.cx, cz: hub.view.cz };
    }, true);
    window.addEventListener("pointermove", ev => {
      if (!drag || !S.move) return;
      const [sx, sy] = pos(ev), [wx, wz] = hub.toW(sx, sy);
      S.move.dx = Math.round((drag.dx0 + wx - drag.wx) * 10) / 10; S.move.dz = Math.round((drag.dz0 + wz - drag.wz) * 10) / 10;
      if (S.move.onDrag) S.move.onDrag(S.move.dx, S.move.dz); else hub.paint();
    });
    window.addEventListener("pointerup", () => { drag = null; });
    document.addEventListener("keydown", ev => { if (ev.key === "Escape") { S.preview = null; S.move = null; S.armed = false; } });
    stage.addEventListener("pointerup", ev => {          // bubble phase: after the hub has made its selection
      const dn = down; down = null; if (!dn || drag) return;
      const [sx, sy] = pos(ev);
      if (Math.abs(sx - dn.sx) + Math.abs(sy - dn.sy) <= 4 || dn.cx !== hub.view.cx || dn.cz !== hub.view.cz) return;   // a click or a pan
      const [ax, az] = hub.toW(Math.min(sx, dn.sx), Math.max(sy, dn.sy)), [bx, bz] = hub.toW(Math.max(sx, dn.sx), Math.min(sy, dn.sy));
      const box = [ax, az, bx, bz].map(v => Math.max(-255, Math.min(255, Math.round(v * 10) / 10)));
      S.box = { mid: hub.mid, box }; S.preview = null;
      if (!hub.st.sel.size) { hub.st.cur = { kind: "area", item: box }; hub.showDrawer(); }
      else if (hub.st.cur && hub.st.cur.kind === "selection") hub.showDrawer();
      hub.paint();
    });
  }
})();
