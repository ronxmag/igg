// glyph.c: sharp letters (23 Dec 2026, the admin: "on a 2k or 4k monitor the UI seems pixelated"). The game rasterises each
// letter once with its own FreeType at the game's size into cells of a 512x512 sheet (E3dFreeTypeTexture, 0x70d3c0) and
// draws text as quads cut from that sheet. When the picture is drawn larger than the game size (d3d9.c g_rscale), the
// same letter of the same font file is drawn here with CoreText at the size it really has on the screen and used in the
// quad's place. The game keeps its own sheet, sizes and spacing; nothing in guest memory changes.
//   - which letter sits in which cell: a small host thunk after each upload (0x70d6ca, code cave as in resize.c, no
//     unicorn hook, never calls the guest)
//   - any other write to a cell forgets its letter, so the game's own pixels show (gl_dirty)
#include <TargetConditionals.h>
#if TARGET_OS_OSX && !defined(GW_AOT_HOST)
#define Handle MacTypesHandle   // gw.h has its own Handle
#include <CoreText/CoreText.h>
#include <CoreGraphics/CoreGraphics.h>
#undef Handle
#endif
#include "gw.h"
#include "mtl.h"
#include "glyph.h"
#include <math.h>
#if TARGET_OS_OSX && !defined(GW_AOT_HOST)

typedef struct { u32 ch; float ppem; int font; short outline, w, h, ow, oh, left, top; } Cell;   // ch 0 = unknown
typedef struct Sheet { int cell, n; Cell *c; } Sheet;
static int g_on, g_seen;
extern void gw_flush_code(u32 a, u32 n);
extern void **d3d_lastlock(int *x, int *y, int *w, int *h);   // d3d9.c: the glyph slot of the surface locked last, the rect and its size

// ---- fonts ----
static struct Fnt { char path[600]; CGFontRef cg; double xh; } fonts[16]; static int nfonts;
static int font_of(const char *gp) {
  for (int i = 0; i < nfonts; i++) if (!strcmp(fonts[i].path, gp)) return i;
  if (nfonts == 16) return -1;
  char *hp = map_path(gp, 0); CGDataProviderRef dp = hp ? CGDataProviderCreateWithFilename(hp) : NULL; CGFontRef f = dp ? CGFontCreateWithDataProvider(dp) : NULL;
  if (dp) CGDataProviderRelease(dp); free(hp);
  struct Fnt *n = &fonts[nfonts]; snprintf(n->path, sizeof n->path, "%s", gp); n->cg = f; n->xh = f ? (double)CGFontGetXHeight(f) / CGFontGetUnitsPerEm(f) : 0;
  gw_log("sharp text: font %s %s", gp, f ? "ready" : "could not be opened (the game's own letters are used)");
  return nfonts++;
}

