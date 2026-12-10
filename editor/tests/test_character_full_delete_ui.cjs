// test_character_full_delete_ui.cjs - NODELETE (the admin, 26 Nov): "Delete permanently" for ONE deleted character on the
// Character page (static/modules/character.js charFullDelete(), restoreCharFull(), loadFullDeletes(), daysAgo()).
//   node tests/test_character_full_delete_ui.cjs
// No browser, no server: the module runs in a vm sandbox; GW.confirm / GW.alert and the API are stubs that record what
// the page shows and sends.
const fs = require('fs'), vm = require('vm'), path = require('path'), assert = require('node:assert/strict');
let component;
const h = (tag, props, ...kids) => Object.assign({ tag, children: kids.flat(Infinity).filter(x => x != null), append(...x) { this.children.push(...x); },
  remove() { this._removed = true; }, classList: { toggle() {}, add() {} }, dataset: {} }, props || {});
const dialogs = [], alerts = [];
let onConfirm = () => true;
const GW = {
  h, module: (n, p) => { component = p; }, clear: n => { n.children = []; return n; },
  confirm: async o => { dialogs.push(o); return onConfirm(o, dialogs.length); },
  alert: async (m, t) => { alerts.push({ m, t }); return true; },
  status: () => {},
  writeError: async e => { alerts.push({ m: 'ERROR ' + e.message, e }); },
};
vm.runInNewContext(fs.readFileSync(path.join(__dirname, '../static/modules/character.js'), 'utf8'), { window: { GW }, console });
assert.ok(component && typeof component.charFullDelete === 'function', 'character.js has charFullDelete');

const walk = (n, f) => { if (!n || typeof n !== 'object') return; f(n); (n.children || []).forEach(k => walk(k, f)); };
const find = (n, pred) => { let hit = null; walk(n, x => { if (!hit && pred(x)) hit = x; }); return hit; };
const text = n => { const out = []; walk(n, x => (x.children || []).forEach(k => { if (typeof k === 'string') out.push(k); })); return out.join(''); };

function page(api) {
  const calls = [];
  const p = Object.assign({}, component, {
    ctx: { api: async (pth, body) => { calls.push({ path: pth, body: body === undefined ? undefined : JSON.parse(JSON.stringify(body)) }); return api(pth, body, calls); } },
    done: () => {}, afterAccount: () => {}, fullBox: null,
  });
  return { p, calls };
}
const ACC = { id: 7, username: 'player7', characters: [{ id: 21, name: 'Oldie', state: 'deleted', level: 40, class: 'Mage' },
                                                       { id: 22, name: 'Newbie', state: 'active', level: 3, class: 'Warrior' }] };
const PLAN = { can_delete: true, blockers: [], total_rows: 19, character: { id: 21, name: 'Oldie', level: 40, class: 'Mage', deleted_days: 45 },
  account: { id: 7, username: 'player7' }, tables: [{ table: 'public.character_base', rows: 1, why: 'cascade' }, { table: 'public.character_items', rows: 18, why: 'cascade' }],
  set_null: [{ table: 'public.pet_operation_audit', column: 'user_id', rows: 2 }] };
const reset = () => { dialogs.length = 0; alerts.length = 0; };

