// WS2_32 on host BSD sockets. Net.dll (guest) calls these by ordinal (winsock 1.1 numbering).
// SOCKET values handed to the guest are host fd + SOCK_BASE. Every call is logged when GW_NETLOG=1.
#include "gw.h"
#include <sys/socket.h>
#include <sys/ioctl.h>
#include <sys/select.h>
#include <netinet/in.h>
#include <netinet/tcp.h>
#include <arpa/inet.h>
#include <netdb.h>
#include <fcntl.h>
#include <unistd.h>
#include <errno.h>
#include <poll.h>
#include <pthread.h>

#define SOCK_BASE 0x400u
#define INVALID_SOCKET 0xFFFFFFFFu
#define SOCKET_ERROR 0xFFFFFFFFu
static int netlog = -1;
static u32 wsa_err;
static int nl(void) { if (netlog < 0) netlog = getenv("GW_NETLOG") ? atoi(getenv("GW_NETLOG")) : 1; return netlog; }
static int sfd(u32 s) { return s >= SOCK_BASE && s < SOCK_BASE + 65536 ? (int)(s - SOCK_BASE) : -1; }
static u32 map_errno(int e) {
  switch (e) {
    case EWOULDBLOCK: case EINPROGRESS: return 10035;  // WSAEWOULDBLOCK (connect in progress too, like Windows)
    case EALREADY: return 10037; case ENOTSOCK: case EBADF: return 10038; case EMSGSIZE: return 10040;
    case EADDRINUSE: return 10048; case EADDRNOTAVAIL: return 10049; case ENETDOWN: return 10050; case ENETUNREACH: return 10051;
    case ECONNABORTED: return 10053; case ECONNRESET: case EPIPE: return 10054; case ENOBUFS: return 10055; case EISCONN: return 10056;
    case ENOTCONN: return 10057; case ETIMEDOUT: return 10060; case ECONNREFUSED: return 10061; case EHOSTUNREACH: return 10065;
    case EINVAL: return 10022; case EINTR: return 10004; default: return 10022 + 0 * e;
  }
}
static u32 fail(void) { wsa_err = map_errno(errno); set_last_error(wsa_err); return SOCKET_ERROR; }
static int g2h_addr(u32 ga, int glen, struct sockaddr_in *h) {
  memset(h, 0, sizeof *h); if (!ga || glen < 8) return -1;
  h->sin_len = sizeof *h; h->sin_family = AF_INET; memcpy(&h->sin_port, P(ga + 2), 2); memcpy(&h->sin_addr, P(ga + 4), 4); return 0;
}
static void h2g_addr(const struct sockaddr_in *h, u32 ga, u32 glenp) {
  if (!ga) return; u8 b[16] = {0}; b[0] = AF_INET; memcpy(b + 2, &h->sin_port, 2); memcpy(b + 4, &h->sin_addr, 4);
  u32 n = glenp ? r32(glenp) : 16; if (n > 16) n = 16; memcpy(P(ga), b, n); if (glenp) w32(glenp, 16);
}
// ---- keep-alive while the game thread waits for a data pack (iOS, net_keepalive) ----
// The game's TCP stream is XORed with a 256-byte keystream whose position runs over every byte of the connection
// (server Protocol/PacketCipher.cs: HashOne ^ HashTwo). The host tracks each socket's position, remembers the client's
// own Ping frame (8 bytes, opcode 10015, sent every few seconds), and while net_keepalive(1) is on replays that exact
// frame every 15 s, encrypted at the wire position. From then on every byte the client sends is moved from its own
// keystream position to the wire position (x ^ K[client] ^ K[wire]), so the server's cipher stays in step. Nothing
// changes until a keep-alive has been sent (inj == 0), so Mac/desktop runs are byte-for-byte as before.
static const u8 KS[256] = {
  0x20, 0x9a, 0xbc, 0x26, 0x20, 0xe2, 0x64, 0x26, 0x40, 0xba, 0xac, 0xb6, 0x80, 0xf2, 0xa4, 0x56,
  0x20, 0xda, 0x1c, 0x46, 0x60, 0x82, 0x64, 0xc6, 0x00, 0x7a, 0xec, 0xb6, 0xc0, 0xb2, 0x64, 0x56,
  0xe0, 0x5a, 0xfc, 0xa6, 0xe0, 0x62, 0x24, 0xa6, 0x40, 0xba, 0x6c, 0xb6, 0x00, 0x72, 0x64, 0x96,
  0xe0, 0x1a, 0x1c, 0x86, 0x20, 0xc2, 0x24, 0x06, 0x80, 0xfa, 0x2c, 0x36, 0x40, 0x32, 0xa4, 0x16,
  0x20, 0x1a, 0xbc, 0xa6, 0x20, 0xe2, 0xe4, 0xa6, 0xc0, 0x3a, 0xac, 0x36, 0x80, 0xf2, 0xa4, 0x56,
  0x20, 0xda, 0x1c, 0x46, 0xe0, 0x02, 0xe4, 0xc6, 0x00, 0x7a, 0x6c, 0x36, 0x40, 0x32, 0xe4, 0x56,
  0x60, 0x5a, 0x7c, 0x26, 0x60, 0x62, 0x24, 0x26, 0xc0, 0x3a, 0xec, 0x36, 0x00, 0x72, 0xe4, 0x16,
  0x60, 0x9a, 0x1c, 0x06, 0x20, 0xc2, 0x24, 0x86, 0x80, 0xfa, 0x2c, 0xb6, 0xc0, 0xb2, 0xa4, 0x96,
  0x20, 0x9a, 0xbc, 0x26, 0x20, 0xe2, 0x64, 0x26, 0x40, 0xba, 0xac, 0xb6, 0x80, 0xf2, 0xa4, 0x56,
  0x20, 0xda, 0x1c, 0x46, 0x60, 0x82, 0x64, 0xc6, 0x00, 0x7a, 0xec, 0xb6, 0xc0, 0xb2, 0x64, 0x56,
  0xe0, 0x5a, 0xfc, 0xa6, 0xe0, 0x62, 0x24, 0xa6, 0x40, 0xba, 0x6c, 0xb6, 0x00, 0x72, 0x64, 0x96,
  0xe0, 0x1a, 0x1c, 0x86, 0x20, 0xc2, 0x24, 0x06, 0x80, 0xfa, 0x2c, 0x36, 0x40, 0x32, 0xa4, 0x16,
  0x20, 0x1a, 0xbc, 0xa6, 0x20, 0xe2, 0xe4, 0xa6, 0xc0, 0x3a, 0xac, 0x36, 0x80, 0xf2, 0xa4, 0x56,
  0x20, 0xda, 0x1c, 0x46, 0xe0, 0x02, 0xe4, 0xc6, 0x00, 0x7a, 0x6c, 0x36, 0x40, 0x32, 0xe4, 0x56,
  0x60, 0x5a, 0x7c, 0x26, 0x60, 0x62, 0x24, 0x26, 0xc0, 0x3a, 0xec, 0x36, 0x00, 0x72, 0xe4, 0x16,
  0x60, 0x9a, 0x1c, 0x06, 0x20, 0xc2, 0x24, 0x86, 0x80, 0xfa, 0x2c, 0xb6, 0xc0, 0xb2, 0xa4, 0x96

};
#define KA_MAXFD 1024
// GW_MSGWAIT (test only): when did a message reach this Mac? A thread looks every 2 ms how many bytes have arrived on the game's socket (read by the
// game + held + still in the system); the message sizes, in order, say which byte is whose. So a message also waits while the picture stands still.
int g_mw_on; static volatile u32 mw_got[KA_MAXFD], mw_gen; static volatile int mw_fd = -1; static u32 mw_sum, mw_sumgen, mw_rd, mw_miss; static volatile u32 mw_wr;
static struct { u32 gen, total; uint64_t t; } mw_ring[1 << 16]; extern uint64_t now_us(void); static u32 mw_held(int fd);
static void *mw_thread(void *u) { u32 g = 0, last = 0; for (;;) { usleep(2000); int fd = mw_fd; if (fd < 0) continue; u32 gen = mw_gen; if (gen != g) { g = gen; last = 0; }
    u32 a = mw_got[fd], b = mw_held(fd); int n = 0; if (ioctl(fd, FIONREAD, &n) < 0) continue; a += b + (u32)n; if (a <= last || gen != mw_gen) continue; last = a;
    u32 w = mw_wr; mw_ring[w & 65535].gen = gen; mw_ring[w & 65535].total = a; mw_ring[w & 65535].t = now_us(); __sync_synchronize(); mw_wr = w + 1; } return u; }
