// The graphics hand-over on a second core (GW_DRAWTHREAD), included by d3d9.c; Metal only.
//   0 off: the game's thread does it, as before. 1 (default on the Mac): on while a scene has many draws, off in quiet ones.
//   2 always. 3 always, as a stress test: random pauses in the second thread, and each batch and the pictures it reads are summed
//   when they are handed over and again when they have been used; a difference is logged. GW_RQN=2 makes the ring as short as it goes.
//
// WHO MAY TOUCH WHAT. G = the game's thread, D = the drawing thread. A batch belongs to G until rq_submit, to D until it is counted in
// mw_done, then to G again. Batches run one at a time in the order they were handed over, so what is drawn, and in what order, is the same.
//   the batch being built, vbuf, sv*, RS, ser_*, rser, wser            G only
//   all statics of mtl.m that draw (cb, enc, vbuf, pipes ...), mvb, gvb   D while the thread is on; G only after mw_idle()
//   a surface's memory, cache, dirty, mcpu, mt, soft, softref, mgpu, hi, gl, paste, mixed, mrt
//                                                                     D while a batch that names it is waiting or running; G after obj_sync(s)
//   letters (glyph.c), larger pictures (hitex.c), sheets, g_rscale, g_nat, g_softcut, mtl_msaa, mgpu_list
//                                                                     D while any batch is waiting or running; G after mw_idle()
//   objects that are freed                                            G after rq_sync() (as before: the graphics chip has to be done too)
//   g_sc, gt_* and other counts for the log                           either; a count may be off by one, nothing is decided by them
// G alone hands batches over, so once mw_idle() has returned D stays idle until G's next rq_submit. Present starts with mw_idle(): never
// more than the end of one frame is outstanding, so the picture is not later than before. D sleeps on a condition when it has nothing to do.
#include <pthread.h>
static void batch_reset(Batch *b); static void rq_submit(void); static void rq_sync(void);
static int mw_mode = -1, mw_on; static int mw_started; static unsigned long mw_done, mw_sub;   // finished, and handed over (under mw_mu). Not rq_sub: that also counts batches drawn while the thread is off
static uint64_t mw_ns; static unsigned long mw_batches, mw_waits, mw_bad, mw_frames, mw_flips;
static pthread_mutex_t mw_mu = PTHREAD_MUTEX_INITIALIZER; static pthread_cond_t mw_go = PTHREAD_COND_INITIALIZER, mw_fin = PTHREAD_COND_INITIALIZER;
static uint64_t mw_sums[RQ_MAX];
static uint64_t mw_sum(uint64_t h, const void *p, size_t n) { const u8 *b = p; for (; n >= 8; n -= 8, b += 8) { uint64_t x; memcpy(&x, b, 8); h = (h ^ x) * 0x9E3779B97F4A7C15ull; h ^= h >> 29; } for (; n; n--, b++) h = (h ^ *b) * 0x100000001b3ull; return h; }
static uint64_t mw_batch_sum(const Batch *b) {   // the batch, and the memory of every picture it samples that the game can write to
  uint64_t h = mw_sum(1, b->tris, sizeof(Tri) * b->ntri); h = mw_sum(h, b->gv, sizeof(MtlV) * b->ngv); h = mw_sum(h, b->gi, 4 * (size_t)b->ngi); Obj *seen[256]; int ns = 0;
  for (int j = 0; j < b->nj; j++) { const Job *q = &b->jobs[j]; h = mw_sum(h, &q->kind, sizeof q->kind); if (!q->kind) h = mw_sum(h, &q->st, sizeof q->st); h = mw_sum(h, &q->cx0, 16);
    if (!q->kind) for (int st = 0; st < 8; st++) { Obj *t = q->st.tex[st], *l = t ? (t->kind == K_SURF ? t : t->lv[0]) : NULL; if (!l || !l->mem || (l->usage & 1)) continue; int k = 0; while (k < ns && seen[k] != l) k++; if (k < ns || ns == 256) continue; seen[ns++] = l; h = mw_sum(h, P(l->mem), l->size); } }
  return h; }
