package main

import (
	"bytes"
	"os"
	"path/filepath"
	"regexp"
	"strconv"
	"strings"
)

// DISPLAY (the admin 25 Nov, launcher 1.0.6): window size, full screen and sound in Settings, written where each game reads
// them, just before the game starts (like the character models, gui_models.go):
//   - Windows: the client's config.ini [SYSTEM] SCREENWIDTH / SCREENHEIGHT / ISWINDOWS / FULL_WINDOWS / SOUND.
//     1.0.7 (tested in the Windows VM with the real 2.51 client): ISWINDOWS=0 FULL_WINDOWS=0 = a normal window of that size;
//     FULL_WINDOWS=1 = a borderless window over the whole screen (full screen); ISWINDOWS=1 (exclusive full screen, what
//     1.0.6 wrote) makes the client stop with an EXCEPTION box, so it is never written (and 1.0.6's value is repaired).
//     Windows shrinks a window larger than the screen the game sees, so only sizes that fit are offered.
//   - Mac, Wine app: GW_WIDTH / GW_HEIGHT in settings.conf ("auto" = the whole screen); the app rewrites config.ini from
//     it at every start. Sound: SOUND in the game's config.ini inside the app's Wine prefix (the app leaves that key).
//   - Mac, Native: uisize= (window size in % of 1024x768, or auto = largest that fits) and sound= in its settings.ini.
// The game always draws its 1024x768 picture and stretches it to the window, so a bigger window = a bigger interface.

// DisplaySizes are the window sizes offered (4:3: the game draws 1024x768 and stretches it); "full" = full screen.
var DisplaySizes = []struct{ ID, Label string }{
	// 1.0.9 (the admin 26 Nov): 4:3, 16:9 and 16:10, matching the game's own Display window (larger screens: Full screen)
	{"800x600", "800 x 600"}, {"1024x768", "1024 x 768"}, {"1280x960", "1280 x 960"}, {"1600x1200", "1600 x 1200"},
	{"1280x720", "1280 x 720"}, {"1366x768", "1366 x 768"}, {"1600x900", "1600 x 900"},
	{"1920x1080", "1920 x 1080"}, {"1440x900", "1440 x 900"}, {"1680x1050", "1680 x 1050"},
}

// sizesThatFit: the DisplaySizes that fit the screen the game sees, with room for a title bar (Windows 40 px; Mac 28:
// visibleFrame already leaves out the menu bar and Dock); all of them when the screen size is unknown, and at least the
// smallest. 1024x768 (the game's own size) is kept whenever the screen itself is that big.
func sizesThatFit(sw, sh int, mac bool) []struct{ ID, Label string } {
	if sw <= 0 || sh <= 0 {
		return DisplaySizes
	}
	margin := 40
	if mac {
		margin = 28
	}
	var out []struct{ ID, Label string }
	for _, d := range DisplaySizes {
		w, h, _ := sizeWH(d.ID)
		if (w <= sw && h+margin <= sh) || (d.ID == "1024x768" && w <= sw && h <= sh) {
			out = append(out, d)
		}
	}
	if len(out) == 0 {
		out = DisplaySizes[:1]
	}
	return out
}

const (
	SoundOn  = "on"
	SoundOff = "off"
)

func sizeWH(id string) (int, int, bool) {
	w, h, ok := strings.Cut(id, "x")
	if !ok {
		return 0, 0, false
	}
	wi, e1 := strconv.Atoi(w)
	hi, e2 := strconv.Atoi(h)
	return wi, hi, e1 == nil && e2 == nil && wi > 0 && hi > 0
}

// knownSize maps any WxH to the nearest Settings choice by width (the game is 4:3), "" when there is none.
func knownSize(w, h int) string {
	if w <= 0 || h <= 0 {
		return ""
	}
	for _, s := range DisplaySizes { // exact first: 1280x960 and 1280x720 share a width
		if sw, sh, ok := sizeWH(s.ID); ok && sw == w && sh == h {
			return s.ID
		}
	}
	best, bestD := "", 1<<30
	for _, s := range DisplaySizes {
		if sw, sh, ok := sizeWH(s.ID); ok {
			if d := abs(sw-w) + abs(sh-h); d < bestD {
				best, bestD = s.ID, d
			}
		}
	}
	return best
}

