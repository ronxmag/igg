/* static/modules/curves.js - Monster stats & curve (monster workbench, MONSTERS-SPEC.md step 2). One map at a time: its monsters
   by level, a curve per stat (HP / attack / defence / ratings) and per group (all, normal / elite / boss, Wonderland islands),
   saved as public.monster_curves, which the game server applies itself within seconds. Backend: modules/curves.py; the
   maths below is a copy of modules/_monster_curve_math.py (the server's own rounding), used to redraw while dragging; the
   preview before a save comes from the backend. */
(function () {
  "use strict";
  const GW = window.GW, h = GW.h;
  const NS = "http://www.w3.org/2000/svg";
  const svg = (tag, a) => { const e = document.createElementNS(NS, tag); for (const k in a || {}) e.setAttribute(k, a[k]); return e; };
  const STAT_TEXT = { hp: "HP", attack: "Attack", defence: "Defence", ratings: "Hit, dodge and crit" };
  const STAT_HELP = { hp: "Health.", attack: "Physical and magic attack.",
    defence: "Physical and magic defence.", ratings: "Hit, dodge, critical and critical resistance." };
  const GROUP_TEXT = g => ({ all: "All monsters", normal: "Normals", elite: "Elites", boss: "Bosses" })[g] || (g.startsWith("island") ? "Island " + g.slice(6) : g);
  const COLS = { attack: ["physical_attack", "magic_attack"], defence: ["physical_defense", "magic_defense"],
    ratings: ["hit", "dodge", "critical", "critical_resistance"] };
  const SHOW = { attack: "physical_attack", defence: "physical_defense", ratings: "hit" };
  const UINT_MAX = 4294967295, INT_MAX = 2147483647;
  const plural = (n, one, many) => GW.fmt(n) + " " + (n === 1 ? one : many);

  // ---- the server's maths (modules/_monster_curve_math.py)
  const r4even = v => { const s = v * 10000, f = Math.floor(s), d = s - f; const n = Math.abs(d - 0.5) < 1e-9 ? (f % 2 ? f + 1 : f) : Math.round(s); return n / 10000; };
  function at(points, L) {
    if (!points || !points.length) return 100;
    const p = points.slice().sort((a, b) => a[0] - b[0]);
    if (L <= p[0][0]) return p[0][1];
    if (L >= p[p.length - 1][0]) return p[p.length - 1][1];
    for (let i = 1; i < p.length; i++) { if (L > p[i][0]) continue; const [l0, v0] = p[i - 1], [l1, v1] = p[i]; return l1 === l0 ? v1 : r4even(v0 + (v1 - v0) * (L - l0) / (l1 - l0)); }
    return p[p.length - 1][1];
  }
  function pct(curves, group, stat, L) {
    if (group && group !== "all" && curves[group] && curves[group][stat]) return at(curves[group][stat], L);
    if (curves.all && curves.all[stat]) return at(curves.all[stat], L);
    return 100;
  }
  function scale(v, p, max) {
    if (p === 100 || v <= 0) return v;
    const x = v * p / 100, r = x >= 0 ? Math.floor(x + 0.5) : -Math.floor(-x + 0.5);
    return Math.max(1, Math.min(max || INT_MAX, r));
  }
  const groupOf = d => d.group || d.rank;
  // one short name per origin of a monster's own value, used by the table and the monster panel (curves_hand.js)
  GW.cvOwnerWord = f => ({ step: "Nov attack raise", suggested: "suggested attack", hand: "hand edit", generated: "earlier change", tuned: "balance tuning" })[f && f.kind] || "own value";
  const STAT_WORD = { hp: "HP", physical_attack: "phys. attack", magic_attack: "magic attack", physical_defense: "phys. defence", magic_defense: "magic defence",
    hit: "hit", dodge: "dodge", critical: "crit", critical_resistance: "crit resistance" };
  // round axis steps (1, 2, 5 x 10^n) and short labels (100k, 2M) for the log plot (review: "14,891,882" on the axis)
  function niceTicks(lo, hi) { const out = []; for (let e = Math.floor(Math.log10(lo)); e <= Math.ceil(Math.log10(hi)); e++) for (const m of [1, 2, 5]) { const v = m * Math.pow(10, e); if (v >= lo && v <= hi) out.push(v); }
    return out.length > 7 ? out.filter((v, i) => String(v)[0] === "1" || i === out.length - 1) : out.length ? out : [lo, hi]; }
  const round = v => v >= 1e6 ? (v / 1e6).toFixed(v >= 1e7 ? 0 : 1) + "M" : v >= 1e4 ? Math.round(v / 1e3) + "k" : GW.fmt(Math.round(v));   // table cells
  const short = v => v >= 1e9 ? +(v / 1e9).toPrecision(3) + "B" : v >= 1e6 ? +(v / 1e6).toPrecision(3) + "M" : v >= 1e3 ? +(v / 1e3).toPrecision(3) + "k" : String(Math.round(v));

  // a dot's values under `curves` (the server's rules: fixed values, pets and passive attack never scale)
  function apply(kind, d, curves) {
    const out = Object.assign({}, d.base);
    const g = groupOf(d), L = d.level;
    if (kind === "spawns") {
      if (d.pet) return Object.assign({}, d.base);
      if (!d.fixed.hp) out.hp = scale(d.base.hp, pct(curves, g, "hp", L), UINT_MAX);
      for (const st of ["attack", "defence", "ratings"]) {
        const p = st === "attack" && d.passive ? 100 : pct(curves, g, st, d.base.level || L);
        for (const c of COLS[st]) if (!d.fixed[c] && !(c === "physical_attack" && d.suggested)) out[c] = scale(d.base[c], p);
      }
      return out;
    }
    out.hp = scale(d.base.hp, pct(curves, g, "hp", L), UINT_MAX);
    out.damage_pct = d.base.damage_pct * pct(curves, g, "attack", L) / 100;
    return out;
  }
  const valueOf = (kind, stat, v) => stat === "attack" && kind !== "spawns" ? v.damage_pct : stat === "hp" ? v.hp : v[SHOW[stat]];
  const fmtVal = (kind, stat, v) => stat === "attack" && kind !== "spawns" ? (Math.round(v * 10) / 10) + "% damage" : GW.fmt(v);

  GW.module("curves", {
    async mount(el, ctx) {
      const M = await ctx.api("maps");
      let map = null, D = null, curves = {}, saved = "{}", stat = "hp", group = "all", opts = { party_level: 150, party_size: 5, camp: "athens", difficulty: null };
      let filter = "", mapQ = "", mapSec = "all", busy = false;
      const pickBox = h("div", { class: "gw-cv-maps" });
      const head = h("div", { class: "gw-wb-head" });
      const tabs = h("div", { class: "gw-wb-tabs", role: "tablist" }), groupsEl = h("div", { class: "gw-wb-groups" });
      const curveEl = h("div", { class: "gw-cv-curve" }), plotEl = h("div", { class: "gw-cv-plot" });
      const tableEl = h("div", { class: "gw-wb-table" }), saveBar = h("div", { class: "gw-cv-bar gw-wb-save" }), calcBox = h("section", { class: "gw-cv-calc" });
      const cmpEl = h("span", { class: "gw-wb-cmp" }), cmpBox = h("div", { class: "gw-wb-cmpbox" }), handBox = h("div", { class: "gw-cv-handbox" });
      const buildBox = h("section", { class: "gw-cv-build" }), hitsBox = h("div", { class: "gw-cv-hits" });
      let refId = null, refD = null;
      const work = h("div", { class: "gw-wb-work", hidden: true }, head, h("div", { class: "gw-wb-controls" }, tabs, groupsEl, cmpEl),
        h("div", { class: "gw-cv-graphs" }, curveEl, plotEl), handBox, cmpBox, saveBar, tableEl, buildBox, calcBox);
      el.append(h("p", { class: "gw-dim" }, "Pick a map. Each dot is a monster type at one level. Drag the curve to make monsters of each level stronger or weaker (100% = unchanged), then Save. ",
        "Each map says below when its changes reach the game. Thermopylae is not listed: the game server builds its monsters itself (Lv117-130)."),
        h("details", { class: "gw-wb-pick", open: true }, h("summary", null, h("b", null, "Map")), pickBox), work);

      // a map the game files give no name ("map 70") says so
      for (const m of M.maps.concat(...(M.sections || []).map(g => g.maps))) if (/^map \d+$/i.test(m.name) && !m.unnamed) { m.unnamed = true; m.name = "Map " + m.map_id; m.why = (m.why ? m.why + " " : "") + "The game files give this map no name."; }
      // ---- map picker (tiles by section; one map at a time)
      function drawPicker() {
        GW.clear(pickBox);
        const secs = M.sections || [{ section: "all", title: "Maps", maps: M.maps }];
        pickBox.append(h("div", { class: "gw-cv-mapbar" },
          h("input", { type: "search", placeholder: "Find a map", value: mapQ, "aria-label": "Find a map", oninput: e => { mapQ = e.target.value.toLowerCase(); drawPicker(); const f = pickBox.querySelector("input[type=search]"); if (f) { f.focus(); f.setSelectionRange(f.value.length, f.value.length); } } }),
          ...[{ section: "all", title: "All" }].concat(secs).map(g => h("button", { type: "button", class: "gw-btnx small" + (mapSec === g.section ? " on" : ""), onclick: () => { mapSec = g.section; drawPicker(); } }, g.title))));
        for (const g of secs) {
          if (mapSec !== "all" && g.section !== mapSec) continue;
          const maps = g.maps.filter(m => !mapQ || (m.name + " " + m.map_id).toLowerCase().includes(mapQ));
          if (!maps.length) continue;
          pickBox.append(h("div", { class: "gw-cv-sechead" }, h("b", null, g.title), h("span", { class: "gw-dim" }, " " + plural(maps.length, "map", "maps"))));
          const grid = h("div", { class: "gw-cv-tiles" });
          for (const m of maps) {
            const lv = m.levels, on = map && map.map_id === m.map_id;
            const go = () => openMap(m);
            grid.append(h("div", { class: "gw-cv-tile" + (on ? " on" : ""), role: "button", tabindex: 0, title: m.name + (m.kind !== "spawns" ? ": " + m.why : ""),
              onclick: go, onkeydown: e => { if (e.key === "Enter" || e.key === " ") { e.preventDefault(); go(); } } },
              m.thumb ? h("img", { src: m.thumb, alt: "", loading: "lazy" }) : h("div", { class: "gw-cv-nothumb" }, m.name.slice(0, 2)),
              h("div", { class: "gw-cv-tname" }, m.name, m.curves ? h("span", { class: "gw-chip", "data-help": "This map has its own curve." }, " curve") : null),
              h("div", { class: "gw-dim" }, (lv ? "Lv " + (lv[0] === lv[1] ? lv[0] : lv[0] + "-" + lv[1]) + " · " : "") + m.spawns + " monsters" +
                (m.kind === "atlantis" ? " · party-scaled" : m.kind === "wonderland" ? " · 8 islands" : m.kind === "medusa" ? " · " + m.difficulties.map(x => x.name).join(" + ") : ""))));
          }
          pickBox.append(grid);
        }
      }
      async function openMap(m) {
        if (dirty() && !await GW.confirm({ title: "Leave unsaved changes?", message: "The curve of " + map.name + " has changes that are not saved.", ok: "Leave them" })) return;
        map = m; stat = "hp"; group = "all"; filter = ""; opts.difficulty = m.difficulties ? m.difficulties[0].id : null; GW.status(""); matchNote = null; GW.clear(handBox); handFor = null;
        if (refId === m.map_id) { refId = null; refD = null; }
        drawPicker(); el.querySelector(".gw-wb-pick").open = false; work.hidden = false;
        await reload();
        if (refD && refD.kind === "atlantis" && !refOpts.typed) await chooseRef(refId);   // the Atlantis party follows the new map
      }
      async function reload() {
        busy = true;
        try { D = await ctx.api("load", Object.assign({ map: map.map_id }, opts)); }
        catch (e) { busy = false; GW.clear(head).append(h("p", { class: "tt-bad" }, "Could not read " + map.name + ": " + String(e.message || e))); return; }
        busy = false; D.name = map.name;
        curves = JSON.parse(JSON.stringify(D.curves || {})); saved = JSON.stringify(curves); matchNote = null;
        if (!D.stats.includes(stat)) stat = D.stats[0];
        if (!D.groups.includes(group)) group = "all";
        drawAll();
      }
      const dirty = () => map && D && JSON.stringify(curves) !== saved;
      // a map whose monsters are all pets or companions: nothing to tune or fight (review round 8)
      const petsOnly = () => D.dots.length > 0 && D.dots.every(d => d.pet);
      function drawAll() {
        const none = petsOnly();
        for (const e of [tabs, groupsEl, cmpEl, curveEl, cmpBox, saveBar, tableEl, buildBox, calcBox]) e.style.display = none ? "none" : "";
        if (none) { drawHead(); plotEl.style.display = ""; GW.clear(plotEl).append(h("p", { class: "warn" }, "Every monster on " + D.name +
          " is marked as a pet or companion in the game data. Curves never change those and characters do not fight them, so there is nothing to tune here.")); return; }
        plotEl.style.display = "";
        drawHead(); drawTabs(); drawCompare(); drawCurve(); drawPlot(); drawCmpTable(); drawTable(); drawSave(); refreshCalc(); drawHits(); if (BO && built) drawResult(); refreshHand(); }

      function drawHead() {
        const o = [];
        if (D.kind === "atlantis") o.push(GW.numberField({ label: "Party's highest level", value: opts.party_level, min: 90, max: 200, onChange: (v, ok) => { if (ok && v !== null) { opts.party_level = v; reload(); } } }),
          GW.numberField({ label: "Party size", value: opts.party_size, min: 1, max: 5, onChange: (v, ok) => { if (ok && v !== null) { opts.party_size = v; reload(); } } }));
        if (D.kind === "wonderland") o.push(h("span", { class: "gw-dim" }, "On island 5 a few monsters fight for one side and help the other. Pick your party's side to list the ones it fights:"), h("label", null, "Party is ", h("select", { "aria-label": "Party faction", onchange: e => { opts.camp = e.target.value; reload(); } },
          h("option", { value: "athens" }, "Athenian"), h("option", { value: "sparta", selected: opts.camp === "sparta" || null }, "Spartan"))));
        if (D.kind === "medusa" && map.difficulties.length > 1) o.push(h("label", null, "Difficulty ", h("select", { "aria-label": "Medusa difficulty", onchange: e => { opts.difficulty = Number(e.target.value); reload(); } },
          map.difficulties.map(x => h("option", { value: x.id, selected: opts.difficulty === x.id || null }, x.name)))));
        const chip = D.kind === "medusa" ? ["Attack: ", GW.appliesChip("hot_reload"), " · HP: ", GW.appliesChip("after_restart")] :
          D.kind === "atlantis" || D.kind === "wonderland" ? ["Damage: ", GW.appliesChip("hot_reload"), " · HP: ", h("span", { class: "gw-chip" }, "the next run")] :
          ["Attack, defence, hit, dodge and crit: ", GW.appliesChip("hot_reload"), " · HP: ", h("span", { class: "gw-chip" }, "each monster's next respawn")];
        const extra = D.kind === "atlantis" ? "Every Atlantis monster takes the party's highest level, so the curve gives a percent for each party level (for example 120% when the strongest player is level 180). A run has 5 stages of waves (the chart's Stage 1-5); a bigger party gets more HP on every monster. The dots show the party chosen here; the mark on the curve is its level." :
          D.kind === "wonderland" ? "Wonderland monsters are level 120 or 200, so only those two places on the curve matter (marked on the curve). Give an island its own curve to change just that island." :
          D.kind === "medusa" ? "HP on Medusa Island can be set in two places: a curve here, or Max HP on Monsters > Medusa Island. Saving an HP curve here replaces those Max HP values with each monster's normal HP times the curve; a later change there wins until the curve is saved again. " +
            (map.map_id === 200 ? "Enhanced and Mythic share this map's curve (pick either to see its monsters). Normal has its own map in the list: Medusa Island (Normal)." : "Enhanced and Mythic have their own map in the list.") : null;
        GW.clear(head).append(...[h("h3", null, D.name), petsOnly() ? null : h("p", { class: "gw-dim" }, D.kind === "spawns" ? "When a saved change reaches the game: " : D.why + " ", ...chip), extra ? h("p", { class: "gw-dim" }, extra) : null, o.length ? h("div", { class: "gw-cv-bar" }, ...o) : null,
          D.fixed_types && D.fixed_types.length && D.kind === "spawns" && !petsOnly() ? h("p", { class: "gw-dim" }, h("b", null, plural(D.fixed_types.length, "monster type", "monster types")), (D.fixed_types.length === 1 ? " here has some of its own values" : " here have some of their own values") + " (hover a monster's \"own value\" mark to see who set it). A curve leaves those values alone; they show as open dots, and the table marks them on the tab of that value.") : null].filter(Boolean));
      }
      function drawTabs() {
        GW.clear(tabs).append(...["hp", "attack", "defence", "ratings"].map(s => {
          const ok = D.stats.includes(s);
          return h("button", { type: "button", role: "tab", class: "gw-btnx small" + (stat === s ? " on" : ""), disabled: !ok || null, "aria-selected": stat === s ? "true" : "false",
            "data-help": (ok ? STAT_HELP[s] : "Fixed in the server code on this map.") + (own("all", s) || D.groups.some(g => own(g, s)) ? " This map has a curve for it." : ""), onclick: () => { stat = s; drawAll(); } }, STAT_TEXT[s] + (own("all", s) || D.groups.some(g => own(g, s)) ? " (curve)" : ""));
        }));
        GW.clear(groupsEl).append(h("span", { class: "gw-dim" }, D.kind === "wonderland" ? "Curve for: all islands or one island " : "Curve for: "), ...D.groups.map(g =>
          h("button", { type: "button", class: "gw-btnx small" + (group === g ? " on" : ""), "data-help": g === "all" ? "Every monster that has no curve of its own group." : GROUP_TEXT(g) + (own(g, stat) ? " have their own curve." : " follow the All curve until you give them their own."),
            onclick: () => { group = g; drawAll(); } }, GROUP_TEXT(g) + (own(g, stat) ? " (curve)" : ""))));
      }
      const own = (g, s) => !!(curves[g] && curves[g][s]);
      // the points being edited: the group's own curve, or (read-only view) the curve it follows
      const editing = () => own(group, stat) ? curves[group][stat] : null;
      function followed() { if (own(group, stat)) return curves[group][stat]; if (group !== "all" && own("all", stat)) return curves.all[stat]; return [[1, 100], [200, 100]]; }

      // ---- the curve (x: level 1-200, y: 10% - 500%, log)
      function drawCurve() {
        const W = 460, H = 260, pad = 40, lo = Math.log(10), hi = Math.log(500);
        // zoomed to the map's own levels (and any curve point), so a Lv141-150 map is not a sliver of Lv1-200
        const lvAll = D.dots.map(d => d.level).concat((editing() || followed()).map(p => p[0]).filter(L => L > 1 && L < 200));
        const L0 = D.kind === "atlantis" ? 90 : D.kind === "wonderland" ? 100 : Math.max(1, Math.floor((Math.min(...lvAll) - 10) / 10) * 10);
        const L1 = D.kind === "atlantis" || D.kind === "wonderland" ? 200 : Math.min(200, Math.ceil((Math.max(...lvAll) + 10) / 10) * 10);
        const span = Math.max(1, L1 - L0);
        const X = L => pad + (Math.max(L0, Math.min(L1, L)) - L0) / span * (W - 2 * pad), Y = p => H - pad - (Math.log(p) - lo) / (hi - lo) * (H - 2 * pad);
        const iX = x => Math.round(L0 + (x - pad) / (W - 2 * pad) * span), iY = y => Math.exp(lo + (H - pad - y) / (H - 2 * pad) * (hi - lo));
        const clampP = p => Math.round(Math.max(10, Math.min(500, p)) * 10) / 10, clampL = L => Math.max(1, Math.min(200, L));
        const s = svg("svg", { viewBox: "0 0 " + W + " " + H, class: "gw-cv-svg", role: "img", "aria-label": STAT_TEXT[stat] + " curve for " + GROUP_TEXT(group) });
        for (const p of [10, 25, 50, 100, 200, 300, 500]) { s.append(svg("line", { x1: pad, x2: W - pad, y1: Y(p), y2: Y(p), class: p === 100 ? "axis1" : "grid" })); const t = svg("text", { x: 2, y: Y(p) + 4, class: "lbl" }); t.textContent = p + "%"; s.append(t); }
        const step = span <= 30 ? 5 : span <= 80 ? 10 : 25;
        for (let L = Math.ceil(L0 / step) * step; L <= L1; L += step) { s.append(svg("line", { x1: X(L), x2: X(L), y1: pad, y2: H - pad, class: "grid" })); const t = svg("text", { x: X(L) - 10, y: H - 12, class: "lbl" }); t.textContent = "Lv" + L; s.append(t); }
        const groupDots = D.dots.filter(d => !d.pet && (group === "all" || groupOf(d) === group));
        const allFixed = D.kind === "spawns" && groupDots.length > 0 && groupDots.every(isFixed);
        const pts = allFixed ? null : editing(), shown = followed();
        let d = ""; for (let L = L0; L <= L1; L++) d += (L === L0 ? "M" : "L") + X(L).toFixed(1) + "," + Y(at(shown, L)).toFixed(1);
        if (refD && refD.curves) {
          const rg = ["normal", "elite", "boss"].includes(group) ? group : "all", rs = refD.stats.includes(stat) ? stat : null;
          if (rs && (refD.curves[rg] && refD.curves[rg][rs] || refD.curves.all && refD.curves.all[rs])) {
            let rd = ""; for (let L = L0; L <= L1; L++) rd += (L === L0 ? "M" : "L") + X(L).toFixed(1) + "," + Y(pct(refD.curves, rg, rs, L)).toFixed(1);
            const rp = svg("path", { d: rd, class: "refcurve" }), t = svg("title"); t.textContent = refD.name + "'s curve"; rp.append(t); s.append(rp);
          }
        }
        s.append(svg("path", { d, class: "curve" + (pts ? "" : " follow") }));
        // where the monsters shown are: the only places on the curve that change anything
        const marks = D.kind === "atlantis" ? [opts.party_level] : [...new Set(groupDots.map(x => x.level))];
        for (const L of marks.filter(L => L >= 1 && L <= 200)) s.append(svg("line", { x1: X(L), x2: X(L), y1: H - pad, y2: H - pad - 8, class: "mark" }));
        const changed = () => { drawPlot(); drawCmpTable(); drawTable(); drawSave(); refreshCalc(); drawHits(); drawTabs(); refreshHand(); };
        if (pts) {
          s.addEventListener("dblclick", e => { if (e.target.tagName === "circle") return; if (pts.length >= M.bounds.max_points) { GW.status("A curve has at most " + M.bounds.max_points + " points.", "err"); return; }
            const r = s.getBoundingClientRect(); const L = clampL(iX((e.clientX - r.left) * W / r.width)); if (pts.some(p => p[0] === L)) return;
            pts.push([L, clampP(iY((e.clientY - r.top) * H / r.height))]); pts.sort((a, b) => a[0] - b[0]); drawCurve(); changed(); });
          pts.forEach((p, i) => {
            const c = svg("circle", { cx: X(p[0]), cy: Y(p[1]), r: 7, class: "pt", tabindex: 0 });
            const tip = svg("title"); tip.textContent = "Lv" + p[0] + " " + p[1] + "% (drag; double-click removes; arrow keys move)"; c.append(tip);
            c.addEventListener("pointerdown", ev => {
              ev.preventDefault(); c.setPointerCapture(ev.pointerId);
              const L0 = p[0], pinned = clampL(iX(X(L0))) !== L0;     // e.g. Lv200 drawn at the edge of a Lv130-160 chart
              const move = e2 => { const r = s.getBoundingClientRect(); const L = clampL(iX((e2.clientX - r.left) * W / r.width));
                if (!pinned && Math.abs(e2.clientX - ev.clientX) > 4 && !pts.some((q, j) => j !== i && q[0] === L)) p[0] = L; p[1] = clampP(iY((e2.clientY - r.top) * H / r.height));
                c.setAttribute("cx", X(p[0])); c.setAttribute("cy", Y(p[1])); tip.textContent = "Lv" + p[0] + " " + p[1] + "%"; legend(); };
              const up = () => { c.removeEventListener("pointermove", move); c.removeEventListener("pointerup", up); pts.sort((a, b) => a[0] - b[0]); drawCurve(); changed(); };
              c.addEventListener("pointermove", move); c.addEventListener("pointerup", up);
            });
            c.addEventListener("dblclick", () => { if (pts.length > 1) { pts.splice(i, 1); drawCurve(); changed(); } });
            c.addEventListener("keydown", e => { const k = { ArrowLeft: [-1, 0], ArrowRight: [1, 0], ArrowUp: [0, 5], ArrowDown: [0, -5] }[e.key]; if (!k) return; e.preventDefault();
              const L = clampL(p[0] + k[0]); if (!pts.some((q, j) => j !== i && q[0] === L)) p[0] = L; p[1] = clampP(p[1] + k[1]); drawCurve(); changed(); });
            s.append(c);
          });
        }
        const leg = h("div", { class: "gw-cv-leg" });
        const shownLv = [...new Set(marks)].sort((a, b) => a - b), chipLv = shownLv.length <= 8 ? shownLv : [0, 1, 2, 3, 4, 5, 6, 7].map(i => shownLv[Math.round(i * (shownLv.length - 1) / 7)]);
        function legend() { GW.clear(leg).append(h("span", { class: "gw-dim" }, chipLv.length < shownLv.length ? "At some of this map's levels: " : "At this map's levels: "), ...[...new Set(chipLv)].map(L => h("span", { class: "gw-chip" }, "Lv" + L + " " + Math.round(at(followed(), L) * 10) / 10 + "%"))); }
        legend();
        const act = [];
        if (pts) {
          act.push(h("button", { type: "button", class: "gw-btnx small", onclick: () => { curves[group][stat] = [[1, 100], [200, 100]]; drawCurve(); changed(); } }, "Flat 100%"));
          act.push(h("button", { type: "button", class: "gw-btnx small", onclick: () => { delete curves[group][stat]; if (!Object.keys(curves[group]).length) delete curves[group]; drawCurve(); changed(); } },
            group === "all" ? "Remove this curve" : "Follow the All curve again"));
          act.push(h("span", { class: "gw-dim" }, "Points (level:percent):"), h("input", { class: "gw-cv-pts", value: pts.map(p => p[0] + ":" + p[1]).join("  "), "aria-label": "Points as level:percent", "data-help": "Type points as level:percent, e.g. 140:100 200:300.",
            onchange: e => { const v = e.target.value.trim().split(/\s+/).map(x => x.split(":").map(Number)); if (v.every(p => p.length === 2 && p[0] >= 1 && p[0] <= 200 && p[1] >= 10 && p[1] <= 500)) { curves[group][stat] = v.sort((a, b) => a[0] - b[0]); drawCurve(); changed(); } else GW.status("Points are level:percent, level 1-200, percent 10-500.", "err"); } }));
        } else if (allFixed) {
          act.push(h("p", { class: "warn" }, "Every monster here has its own " + STAT_TEXT[stat].toLowerCase() + " (" + [...new Set(groupDots.flatMap(d => { const t = fixedCols().filter(c => d.fixed[c]).map(c => d.fixed[c].text); return t.length ? t : [fixedText(d)]; }))].slice(0, 2).join("; ") + "), so a curve cannot change it on this map."));
        } else {
          act.push(h("button", { type: "button", class: "gw-btnx", onclick: () => { curves[group] = curves[group] || {}; curves[group][stat] = followed().map(p => p.slice()); drawCurve(); changed(); } },
            group === "all" ? "Make a curve" : "Give " + GROUP_TEXT(group).toLowerCase() + " their own curve"));
        }
        GW.clear(curveEl).append(h("h4", null, STAT_TEXT[stat] + " · " + GROUP_TEXT(group) + (pts ? "" : group === "all" ? " (no curve: 100%)" : " (follow the All curve)")), s, leg, h("div", { class: "gw-cv-bar" }, ...act),
          h("p", { class: "gw-dim" }, (pts ? "Drag a point; double-click the line to add a point, a point to remove it. " : "") + "The small marks along the bottom are the levels of this map's monsters."));
        if (allFixed) s.classList.add("locked");
      }

      // ---- level vs stat: grey = today, gold = with the curve on screen; open dots = values the curve leaves alone
      function drawPlot() {
        GW.clear(plotEl);
        const dots = D.dots.filter(d => !d.pet && (group === "all" || groupOf(d) === group));
        if (!dots.length) { plotEl.append(h("p", { class: "gw-dim" }, D.dots.length && D.dots.every(d => d.pet) ?
          "Every monster here is marked as a pet or companion in the game data, and curves never change those, so there is nothing to tune on this map." : "No monsters in this group.")); return; }
        const W = 520, H = 300, pad = 52;
        // Atlantis: every monster has the party's level, so the dots spread by stage (1-5) instead
        // Wonderland: by island (1-8)
        const byStage = D.kind === "atlantis" || D.kind === "wonderland", xName = D.kind === "atlantis" ? "Stage " : D.kind === "wonderland" ? "" : "Lv";
        const pts = dots.map(d => { const a = apply(D.kind, d, curves); return { d, L: D.kind === "atlantis" ? d.stage : D.kind === "wonderland" ? d.island : d.level, now: valueOf(D.kind, stat, d.now), next: valueOf(D.kind, stat, a), fixed: isFixed(d) }; });
        // the reference map (hollow dots), only where the two plots share an axis and a unit
        // the other map's own values in this chart's unit (a spawn map's chart shows real attack and defence, which Atlantis and
        // Wonderland monsters have too; a damage-% chart only takes another damage-% map)
        const refVal = d => D.kind === "spawns" ? (stat === "hp" ? d.now.hp : d.now[SHOW[stat]]) : refD.kind !== "spawns" || stat !== "attack" ? valueOf(refD.kind, stat, d.now) : undefined;
        const lvHere = dots.map(d => d.level), refPts = refD && !byStage ? refD.dots.filter(d => !d.pet &&
          (!["normal", "elite", "boss"].includes(group) || d.rank === group) && d.level >= Math.min(...lvHere) - 5 && d.level <= Math.max(...lvHere) + 5)
          .map(d => ({ d, L: d.level, v: refVal(d) })).filter(p => p.v > 0) : [];
        const vals = pts.flatMap(p => [p.now, p.next]).concat(refPts.map(p => p.v)).filter(v => v > 0), lv = pts.map(p => p.L).concat(refPts.map(p => p.L));
        const lmin = Math.min(...lv) - (byStage ? 0.5 : 2), lmax = Math.max(...lv) + (byStage ? 0.5 : 2), vmin = Math.max(0.1, Math.min(...vals) * 0.8), vmax = Math.max(...vals) * 1.2;
        const X = L => pad + (L - lmin) / Math.max(1, lmax - lmin) * (W - 2 * pad), Y = v => H - pad - (Math.log(Math.max(vmin, v)) - Math.log(vmin)) / (Math.log(vmax) - Math.log(vmin)) * (H - 2 * pad);
        const s = svg("svg", { viewBox: "0 0 " + W + " " + H, class: "gw-cv-svg", role: "img", "aria-label": "Level against " + STAT_TEXT[stat] });
        for (const v of niceTicks(vmin, vmax)) { s.append(svg("line", { x1: pad, x2: W - pad, y1: Y(v), y2: Y(v), class: "grid" })); const t = svg("text", { x: 2, y: Y(v) + 4, class: "lbl" }); t.textContent = stat === "attack" && D.kind !== "spawns" ? Math.round(v) + "%" : short(v); s.append(t); }
        const lvMin = Math.min(...lv), lvMax = Math.max(...lv), lvStep = lvMax - lvMin <= 12 ? 2 : lvMax - lvMin <= 40 ? 5 : lvMax - lvMin <= 100 ? 10 : 25;
        const ticks = D.kind === "atlantis" ? [1, 2, 3, 4, 5] : D.kind === "wonderland" ? [1, 2, 3, 4, 5, 6, 7, 8] :
          (() => { const t = []; for (let L = Math.ceil(lvMin / lvStep) * lvStep; L <= lvMax; L += lvStep) t.push(L); return t.length ? t : [lvMin]; })();
        if (D.kind === "wonderland") { const t = svg("text", { x: W / 2 - 14, y: H - 0, class: "lbl" }); t.textContent = "Island"; s.append(t); }
        for (const L of ticks) { const t = svg("text", { x: X(L) - (xName ? 10 : 3), y: H - 10, class: "lbl" }); t.textContent = xName + L; s.append(t); }
        const drawRef = () => { for (const p of refPts) { const c = svg("rect", { x: X(p.L) - 3.5, y: Y(p.v) - 3.5, width: 7, height: 7, class: "ref", transform: "rotate(45 " + X(p.L) + " " + Y(p.v) + ")" }), t = svg("title");
          t.textContent = refD.name + ": " + p.d.name + " Lv" + p.d.level + ": " + fmtVal(D.kind, stat, p.v); c.append(t); s.append(c); } };
        for (const p of pts) {
          const cls = p.d.rank === "boss" ? " boss" : p.d.rank === "elite" ? " elite" : "";
          const same = p.now === p.next;
          if (!same) s.append(svg("circle", { cx: X(p.L), cy: Y(p.now), r: 3, class: "before" + cls }));
          const b = svg("circle", { cx: X(p.L) + (same ? 0 : 2), cy: Y(p.next), r: 3.8, class: (same ? "same" : "after") + cls + (p.fixed ? " fixed" : "") });
          b.style.cursor = "pointer"; b.addEventListener("click", () => selectDot(p.d));
          if (handMark(p.d)) b.classList.add("hand");
          const t = svg("title"); t.textContent = p.d.name + " Lv" + p.d.level + (D.kind === "atlantis" ? " stage " + p.d.stage : D.kind === "wonderland" ? " island " + p.d.island : "") + (p.d.count > 1 ? " ×" + p.d.count : "") + ": " + fmtVal(D.kind, stat, p.now) + " → " + fmtVal(D.kind, stat, p.next) + (p.fixed ? " (" + fixedText(p.d) + ")" : "") + (D.kind !== "spawns" && handMark(p.d) ? " (hand edit " + p.d.hand_pct[pctStat()] + "%)" : ""); b.append(t);
          s.append(b);
        }
        drawRef();     // on top of this map's dots, so they show where values match
        plotEl.append(h("h4", null, (D.kind === "atlantis" ? "Stage vs " : D.kind === "wonderland" ? "Island vs " : "Level vs ") + STAT_TEXT[stat] + (stat === "attack" && D.kind !== "spawns" ? " (damage %)" : "")), s,
          h("p", { class: "gw-dim gw-wb-legend" }, h("span", { class: "dot same" }), " unchanged ", h("span", { class: "dot before" }), " today ", h("span", { class: "dot after" }), " with the curve on screen ", h("span", { class: "dot fixed" }), " keeps its own value · orange ring = hand edit · bigger = elite, red = boss · click a dot to open that monster", ...(refPts.length ? [" · ", h("span", { class: "dot ref" }), " " + refD.name + (refD.kind === "atlantis" ? " (a party of " + refOpts.party_size + ", highest level " + refOpts.party_level + ")" : "")] : refD && !byStage ? [" · " + refD.name + " has no monsters at these levels"] :
            refD ? [" · " + refD.name + " is not drawn here (this chart is by " + (D.kind === "atlantis" ? "stage" : "island") + "; the table below compares by level)"] : [])));
      }
      const fixedCols = () => stat === "hp" ? ["hp"] : COLS[stat] || [];
      const isFixed = d => D.kind === "spawns" && (d.passive && stat === "attack" || (stat === "attack" && d.suggested) || fixedCols().some(c => d.fixed[c]));
      const fixedText = d => { const fs = fixedCols().filter(c => d.fixed[c]); if (new Set(fs.map(c => d.fixed[c].kind + d.fixed[c].text)).size > 1) return fs.map(c => STAT_WORD[c] + ": " + d.fixed[c].text).join("; ");
        const f = fixedCols().map(c => d.fixed[c]).find(Boolean); return d.passive && stat === "attack" ? "Passive monsters always hit for 1." : f ? f.text : stat === "attack" && d.suggested ? SUGGESTED_TEXT : "set by an earlier change"; };
      const SUGGESTED_TEXT = "physical attack raised for Lv30-109 normal monsters: follows the Server rates switch \"Suggested: low-level physical normals hurt\", not the curve";
      // the orange ring: a hand edit of a value on this tab (spawn maps: fixed numbers; Atlantis / Wonderland / Medusa: a percent)
      const pctStat = () => stat === "hp" ? "hp" : stat === "attack" ? "attack" : null;
      const handMark = d => D.kind === "spawns" ? fixedCols().some(c => d.fixed[c] && d.fixed[c].kind === "hand") : !!(d.hand_pct && pctStat() && d.hand_pct[pctStat()] != null);
      // the Notes chip: which values on this tab have their own value, and from where (review: "hand edit" next to an unchanged phys. defence)
      function noteChip(d) {
        if (D.kind !== "spawns") return handMark(d) ? h("span", { class: "gw-chip hand", "data-help": "Hand edit on this map: " + d.hand_pct[pctStat()] + "% of what the curve gives it." }, "hand edit " + d.hand_pct[pctStat()] + "%", d.note ? " · " + d.note : "") : null;
        if (!isFixed(d)) return null;
        const cols = fixedCols().filter(c => d.fixed[c]), f = cols.map(c => d.fixed[c])[0];
        if (!f) return h("span", { class: "gw-chip", "data-help": fixedText(d) }, d.passive && stat === "attack" ? "passive" : "suggested attack");
        const words = [...new Set(cols.map(c => GW.cvOwnerWord(d.fixed[c])))];
        if (words.length === 1) return h("span", { class: "gw-chip" + (handMark(d) ? " hand" : ""), "data-help": fixedText(d) },
          words[0] + (fixedCols().length > 1 && cols.length < fixedCols().length ? ": " + cols.map(c => STAT_WORD[c]).join(", ") : ""));
        // different origins on one tab: one chip per value (review r5: a hand edit hidden behind "earlier change")
        return h("span", null, ...cols.map(c => h("span", { class: "gw-chip" + (d.fixed[c].kind === "hand" ? " hand" : ""), "data-help": d.fixed[c].text }, GW.cvOwnerWord(d.fixed[c]) + ": " + STAT_WORD[c])));
      }

      // ---- the monsters of the map, today and with the curve
      function drawTable() {
        const q = filter.toLowerCase();
        const dots = D.dots.filter(d => !d.pet && (group === "all" || groupOf(d) === group) && (!q || (d.name + " " + d.template).toLowerCase().includes(q)));
        const rows = dots.map(d => { const a = apply(D.kind, d, curves); const now = valueOf(D.kind, stat, d.now), next = valueOf(D.kind, stat, a); return { d, now, next }; });
        const changed = rows.filter(r => r.now !== r.next).length;
        GW.clear(tableEl).append(h("div", { class: "gw-cv-bar" }, h("h4", null, D.dots.filter(d => !d.pet).length + " rows (each monster type at each of its levels)"), h("span", { class: "gw-dim" }, changed + (changed === 1 ? " change" : " changes") + " with this curve"),
          h("input", { type: "search", placeholder: "Find a monster", value: filter, "aria-label": "Find a monster", oninput: e => { filter = e.target.value; drawTable(); const f = tableEl.querySelector("input[type=search]"); if (f) { f.focus(); f.setSelectionRange(f.value.length, f.value.length); } } })),
          h("table", { class: "gw-w-table" }, h("tr", null, ["Monster", "Level", "Kind", "How many", STAT_TEXT[stat] + " today", "With this curve", "Notes"].map(x => h("th", null, x))),
            rows.slice(0, 400).map(({ d, now, next }) => h("tr", { class: (now !== next ? "changed" : "") + " gw-cv-pick", title: "Click to see where its values come from, or give it a hand edit", tabindex: 0, onclick: () => selectDot(d), onkeydown: e => { if (e.key === "Enter") selectDot(d); } },
              h("td", { title: "Name in the game files: " + d.template + (d.alias ? " (" + d.alias + ")" : "") }, d.name), h("td", null, d.level), h("td", null, d.rank + (d.island ? " · island " + d.island : d.stage ? " · stage " + d.stage : "")),
              h("td", null, d.count), h("td", null, fmtVal(D.kind, stat, now)), h("td", null, fmtVal(D.kind, stat, next)),
              h("td", null, noteChip(d) || (d.note ? h("span", { class: "gw-dim" }, d.note) : null))))),
          ...(rows.length > 400 ? [h("p", { class: "gw-dim" }, "First 400 shown; type to narrow.")] : []));
      }

      // ---- save (staged layer: the top bar's "Next save" choice applies here too)
      function drawSave() {
        const ch = dirty();
        GW.clear(saveBar).append(
          h("button", { type: "button", class: "gw-btnx", disabled: !ch || null, onclick: doSave }, "Save the curves of " + map.name),
          h("button", { type: "button", class: "gw-btnx", disabled: !ch || null, onclick: () => { curves = JSON.parse(saved); GW.status(""); matchNote = null; drawAll(); } }, "Undo my changes"),
          ...M.presets.filter(p => !p.maps.length || p.maps.includes(map.map_id)).map(p => h("button", { type: "button", class: "gw-btnx small", "data-help": p.why,
            onclick: () => { curves = Object.assign({}, curves, JSON.parse(JSON.stringify(p.curves))); for (const g in p.curves) for (const s in p.curves[g]) if (!D.stats.includes(s)) delete curves[g][s]; drawAll(); } }, "Preset: " + p.title)),
          ...(M.presets.some(p => p.maps.includes(map.map_id)) ? [h("span", { class: "gw-dim" }, "The preset loads a ready-made curve into the editor (nothing is saved until you press Save).")] : []),
          h("span", { class: "gw-dim" }, ch ? "Not saved yet." : "No unsaved changes."));
      }
      async function doSave() {
        let P;
        try { P = await ctx.api("preview", Object.assign({ map: map.map_id, curves }, opts)); } catch (e) { await GW.writeError(e); return; }
        const WORD = { hp: "HP", physical_attack: "phys. attack", magic_attack: "magic attack", physical_defense: "phys. defence", magic_defense: "magic defence", hit: "hit", dodge: "dodge", critical: "crit", critical_resistance: "crit resistance" };
        const lines = P.changed.slice(0, 12).map(c => h("li", null, c.name + " Lv" + c.level + (c.count > 1 ? " (" + c.count + " of them)" : "") + ": " +
          Object.entries(c.diff).map(([k, v]) => (k === "damage_pct" ? "damage " + Math.round(v[0] * 10) / 10 + "% → " + Math.round(v[1] * 10) / 10 + "%" : (WORD[k] || k.replace(/_/g, " ")) + " " + GW.fmt(v[0]) + " → " + GW.fmt(v[1]))).slice(0, 4).join(", ")));
        const when = D.kind === "medusa" ? " Attack applies within seconds; HP is written to Monsters > Medusa Island and applies after a server restart." :
          D.kind === "atlantis" || D.kind === "wonderland" ? " Damage applies within seconds, also in runs already going; HP applies to runs that start afterwards." :
          " Attack, defence and ratings apply within seconds; HP when each monster next respawns.";
        const msg = h("div", null, h("p", null, P.changed_count + " monster types and levels change." + when),
          lines.length ? h("ul", null, lines) : null, P.changed_count > 12 ? h("p", { class: "gw-dim" }, "... and " + (P.changed_count - 12) + " more.") : null);
        if (!await GW.confirm({ title: "Save the curves of " + map.name + "?", el: msg, ok: "Save" })) return;
        try {
          const r = await ctx.api("save", Object.assign({ map: map.map_id, curves, version: D.version, note: "" }, opts));
          GW.writeDone(r, "Curves of " + map.name + " saved" + (r && r.reload ? ": " + r.reload : ""));
          await reload();
          M.maps.forEach(m => { if (m.map_id === map.map_id) m.curves = Object.keys(curves).length; }); drawPicker();
        } catch (e) { if (await GW.writeError(e) === "conflict") await reload(); }
      }

      // ---- one monster: where its values come from, hand edit, reset to curve, copy from the compared map (curves_hand.js)
      let handFor = null, handScope = "these";
      function refreshHand() { const p = handBox.firstChild; if (p && p.refresh) p.refresh(); }
      async function selectDot(d) {
        if (!handFor || handFor.template !== d.template || handFor.level !== d.level) handScope = "these";   // a new monster starts on "at this level"
        handFor = d;
        await new Promise(res => { if (GW.curvesHand) return res(); const sc = document.createElement("script"); sc.src = "/static/modules/curves_hand.js?v=20261125f"; sc.onload = res; sc.onerror = res; document.head.append(sc); });
        if (!GW.curvesHand) { GW.clear(handBox).append(h("p", { class: "tt-bad" }, "The monster panel did not load.")); return; }
        if (D.kind !== "spawns") {      // E4: a percent per monster on Atlantis, Wonderland and Medusa
          GW.clear(handBox).append(GW.curvesHandPercent({ ctx, map, D, dot: d, onSaved: async () => { await reload(); const again = D.dots.find(x => x.template === handFor.template); if (again) selectDot(again); },
            onClose: () => { handFor = null; GW.clear(handBox); } }));
          handBox.scrollIntoView({ block: "nearest" });
          return;
        }
        GW.clear(handBox).append(GW.curvesHand({ ctx, map, D, dot: d, refD, scope: handScope,
          curvePct: (st, x) => pct(curves, groupOf(x), st, x.level), after: x => apply(D.kind, x, curves),
          onSaved: async sc => { handScope = sc || handScope; await reload(); const again = D.dots.find(x => x.template === handFor.template && x.level === handFor.level); if (again) selectDot(again); else GW.clear(handBox); },
          onClose: () => { handFor = null; GW.clear(handBox); } }));
        handBox.scrollIntoView({ block: "nearest" });
      }

      // ---- compare with another map (read-only): its dots hollow on the plot, its curve dashed, and a table by 10 levels
      // attack as it lands: on Atlantis / Wonderland / Medusa a curve or slider multiplies the damage of every hit (damage_pct)
      const rawOf = (d, v, st) => st === "attack" ? (d.magic ? v.magic_attack : v.physical_attack) * (v.damage_pct === undefined ? 1 : v.damage_pct / 100) : st === "hp" ? v.hp : st === "defence" ? v.physical_defense : v.hit;
      const mean = a => a.reduce((t, v) => t + v, 0) / a.length;     // every spawn counts once (review round 7)
      const median = a => { if (!a.length) return null; const x = a.slice().sort((p, q) => p - q), n = x.length >> 1; return x.length % 2 ? x[n] : (x[n - 1] + x[n]) / 2; };
      // which monsters are compared: the "Curve for" choice; with All monsters (or an island) the normal monsters, so a few
      // elites or bosses do not decide the middle value. Each monster counts as often as it spawns.
      const cmpRank = () => ["normal", "elite", "boss"].includes(group) ? group : "normal";
      const RANK_WORD = { normal: "normal monsters", elite: "elites", boss: "bosses" };
      function bands(DD, valuesOf, st, grp, rank, keyOf) {     // {key: [values]}
        const out = {};
        for (const d of DD.dots) {
          if (d.pet || d.rank !== rank || (grp && grp !== "all" && !["normal", "elite", "boss"].includes(grp) && groupOf(d) !== grp)) continue;
          const v = rawOf(d, valuesOf(d), st), b = keyOf ? keyOf(d) : Math.floor(d.level / 10) * 10;
          if (v > 0) { const a = (out[b] = out[b] || []); for (let i = 0; i < (d.count || 1); i++) a.push(v); }
        }
        return out;
      }
      function drawCompare() {
        const others = M.maps.filter(m => m.map_id !== map.map_id && m.spawns).sort((a, b) => a.name.localeCompare(b.name));
        GW.clear(cmpEl).append(h("label", { "data-help": "Show another map's monsters beside this one (diamonds) and line the two maps up by level. The other map does not change." }, "Compare with ",
          h("select", { "aria-label": "Compare with map", onchange: e => chooseRef(e.target.value === "" ? null : Number(e.target.value)) }, h("option", { value: "" }, "no other map"),
            others.map(m => h("option", { value: m.map_id, selected: refId === m.map_id || null }, m.name)))));
        // Atlantis takes its party's level: compare with a party at this map's level unless told otherwise (review round 11)
        if (refD && refD.kind === "atlantis") cmpEl.append(
          GW.numberField({ label: "Atlantis party's highest level", value: refOpts.party_level, min: 90, max: 200, slider: false, onChange: (v, ok) => { if (ok && v !== null && v !== refOpts.party_level) { refOpts.party_level = v; refOpts.typed = true; chooseRef(refId, true); } } }),
          GW.numberField({ label: "Party size", value: refOpts.party_size, min: 1, max: 5, slider: false, onChange: (v, ok) => { if (ok && v !== null && v !== refOpts.party_size) { refOpts.party_size = v; chooseRef(refId, true); } } }));
      }
      const refOpts = { party_level: 150, party_size: 5, typed: false };
      async function chooseRef(id, keepParty) {
        refId = id; refD = null; GW.status(""); matchNote = null;
        if (id !== null) {
          const m = M.maps.find(x => x.map_id === id);
          if (!keepParty) { refOpts.typed = false; const lv = D.dots.filter(d => !d.pet).map(d => d.level).sort((a, b) => a - b); refOpts.party_level = Math.max(90, Math.min(200, lv.length ? lv[lv.length >> 1] : 150)); refOpts.party_size = 5; }
          drawPlot(); drawCurve(); GW.clear(cmpBox).append(h("p", { class: "gw-dim" }, "Reading " + m.name + "…"));
          try { refD = await ctx.api("load", { map: id, party_level: refOpts.party_level, party_size: refOpts.party_size, camp: opts.camp, difficulty: m && m.difficulties ? m.difficulties[0].id : null }); refD.name = m.name; }
          catch (e) { refId = null; GW.status("Could not read that map: " + String(e.message || e), "err"); }
        }
        drawAll();
        if (handFor) selectDot(handFor);      // the open monster panel gets (or loses) its "Copy from" row
      }
      // Level by level: the other map's value AT THIS MAP'S LEVELS (read off a straight line between its own levels, never
      // beyond them), so two maps are compared like for like and not by which levels each happens to have (review round 3).
      function perLevel(DD, valuesOf, st, grp, rank) {        // {level: [values, one per spawn]}
        return bands(DD, valuesOf, st, grp, rank, d => d.level);
      }
      // level -> the other map's typical value AT THAT LEVEL, or null when it has none there. Nothing is estimated (review
      // rounds 3-6: every estimate misled).
      function lineOf(byLevel) {
        return L => byLevel[L] && byLevel[L].length ? mean(byLevel[L]) : null;
      }
      const poss = n => n + (/s$/i.test(n) ? "'" : "'s");
      const ranges = ls => { const out = []; for (const L of [...new Set(ls)].sort((a, b) => a - b)) { const r = out[out.length - 1]; if (r && L === r[1] + 1) r[1] = L; else out.push([L, L]); }
        return out.map(([a, b]) => a === b ? "Lv " + a : "Lv " + a + "-" + b).join(", "); };
      let matchNote = null;      // what the last Match did (shown under the button until the curve is undone or saved)
      function drawCmpTable() {
        GW.clear(cmpBox);
        if (!refD) return;
        const rank = cmpRank(), ST = ["hp", "attack", "defence"];
        // per 10 levels of THIS map: for each stat [{L, n, here, base, there}] at the levels the other map has too
        const rows = {}, skipped = new Set(), covered = {};
        for (const st of ST) {
          const here = perLevel(D, d => apply(D.kind, d, curves), st, group, rank), base = perLevel(D, d => d.base, st, group, rank);
          const there = lineOf(perLevel(refD, d => d.now, st, null, rank));
          for (const L of Object.keys(here).map(Number)) {
            const b = Math.floor(L / 10) * 10, r = there(L);
            if (r === null) { if (st === "hp") skipped.add(L); continue; }
            if (st === "hp") (covered[b] = covered[b] || []).push(L);
            ((rows[b] = rows[b] || {})[st] = rows[b][st] || []).push({ L, n: here[L].length, here: mean(here[L]), base: mean(base[L]), there: r });
          }
        }
        const groups = Object.keys(rows).map(Number).sort((x, y) => x - y);
        // count-weighted averages, so a row's percent is exactly its two numbers and Match lands on 100%
        const wavg = (xs, f) => { let t = 0, n = 0; for (const x of xs) { t += f(x) * x.n; n += x.n; } return n ? t / n : null; };
        const cell = (st, b) => {
          const xs = (rows[b] || {})[st];
          if (!xs || !xs.length) return h("td", { class: "gw-dim" }, "–");
          const a = wavg(xs, x => x.here), r = wavg(xs, x => x.there), ratio = Math.round(a / r * 100);
          return h("td", { class: "num" + (ratio > 130 || ratio < 77 ? " warn" : "") }, round(a) + " / " + round(r), h("div", { class: "gw-dim" }, GW.fmt(ratio) + "%"));
        };
        const canMatch = refD.kind !== "atlantis" && D.stats.includes(stat) && ST.includes(stat) && groups.some(b => rows[b][stat]) && !(D.kind === "spawns" && D.dots.filter(d => !d.pet && (group === "all" || groupOf(d) === group)).every(isFixed));
        // "Match": in each group, the percent that brings this map's typical monster (before any curve) to the other map's at the
        // same levels, held flat over the levels compared; levels not compared stay at 100%.
        const match = () => {
          // every level any monster of this curve's group has (elites and bosses too): a level not compared must stay at 100%
          const allLv = [...new Set(D.dots.filter(d => !d.pet && (group === "all" || groupOf(d) === group)).map(d => d.level))].sort((x, y) => x - y), steps = [];
          let clamped = false;
          for (const b of groups) {
            const xs = rows[b][stat];
            if (!xs || !xs.length) continue;
            const want = wavg(xs, x => x.there) / wavg(xs, x => x.base) * 100, p = Math.round(Math.max(10, Math.min(500, want)) * 10) / 10;
            if (want < 10 || want > 500) clamped = true;
            steps.push([Math.min(...xs.map(x => x.L)), Math.max(...xs.map(x => x.L)), p]);
          }
          if (!steps.length) { GW.status(refD.name + " has no " + RANK_WORD[rank] + " at this map's levels.", "err"); return; }
          const nCompared = new Set(groups.flatMap(b => (rows[b][stat] || []).map(x => x.L))).size;
          if (nCompared < 3) { matchNote = { stat, group, clamped: true, text: "Not matched: only " + ranges([...new Set(groups.flatMap(b => (rows[b][stat] || []).map(x => x.L)))]) +
            " lines up with " + refD.name + ". Matching on so few levels would make those monsters stand out from their neighbours; set the curve by hand instead." }; drawCmpTable(); return; }
          const pts = [];
          const add = (L, p) => { L = Math.max(1, Math.min(200, L)); if (!pts.some(q => q[0] === L)) pts.push([L, p]); };
          steps.forEach(([lo, hi, p], i) => {
            const prevHi = i ? steps[i - 1][1] : -Infinity, nextLo = i < steps.length - 1 ? steps[i + 1][0] : Infinity;
            if (allLv.some(L => L < lo && L > prevHi)) add(lo - 1, 100);         // a level below that was not compared
            add(lo, p); add(hi, p);
            if (allLv.some(L => L > hi && L < nextLo)) add(hi + 1, 100);
          });
          add(steps[0][0] - 1, 100); add(steps[steps.length - 1][1] + 1, 100);      // the curve is flat beyond its ends
          pts.sort((x, y) => x[0] - y[0]);
          if (pts.length > M.bounds.max_points) { GW.status("Too many separate level groups to match in one curve (" + pts.length + " points, at most " + M.bounds.max_points + "). Pick a narrower group under \"Curve for\".", "err"); return; }
          if (pts.every(p => p[1] === 100)) { matchNote = { stat, group, clamped: false, text: "Nothing to change: at the levels compared, this map is already as strong as " + refD.name + "." }; drawCmpTable(); return; }
          curves[group] = curves[group] || {}; curves[group][stat] = pts;
          const compared = new Set(groups.flatMap(b => (rows[b][stat] || []).map(x => x.L)));
          const between = allLv.filter(L => !compared.has(L) && steps.some(([lo, hi]) => L > lo && L < hi));
          const others = group === "all" && D.dots.some(d => !d.pet && d.rank !== rank && steps.some(([lo, hi]) => d.level >= lo && d.level <= hi));
          matchNote = { stat, group, clamped, text: STAT_TEXT[stat] + " curve set so " + RANK_WORD[rank] + " at " + ranges([...compared]) + " are " +
            (clamped ? "as close as a curve allows (10% to 500%) to " : "about as strong as ") + poss(refD.name) + " at the same levels" + (between.length ? "; " + ranges(between) + ", between them, take the same percent" : "") + "; other levels stay at 100%." +
            (others ? " Elites and bosses at those levels change by the same percent (pick Normals under \"Curve for\" to change only normal monsters)." : "") +
            (clamped ? " Where the table still shows a big difference, the curve could not go further." : "") + " Not saved yet." };
          drawAll();
        };
        const party = refD.kind === "atlantis" ? " (a party of " + refOpts.party_size + " whose highest level is " + refOpts.party_level + ")" : "";
        const hasRanks = D.groups.includes("elite") || D.groups.includes("boss");
        cmpBox.append(h("div", { class: "gw-cv-bar" }, h("h4", null, "Compared with " + refD.name + party),
            canMatch ? h("button", { type: "button", class: "gw-btnx small", "data-help": "Sets this map's " + STAT_TEXT[stat].toLowerCase() + " curve (" + GROUP_TEXT(group).toLowerCase() + ") so its " + RANK_WORD[rank] + " at the levels compared below are about as strong as " + poss(refD.name) + " at the same levels. Levels not compared stay at 100%. Nothing is saved until you press Save.", onclick: match },
              "Match " + refD.name + " (" + STAT_TEXT[stat] + ")") : null),
          h("p", { class: "gw-dim" }, "For " + RANK_WORD[rank] + (rank === "normal" && hasRanks && group !== "normal" ? " (pick Elites or Bosses under \"Curve for\" to compare those)" : "") +
            ", only at levels both maps have: the average on this map (with the curve on screen, counting each monster as often as it spawns) / " + refD.name + "'s at the same levels, and this map as a percent of it. Yellow = under 77% or over 130%. " +
            (groups.some(b => ST.some(st => !(rows[b][st] || []).length)) ? "\"–\" = not shown: on " + (D.kind === "medusa" ? "Medusa" : "this kind of map") + " the server sets that value in its code (a curve there scales the damage of every hit)." : "") + (refD.kind === "atlantis" ? " Every Atlantis monster takes the party's level (set beside Compare, at first this map's typical level), so only that one level can line up; change the party level to compare another." : "") +
            (groups.length || refD.kind === "atlantis" ? "" : " " + refD.name + " has no " + RANK_WORD[rank] + " at this map's levels, so nothing lines up (" + RANK_WORD[rank] + " there: " +
              (ranges(refD.dots.filter(d => !d.pet && d.rank === rank).map(d => d.level)) || "none") + (refD.kind === "atlantis" ? ", the party's level set beside Compare" : "") + ").")),
          matchNote && matchNote.stat === stat && matchNote.group === group ? h("p", { class: matchNote.clamped ? "warn" : "gw-ok" }, matchNote.text) : h("span"),
          groups.length ? h("div", { class: "gw-dc-scroll" }, h("table", { class: "gw-w-table gw-wb-cmpt" },
            h("tr", null, h("th", null, "Levels compared"), ...ST.map(st => h("th", null, STAT_TEXT[st], h("div", { class: "gw-dim" }, "this map / " + refD.name)))),
            groups.map(b => h("tr", null, h("td", null, ranges(covered[b] || [])), ...ST.map(st => cell(st, b)))))) : h("span"),
          skipped.size ? h("p", { class: "gw-dim" }, "Not compared (" + refD.name + " has no " + RANK_WORD[rank] + " at these levels): " + ranges([...skipped]) + ".") : h("span"));
      }

      // ---- test character (MONSTERS-SPEC step 4): made up here, its numbers worked out by the game server (modules/_test_build.py)
      let BO = null, bo = null, built = null, building = false, edited = false, openGear = false, openTal = false;
      const staleEl = h("span", { class: "gw-dim" }), overEl = h("p", { class: "warn" }), resultEl = h("div", { class: "gw-cv-bres" });
      const presetOpts = k => { const p = BO.presets[k]; return { quality: p.quality, grade: p.grade, stats: p.stats, stones: p.stones, stone_level: p.stone_level, talent_rank: p.talent_rank, pick: p.pick }; };
      async function mountBuild() {
        try { BO = await ctx.api("build_options"); } catch (e) { GW.clear(buildBox).append(h("p", { class: "tt-bad" }, "Test characters are not available: " + String(e.message || e))); return; }
        bo = Object.assign({ profession: 0, level: 150, spread: { slots: {}, talents: {} } }, presetOpts("mystic12"));
        drawBuild();
      }
      function stale() {
        const L = BO.limits;
        const over = [bo.quality > L.original_quality && GW.QUALITY_NAMES[bo.quality] + " quality (the original game stops at " + GW.QUALITY_NAMES[L.original_quality] + ")",
          bo.grade > L.original_grade && "grade +" + bo.grade + " (the original stops at +" + L.original_grade + ")",
          bo.talent_rank > L.client_talent_cap && "talent rank " + bo.talent_rank + " (the game client shows at most " + L.client_talent_cap + ")"].filter(Boolean);
        overEl.hidden = !over.length; overEl.textContent = over.length ? "Beyond the original game: " + over.join("; ") + "." : "";
        staleEl.textContent = built && built.stats && edited ? "Changed since the numbers below: press Work out." : "";
      }
      function drawBuild() {
        const L = BO.limits;
        const num = (k, label, min, max) => GW.numberField({ label, value: bo[k], min, max, slider: false, onChange: (v, ok) => { if (ok && v !== null && v !== bo[k]) { bo[k] = v; edited = true; stale(); } } });
        const sel = (label, k, entries, after) => h("label", null, label + " ", h("select", { "aria-label": label, onchange: e => { bo[k] = isNaN(Number(e.target.value)) ? e.target.value : Number(e.target.value); if (after) after(); edited = true; stale(); } },
          entries.map(([v, n]) => h("option", { value: v, selected: String(bo[k]) === String(v) || null }, n))));
        const nameIn = h("input", { type: "text", placeholder: "Name to save as", "aria-label": "Test character name", maxlength: 48, value: bo.name || "" });
        const saveIt = async () => {
          const n = nameIn.value.trim();
          if (BO.saved.some(x => x.name === n) && n !== bo.name && !await GW.confirm({ title: "Replace a saved test character?", message: "A test character called " + n + " is already saved. Replace it with these settings?", ok: "Replace" })) return;
          try { const r = await ctx.api("build_save", { name: nameIn.value.trim(), build: bo }); BO.saved = r.saved; bo.name = nameIn.value.trim(); drawBuild(); useBuilt(); GW.status("Test character " + bo.name + " saved.", "ok"); } catch (e) { GW.status(String(e.message || e), "err"); } };
        const delIt = async () => { const n = nameIn.value.trim(); if (!BO.saved.some(s => s.name === n)) { GW.status("No saved test character is called " + (n || "that") + ".", "err"); return; }
          if (!await GW.confirm({ title: "Delete a saved test character?", message: "Delete " + n + "? Only its saved settings go; no game character is touched.", ok: "Delete" })) return;
          try { const r = await ctx.api("build_delete", { name: n }); BO.saved = r.saved; bo.name = ""; drawBuild(); useBuilt(); GW.status("Test character " + n + " deleted.", "ok"); } catch (e) { GW.status(String(e.message || e), "err"); } };
        GW.clear(buildBox).append(h("h3", null, "Test character"),
          h("p", { class: "gw-dim" }, "Make up a character to test this map against. Its HP, defence, attack and the rest are worked out by the game server's own calculation, exactly as the game would; nothing is saved to any character. It has no pet, buffs or donator bonus."),
          h("div", { class: "gw-cv-bar" }, h("span", { class: "gw-dim" }, "Start from:"),
            ...Object.entries(BO.presets).map(([k, p]) => h("button", { type: "button", class: "gw-btnx small", "data-help": p.why, onclick: () => { Object.assign(bo, presetOpts(k)); bo.spread = { slots: {}, talents: {} }; bo.name = ""; const lv = D ? D.dots.filter(d => !d.pet).map(d => d.level).sort((a, b) => a - b) : [];
              if (lv.length) bo.level = Math.max(1, Math.min(200, lv[lv.length >> 1])); drawBuild(); workOut(); } }, p.title + (D ? " at this map's level" : ""))),
            BO.saved.length ? h("label", null, "Saved ", h("select", { "aria-label": "Saved test characters", onchange: e => { const x = BO.saved.find(s => s.name === e.target.value); if (x) { bo = Object.assign(JSON.parse(JSON.stringify(x.build)), { name: x.name }); drawBuild(); workOut(); } } },
              h("option", { value: "" }, "pick one"), BO.saved.map(x => h("option", { value: x.name, selected: bo.name === x.name || null }, x.name)))) : null),
          h("div", { class: "gw-cv-bar gw-cv-bform" }, sel("Class", "profession", Object.entries(BO.classes), () => { bo.spread = { slots: {}, talents: {} }; }), num("level", "Level", ...L.level),
            sel("Quality", "quality", GW.QUALITY_NAMES.slice(1, L.quality[1] + 1).map((n, i) => [i + 1, n])), num("grade", "Grade +", ...L.grade),
            num("stats", "Added stats per piece", ...L.stats), num("stones", "Holy stones per piece", ...L.stones), num("stone_level", "Holy stone level", 1, 10),
            num("talent_rank", "Talent rank", ...L.talent_rank), sel("Gear", "pick", Object.entries(BO.picks))),
          overEl,
          h("div", { class: "gw-cv-bar" }, h("button", { type: "button", class: "gw-btnx", disabled: building || null, onclick: workOut }, building ? "Working out…" : "Work out"), staleEl,
            nameIn, h("button", { type: "button", class: "gw-btnx small", onclick: saveIt }, "Save"), h("button", { type: "button", class: "gw-btnx small", onclick: delIt }, "Delete")),
          resultEl);
        stale(); drawResult();
      }
      async function workOut() {
        building = true; drawBuild();
        try { built = await ctx.api("build", bo); edited = false; } catch (e) { built = { error: String(e.message || e) }; }
        building = false; drawBuild(); useBuilt(); drawHits();
      }
      const sp = (k, slot) => (bo.spread.slots[slot] || {})[k];
      function drawResult() {
        GW.clear(resultEl);
        if (!built) { resultEl.append(h("p", { class: "gw-dim" }, "Press Work out (or pick a start) to see this character's numbers.")); return; }
        if (built.error) { resultEl.append(h("p", { class: "tt-bad" }, built.error)); return; }
        const b = built.stats, magic = b.profession === 2 || b.profession === 3;
        const chip = (t, v, help) => h("span", { class: "gw-chip", "data-help": help || null }, t + " " + v);
        resultEl.append(h("div", { class: "gw-cv-leg" }, chip("HP", GW.fmt(b.hp)), chip("Phys. defence", GW.fmt(b.pd)), chip("Magic defence", GW.fmt(b.md)),
          chip("Phys. absorb", GW.fmt(b.pabs)), chip("Magic absorb", GW.fmt(b.mabs)), chip("Dodge", GW.fmt(b.dodge)), chip("Crit. resistance", GW.fmt(b.crit_res)),
          b.pred || b.mred ? chip("Damage taken", "−" + b.pred + "% physical, −" + b.mred + "% magic") : null,
          chip(magic ? "Magic attack" : "Phys. attack", GW.fmt(magic ? b.ma : b.pa)), chip("Hit", GW.fmt(b.hit)), chip("Crit", GW.fmt(b.crit)), chip("Attacks every", b.interval.toFixed(1) + " s")),
          h("p", { class: "gw-dim" }, built.source + " It is picked in the damage table below."),
          (() => { const lv = D ? D.dots.filter(d => !d.pet).map(d => d.level) : []; return lv.length && (b.level < Math.min(...lv) - 10 || b.level > Math.max(...lv) + 10) ?
            h("p", { class: "warn" }, "Made for Lv " + b.level + ", but this map's monsters are Lv " + Math.min(...lv) + "-" + Math.max(...lv) + ": press a \"Start from\" button to remake it at this map's level.") : h("span"); })());
        const inp = (val, max, on, label) => h("input", { type: "number", min: 0, max, value: val, class: "gw-cv-n", "aria-label": label, onchange: e => { const v = Math.max(0, Math.min(max, Number(e.target.value) || 0)); on(v); edited = true; stale(); } });
        resultEl.append(h("details", { open: openGear || null, ontoggle: e => { openGear = e.target.open; } }, h("summary", null, "Gear (" + built.gear.length + " pieces): change the added stats or holy stones of one piece"),
          h("table", { class: "gw-w-table" }, h("tr", null, ["Slot", "Item", "Its added stats", "Its holy stones", "How many stats", "How many stones"].map(x => h("th", null, x))),
            built.gear.map(g => h("tr", null, h("td", null, g.slot_name), h("td", null, g.name || "Item " + g.item),
              h("td", null, g.stats.map(x => x.name + " " + x.text).join(", ") || "–"),
              h("td", null, g.stones.map(x => x.name + " " + x.text).join(", ") || "–"),
              h("td", null, inp(sp("stats", g.slot) ?? bo.stats, 5, v => { bo.spread.slots[g.slot] = Object.assign({}, bo.spread.slots[g.slot], { stats: v }); }, g.slot_name + " added stats")),
              h("td", null, inp(sp("stones", g.slot) ?? bo.stones, 4, v => { bo.spread.slots[g.slot] = Object.assign({}, bo.spread.slots[g.slot], { stones: v }); }, g.slot_name + " holy stones"))))),
          h("p", { class: "gw-dim" }, "Item names are the game's own (some include words like \"Astral\"); the quality is the one chosen above. Change a number, then press Work out.")),
          h("details", { open: openTal || null, ontoggle: e => { openTal = e.target.open; } }, h("summary", null, "Talents (" + built.talents.filter(t => t.rank).length + " of " + built.talents.length + " learned): change one talent's rank"),
            h("table", { class: "gw-w-table" }, h("tr", null, h("th", null, "Talent"), h("th", null, "Rank")),
              built.talents.map(t => h("tr", null, h("td", null, t.name || "Talent " + t.id), h("td", null, inp(bo.spread.talents[t.id] ?? t.rank, 100, v => { bo.spread.talents[t.id] = v; }, (t.name || "talent") + " rank"))))),
            h("p", { class: "gw-dim" }, "A talent whose prerequisite is not learned high enough stays at 0, as in the game.")));
      }
      function useBuilt() {
        if (!panel || !built || !built.stats) return;
        const b = built.stats;
        const sp0 = built.options.spread || {}, own = Object.keys(sp0.slots || {}).length || Object.keys(sp0.talents || {}).length;
        panel.useCharacter({ name: "Test: " + (bo && bo.name ? bo.name + " (" + built.class + ")" : built.class + " " + GW.QUALITY_NAMES[built.options.quality] + " +" + built.options.grade + (own ? " (changed)" : "")), level: b.level, hp: b.hp, pd: b.pd, md: b.md,
          pabs: b.pabs, mabs: b.mabs, dodge: b.dodge, crit_res: b.crit_res, pred: b.pred, mred: b.mred, cred: b.cred, source: "The test character above." });
      }
      // the test character's normal hits on each monster of the map, today and with the curve
      function drawHits() {
        GW.clear(hitsBox);
        if (!built || !built.stats || !D || !GW.combat || !GW.combat.strike) return;
        const b = built.stats, secs = panel ? panel.secs : (v => v === null ? "" : Math.round(v) + " s");
        const dots = D.dots.filter(d => !d.pet && (group === "all" || groupOf(d) === group)).sort((x, y) => x.level - y.level);
        const known = dots.filter(d => d.now.physical_defense !== undefined);
        const armed = !!(b.profession === 2 || b.profession === 3 ? b.ma : b.pa);
        hitsBox.append(h("h3", null, "The test character's hits on each monster"),
          h("p", { class: "gw-dim" }, "Normal attacks only (no skills), with the game's hit, crit, defence and damage formula." + (armed ? " One every " + b.interval.toFixed(1) + " s." : "")));
        if (!known.length) { hitsBox.append(h("p", { class: "gw-dim" }, "The game server sets these monsters' defence in its code, so their side is not shown here.")); return; }
        if (!armed) { hitsBox.append(h("p", { class: "gw-dim" }, "This test character has no weapon (the typical character fights with none), so it has no attack and is not shown fighting. Pick \"Best item for the level\" under Gear to give it one.")); return; }
        const cells = x => [h("td", { class: "num" }, (x.hit / 100).toFixed(x.hit % 100 ? 1 : 0) + "%", x.crit > 0 ? h("div", { class: "gw-dim" }, "crit " + (x.crit / 100).toFixed(x.crit % 100 ? 1 : 0) + "%") : h("span")),
          h("td", { class: "num" }, GW.fmt(x.normal), x.crit > 0 ? h("div", { class: "gw-dim" }, "crit " + GW.fmt(x.critHit)) : h("span")),
          x.normal <= 1 && x.critHit <= 1 ? h("td", { class: "num", "data-help": "Every hit does the least a hit can do (1): the monster's defence is higher than this character's attack." }, "barely scratches it", h("div", { class: "gw-dim" }, "does 1 a hit")) :
          h("td", { class: "num", "data-help": "Hits that must land, and the average time with misses included." }, x.hitsToKill === Infinity ? "never" : plural(x.hitsToKill, "hit", "hits"), h("div", { class: "gw-dim" }, "about " + secs(x.secondsToKill)))];
        const rows = known.slice(0, 300).map(d => {
          const a = Object.assign({ level: d.level }, apply(D.kind, d, curves)), now = GW.combat.strike(b, Object.assign({ level: d.level }, d.now)), next = GW.combat.strike(b, a);
          return h("tr", { class: d.rank === "boss" ? "boss" : "" }, h("td", { title: "Name in the game files: " + d.template }, d.name, d.count > 1 ? h("b", null, " ×" + d.count) : null),
            h("td", { class: "num" }, "Lv " + d.level, h("div", { class: "gw-dim" }, "HP " + GW.fmt(d.now.hp) + (a.hp !== d.now.hp ? " → " + GW.fmt(a.hp) : ""))), ...cells(now), ...cells(next));
        });
        hitsBox.append(h("div", { class: "gw-dc-scroll" }, h("table", { class: "gw-w-table gw-dc-t" },
          h("thead", null, h("tr", null, h("th", { rowspan: 2 }, "Monster"), h("th", { rowspan: 2 }, "Lv · HP"), h("th", { colspan: 3, class: "grp" }, "Today"), h("th", { colspan: 3, class: "grp" }, "With this curve")),
            h("tr", null, ...[0, 1].flatMap(() => ["Hit chance", "Per hit", "Kills it in"].map(x => h("th", null, x === "Kills it in" ? "Kills it in (hits that land)" : x))))), h("tbody", null, rows))),
          ...(known.length > 300 ? [h("p", { class: "gw-dim" }, "First 300 shown.")] : []));
      }

      // ---- Damage to a character (static/shared/damage_calc.js): what each monster's hit does, today and with the curve
      let calc = null, panel = null;
      function calcRows() {
        if (!D) return [];
        return D.dots.filter(d => !d.pet && d.base.physical_attack !== undefined && (group === "all" || groupOf(d) === group)).map(d => {
          const a = apply(D.kind, d, curves);
          const g = v => ({ level: d.level, magic: !!d.magic, pa: v.physical_attack, ma: v.magic_attack, hit: v.hit, crit: v.critical,
            interval: GW.combat.MAP_ATTACK_INTERVAL, damagePct: v.damage_pct === undefined ? 100 : v.damage_pct });
          return { label: h("span", { title: "Name in the game files: " + d.template }, d.name, d.count > 1 ? h("b", null, " ×" + d.count) : null), hp: d.now.hp,
            sub: "Lv" + d.level + " · " + d.rank + (a.hp !== d.now.hp ? " · HP with curve " + GW.fmt(a.hp) : "") + (d.note ? " · " + d.note : ""),
            cls: d.rank === "boss" ? "boss" : "", groups: { now: g(d.now), after: g(a) } };
        }).sort((x, y) => x.groups.now.level - y.groups.now.level);
      }
      let pickedFor = null, calcNote = null, calcIntro = null;
      function refreshCalc() {
        if (panel && D && panel.pickNear && pickedFor !== map.map_id) { pickedFor = map.map_id; const lv = D.dots.map(d => d.level).sort((a, b) => a - b);
          if (built && built.stats) useBuilt(); else if (lv.length) panel.pickNear(lv[lv.length >> 1]); }
        if (panel) panel.style.display = D && D.kind === "medusa" ? "none" : "";
        if (calcIntro) calcIntro.style.display = D && D.kind === "medusa" ? "none" : "";
        if (calcNote) calcNote.textContent = D && D.kind === "medusa" ? "The base attack, defence and ratings of Medusa Island's monsters are set in the server code (the curve only scales their damage), so the editor cannot show their hits." : "";
        if (panel && D) panel.setRows(calcRows(), { columns: ["now", "after"], titles: { now: "Today", after: "With this curve" } }); }
      async function mountCalc() {
        await new Promise(res => { if (GW.damagePanel) return res(); const sc = document.createElement("script"); sc.src = "/static/shared/damage_calc.js?v=20261125h"; sc.onload = res; sc.onerror = res; document.head.append(sc); });
        if (!GW.damagePanel) { calcBox.append(h("p", { class: "tt-bad" }, "The damage calculator did not load.")); return; }
        try { calc = await ctx.api("calc"); } catch (e) { calc = { characters: [] }; }
        panel = GW.damagePanel({ characters: calc.characters, note: "Normal hits use the server's own formula (hit chance, crit chance, defence, absorb, damage reduction). Skills and buffs are not included." });
        GW.clear(calcBox).append(h("h3", null, "Damage to a character"),
          calcIntro = h("p", { class: "gw-dim" }, "Pick a character (the test character above, a real one, or type its defences) to see what each monster of this map does to it, today and with the curve on screen."),
          calcNote = h("p", { class: "warn" }), panel, hitsBox);
        refreshCalc(); useBuilt(); drawHits();
      }
      window.addEventListener("beforeunload", e => { if (dirty()) { e.preventDefault(); e.returnValue = ""; } });
      drawPicker();
      mountCalc().then(mountBuild);
    }
  });
})();
