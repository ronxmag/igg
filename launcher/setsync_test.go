package main

// SETTINGS-SYNC tests (launcher 1.2.0): the setsync.c port (setsync.go), the login relay (relay.go) and the helper
// process logic (relay_main.go), against an in-memory copy of the player site's /api/settings/v2 rules
// (signup/app/gwsignup.py api_settings_v2 + Store.element_put).

import (
	"bytes"
	"crypto/sha256"
	"encoding/base64"
	"encoding/hex"
	"fmt"
	"io"
	"net"
	"net/http"
	"net/http/httptest"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"sort"
	"strconv"
	"strings"
	"sync"
	"testing"
	"time"
)

// TestMain: the test binary stands in for the launcher when ensureSettingsRelay starts "--settings-relay", and for a
// game process (GW_TEST_FAKE_GAME=1: sleeps until killed).
func TestMain(m *testing.M) {
	if len(os.Args) > 1 && os.Args[1] == "--settings-relay" {
		os.Exit(runSettingsRelay(os.Args[2:]))
	}
	if os.Getenv("GW_TEST_FAKE_GAME") == "1" {
		time.Sleep(10 * time.Minute)
		os.Exit(0)
	}
	os.Exit(m.Run())
}

func fakeGame(t *testing.T) *exec.Cmd {
	t.Helper()
	exe, _ := os.Executable()
	c := exec.Command(exe)
	c.Env = append(os.Environ(), "GW_TEST_FAKE_GAME=1")
	if err := c.Start(); err != nil {
		t.Fatal(err)
	}
	return c
}

// ---- the client side of the login frame (inverse of decodeLoginName, encryption with the keystream)
func encodeLoginName(name string) string {
	li := len(name)
	if li > 30 {
		li = 30
	}
	out := []byte(name)
	for i, c := range out {
		switch {
		case c >= 'a' && c <= 'z':
			out[i] = byte(shiftIn(int(c), 'a', 26, -loginLShift[li]))
		case c >= '0' && c <= '9':
			out[i] = byte(shiftIn(int(c), '0', 10, -loginDShift[li]))
		}
	}
	return string(out)
}

func loginFrame(user, key string) []byte {
	f := make([]byte, 80)
	f[0], f[1], f[2], f[3] = 80, 0, 1, 0
	copy(f[4:36], encodeLoginName(user))
	copy(f[36:68], key)
	return f
}

func encrypt(plain []byte, pos int) []byte {
	out := make([]byte, len(plain))
	for i, c := range plain {
		out[i] = c ^ relayKS[(pos+i)&255]
	}
	return out
}

func md5hex(s string) string { return fmt.Sprintf("%032x", sha256.Sum256([]byte(s)))[:32] } // any 32 lowercase hex

func TestLoginNameRoundTrip(t *testing.T) {
	for _, n := range []string{"testuser3", "TestChar2", "abc", "zz9900aa", "Mixed_Case-1", strings.Repeat("q7", 16)} {
		if got := decodeLoginName([]byte(encodeLoginName(n))); got != n {
			t.Fatalf("%q -> %q", n, got)
		}
	}
	// a fixed vector, worked by hand from setsync.c: length 3 decodes letters with LSHIFT[3] = -3: d->a, e->b, f->c
	if got := decodeLoginName([]byte("def\x00\x00")); got != "abc" {
		t.Fatalf("vector: %q", got)
	}
}

func TestParseLoginFrame(t *testing.T) {
	key := md5hex("pw")
	u, k, ok := parseLoginFrame(loginFrame("testuser3", key))
	if !ok || u != "testuser3" || k != key {
		t.Fatalf("got %q %q %v", u, k, ok)
	}
	f := loginFrame("testuser3", strings.ToUpper(key))
	if _, _, ok := parseLoginFrame(f); ok {
		t.Fatal("upper-case key must be skipped (not the md5 form)")
	}
	f = loginFrame("testuser3", key)
	f[2] = 2
	if _, _, ok := parseLoginFrame(f); ok {
		t.Fatal("other opcode accepted")
	}
	f = loginFrame("testuser3", key)
	f[0] = 40
	if _, _, ok := parseLoginFrame(f); ok {
		t.Fatal("short frame accepted")
	}
}

