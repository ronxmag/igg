/* static/modules/hub-parts/progression.js - the Map hub's "Progression" table (the admin B5, 8 Dec 2026).
   Backend: modules/_hub_progression.py (map layer "progression"). This map's monster types with their actual numbers
   (HP, attack, defence, EXP per kill, GM values included), with the previous and next map of the game's progression
   around them. "HP vs prev / next" compares a type with the median HP of the same rank on that map.
   A row of this map selects its spawns on the map; a row of the previous / next map opens its card (with a button to go there). */
(function () {
  "use strict";
  const HUB = window.GWHub, GW = window.GW, h = GW.h;
  if (!HUB) return;
  if (!document.getElementById("gw-hub-prog-css")) document.head.append(h("style", { id: "gw-hub-prog-css" },
    ".gw-hub-prog table{border-collapse:collapse;width:100%;font-size:12px}.gw-hub-prog th{text-align:left;font-weight:normal;padding:1px 8px 1px 0}" +
    ".gw-hub-prog td{padding:1px 8px 1px 0}.gw-hub-prog td.num{text-align:right}"));
  const RANK = { normal: "Normal", elite: "Elite", boss: "Boss" };
  const fmt = n => (n === null || n === undefined ? "-" : Number(n).toLocaleString());
  const atk = t => (t.magic ? t.magic_attack : t.physical_attack);
  const pct = (v, ref) => (v && ref ? Math.round((v / ref - 1) * 100) : null);

  HUB.rows({
    id: "progression", title: "Progression",
    columns: [{ key: "where", title: "Map" }, { key: "name", title: "Monster" }, { key: "rank", title: "Rank" }, { key: "level", title: "Lv", num: true },
      { key: "hp", title: "HP", num: true }, { key: "attack", title: "Attack", num: true }, { key: "defence", title: "P.Def", num: true },
      { key: "exp", title: "EXP", num: true }, { key: "vs_prev", title: "vs prev %", num: true }, { key: "vs_next", title: "vs next %", num: true }],
    rows(d) {
      const P = d.layers && d.layers.progression;
      if (!P || P.error || !P.this) return [];
      const out = [];
      const row = (side, t, label, mine) => {
        const r = { where: label, name: t.name + (t.difficulty ? " (" + t.difficulty + ")" : ""), rank: t.pet ? "pet" : RANK[t.rank] || t.rank,
          level: t.level, hp: t.hp, attack: atk(t), defence: t.physical_defense, exp: t.exp,
          vs_prev: mine && P.prev && !t.pet ? pct(t.hp, (P.prev.summary[t.rank] || {}).hp) : null,
          vs_next: mine && P.next && !t.pet ? pct(t.hp, (P.next.summary[t.rank] || {}).hp) : null };
        if (mine) { r._kind = "type"; r._item = t.template; r._pts = (d._pts || []).filter(p => p.template_key === t.template); }
        else { r._kind = "progmap"; r._item = { side, t }; }
        return r;
      };
      if (P.prev) for (const t of P.prev.types) out.push(row(P.prev, t, "← " + P.prev.name, false));
      for (const t of P.this.types) out.push(row(P.this, t, "● " + P.this.name, true));
      if (P.next) for (const t of P.next.types) out.push(row(P.next, t, "→ " + P.next.name, false));
      return out;
    },
  });

  HUB.drawer({
    kind: "progmap",
    title: it => it.t.name,
    render(it, hub) {
      const t = it.t, s = it.side, P = hub.data && hub.data.layers && hub.data.layers.progression, here = P && P.this && P.this.summary[t.rank];
      const line = (label, v, ref) => h("tr", null, h("th", null, label), h("td", { class: "num" }, fmt(v)),
        h("td", { class: "gw-dim" }, ref ? "this map's " + (RANK[t.rank] || t.rank).toLowerCase() + " median " + fmt(ref) : ""));
      return h("div", { class: "gw-hub-prog" },
        h("p", null, h("b", null, s.name), " · Lv " + (t.level_min === t.level_max ? t.level : t.level_min + "-" + t.level_max) + " · " + (t.pet ? "pet" : RANK[t.rank]) + " · " + t.count + " spawns"),
        h("table", { class: "gw-hub-kv" }, h("tbody", null,
          line("HP", t.hp, here && here.hp), line(t.magic ? "Magic attack" : "Physical attack", atk(t), here && (t.magic ? here.magic_attack : here.physical_attack)),
          line("Physical defence", t.physical_defense, here && here.physical_defense), line("Magic defence", t.magic_defense, here && here.magic_defense),
          line("EXP per kill", t.exp, here && here.exp))),
        Object.keys(t.fixed || {}).length ? h("p", { class: "gw-dim" }, "Set by a GM row: " + Object.entries(t.fixed).map(([k, v]) => k + " (" + v + ")").join("; ")) : null,
        h("p", null, h("button", { class: "gw-btnx small", type: "button", onclick: () => hub.goMap(s.id) }, "Open " + s.name),
          " ", h("a", { class: "gw-btnx small", href: "#/monsters" }, "All maps (Monster progression)")));
    },
  });
})();
