/* static/modules/hub-parts/instances.js - "Instances & events" in the Map hub (editor overhaul B2). Backend:
   modules/_hub_instances.py (GET /api/m/hub/instances/list, instances/one/<key>, POST instances/entries; map layer "instances").

   Every instance and timed event is shown the same way: Overview | Entry | Monsters | Rewards | Timers | Settings | More.
   A value says where it lives: "edit here" (a settings row), "server rate" (edited here through the Server rates save, hot)
   or "fixed in the game server" (read-only: it needs a server change).
   Adds: a table tab (every instance/event), a drawer (kind "instance") and a map layer (a badge on instance maps). */
(function () {
  "use strict";
  const GW = window.GW, h = GW.h, HUB = window.GWHub;
  if (!HUB) return;
  const KIND = { instance: "Instance", battlefield: "Battlefield", event: "Event" };
  const fmt = n => (n == null || n === "" ? "" : Number(n).toLocaleString());
  const kv = (k, v, help) => v === null || v === undefined || v === "" ? null : h("div", { class: "kv", "data-help": help || null }, h("span", { class: "k" }, k), h("span", { class: "v" }, v));
  const SRC = {
    fixed: ["fixed", "Fixed in the game server: changing it needs a server change."],
    rate: ["server rate", "A server rate: the game picks up a change within a few seconds."],
    table: ["editable", "Saved in the game's settings and editable in the editor."],
  };
  const chip = s => { const t = SRC[s] || SRC.fixed; return h("span", { class: "gw-hubi-src " + (s || "fixed"), "data-help": t[1] }, t[0]); };
  const STATE = { tab: "overview", cache: {} };

  // the part's own styles (hub.css belongs to the hub shell)
  if (!document.getElementById("gw-hubi-style")) {
    const st = document.createElement("style"); st.id = "gw-hubi-style";
    st.textContent = [
      ".gw-hubi-tabs{display:flex;flex-wrap:wrap;gap:2px;margin:4px 0 6px}",
      ".gw-hubi-tabs button{background:#0d2430;border:1px solid #23465a;color:#9fc3d6;font-size:11px;padding:2px 6px;border-radius:3px;cursor:pointer}",
      ".gw-hubi-tabs button.on{background:#1d4a63;color:#fff;border-color:#4b8db0}",
      ".gw-hubi-blurb{color:#cfe3ee;margin:2px 0 6px;line-height:1.35}",
      ".gw-hubi-fact{display:flex;gap:6px;align-items:center;padding:2px 0;border-bottom:1px solid #10262f}",
      ".gw-hubi-fact .k{color:#8aa3b0;flex:0 0 42%}.gw-hubi-fact .v{color:#e6f6ff;flex:1}",
      ".gw-hubi-src{font-size:10px;padding:0 4px;border-radius:8px;white-space:nowrap;border:1px solid}",
      ".gw-hubi-src.fixed{color:#c9a96b;border-color:#5a4a2a}.gw-hubi-src.rate{color:#7fd6ff;border-color:#2b5f78}.gw-hubi-src.table{color:#a6f08c;border-color:#3f6b2f}",
      ".gw-hubi-h{color:#ffd36b;font-weight:bold;margin:8px 0 3px;font-size:12px}",
      ".gw-hubi-tbl{width:100%;border-collapse:collapse;font-size:11px}.gw-hubi-tbl th{color:#8aa3b0;text-align:left;font-weight:normal;border-bottom:1px solid #23465a}",
      ".gw-hubi-tbl td{border-bottom:1px solid #10262f;padding:1px 3px}.gw-hubi-tbl td.num{text-align:right}",
      ".gw-hubi-rate{display:grid;grid-template-columns:1fr auto auto;gap:4px;align-items:center;padding:3px 0;border-bottom:1px solid #10262f}",
      ".gw-hubi-rate input[type=number]{width:74px}.gw-hubi-rate .d{grid-column:1/-1;color:#7f97a4;font-size:11px}",
      ".gw-hubi-entry{border:1px solid #23465a;border-radius:3px;padding:4px 6px;margin:4px 0}.gw-hubi-entry input{width:52px}",
      ".gw-hubi-badge{font-size:10px;color:#7f97a4}",
      ".gw-hubi-rank-boss{color:#ff8f8f}.gw-hubi-rank-elite{color:#ffd36b}",
    ].join("\n");
    document.head.append(st);
  }

  // ------------------------------------------------------------------ map layer: a badge on instance / event maps
  const badgeBoxes = [];
  HUB.layer({ id: "instances", title: "Instances", order: 5, on: true,
    help: "On a map where an instance or timed event runs, a badge in the corner opens its schedule, entry rules, monsters, rewards and timers.",
    draw(c, v, d) {
      badgeBoxes.length = 0;
      const L = (d.layers || {}).instances; if (!L || !L.here || !L.here.length) return;
      const all = {}; for (const r of L.all || []) all[r.key] = r;
      c.font = "bold 12px Consolas, monospace"; let y = v.H - 34 - 26 * (L.here.length - 1);   // bottom left: the zoom buttons sit top right
      for (const key of L.here) {
        const r = all[key]; if (!r) continue;
        const text = (KIND[r.kind] || "Event") + ": " + r.name + "  ›", w = c.measureText(text).width + 16;
        c.fillStyle = "rgba(29,74,99,0.92)"; c.strokeStyle = "#ffd36b"; c.lineWidth = 1;
        c.fillRect(10, y, w, 22); c.strokeRect(10.5, y + 0.5, w - 1, 21);
        c.fillStyle = "#fff3c4"; c.fillText(text, 18, y + 15);
        badgeBoxes.push({ x0: 10, y0: y, x1: 10 + w, y1: y + 22, item: r }); y += 26;
      }
    },
    hit(v, d, sx, sy) { const b = badgeBoxes.find(b => sx >= b.x0 && sx <= b.x1 && sy >= b.y0 && sy <= b.y1); return b ? { kind: "instance", item: b.item, d2: -1 } : null; } });

  // ------------------------------------------------------------------ table tab: every instance and event
  HUB.rows({ id: "instances", title: "Instances & events",
    columns: [{ key: "name", title: "Name" }, { key: "kind", title: "Kind" }, { key: "where", title: "Maps" }, { key: "schedule", title: "When" },
      { key: "run", title: "Run" }, { key: "level", title: "Level" }, { key: "entry", title: "Entries a day" }, { key: "monsters", title: "Monsters" }],
    rows(d) {
      const L = (d.layers || {}).instances || {}, here = new Set(L.here || []);
      return (L.all || []).map(r => ({ name: (here.has(r.key) ? "● " : "") + r.name, kind: KIND[r.kind] || r.kind, where: (r.map_names || []).join(", "),
        schedule: r.schedule, run: r.run, level: r.level, entry: r.entry, monsters: r.monsters_text, _kind: "instance", _item: r }));
    } });

  // ------------------------------------------------------------------ drawer
  HUB.drawer({ kind: "instance", title: r => r.name,
    render(item, hub) {
      const box = h("div", { class: "gw-hubi" }, h("p", { class: "gw-dim" }, "loading ..."));
      load(item.key, hub).then(d => draw(box, d, hub)).catch(e => { GW.clear(box).append(h("p", { class: "tt-bad" }, e.message)); });
      return box;
    } });

  async function load(key, hub, fresh) {
    if (!fresh && STATE.cache[key]) return STATE.cache[key];
    const d = await hub.api("instances/one/" + key);
    STATE.cache[key] = d; return d;
  }
  async function refresh(box, d, hub) { delete STATE.cache[d.key]; const n = await load(d.key, hub, true); draw(box, n, hub); }

  const TABS = [["overview", "Overview"], ["entry", "Entry"], ["monsters", "Monsters"], ["rewards", "Rewards"], ["timers", "Timers"], ["settings", "Settings"], ["more", "More"]];
  function draw(box, d, hub) {
    GW.clear(box);
    const body = h("div");
    const tabs = h("div", { class: "gw-hubi-tabs", role: "tablist" }, TABS.map(([k, t]) => h("button", { type: "button", role: "tab", class: STATE.tab === k ? "on" : null,
      "aria-selected": STATE.tab === k ? "true" : "false", onclick: () => { STATE.tab = k; draw(box, d, hub); } }, t + count(d, k))));
    box.append(h("div", { class: "gw-hubi-blurb" }, d.blurb || ""), tabs, body);
    try { (SECTIONS[STATE.tab] || SECTIONS.overview)(body, d, hub, box); } catch (e) { body.append(h("p", { class: "tt-bad" }, e.message)); }
  }
  function count(d, k) {
    const n = { monsters: (d.monsters || []).length, settings: (d.rates || []).length, more: (d.catalogue || []).length }[k];
    return n ? " (" + n + ")" : "";
  }
  const facts = list => (list || []).map(f => h("div", { class: "gw-hubi-fact", "data-help": f.help || null }, h("span", { class: "k" }, f.label), h("span", { class: "v" },
    f.link ? h("a", { href: f.link }, f.value) : f.value), chip(f.source)));
  const link = (text, href, help) => h("a", { class: "gw-btnx small", href, "data-help": help || null }, text);

  const SECTIONS = {
    overview(el, d, hub) {
      el.append(kv("Kind", KIND[d.kind] || d.kind), kv("When", d.schedule || "see Timers"), kv("Run length", d.run), kv("Level", d.level), kv("Entries a day", d.entry), kv("Monsters", d.monsters_text));
      if (d.custom_windows) el.append(h("p", { class: "gw-dim" }, "Opening times: your own windows replace the game's."));
      el.append(h("div", { class: "gw-hubi-h" }, "Schedule"), ...facts(d.facts.schedule));
      const maps = (d.maps || []).map((m, i) => h("button", { type: "button", class: "gw-btnx small", onclick: () => hub.goMap(m), "data-help": "Show this map in the hub." }, "→ " + ((d.map_names || [])[i] || "Map " + m)));
      if (maps.length) el.append(h("div", { class: "gw-hubi-h" }, "Maps"), h("div", { class: "acts" }, maps));
      const edits = (d.edit || []).map(e => link(e.label, e.href, e.help));
      edits.push(link("Level and opening rules", "#/gates", "The level band and opening hours of every transporter, battlefield and instance."));
      el.append(h("div", { class: "gw-hubi-h" }, "Edit"), h("div", { class: "acts" }, edits));
    },
    entry(el, d, hub, box) {
      el.append(...facts(d.facts.entry));
      for (const g of d.gates || []) el.append(h("div", { class: "gw-hubi-fact" }, h("span", { class: "k" }, "Gates rule"), h("span", { class: "v" },
        (g.minimum_level ?? "-") + " to " + (g.maximum_level ?? "-") + (g.schedule_mode && g.schedule_mode !== "compiled" ? ", opening: " + g.schedule_mode : "")), chip("table")));
      if (!(d.entries || []).length) { el.append(h("p", { class: "gw-dim" }, "No daily entry limit: anyone who meets the rules can go in.")); return; }
      el.append(h("div", { class: "gw-hubi-h", "data-help": "Read every time a player enters, so a change works at once. A realm day starts at midnight realm time." }, "Entries per day"));
      for (const e of d.entries) el.append(entryCard(e, d, hub, box));
    },
    monsters(el, d) {
      el.append(...facts(d.facts.monsters));
      const ms = d.monsters || [];
      if (!ms.length) { el.append(h("p", { class: "gw-dim" }, "No monster list for this one in the editor.")); return; }
      let rows = ms, cols;
      if (d.key === "medusa") {
        const dif = STATE.dif || "Normal";
        const pick = h("select", { "aria-label": "Difficulty", onchange: ev => { STATE.dif = ev.target.value; SECTIONS.monsters(GW.clear(el), d); } }, ["Normal", "Enhanced", "Mythic"].map(x => h("option", { value: x, selected: x === dif || null }, x)));
        el.append(h("div", { class: "acts" }, pick, link("Edit Medusa monsters", "#/world/medusa", "Level, HP, score, speed, corpse times and drops.")));
        rows = ms.filter(m => m.difficulty === dif);
        cols = [["name", "Monster"], ["level", "Lv", 1], ["hp", "HP", 1], ["score", "Score", 1], ["corpse", "Corpse", 1, ms => sec(ms)], ["corpse_loot", "with loot", 1, ms => sec(ms)]];
      } else if (d.key === "atlantis") cols = [["stage", "Stage", 1], ["name", "Monster"], ["count", "Count", 1], ["hp", "Base HP", 1]];
      else if (d.key === "wonderland") cols = [["island", "Island", 1], ["name", "Monster"], ["level", "Lv", 1], ["hp", "HP", 1]];
      else if (d.key === "world_bosses") cols = [["name", "Boss"], ["map", "Map"], ["respawn", "Respawn"]];
      else cols = [["name", "Monster"], ["count", "Count", 1], ["map", "Map"]];
      el.append(h("table", { class: "gw-hubi-tbl" }, h("tr", null, cols.map(c => h("th", null, c[1]))),
        rows.slice(0, 300).map(m => h("tr", { class: m.rank ? "gw-hubi-rank-" + m.rank : null, "data-help": m.rank ? "Rank: " + m.rank : null },
          cols.map(c => h("td", { class: c[2] ? "num" : null }, c[3] ? c[3](m[c[0]]) : c[2] ? fmt(m[c[0]]) : String(m[c[0]] ?? "")))))));
      if (d.key === "wonderland" || d.key === "atlantis") el.append(h("p", { class: "gw-dim" }, "This monster plan is fixed in the game server. HP and damage can be scaled with the server rates under Settings."));
    },
    rewards(el, d) {
      el.append(...facts(d.facts.rewards));
      const NAMES = { 1: "Not finished, by score", 2: "Finished, by time" };
      if (d.medusa_rewards && d.medusa_rewards.length) {
        el.append(h("div", { class: "gw-hubi-h" }, "Honour table"), h("table", { class: "gw-hubi-tbl" }, h("tr", null, ["Difficulty", "Kind", "Honour", "Rows"].map(t => h("th", null, t))),
          d.medusa_rewards.map(r => h("tr", null, h("td", null, { 1: "Normal", 2: "Enhanced", 3: "Mythic" }[r.difficulty]), h("td", null, NAMES[r.kind] || r.kind),
            h("td", { class: "num" }, fmt(r.min) + " - " + fmt(r.max)), h("td", { class: "num" }, r.rows)))));
      }
      const rr = (d.rates || []).filter(r => /honou?r|hardpoints|medals|points|reward|exp_pct|drops|awards|pays/i.test(r.key + " " + r.label));
      if (rr.length) el.append(h("div", { class: "gw-hubi-h" }, "Reward rates"), ...rr.map(r => rateRow(r, d)));
      if (!el.childNodes.length) el.append(h("p", { class: "gw-dim" }, "No reward settings for this one."));
    },
    timers(el, d) {
      el.append(h("div", { class: "gw-hubi-h" }, "Respawn here"), ...facts(d.facts.respawn));
      const tiers = d.tier_rows || [];
      if (tiers.length) el.append(...tiers.map(t => h("div", { class: "gw-hubi-fact" }, h("span", { class: "k" }, (t.map_id === -1 ? "All maps" : "Map " + t.map_id) + ", " + t.tier),
        h("span", { class: "v" }, dur(t.minimum_seconds) + " to " + dur(t.maximum_seconds)), chip("table"))));
      el.append(h("div", { class: "acts" }, link("Respawn tiers", "#/respawn_tiers" + ((d.maps || []).length ? "?map=" + d.maps[0] : ""), "See and change how fast normal and elite monsters come back, with a timeline.")));
      const bg = d.background || {};
      el.append(h("div", { class: "gw-hubi-h", "data-help": "These apply on every map unless this instance has its own value above." }, "Every map"), ...facts(bg.fixed),
        ...(bg.rates || []).map(r => rateRow(r, d)));
    },
    settings(el, d) {
      const rs = d.rates || [];
      if (!rs.length) { el.append(h("p", { class: "gw-dim" }, "No server rates for this one.")); return; }
      el.append(h("p", { class: "gw-dim" }, "Server rates: the game picks up a saved change within a few seconds. Every save is in the Change log with Undo."), ...rs.map(r => rateRow(r, d)));
    },
    more(el, d) {
      const rows = d.catalogue || [];
      el.append(h("p", { class: "gw-dim" }, "Other settings found by the review of everything changeable in the game, for this one. 'Fixed' ones need a server change."));
      if (!rows.length) { el.append(h("p", { class: "gw-dim" }, "Nothing more found.")); return; }
      el.append(h("table", { class: "gw-hubi-tbl" }, h("tr", null, ["Setting", "Value", "Where it lives"].map(t => h("th", null, t))),
        rows.map(r => h("tr", { "data-help": [r.what, r.applies ? "Applies: " + r.applies : ""].filter(Boolean).join("\n") },
          h("td", null, r.what), h("td", null, String(r.value ?? "")), h("td", null, LAYER[r.layer] || r.layer || "")))));
    },
  };
  const LAYER = { "server_rates row": "server rate", "DB content table": "game data", "C# constant": "fixed in the server", "client file / exe": "game client",
    "GM chat command": "GM command", "management endpoint": "server tool", "config / env (systemd drop-in)": "server start-up setting" };
  const sec = ms => ms == null ? "never goes" : (Number(ms) / 1000) + " s";
  const dur = s => { const n = Number(s); return n < 120 ? n + " s" : n < 7200 ? +(n / 60).toFixed(1) + " min" : +(n / 3600).toFixed(1) + " h"; };

  function entryCard(e, d, hub, box) {
    const v = { free: e.free, paid: e.paid, unlimited: e.paid === null };
    const free = h("input", { type: "number", min: e.which === "medusa" ? 1 : 0, max: 99, value: e.free ?? 0, "aria-label": e.name + " free entries per day", oninput: ev => { v.free = ev.target.value; } });
    const paid = h("input", { type: "number", min: 0, max: 99, value: e.paid ?? 0, disabled: v.unlimited || null, "aria-label": e.name + " paid retries", oninput: ev => { v.paid = ev.target.value; } });
    const unl = h("input", { type: "checkbox", checked: v.unlimited || null, onchange: ev => { v.unlimited = ev.target.checked; paid.disabled = v.unlimited; } });
    const save = h("button", { type: "button", class: "gw-btnx small", disabled: d.writable ? null : true, onclick: async () => {
      const body = e.which === "medusa" ? { which: "medusa", daily_entry_limit: Number(v.free), version: e.version }
        : { which: "legacy", instance_kind: e.kind, free_entry_limit: Number(v.free), paid_retry_limit: v.unlimited ? null : Number(v.paid), version: e.version };
      const ok = await GW.confirm({ title: "Save " + e.name + "?", message: e.which === "medusa" ? v.free + " entries a day (all difficulties together). Applies at the next entry."
        : v.free + " free entries a day, " + (v.unlimited ? "unlimited" : v.paid) + " paid retries (1 Opal each). Applies at the next entry.", ok: "Save" });
      if (!ok) return;
      save.disabled = true;
      try { const r = await hub.api("instances/entries", body); GW.writeDone(r, e.name + " entries"); await refresh(box, d, hub); }
      catch (err) { const a = await GW.writeError(err); if (a === "conflict") await refresh(box, d, hub); }
      finally { save.disabled = false; }
    } }, "Save");
    return h("div", { class: "gw-hubi-entry" }, h("b", null, e.name), h("div", { class: "acts" },
      h("label", { "data-help": "Entries a player gets free each day." }, "Free ", free),
      e.which === "medusa" ? h("span", { class: "gw-dim" }, "shared by all difficulties") : [h("label", { "data-help": "Extra tries after the free ones, 1 Opal each per member." }, "Paid ", paid),
        h("label", null, unl, " unlimited")], save, chip("table")));
  }

  function rateRow(r, d) {
    const toggle = /^(0\/1|on\/off)$/.test(r.unit || "");
    const shown = Number(r.value);
    const input = toggle ? h("input", { type: "checkbox", checked: shown ? true : null, "aria-label": r.label })
      : h("input", { type: "number", value: String(shown), min: r.min, max: r.max, step: r.kind === "absolute" ? 1 : "any", "aria-label": r.label });
    const unit = toggle ? "" : (r.unit || "");
    const save = h("button", { type: "button", class: "gw-btnx small", disabled: d.writable === false ? true : null, onclick: async () => {
      const nv = toggle ? (input.checked ? 1 : 0) : Number(input.value);
      if (!isFinite(nv) || nv === shown) return;
      save.disabled = true;
      try {
        const res = await GW.api("/api/m/rates/save", { values: { [r.key]: nv }, expected: { [r.key]: r.value }, note: "Instances & events: " + d.name });
        GW.writeDone(res, r.label + " = " + nv); r.value = nv;
      } catch (err) { await GW.writeError(err); }
      finally { save.disabled = false; }
    } }, "Save");
    const def = r.default != null && Number(r.default) !== shown ? " (default " + Number(r.default) + ")" : "";
    return h("div", { class: "gw-hubi-rate", "data-help": (r.description || r.label) + "\nLimits: " + Number(r.min) + " to " + Number(r.max) + (unit ? " " + unit : "") },
      h("span", null, r.label, h("span", { class: "gw-hubi-badge" }, def)), h("span", null, input, " ", unit), save);
  }
})();
