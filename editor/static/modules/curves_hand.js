/* static/modules/curves_hand.js - the monster panel of Monster stats & curve (MONSTERS-SPEC section 6, step E3): click a dot or a
   table row to see where each of the monster's values comes from, give it a hand edit (wins over the curve and survives
   it), reset it to the curve, or copy the values of a monster on the compared map. Backend: modules/curves.py hand_load /
   hand_save -> modules/_hand_edits.py (marked gm_monster_spawn_edits rows). Used by static/modules/curves.js. */
(function () {
  "use strict";
  const GW = window.GW, h = GW.h;
  const ROWS = [["hp", "HP", "hp"], ["physical_attack", "Phys. attack", "attack"], ["magic_attack", "Magic attack", "attack"],
    ["physical_defense", "Phys. defence", "defence"], ["magic_defense", "Magic defence", "defence"], ["hit", "Hit", "ratings"],
    ["dodge", "Dodge", "ratings"], ["critical", "Crit", "ratings"], ["critical_resistance", "Crit resistance", "ratings"]];

  /* o: { ctx, map, D (the loaded map), dot, refD (compared map or null), curvePct(stat, dot) -> percent, after(dot) -> values
          with the curve on screen, onSaved() } -> element */
  GW.curvesHand = function (o) {
    const d = o.dot, el = h("section", { class: "gw-cv-hand", "aria-label": "Selected monster" });
    const same = o.D.dots.filter(x => x.template === d.template && !x.pet);
    const everyObj = [...new Set(same.flatMap(x => x.objects || []))];
    let scope = o.scope || "these", info = null, inputs = {}, busy = false, typed = null, msg = "", note = "", copyIdx = null, list = [], seq = 0;
    const MAX = 2147483647;
    const objects = () => scope === "these" ? d.objects : everyObj;
    let after = o.after(d);
    const cells = {};     // per value: the "Comes from" and "With the curve on screen" cells, redrawn when the curve changes

    function source(key, stat) {
      const f = d.fixed && d.fixed[key];
      if (f) return h("span", { class: "gw-chip" + (f.kind === "hand" ? " hand" : ""), "data-help": f.text }, GW.cvOwnerWord(f));
      if (key === "hp" && d.gm_spawn) {      // its base HP is set on GM monsters; the map's HP curve still scales it (MonsterCurves.SpawnHealth)
        const p = o.curvePct(stat, d);
        return h("span", { class: "gw-chip", "data-help": "This monster was added on GM monsters: its base HP is set there, and the curve scales it like any other." }, "GM monsters" + (p !== 100 ? " × curve " + Math.round(p * 10) / 10 + "%" : ""));
      }
      if (key === "physical_attack" && d.suggested && !d.passive && !f) return h("span", { class: "gw-chip", "data-help": "Raised for Lv30-109 normal monsters by the Server rates switch \"Suggested: low-level physical normals hurt\"; the curve does not change it." }, "suggested attack");
      if ((key === "physical_attack" || key === "magic_attack") && d.passive) return h("span", { class: "gw-chip", "data-help": "Passive monsters always hit for 1." }, "passive");
      const p = o.curvePct(stat, d);
      return p !== 100 ? h("span", { class: "gw-chip" }, "curve " + Math.round(p * 10) / 10 + "%") : h("span", { class: "gw-dim" }, "level formula");
    }
    async function load() {
      info = null; draw();
      const mine = ++seq;
      const say = (t, cls) => { const r = el.querySelector(".gw-cv-reading"); if (!info && r) { r.textContent = t; if (cls) r.className = cls + " gw-cv-reading"; } };
      const busyDb = setTimeout(() => say("Still reading: the database is busy…"), 3000);
      const slow = setTimeout(() => say("Still waiting for the database. It fills in by itself when the answer comes; or close the monster and try again later.", "warn"), 15000);
      let got;
      try { got = await o.ctx.api("hand_load", { map: o.map.map_id, objects: objects() }); }
      catch (e) { got = { error: String(e.message || e) }; }
      clearTimeout(slow); clearTimeout(busyDb);
      if (mine !== seq) return;      // a newer request (scope changed) owns the panel
      info = got;
      draw();
    }
    function values() {
      const v = {};
      for (const [k] of ROWS) { const x = inputs[k] && inputs[k].value.replace(/[ ,]/g, "").trim(); v[k] = x === "" || x === undefined ? null : Number(x); }
      return v;
    }
    async function save(reset) {
      if (busy) return;
      const v = values();
      typed = Object.fromEntries(Object.entries(inputs).map(([k, i]) => [k, i.value]));
      const say = t => { msg = t; draw(); };
      if (!reset && Object.values(v).every(x => x === null)) return say("Type at least one value, or use Reset to curve.");
      const bad = Object.entries(v).find(([k, x]) => x !== null && (!Number.isInteger(x) || x < (k === "hp" ? 1 : 0) || x > MAX));
      if (bad) return say((ROWS.find(r => r[0] === bad[0]) || [0, bad[0]])[1] + ": a whole number from " + (bad[0] === "hp" ? 1 : 0) + " to 2,147,483,647.");
      msg = ""; note = "";
      const replaced = scope === "every" ? info.hand.length : 0;
      const handHp = info.hand.some(r => r.maximum_health !== null && r.maximum_health !== undefined);
      const n = objects().length, what = n === 1 ? "this monster" : "these " + n + " monsters";
      const list = ROWS.filter(([k]) => v[k] !== null).map(([k, label]) => label + " " + GW.fmt(v[k])).join(", ");
      const ok = await GW.confirm({ title: reset ? "Reset to the curve?" : "Save a hand edit?", ok: reset ? "Reset" : "Save",
        message: reset ? "The hand edit of " + (info.hand.length < n ? info.hand.length + " of " + what : what) + " (" + d.name + ") is removed, so they follow the curve again." :
          d.name + ", " + what + (scope === "every" ? " (all its levels get the same numbers)" : "") + ": " + list + ". Values left empty keep any hand value already there, or follow the curve if there is none. A hand edit keeps these numbers whatever the curve does." +
          (replaced ? " " + replaced + " of them already have a hand edit: the values you typed replace theirs, the others stay." : "") +
          (v.hp !== null ? " HP applies after a server restart; the rest within seconds." : " It applies within seconds.") });
      if (!ok) return;
      busy = true; draw();
      try {
        const r = await o.ctx.api("hand_save", reset ? { map: o.map.map_id, objects: objects(), reset: true, version: info.version } :
          { map: o.map.map_id, objects: objects(), values: v, version: info.version });
        const hpNote = reset ? "" : v.hp !== null ? " HP changes after the next server restart; the rest is live now." : " Live now.";
        GW.writeDone(Object.assign({}, r, { applies_text: null, change: r.change && Object.assign({}, r.change, { applies_text: null }) }),
          (reset ? "Reset to the curve: " : "Hand edit saved: ") + d.name + "." + (reset ? (handHp ? " HP goes back after the next server restart; the rest is live now." : " Live now.") : hpNote));
        busy = false; typed = null; o.onSaved(scope);
      } catch (e) { busy = false; draw(); if (await GW.writeError(e) === "conflict") load(); }
    }
    function copyFrom(rd, scaleIt) {
      const fm = GW.combat && GW.combat.monsterFormula, rank = x => [x.rank === "elite", x.rank === "boss"];
      const k = (key) => {
        if (!scaleIt || key === "hp" || !fm) return 1;
        const a = fm(d.level, ...rank(d))[key], b = fm(rd.level, ...rank(rd))[key];
        return a && b ? a / b : 1;
      };
      for (const [key] of ROWS) {
        if (!inputs[key] || inputs[key].disabled || rd.now[key] === undefined) continue;
        if (key === "hp" && scaleIt) { inputs[key].value = ""; continue; }      // HP has no level formula to scale by: left to the curve
        inputs[key].value = String(Math.max(key === "hp" ? 1 : 0, Math.round(rd.now[key] * k(key))));
      }
      const kinds = ["physical_attack", "magic_attack"].map(c => rd.fixed && rd.fixed[c] && rd.fixed[c].kind);
      const atkOpen = ["physical_attack", "magic_attack"].some(c => inputs[c] && !inputs[c].disabled);
      const raised = !atkOpen ? null : kinds.includes("step") ? "a November attack raise" : kinds.includes("suggested") ? "the suggested low-level attack" : null;
      copyIdx = list.indexOf(rd);
      note = "Copied " + rd.name + " Lv" + rd.level + " from " + o.refD.name + (scaleIt ? ", scaled to Lv" + d.level + " (HP not copied: it has no level formula)" : "") + ". Not saved yet." + (atkOpen ? "" : " Attack not copied (locked here).") +
        (raised ? " Its attack includes " + raised + ": saved as a hand edit, the Server rates switch no longer changes it." : "");
      typed = Object.fromEntries(Object.entries(inputs).map(([k, i]) => [k, i.value])); draw();
    }
    function draw() {
      const n = objects().length;
      GW.clear(el).append(h("div", { class: "gw-cv-bar" }, h("h4", null, d.name + " · Lv" + d.level + " · " + d.rank),
        h("span", { class: "gw-dim" }, d.count + " on this map at this level" + (same.length > 1 ? ", " + everyObj.length + " at all levels" : "")),
        h("button", { type: "button", class: "gw-btnx small", onclick: () => o.onClose() }, "Close")));
      if (same.length > 1) el.append(h("div", { class: "gw-cv-bar" }, h("span", { class: "gw-dim" }, "Change:"),
        ...[["these", "the " + d.count + " at Lv" + d.level], ["every", "every " + d.name + " of this kind (" + everyObj.length + ", Lv" + (() => { const l = same.map(x => x.level); const lo = Math.min(...l), hi = Math.max(...l); return lo === hi ? lo : lo + "-" + hi; })() + ")"]].map(([k, t]) =>
          h("label", null, h("input", { type: "radio", name: "gw-hand-scope", checked: scope === k || null, onchange: () => { scope = k; load(); } }), " " + t))));
      if (!info) { el.append(h("p", { class: "gw-dim gw-cv-reading" }, "Reading…")); return; }
      if (info.error) { el.append(h("p", { class: "tt-bad" }, info.error)); return; }
      const handNow = info.hand.length, keep = {};
      for (const r of info.hand) for (const [k] of ROWS) { const col = k === "hp" ? "maximum_health" : k; if (r[col] !== null && r[col] !== undefined) keep[k] = r[col]; }
      inputs = {};
      el.append(h("table", { class: "gw-w-table gw-cv-handt" },
        h("tr", null, ["Value", "Today", "Comes from", "With the curve on screen", "Hand edit (empty = keep)"].map(x => h("th", null, x))),
        ROWS.filter(([k]) => d.now[k] !== undefined).map(([k, label, stat]) => {
          const locked = !!info.blocked || ((info.attack_locked || d.passive) && (k === "physical_attack" || k === "magic_attack")) || (k === "hp" && !!info.hp_locked);
          const inp = inputs[k] = h("input", { type: "text", inputmode: "numeric", class: "gw-cv-hin", "aria-label": label + " hand edit", disabled: locked || busy || null,
            value: typed && typed[k] !== undefined ? typed[k] : keep[k] !== undefined && scope === "these" ? String(keep[k]) : "", placeholder: locked ? "locked" : GW.fmt(after[k]),
            title: locked ? "Locked: see the note below the table" : null });
          if (locked) inp.classList.add("locked");
          cells[k] = { src: h("td", null, source(k, stat)), after: h("td", { class: "num" }, GW.fmt(after[k])), inp, locked, stat };
          return h("tr", null, h("td", null, label), h("td", { class: "num" }, GW.fmt(d.now[k])), cells[k].src, cells[k].after, h("td", null, inp));
        })));
      if (msg) el.append(h("p", { class: "warn" }, msg));
      if (note) el.append(h("p", { class: "ok" }, note));
      if (info.blocked) el.append(h("p", { class: "warn" }, "Cannot hand-edit: " + info.blocked + "."));
      else {
        if (info.attack_locked) el.append(h("p", { class: "gw-dim" }, "Attack: " + info.attack_locked + "."));
        if (info.hp_locked) el.append(h("p", { class: "gw-dim" }, "HP: " + (n === 1 ? "this monster was added on GM monsters, so its base HP is set there" : "these monsters were added on GM monsters, so their base HP is set there") + " (the curve on screen still scales it). Change it on GM monsters, not here."));
      }
      const acts = [];
      if (!info.blocked) acts.push(h("button", { type: "button", class: "gw-btnx", disabled: busy || null, onclick: () => save(false) }, busy ? "Saving…" : "Save hand edit"));
      if (handNow) acts.push(h("button", { type: "button", class: "gw-btnx", disabled: busy || null, onclick: () => save(true),
        "data-help": "Removes the hand edit so " + (handNow === 1 ? "this monster follows" : "these monsters follow") + " the curve again." }, "Reset to curve"),
        h("span", { class: "gw-dim" }, handNow === n ? "Has a hand edit." : handNow + " of " + n + " have a hand edit."));
      if (o.refD && !info.blocked) {
        list = o.refD.dots.filter(x => !x.pet && x.now.physical_attack !== undefined);
        const pick = h("select", { "aria-label": "Monster to copy from" }, list.map((x, i) => h("option", { value: i }, x.name + " Lv" + x.level + " (" + x.rank + ")")));
        const score = x => (x.template === d.template ? 0 : x.name === d.name ? 1000 : x.rank === d.rank ? 100000 : 10000000) + Math.abs(x.level - d.level);
        if (list.length) pick.value = String(copyIdx !== null && copyIdx >= 0 ? copyIdx : list.reduce((b, x, i) => score(x) < score(list[b]) ? i : b, 0));
        const scaleBox = h("input", { type: "checkbox", "aria-label": "Scale attack, defence and ratings to this level" });
        if (list.length) acts.push(h("span", { class: "gw-cv-copy" }, "Copy from " + o.refD.name + ": ", pick, " ", h("label", null, scaleBox, " scale to Lv" + d.level), " ",
          h("button", { type: "button", class: "gw-btnx small", onclick: () => copyFrom(list[Number(pick.value)], scaleBox.checked) }, "Copy")));
      }
      const others = new Set(o.D.dots.filter(x => x.name === d.name && x.template !== d.template && !x.pet).map(x => x.template)).size;
      if (others && scope === "every") el.append(h("p", { class: "gw-dim" }, others + (others === 1 ? " other kind" : " other kinds") + " of " + d.name + " on this map " + (others === 1 ? "is" : "are") + " not included (they are separate monsters in the game files)."));
      if (handNow && keep.hp !== undefined) el.append(h("p", { class: "gw-dim" }, "HP: the table shows the saved hand edit; monsters in the game get it after the next server restart (a curve's HP, by contrast, applies as each monster respawns)."));
      el.append(h("div", { class: "gw-cv-bar" }, ...acts),
        h("p", { class: "gw-dim" }, "A hand edit sets fixed numbers for these monsters: the curve no longer changes them, now or later. Reset to curve removes it. " +
          "Attack, defence and ratings apply within seconds; HP after a server restart."));
    }
    el.reload = load;
    el.refresh = () => {
      after = o.after(d);
      for (const k in cells) {
        const c = cells[k]; GW.clear(c.src).append(source(k, c.stat)); c.after.textContent = GW.fmt(after[k]);
        if (!c.locked) c.inp.placeholder = GW.fmt(after[k]);
      }
    };
    load();
    return el;
  };
})();

