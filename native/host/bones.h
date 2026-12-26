// Fast bones (GW_FASTBONES), included by d3dx.c. The function in Microsoft's d3dx9_31.dll that works out where every bone is
// (0x437dc9 at its preferred base, thiscall, no arguments, called at the end of AdvanceTime) in our own code. Everything else of the animation
// controller stays Microsoft's: loading, cloning, time, events, clean-up. Ported from the disassembly, operation by
// operation: the guest's x87 runs at 53 bits, so its sums are C doubles, and it rounds to float exactly where the DLL stores one.
// Only for what the game does: one action with weight 1. Anything else returns 0 and the original runs.
//   GW_FASTBONES=0 the original always; 1 (default) ours; 2 check: both on every call, every bit they write compared;
//   3 test of the way back: every third call is refused, so the original runs through the stub as it would for a blend
#define BN_RVA 0x37dc9u
#define BN_SET_VT 0x1e18u      // ID3DXKeyframedAnimationSet
#define BN_KNOWN 0xd0110b8191aabd3cull  // fingerprint of the six pieces of the DLL this was ported from, loaded at 0x05000000
#define BN_CHAIN 0x7af6c0u     // GodsWar.exe: bone matrix = own matrix x the parent's, down the skeleton
enum { BN_OK, BN_TRACKS, BN_WEIGHT, BN_SET, BN_PINGPONG, BN_NOKEYS, BN_NUMBER, BN_CPU, BN_TEST, BN_WHY };
static const char *bn_why[] = {"ours", "several actions", "weight", "other set", "back and forth", "no keys", "number", "processor not chosen yet", "refused for the test"};
static unsigned long bn_n[BN_WHY], bn_bones, bn_chain_n, bn_chain_bones, bn_diff;
static u32 bn_vt, bn_base; static int bones_mode(void);
// the DLL picks its routines for the processor at the first call: ours are the SSE2 ones. Until then, or with others, the original runs
static int bn_cpu(void) { return r32(bn_base + 0x224068) == bn_base + 0x217391 && r32(bn_base + 0x224054) == bn_base + 0x219527; }
#define FL(p) (*(const float *)(p))
#define DB(p) (*(const double *)(p))
typedef struct { int a, b; double num, den; } BnSpan;
// which two keys: the DLL's search from the place where the last one ended (the cursor is kept in the set)
static BnSpan bn_find(const u8 *k, u32 st, u32 n, double t, u32 *cur) {
  #define KT(i) ((double)FL(k + (size_t)(i) * st))
  BnSpan s; if (KT(0) < t && t < KT(n - 1) && n > 1) {
    u32 hi = n, c = *cur, lo; int found = 0;
    if (KT(c + 1) < t) { c++; lo = c; if (t <= KT(c + 1)) found = 1; else hi = n - 1; }
    else if (t < KT(c)) { hi = c; c--; lo = 0; if (KT(c) <= t) found = 1; }
    else { hi = c; lo = c; }
    if (!found) while (lo < hi) { c = (hi + lo) >> 1; if (t < KT(c)) hi = c; else if (KT(c + 1) < t) lo = c + 1; else break; }
    *cur = c; s.a = c; s.b = c + 1; s.den = KT(c + 1) - KT(c); s.num = t - KT(c); return s; }
  s.a = s.b = t <= KT(0) ? 0 : (int)n - 1; s.num = s.den = 0; return s;
  #undef KT
}
static double bn_frac(BnSpan s) { double f = s.num / s.den; if (0 <= f) { if (1 < f) f = 1; } else f = 0; return f; }
static void bn_vec(const u8 *k, u32 n, double t, u32 *cur, float *o) {   // scale and place: keys of 16 bytes {time, x, y, z}
  BnSpan s = bn_find(k, 16, n, t, cur); const float *a = (const float *)(k + 16 * s.a + 4), *b = (const float *)(k + 16 * s.b + 4);
  if (1e-8 < s.den) { double f = bn_frac(s); for (int i = 0; i < 3; i++) o[i] = (float)(((double)b[i] - a[i]) * f + a[i]); } else memcpy(o, a, 12); }
