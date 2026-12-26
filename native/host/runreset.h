// In-place game restart (iOS, 17 Dec 2026; the game's System > Reload).
//
// System > Reload starts a new copy of GodsWar.exe and quits (k32.c CreateProcessA / ExitProcess; the exe's exit path
// then faults after "Close Monitor", core.c on_sig). The Mac app starts itself again (mac.m relaunch); an iPhone app
// cannot, so the iOS shell runs the game again in the same process, on the same host thread (aot_interp.cc allows one
// interpreter thread): native/ios/app/main.m jumps out of the old run and calls gw_run_reset, then gw_main again.
// For that every host global must be back at its start value. Rather than a reset function per file (dozens of lazily
// filled statics hold guest addresses: vtables, cached strings, handles), every global defined after this header in a
// host .c file goes to two sections of its own: __DATA,__gwrun (initialised) and __DATA,__gwrunz (zero). gw_run_snapshot
// copies __gwrun once before the first run; gw_run_reset closes what the old run left open (files, sockets, GPU
// textures, sound buffers), then copies __gwrun back and zeroes __gwrunz. GW_KEEP marks what must outlive a run: state
// of long-lived host threads (keep-alive, watchdog, input queue, render workers), mutexes such threads may hold, the
// hooks the app shell sets, the guest memory mapping and the logs. dsound.c and setsync.c opt out as a whole (audio and
// sync threads) and reset what they must themselves. mtl.m (Objective-C) does not include this header: its Metal device,
// queue and pipelines live on. Only the iPhone build does this (TARGET_OS_IPHONE); the Mac binaries are unchanged.
#pragma once
#if defined(__APPLE__)
#include <TargetConditionals.h>
#endif
#if defined(TARGET_OS_IPHONE) && TARGET_OS_IPHONE
#define GW_RUN_RESET 1
#define GW_KEEP __attribute__((section("__DATA,__data")))
void gw_run_snapshot(void);   // core.c: once, before the first gw_main
void gw_run_reset(void);      // core.c: after a run was left (longjmp), before gw_main runs again
#pragma clang section data="__DATA,__gwrun" bss="__DATA,__gwrunz,zerofill"
#else
#define GW_KEEP
#endif
