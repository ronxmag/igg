// 26 Nov (the admin): the shared "Best for class" button (static/shared/best-stats.js), used by the Inventory gear editor
// (bag, worn, warehouse) and Worn gear presets. Headless: the route URL, the fill (five attribute fields only, never
// stack / quality / grade), the label, and the button handing the server's answer over. No browser rendering tested.
const fs = require('fs'), vm = require('vm'), assert = require('node:assert/strict'), path = require('path');
function h(tag, props, ...kids) {
  const e = Object.assign({ tag, children: kids.flat(Infinity).filter(x => x != null), listeners: {} }, props || {});
  e.addEventListener = (ev, fn) => { e.listeners[ev] = fn; }; return e;
}
const calls = [], statuses = [];
const answer = { item: 1835, name: 'Astral Wand', set: 'magic', kind: 'gear',
  stats: [{ name: 'Magical Attack', id: 24, level: 5 }, { name: 'Magical Damage', id: 90, level: null }, { name: 'Crit Bonus', id: 60, level: null }, { name: 'Hit Rating', id: 40, level: null }],
  fields: { attribute1: 24, attribute_level1: 5, attribute2: 90, attribute_level2: null, attribute3: 60, attribute_level3: null, attribute4: 40, attribute_level4: null, attribute5: null, attribute_level5: null } };
const GW = { h, api: async url => { calls.push(url); return url.includes('/9999') ? { name: 'Potion', why: 'not gear', stats: [] } : answer; },
  status: (t, k) => statuses.push([t, k]) };
vm.runInNewContext(fs.readFileSync(path.join(__dirname, '../static/shared/best-stats.js'), 'utf8'), { window: { GW }, console });
const B = GW.bestStats;
assert.equal(B.url(1835, 3, 25), '/api/m/gearstats/best/1835?profession=3&grade=25');
assert.equal(B.url(1835, 0, 0), '/api/m/gearstats/best/1835?profession=0&grade=1', 'grade 0 asks for grade 1');
assert.equal(B.url(1835, 3, 25, 5), '/api/m/gearstats/best/1835?profession=3&grade=25&count=5');
assert.equal(B.count({ attribute1: 1, attribute2: 2 }), 4); assert.equal(B.count({ attribute1: 1, attribute2: 2, attribute3: 3, attribute4: 4, attribute5: 5 }), 5);
const D = { stack: 7, item_quality: 20, item_grade: 25, holy_socket_count: 2, class_attribute1: 220, attribute5: 130, attribute_level5: 3 };
B.fill(D, answer);
assert.deepEqual([D.attribute1, D.attribute_level1, D.attribute2, D.attribute4, D.attribute5, D.attribute_level5], [24, 5, 90, 40, null, null]);
assert.deepEqual([D.stack, D.item_quality, D.item_grade, D.holy_socket_count, D.class_attribute1], [7, 20, 25, 2, 220], 'only attributes change');
const M = { attribute1: 1, attribute5: 447, attribute_level5: null, stack: 1 };
B.fill(M, { kind: 'mount', stats: [{ id: 357 }, { id: 377 }, { id: 417 }, { id: 437 }],
  fields: { attribute1: 357, attribute2: 377, attribute3: 417, attribute4: 437, attribute5: null, attribute_level1: null, attribute_level2: null, attribute_level3: null, attribute_level4: null, attribute_level5: null } });
assert.deepEqual([M.attribute1, M.attribute4, M.attribute5], [357, 437, 447], 'mount gear keeps a fifth stat it already has');
const M2 = { attribute5: 355 };   // a lower tier of Magic attack (35x): the new four already have that family
B.fill(M2, { kind: 'mount', stats: [{ id: 357 }, { id: 377 }, { id: 417 }, { id: 437 }],
  fields: { attribute1: 357, attribute2: 377, attribute3: 417, attribute4: 437, attribute5: null, attribute_level1: null, attribute_level2: null, attribute_level3: null, attribute_level4: null, attribute_level5: null } });
assert.equal(M2.attribute5, null, 'a fifth stat of a family the new four already hold is cleared (no stat twice)');
assert.equal(B.label(answer, 3), 'Magic set for a Mage: Magical Attack Lv5, Magical Damage, Crit Bonus, Hit Rating');
(async () => {
  let got = null;
  const b = B.button({ pid: () => 1835, profession: () => 3, grade: () => 25, onResult: r => { got = r; } });
  assert.equal(b.children.join(''), 'Best for class');
  await b.listeners.click();
  assert.equal(got, answer); assert.equal(calls.at(-1), '/api/m/gearstats/best/1835?profession=3&grade=25');
  assert.equal(statuses.at(-1)[1], 'ok');
  got = null;
  const b2 = B.button({ pid: () => 9999, profession: () => 3, onResult: r => { got = r; } });
  await b2.listeners.click();
  assert.equal(got, null, 'an item without stats changes nothing'); assert.equal(statuses.at(-1)[1], 'err');
  // both pages wire the shared button
  const inv = fs.readFileSync(path.join(__dirname, '../static/modules/inventory.js'), 'utf8');
  assert.ok(/GW\.bestStats\.button\(\{[\s\S]*?count: \(\) => GW\.bestStats\.count\(D\)[\s\S]*?GW\.bestStats\.fill\(D, r\)/.test(inv), 'Inventory gear editor uses the shared button');
  const gp = fs.readFileSync(path.join(__dirname, '../static/modules/gear_presets.js'), 'utf8');
  assert.ok(gp.includes("'Best for class'"), 'Worn gear presets has Best for class');
  assert.ok(fs.readFileSync(path.join(__dirname, '../static/shell.html'), 'utf8').includes('/static/shared/best-stats.js'), 'shell loads the helper');
  const mg = fs.readFileSync(path.join(__dirname, '../static/modules/mount_gear.js'), 'utf8');
  assert.ok(mg.includes("'Best for class'") && mg.includes('D.best.includes(c.value)'), 'Mount gear one-piece editor ticks the class stats');
  console.log('PASS best-stats UI: route URL, fill touches attributes only, label, button success and refusal, pages wired. No browser rendering tested.');
})().catch(e => { console.error(e); process.exitCode = 1; });
