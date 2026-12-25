// hitex.c: the texture pack (23 Dec 2026). When the game loads an image and the client's HiTex folder holds a larger copy
// of exactly that file (named by SHA-256), the GPU draws the larger one; the game keeps its own small texture and never
// knows. Decoded and sent to the GPU on a background thread, so neither loading nor drawing waits; the original shows until it is
// ready. At most BUDGET MB are held: pictures not drawn for a while (maps of places left behind) go first and come back when drawn.
#include "gw.h"
#include "mtl.h"
#include "hitex.h"
#include <CommonCrypto/CommonDigest.h>
#include <pthread.h>
#include <sys/stat.h>
enum { WAIT, READY = 2, FAILED, ORPHAN, IDLE };   // WAIT queued or decoding, ORPHAN given up by its owner meanwhile (the worker frees it), IDLE not held (no room, or put away)
struct HiTex { char path[1100]; int w, h, tw, th, state; u32 used, tried; size_t held; void *mt; HiTex *next, *ln, *lp; };
extern void *mtl_texture_filled(const uint32_t *argb, int w, int h);   // any thread
extern int d3dx_decode_argb(const unsigned char *d, size_t n, uint32_t **px, int *w, int *h);
extern int d3d_hitex_attach(u32 tex, HiTex *h);
static pthread_mutex_t mu = PTHREAD_MUTEX_INITIALIZER; static pthread_cond_t cv = PTHREAD_COND_INITIALIZER; static HiTex *qh, *qt; static int started;
static size_t held, held_max, budget; static u32 frame = 1; static int g_bad, g_away; static HiTex *all;   // game thread only, like every field but state, mt and next
static u8 *slurp(const char *p, size_t *n) { FILE *f = fopen(p, "rb"); if (!f) return NULL; fseek(f, 0, SEEK_END); long l = ftell(f); rewind(f); u8 *d = l > 0 ? malloc(l) : NULL; *n = d ? fread(d, 1, l, f) : 0; fclose(f); return d; }
static void *worker(void *a) { (void)a;
  for (;;) { pthread_mutex_lock(&mu); while (!qh) pthread_cond_wait(&cv, &mu); HiTex *h = qh; qh = h->next; if (!qh) qt = NULL; int gone = h->state == ORPHAN; pthread_mutex_unlock(&mu);
    uint32_t *px = NULL; int w = 0, ht = 0; void *mt = NULL;
    if (!gone) { size_t n = 0; u8 *d = slurp(h->path, &n); int ok = d && d3dx_decode_argb(d, n, &px, &w, &ht); if (ok && w == h->tw && ht == h->th) mt = mtl_texture_filled(px, w, ht);
      if (!mt) gw_log("hitex: %s: %s (%zu bytes, %dx%d, wanted %dx%d)", h->path, !d ? "cannot be opened" : !ok ? "cannot be decoded" : "no texture", n, w, ht, h->tw, h->th); free(d); free(px); }
    pthread_mutex_lock(&mu);
    if (h->state == ORPHAN) { if (mt) mtl_release(mt); free(h); } else { h->mt = mt; __atomic_store_n(&h->state, mt ? READY : FAILED, __ATOMIC_RELEASE); }
    pthread_mutex_unlock(&mu); }
  return NULL; }
static int state_of(HiTex *h) { return __atomic_load_n(&h->state, __ATOMIC_ACQUIRE); }
static void put_away(HiTex *h) { mtl_release(h->mt); h->mt = NULL; held -= h->held; h->held = 0; h->state = IDLE; g_away++; }
static void request(HiTex *h) {   // make room, then queue; no room = the original for now, tried again a second later
  if (!budget) { const char *e = getenv("GW_HITEX_MB"); budget = (size_t)(e ? atoi(e) : 400) << 20; }
  size_t need = (size_t)h->tw * h->th * 4; h->tried = frame; h->state = IDLE;
  while (held + need > budget) { HiTex *o = NULL; for (HiTex *x = all; x; x = x->ln) if (state_of(x) == READY && frame - x->used > 120 && (!o || frame - x->used > frame - o->used)) o = x;
    if (!o) return; put_away(o); }
  h->held = need; held += need; if (held > held_max) held_max = held; h->next = NULL; h->state = WAIT;
  pthread_mutex_lock(&mu); if (qt) qt->next = h; else qh = h; qt = h; if (!started) { started = 1; pthread_t th; pthread_create(&th, NULL, worker, NULL); pthread_detach(th); } pthread_cond_signal(&cv); pthread_mutex_unlock(&mu); }
static int png_size(const char *p, int *w, int *h) { u8 b[24]; FILE *f = fopen(p, "rb"); if (!f) return 0; size_t n = fread(b, 1, 24, f); fclose(f);
  if (n != 24 || memcmp(b, "\x89PNG\r\n\x1a\n", 8) || memcmp(b + 12, "IHDR", 4)) return 0; *w = b[16] << 24 | b[17] << 16 | b[18] << 8 | b[19]; *h = b[20] << 24 | b[21] << 16 | b[22] << 8 | b[23]; return 1; }