static void mw_read(int fd, u32 n) { if (!g_mw_on || fd < 0 || fd >= KA_MAXFD) return; if (mw_fd != fd) { mw_gen++; mw_fd = fd; } mw_got[fd] += n; }
static void mw_forget(int fd) { mw_got[fd] = 0; if (mw_fd == fd) { mw_fd = -1; mw_gen++; } }
uint64_t mw_arrival(u32 size) { static int on; if (!on) { on = 1; pthread_t th; pthread_create(&th, NULL, mw_thread, NULL); pthread_detach(th); }
  if (mw_sumgen != mw_gen) { mw_sumgen = mw_gen; mw_sum = 0; } mw_sum += size; uint64_t now = now_us();
  if (mw_fd >= 0 && mw_sum > mw_got[mw_fd]) mw_miss++;   // more bytes in messages than read: the sizes do not add up
  for (; mw_rd != mw_wr; mw_rd++) { u32 i = mw_rd & 65535; if ((int)(mw_ring[i].gen - mw_gen) < 0) continue; if (mw_ring[i].total >= mw_sum) return mw_ring[i].t < now ? mw_ring[i].t : now; }
  return now; }
void mw_sizes(u32 *sum, u32 *got, u32 *miss) { *sum = mw_sum; *got = mw_fd >= 0 ? mw_got[mw_fd] : 0; *miss = mw_miss; }
// rx: bytes the host read for the game while it waited (the server stops a session whose writes block for 5 s, so the
// socket is drained too); recv, select and FIONREAD serve them first, in order, unchanged.
typedef struct { u32 sent, inj, seq; u8 ping[8]; u8 have_ping, partial, eof; u8 *rx; size_t rxn, rxcap; } KaSock;
// GW_KEEP (iOS restart, runreset.h): the keep-alive thread outlives a run
static GW_KEEP KaSock ka[KA_MAXFD];
static GW_KEEP u32 ka_seq;
static GW_KEEP pthread_mutex_t ka_mu = PTHREAD_MUTEX_INITIALIZER;
static GW_KEEP volatile int ka_on;
static void ka_reset(int fd) { if (fd >= 0 && fd < KA_MAXFD) { pthread_mutex_lock(&ka_mu); free(ka[fd].rx); memset(&ka[fd], 0, sizeof ka[fd]); ka[fd].seq = ++ka_seq; mw_forget(fd); pthread_mutex_unlock(&ka_mu); } }
static void ka_drain(int fd) {   // caller holds ka_mu
  KaSock *k = &ka[fd];
  while (!k->eof && k->rxn < (64u << 20)) {
    if (k->rxcap - k->rxn < 65536) { k->rxcap = k->rxcap ? k->rxcap * 2 : 262144; k->rx = realloc(k->rx, k->rxcap); }
    ssize_t r = recv(fd, k->rx + k->rxn, k->rxcap - k->rxn, MSG_DONTWAIT);
    if (r > 0) k->rxn += (size_t)r; else { if (r == 0) k->eof = 1; break; }
  }
}
static u32 mw_held(int fd) { return (u32)ka[fd].rxn; }
static int ka_buffered(int fd) { return fd >= 0 && fd < KA_MAXFD && (ka[fd].rxn || ka[fd].eof); }
static void *ka_thread(void *u) {
  (void)u;
  for (int t = 0; ; t++) {
    sleep(1); if (!ka_on) { t = 0; continue; }
    pthread_mutex_lock(&ka_mu);
    int best = -1; for (int fd = 0; fd < KA_MAXFD; fd++) if (ka[fd].sent && !ka[fd].partial && (best < 0 || ka[fd].seq > ka[best].seq)) best = fd;
    if (best >= 0) ka_drain(best);
    if (t < 15) { pthread_mutex_unlock(&ka_mu); continue; } t = 0;
    if (best >= 0) {
      KaSock *k = &ka[best]; u8 b[8]; u32 w = k->sent + k->inj;
      // the client's own Ping if it sent one on this socket yet; else the same frame as the client sends it (a wait
      // while entering the world, before its first Ping): 08 00 1f 27 5b 16 81 00 in every capture (Mac and iOS)
      static const u8 ping0[8] = {0x08, 0x00, 0x1f, 0x27, 0x5b, 0x16, 0x81, 0x00};
      const u8 *pg = k->have_ping ? k->ping : ping0;
      for (int i = 0; i < 8; i++) b[i] = pg[i] ^ KS[(w + i) & 255];
      ssize_t r = send(best, b, 8, 0);
      if (r == 8) k->inj += 8;
      gw_log("NET keep-alive: Ping %s on %x (%zd bytes; %u injected so far; %zu bytes held for the game%s)",
             k->have_ping ? "replayed" : "(standard frame) sent", best + SOCK_BASE, r, k->inj, k->rxn, k->eof ? ", server closed" : "");
    }
    pthread_mutex_unlock(&ka_mu);
  }
  return NULL;
}
void net_keepalive(int on) {
  static GW_KEEP int started; if (on && !started) { started = 1; pthread_t th; pthread_create(&th, NULL, ka_thread, NULL); pthread_detach(th); }
  ka_on = on;
}

