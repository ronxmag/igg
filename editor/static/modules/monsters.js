/* static/modules/monsters.js - Monster progression. Backend: modules/monsters.py (+ modules/_monster_stats.py).

   Two views on one screen:
   * Stats (the admin B5, 8 Dec 2026): every monster type's ACTUAL numbers on every map (HP, attack, defence, ratings, EXP per
     kill), as the game server works them out (GM per-map values, spawn edits, switches and curves included). A chart
     (maps in the game's order along the bottom, the chosen stat up the side, one dot per monster type and a line per
     rank) above a sortable table; click a dot, a row or a map to see the details on the right.
   * Levels & loot: the level chart of every map (wave 4 D items 1 and 4), unchanged. */
(function () {
  "use strict";
  const GW = window.GW, h = GW.h;
  const NS = "http://www.w3.org/2000/svg";
  const svg = (tag, a) => { const e = document.createElementNS(NS, tag); for (const k in a || {}) e.setAttribute(k, a[k]); return e; };
  const RANK = { normal: "Normal", elite: "Elite", boss: "Boss" };
  const fmt = n => (n === null || n === undefined || n === "" ? "-" : Number(n).toLocaleString());
  const STATS = [
    ["hp", "HP", true], ["attack", "Attack", false], ["physical_defense", "Physical defence", false], ["magic_defense", "Magic defence", false],
    ["hit", "Hit", false], ["dodge", "Dodge", false], ["critical", "Crit", false], ["critical_resistance", "Crit resistance", false],
    ["exp", "EXP per kill", true], ["level", "Level", false]];
  const COLS = [
    ["map_name", "Map"], ["name", "Monster"], ["rank", "Rank"], ["level", "Lv", 1], ["count", "Spawns", 1], ["hp", "HP", 1],
    ["physical_attack", "P.Att", 1], ["magic_attack", "M.Att", 1], ["physical_defense", "P.Def", 1], ["magic_defense", "M.Def", 1],
    ["hit", "Hit", 1], ["dodge", "Dodge", 1], ["critical", "Crit", 1], ["critical_resistance", "Crit res", 1],
    ["exp", "EXP", 1], ["talent", "Talent", 1], ["pet_exp", "Pet EXP", 1]];
  const FIELD_SOURCE = { hp: "monster_spawn_definitions", level: "monster_spawn_definitions" };
  const attackOf = r => (r.magic ? r.magic_attack : r.physical_attack);
  const val = (r, k) => (k === "attack" ? attackOf(r) : r[k]);
  const KEEP = { view: "stats", stat: "hp", section: "regular", map: null, ranks: { normal: true, elite: true, boss: true }, pets: false, q: "", log: true, sort: null };

  function needLabel() {
    if (GW.monsterLabel) return Promise.resolve();
    return new Promise(res => { const s = document.createElement("script"); s.src = "/static/shared/monster_label.js"; s.onload = res; s.onerror = res; document.head.append(s); });
  }
  function chip(a) { return a ? GW.appliesChip(a.chip, a.chip_text) : null; }

  GW.module("monsters", {
    async mount(el, ctx) {
      await needLabel();
      this.el = el; this.ctx = ctx;
      const viewBar = h("div", { class: "gw-mp-views", role: "tablist" },
        [["stats", "Stats by map"], ["levels", "Levels & loot"]].map(([k, t]) => h("button", { type: "button", role: "tab", class: "gw-tabx" + (KEEP.view === k ? " on" : ""),
          "aria-selected": KEEP.view === k ? "true" : "false", onclick: () => { KEEP.view = k; this.mount2(); } }, t)));
      this.body = h("div", { class: "gw-mp-body" });
      el.append(viewBar, this.body);
      this.viewBar = viewBar;
      await this.mount2();
    },
    async mount2() {
      for (const b of this.viewBar.children) { const on = b.textContent.startsWith(KEEP.view === "stats" ? "Stats" : "Levels"); b.classList.toggle("on", on); b.setAttribute("aria-selected", on ? "true" : "false"); }
      GW.clear(this.body);
      if (KEEP.view === "levels") return levelsView(this.body, this.ctx);
      this.body.append(h("p", { class: "gw-dim" }, "Loading every map's monsters (the first time takes a few seconds) ..."));
      try { this.S = await this.ctx.api("stats"); } catch (e) { GW.clear(this.body).append(h("p", { class: "tt-bad" }, e.message)); return; }
      GW.clear(this.body);
      statsView(this.body, this.S, this.ctx, () => this.reload());
    },
    async reload() { this.S = await this.ctx.api("stats?fresh=1"); GW.clear(this.body); statsView(this.body, this.S, this.ctx, () => this.reload()); },
  });

  // ====================================================================================================== stats view
  function statsView(root, D, ctx, reload) {
    const maps = new Map(D.maps.map(m => [m.id, m]));
    for (const r of D.rows) { const m = maps.get(r.map) || {}; r.map_name = m.name || ("map " + r.map); r.section = m.section; r.index = m.index; }
    const sections = [];
    for (const m of D.maps) if (!sections.some(s => s.id === m.section)) sections.push({ id: m.section, title: m.section_title });
    if (!sections.some(s => s.id === KEEP.section)) KEEP.section = sections.length ? sections[0].id : "regular";
    let selected = null;

    const statSel = h("select", { "aria-label": "Stat to chart", onchange: e => { KEEP.stat = e.target.value; KEEP.log = STATS.find(s => s[0] === KEEP.stat)[2]; logBox.checked = KEEP.log; draw(); } },
      STATS.map(([k, t]) => h("option", { value: k, selected: k === KEEP.stat ? "" : null }, t)));
    const secTabs = h("span", { class: "gw-mp-secs" }, sections.map(s => h("button", { type: "button", class: "gw-btnx small", "data-s": s.id,
      onclick: () => { KEEP.section = s.id; KEEP.map = null; draw(); } }, s.title)));
    const rankBox = h("span", { class: "gw-mp-ranks" }, Object.keys(RANK).map(r => h("label", { class: "gw-mp-rk " + r }, h("input", { type: "checkbox", checked: KEEP.ranks[r] || null,
      onchange: e => { KEEP.ranks[r] = e.target.checked; draw(); } }), " " + RANK[r])),
      h("label", { "data-help": "Pets and companions on the maps (their EXP has no rank step)." }, h("input", { type: "checkbox", checked: KEEP.pets || null, onchange: e => { KEEP.pets = e.target.checked; draw(); } }), " pets"));
    const logBox = h("input", { type: "checkbox", checked: KEEP.log || null, onchange: e => { KEEP.log = e.target.checked; draw(); } });
    const search = h("input", { type: "search", placeholder: "Find a monster (name or ID)", value: KEEP.q, "aria-label": "Find a monster", oninput: e => { KEEP.q = e.target.value.trim().toLowerCase(); draw(); } });
    const chart = h("div", { class: "gw-mp-chart2" });
    const table = h("div", { class: "gw-mp-tbl" });
    const card = h("aside", { class: "gw-mp-card2", "aria-live": "polite" });
    const mapChip = h("span", { class: "gw-mp-mapchip" });
    root.append(
      h("div", { class: "gw-mp-bar" }, secTabs, h("label", null, "Chart ", statSel), h("label", { "data-help": "A log scale shows Lv1 and Lv200 monsters on one chart (HP and EXP grow a thousand times)." }, logBox, " log scale"),
        rankBox, search, mapChip,
        h("button", { class: "gw-btnx small", type: "button", "data-help": "Read every map again now (the page keeps a copy until the monster tables or rates change).", onclick: reload }, "Refresh")),
      h("div", { class: "gw-mp-grid" }, h("div", { class: "gw-mp-left" }, chart, table), card));

    function visible(r) {
      if (r.section !== KEEP.section) return false;
      if (r.pet ? !KEEP.pets : !KEEP.ranks[r.rank]) return false;
      return !KEEP.q || (r.name + " " + r.template).toLowerCase().includes(KEEP.q);
    }
    function draw() {
      for (const b of secTabs.children) b.classList.toggle("on", b.getAttribute("data-s") === KEEP.section);
      const rows = D.rows.filter(visible);
      drawChart(rows); drawTable(rows.filter(r => KEEP.map === null || r.map === KEEP.map)); drawMapChip();
      if (!selected) showCard(null);
    }
    function drawMapChip() {
      GW.clear(mapChip);
      if (KEEP.map !== null) mapChip.append(h("span", { class: "gw-chip" }, (maps.get(KEEP.map) || {}).name || KEEP.map, " ",
        h("button", { type: "button", class: "gw-linkbtn", "aria-label": "Show every map", onclick: () => { KEEP.map = null; draw(); } }, "×")));
    }

    // ---------------------------------------------------------------- chart
    function drawChart(rows) {
      GW.clear(chart);
      const ms = D.maps.filter(m => m.section === KEEP.section);
      if (!ms.length) { chart.append(h("p", { class: "gw-dim" }, "No maps in this section.")); return; }
      const stat = KEEP.stat, pts = rows.map(r => ({ r, v: val(r, stat) })).filter(p => p.v !== null && p.v !== undefined && (!KEEP.log || p.v > 0));
      const W = 960, H = 300, L = 62, R = 12, T = 12, B = 78;
      const vs = pts.map(p => p.v);
      let lo = vs.length ? Math.min(...vs) : 1, hi = vs.length ? Math.max(...vs) : 10;
      if (KEEP.log) { lo = Math.pow(10, Math.floor(Math.log10(Math.max(1, lo)))); hi = Math.pow(10, Math.ceil(Math.log10(Math.max(hi, lo * 10)))); }
      else { lo = 0; hi = hi > 0 ? hi * 1.05 : 1; }
      const col = W - L - R, step = col / ms.length;
      const xi = new Map(ms.map((m, i) => [m.id, L + step * (i + 0.5)]));
      const Y = v => T + (H - T - B) * (1 - (KEEP.log ? (Math.log10(v) - Math.log10(lo)) / (Math.log10(hi) - Math.log10(lo)) : (v - lo) / (hi - lo)));
      const s = svg("svg", { viewBox: "0 0 " + W + " " + H, class: "gw-mp-svg2", role: "img", "aria-label": (STATS.find(x => x[0] === stat) || [0, stat])[1] + " by map" });
      // grid + y labels
      const ticks = [];
      if (KEEP.log) for (let v = lo; v <= hi * 1.0001; v *= 10) ticks.push(v);
      else for (let i = 0; i <= 4; i++) ticks.push(lo + (hi - lo) * i / 4);
      for (const v of ticks) {
        s.append(svg("line", { x1: L, x2: W - R, y1: Y(v), y2: Y(v), class: "grid" }));
        const t = svg("text", { x: L - 6, y: Y(v) + 4, class: "lbl", "text-anchor": "end" }); t.textContent = v >= 1e6 ? (v / 1e6) + "M" : v >= 1e4 ? (v / 1e3) + "k" : Math.round(v).toLocaleString(); s.append(t);
      }
      // map columns (click = only that map)
      ms.forEach((m, i) => {
        const x0 = L + step * i, on = KEEP.map === m.id;
        const band = svg("rect", { x: x0 + 1, y: T, width: step - 2, height: H - T - B, class: "mapcol" + (on ? " on" : "") + (i % 2 ? " odd" : ""), tabindex: 0, role: "button",
          "aria-label": m.name + ": show only this map" });
        const tt = svg("title"); tt.textContent = m.name + " (map " + m.id + ") · Lv " + m.level_min + "-" + m.level_max + " (median " + m.level_median + ") · " + m.types + " monster types" + (D.scenario[m.kind] ? "\n" + D.scenario[m.kind] : ""); band.append(tt);
        const pick = () => { KEEP.map = on ? null : m.id; draw(); };
        band.addEventListener("click", pick); band.addEventListener("keydown", e => { if (e.key === "Enter") pick(); });
        s.append(band);
        const t = svg("text", { x: xi.get(m.id), y: H - B + 12, class: "mapname" + (on ? " on" : "") + (m.kind !== "spawns" ? " code" : ""), transform: "rotate(-35 " + xi.get(m.id) + " " + (H - B + 12) + ")", "text-anchor": "end" });
        t.textContent = (m.kind !== "spawns" ? "* " : "") + (m.name.length > 22 ? m.name.slice(0, 21) + "…" : m.name); s.append(t);
        const lv = svg("text", { x: xi.get(m.id), y: T + 10, class: "lv", "text-anchor": "middle" }); lv.textContent = "Lv" + m.level_median; s.append(lv);
      });
      // rank median lines (spawn-row maps only: the code-built maps are one scenario, not the trend)
      for (const rank of ["normal", "elite", "boss"]) {
        if (!KEEP.ranks[rank]) continue;
        const line = [];
        for (const m of ms) {
          if (m.kind !== "spawns") continue;
          const v = pts.filter(p => p.r.map === m.id && p.r.rank === rank && !p.r.pet).map(p => p.v).sort((a, b) => a - b);
          if (v.length) line.push([xi.get(m.id), Y(v[Math.floor(v.length / 2)])]);
        }
        if (line.length > 1) s.append(svg("polyline", { points: line.map(p => p.join(",")).join(" "), class: "trend " + rank }));
      }
      // dots
      const maxN = Math.max(1, ...pts.map(p => p.r.count));
      for (const p of pts) {
        const r = p.r, x = xi.get(r.map); if (x === undefined) continue;
        const jitter = ((hash(r.template) % 1000) / 1000 - 0.5) * step * 0.6;
        const rad = 2.5 + 3.5 * Math.sqrt(r.count / maxN) + (r.rank === "boss" ? 2 : 0);
        const fixed = Object.keys(r.fixed || {}).length > 0;
        const c = svg("circle", { cx: x + jitter, cy: Y(p.v), r: rad, tabindex: 0, class: "dot " + (r.pet ? "pet" : r.rank) + (fixed ? " fixed" : "") + (selected === r ? " sel" : "") });
        const ti = svg("title"); ti.textContent = r.name + " (" + r.template + ")\n" + r.map_name + " · Lv" + r.level + " · " + RANK[r.rank] + (r.pet ? " pet" : "") + " · " + r.count + " spawn" + (r.count === 1 ? "" : "s") +
          "\n" + (STATS.find(x => x[0] === stat) || [0, stat])[1] + ": " + fmt(p.v) + (fixed ? "\nSet by a GM row (purple ring)" : ""); c.append(ti);
        const pick = () => { selected = r; showCard(r); drawChart(rows); markRow(); };
        c.addEventListener("click", pick); c.addEventListener("keydown", e => { if (e.key === "Enter") pick(); });
        s.append(c);
      }
      chart.append(s, h("div", { class: "gw-dim gw-mp-legend" }, "Dot = one monster type at one level (size = how many spawn). Lines = the median of each rank per map. Purple ring = a value set by a GM row. * = a map whose monsters the server builds in code (one example shown). Click a map's column to list only that map."));
    }

    // ---------------------------------------------------------------- table
    let tbody = null;
    function drawTable(rows) {
      GW.clear(table);
      const s = KEEP.sort;
      if (s) rows = rows.slice().sort((a, b) => { const x = a[s.key], y = b[s.key]; const c = typeof x === "number" || typeof y === "number" ? (x ?? -1) - (y ?? -1) : String(x ?? "").localeCompare(String(y ?? "")); return s.dir * c; });
      else rows = rows.slice().sort((a, b) => a.index - b.index || a.level - b.level || a.name.localeCompare(b.name));
      const head = h("tr", null, COLS.map(([k, t, num]) => h("th", { class: num ? "num" : null, "aria-sort": s && s.key === k ? (s.dir > 0 ? "ascending" : "descending") : null,
        onclick: () => { KEEP.sort = { key: k, dir: s && s.key === k ? -s.dir : (num ? -1 : 1) }; drawTable(rows); } }, t, s && s.key === k ? (s.dir > 0 ? " ▲" : " ▼") : "")));
      tbody = h("tbody");
      for (const r of rows.slice(0, 1500)) {
        const tr = h("tr", { tabindex: 0, class: (r.pet ? "pet" : r.rank), onclick: () => { selected = r; showCard(r); markRow(); drawChart(D.rows.filter(visible)); },
          onkeydown: e => { if (e.key === "Enter") tr.click(); } },
          COLS.map(([k, , num]) => {
            const fixed = r.fixed && r.fixed[k], curved = (r.curved || []).includes(k);
            return h("td", { class: (num ? "num" : "") + (fixed ? " fixed" : "") + (curved ? " curved" : ""), title: fixed ? "Set by " + fixed.replace(/^set by /, "") : curved ? "Changed by this map's curve" : null },
              k === "rank" ? (r.pet ? "pet" : RANK[r.rank]) : k === "level" && r.level_shown ? r.level + " (" + r.level_shown + ")" : num ? fmt(r[k]) : (r[k] ?? ""));
          }));
        tr._row = r; tbody.append(tr);
      }
      table.append(h("div", { class: "gw-mp-tscroll" }, h("table", { class: "gw-mp-table" }, h("thead", null, head), tbody)),
        h("div", { class: "gw-dim gw-mp-tcount" }, rows.length + " rows" + (rows.length > 1500 ? " (first 1,500 shown)" : "") + " · purple = set by a GM row, blue = moved by a curve · click a heading to sort"));
      markRow();
    }
    function markRow() { if (tbody) for (const tr of tbody.children) tr.classList.toggle("on", tr._row === selected); }

    // ---------------------------------------------------------------- card
    function showCard(r) {
      GW.clear(card);
      if (!r) {
        card.append(h("h3", null, "What sets these numbers"),
          h("p", { class: "gw-dim" }, "Click a dot, a row or a map. Every value is what the game server uses today, per kill with no boosts."),
          h("ul", { class: "gw-mp-src" }, [
            ["Level and base HP", "monster_spawn_definitions"], ["GM spawns", "gm_monster_spawns"], ["GM spawn edits", "gm_monster_spawn_edits"],
            ["GM values per map", "gm_monster_attributes"], ["Curves", "monster_curves"], ["Everything else: level formula", "formula"],
            ["EXP table", "exp_table"], ["Elite / boss EXP step", "monster.exp_rank_multiplier"], ["EXP rate (x" + D.rates["exp.monster"] + ")", "exp.monster"],
            ["Talent EXP rate (x" + D.rates["tp.monster"] + ")", "tp.monster"], ["Pet EXP rate (x" + D.rates["pet.exp_monster"] + ")", "pet.exp_monster"]].map(([t, k]) =>
            h("li", null, h("span", null, t), " ", chip(D.applies[k])))),
          h("p", { class: "gw-dim" }, "Source: " + D.catalogue + ". Read " + D.built + "."),
          Object.keys(D.errors || {}).length ? h("p", { class: "tt-bad" }, "Not read: " + Object.entries(D.errors).map(([m, e]) => "map " + m + " (" + e + ")").join("; ")) : null);
        return;
      }
      const sameType = D.rows.filter(x => x.template === r.template && x !== r).sort((a, b) => a.index - b.index || a.level - b.level);
      const mm = maps.get(r.map) || {};
      // when a change to this value reaches the game (B10 catalogue): the layer that sets it today
      const layerOf = k => {
        const kind = (r.fixed_kind || {})[k];
        if (kind === "step") return D.applies[k.endsWith("attack") && /25/.test(r.fixed[k] || "") ? "monster.attack_w25_world_bosses" : "monster.attack_w23_new_maps"];
        if (kind === "suggested") return D.applies["monster.attack_suggested_low_level"];
        if (kind === "tuned") return D.applies.monster_combat_balance;
        if (kind === "hand") return D.applies.gm_monster_spawn_edits;
        if (kind === "generated") return { chip: "after_restart", chip_text: "GM row: live or after restart" };
        if ((r.curved || []).includes(k)) return D.applies.monster_curves;
        if (k === "hp") return r.kind === "medusa" ? D.applies.medusa_monster_rules : r.kind === "spawns" ? (r.gm_spawn ? D.applies.gm_monster_spawns : D.applies.monster_spawn_definitions) : D.applies.formula;
        return D.applies.formula;
      };
      const kv = (label, k, source) => {
        const v = k === "attack" ? attackOf(r) : r[k];
        const fixed = r.fixed && r.fixed[k];
        return h("tr", null, h("th", null, label), h("td", { class: "num" }, fmt(v)),
          h("td", { class: "gw-dim" }, fixed ? fixed : (r.curved || []).includes(k) ? "this map's curve" : source || "", " ", chip(layerOf(k))));
      };
      card.append(
        h("div", { class: "gw-mp-cardhead" }, GW.monsterLabel ? GW.monsterLabel(r.template, { name: r.name, map: r.map }) : h("b", null, r.name)),
        h("div", { class: "gw-dim" }, r.template + " · " + (r.pet ? "pet" : RANK[r.rank]) + (r.magic ? " · magic attacker" : "") + (r.passive ? " · passive" : "") + (r.gm_spawn ? " · GM-added spawn" : "")),
        h("p", null, h("b", null, r.map_name), " · Lv " + r.level + (r.level_shown ? " (shows Lv " + r.level_shown + ": a GM value; EXP follows the spawn's Lv " + r.level + ")" : "") + " · " + r.count + " spawn" + (r.count === 1 ? "" : "s") + (r.difficulty ? " · " + r.difficulty : "")),
        mm.kind && mm.kind !== "spawns" ? h("p", { class: "gw-dim" }, D.scenario[mm.kind] || "") : null,
        r.note ? h("p", { class: "gw-dim" }, r.note) : null,
        h("table", { class: "gw-mp-kv" }, h("tbody", null,
          kv("HP", "hp", r.kind === "spawns" ? "the spawn's own HP" : ""), kv("Physical attack", "physical_attack", "level formula"), kv("Magic attack", "magic_attack", "level formula"),
          kv("Physical defence", "physical_defense", "level formula"), kv("Magic defence", "magic_defense", "level formula"),
          kv("Hit", "hit", "level formula"), kv("Dodge", "dodge", "level formula"), kv("Crit", "critical", "level formula"), kv("Crit resistance", "critical_resistance", "level formula"),
          r.damage_pct !== undefined ? h("tr", null, h("th", null, "Damage"), h("td", { class: "num" }, r.damage_pct + "%"), h("td", { class: "gw-dim" }, "of every hit")) : null,
          h("tr", null, h("th", null, "EXP per kill"), h("td", { class: "num" }, fmt(r.exp)), h("td", { class: "gw-dim" }, fmt(r.exp_stock) + (r.exp_step > 1 ? " x" + r.exp_step + " (" + RANK[r.rank] + ")" : "") + " x" + D.rates["exp.monster"] + " rate ", chip(D.applies["exp.monster"]))),
          h("tr", null, h("th", null, "Talent EXP"), h("td", { class: "num" }, fmt(r.talent)), h("td", { class: "gw-dim" }, "10 x" + D.rates["tp.monster"] + " rate ", chip(D.applies["tp.monster"]))),
          h("tr", null, h("th", null, "Pet EXP"), h("td", { class: "num" }, fmt(r.pet_exp)), h("td", { class: "gw-dim" }, fmt(r.exp_stock) + " x" + D.rates["pet.exp_monster"] + " rate ", chip(D.applies["pet.exp_monster"]))))),
        h("p", { class: "gw-dim gw-mp-foot" }, "EXP: one solo kill by a character inside the level-gap rule, no boosts (EXP potions, VIP, party share, the world-boss camp bonus) and no instance completion rewards (Bay under Attack pays its own)." +
          (r.kind !== "spawns" ? " On this map the server builds the monsters in code: the EXP uses the same table, an estimate." : "") + " The EXP table itself is in the server code " , chip(D.applies.exp_table)),
        sameType.length ? h("div", null, h("h4", null, "The same monster elsewhere"),
          h("table", { class: "gw-mp-kv" }, h("tbody", null, sameType.slice(0, 12).map(x => h("tr", { class: "link", onclick: () => { selected = x; if (x.section !== KEEP.section) { KEEP.section = x.section; } KEEP.map = null; draw(); showCard(x); markRow(); } },
            h("td", null, x.map_name), h("td", { class: "num" }, "Lv" + x.level), h("td", { class: "num" }, fmt(x.hp) + " HP"), h("td", { class: "num" }, fmt(x.exp) + " EXP")))))) : null,
        h("p", { class: "gw-mp-links" },
          h("a", { class: "gw-btnx small", href: "#/curves", "data-help": "Pick this map there to change its curve or hand-edit these monsters." }, "Change: Monster stats & curve"),
          h("a", { class: "gw-btnx small", href: "#/hub?map=" + r.map }, "See on the map"),
          h("a", { class: "gw-btnx small", href: "#/world" }, "GM monsters")));
    }
    draw();
  }

  function hash(s) { let x = 0; for (let i = 0; i < s.length; i++) x = (x * 31 + s.charCodeAt(i)) | 0; return Math.abs(x); }

  // ====================================================================================================== levels view
  async function levelsView(el, ctx) {
    const D = await ctx.api("progression");
    let section = "all", q = "", ranks = new Set(["normal", "elite", "boss"]), noLoot = false;
    const card = h("div", { class: "gw-mp-card" });
    const chart = h("div", { class: "gw-mp-chart" });
    const tabs = h("div", { class: "gw-mp-tabs", role: "tablist" });
    const search = h("input", { type: "search", placeholder: "Find a monster (name or ID)", "aria-label": "Find a monster", oninput: e => { q = e.target.value.trim().toLowerCase(); draw(); } });
    const rankBox = h("span", { class: "gw-mp-ranks" }, Object.keys(RANK).map(r => h("label", null,
      h("input", { type: "checkbox", checked: true, onchange: e => { if (e.target.checked) ranks.add(r); else ranks.delete(r); draw(); } }), " " + RANK[r])));
    const lootBox = h("label", { "data-help": "Show only monsters whose kills drop nothing (no loot table for that template or template@map)." },
      h("input", { type: "checkbox", onchange: e => { noLoot = e.target.checked; draw(); } }), " no loot table only");
    el.append(
      h("p", { class: "gw-dim" }, "Every monster that spawns, by section and map, on the level axis. Regular maps are ordered by their median level (the game's progression); instances and events are their own sections. Dot = a spawn level; big = elite, red = boss; hollow = no loot table; dashed = spawned in code (the map's typical level). Click a monster for details. " +
        (D.db ? "" : "The server database is not reachable: only the client catalogue is shown. ") + D.unspawned + " monster templates have no spawn and are not drawn."),
      tabs, h("div", { class: "gw-mp-bar" }, search, rankBox, lootBox), h("div", { class: "gw-mp-cols" }, chart, card));
    const all = [{ section: "all", title: "All sections" }].concat(D.groups);
    for (const g of all) tabs.append(h("button", { type: "button", role: "tab", class: "gw-btnx small", "data-s": g.section, onclick: () => { section = g.section; draw(); } },
      g.title + (g.maps ? " (" + g.maps.length + ")" : "")));
    showCard(null);

    function visible(mon) {
      if (!ranks.has(mon.rank)) return false;
      if (noLoot && mon.loot) return false;
      return !q || (mon.name + " " + mon.key).toLowerCase().includes(q);
    }
    function draw() {
      for (const b of tabs.children) b.classList.toggle("on", b.getAttribute("data-s") === section);
      GW.clear(chart);
      const groups = D.groups.filter(g => section === "all" || g.section === section);
      const rows = [];
      for (const g of groups) {
        const maps = g.maps.map(m => Object.assign({}, m, { monsters: m.monsters.filter(visible) })).filter(m => m.monsters.length);
        if (!maps.length) continue;
        rows.push({ head: g }); for (const m of maps) rows.push({ map: m });
      }
      if (!rows.length) { chart.append(h("p", { class: "gw-dim" }, "No monsters match.")); return; }
      const W = 900, left = 190, right = 16, rowH = 22, headH = 26, top = 26;
      let H = top + 8; for (const r of rows) H += r.head ? headH : rowH;
      const X = L => left + (Math.max(1, Math.min(200, L)) - 1) / 199 * (W - left - right);
      const s = svg("svg", { viewBox: "0 0 " + W + " " + H, class: "gw-mp-svg", role: "img", "aria-label": "Monster levels by map" });
      for (const L of [1, 20, 40, 60, 80, 100, 120, 140, 160, 180, 200]) {
        s.append(svg("line", { x1: X(L), x2: X(L), y1: top - 6, y2: H - 4, class: "grid" }));
        const t = svg("text", { x: X(L) - 8, y: 14, class: "lbl" }); t.textContent = "Lv" + L; s.append(t);
      }
      let y = top;
      for (const r of rows) {
        if (r.head) {
          const t = svg("text", { x: 4, y: y + 17, class: "sec" }); t.textContent = r.head.title; s.append(t);
          s.append(svg("line", { x1: 0, x2: W, y1: y + headH - 2, y2: y + headH - 2, class: "secline" }));
          y += headH; continue;
        }
        const m = r.map, cy = y + rowH / 2;
        const t = svg("text", { x: 8, y: cy + 4, class: "map" }); t.textContent = m.name + (m.level_min !== null ? " (" + m.level_min + (m.level_max !== m.level_min ? "-" + m.level_max : "") + ")" : "");
        const tt = svg("title"); tt.textContent = "Map " + m.id + " · " + m.monsters.length + " monster types" + (m.no_loot ? " · " + m.no_loot + " without a loot table" : ""); t.append(tt); s.append(t);
        if (m.level_min !== null) s.append(svg("line", { x1: X(m.level_min), x2: X(m.level_max), y1: cy, y2: cy, class: "band" }));
        for (const mon of m.monsters) {
          for (const L of mon.levels) {
            const c = svg("circle", { cx: X(L), cy: cy + (mon.rank === "boss" ? 0 : mon.rank === "elite" ? -3 : 3), r: mon.rank === "boss" ? 6 : mon.rank === "elite" ? 4.5 : 3,
              class: "mon " + mon.rank + (mon.loot ? "" : " noloot") + (mon.guessed ? " guessed" : ""), tabindex: 0 });
            const ti = svg("title"); ti.textContent = mon.name + " (" + mon.key + ") Lv" + (mon.guessed ? "~" : "") + L + " · " + RANK[mon.rank] + (mon.loot ? "" : " · no loot table") + (mon.guessed ? " · spawned in code: level is the map's typical level" : ""); c.append(ti);
            c.addEventListener("click", () => showCard(mon, m));
            c.addEventListener("keydown", e => { if (e.key === "Enter") showCard(mon, m); });
            s.append(c);
          }
        }
        y += rowH;
      }
      chart.append(s);
      const list = h("div", { class: "gw-mp-list" });
      for (const r of rows) {
        if (r.head) { list.append(h("h3", null, r.head.title)); continue; }
        list.append(h("h4", null, r.map.name + " ", h("span", { class: "gw-dim" }, "map " + r.map.id)),
          h("div", { class: "gw-mp-mons" }, r.map.monsters.map(mon => h("button", { type: "button", class: "gw-mp-mon " + mon.rank + (mon.loot ? "" : " noloot"), onclick: () => showCard(mon, r.map) },
            GW.monsterLabel ? GW.monsterLabel(mon.key, { name: mon.name, map: r.map.id, compact: true }) : mon.name,
            h("span", { class: "gw-dim" }, " Lv " + (mon.guessed ? "~" : "") + (mon.levels.length > 1 ? mon.levels[0] + "-" + mon.levels[mon.levels.length - 1] : mon.levels[0]))))));
      }
      chart.append(list);
    }
    function showCard(mon, map) {
      GW.clear(card);
      if (!mon) { card.append(h("p", { class: "gw-dim" }, "Click a monster.")); return; }
      const img = mon.thumb ? h("img", { src: mon.thumb, alt: "", class: "gw-mp-big" }) : h("div", { class: "gw-mp-big none" }, "no picture yet");
      card.append(...[img, h("h3", null, mon.name), h("div", { class: "gw-dim" }, mon.key),
        h("p", null, RANK[mon.rank] + " · " + map.name + " (" + map.section_title + ") · Lv " + (mon.guessed ? "~" : "") + mon.levels.join(", ") + (mon.guessed ? " (spawned in code; the map's typical level)" : "")),
        mon.tier !== mon.rank ? h("p", { class: "gw-tier-warning" }, "Drop/respawn tier pages treat it as " + mon.tier + " (its ID); the game data ranks it " + mon.rank + ".") : null,
        h("p", null, mon.loot ? "Has a loot table." : h("b", null, "No loot table: kills drop nothing (see server/tools/w4-drops for the generated tables).")),
        h("p", null, h("a", { href: "#/world", class: "gw-btnx small" }, "Loot and GM monsters (World)"))].filter(Boolean));
    }
    draw();
  }
})();
