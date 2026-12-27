// gwplay: the Mac app shell around gwhost. The emulator (gw_main in core.c) runs on its own thread; the
// main thread runs AppKit: one window whose view shows the front buffer (d3d9.c, updated by the raster
// workers at every Present) and forwards mouse, wheel, keys and typed text to the guest (user.c live
// input queue). Only view-local events are used: no event taps, no global monitors, so no permission prompts.
//
//   gwplay --settings FILE        normal app (play.command / the .app bundle)
//   GW_APP_TEST=SCRIPT gwplay --settings FILE
//                                 headless test: the window is created but never ordered front and the
//                                 app never activates; SCRIPT lines "<ms> <cmd> [args]" drive the view
//                                 (times are ABSOLUTE ms since start) with synthesised NSEvents (click X Y | rclick X Y | move X Y | type TEXT |
//                                 typefile PATH | key NAME | snap PATH | frame N (wait for Present N) | quit)
//
// Settings file (key=value; '#' comments): client, server (default YOUR_SERVER_IP = live), port (default 6999),
// sound (0/1), avatar (2 = new models, default; 1 = old), width, height (the game's own size: keep 1024x768, the UI is laid
// out for it), uisize (2026-11-21, review console c06/d12: "auto" = largest 4:3 window that fits the screen, default, or
// 100-200 = window size in % of 1024x768; changed in game from the View menu, saved back here), renderer (metal = GPU,
// default since 0.6; cpu = the software rasteriser), layout (stock = 1024x768 interface; compact = the client's
// UIScale/1280x960 layout set, game drawn at 1280x960 so the UI is ~80 % size in the same window; console n01; 2026-11-26:
// also large = 1600x1200 and WIDTHxHEIGHT = the client's UISets/WIDTHxHEIGHT widescreen sets, and the game's own
// System > Display choice (Display.ini UIScale, newer than layout_saved) is adopted at start). Rig test aid: account, password, autologin (0/1) are honoured only when server
// is a private address (10.x, 127.x, 192.168.x); the password is never logged; play.command keeps the file 600.
#import <Cocoa/Cocoa.h>
#import <QuartzCore/QuartzCore.h>
#import <Metal/Metal.h>
#import "pad_mac.h"
#include <pthread.h>
#include <spawn.h>
void gw_log(const char *fmt, ...);
#include <sys/stat.h>
#include <sys/file.h>
#include <fcntl.h>
#include <stdatomic.h>

extern int gw_main(int argc, char **argv);
extern unsigned int *g_front; extern int g_front_w, g_front_h; extern volatile unsigned g_front_seq; extern int g_present_frames;
extern void gw_in_mouse(int kind, int x, int y); extern void gw_in_wheel(int x, int y, int delta);
extern void (*gw_front_ready)(void);
extern void gw_in_key(unsigned vk, int down); extern void gw_in_char(unsigned ch);

static int CW = 1024, CH = 768;   // client (game) resolution
static int BW = 1024, BH = 768;   // UI size % is relative to this window size (1.5.10 widescreen sets: 768 high, width by the set's shape)
// LIVE RESIZE (Native 0.8.4, 22 Dec 2026, the admin: "free size the windows and then set ui scaling"): with a client that has
// the UISets, the window takes any size and the game's own size V follows it while it runs (host/resize.c re-anchors
// the interface from the sets). V = window (points) / UI scale; "auto" keeps the interface 768 high (stock look), or
// 75-200 % (settings key uiscale, this computer only). V stays within 1024x720 .. 3840x2160 (the sets' range).
// resize=0 in the settings file turns it off (the old fixed-shape window).
static int g_live;
extern void resize_request(int w, int h);
static NSString *S(NSString *k, NSString *def);
// Auto prefers a whole number of screen pixels per game pixel (23 Dec 2026, sharp interface): 2560x1440 is drawn as 2 x
// 1280x720, 3840x2160 as 3 x 1280x720. Only when that keeps the interface close to its 768-high size (720 to 806 high =
// 7 % bigger to 5 % smaller); other window sizes keep exactly 768. A fixed UI scale is never changed.
static double backing_scale(NSWindow *w); static NSWindow *g_win;
static double live_scale(NSSize pts, int *pct_fit) {
  NSString *u = S(@"uiscale", @"auto"); BOOL au = [u isEqual:@"auto"]; double s = au ? pts.height / 768.0 : MAX(75, MIN(200, u.intValue)) / 100.0;
  if (au && !getenv("GW_NOSNAP")) { double b = backing_scale(g_win); int n = (int)lround(pts.height * b / 768.0);
    for (int k = MAX(1, n - 1); k <= n + 1; k++) { double vh = pts.height * b / k; if (vh >= 720 && vh <= 806 && pts.width * b / k >= 1024) { s = k / b; break; } } }
  double hi = MIN(pts.width / 1024.0, pts.height / 720.0), lo = MAX(pts.width / 3840.0, pts.height / 2160.0);
  if (pct_fit) *pct_fit = (int)floor(hi * 100);
  if (s > hi) s = hi; if (s < lo) s = lo; return s > 0.05 ? s : 1;
}
static void live_v(NSSize pts, int *vw, int *vh) { double s = live_scale(pts, NULL); *vw = (int)lround(pts.width / s); *vh = (int)lround(pts.height / s);
  { double px = s * backing_scale(g_win), n = lround(px); if (n >= 1 && fabs(px - n) < 1e-6) { *vw = (int)floor(pts.width / s + 1e-6); *vh = (int)floor(pts.height / s + 1e-6); } }   // whole pixels: the picture must fit the window

  if (*vw < 640) *vw = 640; if (*vh < 480) *vh = 480; }

// ---- settings ----
static NSMutableDictionary *settings;
static void load_settings(NSString *path) {
  settings = [NSMutableDictionary dictionary];
  NSString *txt = [NSString stringWithContentsOfFile:path encoding:NSUTF8StringEncoding error:nil];
  for (NSString *line in [txt componentsSeparatedByCharactersInSet:[NSCharacterSet newlineCharacterSet]]) {
    NSString *l = [line stringByTrimmingCharactersInSet:[NSCharacterSet whitespaceCharacterSet]];
    if (!l.length || [l hasPrefix:@"#"]) continue;
    NSRange r = [l rangeOfString:@"="]; if (r.location == NSNotFound) continue;
    settings[[[l substringToIndex:r.location] stringByTrimmingCharactersInSet:[NSCharacterSet whitespaceCharacterSet]]] =
      [[l substringFromIndex:r.location + 1] stringByTrimmingCharactersInSet:[NSCharacterSet whitespaceCharacterSet]];
  }
}
static NSString *S(NSString *k, NSString *def) { NSString *v = settings[k]; return v.length ? v : def; }
static NSString *settings_path;
// Display A (the admin 10 Dec): the game's System > Display window saves Display.ini; while the game runs the host applies a new
// window size / full screen at once and asks "Restart now?" only for a new interface size (the exe loads its windows once).
static NSString *g_display_ini, *g_layout_now; static long long g_display_seen;
static NSDictionary *read_display_ini(void) {
  NSString *di = [NSString stringWithContentsOfFile:g_display_ini encoding:NSUTF8StringEncoding error:nil]; if (!di) return nil;
  NSMutableDictionary *d = [NSMutableDictionary dictionary];
  for (NSString *line in [di componentsSeparatedByCharactersInSet:NSCharacterSet.newlineCharacterSet]) {
    NSArray *kv = [line componentsSeparatedByString:@"="]; if (kv.count != 2) continue;
    d[[kv[0] stringByTrimmingCharactersInSet:NSCharacterSet.whitespaceCharacterSet]] = [kv[1] stringByTrimmingCharactersInSet:NSCharacterSet.whitespaceCharacterSet]; }
  return d;
}
// Rewrites one key in the settings file, keeping every other line (comments too) and the file's 600 mode.
static void save_setting(NSString *key, NSString *value) {
  settings[key] = value; if (!settings_path.length) return;
  NSString *txt = [NSString stringWithContentsOfFile:settings_path encoding:NSUTF8StringEncoding error:nil] ?: @"";
  NSMutableArray *out = [NSMutableArray array]; BOOL done = NO;
  for (NSString *line in [txt componentsSeparatedByString:@"\n"]) {
    NSString *l = [line stringByTrimmingCharactersInSet:[NSCharacterSet whitespaceCharacterSet]]; NSRange r = [l rangeOfString:@"="];
    if (![l hasPrefix:@"#"] && r.location != NSNotFound && [[[l substringToIndex:r.location] stringByTrimmingCharactersInSet:[NSCharacterSet whitespaceCharacterSet]] isEqual:key]) {
      if (!done) [out addObject:[NSString stringWithFormat:@"%@=%@", key, value]]; done = YES; continue; }
    [out addObject:line];
  }
  while (out.count && [out.lastObject length] == 0) [out removeLastObject];
  if (!done) [out addObject:[NSString stringWithFormat:@"%@=%@", key, value]];
  NSString *tmp = [settings_path stringByAppendingString:@".tmp"];
  if ([[[out componentsJoinedByString:@"\n"] stringByAppendingString:@"\n"] writeToFile:tmp atomically:NO encoding:NSUTF8StringEncoding error:nil]) {
    chmod(tmp.UTF8String, 0600); rename(tmp.UTF8String, settings_path.UTF8String); }
}

// ---- macOS key code -> Windows virtual key ----
static unsigned vk_of_keycode(unsigned short kc) {
  static const unsigned char map[128] = {
    ['\x00'] = 'A', [0x0B] = 'B', [0x08] = 'C', [0x02] = 'D', [0x0E] = 'E', [0x03] = 'F', [0x05] = 'G', [0x04] = 'H', [0x22] = 'I', [0x26] = 'J',
    [0x28] = 'K', [0x25] = 'L', [0x2E] = 'M', [0x2D] = 'N', [0x1F] = 'O', [0x23] = 'P', [0x0C] = 'Q', [0x0F] = 'R', [0x01] = 'S', [0x11] = 'T',
    [0x20] = 'U', [0x09] = 'V', [0x0D] = 'W', [0x07] = 'X', [0x10] = 'Y', [0x06] = 'Z',
    [0x1D] = '0', [0x12] = '1', [0x13] = '2', [0x14] = '3', [0x15] = '4', [0x17] = '5', [0x16] = '6', [0x1A] = '7', [0x1C] = '8', [0x19] = '9',
    [0x24] = 0x0D, [0x4C] = 0x0D, [0x30] = 0x09, [0x31] = 0x20, [0x33] = 0x08, [0x35] = 0x1B, [0x75] = 0x2E,
    [0x7B] = 0x25, [0x7C] = 0x27, [0x7D] = 0x28, [0x7E] = 0x26, [0x73] = 0x24, [0x77] = 0x23, [0x74] = 0x21, [0x79] = 0x22,
    [0x7A] = 0x70, [0x78] = 0x71, [0x63] = 0x72, [0x76] = 0x73, [0x60] = 0x74, [0x61] = 0x75, [0x62] = 0x76, [0x64] = 0x77,
    [0x65] = 0x78, [0x6D] = 0x79, [0x67] = 0x7A, [0x6F] = 0x7B,
    [0x1B] = 0xBD, [0x18] = 0xBB, [0x21] = 0xDB, [0x1E] = 0xDD, [0x2A] = 0xDC, [0x29] = 0xBA, [0x27] = 0xDE, [0x2B] = 0xBC, [0x2F] = 0xBE,
    [0x2C] = 0xBF, [0x32] = 0xC0,
    [0x52] = 0x60, [0x53] = 0x61, [0x54] = 0x62, [0x55] = 0x63, [0x56] = 0x64, [0x57] = 0x65, [0x58] = 0x66, [0x59] = 0x67, [0x5B] = 0x68, [0x5C] = 0x69,
  };
  return kc < 128 ? map[kc] : 0;
}