static void bn_norm(float *q) {   // D3DXQuaternionNormalize, the DLL's SSE2 version; the emulator's rsqrtss is 1 / sqrt, rounded twice
  float s = (q[0] * q[0] + q[1] * q[1]) + (q[2] * q[2] + q[3] * q[3]), r = 1.0f / sqrtf(s), c = 3.0f - s * (r * r);
  c = c * 0.5f; c = c * r; for (int i = 0; i < 4; i++) q[i] = q[i] * c; }
static void bn_rot(const u8 *k, u32 n, double t, u32 *cur, float *o) {   // keys of 20 bytes {time, x, y, z, w}, kept as the conjugate
  BnSpan s = bn_find(k, 20, n, t, cur); const float *p = (const float *)(k + 20 * s.a + 4), *q = (const float *)(k + 20 * s.b + 4);
  float a[4] = {-p[0], -p[1], -p[2], p[3]}, b[4] = {-q[0], -q[1], -q[2], q[3]};
  if (1e-8 < s.den) { double f = bn_frac(s); for (int i = 0; i < 4; i++) o[i] = (float)(((double)b[i] - a[i]) * f + a[i]); bn_norm(o); } else memcpy(o, a, 16); }
static void bn_matrix(u8 *g, const float *S, const float *q, const float *T) {
  float o[16], x = q[0], y = q[1], z = q[2], w = q[3], x2 = (float)(x * 2.0), y2 = (float)(y * 2.0); double z2 = z * 2.0;
  double wx = (double)w * x2, wy = (double)w * y2, wz = (double)w * z2, xx = (double)x * x2;
  float xy = (float)((double)x * y2), xz = (float)((double)x * z2), yy = (float)((double)y * y2), yz = (float)((double)y * z2), zz = (float)((double)z * z2), nx = (float)(1.0 - xx);
  o[0] = (float)((1.0 - yy - zz) * S[0]); o[1] = (float)((xy + wz) * S[0]); o[2] = (float)((xz - wy) * S[0]); o[3] = 0;
  o[4] = (float)((xy - wz) * S[1]); o[5] = (float)(((double)nx - zz) * S[1]); o[6] = (float)((yz + wx) * S[1]); o[7] = 0;
  o[8] = (float)((xz + wy) * S[2]); o[9] = (float)((yz - wx) * S[2]); o[10] = (float)(((double)nx - yy) * S[2]); o[11] = 0;
  memcpy(o + 12, T, 12); o[15] = 1; memcpy(g, o, 64); }
static int bn_run(u32 c) {   // the controller; 0 = done, else why not (nothing has been written then)
  if (!bn_cpu()) return BN_CPU; u32 nout = r32(c + 0x18), nt = r32(c + 0x4c), tr = 0, t; int live = 0;
  for (u32 i = 0; i < nt; i++) { t = r32(c + 0x54) + 0x58 * i; if (r32(t + 0x18) && r32(t + 4)) { live++; tr = t; } }
  if (live != 1) return BN_TRACKS; if (rf(tr + 4) != 1.0f) return BN_WEIGHT;
  u32 si = r32(tr + 0x20), set = r32(r32(c + 0x2c) + 4 * si), map = r32(r32(c + 0x30) + 4 * si);
  if (!set || !map || r32(set) != bn_vt) return BN_SET; if (r32(set + 0x28) == 2) return BN_PINGPONG;
  double pos = DB(P(tr + 0x28)) * DB(P(set + 0x18)); if (!isfinite(pos)) return BN_NUMBER;
  u32 na = r32(set + 0x38), an = r32(set + 0x3c), out = r32(c + 0x20);
  for (u32 i = 0; i < nout; i++) { u32 k = r32(map + 4 * i); if (k == 0xFFFFFFFFu) continue; if (k >= na) return BN_NOKEYS; u32 a = an + 0x44 * k; if (!r32(a + 4) || !r32(a + 8) || !r32(a + 12)) return BN_NOKEYS; }
  for (u32 i = 0; i < nout; i++) {
    u32 k = r32(map + 4 * i), o = out + 0x14 * i; if (k == 0xFFFFFFFFu) continue;   // no key for this bone in this action: left as it is
    u32 mat = r32(o + 4), ps = r32(o + 8), pr = r32(o + 12), pt = r32(o + 16); if (!mat && !ps && !pr && !pt) continue;
    u32 a = an + 0x44 * k; float S[3], R[4], T[3];
    bn_vec(P(r32(a + 0x10)), r32(a + 4), pos, P(a + 0x34), S); bn_rot(P(r32(a + 0x14)), r32(a + 8), pos, P(a + 0x38), R); bn_vec(P(r32(a + 0x18)), r32(a + 12), pos, P(a + 0x3c), T);
    for (int j = 0; j < 3; j++) { S[j] = 0.0f + S[j]; T[j] = 0.0f + T[j]; } for (int j = 0; j < 4; j++) R[j] = 0.0f + R[j];   // the DLL adds to 0 (a minus zero becomes a plain one)
    bn_norm(R); bn_bones++;
    if (ps) memcpy(P(ps), S, 12); if (pr) memcpy(P(pr), R, 16); if (pt) memcpy(P(pt), T, 12); if (mat) bn_matrix(P(mat), S, R, T); }
  return BN_OK; }
