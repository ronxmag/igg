#include <ctype.h>
// gwhost core: arena, CPU, thunks, guest calls, PE loader, heap, handles, main.
#define _XOPEN_SOURCE 700
#define _DARWIN_C_SOURCE 1
#include "gw.h"
#include <sys/mman.h>
#include <unistd.h>
#include <sys/stat.h>
#include <dirent.h>
#include <strings.h>
#include <time.h>
#include <unistd.h>
#include <iconv.h>
#include <signal.h>
#include <pthread.h>
#include "coctx.h"   // arm64 switch (iOS has no ucontext)
GW_KEEP void (*gw_before_uc_open)(void);   // set by the iOS shell before gw_main
#include <pthread/qos.h>

GW_KEEP u8 *M; uc_engine *uc; GW_KEEP FILE *LOG; int g_trace;   // GW_KEEP: the iOS restart reuses the arena mapping and the log (runreset.h)
char g_client_dir[1024], g_run_dir[1024];
u32 g_esp; int g_shim_jumped; u32 g_ret_edx; static int g_edx_set;
void shim_set_edx(u32 v) { g_ret_edx = v; g_edx_set = 1; }

#define ARENA_LO   0x00010000u
#define ARENA_HI   0xFE000000u
#define THUNK_BASE 0xFE000000u
#define THUNK_SIZE 0x00100000u
#define MAGIC_RET  (THUNK_BASE + THUNK_SIZE - 0x100)  // gcall return target (hlt)
#define MAGIC_EXIT (THUNK_BASE + THUNK_SIZE - 0x80)
#define GDT_ADDR   0x7FFF0000u
#define TEB_ADDR   0x7FFDE000u
#define PEB_ADDR   0x7FFDF000u
#define HEAP_LO    0x16000000u
#define HEAP_HI    0x40000000u
#define VM_LO      0x40000000u
#define VM_HI      0x70000000u
#define STACK_TOP  0x7F000000u

int g_log_buffered;
void gw_log(const char *fmt, ...) {
  va_list ap; va_start(ap, fmt); vfprintf(LOG, fmt, ap); va_end(ap); fputc('\n', LOG);
  if (!g_log_buffered) fflush(LOG);   // buffered from the first Present on; Present flushes once per frame
}
static u32 bt_eip;
GW_KEEP void (*gw_fatal_hook)(const char *msg);   // set by the iOS shell; NULL elsewhere
GW_KEEP void (*gw_exit_hook)(int code, int fault);  // iOS shell: the game ended (ExitProcess) or faulted; says so, does not return
void gw_fatal(const char *fmt, ...) {
  va_list ap; va_start(ap, fmt); fprintf(LOG, "FATAL: "); vfprintf(LOG, fmt, ap); va_end(ap); fputc('\n', LOG);
  dump_regs(); fflush(LOG);
  va_start(ap, fmt); fprintf(stderr, "FATAL: "); vfprintf(stderr, fmt, ap); va_end(ap); fputc('\n', stderr);
  if (gw_fatal_hook) { char m[512]; va_start(ap, fmt); vsnprintf(m, sizeof m, fmt, ap); va_end(ap); gw_fatal_hook(m); }   // iOS: tell the player (does not return)
  exit(3);
}

// ---------------- shim registry / thunks ----------------
typedef struct { char dll[24]; char name[96]; int nargs; shim_fn fn; int seen; int co; unsigned long calls; int (*co_skip)(void); uint64_t fwall, fcpu; unsigned fcalls; } Shim;
static GW_KEEP Shim **shims; static GW_KEEP int nshims, capshims;   // registered by constructors, once per process
typedef struct { Shim *s; char dll[24]; char name[96]; } Thunk;
#define MAXTHUNK ((THUNK_SIZE - 0x1000) / 8)
static Thunk *thunks; static int nthunks;
static GW_KEEP FILE *OBS;

static void upcase(char *d, const char *s, size_t n) {
  size_t i = 0; for (; s[i] && i < n - 1; i++) d[i] = (char)toupper((unsigned char)s[i]); d[i] = 0;
  char *dot = strrchr(d, '.'); if (dot && !strcmp(dot, ".DLL")) *dot = 0;
}
void shim_register(const char *dll, const char *name, int nargs, shim_fn fn) {
  if (nshims == capshims) { capshims = capshims ? capshims * 2 : 512; shims = realloc(shims, capshims * sizeof(Shim *)); }
  Shim *s = calloc(1, sizeof *s); shims[nshims++] = s;
  upcase(s->dll, dll, sizeof s->dll); snprintf(s->name, sizeof s->name, "%s", name); s->nargs = nargs; s->fn = fn;
  static const char *CO[] = {"CreateWindowExW", "CreateWindowExA", "DestroyWindow", "DispatchMessageW", "DispatchMessageA", "SendMessageW",
    "SendMessageA", "CallWindowProcW", "CallWindowProcA", "RaiseException", "RtlUnwind", "LoadLibraryA", "LoadLibraryW", "LoadLibraryExA",
    "LoadLibraryExW", "CreateThread", NULL};
  for (int i = 0; CO[i]; i++) if (!strcmp(name, CO[i])) s->co = 1;
}
// GW_SHIMSTATS=1: the Present stat line is followed by the most-called shims since the previous one
void shim_stats_dump(int frames) {
  static int on = -1; if (on < 0) on = getenv("GW_SHIMSTATS") != NULL; if (!on) return;
  char b[2048]; int o = 0; o += snprintf(b + o, sizeof b - o, "shim calls over %d frames:", frames);
  for (int k = 0; k < 14; k++) { Shim *best = NULL; for (int i = 0; i < nshims; i++) if (shims[i]->calls && (!best || shims[i]->calls > best->calls)) best = shims[i];
    if (!best) break; o += snprintf(b + o, sizeof b - o, " %s=%lu", best->name, best->calls); best->calls = 0; if (o > 1900) break; }
  for (int i = 0; i < nshims; i++) shims[i]->calls = 0;
  gw_log("%s", b);
}
// GW_SPIKE: per-frame wall and thread-CPU time of each plain shim (logged for slow frames)
static uint64_t thr_cpu_ns(void) { struct timespec t; clock_gettime(CLOCK_THREAD_CPUTIME_ID, &t); return (uint64_t)t.tv_sec * 1000000000ull + t.tv_nsec; }
static inline u32 shim_call(Shim *s) {
  static int on = -1; if (on < 0) on = getenv("GW_SPIKE_SHIMS") != NULL;
  if (!g_spike_ms || !on) return s->fn();
  uint64_t w = mono_ns(), c = thr_cpu_ns(); u32 r = s->fn(); s->fwall += mono_ns() - w; s->fcpu += thr_cpu_ns() - c; s->fcalls++; return r; }
void spike_shims_log(int show) {
  if (show) { char b[900]; int o = 0; uint64_t tw = 0, tc = 0; for (int i = 0; i < nshims; i++) { tw += shims[i]->fwall; tc += shims[i]->fcpu; }
    o += snprintf(b, sizeof b, "  spike shims total wall=%ums cpu=%ums; top:", (u32)(tw / 1000000), (u32)(tc / 1000000));
    for (int k = 0; k < 6; k++) { Shim *best = NULL; for (int i = 0; i < nshims; i++) if (shims[i]->fwall && (!best || shims[i]->fwall > best->fwall)) best = shims[i];
      if (!best) break; o += snprintf(b + o, sizeof b - o, " %s=%u/%ums(%u)", best->name, (u32)(best->fwall / 1000000), (u32)(best->fcpu / 1000000), best->fcalls); best->fwall = 0; if (o > 800) break; }
    gw_log("%s", b); }
  for (int i = 0; i < nshims; i++) { shims[i]->fwall = shims[i]->fcpu = 0; shims[i]->fcalls = 0; } }
// a coroutine shim whose co_skip() returns nonzero runs as a plain shim for that call (no guest callback needed)
void shim_set_co_skip(const char *name, int (*f)(void)) { for (int i = 0; i < nshims; i++) if (!strcmp(shims[i]->name, name)) shims[i]->co_skip = f; }
void shim_mark_co(const char *dll, const char *name) { (void)dll; for (int i = 0; i < nshims; i++) if (!strcmp(shims[i]->name, name)) shims[i]->co = 1; }
static Shim *shim_find(const char *dll, const char *name) {
  char D[24]; upcase(D, dll, sizeof D);
  for (int i = 0; i < nshims; i++) if (!strcmp(shims[i]->dll, D) && !strcmp(shims[i]->name, name)) return shims[i];
  return NULL;
}
// Thunks: simple shims (no guest callbacks, no EIP change) use `sysenter; ret 4*nargs`: unicorn calls the
// SYSENTER hook from inside the translated block, so the shim runs without leaving the CPU loop and the guest
// `ret n` pops the arguments itself (GW_SLOWTHUNK=1 disables this). Coroutine shims, unimplemented imports and
// shims that touch unicorn's code cache keep `int 0x2e; ret` (interrupt exit, full register control).
static int fast_thunks = -1;
static int shim_fast_ok(const Shim *s) {
  if (fast_thunks < 0) fast_thunks = getenv("GW_SLOWTHUNK") ? 0 : 1;
  if (!fast_thunks || !s || !s->fn || s->co) return 0;
  static const char *SLOW[] = {"FlushInstructionCache", "VirtualProtect", "ExitProcess", "ExitThread", "TerminateProcess",
    // thread.c: shims that may switch guest threads (they set g_shim_jumped)
    "Sleep", "SleepEx", "SwitchToThread", "WaitForSingleObject", "WaitForSingleObjectEx", "WaitForMultipleObjects",
    "WaitForMultipleObjectsEx", "EnterCriticalSection", "ThreadReturn", "PeekMessageW", "PeekMessageA", "GetMessageW", "GetMessageA", NULL};
  for (int i = 0; SLOW[i]; i++) if (!strcmp(s->name, SLOW[i])) return 0;
  return 1;
}
static u32 thunk_new(Shim *s, const char *dll, const char *name) {
  if (nthunks >= (int)MAXTHUNK) gw_fatal("out of thunks");
  int i = nthunks++; thunks[i].s = s; upcase(thunks[i].dll, dll, sizeof thunks[i].dll);
  snprintf(thunks[i].name, sizeof thunks[i].name, "%s", name);
  u32 a = THUNK_BASE + 8 * i;
  if (shim_fast_ok(s)) { u32 n = 4 * s->nargs; M[a] = 0x0F; M[a + 1] = 0x34; M[a + 2] = 0xC2; M[a + 3] = n & 255; M[a + 4] = n >> 8; }  // sysenter; ret n
  else { M[a] = 0xCD; M[a + 1] = 0x2E; M[a + 2] = 0xC3; }  // int 0x2e; ret
  return a;
}
u32 thunk_alloc_named(const char *dll, const char *name, int nargs, shim_fn fn) {
  Shim *s = shim_find(dll, name);
  if (!s) { shim_register(dll, name, nargs, fn); s = shims[nshims - 1]; }
  return thunk_new(s, dll, name);
}
u32 thunk_for(const char *dll, const char *name) {
  Shim *s = shim_find(dll, name); if (!s) return 0;
  return thunk_new(s, dll, name);
}
shim_fn thunk_host_fn(u32 a) {   // the host function behind a thunk address (host-side COM calls, d3dx.c)
  u32 i = (a - THUNK_BASE) / 8; return a >= THUNK_BASE && i < (u32)nthunks && thunks[i].s ? thunks[i].s->fn : NULL; }
static u32 thunk_import(const char *dll, const char *name) {  // always succeeds; traps if unimplemented
  return thunk_new(shim_find(dll, name), dll, name);
}

// ---------------- registers / backtrace ----------------
static const int REGIDS[] = {UC_X86_REG_EAX, UC_X86_REG_EBX, UC_X86_REG_ECX, UC_X86_REG_EDX, UC_X86_REG_ESI,
                             UC_X86_REG_EDI, UC_X86_REG_EBP, UC_X86_REG_ESP, UC_X86_REG_EIP, UC_X86_REG_EFLAGS};
static u32 rd(int r) { u32 v = 0; uc_reg_read(uc, r, &v); return v; }
static void wr(int r, u32 v) { uc_reg_write(uc, r, &v); }
void dump_regs(void) {
  if (!uc) return;
  u32 eip = rd(UC_X86_REG_EIP), esp = rd(UC_X86_REG_ESP), ebp = rd(UC_X86_REG_EBP);
  fprintf(LOG, "  eip=%08x(%s) eax=%08x ebx=%08x ecx=%08x edx=%08x esi=%08x edi=%08x ebp=%08x esp=%08x\n",
          eip, addr_sym(eip), rd(UC_X86_REG_EAX), rd(UC_X86_REG_EBX), rd(UC_X86_REG_ECX), rd(UC_X86_REG_EDX),
          rd(UC_X86_REG_ESI), rd(UC_X86_REG_EDI), ebp, esp);
  fprintf(LOG, "  stack:"); for (int i = 0; i < 12 && esp + 4 * i < ARENA_HI; i++) fprintf(LOG, " %08x", r32(esp + 4 * i));
  fprintf(LOG, "\n  ebp chain:");
  for (int i = 0; i < 24 && ebp > 0x10000 && ebp < STACK_TOP + 0x100000; i++) { fprintf(LOG, " %s", addr_sym(r32(ebp + 4))); ebp = r32(ebp); }
  fprintf(LOG, "\n"); fflush(LOG);
}

// ---------------- hooks ----------------
// Shims that call back into the guest run on host coroutines, so there is only ever ONE uc_emu_start
// level (unicorn's cpu jmp_env breaks under nesting). gcall() inside a coroutine points the CPU at the
// guest function with a per-coroutine trap address as return address, switches back to the hook, and the
// hook returns into the guest. When the guest returns to the trap, the coroutine is resumed.
#define NCO 64
#define CO_STACK (1u << 20)
#define CO_TRAP(k) (THUNK_BASE + THUNK_SIZE - 0x800 + 8 * (k))
typedef struct Co { gw_ctx ctx; u8 *stack; Shim *s; u32 esp, ret, gret; int done, used, jumped, waiting; u32 saved[10]; u32 edx; int edx_set; u32 trap_sp; int tid, reinit; } Co;
static GW_KEEP Co cos[NCO]; static gw_ctx main_ctx; static Co *co_cur;   // GW_KEEP: the iOS restart reuses the host stacks
static inline void shimseq_rec(u32 eip, u32 esp);
static void finish_thunk(Shim *s, u32 esp, u32 ret, int jumped, int edx_set, u32 edx) {
  if (jumped) return;
  u32 ra = r32(esp);
  wr(UC_X86_REG_EAX, ret); if (edx_set) wr(UC_X86_REG_EDX, edx);
  wr(UC_X86_REG_ESP, esp + 4 + 4 * s->nargs); wr(UC_X86_REG_EIP, ra);
}
// Abandoned coroutines (stage 6): an SEH handler called from RaiseException with gcall may never return to its
// CO_TRAP: MSVC's C++ catch path runs RtlUnwind and the catch block, then jumps to the continuation with ESP above the
// handler's frame. That coroutine would stay used and waiting for ever (leaking one of the NCO, and co_any_waiting()
// would turn preemption off for good). A waiting coroutine of the current guest thread whose trap return address now
// lies below the guest ESP has been abandoned: the guest popped that frame. It is freed and rebuilt on its next use.
int thread_cur_tid(void);
unsigned long co_n_reclaimed;
static void co_reclaim(void) {
  static int off = -1; if (off < 0) off = getenv("GW_CORECLAIM") && !strcmp(getenv("GW_CORECLAIM"), "0");   // test switch
  if (off) return;
  // not while the guest is about to execute a trap: a callback's own "ret N" has already moved ESP above the trap's
  // slot, and a preemption stop can land between that ret and the trap (found in the stage 7 coverage runs)
  u32 esp = rd(UC_X86_REG_ESP), eip = rd(UC_X86_REG_EIP); int tid = thread_cur_tid();
  if (eip >= CO_TRAP(0) && eip < CO_TRAP(NCO)) return;
  for (int i = 0; i < NCO; i++) { Co *c = &cos[i];
    if (c->used && c->waiting && c->tid == tid && esp > c->trap_sp) {
      gw_log("coroutine %d (%s) abandoned by the guest (trap at %08x, esp %08x): reclaimed", i, c->s ? c->s->name : "?", c->trap_sp, esp);
      c->used = 0; c->waiting = 0; c->done = 0; c->reinit = 1; co_n_reclaimed++; } } }
static void co_entry(void) {   // runs forever: one shim call per resume, so makecontext happens once per coroutine
  for (;;) {
    Co *c = co_cur; g_esp = c->esp; g_shim_jumped = 0; g_edx_set = 0;
    c->ret = c->s->fn();
    c->jumped = g_shim_jumped; c->edx_set = g_edx_set; c->edx = g_ret_edx; c->done = 1;
    gw_ctx_swap(&c->ctx, &main_ctx);
  }
}
static void co_resume(Co *c) {
  Co *prev = co_cur; co_cur = c;
  gw_ctx_swap(&main_ctx, &c->ctx);
  co_cur = prev;
  if (c->done) { c->used = 0; finish_thunk(c->s, c->esp, c->ret, c->jumped, c->edx_set, c->edx); }
}
static void on_thunk(void) {
  u32 eip = rd(UC_X86_REG_EIP) - 2, esp = rd(UC_X86_REG_ESP);
  if (eip >= CO_TRAP(0) && eip < CO_TRAP(NCO)) {           // guest returned from a coroutine's gcall
    Co *c = &cos[(eip - CO_TRAP(0)) / 8];
    if (!c->used || !c->waiting) gw_fatal("stray coroutine return %08x", eip);
    c->gret = rd(UC_X86_REG_EAX); c->waiting = 0;
    for (int i = 0; i < 10; i++) wr(REGIDS[i], c->saved[i]);
    co_resume(c); return;
  }
  u32 idx = (eip - THUNK_BASE) / 8;
  if (eip < THUNK_BASE || idx >= (u32)nthunks) gw_fatal("int 2e outside thunks at %08x", eip);
  Thunk *t = &thunks[idx]; Shim *s = t->s; shimseq_rec(eip, esp);
  if (!s || !s->fn) {
    gw_log("UNIMPLEMENTED %s!%s called from %s", t->dll, t->name, addr_sym(r32(esp)));
    fprintf(stderr, "UNIMPLEMENTED %s!%s called from %s\n", t->dll, t->name, addr_sym(r32(esp)));
    if (OBS) { fprintf(OBS, "%s\t%s\tUNIMPLEMENTED\n", t->dll, t->name); fflush(OBS); }
    dump_regs(); uc_emu_stop(uc); exit(4);
  }
  s->calls++;
  if (!s->seen) { s->seen = 1; if (OBS) { fprintf(OBS, "%s\t%s\n", s->dll, s->name); fflush(OBS); } }
  if (g_trace) gw_log("-> %s!%s(%08x,%08x,%08x,%08x) from %s", s->dll, s->name, r32(esp + 4), r32(esp + 8), r32(esp + 12), r32(esp + 16), addr_sym(r32(esp)));
  int skip = 0;
  if (s->co && s->co_skip) { u32 se = g_esp; g_esp = esp; skip = s->co_skip(); g_esp = se; }
  if (s->co && !skip) {
    Co *c = NULL; co_reclaim(); for (int i = 0; i < NCO; i++) if (!cos[i].used) { c = &cos[i]; break; }
    if (!c) gw_fatal("out of coroutines");
    if (!c->stack || c->reinit) {   // a reclaimed coroutine's host stack still holds the abandoned call: start it afresh
      c->reinit = 0; if (!c->stack) c->stack = malloc(CO_STACK);   // first use: build the context once; co_entry loops, a finished call leaves it parked
      gw_ctx_make(&c->ctx, c->stack, CO_STACK, co_entry);
    }
    c->used = 1; c->done = 0; c->waiting = 0; c->s = s; c->esp = esp;
    co_resume(c); return;
  }
  u32 save_esp = g_esp; int save_j = g_shim_jumped;
  g_esp = esp; g_shim_jumped = 0; g_edx_set = 0;
  u32 ret = shim_call(s);
  finish_thunk(s, esp, ret, g_shim_jumped, g_edx_set, g_ret_edx);
  g_esp = save_esp; g_shim_jumped = save_j;
}
// GW_SHIMSEQ=<file> (AOT stage 3): every shim call as {thunk index, return address, arg0, arg1} (16 bytes), to find the
// first point where two hosts (unicorn vs AOT) diverge (tools/shimseq_diff.py)
// GW_SHIMSEQ_FROM=<n>: from the n-th call on, records are 48 bytes: the 4 words above, then EAX ECX EDX EBX ESP EBP ESI EDI
#include <execinfo.h>
static FILE *shimseq; static int shimseq_on = -1; static unsigned long shimseq_n, shimseq_from = ~0ul;
static inline void shimseq_rec(u32 eip, u32 esp) {
  if (shimseq_on < 0) { const char *e = getenv("GW_SHIMSEQ"); shimseq_on = e && *e; if (shimseq_on) shimseq = fopen(e, "wb");
    if (getenv("GW_SHIMSEQ_FROM")) shimseq_from = strtoul(getenv("GW_SHIMSEQ_FROM"), NULL, 10); }
  if (!shimseq_on) return; u32 r[12] = {(eip - THUNK_BASE) / 8, r32(esp), r32(esp + 4), r32(esp + 8)};
  { static unsigned long blo = 1, bhi = 0; static int bi; if (!bi) { bi = 1; const char *b = getenv("GW_SHIMSEQ_BT"); if (b) sscanf(b, "%lu,%lu", &blo, &bhi); }
    if (shimseq_n >= blo && shimseq_n <= bhi) { gw_log("shimseq %lu: %s ra=%s esp=%08x; host stack:", shimseq_n, thunks[(eip - THUNK_BASE) / 8].name, addr_sym(r32(esp)), esp);
      void *bt[40]; int n = backtrace(bt, 40); fflush(LOG); backtrace_symbols_fd(bt, n, fileno(LOG)); } }
  if (shimseq_n++ < shimseq_from) { fwrite(r, 4, 4, shimseq); return; }
  static const int ids[8] = {UC_X86_REG_EAX, UC_X86_REG_ECX, UC_X86_REG_EDX, UC_X86_REG_EBX, UC_X86_REG_ESP, UC_X86_REG_EBP, UC_X86_REG_ESI, UC_X86_REG_EDI};
  for (int i = 0; i < 8; i++) uc_reg_read(uc, ids[i], &r[4 + i]); fwrite(r, 4, 12, shimseq); }
