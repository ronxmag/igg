package main

// SETTINGS-SYNC launcher 1.2.2 tests: the empty-bar guard (both ways), uploads after a failed login pull, the
// "unmerged" mark, a late pull answer, the push of kept changes after the login pull, and the User-Agent.

import (
	"crypto/sha256"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"runtime"
	"strings"
	"sync"
	"testing"
	"time"
)

// the C guard's cases (setsync.c bar_slots, commit bf0aa1f2): numbered skillN / itemN slots that are not "-1"
func TestBarSlots(t *testing.T) {
	real := `<playerDB15 edition="1002" skill1="0" item1="-1" skill2="-1" item2="-1" skill9="3062" item9="-1" rskill="0" ritem="-1" />`
	for _, c := range []struct {
		file, elem string
		want       int
	}{
		{"Skill.xml", real, 2}, // skill1="0" is a set slot (an id), rskill / edition are not slots
		{"Skill.xml", `<playerDB15 edition="1002" skill1="-1" item1="-1" skill2="-1" rskill="0" ritem="-1" />`, 0},
		{"Skill.xml", `<playerDB15 skill="5" item="7" ritem="-1"/>`, 0},        // not numbered: not a slot
		{"Skill.xml", `<playerDB15 skill3="-1" item4="9046" ritem="-1"/>`, 1},  // an item on the bar counts
		{"Skill.xml", `<playerDB15 skill21="12" item21="-10" ritem="-1"/>`, 2}, // only exactly "-1" is empty
		{"Skill.xml", `<playerDB15 ritem="-1"/>`, 0},                           // no slots at all
		{"BagSet.xml", `<player15 skill1="3" />`, -1},                // not a skill bar
		{"HotbarSet.xml", `<playerDB15 layout="paged" ritem="-1"/>`, -1},
	} {
		if got := barSlots(c.file, []byte(c.elem)); got != c.want {
			t.Errorf("%s %s: %d, want %d", c.file, c.elem, got, c.want)
		}
	}
}

const (
	fullBar  = `<playerDB15 edition="1002" skill1="0" item1="-1" skill2="3062" item2="-1" rskill="0" ritem="-1" />`
	fullBar2 = `<playerDB15 edition="1002" skill1="0" item1="-1" skill2="-1" item2="-1" skill5="3062" item5="-1" rskill="0" ritem="-1" />`
	emptyBar = `<playerDB15 edition="1002" skill1="-1" item1="-1" skill2="-1" item2="-1" rskill="0" ritem="-1" />`
)

type guardRig struct {
	site *fakeSite
	srv  *httptest.Server
	url  string
	key  string
}

func newGuardRig(t *testing.T) *guardRig {
	site := newFakeSite()
	key := md5hex("pw")
	site.accounts["acc1"], site.chars["acc1"] = key, []int{15}
	srv := httptest.NewServer(site)
	t.Cleanup(srv.Close)
	return &guardRig{site, srv, srv.URL + "/api/settings/v2", key}
}

func (g *guardRig) setServer(content string, at int64) {
	g.site.mu.Lock()
	defer g.site.mu.Unlock()
	if g.site.rows["acc1"] == nil {
		g.site.rows["acc1"] = map[[2]string]fakeRow{}
	}
	g.site.rows["acc1"][[2]string{"Skill.xml", "playerDB15"}] = fakeRow{"SkillConfig", []byte(content), sha256.Sum256([]byte(content)), at}
}

func (g *guardRig) server() string {
	g.site.mu.Lock()
	defer g.site.mu.Unlock()
	return string(g.site.rows["acc1"][[2]string{"Skill.xml", "playerDB15"}].content)
}

func (g *guardRig) syncer(t *testing.T, dir string) (*Syncer, *strings.Builder) {
	var lg strings.Builder
	var mu sync.Mutex
	s := NewSyncer(dir, filepath.Join(dir, "st"), func(f string, a ...any) {
		mu.Lock()
		defer mu.Unlock()
		t.Logf(f, a...)
		lg.WriteString(f + "\n")
	})
	s.SetAccount("acc1", g.key, g.url)
	return s, &lg
}

func skillXML(elem string) string {
	return "<?xml version=\"1.0\" encoding=\"UTF-8\" ?>\r\n<!--this is SkillConfig-->\r\n<SkillConfig>\r\n    " + elem + "\r\n</SkillConfig>\r\n"
}