func TestLoginScannerAcrossChunks(t *testing.T) {
	key := md5hex("x")
	ping := []byte{0x08, 0x00, 0x1f, 0x27, 0x5b, 0x16, 0x81, 0x00}
	stream := append(append([]byte{}, ping...), loginFrame("TestChar2", key)...)
	stream = append(stream, ping...)
	wire := encrypt(stream, 0)
	var got []string
	var sc loginScanner
	for i := 0; i < len(wire); i += 7 { // odd-sized TCP segments
		e := i + 7
		if e > len(wire) {
			e = len(wire)
		}
		sc.feed(wire[i:e], func(u, k string) { got = append(got, u+" "+k) })
	}
	if len(got) != 1 || got[0] != "TestChar2 "+key {
		t.Fatalf("found %q", got)
	}
	// garbage (no frame boundary) stops the scan without a false hit
	var sc2 loginScanner
	sc2.feed(encrypt([]byte{1, 0, 1, 0, 9, 9}, 0), func(u, k string) { t.Fatal("false hit") })
	if !sc2.done {
		t.Fatal("scan should stop on a size below 4")
	}
}

// ---- XML element handling
const skillA = "<?xml version=\"1.0\" encoding=\"UTF-8\" ?>\r\n<!--this is SkillSet-->\r\n<SkillSet>\r\n    <playerDB15 skill1=\"1\" skill5=\"0\" ritem=\"-1\"/>\r\n    <playerDB3 skill1=\"9\" ritem=\"-1\"/>\r\n</SkillSet>\r\n"

func TestElements(t *testing.T) {
	el := syncElements([]byte(skillA))
	if len(el) != 2 || el[0].name != "playerDB15" || el[0].id != 15 || el[1].name != "playerDB3" || el[1].id != 3 {
		t.Fatalf("%+v", el)
	}
	if got := skillA[el[0].a:el[0].b]; got != `<playerDB15 skill1="1" skill5="0" ritem="-1"/>` {
		t.Fatalf("%q", got)
	}
	if r := syncRoot([]byte(skillA)); r != "SkillSet" {
		t.Fatalf("root %q", r)
	}
	if el := syncElements([]byte("<SkillSet><playerDBx a=\"1\"/><player7 a=\"1\"\n/><other1 a=\"1\"/></SkillSet>")); len(el) != 0 {
		t.Fatalf("bad elements accepted: %+v", el)
	}
}

func TestPutElement(t *testing.T) {
	dir := t.TempDir()
	s := NewSyncer(dir, filepath.Join(dir, "state"), t.Logf)
	// new file: the client's own layout, CRLF
	if !s.putElement("Skill.xml", "SkillSet", []byte(`<playerDB15 skill1="2" ritem="-1"/>`)) {
		t.Fatal("put failed")
	}
	b, _ := os.ReadFile(s.filePath("Skill.xml"))
	want := "<?xml version=\"1.0\" encoding=\"UTF-8\" ?>\r\n<!--this is SkillSet-->\r\n<SkillSet>\r\n    <playerDB15 skill1=\"2\" ritem=\"-1\"/>\r\n</SkillSet>\r\n"
	if string(b) != want {
		t.Fatalf("%q", b)
	}
	// replace one element, the other character's line byte-identical; previous copy kept
	os.WriteFile(s.filePath("Skill.xml"), []byte(skillA), 0o644)
	s.putElement("Skill.xml", "SkillSet", []byte(`<playerDB15 skill1="7" ritem="-1"/>`))
	b, _ = os.ReadFile(s.filePath("Skill.xml"))
	if string(b) != strings.Replace(skillA, `<playerDB15 skill1="1" skill5="0" ritem="-1"/>`, `<playerDB15 skill1="7" ritem="-1"/>`, 1) {
		t.Fatalf("%q", b)
	}
	if bk, _ := os.ReadFile(filepath.Join(dir, "state", "settings-sync-backup", "Skill.xml")); string(bk) != skillA {
		t.Fatal("backup missing")
	}
	// add before the closing root tag
	s.putElement("Skill.xml", "SkillSet", []byte(`<playerDB4 skill1="4" ritem="-1"/>`))
	b, _ = os.ReadFile(s.filePath("Skill.xml"))
	if !strings.Contains(string(b), "    <playerDB4 skill1=\"4\" ritem=\"-1\"/>\r\n</SkillSet>") {
		t.Fatalf("%q", b)
	}
}

