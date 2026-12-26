// gwhost: our own host implementation of the d3dx9_31.dll functions GodsWar.exe imports (GW_HOSTD3DX=1).
// The guest d3dx9_31.dll image is still mapped at 0x05000000 (so AudioSys/KMMonitor keep their bases), but its
// DllMain never runs and every export the exe resolves points at a host shim here: Microsoft's code is not run.
//   GW_HOSTD3DX=1                 host implementation for every export
//   GW_HOSTD3DX_GUEST=A,B,...     (with =1) these exports still go to the guest DLL (A/B while porting; DllMain runs)
//   GW_HOSTD3DX=trace             guest d3dx runs as before; every export call and every method call on the COM
//                                 objects it hands out is logged with arguments and results (reference runs)
#include "gw.h"
#include <math.h>
#include <strings.h>
#include <errno.h>
#include <sys/stat.h>

static int fastx_wanted(void); static u32 FX_LoadMeshHierarchyFromXA(void);
static int g_mode = -1;   // 0 off, 1 host, 2 trace, 3 host with some guest exports, 4 compare maths host vs guest, 5 host only for the two image loaders (texture pack, hitex.c) and the reading of plain models (fastx)
static char g_guestlist[2048];
static int mode(void) {
  if (g_mode < 0) {
    const char *e = getenv("GW_HOSTD3DX"); g_mode = !e || !*e || !strcmp(e, "0") ? 0 : !strcmp(e, "trace") ? 2 : !strcmp(e, "cmp") ? 4 : 1;
    extern int hitex_wanted(void); if (!e && (hitex_wanted() || fastx_wanted())) g_mode = 5;
    const char *g = getenv("GW_HOSTD3DX_GUEST");
    if (g_mode == 1 && g && *g) { g_mode = 3; snprintf(g_guestlist, sizeof g_guestlist, ",%s,", g); }
  }
  return g_mode;
}
int d3dx_hosted(const char *dll) { return mode() && !strcasecmp(dll, "d3dx9_31.dll") ? g_mode : 0; }

extern void shim_mark_co(const char *dll, const char *name);
extern shim_fn thunk_host_fn(u32 a);

// ---------------- host -> host COM calls ----------------
// Calls method `slot` of a host COM object (d3d9.c vtables) directly: the arguments go on a scratch area of the
// guest stack below the current shim's frame and the shim function runs with g_esp pointing there.
static int hc_depth;
static u32 hcall(u32 obj, int slot, int n, ...) {
  u32 fnaddr = r32(r32(obj) + 4 * slot); shim_fn fn = thunk_host_fn(fnaddr);
  va_list ap; va_start(ap, n); u32 a[16]; a[0] = obj; for (int i = 1; i < n; i++) a[i] = va_arg(ap, u32); va_end(ap);
  if (!fn) { // a guest method: needs a coroutine shim
    switch (n) { case 1: return gcall(fnaddr, 1, a[0]); case 2: return gcall(fnaddr, 2, a[0], a[1]); case 3: return gcall(fnaddr, 3, a[0], a[1], a[2]);
      case 4: return gcall(fnaddr, 4, a[0], a[1], a[2], a[3]); case 5: return gcall(fnaddr, 5, a[0], a[1], a[2], a[3], a[4]);
      default: gw_fatal("d3dx hcall: guest method with %d args", n); } }
  u32 save = g_esp; u32 sp = (g_esp - 0x600 - 0x100 * hc_depth) & ~15u; hc_depth++;
  w32(sp, 0); for (int i = 0; i < n; i++) w32(sp + 4 + 4 * i, a[i]);
  g_esp = sp; u32 r = fn(); g_esp = save; hc_depth--; return r;
}
#define FN(...) __VA_ARGS__

// x87 return values (float/double results come back in ST0)
static void fpu_push(double v) {
  u16 sw, tag; uc_reg_read(uc, UC_X86_REG_FPSW, &sw); uc_reg_read(uc, UC_X86_REG_FPTAG, &tag);
  int top = ((sw >> 11) - 1) & 7; sw = (sw & ~0x3800) | (top << 11); uc_reg_write(uc, UC_X86_REG_FPSW, &sw);
  tag &= ~(3u << (2 * top)); uc_reg_write(uc, UC_X86_REG_FPTAG, &tag);
  long double ld = v; u8 b[16] = {0}; memcpy(b, &ld, sizeof ld < 10 ? sizeof ld : 10);
  // arm64 long double is binary128: build the 80-bit extended value by hand
  { uint64_t bits; memcpy(&bits, &v, 8); int s = bits >> 63; int e = (bits >> 52) & 0x7ff; uint64_t m = bits & 0xFFFFFFFFFFFFFull;
    uint64_t mant; int ex;
    if (e == 0 && m == 0) { mant = 0; ex = 0; }
    else if (e == 0x7ff) { mant = (1ull << 63) | (m << 11); ex = 0x7fff; }
    else if (e == 0) { int sh = __builtin_clzll(m) - 11; mant = (m << (11 + sh)); ex = 1 - 1023 + 16383 - sh; mant |= 0; }   // denormal
    else { mant = (1ull << 63) | (m << 11); ex = e - 1023 + 16383; }
    memcpy(b, &mant, 8); u16 se = (u16)(ex | (s << 15)); memcpy(b + 8, &se, 2); }
  uc_reg_write(uc, UC_X86_REG_ST0, b);
}
static double fpu_st0(void) {
  u8 b[16] = {0}; uc_reg_read(uc, UC_X86_REG_ST0, b); uint64_t mant; u16 se; memcpy(&mant, b, 8); memcpy(&se, b + 8, 2);
  int ex = se & 0x7fff; if (!mant && !ex) return (se & 0x8000) ? -0.0 : 0.0;
  double v = ldexp((double)mant, ex - 16383 - 63); return (se & 0x8000) ? -v : v;
}

// ---------------- interface tables ----------------
typedef struct { const char *name; int nargs; } Meth;   // nargs includes `this`; doubles count as 2
#define UNKM {"QueryInterface", 3}, {"AddRef", 1}, {"Release", 1}
static const Meth IF_SPRITE[] = {UNKM, {"GetDevice", 2}, {"GetTransform", 2}, {"SetTransform", 2}, {"SetWorldViewRH", 3}, {"SetWorldViewLH", 3},
  {"Begin", 2}, {"Draw", 6}, {"Flush", 1}, {"End", 1}, {"OnLostDevice", 1}, {"OnResetDevice", 1}, {NULL, 0}};
static const Meth IF_CTAB[] = {UNKM, {"GetBufferPointer", 1}, {"GetBufferSize", 1}, {"GetDesc", 2}, {"GetConstantDesc", 4}, {"GetSamplerIndex", 2},
  {"GetConstant", 3}, {"GetConstantByName", 3}, {"GetConstantElement", 3}, {"SetDefaults", 2}, {"SetValue", 5}, {"SetBool", 4}, {"SetBoolArray", 5},
  {"SetInt", 4}, {"SetIntArray", 5}, {"SetFloat", 4}, {"SetFloatArray", 5}, {"SetVector", 4}, {"SetVectorArray", 5}, {"SetMatrix", 4},
  {"SetMatrixArray", 5}, {"SetMatrixPointerArray", 5}, {"SetMatrixTranspose", 4}, {"SetMatrixTransposeArray", 5}, {"SetMatrixTransposePointerArray", 5}, {NULL, 0}};
static const Meth IF_MESH[] = {UNKM, {"DrawSubset", 2}, {"GetNumFaces", 1}, {"GetNumVertices", 1}, {"GetFVF", 1}, {"GetDeclaration", 2},
  {"GetNumBytesPerVertex", 1}, {"GetOptions", 1}, {"GetDevice", 2}, {"CloneMeshFVF", 5}, {"CloneMesh", 5}, {"GetVertexBuffer", 2}, {"GetIndexBuffer", 2},
  {"LockVertexBuffer", 3}, {"UnlockVertexBuffer", 1}, {"LockIndexBuffer", 3}, {"UnlockIndexBuffer", 1}, {"GetAttributeTable", 3},
  {"ConvertPointRepsToAdjacency", 3}, {"ConvertAdjacencyToPointReps", 3}, {"GenerateAdjacency", 3}, {"UpdateSemantics", 2},
  {"LockAttributeBuffer", 3}, {"UnlockAttributeBuffer", 1}, {"Optimize", 7}, {"OptimizeInplace", 6}, {"SetAttributeTable", 3}, {NULL, 0}};
static const Meth IF_ACTRL[] = {UNKM, {"GetMaxNumAnimationOutputs", 1}, {"GetMaxNumAnimationSets", 1}, {"GetMaxNumTracks", 1}, {"GetMaxNumEvents", 1},
  {"RegisterAnimationOutput", 6}, {"RegisterAnimationSet", 2}, {"UnregisterAnimationSet", 2}, {"GetNumAnimationSets", 1}, {"GetAnimationSet", 3},
  {"GetAnimationSetByName", 3}, {"AdvanceTime", 4}, {"ResetTime", 1}, {"GetTime", 1}, {"SetTrackAnimationSet", 3}, {"GetTrackAnimationSet", 3},
  {"SetTrackPriority", 3}, {"SetTrackSpeed", 3}, {"SetTrackWeight", 3}, {"SetTrackPosition", 4}, {"SetTrackEnable", 3}, {"SetTrackDesc", 3},
  {"GetTrackDesc", 3}, {"SetPriorityBlend", 2}, {"GetPriorityBlend", 1}, {"KeyTrackSpeed", 8}, {"KeyTrackWeight", 8}, {"KeyTrackPosition", 6},
  {"KeyTrackEnable", 5}, {"KeyPriorityBlend", 7}, {"UnkeyEvent", 2}, {"UnkeyAllTrackEvents", 2}, {"UnkeyAllPriorityBlends", 1},
  {"GetCurrentTrackEvent", 3}, {"GetCurrentPriorityBlend", 1}, {"GetUpcomingTrackEvent", 3}, {"GetUpcomingPriorityBlend", 2}, {"ValidateEvent", 2},
  {"GetEventDesc", 3}, {"CloneAnimationController", 6}, {NULL, 0}};
static const Meth IF_ASET[] = {UNKM, {"GetName", 1}, {"GetPeriod", 1}, {"GetPeriodicPosition", 3}, {"GetNumAnimations", 1}, {"GetAnimationNameByIndex", 3},
  {"GetAnimationIndexByName", 3}, {"GetSRT", 7}, {"GetCallback", 6}, {"GetPlaybackType", 1}, {"GetSourceTicksPerSecond", 1}, {"GetNumScaleKeys", 2},
  {"GetScaleKeys", 3}, {"GetScaleKey", 4}, {"SetScaleKey", 4}, {"GetNumRotationKeys", 2}, {"GetRotationKeys", 3}, {"GetRotationKey", 4},
  {"SetRotationKey", 4}, {"GetNumTranslationKeys", 2}, {"GetTranslationKeys", 3}, {"GetTranslationKey", 4}, {"SetTranslationKey", 4},
  {"GetNumCallbackKeys", 1}, {"GetCallbackKeys", 2}, {"GetCallbackKey", 3}, {"SetCallbackKey", 3}, {"UnregisterScaleKey", 3},
  {"UnregisterRotationKey", 3}, {"UnregisterTranslationKey", 3}, {"RegisterAnimationSRTKeys", 9}, {"UnregisterAnimation", 2}, {"Compress", 5}, {NULL, 0}};
static const Meth IF_SKIN[] = {UNKM, {"SetBoneInfluence", 5}, {"SetBoneVertexInfluence", 4}, {"GetNumBoneInfluences", 2}, {"GetBoneInfluence", 4},
  {"GetBoneVertexInfluence", 5}, {"GetMaxVertexInfluences", 2}, {"GetNumBones", 1}, {"FindBoneVertexInfluenceIndex", 4}, {"GetMaxFaceInfluences", 4},
  {"SetMinBoneInfluence", 2}, {"GetMinBoneInfluence", 1}, {"SetBoneName", 3}, {"GetBoneName", 2}, {"SetBoneOffsetMatrix", 3}, {"GetBoneOffsetMatrix", 2},
  {"Clone", 2}, {"Remap", 3}, {"SetFVF", 2}, {"SetDeclaration", 2}, {"GetFVF", 1}, {"GetDeclaration", 2}, {"UpdateSkinnedMesh", 5},
  {"ConvertToBlendedMesh", 11}, {"ConvertToIndexedBlendedMesh", 12}, {NULL, 0}};
static const Meth IF_ALLOC[] = {{"CreateFrame", 3}, {"CreateMeshContainer", 9}, {"DestroyFrame", 2}, {"DestroyMeshContainer", 2}, {NULL, 0}};
static const Meth IF_BUF[] = {UNKM, {"GetBufferPointer", 1}, {"GetBufferSize", 1}, {NULL, 0}};
static const Meth IF_FONT[] = {UNKM, {"GetDevice", 2}, {"GetDescA", 2}, {"GetDescW", 2}, {"GetTextMetricsA", 2}, {"GetTextMetricsW", 2}, {"GetDC", 1},
  {"GetGlyphData", 5}, {"PreloadCharacters", 3}, {"PreloadGlyphs", 3}, {"PreloadTextA", 3}, {"PreloadTextW", 3}, {"DrawTextA", 7}, {"DrawTextW", 7},
  {"OnLostDevice", 1}, {"OnResetDevice", 1}, {NULL, 0}};

// ---------------- trace mode ----------------
static u32 guest_export(Module *m, const char *name) {   // plain export-table lookup (pe_export is hooked for this module)
  u32 b = m->base, opt = b + r32(b + 0x3c) + 24, erva = r32(opt + 96); if (!erva) return 0;
  u32 e = b + erva, nf = r32(e + 20), nn = r32(e + 24), af = b + r32(e + 28), an = b + r32(e + 32), ao = b + r32(e + 36);
  for (u32 i = 0; i < nn; i++) if (!strcmp((char *)M + b + r32(an + 4 * i), name)) { u32 k = r16(ao + 2 * i); return k < nf ? b + r32(af + 4 * k) : 0; }
  return 0;
}
#define NAMES(X) X(D3DXCheckTextureRequirements, 7) X(D3DXComputeBoundingBox, 5) X(D3DXCreateFontIndirectA, 3) X(D3DXCreateSprite, 2) \
  X(D3DXCreateTexture, 8) X(D3DXCreateTextureFromFileExA, 14) X(D3DXCreateTextureFromFileInMemoryEx, 15) X(D3DXDeclaratorFromFVF, 2) \
  X(D3DXFrameFind, 2) X(D3DXGetDeclVertexSize, 2) X(D3DXGetFVFVertexSize, 1) X(D3DXGetShaderConstantTable, 2) \
  X(D3DXLoadMeshHierarchyFromXA, 7) X(D3DXLoadMeshHierarchyFromXInMemory, 8) X(D3DXMatrixDeterminant, 1) X(D3DXMatrixInverse, 3) \
  X(D3DXMatrixLookAtLH, 4) X(D3DXMatrixMultiply, 3) X(D3DXMatrixPerspectiveFovLH, 5) X(D3DXMatrixScaling, 4) X(D3DXMatrixTransformation, 7) \
  X(D3DXMatrixTransformation2D, 7) X(D3DXPlaneIntersectLine, 4) X(D3DXQuaternionRotationMatrix, 2) X(D3DXSaveTextureToFileA, 4) \
  X(D3DXVec3TransformCoord, 3) X(D3DXVec3TransformCoordArray, 6) X(D3DXVec3TransformNormal, 3)
enum {
#define X(n, a) T_##n,
  NAMES(X)
#undef X
  T_N };
static const char *tnames[] = {
#define X(n, a) #n,
  NAMES(X)
#undef X
};
static const int tnargs[] = {
#define X(n, a) a,
  NAMES(X)
#undef X
};
static u32 taddr[T_N]; static unsigned long tcount[T_N];
static int tr_on(const char *what, unsigned long n) {   // log volume control for the hot calls
  if (n <= 300) return 1;
  if (!strcmp(what, "D3DXMatrixTransformation2D") || !strcmp(what, "D3DXMatrixMultiply") || !strcmp(what, "D3DXVec3TransformCoord") ||
      !strcmp(what, "ID3DXSprite::Draw") || !strcmp(what, "ID3DXSprite::SetTransform")) return n <= 3000;
  return 1;
}
static u32 gcall_n(u32 fn, int n, const u32 *a) {
  switch (n) {
    case 0: return gcall(fn, 0); case 1: return gcall(fn, 1, a[0]); case 2: return gcall(fn, 2, a[0], a[1]); case 3: return gcall(fn, 3, a[0], a[1], a[2]);
    case 4: return gcall(fn, 4, a[0], a[1], a[2], a[3]); case 5: return gcall(fn, 5, a[0], a[1], a[2], a[3], a[4]);
    case 6: return gcall(fn, 6, a[0], a[1], a[2], a[3], a[4], a[5]); case 7: return gcall(fn, 7, a[0], a[1], a[2], a[3], a[4], a[5], a[6]);
    case 8: return gcall(fn, 8, a[0], a[1], a[2], a[3], a[4], a[5], a[6], a[7]); case 9: return gcall(fn, 9, a[0], a[1], a[2], a[3], a[4], a[5], a[6], a[7], a[8]);
    case 11: return gcall(fn, 11, a[0], a[1], a[2], a[3], a[4], a[5], a[6], a[7], a[8], a[9], a[10]);
    case 12: return gcall(fn, 12, a[0], a[1], a[2], a[3], a[4], a[5], a[6], a[7], a[8], a[9], a[10], a[11]);
    case 14: return gcall(fn, 14, a[0], a[1], a[2], a[3], a[4], a[5], a[6], a[7], a[8], a[9], a[10], a[11], a[12], a[13]);
    case 15: return gcall(fn, 15, a[0], a[1], a[2], a[3], a[4], a[5], a[6], a[7], a[8], a[9], a[10], a[11], a[12], a[13], a[14]);
  }
  gw_fatal("gcall_n %d", n); return 0;
}
static uint64_t fnv(const u8 *p, size_t n, uint64_t h) { for (size_t i = 0; i < n; i++) { h ^= p[i]; h *= 0x100000001b3ull; } return h; }
static void tr_wrap(u32 obj, const char *iface, const Meth *mt);
static void tr_texinfo(u32 tex);
static void dump_frames(u32 f, int depth);
typedef struct { u32 ctrl, mat; char name[48]; } TrOut;
static TrOut *trouts; static int ntrouts;
static void dump_outputs(u32 ctrl, double t) {   // the animation outputs of a controller after AdvanceTime
  uint64_t h = 0xcbf29ce484222325ull; int n = 0; char first[400] = "";
  for (int i = 0; i < ntrouts; i++) if (trouts[i].ctrl == ctrl) { h = fnv(P(trouts[i].mat), 64, h);
    if (n < 2) { int o = strlen(first); o += snprintf(first + o, sizeof first - o, " %s=[", trouts[i].name); for (int k = 0; k < 16; k++) o += snprintf(first + o, sizeof first - o, "%s%.5g", k ? " " : "", rf(trouts[i].mat + 4 * k)); snprintf(first + o, sizeof first - o, "]"); }
    n++; }
  gw_log("  outputs ctrl=%08x t=%.6g n=%d hash=%016llx%s", ctrl, t, n, (unsigned long long)h, first);
}
static void hexf(char *b, int *o, int cap, const char *tag, u32 p, int n) {   // n floats at p
  *o += snprintf(b + *o, cap - *o, " %s=[", tag);
  for (int i = 0; i < n && *o < cap - 20; i++) *o += snprintf(b + *o, cap - *o, "%s%.6g", i ? " " : "", rf(p + 4 * i));
  *o += snprintf(b + *o, cap - *o, "]");
}
static void xcheck_run(u32 dev);   // d3dx_check.h, test only
static u32 trace_call(int k) {
  u32 n = tnargs[k]; u32 a[16]; for (u32 i = 0; i < n; i++) a[i] = ARG(i);
  if (k == T_D3DXLoadMeshHierarchyFromXA) xcheck_run(a[2]);
  unsigned long cnt = ++tcount[k]; int on = tr_on(tnames[k], cnt);
  char b[1500]; int o = snprintf(b, sizeof b, "d3dx[%lu] %s(", cnt, tnames[k]);
  for (u32 i = 0; i < n && o < 500; i++) o += snprintf(b + o, sizeof b - o, "%s%08x", i ? "," : "", a[i]);
  o += snprintf(b + o, sizeof b - o, ") from %s", addr_sym(r32(g_esp)));
  if (k == T_D3DXCreateTextureFromFileExA || k == T_D3DXLoadMeshHierarchyFromXA) o += snprintf(b + o, sizeof b - o, " file=%s", (char *)P(a[k == T_D3DXCreateTextureFromFileExA ? 1 : 0]));
  if (k == T_D3DXCreateTextureFromFileInMemoryEx) { u8 *d = P(a[1]); o += snprintf(b + o, sizeof b - o, " magic=%02x%02x%02x%02x", d[0], d[1], d[2], d[3]); }
  if (k == T_D3DXLoadMeshHierarchyFromXA) tr_wrap(a[3], "AllocHier", IF_ALLOC);
  if (k == T_D3DXLoadMeshHierarchyFromXInMemory) tr_wrap(a[4], "AllocHier", IF_ALLOC);
  // inputs worth seeing
  if (k == T_D3DXMatrixTransformation2D) { if (a[1]) hexf(b, &o, sizeof b, "sc", a[1], 2); o += snprintf(b + o, sizeof b - o, " srot=%g", rf(g_esp + 12)); if (a[3]) hexf(b, &o, sizeof b, "s", a[3], 2);
    if (a[4]) hexf(b, &o, sizeof b, "rc", a[4], 2); o += snprintf(b + o, sizeof b - o, " rot=%g", rf(g_esp + 24)); if (a[6]) hexf(b, &o, sizeof b, "t", a[6], 2); }
  if (k == T_D3DXMatrixPerspectiveFovLH) o += snprintf(b + o, sizeof b - o, " fov=%g asp=%g zn=%g zf=%g", rf(g_esp + 8), rf(g_esp + 12), rf(g_esp + 16), rf(g_esp + 20));
  if (k == T_D3DXMatrixLookAtLH) { hexf(b, &o, sizeof b, "eye", a[1], 3); hexf(b, &o, sizeof b, "at", a[2], 3); hexf(b, &o, sizeof b, "up", a[3], 3); }
  u32 r = gcall_n(taddr[k], n, a);
  o += snprintf(b + o, sizeof b - o, " -> %08x", r);
  switch (k) {
    case T_D3DXCreateSprite: if (!r) tr_wrap(r32(a[1]), "ID3DXSprite", IF_SPRITE); break;
    case T_D3DXGetShaderConstantTable: if (!r) tr_wrap(r32(a[1]), "ID3DXConstantTable", IF_CTAB); break;
    case T_D3DXCreateFontIndirectA: if (!r) tr_wrap(r32(a[2]), "ID3DXFont", IF_FONT); break;
    case T_D3DXLoadMeshHierarchyFromXA: case T_D3DXLoadMeshHierarchyFromXInMemory: {
      u32 pf = k == T_D3DXLoadMeshHierarchyFromXA ? a[5] : a[6], pc = k == T_D3DXLoadMeshHierarchyFromXA ? a[6] : a[7];
      o += snprintf(b + o, sizeof b - o, " frame=%08x ctrl=%08x", pf ? r32(pf) : 0, pc ? r32(pc) : 0);
      if (pc && r32(pc)) tr_wrap(r32(pc), "ID3DXAnimationController", IF_ACTRL);
      if (on) { gw_log("%s", b); on = 0; } if (!r && pf) dump_frames(r32(pf), 1); break; }
    case T_D3DXCreateTexture: case T_D3DXCreateTextureFromFileExA: case T_D3DXCreateTextureFromFileInMemoryEx: break;
    case T_D3DXCheckTextureRequirements: o += snprintf(b + o, sizeof b - o, " w=%u h=%u mips=%u fmt=%u", a[1] ? r32(a[1]) : 0, a[2] ? r32(a[2]) : 0, a[3] ? r32(a[3]) : 0, a[5] ? r32(a[5]) : 0); break;
    case T_D3DXComputeBoundingBox: hexf(b, &o, sizeof b, "min", a[3], 3); hexf(b, &o, sizeof b, "max", a[4], 3); break;
    case T_D3DXGetFVFVertexSize: case T_D3DXGetDeclVertexSize: break;
    case T_D3DXMatrixDeterminant: o += snprintf(b + o, sizeof b - o, " st0=%g", fpu_st0()); break;
    case T_D3DXMatrixInverse: case T_D3DXMatrixLookAtLH: case T_D3DXMatrixMultiply: case T_D3DXMatrixPerspectiveFovLH: case T_D3DXMatrixScaling:
    case T_D3DXMatrixTransformation: case T_D3DXMatrixTransformation2D: hexf(b, &o, sizeof b, "out", a[0], 16); break;
    case T_D3DXVec3TransformCoord: case T_D3DXVec3TransformNormal: hexf(b, &o, sizeof b, "out", a[0], 3); break;
    case T_D3DXQuaternionRotationMatrix: hexf(b, &o, sizeof b, "out", a[0], 4); break;
    case T_D3DXPlaneIntersectLine: if (r) hexf(b, &o, sizeof b, "out", a[0], 3); break;
  }
  if (on) gw_log("%s", b);
  if (k == T_D3DXCreateTexture || k == T_D3DXCreateTextureFromFileExA || k == T_D3DXCreateTextureFromFileInMemoryEx) {
    u32 pp = a[n - 1]; if (!r && pp) tr_texinfo(r32(pp));
    u32 info = k == T_D3DXCreateTextureFromFileExA ? a[11] : k == T_D3DXCreateTextureFromFileInMemoryEx ? a[12] : 0;
    if (info) gw_log("  info w=%u h=%u d=%u mips=%u fmt=%u rtype=%u ftype=%u", r32(info), r32(info + 4), r32(info + 8), r32(info + 12), r32(info + 16), r32(info + 20), r32(info + 24));
  }
  return r;
}
#define X(n, a) static u32 tr_##n(void) { return trace_call(T_##n); }
NAMES(X)
#undef X
static const shim_fn tfns[] = {
#define X(n, a) tr_##n,
  NAMES(X)
#undef X
};
static void tr_texinfo(u32 tex) {   // levels, sizes, format and a content hash of each level (host d3d9 texture)
  u32 nl = hcall(tex, 13, 1); char b[1200]; int o = snprintf(b, sizeof b, "  tex %08x levels=%u", tex, nl);
  for (u32 l = 0; l < nl && o < 1100; l++) {
    u32 desc = heap_alloc(64, 1), lr = heap_alloc(16, 1);
    hcall(tex, 17, 3, l, desc); u32 w = r32(desc + 24), h = r32(desc + 28), fmt = r32(desc);
    uint64_t hs = 0xcbf29ce484222325ull;
    if (!hcall(tex, 19, 5, l, lr, 0, 0x10)) { u32 pitch = r32(lr), bits = r32(lr + 4);
      int dxt = fmt > 0xffff; int rows = dxt ? (h + 3) / 4 : h; int rb = dxt ? ((w + 3) / 4) * (fmt == 0x31545844 ? 8 : 16) : pitch;
      for (int y = 0; y < rows; y++) hs = fnv(P(bits + y * pitch), rb, hs); hcall(tex, 20, 2, l); }
    o += snprintf(b + o, sizeof b - o, " [%u: %ux%u fmt %08x %016llx]", l, w, h, fmt, (unsigned long long)hs);
    heap_free(desc); heap_free(lr);
  }
  gw_log("%s", b);
}

