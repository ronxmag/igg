/* shell.js - the reborn editor shell: top bar (database, read-only / LIVE, game server, live-edit capabilities,
   character), the sidebar of game systems (one per module, MODULES.md), Home, the Library,
   and the router that loads static/modules/<name>.js on demand.
   Routes: #/home, #/library[/<type>], #/<module>[/<character id>][/more...]. Old links: #rates, #reborn=<id>. */
(function () {
  "use strict";
  const GW = window.GW, h = GW.h, $ = GW.$;
  const S = GW.state;
  let current = null;            // {name, def}
  let modsInfo = {};             // name -> describe() from /api/m
  let REDIRECTS = {};            // old route -> new route (common.NAV_REDIRECTS)
  const LIB_TYPES = [["item", "Items"], ["skill", "Skills"], ["talent", "Talents"], ["petskill", "Pet skills"], ["pet", "Pets"],
    ["status", "Buffs & statuses"], ["appendattr", "Append attributes"], ["holystone", "Holy stones"], ["suit", "Holy suits"],
    ["title", "Titles"], ["quest", "Quests"], ["monster", "Monsters"], ["npc", "NPCs"], ["map", "Maps"], ["zodiac_kind", "Zodiac skills"],
    ["zodiac_sign", "Zodiac signs"], ["ride", "Mount rides"], ["guild_building", "Guild buildings"], ["altar", "Guild altars"],
    ["quality", "Qualities"], ["grade", "Grades"], ["aptitude", "Pet aptitudes"], ["currency", "Currencies"], ["stattype", "Stat types"]];

  // ------------------------------------------------------------ top bar
  function badge(id, text, cls, help) {
    const el = document.getElementById(id);
    el.textContent = text; el.className = "gw-badge " + (cls || ""); el.dataset.help = help || "";
  }
  async function loadStatus() {
    let st;
    try { st = await GW.api("/api/m/status"); }
    catch (e) { badge("gw-db", "editor not answering", "bad", e.message); return; }
    S.status = st;
    const rb = st.reborn || {};
    badge("gw-db", "DB " + (rb.database || "?"), rb.available ? "" : "bad",
      "PostgreSQL database this editor reads and writes: " + (rb.database || "?") + (rb.available ? " (" + GW.fmt(rb.characters) + " characters, " + GW.fmt(rb.templates) + " item templates, PostgreSQL " + rb.version + ")." : ". " + (rb.note || "")) +
      "\nThe live game uses 'godswar'; any other name is a copy.");
    if (!rb.available) badge("gw-mode", "NOT CONNECTED", "bad", rb.note || "");
    else if (rb.live && rb.writable) badge("gw-mode", "LIVE - WRITES ON", "bad", "Every save changes the real server's database. A backup was taken when the editor started. The character you edit must be logged out.");
    else if (rb.writable) badge("gw-mode", "COPY - writable", "ok", "This is a copy of the database: saving is allowed and does not touch the live game.");
    else badge("gw-mode", "READ-ONLY", "dim", "You can look at everything; saving is switched off. " + (rb.note || "") + "\nTo edit the live server, open the editor with OPEN-EDITOR.command and choose Edit.");
    const lb = $("#gw-livebanner");
    if (rb.live && rb.writable) { lb.textContent = "LIVE DATABASE " + rb.database + " - saving changes the real game. The character you edit must be logged out."; lb.classList.remove("hidden"); }
    else lb.classList.add("hidden");
    const sv = st.server || {};
    const svText = { ready: "Server: running", "not ready": "Server: starting / not ready", down: "Server: not answering", "no port": "Game server not connected", unknown: "Game server: unknown" }[sv.state] || "Server: " + sv.state;
    badge("gw-server", svText + (sv.service && sv.service !== "active" ? " (" + sv.service + ")" : ""), sv.state === "ready" ? "ok" : sv.state === "no port" ? "dim" : "warn",
      "The game server that uses this database" + (sv.port ? " (management port 127.0.0.1:" + sv.port + ")" : "") + ": " +
      (typeof sv.detail === "string" ? sv.detail : JSON.stringify(sv.detail || "")).slice(0, 300) +
      "\nThe editor works while the server runs; only the character you edit must be logged out.");
    const caps = st.capabilities || {};
    const ops = st.live_operations || [];
    if (caps.available) badge("gw-caps", "Live edits: " + ops.length, "ok", "The game server can apply these edits to a logged-in character right away:\n" + ops.join(", ") +
      "\nEverything else still needs the character logged out.");
    else badge("gw-caps", "Live edits: none", "dim", "The game server does not offer live edits yet" + (caps.error ? " (" + caps.error + ")" : "") +
      ".\nSo: log the character out (back to the login screen) before you edit it. Other players can keep playing.");
  }

  // ------------------------------------------------------------ character chooser
  async function chooseCharacter() {
    let rows;
    try { rows = await GW.api("/api/m/characters"); } catch (e) { GW.alert(e.message); return; }
    const q = h("input", { class: "gw-pk-search", type: "search", placeholder: "search name, account or id", "aria-label": "Search characters" });
    const list = h("div", { class: "gw-cp-list", role: "listbox", "aria-label": "Characters" });
    const draw = () => {
      const t = q.value.toLowerCase();
      GW.clear(list);
      let acct = null;
      for (const r of rows) {
        if (t && !(r.name + " " + r.username + " " + r.id).toLowerCase().includes(t)) continue;
        if (r.username !== acct) { acct = r.username; list.append(h("div", { class: "gw-cp-acct" }, "account " + r.username)); }
        list.append(h("button", { class: "gw-cp-row" + (String(r.id) === String(S.cid) ? " on" : ""), type: "button", role: "option",
          onclick: () => { m.close(); selectCharacter(r.id, r); } },
          h("span", { class: "gw-dot " + (r.online ? "on" : "off"), "data-help": r.online ? "online" : "offline" }),
          h("span", { class: "nm" }, r.name), h("span", { class: "sub" }, "Lv " + r.level + " " + r.class + " · " + r.camp_name + " · " + r.map_name + " · #" + r.id)));
      }
      if (!list.children.length) list.append(h("div", { class: "gw-dim" }, "No character matches."));
    };
    q.addEventListener("input", draw);
    q.addEventListener("keydown", e => { if (e.key === "Enter") { const b = list.querySelector(".gw-cp-row"); if (b) b.click(); } });
    draw();
    const m = GW.modal(h("div", null, q, list), { title: "Choose a character" });
  }
  function drawCharButton() {
    const host = $("#gw-charpick");
    GW.clear(host);
    const c = S.character;
    host.append(h("button", { class: "gw-cp-btn", type: "button", onclick: chooseCharacter, "data-help": "The character the character pages (Character, Inventory, Pets, Skills) edit. Click to choose another." },
      c ? h("span", { class: "gw-dot " + (c.online ? "on" : "off") }) : null,
      h("b", null, c ? c.name : "Choose a character"),
      c ? h("span", { class: "gw-cp-sub" }, "Lv " + c.level + " " + c.class + " #" + c.id) : null));
  }
  async function selectCharacter(cid, row) {
    S.cid = cid === null || cid === undefined ? null : Number(cid);
    if (S.cid !== null && !row) {
      try { const rows = await GW.api("/api/m/characters?q=" + encodeURIComponent(String(S.cid))); row = rows.find(r => r.id === S.cid) || null; } catch (e) { row = null; }
    }
    S.character = row || null;
    try { if (S.cid !== null) localStorage.setItem("gwedit.cid", String(S.cid)); } catch (e) { /* storage blocked: nothing lost but the memory */ }
    drawCharButton();
    GW.emit("character", S.character);
    const r = parseRoute();
    const info = modsInfo[r.page];
    // keep the rest of the address (a tab such as /position) when the character stays the same (review: deep links lost it)
    if (info && info.needs_character) {
      const keep = String(r.rest[0]) === String(S.cid) && r.rest.length > 1 ? "/" + r.rest.slice(1).join("/") : "";
      const want = "#/" + r.page + "/" + S.cid + keep;
      if (location.hash.split("?")[0] !== want) location.hash = want;
    }
  }
  GW.selectCharacter = selectCharacter;
  // the online banner of a page re-checks every 15 s: keep the top-bar dot in step with it
  GW.on("online", e => {
    if (S.character && e && e.cid === S.cid && e.state && S.character.online !== !!e.state.online) { S.character.online = !!e.state.online; drawCharButton(); }
  });

  // ------------------------------------------------------------ sidebar
  // helpOnly: the text is a hover note, not a second line (sub-pages stay one line tall)
  function navLink(href, icon, title, sub, subCls, key, helpOnly) {
    return h("a", { class: "gw-nav" + (helpOnly ? " gw-nav-link" : ""), href, "data-key": key, "data-help": sub || null },
      icon, h("span", { class: "gw-nav-t" }, title, sub && !helpOnly ? h("span", { class: "gw-nav-s " + (subCls || "") }, sub) : null));
  }
  function iconFor(info) {
    const i = info.icon || {};
    if (i.sprite !== undefined) return GW.icon(i.sprite);
    if (i.ui) return h("span", { class: "gw-sprite gw-" + i.ui });
    return GW.icon(null, { name: info.title });
  }
  async function loadModules() {
    let r;
    try { r = await GW.api("/api/m"); } catch (e) { GW.status("module list: " + e.message, "err"); r = { modules: [], load_errors: {} }; }
    S.modules = r.modules;
    S.nav = r.nav || null;
    S.tabs = r.tabs || {};
    S.readonly = new Set(r.readonly || []);
    modsInfo = {};
    for (const m of r.modules) { modsInfo[m.name] = m; GW.stageable[m.name] = !!m.stageable; }
    const side = $("#gw-side");
    GW.clear(side);
    REDIRECTS = r.redirects || {};
    side.append(navLink("#/home", h("span", { class: "gw-sprite gw-camp-athens", style: "transform:scale(.8)" }), "Home", "what you can edit", "", "home"));
    let open = {};
    try { open = JSON.parse(localStorage.getItem("gw-nav-open") || "{}") || {}; } catch (e) { open = {}; }
    const tree = r.nav || [{ key: "other", title: "Game systems", items: r.modules.filter(m => m.group !== "library").map(m => ({ kind: "module", name: m.name })) }];
    for (const g of tree) {
      const list = h("div", { class: "gw-nav-list", id: "gw-nav-" + g.key });
      const head = h("button", { class: "gw-nav-group", type: "button", "data-group": g.key, "data-help": g.help || null, "aria-expanded": "false", "aria-controls": "gw-nav-" + g.key },
        h("span", { class: "gw-nav-caret" }, "▸"), h("span", null, g.title));
      const box = h("div", { class: "gw-nav-g", "data-group": g.key }, head, list);
      head.onclick = () => { setGroupOpen(box, !box.classList.contains("open")); saveOpen(); };
      for (const it of g.items) {
        if (it.kind === "heading") list.append(h("div", { class: "gw-nav-sub" }, it.title));
        else if (it.kind === "link") {                 // a section of another page: that page's icon, same size as every entry
          const host = modsInfo[it.key.split("/")[0]];
          list.append(navLink(it.href, host ? iconFor(host) : GW.icon(null, { name: it.title }), it.title, it.help, "help", it.key, true));
        }
        else if (it.kind === "tabs") {
          const first = modsInfo[it.modules[0]];
          const a = navLink("#/" + it.modules[0], first ? iconFor(first) : GW.icon(null, { name: it.title }), it.title, it.help, "help", it.modules[0], true);
          a.dataset.keys = it.modules.join(" ");
          list.append(a);
        }
        else if (it.kind === "error") list.append(navLink("#/" + it.name, GW.icon(null, { name: it.name }), it.name, "failed to load: " + (r.load_errors || {})[it.name], "error", it.name));
        else {
          const m = modsInfo[it.name];
          if (m) list.append(navLink("#/" + m.name, iconFor(m), m.title, m.status === "ready" ? "" : m.status, m.status === "ready" ? "" : "coming", m.name));
        }
      }
      setGroupOpen(box, !!open[g.key]);
      side.append(box);
    }
  }
  function setGroupOpen(box, on) {
    box.classList.toggle("open", on);
    const b = box.querySelector(".gw-nav-group");
    if (b) { b.setAttribute("aria-expanded", on ? "true" : "false"); b.firstChild.textContent = on ? "▾" : "▸"; }
  }
  function saveOpen() {
    const o = {};
    for (const b of GW.$$(".gw-nav-g")) if (b.classList.contains("open")) o[b.dataset.group] = 1;
    try { localStorage.setItem("gw-nav-open", JSON.stringify(o)); } catch (e) { /* private window: not remembered */ }
  }
  // ------------------------------------------------------------ "Next save" (staged changes, P1)
  function drawSaveMode(info) {
    const box = $("#gw-savemode");
    if (!box) return;
    GW.clear(box);
    const rr = parseRoute(), here = rr.page + (rr.rest[0] ? "/" + rr.rest[0] : "");
    box.hidden = !(info && info.stageable) || (S.readonly && (S.readonly.has(here) || (!rr.rest[0] && S.readonly.has(rr.page))));
    if (box.hidden) return;
    const m = GW.saveMode;
    const sel = h("select", { "aria-label": "What the next save does", "data-help": GW.helpText ? GW.helpText({ title: "Next save",
      text: "Apply now changes the game as usual. The other choices keep the save back: find it under Server > Staged changes.",
      facts: ["Draft: kept until you apply it", "At a date: applied by the editor at that time (AEST)", "Queue: applied with the next release, when nobody is online", "Goes back to Apply now after one kept-back save"] }) : null },
      [["now", "now"], ["draft", "as a draft"], ["at", "at a set time"], ["queue", "with the next release"]]
        .map(([v, t]) => h("option", { value: v, selected: m.when === v ? "" : null }, t)));
    const when = h("input", { type: "datetime-local", "aria-label": "Date and time (your computer's time)", hidden: m.when !== "at" ? "" : null });
    if (m.at) { const d = new Date(m.at); when.value = new Date(d.getTime() - d.getTimezoneOffset() * 60000).toISOString().slice(0, 16); }
    const apply = () => {
      const v = sel.value;
      when.hidden = v !== "at";
      GW.saveMode = { when: v, at: v === "at" && when.value ? new Date(when.value).toISOString() : null };
      box.classList.toggle("armed", v !== "now");
      if (v === "at" && !when.value) GW.status("Choose the date and time for the next save.", "warn");
    };
    sel.onchange = apply; when.onchange = apply;
    box.classList.toggle("armed", m.when !== "now");
    box.append(h("label", { class: "gw-savemode-l", "data-help": "What the Save button on this page does. Kept-back saves wait under Server › Staged changes." }, "When to save:"), sel, when);
  }
  GW.on("savemode", () => { const r = parseRoute(); drawSaveMode(modsInfo[r.page]); refreshStaged(); });
  // top-bar count of kept-back saves; red when one could not be applied (a dated change that did not happen)
  async function refreshStaged() {
    const a = $("#gw-staged");
    if (!a || !modsInfo.staged) return;
    let s;
    try { s = await GW.api("/api/m/staged/summary"); } catch (e) { return; }
    a.hidden = !(s.waiting || s.problems);
    a.textContent = [s.waiting ? s.waiting + " change" + (s.waiting === 1 ? "" : "s") + " kept back" : null,
      s.problems ? s.problems + " not applied" : null].filter(Boolean).join(" · ");
    a.classList.toggle("gw-staged-bad", !!s.problems);
  }

  // The most specific sidebar entry wins: "world/gm" over "world"; the group holding it opens.
  function markNav(page, rest) {
    const sub = rest && rest[0] ? page + "/" + rest[0] : null;
    const links = GW.$$(".gw-nav");
    const hit = sub && links.some(a => a.dataset.key === sub) ? sub : page;
    for (const a of links) {
      const on = a.dataset.key === hit || (a.dataset.keys || "").split(" ").includes(hit);
      a.classList.toggle("on", on);
      if (on) { const box = a.closest(".gw-nav-g"); if (box && !box.classList.contains("open")) setGroupOpen(box, true); }
    }
  }

  // ------------------------------------------------------------ router
  function parseRoute() {
    let hs = location.hash || "";
    if (/^#rates/.test(hs)) hs = "#/rates";
    const legacy = hs.match(/^#reborn=(\d+)/);
    if (legacy) hs = "#/character/" + legacy[1];
    const parts = hs.replace(/^#\/?/, "").split("?")[0].split("/").filter(Boolean).map(decodeURIComponent);
    const params = new URLSearchParams(hs.split("?")[1] || "");
    // a page merged into another keeps its old link (common.NAV_REDIRECTS): longest matching prefix wins
    for (let n = parts.length; n > 0; n--) {
      const to = REDIRECTS[parts.slice(0, n).join("/")];
      if (to) {
        const q = hs.split("?")[1];
        history.replaceState(null, "", "#/" + to + (parts.length > n ? "/" + parts.slice(n).join("/") : "") + (q ? "?" + q : ""));
        return parseRoute();
      }
    }
    return { page: parts[0] || "home", rest: parts.slice(1), params };
  }
  function loadScript(src) {
    return new Promise((res, rej) => { const s = h("script", { src }); s.onload = res; s.onerror = () => rej(new Error("cannot load " + src)); document.body.append(s); });
  }
  function loadCss(href) { if (!document.querySelector(`link[href="${href}"]`)) document.head.append(h("link", { rel: "stylesheet", href })); }
  async function ensureModule(name) {
    if (GW.modules[name]) return GW.modules[name];
    const info = modsInfo[name];
    if (!info) throw new Error("no editor called " + name);
    if (info.css) loadCss(info.css + "?v=" + encodeURIComponent(S.status ? S.status.editor.started : ""));
    if (!info.js) throw new Error("the " + info.title + " editor has no page yet (static/modules/" + name + ".js)");
    await loadScript(info.js + "?v=" + encodeURIComponent(S.status ? S.status.editor.started : ""));
    if (!GW.modules[name]) throw new Error("static/modules/" + name + ".js did not call GW.module(\"" + name + "\", ...)");
    return GW.modules[name];
  }
  function pageHead(info, extra) {
    return h("div", { class: "gw-pagehead" }, h("h1", null, info.title),
      info.status !== "ready" ? h("span", { class: "gw-chip restart" }, info.status) : null,
      h("span", { class: "gw-dim" }, info.description || ""), extra || null);
  }
  async function route() {
    const r = parseRoute();
    const page = $("#gw-page");
    if (current && current.def && current.def.unmount) { try { current.def.unmount(); } catch (e) { console.error(e); } }
    current = null;
    GW.hideTip && GW.hideTip();
    GW.clear(page);
    markNav(r.page, r.rest);
    drawSaveMode(modsInfo[r.page]);
    refreshStaged();
    page.scrollTop = 0;
    if (r.page === "home") return home(page);
    if (r.page === "library") return library(page, r.rest[0] || "item");
    const info = modsInfo[r.page];
    if (!info) { page.append(h("div", { class: "gw-dim" }, "There is no page '" + r.page + "'. ", h("a", { href: "#/home" }, "Home"))); return; }
    // character pages: the character comes from the route, else the one chosen last
    let cid = null;
    if (info.needs_character) {
      cid = r.rest[0] && /^\d+$/.test(r.rest[0]) ? Number(r.rest[0]) : S.cid;
      if (cid !== null && cid !== S.cid) await selectCharacter(cid);
      if (cid === null) { page.append(pageHead(info), charPrompt(info)); return; }
      if (!r.rest[0]) { history.replaceState(null, "", "#/" + r.page + "/" + cid); }
    }
    const tabSet = Object.values(S.tabs || {}).find(t => t.modules.includes(r.page));
    page.append(pageHead(tabSet && tabSet.modules.length > 1 ? Object.assign({}, info, { title: tabSet.title }) : info));   // the sidebar's name on top
    if (tabSet && tabSet.modules.length > 1)        // pages that do one job together share a tab strip, under the heading
      page.append(h("nav", { class: "gw-pagetabs", "aria-label": tabSet.title },
        tabSet.modules.filter(m => modsInfo[m]).map(m => h("a", { class: "gw-tabx" + (m === r.page ? " on" : ""), href: "#/" + m + (cid !== null && modsInfo[m].needs_character ? "/" + cid : ""),
          "aria-current": m === r.page ? "page" : null }, modsInfo[m].title))));
    const body = h("div", { class: "gw-modpage gw-mod-" + r.page });
    page.append(body);
    try {
      const def = await ensureModule(r.page);
      current = { name: r.page, def };
      const ctx = { name: r.page, info, cid, character: S.character, route: info.needs_character ? r.rest.slice(1) : r.rest, params: r.params,
        api: (sub, b) => GW.api("/api/m/" + r.page + "/" + sub, b), navigate: sub => { location.hash = "#/" + r.page + (cid !== null ? "/" + cid : "") + (sub ? "/" + sub : ""); } };
      await def.mount(body, ctx);
    } catch (e) {
      body.append(h("div", { class: "tt-bad" }, e.message));
      console.error(e);
    }
  }
  function charPrompt(info) {
    const box = h("section", { class: "gw-frame-normalwindow gw-win", style: "max-width:760px" }, h("div", { class: "gw-wtitle" }, "Choose a character"),
      h("p", null, "The " + info.title + " page edits one character. Pick it here (or with the button in the top bar)."));
    const grid = h("div", { class: "gw-charlist" });
    box.append(grid);
    GW.api("/api/m/characters").then(rows => {
      for (const r of rows) grid.append(h("button", { class: "gw-cp-row", type: "button", onclick: () => selectCharacter(r.id, r) },
        h("span", { class: "gw-dot " + (r.online ? "on" : "off") }), h("span", { class: "nm" }, r.name), h("span", { class: "sub" }, "Lv " + r.level + " " + r.class + " · " + r.username)));
      if (!rows.length) grid.append(h("div", { class: "gw-dim" }, "This database has no characters."));
    }).catch(e => grid.append(h("div", { class: "tt-bad" }, e.message)));
    return box;
  }

  // ------------------------------------------------------------ Home
  function home(page) {
    page.append(h("div", { class: "gw-pagehead" }, h("h1", null, "GodsWar Editor"), h("span", { class: "gw-dim" }, "the reborn (2.51) server, seen through your Godswar Origin client")));
    // Home lists the pages in the sidebar's groups, so both say the same thing in the same order
    const sys = h("div", { class: "gw-sys" });
    const tile = m => h("a", { class: "gw-sys-tile", href: "#/" + m.name },
      GW.cell({ sprite: m.icon && m.icon.sprite, name: m.title }), h("b", null, m.title, m.status !== "ready" ? h("span", { class: "gw-chip restart", style: "margin-left:6px" }, m.status) : null),
      h("span", { class: "d" }, m.description));
    const shown = new Set();
    // one card per sidebar entry, under the sidebar's names (a tab group shows its pages; a section links to it)
    for (const g of S.nav || []) {
      const cards = [];
      for (const i of g.items) {
        if (i.kind === "module" && modsInfo[i.name]) { cards.push(tile(modsInfo[i.name])); shown.add(i.name); }
        else if (i.kind === "tabs") {                 // one card under the sidebar's name, its pages listed as tabs
          const first = modsInfo[i.modules[0]];
          i.modules.forEach(n => shown.add(n));
          cards.push(h("a", { class: "gw-sys-tile", href: "#/" + i.modules[0] }, GW.cell({ sprite: first && first.icon && first.icon.sprite, name: i.title }),
            h("b", null, i.title), h("span", { class: "d" }, (i.help || "") + " Tabs: " + i.modules.filter(n => modsInfo[n]).map(n => modsInfo[n].title).join(", ") + ".")));
        } else if (i.kind === "link") {
          const host = modsInfo[i.key.split("/")[0]];
          cards.push(h("a", { class: "gw-sys-tile", href: i.href }, GW.cell({ sprite: host && host.icon && host.icon.sprite, name: i.title }), h("b", null, i.title), h("span", { class: "d" }, i.help || "")));
        }
      }
      if (!cards.length) continue;
      sys.append(h("h3", { class: "gw-sys-h", "data-help": g.help || null }, g.title), ...cards);
    }
    for (const m of S.modules) if (!shown.has(m.name) && m.group !== "library") sys.append(tile(m));
    const st = S.status || {}, rb = st.reborn || {}, caps = st.capabilities || {};
    const kv = (k, v, help) => [h("span", { class: "gw-label", "data-help": help || null }, k), h("span", { class: "gw-value" }, v)];
    const facts = h("div", { class: "gw-kv" },
      kv("Database", (rb.database || "?") + (rb.live ? " (the live game)" : " (a copy)"), "Which PostgreSQL database the editor uses."),
      kv("Saving", rb.writable ? (rb.live ? "ON - live" : "ON - copy") : "off (read-only)", "Read-only mode shows everything but saves nothing."),
      kv("Characters", GW.fmt(rb.characters)), kv("Pets", GW.fmt(rb.pets)), kv("Owned items", GW.fmt(rb.items)), kv("Item templates", GW.fmt(rb.templates)),
      kv("Game server", ({ ready: "running", "no port": "not connected", down: "not answering" })[(st.server || {}).state] || (st.server || {}).state || "?", "Answer of the game server's management port."),
      kv("Live edits", caps.available ? (st.live_operations || []).join(", ") : "none yet", "Edits the game server applies to a logged-in character itself."));
    page.append(h("div", { class: "gw-grid2" },
      h("section", { class: "gw-frame-normalwindow gw-win" }, h("div", { class: "gw-wtitle" }, "Game systems"), sys),
      h("div", null,
        h("section", { class: "gw-frame-normalwindow gw-win" }, h("div", { class: "gw-wtitle" }, "This editor"), facts),
        h("section", { class: "gw-frame-normalwindow gw-win gw-explain" }, h("div", { class: "gw-wtitle" }, "Editing while the game is live"),
          h("p", null, "Yes: the game server keeps running and other players keep playing while you edit."),
          h("p", null, h("b", null, "The character you edit must be logged out"), " (at the login screen or with the game closed, not at character select). It sees the change the next time it enters the world."),
          h("p", null, "Why: the server keeps an online character in memory. Silver, items, level and pets are re-read for every action, but your game window is never told, so it shows old values; quests, position and HP/MP are saved from memory and an edit to them would be lost."),
          h("p", null, caps.available ? "This server also accepts some edits for a logged-in character directly: " + (st.live_operations || []).join(", ") + "." :
            "When the server offers live edits, the badge 'Live edits' in the top bar shows them and those fields work for online characters too."),
          h("p", null, "Every field explains itself: hover a label to see what it is, its range, where it is stored and when the game picks it up."),
          h("p", null, "Every save takes a backup first and appears in the Change log with Undo.")),
        h("section", { class: "gw-frame-normalwindow gw-win" }, h("div", { class: "gw-wtitle" }, "Also here"),
          h("p", null, h("a", { href: "#/library" }, "Library"), ": every item, skill, pet skill, buff, title, quest, monster ... from your client, with icons and the game's tooltips.")),
        pendingBox())));
  }
  function pendingBox() {
    const box = h("section", { class: "gw-frame-normalwindow gw-win hidden" }, h("div", { class: "gw-wtitle" }, "Waiting for a server restart"));
    GW.api("/api/m/pending").then(r => {
      if (!r.pending.length) return;
      box.classList.remove("hidden");
      box.append(h("p", null, "These saved changes take effect after ", h("code", null, "gw251 restart"), ":"),
        h("ul", null, r.pending.map(c => h("li", null, c.time + " · " + (c.module || "") + " · " + c.action))));
    }).catch(() => { /* optional */ });
    return box;
  }

  // ------------------------------------------------------------ Library
  function library(page, type) {
    page.append(h("div", { class: "gw-pagehead" }, h("h1", null, "Library"), h("span", { class: "gw-dim" }, "every entry of every kind, read from your Godswar Origin client; hover for the game's tooltip, click for details")));
    const types = h("div", { class: "gw-lib-types", role: "tablist" });
    const detail = h("section", { class: "gw-lib-detail gw-frame-normalwindow gw-win" }, h("div", { class: "gw-wtitle" }, "Details"), h("div", { class: "gw-dim" }, "Click an entry."));
    const grid = GW.grid({ type, height: "100%", onSelect: async r => {
      GW.clear(detail).append(h("div", { class: "gw-wtitle" }, r.name || "Details"));
      try { detail.append(await GW.render.tooltip(cur, r.id)); } catch (e) { detail.append(GW.render.generic(cur, r)); }
      if (window.GWArt && ["monster","npc"].includes(cur)) detail.append(window.GWArt.portrait(cur, String(r.id)));
      detail.append(h("div", { class: "gw-dim", style: "margin-top:8px" }, "id " + r.id + (r.key && r.key !== String(r.id) ? " · " + r.key : "")));
    } });
    let cur = type;
    for (const [t, label] of LIB_TYPES) {
      const b = h("button", { class: "gw-tabx" + (t === type ? " on" : ""), type: "button", role: "tab", "aria-selected": t === type ? "true" : "false" }, label);
      b.addEventListener("click", () => { cur = t; history.replaceState(null, "", "#/library/" + t); for (const x of types.children) { x.classList.toggle("on", x === b); x.setAttribute("aria-selected", x === b ? "true" : "false"); } grid.setType(t); });
      types.append(b);
    }
    page.append(h("div", { class: "gw-lib" }, h("div", { class: "gw-lib-main" }, types, grid.el), detail));
  }

  // ------------------------------------------------------------ boot
  async function boot() {
    let z = "1";
    try { z = localStorage.getItem("gwedit.zoom") || "1"; } catch (e) { /* storage blocked */ }
    const zs = $("#gw-zoom");
    zs.value = z; $("#gw-page").style.zoom = z;
    zs.addEventListener("change", () => { $("#gw-page").style.zoom = zs.value; try { localStorage.setItem("gwedit.zoom", zs.value); } catch (e) { /* blocked */ } });
    $("#gw-chg").addEventListener("click", () => GW.changes.toggle());
    GW.on("change", () => { GW.changes.refresh(); loadStatus(); });
    drawCharButton();
    await Promise.all([loadStatus(), loadModules()]);
    let saved = null;
    try { saved = localStorage.getItem("gwedit.cid"); } catch (e) { /* storage blocked */ }
    const r = parseRoute();
    const inRoute = modsInfo[r.page] && modsInfo[r.page].needs_character && /^\d+$/.test(r.rest[0] || "");
    if (!inRoute && saved && /^\d+$/.test(saved)) {
      await selectCharacter(Number(saved)).catch(() => {});
      if (!S.character) { S.cid = null; drawCharButton(); }      // remembered character not in this database
    }
    window.addEventListener("hashchange", route);
    await route();
    GW.changes.refresh();
    setInterval(loadStatus, 30000);
  }
  boot();
})();

// Header link to the development progress page (the agent-status pill and its "Mac not reporting" state are gone).
