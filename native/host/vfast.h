// Fast corners (GW_FASTVTX), included by d3d9.c. fetch_vertices() asks what kind of model it has, which light is on and what the
// material is again for every corner. Here that is asked once for each draw, and 64 corners go through each step together. The sums are the
// same expressions in the same order, so the result is the same to the last bit. Anything unusual returns -1: the old way does it.
//   GW_FASTVTX=0 the old way; 1 (default) this; 2 check: both, every byte compared
#define VF 64
typedef struct { float v[4][VF]; } V4;
static int g_fastvtx = -1; static long vf_n, vf_v, vf_left, vf_bad;
static void vf_light(const State *s, int n, const V4 *pos, const V4 *nrm, int hc0, const V4 *c0, const V4 *c1, V4 *restrict out) {
  static V4 mD, mA, mE; const float *mt[3] = {(const float *)s->mat, (const float *)(s->mat + 16), (const float *)(s->mat + 48)}; V4 *mv[3] = {&mD, &mA, &mE};
  const V4 *src[3]; const int cv = s->rs[141]; const u32 from[3] = {s->rs[145], s->rs[147], s->rs[148]};
  for (int k = 0; k < 3; k++) { if (cv && from[k] == 1 && hc0) src[k] = c0; else if (cv && from[k] == 2) src[k] = c1; else { float m[4]; memcpy(m, mt[k], 16); for (int i = 0; i < 4; i++) for (int j = 0; j < VF; j++) mv[k]->v[i][j] = m[i]; src[k] = mv[k]; } }
  const V4 *D = src[0], *A = src[1], *E = src[2]; u32 ga = s->rs[139]; const float gam[3] = {((ga >> 16) & 255) / 255.f, ((ga >> 8) & 255) / 255.f, (ga & 255) / 255.f};
  V4 wn, r; const float *w = s->xf[256].m; const float zero = 0, one = 1;
  for (int j = 0; j < 3; j++) { const float a = w[j], b = w[4 + j], c = w[8 + j], d = w[12 + j]; for (int i = 0; i < n; i++) wn.v[j][i] = nrm->v[0][i] * a + nrm->v[1][i] * b + nrm->v[2][i] * c + zero * d; }
  for (int i = 0; i < n; i++) { float x = wn.v[0][i], y = wn.v[1][i], z = wn.v[2][i], nl = sqrtf(x * x + y * y + z * z); float qx = x / nl, qy = y / nl, qz = z / nl; int ok = nl > 0; wn.v[0][i] = ok ? qx : x; wn.v[1][i] = ok ? qy : y; wn.v[2][i] = ok ? qz : z; }
  for (int k = 0; k < 3; k++) for (int i = 0; i < n; i++) r.v[k][i] = E->v[k][i] + A->v[k][i] * gam[k];
  for (int L = 0; L < 8; L++) if (s->lighton[L]) {
    const u8 *l = s->light[L]; u32 type; memcpy(&type, l, 4); float ld[4], la[4], lp[3], dir[3]; memcpy(ld, l + 4, 16); memcpy(la, l + 36, 16); memcpy(lp, l + 52, 12); memcpy(dir, l + 64, 12);
    if (type == 3) {
      float Ldir[3]; for (int i = 0; i < 3; i++) Ldir[i] = -dir[i]; float ll = sqrtf(Ldir[0] * Ldir[0] + Ldir[1] * Ldir[1] + Ldir[2] * Ldir[2]); if (ll > 0) for (int i = 0; i < 3; i++) Ldir[i] /= ll;
      float nd[VF]; for (int i = 0; i < n; i++) { float q = wn.v[0][i] * Ldir[0] + wn.v[1][i] * Ldir[1] + wn.v[2][i] * Ldir[2]; nd[i] = q < 0 ? 0 : q; }
      for (int k = 0; k < 3; k++) for (int i = 0; i < n; i++) r.v[k][i] += one * (A->v[k][i] * la[k] + D->v[k][i] * ld[k] * nd[i]);
      continue; }
    float range, a0, a1, a2; memcpy(&range, l + 76, 4); memcpy(&a0, l + 84, 4); memcpy(&a1, l + 88, 4); memcpy(&a2, l + 92, 4);
    V4 wp; for (int j = 0; j < 3; j++) { const float a = w[j], b = w[4 + j], c = w[8 + j], d = w[12 + j]; for (int i = 0; i < n; i++) wp.v[j][i] = pos->v[0][i] * a + pos->v[1][i] * b + pos->v[2][i] * c + one * d; }
    for (int i = 0; i < n; i++) {
      float x = lp[0] - wp.v[0][i], y = lp[1] - wp.v[1][i], z = lp[2] - wp.v[2][i], d2 = 0; d2 += x * x; d2 += y * y; d2 += z * z; float d = sqrtf(d2);
      if (d > 0) { x /= d; y /= d; z /= d; } if (range > 0 && d > range) continue; float den = a0 + a1 * d + a2 * d2, att = den > 0 ? 1 / den : 1;
      float ll = sqrtf(x * x + y * y + z * z); if (ll > 0) { x /= ll; y /= ll; z /= ll; } float nd = wn.v[0][i] * x + wn.v[1][i] * y + wn.v[2][i] * z; if (nd < 0) nd = 0;
      for (int k = 0; k < 3; k++) r.v[k][i] += att * (A->v[k][i] * la[k] + D->v[k][i] * ld[k] * nd); }
  }
  for (int k = 0; k < 3; k++) for (int i = 0; i < n; i++) { float q = r.v[k][i]; out->v[k][i] = q < 0 ? 0 : q > 1 ? 1 : q; }
  for (int i = 0; i < n; i++) { float q = D->v[3][i]; out->v[3][i] = q < 0 ? 0 : q > 1 ? 1 : q; }
}
static int fetch_fast(State *s, int base, int first, int count, const u8 *up, int upstride, Vtx *out) {
  if (s->vs || base + (int64_t)first < 0 || count <= 0) return -1;
  El el[64]; int rhw, n = build_layout(s, el, &rhw); if (rhw) return -1;
  const u8 *p0[64]; u32 st[64]; int m = 0, ipos = -1, inrm = -1, ic[2] = {-1, -1};
  for (int k = 0; k < n; k++) { El e = el[k];
    if (up) { p0[m] = up + (size_t)first * upstride + e.off; st[m] = upstride; }
    else { if (e.stream < 0 || e.stream > 3) return -1; Obj *vb = s->vb[e.stream]; if (!vb) return -1; uint64_t q = s->vboff[e.stream], z = s->vbstride[e.stream]; uint64_t a = q + (uint64_t)(base + first) * z + e.off, b = a + (uint64_t)(count - 1) * z; if (b > vb->bsize || b > 0xFFFFFFF0u) return -1; p0[m] = P(vb->mem + (u32)a); st[m] = (u32)z; }
    if (e.usage == U_POS) { if (e.idx) continue; if (e.type != 2) return -1; ipos = m; } else if (e.usage == U_NRM) { if (e.type != 2) return -1; inrm = m; }
    else if (e.usage == U_COL) { if (e.type != 4 || e.idx > 1) return -1; ic[e.idx] = m; } else if (e.usage == U_TEX) { if (e.idx > 7) continue; if (e.type > 3) return -1; } else continue;
    el[m++] = e; }
  if (ipos < 0) return -1;
  Mat wv, wvp; matmul(&s->xf[256], &s->xf[2], &wv); matmul(&wv, &s->xf[3], &wvp); const int lighting = s->rs[137] != 0, fog = s->rs[28] && !s->rs[35]; const float one = 1;
  static const Vtx blank = {.t = {{0, 0, 0, 1}, {0, 0, 0, 1}, {0, 0, 0, 1}, {0, 0, 0, 1}, {0, 0, 0, 1}, {0, 0, 0, 1}, {0, 0, 0, 1}, {0, 0, 0, 1}}, .fog = 1};
  V4 pos, nrm, c[2], cl, o; if (inrm < 0) memset(&nrm, 0, sizeof nrm); for (int z = 0; z < 2; z++) if (ic[z] < 0) for (int k = 0; k < 4; k++) for (int i = 0; i < VF; i++) c[z].v[k][i] = z ? 0.f : 1.f;
  for (int at = 0; at < count; at += VF) {
    const int N = count - at < VF ? count - at : VF; Vtx *restrict v = out + at;
    { const u8 *p = p0[ipos] + (size_t)at * st[ipos]; const u32 z = st[ipos]; for (int i = 0; i < N; i++, p += z) { float f[3]; memcpy(f, p, 12); pos.v[0][i] = f[0]; pos.v[1][i] = f[1]; pos.v[2][i] = f[2]; } }
    if (lighting && inrm >= 0) { const u8 *p = p0[inrm] + (size_t)at * st[inrm]; const u32 z = st[inrm]; for (int i = 0; i < N; i++, p += z) { float f[3]; memcpy(f, p, 12); nrm.v[0][i] = f[0]; nrm.v[1][i] = f[1]; nrm.v[2][i] = f[2]; } }
    for (int q = 0; q < 2; q++) if (ic[q] >= 0) { const u8 *p = p0[ic[q]] + (size_t)at * st[ic[q]]; const u32 z = st[ic[q]]; for (int i = 0; i < N; i++, p += z) { u32 x; memcpy(&x, p, 4); c[q].v[0][i] = ((x >> 16) & 255) / 255.f; c[q].v[1][i] = ((x >> 8) & 255) / 255.f; c[q].v[2][i] = (x & 255) / 255.f; c[q].v[3][i] = (x >> 24) / 255.f; } }
    for (int j = 0; j < 4; j++) { const float a = wvp.m[j], b = wvp.m[4 + j], e = wvp.m[8 + j], d = wvp.m[12 + j]; for (int i = 0; i < N; i++) o.v[j][i] = pos.v[0][i] * a + pos.v[1][i] * b + pos.v[2][i] * e + one * d; }
    const V4 *cc = &c[0]; if (lighting) { vf_light(s, N, &pos, &nrm, ic[0] >= 0, &c[0], &c[1], &cl); cc = &cl; }
    for (int i = 0; i < N; i++) { v[i] = blank; v[i].x = o.v[0][i]; v[i].y = o.v[1][i]; v[i].z = o.v[2][i]; v[i].w = o.v[3][i]; for (int k = 0; k < 4; k++) { v[i].c[k] = cc->v[k][i]; v[i].sp[k] = c[1].v[k][i]; } }
    for (int k = 0; k < m; k++) if (el[k].usage == U_TEX) { const u8 *p = p0[k] + (size_t)at * st[k]; const u32 z = st[k]; const int t = el[k].idx, y = el[k].type;
      if (y == 1) for (int i = 0; i < N; i++, p += z) memcpy(v[i].t[t], p, 8); else for (int i = 0; i < N; i++, p += z) { float f[4]; read_el(p, y, f); memcpy(v[i].t[t], f, 16); } }
    if (fog) for (int i = 0; i < N; i++) { if (s->rs[140]) { float e[4], q[4] = {pos.v[0][i], pos.v[1][i], pos.v[2][i], 1}; xform(q, &wv, e); float d = s->rs[48] ? sqrtf(e[0] * e[0] + e[1] * e[1] + e[2] * e[2]) : fabsf(e[2]); v[i].fog = fog_factor(s->rs, s->rs[140], d); } else { float f = c[1].v[3][i]; v[i].fog = f < 0 ? 0 : f > 1 ? 1 : f; } }
  }
  return 0;
}
static void vf_report(void) { gw_log("fast corners: %ld draws, %ld corners; %ld draws the old way; different %ld", vf_n, vf_v, vf_left, vf_bad); }
static int fetch_any(State *s, int base, int first, int count, const u8 *up, int upstride, Vtx *out) {
  if (g_fastvtx < 0) { const char *e = getenv("GW_FASTVTX"); g_fastvtx = e ? atoi(e) : TARGET_OS_OSX;   // off on the iPhone until the check mode has run on one
    if (g_fastvtx || (e && *e == '/')) { gw_log("fast corners %s", g_fastvtx == 2 ? "in check mode" : "on"); atexit(vf_report); } }
  { static const char *f; static int o; if (!o) { o = 1; f = getenv("GW_FASTVTX"); if (f && *f != '/') f = NULL; } if (f) { static int fr = -1; if (fr != g_dev->frames) { fr = g_dev->frames; g_fastvtx = access(f, F_OK) == 0; } } }
  if (!g_fastvtx) return fetch_vertices(s, base, first, count, up, upstride, out);
  int r = fetch_fast(s, base, first, count, up, upstride, out); if (r < 0) { vf_left++; return fetch_vertices(s, base, first, count, up, upstride, out); }
  vf_n++; vf_v += count; if (g_fastvtx != 2) return r;
  static Vtx *q; static int cap; if (count > cap) { cap = 2 * count; q = realloc(q, sizeof(Vtx) * cap); } int r2 = fetch_vertices(s, base, first, count, up, upstride, q);
  if (r2 != r || memcmp(q, out, sizeof(Vtx) * count)) { if (vf_bad++ < 10) { const u32 *a = (u32 *)q, *b = (u32 *)out; size_t k = 0; while (a[k] == b[k]) k++; gw_log("fast corners DIFFERENT: corner %zu word %zu old %08x new %08x (light %u fog %u/%u/%u)", k / (sizeof(Vtx) / 4), k % (sizeof(Vtx) / 4), a[k], b[k], s->rs[137], s->rs[28], s->rs[35], s->rs[140]); } memcpy(out, q, sizeof(Vtx) * count); }
  return r;
}