/* E4: hand edits on Atlantis, Wonderland and Medusa - a percent per monster (HP and attack; Medusa: attack only), applied
   after the map's curve, so the party scaling stays. Backend: curves.py hand_load / hand_save -> modules/_template_percent.py. */
(function () {
  "use strict";
  const GW = window.GW, h = GW.h;
  GW.curvesHandPercent = function (o) {
    const d = o.dot, el = h("section", { class: "gw-cv-hand", "aria-label": "Selected monster" });
    const where = o.D.kind === "atlantis" ? "Atlantis" : o.D.kind === "wonderland" ? "Wonderland" : "Medusa Island";
    // the percent is per monster (template) on the whole map: say every stage / island / difficulty it changes (review E4 r1)
    const sameT = o.D.dots.filter(x => x.template === d.template);
    const nums = k => [...new Set(sameT.map(x => x[k]).filter(x => x != null))].sort((a, b) => a - b);
    const listNums = a => a.length === 1 ? String(a[0]) : a.slice(0, -1).join(", ") + " and " + a[a.length - 1];
    const reach = o.D.kind === "atlantis" ? (nums("stage").length > 1 ? "stages " : "stage ") + listNums(nums("stage")) :
      o.D.kind === "wonderland" ? (nums("island").length > 1 ? "islands " : "island ") + listNums(nums("island")) :
      o.map.difficulties && o.map.difficulties.length > 1 ? "both " + o.map.difficulties.map(x => x.name).join(" and ") : "";
    const keeps = o.D.kind === "atlantis" ? "It still scales with the party." : o.D.kind === "wonderland" ? "The island's own settings still apply." : "The difficulty's own settings still apply.";
    let info = null, busy = false, msg = "", typed = null;
    const box = {};
    async function load() {
      info = null; draw();
      const say = (t, cls) => { const r = el.querySelector(".gw-cv-reading"); if (!info && r) { r.textContent = t; if (cls) r.className = cls + " gw-cv-reading"; } };
      const t1 = setTimeout(() => say("Still reading: the database is busy…"), 3000);
      const t2 = setTimeout(() => say("Still waiting for the database. It fills in by itself when the answer comes; or close the monster and try again later.", "warn"), 15000);
      try { info = await o.ctx.api("hand_load", { map: o.map.map_id, template: d.template }); } catch (e) { info = { error: String(e.message || e) }; }
      clearTimeout(t1); clearTimeout(t2);
      draw();
    }
    const read = k => { const t = box[k] && box[k].value.replace(/[ %]/g, "").trim(); return t === "" || t === undefined ? null : Number(t); };
    async function save(reset) {
      if (busy) return;
      const v = { hp: o.D.kind === "medusa" ? null : read("hp"), attack: read("attack") };
      typed = Object.fromEntries(Object.entries(box).map(([k, i]) => [k, i.value]));     // a refused value stays in its box
      if (!reset) {
        if (v.hp === null && v.attack === null) { msg = "Give HP or attack a percent, or use Reset to curve."; return draw(); }
        const bad = Object.entries(v).find(([, x]) => x !== null && (isNaN(x) || x < 10 || x > 500));
        if (bad) { msg = (bad[0] === "hp" ? "HP" : "Attack") + ": a percent from 10 to 500."; return draw(); }
      }
      msg = "";
      const list = Object.entries(v).filter(([, x]) => x !== null).map(([k, x]) => (k === "hp" ? "HP " : "attack ") + x + "%").join(", ");
      const ok = await GW.confirm({ title: reset ? "Reset to the curve?" : "Save a hand edit?", ok: reset ? "Reset" : "Save",
        message: reset ? d.name + " on " + where + (reach ? " (" + reach + ")" : "") + " follows the curve again." + (info.percent.hp != null ? " HP from the next run; attack within seconds." : "") :
          d.name + " on " + where + (reach ? ", " + reach : "") + ": " + list + " of what the curve gives it (100% = no change). " + keeps +
          (v.hp !== null ? " HP applies to runs that start afterwards; attack within seconds." : " Attack applies within seconds, also in runs already going.") });
      if (!ok) return;
      busy = true; draw();
      try {
        const r = await o.ctx.api("hand_save", Object.assign({ map: o.map.map_id, template: d.template, name: d.name, version: info.version },
          reset ? { reset: true } : { values: v }));
        const when = reset ? (info.percent.hp != null ? " HP goes back from the next run; attack is live now." : " Live now.") :
          v.hp !== null ? " HP from the next run" + (v.attack !== null ? "; attack is live now." : ".") : " Attack is live now.";
        GW.writeDone(Object.assign({}, r, { applies_text: null, change: r.change && Object.assign({}, r.change, { applies_text: null }) }),
          (reset ? "Reset to the curve: " : "Hand edit saved: ") + d.name + (reach ? " (" + reach + ")" : "") + "." + when);
        busy = false; typed = null; o.onSaved();
      } catch (e) { busy = false; draw(); if (await GW.writeError(e) === "conflict") load(); }
    }
    function field(k, label) {
      const cur = info.percent[k];
      box[k] = h("input", { type: "text", inputmode: "decimal", class: "gw-cv-hin", "aria-label": label + " percent", disabled: busy || null,
        value: typed && typed[k] !== undefined ? typed[k] : cur === null || cur === undefined ? "" : String(cur), placeholder: "100" });
      return h("tr", null, h("td", null, label), h("td", { class: "num" }, k === "hp" ? GW.fmt(d.now.hp) : (Math.round(d.now.damage_pct * 10) / 10) + "% damage"),
        h("td", null, box[k], " %"));
    }
    function draw() {
      GW.clear(el).append(h("div", { class: "gw-cv-bar" }, h("h4", null, d.name + " · " + where + (reach ? " · " + reach : "")),
        h("button", { type: "button", class: "gw-btnx small", onclick: () => o.onClose() }, "Close")));
      if (!info) { el.append(h("p", { class: "gw-dim gw-cv-reading" }, "Reading…")); return; }
      if (info.error) { el.append(h("p", { class: "tt-bad" }, info.error)); return; }
      if (!info.available) { el.append(h("p", { class: "warn" }, "This game server is too old for hand edits on " + where + " (it needs the update with per-monster percents).")); return; }
      el.append(h("p", { class: "gw-dim" }, "On " + where + " a hand edit is a percent of what the curve gives this monster (100 = no change). " + keeps + " " +
        "It changes " + d.name + (reach ? " on " + reach : "") + " (one setting per monster on this map). Empty = follow the curve." + (o.D.kind === "medusa" ? " HP on Medusa Island is set on Monsters > Medusa Island, so only attack here." : "")),
        h("table", { class: "gw-w-table gw-cv-handt" }, h("tr", null, ["Value", "With the hand edit", "Hand edit"].map(x => h("th", null, x))),
          o.D.kind === "medusa" ? null : field("hp", "HP"), field("attack", "Attack (damage of every hit)")));
      if (o.D.kind !== "medusa" && info.percent.hp != null) el.append(h("p", { class: "gw-dim" }, "HP: the number for runs that start from now on; runs already going keep the HP they started with."));
      if (msg) el.append(h("p", { class: "warn" }, msg));
      const has = info.percent.hp != null || info.percent.attack != null;
      el.append(h("div", { class: "gw-cv-bar" }, h("button", { type: "button", class: "gw-btnx", disabled: busy || null, onclick: () => save(false) }, busy ? "Saving…" : "Save hand edit"),
        has ? h("button", { type: "button", class: "gw-btnx", disabled: busy || null, onclick: () => save(true) }, "Reset to curve") : null,
        has ? h("span", { class: "gw-dim" }, "Has a hand edit.") : null));
    }
    load();
    return el;
  };
})();
