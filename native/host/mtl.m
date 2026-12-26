#include <unistd.h>
// mtl.m: Metal backend of the D3D9 shim (see mtl.h, METAL-PLAN.md). Encodes the jobs of the batch ring into one
// open command buffer: render passes per (render target, depth) pair, texture uploads as ordered blits, the frame
// copy to the window's front buffer at Present. Fragment shading is an uber-shader that mirrors shade_pixel() in
// d3d9.c (the CPU float path) so both renderers agree.
#import <Metal/Metal.h>
#import <objc/runtime.h>
#import <Foundation/Foundation.h>
#import <QuartzCore/CAMetalLayer.h>
#include <pthread.h>
#include "mtl.h"
void gw_log(const char *fmt, ...);

static id<MTLDevice> dev; static id<MTLCommandQueue> q; static id<MTLLibrary> lib;
static id<MTLCommandBuffer> cb; static id<MTLRenderCommandEncoder> enc; static id<MTLTexture> enc_rt, enc_ds; static int enc_ms;
static NSMutableDictionary<NSNumber *, id<MTLRenderPipelineState>> *pipes;
static NSMutableDictionary<NSNumber *, id<MTLDepthStencilState>> *dss;
static NSMutableDictionary<NSNumber *, id<MTLSamplerState>> *samps;
static id<MTLBuffer> vbuf; static size_t vbuf_off;   // vertex arena of the open command buffer
static dispatch_semaphore_t inflight;
// METAL-PLAN step 4 (O13, 2026-12-08): the window's CAMetalLayer (AppKit or UIKit shell). When attached, Present draws the
// back buffer straight into a drawable (aspect fit, linear filter) instead of the CPU front-buffer + CGImage path.
static CAMetalLayer *layer; static id<MTLRenderPipelineState> blitp, blitpart; static id<MTLSamplerState> blits;
static unsigned long long layer_presents, layer_misses;
// METAL-PLAN step 5 (O13): render targets may live on the GPU at k x their guest size (texture label "k<N>"). The guest
// still sees w x h: uploads are scaled up, read-backs and the front-buffer copy are scaled down.
static id<MTLRenderPipelineState> copyp; static id<MTLSamplerState> s_near, s_lin;
static NSMutableDictionary<NSString *, id<MTLTexture>> *stage1x;   // 1x staging textures by size
static char *layer_snap;   // test aid: write the next presented drawable to this PNG (needs GW_LAYER_SNAP=1: framebufferOnly off)
int png_write_argb(const char *path, const uint32_t *src, int w, int h, int pitch, int force_opaque);
void mtl_layer_snap(const char *path) { char *p = strdup(path); __atomic_exchange_n(&layer_snap, p, __ATOMIC_ACQ_REL); }

// test aid: a part of the next n presented pictures, one after the other (shimmer shows only in motion). Copied on the chip, written later.
static char *burst_path; static int burst_n, burst_i, burst_r[4];
void mtl_burst(const char *path, int n, int l, int t, int w, int h) { if (n < 1 || n > 60 || w < 1 || h < 1 || w > 1920 || h > 1080 || __atomic_load_n(&burst_n, __ATOMIC_ACQUIRE)) return;
  free(burst_path); burst_path = strdup(path); burst_i = 0; int r[4] = {l, t, w, h}; memcpy(burst_r, r, sizeof r); __atomic_store_n(&burst_n, n, __ATOMIC_RELEASE); }

static NSString *const SRC = @R"MSL(
#include <metal_stdlib>
using namespace metal;
struct V { float4 pos; float4 c; float4 sp; float2 t[4]; float fog; float pad0, pad1, pad2; };   // 96 bytes, = MtlV
struct Uni { uint st[96]; uint nst, tfactor, specen, fogon, fogtab, fogw, fogcol, atest, afunc, aref, ui, pad1;
             float fogstart, fogend, fogdens, pad2; float rtw, rth, pofs, pad4; };
struct VO { float4 position [[position]]; float4 c; float4 sp; float2 t0; float2 t1; float2 t2; float2 t3; float fog; float eyew; };
vertex VO vs_main(uint vid [[vertex_id]], const device V *v [[buffer(0)]], constant Uni &u [[buffer(1)]]) {
  V a = v[vid]; float w = a.pos.w != 0.0 ? 1.0 / a.pos.w : 1.0; VO o;
  float nx = (a.pos.x + u.pofs) / u.rtw * 2.0 - 1.0, ny = 1.0 - (a.pos.y + u.pofs) / u.rth * 2.0;   // D3D9 pixel centres at integers (pofs 0.5)
  o.position = float4(nx * w, ny * w, a.pos.z * w, w);
  o.c = a.c * w; o.sp = a.sp * w; o.t0 = a.t[0] * w; o.t1 = a.t[1] * w; o.t2 = a.t[2] * w; o.t3 = a.t[3] * w; o.fog = a.fog * w; o.eyew = w;
  return o;
}
// 3D triangles as vertices + indices: the position comes before the perspective divide, the attributes as they are
struct VC { float4 position [[position]]; float4 c; float4 sp; float2 t0; float2 t1; float2 t2; float2 t3; float fog; float eyew; float cut [[clip_distance]] [2]; };
vertex VC vs_list(uint vid [[vertex_id]], const device V *v [[buffer(0)]], constant Uni &u [[buffer(1)]], constant float4 *m [[buffer(2)]]) {
  V a = v[vid]; float4 p = a.pos; VC o;
  o.position = float4(p.x * m[0].x + p.w * m[0].y, p.y * m[0].z + p.w * m[0].w, p.z * m[1].x + p.w * m[1].y, p.w);
  o.c = a.c; o.sp = a.sp; o.t0 = a.t[0]; o.t1 = a.t[1]; o.t2 = a.t[2]; o.t3 = a.t[3]; o.fog = a.fog; o.eyew = p.w;
  o.cut[0] = p.z; o.cut[1] = p.w - 1e-5;   // the same two cuts as draw_tri; nothing is cut at the far plane there either
  return o;
}
static float4 unpack(uint c) { return float4(float((c >> 16) & 255u), float((c >> 8) & 255u), float(c & 255u), float(c >> 24)) / 255.0; }
static float4 argv(uint a, float4 diff, float4 spec, float4 cur, float4 tex, float4 tf, float4 temp) {
  float4 o; uint k = a & 15u;
  o = k == 0u ? diff : k == 1u ? cur : k == 2u ? tex : k == 3u ? tf : k == 4u ? spec : k == 5u ? temp : cur;
  if (a & 0x20u) o = float4(o.w);
  if (a & 0x10u) o = 1.0 - o;
  return o;
}
static float4 op4(uint op, float4 a1, float4 a2, float4 a0, float4 diff, float4 tex, float4 tf, float4 cur) {
  switch (op) {
    case 2: return a1; case 3: return a2; case 4: return a1 * a2; case 5: return saturate(a1 * a2 * 2.0); case 6: return saturate(a1 * a2 * 4.0);
    case 7: return saturate(a1 + a2); case 8: return saturate(a1 + a2 - 0.5); case 9: return saturate((a1 + a2 - 0.5) * 2.0); case 10: return saturate(a1 - a2);
    case 11: return saturate(a1 + a2 - a1 * a2); case 12: return a1 * diff.w + a2 * (1.0 - diff.w); case 13: return a1 * tex.w + a2 * (1.0 - tex.w);
    case 14: return a1 * tf.w + a2 * (1.0 - tf.w); case 15: return saturate(a1 + a2 * (1.0 - tex.w)); case 16: return a1 * cur.w + a2 * (1.0 - cur.w);
    case 25: return saturate(a0 + a1 * a2); case 26: return a0 * a1 + (1.0 - a0) * a2;
    default: return a1 * a2;
  }
}
static bool cmpf(uint fn, float a, float b) { switch (fn) { case 1: return false; case 2: return a < b; case 3: return a == b; case 4: return a <= b; case 5: return a > b; case 6: return a != b; case 7: return a >= b; default: return true; } }
static float4 tsample(uint i, float2 uv, texture2d<float> t0, texture2d<float> t1, texture2d<float> t2, texture2d<float> t3,
                      sampler s0, sampler s1, sampler s2, sampler s3) {
  switch (i) {   // a world sheet from the pack has a second level, taken when it is drawn small. Every other texture has one level and is read as before
    case 0: return t0.get_num_mip_levels() > 1 ? t0.sample(s0, uv) : t0.sample(s0, uv, level(0)); case 1: return t1.get_num_mip_levels() > 1 ? t1.sample(s1, uv) : t1.sample(s1, uv, level(0));
    case 2: return t2.get_num_mip_levels() > 1 ? t2.sample(s2, uv) : t2.sample(s2, uv, level(0)); default: return t3.get_num_mip_levels() > 1 ? t3.sample(s3, uv) : t3.sample(s3, uv, level(0)); }
}
// ---- interface pictures drawn larger than their own size (native-size rendering). The game draws its interface with point
// sampling at 1:1, so at 2x every texel would become a block. rect = the part of the sheet this quad shows: texels outside
// it are never read (sheets hold many pieces side by side). Colours are weighted by alpha, so the unseen colour of
// see-through texels never makes a fringe.
static float4 ui_tex(texture2d<float> t, int2 p, int2 lo, int2 hi) { float4 c = t.read(uint2(clamp(p, lo, hi))); return float4(c.rgb * c.a, c.a); }
static float4 ui_lin(texture2d<float> t, float2 p, int2 lo, int2 hi) {
  float2 b = floor(p), f = p - b; int2 i = int2(b);
  return mix(mix(ui_tex(t, i, lo, hi), ui_tex(t, i + int2(1, 0), lo, hi), f.x), mix(ui_tex(t, i + int2(0, 1), lo, hi), ui_tex(t, i + int2(1, 1), lo, hi), f.x), f.y); }
