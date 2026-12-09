/* Shared "Best for class" (26 Nov, the admin: "allow in the editor for pages like mount gear to quick add the best stats for
   the class"). One server rule, modules/gearstats.py best_for_item (GET /api/m/gearstats/best/<item>): the class's set
   (magic for Priest and Mage, physical for Warrior and Champion), only stats the item can roll, each at its top level;
   mount gear takes the Mount gear adder's class stats. It fills the five attribute fields only (four stats, or five when the item already has five): stack, quality, grade,
   sockets and the class stone stay as they are. Used by the Inventory gear editor (bag, worn and warehouse items) and
   Worn gear presets; Gear stats, Mount gear and the Character maxer use the same rule on the server. */
(function () {
  "use strict";
  const GW = window.GW, h = GW.h;
  const CLASSES = ["Warrior", "Champion", "Priest", "Mage"];
  GW.bestStats = {
    url: (pid, profession, grade, count) => "/api/m/gearstats/best/" + Number(pid) + "?profession=" + Number(profession || 0) + "&grade=" + Math.max(1, Number(grade || 1)) + (count && count !== 4 ? "&count=" + count : ""),
    get(pid, profession, grade, count) { return GW.api(this.url(pid, profession, grade, count)); },
    // how many stats to ask for: four, as in game, or five when the item already carries five (nothing is lost)
    count(D) { let n = 0; for (let i = 1; i <= 5; i++) if (D["attribute" + i] !== null && D["attribute" + i] !== undefined) n++; return n >= 5 ? 5 : 4; },
    // r = the route's answer; D = an item draft with attribute1..5 / attribute_level1..5. Returns D.
    fill(D, r) {
      // mount gear takes the adder's four stats; a fifth stat it already carries stays (review 26 Nov)
      const last = r.kind === "mount" && D.attribute5 !== null && D.attribute5 !== undefined && !r.stats.some(s => Math.floor(Number(s.id) / 10) === Math.floor(Number(D.attribute5) / 10)) ? 4 : 5;
      for (let n = 1; n <= last; n++) { D["attribute" + n] = r.fields["attribute" + n]; D["attribute_level" + n] = r.fields["attribute_level" + n]; }
      return D;
    },
    label(r, profession) {
      return (r.set === "magic" ? "Magic" : "Physical") + " set for a " + (CLASSES[profession] || "character") + ": " + r.stats.map(s => s.name + (s.level ? " Lv" + s.level : "")).join(", ");
    },
    // a button that asks the server and hands the answer to onResult(r); a reason (r.why) goes to the status line
    button(opts) {
      const b = h("button", { class: "gw-btnx small", type: "button", "data-help": opts.help || "Put the best stats for the character's class on this item: magic stats for a Priest or Mage, physical for a Warrior or Champion, only stats this item can roll, each at its top level. Quality, grade, count and sockets stay as they are." }, opts.text || "Best for class");
      b.addEventListener("click", async () => {
        if (b.disabled) return;
        b.disabled = true;
        try {
          const r = await this.get(opts.pid(), opts.profession(), opts.grade ? opts.grade() : 1, opts.count ? opts.count() : 4);
          if (r.why || !r.fields) { GW.status && GW.status(r.name + ": " + (r.why || "no stats"), "err"); return; }
          opts.onResult(r);
          GW.status && GW.status(this.label(r, opts.profession()), "ok");
        } catch (e) { GW.status && GW.status(e.message, "err"); }
        finally { b.disabled = false; }
      });
      return b;
    },
  };
})();
