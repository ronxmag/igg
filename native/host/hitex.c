// hitex.c: the texture pack (23 Dec 2026). When the game loads an image and the client's HiTex folder holds a larger copy
// of exactly that file (named by SHA-256), the GPU draws the larger one; the game keeps its own small texture and never
// knows. Decoded and sent to the GPU on a background thread, so neither loading nor drawing waits; the original shows until it is
// ready. At most BUDGET MB are held: pictures not drawn for a while (maps of places left behind) go first and come back when drawn.
#include "gw.h"
#include "mtl.h"
#include "hitex.h"
#include <CommonCrypto/CommonDigest.h>
#include <math.h>
#include <TargetConditionals.h>
#include <pthread.h>
#include <sys/stat.h>
enum { WAIT, READY = 2, FAILED, ORPHAN, IDLE };   // WAIT queued or decoding, ORPHAN given up by its owner meanwhile (the worker frees it), IDLE not held (no room, or put away)
struct HiTex { char path[1100]; int w, h, tw, th, state, world, sealed, seal; u32 used, tried; size_t held; void *mt; HiTex *next, *ln, *lp; u32 *px; HiPart *part; int np; };   // world: 1 a file, 2 a sheet; px, part, np: what a sheet is made of, until the worker is done
extern void *mtl_texture_levels(uint32_t *argb, int w, int h, int most, int cut);   // the same with smaller levels
extern int webp_decode(const unsigned char *d, size_t n, uint32_t **px, int *w, int *h);   // mtl.m
extern int soft_alpha(const u32 *px, u32 *out, int w, int h, int ref);
extern void *mtl_texture_filled(const uint32_t *argb, int w, int h);   // any thread
extern int d3dx_decode_argb(const unsigned char *d, size_t n, uint32_t **px, int *w, int *h);
extern int d3d_hitex_attach(u32 tex, HiTex *h);
static pthread_mutex_t mu = PTHREAD_MUTEX_INITIALIZER; static pthread_cond_t cv = PTHREAD_COND_INITIALIZER; static HiTex *qh, *qt; static int started;
static size_t held, held_max, budget, wheld, wheld_max, wbudget; static u32 frame = 1; static int g_bad, g_away; static HiTex *all;   // game thread only, like every field but state, mt and next
static u8 *slurp(const char *p, size_t *n) { FILE *f = fopen(p, "rb"); if (!f) return NULL; fseek(f, 0, SEEK_END); long l = ftell(f); rewind(f); u8 *d = l > 0 ? malloc(l) : NULL; *n = d ? fread(d, 1, l, f) : 0; fclose(f); return d; }
// A sheet, k times larger: colours from the parts where the pack has them, else the original enlarged. A sheet with cut-outs (hair, cloaks)
// gets the outline of the soft edges: the original's alpha, sealed and then enlarged, so no faint spot can turn into a hole.
// A sheet whose layers are mixed by alpha (the ground) keeps its true alpha: seal 0.
static float cub(float t, float a, float b, float c, float d) { return b + t * (c - a + t * (2 * a - 5 * b + 4 * c - d + t * (3 * (b - c) + d - a))) / 2; }
static void *sheet_make(HiTex *h) {
  const int w = h->w, ht = h->h, k = h->tw / w, W = h->tw, H = h->th; u32 *big = malloc((size_t)W * H * 4), *seal = malloc((size_t)w * ht * 4); if (!big || !seal) { free(big); free(seal); return NULL; }
  int sealed = h->seal && soft_alpha(h->px, seal, w, ht, 15);
  for (int y = 0; y < H; y++) { float fy = (y + .5f) / k - .5f; int y0 = (int)floorf(fy); float ty = fy - y0; const u32 *r[4], *q[4]; for (int i = 0; i < 4; i++) { int j = y0 - 1 + i; j = j < 0 ? 0 : j >= ht ? ht - 1 : j; r[i] = h->px + (size_t)j * w; q[i] = seal + (size_t)j * w; }
    for (int x = 0; x < W; x++) { float fx = (x + .5f) / k - .5f; int x0 = (int)floorf(fx); float tx = fx - x0; int c[4]; for (int i = 0; i < 4; i++) { int j = x0 - 1 + i; c[i] = j < 0 ? 0 : j >= w ? w - 1 : j; }
      u32 o = 0; for (int s = 0; s < 32; s += 8) { float v; if (s == 24 && sealed) { float m[4]; for (int i = 0; i < 4; i++) m[i] = cub(tx, q[i][c[0]] >> 24, q[i][c[1]] >> 24, q[i][c[2]] >> 24, q[i][c[3]] >> 24); v = cub(ty, m[0], m[1], m[2], m[3]); }
        else { float a = (r[1][c[1]] >> s & 255) * (1 - tx) + (r[1][c[2]] >> s & 255) * tx, b = (r[2][c[1]] >> s & 255) * (1 - tx) + (r[2][c[2]] >> s & 255) * tx; v = a * (1 - ty) + b * ty; }
        o |= (u32)(v < 0 ? 0 : v > 255 ? 255 : v + .5f) << s; }
      big[(size_t)y * W + x] = o; } }
  free(seal); const u32 keep = sealed ? 0xff000000u : 0;
  for (int i = 0; i < h->np; i++) { size_t n; u8 *d = slurp(h->part[i].path, &n); u32 *px = NULL; int pw = 0, ph = 0, X = h->part[i].x * k, Y = h->part[i].y * k;
    if (d && webp_decode(d, n, &px, &pw, &ph) && X >= 0 && Y >= 0 && X + pw <= W && Y + ph <= H) for (int y = 0; y < ph; y++) for (int x = 0; x < pw; x++) { u32 *o = big + (size_t)(Y + y) * W + X + x; *o = (*o & keep) | (px[(size_t)y * pw + x] & ~keep); }
    else gw_log("hitex: %s cannot be read: original used", h->part[i].path);
    free(px); free(d); }
  int most = 1; for (int n = k; n > 1; n >>= 1) most++;   // smaller levels down to the original size only: parts side by side never mix more than before
  void *mt = mtl_texture_levels(big, W, H, most, sealed ? 64 : 0); free(big); h->sealed = sealed; return mt; }