// push: a bar the game saved empty never replaces the server's bar with skills; a bar with one skill does
func TestPushEmptyBarGuard(t *testing.T) {
	g := newGuardRig(t)
	g.setServer(fullBar, time.Now().Unix()-600)
	dir := t.TempDir()
	s, lg := g.syncer(t, dir)
	if !s.Pull("acc1", 5*time.Second, time.Time{}).OK || !strings.Contains(readUser(dir, "Skill.xml"), fullBar) {
		t.Fatal("pull")
	}
	writeUser(t, dir, "Skill.xml", skillXML(emptyBar), time.Now().Add(time.Minute)) // the game saved an empty bar
	if r := s.Push("acc1", 5*time.Second); !r.OK || r.Guarded != 1 {
		t.Fatalf("push %+v", r)
	}
	if g.server() != fullBar {
		t.Fatalf("server bar replaced by an empty one: %q", g.server())
	}
	if !strings.Contains(lg.String(), "empty and the server's is not: not sent") {
		t.Fatal("guard not logged")
	}
	writeUser(t, dir, "Skill.xml", skillXML(fullBar2), time.Now().Add(2*time.Minute)) // one skill moved: a real change
	if r := s.Push("acc1", 5*time.Second); !r.OK || r.Guarded != 0 || g.server() != fullBar2 {
		t.Fatalf("real change not sent: %+v %q", r, g.server())
	}
	// empty here and empty on the server: nothing to guard (sent as any change)
	g.setServer(emptyBar, time.Now().Unix())
	s2, _ := g.syncer(t, t.TempDir())
	writeUser(t, s2.Dir, "Skill.xml", skillXML(`<playerDB15 edition="1002" skill1="-1" item1="-1" ritem="-1"/>`), time.Now().Add(time.Hour))
	s2.Pull("acc1", 5*time.Second, time.Time{})
	if r := s2.Push("acc1", 5*time.Second); !r.OK || r.Guarded != 0 {
		t.Fatalf("empty over empty guarded: %+v", r)
	}
}

// pull: the server's empty bar (e.g. cleared on another device) never replaces a bar with skills here
func TestPullEmptyBarGuard(t *testing.T) {
	g := newGuardRig(t)
	g.setServer(emptyBar, time.Now().Unix())
	dir := t.TempDir()
	writeUser(t, dir, "Skill.xml", skillXML(fullBar), time.Now().Add(-time.Hour)) // older than the server's copy
	s, lg := g.syncer(t, dir)
	r := s.Pull("acc1", 5*time.Second, time.Time{})
	if !r.OK || r.Guarded != 1 || !strings.Contains(readUser(dir, "Skill.xml"), fullBar) {
		t.Fatalf("pull %+v, file %q", r, readUser(dir, "Skill.xml"))
	}
	if !strings.Contains(lg.String(), "is empty: the bar here is kept") {
		t.Fatal("guard not logged")
	}
	// the other way round still works: an empty bar here takes the server's bar with skills
	g.setServer(fullBar2, time.Now().Unix())
	dir2 := t.TempDir()
	writeUser(t, dir2, "Skill.xml", skillXML(emptyBar), time.Now().Add(-time.Hour))
	s2, _ := g.syncer(t, dir2)
	if r := s2.Pull("acc1", 5*time.Second, time.Time{}); !r.OK || !strings.Contains(readUser(dir2, "Skill.xml"), fullBar2) {
		t.Fatalf("full server bar not applied over an empty one: %+v", r)
	}
}

// the login pull failed (site down): this session's uploads still go up once the site answers
func TestPushAfterFailedPull(t *testing.T) {
	g := newGuardRig(t)
	g.setServer(fullBar, time.Now().Unix()-600)
	dir := t.TempDir()
	s, _ := g.syncer(t, dir)
	if !s.Pull("acc1", 5*time.Second, time.Time{}).OK { // an earlier session synced this computer
		t.Fatal("first pull")
	}
	s, lg := g.syncer(t, dir) // a new session
	g.site.mu.Lock()
	g.site.down = true
	g.site.mu.Unlock()
	if s.Pull("acc1", 5*time.Second, time.Time{}).OK {
		t.Fatal("pull with the site down")
	}
	g.site.mu.Lock()
	g.site.down = false
	g.site.mu.Unlock()
	writeUser(t, dir, "Skill.xml", skillXML(fullBar2), time.Now().Add(time.Minute)) // the player moved a skill, Quit
	if r := s.Push("acc1", 5*time.Second); !r.OK || g.server() != fullBar2 {
		t.Fatalf("push after a failed pull: %+v, server %q", r, g.server())
	}
	if !strings.Contains(lg.String(), "character list fetched") {
		t.Fatal("character list not fetched")
	}
}

