// SETTINGS-SYNC (16 Dec 2026, the admin: "user settings like skill placements persist across all platforms"). Mac Native
// (gwhost, gwplay) and the iPhone app share this file.
//
// The 2.51 client keeps per-character settings in Localization/en_us/Settings/User/*.xml, one element per character
// (<playerDB15 .../> in Skill.xml, <player15 .../> in AutoFightSet, BagSet, MapViewSet, PersonalMsgSet, RotationMapSet,
// StallSet). It reads them while entering the world and, at logout or quit, reads each file again, replaces its own
// character's element and writes the file back (gwhost GW_FILES=1 trace, Development/settings-sync/REPORT.md).
//
// The host learns the account from the game's own login frame (opcode 1 on the login connection: name at +4, the md5
// of the password as 32 hex characters at +36; kept in memory only, never logged or written) and talks to the player
// site's /api/settings/v2 (signup/app/gwsignup.py), which checks the same md5 against the account's verifier:
//   after login (background): pull every stored element of the account's characters and merge it into the local files
//     (a read of one of these files waits for that, at most a few seconds);
//   after the game writes these files (debounced) and when the game ends: push the elements that changed since the
//     last sync.
// Per element: remote changed + local unchanged since the last sync -> take remote; local changed -> push (the server
// takes it when it was based on the server's copy, else the newer one wins by time); both changed -> newer wins. The
// previous copy of a file the host rewrites is kept in run/settings-sync-backup/. Last synced hashes:
// run/settings-sync.state. Off with GW_SYNC=0 or a file run/settings-sync.off. Only for the live server (login
// YOUR_SERVER_IP:6999) unless GW_SYNC_URL names another site (tests: a local gwsignup).
#include "gw.h"
#ifdef GW_RUN_RESET   // the sync worker outlives an iOS restart: this file keeps its globals (setsync_new_run)
#pragma clang section data="" bss=""
#endif
#include <pthread.h>
#include <sys/stat.h>
#include <sys/socket.h>
#include <netinet/in.h>
#include <arpa/inet.h>
#include <unistd.h>
#include <errno.h>
#include <time.h>
#include <TargetConditionals.h>
#include <CommonCrypto/CommonDigest.h>
#if !TARGET_OS_IPHONE
#include <spawn.h>
#include <sys/wait.h>
extern char **environ;
#endif

// Your own server and website: build-app.sh sets these from GW_SERVER_IP and GW_SITE.
#ifndef GW_LIVE_IP
#define GW_LIVE_IP "YOUR_SERVER_IP"
#endif
#ifndef GW_SITE
#define GW_SITE "YOUR-DOMAIN.example"
#endif
#define LIVE_URL "https://" GW_SITE "/api/settings/v2"
#define USER_DIR "Localization/en_us/Settings/User/"
// HotbarSet.xml (client 1.5.27): the skill-bar layout per character (ArrangeHUD.lua HOTBAR, <playerDB15 layout="paged" />);
// the player site must list it first (gwsignup.py ELEMENT_FILES), or the whole request is refused.
static const char *FILES[] = {"Skill.xml", "AutoFightSet.xml", "BagSet.xml", "MapViewSet.xml", "PersonalMsgSet.xml",
                              "RotationMapSet.xml", "StallSet.xml", "HotbarSet.xml", "Game.ini"};
#define NFILES (int)(sizeof FILES / sizeof *FILES)
#define MAXCH 32

// iOS sets this (ios/app/sync.m, NSURLSession); returns the HTTP status (or -1) and a malloc'd body
int (*gw_http_post)(const char *url, const char *body, size_t n, char **out, size_t *outn, int timeout_s);

static pthread_mutex_t mu = PTHREAD_MUTEX_INITIALIZER;
static pthread_cond_t cv = PTHREAD_COND_INITIALIZER;
static char g_user[40], g_key[33], g_url[512];
static int g_have_account, g_pull_pending, g_pull_ok, g_nchars, g_chars[MAXCH];
static int g_dirty; static time_t g_dirty_at;
static int g_worker, g_hooked, g_disabled = -1, exited;

// ---------------------------------------------------------------- small helpers
static void sha_hex(const char *p, size_t n, char out[65]) {
  unsigned char d[32]; CC_SHA256(p, (CC_LONG)n, d);
  for (int i = 0; i < 32; i++) sprintf(out + 2 * i, "%02x", d[i]);
}
static char *slurp(const char *path, size_t *n) {
  FILE *f = fopen(path, "rb"); if (!f) return NULL;
  fseek(f, 0, SEEK_END); long l = ftell(f); fseek(f, 0, SEEK_SET);
  if (l < 0 || l > (4 << 20)) { fclose(f); return NULL; }
  char *b = malloc((size_t)l + 1); size_t r = fread(b, 1, (size_t)l, f); fclose(f); b[r] = 0; if (n) *n = r; return b;
}
static const char B64[] = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
static void b64enc(const char *in, size_t n, char *out) {
  size_t o = 0; const unsigned char *s = (const unsigned char *)in;
  for (size_t i = 0; i < n; i += 3) {
    u32 v = (u32)s[i] << 16 | (i + 1 < n ? (u32)s[i + 1] << 8 : 0) | (i + 2 < n ? s[i + 2] : 0);
    out[o++] = B64[v >> 18 & 63]; out[o++] = B64[v >> 12 & 63];
    out[o++] = i + 1 < n ? B64[v >> 6 & 63] : '='; out[o++] = i + 2 < n ? B64[v & 63] : '=';
  }
  out[o] = 0;
}
static int b64val(int c) { const char *p = c ? strchr(B64, c) : NULL; return p ? (int)(p - B64) : -1; }
static char *b64dec(const char *in, size_t *n) {
  size_t l = strlen(in); char *o = malloc(l / 4 * 3 + 4); size_t k = 0; u32 v = 0; int bits = 0;
  for (size_t i = 0; i < l; i++) { if (in[i] == '=') break; int x = b64val(in[i]); if (x < 0) { free(o); return NULL; }
    v = v << 6 | (u32)x; bits += 6; if (bits >= 8) { bits -= 8; o[k++] = (char)(v >> bits & 255); } }
  o[k] = 0; *n = k; return o;
}
// growable string
typedef struct { char *p; size_t n, cap; } Buf;
static void bput(Buf *b, const char *s, size_t n) {
  if (b->n + n + 1 > b->cap) { b->cap = (b->n + n + 1) * 2; b->p = realloc(b->p, b->cap); }
  memcpy(b->p + b->n, s, n); b->n += n; b->p[b->n] = 0;
}
static void bfmt(Buf *b, const char *fmt, ...) {
  char t[1024]; va_list a; va_start(a, fmt); int n = vsnprintf(t, sizeof t, fmt, a); va_end(a);
  if (n > 0) bput(b, t, (size_t)n < sizeof t ? (size_t)n : sizeof t - 1);
}