// HOTBAR (client 1.5.27): the layout file the game's ArrangeHUD.lua writes is synced like Skill.xml, and its writes count
func TestHotbarSetSynced(t *testing.T) {
	found := false
	for _, f := range syncFiles {
		found = found || f == "HotbarSet.xml"
	}
	if !found {
		t.Fatal("HotbarSet.xml is not in syncFiles")
	}
	// what ArrangeHUD.lua writes (hbSaveSet): one self-closing element per character, CRLF
	lua := "<?xml version=\"1.0\" encoding=\"UTF-8\" ?>\r\n<!--this is HotbarSet-->\r\n<HotbarSet>\r\n    <playerDB4 layout=\"compact\" ritem=\"-1\"/>\r\n    <playerDB15 layout=\"paged\" ritem=\"-1\"/>\r\n</HotbarSet>\r\n"
	el := syncElements([]byte(lua))
	if len(el) != 2 || el[1].name != "playerDB15" || el[1].id != 15 || syncRoot([]byte(lua)) != "HotbarSet" {
		t.Fatalf("elements %+v root %q", el, syncRoot([]byte(lua)))
	}
	dir := t.TempDir()
	s := NewSyncer(dir, filepath.Join(dir, "state"), t.Logf)
	before := s.FileStamp()
	if !s.putElement("HotbarSet.xml", "HotbarSet", []byte(`<playerDB15 layout="paged" ritem="-1"/>`)) {
		t.Fatal("put failed")
	}
	if s.FileStamp() == before {
		t.Fatal("a HotbarSet.xml write does not change FileStamp")
	}
}

// ---- an in-memory /api/settings/v2 with the site's rules
type fakeRow struct {
	root    string
	content []byte
	sha     [32]byte
	at      int64
}

type fakeSite struct {
	mu       sync.Mutex
	accounts map[string]string // user -> key
	chars    map[string][]int
	rows     map[string]map[[2]string]fakeRow
	now      func() int64
	requests int
	down     bool
}

func newFakeSite() *fakeSite {
	return &fakeSite{accounts: map[string]string{}, chars: map[string][]int{}, rows: map[string]map[[2]string]fakeRow{},
		now: func() int64 { return time.Now().Unix() }}
}

func (f *fakeSite) ServeHTTP(w http.ResponseWriter, r *http.Request) {
	f.mu.Lock()
	defer f.mu.Unlock()
	f.requests++
	if f.down {
		http.Error(w, "down", 502)
		return
	}
	body, _ := io.ReadAll(r.Body)
	var user, key string
	type put struct {
		file, elem, root string
		cid              int
		content          []byte
		mtime            int64
		base             []byte
	}
	var puts []put
	for _, ln := range strings.Split(string(body), "\n") {
		x := strings.Split(strings.TrimSpace(ln), " ")
		switch {
		case len(x) == 1 && x[0] == "":
		case x[0] == "user" && len(x) == 2:
			user = x[1]
		case x[0] == "key" && len(x) == 2:
			key = x[1]
		case x[0] == "put" && len(x) == 7:
			c, err := base64.StdEncoding.DecodeString(x[6])
			if err != nil || !strings.HasPrefix(string(c), "<"+x[2]+" ") || !strings.HasSuffix(string(c), "/>") || strings.Count(string(c), "<") != 1 {
				http.Error(w, "bad put", 400)
				return
			}
			mt, _ := strconv.ParseInt(x[3], 10, 64)
			var base []byte
			if x[4] != "-" {
				base, _ = hex.DecodeString(x[4])
			}
			_, id, _ := parseElemName([]byte(x[2] + " "))
			puts = append(puts, put{x[1], x[2], x[5], id, c, mt, base})
		default:
			http.Error(w, "bad request", 400)
			return
		}
	}
	if want, ok := f.accounts[user]; !ok || want != key {
		http.Error(w, "wrong account or password", 401)
		return
	}
	owned := map[int]bool{}
	for _, c := range f.chars[user] {
		owned[c] = true
	}
	have := f.rows[user]
	if have == nil {
		have = map[[2]string]fakeRow{}
		f.rows[user] = have
	}
	status := map[[2]string]string{}
	now := f.now()
	for _, p := range puts {
		k := [2]string{p.file, p.elem}
		if !owned[p.cid] && !(p.file == optFile && p.elem == optElem) {
			status[k] = "notmine"
			continue
		}
		sha := sha256.Sum256(p.content)
		old, ok := have[k]
		if ok && old.sha == sha {
			status[k] = "same"
			continue
		}
		mt := p.mtime
		if mt > now {
			mt = now
		}
		if ok && !bytes.Equal(p.base, old.sha[:]) && mt <= old.at {
			status[k] = "stale"
			continue
		}
		have[k] = fakeRow{p.root, p.content, sha, now}
		status[k] = "ok"
	}
	cs := append([]int(nil), f.chars[user]...)
	sort.Ints(cs)
	var out []string
	out = append(out, "ok", "chars "+strings.Trim(fmt.Sprint(cs), "[]"))
	var ks [][2]string
	for k := range have {
		ks = append(ks, k)
	}
	sort.Slice(ks, func(i, j int) bool { return ks[i][0]+ks[i][1] < ks[j][0]+ks[j][1] })
	for _, k := range ks {
		r := have[k]
		out = append(out, fmt.Sprintf("item %s %s %d %x %s %s", k[0], k[1], r.at, r.sha, r.root, base64.StdEncoding.EncodeToString(r.content)))
	}
	var sk [][2]string
	for k := range status {
		sk = append(sk, k)
	}
	sort.Slice(sk, func(i, j int) bool { return sk[i][0]+sk[i][1] < sk[j][0]+sk[j][1] })
	for _, k := range sk {
		out = append(out, fmt.Sprintf("put %s %s %s", k[0], k[1], status[k]))
	}
	w.Write([]byte(strings.Join(out, "\n") + "\n"))
}