// ---- which letter is in which cell ----
static u32 th_glyph(void) {   // edi = the font sheet object, esi = the letter's record (just rasterised and uploaded)
  { extern void mw_idle(void); mw_idle(); }   // the drawing thread reads the cells and fonts
  u32 ft = 0, rec = 0; uc_reg_read(uc, UC_X86_REG_EDI, &ft); uc_reg_read(uc, UC_X86_REG_ESI, &rec);
  int lx, ly, sw, sh; void **slot = d3d_lastlock(&lx, &ly, &sw, &sh); int cell = (int)r32(ft + 0xafffd8), x = (int)r32(rec + 0xc), y = (int)r32(rec + 0x10);
  if (!slot || cell < 4 || cell > 512 || x < 0 || y < 0 || x + cell > sw || y + cell > sh) return 0;
  if (lx != x || ly != y) { static int w; if (!w++) gw_log("sharp text: letter at %d,%d but the last upload was at %d,%d; skipped", x, y, lx, ly); return 0; }
  Sheet *s = *slot; int n = sw / cell; if (s && s->cell != cell) { gl_free(s); s = NULL; }
  if (!s) { s = calloc(1, sizeof *s); s->cell = cell; s->n = n; s->c = calloc((size_t)n * n, sizeof(Cell)); *slot = s; }
  u32 slotg = r32(r32(ft + 0x40) + 0x54), cap = r32(ft + 0xafffd0), pp = cap >= 16 ? r32(ft + 0xafffbc) : ft + 0xafffbc;
  char path[600]; int i = 0; for (; i < 599 && M[pp + i]; i++) path[i] = (char)M[pp + i]; path[i] = 0;
  if (y / cell >= n || x / cell >= n) return 0;
  Cell *c = &s->c[(y / cell) * n + x / cell]; memset(c, 0, sizeof *c);
  c->ch = r32(rec); c->ppem = rf(ft + 0x44) * 96.f / 72.f; c->font = font_of(path); c->w = (short)r32(rec + 0x14); c->h = (short)r32(rec + 0x18); c->ow = (short)r32(rec + 0x1c); c->oh = (short)r32(rec + 0x20);
  c->outline = c->ow != c->w || c->oh != c->h; c->left = (short)(i32)r32(slotg + 0x64); c->top = (short)(i32)r32(slotg + 0x68);
  if (c->font < 0 || !fonts[c->font].cg) c->ch = 0;
  { static int chk = -1; if (chk < 0) chk = getenv("GW_GLYPHCHECK") != NULL;   // test: is every letter the same shape and size as the game's own? (its ink box, in the game's pixels)
    if (chk && c->ch) { CTFontRef ct = CTFontCreateWithGraphicsFont(fonts[c->font].cg, c->ppem, NULL, NULL); UniChar u = (UniChar)c->ch; CGGlyph gl = 0; CTFontGetGlyphsForCharacters(ct, &u, &gl, 1);
      CGRect b = CTFontGetBoundingRectsForGlyphs(ct, kCTFontOrientationHorizontal, &gl, NULL, 1); CFRelease(ct); double dw = c->w - b.size.width, dh = c->h - b.size.height, dt = c->top - CGRectGetMaxY(b), dl = c->left - b.origin.x;
      gw_log("glyphcheck U+%04X size %.1f outline %d game %dx%d at %d,%d true %.1fx%.1f at %.1f,%.1f%s", c->ch, c->ppem, c->outline, c->w, c->h, c->left, c->top, b.size.width, b.size.height, b.origin.x, CGRectGetMaxY(b),
             c->w && (dw < -1 || dw > 2.2 || dh < -1.2 || dh > 2.2 || fabs(dt) > 1.6 || fabs(dl) > 1.6) ? " DIFFERENT" : ""); } }
  if (g_seen < 3) { g_seen++; gw_log("sharp text: letter U+%04X, %s, %.1f px, bitmap %dx%d (outline %dx%d) at %d,%d, cell %d", c->ch, path, c->ppem, c->w, c->h, c->ow, c->oh, c->left, c->top, cell); }
  return 0;
}
void gl_dirty(void *g, int x0, int y0, int x1, int y1) {
  Sheet *s = g; if (!s) return; int a = x0 / s->cell, b = y0 / s->cell, c = (x1 + s->cell - 1) / s->cell, d = (y1 + s->cell - 1) / s->cell;
  for (int y = b < 0 ? 0 : b; y < d && y < s->n; y++) for (int x = a < 0 ? 0 : a; x < c && x < s->n; x++) s->c[y * s->n + x].ch = 0; }
void gl_free(void *g) { Sheet *s = g; if (s) { free(s->c); free(s); } }
void gl_install(void) {   // before the first letter (Direct3DCreate9)
  static int done; if (done) return; done = 1; if (getenv("GW_SHARPTEXT") && !strcmp(getenv("GW_SHARPTEXT"), "0")) return;
  static const u8 was[] = {0x8b, 0x57, 0x40, 0x8b, 0x42, 0x54};   // mov edx,[edi+40]; mov eax,[edx+54]
  if (memcmp(M + 0x70d6ca, was, 6)) { gw_log("sharp text: the game's letter code is not where expected; its own letters are used"); return; }
  u32 th = thunk_alloc_named("GWHOST", "sharp_glyph", 0, th_glyph), c = heap_alloc(32, 1); i32 rel;
  M[c] = 0xE8; rel = (i32)(th - (c + 5)); memcpy(M + c + 1, &rel, 4); memcpy(M + c + 5, was, 6);
  M[c + 11] = 0xE9; rel = (i32)(0x70d6d0 - (c + 16)); memcpy(M + c + 12, &rel, 4);
  M[0x70d6ca] = 0xE9; rel = (i32)(c - (0x70d6ca + 5)); memcpy(M + 0x70d6ca + 1, &rel, 4); M[0x70d6cf] = 0x90;
  gw_flush_code(0x70d6c0, 32); gw_flush_code(c, 32); g_on = 1; gw_log("sharp text: on");
}

