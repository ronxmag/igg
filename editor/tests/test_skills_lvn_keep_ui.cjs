// SKILLS-LVN-KEEP (lead 26 Nov): the Skills page's "What Lv N allows" button (static/modules/skills.js lvAllows) stages the top
// rank the level allows and never forgets or lowers a family: a family the level can't reach yet and a GM-given rank above
// the level are left as they are (undefined = not staged). Headless; no browser rendering tested.
const fs = require('fs'), vm = require('vm'), assert = require('node:assert/strict'), path = require('path');
let comp;
const GW = { h: () => ({}), module: (name, obj) => { if (name === 'skills') comp = obj; } };
const src = fs.readFileSync(path.join(__dirname, '../static/modules/skills.js'), 'utf8');
vm.runInNewContext(src, { window: { GW }, console, history: {}, document: {} });
assert.ok(comp && comp.lvAllows, 'skills page exposes lvAllows');
// Ice Shot as published: 800 Lv1 @1, 801 @20, 802 @40, 803 @60, 804 @131 (max level 200)
const fam = cur => ({ base: 'Ice Shot', general: false, current: cur,
  skills: [[800, 1, 1], [801, 2, 20], [802, 3, 40], [803, 4, 60], [804, 5, 131]].map(([id, level, minlv]) => ({ id, level, minlv, maxlv: 200 })) });
// Holy Light: first book at Lv 75
const late = cur => ({ base: 'Holy Light', general: false, current: cur, skills: [[840, 1, 75], [841, 2, 90]].map(([id, level, minlv]) => ({ id, level, minlv, maxlv: 200 })) });
assert.equal(comp.lvAllows(fam(800), 60), 803, 'raises to the top rank the level allows');
assert.equal(comp.lvAllows(fam(null), 45), 802, 'learns a family the level reaches');
assert.equal(comp.lvAllows(fam(803), 60), 803, 'already at the top rank: the same id (stage() unsets it)');
assert.equal(comp.lvAllows(fam(804), 4), undefined, 'GM-given Ice Shot 5 on a Lv 4 character is kept, not lowered');
assert.equal(comp.lvAllows(late(841), 40), undefined, 'GM-given skill of a family the level cannot reach yet is kept, not forgotten');
assert.equal(comp.lvAllows(late(null), 40), undefined, 'family out of reach and not learned: nothing staged');
assert.equal(comp.lvAllows(Object.assign(fam(null), { general: true }), 200), undefined, 'general skills (portals, riding) untouched');
assert.ok(src.includes('bulk(f => this.lvAllows(f, b.level),'), 'the button uses lvAllows');
assert.ok(!/ok\.length \? ok\[ok\.length - 1\]\.id : null/.test(src), 'the old forget-when-unreachable branch is gone');
console.log('PASS What Lv N allows: raises/learns to the level, keeps unreachable families and GM ranks above the level, general skills untouched. No browser rendering tested.');
