/* static/modules/quest_rewards.js - Quests & rewards > Quest rewards (editor overhaul, Phase 2). Backend:
   modules/quest_rewards.py (GET table). Editing opens the quest editor on World > Quest rewards (one save path). */
(function () {
  "use strict";
  const GW = window.GW, h = GW.h;
  const COLS = [["exp", "EXP"], ["tp", "Talent"], ["silver", "Silver"], ["gold", "Gold"], ["contribution", "Contribution"]];
  GW.module("quest_rewards", {
    async mount(el, ctx) {
      let d;
      try { d = await ctx.api("table"); } catch (e) { el.append(h("p", { class: "tt-bad" }, e.message)); return; }
      await GW.catalog.load("item").catch(() => null);
      const F = { map: "", camp: "", lvA: "", lvB: "", text: "", item: "", edited: false, withItems: false, clientOnly: false, sort: "min", dir: 1, limit: 300 };
      const itemName = id => ((GW.catalog.loadedRow("item", id) || {}).name) || "#" + id;
      const bar = h("div", { class: "gw-qr-bar" });
      const list = h("div", { class: "gw-qr-list" });
      el.append(h("p", { class: "gw-dim" }, d.server_count + " quests the server offers. " + d.note + " Click a quest to change its rewards."), bar, list);
      const sel = (label, key, opts) => h("label", { class: "gw-qr-f" }, label + " ", h("select", { onchange: e => { F[key] = e.target.value; F.limit = 300; draw(); } },
        [["", "any"]].concat(opts).map(([v, t]) => h("option", { value: String(v), selected: String(F[key]) === String(v) ? "" : null }, t))));
      const num = (ph, key) => h("input", { type: "number", min: 1, max: 200, placeholder: ph, class: "gw-qr-lv", "aria-label": ph, oninput: e => { F[key] = e.target.value; draw(); } });
      const chk = (label, key, help) => h("label", { class: "gw-qr-f", "data-help": help || null }, h("input", { type: "checkbox", onchange: e => { F[key] = e.target.checked; draw(); } }), " " + label);
      bar.append(
        h("input", { type: "search", placeholder: "quest, giver or reward item", "aria-label": "Find", oninput: e => { F.text = e.target.value.toLowerCase(); draw(); } }),
        sel("Map", "map", d.maps.map(m => [m.id, m.name + " (" + m.id + ")"])), sel("Faction", "camp", Object.entries(d.camps)),
        h("label", { class: "gw-qr-f" }, "Level ", num("from", "lvA"), "–", num("to", "lvB")),
        chk("gives items", "withItems", "Only quests that pay or offer at least one item."), chk("changed only", "edited", "Only quests whose rewards were changed with the editor."),
        chk("also client-only quests", "clientOnly", "Also list quests your client knows but the server does not offer (players cannot take them)."));
      const keep = q => (q.server || F.clientOnly) && (F.map === "" || String(q.map) === F.map) && (F.camp === "" || String(q.camp) === F.camp) &&
        (F.lvA === "" || (q.max ?? 0) >= Number(F.lvA)) && (F.lvB === "" || (q.min ?? 0) <= Number(F.lvB)) &&
        (!F.edited || q.edited_values || q.edited_items) && (!F.withItems || q.items.length || q.title_reward) &&
        (!F.text || (q.title + " " + q.giver + " " + q.map_name + " " + q.id + " " + q.items.map(itemName).join(" ")).toLowerCase().includes(F.text));
      function head(key, label) {
        return h("th", { class: "gw-qr-sort", onclick: () => { F.dir = F.sort === key ? -F.dir : (key === "title" || key === "giver" ? 1 : -1); F.sort = key; draw(); } },
          label + (F.sort === key ? (F.dir > 0 ? " ▲" : " ▼") : ""));
      }
      function draw() {
        const val = (q, k) => k === "title" || k === "giver" ? q[k].toLowerCase() : k === "min" ? (q.min ?? 0) : k === "items" ? q.items.length : (q.pays[k] ?? -1);
        const rows = d.quests.filter(keep).sort((a, b) => { const x = val(a, F.sort), y = val(b, F.sort); return (x < y ? -1 : x > y ? 1 : a.id - b.id) * F.dir; });
        const t = h("table", { class: "gw-qr-table" }, h("tr", null, head("title", "Quest"), head("min", "Level"), head("giver", "Giver"),
          COLS.map(([k, l]) => head(k, l)), head("items", "Items"), h("th", null, "")));
        for (const q of rows.slice(0, F.limit)) {
          t.append(h("tr", { class: "gw-qr-row", tabindex: 0, onclick: () => open(q), onkeydown: e => { if (e.key === "Enter") open(q); } },
            h("td", { "data-tip-type": "quest", "data-tip-id": String(q.id) }, q.title, h("span", { class: "gw-dim" }, " #" + q.id + (q.server ? "" : " · not offered by the server"))),
            h("td", null, q.min === q.max ? String(q.min ?? "") : (q.min ?? "") + "-" + (q.max ?? "")),
            h("td", null, q.giver, h("span", { class: "gw-dim" }, q.map_name ? " · " + q.map_name : "")),
            COLS.map(([k]) => h("td", { class: "num" + (q.edited_values && ["exp", "tp", "silver", "gold"].includes(k) ? " edited" : "") }, q.pays[k] ? GW.fmt(q.pays[k]) : "")),
            h("td", { class: q.edited_items ? "edited" : null }, q.items.length ? (q.choice ? "choose 1: " : "") + q.items.map(itemName).join(", ") : "",
              q.title_reward ? h("span", { class: "gw-dim" }, (q.items.length ? " · " : "") + "title #" + q.title_reward) : null),
            h("td", null, q.edited_values || q.edited_items ? h("span", { class: "gw-chip restart", "data-help": "Changed with the editor (live after a restart)." }, "changed") : null)));
        }
        GW.clear(list).append(h("p", { class: "gw-dim" }, rows.length + " quests match"), t,
          rows.length > F.limit ? h("button", { class: "gw-btnx small", type: "button", onclick: () => { F.limit += 300; draw(); } }, "Show 300 more") : null);
      }
      function open(q) {
        if (!q.editable) { GW.status("Quest 0 cannot be changed (the reward tables need a quest above 0).", "warn"); return; }
        location.hash = "#/world/quests?q=" + q.id;
      }
      draw();
    },
  });
})();