func writeUser(t *testing.T, dir, file, content string, at time.Time) {
	t.Helper()
	p := filepath.Join(dir, filepath.FromSlash(syncUserDir), file)
	os.MkdirAll(filepath.Dir(p), 0o755)
	if err := os.WriteFile(p, []byte(content), 0o644); err != nil {
		t.Fatal(err)
	}
	os.Chtimes(p, at, at)
}

func readUser(dir, file string) string {
	b, _ := os.ReadFile(filepath.Join(dir, filepath.FromSlash(syncUserDir), file))
	return string(b)
}

func skillFile(lines ...string) string {
	return "<?xml version=\"1.0\" encoding=\"UTF-8\" ?>\r\n<!--this is SkillSet-->\r\n<SkillSet>\r\n    " +
		strings.Join(lines, "\r\n    ") + "\r\n</SkillSet>\r\n"
}

func TestSyncTwoDevices(t *testing.T) {
	site := newFakeSite()
	key := md5hex("pw")
	site.accounts["acc1"], site.chars["acc1"] = key, []int{15}
	site.accounts["acc2"], site.chars["acc2"] = md5hex("pw2"), []int{3}
	srv := httptest.NewServer(site)
	defer srv.Close()
	url := srv.URL + "/api/settings/v2"
	old := time.Now().Add(-time.Hour)

	a := t.TempDir()
	sa := NewSyncer(a, filepath.Join(a, "st"), t.Logf)
	sa.SetAccount("acc1", key, url)
	if !sa.Sync("acc1", true, 5*time.Second) || len(site.rows["acc1"]) != 0 { // 1.2.2: learns the characters, nothing to send
		t.Fatal("push before a pull: want the character list fetched and nothing sent")
	}
	if !sa.Sync("acc1", false, 5*time.Second) {
		t.Fatal("pull failed")
	}
	// the game writes at Quit: Portal in slot 5 for character 15; character 3 (another account) also in the file
	writeUser(t, a, "Skill.xml", skillFile(`<playerDB15 skill5="portal" ritem="-1"/>`, `<playerDB3 skill1="other" ritem="-1"/>`), time.Now())
	writeUser(t, a, "BagSet.xml", "<BagSet>\r\n    <player15 a=\"1\"/>\r\n</BagSet>\r\n", time.Now())
	if !sa.Sync("acc1", true, 5*time.Second) {
		t.Fatal("push failed")
	}
	if n := len(site.rows["acc1"]); n != 2 {
		t.Fatalf("server rows %d (other account's element must never be sent)", n)
	}

	// device B: old local files, gets A's bar; its copy of character 3's line stays byte-identical
	b := t.TempDir()
	writeUser(t, b, "Skill.xml", skillFile(`<playerDB15 skill5="old" ritem="-1"/>`, `<playerDB3 skill1="bee" ritem="-1"/>`), old)
	sb := NewSyncer(b, filepath.Join(b, "st"), t.Logf)
	sb.SetAccount("acc1", key, url)
	if !sb.Sync("acc1", false, 5*time.Second) {
		t.Fatal("pull B")
	}
	if got := readUser(b, "Skill.xml"); got != skillFile(`<playerDB15 skill5="portal" ritem="-1"/>`, `<playerDB3 skill1="bee" ritem="-1"/>`) {
		t.Fatalf("B Skill.xml %q", got)
	}
	if !strings.Contains(readUser(b, "BagSet.xml"), `<player15 a="1"/>`) {
		t.Fatal("B BagSet not created")
	}
	// B changes slot 6 -> push (fast-forward: based on the server's copy)
	time.Sleep(1100 * time.Millisecond)
	writeUser(t, b, "Skill.xml", skillFile(`<playerDB15 skill5="portal" skill6="riding" ritem="-1"/>`, `<playerDB3 skill1="bee" ritem="-1"/>`), time.Now())
	sb.Sync("acc1", true, 5*time.Second)
	// A again: takes B's change (A unchanged since its last sync)
	sa2 := NewSyncer(a, filepath.Join(a, "st"), t.Logf)
	sa2.SetAccount("acc1", key, url)
	sa2.Sync("acc1", false, 5*time.Second)
	if got := readUser(a, "Skill.xml"); !strings.Contains(got, `skill6="riding"`) || !strings.Contains(got, `<playerDB3 skill1="other" ritem="-1"/>`) {
		t.Fatalf("A after pull %q", got)
	}
	// a local change newer than the server's copy is kept, then pushed
	time.Sleep(1100 * time.Millisecond)
	writeUser(t, a, "Skill.xml", skillFile(`<playerDB15 skill7="mine" ritem="-1"/>`, `<playerDB3 skill1="other" ritem="-1"/>`), time.Now().Add(2*time.Second))
	sa2.Sync("acc1", false, 5*time.Second)
	if !strings.Contains(readUser(a, "Skill.xml"), `skill7="mine"`) {
		t.Fatal("newer local edit was overwritten")
	}
	sa2.Sync("acc1", true, 5*time.Second)
	r := site.rows["acc1"][[2]string{"Skill.xml", "playerDB15"}]
	if !strings.Contains(string(r.content), `skill7="mine"`) {
		t.Fatalf("server has %q", r.content)
	}
	// state file: one line per element, user in the first column
	st, _ := os.ReadFile(filepath.Join(a, "st", "settings-sync.state"))
	if !strings.Contains(string(st), "acc1 Skill.xml playerDB15 ") {
		t.Fatalf("state %q", st)
	}
	// wrong key / site down: nothing changes, no panic
	sb.SetAccount("acc1", md5hex("bad"), url)
	if sb.Sync("acc1", false, 5*time.Second) {
		t.Fatal("wrong key accepted")
	}
}