func abs(v int) int {
	if v < 0 {
		return -v
	}
	return v
}

func wineSupport(root string) string {
	home, _ := os.UserHomeDir()
	variant := plistString(filepath.Join(root, "GodsWar.app", "Contents", "Info.plist"), "GWVariant")
	if variant == "" {
		variant = "GodsWar"
	}
	return filepath.Join(home, "Library", "Application Support", variant)
}

// setWineSetting sets KEY="value" in the Wine app's settings.conf (creating a minimal file, see applyModels).
func setWineSetting(root, key, value string) error {
	p := filepath.Join(wineSupport(root), "settings.conf")
	line := key + `="` + value + `"`
	if _, err := os.Stat(p); err != nil {
		if err := os.MkdirAll(filepath.Dir(p), 0o755); err != nil {
			return err
		}
		return os.WriteFile(p, []byte("# GodsWar client settings. Hold Option when opening the app to edit.\n"+line+"\n"), 0o644)
	}
	return setKeyLine(p, regexp.MustCompile(`^\s*`+regexp.QuoteMeta(key)+`\s*=`), line)
}

// nativeSettings: Native's settings file. Since the first distributed build the app's launcher script keeps it in
// ~/Library/Application Support/GodsWar Native (with the Client copy and run/); the bundle's Resources/settings.ini is
// the pre-release layout, used only when that file is the one that exists (0.8.5: before this the launcher wrote only
// there, so its size, sound and model choices never reached a distributed Native).
func nativeSettings(root string) string {
	if sup := os.Getenv("GW_NATIVE_SUPPORT"); sup != "" { // the app's launcher script honours the same override
		return filepath.Join(sup, "settings.ini")
	}
	if home, err := os.UserHomeDir(); err == nil {
		if p := filepath.Join(home, "Library", "Application Support", "GodsWar Native", "settings.ini"); statOK(p) {
			return p
		}
	}
	return filepath.Join(root, NativeApp, "Contents", "Resources", "settings.ini")
}

// dropKeyLines removes every "key=" line for the given keys, keeping the rest of the file and its mode.
func dropKeyLines(path string, keys ...string) error {
	b, err := os.ReadFile(path)
	if err != nil {
		return err
	}
	st, _ := os.Stat(path)
	var out []string
	changed := false
	for _, l := range strings.Split(string(b), "\n") {
		drop := false
		for _, k := range keys {
			if regexp.MustCompile(`^\s*` + regexp.QuoteMeta(k) + `\s*=`).MatchString(l) {
				drop = true
			}
		}
		if drop {
			changed = true
			continue
		}
		out = append(out, l)
	}
	if !changed {
		return nil
	}
	tmp := path + ".tmp"
	if err := os.WriteFile(tmp, []byte(strings.Join(out, "\n")), st.Mode().Perm()); err != nil {
		return err
	}
	return os.Rename(tmp, path)
}

// nativePercent: the Native window as % of 1024x768 (its uisize, 100-200).
func nativePercent(size string) string {
	if size == "full" {
		return "auto"
	}
	w, h, ok := sizeWH(size)
	if !ok {
		return ""
	}
	// Native draws a 4:3 picture: a widescreen size gets the largest 4:3 picture that fits its height (1.0.9)
	return strconv.Itoa(min(200, max(100, min((w*100+512)/1024, (h*100+384)/768))))
}

// dragResizeOn: the Windows client's Drag resize switch (System > Display; Display.ini Resize=1, off by default there).
// Only with a gwdisplay.dll that grows a 1024x768 start to Display.ini's size on Windows (UI-ROBUST, marked by its
// "kept on screen" log text); with an older dll the size stays in config.ini as before, so launcher and client can ship in
// either order.
func dragResizeOn(root string) bool {
	if strings.TrimSpace(iniValue(filepath.Join(root, displayIniRel), "Display", "Resize")) != "1" {
		return false
	}
	b, err := os.ReadFile(filepath.Join(root, "gwdisplay.dll"))
	return err == nil && bytes.Contains(b, []byte("kept on screen"))
}

