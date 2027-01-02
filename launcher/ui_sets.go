package main

import (
	"bufio"
	"encoding/binary"
	"encoding/hex"
	"errors"
	"math"
	"os"
	"path/filepath"
	"regexp"
	"strconv"
	"strings"
)

// INTERFACE SIZE (client 1.5.9 step C, launcher 1.0.8). The client carries layout sets UISets/1280x960 ("compact") and
// UISets/1600x1200 ("large") (older clients: UIScale/1280x960 only): re-anchored layouts plus exe-bytes.txt ("offset stock_hex new_hex" per line). The game's
// System > Display window saves the choice as Display.ini UIScale=normal|compact|large. Where it is applied:
//   - Windows: here, onto the client folder before START (setUISet), the same way the Mac app's set_ui does it: the
//     folder's own stock layouts are kept in .ui-stock, .ui-mode says which set is in, and the folder is put back to stock
//     before an in-place update so the update channel's file hashes match.
//   - Mac Wine app: GW_UI=stock|large|xlarge in settings.conf (the app's set_ui, client 1.5.9 app script).
//   - Native: not applied (Native 0.6.1 reads only UIScale/1280x960 and keeps its own View menu choice).

const (
	UINormal  = "normal"
	UICompact = "compact"
	UILarge   = "large"
)

// Client 1.5.10: any UISets/WxH set; "compact" / "large" are the 1.5.9 names of 1280x960 / 1600x1200.
var reSetName = regexp.MustCompile(`^[1-9][0-9]{2,3}x[1-9][0-9]{2,3}$`)

func uiSetDirFor(ui string) string {
	switch {
	case ui == UICompact:
		return "1280x960"
	case ui == UILarge:
		return "1600x1200"
	case reSetName.MatchString(ui):
		return ui
	}
	return ""
}

// uiModeName: what .ui-mode says (shared with the Mac app's set_ui: stock / large / xlarge / WxH)
func uiModeName(ui string) string {
	switch {
	case ui == UICompact:
		return "large"
	case ui == UILarge:
		return "xlarge"
	case reSetName.MatchString(ui):
		return ui
	}
	return "stock"
}

func uiFromMode(m string) string {
	m = strings.TrimSpace(m)
	switch {
	case m == "large":
		return UICompact
	case m == "xlarge":
		return UILarge
	case reSetName.MatchString(m):
		return m
	}
	return UINormal
}

// validUI: a value Display.ini or state may carry.
func validUI(ui string) bool { return ui == UINormal || uiSetDirFor(ui) != "" }

// The 3D projection's aspect (float at file offset 0x539170, stock 4/3 = abaaaa3f). The game draws its picture at the
// interface size and Direct3D stretches it to the window, so the world looks right when the projection matches the WINDOW
// (not the interface set). The Mac app writes this site itself from its window size (set_view); on Windows setAspect writes
// it at START from config.ini's SCREENWIDTH x SCREENHEIGHT, and the update path puts it back to stock first.
const aspectOff = 0x539170

var aspectStock = []byte{0xab, 0xaa, 0xaa, 0x3f}

func aspectFor(w, h int) []byte {
	if w <= 0 || h <= 0 {
		return aspectStock
	}
	b := make([]byte, 4)
	binary.LittleEndian.PutUint32(b, math.Float32bits(float32(w)/float32(h)))
	return b
}

// knownExe: the 2.51 Origin program, untouched (its size) or with our own patches, which add sections named .gw... to its
// header. The same rule as known_exe in mac-app/GodsWar-app-script.sh. Never by the size of a patched one: every patch
// changes it, and launchers up to 1.2.4 therefore left the picture's shape alone from client 1.5.39 on.
func knownExe(b []byte) bool {
	if len(b) < aspectOff+4 {
		return false
	}
	return len(b) == 6676480 || (string(b[:2]) == "MZ" && reOurSection.Match(b[:1024]))
}