// a computer that never merged the account's bar (failed first pull, the game saved its default bar) does not
// overwrite it; the next login puts the account's bar in
func TestUnmergedNotPushed(t *testing.T) {
	g := newGuardRig(t)
	g.setServer(fullBar, time.Now().Unix()-600)
	dir := t.TempDir()
	s, lg := g.syncer(t, dir)
	g.site.mu.Lock()
	g.site.down = true
	g.site.mu.Unlock()
	s.Pull("acc1", 5*time.Second, time.Time{})
	g.site.mu.Lock()
	g.site.down = false
	g.site.mu.Unlock()
	def := `<playerDB15 edition="1002" skill1="0" item1="-1" skill2="-1" item2="-1" rskill="0" ritem="-1" />`
	writeUser(t, dir, "Skill.xml", skillXML(def), time.Now()) // newer than the server's copy
	if r := s.Push("acc1", 5*time.Second); !r.OK || g.server() != fullBar {
		t.Fatalf("default bar sent over the account's: %+v %q", r, g.server())
	}
	if !strings.Contains(lg.String(), "never merged here") {
		t.Fatal("not logged")
	}
	if r := s.Push("acc1", 5*time.Second); !r.OK || g.server() != fullBar { // a second push in the same session too
		t.Fatalf("second push sent it: %q", g.server())
	}
	st, _ := os.ReadFile(filepath.Join(dir, "st", "settings-sync.state"))
	if !strings.Contains(string(st), "Skill.xml playerDB15 unmerged") {
		t.Fatalf("state %q", st)
	}
	s2, _ := g.syncer(t, dir) // next login
	if r := s2.Pull("acc1", 5*time.Second, time.Time{}); !r.OK || !strings.Contains(readUser(dir, "Skill.xml"), fullBar) {
		t.Fatalf("next pull did not put the account's bar in: %+v %q", r, readUser(dir, "Skill.xml"))
	}
	// from then on normal: a real change goes up
	writeUser(t, dir, "Skill.xml", skillXML(fullBar2), time.Now().Add(time.Minute))
	if s2.Push("acc1", 5*time.Second); g.server() != fullBar2 {
		t.Fatalf("change after the merge not sent: %q", g.server())
	}
}

// an answer that arrives after the login hold is not merged, but the character list is kept for pushes
func TestLatePullNotMerged(t *testing.T) {
	g := newGuardRig(t)
	g.setServer(fullBar2, time.Now().Unix())
	dir := t.TempDir()
	writeUser(t, dir, "Skill.xml", skillXML(fullBar), time.Now().Add(-time.Hour))
	s, lg := g.syncer(t, dir)
	if r := s.Pull("acc1", 5*time.Second, time.Now().Add(-time.Millisecond)); !r.OK {
		t.Fatal("late pull")
	}
	if !strings.Contains(readUser(dir, "Skill.xml"), fullBar) || !strings.Contains(lg.String(), "not merged") {
		t.Fatalf("late answer merged: %q", readUser(dir, "Skill.xml"))
	}
	if _, _, chars, _, _, _ := s.account("acc1"); len(chars) != 1 {
		t.Fatal("character list not kept")
	}
}

// the requests say who they are; changes kept by the login pull can be sent straight away
func TestUserAgentAndKeptPush(t *testing.T) {
	g := newGuardRig(t)
	g.setServer(fullBar, time.Now().Unix()-600)
	var ua string
	h := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		ua = r.Header.Get("User-Agent")
		g.site.ServeHTTP(w, r)
	}))
	defer h.Close()
	dir := t.TempDir()
	writeUser(t, dir, "Skill.xml", skillXML(fullBar2), time.Now()) // changed here after the server's copy
	s := NewSyncer(dir, filepath.Join(dir, "st"), t.Logf)
	s.SetAccount("acc1", g.key, h.URL+"/api/settings/v2")
	r := s.Pull("acc1", 5*time.Second, time.Time{})
	if !r.OK || r.Kept != 1 {
		t.Fatalf("pull %+v", r)
	}
	if !strings.HasPrefix(ua, "gwlauncher/"+Version) {
		t.Fatalf("User-Agent %q", ua)
	}
	if s.Push("acc1", 5*time.Second); g.server() != fullBar2 {
		t.Fatalf("kept change not sent: %q", g.server())
	}
}

// the Wine app's relay helper: this launcher's file, else the newest copy (an update removed the running old one)
func TestHelperPath(t *testing.T) {
	if runtime.GOOS == "windows" { // no exec bits on Windows; the helper is only used on a Mac
		t.Skip("Mac only")
	}
	d := t.TempDir()
	newest := filepath.Join(d, "gwlauncher-1.2.2")
	os.WriteFile(newest, []byte("x"), 0o755)
	gone := filepath.Join(d, "gwlauncher-1.2.1")
	if got := helperPath(gone, newest); got != newest {
		t.Fatalf("removed copy: %q", got)
	}
	os.WriteFile(gone, []byte("x"), 0o755)
	if got := helperPath(gone, newest); got != gone {
		t.Fatalf("own file: %q", got)
	}
	notExec := filepath.Join(d, "plain")
	os.WriteFile(notExec, []byte("x"), 0o644)
	if got := helperPath(notExec, ""); got != "" {
		t.Fatalf("not executable: %q", got)
	}
	if got := helperPath("", ""); got != "" {
		t.Fatalf("nothing: %q", got)
	}
}