static void sheet_free(HiTex *h) { for (int i = 0; i < h->np; i++) free(h->part[i].path); free(h->part); free(h->px); h->part = NULL; h->px = NULL; h->np = 0; }
static void *worker(void *a) { (void)a;
  for (;;) { pthread_mutex_lock(&mu); while (!qh) pthread_cond_wait(&cv, &mu); HiTex *h = qh; qh = h->next; if (!qh) qt = NULL; int gone = h->state == ORPHAN; pthread_mutex_unlock(&mu);
    uint32_t *px = NULL; int w = 0, ht = 0; void *mt = NULL;
    if (!gone && h->world == 2) mt = sheet_make(h); else if (!gone) { size_t n = 0; u8 *d = slurp(h->path, &n); int ok = d && d3dx_decode_argb(d, n, &px, &w, &ht); if (ok && w == h->tw && ht == h->th) mt = mtl_texture_filled(px, w, ht);
      if (!mt) gw_log("hitex: %s: %s (%zu bytes, %dx%d, wanted %dx%d)", h->path, !d ? "cannot be opened" : !ok ? "cannot be decoded" : "no texture", n, w, ht, h->tw, h->th); free(d); free(px); }
    pthread_mutex_lock(&mu);
    sheet_free(h); if (h->state == ORPHAN) { if (mt) mtl_release(mt); free(h); } else { h->mt = mt; __atomic_store_n(&h->state, mt ? READY : FAILED, __ATOMIC_RELEASE); }
    pthread_mutex_unlock(&mu); }
  return NULL; }
static int state_of(HiTex *h) { return __atomic_load_n(&h->state, __ATOMIC_ACQUIRE); }
static void put_away(HiTex *h) { mtl_release(h->mt); h->mt = NULL; held -= h->held; if (h->world) wheld -= h->held; h->held = 0; h->state = IDLE; g_away++; }
static void request(HiTex *h) {   // make room, then queue; no room = the original for now, tried again a second later. World sheets have a limit of their own inside the whole and never push out interface pictures
  if (!budget) { const char *e = getenv("GW_HITEX_MB"); budget = (size_t)(e ? atoi(e) : 400) << 20; e = getenv("GW_WORLD_MB"); wbudget = (size_t)(e ? atoi(e) : 110) << 20; }
  size_t need = (size_t)h->tw * h->th * 4; if (h->world) need += need / 3; h->tried = frame; h->state = IDLE;
  while (held + need > budget || (h->world && wheld + need > wbudget)) { HiTex *o = NULL; for (HiTex *x = all; x; x = x->ln) if (state_of(x) == READY && (x->world || !h->world) && frame - x->used > 120 && (!o || frame - x->used > frame - o->used)) o = x;
    if (!o) return; put_away(o); }
  h->held = need; held += need; if (held > held_max) held_max = held; if (h->world) { wheld += need; if (wheld > wheld_max) wheld_max = wheld; } h->next = NULL; h->state = WAIT;
  pthread_mutex_lock(&mu); if (qt) qt->next = h; else qh = h; qt = h; if (!started) { started = 1; pthread_t th; pthread_create(&th, NULL, worker, NULL); pthread_detach(th); } pthread_cond_signal(&cv); pthread_mutex_unlock(&mu); }
