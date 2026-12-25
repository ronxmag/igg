// LIVE RESIZE (22 Dec 2026, the admin: "free size the windows and then set ui scaling"): change the game's virtual size V while it
// runs. Work happens on the game thread, in DispatchMessage of the host-private GW_MSG_RESIZE (the same safe point as
// setsync's save), never from AppKit.
#include "gw.h"
#include <math.h>

#define GW_MSG_RESIZE 0xC7A6
enum { RQ_DUMP = 1, RQ_VSIZE = 2, RQ_TEST = 3, RQ_SCAN = 4 };
extern void post_msg(u32 hwnd, u32 msg, u32 wp, u32 lp); extern u32 g_hwnd_main;

// ---------------------------------------------------------------- UI tree
#define UI_ROOT_PTR 0x1576154u   // GUIManager*; its IGUIWindow base is at +4
static u32 ui_root(void) { u32 m = r32(UI_ROOT_PTR); return m ? m + 4 : 0; }
static int kids(u32 w, u32 *out, int max) {
  u32 b = r32(w + 0x164), e = r32(w + 0x168); int n = 0; if (e < b || e - b > 4 * 4096) return 0;
  for (u32 c = b; c < e && n < max; c += 4) { u32 ch = r32(c); if (ch > 0x10000 && ch < 0xfff00000u) out[n++] = ch; }
  return n;
}
static const char *wname(u32 w) {
  static char buf[64]; u32 vt = r32(w); if (!vt) return "?";
  u32 p = gcall_this(r32(vt + 0x7c), w, 0); if (!p || p > 0xfff00000u) return "?";
  int i = 0; for (; i < 63 && M[p + i]; i++) buf[i] = (char)M[p + i]; buf[i] = 0; return buf;
}
static void dump_one(u32 w, int depth) {
  gw_log("UIDUMP %*s%08x vt=%08x %s r=%.0f,%.0f,%.0f,%.0f a=%.0f,%.0f,%.0f,%.0f o=%.0f,%.0f,%.0f,%.0f s=%.3f,%.3f,%.3f,%.3f vis=%u",
    depth * 2, "", w, r32(w), wname(w), rf(w + 0x98), rf(w + 0x9c), rf(w + 0xa0), rf(w + 0xa4), rf(w + 0xa8), rf(w + 0xac), rf(w + 0xb0), rf(w + 0xb4),
    rf(w + 0xc8), rf(w + 0xcc), rf(w + 0xd0), rf(w + 0xd4), rf(w + 0x178), rf(w + 0x17c), rf(w + 0x180), rf(w + 0x184), M[w + 0x60]);
}
static void dump_tree(u32 w, int depth, int maxdepth) {
  dump_one(w, depth); if (depth >= maxdepth) return;
  u32 k[512]; int n = kids(w, k, 512); for (int i = 0; i < n; i++) dump_tree(k[i], depth + 1, maxdepth);
}