// ---- the view ----
@interface GWView : NSView { CGImageRef img; unsigned seen; NSEventModifierFlags mods; NSTrackingArea *ta; }
- (void)tick;
- (void)syncDrawable;
- (CGImageRef)image;
- (void)client:(NSEvent *)e x:(int *)x y:(int *)y;
@end
static int test_mode;
// pixels per point of the window's screen. Test runs only: GW_TEST_BACKING=1|2 forces it (4K on a 1x or 2x screen)
static double backing_scale(NSWindow *w) {
  if (getenv("GW_APP_TEST") && getenv("GW_TEST_BACKING")) return atof(getenv("GW_TEST_BACKING"));
  return w ? w.backingScaleFactor : NSScreen.mainScreen ? NSScreen.mainScreen.backingScaleFactor : 2.0; }
static int g_native; extern void gw_native_size(int w, int h);   // render_scale=auto: the game is drawn at the window's real pixels (d3d9.c)
static int g_mlayer;   // METAL-PLAN step 4: the view is backed by a CAMetalLayer that the GPU presents into
void mtl_attach_layer(void *layer); void mtl_layer_stats(unsigned long long *shown, unsigned long long *missed);
static void screen_changed(void);
@implementation GWView
- (CALayer *)makeBackingLayer { return g_mlayer ? [CAMetalLayer layer] : [super makeBackingLayer]; }
- (void)syncDrawable {   // drawable = the view's real pixels (Retina), so the GPU upscale is the only scaling step
  if (!g_mlayer) return; CAMetalLayer *l = (CAMetalLayer *)self.layer; double sc = backing_scale(self.window);
  NSSize b = self.bounds.size; l.contentsScale = sc; l.drawableSize = CGSizeMake(MAX(1, round(b.width * sc)), MAX(1, round(b.height * sc)));
  if (g_native) { extern double gw_native_floor; gw_native_floor = backing_scale(self.window) >= 2 ? 2 : 1; }
  if (g_native) gw_native_size((int)l.drawableSize.width, (int)l.drawableSize.height); }
- (void)setFrameSize:(NSSize)sz { [super setFrameSize:sz]; [self syncDrawable]; }
- (void)viewDidChangeBackingProperties {   // another screen (1x <-> Retina): new real pixels, and Auto may pick another whole number
  [super viewDidChangeBackingProperties]; [self syncDrawable]; if (g_live) dispatch_async(dispatch_get_main_queue(), ^{ screen_changed(); }); }
- (BOOL)acceptsFirstResponder { return YES; }
- (BOOL)isOpaque { return YES; }
- (BOOL)wantsUpdateLayer { return YES; }
- (void)updateLayer { self.layer.backgroundColor = CGColorGetConstantColor(kCGColorBlack); }
- (void)tick {
  unsigned s = g_front_seq; if (s == seen || !g_front) return; seen = s;
  { // 2026-11-18: interval between frames actually shown in the window (what the player sees), logged every 500
    static double last; static unsigned hist[6], n; static const double edge[5] = {0.034, 0.050, 0.080, 0.150, 0.300};
    double now = [NSDate timeIntervalSinceReferenceDate];
    if (last > 0) { double d = now - last; int b = 0; while (b < 5 && d >= edge[b]) b++; hist[b]++;
      if (++n >= 500) { gw_log("display intervals last %u frames: <34ms %u, 34-50 %u, 50-80 %u, 80-150 %u, 150-300 %u, >=300 %u", n, hist[0], hist[1], hist[2], hist[3], hist[4], hist[5]); memset(hist, 0, sizeof hist); n = 0; } }
    last = now; }
  if (g_mlayer) return;   // the GPU already put this frame in the window
  int w = g_front_w, h = g_front_h; size_t n = (size_t)w * h * 4; void *copy = malloc(n); memcpy(copy, g_front, n);
  CGColorSpaceRef cs = CGColorSpaceCreateDeviceRGB();
  CGDataProviderRef dp = CGDataProviderCreateWithData(NULL, copy, n, (CGDataProviderReleaseDataCallback)(void (*)(void *, const void *, size_t))free);
  CGImageRef ni = CGImageCreate(w, h, 8, 32, w * 4, cs, kCGImageAlphaNoneSkipFirst | kCGBitmapByteOrder32Little, dp, NULL, false, kCGRenderingIntentDefault);
  CGDataProviderRelease(dp); CGColorSpaceRelease(cs);
  // 2026-11-18: hand the frame to Core Animation (GPU scales it, linear filter) instead of drawRect on the CPU
  [CATransaction begin]; [CATransaction setDisableActions:YES]; self.layer.contents = (__bridge id)ni; [CATransaction commit];
  if (img) CGImageRelease(img); img = ni;
}
- (void)drawRect:(NSRect)r {
  CGContextRef c = [[NSGraphicsContext currentContext] CGContext];
  CGContextSetRGBFillColor(c, 0, 0, 0, 1); CGContextFillRect(c, NSRectToCGRect(self.bounds));
  if (img) { CGContextSetInterpolationQuality(c, kCGInterpolationMedium); CGContextDrawImage(c, NSRectToCGRect([self gameRect]), img); }
}
- (CGImageRef)image {   // Metal layer mode: built on demand from the front buffer (the frame the GPU presented)
  if (g_mlayer && g_front) { int w = g_front_w, h = g_front_h; size_t n = (size_t)w * h * 4; void *copy = malloc(n); memcpy(copy, g_front, n);
    CGColorSpaceRef cs = CGColorSpaceCreateDeviceRGB();
    CGDataProviderRef dp = CGDataProviderCreateWithData(NULL, copy, n, (CGDataProviderReleaseDataCallback)(void (*)(void *, const void *, size_t))free);
    CGImageRef ni = CGImageCreate(w, h, 8, 32, w * 4, cs, kCGImageAlphaNoneSkipFirst | kCGBitmapByteOrder32Little, dp, NULL, false, kCGRenderingIntentDefault);
    CGDataProviderRelease(dp); CGColorSpaceRelease(cs); if (img) CGImageRelease(img); img = ni; }
  return img; }
// The game picture keeps 4:3 (CW:CH) inside the view: letterboxed in full screen or a non-4:3 window (layer gravity ResizeAspect).
- (NSRect)gameRect {
  NSRect b = self.bounds; double s = MIN(b.size.width / CW, b.size.height / CH); double w = CW * s, h = CH * s;
  return NSMakeRect(b.origin.x + (b.size.width - w) / 2, b.origin.y + (b.size.height - h) / 2, w, h);
}
- (void)updateTrackingAreas {
  if (ta) [self removeTrackingArea:ta];
  ta = [[NSTrackingArea alloc] initWithRect:self.bounds options:NSTrackingMouseMoved | NSTrackingActiveInKeyWindow | NSTrackingInVisibleRect owner:self userInfo:nil];
  [self addTrackingArea:ta]; [super updateTrackingAreas];
}
- (void)client:(NSEvent *)e x:(int *)x y:(int *)y {
  NSPoint p = [self convertPoint:e.locationInWindow fromView:nil]; NSRect b = [self gameRect];
  int cx = (int)floor((p.x - b.origin.x) * CW / b.size.width), cy = (int)floor((NSMaxY(b) - p.y) * CH / b.size.height);
  *x = cx < 0 ? 0 : cx >= CW ? CW - 1 : cx; *y = cy < 0 ? 0 : cy >= CH ? CH - 1 : cy;
}
#define MOUSE(sel, kind) - (void)sel:(NSEvent *)e { int x, y; [self client:e x:&x y:&y]; gw_in_mouse(kind, x, y); }
MOUSE(mouseMoved, 0) MOUSE(mouseDragged, 0) MOUSE(rightMouseDragged, 0) MOUSE(mouseDown, 1) MOUSE(mouseUp, 2) MOUSE(rightMouseDown, 3) MOUSE(rightMouseUp, 4)
- (void)scrollWheel:(NSEvent *)e { int x, y; [self client:e x:&x y:&y]; int d = (int)(e.scrollingDeltaY * (e.hasPreciseScrollingDeltas ? 4 : 40)); if (d) gw_in_wheel(x, y, d); }
- (void)keyDown:(NSEvent *)e {
  unsigned vk = vk_of_keycode(e.keyCode); if (vk) gw_in_key(vk, 1);
  if (!(e.modifierFlags & NSEventModifierFlagCommand)) [self interpretKeyEvents:@[e]];
}
- (void)keyUp:(NSEvent *)e { unsigned vk = vk_of_keycode(e.keyCode); if (vk) gw_in_key(vk, 0); }
- (void)insertText:(id)s {
  NSString *t = [s isKindOfClass:[NSAttributedString class]] ? [s string] : s;
  for (NSUInteger i = 0; i < t.length; i++) { unichar ch = [t characterAtIndex:i]; if (ch >= 0x20 && ch != 0x7F) gw_in_char(ch); }
}
- (void)doCommandBySelector:(SEL)sel { (void)sel; }   // Enter/Tab/Backspace/Escape already sent as WM_KEYDOWN + WM_CHAR
- (void)flagsChanged:(NSEvent *)e {
  NSEventModifierFlags f = e.modifierFlags, ch = f ^ mods; mods = f;
  if (ch & NSEventModifierFlagShift) gw_in_key(0x10, (f & NSEventModifierFlagShift) != 0);
  if (ch & NSEventModifierFlagControl) gw_in_key(0x11, (f & NSEventModifierFlagControl) != 0);
  if (ch & NSEventModifierFlagOption) gw_in_key(0x12, (f & NSEventModifierFlagOption) != 0);
}
@end

