/* static/modules/system_alerts.js - IG2 System alerts: what the game announces today, where it shows, and new alerts that are
   all off until you switch them on. Backend: modules/system_alerts.py. Nothing is written when the page opens. */
(function () {
  "use strict";
  const GW = window.GW, h = GW.h;
  const PLACE = { centre: "Pop-up (top middle)", board: "Board above chat", chat: "Chat box", client: "Game's own line", log: "Player's game log", "set per notice": "Set per notice" };
  const PLACE_SHORT = { centre: "Pop-up", board: "Board", chat: "Chat" };
  const COLOUR = { yellow: "Yellow", red: "Red", green: "Green" };
  const WHO = { everyone: "Everyone online", faction: "The player's faction", map: "Everyone on the same map" };
  const GROUP_TITLE = {
    existing: "Sent today, and you can change it",
    fixed: "Sent on purpose by you or a GM",
    elsewhere: "Set on another page",
    reply: "Answers to the player's own actions",
  };
  const places = s => String(s || "").split("+").filter(Boolean);
  const sameSet = (a, b) => a.length === b.length && a.every(x => b.includes(x));

  const SAMPLE_ITEM = { loot: "Dragon Scale", forge: "Bronze Helm", enhance: "Bronze Helm", holy_stone: "Heated Holy Stone", gift_pack: "Golden Gem", wishing_pool: "Advanced Holy Strike" };
  function render(template, names, item) {
    const q = names[10] || "Mystic";
    let t = template.replace(/\{player\}/g, "Ariadne").replace(/\{item\}/g, item || "Golden Gem").replace(/\{quality\}/g, q)
      .replace(/\{attributes\}/g, "4").replace(/\{grade\}/g, "7").replace(/\{map\}/g, "Nemea").replace(/\{level\}/g, "120");
    t = t.replace(/\|[cC][0-9A-Fa-f]{8}/g, "").trim();
    return t.length <= 106 ? t : t.slice(0, 103) + "...";
  }

  const switchName = (D, key) => (D.switches[key] && D.switches[key].label) || (D.catalog.switch_names || {})[key] || "a server setting";
  const kindName = (D, k) => (D.catalog.kind_names || {})[k] || (k.charAt(0).toUpperCase() + k.slice(1));

  function badge(place, colour) {
    return h("span", { class: "gw-sa-place gw-sa-" + place + (place === "centre" && colour ? " gw-sa-c-" + colour : ""),
      "data-help": (GW.saCatalog && GW.saCatalog.channels[place]) || "" }, PLACE[place] || place);
  }

  // A preview of one line as it would look in each place.
  function mock(text, list, colour) {
    return h("div", { class: "gw-sa-mock" }, list.map(p => h("div", { class: "gw-sa-mockline gw-sa-m-" + p + (p === "centre" ? " gw-sa-c-" + (colour || "yellow") : "") },
      h("span", { class: "gw-sa-mocktag" }, PLACE_SHORT[p] || PLACE[p] || p), " ", text)));
  }

  GW.module("system_alerts", {
    async mount(el, ctx) {
      this.ctx = ctx; this.el = el;
      this.view = { q: "", show: "all", place: "", who: "" };
      await this.reload();
    },
    unmount() { this.ctx = null; },

    async reload() {
      const ctx = this.ctx; if (!ctx) return;
      let D;
      try { D = await ctx.api("overview"); } catch (e) { GW.clear(this.el).append(h("p", { class: "tt-bad" }, e.message)); return; }
      this.D = D; GW.saCatalog = D.catalog;
      this.draw();
    },

    draw() {
      const D = this.D, el = this.el, self = this;
      GW.clear(el);
      const cat = D.catalog;
      const srv = D.server || {};
      const newOn = cat.alerts.filter(a => a.group === "new" && D.rows[a.id] && D.rows[a.id].enabled).length;
      el.append(h("div", { class: "gw-sa-head" },
        h("p", null, "Every message the game announces to players, where it shows, and who gets it. Nothing here changes for players until you save. A save is live within about 10 seconds, and ",
          h("b", null, "Back to today"), " undoes it."),
        h("div", { class: "gw-sa-legend" }, ["centre", "board", "chat", "client"].map(p => h("div", null, badge(p, "yellow"), " ", h("span", { class: "gw-dim" }, cat.channels[p])))),
        h("div", { class: "gw-sa-server " + (srv.supported ? "ok" : "warn") },
          srv.supported ? "Game server: settings loaded" + (srv.rows ? " (" + srv.rows + " changed)" : " (nothing changed: everything as today)") +
            (newOn ? ". New alerts on: " + newOn : ". No new alert is on") + (srv.last_error ? ". Last problem: " + srv.last_error : "")
            : "Game server: " + (srv.note || "not reachable")),
        D.table ? null : h("p", { class: "tt-bad" }, D.why_missing),
        D.writable ? null : h("p", { class: "tt-bad" }, "This editor is read-only for this database.")));

      // ---- filter bar
      const v = this.view;
      const search = h("input", { type: "search", placeholder: "Search alerts", value: v.q, "aria-label": "Search alerts", oninput: e => { v.q = e.target.value; apply(); } });
      const chips = (name, opts) => h("div", { class: "gw-sa-chips", role: "group", "aria-label": name }, h("span", { class: "gw-dim" }, name + ": "),
        opts.map(([key, label]) => h("button", { type: "button", class: "gw-btnx small" + (v[name === "Show" ? "show" : name === "Shows in" ? "place" : "who"] === key ? " on" : ""),
          onclick: () => { v[name === "Show" ? "show" : name === "Shows in" ? "place" : "who"] = key; self.draw(); } }, label)));
      el.append(h("div", { class: "gw-sa-filters" }, search,
        chips("Show", [["all", "All"], ["today", "Sent today"], ["changed", "Changed by you"], ["new", "New (off)"], ["fixed", "Fixed or set elsewhere"]]),
        chips("Shows in", [["", "Anywhere"], ["centre", "Pop-up"], ["board", "Board"], ["chat", "Chat"], ["client", "Game's own line"]]),
        chips("Who", [["", "Anyone"], ["everyone", "Everyone"], ["faction", "A faction"], ["map", "A map or dungeon"], ["one", "One player"]])));

      const list = h("div", { class: "gw-sa-list" });
      el.append(list);
      const cards = [], secs = [];
      const groups = ["existing", "new", "fixed", "elsewhere", "reply"];
      for (const g of groups) {
        const items = cat.alerts.filter(a => a.group === g);
        if (!items.length) continue;
        const sec = h("section", { class: "gw-sa-sec", "data-group": g },
          h("h3", null, g === "new" ? "New alerts you can switch on (all off now)" : GROUP_TITLE[g]),
          g === "new" ? h("p", { class: "gw-dim" }, "None of these is sent today. Each one needs a filter that fits, and the flood guard below stops a broad filter from flooding the chat.") : null);
        for (const a of items) { const c = this.card(a); sec.append(c); cards.push([a, c, sec]); }
        list.append(sec); secs.push(sec);
      }
      list.append(this.limitsCard());

      function matches(a) {
        const row = D.rows[a.id];
        const text = (a.title + " " + a.today + " " + (a.trigger || "") + " " + (a.example || "")).toLowerCase();
        if (v.q && !text.includes(v.q.toLowerCase())) return false;
        if (v.show === "today" && !["existing", "fixed", "elsewhere", "reply"].includes(a.group)) return false;
        if (v.show === "changed" && !row) return false;
        if (v.show === "new" && a.group !== "new") return false;
        if (v.show === "fixed" && !["fixed", "elsewhere", "reply"].includes(a.group)) return false;
        const shown = a.group === "new" ? (row && row.channels ? row.channels.split(",") : a.defaults.channels) : places(a.channel);
        if (v.place && !shown.includes(v.place)) return false;
        if (v.who) {
          const r = (a.recipients || "").toLowerCase();
          const who = a.group === "new" ? ((row && row.filters && row.filters.recipients) || "everyone") : null;
          const is = who ? who : r.startsWith("everyone online") ? "everyone" : /faction/.test(r) ? "faction" : /that player/.test(r) ? "one" : "map";
          if (v.who !== is) return false;
        }
        return true;
      }
      function apply() {
        for (const [a, c] of cards) c.hidden = !matches(a);
        for (const sec of secs) sec.hidden = !cards.some(([, c, s]) => s === sec && !c.hidden);
      }
      apply();
    },

    switchesBox(a) {
      const D = this.D, self = this;
      if (!(a.switches || []).length) return null;
      return h("div", { class: "gw-sa-switches" }, h("div", { class: "gw-dim" }, "Existing switches (Server rates)", a.switch_notes ? ": " + a.switch_notes.replace(/[a-z_]+\.[a-z_]+/g, k => "\u201c" + switchName(D, k) + "\u201d") : ""),
        a.switches.map(key => {
          const s = D.switches[key];
          if (!s) return h("div", { class: "gw-dim" }, switchName(D, key) + ": not on this game server");
          const on = Number(s.value) >= 1;
          const btn = h("button", { type: "button", class: "gw-btnx small" + (on ? " on" : ""), disabled: D.writable ? null : true,
            "data-help": s.description, onclick: async () => {
              const ok = await GW.confirm({ title: s.label, message: "Turn \"" + s.label + "\" " + (on ? "off" : "on") + "? This changes the game for players within seconds.", ok: on ? "Turn off" : "Turn on" });
              if (!ok) return;
              try { GW.writeDone(await GW.api("/api/m/rates/save", { values: { [key]: on ? 0 : 1 }, expected: { [key]: s.value } }), s.label + (on ? " off" : " on")); await self.reload(); }
              catch (e) { if (await GW.writeError(e) === "conflict") await self.reload(); }
            } }, on ? "On" : "Off");
          return h("div", { class: "gw-sa-switch" }, btn, " ", h("span", null, s.label), Number(s.value) !== Number(s.default) ? h("span", { class: "gw-dim" }, " (normally " + (Number(s.default) >= 1 ? "on" : "off") + ")") : null);
        }));
    },

    card(a) {
      const D = this.D, self = this, row = D.rows[a.id];
      const ro = !["existing", "new"].includes(a.group);
      const status = a.group === "new"
        ? (row && row.enabled ? h("span", { class: "gw-sa-pill on" }, "On") : h("span", { class: "gw-sa-pill" }, "Off"))
        : ro ? h("span", { class: "gw-sa-pill fixed" }, a.group === "reply" ? "Always sent" : a.group === "fixed" ? "Always sent" : "Other page")
        : !row ? h("span", { class: "gw-sa-pill today" }, "As today")
        : !row.enabled ? h("span", { class: "gw-sa-pill off" }, "Switched off") : h("span", { class: "gw-sa-pill on" }, "Moved");
      const head = h("div", { class: "gw-sa-cardhead" }, h("b", null, a.title), " ", status);
      const facts = h("dl", { class: "gw-sa-facts" },
        h("dt", null, a.group === "new" ? "What it does" : "Today"), h("dd", null, a.today),
        h("dt", null, "When"), h("dd", null, a.trigger),
        a.group === "new" ? null : [h("dt", null, "Who sees it"), h("dd", null, a.recipients)],
        a.group === "new" ? null : [h("dt", null, "Shows in"), h("dd", null, places(a.channel).map(p => badge(p, a.colour)),
          a.colour && COLOUR[a.colour] && places(a.channel).includes("centre") ? h("span", { class: "gw-dim" }, " " + COLOUR[a.colour] + " pop-up") : null)],
        a.example ? [h("dt", null, "Looks like"), h("dd", { class: "gw-sa-example" }, a.example)] : null);
      const card = h("div", { class: "gw-sa-card" + (ro ? " ro" : "") + (row ? " changed" : "") }, head, facts);
      if (ro) {
        card.append(this.switchesBox(a), h("p", { class: "gw-dim" }, a.fixed_reason || a.on_off_only_reason || "",
          a.where ? [" ", h("a", { href: "#/" + a.where }, "Open the " + (a.where === "events" ? "Events & notices" : a.where) + " page")] : null));
        return card;
      }
      card.append(this.switchesBox(a));
      card.append(a.group === "new" ? this.newControls(a, row) : this.existingControls(a, row));
      return card;
    },

    existingControls(a, row) {
      const D = this.D;
      const today = places(a.channel);
      const allowed = a.channels || [];
      const st = { enabled: row ? row.enabled : true, channels: row && row.channels ? row.channels.split(",") : today.filter(p => allowed.includes(p)), colour: (row && row.colour) || a.colour };
      const box = h("div", { class: "gw-sa-controls" });
      const draw = () => {
        GW.clear(box);
        const onoff = h("label", { class: "gw-sa-toggle" }, h("input", { type: "checkbox", checked: st.enabled ? true : null, onchange: e => { st.enabled = e.target.checked; draw(); } }), " Send this alert");
        box.append(onoff);
        if (st.enabled && allowed.length) {
          box.append(h("div", { class: "gw-sa-row" }, h("span", null, "Show it in: "), allowed.map(p => h("label", { class: "gw-sa-check" },
            h("input", { type: "checkbox", checked: st.channels.includes(p) ? true : null, onchange: e => { st.channels = e.target.checked ? st.channels.concat(p) : st.channels.filter(x => x !== p); draw(); } }), " ", PLACE[p])),
            st.channels.includes("centre") && COLOUR[a.colour] ? h("label", null, " Pop-up colour ", h("select", { "aria-label": "Pop-up colour", onchange: e => { st.colour = e.target.value; draw(); } },
              Object.entries(COLOUR).map(([k, n]) => h("option", { value: k, selected: k === st.colour ? true : null }, n)))) : null));
          if (!st.channels.length) box.append(h("p", { class: "tt-bad" }, "Pick at least one place, or untick \"Send this alert\"."));
          for (const [place, key] of Object.entries(a.channel_switches || {}))
            box.append(h("p", { class: "gw-dim" }, PLACE[place] + ": only while \u201c" + switchName(D, key) + "\u201d is on" +
              (D.switches[key] && Number(D.switches[key].value) < 1 ? " (it is off now, so nothing goes there)." : ".")));
          if (a.example && st.channels.length) box.append(mock(a.example.replace(/\|[cC][0-9A-Fa-f]{8}/g, ""), st.channels, st.colour));
        } else if (!allowed.length && a.on_off_only_reason) {
          box.append(h("p", { class: "gw-dim" }, a.on_off_only_reason));
        }
        const sameAsToday = st.enabled && (!allowed.length || (sameSet(st.channels, today.filter(p => allowed.includes(p))) && st.colour === a.colour && sameSet(today.filter(p => allowed.includes(p)), today)));
        box.append(this.buttons(a, row, () => {
          if (st.enabled && allowed.length && !st.channels.length) return null;
          if (sameAsToday && !row) return "unchanged";
          if (sameAsToday) return { alert_id: a.id, enabled: true, channels: null, colour: null };
          return { alert_id: a.id, enabled: st.enabled, channels: st.enabled && allowed.length ? st.channels : null,
            colour: st.enabled && st.channels.includes("centre") && st.colour !== a.colour ? st.colour : null };
        }, sameAsToday && !row ? "This is how it works today." : null));
      };
      draw();
      return box;
    },

    newControls(a, row) {
      const D = this.D, self = this, def = a.defaults;
      // Review round 1: a blank box means "any". With no saved row the boxes start with the catalogue's suggestion,
      // which the admin may keep or clear; a saved row is shown as saved.
      const suggested = Object.assign({}, def.filters || {}); delete suggested.item_ids;
      const f0 = Object.assign({}, row ? (row.filters || {}) : suggested);
      const st = { enabled: row ? row.enabled : false, channels: row && row.channels ? row.channels.split(",") : def.channels.slice(),
        colour: (row && row.colour) || def.colour, template: (row && row.template) || def.template, filters: f0 };
      const fl = a.filters || [];
      const qn = D.catalog.quality_names;
      const box = h("div", { class: "gw-sa-controls" });
      const firstItem = ((st.filters.item_ids || [])[0]) || (((def.filters || {}).item_ids || [])[0]);
      const sampleItem = (firstItem && D.item_names[firstItem]) || SAMPLE_ITEM[a.hook] || "Golden Gem";
      const num = (key, lo, hi, label) => h("label", null, label + " ", h("input", { type: "number", min: lo, max: hi, value: st.filters[key] || "", class: "gw-sa-num", "aria-label": label,
        onchange: e => { const n = Number(e.target.value); if (e.target.value === "" || !n) delete st.filters[key]; else st.filters[key] = n; } }));
      const qsel = (key, label) => h("label", null, label + " ", h("select", { "aria-label": label, onchange: e => { const n = Number(e.target.value); if (!n) delete st.filters[key]; else st.filters[key] = n; } },
        h("option", { value: "" }, "any"), qn.map((n, i) => (key === "min_quality" ? i >= 2 : i >= 1) ? h("option", { value: i, selected: st.filters[key] === i ? true : null }, i + " " + n) : null)));
      const draw = () => {
        GW.clear(box);
        box.append(h("label", { class: "gw-sa-toggle" }, h("input", { type: "checkbox", checked: st.enabled ? true : null, onchange: e => { st.enabled = e.target.checked; draw(); } }), " Switch this alert on"));
        const F = h("div", { class: "gw-sa-filtersbox" }, h("div", { class: "gw-dim" }, "Filters"));
        const presetItems = (def.filters || {}).item_ids || [];
        if (presetItems.length && !fl.includes("item_ids"))
          F.append(h("div", null, "Items: ", presetItems.map(i => h("span", { class: "gw-sa-chip", "data-tip-type": "item", "data-tip-id": i }, D.item_names[i] || ("Item " + i)))));
        if (fl.includes("item_ids")) {
          const ids = st.filters.item_ids || [];
          F.append(h("div", { class: "gw-sa-row" }, D.catalog.filters.item_ids + ": ",
            (ids.length ? ids : []).map(i => h("span", { class: "gw-sa-chip", "data-tip-type": "item", "data-tip-id": i }, D.item_names[i] || ("Item " + i), " ",
              h("button", { type: "button", class: "gw-btnx small", "aria-label": "Remove", onclick: () => { st.filters.item_ids = ids.filter(x => x !== i); if (!st.filters.item_ids.length) delete st.filters.item_ids; draw(); } }, "x"))),
            !ids.length && presetItems.length ? h("span", { class: "gw-dim" }, presetItems.map(i => D.item_names[i] || i).join(", ") + " (default) ") : null,
            h("button", { type: "button", class: "gw-btnx small", onclick: async () => {
              const id = await GW.pick("item", { title: "Add an item to " + a.title }); if (id == null) return;
              const n = Number(id); st.filters.item_ids = Array.from(new Set((st.filters.item_ids || []).concat(n)));
              try { D.item_names[n] = D.item_names[n] || (await GW.catalog.name("item", n)); } catch (e) { /* number only */ }
              draw();
            } }, "Add item")));
        }
        if (fl.includes("kinds")) {
          const kinds = st.filters.kinds || [];
          F.append(h("div", { class: "gw-sa-row gw-sa-kinds" }, D.catalog.filters.kinds + ": ", D.kinds.map(k => h("label", { class: "gw-sa-check" },
            h("input", { type: "checkbox", checked: kinds.includes(k) ? true : null, onchange: e => { const s = new Set(st.filters.kinds || []); e.target.checked ? s.add(k) : s.delete(k); st.filters.kinds = Array.from(s); if (!s.size) delete st.filters.kinds; } }), " " + kindName(D, k)))));
        }
        const parts = [];
        if (fl.includes("min_quality")) parts.push(qsel("min_quality", D.catalog.filters.min_quality));
        if (fl.includes("max_quality")) parts.push(qsel("max_quality", D.catalog.filters.max_quality));
        if (fl.includes("min_attributes")) parts.push(num("min_attributes", 1, 5, D.catalog.filters.min_attributes));
        if (fl.includes("min_attribute_level")) parts.push(num("min_attribute_level", 1, 99, D.catalog.filters.min_attribute_level));
        if (fl.includes("min_grade")) parts.push(num("min_grade", 1, 99, D.catalog.filters.min_grade));
        if (fl.includes("levels")) parts.push(num("min_level", 1, 255, "Player level from"), num("max_level", 1, 255, "to"));
        if (parts.length) F.append(h("div", { class: "gw-sa-row" }, parts));
        const d = def.filters || {};
        F.append(h("div", { class: "gw-dim" }, "A blank box means any. " + (fl.includes("min_quality") ? "Every item is at least Common, so the rarity list starts at " + qn[2] + ". " : "") +
          (Object.keys(d).some(k => k !== "item_ids") ? "Suggested: " + Object.keys(d).filter(k => k !== "item_ids").map(k => (D.catalog.filters[k] || k) + " " + (k.endsWith("quality") ? qn[d[k]] : d[k])).join(", ") + "." : "")));
        if (fl.includes("maps")) {
          const maps = st.filters.maps || [];
          const name = id => (D.maps.find(m => m.id === id) || {}).name || ("Map " + id);
          F.append(h("div", { class: "gw-sa-row" }, D.catalog.filters.maps + ": ",
            maps.length ? maps.map(m => h("span", { class: "gw-sa-chip" }, name(m), " ", h("button", { type: "button", class: "gw-btnx small", "aria-label": "Remove " + name(m),
              onclick: () => { st.filters.maps = maps.filter(x => x !== m); if (!st.filters.maps.length) delete st.filters.maps; draw(); } }, "x"))) : h("span", { class: "gw-dim" }, "every map "),
            h("select", { "aria-label": "Add a map", onchange: e => { const n = Number(e.target.value); if (e.target.value === "") return; st.filters.maps = Array.from(new Set(maps.concat(n))); draw(); } },
              h("option", { value: "" }, "Add a map..."), D.maps.map(m => h("option", { value: m.id }, m.name)))));
        }
        if (fl.includes("recipients"))
          F.append(h("label", null, D.catalog.filters.recipients + " ", h("select", { "aria-label": "Who sees it", onchange: e => { if (e.target.value === "everyone") delete st.filters.recipients; else st.filters.recipients = e.target.value; } },
            Object.entries(WHO).map(([k, n]) => h("option", { value: k, selected: (st.filters.recipients || "everyone") === k ? true : null }, n)))));
        box.append(F);
        box.append(h("div", { class: "gw-sa-row" }, h("span", null, "Show it in: "), ["centre", "board", "chat"].map(p => h("label", { class: "gw-sa-check" },
          h("input", { type: "checkbox", checked: st.channels.includes(p) ? true : null, onchange: e => { st.channels = e.target.checked ? st.channels.concat(p) : st.channels.filter(x => x !== p); draw(); } }), " ", PLACE[p])),
          st.channels.includes("centre") ? h("label", null, " Pop-up colour ", h("select", { "aria-label": "Pop-up colour", onchange: e => { st.colour = e.target.value; draw(); } },
            Object.entries(COLOUR).map(([k, n]) => h("option", { value: k, selected: k === st.colour ? true : null }, n)))) : null));
        const preview = h("div");
        const text = h("input", { type: "text", value: st.template, maxlength: 100, class: "gw-sa-text", "aria-label": "Text",
          oninput: e => { st.template = e.target.value; showPreview(); } });
        const showPreview = () => { GW.clear(preview).append(st.channels.length ? mock(render(st.template, qn, sampleItem), st.channels, st.colour) : h("p", { class: "tt-bad" }, "Pick at least one place.")); };
        box.append(h("div", { class: "gw-sa-row" }, h("label", null, "Text ", text),
          h("span", { class: "gw-dim", "data-help": Object.entries(D.catalog.placeholders).map(([k, v]) => k + ": " + v).join("\n") }, " Words in {braces} are filled in: " + Object.keys(D.catalog.placeholders).join(" "))));
        box.append(preview); showPreview();
        if (a.needs_filter) box.append(h("p", { class: "gw-dim" }, "This one only sends when you pick at least one item, kind, rarity or attribute count."));
        if (a.hint) box.append(h("p", { class: "gw-dim gw-sa-hint" }, a.hint));
        box.append(this.buttons(a, row, () => st.channels.length ? { alert_id: a.id, enabled: st.enabled, channels: st.channels, colour: st.colour !== def.colour ? st.colour : null,
          template: st.template.trim() && st.template.trim() !== def.template ? st.template.trim() : null, filters: st.filters } : null, null));
      };
      draw();
      return box;
    },

    buttons(a, row, body, note) {
      const D = this.D, self = this;
      const dis = !D.table || !D.writable ? true : null;
      return h("div", { class: "gw-sa-buttons" },
        h("button", { type: "button", class: "gw-btnx", disabled: dis, onclick: async () => {
          const b = body(); if (!b) { GW.status("Pick at least one place to show it.", "err"); return; }
          if (b === "unchanged") { GW.status("Nothing to save: this is how it works today.", "ok"); return; }
          b.version = D.version;
          try {
            const r = await self.ctx.api("save", b);
            if (r && r.nothing) { GW.status(r.message, "ok"); return; }
            GW.writeDone(r, a.title + " saved"); await self.reload();
          }
          catch (e) { if (await GW.writeError(e) === "conflict") await self.reload(); }
        } }, "Save"),
        row ? h("button", { type: "button", class: "gw-btnx", disabled: dis, onclick: async () => {
          try { GW.writeDone(await self.ctx.api("reset", { alert_id: a.id, version: D.version }), a.title + (a.group === "new" ? " off" : " back to today")); await self.reload(); }
          catch (e) { if (await GW.writeError(e) === "conflict") await self.reload(); }
        } }, a.group === "new" ? "Remove (off)" : "Back to today") : null,
        note ? h("span", { class: "gw-dim" }, " " + note) : null,
        row && row.updated_at ? h("span", { class: "gw-dim" }, " Changed " + String(row.updated_at).slice(0, 16).replace("T", " ")) : null);
    },

    limitsCard() {
      const D = this.D, self = this, L = D.catalog.limits, row = D.rows[L.id];
      const f = (row && row.filters) || {};
      const per = h("input", { type: "number", min: 1, max: L.per_minute_max, value: f.per_minute || L.per_minute, class: "gw-sa-num", "aria-label": "Alerts a minute" });
      const rep = h("input", { type: "number", min: 0, max: L.repeat_seconds_max, value: f.repeat_seconds == null ? L.repeat_seconds : f.repeat_seconds, class: "gw-sa-num", "aria-label": "Seconds before the same line again" });
      return h("section", { class: "gw-sa-sec" }, h("h3", null, L.title),
        h("div", { class: "gw-sa-card" + (row ? " changed" : "") }, h("p", null, L.today, " It only counts the new alerts above; the alerts sent today are never held back."),
          h("div", { class: "gw-sa-row" }, h("label", null, "At most ", per, " new alerts a minute (whole server)"), h("label", null, " and the same line not again for ", rep, " seconds")),
          h("div", { class: "gw-dim" }, "Normally " + L.per_minute + " a minute and " + L.repeat_seconds + " seconds."),
          this.buttons({ id: L.id, title: L.title, group: "limits" }, row, () => ({ alert_id: L.id, per_minute: Number(per.value), repeat_seconds: Number(rep.value) }), null)));
    },
  });
})();