// STAY-SIGNED-IN (17 Dec 2026): optional observer for the iOS app's sign-in strip (NULL on the Mac: nothing changes).
// ev 1 = the game connects socket fd to port, 2 = it closes fd, 3 = it sent its login frame on fd (name and the md5 of
// the password, in memory only; never logged or stored by the host).
GW_KEEP void (*gw_net_hook)(int ev, int fd, int port, const char *name, const char *md5);
static u8 sock_open[KA_MAXFD];   // the game's open sockets (the iOS restart closes what the old run left open)
static void sock_mark(int fd, int on) { if (fd >= 0 && fd < KA_MAXFD) sock_open[fd] = (u8)on; }
static int peer_port(int fd) { struct sockaddr_in a; socklen_t l = sizeof a; return getpeername(fd, (struct sockaddr *)&a, &l) ? 0 : ntohs(a.sin_port); }
static const char *astr(const struct sockaddr_in *h) { static char b[4][32]; static int k; char *o = b[k++ & 3];
  snprintf(o, 32, "%s:%u", inet_ntoa(h->sin_addr), ntohs(h->sin_port)); return o; }

SHIM_ORD(WS2_32, 115, WSAStartup, 2) { u32 d = ARG(1); if (d) { memset(P(d), 0, 400); w16(d, 0x0202); w16(d + 2, 0x0202); strcpy((char *)P(d + 4), "gwhost BSD sockets"); strcpy((char *)P(d + 261), "Running"); }
  if (nl()) gw_log("NET WSAStartup(%04x)", ARG(0)); return 0; }
