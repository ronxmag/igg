// test_character_restore_name_ui.cjs - CHARNAMES (the admin, 25 Nov): the Character page asks for a new name when a deleted
// character's name was taken by an active character while it was deleted (static/modules/character.js lifecycle(),
// swapChar(), restoreFull(), askNewNames(), restoreCall()).
//   node tests/test_character_restore_name_ui.cjs
// No browser, no server: the module runs in a vm sandbox; GW.confirm / GW.alert and the API are stubs that record what
// the page shows and sends.
const fs = require('fs'), vm = require('vm'), path = require('path'), assert = require('node:assert/strict');
let component;
const h = (tag, props, ...kids) => Object.assign({ tag, children: kids.flat(Infinity).filter(x => x != null), append(...x) { this.children.push(...x); },
  classList: { toggle() {}, add() {} }, dataset: {} }, props || {});
const dialogs = [], alerts = [], statuses = [];
let onConfirm = () => true;
const GW = {
  h, module: (n, p) => { component = p; }, clear: n => { n.children = []; return n; },
  confirm: async o => { dialogs.push(o); return onConfirm(o, dialogs.length); },
  alert: async (m, t) => { alerts.push({ m, t }); return true; },
  status: (m, k) => statuses.push({ m, k }),
  writeError: async e => { alerts.push({ m: 'ERROR ' + e.message, e }); },
};
vm.runInNewContext(fs.readFileSync(path.join(__dirname, '../static/modules/character.js'), 'utf8'), { window: { GW }, console });
assert.ok(component && typeof component.askNewNames === 'function', 'character.js has askNewNames');

const walk = (n, f) => { if (!n || typeof n !== 'object') return; f(n); (n.children || []).forEach(k => walk(k, f)); };
const find = (n, pred) => { let hit = null; walk(n, x => { if (!hit && pred(x)) hit = x; }); return hit; };
const text = n => { const out = []; walk(n, x => (x.children || []).forEach(k => { if (typeof k === 'string') out.push(k); })); return out.join(''); };

function page(api) {
  const calls = [];
  const p = Object.assign({}, component, {
    ctx: { api: async (pth, body) => { calls.push({ path: pth, body: body === undefined ? undefined : JSON.parse(JSON.stringify(body)) }); return api(pth, body, calls); } },
    done: () => {}, afterAccount: () => {}, loadFullDeletes: () => {},
  });
  return { p, calls };
}
const RULES = { rule: '4-8 ASCII letters, digits, _ - . or inner spaces (the game\'s create screen)', min: 4, max: 8 };
const TAKEN = Object.assign({ id: 2, name: 'Bravox', taken_by: { id: 3, name: 'bravox' }, suggestion: 'Bravox3' }, RULES);
const reset = () => { dialogs.length = 0; alerts.length = 0; statuses.length = 0; };