// ---------------------------------------------------------------- the game's login name scrambling (server PacketText.cs)
static const int LSHIFT[] = {0, 1, -1, -3, 2, 7, 1, 2, -2, 7, 2, 4, 1, 2, 7, 23, 2, 1, 2, 7, 1, 2, 2, 4, 2, 7, 15, -2, 2, 1, 11};
static const int DSHIFT[] = {0, -1, -3, 3, -2, 3, -1, -2, 4, 3, -2, 2, -1, -2, 3, 3, -2, -1, -2, 3, -1, 0, 0, 2, -2, 3, -5, -6, -2, -1, 1};
static int shift_in(int v, int base, int size, int sh) { int s = (v - base + sh) % size; if (s < 0) s += size; return base + s; }
static void decode_name(const char *raw, char *out, size_t cap) {
  size_t a = 0, b = strlen(raw); while (a < b && strchr(" \t\r\n", raw[a])) a++; while (b > a && strchr(" \t\r\n", raw[b - 1])) b--;
  size_t len = b - a, li = len < 30 ? len : 30, k = 0;
  for (size_t i = a; i < b && k + 1 < cap; i++) { int c = (u8)raw[i];
    if (c >= 'a' && c <= 'z') c = shift_in(c, 'a', 26, LSHIFT[li]); else if (c >= '0' && c <= '9') c = shift_in(c, '0', 10, DSHIFT[li]);
    out[k++] = (char)c; }
  out[k] = 0;
}

// ---------------------------------------------------------------- HTTP
static int http_post(const char *body, size_t n, char **out, size_t *outn, int timeout_s) {
  *out = NULL; *outn = 0;
  if (gw_http_post) return gw_http_post(g_url, body, n, out, outn, timeout_s);
#if TARGET_OS_IPHONE
  return -1;
#else
  int in[2], o[2]; if (pipe(in) || pipe(o)) return -1;
  char tmo[16], cto[16]; snprintf(tmo, sizeof tmo, "%d", timeout_s); snprintf(cto, sizeof cto, "%d", timeout_s < 4 ? timeout_s : 4);
  char *argv[] = {"/usr/bin/curl", "-s", "-S", "--connect-timeout", cto, "-m", tmo, "-H", "Content-Type: text/plain",
                  "--data-binary", "@-", "-w", "\n%{http_code}", g_url, NULL};
  posix_spawn_file_actions_t fa; posix_spawn_file_actions_init(&fa);
  posix_spawn_file_actions_adddup2(&fa, in[0], 0); posix_spawn_file_actions_adddup2(&fa, o[1], 1);
  posix_spawn_file_actions_addclose(&fa, in[1]); posix_spawn_file_actions_addclose(&fa, o[0]);
  pid_t pid; int r = posix_spawn(&pid, argv[0], &fa, NULL, argv, environ); posix_spawn_file_actions_destroy(&fa);
  close(in[0]); close(o[1]);
  if (r) { close(in[1]); close(o[0]); return -1; }
  for (size_t w = 0; w < n;) { ssize_t k = write(in[1], body + w, n - w); if (k <= 0) break; w += (size_t)k; }   // the key goes by stdin, never argv
  close(in[1]);
  Buf b = {0}; char t[8192]; ssize_t k; while ((k = read(o[0], t, sizeof t)) > 0) bput(&b, t, (size_t)k); close(o[0]);
  int st; waitpid(pid, &st, 0);
  if (!b.p) return -1;
  char *nl = strrchr(b.p, '\n'); int code = nl ? atoi(nl + 1) : -1; if (nl) *nl = 0, b.n = (size_t)(nl - b.p);
  *out = b.p; *outn = b.n; return code ? code : -1;
#endif
}

// ---------------------------------------------------------------- state: last synced sha per (user, file, element)
typedef struct { char file[24], elem[24], sha[65]; } St;
static St *st; static int nst;
static void state_path(char *p, size_t n) { snprintf(p, n, "%s/settings-sync.state", g_run_dir); }
static void state_load(void) {
  nst = 0; char p[1200]; state_path(p, sizeof p); FILE *f = fopen(p, "r"); if (!f) return;
  char ln[256], u[40], fi[24], el[24], sh[65];
  while (fgets(ln, sizeof ln, f)) if (sscanf(ln, "%39s %23s %23s %64s", u, fi, el, sh) == 4 && !strcmp(u, g_user)) {
    st = realloc(st, (size_t)(nst + 1) * sizeof *st); snprintf(st[nst].file, 24, "%s", fi); snprintf(st[nst].elem, 24, "%s", el);
    snprintf(st[nst].sha, 65, "%s", sh); nst++; }
  fclose(f);
}
static const char *state_get(const char *file, const char *elem) {
  for (int i = 0; i < nst; i++) if (!strcmp(st[i].file, file) && !strcmp(st[i].elem, elem)) return st[i].sha; return NULL;
}
static void state_set(const char *file, const char *elem, const char *sha) {
  for (int i = 0; i < nst; i++) if (!strcmp(st[i].file, file) && !strcmp(st[i].elem, elem)) { snprintf(st[i].sha, 65, "%s", sha); return; }
  st = realloc(st, (size_t)(nst + 1) * sizeof *st); snprintf(st[nst].file, 24, "%s", file); snprintf(st[nst].elem, 24, "%s", elem);
  snprintf(st[nst].sha, 65, "%s", sha); nst++;
}
static void state_save(void) {   // other users' lines are kept as they were
  char p[1200], tp[1300]; state_path(p, sizeof p); snprintf(tp, sizeof tp, "%s.tmp", p);
  FILE *o = fopen(tp, "w"); if (!o) return;
  FILE *f = fopen(p, "r"); char ln[256], u[40];
  if (f) { while (fgets(ln, sizeof ln, f)) if (sscanf(ln, "%39s", u) == 1 && strcmp(u, g_user)) fputs(ln, o); fclose(f); }
  for (int i = 0; i < nst; i++) fprintf(o, "%s %s %s %s\n", g_user, st[i].file, st[i].elem, st[i].sha);
  fclose(o); rename(tp, p);
}

// ---------------------------------------------------------------- the XML files (one self-closing element per character)
// finds <playerDBn .../> / <playern .../> elements; returns the count, fills offsets
typedef struct { size_t a, b; char name[24]; int id; } El;
static int parse_name(const char *s, char *name, int *id) {   // s points after '<'
  int k = 0; while (k < 23 && (isalnum((u8)s[k]))) { name[k] = s[k]; k++; } name[k] = 0;
  if (s[k] != ' ' && s[k] != '/' && s[k] != '>') return 0;
  const char *d = !strncmp(name, "playerDB", 8) ? name + 8 : !strncmp(name, "player", 6) ? name + 6 : NULL;
  if (!d || !*d || strlen(d) > 9) return 0; for (const char *q = d; *q; q++) if (!isdigit((u8)*q)) return 0;
  *id = atoi(d); return 1;
}
static int elements(const char *x, El *out, int max) {
  int n = 0;
  for (const char *p = x; (p = strchr(p, '<')) && n < max; p++) {
    char name[24]; int id; if (!parse_name(p + 1, name, &id)) continue;
    const char *e = strstr(p, "/>"), *lt = strchr(p + 1, '<'); if (!e || (lt && lt < e)) continue;   // self-closing only
    if (memchr(p, '\n', (size_t)(e - p))) continue;
    out[n].a = (size_t)(p - x); out[n].b = (size_t)(e + 2 - x); snprintf(out[n].name, 24, "%s", name); out[n].id = id; n++;
  }
  return n;
}
static void root_of(const char *x, char *root, size_t cap) {
  root[0] = 0; for (const char *p = x; (p = strchr(p, '<')); p++) { if (p[1] == '?' || p[1] == '!' || p[1] == '/') continue;
    size_t k = 0; p++; while (k + 1 < cap && (isalnum((u8)p[k]) || p[k] == '_')) { root[k] = p[k]; k++; } root[k] = 0; return; }
}
static int owned(int id) { for (int i = 0; i < g_nchars; i++) if (g_chars[i] == id) return 1; return 0; }
static char *rel_of(const char *file) { static __thread char r[128]; snprintf(r, sizeof r, USER_DIR "%s", file); return r; }