SHIM_ORD(WS2_32, 116, WSACleanup, 0) { return 0; }
SHIM_ORD(WS2_32, 111, WSAGetLastError, 0) { return wsa_err; }
SHIM_ORD(WS2_32, 112, WSASetLastError, 1) { wsa_err = ARG(0); return 0; }
SHIM_ORD(WS2_32, 23, socket, 3) {
  int af = ARG(0), ty = ARG(1), pr = ARG(2);
  int fd = socket(af == 2 ? AF_INET : af, ty == 1 ? SOCK_STREAM : ty == 2 ? SOCK_DGRAM : ty, pr);
  if (fd < 0) { fail(); return INVALID_SOCKET; }
  int one = 1; setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &one, sizeof one); sock_mark(fd, 1);
  if (nl()) gw_log("NET socket(%d,%d,%d) -> %x", af, ty, pr, fd + SOCK_BASE); return fd + SOCK_BASE;
}
SHIM_ORD(WS2_32, 3, closesocket, 1) { int fd = sfd(ARG(0)); ka_reset(fd); sock_mark(fd, 0); if (gw_net_hook && fd >= 0) gw_net_hook(2, fd, peer_port(fd), NULL, NULL); if (nl()) gw_log("NET closesocket(%x)", ARG(0)); if (fd < 0 || close(fd) < 0) return fail(); return 0; }
SHIM_ORD(WS2_32, 22, shutdown, 2) { int fd = sfd(ARG(0)); if (shutdown(fd, ARG(1)) < 0) return fail(); return 0; }
SHIM_ORD(WS2_32, 4, connect, 3) {
  int fd = sfd(ARG(0)); struct sockaddr_in a; if (g2h_addr(ARG(1), ARG(2), &a) < 0) { wsa_err = 10014; return SOCKET_ERROR; }
  ka_reset(fd); int r = connect(fd, (struct sockaddr *)&a, sizeof a); int e = errno;
  if (gw_net_hook && (r == 0 || e == EINPROGRESS || e == EWOULDBLOCK)) gw_net_hook(1, fd, ntohs(a.sin_port), NULL, NULL);
  if (nl()) gw_log("NET connect(%x, %s) -> %d %s", ARG(0), astr(&a), r, r < 0 ? strerror(e) : "");
  if (r < 0) { errno = e; return fail(); } return 0;
}
SHIM_ORD(WS2_32, 2, bind, 3) { int fd = sfd(ARG(0)); struct sockaddr_in a; g2h_addr(ARG(1), ARG(2), &a); if (nl()) gw_log("NET bind(%x, %s)", ARG(0), astr(&a));
  if (bind(fd, (struct sockaddr *)&a, sizeof a) < 0) return fail(); return 0; }