static void bn_mul(float *o, const float *a, const float *b) {   // D3DXMatrixMultiply, the DLL's SSE2 version: rows 1 and 4 add in pairs, 2 and 3 in a row
  float t[16]; for (int r = 0; r < 4; r++) for (int c = 0; c < 4; c++) { float p = a[4 * r] * b[c], q = a[4 * r + 1] * b[4 + c], u = a[4 * r + 2] * b[8 + c], v = a[4 * r + 3] * b[12 + c];
    t[4 * r + c] = r == 0 || r == 3 ? (p + q) + (u + v) : ((p + q) + u) + v; } memcpy(o, t, 64); }
static void bn_chain(u32 sk) { u32 n = r32(sk + 0x10), l = r32(sk + 0x14); if (!n) return; bn_chain_n++; bn_chain_bones += n;
  u32 b = r32(l); memcpy(P(b + 0x60), P(b + 4), 64); for (u32 i = 1; i < n; i++) { b = r32(l + 4 * i); bn_mul(P(b + 0x60), P(b + 4), P(r32(b + 0x50) + 0x60)); } }
static unsigned long bn_chain_left;
void bones_report(const char *when) { unsigned long a = 0; for (int i = 0; i < BN_WHY; i++) a += bn_n[i]; if (!a) return; char s[400]; int o = 0; for (int i = 0; i < BN_WHY; i++) if (bn_n[i]) o += snprintf(s + o, sizeof s - o, " %s %lu", bn_why[i], bn_n[i]);
  gw_log("fast bones %s: calls:%s; bones %lu; skeletons multiplied %lu (%lu bones), %lu by the original; different %lu", when, s, bn_bones, bn_chain_n, bn_chain_bones, bn_chain_left, bn_diff); }
static void bones_end(void) { bones_report("at the end"); }
static void bn_count(int w) { bn_n[w]++; static unsigned long all; if (++all == 1 || all == 1000 || all == 20000 || all % 200000 == 0) bones_report("so far"); }
static u32 g_ecx(void) { u32 v = 0; uc_reg_read(uc, UC_X86_REG_ECX, &v); return v; }
static int bn_off(void); static int bn_refuse(void) { static u32 n; return bn_off() || (bones_mode() == 3 && ++n % 3 == 0); }
static u32 BN_Run(void) { int w = bn_refuse() ? BN_TEST : bn_run(g_ecx()); bn_count(w); return w != BN_OK; }   // 0 = done; the stub goes on to the original otherwise
static u32 BN_Chain(void) { static u32 n; if (bn_off() || !bn_cpu() || (bones_mode() == 3 && ++n % 3 == 0)) { bn_chain_left++; return 1; } bn_chain(g_ecx()); return 0; }
// ---- check mode: ours, then the original from the same start; every byte either can write is compared
typedef struct { u32 a, n; const char *what; } BnReg;
static BnReg *bn_r; static int bn_nr, bn_cr; static u8 *bn_b[3]; static size_t bn_cb;
static void bn_reg(u32 a, u32 n, const char *w) { if (!a || !n) return; if (bn_nr == bn_cr) { bn_cr = bn_cr ? 2 * bn_cr : 256; bn_r = realloc(bn_r, bn_cr * sizeof *bn_r); } bn_r[bn_nr++] = (BnReg){a, n, w}; }
static size_t bn_save(int k) { size_t t = 0; for (int i = 0; i < bn_nr; i++) t += bn_r[i].n; if (t > bn_cb) { bn_cb = 2 * t; for (int i = 0; i < 3; i++) bn_b[i] = realloc(bn_b[i], bn_cb); } t = 0; for (int i = 0; i < bn_nr; i++) { memcpy(bn_b[k] + t, P(bn_r[i].a), bn_r[i].n); t += bn_r[i].n; } return t; }
static void bn_load(int k) { size_t t = 0; for (int i = 0; i < bn_nr; i++) { memcpy(P(bn_r[i].a), bn_b[k] + t, bn_r[i].n); t += bn_r[i].n; } }
static double bn_worst;
static int bn_cmp(const char *who, u32 obj) {   // 1 = ours, 2 = the original's
  size_t t = 0; int bad = 0; for (int i = 0; i < bn_nr; i++) { if (memcmp(bn_b[1] + t, bn_b[2] + t, bn_r[i].n)) { if (!bad++) { bn_diff++; u32 k = 0; while (bn_b[1][t + k] == bn_b[2][t + k]) k++; k &= ~3u;
        if (bn_diff <= 40) gw_log("fast bones DIFFERENT %s %08x: %s %08x+%u ours %08x %.9g original %08x %.9g", who, obj, bn_r[i].what, bn_r[i].a, k, *(u32 *)(bn_b[1] + t + k), FL(bn_b[1] + t + k), *(u32 *)(bn_b[2] + t + k), FL(bn_b[2] + t + k)); }
      for (u32 k = 0; k + 4 <= bn_r[i].n; k += 4) { double e = fabs((double)FL(bn_b[1] + t + k) - FL(bn_b[2] + t + k)); if (e > bn_worst || e != e) bn_worst = e; } } t += bn_r[i].n; } return bad; }