// ---- the Game window's switches (the admin jo11): Settings/User/Game.ini is one ini file per folder, so it travels as one entry
// per account, <player0 TargetDrops="0" CharExp="1" ... /> (root GameOptions). Only these switches, value 0 or 1; every
// other line stays on this device and is never sent. Same code: launcher setsync_options.go, site gwsignup.py OPTIONS_RE.
#define OPT_FILE "Game.ini"
#define OPT_ELEM "player0"
#define OPT_ROOT "GameOptions"
static const char *OPT[][2] = {{"Game", "TargetDrops"}, {"Messages", "CharExp"}, {"Messages", "PetExp"}, {"Messages", "Pickup"},
                               {"Messages", "Money"}, {"Messages", "Points"}, {"Messages", "Others"}};
#define NOPT (int)(sizeof OPT / sizeof *OPT)
// the switch the ini line [p, p+n) sets (-1 = none), its value in v; sec follows the [section] lines
static int opt_line(const char *p, size_t n, char sec[32], char v[8]) {
  while (n && isspace((u8)*p)) p++, n--; while (n && isspace((u8)p[n - 1])) n--;
  if (n > 1 && *p == '[' && p[n - 1] == ']') { snprintf(sec, 32, "%.*s", (int)n - 2, p + 1); return -1; }
  const char *q = memchr(p, '=', n); if (!q) return -1;
  size_t kn = (size_t)(q - p), vn = n - kn - 1; q++;
  while (kn && isspace((u8)p[kn - 1])) kn--; while (vn && isspace((u8)*q)) q++, vn--;
  for (int i = 0; i < NOPT; i++) if (!strcasecmp(OPT[i][0], sec) && strlen(OPT[i][1]) == kn && !strncasecmp(OPT[i][1], p, kn)) {
    snprintf(v, 8, "%.*s", (int)(vn < 7 ? vn : 7), q); return i; }
  return -1;
}
// the ini text shown as a small XML text with its one element (malloc'd), for elements()
static char *opt_xml(const char *ini, size_t *n) {
  char val[NOPT] = {0}, sec[32] = "", v[8]; int any = 0;
  for (const char *p = ini; *p;) { size_t l = strcspn(p, "\n"); int k = opt_line(p, l, sec, v);
    if (k >= 0 && !val[k] && (!strcmp(v, "0") || !strcmp(v, "1"))) { val[k] = v[0]; any = 1; } p += l + (p[l] != 0); }
  Buf b = {0}; bfmt(&b, "<" OPT_ROOT ">\n");
  if (any) { bfmt(&b, "<" OPT_ELEM); for (int i = 0; i < NOPT; i++) if (val[i]) bfmt(&b, " %s=\"%c\"", OPT[i][1], val[i]); bfmt(&b, " />"); }
  bfmt(&b, "\n</" OPT_ROOT ">\n"); if (n) *n = b.n; return b.p;
}
// puts the switches of elem into the ini text x (NULL = no file yet); every other line stays as it is (malloc'd)
static char *opt_merge(const char *x, const char *elem, size_t *n) {
  const char *eol = x && *x && !strstr(x, "\r\n") ? "\n" : "\r\n"; Buf cur = {0}; bput(&cur, x ? x : "", x ? strlen(x) : 0);
  if (cur.n && cur.p[cur.n - 1] != '\n') bput(&cur, eol, strlen(eol));
  for (int k = 0; k < NOPT; k++) {
    char a0[40], a1[40], v[8], sec[32] = ""; snprintf(a0, sizeof a0, " %s=\"0\"", OPT[k][1]); snprintf(a1, sizeof a1, " %s=\"1\"", OPT[k][1]);
    int one = strstr(elem, a1) != NULL; if (!one && !strstr(elem, a0)) continue;
    size_t at = 0, len = 0, end = 0; int found = 0, have = 0;
    for (size_t p = 0; p < cur.n;) { size_t l = strcspn(cur.p + p, "\n"), nx = p + l + 1; int i = opt_line(cur.p + p, l, sec, v);
      if (i == k && !found) { found = 1; at = p; len = nx - p; }
      if (!strcasecmp(sec, OPT[k][0]) && strspn(cur.p + p, " \t\r") < l) { have = 1; end = nx; } p = nx; }
    Buf b = {0};
    if (found) { bput(&b, cur.p, at); bfmt(&b, "%s=%d%s", OPT[k][1], one, eol); bput(&b, cur.p + at + len, cur.n - at - len); }
    else if (have) { bput(&b, cur.p, end); bfmt(&b, "%s=%d%s", OPT[k][1], one, eol); bput(&b, cur.p + end, cur.n - end); }
    else { bput(&b, cur.p, cur.n); bfmt(&b, "[%s]%s%s=%d%s", OPT[k][0], eol, OPT[k][1], one, eol); }
    free(cur.p); cur = b;
  }
  *n = cur.n; return cur.p;
}
// a synced file as the element code sees it
static char *slurp_sync(const char *file, const char *path, size_t *n) {
  char *x = slurp(path, n); if (!x || strcmp(file, OPT_FILE)) return x; char *o = opt_xml(x, n); free(x); return o;
}
// some account's last sync in this folder left exactly this copy (Game.ini is shared by every account that plays here)
static int synced_by_any(const char *file, const char *elem, const char *sha) {
  char p[1200], ln[256], u[40], fi[24], el[24], sh[65]; int hit = 0; state_path(p, sizeof p); FILE *f = fopen(p, "r"); if (!f) return 0;
  while (fgets(ln, sizeof ln, f)) if (sscanf(ln, "%39s %23s %23s %64s", u, fi, el, sh) == 4 && !strcmp(fi, file) && !strcmp(el, elem) && !strcmp(sh, sha)) hit = 1;
  fclose(f); return hit;
}