static void hook_sysenter(uc_engine *u, void *ud) {
  (void)u; (void)ud;
  u32 eip = rd(UC_X86_REG_EIP), esp = rd(UC_X86_REG_ESP), idx = (eip - THUNK_BASE) / 8;
  if (eip < THUNK_BASE || idx >= (u32)nthunks) gw_fatal("sysenter outside thunks at %08x", eip);
  Shim *s = thunks[idx].s; s->calls++; shimseq_rec(eip, esp);
  if (!s->seen) { s->seen = 1; if (OBS) { fprintf(OBS, "%s\t%s\n", s->dll, s->name); fflush(OBS); } }
  if (g_trace) gw_log("-> %s!%s(%08x,%08x,%08x,%08x) from %s", s->dll, s->name, r32(esp + 4), r32(esp + 8), r32(esp + 12), r32(esp + 16), addr_sym(r32(esp)));
  u32 save_esp = g_esp; int save_j = g_shim_jumped, save_e = g_edx_set;
  g_esp = esp; g_shim_jumped = 0; g_edx_set = 0;
  u32 ret = shim_call(s);
  if (g_shim_jumped) gw_fatal("fast-thunk shim %s changed EIP; add it to the SLOW list", s->name);
  wr(UC_X86_REG_EAX, ret); if (g_edx_set) wr(UC_X86_REG_EDX, g_ret_edx);
  g_esp = save_esp; g_shim_jumped = save_j; g_edx_set = save_e;
}
// A UC_HOOK_CODE anywhere (tests only: GW_LOOKTRACE, GW_MSGWAIT, GW_CALLCOUNT, GW_SCALEDIFF, GW_AOTREC, GW_PICKLOG) makes unicorn leave EIP
// alone when it is stopped at the start of a block (cpu-exec.c), so a stop from another thread repeats or skips guest code (26 Dec 2026:
// "unhandled guest exception e06d7363" at a start; before that AudioSys at frame 1). With such a hook the stop is made at the next shim call.
extern void gw_uc_async_stop(uc_engine *uc); static volatile int g_code_hooks, g_stop_due;
uc_err gw_code_hook(void *f, u32 a) { uc_hook h; if (!g_code_hooks) { g_code_hooks = 1; gw_log("code hooks on: outside stops wait for the next shim call"); } return uc_hook_add(uc, &h, UC_HOOK_CODE, f, NULL, a, a); }
void gw_stop_soon(void) { if (g_code_hooks) g_stop_due = 1; else gw_uc_async_stop(uc); }   // from the watchdog or the profiler thread
static void hook_intr(uc_engine *u, u32 intno, void *ud) {
  (void)u; (void)ud;
  if (intno == 0x2e) { on_thunk(); if (g_stop_due) { g_stop_due = 0; gw_uc_async_stop(uc); } return; }
  if (intno == 3) { gw_log("int3 at %s (ignored)", addr_sym(rd(UC_X86_REG_EIP))); return; }
  gw_fatal("CPU exception/interrupt %u at %s", intno, addr_sym(rd(UC_X86_REG_EIP)));
}
static bool hook_badmem(uc_engine *u, uc_mem_type type, uint64_t addr, int size, int64_t value, void *ud) {
  (void)u; (void)ud;
  if (type == UC_MEM_FETCH_PROT && addr >= ARENA_LO && addr < ARENA_HI) {   // guest code outside a PE code section (ATL thunks, VirtualAlloc'd code)
    u32 pg = (u32)addr & ~0xfffu; gw_log("exec fault at %08x -> page made RWX", (u32)addr);
    uc_err pe = uc_mem_protect(u, pg, 0x2000, UC_PROT_ALL); if (pe == UC_ERR_OK) return true;
    gw_log("uc_mem_protect failed: %s", uc_strerror(pe));
  }
  gw_log("BAD MEMORY type=%d addr=%08llx size=%d value=%llx", type, (unsigned long long)addr, size, (long long)value);
  dump_regs();
  return false;
}
static bool hook_badins(uc_engine *u, void *ud) {
  (void)u; (void)ud; u32 eip = rd(UC_X86_REG_EIP);
  gw_log("INVALID INSN at %s: %02x %02x %02x %02x", addr_sym(eip), r8(eip), r8(eip + 1), r8(eip + 2), r8(eip + 3));
  dump_regs(); return false;
}

static int nan_hits;
static void hook_nanw(uc_engine *u, uc_mem_type type, uint64_t addr, int size, int64_t value, void *ud) {
  (void)u; (void)type; (void)ud;
  if (size == 4) { u32 v = (u32)value; if ((v & 0x7FFFFFFFu) == 0x7FC00000u && nan_hits < 6) { nan_hits++;
    gw_log("NaN/Inf store %08x to %08llx at %s", v, (unsigned long long)addr, addr_sym(rd(UC_X86_REG_EIP))); dump_regs(); } }
}
void watch_nan(u32 lo, u32 hi) { static int on; if (on && lo != 1) return; on = 1; if (lo == 1) { const char *e = getenv("GW_NANWATCH"); if (!e) return; lo = strtoul(e, NULL, 16); hi = lo + 0x1000; } uc_hook h; uc_hook_add(uc, &h, UC_HOOK_MEM_WRITE, hook_nanw, NULL, lo, hi); gw_log("watching NaN stores in %08x-%08x", lo, hi); }

// ---------------- guest calls ----------------
static int in_emu;
static u32 gcall_v(u32 fn, int has_this, u32 ecx, int n, va_list ap) {
  u32 args[16]; for (int i = 0; i < n; i++) args[i] = va_arg(ap, u32);
  Co *c = co_cur;
  u32 cur_esp = rd(UC_X86_REG_ESP);
  if (c) {
    for (int i = 0; i < 10; i++) c->saved[i] = rd(REGIDS[i]);
    u32 sp = ((c->esp < cur_esp ? c->esp : cur_esp) - 0x100) & ~15u;
    for (int i = n - 1; i >= 0; i--) { sp -= 4; w32(sp, args[i]); }
    sp -= 4; w32(sp, CO_TRAP(c - cos)); c->trap_sp = sp; c->tid = thread_cur_tid();
    wr(UC_X86_REG_ESP, sp); if (has_this) wr(UC_X86_REG_ECX, ecx); wr(UC_X86_REG_EIP, fn);
    u32 sg = g_esp; int sj = g_shim_jumped, se = g_edx_set; u32 sx = g_ret_edx;
    c->waiting = 1;
    gw_ctx_swap(&c->ctx, &main_ctx);            // run the guest; resumed when it returns to CO_TRAP
    g_esp = sg; g_shim_jumped = sj; g_edx_set = se; g_ret_edx = sx;
    return c->gret;
  }
  if (in_emu) gw_fatal("gcall(%s) from a non-coroutine shim; add it to the CO list", addr_sym(fn));
  u32 save[10]; for (int i = 0; i < 10; i++) save[i] = rd(REGIDS[i]);
  u32 sp = (cur_esp - 0x80) & ~15u;
  for (int i = n - 1; i >= 0; i--) { sp -= 4; w32(sp, args[i]); }
  sp -= 4; w32(sp, MAGIC_RET);
  wr(UC_X86_REG_ESP, sp); if (has_this) wr(UC_X86_REG_ECX, ecx);
  in_emu = 1; uc_err e = uc_emu_start(uc, fn, MAGIC_RET, 0, 0); in_emu = 0;
  if (e != UC_ERR_OK) gw_fatal("guest call %s failed: %s", addr_sym(fn), uc_strerror(e));
  u32 eip = rd(UC_X86_REG_EIP);
  if (eip != MAGIC_RET) gw_fatal("guest call %s stopped at %s", addr_sym(fn), addr_sym(eip));
  u32 r = rd(UC_X86_REG_EAX);
  for (int i = 0; i < 10; i++) wr(REGIDS[i], save[i]);
  return r;
}
u32 gcall(u32 fn, int n, ...) { va_list ap; va_start(ap, n); u32 r = gcall_v(fn, 0, 0, n, ap); va_end(ap); return r; }
u32 gcall_this(u32 fn, u32 ecx, int n, ...) { va_list ap; va_start(ap, n); u32 r = gcall_v(fn, 1, ecx, n, ap); va_end(ap); return r; }

// ---------------- heap (guest memory) ----------------
// Blocks: [u32 size][u32 magic] then payload (8-aligned). Size classes of 16 up to 64 KiB, larger by page.
#define HMAGIC 0x48ea9c01u
#define NCLS 4096
static u32 heap_brk = HEAP_LO, freelist[NCLS];
typedef struct Big { u32 p, size; struct Big *next; } Big;
static Big *bigfree; static uint64_t heap_live, big_idle;   // bytes in use by the guest, bytes of large freed blocks (reused only for the same size)
static u32 heap_over;   // bytes taken from the page area after the heap's own range was full
static u32 heap_more(u32 total) {
  // Freed blocks are reused only at their own size, so every new map adds to the range's top. Until 0.8.9 its end (672 MB) closed the
  // game without a word; now the heap goes on in the page area, in 4 MB pieces (fresh pages there are zero too). GW_HEAPMAX=MB: test.
  static u32 hi, at, end; if (!hi) { const char *e = getenv("GW_HEAPMAX"); int mb = e ? atoi(e) : 0; hi = mb > 0 && mb < 672 ? HEAP_LO + ((u32)mb << 20) : HEAP_HI; }
  if (heap_brk + total <= hi) { u32 p = heap_brk; heap_brk += total; return p; }
  u32 vm_alloc(u32 size, u32 align);
  if (!heap_over) gw_log("guest heap: its %u MB are used, going on in the page area", (hi - HEAP_LO) >> 20);
  if (total > 65536) { heap_over += total; return vm_alloc(total, 4096); }
  if (end - at < total) { at = vm_alloc(4u << 20, 4096); end = at + (4u << 20); heap_over += 4u << 20; }
  u32 p = at; at += total; return p;
}
// GW_PTRWATCH=hex address of a game pointer (test only): logs every free and every new owner of the block it points at, and each
// change of the pointer itself, with the game's return addresses found on the stack.
static u32 pw_at; static int pw_on = -1;
static void ptrwatch(const char *what, u32 p) {
  static u32 last; if (pw_on < 0) { const char *e = getenv("GW_PTRWATCH"); pw_at = e ? strtoul(e, NULL, 16) : 0; pw_on = pw_at != 0; } if (!pw_on) return;
  u32 t = r32(pw_at); int moved = t != last; if (!moved && (!t || p != t)) return;
  char b[400]; int n = 0; b[0] = 0; u32 sp = rd(UC_X86_REG_ESP);
  for (int i = 0; i < 160 && n < 370; i++) { u32 v = r32(sp + 4 * i); if (v >= 0x401000 && v < 0x91d000) n += snprintf(b + n, sizeof b - n, " %x", v); }
  if (moved) { gw_log("ptrwatch: [%08x] %08x -> %08x, seen at %s %08x;%s", pw_at, last, t, what, p, b); last = t; }
  else gw_log("ptrwatch: %s of the watched block %08x (size %u);%s", what, p, r32(p - 8), b);
}
static u32 heap_alloc1(u32 size, int zero);
u32 heap_alloc(u32 size, int zero) { u32 p = heap_alloc1(size, zero); if (pw_on) ptrwatch("alloc", p); return p; }
static u32 heap_alloc1(u32 size, int zero) {
  if (size == 0) size = 1;
  u32 p;
  if (size <= 65536 - 16) {
    u32 c = (size + 15) / 16; u32 rs = c * 16;
    if (freelist[c]) { p = freelist[c]; freelist[c] = r32(p); }
    else p = heap_more(rs + 8) + 8;
    w32(p - 8, rs); w32(p - 4, HMAGIC); heap_live += rs + 8;
    if (zero) memset(M + p, 0, rs);
    return p;
  }
  u32 rs = (size + 8 + 4095) & ~4095u; heap_live += rs;
  for (Big **b = &bigfree; *b; b = &(*b)->next) if ((*b)->size == rs) {
    Big *x = *b; *b = x->next; p = x->p; free(x); big_idle -= rs; w32(p - 8, rs - 8); w32(p - 4, HMAGIC);
    if (zero) memset(M + p, 0, rs - 8); return p; }
  p = heap_more(rs) + 8; w32(p - 8, rs - 8); w32(p - 4, HMAGIC);
  return p;  // fresh pages are zero
}
u32 heap_size(u32 p) { if (!p || r32(p - 4) != HMAGIC) return 0; return r32(p - 8); }
void heap_free(u32 p) {
  if (!p) return;
  if (r32(p - 4) != HMAGIC) { gw_log("heap_free: bad block %08x", p); return; }
  if (pw_on) ptrwatch("free", p);
  u32 rs = r32(p - 8); w32(p - 4, 0); heap_live -= rs + 8;
  if (rs <= 65536 - 16) { u32 c = rs / 16; w32(p, freelist[c]); freelist[c] = p; }
  else { Big *b = malloc(sizeof *b); b->p = p; b->size = rs + 8; big_idle += rs + 8; b->next = bigfree; bigfree = b; }
}
u32 heap_realloc(u32 p, u32 size, int zero) {
  if (!p) return heap_alloc(size, zero);
  u32 old = heap_size(p); if (size <= old && size + 64 > old / 2) return p;
  u32 n = heap_alloc(size, zero); memcpy(M + n, M + p, old < size ? old : size);
  if (zero && size > old) memset(M + n + old, 0, size - old);
  heap_free(p); return n;
}
// Guest page allocator for VirtualAlloc, D3D9 surfaces/buffers, file views and thread stacks. Until 14 Dec 2026 it
// only bumped and nothing was given back: about 40 map changes used up the 768 MB (AOT stage 8 soak, "guest VM space
// exhausted" at frame 13,100). Freed ranges now go to a sorted, merged free list that vm_alloc searches first
// (first fit with alignment); their host pages are replaced by fresh zero pages, so reused memory reads as zero, as
// VirtualAlloc's does, and RSS drops. GW_VMFREE=0 turns the reuse off (old behaviour).
static u32 vm_brk = VM_LO;
u32 vm_alloc_raw(u32 size, u32 align);
typedef struct VmFree { u32 p, size; struct VmFree *next; } VmFree;
static VmFree *vm_freel; static uint64_t vm_freed_bytes, vm_reused_bytes; static int vm_reuse = -1;
// GW_VMTRACK=1: live guest VM bytes per host caller, logged at every 64 MB of growth and on exhaustion (debug aid).
#include <dlfcn.h>
typedef struct { void *ra; uint64_t live; u32 n; } VmCaller;
static VmCaller vm_callers[64]; static int vm_ncallers, vm_track = -1; static u32 *vm_owner_p, *vm_owner_sz; static u8 *vm_owner_c; static int vm_nowner, vm_capowner;
static void vm_track_add(u32 p, u32 sz, void *ra) {
  int c = 0; while (c < vm_ncallers && vm_callers[c].ra != ra) c++;
  if (c == vm_ncallers) { if (c == 64) c = 63; else vm_ncallers++; vm_callers[c].ra = ra; }
  vm_callers[c].live += sz; vm_callers[c].n++;
  if (vm_nowner == vm_capowner) { vm_capowner = vm_capowner ? vm_capowner * 2 : 4096; vm_owner_p = realloc(vm_owner_p, 4 * vm_capowner); vm_owner_sz = realloc(vm_owner_sz, 4 * vm_capowner); vm_owner_c = realloc(vm_owner_c, vm_capowner); }
  vm_owner_p[vm_nowner] = p; vm_owner_sz[vm_nowner] = sz; vm_owner_c[vm_nowner] = c; vm_nowner++; }
static void vm_track_del(u32 p) {
  for (int i = vm_nowner - 1; i >= 0; i--) if (vm_owner_p[i] == p) { VmCaller *c = &vm_callers[vm_owner_c[i]]; c->live -= vm_owner_sz[i]; c->n--;
    vm_nowner--; vm_owner_p[i] = vm_owner_p[vm_nowner]; vm_owner_sz[i] = vm_owner_sz[vm_nowner]; vm_owner_c[i] = vm_owner_c[vm_nowner]; return; } }
static void vm_track_log(const char *why) {
  gw_log("guest VM live by caller (%s):", why);
  for (int i = 0; i < vm_ncallers; i++) if (vm_callers[i].live >= (1u << 20)) { Dl_info di; const char *nm = dladdr(vm_callers[i].ra, &di) && di.dli_sname ? di.dli_sname : "?";
    gw_log("  %-40s %6u MB in %u blocks", nm, (u32)(vm_callers[i].live >> 20), vm_callers[i].n); } }
