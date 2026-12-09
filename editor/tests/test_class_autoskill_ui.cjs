// CLASS-AUTOSKILL (the admin 26 Nov): the Skills page's "Auto-skill (best for class)" preview (static/modules/skills.js
// autoskillView). Headless: the change list, kept / later / invalid lines, the confirm, Apply through the Character maxer's
// stageable route, the "already best" text, locked when online or when the plan would add a Natural finding. No browser
// rendering tested.
const fs = require('fs'), vm = require('vm'), assert = require('node:assert/strict'), path = require('path');
function h(tag, props, ...kids) { return Object.assign({ tag, children: kids.flat(Infinity).filter(x => x != null && x !== false) }, props || {}); }
const text = x => typeof x === 'string' || typeof x === 'number' ? String(x) : (x.children || []).map(text).join('');
const all = x => [x, ...(x.children || []).flatMap(c => typeof c === 'object' ? all(c) : [])];
let comp; const confirms = [];
const GW = { h, module: (name, obj) => { if (name === 'skills') comp = obj; }, confirm: async o => { confirms.push(o); return true; } };
const src = fs.readFileSync(path.join(__dirname, '../static/modules/skills.js'), 'utf8');
vm.runInNewContext(src, { window: { GW }, console, history: {}, document: {} });
assert.ok(comp && comp.autoskillView, 'skills page exposes autoskillView');
const p = { character: { name: 'Tester', class: 'Mage', camp: 'Athens', level: 60 }, token: 'tok',
  changes: [{ base: 'Ice Shot', kind: 'raise', from_ids: [800], from: ['Ice Shot 1'], to: { id: 803, name: 'Ice Shot 4', level: 4, minlv: 60 } },
            { base: 'Heal', kind: 'learn', from_ids: [], from: [], to: { id: 751, name: 'Heal 2', level: 2, minlv: 34 } }],
  unchanged: [{ base: 'Athens Portal', skill_id: 3060, name: 'Athens Portal' }],
  kept: [{ base: 'Shackle', skill_id: 794, name: 'Shackle 5', why: 'above what level 60 allows (book from Lv 140); left as it is' }],
  later: [{ base: 'Holy Light', minlv: 75 }], invalid: [{ skill_id: 3062, name: 'Sparta Portal' }], natural_new: [] };
(async () => {
  const self = Object.assign(Object.create(comp), { online: null, data: { writable: true } });
  let applied = 0;
  const v = self.autoskillView(p, async () => { applied++; });
  const t = text(v);
  for (const want of ['Auto-skill for Tester (Mage, Athens, level 60): 2 skill changes (1 already at the best rank)',
    'Raise Ice Shot: Ice Shot 1 -> Ice Shot 4 (#803, book from Lv 60)', 'Learn Heal: Heal 2 (#751, book from Lv 34)',
    'Kept as they are: Shackle 5', 'Not yet (level too low): Holy Light from Lv 75', 'Not touched (use Remove invalid skills): Sparta Portal (#3062)',
    'Apply auto-skill']) assert.ok(t.includes(want), want + ' missing: ' + t);
  const btn = all(v).find(e => e.tag === 'button');
  assert.equal(btn.disabled, null, 'Apply on for an offline, writable character');
  await btn.onclick();
  assert.equal(applied, 1, 'confirmed apply runs once');
  assert.ok(confirms[0].message.includes('Tester gets 2 skill changes: Ice Shot 4, Heal 2. Nothing is lowered or removed.'));
  // AUTOSKILL-TALENTS (the admin 27 Nov as1): the talent build is listed, confirmed and applied with the skills
  const pt = Object.assign({}, p, { talents: { role: 'spell damage', points: 9000, spent: 8980, left: 20, cap: 60,
    changes: [{ id: 112, name: "Sorceror's Strength", from: 0, to: 30, cost: 4000 }, { id: 105, name: 'Basic Sorcery', from: 2, to: 25, cost: 4980 }] } });
  const vt = self.autoskillView(pt, async () => { applied++; });
  for (const want of ['Talents (spell damage): 2 raised for 8,980 of 9,000 talent points, 20 left', "Raise Sorceror's Strength: 0 -> 30 (4,000 points)",
    'Raise Basic Sorcery: 2 -> 25 (4,980 points)']) assert.ok(text(vt).includes(want), want + ' missing: ' + text(vt));
  await all(vt).find(e => e.tag === 'button').onclick();
  assert.ok(confirms[1].message.includes('2 talents raised for 8,980 talent points (20 left)'), confirms[1].message);
  const onlyT = self.autoskillView(Object.assign({}, pt, { changes: [] }), async () => {});
  assert.ok(text(onlyT).includes('0 skill changes') && all(onlyT).some(e => e.tag === 'button'), 'talents alone still apply');
  assert.ok(text(self.autoskillView(Object.assign({}, p, { changes: [] }))).includes('already has the best skills and talents for the level'), 'nothing to do says so');
  const locked = Object.assign(Object.create(comp), { online: { online: true }, data: { writable: true } });
  assert.equal(all(locked.autoskillView(p, async () => {})).find(e => e.tag === 'button').disabled, true, 'locked while online');
  const bad = self.autoskillView(Object.assign({}, p, { natural_new: [{ where: 'skill X', message: 'Needs level 99' }] }), async () => {});
  assert.equal(all(bad).find(e => e.tag === 'button').disabled, true, 'refused when the result would add a Natural finding');
  assert.ok(src.includes('GW.api("/api/m/maxer/autoskill/"'), 'writes through the stageable Character maxer route');
  assert.ok(src.includes('this.ctx.api("autoskill/" + this.cid)'), 'previews through the skills module');
  assert.ok(src.includes('"Auto-skill (best for class)"'), 'button label');
  console.log('PASS class auto-skill UI: change list, talent build lines + confirm, kept/later/invalid lines, confirm then apply, already-best text, locked online and on a Natural finding, stageable route. No browser rendering tested.');
})().catch(e => { console.error(e); process.exitCode = 1; });