// rewrite one file with the given element replaced or added; keeps the previous copy in run/settings-sync-backup/
static int put_element(const char *file, const char *root, const char *text, size_t tn) {
  char *rp = map_path(rel_of(file), 0); size_t n = 0; char *x = slurp(rp, &n); free(rp);
  const char *eol = x && strstr(x, "\r\n") ? "\r\n" : x ? "\n" : "\r\n";
  char name[24]; int id; if (tn < 3 || !parse_name(text + 1, name, &id)) { free(x); return 0; }
  Buf b = {0};
  if (!strcmp(file, OPT_FILE)) b.p = opt_merge(x, text, &b.n);
  else if (!x || !*x) {   // no file yet: the same layout the client writes
    bfmt(&b, "<?xml version=\"1.0\" encoding=\"UTF-8\" ?>%s<!--this is %s-->%s<%s>%s    ", eol, root, eol, root, eol);
    bput(&b, text, tn); bfmt(&b, "%s</%s>%s", eol, root, eol);
  } else {
    El el[64]; int ne = elements(x, el, 64), at = -1; for (int i = 0; i < ne; i++) if (!strcmp(el[i].name, name)) at = i;
    if (at >= 0) { bput(&b, x, el[at].a); bput(&b, text, tn); bput(&b, x + el[at].b, n - el[at].b); }
    else {   // before the closing root tag
      char close[64]; snprintf(close, sizeof close, "</%s>", root); char *c = NULL;
      for (char *q = strstr(x, close); q; q = strstr(q + 1, close)) c = q;
      if (!c) { for (char *q = strstr(x, "</"); q; q = strstr(q + 1, "</")) c = q; }
      if (!c) { free(x); free(b.p); return 0; }
      bput(&b, x, (size_t)(c - x)); bput(&b, "    ", 4); bput(&b, text, tn); bput(&b, eol, strlen(eol)); bput(&b, c, n - (size_t)(c - x));
    }
  }
  char *wp = map_path(rel_of(file), 1), tp[4300], bk[1300];
  if (x) { snprintf(bk, sizeof bk, "%s/settings-sync-backup", g_run_dir); mkdir(bk, 0755);
    snprintf(bk, sizeof bk, "%s/settings-sync-backup/%s", g_run_dir, file); FILE *f = fopen(bk, "wb"); if (f) { fwrite(x, 1, n, f); fclose(f); } }
  snprintf(tp, sizeof tp, "%s.sync-tmp", wp); FILE *f = fopen(tp, "wb"); int ok = 0;
  if (f) { ok = fwrite(b.p, 1, b.n, f) == b.n; ok &= fclose(f) == 0; if (ok) ok = rename(tp, wp) == 0; else unlink(tp); }
  free(wp); free(x); free(b.p); return ok;
}


// ---------------------------------------------------------------- SKILL-BAR GUARD (23 Dec 2026)
// A Skill.xml element the client cannot read crashes it when the character enters the world, and a synced element reaches
// every computer at login. Two shapes crash (rig, client 1.5.34): no ritem attribute (GodsWar.exe+0x2ebf80), and a
// skillN / rskill id that is not a section of the client's Magic.ini (+0x265372). Every time the game opens Skill.xml to
// read it (after the login pull), the file is repaired in place: ritem="-1" added, unknown skill ids emptied to -1; the file
// as it was goes to run/settings-sync-backup/Skill.xml.unreadable. A readable file is never rewritten. The same rule is in
// the player site (gwsignup.py) and the launcher (setsync_skill.go).
// 0.8.28: the ids are those of the Magic.ini in the client folder, read at every repair: the client that is installed now
// decides, also after an update or a way back. The list below only when that file cannot be used; tools/skill_ids.py --check
// keeps it and the other two equal to the newest Magic.ini.
static const int SKILL_RANGES[][2] = {
  {0,104}, {250,364}, {500,609}, {750,874}, {2000,2095}, {2100,2194}, {2200,2289}, {2300,2372}, {2400,2471},
  {2500,2571}, {2600,2671}, {2700,2771}, {2780,2783}, {2800,2886}, {2900,2998}, {3000,3005}, {3025,3039},
  {3050,3050}, {3060,3065}, {3100,3112}, {3120,3132}, {4500,4502}, {4510,4511}, {4520,4521}, {4530,4531},
  {4600,4603}, {4610,4617}, {4620,4633}, {4640,4646}, {4650,4650}, {4660,4660}, {4670,4670}, {4680,4680},
  {4690,4690}, {4695,4695}, {4700,4700}, {4710,4710}, {4720,4721}, {4730,4735}, {4740,4765}, {4798,4813},
  {4820,4829}, {4850,4889}, {4901,4904}, {4910,4915}, {5000,5008}, {5100,5141}, {5149,5150}, {5160,5165}, {5200,5221},
  {5300,5303}, {5400,5417}, {5500,5506}, {5510,5554}, {5560,5569}, {5600,5613}, {5622,5631}, {5960,5963}};