u32 vm_alloc(u32 size, u32 align) {
  if (vm_track < 0) { const char *e = getenv("GW_VMTRACK"); vm_track = e && atoi(e); }
  if (vm_track) { u32 p = vm_alloc_raw(size, align); vm_track_add(p, (size + 0xfff) & ~0xfffu, __builtin_return_address(0));
    static u32 mark; if (vm_brk - VM_LO >= mark + (64u << 20)) { mark = vm_brk - VM_LO; vm_track_log("growth"); } return p; }
  return vm_alloc_raw(size, align);
}
u32 vm_alloc_raw(u32 size, u32 align) {
  if (!align) align = 0x10000;
  u32 sz = (size + 0xfff) & ~0xfffu;
  for (VmFree **pp = &vm_freel; *pp; pp = &(*pp)->next) { VmFree *f = *pp;
    u32 p = (f->p + align - 1) & ~(align - 1); if (p < f->p || p + sz > f->p + f->size || p + sz < p) continue;
    u32 head = p - f->p, tail = f->p + f->size - (p + sz);
    if (head && tail) { VmFree *t = malloc(sizeof *t); t->p = p + sz; t->size = tail; t->next = f->next; f->size = head; f->next = t; }
    else if (head) f->size = head;
    else if (tail) { f->p = p + sz; f->size = tail; }
    else { *pp = f->next; free(f); }
    vm_reused_bytes += sz; return p; }
  u32 p = (vm_brk + align - 1) & ~(align - 1); vm_brk = p + sz;
  if (vm_brk > VM_HI && vm_track > 0) vm_track_log("exhausted");
  if (vm_brk > VM_HI) gw_fatal("guest VM space exhausted (%u MB reused, %u MB freed so far)", (u32)(vm_reused_bytes >> 20), (u32)(vm_freed_bytes >> 20));
  return p;
}
void vm_free(u32 p, u32 size) {
  if (vm_reuse < 0) { const char *e = getenv("GW_VMFREE"); vm_reuse = e ? atoi(e) : 1; }
  if (!vm_reuse || !p || p < VM_LO || p >= VM_HI || (p & 0xfff)) return;
  if (vm_track > 0) vm_track_del(p);
  u32 sz = (size + 0xfff) & ~0xfffu; if (!sz || p + sz > vm_brk) return;
  // Host pages are 16 KB on Apple Silicon, guest ranges 4 KB aligned: remap only the whole host pages inside the range
  // (zero pages, RSS back to the system) and memset the edges, never a neighbour's page.
  { uintptr_t hp = (uintptr_t)sysconf(_SC_PAGESIZE), lo = ((uintptr_t)(M + p) + hp - 1) & ~(hp - 1), hi = ((uintptr_t)(M + p) + sz) & ~(hp - 1);
    if (hi > lo) { if (vm_reuse != 3) { memset(M + p, 0, (u8 *)lo - (M + p)); memset((u8 *)hi, 0, (M + p + sz) - (u8 *)hi); }
      mmap((void *)lo, hi - lo, vm_reuse == 3 ? PROT_NONE : PROT_READ | PROT_WRITE, MAP_FIXED | MAP_PRIVATE | MAP_ANON, -1, 0); }
    else if (vm_reuse != 3) memset(M + p, 0, sz); }
  vm_freed_bytes += sz; if (getenv("GW_D3DFREE_LOG")) gw_log("vm_free %08x+%x", p, sz);
  if (vm_reuse >= 2) return;   // test aids: GW_VMFREE=2 zeroes the pages, =3 makes them unreadable (a later use faults); neither reuses the range
  VmFree **pp = &vm_freel; while (*pp && (*pp)->p < p) pp = &(*pp)->next;
  VmFree *n = malloc(sizeof *n); n->p = p; n->size = sz; n->next = *pp; *pp = n;
  if (n->next && n->p + n->size == n->next->p) { VmFree *x = n->next; n->size += x->size; n->next = x->next; free(x); }
  for (VmFree *q = vm_freel; q && q != n; q = q->next) if (q->next == n && q->p + q->size == n->p) { q->size += n->size; q->next = n->next; free(n); break; }
}
void heap_stats(u32 *used_kb, u32 *live_kb, u32 *big_idle_kb) { *used_kb = (heap_brk - HEAP_LO + heap_over) >> 10; *live_kb = (u32)(heap_live >> 10); *big_idle_kb = (u32)(big_idle >> 10); }
// The guest memory that has really been handed out, low to high: 0 = the heap, then the page area without its free ranges.
// A search must stay inside it: on macOS only reading a page never used before already makes it count as memory in use.
int guest_used_range(int i, u32 *lo, u32 *hi) {
  if (!i) { *lo = HEAP_LO; *hi = heap_brk; return 1; }
  u32 at = VM_LO; VmFree *f = vm_freel; while (--i) { if (!f) return 0; at = f->p + f->size; f = f->next; }
  *lo = at; *hi = f ? f->p : vm_brk; return at < vm_brk || f; }
void vm_stats(u32 *used_mb, u32 *free_mb) { uint64_t f = 0; for (VmFree *q = vm_freel; q; q = q->next) f += q->size; *used_mb = (vm_brk - VM_LO) >> 20; *free_mb = (u32)(f >> 20); }
u32 gstrdup(const char *s) { size_t n = strlen(s) + 1; u32 p = heap_alloc(n, 0); memcpy(M + p, s, n); return p; }
u32 gwstrdup(const char *s) { size_t n = strlen(s) + 1; u32 p = heap_alloc(2 * n, 0); u2w(s, p, n); return p; }

// ---------------- strings ----------------
size_t gw_wcslen(u32 a) { size_t n = 0; while (r16(a + 2 * n)) n++; return n; }
static const char *cpname(int cp) {
  switch (cp) { case 0: case 1: case 3: case 1252: return "CP1252"; case 65001: return "UTF-8"; case 936: return "GBK";
    case 950: return "BIG5"; case 949: return "CP949"; case 932: return "SHIFT_JIS"; case 437: return "CP437"; default: return "CP1252"; }
}
int mb2wc(int cp, const u8 *src, int srclen, u16 *dst, int dstlen) {
  if (srclen < 0) srclen = strlen((const char *)src) + 1;
  iconv_t ic = iconv_open("UTF-16LE", cpname(cp));
  size_t outcap = (size_t)srclen * 4 + 4; char *out = malloc(outcap), *op = out; size_t ol = outcap;
  char *ip = (char *)src; size_t il = srclen;
  while (il > 0) {
    if (iconv(ic, &ip, &il, &op, &ol) == (size_t)-1) { if (il) { ip++; il--; *op++ = '?'; *op++ = 0; ol -= 2; } else break; }
  }
  iconv_close(ic);
  int n = (int)((op - out) / 2);
  if (dst && dstlen) { if (n > dstlen) n = 0; else memcpy(dst, out, n * 2); }
  free(out); return n;
}
int wc2mb(int cp, const u16 *src, int srclen, u8 *dst, int dstlen) {
  if (srclen < 0) { srclen = 0; while (src[srclen]) srclen++; srclen++; }
  iconv_t ic = iconv_open(cpname(cp), "UTF-16LE");
  size_t outcap = (size_t)srclen * 4 + 4; char *out = malloc(outcap), *op = out; size_t ol = outcap;
  char *ip = (char *)src; size_t il = (size_t)srclen * 2;
  while (il > 0) {
    if (iconv(ic, &ip, &il, &op, &ol) == (size_t)-1) { if (il >= 2) { ip += 2; il -= 2; *op++ = '?'; ol--; } else break; }
  }
  iconv_close(ic);
  int n = (int)(op - out);
  if (dst && dstlen) { if (n > dstlen) n = 0; else memcpy(dst, out, n); }
  free(out); return n;
}
char *g_w2u(u32 a) {
  if (!a) return NULL;
  int n = (int)gw_wcslen(a) + 1; u16 *tmp = malloc(n * 2); memcpy(tmp, M + a, n * 2);
  char *out = malloc(n * 4 + 1); int k = wc2mb(65001, tmp, n, (u8 *)out, n * 4 + 1); out[k > 0 ? k - 1 : 0] = 0; free(tmp); return out;
}
char *g_a2u(u32 a) {
  if (!a) return NULL;
  const char *s = (const char *)(M + a); int n = strlen(s) + 1;
  u16 *w = malloc(n * 2 + 2); int k = mb2wc(1252, (const u8 *)s, n, w, n);
  char *out = malloc(n * 4 + 1); int m = wc2mb(65001, w, k, (u8 *)out, n * 4 + 1); out[m > 0 ? m - 1 : 0] = 0; free(w); return out;
}
int u2w(const char *s, u32 dst, int dstchars) {
  int n = strlen(s) + 1; u16 *w = malloc(n * 2 + 2); int k = mb2wc(65001, (const u8 *)s, n, w, n);
  if (k > dstchars) { k = dstchars; if (k) w[k - 1] = 0; }
  memcpy(M + dst, w, k * 2); free(w); return k;
}

// ---------------- handles ----------------
#define MAXH 4096
static Handle htab[MAXH];
u32 h_new(int type) {
  for (int i = 1; i < MAXH; i++) if (htab[i].type == H_FREE) { memset(&htab[i], 0, sizeof htab[i]); htab[i].type = type; htab[i].fd = -1; return 0x1000 + 4 * i; }
  gw_fatal("out of handles");
  return 0;
}
Handle *h_get(u32 h) {
  if (h < 0x1000 || h >= 0x1000 + 4 * MAXH || (h & 3)) return NULL;
  Handle *x = &htab[(h - 0x1000) / 4]; return x->type == H_FREE ? NULL : x;
}
void h_close(u32 h) { Handle *x = h_get(h); if (!x) return; if (x->fd >= 0 && (x->type == H_FILE || x->type == H_MAPPING)) close(x->fd); free(x->path); x->type = H_FREE; }

// ---------------- paths ----------------
static int exists(const char *p) { struct stat st; return stat(p, &st) == 0; }
static void mkdirs_for(const char *path) {
  char tmp[2048]; snprintf(tmp, sizeof tmp, "%s", path);
  for (char *q = tmp + 1; *q; q++) if (*q == '/') { *q = 0; mkdir(tmp, 0755); *q = '/'; }
}
// Case-insensitive path lookup (iOS phase 2, 9 Dec 2026): the game asks for e.g. ./Localization/EN_US/UI/base/base.lua
// while the folder is en_us/UI/Base. The Mac's file system ignores case, iOS (and Linux) do not. Only used when the exact
// path is missing; directory listings are cached (the client folders do not change while the game runs, except files
// the game itself creates, which are found by the exact path first).
#include <dirent.h>
#include <pthread.h>
typedef struct DirC { char *dir; char **names; int n; struct DirC *next; } DirC;
static GW_KEEP DirC *dirc[1024]; static GW_KEEP pthread_mutex_t dirc_mu = PTHREAD_MUTEX_INITIALIZER;
static unsigned str_hash(const char *s) { unsigned h = 2166136261u; for (; *s; s++) h = (h ^ (u8)*s) * 16777619u; return h; }
static DirC *dir_list(const char *dir) {
  unsigned h = str_hash(dir) & 1023;
  for (DirC *d = dirc[h]; d; d = d->next) if (!strcmp(d->dir, dir)) return d;
  DirC *d = calloc(1, sizeof *d); d->dir = strdup(dir);
  DIR *dp = opendir(dir);
  if (dp) { struct dirent *e; int cap = 0;
    while ((e = readdir(dp))) { if (d->n == cap) { cap = cap ? cap * 2 : 16; d->names = realloc(d->names, cap * sizeof *d->names); } d->names[d->n++] = strdup(e->d_name); }
    closedir(dp); }
  d->next = dirc[h]; dirc[h] = d; return d;
}
// a pack was installed into the data root (iOS): cached listings, including "no such folder", are out of date
void map_path_flush_cache(void) {
  pthread_mutex_lock(&dirc_mu);
  for (int h = 0; h < 1024; h++) { DirC *d = dirc[h]; dirc[h] = NULL;
    while (d) { DirC *n = d->next; for (int i = 0; i < d->n; i++) free(d->names[i]); free(d->names); free(d->dir); free(d); d = n; } }
  pthread_mutex_unlock(&dirc_mu);
}
// base + "/" + rel resolved component by component ignoring case; 1 = found (out = the real path)
static int ci_resolve(const char *base, const char *rel, char *out, size_t outsz) {
  char cur[4200]; snprintf(cur, sizeof cur, "%s", base);
  const char *p = rel; int ok = 1;
  pthread_mutex_lock(&dirc_mu);
  while (*p) {
    const char *e = strchr(p, '/'); size_t n = e ? (size_t)(e - p) : strlen(p);
    char comp[1024]; if (n >= sizeof comp) { ok = 0; break; } memcpy(comp, p, n); comp[n] = 0;
    DirC *d = dir_list(cur); const char *hit = NULL;
    for (int i = 0; i < d->n; i++) if (!strcmp(d->names[i], comp)) { hit = d->names[i]; break; }
    if (!hit) for (int i = 0; i < d->n; i++) if (!strcasecmp(d->names[i], comp)) { hit = d->names[i]; break; }
    if (!hit) { ok = 0; break; }
    size_t L = strlen(cur); snprintf(cur + L, sizeof cur - L, "/%s", hit);
    p += n; if (*p == '/') p++;
  }
  pthread_mutex_unlock(&dirc_mu);
  if (ok) snprintf(out, outsz, "%s", cur);
  return ok;
}
// iOS (route A, App Store 2.5.2): the client is in the app bundle (g_client_dir, read-only); downloaded data packs and
// update files go to a second root, GW_DATA_DIR (Library/Application Support). Code - program files, Lua scripts, the
// UI's XML and UI-set exe-bytes patches - is never read from the data root (downloads); it comes from the bundle, its UI
// sets, or the run folder (files the game itself writes, such as UI/XML/senceMap.lua). Without GW_DATA_DIR (Mac,
// Linux) nothing changes.
char g_data_dir[1024];
GW_KEEP int (*gw_fetch_missing)(const char *rel);   // iOS: download the data pack holding rel; 1 = installed, look again
char g_current_map[64];   // iOS: the map the game last loaded (Map/<name>.hmp), for the packs' neighbour prefetch
// while the game thread waits for a pack, the host keeps the game connection alive (net.c, the client's own Ping)
static int gw_fetch_missing_ka(const char *rel) { int r = gw_fetch_missing(rel); net_keepalive(0); return r; }
int map_path_is_code(const char *rel) {
  const char *b = strrchr(rel, '/'); b = b ? b + 1 : rel; const char *x = strrchr(b, '.');
  if (!strcasecmp(b, "exe-bytes.txt")) return 1;
  if (!x) return 0;
  if (!strcasecmp(x, ".exe") || !strcasecmp(x, ".dll") || !strcasecmp(x, ".lua")) return 1;
  if (!strcasecmp(x, ".xml")) { char low[2048]; size_t i = 0; for (; rel[i] && i < sizeof low - 1; i++) low[i] = tolower((u8)rel[i]); low[i] = 0;
    if (strstr(low, "/ui/") || !strncmp(low, "ui/", 3)) return 1; }
  return 0;
}
char *map_path(const char *gp, int forwrite) {
  char rel[2048]; size_t j = 0;
  const char *s = gp;
  if ((s[0] && s[1] == ':' && (s[2] == '\\' || s[2] == '/'))) {   // C:\GodsWar\... -> relative
    s += 3; const char *k = strchr(s, '\\'); const char *k2 = strchr(s, '/');
    if (k2 && (!k || k2 < k)) k = k2;
    if (!strncasecmp(s, "GodsWar", 7) && k) s = k + 1;
  }
  for (; *s && j < sizeof rel - 1; s++) rel[j++] = (*s == '\\') ? '/' : *s;
  rel[j] = 0;
  char *r = rel; while (r[0] == '.' && r[1] == '/') r += 2; while (*r == '/') r++;
  // collapse "//" and "/./"
  char clean[2048]; size_t c = 0;
  for (size_t i = 0; r[i] && c < sizeof clean - 1; i++) {
    if (r[i] == '/' && c && clean[c - 1] == '/') continue;
    if (r[i] == '.' && r[i + 1] == '/' && (c == 0 || clean[c - 1] == '/')) { i++; continue; }
    clean[c++] = r[i];
  }
  clean[c] = 0;
  char *out = malloc(4200);
  snprintf(out, 4200, "%s/%s", g_run_dir, clean);
  if (forwrite) { mkdirs_for(out); return out; }
  int dd = g_data_dir[0] != 0, code = dd && map_path_is_code(clean);
  if (dd && c > 8 && !strncasecmp(clean, "Map/", 4) && !strcasecmp(clean + c - 4, ".hmp") && !strchr(clean + 4, '/')) {
    char m[64]; snprintf(m, sizeof m, "%.*s", (int)(c - 8), clean + 4); memcpy(g_current_map, m, sizeof m); }   // iOS prefetch hint
  if (exists(out)) return out;   // the run folder: files the game wrote itself (e.g. UI/XML/senceMap.lua), never downloads
  // GW_UI_OVERLAY (2026-11-21, console n01 "Compact layout"): a layout set such as Client/UIScale/1280x960 whose
  // files replace the client's same-named files for reading, so the client folder (and gwupdate's hashes) stay stock
  { static const char *ov = (const char *)-1; if (ov == (const char *)-1) ov = getenv("GW_UI_OVERLAY");
    if (ov && *ov) { snprintf(out, 4200, "%s/%s", ov, clean); if (exists(out)) return out; } }
  if (dd && !code) { snprintf(out, 4200, "%s/%s", g_data_dir, clean); if (exists(out)) return out; }
  snprintf(out, 4200, "%s/%s", g_client_dir, clean);
  if (exists(out)) return out;
  { char tmp[4200];   // not found by its exact name: try ignoring case (run folder, overlay, data, client), as Windows would
    static const char *ov2 = (const char *)-1; if (ov2 == (const char *)-1) ov2 = getenv("GW_UI_OVERLAY");
    if (ci_resolve(g_run_dir, clean, tmp, sizeof tmp) || (ov2 && *ov2 && ci_resolve(ov2, clean, tmp, sizeof tmp)) ||
        (dd && !code && ci_resolve(g_data_dir, clean, tmp, sizeof tmp)) ||
        ci_resolve(g_client_dir, clean, tmp, sizeof tmp)) { snprintf(out, 4200, "%s", tmp); return out; } }
  // in neither root: a file of a data pack not downloaded yet? (the hook knows the pack index; a file in no pack
  // returns 0 at once, without the network). It blocks only this thread; no host lock is held here.
  if (dd && !code && gw_fetch_missing && (net_keepalive(1), gw_fetch_missing_ka(clean))) {
    map_path_flush_cache(); char tmp[4200];
    snprintf(out, 4200, "%s/%s", g_data_dir, clean); if (exists(out)) return out;
    if (ci_resolve(g_data_dir, clean, tmp, sizeof tmp)) { snprintf(out, 4200, "%s", tmp); return out; }
  }
  snprintf(out, 4200, "%s/%s", g_client_dir, clean);
  return out;
}

