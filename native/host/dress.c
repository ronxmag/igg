// Dressing people who come into view (GW_FASTDRESS; settings.ini fast_dress=0 = off, the exe is then left as it is).
// The original gives a newcomer the figure of somebody who left (chosen by gender only) and puts the new parts on through a queue, 5 parts
// a frame, about 19 a person: until his turn he wears the other one's hair, clothes and weapon (Development/native-mixed-looks/README.md).
// Here: 1. while somebody waits for parts the queue may use more of the frame, in the game's own order; 2. a newcomer's body stays as
// transparent as the game itself makes it in his first frame (+0x5c4, its own fade-in: 1 = unseen) until none of his parts is waiting,
// DR_CAP ms at most; then the game's fade goes on from where it would have been. Nothing else of him is touched: he is in the game's lists
// from the first moment (name, target, clicks). Only the "player appears" message (0x472ff0) does this. Never: your own character (another
// caller), NPCs and monsters (other messages), changes on somebody in view. Somebody who comes back to the same spot (DR_NEAR) in less
// than DR_BACK ms was just seen there: DR_CAPBACK ms at most for him, and he comes back almost solid at once. (Our server takes a player away
// and brings him back whenever he changes equipment; the original then fades him in again from nothing.)
// Game files with this in the exe itself (native/client-tools/dress, from the client after 1.5.41): the exe's own version does the work, this
// one stays out, and fast_dress=0 is passed on to it. Since 28 Dec 2026 gwdress.c waits 3 s, not 1.5 s,
// and drops the parts of somebody who has left; this version, for older game files, does not.
#include "gw.h"
#include <math.h>
#define EXE_DRESS (!memcmp(M + 0x15e3000, "GWDRESS1", 8))   // section .gwdress; +0x2000: the words the exe and the host share
#define DR_CAP 1500    // of moving picture: a frame counts for DR_FRAME ms at most (while the picture stands still loading, nobody is missed)
#define DR_FRAME 250
#define DR_BACK 2000
#define DR_NEAR 12.0f
#define DR_CAPBACK 300
#define DR_MAX 256
extern int g_present_frames; void gw_flush_code(u32 a, u32 n); uint64_t now_us(void); u32 now_ms(void);
typedef struct { u32 fig, id, vt, node, t0; int f0, seen; u32 cap, age; float would; } Dr;
static Dr dr[DR_MAX]; static int dr_n, dr_budget = -1, dr_us, dr_trace; static uint64_t dr_t0;
static struct { u32 id, t; float x, z; } dr_gone[128]; static u32 dr_ngone;
static unsigned long dr_all, dr_capped, dr_back, dr_extra; static u32 dr_long;
static float dr_step(float v) { return (float)((double)v - (double)0.025f); }   // the game's own step (0x961dd0), so the fade ends on the same value
static int dr_valid(const Dr *d) { return r32(d->fig) == d->vt && r32(d->fig + 0x248) == d->id && r32(d->fig + 0x4c) == d->node; }
static void dr_drop(int i, const char *why) { Dr *d = &dr[i]; u32 ms = now_ms() - d->t0; if (ms > dr_long) dr_long = ms;
  if (dr_trace) gw_log("looktrace shown f=%d ms=%u node=%08x why=%s after=%u hidden=1", g_present_frames, now_ms(), d->node, why, ms); dr[i] = dr[--dr_n]; }