// relay: bytes pass unchanged both ways; the server's answer to a login waits for the pull
func TestRelayHoldsLoginAnswer(t *testing.T) {
	up, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	defer up.Close()
	key := md5hex("pw")
	stream := append([]byte{0x08, 0x00, 0x1f, 0x27, 1, 2, 3, 4}, loginFrame("acc1", key)...)
	wire := encrypt(stream, 0)
	answer := []byte("server-answer-bytes")
	got := make(chan []byte, 1)
	go func() {
		c, err := up.Accept()
		if err != nil {
			return
		}
		defer c.Close()
		b := make([]byte, len(wire))
		io.ReadFull(c, b)
		got <- b
		c.Write(answer)
	}()
	release := make(chan struct{})
	var seen string
	r := &Relay{Upstream: up.Addr().String(), Log: t.Logf, OnLogin: func(u, k string) <-chan struct{} {
		seen = u + " " + k
		return release
	}}
	port, err := r.Listen(0)
	if err != nil {
		t.Fatal(err)
	}
	go r.Serve()
	defer r.Close()
	c, err := net.Dial("tcp", "127.0.0.1:"+strconv.Itoa(port))
	if err != nil {
		t.Fatal(err)
	}
	defer c.Close()
	c.Write(wire[:20])
	time.Sleep(20 * time.Millisecond)
	c.Write(wire[20:])
	if b := <-got; !bytes.Equal(b, wire) {
		t.Fatal("client bytes changed on the way")
	}
	if seen != "acc1 "+key {
		t.Fatalf("login %q", seen)
	}
	c.SetReadDeadline(time.Now().Add(300 * time.Millisecond))
	if n, _ := c.Read(make([]byte, 64)); n > 0 {
		t.Fatal("answer not held back during the pull")
	}
	start := time.Now()
	go func() { time.Sleep(200 * time.Millisecond); close(release) }()
	c.SetReadDeadline(time.Now().Add(3 * time.Second))
	b := make([]byte, len(answer))
	if _, err := io.ReadFull(c, b); err != nil || !bytes.Equal(b, answer) {
		t.Fatalf("answer %q %v", b, err)
	}
	if time.Since(start) > 2*time.Second {
		t.Fatal("answer late")
	}
}