// ---------------- PE loader ----------------
static Module *mods;
static Module *init_order[32]; static int n_init;
Module *mod_find(const char *name) {
  const char *b = strrchr(name, '\\'); if (!b) b = strrchr(name, '/'); b = b ? b + 1 : name;
  for (Module *m = mods; m; m = m->next) {
    if (!strcasecmp(m->name, b)) return m;
    char t[80]; snprintf(t, sizeof t, "%s.dll", b); if (!strcasecmp(m->name, t)) return m;
  }
  return NULL;
}
Module *mod_by_base(u32 base) { for (Module *m = mods; m; m = m->next) if (m->base == base) return m; return NULL; }
const char *addr_sym(u32 a) {
  static char buf[8][96]; static int k; char *o = buf[k++ & 7];
  if (a >= THUNK_BASE && a < THUNK_BASE + THUNK_SIZE) {
    u32 i = (a - THUNK_BASE) / 8;
    if (a == MAGIC_RET) snprintf(o, 96, "<gcall-ret>"); else if (i < (u32)nthunks) snprintf(o, 96, "%s!%s", thunks[i].dll, thunks[i].name);
    else snprintf(o, 96, "thunk?%08x", a);
    return o;
  }
  for (Module *m = mods; m; m = m->next) if (m->guest && a >= m->base && a < m->base + m->size) {
    if (!strcasecmp(m->name, "Origin.exe")) snprintf(o, 96, "%08x", a); else snprintf(o, 96, "%s+%x", m->name, a - m->base);
    return o;
  }
  snprintf(o, 96, "%08x", a); return o;
}
static const char *GUEST_DLLS[] = {"Net.dll", "AudioSys.dll", "d3dx9_31.dll", "msvcr80.dll", "KMMonitor.dll", NULL};
static int is_guest_dll(const char *n, const char **canon) {
  if (!strcasecmp(n, "msvcrt.dll")) { *canon = "msvcr80.dll"; return 1; }
  for (int i = 0; GUEST_DLLS[i]; i++) if (!strcasecmp(n, GUEST_DLLS[i])) { *canon = GUEST_DLLS[i]; return 1; }
  return 0;
}
extern int d3dx_hosted(const char *dll); extern u32 d3dx_export(Module *m, const char *name);   // host/d3dx.c (GW_HOSTD3DX)
u32 pe_export(Module *m, const char *name) {
  if (d3dx_hosted(m->name)) { u32 a = d3dx_export(m, name); if (a) return a; }
  u32 b = m->base, pe = b + r32(b + 0x3c), opt = pe + 24;
  u32 erva = r32(opt + 96), esz = r32(opt + 100); if (!erva) return 0;
  u32 e = b + erva, base = r32(e + 16), nf = r32(e + 20), nn = r32(e + 24);
  u32 af = b + r32(e + 28), an = b + r32(e + 32), ao = b + r32(e + 36);
  i32 idx = -1;
  if (name[0] == '#') idx = atoi(name + 1) - base;
  else for (u32 i = 0; i < nn; i++) if (!strcmp((char *)M + b + r32(an + 4 * i), name)) { idx = r16(ao + 2 * i); break; }
  if (idx < 0 || (u32)idx >= nf) return 0;
  u32 rva = r32(af + 4 * idx);
  if (rva >= erva && rva < erva + esz) {   // forwarder "DLL.func"
    char fw[128]; snprintf(fw, sizeof fw, "%s", (char *)M + b + rva); char *dot = strchr(fw, '.'); *dot = 0;
    char dll[80]; snprintf(dll, sizeof dll, "%s.dll", fw);
    const char *canon; if (is_guest_dll(dll, &canon)) { Module *t = pe_load(canon); return t ? pe_export(t, dot + 1) : 0; }
    return thunk_import(dll, dot + 1);
  }
  return b + rva;
}
static u32 next_dll_base = 0x05000000;
Module *pe_load(const char *name) {
  Module *m = mod_find(name); if (m) return m;
  char path[2048]; snprintf(path, sizeof path, "%s/%s", g_client_dir, name);
  FILE *f = fopen(path, "rb"); if (!f) { gw_log("pe_load: cannot open %s", path); return NULL; }
  fseek(f, 0, SEEK_END); long fl = ftell(f); fseek(f, 0, SEEK_SET);
  u8 *d = malloc(fl); fread(d, 1, fl, f); fclose(f);
#ifdef GW_AOT_HOST
  { void aot_check_module_file(const char *, const u8 *, long); aot_check_module_file(name, d, fl); }
#endif
  u32 pe; memcpy(&pe, d + 0x3c, 4);
  u16 nsec, osz; memcpy(&nsec, d + pe + 6, 2); memcpy(&osz, d + pe + 20, 2);
  u32 opt = pe + 24, pref, isz, hsz, ep; memcpy(&ep, d + opt + 16, 4); memcpy(&pref, d + opt + 28, 4); memcpy(&isz, d + opt + 56, 4); memcpy(&hsz, d + opt + 60, 4);
  u32 base = pref;
  for (Module *o = mods; o; o = o->next) if (!(base + isz <= o->base || base >= o->base + o->size)) { base = 0; break; }
  if (base == 0) { base = next_dll_base; next_dll_base = (next_dll_base + isz + 0xFFFFF) & ~0xFFFFFu; }
  m = calloc(1, sizeof *m); snprintf(m->name, sizeof m->name, "%s", name); m->base = base; m->size = isz; m->guest = 1;
  m->entry = ep && d3dx_hosted(name) != 1 ? base + ep : 0; m->next = mods; mods = m;   // hosted d3dx: image kept for the layout, DllMain not run
  memcpy(M + base, d, hsz);
  for (int i = 0; i < nsec; i++) {
    u32 o = opt + osz + 40 * i, vs, va, rs, ro; memcpy(&vs, d + o + 8, 4); memcpy(&va, d + o + 12, 4); memcpy(&rs, d + o + 16, 4); memcpy(&ro, d + o + 20, 4);
    u32 vsa = (vs + 0xfff) & ~0xfffu; u32 n = (!vs || rs < vsa) ? rs : vsa; if (ro + n > (u32)fl) n = fl - ro;  // like Windows: raw bytes up to the page end (patched data lives past VirtualSize)
    memcpy(M + base + va, d + ro, n);
  }
  free(d);
  gw_log("loaded %s at %08x (pref %08x) size %x", name, base, pref, isz);
  if (base != pref) {   // relocations
    u32 rr = r32(base + r32(base + 0x3c) + 24 + 96 + 5 * 8), rsz = r32(base + r32(base + 0x3c) + 24 + 96 + 5 * 8 + 4);
    i32 delta = (i32)(base - pref); u32 p = base + rr, end = p + rsz;
    if (!rr) gw_fatal("%s needs relocation but has none", name);
    while (p < end) {
      u32 page = r32(p), bs = r32(p + 4); if (!bs) break;
      for (u32 k = 8; k < bs; k += 2) { u16 e = r16(p + k); if ((e >> 12) == 3) { u32 a = base + page + (e & 0xfff); w32(a, r32(a) + delta); } }
      p += bs;
    }
    w32(base + r32(base + 0x3c) + 24 + 28, base);
  }
  // imports
  u32 ipe = base + r32(base + 0x3c) + 24, irva = r32(ipe + 96 + 8);
  for (u32 d0 = irva ? base + irva : 0; d0 && r32(d0 + 12); d0 += 20) {
    const char *dll = (const char *)M + base + r32(d0 + 12);
    u32 oft = r32(d0), ft = r32(d0 + 16), t = base + (oft ? oft : ft), iat = base + ft;
    const char *canon; Module *gm = NULL;
    if (is_guest_dll(dll, &canon)) { gm = pe_load(canon); if (!gm) gw_fatal("missing guest dll %s", canon); }
    for (; r32(t); t += 4, iat += 4) {
      u32 e = r32(t); char nm[128];
      if (e & 0x80000000u) snprintf(nm, sizeof nm, "#%u", e & 0xffff); else snprintf(nm, sizeof nm, "%s", (char *)M + base + e + 2);
      u32 a = gm ? pe_export(gm, nm) : thunk_import(dll, nm);
      if (!a) { gw_log("unresolved %s!%s (for %s) -> trap", dll, nm, name); a = thunk_import(dll, nm); }
      w32(iat, a);
    }
  }
  init_order[n_init++] = m;
  return m;
}

// ---------------- time ----------------
static struct timespec t0;
// GW_VCLOCK=<ms per Present>: deterministic virtual clock for A/B renders and frame-keyed scripts. Every time
// query advances it by 20 us (so polling loops progress) and each Present by the given ms.
static int vclock_ms = -1; static uint64_t vclock_us;
static int vclock_on(void) { if (vclock_ms < 0) vclock_ms = getenv("GW_VCLOCK") ? atoi(getenv("GW_VCLOCK")) : 0; return vclock_ms > 0; }
void clock_sleep(u32 ms) { if (vclock_on()) vclock_us += (uint64_t)ms * 1000; else if (ms) { u32 m = ms > 100 ? 100 : ms; g_sc.sleep_us += m * 1000; usleep(m * 1000); } }
SpikeCtr g_sc; int g_spike_ms;
void clock_on_present(void) { if (vclock_on()) vclock_us += (uint64_t)vclock_ms * 1000; }
uint64_t now_us(void) {
  if (vclock_on()) { vclock_us += 20; return vclock_us + 100000000ull; }
  struct timespec t; clock_gettime(CLOCK_MONOTONIC, &t); return (uint64_t)(t.tv_sec - t0.tv_sec) * 1000000 + (t.tv_nsec - t0.tv_nsec) / 1000 + 100000000ull; }
u32 now_ms(void) { return (u32)(now_us() / 1000); }
u32 wall_ms(void) { struct timespec t; clock_gettime(CLOCK_MONOTONIC, &t); return (u32)((t.tv_sec - t0.tv_sec) * 1000 + (t.tv_nsec - t0.tv_nsec) / 1000000); }

#include <sys/resource.h>
u32 cpu_ms(void) { struct rusage r; getrusage(RUSAGE_SELF, &r); return (u32)(r.ru_utime.tv_sec * 1000 + r.ru_utime.tv_usec / 1000 + r.ru_stime.tv_sec * 1000 + r.ru_stime.tv_usec / 1000); }
u32 tls_teb(void) { return TEB_ADDR; }
void set_last_error(u32 e) { w32(TEB_ADDR + 0x34, e); }

// ---------------- CPU setup ----------------
static void gdt_set(int i, u32 base, u32 limit, u8 access, u8 flags) {
  uint64_t dsc = (limit & 0xffff) | ((uint64_t)(base & 0xffffff) << 16) | ((uint64_t)access << 40) |
                 ((uint64_t)((limit >> 16) & 0xf) << 48) | ((uint64_t)flags << 52) | ((uint64_t)(base >> 24) << 56);
  memcpy(M + GDT_ADDR + 8 * i, &dsc, 8);
}
// The buffer for translated code (unicorn's default: 1 GB). macOS puts it near the program only when a hole that large is free
// there; on about every second start it went to 0x7100000000 instead, and then every jump between translated code and the
// emulator's helpers was slow: 1.5 times the processor time for the same frame (24 Dec 2026). A smaller one fits nearby.
#if !defined(GW_RUN_RESET) && !defined(GW_AOT_HOST)
#include <mach/mach_init.h>
#include <mach/mach_vm.h>
#include <mach/vm_region.h>
static const int jit_near = 1;
static long jit_distance(u32 size) {   // MB from the program to the end of the buffer; -1 = not found
  mach_vm_address_t me = (mach_vm_address_t)(uintptr_t)&jit_distance, a = me; mach_vm_size_t n = 0;
  for (int i = 0; i < 20000; i++, a += n) { vm_region_basic_info_data_64_t b; mach_msg_type_number_t c = VM_REGION_BASIC_INFO_COUNT_64; mach_port_t o;
    if (mach_vm_region(mach_task_self(), &a, &n, VM_REGION_BASIC_INFO_64, (vm_region_info_t)&b, &c, &o)) break;
    if (b.max_protection == (VM_PROT_READ | VM_PROT_WRITE | VM_PROT_EXECUTE) && b.protection == b.max_protection && n >= size / 2) return (long)((a + n - me) >> 20); }
  return -1; }
#else
static const int jit_near = 0; static long jit_distance(u32 size) { return -1; }   // iPhone: its own set-up (gw_before_uc_open)
#endif
static void cpu_init(void) {
  if (gw_before_uc_open) gw_before_uc_open();   // iOS shell: split W^X JIT setup (native/ios)
  uc_err e; u32 z = jit_near ? (getenv("GW_JITMB") ? (u32)atoi(getenv("GW_JITMB")) : 256) << 20 : 0;
  for (int far = 0;; z /= 2) {
    e = uc_open(UC_ARCH_X86, UC_MODE_32, &uc); if (e) gw_fatal("uc_open %s", uc_strerror(e));
    if (z) { e = uc_ctl_set_tcg_buffer_size(uc, z); if (e) gw_log("code buffer size: %s", uc_strerror(e)); }
    if (getenv("GW_VTLB")) uc_ctl_tlb_mode(uc, UC_TLB_VIRTUAL);   // faster raw stores in smoke/bench.c, but 2x slower boot overall
    e = uc_mem_map_ptr(uc, ARENA_LO, ARENA_HI - ARENA_LO, UC_PROT_ALL, M + ARENA_LO); if (e) gw_fatal("map arena %s", uc_strerror(e));   // the engine reserves its buffer here
    if (!z) break;
    long mb = jit_distance(z); gw_log("code buffer: %u MB, %ld MB from the program%s", z >> 20, mb, mb < 0 ? " (not found)" : mb < 2048 ? "" : ": far, slow");
    if (mb < 2048 || far++ == 3) break;
    uc_close(uc); uc = NULL; }   // far away: a smaller one fits closer
  e = uc_mem_map_ptr(uc, THUNK_BASE, THUNK_SIZE, UC_PROT_ALL, M + THUNK_BASE); if (e) gw_fatal("map thunks %s", uc_strerror(e));
  gdt_set(1, 0, 0xfffff, 0x9b, 0xc); gdt_set(2, 0, 0xfffff, 0x93, 0xc); gdt_set(3, TEB_ADDR, 0xfff, 0x93, 0x4);
  uc_x86_mmr gdtr = {0, GDT_ADDR, 8 * 8 - 1, 0}; uc_reg_write(uc, UC_X86_REG_GDTR, &gdtr);
  int cs = 1 << 3, ds = 2 << 3, fs = 3 << 3;
  uc_reg_write(uc, UC_X86_REG_CS, &cs); uc_reg_write(uc, UC_X86_REG_SS, &ds); uc_reg_write(uc, UC_X86_REG_DS, &ds);
  uc_reg_write(uc, UC_X86_REG_ES, &ds); uc_reg_write(uc, UC_X86_REG_GS, &ds); uc_reg_write(uc, UC_X86_REG_FS, &fs);
  // TEB / PEB
  w32(TEB_ADDR + 0x00, 0xFFFFFFFF); w32(TEB_ADDR + 0x04, STACK_TOP); w32(TEB_ADDR + 0x08, STACK_TOP - 0x400000);
  w32(TEB_ADDR + 0x18, TEB_ADDR); w32(TEB_ADDR + 0x20, 0x1234); w32(TEB_ADDR + 0x24, 0x1238);
  w32(TEB_ADDR + 0x2C, TEB_ADDR + 0xE10); w32(TEB_ADDR + 0x30, PEB_ADDR);
  w32(PEB_ADDR + 0x08, 0x400000); w32(PEB_ADDR + 0x18, 0x00150000);
  w32(PEB_ADDR + 0xA4, 5); w32(PEB_ADDR + 0xA8, 1); w32(PEB_ADDR + 0xAC, 2600); w32(PEB_ADDR + 0xB0, 2);  // XP SP? os version
  wr(UC_X86_REG_ESP, STACK_TOP - 0x100); wr(UC_X86_REG_EBP, 0);
  { u32 cw = 0x27F; uc_reg_write(uc, UC_X86_REG_FPCW, &cw); u32 mx = 0x1F80; uc_reg_write(uc, UC_X86_REG_MXCSR, &mx);
    u32 v; uc_reg_read(uc, UC_X86_REG_FPCW, &v); gw_log("FPU control word %04x", v); }
  M[MAGIC_RET] = 0xF4; M[MAGIC_EXIT] = 0xF4;
  for (int k = 0; k < NCO; k++) { M[CO_TRAP(k)] = 0xCD; M[CO_TRAP(k) + 1] = 0x2E; }
  uc_hook h;
  uc_hook_add(uc, &h, UC_HOOK_INTR, hook_intr, NULL, 1, 0);
  uc_hook_add(uc, &h, UC_HOOK_INSN, hook_sysenter, NULL, 1, 0, UC_X86_INS_SYSENTER);
  uc_hook_add(uc, &h, UC_HOOK_MEM_INVALID, hook_badmem, NULL, 1, 0);
  uc_hook_add(uc, &h, UC_HOOK_INSN_INVALID, hook_badins, NULL, 1, 0);
}

extern void k32_init(const char *cmdline);
#include <execinfo.h>
static void on_usr1(int s) { (void)s; void *bt[48]; int n = backtrace(bt, 48); fprintf(LOG, "SIGUSR1 host stack:\n"); fflush(LOG); backtrace_symbols_fd(bt, n, fileno(LOG)); fflush(LOG); }
#include <dlfcn.h>
static void on_sig(int s, siginfo_t *si, void *uctx) {
  void *bt[32]; int n = backtrace(bt, 32);
  long off = (long)((u8 *)si->si_addr - M);
  fprintf(LOG, "host signal %d addr=%p (arena off %lx)\n", s, si->si_addr, off); fflush(LOG);
#if defined(GW_AOT_HOST) && defined(__aarch64__)
  { // a guest memory fault inside lifted code: name the lifted function (aot_<guest address> / aotb_<guest address>)
    void *pc = (void *)((ucontext_t *)uctx)->uc_mcontext->__ss.__pc; Dl_info di;
    if (off >= 0 && off < (1l << 32)) fprintf(LOG, "guest memory fault at guest address %08lx\n", off);
    if (dladdr(pc, &di) && di.dli_sname) fprintf(LOG, "host pc %p in %s+0x%lx\n", pc, di.dli_sname, (long)((char *)pc - (char *)di.dli_saddr));
    { extern void aot_fault_report(void); aot_fault_report(); }
    fflush(LOG); }
#else
  (void)uctx;
#endif
  backtrace_symbols_fd(bt, n, fileno(LOG)); dump_regs(); fflush(LOG);
  if (gw_exit_hook) gw_exit_hook(5, 1);   // iOS: a message instead of the app vanishing (the game's own exit code faults
                                          // after "Close Monitor" on a disconnect, under every host)
  _exit(5); }

#ifdef GW_PATCHED_UC
extern int gw_smc_tracking, gw_memop_exit_check, gw_tb_exit_inline, gw_x87_fast;
#endif
static uc_err run_guest(u32 start); static int selftest_preempt(void); static void bt_start(void); static void ar_start(void); static void ar_install(void); static void aot_plug_apply(void); extern volatile int g_ar_req;
void gw_flush_code(u32 a, u32 n) { if (n) uc_ctl_remove_cache(uc, a, (uint64_t)a + n); }
// macOS QoS: USER_INTERACTIVE makes the scheduler prefer performance cores for the emulator and raster threads.
// Measured 2026-11-02: the same world run took 34-41 ms CPU/frame on the emulator thread in "good" runs and
// 65-74 ms in runs whose profile shows the signature of an efficiency core (helper calls 2-3x slower).
// GW_QOS=0 keeps the default class (A/B).
void gw_set_qos(void) { const char *e = getenv("GW_QOS"); if (!e || atoi(e)) pthread_set_qos_class_self_np(QOS_CLASS_USER_INTERACTIVE, 0); }
// raster workers one class lower: when performance cores are scarce the serial emulator thread gets them first
void gw_set_qos_workers(void) { const char *e = getenv("GW_QOS"); if (!e || atoi(e)) pthread_set_qos_class_self_np(getenv("GW_QOS_WI") && atoi(getenv("GW_QOS_WI")) ? QOS_CLASS_USER_INTERACTIVE : QOS_CLASS_USER_INITIATED, 0); }
int gw_main(int argc, char **argv) {
  gw_set_qos();
  const char *client = argc > 1 ? argv[1] : NULL, *run = argc > 2 ? argv[2] : "run";
  if (!client) { fprintf(stderr, "usage: gwhost <client-dir> [run-dir] [exe]\n"); return 2; }
  const char *exe = argc > 3 ? argv[3] : "Origin.exe";
#ifdef GW_PATCHED_UC
  if (getenv("GW_SMC")) gw_smc_tracking = 1;          // self-modifying-code detection (slow store path)
  if (getenv("GW_MEMEXIT")) gw_memop_exit_check = 1;  // stop right at a faulting load/store
  if (getenv("GW_TBHELPER")) gw_tb_exit_inline = 0;
  // x87 add/sub/mul/div and float/double loads/stores in host double when exact (53/24-bit precision, round to
  // nearest, normal operands; see fpu_helper.c). Default ON since 2026-11-02 (VCLOCK login frames bit-identical
  // to softfloat; world profile: x87 share of the emulator thread ~12 % -> ~9 %). GW_X87FAST=0 = exact softfloat.
  gw_x87_fast = getenv("GW_X87FAST") ? atoi(getenv("GW_X87FAST")) != 0 : 1;
#endif
  realpath(client, g_client_dir); mkdir(run, 0755); realpath(run, g_run_dir);
  { const char *dd = getenv("GW_DATA_DIR"); if (dd && *dd) { mkdir(dd, 0755); if (!realpath(dd, g_data_dir)) g_data_dir[0] = 0;
 } }
  g_trace = getenv("GW_TRACE") ? atoi(getenv("GW_TRACE")) : 0;
  char lp[2048]; snprintf(lp, sizeof lp, "%s/gwhost.log", g_run_dir);
  { char pp[2100]; snprintf(pp, sizeof pp, "%s/gwhost.prev.log", g_run_dir); rename(lp, pp); }   // keep the previous session's log
  LOG = LOG ? freopen(lp, "w", LOG) : fopen(lp, "w");   // iOS restart: the same FILE (other host threads may be logging)
  if (g_data_dir[0]) gw_log("data root %s (packs and updates; code only from %s)", g_data_dir, g_client_dir);
  snprintf(lp, sizeof lp, "%s/observed-imports.txt", g_run_dir); OBS = OBS ? freopen(lp, "w", OBS) : fopen(lp, "w");
  struct sigaction sa; memset(&sa, 0, sizeof sa); sa.sa_sigaction = on_sig; sa.sa_flags = SA_SIGINFO; sigaction(SIGSEGV, &sa, NULL); sigaction(SIGBUS, &sa, NULL);
  signal(SIGUSR1, on_usr1);   // kill -USR1 <pid>: log the host stack (in the AOT host it names the guest call chain) and carry on
  clock_gettime(CLOCK_MONOTONIC, &t0);
  // iOS restart (runreset.h): the same 4 GiB at the same address, every page fresh (MAP_FIXED drops the old run's pages)
  M = M ? mmap(M, 1ull << 32, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANON | MAP_NORESERVE | MAP_FIXED, -1, 0)
        : mmap(NULL, 1ull << 32, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANON | MAP_NORESERVE, -1, 0);
  if (M == MAP_FAILED) { perror("mmap"); return 1; }
#ifdef GW_AOT_HOST
  // guest page 0 to ARENA_LO is unmapped under unicorn (a NULL dereference stops the run); here lifted code reads and
  // writes M directly, so the same stop needs the host pages protected (on_sig then names the guest function)
  if (mprotect(M, ARENA_LO, PROT_NONE)) { perror("mprotect"); return 1; }
#endif
  thunks = calloc(MAXTHUNK, sizeof(Thunk));
  cpu_init();
#ifdef GW_AOT_HOST
  { extern uint32_t aot_cpuid_buf; extern void aot_host_stats(void); aot_cpuid_buf = PEB_ADDR + 0x800;   // scratch in the PEB page, not the heap (keeps heap addresses identical to gwhost)
    static GW_KEEP int stats_at_exit; if (!stats_at_exit++) atexit(aot_host_stats);   // once per process (the iOS restart runs gw_main again)
    setenv("GW_HOSTD3DX", getenv("GW_HOSTD3DX") ? getenv("GW_HOSTD3DX") : "1", 1);   // d3dx9_31.dll is not lifted: host d3dx only
    gw_log("AOT host: guest code runs as lifted C only (no emulator)"); }
#endif
  char cmdline[512]; snprintf(cmdline, sizeof cmdline, "\"C:\\GodsWar\\%s\"", exe);
  k32_init(cmdline);
  d3d_init_vtables();
  bt_start(); ar_start();
  if (getenv("GW_SELFTEST") && !strcmp(getenv("GW_SELFTEST"), "preempt")) return selftest_preempt();
  if (getenv("GW_SELFTEST") && !strcmp(getenv("GW_SELFTEST"), "prims")) { extern int d3d_selftest_prims(void); return d3d_selftest_prims(); }
  Module *em = pe_load(exe); if (!em) return 1;
  if (getenv("GW_SELFTEST") && !strcmp(getenv("GW_SELFTEST"), "release")) { extern int d3d_selftest_release(void); return d3d_selftest_release(); }
  if (getenv("GW_SELFTEST") && !strcmp(getenv("GW_SELFTEST"), "cull")) { extern int selftest_cull(void); return selftest_cull(); }
  if (getenv("GW_SELFTEST") && !strcmp(getenv("GW_SELFTEST"), "preempt_lifted")) { extern int selftest_preempt_lifted(void); return selftest_preempt_lifted(); }
  // GW_SELFTEST=fault: the exe's _strlen (lifted in the AOT host) on guest address 0x10; both hosts must stop and say where
  if (getenv("GW_SELFTEST") && !strcmp(getenv("GW_SELFTEST"), "fault")) { gw_log("selftest fault: strlen(0x10)"); u32 r = gcall(0x7c5390, 1, 0x10);
    gw_log("selftest fault: FAIL, strlen returned %u", r); return 1; }
  // DllMain for guest DLLs (dependencies were loaded first; mods list is reverse load order)
  Module **order = init_order; int no = n_init;
  for (int i = 0; i < no; i++) if (order[i] != em && order[i]->entry) {
    gw_log("DllMain %s", order[i]->name);
    u32 r = gcall(order[i]->entry, 3, order[i]->base, 1, 0);
    gw_log("DllMain %s -> %u", order[i]->name, r);
  }
  gw_log("entry %08x", em->entry);
  if (getenv("GW_SELFTEST") && !strcmp(getenv("GW_SELFTEST"), "seh")) { extern int selftest_seh(u32 entry); return selftest_seh(em->entry); }
  u32 sp = rd(UC_X86_REG_ESP) - 4; w32(sp, MAGIC_EXIT); wr(UC_X86_REG_ESP, sp);
  uc_err e = run_guest(em->entry);
  gw_log("emulation ended: %s at %s", uc_strerror(e), addr_sym(rd(UC_X86_REG_EIP)));
  dump_regs();
  return e == UC_ERR_OK ? 0 : 1;
}

