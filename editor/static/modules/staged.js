/* static/modules/staged.js - Server > Staged changes (editor overhaul, Phase 1). Backend: modules/staged.py,
   engine modules/_staging.py. Lists saves kept back (drafts, dated, queued), with Apply now / Move / Cancel. */
(function () {
  "use strict";
  const GW = window.GW, h = GW.h;
  const STATUS = { draft: "Draft", scheduled: "At a date", queued: "Next release", applied: "Applied", failed: "Failed",
    stale: "Changed since staged", cancelled: "Cancelled" };
  const LANE = { hot: "Live at once", login: "At next login", restart: "After a restart", client: "Client update" };
  const CHIP = { hot: "now", login: "now", restart: "restart", client: "never" };
  const local = iso => { if (!iso) return ""; const d = new Date(iso); return new Date(d.getTime() - d.getTimezoneOffset() * 60000).toISOString().slice(0, 16); };

  GW.module("staged", {
    async mount(el, ctx) {
      const st = { show: "open", lane: "", mod: "", text: "" };
      const bar = h("div", { class: "gw-st-bar" });
      const list = h("div", { class: "gw-st-list" });
      const foot = h("div", { class: "gw-st-foot" });
      el.append(bar, list, foot);
      let data = null;

      async function load() {
        try { data = await ctx.api("list?show=" + (st.show === "all" ? "all" : "open")); }
        catch (e) { GW.clear(list).append(h("div", { class: "tt-bad" }, e.message)); return; }
        draw();
      }
      async function act(route, body, okText) {
        try {
          const r = await ctx.api(route, body);
          GW.status(okText + (r.item && r.item.history ? ": " + r.item.history[r.item.history.length - 1].what : ""), r.item && r.item.status === "applied" ? "ok" : "warn");
        } catch (e) { GW.status(e.message, "err"); }
        load();
      }
      function filters() {
        const mods = [...new Set((data.items || []).map(i => i.module))].sort();
        const sel = (label, value, opts, on) => h("label", { class: "gw-st-f" }, label + " ",
          h("select", { onchange: e => on(e.target.value) }, opts.map(([v, t]) => h("option", { value: v, selected: v === value ? "" : null }, t))));
        GW.clear(bar).append(
          sel("Show", st.show, [["open", "Waiting (and failed)"], ["all", "Everything, with history"]], v => { st.show = v; load(); }),
          sel("Applies", st.lane, [["", "any time"], ["hot", LANE.hot], ["login", LANE.login], ["restart", LANE.restart], ["client", LANE.client]], v => { st.lane = v; draw(); }),
          sel("Page", st.mod, [["", "Every page"]].concat(mods.map(m => [m, m])), v => { st.mod = v; draw(); }),
          h("input", { type: "search", placeholder: "Find text", value: st.text, "aria-label": "Find text", oninput: e => { st.text = e.target.value.toLowerCase(); draw(); } }),
          h("button", { class: "gw-btnx small", type: "button", "data-help": "Applies every save queued for the next release, oldest first. Use it during a release, when nobody is online.",
            disabled: data.counts.queued ? null : "", onclick: async () => {
              if (!await GW.confirm({ title: "Apply " + data.counts.queued + " queued save(s) now?", message: "Each one runs its page's checks again; one that changed since it was staged is skipped and marked.", ok: "Apply queued" })) return;
              try { const r = await ctx.api("apply-queued", {}); GW.status(r.results.length + " queued save(s) handled", "ok"); } catch (e) { GW.status(e.message, "err"); }
              load();
            } }, "Apply queued (" + (data.counts.queued || 0) + ")"));
      }
      function row(i) {
        const at = h("input", { type: "datetime-local", value: local(i.at), "aria-label": "New date and time" });
        const open = ["draft", "scheduled", "queued"].includes(i.status);
        const hist = h("ol", { class: "gw-st-hist", hidden: "" }, (i.history || []).map(x => h("li", null, new Date(x.time).toLocaleString() + " · " + x.by + " · " + x.what)));
        return h("div", { class: "gw-st-row st-" + i.status },
          h("div", { class: "gw-st-main" },
            h("b", null, i.action || i.target || i.path),
            h("span", { class: "gw-dim" }, " · " + i.module + (i.target && i.action ? " · " + i.target : "")),
            h("div", { class: "gw-st-meta" },
              h("span", { class: "gw-chip " + (CHIP[i.lane] || "never"), "data-help": i.lane_text }, LANE[i.lane] || i.lane),
              h("span", { class: "gw-chip st" }, STATUS[i.status] || i.status),
              i.at_text ? h("span", null, " " + i.at_text) : null,
              i.monster_content ? h("span", { class: "gw-dim", "data-help": "Monster content: applied at once when the game server can reload monsters; otherwise after the next restart." }, " · monster content") : null,
              h("span", { class: "gw-dim" }, " · staged by " + i.actor + " " + new Date(i.created).toLocaleString()),
              i.note ? h("span", { class: "gw-dim" }, " · " + i.note) : null)),
          h("div", { class: "gw-st-act" },
            open || i.status === "failed" ? h("button", { class: "gw-btnx small", type: "button", onclick: async () => {
              if (!await GW.confirm({ title: "Apply this save now?", message: (i.action || i.path) + ". The page's checks run again; " + (i.lane_text || "") + ".", ok: "Apply now" })) return;
              act("apply", { id: i.id }, "Applied");
            } }, "Apply now") : null,
            open && i.lane !== "client" ? h("span", { class: "gw-st-move" }, at, h("button", { class: "gw-btnx small", type: "button", onclick: () => {
              if (!at.value) { GW.status("Choose a date and time first.", "warn"); return; }
              act("move", { id: i.id, when: "at", at: new Date(at.value).toISOString() }, "Moved");
            } }, "Set time")) : null,
            open && i.status !== "draft" ? h("button", { class: "gw-btnx small", type: "button", onclick: () => act("move", { id: i.id, when: "draft" }, "Kept as a draft") }, "Make draft") : null,
            open && i.status !== "queued" && i.lane !== "hot" ? h("button", { class: "gw-btnx small", type: "button", onclick: () => act("move", { id: i.id, when: "queue" }, "Queued") }, "Queue for release") : null,
            open || i.status === "failed" || i.status === "stale" ? h("button", { class: "gw-btnx small danger", type: "button", onclick: async () => {
              if (!await GW.confirm({ title: "Cancel this staged save?", message: "It is never applied. The page itself is unchanged.", ok: "Cancel it", danger: true })) return;
              act("cancel", { id: i.id }, "Cancelled");
            } }, "Cancel") : null,
            h("button", { class: "gw-btnx small", type: "button", onclick: () => { hist.hidden = !hist.hidden; } }, "History")),
          hist);
      }
      function draw() {
        filters();
        const items = (data.items || []).filter(i => (!st.lane || i.lane === st.lane) && (!st.mod || i.module === st.mod) &&
          (!st.text || JSON.stringify([i.action, i.target, i.module, i.note, i.actor]).toLowerCase().includes(st.text)));
        GW.clear(list);
        if (!items.length) list.append(h("p", { class: "gw-dim" }, "Nothing waiting. To keep a save back, choose it in “When to save” under the top bar before you press Save."));
        for (const i of items) list.append(row(i));
        GW.clear(foot).append(...[
          h("p", { class: "gw-dim" }, "Dated saves are applied by the editor every 30 seconds" + (data.job.running ? " (running" + (data.job.last ? ", last check " + new Date(data.job.last).toLocaleTimeString() : "") + ")" : " (NOT running: dated saves wait until the editor restarts)") +
            (data.job.error ? ". Last problem: " + data.job.error : "") + ". Times are " + data.zone + "."),
          data.client_changes.length ? h("details", null, h("summary", null, data.client_changes.length + " client text change(s) waiting for the next client update (needs the owner's yes)"),
            h("ul", null, data.client_changes.map(c => h("li", null, (c.action || c.target || c.id) + " · " + (c.time || ""))))) : null].filter(Boolean));
      }
      await load();
    },
  });
})();