static float4 ui_cubic(texture2d<float> t, float2 p, int2 lo, int2 hi) {   // Catmull-Rom, held between the four nearest texels (no halo)
  float2 b = floor(p), f = p - b; int2 i = int2(b);
  float2 w0 = f * (-0.5 + f * (1.0 - 0.5 * f)), w1 = 1.0 + f * f * (-2.5 + 1.5 * f), w2 = f * (0.5 + f * (2.0 - 1.5 * f)), w3 = f * f * (-0.5 + 0.5 * f);
  float wx[4] = {w0.x, w1.x, w2.x, w3.x}, wy[4] = {w0.y, w1.y, w2.y, w3.y}; float4 o = float4(0.0), mn = float4(1.0), mx = float4(0.0);
  for (int y = 0; y < 4; y++) for (int x = 0; x < 4; x++) { float4 c = ui_tex(t, i + int2(x - 1, y - 1), lo, hi); o += c * wx[x] * wy[y];
    if (x == 1 || x == 2) if (y == 1 || y == 2) { mn = min(mn, c); mx = max(mx, c); } }
  return clamp(o, mn, mx); }
static float4 ui_sample(uint mode, texture2d<float> t, float2 uv, float2 r0, float2 r1, float2 fw) {
  float2 ts = float2(t.get_width(), t.get_height()), p = uv * ts - 0.5;
  int2 lo = int2(floor(r0 * ts + 0.01)), hi = int2(ceil(r1 * ts - 0.01)) - 1; lo = clamp(lo, int2(0), int2(ts) - 1); hi = clamp(max(hi, lo), int2(0), int2(ts) - 1);
  float2 s = fw * ts; float4 c;
  if (mode == 3u) c = ui_tex(t, int2(floor(uv * ts)), lo, hi);
  else if (max(s.x, s.y) > 1.05) {   // drawn smaller than its own size: average the texels under the pixel
    int nx = clamp(int(ceil(s.x)), 1, 4), ny = clamp(int(ceil(s.y)), 1, 4); c = float4(0.0);
    for (int y = 0; y < ny; y++) for (int x = 0; x < nx; x++) c += ui_lin(t, p + (float2((float(x) + 0.5) / float(nx), (float(y) + 0.5) / float(ny)) - 0.5) * s, lo, hi);
    c /= float(nx * ny); }
  else c = mode == 1u ? ui_lin(t, p, lo, hi) : ui_cubic(t, p, lo, hi);
  return c.a > 0.0 ? float4(c.rgb / c.a, c.a) : float4(0.0);
}
static float4 shade(VO in, constant Uni &u, texture2d<float> t0, texture2d<float> t1, texture2d<float> t2, texture2d<float> t3, sampler s0, sampler s1, sampler s2, sampler s3) {
  float4 diff = saturate(in.c), spec = saturate(in.sp), tf = unpack(u.tfactor), cur = diff, temp = float4(0.0);
  float2 tc[4] = {in.t0, in.t1, in.t2, in.t3}; float2 fw = fwidth(in.t0);
  for (uint s = 0; s < u.nst && s < 4u; s++) {
    uint b = s * 12u; uint cop = u.st[b + 0];
    float4 tex = float4(1.0);
    if (u.ui && s == 0u) { if (u.st[b + 10]) tex = ui_sample(u.ui, t0, in.t0, in.t2, in.t3, fw); }
    else if (u.st[b + 10]) tex = tsample(s, tc[min(u.st[b + 6], 3u)], t0, t1, t2, t3, s0, s1, s2, s3);   // BGRA8Unorm: sampler returns r,g,b,a
    float4 a1 = argv(u.st[b + 1], diff, spec, cur, tex, tf, temp), a2 = argv(u.st[b + 2], diff, spec, cur, tex, tf, temp), a0 = argv(u.st[b + 7], diff, spec, cur, tex, tf, temp);
    float4 res = op4(cop, a1, a2, a0, diff, tex, tf, cur);
    if (cop == 24u) { float d = 4.0 * dot(a1.xyz - 0.5, a2.xyz - 0.5); res.xyz = float3(saturate(d)); }
    uint aop = u.st[b + 3];
    if (aop == 1u) res.w = cur.w;
    else { float4 b1 = argv(u.st[b + 4], diff, spec, cur, tex, tf, temp), b2 = argv(u.st[b + 5], diff, spec, cur, tex, tf, temp), b0 = argv(u.st[b + 8], diff, spec, cur, tex, tf, temp);
      res.w = op4(aop, b1, b2, b0, diff, tex, tf, cur).w; }
    if (u.st[b + 9] == 5u) temp = res; else cur = res;
  }
  if (u.specen) cur.xyz = saturate(cur.xyz + spec.xyz);
  if (u.fogon) {
    float f;
    if (u.fogtab) { float d = u.fogw ? in.eyew : in.position.z;
      if (u.fogtab == 3u) f = u.fogend != u.fogstart ? (u.fogend - d) / (u.fogend - u.fogstart) : 1.0;
      else if (u.fogtab == 1u) f = exp(-u.fogdens * d); else if (u.fogtab == 2u) { float t = u.fogdens * d; f = exp(-t * t); } else f = 1.0; }
    else f = in.fog;
    f = saturate(f); float3 fc = unpack(u.fogcol).xyz; cur.xyz = f * cur.xyz + (1.0 - f) * fc;
  }
  return cur;
}
fragment float4 fs_main(VO in [[stage_in]], constant Uni &u [[buffer(1)]],
    texture2d<float> t0 [[texture(0)]], texture2d<float> t1 [[texture(1)]], texture2d<float> t2 [[texture(2)]], texture2d<float> t3 [[texture(3)]],
    sampler s0 [[sampler(0)]], sampler s1 [[sampler(1)]], sampler s2 [[sampler(2)]], sampler s3 [[sampler(3)]]) {
  float4 cur = shade(in, u, t0, t1, t2, t3, s0, s1, s2, s3);
  if (u.atest) { float a = floor(cur.w * 255.0 + 0.5) / 255.0; if (!cmpf(u.afunc, a, float(u.aref & 255u) / 255.0)) discard_fragment(); }
  return saturate(cur);
}
// cut-out pictures (leaves, hair, fences) with four samples a pixel: the edge of the cut-out covers as many samples as it does area
struct MO { float4 c [[color(0)]]; uint m [[sample_mask]]; };
fragment MO fs_main_cut(VO in [[stage_in]], constant Uni &u [[buffer(1)]],
    texture2d<float> t0 [[texture(0)]], texture2d<float> t1 [[texture(1)]], texture2d<float> t2 [[texture(2)]], texture2d<float> t3 [[texture(3)]],
    sampler s0 [[sampler(0)]], sampler s1 [[sampler(1)]], sampler s2 [[sampler(2)]], sampler s3 [[sampler(3)]]) {
  float4 cur = shade(in, u, t0, t1, t2, t3, s0, s1, s2, s3);
  float c = saturate((cur.w - float(u.aref & 255u) / 255.0) / max(fwidth(cur.w), 0.002) + 0.5); uint n = uint(c * 4.0 + 0.5); if (n == 0u) discard_fragment();
  MO o; o.c = saturate(cur); o.m = n >= 4u ? 15u : n == 3u ? 7u : n == 2u ? 9u : 1u; return o;
}
struct CO { float4 position [[position]]; };
vertex CO vs_clear(uint vid [[vertex_id]], constant float4 &zc [[buffer(0)]]) {
  float2 p = float2((vid & 1u) ? 1.0 : -1.0, (vid & 2u) ? 1.0 : -1.0); CO o; o.position = float4(p, zc.x, 1.0); return o; }
fragment float4 fs_clear(CO in [[stage_in]], constant float4 &col [[buffer(0)]]) { return col; }
struct BO { float4 position [[position]]; float2 uv; };
vertex BO vs_blit(uint vid [[vertex_id]]) {   // full-viewport quad (triangle strip), uv (0,0) = top left
  float2 p = float2((vid & 1u) ? 1.0 : -1.0, (vid & 2u) ? -1.0 : 1.0); BO o; o.position = float4(p, 0.0, 1.0);
  o.uv = float2((vid & 1u) ? 1.0 : 0.0, (vid & 2u) ? 1.0 : 0.0); return o; }
