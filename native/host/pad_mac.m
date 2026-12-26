// The controller reader of the Mac and iPhone apps (O99; the phone shell calls pad_set and pad_poll itself, ios/app/pad.m). It only tells the game what is held down: 32 bytes in the program's own memory
// (camera/gwcam.h pad_t). What a button does is decided in camera/gwpad.c, the same on every platform.
// The program always believes its window is in front (GetFocus in user.c), so this file must say "nothing held" itself when the
// player is in another app or window, and "no controller" when it is unplugged.
#import <TargetConditionals.h>
#if !TARGET_OS_IPHONE
#import <Cocoa/Cocoa.h>
#endif
#import <Foundation/Foundation.h>
#import <GameController/GameController.h>
#import "pad_mac.h"
#include <pthread.h>
#include <string.h>
static pthread_mutex_t mu = PTHREAD_MUTEX_INITIALIZER;
static NSArray<GCController *> *pads; static GCController *cur; static int front;

static short axis(float v) { return (short)(v <= -1 ? -32767 : v >= 1 ? 32767 : v * 32767); }
static unsigned char trigger(float v) { return (unsigned char)(v <= 0 ? 0 : v >= 1 ? 255 : v * 255 + 0.5f); }
int pad_kind(GCExtendedGamepad *g) {        // 1 PlayStation, 2 any other
  if ([g isKindOfClass:GCDualShockGamepad.class]) return 1;
  if (@available(macOS 11.3, iOS 14.5, *)) if ([g isKindOfClass:GCDualSenseGamepad.class]) return 1;
  return 2;
}
void pad_fill(GCExtendedGamepad *g, gw_pad *p) {
  GCControllerButtonInput *b[13] = {g.dpad.left, g.dpad.up, g.dpad.right, g.dpad.down, g.buttonX, g.buttonY, g.buttonB, g.buttonA,
    g.leftShoulder, g.rightShoulder, g.leftThumbstickButton, g.rightThumbstickButton, g.buttonMenu};   // the order of the bits; X Y B A sit where square triangle circle cross do
  p->btn = 0; for (int i = 0; i < 13; i++) if (b[i].pressed) p->btn |= 1u << i;
  p->lx = axis(g.leftThumbstick.xAxis.value); p->ly = axis(g.leftThumbstick.yAxis.value);
  p->rx = axis(g.rightThumbstick.xAxis.value); p->ry = axis(g.rightThumbstick.yAxis.value);
  p->lt = trigger(g.leftTrigger.value); p->rt = trigger(g.rightTrigger.value); p->type = pad_kind(g);
}
static int used(const gw_pad *p) { return p->btn || p->lt > 40 || p->rt > 40 || p->lx > 9000 || p->lx < -9000 || p->ly > 9000 || p->ly < -9000 || p->rx > 9000 || p->rx < -9000 || p->ry > 9000 || p->ry < -9000; }
void pad_set(NSArray<GCController *> *a, int in_front) {
  pthread_mutex_lock(&mu); pads = [a copy]; front = in_front; if (![pads containsObject:cur]) cur = nil; pthread_mutex_unlock(&mu);
}
// main thread, 60 times a second (Apple hands the values over there). The controller used last counts when there are several.
// The counter rises here, so if this thread hangs the game lets everything go
static void look(gw_pad *p);
static gw_pad last;
void pad_poll(void) { gw_pad t; memset(&t, 0, sizeof t); look(&t); pthread_mutex_lock(&mu); t.seq = last.seq + 1; last = t; pthread_mutex_unlock(&mu); }
void pad_read(gw_pad *p) { pthread_mutex_lock(&mu); *p = last; pthread_mutex_unlock(&mu); }   // the game's thread
static void look(gw_pad *p) {
  @autoreleasepool {
    pthread_mutex_lock(&mu); NSArray<GCController *> *a = pads; GCController *c = cur; int f = front; pthread_mutex_unlock(&mu);
    if (!f) { if (c || a.count) p->type = c ? pad_kind(c.extendedGamepad) : 0; return; }   // another app in front: nothing is held
    gw_pad t; memset(&t, 0, sizeof t); if (c) pad_fill(c.extendedGamepad, &t);
    if (!c || !used(&t)) for (GCController *o in a) {
      if (o == c || !o.extendedGamepad) continue;
      gw_pad n; memset(&n, 0, sizeof n); pad_fill(o.extendedGamepad, &n); if (c && !used(&n)) continue;
      t = n; pthread_mutex_lock(&mu); if ([pads containsObject:o]) cur = o; pthread_mutex_unlock(&mu); break;
    }
    *p = t;
  }
}

#if !TARGET_OS_IPHONE
static void block_read(void *b) { pad_read(b); }
// main thread, once, by the app shell: follow controllers coming and going, and whether the game's window has the keyboard
void pad_start(NSWindow *win) {
  static NSMutableArray *keep; if (keep) return; keep = [NSMutableArray new];
  void (^now)(NSNotification *) = ^(NSNotification *n) {
    NSMutableArray<GCController *> *a = [NSMutableArray new];
    for (GCController *c in GCController.controllers) if (c.extendedGamepad && !(n.object == c && [n.name isEqual:GCControllerDidDisconnectNotification])) {
      [a addObject:c]; c.extendedGamepad.buttonMenu.preferredSystemGestureState = GCSystemGestureStateDisabled;   // Options is ours, not the system's
    }
    pad_set(a, NSApp.active && NSApp.keyWindow == win && !([n.name isEqual:NSApplicationDidResignActiveNotification] || ([n.name isEqual:NSWindowDidResignKeyNotification] && n.object == win)));
  };
  for (NSNotificationName m in @[GCControllerDidConnectNotification, GCControllerDidDisconnectNotification, NSApplicationDidBecomeActiveNotification, NSApplicationDidResignActiveNotification, NSWindowDidBecomeKeyNotification, NSWindowDidResignKeyNotification])
    [keep addObject:[NSNotificationCenter.defaultCenter addObserverForName:m object:nil queue:nil usingBlock:now]];
  now(nil); gw_pad_reader = block_read;
}
#endif