// called on a raster thread when a frame is complete: show it on the main thread now (one pending wake at a time)
static GWView *g_view; static atomic_int g_wake_pending;
static void front_ready(void) { if (atomic_exchange(&g_wake_pending, 1)) return;
  dispatch_async(dispatch_get_main_queue(), ^{ atomic_store(&g_wake_pending, 0); [g_view tick]; }); }
// ---- app ----
// NOTICE (0.8.12): one line from the start script (GW_NOTICE: the update failed) over the top of the window for 12 s.
// It never takes a click or the keyboard, and it is gone from the environment before another window is started.
@interface GWNotice : NSView @end
@implementation GWNotice
- (NSView *)hitTest:(NSPoint)p { return nil; }
@end
static NSString *g_notice;
static void notice_take(void) { const char *n = getenv("GW_NOTICE"); if (n && *n) g_notice = [NSString stringWithUTF8String:n]; unsetenv("GW_NOTICE"); }
static void notice_show(NSView *over) {
  if (!g_notice) return;
  NSTextField *t = [NSTextField wrappingLabelWithString:g_notice]; t.selectable = NO; t.textColor = NSColor.whiteColor;
  t.font = [NSFont systemFontOfSize:14 weight:NSFontWeightMedium]; t.alignment = NSTextAlignmentCenter;
  CGFloat w = MIN(720, over.bounds.size.width - 40); NSSize ts = [t.cell cellSizeForBounds:NSMakeRect(0, 0, w - 32, 400)];
  w = MIN(w, ceil(ts.width) + 34); CGFloat h = ceil(ts.height) + 18;
  GWNotice *box = [[GWNotice alloc] initWithFrame:NSMakeRect(floor((over.bounds.size.width - w) / 2), over.isFlipped ? 12 : over.bounds.size.height - h - 12, w, h)];
  box.autoresizingMask = NSViewMinXMargin | NSViewMaxXMargin | (over.isFlipped ? NSViewMaxYMargin : NSViewMinYMargin);
  box.wantsLayer = YES; box.layer.backgroundColor = [NSColor colorWithWhite:0 alpha:0.82].CGColor; box.layer.cornerRadius = 8;
  t.frame = NSMakeRect(16, 9, w - 32, h - 18); [box addSubview:t]; [over addSubview:box];
  NSLog(@"gwplay: notice shown: %@", g_notice); g_notice = nil;
  dispatch_after(dispatch_time(DISPATCH_TIME_NOW, 12 * NSEC_PER_SEC), dispatch_get_main_queue(), ^{ [box removeFromSuperview]; NSLog(@"gwplay: notice gone"); });
}
static char **self_argv_for_new;
@interface GWApp : NSObject <NSApplicationDelegate, NSWindowDelegate> { @public NSWindow *win; GWView *view; NSArray *script; NSUInteger si; double t0; int waitframe;
  NSSlider *slider; NSTextField *sliderLabel; NSMenuItem *autoItem; }
- (void)applyUISize:(NSString *)v save:(BOOL)save;
- (void)buildFpsMenu:(NSMenu *)view_menu; - (void)updatePace; - (void)applyFps;
- (void)updateScaleUI; - (void)liveApply:(BOOL)force; - (void)applyUIScale:(NSString *)v save:(BOOL)save; - (void)saveWindowSize;
@end
static void relaunch_now(void); static char **env_new(void);
static void screen_changed(void) { [(GWApp *)NSApp.delegate liveApply:NO]; }
@implementation GWApp
- (BOOL)applicationShouldTerminateAfterLastWindowClosed:(NSApplication *)a { return YES; }
// SAVE-NOW (21 Dec 2026): closing the window or Cmd+Q saves the character's settings first (the game itself only does at
// System > Quit), then exit runs the settings-sync upload (host/setsync.c).
- (void)windowWillClose:(NSNotification *)n { extern void setsync_save_before_exit(int); setsync_save_before_exit(3000); exit(0); }
- (NSApplicationTerminateReply)applicationShouldTerminate:(NSApplication *)a { extern void setsync_save_before_exit(int); setsync_save_before_exit(3000); return NSTerminateNow; }
// Native 0.7.2 (lead 26 Nov, W46 same-account multi-login): another game window. Opening the app from the Dock or Finder only
// fronts the running copy, so the app menu's "New Window" (Cmd+N) and the Dock icon's menu start one more copy (open -n:
// a normal bundle launch through its launcher script, which skips the update while a copy runs).
- (void)newWindow:(id)sender {
  NSString *bundle = NSBundle.mainBundle.bundlePath; pid_t pid;
  if ([bundle hasSuffix:@".app"]) { char *av[] = {"/usr/bin/open", "-n", strdup(bundle.UTF8String), NULL}; posix_spawn(&pid, "/usr/bin/open", NULL, NULL, av, env_new()); }
  else posix_spawn(&pid, NSProcessInfo.processInfo.arguments[0].UTF8String, NULL, NULL, self_argv_for_new, env_new());
}
- (NSMenu *)applicationDockMenu:(NSApplication *)a {
  NSMenu *m = [NSMenu new]; [m addItemWithTitle:@"New Window" action:@selector(newWindow:) keyEquivalent:@""].target = self; return m; }
// ---- UI size (review console c06 + d12): the game always draws 1024x768 (its UI's own layout, scale 1.0, so world entry
// keeps the uifix fast path); the window shows it at 100-200 % or the largest 4:3 size that fits the screen ("auto").
static int auto_percent(NSWindow *w) {
  NSScreen *sc = w.screen ?: NSScreen.mainScreen; NSRect vf = sc.visibleFrame;
  NSRect c = [w contentRectForFrameRect:vf];   // room left for the content after the title bar
  int p = (int)floor(MIN(c.size.width / BW, c.size.height / BH) * 100);
  return p < 50 ? 50 : p;
}
- (int)currentPercent { if (g_live) { NSString *u = S(@"uiscale", @"auto"); return [u isEqual:@"auto"] ? [self livePercent] : u.intValue; }
  NSString *v = S(@"uisize", @"auto"); return [v isEqual:@"auto"] ? auto_percent(win) : MAX(100, MIN(200, v.intValue)); }
// ---- live resize: the UI scale (75-200 % or auto) sets V = window / scale; the window keeps its size
- (int)livePercent { int fit; double sc = live_scale(view.bounds.size, &fit); (void)fit; return (int)lround(sc * 100); }
- (void)updateScaleUI {
  NSString *v = S(@"uiscale", @"auto"); int fit; double sc = live_scale(view.bounds.size, &fit); int p = (int)lround(sc * 100);
  slider.intValue = [v isEqual:@"auto"] ? p : v.intValue; autoItem.state = [v isEqual:@"auto"] ? NSControlStateValueOn : NSControlStateValueOff;
  sliderLabel.stringValue = [v isEqual:@"auto"] ? [NSString stringWithFormat:@"UI scale: Auto (%d%%)", p]
    : v.intValue > p ? [NSString stringWithFormat:@"UI scale: %@%% (this window fits %d%%)", v, p] : [NSString stringWithFormat:@"UI scale: %@%%", v];
}
- (void)liveApply:(BOOL)force {
  int vw, vh; live_v(view.bounds.size, &vw, &vh); static int lw, lh;
  extern void resize_window_note(int, int, int); resize_window_note((int)lround(view.bounds.size.width), (int)lround(view.bounds.size.height), (win.styleMask & NSWindowStyleMaskFullScreen) != 0);
  if (force || vw != lw || vh != lh) { lw = vw; lh = vh; CW = vw; CH = vh; resize_request(vw, vh);
    extern FILE *LOG; if (LOG) gw_log("live resize: window %.0fx%.0f points, UI scale %s -> game %dx%d", view.bounds.size.width, view.bounds.size.height, S(@"uiscale", @"auto").UTF8String, vw, vh); }
  [self updateScaleUI];
}
- (void)applyUIScale:(NSString *)v save:(BOOL)save {
  if (![v isEqual:@"auto"]) v = [NSString stringWithFormat:@"%d", MAX(75, MIN(200, v.intValue))];
  if (save) save_setting(@"uiscale", v); else settings[@"uiscale"] = v;
  [self liveApply:NO];
}
// AppKit: the window was resized (drag, zoom, full screen): V follows at most every 0.15 s while dragging, and at the end
- (void)windowDidResize:(NSNotification *)n {
  if (!g_live) return; static double last; double now = [NSDate timeIntervalSinceReferenceDate];
  if (win.inLiveResize && now - last < 0.15) { [self updateScaleUI]; return; }
  last = now; [self liveApply:NO];
}
- (void)windowDidEndLiveResize:(NSNotification *)n { if (!g_live) return; [self liveApply:NO]; [self saveWindowSize]; }
- (void)windowDidExitFullScreen:(NSNotification *)n { if (g_live) [self liveApply:NO]; }
- (void)saveWindowSize {
  if (win.styleMask & NSWindowStyleMaskFullScreen) return;
  NSSize sz = view.bounds.size; save_setting(@"winw", [NSString stringWithFormat:@"%.0f", sz.width]); save_setting(@"winh", [NSString stringWithFormat:@"%.0f", sz.height]); }