vertex BO vs_blit_part(uint vid [[vertex_id]], constant float4 &r [[buffer(0)]]) {   // the same quad showing part r of the picture
  float2 p = float2((vid & 1u) ? 1.0 : -1.0, (vid & 2u) ? -1.0 : 1.0); BO o; o.position = float4(p, 0.0, 1.0);   // (r: uv origin, uv size)
  o.uv = r.xy + float2((vid & 1u) ? 1.0 : 0.0, (vid & 2u) ? 1.0 : 0.0) * r.zw; return o; }
fragment float4 fs_blit(BO in [[stage_in]], texture2d<float> t [[texture(0)]], sampler s [[sampler(0)]]) {
  return float4(t.sample(s, in.uv).rgb, 1.0); }
fragment float4 fs_copy(BO in [[stage_in]], texture2d<float> t [[texture(0)]], sampler s [[sampler(0)]]) { return t.sample(s, in.uv); }
)MSL";

int mtl_init(void) {
  if (dev) return 1;
  dev = MTLCreateSystemDefaultDevice(); if (!dev) { gw_log("metal: no device"); return 0; }
  q = [dev newCommandQueue]; NSError *e = nil;
  MTLCompileOptions *o = [MTLCompileOptions new]; o.fastMathEnabled = NO;
  lib = [dev newLibraryWithSource:SRC options:o error:&e];
  if (!lib) { gw_log("metal: shader compile failed: %s", e.localizedDescription.UTF8String); dev = nil; return 0; }
  pipes = [NSMutableDictionary dictionary]; dss = [NSMutableDictionary dictionary]; samps = [NSMutableDictionary dictionary];
  inflight = dispatch_semaphore_create(3);
  { MTLRenderPipelineDescriptor *d = [MTLRenderPipelineDescriptor new];
    d.vertexFunction = [lib newFunctionWithName:@"vs_blit"]; d.fragmentFunction = [lib newFunctionWithName:@"fs_copy"];
    d.colorAttachments[0].pixelFormat = MTLPixelFormatBGRA8Unorm; copyp = [dev newRenderPipelineStateWithDescriptor:d error:&e];
    MTLSamplerDescriptor *sd = [MTLSamplerDescriptor new]; sd.sAddressMode = sd.tAddressMode = MTLSamplerAddressModeClampToEdge;
    s_near = [dev newSamplerStateWithDescriptor:sd]; sd.minFilter = sd.magFilter = MTLSamplerMinMagFilterLinear; s_lin = [dev newSamplerStateWithDescriptor:sd];
    stage1x = [NSMutableDictionary dictionary];
    if (!copyp) { gw_log("metal: copy pipeline failed: %s", e.localizedDescription.UTF8String); dev = nil; return 0; } }
  gw_log("metal: %s ready", dev.name.UTF8String);
  return 1;
}

static void end_enc(void) { if (enc) { [enc endEncoding]; enc = nil; enc_rt = nil; enc_ds = nil; enc_ms = 0; } }
static pthread_mutex_t gpu_mu = PTHREAD_MUTEX_INITIALIZER; static double gpu_open, gpu_sum, gpu_max, gpu_all; static int gpu_n, gpu_alln;   // GPU seconds
static void gpu_add(double s) { pthread_mutex_lock(&gpu_mu); gpu_open += s; pthread_mutex_unlock(&gpu_mu); }
static void gpu_frame(void) { pthread_mutex_lock(&gpu_mu); gpu_sum += gpu_open; if (gpu_open > gpu_max) gpu_max = gpu_open; gpu_all += gpu_open; gpu_alln++; gpu_open = 0; gpu_n++; pthread_mutex_unlock(&gpu_mu); }
double mtl_gpu_total(int *n) { pthread_mutex_lock(&gpu_mu); double s = gpu_all; *n = gpu_alln; pthread_mutex_unlock(&gpu_mu); return s; }
void mtl_gpu_stats(double *a, double *m, int *n) { pthread_mutex_lock(&gpu_mu); *a = gpu_n ? 1000 * gpu_sum / gpu_n : 0; *m = 1000 * gpu_max; *n = gpu_n; gpu_sum = gpu_max = 0; gpu_n = 0; pthread_mutex_unlock(&gpu_mu); }
static void need_cb(void) {
  if (cb) return;
  dispatch_semaphore_wait(inflight, DISPATCH_TIME_FOREVER);
  cb = [q commandBuffer]; dispatch_semaphore_t s = inflight;
  [cb addCompletedHandler:^(id<MTLCommandBuffer> c) { double g = c.GPUEndTime - c.GPUStartTime; if (g > 0 && g < 10) gpu_add(g); dispatch_semaphore_signal(s); }];
  vbuf = nil; vbuf_off = 0;
}
static void commit(void) { end_enc(); if (cb) { [cb commit]; cb = nil; } }

static double tscale(id<MTLTexture> t) { NSString *l = t.label; return l.length > 1 && [l characterAtIndex:0] == 'k' ? [l substringFromIndex:1].doubleValue : 1; }
double mtl_scale(void *tex) { return tex ? tscale((__bridge id<MTLTexture>)tex) : 1; }
void *mtl_texture_k(void *old, int w, int h, int depth, double k) {
  if (!(k > 0)) k = 1; int tw = (int)lround(w * k), th = (int)lround(h * k); if (tw < 1) tw = 1; if (th < 1) th = 1;
  if (old) { id<MTLTexture> t = (__bridge id<MTLTexture>)old; if ((int)t.width == tw && (int)t.height == th && fabs(tscale(t) - k) < 1e-5) return old; mtl_release(old); }
  MTLTextureDescriptor *d = [MTLTextureDescriptor texture2DDescriptorWithPixelFormat:depth ? MTLPixelFormatDepth32Float : MTLPixelFormatBGRA8Unorm width:tw height:th mipmapped:NO];
  d.usage = MTLTextureUsageShaderRead | MTLTextureUsageRenderTarget;
  d.storageMode = depth || k != 1 ? MTLStorageModePrivate : MTLStorageModeShared;
  id<MTLTexture> t = [dev newTextureWithDescriptor:d];
  if (k != 1) t.label = [NSString stringWithFormat:@"k%.7f", k];
  return (void *)CFBridgingRetain(t);
}
void *mtl_texture(void *old, int w, int h, int depth) { return mtl_texture_k(old, w, h, depth, 1); }
static id<MTLTexture> stage(int w, int h) {   // shared 1x BGRA texture, reused per size
  NSString *key = [NSString stringWithFormat:@"%dx%d", w, h]; id<MTLTexture> t = stage1x[key];
  if (!t) { t = (__bridge_transfer id<MTLTexture>)mtl_texture_k(NULL, w, h, 0, 1); stage1x[key] = t; }
  return t;
}
// 4x smoothing (23 Dec 2026): a scaled colour target drawn with depth has a four-sample twin (colour and depth). Every pass draws
// into the twin and ends by resolving it into the target, so whoever reads the target needs to know nothing about it.
@interface GwTwin : NSObject { @public id<MTLTexture> c, d; int fresh; } @end
@implementation GwTwin @end
int mtl_msaa; static id<MTLRenderPipelineState> copyp4; static const char twin_key;
static id<MTLTexture> ms_tex(id<MTLTexture> like, MTLPixelFormat pf) {
  MTLTextureDescriptor *d = [MTLTextureDescriptor texture2DDescriptorWithPixelFormat:pf width:like.width height:like.height mipmapped:NO];
  d.textureType = MTLTextureType2DMultisample; d.sampleCount = 4; d.storageMode = MTLStorageModePrivate; d.usage = MTLTextureUsageRenderTarget; return [dev newTextureWithDescriptor:d]; }
static GwTwin *twin_of(id<MTLTexture> rt, int want) {
  GwTwin *t = objc_getAssociatedObject(rt, &twin_key);
  if (!want) { if (t) objc_setAssociatedObject(rt, &twin_key, nil, OBJC_ASSOCIATION_RETAIN); return nil; }
  if (!t) { t = [GwTwin new]; t->c = ms_tex(rt, MTLPixelFormatBGRA8Unorm); t->d = ms_tex(rt, MTLPixelFormatDepth32Float); if (!t->c || !t->d) { mtl_msaa = 0; return nil; }
    objc_setAssociatedObject(rt, &twin_key, t, OBJC_ASSOCIATION_RETAIN); }
  return t; }