// applyDisplay writes the size ("" = untouched) and sound ("" = untouched) choices for the installed game.
func applyDisplay(root, platform, engine, size, sound string) error {
	var errs []string
	note := func(err error) {
		if err != nil {
			errs = append(errs, err.Error())
		}
	}
	switch {
	case platform != "mac":
		ini := filepath.Join(root, "config.ini")
		if size != "" {
			w, h, ok := sizeWH(size)
			borderless := "0"
			if size == "full" {
				w, h = gameScreenSize() // the borderless window covers the screen (unknown: keep the old size)
				ok, borderless = w > 0 && h > 0, "1"
			}
			if ok && size != "full" && dragResizeOn(root) {
				// UI-ROBUST (Windows session 24 Dec): with Drag resize on, gwdisplay.dll needs a 1024x768 start (any other
				// start turns resize off for the session); it grows the window to Display.ini's Width x Height after it
				ds := filepath.Join(root, displayIniRel)
				note(setIniValue(ds, "Display", "Width", strconv.Itoa(w)))
				note(setIniValue(ds, "Display", "Height", strconv.Itoa(h)))
				note(setIniValue(ds, "Display", "Full", "0"))
				w, h = 1024, 768
			}
			if ok {
				note(setIniValue(ini, "SYSTEM", "SCREENWIDTH", strconv.Itoa(w)))
				note(setIniValue(ini, "SYSTEM", "SCREENHEIGHT", strconv.Itoa(h)))
			}
			if ok || size == "full" {
				note(setIniValue(ini, "SYSTEM", "ISWINDOWS", "0")) // never exclusive full screen: the client fails in it
				note(setIniValue(ini, "SYSTEM", "FULL_WINDOWS", borderless))
			}
		}
		if sound != "" {
			note(setIniValue(ini, "SYSTEM", "SOUND", map[bool]string{true: "1", false: "0"}[sound == SoundOn]))
		}
	case engine == EngineNative:
		p := nativeSettings(root)
		if _, err := os.Stat(p); err != nil {
			return nil
		}
		if pc := nativePercent(size); pc != "" {
			note(setKeyLine(p, regexp.MustCompile(`^\s*uisize\s*=`), "uisize="+pc))
		}
		// 0.8.5: Native opens a chosen width x height at that size and shape (fitted to the screen) when it has no
		// remembered window (winw/winh, written when the player drags it), so a NEW choice here replaces the drag.
		// Play applies the stored choice at every start: the same size again must leave the drag alone.
		if w, h, ok := sizeWH(size); ok && size != "full" &&
			(strings.TrimSpace(keyValue(p, "width")) != strconv.Itoa(w) || strings.TrimSpace(keyValue(p, "height")) != strconv.Itoa(h)) {
			note(setKeyLine(p, regexp.MustCompile(`^\s*width\s*=`), "width="+strconv.Itoa(w)))
			note(setKeyLine(p, regexp.MustCompile(`^\s*height\s*=`), "height="+strconv.Itoa(h)))
			note(dropKeyLines(p, "winw", "winh"))
		}
		if sound != "" {
			note(setKeyLine(p, regexp.MustCompile(`^\s*sound\s*=`), "sound="+map[bool]string{true: "1", false: "0"}[sound == SoundOn]))
		}
	default:
		if size != "" {
			w, h := "auto", "auto"
			if size != "full" {
				if wi, hi, ok := sizeWH(size); ok {
					w, h = strconv.Itoa(wi), strconv.Itoa(hi)
				}
			}
			note(setWineSetting(root, "GW_WIDTH", w))
			note(setWineSetting(root, "GW_HEIGHT", h))
			// The app rewrites only the size keys and ISWINDOWS; a FULL_WINDOWS=1 left by the game's own Display window
			// (client 1.5.9+) would stick, and the exe misplaces that borderless window. Full screen here = GW_WIDTH auto.
			for _, ini := range gameFiles(root, platform, engine, "config.ini") {
				if iniValue(ini, "SYSTEM", "FULL_WINDOWS") == "1" {
					note(setIniValue(ini, "SYSTEM", "FULL_WINDOWS", "0"))
				}
			}
		}
		if sound != "" {
			ini := filepath.Join(wineSupport(root), "prefix.noindex", "drive_c", "GodsWar", "config.ini")
			if _, err := os.Stat(ini); err == nil {
				note(setIniValue(ini, "SYSTEM", "SOUND", map[bool]string{true: "1", false: "0"}[sound == SoundOn]))
			}
		}
	}
	if len(errs) > 0 {
		return &displayError{strings.Join(errs, "; ")}
	}
	return nil
}