- (void)applyUISize:(NSString *)v save:(BOOL)save {
  if (g_live) { [self applyUIScale:v save:save]; return; }
  if (![v isEqual:@"auto"]) v = [NSString stringWithFormat:@"%d", MAX(100, MIN(200, v.intValue))];
  if (save) save_setting(@"uisize", v); else settings[@"uisize"] = v;
  int p = [v isEqual:@"auto"] ? auto_percent(win) : MIN(v.intValue, auto_percent(win) > 100 ? MAX(100, auto_percent(win)) : 100);
  if (!(win.styleMask & NSWindowStyleMaskFullScreen)) {
    NSRect vf = (win.screen ?: NSScreen.mainScreen).visibleFrame, f = win.frame;
    NSRect nf = [win frameRectForContentRect:NSMakeRect(0, 0, BW * p / 100.0, BH * p / 100.0)];
    nf.origin = NSMakePoint(NSMidX(f) - nf.size.width / 2, NSMaxY(f) - nf.size.height);   // keep the title bar where it was
    nf.origin.x = MAX(NSMinX(vf), MIN(nf.origin.x, NSMaxX(vf) - nf.size.width)); nf.origin.y = MAX(NSMinY(vf), MIN(nf.origin.y, NSMaxY(vf) - nf.size.height));
    [win setFrame:nf display:YES animate:NO];
  }
  slider.intValue = [v isEqual:@"auto"] ? p : v.intValue; autoItem.state = [v isEqual:@"auto"] ? NSControlStateValueOn : NSControlStateValueOff;
  sliderLabel.stringValue = [v isEqual:@"auto"] ? [NSString stringWithFormat:@"UI size: Auto (%d%%)", p]
    : p < v.intValue ? [NSString stringWithFormat:@"UI size: %@%% (this screen fits %d%%)", v, p] : [NSString stringWithFormat:@"UI size: %@%%", v];
  extern FILE *LOG;   // NULL until the emulator thread opens gwhost.log (the first call comes before that)
  if (LOG) gw_log("ui size %s -> window %dx%d", v.UTF8String, (int)view.bounds.size.width, (int)view.bounds.size.height);
  else NSLog(@"gwplay: ui size %@ -> window %.0fx%.0f", v, view.bounds.size.width, view.bounds.size.height);
}
- (void)sliderMoved:(NSSlider *)s { int v = (int)(lround(s.doubleValue / 5.0) * 5); [self applyUISize:[NSString stringWithFormat:@"%d", v] save:YES]; }
- (void)uiAuto:(id)sender { [self applyUISize:@"auto" save:YES]; }
- (void)uiBigger:(id)sender { [self applyUISize:[NSString stringWithFormat:@"%d", [self currentPercent] / 25 * 25 + 25] save:YES]; }
- (void)uiSmaller:(id)sender { if (g_live) { [self uiSmallerLive]; return; } int p = [self currentPercent]; [self applyUISize:[NSString stringWithFormat:@"%d", (p % 25 ? p / 25 * 25 : p - 25)] save:YES]; }
- (void)uiActual:(id)sender { [self applyUISize:@"100" save:YES]; }
- (void)uiSmallerLive { int p = [self currentPercent]; [self applyUISize:[NSString stringWithFormat:@"%d", MAX(75, p % 25 ? p / 25 * 25 : p - 25)] save:YES]; }
// the layout set is read when the game starts (layout files + exe bytes), so the switch is saved for the next start
- (void)showLicence:(id)s { NSString *p = [NSBundle.mainBundle pathForResource:@"README" ofType:@"txt" inDirectory:@"Licences"]; if (p) [NSWorkspace.sharedWorkspace openURL:[NSURL fileURLWithPath:p]]; }
- (void)toggleLayout:(NSMenuItem *)it { BOOL on = it.state != NSControlStateValueOn; save_setting(@"layout", on ? @"compact" : @"stock");
  save_setting(@"layout_saved", [NSString stringWithFormat:@"%ld", (long)time(NULL)]);   // newer than any earlier in-game choice
  it.state = on ? NSControlStateValueOn : NSControlStateValueOff; it.title = on ? @"Compact Layout (on from next start)" : @"Compact Layout (off from next start)"; }
- (void)buildViewMenu:(NSMenu *)bar {
  NSMenuItem *vi = [NSMenuItem new]; [bar addItem:vi]; NSMenu *m = [[NSMenu alloc] initWithTitle:@"View"]; vi.submenu = m;
  NSView *box = [[NSView alloc] initWithFrame:NSMakeRect(0, 0, 240, 52)];
  sliderLabel = [NSTextField labelWithString:@"UI size"]; sliderLabel.frame = NSMakeRect(20, 30, 210, 18); [box addSubview:sliderLabel];
  slider = [NSSlider sliderWithValue:100 minValue:g_live ? 75 : 100 maxValue:200 target:self action:@selector(sliderMoved:)];
  slider.frame = NSMakeRect(18, 4, 204, 24); slider.numberOfTickMarks = g_live ? 6 : 5; slider.continuous = YES; [box addSubview:slider];
  NSMenuItem *sizeItem = [NSMenuItem new]; sizeItem.view = box; [m addItem:sizeItem];
  autoItem = [m addItemWithTitle:g_live ? @"Auto (interface 768 high, any window shape)" : @"Auto (fit the screen)" action:@selector(uiAuto:) keyEquivalent:@""]; autoItem.target = self;
  NSMenuItem *it;
  it = [m addItemWithTitle:@"Bigger" action:@selector(uiBigger:) keyEquivalent:@"="]; it.target = self;
  it = [m addItemWithTitle:@"Smaller" action:@selector(uiSmaller:) keyEquivalent:@"-"]; it.target = self;
  it = [m addItemWithTitle:@"Actual Size (100%)" action:@selector(uiActual:) keyEquivalent:@"0"]; it.target = self;
  if (!g_live) {   // live resize: the interface follows the window, no layout to pick
    [m addItem:[NSMenuItem separatorItem]];
    it = [m addItemWithTitle:@"Compact Layout (smaller interface, from next start)" action:@selector(toggleLayout:) keyEquivalent:@""]; it.target = self;
    it.state = [S(@"layout", @"stock") isEqual:@"compact"] ? NSControlStateValueOn : NSControlStateValueOff; }
  [m addItem:[NSMenuItem separatorItem]]; [self buildFpsMenu:m];
  it = [m addItemWithTitle:@"Enter Full Screen" action:@selector(toggleFullScreen:) keyEquivalent:@"f"]; it.keyEquivalentModifierMask = NSEventModifierFlagCommand | NSEventModifierFlagControl;
}
// ---- FRAME LIMIT (23 Dec 2026, host/pace.c): in front fps (60), behind another app's window fps_background (20), minimised,
// hidden or fully covered fps_hidden (10). settings.ini: a number, "screen" (the display's own rate) or "none".
extern void pace_window(int s); extern void pace_set(int front); extern int pace_state(void);
static NSMenu *g_testbar; static int g_pace_forced = -1; static id g_activity;
static int fps_value(NSString *v, int def) {
  if ([v isEqual:@"none"]) return 0;
  if ([v isEqual:@"screen"]) return (int)MAX(30, (NSScreen.mainScreen ?: NSScreen.screens.firstObject).maximumFramesPerSecond);
  int n = v.intValue; return n > 0 ? n : def; }
