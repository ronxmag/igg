#pragma once
// the state block at 0x15DE870 in the game's memory (camera/gwcam.h pad_t). seq must keep rising: 250 ms without news = all let go
typedef struct { unsigned seq, btn; short lx, ly, rx, ry; unsigned char lt, rt, type, z; unsigned spare[2]; } gw_pad;
#ifdef __OBJC__
#import <GameController/GameController.h>
int pad_kind(GCExtendedGamepad *g);
void pad_fill(GCExtendedGamepad *g, gw_pad *p);
#if !TARGET_OS_IPHONE
@class NSWindow;
void pad_start(NSWindow *win);
#endif
void pad_set(NSArray<GCController *> *a, int in_front);
#endif
void pad_poll(void);
void pad_read(gw_pad *p);
int gw_pad_part(void);                  // user.c: 1 = the running program has the controller part
extern void (*gw_pad_reader)(void *);   // user.c calls it once a frame when the app shell set it, with the block in the game's memory
