// hitex.h: larger pictures from the texture pack (hitex.c; format: Development/native-sharp/TEXTURE-PACK.md)
#pragma once
#include <stddef.h>
typedef struct HiTex HiTex;
// d3dx.c: an image file was loaded into texture `tex` (guest handle). bytes = the original file; plain = not resized or colour-keyed away from its own size
void hitex_loaded(const unsigned char *bytes, size_t n, const char *name, int w, int h, unsigned fmt, unsigned tex, int plain);
void *hitex_gpu(HiTex **h);   // the GPU texture when it is ready (NULL = use the original)
void hitex_drop(HiTex **h);   // the game changed the texture, or it is gone
void hitex_tick(void);        // once a frame