#define SKILL_ID_MAX 1000000
#define SKILL_FILE_MIN 1000   // fewer sections, or no [0]: a broken or half-written file, not a client's (the smallest has 1,688)
// section numbers of a Magic.ini (UTF-16 with a byte order mark, or plain bytes) -> a bit map, NULL = not usable
static u8 *magic_ids(const char *x, size_t n) {
  const u8 *p = (const u8 *)x; int step = 1, lo = 0, hi = -1; size_t i = 0;
  if (n >= 2 && ((p[0] == 0xff && p[1] == 0xfe) || (p[0] == 0xfe && p[1] == 0xff))) { if (n & 1) return NULL; step = 2; lo = p[0] == 0xfe; hi = !lo; i = 2; }
  u8 *m = calloc(1, SKILL_ID_MAX / 8 + 1); int cnt = 0, st = 1, dg = 0; long v = 0;   // st: 0 = inside a line, 1 = at its start, 2 = after "["
  for (; i + (size_t)step <= n; i += (size_t)step) {
    int c = hi >= 0 && p[i + (size_t)hi] ? '?' : p[i + (size_t)lo];
    if (c == '\n') st = 1;
    else if (st == 1) { st = c == '[' ? 2 : 0; v = 0; dg = 0; }
    else if (st == 2) {
      if (c >= '0' && c <= '9' && dg < 6) { v = v * 10 + c - '0'; dg++; }
      else { if (c == ']' && dg && !(m[v >> 3] >> (v & 7) & 1)) { m[v >> 3] |= (u8)(1 << (v & 7)); cnt++; } st = 0; }
    }
  }
  if (cnt < SKILL_FILE_MIN || !(m[0] & 1)) { free(m); return NULL; }
  return m;
}
static u8 *skill_ids;   // of the installed client; set by skill_file_repair for its run, NULL = the list
static int skill_known(long v) {
  if (skill_ids) return v >= 0 && v < SKILL_ID_MAX && (skill_ids[v >> 3] >> (v & 7) & 1);
  for (size_t i = 0; i < sizeof SKILL_RANGES / sizeof SKILL_RANGES[0]; i++) if (v >= SKILL_RANGES[i][0] && v <= SKILL_RANGES[i][1]) return 1;
  return 0;
}
// one element text [e, e + n) -> appended to b, repaired; returns the number of changes
int skill_bar_repair(const char *e, size_t n, Buf *b) {
  int ch = 0, has_ritem = 0; size_t i = 0;
  while (i < n) {
    const char *p = e + i; size_t k = 0;
    if (*p == ' ' && (i + 7 < n) && (!strncmp(p + 1, "skill", 5) || !strncmp(p + 1, "rskill", 6))) {
      k = 1 + (p[1] == 'r' ? 6 : 5); int digits = 0; while (i + k < n && isdigit((u8)p[k])) { k++; digits++; }
      int is_slot = p[1] == 'r' ? digits == 0 : (digits >= 1 && digits <= 3);
      if (is_slot && i + k + 2 < n && p[k] == '=' && p[k + 1] == '"') {
        size_t v0 = k + 2, v1 = v0; while (i + v1 < n && p[v1] != '"') v1++;
        char num[16]; size_t vl = v1 - v0; int numeric = vl > 0 && vl < 11;
        for (size_t j = 0; numeric && j < vl; j++) if (!(isdigit((u8)p[v0 + j]) || (j == 0 && p[v0] == '-' && vl > 1))) numeric = 0;
        if (numeric && i + v1 < n) {
          memcpy(num, p + v0, vl); num[vl] = 0; long v = strtol(num, NULL, 10);
          if (v != -1 && !skill_known(v)) { bput(b, p, v0); bput(b, "-1", 2); i += v1; ch++; continue; }
        }
      }
      bput(b, p, k); i += k; continue;
    }
    if (!strncmp(p, " ritem=\"", 8) && i + 8 <= n) has_ritem = 1;
    if (i + 2 == n && !strncmp(p, "/>", 2) && !has_ritem) {
      while (b->n && b->p[b->n - 1] == ' ') b->n--;
      bput(b, " ritem=\"-1\" />", 13); ch++; i = n; break;
    }
    bput(b, p, 1); i++;
  }
  return ch;
}
static void skill_file_repair(void) {
  char *rp = map_path(rel_of("Skill.xml"), 0); size_t n = 0; char *x = slurp(rp, &n); free(rp);
  if (!x || !n) { free(x); return; }
  rp = map_path("Localization/en_us/Settings/Sys/Magic.ini", 0); size_t mn = 0; char *mx = slurp(rp, &mn); free(rp);
  skill_ids = mx ? magic_ids(mx, mn) : NULL; free(mx); if (!skill_ids) gw_log("SYNC: no usable Magic.ini, skill ids from the built-in list");
  El el[64]; int ne = elements(x, el, 64), ch = 0; Buf b = {0}; size_t last = 0;
  for (int i = 0; i < ne; i++) {
    Buf t = {0}; int k = skill_bar_repair(x + el[i].a, el[i].b - el[i].a, &t);
    if (k) { bput(&b, x + last, el[i].a - last); bput(&b, t.p, t.n); last = el[i].b; ch += k; }
    free(t.p);
  }
  free(skill_ids); skill_ids = NULL;
  if (!ch) { free(x); free(b.p); return; }
  bput(&b, x + last, n - last);
  char bk[1300]; snprintf(bk, sizeof bk, "%s/settings-sync-backup", g_run_dir); mkdir(bk, 0755);
  snprintf(bk, sizeof bk, "%s/settings-sync-backup/Skill.xml.unreadable", g_run_dir); FILE *f = fopen(bk, "wb"); if (f) { fwrite(x, 1, n, f); fclose(f); }
  char *wp = map_path(rel_of("Skill.xml"), 1), tp[4300]; snprintf(tp, sizeof tp, "%s.guard-tmp", wp); int ok = 0;
  if ((f = fopen(tp, "wb"))) { ok = fwrite(b.p, 1, b.n, f) == b.n; ok &= fclose(f) == 0; if (ok) ok = rename(tp, wp) == 0; else unlink(tp); }
  gw_log("SYNC: Skill.xml had %d unreadable skill-bar entries: %s (old copy: %s)", ch, ok ? "repaired" : "NOT repaired", bk);
  free(wp); free(x); free(b.p);
}

// ---------------------------------------------------------------- one request
static void put_line(Buf *b, const char *file, const El *e, const char *x, time_t mtime, const char *root) {
  const char *base = state_get(file, e->name); size_t tn = e->b - e->a; char *enc = malloc(tn * 4 / 3 + 8); b64enc(x + e->a, tn, enc);
  bfmt(b, "put %s %s %lld %s %s ", file, e->name, (long long)mtime, base ? base : "-", root[0] ? root : "Settings");
  bput(b, enc, strlen(enc)); bput(b, "\n", 1); free(enc);
}
typedef struct { char file[24], elem[24], sha[65]; } Sent;
// push=0: pull and merge. push=1: push changed elements (and note what the server now has)
static pthread_mutex_t sync_mu = PTHREAD_MUTEX_INITIALIZER;   // one request at a time (state + files); held throughout
static int sync_once_(int push, int timeout_s);
static int sync_once(int push, int timeout_s) {
  pthread_mutex_lock(&sync_mu); if (!push) state_load(); int r = sync_once_(push, timeout_s); pthread_mutex_unlock(&sync_mu); return r;
}
static int chars_only;   // a pull that only learns the character list (a retry after a failed login pull): files untouched
static int sync_once_(int push, int timeout_s) {
  pthread_mutex_lock(&mu); if (!g_have_account) { pthread_mutex_unlock(&mu); return 0; }
  char user[40], key[33]; snprintf(user, sizeof user, "%s", g_user); snprintf(key, sizeof key, "%s", g_key); pthread_mutex_unlock(&mu);
  Buf b = {0}; bfmt(&b, "user %s\nkey %s\n", user, key);
  Sent *sent = NULL; int nsent = 0;
  if (push && !g_nchars) {   // the login pull failed (site down, slow network): learn the account's characters first
    free(b.p); chars_only = 1; int ok = sync_once_(0, timeout_s); chars_only = 0;
    if (!ok || !g_nchars) { gw_log("SYNC push: skipped (the account's character list is not known yet)"); return 0; }
    b = (Buf){0}; bfmt(&b, "user %s\nkey %s\n", user, key);
  }
  if (push) {
    for (int fi = 0; fi < NFILES; fi++) {
      char *rp = map_path(rel_of(FILES[fi]), 0); size_t n = 0; char *x = slurp_sync(FILES[fi], rp, &n); struct stat sb; time_t mt = stat(rp, &sb) ? 0 : sb.st_mtime; free(rp);
      if (!x) continue; char root[48]; root_of(x, root, sizeof root);
      El el[64]; int ne = elements(x, el, 64);
      for (int i = 0; i < ne; i++) {
        if (!owned(el[i].id) && !(!strcmp(FILES[fi], OPT_FILE) && !strcmp(el[i].name, OPT_ELEM))) continue;   // another account's character on this computer
        char sh[65]; sha_hex(x + el[i].a, el[i].b - el[i].a, sh); const char *last = state_get(FILES[fi], el[i].name);
        if (last && !strcmp(last, sh)) continue;
        put_line(&b, FILES[fi], &el[i], x, mt, root);
        sent = realloc(sent, (size_t)(nsent + 1) * sizeof *sent); snprintf(sent[nsent].file, 24, "%s", FILES[fi]);
        snprintf(sent[nsent].elem, 24, "%s", el[i].name); snprintf(sent[nsent].sha, 65, "%s", sh); nsent++;
      }
      free(x);
    }
    if (!nsent) { free(b.p); gw_log("SYNC push: nothing changed"); return 1; }
  }
  char *resp = NULL; size_t rn = 0; int code = http_post(b.p, b.n, &resp, &rn, timeout_s);
  memset(b.p, 0, b.n); free(b.p);   // the key
  if (code != 200 || !resp) { gw_log("SYNC %s: failed (HTTP %d)", push ? "push" : "pull", code); free(resp); free(sent); return 0; }
  int applied = 0, kept = 0, same = 0, items = 0, oks = 0, stale = 0, nch = 0, chars[MAXCH];
  for (char *ln = strtok(resp, "\n"); ln; ln = strtok(NULL, "\n")) {
    if (!strncmp(ln, "chars", 5)) { for (char *t = ln + 5; *t && nch < MAXCH;) { while (*t == ' ') t++; if (!*t) break; chars[nch++] = atoi(t); while (*t && *t != ' ') t++; } continue; }
    char file[48], elem[32], sha[72], root[48], st_[16]; long long at = 0;
    if (!strncmp(ln, "put ", 4) && sscanf(ln + 4, "%47s %31s %15s", file, elem, st_) == 3) {
      for (int i = 0; i < nsent; i++) if (!strcmp(sent[i].file, file) && !strcmp(sent[i].elem, elem)) {
        if (!strcmp(st_, "ok") || !strcmp(st_, "same")) { state_set(file, elem, sent[i].sha); oks++; }
        else if (!strcmp(st_, "stale")) stale++; }
      continue;
    }
    int off = 0; if (push || chars_only || strncmp(ln, "item ", 5) || sscanf(ln + 5, "%47s %31s %lld %71s %47s %n", file, elem, &at, sha, root, &off) < 5 || !off) continue;
    items++;
    int fi = -1; for (int i = 0; i < NFILES; i++) if (!strcmp(FILES[i], file)) fi = i; if (fi < 0) continue;
    size_t tn = 0; char *text = b64dec(ln + 5 + off, &tn); if (!text) continue;
    char *rp = map_path(rel_of(file), 0); size_t n = 0; char *x = slurp_sync(file, rp, &n); struct stat sb; time_t mt = stat(rp, &sb) ? 0 : sb.st_mtime; free(rp);
    El el[64]; int ne = x ? elements(x, el, 64) : 0, at_i = -1; for (int i = 0; i < ne; i++) if (!strcmp(el[i].name, elem)) at_i = i;
    char lsh[65] = ""; if (at_i >= 0) sha_hex(x + el[at_i].a, el[at_i].b - el[at_i].a, lsh);
    const char *last = state_get(file, elem);
    if (at_i >= 0 && !strcmp(lsh, sha)) { state_set(file, elem, sha); same++; }
    else if (at_i < 0 || (!strcmp(file, OPT_FILE) && (!last || synced_by_any(file, elem, lsh))) || (last && !strcmp(last, lsh)) || (long long)mt <= at) {   // local unchanged since the last sync, or older
      if (put_element(file, root, text, tn)) { state_set(file, elem, sha); applied++; } }
    else kept++;   // changed here after the server's copy: pushed later, newer wins
    free(x); free(text);
  }
  free(resp); free(sent);
  pthread_mutex_lock(&mu); if (nch) { g_nchars = nch; memcpy(g_chars, chars, sizeof chars); }
  // SAVE-NOW: a change kept here (saved on this device, never uploaded: e.g. the iPhone app ended before its upload) goes
  // up now instead of waiting for the next save
  if (!push && kept && !exited) { g_dirty = 1; g_dirty_at = time(NULL); }
  pthread_mutex_unlock(&mu);
  state_save();
  if (push) gw_log("SYNC push: %d sent, %d stored, %d refused (server copy newer)", nsent, oks, stale);
  else if (chars_only) gw_log("SYNC pull (character list only): %d characters", nch);
  else gw_log("SYNC pull: %d characters, %d elements on the server: %d applied, %d already the same, %d newer here (kept)", nch, items, applied, same, kept);
  return 1;
}