- (void)updatePace {
  int s = (win.miniaturized || NSApp.hidden || !(win.occlusionState & NSWindowOcclusionStateVisible)) ? 2 : NSApp.active ? 0 : 1;
  if (g_pace_forced >= 0) s = g_pace_forced;
  static int had = -1; if (s == had) return; had = s; pace_window(s);
  // macOS may never nap the game (its connection and a fighting character go on), but only the front window needs exact timers
  id old = g_activity; g_activity = [[NSProcessInfo processInfo] beginActivityWithOptions:s ? NSActivityUserInitiated : NSActivityUserInitiated | NSActivityLatencyCritical reason:@"GodsWar game loop"];
  if (old) [[NSProcessInfo processInfo] endActivity:old];
}
- (void)windowDidChangeOcclusionState:(NSNotification *)n { [self updatePace]; }
- (void)windowDidMiniaturize:(NSNotification *)n { [self updatePace]; }
- (void)windowDidDeminiaturize:(NSNotification *)n { [self updatePace]; }
- (void)applicationDidBecomeActive:(NSNotification *)n { [self updatePace]; }
- (void)applicationDidResignActive:(NSNotification *)n { [self updatePace]; }
- (void)applyFps { NSString *v = S(@"fps", @"60"); pace_set(fps_value(v, 60)); if (g_mlayer) ((CAMetalLayer *)view.layer).displaySyncEnabled = ![v isEqual:@"none"]; }
- (void)pickFps:(NSMenuItem *)it { save_setting(@"fps", it.representedObject); [self applyFps]; for (NSMenuItem *o in it.menu.itemArray) o.state = o == it; }
- (void)buildFpsMenu:(NSMenu *)view_menu {
  NSMenuItem *top = [view_menu addItemWithTitle:@"Frame Rate" action:nil keyEquivalent:@""]; NSMenu *m = [[NSMenu alloc] initWithTitle:@"Frame Rate"]; top.submenu = m;
  NSArray *t = @[@"30 (saves battery)", @"30", @"60 (normal)", @"60", @"Screen rate", @"screen", @"No limit (uses the most power)", @"none"];
  for (NSUInteger i = 0; i < t.count; i += 2) { NSMenuItem *it = [m addItemWithTitle:t[i] action:@selector(pickFps:) keyEquivalent:@""]; it.target = self; it.representedObject = t[i + 1]; it.state = [S(@"fps", @"60") isEqual:t[i + 1]]; }
}
- (void)tick:(NSTimer *)t {
  [view tick]; pad_poll(); if (test_mode) [self step];
  // the emulator block-buffers gwhost.log between Presents; flush about once a second from here too, so the
  // last lines survive a freeze followed by a force quit (stdio locks the stream, so this thread may call it)
  static double lastflush; double now = [NSDate timeIntervalSinceReferenceDate];
  extern FILE *LOG; if (now - lastflush > 1.0) { lastflush = now; if (LOG) fflush(LOG); [self checkDisplay]; [self updatePace]; }
}
- (void)checkDisplay {
  if (!g_display_ini || (test_mode && !getenv("GW_DISPLAY_TEST"))) return;
  NSDictionary *d = read_display_ini(); long long saved = [d[@"Saved"] longLongValue];
  if (!d || saved <= g_display_seen) return;
  g_display_seen = saved; gw_log("display: new choice %s", d.description.UTF8String);
  BOOL live = ![d[@"Live"] isEqual:@"0"];   // client 1.5.22 "Apply straight away" switch (older clients: no key = on)
  double target_h = view.bounds.size.height;   // live: the window height an interface size is measured against
  if (live && [d[@"Size"] isEqual:@"1"]) {
    BOOL full = [d[@"Full"] isEqual:@"1"], isFull = (win.styleMask & NSWindowStyleMaskFullScreen) != 0;
    if (full != isFull) { [win toggleFullScreen:nil];
      dispatch_after(dispatch_time(DISPATCH_TIME_NOW, 2 * NSEC_PER_SEC), dispatch_get_main_queue(), ^{
        gw_log("display: full screen %s", (win.styleMask & NSWindowStyleMaskFullScreen) ? "on" : "off"); }); }
    if (!full && g_live) {   // live: the window's content becomes Width x Height points (on the screen); V follows it
      int w = [d[@"Width"] intValue], h = [d[@"Height"] intValue];
      if (w >= 640 && h >= 480) target_h = MIN(h, (win.screen ?: NSScreen.mainScreen).visibleFrame.size.height - 30);
      if (w >= 640 && h >= 480) dispatch_after(dispatch_time(DISPATCH_TIME_NOW, isFull ? NSEC_PER_SEC : 0), dispatch_get_main_queue(), ^{
        NSRect vf = (win.screen ?: NSScreen.mainScreen).visibleFrame, f = win.frame;
        NSRect nf = [win frameRectForContentRect:NSMakeRect(0, 0, MIN(w, vf.size.width), MIN(h, vf.size.height - 30))];
        nf.origin = NSMakePoint(NSMidX(f) - nf.size.width / 2, NSMaxY(f) - nf.size.height);
        nf.origin.x = MAX(NSMinX(vf), MIN(nf.origin.x, NSMaxX(vf) - nf.size.width)); nf.origin.y = MAX(NSMinY(vf), MIN(nf.origin.y, NSMaxY(vf) - nf.size.height));
        [win setFrame:nf display:YES animate:NO]; [self liveApply:NO]; [self saveWindowSize]; });
    }
    else if (!full) {   // the window's content becomes Width x Height (kept on the screen), shown at that size
      int w = [d[@"Width"] intValue], h = [d[@"Height"] intValue];
      if (w >= 640 && h >= 480) { int p = (int)lround(100.0 * h / BH); dispatch_after(dispatch_time(DISPATCH_TIME_NOW, isFull ? NSEC_PER_SEC : 0), dispatch_get_main_queue(), ^{
        [self applyUISize:[NSString stringWithFormat:@"%d", MAX(100, MIN(200, p))] save:YES]; }); }
    }
  }
  NSString *ui = d[@"UIScale"], *l = [ui isEqual:@"normal"] ? @"stock" : ui;
  if (g_live) {   // live: no restart. UIScaleP (a later client's UI scale control) wins; an interface size becomes a scale
    NSString *pc = d[@"UIScaleP"], *v = nil;
    if (pc.length) v = [pc isEqual:@"auto"] ? @"auto" : [NSString stringWithFormat:@"%d", MAX(75, MIN(200, pc.intValue))];
    else if (ui.length && ![l isEqual:g_layout_now]) { int w = 0, h = 0;
      if ([l isEqual:@"stock"]) v = @"auto"; else if ([l isEqual:@"compact"]) h = 960; else if ([l isEqual:@"large"]) h = 1200; else sscanf(l.UTF8String, "%dx%d", &w, &h);
      if (!v && h >= 480) v = [NSString stringWithFormat:@"%d", MAX(75, MIN(200, (int)lround(100.0 * target_h / h)))]; }
    g_layout_now = l ?: g_layout_now;
    if (v) { gw_log("display: UI scale %s chosen in the game (live)", v.UTF8String); [self applyUIScale:v save:YES]; }
    return; }
  if (ui.length && ![l isEqual:g_layout_now]) {
    save_setting(@"layout", l); save_setting(@"layout_saved", [NSString stringWithFormat:@"%lld", saved]);
    gw_log("display: interface size %s chosen (now %s), asking to restart", l.UTF8String, g_layout_now.UTF8String);
    g_layout_now = l;   // asked once per choice
    if (!live) return;   // saved for the next start, no question
    NSAlert *al = [NSAlert new]; al.messageText = @"Restart GodsWar now?";
    al.informativeText = @"The new interface size is used from the next start. Restarting logs this character out.";
    [al addButtonWithTitle:@"Restart now"]; [al addButtonWithTitle:@"Later"];
    if (getenv("GW_DISPLAY_TEST") && !strcmp(getenv("GW_DISPLAY_TEST"), "restart")) { unsetenv("GW_DISPLAY_TEST"); gw_log("display: test restart"); fflush(NULL); relaunch_now(); }
    [al beginSheetModalForWindow:win completionHandler:^(NSModalResponse r) {
      if (r == NSAlertFirstButtonReturn) { extern FILE *LOG; gw_log("display: restart now for layout %s", l.UTF8String); if (LOG) fflush(LOG); relaunch_now(); }
      }];
  }
}
- (NSEvent *)mouse:(NSEventType)type x:(int)x y:(int)y {
  NSRect b = [view gameRect]; NSPoint p = NSMakePoint(b.origin.x + (x + 0.5) * b.size.width / CW, NSMaxY(b) - (y + 0.5) * b.size.height / CH);
  p = [view convertPoint:p toView:nil];
  return [NSEvent mouseEventWithType:type location:p modifierFlags:0 timestamp:0 windowNumber:win.windowNumber context:nil eventNumber:0 clickCount:1 pressure:1];
}
- (void)typeChar:(unichar)c keyCode:(unsigned short)kc {
  NSString *s = [NSString stringWithCharacters:&c length:1];
  NSEvent *d = [NSEvent keyEventWithType:NSEventTypeKeyDown location:NSZeroPoint modifierFlags:0 timestamp:0 windowNumber:win.windowNumber context:nil characters:s charactersIgnoringModifiers:s isARepeat:NO keyCode:kc];
  NSEvent *u = [NSEvent keyEventWithType:NSEventTypeKeyUp location:NSZeroPoint modifierFlags:0 timestamp:0 windowNumber:win.windowNumber context:nil characters:s charactersIgnoringModifiers:s isARepeat:NO keyCode:kc];
  [view keyDown:d]; [view keyUp:u];
}
static unsigned short kc_of_char(unichar c) {
  static const char *row = "asdfhgzxcv?bqweryt123465=97-80]ou[ip?lj'k;\\,/nm.";
  if (c >= 'A' && c <= 'Z') c += 32;
  for (int i = 0; row[i]; i++) if (row[i] == c && row[i] != '?') return (unsigned short)i;
  return c == ' ' ? 0x31 : 0x7F;
}
- (void)step {
  { // GW_APP_CTL=<file>: like GW_CTL (user.c) for the shell's own commands: whenever the file exists it is read, deleted and
    // run as a new script whose times count from now
    const char *cf = getenv("GW_APP_CTL"); NSString *c = cf ? [NSString stringWithContentsOfFile:@(cf) encoding:NSUTF8StringEncoding error:nil] : nil;
    if (c) { unlink(cf); script = [c componentsSeparatedByCharactersInSet:[NSCharacterSet newlineCharacterSet]]; si = 0; waitframe = 0; t0 = [NSDate timeIntervalSinceReferenceDate]; } }
  if (waitframe) { if (g_present_frames < waitframe) return; waitframe = 0; }
  double now = [NSDate timeIntervalSinceReferenceDate] - t0;
  while (si < script.count) {
    NSString *line = script[si]; NSArray *w = [line componentsSeparatedByString:@" "];
    if (w.count < 2 || [line hasPrefix:@"#"]) { si++; continue; }
    if ([w[0] doubleValue] / 1000.0 > now) return;
    si++; NSString *cmd = w[1]; int x = w.count > 2 ? [w[2] intValue] : 0, y = w.count > 3 ? [w[3] intValue] : 0;
    NSString *rest = w.count > 2 ? [[w subarrayWithRange:NSMakeRange(2, w.count - 2)] componentsJoinedByString:@" "] : @"";
    if ([cmd isEqual:@"click"]) { [view mouseMoved:[self mouse:NSEventTypeMouseMoved x:x y:y]]; [view mouseDown:[self mouse:NSEventTypeLeftMouseDown x:x y:y]]; [view mouseUp:[self mouse:NSEventTypeLeftMouseUp x:x y:y]]; }
    else if ([cmd isEqual:@"down"]) { NSEvent *ev = [self mouse:NSEventTypeLeftMouseDown x:x y:y]; int gx, gy; [view client:ev x:&gx y:&gy];
      NSLog(@"gwplay test: down %d,%d -> view %@ -> game %d,%d (game %dx%d)", x, y, NSStringFromPoint(ev.locationInWindow), gx, gy, CW, CH);
      [view mouseMoved:[self mouse:NSEventTypeMouseMoved x:x y:y]]; [view mouseDown:ev]; }
    else if ([cmd isEqual:@"up"]) [view mouseUp:[self mouse:NSEventTypeLeftMouseUp x:x y:y]];
    else if ([cmd isEqual:@"rclick"]) { [view rightMouseDown:[self mouse:NSEventTypeRightMouseDown x:x y:y]]; [view rightMouseUp:[self mouse:NSEventTypeRightMouseUp x:x y:y]]; }
    else if ([cmd isEqual:@"move"]) [view mouseMoved:[self mouse:NSEventTypeMouseMoved x:x y:y]];
    else if ([cmd isEqual:@"type"] || [cmd isEqual:@"typefile"]) {
      NSString *t = rest; BOOL secret = [cmd isEqual:@"typefile"];
      if (secret) t = [[[NSString stringWithContentsOfFile:rest encoding:NSUTF8StringEncoding error:nil] componentsSeparatedByCharactersInSet:[NSCharacterSet newlineCharacterSet]] firstObject] ?: @"";
      for (NSUInteger i = 0; i < t.length; i++) { unichar c = [t characterAtIndex:i]; [self typeChar:c keyCode:kc_of_char(c)]; }
      NSLog(@"gwplay test: typed %@", secret ? @"<secret>" : t);
    }
    else if ([cmd isEqual:@"key"]) { unsigned short kc = [rest isEqual:@"enter"] ? 0x24 : [rest isEqual:@"tab"] ? 0x30 : [rest isEqual:@"escape"] ? 0x35 : [rest isEqual:@"backspace"] ? 0x33 : 0x31;
      unichar c = kc == 0x24 ? 13 : kc == 0x30 ? 9 : kc == 0x35 ? 27 : kc == 0x33 ? 8 : ' '; [self typeChar:c keyCode:kc]; }
    else if ([cmd isEqual:@"snap"]) {
      [view tick]; if (!view.image) continue;
      NSBitmapImageRep *rep = [[NSBitmapImageRep alloc] initWithCGImage:view.image];   // the frame as handed to the layer
      [[rep representationUsingType:NSBitmapImageFileTypePNG properties:@{}] writeToFile:rest atomically:YES];
      NSLog(@"gwplay test: view snapshot %@ (frame %d)", rest, g_present_frames);
    }
    else if ([cmd isEqual:@"lsnap"]) {   // what the window's layer holds, scaled to the view (checks the Core Animation path)
      [view tick]; NSRect b = view.bounds; NSBitmapImageRep *rep = [[NSBitmapImageRep alloc] initWithBitmapDataPlanes:NULL pixelsWide:(NSInteger)b.size.width pixelsHigh:(NSInteger)b.size.height
        bitsPerSample:8 samplesPerPixel:4 hasAlpha:YES isPlanar:NO colorSpaceName:NSDeviceRGBColorSpace bytesPerRow:0 bitsPerPixel:0];
      NSGraphicsContext *gc = [NSGraphicsContext graphicsContextWithBitmapImageRep:rep]; [view.layer renderInContext:gc.CGContext];
      [[rep representationUsingType:NSBitmapImageFileTypePNG properties:@{}] writeToFile:rest atomically:YES];
      NSLog(@"gwplay test: layer snapshot %@ (frame %d)", rest, g_present_frames);
    }
    else if ([cmd isEqual:@"frame"]) { waitframe = x; return; }
    else if ([cmd isEqual:@"uisize"]) { [self applyUISize:rest save:YES]; NSLog(@"gwplay test: uisize %@ -> view %.0fx%.0f", rest, view.bounds.size.width, view.bounds.size.height); }
    else if ([cmd isEqual:@"backing"]) { setenv("GW_TEST_BACKING", rest.UTF8String, 1); [g_view viewDidChangeBackingProperties]; NSLog(@"gwplay test: backing %@", rest); }   // as if the window moved to another screen
    else if ([cmd isEqual:@"uiscale"]) { [self applyUIScale:rest save:YES]; NSLog(@"gwplay test: uiscale %@ -> game %dx%d", rest, CW, CH); }
    // fsemu: the full-screen path without a new Space (tests must not take the screen): the window takes the whole
    // screen's frame (windowDidResize, as entering full screen does), the next fsemu puts it back + windowDidExitFullScreen
    else if ([cmd isEqual:@"fsemu"]) { static NSRect before; static int on;
      if (!on) { before = win.frame; [win setFrame:(win.screen ?: NSScreen.mainScreen).frame display:YES]; on = 1; }
      else { [win setFrame:before display:YES]; [self windowDidExitFullScreen:nil]; on = 0; }
      NSLog(@"gwplay test: fsemu %s, view %.0fx%.0f", on ? "in" : "out", view.bounds.size.width, view.bounds.size.height); }
    else if ([cmd isEqual:@"winsize"]) { [win setContentSize:NSMakeSize(x, y)]; NSLog(@"gwplay test: window content %dx%d, game rect %@", x, y, NSStringFromRect([view gameRect])); }
    else if ([cmd isEqual:@"dragsize"]) { [win setContentSize:NSMakeSize(x, y)]; [self windowDidEndLiveResize:nil];   // as the end of a drag: apply + save
      NSLog(@"gwplay test: dragged to %dx%d (live resize end)", x, y); }
    else if ([cmd isEqual:@"dsnap"]) { extern void mtl_layer_snap(const char *); if (g_mlayer) mtl_layer_snap(rest.UTF8String); NSLog(@"gwplay test: drawable snapshot %@ requested", rest); }
    else if ([cmd isEqual:@"burst"]) { extern void mtl_burst(const char *, int, int, int, int, int); int n, l, t, w, h, at = 0;   // burst N L T W H PATH: that part of the next N frames, PATH-00.png ...
      if (g_mlayer && sscanf(rest.UTF8String, "%d %d %d %d %d %n", &n, &l, &t, &w, &h, &at) == 5 && at) mtl_burst(rest.UTF8String + at, n, l, t, w, h); }
    else if ([cmd isEqual:@"newwindow"]) [(GWApp *)NSApp.delegate newWindow:nil];   // the menu's New Window
    else if ([cmd isEqual:@"memstat"]) { extern volatile int d3d_counts_wanted; d3d_counts_wanted = 1; }   // one "memory:" line in gwhost.log
    else if ([cmd isEqual:@"mstats"]) { unsigned long long a = 0, b = 0; if (g_mlayer) mtl_layer_stats(&a, &b);
      double ga, gm; int gn; extern void mtl_gpu_stats(double *, double *, int *); if (g_mlayer) { mtl_gpu_stats(&ga, &gm, &gn); NSLog(@"gwplay test: gpu %.2f ms a frame, worst %.2f, %d frames", ga, gm, gn); }
      { extern void frame_times(char *, size_t); char ft[200]; frame_times(ft, sizeof ft); NSLog(@"gwplay test: frame times %s", ft); }
      NSLog(@"gwplay test: metal layer %d, frames %d, layer presents %llu, no drawable %llu, window %ld", g_mlayer, g_present_frames, a, b, (long)win.windowNumber); }
    // pace front|back|hidden|auto: pretend window state; mini / demini / front / behind: the real window, never activated
    else if ([cmd isEqual:@"pace"]) { g_pace_forced = [rest isEqual:@"front"] ? 0 : [rest isEqual:@"back"] ? 1 : [rest isEqual:@"hidden"] ? 2 : -1; [self updatePace]; NSLog(@"gwplay test: pace %@ -> state %d", rest, pace_state()); }
    else if ([cmd isEqual:@"fps"]) for (NSMenuItem *t in (NSApp.mainMenu ?: g_testbar).itemArray) { NSMenu *f = [t.submenu itemWithTitle:@"Frame Rate"].submenu;   // the real menu item
      if (f) { for (NSMenuItem *o in f.itemArray.copy) if ([o.representedObject isEqual:rest]) [f performActionForItemAtIndex:[f indexOfItem:o]]; for (NSMenuItem *o in f.itemArray) if (o.state) NSLog(@"gwplay test: frame rate ticked: %@", o.title); } }
    else if ([cmd isEqual:@"mini"]) [win miniaturize:nil]; else if ([cmd isEqual:@"demini"]) [win deminiaturize:nil];
    else if ([cmd isEqual:@"front"]) [win orderFrontRegardless]; else if ([cmd isEqual:@"behind"]) [win orderBack:nil];
    else if ([cmd isEqual:@"quit"]) { NSLog(@"gwplay test: quit"); exit(0); }
    else if ([cmd isEqual:@"close"]) { NSLog(@"gwplay test: close the window (saves first)"); [win performClose:nil]; return; }
  }
}
@end