// vtable wrapping: each slot of a COM vtable is replaced by a logging thunk that gcalls the original
typedef struct { u32 thunk, orig, vt; int slot; const char *iface; const Meth *m; unsigned long n; } Wrap;
static Wrap *wraps; static int nwraps, capwraps;
static u32 *wrapped_vt; static int nwvt;
// call a COM method without tracing it: the original guest function in trace mode, the host function otherwise
static u32 vcall(u32 obj, int slot, int n, ...) {
  va_list ap; va_start(ap, n); u32 a[16]; a[0] = obj; for (int i = 1; i < n; i++) a[i] = va_arg(ap, u32); va_end(ap);
  u32 vt = r32(obj), f = r32(vt + 4 * slot);
  for (int i = 0; i < nwraps; i++) if (wraps[i].vt == vt && wraps[i].slot == slot) { f = wraps[i].orig; break; }
  if (thunk_host_fn(f)) switch (n) { case 1: return hcall(obj, slot, 1); case 2: return hcall(obj, slot, 2, a[1]); case 3: return hcall(obj, slot, 3, a[1], a[2]);
    case 4: return hcall(obj, slot, 4, a[1], a[2], a[3]); case 5: return hcall(obj, slot, 5, a[1], a[2], a[3], a[4]); }
  return gcall_n(f, n, a);
}
// structure dumps (trace and host runs print the same lines, so the two logs can be diffed)
static void log_keys_g(const char *name, u32 ns, u32 nr, u32 nt, u32 ps, u32 pr, u32 pt) {   // decomposed animation keys (trace and host print the same line)
  uint64_t b0 = 0xcbf29ce484222325ull; uint64_t hs = ps ? fnv(P(ps), 16 * ns, b0) : 0, hr = pr ? fnv(P(pr), 20 * nr, b0) : 0, ht = pt ? fnv(P(pt), 16 * nt, b0) : 0;
  char b[600]; int o = snprintf(b, sizeof b, "  keys '%s' %u/%u/%u S=%016llx R=%016llx T=%016llx", name, ns, nr, nt, (unsigned long long)hs, (unsigned long long)hr, (unsigned long long)ht);
  if (ns) o += snprintf(b + o, sizeof b - o, " s0=%08x,%08x,%08x", r32(ps + 4), r32(ps + 8), r32(ps + 12));
  if (nr) o += snprintf(b + o, sizeof b - o, " r0=%08x,%08x,%08x,%08x", r32(pr + 4), r32(pr + 8), r32(pr + 12), r32(pr + 16));
  if (nt) o += snprintf(b + o, sizeof b - o, " t0=%08x,%08x,%08x", r32(pt + 4), r32(pt + 8), r32(pt + 12));
  gw_log("%s", b);
  const char *kd = getenv("GW_HOSTD3DX_KEYDUMP");
  if (kd && !strcmp(kd, name)) for (u32 i = 0; i < ns && i < nr; i++) gw_log("   key %u t=%g s=%08x,%08x,%08x r=%08x,%08x,%08x,%08x", i, rf(ps + 16 * i), r32(ps + 16 * i + 4), r32(ps + 16 * i + 8), r32(ps + 16 * i + 12),
      r32(pr + 20 * i + 4), r32(pr + 20 * i + 8), r32(pr + 20 * i + 12), r32(pr + 20 * i + 16));
}
static void log_adj(u32 adj, u32 nf) {
  char b[2000]; int o = snprintf(b, sizeof b, "   adj hash=%016llx", adj ? (unsigned long long)fnv(P(adj), nf * 12, 0xcbf29ce484222325ull) : 0ull);
  for (u32 i = 0; adj && i < 3 * nf && i < 90; i++) o += snprintf(b + o, sizeof b - o, "%s%d", i ? "," : " [", (int)r32(adj + 4 * i)); if (adj) snprintf(b + o, sizeof b - o, "]");
  gw_log("%s", b);
}
static void dump_mesh(const char *ind, u32 mesh) {
  u32 nv = vcall(mesh, 5, 1), nf = vcall(mesh, 4, 1), fvf = vcall(mesh, 6, 1), bpv = vcall(mesh, 8, 1), opt = vcall(mesh, 9, 1);
  u32 pp = heap_alloc(16, 1); uint64_t hv = 0, hi = 0, ha = 0; char vs[400] = ""; int o = 0;
  if (!vcall(mesh, 15, 3, 0x10, pp)) { u32 vb = r32(pp); hv = fnv(P(vb), nv * bpv, 0xcbf29ce484222325ull);
    for (u32 i = 0; i < 2 && i < nv; i++) { o += snprintf(vs + o, sizeof vs - o, " v%u(", i); for (u32 k = 0; k < bpv / 4 && k < 9; k++) o += snprintf(vs + o, sizeof vs - o, "%s%.5g", k ? " " : "", rf(vb + bpv * i + 4 * k)); o += snprintf(vs + o, sizeof vs - o, ")"); }
    vcall(mesh, 16, 1); }
  if (!vcall(mesh, 17, 3, 0x10, pp)) { hi = fnv(P(r32(pp)), nf * 3 * ((opt & 1) ? 4 : 2), 0xcbf29ce484222325ull); vcall(mesh, 18, 1); }
  if (!vcall(mesh, 24, 3, 0x10, pp)) { ha = fnv(P(r32(pp)), nf * 4, 0xcbf29ce484222325ull); vcall(mesh, 25, 1); }
  u32 na = 0; vcall(mesh, 19, 3, 0, pp); na = r32(pp);
  gw_log("%s mesh nv=%u nf=%u fvf=%x bpv=%u opt=%x attrs=%u vb=%016llx ib=%016llx ab=%016llx%s", ind, nv, nf, fvf, bpv, opt, na, (unsigned long long)hv, (unsigned long long)hi, (unsigned long long)ha, vs);
  heap_free(pp);
}
static void dump_frames(u32 f, int depth) {
  for (; f; f = r32(f + 72)) {
    char ind[64]; int d = depth < 30 ? depth : 30; memset(ind, ' ', 2 * d); ind[2 * d] = 0;
    char m[300]; int o = 0; for (int i = 0; i < 16; i++) o += snprintf(m + o, sizeof m - o, "%s%.5g", i ? " " : "", rf(f + 4 + 4 * i));
    gw_log("%sframe '%s' m=[%s]", ind, r32(f) ? (char *)P(r32(f)) : "(null)", m);
    for (u32 mc = r32(f + 68); mc; mc = r32(mc + 32)) {
      gw_log("%s mc '%s' type=%u nmat=%u eff=%s adj=%u,%u,%u,%u,%u,%u skin=%08x", ind, r32(mc) ? (char *)P(r32(mc)) : "(null)", r32(mc + 4), r32(mc + 20), r32(mc + 16) ? "y" : "n",
             r32(mc + 24) ? r32(r32(mc + 24)) : 0, r32(mc + 24) ? r32(r32(mc + 24) + 4) : 0, r32(mc + 24) ? r32(r32(mc + 24) + 8) : 0, r32(mc + 24) ? r32(r32(mc + 24) + 12) : 0,
             r32(mc + 24) ? r32(r32(mc + 24) + 16) : 0, r32(mc + 24) ? r32(r32(mc + 24) + 20) : 0, r32(mc + 28));
      if (r32(mc + 8) && r32(mc + 4) == 1) dump_mesh(ind, r32(mc + 8));
    }
    dump_frames(r32(f + 76), depth + 1);
  }
}
static int fvf_size(u32 fvf);
// Skinned-mesh reference dumps (GW_HOSTD3DX_SKINDUMP=<file>): trace and host runs write the same records, read
// back through the COM methods (vcall), so tools/skindump_diff.py can compare Microsoft's d3dx with ours field by field.
static FILE *skd; static int skd_on = -1; static u32 skd_nv_skin[64], skd_nv[64]; static int skd_n;
static int skd_open(void) { if (skd_on < 0) { const char *f = getenv("GW_HOSTD3DX_SKINDUMP"); skd_on = f && *f; if (skd_on) skd = fopen(f, "wb"); } return skd_on; }
static int xc_take(const char *tag, const void *p, u32 n);
static void skd_rec(const char *tag, const void *p, u32 n) { if (xc_take(tag, p, n)) return; char t[32] = {0}; snprintf(t, sizeof t, "%s", tag); fwrite(t, 1, 32, skd); fwrite(&n, 4, 1, skd); if (n) fwrite(p, 1, n, skd); fflush(skd); }
static void skd_u32(const char *tag, u32 v) { skd_rec(tag, &v, 4); }
static void skd_guest(const char *tag, u32 p, u32 n) { skd_rec(tag, p ? P(p) : NULL, p ? n : 0); }
static void skd_mesh(const char *tag, u32 mesh) {
  char t[32]; u32 nv = vcall(mesh, 5, 1), nf = vcall(mesh, 4, 1), fvf = vcall(mesh, 6, 1), bpv = vcall(mesh, 8, 1), opt = vcall(mesh, 9, 1);
  u32 hdr[5] = {nv, nf, fvf, bpv, opt}; snprintf(t, sizeof t, "%s.hdr", tag); skd_rec(t, hdr, 20);
  u32 pp = heap_alloc(8 * 65 + 16, 1);
  vcall(mesh, 7, 2, pp); u32 nd = 0; while (nd < 65 && r16(pp + 8 * nd) != 0xFF) nd++; snprintf(t, sizeof t, "%s.decl", tag); skd_guest(t, pp, 8 * nd + 8);
  if (!vcall(mesh, 15, 3, 0x10, pp)) { snprintf(t, sizeof t, "%s.vb", tag); skd_guest(t, r32(pp), nv * bpv); vcall(mesh, 16, 1); }
  if (!vcall(mesh, 17, 3, 0x10, pp)) { snprintf(t, sizeof t, "%s.ib", tag); skd_guest(t, r32(pp), nf * 3 * ((opt & 1) ? 4 : 2)); vcall(mesh, 18, 1); }
  if (!vcall(mesh, 24, 3, 0x10, pp)) { snprintf(t, sizeof t, "%s.ab", tag); skd_guest(t, r32(pp), nf * 4); vcall(mesh, 25, 1); }
  vcall(mesh, 19, 3, 0, pp); u32 na = r32(pp); u32 at = heap_alloc(20 * (na ? na : 1), 1); vcall(mesh, 19, 3, at, pp); snprintf(t, sizeof t, "%s.at", tag); skd_guest(t, at, 20 * na); heap_free(at);
  heap_free(pp);
}
static void skd_skin(u32 skin) {
  u32 nb = vcall(skin, 9, 1), pp = heap_alloc(16, 1); skd_u32("skin.nbones", nb); skd_u32("skin.fvf", vcall(skin, 22, 1));
  w32(pp, 0); vcall(skin, 8, 2, pp); skd_u32("skin.maxvinfl", r32(pp));
  for (u32 b = 0; b < nb; b++) { u32 nm = vcall(skin, 15, 2, b); skd_guest("bone.name", nm, nm ? strlen((char *)P(nm)) : 0); skd_guest("bone.offset", vcall(skin, 17, 2, b), 64);
    u32 n = vcall(skin, 5, 2, b); u32 v = heap_alloc(4 * n + 4, 1), w = heap_alloc(4 * n + 4, 1); vcall(skin, 6, 4, b, v, w); skd_guest("bone.verts", v, 4 * n); skd_guest("bone.weights", w, 4 * n); heap_free(v); heap_free(w); }
  heap_free(pp);
}
// GW_D3DX_SKINPROBE=<file> (trace mode): black-box experiments on Microsoft's ConvertToIndexedBlendedMesh, run once at the
// first real call, on the game's own input mesh. Each line is a list of vertex overrides "v=<in vertex> bone:weight ...;"
// (other vertices keep the real influences; overridden vertices are appended to their bones' lists, or put first with
// "front" in the line). The log gets, for every overridden vertex, the blend indices and weights of its output vertex.
static Module *g_d3dxmod;
static void skin_probe(u32 realskin, u32 mesh, const u32 *a) {
  const char *pf = getenv("GW_D3DX_SKINPROBE"); static int done; if (!pf || done++) return;
  FILE *f = fopen(pf, "r"); if (!f) return;
  u32 create = guest_export(g_d3dxmod, "D3DXCreateSkinInfoFVF");
  u32 nv = vcall(mesh, 5, 1), nf = vcall(mesh, 4, 1), nb = vcall(realskin, 9, 1), fvf = vcall(realskin, 22, 1);
  typedef struct { int n; u32 b[32]; float w[32]; } VI; VI *real = calloc(nv, sizeof(VI));
  u32 **bv = calloc(nb, sizeof(u32 *)); float **bw = calloc(nb, sizeof(float *)); u32 *bn = calloc(nb, 4);
  for (u32 b = 0; b < nb; b++) { u32 n = vcall(realskin, 5, 2, b); u32 v = heap_alloc(4 * n + 4, 1), w = heap_alloc(4 * n + 4, 1); vcall(realskin, 6, 4, b, v, w);
    bn[b] = n; bv[b] = malloc(4 * n + 4); bw[b] = malloc(4 * n + 4); memcpy(bv[b], P(v), 4 * n); memcpy(bw[b], P(w), 4 * n); heap_free(v); heap_free(w); }
  // output index of each input vertex: faces reversed, vertices numbered by first use (as observed)
  u32 pp = heap_alloc(64, 1); vcall(mesh, 17, 3, 0x10, pp); u32 ib = r32(pp); u32 opt = vcall(mesh, 9, 1);
  u32 *outix = malloc(4 * nv); for (u32 i = 0; i < nv; i++) outix[i] = 0xFFFFFFFFu; u32 nxt = 0;
  for (u32 ff = 0; ff < nf; ff++) { u32 fc = nf - 1 - ff; for (int k = 0; k < 3; k++) { u32 x = (opt & 1) ? r32(ib + 4 * (3 * fc + k)) : r16(ib + 2 * (3 * fc + k)); if (outix[x] == 0xFFFFFFFFu) outix[x] = nxt++; } }
  vcall(mesh, 18, 1);
  char line[4000];
  while (fgets(line, sizeof line, f)) {
    if (line[0] == '#' || line[0] == '\n') continue; line[strcspn(line, "\n")] = 0;
    int front = strstr(line, "front") != NULL;
    u32 ov[64]; int nov = 0; VI ovi[64]; char *save = NULL;
    char *cp = strdup(line);
    for (char *part = strtok_r(cp, ";", &save); part; part = strtok_r(NULL, ";", &save)) {
      char *q = strstr(part, "v="); if (!q || nov >= 64) continue; ov[nov] = strtoul(q + 2, &q, 10); VI *vi = &ovi[nov]; vi->n = 0;
      for (;;) { while (*q == ' ') q++; if (!isdigit((u8)*q)) break; u32 b = strtoul(q, &q, 10); if (*q != ':') break; float w = strtof(q + 1, &q); if (vi->n < 32) { vi->b[vi->n] = b; vi->w[vi->n++] = w; } }
      nov++; }
    free(cp);
    w32(pp, 0); u32 ca[4] = {nv, fvf, nb, pp}; gcall_n(create, 4, ca); u32 skin = r32(pp);
    for (u32 b = 0; b < nb; b++) {
      u32 cap = bn[b] + nov + 1, n = 0; u32 v = heap_alloc(4 * cap, 1), w = heap_alloc(4 * cap, 1);
      if (front) for (int i = 0; i < nov; i++) for (int k = 0; k < ovi[i].n; k++) if (ovi[i].b[k] == b) { w32(v + 4 * n, ov[i]); wf(w + 4 * n, ovi[i].w[k]); n++; }
      for (u32 j = 0; j < bn[b]; j++) { int skip = 0; for (int i = 0; i < nov; i++) if (ov[i] == bv[b][j]) skip = 1; if (skip) continue; w32(v + 4 * n, bv[b][j]); wf(w + 4 * n, bw[b][j]); n++; }
      if (!front) for (int i = 0; i < nov; i++) for (int k = 0; k < ovi[i].n; k++) if (ovi[i].b[k] == b) { w32(v + 4 * n, ov[i]); wf(w + 4 * n, ovi[i].w[k]); n++; }
      vcall(skin, 3, 5, b, n, v, w); heap_free(v); heap_free(w); }
    u32 out = heap_alloc(32, 1); memset(P(out), 0, 32);
    u32 r = vcall(skin, 26, 12, mesh, a[2], a[3], a[4], 0, 0, 0, out, out + 4, out + 8, out + 12);
    char res[3000]; int o = snprintf(res, sizeof res, "skinprobe [%s] -> %08x maxinfl=%u ncombo=%u", line, r, r32(out), r32(out + 4));
    if (!r && r32(out + 12)) { u32 om = r32(out + 12), obpv = vcall(om, 8, 1); vcall(om, 15, 3, 0x10, pp); u32 vb = r32(pp);
      for (int i = 0; i < nov; i++) { u32 x = outix[ov[i]], e = vb + obpv * x + 12;
        o += snprintf(res + o, sizeof res - o, " | v%u->%u idx %u,%u,%u,%u w %.9g,%.9g,%.9g", ov[i], x, ((u8 *)P(e + 12))[0], ((u8 *)P(e + 12))[1], ((u8 *)P(e + 12))[2], ((u8 *)P(e + 12))[3], rf(e), rf(e + 4), rf(e + 8)); }
      vcall(om, 16, 1); vcall(om, 2, 1); }
    if (!r && r32(out + 8)) vcall(r32(out + 8), 2, 1);
    vcall(skin, 2, 1); heap_free(out);
    gw_log("%s", res);
  }
  fclose(f); heap_free(pp); free(outix); for (u32 b = 0; b < nb; b++) { free(bv[b]); free(bw[b]); } free(bv); free(bw); free(bn); free(real);
}
// a[] = the method's arguments, a[0] = this; post = 0 before the call, 1 after it
static void skd_convert(const u32 *a, int post) {
  if (!post && g_mode == 2) skin_probe(a[0], a[1], a);
  if (!skd_open()) return;
  if (!post) { skd_rec("== ConvertToIndexedBlendedMesh", NULL, 0); skd_u32("opts", a[2]); skd_u32("palette", a[3]); skd_skin(a[0]); skd_mesh("in", a[1]);
    u32 nf = vcall(a[1], 4, 1); skd_guest("adjin", a[4], 12 * nf); if (skd_n < 64) { skd_nv_skin[skd_n] = a[0]; skd_nv[skd_n++] = vcall(a[1], 5, 1); } return; }
  skd_rec("-- result", NULL, 0);
  if (a[8]) skd_u32("maxvinfl.out", r32(a[8]));
  u32 nc = a[9] ? r32(a[9]) : 0; skd_u32("ncombos", nc);
  if (a[10] && r32(a[10])) { u32 buf = r32(a[10]), p = vcall(buf, 3, 1); for (u32 i = 0; i < nc; i++) { skd_guest("combo", p + 24 * i, 20); skd_guest("combo.bones", r32(p + 24 * i + 20), 4 * a[3]); } }
  if (a[11] && r32(a[11])) skd_mesh("out", r32(a[11]));
  if (a[5]) skd_guest("adjout", a[5], 12 * vcall(a[1], 4, 1));
  if (a[6]) skd_guest("faceremap", a[6], 4 * vcall(a[1], 4, 1));
  if (a[7] && r32(a[7])) { u32 b = r32(a[7]); skd_guest("vremap", vcall(b, 3, 1), vcall(b, 4, 1)); }
}
static void skd_update(const u32 *a, int post) {
  if (!skd_open()) return;
  u32 nv = 0; for (int i = 0; i < skd_n; i++) if (skd_nv_skin[i] == a[0]) nv = skd_nv[i];
  u32 nb = vcall(a[0], 9, 1), bpv = fvf_size(vcall(a[0], 22, 1));
  if (!post) { skd_rec("== UpdateSkinnedMesh", NULL, 0); skd_u32("nv", nv); skd_u32("bpv", bpv); skd_guest("bones", a[1], 64 * nb); skd_guest("bonesIT", a[2], 64 * nb); skd_guest("src", a[3], nv * bpv); skd_guest("dst.before", a[4], nv * bpv); return; }
  skd_guest("dst", a[4], nv * bpv);
}
static u32 tr_method(void) {
  u32 eip; uc_reg_read(uc, UC_X86_REG_EIP, &eip); eip -= 2;
  Wrap *w = NULL; for (int i = 0; i < nwraps; i++) if (wraps[i].thunk == eip) { w = &wraps[i]; break; }
  if (!w) gw_fatal("d3dx trace: unknown method thunk %08x", eip);
  int n = w->m->nargs; u32 a[16]; for (int i = 0; i < n; i++) a[i] = ARG(i);
  char full[96]; snprintf(full, sizeof full, "%s::%s", w->iface, w->m->name);
  unsigned long cnt = ++w->n; int on = tr_on(full, cnt);
  char b[1500]; int o = snprintf(b, sizeof b, "%s[%lu](", full, cnt);
  for (int i = 0; i < n && o < 500; i++) o += snprintf(b + o, sizeof b - o, "%s%08x", i ? "," : "", a[i]);
  const char *nm = w->m->name;
  // inputs
  if (!strcmp(full, "ID3DXSprite::Draw")) { if (a[2]) o += snprintf(b + o, sizeof b - o, " src=%d,%d,%d,%d", r32(a[2]), r32(a[2] + 4), r32(a[2] + 8), r32(a[2] + 12));
    if (a[3]) hexf(b, &o, sizeof b, "c", a[3], 3); if (a[4]) hexf(b, &o, sizeof b, "p", a[4], 3); }
  if (!strcmp(full, "ID3DXSprite::SetTransform")) hexf(b, &o, sizeof b, "m", a[1], 16);
  if (!strcmp(full, "ID3DXAnimationSet::RegisterAnimationSRTKeys")) log_keys_g((char *)P(a[1]), a[2], a[3], a[4], a[5], a[6], a[7]);
  if (!strcmp(full, "AllocHier::CreateFrame")) o += snprintf(b + o, sizeof b - o, " name=%s", a[1] ? (char *)P(a[1]) : "(null)");
  if (!strcmp(full, "AllocHier::CreateMeshContainer")) {
    o += snprintf(b + o, sizeof b - o, " name=%s type=%u mesh=%08x nmat=%u skin=%08x", a[1] ? (char *)P(a[1]) : "(null)", r32(a[2]), r32(a[2] + 4), a[5], a[7]);
    for (u32 i = 0; i < a[5] && i < 4; i++) { u32 mm = a[3] + 72 * i; o += snprintf(b + o, sizeof b - o, " mat%u{d=%g,%g,%g,%g tex=%s}", i, rf(mm), rf(mm + 4), rf(mm + 8), rf(mm + 12), r32(mm + 68) ? (char *)P(r32(mm + 68)) : "-"); }
    if (r32(a[2] + 4)) tr_wrap(r32(a[2] + 4), "ID3DXMesh", IF_MESH);
    if (a[7]) tr_wrap(a[7], "ID3DXSkinInfo", IF_SKIN);
    if (on && r32(a[2] + 4)) { u32 adj = a[6], nf = vcall(r32(a[2] + 4), 4, 1); dump_mesh("  in", r32(a[2] + 4));
      log_adj(adj, nf); }
  }
  if (!strcmp(full, "ID3DXAnimationController::AdvanceTime") || !strcmp(full, "ID3DXAnimationController::SetTrackPosition")) { double d; memcpy(&d, P(g_esp + (nm[0] == 'A' ? 8 : 12)), 8); o += snprintf(b + o, sizeof b - o, " t=%.9g", d); }
  if (!strcmp(full, "ID3DXAnimationController::SetTrackSpeed") || !strcmp(full, "ID3DXAnimationController::SetTrackWeight")) o += snprintf(b + o, sizeof b - o, " f=%g", rf(g_esp + 12));
  if (!strcmp(full, "ID3DXAnimationController::SetTrackDesc")) { u32 d = a[2]; o += snprintf(b + o, sizeof b - o, " desc{prio=%u w=%g sp=%g pos=%.6g en=%u}", r32(d), rf(d + 4), rf(d + 8), *(double *)P(d + 16), r32(d + 24)); }
  if (!strcmp(full, "ID3DXAnimationController::RegisterAnimationOutput")) { o += snprintf(b + o, sizeof b - o, " name=%s", (char *)P(a[1]));
    if (a[2]) { trouts = realloc(trouts, sizeof(TrOut) * (ntrouts + 1)); trouts[ntrouts].ctrl = a[0]; trouts[ntrouts].mat = a[2]; snprintf(trouts[ntrouts].name, 48, "%s", (char *)P(a[1])); ntrouts++; } }
  if (!strcmp(nm, "GetAnimationSetByName") || !strcmp(nm, "GetAnimationIndexByName")) o += snprintf(b + o, sizeof b - o, " name=%s", (char *)P(a[1]));
  if (!strcmp(full, "ID3DXAnimationSet::GetSRT")) { double d; memcpy(&d, P(g_esp + 8), 8); o += snprintf(b + o, sizeof b - o, " t=%.9g", d); }
  if (!strcmp(full, "ID3DXConstantTable::GetConstantByName")) o += snprintf(b + o, sizeof b - o, " name=%s", (char *)P(a[2]));
  if (!strncmp(full, "ID3DXConstantTable::SetMatrix", 29) && a[3] && strstr(nm, "Pointer") == NULL) hexf(b, &o, sizeof b, "m", a[3], 16);
  if (!strcmp(full, "ID3DXConstantTable::SetVector") || !strcmp(full, "ID3DXConstantTable::SetFloatArray") || !strcmp(full, "ID3DXConstantTable::SetVectorArray")) hexf(b, &o, sizeof b, "v", a[3], 4);
  if (!strcmp(full, "ID3DXConstantTable::SetFloat")) o += snprintf(b + o, sizeof b - o, " f=%g", rf(g_esp + 16));
  if (!strcmp(full, "ID3DXAnimationController::RegisterAnimationSet") && a[1]) { u32 nmp = vcall(a[1], 3, 1); o += snprintf(b + o, sizeof b - o, " set='%s'", nmp ? (char *)P(nmp) : ""); }
  if (!strcmp(full, "ID3DXSkinInfo::ConvertToIndexedBlendedMesh")) skd_convert(a, 0);
  if (!strcmp(full, "ID3DXSkinInfo::UpdateSkinnedMesh")) skd_update(a, 0);
  u32 r = gcall_n(w->orig, n, a);
  if (!strcmp(full, "ID3DXSkinInfo::ConvertToIndexedBlendedMesh")) skd_convert(a, 1);
  if (!strcmp(full, "ID3DXSkinInfo::UpdateSkinnedMesh")) skd_update(a, 1);
  o += snprintf(b + o, sizeof b - o, " -> %08x", r);
  // outputs
  if (!strcmp(nm, "GetPeriod") || !strcmp(nm, "GetTime") || !strcmp(nm, "GetPeriodicPosition") || !strcmp(nm, "GetSourceTicksPerSecond") || !strcmp(nm, "GetPriorityBlend")) o += snprintf(b + o, sizeof b - o, " st0=%.9g", fpu_st0());
  if (!strcmp(nm, "GetName") || !strcmp(nm, "GetBoneName")) o += snprintf(b + o, sizeof b - o, " '%s'", r ? (char *)P(r) : "");
  if (!strcmp(full, "AllocHier::CreateFrame") && !r) o += snprintf(b + o, sizeof b - o, " frame=%08x", r32(a[2]));
  if (!strcmp(full, "AllocHier::CreateMeshContainer") && !r) o += snprintf(b + o, sizeof b - o, " mc=%08x", r32(a[8]));
  if (!r && (!strcmp(nm, "GetAnimationSet") || !strcmp(nm, "GetAnimationSetByName") || !strcmp(nm, "GetTrackAnimationSet"))) { u32 s = r32(a[2]); o += snprintf(b + o, sizeof b - o, " set=%08x", s); if (s) { tr_wrap(s, "ID3DXAnimationSet", IF_ASET); u32 nmp = vcall(s, 3, 1); o += snprintf(b + o, sizeof b - o, " '%s'", nmp ? (char *)P(nmp) : ""); } }
  if (!r && !strcmp(full, "ID3DXAnimationController::CloneAnimationController")) { u32 c = r32(a[5]); o += snprintf(b + o, sizeof b - o, " clone=%08x", c); if (c) tr_wrap(c, "ID3DXAnimationController", IF_ACTRL); }
  if (!r && (!strcmp(full, "ID3DXMesh::CloneMeshFVF") || !strcmp(full, "ID3DXMesh::CloneMesh"))) { u32 c = r32(a[4]); o += snprintf(b + o, sizeof b - o, " clone=%08x", c); if (c) tr_wrap(c, "ID3DXMesh", IF_MESH); }
  if (!r && !strcmp(full, "ID3DXMesh::Optimize")) { u32 c = r32(a[6]); if (c) tr_wrap(c, "ID3DXMesh", IF_MESH); if (c && on) { gw_log("%s", b); on = 0; dump_mesh("  opt", c); } }
  if (!r && !strcmp(full, "ID3DXSkinInfo::ConvertToIndexedBlendedMesh")) { u32 c = r32(a[11]); if (c) tr_wrap(c, "ID3DXMesh", IF_MESH); if (r32(a[10])) tr_wrap(r32(a[10]), "ID3DXBuffer", IF_BUF); }
  if (!r && !strcmp(full, "ID3DXSkinInfo::ConvertToBlendedMesh")) { u32 c = r32(a[10]); if (c) tr_wrap(c, "ID3DXMesh", IF_MESH); }
  if (!r && !strcmp(full, "ID3DXMesh::GetAttributeTable") && a[1]) { u32 nn = r32(a[2]); o += snprintf(b + o, sizeof b - o, " n=%u", nn);
    for (u32 i = 0; i < nn && i < 6; i++) { u32 e = a[1] + 20 * i; o += snprintf(b + o, sizeof b - o, " {%u %u+%u v%u+%u}", r32(e), r32(e + 4), r32(e + 8), r32(e + 12), r32(e + 16)); } }
  if (!strcmp(full, "ID3DXAnimationSet::GetSRT")) { hexf(b, &o, sizeof b, "S", a[4], 3); hexf(b, &o, sizeof b, "R", a[5], 4); hexf(b, &o, sizeof b, "T", a[6], 3); }
  if (!strcmp(full, "ID3DXAnimationController::GetTrackDesc") && !r) { u32 d = a[2]; o += snprintf(b + o, sizeof b - o, " desc{prio=%u w=%g sp=%g pos=%.9g en=%u}", r32(d), rf(d + 4), rf(d + 8), *(double *)P(d + 16), r32(d + 24)); }
  if (!strcmp(full, "ID3DXConstantTable::GetDesc") && !r) o += snprintf(b + o, sizeof b - o, " creator=%s ver=%08x n=%u", r32(a[1]) ? (char *)P(r32(a[1])) : "", r32(a[1] + 4), r32(a[1] + 8));
  if (on) gw_log("%s", b);
  if (!strcmp(full, "ID3DXAnimationController::AdvanceTime") && cnt <= 400) { double d; memcpy(&d, P(g_esp + 8), 8); dump_outputs(a[0], d); }
  return r;
}
static void tr_wrap(u32 obj, const char *iface, const Meth *mt) {
  if (!obj) return; u32 vt = r32(obj);
  for (int i = 0; i < nwvt; i++) if (wrapped_vt[i] == vt) return;
  wrapped_vt = realloc(wrapped_vt, sizeof(u32) * (nwvt + 1)); wrapped_vt[nwvt++] = vt;
  gw_log("d3dx trace: wrapping %s vtable %08x (object %08x)", iface, vt, obj);
  for (int i = 0; mt[i].name; i++) {
    char nm[100]; snprintf(nm, sizeof nm, "W_%s::%s", iface, mt[i].name);
    u32 t = thunk_for("D3DX9W", nm);
    if (!t) { shim_register("D3DX9W", nm, mt[i].nargs, tr_method); shim_mark_co("D3DX9W", nm); t = thunk_for("D3DX9W", nm); }
    if (nwraps == capwraps) { capwraps = capwraps ? capwraps * 2 : 256; wraps = realloc(wraps, capwraps * sizeof(Wrap)); }
    wraps[nwraps++] = (Wrap){t, r32(vt + 4 * i), vt, i, iface, &mt[i], 0};
    w32(vt + 4 * i, t);
  }
}

// =====================================================================================================
// HOST IMPLEMENTATION
// =====================================================================================================
#pragma STDC FP_CONTRACT OFF   // no fused multiply-add: match the x86 rounding of the original
#define D3D_OK 0
#define E_FAIL 0x80004005u
#define E_NOTIMPL 0x80004001u
#define E_OUTOFMEMORY 0x8007000Eu
#define D3DERR_INVALIDCALL 0x8876086Cu
#define D3DERR_NOTAVAILABLE 0x8876086Au
#define D3DXERR_INVALIDDATA 0x88760B59u
#define D3DX_DEFAULT 0xFFFFFFFFu
#define D3DX_DEFAULT_NONPOW2 0xFFFFFFFEu
#define D3DX_FROM_FILE 0xFFFFFFFDu
#define D3DFMT_FROM_FILE 0xFFFFFFFDu
enum { F_UNKNOWN = 0, F_R8G8B8 = 20, F_A8R8G8B8 = 21, F_X8R8G8B8 = 22, F_R5G6B5 = 23, F_X1R5G5B5 = 24, F_A1R5G5B5 = 25, F_A4R4G4B4 = 26,
       F_A8 = 28, F_X4R4G4B4 = 30, F_A8B8G8R8 = 32, F_X8B8G8R8 = 33, F_L8 = 50, F_A8L8 = 51, F_INDEX16 = 101, F_INDEX32 = 102 };
#define FCC(a, b, c, d) ((u32)(a) | ((u32)(b) << 8) | ((u32)(c) << 16) | ((u32)(d) << 24))
#define F_DXT1 FCC('D', 'X', 'T', '1')
#define F_DXT2 FCC('D', 'X', 'T', '2')
#define F_DXT3 FCC('D', 'X', 'T', '3')
#define F_DXT4 FCC('D', 'X', 'T', '4')
#define F_DXT5 FCC('D', 'X', 'T', '5')
// IDirect3DDevice9 / resource vtable slots used here
enum { DV_AddRef = 1, DV_Release = 2, DV_GetDirect3D = 6, DV_GetDeviceCaps = 7, DV_CreateTexture = 23, DV_CreateVertexBuffer = 26, DV_CreateIndexBuffer = 27,
       DV_SetTransform = 44, DV_GetViewport = 48, DV_SetRenderState = 57, DV_BeginStateBlock = 60, DV_EndStateBlock = 61, DV_SetTexture = 65,
       DV_SetTextureStageState = 67, DV_SetSamplerState = 69, DV_SetNPatchMode = 79, DV_DrawIndexedPrimitive = 82, DV_CreateVertexDeclaration = 86,
       DV_SetVertexDeclaration = 87, DV_SetVertexShader = 92, DV_SetVertexShaderConstantF = 94, DV_SetVertexShaderConstantI = 96, DV_SetVertexShaderConstantB = 98,
       DV_SetStreamSource = 100, DV_SetIndices = 104, DV_SetPixelShader = 107, DV_SetPixelShaderConstantF = 109, DV_SetPixelShaderConstantI = 111,
       DV_SetPixelShaderConstantB = 113 };
enum { RS_AddRef = 1, RS_Release = 2, TX_GetLevelCount = 13, TX_GetLevelDesc = 17, TX_GetSurfaceLevel = 18, TX_LockRect = 19, TX_UnlockRect = 20,
       BUF_Lock = 11, BUF_Unlock = 12, SB_Capture = 4, SB_Apply = 5, D3D_CheckDeviceFormat = 10 };

static int g_dbg = -1;   // GW_HOSTD3DX_LOG=1: log each host call (for diffs against a trace run)
static int dbg(void) { if (g_dbg < 0) g_dbg = getenv("GW_HOSTD3DX_LOG") ? atoi(getenv("GW_HOSTD3DX_LOG")) : 0; return g_dbg; }

// ---------------- host COM objects ----------------
enum { XK_SPRITE = 1, XK_CTAB, XK_MESH, XK_ACTRL, XK_ASET, XK_SKIN, XK_BUF, XK_FONT };
typedef struct XO { int kind; u32 g; int ref; } XO;
static XO **xobjs; static int nxobjs, capxobjs;
#define XMAGIC 0x58443358u
static void *xo_new(int kind, u32 vt, size_t size) {
  XO *o = calloc(1, size); o->kind = kind; o->ref = 1;
  if (nxobjs == capxobjs) { capxobjs = capxobjs ? capxobjs * 2 : 256; xobjs = realloc(xobjs, capxobjs * sizeof(XO *)); }
  o->g = heap_alloc(16, 1); w32(o->g, vt); w32(o->g + 4, nxobjs); w32(o->g + 8, XMAGIC); w32(o->g + 12, kind); xobjs[nxobjs++] = o;
  return o;
}
static void *XG(u32 g, int kind) {
  if (!g || r32(g + 8) != XMAGIC || r32(g + 4) >= (u32)nxobjs) gw_fatal("d3dx: bad host object %08x", g);
  XO *o = xobjs[r32(g + 4)]; if (kind && o->kind != kind) gw_fatal("d3dx: object %08x is kind %d, not %d", g, o->kind, kind); return o;
}
static void xo_free(XO *o) { xobjs[r32(o->g + 4)] = NULL; w32(o->g + 8, 0); heap_free(o->g); free(o); }
// vtables: one thunk per method; methods without a host function trap with their name
typedef struct { const char *name; int nargs; shim_fn fn; } VF;
static char **unimpl_names; static u32 *unimpl_thunks; static int nunimpl;
static u32 x_unimpl(void) {
  u32 eip; uc_reg_read(uc, UC_X86_REG_EIP, &eip); eip &= ~7u;
  for (int i = 0; i < nunimpl; i++) if (unimpl_thunks[i] == eip) gw_fatal("d3dx unimplemented %s (called from %s)", unimpl_names[i], addr_sym(r32(g_esp)));
  gw_fatal("d3dx unimplemented method at %08x (called from %s)", eip, addr_sym(r32(g_esp))); return 0;
}
static u32 x_make_vt(const char *iface, const Meth *m, const VF *impl) {
  int n = 0; while (m[n].name) n++;
  u32 vt = heap_alloc(4 * n, 1);
  for (int i = 0; i < n; i++) {
    shim_fn fn = NULL; for (int k = 0; impl[k].name; k++) if (!strcmp(impl[k].name, m[i].name)) { fn = impl[k].fn; break; }
    char nm[100]; snprintf(nm, sizeof nm, "%s::%s", iface, m[i].name);
    u32 t = thunk_alloc_named("D3DX9_31", nm, m[i].nargs, fn ? fn : x_unimpl);
    if (!fn) { unimpl_names = realloc(unimpl_names, sizeof(char *) * (nunimpl + 1)); unimpl_thunks = realloc(unimpl_thunks, 4 * (nunimpl + 1));
      unimpl_names[nunimpl] = strdup(nm); unimpl_thunks[nunimpl++] = t & ~7u; }
    w32(vt + 4 * i, t);
  }
  return vt;
}
#define IID_EQ(p, a) (r32(p) == (a))
static u32 x_QI(void) { XO *o = XG(ARG(0), 0); o->ref++; w32(ARG(2), ARG(0)); return 0; }
static u32 x_AddRef(void) { XO *o = XG(ARG(0), 0); return ++o->ref; }

// ---------------- maths ----------------
typedef struct { float m[4][4]; } MX;
static void mx_rd(MX *o, u32 a) { memcpy(o, P(a), 64); }
static void mx_wr(u32 a, const MX *o) { memcpy(P(a), o, 64); }
static void mx_ident(MX *o) { memset(o, 0, 64); o->m[0][0] = o->m[1][1] = o->m[2][2] = o->m[3][3] = 1; }
static void mx_mul(MX *o, const MX *a, const MX *b) {
  MX r;   // pairwise sums, float rounding at each step: bit-identical to the original under the emulator
  for (int i = 0; i < 4; i++) for (int j = 0; j < 4; j++) { float p0 = a->m[i][0] * b->m[0][j], p1 = a->m[i][1] * b->m[1][j], p2 = a->m[i][2] * b->m[2][j], p3 = a->m[i][3] * b->m[3][j];
    float s01 = p0 + p1, s23 = p2 + p3; r.m[i][j] = s01 + s23; }
  *o = r;
}
static float mx_det(const MX *m) {
  const float (*a)[4] = m->m;
  float s0 = a[0][0] * a[1][1] - a[1][0] * a[0][1], s1 = a[0][0] * a[1][2] - a[1][0] * a[0][2], s2 = a[0][0] * a[1][3] - a[1][0] * a[0][3];
  float s3 = a[0][1] * a[1][2] - a[1][1] * a[0][2], s4 = a[0][1] * a[1][3] - a[1][1] * a[0][3], s5 = a[0][2] * a[1][3] - a[1][2] * a[0][3];
  float c5 = a[2][2] * a[3][3] - a[3][2] * a[2][3], c4 = a[2][1] * a[3][3] - a[3][1] * a[2][3], c3 = a[2][1] * a[3][2] - a[3][1] * a[2][2];
  float c2 = a[2][0] * a[3][3] - a[3][0] * a[2][3], c1 = a[2][0] * a[3][2] - a[3][0] * a[2][2], c0 = a[2][0] * a[3][1] - a[3][0] * a[2][1];
  return s0 * c5 - s1 * c4 + s2 * c3 + s3 * c2 - s4 * c1 + s5 * c0;
}
static int mx_inv(MX *o, float *pdet, const MX *m) {
  const float (*a)[4] = m->m;
  float s0 = a[0][0] * a[1][1] - a[1][0] * a[0][1], s1 = a[0][0] * a[1][2] - a[1][0] * a[0][2], s2 = a[0][0] * a[1][3] - a[1][0] * a[0][3];
  float s3 = a[0][1] * a[1][2] - a[1][1] * a[0][2], s4 = a[0][1] * a[1][3] - a[1][1] * a[0][3], s5 = a[0][2] * a[1][3] - a[1][2] * a[0][3];
  float c5 = a[2][2] * a[3][3] - a[3][2] * a[2][3], c4 = a[2][1] * a[3][3] - a[3][1] * a[2][3], c3 = a[2][1] * a[3][2] - a[3][1] * a[2][2];
  float c2 = a[2][0] * a[3][3] - a[3][0] * a[2][3], c1 = a[2][0] * a[3][2] - a[3][0] * a[2][2], c0 = a[2][0] * a[3][1] - a[3][0] * a[2][1];
  float det = s0 * c5 - s1 * c4 + s2 * c3 + s3 * c2 - s4 * c1 + s5 * c0;
  if (pdet) *pdet = det;
  if (det == 0.0f) return 0;
  float id = 1.0f / det; MX r;
  r.m[0][0] = (a[1][1] * c5 - a[1][2] * c4 + a[1][3] * c3) * id;
  r.m[0][1] = (-a[0][1] * c5 + a[0][2] * c4 - a[0][3] * c3) * id;
  r.m[0][2] = (a[3][1] * s5 - a[3][2] * s4 + a[3][3] * s3) * id;
  r.m[0][3] = (-a[2][1] * s5 + a[2][2] * s4 - a[2][3] * s3) * id;
  r.m[1][0] = (-a[1][0] * c5 + a[1][2] * c2 - a[1][3] * c1) * id;
  r.m[1][1] = (a[0][0] * c5 - a[0][2] * c2 + a[0][3] * c1) * id;
  r.m[1][2] = (-a[3][0] * s5 + a[3][2] * s2 - a[3][3] * s1) * id;
  r.m[1][3] = (a[2][0] * s5 - a[2][2] * s2 + a[2][3] * s1) * id;
  r.m[2][0] = (a[1][0] * c4 - a[1][1] * c2 + a[1][3] * c0) * id;
  r.m[2][1] = (-a[0][0] * c4 + a[0][1] * c2 - a[0][3] * c0) * id;
  r.m[2][2] = (a[3][0] * s4 - a[3][1] * s2 + a[3][3] * s0) * id;
  r.m[2][3] = (-a[2][0] * s4 + a[2][1] * s2 - a[2][3] * s0) * id;
  r.m[3][0] = (-a[1][0] * c3 + a[1][1] * c1 - a[1][2] * c0) * id;
  r.m[3][1] = (a[0][0] * c3 - a[0][1] * c1 + a[0][2] * c0) * id;
  r.m[3][2] = (-a[3][0] * s3 + a[3][1] * s1 - a[3][2] * s0) * id;
  r.m[3][3] = (a[2][0] * s3 - a[2][1] * s1 + a[2][2] * s0) * id;
  *o = r; return 1;
}
typedef struct { float x, y, z, w; } QT;
static void mx_from_quat(MX *o, QT q) {   // D3DXMatrixRotationQuaternion
  mx_ident(o);
  o->m[0][0] = 1.0f - 2.0f * (q.y * q.y + q.z * q.z); o->m[0][1] = 2.0f * (q.x * q.y + q.z * q.w); o->m[0][2] = 2.0f * (q.x * q.z - q.y * q.w);
  o->m[1][0] = 2.0f * (q.x * q.y - q.z * q.w); o->m[1][1] = 1.0f - 2.0f * (q.x * q.x + q.z * q.z); o->m[1][2] = 2.0f * (q.y * q.z + q.x * q.w);
  o->m[2][0] = 2.0f * (q.x * q.z + q.y * q.w); o->m[2][1] = 2.0f * (q.y * q.z - q.x * q.w); o->m[2][2] = 1.0f - 2.0f * (q.x * q.x + q.y * q.y);
}
static QT quat_from_mx(const MX *m) {   // D3DXQuaternionRotationMatrix
  QT q; float tr = m->m[0][0] + m->m[1][1] + m->m[2][2] + 1.0f;
  if (tr > 1.0f) { float s = sqrtf(tr) * 2.0f; q.x = (m->m[1][2] - m->m[2][1]) / s; q.y = (m->m[2][0] - m->m[0][2]) / s; q.z = (m->m[0][1] - m->m[1][0]) / s; q.w = 0.25f * s; }
  else { int i = 0; if (m->m[1][1] > m->m[0][0]) i = 1; if (m->m[2][2] > m->m[i][i]) i = 2;
    if (i == 0) { float s = 2.0f * sqrtf(1.0f + m->m[0][0] - m->m[1][1] - m->m[2][2]); q.x = 0.25f * s; q.y = (m->m[0][1] + m->m[1][0]) / s; q.z = (m->m[0][2] + m->m[2][0]) / s; q.w = (m->m[1][2] - m->m[2][1]) / s; }
    else if (i == 1) { float s = 2.0f * sqrtf(1.0f + m->m[1][1] - m->m[0][0] - m->m[2][2]); q.x = (m->m[0][1] + m->m[1][0]) / s; q.y = 0.25f * s; q.z = (m->m[1][2] + m->m[2][1]) / s; q.w = (m->m[2][0] - m->m[0][2]) / s; }
    else { float s = 2.0f * sqrtf(1.0f + m->m[2][2] - m->m[0][0] - m->m[1][1]); q.x = (m->m[0][2] + m->m[2][0]) / s; q.y = (m->m[1][2] + m->m[2][1]) / s; q.z = 0.25f * s; q.w = (m->m[0][1] - m->m[1][0]) / s; } }
  return q;
}
static QT qt_rd(u32 a) { QT q; memcpy(&q, P(a), 16); return q; }
static void mx_scaling(MX *o, float x, float y, float z) { mx_ident(o); o->m[0][0] = x; o->m[1][1] = y; o->m[2][2] = z; }
static void mx_translation(MX *o, float x, float y, float z) { mx_ident(o); o->m[3][0] = x; o->m[3][1] = y; o->m[3][2] = z; }
// D3DXMatrixTransformation: Msc^-1 * Msr^-1 * Ms * Msr * Msc * Mrc^-1 * Mr * Mrc * Mt (NULL arguments are identity)
static void mx_transformation(MX *out, const float *sc, const QT *sr, const float *s, const float *rc, const QT *r, const float *t) {
  MX m, tmp; mx_ident(&m);
  if (s) {
    MX msr, msri, ms;
    if (sc) { mx_translation(&tmp, -sc[0], -sc[1], -sc[2]); mx_mul(&m, &m, &tmp); }
    if (sr) { mx_from_quat(&msr, *sr); msri = msr; for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) msri.m[i][j] = msr.m[j][i]; mx_mul(&m, &m, &msri); }
    mx_scaling(&ms, s[0], s[1], s[2]); mx_mul(&m, &m, &ms);
    if (sr) mx_mul(&m, &m, &msr);
    if (sc) { mx_translation(&tmp, sc[0], sc[1], sc[2]); mx_mul(&m, &m, &tmp); }
  }
  if (r) {
    if (rc) { mx_translation(&tmp, -rc[0], -rc[1], -rc[2]); mx_mul(&m, &m, &tmp); }
    mx_from_quat(&tmp, *r); mx_mul(&m, &m, &tmp);
    if (rc) { mx_translation(&tmp, rc[0], rc[1], rc[2]); mx_mul(&m, &m, &tmp); }
  }
  if (t) { mx_translation(&tmp, t[0], t[1], t[2]); mx_mul(&m, &m, &tmp); }
  *out = m;
}
// matrix built directly from scale / rotation / translation (the animation-output fast path): S * R * T
static void mx_srt(MX *o, const float *s, QT q, const float *t) {
  MX r; mx_from_quat(&r, q);
  for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) o->m[i][j] = s[i] * r.m[i][j];
  o->m[0][3] = o->m[1][3] = o->m[2][3] = 0; o->m[3][0] = t[0]; o->m[3][1] = t[1]; o->m[3][2] = t[2]; o->m[3][3] = 1;
}

