package main

// SETTINGS-SYNC relay (launcher 1.2.0): the client's login connection goes through 127.0.0.1:<port> to the real login
// server. Bytes are forwarded unchanged both ways (the game's stream cipher runs over every byte of the connection, so
// nothing may be added or dropped). A decrypted copy of the first 4 KB the client sends is scanned for the login frame
// (setsync.go parseLoginFrame); when one is seen, the settings pull starts and the login server's next bytes are held
// back until it is done (at most 6 s), so the merged files are on disk before the game enters the world. The game
// server connection (port 7000) never comes here: the login server names it.

import (
	"net"
	"sync"
	"time"
)

// relayKS: the game's 256-byte keystream (server Protocol/PacketCipher.cs, HashOne ^ HashTwo; host/net.c KS). Byte i of
// a connection is XORed with relayKS[i & 255].
var relayKS = [256]byte{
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
	0x60, 0x9a, 0x1c, 0x06, 0x20, 0xc2, 0x24, 0x86, 0x80, 0xfa, 0x2c, 0xb6, 0xc0, 0xb2, 0xa4, 0x96,
}

const (
	relayScanBytes = 4096            // like host/net.c: only early frames are looked at
	relayHoldMax   = 6 * time.Second // the login server's answer waits at most this long for the pull
)

// loginScanner finds login frames in the client's (encrypted) byte stream.
type loginScanner struct {
	pos   int    // bytes of the stream seen
	plain []byte // decrypted bytes not yet parsed into frames
	done  bool
}

// feed takes the next bytes the client sent and returns the login frames (user, key) completed in them.
func (s *loginScanner) feed(b []byte, found func(user, key string)) {
	if s.done {
		return
	}
	for _, c := range b {
		if s.pos >= relayScanBytes {
			break
		}
		s.plain = append(s.plain, c^relayKS[s.pos&255])
		s.pos++
	}
	for len(s.plain) >= 4 {
		n := int(s.plain[0]) | int(s.plain[1])<<8
		if n < 4 { // not a frame boundary: stop looking (never guess)
			s.stop()
			return
		}
		if len(s.plain) < n {
			break
		}
		if u, k, ok := parseLoginFrame(s.plain[:n]); ok {
			found(u, k)
		}
		clear(s.plain[:n])
		s.plain = s.plain[n:]
	}
	if s.pos >= relayScanBytes && (len(s.plain) < 4 || len(s.plain) < int(s.plain[0])|int(s.plain[1])<<8) {
		s.stop()
	}
}

func (s *loginScanner) stop() {
	clear(s.plain)
	s.plain, s.done = nil, true
}

// Relay listens on 127.0.0.1 and forwards every connection to Upstream.
type Relay struct {
	Upstream string
	// OnLogin is called (on the client's reader goroutine, before the login frame goes on to the server) when a login
	// frame is seen. It returns a channel closed when the server's answer may go to the client (nil = no hold).
	OnLogin func(user, key string) <-chan struct{}
	Log     func(string, ...any)
	ln      net.Listener
	wg      sync.WaitGroup
}

// Listen binds 127.0.0.1 (never all interfaces: no firewall prompt) on port (0 = any free port).
func (r *Relay) Listen(port int) (int, error) {
	ln, err := net.ListenTCP("tcp4", &net.TCPAddr{IP: net.IPv4(127, 0, 0, 1), Port: port})
	if err != nil {
		return 0, err
	}
	r.ln = ln
	return ln.Addr().(*net.TCPAddr).Port, nil
}

func (r *Relay) logf(f string, a ...any) {
	if r.Log != nil {
		r.Log(f, a...)
	}
}

// Serve accepts connections until Close.
func (r *Relay) Serve() {
	for {
		c, err := r.ln.Accept()
		if err != nil {
			return
		}
		r.wg.Add(1)
		go func() { defer r.wg.Done(); r.handle(c) }()
	}
}

func (r *Relay) Close() {
	if r.ln != nil {
		r.ln.Close()
	}
}

func (r *Relay) handle(c net.Conn) {
	defer c.Close()
	up, err := net.DialTimeout("tcp", r.Upstream, 10*time.Second)
	if err != nil {
		r.logf("relay: login server not reachable: %v", err)
		return
	}
	defer up.Close()
	if tc, ok := c.(*net.TCPConn); ok {
		tc.SetNoDelay(true)
	}
	if tc, ok := up.(*net.TCPConn); ok {
		tc.SetNoDelay(true)
	}
	var (
		mu       sync.Mutex
		hold     <-chan struct{}
		holdFrom time.Time
	)
	done := make(chan struct{}, 2)
	go func() { // client -> server
		var sc loginScanner
		buf := make([]byte, 32*1024)
		for {
			n, err := c.Read(buf)
			if n > 0 {
				sc.feed(buf[:n], func(user, key string) {
					if r.OnLogin == nil {
						return
					}
					if ch := r.OnLogin(user, key); ch != nil {
						mu.Lock()
						hold, holdFrom = ch, time.Now()
						mu.Unlock()
					}
				})
				if _, werr := up.Write(buf[:n]); werr != nil {
					break
				}
			}
			if err != nil {
				break
			}
		}
		if tc, ok := up.(*net.TCPConn); ok {
			tc.CloseWrite()
		}
		done <- struct{}{}
	}()
	go func() { // server -> client, held after a login until the pull is done
		buf := make([]byte, 32*1024)
		for {
			n, err := up.Read(buf)
			if n > 0 {
				mu.Lock()
				h, from := hold, holdFrom
				hold = nil
				mu.Unlock()
				if h != nil {
					wait := relayHoldMax - time.Since(from)
					if wait > 0 {
						t := time.NewTimer(wait)
						select {
						case <-h:
						case <-t.C:
							r.logf("SYNC: pull still running after %s: the game goes on", relayHoldMax)
						}
						t.Stop()
					}
				}
				if _, werr := c.Write(buf[:n]); werr != nil {
					break
				}
			}
			if err != nil {
				break
			}
		}
		if tc, ok := c.(*net.TCPConn); ok {
			tc.CloseWrite()
		}
		done <- struct{}{}
	}()
	<-done
	// one side ended: give the other a moment to finish its last bytes, then close both
	t := time.NewTimer(2 * time.Second)
	select {
	case <-done:
	case <-t.C:
	}
	t.Stop()
}
