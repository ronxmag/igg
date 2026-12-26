// Frame pacing (efficiency, 23 Dec 2026): how often the game may draw. The game itself has no limit: its main loop is
// "message waiting? handle it : draw a frame", so it draws as fast as the emulator (or the display) lets it.
// Three rates, picked by what the player can see: in front, behind another app's window, or not visible at all
// (minimised, hidden or fully covered; host/mac.m reports it through pace_window()). 0 = no limit.
//   GW_FPS (front), GW_FPS_BG, GW_FPS_HIDDEN; the Mac app sets them from settings.ini (fps, fps_background, fps_hidden).
// The wait sits in the message pump, when the queue is empty and a frame was drawn since the last wait. It is an ordinary
// guest-thread block (like Sleep), so the sound thread keeps running and the next due window timer is never slept over.
#include "gw.h"
#include <string.h>
extern int g_present_frames;
extern int thread_sleep_from_shim(int nargs, uint64_t until_us);
extern int user_next_timer_ms(void);          // ms until the next WM_TIMER is due, -1 = none
static volatile int state;                    // 0 front, 1 background, 2 not visible
static volatile int fps[3] = {-1, -1, -1};
static int env_fps(const char *k, int def) { const char *e = getenv(k); int v = e && *e ? atoi(e) : def; return v < 0 ? 0 : v > 0 && v < 5 ? 5 : v > 240 ? 240 : v; }
static void init(void) {   // from the main thread (Mac app) or the first empty message pump
  if (fps[0] >= 0) return;
#if defined(GW_APP) || defined(GW_RUN_RESET)
  int def = 0;    // the Mac app sets the variables; iOS keeps its own pause (mtl_layer_pause)
#else
  int def = getenv("GW_VCLOCK") && atoi(getenv("GW_VCLOCK")) > 0 ? 0 : 30;   // headless test client: nobody looks at it
#endif
  fps[1] = env_fps("GW_FPS_BG", def); fps[2] = env_fps("GW_FPS_HIDDEN", def); fps[0] = env_fps("GW_FPS", def);
  extern FILE *LOG; if (LOG) gw_log("pace: at most %d frames a second in front, %d in the background, %d when not visible (0 = no limit)", fps[0], fps[1], fps[2]);
}
void pace_window(int s) { if (s == state) return; state = s; extern FILE *LOG; if (LOG) gw_log("pace: window %s", s == 2 ? "not visible" : s ? "in the background" : "in front"); }
int pace_state(void) { return state; }
int pace_front(void) { init(); return fps[0]; }   // the chosen rate in front, 0 = no limit
void pace_set(int front) { init(); fps[0] = front; }  // View menu
// PeekMessage found nothing. Returns 1 if the guest thread was put to sleep (the shim then returns at once, EAX = 0).
int pace_wait(int nargs) {
  static int seen; static uint64_t next;
  init(); if (g_present_frames == seen) return 0;
  seen = g_present_frames; int f = fps[state]; if (f <= 0) { next = 0; return 0; }
  uint64_t now = now_us(), per = 1000000 / (uint64_t)f;
  next = next && next + per > now ? next + per : now;   // late frames are not caught up
  if (next > now + per) next = now + per;               // the rate went up
  uint64_t until = next; if (until < now + 1000) return 0;
  int t = user_next_timer_ms(); if (t >= 0 && now + (uint64_t)t * 1000 < until) until = now + (uint64_t)t * 1000;
  if (until < now + 1000) return 0;
  return thread_sleep_from_shim(nargs, until);
}