static u32 bn_orig, bn_corig;
static void bn_regs(u32 c) {
  bn_nr = 0; bn_reg(c, 0x60, "controller"); u32 nt = r32(c + 0x4c); bn_reg(r32(c + 0x54), 0x58 * nt, "track");
  for (u32 i = 0; i < nt; i++) { u32 t = r32(c + 0x54) + 0x58 * i; if (!r32(t + 0x18)) continue; u32 s = r32(r32(c + 0x2c) + 4 * r32(t + 0x20)); if (s && r32(s) == bn_vt) { bn_reg(s, 0x60, "set"); bn_reg(r32(s + 0x3c), 0x44 * r32(s + 0x38), "cursor"); } }
  for (u32 i = 0; i < r32(c + 0x18); i++) { u32 o = r32(c + 0x20) + 0x14 * i; bn_reg(r32(o + 4), 64, "matrix"); bn_reg(r32(o + 8), 12, "scale"); bn_reg(r32(o + 12), 16, "rotation"); bn_reg(r32(o + 16), 12, "place"); } }
static int bn_check(u32 c) {   // returns why (0 = ours ran and was compared; bn_diff counts)
  bn_regs(c); size_t z = bn_save(0); int w = bn_run(c); bn_save(1); if (w && memcmp(bn_b[0], bn_b[1], z)) gw_log("fast bones: refused but wrote");
  bn_load(0); u32 r = gcall(bn_orig, 1, c); bn_save(2); if (!w) { bn_cmp("animation", c); if (r) { bn_diff++; gw_log("fast bones: the original answers %08x", r); } } return w; }
static u32 BN_RunCheck(void) { bn_count(bn_check(g_ecx())); return 0; }
static u32 BN_ChainCheck(void) {
  u32 sk = g_ecx(), n = r32(sk + 0x10); bn_nr = 0; for (u32 i = 0; i < n; i++) bn_reg(r32(r32(sk + 0x14) + 4 * i) + 0x60, 64, "bone x parent");
  if (!bn_cpu()) { bn_chain_left++; gcall(bn_corig, 3, sk, 0, 0); return 0; } bn_save(0); bn_chain(sk); bn_save(1); bn_load(0); gcall(bn_corig, 3, sk, 0, 0); bn_save(2); bn_cmp("skeleton", sk); return 0; }