// the helper: config.ini points at the relay while the game runs, the pull lands before the login answer, a write
// is pushed, and at the end config.ini names the real server again
func TestSettingsRelayHelper(t *testing.T) {
	site := newFakeSite()
	key := md5hex("pw")
	site.accounts["acc1"], site.chars["acc1"] = key, []int{15}
	site.rows["acc1"] = map[[2]string]fakeRow{}
	content := []byte(`<playerDB15 skill5="from-native" ritem="-1"/>`)
	site.rows["acc1"][[2]string{"Skill.xml", "playerDB15"}] = fakeRow{"SkillSet", content, sha256.Sum256(content), time.Now().Unix() - 60}
	srv := httptest.NewServer(site)
	defer srv.Close()
	t.Setenv("GW_SYNC_URL", srv.URL+"/api/settings/v2")
	t.Setenv("GW_SYNC", "")

	up, _ := net.Listen("tcp", "127.0.0.1:0")
	defer up.Close()
	upPort := strconv.Itoa(up.Addr().(*net.TCPAddr).Port)
	go func() {
		for {
			c, err := up.Accept()
			if err != nil {
				return
			}
			go func() {
				defer c.Close()
				b := make([]byte, 80)
				io.ReadFull(c, b)
				c.Write([]byte("ok"))
				io.Copy(io.Discard, c)
			}()
		}
	}()
	play, data := filepath.Join(t.TempDir(), "GodsWar-acc1"), t.TempDir() // a Mac account window's folder name
	os.MkdirAll(play, 0o755)
	os.WriteFile(filepath.Join(play, "config.ini"), []byte("[SERVER]\r\nPORT="+upPort+"\r\nIP=127.0.0.1\r\n\r\n[SYSTEM]\r\nLocals=en_us\r\n"), 0o644)
	writeUser(t, play, "Skill.xml", skillFile(`<playerDB15 skill5="old" ritem="-1"/>`, `<playerDB3 skill1="x" ritem="-1"/>`), time.Now().Add(-time.Hour))
	game := fakeGame(t)
	defer game.Process.Kill()
	ready := filepath.Join(data, "ready")
	done := make(chan int, 1)
	go func() {
		done <- runSettingsRelay([]string{"--dir", play, "--data", data, "--watch-pid", strconv.Itoa(game.Process.Pid), "--ready-file", ready})
	}()
	var port string
	for i := 0; i < 50 && port == ""; i++ {
		b, _ := os.ReadFile(ready)
		port = strings.TrimSpace(string(b))
		time.Sleep(50 * time.Millisecond)
	}
	if port == "" {
		t.Fatal("not ready")
	}
	ini := filepath.Join(play, "config.ini")
	if iniValue(ini, "SERVER", "IP") != "127.0.0.1" || iniValue(ini, "SERVER", "PORT") != port {
		t.Fatal("config.ini not pointed at the relay")
	}
	if b, _ := os.ReadFile(ini); !bytes.Contains(b, []byte("\r\n")) || bytes.Contains(bytes.ReplaceAll(b, []byte("\r\n"), nil), []byte("\n")) {
		t.Fatalf("line endings changed: %q", b)
	}
	c, err := net.Dial("tcp", "127.0.0.1:"+port)
	if err != nil {
		t.Fatal(err)
	}
	c.Write(encrypt(loginFrame("acc1", key), 0))
	c.SetReadDeadline(time.Now().Add(7 * time.Second))
	b := make([]byte, 2)
	if _, err := io.ReadFull(c, b); err != nil || string(b) != "ok" {
		t.Fatalf("answer %q %v", b, err)
	}
	// by the time the login answer arrives, the pull has merged the server's element
	if got := readUser(play, "Skill.xml"); got != skillFile(`<playerDB15 skill5="from-native" ritem="-1"/>`, `<playerDB3 skill1="x" ritem="-1"/>`) {
		t.Fatalf("not merged before the answer: %q", got)
	}
	c.Close()
	// the game writes at Quit; the helper pushes about 3 s later
	time.Sleep(1100 * time.Millisecond)
	writeUser(t, play, "Skill.xml", skillFile(`<playerDB15 skill5="from-native" skill6="wine" ritem="-1"/>`, `<playerDB3 skill1="x" ritem="-1"/>`), time.Now())
	deadline := time.Now().Add(10 * time.Second)
	for time.Now().Before(deadline) {
		site.mu.Lock()
		r := site.rows["acc1"][[2]string{"Skill.xml", "playerDB15"}]
		site.mu.Unlock()
		if strings.Contains(string(r.content), `skill6="wine"`) {
			break
		}
		time.Sleep(200 * time.Millisecond)
	}
	site.mu.Lock()
	r := site.rows["acc1"][[2]string{"Skill.xml", "playerDB15"}]
	site.mu.Unlock()
	if !strings.Contains(string(r.content), `skill6="wine"`) {
		t.Fatalf("not pushed: %q", r.content)
	}
	game.Process.Kill()
	game.Wait()
	select {
	case <-done:
	case <-time.After(10 * time.Second):
		t.Fatal("helper did not end with the game")
	}
	if iniValue(ini, "SERVER", "IP") != "127.0.0.1" || iniValue(ini, "SERVER", "PORT") != upPort {
		t.Fatalf("config.ini not restored: %s:%s", iniValue(ini, "SERVER", "IP"), iniValue(ini, "SERVER", "PORT"))
	}
	// no secrets in the log
	lg, _ := os.ReadFile(filepath.Join(data, "settings-sync.log"))
	if bytes.Contains(lg, []byte(key)) || bytes.Contains(lg, []byte("acc1")) {
		t.Fatalf("log leaks the account: %s", lg)
	}
	if !bytes.Contains(lg, []byte("SYNC pull: 1 characters, 1 elements on the server: 1 applied")) {
		t.Fatalf("log: %s", lg)
	}
}

