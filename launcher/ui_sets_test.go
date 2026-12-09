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
