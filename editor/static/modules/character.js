/* static/modules/character.js - the "Character" page: the in-game character window (C) with every stored value
   editable, the wallet, talents, zodiac, a map + minimap position picker, and the character's ACCOUNT (new accounts,
   rename, password, e-mail, donator tier, ban, battle pass, characters, delete).
   Backend: modules/character.py. Contract: MODULES.md. Database and client text is inserted as text, never HTML. */
(function () {
  "use strict";
  const GW = window.GW, h = GW.h;
  const F = c => "character_base." + c;
  const CAMP_CLASS = { 0: "gw-camp-sparta", 1: "gw-camp-athens" };
  const LIVE_LABEL = "applied now by the running server";
  const fmt = n => (n === null || n === undefined || n === "") ? "" : Number(n).toLocaleString("en-US");
  const num = v => (v === null || v === undefined || v === "") ? null : Number(v);
  // Columns compared as text. Number("TestChar") is NaN, and String(NaN) === String(NaN) made every rename (and gender
  // change) look like "no change": set() dropped it and nothing was saved (the admin 2026-11-02, "renaming doesn't work").
  const TEXT_COLS = new Set(["name", "gender"]);
  function sameValue(col, orig, v) {
    if (v === null || v === undefined) return orig === null || orig === undefined;
    if (orig === null || orig === undefined) return false;
    if (orig === v) return true;
    if (TEXT_COLS.has(col)) return String(orig) === String(v);
    const a = num(orig), b = num(v);
    if (Number.isFinite(a) && Number.isFinite(b)) return a === b;   // "10000" from an input equals the stored 10000
    return String(orig) === String(v);
  }
  function when(t) { if (!t) return "never"; const d = new Date(t); return isNaN(d) ? String(t) : d.toLocaleString(); }

  // ---------------------------------------------------------------- minimap projection (MAP-FORMATS.md s.8, 512 px space)
  function scales(xi, zi) { return zi >= 0 ? [0.57, 0.54] : (xi <= 0 ? [0.57, 0.57] : [0.58, 0.57]); }
  function w2m(x, z) {
    const xi = Math.trunc(x), zi = Math.trunc(z), s = scales(xi, zi), X = xi * s[0], Z = zi * s[1];
    return [256 + (X + Z) / Math.SQRT2, 260 + (X - Z) / Math.SQRT2];
  }
  function m2w(px, py) {
    const a = px - 256, b = 260 - py, X = (a - b) / Math.SQRT2, Z = (a + b) / Math.SQRT2;
    const s = scales(X, Z);
    return [Math.max(-256, Math.min(256, X / s[0])), Math.max(-256, Math.min(256, Z / s[1]))];
  }

  GW.module("character", {
    async mount(el, ctx) {
      this.el = el; this.ctx = ctx; this.cid = ctx.cid;
      this.pending = {};            // column -> new value
      this.fields = {};             // column -> {el, live, editable}
      let saved = null;
      try { saved = sessionStorage.getItem("gw-ch-tab"); } catch (e) { /* storage blocked */ }
      this.tab = ["sheet", "position", "account", "diagnostics"].includes(ctx.route[0]) ? ctx.route[0] : (["sheet", "position", "account", "diagnostics"].includes(saved) ? saved : "sheet");
      this.banner = GW.onlineBanner(ctx.cid, { onState: st => { this.online = st; this.applyLock(); } });
      this.tabs = h("div", { class: "gw-ch-tabs", role: "tablist" });
      this.body = h("div", { class: "gw-ch-body" });
      this.bar = GW.saveBar({ title: "Save these changes?", onSave: () => this.save(), onDiscard: () => this.reload() });
      this.last = h("div", { class: "gw-ch-last" });
      el.append(this.banner, GW.loginCheckBanner(ctx.cid), this.tabs, this.last, this.body, this.bar.el);
      this.offChange = GW.on("change", () => { if (this.tab === "account" && this.acct) this.showAccount(this.acct.id, true); });
      await this.reload();
    },
    unmount() { if (this.offChange) this.offChange(); },

    // ---------------------------------------------------------------- data
    async reload() {
      try { this.d = await this.ctx.api("sheet/" + this.cid); }
      catch (e) { GW.clear(this.body).append(h("div", { class: "tt-bad" }, e.message)); return; }
      this.online = this.d.online;
      this.pending = {};
      this.allowNewModels = false;
      this.bar.clear();
      this.drawTabs();
      this.draw();
    },
    drawTabs() {
      const T = [["diagnostics", "Login problems", "Check saved character data and recent session endings."], ["sheet", "Character", "The character window (C): faith, title, honour, level, EXP, HP / MP, wallet, talents, zodiac, looks."],
        ["position", "Position", "Where the character is: the map and the X / Z point, picked on the client's minimap."],
        ["account", "Account", "The login this character belongs to, every other account, new accounts, password, donator tier, battle pass, ban and delete."]];
      GW.clear(this.tabs).append(...T.map(([k, label, help]) => h("button", { class: "gw-tabx" + (this.tab === k ? " on" : ""), type: "button", role: "tab",
        "aria-selected": this.tab === k ? "true" : "false", "data-help": help, onclick: () => { if (this.tab === k) return; this.tab = k; try { sessionStorage.setItem("gw-ch-tab", k); } catch (e) { /* storage blocked */ } history.replaceState(null, "", "#/character/" + this.cid + "/" + k); this.drawTabs(); this.draw(); } }, label)));
    },
    draw() {
      this.fields = {};
      this.lookRedraw = [];
      GW.clear(this.body);
      if (!this.d.writable) this.body.append(h("div", { class: "gw-online warn" }, "This editor is read-only for database " + this.d.database + ": you can look, not change."));
      if (this.tab === "diagnostics") this.drawDiagnostics();
      else if (this.tab === "position") this.drawPosition();
      else if (this.tab === "account") this.drawAccountTab();
      else this.drawSheet();
      this.applyLock();
    },

    async drawDiagnostics() {
      const box = h("div", { class: "gw-ch-panel" }, "Checking character data…");
      this.body.append(box);
      try {
        const d = await this.ctx.api("diagnostics/" + this.cid);
        if (this.tab !== "diagnostics" || !box.isConnected) return;
        GW.clear(box).append(h("h3", {}, "Login problems"),
          h("button", { class: "gw-btnx", type: "button", onclick: () => this.draw() }, "Refresh"),
          h("p", {}, d.note), h("p", {}, d.recovery), h("h4", {}, "Saved data checks"));
        if (!d.findings.length) box.append(h("p", {}, "No problems found in the saved character."));
        for (const f of d.findings) box.append(h("p", { class: f.severity === "error" ? "tt-bad" : "gw-dim" }, (f.severity || "warning") + " · " + (f.where || "") + ": " + f.msg));
        box.append(h("h4", {}, "Recent editor changes"));
        if (!d.recent_edits.length) box.append(h("p", {}, "No recent editor changes found for this character."));
        for (const change of d.recent_edits) {
          const undo = change.can_undo ? h("button", { class: "gw-btnx small", type: "button", onclick: async () => {
            if (!await GW.confirm({ title: "Undo this specific edit?", message: change.action + "\n\nA backup is saved first. The server refuses Undo if the character is online or related data changed. This does not restore an entire character.", ok: "Undo edit" })) return;
            undo.disabled = true;
            try { const result = await GW.api("/api/undo", { change: change.id }); this.done(result); await this.reload(); }
            catch (e) { GW.status(e.message, "err"); }
            finally { undo.disabled = false; }
          } }, "Undo edit") : null;
          box.append(h("div", { class: "gw-frame-simplewindow gw-ch-panel" },
            h("b", {}, change.action), h("p", { class: "gw-dim" }, change.time + " UTC · " + change.id + (change.undone ? " · undone" : "")), undo));
        }
        box.append(h("h4", {}, "Recent session endings (newest first)"));
        if (!d.sessions.length) box.append(h("p", {}, "No recent logins recorded."));
        for (const r of d.sessions) box.append(h("div", { class: "gw-frame-simplewindow gw-ch-panel" },
          h("p", {}, new Date(r["utc-seconds"] * 1000).toLocaleString()),
          h("b", {}, r.ended_before_ready ? "Ended before world-ready" : "Reached world-ready"),
          h("p", {}, "Reason: " + r.reason + "; error: " + r.error + "; transport: " + r["transport-error"] + "; duration: " + (r["duration-ms"] / 1000).toFixed(1) + " s"),
          h("p", {}, "Last received opcode " + r["last-opcode"] + "; last completed send " + r["last-send-opcode"] + " (" + r["last-send-bytes"] + " bytes). Client ready: " + r["client-ready"] + "; UI ready: " + r["ui-ready"] + ".")));
      } catch (e) { GW.clear(box).append(h("p", { class: "tt-bad" }, e.message)); }
    },

    // ---------------------------------------------------------------- edit plumbing
    // which columns can be edited right now: offline -> all editable ones; online -> only the ones the server changes live
    canEdit(col) {
      col = { points: "Pos_X", fighter_job_lv_quick: "fighter_job_lv", _base_reset: "MaxHP" }[col] || col;     // helper controls of a column
      const f = this.d.fields[col];
      if (!this.d.writable || !f || !f.editable) return { ok: false, why: f && f.why ? "Read-only: " + f.why : "read-only" };
      const st = this.online || {};
      if (!st.online) return { ok: true };
      if ((st.live_fields || []).includes(col)) return { ok: true, live: true };
      return { ok: false, why: st.capabilities ? "The game server cannot change this live: log the character out to edit it (Kick on the banner)."
        : "This game server cannot change an online character; log the character out to edit this." };
    },
    applyLock() {
      if (!this.d) return;
      for (const [col, f] of Object.entries(this.fields)) {
        const c = this.canEdit(col);
        const el = f.el;
        el.classList.toggle("gw-ch-locked", !c.ok);
        for (const x of el.querySelectorAll("input, select, button.gw-ch-edit")) x.disabled = !c.ok;
        if (!c.ok) el.dataset.help = c.why; else delete el.dataset.help;
        if (f.liveChip) f.liveChip.classList.toggle("hidden", !c.live);
      }
    },
    reg(col, el) {
      const liveChip = h("span", { class: "gw-chip now hidden", "data-help": "The character is online and the running game server applies this field at once: the player sees it in game." }, "live");
      el.append(liveChip);
      this.fields[col] = { el, liveChip };
      return el;
    },
    set(col, v) {
      const orig = this.d.base[col];
      if (sameValue(col, orig, v)) { delete this.pending[col]; this.bar.unset(col); }
      else {
        this.pending[col] = v;
        const f = this.d.fields[col] || {};
        const c = this.canEdit(col);
        this.bar.set(col, { label: f.label || col, from: this.show(col, orig), to: this.show(col, v), field: F(col), applies: c.live ? "live" : "next_login" });
      }
    },
    show(col, v) {
      if (v === null || v === undefined) return "(none)";
      const n = this.d.names;
      if (col === "Map") return (GW.catalog.loadedRow("map", v) || {}).name ? GW.catalog.loadedRow("map", v).name + " #" + v : "#" + v;
      if (col === "belief") return ((GW.catalog.loadedRow("faith", v) || {}).name || "faith") + " #" + v;
      if (col === "zodiac_type") return ((GW.catalog.loadedRow("zodiac_sign", v) || {}).name || "sign") + " #" + v;
      if (col === "selected_title_id") return Number(v) ? ((GW.catalog.loadedRow("title", v) || {}).name || "title") + " #" + v : "none";
      if (col === "fighter_level_sealed") return v ? "sealed" : "not sealed";
      if (typeof v === "boolean" || typeof v === "string" && isNaN(Number(v))) return String(v);
      void n;
      return Number(v);
    },
    // a number field bound to a character_base column (glossary range, help, applies chip, live chip)
    nf(col, opts) {
      // W4A: the legal range (sheet.limits, with its source) unless the caller gives one
      const lim = (this.d.limits || {})[col];
      // a stored value above the game limit (earned under higher rates) is shown as it is, never forced down
      if (lim && !(opts && ("min" in opts || "max" in opts))) opts = Object.assign({ min: lim.min, max: Math.max(lim.max, num(this.d.base[col]) || 0) }, opts || {});
      const o = Object.assign({ field: F(col), value: num(this.d.base[col]), onChange: (v, ok) => { if (ok && v !== null) this.set(col, v); else if (v === null) this.set(col, this.d.base[col]); if (o.after) o.after(v, ok); } }, opts || {});
      const preciseCounter = ["fighter_job_exp", "Money", "Stone", "BindingGold", "medusa_honor_points", "exchange_point", "exchange_medal", "SkillPoint", "zodiac_energy", "consortia_contribute"].includes(col);
      if (preciseCounter) o.slider = false;
      const el = GW.numberField(o);
      if (preciseCounter) {
        let expanded = false;
        const toggle = h("button", { class: "gw-btnx small", type: "button", "data-help": "Enter exact values in the number box. Full-range sliders can make large changes quickly. Displayed limits describe supported storage/wire values, not recommended progression targets.", onclick: () => { expanded = !expanded; el.setSlider(expanded); toggle.textContent = expanded ? "Hide slider" : "Show slider"; } }, "Show slider");
        el.append(toggle);
      }
      el.classList.add("gw-ch-nf");
      if (lim && lim.why && Number(lim.max) < 2147483647) el.append(h("span", { class: "gw-ch-limit gw-dim", "data-help": "Legal range " + fmt(lim.min) + " .. " + fmt(lim.max) + ": " + lim.why }, "max " + fmt(lim.max)));
      return this.reg(col, el);
    },
    // ---- W4A: faction / gender / class change (plan -> confirm -> apply)
    async identity(op, target) {
      const b = this.d.base, cid = this.cid;
      if (this.online && this.online.online) { await GW.alert(b.name + " is online. Log the character out (Kick on the banner) first.", "Cannot change now"); return; }
      if (op === "class" && target === undefined) {
        const I = (this.d.identity || {}).classes || {};
        const pick = h("select", { class: "gw-ch-input", "aria-label": "New class" }, Object.entries(I).filter(([k]) => Number(k) !== Number(b.profession)).map(([k, v]) => h("option", { value: k }, v)));
        if (!await GW.confirm({ title: "Change class", el: h("div", { class: "gw-mod-character" }, h("p", null, b.name + " is a " + I[b.profession] + ". New class:"), pick), ok: "Next" })) return;
        target = Number(pick.value);
      }
      let plan;
      try { plan = await this.ctx.api("identity/" + cid, { op, target }); } catch (e) { await GW.writeError(e); return; }
      const ok = !plan.blockers.length;
      const go = await GW.confirm({ title: (op === "class" ? "Class" : op === "faction" ? "Faction" : "Gender") + ": " + plan.before + " -> " + plan.after, danger: true, ok: ok ? "Change it" : "Close",
        el: h("div", { class: "gw-mod-character" }, h("ul", null, plan.what.map(x => h("li", null, x))),
          plan.blockers.length ? h("div", null, h("p", { class: "tt-bad" }, "Cannot change now:"), h("ul", null, plan.blockers.map(x => h("li", { class: "tt-bad" }, x)))) : null,
          plan.warnings.length ? h("ul", { class: "gw-dim" }, plan.warnings.map(x => h("li", null, x))) : null,
          h("p", { class: "gw-dim" }, "Applies at the next login. Undo is in the change log.")) });
      if (!go || !ok) return;
      try { const r = await this.ctx.api("identity/" + cid, { op, target: plan.target, apply: true, expected: plan.expected }); this.done(r); await this.reload(); }
      catch (e) { await GW.writeError(e); }
    },
    // ---- B9: base stats. Each per-player base stat the character row holds (sheet.base_stats, modules/_character_base_stats.py):
    // its number field, the creation default (the same for every class), "Default" per stat and "Reset all to defaults", what the
    // game adds on top, and the stats that have no per-player base. Resets only fill the save bar; Review & save writes them.
    baseStats() {
      const B = this.d.base_stats || { stats: [], no_base: [] }, b = this.d.base;
      const box = h("div", { class: "gw-ch-base" });
      const realTxt = {};
      const reset = vals => {
        for (const [c, v] of Object.entries(vals)) {
          const f = this.fields[c];
          if (f && f.el && "value" in f.el) f.el.value = v;
          this.set(c, v);
        }
      };
      const resetFor = s => {
        const vals = { [s.col]: s.default };
        if (num(b[s.col]) === s.default) return vals;           // base unchanged: HP / MP now stays (gear may carry it higher)
        const pair = s.pair, cur = num(this.pending[pair] !== undefined ? this.pending[pair] : b[pair]);
        if (pair && cur > s.default) vals[pair] = s.default;      // HP now may not sit above the base (save rule)
        return vals;
      };
      for (const s of B.stats) {
        const f = this.nf(s.col, { label: s.label });
        realTxt[s.col] = h("span", { class: "gw-dim" });
        const def = h("button", { class: "gw-chipbtn gw-ch-edit", type: "button",
          "data-help": "Back to " + fmt(s.default) + ", what every new character gets" + (s.per_class ? " for this class" : " (the same for every class)") + ". " + (s.pair ? "HP / MP now is lowered with it if it would sit above the new base." : "") },
          "Default " + fmt(s.default));
        def.addEventListener("click", () => reset(resetFor(s)));
        f.append(def);
        box.append(f, h("div", { class: "gw-dim gw-ch-note" }, "Added on top: " + s.adds + ". ", realTxt[s.col]));
      }
      const all = h("button", { class: "gw-btnx small gw-ch-edit", type: "button", "data-help": "Put every base stat back to the creation default (" + B.stats.map(s => s.label + " " + fmt(s.default)).join(", ") + ")." }, "Reset all to defaults");
      all.addEventListener("click", () => { const v = {}; for (const s of B.stats) Object.assign(v, resetFor(s)); reset(v); });
      this.fields._base_reset = { el: h("span", null, all) };
      box.append(h("div", { class: "gw-ch-row" }, this.fields._base_reset.el, h("span", { class: "gw-dim" }, " " + (B.applies || "Next login") + "; only this character changes.")),
        h("details", { class: "gw-ch-basewhy" }, h("summary", null, "What does the base change?"),
          h("p", null, B.explain || ""),
          B.no_base && B.no_base.length ? h("p", { class: "gw-dim" }, "No per-player base exists for: " + B.no_base.map(x => x.label).join(", ") +
            ". The game starts each at 0 and only gear, talents, pets, mounts and holy items add to it, so there is nothing to set here.") : null));
      this.baseReal = realTxt;
      return box;
    },
    // ---- B8: hair / face. The row shows a small picture; "Choose..." opens a pop-up like character creation: Old / New
    // style toggle (the art-set preference of static/graphics/gw-art.js), the hair and face tiles of that set, and a
    // turning 3D model of a new character with the chosen hair and face (route look3d, modules/_character_look3d.py).
    lookPicker(col, label) {
      const L = this.d.looks || {}, S = L.sheet || { x0: 4, y0: 22, dx: 132, dy: 146, tile: 128, cols: 5 };
      const val = h("b", { class: "gw-value" });
      const thumb = h("span", { class: "gw-ch-look", "aria-hidden": "true" });
      const gender = () => (this.pending.gender || this.d.base.gender) === "female" ? "female" : "male";
      const draw = v => {
        val.textContent = col === "hair_style" ? "style " + Math.floor(v / 10) + ", colour " + (v % 10) + " (#" + v + ")" : "face " + v;
        const set = this.lookSet(), list = this.lookList(col === "hair_style" ? "hair" : "faces", set);
        const idx = list.indexOf(Number(v));
        thumb.setAttribute("style", idx >= 0 ? this.tileStyle(set, gender(), col === "hair_style" ? "hair" : "faces", idx, 40, S) : "width:40px;height:40px");
      };
      draw(num(this.pending[col] !== undefined ? this.pending[col] : this.d.base[col]));
      (this.lookRedraw = this.lookRedraw || []).push(() => draw(num(this.pending[col] !== undefined ? this.pending[col] : this.d.base[col])));
      return this.reg(col, h("div", { class: "gw-ch-row" }, h("span", { class: "gw-label", "data-field": F(col) }, label), thumb, val, " ",
        h("button", { class: "gw-btnx small gw-ch-edit", type: "button", "data-help": "Open the look window: old or new style, every " + (col === "hair_style" ? "hair style and colour" : "face") + ", and a 3D preview you can turn.",
          onclick: () => this.openLooks(col === "hair_style" ? "hair" : "faces") }, "Choose...")));
    },
    // the art set the pictures show: "old" / "new"; "game" = the set the client draws (models.json avatar_set)
    lookSet() {
      const p = window.GWArt ? window.GWArt.pref : "game";
      return p === "old" || p === "new" ? p : ((this.d.looks || {}).in_game_set || "old");
    },
    lookList(part, set) {
      const L = this.d.looks || {}, g = (this.pending.gender || this.d.base.gender) === "female" ? "female" : "male";
      if (part === "faces") return (L.faces || []).slice();
      return (((L.hair_by_gender || {})[g] || {})[set] || []).slice();
    },
    tileStyle(set, gender, part, idx, size, S) {
      S = S || (this.d.looks || {}).sheet || { x0: 4, y0: 22, dx: 132, dy: 146, tile: 128, cols: 5 };
      const k = size / S.tile, c = idx % S.cols, r = Math.floor(idx / S.cols);
      return "background-image:url(/static/avatar-previews/" + set + "_" + gender + "_" + part + ".png);background-size:" + Math.round(664 * k) + "px auto;" +
        "background-position:-" + Math.round((S.x0 + c * S.dx) * k) + "px -" + Math.round((S.y0 + r * S.dy) * k) + "px;width:" + size + "px;height:" + size + "px";
    },
    async openLooks(startPart) {
      const d = this.d, L = d.looks || {}, inGame = L.in_game_set || "old";
      const g = (this.pending.gender || d.base.gender) === "female" ? "female" : "male";
      const cur = c => num(this.pending[c] !== undefined ? this.pending[c] : d.base[c]);
      let hair = cur("hair_style"), face = cur("face_shap"), part = startPart || "hair", set = this.lookSet();
      const oldHair = (((L.hair_by_gender || {})[g] || {}).old || []);
      const canEdit = this.canEdit("hair_style").ok && this.canEdit("face_shap").ok;
      const setBar = h("div", { class: "gw-ch-lookbar", role: "group", "aria-label": "Style set" });
      const partBar = h("div", { class: "gw-ch-lookbar", role: "tablist", "aria-label": "Part" });
      const grid = h("div", { class: "gw-ch-lookgrid", role: "listbox" });
      const stage = h("div", { class: "gw-ch-look3d" });
      const note = h("div", { class: "gw-dim gw-ch-looknote" });
      const pickTxt = h("div", { class: "gw-ch-lookpick" });
      const warn = h("div", { class: "tt-bad gw-ch-looknote" });
      const useBtn = h("button", { class: "gw-btnx", type: "button", disabled: canEdit ? null : true,
        "data-help": canEdit ? "Put this hair and face on the character (then Review & save; applies at the next login)." : this.canEdit("hair_style").why }, "Use this look");
      const closeUp = h("input", { type: "checkbox", checked: true, "aria-label": "Close-up on the head" });
      const turn = h("input", { type: "checkbox", checked: true, "aria-label": "Turn slowly" });
      let viewer = null, spin = 0, loadSeq = 0, dead = false, flat = null;

      const label3d = () => (set === "old" ? "Old style" : "New style") + (set === inGame ? " (what the game shows)" : " (the game shows the " + inGame + " style)");
      const drawBars = () => {
        GW.clear(setBar).append(h("span", { class: "gw-label" }, "Style"), ...["old", "new"].map(s => h("button", { class: "gw-btnx small" + (set === s ? " on" : ""), type: "button", "aria-pressed": set === s ? "true" : "false",
          "data-help": s === "old" ? "Old style: the models this game client draws." : "New style: the redrawn models. The game client shows them only when its settings are switched to the new style.",
          onclick: () => { set = s; if (window.GWArt) window.GWArt.setPref(s === inGame ? "game" : s); drawAll(); } }, (s === "old" ? "Old" : "New") + (s === inGame ? " (in game)" : ""))));
        GW.clear(partBar).append(...[["hair", "Hair"], ["faces", "Face"]].map(([p, t]) => h("button", { class: "gw-tabx" + (part === p ? " on" : ""), type: "button", role: "tab", "aria-selected": part === p ? "true" : "false",
          onclick: () => { part = p; drawAll(); } }, t)));
      };
      const drawGrid = () => {
        GW.clear(grid).setAttribute("aria-label", part === "hair" ? "Hair styles" : "Faces");
        const list = this.lookList(part, set);
        list.forEach((id, idx) => {
          const on = part === "hair" ? id === hair : id === face;
          const newOnly = part === "hair" && !oldHair.includes(id);
          grid.append(h("button", { class: "gw-ch-looktile" + (on ? " on" : "") + (newOnly ? " newonly" : ""), type: "button", role: "option", "aria-selected": on ? "true" : "false",
            "data-help": part === "hair" ? "Hair " + id + ": style " + Math.floor(id / 10) + ", colour " + (id % 10) + (newOnly ? ". Only in the new style: this game client cannot draw it." : "") : "Face " + id,
            onclick: () => { if (part === "hair") hair = id; else face = id; drawGrid(); preview(); } },
            h("span", { style: this.tileStyle(set, g, part, idx, 64) }), h("span", { class: "gw-ch-lookno" }, String(id))));
        });
        if (part === "hair" && !list.length) grid.append(h("p", { class: "gw-dim" }, "No hair pictures for this set."));
      };
      const drawPick = () => {
        pickTxt.textContent = "Hair " + hair + " (style " + Math.floor(hair / 10) + ", colour " + (hair % 10) + ") · face " + face + " · " + label3d();
        const newOnly = !oldHair.includes(hair);
        warn.textContent = newOnly ? "Hair " + hair + " exists only in the new style. This game client draws the old style, so the player would not see it" +
          " (the save goes through only with this warning accepted)." : "";
      };
      const flatPreview = why => {
        if (viewer) { viewer.dispose(); viewer = null; }
        const hl = this.lookList("hair", set), fl = this.lookList("faces", set);
        const hi = hl.indexOf(hair), fi = fl.indexOf(face);
        flat = h("div", { class: "gw-ch-lookflat" },
          hi >= 0 ? h("span", { style: this.tileStyle(set, g, "hair", hi, 160) }) : null,
          fi >= 0 ? h("span", { style: this.tileStyle(set, g, "faces", fi, 160) }) : null);
        GW.clear(stage).append(flat);
        note.textContent = "Pictures only: " + why;
      };
      const frameHead = () => {
        if (!viewer || !viewer.root) return;
        const T = viewer.THREE, root = viewer.root;
        root.position.set(0, 0, 0); root.updateMatrixWorld(true);
        if (!closeUp.checked) { viewer.reframe(); return; }
        viewer.reframe();
        const box = new T.Box3(), v = new T.Vector3();
        root.traverse(n => {
          if (!n.isMesh || !/head|hair/i.test(n.name || (n.parent && n.parent.name) || "")) return;
          const pos = n.geometry.attributes.position;
          for (let i = 0; i < pos.count; i++) { v.fromBufferAttribute(pos, i); if (n.isSkinnedMesh) n.applyBoneTransform(i, v); v.applyMatrix4(n.matrixWorld); if (isFinite(v.x + v.y + v.z)) box.expandByPoint(v); }
        });
        if (box.isEmpty()) return;
        // the viewer looks at the body's centre: move the model so the head sits there, then bring the camera close
        const all = new T.Box3().setFromObject(root), bodyC = all.getCenter(new T.Vector3()), headC = box.getCenter(new T.Vector3());
        root.position.sub(headC.clone().sub(bodyC));
        const r = Math.max(0.05, box.getSize(new T.Vector3()).length() / 2) * 2.2, cam = viewer.camera;
        const dir = cam.position.clone().sub(bodyC).normalize();
        cam.position.copy(bodyC.clone().add(dir.multiplyScalar(r * 1.9)));
        cam.near = r / 100; cam.updateProjectionMatrix();
      };
      const preview = async () => {
        drawPick();
        const seq = ++loadSeq;
        note.textContent = "Loading the 3D model ... (the first view of a look is built from the client's parts, about a second)";
        let r;
        try { r = await this.ctx.api("look3d?" + new URLSearchParams({ set, gender: g, hair, face })); }
        catch (e) { if (seq === loadSeq && !dead) flatPreview(e.message); return; }
        if (seq !== loadSeq || dead) return;
        if (!r.available) { flatPreview(r.why); return; }
        try {
          if (!viewer) {
            GW.clear(stage);
            const { createViewer } = await import("/static/graphics/viewer.js");
            if (dead) return;
            viewer = await createViewer(stage, { height: 380 });
            viewer.set({ grid: false });
          }
          const bin = atob(r.data), buf = new Uint8Array(bin.length);
          for (let i = 0; i < bin.length; i++) buf[i] = bin.charCodeAt(i);
          await viewer.load(buf.buffer);
          if (seq !== loadSeq || dead) return;
          frameHead();
          note.textContent = (r.note ? r.note + " · " : "") + label3d() + " · drag to turn, wheel to zoom · " + Math.round(r.bytes / 1024) + " KB" + (r.built_now ? " · built now" : "");
        } catch (e) { flatPreview("this browser could not draw the model (" + e.message + ")"); }
      };
      const loop = () => {
        if (dead) return;
        spin = requestAnimationFrame(loop);
        if (viewer && viewer.root && turn.checked) viewer.root.rotation.y += 0.006;
      };
      const drawAll = () => { drawBars(); drawGrid(); preview(); };
      closeUp.addEventListener("change", frameHead);
      useBtn.addEventListener("click", async () => {
        if (!oldHair.includes(hair)) {
          if (!await GW.confirm({ title: "New-style hair", message: "Hair " + hair + " exists only in the new style. This game client draws the old style, so the player may see no hair or the wrong hair. Use it anyway?", ok: "Use it", danger: true })) return;
          this.allowNewModels = true;
        }
        this.set("hair_style", hair); this.set("face_shap", face);
        for (const f of this.lookRedraw || []) f();
        m.close();
      });
      const body = h("div", { class: "gw-mod-character gw-ch-lookwin" },
        h("div", { class: "gw-ch-lookhead" }, setBar, partBar),
        h("div", { class: "gw-ch-lookmain" },
          h("div", { class: "gw-ch-lookleft" }, grid),
          h("div", { class: "gw-ch-lookright" }, stage, note,
            h("div", { class: "gw-ch-lookbar" }, h("label", null, closeUp, " Close-up on the head"), h("label", null, turn, " Turn slowly")),
            pickTxt, warn, h("div", { class: "gw-ch-lookbar" }, useBtn, h("span", { class: "gw-dim" }, "then Review & save; applies at the next login")))));
      const m = GW.modal(body, { title: "Hair and face (" + g + ")", wide: true, onclose: () => { dead = true; cancelAnimationFrame(spin); if (viewer) viewer.dispose(); viewer = null; } });
      loop();
      drawAll();
    },
    async save() {
      const vals = Object.assign({}, this.pending);
      if (!Object.keys(vals).length) return null;
      const expected = {};
      for (const c of Object.keys(vals)) expected[c] = this.d.base[c];
      const adv = Object.keys(vals).some(c => (this.d.fields[c] || {}).advanced);
      const body = { values: vals, expected, advanced: adv };
      if (this.allowNewModels && "hair_style" in vals) body.allow_new_models = true;   // B8: accepted in the look window
      const r = await this.ctx.api("save/" + this.cid, body);
      this.done(r);
      await this.reload();
      return null;
    },
    done(r, label) {
      if (!r || r.mode === "none") { GW.status((r && r.note) || "nothing changed"); return; }
      GW.writeDone(r, label);
      const c = r.change;
      GW.clear(this.last);
      if (!c) return;
      const live = r.mode === "live" || c.engine === "reborn-live";
      this.last.append(h("span", { class: "gw-chip " + (live ? "now" : "login") }, live ? "applied live" : (r.applies_text || "saved")), " ",
        h("span", { class: "gw-ch-last-what" }, c.action || ""), " ",
        c.no_undo ? h("span", { class: "gw-dim", "data-help": c.no_undo }, "(no automatic Undo: make the opposite edit)")
          : h("button", { class: "gw-btnx small", type: "button", "data-help": "Put back what this save changed (the change log keeps every change, newest first).",
            onclick: async () => { await GW.changes.undo(c, false); GW.clear(this.last); if (this.tab !== "account") this.reload(); else this.showAccount(this.acct.id, true); } }, "Undo"),
        " ", h("button", { class: "gw-btnx small", type: "button", onclick: () => GW.changes.open() }, "Change log"));
    },

    // Every stat as the game server works it out (GET stats/<cid> -> POST /admin/character/stats). Grouped like the game's
    // character window; numbers are the server's own units (a percentage stat counts in its own steps). Read-only.
    async loadStats(win) {
      const GROUPS = [
        ["Life", [["maxHp", "Max HP"], ["currentHp", "HP now"], ["maxMp", "Max MP"], ["currentMp", "MP now"], ["hpRecovery", "HP recovery"], ["mpRecovery", "MP recovery"]]],
        ["Attack", [["physicalAttack", "Physical attack"], ["magicAttack", "Magic attack"], ["hit", "Hit"], ["critical", "Critical"], ["criticalDamagePercent", "Critical damage %"],
          ["criticalDamageFlat", "Critical damage (flat)"], ["physicalDamageBonus", "Physical damage bonus"], ["magicDamageBonus", "Magic damage bonus"],
          ["physicalAppendDamage", "Physical added damage"], ["magicAppendDamage", "Magic added damage"], ["ignorePhysicalDefense", "Ignore physical defence"],
          ["ignoreMagicDefense", "Ignore magic defence"], ["statusHit", "Status hit"], ["lifeAbsorption", "Life drain %"], ["lifeAbsorptionFlat", "Life drain (flat)"],
          ["basicAttackIntervalMilliseconds", "Attack interval (ms)"], ["basicAttackRange", "Attack range"]]],
        ["Defence", [["physicalDefense", "Physical defence"], ["magicDefense", "Magic defence"], ["dodge", "Dodge"], ["criticalResistance", "Critical resistance"],
          ["statusResistance", "Status resistance"], ["damageAbsorb", "Damage absorb"], ["physicalDamageReduction", "Physical damage reduction"],
          ["magicDamageReduction", "Magic damage reduction"], ["criticalDamageReduction", "Critical damage reduction"], ["criticalDamageFlatReduction", "Critical damage reduction (flat)"],
          ["physicalFlatAbsorption", "Physical absorb (flat)"], ["magicFlatAbsorption", "Magic absorb (flat)"], ["damageRebound", "Damage rebound %"], ["damageReboundFlat", "Damage rebound (flat)"]]],
        ["Healing and gear", [["cureBonus", "Healing bonus"], ["beCureBonus", "Healing received bonus"], ["weaponScore", "Weapon score"], ["weaponRank", "Weapon rank"],
          ["armorScore", "Armour score"], ["armorRank", "Armour rank"], ["learnedSkillCount", "Skills learned"]]],
      ];
      let r;
      try { r = await this.ctx.api("stats/" + this.cid); } catch (e) { r = { available: false, why: e.message }; }
      const title = win.firstChild;
      GW.clear(win).append(title);
      if (!r.available) { win.append(h("p", { class: "gw-dim" }, r.why)); return; }
      const st = r.stats, base = r.computed || {}, known = new Set(GROUPS.flatMap(g => g[1].map(x => x[0])));
      // B9: the real maximum beside the base it starts from
      for (const [col, k] of [["MaxHP", "maxHp"], ["MaxMP", "maxMp"]]) {
        const t = (this.baseReal || {})[col];
        if (t && st[k] !== undefined) { const add = Number(st[k]) - Number(this.d.base[col] || 0); t.textContent = "Real maximum now " + fmt(st[k]) + " (" + (add >= 0 ? "+" : "") + fmt(add) + " on top of the base)."; }
      }
      win.append(h("p", { class: "gw-dim" }, r.online ? "Online: the running game server's numbers (altar, title and elemental bonuses included; buffs are not)." :
        "Offline: the game server's calculation from level, gear, talents and pets, as it will be at the next login."));
      const fmtv = v => typeof v === "number" && !Number.isInteger(v) ? v.toFixed(2) : GW.fmt(v);
      for (const [g, rows] of GROUPS) {
        const t = h("table", { class: "gw-ch-stat" });
        for (const [k, label] of rows) {
          if (!(k in st)) continue;
          const diff = r.online && base[k] !== undefined && base[k] !== st[k];
          t.append(h("tr", null, h("td", null, label), h("td", { class: "num", "data-help": diff ? "Without the live bonuses: " + fmtv(base[k]) : null }, fmtv(st[k]), diff ? h("span", { class: "gw-dim" }, " (" + fmtv(base[k]) + ")") : null)));
        }
        win.append(h("h4", null, g), t);
      }
      const rest = Object.keys(st).filter(k => !known.has(k) && !/AuraEffect$/.test(k));
      if (rest.length) {
        const t = h("table", { class: "gw-ch-stat" }, rest.map(k => h("tr", null, h("td", null, k), h("td", { class: "num" }, fmtv(st[k])))));
        win.append(h("h4", null, "Other"), t);
      }
    },

    appliesLine() {
      const c = GW.appliesChip("next_login", "changes apply at the next login");
      c.dataset.help = "Fields marked 'live' are changed by the running game server while the player is online. Everything else is saved and the game reads it when the character next enters the world.";
      return h("div", { class: "gw-ch-applies" }, c);
    },
    // ---------------------------------------------------------------- the character window
    drawSheet() {
      const d = this.d, b = d.base, self = this;
      const row = (label, field, ...kids) => h("div", { class: "gw-ch-row" }, h("span", { class: "gw-label", "data-field": field ? F(field) : null }, label), h("span", { class: "gw-value" }, ...kids));
      const panel = (title, ...kids) => h("div", { class: "gw-frame-simplewindow gw-ch-panel" }, title ? h("div", { class: "gw-ch-ptitle" }, title) : null, ...kids);

      // ---- name (title of the window) + rename
      const nameBtn = h("button", { class: "gw-btnx small gw-ch-edit", type: "button", "data-help": "Rename the character (1-31 ASCII letters, digits, _ - . or inner spaces; unique without regard to case). Needs the character logged out. Then press Review & save." }, "Rename");
      nameBtn.addEventListener("click", async () => {
        // 2026-11-05 (the admin: "the editor can't rename a character"): the rename itself works end to end (tests/test_rename_e2e.py:
        // database, Undo and a headless login that enters the world with the new name). What failed for people was silent:
        // an online character, an invalid name or a forgotten Review & save. Each of those is now said in red, up front.
        if (this.online && this.online.online) {
          await GW.alert("|cFFFF4040" + b.name + " is online.|cFFFFFFFF\n\nA name can only be changed while the character is logged out (also not at the character screen). " +
            "Use 'Kick to edit everything' on the online banner, wait until it says offline, then rename.", "Cannot rename now");
          return;
        }
        const RX = /^[A-Za-z0-9_\-.](?:[A-Za-z0-9_\-. ]{0,29}[A-Za-z0-9_\-.])?$/;   // = modules/character.py CHAR_NAME_RX
        const inp = h("input", { class: "gw-ch-input", value: this.pending.name || b.name, maxlength: 31, "aria-label": "New name" });
        const warn = h("p", { class: "gw-dim" }), bad = h("p", { class: "tt-bad", role: "alert" });
        const check = () => {
          const s = inp.value.trim();
          warn.textContent = s.length > 8 ? "Longer than the game's own create box allows (8): the server accepts it, but it may be cut off in narrow windows." : "";
          bad.textContent = !s ? "Type a name." : !RX.test(s) ? "Not allowed: use 1-31 ASCII letters, digits, _ - . and spaces between words (no other symbols, no accents)." :
            s === b.name ? "That is the current name." : "";
          return !bad.textContent;
        };
        inp.addEventListener("input", check); check();
        const ok = await GW.confirm({ title: "Rename " + b.name, el: h("div", { class: "gw-mod-character" }, h("p", null, "New name:"), inp, bad, warn,
          h("p", { class: "gw-dim" }, "Next step: press |Review & save| at the bottom of the page. Names are unique without regard to case; a taken name is refused there with the holder's name. Other players see the new name after the character next enters the world.".replace(/\|/g, ""))), ok: "Use this name" });
        if (!ok) return;
        if (!check()) { await GW.alert(bad.textContent + "\n\nNothing was changed.", "Name not accepted"); return; }
        this.set("name", inp.value.trim()); nameTxt.textContent = inp.value.trim() + "  (not saved yet)";
        GW.status("Rename to " + inp.value.trim() + " is pending: press Review & save to write it.", "err");
      });
      const nameTxt = h("span", null, b.name);
      const nameRow = this.reg("name", h("div", { class: "gw-ch-name", "data-field": F("name") }, nameTxt, " ", nameBtn));

      // ---- status panel: faith / class / repu / title | honour / points / medals
      const faith = GW.idField("faith", num(b.belief), { field: F("belief"), title: "Faith", onChange: id => this.set("belief", id === null || id === "" ? 255 : Number(id)) });
      const titleBtn = h("button", { class: "gw-sprite gw-btn2-small gw-ch-edit gw-ch-titlebtn", type: "button", "data-help": "Pick the title shown above the character's head. Only titles the character owns can be shown (Medusa, Atlantis and Wonderland rewards)." }, "Title");
      const titleTxt = h("span", null, d.names.title || "none");
      titleBtn.addEventListener("click", async () => {
        const owned = new Set((d.titles_owned || []).map(String));
        if (!owned.size) { await GW.alert(b.name + " owns no titles yet.\n\nTitles are earned in Medusa, Atlantis and Wonderland runs; the server only shows a title the character owns, so there is nothing to pick.", "Titles"); return; }
        const id = await GW.pick("title", { title: "Titles " + b.name + " owns", value: num(b.selected_title_id) || null, filter: r => owned.has(String(r.id)), allowNone: true, noneLabel: "No title" });
        if (id === null) return;
        const v = id === "" ? 0 : Number(id);
        this.set("selected_title_id", v);
        titleTxt.textContent = v ? ((await GW.catalog.row("title", v)) || {}).name || ("#" + v) : "none";
      });
      const status = panel(null,
        h("div", { class: "gw-ch-split" },
          h("div", null,
            this.reg("belief", h("div", { class: "gw-ch-row" }, h("span", { class: "gw-label", "data-field": F("belief") }, "Faith"), faith)),
            row("Class", "profession", h("span", { class: "gw-ch-ro" }, d.names.class),
              h("button", { class: "gw-btnx small gw-ch-edit", type: "button", "data-help": "Change the class the way the game's Class Shifter does: nothing may be worn, the old talents become talent points, skills the new class cannot use are sealed.", onclick: () => this.identity("class") }, "Change class"), " ",
              h("span", { class: "gw-ch-ro", "data-field": F("camp") }, "· " + d.names.camp),
              h("button", { class: "gw-btnx small gw-ch-edit", type: "button", "data-help": "Move to the other faction the way the game's Faction Changer does: not in a guild, moved to the new capital, portal skills swapped.", onclick: () => this.identity("faction") }, "Change faction")),
            this.reg("selected_title_id", h("div", { class: "gw-ch-row" }, titleBtn, titleTxt))),
          h("div", { class: "gw-ch-camp" }, h("span", { class: "gw-sprite " + (CAMP_CLASS[b.camp] || ""), "data-field": F("camp"), role: "img", "aria-label": d.names.camp }))),
        h("div", { class: "gw-ch-cols3" },
          h("div", null, this.nf("medusa_honor_points", { label: "Honor (Reputation)" }),
            h("span", { class: "gw-ch-quick", "data-help": "Add reputation (Honor)." }, [["+100", 100], ["+1k", 1e3], ["+10k", 1e4], ["+100k", 1e5]].map(([t, v]) =>
              h("button", { class: "gw-chipbtn gw-ch-edit", type: "button", onclick: () => { const f = this.fields.medusa_honor_points.el; const n = Math.min(2147483647, Number(f.value || 0) + v); f.value = n; this.set("medusa_honor_points", n); } }, t)))),
          this.nf("exchange_point", { label: "Point" }),
          this.nf("exchange_medal", { label: "Medal" })));

      // ---- guild panel (read-only here: the Guild editor writes guild membership with its rows)
      const g = d.guild;
      const guild = panel(null,
        row("Guild", "consortia", g ? h("a", { href: "#/guild/" + this.cid, "data-help": "Guild membership is written with the guild's own rows: change it in the Guild editor." }, g.name + " (Lv " + g.level + ")") : h("span", { class: "gw-dim" }, "no guild")),
        row("Position", "guild_duty", h("span", { class: "gw-ch-ro" }, d.names.guild_duty || "None")),
        this.nf("consortia_contribute", { label: "Contribution" }));

      // ---- level panel
      const L = d.level;
      const expBarFill = h("span", { class: "gw-ch-expfill" });
      const expBar = h("span", { class: "gw-ch-expbar", "data-help": "EXP towards the next level, as the game's EXP bar shows it." }, expBarFill);
      const nextTxt = h("span", null);
      let curLv = num(b.fighter_job_lv), curSealed = !!b.fighter_level_sealed, curExp = num(b.fighter_job_exp);
      const nextOf = () => (curSealed || curLv >= L.cap) ? L.uint32 : d.exp_table[Math.max(1, curLv) - 1];
      let expF = null;
      // the running server's live level change resets EXP to 0 unless EXP is sent too: show that before the save
      const liveLvExp = () => { if (this.canEdit("fighter_job_lv").live && !("fighter_job_exp" in this.pending) && curExp) { curExp = 0; expF.value = 0; this.set("fighter_job_exp", 0); } };
      const upd = () => {
        const nx = nextOf();
        nextTxt.textContent = (curSealed ? "sealed: no more levels; EXP stores up to " + fmt(nx) : curLv >= L.cap ? "level cap " + L.cap + ": EXP stores up to " + fmt(nx) : fmt(nx) + " EXP to reach level " + (curLv + 1));
        expBarFill.style.width = Math.max(0, Math.min(100, (curExp || 0) / nx * 100)) + "%";
        if (expF) expF.setRange(0, (curSealed || curLv >= L.cap) ? nx : nx - 1);
      };
      const lvF = this.nf("fighter_job_lv", { label: "Level", min: 1, max: L.cap, after: (v, ok) => {
        if (!ok || v === null) return;
        curLv = v;
        const nx = nextOf();
        if (!(curSealed || curLv >= L.cap) && curExp >= nx) { curExp = nx - 1; expF.value = curExp; this.set("fighter_job_exp", curExp); }
        liveLvExp();
        upd();
      } });
      expF = this.nf("fighter_job_exp", { label: "Exp", min: 0, max: nextOf() - ((curSealed || curLv >= L.cap) ? 0 : 1), after: (v, ok) => { if (ok && v !== null) { curExp = v; upd(); } } });
      const sealBox = h("button", { class: "gw-sprite gw-check gw-ch-edit" + (curSealed ? " on" : ""), type: "button", role: "checkbox", "aria-checked": curSealed ? "true" : "false", "aria-label": "Level sealed" });
      sealBox.addEventListener("click", () => { curSealed = !curSealed; sealBox.classList.toggle("on", curSealed); sealBox.setAttribute("aria-checked", curSealed ? "true" : "false"); this.set("fighter_level_sealed", curSealed); upd(); });
      const seal = this.reg("fighter_level_sealed", h("div", { class: "gw-ch-row" }, sealBox, h("span", { class: "gw-label", "data-field": F("fighter_level_sealed") }, "Level seal"), h("span", { class: "gw-dim" }, " the character stops gaining levels")));
      const lvQuick = h("span", { class: "gw-ch-quick" }, [1, 30, 50, 80, 100, 120, 150, 200].map(n => h("button", { class: "gw-chipbtn gw-ch-edit", type: "button", "data-help": "Set level " + n, onclick: () => { lvF.value = n; curLv = n; this.set("fighter_job_lv", n); const nx = nextOf(); if (!(curSealed || curLv >= L.cap) && curExp >= nx) { curExp = 0; expF.value = 0; this.set("fighter_job_exp", 0); } liveLvExp(); upd(); } }, String(n))));
      this.fields["fighter_job_lv_quick"] = { el: lvQuick };
      const level = panel(null, lvF, lvQuick, expF, h("div", { class: "gw-ch-row" }, h("span", { class: "gw-label", "data-help": "EXP the character needs for the next level (level 1 needs 200, level 199 needs 584,435,250; level cap " + L.cap + ")." }, "Next"), h("span", { class: "gw-value" }, nextTxt)), expBar, seal);
      upd();

      // ---- vitals: HP / MP bars + values
      const bar = (cls, cur, max) => h("span", { class: "gw-ch-vbar" }, h("span", { class: "gw-sprite " + cls, style: "width:" + Math.max(2, Math.min(116, Math.round(116 * (Number(cur) || 0) / Math.max(1, Number(max) || 1)))) + "px" }),
        h("span", { class: "gw-ch-vtxt gw-outline" }, fmt(cur) + " / " + fmt(max)));
      const vitals = panel(null,
        h("div", { class: "gw-ch-row" }, h("span", { class: "gw-label", "data-field": F("curHP") }, "HP"), bar("gw-bar-hp", b.curHP, b.MaxHP)),
        h("div", { class: "gw-ch-row" }, h("span", { class: "gw-label", "data-field": F("curMP") }, "MP"), bar("gw-bar-mp", b.curMP, b.MaxMP)),
        this.nf("curHP", { label: "HP now" }), this.nf("curMP", { label: "MP now" }),
        this.baseStats());

      const charWin = h("section", { class: "gw-frame-normalwindow gw-win gw-ch-charwin" }, h("div", { class: "gw-wtitle" }, "Character"), this.appliesLine(),
        nameRow, status, guild, level, vitals);
      // ---- every stat as the game server works it out (read-only; editor overhaul P2)
      const statsWin = h("section", { class: "gw-frame-normalwindow gw-win gw-ch-stats" }, h("div", { class: "gw-wtitle" }, "Stats"), h("p", { class: "gw-dim" }, "Asking the game server ..."));
      this.loadStats(statsWin);

      // ---- wallet
      const quick = (col, label) => h("span", { class: "gw-ch-quick" }, [["+10k", 1e4], ["+1M", 1e6], ["+100M", 1e8], ["Max", "max"], ["0", 0]].map(([t, v]) =>
        h("button", { class: "gw-chipbtn gw-ch-edit", type: "button", "data-help": v === "max" ? "the most the database holds (2,147,483,647)" : (v === 0 ? "empty" : "add " + t.slice(1)),
          onclick: () => { const f = this.fields[col].el; const cur = Number(f.value || 0); let n = v === "max" ? 2147483647 : v === 0 ? 0 : Math.min(2147483647, cur + v); f.value = n; this.set(col, n); } }, t)));
      const money = (col, coin, label) => { const f = this.nf(col, { label, unit: null }); f.prepend(h("span", { class: "gw-sprite " + coin, "aria-hidden": "true" })); return h("div", { class: "gw-ch-money" }, f, quick(col, label)); };
      const wallet = h("section", { class: "gw-frame-normalwindow gw-win gw-ch-wallet" }, h("div", { class: "gw-wtitle" }, "Wallet"), this.appliesLine(),
        money("Money", "gw-coin-silver", "Silver"), money("Stone", "gw-coin-gold", "Gold"), money("BindingGold", "gw-coin-gold", "B-Gold"),
        h("p", { class: "gw-dim gw-ch-note" }, "At most 2,147,483,647 of each. For an online character, Silver, Gold and B-Gold change at once in the player's bag window."));

      // ---- talents
      const tExp = num(b.SkillExp) || 0;
      const talents = h("section", { class: "gw-frame-normalwindow gw-win gw-ch-talents" }, h("div", { class: "gw-wtitle" }, "Talents"), this.appliesLine(),
        this.nf("SkillPoint", { label: "Talent points" }),
        h("p", { class: "gw-dim gw-ch-note" }, "The client's talent window shows at most 60 points per tree; spare points stay stored."),
        this.nf("SkillExp", { label: "Talent EXP", min: 0, max: d.talent_exp_per_point - 1 }),
        h("span", { class: "gw-ch-expbar small", "data-help": "Talent EXP: 100 becomes one talent point." }, h("span", { class: "gw-ch-expfill", style: "width:" + tExp + "%" })));

      // ---- zodiac
      const Z = d.zodiac;
      let zSign = num(b.zodiac_type) || 0, zLv = num(b.zodiac_level) || 1;
      const pic = h("img", { class: "gw-ch-zpic", alt: "", src: "/static/ui/zodiac/" + String(zSign).padStart(2, "0") + ".png" });
      const signName = h("div", { class: "gw-ch-zname" }, d.names.zodiac);
      const signs = h("div", { class: "gw-ch-zsigns" });
      GW.catalog.load("zodiac_sign").then(ix => {
        for (const r of ix.rows || Array.from(ix.byId.values())) {
          const id = Number(r.id);
          signs.append(h("button", { class: "gw-ch-zsign gw-ch-edit" + (id === zSign ? " on" : ""), type: "button", "data-tip-type": "zodiac_sign", "data-tip-id": String(id), "aria-label": r.name,
            onclick: ev => { zSign = id; for (const x of signs.children) x.classList.remove("on"); ev.currentTarget.classList.add("on"); pic.src = "/static/ui/zodiac/" + String(id).padStart(2, "0") + ".png"; signName.textContent = r.name; this.set("zodiac_type", id); } },
            h("img", { src: "/static/ui/zodiac/" + String(id).padStart(2, "0") + ".png", alt: "" }), h("span", null, r.name)));
        }
        this.applyLock();
      }).catch(() => {});
      const stars = h("div", { class: "gw-ch-stars", role: "radiogroup", "aria-label": "Zodiac level" });
      const capTxt = h("span", { class: "gw-dim" });
      let enF = null;
      const drawStars = () => {
        GW.clear(stars);
        for (let i = 1; i <= Z.levels; i++) stars.append(h("button", { class: "gw-sprite gw-ch-edit " + (i <= zLv ? "gw-zodiac-star-on" : "gw-zodiac-star-off"), type: "button", role: "radio", "aria-checked": i === zLv ? "true" : "false",
          "aria-label": "Zodiac level " + i, "data-help": "Zodiac level " + i + ": holds up to " + fmt(Z.caps[i - 1]) + " zodiac energy",
          onclick: () => { zLv = i; this.set("zodiac_level", i); drawStars(); } }));
        capTxt.textContent = "Level " + zLv + " holds up to " + fmt(Z.caps[zLv - 1]) + " energy.";
        if (enF) { enF.setRange(0, Z.caps[zLv - 1]); }
        this.applyLock();
      };
      enF = this.nf("zodiac_energy", { label: "Zodiac Energy", min: 0, max: Z.caps[zLv - 1] });
      const zodiac = h("section", { class: "gw-frame-normalwindow gw-win gw-ch-zodiac" }, h("div", { class: "gw-wtitle" }, "Zodiac"), this.appliesLine(),
        h("div", { class: "gw-ch-zleft" }, signName, pic),
        this.reg("zodiac_type", h("div", { class: "gw-ch-zsignwrap", "data-field": F("zodiac_type") }, signs)),
        this.reg("zodiac_level", h("div", { class: "gw-ch-zlv" }, h("span", { class: "gw-label", "data-field": F("zodiac_level") }, "Zodiac level"), stars, capTxt)),
        enF);
      drawStars();

      // ---- looks + pet shed + facts
      const gBtns = h("span", { class: "gw-ch-quick" });
      let gen = b.gender;
      // W4A: a gender change goes through the game's own guard (worn fashion / one-gender models) and hair remap
      const drawG = () => { GW.clear(gBtns).append(h("b", { class: "gw-value" }, gen === "male" ? "Male" : "Female"), " ",
        h("button", { class: "gw-btnx small gw-ch-edit", type: "button", "data-help": "Change the gender like the game's plastic surgeon: refused while fashion or a one-gender model is worn; a hair style the new gender lacks becomes its colour's base style.", onclick: () => this.identity("gender") }, "Change gender")); };
      drawG();
      const shed = h("div", { class: "gw-ch-shed" });
      let cap = num(b.pet_shed_capacity) || 2;
      const drawShed = () => {
        GW.clear(shed);
        for (let i = 1; i <= 8; i++) shed.append(h("button", { class: "gw-sprite gw-cell gw-cellx gw-ch-edit gw-ch-shedcell" + (i <= cap ? " open" : " locked") + (i <= d.pets_owned ? " used" : ""), type: "button",
          "aria-label": "Pet shed cell " + i, "data-help": i <= 2 ? "Every character has 2 pet cells." : ("Open " + i + " pet shed cells" + (i < d.pets_owned ? " (not possible: the character owns " + d.pets_owned + " pets)" : "")),
          onclick: () => { if (i < 2 || i < d.pets_owned) return; cap = i; this.set("pet_shed_capacity", i); drawShed(); } }, i <= d.pets_owned ? h("span", { class: "gw-ch-pawn" }, "pet") : null));
        this.applyLock();
      };
      drawShed();
      // BAGS-RETAIL: open bag pages (24 cells each). New characters start with 1, a Parcel Stone opens one more.
      const bagPages = h("span", { class: "gw-ch-quick" });
      let pages = b.bag_num == null ? 4 : num(b.bag_num); // BAGS-RETAIL: missing = 4 pages, like the server
      const drawBags = () => {
        GW.clear(bagPages);
        for (let i = 1; i <= 4; i++) bagPages.append(h("button", { class: "gw-btnx small gw-ch-edit" + (i <= pages ? " active" : ""), type: "button",
          "aria-pressed": i === pages ? "true" : "false",
          "data-help": "Open " + i + " bag page" + (i > 1 ? "s" : "") + " (" + (24 * i) + " cells). Applies at the next login; closing a page that still holds items is refused.",
          onclick: () => { pages = i; this.set("bag_num", i); drawBags(); } }, String(i)));
        bagPages.append(" ", h("span", { class: "gw-dim" }, (24 * pages) + " cells"));
        this.applyLock();
      };
      drawBags();
      const facts = [["Created", "Register_time", when(b.Register_time)], ["Last entered the world", "LastLogin_time", when(b.LastLogin_time)],
        ["Warehouse cells", "warehouse_capacity", fmt(b.warehouse_capacity)], ["Holy suit points", "holy_suit_points", fmt(b.holy_suit_points)],
        ["Earl rank", "earl_rank", fmt(b.earl_rank)], ["GM flag", "GM", String(b.GM)]];
      const looks = h("section", { class: "gw-frame-normalwindow gw-win gw-ch-looks" }, h("div", { class: "gw-wtitle" }, "Looks, pets and facts"), this.appliesLine(),
        this.reg("gender", h("div", { class: "gw-ch-row" }, h("span", { class: "gw-label", "data-field": F("gender") }, "Gender"), gBtns)),
        this.lookPicker("hair_style", "Hair style"), this.lookPicker("face_shap", "Face"),
        h("a", { href: "/static/avatars.html", target: "_blank", rel: "noopener", class: "gw-ch-row" }, "Pictures of hair and faces"),
        this.reg("pet_shed_capacity", h("div", { class: "gw-ch-row" }, h("span", { class: "gw-label", "data-field": F("pet_shed_capacity") }, "Pet shed"), shed)),
        this.reg("bag_num", h("div", { class: "gw-ch-row" }, h("span", { class: "gw-label", "data-field": F("bag_num") }, "Bag pages"), bagPages)),
        h("table", { class: "gw-ch-facts" }, facts.map(([l, c, v]) => h("tr", null, h("th", { "data-field": F(c) }, l), h("td", { class: "gw-ch-ro", "data-help": (d.fields[c] && d.fields[c].why) ? "Read-only: " + d.fields[c].why : null }, v)))));

      const gm = d.gm || {}, gmAllowed = !!gm.supported && d.writable && !this.online.online;
      const gmSwitch = h("input", {type:"checkbox", checked:gm.enabled || null, disabled:!gmAllowed || null});
      looks.append(h("h3", null, "GM powers"), h("label", null, gmSwitch, " Enable GM abilities"),
        h("button", {class:"gw-btnx", type:"button", disabled:!gmAllowed || null, onclick:async () => {
          try { const result = await this.ctx.api("gm/"+this.cid, {enabled:gmSwitch.checked, expected:Number(b.GM)}); GW.writeDone(result,"GM flag saved"); await this.reload(); }
          catch(e) { await GW.writeError(e); }
        }}, "Save GM flag"), h("p", {class:"gw-dim"}, !gm.supported ? "Requires the server's character-GM authority update." : this.online.online ? "Log this character out before changing GM powers." : "Controls all GM commands for this character. Separate from editor administrator access. Data-format and save-integrity checks still apply."));

      this.body.append(h("div", { class: "gw-ch-grid" }, h("div", { class: "gw-ch-colA" }, charWin, statsWin), h("div", { class: "gw-ch-colB" }, wallet, talents, zodiac, looks)));
      void self;
    },

    // ---------------------------------------------------------------- position: map + minimap
    drawPosition() {
      const d = this.d, b = d.base;
      let mapId = num(b.Map), x = num(b.Pos_X), z = num(b.Pos_Z);
      const info = h("div", { class: "gw-ch-mapinfo" });
      const pts = h("div", { class: "gw-ch-points" });
      const img = h("img", { class: "gw-ch-mmimg", alt: "" });
      const svg = document.createElementNS("http://www.w3.org/2000/svg", "svg");
      svg.setAttribute("viewBox", "0 0 512 512"); svg.setAttribute("class", "gw-ch-mmsvg");
      const mm = h("div", { class: "gw-ch-minimap", tabindex: 0, role: "application", "aria-label": "Minimap: click to set the X / Z position" }, img, svg);
      const coord = h("div", { class: "gw-ch-coord gw-dim" });
      const xF = this.nf("Pos_X", { label: "X", min: -d.world, max: d.world, decimals: 2, after: (v, ok) => { if (ok && v !== null) { x = v; mark(); } } });
      const zF = this.nf("Pos_Z", { label: "Z", min: -d.world, max: d.world, decimals: 2, after: (v, ok) => { if (ok && v !== null) { z = v; mark(); } } });
      const mapF = GW.idField("map", mapId, { field: F("Map"), title: "Map", onChange: id => { if (id === null || id === "") return; mapId = Number(id); this.set("Map", mapId); loadMap(true); } });
      const mapRow = this.reg("Map", h("div", { class: "gw-ch-row" }, h("span", { class: "gw-label", "data-field": F("Map") }, "Map"), mapF));
      const S = "http://www.w3.org/2000/svg";
      const dot = (cx, cy, r, cls, title) => { const c = document.createElementNS(S, "circle"); c.setAttribute("cx", cx); c.setAttribute("cy", cy); c.setAttribute("r", r); c.setAttribute("class", cls); if (title) { const t = document.createElementNS(S, "title"); t.textContent = title; c.append(t); } return c; };
      let layer = document.createElementNS(S, "g"), here = document.createElementNS(S, "g");
      svg.append(layer, here);
      const setXZ = (nx, nz) => {
        x = Math.round(nx * 100) / 100; z = Math.round(nz * 100) / 100;
        xF.value = x; zF.value = z; this.set("Pos_X", x); this.set("Pos_Z", z); mark();
      };
      const mark = () => {
        while (here.firstChild) here.firstChild.remove();
        if (num(b.Map) === mapId) { const p = w2m(num(b.Pos_X), num(b.Pos_Z)); here.append(dot(p[0], p[1], 7, "gw-ch-mm-old", "stored position " + b.Pos_X + ", " + b.Pos_Z)); }
        if (x !== null && z !== null) { const p = w2m(x, z); here.append(dot(p[0], p[1], 8, "gw-ch-mm-new", "new position " + x + ", " + z)); }
        coord.textContent = "Position: " + (x === null ? "?" : x) + ", " + (z === null ? "?" : z) + " (the game's X / Z, -" + d.world + " .. " + d.world + ")";
      };
      svg.addEventListener("click", ev => {
        const c = this.canEdit("Pos_X"); if (!c.ok) { GW.status(c.why, "err"); return; }
        const r = svg.getBoundingClientRect();
        const p = m2w((ev.clientX - r.left) / r.width * 512, (ev.clientY - r.top) / r.height * 512);
        setXZ(p[0], p[1]);
      });
      svg.addEventListener("mousemove", ev => { const r = svg.getBoundingClientRect(); const p = m2w((ev.clientX - r.left) / r.width * 512, (ev.clientY - r.top) / r.height * 512); mm.dataset.help = "Click to move here: X " + p[0].toFixed(1) + ", Z " + p[1].toFixed(1); });
      const loadMap = async moved => {
        let m;
        try { m = await this.ctx.api("map/" + mapId); } catch (e) { GW.clear(info).append(h("span", { class: "tt-bad" }, e.message)); return; }
        GW.clear(info).append(h("b", null, m.name), " #" + m.id, m.in_server ? "" : h("span", { class: "tt-bad" }, " (not in map_templates: the server cannot load a character here)"),
          m.dungeon ? h("span", { class: "tt-bad", "data-help": m.dungeon }, " (dungeon map: the server sends a character saved here back to its home town; enter it in game)") : "");
        if (m.minimap) { img.src = m.minimap; img.classList.remove("hidden"); mm.classList.remove("nomap"); }
        else { img.removeAttribute("src"); img.classList.add("hidden"); mm.classList.add("nomap"); }
        while (layer.firstChild) layer.firstChild.remove();
        for (const s of m.safe || []) {
          const a = w2m(s.x1, s.z1), bq = w2m(s.x2, s.z1), c = w2m(s.x2, s.z2), dd = w2m(s.x1, s.z2);
          const poly = document.createElementNS(S, "polygon"); poly.setAttribute("points", [a, bq, c, dd].map(p => p.join(",")).join(" ")); poly.setAttribute("class", "gw-ch-mm-safe");
          const t = document.createElementNS(S, "title"); t.textContent = "safe area"; poly.append(t); layer.append(poly);
        }
        GW.clear(pts);
        const list = (m.points || []).concat((m.links || []).map(l => ({ group: "Exits", name: "to " + (l.to_name || ("map " + l.to)), x: l.x, z: l.z })));
        for (const p of list) {
          const q = w2m(p.x, p.z);
          const c = dot(q[0], q[1], 5, p.group === "Exits" ? "gw-ch-mm-exit" : "gw-ch-mm-pt", p.name + " (" + p.x + ", " + p.z + ")");
          c.addEventListener("click", ev => { ev.stopPropagation(); const k = this.canEdit("Pos_X"); if (!k.ok) { GW.status(k.why, "err"); return; } setXZ(p.x, p.z); });
          layer.append(c);
          pts.append(h("button", { class: "gw-ch-pt gw-ch-edit", type: "button", "data-help": "Put the character at " + p.name + " (" + p.x + ", " + p.z + ")", onclick: () => setXZ(p.x, p.z) },
            h("span", { class: "gw-ch-ptg" }, p.group || ""), " ", h("b", null, p.name), " ", h("span", { class: "gw-dim" }, p.x + ", " + p.z)));
        }
        if (!list.length) pts.append(h("div", { class: "gw-dim" }, "The client names no points on this map: click the minimap or type X / Z."));
        if (moved && list.length) setXZ(list[0].x, list[0].z);
        else if (moved) setXZ(0, 0);
        mark();
        this.fields.points = { el: pts };
        this.applyLock();
      };
      this.body.append(h("div", { class: "gw-ch-posgrid" },
        h("section", { class: "gw-frame-normalwindow gw-win gw-ch-poswin" }, h("div", { class: "gw-wtitle" }, "World map"), info, mm, coord,
          h("p", { class: "gw-dim gw-ch-note" }, "The game's own minimap (seen at 45 degrees, as in the game). Blue dots: named places; orange: exits to other maps; green: safe areas; white ring: the stored position; yellow: the new one.")),
        h("section", { class: "gw-frame-normalwindow gw-win gw-ch-posside" }, h("div", { class: "gw-wtitle" }, "Position"), this.appliesLine(), mapRow, xF, zF,
          h("p", { class: "gw-dim gw-ch-note" }, "An online character is teleported at once; an offline one appears here at the next login."),
          h("h3", null, "Places on this map"), pts)));
      loadMap(false);
      GW.catalog.load("map").catch(() => {});
    },

    // ---------------------------------------------------------------- account
    drawAccountTab() {
      const list = h("div", { class: "gw-ch-acclist", role: "list" });
      const search = h("input", { class: "gw-ch-input", type: "search", placeholder: "Search user name, e-mail or character", "aria-label": "Search accounts" });
      const count = h("span", { class: "gw-dim" });
      // W4A: deleted accounts (kept, restorable any time: NODELETE) are hidden unless asked for
      const showDel = h("input", { type: "checkbox", "aria-label": "Show deleted accounts" });
      const delLabel = h("label", { class: "gw-dim", "data-help": "Accounts deleted in the editor are kept (nobody can log in, the name stays taken) and can be restored any time. Nothing removes them unless you use Delete permanently. Tick to list them." }, showDel, " Show deleted");
      const holdsBox = h("details", { class: "gw-ch-holds" }, h("summary", { "data-help": "User names nobody can register again: the old names of renamed accounts, the names of deleted accounts and names reserved by hand. The game's first-login registration, the sign-up site and this editor all refuse them." }, "Held user names"));
      holdsBox.addEventListener("toggle", () => { if (holdsBox.open) this.loadHolds(holdsBox); });
      // W23: accounts deleted completely, each with a one-click Restore from its backup
      const fullBox = h("details", { class: "gw-ch-holds" }, h("summary", { "data-help": "Accounts and characters removed with Delete completely / Delete permanently. Each one has a full backup; Restore puts every row back exactly as it was." }, "Deleted completely"));
      fullBox.addEventListener("toggle", () => { if (fullBox.open) this.loadFullDeletes(fullBox); });
      this.fullBox = fullBox;
      this.accDetail = h("section", { class: "gw-frame-normalwindow gw-win gw-ch-accdetail" }, h("div", { class: "gw-wtitle" }, "Account"));
      const newBtn = h("button", { class: "gw-btnx", type: "button", disabled: !this.d.writable || null, "data-help": "Make a new login (user name + password), written exactly like the game server's own first-login registration." }, "+ New account");
      newBtn.addEventListener("click", () => this.newAccount());
      this.body.append(h("div", { class: "gw-ch-accgrid" },
        h("section", { class: "gw-frame-normalwindow gw-win gw-ch-accleft" }, h("div", { class: "gw-wtitle" }, "Accounts"),
          h("div", { class: "gw-ch-acctools" }, newBtn, search, count, delLabel), list, holdsBox, fullBox),
        this.accDetail));
      this.accList = list; this.accCount = count;
      let t = null;
      search.addEventListener("input", () => { clearTimeout(t); t = setTimeout(() => this.loadAccounts(search.value), 250); });
      showDel.addEventListener("change", () => { this.showDeleted = showDel.checked; this.loadAccounts(search.value); });
      this.loadAccounts("");
      this.showAccount(this.d.base.account_id);
    },
    async loadAccounts(q) {
      let r;
      try { r = await this.ctx.api("accounts?q=" + encodeURIComponent(q || "") + (this.showDeleted ? "&deleted=1" : "")); } catch (e) { GW.clear(this.accList).append(h("div", { class: "tt-bad" }, e.message)); return; }
      this.userRule = r.user_rule;
      this.accCount.textContent = r.accounts.length + " account" + (r.accounts.length === 1 ? "" : "s") + (r.hidden_deleted ? " (" + r.hidden_deleted + " deleted hidden)" : "");
      GW.clear(this.accList);
      for (const a of r.accounts) {
        this.accList.append(h("button", { class: "gw-ch-accrow" + (this.acct && this.acct.id === a.id ? " on" : ""), type: "button", role: "listitem", "data-id": a.id, onclick: () => this.showAccount(a.id) },
          h("span", { class: "gw-dot " + (a.online ? "on" : "off"), "data-help": a.online ? "logged in now" : "logged out" }),
          h("span", { class: "nm" }, a.username, a.deleted ? h("span", { class: "gw-chip never", "data-help": "Deleted in the editor: kept and restorable any time. Only Delete permanently removes it." }, "deleted") : a.banned ? h("span", { class: "gw-chip restart" }, "banned") : null,
            a.donator_tier ? h("span", { class: "gw-chip login" }, a.tier_name) : null,
            a.game_safe_name ? null : h("span", { class: "gw-chip never", "data-help": "This user name has capital letters or symbols: the 2.51 game client cannot log in with it. Rename it (" + r.user_rule + ")." }, "client cannot log in")),
          h("span", { class: "sub" }, "#" + a.id + " · " + (a.characters.length ? a.characters.map(c => c.name).join(", ") : "no characters yet"))));
      }
      if (!r.accounts.length) this.accList.append(h("div", { class: "gw-dim" }, q ? "No account matches." : "No accounts yet."));
    },
    async showAccount(id, keepScroll) {
      let a;
      try { a = await this.ctx.api("account/" + id); } catch (e) { GW.status(e.message, "err"); return; }
      this.acct = a;
      for (const x of (this.accList ? this.accList.querySelectorAll(".gw-ch-accrow") : [])) x.classList.toggle("on", Number(x.dataset.id) === a.id);
      const D = this.accDetail;
      if (!D) return;
      void keepScroll;
      const ro = !this.d.writable;
      const mine = a.id === this.d.base.account_id;
      GW.clear(D).append(h("div", { class: "gw-wtitle" }, "Account " + a.username + (mine ? " (this character's)" : "")));
      const kv = (label, field, ...v) => h("tr", null, h("th", { "data-field": field ? "accounts." + field : null }, label), h("td", null, ...v));
      D.append(h("table", { class: "gw-ch-kv" },
        kv("User name", "username", h("b", { class: "gw-value" }, a.username), h("span", { class: "gw-dim" }, "  #" + a.id),
          a.game_safe_name ? null : h("span", { class: "tt-bad", "data-help": "The 2.51 client cannot log in with capital letters or symbols. Rename it." }, "  the game client cannot log in with this name")),
        kv("State", null, h("span", { class: "gw-dot " + (a.online ? "on" : "off") }), a.online ? "logged in" : "logged out",
          a.banned ? h("span", { class: "gw-chip restart", "data-help": a.ban_effective ? "The login is refused." : "This game server does not enforce bans." }, "banned") : null),
        kv("Password", "password", a.hashed ? "stored as a secure hash (nobody can read it back)" : "stored in an old format: set a new one"),
        kv("Last login", "last_login_time", when(a.last_login_time)), kv("Last logout", "last_logout_time", when(a.last_logout_time)),
        kv("Time online", "total_online_time", fmt(a.total_online_time) + " s"),
        kv("Realm", null, (a.realms || []).map(r => h("span", { class: "gw-chip never", "data-help": "The account is known on this realm (added with its first character).\nCharacters: " + a.characters.filter(c => c.state === "active" && c.realm === r.realm_id).length + " of " + (a.character_slots || 1) + " (Server rates: Characters per account, Characters the game client can show)" }, "realm " + r.realm_id)))));

      // ---- W4A: a deleted account (restorable)
      if (a.deleted) {
        const d = a.deletion || {};
        D.append(h("div", { class: "gw-ch-deleted", role: "status" },
          h("p", { class: "tt-bad" }, "Deleted " + when(d.deleted_at) + ". Nobody can log in with it and its name stays taken. It is kept until someone uses Delete permanently (below); Restore brings it back any time."),
          // SOFTDEL-NAMES: its characters' names are free meanwhile
          (a.characters || []).some(c => c.name_released) ? h("p", { class: "gw-dim" }, "Its characters' names (" + a.characters.filter(c => c.name_released).map(c => c.name).join(", ") + ") are free for new characters while it is deleted. If one is taken, Restore asks for a new name.") : null,
          h("button", { class: "gw-btnx", type: "button", disabled: ro || null, "data-help": "Undo the delete: the account can log in again" + (d.previous_status === 1 ? " (it stays banned, as it was before)." : "."), onclick: () => this.restoreAccount(a) }, "Restore account")));
      }

      // ---- characters (delete / restore the game's way)
      const chars = h("div", { class: "gw-ch-acchars" });
      // MULTICHAR: the server's limit per account and realm (Server rates), and how many are used
      const slots = a.character_slots || 1;
      const activeIn = realm => a.characters.filter(o => o.state === "active" && o.realm === realm).length;
      for (const c of a.characters) {
        const deleted = c.state === "deleted";
        chars.append(h("div", { class: "gw-ch-acchar" + (deleted ? " deleted" : "") },
          h("span", { class: "gw-dot " + (c.online ? "on" : "off") }),
          h("a", { href: "#/character/" + c.id + "/sheet", "data-help": "Open " + c.name + " in the Character editor" }, h("b", null, c.name)),
          h("span", { class: "gw-dim" }, " Lv " + c.level + " " + c.class + " · " + c.camp_name),
          deleted ? h("span", { class: "gw-chip restart", "data-help": "Deleted " + when(c.deleted_at) + ". It is kept with everything it had: nothing removes it by itself. Restore or Swap in brings it back at any age; only Delete permanently removes it." }, "deleted " + this.daysAgo(c.deleted_days)) : null,
          !deleted ? h("button", { class: "gw-btnx small danger", type: "button", disabled: ro || null, "data-help": "Delete this character the game's way. It is kept and can be restored here at any time.",
            onclick: () => this.lifecycle(c, "delete") }, "Delete") : null,
          deleted && activeIn(c.realm) < slots ? h("button", { class: "gw-btnx small", type: "button", disabled: ro || null, "data-help": "Bring the character back into a free character slot (" + activeIn(c.realm) + " of " + slots + " used), at any age.", onclick: () => this.lifecycle(c, "restore") }, "Restore") : null,
          deleted && activeIn(c.realm) > slots ? h("span", { class: "gw-dim", "data-help": "The account has more active characters than the limit allows (the limit was lowered). Delete one before this one can come back." }, " over the limit (" + activeIn(c.realm) + " of " + slots + ")") : null,
          deleted && activeIn(c.realm) === slots && activeIn(c.realm) > 0 ? h("button", { class: "gw-btnx small", type: "button", disabled: ro || null,
            "data-help": "All " + slots + " character slot" + (slots === 1 ? " is" : "s are") + " used: delete one active character the game's way (it is kept and can be restored) and restore this one, in one step.", onclick: () => this.swapChar(c, a.characters.filter(o => o.state === "active" && o.realm === c.realm)) }, "Swap in") : null,
          deleted ? h("button", { class: "gw-btnx small danger", type: "button", disabled: ro || null,
            "data-help": "Remove this deleted character and everything that belongs to it for good. The account and its other characters stay.\n• A full backup of every row is written first.\n• Restore puts it back (Deleted completely, in the account list).\n• Refused while the account is logged in.",
            onclick: () => this.charFullDelete(a, c) }, "Delete permanently") : null));
      }
      if (!a.characters.length) chars.append(h("div", { class: "gw-dim" }, "No characters yet: the player makes one at the character screen after logging in."));
      D.append(h("h3", null, "Characters"), chars, h("p", { class: "gw-dim gw-ch-note" }, slots === 1 ? "One active character per account (the server's rule)." : "Up to " + slots + " active characters per account in each realm (Server rates)."));

      // ---- user name + password
      const userIn = h("input", { class: "gw-ch-input", value: a.username, maxlength: 16, spellcheck: "false", autocomplete: "off", "aria-label": "New user name" });
      const pw = this.pwBox("gw-ch-newpw");
      D.append(h("h3", { "data-field": "accounts.username" }, "Login"),
        h("div", { class: "gw-ch-fgrid" },
          h("label", { "data-field": "accounts.username" }, "User name"),
          h("span", { class: "gw-ch-line" }, userIn, h("button", { class: "gw-btnx small", type: "button", disabled: ro || null, onclick: () => this.rename(a, userIn.value) }, "Rename")),
          h("label", { "data-field": "accounts.password" }, "New password"),
          h("span", { class: "gw-ch-line" }, pw.el, h("button", { class: "gw-btnx small", type: "button", disabled: ro || null, onclick: () => this.password(a, pw) }, "Set password"))),
        h("p", { class: "gw-dim gw-ch-note" }, "User name: " + (a.user_rule || "") + ". Password: 4-32 characters; stored scrambled the same way the game does, never kept by the editor." +
          ((a.w4 || {}).holds ? " A rename holds the old name: nobody can register it again." : "")),
        (a.holds || []).length ? h("p", { class: "gw-dim gw-ch-note" }, "Names held for this account: ", (a.holds || []).map(x => h("span", { class: "gw-chip never", "data-help": x.reason + " " + when(x.held_at) + (x.note ? " - " + x.note : "") }, x.username))) : null);

      // ---- e-mail, donator, ban
      const email = h("input", { class: "gw-ch-input", type: "email", value: a.email || "", maxlength: 255, "aria-label": "E-mail" });
      const tier = h("select", { class: "gw-ch-input", "aria-label": "Donator tier" }, Object.entries(a.tiers).map(([k, v]) => h("option", { value: k, selected: Number(k) === a.donator_tier || null }, k + " - " + v)));
      const exp = h("input", { class: "gw-ch-input", type: "date", value: a.donator_expires_at ? String(a.donator_expires_at).slice(0, 10) : "", "aria-label": "Donator tier ends" });
      D.append(h("h3", null, "Details"),
        h("div", { class: "gw-ch-fgrid" },
          h("label", { "data-field": "accounts.email" }, "E-mail"), h("span", null, email,
            a.signup_email ? h("span", { class: "gw-dim", "data-help": "The sign-up website's copy of the e-mail. Changing the e-mail here resets its verification." }, a.signup_email.verified_at ? "  verified " + when(a.signup_email.verified_at) : "  not verified") : null),
          h("label", { "data-field": "accounts.donator_tier" }, "Donator tier"), tier,
          h("label", { "data-field": "accounts.donator_expires_at" }, "Tier ends"), h("span", null, exp, h("span", { class: "gw-dim" }, " empty = never"))),
        h("div", { class: "gw-ch-line" }, GW.appliesChip("next_login"),
          h("button", { class: "gw-btnx", type: "button", disabled: ro || null, onclick: async () => {
            const body = { expected: { email: a.email, donator_tier: a.donator_tier } };
            if (email.value !== (a.email || "")) body.email = email.value;
            if (Number(tier.value) !== a.donator_tier) body.donator_tier = Number(tier.value);
            const old = a.donator_expires_at ? String(a.donator_expires_at).slice(0, 10) : "";
            if (exp.value !== old) body.donator_expires_at = exp.value || null;
            if (Object.keys(body).length === 1) { GW.status("nothing changed"); return; }
            try { const r = await this.ctx.api("account/" + a.id + "/edit", body); this.done(r); this.afterAccount(r); }
            catch (e) { if (await GW.writeError(e) === "conflict") this.showAccount(a.id); }
          } }, "Save details")),
        h("h3", { "data-field": "accounts.status" }, "Status (ban)"),
        h("div", { class: "gw-ch-line" },
          h("button", { class: "gw-btnx" + (a.banned ? "" : " danger"), type: "button", disabled: ro || null, onclick: () => this.ban(a) }, a.banned ? "Unban" : "Ban this account"),
          h("span", { class: "gw-dim" }, a.ban_effective ? "The running server refuses a banned login and kicks an online player." : "This game server does not enforce bans yet.")));

      // ---- entitlements
      const ents = h("div", { class: "gw-ch-ents" });
      for (const e of a.entitlements || []) {
        const active = !e.revoked_at && (!e.expires_at || new Date(e.expires_at) > new Date());
        const endIn = h("input", { class: "gw-ch-input", type: "date", value: e.expires_at ? String(e.expires_at).slice(0, 10) : "", "aria-label": "Ends" });
        ents.append(h("div", { class: "gw-ch-ent" + (active ? "" : " off") },
          h("b", { "data-help": (a.entitlement_keys || {})[e.entitlement_key] || "" }, e.entitlement_key.replace("_", " ")),
          h("span", { class: "gw-chip " + (active ? "now" : "never") }, e.revoked_at ? "revoked" : active ? "active" : "ended"),
          h("span", { class: "gw-dim" }, " from " + when(e.starts_at) + " · source " + e.source),
          !e.revoked_at ? h("span", { class: "gw-ch-line" }, endIn,
            h("button", { class: "gw-btnx small", type: "button", disabled: ro || null, onclick: () => this.entitlement(a, { op: "expiry", id: e.id, expires_at: endIn.value || null }) }, "Set end"),
            h("button", { class: "gw-btnx small danger", type: "button", disabled: ro || null, onclick: () => this.entitlement(a, { op: "revoke", id: e.id }) }, "Revoke")) : null));
      }
      if (!(a.entitlements || []).length) ents.append(h("div", { class: "gw-dim" }, "No perks."));
      const bpEnd = h("input", { class: "gw-ch-input", type: "date", "aria-label": "Battle pass ends" });
      D.append(h("h3", { "data-help": "Perks the game server checks each time they are used. " + ((a.entitlement_keys || {}).battle_pass || "") }, "Perks (entitlements)"), ents,
        h("div", { class: "gw-ch-line" }, h("span", { class: "gw-label" }, "Battle pass ends"), bpEnd, h("span", { class: "gw-dim" }, "empty = never"),
          h("button", { class: "gw-btnx small", type: "button", disabled: ro || null, "data-help": (a.entitlement_keys || {}).battle_pass, onclick: () => this.entitlement(a, { op: "grant", key: "battle_pass", expires_at: bpEnd.value || null }) }, "Grant battle pass"),
          GW.appliesChip("now", "applies at the next use")));

      // ---- delete (the plan is read separately: it walks every foreign key of the database)
      const delBox = h("div", { class: "gw-ch-delbox" }, h("p", { class: "gw-dim" }, "Checking what a delete would remove ..."));
      const softOk = (a.w4 || {}).holds && (a.w4 || {}).deletions;
      D.append(h("h3", { class: "tt-bad" }, "Delete"),
        a.deleted ? null : h("div", { class: "gw-ch-line" },
          h("button", { class: "gw-btnx danger", type: "button", disabled: ro || !softOk || null,
            "data-help": softOk ? "Hide the account and make it unusable. It is kept and can be restored any time; nothing removes it unless you use Delete permanently. The user name can never be registered again." : "Needs a server update.",
            onclick: () => this.deleteAccount(a, "soft") }, "Delete (kept, can be restored)"),
          softOk ? null : h("span", { class: "gw-dim" }, "needs a server update")),
        h("div", { class: "gw-ch-line" },
          h("button", { class: "gw-btnx danger", type: "button", disabled: ro || null,
            "data-help": "Removes the account, all its characters, everything that belongs to them and its sign-up site record, now.\n• A full backup of every row is written first.\n• Restore puts it all back in one click (Deleted completely, in the account list).\n• Refused while the account is logged in. The user name stays held.",
            onclick: () => this.fullDelete(a) }, a.deleted ? "Delete permanently (a backup is kept)" : "Delete now, completely (a backup is kept)")),
        h("p", { class: "gw-dim" }, a.deleted ? "Delete permanently removes the account, its characters and everything that belongs to them; Restore in the account list (Deleted completely) brings it all back."
          : "The first hides the account and keeps it until you delete it permanently. The second removes the account, its characters and everything that belongs to them at once; Restore in the account list brings it all back."));
      // the older delete / wipe / retire options were retired from the page (one restorable and one complete delete)
      return;
      this.ctx.api("account/" + a.id + "/delete-plan").then(P => {
        if (!this.acct || this.acct.id !== a.id) return;
        a._notRestorable = P.not_restorable || [];
        a._wipeNotRestorable = ((P.wipe || {}).not_restorable || []).concat(P.not_restorable || []);
        const tbl = h("table", { class: "gw-ch-deltbl" }, h("tr", null, h("th", null, "Table"), h("th", null, "Rows"), h("th", null, "Undo")),
          (P.tables || []).concat(((P.wipe || {}).tables || []).map(t => Object.assign({}, t, { label: (t.label || t.table) + " (removed by Wipe only)" }))).map(t => h("tr", null, h("td", { "data-help": t.label }, t.table), h("td", null, fmt(t.rows)), h("td", null, t.undo ? "yes" : "no (kept in the backup file)"))));
        GW.clear(delBox).append(
          P.can_delete ? h("p", null, "A permanent delete removes the account and " + fmt(P.total_rows - 1) + " rows that belong to it (the same cascade the server uses when it purges a character). A backup is taken first; Undo in the change log puts it back" +
            ((P.not_restorable || []).length ? ", except " + P.not_restorable.join(", ") + " (the database numbers those rows itself, so Undo cannot re-insert them; they stay in the backup file)." : "."))
            : h("div", null, h("p", { class: "tt-bad" }, "A plain delete is blocked: the game keeps records that point at this account (kills, loot and claims it has settled):"),
              h("ul", null, Object.values((P.blockers || []).reduce((m, x) => { if (!m[x.table] || m[x.table].rows < x.rows) m[x.table] = x; return m; }, {})).map(x => h("li", null, h("b", null, x.table), " " + fmt(x.rows) + " row" + (x.rows === 1 ? "" : "s") + " - " + (x.what || "")))),
              (P.wipe || {}).can_wipe ? h("p", null, "Wipe account removes the account and these records together.")
                : (P.wipe || {}).function_installed === false && !((P.wipe || {}).hard_blockers || []).length
                  ? h("p", { class: "tt-bad" }, "Wipe needs one small database function that is not installed yet. Run deploy-editor-changes.sh once; nothing else changes.")
                  : h("p", { class: "tt-bad" }, "A wipe is blocked too, by something that other players depend on: " + ((P.wipe || {}).hard_blockers || []).map(x => x.table + (x.what ? " (" + x.what + ")" : "")).join("; ") + ". Remove that first (a guild: transfer or disband it in the Guild editor).")),
          h("details", null, h("summary", null, "What a delete or wipe would remove"), tbl),
          h("div", { class: "gw-ch-line" },
            h("button", { class: "gw-btnx danger", type: "button", disabled: ro || !P.can_delete || null, "data-help": P.can_delete ? "Remove the account and everything that belongs to it." : "Blocked by evidence rows; use Retire.", onclick: () => this.deleteAccount(a, "delete") }, "Delete account for good"),
            h("button", { class: "gw-btnx danger", type: "button", disabled: ro || !(P.wipe || {}).can_wipe || null, "data-help": (P.wipe || {}).can_wipe ? "Remove the account, all its characters and its kill, loot and claim records (" + fmt((P.wipe || {}).total_rows) + " rows in all). Works even when a plain delete is blocked." : "Blocked by something outside the account's own records (see above).", onclick: () => this.deleteAccount(a, "wipe") }, "Wipe account"),
            h("button", { class: "gw-btnx danger", type: "button", disabled: ro || null, "data-help": "What the game itself allows: delete the characters the game's way (kept, restorable) and ban the account.", onclick: () => this.deleteAccount(a, "retire") }, "Retire (delete characters + ban)")));
      }).catch(e => GW.clear(delBox).append(h("p", { class: "tt-bad" }, e.message)));
    },
    pwBox(id) {
      const input = h("input", { id, class: "gw-ch-input", type: "password", autocomplete: "new-password", maxlength: 32, spellcheck: "false", "aria-label": "Password" });
      const eye = h("button", { class: "gw-btnx small", type: "button", "aria-label": "Show password", onclick: () => { input.type = input.type === "password" ? "text" : "password"; eye.textContent = input.type === "password" ? "Show" : "Hide"; } }, "Show");
      return { el: h("span", { class: "gw-ch-pw" }, input, eye), input };
    },
    afterAccount(r) { if (r && r.account) { this.showAccount(r.account.id); this.loadAccounts(""); } },
    async rename(a, name) {
      name = (name || "").trim();
      if (!/^[a-z0-9]{4,16}$/.test(name)) { GW.alert("The user name must be " + (a.user_rule || "4-16 lower-case letters and digits") + ".", "Rename"); return; }
      if (!await GW.confirm({ title: "Rename " + a.username + "?", message: "The player logs in as |cFFFFFF00" + name + "|cFFFFFFFF from now on. The password stays the same.", ok: "Rename" })) return;
      try { const r = await this.ctx.api("account/" + a.id + "/rename", { username: name, expected: a.username }); this.done(r); if (r.note) GW.status(r.note, "ok"); this.afterAccount(r); }
      catch (e) { await GW.writeError(e); }
    },
    async password(a, pw) {
      const v = pw.input.value;
      if (v.length < 4) { GW.alert("The password must be at least 4 characters.", "Password"); return; }
      if (!await GW.confirm({ title: "Change the password?", message: "The new password works from the next login of " + a.username + ". A player who is in the game now stays in.", ok: "Change it" })) return;
      try { const r = await this.ctx.api("account/" + a.id + "/password", { password: v }); pw.input.value = ""; this.done(r, "password changed for " + a.username); this.afterAccount(r); }
      catch (e) { await GW.writeError(e); }
    },
    async ban(a) {
      const on = !a.banned;
      const msg = on ? ("Nobody can log in as " + a.username + " while banned." + (a.online ? " Online characters are disconnected." : "") +
        (a.ban_effective ? "" : "\n\nNote: the server running now (stock) ignores the ban flag; it works once the round-2 update is installed.")) : "The account can log in again.";
      if (!await GW.confirm({ title: (on ? "Ban " : "Unban ") + a.username + "?", message: msg, ok: on ? "Ban" : "Unban", danger: on })) return;
      try { const r = await this.ctx.api("account/" + a.id + "/ban", { banned: on }); this.done(r); if (r.note) GW.status(r.note); this.afterAccount(r); }
      catch (e) { await GW.writeError(e); }
    },
    async entitlement(a, body) {
      try { const r = await this.ctx.api("account/" + a.id + "/entitlement", body); this.done(r); this.afterAccount(r); }
      catch (e) { await GW.writeError(e); }
    },
    async lifecycle(c, op) {
      let body = {};
      if (op === "delete") {
        const inp = h("input", { class: "gw-ch-input", "aria-label": "Type the character name", autocomplete: "off" });
        const ok = await GW.confirm({ title: "Delete " + c.name + "?", danger: true, ok: "Delete", el: h("div", { class: "gw-mod-character" },
          h("p", null, "The character is deleted the game's way. It is kept with everything it had and can be restored here at any time; only Delete permanently removes it."),
          h("p", null, "Type ", h("b", null, c.name), " to confirm:"), inp) });
        if (!ok) return;
        body = { confirm: inp.value };
      } else {
        // CHARNAMES (the admin, 25 Nov): an active character may have taken the name since the delete: ask for a new one
        let chk;
        try { chk = await this.ctx.api("lifecycle/" + c.id + "/name-check"); } catch (e) { await GW.writeError(e); return; }
        if (chk.taken_by) {
          const n = await this.askNewNames(Object.assign({}, chk, { characters: [chk] }), c.name);
          if (!n) return;
          body = { new_name: n[c.id] };
        } else if (!await GW.confirm({ title: "Restore " + c.name + "?", message: "The character comes back as it was when it was deleted.", ok: "Restore" })) return;
        return this.restoreCall("lifecycle/" + c.id + "/restore", body, c.name);
      }
      try { const r = await this.ctx.api("lifecycle/" + c.id + "/" + op, body); this.done(r); this.afterAccount(r); }
      catch (e) { await GW.writeError(e); }
    },
    // CHARNAMES: the game's create-screen rule for a new name (server: character.py _new_name_problem)
    nameProblem(v, rules) {
      const s = String(v || "").trim();
      if (s.length < rules.min || s.length > rules.max || !/^[A-Za-z0-9_\-.](?:[A-Za-z0-9_\-. ]*[A-Za-z0-9_\-.])?$/.test(s))
        return "a new name is " + rules.rule;
      return "";
    },
    // info = {characters: [{id, name, taken_by: {id, name}, suggestion}], rule, min, max} -> {id: new name} or null
    async askNewNames(info, what) {
      const chars = info.characters || [];
      const rows = chars.map(c => {
        const inp = h("input", { class: "gw-ch-input gw-ch-newname", maxlength: info.max, autocomplete: "off", value: c.suggestion || "",
          "aria-label": "New name for " + c.name });
        const msg = h("span", { class: "tt-bad gw-ch-newname-msg" });
        const check = () => { msg.textContent = this.nameProblem(inp.value, info); };
        inp.oninput = check;
        const el = h("div", { class: "gw-ch-newname-row" },
          h("p", null, h("b", null, c.name), " is now the name of active character #" + c.taken_by.id + " " + c.taken_by.name + "."),
          h("label", null, "New name: ", inp),
          c.suggestion ? h("button", { class: "gw-btnx small gw-ch-append", type: "button", "data-help": "Use the old name with the first free number on the end.",
            onclick: () => { inp.value = c.suggestion; check(); } }, "Append a number (" + c.suggestion + ")") : null,
          msg);
        return { c, inp, el };
      });
      for (;;) {
        const ok = await GW.confirm({ title: "New name for " + chars.map(c => c.name).join(", "), ok: "Restore with this name", el: h("div", { class: "gw-mod-character" },
          h("p", null, what + " cannot come back under " + (rows.length === 1 ? "its old name" : "the old names") + ": names are unique among active characters, without regard to case (deleted characters do not keep theirs). Enter a new name or append a number. A new name is " + info.rule + "."),
          rows.map(r => r.el),
          h("p", { class: "gw-dim" }, "The rename and the restore are one change: Undo in the change log puts both back.")) });
        if (!ok) return null;
        const seen = {}, bad = [];
        for (const r of rows) {
          const v = r.inp.value.trim(), why = this.nameProblem(v, info);
          if (why) bad.push(r.c.name + ": " + why);
          else if (seen[v.toLowerCase()]) bad.push(r.c.name + ": " + v + " is chosen twice");
          seen[v.toLowerCase()] = 1;
        }
        if (!bad.length) return Object.fromEntries(rows.map(r => [r.c.id, r.inp.value.trim()]));
        await GW.alert(bad.join("\n"), "Check the new name");
      }
    },
    // POST a restore; a 409 name_taken (the name was taken after the page's check, caught by the server's check or by
    // the unique index inside the write) asks for a new name and tries once more
    async restoreCall(path, body, what, after) {
      for (let tries = 0; tries < 2; tries++) {
        try {
          const r = await this.ctx.api(path, body);
          this.done(r);
          const ren = [].concat(r.renamed || []);
          if (ren.length) GW.status("restored as " + ren.map(x => x.from + " -> " + x.to).join(", "), "ok");
          if (after) after(r); else this.afterAccount(r);
          return r;
        } catch (e) {
          const nt = e && e.status === 409 && e.data && e.data.name_taken;
          if (!nt || tries) { await GW.writeError(e); return null; }
          const n = await this.askNewNames(nt, what);
          if (!n) return null;
          body = Object.assign({}, body, body.file || body.names ? { names: Object.assign({}, body.names, n) } : { new_name: n[nt.characters[0].id] });
        }
      }
      return null;
    },
    async swapChar(c, actives) {
      // MULTICHAR: with several active characters the typed name picks which one is deleted
      const names = actives.map(o => o.name);
      const inp = h("input", { class: "gw-ch-input", "aria-label": "Type the active character's name", autocomplete: "off" });
      if (!await GW.confirm({ title: "Swap in " + c.name + "?", danger: true, ok: "Swap", el: h("div", { class: "gw-mod-character" },
        h("p", null, (names.length === 1 ? names[0] + " is" : "The active character you name is") + " deleted the game's way (it is kept and can be restored) and " + c.name + " comes back as it was."),
        h("p", null, "Type ", names.length === 1 ? h("b", null, names[0]) : h("span", null, "one of ", h("b", null, names.join(", "))), " to confirm:"), inp) })) return;
      const act = actives.find(o => o.name === inp.value.trim());
      if (!act) { await GW.writeError(new Error("type the name of one of the active characters: " + names.join(", "))); return; }
      const body = { confirm: act.name };
      let chk;   // CHARNAMES: the swapped-out character does not hold its name; anyone else's active one does
      try { chk = await this.ctx.api("lifecycle/" + c.id + "/name-check?swap=1&with=" + act.id); } catch (e) { await GW.writeError(e); return; }
      if (chk.taken_by) {
        const n = await this.askNewNames(Object.assign({}, chk, { characters: [chk] }), c.name);
        if (!n) return;
        body.new_name = n[c.id];
      }
      return this.restoreCall("lifecycle/" + c.id + "/swap", body, c.name);
    },
    async deleteAccount(a, mode) {
      const inp = h("input", { class: "gw-ch-input", "aria-label": "Type the user name", autocomplete: "off" });
      const text = mode === "wipe"
        ? "Account " + a.username + " is wiped: the account, all its characters (" + (a.characters.map(c => c.name).join(", ") || "none") + ") and every kill, loot and claim record it has are removed for good. A backup is taken first; Undo in the change log puts it all back" + ((a._wipeNotRestorable || a._notRestorable || []).length ? ", except " + (a._wipeNotRestorable || a._notRestorable).join(", ") + " (kept in the backup file only)." : ".")
        : mode === "soft"
        ? "Account " + a.username + " is deleted: nobody can log in with it, it is hidden from the account list and its name can never be registered again; its characters' names are free for new characters at once (a Restore asks for a new name if one is taken by then). It is kept with its characters (" + (a.characters.map(c => c.name).join(", ") || "none") + ") and can be restored any time (Show deleted); nothing removes it unless you use Delete permanently."
        : mode === "delete"
        ? "Account " + a.username + " and everything that belongs to it (" + a.characters.map(c => c.name).join(", ") + ") is removed for good. A backup is taken first; Undo in the change log puts it back" + ((a._notRestorable || []).length ? ", except " + a._notRestorable.join(", ") + " (kept in the backup file only)." : ".")
        : "Every active character of " + a.username + " is deleted the game's way (kept, restorable) and the account is banned." + (a.ban_effective ? "" : " The server running now ignores the ban until the round-2 update.");
      const ok = await GW.confirm({ title: (mode === "wipe" ? "Wipe " : mode === "delete" || mode === "soft" ? "Delete " : "Retire ") + a.username + "?", danger: true, ok: mode === "wipe" ? "Wipe for good" : mode === "delete" ? "Delete for good" : mode === "soft" ? "Delete" : "Retire",
        el: h("div", { class: "gw-mod-character" }, h("p", null, text), h("p", null, "Type ", h("b", null, a.username), " to confirm:"), inp) });
      if (!ok) return;
      try {
        const r = await this.ctx.api("account/" + a.id + "/delete", { confirm: inp.value, mode });
        this.done(r);
        if (r.note) GW.alert(r.note, mode === "wipe" ? "Account wiped" : mode === "delete" || mode === "soft" ? "Account deleted" : "Account retired");
        if (mode === "delete" || mode === "wipe") { await this.loadAccounts(""); GW.clear(this.accDetail).append(h("div", { class: "gw-wtitle" }, "Account"), h("p", { class: "gw-dim" }, "Account " + a.username + " was deleted. Undo is in the change log (and on the bar above).")); }
        else this.afterAccount(r);
      } catch (e) { await GW.writeError(e); }
    },
    // W23: delete an account completely (plan first, typed confirmation) and restore it from its backup
    async fullDelete(a) {
      let P;
      GW.status("Checking everything that belongs to " + a.username + " ...");
      try { P = await this.ctx.api("account/" + a.id + "/full-delete-plan"); } catch (e) { await GW.writeError(e); return; }
      GW.status("");
      const tbl = h("table", { class: "gw-ch-deltbl" }, h("tr", null, h("th", null, "Table"), h("th", null, "Rows"), h("th", null, "Why")),
        P.tables.map(t => h("tr", null, h("td", { "data-help": t.label || t.table }, t.table.replace(/^public\./, "")), h("td", null, fmt(t.rows)),
          h("td", null, { cascade: "belongs to the account", evidence: "kill / loot / claim record", "sign-up site": "sign-up site", "by number": "holds its number" }[t.why] || t.why))));
      const kept = h("ul", { class: "gw-dim" }, P.kept.filter(k => !/_ids$/.test(k.column)).map(k => h("li", null, k.qt.replace(/^public\./, "") + "." + k.column + ": " + k.why)));
      if (!P.can_delete) {
        await GW.confirm({ title: "Delete completely", ok: "OK", cancel: false, el: h("div", { class: "gw-mod-character" }, h("p", { class: "tt-bad" }, "Account " + a.username + " cannot be deleted completely:"),
          h("ul", null, P.blockers.map(b => h("li", null, b)))) });
        return;
      }
      const inp = h("input", { class: "gw-ch-input", "aria-label": "Type the user name", autocomplete: "off" });
      const ok = await GW.confirm({ title: "Delete " + a.username + " completely?", danger: true, ok: "Delete completely",
        el: h("div", { class: "gw-mod-character" },
          h("p", null, "Account " + a.username + ", its characters (" + (P.account.characters.join(", ") || "none") + ") and " + fmt(P.total_rows) + " rows in " + P.tables.length + " tables are removed now, also from the sign-up site. A backup of every row is written first; Restore (Deleted completely, in the account list) puts it all back."),
          h("details", null, h("summary", null, "What is removed"), tbl),
          h("details", null, h("summary", null, "What stays, and why"), kept),
          (P.unreviewed || []).length ? h("p", { class: "gw-dim" }, "Not checked (left alone): " + P.unreviewed.map(u => u.qt + "." + u.column).join(", ")) : null,
          h("p", null, "Type ", h("b", null, a.username), " to confirm:"), inp) });
      if (!ok) return;
      try {
        const r = await this.ctx.api("account/" + a.id + "/full-delete", { confirm: inp.value });
        this.acct = null;                       // gone: the change event must not reload it
        this.done(r);
        GW.alert(r.note + (a.id === this.d.base.account_id ? "\n\nThis page's character belonged to it: choose another character in the top bar." : ""), "Account deleted completely");
        await this.loadAccounts("");
        GW.clear(this.accDetail).append(h("div", { class: "gw-wtitle" }, "Account"), h("p", { class: "gw-dim" }, "Account " + a.username + " was deleted completely. Restore it from Deleted completely in the account list."));
        if (this.fullBox) { this.fullBox.open = true; this.loadFullDeletes(this.fullBox); }
      } catch (e) { await GW.writeError(e); }
    },
    async loadFullDeletes(box) {
      let r;
      for (const x of Array.from(box.children)) if (x.tagName !== "SUMMARY") x.remove();
      try { r = await this.ctx.api("full-deletes"); } catch (e) { box.append(h("p", { class: "tt-bad" }, e.message)); return; }
      if (!r.backups.length) { box.append(h("p", { class: "gw-dim" }, "Nothing has been deleted completely.")); return; }
      for (const b of r.backups) {
        if (b.kind === "character-full-delete") {       // NODELETE: one character deleted permanently
          box.append(h("div", { class: "gw-ch-line" },
            h("span", null, "character ", h("b", null, b.character_name), " #" + b.character_id + " of " + b.username + " #" + b.account_id + " · " + when(b.created) + " · " + fmt(b.rows) + " rows"),
            b.restored ? h("span", { class: "gw-chip now", "data-help": "This character exists again (restored)." }, "restored")
              : h("button", { class: "gw-btnx small", type: "button", disabled: !r.writable || !b.account_exists || null,
                "data-help": b.account_exists ? "Put the character and every row back from this backup. It comes back deleted; then Restore or Swap in brings it into play." : "Its account is gone: restore the account first.",
                onclick: () => this.restoreCharFull(b, box) }, "Restore")));
          continue;
        }
        box.append(h("div", { class: "gw-ch-line" },
          h("span", null, h("b", null, b.username), " #" + b.account_id + " · " + (b.characters.map(c => c.name).join(", ") || "no characters") + " · " + when(b.created) + " · " + fmt(b.rows) + " rows"),
          b.restored ? h("span", { class: "gw-chip now", "data-help": "This account number exists again (restored)." }, "restored")
            : h("button", { class: "gw-btnx small", type: "button", disabled: !r.writable || null, "data-help": "Put the account, its characters and every row back from this backup, exactly as they were.", onclick: () => this.restoreFull(b, box) }, "Restore")));
      }
    },
    async restoreFull(b, box) {
      let chk;   // CHARNAMES: characters whose names active characters took since the delete get new names
      try { chk = await this.ctx.api("full-deletes/name-check?file=" + encodeURIComponent(b.file)); } catch (e) { await GW.writeError(e); return; }
      const body = { file: b.file };
      if ((chk.characters || []).length) {
        const n = await this.askNewNames(chk, "Account " + b.username + "'s " + (chk.characters.length === 1 ? "character" : "characters"));
        if (!n) return;
        body.names = n;
      } else if (!await GW.confirm({ title: "Restore " + b.username + "?", message: "Account " + b.username + " comes back with its characters (" + (b.characters.map(c => c.name).join(", ") || "none") + ") and all " + fmt(b.rows) + " rows, as they were when it was deleted. The old password works.", ok: "Restore" })) return;
      return this.restoreCall("full-deletes/restore", body, "Account " + b.username + "'s characters",
        r => { GW.status(r.note, "ok"); this.loadFullDeletes(box); this.afterAccount(r); });
    },
    async restoreCharFull(b, box) {
      if (!await GW.confirm({ title: "Restore " + b.character_name + "?", message: "Character " + b.character_name + " comes back into account " + b.username + " with all " + fmt(b.rows) + " rows, still deleted. Then use Restore or Swap in on the account to bring it into play.", ok: "Restore" })) return;
      return this.restoreCall("full-deletes/restore", { file: b.file }, b.character_name,
        r => { GW.status(r.note, "ok"); this.loadFullDeletes(box); this.afterAccount(r); });
    },
    daysAgo(n) { return n == null ? "" : n === 0 ? "today" : n === 1 ? "1 day ago" : n + " days ago"; },
    // NODELETE (the admin 26 Nov): delete ONE deleted character for good (plan first, typed name, backup, Restore later)
    async charFullDelete(a, c) {
      let P;
      GW.status("Checking everything that belongs to " + c.name + " ...");
      try { P = await this.ctx.api("lifecycle/" + c.id + "/full-delete-plan"); } catch (e) { await GW.writeError(e); return; }
      GW.status("");
      if (!P.can_delete) {
        await GW.confirm({ title: "Delete permanently", ok: "OK", cancel: false, el: h("div", { class: "gw-mod-character" }, h("p", { class: "tt-bad" }, "Character " + c.name + " cannot be deleted permanently:"),
          h("ul", null, P.blockers.map(b => h("li", null, b)))) });
        return;
      }
      const tbl = h("table", { class: "gw-ch-deltbl" }, h("tr", null, h("th", null, "Table"), h("th", null, "Rows"), h("th", null, "Why")),
        P.tables.map(t => h("tr", null, h("td", { "data-help": t.label || t.table }, t.table.replace(/^public\./, "")), h("td", null, fmt(t.rows)),
          h("td", null, { cascade: "belongs to the character", evidence: "kill / loot / claim record", "by number": "holds its number" }[t.why] || t.why))));
      const inp = h("input", { class: "gw-ch-input", "aria-label": "Type the character name", autocomplete: "off" });
      const ok = await GW.confirm({ title: "Delete " + c.name + " permanently?", danger: true, ok: "Delete permanently",
        el: h("div", { class: "gw-mod-character" },
          h("p", null, "Removed now: deleted character " + c.name + " (Lv " + (P.character.level || c.level) + " " + (P.character.class || c.class || "") + ", deleted " + this.daysAgo(P.character.deleted_days) + ") of account " + a.username + ", with " + fmt(P.total_rows) + " rows in " + P.tables.length + " tables (items, pets, skills, quests ...)."),
          (P.set_null || []).length ? h("p", null, "Kept with the link to " + c.name + " cleared (as the database does): " + P.set_null.map(x => x.table.replace(/^public\./, "") + " " + fmt(x.rows) + " row" + (x.rows === 1 ? "" : "s")).join(", ") + ". Restore puts the links back.") : null,
          h("p", null, "Not removed: account " + a.username + " and its other characters" + (a.characters.filter(o => o.id !== c.id).length ? " (" + a.characters.filter(o => o.id !== c.id).map(o => o.name).join(", ") + ")" : "") + "."),
          h("p", null, "A backup of every row is written first; Restore (Deleted completely, in the account list) puts it back."),
          h("details", null, h("summary", null, "What is removed"), tbl),
          h("p", null, "Type ", h("b", null, c.name), " to confirm:"), inp) });
      if (!ok) return;
      try {
        const r = await this.ctx.api("lifecycle/" + c.id + "/full-delete", { confirm: inp.value });
        this.done(r);
        GW.alert(r.note, "Character deleted permanently");
        this.afterAccount(r);
        if (this.fullBox && this.fullBox.open) this.loadFullDeletes(this.fullBox);
      } catch (e) { await GW.writeError(e); }
    },
    // SOFTDEL-NAMES (the admin 25 Nov, eo8): a soft delete frees the characters' names; a name an active character took
    // meanwhile gets a new one here (same prompt as the other restores; rename and restore are one change)
    async restoreAccount(a) {
      let chk;
      try { chk = await this.ctx.api("account/" + a.id + "/restore/name-check"); } catch (e) { await GW.writeError(e); return; }
      const body = { names: {} };
      if ((chk.characters || []).length) {
        const n = await this.askNewNames(chk, "Account " + a.username + "'s " + (chk.characters.length === 1 ? "character" : "characters"));
        if (!n) return;
        body.names = n;
      } else if (!await GW.confirm({ title: "Restore " + a.username + "?", message: "The account can log in again with its old password and characters.", ok: "Restore" })) return;
      return this.restoreCall("account/" + a.id + "/restore", body, "Account " + a.username + "'s characters",
        r => { if (r.note) GW.status(r.note, "ok"); this.afterAccount(r); });
    },
    async loadHolds(box) {
      let r;
      for (const x of Array.from(box.children)) if (x.tagName !== "SUMMARY") x.remove();
      try { r = await this.ctx.api("holds"); } catch (e) { box.append(h("p", { class: "tt-bad" }, e.message)); return; }
      if (!r.ready) { box.append(h("p", { class: "gw-dim" }, r.note)); return; }
      const name = h("input", { class: "gw-ch-input", maxlength: 16, "aria-label": "Name to reserve", placeholder: "name to reserve" });
      box.append(h("table", { class: "gw-ch-deltbl" }, h("tr", null, h("th", null, "Name"), h("th", null, "Why"), h("th", null, "Since"), h("th", null, "")),
        r.holds.map(x => h("tr", null, h("td", null, x.username), h("td", { "data-help": x.note || "" }, x.reason + (x.account_id ? " (#" + x.account_id + (x.account_exists ? "" : ", gone") + ")" : "")),
          h("td", null, when(x.held_at)), h("td", null, h("button", { class: "gw-btnx small", type: "button", disabled: !this.d.writable || null, "data-help": "Let this name be registered again.",
            onclick: async () => { try { const w = await this.ctx.api("holds/release", { username: x.username }); this.done(w); this.loadHolds(box); } catch (e) { await GW.writeError(e); } } }, "Release"))))),
        r.holds.length ? null : h("p", { class: "gw-dim" }, "No names are held."),
        h("div", { class: "gw-ch-line" }, name, h("button", { class: "gw-btnx small", type: "button", disabled: !this.d.writable || null,
          onclick: async () => { try { const w = await this.ctx.api("holds/reserve", { username: name.value.trim() }); this.done(w); this.loadHolds(box); } catch (e) { await GW.writeError(e); } } }, "Reserve")));
    },
    newAccount() {
      const user = h("input", { class: "gw-ch-input", type: "text", maxlength: 16, autocomplete: "off", spellcheck: "false", "aria-label": "User name", id: "gw-ch-user" });
      const pw = this.pwBox("gw-ch-pw1"), pw2 = this.pwBox("gw-ch-pw2");
      const email = h("input", { class: "gw-ch-input", type: "email", maxlength: 255, "aria-label": "E-mail (optional)" });
      const tier = h("select", { class: "gw-ch-input", "aria-label": "Donator tier" }, Object.entries((this.acct && this.acct.tiers) || this.d.tiers).map(([k, v]) => h("option", { value: k }, k + " - " + v)));
      const err = h("div", { class: "tt-bad", role: "alert" });
      const go = h("button", { class: "gw-btnx", type: "button" }, "Create account");
      const m = GW.modal(h("div", { class: "gw-mod-character gw-ch-new" },
        h("div", { class: "gw-ch-fgrid" },
          h("label", { "data-field": "accounts.username", for: "gw-ch-user" }, "User name"), user,
          h("label", { "data-field": "accounts.password" }, "Password"), pw.el,
          h("label", null, "Password again"), pw2.el,
          h("label", { "data-field": "accounts.email" }, "E-mail"), email,
          h("label", { "data-field": "accounts.donator_tier" }, "Donator tier"), tier),
        h("p", { class: "gw-dim" }, "User name: " + (this.userRule || "4-16 lower-case letters a-z and digits 0-9") + ". Password: 4-32 characters. The account works at once: log in with it in the game client and create a character as usual."),
        err, h("div", { class: "gw-confirm-buttons" }, go)), { title: "New account", wide: true });
      setTimeout(() => user.focus(), 0);
      user.addEventListener("input", () => { if (/[A-Z]/.test(user.value)) err.textContent = "Use lower-case letters: the game client cannot log in with capitals."; else err.textContent = ""; });
      go.addEventListener("click", async () => {
        err.textContent = "";
        if (!/^[a-z0-9]{4,16}$/.test(user.value)) { err.textContent = "The user name must be 4-16 lower-case letters a-z or digits 0-9."; return; }
        if (pw.input.value.length < 4) { err.textContent = "The password must be at least 4 characters."; return; }
        if (pw.input.value !== pw2.input.value) { err.textContent = "The two passwords are not the same."; return; }
        go.disabled = true; go.textContent = "Creating ...";
        try {
          const r = await this.ctx.api("account/create", { username: user.value, password: pw.input.value, email: email.value, donator_tier: Number(tier.value) });
          m.close();
          this.done(r, "account " + user.value + " created");
          await this.loadAccounts("");
          if (r.account) this.showAccount(r.account.id);
          GW.alert("Account " + user.value + " is ready.\n\n" + (r.note || ""), "Account created");
        } catch (e) { err.textContent = e.message; go.disabled = false; go.textContent = "Create account"; }
      });
    },
  });
})();