static void twin_stale(id<MTLTexture> rt) { GwTwin *t = objc_getAssociatedObject(rt, &twin_key); if (t) t->fresh = 0; }   // the target was written some other way
static void draw_copy(id<MTLTexture> src, id<MTLTexture> dst, int linear) {   // in the open command buffer
  need_cb(); end_enc();
  MTLRenderPassDescriptor *p = [MTLRenderPassDescriptor renderPassDescriptor];
  twin_stale(dst);
  p.colorAttachments[0].texture = dst; p.colorAttachments[0].loadAction = MTLLoadActionDontCare; p.colorAttachments[0].storeAction = MTLStoreActionStore;
  id<MTLRenderCommandEncoder> e = [cb renderCommandEncoderWithDescriptor:p];
  [e setRenderPipelineState:copyp]; [e setFragmentTexture:src atIndex:0]; [e setFragmentSamplerState:linear ? s_lin : s_near atIndex:0];
  [e drawPrimitives:MTLPrimitiveTypeTriangleStrip vertexStart:0 vertexCount:4]; [e endEncoding];
}
void *mtl_rescale(void *old, int w, int h, double k) {   // same picture, new scale (nearest when growing)
  void *n = mtl_texture_k(NULL, w, h, 0, k);
  if (old) { id<MTLTexture> o = (__bridge id<MTLTexture>)old; draw_copy(o, (__bridge id<MTLTexture>)n, tscale(o) > k); mtl_release(old); }
  return n;
}
void *mtl_texture_filled(const uint32_t *argb, int w, int h) { @autoreleasepool {   // any thread: does not touch the frame being drawn
  MTLTextureDescriptor *d = [MTLTextureDescriptor texture2DDescriptorWithPixelFormat:MTLPixelFormatBGRA8Unorm width:w height:h mipmapped:NO];
  id<MTLDevice> dv = dev ? dev : MTLCreateSystemDefaultDevice();   // the game loads pictures before its first frame, when mtl_init has not run yet; it is the same device
  d.usage = MTLTextureUsageShaderRead; d.storageMode = MTLStorageModeShared; id<MTLTexture> t = [dv newTextureWithDescriptor:d]; if (!t) return NULL;
  [t replaceRegion:MTLRegionMake2D(0, 0, w, h) mipmapLevel:0 withBytes:argb bytesPerRow:(size_t)w * 4]; return (void *)CFBridgingRetain(t); } }
// The same with smaller levels (box filter, colour weighted by alpha so unseen colour never shows at an edge). cut > 0: a cut-out drawn with
// that cut; every level keeps the share of pixels above it, or hair and cloaks would thin out with distance.
static double cover(const uint32_t *p, size_t n, double k, double cut) { size_t c = 0; for (size_t i = 0; i < n; i++) c += (p[i] >> 24) * k >= cut; return (double)c / (double)n; }
void *mtl_texture_levels(uint32_t *px, int w, int h, int most, int cut) { @autoreleasepool {   // any thread; px is used as working memory
  MTLTextureDescriptor *d = [MTLTextureDescriptor texture2DDescriptorWithPixelFormat:MTLPixelFormatBGRA8Unorm width:w height:h mipmapped:YES]; if ((int)d.mipmapLevelCount > most) d.mipmapLevelCount = most;
  id<MTLDevice> dv = dev ? dev : MTLCreateSystemDefaultDevice(); d.usage = MTLTextureUsageShaderRead; d.storageMode = MTLStorageModeShared; id<MTLTexture> t = [dv newTextureWithDescriptor:d]; if (!t) return NULL;
  double want = cut ? cover(px, (size_t)w * h, 1, cut) : 0; int l = 0;
  [t replaceRegion:MTLRegionMake2D(0, 0, w, h) mipmapLevel:0 withBytes:px bytesPerRow:(size_t)w * 4];
  while (++l < (int)t.mipmapLevelCount) { int nw = w > 1 ? w / 2 : 1, nh = h > 1 ? h / 2 : 1;
    for (int y = 0; y < nh; y++) for (int x = 0; x < nw; x++) { uint32_t s[2][4] = {{0}}, a = 0;   // the read position is never behind the write position
      for (int i = 0; i < 4; i++) { int sx = x * 2 + (i & 1), sy = y * 2 + (i >> 1); if (sx >= w) sx = w - 1; if (sy >= h) sy = h - 1; uint32_t c = px[(size_t)sy * w + sx], ca = c >> 24; a += ca; for (int j = 0; j < 3; j++) { s[0][j] += (c >> 8 * j & 255) * ca; s[1][j] += c >> 8 * j & 255; } }
      uint32_t o = (a + 2) / 4 << 24; for (int j = 0; j < 3; j++) o |= (a ? (s[0][j] + a / 2) / a : (s[1][j] + 2) / 4) << 8 * j; px[(size_t)y * nw + x] = o; }
    w = nw; h = nh; size_t n = (size_t)w * h; uint32_t *q = NULL;
    if (want > 0 && want < 1 && (q = malloc(n * 4))) { double lo = .25, hi = 4; for (int i = 0; i < 12; i++) { double k = (lo + hi) / 2; if (cover(px, n, k, cut) < want) lo = k; else hi = k; }
      for (size_t i = 0; i < n; i++) { double a = (px[i] >> 24) * hi + .5; q[i] = (a > 255 ? 255u : (uint32_t)a) << 24 | (px[i] & 0xffffff); } }   // px stays unscaled for the next level
    [t replaceRegion:MTLRegionMake2D(0, 0, w, h) mipmapLevel:l withBytes:q ? q : px bytesPerRow:(size_t)w * 4]; free(q); }
  return (void *)CFBridgingRetain(t); } }
#if TARGET_OS_OSX
#import <ImageIO/ImageIO.h>
int webp_decode(const unsigned char *d, size_t n, uint32_t **px, int *w, int *h) { @autoreleasepool {   // any thread. The decoder's own bytes, never drawn into a bitmap: that would lose the colour under faint pixels
  CGImageSourceRef s = CGImageSourceCreateWithData((__bridge CFDataRef)[NSData dataWithBytesNoCopy:(void *)d length:n freeWhenDone:NO], NULL); CGImageRef im = s ? CGImageSourceCreateImageAtIndex(s, 0, NULL) : NULL; if (s) CFRelease(s); if (!im) return 0;
  size_t W = CGImageGetWidth(im), H = CGImageGetHeight(im), bpp = CGImageGetBitsPerPixel(im) / 8, row = CGImageGetBytesPerRow(im); CGImageAlphaInfo ai = CGImageGetAlphaInfo(im); CGBitmapInfo bo = CGImageGetBitmapInfo(im) & kCGBitmapByteOrderMask;
  int alpha = ai == kCGImageAlphaLast, ok = CGImageGetBitsPerComponent(im) == 8 && (bo == kCGBitmapByteOrderDefault || bo == kCGBitmapByteOrder32Big) && ((bpp == 4 && (alpha || ai == kCGImageAlphaNoneSkipLast)) || (bpp == 3 && ai == kCGImageAlphaNone));
  CFDataRef b = ok ? CGDataProviderCopyData(CGImageGetDataProvider(im)) : NULL; uint32_t *o = NULL;
  if (b && (size_t)CFDataGetLength(b) >= row * (H - 1) + W * bpp && (o = malloc(W * H * 4))) { const uint8_t *p = CFDataGetBytePtr(b);
    for (size_t y = 0; y < H; y++) for (size_t x = 0; x < W; x++) { const uint8_t *q = p + y * row + x * bpp; o[y * W + x] = (alpha ? (uint32_t)q[3] : 255u) << 24 | (uint32_t)q[0] << 16 | (uint32_t)q[1] << 8 | q[2]; } }
  if (!ok) gw_log("webp: layout not known (%zu bytes a pixel, alpha %d, order %x)", bpp, (int)ai, (unsigned)bo);
  if (b) CFRelease(b); CGImageRelease(im); *px = o; *w = (int)W; *h = (int)H; return o != NULL; } }
#else
int webp_decode(const unsigned char *d, size_t n, uint32_t **px, int *w, int *h) { (void)d; (void)n; (void)px; (void)w; (void)h; return 0; }   // phones have no texture pack
#endif
void mtl_release(void *tex) { if (tex) CFBridgingRelease(tex); }

void mtl_upload(void *tex, const uint32_t *argb, int w, int h) {
  need_cb(); end_enc();
  id<MTLTexture> dst = (__bridge id<MTLTexture>)tex;
  if (tscale(dst) != 1) { id<MTLTexture> st = (__bridge_transfer id<MTLTexture>)mtl_texture_k(NULL, w, h, 0, 1);
    mtl_upload((__bridge void *)st, argb, w, h); draw_copy(st, dst, 0); return; }
  id<MTLBuffer> b = [dev newBufferWithBytes:argb length:(size_t)w * h * 4 options:MTLResourceStorageModeShared];
  id<MTLBlitCommandEncoder> bl = [cb blitCommandEncoder];
  [bl copyFromBuffer:b sourceOffset:0 sourceBytesPerRow:(size_t)w * 4 sourceBytesPerImage:(size_t)w * h * 4 sourceSize:MTLSizeMake(w, h, 1)
           toTexture:(__bridge id<MTLTexture>)tex destinationSlice:0 destinationLevel:0 destinationOrigin:MTLOriginMake(0, 0, 0)];
  [bl endEncoding];
}

