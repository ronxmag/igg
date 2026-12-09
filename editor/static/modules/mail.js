/* static/modules/mail.js - Mail: player letters for GMs. Backend: modules/mail.py.
   Search letters by sender or recipient, open one, delete it, send a GM letter, see the busiest senders this week.
   Times are Brisbane (AEST, UTC+10). The game reads letters at /mail and world entry; nothing is pushed from here.
   With step C (r.parcels / L.parcels) each letter also shows, read-only, the silver and items it carried and whether
   they were collected, are still waiting (items in the post) or went back to the sender. */
(function () {
  "use strict";
  const GW = window.GW, h = GW.h;
  let active = null;
  const charLink = (id, name) => id ? h("a", { href: "#/character/" + id, "data-help": "Open " + (name || "this character") + " in the Character editor." }, name || "#" + id) : h("span", null, name || "-");
  const kindText = { player: "player", gm: "GM", system: "system", returned: "returned" };
  const silverText = n => Number(n || 0).toLocaleString("en-AU") + " Silver";

  GW.module("mail", {
    async mount(el, ctx) {
      const session = {}; active = session;
      let O = null, state = { name: "", who: "any", all: false, page: 1 }, busy = false;
      const head = h("div", { class: "gw-ml-head" });
      const results = h("div", { class: "gw-ml-results" });
      const reader = h("div", { class: "gw-ml-reader" });
      const sendBox = h("div", { class: "gw-ml-section" });
      const topBox = h("div", { class: "gw-ml-section" });
      el.append(head, h("div", { class: "gw-ml-section" }, h("h3", null, "Letters"), searchBar(), results, reader), sendBox, topBox);

      function searchBar() {
        const name = h("input", { type: "search", placeholder: "Sender or recipient name", "aria-label": "Name", value: state.name,
          onkeydown: e => { if (e.key === "Enter") { e.preventDefault(); go(); } } });
        const who = h("select", { "aria-label": "Search in" },
          h("option", { value: "any" }, "From or to"), h("option", { value: "from" }, "From (sender)"), h("option", { value: "to" }, "To (recipient)"));
        const all = h("input", { type: "checkbox", "aria-label": "Include deleted and expired letters" });
        function go() { state = { name: name.value.trim(), who: who.value || "any", all: !!all.checked, page: 1 }; search(); }
        return h("div", { class: "gw-ml-row" }, name, who,
          h("label", { "data-help": "Also list letters a player or a GM deleted, and letters that expired under the old 30-day rule (before 7 Dec 2026)." }, all, " include deleted and expired"),
          h("button", { type: "button", class: "gw-btnx", onclick: go }, "Search"));
      }

      async function load() {
        try { O = await ctx.api("overview"); } catch (e) { if (active === session) GW.clear(head).append(h("p", { class: "tt-bad", role: "alert" }, e.message)); return; }
        if (active !== session) return;
        drawHead(); drawSend(); drawTop();
        if (O.ready) await search();
        else GW.clear(results);
      }

      function drawHead() {
        GW.clear(head);
        if (!O.ready) { head.append(h("p", { class: "gw-ml-warn", role: "status" }, O.reason)); return; }
        const c = O.counts || {};
        head.append(
          h("p", null, (c.shown || 0) + " letters in mailboxes now, " + (c.week || 0) + " written in the last 7 days, " + (c.all || 0) + " kept in all. Times are Brisbane time."),
          h("p", { class: "gw-dim" }, "Player letters: " + (O.switch === true ? "on" : O.switch === false ? "off" : "unknown") + ". Change it on ",
            h("a", { href: "#/rates" }, "Server rates"), ". GM letters are kept either way; players can only read them while it is on."),
          O.writable ? null : h("p", { class: "gw-ml-warn", role: "status" }, O.reason));
      }

      async function search() {
        if (!O || !O.ready) return;
        const qs = "name=" + encodeURIComponent(state.name) + "&who=" + encodeURIComponent(state.who) + "&all=" + (state.all ? 1 : 0) + "&page=" + state.page;
        let r;
        try { r = await ctx.api("search?" + qs); } catch (e) { if (active === session) GW.clear(results).append(h("p", { class: "tt-bad", role: "alert" }, e.message)); return; }
        if (active !== session) return;
        drawResults(r);
      }

      function drawResults(r) {
        GW.clear(results);
        const rows = r.rows || [];
        if (!rows.length) { results.append(h("p", { class: "gw-dim" }, state.name ? "No letters match " + state.name + "." : "No letters yet.")); return; }
        const pages = Math.max(1, Math.ceil(r.total / r.size));
        const heads = ["#", "Date", "From", "To", "Kind", "Subject", "Read", "Deleted", "Kept"].concat(r.parcels ? ["Silver", "Items", "In the post"] : []);
        results.append(h("table", { class: "gw-ml-table" },
          h("thead", null, h("tr", null, heads.map(t => h("th", null, t)))),
          h("tbody", null, rows.map(x => h("tr", { class: x.shown ? "" : "gw-ml-gone" },
            h("td", null, h("button", { type: "button", class: "gw-btnx small", "aria-label": "Open letter " + x.id, onclick: () => open(x.id) }, String(x.id))),
            h("td", null, x.created || ""),
            h("td", null, x.sender_id ? charLink(x.sender_id, x.sender_name) : x.sender_name),
            h("td", null, charLink(x.recipient_id, x.recipient)),
            h("td", null, kindText[x.kind] || x.kind),
            h("td", null, x.subject),
            h("td", null, x.read_at ? "yes" : "no"),
            h("td", null, x.deleted_at ? "by " + x.deleted_by : ""),
            h("td", null, x.shown ? "yes" : "-"),
            r.parcels ? [h("td", null, (x.silver || (x.post && x.post.silver_sum)) ? silverText(x.silver || x.post.silver_sum) : ""),
              h("td", null, x.post && x.post.items ? String(x.post.items) : ""),
              h("td", null, x.post_state || "")] : null)))),
          h("div", { class: "gw-ml-row" },
            h("span", { class: "gw-dim" }, r.total + " letter" + (r.total === 1 ? "" : "s") + ", page " + r.page + " of " + pages),
            h("button", { type: "button", class: "gw-btnx small", disabled: r.page <= 1 ? true : null, onclick: () => { state.page = r.page - 1; search(); } }, "Newer"),
            h("button", { type: "button", class: "gw-btnx small", disabled: r.page >= pages ? true : null, onclick: () => { state.page = r.page + 1; search(); } }, "Older")));
      }

      async function open(id) {
        let L;
        try { L = await ctx.api("letter/" + id); } catch (e) { GW.status ? GW.status(e.message, "err") : null; return; }
        if (active !== session) return;
        GW.clear(reader).append(h("div", { class: "gw-ml-letter" },
          h("h4", null, "Letter #" + L.id + ": " + L.subject),
          h("p", null, "From ", L.sender_id ? charLink(L.sender_id, L.sender_name) : h("b", null, L.sender_name),
            L.sender_now && L.sender_now !== L.sender_name ? " (now called " + L.sender_now + ")" : "",
            " to ", charLink(L.recipient_id, L.recipient), " · ", kindText[L.kind] || L.kind,
            L.postage ? " · postage " + L.postage + " Silver" : ""),
          h("p", { class: "gw-dim" }, "Written " + L.created + " · " + (L.read ? "read " + L.read : "not read yet") + " · " +
            (L.deleted ? "deleted " + L.deleted + " by " + L.deleted_by : L.shown ? "kept (letters never expire)" : "expired " + L.expires)),
          h("pre", { class: "gw-ml-body" }, L.body),
          L.parcels ? attachments(L) : null,
          h("div", { class: "gw-ml-row" },
            L.deleted_at || !O.writable ? null : h("button", { type: "button", class: "gw-btnx danger", disabled: busy ? true : null, onclick: () => del(L) }, "Delete letter"),
            h("button", { type: "button", class: "gw-btnx small", onclick: () => GW.clear(reader) }, "Close"))));
      }

      function attachments(L) {
        const rows = L.attachments || [];
        const box = h("div", { class: "gw-ml-post", "data-help": "Read-only. Silver and items sent with this letter wait in the Prize Chest until collected; if the recipient is gone, or the sender recalls the unread letter, they go back to the sender." },
          h("h4", null, "In the post"));
        if (!rows.length) { box.append(h("p", { class: "gw-dim" }, "Nothing attached.")); return box; }
        box.append(h("p", { class: "gw-dim" }, (L.silver ? "Silver sent: " + silverText(L.silver) + ". " : L.post && L.post.silver_sum ? "Silver: " + silverText(L.post.silver_sum) + ". " : "") +
          (L.returned ? "Returned to the sender " + L.returned + "." : "")));
        box.append(h("table", { class: "gw-ml-table" },
          h("thead", null, h("tr", null, ["What", "Status"].map(t => h("th", null, t)))),
          h("tbody", null, rows.map(a => h("tr", null, h("td", null, a.what), h("td", null, a.state))))));
        return box;
      }

      async function del(L) {
        if (busy) return;
        const ok = await GW.confirm({ title: "Delete this letter?", danger: true, ok: "Delete",
          message: "Letter #" + L.id + " from " + L.sender_name + " to " + (L.recipient || "#" + L.recipient_id) + " leaves the player's mailbox. It stays in the database marked as deleted by a GM, and Undo in the change log brings it back." });
        if (!ok || active !== session) return;
        busy = true;
        try { const r = await ctx.api("letter/" + L.id + "/delete", {}); GW.writeDone(r, "Letter #" + L.id + " deleted"); await open(L.id); await search(); }
        catch (e) { if (await GW.writeError(e) === "conflict") await search(); }
        finally { busy = false; }
      }

      function drawSend() {
        GW.clear(sendBox).append(h("h3", null, "Send a GM letter"));
        if (!O.ready) return;
        const lim = O.limits;
        const to = h("input", { type: "text", "aria-label": "To", placeholder: "Character name", maxlength: 32 });
        const from = h("input", { type: "text", "aria-label": "From", value: "GM", maxlength: lim.sender });
        const subject = h("input", { type: "text", "aria-label": "Subject", maxlength: lim.subject, class: "gw-ml-wide" });
        const body = h("textarea", { "aria-label": "Text", maxlength: lim.body, rows: 5, class: "gw-ml-wide" });
        const out = h("div", { class: "gw-ml-result", role: "status" });
        const send = h("button", { type: "button", class: "gw-btnx", disabled: O.writable ? null : true, onclick: async () => {
          if (busy) return;
          busy = true; send.disabled = true; GW.clear(out);
          try {
            const r = await ctx.api("send", { to: to.value, sender_name: from.value, subject: subject.value, body: body.value });
            GW.writeDone(r, "GM letter sent to " + r.recipient.name);
            out.append(h("p", null, "Sent to ", charLink(r.recipient.id, r.recipient.name), " as \"" + r.sent.subject + "\" from " + r.sent.sender_name + ". " + r.note +
              (r.full ? " Their mailbox now holds " + r.inbox + " letters, more than the " + lim.mailbox + " players can fill it with." : "")));
            subject.value = ""; body.value = "";
            await search();
          } catch (e) { out.append(h("p", { class: "tt-bad", role: "alert" }, e.message)); }
          finally { busy = false; send.disabled = O.writable ? null : true; }
        } }, "Send letter");
        sendBox.append(
          h("p", { class: "gw-dim" }, "One character by name. Plain letters, numbers and punctuation only: other characters and the bar sign become spaces. Subject up to " +
            lim.subject + ", text up to " + lim.body + " characters. Letters never expire. " + O.note),
          h("div", { class: "gw-ml-row" }, h("label", null, "To ", to), h("label", { "data-help": "The name the player sees as the sender. Up to 32 characters." }, "From ", from)),
          h("div", { class: "gw-ml-row" }, h("label", { class: "gw-ml-wide" }, "Subject ", subject)),
          h("div", { class: "gw-ml-row" }, h("label", { class: "gw-ml-wide" }, "Text ", body)),
          h("div", { class: "gw-ml-row" }, send, O.switch === false ? h("span", { class: "gw-ml-warn" }, "Player letters are off, so nobody can read this until it is turned on (",
            h("a", { href: "#/rates" }, "Server rates"), ").") : null), out);
      }

      function drawTop() {
        GW.clear(topBox).append(h("h3", null, "Top senders in the last " + ((O.limits || {}).top_days || 7) + " days"));
        if (!O.ready) return;
        const rows = O.top || [];
        if (!rows.length) { topBox.append(h("p", { class: "gw-dim" }, "Nobody sent a letter this week.")); return; }
        topBox.append(h("table", { class: "gw-ml-table gw-ml-top" },
          h("thead", null, h("tr", null, ["Sender", "Kind", "Letters", "Different recipients", ""].map(t => h("th", null, t)))),
          h("tbody", null, rows.map(t => h("tr", null, h("td", null, t.sender_name), h("td", null, kindText[t.kind] || t.kind),
            h("td", null, String(t.letters)), h("td", null, String(t.recipients)),
            h("td", null, h("button", { type: "button", class: "gw-btnx small", onclick: () => { state = { name: t.sender_name, who: "from", all: true, page: 1 }; search(); } }, "Show letters")))))));
      }

      session.stop = GW.on ? GW.on("change", () => { if (!busy && O && O.ready) search(); }) : null;
      await load();
    },
    unmount() { if (active && active.stop) active.stop(); active = null; }
  });
})();