var reOurSection = regexp.MustCompile(`\.gw(cam|walk|dress)`)

// setAspect writes the projection aspect for a w x h window (0 = stock). Only a known program (knownExe) whose site holds
// a plausible aspect (1.0..3.0, i.e. stock or one this launcher wrote) is touched.
func setAspect(root string, w, h int) error {
	exe := filepath.Join(root, "GodsWar.exe")
	b, err := os.ReadFile(exe)
	if os.IsNotExist(err) {
		return nil
	}
	if err != nil {
		return err
	}
	if !knownExe(b) {
		return nil
	}
	have := math.Float32frombits(binary.LittleEndian.Uint32(b[aspectOff : aspectOff+4]))
	if !(have >= 1.0 && have <= 3.0) {
		return nil // not an aspect: an exe this launcher does not know
	}
	want := aspectFor(w, h)
	if string(b[aspectOff:aspectOff+4]) == string(want) {
		return nil
	}
	f, err := os.OpenFile(exe, os.O_WRONLY, 0)
	if err != nil {
		return err
	}
	if _, err := f.WriteAt(want, aspectOff); err != nil {
		f.Close()
		return err
	}
	return f.Close()
}

// windowAspect: setAspect from the client's config.ini window size (what the game opens at).
func windowAspect(root string) error {
	ini := filepath.Join(root, "config.ini")
	w, _ := strconv.Atoi(strings.TrimSpace(iniValue(ini, "SYSTEM", "SCREENWIDTH")))
	h, _ := strconv.Atoi(strings.TrimSpace(iniValue(ini, "SYSTEM", "SCREENHEIGHT")))
	return setAspect(root, w, h)
}

type exeSite struct {
	off        int64
	stock, new []byte
}

func readExeSites(p string) ([]exeSite, error) {
	f, err := os.Open(p)
	if err != nil {
		return nil, err
	}
	defer f.Close()
	var out []exeSite
	sc := bufio.NewScanner(f)
	for sc.Scan() {
		fs := strings.Fields(sc.Text())
		if len(fs) < 3 {
			continue
		}
		o, e1 := strconv.ParseInt(fs[0], 10, 64)
		a, e2 := hex.DecodeString(fs[1])
		b, e3 := hex.DecodeString(fs[2])
		if e1 != nil || e2 != nil || e3 != nil || len(a) != len(b) {
			return nil, errors.New("bad exe-bytes line: " + sc.Text())
		}
		out = append(out, exeSite{o, a, b})
	}
	return out, sc.Err()
}

func setLayouts(root, setDir string, fn func(rel string) error) error {
	base := filepath.Join(setDir, "Localization")
	return filepath.Walk(base, func(p string, info os.FileInfo, err error) error {
		if err != nil || info.IsDir() || !strings.HasSuffix(strings.ToLower(p), ".xml") {
			return err
		}
		rel, _ := filepath.Rel(setDir, p)
		return fn(rel)
	})
}

func copyUIFile(src, dst string) error {
	b, err := os.ReadFile(src)
	if err != nil {
		return err
	}
	if err := os.MkdirAll(filepath.Dir(dst), 0o755); err != nil {
		return err
	}
	return os.WriteFile(dst, b, 0o644)
}