// ---- letters at screen size: pages of 1024x1024, filled row by row ----
#define PG 1024
#define MAXPG 12
typedef struct { u32 ch; int font, outline, sub; float px, str; short x, y, w, h, l, t, page; } HG;   // page -1 = nothing to draw, -2 = no outline in the font
static HG *hg; static int nhg, hcap, full; static int *hidx; static void *pages[MAXPG]; static int npg, px_x, px_y, px_h;
static void cache_reset(void) { for (int i = 0; i < npg; i++) mtl_release(pages[i]); npg = 0; nhg = 0; if (hidx) memset(hidx, 0xff, sizeof(int) * 8192); }
static HG *letter(const Cell *c, float px, float str, int sub) {   // px = letter size, str = outline width, both in screen pixels; sub = quarter pixels to the right, -1 = left edge on a whole pixel
  if (!hidx) { hidx = malloc(sizeof(int) * 8192); memset(hidx, 0xff, sizeof(int) * 8192); }
  u32 k = (c->ch * 2654435761u) ^ (u32)(px * 64) * 40503u ^ (u32)c->font << 9 ^ (u32)(str * 16) * 977u ^ (u32)(sub + 1) * 7919u;
  for (int i = k & 8191;; i = (i + 1) & 8191) { if (hidx[i] < 0) break; HG *g = &hg[hidx[i]]; if (g->ch == c->ch && g->font == c->font && g->px == px && g->str == str && g->sub == sub) return g; }
  // full: this letter shows the game's own for now; the pages are emptied when the next draw starts (gl_scale), never while quads that use them are waiting
  static int maxpg; if (!maxpg) { maxpg = getenv("GW_GLYPHPAGES") ? atoi(getenv("GW_GLYPHPAGES")) : MAXPG; if (maxpg < 1 || maxpg > MAXPG) maxpg = MAXPG; }
  if (full) return NULL;
  if (nhg >= 6000) { full = 1; return NULL; }
  HG n = {.ch = c->ch, .font = c->font, .outline = c->outline, .sub = sub, .px = px, .str = str, .page = -1};
  struct Fnt *f = &fonts[c->font]; CTFontRef ct = CTFontCreateWithGraphicsFont(f->cg, px, NULL, NULL);
  UniChar uc16 = (UniChar)c->ch; CGGlyph gl = 0; CTFontGetGlyphsForCharacters(ct, &uc16, &gl, 1);
  // the tops of small letters fall on a whole pixel (what the game's own hinting does): stretch up or down by a few %
  double xh = f->xh * px, sy = xh > 4 ? round(xh) / xh : 1; if (fabs(sy - 1) > 0.08) sy = 1; CGAffineTransform sc = CGAffineTransformMakeScale(1, sy);
  CGPathRef p = CTFontCreatePathForGlyph(ct, gl, &sc);
  if (!p) { if (c->w > 0 && c->ch > 32 && c->ch != 0x3000 && c->ch != 0xA0) n.page = -2; }
  else if (!CGPathIsEmpty(p)) {
    CGRect b = CGPathGetPathBoundingBox(p);
    if (c->w > 0) {   // the game's hinted letter can be a little wider or further over than the true shape: move just far enough to fit its box, left edge on a whole pixel
      double g = px / c->ppem, l0 = b.origin.x, r0 = CGRectGetMaxX(b), lo = fmax(c->left * g - l0, (c->left + c->w - 1) * g - r0), hi = fmin((c->left + 1) * g - l0, (c->left + c->w) * g - r0), d = lo > hi ? (lo + hi) / 2 : lo > 0 ? lo : hi < 0 ? hi : 0, lim = 0.75 * g;
      d = d > lim ? lim : d < -lim ? -lim : d; d = sub < 0 ? round(b.origin.x + d) - b.origin.x : d + sub / 4.0;
      CGAffineTransform mv = CGAffineTransformMakeTranslation(d, 0); CGPathRef q2 = CGPathCreateCopyByTransformingPath(p, &mv); CGPathRelease(p); p = q2; b.origin.x += d; }
    double e = str + 1; int l = (int)floor(b.origin.x - e), r = (int)ceil(CGRectGetMaxX(b) + e), lo = (int)floor(b.origin.y - e), t = (int)ceil(CGRectGetMaxY(b) + e), w = r - l, h = t - lo;
    if (w > 0 && h > 0 && w < 600 && h < 600) {
      u8 *a = calloc(1, (size_t)w * h), *o = c->outline ? calloc(1, (size_t)w * h) : NULL; CGColorSpaceRef gs = CGColorSpaceCreateDeviceGray();
      for (int pass = 0; pass < (o ? 2 : 1); pass++) { CGContextRef cx = CGBitmapContextCreate(pass ? o : a, w, h, 8, w, gs, (CGBitmapInfo)kCGImageAlphaNone);
        CGContextSetGrayFillColor(cx, 1, 1); CGContextSetGrayStrokeColor(cx, 1, 1); CGContextTranslateCTM(cx, -l, -lo); CGContextAddPath(cx, p);
        if (pass) { CGContextSetLineWidth(cx, 2 * str); CGContextSetLineJoin(cx, kCGLineJoinRound); CGContextDrawPath(cx, kCGPathFillStroke); } else CGContextFillPath(cx);
        CGContextRelease(cx); }
      CGColorSpaceRelease(gs);
      if (npg && px_x + w + 1 > PG) { px_x = 0; px_y += px_h + 1; px_h = 0; }
      if ((!npg || px_y + h + 1 > PG) && npg >= maxpg) { full = 1; free(a); free(o); CGPathRelease(p); CFRelease(ct); return NULL; }
      if (!npg || px_y + h + 1 > PG) { pages[npg++] = mtl_texture(NULL, PG, PG, 0); px_x = px_y = px_h = 0; }
      u32 *q = malloc((size_t)w * h * 4);
      for (int i = 0; i < w * h; i++) { u32 L = a[i], A = o ? (o[i] > L ? o[i] : L) : L, v = o ? (A ? L * 255 / A : 0) : 255; q[i] = A << 24 | v << 16 | v << 8 | v; }
      mtl_upload_rect(pages[npg - 1], q, px_x, px_y, w, h); free(q); free(a); free(o);
      n.x = (short)px_x; n.y = (short)px_y; n.w = (short)w; n.h = (short)h; n.l = (short)l; n.t = (short)t; n.page = (short)(npg - 1); px_x += w + 1; if (h > px_h) px_h = h;
    } else n.page = -2; }
  if (p) CGPathRelease(p); CFRelease(ct);
  if (nhg == hcap) { hcap = hcap ? 2 * hcap : 512; hg = realloc(hg, sizeof(HG) * hcap); }
  int i = k & 8191; while (hidx[i] >= 0) i = (i + 1) & 8191; hidx[i] = nhg; hg[nhg] = n; return &hg[nhg++];
}
void gl_scale(double r) { static double last; if (full) { static int n; if (n++ < 20) gw_log("sharp text: %d letters in %d pages, starting over", nhg, npg); } if (r != last || full) { last = r; full = 0; cache_reset(); } }   // called before a draw is built, so no page in use is freed unseen (the GPU keeps its own reference)

