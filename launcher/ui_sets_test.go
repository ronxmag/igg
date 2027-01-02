package main

import (
	"bytes"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"testing"
)

// A real client with both sets (GW_UISET_CLIENT, e.g. ~/gw-release-rig/stepC-sets) is copied and switched
// normal -> compact -> large -> compact -> normal: every switch carries the set, and normal gives back the exact files.
func TestUISetRoundTrip(t *testing.T) {
	src := os.Getenv("GW_UISET_CLIENT")
	if src == "" {
		t.Skip("GW_UISET_CLIENT not set")
	}
	root := filepath.Join(t.TempDir(), "c")
	if out, err := exec.Command("cp", "-cR", src, root).CombinedOutput(); err != nil {
		t.Fatal(string(out))
	}
	exe0, _ := os.ReadFile(filepath.Join(root, "GodsWar.exe"))
	lvl := filepath.Join(root, "Localization/en_us/UI/XML/LevelExp.xml")
	lvl0, _ := os.ReadFile(lvl)
	for _, c := range []struct{ ui, want string }{{UICompact, "0,952,1280,960"}, {UILarge, "0,1192,1600,1200"},
		{UICompact, "0,952,1280,960"}, {UINormal, "0,760,1024,768"}} {
		if err := setUISet(root, c.ui); err != nil {
			t.Fatal(err)
		}
		b, _ := os.ReadFile(lvl)
		if !strings.Contains(string(b), c.want) {
			t.Fatalf("%s: LevelExp not %s", c.ui, c.want)
		}
	}
	exe1, _ := os.ReadFile(filepath.Join(root, "GodsWar.exe"))
	lvl1, _ := os.ReadFile(lvl)
	if !bytes.Equal(exe0, exe1) || !bytes.Equal(lvl0, lvl1) {
		t.Fatal("normal is not byte-exact")
	}
	if _, err := os.Stat(filepath.Join(root, ".ui-stock")); err == nil {
		t.Fatal(".ui-stock left behind")
	}
}

func TestUIAdoptAndApply(t *testing.T) {
	home := t.TempDir()
	t.Setenv("HOME", home)
	root, data := t.TempDir(), t.TempDir()
	ini := filepath.Join(root, displayIniRel)
	os.MkdirAll(filepath.Dir(ini), 0o755)
	os.WriteFile(ini, []byte("[Display]\r\nWidth=1280\r\nHeight=960\r\nFull=0\r\nUIScale=large\r\nSaved=500\r\n"), 0o644)
	if st := adoptGameDisplay(data, root, "windows", EngineWine); st.UI != UILarge {
		t.Fatalf("UI not adopted: %+v", st)
	}
	os.WriteFile(ini, []byte("[Display]\nWidth=1280\nHeight=960\nFull=0\nSaved=600\n"), 0o644) // pre-step-C file
	if st := adoptGameDisplay(data, root, "windows", EngineWine); st.UI != UILarge {
		t.Fatalf("a file without UIScale must not reset the interface: %+v", st)
	}
	// Mac Wine app: GW_UI
	if err := applyUI(root, "mac", EngineWine, UICompact); err != nil {
		t.Fatal(err)
	}
	conf := filepath.Join(home, "Library", "Application Support", "GodsWar", "settings.conf")
	if v := strings.Trim(keyValue(conf, "GW_UI"), `"`); v != "large" {
		t.Fatalf("GW_UI=%s", v)
	}
	// Native: left alone (review M2)
	nat := filepath.Join(root, NativeApp, "Contents", "Resources", "settings.ini")
	os.MkdirAll(filepath.Dir(nat), 0o755)
	os.WriteFile(nat, []byte("layout=stock\n"), 0o644)
	applyUI(root, "mac", EngineNative, UILarge)
	if v := keyValue(nat, "layout"); v != "stock" {
		t.Fatalf("native layout=%s", v)
	}
}

// Review M1: an exe that cannot be written (a running game on Windows) leaves the folder exactly as it was.
func TestUISetLockedExe(t *testing.T) {
	src := os.Getenv("GW_UISET_CLIENT")
	if src == "" {
		t.Skip("GW_UISET_CLIENT not set")
	}
	root := filepath.Join(t.TempDir(), "c")
	if out, err := exec.Command("cp", "-cR", src, root).CombinedOutput(); err != nil {
		t.Fatal(string(out))
	}
	lvl := filepath.Join(root, "Localization/en_us/UI/XML/LevelExp.xml")
	before, _ := os.ReadFile(lvl)
	exe := filepath.Join(root, "GodsWar.exe")
	os.Chmod(exe, 0o444)
	defer os.Chmod(exe, 0o644)
	if err := setUISet(root, UILarge); err == nil {
		t.Fatal("expected an error on a read-only exe")
	}
	after, _ := os.ReadFile(lvl)
	if !bytes.Equal(before, after) {
		t.Fatal("layouts switched although the exe was not")
	}
	if _, err := os.Stat(filepath.Join(root, ".ui-mode")); err == nil {
		t.Fatal(".ui-mode written")
	}
}