// ---------------------------------------------------------------- worker: pull after login, debounced pushes
static void *worker(void *u) {
  (void)u;
  pthread_mutex_lock(&mu);
  for (;;) {
    if (g_pull_pending) {
      pthread_mutex_unlock(&mu); int ok = sync_once(0, 6); pthread_mutex_lock(&mu);
      g_pull_pending = 0; g_pull_ok = ok; pthread_cond_broadcast(&cv); continue;
    }
    if (g_dirty && !exited && time(NULL) >= g_dirty_at + 3) {
      g_dirty = 0; pthread_mutex_unlock(&mu); sync_once(1, 8); pthread_mutex_lock(&mu); continue;
    }
    struct timespec ts = {time(NULL) + 1, 0}; pthread_cond_timedwait(&cv, &mu, &ts);
  }
  return NULL;
}

static void (*prev_exit_hook)(int, int);
static void final_push(void) {
  pthread_mutex_lock(&mu); int go = g_have_account && !exited; exited = 1; g_dirty = 0; pthread_mutex_unlock(&mu);
  if (go) { sync_once(1, 5); fflush(LOG); }   // waits for a push the worker may be running (sync_mu)
}
static void on_exit_hook(int code, int fault) { final_push(); if (prev_exit_hook) prev_exit_hook(code, fault); }

static int disabled(void) {
  if (g_disabled < 0) { const char *e = getenv("GW_SYNC"); char p[1200]; snprintf(p, sizeof p, "%s/settings-sync.off", g_run_dir); struct stat sb;
    g_disabled = (e && !strcmp(e, "0")) || !stat(p, &sb); if (g_disabled) gw_log("SYNC: off"); }
  return g_disabled;
}

// STAY-SIGNED-IN (17 Dec 2026): the game's own login frame (opcode 1) -> account name and the md5 of the password as 32
// lowercase hex characters. 1 = it is one. Used by setsync_on_frame and by net.c's gw_net_hook (iOS sign-in, memory only).
int setsync_login_frame(const u8 *f, u32 n, char *name, size_t ncap, char key[33]) {
  if (n < 72 || (f[2] | f[3] << 8) != 1) return 0;
  u32 len = f[0] | (u32)f[1] << 8; if (len < 72 || len > 1024) return 0;
  char raw[33]; memcpy(raw, f + 4, 32); raw[32] = 0; memcpy(key, f + 36, 32); key[32] = 0;
  for (int i = 0; i < 32; i++) if (!isxdigit((u8)key[i]) || isupper((u8)key[i])) return 0;   // not the md5 form: skip
  decode_name(raw, name, ncap); return name[0] && !strchr(name, ' ');
}

// net.c: the plain text of a frame the game is sending on socket fd (first bytes of it)
void setsync_on_frame(int fd, const u8 *f, u32 n) {
  if (n < 72 || (f[2] | f[3] << 8) != 1 || disabled()) return;
  char name[40], key[33];
  if (!setsync_login_frame(f, n, name, sizeof name, key)) return;
  struct sockaddr_in a; socklen_t al = sizeof a; char url[512] = "";
  const char *ov = getenv("GW_SYNC_URL");
  if (ov && *ov) snprintf(url, sizeof url, "%s", ov);
  else if (!getpeername(fd, (struct sockaddr *)&a, &al) && !strcmp(inet_ntoa(a.sin_addr), GW_LIVE_IP) && ntohs(a.sin_port) == 6999)
    snprintf(url, sizeof url, "%s", LIVE_URL);
  if (!url[0]) { gw_log("SYNC: not the live server and no GW_SYNC_URL: off"); return; }
  pthread_mutex_lock(&mu);
  if (g_have_account && strcmp(g_user, name)) { g_nchars = 0; }   // another account in this window
  snprintf(g_user, sizeof g_user, "%s", name); snprintf(g_key, sizeof g_key, "%s", key); snprintf(g_url, sizeof g_url, "%s", url);
  g_have_account = 1; g_pull_pending = 1; g_pull_ok = 0;
  if (!g_worker) { g_worker = 1; pthread_t t; pthread_create(&t, NULL, worker, NULL); pthread_detach(t); }
  if (!g_hooked) { g_hooked = 1; extern void (*gw_exit_hook)(int, int); prev_exit_hook = gw_exit_hook; gw_exit_hook = on_exit_hook; atexit(final_push); }
  pthread_cond_broadcast(&cv); pthread_mutex_unlock(&mu);
  gw_log("SYNC: login seen, pulling settings for this account");
}