SHIM(D3DX9_31, D3DXMatrixMultiply, 3) { MX a, b, o; mx_rd(&a, ARG(1)); mx_rd(&b, ARG(2)); mx_mul(&o, &a, &b); mx_wr(ARG(0), &o); return ARG(0); }
SHIM(D3DX9_31, D3DXMatrixInverse, 3) {
  MX m, o; float det; mx_rd(&m, ARG(2)); int ok = mx_inv(&o, &det, &m);
  if (ARG(1)) wf(ARG(1), det); if (!ok) return 0; mx_wr(ARG(0), &o); return ARG(0);
}
SHIM(D3DX9_31, D3DXMatrixDeterminant, 1) { MX m; mx_rd(&m, ARG(0)); fpu_push(mx_det(&m)); return 0; }
static float v3dot(const float *a, const float *b) { return a[0] * b[0] + a[1] * b[1] + a[2] * b[2]; }
static void v3cross(float *o, const float *a, const float *b) { float r[3] = {a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]}; memcpy(o, r, 12); }
static void v3norm(float *o, const float *a) { float l = sqrtf(v3dot(a, a)); if (l == 0) { o[0] = o[1] = o[2] = 0; return; } float r[3] = {a[0] / l, a[1] / l, a[2] / l}; memcpy(o, r, 12); }
static void v3nrm_nr(float *o, const float *a) {   // rsqrt refined by one Newton step, as the original does
  float p0 = a[0] * a[0], p1 = a[1] * a[1], p2 = a[2] * a[2], s = p0 + p1; float L = s + p2;
  if (L == 0.0f) { o[0] = o[1] = o[2] = 0; return; }
  float y0 = 1.0f / sqrtf(L), h = 0.5f * L; h = h * y0; h = h * y0; float y = y0 * (1.5f - h);
  float r[3] = {a[0] * y, a[1] * y, a[2] * y}; memcpy(o, r, 12);
}
static void v3cross_d(float *o, const float *a, const float *b) {   // double intermediates (x87)
  float r[3] = {(float)((double)a[1] * b[2] - (double)a[2] * b[1]), (float)((double)a[2] * b[0] - (double)a[0] * b[2]), (float)((double)a[0] * b[1] - (double)a[1] * b[0])}; memcpy(o, r, 12);
}
static float v3dot_d(const float *a, const float *b) { return (float)((double)a[0] * b[0] + (double)a[1] * b[1] + (double)a[2] * b[2]); }
SHIM(D3DX9_31, D3DXMatrixLookAtLH, 4) {
  float eye[3], at[3], up[3], x[3], y[3], z[3]; memcpy(eye, P(ARG(1)), 12); memcpy(at, P(ARG(2)), 12); memcpy(up, P(ARG(3)), 12);
  float d[3] = {at[0] - eye[0], at[1] - eye[1], at[2] - eye[2]}; v3nrm_nr(z, d); v3cross_d(x, up, z); v3nrm_nr(x, x); v3cross_d(y, z, x);
  MX m; mx_ident(&m);
  for (int i = 0; i < 3; i++) { m.m[i][0] = x[i]; m.m[i][1] = y[i]; m.m[i][2] = z[i]; }
  m.m[3][0] = -v3dot_d(x, eye); m.m[3][1] = -v3dot_d(y, eye); m.m[3][2] = -v3dot_d(z, eye);
  mx_wr(ARG(0), &m); return ARG(0);
}
SHIM(D3DX9_31, D3DXMatrixPerspectiveFovLH, 5) {
  float fovy = rf(g_esp + 8), asp = rf(g_esp + 12), zn = rf(g_esp + 16), zf = rf(g_esp + 20);
  MX m; memset(&m, 0, 64); double ys = 1.0 / tan((double)fovy / 2.0);
  m.m[0][0] = (float)(ys / asp); m.m[1][1] = (float)ys; m.m[2][2] = (float)((double)zf / ((double)zf - zn)); m.m[2][3] = 1.0f; m.m[3][2] = (float)(((double)zn * zf) / ((double)zn - zf));
  mx_wr(ARG(0), &m); return ARG(0);
}
SHIM(D3DX9_31, D3DXMatrixScaling, 4) { MX m; mx_scaling(&m, rf(g_esp + 8), rf(g_esp + 12), rf(g_esp + 16)); mx_wr(ARG(0), &m); return ARG(0); }
SHIM(D3DX9_31, D3DXMatrixTransformation, 7) {
  float sc[3], s[3], rc[3], t[3]; QT sr, r;
  if (ARG(1)) memcpy(sc, P(ARG(1)), 12); if (ARG(2)) sr = qt_rd(ARG(2)); if (ARG(3)) memcpy(s, P(ARG(3)), 12);
  if (ARG(4)) memcpy(rc, P(ARG(4)), 12); if (ARG(5)) r = qt_rd(ARG(5)); if (ARG(6)) memcpy(t, P(ARG(6)), 12);
  MX m; mx_transformation(&m, ARG(1) ? sc : NULL, ARG(2) ? &sr : NULL, ARG(3) ? s : NULL, ARG(4) ? rc : NULL, ARG(5) ? &r : NULL, ARG(6) ? t : NULL);
  mx_wr(ARG(0), &m); return ARG(0);
}
SHIM(D3DX9_31, D3DXMatrixTransformation2D, 7) {
  u32 psc = ARG(1), ps = ARG(3), prc = ARG(4), pt = ARG(6); float srot = rf(g_esp + 12), rot = rf(g_esp + 24);
  MX m;
  if (!psc && !prc && srot == 0.0f && rot == 0.0f) {   // the UI's case: scale + translation
    mx_ident(&m); if (ps) { m.m[0][0] = rf(ps); m.m[1][1] = rf(ps + 4); } if (pt) { m.m[3][0] = rf(pt); m.m[3][1] = rf(pt + 4); }
  } else {
    float sc[3] = {0, 0, 0}, s[3] = {1, 1, 1}, rc[3] = {0, 0, 0}, t[3] = {0, 0, 0};
    if (psc) { sc[0] = rf(psc); sc[1] = rf(psc + 4); } if (ps) { s[0] = rf(ps); s[1] = rf(ps + 4); }
    if (prc) { rc[0] = rf(prc); rc[1] = rf(prc + 4); } if (pt) { t[0] = rf(pt); t[1] = rf(pt + 4); }
    QT sr = {0, 0, sinf(srot / 2.0f), cosf(srot / 2.0f)}, r = {0, 0, sinf(rot / 2.0f), cosf(rot / 2.0f)};
    mx_transformation(&m, sc, &sr, ps ? s : NULL, rc, &r, pt ? t : NULL);
  }
  mx_wr(ARG(0), &m); return ARG(0);
}
SHIM(D3DX9_31, D3DXQuaternionRotationMatrix, 2) { MX m; mx_rd(&m, ARG(1)); QT q = quat_from_mx(&m); memcpy(P(ARG(0)), &q, 16); return ARG(0); }
SHIM(D3DX9_31, D3DXPlaneIntersectLine, 4) {
  float pl[4], a[3], b[3]; memcpy(pl, P(ARG(1)), 16); memcpy(a, P(ARG(2)), 12); memcpy(b, P(ARG(3)), 12);
  float d[3] = {b[0] - a[0], b[1] - a[1], b[2] - a[2]}; float dot = pl[0] * d[0] + pl[1] * d[1] + pl[2] * d[2];
  if (dot == 0.0f) return 0;
  float t = -(pl[0] * a[0] + pl[1] * a[1] + pl[2] * a[2] + pl[3]) / dot;
  float o[3] = {a[0] + t * d[0], a[1] + t * d[1], a[2] + t * d[2]}; memcpy(P(ARG(0)), o, 12); return ARG(0);
}
static void v3xcoord(float *o, const float *v, const MX *m) {
  float x = v[0] * m->m[0][0] + v[1] * m->m[1][0] + v[2] * m->m[2][0] + m->m[3][0];
  float y = v[0] * m->m[0][1] + v[1] * m->m[1][1] + v[2] * m->m[2][1] + m->m[3][1];
  float z = v[0] * m->m[0][2] + v[1] * m->m[1][2] + v[2] * m->m[2][2] + m->m[3][2];
  float w = v[0] * m->m[0][3] + v[1] * m->m[1][3] + v[2] * m->m[2][3] + m->m[3][3];
  if (w == 1.0f) { o[0] = x; o[1] = y; o[2] = z; } else { o[0] = x / w; o[1] = y / w; o[2] = z / w; }
}
SHIM(D3DX9_31, D3DXVec3TransformCoord, 3) { MX m; float v[3], o[3]; mx_rd(&m, ARG(2)); memcpy(v, P(ARG(1)), 12); v3xcoord(o, v, &m); memcpy(P(ARG(0)), o, 12); return ARG(0); }
SHIM(D3DX9_31, D3DXVec3TransformNormal, 3) {
  MX m; float v[3]; mx_rd(&m, ARG(2)); memcpy(v, P(ARG(1)), 12);
  float o[3] = {v[0] * m.m[0][0] + v[1] * m.m[1][0] + v[2] * m.m[2][0], v[0] * m.m[0][1] + v[1] * m.m[1][1] + v[2] * m.m[2][1], v[0] * m.m[0][2] + v[1] * m.m[1][2] + v[2] * m.m[2][2]};
  memcpy(P(ARG(0)), o, 12); return ARG(0);
}
SHIM(D3DX9_31, D3DXVec3TransformCoordArray, 6) {
  u32 out = ARG(0), os = ARG(1), in = ARG(2), is = ARG(3), n = ARG(5); MX m; mx_rd(&m, ARG(4));
  for (u32 i = 0; i < n; i++) { float v[3], o[3]; memcpy(v, P(in + i * is), 12); v3xcoord(o, v, &m); memcpy(P(out + i * os), o, 12); }
  return out;
}
SHIM(D3DX9_31, D3DXComputeBoundingBox, 5) {
  u32 p = ARG(0), n = ARG(1), st = ARG(2), pmin = ARG(3), pmax = ARG(4);
  if (!p || !pmin || !pmax) return D3DERR_INVALIDCALL;
  float mn[3], mx[3]; memcpy(mn, P(p), 12); memcpy(mx, mn, 12);
  for (u32 i = 1; i < n; i++) { float v[3]; memcpy(v, P(p + i * st), 12); for (int k = 0; k < 3; k++) { if (v[k] < mn[k]) mn[k] = v[k]; if (v[k] > mx[k]) mx[k] = v[k]; } }
  memcpy(P(pmin), mn, 12); memcpy(P(pmax), mx, 12); return D3D_OK;
}

// ---------------- FVF / declarations ----------------
static const int decltype_size[] = {4, 8, 12, 16, 4, 4, 4, 8, 4, 4, 8, 4, 8, 4, 4, 4, 8, 0};
static int fvf_size(u32 fvf) {
  int s = 0;
  switch (fvf & 0x400E) { case 0x2: s = 12; break; case 0x4: s = 16; break; case 0x6: s = 16; break; case 0x8: s = 20; break; case 0xA: s = 24; break;
    case 0xC: s = 28; break; case 0xE: s = 32; break; case 0x4002: s = 16; break; }
  if (fvf & 0x10) s += 12; if (fvf & 0x20) s += 4; if (fvf & 0x40) s += 4; if (fvf & 0x80) s += 4;
  int nt = (fvf >> 8) & 0xF; for (int i = 0; i < nt; i++) { int f = (fvf >> (16 + 2 * i)) & 3; s += f == 0 ? 8 : f == 1 ? 12 : f == 2 ? 16 : 4; }
  return s;
}
// D3DVERTEXELEMENT9 array (8 bytes each) for an FVF; returns the element count (without the end marker)
typedef struct { u16 stream, off; u8 type, method, usage, idx; } VE;
static int fvf_decl(u32 fvf, VE *e) {
  int n = 0, off = 0;
#define ADD(t, u, i) do { e[n] = (VE){0, (u16)off, (u8)(t), 0, (u8)(u), (u8)(i)}; off += decltype_size[t]; n++; } while (0)
  u32 pos = fvf & 0x400E;
  if (pos == 0x4) ADD(3, 9, 0);
  else if (pos == 0x4002) ADD(3, 0, 0);
  else if (pos) {
    ADD(2, 0, 0);
    int nb = pos == 0x2 ? 0 : (pos - 0x4) / 2;   // XYZB1..5
    if (nb) { int last = fvf & 0x9000; int nw = last ? nb - 1 : nb; if (nw) ADD(nw - 1, 1, 0); if (last & 0x1000) ADD(5, 2, 0); else if (last & 0x8000) ADD(4, 2, 0); }
  }
  if (fvf & 0x10) ADD(2, 3, 0); if (fvf & 0x20) ADD(0, 4, 0); if (fvf & 0x40) ADD(4, 10, 0); if (fvf & 0x80) ADD(4, 10, 1);
  int nt = (fvf >> 8) & 0xF; for (int i = 0; i < nt; i++) { int f = (fvf >> (16 + 2 * i)) & 3; ADD(f == 0 ? 1 : f == 1 ? 2 : f == 2 ? 3 : 0, 5, i); }
#undef ADD
  return n;
}
static void decl_write(u32 dst, const VE *e, int n) {
  for (int i = 0; i < n; i++) { w16(dst + 8 * i, e[i].stream); w16(dst + 8 * i + 2, e[i].off); w8(dst + 8 * i + 4, e[i].type); w8(dst + 8 * i + 5, e[i].method); w8(dst + 8 * i + 6, e[i].usage); w8(dst + 8 * i + 7, e[i].idx); }
  w16(dst + 8 * n, 0xFF); w16(dst + 8 * n + 2, 0); w8(dst + 8 * n + 4, 17); w8(dst + 8 * n + 5, 0); w8(dst + 8 * n + 6, 0); w8(dst + 8 * n + 7, 0);
}
SHIM(D3DX9_31, D3DXGetFVFVertexSize, 1) { return fvf_size(ARG(0)); }
SHIM(D3DX9_31, D3DXDeclaratorFromFVF, 2) { VE e[64]; int n = fvf_decl(ARG(0), e); decl_write(ARG(1), e, n); return D3D_OK; }
SHIM(D3DX9_31, D3DXGetDeclVertexSize, 2) {
  u32 d = ARG(0), st = ARG(1), size = 0; if (!d) return 0;
  for (; r16(d) != 0xFF; d += 8) if (r16(d) == st) { u32 t = r8(d + 4); u32 e = r16(d + 2) + (t < 17 ? decltype_size[t] : 0); if (e > size) size = e; }
  return size;
}

// ---------------- textures ----------------
static int fmt_bits(u32 f) {
  switch (f) { case F_A8R8G8B8: case F_X8R8G8B8: case F_A8B8G8R8: case F_X8B8G8R8: return 32; case F_R8G8B8: return 24;
    case F_R5G6B5: case F_X1R5G5B5: case F_A1R5G5B5: case F_A4R4G4B4: case F_X4R4G4B4: case F_A8L8: return 16; case F_A8: case F_L8: return 8; }
  return 0;
}
static int is_dxt(u32 f) { return f == F_DXT1 || f == F_DXT2 || f == F_DXT3 || f == F_DXT4 || f == F_DXT5; }
static u32 pow2up(u32 v) { u32 p = 1; while (p < v) p <<= 1; return p; }
static int dev_fmt_ok(u32 dev, u32 fmt, u32 usage) {
  u32 pp = heap_alloc(8, 1); hcall(dev, DV_GetDirect3D, 2, pp); u32 d3d = r32(pp); heap_free(pp);
  u32 r = hcall(d3d, D3D_CheckDeviceFormat, 7, 0, 1, F_X8R8G8B8, usage, 3, fmt); hcall(d3d, RS_Release, 1); return r == 0;
}
// format D3DX would pick when `want` is not available
static u32 tex_pick_format(u32 dev, u32 want, u32 usage) {
  if (dev_fmt_ok(dev, want, usage)) return want;
  static const u32 alt[] = {F_A8R8G8B8, F_X8R8G8B8, 0};
  int alpha = !(want == F_X8R8G8B8 || want == F_R8G8B8 || want == F_R5G6B5 || want == F_X1R5G5B5 || want == F_X4R4G4B4 || want == F_L8 || want == F_DXT1);
  if (!alpha && dev_fmt_ok(dev, F_X8R8G8B8, usage)) return F_X8R8G8B8;
  for (int i = 0; alt[i]; i++) if (dev_fmt_ok(dev, alt[i], usage)) return alt[i];
  return F_A8R8G8B8;
}
static void tex_requirements(u32 dev, u32 *w, u32 *h, u32 *mips, u32 usage, u32 *fmt) {
  if (w && (*w == 0 || *w == D3DX_DEFAULT)) *w = 256; if (h && (*h == 0 || *h == D3DX_DEFAULT)) *h = 256;
  if (w && *w == D3DX_DEFAULT_NONPOW2) *w = 256; if (h && *h == D3DX_DEFAULT_NONPOW2) *h = 256;
  if (w && h && w != h) { if (*w > 4096) *w = 4096; if (*h > 4096) *h = 4096; }
  if (fmt) { if (*fmt == 0 || *fmt == D3DFMT_FROM_FILE) *fmt = F_A8R8G8B8; *fmt = tex_pick_format(dev, *fmt, usage); }
  if (fmt && is_dxt(*fmt) && w && h) { if (*w & 3) *w = (*w + 3) & ~3u; if (*h & 3) *h = (*h + 3) & ~3u; }
  if (mips) { u32 full = 1, x = w ? *w : 256, y = h ? *h : 256; while (x > 1 || y > 1) { x = x > 1 ? x / 2 : 1; y = y > 1 ? y / 2 : 1; full++; }
    if (*mips == 0 || *mips == D3DX_DEFAULT || *mips == D3DX_FROM_FILE || *mips > full) *mips = full; }
}
SHIM(D3DX9_31, D3DXCheckTextureRequirements, 7) {
  u32 dev = ARG(0), pw = ARG(1), ph = ARG(2), pm = ARG(3), usage = ARG(4), pf = ARG(5);
  u32 w = pw ? r32(pw) : 0, h = ph ? r32(ph) : 0, m = pm ? r32(pm) : 0, f = pf ? r32(pf) : 0;
  tex_requirements(dev, pw ? &w : NULL, ph ? &h : NULL, pm ? &m : NULL, usage, pf ? &f : NULL);
  if (pw) w32(pw, w); if (ph) w32(ph, h); if (pm) w32(pm, m); if (pf) w32(pf, f);
  return D3D_OK;
}
SHIM(D3DX9_31, D3DXCreateTexture, 8) {
  u32 dev = ARG(0), w = ARG(1), h = ARG(2), m = ARG(3), usage = ARG(4), f = ARG(5), pool = ARG(6), pp = ARG(7);
  tex_requirements(dev, &w, &h, &m, usage, &f);
  return hcall(dev, DV_CreateTexture, 9, w, h, m, usage, f, pool, pp, 0);
}

// decoded source image: either ARGB pixels (argb != NULL) or raw blocks/levels in their native format
typedef struct {
  int w, h, levels; u32 fmt; int ftype;           // ftype: D3DXIMAGE_FILEFORMAT (BMP 0, JPG 1, TGA 2, PNG 3, DDS 4)
  u32 *argb;                                      // 32-bit A8R8G8B8 (or X8R8G8B8 data with alpha 255) level 0
  const u8 *raw; size_t rawsize; int rawpitch0;   // native data (DDS) for all levels, tightly packed
  u8 *own;                                        // allocated pixel data to free
} Img;
static void img_free(Img *im) { free(im->argb); free(im->own); }
static u32 rd32le(const u8 *p) { return p[0] | p[1] << 8 | p[2] << 16 | (u32)p[3] << 24; }
static int dec_tga(const u8 *d, size_t n, Img *im) {
  if (n < 18) return 0;
  int idlen = d[0], cmap = d[1], type = d[2], w = d[12] | d[13] << 8, h = d[14] | d[15] << 8, bpp = d[16], desc = d[17];
  if (cmap || !(type == 2 || type == 3 || type == 10 || type == 11) || !w || !h) return 0;
  int bypp = bpp / 8; if (!(bpp == 32 || bpp == 24 || bpp == 16 || bpp == 8)) return 0;
  const u8 *p = d + 18 + idlen, *end = d + n;
  u32 *px = malloc((size_t)w * h * 4); size_t total = (size_t)w * h, i = 0;
  int grey = type == 3 || type == 11;
#define TGAPIX(s) (grey ? (0xFF000000u | (u32)(s)[0] * 0x010101u) : bypp == 4 ? ((u32)(s)[3] << 24 | (s)[2] << 16 | (s)[1] << 8 | (s)[0]) : bypp == 3 ? (0xFF000000u | (s)[2] << 16 | (s)[1] << 8 | (s)[0]) : \
  ((((s)[1] & 0x80) ? 0xFF000000u : 0) | ((((s)[1] >> 2) & 31) * 255 / 31) << 16 | (((((s)[1] & 3) << 3) | ((s)[0] >> 5)) * 255 / 31) << 8 | (((s)[0] & 31) * 255 / 31)))
  if (type == 2 || type == 3) {
    if (p + total * bypp > end) { free(px); return 0; }
    for (; i < total; i++, p += bypp) px[i] = TGAPIX(p);
  } else {
    while (i < total && p < end) {
      int c = *p++; int cnt = (c & 127) + 1;
      if (c & 128) { if (p + bypp > end) break; u32 v = TGAPIX(p); p += bypp; for (int k = 0; k < cnt && i < total; k++) px[i++] = v; }
      else { for (int k = 0; k < cnt && i < total && p + bypp <= end; k++, p += bypp) px[i++] = TGAPIX(p); }
    }
    for (; i < total; i++) px[i] = 0;
  }
