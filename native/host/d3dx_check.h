// Test only, included by d3dx.c. GW_HOSTD3DX=trace GW_XCHECK=<list of model files> [GW_XCHECK_OUT=<report>]:
// at the game's first model load, every file in the list is loaded twice, by Microsoft's d3dx9_31.dll and by our x_load, through a
// dummy allocator; meshes, materials, adjacency, skin weights, the blended mesh, the frame tree and the animation are read back
// through the COM methods and compared. Then the program ends. Exact data must be equal; floats that differ are reported with the
// largest difference.
typedef struct { char tag[32]; u32 n; u8 *d; } XRec;
typedef struct { XRec *r; int n, cap; } XList;
static XList *xc_cur; static u32 xc_out[2];   // what a failed load leaves in the two answers
static void xc_add(const char *tag, const void *p, u32 n) {
  XList *l = xc_cur; if (l->n == l->cap) { l->cap = l->cap ? 2 * l->cap : 64; l->r = realloc(l->r, l->cap * sizeof(XRec)); }
  XRec *r = &l->r[l->n++]; snprintf(r->tag, 32, "%s", tag); r->n = n; r->d = malloc(n + 1); if (n) memcpy(r->d, p, n); }
static void xc_free(XList *l) { for (int i = 0; i < l->n; i++) free(l->r[i].d); free(l->r); memset(l, 0, sizeof *l); }
static void xc_str(const char *tag, u32 p) { xc_add(tag, p ? (char *)P(p) : "(null)", p ? strlen((char *)P(p)) : 6); }
static double xc_fret(u32 obj, int slot, int n, u32 a1, u32 a2) {   // a method that answers in ST0; the x87 stack is put back
  u16 sw, tg; uc_reg_read(uc, UC_X86_REG_FPSW, &sw); uc_reg_read(uc, UC_X86_REG_FPTAG, &tg);
  if (n == 1) vcall(obj, slot, 1); else vcall(obj, slot, 3, a1, a2);
  double v = fpu_st0(); uc_reg_write(uc, UC_X86_REG_FPSW, &sw); uc_reg_write(uc, UC_X86_REG_FPTAG, &tg); return v; }
static u32 XC_CreateFrame(void) { u32 nm = ARG(1), pp = ARG(2), f = heap_alloc(80, 1); w32(f, nm ? gstrdup((char *)P(nm)) : 0); w32(pp, f); return 0; }
static u32 XC_DestroyFrame(void) { return 0; }
static u32 XC_CreateMeshContainer(void) {
  u32 a[9]; for (int i = 0; i < 9; i++) a[i] = ARG(i);
  u32 mesh = r32(a[2] + 4), nf = vcall(mesh, 4, 1);
  xc_str("container.name", a[1]); u32 ty = r32(a[2]); xc_add("container.type", &ty, 4); xc_add("materials.count", &a[5], 4);
  for (u32 i = 0; i < a[5] && a[3]; i++) { xc_add("material.f", P(a[3] + 72 * i), 68); xc_str("material.texture", r32(a[3] + 72 * i + 68)); }
  xc_add("adjacency", a[6] ? P(a[6]) : NULL, a[6] ? 12 * nf : 0); skd_mesh("mesh", mesh);
  if (!a[7]) { u32 q = heap_alloc(8, 1), r = vcall(mesh, 26, 7, 0x04000220, a[6], 0, 0, 0, q); xc_add("optimize.hr", &r, 4); if (!r) { skd_mesh("optimize", r32(q)); vcall(r32(q), 2, 1); } heap_free(q); }   // what the game does next
  if (a[7]) { u32 sk = a[7]; skd_skin(sk); u32 nb = vcall(sk, 9, 1), o = heap_alloc(16, 1);
    for (int k = 0; k < 2; k++) { memset(P(o), 0, 16); u32 pal = k ? (nb < 12 ? nb : 12) : nb;   // whole palette as the game asks, and a small one that needs several combinations
      if (k && nb <= 12) break;
      u32 r = vcall(sk, 26, 12, mesh, 0x220, pal, a[6], 0, 0, 0, o, o + 4, o + 8, o + 12); xc_add(k ? "blend12.hr" : "blend.hr", &r, 4);
      if (!r) { xc_add(k ? "blend12.counts" : "blend.counts", P(o), 8); skd_mesh(k ? "blend12" : "blend", r32(o + 12));
        u32 cb = r32(o + 8), p = vcall(cb, 3, 1), nc = r32(o + 4);
        for (u32 c = 0; c < nc; c++) { xc_add(k ? "blend12.combo" : "blend.combo", P(p + 24 * c), 20); xc_add(k ? "blend12.bones" : "blend.bones", P(r32(p + 24 * c + 20)), 4 * pal); }
        vcall(cb, 2, 1); vcall(r32(o + 12), 2, 1); } }
    heap_free(o); }
  u32 mc = heap_alloc(40, 1); w32(a[8], mc); return 0;
}
static void xc_tree(u32 f, const char *tag, int names) {
  for (; f; f = r32(f + 72)) { if (names) { xc_str("frame.name", r32(f)); u32 s[3] = {r32(f + 68) != 0, r32(f + 72) != 0, r32(f + 76) != 0}; xc_add("frame.shape", s, 12); }
    xc_add(tag, P(f + 4), 64); xc_tree(r32(f + 76), tag, names); } }
