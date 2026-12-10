// IG3: World bosses section - live states from the running server, Respawn now / Reset timer buttons. Headless.
const fs = require('fs'), vm = require('vm'), assert = require('node:assert/strict'), path = require('path');
const src = fs.readFileSync(path.join(__dirname, '../static/modules/world.js'), 'utf8');
assert.ok(/bosses\/live/.test(src), 'asks the running server for live boss state');
assert.ok(/bosses\/control/.test(src), 'has the GM control route');
assert.ok(/Respawn now/.test(src) && /Reset timer/.test(src), 'both buttons');
assert.ok(/Never appears: the map has no spawn point for it/.test(src), 'says when a boss has no spawn point');
assert.ok(/Fighting players/.test(src) && /Retire anyway/.test(src), 'fighting boss needs a second confirm');
assert.ok(/bossTimer = null/.test(src) && /t.isConnected/.test(src), 'countdown stops when the section is left');
// IG3A (the admin 25 Nov: "GM command only"): the page never tells anyone that players can use /bosses.
assert.ok(!/Players can type \/bosses/.test(src) && /GMs can type \/bosses/.test(src), '/bosses is described as GM only');
// IG3B (the admin 25 Nov: "keep the bonus's original end time"): the buttons never say they end or move the area bonus.
assert.ok(!/ends now, as when the boss returns/.test(src) && !/area bonus runs to the new time/.test(src), 'no bonus-moving wording');
assert.ok(/keeps its original end/.test(src) && /bonusUntil/.test(src), 'says the area bonus keeps its original end');
const m = src.match(/const waitText = (ms => \{[^\n]*\});/);
assert.ok(m, 'waitText helper');
const waitText = vm.runInNewContext('(' + m[1] + ')');
assert.equal(waitText(30000), 'under a minute');
assert.equal(waitText(5 * 60000), '5 min');
assert.equal(waitText(190 * 60000), '3 h 10 min');
assert.ok(/\(lb && lb.intervalSeconds\) \|\| \(b.respawn_setting_minutes/.test(src), 'Respawn column uses the server interval, then the Server rates setting');
assert.ok(/b.note \? h\("div"/.test(src) && /Server rates: " \+ waitText/.test(src), 'per-boss notes and the respawn setting are shown');
console.log('PASS world bosses UI: live states, both GM buttons, no-spawn wording, fighting confirm, wait text.');