static u32 find_top(const char *name) {
  u32 r = ui_root(), k[1024]; if (!r) return 0; int n = kids(r, k, 1024);
  for (int i = 0; i < n; i++) if (!strcmp(wname(k[i]), name)) return k[i];
  return 0;
}
static u32 scratch(void) { static u32 s; if (!s) s = heap_alloc(64, 1); return s; }
static void set_pos(u32 w, float x, float y) { u32 p = scratch(); wf(p, x); wf(p + 4, y); gcall_this(r32(r32(w) + 0x94), w, 1, p); }
static void ui_test(void) {
  const char *names[] = {"SystemBar", "LevelExp", "SkillUI"};
  for (int i = 0; i < 3; i++) { u32 w = find_top(names[i]); if (!w) continue; gw_log("UITEST %s before", names[i]); dump_tree(w, 1, 3);
    set_pos(w, rf(w + 0xa0) - 100, rf(w + 0x98) - 50); gw_log("UITEST %s after set_pos(-100,-50)", names[i]); dump_tree(w, 1, 3); }
}
// ---------------------------------------------------------------- render half
#define G_CAMERA 0x1576168u   // main camera (ctor 0x76d7xx: +0xa0 fov, +0xa4 aspect, +0xa8 near, +0xac far, +0x21 dirty)
#define G_RWIN 0x1576164u     // D3D9 render window (add_viewport = vtbl+0x24; viewports in a map at +4)
#define CAM_SET_ASPECT 0x76e2b0u
#define VP_VTBL 0x93dd8cu     // Viewport: +4 camera, +8 render target, +0xc left, +0x10 top, +0x14 width, +0x18 height (ints)
#define UISC 0x9c3e00u        // "UISC", Vw, Vh (client 1.4.0+ UI-scale block; read by mouse scale, picking, login art)
#define MOUSE_SX 0x9c95f8u    // floats: V / client
#define CLIENT_W 0x15b91b0u   // floats: client size as WM_SIZE saw it (+8/+0xc: the previous one)
static int g_vw, g_vh;        // the guest's current virtual size
static int g_live;            // a resize has happened: the anchor table, new-window scan and Lua translation are on
extern void gw_flush_code(u32 a, u32 n);
static u32 g_viewport;
static u32 find_viewport(void) {
  u32 cam = r32(G_CAMERA), rw = r32(G_RWIN); if (!cam) return 0;
  if (g_viewport && r32(g_viewport) == VP_VTBL && r32(g_viewport + 4) == cam) return g_viewport;
  // only memory in use: until 0.8.9 this read every address from 0x400000 up, and the 326 MB nobody uses between the program
  // and its heap counted as the app's memory from then on (first resize: +340 MB)
  u32 lo, hi; g_viewport = 0;
  for (int i = 0; !g_viewport && guest_used_range(i, &lo, &hi); i++)
    for (u32 a = lo; a + 0x20 < hi; a += 4) if (r32(a) == VP_VTBL && r32(a + 4) == cam && r32(a + 8) == rw) { g_viewport = a; break; }
  gw_log("resize: viewport %08x (camera %08x, window %08x)", g_viewport, cam, rw); return g_viewport;
}
static void set_rect(u32 w, float l, float t, float r, float b) {
  wf(w + 0x98, t); wf(w + 0x9c, b); wf(w + 0xa0, l); wf(w + 0xa4, r); gcall_this(r32(r32(w) + 0x48), w, 0);
}
// ---------------------------------------------------------------- layout half: the anchor table
// Every element of the client's UI layout sets is an exact straight line in V (checked over all 12 sets and stock 1024x768,
// 159,062 rects, none off by more than 2 px): left/right = a + kx * Vw, top/bottom = a + ky * Vh. The slopes are read at
// start from two complete sets (UISets/1280x720 and 3840x2160) and keyed by the element's name path (Top/Child/...; the
// 7,032 paths are unique, XML and Base copies agree). A resize moves every window by slope x (Vnew - Vold): the same place
// the set for Vnew would give it, and a window the player dragged keeps its offset.
#include <dirent.h>
#include <unistd.h>
#include <ctype.h>
typedef struct { char *path; float a[4], k[4]; int state; } Anchor;   // a: rect in set A; k: slope per pixel of Vw (l, r) / Vh (t, b)
typedef struct { Anchor *e; int cap, n; } Tab;
static Tab gtab; static int tab_ready;
static unsigned hstr(const char *s) { unsigned h = 2166136261u; while (*s) h = (h ^ (unsigned char)*s++) * 16777619u; return h; }
static Anchor *tfind(Tab *t, const char *path, int add) {
  if (!t->cap) { if (!add) return NULL; t->cap = 16384; t->e = calloc(t->cap, sizeof *t->e); }
  for (unsigned i = hstr(path) & (t->cap - 1);; i = (i + 1) & (t->cap - 1)) {
    if (!t->e[i].path) { if (!add || t->n > t->cap * 3 / 4) return NULL; t->e[i].path = strdup(path); t->n++; return &t->e[i]; }
    if (!strcmp(t->e[i].path, path)) return &t->e[i]; }
}
static void tclear(Tab *t) { for (int i = 0; i < t->cap; i++) free(t->e[i].path); free(t->e); memset(t, 0, sizeof *t); }
static Anchor *tab_find(const char *path, int add) { return tfind(&gtab, path, add); }
// a small XML walk: the element name path and each element's Rectangle="l,t,r,b" (UIConfig, the files' root, left out)
typedef void (*rect_fn)(const char *path, const int r[4], void *u);
static void xml_rects(const char *s, rect_fn fn, void *u) {
  char stack[24][64]; int depth = 0; char path[1700];
  for (const char *p = s; (p = strchr(p, '<'));) {
    if (!strncmp(p, "<!--", 4)) { const char *e = strstr(p, "-->"); if (!e) return; p = e + 3; continue; }
    if (p[1] == '?' || p[1] == '!') { p++; continue; }
    if (p[1] == '/') { const char *n = p + 2; if (depth && !strncmp(n, stack[depth - 1], strlen(stack[depth - 1]))) depth--; p += 2; continue; }
    const char *n = p + 1; int nl = 0; while (n[nl] && (isalnum((unsigned char)n[nl]) || n[nl] == '_' || n[nl] == '.' || n[nl] == '-')) nl++;
    const char *e = n + nl; int q = 0; while (*e && (q || *e != '>')) { if (*e == '"') q = !q; e++; } if (!*e) return;
    if (!nl || nl > 63) { p = e + 1; continue; }
    int selfc = e[-1] == '/'; char name[64]; memcpy(name, n, nl); name[nl] = 0;
    if (strcmp(name, "UIConfig")) {
      const char *rr = n; int r[4], have = 0;
      while ((rr = strstr(rr, "Rectangle=\"")) && rr < e) { const char *pre = rr - 1;   // whole attribute name only (not MoveRectangle)
        if (*pre == ' ' || *pre == '\t' || *pre == '\n' || *pre == '\r') { have = sscanf(rr + 11, " %d , %d , %d , %d", &r[0], &r[1], &r[2], &r[3]) == 4; break; }
        rr += 11; }
      path[0] = 0; for (int i = 0; i < depth; i++) { strcat(path, stack[i]); strcat(path, "/"); } strcat(path, name);
      if (have) fn(path, r, u);
      if (!selfc && depth < 24) strcpy(stack[depth++], name);
    }
    p = e + 1;
  }
}
static void walk_xml(const char *dir, void (*each)(const char *file, void *u), void *u) {
  DIR *d = opendir(dir); if (!d) return; struct dirent *de;
  while ((de = readdir(d))) { if (de->d_name[0] == '.') continue; char p[2048]; snprintf(p, sizeof p, "%s/%s", dir, de->d_name);
    size_t l = strlen(de->d_name);
    if (de->d_type == DT_DIR) walk_xml(p, each, u); else if (l > 4 && !strcasecmp(de->d_name + l - 4, ".xml")) each(p, u); }
  closedir(d);
}
static char *slurp(const char *f) { FILE *fp = fopen(f, "rb"); if (!fp) return NULL; fseek(fp, 0, SEEK_END); long n = ftell(fp); fseek(fp, 0, SEEK_SET);
  char *b = malloc(n + 1); if (fread(b, 1, n, fp) != (size_t)n) n = 0; b[n] = 0; fclose(fp); return b; }