static void xc_tree_free(u32 f) { while (f) { u32 nx = r32(f + 72); xc_tree_free(r32(f + 76)); u32 mc = r32(f + 68); while (mc) { u32 m2 = r32(mc + 32); heap_free(mc); mc = m2; } if (r32(f)) heap_free(r32(f)); heap_free(f); f = nx; } }
static void xc_ctrl(u32 c, u32 root) {
  u32 mx[4] = {vcall(c, 3, 1), vcall(c, 4, 1), vcall(c, 5, 1), vcall(c, 6, 1)}, ns = vcall(c, 10, 1); xc_add("ctrl.max", mx, 16); xc_add("ctrl.sets", &ns, 4);
  u32 o = heap_alloc(64, 1);
  for (u32 s = 0; s < ns; s++) { vcall(c, 11, 3, s, o); u32 set = r32(o); xc_str("set.name", vcall(set, 3, 1));
    double per = xc_fret(set, 4, 1, 0, 0); xc_add("set.period.d", &per, 8); u32 na = vcall(set, 6, 1); xc_add("set.anims", &na, 4);
    u32 pt = vcall(set, 11, 1); xc_add("set.playback", &pt, 4); double tps = xc_fret(set, 12, 1, 0, 0); xc_add("set.ticks.d", &tps, 8);
    static const double at[] = {0, .013, .31, .5, .77, 1, 1.6, 2.25};
    for (int k = 0; k < 8; k++) { double t = at[k] * per, q; u32 w[2]; memcpy(w, &t, 8); q = xc_fret(set, 5, 3, w[0], w[1]); xc_add("set.periodic.d", &q, 8); }
    for (u32 i = 0; i < na; i++) { vcall(set, 7, 3, i, o); xc_str("anim.name", r32(o));
      for (int k = 0; k < 6; k++) { double t = at[k] * per; u32 w[2]; memcpy(w, &t, 8); memset(P(o + 16), 0, 40); vcall(set, 9, 7, w[0], w[1], i, o + 16, o + 28, o + 44); xc_add("anim.srt.f", P(o + 16), 40); } }
    vcall(set, 2, 1); }
  for (int k = 0; k < 4; k++) { double dt = (double[]){.02, .4, .9, 7.3}[k]; u32 w[2]; memcpy(w, &dt, 8); vcall(c, 13, 4, w[0], w[1], 0); xc_tree(root, "advance.f", 0); }
  heap_free(o); }
static u32 xc_vt(void) { static u32 obj; if (obj) return obj; static const struct { const char *n; int a; shim_fn f; } m[] = {{"XC_CreateFrame", 3, XC_CreateFrame}, {"XC_CreateMeshContainer", 9, XC_CreateMeshContainer}, {"XC_DestroyFrame", 2, XC_DestroyFrame}, {"XC_DestroyMeshContainer", 2, XC_DestroyFrame}};
  u32 vt = heap_alloc(16, 1); for (int i = 0; i < 4; i++) { shim_register("XCHK", m[i].n, m[i].a, m[i].f); shim_mark_co("XCHK", m[i].n); w32(vt + 4 * i, thunk_for("XCHK", m[i].n)); } obj = heap_alloc(8, 1); w32(obj, vt); return obj; }