// Review M1 (final round): Size=0 = only the interface size changed in the game: adopt the interface, keep the window size.
func TestUIOnlyKeepsSize(t *testing.T) {
	root, data := t.TempDir(), t.TempDir()
	ini := filepath.Join(root, displayIniRel)
	os.MkdirAll(filepath.Dir(ini), 0o755)
	writeState(data, State{Display: "full", DisplaySavedAt: 10})
	os.WriteFile(ini, []byte("[Display]\r\nWidth=1728\r\nHeight=1117\r\nFull=0\r\nUIScale=compact\r\nSize=0\r\nSaved=20\r\n"), 0o644)
	st := adoptGameDisplay(data, root, "windows", EngineWine) // same reader for every runner; the Windows path is the root
	if st.Display != "full" || st.UI != UICompact {
		t.Fatalf("got %+v", st)
	}
}

// Lead's guard: a layout write that fails mid-switch falls back to Normal (stock exe, stock layouts, .ui-mode stock).
func TestUISetFailureFallsBack(t *testing.T) {
	src := os.Getenv("GW_UISET_CLIENT")
	if src == "" {
		t.Skip("GW_UISET_CLIENT not set")
	}
	root := filepath.Join(t.TempDir(), "c")
	if out, err := exec.Command("cp", "-cR", src, root).CombinedOutput(); err != nil {
		t.Fatal(string(out))
	}
	exe0, _ := os.ReadFile(filepath.Join(root, "GodsWar.exe"))
	lvl := filepath.Join(root, "Localization/en_us/UI/XML/LevelExp.xml")
	lvl0, _ := os.ReadFile(lvl)
	locked := filepath.Join(root, "Localization/en_us/UI/XML/LoginUI.xml") // late in the walk: earlier files are already switched
	os.Chmod(locked, 0o444)
	defer os.Chmod(locked, 0o644)
	if err := setUISet(root, UILarge); err == nil {
		t.Fatal("expected an error")
	}
	exe1, _ := os.ReadFile(filepath.Join(root, "GodsWar.exe"))
	lvl1, _ := os.ReadFile(lvl)
	m, _ := os.ReadFile(filepath.Join(root, ".ui-mode"))
	if !bytes.Equal(exe0, exe1) || !bytes.Equal(lvl0, lvl1) || strings.TrimSpace(string(m)) != "stock" {
		t.Fatalf("not back to normal: exe same %v, LevelExp same %v, mode %q", bytes.Equal(exe0, exe1), bytes.Equal(lvl0, lvl1), m)
	}
}

// 1.0.9: a widescreen set (client 1.5.10 UISets/1920x1080) switches; normal is byte-exact. The aspect follows the window
// (setAspect / windowAspect from config.ini) and goes back to stock.
func TestUISetWidescreen(t *testing.T) {
	src := os.Getenv("GW_UISET_CLIENT_WIDE")
	if src == "" {
		t.Skip("GW_UISET_CLIENT_WIDE not set")
	}
	root := filepath.Join(t.TempDir(), "c")
	if out, err := exec.Command("cp", "-cR", src, root).CombinedOutput(); err != nil {
		t.Fatal(string(out))
	}
	exe := filepath.Join(root, "GodsWar.exe")
	exe0, _ := os.ReadFile(exe)
	for _, ui := range []string{"1920x1080", "1366x768", UICompact, "2560x1600"} {
		if err := setUISet(root, ui); err != nil {
			t.Fatal(ui, err)
		}
		m, _ := os.ReadFile(filepath.Join(root, ".ui-mode"))
		if uiFromMode(string(m)) != ui {
			t.Fatalf("%s: mode %q", ui, m)
		}
	}
	ini := filepath.Join(root, "config.ini")
	setIniValue(ini, "SYSTEM", "SCREENWIDTH", "1920")
	setIniValue(ini, "SYSTEM", "SCREENHEIGHT", "1080")
	if err := windowAspect(root); err != nil {
		t.Fatal(err)
	}
	b, _ := os.ReadFile(exe)
	if string(b[aspectOff:aspectOff+4]) != string(aspectFor(1920, 1080)) {
		t.Fatal("aspect not written from config.ini")
	}
	if err := setAspect(root, 1366, 768); err != nil { // one this launcher wrote can be changed again
		t.Fatal(err)
	}
	if err := setUISet(root, UINormal); err != nil {
		t.Fatal(err)
	}
	if err := setAspect(root, 0, 0); err != nil {
		t.Fatal(err)
	}
	b, _ = os.ReadFile(exe)
	if !bytes.Equal(b, exe0) {
		t.Fatal("normal + stock aspect is not byte-exact")
	}
}

