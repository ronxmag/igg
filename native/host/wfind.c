// wfind.c: the game's window search by name (0x6e9860, "find(parent, name, recursive)") done in host code. 24 Dec 2026.
// It walks a window's children in order (+0x164..+0x168), compares each name byte by byte (std::string at +0x144, inline while its
// capacity at +0x158 is below 16) and, when asked to, searches each child the same way before the next. It only reads. In Sparta it was
// 6.5 % of the time with the name getter 0x6ec320. Here the same walk runs on the live lists at every call: nothing is remembered, so
// added, removed or renamed windows cannot give an old answer. The way in is a jump in guest code (no unicorn hook) to a cave that calls
// one read-only shim, which never calls the guest. A window with another name or search function, a broken list or a very deep tree:
// the shim says "not me" and the game's own code runs from its start, which is safe because nothing was changed.
// GW_WFIND=0: off. GW_WFIND=check: both run, every answer is compared ("wfind: DIFFERENT"). GW_WFINDSTAT=1: counts in the log.
#include "gw.h"
#ifndef GW_AOT_HOST
extern void gw_flush_code(u32 a, u32 n);
#define FIND 0x6e9860u
#define NAMEOF 0x6ec320u
#define ASIDE 0xFFFFFFFFu
static u32 okvt[256];                       // class tables seen to use both standard functions (tables are constant data of the exe)
static uint64_t n_call, n_win, n_aside; static u32 aside_vt; static int stat_on;
static int std_class(u32 vt) {
  u32 *s = &okvt[(vt >> 4) & 255]; if (*s == vt) return 1;
  if (vt < 0x401000 || vt >= 0xb00000 || r32(vt + 0x7c) != NAMEOF || r32(vt + 0x50) != FIND) return 0;
  *s = vt; return 1; }
static u32 walk(u32 w, const char *name, int deep, int depth) {
  u32 b = r32(w + 0x164), e = r32(w + 0x168); if (b == e) return 0;
  if (e < b || ((e - b) & 3) || e - b > 65536 || b < 0x10000 || depth > 32) return ASIDE;
  for (; b < e; b += 4) {
    u32 c = r32(b); if (c < 0x10000 || c > 0xFFFF0000u) return ASIDE;
    u32 vt = r32(c); if (!std_class(vt)) { aside_vt = vt; return ASIDE; }
    n_win++;
    const char *s = (const char *)M + (r32(c + 0x158) < 16 ? c + 0x144 : r32(c + 0x144));
    if (*s == *name && !strcmp(s, name)) return c;
    if (deep) { u32 r = walk(c, name, deep, depth + 1); if (r) return r; }   // a hit or "not me"
  }
  return 0; }
static u32 search(void) {   // called first thing in the function: [g_esp+4] = the game's return address, then name and the recursive flag
  u32 w = 0; uc_reg_read(uc, UC_X86_REG_ECX, &w); u32 nm = r32(g_esp + 8); int deep = M[g_esp + 12] != 0;
  u32 r = nm < 0x10000 || w < 0x10000 ? ASIDE : walk(w, (const char *)M + nm, deep, 0);
  n_call++; if (r == ASIDE) n_aside++;
  if (stat_on && (n_call % 200000 == 0 || n_call == 1000 || n_call == 20000)) gw_log("wfind: %llu searches, %llu windows looked at, %llu left to the game (last class %08x)",
    (unsigned long long)n_call, (unsigned long long)n_win, (unsigned long long)n_aside, aside_vt);
  return r; }
static u32 th_find(void) { return search(); }
// check mode: th_pre keeps our answer, the game's own code runs, th_post compares. The game's search calls itself through the class
// table, so the inner searches are compared too.
static struct { u32 esp, r; } kept[64]; static int nkept; static uint64_t n_same, n_diff;
static u32 th_pre(void) { u32 r = search(); if (nkept < 64) { kept[nkept].esp = g_esp; kept[nkept].r = r; } nkept++; return 0; }
static u32 th_post(void) {   // same stack height as th_pre
  u32 a = 0; uc_reg_read(uc, UC_X86_REG_EAX, &a); if (nkept > 0) nkept--; if (nkept >= 64) return a;
  if (kept[nkept].esp != g_esp) { static int n; if (n++ < 5) gw_log("wfind: check out of step"); nkept = 0; return a; }
  if (kept[nkept].r == ASIDE) return a;
  if (kept[nkept].r == a) n_same++; else { n_diff++; if (n_diff < 20) gw_log("wfind: DIFFERENT, game %08x, ours %08x, name '%.40s'", a, kept[nkept].r, (const char *)M + r32(g_esp + 8)); }
  if ((n_same + n_diff) % 100000 == 0) gw_log("wfind: checked %llu, different %llu, left to the game %llu", (unsigned long long)(n_same + n_diff), (unsigned long long)n_diff, (unsigned long long)n_aside);
  return a; }
static u32 cv, cn;
static void put(const void *b, int n) { memcpy(M + cv + cn, b, n); cn += n; }
static void rel(u8 op, u32 to) { i32 d = (i32)(to - (cv + cn + 5)); put(&op, 1); put(&d, 4); }
void wfind_apply(void) {
  const char *e = getenv("GW_WFIND"); if (e && !strcmp(e, "0")) return; int check = e && !strcmp(e, "check"); stat_on = getenv("GW_WFINDSTAT") != NULL;
  static const u8 own[16] = {0x53,0x55,0x8d,0xa9,0x60,0x01,0,0, 0x56,0x8b,0x75,0x04,0x3b,0x75,0x08,0x57}, nam[8] = {0x83,0xb9,0x58,0x01,0,0,0x10,0x72};
  if (memcmp(M + FIND, own, 16) || memcmp(M + NAMEOF, nam, 8)) { gw_log("wfind: the search is not where expected, left alone"); return; }
  cv = heap_alloc(96, 1); cn = 0;
  if (!check) {
    rel(0xE8, thunk_alloc_named("GWHOST", "wfind", 0, th_find));   // call shim: eax = window, 0 = none, -1 = not me; ecx is kept
    put("\x83\xf8\xff\x74\x03\xc2\x08\x00", 8);                    // cmp eax,-1; je +3; ret 8
    put(own, 8); rel(0xE9, FIND + 8);                              // the replaced instructions, then the rest of the game's own code
  } else {
    u32 pre = thunk_alloc_named("GWHOST", "wfind_pre", 0, th_pre), post = thunk_alloc_named("GWHOST", "wfind_post", 0, th_post);
    u32 body = cv; put(own, 8); rel(0xE9, FIND + 8); u32 in = cv + cn;
    rel(0xE8, pre); put("\xff\x74\x24\x08\xff\x74\x24\x08", 8);    // push both arguments again
    rel(0xE8, body); rel(0xE8, post); put("\xc2\x08\x00", 3);
    M[FIND] = 0xE9; i32 d = (i32)(in - (FIND + 5)); memcpy(M + FIND + 1, &d, 4); goto done; }
  { M[FIND] = 0xE9; i32 d = (i32)(cv - (FIND + 5)); memcpy(M + FIND + 1, &d, 4); }
done:
  memset(M + FIND + 5, 0x90, 3); gw_flush_code(FIND, 16); gw_flush_code(cv, cn);
  gw_log("wfind: window search by name in host code%s", check ? ", checked against the game's own" : "");
}
#else
void wfind_apply(void) {}
#endif