type displayError struct{ s string }

func (e *displayError) Error() string { return e.s }

// installedDisplay reads what the game uses now: (size id or "", sound on/off).
func installedDisplay(st State, platform, engine string) (string, string) {
	snd := func(v string) string {
		if strings.Trim(v, `"' `) == "0" {
			return SoundOff
		}
		return SoundOn
	}
	switch {
	case platform != "mac":
		if st.ClientRoot == "" {
			return "1024x768", SoundOn
		}
		ini := filepath.Join(st.ClientRoot, "config.ini")
		w, _ := strconv.Atoi(iniValue(ini, "SYSTEM", "SCREENWIDTH"))
		h, _ := strconv.Atoi(iniValue(ini, "SYSTEM", "SCREENHEIGHT"))
		if dragResizeOn(st.ClientRoot) && w == 1024 && h == 768 { // UI-ROBUST: the size it grows to
			ds := filepath.Join(st.ClientRoot, displayIniRel)
			if dw, e1 := strconv.Atoi(iniValue(ds, "Display", "Width")); e1 == nil && dw >= 640 {
				if dh, e2 := strconv.Atoi(iniValue(ds, "Display", "Height")); e2 == nil && dh >= 480 {
					w, h = dw, dh
				}
			}
		}
		size := knownSize(w, h)
		if iniValue(ini, "SYSTEM", "ISWINDOWS") == "1" || iniValue(ini, "SYSTEM", "FULL_WINDOWS") == "1" {
			size = "full"
		}
		return size, snd(iniValue(ini, "SYSTEM", "SOUND"))
	case engine == EngineNative:
		if st.NativeRoot == "" {
			return "full", SoundOn
		}
		p := nativeSettings(st.NativeRoot)
		u := strings.TrimSpace(keyValue(p, "uisize"))
		size := "full"
		if pc, err := strconv.Atoi(u); err == nil {
			size = knownSize(1024*pc/100, 768*pc/100)
		}
		if w, e1 := strconv.Atoi(strings.TrimSpace(keyValue(p, "width"))); e1 == nil && u != "auto" {
			if h, e2 := strconv.Atoi(strings.TrimSpace(keyValue(p, "height"))); e2 == nil && (w != 1024 || h != 768) {
				size = knownSize(w, h) // 0.8.5: a chosen size is kept as width/height
			}
		}
		return size, snd(keyValue(p, "sound"))
	default:
		if st.ClientRoot == "" {
			return "1024x768", SoundOn
		}
		sup := wineSupport(st.ClientRoot)
		conf := filepath.Join(sup, "settings.conf")
		ws := strings.Trim(keyValue(conf, "GW_WIDTH"), `"' `)
		hs := strings.Trim(keyValue(conf, "GW_HEIGHT"), `"' `)
		size := "1024x768"
		if ws == "auto" || hs == "auto" {
			size = "full"
		} else if w, err := strconv.Atoi(ws); err == nil {
			h, _ := strconv.Atoi(hs)
			size = knownSize(w, h)
		}
		ini := filepath.Join(sup, "prefix.noindex", "drive_c", "GodsWar", "config.ini")
		return size, snd(iniValue(ini, "SYSTEM", "SOUND"))
	}
}

