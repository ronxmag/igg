// glyph.h: letters drawn again at screen size (glyph.c). A surface's `gl` slot remembers which letter each cell holds.
#pragma once
typedef struct { float q[4], t[4]; void *tex; int exact; } GlQuad;
void gl_install(void);
void gl_dirty(void *g, int x0, int y0, int x1, int y1);
void gl_free(void *g);
void gl_scale(double r);
int gl_quad(void *g, double r, const float q[4], const float t[4], GlQuad *o);
