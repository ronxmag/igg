/* Exercise the real picker controller with a small DOM surface. Browser proof is separate. */
const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
class El {
  constructor(tag, attrs = {}) {
    this.tag = tag; this.children = []; this.style = {}; this.dataset = {}; this.events = {};
    this.textContent = ''; this.value = ''; this.clientWidth = 800; this.clientHeight = 400; this.scrollTop = 0;
    this.classList = { add() {}, remove() {}, toggle() {} };
    for (const [k, v] of Object.entries(attrs)) {
      if (k.startsWith('on')) this.addEventListener(k.slice(2), v);
      else this[k] = v;
    }
  }
  append(...kids) { for (const k of kids.flat(Infinity)) if (k != null && k !== false) this.children.push(k); }
  addEventListener(k, f) { (this.events[k] ||= []).push(f); }
  setAttribute(k, v) { this[k] = v; }
  get firstChild() { return this.children[0]; }
  focus() {}
  fire(k) { for (const f of this.events[k] || []) f({target: this, preventDefault() {}}); }
}
const h = (tag, attrs, ...kids) => { const e = new El(tag, attrs || {}); e.append(...kids); return e; };
// Shared item grid (editor overhaul, P1): subset (e.g. droppable items only), facets in the filter bar, extra second
// line / badge / search words, setSubset and setFacet. Fake DOM; layout is not tested.
const all = e => e instanceof El ? [e, ...e.children.flatMap(all)] : [];
const rows = [
  {id: 1, name: 'Sword', group: 'Equipment', cat: 'Weapon', sub: 'weapon'},
  {id: 2, name: 'Potion', group: 'Items', cat: 'Potion', sub: 'potion'},
  {id: 3, name: 'Golden Gem', group: 'Items', cat: 'Material', sub: 'material'},
  {id: 4, name: 'Shield', group: 'Equipment', cat: 'Shield', sub: 'shield'},
];
const ix = {type: 'item', title: 'Items', rows, groups: ['Equipment', 'Items'], byId: new Map(rows.map(r => [String(r.id), r]))};
const GW = {h, fmt: String, clear: e => {e.children = []; return e;}, icon: () => h('span'), status() {}, catalog: {load: async () => ix}};
vm.runInNewContext(fs.readFileSync(require('node:path').join(__dirname, '../static/shared/picker.js'), 'utf8'),
  {window: {GW, addEventListener() {}}, requestAnimationFrame: () => 1, setTimeout, clearTimeout});
(async () => {
  const kind = {key: 'kind', label: 'Kind', values: [['gear', 'Gear'], ['other', 'Other']], test: (r, v) => (r.group === 'Equipment') === (v === 'gear')};
  const extra = new Map([['3', {sub: 'world bosses · 0.75%', badge: 'boss', search: 'hydra selket'}], ['1', {sub: '12 monsters'}]]);
  const g = GW.grid({type: 'item', subset: [1, 2, 3], extra, facets: [kind]});
  await new Promise(r => setTimeout(r, 0));
  const ids = () => JSON.parse(JSON.stringify(g.shownRows().map(r => r.id)));
  assert.deepEqual(ids(), [1, 2, 3], 'only the subset (Shield is not droppable)');
  const sel = all(g.el).find(e => e.tag === 'select' && e['data-facet'] === 'kind');
  assert.ok(sel, 'the facet is a select in the filter bar');
  sel.value = 'gear'; sel.fire('change');
  assert.deepEqual(ids(), [1], 'facet: gear only');
  g.setFacet('kind', 'other');
  assert.deepEqual(ids(), [2, 3]);
  assert.equal(sel.value, 'other', 'setFacet moves the select too');
  g.setFacet('kind', '');
  const search = all(g.el).find(e => e.type === 'search');
  search.value = 'selket'; search.fire('input');
  await new Promise(r => setTimeout(r, 120));
  assert.deepEqual(ids(), [3], 'extra search words find the gem by its boss name');
  search.value = ''; search.fire('input');
  await new Promise(r => setTimeout(r, 120));
  g.setSubset([3, 4], new Map());
  assert.deepEqual(ids(), [3, 4], 'setSubset swaps the shown set');
  const count = all(g.el).find(e => e.class === 'gw-pk-count');
  assert.match(count.textContent, /of 2 items/, 'the count is of the subset, not the whole catalogue');
  g.setSubset(null);
  assert.equal(ids().length, 4, 'no subset = every entry');
  console.log('item grid facets: all passed');
})().catch(e => { console.error(e); process.exit(1); });
