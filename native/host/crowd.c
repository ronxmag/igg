// A crowd that appears at once, spread over several pictures (GW_CROWDSPREAD; settings.ini crowd_spread=0 = off, the exe is then left as it is).
// The original handles every waiting server message before it draws: 40 to 62 newcomers at 39 to 85 ms each = one picture of 3 to 4 s
// (Development/native-crowd-freeze/README.md). Here the game's own loop (0x4de7c0: take a message from Net.dll's queue, handle it, again until
// the queue is empty) stops early, through its own "queue is empty" exit, once "a person appears" (0x4ebc5a) has used CR_BUDGET ms of this pass
// of the main loop. The next pass goes on with the next message: same messages, same order. Only straight after such a message, only in the
// world. The longer the queue has been behind, the bigger the share: CR_BUDGET ms up to 1 s behind, then 7 ms more for every 0.1 s (250 ms at 4 s).
// After CR_CAP ms everything is handled at once, as the original does. (A plain limit of 4 s brought still pictures of 1.5 and 2.5 s back, 26 Dec.)
// Counted by passes of the main loop (0x4c12fe), not by drawn pictures, so a hidden window cannot stop the messages.
#include "gw.h"
#define CR_BUDGET 40
#define CR_CAP 6000
#define CR_NET 0x1576150    // the game's Net.dll client; its waiting messages are a vector at +0x38 .. +0x3c
extern int g_present_frames; void gw_flush_code(u32 a, u32 n); uint64_t now_us(void); u32 now_ms(void);
static uint64_t cr_t; static u32 cr_used, cr_budget = CR_BUDGET, cr_cap = CR_CAP, cr_since, cr_long, cr_most; static int cr_stop, cr_new, cr_drain, cr_trace;
static unsigned long cr_all, cr_stops, cr_capped;
static u32 cr_waiting(void) { u32 c = r32(CR_NET), b = c ? r32(c + 0x38) : 0; return b ? (r32(c + 0x3c) - b) / 4 : 0; }
static void cr_caughtup(void) { if (!cr_since) return; u32 ms = now_ms() - cr_since; if (ms > cr_long) cr_long = ms; cr_since = 0; }
static u32 CR_Pass(void) {   // once a pass of the main loop, before its messages
  if (cr_trace && (cr_since || cr_waiting())) gw_log("crowdtrace pass f=%d ms=%u waiting=%u behind=%u", g_present_frames, now_ms(), cr_waiting(), cr_since ? now_ms() - cr_since : 0);
  cr_used = 0; cr_stop = 0; return 0; }
static u32 CR_Appear(void) { cr_all++; cr_new = 1; cr_t = now_us(); return 0; }
static u32 CR_Hold(void) {   // before each message: 1 = no more in this pass
  if (cr_new) { cr_new = 0; cr_used += (u32)(now_us() - cr_t); u32 late = cr_since ? now_ms() - cr_since : 0;
    if (cr_used >= (cr_budget + (late > 1000 ? (late - 1000) * 7 / 100 : 0)) * 1000) cr_stop = 1; }
  u32 n = cr_waiting();
  if (!n) { cr_caughtup(); cr_drain = 0; return 0; }   // the original looks at the network itself
  if (!cr_stop || cr_drain || r32(0x1575f4c) != 4) return 0;
  if (!cr_since) cr_since = now_ms();
  if (now_ms() - cr_since >= cr_cap) { cr_drain = 1; cr_capped++; return 0; }
  if (n > cr_most) cr_most = n;
  cr_stops++; return 1; }
static void cr_end(void) { gw_log("crowd spread: %lu people appeared, %lu pauses, most messages waiting %u, longest behind %u ms, %lu times at the limit", cr_all, cr_stops, cr_most, cr_long, cr_capped); }
static u32 cr_code; static void b1(int v) { M[cr_code++] = (u8)v; } static void rel(u32 to) { w32(cr_code, to - (cr_code + 4)); cr_code += 4; }
static void call(const char *n, shim_fn f) { shim_register("CROWD", n, 0, f); b1(0xE8); rel(thunk_for("CROWD", n)); }
void crowd_apply(void) {
#ifndef GW_AOT_HOST
  const char *e = getenv("GW_CROWDSPREAD"); if (!memcmp(M + 0x15e3000, "GWDRESS1", 8)) {   // the game files do it themselves (see dress.c)
    int off = e && !atoi(e); if (off) w32(0x15e5000, r32(0x15e5000) | 2); gw_log("crowd spread: %s in the game files", off ? "switched off" : "done"); return; }
  if (e && !atoi(e)) { gw_log("crowd spread: off"); return; }
  static const struct { u32 a; int n; const char *b; } at[] = {{0x4c12fe, 5, "\xe8\xbd\xd4\x01\x00"}, {0x4ebc5a, 5, "\xe8\x91\x73\xf8\xff"}, {0x4de83a, 6, "\x8b\x0d\x50\x61\x57\x01"}, {0x4e36e2, 2, "\x33\xc0"}};
  for (unsigned i = 0; i < sizeof at / sizeof *at; i++) if (memcmp(M + at[i].a, at[i].b, at[i].n)) { gw_log("crowd spread: another exe (at %08x), left to the original", at[i].a); return; }
  if ((e = getenv("GW_CROWD_MS"))) cr_budget = (u32)atoi(e); if ((e = getenv("GW_CROWD_CAP"))) cr_cap = (u32)atoi(e); cr_trace = (e = getenv("GW_CROWDTRACE")) && atoi(e);
  u32 s = cr_code = heap_alloc(96, 1), to[3];
  to[0] = cr_code; call("CR_Pass", CR_Pass); b1(0xE9); rel(0x4de7c0);                                              // in place of call 0x4de7c0
  to[1] = cr_code; b1(0x51); b1(0x52); call("CR_Appear", CR_Appear); b1(0x5A); b1(0x59); b1(0xE9); rel(0x472ff0);  // ecx, edx = its arguments
  to[2] = cr_code; call("CR_Hold", CR_Hold); b1(0x85); b1(0xC0); b1(0x0F); b1(0x85); rel(0x4e36e2);                // test; jnz the "queue is empty" exit
  for (int i = 0; i < 6; i++) b1((u8)at[2].b[i]); b1(0xE9); rel(0x4de840);
  for (int i = 0; i < 3; i++) { cr_code = at[i].a; b1(i == 2 ? 0xE9 : 0xE8); rel(to[i]); if (i == 2) b1(0x90); gw_flush_code(at[i].a, at[i].n); }
  gw_flush_code(s, 96); atexit(cr_end); gw_log("crowd spread on: %u ms a pass, at most %u ms behind", cr_budget, cr_cap);
#endif
}
