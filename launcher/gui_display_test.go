package main

import (
	"os"
	"path/filepath"
	"strings"
	"testing"
)

// DISPLAY (1.0.6): each game gets the size and sound where it reads them, and Settings reads them back.
func TestApplyDisplay(t *testing.T) {
	home := t.TempDir()
	t.Setenv("HOME", home)
	t.Setenv("USERPROFILE", home)
	root := t.TempDir()
	ini := filepath.Join(root, "config.ini")
	os.WriteFile(ini, []byte("[SYSTEM]\r\nSCREENWIDTH=1024\r\nSCREENHEIGHT=768\r\nISWINDOWS=0\r\nSOUND=1\r\n"), 0o644)
	if err := applyDisplay(root, "windows", EngineWine, "1440x900", SoundOff); err != nil {
		t.Fatal(err)
	}
	if iniValue(ini, "SYSTEM", "SCREENWIDTH") != "1440" || iniValue(ini, "SYSTEM", "SCREENHEIGHT") != "900" ||
		iniValue(ini, "SYSTEM", "ISWINDOWS") != "0" || iniValue(ini, "SYSTEM", "FULL_WINDOWS") != "0" || iniValue(ini, "SYSTEM", "SOUND") != "0" {
		b, _ := os.ReadFile(ini)
		t.Fatalf("windows config.ini: %q", b)
	}
	if s, snd := installedDisplay(State{ClientRoot: root}, "windows", EngineWine); s != "1440x900" || snd != SoundOff {
		t.Fatalf("windows read-back %s %s", s, snd)
	}
	// Mac Wine: settings.conf sizes ("auto" = full screen) and SOUND in the prefix's config.ini
	os.MkdirAll(filepath.Join(root, "GodsWar.app", "Contents"), 0o755)
	pini := filepath.Join(home, "Library", "Application Support", "GodsWar", "prefix.noindex", "drive_c", "GodsWar", "config.ini")
	os.MkdirAll(filepath.Dir(pini), 0o755)
	os.WriteFile(pini, []byte("[SYSTEM]\r\nSOUND=1\r\n"), 0o644)
	if err := applyDisplay(root, "mac", EngineWine, "full", SoundOff); err != nil {
		t.Fatal(err)
	}
	conf := filepath.Join(home, "Library", "Application Support", "GodsWar", "settings.conf")
	if keyValue(conf, "GW_WIDTH") != `"auto"` || keyValue(conf, "GW_HEIGHT") != `"auto"` || iniValue(pini, "SYSTEM", "SOUND") != "0" {
		b, _ := os.ReadFile(conf)
		t.Fatalf("wine settings: %q", b)
	}
	applyDisplay(root, "mac", EngineWine, "1280x960", SoundOn)
	if s, snd := installedDisplay(State{ClientRoot: root}, "mac", EngineWine); s != "1280x960" || snd != SoundOn {
		t.Fatalf("wine read-back %s %s", s, snd)
	}
	// Native: uisize in % of 1024x768 and sound=
	ns := filepath.Join(root, NativeApp, "Contents", "Resources", "settings.ini")
	os.MkdirAll(filepath.Dir(ns), 0o755)
	os.WriteFile(ns, []byte("sound=1\nuisize=auto\n"), 0o644)
	applyDisplay(root, "mac", EngineNative, "1600x1200", SoundOff)
	b, _ := os.ReadFile(ns)
	if !strings.Contains(string(b), "uisize=156\n") || !strings.Contains(string(b), "sound=0\n") {
		t.Fatalf("native: %q", b)
	}
	if s, snd := installedDisplay(State{NativeRoot: root}, "mac", EngineNative); s != "1600x1200" || snd != SoundOff {
		t.Fatalf("native read-back %s %s", s, snd)
	}
	// 0.8.5: the distributed Native keeps settings.ini in Application Support (the launcher wrote only the bundle copy
	// before); a chosen size goes in as width/height and replaces a remembered drag (winw/winh)
	sup := filepath.Join(home, "Library", "Application Support", "GodsWar Native", "settings.ini")
	os.MkdirAll(filepath.Dir(sup), 0o755)
	os.WriteFile(sup, []byte("# x\nwidth=1024\nheight=768\nsound=1\nwinw=1198\nwinh=903\nuisize=117\n"), 0o600)
	applyDisplay(root, "mac", EngineNative, "1600x900", SoundOff)
	b, _ = os.ReadFile(sup)
	if got := string(b); got != "# x\nwidth=1600\nheight=900\nsound=0\nuisize=117\n" {
		t.Fatalf("native support settings: %q", got)
	}
	if st, _ := os.Stat(sup); st.Mode().Perm() != 0o600 {
		t.Fatalf("native settings mode %v", st.Mode().Perm())
	}
	if s, snd := installedDisplay(State{NativeRoot: root}, "mac", EngineNative); s != "1600x900" || snd != SoundOff {
		t.Fatalf("native support read-back %s %s", s, snd)
	}
	// Play applies the stored size at every start: the same size again keeps a drag the player made since
	os.WriteFile(sup, []byte("width=1600\nheight=900\nwinw=1400\nwinh=800\nuisize=117\n"), 0o600)
	applyDisplay(root, "mac", EngineNative, "1600x900", "")
	if b, _ = os.ReadFile(sup); !strings.Contains(string(b), "winw=1400\n") || !strings.Contains(string(b), "winh=800\n") {
		t.Fatalf("native drag lost on a repeat apply: %q", b)
	}
	applyDisplay(root, "mac", EngineNative, "full", "")
	if b, _ = os.ReadFile(sup); !strings.Contains(string(b), "uisize=auto\n") || !strings.Contains(string(b), "width=1600\n") {
		t.Fatalf("native full: %q", b)
	}
	if s, _ := installedDisplay(State{NativeRoot: root}, "mac", EngineNative); s != "full" {
		t.Fatalf("native full read-back %s", s)
	}
	// "" leaves everything as it is
	os.WriteFile(ini, []byte("[SYSTEM]\r\nSCREENWIDTH=800\r\n"), 0o644)
	applyDisplay(root, "windows", EngineWine, "", "")
	if iniValue(ini, "SYSTEM", "SCREENWIDTH") != "800" {
		t.Fatal("untouched size changed")
	}
}