static u32 xc_load(int own, const char *file, u32 dev, XList *l, uint64_t *ns) {
  u32 pf = heap_alloc(8, 1), nm = gstrdup(file); w32(pf, 0x11111111); w32(pf + 4, 0x22222222); xc_cur = l; u32 r; uint64_t t = mono_ns();
  if (own == 2) { r = fastx_load(file, 0x220, dev, xc_vt(), 0, pf, pf + 4); if (r == FASTX_NO) { heap_free(pf); heap_free(nm); xc_cur = NULL; return r; } }
  else if (own) { size_t n; u8 *d = read_whole(file, &n); r = d ? x_load(d, n, file, 0x220, dev, xc_vt(), 0, pf, pf + 4) : 0x80070002u; free(d); }
  else r = gcall(taddr[T_D3DXLoadMeshHierarchyFromXA], 7, nm, 0x220, dev, xc_vt(), 0, pf, pf + 4);
  *ns += mono_ns() - t; xc_out[0] = r32(pf); xc_out[1] = r32(pf + 4); u32 ok = r == 0; xc_add("load.ok", &ok, 4);
  if (!r) { u32 has = r32(pf + 4) != 0; xc_tree(r32(pf), "frame.f", 1); xc_add("ctrl.present", &has, 4); if (has) { xc_ctrl(r32(pf + 4), r32(pf)); vcall(r32(pf + 4), 2, 1); } xc_tree_free(r32(pf)); }
  heap_free(pf); heap_free(nm); xc_cur = NULL; return r; }
static int xc_isf(const char *t) { size_t n = strlen(t); return (n > 2 && !strcmp(t + n - 2, ".f")) || !strcmp(t, "bone.weights") || !strcmp(t, "bone.offset"); }
// GW_XBONES=<list> with GW_HOSTD3DX=trace GW_FASTBONES=2: every action of every listed model at many times, our bone maths (bones.h) and the original from the same state
static int xb_dcmp(const void *a, const void *b) { double x = *(const double *)a, y = *(const double *)b; return x < y ? -1 : x > y; }
static void xb_at(u32 c, double t) { u32 w[2]; memcpy(w, &t, 8); vcall(c, 21, 4, 0, w[0], w[1]); vcall(c, 13, 4, 0, 0, 0);
  if (bones_mode() == 3) for (int k = 0; k < 2; k++) {   // the way back: the same pose three times, one of them by the original through the stub; all must be equal
    unsigned long o = bn_n[BN_OK]; bn_regs(c); bn_save(1); vcall(c, 13, 4, 0, 0, 0); if (bn_n[BN_OK] == o) {} bn_save(2); bn_cmp("way back", c); } }