SHIM_ORD(WS2_32, 13, listen, 2) { if (listen(sfd(ARG(0)), ARG(1)) < 0) return fail(); return 0; }
SHIM_ORD(WS2_32, 1, accept, 3) { struct sockaddr_in a; socklen_t l = sizeof a; int fd = accept(sfd(ARG(0)), (struct sockaddr *)&a, &l);
  if (fd < 0) { fail(); return INVALID_SOCKET; } sock_mark(fd, 1); h2g_addr(&a, ARG(1), ARG(2)); return fd + SOCK_BASE; }
SHIM_ORD(WS2_32, 5, getpeername, 3) { struct sockaddr_in a; socklen_t l = sizeof a; if (getpeername(sfd(ARG(0)), (struct sockaddr *)&a, &l) < 0) return fail(); h2g_addr(&a, ARG(1), ARG(2)); return 0; }
SHIM_ORD(WS2_32, 6, getsockname, 3) { struct sockaddr_in a; socklen_t l = sizeof a; if (getsockname(sfd(ARG(0)), (struct sockaddr *)&a, &l) < 0) return fail(); h2g_addr(&a, ARG(1), ARG(2)); return 0; }
static void hexlog(const char *what, u32 s, const u8 *p, int n) {
  if (nl() < 2 || n <= 0) return; char b[3 * 48 + 1]; int k = n < 48 ? n : 48; for (int i = 0; i < k; i++) sprintf(b + 3 * i, "%02x ", p[i]); b[3 * k] = 0;
  gw_log("NET   %s %x [%d] %s%s", what, s, n, b, n > k ? "..." : "");
}
static int peerclosed_logged;
SHIM_ORD(WS2_32, 19, send, 4) {
  int fd = sfd(ARG(0)); u32 n = ARG(2); const u8 *src = P(ARG(1)); ssize_t r;
  u8 plain[256]; u32 np = 0;   // SETTINGS-SYNC: the start of an early frame in plain text (host/setsync.c reads the login)
  if (fd >= 0 && fd < KA_MAXFD) {
    pthread_mutex_lock(&ka_mu); KaSock *k = &ka[fd];
    if (k->sent < 4096 && n >= 72) { np = n < 256 ? n : 256; for (u32 i = 0; i < np; i++) plain[i] = src[i] ^ KS[(k->sent + i) & 255]; }
    if (k->inj) {   // keep-alives were injected: move the client's bytes to the wire's keystream position
      u8 *t = malloc(n ? n : 1); for (u32 i = 0; i < n; i++) t[i] = src[i] ^ KS[(k->sent + i) & 255] ^ KS[(k->sent + k->inj + i) & 255];
      r = send(fd, t, n, 0); free(t);
    } else r = send(fd, src, n, 0);
    if (r > 0) {
      if (r == 8 && n == 8) {   // the client's own Ping: remember it as sent (plain text)
        u8 d[8]; for (int i = 0; i < 8; i++) d[i] = src[i] ^ KS[(k->sent + i) & 255];
        if (d[0] == 8 && d[1] == 0 && d[2] == 0x1f && d[3] == 0x27) { memcpy(k->ping, d, 8); k->have_ping = 1; }
      }
      k->sent += (u32)r; k->partial = (u32)r < n;
    }
    pthread_mutex_unlock(&ka_mu);
  } else r = send(fd, src, n, 0);
  if (np && r == (ssize_t)n) { extern void setsync_on_frame(int fd, const u8 *f, u32 n); setsync_on_frame(fd, plain, np);
    if (gw_net_hook) { extern int setsync_login_frame(const u8 *, u32, char *, size_t, char[33]); char nm[40], key[33];
      if (setsync_login_frame(plain, np, nm, sizeof nm, key)) gw_net_hook(3, fd, peer_port(fd), nm, key); memset(key, 0, sizeof key); }
    memset(plain, 0, np); }
  if (nl()) gw_log("NET send(%x, %u) -> %zd%s", ARG(0), ARG(2), r, r < 0 ? strerror(errno) : "");
  if (r < 0) return fail(); hexlog("tx", ARG(0), P(ARG(1)), (int)r); return (u32)r;
}
SHIM_ORD(WS2_32, 16, recv, 4) {
  int fd = sfd(ARG(0)); int fl = (ARG(3) & 2 ? MSG_PEEK : 0) | (ARG(3) & 1 ? MSG_OOB : 0);
  if (ka_buffered(fd)) {   // bytes held during a pack wait come first
    pthread_mutex_lock(&ka_mu); KaSock *k = &ka[fd]; size_t n = k->rxn < ARG(2) ? k->rxn : ARG(2);
    memcpy(P(ARG(1)), k->rx, n);
    if (!(fl & MSG_PEEK)) { memmove(k->rx, k->rx + n, k->rxn - n); k->rxn -= n; }
    int closed = !n && k->eof; pthread_mutex_unlock(&ka_mu);
    if (nl()) gw_log("NET recv(%x, %u) -> %zu (held)%s", ARG(0), ARG(2), n, closed ? " (peer closed)" : "");
    if (n && !(fl & MSG_PEEK)) mw_read(fd, (u32)n); if (n || closed) { hexlog("rx", ARG(0), P(ARG(1)), (int)n); return (u32)n; }
  }
  ssize_t r = recv(fd, P(ARG(1)), ARG(2), fl);
  if (r < 0 && (errno == EWOULDBLOCK || errno == EAGAIN)) { if (nl() >= 3) gw_log("NET recv(%x) would block", ARG(0)); return fail(); }
  if (nl()) gw_log("NET recv(%x, %u) -> %zd%s", ARG(0), ARG(2), r, r < 0 ? strerror(errno) : r == 0 ? " (peer closed)" : "");
  if (r < 0) return fail(); hexlog("rx", ARG(0), P(ARG(1)), (int)r); (void)peerclosed_logged; if (r > 0 && !(fl & MSG_PEEK)) mw_read(fd, (u32)r); return (u32)r;
}
SHIM_ORD(WS2_32, 20, sendto, 6) { struct sockaddr_in a; g2h_addr(ARG(4), ARG(5), &a); ssize_t r = sendto(sfd(ARG(0)), P(ARG(1)), ARG(2), 0, (struct sockaddr *)&a, sizeof a); if (r < 0) return fail(); return (u32)r; }
SHIM_ORD(WS2_32, 17, recvfrom, 6) { struct sockaddr_in a; socklen_t l = sizeof a; ssize_t r = recvfrom(sfd(ARG(0)), P(ARG(1)), ARG(2), 0, (struct sockaddr *)&a, &l); if (r < 0) return fail(); h2g_addr(&a, ARG(4), ARG(5)); return (u32)r; }
SHIM_ORD(WS2_32, 10, ioctlsocket, 3) {
  int fd = sfd(ARG(0)); u32 cmd = ARG(1), argp = ARG(2);
  if (cmd == 0x8004667Eu) { int fl = fcntl(fd, F_GETFL); fl = r32(argp) ? fl | O_NONBLOCK : fl & ~O_NONBLOCK; if (fcntl(fd, F_SETFL, fl) < 0) return fail();
    if (nl()) gw_log("NET ioctlsocket(%x, FIONBIO=%u)", ARG(0), r32(argp)); return 0; }
  if (cmd == 0x4004667Fu) { int n = 0; if (ioctl(fd, FIONREAD, &n) < 0) return fail(); if (ka_buffered(fd)) n += (int)ka[fd].rxn; w32(argp, n); return 0; }
  gw_log("NET ioctlsocket(%x, %08x) unsupported", ARG(0), cmd); wsa_err = 10045; return SOCKET_ERROR;
}
SHIM_ORD(WS2_32, 21, setsockopt, 5) {
  int fd = sfd(ARG(0)); u32 lv = ARG(1), on = ARG(2), v = ARG(3), len = ARG(4); int iv = len >= 4 ? (int)r32(v) : len ? r8(v) : 0;
  int r = 0;
  if (lv == 0xFFFF) {
    switch (on) {
      case 4: r = setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &iv, sizeof iv); break;
      case 8: r = setsockopt(fd, SOL_SOCKET, SO_KEEPALIVE, &iv, sizeof iv); break;
      case 0x1001: r = setsockopt(fd, SOL_SOCKET, SO_SNDBUF, &iv, sizeof iv); break;
      case 0x1002: r = setsockopt(fd, SOL_SOCKET, SO_RCVBUF, &iv, sizeof iv); break;
      case 0x80: { struct linger lg = {r16(v), r16(v + 2)}; r = setsockopt(fd, SOL_SOCKET, SO_LINGER, &lg, sizeof lg); break; }
      case 0x1005: case 0x1006: { struct timeval tv = {iv / 1000, (iv % 1000) * 1000}; r = setsockopt(fd, SOL_SOCKET, on == 0x1005 ? SO_SNDTIMEO : SO_RCVTIMEO, &tv, sizeof tv); break; }
      default: break;
    }
  } else if (lv == 6 && on == 1) r = setsockopt(fd, IPPROTO_TCP, TCP_NODELAY, &iv, sizeof iv);
  if (nl()) gw_log("NET setsockopt(%x, %x, %x, %d) -> %d", ARG(0), lv, on, iv, r);
  return r < 0 ? fail() : 0;
}
SHIM_ORD(WS2_32, 7, getsockopt, 5) {
  int fd = sfd(ARG(0)); u32 lv = ARG(1), on = ARG(2);
  if (lv == 0xFFFF && on == 0x1007) { int e = 0; socklen_t l = sizeof e; getsockopt(fd, SOL_SOCKET, SO_ERROR, &e, &l); w32(ARG(3), e ? map_errno(e) : 0); if (ARG(4)) w32(ARG(4), 4); return 0; }
  w32(ARG(3), 0); if (ARG(4)) w32(ARG(4), 4); return 0;
}
// Windows fd_set = { u32 count; SOCKET fds[64]; }
static int fdset_in(u32 g, fd_set *h, int *mx) { FD_ZERO(h); if (!g) return 0; u32 n = r32(g); if (n > 64) n = 64;
  for (u32 i = 0; i < n; i++) { int fd = sfd(r32(g + 4 + 4 * i)); if (fd >= 0) { FD_SET(fd, h); if (fd > *mx) *mx = fd; } } return (int)n; }
