package main

// SETTINGS-SYNC of the Game window's switches (the admin jo11, "Sync Game.ini only"). Settings/User/Game.ini is one plain ini
// file per play folder, so it travels as one entry per account: file "Game.ini", element <player0 TargetDrops="0"
// CharExp="1" ... />, root GameOptions. Only the switches in optKeys travel, with the value 0 or 1. Every other line of the
// file stays on this computer and is never sent, so nothing about a screen, window or folder can reach another computer.
// The client reads the file after the login, so the login pull is in time. Same code: native/exe-port/host/setsync.c
// (opt_*) and signup/app/gwsignup.py (OPTIONS_RE, the same keys in the same order).

import (
	"bytes"
	"os"
	"path/filepath"
	"strings"
)

const (
	optFile = "Game.ini"
	optElem = "player0"
	optRoot = "GameOptions"
)

var optKeys = []struct{ section, key string }{{"Game", "TargetDrops"}, {"Messages", "CharExp"}, {"Messages", "PetExp"},
	{"Messages", "Pickup"}, {"Messages", "Money"}, {"Messages", "Points"}, {"Messages", "Others"}}

// optLine: the switch an ini line sets (index in optKeys, -1 = none) and its value; section is kept up to date.
func optLine(ln string, section *string) (int, string) {
	t := strings.TrimSpace(ln)
	if strings.HasPrefix(t, "[") && strings.HasSuffix(t, "]") {
		*section = t[1 : len(t)-1]
		return -1, ""
	}
	i := strings.IndexByte(t, '=')
	if i < 0 {
		return -1, ""
	}
	k := strings.TrimSpace(t[:i])
	for n, o := range optKeys {
		if strings.EqualFold(o.section, *section) && strings.EqualFold(o.key, k) {
			return n, strings.TrimSpace(t[i+1:])
		}
	}
	return -1, ""
}

// optElement: the <player0 .../> element of an ini text ("" = none of the switches is in it).
func optElement(ini []byte) string {
	var val [7]string
	section, any := "", false
	for _, ln := range strings.Split(string(ini), "\n") {
		if n, v := optLine(ln, &section); n >= 0 && val[n] == "" && (v == "0" || v == "1") {
			val[n], any = v, true
		}
	}
	if !any {
		return ""
	}
	out := "<" + optElem
	for n, v := range val {
		if v != "" {
			out += " " + optKeys[n].key + `="` + v + `"`
		}
	}
	return out + " />"
}

// optMerge puts the switches of elem into ini; every other line stays as it is.
func optMerge(ini []byte, elem string) []byte {
	eol := "\r\n"
	if len(ini) > 0 && !bytes.Contains(ini, []byte("\r\n")) {
		eol = "\n"
	}
	var lines []string
	if len(ini) > 0 {
		lines = strings.Split(strings.TrimSuffix(strings.ReplaceAll(string(ini), "\r\n", "\n"), "\n"), "\n")
	}
	for n, o := range optKeys {
		v := ""
		for _, c := range []string{"0", "1"} {
			if strings.Contains(elem, " "+o.key+`="`+c+`"`) {
				v = c
			}
		}
		if v == "" {
			continue
		}
		section, done, end := "", false, -1
		for i := range lines {
			if at, _ := optLine(lines[i], &section); at == n && !done {
				lines[i], done = o.key+"="+v, true
			}
			if strings.EqualFold(section, o.section) && strings.TrimSpace(lines[i]) != "" {
				end = i + 1
			}
		}
		switch {
		case done:
		case end >= 0:
			lines = append(lines[:end], append([]string{o.key + "=" + v}, lines[end:]...)...)
		default:
			lines = append(lines, "["+o.section+"]", o.key+"="+v)
		}
	}
	return []byte(strings.Join(lines, eol) + eol)
}

// readSync: a synced file as the element code sees it; Game.ini is shown as a small XML text with its one element.
func (s *Syncer) readSync(file string) ([]byte, error) {
	x, err := os.ReadFile(s.filePath(file))
	if err != nil || file != optFile {
		return x, err
	}
	return []byte("<" + optRoot + ">\n" + optElement(x) + "\n</" + optRoot + ">\n"), nil
}

func (s *Syncer) putOptions(elem []byte) bool {
	p := s.filePath(optFile)
	x, err := os.ReadFile(p)
	if err == nil {
		bk := filepath.Join(s.StateDir, "settings-sync-backup")
		os.MkdirAll(bk, 0o755)
		os.WriteFile(filepath.Join(bk, optFile), x, 0o644)
	}
	os.MkdirAll(filepath.Dir(p), 0o755)
	tmp := p + ".sync-tmp"
	if os.WriteFile(tmp, optMerge(x, string(elem)), 0o644) != nil || os.Rename(tmp, p) != nil {
		os.Remove(tmp)
		return false
	}
	return true
}

// syncedByAny: some account's last sync in this folder left exactly this copy.
func (s *Syncer) syncedByAny(file, elem, sha string) bool {
	b, _ := os.ReadFile(s.statePath())
	for _, ln := range strings.Split(string(b), "\n") {
		if f := strings.Fields(ln); len(f) >= 4 && f[1] == file && f[2] == elem && f[3] == sha {
			return true
		}
	}
	return false
}