#ifdef GW_RUN_RESET
// ---- iOS in-place restart (runreset.h) ----
// The host globals of a run live in __DATA,__gwrun (initialised) and __DATA,__gwrunz (zero). gw_run_snapshot keeps a
// copy of __gwrun as it is before the first run; gw_run_reset (on the game thread, after main.m left the old run with a
// longjmp) first gives back what the old run holds outside the arena, then puts both sections back to their start.
#include <mach-o/getsect.h>
static GW_KEEP u8 *run_data, *run_zero, *run_snap; static GW_KEEP unsigned long run_ndata, run_nzero; static GW_KEEP int run_snapped;
void gw_run_snapshot(void) {
  if (run_snapped) return; run_snapped = 1;
  Dl_info di; if (!dladdr((void *)gw_run_snapshot, &di)) { fprintf(stderr, "gw_run_snapshot: no image\n"); return; }
  const struct mach_header_64 *mh = di.dli_fbase;
  run_data = getsectiondata(mh, "__DATA", "__gwrun", &run_ndata); run_zero = getsectiondata(mh, "__DATA", "__gwrunz", &run_nzero);
  if (run_data && run_ndata) { run_snap = malloc(run_ndata); memcpy(run_snap, run_data, run_ndata); }
}
extern void net_run_teardown(void); extern void d3d_run_teardown(void); extern void ds_run_reset(void); extern void ds_mmio_free(void *p);
extern void k32_find_free(void *p); extern void thread_run_teardown(void); extern void user_run_reset(void); extern void setsync_new_run(void);
#ifdef GW_AOT_HOST
extern void aot_run_reset(void);
#endif
void gw_run_reset(void) {
  if (!run_snapped) gw_fatal("gw_run_reset without gw_run_snapshot");
  int nf = 0, nd = 0;
  for (int i = 1; i < MAXH; i++) { Handle *x = &htab[i]; if (x->type == H_FREE) continue;   // files, mappings, directory listings
    if (x->type == H_FIND && x->p) { k32_find_free(x->p); nd++; }
    if (x->type == H_FILE && x->v3 == 7 && x->p) { ds_mmio_free(x->p); nf++; }   // WINMM mmio (dsound.c)
    if (x->fd > 2 && (x->type == H_FILE || x->type == H_MAPPING)) { close(x->fd); nf++; }
    free(x->path); }
  gw_log("restart: %d files and %d directory listings of the old run closed", nf, nd);
  net_run_teardown(); d3d_run_teardown(); ds_run_reset(); thread_run_teardown(); user_run_reset(); setsync_new_run();
  map_path_flush_cache();
  for (int i = 0; i < NCO; i++) { Co *c = &cos[i]; c->used = c->waiting = c->done = 0; if (c->stack) c->reinit = 1; }   // stacks kept, contexts rebuilt
  free(thunks);
  { u32 um, fm; vm_stats(&um, &fm); gw_log("restart: host state back to its start (guest VM %u MB in use); the log continues in gwhost.log", um); }
  fflush(LOG);
#ifdef GW_AOT_HOST
  aot_run_reset();   // uc_aot.c (does not include gw.h): the CPU state and the dispatcher's flags
#endif
  if (run_snap) memcpy(run_data, run_snap, run_ndata);
  if (run_zero) memset(run_zero, 0, run_nzero);
}
#endif
// The top-level emulation loop. The preemption watchdog (thread.c) stops the engine when one guest thread ran
// a whole timeslice while others exist; we then switch threads (thread_preempt) and restart at the new EIP.
// A preempt stop while a coroutine shim waits for a guest callback only restarts the same thread.
extern volatile int g_preempt_req; extern int thread_preempt(void);
int co_any_waiting(void) { co_reclaim(); for (int i = 0; i < NCO; i++) if (cos[i].used) return 1; return 0; }
// ---- GW_PROF=<ms>: guest sampling profiler (2026-11-16) ----
// A host thread stops the engine every <ms> (same async stop as preemption) while the Present count is inside
// [GW_PROF_FROM, GW_PROF_TO) (defaults 0 / unlimited). Each stop records EIP ("self") and, for "inclusive", every
// dword in the top 4 KB of the guest stack that looks like a return address into the main exe (preceded by a CALL
// rel32 / CALL r/m32 encoding), counted once per sample. Written to <run>/prof.tsv at exit and every 500 samples:
// kind<TAB>addr<TAB>count. tools/prof_report.py maps addresses to Ghidra functions (decomp/out/index.tsv).
// Sampling restarts at the same EIP and thread, so emulation is unchanged except for the stop/start cost.
volatile int g_prof_req; static int prof_ms, prof_from, prof_to = 1 << 30; static u32 prof_lo, prof_hi;
static unsigned long prof_samples;
#define PROF_TAB 65536
typedef struct { u32 a; u32 n; } ProfEnt; static ProfEnt prof_self[PROF_TAB], prof_incl[PROF_TAB];
static void prof_add(ProfEnt *t, u32 a) { u32 h = (a * 2654435761u) & (PROF_TAB - 1);
  for (int i = 0; i < PROF_TAB; i++, h = (h + 1) & (PROF_TAB - 1)) { if (t[h].a == a) { t[h].n++; return; } if (!t[h].a) { t[h].a = a; t[h].n = 1; return; } } }
static void prof_dump(void) { char p[2048]; snprintf(p, sizeof p, "%s/prof.tsv", g_run_dir); FILE *f = fopen(p, "w"); if (!f) return;
  fprintf(f, "samples\t0\t%lu\n", prof_samples);
  for (int i = 0; i < PROF_TAB; i++) { if (prof_self[i].a) fprintf(f, "self\t%08x\t%u\n", prof_self[i].a, prof_self[i].n);
    if (prof_incl[i].a) fprintf(f, "incl\t%08x\t%u\n", prof_incl[i].a, prof_incl[i].n); }
  fclose(f); }
static int is_ret_addr(u32 v) { if (v < prof_lo + 6 || v >= prof_hi) return 0; const u8 *b = M + v;
  return b[-5] == 0xE8 || (b[-6] == 0xFF && (b[-5] & 0x38) == 0x10) || (b[-2] == 0xFF && (b[-1] & 0x38) == 0x10 && (b[-1] & 0xC0) == 0xC0)
      || (b[-3] == 0xFF && (b[-2] & 0x38) == 0x10) || (b[-7] == 0xFF && (b[-6] & 0x38) == 0x10); }
#define SPK_N 8192
static u32 spk_eip[SPK_N], spk_ra[SPK_N][3]; static int spk_n;   // this frame's samples (GW_SPIKE + GW_PROF)
void spike_samples_reset(void) { spk_n = 0; }
static void spk_top(const char *what, int col) {   // col -1 = eip, else return-address depth
  u32 a[16]; int n[16], k = 0;
  for (int i = 0; i < spk_n; i++) { u32 v = col < 0 ? spk_eip[i] : spk_ra[i][col]; if (!v) continue; int j; for (j = 0; j < k; j++) if (a[j] == v) { n[j]++; break; }
    if (j == k && k < 16) { a[k] = v; n[k++] = 1; } }
  char b[600]; int o = 0; for (int r = 0; r < 5 && k; r++) { int bi = 0; for (int j = 1; j < k; j++) if (n[j] > n[bi]) bi = j;
    o += snprintf(b + o, sizeof b - o, " %08x:%d", a[bi], n[bi]); n[bi] = -1; if (o > 500) break; }
  gw_log("  spike %s (%d samples):%s", what, spk_n, b); }
void spike_samples_log(void) { if (!spk_n) return; spk_top("eip", -1); spk_top("ret1", 0); spk_top("ret2", 1); spk_top("ret3", 2); }
static void prof_sample(u32 eip) {
  prof_samples++; prof_add(prof_self, eip);
  if (g_spike_ms && spk_n < SPK_N) { spk_eip[spk_n] = eip; spk_ra[spk_n][0] = spk_ra[spk_n][1] = spk_ra[spk_n][2] = 0; }
  u32 esp = rd(UC_X86_REG_ESP), seen[64]; int ns = 0;
  for (u32 a = esp; a < esp + 4096 && ns < 64; a += 4) { u32 v = r32(a); if (!is_ret_addr(v)) continue;
    int dup = 0; for (int i = 0; i < ns; i++) if (seen[i] == v) { dup = 1; break; } if (dup) continue; seen[ns++] = v; prof_add(prof_incl, v); }
  if (g_spike_ms && spk_n < SPK_N) { for (int i = 0; i < 3 && i < ns; i++) spk_ra[spk_n][i] = seen[i]; spk_n++; }
  if (prof_samples % 500 == 0) prof_dump(); }
extern int g_present_frames; extern void gw_uc_async_stop(uc_engine *uc);
static void *prof_thread(void *arg) { (void)arg;
  for (;;) { usleep((useconds_t)prof_ms * 1000); if (g_present_frames >= prof_from && g_present_frames < prof_to && in_emu) { g_prof_req = 1; gw_stop_soon(); } } return NULL; }
static void prof_start(void) { const char *e = getenv("GW_PROF"); if (!e || (prof_ms = atoi(e)) <= 0) return;
  if (getenv("GW_PROF_FROM")) prof_from = atoi(getenv("GW_PROF_FROM")); if (getenv("GW_PROF_TO")) prof_to = atoi(getenv("GW_PROF_TO"));
  Module *m = mod_by_base(0x400000); if (m) { prof_lo = m->base + 0x1000; prof_hi = m->base + m->size; }
  atexit(prof_dump); pthread_t th; pthread_create(&th, NULL, prof_thread, NULL); pthread_detach(th);
  gw_log("profiler: every %d ms, frames [%d,%d), exe %08x-%08x", prof_ms, prof_from, prof_to, prof_lo, prof_hi); }
// ---- GW_CALLCOUNT=<hexaddr>[,<hexaddr>...]: count calls to these guest functions by return address ----
// A UC_HOOK_CODE on each entry address reads [esp] (the return address) and counts (function, caller) pairs while
// the Present count is inside [GW_PROF_FROM, GW_PROF_TO). Written to <run>/callcount.tsv at exit and every 20000 calls.
#define CC_TAB 16384
typedef struct { u32 fn, ra, n; } CCEnt; static CCEnt cc_tab[CC_TAB]; static unsigned long cc_total;
static void cc_dump(void) { char p[2048]; snprintf(p, sizeof p, "%s/callcount.tsv", g_run_dir); FILE *f = fopen(p, "w"); if (!f) return;
  for (int i = 0; i < CC_TAB; i++) if (cc_tab[i].fn) fprintf(f, "%08x\t%08x\t%u\n", cc_tab[i].fn, cc_tab[i].ra, cc_tab[i].n); fclose(f); }
static void cc_hook(uc_engine *u, uint64_t addr, uint32_t size, void *ud) { (void)u; (void)size; (void)ud;
  if (g_present_frames < prof_from || g_present_frames >= prof_to) return;
  u32 fn = (u32)addr, ra = r32(rd(UC_X86_REG_ESP)); u32 sp0 = rd(UC_X86_REG_ESP);
  if (0) { float a1, a2; memcpy(&a1, M + sp0 + 4, 4); memcpy(&a2, M + sp0 + 8, 4);
    gw_log("callcount %08x from %08x ecx=%08x arg1=%08x (%g) arg2=%08x (%g)", fn, ra, rd(UC_X86_REG_ECX), r32(sp0 + 4), a1, r32(sp0 + 8), a2); }
  u32 h = ((fn ^ ra) * 2654435761u) & (CC_TAB - 1);
  for (int i = 0; i < CC_TAB; i++, h = (h + 1) & (CC_TAB - 1)) { if (cc_tab[h].fn == fn && cc_tab[h].ra == ra) { if (++cc_tab[h].n <= 3) { float a1, a2; memcpy(&a1, M + sp0 + 4, 4); memcpy(&a2, M + sp0 + 8, 4); gw_log("callcount %08x from %08x arg1=%g arg2=%g", fn, ra, a1, a2); } break; }
    if (!cc_tab[h].fn) { cc_tab[h].fn = fn; cc_tab[h].ra = ra; cc_tab[h].n = 1; break; } }
  if (++cc_total % 20000 == 0) cc_dump(); }
static void cc_start(void) { const char *e = getenv("GW_CALLCOUNT"); if (!e) return; char buf[512]; snprintf(buf, sizeof buf, "%s", e);
  if (getenv("GW_PROF_FROM")) prof_from = atoi(getenv("GW_PROF_FROM")); if (getenv("GW_PROF_TO")) prof_to = atoi(getenv("GW_PROF_TO"));
  for (char *t = strtok(buf, ","); t; t = strtok(NULL, ",")) { u32 a = (u32)strtoul(t, NULL, 16); uc_hook h;
    if (gw_code_hook((void *)cc_hook, a) == UC_ERR_OK) gw_log("callcount hook %08x", a); else gw_log("callcount hook %08x FAILED", a); }
  atexit(cc_dump); }
// ---- GW_LOOKTRACE=1 (test only; addresses of the 2.51 exe, the same in retail): how the game dresses people who come into view.
// "Appears" (0x472ff0) takes a figure of someone who left (0x4a6df0, by gender only) or makes one; "looks like this" (0x4e0146) only queues one
// job per part (0x415a00); 0x403930 does 5 jobs a frame. tools/looktrace.py counts from these lines who wore what of whom, and for how long.
// GW_DRESSJOBS=<1..127>: that number instead of 5 (a measurement, not a fix).
// "seen" = the first picture that draws a newcomer more than 2 % solid (at 0x4c1440, just before drawing: +0x74 is his material, +0x18 in it how solid), whoever hid him or not.
static u32 lt_reuse, lt_new[256];
static void lt_seen(int f, u32 t) { for (int i = 0; i < 256; i++) if (lt_new[i]) { u32 g = lt_new[i], m = r32(g + 0x74); float a = m ? rf(m + 0x18) : 0; if (a > 0.02f) { lt_new[i] = 0; gw_log("looktrace seen f=%d ms=%u node=%08x id=%u solid=%.3f", f, t, r32(g + 0x4c), r32(g + 0x248), a); } } }
static void lt_watch(u32 g) { int k = -1; for (int i = 0; i < 256; i++) { if (lt_new[i] == g) return; if (k < 0 && !lt_new[i]) k = i; } if (k >= 0) lt_new[k] = g; }
static void lt_hook(uc_engine *u, uint64_t addr, uint32_t size, void *ud) { (void)u; (void)size; (void)ud; int f = g_present_frames; u32 t = now_ms();
  switch ((u32)addr) {
    case 0x4a6b36: lt_reuse = rd(UC_X86_REG_EAX) != 0; break;
    case 0x4730bc: { u32 g = rd(UC_X86_REG_EAX), m = rd(UC_X86_REG_EBX); if (g) gw_log("looktrace appear f=%d ms=%u node=%08x id=%u reused=%u name=%.31s", f, t, r32(g + 0x4c), r32(m + 4), lt_reuse, (char *)P(m + 12)); if (g) lt_watch(g); } break;
    case 0x4c1440: lt_seen(f, t); break;
    case 0x4e0169: { u32 g = rd(UC_X86_REG_EAX), m = rd(UC_X86_REG_EBX) + 4; if (g) gw_log("looktrace look f=%d ms=%u node=%08x id=%u hair=%u", f, t, r32(g + 0x4c), r32(m + 4), r32(m + 8)); } break;
    case 0x4a6d3f: for (int i = 0; i < 256; i++) if (lt_new[i] == rd(UC_X86_REG_ESI)) lt_new[i] = 0; gw_log("looktrace leave f=%d ms=%u node=%08x", f, t, r32(rd(UC_X86_REG_ESI) + 0x4c)); break;
    case 0x415a00: { u32 j = r32(r32(rd(UC_X86_REG_ESP) + 12)); gw_log("looktrace queue f=%d ms=%u node=%08x job=%u item=%u", f, t, r32(j + 4), r32(j), r32(j + 0x30)); } break;
    case 0x403957: { u32 j = rd(UC_X86_REG_ESI); gw_log("looktrace run f=%d ms=%u node=%08x job=%u item=%u left=%u", f, t, r32(j + 4), r32(j), r32(j + 0x30), r32(0x157660c)); } break; } }
static void lt_start(void) { const char *e = getenv("GW_DRESSJOBS"); if (e) { u8 *b = P(0x403d4c); if (b[-2] == 0x83 && b[-1] == 0xfd && *b == 5) { *b = (u8)atoi(e); gw_log("looktrace: %u jobs a frame", *b); } else gw_log("looktrace: GW_DRESSJOBS, unknown exe"); }
  e = getenv("GW_LOOKTRACE"); if (!e || !atoi(e)) return; static const u32 at[] = {0x4a6b36, 0x4730bc, 0x4e0169, 0x4a6d3f, 0x415a00, 0x403957, 0x4c1440}; uc_hook h;
  for (int i = 0; i < 7; i++) if (gw_code_hook((void *)lt_hook, at[i]) != UC_ERR_OK) gw_log("looktrace hook FAILED"); }