#define SET_A_W 1280
#define SET_A_H 720
#define SET_B_W 3840
#define SET_B_H 2160
// each layout file of set A is paired with the same file of set B (the XML and Base folders hold copies that may differ)
static int tab_pass, tab_conflicts, tab_files; static Tab ftab; static char tab_dirb[1200]; static size_t tab_dira_len;
static void tab_rect(const char *path, const int r[4], void *u) {
  (void)u; Anchor *a = tfind(&ftab, path, tab_pass == 0); if (!a) return;
  if (tab_pass == 0) { if (!(a->state & 1)) { for (int i = 0; i < 4; i++) a->a[i] = r[i]; a->state |= 1; } return; }
  if (!(a->state & 1) || (a->state & 2)) return;
  for (int i = 0; i < 4; i++) a->k[i] = (r[i] - a->a[i]) / (i % 2 == 0 ? (float)(SET_B_W - SET_A_W) : (float)(SET_B_H - SET_A_H));
  a->state |= 2;
}
static void tab_file(const char *fa, void *u) {
  char fb[2400]; snprintf(fb, sizeof fb, "%s%s", tab_dirb, fa + tab_dira_len);
  char *ba = slurp(fa), *bb = slurp(fb);
  if (ba && bb) { tab_pass = 0; xml_rects(ba, tab_rect, u); tab_pass = 1; xml_rects(bb, tab_rect, u); tab_files++;
    for (int i = 0; i < ftab.cap; i++) { Anchor *f = &ftab.e[i]; if (!f->path || f->state != 3) continue;
      Anchor *g = tfind(&gtab, f->path, 1); if (!g) continue;
      if (g->state == 3) { for (int j = 0; j < 4; j++) if (fabsf(g->k[j] - f->k[j]) > 0.002f) { tab_conflicts++; break; } continue; }
      memcpy(g->a, f->a, sizeof g->a); memcpy(g->k, f->k, sizeof g->k); g->state = 3; } }
  free(ba); free(bb); tclear(&ftab);
}
static void tab_load(void) {
  if (tab_ready) return; tab_ready = -1;
  char da[1200]; snprintf(da, sizeof da, "%s/UISets/%dx%d", g_client_dir, SET_A_W, SET_A_H); snprintf(tab_dirb, sizeof tab_dirb, "%s/UISets/%dx%d", g_client_dir, SET_B_W, SET_B_H);
  tab_dira_len = strlen(da); walk_xml(da, tab_file, NULL);
  if (gtab.n > 100) tab_ready = 1;
  gw_log("resize: anchor table %d paths from %d file pairs (%d paths differ between copies; first kept), %s and %s%s", gtab.n, tab_files, tab_conflicts, da, tab_dirb,
    tab_ready == 1 ? "" : ": too few, edge heuristic instead");
}
// fallback (no UISets in the client): a root window sticks to the nearer edge, or the centre, or stretches over the axis
static float frac_of(float lo, float hi, float span) {
  if (hi - lo >= span * 0.95f) return -1;
  if (hi <= span * 0.42f) return 0; if (lo >= span * 0.58f) return 1; float c = (lo + hi) / 2; return c < span * 0.4f ? 0 : c > span * 0.6f ? 1 : 0.5f;
}
// Edit boxes (vtables 0x921194 / 0x921654) keep a caret index at +0x214. Moving one runs its caret update (slot 0x3c,
// 0x703e60): it copies the text (VC8 std::wstring at +0x54, size +0x68), or for a password box (mask character at +0x20d)
// a ONE-character string of the mask, cuts it at the caret and measures it. A password box with 2+ characters typed
// therefore fails the CRT range check and ends in the game's crash handler: a game bug the game never meets, because it
// never moves the login form. Around our moves the caret is held inside the measured string and then put back.
static struct { u32 w, caret; } held[256]; static int nheld;
static void hold_edits(u32 w, int depth) {
  u32 vt = r32(w);
  if (vt == 0x921194u || vt == 0x921654u) { u32 c = r32(w + 0x214), lim = M[w + 0x20d] ? 1 : r32(w + 0x68);
    if (c > lim && nheld < 256) { held[nheld].w = w; held[nheld].caret = c; nheld++; w32(w + 0x214, lim); } }
  if (depth > 12) return;
  u32 k[512]; int c = kids(w, k, 512); for (int i = 0; i < c; i++) hold_edits(k[i], depth + 1);
}
static void release_edits(void) { for (int i = 0; i < nheld; i++) w32(held[i].w + 0x214, held[i].caret); if (nheld) gw_log("resize: %d edit carets held during the move", nheld); nheld = 0; }
static int moved_n, seen_n;
#define VT_MSGLAYER 0x91f90cu   // the full-screen message-box layer: the game sizes it; its boxes sit in it where the start layout put them
// A move is rounded, never a size: the menu's buttons are drawn at 90 % (36 wide = 32.4), and the game draws a button whose
// size was rounded (32) shifted by that ratio (25 Dec: menu buttons out of place after a start at a remembered size).
static void rz_edges(float a, float b, float *na, float *nb) {
  float d = *na - a, e = *nb - b;
  if (fabsf(d - e) < 0.01f) { d = roundf(d); *na = a + d; *nb = b + d; } else { *na = roundf(*na); *nb = roundf(*nb); }
}
static void move_by(u32 w, const char *path, int depth, float dw, float dh, int top, float ow, float oh) {
  if (r32(w) == VT_MSGLAYER && depth < 16) { u32 k[64]; int n = kids(w, k, 64); char cp[1700];
    for (int i = 0; i < n; i++) { snprintf(cp, sizeof cp, "%s/%s", path, wname(k[i])); move_by(k[i], cp, depth + 1, dw, dh, 1, ow, oh); }
    return; }
  float t = rf(w + 0x98), b = rf(w + 0x9c), l = rf(w + 0xa0), r = rf(w + 0xa4), nl = l, nt = t, nr = r, nb = b; seen_n++;
  Anchor *a = tab_ready == 1 ? tab_find(path, 0) : NULL;   // (every entry has state 3)
  if (a && a->state == 3) { nl = l + a->k[0] * dw; nt = t + a->k[1] * dh; nr = r + a->k[2] * dw; nb = b + a->k[3] * dh;
    // the design rect (+0xc8 top, bottom, left, right) moves too: windows with a bar scale (SkillUI, SystemBar: 1.1) are
    // placed again from it every frame, scaled about its corner
    float o[4] = {rf(w + 0xc8) + a->k[1] * dh, rf(w + 0xcc) + a->k[3] * dh, rf(w + 0xd0) + a->k[0] * dw, rf(w + 0xd4) + a->k[2] * dw};
    for (int i = 0; i < 4; i++) wf(w + 0xc8 + 4 * i, roundf(o[i])); }
  else if (top && !a) { float fx = frac_of(l, r, ow), fy = frac_of(t, b, oh);
    if (fx < 0) nr = r + dw; else { nl += fx * dw; nr += fx * dw; }
    if (fy < 0) nb = b + dh; else { nt += fy * dh; nb += fy * dh; }
    // and its design rect, by the same amounts (the message-box layer centres its box in it)
    float o[4] = {rf(w + 0xc8) + (nt - t), rf(w + 0xcc) + (nb - b), rf(w + 0xd0) + (nl - l), rf(w + 0xd4) + (nr - r)};
    for (int i = 0; i < 4; i++) wf(w + 0xc8 + 4 * i, roundf(o[i])); }
  if (depth <= 1 && getenv("GW_RESIZE_LOG")) gw_log("resize: %s %s rect %.0f,%.0f,%.0f,%.0f -> %.0f,%.0f,%.0f,%.0f%s", path, a ? (a->state == 3 ? "table" : "half") : top ? "heuristic" : "none",
    l, t, r, b, nl, nt, nr, nb, a ? "" : "");
  rz_edges(l, r, &nl, &nr); rz_edges(t, b, &nt, &nb);
  if (nl != l || nr != r || nt != t || nb != b) { set_rect(w, nl, nt, nr, nb); moved_n++; }
  if (depth >= 16) return;
  u32 k[512]; int n = kids(w, k, 512); char cp[1700];
  for (int i = 0; i < n; i++) { snprintf(cp, sizeof cp, "%s/%s", path, wname(k[i])); move_by(k[i], cp, depth + 1, dw, dh, 0, ow, oh); }
}
// the root's windows, each with the V it was laid out for (a window made after a resize comes from the layout files, i.e.
// at the start size g_base); a new one is moved from there on the next scan
static struct { u32 w; int vw, vh; float kx, ky; } known[2048]; static int nknown; static int g_bw, g_bh;
static int known_at(u32 w) { for (int i = 0; i < nknown; i++) if (known[i].w == w) return i; return -1; }
// UI-ROBUST: after a resize every window that fits must be wholly on screen, as gwdisplay.dll does (gwresize.c rz_keep_in,
// tested in client-tools/gwdisplay/test/test_start.c; keep the two alike). A window moves by its own anchor edge, so one the
// player dragged to the far corner of a big window was lost when the window was made smaller. Backgrounds, screen-wide
// message bands, the mouse layer and 1x1 tick windows are left alone.
static int keep_in(u32 w, int vw, int vh) {
  if (r32(w) == VT_MSGLAYER) return 0;
  float t = rf(w + 0x98), b = rf(w + 0x9c), l = rf(w + 0xa0), r = rf(w + 0xa4), ww = r - l, hh = b - t, dx = 0, dy = 0;
  if (ww <= 2 || hh <= 2 || ww >= vw * 0.9f || hh > vh) return 0;
  if (l < 0) dx = -l; else if (r > vw) dx = vw - r;
  if (t < 0) dy = -t; else if (b > vh) dy = vh - b;
  if (dx == 0 && dy == 0) return 0;
  dx = roundf(dx); dy = roundf(dy);
  float o[4] = {rf(w + 0xc8) + dy, rf(w + 0xcc) + dy, rf(w + 0xd0) + dx, rf(w + 0xd4) + dx};
  for (int i = 0; i < 4; i++) wf(w + 0xc8 + 4 * i, o[i]);
  set_rect(w, l + dx, t + dy, r + dx, b + dy);
  return 1;
}
static void relayout_all(int nw, int nh, int only_new) {
  u32 r = ui_root(), k[2048]; if (!r) return; int n = kids(r, k, 2048), moved0 = moved_n = 0; seen_n = 0;
  nheld = 0; hold_edits(r, 0);
  int fresh = 0, kept = 0;
  for (int i = 0; i < n; i++) {
    int j = known_at(k[i]); int ow, oh;
    if (j < 0) { if (nknown >= 2048) continue; j = nknown++; known[j].w = k[i]; known[j].vw = g_bw; known[j].vh = g_bh; fresh++;
      Anchor *an = tab_ready == 1 ? tab_find(wname(k[i]), 0) : NULL; known[j].kx = an && an->state == 3 ? an->k[0] : 0; known[j].ky = an && an->state == 3 ? an->k[1] : 0; }
    else if (only_new) continue;
    ow = known[j].vw; oh = known[j].vh;
    char top[64]; snprintf(top, sizeof top, "%s", wname(k[i]));
    if (ow != nw || oh != nh) move_by(k[i], top, 0, (float)(nw - ow), (float)(nh - oh), 1, (float)ow, (float)oh);
    known[j].vw = nw; known[j].vh = nh;
    kept += keep_in(k[i], nw, nh);
  }
  // forget windows that are gone (their memory may be reused by a new window)
  for (int j = 0; j < nknown;) { int live = 0; for (int i = 0; i < n; i++) if (k[i] == known[j].w) { live = 1; break; }
    if (live) j++; else known[j] = known[--nknown]; }
  release_edits();
  if (!only_new || fresh) gw_log("resize: layout -> %dx%d: %d new / %d root windows, %d of %d moved, %d kept on screen", nw, nh, fresh, n, moved_n - moved0, seen_n, kept);
}
// ---- Lua sees the start layout's coordinates. The client's scripts keep window positions of their own (ArrangeHUD.lua
// captures the bottom bar once and puts it back every second), so for a root window the Lua bindings SetPosition and
// GetPosition (element: 0x6963e0 / 0x696480; UIAPI: 0x699c50 / 0x699ce0) translate: screen = Lua + slope x (V - start V).
static int lua_off(u32 w, float *ox, float *oy) {
  if (!g_live || (g_vw == g_bw && g_vh == g_bh)) return 0;
  for (int i = 0; i < nknown; i++) if (known[i].w == w) {
    *ox = roundf(known[i].kx * (g_vw - g_bw)); *oy = roundf(known[i].ky * (g_vh - g_bh)); return *ox != 0 || *oy != 0; }
  return 0;
}
#ifndef GW_AOT_HOST
// 0.8.7: the translation runs in small host thunks reached through code caves, NOT unicorn UC_HOOK_CODE hooks. 0.8.4
// added code hooks at the first resize; with a second guest thread running (AudioSys's mixer when sound is on) the
// game then died within seconds in that thread (sound-on starts: 0/3 with the hooks, 3/3 with lua_hooks skipped).
// Each site jumps to a cave: "call thunk; <the replaced instructions>; jmp back". Thunks are sysenter shims with no
// arguments, so they leave ECX/EDX/the FPU alone; EAX is what the shim returns.
static int th_logged;
static void th_note(const char *k, u32 w, float ox, float oy) { if (th_logged < 4) { th_logged++; gw_log("resize: Lua %s of window %08x shifted by %.0f,%.0f", k, w, ox, oy); } }   // no wname: a fast shim must not call the guest
static u32 th_get(void) {   // eax = window; the caller's left/top floats at [esp+0x40]/[esp+0x44] of the binding = g_esp+4+0x40
  u32 eax = 0; uc_reg_read(uc, UC_X86_REG_EAX, &eax); float ox, oy; u32 f = g_esp + 4 + 0x40;
  if (lua_off(eax, &ox, &oy)) { wf(f, rf(f) - ox); wf(f + 4, rf(f + 4) - oy); th_note("GetPosition", eax, ox, oy); }
  return eax; }