// VOLUME (1.0.7): music and effects volume, the same two sliders as the game's own System > Sound window. The client keeps
// them as MUSIC / SOUND (0.0-1.0) in Localization/en_us/Settings/User/SystemSetup.xml in its folder (Wine: each account
// folder of the app's prefix; Native: the app's run folder, where the guest's own writes go). Checked under the Native
// engine: a file with MUSIC 0.2 / SOUND 0.8 put the game's sliders at those places.
const systemSetupRel = "Localization/en_us/Settings/User/SystemSetup.xml"

func volumeFiles(root, platform, engine string) []string {
	return gameFiles(root, platform, engine, systemSetupRel)
}

// gameFiles: where the running game keeps a file of its folder (rel), per runner: the Windows client folder, Native's run
// folder, every GodsWar* folder in the Mac Wine app's prefix.
func gameFiles(root, platform, engine, rel string) []string {
	switch {
	case platform != "mac":
		return []string{filepath.Join(root, rel)}
	case engine == EngineNative:
		home, _ := os.UserHomeDir()
		return []string{filepath.Join(home, "Library", "Application Support", "GodsWar Native", "run", rel)}
	default:
		dirs, _ := filepath.Glob(filepath.Join(wineSupport(root), "prefix.noindex", "drive_c", "GodsWar*"))
		var out []string
		for _, d := range dirs {
			if st, err := os.Stat(d); err == nil && st.IsDir() {
				out = append(out, filepath.Join(d, rel))
			}
		}
		return out
	}
}

// IN-GAME DISPLAY (client 1.5.9+, launcher 1.0.8): the game's System > Display window saves
// Settings/User/Display.ini ([Display] Width, Height, Full, UIScale, Saved=<unix time>). The Windows client also writes its
// config.ini itself; the Mac Wine app and Native rewrite config.ini at every start, so the launcher carries the choice.
const displayIniRel = "Localization/en_us/Settings/User/Display.ini"

// gameDisplayChoice: the newest in-game choice ("WxH" or "full") and its Saved time; ("", 0) when there is none.
func gameDisplayChoice(root, platform, engine string) (string, int64) {
	size, _, at := gameDisplayFull(root, platform, engine)
	return size, at
}

// gameDisplayFull: the newest in-game choice: size ("WxH" / "full"), interface size (normal/compact/large, "" if the file
// predates step C) and its Saved time.
func gameDisplayFull(root, platform, engine string) (string, string, int64) {
	best, bestUI, bestAt := "", "", int64(0)
	for _, p := range gameFiles(root, platform, engine, displayIniRel) {
		b, err := os.ReadFile(p)
		if err != nil {
			continue
		}
		kv := map[string]string{}
		for _, l := range strings.Split(strings.TrimPrefix(string(b), "\ufeff"), "\n") {
			if k, v, ok := strings.Cut(strings.TrimSpace(l), "="); ok {
				kv[strings.TrimSpace(k)] = strings.TrimSpace(v)
			}
		}
		at, err := strconv.ParseInt(kv["Saved"], 10, 64)
		if err != nil || at <= bestAt {
			continue
		}
		size := ""
		sizeChosen := kv["Size"] != "0" // client 1.5.9: Size=0 = only the interface size was changed in the game
		if !sizeChosen {
			size = ""
		} else if kv["Full"] == "1" {
			size = "full"
		} else if w, e1 := strconv.Atoi(kv["Width"]); e1 == nil {
			if h, e2 := strconv.Atoi(kv["Height"]); e2 == nil && w >= 640 && h >= 480 && w <= 7680 && h <= 4320 {
				size = strconv.Itoa(w) + "x" + strconv.Itoa(h)
			}
		}
		ui := kv["UIScale"]
		if !validUI(ui) {
			ui = ""
		}
		if size != "" || ui != "" {
			best, bestUI, bestAt = size, ui, at
		}
	}
	return best, bestUI, bestAt
}

// adoptGameDisplay: when the game's own Display window was saved after the launcher's last size choice, that choice
// becomes the launcher's (state.json), so START applies it and Settings shows it.
func adoptGameDisplay(dataDir, root, platform, engine string) State {
	st := readState(dataDir)
	if root == "" {
		return st
	}
	if size, ui, at := gameDisplayFull(root, platform, engine); (size != "" || ui != "") && at > st.DisplaySavedAt {
		st.DisplaySavedAt = at
		if size != "" { // "" = the player changed only the interface size: the window size stays as it is (review M1)
			st.Display = size
		}
		if ui != "" {
			st.UI = ui
		}
		writeState(dataDir, st)
	}
	return st
}

