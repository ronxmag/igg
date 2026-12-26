// hitex.h: larger pictures from the texture pack (hitex.c; format: Development/native-sharp/TEXTURE-PACK.md)
#pragma once
#include <stddef.h>
typedef struct HiTex HiTex;
// d3dx.c: an image file was loaded into texture `tex` (guest handle). bytes = the original file; plain = not resized or colour-keyed away from its own size
void hitex_loaded(const unsigned char *bytes, size_t n, const char *name, int w, int h, unsigned fmt, unsigned tex, int plain);
void *hitex_gpu(HiTex **h);   // the GPU texture when it is ready (NULL = use the original)
void hitex_drop(HiTex **h);   // the game changed the texture, or it is gone
// World art (ground, outfits; WebP files in the same folders). The game never draws those files: it copies them into sheets of its
// own (d3d9.c), so a file only lends its name, and the larger twin of a sheet is put together from the parts in the background.
typedef struct { char *path; int x, y; } HiPart;
const char *hitex_world(HiTex *h, int *k);   // the file of a world picture and how many times larger it is; NULL = not one
HiTex *hitex_sheet(uint32_t *px, int w, int h, int k, HiPart *part, int n, int seal);   // takes px (the sheet's pixels) and part over
int hitex_is_sheet(HiTex *h);   // made by hitex_sheet, not a picture of its own
int hitex_world_on(void);       // GW_WORLD2X: 0 = world art off altogether (the default), 1 = on, /file = loaded, and drawn while the file is there
int hitex_stale(HiTex *h);    // a sheet that was put away or found no room, and is drawn again: build it anew
int hitex_sealed(HiTex *h);   // a finished sheet with cut-outs: its alpha is only good for cutting (softcut.c), not for blending
void hitex_tick(void);        // once a frame