static time_t skill_read_at;   // SAVE-NOW (below): when the game last read Skill.xml (0 = not in a world since start)
// k32.c: the game opens a file. A read of a synced file waits for the pull (at most 6 s); a write marks a push.
static volatile int save_req;   // SAVE-NOW: a save was asked for (setsync_request_save)
static int in_save;            // SAVE-NOW: our own save is running (its re-reads are not a world entry)
void setsync_on_open(const char *gp, int wr) {
  const char *s = gp; for (const char *q = gp; *q; q++) if (*q == '/' || *q == '\\') s = q + 1;
  if (!wr && !in_save && !strcasecmp(s, "Skill.xml")) skill_read_at = time(NULL);   // SAVE-NOW: the game has loaded this character's bar
  int guard = !wr && !in_save && !strcasecmp(s, "Skill.xml");   // SKILL-BAR GUARD: repair before the game reads it
  if (!g_have_account) { if (guard) skill_file_repair(); return; }
  int ours = 0; for (int i = 0; i < NFILES; i++) if (!strcasecmp(s, FILES[i])) ours = 1;
  if (!ours) return;
  pthread_mutex_lock(&mu);
  if (wr) { g_dirty = 1; g_dirty_at = time(NULL); pthread_cond_broadcast(&cv); }
  else if (g_pull_pending) {
    struct timespec ts = {time(NULL) + 6, 0}; gw_log("SYNC: %s waits for the pull", s);
    while (g_pull_pending) if (pthread_cond_timedwait(&cv, &mu, &ts) == ETIMEDOUT) break;
  }
  pthread_mutex_unlock(&mu);
  if (guard) { pthread_mutex_lock(&sync_mu); skill_file_repair(); pthread_mutex_unlock(&sync_mu); }
}

#ifdef GW_RUN_RESET
// iOS in-place restart (core.c gw_run_reset): the old run's exit hook made its final push and set `exited`; the new run
// pushes again. The account and the characters of the last pull stay (the same player logs in again).
void setsync_new_run(void) { pthread_mutex_lock(&mu); exited = 0; g_dirty = 0; g_disabled = -1; skill_read_at = 0; save_req = 0; pthread_mutex_unlock(&mu); }
#endif