func TestDesktopSizeWindows(t *testing.T) {
	w, h := gameScreenSize()
	t.Logf("desktop %dx%d", w, h)
	if (w > 0) != (h > 0) {
		t.Fatal("half a size")
	}
}

// 1.0.7: Windows full screen is borderless (FULL_WINDOWS=1), never exclusive (ISWINDOWS=1 stops the client); 1.0.6's
// ISWINDOWS=1 reads back as full screen and is repaired on the next START.
func TestWindowsFullScreenBorderless(t *testing.T) {
	root := t.TempDir()
	ini := filepath.Join(root, "config.ini")
	os.WriteFile(ini, []byte("[SYSTEM]\r\nSCREENWIDTH=1920\r\nSCREENHEIGHT=1080\r\nISWINDOWS=1\r\nFULL_WINDOWS=0\r\n"), 0o644)
	if s, _ := installedDisplay(State{ClientRoot: root}, "windows", EngineWine); s != "full" {
		t.Fatalf("1.0.6 full screen read back as %q", s)
	}
	applyDisplay(root, "windows", EngineWine, "full", "")
	if iniValue(ini, "SYSTEM", "ISWINDOWS") != "0" || iniValue(ini, "SYSTEM", "FULL_WINDOWS") != "1" {
		b, _ := os.ReadFile(ini)
		t.Fatalf("full: %q", b)
	}
	applyDisplay(root, "windows", EngineWine, "1024x768", "")
	if iniValue(ini, "SYSTEM", "FULL_WINDOWS") != "0" || iniValue(ini, "SYSTEM", "SCREENWIDTH") != "1024" {
		t.Fatal("back to a window")
	}
}

