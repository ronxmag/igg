// coctx.c : minimal arm64 coroutine switch (replaces ucontext, which iOS does not offer; also skips ucontext's
// per-switch signal-mask syscalls on the Mac). Saves the AAPCS64 callee-saved state only: x19-x30, sp, d8-d15.
// gw_ctx_make: the first switch into the context "returns" into fn on the given stack; fn must never return.
#include "coctx.h"
#include <stdint.h>

__asm__(
  ".text\n"
  ".globl _gw_ctx_swap\n"
  ".p2align 2\n"
  "_gw_ctx_swap:\n"                       // x0 = save here, x1 = switch to
  "  stp x19, x20, [x0, #0]\n"
  "  stp x21, x22, [x0, #16]\n"
  "  stp x23, x24, [x0, #32]\n"
  "  stp x25, x26, [x0, #48]\n"
  "  stp x27, x28, [x0, #64]\n"
  "  stp x29, x30, [x0, #80]\n"
  "  mov x9, sp\n"
  "  str x9, [x0, #96]\n"
  "  stp d8, d9, [x0, #104]\n"
  "  stp d10, d11, [x0, #120]\n"
  "  stp d12, d13, [x0, #136]\n"
  "  stp d14, d15, [x0, #152]\n"
  "  ldp x19, x20, [x1, #0]\n"
  "  ldp x21, x22, [x1, #16]\n"
  "  ldp x23, x24, [x1, #32]\n"
  "  ldp x25, x26, [x1, #48]\n"
  "  ldp x27, x28, [x1, #64]\n"
  "  ldp x29, x30, [x1, #80]\n"
  "  ldr x9, [x1, #96]\n"
  "  mov sp, x9\n"
  "  ldp d8, d9, [x1, #104]\n"
  "  ldp d10, d11, [x1, #120]\n"
  "  ldp d12, d13, [x1, #136]\n"
  "  ldp d14, d15, [x1, #152]\n"
  "  ret\n");

void gw_ctx_make(gw_ctx *c, void *stack, unsigned long size, void (*fn)(void)) {
  for (int i = 0; i < 21; i++) c->r[i] = 0;
  uintptr_t top = ((uintptr_t)stack + size) & ~(uintptr_t)15;
  c->r[11] = (uint64_t)(uintptr_t)fn;     // x30: where the first switch "returns" to
  c->r[12] = top;                         // sp
}