(async () => {
  // 1. name taken -> prompt; "Append a number" fills the suggestion; restore is posted with new_name
  reset();
  onConfirm = o => { const b = find(o.el, x => x.tag === 'button' && /Append a number/.test(text(x))); b.onclick(); return true; };
  let { p, calls } = page(pth => pth.endsWith('/name-check') ? TAKEN : { renamed: { id: 2, from: 'Bravox', to: 'Bravox3' } });
  await p.lifecycle({ id: 2, name: 'Bravox' }, 'restore');
  assert.equal(dialogs.length, 1, 'one dialog: the new-name prompt (no extra plain confirm)');
  const d = dialogs[0];
  assert.match(d.title, /New name for Bravox/);
  assert.match(text(d.el), /is now the name of active character #3 bravox/, 'says who has the name');
  assert.match(text(d.el), /Enter a new name or append a number/);
  assert.match(text(d.el), /4-8 ASCII letters/, 'shows the create-screen rule');
  const inp = find(d.el, x => x.tag === 'input');
  assert.equal(inp.maxlength, 8, 'input takes at most 8 characters');
  assert.equal(inp.value, 'Bravox3', 'suggestion is prefilled');
  assert.deepEqual(calls.map(c => c.path), ['lifecycle/2/name-check', 'lifecycle/2/restore']);
  assert.deepEqual(calls[1].body, { new_name: 'Bravox3' }, 'restore carries the new name');
  assert.ok(statuses.some(s => /restored as Bravox -> Bravox3/.test(s.m)), 'status names the rename');

  // 2. typed name: invalid first (too short) -> alert, prompt again; then a valid typed name is sent
  reset();
  onConfirm = (o, n) => { const i = find(o.el, x => x.tag === 'input'); i.value = n === 1 ? 'Rb' : '  Robbie '; return true; };
  ({ p, calls } = page(pth => pth.endsWith('/name-check') ? TAKEN : {}));
  await p.lifecycle({ id: 2, name: 'Bravox' }, 'restore');
  assert.equal(dialogs.length, 2, 'prompt shown again after a bad name');
  assert.match(alerts[0].m, /Bravox: a new name is 4-8/, 'bad name explained');
  assert.deepEqual(calls[1].body, { new_name: 'Robbie' }, 'typed name is trimmed and sent');

  // 3. cancel the prompt: nothing posted
  reset();
  onConfirm = () => false;
  ({ p, calls } = page(() => TAKEN));
  await p.lifecycle({ id: 2, name: 'Bravox' }, 'restore');
  assert.deepEqual(calls.map(c => c.path), ['lifecycle/2/name-check'], 'cancel posts nothing');

  // 4. name free: the plain Restore confirm, no new_name
  reset();
  onConfirm = () => true;
  ({ p, calls } = page(pth => pth.endsWith('/name-check') ? Object.assign({ id: 5, name: 'Freeman', taken_by: null, suggestion: null }, RULES) : {}));
  await p.lifecycle({ id: 5, name: 'Freeman' }, 'restore');
  assert.equal(dialogs.length, 1);
  assert.match(dialogs[0].title, /Restore Freeman/);
  assert.deepEqual(calls[1].body, {}, 'no new name when the old one is free');

  // 5. race: the check said free, the POST says 409 name_taken -> prompt, post again with the new name
  reset();
  onConfirm = (o) => { const b = find(o.el || {}, x => x.tag === 'button' && /Append a number/.test(text(x))); if (b) b.onclick(); return true; };
  let posts = 0;
  ({ p, calls } = page(pth => {
    if (pth.endsWith('/name-check')) return Object.assign({ id: 2, name: 'Bravox', taken_by: null, suggestion: null }, RULES);
    if (++posts === 1) { const e = new Error('taken meanwhile'); e.status = 409; e.data = { name_taken: Object.assign({ characters: [TAKEN] }, RULES) }; throw e; }
    return {};
  }));
  await p.lifecycle({ id: 2, name: 'Bravox' }, 'restore');
  assert.deepEqual(calls.map(c => c.path), ['lifecycle/2/name-check', 'lifecycle/2/restore', 'lifecycle/2/restore']);
  assert.deepEqual(calls[2].body, { new_name: 'Bravox3' }, 'second post carries the new name');

  // 6. swap: name-check asks with swap=1, and the swap post keeps the typed confirmation plus the new name
  reset();
  onConfirm = (o, n) => {
    if (n === 1) { find(o.el, x => x.tag === 'input').value = 'Mage'; return true; }
    find(o.el, x => x.tag === 'button' && /Append a number/.test(text(x))).onclick(); return true;
  };
  ({ p, calls } = page(pth => pth.includes('/name-check') ? TAKEN : {}));
  await p.swapChar({ id: 2, name: 'Bravox' }, [{ id: 6, name: 'Mage' }]);
  assert.equal(calls[0].path, 'lifecycle/2/name-check?swap=1&with=6'); // MULTICHAR: the typed active character
  assert.deepEqual(calls[1], { path: 'lifecycle/2/swap', body: { confirm: 'Mage', new_name: 'Bravox3' } });

  // 7. completely deleted account: one prompt for every taken name; names map posted with the file
  reset();
  const two = Object.assign({ characters: [TAKEN, { id: 9, name: 'Alphaxy', taken_by: { id: 1, name: 'Alphaxy' }, suggestion: 'Alphaxy2' }] }, RULES);
  onConfirm = o => { find(o.el, x => x.tag === 'input' && /Alphaxy/.test(x['aria-label'])).value = 'Vps9'; return true; };
  ({ p, calls } = page(pth => pth.startsWith('full-deletes/name-check') ? two : { note: 'back', renamed: [] }));
  await p.restoreFull({ file: 'f a.json', username: 'gone1', characters: [], rows: 3 }, {});
  assert.equal(calls[0].path, 'full-deletes/name-check?file=f%20a.json');
  assert.equal(dialogs.length, 1, 'one dialog for both characters');
  assert.match(dialogs[0].title, /New name for Bravox, Alphaxy/);
  assert.deepEqual(calls[1], { path: 'full-deletes/restore', body: { file: 'f a.json', names: { 2: 'Bravox3', 9: 'Vps9' } } });

  // 8. the same new name twice is caught on the page
  reset();
  onConfirm = (o, n) => { if (n === 1) walk(o.el, x => { if (x.tag === 'input') x.value = 'Same1'; }); else if (n === 2) return false; return true; };
  ({ p, calls } = page(() => two));
  await p.restoreFull({ file: 'f.json', username: 'gone1', characters: [], rows: 3 }, {});
  assert.match(alerts[0].m, /Same1 is chosen twice/);
  assert.equal(calls.length, 1, 'nothing posted');

  // 9. SOFTDEL-NAMES: Restore of a soft-deleted account: name-check, prompt, names map posted; a free name -> plain confirm
  reset();
  onConfirm = o => { const b = find(o.el, x => x.tag === 'button' && /Append a number/.test(text(x))); if (b) b.onclick(); return true; };
  ({ p, calls } = page(pth => pth.endsWith('/restore/name-check') ? Object.assign({ characters: [TAKEN] }, RULES)
    : { note: 'Account gone1 is back. Renamed because their old names are taken: Bravox -> Bravox3.', renamed: [{ id: 2, from: 'Bravox', to: 'Bravox3' }] }));
  await p.restoreAccount({ id: 4, username: 'gone1' });
  assert.deepEqual(calls.map(c => c.path), ['account/4/restore/name-check', 'account/4/restore']);
  assert.equal(dialogs.length, 1, 'only the new-name prompt');
  assert.match(dialogs[0].title, /New name for Bravox/);
  assert.deepEqual(calls[1].body, { names: { 2: 'Bravox3' } }, 'account restore posts the names map');
  reset();
  onConfirm = () => true;
  let tries = 0;
  ({ p, calls } = page(pth => {
    if (pth.endsWith('/name-check')) return Object.assign({ characters: [] }, RULES);
    if (++tries === 1) { const e = new Error('taken meanwhile'); e.status = 409; e.data = { name_taken: Object.assign({ characters: [TAKEN] }, RULES) }; throw e; }
    return { note: 'back' };
  }));
  await p.restoreAccount({ id: 4, username: 'gone1' });
  assert.match(dialogs[0].title, /Restore gone1/, 'free names: the plain confirm');
  assert.deepEqual(calls.map(c => c.body), [undefined, { names: {} }, { names: { 2: 'Bravox3' } }], 'a 409 race re-prompts and posts the names map');

  console.log('PASS restore name prompt: taken name -> new-name dialog (suggestion via Append a number, typed names checked 4-8), cancel posts nothing, free name keeps the plain confirm, a 409 race re-prompts, swap, full-delete restore and soft-deleted account restore send the chosen names.');
})().catch(e => { console.error('FAIL', e); process.exit(1); });