static int pic_size(const char *p, int *w, int *h) { u8 b[30]; FILE *f = fopen(p, "rb"); if (!f) return 0; size_t n = fread(b, 1, 30, f); fclose(f);
  if (n == 30 && !memcmp(b, "RIFF", 4) && !memcmp(b + 8, "WEBPVP8", 7)) {
    if (b[15] == 'X') { *w = 1 + (b[24] | b[25] << 8 | b[26] << 16); *h = 1 + (b[27] | b[28] << 8 | b[29] << 16); return 2; }
    if (b[15] == ' ') { *w = (b[26] | b[27] << 8) & 0x3fff; *h = (b[28] | b[29] << 8) & 0x3fff; return 2; }
    if (b[15] == 'L') { *w = 1 + ((b[21] | b[22] << 8) & 0x3fff); *h = 1 + ((b[22] >> 6 | b[23] << 2 | b[24] << 10) & 0x3fff); return 2; } }
  if (n < 24 || memcmp(b, "\x89PNG\r\n\x1a\n", 8) || memcmp(b + 12, "IHDR", 4)) return 0; *w = b[16] << 24 | b[17] << 16 | b[18] << 8 | b[19]; *h = b[20] << 24 | b[21] << 16 | b[22] << 8 | b[23]; return 1; }
static const char *folder(void) {   // NULL = no pack
  static char *dir; static int done; if (done) return dir; done = 1; const char *e = getenv("GW_HITEX");
  if ((e && !strcmp(e, "0")) || !getenv("GW_NATIVE")) return NULL;   // iOS and a fixed render_scale: no pack
  dir = e ? strdup(e) : map_path("HiTex", 0); struct stat st; if (!dir || stat(dir, &st) || !S_ISDIR(st.st_mode)) { free(dir); dir = NULL; } else gw_log("hitex: texture pack %s", dir);
  return dir; }
static const char *addon(void) {   // GW_HITEX_ADD: a small pack laid over the first one; its pictures win. NULL = none
  static char *dir; static int done; if (done) return dir; done = 1; const char *e = getenv("GW_HITEX_ADD"); struct stat st;
  if (folder() && e && *e && !stat(e, &st) && S_ISDIR(st.st_mode)) { dir = strdup(e); gw_log("hitex: add-on pack %s", dir); } return dir; }