// ---- GW_MSGWAIT=1 (test only): how long each server message waits between reaching this Mac (net.c; Net.dll makes the message at 0x10006afa, object in esi) and the
// game taking it (0x4de864, object in ebx). <run>/msgwait.tsv: ms, picture, message number, 1 = about your own character, wait in us, messages left.
extern int g_mw_on; extern uint64_t mw_arrival(u32 size); extern void mw_sizes(u32 *sum, u32 *got, u32 *miss);
static struct { u32 o; uint64_t t; } mw_tab[65536]; static FILE *mw_f;
static void mw_hook(uc_engine *u, uint64_t addr, uint32_t size, void *ud) { (void)u; (void)size; (void)ud;
  int in = addr == 0x10006afa; u32 o = rd(in ? UC_X86_REG_ESI : UC_X86_REG_EBX); if (!o) return; u32 h = (o * 2654435761u) >> 16;
  if (in) { uint64_t at = mw_arrival(r32(o + 4) & 0xffff); for (int i = 0; i < 64; i++, h = (h + 1) & 65535) if (!mw_tab[h].o || mw_tab[h].o == o) { mw_tab[h].o = o; mw_tab[h].t = at; return; } return; }
  for (int i = 0; i < 64; i++, h = (h + 1) & 65535) if (mw_tab[h].o == o && mw_tab[h].t) { u32 me = r32(0x1575eac), c = r32(0x1576150), b = r32(c + 0x38); uint64_t w = now_us() - mw_tab[h].t; mw_tab[h].t = 0;
    fprintf(mw_f, "%u\t%d\t%u\t%d\t%llu\t%u\n", now_ms(), g_present_frames, r32(o + 4) >> 16, me && r32(o + 8) == r32(me + 0x248), (unsigned long long)w, b ? (r32(c + 0x3c) - b) / 4 : 0); return; } }
static void mw_end(void) { fclose(mw_f); u32 a, b, c; mw_sizes(&a, &b, &c); gw_log("msgwait: messages add up to %u of %u bytes read, %u times too many", a, b, c); }
static void mw_start(void) { const char *e = getenv("GW_MSGWAIT"); if (!e || !atoi(e)) return; g_mw_on = 1; char p[2048]; snprintf(p, sizeof p, "%s/msgwait.tsv", g_run_dir); if (!(mw_f = fopen(p, "w"))) return; setvbuf(mw_f, NULL, _IOLBF, 0);
  static const u32 at[] = {0x10006afa, 0x4de864}; uc_hook h; for (int i = 0; i < 2; i++) if (gw_code_hook((void *)mw_hook, at[i]) != UC_ERR_OK) gw_log("msgwait hook FAILED");
  gw_log("msgwait: %s", !memcmp(P(0x10006afa), "\x8d\x45\x08\x50", 4) && !memcmp(P(0x4de864), "\x8b\xcb", 2) ? "on" : "unknown Net.dll or exe, numbers mean nothing"); atexit(mw_end); }
// ---- GW_BLOCKTRACE=1 (AOT spike, 2026-12-14): a UC_HOOK_BLOCK over all guest code records every translated-block
// start (address, size, execution count, first Present number). Written to <run>/blocks.tsv at exit. Used to check that statically discovered code covers everything the game really runs. Slow (one host
// callback per guest block); for coverage runs only.
#define BT_TAB (1u << 21)
typedef struct { u32 a, sz, first; u32 pad; uint64_t n; } BTEnt; static BTEnt *bt_tab; static u32 bt_used; static int bt_from;  // GW_BLOCKTRACE=<from frame>: count executions from that Present on
static void bt_dump(void) { if (!bt_tab) return; char p[2048]; snprintf(p, sizeof p, "%s/blocks.tsv", g_run_dir); FILE *f = fopen(p, "w"); if (!f) return;
  for (u32 i = 0; i < BT_TAB; i++) if (bt_tab[i].a) fprintf(f, "%08x\t%u\t%llu\t%u\n", bt_tab[i].a, bt_tab[i].sz, (unsigned long long)bt_tab[i].n, bt_tab[i].first); fclose(f); }
static void bt_hook(uc_engine *u, uint64_t addr, uint32_t size, void *ud) { (void)u; (void)ud;
  u32 a = (u32)addr, h = (a * 2654435761u) & (BT_TAB - 1);
  for (u32 i = 0; i < BT_TAB; i++, h = (h + 1) & (BT_TAB - 1)) {
    if (bt_tab[h].a == a) { if (g_present_frames >= bt_from) bt_tab[h].n++; if (size > bt_tab[h].sz) bt_tab[h].sz = size; return; }
    if (!bt_tab[h].a) { bt_tab[h].a = a; bt_tab[h].sz = size; bt_tab[h].n = g_present_frames >= bt_from; bt_tab[h].first = (u32)g_present_frames; bt_used++; return; } } }
static void bt_start(void) { if (!getenv("GW_BLOCKTRACE")) return; bt_from = atoi(getenv("GW_BLOCKTRACE")); if (bt_from == 1) bt_from = 0; bt_tab = calloc(BT_TAB, sizeof(BTEnt)); uc_hook h;
  if (uc_hook_add(uc, &h, UC_HOOK_BLOCK, (void *)bt_hook, NULL, 1, 0) == UC_ERR_OK) gw_log("blocktrace on"); else gw_log("blocktrace hook FAILED");
  atexit(bt_dump); }
// ---- GW_AOTREC=<hexaddr>[,...] (AOT spike, 2026-12-14; gwhost-rec only, built by aot/build-rec.sh with the lifted C):
// in-game differential test of lifted functions. For the first GW_AOTREC_N (default 64) calls of each listed function
// while the Present count is in [GW_PROF_FROM, GW_PROF_TO): read the registers, run the LIFTED C on the live arena with
// access logging (footprint = every byte it reads or writes, value before the call), keep its outputs, undo its writes,
// then let unicorn run the original; at the return (first block at the return address with esp above the entry esp)
// compare unicorn's registers / ST0 / footprint bytes with the lifted ones. Samples go to <run>/aotrec.bin in the
// format aot/bench.c replays (expected = unicorn's results). Summary lines "aotrec <fn>: ..." at exit.
// Unicorn memory hooks are NOT used: on the patched libunicorn-gw.a any global UC_HOOK_MEM_* crashed the guest
// (5 runs, 2026-12-14). Needs GW_PREEMPT=0 (a code hook plus preemption crashed AudioSys at frame 1).
#ifdef GW_AOTREC_LIFTED
#define cos gw_math_cos_  /* math.h vs the coroutine table `cos` above */
#include "aot_rt.h"
#undef cos
typedef void (*AotFn)(AotCpu *); extern AotFn aot_lookup(uint32_t a);
extern void gw_uc_async_stop(uc_engine *uc);
#define AR_MAXFN 32
#define AR_TAB (1u << 23)
typedef struct { u32 a; u8 orig, written, used, lifted; } ArB;
typedef struct { u32 r[8]; u32 efl; u16 cw, sw, tag, pad; u8 st[8][10]; } ArRegs;
static u32 ar_fn[AR_MAXFN], ar_cnt[AR_MAXFN], ar_ok[AR_MAXFN], ar_bad[AR_MAXFN], ar_left[AR_MAXFN]; static int ar_nfn, ar_max = 64, ar_on, ar_k;
static u32 ar_ra, ar_esp0, ar_nb, ar_lout[8], ar_lnext, ar_left_now; static double ar_lst0; static int ar_lpush;
// stage 8: XMM0-7 (all 128 bits) and the arithmetic flags are compared too. Flags are only binding where the caller
// reads them after the call (call sites in <tag>.flagabi.tsv "flags read after [indirect] call", GW_AOTREC_FLAGABI=
// file[,file]); everywhere else a flag difference is counted separately as "dead flags differ".
static u8 ar_lxmm[8][16], ar_lfl[7]; static u32 *ar_fsite; static size_t ar_nfsite;
static u32 ar_xbad[AR_MAXFN], ar_flbad[AR_MAXFN], ar_fdead[AR_MAXFN], ar_flive[AR_MAXFN];
static const int AR_FLOFF[7] = {R_CF, R_PF, R_AF, R_ZF, R_SF, R_DF, R_OF}, AR_FLBIT[7] = {0, 2, 4, 6, 7, 10, 11};
static int ar_cmpu(const void *a, const void *b) { u32 x = *(const u32 *)a, y = *(const u32 *)b; return x < y ? -1 : x > y; }
static void ar_load_flagabi(void) { const char *e = getenv("GW_AOTREC_FLAGABI"); if (!e) return; char buf[4096]; snprintf(buf, sizeof buf, "%s", e); size_t cap = 0;
  for (char *t = strtok(buf, ","); t; t = strtok(NULL, ",")) { FILE *f = fopen(t, "r"); if (!f) { gw_log("aotrec: cannot read %s", t); continue; } char ln[512];
    while (fgets(ln, sizeof ln, f)) if (strstr(ln, "flags read after")) { if (ar_nfsite == cap) { cap = cap ? 2 * cap : 65536; ar_fsite = realloc(ar_fsite, 4 * cap); } ar_fsite[ar_nfsite++] = (u32)strtoul(ln, NULL, 16); }
    fclose(f); }
  qsort(ar_fsite, ar_nfsite, 4, ar_cmpu); gw_log("aotrec: %zu call sites read flags after the call", ar_nfsite); }
static int ar_flags_live(u32 ra) {   // the call instruction ends at ra: e8 rel32 (5) or ff /2 (2-7 bytes)
  for (u32 l = 2; l <= 7; l++) { u32 cs = ra - l; if (!(M[cs] == 0xE8 && l == 5) && M[cs] != 0xFF) continue;
    if (ar_fsite && bsearch(&cs, ar_fsite, ar_nfsite, 4, ar_cmpu)) return 1; }
  return 0; }
static ArB *ar_tab; static u32 *ar_list; static FILE *ar_out; static ArRegs ar_in;
uint8_t *aot_log_base; int aot_log_on;
static ArB *ar_get(u32 a) { u32 h = (a * 2654435761u) & (AR_TAB - 1);
  for (;;) { if (!ar_tab[h].used) { ar_tab[h].used = 1; ar_tab[h].a = a; ar_tab[h].orig = M[a]; ar_tab[h].written = 0; ar_list[ar_nb++] = h; return &ar_tab[h]; }
    if (ar_tab[h].a == a) return &ar_tab[h]; h = (h + 1) & (AR_TAB - 1); } }
static u32 *ar_undo_a; static u8 *ar_undo_v; static size_t ar_undo_n, ar_undo_cap; static int ar_overflow;
void aot_log_access(const uint8_t *p, int n, int wr) { u32 a = (u32)(p - M);
  if (wr) for (int i = 0; i < n; i++) { if (ar_undo_n == ar_undo_cap) { ar_undo_cap = ar_undo_cap ? 2 * ar_undo_cap : 1 << 20; ar_undo_a = realloc(ar_undo_a, 4 * ar_undo_cap); ar_undo_v = realloc(ar_undo_v, ar_undo_cap); }
    ar_undo_a[ar_undo_n] = a + i; ar_undo_v[ar_undo_n++] = M[a + i]; }   // every write is undone, even past the footprint cap
  for (int i = 0; i < n; i++) { if (ar_nb >= AR_TAB / 2) { ar_overflow = 1; return; } ArB *b = ar_get(a + i); if (wr) b->written = 1; } }
void aot_call(AotCpu *c, uint32_t t) { AotFn f = aot_lookup(t); if (f) { f(c); return; } if (!ar_left_now) ar_left_now = t ? t : 1; c->misses++; }
void aot_jump(AotCpu *c, uint32_t t) { AotFn f = t ? aot_lookup(t) : 0; if (f) { f(c); return; } c->next = t; c->misses++; if (!ar_left_now) ar_left_now = t ? t : 1; }   // tail jump
static void ar_regs(ArRegs *x) { static const int ids[8] = {UC_X86_REG_EAX, UC_X86_REG_ECX, UC_X86_REG_EDX, UC_X86_REG_EBX, UC_X86_REG_ESP, UC_X86_REG_EBP, UC_X86_REG_ESI, UC_X86_REG_EDI};
  memset(x, 0, sizeof *x); for (int i = 0; i < 8; i++) x->r[i] = rd(ids[i]); x->efl = rd(UC_X86_REG_EFLAGS);
  u32 v; uc_reg_read(uc, UC_X86_REG_FPCW, &v); x->cw = v; uc_reg_read(uc, UC_X86_REG_FPSW, &v); x->sw = v; uc_reg_read(uc, UC_X86_REG_FPTAG, &v); x->tag = v;
  for (int i = 0; i < 8; i++) { u8 b[16] = {0}; uc_reg_read(uc, UC_X86_REG_ST0 + i, b); memcpy(x->st[i], b, 10); } }
static const int AR_RGH[8] = {R_EAX, R_ECX, R_EDX, R_EBX, R_ESP, R_EBP, R_ESI, R_EDI};
static void ar_entry(uc_engine *u, uint64_t addr, uint32_t size, void *ud) { (void)u; (void)size; (void)ud;
  if (ar_on || g_present_frames < prof_from || g_present_frames >= prof_to) return;
  int k = -1; for (int i = 0; i < ar_nfn; i++) if (ar_fn[i] == (u32)addr) k = i; if (k < 0 || ar_cnt[k] >= (u32)ar_max) return;
  AotFn fn = aot_lookup((u32)addr); if (!fn) return;
  ar_cnt[k]++; ar_k = k; ar_esp0 = rd(UC_X86_REG_ESP); ar_ra = r32(ar_esp0); ar_nb = 0; ar_left_now = 0;
  ar_regs(&ar_in);
  static AotCpu c; memset(c.R, 0, sizeof c.R); c.M = M; c.next = 0; c.misses = 0;
  for (int i = 0; i < 8; i++) WR4(c.R + AR_RGH[i], ar_in.r[i]);
  WR4(c.R + R_FS_OFFSET, TEB_ADDR); WR1(c.R + R_DF, (ar_in.efl >> 10) & 1);
  for (int i = 0; i < 7; i++) c.R[AR_FLOFF[i]] = (ar_in.efl >> AR_FLBIT[i]) & 1;   // incoming flags: a function that writes none returns them
  WR2(c.R + R_FPUControlWord, ar_in.cw); WR2(c.R + R_FPUStatusWord, ar_in.sw); WR2(c.R + R_FPUTagWord, ar_in.tag);
  { u32 mx = 0x1F80; uc_reg_read(uc, UC_X86_REG_MXCSR, &mx); WR4(c.R + R_MXCSR, mx);   // else SSE2-gated CRT paths (pow) take the x87 branch in lifted code
    for (int i = 0; i < 8; i++) uc_reg_read(uc, UC_X86_REG_XMM0 + i, c.R + R_XMM0 + 0x40 * i); }   // and SSE temporaries spill the same bytes
  for (int i = 0; i < 8; i++) WR8(c.R + R_ST0 + 16 * i, F80LD(ar_in.st[i]));
  ar_undo_n = 0; ar_overflow = 0; aot_log_base = M; aot_log_on = 1; fn(&c); aot_log_on = 0;
  for (int i = 0; i < 8; i++) ar_lout[i] = (u32)RD4(c.R + AR_RGH[i]); ar_lnext = c.next; ar_lst0 = B2D(RD8(c.R + R_ST0));
  for (int i = 0; i < 8; i++) memcpy(ar_lxmm[i], c.R + R_XMM0 + 0x40 * i, 16);
  for (int i = 0; i < 7; i++) ar_lfl[i] = c.R[AR_FLOFF[i]] & 1;
  for (u32 i = 0; i < ar_nb; i++) { ArB *b = &ar_tab[ar_list[i]]; b->lifted = M[b->a]; }
  for (size_t i = ar_undo_n; i-- > 0;) M[ar_undo_a[i]] = ar_undo_v[i];   // undo every lifted write, newest first
  if (ar_overflow) { gw_log("aotrec %08x: footprint over %u bytes, sample dropped", (u32)addr, AR_TAB / 2); for (u32 i = 0; i < ar_nb; i++) ar_tab[ar_list[i]].used = 0; ar_cnt[k] = ar_max; return; }
  ar_on = 1; }
static int ar_fpu_top(u16 sw) { return (sw >> 11) & 7; }
static void ar_block(uc_engine *u, uint64_t addr, uint32_t size, void *ud) { (void)u; (void)size; (void)ud;
  if (!ar_on || (u32)addr != ar_ra || rd(UC_X86_REG_ESP) <= ar_esp0) return;
  ar_on = 0; ArRegs x; ar_regs(&x); u32 n = ar_nb, eip = (u32)addr; int k = ar_k, bad = 0;
  u32 hd[3] = {0x534f5441u, ar_fn[k], (u32)g_present_frames}; fwrite(hd, 4, 3, ar_out); fwrite(&ar_in, sizeof ar_in, 1, ar_out); fwrite(&n, 4, 1, ar_out);
  for (u32 i = 0; i < n; i++) { ArB *b = &ar_tab[ar_list[i]]; u8 rec[6]; memcpy(rec, &b->a, 4); rec[4] = b->orig; rec[5] = b->written; fwrite(rec, 6, 1, ar_out); }
  fwrite(&x, sizeof x, 1, ar_out); fwrite(&eip, 4, 1, ar_out);
  for (u32 i = 0; i < n; i++) { ArB *b = &ar_tab[ar_list[i]]; u8 v = M[b->a]; fwrite(&v, 1, 1, ar_out); if (v != b->lifted && bad++ < 2) gw_log("aotrec %08x: mem %08x unicorn %02x lifted %02x (orig %02x)", ar_fn[k], b->a, v, b->lifted, b->orig); b->used = 0; }
  if (ar_left_now) { ar_left[k]++; if (ar_left[k] <= 3) gw_log("aotrec %08x: lifted code left at %08x", ar_fn[k], ar_left_now); }
  else { for (int i = 0; i < 8; i++) if (x.r[i] != ar_lout[i] && bad++ < 4) gw_log("aotrec %08x: reg%d unicorn %08x lifted %08x", ar_fn[k], i, x.r[i], ar_lout[i]);
    if (ar_lnext != eip && bad++ < 4) gw_log("aotrec %08x: next unicorn %08x lifted %08x", ar_fn[k], eip, ar_lnext);
    if (((ar_fpu_top(ar_in.sw) - ar_fpu_top(x.sw)) & 7) == 1) { u8 b[16] = {0}; memcpy(b, x.st[0], 10); double w = B2D(F80LD(b)); if (!(w == ar_lst0 || (isnan(w) && isnan(ar_lst0))) && bad++ < 4) gw_log("aotrec %08x: ST0 unicorn %.17g lifted %.17g", ar_fn[k], w, ar_lst0); }
    for (int i = 0; i < 8; i++) { u8 xb[16]; uc_reg_read(uc, UC_X86_REG_XMM0 + i, xb);
      if (memcmp(xb, ar_lxmm[i], 16)) { if (bad++ < 4) gw_log("aotrec %08x: xmm%d differs (unicorn %016llx%016llx)", ar_fn[k], i, *(unsigned long long *)(xb + 8), *(unsigned long long *)xb); ar_xbad[k]++; break; } }
    u32 fd = 0; for (int i = 0; i < 7; i++) if ((u32)ar_lfl[i] != ((x.efl >> AR_FLBIT[i]) & 1)) fd |= 1u << AR_FLBIT[i];
    int live = ar_flags_live(ar_ra); if (live) ar_flive[k]++;
    if (fd) { if (live) { ar_flbad[k]++; if (bad++ < 4) gw_log("aotrec %08x: live flags differ (mask %03x, unicorn efl %08x, return %08x)", ar_fn[k], fd, x.efl, ar_ra); }
      else { ar_fdead[k]++; if (ar_fdead[k] <= 2) gw_log("aotrec %08x: dead flags differ (mask %03x, return %08x)", ar_fn[k], fd, ar_ra); } }
    if (bad) ar_bad[k]++; else ar_ok[k]++; }
  fflush(ar_out); }
static void ar_report(void) { for (int k = 0; k < ar_nfn; k++) gw_log("aotrec %08x: %u calls, %u identical, %u differ, %u left lifted code; xmm differ %u; flags live at %u returns, live differ %u, dead differ %u", ar_fn[k], ar_cnt[k], ar_ok[k], ar_bad[k], ar_left[k], ar_xbad[k], ar_flive[k], ar_flbad[k], ar_fdead[k]); fflush(LOG); }
static void ar_install(void) { }
static void ar_start(void) { const char *e = getenv("GW_AOTREC"); if (!e) return; char buf[1024]; snprintf(buf, sizeof buf, "%s", e);
  { extern uint32_t aot_cpuid_buf; aot_cpuid_buf = heap_alloc(16, 1); }
  if (getenv("GW_AOTREC_N")) ar_max = atoi(getenv("GW_AOTREC_N"));
  if (getenv("GW_PROF_FROM")) prof_from = atoi(getenv("GW_PROF_FROM")); if (getenv("GW_PROF_TO")) prof_to = atoi(getenv("GW_PROF_TO"));
  ar_tab = calloc(AR_TAB, sizeof(ArB)); ar_list = calloc(AR_TAB, 4); ar_load_flagabi();
  char p[2048]; snprintf(p, sizeof p, "%s/aotrec.bin", g_run_dir); ar_out = fopen(p, "wb"); uc_hook h;
  for (char *t = strtok(buf, ","); t && ar_nfn < AR_MAXFN; t = strtok(NULL, ",")) { u32 a = (u32)strtoul(t, NULL, 16); ar_fn[ar_nfn++] = a;
    gw_code_hook((void *)ar_entry, a); }
  uc_hook_add(uc, &h, UC_HOOK_BLOCK, (void *)ar_block, NULL, 1, 0);
  atexit(ar_report); gw_log("aotrec: %d functions, %d calls each, frames [%d,%d)", ar_nfn, ar_max, prof_from, prof_to); }
