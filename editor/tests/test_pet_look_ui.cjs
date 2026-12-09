// test_pet_look_ui.cjs - PET-LOOK (the admin 26 Nov): the pet card's 'Change appearance…' button and dialog (dry run, then the write
// with the shown revision), and CHANGE-ITEM's 'Change item…' wiring in inventory.js, against a fake editor API.
//   node tests/test_pet_look_ui.cjs
// No browser, no server: the harness is the one of test_pets_sim_ui.cjs.
const fs = require('fs'), vm = require('vm'), path = require('path'), assert = require('node:assert/strict');

// ---------------------------------------------------------------- a tiny DOM
class El {
  constructor(tag) { this.tag = tag; this.attrs = {}; this.children = []; this.handlers = {}; this.style = {}; this.parent = null; this._text = '';
    const self = this; this.classList = { add: c => self._cls(c, true), remove: c => self._cls(c, false), toggle: (c, on) => self._cls(c, on === undefined ? !self.classList.contains(c) : on), contains: c => (self.className || '').split(/\s+/).includes(c) }; }
  _cls(c, on) { const s = new Set((this.className || '').split(/\s+/).filter(Boolean)); if (on) s.add(c); else s.delete(c); this.className = [...s].join(' '); return on; }
  setAttribute(k, v) { this.attrs[k] = String(v); if (k === 'value') this.value = String(v); if (k === 'disabled') this.disabled = true; }
  getAttribute(k) { return this.attrs[k]; }
  addEventListener(ev, fn) { (this.handlers[ev] = this.handlers[ev] || []).push(fn); }
  async fire(ev, extra) { for (const fn of this.handlers[ev] || []) await fn(Object.assign({ target: this, preventDefault() {} }, extra || {})); }
  append(...kids) { for (const k of kids.flat(Infinity)) { if (k == null || k === false) continue; const n = typeof k === 'object' ? k : new Text(String(k)); n.parent = this; this.children.push(n); } }
  removeChild(k) { this.children = this.children.filter(x => x !== k); }
  get firstChild() { return this.children[0] || null; }
  get textContent() { return this._text + this.children.map(c => c.textContent).join(''); }
  set textContent(v) { this.children = []; this._text = String(v); }
  querySelector(sel) { return all(this).find(n => n !== this && matches(n, sel)) || null; }
  querySelectorAll(sel) { return all(this).filter(n => n !== this && matches(n, sel)); }
  focus() {} setPointerCapture() {} getBoundingClientRect() { return { left: 0, width: 100 }; }
}
class Text { constructor(t) { this.t = t; this.children = []; } get textContent() { return this.t; } }
const all = n => [n, ...(n.children || []).flatMap(all)];
const matches = (n, sel) => sel.startsWith('.') ? !!(n.classList && n.classList.contains(sel.slice(1))) : n.tag === sel;
const text = n => n.textContent;
const find = (root, pred) => all(root).filter(n => n instanceof El && pred(n));
const byText = (root, tag, t) => find(root, n => n.tag === tag && text(n).includes(t))[0];

function h(tag, attrs, ...kids) {
  const el = new El(tag);
  if (attrs) for (const k in attrs) {
    const v = attrs[k];
    if (v === null || v === undefined || v === false) continue;
    if (k === 'class') el.className = v;
    else if (k.startsWith('on') && typeof v === 'function') el.addEventListener(k.slice(2), v);
    else el.setAttribute(k, v === true ? '' : v);
  }
  el.append(...kids);
  return el;
}

// ---------------------------------------------------------------- the fake GW
let component, modals = [], calls = [], confirms = [], lastGrid = null;
const stub = () => h('span');
const GW = {
  h, module: (n, p) => { component = p; }, clear: n => { n.children = []; n._text = ''; return n; },
  fmt: n => String(n), on: () => () => {}, onlineBanner: () => h('div'), appliesChip: stub, icon: stub, status() {},
  saveBar: o => { const m = new Map(); return { el: h('div'), set: (k, v) => m.set(k, v), unset: k => m.delete(k), clear: () => m.clear(), get size() { return m.size; }, map: m }; },
  numberField: o => { const e = h('input', { 'aria-label': o.label }); e.value = o.value; return e; },
  cell: o => h('button', { class: 'gw-cellx ' + (o.class || ''), 'aria-label': o.label || o.name || '', onclick: o.onclick || null }),
  render: { tooltip: () => Promise.resolve(h('div', { class: 'gw-tooltip' })) },
  modal: (content, opts) => { const m = { content, opts, closed: false, close() { this.closed = true; } }; modals.push(m); return m; },
  confirm: o => { confirms.push(o); return Promise.resolve(true); }, alert: () => Promise.resolve(),
  writeDone() {}, writeError: async () => null, grid: o => { lastGrid = o; return { el: h('div'), focus() {}, setType() {} }; }, qColor: () => '#fff', QUALITY_NAMES: [],
};
const store = {};
const sandbox = { window: { GW }, console, setTimeout, clearTimeout, localStorage: { getItem: k => store[k] ?? null, setItem: (k, v) => { store[k] = v; } } };

vm.runInNewContext(fs.readFileSync(path.join(__dirname, '../static/modules/pets.js'), 'utf8'), sandbox);
assert.ok(component, 'pets.js registered its module');