static u32 xb_rand(void) { static u32 r = 12345; r ^= r << 13; r ^= r >> 17; return r ^= r << 5; }
static u32 xb_mul(u32 f, u32 up, u32 mul, u32 tmp, u32 *bad) { u32 n = 0; for (; f; f = r32(f + 72)) { u32 w = heap_alloc(64, 1); if (up) { float o[16]; bn_mul(o, P(f + 4), P(up)); gcall(mul, 3, w, f + 4, up); n++; if (memcmp(o, P(w), 64)) ++*bad; } else memcpy(P(w), P(f + 4), 64); n += xb_mul(r32(f + 76), w, mul, tmp, bad); heap_free(w); } return n; }
static void xbones_run(u32 dev, FILE *f, FILE *o) {
  char line[1000]; int n = 0, anim = 0, failed = 0, bad = 0; unsigned long sets = 0, polls = 0, mults = 0; u32 mbad = 0, mul = guest_export(g_d3dxmod, "D3DXMatrixMultiply"); skd_on = 0; if (bones_mode() < 2 || !bn_orig) gw_fatal("xbones: GW_FASTBONES=2 or 3 is needed");
  fprintf(o, "d3dx: normalise routine at %08x, multiply at %08x, processor choice %u (base %08x)\n", r32(g_d3dxmod->base + 0x224068), r32(g_d3dxmod->base + 0x224054), r32(g_d3dxmod->base + 0x22429c), g_d3dxmod->base);
  while (fgets(line, sizeof line, f)) { line[strcspn(line, "\r\n")] = 0; if (!*line) continue; n++;
    XList x = {0}; xc_cur = &x; u32 pf = heap_alloc(8, 1), nm = gstrdup(line), r = gcall(taddr[T_D3DXLoadMeshHierarchyFromXA], 7, nm, 0x220, dev, xc_vt(), 0, pf, pf + 4); heap_free(nm); xc_free(&x); xc_cur = NULL;
    if (r) { failed++; heap_free(pf); continue; } u32 root = r32(pf), c = r32(pf + 4); if (!c) { xc_tree_free(root); heap_free(pf); continue; } anim++;
    unsigned long d0 = bn_diff, n0[BN_WHY]; memcpy(n0, bn_n, sizeof n0); u32 ns = vcall(c, 10, 1), b0 = mbad; int kmin = 1 << 30, kmax = 0, dup = 0, miss = 0;
    { u32 q = heap_alloc(8, 1); if (!vcall(c, 41, 6, vcall(c, 3, 1), vcall(c, 4, 1), vcall(c, 5, 1), vcall(c, 6, 1), q)) { vcall(c, 2, 1); c = r32(q); } heap_free(q); }   // the game animates a clone
    for (u32 s = 0; s < ns; s++) { sets++; vcall(c, 11, 3, s, pf); u32 set = r32(pf); vcall(c, 16, 3, 0, set); int own = r32(set) == bn_vt; double per = DB(P(set + 0x20)), tps = DB(P(set + 0x18));
      double *t = malloc(8 * 4000); int nt = 0; if (own) { u32 na = r32(set + 0x38), an = r32(set + 0x3c), tot = 0; for (u32 i = 0; i < na; i++) for (int k = 0; k < 3; k++) { int kn = r32(an + 0x44 * i + 4 + 4 * k); tot += kn; if (kn < kmin) kmin = kn; if (kn > kmax) kmax = kn; const u8 *kp = P(r32(an + 0x44 * i + 16 + 4 * k)); int st = k == 1 ? 20 : 16; for (int z = 1; z < kn; z++) if (FL(kp + st * z) <= FL(kp + st * (z - 1))) dup++; }
        u32 step = tot / 150 + 1, at = 0; for (u32 i = 0; i < na; i++) for (int k = 0; k < 3; k++) { u32 kn = r32(an + 0x44 * i + 4 + 4 * k); const u8 *kp = P(r32(an + 0x44 * i + 16 + 4 * k)); for (u32 z = 0; z < kn; z++) if (at++ % step == 0 && nt < 300) { double v = FL(kp + (k == 1 ? 20 : 16) * z) / tps; t[nt++] = v; t[nt++] = (float)v; } }
        u32 mp = r32(r32(c + 0x30) + 4 * r32(r32(c + 0x54) + 0x20)); for (u32 i = 0; i < r32(c + 0x18); i++) if (r32(mp + 4 * i) == 0xFFFFFFFFu) miss++; }
      double e[] = {0, per, nextafter(per, 0), nextafter(per, 1e9), -0.013, 2.5 * per, 1000.3 * per + .01, 1e-9}; for (int i = 0; i < 8; i++) t[nt++] = e[i]; for (int i = 0; i < 24; i++) t[nt++] = per * (xb_rand() / 4294967296.0);
      for (int i = 0; i < 40; i++) t[nt++] = (float)(i / 60.0); qsort(t, nt, 8, xb_dcmp); for (int i = 0; i < nt; i++) xb_at(c, t[i]); polls += nt;                    // forwards, as in play
      for (int i = 0; i < nt / 2; i++) xb_at(c, t[xb_rand() % nt]); polls += nt / 2; mults += xb_mul(root, 0, mul, 0, &mbad); vcall(set, 2, 1); free(t); }   // in any order
    if (ns > 1) {   // two actions at once, other weights, slower, priorities: the game never does this; it must go to the original and be right
      u32 a1 = 0; vcall(c, 11, 3, 0, pf); a1 = r32(pf); vcall(c, 16, 3, 0, a1); vcall(a1, 2, 1); vcall(c, 11, 3, 1, pf); a1 = r32(pf); vcall(c, 16, 3, 1, a1); vcall(a1, 2, 1); float fw = .3f, one = 1; u32 b, bo; memcpy(&b, &fw, 4); memcpy(&bo, &one, 4);
      vcall(c, 22, 3, 1, 1); for (int p = 0; p < 2; p++) { vcall(c, 18, 3, 1, p); vcall(c, 20, 3, 1, b); for (int i = 0; i < 9; i++) { xb_at(c, i * .07); polls++; } }
      vcall(c, 22, 3, 0, 0); for (int i = 0; i < 9; i++) { xb_at(c, i * .07); polls++; } vcall(c, 20, 3, 1, bo); for (int i = 0; i < 9; i++) { xb_at(c, i * .07); polls++; } }
    unsigned long df = bn_diff - d0; if (df || mbad != b0) bad++; fprintf(o, "%s %s sets %u keys %d-%d same-time keys %d bones without keys %d different %lu/%u ours %lu left", df || mbad != b0 ? "DIFF" : "OK", line, ns, kmin, kmax, dup, miss, df, mbad - b0, bn_n[0] - n0[0]);
    for (int i = 1; i < BN_WHY; i++) if (bn_n[i] - n0[i]) fprintf(o, " %s %lu", bn_why[i], bn_n[i] - n0[i]); fprintf(o, "\n"); vcall(c, 2, 1); xc_tree_free(root); heap_free(pf);
    if (n % 200 == 0) { fprintf(o, "at %d\n", n); fflush(o); } }
  fprintf(o, "DONE files %d animated %d not loaded %d with a difference %d; actions %lu, poses compared %lu, bones %lu, different %lu, largest difference %g; bone x parent %lu different %u\n", n, anim, failed, bad, sets, polls, bn_bones, bn_diff, bn_worst, mults, mbad); fclose(o); fclose(f); _exit(0); }