#undef TGAPIX
  if (!(desc & 0x20)) for (int y = 0; y < h / 2; y++) for (int x = 0; x < w; x++) { u32 t = px[y * w + x]; px[y * w + x] = px[(h - 1 - y) * w + x]; px[(h - 1 - y) * w + x] = t; }
  if (desc & 0x10) for (int y = 0; y < h; y++) for (int x = 0; x < w / 2; x++) { u32 t = px[y * w + x]; px[y * w + x] = px[y * w + w - 1 - x]; px[y * w + w - 1 - x] = t; }
  im->w = w; im->h = h; im->levels = 1; im->argb = px; im->ftype = 2;
  im->fmt = grey ? F_L8 : bpp == 32 ? F_A8R8G8B8 : bpp == 24 ? F_X8R8G8B8 : bpp == 16 ? F_A1R5G5B5 : F_A8R8G8B8;
  // 32-bit with no alpha bits in the descriptor: D3DX still reports A8R8G8B8 for these files
  return 1;
}
static int dec_dds(const u8 *d, size_t n, Img *im) {
  if (n < 128 || memcmp(d, "DDS ", 4)) return 0;
  u32 h = rd32le(d + 12), w = rd32le(d + 16), mips = rd32le(d + 28), pff = rd32le(d + 80), fcc = rd32le(d + 84), bits = rd32le(d + 88);
  u32 rm = rd32le(d + 92), gm = rd32le(d + 96), bm = rd32le(d + 100), am = rd32le(d + 104), caps2 = rd32le(d + 112);
  if (caps2 & 0x200) { gw_log("d3dx: cube DDS not supported"); return 0; }
  u32 fmt = 0;
  if (pff & 4) { fmt = fcc; if (!is_dxt(fmt)) { gw_log("d3dx: DDS fourcc %08x unsupported", fcc); return 0; } }
  else if (pff & 0x40) {
    if (bits == 32 && rm == 0xff0000 && gm == 0xff00 && bm == 0xff) fmt = (pff & 1) && am ? F_A8R8G8B8 : F_X8R8G8B8;
    else if (bits == 32 && rm == 0xff && gm == 0xff00 && bm == 0xff0000) fmt = (pff & 1) && am ? F_A8B8G8R8 : F_X8B8G8R8;
    else if (bits == 24) fmt = F_R8G8B8;
    else if (bits == 16 && rm == 0xf800) fmt = F_R5G6B5;
    else if (bits == 16 && rm == 0x7c00) fmt = (pff & 1) && am ? F_A1R5G5B5 : F_X1R5G5B5;
    else if (bits == 16 && rm == 0xf00) fmt = (pff & 1) && am ? F_A4R4G4B4 : F_X4R4G4B4;
    else { gw_log("d3dx: DDS rgb%u %08x/%08x/%08x/%08x unsupported", bits, rm, gm, bm, am); return 0; }
  } else if (pff & 0x20000) fmt = bits == 16 ? F_A8L8 : F_L8;
  else if (pff & 2) fmt = F_A8;
  else { gw_log("d3dx: DDS pixel format flags %08x unsupported", pff); return 0; }
  im->w = w; im->h = h; im->levels = (rd32le(d + 8) & 0x20000) && mips ? mips : 1; im->fmt = fmt; im->ftype = 4;
  im->raw = d + 128; im->rawsize = n - 128;
  return 1;
}
static int dec_bmp(const u8 *d, size_t n, Img *im) {
  if (n < 54 || d[0] != 'B' || d[1] != 'M') return 0;
  u32 off = rd32le(d + 10); int w = (int)rd32le(d + 18), h = (int)rd32le(d + 22); int bpp = d[28] | d[29] << 8; u32 comp = rd32le(d + 30);
  if (comp != 0 || !(bpp == 24 || bpp == 32 || bpp == 8)) { gw_log("d3dx: BMP %d bpp comp %u unsupported", bpp, comp); return 0; }
  int flip = h > 0; if (h < 0) h = -h;
  int pitch = ((w * bpp / 8) + 3) & ~3; const u8 *pal = d + 14 + rd32le(d + 14);
  if (off + (size_t)pitch * h > n) return 0;
  u32 *px = malloc((size_t)w * h * 4);
  for (int y = 0; y < h; y++) { const u8 *row = d + off + (size_t)pitch * (flip ? h - 1 - y : y);
    for (int x = 0; x < w; x++) { const u8 *s = bpp == 8 ? pal + 4 * row[x] : row + x * (bpp / 8);
      px[y * w + x] = (bpp == 32 ? (u32)s[3] << 24 : 0xFF000000u) | s[2] << 16 | s[1] << 8 | s[0]; } }
  im->w = w; im->h = h; im->levels = 1; im->argb = px; im->fmt = bpp == 32 ? F_A8R8G8B8 : bpp == 8 ? F_X8R8G8B8 : F_R8G8B8; im->ftype = 0;
  if (bpp == 32) { int anyalpha = 0; for (int i = 0; i < w * h; i++) if (px[i] >> 24) { anyalpha = 1; break; } if (!anyalpha) { im->fmt = F_X8R8G8B8; for (int i = 0; i < w * h; i++) px[i] |= 0xFF000000u; } }
  return 1;
}
#include <zlib.h>
static int dec_png(const u8 *d, size_t n, Img *im) {   // 8-bit grey/RGB/RGBA/palette, non-interlaced
  if (n < 33 || memcmp(d, "\x89PNG\r\n\x1a\n", 8)) return 0;
  u32 w = 0, h = 0; int depth = 0, ct = 0, il = 0; u8 *z = NULL; size_t zn = 0; u8 pal[1024]; int npal = 0; u8 trns[256]; int ntrns = 0;
  for (size_t p = 8; p + 12 <= n;) {
    u32 len = (u32)d[p] << 24 | d[p + 1] << 16 | d[p + 2] << 8 | d[p + 3]; const u8 *t = d + p + 4, *c = d + p + 8;
    if (p + 12 + len > n) break;
    if (!memcmp(t, "IHDR", 4)) { w = (u32)c[0] << 24 | c[1] << 16 | c[2] << 8 | c[3]; h = (u32)c[4] << 24 | c[5] << 16 | c[6] << 8 | c[7]; depth = c[8]; ct = c[9]; il = c[12]; }
    else if (!memcmp(t, "PLTE", 4)) { npal = len / 3; for (int i = 0; i < npal && i < 256; i++) { pal[4 * i] = c[3 * i]; pal[4 * i + 1] = c[3 * i + 1]; pal[4 * i + 2] = c[3 * i + 2]; } }
    else if (!memcmp(t, "tRNS", 4)) { ntrns = len < 256 ? len : 256; memcpy(trns, c, ntrns); }
    else if (!memcmp(t, "IDAT", 4)) { z = realloc(z, zn + len); memcpy(z + zn, c, len); zn += len; }
    else if (!memcmp(t, "IEND", 4)) break;
    p += 12 + len;
  }
  int ch = ct == 0 ? 1 : ct == 2 ? 3 : ct == 3 ? 1 : ct == 4 ? 2 : ct == 6 ? 4 : 0;
  if (!w || !h || depth != 8 || il || !ch || !z) { gw_log("d3dx: PNG type %d depth %d interlace %d unsupported", ct, depth, il); free(z); return 0; }
  size_t stride = (size_t)w * ch, rawn = (stride + 1) * h; u8 *raw = malloc(rawn); uLongf rl = rawn;
  if (uncompress(raw, &rl, z, zn) != Z_OK || rl != rawn) { free(z); free(raw); return 0; }
  free(z);
  u8 *prev = calloc(1, stride);
  for (u32 y = 0; y < h; y++) {
    u8 *row = raw + y * (stride + 1) + 1; int f = row[-1];
    for (size_t x = 0; x < stride; x++) {
      int a = x >= (size_t)ch ? row[x - ch] : 0, b = prev[x], c = x >= (size_t)ch ? prev[x - ch] : 0, v = row[x];
      if (f == 1) v += a; else if (f == 2) v += b; else if (f == 3) v += (a + b) / 2;
      else if (f == 4) { int pp = a + b - c, pa = abs(pp - a), pb = abs(pp - b), pc = abs(pp - c); v += (pa <= pb && pa <= pc) ? a : pb <= pc ? b : c; }
      row[x] = (u8)v;
    }
    memcpy(prev, row, stride);
  }
  free(prev);
  u32 *px = malloc((size_t)w * h * 4); int alpha = ct == 4 || ct == 6 || (ct == 3 && ntrns);
  for (u32 y = 0; y < h; y++) for (u32 x = 0; x < w; x++) { const u8 *s = raw + y * (stride + 1) + 1 + x * ch; u32 v;
    if (ct == 0) v = 0xFF000000u | s[0] * 0x010101u; else if (ct == 4) v = (u32)s[1] << 24 | s[0] * 0x010101u;
    else if (ct == 2) v = 0xFF000000u | s[0] << 16 | s[1] << 8 | s[2]; else if (ct == 6) v = (u32)s[3] << 24 | s[0] << 16 | s[1] << 8 | s[2];
    else { int i = s[0]; v = (u32)(i < ntrns ? trns[i] : 255) << 24 | pal[4 * i] << 16 | pal[4 * i + 1] << 8 | pal[4 * i + 2]; }
    px[y * w + x] = v; }
  free(raw);
  im->w = w; im->h = h; im->levels = 1; im->argb = px; im->fmt = alpha ? F_A8R8G8B8 : F_X8R8G8B8; im->ftype = 3;
  return 1;
}
static int img_decode(const u8 *d, size_t n, Img *im) {
  memset(im, 0, sizeof *im);
  if (n >= 4 && !memcmp(d, "DDS ", 4)) return dec_dds(d, n, im);
  if (n >= 2 && d[0] == 'B' && d[1] == 'M') return dec_bmp(d, n, im);
  if (n >= 8 && !memcmp(d, "\x89PNG", 4)) return dec_png(d, n, im);
  if (n >= 3 && d[0] == 0xFF && d[1] == 0xD8) { gw_log("d3dx: JPEG textures not supported"); return 0; }
  return dec_tga(d, n, im);
}
// one pixel of a native-format row -> ARGB / ARGB -> native
static u32 px_to_argb(u32 fmt, const u8 *s) {
  switch (fmt) {
    case F_A8R8G8B8: return rd32le(s); case F_X8R8G8B8: return rd32le(s) | 0xFF000000u; case F_R8G8B8: return 0xFF000000u | s[2] << 16 | s[1] << 8 | s[0];
    case F_A8B8G8R8: { u32 v = rd32le(s); return (v & 0xFF00FF00u) | (v & 0xFF) << 16 | (v >> 16 & 0xFF); }
    case F_X8B8G8R8: { u32 v = rd32le(s); return 0xFF000000u | (v & 0xFF00) | (v & 0xFF) << 16 | (v >> 16 & 0xFF); }
    case F_R5G6B5: { u32 v = s[0] | s[1] << 8; return 0xFF000000u | ((v >> 11) * 255 / 31) << 16 | (((v >> 5) & 63) * 255 / 63) << 8 | ((v & 31) * 255 / 31); }
    case F_X1R5G5B5: case F_A1R5G5B5: { u32 v = s[0] | s[1] << 8; return (fmt == F_X1R5G5B5 || (v & 0x8000) ? 0xFF000000u : 0) | (((v >> 10) & 31) * 255 / 31) << 16 | (((v >> 5) & 31) * 255 / 31) << 8 | ((v & 31) * 255 / 31); }
    case F_A4R4G4B4: case F_X4R4G4B4: { u32 v = s[0] | s[1] << 8; return (fmt == F_X4R4G4B4 ? 0xFF000000u : ((v >> 12) * 17) << 24) | (((v >> 8) & 15) * 17) << 16 | (((v >> 4) & 15) * 17) << 8 | ((v & 15) * 17); }
    case F_L8: return 0xFF000000u | s[0] * 0x010101u; case F_A8L8: return (u32)s[1] << 24 | s[0] * 0x010101u; case F_A8: return (u32)s[0] << 24;
  }
  return 0;
}
static void argb_to_px(u32 fmt, u32 v, u8 *d) {
  u32 a = v >> 24, r = (v >> 16) & 255, g = (v >> 8) & 255, b = v & 255;
  switch (fmt) {
    case F_A8R8G8B8: case F_X8R8G8B8: memcpy(d, &v, 4); break;
    case F_A8B8G8R8: case F_X8B8G8R8: { u32 o = (v & 0xFF00FF00u) | r | b << 16; memcpy(d, &o, 4); break; }
    case F_R8G8B8: d[0] = b; d[1] = g; d[2] = r; break;
    case F_R5G6B5: { u16 o = (u16)(((r * 31 + 127) / 255) << 11 | ((g * 63 + 127) / 255) << 5 | ((b * 31 + 127) / 255)); memcpy(d, &o, 2); break; }
    case F_X1R5G5B5: case F_A1R5G5B5: { u16 o = (u16)((a >= 128 ? 0x8000 : 0) | ((r * 31 + 127) / 255) << 10 | ((g * 31 + 127) / 255) << 5 | ((b * 31 + 127) / 255)); memcpy(d, &o, 2); break; }
    case F_A4R4G4B4: case F_X4R4G4B4: { u16 o = (u16)(((a * 15 + 127) / 255) << 12 | ((r * 15 + 127) / 255) << 8 | ((g * 15 + 127) / 255) << 4 | ((b * 15 + 127) / 255)); memcpy(d, &o, 2); break; }
    case F_L8: d[0] = (u8)((r * 77 + g * 151 + b * 28 + 128) >> 8); break;
    case F_A8L8: d[0] = (u8)((r * 77 + g * 151 + b * 28 + 128) >> 8); d[1] = (u8)a; break;
    case F_A8: d[0] = (u8)a; break;
  }
}
static void dxt_decode_block(u32 fmt, const u8 *b, u32 out[16]) {   // for format conversion / resizing of DXT sources
  const u8 *cb = fmt == F_DXT1 ? b : b + 8;
  u16 c0 = cb[0] | cb[1] << 8, c1 = cb[2] | cb[3] << 8; u32 c[4]; int rr[4], gg[4], bb[4];
  rr[0] = (c0 >> 11) * 255 / 31; gg[0] = ((c0 >> 5) & 63) * 255 / 63; bb[0] = (c0 & 31) * 255 / 31;
  rr[1] = (c1 >> 11) * 255 / 31; gg[1] = ((c1 >> 5) & 63) * 255 / 63; bb[1] = (c1 & 31) * 255 / 31;
  if (c0 > c1 || fmt != F_DXT1) { for (int k = 0; k < 2; k++) { rr[2 + k] = (rr[k] * (2 - k) + rr[1 - k] * (1 + k)) / 3; gg[2 + k] = (gg[k] * (2 - k) + gg[1 - k] * (1 + k)) / 3; bb[2 + k] = (bb[k] * (2 - k) + bb[1 - k] * (1 + k)) / 3; } }
  else { rr[2] = (rr[0] + rr[1]) / 2; gg[2] = (gg[0] + gg[1]) / 2; bb[2] = (bb[0] + bb[1]) / 2; rr[3] = gg[3] = bb[3] = 0; }
  for (int k = 0; k < 4; k++) c[k] = 0xFF000000u | rr[k] << 16 | gg[k] << 8 | bb[k];
  if (fmt == F_DXT1 && c0 <= c1) c[3] = 0;
  u32 idx = rd32le(cb + 4); for (int i = 0; i < 16; i++) out[i] = c[(idx >> (2 * i)) & 3];
  if (fmt == F_DXT2 || fmt == F_DXT3) for (int i = 0; i < 16; i++) out[i] = (out[i] & 0xFFFFFF) | (u32)(((b[i / 2] >> (4 * (i & 1))) & 15) * 17) << 24;
  else if (fmt == F_DXT4 || fmt == F_DXT5) {
    int a0 = b[0], a1 = b[1], a[8]; a[0] = a0; a[1] = a1;
    if (a0 > a1) for (int k = 1; k < 7; k++) a[k + 1] = ((7 - k) * a0 + k * a1) / 7; else { for (int k = 1; k < 5; k++) a[k + 1] = ((5 - k) * a0 + k * a1) / 5; a[6] = 0; a[7] = 255; }
    uint64_t bits = 0; for (int k = 0; k < 6; k++) bits |= (uint64_t)b[2 + k] << (8 * k);
    for (int i = 0; i < 16; i++) out[i] = (out[i] & 0xFFFFFF) | (u32)a[(bits >> (3 * i)) & 7] << 24;
  }
}
static size_t level_size(u32 fmt, int w, int h) { return is_dxt(fmt) ? (size_t)((w + 3) / 4) * ((h + 3) / 4) * (fmt == F_DXT1 ? 8 : 16) : (size_t)w * h * (fmt_bits(fmt) / 8); }
static u32 *raw_level_argb(const Img *im, int lvl, int *pw, int *ph) {   // decode a native level to ARGB
  int w = im->w, h = im->h; size_t off = 0;
  for (int l = 0; l < lvl; l++) { off += level_size(im->fmt, w, h); w = w > 1 ? w / 2 : 1; h = h > 1 ? h / 2 : 1; }
  *pw = w; *ph = h; u32 *px = malloc((size_t)w * h * 4); const u8 *s = im->raw + off;
  if (off + level_size(im->fmt, w, h) > im->rawsize) { memset(px, 0, (size_t)w * h * 4); return px; }
  if (is_dxt(im->fmt)) { int bs = im->fmt == F_DXT1 ? 8 : 16;
    for (int by = 0; by < (h + 3) / 4; by++) for (int bx = 0; bx < (w + 3) / 4; bx++) { u32 blk[16]; dxt_decode_block(im->fmt, s + (size_t)(by * ((w + 3) / 4) + bx) * bs, blk);
      for (int i = 0; i < 16; i++) { int x = bx * 4 + (i & 3), y = by * 4 + i / 4; if (x < w && y < h) px[y * w + x] = blk[i]; } } }
  else { int bp = fmt_bits(im->fmt) / 8; for (int i = 0; i < w * h; i++) px[i] = px_to_argb(im->fmt, s + (size_t)i * bp); }
  return px;
}
static u32 *box_down(const u32 *s, int sw, int sh, int dw, int dh) {   // box filter (halving) or point resample for other ratios
  u32 *d = malloc((size_t)dw * dh * 4);
  for (int y = 0; y < dh; y++) for (int x = 0; x < dw; x++) {
    int x0 = x * sw / dw, x1 = (x + 1) * sw / dw, y0 = y * sh / dh, y1 = (y + 1) * sh / dh; if (x1 <= x0) x1 = x0 + 1; if (y1 <= y0) y1 = y0 + 1;
    if (x1 > sw) x1 = sw; if (y1 > sh) y1 = sh;
    u32 acc[4] = {0, 0, 0, 0}, n = 0;
    for (int yy = y0; yy < y1; yy++) for (int xx = x0; xx < x1; xx++) { u32 v = s[yy * sw + xx]; acc[0] += v >> 24; acc[1] += (v >> 16) & 255; acc[2] += (v >> 8) & 255; acc[3] += v & 255; n++; }
    d[y * dw + x] = ((acc[0] + n / 2) / n) << 24 | ((acc[1] + n / 2) / n) << 16 | ((acc[2] + n / 2) / n) << 8 | ((acc[3] + n / 2) / n);
  }
  return d;
}
static u32 *bilinear_resize(const u32 *s, int sw, int sh, int dw, int dh) {   // upscaling (D3DX_FILTER_TRIANGLE stand-in)
  u32 *d = malloc((size_t)dw * dh * 4);
  for (int y = 0; y < dh; y++) for (int x = 0; x < dw; x++) {
    float fx = (x + 0.5f) * sw / dw - 0.5f, fy = (y + 0.5f) * sh / dh - 0.5f; if (fx < 0) fx = 0; if (fy < 0) fy = 0;
    int x0 = (int)fx, y0 = (int)fy, x1 = x0 + 1 < sw ? x0 + 1 : x0, y1 = y0 + 1 < sh ? y0 + 1 : y0; float ax = fx - x0, ay = fy - y0; u32 o = 0;
    for (int c = 0; c < 32; c += 8) { float v = ((s[y0 * sw + x0] >> c & 255) * (1 - ax) + (s[y0 * sw + x1] >> c & 255) * ax) * (1 - ay) + ((s[y1 * sw + x0] >> c & 255) * (1 - ax) + (s[y1 * sw + x1] >> c & 255) * ax) * ay;
      o |= (u32)(v + 0.5f) << c; }
    d[y * dw + x] = o;
  }
  return d;
}
static void write_level_argb(u32 tex, int lvl, u32 fmt, const u32 *px, int w, int h, u32 colorkey) {
  u32 lr = heap_alloc(16, 1);
  if (hcall(tex, TX_LockRect, 5, lvl, lr, 0, 0)) { heap_free(lr); return; }
  u32 pitch = r32(lr), bits = r32(lr + 4);
  if (is_dxt(fmt)) gw_log("d3dx: DXT re-encoding not supported (level %d left empty)", lvl);
  else { int bp = fmt_bits(fmt) / 8;
    for (int y = 0; y < h; y++) { u8 *row = P(bits + y * pitch);
      for (int x = 0; x < w; x++) { u32 v = px[y * w + x]; if (colorkey && v == colorkey) v = 0; argb_to_px(fmt, v, row + x * bp); } } }
  hcall(tex, TX_UnlockRect, 2, lvl); heap_free(lr);
}
static u32 tex_from_image(const char *what, Img *im, u32 dev, u32 w, u32 h, u32 mips, u32 usage, u32 fmt, u32 pool, u32 filter, u32 mipfilter, u32 colorkey, u32 pinfo, u32 pptex) {
  (void)filter; (void)mipfilter;
  if (pinfo) { w32(pinfo, im->w); w32(pinfo + 4, im->h); w32(pinfo + 8, 1); w32(pinfo + 12, im->levels); w32(pinfo + 16, im->fmt); w32(pinfo + 20, 3); w32(pinfo + 24, im->ftype); }
  u32 tw = (w == 0 || w == D3DX_DEFAULT) ? pow2up(im->w) : (w == D3DX_DEFAULT_NONPOW2 || w == D3DX_FROM_FILE) ? (u32)im->w : w;
  u32 th = (h == 0 || h == D3DX_DEFAULT) ? pow2up(im->h) : (h == D3DX_DEFAULT_NONPOW2 || h == D3DX_FROM_FILE) ? (u32)im->h : h;
  u32 tf = (fmt == 0 || fmt == D3DFMT_FROM_FILE) ? im->fmt : fmt;
  u32 tm = mips == D3DX_FROM_FILE ? (u32)im->levels : mips;
  tex_requirements(dev, &tw, &th, &tm, usage, &tf);
  if (mips == D3DX_FROM_FILE) tm = im->levels;
  u32 pp = heap_alloc(8, 1);
  u32 hr = hcall(dev, DV_CreateTexture, 9, tw, th, tm, usage, tf, pool, pp, 0);
  if (hr) { gw_log("d3dx: CreateTexture %ux%u fmt %u failed for %s", tw, th, tf, what); heap_free(pp); return hr; }
  u32 tex = r32(pp); heap_free(pp);
  u32 nl = hcall(tex, TX_GetLevelCount, 1);
  int same = (tw == (u32)im->w && th == (u32)im->h);
  if (im->raw && same && tf == im->fmt && !colorkey) {   // DDS: copy the stored levels as they are
    size_t off = 0; int x = im->w, y = im->h; u32 lr = heap_alloc(16, 1);
    for (u32 l = 0; l < nl; l++) {
      size_t ls = level_size(tf, x, y);
      if ((int)l < im->levels && off + ls <= im->rawsize && !hcall(tex, TX_LockRect, 5, l, lr, 0, 0)) {
        u32 pitch = r32(lr), bits = r32(lr + 4); int rows = is_dxt(tf) ? (y + 3) / 4 : y; size_t rb = ls / rows;
        for (int r = 0; r < rows; r++) memcpy(P(bits + r * pitch), im->raw + off + r * rb, rb);
        hcall(tex, TX_UnlockRect, 2, l);
      } else if ((int)l >= im->levels) {   // more levels than stored: box-filter from the previous level
        if (is_dxt(tf)) gw_log("d3dx: %s: missing DXT mip %u left empty", what, l);
        else { int pw, ph; u32 *prev = raw_level_argb(im, im->levels - 1, &pw, &ph); u32 *cur = prev; int cw = pw, chh = ph;
          for (u32 k = im->levels; k <= l; k++) { int nw = cw > 1 ? cw / 2 : 1, nh = chh > 1 ? chh / 2 : 1; u32 *nx = box_down(cur, cw, chh, nw, nh); free(cur); cur = nx; cw = nw; chh = nh; }
          write_level_argb(tex, l, tf, cur, cw, chh, 0); free(cur); }
      }
      off += ls; x = x > 1 ? x / 2 : 1; y = y > 1 ? y / 2 : 1;
    }
    heap_free(lr);
  } else {
    int sw, sh; u32 *src = im->argb ? NULL : raw_level_argb(im, 0, &sw, &sh);
    const u32 *s0 = im->argb ? im->argb : src; if (im->argb) { sw = im->w; sh = im->h; }
    if (!same) gw_log("d3dx: %s resized %dx%d -> %ux%u", what, sw, sh, tw, th);
    u32 *cur = same ? NULL : ((u32)sw >= tw && (u32)sh >= th ? box_down(s0, sw, sh, tw, th) : bilinear_resize(s0, sw, sh, tw, th));
    const u32 *lv = cur ? cur : s0; int cw = tw, chh = th;
    u32 ck = colorkey ? (colorkey | (colorkey >> 24 ? 0 : 0)) : 0;
    for (u32 l = 0; l < nl; l++) {
      write_level_argb(tex, l, tf, lv, cw, chh, ck);
      if (l + 1 < nl) { int nw = cw > 1 ? cw / 2 : 1, nh = chh > 1 ? chh / 2 : 1; u32 *nx = box_down(lv, cw, chh, nw, nh); if (cur) free(cur); cur = nx; lv = cur; cw = nw; chh = nh; }
    }
    free(cur); free(src);
  }
  w32(pptex, tex);
  return D3D_OK;
}
// texture pack (hitex.c): the created texture has the file's own size (a resized one keeps the original)
#include "hitex.h"
static int hitex_plain(u32 tex, const Img *im) { u32 d = heap_alloc(64, 1); hcall(tex, TX_GetLevelDesc, 3, 0, d); int same = r32(d + 24) == (u32)im->w && r32(d + 28) == (u32)im->h; heap_free(d); return same; }
int d3dx_decode_argb(const u8 *d, size_t n, u32 **px, int *w, int *h) {
  Img im; if (!img_decode(d, n, &im)) return 0; *w = im.w; *h = im.h; if (im.argb) { *px = im.argb; im.argb = NULL; } else *px = raw_level_argb(&im, 0, w, h); img_free(&im); return 1; }
static u8 *read_whole(const char *gpath, size_t *n) {
  char *hp = map_path(gpath, 0); FILE *f = fopen(hp, "rb");
  if (getenv("GW_FILES")) gw_log("open R %s -> %s (d3dx)", gpath, f ? "ok" : "missing");
  if (!f) { free(hp); return NULL; }
  fseek(f, 0, SEEK_END); long l = ftell(f); fseek(f, 0, SEEK_SET); u8 *d = malloc(l > 0 ? l : 1); *n = fread(d, 1, l, f); fclose(f); free(hp); return d;
}
SHIM(D3DX9_31, D3DXCreateTextureFromFileExA, 14) {
  const char *name = (const char *)P(ARG(1)); size_t n; u8 *d = read_whole(name, &n);
  if (dbg()) gw_log("hd3dx CreateTextureFromFileExA %s", name);
  if (!d) { gw_log("d3dx: texture file not found: %s", name); return 0x80070002u; }
  Img im; if (!img_decode(d, n, &im)) { gw_log("d3dx: cannot decode texture %s", name); free(d); return D3DXERR_INVALIDDATA; }
  u32 r = tex_from_image(name, &im, ARG(0), ARG(2), ARG(3), ARG(4), ARG(5), ARG(6), ARG(7), ARG(8), ARG(9), ARG(10), ARG(11), ARG(13));
  if (!r) hitex_loaded(d, n, name, im.w, im.h, im.fmt, r32(ARG(13)), hitex_plain(r32(ARG(13)), &im));
  img_free(&im); free(d);
  if (dbg() && !r) tr_texinfo(r32(ARG(13)));
  return r;
}
SHIM(D3DX9_31, D3DXCreateTextureFromFileInMemoryEx, 15) {
  Img im; if (!img_decode(P(ARG(1)), ARG(2), &im)) { gw_log("d3dx: cannot decode in-memory texture (%u bytes)", ARG(2)); return D3DXERR_INVALIDDATA; }
  u32 r = tex_from_image("(memory)", &im, ARG(0), ARG(3), ARG(4), ARG(5), ARG(6), ARG(7), ARG(8), ARG(9), ARG(10), ARG(11), ARG(12), ARG(14));
  if (!r) hitex_loaded(P(ARG(1)), ARG(2), "(memory)", im.w, im.h, im.fmt, r32(ARG(14)), hitex_plain(r32(ARG(14)), &im));
  img_free(&im);
  if (dbg() && !r) tr_texinfo(r32(ARG(14)));
  return r;
}
SHIM(D3DX9_31, D3DXSaveTextureToFileA, 4) {   // BMP only (screenshots)
  const char *name = (const char *)P(ARG(0)); u32 ff = ARG(1), tex = ARG(2);
  if (ff != 0) gw_log("d3dx: SaveTextureToFile format %u written as BMP", ff);
  u32 desc = heap_alloc(64, 1), lr = heap_alloc(16, 1); u32 type = hcall(tex, 10, 1);
  u32 surf = tex; int is_surf = type == 1;
  if (!is_surf) hcall(tex, TX_GetLevelDesc, 3, 0, desc); else hcall(tex, 12, 2, desc);
  u32 w = r32(desc + 24), h = r32(desc + 28), fmt = r32(desc);
  u32 hr = is_surf ? hcall(surf, 13, 4, lr, 0, 0x10) : hcall(tex, TX_LockRect, 5, 0, lr, 0, 0x10);
  if (hr || is_dxt(fmt) || !fmt_bits(fmt)) { heap_free(desc); heap_free(lr); return D3DERR_INVALIDCALL; }
  char *hp = map_path(name, 1); FILE *f = fopen(hp, "wb"); free(hp);
  if (f) { u32 pitch = (w * 3 + 3) & ~3u, sz = 54 + pitch * h; u8 hd[54] = {'B', 'M'};
    memcpy(hd + 2, &sz, 4); u32 v = 54; memcpy(hd + 10, &v, 4); v = 40; memcpy(hd + 14, &v, 4); memcpy(hd + 18, &w, 4); memcpy(hd + 22, &h, 4);
    hd[26] = 1; hd[28] = 24; v = pitch * h; memcpy(hd + 34, &v, 4); fwrite(hd, 1, 54, f);
    u8 *row = calloc(1, pitch); int bp = fmt_bits(fmt) / 8;
    for (int y = (int)h - 1; y >= 0; y--) { for (u32 x = 0; x < w; x++) { u32 c = px_to_argb(fmt, P(r32(lr + 4) + y * r32(lr) + x * bp)); row[3 * x] = c & 255; row[3 * x + 1] = (c >> 8) & 255; row[3 * x + 2] = (c >> 16) & 255; } fwrite(row, 1, pitch, f); }
    free(row); fclose(f); }
  if (is_surf) hcall(surf, 14, 1); else hcall(tex, TX_UnlockRect, 2, 0);
  heap_free(desc); heap_free(lr);
  return f ? D3D_OK : E_FAIL;
}

// ---------------- ID3DXSprite ----------------
typedef struct { u32 tex; int l, t, r, b, full; float c[3], p[3]; u32 color; MX m; } SprItem;
typedef struct {
  XO h; u32 dev, decl, vb, ib, sb_rs_save, sb_rs_set, sb_xf_save, sb_xf_set; int ready, began; u32 flags; MX xf, view, world;
  SprItem *it; int n, cap; u32 vbpos; u32 scratch;
} Sprite;
#define SPR_VERTS 16384
static u32 vt_sprite;
static Sprite *SPR(void) { return XG(ARG(0), XK_SPRITE); }
static u32 Spr_Release(void) { Sprite *s = SPR(); if (--s->h.ref > 0) return s->h.ref;
  if (s->vb) hcall(s->vb, RS_Release, 1); if (s->ib) hcall(s->ib, RS_Release, 1); if (s->decl) hcall(s->decl, RS_Release, 1);
  u32 sbs[4] = {s->sb_rs_save, s->sb_rs_set, s->sb_xf_save, s->sb_xf_set}; for (int i = 0; i < 4; i++) if (sbs[i]) hcall(sbs[i], RS_Release, 1);
  hcall(s->dev, DV_Release, 1); heap_free(s->scratch); free(s->it); xo_free(&s->h); return 0; }
static u32 Spr_GetDevice(void) { Sprite *s = SPR(); hcall(s->dev, DV_AddRef, 1); w32(ARG(1), s->dev); return 0; }
static u32 Spr_GetTransform(void) { mx_wr(ARG(1), &SPR()->xf); return 0; }
static u32 Spr_SetTransform(void) { mx_rd(&SPR()->xf, ARG(1)); return 0; }
static u32 Spr_SetWorldViewLH(void) { Sprite *s = SPR(); if (ARG(1)) mx_rd(&s->world, ARG(1)); if (ARG(2)) mx_rd(&s->view, ARG(2)); return 0; }
static void spr_states(Sprite *s) {   // records exactly the render state the original sets for an unflagged Begin
  u32 d = s->dev;
  hcall(d, DV_SetVertexDeclaration, 2, s->decl); hcall(d, DV_SetVertexShader, 2, 0); hcall(d, DV_SetPixelShader, 2, 0);
  static const u32 rs[][2] = {{8, 3}, {9, 2}, {0x16, 1}, {0x80, 0}, {0x88, 1}, {0x97, 0}, {0x98, 0}};
  for (int i = 0; i < 7; i++) hcall(d, DV_SetRenderState, 3, rs[i][0], rs[i][1]);
  hcall(d, DV_SetNPatchMode, 2, 0);
  static const u32 rs2[][2] = {{0xa7, 0}, {0xb8, 0}, {0xc2, 0}, {0xa8, 0xf}, {0x1c, 0}, {0x30, 0}, {0x1d, 0}, {0x34, 0}, {0x89, 0}, {0x91, 1}};
  for (int i = 0; i < 10; i++) hcall(d, DV_SetRenderState, 3, rs2[i][0], rs2[i][1]);
  static const u32 ts[][3] = {{0, 1, 4}, {0, 2, 2}, {0, 3, 0}, {0, 4, 4}, {0, 5, 2}, {0, 6, 0}, {0, 0xb, 0}, {0, 0x18, 0}, {1, 1, 1}, {1, 4, 1}};
  for (int i = 0; i < 10; i++) hcall(d, DV_SetTextureStageState, 4, ts[i][0], ts[i][1], ts[i][2]);
  static const u32 ss[][2] = {{1, 3}, {2, 3}, {5, 2}, {6, 3}, {7, 2}, {8, 0}, {9, 0}, {0xa, 0x10}, {0xb, 0}};
  for (int i = 0; i < 9; i++) hcall(d, DV_SetSamplerState, 4, 0, ss[i][0], ss[i][1]);
  hcall(d, DV_SetVertexDeclaration, 2, s->decl); hcall(d, DV_SetIndices, 2, 0); hcall(d, DV_SetStreamSource, 5, 0, 0, 0, 0); hcall(d, DV_SetTexture, 3, 0, 0);
}
static u32 spr_record(Sprite *s, int which) {
  u32 d = s->dev, pp = s->scratch; hcall(d, DV_BeginStateBlock, 1);
  if (which == 0) spr_states(s);
  else { MX id; mx_ident(&id); mx_wr(pp + 16, &id); hcall(d, DV_SetTransform, 3, 0x100, pp + 16); hcall(d, DV_SetTransform, 3, 2, pp + 16); if (which == 2) hcall(d, DV_SetTransform, 3, 3, pp + 16); }
  hcall(d, DV_EndStateBlock, 2, pp); return r32(pp);
}
static void spr_ready(Sprite *s) {
  if (s->ready) return; s->ready = 1; u32 d = s->dev, pp = s->scratch;
  if (hcall(d, DV_CreateIndexBuffer, 7, SPR_VERTS / 4 * 6 * 2, 8, F_INDEX16, 1, pp, 0)) gw_fatal("d3dx sprite: index buffer");
  s->ib = r32(pp); hcall(s->ib, BUF_Lock, 5, 0, 0, pp, 0); u32 ix = r32(pp);
  for (u32 q = 0; q < SPR_VERTS / 4; q++) { static const u16 pat[6] = {0, 1, 2, 2, 1, 3}; for (int k = 0; k < 6; k++) w16(ix + 2 * (q * 6 + k), (u16)(q * 4 + pat[k])); }
  hcall(s->ib, BUF_Unlock, 1);
  if (hcall(d, DV_CreateVertexBuffer, 7, SPR_VERTS * 24, 0x208, 0, 0, pp, 0)) gw_fatal("d3dx sprite: vertex buffer");
  s->vb = r32(pp);
  s->sb_rs_save = spr_record(s, 0); s->sb_rs_set = spr_record(s, 0); s->sb_xf_save = spr_record(s, 2); s->sb_xf_set = spr_record(s, 1);
}
static u32 Spr_Begin(void) {
  Sprite *s = SPR(); u32 fl = ARG(1); if (s->began) return D3DERR_INVALIDCALL;
  spr_ready(s); s->began = 1; s->flags = fl; s->n = 0; u32 d = s->dev;
  if (fl & ~0x1u & ~0x2u & ~0x10u) { static int warned; if (!warned++) gw_log("d3dx sprite: Begin flags %x partly unsupported", fl); }
  if (!(fl & 1)) hcall(s->sb_rs_save, SB_Capture, 1);
  if (!(fl & 2)) { hcall(s->sb_rs_set, SB_Apply, 1);
    if (fl & 0x10) { static const u32 ab[][2] = {{0xf, 1}, {0x18, 0}, {0x19, 5}, {0x1b, 1}, {0xce, 0}, {0x13, 5}, {0x14, 6}, {0xab, 1}};
      for (int i = 0; i < 8; i++) hcall(d, DV_SetRenderState, 3, ab[i][0], ab[i][1]); } }
  if (!(fl & 4)) {
    if (!(fl & 1)) hcall(s->sb_xf_save, SB_Capture, 1);
    hcall(s->sb_xf_set, SB_Apply, 1);
    u32 vp = s->scratch; hcall(d, DV_GetViewport, 2, vp);
    float X = (float)r32(vp), Y = (float)r32(vp + 4), W = (float)r32(vp + 8), H = (float)r32(vp + 12);
    MX m; memset(&m, 0, 64); m.m[0][0] = 2.0f / W; m.m[1][1] = -2.0f / H; m.m[2][2] = 1.0f; m.m[3][3] = 1.0f;
    m.m[3][0] = -1.0f - (2.0f * X + 1.0f) / W; m.m[3][1] = 1.0f + (2.0f * Y + 1.0f) / H;
    mx_wr(vp + 32, &m); hcall(d, DV_SetTransform, 3, 3, vp + 32);
  }
  return 0;
}
static u32 Spr_Draw(void) {
  Sprite *s = SPR(); if (!s->began) return D3DERR_INVALIDCALL;
  u32 tex = ARG(1), rc = ARG(2), pc = ARG(3), pp = ARG(4); if (!tex) return D3DERR_INVALIDCALL;
  if (s->n == s->cap) { s->cap = s->cap ? 2 * s->cap : 256; s->it = realloc(s->it, sizeof(SprItem) * s->cap); }
  SprItem *it = &s->it[s->n++]; it->tex = tex; it->full = !rc;
  if (rc) { it->l = (i32)r32(rc); it->t = (i32)r32(rc + 4); it->r = (i32)r32(rc + 8); it->b = (i32)r32(rc + 12); }
  if (pc) memcpy(it->c, P(pc), 12); else it->c[0] = it->c[1] = it->c[2] = 0;
  if (pp) memcpy(it->p, P(pp), 12); else it->p[0] = it->p[1] = it->p[2] = 0;
  it->color = ARG(5); it->m = s->xf;
  hcall(tex, RS_AddRef, 1);
  return 0;
}
static void spr_flush(Sprite *s) {
  if (!s->n) return; u32 d = s->dev, desc = s->scratch, pp = s->scratch + 64;
  for (int i = 0; i < s->n;) {
    int j = i; while (j < s->n && s->it[j].tex == s->it[i].tex && j - i < SPR_VERTS / 4) j++;
    int cnt = j - i; u32 tex = s->it[i].tex;
    hcall(tex, TX_GetLevelDesc, 3, 0, desc); float tw = (float)r32(desc + 24), th = (float)r32(desc + 28);
    if (s->vbpos + 4 * cnt > SPR_VERTS) s->vbpos = 0;
    hcall(s->vb, BUF_Lock, 5, s->vbpos * 24, cnt * 4 * 24, pp, s->vbpos ? 0x1000 : 0x2000); u32 v = r32(pp);
    for (int k = i; k < j; k++) {
      SprItem *it = &s->it[k]; float l, t, r, b;
      if (it->full) { l = 0; t = 0; r = tw; b = th; } else { l = (float)it->l; t = (float)it->t; r = (float)it->r; b = (float)it->b; }
      float w = r - l, h = b - t, ox = it->p[0] - it->c[0], oy = it->p[1] - it->c[1], oz = it->p[2] - it->c[2];
      float cx[4] = {ox, ox, ox + w, ox + w}, cy[4] = {oy, oy + h, oy, oy + h}, u[4] = {l / tw, l / tw, r / tw, r / tw}, vv[4] = {t / th, b / th, t / th, b / th};
      for (int q = 0; q < 4; q++) { float in[3] = {cx[q], cy[q], oz}, o[3]; v3xcoord(o, in, &it->m);
        wf(v, o[0]); wf(v + 4, o[1]); wf(v + 8, o[2]); w32(v + 12, it->color); wf(v + 16, u[q]); wf(v + 20, vv[q]); v += 24; }
    }
    hcall(s->vb, BUF_Unlock, 1);
    hcall(d, DV_SetVertexDeclaration, 2, s->decl); hcall(d, DV_SetStreamSource, 5, 0, s->vb, 0, 24); hcall(d, DV_SetIndices, 2, s->ib); hcall(d, DV_SetTexture, 3, 0, tex);
    hcall(d, DV_DrawIndexedPrimitive, 7, 4, 0, s->vbpos, cnt * 4, s->vbpos / 4 * 6, cnt * 2);
    s->vbpos += cnt * 4;
    for (int k = i; k < j; k++) hcall(s->it[k].tex, RS_Release, 1);
    i = j;
  }
  s->n = 0;
}
static u32 Spr_Flush(void) { Sprite *s = SPR(); if (!s->began) return D3DERR_INVALIDCALL; spr_flush(s); return 0; }
static u32 Spr_End(void) {
  Sprite *s = SPR(); if (!s->began) return D3DERR_INVALIDCALL; spr_flush(s); s->began = 0;
  if (!(s->flags & 1)) { hcall(s->sb_rs_save, SB_Apply, 1); if (!(s->flags & 4)) hcall(s->sb_xf_save, SB_Apply, 1); }
  return 0;
}
static u32 Spr_OnLost(void) { return 0; }
SHIM(D3DX9_31, D3DXCreateSprite, 2) {
  u32 dev = ARG(0); if (!dev || !ARG(1)) return D3DERR_INVALIDCALL;
  if (!vt_sprite) { static const VF f[] = {{"QueryInterface", 3, x_QI}, {"AddRef", 1, x_AddRef}, {"Release", 1, Spr_Release}, {"GetDevice", 2, Spr_GetDevice},
      {"GetTransform", 2, Spr_GetTransform}, {"SetTransform", 2, Spr_SetTransform}, {"SetWorldViewLH", 3, Spr_SetWorldViewLH}, {"SetWorldViewRH", 3, Spr_SetWorldViewLH},
      {"Begin", 2, Spr_Begin}, {"Draw", 6, Spr_Draw}, {"Flush", 1, Spr_Flush}, {"End", 1, Spr_End}, {"OnLostDevice", 1, Spr_OnLost}, {"OnResetDevice", 1, Spr_OnLost}, {NULL, 0, NULL}};
    vt_sprite = x_make_vt("ID3DXSprite", IF_SPRITE, f); }
  Sprite *s = xo_new(XK_SPRITE, vt_sprite, sizeof(Sprite)); s->dev = dev; hcall(dev, DV_AddRef, 1);
  mx_ident(&s->xf); mx_ident(&s->view); mx_ident(&s->world); s->scratch = heap_alloc(256, 1);
  VE e[3] = {{0, 0, 2, 0, 0, 0}, {0, 12, 4, 0, 10, 0}, {0, 16, 1, 0, 5, 0}}; u32 dl = heap_alloc(64, 1); decl_write(dl, e, 3);
  if (hcall(dev, DV_CreateVertexDeclaration, 3, dl, s->scratch)) gw_fatal("d3dx sprite: vertex declaration"); s->decl = r32(s->scratch); heap_free(dl);
  w32(ARG(1), s->h.g); return 0;
}