// 1.0.9: START on Windows with a 16:9 choice on a 1728x1117 screen: the window shrinks with its shape (1600x900), the
// interface set is the one chosen (1920x1080), and the picture aspect follows the window (16:9).
func TestStartSequenceWidescreen(t *testing.T) {
	src := os.Getenv("GW_UISET_CLIENT_WIDE")
	if src == "" {
		t.Skip("GW_UISET_CLIENT_WIDE not set")
	}
	root := filepath.Join(t.TempDir(), "c")
	if out, err := exec.Command("cp", "-cR", src, root).CombinedOutput(); err != nil {
		t.Fatal(string(out))
	}
	size := fitSizeOn("1920x1080", sizesThatFit(1728, 1117, false), 1728, 1117, false)
	if size != "1600x900" {
		t.Fatalf("fit: %s", size)
	}
	if err := applyDisplay(root, "windows", EngineWine, size, ""); err != nil {
		t.Fatal(err)
	}
	if err := applyUI(root, "windows", EngineWine, "1920x1080"); err != nil {
		t.Fatal(err)
	}
	if err := windowAspect(root); err != nil {
		t.Fatal(err)
	}
	ini := filepath.Join(root, "config.ini")
	if iniValue(ini, "SYSTEM", "SCREENWIDTH") != "1600" || iniValue(ini, "SYSTEM", "SCREENHEIGHT") != "900" {
		t.Fatal("window size not written")
	}
	m, _ := os.ReadFile(filepath.Join(root, ".ui-mode"))
	b, _ := os.ReadFile(filepath.Join(root, "GodsWar.exe"))
	if strings.TrimSpace(string(m)) != "1920x1080" || string(b[aspectOff:aspectOff+4]) != string(aspectFor(1600, 900)) {
		t.Fatalf("mode %q aspect %x", m, b[aspectOff:aspectOff+4])
	}
}

// Launcher 1.2.5: the picture's shape follows the window for the original program and for ours (larger since client 1.5.39,
// with sections named .gw...), any other program stays as it is, and the reset before an update gives back the same bytes.
func TestAspectKnownPrograms(t *testing.T) {
	prog := func(size int, section string) []byte {
		b := make([]byte, size)
		copy(b, "MZ")
		copy(b[600:], section)
		copy(b[aspectOff:], aspectStock)
		return b
	}
	cases := []struct {
		name    string
		exe     []byte
		touched bool
	}{
		{"original", prog(6676480, ".text"), true},
		{"ours, camera", prog(6692864, ".gwcam"), true},
		{"ours, dress", prog(6705152, ".gwdress"), true},
		{"unknown, other size", prog(6705152, ".text"), false},
		{"unknown, a .gw name of somebody else", prog(6705152, ".gwother"), false},
		{"a section name past the header", append(prog(6705152, ".text"), ".gwcam"...), false},
		{"no program", append([]byte("xx"), prog(6705152, ".gwcam")[2:]...), false},
		{"too short", []byte("MZ .gwcam"), false},
		{"known, but no shape at the place", func() []byte { b := prog(6705152, ".gwcam"); copy(b[aspectOff:], "\x00\x00\x00\x00"); return b }(), false},
	}
	if p := os.Getenv("GW_ASPECT_EXE"); p != "" { // the program of a release
		b, err := os.ReadFile(p)
		if err != nil {
			t.Fatal(err)
		}
		cases = append(cases, struct {
			name    string
			exe     []byte
			touched bool
		}{p, b, true})
	}
	for _, c := range cases {
		root := t.TempDir()
		exe := filepath.Join(root, "GodsWar.exe")
		os.WriteFile(exe, c.exe, 0o755)
		if err := setAspect(root, 1920, 1080); err != nil {
			t.Fatal(c.name, err)
		}
		b, _ := os.ReadFile(exe)
		want := bytes.Clone(c.exe)
		if c.touched {
			copy(want[aspectOff:], aspectFor(1920, 1080))
		}
		if !bytes.Equal(b, want) {
			t.Errorf("%s: touched wrongly or not at all", c.name)
		}
		if err := setAspect(root, 0, 0); err != nil {
			t.Fatal(c.name, err)
		}
		if b, _ = os.ReadFile(exe); !bytes.Equal(b, c.exe) {
			t.Errorf("%s: the reset does not give the same bytes", c.name)
		}
	}
	if err := setAspect(t.TempDir(), 1920, 1080); err != nil {
		t.Error("no program at all:", err)
	}
}
