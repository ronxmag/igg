/* static/modules/drops.js - Loot & drops > Drop browser (editor overhaul, Phase 2). Backend: modules/drops.py (read-only).
   Tabs: By item (every droppable item -> who drops it), By monster (a monster -> everything it drops), By map (each map's
   normal / elite / boss drops and its "drops anything" chance), Rarity (attribute odds and where rare drops come from).
   The chance rule is the game server's; it lives in GW.dropsCore below (tests/test_drops_ui.cjs runs it). */
(function () {
  "use strict";
  const GW = window.GW, h = GW.h;
  const RANK = { normal: "Normal", elite: "Elite", boss: "Boss", world_boss: "World boss" };
  const SOURCE = { table: "Loot table", medusa: "Medusa Island", special: "Special (server rule)", season: "Season" };
  const RARITY = { plain: "Plain (no attributes)", fixed: "Fixed attributes", rolled: "Random attributes", rare: "3-4 attributes" };
  const DIFF = { 1: "Normal", 2: "Enhanced", 3: "Mythic" };   // the game's names (server MedusaIslandEncounterPolicy)
  const pct = bp => bp >= 10000 ? "100%" : bp >= 100 ? (bp / 100).toFixed(bp % 100 ? 2 : 0).replace(/\.?0+$/, "") + "%" : bp > 0 ? (bp / 100).toFixed(2) + "%" : "0%";

  // ---------------------------------------------------------------- the server's rules, in one place
  const core = {
    /** threshold (0..10000) of one stored rule: x drop.chance unless the item is a flat-chance item (LootFlatChanceItems). */
    chance(bp, item, D) {
      if ((D.flatSet || new Set(D.flat_items || [])).has(Number(item))) return Math.max(0, Math.min(10000, bp));
      const r = Number((D.rates || {})["drop.chance"] ?? 1);
      return Math.max(0, Math.min(10000, Math.trunc(Math.max(0, bp) * r)));
    },
    /** the "drops anything" chance of a map + tier (row for the map, else the all-maps row -1, else always). */
    gate(map, tier, D) {
      const g = D.gateMap || (D.gateMap = new Map((D.gates || []).map(([m, t, bp]) => [m + "|" + t, bp])));
      const v = g.get(map + "|" + tier) ?? g.get("-1|" + tier);
      return v === undefined ? 10000 : Math.max(0, Math.min(10000, v));
    },
    /** the loot table a monster uses on a map: its area table template@map wins (MonsterLootContentSnapshot.ResolveTableKey). */
    tableFor(key, map, D) {
      const a = key + "@" + map;
      if (D.tables[a]) return a;
      return D.tables[key] ? key : null;
    },
    /** the drop cap of a table: maximum drops x drop.max_items, at most 32 loot slots (rolled in order, stops when full). */
    cap(table, D) {
      const t = D.tables[table];
      if (!t) return 0;
      const r = D.rates || {};
      // the corpse keeps at most corpse_max_items x corpse_pages (CorpseLootLimit; the rarest win, the commonest go)
      const corpse = r["drop.corpse_max_items"] !== undefined ? Math.trunc(Number(r["drop.corpse_max_items"]) * Number(r["drop.corpse_pages"] ?? 1)) : 32;
      return Math.min(32, corpse, Math.max(1, Math.trunc(t[0] * Number(r["drop.max_items"] ?? 1))));
    },
    /** per-kill drop chance of each rule of one table (0..1), exactly as rolled: rules in table order, each with its own
        threshold, and the roll stops once `cap` items dropped (MonsterLootContentSnapshot.Roll). */
    tableOdds(thresholds, cap) {
      let dist = new Array(cap + 1).fill(0); dist[0] = 1;
      return thresholds.map(t => {
        const p = Math.max(0, Math.min(1, t / 10000));
        const open = dist.slice(0, cap).reduce((a, b) => a + b, 0);
        const next = new Array(cap + 1).fill(0);
        for (let k = 0; k < cap; k++) { next[k + 1] += dist[k] * p; next[k] += dist[k] * (1 - p); }
        next[cap] += dist[cap];
        dist = next;
        return p * open;
      });
    },
    rarity(rule, D) {
      const prof = rule[6], fixed = rule[10];
      if (prof) {
        const p = (D.profiles || {})[prof];
        if (p && !p[0] && !p[1] && !p[2]) return "rare";
        return "rolled";
      }
      return fixed ? "fixed" : "plain";
    },
    /** odds of 0..4 attributes for a roll profile, in % */
    attrOdds(prof, D) {
      const p = (D.profiles || {})[prof];
      if (!p) return null;
      const w = p.slice(0, 5).map(Number), s = w.reduce((a, b) => a + b, 0) || 1;
      return w.map(x => Math.round(1000 * x / s) / 10);
    },
  };
  GW.dropsCore = core;

  /** every drop of every monster, flattened: {item, src, key, name, map, lvmin, lvmax, rank, bp (per kill), stored, qty, note, rarity, table} */
  function buildDrops(D) {
    D.flatSet = new Set(D.flat_items || []);
    const out = [];
    const mons = new Map(D.monsters.map(m => [m.key, m]));
    const wb = new Set((D.world_bosses || []).map(b => b[0]));
    const rankOf = m => wb.has(m.key) ? "world_boss" : (m.rank || "normal");
    const byTable = new Map();
    for (const r of D.rules) { if (!byTable.has(r[0])) byTable.set(r[0], []); byTable.get(r[0]).push(r); }
    const windows = (D.windows || []).filter(w => w.enabled);
    const windowNote = (table, item) => {
      const w = windows.find(w => (w.items || []).map(Number).includes(Number(item)) && (!w.table || w.table === table || w.table === table.split("@")[0]));
      return w ? "only during " + w.name : null;
    };
    for (const m of D.monsters) {
      const per = m.per_map || {};
      const maps = Object.keys(per).length ? Object.keys(per).map(Number) : (m.maps || []);
      for (const map of maps) {
        const table = core.tableFor(m.key, map, D);
        if (!table || !D.tables[table] || !D.tables[table][1]) continue;
        const lv = (per[String(map)] || []).map(Number);
        const lvmin = lv.length ? Math.min(...lv) : (m.level_min ?? null), lvmax = lv.length ? Math.max(...lv) : (m.level_max ?? null);
        const gate = core.gate(map, D.tiers[m.key] || "normal", D);
        const rules = (byTable.get(table) || []).filter(r => r[5]);
        const notes = rules.map(r => windowNote(table, r[1]));
        const thr = rules.map((r, i) => notes[i] ? 0 : core.chance(r[2], r[1], D));     // a closed event window skips the rule
        const odds = core.tableOdds(thr, core.cap(table, D));
        rules.forEach((r, i) => {
          const full = thr[i] > 0 && odds[i] * 10000 < thr[i] * 0.95;
          out.push({ item: Number(r[1]), src: "table", key: m.key, name: m.name, map, lvmin, lvmax, rank: rankOf(m), section: m.section,
            bp: Math.round((notes[i] ? core.chance(r[2], r[1], D) / 10000 : odds[i]) * gate), stored: r[2], qty: r[3] === r[4] ? String(r[3]) : r[3] + "-" + r[4], table,
            note: [table.includes("@") ? "area table for this map" : null, gate < 10000 ? "after a " + pct(gate) + " 'drops anything' roll" : null,
              full ? "the table is often full before this drop (" + pct(thr[i]) + " on its own)" : null, notes[i]].filter(Boolean).join("; "),
            rarity: core.rarity(r, D), profile: r[6] });
        });
      }
    }
    for (const r of D.medusa || []) {
      if (!r[6]) continue;
      out.push({ item: Number(r[2]), src: "medusa", key: "medusa:" + r[1], name: ((D.medusa_names || {})[r[1]] || r[1]) + " (" + (DIFF[r[0]] || r[0]) + ")", map: null,
        lvmin: r[7], lvmax: r[7], rank: /boss/i.test(r[1]) ? "boss" : "normal", section: "instance", bp: core.chance(r[3], r[2], D), stored: r[3],
        qty: r[4] === r[5] ? String(r[4]) : r[4] + "-" + r[5], note: "Medusa Island, " + (DIFF[r[0]] || r[0]) + " difficulty", rarity: "plain" });
    }
    // ---- code-only drops (GameSessionRegistry.MonsterLoot): rolled outside the table and NOT behind the map/tier
    // "drops anything" roll, but only for a monster that has a loot table. Per-rank rules as in each rule's file.
    const rates = D.rates || {};
    const R = k => Number(rates[k] ?? 0);
    const on = k => rates[k] === undefined || Number(rates[k]) >= 1;
    const keyRank = k => { const m = /^[ABC]_(boss|elite|normal)/i.exec(k || ""); return m ? m[1].toLowerCase() : null; };   // MedalLootRule.RankOf
    const sp = Object.fromEntries((D.specials || []).map(x => [x.key, x]));
    const spawnsOn = map => D.monsters.filter(m => (m.per_map || {})[String(map)]).map(m => ({ m, map }));
    const everyMap = m => Object.keys(m.per_map || {}).map(Number).map(map => ({ m, map }));
    const hasTable = (m, map) => !!core.tableFor(m.key, map, D);
    const push = (s, m, map, item, bp, qty, extra) => out.push({ item, src: s.season ? "season" : "special", key: m.key, name: m.name, map,
      lvmin: m.level_min ?? null, lvmax: m.level_max ?? null, rank: rankOf(m), section: m.section, bp: Math.round(bp), stored: null, qty: String(qty || 1),
      note: s.name + ": " + s.text + (s.season ? " (" + s.season + " only)" : "") + (extra ? " " + extra : ""), rarity: "plain" });
    const bosses = (D.world_bosses || []).map(b => [mons.get(b[0]), b[1]]).filter(x => x[0]);
    if (sp.golden_gem) for (const [m, map] of bosses) if (hasTable(m, map)) push(sp.golden_gem, m, map, 4259, Math.min(10000, R("drop.golden_gem_chance_bp")));
    if (sp.god_gems && on("gem.god_gem_drops")) for (const [m] of bosses) for (const { map } of everyMap(m))
      if (map !== D.aether_sanctum_map && hasTable(m, map)) for (const item of sp.god_gems.items) push(sp.god_gems, m, map, item, Math.min(10000, R("gem.god_gem_drop_chance_bp")) / 4);
    if (sp.skill_book_chests && on("drop.skill_book_chests")) for (const [k, [map, chest]] of Object.entries(D.skill_book_chests || {})) {
      const m = mons.get(k); if (m && hasTable(m, map)) push(sp.skill_book_chests, m, map, chest, Math.min(10000, R("drop.skill_book_chest_chance_bp")));
    }
    if (sp.magic_bell && on("pet.magic_bell_drops")) for (const k of D.magic_bell || []) { const m = mons.get(k); if (m) for (const { map } of everyMap(m)) if (hasTable(m, map)) push(sp.magic_bell, m, map, 4113, Math.min(10000, R("pet.magic_bell_drop_chance_bp"))); }
    if (on("medal.drops")) {
      for (const m of D.monsters) for (const { map } of everyMap(m)) {
        if (!hasTable(m, map)) continue;
        const rk = keyRank(m.key);
        if (map === D.aether_sanctum_map && sp.aether_crest) {
          if (rk === "boss") push(sp.aether_crest, m, map, 4901, 10000, R("medal.crest_boss_count"));
          else if (rk === "elite") push(sp.aether_crest, m, map, 4901, 10000, 1);
          else if (rk === "normal") push(sp.aether_crest, m, map, 4901, Math.min(10000, R("medal.crest_normal_chance_bp")));
        } else if (sp.valour_laurel && (rk === "boss" || rk === "elite")) {
          const lv = ((m.per_map || {})[String(map)] || []).map(Number).filter(l => l >= 140 && l <= 170);
          if (!lv.length) continue;
          const est = "(levels are this map's spawn levels; faction guards never drop it, so a guard here is an estimate)";
          if (rk === "boss") push(sp.valour_laurel, m, map, 4900, 10000, R("medal.laurel_boss_count"), est);
          else push(sp.valour_laurel, m, map, 4900, Math.min(10000, R("medal.laurel_elite_chance_bp")), 1, est);
        }
      }
    }
    if (sp.sanctum_gems && on("gem.sanctum_drops")) for (const { m, map } of spawnsOn(D.aether_sanctum_map)) {
      if (!hasTable(m, map)) continue;
      const rk = keyRank(m.key), radiant = [4902, 4903, 4904, 4905], primal = [4906, 4907, 4908, 4909];   // colour: one of four
      const pe = Math.min(10000, R("gem.primal_elite_chance_bp")) / 10000, re = Math.min(10000, R("gem.radiant_elite_chance_bp")) / 10000;
      if (rk === "boss" && R("gem.primal_boss_count") > 0) for (const i of primal) push(sp.sanctum_gems, m, map, i, 10000 / 4, R("gem.primal_boss_count"));
      else if (rk === "elite") { for (const i of primal) push(sp.sanctum_gems, m, map, i, pe * 10000 / 4); for (const i of radiant) push(sp.sanctum_gems, m, map, i, (1 - pe) * re * 10000 / 4); }
      else if (rk === "normal") for (const i of radiant) push(sp.sanctum_gems, m, map, i, Math.min(10000, R("gem.radiant_normal_chance_bp")) / 4);
    }
    // seasons (SeasonalEvents and the Seasons/*.cs rules): rolled for EVERY monster, with or without a loot table,
    // only while the season is open; each line below is one independent roll unless it says "one of".
    const pc = k => Math.min(100, Math.max(0, R(k))) * 100;
    const allSpawns = () => D.monsters.flatMap(everyMap);
    if (sp.spring) for (const { m, map } of spawnsOn(2).concat(spawnsOn(4))) {
      const g = pc("season.spring_goods_percent");      // one festival good: 10/10/10/10/10/15/15/10/10 % of the roll
      [[3963, .1], [3964, .1], [3965, .1], [3966, .1], [3967, .1], [4006, .15], [4034, .15], [4007, .1], [4035, .1]].forEach(([i, f]) => push(sp.spring, m, map, i, g * f));
      push(sp.spring, m, map, 14041, pc("season.spring_firecracker_percent"));
    }
    if (sp.oriental) for (const { m, map } of allSpawns()) push(sp.oriental, m, map, 3919, pc("season.oriental_recipe_percent"));
    if (sp.mid_autumn) for (const { m, map } of allSpawns()) {
      for (const i of [3800, 3801, 3802, 3803, 3804, 3805]) push(sp.mid_autumn, m, map, i, pc("season.mid_autumn_portion_percent") / 6);
      push(sp.mid_autumn, m, map, 3920, pc("season.mid_autumn_delicate_percent"));
    }
    if (sp.halloween) for (const { m, map } of allSpawns()) { push(sp.halloween, m, map, 4507, pc("season.halloween_candy_percent")); push(sp.halloween, m, map, 3943, pc("season.halloween_soul_percent")); }
    if (sp.easter) for (const { m, map } of allSpawns()) {
      push(sp.easter, m, map, 3985, pc("season.easter_eggs_percent")); push(sp.easter, m, map, 9009, pc("season.easter_egg_percent")); push(sp.easter, m, map, 9008, pc("season.easter_strange_egg_percent"));
    }
    if (sp.anniversary) for (const { m, map } of spawnsOn(11).concat(spawnsOn(13))) push(sp.anniversary, m, map, 3995, pc("season.igg_key_piece_percent"));
    if (sp.thanksgiving) for (const { m, map } of spawnsOn(11).concat(spawnsOn(13))) {
      const p = Math.min(100, Math.max(0, R("season.thanksgiving_drop_percent"))) * 100;   // one item: 40% / 40% / 20%
      push(sp.thanksgiving, m, map, 3945, p * 0.4); push(sp.thanksgiving, m, map, 3946, p * 0.4); push(sp.thanksgiving, m, map, 3947, p * 0.2);
      push(sp.thanksgiving, m, map, 3948, Math.min(100, Math.max(0, R("season.thanksgiving_card_percent"))) * 100);
    }
    if (sp.christmas) for (const [map, k] of D.christmas_deer || []) { const m = mons.get(k); if (m) push(sp.christmas, m, map, 4005, Math.min(100, R("season.christmas_antler_drop_percent")) * 100); }
    return out;
  }

  // "normal_lv090" -> "Normal monsters, Lv 90+"; the profile's own description when it has a plain one
  function profName(key, p) {
    const m = /^(normal|elite|boss)_lv0*(\d+)$/.exec(key);
    if (m) return m[1][0].toUpperCase() + m[1].slice(1) + " monsters, Lv " + m[2] + "+";
    const d = String(p[7] || "").replace(/^[A-Z0-9 _-]*GENERATED:?\s*/, "");
    return d || key.replace(/_/g, " ");
  }

  GW.module("drops", {
    async mount(el, ctx) {
      const head = h("div", { class: "gw-dr-head" }, "Loading every loot table ...");
      el.append(head);
      let D;
      try { D = await ctx.api("index"); } catch (e) { head.textContent = e.message; head.className = "tt-bad"; return; }
      await GW.catalog.load("item").catch(() => null);
      const drops = buildDrops(D);
      const byItem = new Map(), byMon = new Map();
      for (const d of drops) {
        (byItem.get(d.item) || byItem.set(d.item, []).get(d.item)).push(d);
        (byMon.get(d.key) || byMon.set(d.key, []).get(d.key)).push(d);
      }
      const mapName = id => id === null || id === undefined ? "Medusa Island" : ((D.maps[String(id)] || {}).name || "map " + id);
      const mapOpts = Object.keys(D.maps).map(Number).sort((a, b) => (D.maps[a].order ?? a) - (D.maps[b].order ?? b)).map(id => [String(id), mapName(id) + " (" + id + ")"]);
      const F = { map: "", rank: "", lvA: "", lvB: "", rarity: "", src: "" };
      let pendingMon = null;          // a monster clicked in the item view opens in the monster view
      const keep = d => (!F.map || String(d.map) === F.map) && (!F.rank || d.rank === F.rank) && (!F.rarity || d.rarity === F.rarity) && (!F.src || d.src === F.src) &&
        (F.lvA === "" || (d.lvmax ?? 0) >= Number(F.lvA)) && (F.lvB === "" || (d.lvmin ?? 999) <= Number(F.lvB));
      const r = D.rates || {};
      GW.clear(head).append(
        h("p", { class: "gw-dim" }, GW.fmt(drops.length) + " drops: " + GW.fmt(byItem.size) + " items from " + GW.fmt(byMon.size) + " monsters. Chances are per kill as players get them today: " +
          "stored chance x drop rate " + (r["drop.chance"] ?? 1) + ", after the map's 'drops anything' roll. Hover a chance for the stored value. ",
          "To edit one monster's drops: ", h("a", { href: "#/world/loot" }, "Monster loot"), "; the 'drops anything' chance per map: ", h("a", { href: "#/drop_tiers" }, "Map drop rules"), "."));
      const tabs = h("div", { class: "gw-dr-tabs", role: "tablist" });
      const body = h("div", { class: "gw-dr-body" });
      el.append(tabs, body);
      const filterBar = () => {
        const sel = (label, key, opts, help) => h("label", { class: "gw-dr-f", "data-help": help || null }, label + " ",
          h("select", { onchange: e => { F[key] = e.target.value; refresh(); } }, [["", "any"]].concat(opts).map(([v, t]) => h("option", { value: v, selected: F[key] === v ? "" : null }, t))));
        const num = (ph, key) => h("input", { type: "number", min: 1, max: 200, placeholder: ph, value: F[key], class: "gw-dr-lv", "aria-label": ph, oninput: e => { F[key] = e.target.value; refresh(); } });
        return h("div", { class: "gw-dr-filters" },
          sel("Map", "map", mapOpts), sel("Rank", "rank", Object.entries(RANK)),
          h("label", { class: "gw-dr-f" }, "Level ", num("from", "lvA"), "–", num("to", "lvB")),
          sel("Rarity", "rarity", Object.entries(RARITY), GW.helpText ? GW.helpText({ title: "Rarity", text: "How rare the item's attributes are when it drops.",
            facts: ["Plain: no attributes (potions, materials ...)", "Fixed: always the same attributes", "Random: 0-4 attributes rolled per kill, 3 or 4 are rare", "3-4 attributes: always 3 or 4"] }) : null),
          sel("Source", "src", Object.entries(SOURCE)));
      };
      let refresh = () => {};
      const views = {
        item() {
          const right = h("div", { class: "gw-dr-right" }, h("p", { class: "gw-dim" }, "Pick an item to see every monster that drops it."));
          const shown = () => [...byItem.entries()].filter(([, ds]) => ds.some(keep)).map(([id]) => id);
          const extra = () => new Map([...byItem.entries()].map(([id, ds]) => {
            const k = ds.filter(keep); const best = Math.max(0, ...k.map(d => d.bp ?? 0));
            return [String(id), { sub: k.length + " drop" + (k.length === 1 ? "" : "s") + " · up to " + pct(best), badge: k.some(d => d.src !== "table") ? (k.some(d => d.src === "table") ? "+" : SOURCE[k[0].src].split(" ")[0]) : null,
              search: k.map(d => d.name + " " + mapName(d.map)).join(" ") }];
          }));
          let sel = null;
          const grid = GW.grid({ type: "item", subset: shown(), extra: extra(), height: "60vh", noDeadFilter: true, onSelect: row => { sel = row.id; drawItem(right, Number(row.id)); } });
          refresh = () => { grid.setSubset(shown(), extra()); if (sel !== null) drawItem(right, Number(sel)); };
          return h("div", { class: "gw-dr-split" }, h("div", { class: "gw-dr-left" }, grid.el), right);
        },
        monster() {
          const right = h("div", { class: "gw-dr-right" }, h("p", { class: "gw-dim" }, "Pick a monster to see everything it drops."));
          const q = h("input", { type: "search", placeholder: "monster name", "aria-label": "Find a monster", oninput: () => refresh() });
          const list = h("div", { class: "gw-dr-mlist", role: "listbox" });
          let sel = pendingMon; pendingMon = null;
          refresh = () => {
            const t = q.value.trim().toLowerCase();
            const rows = [...byMon.entries()].map(([k, ds]) => [k, ds.filter(keep)]).filter(([k, ds]) => ds.length && (!t || (ds[0].name + " " + k).toLowerCase().includes(t)))
              .sort((a, b) => (a[1][0].lvmin ?? 9999) - (b[1][0].lvmin ?? 9999) || a[1][0].name.localeCompare(b[1][0].name));   // unknown levels last
            GW.clear(list).append(h("div", { class: "gw-dim" }, rows.length + " monsters"),
              ...rows.slice(0, 600).map(([k, ds]) => h("button", { type: "button", class: "gw-dr-mon" + (sel === k ? " on" : ""), onclick: () => { sel = k; refresh(); drawMonster(right, k); } },
                h("b", null, ds[0].name), h("span", { class: "gw-dim" }, " " + (ds[0].lvmin === null || ds[0].lvmin === undefined ? "level unknown" : "Lv " + lvText(ds[0])) + " · " + RANK[ds[0].rank] +
                  " · " + [...new Set(ds.map(d => mapName(d.map)))].slice(0, 2).join(", ") + " · " + ds.length + " drops"))));
            if (rows.length > 600) list.append(h("p", { class: "gw-dim" }, "Showing the first 600: narrow the filters or search."));
            if (sel) drawMonster(right, sel);
          };
          refresh();
          return h("div", { class: "gw-dr-split" }, h("div", { class: "gw-dr-left" }, q, list), right);
        },
        map() {
          const box = h("div");
          refresh = () => {
            const ids = F.map ? [Number(F.map)] : mapOpts.map(([v]) => Number(v));
            GW.clear(box);
            for (const id of ids) {
              const ds = drops.filter(d => d.map === id && keep(d));
              if (!ds.length) continue;
              const tiers = ["normal", "elite", "boss"];
              box.append(h("details", { class: "gw-dr-mapbox", open: F.map ? "" : null }, h("summary", null, h("b", null, mapName(id)), " ",
                h("a", { href: "#/drop_tiers", "data-help": "Change the chance that a kill on this map drops anything at all, per rank." }, "change"), h("span", { class: "gw-dim" },
                " · " + new Set(ds.map(d => d.key)).size + " monsters · " + new Set(ds.map(d => d.item)).size + " items · drops anything: " +
                tiers.map(t => t + " " + pct(core.gate(id, t, D))).join(", "))),
                h("div", { class: "gw-dr-tiers" }, tiers.map(t => {
                  const tds = ds.filter(d => (D.tiers[d.key] || "normal") === t);
                  const items = [...new Map(tds.map(d => [d.item, d])).keys()];
                  return h("section", null, h("h4", null, t[0].toUpperCase() + t.slice(1) + " monsters (" + new Set(tds.map(d => d.key)).size + ")"),
                    h("p", { class: "gw-dim" }, "Drops anything: " + pct(core.gate(id, t, D))),
                    items.length ? h("div", { class: "gw-dr-chips" }, items.slice(0, 120).map(i => itemChip(i, Math.max(...tds.filter(d => d.item === i).map(d => d.bp ?? 0))))) : h("p", { class: "gw-dim" }, "none"),
                    items.length > 120 ? h("p", { class: "gw-dim" }, "+" + (items.length - 120) + " more: pick the map in By item") : null);
                }))));
            }
            if (!box.children.length) box.append(h("p", { class: "gw-dim" }, "No drops match these filters."));
          };
          refresh();
          return box;
        },
        rarity() {
          const box = h("div");
          refresh = () => {
            const secs = D.sections.map(s => s.id);
            const t = h("table", { class: "gw-dr-table" }, h("tr", null, h("th", null, "Rarity"), secs.map(s => h("th", null, (D.sections.find(x => x.id === s) || {}).title || s))));
            for (const [k, label] of Object.entries(RARITY)) t.append(h("tr", null, h("td", null, label), secs.map(s => {
              const n = drops.filter(d => d.rarity === k && d.section === s && keep(d)).length;
              return h("td", null, n ? h("a", { href: "javascript:void 0", onclick: () => { F.rarity = k; show("item"); } }, GW.fmt(n)) : "–");
            })));
            const pt = h("table", { class: "gw-dr-table" }, h("tr", null, ["Drop group", "0", "1", "2", "3", "4 attributes", "Quality", "Drops"].map(x => h("th", null, x))));
            for (const [key, p] of Object.entries(D.profiles || {})) {
              const o = core.attrOdds(key, D);
              pt.append(h("tr", null, h("td", { "data-help": "Internal name: " + key }, profName(key, p)), o.map(x => h("td", null, x ? x + "%" : "–")), h("td", null, p[5] === p[6] ? "Q" + p[5] : "Q" + p[5] + "-" + p[6]),
                h("td", null, GW.fmt(drops.filter(d => d.profile === key).length))));
            }
            GW.clear(box).append(h("h3", null, "Where each rarity drops (number of drops)"), t,
              h("h3", null, "Random attributes: the odds per drop"), h("p", { class: "gw-dim" }, "Gear with random attributes rolls how many it gets each time it drops, and its quality in the range shown."), pt);
          };
          refresh();
          return box;
        },
      };
      views.scale = function () {
        const box = h("div", { class: "gw-dr-scale" });
        const st = { mode: "factor", factor: "1.5", curve: [[1, "1"], [100, "1"], [200, "1"]], preview: null };
        const body = () => ({ filters: { map: F.map, rank: F.rank, lvA: F.lvA, lvB: F.lvB, rarity: F.rarity }, mode: st.mode,
          factor: Number(st.factor), curve: st.curve.map(([l, m]) => [Number(l), Number(m)]) });
        const out = h("div");
        async function preview() {
          try { st.preview = await ctx.api("scale/preview", body()); } catch (e) { GW.clear(out).append(h("p", { class: "tt-bad" }, e.message)); return; }
          const p = st.preview;
          GW.clear(out).append(
            h("p", null, h("b", null, GW.fmt(p.changed)), " of " + GW.fmt(p.chosen) + " chosen drops change, in " + p.tables + " loot tables." +
              (F.src && F.src !== "table" ? " Only loot-table drops can be scaled here." : "")),
            p.shared_tables.length ? h("p", { class: "gw-warnline" }, "Some of these loot tables are also used on other maps, which change too: " + p.shared_tables.slice(0, 8).join(", ") + (p.shared_tables.length > 8 ? " ..." : "") +
              ". To change one map only, give the monster an area table for that map under Loot tables.") : null,
            p.changes.length ? dropTable(p.changes.slice(0, 200), [["Item", d => itemChip(d.item, d.new)], ["Monsters", d => d.monsters.join(", ")], ["Level", d => String(d.level)],
              ["Stored chance", d => pct(d.bp) + " → " + pct(d.new)]]) : null,
            p.changes.length > 200 ? h("p", { class: "gw-dim" }, "First 200 shown.") : null,
            p.changed ? h("button", { class: "gw-btnx", type: "button", onclick: save }, "Save " + GW.fmt(p.changed) + " chances") : null);
        }
        async function save() {
          const p = st.preview;
          if (!await GW.confirm({ title: "Change " + GW.fmt(p.changed) + " drop chances?", message: "Stored chances in " + p.tables + " loot tables. Players get them after the next server restart. Undo is in the Change log.", ok: "Save" })) return;
          try {
            const r = await ctx.api("scale/apply", Object.assign(body(), { version: p.version }));
            GW.writeDone ? GW.writeDone(r, "drop chances scaled") : GW.status("saved", "ok");
            const fresh = await ctx.api("index"); D.rules = fresh.rules; st.preview = null; GW.clear(out).append(h("p", { class: "gw-dim" }, "Saved. The browser shows the new chances after a reload of this page."));
          } catch (e) { const k = GW.writeError ? await GW.writeError(e) : null; if (k === "conflict") preview(); }
        }
        const modeSel = h("select", { "aria-label": "How to scale", onchange: e => { st.mode = e.target.value; draw(); } },
          [["factor", "Multiply by one number"], ["curve", "Multiply by a curve over monster level"]].map(([v, t]) => h("option", { value: v, selected: st.mode === v ? "" : null }, t)));
        function draw() {
          const curve = h("div", { class: "gw-dr-curve" }, st.curve.map((pt, i) => h("span", null, "Lv ", h("input", { type: "number", min: 1, max: 300, value: pt[0], class: "gw-dr-lv", "aria-label": "level", oninput: e => { pt[0] = e.target.value; } }),
            " x", h("input", { type: "number", min: 0, max: 100, step: "0.05", value: pt[1], class: "gw-dr-lv", "aria-label": "multiplier", oninput: e => { pt[1] = e.target.value; } }),
            st.curve.length > 2 ? h("button", { class: "gw-btnx small", type: "button", onclick: () => { st.curve.splice(i, 1); draw(); } }, "x") : null)),
            st.curve.length < 20 ? h("button", { class: "gw-btnx small", type: "button", onclick: () => { st.curve.push([200, "1"]); draw(); } }, "Add a point") : null);
          GW.clear(box).append(
            h("p", { class: "gw-dim" }, "Uses the filters above to choose loot-table drops, then multiplies their stored chance. Chances stay between 0.01% and 100%; items, quantities and attributes do not change. Applies after a server restart (or pick a later time in “When to save” at the top)."),
            h("div", { class: "gw-dr-filters" }, modeSel, st.mode === "factor" ? h("label", null, "x ", h("input", { type: "number", min: 0, max: 100, step: "0.05", value: st.factor, class: "gw-dr-lv", "aria-label": "factor", oninput: e => { st.factor = e.target.value; } })) : curve,
              h("button", { class: "gw-btnx", type: "button", onclick: preview }, "Preview")), out);
        }
        refresh = () => { st.preview = null; GW.clear(out); };
        draw();
        return box;
      };
      const TABS = [["item", "By item"], ["monster", "By monster"], ["map", "By map"], ["rarity", "Rarity"], ["scale", "Scale chances"]];
      let cur = ["item", "monster", "map", "rarity", "scale"].includes(ctx.route[0]) ? ctx.route[0] : "item";
      function show(k) {
        cur = k;
        GW.clear(tabs).append(...TABS.map(([v, t]) => h("button", { class: "gw-tabx" + (v === cur ? " on" : ""), type: "button", role: "tab", "aria-selected": v === cur ? "true" : "false", onclick: () => show(v) }, t)));
        GW.clear(body).append(filterBar(), views[k]());
        history.replaceState(null, "", "#/drops/" + k);
      }
      function lvText(d) { return d.lvmin === null || d.lvmin === undefined ? "level unknown" : d.lvmin === d.lvmax || d.lvmax === null || d.lvmax === undefined ? String(d.lvmin) : d.lvmin + "-" + d.lvmax; }
      function itemChip(id, bp) {
        const row = GW.catalog.loadedRow("item", id);
        return h("span", { class: "gw-dr-chip", "data-tip-type": "item", "data-tip-id": String(id) }, GW.icon(row && row.sprite, { name: row ? row.name : "#" + id }), " ", (row && row.name) || "#" + id, h("span", { class: "gw-dim" }, " " + pct(bp)));
      }
      function dropTable(rows, cols) {
        const t = h("table", { class: "gw-dr-table" }, h("tr", null, cols.map(c => h("th", null, c[0]))));
        for (const d of rows) t.append(h("tr", null, cols.map(c => h("td", null, c[1](d)))));
        return t;
      }
      const chanceCell = d => h("span", { "data-help": d.stored !== null && d.stored !== undefined ? "Stored chance " + pct(d.stored) + (d.note ? "\n" + d.note : "") : (d.note || null) }, d.bp === null ? "–" : pct(d.bp));
      function drawItem(right, id) {
        const ds = (byItem.get(id) || []).filter(keep).sort((a, b) => (b.bp ?? 0) - (a.bp ?? 0));
        const row = GW.catalog.loadedRow("item", id);
        GW.clear(right).append(h("h3", null, (row && row.name) || "#" + id, h("span", { class: "gw-dim" }, " · dropped by " + new Set(ds.map(d => d.key)).size + " monsters")),
          dropTable(ds, [["Monster", d => h("a", { href: "javascript:void 0", onclick: () => { pendingMon = d.key; show("monster"); } }, d.name)], ["Map", d => mapName(d.map)], ["Level", lvText], ["Rank", d => RANK[d.rank] || d.rank],
            ["Chance per kill", chanceCell], ["Quantity", d => d.qty], ["From", d => SOURCE[d.src]], ["Note", d => h("span", { class: "gw-dim" }, d.note || "")]]),
          ds.some(d => d.src === "table") ? h("p", { class: "gw-dim" }, "Edit a monster's drops under Loot & drops › Monster loot.") : null);
      }
      function drawMonster(right, key) {
        // one row per item and chance: the maps where it is the same are listed together
        const merged = new Map();
        for (const d of (byMon.get(key) || []).filter(keep)) {
          const k = [d.item, d.bp, d.table, d.src, d.qty].join("|");
          if (merged.has(k)) merged.get(k).maps.push(d.map); else merged.set(k, Object.assign({}, d, { maps: [d.map] }));
        }
        const all = [...merged.values()].sort((a, b) => (b.bp ?? 0) - (a.bp ?? 0));
        const ds = F.src === "season" ? all : all.filter(d => d.src !== "season");
        const seasonal = F.src === "season" ? [] : all.filter(d => d.src === "season");
        if (!ds.length) { GW.clear(right).append(h("p", { class: "gw-dim" }, "No drops match these filters.")); return; }
        const tbl = ds.find(d => d.table);
        GW.clear(right).append(h("h3", null, ds[0].name, h("span", { class: "gw-dim" }, " · " + (ds[0].lvmin === null || ds[0].lvmin === undefined ? "level unknown" : "Lv " + lvText(ds[0])) + " · " + RANK[ds[0].rank])),
          tbl ? h("p", { class: "gw-dim" }, "Loot table " + tbl.table + ": at most " + core.cap(tbl.table, D) + " drops per kill. ",
            h("a", { href: "#/world/loot?key=" + encodeURIComponent(tbl.table) }, "Edit this loot table")) : null,
          dropTable(ds, [["Item", d => itemChip(d.item, d.bp)], ["Map", d => d.maps.map(mapName).join(", ")], ["Chance per kill", chanceCell], ["Quantity", d => d.qty],
            ["Attributes", d => d.profile ? (core.attrOdds(d.profile, D) || []).map((x, i) => x ? i + ":" + x + "%" : null).filter(Boolean).join(" ") : RARITY[d.rarity]],
            ["From", d => SOURCE[d.src]], ["Note", d => h("span", { class: "gw-dim" }, d.note || "")]]),
          seasonal.length ? h("details", { class: "gw-dr-season" }, h("summary", null, seasonal.length + " more only while a season is open (festivals, Halloween, Easter ...)"),
            dropTable(seasonal, [["Item", d => itemChip(d.item, d.bp)], ["Chance per kill", chanceCell], ["Season", d => h("span", { class: "gw-dim" }, d.note || "")]])) : null);
      }
      show(cur);
    },
  });
  GW.dropsBuild = buildDrops;
})();