static void fdset_out(u32 g, fd_set *h) { if (!g) return; u32 n = r32(g), k = 0; if (n > 64) n = 64;
  for (u32 i = 0; i < n; i++) { u32 s = r32(g + 4 + 4 * i); int fd = sfd(s); if (fd >= 0 && FD_ISSET(fd, h)) w32(g + 4 + 4 * k++, s); } w32(g, k); }
SHIM_ORD(WS2_32, 18, select, 5) {
  fd_set r, w, e; int mx = -1; fdset_in(ARG(1), &r, &mx); fdset_in(ARG(2), &w, &mx); fdset_in(ARG(3), &e, &mx);
  struct timeval tv, *tp = NULL; if (ARG(4)) { tv.tv_sec = r32(ARG(4)); tv.tv_usec = r32(ARG(4) + 4); tp = &tv; }
  // Honour the guest's timeout (a connect to a far server needs 250-350 ms; the old 100 ms clamp made the game give up
  // and close the socket before the handshake finished). Only cap very long waits so a stuck call cannot freeze the app.
  if (tp && (tp->tv_sec > 10 || (tp->tv_sec == 10 && tp->tv_usec > 0))) { tv.tv_sec = 10; tv.tv_usec = 0; }
  if (nl() >= 2 || (nl() && ARG(2))) gw_log("NET select(timeout=%ds %dus, w=%s)", tp ? (int)tp->tv_sec : -1, tp ? (int)tp->tv_usec : 0, ARG(2) ? "yes" : "no");
  // sockets holding bytes read during a pack wait are readable now
  fd_set held; FD_ZERO(&held); int nheld = 0;
  if (ARG(1)) { u32 cnt = r32(ARG(1)); if (cnt > 64) cnt = 64;
    for (u32 i = 0; i < cnt; i++) { int fd = sfd(r32(ARG(1) + 4 + 4 * i)); if (ka_buffered(fd) && !FD_ISSET(fd, &held)) { FD_SET(fd, &held); nheld++; } } }
  struct timeval zero = {0, 0}; if (nheld) tp = &zero;
  int n = select(mx + 1, &r, &w, &e, tp);
  if (n < 0) return fail();
  if (nheld) for (int fd = 0; fd <= mx; fd++) if (FD_ISSET(fd, &held) && !FD_ISSET(fd, &r)) { FD_SET(fd, &r); n++; }
  fdset_out(ARG(1), &r); fdset_out(ARG(2), &w); fdset_out(ARG(3), &e);
  if (nl() >= 3 || (nl() && n)) gw_log("NET select -> %d", n);
  return (u32)n;
}
SHIM_ORD(WS2_32, 151, __WSAFDIsSet, 2) { u32 s = ARG(0), g = ARG(1), n = r32(g); if (n > 64) n = 64; for (u32 i = 0; i < n; i++) if (r32(g + 4 + 4 * i) == s) return 1; return 0; }
SHIM_ORD(WS2_32, 8, htonl, 1) { return htonl(ARG(0)); }
SHIM_ORD(WS2_32, 14, ntohl, 1) { return ntohl(ARG(0)); }
SHIM_ORD(WS2_32, 9, htons, 1) { return htons((u16)ARG(0)); }
SHIM_ORD(WS2_32, 15, ntohs, 1) { return ntohs((u16)ARG(0)); }
SHIM_ORD(WS2_32, 11, inet_addr, 1) { const char *s = (const char *)P(ARG(0)); struct in_addr a; u32 v = inet_aton(s, &a) ? a.s_addr : 0xFFFFFFFFu;
  if (nl()) gw_log("NET inet_addr(%s)", s); return v; }