static void dr_show(int i, const char *why) { Dr *d = &dr[i]; if (dr_valid(d)) wf(d->fig + 0x5c4, d->would); dr_drop(i, why); }
static u32 DR_Appear(void) { u32 g = ARG(0); if (!g) return 0; u32 id = r32(g + 0x248), t = now_ms(); dr_all++;
  for (int i = dr_n; i-- > 0;) if (dr[i].fig == g || (dr[i].id == id && !dr_valid(&dr[i]))) dr_show(i, "again");   // on a second figure while the first is still there: the first waits on for its own parts (client-tools/dress/gwdress.c)
  if (dr_n == DR_MAX || g == r32(0x1575eac)) return g;
  Dr *d = &dr[dr_n++]; *d = (Dr){g, id, r32(g), r32(g + 0x4c), t, g_present_frames, 0, DR_CAP, 0, 1.0f};
  for (int i = 0; i < 128; i++) if (dr_gone[i].id == id && dr_gone[i].t && t - dr_gone[i].t < DR_BACK && fabsf(rf(g + 0x280) - dr_gone[i].x) < DR_NEAR && fabsf(rf(g + 0x288) - dr_gone[i].z) < DR_NEAR) { d->cap = DR_CAPBACK; while (d->would > 0.3f) d->would = dr_step(d->would); dr_back++; break; }
  return g; }
static u32 DR_Leave(void) { u32 g = ARG(0); for (int i = dr_n; i-- > 0;) if (dr[i].fig == g) dr_drop(i, "left"); dr_gone[dr_ngone].id = r32(g + 0x248); dr_gone[dr_ngone].t = now_ms(); dr_gone[dr_ngone].x = rf(g + 0x280); dr_gone[dr_ngone].z = rf(g + 0x288); dr_ngone = (dr_ngone + 1) % 128; return 0; }
static u32 DR_Begin(void) {   // once a frame, before the queue is worked on
  uint64_t last = dr_t0; dr_t0 = now_us(); u32 dt = last ? (u32)((dr_t0 - last) / 1000) : 0;
  dr_us = dr_budget >= 0 ? dr_budget : dt > 120 ? 150000 : dt < 36 ? 12000 : (int)dt * 1000 / 3;   // a third of the last frame, 12 to 40 ms; 150 ms when it took over 120 ms
  if (!dr_n) return 0; static u8 waits[DR_MAX]; memset(waits, 0, dr_n);
  for (int i = 0; i < dr_n; i++) if (!dr[i].node) dr[i].node = r32(dr[i].fig + 0x4c);   // a new figure gets its nodes after it is made
  u32 head = r32(0x1576608), left = r32(0x157660c); for (u32 n = head ? r32(head) : 0; n && n != head && left--; n = r32(n)) { u32 nd = r32(r32(n + 8) + 4); for (int i = 0; i < dr_n; i++) if (dr[i].node == nd) { waits[i] = 1; break; } }
  for (int i = dr_n; i-- > 0;) { Dr *d = &dr[i]; if (!dr_valid(d)) { dr_drop(i, "gone"); continue; }
    if (waits[i]) d->seen = 1;
    else if (d->seen || g_present_frames - d->f0 > 3) { dr_show(i, d->seen ? "dressed" : "nothing"); continue; }
    if ((d->age += g_present_frames == d->f0 ? 0 : dt > DR_FRAME ? DR_FRAME : dt) >= d->cap) { dr_capped++; dr_show(i, "limit"); continue; }
    if (g_present_frames > d->f0 && d->would > 0.3f) d->would = dr_step(d->would); wf(d->fig + 0x5c4, 1.0f); }
  return 0; }
static u32 DR_More(void) { if (!dr_n || now_us() - dr_t0 >= (u32)dr_us) return 0; dr_extra++; return 1; }   // after 5 parts and after each one more
static void dr_end(void) { gw_log("fast dress: %lu came into view, %lu shown at the limit, %lu were back at once, longest unseen %u ms, %lu extra parts", dr_all, dr_capped, dr_back, dr_long, dr_extra); }
static void dr_exe_end(void) { u32 a = 0x15e5008; gw_log("fast dress (game files): %u came into view, %u shown at the limit, %u were back at once, longest unseen %u ms, %u extra parts; crowd: %u pauses, longest behind %u ms, %u times at the limit",
  r32(a), r32(a + 4), r32(a + 8), r32(a + 12), r32(a + 16), r32(a + 20), r32(a + 24), r32(a + 28)); }
