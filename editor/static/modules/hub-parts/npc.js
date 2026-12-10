/* static/modules/hub-parts/npc.js - the Map hub's NPC part (B1 "click an NPC to see its dialogue, quests, shop and
   functions, and edit them there", B3 "every NPC function"). Backend: modules/_hub_npc.py.

   Registers:
     * drawer "npc": every function of the clicked NPC, one fold-out row each, with a chip saying how a change applies
       (Live / Server restart / Client publish / Code release) and a small editor where one exists. Edits call the
       existing routes of the NPC, quest, greeting and server-rates pages, so checks, change record and Undo stay there.
     * layer "gmnpcs": GM-placed NPCs (orange squares), clickable like the others.
     * table "npcs": every NPC on the map with its functions as columns (replaces the hub's plain NPC list).
*/
(function () {
  "use strict";
  const GW = window.GW, h = GW.h, HUB = window.GWHub;
  if (!HUB) return;

  // ------------------------------------------------------------------ styles (scoped; this part has no css file)
  if (!document.getElementById("gw-hubnpc-css")) {
    const st = document.createElement("style"); st.id = "gw-hubnpc-css";
    st.textContent = [
      ".gw-hubnpc .fn{border:1px solid #1d3a48;border-radius:3px;margin:4px 0;background:#0a1b24}",
      ".gw-hubnpc .fn>summary{cursor:pointer;padding:4px 6px;display:flex;gap:6px;align-items:center;list-style:none}",
      ".gw-hubnpc .fn>summary::-webkit-details-marker{display:none}",
      ".gw-hubnpc .fn>summary::before{content:'▸';color:#6bccfe;width:10px}",
      ".gw-hubnpc .fn[open]>summary::before{content:'▾'}",
      ".gw-hubnpc .fn>summary .nm{flex:1;color:#e6f6ff}",
      ".gw-hubnpc .fn .body{padding:4px 8px 8px}",
      ".gw-hubnpc .ap{font-size:11px;padding:0 5px;border-radius:8px;white-space:nowrap}",
      ".gw-hubnpc .ap.live{background:#123d22;color:#8ff0a8}.gw-hubnpc .ap.restart{background:#3d3212;color:#ffd36b}",
      ".gw-hubnpc .ap.client{background:#1f2a4a;color:#a8b8ff}.gw-hubnpc .ap.code{background:#3a1d1d;color:#ff9b9b}",
      ".gw-hubnpc .opts{margin:4px 0;padding-left:14px}.gw-hubnpc .opts li{margin:1px 0}",
      ".gw-hubnpc table{width:100%;border-collapse:collapse;font-size:12px}",
      ".gw-hubnpc td,.gw-hubnpc th{padding:2px 4px;border-bottom:1px solid #10262f;text-align:left}",
      ".gw-hubnpc td.num,.gw-hubnpc th.num{text-align:right}",
      ".gw-hubnpc input[type=number]{width:84px}.gw-hubnpc input.sm{width:60px}",
      ".gw-hubnpc .scroll{max-height:260px;overflow:auto}",
      ".gw-hubnpc textarea{width:100%;min-height:70px;box-sizing:border-box}",
      ".gw-hubnpc input.wide{width:100%;box-sizing:border-box}",
      ".gw-hubnpc .note{color:#8aa3b0;font-size:12px;margin:4px 0}",
      ".gw-hubnpc .warn{color:#ffd36b;font-size:12px;margin:4px 0}",
      ".gw-hubnpc .swr{display:flex;flex-wrap:wrap;gap:6px;align-items:center;padding:2px 0;border-bottom:1px solid #10262f}",
      ".gw-hubnpc .swr .lab{flex:1 1 100%}",
    ].join("\n");
    document.head.append(st);
  }

  const AP = {
    "Live": ["live", "Live: the running server picks it up within about 15 seconds."],
    "Server restart": ["restart", "Server restart: saved now, players see it after the next game server restart."],
    "Client publish": ["client", "Client publish: these words live in the game client; they reach players with the next client update."],
    "Code release": ["code", "Code release: which NPC does this is decided in the server's code; changing it needs a new server build."],
  };
  const chip = (a, help) => { const x = AP[a] || ["code", a]; return h("span", { class: "ap " + x[0], "data-help": help || x[1] }, a); };
  const RATE_LIVE = "Live: the running server reads server switches again within about 5 seconds.";
  const kv = (k, v) => v === null || v === undefined || v === "" ? null : h("div", { class: "kv" }, h("span", { class: "k" }, k), h("span", { class: "v" }, v));
  const link = (text, href, help) => h("a", { class: "gw-btnx small", href, "data-help": help || null }, text);
  const note = t => h("p", { class: "note" }, t);
  const words = t => (GW.text ? GW.text(String(t || "")) : String(t || ""));
  const num = v => (v === null || v === undefined || v === "" ? "" : Number(v).toLocaleString());
  const api = (mod, sub, body) => GW.api("/api/m/" + mod + "/" + sub, body);
  const MONEY = [["exp", "experience", "EXP"], ["tp", "talent_points", "TP"], ["silver", "silver", "Silver"], ["gold", "gold", "Gold"]];

  // ------------------------------------------------------------------ GM-placed NPCs on the map
  HUB.layer({ id: "gmnpcs", title: "GM NPCs", order: 41, on: true, help: "NPCs a GM placed on this map (battlefield quartermasters, return teleporters ...). Orange squares; click one to see what it does.",
    draw(c, v, d, st) {
      const L = d.layers && d.layers.npc_functions; if (!L || !L.gm) return;
      c.font = "10px Consolas, monospace";
      for (const n of L.gm) {
        const [x, y] = v.toS(n.x, n.z); c.fillStyle = n.enabled === false ? "#666" : "#ff9d3b"; c.fillRect(x - 3, y - 3, 6, 6); c.strokeStyle = "#3a1d00"; c.strokeRect(x - 3, y - 3, 6, 6);
        if (v.scale > 2.2) { c.strokeStyle = "#04121a"; c.lineWidth = 3; c.strokeText(n.name, x + 5, y + 3); c.fillStyle = "#ffd2a8"; c.fillText(n.name, x + 5, y + 3); }
        if (st.cur && st.cur.item === n) { c.strokeStyle = "#ffff00"; c.lineWidth = 2; c.strokeRect(x - 6, y - 6, 12, 12); }
      }
    },
    hit(v, d, sx, sy) {
      const L = d.layers && d.layers.npc_functions; if (!L || !L.gm) return null;
      let best = null, bd = 49; for (const n of L.gm) { const [x, y] = v.toS(n.x, n.z), dd = (x - sx) ** 2 + (y - sy) ** 2; if (dd < bd) { bd = dd; best = n; } }
      return best ? { kind: "npc", item: best, d2: bd - 30 } : null;
    } });

  // ------------------------------------------------------------------ table: every NPC with its functions
  HUB.rows({ id: "npcs", title: "NPC functions",
    columns: [{ key: "name", title: "NPC" }, { key: "has", title: "Has" }, { key: "shop", title: "Shop" }, { key: "teleport", title: "Teleports" },
      { key: "quests", title: "Quests give / take" }, { key: "functions", title: "Functions" }, { key: "switches", title: "Switches", num: true }, { key: "npc_key", title: "Key" }],
    rows(d) {
      const L = (d.layers && d.layers.npc_functions) || {}, by = L.by_key || {};
      const one = (n, gm) => {
        const f = by[n.npc_key] || {};
        const has = [f.shop && "shop", f.teleport && "teleport", f.quests && "quests", f.functions && "service", gm && "GM"].filter(Boolean).join(", ") || "greeting only";
        return { name: n.name || n.npc_key, has, shop: f.shop || "", teleport: f.teleport || "", quests: f.quests || "", functions: f.functions || "",
          switches: f.switches || 0, npc_key: n.npc_key, _kind: "npc", _item: n };
      };
      return d.npcs.map(n => one(n, false)).concat((L.gm || []).map(n => one(n, true)));
    } });

  // ------------------------------------------------------------------ drawer
  HUB.drawer({ kind: "npc", title: n => n.name || n.npc_key,
    render(n, hub) {
      const box = h("div", { class: "gw-hubnpc" },
        kv("Key", n.npc_key), kv("Where", "X " + Math.round(n.x) + "  Z " + Math.round(n.z)),
        n.gm ? kv("Placed by", "a GM (GM NPCs)") : null,
        kv("Safe zone", (hub.data.safe.npc_radius || 0) + " around it"));
      const list = h("div", null, h("p", { class: "gw-dim" }, "Reading what this NPC does ..."));
      box.append(list);
      load();
      return box;

      async function load() {
        let D;
        try { D = await hub.api("npc/detail?key=" + encodeURIComponent(n.npc_key) + "&map=" + hub.mid); }
        catch (e) { if (box.isConnected) GW.clear(list).append(h("div", { class: "tt-bad" }, e.message)); return; }
        if (!box.isConnected) return;             // the user clicked something else meanwhile
        GW.clear(list);
        if (!D.code_built) list.append(h("p", { class: "warn" }, "The list of code functions is missing from this editor, so only database functions show."));
        if (!D.connected) list.append(h("p", { class: "note", "data-help": "Shop lists and teleport buttons come from the running game server. On this copy there is none, so they show from the catalogue, read-only." }, "Game server not connected: shops and teleports are read-only here."));
        const sw = new Map((D.switches || []).map(s => [s.key, s]));
        for (const f of D.functions) list.append(fold(f, D, sw, hub));
        list.append(h("div", { class: "acts" },
          link("NPC page", "#/npcs?npc=" + encodeURIComponent(n.npc_key) + "&map=" + hub.mid, "The full NPC page: shops, teleporters, reusable items."),
          link("Greetings and option lines", "#/npc_dialogue?npc=" + encodeURIComponent(n.npc_key), "Every NPC's greeting and the words of its options."),
          n.gm ? link("GM NPCs", "#/world/gm?map=" + hub.mid, "Move, switch off or change GM-placed NPCs.") : null));
      }
    } });

  function fold(f, D, sw, hub) {
    const sub = [];
    if (f.only_while) sub.push(h("span", { class: "gw-dim", style: "font-size:11px" }, "(" + f.only_while + ")"));
    const det = h("details", { class: "fn" }, h("summary", null, h("span", { class: "nm" }, f.name), ...sub, chip(f.applies)));
    const body = h("div", { class: "body" });
    det.append(body);
    let built = false;
    det.addEventListener("toggle", () => { if (det.open && !built) { built = true; Promise.resolve().then(() => (EDIT[f.kind] || EDIT.other)(body, f, D, sw, hub)).catch(e => body.append(h("div", { class: "tt-bad" }, e.message))); } });
    return det;
  }

  function optionList(opts) {
    if (!opts || !opts.length) return null;
    return h("ul", { class: "opts" }, opts.map(o => h("li", null, o.label ? words(o.label) : h("span", { class: "gw-dim" }, "option " + o.sub + " (no words in the client)"))));
  }

  // The option lines' words: client text, kept as a draft that goes out with the next client update (NPC greetings
  // page routes menus / menus/draft). Only lines with one fixed text can be changed.
  function optionEditor(body, opts) {
    const keyed = (opts || []).filter(o => o.key && o.label);
    body.append(h("div", { class: "note" }, "Options ", chip("Client publish"), ":"));
    if (!keyed.length) { body.append(optionList(opts) || note("No options.")); return; }
    const edits = new Map(), inputs = [];
    const ul = h("ul", { class: "opts" });
    for (const o of opts) {
      if (!(o.key && o.label)) { ul.append(h("li", null, o.label ? words(o.label) : h("span", { class: "gw-dim" }, "option " + o.sub + " (no words in the client)"))); continue; }
      const shown = h("div", { "data-help": o.drafted ? "Changed in the draft; players see it after the next client update." : null }, words(o.label), o.drafted ? h("span", { class: "gw-dim" }, " (draft)") : null);
      const inp = h("input", { class: "wide", value: o.label, "aria-label": "Words of option " + o.sub, "data-help": "The words of this option, with the game's colour codes. Changed words go out with the next client update." });
      inp.addEventListener("input", () => { edits.set(o.key, inp.value); GW.clear(shown).append(words(inp.value)); });
      inputs.push(inp); ul.append(h("li", null, shown, inp));
    }
    const save = h("button", { class: "gw-btnx small", type: "button", onclick: async () => {
      if (!edits.size) { GW.status("Nothing changed", "ok"); return; }
      try {
        const m = await api("npc_dialogue", "menus");
        if (!m.available) { GW.status(m.error || "The option text list is missing", "err"); return; }
        const labels = Object.assign({}, (m.draft && m.draft.labels) || {}, Object.fromEntries(edits));
        await api("npc_dialogue", "menus/draft", { labels, version: m.draft_version });
        GW.status(edits.size + " option lines saved in the draft; players see them after the next client update", "ok"); edits.clear();
      } catch (e) { GW.writeError(e); }
    } }, "Save words");
    body.append(ul, h("div", { class: "acts" }, save));
  }

  // server_rates switches of a function, edited through the Server rates page's save route (live)
  function switches(body, keys, sw) {
    const rows = (keys || []).map(k => sw.get(k)).filter(Boolean);
    if (!rows.length) return;
    body.append(h("div", { class: "note" }, "Server switches:"));
    for (const r of rows) {
      const isFlag = Number(r.min) === 0 && Number(r.max) === 1 && Number(r.step) >= 1;
      const shown = Number(r.value);
      const inp = isFlag ? h("input", { type: "checkbox", checked: shown >= 1 || null, "aria-label": r.label })
        : h("input", { type: "number", value: shown, min: r.min, max: r.max, step: r.step, "aria-label": r.label });
      const save = h("button", { class: "gw-btnx small", type: "button", onclick: async () => {
        const v = isFlag ? (inp.checked ? 1 : 0) : Number(inp.value);
        if (!isFlag && (!isFinite(v) || v < Number(r.min) || v > Number(r.max))) { GW.status(r.label + ": " + r.min + " to " + r.max, "err"); return; }
        save.disabled = true;
        try { const out = await api("rates", "save", { values: { [r.key]: v }, expected: { [r.key]: Number(r.value) } }); GW.writeDone(out, r.label + " saved"); r.value = v; }
        catch (e) { GW.writeError(e); } finally { save.disabled = false; }
      } }, "Save");
      body.append(h("div", { class: "swr", "data-help": GW.helpText ? GW.helpText({ title: r.label, text: r.description || "", facts: ["Range: " + num(r.min) + " to " + num(r.max) + (r.unit ? " " + r.unit : "")] }) : r.label },
        h("span", { class: "lab" }, r.label), inp, save, chip(r.applies || "Live", (r.applies || "Live") === "Live" ? RATE_LIVE :
          "Client publish: the server reads it at once, but players need a newer game client to see this.")));
    }
  }

  const EDIT = {
    // ---- greeting: name + text, previewed and published through the NPC greetings page's routes (after a restart)
    greeting(body, f, D) {
      const t = f.text;
      if (!t) { body.append(note(f.note || "No greeting.")); return; }
      const name = h("input", { class: "wide", value: t.display_name, maxlength: 255, "aria-label": "Name above the greeting" });
      const text = h("textarea", { "aria-label": "Greeting text" }, t.description);
      const prev = h("div", { class: "note" }, words(t.description));
      text.addEventListener("input", () => { GW.clear(prev).append(words(text.value)); });
      const out = h("div");
      let plan = null, pub = null;
      const change = () => [{ npc_key: D.key, display_name: name.value, description: text.value }];
      const bPrev = h("button", { class: "gw-btnx small", type: "button", onclick: async () => {
        try {
          const ov = await api("npc_dialogue", "overview");
          if (ov.blocked || !ov.writable) { GW.clear(out).append(h("p", { class: "warn" }, ov.blocked || "Greetings cannot be published on this database.")); return; }
          pub = ov.publication;
          plan = await api("npc_dialogue", "preview", { expected: pub, changes: change() });
          GW.clear(out).append(h("p", { class: "note" }, "Ready: " + plan.changes.length + " greeting changes, applied after the next server restart."), bPub);
        } catch (e) { plan = null; GW.clear(out); GW.writeError(e); }
      } }, "Preview");
      const bPub = h("button", { class: "gw-btnx small", type: "button", onclick: async () => {
        if (!plan) return;
        if (!await GW.confirm({ title: "Publish this greeting?", message: "It changes after the next server restart. Greetings have no Undo: to go back, load an older version on the NPC greetings page and publish it again.", ok: "Publish" })) return;
        try { const r = await api("npc_dialogue", "publish", { expected: pub, changes: change(), token: plan.token }); GW.writeDone(r, "Greeting published; players see it after the next server restart"); plan = null; GW.clear(out); }
        catch (e) { plan = null; GW.clear(out); GW.writeError(e); }
      } }, "Publish");
      [name, text].forEach(x => x.addEventListener("input", () => { plan = null; GW.clear(out); }));
      body.append(h("label", null, "Name"), name, h("label", null, "Text"), text, h("div", { class: "note" }, "As the game shows it:"), prev,
        h("div", { class: "acts" }, bPrev), out);
    },

    // ---- a dialogue route (sealed): the page it opens and its option lines
    route(body, f) {
      body.append(note("The game opens this page when the NPC is clicked. Which page an NPC opens, and which options it has, is fixed in the published content."));
      optionEditor(body, f.options);
    },

    // ---- a scripted function or a capital service (code) with its switches
    scripted(body, f, D, sw) {
      if (f.only_while) body.append(h("p", { class: "warn" }, "Active " + f.only_while + "."));
      if (f.options && f.options.length) optionEditor(body, f.options);
      switches(body, f.switches, sw);
      body.append(note("Which NPC runs this, and its steps, are in the server's code."));
    },
    service(body, f, D, sw) {
      EDIT.scripted(body, f, D, sw);
      if (f.service === "Mall") body.append(note("The mall's stock (Athens, Sparta and the admin tab) is edited on the NPC page."),
        h("div", { class: "acts" }, link("Mall: Athens", "#/npcs?shop=MallAthens"), link("Mall: Sparta", "#/npcs?shop=MallSparta")));
    },
    other(body, f) { body.append(note(f.what || ""), note("Set in the server's code; there is no editor for it yet.")); },
    none(body, f) { body.append(note(f.note)); },
    gm_dialogue(body, f, D, sw, hub) { body.append(note("A GM dialogue tree (" + f.dialogue_key + "). Applies after a server restart."), h("div", { class: "acts" }, link("GM NPCs", "#/world/gm?map=" + hub.mid))); },

    // ---- shop: compact list editor through the NPC page's shop routes (needs the running server)
    async shop(body, f, D, sw) {
      await GW.catalog.load("item").catch(() => null);
      switches(body, f.switches, sw);
      const full = link("Open the full shop editor", "#/npcs?shop=" + encodeURIComponent(f.service), "Grid view, tabs, quality, grade and currency per row.");
      const src = f.override && f.override.length ? "edited" : "original";
      body.append(kv("List", src === "edited" ? f.override.length + " items (edited)" : "the original list"));
      if (!f.editable_here) {
        const rows = f.override && f.override.length ? f.override.map(r => ({ item: r.item_id, price: r.price })) : ((f.catalogue || {}).entries || []).map(r => ({ item: r.item, price: r.price, name: r.name }));
        if (rows.length) body.append(itemTable(rows, false));
        body.append(note(D.connected ? "This shop's list cannot be edited (the server does not offer it)." : "Connect the game server to edit this shop here."), h("div", { class: "acts" }, full));
        return;
      }
      let rows = (f.override && f.override.length ? f.override.map(r => ({ item: r.item_id, price: r.price, category: r.category, quality: r.quality, grade: r.grade, bound: r.bound, stack_marker: r.stack_marker }))
        : (f.compiled || []).map(r => ({ item: r.item, price: r.price, category: r.category, quality: r.quality || 1, grade: r.grade || 1, bound: r.bound || 0, stack_marker: Math.min(99, r.stack_marker || 1) })));
      const wrap = h("div");
      const redraw = () => GW.clear(wrap).append(itemTable(rows, true, () => redraw()));
      redraw();
      const add = h("button", { class: "gw-btnx small", type: "button", onclick: async () => {
        const id = await GW.pick("item", { title: "Add an item to " + f.name }); if (id === null || id === undefined) return;
        rows.push({ item: Number(id), price: 1, category: rows.length ? rows[rows.length - 1].category : 0, quality: 1, grade: 1, bound: 0, stack_marker: 1 }); redraw();
      } }, "Add item");
      const save = h("button", { class: "gw-btnx small", type: "button", onclick: async () => {
        try { const r = await api("npcs", "shop/save", { service: f.service, rows, version: f.version }); GW.writeDone(r, f.name + " saved");
          for (const w of r.warnings || []) GW.status(w, "warn"); f.version = (await api("hub", "npc/detail?key=" + encodeURIComponent(D.key) + (D.map !== null ? "&map=" + D.map : ""))).functions.find(x => x.kind === "shop" && x.service === f.service).version; }
        catch (e) { GW.writeError(e); }
      } }, "Save list");
      const reset = h("button", { class: "gw-btnx small", type: "button", onclick: async () => {
        if (!await GW.confirm({ title: "Back to the original list?", message: "The edited list of " + f.name + " is removed (Undo in the change log).", ok: "Reset" })) return;
        try { const r = await api("npcs", "shop/reset", { service: f.service, version: f.version }); GW.writeDone(r, f.name + " back to the original list"); }
        catch (e) { GW.writeError(e); }
      } }, "Reset");
      body.append(wrap, h("div", { class: "acts" }, add, save, src === "edited" ? reset : null, full));
    },

    // ---- teleports: compiled buttons, edits, and the live menu editor when the server offers it
    teleport(body, f, D, sw, hub) {
      const over = new Map((f.overrides || []).map(o => [o.sub_id, o]));
      if ((f.buttons || []).length) body.append(h("div", { class: "scroll" }, h("table", null, h("thead", null, h("tr", null, h("th", null, "Button"), h("th", null, "Goes to"), h("th", { class: "num" }, "Min level"))),
        h("tbody", null, (f.buttons || []).map(b => { const o = over.get(b.sub);
          return h("tr", null, h("td", null, b.name), h("td", null, o ? (o.target_name || "map " + o.target_map_id) + " (" + Math.round(o.pos_x) + ", " + Math.round(o.pos_z) + ") edited" : (b.target_name || "map " + b.target_map)),
            h("td", { class: "num" }, o ? o.minimum_level + " (edited)" : b.level)); })))));
      if ((f.menu_rows || []).length) body.append(note("Edited menu: " + f.menu_rows.length + " buttons (order, prices, hidden)."));
      if (f.menu_editable && D.connected && window.GWTeleMenu) {
        body.append(window.GWTeleMenu.panel({ ctx: { api: (s, b) => api("npcs", s, b) }, npc: D.key, maps: D.maps || [], pointPicker: null, onSaved: () => {} }));
      } else if (f.menu_editable && D.connected) {
        const holder = h("div", null, note("Loading the menu editor ..."));
        body.append(holder);
        const sc = document.createElement("script"); sc.src = "/static/modules/teleport-menu.js";
        sc.onload = () => { GW.clear(holder); if (window.GWTeleMenu) holder.append(window.GWTeleMenu.panel({ ctx: { api: (s, b) => api("npcs", s, b) }, npc: D.key, maps: D.maps || [], pointPicker: null, onSaved: () => {} })); };
        document.head.append(sc);
      } else {
        body.append(note(D.connected ? "This teleporter's buttons are fixed in the server's code; only the three world teleporters (Athens, Sparta, Mycenae) have an editable menu."
          : "Connect the game server to edit this menu here (order, prices, hidden buttons, new destinations)."));
      }
      body.append(h("div", { class: "acts" }, link("Teleporter page", "#/npcs?npc=" + encodeURIComponent(D.key) + (D.map !== null ? "&map=" + D.map : ""), "The NPC page with the full teleporter menu editor."),
        link("Levels and opening times", "#/gates", "Who may use each destination and when it is open.")));
    },

    // ---- quests: what each pays, edited through the quest reward routes (after a restart)
    quests(body, f) {
      const qs = f.quests || [];
      const tb = h("tbody");
      for (const q of qs) {
        const now = q.override || q.base || {};
        const ins = {};
        for (const [k] of MONEY) ins[k] = h("input", { type: "number", class: "sm", min: 0, value: now[k] ?? "", "aria-label": k, disabled: !q.editable || null });
        const save = h("button", { class: "gw-btnx small", type: "button", disabled: !q.editable || null, "data-help": "Save what this quest pays. Applies after a server restart.", onclick: async () => {
          try {
            const cur = await api("world", "quest/" + q.id);
            const values = {}; for (const [k, col] of MONEY) { const v = Number(ins[k].value || 0); if (!(v >= 0)) { GW.status("amounts must be 0 or more", "err"); return; } values[col] = v; }
            const slots = keepSlots(cur);
            const r = await api("world", "quest/save", { quest_id: q.id, version: cur.version, values, slots });
            GW.writeDone(r, "Quest " + q.id + " rewards saved"); q.override = { exp: values.experience, tp: values.talent_points, silver: values.silver, gold: values.gold };
          } catch (e) { GW.writeError(e); }
        } }, "Save");
        const reset = q.override ? h("button", { class: "gw-linkbtn", type: "button", "data-help": "Back to what the quest paid originally (its reward items stay as they are).", onclick: async () => {
          try {
            const cur = await api("world", "quest/" + q.id);
            const slots = keepSlots(cur);
            const r = await api("world", "quest/save", { quest_id: q.id, version: cur.version, values: null, slots });
            GW.writeDone(r, "Quest " + q.id + " pays its original amounts again"); q.override = null; const now = q.base || {}; for (const [k] of MONEY) ins[k].value = now[k] ?? ""; reset.remove();
          } catch (e) { GW.writeError(e); }
        } }, "↺") : null;
        tb.append(h("tr", null,
          h("td", { "data-help": (q.server ? "" : "The server does not offer this quest (client list only). ") + "Level " + (q.min ?? "?") + "-" + (q.max ?? "?") + (q.daily ? ", daily" : "") },
            (q.gives ? "▶" : "") + (q.takes ? "◀" : "") + " ", h("span", { class: q.server ? null : "gw-dim" }, q.title), q.override ? h("span", { class: "gw-dim" }, " (edited)") : null),
          ...MONEY.map(([k]) => h("td", { class: "num" }, ins[k])), h("td", null, save, reset)));
      }
      body.append(note("▶ gives, ◀ takes back. Grey = only in the client's list, the server does not offer it."),
        h("div", { class: "scroll" }, h("table", null, h("thead", null, h("tr", null, h("th", null, "Quest"), ...MONEY.map(([, , t]) => h("th", { class: "num" }, t)), h("th"))), tb)),
        h("div", { class: "acts" }, link("All quest rewards", "#/quest_rewards", "Every quest with what it pays, items and titles.")));
    },
  };

  // the quest's reward item rows as quest/save takes them, unchanged (append attributes from attribute1..5)
  function keepSlots(cur) {
    return (cur.slots || []).map(s => ({ item_id: s.item_id, item_quality: s.item_quality, item_grade: s.item_grade,
      attributes: [1, 2, 3, 4, 5].filter(i => s["attribute" + i] !== null && s["attribute" + i] !== undefined).map(i => ({ id: s["attribute" + i], level: s["attribute_level" + i] })) }));
  }

  function itemTable(rows, editable, redraw) {
    const tb = h("tbody");
    rows.forEach((r, i) => {
      const row = GW.catalog.loadedRow ? GW.catalog.loadedRow("item", r.item) : null;
      const nm = h("span", { "data-tip-type": "item", "data-tip-id": r.item }, (row && row.name) || r.name || ("item " + r.item));
      const price = editable ? h("input", { type: "number", min: 1, value: r.price, "aria-label": "price", oninput: ev => { r.price = Number(ev.target.value); } }) : num(r.price);
      const del = editable ? h("button", { class: "gw-linkbtn", type: "button", "aria-label": "Remove", onclick: () => { rows.splice(i, 1); redraw(); } }, "✕") : null;
      tb.append(h("tr", null, h("td", null, nm), h("td", { class: "num" }, price), editable ? h("td", null, del) : null));
    });
    return h("div", { class: "scroll" }, h("table", null, h("thead", null, h("tr", null, h("th", null, "Item"), h("th", { class: "num" }, "Price"), editable ? h("th") : null)), tb));
  }
})();
