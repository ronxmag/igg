/* static/modules/gates.js - Times & gates (the admin B6, 8 Dec 2026: "too much messy information, too much to read").
   One screen: every transporter destination, battlefield, instance and event as one line on a week timeline (when it is
   open), with its level band and an open / closed light. Click a line for everything else on the right: edit the levels,
   the opening times and the GM rule, see what players are told and where the default comes from.
   Saves are the same as before (POST gates/save: level_band_overrides + event_schedule_overrides, read by the game within
   15 seconds). Backend: modules/gates.py, which reads the server's own description (GET /gate-content). Times are realm
   time (AEST on live). */
(function () {
  "use strict";
  const GW = window.GW, h = GW.h;
  const DAYS = ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"];
  const WEEK = [1, 2, 3, 4, 5, 6, 0];                  // the timeline runs Monday to Sunday
  const MODES = [["compiled", "Default"], ["always", "Always open"], ["closed", "Closed"], ["windows", "Custom times"]];
  const GROUPS = ["Transporter", "Battlefield", "Instance", "Event"];
  const hm = m => String(Math.floor(m / 60) % 24).padStart(2, "0") + ":" + String(m % 60).padStart(2, "0");
  const toMin = s => { const m = /^(\d{1,2}):(\d{2})$/.exec(String(s).trim()); return m && Number(m[1]) < 24 && Number(m[2]) < 60 ? Number(m[1]) * 60 + Number(m[2]) : NaN; };
  const lv = v => (v >= 200 ? "200" : String(v));
  const win = w => DAYS[w.day] + " " + hm(w.start_minute) + "-" + hm((w.start_minute + w.duration_minutes) % 1440);
  const shifted = (w, hours) => { const t = (w.day * 1440 + w.start_minute + hours * 60 + 10080) % 10080; return DAYS[Math.floor(t / 1440)] + " " + hm(t % 1440); };
  const KEEP = { group: "all", q: "", edited: false, sel: null };

  /* What the timeline draws for one gate: {kind: always|closed|windows|text, windows, label}. */
  function schedule(g, override) {
    const e = g.effective || {};
    if (override) return override;
    if (e.schedule_mode === "always") return { kind: "always", windows: [], label: "always open (set here)" };
    if (e.schedule_mode === "closed") return { kind: "closed", windows: [], label: "closed (set here)" };
    if (e.windows_apply) return { kind: "windows", windows: g.window_rows.filter(w => w.day >= 0), label: "custom times" };
    if (g.compiled.windows.length) return { kind: "windows", windows: g.compiled.windows, label: g.compiled.schedule };
    const s = String(g.compiled.schedule || "");
    if (/^always/i.test(s)) return { kind: "always", windows: [], label: s };
    return { kind: "text", windows: [], label: s };
  }
  /* week position 0..10080 of a (day, minute) on the Monday-first strip */
  const pos = (day, minute) => WEEK.indexOf(day) * 1440 + minute;
  function segments(windows) {        // split a window that passes midnight or the end of Sunday
    const out = [];
    for (const w of windows) {
      let start = pos(w.day, w.start_minute), left = Math.min(w.duration_minutes, 10080);
      while (left > 0) { const room = 10080 - start, n = Math.min(left, room); out.push([start, n]); left -= n; start = 0; }
    }
    return out;
  }
  function nowPos(D) {
    const m = /^(\w{3}) \S+ (\d{2}):(\d{2})/.exec(D.realm_time || "");
    return m && DAYS.includes(m[1]) ? pos(DAYS.indexOf(m[1]), Number(m[2]) * 60 + Number(m[3])) : null;
  }

  GW.module("gates", {
    async mount(el, ctx) {
      const page = this;
      page.root = h("div", { class: "gw-gt" });
      el.append(page.root);
      async function load() {
        let D;
        try { D = await ctx.api("overview"); } catch (e) { GW.clear(page.root).append(h("p", { class: "tt-bad" }, e.message)); return; }
        draw(D);
      }
      function draw(D) {
        const root = GW.clear(page.root);
        const ai = D.applies_info || {};
        const chip = a => (a ? GW.appliesChip(a.chip, a.chip_text) : null);
        // ---- top line: realm time, GM rule, how saves apply
        root.append(h("div", { class: "gw-gt-top" },
          h("span", null, "Server time ", h("b", null, D.realm_time || "?"), " ", h("span", { class: "gw-dim" }, D.time_zone || "AEST")),
          h("span", { "data-help": "gm.obey_gates on Server rates. 0 = GMs skip the gates marked 'GM skips'." }, "GMs: ", h("b", null, String(D.gm_obey_gates).startsWith("1") ? "obey every gate" : "skip the gates marked GM skips"), " ", chip(ai["gm.obey_gates"])),
          h("span", null, "Your changes: ", chip(ai.level_band_overrides || { chip: "hot_reload", chip_text: "within 15 seconds" })),
          h("span", { class: "gw-dim" }, "Players' own client texts change only with a client release.")));
        if (!D.ready) root.append(h("p", { class: "tt-bad", role: "alert" }, D.why_missing));
        if (!D.gates || !D.gates.length) return;
        // ---- filters
        const counts = {}; for (const g of D.gates) counts[g.group] = (counts[g.group] || 0) + 1;
        const bar = h("div", { class: "gw-gt-bar" },
          h("span", { class: "gw-gt-groups", role: "tablist" }, [["all", "All"]].concat(GROUPS.filter(x => counts[x]).map(x => [x, x + "s"])).map(([k, t]) =>
            h("button", { type: "button", role: "tab", class: "gw-btnx small" + (KEEP.group === k ? " on" : ""), "aria-selected": KEEP.group === k ? "true" : "false",
              onclick: () => { KEEP.group = k; draw(D); } }, t + (k === "all" ? " (" + D.gates.length + ")" : " (" + counts[k] + ")")))),
          h("input", { type: "search", placeholder: "Find (name or map)", value: KEEP.q, "aria-label": "Find a gate", oninput: e => { KEEP.q = e.target.value.toLowerCase(); paintRows(); } }),
          h("label", { "data-help": "Only gates you changed (a level, opening or GM row, or custom times)." }, h("input", { type: "checkbox", checked: KEEP.edited || null, onchange: e => { KEEP.edited = e.target.checked; paintRows(); } }), " changed only"),
          h("span", { class: "gw-gt-legend" }, h("i", { class: "k open" }), "open", h("i", { class: "k always" }), "always", h("i", { class: "k closed" }), "closed", h("i", { class: "k text" }), "rule in words", h("i", { class: "k now" }), "now"));
        // ---- timeline + details
        const list = h("div", { class: "gw-gt-list", role: "list" });
        const side = h("aside", { class: "gw-gt-side", "aria-live": "polite" });
        root.append(bar, h("div", { class: "gw-gt-main" }, h("div", { class: "gw-gt-tl" }, head(D), list), side));
        const now = nowPos(D);
        const lines = new Map();

        function row(g) {
          const sc = schedule(g), edited = !!g.row || g.window_rows.length > 0;
          const strip = h("div", { class: "gw-gt-strip" });
          paintStrip(strip, sc, now);
          const band = g.has_level_band ? g.effective.minimum + "-" + lv(g.effective.maximum) : "any";
          const r = h("div", { class: "gw-gt-row" + (edited ? " edited" : "") + (KEEP.sel === g.key ? " on" : ""), role: "listitem", tabindex: 0,
            title: g.name + "\n" + sc.label + (g.next_opening ? "\nNext opening: " + g.next_opening : ""),
            onclick: () => select(g), onkeydown: ev => { if (ev.key === "Enter") select(g); } },
            h("span", { class: "gw-gt-light " + (g.open_now ? "open" : "shut"), "aria-label": g.open_now ? "open now" : "closed now" }),
            h("span", { class: "gw-gt-name" }, g.name.replace(/ \(map \d+\)$/, ""), edited ? h("span", { class: "gw-gt-ed", title: "changed here" }, "●") : null),
            h("span", { class: "gw-gt-band" + (g.effective.minimum_source !== "compiled" || g.effective.maximum_source !== "compiled" ? " set" : "") }, band),
            strip);
          r._strip = strip; r._g = g;
          lines.set(g.key, r);
          return r;
        }
        function paintRows() {
          GW.clear(list);
          for (const grp of GROUPS) {
            if (KEEP.group !== "all" && KEEP.group !== grp) continue;
            const gs = D.gates.filter(g => g.group === grp && (!KEEP.q || (g.name + " " + g.key + " " + g.buttons).toLowerCase().includes(KEEP.q)) &&
              (!KEEP.edited || g.row || g.window_rows.length));
            if (!gs.length) continue;
            if (KEEP.group === "all") list.append(h("div", { class: "gw-gt-ghead" }, grp + "s"));
            for (const g of gs) list.append(row(g));
          }
          if (!list.children.length) list.append(h("p", { class: "gw-dim" }, "Nothing matches."));
        }
        function select(g) {
          const was = KEEP.sel && lines.get(KEEP.sel);
          if (was && was._g !== g) paintStrip(was._strip, schedule(was._g), now);     // drop an unsaved preview
          KEEP.sel = g.key;
          for (const r of lines.values()) r.classList.toggle("on", r._g === g);
          details(g);
        }

        // ---- the right panel: one gate
        function details(g) {
          GW.clear(side);
          if (!g) {
            side.append(h("h3", null, "Click a line"),
              h("p", { class: "gw-dim" }, "Each line is a place players can go: a transporter destination, a battlefield, an instance or an event. The coloured bar shows when it is open across the week (server time); the number is the level band."),
              relatedBox("all"));
            return;
          }
          const r = g.row || {}, dis = !D.ready || null;
          const mn = h("input", { type: "number", min: 1, max: 200, value: r.minimum ?? "", placeholder: lv(g.compiled.minimum), class: "gw-gt-num", "aria-label": "Minimum level", disabled: dis || !g.has_level_band || null });
          const mx = h("input", { type: "number", min: 1, max: 200, value: r.maximum ?? "", placeholder: lv(g.compiled.maximum), class: "gw-gt-num", "aria-label": "Maximum level", disabled: dis || !g.has_level_band || null });
          const startMode = r.schedule_mode || (g.rows_alone_switch_windows && g.window_rows.length ? "windows" : "compiled");
          const mode = h("select", { "aria-label": "Opening", disabled: dis }, MODES.map(([v, t]) => h("option", { value: v, selected: v === startMode ? "" : null }, t)));
          const ed = windowEditor(g.window_rows.length ? g.window_rows : g.compiled.windows, preview);
          const gm = h("select", { "aria-label": "GM skips", disabled: dis || !g.supports_gm_bypass || null },
            [["", "Default (" + (g.compiled.gm_bypass ? "yes" : "no") + ")"], ["true", "Yes"], ["false", "No"]].map(([v, t]) => h("option", { value: v, selected: String(r.gm_bypass ?? "") === v ? "" : null }, t)));
          const note = h("input", { type: "text", maxlength: 200, value: g.note || "", placeholder: "note (why)", class: "gw-gt-note", "aria-label": "Note", disabled: dis });
          const warn = h("div", { class: "tt-bad gw-gt-warn", role: "alert" });
          const showEd = () => { ed.style.display = mode.value === "windows" ? "" : "none"; preview(); };
          mode.onchange = showEd;
          mn.oninput = mx.oninput = () => {
            const lo = mn.value === "" ? g.compiled.minimum : Number(mn.value), hi = mx.value === "" ? g.compiled.maximum : Number(mx.value);
            warn.textContent = lo > hi ? "Minimum above maximum: nobody could enter." : (lo < 1 || hi > 200) ? "Levels are 1-200." : "";
          };
          function preview() {      // the line on the timeline shows what Save would do
            const line = lines.get(g.key); if (!line) return;
            const m = mode.value;
            const sc = m === "always" ? { kind: "always", windows: [] } : m === "closed" ? { kind: "closed", windows: [] } :
              m === "windows" ? { kind: "windows", windows: ed.read().filter(w => !Number.isNaN(w.start_minute) && w.duration_minutes > 0) } :
                schedule(Object.assign({}, g, { effective: Object.assign({}, g.effective, { schedule_mode: "compiled", windows_apply: false }) }));
            paintStrip(line._strip, sc, now);
          }
          const save = async reset => {
            const windows = mode.value === "windows" ? ed.read() : [];
            if (windows.some(w => Number.isNaN(w.start_minute))) { warn.textContent = "Times are HH:MM (24-hour)."; return; }
            const req = reset ? { gate: g.key, reset: true, version: g.version } : {
              gate: g.key, version: g.version, note: note.value,
              minimum_level: mn.value === "" ? null : Number(mn.value), maximum_level: mx.value === "" ? null : Number(mx.value),
              schedule_mode: mode.value, gm_bypass: gm.value === "" ? null : gm.value === "true", windows };
            try { GW.writeDone(await ctx.api("save", req), reset ? g.name + " back to the defaults" : g.name + " saved (the game reads it within 15 s)"); await load(); }
            catch (e) { if (await GW.writeError(e) === "conflict") await load(); }
          };
          const e = g.effective, edited = !!g.row || g.window_rows.length > 0;
          const sc = schedule(g);
          const times = (sc.windows || []).filter(w => w.day >= 0);
          side.append(
            h("div", { class: "gw-gt-title" }, h("span", { class: "gw-gt-light " + (g.open_now ? "open" : "shut") }), h("h3", null, g.name)),
            h("div", { class: "gw-dim" }, g.group + " · " + g.key + (g.buttons && g.buttons !== "none" ? " · NPC buttons " + g.buttons : "")),
            h("p", null, g.open_now ? h("b", { class: "gw-good" }, "Open now") : h("b", null, "Closed now"), g.next_opening ? " · next opening " + g.next_opening : "",
              " · ", sc.kind === "windows" ? times.length + " opening" + (times.length === 1 ? "" : "s") + " a week" : sc.label),
            h("div", { class: "gw-gt-form" },
              h("label", null, "Levels"), h("span", null, mn, " to ", mx, " ", chip(ai.level_band_overrides), g.has_level_band ? h("div", { class: "gw-dim" }, "empty = default " + g.compiled.minimum + "-" + lv(g.compiled.maximum)) : h("div", { class: "gw-dim" }, "no level band (a schedule only)")),
              h("label", null, "Opening"), h("span", null, mode, " ", chip(ai.event_schedule_overrides), h("div", { class: "gw-dim" }, "default: " + g.compiled.schedule + " ", chip(ai.compiled_gates))),
              h("span"), h("div", { class: "gw-gt-edwrap" }, ed),
              h("label", null, "GM skips"), h("span", null, gm, " ", chip(ai.level_band_overrides), g.supports_gm_bypass ? null : h("div", { class: "gw-dim" }, "the server checks every party member here")),
              h("label", null, "Note"), note),
            warn,
            h("div", { class: "gw-gt-actions" },
              h("button", { class: "gw-btnx", type: "button", disabled: dis, onclick: () => save(false) }, "Save"),
              edited ? h("button", { class: "gw-btnx", type: "button", disabled: dis, onclick: () => save(true) }, "Back to defaults") : null,
              chip(ai.level_band_overrides)),
            h("details", { class: "gw-gt-more", open: edited || null }, h("summary", null, "What players see, and where the default comes from"),
              h("dl", null,
                h("dt", null, "Players are told"), h("dd", null, g.client_text || "-", " ", chip(ai.client_text)),
                edited && (e.minimum !== g.compiled.minimum || e.maximum !== g.compiled.maximum || e.schedule_mode !== "compiled")
                  ? h("dd", { class: "tt-bad" }, "Changed here: players still see the text above until a client release.") : null,
                h("dt", null, "In force now"), h("dd", null, (g.has_level_band ? "Lv " + e.minimum + "-" + lv(e.maximum) + " (from " + e.minimum_source + " / " + e.maximum_source + ")" : "no level band") + " · opening " + e.schedule_mode + (e.windows_apply ? " (custom times)" : "") + " · GMs " + (e.gm_skips ? "skip" : "obey")),
                times.length ? h("dt", null, "Opening times (server time)") : null,
                times.length ? h("dd", null, times.map(win).join(", ")) : null,
                times.length ? h("dt", null, "The same times elsewhere") : null,
                times.length ? h("dd", { class: "gw-dim" }, "Manila (UTC+8): " + times.map(w => shifted(w, -2)).join(", ")) : null,
                times.length ? h("dd", { class: "gw-dim" }, "IGG guide (GMT-5): " + times.map(w => shifted(w, -15)).join(", ")) : null,
                h("dt", null, "Default from"), h("dd", null, g.evidence || "-", " ", chip(ai.compiled_gates)))),
            relatedBox(g.group === "Battlefield" ? "battlefield" : g.key === "event.troy" ? "event" : null));
          showEd();
        }
        function relatedBox(which) {
          const rows = which ? (D.related || {})[which] || [] : [];
          if (!rows.length) return null;
          return h("div", { class: "gw-gt-related" }, h("h4", null, which === "all" ? "Switches on Server rates" : "Also moves these times (Server rates)"),
            h("table", null, h("tbody", null, rows.map(x => h("tr", null, h("td", null, h("a", { href: "#/rates" }, x.key)), h("td", { class: "num" }, x.value ?? "-"),
              h("td", { class: "gw-dim" }, x.what), h("td", null, GW.appliesChip(x.chip, x.chip_text)))))));
        }
        paintRows();
        const keep = KEEP.sel && D.gates.find(g => g.key === KEEP.sel);
        if (keep) select(keep); else details(null);
      }

      function head(D) {
        const now = nowPos(D);
        return h("div", { class: "gw-gt-row gw-gt-head", "aria-hidden": "true" }, h("span"), h("span", { class: "gw-gt-name" }, "Where"), h("span", { class: "gw-gt-band" }, "Levels"),
          h("div", { class: "gw-gt-strip days" }, WEEK.map((d, i) => h("span", { class: "day", style: "left:" + (i / 7 * 100) + "%;width:" + (100 / 7) + "%" }, DAYS[d])),
            now !== null ? h("i", { class: "now", style: "left:" + (now / 10080 * 100) + "%" }) : null));
      }
      function paintStrip(strip, sc, now) {
        GW.clear(strip);
        for (let i = 1; i < 7; i++) strip.append(h("i", { class: "daysep", style: "left:" + (i / 7 * 100) + "%" }));
        if (sc.kind === "always") strip.append(h("b", { class: "seg always", style: "left:0;width:100%" }));
        else if (sc.kind === "closed") strip.append(h("b", { class: "seg closed", style: "left:0;width:100%" }));
        else if (sc.kind === "text") strip.append(h("b", { class: "seg text", style: "left:0;width:100%" }, h("span", null, sc.label)));
        else for (const [s, n] of segments(sc.windows)) strip.append(h("b", { class: "seg open", style: "left:" + (s / 10080 * 100) + "%;width:" + Math.max(0.25, n / 10080 * 100) + "%" }));
        if (now !== null) strip.append(h("i", { class: "now", style: "left:" + (now / 10080 * 100) + "%" }));
      }
      function windowEditor(initial, onChange) {
        const box = h("div", { class: "gw-gt-windows" });
        const list = h("div");
        const rows = [];
        const add = w => {
          const day = h("select", { "aria-label": "Day" }, WEEK.map(i => h("option", { value: i, selected: w && w.day === i ? "" : null }, DAYS[i])));
          const start = h("input", { type: "text", value: w ? hm(w.start_minute) : "20:00", size: 5, "aria-label": "Start (server time)" });
          const len = h("input", { type: "number", min: 1, max: 1440, value: w ? w.duration_minutes : 60, class: "gw-gt-num", "aria-label": "Length in minutes" });
          const r = { day, start, len, el: null };
          r.el = h("div", { class: "gw-gt-win" }, day, " ", start, " for ", len, " min ",
            h("button", { class: "gw-linkbtn", type: "button", "aria-label": "Remove this opening", onclick: () => { r.el.remove(); rows.splice(rows.indexOf(r), 1); onChange(); } }, "×"));
          for (const x of [day, start, len]) x.addEventListener("input", onChange);
          rows.push(r); list.append(r.el);
        };
        box.append(list, h("div", { class: "gw-gt-winbar" },
          h("button", { class: "gw-btnx small", type: "button", onclick: () => { add(null); onChange(); } }, "Add an opening"),
          h("button", { class: "gw-btnx small", type: "button", "data-help": "The same start and length on all 7 days.", onclick: () => {
            const f = rows[0] ? { start_minute: toMin(rows[0].start.value), duration_minutes: Number(rows[0].len.value) } : { start_minute: 1200, duration_minutes: 60 };
            if (Number.isNaN(f.start_minute)) return;
            for (const r of rows.slice()) r.el.remove(); rows.length = 0;
            for (const d of WEEK) add({ day: d, start_minute: f.start_minute, duration_minutes: f.duration_minutes });
            onChange(); } }, "Every day like the first")));
        (initial || []).filter(w => w.day >= 0).forEach(add);
        box.read = () => rows.map(r => ({ day: Number(r.day.value), start_minute: toMin(r.start.value), duration_minutes: Number(r.len.value) }));
        return box;
      }
      await load();
    }
  });
})();