// ---- GW_AOT=<hexaddr>[,...] (AOT spike, gwhost-rec only): REPLACE these guest functions with their lifted C in the
// running game. The entry gets `jmp <thunk>`; the thunk (`int 0x2e`) runs the lifted function on the live registers
// and arena, writes the registers back and continues at the returned EIP. Only for functions whose whole call tree is
// lifted (a call that leaves the lifted set undoes the call's writes and stops the run: no nested emulation exists).
// x87: only functions that leave the FPU stack depth unchanged (ST registers are not written back).
#define AOT_PLUG_MAX 64
static u32 aot_plug_thunk[AOT_PLUG_MAX], aot_plug_fn[AOT_PLUG_MAX]; static unsigned long aot_plug_calls[AOT_PLUG_MAX]; static int aot_plug_n;
static u32 aot_plug_shim(void) {
  u32 t = rd(UC_X86_REG_EIP) - 2; int k = -1; for (int i = 0; i < aot_plug_n; i++) if (aot_plug_thunk[i] == t) k = i;
  if (k < 0) gw_fatal("aot plug: unknown thunk %08x", t);
  static AotCpu c; ArRegs x; ar_regs(&x); c.M = M; c.next = 0; c.misses = 0;
  for (int i = 0; i < 8; i++) WR4(c.R + AR_RGH[i], x.r[i]);
  WR4(c.R + R_FS_OFFSET, TEB_ADDR); WR1(c.R + R_DF, (x.efl >> 10) & 1);
  WR2(c.R + R_FPUControlWord, x.cw); WR2(c.R + R_FPUStatusWord, x.sw); WR2(c.R + R_FPUTagWord, x.tag);
  { u32 mx = 0x1F80; uc_reg_read(uc, UC_X86_REG_MXCSR, &mx); WR4(c.R + R_MXCSR, mx);   // else SSE2-gated CRT paths (pow) take the x87 branch in lifted code
    for (int i = 0; i < 8; i++) uc_reg_read(uc, UC_X86_REG_XMM0 + i, c.R + R_XMM0 + 0x40 * i); }   // and SSE temporaries spill the same bytes
  for (int i = 0; i < 8; i++) WR8(c.R + R_ST0 + 16 * i, F80LD(x.st[i]));
  static int undo = -1; if (undo < 0) undo = getenv("GW_AOT_UNDO") ? 1 : 0;   // access logging only on request (it is slow)
  ar_left_now = 0; ar_undo_n = 0; ar_nb = 0; aot_log_base = M; aot_log_on = undo; aot_lookup(aot_plug_fn[k])(&c); aot_log_on = 0;
  for (u32 i = 0; i < ar_nb; i++) ar_tab[ar_list[i]].used = 0;
  if (ar_left_now) { for (size_t i = ar_undo_n; i-- > 0;) M[ar_undo_a[i]] = ar_undo_v[i]; gw_fatal("aot plug %08x: lifted code left the lifted set at %08x%s", aot_plug_fn[k], ar_left_now, undo ? "" : " (writes not undone: GW_AOT_UNDO off)"); }
  static const int ids[8] = {UC_X86_REG_EAX, UC_X86_REG_ECX, UC_X86_REG_EDX, UC_X86_REG_EBX, UC_X86_REG_ESP, UC_X86_REG_EBP, UC_X86_REG_ESI, UC_X86_REG_EDI};
  for (int i = 0; i < 8; i++) wr(ids[i], (u32)RD4(c.R + AR_RGH[i]));
  wr(UC_X86_REG_EIP, c.next); g_shim_jumped = 1; aot_plug_calls[k]++;
  return 0; }
static void aot_plug_report(void) { for (int k = 0; k < aot_plug_n; k++) gw_log("aot plug %08x: %lu calls ran as lifted C", aot_plug_fn[k], aot_plug_calls[k]); fflush(LOG); }
static void aot_plug_apply(void) { const char *e = getenv("GW_AOT"); if (!e) return; char buf[1024]; snprintf(buf, sizeof buf, "%s", e);
  { extern uint32_t aot_cpuid_buf; aot_cpuid_buf = heap_alloc(16, 1); }
  if (!ar_tab) { ar_tab = calloc(AR_TAB, sizeof(ArB)); ar_list = calloc(AR_TAB, 4); }
  for (char *t = strtok(buf, ","); t && aot_plug_n < AOT_PLUG_MAX; t = strtok(NULL, ",")) { u32 a = (u32)strtoul(t, NULL, 16);
    if (!aot_lookup(a)) { gw_log("aot plug %08x: not lifted, skipped", a); continue; }
    char nm[32]; snprintf(nm, sizeof nm, "aot_%08x", a); u32 th = thunk_alloc_named("AOT", nm, 0, aot_plug_shim);
    M[th] = 0xCD; M[th + 1] = 0x2E; M[th + 2] = 0xC3;   // int 0x2e (full register control), never the sysenter fast path
    i32 rel = (i32)(th - (a + 5)); M[a] = 0xE9; memcpy(M + a + 1, &rel, 4); gw_flush_code(a, 5);
    aot_plug_thunk[aot_plug_n] = th; aot_plug_fn[aot_plug_n++] = a; gw_log("aot plug %08x -> lifted C (thunk %08x)", a, th); }
  atexit(aot_plug_report); }
#else
volatile int g_ar_req;
static void aot_plug_apply(void) { if (getenv("GW_AOT")) gw_log("GW_AOT needs gwhost-rec (aot/build-rec.sh)"); }
static void ar_install(void) { }
static void ar_start(void) { if (getenv("GW_AOTREC")) gw_log("GW_AOTREC needs gwhost-rec (aot/build-rec.sh)"); }
#endif
#ifdef GW_AOTREC_LIFTED
volatile int g_ar_req;
#endif
// ---- GW_SKIPSCALE=1|2 (experiment, 2026-11-16, MAP-LOAD-RE.md): skip the whole-UI Scale(1,1) calls in lua_AddItem
// (call sites 0x6986be, 0x698757) and lua_AddText (0x698009, 0x6980c9) when both float args are 1.0.
// 1 = skip both calls of each pair; 2 = skip only the first (the "unscale" before the add). Callees are thiscall ret 8.
static int skipscale_mode; static unsigned long skipscale_n;
// Writing EIP from a code hook is not honoured by the patched unicorn (the first try popped the args but still made the
// call and crashed), so the experiment patches guest code instead: each 2-byte `call reg` becomes `pop reg; pop reg`,
// which drops the two float args exactly like the callee's `ret 8`; the register is dead after the call (caller-saved
// and overwritten next). Unconditional: only valid while the UI scale is 1.0 (true at 1024x768).
// ---- in-memory UI rescale fix, ON by default (GW_UIFIX=0 = off): the same bytes as tools/uiscale_skip_patch.py,
// written into guest memory after load when the four call sites hold the stock bytes (an exe already patched on disk
// is left as it is). Stubs skip lua_AddItem/AddText's whole-UI Scale walks only when both args are exactly 1.0;
// proof and timings in MAP-LOAD-RE.md (world entry in the emulator ~2x faster, no window field changes).
static void uifix_apply(void) {
  const char *e = getenv("GW_UIFIX"); if (e && !atoi(e)) return;
  static const u8 stubE[29] = {0xd9,0x5c,0x24,0x04, 0x81,0x7c,0x24,0x04,0x00,0x00,0x80,0x3f, 0x75,0x0d,
    0x81,0x7c,0x24,0x08,0x00,0x00,0x80,0x3f, 0x75,0x03, 0xc2,0x08,0x00, 0xff,0xe2};
  static const struct { u32 va; u8 reg; } sites[] = {{0x6986bb,0xd2},{0x698754,0xd0},{0x698006,0xd2},{0x6980c6,0xd0}};
  const u32 caveE = 0x91bf00, caveA = 0x91bf20;
  for (int i = 0; i < 4; i++) { const u8 *p = M + sites[i].va; if (!(p[0]==0xd9 && p[1]==0x1c && p[2]==0x24 && p[3]==0xff && p[4]==sites[i].reg)) { gw_log("uifix: site %08x not stock, left alone", sites[i].va); return; } }
  for (int i = 0; i < 64; i++) if (M[caveE + i]) { gw_log("uifix: cave not empty, left alone"); return; }
  memcpy(M + caveE, stubE, 29); memcpy(M + caveA, stubE, 29); M[caveA + 28] = 0xe0;
  for (int i = 0; i < 4; i++) { u32 va = sites[i].va, tgt = sites[i].reg == 0xd2 ? caveE : caveA; i32 rel = (i32)(tgt - (va + 5));
    M[va] = 0xe8; memcpy(M + va + 1, &rel, 4); }
  gw_flush_code(0x697f00, 0x900); gw_flush_code(caveE, 0x40); gw_log("uifix: UI rescale skip applied in memory (GW_UIFIX=0 to disable)"); }
// The game's INI reader (0x6de230) copies a value into a fixed 512-byte buffer at 0xa3a200 without checking its length. Our skill
// list target_ak in Skill.ini is 672 characters, so character 520 ("315,") landed in the pointer of the game's error-text table
// (0xa3a408), and clearing that table at exit read a wrong address: "emulation ended ... 2e26a9" after System > Quit (0.8.8 and
// 0.8.10; the stock list has 344). The reader now gets a 64 KB block of its own. (Not the end of the exe's data section:
// our exe patches keep their variables there.) GW_INIBUF=0: off.
// Applied after patchdump_end: the block's address differs per run and must not get into a patch dump.
static int inibuf_mode(void) { const char *e = getenv("GW_INIBUF");   // 0 off, 1 bigger buffer, 2 put the table back at quit
#ifdef GW_AOT_HOST
  return e && !atoi(e) ? 0 : 2;
#else
  return e ? atoi(e) : 1;
#endif
}
// The iPhone runs game code translated in advance, with the old buffer's address in it, so there the overrun still happens. What it
// spoils is only used at exit: the error-text table at 0xa3a404 (12 bytes; no text is ever loaded into it, and nothing reads it during
// play). So the healthy, empty table is remembered when the game creates its graphics device, before Skill.ini is read, and put back
// when the game asks to quit. On the Mac: GW_INIBUF=2, for tests.
static u32 ini_tab[3]; static int ini_have;
void inibuf_note(void) {
  if (inibuf_mode() != 2 || ini_have || M[0x90af90] != 0xb9 || r32(0x90af91) != 0xa3a404) return;
  u32 h = r32(0xa3a408); if (h < 0x10000 || r32(h) != h || r32(h + 4) != h || r32(h + 8) != h || r32(0xa3a40c)) { gw_log("inibuf: the error-text table is not empty, left alone"); return; }
  for (int i = 0; i < 3; i++) ini_tab[i] = r32(0xa3a404 + 4 * i); ini_have = 1; }
void inibuf_restore(void) {
  if (!ini_have || r32(0xa3a408) == ini_tab[1]) return;
  gw_log("inibuf: error-text table put back before the exit (%08x -> %08x)", r32(0xa3a408), ini_tab[1]);
  for (int i = 0; i < 3; i++) w32(0xa3a404 + 4 * i, ini_tab[i]); }
static void inibuf_apply(void) {
#ifndef GW_AOT_HOST
  if (inibuf_mode() != 1) return;
  if (M[0x6de2e4] != 0xba || M[0x6de30f] != 0xb8 || r32(0x6de2e5) != 0xa3a200 || r32(0x6de310) != 0xa3a200) { gw_log("inibuf: not stock, left alone"); return; }
  u32 b = heap_alloc(65000, 1); w32(0x6de2e5, b); w32(0x6de310, b); gw_flush_code(0x6de2e0, 0x40); gw_log("inibuf: long INI values have room");
#endif
}
// ---- GW_UI_OVERLAY's exe-bytes.txt ("<file offset> <stock hex> <new hex>" per line, the same file the Wine app's
// set_ui writes to disk): applied in guest memory, all or nothing (every site must hold its stock bytes first).
static void uiset_apply(void) {
  const char *ov = getenv("GW_UI_OVERLAY"); if (!ov || !*ov) return;
  char path[1200]; snprintf(path, sizeof path, "%s/exe-bytes.txt", ov); FILE *f = fopen(path, "r");
  if (!f) { gw_log("uiset: no %s", path); return; }
  u32 b = 0x400000, pe = b + r32(b + 0x3c); int ns = r16(pe + 6); u32 sec = pe + 24 + r16(pe + 20);
  struct { u32 va; u8 stock[32], neu[32]; int n; } site[256]; int nsite = 0; char line[256];
  while (fgets(line, sizeof line, f) && nsite < 256) {
    unsigned long off; char hs[80], hn[80]; if (sscanf(line, "%lu %79s %79s", &off, hs, hn) != 3) continue;
    int n = (int)strlen(hs) / 2; if (n > 32 || (int)strlen(hn) != 2 * n) continue;
    u32 va = 0; for (int i = 0; i < ns; i++) { u32 h = sec + 40 * i, rva = r32(h + 12), rsz = r32(h + 16), roff = r32(h + 20);
      if (off >= roff && off < roff + rsz) { va = b + rva + (u32)(off - roff); break; } }
    if (!va) { gw_log("uiset: offset %lu outside the sections, nothing applied", off); fclose(f); return; }
    site[nsite].va = va; site[nsite].n = n;
    for (int i = 0; i < n; i++) { unsigned x, y; sscanf(hs + 2 * i, "%2x", &x); sscanf(hn + 2 * i, "%2x", &y); site[nsite].stock[i] = x; site[nsite].neu[i] = y; }
    nsite++; }
  fclose(f);
  for (int i = 0; i < nsite; i++) if (memcmp(M + site[i].va, site[i].stock, site[i].n)) { gw_log("uiset: %08x not stock, layout left stock", site[i].va); return; }
  for (int i = 0; i < nsite; i++) { memcpy(M + site[i].va, site[i].neu, site[i].n); gw_flush_code(site[i].va & ~15u, 64); }
  gw_log("uiset: %d exe sites patched in memory for %s", nsite, ov);
}
// ---- GW_ASPECT (2026-11-26, widescreen sets): the 3D projection's aspect, a float at FILE offset 0x539170 (stock 4/3,
// abaaaa3f; the Wine app's set_view and the Windows launcher write the same site on disk). Written in guest memory when the
// site holds the stock value, so a widescreen game picture keeps the world's shape.
static void aspect_apply(void) {
  const char *e = getenv("GW_ASPECT"); if (!e || !*e) return; float a = strtof(e, NULL); if (!(a >= 1.0f && a <= 3.0f)) return;
  u32 b = 0x400000, pe = b + r32(b + 0x3c); int ns = r16(pe + 6); u32 sec = pe + 24 + r16(pe + 20), off = 0x539170, va = 0;
  for (int i = 0; i < ns; i++) { u32 h = sec + 40 * i, rva = r32(h + 12), rsz = r32(h + 16), roff = r32(h + 20);
    if (off >= roff && off < roff + rsz) { va = b + rva + (off - roff); break; } }
  static const u8 stock[4] = {0xab, 0xaa, 0xaa, 0x3f};
  if (!va || memcmp(M + va, stock, 4)) { gw_log("aspect: site not stock, left alone"); return; }
  memcpy(M + va, &a, 4); gw_log("aspect: projection %.4f at %08x", a, va); }
// ---- GW_DUMP_PATCHES=<file> (AOT): the exe code/rdata bytes gwhost's patches above changed, as "hexaddr hexbytes" runs
// (input for decomp/scripts/PcodeToC.java patch=, so the lifted code matches what gwhost runs)
#define PD_LO 0x401000u
#define PD_HI 0x9c4000u
static u8 *pd_snap;
static void patchdump_begin(void) { if (!getenv("GW_DUMP_PATCHES")) return; pd_snap = malloc(PD_HI - PD_LO); memcpy(pd_snap, M + PD_LO, PD_HI - PD_LO); }
static void patchdump_end(void) { if (!pd_snap) return; FILE *f = fopen(getenv("GW_DUMP_PATCHES"), "w"); if (!f) return; int runs = 0;
  for (u32 a = PD_LO; a < PD_HI;) { if (M[a] == pd_snap[a - PD_LO]) { a++; continue; }
    u32 e = a; while (e < PD_HI && (M[e] != pd_snap[e - PD_LO] || (e + 1 < PD_HI && M[e + 1] != pd_snap[e + 1 - PD_LO]))) e++;
    fprintf(f, "%08x ", a); for (u32 i = a; i < e; i++) fprintf(f, "%02x", M[i]); fputc('\n', f); runs++; a = e; }
  fclose(f); free(pd_snap); pd_snap = NULL; gw_log("patchdump: %d changed runs written", runs); }
// ---- in-memory SSE culling, ON by default (GW_CULLFIX=0 = off): 0x7760d0 -> patches/cull_sse.bin, exact (GW_SELFTEST=cull)
#include "cull_sse_bin.h"
static void cullfix_apply(void) {
  const char *e = getenv("GW_CULLFIX"); if (e && !atoi(e)) return;
  if (memcmp(M + 0x7760d0, cull_orig_head, 32)) { gw_log("cullfix: 0x7760d0 not the stock code, left alone"); return; }
  memcpy(M + 0x7760d0, cull_sse_bin, sizeof cull_sse_bin); memset(M + 0x7760d0 + sizeof cull_sse_bin, 0xcc, 0x3b0 - sizeof cull_sse_bin);
  gw_flush_code(0x7760d0, 0x3b0); gw_log("cullfix: SSE frustum test applied in memory (GW_CULLFIX=0 to disable)"); }
static void skipscale_start(void) { const char *e = getenv("GW_SKIPSCALE"); if (!e || !(skipscale_mode = atoi(e))) return;
  static const u32 sites[] = {0x6986be, 0x698009, 0x698757, 0x6980c9}; // first of each pair, then second
  for (int i = 0; i < (skipscale_mode == 2 ? 2 : 4); i++) { u8 *p = M + sites[i];
    if (p[0] != 0xff || (p[1] & 0xf8) != 0xd0) gw_fatal("skipscale: no call reg at %08x", sites[i]);
    u8 pop = 0x58 + (p[1] & 7); p[0] = pop; p[1] = pop; gw_flush_code(sites[i], 2); skipscale_n++; }
  gw_log("skipscale mode %d: %lu call sites patched", skipscale_mode, skipscale_n); }
unsigned long gw_skipscale_count(void) { return skipscale_n; }
// ---- GW_SCALEDIFF=1 (check, 2026-11-16): around each of those four Scale calls, snapshot every window reachable from
// the UI root ([0x1576154]; children = pointer vector +0x164..+0x168) - rect +0x98..+0xb4 and ratios +0x178/+0x17c -
// before the call and at its return address, and log how many windows changed and which. Answers: does the call change
// anything, and if so only the new item / the list's own subtree?
#define SD_MAX 32768
#define SD_F 92  /* dwords +0x60..+0x1d0 */
typedef struct { u32 w, par; u32 f[SD_F]; } SdEnt; static SdEnt *sd_before; static int sd_nb; static u32 sd_site; static unsigned long sd_calls, sd_changed_calls;
static int sd_walk(SdEnt *out) { int n = 0; u32 stack[4096]; int sp = 0; u32 root = r32(0x1576154); if (!root) return 0; root += 4; /* 0x6e79f0: the manager scales its IGUIWindow base at +4 */ stack[sp++] = root;
  while (sp && n < SD_MAX) { u32 w = stack[--sp]; SdEnt *e = &out[n++]; e->w = w; e->par = r32(w + 0x50);
    for (int i = 0; i < SD_F; i++) e->f[i] = r32(w + 0x60 + 4 * i);
    u32 b = r32(w + 0x164), en = r32(w + 0x168); if (en < b || en - b > 4 * 4096) continue;
    for (u32 c = b; c < en && sp < 4096; c += 4) { u32 ch = r32(c); if (ch > 0x10000 && ch < 0xfff00000u) stack[sp++] = ch; } }
  return n; }
