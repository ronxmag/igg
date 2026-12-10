/* Who drops what (/drops). Data: window.GW_DROPS from /drops/data.js, written after each release by
   tools/export_drops.py with the editor's own odds. No inline styles or scripts (the site's CSP): icon positions are
   set through element.style, which the CSP allows. */
(function () {
  "use strict";
  var D = window.GW_DROPS;
  var $ = function (id) { return document.getElementById(id); };
  var count = $("dr-count"), out = $("dr-out"), more = $("dr-more"), form = $("dr-form");
  if (!form) return;
  if (!D || !D.lines) { count.textContent = "The drop list is not available right now. Please try again later."; return; }

  var RANK = { normal: "Normal", elite: "Elite", boss: "Boss", world_boss: "World boss" };
  var RARITY = { fixed: "fixed attributes", rolled: "random attributes", rare: "3-4 attributes" };
  var MEDUSA = "medusa";
  var PAGE = 30;

  // ------------------------------------------------------------------ data
  var items = D.items, mons = D.monsters, maps = D.maps;
  var low = function (s) { return String(s || "").toLowerCase(); };
  var lines = D.lines.map(function (l) {
    var m = l.a ? null : mons[l.m];
    return {
      l: l, item: items[l.i] || { n: "Item " + l.i }, mon: m, area: l.a || null,
      monName: l.a ? l.a : (m ? m.n : l.m), rank: m ? m.r : "", inName: low((items[l.i] || {}).n), monLow: low(l.a || (m && m.n)),
      medusa: !!l.x, lvA: l.l && l.l[0] != null ? l.l[0] : null, lvB: l.l && l.l[1] != null ? l.l[1] : null
    };
  });
  function mapNames(l) {
    if (l.l.x) return [l.l.x];
    var seen = {}, res = [];
    (l.l.mp || []).forEach(function (id) { var n = (maps[id] || {}).n || ("Map " + id); if (!seen[n]) { seen[n] = 1; res.push(n); } });
    return res;
  }

  // map filter options, by section then name; maps that share a name (Bay under Attack 208 and 209) are one option
  var sel = $("dr-map");
  var SECT = { regular: 0, instance: 1, event: 2, battlefield: 3 };
  var byName = {};
  Object.keys(maps).forEach(function (id) { var k = maps[id].s + "|" + maps[id].n; (byName[k] = byName[k] || []).push(id); });
  Object.keys(byName).map(function (k) { return byName[k]; }).sort(function (a, b) {
    var ma = maps[a[0]], mb = maps[b[0]];
    var sa = SECT[ma.s] == null ? 9 : SECT[ma.s], sb = SECT[mb.s] == null ? 9 : SECT[mb.s];
    return sa - sb || ma.n.localeCompare(mb.n);
  }).forEach(function (ids) {
    var m = maps[ids[0]], o = document.createElement("option");
    o.value = ids.join(","); o.textContent = m.n + (m.s === "instance" ? " (instance)" : m.s === "event" ? " (event)" : ""); sel.appendChild(o);
  });
  if (lines.some(function (x) { return x.medusa; })) { var mo = document.createElement("option"); mo.value = MEDUSA; mo.textContent = "Medusa Island (instance)"; sel.appendChild(mo); }

  // ------------------------------------------------------------------ filters
  var F = {};
  function readForm() {
    F.q = low($("dr-q").value).trim();
    F.view = (form.querySelector("input[name=view]:checked") || {}).value || "item";
    F.map = sel.value; F.rank = $("dr-rank").value; F.lv = $("dr-lv").value; F.rarity = $("dr-rarity").value;
    F.season = $("dr-season").checked;
  }
  function keep(x) {
    var l = x.l;
    if (!F.season && l.w) return false;
    if (F.rarity && l.ra !== F.rarity) return false;
    if (F.map) {
      if (F.map === MEDUSA) { if (!x.medusa) return false; }
      else if (x.medusa) return false;
      else if (!(x.area && !(l.mp || []).length)) {      // an "any monster, every map" line matches every map
        var ids = F.map.split(",").map(Number);
        if (!(l.mp || []).some(function (m) { return ids.indexOf(m) >= 0; })) return false;
      }
    }
    // "any monster" lines are not about one rank or level: a rank or level filter leaves them out
    if (x.area && (F.rank || F.lv)) return false;
    if (F.rank && x.rank !== F.rank) return false;
    if (F.lv) {
      var b = F.lv.split("-").map(Number);
      if (x.lvA == null || x.lvB < b[0] || x.lvA > b[1]) return false;
    }
    return true;
  }

  // ------------------------------------------------------------------ render helpers
  function el(tag, cls, text) { var e = document.createElement(tag); if (cls) e.className = cls; if (text != null) e.textContent = text; return e; }
  function icon(it) {
    var s = el("span", "dr-ic");
    s.setAttribute("aria-hidden", "true");
    if (it && it.ic != null) {
      var t = D.icon_tile || 36, per = D.icon_per_row || 32;
      s.style.backgroundPosition = (-(it.ic % per) * t) + "px " + (-Math.floor(it.ic / per) * t) + "px";
    } else s.className += " none";
    return s;
  }
  function chance(x) {
    var c = el("div", "dr-odds");
    c.appendChild(el("b", null, x.l.o));
    var bits = [];
    if (x.l.q && x.l.q !== "1" && x.l.bp < 10000) bits.push(x.l.q + " at a time");
    if (x.l.w) bits.push("only during " + x.l.w);
    if (RARITY[x.l.ra]) bits.push(RARITY[x.l.ra]);
    if (bits.length) c.appendChild(el("span", null, bits.join(" · ")));
    return c;
  }
  function where(x) {
    var w = el("div", "dr-where");
    if (x.area) { w.textContent = (x.l.mp || []).length ? mapNames(x).join(", ") : "Every map"; return w; }
    var names = mapNames(x);
    w.textContent = names.join(", ");
    if (x.lvA != null) w.appendChild(el("span", "dr-lv", x.lvA === x.lvB ? "Lv " + x.lvA : "Lv " + x.lvA + "-" + x.lvB));
    return w;
  }
  function rankTag(x) { return x.area || !x.rank || x.rank === "normal" ? null : el("span", "dr-rank r-" + (x.rank || "normal"), RANK[x.rank] || "Normal"); }

  function itemCard(it, xs) {
    var card = el("article", "dr-card");
    var head = el("header", "dr-head");
    head.appendChild(icon(it));
    var t = el("div", "dr-title");
    t.appendChild(el("h3", null, it.n));
    var sub = [it.c, it.lv > 1 ? "Lv " + it.lv : null].filter(Boolean).join(" · ");
    if (sub) t.appendChild(el("p", null, sub));
    head.appendChild(t);
    card.appendChild(head);
    var list = el("ul", "dr-rows");
    xs.forEach(function (x) {
      var li = el("li", "dr-row");
      var who = el("div", "dr-who");
      who.appendChild(el("span", "dr-name", x.monName));
      var r = rankTag(x); if (r) who.appendChild(r);
      li.appendChild(who); li.appendChild(where(x)); li.appendChild(chance(x));
      list.appendChild(li);
    });
    card.appendChild(list);
    return card;
  }
  function monCard(name, first, xs) {
    var card = el("article", "dr-card");
    var head = el("header", "dr-head");
    var t = el("div", "dr-title");
    var h = el("h3", null, name);
    var r = rankTag(first); if (r) h.appendChild(r);
    t.appendChild(h);
    var lvA = null, lvB = null, mp = {};
    xs.forEach(function (x) {
      if (x.lvA != null) { lvA = lvA == null ? x.lvA : Math.min(lvA, x.lvA); lvB = lvB == null ? x.lvB : Math.max(lvB, x.lvB); }
      mapNames(x).forEach(function (n) { mp[n] = 1; });
    });
    var sub = [Object.keys(mp).join(", "), lvA != null ? (lvA === lvB ? "Lv " + lvA : "Lv " + lvA + "-" + lvB) : null].filter(Boolean).join(" · ");
    if (first.area) sub = (first.l.mp || []).length ? Object.keys(mp).join(", ") : "Every map";
    if (sub) t.appendChild(el("p", null, sub));
    head.appendChild(t);
    card.appendChild(head);
    var list = el("ul", "dr-rows");
    xs.forEach(function (x) {
      var li = el("li", "dr-row");
      var what = el("div", "dr-who");
      what.appendChild(icon(x.item));
      what.appendChild(el("span", "dr-name", x.item.n));
      li.appendChild(what);
      if (!first.area && Object.keys(mp).length > 1) li.appendChild(where(x));
      else li.className += " no-where";
      li.appendChild(chance(x));
      list.appendChild(li);
    });
    card.appendChild(list);
    return card;
  }

  // ------------------------------------------------------------------ search
  var groups = [], shown = 0;
  var sortKey = function (s) { return s.replace(/^[^a-z0-9]+/, ""); };
  function score(name) { return !F.q ? 2 : name.indexOf(F.q) === 0 ? 0 : 1; }
  function search() {
    readForm();
    var kept = lines.filter(keep), byKey = {}, order = [];
    var nameHit = function (s) { return !F.q || s.indexOf(F.q) >= 0; };
    kept.forEach(function (x) {
      var key, label;
      if (F.view === "item") {
        if (!nameHit(x.inName) && !nameHit(x.monLow)) return;
        key = "i" + x.l.i; label = x.inName;
      } else {
        if (!nameHit(x.monLow) && !nameHit(x.inName)) return;
        key = "m" + (x.area ? x.l.m + "|" + (x.l.w || "") : x.l.m); label = x.monLow;
      }
      var g = byKey[key];
      if (!g) { g = byKey[key] = { key: key, label: label, xs: [], direct: nameHit(label) }; order.push(g); }
      g.xs.push(x);
    });
    // an item that matches by name shows every source; one found through a monster name shows only that monster
    order.forEach(function (g) {
      if (!g.direct) g.xs = g.xs.filter(function (x) { return nameHit(F.view === "item" ? x.monLow : x.inName); });
      g.xs.sort(function (a, b) { return b.l.bp - a.l.bp || a.monName.localeCompare(b.monName); });
    });
    groups = order.filter(function (g) { return g.xs.length; }).sort(function (a, b) {
      return (a.direct ? score(a.label) : 3) - (b.direct ? score(b.label) : 3) || sortKey(a.label).localeCompare(sortKey(b.label));
    });
    out.textContent = ""; shown = 0;
    draw();
    var what = F.view === "item" ? (groups.length === 1 ? "item" : "items") : (groups.length === 1 ? "monster" : "monsters");
    count.textContent = groups.length ? groups.length.toLocaleString() + " " + what + " found." : "Nothing found. Try another name or fewer filters.";
    saveUrl();
  }
  function draw() {
    var frag = document.createDocumentFragment();
    groups.slice(shown, shown + PAGE).forEach(function (g) {
      var x = g.xs[0];
      frag.appendChild(F.view === "item" ? itemCard(x.item, g.xs)
        : monCard(x.area ? x.area + (x.l.w ? " (" + x.l.w + ")" : "") : x.monName, x, g.xs));
    });
    out.appendChild(frag);
    shown = Math.min(groups.length, shown + PAGE);
    more.hidden = shown >= groups.length;
    if (!more.hidden) more.textContent = "Show more (" + (groups.length - shown).toLocaleString() + " left)";
  }

  // ------------------------------------------------------------------ URL state
  function saveUrl() {
    var p = new URLSearchParams();
    if (F.q) p.set("q", $("dr-q").value.trim());
    if (F.view !== "item") p.set("view", F.view);
    ["map", "rank", "lv", "rarity"].forEach(function (k) { if (F[k]) p.set(k, F[k]); });
    if (!F.season) p.set("season", "0");
    var s = p.toString();
    try { history.replaceState(null, "", location.pathname + (s ? "?" + s : "")); } catch (e) { /* ignore */ }
  }
  function loadUrl() {
    var p = new URLSearchParams(location.search);
    $("dr-q").value = p.get("q") || "";
    var v = p.get("view") === "monster" ? "monster" : "item";
    form.querySelector("input[name=view][value=" + v + "]").checked = true;
    [["map", sel], ["rank", $("dr-rank")], ["lv", $("dr-lv")], ["rarity", $("dr-rarity")]].forEach(function (a) {
      var val = p.get(a[0]); if (val && Array.prototype.some.call(a[1].options, function (o) { return o.value === val; })) a[1].value = val;
    });
    $("dr-season").checked = p.get("season") !== "0";
  }

  var timer = null;
  $("dr-q").addEventListener("input", function () { clearTimeout(timer); timer = setTimeout(search, 150); });
  form.addEventListener("change", search);
  form.addEventListener("submit", function (e) { e.preventDefault(); search(); });
  more.addEventListener("click", draw);
  var gen = $("dr-generated");
  if (gen) gen.textContent = "List updated " + D.generated + ".";
  loadUrl();
  search();
})();
