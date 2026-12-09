/* static/modules/maxer.js - bring one offline character to the top in one change with one Undo. Backend: modules/maxer.py.
   W23: the main-quest finisher also pays every finished quest's rewards (preview first), and the result is checked with
   the Natural check and Item legality rules before Apply is offered.
   25 Nov (the admin): "one-click max this character" lives here. A checklist of everything that is maxed (each line can be
   ticked off), a preview under each line, and the editor's "When to save" choice (apply now, or keep it back). */
(function () {
  "use strict";
  const GW = window.GW, h = GW.h;
  const n = v => Number(v || 0).toLocaleString("en-AU");
  // 8 Dec (request E): the talent level gate (skills.talent_required_level; rank 60 needs Lv140, 100 needs Lv160). The
  // server cuts the rank too (maxer.build_plan); here the rank box simply cannot go past what the level allows.
  function talentAllowed(level) {
    const scale = (v, a, b, c, d) => v <= a ? c : v >= b ? d : c + Math.floor((v - a) * (d - c) / (b - a));
    const need = r => { const k = r + 1; return k <= 40 ? scale(k, 1, 40, 1, 120) : k <= 60 ? 120 + (k - 40) : scale(k, 61, 100, 141, 160); };
    let r = 0; while (r < 100 && need(r) <= level) r++;
    return r;
  }

  function rewardsView(r) {
    if (!r) return null;
    const rows = [];
    const money = [];
    if (r.exp) money.push(n(r.exp) + " EXP" + (r.exp_paid < r.exp ? " (" + n(r.exp_paid) + " kept)" : ""));
    if (r.tp) money.push(n(r.tp) + " Talent EXP = " + n(r.tp_points) + " talent points");
    if (r.silver) money.push(n(r.silver) + " Silver");
    if (r.gold) money.push(n(r.gold) + " Gold");
    rows.push(h("li", null, "From " + r.quests + " quest hand-ins: " + (money.length ? money.join(", ") : "no EXP, Talent or money")));
    const list = (label, xs) => xs && xs.length ? h("li", null, label + ": " + xs.map(x => x.name + " x" + x.qty + " (quest " + x.quest + ")").join(", ")) : null;
    rows.push(list("Into the bag", r.bag));
    rows.push(list("To the Prize Chest (bag full)", r.chest));
    if (r.titles && r.titles.length) rows.push(h("li", null, "Quest titles: " + r.titles.map(t => t.name + " (quest " + t.quest + ")").join(", ")));
    if (r.skipped && r.skipped.length) rows.push(h("li", { class: "gw-dim" }, "Not given (the game pays one item per quest, this class's own): " +
      r.skipped.map(x => x.name + " (quest " + x.quest + ")").join(", ")));
    (r.notes || []).forEach(t => rows.push(h("li", { class: "gw-dim" }, t)));
    return h("div", { class: "gw-max-rewards" }, h("h4", null, "Quest rewards"), h("ul", null, rows.filter(Boolean)));
  }

  // The checklist, in the order the maxer works. key = the option it ticks (null = information only); sec = the
  // preview section its lines come from.
  const LINES = [
    { sec: "level", num: "level", max: 200, label: "Level", help: "The level to reach (it never goes down). Untick all sets it to the current level. Quest EXP above it is not kept." },
    { sec: "fit", sel: "gear_mode", label: "Worn gear that needs a higher level", help: "What happens to worn armour and weapons that need a higher level than the one chosen above. Best gear that fits (the default): they go to the bag as they are and the worn-gear line fills the slots with the class's best gear for the level. Raise the level: the level goes up to the highest requirement of the worn set (at most 200). Leave that gear as it is, apply the rest: those pieces are not touched and everything else is applied.",
      choices: [["fit", "Best gear that fits the level"], ["raise", "Raise the level to fit the worn gear"], ["skip", "Leave that gear as it is, apply the rest"]] },
    { sec: "skills", key: "skills", label: "Skills to their top rank", help: "Every skill family the class may learn at that level, at its top rank." },
    { sec: "talents", num: "talent_rank", max: 100, label: "Talent rank (0 = leave as is)", help: "The class's own talents to this rank. The level decides the most: rank 40 needs level 120, rank 60 level 140, rank 100 level 160." },
    { sec: "zodiac", key: "zodiac", label: "Zodiac level and energy", help: "Top zodiac level with full energy (grids stay a player choice)." },
    { sec: "swap", key: "swap", needs: "preset", label: "Swap worn gear below the level", help: "Worn pieces below the class's best item for the level go to the bag (nothing is deleted), so the next line fills those slots too. Works with the next line only." },
    { sec: "preset", key: "preset", label: "Worn gear: fill empty slots, class stats, stones", help: "Worn gear presets (standard): each empty slot gets the class's best item for the level; every piece gets four class-suited stats (magic for Priest and Mage, physical for Warrior and Champion), holy stones and suit." },
    { sec: "gear", key: "gear", label: "Worn gear quality and grade to the top", help: "Each piece to what it forges to, within this server's limits. Holy stones only go on level 100+ gear, as in the game." },
    { sec: "mount", key: "mount", label: "Mount and mount gear", help: "Mount gear adder: mount and five pieces at the level rounded down to 10 (40-120), best stats for the class." },
    { sec: "pets", key: "pets", label: "Pets to the top level", help: "Every owned pet to the server's top pet level, with satiety and amity full. No pet is made; merges and rebirths stay with the player." },
    { sec: "capacity", key: "capacity", label: "Pet shed", help: "The pet shed to 8 places." },
    { sec: "warehouse", key: "warehouse", label: "Warehouse keys for every box", help: "The Storage Box Keys that open every box; the player opens them at the Warehouse Manager (the game allows no other way)." },
    { sec: "bags", key: "bags", label: "Open all bag pages", help: "Opens all 4 bag pages (96 cells) first, so the lines below can place items into them (new characters start with 1 page; in game each Parcel Stone opens one). Untick it to leave the pages as they are: items then go only into the open cells, the rest to the Prize Chest." },
    { sec: "quests", key: "quests", label: "Main quests up to the level", help: "The camp's main quests are marked done." },
    { sec: "rewards", key: "rewards", needs: "quests", label: "Pay the quests' rewards", help: "What each hand-in pays: items to the bag, the rest to the Prize Chest. Stacks never pass 99." }
  ];

  GW.module("maxer", {
    rewardsView, LINES, talentAllowed,
    async mount(el, ctx) {
      const cid = ctx.cid;
      const o = { level: 200, skills: true, talent_rank: 60, zodiac: true, gear: true, capacity: true, quests: true, rewards: true,
        preset: true, swap: true, mount: true, pets: true, warehouse: true, bags: true, gear_mode: "fit" };
      let last = null, seq = 0, gone = false;
      const list = h("div", { class: "gw-max-list", role: "list" }), out = h("div"), status = h("p", { class: "gw-dim", role: "status" });
      const active = L => (L.num || L.sel ? true : L.key ? !!o[L.key] : true) && (!L.needs || !!o[L.needs]);
      const control = L => {
        if (L.sel) return h("select", { "aria-label": L.label, "data-field": "maxer." + L.sel, onchange: e => { o[L.sel] = e.target.value; show(); } },
          L.choices.map(([v, t]) => h("option", { value: v, selected: o[L.sel] === v ? true : null }, t)));
        if (L.num) return h("input", { type: "number", value: o[L.num], min: L.num === "level" ? 1 : 0, max: L.num === "talent_rank" ? talentAllowed(o.level) : L.max, "aria-label": L.label,
          onchange: e => { o[L.num] = Number(e.target.value); if (o.talent_rank > talentAllowed(o.level)) o.talent_rank = talentAllowed(o.level); show(); } });
        if (L.key) return h("input", { type: "checkbox", checked: o[L.key], disabled: L.needs && !o[L.needs] ? true : null, "aria-label": L.label,
          onchange: e => { o[L.key] = e.target.checked; show(); } });
        return h("span", { class: "gw-max-info", "aria-hidden": "true" }, "i");
      };
      function drawList(p) {
        GW.clear(list).append(...LINES.map(L => {
          const on = active(L);
          const lines = p && p.sections ? (p.sections[L.sec] || []) : [];
          const notes = p && p.notes ? (p.notes[L.sec] || []) : [];
          const state = !p ? "" : !on ? (L.needs && !o[L.needs] && (L.key ? o[L.key] : true) ? "Off (needs the line it works with)" : "Off")
            : lines.length || notes.length ? "" : L.sel === "gear_mode" ? "All worn gear fits level " + (p.target_level || o.level) : L.num === "talent_rank" && !o.talent_rank ? "Left as is"
            : L.num === "level" && p && Number(o.level) <= Number(p.level) && Number(p.level) < 200 ? "Unchanged" : (L.key || L.num ? "Already at the top" : "");
          return h("div", { class: "gw-max-line" + (on ? "" : " off"), role: "listitem", "data-sec": L.sec },
            h("label", { class: "gw-max-opt", "data-help": L.help }, control(L), h("b", null, L.label)),
            h("div", { class: "gw-max-what" }, ...lines.map(t => h("div", null, t)), ...notes.map(t => h("div", { class: "gw-dim" }, t)),
              state ? h("div", { class: "gw-dim" }, state) : null));
        }));
      }
            // Untick all leaves the level where it is now and the talent rank at "leave as is"; Tick all goes back to the top
      const all = v => { for (const L of LINES) if (L.key) o[L.key] = v; o.talent_rank = v ? 60 : 0; o.level = v ? 200 : (last ? Number(last.level) : o.level); show(); };
      el.append(
        h("p", { class: "gw-dim" }, "Max this character in one change, with one Undo in History. Untick a line to leave it out. The preview shows what each line does; Apply asks for the character's name. The character must be logged out. Stacks never pass 99, stats follow the class, and the result must pass the Natural check and Item legality."),
        h("div", { class: "gw-max-opts" }, h("button", { class: "gw-btnx small", type: "button", onclick: () => all(true) }, "Tick all"),
          h("button", { class: "gw-btnx small", type: "button", onclick: () => all(false) }, "Untick all")),
        list, status, out);
      drawList(null);
      const off = GW.on ? GW.on("savemode", () => { if (!gone && last) render(last); }) : null;
      async function show() {
        const mine = ++seq;
        GW.clear(out); status.textContent = "Working out the preview…";
        let p;
        try { p = await ctx.api("preview/" + cid, { options: o }); }
        catch (e) { if (mine === seq && !gone) { status.textContent = ""; await GW.writeError(e); } return; }
        if (mine !== seq || gone) return;
        last = p; status.textContent = ""; render(p);
      }
      function render(p) {
        drawList(p);
        GW.clear(out);
        const typed = h("input", { type: "text", placeholder: "Type " + p.name + " to confirm", "aria-label": "Type the character's name to confirm" });
        const blocked = p.findings && p.findings.length;
        const later = GW.saveMode && GW.saveMode.when !== "now";
        out.append(h("h3", null, p.name + ", level " + p.level + " " + p["class"]),
          p.online ? h("p", { class: "tt-bad" }, p.name + " is online. Log the character out first" + (later ? " (a kept-back save is checked again when it is applied)." : ".")) : null,
          p.can_apply ? null : h("p", { class: "gw-dim" }, "Nothing to change."),
          rewardsView(p.rewards),
          p.warnings && p.warnings.length ? h("div", null, h("h4", null, "Notes"), h("ul", null, p.warnings.map(w => h("li", { class: "gw-dim" }, w)))) : null,
          blocked ? h("div", null, h("h4", { class: "tt-bad" }, "Would not pass the editor's checks, so Apply is off"),
            h("ul", null, p.findings.map(f => h("li", { class: "tt-bad" }, f.where + ": " + f.message)))) : null,
          p.can_apply && !blocked ? h("div", { class: "gw-max-opts" }, typed, h("button", { class: "gw-btnx", type: "button", onclick: async () => {
            try { GW.writeDone(await ctx.api("apply/" + cid, { options: o, confirm: typed.value, token: p.token }), p.name + " maxed"); await show(); }
            catch (e) { if (e.status === 202) { await show(); return; } if (await GW.writeError(e) === "conflict") await show(); }
          } }, later ? "Keep back (" + ({ at: "apply at the chosen time", queue: "with the next release" }[GW.saveMode.when] || "draft") + ")" : "Apply now"),
            h("span", { class: "gw-dim" }, "When to save: the picker in the status bar (Apply now, or keep it back under Server › Staged changes).")) : null);
      }
      this._off = () => { gone = true; if (typeof off === "function") off(); };
      await show();
    },
    unmount() { if (this._off) this._off(); }
  });
})();