// off switches and a non-live server without GW_SYNC_URL leave config.ini alone
func TestSettingsRelayOff(t *testing.T) {
	play, data := t.TempDir(), t.TempDir()
	cfg := "[SERVER]\r\nPORT=6999\r\nIP=10.1.2.3\r\n"
	os.WriteFile(filepath.Join(play, "config.ini"), []byte(cfg), 0o644)
	t.Setenv("GW_SYNC_URL", "")
	if rc := runSettingsRelay([]string{"--dir", play, "--data", data}); rc != 3 {
		t.Fatalf("non-live server: rc %d", rc)
	}
	t.Setenv("GW_SYNC_URL", "http://127.0.0.1:1/api/settings/v2")
	t.Setenv("GW_SYNC", "0")
	if rc := runSettingsRelay([]string{"--dir", play, "--data", data}); rc != 3 {
		t.Fatalf("GW_SYNC=0: rc %d", rc)
	}
	t.Setenv("GW_SYNC", "")
	os.WriteFile(filepath.Join(data, "settings-sync.off"), nil, 0o644)
	if rc := runSettingsRelay([]string{"--dir", play, "--data", data}); rc != 3 {
		t.Fatalf("off file: rc %d", rc)
	}
	if b, _ := os.ReadFile(filepath.Join(play, "config.ini")); string(b) != cfg {
		t.Fatalf("config.ini changed: %q", b)
	}
	if syncURL("YOUR_SERVER_IP:6999") != "http://127.0.0.1:1/api/settings/v2" {
		t.Fatal("GW_SYNC_URL must win")
	}
	t.Setenv("GW_SYNC_URL", "")
	if syncURL("YOUR_SERVER_IP:6999") != syncLiveURL || syncURL("YOUR_SERVER_IP:7000") != "" || syncURL("127.0.0.1:6999") != "" {
		t.Fatal("live gate")
	}
}