func TestSizesThatFit(t *testing.T) {
	if got := sizesThatFit(1000, 643, false); len(got) != 1 || got[0].ID != "800x600" {
		t.Fatalf("200%% VM screen: %v", got)
	}
	if got := sizesThatFit(1920, 1080, false); func() bool {
		for _, d := range got {
			if d.ID == "1920x1080" || d.ID == "1600x1200" {
				return true
			}
		}
		return false
	}() || len(got) < 5 {
		t.Fatalf("1080p: %v", got)
	}
	if got := sizesThatFit(1440, 812, true); func() bool { // MacBook Air, Dock shown (review): 1024x768 yes, 1280x960 no
		has := map[string]bool{}
		for _, d := range got {
			has[d.ID] = true
		}
		return !has["1024x768"] || has["1280x960"]
	}() {
		t.Fatalf("mac 1440x900: %v", got)
	}
	if len(sizesThatFit(0, 0, false)) != len(DisplaySizes) || len(sizesThatFit(300, 200, false)) != 1 {
		t.Fatal("unknown or tiny screen")
	}
}

func TestVolumes(t *testing.T) {
	home := t.TempDir()
	t.Setenv("HOME", home)
	t.Setenv("USERPROFILE", home) // os.UserHomeDir on Windows (review)
	root := t.TempDir()
	f := filepath.Join(root, systemSetupRel)
	// no file yet: created with both values
	if err := applyVolumes(root, "windows", EngineWine, "30", ""); err != nil {
		t.Fatal(err)
	}
	if m, e := installedVolumes(State{ClientRoot: root}, "windows", EngineWine); m != "30" || e != "100" {
		t.Fatalf("new file %s %s", m, e)
	}
	// existing file: only the chosen value changes, the rest is kept
	os.WriteFile(f, []byte("<?xml version=\"1.0\" encoding=\"UTF-8\" ?>\r\n<SystemSetup>\r\n    <System edition=\"1005\" MUSIC=\"1.000000\" SOUND=\"0.500000\" />\r\n</SystemSetup>\r\n"), 0o644)
	applyVolumes(root, "windows", EngineWine, "", "80")
	b, _ := os.ReadFile(f)
	if !strings.Contains(string(b), `edition="1005" MUSIC="1.000000" SOUND="0.800000"`) {
		t.Fatalf("edit: %q", b)
	}
	// Wine: every account folder of the prefix
	os.MkdirAll(filepath.Join(root, "GodsWar.app", "Contents"), 0o755)
	pre := filepath.Join(home, "Library", "Application Support", "GodsWar", "prefix.noindex", "drive_c")
	for _, d := range []string{"GodsWar", "GodsWar-alt"} {
		os.MkdirAll(filepath.Join(pre, d), 0o755)
	}
	applyVolumes(root, "mac", EngineWine, "50", "60")
	for _, d := range []string{"GodsWar", "GodsWar-alt"} {
		b, _ := os.ReadFile(filepath.Join(pre, d, systemSetupRel))
		if !strings.Contains(string(b), `MUSIC="0.500000" SOUND="0.600000"`) {
			t.Fatalf("wine %s: %q", d, b)
		}
	}
	// Native: the app's run folder
	applyVolumes(root, "mac", EngineNative, "0", "100")
	if m, e := installedVolumes(State{NativeRoot: root}, "mac", EngineNative); m != "0" || e != "100" {
		t.Fatalf("native %s %s", m, e)
	}
	if stepVolume("95", 10) != "100" || stepVolume("100", -10) != "90" || stepVolume("", -10) != "90" || stepVolume("0", -10) != "0" {
		t.Fatal("steps")
	}
}

// Review 1.0.7: Settings stores volumes only after - / +, so a Save for another reason never overwrites the game's own
// Sound window; and a saved size the screen cannot show becomes the largest that fits.
func TestVolumesOnlyWhenTouched(t *testing.T) {
	dir := t.TempDir()
	t.Setenv("HOME", dir)
	t.Setenv("USERPROFILE", dir)
	writeState(dir, State{})
	a := newGUIApp(&Config{DataDir: dir, Platform: "windows", Version: Version, Engine: EngineWine})
	a.click("settings")
	a.click("models2")
	a.click("confirm")
	if st := readState(dir); st.Music != "" || st.Effects != "" {
		t.Fatalf("untouched volumes stored: %+v", st)
	}
	a.click("settings")
	a.click("musicDown")
	a.click("confirm")
	if st := readState(dir); st.Music != "90" {
		t.Fatalf("music not stored: %+v", st)
	}
}