static u32 th_set1(void) {   // ecx = window, [esp] (= g_esp+4) = pointer to the x, y floats; returns the virtual SetPosition (vtable+0x94)
  u32 ecx = 0; uc_reg_read(uc, UC_X86_REG_ECX, &ecx); float ox, oy;
  if (lua_off(ecx, &ox, &oy)) { u32 p = r32(g_esp + 4); wf(p, rf(p) + ox); wf(p + 4, rf(p + 4) + oy); th_note("SetPosition", ecx, ox, oy); }
  return r32(r32(ecx) + 0x94); }
static u32 th_set2(void) {   // same at the UIAPI site; eax = ecx = window there, and EAX must keep it
  u32 ecx = 0; uc_reg_read(uc, UC_X86_REG_ECX, &ecx); float ox, oy;
  if (lua_off(ecx, &ox, &oy)) { u32 p = r32(g_esp + 4); wf(p, rf(p) + ox); wf(p + 4, rf(p + 4) + oy); th_note("UI SetPosition", ecx, ox, oy); }
  return ecx; }
static u32 cave_at, cave_n;
static u32 cave_put(const u8 *b, int n) { u32 a = cave_at + cave_n; memcpy(M + a, b, n); cave_n += n; return a; }
static void put_call(u32 at, u32 to) { i32 rel = (i32)(to - (at + 5)); M[at] = 0xE8; memcpy(M + at + 1, &rel, 4); }
static void put_jmp(u32 at, u32 to) { i32 rel = (i32)(to - (at + 5)); M[at] = 0xE9; memcpy(M + at + 1, &rel, 4); }
// one site: patch [site, site+len) with "jmp cave" + nops; the cave runs "call thunk", then `keep` (the original bytes
// that must still run, with `before` of them placed ahead of the call), then jumps to site+len
static void site_patch(u32 site, int len, u32 thunk, const u8 *pre, int npre, const u8 *post, int npost) {
  u32 c = cave_at + cave_n;
  if (npre) cave_put(pre, npre);
  put_call(cave_at + cave_n, thunk); cave_n += 5;
  cave_put(post, npost);
  put_jmp(cave_at + cave_n, site + len); cave_n += 5;
  put_jmp(site, c); for (int i = 5; i < len; i++) M[site + i] = 0x90;
  gw_flush_code(site & ~15u, (u32)len + 32); gw_flush_code(c, cave_at + cave_n - c); }