int hitex_world_on(void) { static int v = -1; if (v < 0) { const char *e = getenv("GW_WORLD2X"); v = e && *e ? strcmp(e, "0") != 0 : !TARGET_OS_IPHONE; } return v; }
int hitex_wanted(void) { return folder() || getenv("GW_HITEX_DUMP"); }
void hitex_loaded(const unsigned char *b, size_t n, const char *name, int w, int h, unsigned fmt, unsigned tex, int plain) {
  static const char *dump; static int init; if (!init) { init = 1; dump = getenv("GW_HITEX_DUMP"); }
  const char *dir = folder(); if ((!dir && !dump) || !n) return;
  unsigned char md[32]; char hx[33]; CC_SHA256(b, (CC_LONG)n, md); for (int i = 0; i < 16; i++) snprintf(hx + 2 * i, 3, "%02x", md[i]);
  char p[1100]; struct stat st; int have = 0; if (addon()) { snprintf(p, sizeof p, "%s/%.2s/%s.png", addon(), hx, hx); have = !stat(p, &st); }
  if (dir && !have) { snprintf(p, sizeof p, "%s/%.2s/%s.png", dir, hx, hx); have = !stat(p, &st); }
  if (addon() && !have && hitex_world_on()) { snprintf(p, sizeof p, "%s/%.2s/%s.webp", addon(), hx, hx); have = !stat(p, &st); }
  if (dir && !have && hitex_world_on()) { snprintf(p, sizeof p, "%s/%.2s/%s.webp", dir, hx, hx); have = !stat(p, &st); }
  if (dump) { char q[1200]; const char *x = strrchr(name, '.'); if (!x || strlen(x) > 9 || strchr(x, '/') || strchr(x, '\\')) x = !memcmp(b, "DDS ", 4) ? ".dds" : b[0] == 0x89 ? ".png" : b[0] == 'B' ? ".bmp" : ".tga";
    snprintf(q, sizeof q, "%s/%s%s", dump, hx, x); FILE *f = stat(q, &st) ? fopen(q, "wb") : NULL;
    if (f) { fwrite(b, 1, n, f); fclose(f); snprintf(q, sizeof q, "%s/list.tsv", dump); if ((f = fopen(q, "a"))) { fprintf(f, "%s\t%d\t%d\t%u\t%zu\t%s\t%s\n", hx, w, h, fmt, n, name, have ? "replaced" : "-"); fclose(f); } } }
  if (!have || !plain) return;
  int tw = 0, th = 0, kind = pic_size(p, &tw, &th), k = kind && w > 0 ? tw / w : 0;
  if (k < 2 || k > 4 || tw != w * k || th != h * k || tw > 8192 || th > 8192) { if (g_bad++ < 20) gw_log("hitex: %s is damaged or not 2-4 times %dx%d: original used", p, w, h); return; }
  HiTex *t = calloc(1, sizeof *t); snprintf(t->path, sizeof t->path, "%s", p); t->w = w; t->h = h; t->tw = tw; t->th = th; t->used = frame;
  if (!d3d_hitex_attach(tex, t)) { free(t); return; }
  t->ln = all; if (all) all->lp = t; all = t; if (kind == 2) { t->world = 1; t->state = IDLE; } else request(t);
}
const char *hitex_world(HiTex *h, int *k) { if (h->world != 1) return NULL; *k = h->tw / h->w; return h->path; }
HiTex *hitex_sheet(uint32_t *px, int w, int h, int k, HiPart *part, int n, int seal) {
  HiTex *t = calloc(1, sizeof *t); snprintf(t->path, sizeof t->path, "sheet %dx%d", w, h); t->w = w; t->h = h; t->tw = w * k; t->th = h * k; t->world = 2; t->px = px; t->part = part; t->np = n; t->seal = seal; t->used = frame;
  t->ln = all; if (all) all->lp = t; all = t; request(t); if (t->state == IDLE) sheet_free(t); return t; }
int hitex_is_sheet(HiTex *h) { return h->world == 2; }
int hitex_stale(HiTex *h) {   // only when it would find room now: building it costs a copy of the sheet
  if (h->world != 2 || state_of(h) != IDLE || frame - h->used > 1 || frame - h->tried <= 60) return 0; h->tried = frame;
  size_t need = (size_t)h->tw * h->th * 4 * 4 / 3; if (held + need <= budget && wheld + need <= wbudget) return 1;
  for (HiTex *x = all; x; x = x->ln) if (x->world && state_of(x) == READY && frame - x->used > 120) return 1; return 0; }
int hitex_sealed(HiTex *h) { return h->world == 2 && state_of(h) == READY && h->sealed; }
void hitex_tick(void) { static u32 last; static size_t seen; frame++; if (frame - last < 600) return; last = frame;   // now and then: what is held
  if (all && held != seen) { seen = held; int n = 0, r = 0; for (HiTex *x = all; x; x = x->ln) if (x->world != 1) { n++; r += state_of(x) == READY; } gw_log("hitex: %d of %d larger pictures held, %zu MB (most so far %zu), %d put away; ground and outfits %zu MB (most %zu)", r, n, held >> 20, held_max >> 20, g_away, wheld >> 20, wheld_max >> 20); } }
void *hitex_gpu(HiTex **hp) { HiTex *h = *hp; h->used = frame; int st = state_of(h);
  if (st == READY) return h->mt; if (st == IDLE && !h->world && frame - h->tried > 60) request(h);
  if (st == FAILED) { if (g_bad++ < 20) gw_log("hitex: %s cannot be read: original used", h->path); hitex_drop(hp); } return NULL; }
void hitex_drop(HiTex **hp) { HiTex *h = *hp; if (!h) return; *hp = NULL;
  if (h->lp) h->lp->ln = h->ln; else all = h->ln; if (h->ln) h->ln->lp = h->lp; held -= h->held; if (h->world) wheld -= h->held;
  pthread_mutex_lock(&mu); int st = h->state; if (st == WAIT) h->state = ORPHAN; pthread_mutex_unlock(&mu); if (st == WAIT) return;   // the worker frees it
  if (h->mt) mtl_release(h->mt); free(h); }
