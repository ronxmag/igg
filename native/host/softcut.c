// softcut.c - soft edges for cut-out pictures (leaves, hair, fences) that the game cuts so low that every faint pixel is solid.
// The game draws them unblended and cuts at 0 (trees, buildings) or 15 (characters). A smooth edge needs a cut inside the slope of the
// edge (SOFT_CUT), but many pictures are faint inside too, and those spots would become holes. Unblended, alpha does nothing except
// decide the cut, so such draws get a copy of the picture with its alpha put right:
//   inside (no open space next to it)            solid
//   faint rim beside open space and a solid one  left as it is: falls outside the cut, which trims the fringe
//   faint rim round a small gap only             solid: trimming it would make the gap between two leaves several times wider
//   faint thread                                 kept (KEEP), so blades of grass stay
//   hidden specks and slits one pixel wide       closed (KEEP): cut at 0 they had no width on screen, a higher cut would open them
// No pixel inside the game's own outline can go missing. Neighbours wrap round the edges, as the game's sampler does.
#include <stdint.h>
#include <stdlib.h>
#define KEEP 160u
#define SOFT_CUT 64
#ifndef SMALL_GAP
#define SMALL_GAP 96   // pixels of open space that hang together
#endif
int soft_alpha(const uint32_t *px, uint32_t *out, int w, int h, int ref) {   // 0 = nothing is cut out of this picture
  size_t n = (size_t)w * h; int any = 0, vis = 0; uint8_t *k = malloc(n * 2); if (!k) return 0; uint8_t *open = k + n;   // k: 0 hidden, 1 faint, 2 solid
  for (size_t i = 0; i < n; i++) { int a = px[i] >> 24; k[i] = a <= ref ? 0 : a < SOFT_CUT ? 1 : 2; any |= !k[i]; vis |= k[i]; open[i] = 0; }
  if (!any || !vis) { free(k); return 0; }
#define AT(b, x, y) b[(size_t)((y) < 0 ? (y) + h : (y) >= h ? (y) - h : (y)) * w + ((x) < 0 ? (x) + w : (x) >= w ? (x) - w : (x))]
  for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) {   // open space: hidden pixels that belong to a hidden 2x2 block
    if (AT(k, x, y) | AT(k, x + 1, y) | AT(k, x, y + 1) | AT(k, x + 1, y + 1)) continue;
    AT(open, x, y) = 1; AT(open, x + 1, y) = 1; AT(open, x, y + 1) = 1; AT(open, x + 1, y + 1) = 1; }
  uint32_t *st = malloc(n * sizeof *st);   // open: 1 not looked at, 2 large, 3 small gap
  if (st) for (size_t i = 0; i < n; i++) if (open[i] == 1) { size_t top = 0, head = 0; st[top++] = (uint32_t)i; open[i] = 2;
    while (head < top) { int x = (int)(st[head] % w), y = (int)(st[head] / w); head++;
      for (int d = 0; d < 4; d++) { int X = x + (d == 0) - (d == 1), Y = y + (d == 2) - (d == 3); X = X < 0 ? X + w : X >= w ? X - w : X; Y = Y < 0 ? Y + h : Y >= h ? Y - h : Y;
        size_t q = (size_t)Y * w + X; if (open[q] == 1) { open[q] = 2; st[top++] = (uint32_t)q; } } }
    if (top <= SMALL_GAP) for (size_t j = 0; j < top; j++) open[st[j]] = 3; }
  free(st);
  for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) { size_t i = (size_t)y * w + x; uint32_t a = px[i] >> 24;
    if (!k[i] && !open[i]) a = KEEP; else if (k[i]) { int hid = 0, sol = 0;
      for (int j = -1; j <= 1; j++) for (int l = -1; l <= 1; l++) { int q = AT(k, x + l, y + j); hid |= !q && AT(open, x + l, y + j) && AT(open, x + l, y + j) != 3; sol |= q == 2 && (j || l); }
      if (!hid) a = 255; else if (k[i] == 1 && !sol) a = KEEP; }
    out[i] = a << 24 | (px[i] & 0xffffff); }
  free(k); return 1; }