// ---------------- ID3DXConstantTable ----------------
typedef struct { char *name; u16 set, reg, nreg; u16 cls, type, rows, cols, elems, members; u32 defv; u32 bytes; } CConst;
typedef struct { XO h; u32 buf, size; int ps; CConst *c; int n; float (*shadow)[4]; int nshadow; u32 creator, target, ver; u32 scratch; } CTab;
static u32 vt_ctab;
#define CT_HANDLE(i) (0xD0000000u + 16u * (u32)(i))
static CTab *CTB(void) { return XG(ARG(0), XK_CTAB); }
static int ct_find(CTab *t, u32 h) {   // handle or name
  if (h >= 0xD0000000u && h < 0xD0000000u + 16u * (u32)t->n && !(h & 15)) return (h - 0xD0000000u) / 16;
  if (h && h < 0xC0000000u) { const char *s = (const char *)P(h); for (int i = 0; i < t->n; i++) if (!strcmp(t->c[i].name, s)) return i; }
  return -1;
}
static u32 Ct_Release(void) { CTab *t = CTB(); if (--t->h.ref > 0) return t->h.ref; heap_free(t->buf); heap_free(t->scratch); for (int i = 0; i < t->n; i++) free(t->c[i].name); free(t->c); free(t->shadow); xo_free(&t->h); return 0; }
static u32 Ct_GetBufferPointer(void) { return CTB()->buf; }
static u32 Ct_GetBufferSize(void) { return CTB()->size; }
static u32 Ct_GetDesc(void) { CTab *t = CTB(); u32 d = ARG(1); w32(d, t->creator); w32(d + 4, t->ver); w32(d + 8, t->n); return 0; }
static u32 Ct_GetConstantByName(void) { CTab *t = CTB(); if (ARG(1)) return 0; const char *s = (const char *)P(ARG(2)); for (int i = 0; i < t->n; i++) if (!strcmp(t->c[i].name, s)) return CT_HANDLE(i); return 0; }
static u32 Ct_GetConstant(void) { CTab *t = CTB(); if (ARG(1)) return 0; u32 i = ARG(2); return i < (u32)t->n ? CT_HANDLE(i) : 0; }
static u32 Ct_GetConstantDesc(void) {
  CTab *t = CTB(); int i = ct_find(t, ARG(1)); if (i < 0) return D3DERR_INVALIDCALL; CConst *c = &t->c[i]; u32 d = ARG(2);
  if (ARG(3)) { if (!d) { w32(ARG(3), 1); return 0; } w32(ARG(3), 1); }
  if (d) { w32(d, t->buf + 0); /* name pointer patched below */ w32(d + 4, c->set); w32(d + 8, c->reg); w32(d + 12, c->nreg); w32(d + 16, c->cls); w32(d + 20, c->type);
    w32(d + 24, c->rows); w32(d + 28, c->cols); w32(d + 32, c->elems ? c->elems : 1); w32(d + 36, c->members); w32(d + 40, c->bytes); w32(d + 44, c->defv);
    static u32 names[64]; if (i < 64) { if (!names[i]) names[i] = gstrdup(c->name); w32(d, names[i]); } }
  return 0;
}
static u32 Ct_GetSamplerIndex(void) { CTab *t = CTB(); int i = ct_find(t, ARG(1)); return i >= 0 && t->c[i].set == 3 ? t->c[i].reg : (u32)-1; }
// write float components into the shadow registers of a constant and upload the touched registers
static void ct_upload(CTab *t, u32 dev, CConst *c, int r0, int nr) {
  if (r0 + nr > c->reg + c->nreg) nr = c->reg + c->nreg - r0; if (nr <= 0) return;
  u32 buf = t->scratch;
  if (c->set == 2) { for (int i = 0; i < nr; i++) memcpy(P(buf + 16 * i), t->shadow[r0 + i], 16); hcall(dev, t->ps ? DV_SetPixelShaderConstantF : DV_SetVertexShaderConstantF, 4, r0, buf, nr); }
  else if (c->set == 1) { for (int i = 0; i < nr; i++) for (int k = 0; k < 4; k++) w32(buf + 16 * i + 4 * k, (u32)(i32)t->shadow[r0 + i][k]); hcall(dev, t->ps ? DV_SetPixelShaderConstantI : DV_SetVertexShaderConstantI, 4, r0, buf, nr); }
  else if (c->set == 0) { for (int i = 0; i < nr; i++) w32(buf + 4 * i, t->shadow[r0 + i][0] != 0); hcall(dev, t->ps ? DV_SetPixelShaderConstantB : DV_SetVertexShaderConstantB, 4, r0, buf, nr); }
}
// generic setter: `vals` are n floats in the constant's natural (row-major, element-major) order
static u32 ct_set_floats(CTab *t, u32 dev, u32 h, const float *vals, int n, int transpose_input) {
  int i = ct_find(t, h); if (i < 0) return D3DERR_INVALIDCALL; CConst *c = &t->c[i];
  if (c->set == 3) return 0;
  int rows = c->rows ? c->rows : 1, cols = c->cols ? c->cols : 1, el = c->elems ? c->elems : 1;
  int per = c->cls == 2 ? rows : c->cls == 3 ? cols : (rows * cols + 3) / 4;   // registers per element
  if (per < 1) per = 1;
  int k = 0;
  for (int e = 0; e < el && k < n; e++) {
    int rb = c->reg + e * per; if (rb >= c->reg + c->nreg) break;
    if (c->cls == 2 || c->cls == 3) {   // matrices: input is 4x4-style rows of `cols` (we receive rows*cols values)
      for (int r = 0; r < rows; r++) for (int q = 0; q < cols; q++) { if (k >= n) break; float v = vals[k++];
        int ri = transpose_input ? q : r, ci = transpose_input ? r : q;
        int reg = c->cls == 2 ? ri : ci, comp = c->cls == 2 ? ci : ri;
        if (reg < per && rb + reg < c->reg + c->nreg && rb + reg < t->nshadow) t->shadow[rb + reg][comp] = v; }
    } else { for (int q = 0; q < rows * cols && k < n; q++) { int reg = q / 4, comp = q % 4; if (rb + reg < t->nshadow) t->shadow[rb + reg][comp] = vals[k]; k++; } }
  }
  ct_upload(t, dev, c, c->reg, c->nreg);
  return 0;
}
static u32 ct_set_matrices(CTab *t, u32 dev, u32 h, u32 mats, int count, int ptrs, int transpose) {
  int i = ct_find(t, h); if (i < 0) return D3DERR_INVALIDCALL; CConst *c = &t->c[i];
  int rows = c->rows ? c->rows : 4, cols = c->cols ? c->cols : 4; float *v = malloc(sizeof(float) * rows * cols * (count ? count : 1)); int k = 0;
  for (int e = 0; e < count; e++) { u32 m = ptrs ? r32(mats + 4 * e) : mats + 64 * e;
    for (int r = 0; r < rows; r++) for (int q = 0; q < cols; q++) v[k++] = transpose ? rf(m + 4 * (q * 4 + r)) : rf(m + 4 * (r * 4 + q)); }
  u32 res = ct_set_floats(t, dev, h, v, k, 0); free(v); return res;
}
static u32 Ct_SetFloat(void) { CTab *t = CTB(); float f = rf(g_esp + 16); return ct_set_floats(t, ARG(1), ARG(2), &f, 1, 0); }
static u32 Ct_SetInt(void) { CTab *t = CTB(); float f = (float)(i32)ARG(3); return ct_set_floats(t, ARG(1), ARG(2), &f, 1, 0); }
static u32 Ct_SetBool(void) { CTab *t = CTB(); float f = ARG(3) ? 1.0f : 0.0f; return ct_set_floats(t, ARG(1), ARG(2), &f, 1, 0); }
static u32 Ct_SetFloatArray(void) { CTab *t = CTB(); u32 n = ARG(4); float *v = malloc(4 * (n ? n : 1)); memcpy(v, P(ARG(3)), 4 * n); u32 r = ct_set_floats(t, ARG(1), ARG(2), v, n, 0); free(v); return r; }
static u32 Ct_SetIntArray(void) { CTab *t = CTB(); u32 n = ARG(4); float *v = malloc(4 * (n ? n : 1)); for (u32 i = 0; i < n; i++) v[i] = (float)(i32)r32(ARG(3) + 4 * i); u32 r = ct_set_floats(t, ARG(1), ARG(2), v, n, 0); free(v); return r; }
static u32 Ct_SetBoolArray(void) { CTab *t = CTB(); u32 n = ARG(4); float *v = malloc(4 * (n ? n : 1)); for (u32 i = 0; i < n; i++) v[i] = r32(ARG(3) + 4 * i) ? 1.0f : 0.0f; u32 r = ct_set_floats(t, ARG(1), ARG(2), v, n, 0); free(v); return r; }
static u32 Ct_SetVector(void) { CTab *t = CTB(); float v[4]; memcpy(v, P(ARG(3)), 16); int i = ct_find(t, ARG(2)); if (i < 0) return D3DERR_INVALIDCALL;
  CConst *c = &t->c[i]; int n = c->rows * c->cols; if (n > 4 || n < 1) n = 4; return ct_set_floats(t, ARG(1), ARG(2), v, n, 0); }
static u32 Ct_SetVectorArray(void) { CTab *t = CTB(); u32 n = ARG(4); int i = ct_find(t, ARG(2)); if (i < 0) return D3DERR_INVALIDCALL; CConst *c = &t->c[i];
  int per = c->rows * c->cols; if (per > 4 || per < 1) per = 4; float *v = malloc(16 * (n ? n : 1)); for (u32 e = 0; e < n; e++) memcpy(v + per * e, P(ARG(3) + 16 * e), 4 * per);
  u32 r = ct_set_floats(t, ARG(1), ARG(2), v, per * n, 0); free(v); return r; }
static u32 Ct_SetMatrix(void) { CTab *t = CTB(); return ct_set_matrices(t, ARG(1), ARG(2), ARG(3), 1, 0, 0); }
static u32 Ct_SetMatrixArray(void) { CTab *t = CTB(); return ct_set_matrices(t, ARG(1), ARG(2), ARG(3), ARG(4), 0, 0); }
static u32 Ct_SetMatrixPointerArray(void) { CTab *t = CTB(); return ct_set_matrices(t, ARG(1), ARG(2), ARG(3), ARG(4), 1, 0); }
static u32 Ct_SetMatrixTranspose(void) { CTab *t = CTB(); return ct_set_matrices(t, ARG(1), ARG(2), ARG(3), 1, 0, 1); }
static u32 Ct_SetMatrixTransposeArray(void) { CTab *t = CTB(); return ct_set_matrices(t, ARG(1), ARG(2), ARG(3), ARG(4), 0, 1); }
static u32 Ct_SetMatrixTransposePointerArray(void) { CTab *t = CTB(); return ct_set_matrices(t, ARG(1), ARG(2), ARG(3), ARG(4), 1, 1); }
static u32 Ct_SetValue(void) { CTab *t = CTB(); u32 n = ARG(4) / 4; float *v = malloc(4 * (n ? n : 1)); memcpy(v, P(ARG(3)), 4 * n); int i = ct_find(t, ARG(2));
  u32 r = D3DERR_INVALIDCALL; if (i >= 0) { CConst *c = &t->c[i]; if (c->type == 2 || c->type == 1) for (u32 k = 0; k < n; k++) v[k] = c->type == 1 ? (r32(ARG(3) + 4 * k) ? 1.0f : 0.0f) : (float)(i32)r32(ARG(3) + 4 * k);
    r = ct_set_floats(t, ARG(1), ARG(2), v, n, 0); } free(v); return r; }
static u32 Ct_SetDefaults(void) { CTab *t = CTB(); for (int i = 0; i < t->n; i++) if (t->c[i].defv && t->c[i].set != 3) { CConst *c = &t->c[i];
    for (int r = 0; r < c->nreg && c->reg + r < t->nshadow; r++) memcpy(t->shadow[c->reg + r], P(c->defv + 16 * r), 16); ct_upload(t, ARG(1), c, c->reg, c->nreg); } return 0; }
SHIM(D3DX9_31, D3DXGetShaderConstantTable, 2) {
  u32 code = ARG(0); if (!code || !ARG(1)) return D3DERR_INVALIDCALL;
  u32 ver = r32(code); u32 p = code + 4, ctab = 0, csize = 0;
  for (int guard = 0; guard < 100000; guard++) { u32 tok = r32(p); if (tok == 0x0000FFFF) break;
    if ((tok & 0xFFFF) == 0xFFFE) { u32 len = tok >> 16; if (r32(p + 4) == FCC('C', 'T', 'A', 'B')) { ctab = p + 8; csize = 4 * len - 4; break; } p += 4 + 4 * len; }
    else { u32 len = (tok >> 24) & 0x0F; p += 4 + 4 * len; if ((ver >> 16) < 0xFFFE) break; } }
  if (!ctab) { w32(ARG(1), 0); return D3DXERR_INVALIDDATA; }
  if (!vt_ctab) { static const VF f[] = {{"QueryInterface", 3, x_QI}, {"AddRef", 1, x_AddRef}, {"Release", 1, Ct_Release}, {"GetBufferPointer", 1, Ct_GetBufferPointer},
      {"GetBufferSize", 1, Ct_GetBufferSize}, {"GetDesc", 2, Ct_GetDesc}, {"GetConstantDesc", 4, Ct_GetConstantDesc}, {"GetSamplerIndex", 2, Ct_GetSamplerIndex},
      {"GetConstant", 3, Ct_GetConstant}, {"GetConstantByName", 3, Ct_GetConstantByName}, {"SetDefaults", 2, Ct_SetDefaults}, {"SetValue", 5, Ct_SetValue},
      {"SetBool", 4, Ct_SetBool}, {"SetBoolArray", 5, Ct_SetBoolArray}, {"SetInt", 4, Ct_SetInt}, {"SetIntArray", 5, Ct_SetIntArray}, {"SetFloat", 4, Ct_SetFloat},
      {"SetFloatArray", 5, Ct_SetFloatArray}, {"SetVector", 4, Ct_SetVector}, {"SetVectorArray", 5, Ct_SetVectorArray}, {"SetMatrix", 4, Ct_SetMatrix},
      {"SetMatrixArray", 5, Ct_SetMatrixArray}, {"SetMatrixPointerArray", 5, Ct_SetMatrixPointerArray}, {"SetMatrixTranspose", 4, Ct_SetMatrixTranspose},
      {"SetMatrixTransposeArray", 5, Ct_SetMatrixTransposeArray}, {"SetMatrixTransposePointerArray", 5, Ct_SetMatrixTransposePointerArray}, {NULL, 0, NULL}};
    vt_ctab = x_make_vt("ID3DXConstantTable", IF_CTAB, f); }
  CTab *t = xo_new(XK_CTAB, vt_ctab, sizeof(CTab));
  t->size = csize; t->buf = heap_alloc(csize, 0); memcpy(P(t->buf), P(ctab), csize); t->ps = (ver >> 16) == 0xFFFF; t->scratch = heap_alloc(16 * 260, 1);
  u32 b = t->buf; t->creator = b + r32(b + 4); t->ver = r32(b + 8); t->n = r32(b + 12); t->target = b + r32(b + 24);
  u32 ci = b + r32(b + 16); t->c = calloc(t->n ? t->n : 1, sizeof(CConst)); int maxreg = 0;
  for (int i = 0; i < t->n; i++) { u32 e = ci + 20 * i; CConst *c = &t->c[i];
    c->name = strdup((char *)P(b + r32(e))); c->set = r16(e + 4); c->reg = r16(e + 6); c->nreg = r16(e + 8); u32 ti = b + r32(e + 12); c->defv = r32(e + 16) ? b + r32(e + 16) : 0;
    c->cls = r16(ti); c->type = r16(ti + 2); c->rows = r16(ti + 4); c->cols = r16(ti + 6); c->elems = r16(ti + 8); c->members = r16(ti + 10);
    c->bytes = 4 * c->rows * c->cols * (c->elems ? c->elems : 1);
    if (c->reg + c->nreg > maxreg) maxreg = c->reg + c->nreg;
    if (dbg()) gw_log("hd3dx ctab const %s set=%u reg=%u n=%u class=%u type=%u %ux%u el=%u", c->name, c->set, c->reg, c->nreg, c->cls, c->type, c->rows, c->cols, c->elems); }
  t->nshadow = maxreg > 256 ? maxreg : 256; t->shadow = calloc(t->nshadow, 16);
  w32(ARG(1), t->h.g); return 0;
}
// ---------------- .x files: parser (text, binary, MSZIP-compressed) ----------------
typedef struct XNode {
  char *type, *name;          // type NULL: a reference {name}
  u32 *val; u8 *isf; int nval, capval;   // numbers in order (float bits or integer)
  char **str; int nstr;
  struct XNode **kid; int nkid;
} XNode;
static void xn_free(XNode *n) { if (!n) return; free(n->type); free(n->name); free(n->val); free(n->isf); for (int i = 0; i < n->nstr; i++) free(n->str[i]); free(n->str);
  for (int i = 0; i < n->nkid; i++) xn_free(n->kid[i]); free(n->kid); free(n); }
static void xn_num(XNode *n, u32 v, int isf) { if (n->nval == n->capval) { n->capval = n->capval ? 2 * n->capval : 64; n->val = realloc(n->val, 4 * n->capval); n->isf = realloc(n->isf, n->capval); } n->val[n->nval] = v; n->isf[n->nval++] = (u8)isf; }
static void xn_kid(XNode *n, XNode *k) { n->kid = realloc(n->kid, sizeof(XNode *) * (n->nkid + 1)); n->kid[n->nkid++] = k; }
static void xn_str(XNode *n, const char *s, int len) { n->str = realloc(n->str, sizeof(char *) * (n->nstr + 1)); char *c = malloc(len + 1); memcpy(c, s, len); c[len] = 0; n->str[n->nstr++] = c; }
typedef struct { XNode *n; int i; } XR;   // sequential value reader
static float xr_f(XR *r) { if (r->i >= r->n->nval) { r->i++; return 0; } u32 v = r->n->val[r->i]; int f = r->n->isf[r->i++]; float x; if (f) memcpy(&x, &v, 4); else x = (float)(i32)v; return x; }
static u32 xr_u(XR *r) { if (r->i >= r->n->nval) { r->i++; return 0; } u32 v = r->n->val[r->i]; int f = r->n->isf[r->i++]; if (f) { float x; memcpy(&x, &v, 4); return (u32)x; } return v; }
static int xr_ok(XR *r) { return r->i <= r->n->nval; }

// text format
typedef struct { const char *p, *e; } XT;
static void xt_ws(XT *t) {
  for (;;) { while (t->p < t->e && (isspace((u8)*t->p) || *t->p == ',' || *t->p == ';')) t->p++;
    if (t->p < t->e && (*t->p == '#' || (*t->p == '/' && t->p + 1 < t->e && t->p[1] == '/'))) { while (t->p < t->e && *t->p != '\n') t->p++; continue; } break; }
}
static int xt_isid(char c) { return isalnum((u8)c) || c == '_' || c == '-' || c == '.'; }
static int xt_ident(XT *t, const char **s) { xt_ws(t); const char *b = t->p; if (t->p < t->e && (isalpha((u8)*t->p) || *t->p == '_')) { while (t->p < t->e && xt_isid(*t->p)) t->p++; *s = b; return (int)(t->p - b); } return 0; }
static void xt_skipblock(XT *t) { int d = 0; while (t->p < t->e) { char c = *t->p++; if (c == '{') d++; else if (c == '}' && --d == 0) return; } }
static XNode *xt_object(XT *t, const char *type, int tl) {
  XNode *n = calloc(1, sizeof *n); n->type = strndup(type, tl);
  const char *s; int l; xt_ws(t);
  if (t->p < t->e && *t->p != '{') { if ((l = xt_ident(t, &s))) n->name = strndup(s, l); else if (t->p < t->e && isdigit((u8)*t->p)) { s = t->p; while (t->p < t->e && xt_isid(*t->p)) t->p++; n->name = strndup(s, t->p - s); } }
  xt_ws(t); if (t->p >= t->e || *t->p != '{') { gw_log("d3dx .x: '{' expected after %s", n->type); return n; } t->p++;
  for (;;) {
    xt_ws(t); if (t->p >= t->e) break; char c = *t->p;
    if (c == '}') { t->p++; break; }
    if (c == '<') { while (t->p < t->e && *t->p != '>') t->p++; t->p++; continue; }
    if (c == '{') { t->p++; XNode *r = calloc(1, sizeof *r); if ((l = xt_ident(t, &s))) r->name = strndup(s, l); while (t->p < t->e && *t->p != '}') t->p++; t->p++; xn_kid(n, r); continue; }
    if (c == '"') { const char *b = ++t->p; while (t->p < t->e && *t->p != '"') t->p++; xn_str(n, b, (int)(t->p - b)); t->p++; continue; }
    if (isdigit((u8)c) || c == '-' || c == '+' || c == '.') {
      const char *b = t->p; int isf = 0; if (*t->p == '-' || *t->p == '+') t->p++;
      while (t->p < t->e && (isdigit((u8)*t->p) || *t->p == '.' || *t->p == 'e' || *t->p == 'E' || ((*t->p == '-' || *t->p == '+') && (t->p[-1] == 'e' || t->p[-1] == 'E')))) { if (!isdigit((u8)*t->p)) isf = 1; t->p++; }
      while (t->p < t->e && (isalnum((u8)*t->p) || *t->p == '#')) { isf = 1; t->p++; }   // 1.#QNAN and friends
      char buf[64]; int bl = (int)(t->p - b) < 63 ? (int)(t->p - b) : 63; memcpy(buf, b, bl); buf[bl] = 0;
      if (isf) { float f = strtof(buf, NULL); u32 v; memcpy(&v, &f, 4); xn_num(n, v, 1); } else xn_num(n, (u32)strtoll(buf, NULL, 10), 0);
      continue;
    }
    if ((l = xt_ident(t, &s))) { if (l == 8 && !strncmp(s, "template", 8)) { xt_skipblock(t); continue; } xn_kid(n, xt_object(t, s, l)); continue; }
    t->p++;   // unknown character
  }
  return n;
}
static XNode *xt_parse(const char *d, size_t n) {
  XT t = {d + 16, d + n}; XNode *root = calloc(1, sizeof *root); root->type = strdup("(root)");
  for (;;) { const char *s; int l = xt_ident(&t, &s); if (!l) { xt_ws(&t); if (t.p >= t.e) break; t.p++; continue; }
    if (l == 8 && !strncmp(s, "template", 8)) { xt_skipblock(&t); continue; } xn_kid(root, xt_object(&t, s, l)); }
  return root;
}
// binary format
typedef struct { const u8 *p, *e; int f64; } XB;
enum { TK_NAME = 1, TK_STRING = 2, TK_INTEGER = 3, TK_GUID = 5, TK_INTLIST = 6, TK_FLTLIST = 7, TK_OBRACE = 10, TK_CBRACE = 11, TK_TEMPLATE = 31 };
static int xb_tok(XB *b) { if (b->p + 2 > b->e) return -1; int t = b->p[0] | b->p[1] << 8; return t; }
static void xb_skiptok(XB *b) {
  int t = xb_tok(b); b->p += 2;
  switch (t) { case TK_NAME: { u32 l = rd32le(b->p); b->p += 4 + l; break; } case TK_STRING: { u32 l = rd32le(b->p); b->p += 4 + l + 2; break; }
    case TK_INTEGER: b->p += 4; break; case TK_GUID: b->p += 16; break; case TK_INTLIST: { u32 c = rd32le(b->p); b->p += 4 + 4 * (size_t)c; break; }
    case TK_FLTLIST: { u32 c = rd32le(b->p); b->p += 4 + (size_t)c * (b->f64 ? 8 : 4); break; } }
}
static XNode *xb_object(XB *b, int depth);
static void xb_body(XB *b, XNode *n, int depth) {
  for (;;) {
    int t = xb_tok(b); if (t < 0) return;
    if (t == TK_CBRACE) { b->p += 2; return; }
    if (t == TK_OBRACE) {   // reference
      b->p += 2; XNode *r = calloc(1, sizeof *r);
      while ((t = xb_tok(b)) >= 0 && t != TK_CBRACE) { if (t == TK_NAME && !r->name) { u32 l = rd32le(b->p + 2); r->name = strndup((const char *)b->p + 6, l); } xb_skiptok(b); }
      b->p += 2; xn_kid(n, r); continue;
    }
    if (t == TK_NAME) { xn_kid(n, xb_object(b, depth + 1)); continue; }
    if (t == TK_INTEGER) { xn_num(n, rd32le(b->p + 2), 0); b->p += 6; continue; }
    if (t == TK_INTLIST) { u32 c = rd32le(b->p + 2); const u8 *q = b->p + 6; if (q + 4 * (size_t)c > b->e) c = (u32)((b->e - q) / 4); for (u32 i = 0; i < c; i++) xn_num(n, rd32le(q + 4 * i), 0); b->p = q + 4 * (size_t)c; continue; }
    if (t == TK_FLTLIST) { u32 c = rd32le(b->p + 2); const u8 *q = b->p + 6; size_t es = b->f64 ? 8 : 4; if (q + es * c > b->e) c = (u32)((b->e - q) / es);
      for (u32 i = 0; i < c; i++) { float f; if (b->f64) { double dd; memcpy(&dd, q + 8 * i, 8); f = (float)dd; } else memcpy(&f, q + 4 * i, 4); u32 v; memcpy(&v, &f, 4); xn_num(n, v, 1); }
      b->p = q + es * c; continue; }
    if (t == TK_STRING) { u32 l = rd32le(b->p + 2); xn_str(n, (const char *)b->p + 6, (int)l); b->p += 6 + l + 2; continue; }
    if (t == TK_TEMPLATE) { int d = 0; while (xb_tok(b) >= 0) { int u = xb_tok(b); xb_skiptok(b); if (u == TK_OBRACE) d++; else if (u == TK_CBRACE && --d == 0) break; } continue; }
    xb_skiptok(b);
  }
}
static XNode *xb_object(XB *b, int depth) {
  XNode *n = calloc(1, sizeof *n); u32 l = rd32le(b->p + 2); n->type = strndup((const char *)b->p + 6, l); b->p += 6 + l;
  if (xb_tok(b) == TK_NAME) { l = rd32le(b->p + 2); n->name = strndup((const char *)b->p + 6, l); b->p += 6 + l; }
  if (xb_tok(b) == TK_GUID) b->p += 18;
  if (xb_tok(b) == TK_OBRACE) { b->p += 2; if (xb_tok(b) == TK_GUID) b->p += 18; xb_body(b, n, depth); }
  return n;
}
static XNode *xb_parse(const u8 *d, size_t n, int f64) {
  XB b = {d, d + n, f64}; XNode *root = calloc(1, sizeof *root); root->type = strdup("(root)");
  while (xb_tok(&b) >= 0) {
    int t = xb_tok(&b);
    if (t == TK_TEMPLATE) { int dd = 0; while (xb_tok(&b) >= 0) { int u = xb_tok(&b); xb_skiptok(&b); if (u == TK_OBRACE) dd++; else if (u == TK_CBRACE && --dd == 0) break; } continue; }
    if (t == TK_NAME) { xn_kid(root, xb_object(&b, 0)); continue; }
    xb_skiptok(&b);
  }
  return root;
}
static int mszip_block(const u8 *in, u32 n, u8 *out, size_t o, size_t cap, u32 us, size_t *got) {   // one MSZIP block, history = out[0..o)
  z_stream z; memset(&z, 0, sizeof z); inflateInit2(&z, -15);
  if (o) { size_t dl = o < 32768 ? o : 32768; inflateSetDictionary(&z, out + o - dl, (uInt)dl); }
  z.next_in = (Bytef *)in; z.avail_in = n; z.next_out = out + o; z.avail_out = (uInt)((cap - o) < us ? (cap - o) : us);
  int r = inflate(&z, Z_FINISH); *got = z.total_out; inflateEnd(&z); return r; }
static u8 *mszip_inflate(const u8 *d, size_t n, size_t *outn) {   // "xof 0303bzip0032" / "tzip": [u32 size][{u16 usize, u16 csize, "CK", deflate}...]
  if (n < 20) return NULL;
  size_t total = rd32le(d + 16), cap = total > 16 ? total - 16 : 0, o = 0; u8 *out = malloc(cap + 1); const u8 *p = d + 20, *e = d + n;
  while (p + 4 <= e && o < cap) {
    u32 us = p[0] | p[1] << 8, cs = p[2] | p[3] << 8; p += 4;
    if (p + cs > e || cs < 2 || p[0] != 'C' || p[1] != 'K') { gw_log("d3dx .x: bad MSZIP block"); free(out); return NULL; }
    size_t got; int r = mszip_block(p + 2, cs - 2, out, o, cap, us, &got);
    if (r == Z_DATA_ERROR && got < us) {
      // Some of the game's files (4 of 14,894: two Thebes/Hephaestus map models, two Kinglion pet models) end a block
      // with a stored deflate block written as [LEN][data] with no NLEN; Microsoft's decoder ignores NLEN, zlib does
      // not. The stored block holds exactly the missing bytes at the end of the input: insert NLEN and decode again.
      u32 L = (u32)(us - got), in = cs - 2;
      if (L + 2 <= in && (p[2 + in - L - 2] | p[2 + in - L - 1] << 8) == L) {
        u8 *fx = malloc(in + 2); memcpy(fx, p + 2, in - L); fx[in - L] = (u8)~L; fx[in - L + 1] = (u8)(~L >> 8); memcpy(fx + in - L + 2, p + 2 + in - L, L);
        r = mszip_block(fx, in + 2, out, o, cap, us, &got); free(fx);
        static int nrep; if (nrep++ < 8) gw_log("d3dx .x: repaired a stored block without NLEN (%u bytes)", L); } }
    if (r != Z_STREAM_END && got != us) { gw_log("d3dx .x: inflate failed (%d)", r); free(out); return NULL; }
    o += got; p += cs;
  }
  *outn = o; return out;
}
static XNode *x_parse(const u8 *d, size_t n) {
  if (n < 16 || memcmp(d, "xof ", 4)) { gw_log("d3dx .x: not an X file"); return NULL; }
  int f64 = !memcmp(d + 12, "0064", 4);
  if (!memcmp(d + 8, "txt ", 4)) return xt_parse((const char *)d, n);
  if (!memcmp(d + 8, "bin ", 4)) return xb_parse(d + 16, n - 16, f64);
  if (!memcmp(d + 8, "bzip", 4) || !memcmp(d + 8, "tzip", 4)) {
    size_t un; u8 *u = mszip_inflate(d, n, &un); if (!u) return NULL;
    XNode *r = !memcmp(d + 8, "bzip", 4) ? xb_parse(u, un, f64) : NULL;
    if (!r) { char *t = malloc(un + 16); memcpy(t, d, 16); memcpy(t + 16, u, un); r = xt_parse(t, un + 16); free(t); }
    free(u); return r;
  }
  gw_log("d3dx .x: unknown format %.4s", d + 8); return NULL;
}
static XNode *xn_child(XNode *n, const char *type) { for (int i = 0; i < n->nkid; i++) if (n->kid[i]->type && !strcmp(n->kid[i]->type, type)) return n->kid[i]; return NULL; }

// ---------------- ID3DXMesh ----------------
typedef struct { XO h; u32 dev, opts, fvf, nv, nf, bpv, vb, ib, ab, nattr, at; VE decl[65]; int ndecl; } Mesh;
static u32 vt_mesh;
static Mesh *MSH(void) { return XG(ARG(0), XK_MESH); }
static int mesh_ib32(const Mesh *m) { return m->opts & 1; }
static void mesh_pool(u32 opts, int ib, u32 *usage, u32 *pool) {
  u32 o = ib ? opts >> 4 : opts; u32 u = 0;
  if (o & 0x40) u |= 8; if (o & 0x80) u |= 0x200; if (opts & 0x2) u |= 0x20; if (opts & 0x4) u |= 0x40; if (opts & 0x8) u |= 0x80; if (opts & 0x4000) u |= 0x100;
  if (opts & (ib ? 0x10000 : 0x8000)) u |= 0x10;
  *usage = u; *pool = (o & 0x10) ? 2 : (o & 0x20) ? 1 : 0;
}
static Mesh *mesh_new(u32 dev, u32 opts, u32 fvf, u32 nv, u32 nf) {
  if (nv > 65535) opts |= 1;
  if (!vt_mesh) gw_fatal("d3dx: mesh vtable not built");
  Mesh *m = xo_new(XK_MESH, vt_mesh, sizeof(Mesh)); m->dev = dev; hcall(dev, DV_AddRef, 1); m->opts = opts & 0xFFFFF; m->fvf = fvf; m->nv = nv; m->nf = nf;
  m->bpv = fvf_size(fvf); m->ndecl = fvf_decl(fvf, m->decl);
  u32 pp = heap_alloc(8, 1), usage, pool;
  mesh_pool(m->opts, 0, &usage, &pool);
  if (hcall(dev, DV_CreateVertexBuffer, 7, nv * m->bpv ? nv * m->bpv : m->bpv, usage, fvf, pool, pp, 0)) gw_fatal("d3dx mesh: CreateVertexBuffer %u", nv * m->bpv);
  m->vb = r32(pp);
  mesh_pool(m->opts, 1, &usage, &pool);
  if (hcall(dev, DV_CreateIndexBuffer, 7, nf * 3 * (mesh_ib32(m) ? 4 : 2) ? nf * 3 * (mesh_ib32(m) ? 4 : 2) : 6, usage, mesh_ib32(m) ? F_INDEX32 : F_INDEX16, pool, pp, 0)) gw_fatal("d3dx mesh: CreateIndexBuffer");
  m->ib = r32(pp); heap_free(pp);
  m->ab = heap_alloc(nf * 4 ? nf * 4 : 4, 1);
  return m;
}
static u32 buf_lock(u32 buf) { u32 pp = heap_alloc(4, 1); u32 r = hcall(buf, BUF_Lock, 5, 0, 0, pp, 0); u32 p = r ? 0 : r32(pp); heap_free(pp); return p; }
static void mesh_set_attrtable(Mesh *m, u32 tab, u32 n) { if (m->at) heap_free(m->at); m->at = n ? heap_alloc(20 * n, 0) : 0; if (n) memcpy(P(m->at), P(tab), 20 * n); m->nattr = n; }
static u32 Me_Release(void) { Mesh *m = MSH(); if (--m->h.ref > 0) return m->h.ref; hcall(m->vb, RS_Release, 1); hcall(m->ib, RS_Release, 1); hcall(m->dev, DV_Release, 1);
  heap_free(m->ab); if (m->at) heap_free(m->at); xo_free(&m->h); return 0; }
