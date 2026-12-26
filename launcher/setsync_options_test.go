package main

import (
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

const optFull = "[Game]\r\nTargetDrops=0\r\n[Messages]\r\nCharExp=1\r\nPetExp=1\r\nPickup=1\r\nMoney=1\r\nPoints=1\r\nOthers=0\r\n"

var optCases = []struct{ name, ini, elem, put, want string }{
	{"what the game writes", optFull, `<player0 TargetDrops="0" CharExp="1" PetExp="1" Pickup="1" Money="1" Points="1" Others="0" />`,
		`<player0 TargetDrops="1" Others="1" />`,
		"[Game]\r\nTargetDrops=1\r\n[Messages]\r\nCharExp=1\r\nPetExp=1\r\nPickup=1\r\nMoney=1\r\nPoints=1\r\nOthers=1\r\n"},
	{"no file", "", "", `<player0 TargetDrops="0" CharExp="0" Others="1" />`, "[Game]\r\nTargetDrops=0\r\n[Messages]\r\nCharExp=0\r\nOthers=1\r\n"},
	{"screen, window and folder lines stay and are never sent", "[Display]\nWidth=1920\nFull=1\nPickup=0\n[Game]\nPath=C:\\x\nTargetDrops=1\n\n[Messages]\nCharExp=1\n",
		`<player0 TargetDrops="1" CharExp="1" />`, `<player0 TargetDrops="0" Pickup="0" Width="800" />`,
		"[Display]\nWidth=1920\nFull=1\nPickup=0\n[Game]\nPath=C:\\x\nTargetDrops=0\n\n[Messages]\nCharExp=1\nPickup=0\n"},
	{"odd values are not sent; no newline at the end", "[game]\nTargetDrops = 7\n[MESSAGES]\n money = 0 ", `<player0 Money="0" />`, `<player0 TargetDrops="1" />`,
		"[game]\nTargetDrops=1\n[MESSAGES]\n money = 0 \n"},
	{"nothing the site would refuse: true, 1.0, 2, empty", "[Game]\r\nTargetDrops=true\r\n[Messages]\r\nCharExp=1.0\r\nPetExp=2\r\nPickup=\r\n", "", `<player0 PetExp="1" />`,
		"[Game]\r\nTargetDrops=true\r\n[Messages]\r\nCharExp=1.0\r\nPetExp=1\r\nPickup=\r\n"},
	{"a key twice: the first counts; the same key elsewhere does not", "[Messages]\nMoney=0\nMoney=1\n[Other]\nMoney=1\nPoints=1\n", `<player0 Money="0" />`, `<player0 Money="1" />`,
		"[Messages]\nMoney=1\nMoney=1\n[Other]\nMoney=1\nPoints=1\n"},
	{"a byte order mark hides only its own section line", "\xef\xbb\xbf[Game]\nTargetDrops=1\n[Messages]\nOthers=1\n", `<player0 Others="1" />`, `<player0 Others="0" />`,
		"\xef\xbb\xbf[Game]\nTargetDrops=1\n[Messages]\nOthers=0\n"},
	{"key order in the file does not matter", "[Messages]\nOthers=1\nCharExp=0\n[Game]\nTargetDrops=1\n", `<player0 TargetDrops="1" CharExp="0" Others="1" />`, `<player0 CharExp="1" />`,
		"[Messages]\nOthers=1\nCharExp=1\n[Game]\nTargetDrops=1\n"},
}

func TestOptions(t *testing.T) {
	for _, c := range optCases {
		if got := optElement([]byte(c.ini)); got != c.elem {
			t.Errorf("%s: element %q want %q", c.name, got, c.elem)
		}
		if got := string(optMerge([]byte(c.ini), c.put)); got != c.want {
			t.Errorf("%s: merge\n%q want\n%q", c.name, got, c.want)
		}
	}
}

// the C host's opt_* functions (setsync.c) give the same answers
func TestOptionsSameAsNativeHost(t *testing.T) {
	cc, err := exec.LookPath("cc")
	src, rerr := os.ReadFile("../native/host/setsync.c")
	if err != nil || rerr != nil {
		t.Skip("no C compiler or no native source here")
	}
	s := string(src)
	cut := func(a, b string) string {
		i := strings.Index(s, a)
		j := strings.Index(s[i:], b)
		if i < 0 || j < 0 {
			t.Fatalf("setsync.c: no %q", a)
		}
		return s[i : i+j]
	}
	dir := t.TempDir()
	code := "#include <stdio.h>\n#include <stdlib.h>\n#include <string.h>\n#include <strings.h>\n#include <ctype.h>\n#include <stdarg.h>\ntypedef unsigned char u8;\n" +
		cut("// growable string", "// -------") + cut("#define OPT_FILE", "// a synced file as the element code") +
		"int main(int c, char **v) { size_t n; char *r = v[1][0] == 'e' ? opt_xml(v[2], &n) : opt_merge(v[2][0] ? v[2] : NULL, v[3], &n); fwrite(r, 1, n, stdout); return 0; }\n"
	os.WriteFile(filepath.Join(dir, "o.c"), []byte(code), 0o644)
	bin := filepath.Join(dir, "o")
	if out, err := exec.Command(cc, "-fsanitize=address,undefined", "-o", bin, filepath.Join(dir, "o.c")).CombinedOutput(); err != nil {
		t.Fatalf("%v %s", err, out)
	}
	for _, c := range optCases {
		e, err1 := exec.Command(bin, "e", c.ini).Output()
		m, err2 := exec.Command(bin, "m", c.ini, c.put).Output()
		if err1 != nil || err2 != nil || string(e) != "<GameOptions>\n"+c.elem+"\n</GameOptions>\n" || string(m) != c.want {
			t.Errorf("%s: C element %q, merge %q (%v %v)", c.name, e, m, err1, err2)
		}
	}
}

// two computers and two accounts in one folder
func TestOptionsSync(t *testing.T) {
	g := newGuardRig(t)
	g.site.accounts["acc2"], g.site.chars["acc2"] = g.key, []int{3}
	now := time.Now().Unix()
	g.site.now = func() int64 { return now }
	mac, pc := t.TempDir(), t.TempDir()
	off := strings.Replace(optFull, "Pickup=1", "Pickup=0", 1)

	writeUser(t, mac, "Game.ini", off, time.Unix(now-100, 0))
	a, _ := g.syncer(t, mac)
	a.Pull("acc1", 5*time.Second, time.Time{})
	if a.Push("acc1", 5*time.Second); !strings.Contains(string(g.site.rows["acc1"][[2]string{optFile, optElem}].content), `Pickup="0"`) {
		t.Fatal("not stored")
	}
	// a computer this account never synced: the account's choices win even over a newer file; its own lines stay
	writeUser(t, pc, "Game.ini", "[Display]\r\nWidth=800\r\n"+optFull, time.Unix(now+500, 0))
	b, _ := g.syncer(t, pc)
	if b.Pull("acc1", 5*time.Second, time.Time{}); readUser(pc, "Game.ini") != "[Display]\r\nWidth=800\r\n"+off {
		t.Fatalf("%q", readUser(pc, "Game.ini"))
	}
	// the player changes a switch there: it reaches the first computer
	now += 60
	writeUser(t, pc, "Game.ini", strings.Replace(off, "CharExp=1", "CharExp=0", 1), time.Unix(now, 0))
	b.Push("acc1", 5*time.Second)
	if a.Pull("acc1", 5*time.Second, time.Time{}); !strings.Contains(readUser(mac, "Game.ini"), "CharExp=0") {
		t.Fatal("the change did not come back")
	}
	// a second account in the same folder has its own choices, and neither overwrites the other's
	g.site.rows["acc2"] = map[[2]string]fakeRow{}
	b.SetAccount("acc2", g.key, g.url)
	b.Pull("acc2", 5*time.Second, time.Time{})
	now += 60
	writeUser(t, pc, "Game.ini", optFull, time.Unix(now, 0))
	b.Push("acc2", 5*time.Second)
	b.Pull("acc1", 5*time.Second, time.Time{})
	if s := readUser(pc, "Game.ini"); !strings.Contains(s, "CharExp=0") || !strings.Contains(s, "Pickup=0") {
		t.Fatalf("acc1 did not get its own choices back: %q", s)
	}
	b.Pull("acc2", 5*time.Second, time.Time{})
	if readUser(pc, "Game.ini") != optFull {
		t.Fatalf("acc2: %q", readUser(pc, "Game.ini"))
	}
}
