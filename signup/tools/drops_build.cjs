// Runs the editor's drop browser (editor/static/modules/drops.js, GW.dropsBuild) on an index JSON, so the public
// drop list uses exactly the editor's per-kill odds. Usage: node drops_build.cjs <drops.js> < index.json > drops.json
"use strict";
const fs = require("fs"), vm = require("vm");
const GW = { h: () => ({}), module() {} };
vm.runInNewContext(fs.readFileSync(process.argv[2], "utf8"), { window: { GW } });
if (typeof GW.dropsBuild !== "function") { console.error("drops.js has no GW.dropsBuild (editor too old)"); process.exit(2); }
const D = JSON.parse(fs.readFileSync(0, "utf8"));
process.stdout.write(JSON.stringify(GW.dropsBuild(D)));