static u32 dr_code; static void b1(int v) { M[dr_code++] = (u8)v; } static void bs(const char *s, int n) { for (int i = 0; i < n; i++) b1(s[i]); } static void rel(u32 to) { w32(dr_code, to - (dr_code + 4)); dr_code += 4; }
static u32 dr_thunk(const char *n, int args, shim_fn f) { shim_register("DRESS", n, args, f); return thunk_for("DRESS", n); }
void dress_apply(void) {
#ifndef GW_AOT_HOST
  const char *e = getenv("GW_FASTDRESS"); if (EXE_DRESS) { int off = e && !atoi(e); if (off) w32(0x15e5000, r32(0x15e5000) | 1); atexit(dr_exe_end); gw_log("fast dress: %s in the game files", off ? "switched off" : "done"); return; }
  if (e && !atoi(e)) { gw_log("fast dress: off"); return; }
  static const struct { u32 a; int n; const char *b; } at[] = {{0x4730bc, 6, "\x8b\xe8\x33\xf6\x3b\xee"}, {0x4a6d51, 5, "\x8b\x06\x8b\x50\x34"}, {0x403930, 5, "\x51\x53\x55\x56\x57"},
    {0x403d47, 12, "\x83\xc5\x01\x83\xfd\x05\x0f\x8c\xe4\xfb\xff\xff"}, {0x403937, 7, "\x83\x3d\x0c\x66\x57\x01\x00"}, {0x4a6bce, 2, "\xd9\xe8"}, {0x4a6bd6, 6, "\xd9\x9e\xc4\x05\x00\x00"}, {0x4a6813, 6, "\xd9\x86\xc4\x05\x00\x00"}, {0x961dd0, 8, "\0\0\0\xa0\x99\x99\x99\x3f"}};
  for (unsigned i = 0; i < sizeof at / sizeof *at; i++) if (memcmp(M + at[i].a, at[i].b, at[i].n)) { gw_log("fast dress: another exe (at %08x), left to the original", at[i].a); return; }
  if ((e = getenv("GW_DRESS_US"))) dr_budget = atoi(e); dr_trace = (e = getenv("GW_LOOKTRACE")) && atoi(e);
  u32 s = dr_code = heap_alloc(128, 1), s1, s2, s3, s4;
  s1 = dr_code; b1(0x50); b1(0xE8); rel(dr_thunk("DR_Appear", 1, DR_Appear)); bs(at[0].b, 6); b1(0xE9); rel(0x4730c2);   // push eax; call; the original's three; back
  s2 = dr_code; b1(0x56); b1(0xE8); rel(dr_thunk("DR_Leave", 1, DR_Leave)); bs(at[1].b, 5); b1(0xE9); rel(0x4a6d56);
  s3 = dr_code; b1(0xE8); rel(dr_thunk("DR_Begin", 0, DR_Begin)); bs(at[2].b, 5); b1(0xE9); rel(0x403935);
  s4 = dr_code; bs(at[3].b, 6); b1(0x7C); b1(8); b1(0xE8); rel(dr_thunk("DR_More", 0, DR_More)); b1(0x85); b1(0xC0); b1(0xC3); b1(0x83); b1(0xC8); b1(1); b1(0xC3);   // inc; cmp 5; jl yes; call; test; ret; yes: or eax, 1; ret
  static const u32 from[] = {0x4730bc, 0x4a6d51, 0x403930, 0x403d47}; u32 to[] = {s1, s2, s3, s4};
  for (int i = 0; i < 4; i++) { dr_code = from[i]; b1(i == 3 ? 0xE8 : 0xE9); rel(to[i]); if (i == 3) { b1(0x0F); b1(0x85); rel(0x403937); } while (dr_code < from[i] + (u32)at[i].n) b1(0x90); gw_flush_code(from[i], at[i].n); }
  gw_flush_code(s, 128); atexit(dr_end); gw_log("fast dress on");
#endif
}