static void *mw_thread(void *a) { (void)a; extern void gw_set_qos_workers(void); gw_set_qos_workers(); pthread_setname_np("gw-draw"); unsigned rnd = 1;
  pthread_mutex_lock(&mw_mu);
  for (;;) { while (mw_done >= mw_sub) pthread_cond_wait(&mw_go, &mw_mu); unsigned long i = mw_done; Batch *b = &bq[i % RQ_N]; pthread_mutex_unlock(&mw_mu);
    uint64_t t = tcpu_ns(); if (mw_mode == 3 && (rnd = rnd * 1103515245u + 12345u) >> 28 < 6) usleep((rnd >> 16 & 4095) + 1);
    mtl_run_batch(b);
    if (mw_mode == 3 && mw_batch_sum(b) != mw_sums[i % RQ_N] && mw_bad++ < 20) gw_log("drawing thread: batch %lu was changed while it was being drawn", i);
    mw_ns += tcpu_ns() - t; mw_batches++;
    pthread_mutex_lock(&mw_mu); mw_done = i + 1; pthread_cond_signal(&mw_fin); }
  return NULL; }
static void mw_wait(unsigned long need) {   // G: until D has finished the first `need` batches
  if (!mw_on) return; uint64_t t0 = 0; pthread_mutex_lock(&mw_mu); if (mw_done < need) { t0 = mono_ns(); mw_waits++; while (mw_done < need) pthread_cond_wait(&mw_fin, &mw_mu); } pthread_mutex_unlock(&mw_mu); if (t0) g_rq_wait_ns += mono_ns() - t0; }
void mw_idle(void) { mw_wait(rq_sub); }   // G: nothing is waiting or running
static void mw_report(void) { gw_log("drawing thread: on for %lu frames (switched %lu times), %lu batches, %.1f s of work, the game waited %lu times; changed while drawn %lu", mw_frames, mw_flips, mw_batches, mw_ns / 1e9, mw_waits, mw_bad); }
static void mw_exit(void) {   // the program ends: let the batch in hand finish, at most half a second
  if (!mw_on) return; for (int i = 0; i < 100; i++) { pthread_mutex_lock(&mw_mu); int d = mw_done >= mw_sub; pthread_mutex_unlock(&mw_mu); if (d) break; usleep(5000); } mw_report(); }
static void mw_frame(long draws) {   // G, at the start of Present, D idle: on or off for the next frame
  if (mw_mode < 0) { const char *e = getenv("GW_DRAWTHREAD"); mw_mode = e ? *e == '/' ? 4 : atoi(e) : TARGET_OS_OSX ? 1 : 0; if (!g_metal || nrth > 1 || !TARGET_OS_OSX) mw_mode = 0; }   // the iPhone's restart inside the program (runreset.h) does not know this thread
  static int first; if (!mw_mode || ++first < 4) return;   // the first Present jobs still read the test switches
  { static const char *f; static int o; if (!o) { o = 1; f = getenv("GW_DRAWTHREAD"); if (f && *f != '/') f = NULL; } if (f) mw_mode = access(f, F_OK) == 0 ? 1 : 4; }   // a test aid: on while the file is there
  static int lo, hi; static int up, down; if (!up) { const char *e = getenv("GW_DRAWTHREAD_AT"); up = e ? atoi(e) : 700; down = up * 2 / 3; }
  hi = draws >= up ? hi + 1 : 0; lo = draws < down ? lo + 1 : 0; int want = mw_mode == 4 ? 0 : mw_mode > 1 ? 1 : mw_on ? lo < 60 : hi >= 5; mw_frames += mw_on;
  if (want == mw_on) return;
  if (want && !mw_started) { mw_started = 1; pthread_t t; if (pthread_create(&t, NULL, mw_thread, NULL)) { gw_log("drawing thread: could not be started"); mw_mode = 0; return; } pthread_detach(t); atexit(mw_exit); gw_log("drawing thread: ready (mode %d)", mw_mode); }
  pthread_mutex_lock(&mw_mu); mw_done = mw_sub = rq_sub; mw_on = want; pthread_mutex_unlock(&mw_mu); mw_flips++; }
static void mw_push(void) {   // G: hand the batch over
  if (mw_mode == 3) mw_sums[bbuild] = mw_batch_sum(&bq[bbuild]);
  pthread_mutex_lock(&mw_mu); mw_sub = ++rq_sub; pthread_cond_signal(&mw_go); pthread_mutex_unlock(&mw_mu);
  if (rq_sub >= RQ_N) mw_wait(rq_sub - RQ_N + 1); }