(async () => {
  assert.equal(component.daysAgo(0), 'today');
  assert.equal(component.daysAgo(1), '1 day ago');
  assert.equal(component.daysAgo(45), '45 days ago');

  // 1. the confirm names what goes (character, level, class, age, rows), what is only unlinked and what stays; typed name posted
  reset();
  onConfirm = o => { find(o.el, x => x.tag === 'input').value = 'Oldie'; return true; };
  let { p, calls } = page(pth => pth.endsWith('/full-delete-plan') ? PLAN : { note: 'gone', backup: 'b.json' });
  await p.charFullDelete(ACC, ACC.characters[0]);
  assert.equal(dialogs.length, 1);
  assert.match(dialogs[0].title, /Delete Oldie permanently\?/);
  assert.equal(dialogs[0].danger, true);
  const t = text(dialogs[0].el);
  assert.match(t, /Removed now: deleted character Oldie \(Lv 40 Mage, deleted 45 days ago\) of account player7, with 19 rows in 2 tables/);
  assert.match(t, /Kept with the link to Oldie cleared .*pet_operation_audit 2 rows/);
  assert.match(t, /Not removed: account player7 and its other characters \(Newbie\)/);
  assert.match(t, /A backup of every row is written first/);
  assert.match(t, /Type +to confirm:/);
  assert.equal(text(find(dialogs[0].el, x => x.tag === 'b')), 'Oldie', 'the name to type is shown in bold');
  assert.deepEqual(calls.map(c => c.path), ['lifecycle/21/full-delete-plan', 'lifecycle/21/full-delete']);
  assert.deepEqual(calls[1].body, { confirm: 'Oldie' }, 'the typed name is posted');
  assert.equal(alerts[0].t, 'Character deleted permanently');

  // 2. cancel: nothing posted
  reset();
  onConfirm = () => false;
  ({ p, calls } = page(() => PLAN));
  await p.charFullDelete(ACC, ACC.characters[0]);
  assert.deepEqual(calls.map(c => c.path), ['lifecycle/21/full-delete-plan'], 'cancel posts nothing');

  // 3. blocked plan: the reasons are shown, nothing posted
  reset();
  onConfirm = () => true;
  ({ p, calls } = page(() => Object.assign({}, PLAN, { can_delete: false, blockers: ['account player7 is logged in: log it out first.'] })));
  await p.charFullDelete(ACC, ACC.characters[0]);
  assert.match(text(dialogs[0].el), /cannot be deleted permanently:account player7 is logged in/);
  assert.equal(calls.length, 1, 'a blocked delete posts nothing');

  // 4. Deleted completely lists a character backup with its own Restore (disabled when its account is gone)
  reset();
  const box = h('details', null, h('summary', null, 'Deleted completely'));
  ({ p, calls } = page(() => ({ writable: true, backups: [
    { kind: 'character-full-delete', file: 'c.json', character_id: 21, character_name: 'Oldie', account_id: 7, username: 'player7',
      created: '2026-11-26T09:16:10', rows: 19, restored: false, account_exists: true },
    { kind: 'character-full-delete', file: 'd.json', character_id: 31, character_name: 'Lost', account_id: 9, username: 'gone9',
      created: '2026-11-26T09:16:10', rows: 5, restored: false, account_exists: false },
    { kind: 'account-full-delete', file: 'a.json', account_id: 3, username: 'tester', characters: [{ name: 'tester' }],
      created: '2026-11-26T09:16:16', rows: 483, restored: true }] })));
  await p.loadFullDeletes(box);
  const lines = box.children.filter(x => x.tag === 'div');
  assert.equal(lines.length, 3);
  assert.match(text(lines[0]), /character +#21 of player7 #7/);
  assert.match(text(lines[0]), /Oldie/);
  const btn = find(lines[0], x => x.tag === 'button');
  assert.equal(btn.disabled, null, 'restorable while its account exists');
  assert.equal(find(lines[1], x => x.tag === 'button').disabled, true, 'account gone: restore the account first');
  assert.match(text(lines[2]), /tester/);

  // 5. Restore of a character backup posts the file
  reset();
  onConfirm = () => true;
  ({ p, calls } = page(() => ({ note: 'back', rows: 19 })));
  p.loadFullDeletes = () => {};
  await p.restoreCharFull({ file: 'c.json', character_name: 'Oldie', username: 'player7', rows: 19 }, box);
  assert.match(dialogs[0].title, /Restore Oldie\?/);
  assert.match(dialogs[0].message, /still deleted/);
  assert.deepEqual(calls[0], { path: 'full-deletes/restore', body: { file: 'c.json' } });

  console.log('PASS Delete permanently: the confirm names the character, its rows, the cleared links and what stays; the typed name is posted; cancel and a blocked plan post nothing; Deleted completely lists character backups with Restore; Restore posts the file.');
})().catch(e => { console.error('FAIL', e); process.exit(1); });