static u32 Me_GetNumFaces(void) { return MSH()->nf; }
static u32 Me_GetNumVertices(void) { return MSH()->nv; }
static u32 Me_GetFVF(void) { return MSH()->fvf; }
static u32 Me_GetNumBytesPerVertex(void) { return MSH()->bpv; }
static u32 Me_GetOptions(void) { return MSH()->opts; }
static u32 Me_GetDeclaration(void) { Mesh *m = MSH(); decl_write(ARG(1), m->decl, m->ndecl); return 0; }
static u32 Me_GetDevice(void) { Mesh *m = MSH(); hcall(m->dev, DV_AddRef, 1); w32(ARG(1), m->dev); return 0; }
static u32 Me_GetVertexBuffer(void) { Mesh *m = MSH(); hcall(m->vb, RS_AddRef, 1); w32(ARG(1), m->vb); return 0; }
static u32 Me_GetIndexBuffer(void) { Mesh *m = MSH(); hcall(m->ib, RS_AddRef, 1); w32(ARG(1), m->ib); return 0; }
static u32 Me_LockVertexBuffer(void) { Mesh *m = MSH(); return hcall(m->vb, BUF_Lock, 5, 0, 0, ARG(2), ARG(1)); }
static u32 Me_UnlockVertexBuffer(void) { return hcall(MSH()->vb, BUF_Unlock, 1); }
static u32 Me_LockIndexBuffer(void) { Mesh *m = MSH(); return hcall(m->ib, BUF_Lock, 5, 0, 0, ARG(2), ARG(1)); }
static u32 Me_UnlockIndexBuffer(void) { return hcall(MSH()->ib, BUF_Unlock, 1); }
static u32 Me_LockAttributeBuffer(void) { w32(ARG(2), MSH()->ab); return 0; }
static u32 Me_UnlockAttributeBuffer(void) { return 0; }
static u32 Me_GetAttributeTable(void) { Mesh *m = MSH(); if (ARG(1)) memcpy(P(ARG(1)), P(m->at), 20 * m->nattr); if (ARG(2)) w32(ARG(2), m->nattr); return 0; }
static u32 Me_SetAttributeTable(void) { mesh_set_attrtable(MSH(), ARG(1), ARG(2)); return 0; }
static u32 mesh_idx(Mesh *m, u32 ix, u32 i) { return mesh_ib32(m) ? r32(ix + 4 * i) : r16(ix + 2 * i); }
static u32 Me_DrawSubset(void) {
  Mesh *m = MSH(); u32 id = ARG(1);
  for (u32 i = 0; i < m->nattr; i++) { u32 e = m->at + 20 * i; if (r32(e) != id) continue;
    if (!r32(e + 8)) return 0;
    hcall(m->dev, 89 /* SetFVF */, 2, m->fvf); hcall(m->dev, DV_SetStreamSource, 5, 0, m->vb, 0, m->bpv); hcall(m->dev, DV_SetIndices, 2, m->ib);
    return hcall(m->dev, DV_DrawIndexedPrimitive, 7, 4, 0, r32(e + 12), r32(e + 16), r32(e + 4) * 3, r32(e + 8)); }
  return 0;
}
// point representatives: the first vertex with the same position (epsilon 0 = exact)
static u32 *mesh_pointreps(Mesh *m, u32 vbp) {
  u32 *rep = malloc(4 * (m->nv ? m->nv : 1));
  for (u32 i = 0; i < m->nv; i++) { rep[i] = i; for (u32 j = 0; j < i; j++) if (!memcmp(P(vbp + m->bpv * i), P(vbp + m->bpv * j), 12)) { rep[i] = rep[j]; break; } }
  return rep;
}
static void mesh_adjacency(Mesh *m, u32 out) {   // edges pair up once and mutually; two faces are never neighbours twice
  u32 vbp = buf_lock(m->vb), ix = buf_lock(m->ib); u32 *rep = mesh_pointreps(m, vbp), nf = m->nf;
  u32 *v = malloc(12 * (nf ? nf : 1)), *adj = malloc(12 * (nf ? nf : 1));
  for (u32 i = 0; i < 3 * nf; i++) { v[i] = rep[mesh_idx(m, ix, i)]; adj[i] = 0xFFFFFFFFu; }
  for (u32 f = 0; f < nf; f++) for (int e = 0; e < 3; e++) {
    if (adj[3 * f + e] != 0xFFFFFFFFu) continue;
    u32 a = v[3 * f + e], b = v[3 * f + (e + 1) % 3]; if (a == b) continue;
    for (u32 g = 0; g < nf; g++) { if (g == f || adj[3 * f] == g || adj[3 * f + 1] == g || adj[3 * f + 2] == g) continue;
      int k; for (k = 0; k < 3; k++) if (adj[3 * g + k] == 0xFFFFFFFFu && v[3 * g + k] == b && v[3 * g + (k + 1) % 3] == a) break;
      if (k < 3) { adj[3 * f + e] = g; adj[3 * g + k] = f; break; } }
  }
  memcpy(P(out), adj, 12 * nf);
  free(v); free(adj); free(rep); hcall(m->ib, BUF_Unlock, 1); hcall(m->vb, BUF_Unlock, 1);
}
static u32 Me_GenerateAdjacency(void) { Mesh *m = MSH(); if (!ARG(2)) return D3DERR_INVALIDCALL; mesh_adjacency(m, ARG(2)); return 0; }
// reorder faces (stable sort by attribute) and, unless IGNOREVERTS, vertices (first-use order); write into `dst` (may be `m`)
static void mesh_optimize(Mesh *m, Mesh *dst, u32 flags, u32 adjin, u32 adjout, u32 faceremap, u32 *vremap_out) {
  u32 nf = m->nf, nv = m->nv; u32 *fo = malloc(4 * (nf ? nf : 1)), *attr = malloc(4 * (nf ? nf : 1));
  for (u32 i = 0; i < nf; i++) { fo[i] = i; attr[i] = r32(m->ab + 4 * i); }
  if (flags & 0x07000000) {   // ATTRSORT / VERTEXCACHE / STRIPREORDER all sort by attribute first (stable)
    for (u32 i = 1; i < nf; i++) { u32 f = fo[i], j = i; while (j > 0 && attr[fo[j - 1]] > attr[f]) { fo[j] = fo[j - 1]; j--; } fo[j] = f; }
  }
  u32 vbs = buf_lock(m->vb), ixs = buf_lock(m->ib);
  u32 *idx = malloc(4 * 3 * (nf ? nf : 1)); for (u32 i = 0; i < 3 * nf; i++) idx[i] = mesh_idx(m, ixs, i);
  u8 *verts = malloc((size_t)nv * m->bpv + 1); memcpy(verts, P(vbs), (size_t)nv * m->bpv);
  hcall(m->ib, BUF_Unlock, 1); hcall(m->vb, BUF_Unlock, 1);
  u32 *vmap = malloc(4 * (nv ? nv : 1)), *vinv = malloc(4 * (nv ? nv : 1)); u32 nnv = nv;
  int ignore = (flags & 0x10000000) || !(flags & 0x07000000) ? 1 : 0;   // IGNOREVERTS, or only compaction flags
  if (!ignore) { for (u32 i = 0; i < nv; i++) vmap[i] = 0xFFFFFFFFu; nnv = 0;
    for (u32 k = 0; k < nf; k++) for (int c = 0; c < 3; c++) { u32 v = idx[3 * fo[k] + c]; if (vmap[v] == 0xFFFFFFFFu) { vmap[v] = nnv; vinv[nnv++] = v; } }
    for (u32 i = 0; i < nv; i++) if (vmap[i] == 0xFFFFFFFFu) { if (flags & 0x01000000 /* COMPACT */) continue; vmap[i] = nnv; vinv[nnv++] = i; } }
  else { for (u32 i = 0; i < nv; i++) vmap[i] = vinv[i] = i; }
  if (dst != m && (dst->nv != nnv)) gw_fatal("d3dx optimize: vertex count mismatch");
  u32 vbd = buf_lock(dst->vb); for (u32 i = 0; i < nnv; i++) memcpy(P(vbd + dst->bpv * i), verts + (size_t)m->bpv * vinv[i], dst->bpv); hcall(dst->vb, BUF_Unlock, 1);
  u32 ixd = buf_lock(dst->ib);
  for (u32 k = 0; k < nf; k++) for (int c = 0; c < 3; c++) { u32 v = vmap[idx[3 * fo[k] + c]]; if (mesh_ib32(dst)) w32(ixd + 4 * (3 * k + c), v); else w16(ixd + 2 * (3 * k + c), (u16)v); }
  hcall(dst->ib, BUF_Unlock, 1);
  for (u32 k = 0; k < nf; k++) w32(dst->ab + 4 * k, attr[fo[k]]);
  if (adjout) { u32 *fi = malloc(4 * (nf ? nf : 1)); for (u32 k = 0; k < nf; k++) fi[fo[k]] = k; u32 *a = malloc(12 * (nf ? nf : 1));
    if (adjin) memcpy(a, P(adjin), 12 * nf); else { for (u32 i = 0; i < 3 * nf; i++) a[i] = 0xFFFFFFFFu; }
    for (u32 k = 0; k < nf; k++) for (int c = 0; c < 3; c++) { u32 n = a[3 * fo[k] + c]; w32(adjout + 4 * (3 * k + c), n == 0xFFFFFFFFu ? n : fi[n]); }
    free(a); free(fi); }
  if (faceremap) for (u32 k = 0; k < nf; k++) w32(faceremap + 4 * k, fo[k]);
  // attribute table
  u32 na = 0, tab = heap_alloc(20 * (nf ? nf : 1), 1);
  for (u32 k = 0; k < nf;) { u32 id = r32(dst->ab + 4 * k), s = k, vmin = 0xFFFFFFFFu, vmax = 0;
    while (k < nf && r32(dst->ab + 4 * k) == id) { for (int c = 0; c < 3; c++) { u32 v = vmap[idx[3 * fo[k] + c]]; if (v < vmin) vmin = v; if (v > vmax) vmax = v; } k++; }
    u32 e = tab + 20 * na++; w32(e, id); w32(e + 4, s); w32(e + 8, k - s); w32(e + 12, vmin); w32(e + 16, vmax - vmin + 1); }
  mesh_set_attrtable(dst, tab, na); heap_free(tab);
  if (vremap_out) memcpy(vremap_out, vinv, 4 * nnv);
  free(fo); free(attr); free(idx); free(verts); free(vmap); free(vinv);
}
static u32 nverts_after(Mesh *m, u32 flags) {
  if ((flags & 0x10000000) || !(flags & 0x07000000) || !(flags & 0x01000000)) return m->nv;
  u32 ix = buf_lock(m->ib); u8 *used = calloc(1, m->nv + 1); u32 n = 0;
  for (u32 i = 0; i < 3 * m->nf; i++) { u32 v = mesh_idx(m, ix, i); if (v < m->nv && !used[v]) { used[v] = 1; n++; } }
  hcall(m->ib, BUF_Unlock, 1); free(used); return n;
}
static u32 vt_buf;
typedef struct { XO h; u32 p, n; } XBuf;
static u32 Bf_Release(void) { XBuf *b = XG(ARG(0), XK_BUF); if (--b->h.ref > 0) return b->h.ref; heap_free(b->p); xo_free(&b->h); return 0; }
static u32 Bf_Ptr(void) { return ((XBuf *)XG(ARG(0), XK_BUF))->p; }
static u32 Bf_Size(void) { return ((XBuf *)XG(ARG(0), XK_BUF))->n; }
static u32 xbuf_new(u32 n) {
  if (!vt_buf) { static const VF f[] = {{"QueryInterface", 3, x_QI}, {"AddRef", 1, x_AddRef}, {"Release", 1, Bf_Release}, {"GetBufferPointer", 1, Bf_Ptr}, {"GetBufferSize", 1, Bf_Size}, {NULL, 0, NULL}};
    vt_buf = x_make_vt("ID3DXBuffer", IF_BUF, f); }
  XBuf *b = xo_new(XK_BUF, vt_buf, sizeof(XBuf)); b->n = n; b->p = heap_alloc(n ? n : 4, 1); return b->h.g;
}
static u32 Me_OptimizeInplace(void) {
  Mesh *m = MSH(); u32 fl = ARG(1);
  u32 vr[1]; (void)vr; u32 *vrm = ARG(5) ? malloc(4 * (m->nv ? m->nv : 1)) : NULL;
  mesh_optimize(m, m, fl | 0x10000000, ARG(2), ARG(3), ARG(4), vrm);   // in place: vertices stay where they are (D3DX also keeps them unless told otherwise)
  if (ARG(5)) { u32 b = xbuf_new(4 * m->nv); memcpy(P(r32(b + 0) ? ((XBuf *)XG(b, XK_BUF))->p : 0), vrm, 4 * m->nv); w32(ARG(5), b); }
  free(vrm);
  if (!(fl & 0x10000000) && (fl & 0x07000000)) { static int warned; if (!warned++) gw_log("d3dx: OptimizeInplace %08x: vertex reordering skipped", fl); }
  return 0;
}
static u32 Me_Optimize(void) {
  Mesh *m = MSH(); u32 fl = ARG(1), nnv = nverts_after(m, fl);
  Mesh *d = mesh_new(m->dev, fl & 0xFFFFF, m->fvf, nnv, m->nf);
  u32 *vrm = malloc(4 * (m->nv ? m->nv : 1));
  mesh_optimize(m, d, fl, ARG(2), ARG(3), ARG(4), vrm);
  if (ARG(5)) { u32 b = xbuf_new(4 * nnv); memcpy(P(((XBuf *)XG(b, XK_BUF))->p), vrm, 4 * nnv); w32(ARG(5), b); }
  free(vrm);
  w32(ARG(6), d->h.g);
  if (dbg()) dump_mesh("  opt", d->h.g);
  return 0;
}
static u32 Me_CloneMeshFVF(void) {
  Mesh *m = MSH(); u32 opts = ARG(1), fvf = ARG(2), dev = ARG(3);
  Mesh *d = mesh_new(dev, opts, fvf, m->nv, m->nf);
  VE sd[65], dd[65]; int ns = fvf_decl(m->fvf, sd), nd = fvf_decl(fvf, dd);
  u32 vs = buf_lock(m->vb), vd = buf_lock(d->vb);
  for (u32 i = 0; i < m->nv; i++) { u8 *dv = P(vd + d->bpv * i); memset(dv, 0, d->bpv);
    for (int k = 0; k < nd; k++) for (int j = 0; j < ns; j++) if (sd[j].usage == dd[k].usage && sd[j].idx == dd[k].idx) {
      int sz = decltype_size[sd[j].type] < decltype_size[dd[k].type] ? decltype_size[sd[j].type] : decltype_size[dd[k].type]; memcpy(dv + dd[k].off, P(vs + m->bpv * i + sd[j].off), sz); break; } }
  hcall(d->vb, BUF_Unlock, 1); hcall(m->vb, BUF_Unlock, 1);
  u32 is = buf_lock(m->ib), id = buf_lock(d->ib);
  for (u32 i = 0; i < 3 * m->nf; i++) { u32 v = mesh_idx(m, is, i); if (mesh_ib32(d)) w32(id + 4 * i, v); else w16(id + 2 * i, (u16)v); }
  hcall(d->ib, BUF_Unlock, 1); hcall(m->ib, BUF_Unlock, 1);
  memcpy(P(d->ab), P(m->ab), 4 * m->nf); if (m->nattr) mesh_set_attrtable(d, m->at, m->nattr);
  w32(ARG(4), d->h.g); return 0;
}
static u32 Me_UpdateSemantics(void);
static void mesh_vt(void) {
  if (vt_mesh) return;
  static const VF f[] = {{"QueryInterface", 3, x_QI}, {"AddRef", 1, x_AddRef}, {"Release", 1, Me_Release}, {"DrawSubset", 2, Me_DrawSubset}, {"GetNumFaces", 1, Me_GetNumFaces},
    {"GetNumVertices", 1, Me_GetNumVertices}, {"GetFVF", 1, Me_GetFVF}, {"GetDeclaration", 2, Me_GetDeclaration}, {"GetNumBytesPerVertex", 1, Me_GetNumBytesPerVertex},
    {"GetOptions", 1, Me_GetOptions}, {"GetDevice", 2, Me_GetDevice}, {"CloneMeshFVF", 5, Me_CloneMeshFVF}, {"GetVertexBuffer", 2, Me_GetVertexBuffer}, {"GetIndexBuffer", 2, Me_GetIndexBuffer},
    {"LockVertexBuffer", 3, Me_LockVertexBuffer}, {"UnlockVertexBuffer", 1, Me_UnlockVertexBuffer}, {"LockIndexBuffer", 3, Me_LockIndexBuffer}, {"UnlockIndexBuffer", 1, Me_UnlockIndexBuffer},
    {"GetAttributeTable", 3, Me_GetAttributeTable}, {"GenerateAdjacency", 3, Me_GenerateAdjacency}, {"LockAttributeBuffer", 3, Me_LockAttributeBuffer},
    {"UnlockAttributeBuffer", 1, Me_UnlockAttributeBuffer}, {"Optimize", 7, Me_Optimize}, {"OptimizeInplace", 6, Me_OptimizeInplace}, {"SetAttributeTable", 3, Me_SetAttributeTable},
    {"UpdateSemantics", 2, Me_UpdateSemantics}, {NULL, 0, NULL}};
  vt_mesh = x_make_vt("ID3DXMesh", IF_MESH, f);
}

static u32 Me_UpdateSemantics(void) {   // same layout, new usages: keep the declaration the caller hands back
  Mesh *m = MSH(); u32 d = ARG(1); int n = 0;
  for (; n < 64 && r16(d + 8 * n) != 0xFF; n++) { u32 e = d + 8 * n; m->decl[n] = (VE){r16(e), r16(e + 2), r8(e + 4), r8(e + 5), r8(e + 6), r8(e + 7)}; }
  m->ndecl = n; return 0;
}

// ---------------- ID3DXSkinInfo ----------------
// Behaviour taken from black-box runs of the original (GW_D3DX_SKINPROBE and GW_HOSTD3DX_SKINDUMP in trace mode), not its code.
typedef struct { u32 gname, goff, n, cap; u32 *v; float *w; } SBone;
typedef struct { XO h; u32 nv, fvf, stride, nb; VE decl[65]; int ndecl; SBone *b; float minw; } Skin;
static u32 vt_skin;
static Skin *SKN(void) { return XG(ARG(0), XK_SKIN); }
static void skin_set_fvf(Skin *s, u32 fvf) { s->fvf = fvf; s->ndecl = fvf_decl(fvf, s->decl); s->stride = fvf_size(fvf); }
static u32 Sk_Release(void) { Skin *s = SKN(); if (--s->h.ref > 0) return s->h.ref;
  for (u32 i = 0; i < s->nb; i++) { if (s->b[i].gname) heap_free(s->b[i].gname); heap_free(s->b[i].goff); free(s->b[i].v); free(s->b[i].w); }
  free(s->b); xo_free(&s->h); return 0; }
static SBone *sk_bone(Skin *s, u32 i) { return i < s->nb ? &s->b[i] : NULL; }
static void sbone_set(SBone *b, u32 n, const u32 *v, const float *w) {
  if (n > b->cap) { b->cap = n; b->v = realloc(b->v, 4 * n); b->w = realloc(b->w, 4 * n); }
  b->n = n; memcpy(b->v, v, 4 * n); memcpy(b->w, w, 4 * n);
}
static u32 Sk_SetBoneInfluence(void) { Skin *s = SKN(); SBone *b = sk_bone(s, ARG(1)); u32 n = ARG(2); if (!b || (n && (!ARG(3) || !ARG(4)))) return D3DERR_INVALIDCALL;
  sbone_set(b, n, n ? (u32 *)P(ARG(3)) : NULL, n ? (float *)P(ARG(4)) : NULL); return 0; }
static u32 Sk_SetBoneVertexInfluence(void) { SBone *b = sk_bone(SKN(), ARG(1)); if (!b || ARG(2) >= b->n) return D3DERR_INVALIDCALL; b->w[ARG(2)] = rf(g_esp + 16); return 0; }
static u32 Sk_GetNumBoneInfluences(void) { SBone *b = sk_bone(SKN(), ARG(1)); return b ? b->n : 0; }
static u32 Sk_GetBoneInfluence(void) { SBone *b = sk_bone(SKN(), ARG(1)); if (!b) return D3DERR_INVALIDCALL;
  if (ARG(2)) memcpy(P(ARG(2)), b->v, 4 * b->n); if (ARG(3)) memcpy(P(ARG(3)), b->w, 4 * b->n); return 0; }
static u32 Sk_GetBoneVertexInfluence(void) { SBone *b = sk_bone(SKN(), ARG(1)); if (!b || ARG(2) >= b->n) return D3DERR_INVALIDCALL;
  if (ARG(3)) wf(ARG(3), b->w[ARG(2)]); if (ARG(4)) w32(ARG(4), b->v[ARG(2)]); return 0; }
static u32 *sk_counts(Skin *s) { u32 *c = calloc(s->nv ? s->nv : 1, 4); for (u32 i = 0; i < s->nb; i++) for (u32 j = 0; j < s->b[i].n; j++) if (s->b[i].v[j] < s->nv) c[s->b[i].v[j]]++; return c; }
static u32 Sk_GetMaxVertexInfluences(void) { Skin *s = SKN(); if (!ARG(1)) return D3DERR_INVALIDCALL; u32 *c = sk_counts(s), mx = 0; for (u32 v = 0; v < s->nv; v++) if (c[v] > mx) mx = c[v]; free(c); w32(ARG(1), mx); return 0; }
static u32 Sk_GetNumBones(void) { return SKN()->nb; }
static u32 Sk_FindBoneVertexInfluenceIndex(void) { SBone *b = sk_bone(SKN(), ARG(1)); if (!b || !ARG(3)) return D3DERR_INVALIDCALL;
  for (u32 j = 0; j < b->n; j++) if (b->v[j] == ARG(2)) { w32(ARG(3), j); return 0; } return D3DERR_INVALIDCALL; }
static u32 Sk_SetMinBoneInfluence(void) { SKN()->minw = rf(g_esp + 8); return 0; }
static u32 Sk_GetMinBoneInfluence(void) { fpu_push(SKN()->minw); return 0; }
static u32 Sk_SetBoneName(void) { SBone *b = sk_bone(SKN(), ARG(1)); if (!b || !ARG(2)) return D3DERR_INVALIDCALL; if (b->gname) heap_free(b->gname); b->gname = gstrdup((char *)P(ARG(2))); return 0; }
static u32 Sk_GetBoneName(void) { SBone *b = sk_bone(SKN(), ARG(1)); return b ? b->gname : 0; }
static u32 Sk_SetBoneOffsetMatrix(void) { SBone *b = sk_bone(SKN(), ARG(1)); if (!b || !ARG(2)) return D3DERR_INVALIDCALL; memcpy(P(b->goff), P(ARG(2)), 64); return 0; }
static u32 Sk_GetBoneOffsetMatrix(void) { SBone *b = sk_bone(SKN(), ARG(1)); return b ? b->goff : 0; }
static u32 Sk_SetFVF(void) { skin_set_fvf(SKN(), ARG(1)); return 0; }
static u32 Sk_GetFVF(void) { return SKN()->fvf; }
static u32 Sk_GetDeclaration(void) { Skin *s = SKN(); decl_write(ARG(1), s->decl, s->ndecl); return 0; }
static u32 Sk_SetDeclaration(void) {
  Skin *s = SKN(); u32 d = ARG(1); int n = 0; u32 size = 0;
  for (; n < 64 && r16(d + 8 * n) != 0xFF; n++) { u32 e = d + 8 * n; s->decl[n] = (VE){r16(e), r16(e + 2), r8(e + 4), r8(e + 5), r8(e + 6), r8(e + 7)};
    u32 end = s->decl[n].off + (s->decl[n].type < 17 ? decltype_size[s->decl[n].type] : 0); if (!s->decl[n].stream && end > size) size = end; }
  s->ndecl = n; s->stride = size; s->fvf = 0; return 0;
}
static int sk_normal_off(Skin *s) { for (int i = 0; i < s->ndecl; i++) if (s->decl[i].usage == 3 && s->decl[i].idx == 0 && s->decl[i].type == 2) return s->decl[i].off; return -1; }
// software skinning: the vertex is copied, then position and normal are rebuilt as the weighted sum over the bones, bone by bone
// (x = (p.x*m11 + p.y*m21) + (p.z*m31 + m41): bit-exact on single-bone vertices; blends of several bones can differ by a few ulps)
static u32 Sk_UpdateSkinnedMesh(void) {
  Skin *s = SKN(); u32 mats = ARG(1), mit = ARG(2), src = ARG(3), dst = ARG(4); if (!mats || !src || !dst) return D3DERR_INVALIDCALL;
  u32 da[5] = {ARG(0), mats, mit, src, dst}; skd_update(da, 0);
  u32 st = s->stride; int no = sk_normal_off(s); u32 *cnt = sk_counts(s);
  memmove(P(dst), P(src), (size_t)s->nv * st);
  for (u32 v = 0; v < s->nv; v++) if (cnt[v]) { memset(P(dst + st * v), 0, 12); if (no >= 0) memset(P(dst + st * v + no), 0, 12); }
  for (u32 i = 0; i < s->nb; i++) {
    float m[16], n[16]; memcpy(m, P(mats + 64 * i), 64); memcpy(n, P((mit ? mit : mats) + 64 * i), 64);
    for (u32 j = 0; j < s->b[i].n; j++) { u32 v = s->b[i].v[j]; if (v >= s->nv) continue; float w = s->b[i].w[j];
      float p[3], q[3], *d = (float *)P(dst + st * v); memcpy(p, P(src + st * v), 12);
      for (int c = 0; c < 3; c++) { float x = (p[0] * m[c] + p[1] * m[4 + c]) + (p[2] * m[8 + c] + m[12 + c]); d[c] += x * w; }
      if (no >= 0) { float *dn = (float *)P(dst + st * v + no); memcpy(q, P(src + st * v + no), 12);
        for (int c = 0; c < 3; c++) { float x = (q[0] * n[c] + q[1] * n[4 + c]) + q[2] * n[8 + c]; dn[c] += x * w; } } } }
  free(cnt); skd_update(da, 1); return 0;
}
static u32 Sk_GetMaxFaceInfluences(void) {
  Skin *s = SKN(); u32 ib = ARG(1), nf = ARG(2); if (!ARG(3)) return D3DERR_INVALIDCALL;
  u32 desc = heap_alloc(32, 1); hcall(ib, 13 /* GetDesc */, 2, desc); int i32 = r32(desc) == F_INDEX32; heap_free(desc);
  u32 p = buf_lock(ib), mx = 0; u8 *used = calloc(s->nb ? s->nb : 1, 1);
  for (u32 f = 0; f < nf; f++) { memset(used, 0, s->nb); u32 c = 0, vv[3];
    for (int k = 0; k < 3; k++) vv[k] = i32 ? r32(p + 4 * (3 * f + k)) : r16(p + 2 * (3 * f + k));
    for (u32 i = 0; i < s->nb; i++) for (u32 j = 0; j < s->b[i].n && !used[i]; j++) for (int k = 0; k < 3; k++) if (s->b[i].v[j] == vv[k]) { used[i] = 1; c++; break; }
    if (c > mx) mx = c; }
  hcall(ib, BUF_Unlock, 1); free(used); w32(ARG(3), mx); return 0;
}
// One vertex's blend slots, as the original orders them: selection sort by weight (largest first, first of equals kept),
// the top 4 kept (renormalised in double precision when some were dropped); then, if a kept weight is exactly 0, the last
// zero moves to slot 0 and the largest goes right after the positive weights.
typedef struct { u32 b; float w; } SInf;
static int sk_slots(SInf *a, int k, SInf *out) {
  for (int i = 0; i < k; i++) { int m = i; for (int j = i + 1; j < k; j++) if (a[j].w > a[m].w) m = j; SInf t = a[i]; a[i] = a[m]; a[m] = t; }
  int n = k < 4 ? k : 4;
  if (k > 4) { double sum = 0; for (int i = 0; i < 4; i++) sum += a[i].w; for (int i = 0; i < 4; i++) a[i].w = (float)(a[i].w / sum); }
  int z = -1, q = 0; for (int i = 0; i < n; i++) { if (a[i].w == 0) z = i; if (a[i].w > 0) q++; }
  if (z < 0) { memcpy(out, a, sizeof(SInf) * n); return n; }
  if (q < 1) q = 1;
  SInf r[4]; int nr = 0; for (int i = 0; i < n; i++) if (i != z) r[nr++] = a[i];
  int o = 0; out[o++] = a[z]; for (int i = 1; i < q && i < nr; i++) out[o++] = r[i]; if (nr) out[o++] = r[0]; for (int i = q; i < nr; i++) out[o++] = r[i];
  return n;
}
static u32 Sk_ConvertToIndexedBlendedMesh(void) {
  Skin *s = SKN(); Mesh *m = XG(ARG(1), XK_MESH); u32 opts = ARG(2), pal = ARG(3), adjin = ARG(4), adjout = ARG(5), faceremap = ARG(6), ppvremap = ARG(7);
  u32 pmaxinfl = ARG(8), pncombo = ARG(9), ppcombo = ARG(10), ppmesh = ARG(11);
  if (!ppmesh || !pal) return D3DERR_INVALIDCALL;
  u32 da[12]; for (int i = 0; i < 12; i++) da[i] = ARG(i);
  skd_convert(da, 0);
  u32 nv = m->nv, nf = m->nf, nb = s->nb;
  // influences per vertex, in bone order
  u32 *cnt = calloc(nv + 1, 4), *off = calloc(nv + 1, 4); for (u32 i = 0; i < nb; i++) for (u32 j = 0; j < s->b[i].n; j++) if (s->b[i].v[j] < nv) cnt[s->b[i].v[j]]++;
  for (u32 v = 0; v < nv; v++) off[v + 1] = off[v] + cnt[v];
  SInf *all = malloc(sizeof(SInf) * (off[nv] + 1)); u32 *fill = calloc(nv + 1, 4);
  for (u32 i = 0; i < nb; i++) for (u32 j = 0; j < s->b[i].n; j++) { u32 v = s->b[i].v[j]; if (v < nv) all[off[v] + fill[v]++] = (SInf){i, s->b[i].w[j]}; }
  u32 M = 0; for (u32 v = 0; v < nv; v++) if (cnt[v] > M) M = cnt[v]; if (M > 4) M = 4; if (!M) M = 1;
  SInf (*slot)[4] = calloc(nv + 1, sizeof *slot); u8 *nslot = calloc(nv + 1, 1);
  for (u32 v = 0; v < nv; v++) nslot[v] = (u8)sk_slots(all + off[v], cnt[v], slot[v]);
  // bone combinations: per attribute, bones packed greedily face by face (all bones in one when the palette holds them)
  u32 ib = buf_lock(m->ib); u32 *fv = malloc(12 * (nf + 1)); for (u32 i = 0; i < 3 * nf; i++) fv[i] = mesh_idx(m, ib, i); hcall(m->ib, BUF_Unlock, 1);
  u32 *fcombo = malloc(4 * (nf + 1)); u32 nc = 0, capc = 8; u32 *cattr = malloc(4 * capc), *cbones = malloc(4 * capc * pal), *cnb = malloc(4 * capc);
  u8 *inc = calloc(nb + 1, 1);
  for (u32 f = 0; f < nf; f++) {
    u32 attr = r32(m->ab + 4 * f), need[12], nn = 0;
    for (int k = 0; k < 3; k++) { u32 v = fv[3 * f + k]; for (int t = 0; t < nslot[v]; t++) { u32 b = slot[v][t].b; int dup = 0; for (u32 x = 0; x < nn; x++) dup |= need[x] == b; if (!dup) need[nn++] = b; } }
    int ok = nc && cattr[nc - 1] == attr; u32 c = nc - 1;
    if (ok && nb > pal) { u32 extra = 0; for (u32 x = 0; x < nn; x++) { int have = 0; for (u32 y = 0; y < cnb[c]; y++) have |= cbones[c * pal + y] == need[x]; extra += !have; } ok = cnb[c] + extra <= pal; }
    if (!ok) { if (nc == capc) { capc *= 2; cattr = realloc(cattr, 4 * capc); cbones = realloc(cbones, 4 * capc * pal); cnb = realloc(cnb, 4 * capc); }
      c = nc++; cattr[c] = attr; cnb[c] = 0;
      if (nb <= pal) { for (u32 i = 0; i < nb; i++) cbones[c * pal + i] = i; cnb[c] = nb; }
      else { static int warned; if (!warned++) gw_log("d3dx: ConvertToIndexedBlendedMesh with %u bones over a %u palette: bone combinations are approximate", nb, pal); } }
    if (nb > pal) for (u32 x = 0; x < nn; x++) { int have = 0; for (u32 y = 0; y < cnb[c]; y++) have |= cbones[c * pal + y] == need[x]; if (!have && cnb[c] < pal) cbones[c * pal + cnb[c]++] = need[x]; }
    fcombo[f] = c;
  }
  // faces by combination, each combination's faces in reverse order; vertices numbered by first use (one copy per combination)
  u32 *fo = malloc(4 * (nf + 1)), k = 0, *cfs = calloc(nc + 1, 4), *cfc = calloc(nc + 1, 4);
  for (u32 c = 0; c < nc; c++) { cfs[c] = k; for (u32 f = nf; f-- > 0;) if (fcombo[f] == c) fo[k++] = f; cfc[c] = k - cfs[c]; }
  u32 *vmap = malloc(4 * (nv + 1)), capn = nv + 16, nnv = 0, *vinv = malloc(4 * capn), *vcomb = malloc(4 * capn), *cvs = calloc(nc + 1, 4), *cvc = calloc(nc + 1, 4);
  u32 *newidx = malloc(12 * (nf + 1));
  for (u32 c = 0; c < nc; c++) { for (u32 v = 0; v < nv; v++) vmap[v] = 0xFFFFFFFFu; u32 vmin = 0xFFFFFFFFu, vmax = 0;
    for (u32 i = cfs[c]; i < cfs[c] + cfc[c]; i++) for (int t = 0; t < 3; t++) { u32 v = fv[3 * fo[i] + t];
      if (vmap[v] == 0xFFFFFFFFu) { if (nnv == capn) { capn *= 2; vinv = realloc(vinv, 4 * capn); vcomb = realloc(vcomb, 4 * capn); } vmap[v] = nnv; vinv[nnv] = v; vcomb[nnv++] = c; }
      newidx[3 * i + t] = vmap[v]; if (vmap[v] < vmin) vmin = vmap[v]; if (vmap[v] > vmax) vmax = vmap[v]; }
    cvs[c] = cfc[c] ? vmin : 0; cvc[c] = cfc[c] ? vmax - vmin + 1 : 0; }
  // output mesh
  u32 ofvf = (m->fvf & ~0x900Eu) | (0x4 + 2 * M) | 0x1000; mesh_vt();
  Mesh *d = mesh_new(m->dev, opts, ofvf, nnv, nf);
  u32 vs = buf_lock(m->vb), vd = buf_lock(d->vb);
  for (u32 i = 0; i < nnv; i++) { u32 v = vinv[i], c = vcomb[i]; u8 *o = P(vd + d->bpv * i), *in = P(vs + m->bpv * v); memset(o, 0, d->bpv);
    memcpy(o, in, 12); float *w = (float *)(o + 12); u8 *ix = o + 12 + 4 * (M - 1);
    for (int t = 0; t < nslot[v]; t++) { u32 b = slot[v][t].b, pi = 0; for (u32 y = 0; y < cnb[c]; y++) if (cbones[c * pal + y] == b) { pi = y; break; }
      if (t < (int)M - 1) w[t] = slot[v][t].w; ix[t] = (u8)pi; }
    memcpy(o + 12 + 4 * M, in + 12, m->bpv - 12); }
  hcall(d->vb, BUF_Unlock, 1); hcall(m->vb, BUF_Unlock, 1);
  u32 id = buf_lock(d->ib); for (u32 i = 0; i < 3 * nf; i++) { if (mesh_ib32(d)) w32(id + 4 * i, newidx[i]); else w16(id + 2 * i, (u16)newidx[i]); } hcall(d->ib, BUF_Unlock, 1);
  u32 tab = heap_alloc(20 * (nc ? nc : 1), 1);
  for (u32 c = 0; c < nc; c++) { for (u32 i = cfs[c]; i < cfs[c] + cfc[c]; i++) w32(d->ab + 4 * i, c);
    u32 e = tab + 20 * c; w32(e, c); w32(e + 4, cfs[c]); w32(e + 8, cfc[c]); w32(e + 12, cvs[c]); w32(e + 16, cvc[c]); }
  mesh_set_attrtable(d, tab, nc); heap_free(tab);
  if (ppcombo) { u32 buf = xbuf_new(24 * nc + 4 * pal * nc), p = ((XBuf *)XG(buf, XK_BUF))->p;
    for (u32 c = 0; c < nc; c++) { u32 e = p + 24 * c, bl = p + 24 * nc + 4 * pal * c; w32(e, cattr[c]); w32(e + 4, cfs[c]); w32(e + 8, cfc[c]); w32(e + 12, cvs[c]); w32(e + 16, cvc[c]); w32(e + 20, bl);
      for (u32 y = 0; y < pal; y++) w32(bl + 4 * y, y < cnb[c] ? cbones[c * pal + y] : 0xFFFFFFFFu); }
    w32(ppcombo, buf); }
  if (pncombo) w32(pncombo, nc);
  if (pmaxinfl) w32(pmaxinfl, M);
  if (faceremap) for (u32 i = 0; i < nf; i++) w32(faceremap + 4 * i, fo[i]);
  if (adjout) { u32 *fi = malloc(4 * (nf + 1)); for (u32 i = 0; i < nf; i++) fi[fo[i]] = i; u32 a = adjin;
    if (!a) { a = heap_alloc(12 * (nf ? nf : 1), 0); mesh_adjacency(m, a); }
    for (u32 i = 0; i < nf; i++) for (int t = 0; t < 3; t++) { u32 n = r32(a + 4 * (3 * fo[i] + t)); w32(adjout + 4 * (3 * i + t), n == 0xFFFFFFFFu ? n : fi[n]); }
    if (!adjin) heap_free(a); free(fi); }
  if (ppvremap) { u32 b = xbuf_new(4 * nnv); memcpy(P(((XBuf *)XG(b, XK_BUF))->p), vinv, 4 * nnv); w32(ppvremap, b); }
  w32(ppmesh, d->h.g);
  if (dbg()) { gw_log("hd3dx ConvertToIndexedBlendedMesh nv %u -> %u, %u combos, max influences %u, fvf %x", nv, nnv, nc, M, ofvf); dump_mesh("  blend", d->h.g); }
  free(cnt); free(off); free(all); free(fill); free(slot); free(nslot); free(fv); free(fcombo); free(cattr); free(cbones); free(cnb); free(inc);
  free(fo); free(cfs); free(cfc); free(vmap); free(vinv); free(vcomb); free(cvs); free(cvc); free(newidx);
  skd_convert(da, 1);
  return 0;
}
static Skin *skin_new(u32 nv, u32 fvf, u32 nb) {
  if (!vt_skin) { static const VF f[] = {{"QueryInterface", 3, x_QI}, {"AddRef", 1, x_AddRef}, {"Release", 1, Sk_Release}, {"SetBoneInfluence", 5, Sk_SetBoneInfluence},
      {"SetBoneVertexInfluence", 4, Sk_SetBoneVertexInfluence}, {"GetNumBoneInfluences", 2, Sk_GetNumBoneInfluences}, {"GetBoneInfluence", 4, Sk_GetBoneInfluence},
      {"GetBoneVertexInfluence", 5, Sk_GetBoneVertexInfluence}, {"GetMaxVertexInfluences", 2, Sk_GetMaxVertexInfluences}, {"GetNumBones", 1, Sk_GetNumBones},
      {"FindBoneVertexInfluenceIndex", 4, Sk_FindBoneVertexInfluenceIndex}, {"GetMaxFaceInfluences", 4, Sk_GetMaxFaceInfluences}, {"SetMinBoneInfluence", 2, Sk_SetMinBoneInfluence},
      {"GetMinBoneInfluence", 1, Sk_GetMinBoneInfluence}, {"SetBoneName", 3, Sk_SetBoneName}, {"GetBoneName", 2, Sk_GetBoneName}, {"SetBoneOffsetMatrix", 3, Sk_SetBoneOffsetMatrix},
      {"GetBoneOffsetMatrix", 2, Sk_GetBoneOffsetMatrix}, {"SetFVF", 2, Sk_SetFVF}, {"SetDeclaration", 2, Sk_SetDeclaration}, {"GetFVF", 1, Sk_GetFVF},
      {"GetDeclaration", 2, Sk_GetDeclaration}, {"UpdateSkinnedMesh", 5, Sk_UpdateSkinnedMesh}, {"ConvertToIndexedBlendedMesh", 12, Sk_ConvertToIndexedBlendedMesh}, {NULL, 0, NULL}};
    vt_skin = x_make_vt("ID3DXSkinInfo", IF_SKIN, f); }
  Skin *s = xo_new(XK_SKIN, vt_skin, sizeof(Skin)); s->nv = nv; s->nb = nb; skin_set_fvf(s, fvf); s->b = calloc(nb ? nb : 1, sizeof(SBone));
  for (u32 i = 0; i < nb; i++) { s->b[i].goff = heap_alloc(64, 1); MX id; mx_ident(&id); mx_wr(s->b[i].goff, &id); }
  return s;
}