void mtl_upload_rect(void *tex, const uint32_t *argb, int x, int y, int w, int h) { @autoreleasepool {
  need_cb(); end_enc();
  id<MTLBuffer> b = [dev newBufferWithBytes:argb length:(size_t)w * h * 4 options:MTLResourceStorageModeShared]; id<MTLBlitCommandEncoder> bl = [cb blitCommandEncoder];
  [bl copyFromBuffer:b sourceOffset:0 sourceBytesPerRow:(size_t)w * 4 sourceBytesPerImage:(size_t)w * h * 4 sourceSize:MTLSizeMake(w, h, 1)
           toTexture:(__bridge id<MTLTexture>)tex destinationSlice:0 destinationLevel:0 destinationOrigin:MTLOriginMake(x, y, 0)];
  [bl endEncoding]; } }

static void begin_pass(id<MTLTexture> rt, id<MTLTexture> ds) {
  if (enc && enc_rt == rt && enc_ds == ds) return;
  need_cb(); end_enc();
  GwTwin *tw = ds && tscale(rt) != 1 ? twin_of(rt, mtl_msaa == 4) : nil;
  if (!tw && !ds && mtl_msaa == 4) twin_stale(rt);
  if (tw && !tw->fresh) {   // start the twin from what the target shows now
    if (!copyp4) { MTLRenderPipelineDescriptor *d = [MTLRenderPipelineDescriptor new]; d.vertexFunction = [lib newFunctionWithName:@"vs_blit"]; d.fragmentFunction = [lib newFunctionWithName:@"fs_copy"];
      d.colorAttachments[0].pixelFormat = MTLPixelFormatBGRA8Unorm; d.rasterSampleCount = 4; copyp4 = [dev newRenderPipelineStateWithDescriptor:d error:nil]; }
    MTLRenderPassDescriptor *q = [MTLRenderPassDescriptor renderPassDescriptor]; q.colorAttachments[0].texture = tw->c; q.colorAttachments[0].loadAction = MTLLoadActionDontCare; q.colorAttachments[0].storeAction = MTLStoreActionStore;
    id<MTLRenderCommandEncoder> e = [cb renderCommandEncoderWithDescriptor:q]; [e setRenderPipelineState:copyp4]; [e setFragmentTexture:rt atIndex:0]; [e setFragmentSamplerState:s_near atIndex:0];
    [e drawPrimitives:MTLPrimitiveTypeTriangleStrip vertexStart:0 vertexCount:4]; [e endEncoding]; tw->fresh = 1; }
  if (tw) {
    MTLRenderPassDescriptor *p = [MTLRenderPassDescriptor renderPassDescriptor];
    p.colorAttachments[0].texture = tw->c; p.colorAttachments[0].resolveTexture = rt; p.colorAttachments[0].loadAction = MTLLoadActionLoad; p.colorAttachments[0].storeAction = MTLStoreActionStoreAndMultisampleResolve;
    p.depthAttachment.texture = tw->d; p.depthAttachment.loadAction = MTLLoadActionLoad; p.depthAttachment.storeAction = MTLStoreActionStore;
    enc = [cb renderCommandEncoderWithDescriptor:p]; enc_rt = rt; enc_ds = ds; enc_ms = 1; [enc setDepthClipMode:MTLDepthClipModeClamp]; return; }
  MTLRenderPassDescriptor *p = [MTLRenderPassDescriptor renderPassDescriptor];
  p.colorAttachments[0].texture = rt; p.colorAttachments[0].loadAction = MTLLoadActionLoad; p.colorAttachments[0].storeAction = MTLStoreActionStore;
  if (ds) { p.depthAttachment.texture = ds; p.depthAttachment.loadAction = MTLLoadActionLoad; p.depthAttachment.storeAction = MTLStoreActionStore; }
  enc = [cb renderCommandEncoderWithDescriptor:p]; enc_rt = rt; enc_ds = ds;
  [enc setDepthClipMode:MTLDepthClipModeClamp];
}
static id<MTLTexture> depth_for(id<MTLTexture> rt, void *ds) {
  if (!ds) return nil; id<MTLTexture> d = (__bridge id<MTLTexture>)ds;
  if (d.width != rt.width || d.height != rt.height) { static int warned; if (!warned++) gw_log("metal: depth %lux%lu != target %lux%lu, depth off", d.width, d.height, rt.width, rt.height); return nil; }
  return d;
}
static MTLBlendFactor bf(uint32_t f) {
  switch (f) { case 1: return MTLBlendFactorZero; case 2: return MTLBlendFactorOne; case 3: return MTLBlendFactorSourceColor; case 4: return MTLBlendFactorOneMinusSourceColor;
    case 5: case 12: return MTLBlendFactorSourceAlpha; case 6: case 13: return MTLBlendFactorOneMinusSourceAlpha; case 7: return MTLBlendFactorDestinationAlpha;
    case 8: return MTLBlendFactorOneMinusDestinationAlpha; case 9: return MTLBlendFactorDestinationColor; case 10: return MTLBlendFactorOneMinusDestinationColor;
    case 11: return MTLBlendFactorSourceAlphaSaturated; case 14: return MTLBlendFactorBlendColor; case 15: return MTLBlendFactorOneMinusBlendColor; }
  return MTLBlendFactorOne;
}
static MTLBlendOperation bo(uint32_t o) { switch (o) { case 2: return MTLBlendOperationSubtract; case 3: return MTLBlendOperationReverseSubtract; case 4: return MTLBlendOperationMin; case 5: return MTLBlendOperationMax; } return MTLBlendOperationAdd; }
static int pipe_list;   // 1: the next pipeline takes vertices + indices
static id<MTLRenderPipelineState> pipe_for(const MtlFixed *f, int hasdepth, int clear) {
  uint64_t key = clear ? (1ull << 63) | ((uint64_t)hasdepth << 1) | (f->wmask ? 1 : 0) | ((uint64_t)f->wmask << 4)
    : ((uint64_t)f->blend) | (uint64_t)f->sbf << 1 | (uint64_t)f->dbf << 5 | (uint64_t)f->bop << 9 | (uint64_t)f->sepa << 12 | (uint64_t)f->sba << 13 | (uint64_t)f->dba << 17 | (uint64_t)f->wmask << 21 | (uint64_t)hasdepth << 25;
  int cut = !clear && enc_ms && f->cut; if (enc_ms) key |= 1ull << 62; if (cut) key |= 1ull << 61; if (pipe_list) key |= 1ull << 60;
  NSNumber *k = @(key); id<MTLRenderPipelineState> p = pipes[k]; if (p) return p;
  MTLRenderPipelineDescriptor *d = [MTLRenderPipelineDescriptor new];
  d.vertexFunction = [lib newFunctionWithName:clear ? @"vs_clear" : pipe_list ? @"vs_list" : @"vs_main"]; d.fragmentFunction = [lib newFunctionWithName:clear ? @"fs_clear" : cut ? @"fs_main_cut" : @"fs_main"];
  MTLRenderPipelineColorAttachmentDescriptor *c = d.colorAttachments[0]; c.pixelFormat = MTLPixelFormatBGRA8Unorm;
  uint32_t wm = f->wmask; c.writeMask = (wm & 1 ? MTLColorWriteMaskRed : 0) | (wm & 2 ? MTLColorWriteMaskGreen : 0) | (wm & 4 ? MTLColorWriteMaskBlue : 0) | (wm & 8 ? MTLColorWriteMaskAlpha : 0);
  if (!clear && f->blend) { c.blendingEnabled = YES; c.sourceRGBBlendFactor = bf(f->sbf); c.destinationRGBBlendFactor = bf(f->dbf); c.rgbBlendOperation = bo(f->bop);
    if (f->sepa) { c.sourceAlphaBlendFactor = bf(f->sba); c.destinationAlphaBlendFactor = bf(f->dba); c.alphaBlendOperation = MTLBlendOperationAdd; }
    else { c.sourceAlphaBlendFactor = bf(f->sbf); c.destinationAlphaBlendFactor = bf(f->dbf); c.alphaBlendOperation = bo(f->bop); } }
  if (hasdepth) d.depthAttachmentPixelFormat = MTLPixelFormatDepth32Float;
  if (enc_ms) d.rasterSampleCount = 4;
  NSError *e = nil; p = [dev newRenderPipelineStateWithDescriptor:d error:&e];
  if (!p) { gw_log("metal: pipeline failed: %s", e.localizedDescription.UTF8String); return nil; }
  pipes[k] = p; return p;
}
static id<MTLDepthStencilState> ds_for(uint32_t zen, uint32_t zfunc, uint32_t zwrite) {
  NSNumber *k = @(zen | zfunc << 1 | zwrite << 5); id<MTLDepthStencilState> s = dss[k]; if (s) return s;
  MTLDepthStencilDescriptor *d = [MTLDepthStencilDescriptor new];
  d.depthCompareFunction = zen ? (MTLCompareFunction)(zfunc >= 1 && zfunc <= 8 ? zfunc - 1 : 7) : MTLCompareFunctionAlways;
  d.depthWriteEnabled = zen && zwrite;
  s = [dev newDepthStencilStateWithDescriptor:d]; dss[k] = s; return s;
}
static id<MTLSamplerState> samp_for(uint32_t v) {
  NSNumber *k = @(v); id<MTLSamplerState> s = samps[k]; if (s) return s;
  MTLSamplerDescriptor *d = [MTLSamplerDescriptor new];
  d.minFilter = d.magFilter = (v & 1) ? MTLSamplerMinMagFilterLinear : MTLSamplerMinMagFilterNearest;
  MTLSamplerAddressMode m[4] = {MTLSamplerAddressModeRepeat, MTLSamplerAddressModeRepeat, MTLSamplerAddressModeMirrorRepeat, MTLSamplerAddressModeClampToEdge};
  d.sAddressMode = m[(v >> 4) & 3]; d.tAddressMode = m[(v >> 8) & 3];
  if (v & 1 << 12) d.mipFilter = MTLSamplerMipFilterLinear;   // textures with smaller levels only
  s = [dev newSamplerStateWithDescriptor:d]; samps[k] = s; return s;
}
static void scissor(id<MTLTexture> rt, int x0, int y0, int x1, int y1) {
  double k = tscale(rt); if (k != 1) { x0 = (int)lround(x0 * k); y0 = (int)lround(y0 * k); x1 = (int)lround(x1 * k); y1 = (int)lround(y1 * k); }
  if (x0 < 0) x0 = 0; if (y0 < 0) y0 = 0; if (x1 > (int)rt.width) x1 = (int)rt.width; if (y1 > (int)rt.height) y1 = (int)rt.height;
  if (x1 <= x0 || y1 <= y0) { x0 = y0 = 0; x1 = y1 = 0; }
  [enc setScissorRect:(MTLScissorRect){(NSUInteger)x0, (NSUInteger)y0, (NSUInteger)(x1 - x0), (NSUInteger)(y1 - y0)}];
}

