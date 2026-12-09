/* static/modules/maxlab.js - Build lab (the admin's request E, 8 Dec 2026). Backend: modules/maxlab.py (read-only data).
   One page, no page scrolling: who you are (a researched level-200 build or a character) | the fight against an opponent
   (another build, a character or a monster) | MP, pet, mount and Max tabs. Click any stat to see where it comes from.
   The maths is the shared GW.combat (static/shared/damage_calc.js; player vs player = tiered hit + contested crit ratio,
   player vs monster = normal hit + contested crit ratio, monster vs player = normal hit + monster crit curve). Defensive
   Zodiac (W81: 60% at grid 20, +0.5% a level, 75% cap) is ported here from tools/maxer-sim gwsim/formulas.py with its
   golden values in tests/test_maxlab_ui.cjs. "Max this character" uses the Character maxer's own preview / apply. */
(function () {
  "use strict";
  const GW = window.GW, h = GW.h;
  const BP = 10000, CAP = 8000;
  const fmt = v => GW.fmt ? GW.fmt(Math.round(v)) : String(Math.round(v));
  const pct = bp => (bp / 100).toFixed(Math.abs(bp) % 100 ? 1 : 0) + "%";
  const CLASSES = ["Warrior", "Champion", "Priest", "Mage"];
  const ARCH = { base: "Balanced", tank: "Tank", crit_dps: "Crit damage", hit_anti_dodge: "Hit (anti-dodge)", burst: "Burst", dodge: "Dodge",
    crit: "Crit", healer: "Healer", battle: "Battle priest" };

  // ---------------------------------------------------------------- pure maths (exported for the tests)
  // ZodiacDefensiveSkillProjection (W81): levels 1-10 +2%, 11-15 +3%, 16-20 +5%, then +0.5% a level, never above 75%.
  const ZODIAC_CAP = 7500;
  function zodiacPct(level) {
    const lv = Math.max(0, Math.min(50, level | 0));
    if (lv === 0) return 0;
    if (lv <= 10) return lv * 200;
    if (lv <= 15) return 2000 + (lv - 10) * 300;
    if (lv <= 20) return 3500 + (lv - 15) * 500;
    return Math.min(ZODIAC_CAP, 6000 + (lv - 20) * 50);
  }
  // ProjectResolvedDamage: 100 per flat level first, then the percentage (clamped to 75%), truncated
  function zodiacApply(dmg, flatLevel, pctLevel) {
    if (!dmg) return 0;
    const after = Math.max(0, dmg - 100 * Math.max(0, flatLevel | 0));
    return Math.trunc(after * (BP - Math.min(ZODIAC_CAP, zodiacPct(pctLevel))) / BP);
  }
  // the highest talent rank a level allows (gate: [[rank, level needed]])
  function talentAllowed(gate, level) { let r = 0; for (const [rank, need] of gate) if (need <= level) r = rank; return r; }
  // a pet skill family's value at a pet rank: the top tier's step with the highest minimum rank <= rank
  function petValue(fam, rank) {
    const steps = fam.tiers[fam.tiers.length - 1].steps; let v = steps[0][1];
    for (const [mr, val] of steps) if (mr <= rank) v = val;
    return v;
  }
  // build sheet keys -> GW.combat's names
  function toCombat(s, level, profession) {
    const n = k => Number(s[k]) || 0;
    return { Level: level, Profession: profession, PhysicalAttack: n("phys_attack"), MagicAttack: n("magic_attack"),
      PhysicalDefense: n("phys_def"), MagicDefense: n("magic_def"), Hit: n("hit"), Dodge: n("dodge"), Critical: n("crit"),
      CriticalResistance: n("crit_res"), IgnorePhysicalDefenseBasisPoints: n("ignore_phys_def_bp"), IgnoreMagicDefenseBasisPoints: n("ignore_magic_def_bp"),
      PhysicalDamageBonusBasisPoints: n("phys_damage_bp"), MagicDamageBonusBasisPoints: n("magic_damage_bp"),
      PhysicalAppendDamage: n("phys_append"), MagicAppendDamage: n("magic_append"), CriticalDamageBasisPoints: n("crit_damage_bp"),
      CriticalDamageFlat: n("crit_damage_flat"), CriticalDamageReductionBasisPoints: n("crit_damage_reduction_bp"),
      CriticalDamageFlatReduction: n("crit_damage_flat_reduction"), PhysicalDamageReductionBasisPoints: n("phys_damage_reduction_bp"),
      MagicDamageReductionBasisPoints: n("magic_damage_reduction_bp"), PhysicalFlatAbsorption: n("phys_flat_absorb"),
      MagicFlatAbsorption: n("magic_flat_absorb") };
  }
  /* One side hitting the other. att/def: {stats, level, profession, interval_ms, skill?: {power, flat, magic, name}, zodiac}.
     mode: "pvp" (player on player), "pve" (player on monster), "mvp" (monster on player). */
  function strike(C, att, def, mode) {
    const a = toCombat(att.stats, att.level, att.profession), t = toCombat(def.stats, def.level, def.profession);
    const hit = mode === "pvp" ? C.hitPvp(a, t) : C.hitChance(a, t);
    const crit = mode === "mvp" ? C.critChance(a, t) : C.critRatio(a, t);
    const normal = C.damage(a, t), critHit = C.damage(a, t, { critical: true });
    const avg = hit / BP * ((1 - crit / BP) * normal + crit / BP * critHit);
    const out = { hit, crit, normal, critHit, avg, perSec: att.interval_ms > 0 ? avg * 1000 / att.interval_ms : 0 };
    if (att.skill) {
      const o = { skill: true, property: att.skill.magic ? 1 : 0, power: att.skill.power, flat: att.skill.flat };
      const z = d => zodiacApply(d, 0, def.zodiac || 0);
      out.skill = { name: att.skill.name, normal: z(C.damage(a, t, o)), critHit: z(C.damage(a, t, Object.assign({ critical: true }, o))) };
      out.skill.avg = hit / BP * ((1 - crit / BP) * out.skill.normal + crit / BP * out.skill.critHit);
    }
    const hp = Number(def.stats.max_hp) || 0;
    out.basicKill = out.perSec > 0 ? hp / out.perSec : Infinity;
    return out;
  }
  /* MP use of a rotation: casts the first ready skill in the list whenever the character is free (client: 1 s between
     casts or the skill's cast + recovery time, whichever is longer; each skill has its own cooldown). With mp =
     {max, regen6} the MP is real: a skill waits when MP is short, and MP comes back in one pulse every 6 s.
     -> {mpPerSec (what was spent), casts: {id: n}, seconds, short (first time a ready skill lacked MP, or null)} */
  function rotation(skills, seconds, mp) {
    seconds = seconds || 60;
    const T = seconds * 1000, cd = {}, casts = {};
    let t = 0, spent = 0, cur = mp ? mp.max : Infinity, pulse = 6000, short = null;
    if (!skills.length) return { mpPerSec: 0, casts, seconds, short };
    while (t < T) {
      while (mp && t >= pulse) { cur = Math.min(mp.max, cur + mp.regen6); pulse += 6000; }
      const ready = skills.filter(x => (cd[x.id] || 0) <= t), s = ready.find(x => x.mp <= cur);
      if (!s) {
        if (ready.length && short === null) short = t / 1000;
        const next = Math.min(...skills.map(x => (cd[x.id] || 0) > t ? cd[x.id] : Infinity), mp ? pulse : Infinity);
        if (!isFinite(next)) break;
        t = next; continue;
      }
      casts[s.id] = (casts[s.id] || 0) + 1; spent += s.mp; cur -= s.mp;
      cd[s.id] = t + Math.max(1, s.cooldown_ms);
      t += Math.max(s.gcd_ms || 1000, (s.cast_ms || 0) + (s.stiff_ms || 0));
    }
    return { mpPerSec: spent / seconds, casts, seconds, short };
  }
  // MP balance: the spend the rotation wants vs regeneration (one pulse every 6 s) -> potions a minute to keep it up
  function mpBalance(maxMp, spendPerSec, regenPer6, short) {
    const net = spendPerSec - regenPer6 / 6;
    return { net, empty: short === undefined || short === null ? Infinity : short, potionsPerMin: net > 0 ? net * 60 / 8400 : 0 };
  }

  // ---------------------------------------------------------------- what the sheet shows (layer order of the server's stat calculation)
  const ROWS = [
    ["Health", [["max_hp", "Max HP"], ["max_mp", "Max MP"], ["hp_recovery", "HP recovery"], ["mp_recovery", "MP recovery"]]],
    ["Offence", [["phys_attack", "Physical attack"], ["magic_attack", "Magic attack"], ["ignore_phys_def_bp", "Ignore physical defence", 1],
      ["ignore_magic_def_bp", "Ignore magic defence", 1], ["phys_damage_bp", "Physical damage", 1], ["magic_damage_bp", "Magic damage", 1],
      ["phys_append", "Physical added damage"], ["magic_append", "Magic added damage"], ["attack_interval_ms", "Basic attack every (ms)"]]],
    ["Hit and crit", [["hit", "Hit"], ["dodge", "Dodge"], ["crit", "Crit"], ["crit_res", "Crit resistance"], ["crit_damage_bp", "Crit damage", 1],
      ["crit_damage_flat", "Crit damage (flat)"]]],
    ["Defence", [["phys_def", "Physical defence"], ["magic_def", "Magic defence"], ["phys_damage_reduction_bp", "Physical damage taken", 1],
      ["magic_damage_reduction_bp", "Magic damage taken", 1], ["crit_damage_reduction_bp", "Crit damage taken", 1],
      ["crit_damage_flat_reduction", "Crit damage blocked (flat)"], ["phys_flat_absorb", "Physical absorb"], ["magic_flat_absorb", "Magic absorb"]]],
    ["Drain and rebound", [["life_absorb_bp", "Life drain", 1], ["life_absorb_flat", "Life drain (flat)"], ["rebound_bp", "Rebound", 1],
      ["rebound_flat", "Rebound (flat)"]]],
  ];
  const CAPPED = { ignore_phys_def_bp: 1, ignore_magic_def_bp: 1, phys_damage_reduction_bp: 1, magic_damage_reduction_bp: 1, crit_damage_reduction_bp: 1 };
  // layer names (breakdown) use the server's channel names
  const BKEY = { max_hp: "max_hp", max_mp: "max_mp", physical_attack: "phys_attack", magic_attack: "magic_attack", physical_defense: "phys_def",
    magic_defense: "magic_def", hit: "hit", dodge: "dodge", critical: "crit", critical_resistance: "crit_res", physical_damage_bonus: "phys_damage_bp",
    magic_damage_bonus: "magic_damage_bp", physical_append_damage: "phys_append", magic_append_damage: "magic_append",
    ignore_physical_defense: "ignore_phys_def_bp", ignore_magic_defense: "ignore_magic_def_bp", critical_damage_percent: "crit_damage_bp",
    critical_damage_flat: "crit_damage_flat", critical_damage_flat_reduction: "crit_damage_flat_reduction", physical_flat_absorption: "phys_flat_absorb",
    magic_flat_absorption: "magic_flat_absorb", life_absorption: "life_absorb_bp", life_absorption_flat: "life_absorb_flat", damage_rebound: "rebound_bp",
    damage_rebound_flat: "rebound_flat", hp_recovery: "hp_recovery", mp_recovery: "mp_recovery", physical_damage_reduction: "phys_damage_reduction_bp",
    magic_damage_reduction: "magic_damage_reduction_bp" };
  const LAYER_NAMES = { "gear base": "Gear (quality 20)", "mount base": "Mount and mount gear", "gear attributes": "Gear stats (grade 25)",
    "class stone": "Class stone", "mount attributes": "Mount gear stats", "holy stones": "Holy stones", "talents": "Talents",
    "holy suit set": "Holy suit set", "mount Zephyr 21": "Zephyr spirit (attunement)", "mount Zephyr 22": "Zephyr spirit (tempering)",
    "pet learned skills": "Pet skills", "typed absorb: item native (raw quality value)": "Absorb on items",
    "typed absorb: damage_absorb sources": "Absorb from stats, talents and suit" };
  const fmtStat = (key, v, isPct) => key === "attack_interval_ms" ? fmt(v) : isPct ? pct(v) : fmt(v);

  /* The section 3 rules of the maxer research, as hints beside the fields. me/them: sides; f: {out, back} strikes. */
  function hints(me, them, mode, f, mp) {
    const H = {}, add = (k, t, tone) => { (H[k] = H[k] || []).push({ t, tone: tone || "" }); };
    const s = me.stats, o = them.stats;
    if (mode === "pvp") {
      const gap = (s.hit || 0) - (o.dodge || 0);
      if (gap < 0) add("hit", "Your hit is " + fmt(-gap) + " under their dodge, so you land " + pct(f.out.hit) + ". Each point under costs about 0.12% (for the first 500). Get within 0 to 250 of their dodge first.", "bad");
      else if (gap > 1000) add("hit", "Hit this far above their dodge adds little: +1,000 is worth about 4%. Spend it elsewhere.", "ok");
      else add("hit", "Hit is " + (gap <= 250 ? "where it should be: at or just above" : "above") + " their dodge (" + pct(f.out.hit) + " land).", "ok");
      const dg = (s.dodge || 0) - (o.hit || 0);
      if (dg >= 250) add("dodge", "Dodge pays here: " + fmt(dg) + " over their hit, so they land only " + pct(f.back.hit) + ".", "ok");
      else add("dodge", "Dodge only pays when it beats their hit by 250 to 500. Against this opponent it does little (" + pct(f.back.hit) + " of their hits land).", "warn");
    } else {
      add("hit", "Against monsters hit and dodge are soft: 500 dodge costs about 1% hit. Attack, damage % and how many monsters each skill hits matter most.", "");
    }
    const r = f.out.crit;
    if (r >= 7500) add("crit", "Crit is already " + pct(r) + " (3 to 1 over their resistance). Little is left before the 90% cap.", "ok");
    else if ((s.crit || 0) < (o.crit_res || 0) && mode !== "mvp") add("crit", "Crit works as a ratio against their crit resistance: match it to reach 50% crits (now " + pct(r) + ").", "warn");
    if (mode === "pvp") {
      const back = f.back.crit;
      if (back >= 5000) add("crit_res", "Their crits land " + pct(back) + " of the time: crit resistance equal to their crit halves that to 50%.", "warn");
    }
    for (const k of Object.keys(CAPPED)) if ((s[k] || 0) > CAP) add(k, "Capped at 80% in combat: the extra " + pct(s[k] - CAP) + " does nothing.", "warn");
    if (mp && (me.profession === 0 || me.profession === 1) && isFinite(mp.empty) && mp.empty < 90)
      add("max_mp", "Runs out of MP in about " + Math.round(mp.empty) + " s with this rotation. Carry MP potions (8,400 MP each, one a second).", "bad");
    else if (mp && isFinite(mp.empty)) add("max_mp", "This rotation empties MP in about " + Math.round(mp.empty) + " s.", "warn");
    if (me.pet && !me.pet.some(p => p.channel === "life_absorption")) add("life_absorb_bp", "Pick a pet with Vampiric (life drain) plus the stat this build lacks.", "warn");
    return H;
  }

  // ---------------------------------------------------------------- page
  GW.module("maxlab", {
    zodiacPct, zodiacApply, talentAllowed, petValue, toCombat, strike, rotation, mpBalance, hints, ROWS,
    async mount(el, ctx) {
      const page = this;
      el.append(h("p", { class: "gw-dim" }, "Loading the builds…"));
      if (!GW.combat || !GW.combat.hitPvp) await new Promise(res => { const sc = document.createElement("script"); sc.src = "/static/shared/damage_calc.js?v=20261208"; sc.onload = res; sc.onerror = res; document.head.append(sc); });
      const C = GW.combat;
      const D = await ctx.api("data");
      let chars = [];
      try { chars = (await ctx.api("characters")).characters; } catch (e) { chars = []; }
      const sheets = {};          // character id -> sheet from the server
      const S = {
        me: { kind: "build", id: "warrior-base-r100" }, them: { kind: "build", id: "champion-dodge-r100" },
        cls: "", tier: "r100", monster: { level: 200, rank: "boss", hp: 2000000, magic: false },
        merge: { me: false, them: false }, q20: { me: false, them: false }, zodiac: { me: 0, them: 0 },
        tab: "mp", focus: "hit", condensed: true, sort: "layer", find: "", petRank: D.source.pet_rank_in_builds, pets: null,
        petFilter: "", petWorks: true, mount: null, mountQ: 0, rot: null };
      const B = id => D.builds.find(b => b.id === id);
      const famOf = name => D.pets.find(f => f.family === name);
      if (ctx.cid) S.me = { kind: "char", id: ctx.cid };

      // ---- one side's effective sheet
      function side(who) {
        const sel = S[who];
        if (sel.kind === "monster") {
          const m = S.monster, f = C.monsterFormula(m.level, m.rank === "elite", m.rank === "boss");
          return { who, name: "Monster Lv" + m.level + " " + m.rank, level: m.level, profession: m.magic ? 3 : 0, monster: true,
            stats: { max_hp: m.hp, phys_attack: f.physical_attack, magic_attack: f.magic_attack, phys_def: f.physical_defense, magic_def: f.magic_defense,
              hit: f.hit, dodge: f.dodge, crit: f.critical, crit_res: f.critical_resistance },
            interval_ms: Math.round(C.MAP_ATTACK_INTERVAL * 1000), source: "The game's monster formula for that level (map curves and hand edits not included).", zodiac: S.zodiac[who] };
        }
        if (sel.kind === "char") {
          const c = sheets[sel.id];
          if (!c) return null;
          return { who, name: c.name, level: c.level, profession: c.profession, stats: Object.assign({}, c.stats), char: c,
            interval_ms: c.stats.attack_interval_ms || 2000, source: c.source, zodiac: S.zodiac[who],
            regen6: { hp: D.regen.hp[c.level - 1][c.profession] + (c.stats.hp_recovery || 0), mp: D.regen.mp[c.level - 1][c.profession] + (c.stats.mp_recovery || 0) } };
        }
        const b = B(sel.id); if (!b) return null;
        const st = Object.assign({}, b.stats), add = d => { for (const [k, v] of Object.entries(d || {})) st[k] = (st[k] || 0) + v; };
        let pet = b.pet_skills.map(p => ({ family: p.family, channel: famOf(p.family) ? famOf(p.family).channel : "", value: p.value }));
        if (who === "me" && S.pets) {                       // pet picker: the chosen families replace the build's pet skills
          for (const [k, v] of Object.entries(b.pet_in_stats)) st[k] = (st[k] || 0) - v;
          pet = S.pets.map(n => famOf(n)).filter(Boolean).map(f => ({ family: f.family, channel: f.channel, key: f.key, value: petValue(f, S.petRank) }));
          for (const p of pet) if (p.key) st[p.key] = (st[p.key] || 0) + p.value;
        }
        if (S.merge[who] && !b.merge) add(b.owner_merge);
        if (S.q20[who]) add(b.mount_q20g25);
        if (who === "me" && S.mount && !S.q20.me) add(mountDelta());     // the Q20 +25 switch already holds the whole mount layer
        const lv = b.level;
        return { who, name: CLASSES[b.profession] + " " + (ARCH[b.archetype] || b.archetype) + " (talents " + b.tier.slice(1) + (b.merge ? ", Owner Merge on" : "") + ")",
          level: lv, profession: b.profession, stats: st, build: b, pet, interval_ms: st.attack_interval_ms || 2000, zodiac: S.zodiac[who],
          regen6: { hp: D.regen.hp[lv - 1][b.profession] + (st.hp_recovery || 0), mp: D.regen.mp[lv - 1][b.profession] + (st.mp_recovery || 0) },
          source: "Researched level-200 build: quality 20 / grade 25 gear, Adamantium suit, talents at rank " + b.tier.slice(1) + ", a Transcendent pet (no merges), Erebus Lion mount at quality 1." };
      }
      // the mount picker: the chosen mount and gear tier against the builds' Erebus Lion and Faithcreed set at quality 1
      function mountStats(mountId, gearLv, q) {
        const m = D.mounts.mounts.find(x => x.id === mountId), g = D.mounts.gear.filter(x => x.level === gearLv);
        const val = kind => { const x = g.find(y => y.kind === kind); return x ? x.values[q] || 0 : 0; };
        const ab = val("mountsoul");
        return { max_hp: (m ? m.max_hp[q] : 0) + val("mountarmor") + val("mountornament"), hit: val("mounthead"), dodge: val("mountamulet"),
          phys_flat_absorb: ab, magic_flat_absorb: ab };
      }
      function mountDelta() {
        const m = S.mount || { id: 16209, gear: 120 };
        const now = mountStats(m.id, m.gear, S.mountQ), was = mountStats(16209, 120, 0), d = {};
        for (const k of Object.keys(now)) d[k] = now[k] - was[k];
        return d;
      }

      // ---- skills for the rotation and the fight
      function classSkills(prof, level) {
        const rows = (D.skills[CLASSES[prof]] || []).filter(s => !/broken/.test(s.kind));
        const best = {};
        for (const s of rows) {
          const want = /control/.test(s.kind) ? 5 : 10;
          const cur = best[s.name];
          if (!cur || Math.abs(s.level - want) < Math.abs(cur.level - want)) best[s.name] = s;
        }
        void level;
        return Object.values(best).sort((a, b) => (b.power - a.power) || (b.flat - a.flat));
      }
      const isDamage = s => s.kind === "physical" || s.kind === "magic";
      function rotSkills(me) {
        const all = classSkills(me.profession, me.level);
        if (!S.rot || S.rot.prof !== me.profession) S.rot = { prof: me.profession, on: new Set(all.filter(isDamage).map(s => s.id)) };
        return { all, on: all.filter(s => S.rot.on.has(s.id)) };
      }

      // ---- layout
      const root = h("div", { class: "ml-root" });
      GW.clear(el).append(root);
      const bar = h("div", { class: "ml-bar" }), colSheet = h("section", { class: "ml-col ml-sheet", "aria-label": "Stat sheet" }),
        colFight = h("section", { class: "ml-col ml-fight", "aria-label": "Fight" }), colTabs = h("section", { class: "ml-col ml-tabs", "aria-label": "MP, pet, mount and Max" });
      root.append(bar, h("div", { class: "ml-cols" }, colSheet, colFight, colTabs));

      const opt = (v, t, on) => h("option", { value: v, selected: on ? true : null }, t);
      function buildOptions(sel) {
        return D.builds.filter(b => (!S.cls || CLASSES[b.profession] === S.cls) && (!S.tier || b.tier === S.tier))
          .map(b => opt("b:" + b.id, CLASSES[b.profession] + " · " + (ARCH[b.archetype] || b.archetype) + (b.merge ? " + Owner Merge" : "") + " · rank " + b.tier.slice(1), sel.kind === "build" && sel.id === b.id));
      }
      function charOptions(sel) {
        return chars.filter(c => !S.cls || c.class === S.cls).map(c => opt("c:" + c.id, c.name + " · " + c.class + " Lv" + c.level, sel.kind === "char" && Number(sel.id) === c.id));
      }
      async function choose(who, v) {
        const [k, id] = [v.slice(0, 1), v.slice(2)];
        if (k === "b") S[who] = { kind: "build", id };
        else if (k === "m") S[who] = { kind: "monster" };
        else {
          S[who] = { kind: "char", id: Number(id) };
          if (!sheets[id]) { try { sheets[id] = await ctx.api("sheet/" + id); } catch (e) { GW.writeError ? GW.writeError(e) : null; } }
        }
        if (who === "me") { S.pets = null; S.mount = null; S.rot = null; }
        draw();
      }
      function picker(who) {
        const sel = S[who];
        return h("select", { "aria-label": who === "me" ? "You" : "Opponent", "data-help": who === "me" ? "The build or character you are looking at. Filter the list by class and talent tier on the left." : "Who you fight: a build, a character, or a monster made with the game's level formula.",
          onchange: e => choose(who, e.target.value) },
          h("optgroup", { label: "Researched builds (level 200)" }, buildOptions(sel)),
          chars.length ? h("optgroup", { label: "Characters" }, charOptions(sel)) : null,
          who === "them" ? h("optgroup", { label: "Monster" }, opt("m:", "A monster (set level and rank)", sel.kind === "monster")) : null);
      }
      const chip = (label, on, fn, help) => h("button", { type: "button", class: "ml-chip" + (on ? " on" : ""), "aria-pressed": on ? "true" : "false", "data-help": help, onclick: fn }, label);
      const numIn = (label, val, min, max, fn, help, step) => h("label", { class: "ml-num", "data-help": help }, label,
        h("input", { type: "number", value: val, min, max, step: step || 1, onchange: e => { const v = Math.max(min, Math.min(max, Number(e.target.value) || 0)); fn(v); draw(); } }));

      function drawBar(me, them) {
        GW.clear(bar).append(
          h("div", { class: "ml-filter", role: "group", "aria-label": "Filter the lists" },
            chip("All", !S.cls, () => { S.cls = ""; draw(); }, "Show every class in the lists."),
            ...CLASSES.map(c => chip(c, S.cls === c, () => { S.cls = c; draw(); }, "Only " + c + " builds and characters in the lists.")),
            h("span", { class: "ml-sep" }),
            chip("Talents 60", S.tier === "r60", () => { S.tier = "r60"; draw(); }, "Builds with every talent at rank 60, the most the game shows."),
            chip("Talents 100", S.tier === "r100", () => { S.tier = "r100"; draw(); }, "Builds with every talent at rank 100, the server's cap (needs level 160).")),
          h("div", { class: "ml-who" }, h("b", null, "You "), picker("me"),
            me && me.build && !me.build.merge ? chip("Owner Merge", S.merge.me, () => { S.merge.me = !S.merge.me; draw(); }, "Add Owner Merge (pet merged into you, about 5 minutes): about +142,000 HP and +8,400 attack.") : null,
            me && me.build ? chip("Mount Q20 +25", S.q20.me, () => { S.q20.me = !S.q20.me; draw(); }, "The mount and its gear at quality 20 and grade 25. Only the editor can make this; in the game they stay at quality 1.") : null,
            numIn("Zodiac", S.zodiac.me, 0, 50, v => { S.zodiac.me = v; }, "Your defensive Zodiac grid against their main skill family (0 to 50). Grid 20 removes 60% of that skill's damage, the most is 75% at grid 50. Basic attacks are not affected.")),
          h("div", { class: "ml-who" }, h("b", null, "Against "), picker("them"),
            them && them.build && !them.build.merge ? chip("Owner Merge", S.merge.them, () => { S.merge.them = !S.merge.them; draw(); }, "Give the opponent Owner Merge.") : null,
            them && them.build ? chip("Mount Q20 +25", S.q20.them, () => { S.q20.them = !S.q20.them; draw(); }, "The opponent's mount at quality 20 and grade 25 (editor only).") : null,
            S.them.kind === "monster" ? [numIn("Lv", S.monster.level, 1, 300, v => { S.monster.level = v; }, "Monster level."),
              h("select", { "aria-label": "Monster rank", onchange: e => { S.monster.rank = e.target.value; draw(); } }, ["normal", "elite", "boss"].map(r => opt(r, r, S.monster.rank === r))),
              numIn("HP", S.monster.hp, 1, 1e9, v => { S.monster.hp = v; }, "The monster's HP (the level formula has none)."),
              chip("Magic", S.monster.magic, () => { S.monster.magic = !S.monster.magic; draw(); }, "The monster hits with magic instead of physical attacks.")] :
              numIn("Zodiac", S.zodiac.them, 0, 50, v => { S.zodiac.them = v; }, "Their defensive Zodiac grid against your main skill family (0 to 50).")));
      }

      // ---- the sheet column
      function drawSheet(me, them, H) {
        const rows = [];
        const want = S.find.trim().toLowerCase();
        for (const [group, items] of ROWS) {
          let list = items.filter(([k, label]) => (!want || label.toLowerCase().includes(want)) &&
            (!S.condensed || (me.stats[k] || 0) !== 0 || (them.stats[k] || 0) !== 0 || H[k]));
          if (S.sort === "diff") list = list.slice().sort((a, b) => Math.abs((them.stats[b[0]] || 0) - (me.stats[b[0]] || 0)) / Math.max(1, me.stats[b[0]] || 1) -
            Math.abs((them.stats[a[0]] || 0) - (me.stats[a[0]] || 0)) / Math.max(1, me.stats[a[0]] || 1));
          if (!list.length) continue;
          rows.push(h("tr", { class: "ml-group" }, h("th", { colspan: 3 }, group)));
          for (const [k, label, isPct] of list) {
            const a = me.stats[k] || 0, b = them.stats[k] || 0, hs = H[k] || [];
            rows.push(h("tr", { class: "ml-row" + (S.focus === k ? " on" : "") + (hs.length ? " has-hint" : ""), tabindex: "0", "data-key": k,
              onclick: () => { S.focus = k; draw(); }, onkeydown: e => { if (e.key === "Enter") { S.focus = k; draw(); } } },
              h("td", null, label, CAPPED[k] && a > CAP ? h("span", { class: "ml-cap" }, " capped") : null,
                ...hs.map(x => h("div", { class: "ml-hint " + x.tone }, x.t))),
              h("td", { class: "num" }, fmtStat(k, a, isPct)), h("td", { class: "num ml-them" + (b > a ? " up" : b < a ? " down" : "") }, them.monster && !(k in them.stats) ? "–" : fmtStat(k, b, isPct))));
          }
        }
        GW.clear(colSheet).append(
          h("div", { class: "ml-head" }, h("h3", null, "Stat sheet"),
            h("input", { type: "search", placeholder: "Find a stat", value: S.find, "aria-label": "Find a stat", oninput: e => { S.find = e.target.value; drawSheet(me, them, H); } }),
            chip("Only used", S.condensed, () => { S.condensed = !S.condensed; draw(); }, "Hide stats that are 0 on both sides."),
            chip("Biggest gaps first", S.sort === "diff", () => { S.sort = S.sort === "diff" ? "layer" : "diff"; draw(); }, "Sort each group by how far the opponent is from you.")),
          h("div", { class: "ml-scroll" }, h("table", { class: "ml-t" }, h("thead", null, h("tr", null, h("th", null, ""), h("th", { class: "num" }, "You"), h("th", { class: "num" }, "Them"))), h("tbody", null, rows))),
          layerBox(me));
      }
      // details of the focused stat: where it comes from, in the server's layer order
      function layerBox(me) {
        const k = S.focus, label = (ROWS.flatMap(g => g[1]).find(r => r[0] === k) || [k, k])[1], isPct = (ROWS.flatMap(g => g[1]).find(r => r[0] === k) || [])[2];
        const box = h("div", { class: "ml-layers", "aria-live": "polite" }, h("h4", null, label + ": where it comes from"));
        if (!me.build) { box.append(h("p", { class: "gw-dim" }, me.source || "")); return box; }
        const lines = [];
        if (k === "max_hp") lines.push(["Start (every class, every level)", 1500]);
        if (k === "max_mp") lines.push(["Start (every class, every level)", 177]);
        for (const [layer, vals] of Object.entries(me.build.layers)) for (const [bk, v] of Object.entries(vals)) if (BKEY[bk] === k && v) lines.push([LAYER_NAMES[layer] || layer, v]);
        const tail = me.stats[k] - (me.build.stats[k] || 0);
        if (tail) lines.push(["Your choices on this page (pet, mount, Owner Merge)", tail]);
        box.append(lines.length ? h("table", { class: "ml-t small" }, h("tbody", null, lines.map(([n, v]) => h("tr", null, h("td", null, n), h("td", { class: "num" }, fmtStat(k, v, isPct)))))) :
          h("p", { class: "gw-dim" }, "Nothing in this build adds to it."));
        return box;
      }

      // ---- the fight column
      function card(title, x, attacker, defender, mode) {
        const secs = s => !isFinite(s) ? "never" : s < 90 ? s.toFixed(s < 10 ? 1 : 0) + " s" : Math.round(s / 60) + " min";
        return h("div", { class: "ml-card" }, h("h4", null, title),
          h("div", { class: "ml-kv" },
            h("span", { "data-help": mode === "pvp" ? "Player against player: when dodge is above hit, each point of the gap costs 0.12% for the first 500, then less, down to 5%." : "Hit against dodge on the soft curve: 90% when equal, at most 98%, at least 5%." }, "Lands"), h("b", null, pct(x.hit)),
            h("span", { "data-help": mode === "mvp" ? "Monsters crit 5% plus a little, at most 50%." : "Crit against crit resistance as a ratio: crit / (crit + resistance), at most 90%." }, "Crits"), h("b", null, pct(x.crit)),
            h("span", null, "Basic hit"), h("b", null, fmt(x.normal) + " · crit " + fmt(x.critHit)),
            h("span", { "data-help": "The average of a swing, misses and crits included, and per second at the attack speed." }, "Average"), h("b", null, fmt(x.avg) + " · " + fmt(x.perSec) + "/s"),
            x.skill ? [h("span", { "data-help": "The strongest damage skill ticked on the MP tab, with defensive Zodiac applied." }, x.skill.name), h("b", null, fmt(x.skill.normal) + " · crit " + fmt(x.skill.critHit))] : null,
            h("span", { "data-help": "Time for basic attacks alone to take all of their HP (no healing, potions or life drain)." }, "Basic attacks down them in"), h("b", null, secs(x.basicKill))));
      }
      function drawFight(me, them, f, mode, mpInfo) {
        const verdict = [];
        const kMe = f.out.basicKill, kThem = f.back.basicKill;
        const doesOne = x => x.normal <= 1 && x.critHit <= 1;
        if (doesOne(f.back) && !doesOne(f.out)) verdict.push("They barely scratch you: every hit does 1.");
        else if (doesOne(f.out) && !doesOne(f.back)) verdict.push("You barely scratch them: every hit does 1.");
        else if (isFinite(kMe) && isFinite(kThem)) verdict.push(kMe < kThem ? "On basic attacks you win: you down them in " + (kMe / kThem * 100).toFixed(0) + "% of the time they need." :
          "On basic attacks they win: they need " + (kThem / kMe * 100).toFixed(0) + "% of your time.");
        const rules = mode === "pvp" ? [
          "Hit first: get to within 0 to 250 of the enemy's dodge.",
          "Dodge only pays if it beats the enemy's hit by 250 to 500.",
          "Crit is a ratio: matching their crit resistance gives 50%; past 75% little is left before the 90% cap.",
          "Owner Merge is the biggest single swing in a duel.",
          "Defensive Zodiac: train grids against their main skill family; grid 20 (60%) is the knee, 75% is the most. With grid 40 on both sides most top-gear duels still end in a draw."] :
          ["Against monsters: attack, damage % and how many monsters a skill hits matter most; monster dodge and crit resistance barely matter.",
            "Melee classes run out of MP fast: carry MP potions."];
        GW.clear(colFight).append(h("div", { class: "ml-head" }, h("h3", null, mode === "pvp" ? "Duel (player against player)" : "Against a monster")),
          h("div", { class: "ml-scroll" },
            card("You hit them", f.out, me, them, mode === "pvp" ? "pvp" : "pve"),
            card("They hit you", f.back, them, me, mode === "pvp" ? "pvp" : "mvp"),
            verdict.length ? h("p", { class: "ml-verdict" }, verdict.join(" ")) : null,
            mpInfo ? h("p", { class: "gw-dim" }, "Your rotation: " + fmt(mpInfo.dps) + " damage a second on them from skills alone (" + mpInfo.n + " skills).") : null,
            h("h4", null, "Rules from the duel studies"), h("ul", { class: "ml-rules" }, rules.map(r => h("li", null, r))),
            h("p", { class: "gw-dim ml-src" }, "You: " + (me.source || "") + " Them: " + (them.source || ""))));
      }

      // ---- the tabs column
      const TABS = [["mp", "MP"], ["pet", "Pet"], ["mount", "Mount"], ["max", "Max"]];
      function drawTabs(me, them, rot, mp, f) {
        const body = h("div", { class: "ml-scroll" });
        GW.clear(colTabs).append(h("nav", { class: "ml-tabbar", role: "tablist" }, TABS.map(([k, t]) =>
          h("button", { type: "button", role: "tab", class: "gw-tabx" + (S.tab === k ? " on" : ""), "aria-selected": S.tab === k ? "true" : "false", onclick: () => { S.tab = k; draw(); } }, t))), body);
        if (S.tab === "mp") body.append(...mpTab(me, them, rot, mp));
        if (S.tab === "pet") body.append(...petTab(me));
        if (S.tab === "mount") body.append(...mountTab(me));
        if (S.tab === "max") body.append(...maxTab(me));
        void f;
      }
      function mpTab(me, them, rot, mp) {
        const regenS = me.regen6 ? me.regen6.mp / 6 : 0;
        return [h("p", { class: "gw-dim" }, "Tick the skills you use. The list is the order you cast them in (strongest first); each skill waits for its cooldown, and the game allows one cast a second or the skill's own cast and recovery time."),
          h("table", { class: "ml-t small" }, h("thead", null, h("tr", null, h("th"), h("th", null, "Skill"), h("th", { class: "num" }, "MP"), h("th", { class: "num" }, "Cooldown"), h("th", { class: "num" }, "Casts a min"))),
            h("tbody", null, rot.all.map(s => h("tr", { "data-help": s.effect || null },
              h("td", null, h("input", { type: "checkbox", checked: S.rot.on.has(s.id) ? true : null, "aria-label": s.name, onchange: e => { e.target.checked ? S.rot.on.add(s.id) : S.rot.on.delete(s.id); draw(); } })),
              h("td", null, s.name + " " + s.level, s.effect ? h("div", { class: "gw-dim" }, s.effect) : null), h("td", { class: "num" }, fmt(s.mp)), h("td", { class: "num" }, (s.cooldown_ms / 1000) + " s"),
              h("td", { class: "num" }, rot.res.casts[s.id] || (S.rot.on.has(s.id) ? 0 : "–")))))),
          h("div", { class: "ml-kv" }, h("span", { "data-help": "What the rotation would spend with endless MP." }, "MP wanted"), h("b", null, fmt(mp.net + regenS) + "/s"),
            h("span", { "data-help": "What it really spends over a minute, waiting when MP is short." }, "MP spent"), h("b", null, fmt(rot.res.mpPerSec) + "/s"),
            h("span", { "data-help": "One regeneration pulse every 6 seconds: the level table for the class plus MP recovery." }, "MP regained"), h("b", null, fmt(regenS) + "/s (" + fmt(me.regen6 ? me.regen6.mp : 0) + " every 6 s)"),
            h("span", null, "Max MP"), h("b", null, fmt(me.stats.max_mp || 0)),
            h("span", { "data-help": "The first time a skill is ready but MP is short. After that it lives on regeneration (and potions)." }, "First short of MP"), h("b", { class: isFinite(mp.empty) && mp.empty < 60 ? "tt-bad" : "" }, isFinite(mp.empty) ? "after about " + Math.round(mp.empty) + " s" : "never in a minute"),
            mp.potionsPerMin ? [h("span", { "data-help": "MP potions of 8,400 MP; the game allows one a second." }, "MP potions"), h("b", null, mp.potionsPerMin.toFixed(1) + " a minute to keep going")] : null)];
      }
      function petTab(me) {
        if (!me.build) return [h("p", { class: "gw-dim" }, "Pet skills are shown for the researched builds. Pick a build as You to try pet skills; a character's own pet is already in its sheet.")];
        const chosen = S.pets || me.build.pet_skills.map(p => p.family);
        const want = S.petFilter.toLowerCase();
        const fams = D.pets.filter(f => (!S.petWorks || f.works) && (!want || (f.family + " " + f.channel + " " + f.suits).toLowerCase().includes(want)))
          .map(f => ({ f, v: petValue(f, S.petRank) })).sort((a, b) => (chosen.includes(b.f.family) - chosen.includes(a.f.family)) || a.f.channel.localeCompare(b.f.channel) || b.v - a.v);
        const toggle = name => { const c = chosen.slice(); const i = c.indexOf(name); if (i >= 0) c.splice(i, 1); else if (c.length < 12) c.push(name); S.pets = c; draw(); };
        return [h("div", { class: "ml-head" },
          h("input", { type: "search", placeholder: "Find a skill or stat", value: S.petFilter, "aria-label": "Find a pet skill", oninput: e => { S.petFilter = e.target.value; draw(); } }),
          chip("Only skills that work", S.petWorks, () => { S.petWorks = !S.petWorks; draw(); }, "Hide pet skills the server does not use in fights."),
          numIn("Pet rank", S.petRank, 0, 655.35, v => { S.petRank = v; if (!S.pets) S.pets = chosen.slice(); }, "The pet's rank: 3.6 is the best hatch with no merges; merges raise it (up to 655.35). Higher ranks reach the higher steps of each skill.", 0.01),
          S.pets ? h("button", { type: "button", class: "gw-btnx small", onclick: () => { S.pets = null; draw(); } }, "Back to the build's pet") : null),
          h("p", { class: "gw-dim" }, chosen.length + " of 12 skills. Pets never fight: their skills add to your stats while the pet is out. Pets reach level " + D.pet_max_level + " on this server."),
          h("table", { class: "ml-t small" }, h("tbody", null, fams.map(({ f, v }) => h("tr", { class: chosen.includes(f.family) ? "on" : "", "data-help": f.why || ("Suits: " + f.suits + ". Learn: " + f.learn) },
            h("td", null, h("input", { type: "checkbox", checked: chosen.includes(f.family) ? true : null, disabled: !f.works && !chosen.includes(f.family) ? true : null, "aria-label": f.family, onchange: () => toggle(f.family) })),
            h("td", null, f.family, h("div", { class: "gw-dim" }, f.channel.replace(/_/g, " ") + (f.works ? "" : " · does nothing"))),
            h("td", { class: "num" }, /_bp$/.test(f.key || "") || f.channel === "life_absorption" || f.channel === "damage_rebound" ? pct(v) : fmt(v))))))];
      }
      function mountTab(me) {
        if (!me.build) return [h("p", { class: "gw-dim" }, "Mount choices are shown for the researched builds; a character's own mount is already in its sheet.")];
        const names = [...new Set(D.mounts.mounts.filter(m => m.plus === 0 && /^[\x20-\x7e]+$/.test(m.name) && !/^Ride\d+$/.test(m.name)).map(m => m.name))].sort();
        const cur = S.mount || { id: 16209, gear: 120 }, curM = D.mounts.mounts.find(m => m.id === cur.id);
        const levels = [...new Set(D.mounts.gear.map(g => g.level))].sort((a, b) => a - b);
        const ms = mountStats(cur.id, cur.gear, S.mountQ), d = mountDelta();
        const variants = D.mounts.mounts.filter(m => curM && m.name === curM.name);
        return [h("p", { class: "gw-dim" }, "Mount quality sets riding speed and, for the Erebus Lion, Max HP. Mount gear adds Max HP, hit, dodge and absorb by quality; it is always on. Every in-game source makes them at quality 1."),
          h("div", { class: "ml-head" },
            h("select", { "aria-label": "Mount", onchange: e => { const m = D.mounts.mounts.find(x => x.name === e.target.value && x.plus === 0); S.mount = { id: m.id, gear: cur.gear }; draw(); } },
              names.map(n => opt(n, n, curM && curM.name === n))),
            h("select", { "aria-label": "Mount level", onchange: e => { S.mount = { id: Number(e.target.value), gear: cur.gear }; draw(); } },
              variants.map(m => opt(m.id, "Lv" + m.level + (m.plus ? " +" + m.plus : "") + " (speed +" + Math.round(m.speed[S.mountQ] * 100) + "%)", m.id === cur.id))),
            h("select", { "aria-label": "Mount gear level", onchange: e => { S.mount = { id: cur.id, gear: Number(e.target.value) }; draw(); } },
              levels.map(l => opt(l, "Gear Lv" + l, l === cur.gear))),
            h("select", { "aria-label": "Quality", onchange: e => { S.mountQ = Number(e.target.value); if (!S.mount) S.mount = cur; draw(); } },
              [[0, "Quality 1"], [1, "Quality 10"], [2, "Quality 20 (editor only)"]].map(([v, t]) => opt(v, t, S.mountQ === v)))),
          h("div", { class: "ml-kv" }, h("span", null, "Riding speed"), h("b", null, curM ? "+" + Math.round(curM.speed[S.mountQ] * 100) + "%" : "–"),
            h("span", null, "Max HP"), h("b", null, fmt(ms.max_hp)), h("span", null, "Hit / dodge"), h("b", null, fmt(ms.hit) + " / " + fmt(ms.dodge)),
            h("span", null, "Absorb"), h("b", null, fmt(ms.phys_flat_absorb)),
            h("span", { "data-help": "Compared with the builds' mount: Erebus Lion level 120 with the Faithcreed gear, all at quality 1." }, "Change to the sheet"),
            h("b", null, [["max_hp", "HP"], ["hit", "hit"], ["dodge", "dodge"], ["phys_flat_absorb", "absorb"]].map(([k, t]) => (d[k] >= 0 ? "+" : "") + fmt(d[k]) + " " + t).join(", "))),
          h("p", { class: "gw-dim" }, S.q20.me ? "Mount Q20 +25 is on in the bar, so the sheet uses that top mount and this choice is not added." :
            "Mount gear stats (grade 1 to 25) are not counted here; turn on Mount Q20 +25 in the bar for the editor-only top mount.")];
      }
      // Max: the Character maxer's own preview and apply (all its checks), with the talent level gate shown here too
      const maxO = { level: 200, talent_rank: 60 };
      let maxPrev = null;
      function maxTab(me) {
        if (!me.char) {
          const b = me.build;
          return [h("p", null, "Pick a character as You to max it."),
            b ? h("p", { class: "gw-dim" }, "This build uses talents at rank " + b.tier.slice(1) + " (needs level " + b.talents.level_gate + "), gear at quality 20 and grade 25, and a pet at level 120 with 100 rebirths. The maxer gives a character the same gear, talents up to what its level allows, and its own pets to the top level.") : null];
        }
        const c = me.char;
        if (maxO.cid !== c.id) { maxO.cid = c.id; maxO.level = Math.max(200, c.level); maxO.talent_rank = 60; maxPrev = null; }
        const gate = D.talent_gate, allowed = talentAllowed(gate, maxO.level);
        if (maxO.talent_rank > allowed) maxO.talent_rank = allowed;
        const out = h("div");
        const typed = h("input", { type: "text", placeholder: "Type " + c.name + " to confirm", "aria-label": "Type the character's name to confirm" });
        async function preview() {
          GW.clear(out).append(h("p", { class: "gw-dim" }, "Working out the preview…"));
          try { maxPrev = await GW.api("/api/m/maxer/preview/" + c.id, { options: { level: maxO.level, talent_rank: maxO.talent_rank } }, { noStage: true }); maxPrev.cid = c.id; }
          catch (e) { GW.clear(out); if (GW.writeError) await GW.writeError(e); return; }
          GW.clear(out).append(...maxView(maxPrev, typed, c));
        }
        return [h("p", { class: "gw-dim" }, "Max " + c.name + " with the Character maxer: one change with one Undo. It must be logged out. Stacks never pass 99, talents never pass what the level allows, and pets go to level " + D.pet_max_level + ", the server's top."),
          h("div", { class: "ml-head" },
            numIn("Level", maxO.level, Math.min(200, c.level), 200, v => { maxO.level = v; maxPrev = null; }, "The level to reach (it never goes down)."),
            numIn("Talent rank", maxO.talent_rank, 0, allowed, v => { maxO.talent_rank = v; maxPrev = null; }, "Every talent of the class to this rank. Rank 40 needs level 120, rank 60 level 140, rank 100 level 160."),
            h("span", { class: "gw-dim" }, "Level " + maxO.level + " allows rank " + allowed + (allowed > D.client_talent_cap ? " (the game window shows at most " + D.client_talent_cap + ")" : "")),
            h("button", { type: "button", class: "gw-btnx", onclick: preview }, "Preview")),
          h("p", { class: "gw-dim" }, "Everything else (skills, gear, mount, pets, quests, bags) follows the maxer's defaults. ", h("a", { href: "#/maxer/" + c.id }, "Open the full checklist")),
          maxPrev && maxPrev.cid === c.id ? (out.append(...maxView(maxPrev, typed, c)), out) : out];
      }
      function maxView(p, typed, c) {
        return [h("ul", { class: "ml-changes" }, (p.changes || []).map(t => h("li", null, t))),
          p.warnings && p.warnings.length ? h("ul", null, p.warnings.map(w => h("li", { class: "gw-dim" }, w))) : null,
          p.findings && p.findings.length ? h("ul", null, p.findings.map(x => h("li", { class: "tt-bad" }, x.where + ": " + x.message))) : null,
          p.online ? h("p", { class: "tt-bad" }, c.name + " is online. Log the character out first.") : null,
          p.can_apply && !(p.findings && p.findings.length) ? h("div", { class: "ml-head" }, typed, h("button", { type: "button", class: "gw-btnx", onclick: async () => {
            try { const r = await GW.api("/api/m/maxer/apply/" + c.id, { options: { level: maxO.level, talent_rank: maxO.talent_rank }, confirm: typed.value, token: p.token }, { noStage: true });
              if (GW.writeDone) GW.writeDone(r, c.name + " maxed"); maxPrev = null; sheets[c.id] = await ctx.api("sheet/" + c.id); draw(); }
            catch (e) { if (e.status === 202) { maxPrev = null; draw(); return; } if (GW.writeError) await GW.writeError(e); }
          } }, "Apply now"), h("span", { class: "gw-dim" }, "To keep the save back for later, use the full checklist.")) : h("p", { class: "gw-dim" }, "Nothing to apply.")];
      }

      // ---- draw everything
      function draw() {
        const me = side("me"), them = side("them");
        drawBar(me, them);
        if (!me || !them) { GW.clear(colSheet).append(h("p", { class: "gw-dim" }, "Loading the character…")); return; }
        const mode = them.monster ? "pve" : "pvp";
        const rot = rotSkills(me);
        const regen6 = me.regen6 ? me.regen6.mp : 0, wants = rotation(rot.on, 60);
        rot.res = rotation(rot.on, 60, { max: me.stats.max_mp || 0, regen6 });
        const mp = mpBalance(me.stats.max_mp || 0, wants.mpPerSec, regen6, rot.res.short);
        const best = rot.on.filter(isDamage)[0];
        const att = Object.assign({}, me, { skill: best ? { name: best.name, power: best.power, flat: best.flat, magic: best.kind === "magic" } : null });
        const tSkill = them.monster ? null : classSkills(them.profession, them.level).filter(isDamage)[0];
        const def = Object.assign({}, them, { skill: tSkill ? { name: tSkill.name, power: tSkill.power, flat: tSkill.flat, magic: tSkill.kind === "magic" } : null });
        const f = { out: strike(C, att, def, mode), back: strike(C, def, me, them.monster ? "mvp" : "pvp") };
        let dps = 0;
        for (const s of rot.on.filter(isDamage)) {
          const x = strike(C, Object.assign({}, me, { skill: { name: s.name, power: s.power, flat: s.flat, magic: s.kind === "magic" } }), them, mode);
          dps += (rot.res.casts[s.id] || 0) * x.skill.avg / rot.res.seconds;
        }
        const H = hints(me, them, mode, f, mp);
        drawSheet(me, them, H);
        drawFight(me, them, f, mode, { dps, n: rot.on.length });
        drawTabs(me, them, rot, mp, f);
        page._last = { me, them, f, mp, rot };
      }
      if (S.me.kind === "char" && !sheets[S.me.id]) { try { sheets[S.me.id] = await ctx.api("sheet/" + S.me.id); } catch (e) { S.me = { kind: "build", id: "warrior-base-r100" }; } }
      draw();
    },
    unmount() {}
  });
})();
