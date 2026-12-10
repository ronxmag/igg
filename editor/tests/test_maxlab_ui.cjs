/* Build lab (static/modules/maxlab.js): the maths it adds on top of GW.combat, checked headless (no browser rendering).
   Golden values: tools/maxer-sim tests/test_formulas.py (defensive Zodiac, W81 curve) and the simulator's own numbers
   (data/builds.json, results/RESULTS.md). */
const assert = require('node:assert/strict'), fs = require('fs'), path = require('path'), vm = require('vm');
let L;
const GW = { h: () => ({}), module: (name, obj) => { assert.equal(name, 'maxlab'); L = obj; } };
const sandbox = { window: { GW }, Math, Number, Object, Infinity, console, Set };
vm.runInNewContext(fs.readFileSync(path.join(__dirname, '../static/shared/damage_calc.js'), 'utf8'), sandbox);
vm.runInNewContext(fs.readFileSync(path.join(__dirname, '../static/modules/maxlab.js'), 'utf8'), sandbox);
const C = GW.combat;
const D = JSON.parse(fs.readFileSync(path.join(__dirname, '../data/maxer-lab.json'), 'utf8'));
const B = id => D.builds.find(b => b.id === id);

// defensive Zodiac, W81 (ZodiacDefensiveSkillProjection: 60% at grid 20, +0.5% a level, 75% cap)
for (const [lv, bp] of [[0, 0], [1, 200], [10, 2000], [11, 2300], [15, 3500], [16, 4000], [20, 6000], [21, 6050], [30, 6500], [40, 7000], [50, 7500]])
  assert.equal(L.zodiacPct(lv), bp, 'zodiac grid ' + lv);
assert.equal(L.zodiacApply(1000, 5, 0), 500);          // flat 100 a level first
assert.equal(L.zodiacApply(2500, 0, 50), 625);          // 75% removed, never immunity
assert.equal(L.zodiacApply(50000, 0, 30), 17500);       // 65%
assert.equal(L.zodiacApply(50000, 0, 40), 15000);       // grid 40 is no longer immunity

// the talent level gate (skills.talent_required_level): rank 60 needs 140, 61-63 need 141, 100 needs 160
const gate = []; {
  const scale = (v, smin, smax, tmin, tmax) => v <= smin ? tmin : v >= smax ? tmax : tmin + Math.floor((v - smin) * (tmax - tmin) / (smax - smin));
  const need = rank => { const n = rank + 1; return n <= 40 ? scale(n, 1, 40, 1, 120) : n <= 60 ? 120 + (n - 40) : scale(n, 61, 100, 141, 160); };
  for (let r = 1; r <= 100; r++) gate.push([r, need(r - 1)]);
}
for (const [lvl, rank] of [[120, 40], [139, 59], [140, 60], [141, 63], [159, 99], [160, 100], [200, 100]]) assert.equal(L.talentAllowed(gate, lvl), rank, 'level ' + lvl);

// pet values: the builds' pet skills come out of the pet table at the builds' rank (3.6)
for (const b of D.builds) for (const p of b.pet_skills) assert.equal(L.petValue(D.pets.find(f => f.family === p.family), 3.6), p.value, b.id + ' ' + p.family);

// end to end: a warrior swinging at the dodge Champion (PvP tiered hit, gap -744 for r100) lands about a quarter of
// its swings (SPEC: ordinary warriors land 25-28% against the dodge Champion)
const side = b => ({ stats: b.stats, level: b.level, profession: b.profession, interval_ms: b.stats.attack_interval_ms });
const w = B('warrior-base-r100'), cd = B('champion-dodge-r100');
const x = L.strike(C, side(w), side(cd), 'pvp');
assert.equal(cd.stats.dodge - w.stats.hit, 744);
assert.equal(x.hit, C.hitPvp({ Hit: w.stats.hit, Level: 200 }, { Dodge: cd.stats.dodge, Level: 200 }));
assert.ok(x.hit >= 2500 && x.hit <= 2800, 'warrior lands ' + x.hit);
assert.equal(x.crit, C.critRatio({ Critical: w.stats.crit }, { CriticalResistance: cd.stats.crit_res }));
// the hit-stacked warrior is at or above the Champion's dodge, so it is on the normal curve (about 90%)
const wh = L.strike(C, side(B('warrior-hit_anti_dodge-r100')), side(B('champion-base-r100')), 'pvp');
assert.ok(wh.hit >= 9000, 'hit warrior lands ' + wh.hit);
// key mapping: basic damage is the shared formula on the mapped keys (physical for a Warrior)
assert.equal(x.normal, C.damage(L.toCombat(w.stats, 200, 0), L.toCombat(cd.stats, 200, 1)));
assert.ok(x.normal > 1, 'a warrior hurts the champion');
// monster on player uses the monster crit curve (at most 50%)
const m = C.monsterFormula(200, false, true), mon = { stats: { max_hp: 1e6, phys_attack: m.physical_attack, phys_def: m.physical_defense, magic_def: m.magic_defense,
  hit: m.hit, dodge: m.dodge, crit: 1e6, crit_res: m.critical_resistance }, level: 200, profession: 0, interval_ms: 1917 };