// ---------------- keyframed animation sets ----------------
typedef struct { float t; float v[4]; } AKey;
typedef struct { char *name; AKey *s, *r, *t; int ns, nr, nt; } AAnim;
typedef struct { XO h; char *name; u32 gname; double tps; int playback; AAnim *a; int na, cap; u32 *gnames; } ASet;
static u32 vt_aset, vt_actrl;
static ASet *AST(void) { return XG(ARG(0), XK_ASET); }
static double aset_period(ASet *s) {
  float last = 0; for (int i = 0; i < s->na; i++) { AAnim *a = &s->a[i];
    if (a->ns && a->s[a->ns - 1].t > last) last = a->s[a->ns - 1].t; if (a->nr && a->r[a->nr - 1].t > last) last = a->r[a->nr - 1].t; if (a->nt && a->t[a->nt - 1].t > last) last = a->t[a->nt - 1].t; }
  return last / s->tps;
}
static double aset_periodic(ASet *s, double pos) {
  double per = aset_period(s); if (per <= 0) return 0;
  if (s->playback == 1) return pos < 0 ? 0 : pos > per ? per : pos;   // ONCE
  if (s->playback == 2) { double c = fmod(fabs(pos), 2 * per); return c > per ? 2 * per - c : c; }   // PINGPONG
  double r = fmod(pos, per); if (r < 0) r += per; return r;
}
static QT qslerp(QT a, QT b, float t) {   // D3DXQuaternionSlerp
  float d = a.x * b.x + a.y * b.y + a.z * b.z + a.w * b.w, sgn = 1.0f; if (d < 0) { d = -d; sgn = -1.0f; }
  float k0, k1;
  if (1.0f - d > 0.001f) { float th = acosf(d), s = sinf(th); k0 = sinf((1.0f - t) * th) / s; k1 = sinf(t * th) / s; } else { k0 = 1.0f - t; k1 = t; }
  k1 *= sgn; QT r = {k0 * a.x + k1 * b.x, k0 * a.y + k1 * b.y, k0 * a.z + k1 * b.z, k0 * a.w + k1 * b.w}; return r;
}
static void key_interp(const AKey *k, int n, float t, float *out, int rot) {
  if (!n) { if (rot) { out[0] = out[1] = out[2] = 0; out[3] = 1; } else if (rot < 0) {} return; }
  if (n == 1 || t <= k[0].t) { memcpy(out, k[0].v, rot ? 16 : 12); return; }
  if (t >= k[n - 1].t) { memcpy(out, k[n - 1].v, rot ? 16 : 12); return; }
  int lo = 0, hi = n - 1; while (hi - lo > 1) { int mid = (lo + hi) / 2; if (k[mid].t <= t) lo = mid; else hi = mid; }
  float f = (t - k[lo].t) / (k[hi].t - k[lo].t);
  if (rot) { QT a = {k[lo].v[0], k[lo].v[1], k[lo].v[2], k[lo].v[3]}, b = {k[hi].v[0], k[hi].v[1], k[hi].v[2], k[hi].v[3]}; QT q = qslerp(a, b, f); memcpy(out, &q, 16); }
  else for (int i = 0; i < 3; i++) out[i] = k[lo].v[i] + f * (k[hi].v[i] - k[lo].v[i]);
}
static void aset_srt(ASet *s, int ai, double pos, float *S, float *R, float *T) {
  AAnim *a = &s->a[ai]; float t = (float)(pos * s->tps);
  S[0] = S[1] = S[2] = 1; T[0] = T[1] = T[2] = 0; R[0] = R[1] = R[2] = 0; R[3] = 1;
  if (a->ns) key_interp(a->s, a->ns, t, S, 0); if (a->nr) { key_interp(a->r, a->nr, t, R, 1); R[0] = -R[0]; R[1] = -R[1]; R[2] = -R[2]; }   // keys hold the conjugate
  if (a->nt) key_interp(a->t, a->nt, t, T, 0);
}
static double argd(int i) { double d; memcpy(&d, P(g_esp + 4 + 4 * i), 8); return d; }
static u32 As_Release(void) { ASet *s = AST(); if (--s->h.ref > 0) return s->h.ref;
  for (int i = 0; i < s->na; i++) { free(s->a[i].name); free(s->a[i].s); free(s->a[i].r); free(s->a[i].t); if (s->gnames && s->gnames[i]) heap_free(s->gnames[i]); }
  free(s->a); free(s->gnames); free(s->name); heap_free(s->gname); xo_free(&s->h); return 0; }
static u32 As_GetName(void) { return AST()->gname; }
static u32 As_GetPeriod(void) { fpu_push(aset_period(AST())); return 0; }
static u32 As_GetPeriodicPosition(void) { ASet *s = AST(); fpu_push(aset_periodic(s, argd(1))); return 0; }
static u32 As_GetNumAnimations(void) { return AST()->na; }
static u32 As_GetAnimationNameByIndex(void) { ASet *s = AST(); u32 i = ARG(1); if (i >= (u32)s->na) return D3DERR_INVALIDCALL;
  if (!s->gnames) s->gnames = calloc(s->cap ? s->cap : 1, 4); if (!s->gnames[i]) s->gnames[i] = gstrdup(s->a[i].name); w32(ARG(2), s->gnames[i]); return 0; }
static int aset_find(ASet *s, const char *n) { for (int i = 0; i < s->na; i++) if (!strcmp(s->a[i].name, n)) return i; return -1; }
static u32 As_GetAnimationIndexByName(void) { ASet *s = AST(); int i = aset_find(s, (char *)P(ARG(1))); if (i < 0) return 0x88760866u /* D3DERR_NOTFOUND */; w32(ARG(2), i); return 0; }
static u32 As_GetSRT(void) {
  ASet *s = AST(); double pos = argd(1); u32 ai = ARG(3); if (ai >= (u32)s->na) return D3DERR_INVALIDCALL;
  float S[3], R[4], T[3]; aset_srt(s, ai, pos, S, R, T);
  if (ARG(4)) memcpy(P(ARG(4)), S, 12); if (ARG(5)) memcpy(P(ARG(5)), R, 16); if (ARG(6)) memcpy(P(ARG(6)), T, 12);
  if (dbg() > 1) gw_log("hd3dx GetSRT t=%g S=[%g %g %g] R=[%g %g %g %g] T=[%g %g %g]", pos, S[0], S[1], S[2], R[0], R[1], R[2], R[3], T[0], T[1], T[2]);
  return 0;
}
static u32 As_GetCallback(void) { return 0x88760866u; }
static u32 As_GetPlaybackType(void) { return AST()->playback; }
static u32 As_GetSourceTicksPerSecond(void) { fpu_push(AST()->tps); return 0; }
static u32 As_GetNumScaleKeys(void) { ASet *s = AST(); return ARG(1) < (u32)s->na ? (u32)s->a[ARG(1)].ns : 0; }
static u32 As_GetNumRotationKeys(void) { ASet *s = AST(); return ARG(1) < (u32)s->na ? (u32)s->a[ARG(1)].nr : 0; }
static u32 As_GetNumTranslationKeys(void) { ASet *s = AST(); return ARG(1) < (u32)s->na ? (u32)s->a[ARG(1)].nt : 0; }
static u32 keys_out(AKey *k, int n, u32 out, int rot) { for (int i = 0; i < n; i++) { u32 e = out + (rot ? 20 : 16) * i; wf(e, k[i].t); memcpy(P(e + 4), k[i].v, rot ? 16 : 12); } return 0; }
static u32 As_GetScaleKeys(void) { ASet *s = AST(); if (ARG(1) >= (u32)s->na) return D3DERR_INVALIDCALL; return keys_out(s->a[ARG(1)].s, s->a[ARG(1)].ns, ARG(2), 0); }
static u32 As_GetRotationKeys(void) { ASet *s = AST(); if (ARG(1) >= (u32)s->na) return D3DERR_INVALIDCALL; return keys_out(s->a[ARG(1)].r, s->a[ARG(1)].nr, ARG(2), 1); }
static u32 As_GetTranslationKeys(void) { ASet *s = AST(); if (ARG(1) >= (u32)s->na) return D3DERR_INVALIDCALL; return keys_out(s->a[ARG(1)].t, s->a[ARG(1)].nt, ARG(2), 0); }
static u32 As_GetNumCallbackKeys(void) { return 0; }
static int aset_add(ASet *s, const char *name) {
  if (s->na == s->cap) { s->cap = s->cap ? 2 * s->cap : 16; s->a = realloc(s->a, sizeof(AAnim) * s->cap); if (s->gnames) { s->gnames = realloc(s->gnames, 4 * s->cap); memset(s->gnames + s->na, 0, 4 * (s->cap - s->na)); } }
  AAnim *a = &s->a[s->na]; memset(a, 0, sizeof *a); a->name = strdup(name ? name : ""); return s->na++;
}
static AKey *keys_in(u32 p, int n, int rot) { if (!n || !p) return NULL; AKey *k = calloc(n, sizeof(AKey)); for (int i = 0; i < n; i++) { u32 e = p + (rot ? 20 : 16) * i; k[i].t = rf(e); memcpy(k[i].v, P(e + 4), rot ? 16 : 12); } return k; }
static u32 As_RegisterAnimationSRTKeys(void) {
  ASet *s = AST(); int i = aset_add(s, (char *)P(ARG(1))); AAnim *a = &s->a[i];
  a->ns = ARG(2); a->nr = ARG(3); a->nt = ARG(4); a->s = keys_in(ARG(5), a->ns, 0); a->r = keys_in(ARG(6), a->nr, 1); a->t = keys_in(ARG(7), a->nt, 0);
  if (ARG(8)) w32(ARG(8), i); return 0;
}
static void aset_vt(void) {
  if (vt_aset) return;
  static const VF f[] = {{"QueryInterface", 3, x_QI}, {"AddRef", 1, x_AddRef}, {"Release", 1, As_Release}, {"GetName", 1, As_GetName}, {"GetPeriod", 1, As_GetPeriod},
    {"GetPeriodicPosition", 3, As_GetPeriodicPosition}, {"GetNumAnimations", 1, As_GetNumAnimations}, {"GetAnimationNameByIndex", 3, As_GetAnimationNameByIndex},
    {"GetAnimationIndexByName", 3, As_GetAnimationIndexByName}, {"GetSRT", 7, As_GetSRT}, {"GetCallback", 6, As_GetCallback}, {"GetPlaybackType", 1, As_GetPlaybackType},
    {"GetSourceTicksPerSecond", 1, As_GetSourceTicksPerSecond}, {"GetNumScaleKeys", 2, As_GetNumScaleKeys}, {"GetScaleKeys", 3, As_GetScaleKeys},
    {"GetNumRotationKeys", 2, As_GetNumRotationKeys}, {"GetRotationKeys", 3, As_GetRotationKeys}, {"GetNumTranslationKeys", 2, As_GetNumTranslationKeys},
    {"GetTranslationKeys", 3, As_GetTranslationKeys}, {"GetNumCallbackKeys", 1, As_GetNumCallbackKeys}, {"RegisterAnimationSRTKeys", 9, As_RegisterAnimationSRTKeys}, {NULL, 0, NULL}};
  vt_aset = x_make_vt("ID3DXKeyframedAnimationSet", IF_ASET, f);
}
static ASet *aset_new(const char *name, double tps) { aset_vt(); ASet *s = xo_new(XK_ASET, vt_aset, sizeof(ASet)); s->name = strdup(name ? name : ""); s->gname = gstrdup(s->name); s->tps = tps; return s; }

// ---------------- animation controller ----------------
typedef struct { char *name; u32 mat, s, r, t; } AOut;
typedef struct { u32 set; float speed, weight; double pos; int enable; u32 prio; } Track;
typedef struct { XO h; AOut *out; int nout, maxout; u32 *sets; int nsets, maxsets; Track *tr; int maxtr, maxev; double time; float pblend; } ACtrl;
static ACtrl *ACT(void) { return XG(ARG(0), XK_ACTRL); }
static void actrl_vt(void);
static ACtrl *actrl_new(int maxout, int maxsets, int maxtr, int maxev) {
  actrl_vt(); ACtrl *c = xo_new(XK_ACTRL, vt_actrl, sizeof(ACtrl)); c->maxout = maxout; c->maxsets = maxsets; c->maxtr = maxtr; c->maxev = maxev;
  c->out = calloc(maxout ? maxout : 1, sizeof(AOut)); c->sets = calloc(maxsets ? maxsets : 1, 4); c->tr = calloc(maxtr ? maxtr : 1, sizeof(Track));
  for (int i = 0; i < maxtr; i++) { c->tr[i].speed = 1; c->tr[i].weight = 1; } return c;
}
static u32 Ac_Release(void) { ACtrl *c = ACT(); if (--c->h.ref > 0) return c->h.ref;
  for (int i = 0; i < c->nsets; i++) hcall(c->sets[i], RS_Release, 1); for (int i = 0; i < c->maxtr; i++) if (c->tr[i].set) hcall(c->tr[i].set, RS_Release, 1);
  for (int i = 0; i < c->nout; i++) free(c->out[i].name); free(c->out); free(c->sets); free(c->tr); xo_free(&c->h); return 0; }
static u32 Ac_GetMaxNumAnimationOutputs(void) { return ACT()->maxout; }
static u32 Ac_GetMaxNumAnimationSets(void) { return ACT()->maxsets; }
static u32 Ac_GetMaxNumTracks(void) { return ACT()->maxtr; }
static u32 Ac_GetMaxNumEvents(void) { return ACT()->maxev; }
static u32 Ac_RegisterAnimationOutput(void) {
  ACtrl *c = ACT(); if (c->nout >= c->maxout) return D3DERR_INVALIDCALL;
  AOut *o = &c->out[c->nout++]; o->name = strdup((char *)P(ARG(1))); o->mat = ARG(2); o->s = ARG(3); o->r = ARG(4); o->t = ARG(5);
  if (dbg()) { trouts = realloc(trouts, sizeof(TrOut) * (ntrouts + 1)); trouts[ntrouts].ctrl = ARG(0); trouts[ntrouts].mat = ARG(2); snprintf(trouts[ntrouts].name, 48, "%s", o->name); ntrouts++; }
  return 0;
}
static u32 Ac_RegisterAnimationSet(void) { ACtrl *c = ACT(); if (c->nsets >= c->maxsets) return D3DERR_INVALIDCALL; hcall(ARG(1), RS_AddRef, 1); c->sets[c->nsets++] = ARG(1);
  if (dbg() > 1) gw_log("hd3dx RegisterAnimationSet '%s'", ((ASet *)XG(ARG(1), XK_ASET))->name); return 0; }
static u32 Ac_UnregisterAnimationSet(void) { ACtrl *c = ACT(); for (int i = 0; i < c->nsets; i++) if (c->sets[i] == ARG(1)) { memmove(c->sets + i, c->sets + i + 1, 4 * (c->nsets - i - 1)); c->nsets--; hcall(ARG(1), RS_Release, 1); return 0; } return D3DERR_INVALIDCALL; }
static u32 Ac_GetNumAnimationSets(void) { return ACT()->nsets; }
static u32 Ac_GetAnimationSet(void) { ACtrl *c = ACT(); u32 i = ARG(1); if (i >= (u32)c->nsets) { w32(ARG(2), 0); return D3DERR_INVALIDCALL; } hcall(c->sets[i], RS_AddRef, 1); w32(ARG(2), c->sets[i]);
  if (dbg() > 1) gw_log("hd3dx GetAnimationSet %u '%s'", i, ((ASet *)XG(c->sets[i], XK_ASET))->name); return 0; }
static u32 Ac_GetAnimationSetByName(void) { ACtrl *c = ACT(); const char *n = (char *)P(ARG(1));
  for (int i = 0; i < c->nsets; i++) if (!strcmp(((ASet *)XG(c->sets[i], XK_ASET))->name, n)) { hcall(c->sets[i], RS_AddRef, 1); w32(ARG(2), c->sets[i]); return 0; }
  w32(ARG(2), 0); return 0x88760866u; }
static void actrl_apply(ACtrl *c) {
  for (int o = 0; o < c->nout; o++) {
    AOut *out = &c->out[o]; float S[3] = {0, 0, 0}, T[3] = {0, 0, 0}; QT R = {0, 0, 0, 1}; float wsum = 0; int any = 0;
    for (int k = 0; k < c->maxtr; k++) { Track *t = &c->tr[k]; if (!t->enable || !t->set) continue;
      ASet *s = XG(t->set, XK_ASET); int ai = aset_find(s, out->name); if (ai < 0) continue;
      float s3[3], r4[4], t3[3]; double pp = aset_periodic(s, t->pos); aset_srt(s, ai, pp, s3, r4, t3);
      if (dbg() > 1) gw_log("hd3dx GetSRT t=%g S=[%g %g %g] R=[%g %g %g %g] T=[%g %g %g]", pp, s3[0], s3[1], s3[2], r4[0], r4[1], r4[2], r4[3], t3[0], t3[1], t3[2]);
      if (!any) { memcpy(S, s3, 12); memcpy(T, t3, 12); memcpy(&R, r4, 16); wsum = t->weight; any = 1; continue; }
      float w = t->weight, f = w / (wsum + w); QT q = {r4[0], r4[1], r4[2], r4[3]};   // weighted blend of further tracks
      for (int i = 0; i < 3; i++) { S[i] += f * (s3[i] - S[i]); T[i] += f * (t3[i] - T[i]); } R = qslerp(R, q, f); wsum += w;
      any++; }
    if (!any) continue;
    if (any > 1) { static int warned; if (!warned++) gw_log("d3dx: animation blending of several tracks is approximate"); }
    if (out->mat) { MX m; mx_srt(&m, S, R, T); mx_wr(out->mat, &m); }
    if (out->s) memcpy(P(out->s), S, 12); if (out->r) memcpy(P(out->r), &R, 16); if (out->t) memcpy(P(out->t), T, 12);
  }
}
static u32 Ac_AdvanceTime(void) {
  ACtrl *c = ACT(); double dt = argd(1); c->time += dt;
  for (int k = 0; k < c->maxtr; k++) if (c->tr[k].enable) c->tr[k].pos += dt * c->tr[k].speed;
  actrl_apply(c);
  if (dbg() && ntrouts) { static int n; if (n++ < 400) dump_outputs(ARG(0), c->tr[0].pos); }
  return 0;
}
static u32 Ac_ResetTime(void) { ACT()->time = 0; return 0; }
static u32 Ac_GetTime(void) { fpu_push(ACT()->time); return 0; }
static Track *trk(ACtrl *c, u32 i) { return i < (u32)c->maxtr ? &c->tr[i] : NULL; }
static u32 Ac_SetTrackAnimationSet(void) { ACtrl *c = ACT(); Track *t = trk(c, ARG(1)); if (!t) return D3DERR_INVALIDCALL; if (ARG(2)) hcall(ARG(2), RS_AddRef, 1); if (t->set) hcall(t->set, RS_Release, 1); t->set = ARG(2); return 0; }
static u32 Ac_GetTrackAnimationSet(void) { ACtrl *c = ACT(); Track *t = trk(c, ARG(1)); if (!t) return D3DERR_INVALIDCALL; if (t->set) hcall(t->set, RS_AddRef, 1); w32(ARG(2), t->set); return 0; }
static u32 Ac_SetTrackPriority(void) { Track *t = trk(ACT(), ARG(1)); if (!t) return D3DERR_INVALIDCALL; t->prio = ARG(2); return 0; }
static u32 Ac_SetTrackSpeed(void) { Track *t = trk(ACT(), ARG(1)); if (!t) return D3DERR_INVALIDCALL; t->speed = rf(g_esp + 12); return 0; }
static u32 Ac_SetTrackWeight(void) { Track *t = trk(ACT(), ARG(1)); if (!t) return D3DERR_INVALIDCALL; t->weight = rf(g_esp + 12); return 0; }
static u32 Ac_SetTrackPosition(void) { Track *t = trk(ACT(), ARG(1)); if (!t) return D3DERR_INVALIDCALL; t->pos = argd(2); return 0; }
static u32 Ac_SetTrackEnable(void) { Track *t = trk(ACT(), ARG(1)); if (!t) return D3DERR_INVALIDCALL; t->enable = ARG(2) != 0; return 0; }
static u32 Ac_SetTrackDesc(void) { Track *t = trk(ACT(), ARG(1)); u32 d = ARG(2); if (!t || !d) return D3DERR_INVALIDCALL;
  t->prio = r32(d); t->weight = rf(d + 4); t->speed = rf(d + 8); memcpy(&t->pos, P(d + 16), 8); t->enable = r32(d + 24) != 0; return 0; }
static u32 Ac_GetTrackDesc(void) { Track *t = trk(ACT(), ARG(1)); u32 d = ARG(2); if (!t || !d) return D3DERR_INVALIDCALL;
  w32(d, t->prio); wf(d + 4, t->weight); wf(d + 8, t->speed); w32(d + 12, 0); memcpy(P(d + 16), &t->pos, 8); w32(d + 24, t->enable); return 0; }
static u32 Ac_SetPriorityBlend(void) { ACT()->pblend = rf(g_esp + 8); return 0; }
static u32 Ac_GetPriorityBlend(void) { fpu_push(ACT()->pblend); return 0; }
static u32 Ac_Zero(void) { return 0; }
static u32 Ac_Clone(void) {
  ACtrl *c = ACT(); ACtrl *d = actrl_new(ARG(1), ARG(2), ARG(3), ARG(4));
  for (int i = 0; i < c->nout && i < d->maxout; i++) { d->out[i] = c->out[i]; d->out[i].name = strdup(c->out[i].name); d->nout++; }
  for (int i = 0; i < c->nsets && i < d->maxsets; i++) { hcall(c->sets[i], RS_AddRef, 1); d->sets[d->nsets++] = c->sets[i]; }
  for (int i = 0; i < c->maxtr && i < d->maxtr; i++) { d->tr[i] = c->tr[i]; if (d->tr[i].set) hcall(d->tr[i].set, RS_AddRef, 1); }
  d->time = c->time; d->pblend = c->pblend; w32(ARG(5), d->h.g); return 0;
}
static void actrl_vt(void) {
  if (vt_actrl) return;
  static const VF f[] = {{"QueryInterface", 3, x_QI}, {"AddRef", 1, x_AddRef}, {"Release", 1, Ac_Release}, {"GetMaxNumAnimationOutputs", 1, Ac_GetMaxNumAnimationOutputs},
    {"GetMaxNumAnimationSets", 1, Ac_GetMaxNumAnimationSets}, {"GetMaxNumTracks", 1, Ac_GetMaxNumTracks}, {"GetMaxNumEvents", 1, Ac_GetMaxNumEvents},
    {"RegisterAnimationOutput", 6, Ac_RegisterAnimationOutput}, {"RegisterAnimationSet", 2, Ac_RegisterAnimationSet}, {"UnregisterAnimationSet", 2, Ac_UnregisterAnimationSet},
    {"GetNumAnimationSets", 1, Ac_GetNumAnimationSets}, {"GetAnimationSet", 3, Ac_GetAnimationSet}, {"GetAnimationSetByName", 3, Ac_GetAnimationSetByName},
    {"AdvanceTime", 4, Ac_AdvanceTime}, {"ResetTime", 1, Ac_ResetTime}, {"GetTime", 1, Ac_GetTime}, {"SetTrackAnimationSet", 3, Ac_SetTrackAnimationSet},
    {"GetTrackAnimationSet", 3, Ac_GetTrackAnimationSet}, {"SetTrackPriority", 3, Ac_SetTrackPriority}, {"SetTrackSpeed", 3, Ac_SetTrackSpeed},
    {"SetTrackWeight", 3, Ac_SetTrackWeight}, {"SetTrackPosition", 4, Ac_SetTrackPosition}, {"SetTrackEnable", 3, Ac_SetTrackEnable}, {"SetTrackDesc", 3, Ac_SetTrackDesc},
    {"GetTrackDesc", 3, Ac_GetTrackDesc}, {"SetPriorityBlend", 2, Ac_SetPriorityBlend}, {"GetPriorityBlend", 1, Ac_GetPriorityBlend},
    {"UnkeyEvent", 2, Ac_Zero}, {"UnkeyAllTrackEvents", 2, Ac_Zero}, {"UnkeyAllPriorityBlends", 1, Ac_Zero}, {"CloneAnimationController", 6, Ac_Clone}, {NULL, 0, NULL}};
  vt_actrl = x_make_vt("ID3DXAnimationController", IF_ACTRL, f);
}