// ---------------------------------------------------------------- SAVE-NOW (21 Dec 2026, the admin: "i have to always put my skills
// in again"). The game writes Skill.xml and the other per-character files only at System > Quit (CGame cleanup at 0x469d00,
// called by the quit path at 0x4c1a60 with this = 0x15a47f0). Closing the Mac window, Cmd+Q, or an iPhone app that iOS
// suspends and later kills never get there, so the bar was neither kept on the device nor synced. The host now runs the
// same save calls itself, on the game thread between frames (user.c peek), while a character is in the world:
//   every AUTOSAVE_S seconds, when the Mac window closes / Cmd+Q (setsync_save_before_exit), and when the iPhone app goes
//   to the background (setsync_request_save). The writes then reach the server through the normal debounced push.
// The calls are read from the exe's own code (the eight calls at 0x469d30..0x469d7a are checked byte for byte, the rel32
// targets decoded), so another exe build just turns this off ("SYNC: save-now unavailable"). GW_AUTOSAVE=0 turns it off.
// Safety: only after the game read Skill.xml at least SAVE_SETTLE_S seconds ago with a main player present (0x1575eac),
// so the bar is never saved before it was loaded (that would write an empty bar over the real one).
#define AUTOSAVE_S 90
#define SAVE_SETTLE_S 8
static int save_ok = -1;   // -1 not checked, 0 unavailable, 1 ready
static u32 sv_this, sv_skill, sv_af_get, sv_af, sv_mv_get, sv_mv, sv_bag_get, sv_bag, sv_rot, sv_pm_get, sv_pm, sv_st_get, sv_st;
static int save_gen_req, save_gen_done; static time_t last_save;
static u32 rel(u32 at) { return at + 5 + r32(at + 1); }   // target of the e8 rel32 call at `at`
static int save_check(void) {
  if (save_ok >= 0) return save_ok;
  const char *e = getenv("GW_AUTOSAVE"); if (e && !strcmp(e, "0")) { gw_log("SYNC: save-now off (GW_AUTOSAVE=0)"); return save_ok = 0; }
  // 469d30: xor ebx,ebx; push ebx; push ebx; call SKILL; add esp,8; call AF_GET; mov ecx,eax; call AF; call MV_GET; push eax;
  // call MV; call BAG_GET; push eax; call BAG; push esi; call ROT; call PM_GET; push eax; call PM; call ST_GET; push eax; call ST;
  // cmp [esi+44h],ebx       and the caller 4c1a55: mov ecx,THIS; mov [1576370h],ebx; call 469d00
  static const struct { u32 off; u8 b[4]; int n; } pat[] = {
    {0x00, {0x33, 0xdb, 0x53, 0x53}, 4}, {0x04, {0xe8}, 1}, {0x09, {0x83, 0xc4, 0x08, 0xe8}, 4}, {0x11, {0x8b, 0xc8, 0xe8}, 3},
    {0x18, {0xe8}, 1}, {0x1d, {0x50, 0xe8}, 2}, {0x23, {0xe8}, 1}, {0x28, {0x50, 0xe8}, 2}, {0x2e, {0x56, 0xe8}, 2},
    {0x34, {0xe8}, 1}, {0x39, {0x50, 0xe8}, 2}, {0x3f, {0xe8}, 1}, {0x44, {0x50, 0xe8}, 2}, {0x4a, {0x39, 0x5e, 0x44}, 3}};
  const u32 B = 0x469d30;
  int good = 1; for (size_t i = 0; i < sizeof pat / sizeof *pat; i++) if (memcmp(P(B + pat[i].off), pat[i].b, (size_t)pat[i].n)) good = 0;
  if (good && (r8(0x4c1a55) != 0xb9 || r8(0x4c1a60) != 0xe8 || rel(0x4c1a60) != 0x469d00)) good = 0;
  if (!good) { gw_log("SYNC: save-now unavailable (this exe's quit-time save code differs)"); return save_ok = 0; }
  sv_this = r32(0x4c1a56);
  sv_skill = rel(B + 0x04); sv_af_get = rel(B + 0x0c); sv_af = rel(B + 0x13); sv_mv_get = rel(B + 0x18); sv_mv = rel(B + 0x1e);
  sv_bag_get = rel(B + 0x23); sv_bag = rel(B + 0x29); sv_rot = rel(B + 0x2f); sv_pm_get = rel(B + 0x34); sv_pm = rel(B + 0x3a);
  sv_st_get = rel(B + 0x3f); sv_st = rel(B + 0x45);
  for (u32 *t = &sv_skill; t <= &sv_st; t++) if (*t < 0x401000 || *t >= 0x800000) { gw_log("SYNC: save-now unavailable (odd call target)"); return save_ok = 0; }
  gw_log("SYNC: save-now ready (game object %08x)", sv_this);
  return save_ok = 1;
}
static int in_world_settled(void) {
  return skill_read_at && r32(0x1575eac) && time(NULL) >= skill_read_at + SAVE_SETTLE_S;
}
// Guard: a save must never empty a bar that had skills (e.g. a save while a map loads and the bar is not built yet).
// Counts the set slots (skillN / itemN not "-1") of the element <tag ...> in x; -1 = no such element.
static int bar_slots(const char *x, const char *tag, size_t tl) {
  for (const char *p = x; (p = strstr(p, "<playerDB")); p++) {
    if (strncmp(p, tag, tl) || (p[tl] != ' ' && p[tl] != '>' && p[tl] != '/')) continue;   // whole name: playerDB1 is not playerDB15
    const char *e = strchr(p, '>'); if (!e) return -1; int set = 0;
    for (const char *q = p; q < e && (q = strstr(q, "=\"")) && q < e; q += 2) {
      const char *k = q; while (k > p && (k[-1] >= '0' && k[-1] <= '9')) k--;
      if (k < q && k - 5 >= p && (!strncmp(k - 5, "skill", 5) || !strncmp(k - 4, "item", 4)) && strncmp(q + 2, "-1\"", 3)) set++;   // numbered slots only (skillN / itemN)
    }
    return set;
  }
  return -1;
}
static void skill_guard(char *before, size_t bn) {   // after the Skill.xml save: put the old file back if a bar went empty
  if (!before) return;
  char *rp = map_path(rel_of("Skill.xml"), 0); size_t an = 0; char *after = slurp(rp, &an); int restore = 0;
  if (after) for (const char *p = before; (p = strstr(p, "<playerDB")); p++) {
    size_t tl = strcspn(p, " >"); char tag[48]; if (tl >= sizeof tag) continue; memcpy(tag, p, tl); tag[tl] = 0;
    int b = bar_slots(before, tag, tl), a = bar_slots(after, tag, tl);
    if (b > 0 && a == 0) { gw_log("SYNC: the save emptied %s's skill bar (%d slots before): old Skill.xml kept", tag + 1, b); restore = 1; }
  }
  if (restore) { char tp[1300]; snprintf(tp, sizeof tp, "%s.guard-tmp", rp); FILE *f = fopen(tp, "wb");
    if (f && fwrite(before, 1, bn, f) == bn && fclose(f) == 0) rename(tp, rp); else { if (f) fclose(f); unlink(tp); } }
  free(after); free(rp); free(before);
}
// the game thread (peek), between frames: the same calls as the quit-time save, in the same order
static void save_now(const char *why) {
  gw_log("SYNC: saving this character's settings (%s)", why); in_save = 1;
  char *rp = map_path(rel_of("Skill.xml"), 0); size_t bn = 0; char *before = slurp(rp, &bn); free(rp);
  gcall(sv_skill, 2, 0, 0);                                    // Skill.xml (skill bars)
  skill_guard(before, bn);
  gcall_this(sv_af, gcall(sv_af_get, 0), 0);                    // AutoFightSet.xml
  gcall(sv_mv, 1, gcall(sv_mv_get, 0));                         // MapViewSet.xml
  gcall(sv_bag, 1, gcall(sv_bag_get, 0));                       // BagSet.xml
  gcall(sv_rot, 1, sv_this);                                    // RotationMapSet.xml
  gcall(sv_pm, 1, gcall(sv_pm_get, 0));                         // PersonalMsgSet.xml
  gcall(sv_st, 1, gcall(sv_st_get, 0));                         // StallSet.xml
  last_save = time(NULL); in_save = 0;
}
static void save_req_done(void) { save_req = 0; pthread_mutex_lock(&mu); save_gen_done = save_gen_req; pthread_cond_broadcast(&cv); pthread_mutex_unlock(&mu); }
static int save_posted; static time_t save_posted_at;
// user.c peek(), every frame: 1 = post GW_MSG_SAVE now. The save itself runs when the game dispatches that message
// (setsync_on_save_msg: DispatchMessage is a coroutine shim, so the host may call into the game there; peek is not).
int setsync_tick(void) {
  static time_t last_check; time_t now = time(NULL);
  int req = save_req;
  if (!req && now == last_check) return 0;
  last_check = now;
  if (save_posted) { if (now < save_posted_at + 5) return 0; save_posted = 0; }   // never dispatched: give up on that one
  if (skill_read_at && !r32(0x1575eac)) { skill_read_at = 0; gw_log("SYNC: no character in the world: saves wait for the next world entry"); }
  int due = in_world_settled() && (req || now >= (last_save > skill_read_at ? last_save : skill_read_at) + AUTOSAVE_S);
  if (due && save_check()) { save_posted = 1; save_posted_at = now; return 1; }
  if (req) save_req_done();   // nothing to save (not in the world, or this exe has no known save code)
  return 0;
}
// user.c dispatch(): the game dispatched GW_MSG_SAVE
void setsync_on_save_msg(void) {
  int req = save_req; save_posted = 0;
  if (in_world_settled() && save_check()) {
    save_now(req ? "asked" : "every few minutes");
    // asked for (iPhone to the background, Mac window closing): upload straight away, not after the usual 3 s settle,
    // because iOS may suspend the app within a second or two
    if (req) { pthread_mutex_lock(&mu); if (g_dirty) g_dirty_at = 0; pthread_cond_broadcast(&cv); pthread_mutex_unlock(&mu); }
  }
  if (req) save_req_done();
}
// any thread but the game's: ask for a save at the next frame (iOS: going to the background)
void setsync_request_save(void) { pthread_mutex_lock(&mu); save_gen_req++; save_req = 1; pthread_mutex_unlock(&mu); }
// the Mac app shell (window closed, Cmd+Q): save, then the caller exits (atexit final_push uploads). Waits at most ms.
void setsync_save_before_exit(int ms) {
  pthread_mutex_lock(&mu); int want = ++save_gen_req; save_req = 1;
  struct timespec ts; clock_gettime(CLOCK_REALTIME, &ts); ts.tv_sec += ms / 1000; ts.tv_nsec += (long)(ms % 1000) * 1000000L;
  if (ts.tv_nsec >= 1000000000L) { ts.tv_sec++; ts.tv_nsec -= 1000000000L; }
  while (save_gen_done < want) if (pthread_cond_timedwait(&cv, &mu, &ts) == ETIMEDOUT) { gw_log("SYNC: save before exit timed out"); break; }
  pthread_mutex_unlock(&mu);
}
// scripted test "appclose" (user.c): 1 once no asked-for save is pending
int setsync_save_idle(void) { return !save_req; }
