/* static/modules/natural.js - Natural check: what on a character could not come from normal play. Backend: modules/natural.py.
   B7 (the admin 8 Dec 2026): every finding has a Fix button right there (it calls the right editor's own route, so its checks,
   change record and Undo apply) and/or a link to the right editor with the character (and pet or tab) open.
   After a fix only that character is checked again. */
(function () {
  "use strict";
  const GW = window.GW, h = GW.h;
  const LABEL = { impossible: "impossible", unnatural: "above normal play" };
  const KEEP = { sev: "all", q: "", onlyFound: true, gms: true, open: {} };

  GW.module("natural", {
    async mount(el, ctx) {
      const head = h("div", { class: "gw-nat-head" });
      const bar = h("div", { class: "gw-nat-bar" });
      const list = h("div", { class: "gw-nat-list" });
      el.append(head, bar, list);
      head.append(h("p", { class: "gw-dim" }, "Checking every character ..."));
      let D;
      try { D = await ctx.api("report"); } catch (e) { GW.clear(head).append(h("p", { class: "tt-bad" }, e.message)); return; }
      const byId = new Map(D.characters.map(c => [c.id, c]));

      function summary() {
        const cs = D.characters, found = cs.filter(c => c.findings.length);
        const imp = cs.reduce((n, c) => n + c.findings.filter(f => f.severity === "impossible").length, 0);
        const fixable = cs.reduce((n, c) => n + c.findings.filter(f => f.fix).length, 0);
        GW.clear(head).append(h("div", { class: "gw-nat-sum" },
          h("span", null, h("b", null, cs.length), " characters checked"),
          h("span", null, h("b", null, found.length), " with something to look at"),
          h("span", null, h("b", { class: imp ? "tt-bad" : null }, imp), " impossible"),
          h("span", null, h("b", null, fixable), " can be fixed here"),
          h("span", { class: "gw-dim" }, "Read-only until you press a button. ", h("a", { href: "#/legality" }, "Item legality"), " fixes items for everyone at once.")));
      }
      function drawBar() {
        GW.clear(bar).append(
          h("span", { class: "gw-nat-sev", role: "tablist" }, [["all", "All"], ["impossible", "Impossible"], ["unnatural", "Above normal play"]].map(([k, t]) =>
            h("button", { type: "button", role: "tab", class: "gw-btnx small" + (KEEP.sev === k ? " on" : ""), "aria-selected": KEEP.sev === k ? "true" : "false", onclick: () => { KEEP.sev = k; drawBar(); drawList(); } }, t))),
          h("input", { type: "search", placeholder: "Find a character or problem", value: KEEP.q, "aria-label": "Find", oninput: e => { KEEP.q = e.target.value.trim().toLowerCase(); drawList(); } }),
          h("label", null, h("input", { type: "checkbox", checked: KEEP.onlyFound || null, onchange: e => { KEEP.onlyFound = e.target.checked; drawList(); } }), " only characters with findings"),
          h("label", { "data-help": "GM characters are expected to show up: their gear and levels are often set by hand." }, h("input", { type: "checkbox", checked: KEEP.gms || null, onchange: e => { KEEP.gms = e.target.checked; drawList(); } }), " GM characters"));
      }
      const shown = c => c.findings.filter(f => (KEEP.sev === "all" || f.severity === KEEP.sev) &&
        (!KEEP.q || (c.name + " " + f.where + " " + f.message + " " + (f.slot || "")).toLowerCase().includes(KEEP.q)));
      function drawList() {
        GW.clear(list);
        let n = 0;
        for (const c of D.characters) {
          if (!KEEP.gms && c.gm) continue;
          const fs = shown(c);
          if (KEEP.onlyFound && !fs.length) continue;
          if (!KEEP.onlyFound && KEEP.q && !fs.length && !c.name.toLowerCase().includes(KEEP.q)) continue;
          list.append(block(c, fs)); n++;
        }
        if (!n) list.append(h("p", { class: "gw-dim" }, "Nothing found by these rules."));
        list.append(h("details", { class: "gw-nat-not" }, h("summary", null, "Not checked"), h("ul", null, D.not_checked.map(t => h("li", null, t)))));
      }
      function block(c, fs) {
        const bad = c.findings.filter(f => f.severity === "impossible").length;
        const open = KEEP.open[c.id] ?? (bad > 0 || fs.length <= 6);
        const d = h("details", { class: "gw-nat-char", open: open || null, ontoggle: () => { KEEP.open[c.id] = d.open; } },
          h("summary", null, h("b", null, c.name), " Lv " + c.level + " " + c["class"] + (c.gm ? " (GM)" : ""), " ",
            h("span", { class: "gw-chip" }, c.findings.length ? c.findings.length + " found" : "clean"), bad ? h("span", { class: "gw-chip bad" }, bad + " impossible") : null,
            " ", h("a", { class: "gw-nat-ch", href: "#/character/" + c.id, onclick: e => e.stopPropagation() }, "character")),
          fs.length ? h("table", { class: "gw-nat-tbl" }, h("tbody", null, fs.map(f => findingRow(c, f)))) : h("p", { class: "gw-dim" }, "Nothing found by these rules."));
        d._cid = c.id;
        return d;
      }
      function findingRow(c, f) {
        const acts = h("td", { class: "gw-nat-acts" });
        for (const fx of [f.fix].concat(f.fixes || []).filter(Boolean)) {
          const b = h("button", { type: "button", class: "gw-btnx small" + (fx.label === "Remove" ? " danger" : ""), "data-help": "Writes through " + fx.api.split("/")[0] + " (checks, change log, Undo)." }, fx.label);
          b.onclick = () => runFix(c, f, fx, b);
          acts.append(b);
        }
        if (f.open) acts.append(h("a", { class: "gw-btnx small ghost", href: f.open.href }, f.open.label + " ›"));
        return h("tr", { class: f.severity },
          h("td", null, h("span", { class: "gw-nat-sevchip " + f.severity }, LABEL[f.severity] || f.severity)),
          h("td", { class: "gw-nat-where" }, f.where, f.slot ? h("div", { class: "gw-dim" }, f.slot) : null),
          h("td", null, f.message), acts);
      }
      async function runFix(c, f, fx, btn) {
        if (fx.confirm && !(await GW.confirm({ title: fx.label + "?", message: fx.confirm, ok: fx.label, danger: fx.label === "Remove" }))) return;
        btn.disabled = true;
        try {
          const r = await GW.api("/api/m/" + fx.api, fx.body);
          GW.writeDone(r, c.name + ": " + fx.label.toLowerCase() + " (" + f.where + ")");
        } catch (e) { await GW.writeError(e); }
        await recheck(c.id);
      }
      async function recheck(cid) {
        try {
          const n = await ctx.api("character/" + cid);
          const c = byId.get(cid); Object.assign(c, n);
        } catch (e) { GW.status && GW.status(e.message, "warn"); }
        summary();
        const old = [...list.children].find(x => x._cid === cid), c = byId.get(cid);
        if (old) old.replaceWith(block(c, shown(c)));
      }
      summary(); drawBar(); drawList();
    }
  });
})();
