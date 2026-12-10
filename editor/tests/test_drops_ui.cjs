// Drop browser core (editor overhaul, Phase 2): the game server's chance rule, the map/tier gate with its all-maps row,
// area tables, and the exact odds of a table that stops rolling once full. Fake DOM; layout is not tested.
const fs = require('fs'), vm = require('vm'), path = require('path'), assert = require('node:assert/strict');
const GW = { h: () => ({}), module() {} };
vm.runInNewContext(fs.readFileSync(path.join(__dirname, '../static/modules/drops.js'), 'utf8'), { window: { GW } });
const C = GW.dropsCore;
const D = { rates: { 'drop.chance': 1.25, 'drop.max_items': 2 }, flat_items: [4100], gates: [[-1, 'normal', 5000], [22, 'normal', 1500]],
  tables: { A: [1, true], 'A@5': [2, true] }, profiles: { p: [0, 0, 9850, 135, 15, 1, 1, ''] } };
assert.equal(C.chance(3, 1, D), 3, 'trunc(3 x 1.25) = 3');
assert.equal(C.chance(8000, 1, D), 10000, 'capped at 100%');
assert.equal(C.chance(1, 4100, D), 1, 'flat-chance item ignores drop.chance');
assert.equal(C.gate(22, 'normal', D), 1500, 'map row');
assert.equal(C.gate(7, 'normal', D), 5000, 'all-maps row');
assert.equal(C.gate(7, 'boss', D), 10000, 'no row = always rolls');
assert.equal(C.tableFor('A', 5, D), 'A@5', 'area table wins on its map');
assert.equal(C.tableFor('A', 6, D), 'A');
assert.equal(C.tableFor('B', 6, D), null);
assert.equal(C.cap('A', D), 2, '1 drop x drop.max_items 2');
assert.equal(C.cap('A', Object.assign({}, D, { rates: Object.assign({}, D.rates, { 'drop.max_items': 20, 'drop.corpse_max_items': 8, 'drop.corpse_pages': 2 }) })), 16, 'the corpse keeps at most 8 x 2');
const o = C.tableOdds([10000, 10000, 5000], 2);
assert.deepEqual(o.map(x => Math.round(x * 1000) / 1000), [1, 1, 0], 'two sure drops fill a 2-cap table: the third never drops');
const o2 = C.tableOdds([5000, 5000], 1);
assert.deepEqual(o2, [0.5, 0.25], 'second rule only rolls when the first missed');
assert.deepEqual(C.attrOdds('p', D), [0, 0, 98.5, 1.4, 0.2]);
assert.equal(C.rarity(['A', 1, 1, 1, 1, true, 'p', null, null, 0, false], D), 'rolled');
assert.equal(C.rarity(['A', 1, 1, 1, 1, true, null, null, null, 0, true], D), 'fixed');
// GW.dropsBuild (used by the public drop list export, signup/tools/export_drops.py): area table, gate, closed window
const B = GW.dropsBuild({
  monsters: [{ key: 'A_normal_wolf_001', name: 'Plain Wolf', rank: 'normal', section: 'regular', per_map: { '5': [30], '6': [31] } }],
  tables: { A_normal_wolf_001: [1, true], 'A_normal_wolf_001@5': [1, true] },
  rules: [['A_normal_wolf_001', 1000, 100, 1, 1, true, null, null, null, 0, false], ['A_normal_wolf_001@5', 1001, 200, 1, 1, true, null, null, null, 0, false],
          ['A_normal_wolf_001', 1002, 300, 1, 1, true, null, null, null, 1, false]],
  windows: [{ name: 'Spring Fair', enabled: true, items: [1002] }], gates: [[6, 'normal', 5000]], rates: { 'drop.chance': 1.25 },
  tiers: { A_normal_wolf_001: 'normal' }, specials: [], world_bosses: [] });
const pick = (item, map) => B.find(d => d.item === item && d.map === map);
assert.equal(pick(1001, 5).bp, 250, 'area table on map 5: 200 x 1.25');
assert.equal(pick(1000, 5), undefined, 'the base table is not used where the area table is');
assert.equal(pick(1000, 6).bp, 63, '100 x 1.25, after a 50% gate = 62.5 -> 63');
assert.equal(pick(1002, 6).bp, 188, 'a window item shows its own chance after the gate: 375 x 0.5');
assert.match(pick(1002, 6).note, /only during Spring Fair/);
console.log('drops core: all passed');