static void hk_ray(uc_engine *u, uint64_t addr, uint32_t size, void *ud) { (void)addr; (void)size; (void)ud;
  u32 ecx, esp; uc_reg_read(u, UC_X86_REG_ECX, &ecx); uc_reg_read(u, UC_X86_REG_ESP, &esp); u32 pt = r32(esp + 12);
  u32 idx = r32(ecx + 0x24); u32 pm = ecx + 0xb0 + idx * 64;
  gw_log("PICK ray cam %08x w %.1f h %.1f pt %.1f,%.1f mouse %d,%d scale %.3f,%.3f aspect %.4f fov %.4f dirty %u P00 %.4f P11 %.4f uisc %u x %u",
    ecx, rf(esp + 4), rf(esp + 8), rf(pt), rf(pt + 4), (int)r32(0x1567e78), (int)r32(0x1567e7c), rf(0x9c95f8), rf(0x9c95fc), rf(ecx + 0xa4), rf(ecx + 0xa0), M[ecx + 0x21], rf(pm), rf(pm + 20), r32(0x9c3e04), r32(0x9c3e08)); }
static void hk_watch(uc_engine *u, uc_mem_type t, uint64_t addr, int size, int64_t val, void *ud) { (void)t; (void)ud;
  static int n; if (n++ > 200) return; u32 pc, esp; uc_reg_read(u, UC_X86_REG_EIP, &pc); uc_reg_read(u, UC_X86_REG_ESP, &esp);
  float f; u32 v = (u32)val; memcpy(&f, &v, 4); gw_log("WATCH write %08llx+%d = %.1f at pc %08x (ret %08x %08x %08x)", addr, size, f, pc, r32(esp), r32(esp + 4), r32(esp + 8)); }