// ---------------------------------------------------------------- fixture data
const stats = [1, 2, 3, 4, 5, 6].map(c => ({ stat_code: c, stat_name: 'S' + c, initial_savvy: '20.00', added_savvy: '300', base_growth_rate: '2.5', growth_acceleration: '0', total: '320' }));
const PET = { id: 15, name: 'Rock Elf', species_id: 1, species_name: 'Rock Elf', sprite: 1, level: 60, rank: '2.70', aptitude: 10, aptitude_name: 'Smart', sex: 1, activity_state: 'owned',
  completed_rebirths: 0, rebirths_remaining: 2, completed_pet_merges: 0, soul_contract_stage: 0, maximum_energy: 100, current_energy: 100, satiety: 100, amity: 100,
  remaining_lifetime: 1000, max_lifetime: 1500, opened_skill_slots: 2, available_skill_slots: 2, revision: 4, talents: [], stats,
  skills: [{ slot_index: 0, skill_id: 405, name: 'Rock Skin', type: 0, tier: 1, is_active: true, skill_rank: 1, skill_experience: 0, species_ok: true, published: true }],
  skill_problems: [], growth_bracket: ['12', '16'], soul_contract_stage_bonus: 0 };
const SHEET = { character: { id: 3, name: 'Tester2', level: 120, class: 'Warrior', pet_shed_capacity: 2, owned_pets: 1 }, database: 'godswar_test', writable: true,
  online: { online: false }, live: { available: false, why_pets: 'no live pet operation' }, settings: { maximum_level: 120, maximum_rebirth_count: 100 },
  aptitudes: [{ id: 10, name: 'Smart', savvy: [60, 80], growth: ['12', '16'], talent_mask: 0, cells: 2 }],
  species: [{ id: 1, name: 'Rock Elf', sprite_male: 1, sprite_female: 2 }, { id: 12, name: 'Blue Crystal Dragon', sprite_male: 3, sprite_female: 4 }],
  exp_steps: {}, rebirth_steps: [], soul_bonus: [0, 3, 4, 5, 6, 7, 8], stat_names: {}, wire: { remaining_lifetime: [0, 65535, ''] }, pets: [PET],
  mounts: { items: [], gear: {}, slot_names: {}, kinds: {} }, findings: [] };
async function api(sub, body) {
  calls.push({ sub, body: body && JSON.parse(JSON.stringify(body)) });
  if (sub.startsWith('sheet/')) return JSON.parse(JSON.stringify(SHEET));
  if (sub === 'skills') return { skills: [], families: [], species: [] };
  if (sub === 'pet/3/appearance' && body.dry) return { plan: { notes: ['It now eats Carnivore food (was Omnivore).', 'Level ... stay as they are.'] } };
  if (sub === 'pet/3/appearance') return { change: { id: 'x', action: 'appearance' } };
  throw new Error('unexpected ' + sub);
}
const tick = (ms = 0) => new Promise(r => setTimeout(r, ms));

(async () => {
  const el = h('div');
  await component.mount(el, { cid: 3, route: [], api });
  await tick();
  const root = () => el.children[1];
  const btn = byText(root(), 'button', 'Change appearance…');
  assert.ok(btn && !btn.disabled, 'the pet card has a Change appearance button');
  assert.ok(!text(root()).includes('delete the pet and add one'), 'the old "delete and re-add" help text is gone');
  modals = []; calls = [];
  await btn.fire('click'); await tick(5);
  const dlg = modals.at(-1);
  assert.ok(dlg && /Change the appearance of Rock Elf/.test(dlg.opts.title), 'the dialog opens with the pet name');
  assert.ok(lastGrid && lastGrid.type === 'pet', 'the species picker is the pet grid');
  assert.equal(lastGrid.filter({ id: 1 }), false, 'the current species is not offered');
  assert.equal(lastGrid.filter({ id: 12 }), true, 'other species are offered');
  const ok = () => byText(dlg.content, 'button', 'Change appearance');
  assert.ok(ok().disabled, 'nothing to save before a species is picked');
  lastGrid.onSelect({ id: 12 }); await tick(10);
  const dry = calls.find(c => c.sub === 'pet/3/appearance' && c.body.dry);
  assert.deepEqual(dry && dry.body, { pet: 15, species: 12, rename: true, dry: true }, 'a dry run shows what changes');
  assert.ok(text(dlg.content).includes('Carnivore'), 'the dry-run notes are shown');
  assert.ok(!ok().disabled, 'the save button is enabled after the dry run');
  calls = [];
  await ok().fire('click'); await tick(10);
  const w = calls.find(c => c.sub === 'pet/3/appearance');
  assert.deepEqual(w.body, { pet: 15, revision: 4, species: 12, rename: true }, 'the write carries the shown revision and the species');
  assert.ok(dlg.closed, 'the dialog closes');
  assert.ok(calls.some(c => c.sub === 'sheet/3'), 'the page reloads after the write');

  // ---- inventory.js: the Change item wiring (source checks; the dialog itself was driven in a real browser, see evidence)
  const inv = fs.readFileSync(path.join(__dirname, '../static/modules/inventory.js'), 'utf8');
  assert.ok(/ctx\.api\("change\/" \+ targetCid, \{ location: loc, slot, prop_id: pid, drop: \[\.\.\.drop\], dry: true \}\)/.test(inv), 'Change item asks for a dry run first');
  assert.ok(/expected: shown\(row\)/.test(inv.slice(inv.indexOf('async function changeItem'))), 'the write sends the row the page showed');
  assert.ok(/filter: r => kinds\.includes\(r\.key\) && Number\(r\.id\) !== Number\(row\.prop_id\)/.test(inv), 'the picker shows only items of the same kind, not the item itself');
  console.log('test_pet_look_ui: ALL OK');
})().catch(e => { console.error('FAIL', e); process.exit(1); });
