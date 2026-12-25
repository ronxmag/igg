// fastx_count CLIENT_DIR [KNOWN_SLOW.txt] : reads every model (.jcs) of a client and says how the native client will load it.
//   F <hash> <path>  on the proven list (host/fastx_ok.h): read by our own code
//   S <hash> <path>  known to stay with Microsoft's DLL (tools/fastx_slow.txt)
//   N <hash> <path>  NEW: never checked. Loads correctly through the DLL, but slowly, until tools/fastx_rebuild.sh has run
// and one line of totals at the end. Built and run by fastx_rebuild.sh, fastx_check.sh and build-dist.sh.
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <strings.h>
#include <sys/types.h>
#include <sys/stat.h>
#include <fts.h>
#include "../host/fastx_ok.h"
static uint64_t *slow; static size_t nslow;
static int cmp(const void *a, const void *b) { uint64_t x = *(const uint64_t *)a, y = *(const uint64_t *)b; return x < y ? -1 : x > y; }
int main(int c, char **v) {
  if (c < 2) { fprintf(stderr, "usage: fastx_count CLIENT_DIR [KNOWN_SLOW.txt]\n"); return 2; }
  if (c > 2) { FILE *f = fopen(v[2], "r"); if (!f) { perror(v[2]); return 2; } char l[64]; while (fgets(l, sizeof l, f)) if (*l != '#') { slow = realloc(slow, 8 * (nslow + 1)); slow[nslow++] = strtoull(l, NULL, 16); } fclose(f); qsort(slow, nslow, 8, cmp); }
  char *p[] = {v[1], NULL}; FTS *t = fts_open(p, FTS_PHYSICAL | FTS_NOCHDIR, NULL); FTSENT *e; size_t nf = 0, ns = 0, nn = 0, root = strlen(v[1]); while (root && v[1][root - 1] == '/') root--;
  while ((e = fts_read(t))) { size_t n = strlen(e->fts_path); if (e->fts_info != FTS_F || n < 4 || strcasecmp(e->fts_path + n - 4, ".jcs")) continue;
    FILE *f = fopen(e->fts_path, "rb"); if (!f) { perror(e->fts_path); return 2; } size_t z = e->fts_statp->st_size; unsigned char *d = malloc(z + 1); if (fread(d, 1, z, f) != z) { fprintf(stderr, "short read %s\n", e->fts_path); return 2; } fclose(f);
    uint64_t h = 0xcbf29ce484222325ull; for (size_t i = 0; i < z; i++) h = (h ^ d[i]) * 0x100000001b3ull; free(d);
    char k = bsearch(&h, fastx_ok, sizeof fastx_ok / 8, 8, cmp) ? 'F' : nslow && bsearch(&h, slow, nslow, 8, cmp) ? 'S' : 'N'; if (k == 'F') nf++; else if (k == 'S') ns++; else nn++;
    printf("%c %016llx .%s\n", k, (unsigned long long)h, e->fts_path + root); }
  printf("FASTX %zu models: %zu fast, %zu known slow, %zu NEW (slow until tools/fastx_rebuild.sh has run)\n", nf + ns + nn, nf, ns, nn); return 0;
}