static void lua_hooks(void) {
  static int done; if (done) return; done = 1;
  if (getenv("GW_WATCHROOT")) { u32 r = strtoul(getenv("GW_WATCHROOT"), NULL, 16); if (r < 0x1000) r = ui_root(); uc_hook h;
    uc_hook_add(uc, &h, UC_HOOK_MEM_WRITE, (void *)hk_watch, NULL, r + 0x98, r + 0xb7); gw_flush_code(0x400000, 0x600000); gw_log("resize: watching window %08x", r); }
  if (getenv("GW_PICKLOG")) { uc_hook h; uc_hook_add(uc, &h, UC_HOOK_CODE, (void *)hk_ray, NULL, 0x76e740, 0x76e740); gw_flush_code(0x76e740, 32); }
  // expected bytes: get sites "flds 0x40(%esp); fstpl (%esp)", element set "mov (%ecx),%eax; mov 0x94(%eax),%eax; call *%eax",
  // UIAPI set "mov %eax,%ecx; fstps 0xc(%esp); call *%edx"
  static const u8 g1[] = {0xd9, 0x44, 0x24, 0x40, 0xdd, 0x1c, 0x24}, s1[] = {0x8b, 0x01, 0x8b, 0x80, 0x94, 0x00, 0x00, 0x00, 0xff, 0xd0},
    s2[] = {0x8b, 0xc8, 0xd9, 0x5c, 0x24, 0x0c, 0xff, 0xd2};
  if (memcmp(M + 0x6964d1, g1, 7) || memcmp(M + 0x699d15, g1, 7) || memcmp(M + 0x69646b, s1, 10) || memcmp(M + 0x699cc5, s2, 8)) {
    gw_log("resize: Lua position bindings not where expected; scripts see screen coordinates"); return; }
  cave_at = heap_alloc(128, 1); cave_n = 0;
  u32 tg = thunk_alloc_named("GWHOST", "rz_lua_get", 0, th_get), t1 = thunk_alloc_named("GWHOST", "rz_lua_set1", 0, th_set1),
      t2 = thunk_alloc_named("GWHOST", "rz_lua_set2", 0, th_set2);
  static const u8 callax[] = {0xff, 0xd0}, calldx[] = {0xff, 0xd2}, pre2[] = {0x8b, 0xc8, 0xd9, 0x5c, 0x24, 0x0c};
  site_patch(0x6964d1, 7, tg, NULL, 0, g1, 7);              // call th_get (eax kept); flds; fstpl; jmp back
  site_patch(0x699d15, 7, tg, NULL, 0, g1, 7);
  site_patch(0x69646b, 10, t1, NULL, 0, callax, 2);         // call th_set1 (eax = the virtual); call *eax; jmp back
  site_patch(0x699cc5, 8, t2, pre2, 6, calldx, 2);          // mov eax,ecx; fstps; call th_set2 (eax kept); call *edx; jmp back
  gw_log("resize: Lua position bindings translated");
}
#else
static void lua_hooks(void) {}
#endif
// cheap check at every Present: has the root's window list changed? (then a scan on the game thread)
static void screen_ini(int vw, int vh);
static unsigned g_root_sig;
// the shell tells the real window size (points) and whether it is full screen; one word, so the game thread never reads half of it
static volatile unsigned win_now; static unsigned win_told;
void resize_window_note(int w, int h, int full) { if (w > 0 && h > 0 && w < 32768 && h < 65536) win_now = (unsigned)w << 17 | (unsigned)h << 1 | (full != 0); }
// the shell (gwplay, any thread) asks for a game size; the request is posted from the game thread at the next Present
static volatile int req_w, req_h; static int posted_w, posted_h;
void resize_request(int w, int h) { if (w < 320 || h < 240 || w > 8192 || h > 8192) return; req_h = h; req_w = w; }
void resize_tick(void) {
  { static int cleared; if (!cleared) { cleared = 1; screen_ini(-1, 0); } }   // no stale Screen.ini from a previous session
  if (win_now != win_told) { win_told = win_now; screen_ini(g_live ? g_vw : 0, g_vh); }
  { int w = req_w, h = req_h; if (w && (w != posted_w || h != posted_h)) { posted_w = w; posted_h = h; post_msg(g_hwnd_main, GW_MSG_RESIZE, RQ_VSIZE, ((u32)h << 16) | (u32)w); } }
  if (!g_live) return; u32 r = ui_root(); if (!r) return;
  u32 b = r32(r + 0x164), e = r32(r + 0x168); if (e < b || e - b > 4 * 4096) return;
  unsigned sig = (e - b) * 2654435761u; for (u32 c = b; c < e; c += 4) sig = (sig ^ r32(c)) * 16777619u;
  if (sig != g_root_sig) { g_root_sig = sig; post_msg(g_hwnd_main, GW_MSG_RESIZE, RQ_SCAN, 0); }
}
// login-screen copyright and version lines: the game draws them at immediates (push imm32) that the UISets set for their
// size; they are linear in V (y = Vh + c, x = Vw/2 + c, read from the 12 sets), so they follow the live size too
static void patch_login_text(int vw, int vh) {
  static const struct { u32 at; int y; int c; } im[] = {
    {0x467eca, 1, -23}, {0x467efb, 1, -23}, {0x467f2c, 1, -24}, {0x467f5d, 1, -22}, {0x467f8a, 1, -23}, {0x468029, 1, -18},
    {0x467ecf, 0, -193}, {0x467f00, 0, -191}, {0x467f31, 0, -192}, {0x467f62, 0, -192}, {0x467f8f, 0, -192} };
  for (unsigned i = 0; i < sizeof im / sizeof im[0]; i++) if (M[im[i].at] != 0x68) { gw_log("resize: login text sites not as expected"); return; }
  for (unsigned i = 0; i < sizeof im / sizeof im[0]; i++) w32(im[i].at + 1, (u32)(im[i].y ? vh + im[i].c : vw / 2 + im[i].c));
  gw_flush_code(0x467ec0, 0x180);
}
// SCREEN (1.5.37 ArrangeHUD): Lua sees the start layout's coordinates (above) and has no call for the screen size, so the
// bottom bar's script clamps against the chat box and the screen edge in the wrong frame once V differs from the start
// (a 4:3 window: V 1024 wide, start set 1280x720, bar shifted -256 over the chat tabs). Screen.ini in the run folder's
// User settings gives it V and the bar's Lua-to-screen shift (SystemBar's anchor slope x (V - start V)). Removed at
// every start, so a session that never resizes leaves no stale file.
extern char g_run_dir[1024];
static void screen_ini(int vw, int vh) {
  char p[1200]; snprintf(p, sizeof p, "%s/Localization/en_us/Settings/User/Screen.ini", g_run_dir);
  if (vw < 0) { unlink(p); return; }
  Anchor *an = tab_ready == 1 ? tab_find("SystemBar", 0) : NULL; float kx = an && an->state == 3 ? an->k[0] : 0, ky = an && an->state == 3 ? an->k[1] : 0;
  char t[1300]; snprintf(t, sizeof t, "%s.tmp", p); FILE *f = fopen(t, "wb"); if (!f) return;
  fprintf(f, "[Screen]\r\n");
  if (vw) fprintf(f, "VW=%d\r\nVH=%d\r\nOX=%d\r\nOY=%d\r\n", vw, vh, (int)roundf(kx * (vw - g_bw)), (int)roundf(ky * (vh - g_bh)));
  if (win_now >> 1) fprintf(f, "WW=%u\r\nWH=%u\r\nWF=%u\r\n", win_now >> 17, win_now >> 1 & 0xffff, win_now & 1);   // the real window, for Display's "Now" line
  fclose(f); rename(t, p);
}
static void apply_vsize(int vw, int vh) {
  if (!g_vw) { u32 rw = r32(G_RWIN); g_vw = rw ? (int)r32(rw + 0x5c) : 1024; g_vh = rw ? (int)r32(rw + 0x60) : 768;
    if (g_vw < 320 || g_vw > 8192) { g_vw = 1024; g_vh = 768; } g_bw = g_vw; g_bh = g_vh; }
  int ow = g_vw, oh = g_vh; if (vw == ow && vh == oh) return;
  u32 rw = r32(G_RWIN), cam = r32(G_CAMERA), vp = find_viewport();
  gw_log("resize: %dx%d -> %dx%d (rw %08x pp %u x %u, camera %08x aspect %.4f, viewport %d,%d %dx%d, uisc %s)", ow, oh, vw, vh, rw,
    rw ? r32(rw + 0x5c) : 0, rw ? r32(rw + 0x60) : 0, cam, cam ? rf(cam + 0xa4) : 0, vp ? (int)r32(vp + 0xc) : -1, vp ? (int)r32(vp + 0x10) : -1,
    vp ? (int)r32(vp + 0x14) : -1, vp ? (int)r32(vp + 0x18) : -1, memcmp(M + UISC, "UISC", 4) ? "absent" : "present");
  extern int d3d_resize_backbuffer(int, int); if (!d3d_resize_backbuffer(vw, vh)) { gw_log("resize: no device yet"); return; }
  if (rw) { w32(rw + 0x5c, vw); w32(rw + 0x60, vh); }
  if (vp) { w32(vp + 0x14, vw); w32(vp + 0x18, vh); }
  if (cam) { float a = (float)vw / vh; u32 ab; memcpy(&ab, &a, 4); gcall_this(CAM_SET_ASPECT, cam, 1, ab); }
  if (!memcmp(M + UISC, "UISC", 4)) { w32(UISC + 4, vw); w32(UISC + 8, vh); patch_login_text(vw, vh); }
  wf(MOUSE_SX, 1.0f); wf(MOUSE_SX + 4, 1.0f);
  wf(CLIENT_W, vw); wf(CLIENT_W + 4, vh); wf(CLIENT_W + 8, vw); wf(CLIENT_W + 12, vh);
  extern void user_set_client_size(int, int); user_set_client_size(vw, vh);
  g_live = 1; tab_load(); lua_hooks();
  u32 root = ui_root();   // the root has no parent: its slot 0x48 (absolute rect from the parent's) would read NULL+0xb0
  // r, a and the design rect o: the game re-derives the root from o on a scene change (login -> character select)
  if (root) { float v[8] = {0, (float)vh, 0, (float)vw, 0, (float)vh, 0, (float)vw}; memcpy(M + root + 0x98, v, sizeof v); memcpy(M + root + 0xc8, v, 16); }
  g_vw = vw; g_vh = vh; relayout_all(vw, vh, 0); screen_ini(vw, vh);
}
// The login scene was built for 4:3: in a window wider than about 1.70:1 its sky ends inside the picture (a black corner, top
// left). Until a character is in the world the camera looks in just far enough to hide that (16:9: 4.5 % closer); entering the
// world puts the game's own angle back. Same two writes as the exe's own setters (0x76e2b0: value, then the dirty byte).
void login_view_tick(void) {
  static float base, mine; u32 cam = r32(G_CAMERA); if (!cam) return;
  float a = rf(cam + 0xa4), f = rf(cam + 0xa0); if (f != mine) base = f;   // the game set its own angle since
  if (!(base > 0.1f && base < 2.5f && a > 0.5f && a < 5)) return;
  int world = r32(0x1575eac) != 0; if (world && !mine) return;
  float z = world || a <= 1.70f ? 1 : a / 1.70f; if (z > 1.4f) z = 1.4f;
  float w = z == 1 ? base : 2 * atanf(tanf(base / 2) / z);
  if (fabsf(w - f) > 1e-5f) { wf(cam + 0xa0, w); M[cam + 0x21] = 1; static int n; if (n++ < 8) gw_log("login view: angle %.4f -> %.4f (aspect %.3f)", f, w, a); }
  mine = w == base ? 0 : w;
}
// ---------------------------------------------------------------- requests
static int rq_depth = 1;
void resize_ctl(const char *cmd, int x, int y) {
  if (!g_hwnd_main) return;
  if (!strcmp(cmd, "wins")) { rq_depth = -1; post_msg(g_hwnd_main, GW_MSG_RESIZE, RQ_DUMP, 0); }
  if (!strcmp(cmd, "uidump")) { rq_depth = x > 0 ? x : 1; post_msg(g_hwnd_main, GW_MSG_RESIZE, RQ_DUMP, 0); }
  else if (!strcmp(cmd, "uitest")) post_msg(g_hwnd_main, GW_MSG_RESIZE, RQ_TEST, 0);
  else if (!strcmp(cmd, "vsize")) post_msg(g_hwnd_main, GW_MSG_RESIZE, RQ_VSIZE, ((u32)y << 16) | (u32)(x & 0xffff));
}
int resize_on_msg(u32 msg, u32 wp, u32 lp) {
  if (msg != GW_MSG_RESIZE) return 0;
  if (wp == RQ_DUMP && rq_depth < 0) { u32 g = r32(0x1576154); gw_log("WINS pointer %u on %08x", r32(0x15de8a8), r32(0x15de8ec));   // the windows showing (agent/wasd-sky)
    for (int l = 3; g && l >= 0; l--) for (u32 p = r32(g + 0x1c8 + 16 * l), e = r32(g + 0x1cc + 16 * l); p && p < e; p += 4) { u32 w = r32(p); if (w && r8(w + 0x10d)) gw_log("WIN %08x layer %d vt %08x", w, l, r32(w)); } }
  else if (wp == RQ_DUMP) { u32 r = ui_root(); gw_log("UIDUMP root %08x (manager %08x)", r, r32(UI_ROOT_PTR)); if (r) dump_tree(r, 0, rq_depth); }
  else if (wp == RQ_TEST) ui_test();
  else if (wp == RQ_VSIZE) apply_vsize((int)(lp & 0xffff), (int)(lp >> 16));
  else if (wp == RQ_SCAN) { if (g_vw && (g_vw != g_bw || g_vh != g_bh || nknown)) relayout_all(g_vw, g_vh, 1); }
  return 1;
}