// setUISet puts the client folder into ui (normal / compact / large). A folder whose exe does not carry every site's
// stock or new bytes is left alone (an exe this launcher does not know).
func setUISet(root, ui string) error {
	if uiSetDirFor(ui) == "" {
		ui = UINormal
	}
	cur := UINormal
	if b, err := os.ReadFile(filepath.Join(root, ".ui-mode")); err == nil {
		cur = uiFromMode(string(b))
	}
	if cur == ui {
		return nil
	}
	if cur != UINormal && ui != UINormal { // between two sets: through stock first
		if err := setUISet(root, UINormal); err != nil {
			return err
		}
		cur = UINormal
	}
	set := uiSetDirFor(ui)
	if ui == UINormal {
		set = uiSetDirFor(cur)
	}
	setDir := filepath.Join(root, "UISets", set) // client 1.5.9+; older clients: UIScale/1280x960
	if _, err := os.Stat(filepath.Join(setDir, "exe-bytes.txt")); err != nil {
		setDir = filepath.Join(root, "UIScale", set)
	}
	sites, err := readExeSites(filepath.Join(setDir, "exe-bytes.txt"))
	if err != nil {
		return nil // no such set in this client: nothing to do
	}
	exe := filepath.Join(root, "GodsWar.exe")
	b, err := os.ReadFile(exe)
	if err != nil {
		return err
	}
	for _, s := range sites {
		if s.off < 0 || s.off+int64(len(s.stock)) > int64(len(b)) {
			return nil
		}
		have := b[s.off : s.off+int64(len(s.stock))]
		if string(have) != string(s.stock) && string(have) != string(s.new) {
			return nil
		}
	}
	for _, s := range sites {
		want := s.stock
		if ui != UINormal {
			want = s.new
		}
		copy(b[s.off:], want)
	}
	if err := os.WriteFile(exe, b, 0o644); err != nil { // exe first: a locked exe leaves the layouts untouched
		return err
	}
	keep := filepath.Join(root, ".ui-stock")
	err = setLayouts(root, setDir, func(rel string) error {
		dst := filepath.Join(root, rel)
		if ui != UINormal {
			if _, e := os.Stat(dst); e == nil {
				if _, e2 := os.Stat(filepath.Join(keep, rel)); e2 != nil {
					if e3 := copyUIFile(dst, filepath.Join(keep, rel)); e3 != nil {
						return e3
					}
				}
			}
			return copyUIFile(filepath.Join(setDir, rel), dst)
		}
		if _, e := os.Stat(filepath.Join(keep, rel)); e == nil {
			return copyUIFile(filepath.Join(keep, rel), dst)
		}
		return nil
	})
	if err != nil {
		if ui != UINormal { // a write failed mid-switch: fall back to the Normal set so the game still starts cleanly
			for _, s := range sites {
				copy(b[s.off:], s.stock)
			}
			os.WriteFile(exe, b, 0o644)
			setLayouts(root, setDir, func(rel string) error {
				if _, e := os.Stat(filepath.Join(keep, rel)); e == nil {
					return copyUIFile(filepath.Join(keep, rel), filepath.Join(root, rel))
				}
				return nil
			})
			os.RemoveAll(keep)
			os.WriteFile(filepath.Join(root, ".ui-mode"), []byte("stock\n"), 0o644)
		}
		return err
	}
	if ui == UINormal {
		os.RemoveAll(keep)
	}
	return os.WriteFile(filepath.Join(root, ".ui-mode"), []byte(uiModeName(ui)+"\n"), 0o644)
}

// applyUI writes the interface size where each runner reads it ("" = untouched).
func applyUI(root, platform, engine, ui string) error {
	if ui == "" {
		return nil
	}
	switch {
	case platform != "mac":
		if gameRunning(root) { // a running GodsWar.exe cannot be written: never half-switch the folder (review M1)
			return errors.New("GodsWar is running; the interface size applies at the next start")
		}
		if dragResizeOn(root) { // UI-ROBUST: Drag resize scales the stock interface itself (Display > UI scale); a set would
			ui = UINormal // start it at another layout than the 1024x768 one it moves from
		}
		return setUISet(root, ui)
	case engine == EngineNative:
		// Native 0.6.1 reads only UIScale/1280x960, whose System menu has no Display window: forcing layout=compact here
		// would leave a Native player no way back from inside the game (review M2). Native keeps its own View menu choice.
		return nil
	default:
		return setWineSetting(root, "GW_UI", uiModeName(ui))
	}
}

func regexpKey(k string) *regexp.Regexp {
	return regexp.MustCompile(`^\s*` + regexp.QuoteMeta(k) + `\s*=`)
}