static void mw_obj(Obj *s) { if (!mw_on) return; unsigned long n = s->rser > s->wser ? s->rser : s->wser; mw_wait(n > rq_sub ? rq_sub : n); }   // G: until D has finished with s
// GW_DRAWREPLAY=/file (a test aid): when the file appears, the batches of one whole frame are kept and drawn again 10 times, while the game waits:
// four times on the game's thread (the control: does the frame depend on what was there before?), then by turns. Every pixel has to be the same.
static Batch *mr_b; static int mr_n, mr_state;
static void mr_copy(Batch *d, const Batch *s) { batch_reset(d); if (d->cj < s->nj) d->jobs = realloc(d->jobs, sizeof(Job) * (d->cj = s->nj)); if (d->ctri < s->ntri) d->tris = realloc(d->tris, sizeof(Tri) * (d->ctri = s->ntri)); if (d->cgv < s->ngv) d->gv = realloc(d->gv, sizeof(MtlV) * (d->cgv = s->ngv)); if (d->cgi < s->ngi) d->gi = realloc(d->gi, 4 * (size_t)(d->cgi = s->ngi));
  d->nj = 0; for (int i = 0; i < s->nj; i++) if (s->jobs[i].kind != 2) d->jobs[d->nj++] = s->jobs[i]; memcpy(d->tris, s->tris, sizeof(Tri) * (d->ntri = s->ntri)); memcpy(d->gv, s->gv, sizeof(MtlV) * (d->ngv = s->ngv)); memcpy(d->gi, s->gi, 4 * (size_t)(d->ngi = s->ngi)); }
static void mr_keep(const Batch *b) { if (mr_state != 1) return; mr_b = realloc(mr_b, sizeof(Batch) * (mr_n + 1)); memset(&mr_b[mr_n], 0, sizeof(Batch)); mr_copy(&mr_b[mr_n++], b); }
static void mr_present(Obj *bb) {   // G, at the end of Present
  static const char *f; static int once, was, saved; if (!once) { once = 1; f = getenv("GW_DRAWREPLAY"); } if (!f || !mw_started) return;
  if (!mr_state) { int is = access(f, F_OK) == 0; if (is && !was) { mr_state = 1; mr_n = 0; saved = mw_mode; } was = is; return; }
  mr_state = 0; extern uint8_t *mtl_copy_out(void *, int *, int *); uint8_t *first = NULL; int W = 0, H = 0; long col[10] = {0}, alp[10] = {0}; int big[10] = {0}; uint64_t h[10]; int jobs = 0, same = 1; const int on = mw_on; for (int i = 0; i < mr_n; i++) jobs += mr_b[i].nj;
  for (int k = 0; k < 10; k++) { mw_idle(); pthread_mutex_lock(&mw_mu); mw_done = mw_sub = rq_sub; mw_on = k >= 4 && !(k & 1); pthread_mutex_unlock(&mw_mu); mw_mode = k == 8 ? 3 : 2;
    for (int i = 0; i < mr_n; i++) { mr_copy(&bq[bbuild], &mr_b[i]); if (bq[bbuild].nj) rq_submit(); }
    mw_idle(); int w1, h1; uint8_t *px = mtl_copy_out(gpu_surface(bb), &w1, &h1); if (!first) { first = px; W = w1; H = h1; }
    h[k] = mw_sum(7, px, (size_t)w1 * h1 * 4); same &= h[k] == h[0]; if (h[k] != h[0]) for (size_t i = 0; i < (size_t)W * H; i++) { int m = 0; for (int q = 0; q < 3; q++) { int e = abs(px[i * 4 + q] - first[i * 4 + q]); if (e > m) m = e; } col[k] += m > 0; if (m > big[k]) big[k] = m; alp[k] += px[i * 4 + 3] != first[i * 4 + 3]; }
    if (px != first) free(px); }
  free(first);
  pthread_mutex_lock(&mw_mu); mw_done = mw_sub = rq_sub; mw_on = on; pthread_mutex_unlock(&mw_mu); mw_mode = saved;
  int ctl = h[0] == h[1] && h[1] == h[2] && h[2] == h[3]; char t[600]; int n = 0; for (int k = 0; k < 10; k++) n += snprintf(t + n, sizeof t - n, " %s%04x/%ld/%d/%ld", k >= 4 && !(k & 1) ? "T" : "", (unsigned)(h[k] & 0xffff), col[k], big[k], alp[k]);
  gw_log("drawing thread: one frame, %dx%d, %d batches, %d draws, drawn 10 times: %s%s", W, H, mr_n, jobs, same ? "every pixel the same" : ctl ? "PICTURES DIFFERENT" : "the frame differs on the game's thread alone", t);
  for (int i = 0; i < mr_n; i++) { free(mr_b[i].jobs); free(mr_b[i].tris); free(mr_b[i].gv); free(mr_b[i].gi); } mr_n = 0; }