// ---- installing: the first bytes jump to a stub; the stub asks us and goes on to the original when we say so
static int bones_mode(void) { static int m = -1; if (m < 0) { const char *e = getenv("GW_FASTBONES"); m = e ? *e == '/' ? 1 : atoi(e) : 1; } return m; }
extern int g_present_frames;   // GW_FASTBONES=/file (a test aid): ours while the file is there, else the original, looked at once a frame
static int bn_off(void) { static const char *f; static int once, off, fr = -1; if (!once) { once = 1; f = getenv("GW_FASTBONES"); if (f && *f != '/') f = NULL; } if (f && fr != g_present_frames) { fr = g_present_frames; off = access(f, F_OK) != 0; } return off; }
void gw_flush_code(u32 a, u32 n);
static u32 bn_code; static void bn_b1(int v) { M[bn_code++] = v; } static void bn_rel(int op, u32 to) { bn_b1(op); w32(bn_code, to - (bn_code + 4)); bn_code += 4; }
static void bn_patch(u32 fn, const u8 *head, int nh, int nret, const char *nm, shim_fn fast, const char *cn, shim_fn chk, u32 *callable) {
  u32 stub = bn_code = heap_alloc(96, 1); int check = bones_mode() == 2; shim_register("BONES", check ? cn : nm, 0, check ? chk : fast); if (check) shim_mark_co("BONES", cn); u32 th = thunk_for("BONES", check ? cn : nm);
  bn_rel(0xE8, th); bn_b1(0x85); bn_b1(0xC0); bn_b1(0x75); bn_b1(nret ? 3 : 1); if (nret) { bn_b1(0xC2); bn_b1(nret); bn_b1(0); } else bn_b1(0xC3);   // call us; test eax, eax; jnz original; ret
  u32 tail = bn_code; memcpy(M + bn_code, head, nh); bn_code += nh; bn_rel(0xE9, fn + nh);                     // the original: its first bytes, then the rest
  *callable = bn_code; bn_b1(0x58); bn_b1(0x59); bn_b1(0x50); bn_rel(0xE9, tail);                                 // for gcall(this, ...): pop eax; pop ecx; push eax; jmp original
  bn_code = fn; bn_rel(0xE9, stub); for (int i = 5; i < nh; i++) bn_b1(0x90); gw_flush_code(stub, 96); gw_flush_code(fn, nh); }
static const struct { u32 a, n; } bn_parts[] = {{0x37dc9, 0x6e1}, {0x3ae58, 0x1f5}, {0x3b052, 0x1a9}, {0x3bbc8, 0xc3}, {0x217391, 0x90}, {0x219527, 0x136}};
void bones_apply(void) {   // called by run_guest, next to the other repairs in memory
#ifndef GW_AOT_HOST
  Module *m = g_d3dxmod; if (!m || !bones_mode() || g_mode == 1 || g_mode == 3 || (g_mode == 2 && !getenv("GW_FASTBONES"))) return;   // a trace run shows the original
  static const u8 h1[] = {0x8B, 0xFF, 0x53, 0x8B, 0xDC}, h2[] = {0x53, 0x8B, 0xDC, 0x83, 0xEC, 0x08}; u32 fn = m->base + BN_RVA; bn_base = m->base; bn_vt = m->base + BN_SET_VT;
  uint64_t h = 0xcbf29ce484222325ull; for (int i = 0; i < 6; i++) h = fnv(M + m->base + bn_parts[i].a, bn_parts[i].n, h);   // exactly the code this was ported from, at the same place
  if (h != BN_KNOWN || memcmp(M + fn, h1, 5) || r32(bn_vt + 0x24) != m->base + 0x3bbc8) { gw_log("fast bones: another d3dx9_31.dll (%016llx at %08x), left to the original", (unsigned long long)h, m->base); return; }
  bn_patch(fn, h1, 5, 0, "BN_Run", BN_Run, "BN_RunCheck", BN_RunCheck, &bn_orig);
  int ch = !memcmp(M + BN_CHAIN, h2, 6) && fnv(M + BN_CHAIN, 0xe6, 0xcbf29ce484222325ull) == 0xb60936ce34de6241ull && r16(0x7f3d04) == 0x25ff && (g_mode != 5 || r32(r32(0x7f3d06)) == guest_export(m, "D3DXMatrixMultiply"));   // the same function in every client so far, and its multiply is the DLL's
  if (ch) bn_patch(BN_CHAIN, h2, 6, 8, "BN_Chain", BN_Chain, "BN_ChainCheck", BN_ChainCheck, &bn_corig);
  gw_log("fast bones %s%s", bones_mode() == 2 ? "in check mode" : "on", ch && M[BN_CHAIN] == 0xE9 ? ", skeleton too" : ", but NOT for the skeleton (another exe)"); static int once; if (!once++) atexit(bones_end);
#endif
}