static char *emu_argv[4];
// System > Reload (2026-11-26): the game asked to start a new copy of itself (k32.c CreateProcessA) and is exiting: start
// this app again with the same arguments (a bundled app through open -n, so it is a normal app launch).
static char **self_argv; extern void (*gw_relaunch_hook)(void); static int g_lockfd = -1;
// A new copy starts with the environment this one was started with. main() puts its own decisions into the environment (GW_RSCALE,
// ...), and a copy that inherited GW_RSCALE drew without the sharp graphics (found 24 Dec 2026).
static char **env0;
static void env_keep(void) { extern char **environ; int n = 0; while (environ[n]) n++; env0 = calloc(n + 1, sizeof *env0); for (int i = 0; i < n; i++) env0[i] = strdup(environ[i]); }
static char **env_new(void) {   // a test run relaunches once
  int j = 0; for (int i = 0; env0[i]; i++) if (strncmp(env0[i], "GW_RELAUNCH_TEST=", 17) && strncmp(env0[i], "GW_DISPLAY_TEST=", 16)) env0[j++] = env0[i];
  env0[j] = NULL; return env0; }
static void relaunch(void) {
  if (g_lockfd >= 0) { close(g_lockfd); g_lockfd = -1; }   // the new copy gets this run folder, not run-2 (we are exiting)
  NSString *bundle = NSBundle.mainBundle.bundlePath; pid_t pid;
  if ([bundle hasSuffix:@".app"]) {   // the bundle's own launcher script supplies the settings
    char *av[] = {"/usr/bin/open", "-n", strdup(bundle.UTF8String), NULL};
    posix_spawn(&pid, "/usr/bin/open", NULL, NULL, av, env_new());
  } else posix_spawn(&pid, NSProcessInfo.processInfo.arguments[0].UTF8String, NULL, NULL, self_argv, env_new());
}
static void relaunch_now(void) { relaunch(); exit(0); }
// 24 Dec 2026: the game's own clean-up faults after "Close Monitor" (0x6E26A9, C++ destructors), so an accepted Reload never
// reached ExitProcess and the game just closed. Its settings are saved by then: start the new copy however the run ended.
static void *emu_thread(void *a) { (void)a; extern int gw_relaunch_wanted; int r = gw_main(4, emu_argv);
  if (gw_relaunch_wanted && gw_relaunch_hook) { gw_log("the run ended (%d) before ExitProcess after System > Reload: relaunching", r); fflush(NULL); relaunch(); r = 0; }
  exit(r); return NULL; }