// 1.0.8: the game's own Display window (Display.ini) wins when it was saved after the launcher's last size choice.
func TestAdoptGameDisplay(t *testing.T) {
	root, data := t.TempDir(), t.TempDir()
	ini := filepath.Join(root, displayIniRel)
	os.MkdirAll(filepath.Dir(ini), 0o755)
	writeState(data, State{Display: "1024x768", DisplaySavedAt: 100})
	os.WriteFile(ini, []byte("\ufeff[Display]\r\nWidth=1280\r\nHeight=960\r\nFull=0\r\nUIScale=normal\r\nSaved=200\r\n"), 0o644)
	if st := adoptGameDisplay(data, root, "windows", EngineWine); st.Display != "1280x960" || st.DisplaySavedAt != 200 {
		t.Fatalf("newer in-game choice not adopted: %+v", st)
	}
	if st := readState(data); st.Display != "1280x960" {
		t.Fatalf("not stored: %+v", st)
	}
	// an older in-game file does not override a newer launcher choice
	writeState(data, State{Display: "1600x1200", DisplaySavedAt: 300})
	if st := adoptGameDisplay(data, root, "windows", EngineWine); st.Display != "1600x1200" {
		t.Fatalf("older in-game choice won: %+v", st)
	}
	os.WriteFile(ini, []byte("[Display]\nWidth=1024\nHeight=768\nFull=1\nSaved=400\n"), 0o644)
	if st := adoptGameDisplay(data, root, "windows", EngineWine); st.Display != "full" {
		t.Fatalf("full screen not adopted: %+v", st)
	}
	for _, bad := range []string{"[Display]\nWidth=1280\nHeight=960\n", "[Display]\nWidth=99999\nHeight=1\nSaved=900\n", "junk"} {
		os.WriteFile(ini, []byte(bad), 0o644)
		if st := adoptGameDisplay(data, root, "windows", EngineWine); st.Display != "full" {
			t.Fatalf("bad file %q changed the choice: %+v", bad, st)
		}
	}
	if st := adoptGameDisplay(data, "", "windows", EngineWine); st.Display != "full" {
		t.Fatal("no game folder")
	}
}

// 1.0.8 review: the Mac Wine app never clears FULL_WINDOWS itself; the launcher does, so a full-screen choice made in the
// game does not stick once the player picks a window size (full screen on Wine = GW_WIDTH auto).
func TestWineClearsFullWindows(t *testing.T) {
	home := t.TempDir()
	t.Setenv("HOME", home)
	root := t.TempDir()
	game := filepath.Join(home, "Library", "Application Support", "GodsWar", "prefix.noindex", "drive_c", "GodsWar")
	os.MkdirAll(game, 0o755)
	ini := filepath.Join(game, "config.ini")
	os.WriteFile(ini, []byte("[SYSTEM]\nSCREENWIDTH=1280\nFULL_WINDOWS=1\nISWINDOWS=0\n"), 0o644)
	if err := applyDisplay(root, "mac", EngineWine, "1280x960", ""); err != nil {
		t.Fatal(err)
	}
	if v := iniValue(ini, "SYSTEM", "FULL_WINDOWS"); v != "0" {
		t.Fatalf("FULL_WINDOWS=%s", v)
	}
	// newest Display.ini across several GodsWar* folders wins
	g2 := game + "2"
	os.MkdirAll(filepath.Join(g2, filepath.Dir(displayIniRel)), 0o755)
	os.MkdirAll(filepath.Join(game, filepath.Dir(displayIniRel)), 0o755)
	os.WriteFile(filepath.Join(game, displayIniRel), []byte("Width=1152\nHeight=864\nFull=0\nSaved=50\n"), 0o644)
	os.WriteFile(filepath.Join(g2, displayIniRel), []byte("Width=1440\nHeight=1080\nFull=0\nSaved=60\n"), 0o644)
	if s, at := gameDisplayChoice(root, "mac", EngineWine); s != "1440x1080" || at != 60 {
		t.Fatalf("got %s %d", s, at)
	}
}