// ---------------- D3DXLoadMeshHierarchyFromX* ----------------
typedef struct { XNode *root; u32 dev, opts, alloc; int err; double tps; XNode **mats; int nmats; int gm; } XLoad;   // gm: the mesh is Microsoft's own object (fast model loading, see fastx)
static XNode *find_material(XLoad *L, const char *name) { for (int i = 0; i < L->nmats; i++) if (L->mats[i]->name && !strcmp(L->mats[i]->name, name)) return L->mats[i]; return NULL; }
static u32 col255(float f) { if (f <= 0) return 0; if (f >= 1) return 255; return (u32)(f * 255.0f + 0.5f); }
static void x_matrix(XNode *n, MX *m) { XR r = {n, 0}; for (int i = 0; i < 16; i++) (&m->m[0][0])[i] = xr_f(&r); }
static u32 fastx_create; static int x_gm;   // D3DXCreateMeshFVF in the original DLL
static u32 x_mesh(XLoad *L, XNode *mn, u32 frame, u32 *mclist_tail) {
  XR r = {mn, 0}; u32 npos = xr_u(&r); float *pos = malloc(12 * (npos ? npos : 1)); for (u32 i = 0; i < 3 * npos; i++) pos[i] = xr_f(&r);
  u32 nface = xr_u(&r); u32 *fcnt = malloc(4 * (nface ? nface : 1)); u32 *fidx = NULL; u32 nfi = 0, ntri = 0;
  for (u32 f = 0; f < nface; f++) { u32 c = xr_u(&r); fcnt[f] = c; fidx = realloc(fidx, 4 * (nfi + c + 1)); for (u32 k = 0; k < c; k++) fidx[nfi + k] = xr_u(&r); nfi += c; if (c >= 3) ntri += c - 2; }
  if (!xr_ok(&r)) { gw_log("d3dx .x: truncated Mesh"); }
  XNode *nn = xn_child(mn, "MeshNormals"), *tc = xn_child(mn, "MeshTextureCoords"), *vc = xn_child(mn, "MeshVertexColors"), *ml = xn_child(mn, "MeshMaterialList");
  // FVFData {fvf; n; dwords[n]}: per-vertex data for the FVF's components other than position (seen in the Mycenae
  // map meshes: fvf 0x102 = one set of 2D texture coordinates, 2 dwords per position, and no MeshTextureCoords).
  // Only that layout is handled; anything else stops with the values so it can be added.
  XNode *fd = xn_child(mn, "FVFData"); float *fduv = NULL;
  if (fd) { XR q = {fd, 0}; u32 ffvf = xr_u(&q), nd = xr_u(&q);
    if ((ffvf & ~0x0002u) == 0x0100u && npos && nd == 2 * npos) { fduv = malloc(8 * npos); for (u32 i = 0; i < 2 * npos; i++) fduv[i] = xr_f(&q); }
    else gw_fatal("d3dx unimplemented .x FVFData layout fvf=%08x dwords=%u for %u positions", ffvf, nd, npos); }
  for (int i = 0; i < mn->nkid; i++) { const char *t = mn->kid[i]->type; if (t && (!strcmp(t, "DeclData") || !strcmp(t, "VertexDuplicationIndices") || !strcmp(t, "EffectInstance")))
      gw_fatal("d3dx unimplemented .x mesh child %s", t); }
  float *nrm = NULL; u32 nnrm = 0, *nfidx = NULL;
  if (nn) { XR q = {nn, 0}; nnrm = xr_u(&q); nrm = malloc(12 * (nnrm ? nnrm : 1)); for (u32 i = 0; i < 3 * nnrm; i++) nrm[i] = xr_f(&q);
    u32 nnf = xr_u(&q); nfidx = malloc(4 * (nfi ? nfi : 1)); u32 o = 0;
    for (u32 f = 0; f < nnf && f < nface; f++) { u32 c = xr_u(&q); for (u32 k = 0; k < c; k++) { u32 v = xr_u(&q); if (k < fcnt[f]) nfidx[o + k] = v; } o += fcnt[f]; }
    for (; o < nfi; o++) nfidx[o] = 0; }
  float *uv = NULL; if (!tc && fduv) { uv = fduv; fduv = NULL; } if (tc) { XR q = {tc, 0}; u32 n = xr_u(&q); uv = calloc(2 * (npos ? npos : 1), 4); for (u32 i = 0; i < n; i++) { float u = xr_f(&q), v = xr_f(&q); if (i < npos) { uv[2 * i] = u; uv[2 * i + 1] = v; } } }
  u32 *col = NULL; if (vc) { XR q = {vc, 0}; u32 n = xr_u(&q); col = calloc(npos ? npos : 1, 4); for (u32 i = 0; i < npos; i++) col[i] = 0xFFFFFFFFu;
    for (u32 i = 0; i < n; i++) { u32 ix = xr_u(&q); float cr = xr_f(&q), cg = xr_f(&q), cb = xr_f(&q), ca = xr_f(&q); if (ix < npos) col[ix] = col255(ca) << 24 | col255(cr) << 16 | col255(cg) << 8 | col255(cb); } }
  // materials
  u32 nmat = 0, *fattr = calloc(nface ? nface : 1, 4); XNode **mats = NULL;
  if (ml) { XR q = {ml, 0}; nmat = xr_u(&q); u32 nfa = xr_u(&q); u32 last = 0; for (u32 f = 0; f < nfa; f++) { u32 a = xr_u(&q); if (f < nface) fattr[f] = a; last = a; } for (u32 f = nfa; f < nface; f++) fattr[f] = last;
    mats = calloc(nmat ? nmat : 1, sizeof(XNode *)); u32 k = 0;
    for (int i = 0; i < ml->nkid && k < nmat; i++) { XNode *c = ml->kid[i]; if (!c->type) mats[k++] = c->name ? find_material(L, c->name) : NULL; else if (!strcmp(c->type, "Material")) mats[k++] = c; } }
  // vertices: one per (position, normal) pair, first use keeps the position's slot
  free(fduv);   // MeshTextureCoords wins when both are present
  u32 fvf = 0x2 | (nn ? 0x10 : 0) | (vc ? 0x40 : 0) | (tc || uv ? 0x100 : 0);
  u32 nv = npos, capv = npos + 16; u32 *vpos = malloc(4 * capv), *vnrm = malloc(4 * capv), *next = malloc(4 * capv);
  for (u32 i = 0; i < npos; i++) { vpos[i] = i; vnrm[i] = 0xFFFFFFFFu; next[i] = 0xFFFFFFFFu; }
  u32 *cv = malloc(4 * (nfi ? nfi : 1));
  for (u32 c = 0; c < nfi; c++) { u32 p = fidx[c]; if (p >= npos) { gw_log("d3dx .x: face index %u out of range", p); p = 0; }
    if (!nn) { cv[c] = p; continue; } u32 n = nfidx[c];
    if (vnrm[p] == 0xFFFFFFFFu) { vnrm[p] = n; cv[c] = p; continue; }
    u32 v = p, prev = p; for (; v != 0xFFFFFFFFu; prev = v, v = next[v]) if (vnrm[v] == n || (n < nnrm && vnrm[v] < nnrm && nrm[3 * n] == nrm[3 * vnrm[v]] && nrm[3 * n + 1] == nrm[3 * vnrm[v] + 1] && nrm[3 * n + 2] == nrm[3 * vnrm[v] + 2])) break;   // same normal value (-0 == 0)
    if (v == 0xFFFFFFFFu) { if (nv == capv) { capv *= 2; vpos = realloc(vpos, 4 * capv); vnrm = realloc(vnrm, 4 * capv); next = realloc(next, 4 * capv); }
      v = nv++; vpos[v] = p; vnrm[v] = n; next[v] = 0xFFFFFFFFu; next[prev] = v; }
    cv[c] = v; }
  Mesh *m = NULL; u32 gmesh, bpv, ib32, vb, ib, abuf, lk = 0;
  if (L->gm) { lk = heap_alloc(16, 1); u32 r = gcall(fastx_create, 6, ntri, nv, L->opts, fvf, L->dev, lk); 
    if (!r) { gmesh = r32(lk); bpv = vcall(gmesh, 8, 1); ib32 = vcall(gmesh, 9, 1) & 1; vb = ib = abuf = 0;
      if (!(r = vcall(gmesh, 15, 3, 0, lk))) { vb = r32(lk); if (!(r = vcall(gmesh, 17, 3, 0, lk))) { ib = r32(lk); if (!(r = vcall(gmesh, 24, 3, 0, lk))) abuf = r32(lk); else vcall(gmesh, 18, 1); } if (r) vcall(gmesh, 16, 1); }
      if (r) vcall(gmesh, 2, 1); }
    if (r) { gw_log("fast models: no mesh %08x (faces %u, vertices %u)", r, ntri, nv); heap_free(lk); L->err = r; free(pos); free(fcnt); free(fidx); free(nrm); free(nfidx); free(uv); free(col); free(fattr); free(mats); free(vpos); free(vnrm); free(next); free(cv); return 0; } }
  else { mesh_vt(); m = mesh_new(L->dev, L->opts, fvf, nv, ntri); gmesh = m->h.g; bpv = m->bpv; ib32 = mesh_ib32(m); abuf = m->ab; vb = buf_lock(m->vb); ib = 0; }
  for (u32 v = 0; v < nv; v++) { u32 o = vb + bpv * v, p = vpos[v]; wf(o, pos[3 * p]); wf(o + 4, pos[3 * p + 1]); wf(o + 8, pos[3 * p + 2]); o += 12;
    if (nn) { u32 n = vnrm[v]; if (n < nnrm) { wf(o, nrm[3 * n]); wf(o + 4, nrm[3 * n + 1]); wf(o + 8, nrm[3 * n + 2]); } else { wf(o, 0); wf(o + 4, 0); wf(o + 8, 0); } o += 12; }
    if (vc) { w32(o, col[p]); o += 4; }
    if (uv) { wf(o, uv[2 * p]); wf(o + 4, uv[2 * p + 1]); o += 8; } }
  if (m) { hcall(m->vb, BUF_Unlock, 1); ib = buf_lock(m->ib); }
  u32 t = 0, c0 = 0;
  for (u32 f = 0; f < nface; f++) { u32 c = fcnt[f];
    for (u32 k = 1; k + 1 < c; k++) { u32 tri[3] = {cv[c0], cv[c0 + k], cv[c0 + k + 1]};
      for (int j = 0; j < 3; j++) { if (ib32) w32(ib + 4 * (3 * t + j), tri[j]); else w16(ib + 2 * (3 * t + j), (u16)tri[j]); }
      w32(abuf + 4 * t, fattr[f]); t++; }
    c0 += c; }
  // adjacency, attribute sort (vertices kept), then hand it to the game's allocator
  u32 adj = heap_alloc(12 * (ntri ? ntri : 1), 0);
  if (m) { hcall(m->ib, BUF_Unlock, 1); mesh_adjacency(m, adj); mesh_optimize(m, m, 0x32000000, adj, adj, 0, NULL); }
  else { vcall(gmesh, 25, 1); vcall(gmesh, 18, 1); vcall(gmesh, 16, 1); vcall(gmesh, 22, 3, 0, adj); vcall(gmesh, 27, 6, 0x32000000, adj, adj, 0, 0); heap_free(lk); }   // the original's own order and calls
  u32 nm = nmat ? nmat : 1; u32 gmat = heap_alloc(72 * nm, 1), geff = heap_alloc(12 * nm, 1); u32 *texs = calloc(nm, 4);
  for (u32 i = 0; i < nm; i++) { u32 g = gmat + 72 * i; XNode *mt = i < nmat ? mats[i] : NULL;
    if (!mt) { wf(g, 0.5f); wf(g + 4, 0.5f); wf(g + 8, 0.5f); wf(g + 12, 1); wf(g + 32, 0.5f); wf(g + 36, 0.5f); wf(g + 40, 0.5f); wf(g + 44, 1); continue; }
    XR q = {mt, 0}; float d[4]; for (int k = 0; k < 4; k++) d[k] = xr_f(&q); float pw = xr_f(&q), sp[3], em[3]; for (int k = 0; k < 3; k++) sp[k] = xr_f(&q); for (int k = 0; k < 3; k++) em[k] = xr_f(&q);
    for (int k = 0; k < 4; k++) wf(g + 4 * k, d[k]);
    wf(g + 28, 1);   // Ambient alpha: 1, as the original writes it
    for (int k = 0; k < 3; k++) wf(g + 32 + 4 * k, sp[k]); wf(g + 44, 1); for (int k = 0; k < 3; k++) wf(g + 48 + 4 * k, em[k]); wf(g + 60, 1); wf(g + 64, pw);
    XNode *tf = xn_child(mt, "TextureFilename"); if (!tf) tf = xn_child(mt, "TextureFileName");
    if (tf && tf->nstr) { texs[i] = gstrdup(tf->str[0]); w32(g + 68, texs[i]); } }
  u32 gname = gstrdup(mn->name ? mn->name : ""), md = heap_alloc(8, 1), pp = heap_alloc(4, 1);
  w32(md, 1); w32(md + 4, gmesh);
  if (dbg()) { gw_log("hd3dx CreateMeshContainer name=%s nmat=%u", mn->name ? mn->name : "", nm); dump_mesh("  in", gmesh); log_adj(adj, ntri); }
  // skin weights: file positions map to every vertex made from them (the position's own slot first, then its copies)
  u32 nbones = 0; for (int i = 0; i < mn->nkid; i++) if (mn->kid[i]->type && !strcmp(mn->kid[i]->type, "SkinWeights")) nbones++;
  Skin *sk = NULL;
  if (nbones) { sk = skin_new(nv, fvf, nbones); u32 bi = 0;
    for (int i = 0; i < mn->nkid; i++) { XNode *sw = mn->kid[i]; if (!sw->type || strcmp(sw->type, "SkinWeights")) continue;
      XR q = {sw, 0}; u32 n = xr_u(&q); u32 *ix = malloc(4 * (n + 1)); float *wt = malloc(4 * (n + 1));
      for (u32 k = 0; k < n; k++) ix[k] = xr_u(&q); for (u32 k = 0; k < n; k++) wt[k] = xr_f(&q);
      MX om; for (int k = 0; k < 16; k++) (&om.m[0][0])[k] = xr_f(&q);
      if (!xr_ok(&q)) gw_log("d3dx .x: truncated SkinWeights");
      u32 cap = n + 16, cnt = 0; u32 *vv = malloc(4 * cap); float *ww = malloc(4 * cap);
      for (u32 k = 0; k < n; k++) { if (ix[k] >= npos) continue;
        for (u32 v = ix[k]; v != 0xFFFFFFFFu; v = next[v]) { if (cnt == cap) { cap *= 2; vv = realloc(vv, 4 * cap); ww = realloc(ww, 4 * cap); } vv[cnt] = v; ww[cnt++] = wt[k]; } }
      SBone *b = &sk->b[bi++]; sbone_set(b, cnt, vv, ww); b->gname = gstrdup(sw->nstr ? sw->str[0] : ""); mx_wr(b->goff, &om);
      free(ix); free(wt); free(vv); free(ww); } }
  u32 a[9] = {L->alloc, gname, md, gmat, geff, nm, adj, sk ? sk->h.g : 0, pp};
  u32 hr = gcall_n(r32(r32(L->alloc) + 4), 9, a);
  u32 mc = hr ? 0 : r32(pp);
  vcall(gmesh, 2, 1); if (sk) hcall(sk->h.g, RS_Release, 1);
  heap_free(gname); heap_free(md); heap_free(pp); heap_free(gmat); heap_free(geff); heap_free(adj); for (u32 i = 0; i < nm; i++) if (texs[i]) heap_free(texs[i]); free(texs);
  free(pos); free(fcnt); free(fidx); free(nrm); free(nfidx); free(uv); free(col); free(fattr); free(mats); free(vpos); free(vnrm); free(next); free(cv);
  if (hr) { gw_log("d3dx: CreateMeshContainer failed %08x", hr); L->err = hr; return 0; }
  if (mc) { if (*mclist_tail) w32(*mclist_tail + 32, mc); else w32(frame + 68, mc); *mclist_tail = mc; }
  return mc;
}
static u32 x_create_frame(XLoad *L, const char *name, int null_name) {
  u32 gn = null_name ? 0 : gstrdup(name ? name : ""), pp = heap_alloc(4, 1);
  u32 a[3] = {L->alloc, gn, pp}; u32 hr = gcall_n(r32(r32(L->alloc)), 3, a); u32 f = hr ? 0 : r32(pp);
  if (gn) heap_free(gn); heap_free(pp);
  if (hr || !f) { L->err = hr ? hr : E_FAIL; return 0; }
  MX id; mx_ident(&id); mx_wr(f + 4, &id); w32(f + 68, 0); w32(f + 72, 0); w32(f + 76, 0);
  return f;
}
static u32 x_frame(XLoad *L, XNode *fn) {
  u32 f = x_create_frame(L, fn->name, 0); if (!f) return 0;
  u32 mctail = 0, kidtail = 0;
  for (int i = 0; i < fn->nkid && !L->err; i++) { XNode *k = fn->kid[i]; if (!k->type) continue;
    if (!strcmp(k->type, "FrameTransformMatrix")) { MX m; x_matrix(k, &m); mx_wr(f + 4, &m); }
    else if (!strcmp(k->type, "Mesh")) x_mesh(L, k, f, &mctail);
    else if (!strcmp(k->type, "Frame")) { u32 c = x_frame(L, k); if (c) { if (kidtail) w32(kidtail + 72, c); else w32(f + 76, c); kidtail = c; } } }
  return f;
}
static void x_collect_frames(u32 f, u32 **list, int *n) { for (; f; f = r32(f + 72)) { if (r32(f)) { *list = realloc(*list, 4 * (*n + 1)); (*list)[(*n)++] = f; } x_collect_frames(r32(f + 76), list, n); } }
static void x_add_output(ACtrl *c, u32 f, u32 g) {
  if (c->nout >= c->maxout) return; AOut *o = &c->out[c->nout++]; memset(o, 0, sizeof *o); o->name = strdup((char *)P(r32(f))); o->mat = f + 4;
  if (dbg()) { trouts = realloc(trouts, sizeof(TrOut) * (ntrouts + 1)); trouts[ntrouts].ctrl = g; trouts[ntrouts].mat = f + 4; snprintf(trouts[ntrouts].name, 48, "%s", o->name); ntrouts++; }
}
static void x_register_outputs(ACtrl *c, u32 root, u32 g) {   // as the original: named frames in tree order, then the empty-named ones in reverse
  u32 *l = NULL; int n = 0; x_collect_frames(root, &l, &n);
  for (int i = 0; i < n; i++) if (*(char *)P(r32(l[i]))) x_add_output(c, l[i], g);
  for (int i = n - 1; i >= 0; i--) if (!*(char *)P(r32(l[i]))) x_add_output(c, l[i], g);
  free(l);
}
static int x_count_named(u32 f) { int n = 0; for (; f; f = r32(f + 72)) { if (r32(f)) n++; n += x_count_named(r32(f + 76)); } return n; }
static void rank3(double x, double y, double z, int *a, int *b, int *c) {   // largest, middle, smallest (ties as the original)
  if (x < y) { if (y < z) { *a = 2; *b = 1; *c = 0; } else { *a = 1; if (x < z) { *b = 2; *c = 0; } else { *b = 0; *c = 2; } } }
  else { if (x < z) { *a = 2; *b = 0; *c = 1; } else { *a = 0; if (y < z) { *b = 2; *c = 1; } else { *b = 1; *c = 2; } } }
}
// D3DXMatrixDecompose as the original behaves: scales from double lengths, basis ranked by scale (tiny axes rebuilt),
// mirrored matrices negate the largest axis, quaternion in double precision (matches the reference to within 1 ulp)
static void x_matrix_decompose(const float *mm, float *S, float *R, float *T) {
  float B[3][3]; double Sd[3]; static const float can[3][3] = {{1, 0, 0}, {0, 1, 0}, {0, 0, 1}};
  for (int i = 0; i < 3; i++) { T[i] = mm[12 + i]; for (int j = 0; j < 3; j++) B[i][j] = mm[4 * i + j];
    Sd[i] = sqrt((double)B[i][0] * B[i][0] + (double)B[i][1] * B[i][1] + (double)B[i][2] * B[i][2]); S[i] = (float)Sd[i]; }
  int a, b, c; rank3(Sd[0], Sd[1], Sd[2], &a, &b, &c);
  const float eps = 0.0001f;
  if (S[a] < eps) memcpy(B[a], can[a], 12);
  v3nrm_nr(B[a], B[a]);
  if (S[b] < eps) { int aa, bb, cc; rank3(fabsf(B[a][0]), fabsf(B[a][1]), fabsf(B[a][2]), &aa, &bb, &cc); v3cross(B[b], B[a], can[cc]); }
  v3nrm_nr(B[b], B[b]);
  if (S[c] < eps) v3cross(B[c], B[a], B[b]);
  v3nrm_nr(B[c], B[c]);
  double det = (double)B[0][0] * ((double)B[1][1] * B[2][2] - (double)B[1][2] * B[2][1]) - (double)B[0][1] * ((double)B[1][0] * B[2][2] - (double)B[1][2] * B[2][0]) +
               (double)B[0][2] * ((double)B[1][0] * B[2][1] - (double)B[1][1] * B[2][0]);
  if (det < 0) { S[a] = -S[a]; for (int j = 0; j < 3; j++) B[a][j] = -B[a][j]; }
  double m[3][3]; for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) m[i][j] = B[i][j];
  double q[4], tr = m[0][0] + m[1][1] + m[2][2] + 1.0;
  if (tr > 1.0) { double s2 = sqrt(tr) * 2; q[0] = (m[1][2] - m[2][1]) / s2; q[1] = (m[2][0] - m[0][2]) / s2; q[2] = (m[0][1] - m[1][0]) / s2; q[3] = 0.25 * s2; }
  else { int i = 0; if (m[1][1] > m[0][0]) i = 1; if (m[2][2] > m[i][i]) i = 2;
    if (i == 0) { double s2 = 2 * sqrt(1 + m[0][0] - m[1][1] - m[2][2]); q[0] = 0.25 * s2; q[1] = (m[0][1] + m[1][0]) / s2; q[2] = (m[0][2] + m[2][0]) / s2; q[3] = (m[1][2] - m[2][1]) / s2; }
    else if (i == 1) { double s2 = 2 * sqrt(1 + m[1][1] - m[0][0] - m[2][2]); q[0] = (m[0][1] + m[1][0]) / s2; q[1] = 0.25 * s2; q[2] = (m[1][2] + m[2][1]) / s2; q[3] = (m[2][0] - m[0][2]) / s2; }
    else { double s2 = 2 * sqrt(1 + m[2][2] - m[0][0] - m[1][1]); q[0] = (m[0][2] + m[2][0]) / s2; q[1] = (m[1][2] + m[2][1]) / s2; q[2] = 0.25 * s2; q[3] = (m[0][1] - m[1][0]) / s2; } }
  for (int i = 0; i < 4; i++) R[i] = (float)q[i];
}
static void x_guest_decompose(const float *m, float *S, float *R, float *T) {   // fast models: the original's own D3DXMatrixDecompose
  static u32 fn, b; if (!fn) { fn = guest_export(g_d3dxmod, "D3DXMatrixDecompose"); b = heap_alloc(128, 1); }
  memcpy(P(b), m, 64); gcall(fn, 4, b + 64, b + 80, b + 96, b); memcpy(S, P(b + 64), 12); memcpy(R, P(b + 80), 16); memcpy(T, P(b + 96), 12); }
static ASet *x_animset(XLoad *L, XNode *sn) {
  ASet *s = aset_new(sn->name, L->tps);
  for (int i = 0; i < sn->nkid; i++) { XNode *an = sn->kid[i]; if (!an->type || strcmp(an->type, "Animation")) continue;
    const char *target = an->name; for (int k = 0; k < an->nkid; k++) if (!an->kid[k]->type && an->kid[k]->name) { target = an->kid[k]->name; break; }
    int ai = aset_add(s, target); AAnim *a = &s->a[ai];
    for (int k = 0; k < an->nkid; k++) { XNode *kn = an->kid[k]; if (!kn->type || strcmp(kn->type, "AnimationKey")) continue;
      XR q = {kn, 0}; u32 type = xr_u(&q), nk = xr_u(&q);
      AKey *ks = calloc(nk ? nk : 1, sizeof(AKey)), *kr = NULL, *kt = NULL; if (type == 4) { kr = calloc(nk ? nk : 1, sizeof(AKey)); kt = calloc(nk ? nk : 1, sizeof(AKey)); }
      for (u32 j = 0; j < nk; j++) { float t = (float)xr_u(&q); u32 nvl = xr_u(&q); float v[16] = {0}; for (u32 z = 0; z < nvl; z++) { float x = xr_f(&q); if (z < 16) v[z] = x; }
        ks[j].t = t;
        if (type == 0) { ks[j].v[0] = v[1]; ks[j].v[1] = v[2]; ks[j].v[2] = v[3]; ks[j].v[3] = v[0]; }   // file order w,x,y,z
        else if (type == 1 || type == 2) memcpy(ks[j].v, v, 12);
        else if (type == 4) { kr[j].t = kt[j].t = t; if (L->gm) x_guest_decompose(v, ks[j].v, kr[j].v, kt[j].v); else x_matrix_decompose(v, ks[j].v, kr[j].v, kt[j].v); for (int z = 0; z < 3; z++) kr[j].v[z] = -kr[j].v[z]; }   // sets keep the conjugate rotation
        else gw_fatal("d3dx unimplemented AnimationKey type %u", type); }
      AKey *rk = type == 0 ? ks : type == 4 ? kr : NULL;   // keep consecutive rotation keys in one hemisphere, as the original does
      for (u32 j = 1; rk && j < nk; j++) { float d = rk[j - 1].v[0] * rk[j].v[0] + rk[j - 1].v[1] * rk[j].v[1] + rk[j - 1].v[2] * rk[j].v[2] + rk[j - 1].v[3] * rk[j].v[3];
        if (d < 0) for (int z = 0; z < 4; z++) rk[j].v[z] = -rk[j].v[z]; }
      if (type == 0) { free(a->r); a->r = ks; a->nr = nk; } else if (type == 1) { free(a->s); a->s = ks; a->ns = nk; } else if (type == 2) { free(a->t); a->t = ks; a->nt = nk; }
      else { free(a->s); free(a->r); free(a->t); a->s = ks; a->r = kr; a->t = kt; a->ns = a->nr = a->nt = nk; } }
    if (dbg() > 1) { u32 gs = heap_alloc(16 * a->ns + 4, 0), gr = heap_alloc(20 * a->nr + 4, 0), gt = heap_alloc(16 * a->nt + 4, 0);
      keys_out(a->s, a->ns, gs, 0); keys_out(a->r, a->nr, gr, 1); keys_out(a->t, a->nt, gt, 0); log_keys_g(a->name, a->ns, a->nr, a->nt, gs, gr, gt); heap_free(gs); heap_free(gr); heap_free(gt); }
  }
  return s;
}
// fast models: the animation as Microsoft's own keyframe sets and controller, filled with the keys our parser read
static u32 fastx_anim(XLoad *L, XNode *root, u32 rootf, int nsets, u32 ppctrl) {
  u32 mk = guest_export(g_d3dxmod, "D3DXCreateKeyframedAnimationSet"), mc = guest_export(g_d3dxmod, "D3DXCreateAnimationController"), pp = heap_alloc(8, 1); if (!mk || !mc) return E_NOTIMPL;
  u32 r = gcall(mc, 5, x_count_named(rootf), nsets, 2, 30, pp); if (r) { heap_free(pp); return r; } u32 c = r32(pp);
  u32 *l = NULL; int n = 0; x_collect_frames(rootf, &l, &n);
  for (int pass = 0; pass < 2; pass++) for (int j = 0; j < n; j++) { int i = pass ? n - 1 - j : j; if (!*(char *)P(r32(l[i])) == !pass) continue; vcall(c, 7, 6, r32(l[i]), l[i] + 4, 0, 0, 0); }   // same order as x_register_outputs
  free(l);
  u32 first = 0;
  for (int i = root->nkid - 1; i >= 0; i--) { XNode *k = root->kid[i]; if (!k->type || strcmp(k->type, "AnimationSet")) continue;
    ASet *s = x_animset(L, k); u32 nm = gstrdup(s->name), tp[2]; memcpy(tp, &s->tps, 8);
    r = gcall(mk, 8, nm, tp[0], tp[1], s->playback, s->na, 0, 0, pp); heap_free(nm); if (r) { hcall(s->h.g, RS_Release, 1); if (first) vcall(first, 2, 1); vcall(c, 2, 1); heap_free(pp); return r; } u32 set = r32(pp);
    for (int j = s->na - 1; j >= 0; j--) { AAnim *a = &s->a[j]; u32 gs = heap_alloc(16 * a->ns + 4, 0), gr = heap_alloc(20 * a->nr + 4, 0), gt = heap_alloc(16 * a->nt + 4, 0), gn = gstrdup(a->name);
      keys_out(a->s, a->ns, gs, 0); keys_out(a->r, a->nr, gr, 1); keys_out(a->t, a->nt, gt, 0);
      r = vcall(set, 32, 9, gn, a->ns, a->nr, a->nt, gs, gr, gt, pp); heap_free(gs); heap_free(gr); heap_free(gt); heap_free(gn); if (r) { vcall(set, 2, 1); hcall(s->h.g, RS_Release, 1); if (first) vcall(first, 2, 1); vcall(c, 2, 1); heap_free(pp); return r; } }
    vcall(c, 8, 2, set); if (!first) first = set; else vcall(set, 2, 1); hcall(s->h.g, RS_Release, 1); }
  vcall(c, 16, 3, 0, first); vcall(first, 2, 1);
  u32 d = heap_alloc(32, 1); w32(d, 0); wf(d + 4, 1); wf(d + 8, 1); w32(d + 24, 1); vcall(c, 23, 3, 0, d); heap_free(d);
  w32(ppctrl, c); heap_free(pp); return 0;
}
static u32 x_load(const u8 *d, size_t n, const char *what, u32 opts, u32 dev, u32 alloc, u32 udl, u32 ppframe, u32 ppctrl) {
  if (udl) gw_log("d3dx: user data loader %08x ignored (%s)", udl, what);
  if (ppframe) w32(ppframe, 0); if (ppctrl) w32(ppctrl, 0);
  if (!ppframe || !alloc || !dev) return D3DERR_INVALIDCALL;
  XNode *root = x_parse(d, n); if (!root) return D3DXERR_INVALIDDATA;
  XLoad L = {root, dev, opts, alloc, 0, 4800.0, NULL, 0, x_gm};
  for (int i = 0; i < root->nkid; i++) { XNode *k = root->kid[i]; if (!k->type) continue;
    if (!strcmp(k->type, "Material")) { L.mats = realloc(L.mats, sizeof(XNode *) * (L.nmats + 1)); L.mats[L.nmats++] = k; }
    else if (!strcmp(k->type, "AnimTicksPerSecond")) { XR q = {k, 0}; L.tps = xr_u(&q); } }
  u32 tops[4096]; int ntop = 0; u32 meshframe = 0, mctail = 0;
  for (int i = 0; i < root->nkid && !L.err; i++) { XNode *k = root->kid[i]; if (!k->type) continue;
    if (!strcmp(k->type, "Frame")) { u32 f = x_frame(&L, k); if (f && ntop < 4096) tops[ntop++] = f; }
    else if (!strcmp(k->type, "Mesh")) { if (!meshframe) { meshframe = x_create_frame(&L, NULL, 1); if (meshframe && ntop < 4096) tops[ntop++] = meshframe; } if (meshframe) x_mesh(&L, k, meshframe, &mctail); } }
  u32 rootf = 0;
  if (!L.err && ntop == 1) rootf = tops[0];
  else if (!L.err && ntop > 1) { rootf = x_create_frame(&L, NULL, 1); if (rootf) { w32(rootf + 76, tops[0]); for (int i = 0; i + 1 < ntop; i++) w32(tops[i] + 72, tops[i + 1]); } }
  if (L.err || !rootf) { xn_free(root); free(L.mats); gw_log("d3dx: loading %s failed (%08x)", what, L.err); return L.err ? (u32)L.err : D3DXERR_INVALIDDATA; }
  w32(ppframe, rootf);
  int nsets = 0; for (int i = 0; i < root->nkid; i++) if (root->kid[i]->type && !strcmp(root->kid[i]->type, "AnimationSet")) nsets++;
  if (nsets && ppctrl && L.gm) { u32 r = fastx_anim(&L, root, rootf, nsets, ppctrl); if (r) { gw_log("fast models: no animation %08x (%s)", r, what); xn_free(root); free(L.mats); w32(ppframe, 0); return r; } }
  else if (nsets && ppctrl) {
    ACtrl *c = actrl_new(x_count_named(rootf), nsets, 2, 30);
    x_register_outputs(c, rootf, c->h.g);
    for (int i = root->nkid - 1; i >= 0; i--) { XNode *k = root->kid[i]; if (!k->type || strcmp(k->type, "AnimationSet")) continue;   // last set in the file gets index 0
      ASet *s = x_animset(&L, k); c->sets[c->nsets++] = s->h.g; if (dbg() > 1) gw_log("hd3dx RegisterAnimationSet '%s'", s->name); }
    Track *t = &c->tr[0]; t->set = c->sets[0]; hcall(t->set, RS_AddRef, 1); t->speed = 1; t->weight = 1; t->pos = 0; t->enable = 1;
    w32(ppctrl, c->h.g);
  }
  if (dbg()) { gw_log("hd3dx LoadMeshHierarchy %s frame=%08x ctrl=%08x", what, rootf, ppctrl ? r32(ppctrl) : 0); dump_frames(rootf, 1); }
  xn_free(root); free(L.mats);
  return 0;
}
// ---------------- fast model loading (GW_FASTX) ----------------
// Microsoft's loader reads a model's text through millions of small Windows calls (about 4 ms per file in translation),
// which stops the picture when a crowd arrives. Here our parser reads the file; the mesh object, its adjacency and its attribute
// sort are still Microsoft's own code. Only for models without bones or extra vertex data; the rest is left alone.
static int xn_has(const XNode *n, const char *t) { if (n->type && !strcmp(n->type, t)) return 1; for (int i = 0; i < n->nkid; i++) if (xn_has(n->kid[i], t)) return 1; return 0; }
static int xn_empty_mesh(XNode *n) { if (n->type && !strcmp(n->type, "Mesh")) { XR q = {n, 0}; u32 np = xr_u(&q); for (u32 i = 0; i < 3 * np; i++) xr_f(&q); if (!np || !xr_u(&q)) return 1; }
  for (int i = 0; i < n->nkid; i++) if (xn_empty_mesh(n->kid[i])) return 1; return 0; }
static int fastx_plain(XNode *r) { if (xn_empty_mesh(r)) return 0;
  for (int i = 0; i < r->nkid; i++) if (r->kid[i]->type && !strcmp(r->kid[i]->type, "AnimationSet") && !xn_has(r->kid[i], "AnimationKey")) return 0;   // an empty set: four files
  static const char *no[] = {"SkinWeights", "XSkinMeshHeader", "FVFData", "DeclData", "VertexDuplicationIndices", "EffectInstance"};
  for (int i = 0; i < 6; i++) if (xn_has(r, no[i])) return 0; return 1; }
#define FASTX_NO 0xFFFFFFFFu   // not ours: the original loads it
static u32 fastx_load(const char *name, u32 opts, u32 dev, u32 alloc, u32 udl, u32 ppframe, u32 ppctrl) {
  if (!fastx_create) fastx_create = guest_export(g_d3dxmod, "D3DXCreateMeshFVF"); if (!fastx_create || udl || !dev || !alloc || !ppframe) return FASTX_NO;
  size_t n; u8 *d = read_whole(name, &n); if (!d) return FASTX_NO;
  XNode *r = x_parse(d, n); u32 res = FASTX_NO; if (r) { int ok = fastx_plain(r); xn_free(r); if (ok) { x_gm = 1; res = x_load(d, n, name, opts, dev, alloc, udl, ppframe, ppctrl); x_gm = 0; } }
  free(d); return res;
}
#include "fastx_ok.h"
static int fastx_wanted(void) { static int on = -1; if (on < 0) { const char *e = getenv("GW_FASTX"); on = e ? atoi(e) : 1; } return on; }   // GW_FASTX=0: the original loads everything
static int fastx_proven(const u8 *d, size_t n) { uint64_t h = fnv(d, n, 0xcbf29ce484222325ull); size_t a = 0, b = sizeof fastx_ok / sizeof *fastx_ok; while (a < b) { size_t m = (a + b) / 2; if (fastx_ok[m] == h) return 1; if (fastx_ok[m] < h) a = m + 1; else b = m; } return 0; }
static u32 FX_LoadMeshHierarchyFromXA(void) {
  u32 a[7]; for (int i = 0; i < 7; i++) a[i] = ARG(i); static u32 orig, nf, no; if (!orig) { orig = guest_export(g_d3dxmod, "D3DXLoadMeshHierarchyFromXA"); fastx_create = guest_export(g_d3dxmod, "D3DXCreateMeshFVF"); }
  static int tr = -1; if (tr < 0) tr = getenv("GW_FASTX_TRACE") != NULL;   // tests: one line per model and who read it
  // A file that is not there: the game counts up effect parts until one is missing, about 12 times per player, and the original sets up
  // its whole parser (2 ms) before it looks. Same answer as the original: 88760389, both results 0. Checked with GW_XCHECK_LEFT.
  if (a[0] && a[5] && a[6]) { char *hp = map_path((char *)P(a[0]), 0); struct stat st; int bad = stat(hp, &st), gone = bad && errno == ENOENT, empty = !bad && S_ISREG(st.st_mode) && !st.st_size; free(hp);
    if (empty) { w32(a[5], 0); w32(a[6], 0); return 0x8876038Cu; }   // two effect files are 0 bytes long: the original's answer for them
    if (gone) { static u32 ng; if (++ng == 1 || ng % 5000 == 0) gw_log("fast models: %u asked for that do not exist", ng); w32(a[5], 0); w32(a[6], 0); set_last_error(2); return 0x88760389u; } }
  if (a[0] && a[1] == 0x220 && a[2] && a[3] && !a[4] && a[5] && fastx_create) { size_t n; u8 *d = read_whole((char *)P(a[0]), &n);
    if (d && fastx_proven(d, n)) { if (tr) gw_log("fastx fast %s", (char *)P(a[0])); x_gm = 1; u32 r = x_load(d, n, (char *)P(a[0]), a[1], a[2], a[3], 0, a[5], a[6]); x_gm = 0; free(d);   // an error (no memory) goes back to the game as the original's would; a second try is not safe, the game has already been given frames
      if (++nf == 1 || nf % 5000 == 0) gw_log("fast models: %u read here, %u by the original", nf, no); return r; }
    free(d); }
  if (tr) gw_log("fastx original %s", a[0] ? (char *)P(a[0]) : "?"); no++; return gcall_n(orig, 7, a);
}
#include "bones.h"
#include "d3dx_check.h"
static int xc_take(const char *tag, const void *p, u32 n) { if (!xc_cur) return 0; xc_add(tag, p, p ? n : 0); return 1; }
SHIM(D3DX9_31, D3DXLoadMeshHierarchyFromXA, 7) {
  const char *name = (const char *)P(ARG(0)); size_t n; u8 *d = read_whole(name, &n);
  if (!d) { gw_log("d3dx: mesh file not found: %s", name); return 0x80070002u; }
  u32 r = x_load(d, n, name, ARG(1), ARG(2), ARG(3), ARG(4), ARG(5), ARG(6)); free(d); return r;
}
SHIM(D3DX9_31, D3DXLoadMeshHierarchyFromXInMemory, 8) { return x_load(P(ARG(0)), ARG(1), "(memory)", ARG(2), ARG(3), ARG(4), ARG(5), ARG(6), ARG(7)); }
static u32 frame_find(u32 f, const char *n) { for (; f; f = r32(f + 72)) { if (r32(f) && !strcmp((char *)P(r32(f)), n)) return f; u32 c = frame_find(r32(f + 76), n); if (c) return c; } return 0; }
SHIM(D3DX9_31, D3DXFrameFind, 2) { if (!ARG(1)) return 0; return frame_find(ARG(0), (const char *)P(ARG(1))); }

SHIM(D3DX9_31, D3DXCreateFontIndirectA, 3) { gw_fatal("d3dx unimplemented D3DXCreateFontIndirectA (called from %s)", addr_sym(r32(g_esp))); return E_NOTIMPL; }

// ---------------- compare mode (GW_HOSTD3DX=cmp): maths run on both sides, guest result kept, differences logged ----------------
static u32 cmp_guest[T_N]; static int cmp_bad[T_N], cmp_calls[T_N];
static u32 cmp_call(int k) {
  int n = tnargs[k]; u32 a[16]; for (int i = 0; i < n; i++) a[i] = ARG(i);
  int outn = k == T_D3DXVec3TransformCoord || k == T_D3DXVec3TransformNormal || k == T_D3DXPlaneIntersectLine ? 12 : k == T_D3DXQuaternionRotationMatrix ? 16 : 64;
  u8 in[3][64]; for (int i = 1; i < n && i < 4; i++) if (a[i] && a[i] < 0xC0000000u) memcpy(in[i - 1], P(a[i]), 64);
  char hn[100]; snprintf(hn, sizeof hn, "%s", tnames[k]); shim_fn hf = thunk_host_fn(thunk_for("D3DX9_31", hn));
  u8 hres[64]; hf(); memcpy(hres, P(a[0]), outn);
  u32 r = gcall_n(cmp_guest[k], n, a); cmp_calls[k]++;
  if (memcmp(hres, P(a[0]), outn) && cmp_bad[k]++ < 6) {
    char b[3000]; int o = snprintf(b, sizeof b, "cmp %s #%d differs:", tnames[k], cmp_calls[k]);
    for (int i = 0; i < outn / 4; i++) o += snprintf(b + o, sizeof b - o, " %08x/%08x", r32(a[0] + 4 * i), *(u32 *)(hres + 4 * i));
    o += snprintf(b + o, sizeof b - o, " | in:"); for (int i = 1; i < n && i < 4; i++) { o += snprintf(b + o, sizeof b - o, " a%d=", i); if (a[i] && a[i] < 0xC0000000u) for (int q = 0; q < 16; q++) o += snprintf(b + o, sizeof b - o, "%08x,", *(u32 *)(in[i - 1] + 4 * q)); else o += snprintf(b + o, sizeof b - o, "%08x", a[i]); }
    gw_log("%s", b);
  }
  return r;
}
#define X(n, a) static u32 cmp_##n(void) { return cmp_call(T_##n); }
NAMES(X)
#undef X
static const shim_fn cfns[] = {
#define X(n, a) cmp_##n,
  NAMES(X)
#undef X
};
static int cmp_wanted(int k) { return k == T_D3DXMatrixMultiply || k == T_D3DXMatrixInverse || k == T_D3DXMatrixLookAtLH || k == T_D3DXMatrixPerspectiveFovLH || k == T_D3DXMatrixScaling ||
  k == T_D3DXMatrixTransformation || k == T_D3DXMatrixTransformation2D || k == T_D3DXVec3TransformCoord || k == T_D3DXVec3TransformNormal || k == T_D3DXQuaternionRotationMatrix; }

// ---------------- export resolution ----------------
static void d3dx_guard_hit(uc_engine *u, uint64_t addr, uint32_t size, void *ud) { (void)u; (void)size; (void)ud; gw_fatal("d3dx: guest d3dx9_31.dll code executed at %08x in host mode", (u32)addr); }
static void d3dx_guard(Module *m) {   // host mode: prove the original DLL never runs (its image stays mapped for the address layout)
  static int armed; if (armed++) return;
  uc_hook h; uc_hook_add(uc, &h, UC_HOOK_BLOCK, d3dx_guard_hit, NULL, (uint64_t)m->base, (uint64_t)m->base + m->size - 1);
  gw_log("d3dx: host mode, guard armed on the guest image %08x-%08x", m->base, m->base + m->size - 1);
}
u32 d3dx_export(Module *m, const char *name) {
  g_d3dxmod = m;
  if (g_mode == 1) d3dx_guard(m);
  if (g_mode == 5) { extern int hitex_wanted(void);
    if (!strcmp(name, "D3DXLoadMeshHierarchyFromXA") && fastx_wanted()) { static int reg; if (!reg++) { shim_register("FASTX", "FX_LoadMeshHierarchyFromXA", 7, FX_LoadMeshHierarchyFromXA); shim_mark_co("FASTX", "FX_LoadMeshHierarchyFromXA"); } return thunk_for("FASTX", "FX_LoadMeshHierarchyFromXA"); }
    if (!hitex_wanted() || (strcmp(name, "D3DXCreateTextureFromFileExA") && strcmp(name, "D3DXCreateTextureFromFileInMemoryEx"))) return 0; }
  if (g_mode == 2) {
    for (int k = 0; k < T_N; k++) if (!strcmp(name, tnames[k])) {
      char tn[100]; snprintf(tn, sizeof tn, "T_%s", name);
      if (!taddr[k]) { taddr[k] = guest_export(m, name); shim_register("D3DX9T", tn, tnargs[k], tfns[k]); shim_mark_co("D3DX9T", tn); }
      return thunk_for("D3DX9T", tn);
    }
    return 0;
  }
  if (g_mode == 4) {
    for (int k = 0; k < T_N; k++) if (!strcmp(name, tnames[k]) && cmp_wanted(k)) {
      char tn[100]; snprintf(tn, sizeof tn, "C_%s", name);
      if (!cmp_guest[k]) { cmp_guest[k] = guest_export(m, name); shim_register("D3DX9C", tn, tnargs[k], cfns[k]); shim_mark_co("D3DX9C", tn); }
      return thunk_for("D3DX9C", tn);
    }
    return 0;
  }
  if (g_mode == 3) { char k[120]; snprintf(k, sizeof k, ",%s,", name); if (strstr(g_guestlist, k)) { gw_log("d3dx: %s stays guest", name); return 0; } }
  if (!strcmp(name, "D3DXLoadMeshHierarchyFromXA") || !strcmp(name, "D3DXLoadMeshHierarchyFromXInMemory")) shim_mark_co("D3DX9_31", name);   // they call the game's allocator
  u32 t = thunk_for("D3DX9_31", name);
  if (!t) { gw_log("d3dx unimplemented %s (resolved to a trap)", name); t = thunk_alloc_named("D3DX9_31", name, 0, x_unimpl);   // logs the name and stops if called
    unimpl_names = realloc(unimpl_names, sizeof(char *) * (nunimpl + 1)); unimpl_thunks = realloc(unimpl_thunks, 4 * (nunimpl + 1)); unimpl_names[nunimpl] = strdup(name); unimpl_thunks[nunimpl++] = t & ~7u; }
  return t;
}