var reVolAttr = regexp.MustCompile(`\b(MUSIC|SOUND)="[^"]*"`)

func volText(pct int) string { return strconv.FormatFloat(float64(pct)/100, 'f', 6, 64) }

// writeVolumes sets MUSIC / SOUND (percent strings, "" = keep) in one SystemSetup.xml, creating it when missing.
func writeVolumes(path, music, effects string) error {
	m, e := -1, -1
	if v, err := strconv.Atoi(music); err == nil && v >= 0 && v <= 100 {
		m = v
	}
	if v, err := strconv.Atoi(effects); err == nil && v >= 0 && v <= 100 {
		e = v
	}
	if m < 0 && e < 0 {
		return nil
	}
	b, err := os.ReadFile(path)
	if err != nil || !strings.Contains(string(b), "<System ") {
		mm, ee := 100, 100
		if m >= 0 {
			mm = m
		}
		if e >= 0 {
			ee = e
		}
		if err := os.MkdirAll(filepath.Dir(path), 0o755); err != nil {
			return err
		}
		return os.WriteFile(path, []byte("<?xml version=\"1.0\" encoding=\"UTF-8\" ?>\r\n<!--this is SystemSetup-->\r\n<SystemSetup>\r\n"+
			"    <System edition=\"1005\" MUSIC=\""+volText(mm)+"\" SOUND=\""+volText(ee)+"\" />\r\n</SystemSetup>\r\n"), 0o644)
	}
	s := reVolAttr.ReplaceAllStringFunc(string(b), func(a string) string {
		if strings.HasPrefix(a, "MUSIC") && m >= 0 {
			return `MUSIC="` + volText(m) + `"`
		}
		if strings.HasPrefix(a, "SOUND") && e >= 0 {
			return `SOUND="` + volText(e) + `"`
		}
		return a
	})
	for _, kv := range []struct {
		k string
		v int
	}{{"MUSIC", m}, {"SOUND", e}} {
		if kv.v >= 0 && !strings.Contains(s, kv.k+`="`) {
			s = strings.Replace(s, "<System ", "<System "+kv.k+`="`+volText(kv.v)+`" `, 1)
		}
	}
	mode := os.FileMode(0o644)
	if st, err := os.Stat(path); err == nil {
		mode = st.Mode().Perm()
	}
	return os.WriteFile(path, []byte(s), mode)
}

// applyVolumes writes the volume choices for every client folder the game uses.
func applyVolumes(root, platform, engine, music, effects string) error {
	var errs []string
	for _, f := range volumeFiles(root, platform, engine) {
		if err := writeVolumes(f, music, effects); err != nil {
			errs = append(errs, err.Error())
		}
	}
	if len(errs) > 0 {
		return &displayError{strings.Join(errs, "; ")}
	}
	return nil
}

var reVolRead = regexp.MustCompile(`\b(MUSIC|SOUND)="([0-9.]+)"`)

// installedVolumes reads music and effects (percent strings; "100" when unknown).
func installedVolumes(st State, platform, engine string) (string, string) {
	root := st.Root(engine)
	if platform == "mac" && engine != EngineNative {
		root = st.ClientRoot
	}
	music, effects := "100", "100"
	if root == "" && engine != EngineNative {
		return music, effects
	}
	for _, f := range volumeFiles(root, platform, engine) {
		b, err := os.ReadFile(f)
		if err != nil {
			continue
		}
		for _, m := range reVolRead.FindAllStringSubmatch(string(b), -1) {
			if v, err := strconv.ParseFloat(m[2], 64); err == nil {
				p := strconv.Itoa(int(v*100 + 0.5))
				if m[1] == "MUSIC" {
					music = p
				} else {
					effects = p
				}
			}
		}
		break
	}
	return music, effects
}

func statOK(p string) bool { _, err := os.Stat(p); return err == nil }