// One text quad: game position q (x0,y0,x1,y1 with pixel edges, i.e. the vertex + 0.5), the texels t it shows, r = screen pixels per game
// pixel. 1 = draw o->q (screen pixels) with texels o->t of o->tex (o->exact: one texel per pixel); 2 = nothing to draw; 0 = use the game's own.
int gl_quad(void *g, double r, const float q[4], const float t[4], GlQuad *o) {
  Sheet *s = g; if (!g_on || !s) return 0;
  int cx = (int)floorf((t[0] + t[2]) / 2 / s->cell), cy = (int)floorf((t[1] + t[3]) / 2 / s->cell); if (cx < 0 || cy < 0 || cx >= s->n || cy >= s->n) return 0;
  const Cell *c = &s->c[cy * s->n + cx]; if (!c->ch) return 0; double tw = t[2] - t[0], th = t[3] - t[1]; if (tw < 0.5 || th < 0.5) return 0;
  double kx = (q[2] - q[0]) / tw, ky = (q[3] - q[1]) / th; if (kx <= 0.1 || ky <= 0.1) return 0; int same = fabs(kx - 1) < 0.02 && fabs(ky - 1) < 0.02;
  // letters that grow and shrink (damage numbers) come from a few fixed sizes, scaled by the GPU
  double z = same ? 1 : ky <= 1.02 ? 1 : ky < 1.5 ? 1.5 : ky < 2 ? 2 : ky < 3 ? 3 : 4; float str = c->outline ? (float)(fmax(0.5, (c->ow - c->w) / 2.0) * r * z) : 0;
  double px = cx * s->cell, py = cy * s->cell, bx = px + (c->outline ? (c->ow - c->w) / 2 : 0) - c->left, by = py + (c->outline ? (c->oh - c->h) / 2 : 0) + c->top;   // the pen point, in sheet texels
  double ox = (q[0] + (bx - t[0]) * kx) * r, oy = (q[1] + (by - t[1]) * ky) * r, fx = same ? 1 : kx / z, fy = same ? 1 : ky / z; int qp = -1;
  if (same) { oy = round(oy); if (fabs(r - round(r)) < 0.001) ox = round(ox); else { double f = floor(ox * 4 + 0.5) / 4; ox = floor(f); qp = (int)lround((f - ox) * 4); } }   // a fractional picture size: quarter pixels keep the spacing even
  HG *h = letter(c, (float)(c->ppem * r * z), str, qp); if (!h) return 0; if (h->page == -2) return 0; if (h->page < 0) return 2;
  double X0 = ox + h->l * fx, Y0 = oy - h->t * fy, X1 = X0 + h->w * fx, Y1 = Y0 + h->h * fy, U0 = h->x, V0 = h->y, U1 = U0 + h->w, V1 = V0 + h->h;
  // a quad that shows only part of its letter (cut at a window edge) is cut at the same place
  double fw = c->ow > c->w ? c->ow : c->w, fh = c->oh > c->h ? c->oh : c->h, lim;
  if (t[0] - px > 0.6 && (lim = round(q[0] * r)) > X0) { U0 += (lim - X0) / fx; X0 = lim; }
  if (t[1] - py > 0.6 && (lim = round(q[1] * r)) > Y0) { V0 += (lim - Y0) / fy; Y0 = lim; }
  if (px + fw - t[2] > 0.6 && (lim = round(q[2] * r)) < X1) { U1 -= (X1 - lim) / fx; X1 = lim; }
  if (py + fh - t[3] > 0.6 && (lim = round(q[3] * r)) < Y1) { V1 -= (Y1 - lim) / fy; Y1 = lim; }
  if (X1 <= X0 || Y1 <= Y0) return 2;
  o->q[0] = (float)X0; o->q[1] = (float)Y0; o->q[2] = (float)X1; o->q[3] = (float)Y1; o->t[0] = (float)(U0 / PG); o->t[1] = (float)(V0 / PG); o->t[2] = (float)(U1 / PG); o->t[3] = (float)(V1 / PG);
  o->tex = pages[h->page]; o->exact = same; return 1;
}
#else   // iOS: the game's own letters
void gl_dirty(void *g, int x0, int y0, int x1, int y1) {}
void gl_free(void *g) {}
void gl_install(void) {}
void gl_scale(double r) {}
int gl_quad(void *g, double r, const float q[4], const float t[4], GlQuad *o) { return 0; }
#endif
