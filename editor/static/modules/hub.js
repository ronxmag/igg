/* static/modules/hub.js - the Map hub (editor overhaul B): one page, no scrolling. Backend modules/hub.py.

   Layout: top bar (map, search, layer chips) | left filter rail | map canvas | right drawer, and a table under the map.
   Map: wheel = zoom at the pointer, drag with the right button (or Space + drag) = pan, drag with the left button = select a
   box, click = open what is under the pointer in the drawer, double-click a portal = go to its map. Esc clears.

   Registry (for files in static/modules/hub-parts/*.js, loaded at mount from GET /api/m/hub/parts; a part's styles go in
   hub-parts/<part>.css, every rule starting .gw-mod-hub):
     GWHub.layer({id, title, help, on, order, draw(c, v, d), hit(v, d, sx, sy) -> {kind, item, d2} | null})
         v = view {toS(x, z) -> [sx, sy], scale, W, H, mid}; d = the map payload (+ d.layers[<backend layer>]).
     GWHub.drawer({kind, title(item), render(item, hub) -> Node})  the right panel for one kind of thing
     GWHub.rows({id, title, columns: [{key, title, num?}], rows(d) -> [{...row, _kind, _item}]})  a table source
     hub: {mid, data, select(kind, item), goMap(mid), reload(), api(sub, body), el(...) (GW.h)}
*/
(function () {
  "use strict";
  const GW = window.GW, h = GW.h;
  const REG = { layers: [], drawers: {}, rows: [] };
  window.GWHub = window.GWHub || {
    layer(o) { REG.layers = REG.layers.filter(x => x.id !== o.id).concat([o]).sort((a, b) => (a.order || 50) - (b.order || 50)); GW.emit && GW.emit("hub-registry"); },
    drawer(o) { REG.drawers[o.kind] = o; },
    rows(o) { REG.rows = REG.rows.filter(x => x.id !== o.id).concat([o]); },
    _reg: REG,
  };
  const HUB = window.GWHub;
  const KEEP = { mid: null, on: {}, typesOff: {}, ranksOff: {}, tab: "monsters", condense: true, sort: null };
  const RANK = { normal: "Normal", elite: "Elite", boss: "Boss" };
  const PALETTE = ["#f6b596", "#7fd6ff", "#c3f07c", "#ffd36b", "#e79bff", "#7fffd4", "#ff8f8f", "#a8b8ff", "#ffb3e6", "#b0e57c",
    "#ffc58f", "#8fe3c0", "#d9c2ff", "#f2e394", "#9ad0f5", "#f5a3a3"];
  const esc = s => String(s == null ? "" : s);
  const fmt = n => (n == null || n === "" ? "" : Number(n).toLocaleString());

  // ------------------------------------------------------------------ built-in layers
  HUB.layer({ id: "places", title: "Place names", order: 10, on: true, help: "Town and area names from the game's map.",
    draw(c, v, d) {
      c.font = "bold 11px Consolas, monospace"; c.lineJoin = "round"; const drawn = [];
      for (const r of d.map.regions || []) {
        const [x, y] = v.toS(r.x, r.z); c.fillStyle = "#6bccfe"; c.fillRect(x - 1, y - 1, 3, 3);
        const w = c.measureText(r.name).width, box = [x + 3, y - 14, x + 3 + w, y - 1];
        if (drawn.some(b => !(box[2] < b[0] || box[0] > b[2] || box[3] < b[1] || box[1] > b[3]))) continue;
        drawn.push(box); c.strokeStyle = "#04121a"; c.lineWidth = 3; c.strokeText(r.name, x + 3, y - 3); c.fillStyle = "#cfeeff"; c.fillText(r.name, x + 3, y - 3);
      }
    } });
  HUB.layer({ id: "safe", title: "Safe zones", order: 15, on: true,
    help: "Where players cannot attack each other. Rectangles: the game's own safe areas (fixed in the client and server, shown only). Circles: the camp safe zone round each added camp NPC; its size is a server rate.",
    draw(c, v, d) {
      const s = d.safe || {};
      for (const r of s.rects || []) {
        const [x1, y1] = v.toS(r.x1, r.z1), [x2, y2] = v.toS(r.x2, r.z2), both = r.attribute == null || r.attribute === 2;
        c.fillStyle = both ? "rgba(90,200,120,0.14)" : "rgba(90,160,230,0.14)"; c.strokeStyle = both ? "rgba(90,200,120,0.7)" : "rgba(90,160,230,0.7)";
        c.lineWidth = 1.5; c.fillRect(x1, y1, x2 - x1, y2 - y1); c.strokeRect(x1, y1, x2 - x1, y2 - y1);
      }
      const rad = (s.npc_radius || 0) * v.scale; if (rad < 2) return;
      c.fillStyle = "rgba(90,200,120,0.10)"; c.strokeStyle = "rgba(90,200,120,0.55)"; c.lineWidth = 1; c.setLineDash([4, 3]);
      for (const n of s.camp_npcs || []) { const [x, y] = v.toS(n.x, n.z); c.beginPath(); c.arc(x, y, rad, 0, 7); c.fill(); c.stroke(); }
      c.setLineDash([]);
    } });
  HUB.layer({ id: "monsters", title: "Monsters", order: 30, on: true, help: "Every monster spawn. Colour = monster type, shape = rank (circle normal, square elite, star boss). Green ring = GM-added, orange ring = edited, grey cross = switched off.",
    draw(c, v, d, st) {
      const big = v.scale > 3 ? 1.6 : 1;
      for (const p of d._pts) {
        if (!st.visible(p)) continue;
        const [x, y] = v.toS(p.x, p.z), col = p.off ? "#666" : d._colour[p.template_key] || "#f6b596", r = (p.rank === "boss" ? 5 : 3) * big;
        c.fillStyle = col; c.beginPath();
        if (p.rank === "elite") c.rect(x - r, y - r, 2 * r, 2 * r);
        else if (p.rank === "boss") { for (let i = 0; i < 10; i++) { const a = -Math.PI / 2 + i * Math.PI / 5, rr = i % 2 ? r * 0.45 : r * 1.3; c.lineTo(x + rr * Math.cos(a), y + rr * Math.sin(a)); } c.closePath(); }
        else c.arc(x, y, r * 0.85, 0, 7);
        c.fill();
        if (p.gm || p.edited) { c.strokeStyle = p.gm ? "#00ff00" : "#ff9900"; c.lineWidth = 1.5; c.beginPath(); c.arc(x, y, r + 2.5, 0, 7); c.stroke(); }
        if (p.off) { c.strokeStyle = "#ff3b30"; c.lineWidth = 1; c.beginPath(); c.moveTo(x - 3, y - 3); c.lineTo(x + 3, y + 3); c.moveTo(x + 3, y - 3); c.lineTo(x - 3, y + 3); c.stroke(); }
        if (st.sel.has(p)) { c.strokeStyle = "#ffff00"; c.lineWidth = 2; c.beginPath(); c.arc(x, y, r + 4, 0, 7); c.stroke(); }
      }
    },
    hit(v, d, sx, sy, st) { let best = null, bd = 64; for (const p of d._pts) { if (!st.visible(p)) continue; const [x, y] = v.toS(p.x, p.z), dd = (x - sx) ** 2 + (y - sy) ** 2; if (dd < bd) { bd = dd; best = p; } } return best ? { kind: "monster", item: best, d2: bd } : null; } });
  HUB.layer({ id: "npcs", title: "NPCs", order: 40, on: true, help: "Every NPC. Click one to see what it does and open its shop, teleports or dialogue.",
    draw(c, v, d, st) {
      c.font = "10px Consolas, monospace";
      for (const n of d.npcs) {
        const [x, y] = v.toS(n.x, n.z); c.fillStyle = "#ffe14d"; c.fillRect(x - 3, y - 3, 6, 6); c.strokeStyle = "#3a3000"; c.strokeRect(x - 3, y - 3, 6, 6);
        if (v.scale > 2.2) { c.strokeStyle = "#04121a"; c.lineWidth = 3; c.strokeText(n.name, x + 5, y + 3); c.fillStyle = "#fff3a8"; c.fillText(n.name, x + 5, y + 3); }
        if (st.cur && st.cur.item === n) { c.strokeStyle = "#ffff00"; c.lineWidth = 2; c.strokeRect(x - 6, y - 6, 12, 12); }
      }
    },
    hit(v, d, sx, sy) { let best = null, bd = 49; for (const n of d.npcs) { const [x, y] = v.toS(n.x, n.z), dd = (x - sx) ** 2 + (y - sy) ** 2; if (dd < bd) { bd = dd; best = n; } } return best ? { kind: "npc", item: best, d2: bd - 30 } : null; } });
  HUB.layer({ id: "portals", title: "Portals", order: 50, on: true, help: "Walk-in portals to other maps (any level can use them). Double-click one to open the map it leads to.",
    draw(c, v, d, st) {
      c.font = "bold 10px Consolas, monospace";
      for (const p of d.portals || []) {
        const [x, y] = v.toS(p.x, p.z);
        c.strokeStyle = "#b388ff"; c.lineWidth = 2.5; c.beginPath(); c.arc(x, y, 7, 0, 7); c.stroke();
        c.fillStyle = "rgba(179,136,255,0.35)"; c.fill();
        c.strokeStyle = "#04121a"; c.lineWidth = 3; c.strokeText("→ " + p.target_name, x + 9, y - 6); c.fillStyle = "#e3d4ff"; c.fillText("→ " + p.target_name, x + 9, y - 6);
        if (st.cur && st.cur.item === p) { c.strokeStyle = "#ffff00"; c.lineWidth = 2; c.beginPath(); c.arc(x, y, 11, 0, 7); c.stroke(); }
      }
    },
    hit(v, d, sx, sy) { let best = null, bd = 100; for (const p of d.portals || []) { const [x, y] = v.toS(p.x, p.z), dd = (x - sx) ** 2 + (y - sy) ** 2; if (dd < bd) { bd = dd; best = p; } } return best ? { kind: "portal", item: best, d2: bd - 60 } : null; } });

  // ------------------------------------------------------------------ built-in drawers
  const kv = (k, v) => v === null || v === undefined || v === "" ? null : h("div", { class: "kv" }, h("span", { class: "k" }, k), h("span", { class: "v" }, v));
  const link = (text, href, help) => h("a", { class: "gw-btnx small", href, "data-help": help || null }, text);
  HUB.drawer({ kind: "monster", title: p => p.name,
    render(p, hub) {
      const t = hub.data._types[p.template_key] || {};
      return h("div", null,
        kv("Type", t.name || p.template_key), kv("Rank", RANK[p.rank] || p.rank), kv("Level", p.level), kv("Max HP", fmt(p.maximum_health)),
        kv("Where", "X " + Number(p.x).toFixed(1) + "  Z " + Number(p.z).toFixed(1)),
        kv("Kind", p.gm ? "GM-added spawn" : p.edited ? "Game spawn (edited)" : "Game spawn"), p.off ? kv("State", "switched off") : null,
        kv("On this map", (t.n || 0) + " of this type"),
        h("div", { class: "acts" },
          link("Edit spawns on the map", "#/world/gm?map=" + hub.mid, "Move it, switch it off, change its HP or add more of this type (GM monsters)."),
          link("Monster list", "#/monsters", "Every monster's stats, levels and the maps it lives on (find " + (t.name || p.template_key) + " there)."),
          link("Loot", "#/world/loot", "What each monster drops (find " + (t.name || p.template_key) + " there)."),
          link("Respawn time", "#/respawn_tiers", "How fast it comes back.")));
    } });
  HUB.drawer({ kind: "npc", title: n => n.name,
    render(n, hub) {
      const box = h("div", null, kv("Key", n.npc_key), kv("Where", "X " + n.x + "  Z " + n.z), null);
      const acts = h("div", { class: "acts" },
        link("Shop, teleports, functions", "#/npcs?npc=" + encodeURIComponent(n.npc_key) + "&map=" + hub.mid, "Everything this NPC sells or does."),
        link("Dialogue and quests", "#/npc_dialogue?npc=" + encodeURIComponent(n.npc_key), "What it says and the quests it gives."));
      box.append(acts);
      return box;
    } });
  HUB.drawer({ kind: "portal", title: p => "Portal to " + p.target_name,
    render(p, hub) {
      return h("div", null, kv("Leads to", p.target_name), kv("Where", "X " + Number(p.x).toFixed(1) + "  Z " + Number(p.z).toFixed(1)),
        kv("Who can use it", "Any level (walk in)"), kv("Source", p.confidence),
        h("div", { class: "acts" }, h("button", { class: "gw-btnx small", type: "button", onclick: () => hub.goMap(p.target_map_id) }, "Open " + p.target_name)));
    } });
  HUB.drawer({ kind: "selection", title: s => s.length + " selected",
    render(sel, hub) {
      const by = new Map(); for (const p of sel) { const k = p.template_key; by.set(k, (by.get(k) || 0) + 1); }
      const list = h("div", { class: "selist" }, [...by].sort((a, b) => b[1] - a[1]).map(([k, n]) => h("div", { class: "kv" },
        h("span", { class: "k" }, h("span", { class: "sw", style: "background:" + (hub.data._colour[k] || "#999") }), (hub.data._types[k] || {}).name || k), h("span", { class: "v" }, n))));
      const xs = sel.map(p => p.x), zs = sel.map(p => p.z);
      return h("div", null, list,
        kv("Area", "X " + Math.round(Math.min(...xs)) + " … " + Math.round(Math.max(...xs)) + ", Z " + Math.round(Math.min(...zs)) + " … " + Math.round(Math.max(...zs))),
        h("p", { class: "gw-dim" }, "Moving, editing or filling a selection happens on the GM monsters page for now."),
        h("div", { class: "acts" }, link("Open GM monsters", "#/world/gm?map=" + hub.mid)));
    } });

  // ------------------------------------------------------------------ built-in table sources
  HUB.rows({ id: "monsters", title: "Monsters", columns: [{ key: "name", title: "Monster" }, { key: "rank", title: "Rank" }, { key: "level", title: "Level", num: true },
    { key: "hp", title: "Max HP", num: true }, { key: "n", title: "Count", num: true }, { key: "kind", title: "Kind" }],
    rows(d, st) {
      const vis = d._pts.filter(p => st.visible(p));
      if (st.condense) {
        const g = new Map();
        for (const p of vis) { const r = g.get(p.template_key) || { name: (d._types[p.template_key] || {}).name || p.template_key, rank: p.rank, level: p.level, hp: p.maximum_health, n: 0, kind: "", _kind: "type", _item: p.template_key, _pts: [] };
          r.n++; r._pts.push(p); r.level = Math.max(r.level || 0, p.level || 0); r.hp = Math.max(r.hp || 0, p.maximum_health || 0); r.kind = [...new Set((r.kind ? r.kind.split(", ") : []).concat([p.gm ? "GM" : p.edited ? "edited" : "game"]))].join(", "); g.set(p.template_key, r); }
        return [...g.values()];
      }
      return vis.map(p => ({ name: p.name, rank: p.rank, level: p.level, hp: p.maximum_health, n: 1, kind: p.gm ? "GM" : p.edited ? "edited" : "game", _kind: "monster", _item: p }));
    } });
  HUB.rows({ id: "npcs", title: "NPCs", columns: [{ key: "name", title: "NPC" }, { key: "npc_key", title: "Key" }, { key: "x", title: "X", num: true }, { key: "z", title: "Z", num: true }],
    rows: d => d.npcs.map(n => ({ name: n.name, npc_key: n.npc_key, x: n.x, z: n.z, _kind: "npc", _item: n })) });
  HUB.rows({ id: "portals", title: "Portals", columns: [{ key: "target", title: "Leads to" }, { key: "x", title: "X", num: true }, { key: "z", title: "Z", num: true }, { key: "confidence", title: "Source" }],
    rows: d => (d.portals || []).map(p => ({ target: p.target_name, x: Math.round(p.x), z: Math.round(p.z), confidence: p.confidence, _kind: "portal", _item: p })) });

  // ------------------------------------------------------------------ page
  GW.module("hub", {
    async mount(el, ctx) {
      this.ctx = ctx;
      try { await loadParts(ctx); } catch (e) { console.error(e); }
      const maps = await ctx.api("maps");
      const hashMap = ((location.hash.split("?")[1] || "").match(/(?:^|&)map=(\d+)/) || [])[1];
      const want = Number(hashMap ?? (ctx.params && ctx.params.get && ctx.params.get("map")) ?? KEEP.mid ?? (maps.find(m => m.map_id === 1) ? 1 : maps[0].map_id));
      const mapSel = h("select", { class: "gw-hub-mapsel", "aria-label": "Map" },
        maps.map(m => h("option", { value: m.map_id, selected: m.map_id === want || null }, m.name + "  (" + (m.monsters + (m.gm_monsters || 0)) + " monsters, " + m.npcs + " NPCs" + (m.portals ? ", " + m.portals + " portals" : "") + ")")));
      const search = h("input", { class: "gw-hub-search", type: "search", placeholder: "Find a monster, NPC or place on this map", "aria-label": "Find on this map" });
      const chips = h("div", { class: "gw-hub-chips" });
      const rail = h("aside", { class: "gw-hub-rail", "aria-label": "Filters" });
      const canvas = h("canvas", { class: "gw-hub-canvas", tabindex: 0, "aria-label": "Map" });
      const stage = h("div", { class: "gw-hub-stage" }, canvas, h("div", { class: "gw-hub-coords" }), h("div", { class: "gw-hub-zoom" },
        h("button", { class: "gw-btnx small", type: "button", "data-help": "Zoom in", onclick: () => this.zoomBy(1.4) }, "+"),
        h("button", { class: "gw-btnx small", type: "button", "data-help": "Zoom out", onclick: () => this.zoomBy(1 / 1.4) }, "−"),
        h("button", { class: "gw-btnx small", type: "button", "data-help": "Show the whole map", onclick: () => { this.fit(); this.paint(); } }, "Fit")));
      const drawer = h("aside", { class: "gw-hub-drawer", "aria-label": "Details" });
      const table = h("section", { class: "gw-hub-table" });
      el.append(h("div", { class: "gw-hub" },
        h("div", { class: "gw-hub-top" }, mapSel, search, chips),
        rail, stage, drawer, table));
      Object.assign(this, { el, mapSel, search, chips, rail, canvas, stage, drawer, table });
      mapSel.addEventListener("change", () => this.goMap(Number(mapSel.value)));
      let t = null; search.addEventListener("input", () => { clearTimeout(t); t = setTimeout(() => { this.st.text = search.value.trim().toLowerCase(); this.drawTable(); this.paint(); }, 150); });
      this.st = { sel: new Set(), cur: null, text: "", condense: KEEP.condense, visible: p => this.visible(p) };
      this.view = { cx: 0, cz: 0, scale: 1, W: 800, H: 600 };
      this.bindCanvas();
      this.fitPage(); window.addEventListener("resize", this.onResize = () => this.fitPage());
      this.ro = new ResizeObserver(() => this.resize()); this.ro.observe(stage);
      document.addEventListener("keydown", this.onKey = ev => { if (ev.key === "Escape" && document.activeElement !== search) { this.st.sel.clear(); this.st.cur = null; this.showDrawer(); this.paint(); } });
      await this.goMap(want);
    },
    unmount() { if (this.ro) this.ro.disconnect(); if (this.onKey) document.removeEventListener("keydown", this.onKey); if (this.onResize) window.removeEventListener("resize", this.onResize); },

    async goMap(mid, keep) {        // keep = reload the same map without moving the view (after a save)
      KEEP.mid = mid; this.mapSel.value = String(mid);
      if (history.replaceState) history.replaceState(null, "", "#/hub?map=" + mid);
      GW.clear(this.drawer).append(h("p", { class: "gw-dim" }, "loading the map ..."));
      const d = await this.ctx.api("map/" + mid);
      prep(d);
      this.data = d; this.mid = mid; this.st.sel.clear(); this.st.cur = null;
      this.under = null;
      (window.GWArt ? Promise.resolve() : new Promise(r => { const s = document.createElement("script"); s.src = "/static/graphics/gw-art.js"; s.onload = r; s.onerror = r; document.head.append(s); }))
        .then(() => window.GWArt && window.GWArt.underlay(mid)).then(u => { if (this.mid === mid) { this.under = u; this.paint(); } }).catch(() => {});
      if (!keep) this.fit();
      this.drawChips(); this.drawRail(); this.showDrawer(); this.drawTable(); this.paint();
    },
    reload() { return this.goMap(this.mid, true); },
    api(sub, body) { return this.ctx.api(sub, body); },
    el: h,

    visible(p) {
      if (KEEP.on.monsters === false) return false;
      if (KEEP.typesOff[p.template_key] || KEEP.ranksOff[p.rank]) return false;
      if (KEEP.ranksOff.gm && p.gm) return false;
      if (KEEP.ranksOff.off && p.off) return false;
      const q = this.st.text; if (q && !(p.name || "").toLowerCase().includes(q) && !String(p.template_key).toLowerCase().includes(q)) return false;
      return true;
    },
    layerOn(l) { return KEEP.on[l.id] ?? (l.on !== false); },

    drawChips() {
      GW.clear(this.chips);
      for (const l of HUB._reg.layers) {
        const on = this.layerOn(l);
        this.chips.append(h("button", { class: "gw-hub-chip" + (on ? " on" : ""), type: "button", "aria-pressed": on ? "true" : "false", "data-help": l.help || l.title,
          onclick: () => { KEEP.on[l.id] = !on; this.drawChips(); this.drawTable(); this.paint(); } }, l.title));
      }
    },
    drawRail() {
      const d = this.data, r = GW.clear(this.rail);
      const counts = {}; for (const p of d._pts) counts[p.rank] = (counts[p.rank] || 0) + 1;
      const tog = (key, label, n, help) => { const off = !!KEEP.ranksOff[key];
        return h("label", { class: "gw-hub-tog" + (off ? " off" : ""), "data-help": help || null }, h("input", { type: "checkbox", checked: !off || null,
          onchange: ev => { KEEP.ranksOff[key] = !ev.target.checked; this.drawRail(); this.drawTable(); this.paint(); } }), label, h("span", { class: "n" }, fmt(n))); };
      r.append(h("h4", null, "Show"),
        tog("normal", "● Normal", counts.normal || 0), tog("elite", "■ Elite", counts.elite || 0), tog("boss", "★ Boss", counts.boss || 0),
        tog("gm", "GM-added", d._pts.filter(p => p.gm).length, "Monsters a GM added on this map."),
        tog("off", "Switched off", d._pts.filter(p => p.off).length, "Game spawns switched off on this map."));
      const types = Object.values(d._types).sort((a, b) => b.n - a.n);
      const allOn = types.every(t => !KEEP.typesOff[t.key]);
      r.append(h("h4", null, "Monster types ", h("button", { class: "gw-linkbtn", type: "button", onclick: () => { for (const t of types) KEEP.typesOff[t.key] = allOn; this.drawRail(); this.drawTable(); this.paint(); } }, allOn ? "none" : "all")));
      const list = h("div", { class: "gw-hub-types" });
      for (const t of types) {
        const off = !!KEEP.typesOff[t.key];
        list.append(h("label", { class: "gw-hub-tog" + (off ? " off" : ""), "data-help": t.name + ": " + RANK[t.rank] + ", level " + t.lmin + (t.lmax !== t.lmin ? "–" + t.lmax : "") },
          h("input", { type: "checkbox", checked: !off || null, onchange: ev => { KEEP.typesOff[t.key] = !ev.target.checked; this.drawRail(); this.drawTable(); this.paint(); } }),
          h("span", { class: "sw", style: "background:" + d._colour[t.key] }), h("span", { class: "nm" }, t.name), h("span", { class: "n" }, t.n)));
      }
      r.append(list, h("div", { class: "gw-hub-legend gw-dim" }, "Green ring: GM-added. Orange ring: edited. Purple circle: portal. Yellow square: NPC (orange: added camp NPC). Green box: safe area (blue: one faction only). Dashed circle: camp safe zone."));
    },

    showDrawer() {
      const dr = GW.clear(this.drawer), d = this.data;
      const cur = this.st.cur;
      if (this.st.sel.size > 1 && (!cur || cur.kind === "selection")) return this.renderDrawer("selection", [...this.st.sel]);
      if (cur) return this.renderDrawer(cur.kind, cur.item);
      dr.append(h("div", { class: "gw-hub-dtitle" }, d.map.name),
        kv("Monsters", fmt(d._pts.length) + " spawns, " + Object.keys(d._types).length + " types"), kv("NPCs", d.npcs.length + ((d.gm_npcs || []).length ? " + " + d.gm_npcs.length + " added" : "")), kv("Portals", (d.portals || []).length),
        kv("Safe areas", (d.safe.rects || []).length + " fixed" + ((d.safe.camp_npcs || []).length ? ", " + d.safe.camp_npcs.length + " camp circles (radius " + d.safe.npc_radius + ")" : "")), kv("GM spawns", d.gm_spawns.length + " (cap 20000 in all)"),
        h("p", { class: "gw-dim" }, "Click anything on the map to see it here. Drag a box to select monsters; right-drag to move the map; wheel to zoom."),
        (d.portals || []).length ? h("div", { class: "acts" }, (d.portals || []).map(p => h("button", { class: "gw-btnx small", type: "button", onclick: () => this.goMap(p.target_map_id) }, "→ " + p.target_name))) : null,
        Object.keys(d.layers || {}).length ? h("div", { class: "gw-dim" }, "Extra layers: " + Object.keys(d.layers).join(", ")) : null);
    },
    renderDrawer(kind, item) {
      const dr = GW.clear(this.drawer), def = HUB._reg.drawers[kind];
      if (!def) { dr.append(h("p", { class: "gw-dim" }, "No details for " + kind + " yet.")); return; }
      dr.append(h("div", { class: "gw-hub-dtitle" }, h("button", { class: "gw-linkbtn back", type: "button", "aria-label": "Back to the map summary", onclick: () => { this.st.cur = null; this.st.sel.clear(); this.showDrawer(); this.paint(); } }, "‹"), def.title ? def.title(item) : kind));
      try { dr.append(def.render(item, this)); } catch (e) { dr.append(h("div", { class: "tt-bad" }, e.message)); }
    },
    select(kind, item) { this.st.cur = { kind, item }; this.st.sel = new Set(kind === "monster" ? [item] : []); this.showDrawer(); this.paint(); this.markRow(); },

    drawTable() {
      const t = GW.clear(this.table), d = this.data;
      const src = HUB._reg.rows.find(s => s.id === KEEP.tab) || HUB._reg.rows[0];
      const tabs = h("div", { class: "gw-hub-tabs" }, HUB._reg.rows.map(s => h("button", { class: "gw-tabx" + (s === src ? " on" : ""), type: "button", onclick: () => { KEEP.tab = s.id; this.drawTable(); } }, s.title)),
        src.id === "monsters" ? h("label", { class: "gw-hub-tog", "data-help": "One line per monster type, or one line per spawn." }, h("input", { type: "checkbox", checked: KEEP.condense || null, onchange: ev => { KEEP.condense = this.st.condense = ev.target.checked; this.drawTable(); } }), "Group by type") : null);
      let rows = []; try { rows = src.rows(d, this.st) || []; } catch (e) { rows = []; console.error(e); }
      const q = this.st.text; if (q && src.id !== "monsters") rows = rows.filter(r => Object.values(r).some(v => typeof v === "string" && v.toLowerCase().includes(q)));
      const s = KEEP.sort && KEEP.sort.src === src.id ? KEEP.sort : null;
      if (s) { const col = src.columns.find(c => c.key === s.key); rows.sort((a, b) => { const x = a[s.key], y = b[s.key]; const r = col && col.num ? (Number(x) || 0) - (Number(y) || 0) : String(x ?? "").localeCompare(String(y ?? "")); return s.dir * r; }); }
      const head = h("tr", null, src.columns.map(c => h("th", { class: c.num ? "num" : null, "aria-sort": s && s.key === c.key ? (s.dir > 0 ? "ascending" : "descending") : null,
        onclick: () => { KEEP.sort = { src: src.id, key: c.key, dir: s && s.key === c.key ? -s.dir : 1 }; this.drawTable(); } }, c.title, s && s.key === c.key ? (s.dir > 0 ? " ▲" : " ▼") : "")));
      const body = h("tbody");
      for (const r of rows.slice(0, 2000)) {
        const tr = h("tr", { tabindex: 0, onclick: () => this.rowPick(r), onkeydown: ev => { if (ev.key === "Enter") this.rowPick(r); } },
          src.columns.map(c => h("td", { class: c.num ? "num" : null }, c.key === "name" && r._kind === "type" ? [h("span", { class: "sw", style: "background:" + (d._colour[r._item] || "#999") }), esc(r[c.key])] : (c.num ? fmt(r[c.key]) : esc(r[c.key])))));
        tr._row = r; body.append(tr);
      }
      t.append(tabs, h("div", { class: "gw-hub-tscroll" }, h("table", { class: "gw-hub-tbl" }, h("thead", null, head), body)),
        h("div", { class: "gw-dim gw-hub-tcount" }, rows.length + " rows" + (rows.length > 2000 ? " (first 2000 shown)" : "")));
      this.markRow();
    },
    rowPick(r) {
      if (r._kind === "type") { this.st.sel = new Set(r._pts); this.st.cur = { kind: "selection" }; this.showDrawer(); this.centreOn(r._pts); this.paint(); return; }
      this.select(r._kind, r._item); this.centreOn([r._item]);
    },
    markRow() { for (const tr of this.table.querySelectorAll("tbody tr")) tr.classList.toggle("on", !!(this.st.cur && tr._row && tr._row._item === this.st.cur.item)); },

    // ---------------------------------------------------------------- view
    fitPage() {        // the hub fills the window under the page heading: no page scrolling
      const hub = this.el.querySelector(".gw-hub"); if (!hub) return;
      const top = hub.getBoundingClientRect().top + window.scrollY;
      hub.style.height = Math.max(520, window.innerHeight - top - 10) + "px";
    },
    resize() {
      const r = this.stage.getBoundingClientRect(), dpr = window.devicePixelRatio || 1;
      const W = Math.max(200, Math.floor(r.width)), H = Math.max(160, Math.floor(r.height));
      this.canvas.width = W * dpr; this.canvas.height = H * dpr; this.canvas.style.width = W + "px"; this.canvas.style.height = H + "px";
      const first = !this.view.W0; this.view.W = W; this.view.H = H; this.view.dpr = dpr; this.view.W0 = W;
      if (first && this.data) this.fit();
      this.paint();
    },
    fit() {
      const d = this.data; if (!d) return;
      let a = [Infinity, -Infinity, Infinity, -Infinity];
      for (const p of d._pts.concat(d.npcs, d.portals || [], d.map.regions || [])) { const x = Number(p.x), z = Number(p.z); if (!isFinite(x) || !isFinite(z)) continue; a = [Math.min(a[0], x), Math.max(a[1], x), Math.min(a[2], z), Math.max(a[3], z)]; }
      if (!isFinite(a[0])) a = [-256, 256, -256, 256];
      const v = this.view, pad = 30;
      v.cx = (a[0] + a[1]) / 2; v.cz = (a[2] + a[3]) / 2;
      v.scale = Math.min((v.W - 2 * pad) / Math.max(20, a[1] - a[0]), (v.H - 2 * pad) / Math.max(20, a[3] - a[2]));
    },
    centreOn(items) {
      const xs = items.map(p => Number(p.x)).filter(isFinite), zs = items.map(p => Number(p.z)).filter(isFinite); if (!xs.length) return;
      this.view.cx = (Math.min(...xs) + Math.max(...xs)) / 2; this.view.cz = (Math.min(...zs) + Math.max(...zs)) / 2;
      if (this.view.scale < 2.5 && items.length === 1) this.view.scale = 2.5;
      this.paint();
    },
    zoomBy(f, sx, sy) {
      const v = this.view; sx = sx ?? v.W / 2; sy = sy ?? v.H / 2;
      const [wx, wz] = this.toW(sx, sy);
      v.scale = Math.min(40, Math.max(0.3, v.scale * f));
      v.cx = wx - (sx - v.W / 2) / v.scale; v.cz = wz + (sy - v.H / 2) / v.scale;
      this.paint();
    },
    toS(x, z) { const v = this.view; return [v.W / 2 + (x - v.cx) * v.scale, v.H / 2 - (z - v.cz) * v.scale]; },
    toW(sx, sy) { const v = this.view; return [v.cx + (sx - v.W / 2) / v.scale, v.cz - (sy - v.H / 2) / v.scale]; },
    paint() {
      const d = this.data, v = this.view; if (!d || !v.W) return;
      const c = this.canvas.getContext("2d"); c.setTransform(v.dpr || 1, 0, 0, v.dpr || 1, 0, 0);
      c.fillStyle = "#06131b"; c.fillRect(0, 0, v.W, v.H);
      const vv = { toS: (x, z) => this.toS(x, z), scale: v.scale, W: v.W, H: v.H, mid: this.mid };
      if (this.under && window.GWArt) window.GWArt.drawUnderlay(c, this.under, vv.toS, 0.65);
      for (const l of HUB._reg.layers) if (this.layerOn(l) && l.draw) { c.save(); try { l.draw(c, vv, d, this.st); } catch (e) { console.error(l.id, e); } c.restore(); }
      if (this.box) { c.strokeStyle = "#ffff00"; c.setLineDash([4, 3]); c.lineWidth = 1; c.strokeRect(this.box[0], this.box[1], this.box[2] - this.box[0], this.box[3] - this.box[1]); c.setLineDash([]); }
    },
    hitAt(sx, sy) {
      const vv = { toS: (x, z) => this.toS(x, z), scale: this.view.scale }; let best = null;
      for (const l of HUB._reg.layers) if (this.layerOn(l) && l.hit) { const r = l.hit(vv, this.data, sx, sy, this.st); if (r && (!best || r.d2 < best.d2)) best = r; }
      return best;
    },
    bindCanvas() {
      const cv = this.canvas; let drag = null, space = false;
      const pos = ev => { const r = cv.getBoundingClientRect(); return [ev.clientX - r.left, ev.clientY - r.top]; };
      cv.addEventListener("contextmenu", ev => ev.preventDefault());
      cv.addEventListener("keydown", ev => { if (ev.key === " ") { space = true; ev.preventDefault(); } if (ev.key === "+" || ev.key === "=") this.zoomBy(1.4); if (ev.key === "-") this.zoomBy(1 / 1.4); });
      cv.addEventListener("keyup", ev => { if (ev.key === " ") space = false; });
      cv.addEventListener("wheel", ev => { ev.preventDefault(); const [sx, sy] = pos(ev); this.zoomBy(Math.exp(-ev.deltaY * 0.0015), sx, sy); }, { passive: false });
      cv.addEventListener("pointerdown", ev => { cv.setPointerCapture(ev.pointerId); const [sx, sy] = pos(ev); drag = { sx, sy, pan: ev.button !== 0 || space, cx: this.view.cx, cz: this.view.cz, moved: false }; });
      cv.addEventListener("pointermove", ev => {
        const [sx, sy] = pos(ev); const [wx, wz] = this.toW(sx, sy);
        this.stage.querySelector(".gw-hub-coords").textContent = "X " + wx.toFixed(1) + "   Z " + wz.toFixed(1);
        if (!drag) { const hit = this.hitAt(sx, sy); cv.style.cursor = hit ? "pointer" : "crosshair"; cv.title = hit ? (HUB._reg.drawers[hit.kind] && HUB._reg.drawers[hit.kind].title ? HUB._reg.drawers[hit.kind].title(hit.item) : hit.kind) : ""; return; }
        if (Math.abs(sx - drag.sx) + Math.abs(sy - drag.sy) > 4) drag.moved = true;
        if (!drag.moved) return;
        if (drag.pan) { this.view.cx = drag.cx - (sx - drag.sx) / this.view.scale; this.view.cz = drag.cz + (sy - drag.sy) / this.view.scale; this.paint(); }
        else { this.box = [Math.min(drag.sx, sx), Math.min(drag.sy, sy), Math.max(drag.sx, sx), Math.max(drag.sy, sy)]; this.paint(); }
      });
      cv.addEventListener("pointerup", ev => {
        const [sx, sy] = pos(ev), dr = drag; drag = null; if (!dr) return;
        if (dr.moved && !dr.pan && this.box) {
          const b = this.box; this.box = null; const add = ev.shiftKey; if (!add) this.st.sel = new Set();
          for (const p of this.data._pts) { if (!this.visible(p)) continue; const [x, y] = this.toS(p.x, p.z); if (x >= b[0] && x <= b[2] && y >= b[1] && y <= b[3]) this.st.sel.add(p); }
          this.st.cur = this.st.sel.size === 1 ? { kind: "monster", item: [...this.st.sel][0] } : this.st.sel.size ? { kind: "selection" } : null;
          this.showDrawer(); this.paint(); return;
        }
        if (dr.moved) return;
        const hit = this.hitAt(sx, sy);
        if (hit) this.select(hit.kind, hit.item); else { this.st.cur = null; this.st.sel.clear(); this.showDrawer(); this.paint(); }
      });
      cv.addEventListener("dblclick", ev => { const [sx, sy] = pos(ev); const hit = this.hitAt(sx, sy); if (hit && hit.kind === "portal") this.goMap(hit.item.target_map_id); });
    },
  });

  // ------------------------------------------------------------------ data prep
  function prep(d) {
    const editBy = new Map(d.edits.map(e => [Number(e.object_id), e]));
    const rank = {}; for (const t of d.types) rank[t.key] = t;
    const pts = [];
    for (const p of d.published) {
      const e = editBy.get(Number(p.object_id));
      pts.push({ object_id: p.object_id, template_key: p.template_key, name: (rank[p.template_key] || {}).name || p.name, rank: (rank[p.template_key] || {}).rank || "normal",
        x: e && e.pos_x != null ? e.pos_x : p.x, z: e && e.pos_z != null ? e.pos_z : p.z, level: e && e.level != null ? e.level : p.level,
        maximum_health: e && e.maximum_health != null ? e.maximum_health : p.maximum_health, edited: !!e, off: !!(e && e.enabled === false), src: p, edit: e });
    }
    for (const g of d.gm_spawns)
      pts.push({ object_id: g.object_id, template_key: g.template_key, name: g.display_name || (rank[g.template_key] || {}).name || g.template_key, rank: (rank[g.template_key] || {}).rank || "normal",
        x: g.pos_x, z: g.pos_z, level: g.level, maximum_health: g.maximum_health, gm: g, off: g.enabled === false });
    const types = {};
    for (const p of pts) { const t = types[p.template_key] || (types[p.template_key] = { key: p.template_key, name: p.name, rank: p.rank, n: 0, lmin: p.level, lmax: p.level }); t.n++; t.lmin = Math.min(t.lmin, p.level); t.lmax = Math.max(t.lmax, p.level); }
    const colour = {}; Object.keys(types).sort((a, b) => types[b].n - types[a].n).forEach((k, i) => { colour[k] = PALETTE[i % PALETTE.length]; });
    d._pts = pts; d._types = types; d._colour = colour;
  }
  async function loadParts(ctx) {
    const r = await ctx.api("parts");
    for (const href of r.css || []) {
      if (document.querySelector('link[data-hub-part="' + href + '"]')) continue;
      const l = document.createElement("link"); l.rel = "stylesheet"; l.href = href; l.dataset.hubPart = href; document.head.append(l);
    }
    for (const src of r.parts || []) {
      if (document.querySelector('script[data-hub-part="' + src + '"]')) continue;
      await new Promise(res => { const s = document.createElement("script"); s.src = src; s.dataset.hubPart = src; s.onload = res; s.onerror = res; document.head.append(s); });
    }
  }
})();