// Comparison mode: every target has a second one, reached through the first
int mtl_shadow; static const char shadow_key;
static id<MTLTexture> shadow_of(id<MTLTexture> t, int make) {
  if (!t) return nil; id<MTLTexture> s = objc_getAssociatedObject(t, &shadow_key); if (s || !make) return s;
  int depth = t.pixelFormat == MTLPixelFormatDepth32Float; MTLTextureDescriptor *d = [MTLTextureDescriptor texture2DDescriptorWithPixelFormat:t.pixelFormat width:t.width height:t.height mipmapped:NO];
  d.usage = MTLTextureUsageShaderRead | MTLTextureUsageRenderTarget; d.storageMode = MTLStorageModePrivate; s = [dev newTextureWithDescriptor:d]; s.label = t.label;
  if (!depth) draw_copy(t, s, 0);
  objc_setAssociatedObject(t, &shadow_key, s, OBJC_ASSOCIATION_RETAIN); return s; }
void mtl_shadow_compare(void *bb, const char *dir) {
  static long frames, same; static int shots; static unsigned worst; id<MTLTexture> a = (__bridge id<MTLTexture>)bb, b = shadow_of(a, 0); if (!b) return;
  need_cb(); end_enc(); size_t W = a.width, H = a.height, P = W * 4; id<MTLBuffer> q[2]; id<MTLBlitCommandEncoder> bl = [cb blitCommandEncoder];
  for (int i = 0; i < 2; i++) { q[i] = [dev newBufferWithLength:P * H options:MTLResourceStorageModeShared];
    [bl copyFromTexture:i ? b : a sourceSlice:0 sourceLevel:0 sourceOrigin:MTLOriginMake(0, 0, 0) sourceSize:MTLSizeMake(W, H, 1) toBuffer:q[i] destinationOffset:0 destinationBytesPerRow:P destinationBytesPerImage:P * H]; }
  [bl endEncoding]; id<MTLCommandBuffer> c = cb; commit(); [c waitUntilCompleted];
  const uint8_t *x = q[0].contents, *y = q[1].contents; unsigned n1 = 0, n8 = 0, n32 = 0; int mx = 0;
  for (size_t i = 0; i < W * H; i++, x += 4, y += 4) { int e = 0; for (int k = 0; k < 3; k++) { int d = abs(x[k] - y[k]); if (d > e) e = d; } n1 += e > 0; n8 += e > 8; n32 += e > 32; if (e > mx) mx = e; }
  frames++; same += !n1; int isworst = n32 > worst + worst / 2 + 20 || (n32 > worst && n32 >= 6); if (n32 > worst) worst = n32;
  if (frames <= 9 || frames % 100 == 0 || isworst) gw_log("compare: frame %ld, %zux%zu: %u pixels differ, %u by more than 8, %u by more than 32 (largest %d); %ld frames identical, worst frame %u", frames, W, H, n1, n8, n32, mx, same, worst);
  // what each clearly different pixel is: at an edge its colour lies within what the other picture has in the 3 x 3 pixels around it
  // (rounding moved the edge by a pixel); "odd" is a colour that is nowhere near it: a hole, a wrong triangle or a wrong depth
  if (n32 && (isworst || frames % 100 == 0)) { const uint8_t *o[2] = {q[0].contents, q[1].contents}; unsigned odd = 0, said = 0;
    for (size_t i = 0; i < W * H; i++) { int e = 0, out = 0; for (int k = 0; k < 3; k++) { int d = abs(o[0][i * 4 + k] - o[1][i * 4 + k]); if (d > e) e = d; } if (e <= 32) continue;
      long X = i % W, Y = i / W; for (int s = 0; s < 2; s++) for (int k = 0; k < 3; k++) { int lo = 255, hi = 0, v = o[s][i * 4 + k];
        for (long yy = Y - 1; yy <= Y + 1; yy++) for (long xx = X - 1; xx <= X + 1; xx++) if (xx >= 0 && yy >= 0 && xx < (long)W && yy < (long)H) { int c = o[!s][(yy * W + xx) * 4 + k]; if (c < lo) lo = c; if (c > hi) hi = c; }
        if (v < lo - 16 || v > hi + 16) out = 1; }
      odd += out; if ((out || isworst) && said++ < 16) gw_log("compare: pixel %ld,%ld old %02x%02x%02x new %02x%02x%02x%s", X, Y, o[0][i * 4 + 2], o[0][i * 4 + 1], o[0][i * 4], o[1][i * 4 + 2], o[1][i * 4 + 1], o[1][i * 4], out ? " ODD" : " edge"); }
    gw_log("compare: frame %ld: %u clearly different pixels, %u at an edge, %u odd", frames, n32, n32 - odd, odd); }
  if (isworst && shots < 12) { char p[1300]; for (int i = 0; i < 2; i++) { snprintf(p, sizeof p, "%s/compare-%02d-%s.png", dir, shots, i ? "new" : "old"); png_write_argb(p, q[i].contents, (int)W, (int)H, (int)W, 1); } gw_log("compare: pictures %02d written", shots); shots++; }
}

void mtl_clear(void *rtp, void *dsp, int x0, int y0, int x1, int y1, int fl, uint32_t col, float z) {
  id<MTLTexture> rt = (__bridge id<MTLTexture>)rtp, ds = nil;
  if (!rt) { return; }   // depth-only clear without a colour target is not used by the game
  if (mtl_shadow) { rt = shadow_of(rt, 1); dsp = (__bridge void *)shadow_of((__bridge id<MTLTexture>)dsp, 1); }
  ds = (fl & 2) ? depth_for(rt, dsp) : nil;
  if (!(fl & 1) && !ds) return;
  if (x1 <= x0 || y1 <= y0) return;
  begin_pass(rt, ds ? ds : enc_rt == rt ? enc_ds : depth_for(rt, dsp));
  MtlFixed f = {0}; f.wmask = (fl & 1) ? 15 : 0;
  id<MTLRenderPipelineState> p = pipe_for(&f, enc_ds != nil, 1); if (!p) return;
  [enc setRenderPipelineState:p];
  [enc setDepthStencilState:ds_for(ds ? 1 : 0, 8, ds ? 1 : 0)];
  [enc setCullMode:MTLCullModeNone];
  scissor(rt, x0, y0, x1, y1);
  float zc[4] = {z, 0, 0, 0}, c[4] = {((col >> 16) & 255) / 255.f, ((col >> 8) & 255) / 255.f, (col & 255) / 255.f, (col >> 24) / 255.f};
  [enc setVertexBytes:zc length:16 atIndex:0]; [enc setFragmentBytes:c length:16 atIndex:0];
  [enc drawPrimitives:MTLPrimitiveTypeTriangleStrip vertexStart:0 vertexCount:4];
}