assert.ok(L.strike(C, mon, side(w), 'mvp').crit <= 5000);
assert.ok(L.strike(C, side(w), mon, 'pve').crit <= 9000);
// a Zodiac grid on the defender cuts skill damage, not basic attacks
const sk = Object.assign(side(w), { skill: { name: 'Whirlwind', power: 1.1, flat: 2171, magic: false } });
const z0 = L.strike(C, sk, Object.assign(side(cd), { zodiac: 0 }), 'pvp'), z20 = L.strike(C, sk, Object.assign(side(cd), { zodiac: 20 }), 'pvp');
assert.equal(z20.normal, z0.normal);
assert.equal(z20.skill.normal, Math.trunc(z0.skill.normal * 0.4));

// MP: a rotation of every Champion damage skill empties the Champion's MP within seconds (RESULTS: about 5 s);
// Priests and Mages never run out at level 200
function rot(cls, b) {
  const best = {};
  for (const s of D.skills[cls].filter(s => !/broken/.test(s.kind) && (s.kind === 'physical' || s.kind === 'magic'))) {
    const cur = best[s.name]; if (!cur || Math.abs(s.level - 10) < Math.abs(cur.level - 10)) best[s.name] = s;
  }
  const sk = Object.values(best).sort((a, c) => c.power - a.power), want = L.rotation(sk, 120);
  const r = L.rotation(sk, 120, { max: b.stats.max_mp, regen6: b.regen.mp });
  return L.mpBalance(b.stats.max_mp, want.mpPerSec, b.regen.mp, r.short);
}
const champ = rot('Champion', B('champion-base-r100'));
assert.ok(champ.empty < 15, 'champion runs dry after ' + champ.empty);
const war = rot('Warrior', B('warrior-base-r100'));
assert.ok(war.empty > champ.empty && war.empty < 120, 'warrior runs dry after ' + war.empty);
assert.ok(war.potionsPerMin > 0, 'warriors need MP potions');
assert.equal(rot('Mage', B('mage-base-r100')).empty, Infinity);
assert.equal(L.rotation([], 60).mpPerSec, 0);
// the rotation respects one cast a second and each skill's cooldown
const r1 = L.rotation([{ id: 1, mp: 100, cooldown_ms: 10000, cast_ms: 0, stiff_ms: 800, gcd_ms: 1000 }], 60);
assert.equal(r1.casts[1], 6);
const r2 = L.rotation([{ id: 1, mp: 10, cooldown_ms: 0, cast_ms: 1500, stiff_ms: 500, gcd_ms: 1000 }], 10);
assert.equal(r2.casts[1], 5);

// hints: plain English (per cent, no basis points or code names) and the section 3 rules where they apply
const me = Object.assign(side(w), { pet: w.pet_skills.map(p => ({ family: p.family, channel: 'x' })) }), them = side(cd);
const H = L.hints(me, them, 'pvp', { out: x, back: L.strike(C, side(cd), side(w), 'pvp') }, { empty: 40, potionsPerMin: 1 });
assert.ok(H.hit[0].t.includes('under their dodge'), H.hit[0].t);
assert.ok(H.max_mp[0].t.includes('MP potions'));
assert.ok(H.life_absorb_bp, 'Vampiric hint when the pet has no life drain');
for (const list of Object.values(H)) for (const { t } of list) assert.ok(!/\bbp\b|_|\.cs\b/.test(t), 'house style: ' + t);
assert.ok(L.hints(me, them, 'pve', { out: x, back: x }, null).hit[0].t.includes('monsters'));
console.log('PASS maxlab UI maths: Zodiac W81, talent gate, pet table, PvP/PvE/monster strikes, MP rotation, hints. No browser rendering tested.');
// the Character maxer page caps its rank box with the same gate
{
  let MX; const G2 = { h: () => ({}), module: (n, o) => { MX = o; } };
  vm.runInNewContext(fs.readFileSync(path.join(__dirname, '../static/modules/maxer.js'), 'utf8'), { window: { GW: G2 }, console });
  for (let lvl = 1; lvl <= 200; lvl++) assert.equal(MX.talentAllowed(lvl), L.talentAllowed(gate, lvl), 'maxer page gate at level ' + lvl);
  console.log('PASS maxer page talent box follows the level gate.');
}