int main(int argc, char **argv) {
  env_keep();   // before anything below changes it
  @autoreleasepool {
    notice_take();
    self_argv = argv; self_argv_for_new = argv; if (!getenv("GW_APP_TEST") || getenv("GW_RELAUNCH_TEST")) gw_relaunch_hook = relaunch;
    NSString *sp = nil;
    for (int i = 1; i + 1 < argc; i++) if (!strcmp(argv[i], "--settings")) sp = [NSString stringWithUTF8String:argv[i + 1]];
    if (!sp) sp = [[NSBundle mainBundle] pathForResource:@"settings" ofType:@"ini"];
    load_settings(sp ?: @""); settings_path = sp;
    NSString *base = sp ? [sp stringByDeletingLastPathComponent] : NSHomeDirectory();
    NSString *client = S(@"client", @"");
    if (client.length && ![client hasPrefix:@"/"]) client = [[base stringByAppendingPathComponent:client] stringByStandardizingPath];
    // GW_NATIVE_SUPPORT (0.7.2, lead 26 Nov): the data folder for tests, so a test never touches the player's
    // ~/Library/Application Support/GodsWar Native (NSHomeDirectory ignores $HOME, so HOME= alone does not isolate a test).
    NSString *supp = getenv("GW_NATIVE_SUPPORT") ? [NSString stringWithUTF8String:getenv("GW_NATIVE_SUPPORT")]
      : [NSHomeDirectory() stringByAppendingPathComponent:@"Library/Application Support/GodsWar Native"];
    NSString *run = [supp stringByAppendingPathComponent:@"run"];
    if (getenv("GW_APP_TEST") && !getenv("GW_NATIVE_SUPPORT") && !settings[@"rundir"]) {
      fprintf(stderr, "gwplay: test mode needs GW_NATIVE_SUPPORT (or rundir=) so it cannot use the player's data folder\n"); return 2; }
    if (settings[@"rundir"]) { run = settings[@"rundir"]; if (![run hasPrefix:@"/"]) run = [[base stringByAppendingPathComponent:run] stringByStandardizingPath]; }
    [[NSFileManager defaultManager] createDirectoryAtPath:run withIntermediateDirectories:YES attributes:nil error:nil];
    // Native 0.7.2: one run folder per running copy. A copy holds an exclusive lock on <run>/.lock for its whole life (the
    // kernel drops it when the process ends, crash included); the first free of run, run-2 .. run-9 is used, so a second
    // window no longer rewrites the first one's config.ini / .ui-mode or moves its gwhost.log aside. A new run-N starts
    // with a copy of the first folder's saved game settings (Localization/en_us/Settings/User).
    { NSFileManager *fm = NSFileManager.defaultManager; NSString *first = run;
      for (int n = 1; n <= 9; n++) {
        NSString *r = n == 1 ? first : [first stringByAppendingFormat:@"-%d", n];
        [fm createDirectoryAtPath:r withIntermediateDirectories:YES attributes:nil error:nil];
        int fd = open([r stringByAppendingPathComponent:@".lock"].UTF8String, O_RDWR | O_CREAT | O_CLOEXEC, 0644);
        if (fd < 0) continue;
        if (flock(fd, LOCK_EX | LOCK_NB) == 0) {   // kept open (and locked) until exit
          g_lockfd = fd;
          if (n > 1) { NSString *u = @"Localization/en_us/Settings/User", *dst = [r stringByAppendingPathComponent:u];
            if (![fm fileExistsAtPath:dst]) { [fm createDirectoryAtPath:dst.stringByDeletingLastPathComponent withIntermediateDirectories:YES attributes:nil error:nil];
              [fm copyItemAtPath:[first stringByAppendingPathComponent:u] toPath:dst error:nil]; } }
          run = r; break; }
        close(fd); } }
    CW = [S(@"width", @"1024") intValue]; CH = [S(@"height", @"768") intValue];
    // layout (interface set). The game's System > Display window saves its choice in run/.../Display.ini (UIScale, Saved):
    // adopted when it is newer than the last one taken (layout_saved), so the in-game choice works without the launcher.
    { NSString *di = [NSString stringWithContentsOfFile:[run stringByAppendingPathComponent:@"Localization/en_us/Settings/User/Display.ini"] encoding:NSUTF8StringEncoding error:nil];
      NSString *ui = nil; long long saved = 0;
      for (NSString *line in [di componentsSeparatedByCharactersInSet:[NSCharacterSet newlineCharacterSet]]) {
        NSArray *kv = [line componentsSeparatedByString:@"="]; if (kv.count != 2) continue;
        NSString *k = [kv[0] stringByTrimmingCharactersInSet:NSCharacterSet.whitespaceCharacterSet], *v = [kv[1] stringByTrimmingCharactersInSet:NSCharacterSet.whitespaceCharacterSet];
        if ([k isEqual:@"UIScale"]) ui = v; else if ([k isEqual:@"Saved"]) saved = v.longLongValue; }
      g_display_ini = [run stringByAppendingPathComponent:@"Localization/en_us/Settings/User/Display.ini"]; g_display_seen = saved;
      if (ui.length && saved > [S(@"layout_saved", @"0") longLongValue]) {
        NSString *l = [ui isEqual:@"normal"] ? @"stock" : ui;   // compact / large / WIDTHxHEIGHT keep their names
        save_setting(@"layout", l); save_setting(@"layout_saved", [NSString stringWithFormat:@"%lld", saved]); } }
    g_layout_now = S(@"layout", @"stock");
    // live resize needs both anchor sets in the client (1.5.10+); the game starts with the set nearest the window's V
    { NSFileManager *fm = NSFileManager.defaultManager; NSString *us = [client stringByAppendingPathComponent:@"UISets"];
      g_live = ![S(@"resize", @"1") isEqual:@"0"] && [fm fileExistsAtPath:[us stringByAppendingPathComponent:@"1280x720/exe-bytes.txt"]]
        && [fm fileExistsAtPath:[us stringByAppendingPathComponent:@"3840x2160/exe-bytes.txt"]];
      if (g_live) {
        NSSize pts = NSMakeSize([S(@"winw", @"0") doubleValue], [S(@"winh", @"0") doubleValue]);
        // first live start after 0.8.3 (no winw yet): keep the window and UI size the player had. Before, the window was
        // uisize % of (768 x the layout's shape) x 768 and the game was drawn at the layout's size.
        // 0.8.5: a size the player chose (width/height other than the 1024x768 default) opens at that size and shape,
        // limited only by the screen, whatever uisize says. 0.8.4 took the layout's 4:3 shape here (1600x900 -> 1198x903).
        if ((pts.width < 640 || pts.height < 480) && (CW != 1024 || CH != 768) && CW >= 640 && CH >= 480) {
          NSRect vf = NSScreen.mainScreen.visibleFrame; double f = MIN(1.0, MIN((vf.size.width - 20) / CW, (vf.size.height - 40) / CH));
          pts = NSMakeSize(round(CW * f), round(CH * f)); }   // (no gw_log here: the log is not open yet)
        if (pts.width < 640 || pts.height < 480) {
          NSString *lay = S(@"layout", @"stock"), *lv = [lay isEqual:@"compact"] ? @"1280x960" : [lay isEqual:@"large"] ? @"1600x1200" : lay;
          int lw = 1024, lh = 768; if (sscanf(lv.UTF8String, "%dx%d", &lw, &lh) != 2 || lw < 640 || lh < 480) { lw = 1024; lh = 768; }
          double bw = 768.0 * lw / lh; NSRect vf = NSScreen.mainScreen.visibleFrame;
          double fit = MIN((vf.size.width - 40) / bw, (vf.size.height - 80) / 768.0), k = [S(@"uisize", @"auto") isEqual:@"auto"] ? fit : MIN(fit, S(@"uisize", @"100").intValue / 100.0);
          k = MAX(0.75, k); pts = NSMakeSize(round(bw * k), round(768 * k));
          if (!settings[@"uiscale"] && (lw != 1024 || lh != 768)) {   // a layout set: the same UI size as a fixed percentage
            int u = (int)lround(100.0 * pts.height / lh); u = MAX(75, MIN(200, u)); save_setting(@"uiscale", [NSString stringWithFormat:@"%d", u]); } }
        int vw, vh; live_v(pts, &vw, &vh); NSString *best = nil; double bd = 1e9;
        for (NSString *d in [fm contentsOfDirectoryAtPath:us error:nil]) { int w, h; if (sscanf(d.UTF8String, "%dx%d", &w, &h) != 2) continue;
          if (![fm fileExistsAtPath:[[us stringByAppendingPathComponent:d] stringByAppendingPathComponent:@"exe-bytes.txt"]]) continue;
          double dd = fabs(log((double)w / vw)) + fabs(log((double)h / vh)); if (dd < bd) { bd = dd; best = d; } }
        if (best) { settings[@"layout"] = best; g_layout_now = best; }
        settings[@"live_vw"] = [NSString stringWithFormat:@"%d", vw]; settings[@"live_vh"] = [NSString stringWithFormat:@"%d", vh];
        settings[@"live_pw"] = [NSString stringWithFormat:@"%.0f", pts.width]; settings[@"live_ph"] = [NSString stringWithFormat:@"%.0f", pts.height];
      } }
    { NSString *l = S(@"layout", @"stock"), *vs = [l isEqual:@"compact"] ? @"1280x960" : [l isEqual:@"large"] ? @"1600x1200" : l, *set = nil;
      NSFileManager *fm = NSFileManager.defaultManager; int w = 0, h = 0;
      if (sscanf(vs.UTF8String, "%dx%d", &w, &h) == 2 && w >= 640 && h >= 480 && w <= 7680 && h <= 4320)
        for (NSString *d in @[@"UISets", @"UIScale"]) { NSString *c = [[client stringByAppendingPathComponent:d] stringByAppendingPathComponent:vs];
          if ([fm fileExistsAtPath:[c stringByAppendingPathComponent:@"exe-bytes.txt"]]) { set = c; break; } }
      // .ui-mode in the run folder (guest reads look there first): the Display window's "Now" line (Mac app names)
      NSString *mode = @"stock";
      if (set) { CW = w; CH = h; setenv("GW_UI_OVERLAY", set.UTF8String, 1);
        mode = [vs isEqual:@"1280x960"] ? @"large" : [vs isEqual:@"1600x1200"] ? @"xlarge" : vs;
        if (CW * 3 != CH * 4) setenv("GW_ASPECT", [NSString stringWithFormat:@"%.6f", (double)CW / CH].UTF8String, 1); }
      [[mode stringByAppendingString:@"\n"] writeToFile:[run stringByAppendingPathComponent:@".ui-mode"] atomically:YES encoding:NSUTF8StringEncoding error:nil];
      BH = 768; BW = (int)lround(768.0 * CW / CH); }
    test_mode = getenv("GW_APP_TEST") != NULL;
    NSString *exe = S(@"exe", @"GodsWar.exe");   // 2026-11-16: Origin.exe was removed from client 1.5.0; GodsWar.exe is the same exe
    if (!client.length || ![[NSFileManager defaultManager] fileExistsAtPath:[client stringByAppendingPathComponent:exe]]) {
      fprintf(stderr, "gwplay: settings 'client' must point at a GodsWar client folder with %s (got '%s')\n", exe.UTF8String, client.UTF8String); return 2; }
    // config.ini for the guest (the run dir overrides the client's own)
    NSString *cfg = [NSString stringWithFormat:@"[SERVER]\r\nPORT=%@\r\nIP=%@\r\n\r\n[SYSTEM]\r\nLocals=en_us\r\nSCREENWIDTH=%d\r\nSCREENHEIGHT=%d\r\nISWINDOWS=0\r\nSOUND=%@\r\nFULL_WINDOWS=0\r\nRegion=11\r\nISFB=0\r\nAvatar=%@\r\n\r\n[DEBUG]\r\nMAP_TERRAIN=1\r\nMAP_WATER=1\r\nSKILL_DISPLAY=1\r\nAVATAR=1\r\n",
      S(@"port", @"6999"), S(@"server", @"YOUR_SERVER_IP"), CW, CH, S(@"sound", @"1"),
      S(@"avatar", @"2")];   // 2 = new character models (Characters_new, what the Wine app's players use), 1 = old
    [cfg writeToFile:[run stringByAppendingPathComponent:@"config.ini"] atomically:YES encoding:NSUTF8StringEncoding error:nil];
    // renderer (2026-11-21, console d13): metal = GPU (host/mtl.m), cpu = the band rasteriser; an env GW_RENDERER wins
    setenv("GW_RENDERER", [S(@"renderer", @"metal") isEqual:@"cpu"] ? "cpu" : "metal", 0);
    // render scale (O13 step 5): the GPU draws the game at k x and the window shows it sharp; auto (23 Dec) = exactly the window's own pixels, any size; 1-3 = the old fixed scale
    { NSString *rs = S(@"render_scale", @"auto"); int k = rs.intValue;
      if (k < 1 || k > 3) { k = 1; g_native = ![S(@"renderer", @"metal") isEqual:@"cpu"] && !getenv("GW_RSCALE") && !(getenv("GW_RENDERER") && strcmp(getenv("GW_RENDERER"), "metal")); }
      if (![S(@"renderer", @"metal") isEqual:@"cpu"]) setenv("GW_RSCALE", [NSString stringWithFormat:@"%d", k].UTF8String, 0); }
    { char b[16]; const char *k[3] = {"GW_FPS", "GW_FPS_BG", "GW_FPS_HIDDEN"}; NSString *s[3] = {S(@"fps", @"60"), S(@"fps_background", @"20"), S(@"fps_hidden", @"10")}; int d[3] = {60, 20, 10};
      for (int i = 0; i < 3; i++) { snprintf(b, sizeof b, "%d", fps_value(s[i], d[i])); setenv(k[i], b, 0); } }
    if (g_native) setenv("GW_NATIVE", "1", 1);   // hitex.c
    if ([S(@"fast_dress", @"1") isEqual:@"0"]) setenv("GW_FASTDRESS", "0", 0);   // dress.c: people who come into view, as the original does it
    if ([S(@"crowd_spread", @"1") isEqual:@"0"]) setenv("GW_CROWDSPREAD", "0", 0);   // crowd.c: a crowd that appears at once, all in one picture as the original does it
    setenv("GW_SHOT_EVERY", "0", 0); setenv("GW_STAT_EVERY", "250", 0);
    setenv("GW_SPIKE", "80", 0);   // 2026-11-18: slow-frame log + frame-time histogram in gwhost.log (cheap; no sampler, no shim timing)
    // GW_TEST_SOUND=1: sound stays on in a GW_APP_TEST run (0.8.7 sound-on resize tests; test mode alone turns it off)
    if ((!test_mode || getenv("GW_TEST_SOUND")) && [S(@"sound", @"1") isEqual:@"1"]) setenv("GW_AUDIO", "coreaudio", 0);
    // optional auto-login: the account/password are typed into the game's own login form by a generated
    // input script; the password goes through a private temp file that is deleted once read
    // Rig test aid only: refused for any server outside private address ranges, so a live password is never
    // typed from a file (the example settings no longer carry account/password lines).
    NSString *srv = S(@"server", @"YOUR_SERVER_IP");
    BOOL rig = [srv hasPrefix:@"10."] || [srv hasPrefix:@"127."] || [srv hasPrefix:@"192.168."];
    if ([S(@"autologin", @"0") isEqual:@"1"] && !rig) fprintf(stderr, "gwplay: autologin ignored (only for the private rig)\n");
    if (rig && [S(@"autologin", @"0") isEqual:@"1"] && settings[@"account"] && settings[@"password"] && !getenv("GW_INPUT")) {
      NSString *dir = [NSTemporaryDirectory() stringByAppendingPathComponent:[NSString stringWithFormat:@"gwplay-%d", getpid()]];
      [[NSFileManager defaultManager] createDirectoryAtPath:dir withIntermediateDirectories:YES attributes:@{NSFilePosixPermissions: @0700} error:nil];
      NSString *pf = [dir stringByAppendingPathComponent:@"p"], *af = [dir stringByAppendingPathComponent:@"a"], *sf = [dir stringByAppendingPathComponent:@"login.in"];
      [settings[@"account"] writeToFile:af atomically:NO encoding:NSUTF8StringEncoding error:nil];
      [settings[@"password"] writeToFile:pf atomically:NO encoding:NSUTF8StringEncoding error:nil];
      chmod(pf.UTF8String, 0600); chmod(af.UTF8String, 0600);
      // the login form's points are linear in the game size (LoginUI.xml of the UISets 1280x720 and 3840x2160; stock 1024x768 fits)
      int vw = g_live ? [settings[@"live_vw"] intValue] : CW, vh = g_live ? [settings[@"live_vh"] intValue] : CH;
      double kx = 0.5395 * (vw - 1280), ky = 0.5715 * (vh - 720);
      int x1 = (int)lround(652 + kx), x3 = (int)lround(650.5 + kx), y1 = (int)lround(305.5 + ky), y2 = (int)lround(382 + ky), y3 = (int)lround(469 + ky);
      NSString *scr = [NSString stringWithFormat:@"10 down %d %d\n12 up %d %d\n14 typefile %@\n18 down %d %d\n20 up %d %d\n22 typefile %@\n28 down %d %d\n30 up %d %d\n",
        x1, y1, x1, y1, af, x1, y2, x1, y2, pf, x3, y3, x3, y3];
      [scr writeToFile:sf atomically:NO encoding:NSUTF8StringEncoding error:nil]; setenv("GW_INPUT", sf.UTF8String, 1); setenv("GW_INPUT_UNLINK", dir.UTF8String, 1);
    }
    emu_argv[0] = "gwplay"; emu_argv[1] = strdup(client.UTF8String); emu_argv[2] = strdup(run.UTF8String); emu_argv[3] = strdup(exe.UTF8String);

    [NSApplication sharedApplication];
    // 2026-11-17: keep macOS from throttling the game (App Nap, timer coalescing) when its window is behind others
    // (updatePace holds the activity and drops the exact timers when the window is not in front)
    GWApp *app = [GWApp new]; NSApp.delegate = app;
    // GW_APP_TEST_SHOW=1 (2026-11-17): scripted test with a real, visible window that never takes focus: accessory app
    // (no Dock icon, no menu bar), window ordered BEHIND the user's windows, app never activated.
    int test_show = test_mode && getenv("GW_APP_TEST_SHOW") && atoi(getenv("GW_APP_TEST_SHOW"));
    [NSApp setActivationPolicy:test_show ? NSApplicationActivationPolicyAccessory : test_mode ? NSApplicationActivationPolicyProhibited : NSApplicationActivationPolicyRegular];
    if (!test_mode) {
      NSMenu *bar = [NSMenu new]; NSMenuItem *it = [NSMenuItem new]; [bar addItem:it]; NSMenu *m = [NSMenu new];
      [m addItemWithTitle:@"New Window" action:@selector(newWindow:) keyEquivalent:@"n"].target = app;
      [m addItem:[NSMenuItem separatorItem]];
      if ([NSBundle.mainBundle pathForResource:@"README" ofType:@"txt" inDirectory:@"Licences"]) { [m addItemWithTitle:@"Licence and Source Code" action:@selector(showLicence:) keyEquivalent:@""].target = app; [m addItem:[NSMenuItem separatorItem]]; }
      [m addItemWithTitle:@"Quit GodsWar" action:@selector(terminate:) keyEquivalent:@"q"]; it.submenu = m; NSApp.mainMenu = bar;
    }
    NSRect fr = NSMakeRect(0, 0, CW, CH);
    if (g_live) { fr.size = NSMakeSize([settings[@"live_pw"] doubleValue], [settings[@"live_ph"] doubleValue]);
      CW = [settings[@"live_vw"] intValue]; CH = [settings[@"live_vh"] intValue]; resize_request(CW, CH); }   // config.ini keeps the start set's size
    app->win = [[NSWindow alloc] initWithContentRect:fr styleMask:NSWindowStyleMaskTitled | NSWindowStyleMaskClosable | NSWindowStyleMaskMiniaturizable | NSWindowStyleMaskResizable backing:NSBackingStoreBuffered defer:NO];
    g_win = app->win; app->win.title = @"GodsWar"; app->win.delegate = app; app->win.acceptsMouseMovedEvents = YES;
    if (g_live) app->win.contentMinSize = NSMakeSize(800, 560); else app->win.contentAspectRatio = NSMakeSize(CW, CH);
    app->win.releasedWhenClosed = NO; app->win.collectionBehavior = NSWindowCollectionBehaviorFullScreenPrimary;
    { const char *r = getenv("GW_RENDERER"), *pr = getenv("GW_PRESENT"); g_mlayer = r && !strcmp(r, "metal") && !(pr && !strcmp(pr, "cg")); }
    app->view = [[GWView alloc] initWithFrame:fr]; app->view.wantsLayer = YES; app->view.layerContentsRedrawPolicy = NSViewLayerContentsRedrawNever;
    app->view.layer.contentsGravity = kCAGravityResizeAspect; app->view.layer.magnificationFilter = kCAFilterLinear; app->view.layer.minificationFilter = kCAFilterLinear; app->view.layer.opaque = YES; app->win.contentView = app->view; [app->win makeFirstResponder:app->view];
    if (g_mlayer) { CAMetalLayer *ml = (CAMetalLayer *)app->view.layer;
      if (![ml isKindOfClass:CAMetalLayer.class]) g_mlayer = 0;
      else { ml.device = MTLCreateSystemDefaultDevice(); ml.pixelFormat = MTLPixelFormatBGRA8Unorm; ml.framebufferOnly = !getenv("GW_LAYER_SNAP"); ml.maximumDrawableCount = 3;
        [app->view syncDrawable]; mtl_attach_layer((__bridge void *)ml); } }
    if (NSApp.mainMenu) [app buildViewMenu:NSApp.mainMenu]; else if (test_mode) { NSMenu *bar = [NSMenu new]; [bar addItem:[NSMenuItem new]]; [app buildViewMenu:bar]; g_testbar = bar; }
    if (g_live) [app updateScaleUI]; else [app applyUISize:S(@"uisize", @"auto") save:NO];
    if (test_mode) {
      NSString *txt = [NSString stringWithContentsOfFile:[NSString stringWithUTF8String:getenv("GW_APP_TEST")] encoding:NSUTF8StringEncoding error:nil];
      app->script = [txt componentsSeparatedByCharactersInSet:[NSCharacterSet newlineCharacterSet]];
      if (test_show) { [app->win setFrameOrigin:NSMakePoint(40, 40)]; [app->win orderBack:nil]; NSLog(@"gwplay test: window %ld shown behind other windows", (long)app->win.windowNumber); }
    } else { [app->win center]; [app->win makeKeyAndOrderFront:nil]; [NSApp activateIgnoringOtherApps:YES]; pad_start(app->win); }
    app->t0 = [NSDate timeIntervalSinceReferenceDate];
    [NSTimer scheduledTimerWithTimeInterval:1.0 / 60 target:app selector:@selector(tick:) userInfo:nil repeats:YES];
    notice_show(app->view);
    [app updatePace]; if (g_mlayer) [app applyFps]; g_view = app->view; gw_front_ready = front_ready;
    pthread_attr_t at; pthread_attr_init(&at); pthread_attr_setstacksize(&at, 256u << 20); pthread_t th; pthread_create(&th, &at, emu_thread, NULL);
    [NSApp run];
  }
  return 0;
}
