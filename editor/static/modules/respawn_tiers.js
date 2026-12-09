/* static/modules/respawn_tiers.js - Respawn tiers, reworked (editor overhaul B4, 8 Dec 2026). Backend modules/respawn_tiers.py
   (+ _tier_overrides.py: overview / save / delete / reload; facts and monsters/<map> are this page's own).

   One page: maps on the left; on the right what happens when a monster dies on the chosen map, as a timeline you can
   play (dies -> body stays -> comes back), and one card per tier (normal, elite; bosses are never touched) with its rule,
   quick choices, Save / Remove, and the monsters the rule covers (marked when one has its own timer). */
(function () {
  "use strict";
  const GW = window.GW, h = GW.h;
  const NS = "http://www.w3.org/2000/svg";
  const svg = (tag, attrs, ...kids) => { const e = document.createElementNS(NS, tag); for (const k in attrs || {}) if (attrs[k] != null) e.setAttribute(k, attrs[k]); for (const c of kids.flat()) if (c != null) e.append(c); return e; };
  const dur = s => { const n = Number(s); if (!isFinite(n)) return ""; return n < 120 ? Math.round(n) + " s" : n < 7200 ? +(n / 60).toFixed(n < 600 ? 1 : 0) + " min" : +(n / 3600).toFixed(1) + " h"; };
  const UNITS = [["s", 1], ["min", 60], ["h", 3600]];
  const PRESETS = [["30 s - 1 min", 30, 60], ["2 - 5 min", 120, 300], ["10 - 20 min", 600, 1200], ["30 min - 1 h", 1800, 3600], ["1 - 2 h", 3600, 7200]];
  const TIERS = [["normal", "Normal monsters", "●"], ["elite", "Elite monsters", "■"]];
  const KEEP = { map: null, loot: false, q: "", onlyRules: false };

  GW.module("respawn_tiers", {
    async mount(el, ctx) {
      this.ctx = ctx; this.alive = true; this.el = el;
      const m = (location.hash.split("?")[1] || "").match(/(?:^|&)map=(-?\d+)/);
      if (m) KEEP.map = Number(m[1]);
      this.root = h("div", { class: "rt" }); el.append(this.root);
      this.off = GW.on && GW.on("change", () => { if (this.alive && !this.busy) this.load(); });
      this.onResize = () => this.fit(); window.addEventListener("resize", this.onResize);
      await this.load();
    },
    unmount() { this.alive = false; if (this.off) this.off(); if (this.anim) cancelAnimationFrame(this.anim); window.removeEventListener("resize", this.onResize); },

    async load() {
      try {
        const [d, f] = await Promise.all([this.ctx.api("overview"), this.facts ? Promise.resolve(this.facts) : this.ctx.api("facts")]);
        if (!this.alive) return;
        this.data = d; this.facts = f;
        this.rows = {}; for (const r of d.rows || []) this.rows[r.map_id + "/" + r.tier] = r;
        if (KEEP.map == null) KEEP.map = (d.maps.find(m => (m.overrides || 0) > 0) || d.maps.find(m => m.id === 22) || d.maps[0] || { id: -1 }).id;
        this.draw();
      } catch (e) { GW.clear(this.root).append(h("p", { class: "tt-bad", role: "alert" }, e.message)); }
    },
    fit() { const r = this.root.getBoundingClientRect(); this.root.style.height = Math.max(520, window.innerHeight - r.top - 12) + "px"; },

    // ---------------------------------------------------------------- layout
    draw() {
      const d = this.data, root = GW.clear(this.root);
      if (!d.table) { root.append(h("p", { class: "tt-bad", role: "alert" }, d.why_missing)); return; }
      this.list = h("aside", { class: "rt-list", "aria-label": "Maps" });
      this.main = h("section", { class: "rt-main" });
      root.append(this.list, this.main);
      this.fit(); this.drawList(); this.drawMain();
    },
    rule(mid, tier) {   // {row, source} the server uses
      const own = this.rows[mid + "/" + tier]; if (own) return { row: own, source: mid === -1 ? "all" : "map" };
      const all = this.rows["-1/" + tier]; if (all && mid !== -1) return { row: all, source: "all" };
      return { row: null, source: "default" };
    },
    short(mid, tier) { const r = this.rule(mid, tier); return r.row ? dur(r.row.minimum_seconds) + "–" + dur(r.row.maximum_seconds) : "10 s"; },
    drawList() {
      const d = this.data, L = GW.clear(this.list);
      const search = h("input", { type: "search", placeholder: "Find a map", value: KEEP.q, "aria-label": "Find a map", class: "rt-search",
        oninput: ev => { KEEP.q = ev.target.value; this.drawListBody(body); } });
      const only = h("label", { class: "rt-only", "data-help": "Show only maps that have their own rule." }, h("input", { type: "checkbox", checked: KEEP.onlyRules || null,
        onchange: ev => { KEEP.onlyRules = ev.target.checked; this.drawListBody(body); } }), " only maps with a rule");
      const body = h("div", { class: "rt-listbody" });
      L.append(search, only, body); this.drawListBody(body);
    },
    drawListBody(body) {
      const d = this.data, q = KEEP.q.trim().toLowerCase(); GW.clear(body);
      const item = (id, name, sub, mon) => {
        const has = TIERS.some(([t]) => this.rows[id + "/" + t]);
        const b = h("button", { type: "button", class: "rt-map" + (KEEP.map === id ? " on" : "") + (has ? " has" : ""), onclick: () => { KEEP.map = id; this.drawListBody(body); this.drawMain(); } },
          h("span", { class: "nm" }, name), h("span", { class: "sub" }, sub),
          h("span", { class: "tiers" }, TIERS.map(([t, , sym]) => h("span", { class: "t " + this.rule(id, t).source, "data-help": t + ": " + this.short(id, t) }, sym + " " + this.short(id, t)))));
        if (mon) b.setAttribute("data-help", mon);
        return b;
      };
      body.append(item(-1, "All maps", "the rule every map uses unless it has its own"));
      for (const g of d.groups || []) {
        const maps = g.maps.filter(m => (!q || (m.name + " " + m.id).toLowerCase().includes(q)) && (!KEEP.onlyRules || TIERS.some(([t]) => this.rows[m.id + "/" + t])));
        if (!maps.length) continue;
        body.append(h("div", { class: "rt-group" }, g.title));
        for (const m of maps) { const c = m.monsters || {}; body.append(item(m.id, m.name, "map " + m.id + " · " + (c.normal || 0) + " normal, " + (c.elite || 0) + " elite, " + (c.boss || 0) + " boss")); }
      }
    },

    // ---------------------------------------------------------------- right side
    async drawMain() {
      const d = this.data, f = this.facts, mid = KEEP.map, M = GW.clear(this.main);
      const map = mid === -1 ? { id: -1, name: "All maps" } : d.maps.find(m => m.id === mid) || { id: mid, name: "Map " + mid };
      const never = mid >= 0 && f.never_maps[String(mid)];
      M.append(h("div", { class: "rt-head" }, h("h3", null, map.name),
        mid >= 0 ? h("a", { class: "gw-btnx small", href: "#/hub?map=" + mid, "data-help": "See this map's monsters on the map." }, "Open in Map hub") : null,
        h("button", { type: "button", class: "gw-btnx small", disabled: d.writable ? null : true, onclick: () => this.write("reload", {}), "data-help": "Ask the game to read the saved rules now (it also checks by itself every few seconds)." }, "Reload game data")));
      if (this.notice) M.append(h("p", { class: this.notice.ok ? "gw-dim" : "rt-warn", role: "status" }, this.notice.message));
      if (!d.writable) M.append(h("p", { class: "rt-warn" }, "This editor connection is read-only."));
      M.append(this.explain(never));
      this.timeline = h("div", { class: "rt-tl" }); M.append(this.timeline); this.drawTimeline();
      const cards = h("div", { class: "rt-cards" }); M.append(cards);
      let mons = null;
      if (mid >= 0) { try { mons = await this.ctx.api("monsters/" + mid); } catch (e) { mons = { error: e.message }; } }
      if (!this.alive || KEEP.map !== mid) return;
      for (const [t, title, sym] of TIERS) cards.append(this.card(mid, t, title, sym, mons));
      cards.append(this.bossCard(mons));
    },
    explain(never) {
      const f = this.facts;
      const box = h("div", { class: "rt-explain" },
        h("p", null, h("b", null, "What a respawn tier does: "), "when a monster dies, its body stays " + f.corpse + " seconds (" + f.corpse_loot + " if it dropped loot), then it comes back. ",
          "A rule sets when it comes back for every normal (or every elite) monster on a map: a random time between the minimum and the maximum, picked again at every kill. ",
          "With no rule a monster comes back after " + f.default + " seconds. Bosses are never changed by a rule."),
        never ? h("p", { class: "rt-warn" }, never + " is an instance: its monsters appear once per run and never come back, so a rule here does nothing.") : null);
      const order = h("details", { class: "rt-order" }, h("summary", null, "Who decides first (when a monster has its own timer)"),
        h("ol", null, f.order.map(([k, v]) => h("li", { class: k === "Respawn tier rule" ? "me" : null }, h("b", null, k + ": "), v))),
        h("p", { class: "gw-dim" }, "A monster never comes back while its body is still there, so a rule shorter than " + f.corpse_loot + " seconds waits for the body after a kill with loot."));
      box.append(order);
      return box;
    },

    // ---------------------------------------------------------------- the timeline (log time axis), with Play
    drawTimeline() {
      const f = this.facts, mid = KEEP.map, T = GW.clear(this.timeline);
      const lanes = TIERS.map(([t, title, sym]) => { const r = this.rule(mid, t); const lo = r.row ? Math.max(f.min_rule, Math.min(r.row.minimum_seconds, r.row.maximum_seconds)) : f.default;
        const hi = r.row ? Math.max(lo, r.row.maximum_seconds) : f.default; return { t, title, sym, lo, hi, source: r.source }; });
      const tmax = Math.max(120, ...lanes.map(l => l.hi * 1.15));
      const W = Math.max(420, Math.floor((this.main.clientWidth || 700) - 24)), LBL = 120, H = 34 + lanes.length * 44;
      const x = s => LBL + (W - LBL - 14) * Math.log1p(Math.max(0, s)) / Math.log1p(tmax);
      const g = svg("svg", { width: W, height: H, viewBox: "0 0 " + W + " " + H, role: "img", "aria-label": "Timeline of a monster dying and coming back" });
      // axis
      const ticks = [0, 5, 10, 20, 60, 300, 600, 1800, 3600, 7200, 21600, 43200, 86400].filter(s => s <= tmax);
      for (const s of ticks) { g.append(svg("line", { x1: x(s), x2: x(s), y1: 18, y2: H - 4, class: "rt-grid" }), svg("text", { x: x(s), y: 12, class: "rt-tick", "text-anchor": "middle" }, s === 0 ? "dies" : dur(s))); }
      const corpse = KEEP.loot ? f.corpse_loot : f.corpse;
      lanes.forEach((l, i) => {
        const y = 30 + i * 44;
        g.append(svg("text", { x: 6, y: y + 15, class: "rt-lane" }, l.sym + " " + l.title.replace(" monsters", "")),
          svg("text", { x: 6, y: y + 29, class: "rt-src" }, { map: "rule for this map", all: "All maps rule", default: "game default" }[l.source]));
        // body on the ground
        g.append(svg("rect", { x: x(0), y: y + 6, width: x(corpse) - x(0), height: 12, class: "rt-corpse" }, svg("title", null, "The body stays " + corpse + " s")));
        // the window in which it comes back
        const lo = Math.max(l.lo, corpse), hi = Math.max(l.hi, corpse);
        if (hi - lo < 0.5) g.append(svg("rect", { x: x(lo) - 2, y: y + 2, width: 4, height: 20, class: "rt-win " + l.t }));
        else g.append(svg("rect", { x: x(lo), y: y + 2, width: Math.max(4, x(hi) - x(lo)), height: 20, rx: 3, class: "rt-win " + l.t }, svg("title", null, "Comes back between " + dur(lo) + " and " + dur(hi))));
        g.append(svg("text", { x: Math.min(W - 6, x(hi) + 6), y: y + 16, class: "rt-wtext", "text-anchor": x(hi) + 120 > W ? "end" : "start" }, lo === hi ? "back at " + dur(lo) : dur(lo) + " – " + dur(hi)));
        l.y = y;
      });
      const cursor = svg("line", { x1: x(0), x2: x(0), y1: 18, y2: H - 4, class: "rt-cursor" });
      const marks = lanes.map(l => svg("g", { class: "rt-mon " + l.t }, l.t === "elite" ? svg("rect", { x: -6, y: -6, width: 12, height: 12 }) : svg("circle", { r: 6 })));
      lanes.forEach((l, i) => { marks[i].setAttribute("transform", "translate(" + (x(0) - 12) + "," + (l.y + 12) + ")"); g.append(marks[i]); });
      g.append(cursor);
      const out = h("span", { class: "rt-result", "aria-live": "polite" });
      const play = h("button", { type: "button", class: "gw-btnx small", onclick: () => this.play(lanes, x, cursor, marks, out, tmax, corpse) }, "▶ Kill one and watch");
      const loot = h("label", { "data-help": "A body with loot stays " + f.corpse_loot + " seconds instead of " + f.corpse + "." }, h("input", { type: "checkbox", checked: KEEP.loot || null, onchange: ev => { KEEP.loot = ev.target.checked; this.drawTimeline(); } }), " it dropped loot");
      T.append(h("div", { class: "rt-tlbar" }, play, loot, out), g,
        h("div", { class: "rt-legend gw-dim" }, h("span", { class: "sw corpse" }), "body on the ground  ", h("span", { class: "sw win" }), "comes back somewhere in here  (time grows to the right, stretched at the start)"));
    },
    play(lanes, x, cursor, marks, out, tmax, corpse) {
      if (this.anim) cancelAnimationFrame(this.anim);
      const picks = lanes.map(l => Math.max(corpse, l.lo + Math.random() * (l.hi - l.lo)));
      const end = Math.min(tmax, Math.max(...picks) * 1.08), ms = 4200, t0 = performance.now();
      const toT = p => Math.expm1(p * Math.log1p(end));          // even speed on the stretched axis
      marks.forEach(m => m.classList.add("dead")); out.textContent = "";
      const step = now => {
        const p = Math.min(1, (now - t0) / ms), t = toT(p);
        cursor.setAttribute("x1", x(t)); cursor.setAttribute("x2", x(t));
        lanes.forEach((l, i) => {
          const back = t >= picks[i];
          marks[i].classList.toggle("dead", !back); marks[i].classList.toggle("gone", !back && t > corpse);
          marks[i].setAttribute("transform", "translate(" + (back ? x(picks[i]) : x(0) - 12) + "," + (l.y + 12) + ")");
        });
        out.textContent = "time " + dur(t);
        if (p < 1 && this.alive) this.anim = requestAnimationFrame(step);
        else out.textContent = lanes.map((l, i) => l.title.replace(" monsters", "") + " came back after " + dur(picks[i])).join(" · ");
      };
      this.anim = requestAnimationFrame(step);
    },

    // ---------------------------------------------------------------- tier cards
    card(mid, tier, title, sym, mons) {
      const d = this.data, f = this.facts, r = this.rule(mid, tier), own = this.rows[mid + "/" + tier];
      const state = { lo: own ? own.minimum_seconds : r.row ? r.row.minimum_seconds : 1800, hi: own ? own.maximum_seconds : r.row ? r.row.maximum_seconds : 3600, note: own ? own.note || "" : "" };
      const now = r.row ? h("span", null, h("b", null, dur(r.row.minimum_seconds) + " to " + dur(r.row.maximum_seconds)), " · ", r.source === "map" ? "this map's rule" : "the All maps rule")
        : h("span", null, h("b", null, dur(f.default)), " · game default (no rule)");
      const durField = (key, label) => {
        const v = state[key], u = UNITS.slice().reverse().find(([, k]) => v % k === 0 && v / k >= 1) || UNITS[0];
        const num = h("input", { type: "number", min: 1, step: "any", value: String(v / u[1]), "aria-label": title + " " + label, class: "rt-num" });
        const sel = h("select", { "aria-label": title + " " + label + " unit" }, UNITS.map(([n, k]) => h("option", { value: k, selected: k === u[1] || null }, n)));
        const sync = () => { state[key] = Math.round(Number(num.value) * Number(sel.value)); check(); };
        num.oninput = sync; sel.onchange = sync;
        return { el: h("label", { class: "rt-dur" }, h("span", null, label), num, sel), set(s) { const uu = UNITS.slice().reverse().find(([, k]) => s % k === 0 && s / k >= 1) || UNITS[0]; num.value = String(s / uu[1]); sel.value = String(uu[1]); state[key] = s; } };
      };
      const lo = durField("lo", "Soonest"), hi = durField("hi", "Latest");
      const err = h("div", { class: "tt-bad", role: "alert" }), prev = h("div", { class: "gw-dim" });
      const valid = () => Number.isInteger(state.lo) && Number.isInteger(state.hi) && state.lo >= f.min_rule && state.hi <= 86400 && state.lo <= state.hi;
      const save = h("button", { type: "button", class: "gw-btnx small", onclick: () => this.save(mid, tier, state) }, own ? "Save" : (mid === -1 ? "Set for all maps" : "Set for this map"));
      const remove = own ? h("button", { type: "button", class: "gw-btnx small", onclick: () => this.remove(mid, tier, title) }, "Remove rule") : null;
      const check = () => {
        const ok = valid();
        err.textContent = ok ? "" : "Use " + f.min_rule + " seconds to 24 hours, with the soonest no later than the latest.";
        prev.textContent = ok ? "Comes back " + dur(state.lo) + " to " + dur(state.hi) + " after it dies" + (state.lo < f.corpse_loot ? " (at least " + f.corpse_loot + " s after a kill with loot)" : "") + "." : "";
        save.disabled = !ok || this.busy || !d.writable;
        if (remove) remove.disabled = this.busy || !d.writable;
      };
      const presets = h("div", { class: "rt-presets" }, PRESETS.map(([t, a, b]) => h("button", { type: "button", class: "gw-btnx small", onclick: () => { lo.set(a); hi.set(b); check(); } }, t)));
      const note = h("input", { type: "text", maxlength: 200, value: state.note, placeholder: "Note (why)", "aria-label": title + " note", class: "rt-note", oninput: ev => { state.note = ev.target.value; } });
      const list = this.monList(mons, tier);
      const c = h("div", { class: "rt-card " + tier },
        h("div", { class: "rt-ctitle" }, h("span", { class: "sym" }, sym), title, h("span", { class: "rt-now" }, now)),
        presets, h("div", { class: "rt-edit" }, lo.el, hi.el, note), h("div", { class: "rt-acts" }, save, remove, prev, err), list);
      check();
      return c;
    },
    monList(mons, tier) {
      if (KEEP.map === -1) return h("p", { class: "gw-dim" }, "Applies on every map that has no rule of its own for this tier.");
      if (!mons) return h("p", { class: "gw-dim" }, "loading monsters ...");
      if (mons.error) return h("p", { class: "tt-bad" }, mons.error);
      const ms = (mons.tiers || {})[tier] || [];
      if (!ms.length) return h("p", { class: "gw-dim" }, "No " + tier + " monsters on this map.");
      const total = ms.reduce((a, m) => a + (m.own ? 0 : m.count), 0);
      return h("div", { class: "rt-mons" }, h("div", { class: "gw-dim" }, "The rule covers " + total + " spawns:"),
        h("table", null, ms.map(m => h("tr", { class: m.own ? "own" : null, "data-help": m.why || null },
          h("td", null, m.name), h("td", { class: "n" }, "×" + m.count), h("td", { class: "o" }, m.own ? "own timer: " + m.own : "")))));
    },
    bossCard(mons) {
      const ms = mons && mons.tiers ? mons.tiers.boss || [] : [];
      return h("div", { class: "rt-card boss" }, h("div", { class: "rt-ctitle" }, h("span", { class: "sym" }, "★"), "Bosses", h("span", { class: "rt-now" }, "never changed by a rule")),
        h("p", { class: "gw-dim" }, "World bosses and other bosses keep their own timers (world boss times are on Server rates)."),
        ms.length ? h("div", { class: "rt-mons" }, h("table", null, ms.map(m => h("tr", { class: "own" }, h("td", null, m.name), h("td", { class: "n" }, "×" + m.count))))) : null);
    },

    // ---------------------------------------------------------------- writes (the shared routes: checks, change record, Undo)
    async save(mid, tier, state) {
      await this.write("save", { map_id: mid, tier, minimum_seconds: state.lo, maximum_seconds: state.hi, note: state.note, version: this.data.version });
    },
    async remove(mid, tier, title) {
      const yes = await GW.confirm({ title: "Remove rule", message: "Remove the rule for " + title.toLowerCase() + " on " + (mid === -1 ? "all maps" : "this map") + "? They then use " + (mid === -1 ? "the game default" : "the All maps rule or the game default") + ".", ok: "Remove", danger: true });
      if (yes) await this.write("delete", { map_id: mid, tier, version: this.data.version });
    },
    async write(route, payload) {
      if (this.busy || !this.data.writable) return;
      this.busy = true;
      try {
        const r = await this.ctx.api(route, payload);
        const reload = route === "reload" ? r : r.reload;
        this.notice = reload || null;
        if (route !== "reload") GW.writeDone(r, "Respawn rule saved");
        await this.load();
      } catch (e) { const a = await GW.writeError(e); if (a === "conflict") await this.load(); }
      finally { this.busy = false; }
    },
  });
})();