// a relay that died left config.ini on its port: the next start puts the real server back (Windows path)
func TestStaleRelayConfigRepaired(t *testing.T) {
	play, data := t.TempDir(), t.TempDir()
	os.WriteFile(filepath.Join(play, "config.ini"), []byte("[SERVER]\r\nPORT=54321\r\nIP=127.0.0.1\r\n"), 0o644)
	sd := syncStateDir(data, play)
	os.MkdirAll(sd, 0o755)
	os.WriteFile(filepath.Join(sd, "relay.json"), []byte(`{"pid":999999,"port":54321,"upstream":"YOUR_SERVER_IP:6999"}`), 0o644)
	t.Setenv("GW_SYNC", "0") // repaired even when sync is off
	if ensureSettingsRelay(data, play) {
		t.Fatal("no relay should run")
	}
	ini := filepath.Join(play, "config.ini")
	if iniValue(ini, "SERVER", "IP") != "YOUR_SERVER_IP" || iniValue(ini, "SERVER", "PORT") != "6999" {
		t.Fatalf("not repaired: %s:%s", iniValue(ini, "SERVER", "IP"), iniValue(ini, "SERVER", "PORT"))
	}
}

// Windows launch path: ensureSettingsRelay starts the relay process (here: this test binary), which points config.ini at
// itself; a second START finds it running; once it is gone, the next START puts the real server back.
func TestEnsureSettingsRelaySpawn(t *testing.T) {
	site := newFakeSite()
	srv := httptest.NewServer(site)
	defer srv.Close()
	t.Setenv("GW_SYNC_URL", srv.URL+"/api/settings/v2")
	t.Setenv("GW_SYNC", "")
	play, data := t.TempDir(), t.TempDir()
	os.WriteFile(filepath.Join(play, "config.ini"), []byte("[SERVER]\r\nPORT=6999\r\nIP=YOUR_SERVER_IP\r\n"), 0o644)
	if !ensureSettingsRelay(data, play) {
		b, _ := os.ReadFile(filepath.Join(data, "settings-sync.log"))
		t.Fatalf("relay did not start: %s", b)
	}
	rec := readRelayRecord(syncStateDir(data, play))
	if !pointsAtRelay(play, rec) || !pidAlive(rec.Pid) || rec.Upstream != "YOUR_SERVER_IP:6999" {
		t.Fatalf("record %+v", rec)
	}
	if !ensureSettingsRelay(data, play) { // "Start another window"
		t.Fatal("running relay not reused")
	}
	if r2 := readRelayRecord(syncStateDir(data, play)); r2.Pid != rec.Pid {
		t.Fatal("a second relay was started")
	}
	p, _ := os.FindProcess(rec.Pid)
	p.Kill() // dies without cleaning up (crash)
	for i := 0; i < 50 && pidAlive(rec.Pid); i++ {
		time.Sleep(100 * time.Millisecond)
	}
	t.Setenv("GW_SYNC", "0")
	ensureSettingsRelay(data, play)
	ini := filepath.Join(play, "config.ini")
	if iniValue(ini, "SERVER", "IP") != "YOUR_SERVER_IP" || iniValue(ini, "SERVER", "PORT") != "6999" {
		t.Fatalf("not repaired: %s:%s", iniValue(ini, "SERVER", "IP"), iniValue(ini, "SERVER", "PORT"))
	}
}

// Windows: the relay's exit check sees a GodsWar.exe running from the folder (process snapshot), and only that folder's.
func TestGameRunningAtWindows(t *testing.T) {
	if runtime.GOOS != "windows" {
		t.Skip("Mac: the Wine app passes --watch-pid")
	}
	root, other := t.TempDir(), t.TempDir()
	exe, _ := os.Executable()
	b, _ := os.ReadFile(exe)
	os.WriteFile(filepath.Join(root, "GodsWar.exe"), b, 0o755)
	if gameRunningAt(root) {
		t.Fatal("nothing runs yet")
	}
	c := exec.Command(filepath.Join(root, "GodsWar.exe"))
	c.Env = append(os.Environ(), "GW_TEST_FAKE_GAME=1")
	if err := c.Start(); err != nil {
		t.Fatal(err)
	}
	defer c.Process.Kill()
	time.Sleep(500 * time.Millisecond)
	if !gameRunningAt(root) {
		t.Fatal("running game not seen")
	}
	if gameRunningAt(other) {
		t.Fatal("another folder's game counted")
	}
	c.Process.Kill()
	c.Wait()
	time.Sleep(300 * time.Millisecond)
	if gameRunningAt(root) {
		t.Fatal("ended game still seen")
	}
}