SHIM_ORD(WS2_32, 12, inet_ntoa, 1) { static u32 buf; if (!buf) buf = heap_alloc(32, 1); struct in_addr a; a.s_addr = ARG(0); snprintf((char *)P(buf), 32, "%s", inet_ntoa(a)); return buf; }
SHIM_ORD(WS2_32, 57, gethostname, 2) { snprintf((char *)P(ARG(0)), ARG(1), "gwhost"); return 0; }
SHIM_ORD(WS2_32, 52, gethostbyname, 1) {
  const char *name = (const char *)P(ARG(0)); struct addrinfo hints = {0}, *res = NULL; hints.ai_family = AF_INET;
  int r = getaddrinfo(name, NULL, &hints, &res);
  if (nl()) gw_log("NET gethostbyname(%s) -> %s", name, r ? gai_strerror(r) : "ok");
  if (r || !res) { wsa_err = 11001; return 0; }
  static u32 he; if (!he) he = heap_alloc(128, 1);
  u32 nm = he + 32, list = he + 16, addr = he + 24;
  snprintf((char *)P(nm), 96, "%s", name);
  memcpy(P(addr), &((struct sockaddr_in *)res->ai_addr)->sin_addr, 4); freeaddrinfo(res);
  w32(list, addr); w32(list + 4, 0);
  w32(he, nm); w32(he + 4, list + 4); w16(he + 8, 2); w16(he + 10, 4); w32(he + 12, list);
  return he;
}
SHIM_ORD(WS2_32, 51, gethostbyaddr, 3) { wsa_err = 11001; return 0; }

#ifdef GW_RUN_RESET
// iOS in-place restart (core.c gw_run_reset): close the sockets the old run left open, as closesocket would (the sign-in
// strip hears about each), and stop the keep-alive until the new run enters the world
void net_run_teardown(void) {
  int n = 0; ka_on = 0;
  for (int fd = 0; fd < KA_MAXFD; fd++) if (sock_open[fd]) {
    ka_reset(fd); if (gw_net_hook) gw_net_hook(2, fd, peer_port(fd), NULL, NULL); close(fd); sock_open[fd] = 0; n++; }
  gw_log("restart: %d socket(s) of the old run closed", n);
}
#endif