// 1.0.8: Windows with no saved models choice: Avatar 0/missing becomes 2 at START; a 1 stays.
func TestModelsDefaultWindows(t *testing.T) {
	root := t.TempDir()
	ini := filepath.Join(root, "config.ini")
	for _, c := range []struct{ in, want string }{{"Avatar=0", "2"}, {"Region=11", "2"}, {"Avatar=1", "1"}, {"Avatar=2", "2"}} {
		os.WriteFile(ini, []byte("[SYSTEM]\r\n"+c.in+"\r\n"), 0o644)
		applyModels(root, "windows", EngineWine, "")
		if v := iniValue(ini, "SYSTEM", "Avatar"); v != c.want {
			t.Fatalf("%s -> Avatar=%s, want %s", c.in, v, c.want)
		}
	}
}

// 1.0.8: a Mac Wine app's default-written GW_AVATAR="1" becomes "2" once when the launcher never saved a models choice.
func TestDefaultModelsOnce(t *testing.T) {
	home := t.TempDir()
	t.Setenv("HOME", home)
	root := t.TempDir()
	conf := filepath.Join(home, "Library", "Application Support", "GodsWar", "settings.conf")
	os.MkdirAll(filepath.Dir(conf), 0o755)
	os.WriteFile(conf, []byte("GW_WIDTH=\"1024\"\nGW_AVATAR=\"1\"\n"), 0o644)
	if !defaultModelsOnce(State{}, root, "mac", EngineWine) || strings.Trim(keyValue(conf, "GW_AVATAR"), `"`) != "2" {
		t.Fatalf("default 1 not switched: %s", keyValue(conf, "GW_AVATAR"))
	}
	os.WriteFile(conf, []byte("GW_AVATAR=\"1\"\n"), 0o644)
	if defaultModelsOnce(State{ModelsDefaulted: true}, root, "mac", EngineWine) || strings.Trim(keyValue(conf, "GW_AVATAR"), `"`) != "1" {
		t.Fatal("ran twice")
	}
	if defaultModelsOnce(State{Models: "1"}, root, "mac", EngineWine) || strings.Trim(keyValue(conf, "GW_AVATAR"), `"`) != "1" {
		t.Fatal("a saved choice was overridden")
	}
	if defaultModelsOnce(State{}, root, "mac", EngineNative) || defaultModelsOnce(State{}, root, "windows", EngineWine) {
		t.Fatal("only the Mac Wine app")
	}
}

// 1.0.9: a new Mac player gets Native without a question; an existing Wine install keeps Wine; Windows is always wine.
func TestChooseEngineDefaults(t *testing.T) {
	data := t.TempDir()
	cfg := &Config{Platform: "mac", DataDir: data}
	if e := chooseEngine(cfg, "", ""); e != EngineNative {
		t.Fatalf("new player: %s", e)
	}
	data2 := t.TempDir()
	writeState(data2, State{ClientRoot: "/x/GodsWar"})
	if e := chooseEngine(&Config{Platform: "mac", DataDir: data2}, "", ""); e != EngineWine {
		t.Fatalf("existing Wine install: %s", e)
	}
	if e := chooseEngine(&Config{Platform: "mac", DataDir: t.TempDir()}, EngineWine, ""); e != EngineWine {
		t.Fatalf("saved wine: %s", e)
	}
	if e := chooseEngine(&Config{Platform: "windows", DataDir: t.TempDir()}, "", ""); e != EngineWine {
		t.Fatalf("windows: %s", e)
	}
}