static const char *folder(void) {   // NULL = no pack
  static char *dir; static int done; if (done) return dir; done = 1; const char *e = getenv("GW_HITEX");
  if ((e && !strcmp(e, "0")) || !getenv("GW_NATIVE")) return NULL;   // iOS and a fixed render_scale: no pack
  dir = e ? strdup(e) : map_path("HiTex", 0); struct stat st; if (!dir || stat(dir, &st) || !S_ISDIR(st.st_mode)) { free(dir); dir = NULL; } else gw_log("hitex: texture pack %s", dir);
  return dir; }
static const char *addon(void) {   // GW_HITEX_ADD: a small pack laid over the first one; its pictures win. NULL = none
  static char *dir; static int done; if (done) return dir; done = 1; const char *e = getenv("GW_HITEX_ADD"); struct stat st;
  if (folder() && e && *e && !stat(e, &st) && S_ISDIR(st.st_mode)) { dir = strdup(e); gw_log("hitex: add-on pack %s", dir); } return dir; }
int hitex_wanted(void) { return folder() || getenv("GW_HITEX_DUMP"); }
void hitex_loaded(const unsigned char *b, size_t n, const char *name, int w, int h, unsigned fmt, unsigned tex, int plain) {
  static const char *dump; static int init; if (!init) { init = 1; dump = getenv("GW_HITEX_DUMP"); }
  const char *dir = folder(); if ((!dir && !dump) || !n) return;
  unsigned char md[32]; char hx[33]; CC_SHA256(b, (CC_LONG)n, md); for (int i = 0; i < 16; i++) snprintf(hx + 2 * i, 3, "%02x", md[i]);
  char p[1100]; struct stat st; int have = 0; if (addon()) { snprintf(p, sizeof p, "%s/%.2s/%s.png", addon(), hx, hx); have = !stat(p, &st); }
  if (dir && !have) { snprintf(p, sizeof p, "%s/%.2s/%s.png", dir, hx, hx); have = !stat(p, &st); }
  if (dump) { char q[1200]; const char *x = strrchr(name, '.'); if (!x || strlen(x) > 9 || strchr(x, '/') || strchr(x, '\\')) x = !memcmp(b, "DDS ", 4) ? ".dds" : b[0] == 0x89 ? ".png" : b[0] == 'B' ? ".bmp" : ".tga";
    snprintf(q, sizeof q, "%s/%s%s", dump, hx, x); FILE *f = stat(q, &st) ? fopen(q, "wb") : NULL;
    if (f) { fwrite(b, 1, n, f); fclose(f); snprintf(q, sizeof q, "%s/list.tsv", dump); if ((f = fopen(q, "a"))) { fprintf(f, "%s\t%d\t%d\t%u\t%zu\t%s\t%s\n", hx, w, h, fmt, n, name, have ? "replaced" : "-"); fclose(f); } } }
  if (!have || !plain) return;
  int tw = 0, th = 0, k = png_size(p, &tw, &th) && w > 0 ? tw / w : 0;
  if (k < 2 || k > 4 || tw != w * k || th != h * k || tw > 8192 || th > 8192) { if (g_bad++ < 20) gw_log("hitex: %s is damaged or not 2-4 times %dx%d: original used", p, w, h); return; }
  HiTex *t = calloc(1, sizeof *t); snprintf(t->path, sizeof t->path, "%s", p); t->w = w; t->h = h; t->tw = tw; t->th = th; t->used = frame;
  if (!d3d_hitex_attach(tex, t)) { free(t); return; }
  t->ln = all; if (all) all->lp = t; all = t; request(t);
}
void hitex_tick(void) { static u32 last; static size_t seen; frame++; if (frame - last < 600) return; last = frame;   // now and then: what is held
  if (all && held != seen) { seen = held; int n = 0, r = 0; for (HiTex *x = all; x; x = x->ln) { n++; r += state_of(x) == READY; } gw_log("hitex: %d of %d larger pictures held, %zu MB (most so far %zu), %d put away", r, n, held >> 20, held_max >> 20, g_away); } }
void *hitex_gpu(HiTex **hp) { HiTex *h = *hp; h->used = frame; int st = state_of(h);
  if (st == READY) return h->mt; if (st == IDLE && frame - h->tried > 60) request(h);
  if (st == FAILED) { if (g_bad++ < 20) gw_log("hitex: %s cannot be read: original used", h->path); hitex_drop(hp); } return NULL; }
void hitex_drop(HiTex **hp) { HiTex *h = *hp; if (!h) return; *hp = NULL;
  if (h->lp) h->lp->ln = h->ln; else all = h->ln; if (h->ln) h->ln->lp = h->lp; held -= h->held;
  pthread_mutex_lock(&mu); int st = h->state; if (st == WAIT) h->state = ORPHAN; pthread_mutex_unlock(&mu); if (st == WAIT) return;   // the worker frees it
  if (h->mt) mtl_release(h->mt); free(h); }
