// Headless tests of the maxer page's reward preview (W23). Not visual/browser validation.
const fs = require('fs'), vm = require('vm'), assert = require('node:assert/strict'), path = require('path');
let component;
function h(tag, props, ...kids) { return Object.assign({ tag, children: kids.flat(Infinity).filter(x => x != null) }, props || {}); }
const GW = { h, module: (name, obj) => { assert.equal(name, 'maxer'); component = obj; } };
vm.runInNewContext(fs.readFileSync(path.join(__dirname, '../static/modules/maxer.js'), 'utf8'), { window: { GW }, console });
function text(x) { return typeof x === 'string' || typeof x === 'number' ? String(x) : (x.children || []).map(text).join(''); }

assert.equal(component.rewardsView(null), null);
const v = component.rewardsView({
  quests: 3, exp: 1000, exp_paid: 0, tp: 250, tp_points: 2, silver: 5000, gold: 0,
  bag: [{ name: 'Long Staff', qty: 1, quest: 519 }], chest: [{ name: 'Level 3 Crystal', qty: 8, quest: 1813 }],
  titles: [{ name: 'Greek Vanguard', quest: 376 }], skipped: [{ name: 'Short Sword', quest: 519 }], notes: ['a note']
});
const t = text(v);
for (const want of ['From 3 quest hand-ins', '1,000 EXP (0 kept)', '250 Talent EXP = 2 talent points', '5,000 Silver',
  'Into the bag: Long Staff x1 (quest 519)', 'To the Prize Chest (bag full): Level 3 Crystal x8 (quest 1813)',
  'Quest titles: Greek Vanguard (quest 376)', 'Short Sword (quest 519)', 'a note']) {
  assert.ok(t.includes(want), want + ' missing from: ' + t);
}
assert.ok(!t.includes('Gold'), 'no Gold line when the quests pay none');
console.log('PASS maxer UI: reward preview lists money, bag, Prize Chest, titles, skipped choices and notes. No browser rendering tested.');

// 25 Nov quick-max: the checklist covers every line, each with a help text; the preview's sections land under their
// line; unticked lines say Off; Apply sends the preview token; a staged save (202) refreshes instead of erroring.
(async () => {
  const L = component.LINES;
  for (const sec of ['level', 'skills', 'talents', 'zodiac', 'swap', 'preset', 'gear', 'mount', 'pets', 'capacity', 'warehouse', 'bags', 'quests', 'rewards'])
    assert.ok(L.some(x => x.sec === sec && x.help), 'checklist line ' + sec);
  const all = x => [x, ...(x.children || []).flatMap(c => typeof c === 'object' ? all(c) : [])];
  const els = [];
  const H = (tag, props, ...kids) => { const e = Object.assign({ tag, children: kids.flat(Infinity).filter(x => x != null && x !== false) }, props || {});
    e.append = (...k) => { e.children.push(...k.flat(Infinity).filter(x => x != null && x !== false)); return e; }; els.push(e); return e; };
  let comp2; const calls = [];
  const preview = { name: 'Neon', level: 1, class: 'Champion', online: false, token: 'tok-1', can_apply: true, changes: ['Level 1 to 200'], warnings: [], findings: [],
    sections: { level: ['Level 1 to 200, EXP 0'], mount: ['Mount Greek Steed Lv120 ... physical set for a Champion'] }, notes: { bags: ['All 4 pages'] }, rewards: null };
  const GW2 = { h: H, module: (nm, obj) => { comp2 = obj; }, clear: e => { e.children = []; return e; }, on: () => () => {}, saveMode: { when: 'now' },
    writeDone: () => {}, writeError: async () => {}, status: () => {} };
  vm.runInNewContext(fs.readFileSync(path.join(__dirname, '../static/modules/maxer.js'), 'utf8'), { window: { GW: GW2 }, console });
  const root = H('div');
  await comp2.mount(root, { cid: 14, api: async (route, body) => { calls.push({ route, body: JSON.parse(JSON.stringify(body)) });
    if (route.startsWith('apply')) { const e = new Error('Saved as a draft'); e.status = 202; throw e; } return preview; } });
  const t = text(root);
  assert.ok(t.includes('Mount Greek Steed Lv120'), 'mount section shown under its line');
  assert.ok(t.includes('Already at the top'), 'a ticked line with nothing to do says so');
  const pets = all(root).find(e => e.tag === 'input' && e['aria-label'] === 'Pets to the top level');
  pets.checked = false; pets.onchange({ target: pets });
  await new Promise(r => setImmediate(r));
  assert.equal(calls.at(-1).body.options.pets, false, 'unticking sends pets: false');
  assert.ok(text(root).includes('Off'), 'an unticked line says Off');
  const typed = all(root).find(e => e.tag === 'input' && e['aria-label'] === "Type the character's name to confirm");
  typed.value = 'Neon';
  await all(root).find(e => e.tag === 'button' && (e.children || []).includes('Apply now')).onclick();
  const ap = calls.find(c => c.route === 'apply/14');
  assert.equal(ap.body.token, 'tok-1'); assert.equal(ap.body.confirm, 'Neon');
  assert.equal(calls.at(-1).route, 'preview/14', 'a kept-back save refreshes the preview');
  // 26 Nov: the gear choice for worn gear above the level; default "fit" (the admin), the select sends gear_mode
  assert.equal(calls[0].body.options.gear_mode, 'fit', 'the default gear choice is best gear that fits');
  assert.ok(L.some(x => x.sec === 'fit' && x.sel === 'gear_mode' && x.choices.map(c => c[0]).join() === 'fit,raise,skip'), 'gear choice line');
  const sel = all(root).find(e => e.tag === 'select' && e['aria-label'] === 'Worn gear that needs a higher level');
  assert.ok(sel, 'gear choice select drawn');
  sel.onchange({ target: { value: 'raise' } });
  await new Promise(r => setImmediate(r));
  assert.equal(calls.at(-1).body.options.gear_mode, 'raise', 'choosing raise previews with gear_mode raise');
  assert.ok(text(root).includes('All worn gear fits level'), 'nothing to do says all worn gear fits');
  comp2.unmount();
  console.log('PASS maxer quick-max UI: 14-line checklist with help, sections under their line, Off / Already at the top, token on Apply, staged 202 refresh.');
})().catch(e => { console.error(e); process.exitCode = 1; });