static void draw_any(void *rtp, void *dsp, const MtlUni *u, const MtlFixed *f, void *const tex[8], int x0, int y0, int x1, int y1, const MtlV *v, int nv, const uint32_t *idx, int ni, const float *map, uint32_t cull);
void mtl_draw(void *rtp, void *dsp, const MtlUni *u, const MtlFixed *f, void *const tex[8], int x0, int y0, int x1, int y1, const MtlV *v, int nv) { draw_any(rtp, dsp, u, f, tex, x0, y0, x1, y1, v, nv, NULL, 0, NULL, 1); }
void mtl_draw_list(void *rtp, void *dsp, const MtlUni *u, const MtlFixed *f, void *const tex[8], int x0, int y0, int x1, int y1, const MtlV *v, int nv, const uint32_t *idx, int ni, const float map[8], uint32_t cull) {
  if (ni > 0) draw_any(rtp, dsp, u, f, tex, x0, y0, x1, y1, v, nv, idx, ni, map, cull); }
static void draw_any(void *rtp, void *dsp, const MtlUni *u, const MtlFixed *f, void *const tex[8], int x0, int y0, int x1, int y1, const MtlV *v, int nv, const uint32_t *idx, int ni, const float *map, uint32_t cull) {
  if (nv <= 0) return;
  id<MTLTexture> rt = (__bridge id<MTLTexture>)rtp;
  if (mtl_shadow && rt) { rt = shadow_of(rt, 1); dsp = (__bridge void *)shadow_of((__bridge id<MTLTexture>)dsp, 1); }
  id<MTLTexture> ds = depth_for(rt, dsp);
  begin_pass(rt, ds);
  pipe_list = idx != NULL; id<MTLRenderPipelineState> p = pipe_for(f, enc_ds != nil, 0); pipe_list = 0; if (!p) return;
  [enc setRenderPipelineState:p];
  [enc setDepthStencilState:ds_for(f->zen && enc_ds != nil, f->zfunc, f->zwrite)];
  // the old way culls on the CPU side (signed-area rule of the rasteriser); a list is culled here, the same rule: 3 drops anticlockwise, 2 clockwise
  [enc setFrontFacingWinding:MTLWindingClockwise]; [enc setCullMode:idx && cull == 3 ? MTLCullModeBack : idx && cull == 2 ? MTLCullModeFront : MTLCullModeNone];
  if (f->blend) [enc setBlendColorRed:((f->bfactor >> 16) & 255) / 255.f green:((f->bfactor >> 8) & 255) / 255.f blue:(f->bfactor & 255) / 255.f alpha:(f->bfactor >> 24) / 255.f];
  scissor(rt, x0, y0, x1, y1);
  size_t vn = (size_t)nv * sizeof(MtlV), in = (vn + 15) & ~(size_t)15, n = idx ? in + (size_t)ni * 4 : vn;
  if (!vbuf || vbuf_off + n > vbuf.length) { size_t cap = n > (8u << 20) ? n : (8u << 20); vbuf = [dev newBufferWithLength:cap options:MTLResourceStorageModeShared]; vbuf_off = 0; }
  memcpy((char *)vbuf.contents + vbuf_off, v, vn); size_t io = vbuf_off + in; if (idx) { memcpy((char *)vbuf.contents + io, idx, (size_t)ni * 4); [enc setVertexBytes:map length:32 atIndex:2]; }
  [enc setVertexBuffer:vbuf offset:vbuf_off atIndex:0]; vbuf_off += (n + 255) & ~(size_t)255;
  [enc setVertexBytes:u length:sizeof *u atIndex:1]; [enc setFragmentBytes:u length:sizeof *u atIndex:1];
  for (int i = 0; i < 4; i++) {
    id<MTLTexture> t = tex[i] ? (__bridge id<MTLTexture>)tex[i] : nil;
    if (mtl_shadow && t) { id<MTLTexture> z = shadow_of(t, 0); if (z) t = z; }
    if (t == rt) { static int warned; if (!warned++) gw_log("metal: draw samples its own render target; texture dropped"); t = nil; }
    [enc setFragmentTexture:t atIndex:i]; [enc setFragmentSamplerState:samp_for(f->samp[i] | (t.mipmapLevelCount > 1 && (f->samp[i] & 1)) << 12) atIndex:i];
  }
  if (idx) [enc drawIndexedPrimitives:MTLPrimitiveTypeTriangle indexCount:ni indexType:MTLIndexTypeUInt32 indexBuffer:vbuf indexBufferOffset:io];
  else [enc drawPrimitives:MTLPrimitiveTypeTriangle vertexStart:0 vertexCount:nv];
}

void mtl_attach_layer(void *l) { layer = (__bridge CAMetalLayer *)l; }
// iOS: which side of the drawable the picture sits against (-1 left, 0 centre, 1 right): the notch side keeps the black strip
static volatile int layer_align;
void mtl_layer_align(int a) { layer_align = a; }
// iOS (the admin 15 Dec): the picture is fitted into this part of the drawable (fractions 0..1), centred; the rest stays black
static double layer_place[4]; static volatile int layer_placed;
void mtl_layer_place(double fx, double fy, double fw, double fh) {
  layer_place[0] = fx; layer_place[1] = fy; layer_place[2] = fw; layer_place[3] = fh; __atomic_store_n(&layer_placed, 1, __ATOMIC_RELEASE); }
