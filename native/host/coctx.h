// coctx.h : arm64 coroutine contexts for core.c (see coctx.c)
#pragma once
#include <stdint.h>
typedef struct { uint64_t r[21]; } gw_ctx;   // x19-x29, x30, sp, d8-d15
void gw_ctx_swap(gw_ctx *save, gw_ctx *to);
void gw_ctx_make(gw_ctx *c, void *stack, unsigned long size, void (*fn)(void));
