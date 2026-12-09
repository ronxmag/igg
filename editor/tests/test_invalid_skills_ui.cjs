// MAXER-SKILLS (the admin 26 Nov): the Skills page's "Remove invalid skills" panel (static/modules/skills.js invalidView).
// Headless: the list with reasons, the button, the confirm, the write through the Character maxer's stageable route,
// nothing shown when clean, locked when online. No browser rendering tested.
const fs = require('fs'), vm = require('vm'), assert = require('node:assert/strict'), path = require('path');
function h(tag, props, ...kids) { return Object.assign({ tag, children: kids.flat(Infinity).filter(x => x != null && x !== false) }, props || {}); }
const text = x => typeof x === 'string' || typeof x === 'number' ? String(x) : (x.children || []).map(text).join('');
const all = x => [x, ...(x.children || []).flatMap(c => typeof c === 'object' ? all(c) : [])];
let comp; const confirms = [];
const GW = { h, module: (name, obj) => { if (name === 'skills') comp = obj; }, confirm: async o => { confirms.push(o); return true; } };
vm.runInNewContext(fs.readFileSync(path.join(__dirname, '../static/modules/skills.js'), 'utf8'), { window: { GW }, console, history: {}, document: {} });
assert.ok(comp && comp.invalidView, 'skills page exposes invalidView');
const p = { character: { name: 'Tester', class: 'Mage', camp: 'Athens' }, token: 'tok',
  remove: [{ skill_id: 3062, name: 'Book: Sparta Portal', reason: 'A Sparta skill; this character is from Athens.' },
           { skill_id: 3063, name: 'Portal: Newbie', reason: 'Not a real skill: no skill book teaches it in the game (2.51 client data).' }],
  add: [{ skill_id: 3060, name: 'Book: Athens Portal', reason: 'the Athens capital portal, in place of the other faction\'s' }] };
(async () => {
  const self = Object.assign(Object.create(comp), { online: null, data: { writable: true } });
  let removed = 0;
  const v = self.invalidView(p, async () => { removed++; });
  const t = text(v);
  for (const want of ['2 invalid skills for Tester (Mage, Athens):', 'Book: Sparta Portal (#3062): A Sparta skill; this character is from Athens.',
    'Portal: Newbie (#3063): Not a real skill', 'Gets Book: Athens Portal (#3060)', 'Remove invalid skills']) assert.ok(t.includes(want), want + ' missing: ' + t);
  const btn = all(v).find(e => e.tag === 'button');
  assert.equal(btn.disabled, null, 'button on for an offline, writable character');
  await btn.onclick();
  assert.equal(removed, 1, 'confirmed remove runs once');
  assert.ok(confirms[0].message.includes('Tester loses Book: Sparta Portal, Portal: Newbie and gets Book: Athens Portal'));
  assert.ok(text(self.invalidView({ remove: [], add: [] })).includes('No invalid skills'), 'clean character says so');
  const locked = Object.assign(Object.create(comp), { online: { online: true }, data: { writable: true } });
  assert.equal(all(locked.invalidView(p, async () => {})).find(e => e.tag === 'button').disabled, true, 'locked while online');
  const src = fs.readFileSync(path.join(__dirname, '../static/modules/skills.js'), 'utf8');
  assert.ok(src.includes('GW.api("/api/m/maxer/invalid-skills/"'), 'writes through the stageable Character maxer route');
  assert.ok(src.includes('disabled: s.blocked && s.id !== want ? true : null'), 'a blocked skill cannot be learned from the skill book (forgetting stays)');
  assert.ok(src.includes('if (pick && pick.blocked)'), 'the Skill library picker refuses a blocked skill');
  console.log('PASS invalid skills UI: list with reasons, capital portal line, confirm then remove, clean text, locked online, stageable route. No browser rendering tested.');
})().catch(e => { console.error(e); process.exitCode = 1; });
