// mtl.h: Metal backend of the D3D9 shim (METAL-PLAN.md, review console d13). d3d9.c keeps the vertex pipeline and the
// batch ring; with GW_RENDERER=metal each queued job is encoded into Metal instead of the CPU band rasteriser.
// Surfaces stay in guest memory for the guest; their GPU copies are MTLTextures held in Obj->mt.
#pragma once
#include <stdint.h>

typedef struct { float pos[4]; float c[4]; float sp[4]; float t[4][2]; float fog; float pad[3]; } MtlV;   // pos = x, y, z, 1/w (attributes pre-multiplied by 1/w, as SV)

// Per-draw uniforms (layout shared with the MSL source in mtl.m: plain 32-bit fields only).
typedef struct {
  uint32_t st[8][12];   // per stage: 0 cop 1 c1 2 c2 3 aop 4 a1 5 a2 6 tci 7 c0 8 a0 9 result 10 hastex 11 -
  uint32_t nst, tfactor, specen, fogon, fogtab, fogw, fogcol, atest, afunc, aref, ui, pad1;   // ui: 0 plain sampler, 1 linear, 2 smooth-sharp, 3 one texel per pixel (ui_sample in mtl.m)
  float fogstart, fogend, fogdens, pad2;
  float rtw, rth, pofs, pad4;   // pofs: pixel-centre offset in guest pixels (0.5 at guest size)
} MtlUni;

typedef struct {   // fixed-function state the pipeline / depth / sampler objects are keyed on
  uint32_t blend, sbf, dbf, bop, sepa, sba, dba, wmask, bfactor;
  uint32_t zen, zfunc, zwrite;
  uint32_t samp[8];  // per stage: bit 0 linear, bits 4-7 address u, bits 8-11 address v (1 wrap 2 mirror 3 clamp)
  uint32_t cut;   // with 4x smoothing: an alpha-tested picture whose cut-out edge is smoothed too
} MtlFixed;

int mtl_init(void);                                         // 1 = Metal device ready
void *mtl_texture(void *old, int w, int h, int depth);     // (re)create a w x h BGRA8 (or depth) texture; returns retained handle
void mtl_release(void *tex);
void *mtl_texture_k(void *old, int w, int h, int depth, double k);   // w x h guest surface held at k x on the GPU (step 5; any k since the native-size work)
double mtl_scale(void *tex);                                // k of a texture (1 = guest size)
void *mtl_rescale(void *old, int w, int h, double k);          // same picture at a new scale (old is released)
void mtl_upload(void *tex, const uint32_t *argb, int w, int h);   // ordered in the command stream
void mtl_upload_rect(void *tex, const uint32_t *argb, int x, int y, int w, int h);   // part of a guest-size texture
void mtl_clear(void *rt, void *ds, int x0, int y0, int x1, int y1, int fl, uint32_t col, float z);
void mtl_draw(void *rt, void *ds, const MtlUni *u, const MtlFixed *f, void *const tex[8], int x0, int y0, int x1, int y1, const MtlV *v, int nv);
void mtl_draw_list(void *rt, void *ds, const MtlUni *u, const MtlFixed *f, void *const tex[8], int x0, int y0, int x1, int y1, const MtlV *v, int nv, const uint32_t *idx, int ni, const float map[8], uint32_t cull);   // v: pos before the divide, attributes as they are
extern int mtl_shadow;                                      // comparison mode: 1 = draw into the second set of targets
void mtl_shadow_compare(void *bb, const char *dir);         // count the pixels in which both sets differ
void mtl_present(void *bb, int w, int h, uint32_t *front, void (*done)(void));   // async: copies the frame to front, then calls done
void mtl_finish(void);                                      // commit and wait for all queued GPU work
void mtl_readback(void *tex, uint8_t *dst, int pitch, int w, int h);   // after mtl_finish
void mtl_attach_layer(void *layer);                         // CAMetalLayer of the window (METAL-PLAN step 4); NULL = CPU front path only
void mtl_layer_stats(unsigned long long *shown, unsigned long long *missed);
double mtl_gpu_total(int *frames);   // GPU seconds and frames since the start
extern int mtl_msaa;   // 4 = smooth slanted edges: targets that are drawn with depth get four samples a pixel (0 = off; may change between frames)
extern int mtl_front_rare;   // 1 = the window shows the GPU's picture itself: copy it back for the CPU only twice a second (Mac at native size)
void mtl_gpu_stats(double *ms_avg, double *ms_max, int *frames);   // GPU time per presented frame since the last call
void mtl_pool(void (*fn)(void *), void *arg);            // run fn inside an autorelease pool (the emulator thread has none)