// 1.0.9: a size the game's Display window offers but launcher Settings does not (2560x1440) is kept when it fits the
// screen, and shrinks with its shape when it does not.
func TestFitSizeKeepsGameSizes(t *testing.T) {
	cases := []struct {
		size   string
		sw, sh int
		want   string
	}{
		{"2560x1440", 3840, 2160, "2560x1440"},
		{"1920x1200", 2560, 1600, "1920x1200"},
		{"2560x1440", 1920, 1200, "1920x1080"},
		{"1920x1200", 1728, 1117, "1680x1050"},
		{"1280x960", 1728, 1117, "1280x960"},
		{"full", 1728, 1117, "full"},
	}
	for _, c := range cases {
		if got := fitSizeOn(c.size, sizesThatFit(c.sw, c.sh, true), c.sw, c.sh, true); got != c.want {
			t.Errorf("%s on %dx%d: got %s, want %s", c.size, c.sw, c.sh, got, c.want)
		}
	}
}

// 1.0.9: Native's 4:3 picture fits a widescreen window's height.
func TestNativePercentWidescreen(t *testing.T) {
	for in, want := range map[string]string{"1024x768": "100", "1280x960": "125", "1600x1200": "156", "1920x1080": "141", "1366x768": "100", "1680x1050": "137", "full": "auto"} {
		if got := nativePercent(in); got != want {
			t.Errorf("%s: got %s, want %s", in, got, want)
		}
	}
}

// UI-ROBUST (Windows session 24 Dec): with Drag resize on, START keeps the game at a 1024x768 start and puts the chosen
// size in Display.ini for gwdisplay.dll to grow to; Settings still shows the chosen size; no interface set is applied.
func TestApplyDisplayDragResize(t *testing.T) {
	root := t.TempDir()
	ini := filepath.Join(root, "config.ini")
	ds := filepath.Join(root, displayIniRel)
	os.MkdirAll(filepath.Dir(ds), 0o755)
	os.WriteFile(ini, []byte("[SYSTEM]\r\nSCREENWIDTH=1200\r\nSCREENHEIGHT=700\r\nISWINDOWS=0\r\nSOUND=1\r\n"), 0o644)
	os.WriteFile(ds, []byte("[Display]\r\nWidth=1200\r\nHeight=700\r\nFull=0\r\nResize=1\r\nSaved=5\r\n"), 0o644)
	dll := filepath.Join(root, "gwdisplay.dll")
	os.WriteFile(dll, []byte("MZ old dll"), 0o644) // 1.5.38 dll: it cannot grow from Display.ini, so config.ini keeps the size
	applyDisplay(root, "windows", EngineWine, "1440x900", "")
	if iniValue(ini, "SYSTEM", "SCREENWIDTH") != "1440" {
		t.Fatal("old dll: the size must stay in config.ini")
	}
	os.WriteFile(dll, []byte("MZ ... resize: layout -> %dx%d ... %d kept on screen"), 0o644)
	if err := applyDisplay(root, "windows", EngineWine, "1440x900", ""); err != nil {
		t.Fatal(err)
	}
	if iniValue(ini, "SYSTEM", "SCREENWIDTH") != "1024" || iniValue(ini, "SYSTEM", "SCREENHEIGHT") != "768" {
		b, _ := os.ReadFile(ini)
		t.Fatalf("config.ini must start 1024x768: %q", b)
	}
	if iniValue(ds, "Display", "Width") != "1440" || iniValue(ds, "Display", "Height") != "900" || iniValue(ds, "Display", "Saved") != "5" {
		b, _ := os.ReadFile(ds)
		t.Fatalf("Display.ini: %q", b)
	}
	if s, _ := installedDisplay(State{ClientRoot: root}, "windows", EngineWine); s != "1440x900" {
		t.Fatalf("read-back %s", s)
	}
	// full screen still goes into config.ini (resize does not run there)
	applyDisplay(root, "windows", EngineWine, "full", "")
	if iniValue(ini, "SYSTEM", "FULL_WINDOWS") != "1" {
		t.Fatal("full screen")
	}
	// Resize off (the Windows default): the size goes into config.ini as before
	os.WriteFile(ds, []byte("[Display]\r\nResize=0\r\n"), 0o644)
	applyDisplay(root, "windows", EngineWine, "1440x900", "")
	if iniValue(ini, "SYSTEM", "SCREENWIDTH") != "1440" {
		t.Fatal("resize off")
	}
}