static void xcheck_run(u32 dev) {
  { static int once; const char *lb = getenv("GW_XBONES"); if (!once++ && lb && *lb) { FILE *f = fopen(lb, "r"), *o = fopen(getenv("GW_XCHECK_OUT") ? getenv("GW_XCHECK_OUT") : "xbones.txt", "w"); if (!f || !o) gw_fatal("xbones: files"); xbones_run(dev, f, o); } }
  static int done; const char *lf = getenv("GW_XCHECK"); if (done || !lf || !*lf) return; done = 1; FILE *f = fopen(lf, "r"), *o = fopen(getenv("GW_XCHECK_OUT") ? getenv("GW_XCHECK_OUT") : "xcheck.txt", "w"); if (!f || !o) gw_fatal("xcheck: files");
  char line[1000]; int n = 0, same = 0, ulp = 0, bad = 0, both = 0, nst = 0, sst = 0, left = 0; double worst = 0; uint64_t t0 = 0, t1 = 0; skd_on = 0;   // our own convert must not log itself
  while (fgets(line, sizeof line, f)) { line[strcspn(line, "\r\n")] = 0; if (!*line) continue; n++;
    if (getenv("GW_XCHECK_LEAK")) {   // what 100 loads leave behind in the game's memory, with either loader (the dummy allocator is the same for both)
      long g[2]; for (int w = 0; w < 2; w++) { u32 us, l0, l1, bi; for (int k = 0; k < 110; k++) { if (k == 10) heap_stats(&us, &l0, &bi); XList x = {0}; uint64_t t = 0; if (xc_load(w ? 2 : 0, line, dev, &x, &t) == FASTX_NO) k = 1000; xc_free(&x); } heap_stats(&us, &l1, &bi); g[w] = (long)l1 - (long)l0; }
      fprintf(o, "LEAK %s 100 loads: original %+ld KB, ours %+ld KB\n", line, g[0], g[1]); continue; }
    XList a = {0}, b = {0}; int fast = !getenv("GW_XCHECK_FULL"); u32 rb = xc_load(fast ? 2 : 1, line, dev, &b, &t1);
    if (rb == FASTX_NO && getenv("GW_XCHECK_LEFT")) { uint64_t t = 0; u32 r = xc_load(0, line, dev, &a, &t); fprintf(o, "LEFT %s original %08x answers %08x %08x %.2f ms\n", line, r, xc_out[0], xc_out[1], t / 1e6); left++; t0 += t; xc_free(&a); xc_free(&b); continue; }
    if (rb == FASTX_NO) { left++; xc_free(&b); fprintf(o, "LEFT %s\n", line); continue; } u32 ra = xc_load(0, line, dev, &a, &t0);
    if (ra && rb) { both++; fprintf(o, "BOTHFAIL %s %08x %08x\n", line, ra, rb); xc_free(&a); xc_free(&b); continue; }
    char why[300] = "", tags[400] = ""; double mx = 0; int hard = a.n != b.n; if (hard) snprintf(why, sizeof why, "records %d/%d", a.n, b.n);
    for (int i = 0; i < a.n && i < b.n; i++) { XRec *x = &a.r[i], *y = &b.r[i]; if (!strcmp(x->tag, y->tag) && x->n == y->n && !memcmp(x->d, y->d, x->n)) continue;
      double d = 0; int soft = !strcmp(x->tag, y->tag) && x->n == y->n; size_t tl = strlen(x->tag);
      if (soft && xc_isf(x->tag)) { for (u32 k = 0; k + 4 <= x->n; k += 4) { float p, q; memcpy(&p, x->d + k, 4); memcpy(&q, y->d + k, 4); double e = fabs((double)p - q) / (fabs(p) > 1 ? fabs(p) : 1); if (!(e <= d)) d = e; } }
      else if (soft && tl > 2 && !strcmp(x->tag + tl - 2, ".d")) { double p, q; memcpy(&p, x->d, 8); memcpy(&q, y->d, 8); d = fabs(p - q) / (fabs(p) > 1 ? fabs(p) : 1); }
      else soft = 0;
      if (soft && d < 1e-5) { if (d > mx) mx = d; if (!mx) mx = 1e-12; continue; }
      { char tn[40]; snprintf(tn, sizeof tn, " %s", x->tag); if (!strstr(tags, tn) && strlen(tags) < 300) strcat(tags, tn); }
      if (!hard++ || !*why || why[0] == 'r' && why[6] == 's') { u32 k = 0; while (k < x->n && k < y->n && x->d[k] == y->d[k]) k++; int w = snprintf(why, sizeof why, "record %d %s/%s bytes %u/%u first at %u diff %g dll", i, x->tag, y->tag, x->n, y->n, k, d); u32 k4 = k & ~3u; for (int z = 0; z < 2; z++) { XRec *e = z ? y : x; if (z) w += snprintf(why + w, sizeof why - w, " own"); for (u32 q = k4; q < k4 + 12 && q < e->n; q += 4) { u32 v = 0; memcpy(&v, e->d + q, e->n - q < 4 ? e->n - q : 4); w += snprintf(why + w, sizeof why - w, " %08x", v); } } } }
    int st = 1; for (int i = 0; i < a.n; i++) if (!strcmp(a.r[i].tag, "skin.nbones") || !strcmp(a.r[i].tag, "ctrl.max")) st = 0; for (int i = 0; i < b.n; i++) if (!strcmp(b.r[i].tag, "skin.nbones") || !strcmp(b.r[i].tag, "ctrl.max")) st = 0;
    nst += st; if (st && !hard && !(mx > 0)) sst++;
    if (hard) { bad++; fprintf(o, "DIFF %s %s records %d/%d | %s |%s\n", st ? "static" : "moving", line, a.n, b.n, why, tags); } else if (mx > 0) { ulp++; if (mx > worst) worst = mx; } else { same++; size_t fn; u8 *fd = read_whole(line, &fn); if (fd) { fprintf(o, "OK %016llx %s\n", (unsigned long long)fnv(fd, fn, 0xcbf29ce484222325ull), line); free(fd); } }
    xc_free(&a); xc_free(&b);
    if (n % 200 == 0) { fprintf(o, "at %d: same %d, rounding only %d (largest %g), different %d, both refuse %d; left to the original %d; static %d of which same %d; dll %.1f s, own %.1f s\n", n, same, ulp, worst, bad, both, left, nst, sst, t0 / 1e9, t1 / 1e9); fflush(o); } }
  fprintf(o, "DONE %d files: same %d, rounding only %d (largest %g), different %d, both refuse %d; left to the original %d; static %d of which same %d; dll %.1f s, own %.1f s\n", n, same, ulp, worst, bad, both, left, nst, sst, t0 / 1e9, t1 / 1e9); fclose(o); fclose(f); _exit(0); }