static int sd_cmp(const void *a, const void *b) { u32 x = ((const SdEnt *)a)->w, y = ((const SdEnt *)b)->w; return x < y ? -1 : x > y; }
static void sd_before_hook(uc_engine *u, uint64_t addr, uint32_t size, void *ud) { (void)u; (void)size; (void)ud;
  if (g_present_frames < prof_from || g_present_frames >= prof_to) return;
  if (!sd_before) sd_before = malloc(sizeof(SdEnt) * SD_MAX); sd_nb = sd_walk(sd_before); qsort(sd_before, sd_nb, sizeof(SdEnt), sd_cmp); sd_site = (u32)addr; }
static void sd_after_hook(uc_engine *u, uint64_t addr, uint32_t size, void *ud) { (void)u; (void)size; (void)ud;
  if (!sd_site || sd_site + 2 != (u32)addr) return; static SdEnt *aft; if (!aft) aft = malloc(sizeof(SdEnt) * SD_MAX);
  int na = sd_walk(aft); int changed = 0, added = 0; u32 ex[4] = {0}; u32 exp[4] = {0}; int exf[4] = {0};
  for (int i = 0; i < na; i++) { SdEnt key = aft[i]; SdEnt *b = bsearch(&key, sd_before, sd_nb, sizeof(SdEnt), sd_cmp);
    if (!b) { added++; continue; } int df = 0; for (int k = 0; k < SD_F; k++) if (b->f[k] != aft[i].f[k]) { df = 0x60 + 4 * k; break; }
    if (df) { if (changed < 4) { ex[changed] = aft[i].w; exp[changed] = aft[i].par; exf[changed] = df; } changed++; } }
  sd_calls++; if (changed) sd_changed_calls++;
  if (changed || sd_calls <= 6) gw_log("scalediff site %08x: windows %d -> %d, changed %d, new %d; e.g. %08x(par %08x fields %03x) %08x(par %08x fields %03x) %08x(par %08x) %08x(par %08x)",
    sd_site, sd_nb, na, changed, added, ex[0], exp[0], exf[0], ex[1], exp[1], exf[1], ex[2], exp[2], ex[3], exp[3]);
  sd_site = 0; }
static void sd_report(void) { if (sd_calls) gw_log("scalediff total: %lu calls checked, %lu changed any window", sd_calls, sd_changed_calls); }
static void scalediff_start(void) { if (!getenv("GW_SCALEDIFF")) return;
  if (getenv("GW_PROF_FROM")) prof_from = atoi(getenv("GW_PROF_FROM")); if (getenv("GW_PROF_TO")) prof_to = atoi(getenv("GW_PROF_TO"));
  static const u32 sites[] = {0x6986be, 0x698757, 0x698009, 0x6980c9};
  for (int i = 0; i < 4; i++) { uc_hook h; gw_code_hook((void *)sd_before_hook, sites[i]);
    gw_code_hook((void *)sd_after_hook, sites[i] + 2); }
  atexit(sd_report); gw_log("scalediff on"); }
// set only while run_guest's own uc_emu_start runs: the one caller that handles a preemption stop (the AOT host takes
// a stop only then; a top-level gcall, such as a DllMain, would die on one)
int g_run_guest_active;
static uc_err run_guest(u32 start) {
  u32 eip = start; uc_err e; static int prof_init; if (!prof_init) { prof_init = 1; prof_start();
#ifdef GW_AOT_HOST
    { extern void aot_code_snapshot(void); aot_code_snapshot(); }
#endif
    patchdump_begin(); uifix_apply(); cullfix_apply(); uiset_apply(); aspect_apply(); patchdump_end();
    inibuf_apply(); { void wfind_apply(void); wfind_apply(); void bones_apply(void); bones_apply(); void dress_apply(void); dress_apply(); void crowd_apply(void); crowd_apply(); }   // after the dump: their blocks' addresses differ per run
    aot_plug_apply(); cc_start(); lt_start(); mw_start(); skipscale_start(); scalediff_start();
#ifdef GW_AOT_HOST
    { extern void aot_code_verify(void); aot_code_verify(); }
#endif
  }
  for (;;) {
    in_emu = 1; g_run_guest_active = 1; e = uc_emu_start(uc, eip, MAGIC_EXIT, 0, 0); g_run_guest_active = 0; in_emu = 0;
    eip = rd(UC_X86_REG_EIP);
    if (g_ar_req && e == UC_ERR_OK) { g_ar_req = 0; ar_install(); continue; }
    // Only an error or the exit trap end the run. A stop with neither request set is a stale preemption stop: the
    // watchdog set g_preempt_req and asked for a stop while this loop was still handling the previous one, the loop
    // cleared the flag, then the second stop landed. Treating that as the end quietly closed the game (14 Dec 2026:
    // 2 of 22 unicorn coverage runs on agent/native-leak-fixes, "emulation ended: OK" in the middle of a map).
    if (e != UC_ERR_OK || eip == MAGIC_EXIT) break;
    if (!g_preempt_req && !g_prof_req) continue;
    if (g_prof_req) { g_prof_req = 0; prof_sample(eip); }
    if (!g_preempt_req) continue;
    g_preempt_req = 0;
    if (!co_any_waiting()) thread_preempt();
    eip = rd(UC_X86_REG_EIP);
  }
  return e;
}
// GW_SELFTEST=preempt: two hand-assembled guest threads that never call a blocking shim. The main thread
// creates thread B and spins until B sets a flag; B sets it and spins forever. Without preemption the main
// thread spins forever (B never runs); with it the main thread returns within a few timeslices.
static int selftest_preempt(void) {
  u32 code = vm_alloc(0x1000, 0x1000), flag = code + 0x800, startB = code + 0x100, ct = thunk_for("KERNEL32", "CreateThread");
  if (!ct) gw_fatal("selftest: no CreateThread thunk");
  u8 m[] = {0x6A,0, 0x6A,0, 0x6A,0, 0x68,0,0,0,0, 0x6A,0, 0x6A,0, 0xB8,0,0,0,0, 0xFF,0xD0,
            0x83,0x3D,0,0,0,0,0x00, 0x74,0xF7, 0xC3};
  memcpy(m + 7, &startB, 4); memcpy(m + 16, &ct, 4); memcpy(m + 24, &flag, 4);
  u8 b[] = {0xC7,0x05,0,0,0,0, 1,0,0,0, 0xEB,0xFE};
  memcpy(b + 2, &flag, 4);
  memcpy(M + code, m, sizeof m); memcpy(M + startB, b, sizeof b); w32(flag, 0);
  u32 sp = rd(UC_X86_REG_ESP) - 4; w32(sp, MAGIC_EXIT); wr(UC_X86_REG_ESP, sp);
  u32 t0 = wall_ms(); uc_err e = run_guest(code); u32 dt = wall_ms() - t0;
  int ok = e == UC_ERR_OK && rd(UC_X86_REG_EIP) == MAGIC_EXIT && r32(flag) == 1;
  gw_log("selftest preempt: %s (%s, flag=%u, %u ms)", ok ? "PASS" : "FAIL", uc_strerror(e), r32(flag), dt);
  fprintf(stderr, "selftest preempt: %s (flag=%u, %u ms)\n", ok ? "PASS" : "FAIL", r32(flag), dt);
  fflush(LOG); return ok ? 0 : 1;
}

// GW_SELFTEST=preempt_lifted (AOT stage 5): like preempt, but the main thread's long loop is lifted code: the exe's
// _strlen (0x7c5390) over a 128 MB string. Thread B (hand-assembled) sets a flag and spins. B can run before strlen
// returns only if the lifted loop yields: in the AOT host that needs the lifter's safepoints (safepoints=1). B waits for
// main's "started" flag (set right before the call), then puts a 0 16 bytes before the end of the string: strlen returns
// n - 16 only if B ran while strlen was still scanning (a yield after strlen returns gives n).
int selftest_preempt_lifted(void) {
  u32 n = 128u << 20, buf = vm_alloc(n + 0x1000, 0x1000), code = vm_alloc(0x1000, 0x1000), flag = code + 0x800, res = flag + 4, fend = flag + 8, started = flag + 12;
  u32 startB = code + 0x100, ct = thunk_for("KERNEL32", "CreateThread"), sl = 0x7c5390, one = 1;
  if (!ct || r32(sl) == 0) gw_fatal("selftest preempt_lifted: no CreateThread thunk or not the 1.5.25 exe");
  memset(M + buf, 'a', n); w8(buf + n, 0);
  // main: CreateThread(B); started = 1; res = strlen(buf); fend = flag; return
  u8 m[] = {0x6A,0, 0x6A,0, 0x6A,0, 0x68,0,0,0,0, 0x6A,0, 0x6A,0, 0xB8,0,0,0,0, 0xFF,0xD0,
            0xC7,0x05,0,0,0,0,0,0,0,0,
            0x68,0,0,0,0, 0xB8,0,0,0,0, 0xFF,0xD0, 0x83,0xC4,0x04, 0xA3,0,0,0,0, 0xA1,0,0,0,0, 0xA3,0,0,0,0, 0xC3};
  memcpy(m + 7, &startB, 4); memcpy(m + 16, &ct, 4); memcpy(m + 24, &started, 4); memcpy(m + 28, &one, 4);
  memcpy(m + 33, &buf, 4); memcpy(m + 38, &sl, 4); memcpy(m + 48, &res, 4); memcpy(m + 53, &flag, 4); memcpy(m + 58, &fend, 4);
  // B: wait for started; buf[n - 16] = 0; flag = 1; spin
  u32 cut = buf + n - 16;
  u8 b[] = {0x83,0x3D,0,0,0,0,0x00, 0x74,0xF7, 0xC6,0x05,0,0,0,0,0x00, 0xC7,0x05,0,0,0,0, 1,0,0,0, 0xEB,0xFE};
  memcpy(b + 2, &started, 4); memcpy(b + 11, &cut, 4); memcpy(b + 18, &flag, 4);
  memcpy(M + code, m, sizeof m); memcpy(M + startB, b, sizeof b); w32(flag, 0); w32(res, 0); w32(fend, 0); w32(started, 0);
  u32 sp = rd(UC_X86_REG_ESP) - 4; w32(sp, MAGIC_EXIT); wr(UC_X86_REG_ESP, sp);
  u32 t0 = wall_ms(); uc_err e = run_guest(code); u32 dt = wall_ms() - t0;
  int ok = e == UC_ERR_OK && rd(UC_X86_REG_EIP) == MAGIC_EXIT && r32(res) == n - 16 && r32(fend) == 1;
  gw_log("selftest preempt_lifted: %s (%s, strlen=%u of %u, B ran while strlen was running: %s, %u ms)", ok ? "PASS" : "FAIL", uc_strerror(e), r32(res), n, r32(res) == n - 16 ? "yes" : "NO", dt);
  fprintf(stderr, "selftest preempt_lifted: %s (strlen=%u, flag at return=%u, %u ms)\n", ok ? "PASS" : "FAIL", r32(res), r32(fend), dt);
  fflush(LOG); return ok ? 0 : 1;
}

// GW_SELFTEST=seh (AOT stage 6): structured exceptions and a real C++ throw, from hand-written guest code
// (tests/seh_selftest.s; its header lists the checks). The C++ part uses the 1.5.25 exe's own statically linked EH
// runtime (_CxxThrowException 0x7bfaf2, __CxxFrameHandler3 0x7bf72e, ThrowInfo 0x975fe0 of the exception thrown at
// 0x401b7e). The test is entered from the empty first slot of the CRT's C++ initialiser table (__xc_a, 0x91c5e4), so
// the exe's own start-up (heap, _mtinit, SEH frame) has run and _getptd works; it ends by jumping to MAGIC_EXIT. GW_SEH_LOOPS (default 80) repeats T2 and T3; every T2
// abandons one RaiseException coroutine, so more than NCO loops fail without the reclaim. GW_SEH_UNHANDLED=1 then raises
// with no handler: the run must stop with "unhandled guest exception".
#include "seh_selftest.inc"
extern unsigned long co_n_reclaimed;
int selftest_seh(u32 entry) {
  u32 code = vm_alloc(0x1000, 0x1000), D = code + 0x800, loops = getenv("GW_SEH_LOOPS") ? (u32)atoi(getenv("GW_SEH_LOOPS")) : 80;
  u32 rex = thunk_for("KERNEL32", "RaiseException"), unw = thunk_for("KERNEL32", "RtlUnwind");
  if (!rex || !unw) gw_fatal("selftest seh: no RaiseException/RtlUnwind thunk");
  if (r32(0x7bfaf2) == 0 || r32(0x975fe0 + 4) == 0 || r32(0x91c5e4) != 0 || r32(0x91c5e8) != 0x90ebfb) gw_fatal("selftest seh: not the 1.5.25 exe (EH runtime not at the expected addresses)");
  memcpy(M + code, seh_code, sizeof seh_code); memset(M + D, 0, 0x100);
  w32(D + 0x00, rex); w32(D + 0x04, unw); w32(D + 0x08, 0x7bfaf2); w32(D + 0x0C, 0x7bf72e); w32(D + 0x10, 0x975fe0); w32(D + 0x14, 0x91f180); w32(D + 0x18, MAGIC_EXIT);
  // FuncInfo {magic, maxState, pUnwindMap, nTryBlocks, pTryBlockMap, nIPMap, pIPMap}; UnwindMap {-1, 0};
  // TryBlockMapEntry {tryLow 0, tryHigh 0, catchHigh 1, nCatches 1, pHandlers}; HandlerType catch(...) {0, NULL, 0, funclet}
  w32(D + 0x40, 0x19930520); w32(D + 0x44, 1); w32(D + 0x48, D + 0x60); w32(D + 0x4C, 1); w32(D + 0x50, D + 0x68);
  w32(D + 0x60, 0xFFFFFFFF); w32(D + 0x68, 0); w32(D + 0x6C, 0); w32(D + 0x70, 1); w32(D + 0x74, 1); w32(D + 0x78, D + 0x80);
  w32(D + 0x8C, code + SEH_FUNCLET_OFF); w32(D + 0xA4, loops);
  w32(0x91c5e4, code);   // __xc_a[0]: _initterm calls it during _cinit
  u32 sp = rd(UC_X86_REG_ESP) - 4; w32(sp, MAGIC_EXIT); wr(UC_X86_REG_ESP, sp);
  u32 t0 = wall_ms(); uc_err e = run_guest(entry); u32 dt = wall_ms() - t0;
  int waiting = co_any_waiting();
  u32 n1 = r32(D + 0x20), n2 = r32(D + 0x24), nu = r32(D + 0x28), n3 = r32(D + 0x2C), nc = r32(D + 0x30), nf = r32(D + 0x3C);
  int ok = e == UC_ERR_OK && rd(UC_X86_REG_EIP) == MAGIC_EXIT && n1 == 1 && n2 == loops && nu == loops && n3 == loops && nc == 1 + 2 * loops &&
           nf == 0 && !waiting && co_n_reclaimed >= loops;
  gw_log("selftest seh: %s (%s; T1 %u, T2 catch %u unwind %u, T3 catch %u, continuations %u/%u, failures %u, fs:0 %08x at the start %08x at the end, "
         "coroutines reclaimed %lu, still waiting %d, %u loops, %u ms)", ok ? "PASS" : "FAIL", uc_strerror(e), n1, n2, nu, n3, nc,
         1 + 2 * loops, nf, r32(D + 0x38), r32(tls_teb()), co_n_reclaimed, waiting, loops, dt);
  fprintf(stderr, "selftest seh: %s (T1 %u, T2 %u/%u, T3 %u, continuations %u, reclaimed %lu, %u ms)\n", ok ? "PASS" : "FAIL", n1, n2, nu, n3, nc, co_n_reclaimed, dt);
  fflush(LOG);
  if (ok && getenv("GW_SEH_UNHANDLED")) {   // an empty chain: the shim must stop the run cleanly
    w32(tls_teb(), 0xFFFFFFFF);
    u8 m[] = {0x6A,0, 0x6A,0, 0x6A,0, 0x68,0x21,0x43,0x00,0xE0, 0xB8,0,0,0,0, 0xFF,0xD0, 0xC3};
    memcpy(m + 12, &rex, 4); memcpy(M + code + 0x600, m, sizeof m);
    sp = rd(UC_X86_REG_ESP) - 4; w32(sp, MAGIC_EXIT); wr(UC_X86_REG_ESP, sp);
    run_guest(code + 0x600); gw_log("selftest seh: unhandled exception did NOT stop the run"); return 2;
  }
  return ok ? 0 : 1;
}

#ifndef GW_APP
int main(int argc, char **argv) { return gw_main(argc, argv); }
#endif

// GW_SELFTEST=cull GW_CULLBIN=patches/cull_sse.bin (2026-11-16, WORLD-FRAME-RE.md): differential test of the SSE
// replacement for 0x7760d0 against the original x87 code (run with GW_X87FAST=0 for exact x87) on random and edge-case
// planes/boxes, with the x87 precision set to 24 bit (Direct3D under Windows/Wine) and 53 bit (emulator default).
static u32 st_rng = 12345; static u32 rnd(void) { st_rng ^= st_rng << 13; st_rng ^= st_rng >> 17; st_rng ^= st_rng << 5; return st_rng; }
static float cull_rf(float lo, float hi) { return lo + (hi - lo) * (rnd() & 0xffffff) / 16777216.0f; }
int selftest_cull(void) {
  const char *bp = getenv("GW_CULLBIN"); FILE *f = bp ? fopen(bp, "rb") : NULL; if (!f) { fprintf(stderr, "GW_CULLBIN?\n"); return 2; }
  u32 code = vm_alloc(0x1000, 0x1000), data = vm_alloc(0x1000, 0x1000); size_t n = fread(M + code, 1, 0x800, f); fclose(f);
  static const u8 setcw[] = {0x8b,0x44,0x24,0x04, 0x50, 0xd9,0x2c,0x24, 0x58, 0xc3}; memcpy(M + code + 0x800, setcw, sizeof setcw);
  w32(0xb3b0d8, r32(0xb3b0d8) | 0x1f);   // skip the original's static-init (atexit before CRT init)
  u32 P = data, N = data + 0x100; long bad = 0, total = 0, hist[3][3] = {{0}};
  for (int cw = 0; cw < 2; cw++) { gcall(code + 0x800, 1, cw ? 0x027f : 0x007f);
    for (int it = 0; it < 200000; it++) {
      float pl[24], nd[12]; int mode = it % 4;
      for (int i = 0; i < 6; i++) { float x = cull_rf(-1, 1), y = cull_rf(-1, 1), z = cull_rf(-1, 1);
        if (mode == 1 && (rnd() & 3) == 0) x = 0; if (mode == 1 && (rnd() & 7) == 0) y = -0.0f;
        pl[4*i] = x; pl[4*i+1] = y; pl[4*i+2] = z; pl[4*i+3] = cull_rf(-800, 800); }
      for (int i = 0; i < 3; i++) { float a = cull_rf(-500, 500), b = a + cull_rf(0, mode == 2 ? 0.01f : 200); nd[i] = a; nd[3+i] = b; }
      for (int i = 6; i < 9; i++) nd[i] = cull_rf(-50, 50); nd[9] = cull_rf(-1000, 1000); nd[10] = cull_rf(-1000, 1000); nd[11] = cull_rf(-1000, 1000);
      if (mode == 3) { int k = rnd() % 6; pl[4*k+3] = -(pl[4*k] * (nd[0] + nd[9]) + pl[4*k+1] * (nd[1] + nd[10]) + pl[4*k+2] * (nd[2] + nd[11])); } // plane through corner A
      memcpy(M + P, pl, sizeof pl); memcpy(M + N, nd, 9 * 4); memcpy(M + N + 0x24, nd + 9, 12);
      u32 a = gcall_this(0x7760d0, P, 1, N), b = gcall_this(code, P, 1, N); total++;
      if (a < 3 && b < 3) hist[a][b]++;
      if (a != b && bad++ < 10) gw_log("cull mismatch cw=%x it=%d orig=%u sse=%u", cw ? 0x27f : 0x7f, it, a, b); } }
  gw_log("selftest cull: %ld cases, %ld mismatches; orig/sse counts 0/0 %ld 1/1 %ld 2/2 %ld", total, bad, hist[0][0], hist[1][1], hist[2][2]);
  fprintf(stderr, "selftest cull: %ld cases, %ld mismatches (0:%ld 1:%ld 2:%ld)\n", total, bad, hist[0][0], hist[1][1], hist[2][2]); fflush(LOG); return bad ? 1 : 0; }