void mtl_layer_stats(unsigned long long *shown, unsigned long long *missed) { *shown = layer_presents; *missed = layer_misses; }
static volatile int layer_paused; static unsigned long long layer_skipped;
// iOS: no GPU work while the app is in the background (the system kills apps that submit it); frames are dropped meanwhile.
void mtl_layer_pause(int on) { layer_paused = on; }
unsigned long long mtl_layer_skipped(void) { return layer_skipped; }
int mtl_unseen;   // set by d3d9.c just before mtl_present, same thread
static void present_layer(id<MTLTexture> bbt, int w, int h) {
  { extern int pace_state(void); if (pace_state() == 2 || mtl_unseen) { layer_skipped++; return; } }   // window not visible (host/pace.c), or the frame was not drawn
  if (layer_paused) { layer_skipped++; usleep(200000); return; }   // and slow the game to ~5 frames a second (battery, iOS background CPU limit)
  if (!blitp) {
    MTLRenderPipelineDescriptor *d = [MTLRenderPipelineDescriptor new];
    d.vertexFunction = [lib newFunctionWithName:@"vs_blit"]; d.fragmentFunction = [lib newFunctionWithName:@"fs_blit"];
    d.colorAttachments[0].pixelFormat = MTLPixelFormatBGRA8Unorm; NSError *e = nil;
    blitp = [dev newRenderPipelineStateWithDescriptor:d error:&e];
    if (!blitp) { gw_log("metal: blit pipeline failed: %s; window present falls back to the CPU path", e.localizedDescription.UTF8String); layer = nil; return; }
    MTLSamplerDescriptor *sd = [MTLSamplerDescriptor new]; sd.minFilter = sd.magFilter = MTLSamplerMinMagFilterLinear;
    sd.sAddressMode = sd.tAddressMode = MTLSamplerAddressModeClampToEdge; blits = [dev newSamplerStateWithDescriptor:sd];
    if (layer.device != dev) layer.device = dev;
    gw_log("metal: presenting to the window's CAMetalLayer");
  }
  id<CAMetalDrawable> dr = [layer nextDrawable];
  if (!dr) { layer_misses++; return; }
  double dw = dr.texture.width, dh = dr.texture.height, sc = MIN(dw / w, dh / h), vw = w * sc, vh = h * sc;
  MTLRenderPassDescriptor *p = [MTLRenderPassDescriptor renderPassDescriptor];
  p.colorAttachments[0].texture = dr.texture; p.colorAttachments[0].loadAction = MTLLoadActionClear;
  p.colorAttachments[0].clearColor = MTLClearColorMake(0, 0, 0, 1); p.colorAttachments[0].storeAction = MTLStoreActionStore;
  id<MTLRenderCommandEncoder> e = [cb renderCommandEncoderWithDescriptor:p];
  id<MTLRenderPipelineState> pipe = blitp; id<MTLSamplerState> ps = blits; double bw = bbt.width, bh = bbt.height;
  if (__atomic_load_n(&layer_placed, __ATOMIC_ACQUIRE)) {
    double px = layer_place[0] * dw, py = layer_place[1] * dh, pw = layer_place[2] * dw, ph = layer_place[3] * dh, s2 = MIN(pw / w, ph / h);
    vw = floor(w * s2); vh = floor(h * s2);
    double vx = floor(px + (pw - vw) / 2), vy = floor(py + (ph - vh) / 2);
    if (vx < 0 || vy < 0 || vx + vw > dw || vy + vh > dh) {
      // iOS zoom (17 Dec, native/ios/app touchbar.m): the placed picture is bigger than the drawable; draw only the part of it
      // that is on the drawable (the viewport stays inside the drawable, the quad's uv picks that part)
      double x0 = MAX(0, vx), y0 = MAX(0, vy), x1 = MIN(dw, vx + vw), y1 = MIN(dh, vy + vh);
      if (!blitpart) {
        MTLRenderPipelineDescriptor *d = [MTLRenderPipelineDescriptor new]; NSError *err = nil;
        d.vertexFunction = [lib newFunctionWithName:@"vs_blit_part"]; d.fragmentFunction = [lib newFunctionWithName:@"fs_blit"];
        d.colorAttachments[0].pixelFormat = MTLPixelFormatBGRA8Unorm; blitpart = [dev newRenderPipelineStateWithDescriptor:d error:&err];
        if (!blitpart) gw_log("metal: zoom pipeline failed: %s", err.localizedDescription.UTF8String);
      }
      if (blitpart && x1 - x0 >= 1 && y1 - y0 >= 1) {
        float r[4] = {(float)((x0 - vx) / vw), (float)((y0 - vy) / vh), (float)((x1 - x0) / vw), (float)((y1 - y0) / vh)};
        [e setViewport:(MTLViewport){x0, y0, x1 - x0, y1 - y0, 0, 1}]; [e setVertexBytes:r length:sizeof r atIndex:0]; pipe = blitpart;
      } else [e setViewport:(MTLViewport){MAX(0, vx), MAX(0, vy), MIN(dw, vw), MIN(dh, vh), 0, 1}];
    } else
    [e setViewport:(MTLViewport){vx, vy, vw, vh, 0, 1}];
  } else if (tscale(bbt) != 1 && fabs(vw - bw) < 1.5 && fabs(vh - bh) < 1.5 && bw <= dw && bh <= dh) {
    // the picture was drawn at the window's own pixels: copy it pixel for pixel (the most that is left is a black line at an edge)
    [e setViewport:(MTLViewport){floor((dw - bw) / 2), floor((dh - bh) / 2), bw, bh, 0, 1}]; ps = s_near;
  } else
  [e setViewport:(MTLViewport){layer_align < 0 ? 0 : layer_align > 0 ? floor(dw - vw) : floor((dw - vw) / 2), floor((dh - vh) / 2), vw, vh, 0, 1}];
  [e setRenderPipelineState:pipe]; [e setFragmentTexture:bbt atIndex:0]; [e setFragmentSamplerState:ps atIndex:0];
  [e drawPrimitives:MTLPrimitiveTypeTriangleStrip vertexStart:0 vertexCount:4]; [e endEncoding];
  if (__atomic_load_n(&burst_n, __ATOMIC_ACQUIRE) && !layer.framebufferOnly) { static dispatch_queue_t bq; if (!bq) bq = dispatch_queue_create("burst", dispatch_queue_attr_make_with_qos_class(NULL, QOS_CLASS_UTILITY, 0));
    int l = burst_r[0], t = burst_r[1], w2 = burst_r[2], h2 = burst_r[3];
    if (l >= 0 && t >= 0 && l + w2 <= (int)dw && t + h2 <= (int)dh) { id<MTLBuffer> b = [dev newBufferWithLength:(size_t)w2 * h2 * 4 options:MTLResourceStorageModeShared]; id<MTLBlitCommandEncoder> bl = [cb blitCommandEncoder];
      [bl copyFromTexture:dr.texture sourceSlice:0 sourceLevel:0 sourceOrigin:MTLOriginMake(l, t, 0) sourceSize:MTLSizeMake(w2, h2, 1) toBuffer:b destinationOffset:0 destinationBytesPerRow:(size_t)w2 * 4 destinationBytesPerImage:(size_t)w2 * h2 * 4]; [bl endEncoding];
      NSString *f = [NSString stringWithFormat:@"%s-%02d.png", burst_path, burst_i]; [cb addCompletedHandler:^(id<MTLCommandBuffer> c) { dispatch_async(bq, ^{ png_write_argb(f.UTF8String, b.contents, w2, h2, w2, 1); }); }]; }
    burst_i++; __atomic_sub_fetch(&burst_n, 1, __ATOMIC_ACQ_REL); }
  char *snap = __atomic_exchange_n(&layer_snap, NULL, __ATOMIC_ACQ_REL);
  if (snap && !layer.framebufferOnly) {
    int tw = (int)dw, th = (int)dh; id<MTLBuffer> b = [dev newBufferWithLength:(size_t)tw * th * 4 options:MTLResourceStorageModeShared];
    id<MTLBlitCommandEncoder> bl = [cb blitCommandEncoder];
    [bl copyFromTexture:dr.texture sourceSlice:0 sourceLevel:0 sourceOrigin:MTLOriginMake(0, 0, 0) sourceSize:MTLSizeMake(tw, th, 1)
               toBuffer:b destinationOffset:0 destinationBytesPerRow:(size_t)tw * 4 destinationBytesPerImage:(size_t)tw * th * 4];
    [bl endEncoding];
    [cb addCompletedHandler:^(id<MTLCommandBuffer> c) { (void)c; png_write_argb(snap, b.contents, tw, th, tw, 1);
      gw_log("metal: drawable %dx%d written to %s", tw, th, snap); free(snap); }];
  } else if (snap) { gw_log("metal: drawable snapshot needs GW_LAYER_SNAP=1"); free(snap); }
  [cb presentDrawable:dr]; layer_presents++;
}

int mtl_front_rare;
void mtl_present(void *bb, int w, int h, uint32_t *front, void (*done)(void)) {
  need_cb(); end_enc();
  if (layer) present_layer((__bridge id<MTLTexture>)bb, w, h);
  static uint64_t last; uint64_t now = clock_gettime_nsec_np(CLOCK_UPTIME_RAW);
  if (mtl_front_rare && layer && now - last < 500000000ull) { [cb addCompletedHandler:^(id<MTLCommandBuffer> c) { (void)c; gpu_frame(); if (done) done(); }]; commit(); return; }
  last = now;
  id<MTLTexture> src = (__bridge id<MTLTexture>)bb;
  if (tscale(src) != 1) { id<MTLTexture> st = stage(w, h); draw_copy(src, st, 1); src = st; }
  id<MTLBuffer> b = [dev newBufferWithLength:(size_t)w * h * 4 options:MTLResourceStorageModeShared];
  id<MTLBlitCommandEncoder> bl = [cb blitCommandEncoder];
  [bl copyFromTexture:src sourceSlice:0 sourceLevel:0 sourceOrigin:MTLOriginMake(0, 0, 0) sourceSize:MTLSizeMake(w, h, 1)
             toBuffer:b destinationOffset:0 destinationBytesPerRow:(size_t)w * 4 destinationBytesPerImage:(size_t)w * h * 4];
  [bl endEncoding];
  [cb addCompletedHandler:^(id<MTLCommandBuffer> c) { (void)c; gpu_frame(); memcpy(front, b.contents, (size_t)w * h * 4); if (done) done(); }];
  commit();
}

uint8_t *mtl_copy_out(void *tex, int *w, int *h) { @autoreleasepool {   // test aid: every real pixel of a picture (malloc)
  id<MTLTexture> t = (__bridge id<MTLTexture>)tex; need_cb(); end_enc(); size_t W = t.width, H = t.height; id<MTLBuffer> b = [dev newBufferWithLength:W * 4 * H options:MTLResourceStorageModeShared]; id<MTLBlitCommandEncoder> bl = [cb blitCommandEncoder];
  [bl copyFromTexture:t sourceSlice:0 sourceLevel:0 sourceOrigin:MTLOriginMake(0, 0, 0) sourceSize:MTLSizeMake(W, H, 1) toBuffer:b destinationOffset:0 destinationBytesPerRow:W * 4 destinationBytesPerImage:W * 4 * H]; [bl endEncoding];
  id<MTLCommandBuffer> c = cb; commit(); [c waitUntilCompleted]; uint8_t *o = malloc(W * 4 * H); memcpy(o, b.contents, W * 4 * H); *w = (int)W; *h = (int)H; return o; } }
void mtl_finish(void) {
  need_cb(); id<MTLCommandBuffer> c = cb; commit(); [c waitUntilCompleted];
}
void mtl_readback(void *tex, uint8_t *dst, int pitch, int w, int h) { @autoreleasepool {
  id<MTLTexture> t = (__bridge id<MTLTexture>)tex;
  if (tscale(t) != 1) { id<MTLTexture> st = stage(w, h); draw_copy(t, st, 1); id<MTLCommandBuffer> c = cb; commit(); [c waitUntilCompleted]; tex = (__bridge void *)st; }
  [(__bridge id<MTLTexture>)tex getBytes:dst bytesPerRow:pitch fromRegion:MTLRegionMake2D(0, 0, w, h) mipmapLevel:0];
} }
// The emulator thread has no autorelease pool: every encode/sync runs inside one so command buffers, encoders and
// descriptors are freed per batch instead of accumulating for the whole session.
void mtl_pool(void (*fn)(void *), void *arg) { @autoreleasepool { fn(arg); } }
