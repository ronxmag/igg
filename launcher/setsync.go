package main

// SETTINGS-SYNC for the launcher (launcher 1.2.0, 16 Dec 2026): the Go port of native/exe-port/host/setsync.c, so the
// Windows client and the Mac Wine app (GodsWar.app) keep the same per-character settings (skill bars, auto-fight, bag,
// map view, private-message, rotation map and stall settings) as GodsWar Native and the iPhone app.
//
// The 2.51 client keeps them in Localization/en_us/Settings/User/*.xml, one self-closing element per character
// (<playerDB15 .../> in Skill.xml, <player15 .../> in the others). It reads them while entering the world and, at
// System > Quit, reads each file again, replaces its own character's element and writes the file back.
//
// The launcher learns the account from the game's own login frame. A local relay (relay.go) sits between the client and
// the login server; it reads (a decrypted copy of) the frame: opcode 1, the scrambled name at +4, the md5 of the
// password as 32 lowercase hex characters at +36 (kept in memory only, never logged or written). It then talks to the
// player site's /api/settings/v2 (signup/app/gwsignup.py), which checks the same md5 against the account's verifier:
//   after login: pull every stored element of the account's characters and merge it into the local files (the login
//     server's answer is held back until that is done, at most 6 s);
//   after the game writes these files (3 s later) and when the game ends: push the elements that changed since the
//     last sync.
// Per element: remote changed + local unchanged since the last sync -> take remote; local changed -> push (the server
// takes it when it was based on the server's copy, else the newer one wins by time); both changed -> newer wins.
// Same rules, request format, state file (settings-sync.state) and backup folder (settings-sync-backup/) as setsync.c;
// they live in the launcher's data folder, one folder per play folder (settings-sync/<folder>-<hash>/). Off with
// GW_SYNC=0 or a file settings-sync.off (in the data folder or that play folder's sync folder). Only for the live
// server (login YOUR_SERVER_IP:6999) unless GW_SYNC_URL names another site (tests: a local gwsignup).
//
// Differences from setsync.c, both because one launcher relay can serve several game windows of one folder (Windows):
// each account seen on the relay is its own session (setsync.c keeps one per process), and the state file is read for
// that account before every request (setsync.c reads it at the pull and keeps it in memory; same result).

import (
	"bytes"
	"crypto/sha256"
	"encoding/base64"
	"encoding/hex"
	"fmt"
	"io"
	"net/http"
	"os"
	"path/filepath"
	"sort"
	"strconv"
	"strings"
	"sync"
	"time"
)

// Settings sync runs only for your own login server: set it at build time with -X main.syncLiveLogin=IP:6999 (GW_LOGIN_ADDR).
var (
	syncLiveURL   = "https://" + NewsHost + "/api/settings/v2"
	syncLiveLogin = "YOUR_SERVER_IP:6999"
)

const (
	syncUserDir   = "Localization/en_us/Settings/User"
	syncMaxChars  = 32
)

// HotbarSet.xml (client 1.5.27): the skill-bar layout per character (ArrangeHUD.lua HOTBAR, <playerDB15 layout="paged" />);
// the player site must list it first (gwsignup.py ELEMENT_FILES), or the whole request is refused.
var syncFiles = []string{"Skill.xml", "AutoFightSet.xml", "BagSet.xml", "MapViewSet.xml", "PersonalMsgSet.xml",
	"RotationMapSet.xml", "StallSet.xml", "HotbarSet.xml", optFile}

// ---------------------------------------------------------------- the game's login name scrambling (server PacketText.cs)
var (
	loginLShift = []int{0, 1, -1, -3, 2, 7, 1, 2, -2, 7, 2, 4, 1, 2, 7, 23, 2, 1, 2, 7, 1, 2, 2, 4, 2, 7, 15, -2, 2, 1, 11}
	loginDShift = []int{0, -1, -3, 3, -2, 3, -1, -2, 4, 3, -2, 2, -1, -2, 3, 3, -2, -1, -2, 3, -1, 0, 0, 2, -2, 3, -5, -6, -2, -1, 1}
)

func shiftIn(v, base, size, sh int) int {
	s := (v - base + sh) % size
	if s < 0 {
		s += size
	}
	return base + s
}

// decodeLoginName undoes the client's scrambling of the account name (raw: the 32 name bytes of the login frame, up to
// the first NUL).
func decodeLoginName(raw []byte) string {
	if i := bytes.IndexByte(raw, 0); i >= 0 {
		raw = raw[:i]
	}
	s := strings.Trim(string(raw), " \t\r\n")
	li := len(s)
	if li > 30 {
		li = 30
	}
	out := make([]byte, 0, len(s))
	for i := 0; i < len(s) && len(out)+1 < 40; i++ {
		c := int(s[i])
		switch {
		case c >= 'a' && c <= 'z':
			c = shiftIn(c, 'a', 26, loginLShift[li])
		case c >= '0' && c <= '9':
			c = shiftIn(c, '0', 10, loginDShift[li])
		}
		out = append(out, byte(c))
	}
	return string(out)
}

// parseLoginFrame: the account name and password md5 of a plain-text login frame ([u16 size][u16 opcode 1], name at
// +4, md5 at +36), with setsync_on_frame's checks. ok = false for any other frame.
func parseLoginFrame(f []byte) (user, key string, ok bool) {
	if len(f) < 72 || int(f[2])|int(f[3])<<8 != 1 {
		return "", "", false
	}
	n := int(f[0]) | int(f[1])<<8
	if n < 72 || n > 1024 {
		return "", "", false
	}
	k := f[36:68]
	for _, c := range k {
		if !(c >= '0' && c <= '9' || c >= 'a' && c <= 'f') { // not the md5 form: skip
			return "", "", false
		}
	}
	name := decodeLoginName(f[4:36])
	if name == "" || strings.Contains(name, " ") {
		return "", "", false
	}
	return name, string(k), true
}

// ---------------------------------------------------------------- the XML files (one self-closing element per character)
type syncElem struct {
	a, b int
	name string
	id   int
}

func isAlnum(c byte) bool {
	return c >= '0' && c <= '9' || c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z'
}

// parseElemName: s starts after '<'. The element name (playerDBn / playern) and its character id.
func parseElemName(s []byte) (string, int, bool) {
	k := 0
	for k < 23 && k < len(s) && isAlnum(s[k]) {
		k++
	}
	if k >= len(s) || (s[k] != ' ' && s[k] != '/' && s[k] != '>') {
		return "", 0, false
	}
	name := string(s[:k])
	var d string
	switch {
	case strings.HasPrefix(name, "playerDB"):
		d = name[8:]
	case strings.HasPrefix(name, "player"):
		d = name[6:]
	default:
		return "", 0, false
	}
	if d == "" || len(d) > 9 {
		return "", 0, false
	}
	for i := 0; i < len(d); i++ {
		if d[i] < '0' || d[i] > '9' {
			return "", 0, false
		}
	}
	id, _ := strconv.Atoi(d)
	return name, id, true
}

// syncElements finds the <playerDBn .../> / <playern .../> elements (self-closing, on one line), at most 64.
func syncElements(x []byte) []syncElem {
	var out []syncElem
	for p := 0; p < len(x) && len(out) < 64; p++ {
		i := bytes.IndexByte(x[p:], '<')
		if i < 0 {
			break
		}
		p += i
		name, id, ok := parseElemName(x[p+1:])
		if !ok {
			continue
		}
		e := bytes.Index(x[p:], []byte("/>"))
		if e < 0 {
			continue
		}
		e += p
		if lt := bytes.IndexByte(x[p+1:], '<'); lt >= 0 && p+1+lt < e {
			continue
		}
		if bytes.IndexByte(x[p:e], '\n') >= 0 {
			continue
		}
		out = append(out, syncElem{a: p, b: e + 2, name: name, id: id})
	}
	return out
}

func syncRoot(x []byte) string {
	for p := 0; p < len(x); p++ {
		i := bytes.IndexByte(x[p:], '<')
		if i < 0 {
			return ""
		}
		p += i
		if p+1 < len(x) && (x[p+1] == '?' || x[p+1] == '!' || x[p+1] == '/') {
			continue
		}
		k := p + 1
		for k < len(x) && k-p-1 < 47 && (isAlnum(x[k]) || x[k] == '_') {
			k++
		}
		return string(x[p+1 : k])
	}
	return ""
}

func shaHex(b []byte) string { s := sha256.Sum256(b); return hex.EncodeToString(s[:]) }

// barSlots (launcher 1.2.2, the Native save-now guard's bar_slots, setsync.c): the set slots of one Skill.xml element,
// i.e. the numbered attributes skillN / itemN whose value is not "-1". "skill", "rskill", "ritem" and "edition" are not
// slots. -1 when elem is not a Skill.xml element (the guard is only for skill bars).
func barSlots(file string, elem []byte) int {
	if file != "Skill.xml" {
		return -1
	}
	set := 0
	for q := 0; ; {
		i := bytes.Index(elem[q:], []byte(`="`))
		if i < 0 {
			break
		}
		q += i
		k := q
		for k > 0 && elem[k-1] >= '0' && elem[k-1] <= '9' {
			k--
		}
		if k < q && (k >= 5 && string(elem[k-5:k]) == "skill" || k >= 4 && string(elem[k-4:k]) == "item") &&
			!bytes.HasPrefix(elem[q+2:], []byte(`-1"`)) {
			set++
		}
		q += 2
	}
	return set
}

// ---------------------------------------------------------------- one play folder's syncer
type syncAccount struct {
	key    string // md5 of the password (lowercase hex); memory only
	url    string
	chars  []int                        // the account's characters, from the last successful request (empty = no successful request yet)
	pulled bool                         // a pull was merged into the local files this session (launcher 1.2.2)
	server map[[2]string]syncServerElem // what the server held at the last successful request (file, element)
}

// syncServerElem: one element as the server held it (launcher 1.2.2: the empty-bar guard and the never-synced check).
type syncServerElem struct {
	sha   string
	slots int // set skill-bar slots (Skill.xml only; -1 for other files)
}

type Syncer struct {
	Dir      string // play folder (holds Localization/...)
	StateDir string // settings-sync.state, settings-sync-backup/
	Log      func(string, ...any)
	HTTP     *http.Client

	mu       sync.Mutex // accounts
	accounts map[string]*syncAccount
	syncMu   sync.Mutex // one request at a time (state + files)
}

func NewSyncer(dir, stateDir string, logf func(string, ...any)) *Syncer {
	return &Syncer{Dir: dir, StateDir: stateDir, Log: logf, accounts: map[string]*syncAccount{},
		HTTP: &http.Client{CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }}}
}

func (s *Syncer) logf(f string, a ...any) {
	if s.Log != nil {
		s.Log(f, a...)
	}
}

func (s *Syncer) filePath(file string) string {
	return filepath.Join(s.Dir, filepath.FromSlash(syncUserDir), file)
}

// SetAccount records a login seen on the relay (a new key for a known account replaces the old one). Another login of
// the same account keeps its character list, like setsync.c (which only forgets it when another account logs in).
func (s *Syncer) SetAccount(user, key, url string) {
	s.mu.Lock()
	defer s.mu.Unlock()
	a := s.accounts[user]
	if a == nil {
		a = &syncAccount{}
		s.accounts[user] = a
	}
	a.key, a.url = key, url
}

// Users: the accounts seen so far, sorted.
func (s *Syncer) Users() []string {
	s.mu.Lock()
	defer s.mu.Unlock()
	var u []string
	for k := range s.accounts {
		u = append(u, k)
	}
	sort.Strings(u)
	return u
}

// ---- state: last synced sha per (user, file, element), "user file element sha" per line
type syncState struct{ m map[[2]string]string }

func (s *Syncer) statePath() string { return filepath.Join(s.StateDir, "settings-sync.state") }

func (s *Syncer) stateLoad(user string) *syncState {
	st := &syncState{m: map[[2]string]string{}}
	b, err := os.ReadFile(s.statePath())
	if err != nil {
		return st
	}
	for _, ln := range strings.Split(string(b), "\n") {
		f := strings.Fields(ln)
		if len(f) >= 4 && f[0] == user {
			st.m[[2]string{f[1], f[2]}] = f[3]
		}
	}
	return st
}

func (s *Syncer) stateSave(user string, st *syncState) { // other users' lines are kept as they were
	var out bytes.Buffer
	if b, err := os.ReadFile(s.statePath()); err == nil {
		for _, ln := range strings.SplitAfter(string(b), "\n") {
			f := strings.Fields(ln)
			if len(f) >= 1 && f[0] != user {
				out.WriteString(ln)
			}
		}
	}
	keys := make([][2]string, 0, len(st.m))
	for k := range st.m {
		keys = append(keys, k)
	}
	sort.Slice(keys, func(i, j int) bool { return keys[i][0]+" "+keys[i][1] < keys[j][0]+" "+keys[j][1] })
	for _, k := range keys {
		fmt.Fprintf(&out, "%s %s %s %s\n", user, k[0], k[1], st.m[k])
	}
	os.MkdirAll(s.StateDir, 0o755)
	tmp := s.statePath() + ".tmp"
	if os.WriteFile(tmp, out.Bytes(), 0o644) == nil {
		os.Rename(tmp, s.statePath())
	}
}

// putElement rewrites one file with the given element replaced or added; keeps the previous copy in
// settings-sync-backup/.
func (s *Syncer) putElement(file, root string, text []byte) bool {
	if file == optFile {
		return s.putOptions(text)
	}
	p := s.filePath(file)
	x, rerr := os.ReadFile(p)
	have := rerr == nil
	eol := "\r\n"
	if have && !bytes.Contains(x, []byte("\r\n")) {
		eol = "\n"
	}
	if len(text) < 3 {
		return false
	}
	if file == "Skill.xml" { // SKILL-BAR GUARD: never write an element the client cannot read (setsync_skill.go)
		if fixed, n := skillBarRepair(text, s.skillKnown()); n > 0 {
			s.logf("SYNC pull: %d unreadable skill-bar entries repaired before writing", n)
			text = fixed
		}
	}
	name, _, ok := parseElemName(text[1:])
	if !ok {
		return false
	}
	var b bytes.Buffer
	if !have || len(x) == 0 { // no file yet: the same layout the client writes
		fmt.Fprintf(&b, "<?xml version=\"1.0\" encoding=\"UTF-8\" ?>%s<!--this is %s-->%s<%s>%s    ", eol, root, eol, root, eol)
		b.Write(text)
		fmt.Fprintf(&b, "%s</%s>%s", eol, root, eol)
	} else {
		at := -1
		el := syncElements(x)
		for i := range el {
			if el[i].name == name {
				at = i
			}
		}
		if at >= 0 {
			b.Write(x[:el[at].a])
			b.Write(text)
			b.Write(x[el[at].b:])
		} else { // before the closing root tag
			c := bytes.LastIndex(x, []byte("</"+root+">"))
			if c < 0 {
				c = bytes.LastIndex(x, []byte("</"))
			}
			if c < 0 {
				return false
			}
			b.Write(x[:c])
			b.WriteString("    ")
			b.Write(text)
			b.WriteString(eol)
			b.Write(x[c:])
		}
	}
	if have {
		bk := filepath.Join(s.StateDir, "settings-sync-backup")
		os.MkdirAll(bk, 0o755)
		os.WriteFile(filepath.Join(bk, file), x, 0o644)
	}
	os.MkdirAll(filepath.Dir(p), 0o755)
	tmp := p + ".sync-tmp"
	if err := os.WriteFile(tmp, b.Bytes(), 0o644); err != nil {
		os.Remove(tmp)
		return false
	}
	if err := os.Rename(tmp, p); err != nil {
		os.Remove(tmp)
		return false
	}
	return true
}

// ---------------------------------------------------------------- one request
type syncSent struct{ file, elem, sha string }

// syncUnmerged: the state's sha for an element the game wrote while the account's copy was not merged here.
const syncUnmerged = "unmerged"

// SyncResult: what one request did (launcher 1.2.2).
type SyncResult struct {
	OK      bool // the request went through (a push with nothing to send counts as done)
	Kept    int  // pull: local elements newer than the server's copy (they still need a push)
	Guarded int  // pull: server elements with an empty skill bar not put over a bar with skills here
}

// Sync: push=false pulls and merges; push=true pushes the changed elements of the account's characters. Returns
// whether the request went through (a push with nothing to send counts as done).
func (s *Syncer) Sync(user string, push bool, timeout time.Duration) bool {
	if push {
		return s.Push(user, timeout).OK
	}
	return s.Pull(user, timeout, time.Time{}).OK
}

// account: a copy of what a request needs (ok = false: no such account).
func (s *Syncer) account(user string) (key, url string, chars []int, pulled bool, server map[[2]string]syncServerElem, ok bool) {
	s.mu.Lock()
	defer s.mu.Unlock()
	a := s.accounts[user]
	if a == nil {
		return "", "", nil, false, nil, false
	}
	return a.key, a.url, append([]int(nil), a.chars...), a.pulled, a.server, true
}

// request posts body (the key is wiped afterwards) and parses the answer: the character list, the server's elements
// and the put statuses. The account's character list and server copy are updated from a good answer.
type syncItem struct {
	file, elem, sha, root string
	at                    int64
	text                  []byte
}

func (s *Syncer) request(user, url string, body *bytes.Buffer, timeout time.Duration) (ok bool, chars []int, items []syncItem, puts map[[2]string]string) {
	code, resp := s.post(url, body.Bytes(), timeout)
	b := body.Bytes() // the key
	for i := range b {
		b[i] = 0
	}
	if code != 200 || resp == nil {
		return false, nil, nil, nil
	}
	puts = map[[2]string]string{}
	gotChars := false
	for _, ln := range strings.Split(string(resp), "\n") {
		if strings.HasPrefix(ln, "chars") {
			gotChars = true
			for _, t := range strings.Fields(ln[5:]) {
				if len(chars) >= syncMaxChars {
					break
				}
				v, _ := strconv.Atoi(t)
				chars = append(chars, v)
			}
			continue
		}
		f := strings.Fields(ln)
		if len(f) >= 4 && f[0] == "put" {
			puts[[2]string{f[1], f[2]}] = f[3]
			continue
		}
		if len(f) < 7 || f[0] != "item" {
			continue
		}
		known := false
		for _, n := range syncFiles {
			known = known || n == f[1]
		}
		if !known {
			continue
		}
		text, err := base64.StdEncoding.DecodeString(f[6])
		if err != nil {
			continue
		}
		at, _ := strconv.ParseInt(f[3], 10, 64)
		items = append(items, syncItem{file: f[1], elem: f[2], sha: f[4], root: f[5], at: at, text: text})
	}
	srv := map[[2]string]syncServerElem{}
	for _, it := range items {
		srv[[2]string{it.file, it.elem}] = syncServerElem{sha: it.sha, slots: barSlots(it.file, it.text)}
	}
	s.mu.Lock()
	if a := s.accounts[user]; a != nil {
		if gotChars && len(chars) > 0 {
			a.chars = chars
		}
		a.server = srv
	}
	s.mu.Unlock()
	return true, chars, items, puts
}

func syncBody(user, key string) *bytes.Buffer {
	var body bytes.Buffer
	fmt.Fprintf(&body, "user %s\nkey %s\n", user, key)
	return &body
}

// Pull merges the server's elements into the local files. applyBy (not zero): an answer that arrives after it is not
// merged (the game may already have read the old files; its Quit save would then write the old bar over the merge),
// only the character list is kept, so this session's pushes still work; the next login merges it.
func (s *Syncer) Pull(user string, timeout time.Duration, applyBy time.Time) SyncResult {
	s.syncMu.Lock()
	defer s.syncMu.Unlock()
	key, url, _, _, _, ok := s.account(user)
	if !ok {
		return SyncResult{}
	}
	ok, nch, items, _ := s.request(user, url, syncBody(user, key), timeout)
	if !ok {
		s.logf("SYNC pull: failed (HTTP error or no answer)")
		return SyncResult{}
	}
	if !applyBy.IsZero() && time.Now().After(applyBy) {
		s.logf("SYNC pull: the answer came after the game went on: not merged (the next login merges it); %d characters", len(nch))
		return SyncResult{OK: true}
	}
	st := s.stateLoad(user)
	applied, kept, same, guarded := 0, 0, 0, 0
	for _, it := range items {
		p := s.filePath(it.file)
		x, _ := s.readSync(it.file)
		var mt int64
		if fi, err := os.Stat(p); err == nil {
			mt = fi.ModTime().Unix()
		}
		atI := -1
		el := syncElements(x)
		for i := range el {
			if el[i].name == it.elem {
				atI = i
			}
		}
		lsh := ""
		if atI >= 0 {
			lsh = shaHex(x[el[atI].a:el[atI].b])
		}
		k := [2]string{it.file, it.elem}
		last, have := st.m[k]
		switch {
		case atI >= 0 && lsh == it.sha:
			st.m[k] = it.sha
			same++
		case atI >= 0 && barSlots(it.file, it.text) == 0 && barSlots(it.file, x[el[atI].a:el[atI].b]) > 0:
			// EMPTY-BAR GUARD: never put an empty skill bar over one with skills (the state keeps the last synced sha,
			// so the local bar is pushed only when it changes here)
			guarded++
			s.logf("SYNC pull: the server's %s bar for %s is empty: the bar here is kept", strings.TrimSuffix(it.file, ".xml"), it.elem)
		case it.file == optFile && (!have || s.syncedByAny(it.file, it.elem, lsh)):
			// Game.ini is one file for every account of this folder: a copy some account's sync left here is not a change by
			// this player, and on a computer this account never synced the account's own choices win
			if s.putElement(it.file, it.root, it.text) {
				st.m[k] = it.sha
				applied++
			}
		case atI < 0 || (have && (last == lsh || last == syncUnmerged)) || mt <= it.at:
			// local unchanged since the last sync, or older, or written while this computer had not merged the account's
			// copy (a failed login pull: the game saved what it had, e.g. a default bar)
			if s.putElement(it.file, it.root, it.text) {
				st.m[k] = it.sha
				applied++
			}
		default:
			kept++ // changed here after the server's copy: pushed next, newer wins
		}
	}
	s.mu.Lock()
	if a := s.accounts[user]; a != nil {
		a.pulled = true
	}
	s.mu.Unlock()
	s.stateSave(user, st)
	extra := ""
	if guarded > 0 {
		extra = fmt.Sprintf(", %d empty bars not applied", guarded)
	}
	s.logf("SYNC pull: %d characters, %d elements on the server: %d applied, %d already the same, %d newer here (kept)%s",
		len(nch), len(items), applied, same, kept, extra)
	return SyncResult{OK: true, Kept: kept, Guarded: guarded}
}

// Push sends the elements of the account's characters that changed since the last sync. With no character list yet
// (the login pull failed or timed out), one request without puts learns it first (nothing is merged then).
// Not sent (launcher 1.2.2):
//   - a Skill.xml element with no set slot while the server's copy has some (EMPTY-BAR GUARD: a bar the game saved
//     before it had loaded one, e.g. on a computer whose login pull failed, must never replace a real bar; a player who
//     really clears every slot keeps that on this computer only);
//   - an element this computer never synced while the server holds another copy, unless this session's pull merged:
//     the game saved it without the account's copy (e.g. a default bar after a failed login pull). It is marked
//     "unmerged" in the state, and the next pull puts the server's copy in (the old file stays in settings-sync-backup).
func (s *Syncer) Push(user string, timeout time.Duration) SyncResult {
	s.syncMu.Lock()
	defer s.syncMu.Unlock()
	key, url, chars, pulled, server, ok := s.account(user)
	if !ok {
		return SyncResult{}
	}
	if len(chars) == 0 {
		if ok, nch, _, _ := s.request(user, url, syncBody(user, key), timeout); !ok || len(nch) == 0 {
			s.logf("SYNC push: skipped (the server could not be asked for this account's characters)")
			return SyncResult{}
		}
		key, url, chars, pulled, server, _ = s.account(user)
		s.logf("SYNC push: character list fetched (the login pull did not finish)")
	}
	st := s.stateLoad(user)
	owned := map[int]bool{}
	for _, c := range chars {
		owned[c] = true
	}
	body := syncBody(user, key)
	var sent []syncSent
	guarded, unsynced := 0, 0
	for _, file := range syncFiles {
		p := s.filePath(file)
		x, err := s.readSync(file)
		if err != nil {
			continue
		}
		var mt int64
		if fi, err := os.Stat(p); err == nil {
			mt = fi.ModTime().Unix()
		}
		root := syncRoot(x)
		if root == "" {
			root = "Settings"
		}
		for _, e := range syncElements(x) {
			if !owned[e.id] && !(file == optFile && e.name == optElem) { // another account's character on this computer
				continue
			}
			text := x[e.a:e.b]
			sh := shaHex(text)
			k := [2]string{file, e.name}
			last, have := st.m[k]
			if have && last == sh {
				continue
			}
			srv, onServer := server[k]
			if onServer && srv.sha == sh {
				st.m[k] = sh // the same as the server's: nothing to send
				continue
			}
			if onServer && srv.slots > 0 && barSlots(file, text) == 0 {
				guarded++
				s.logf("SYNC push: %s's %s bar here is empty and the server's is not: not sent", e.name, strings.TrimSuffix(file, ".xml"))
				continue
			}
			if (!have || last == syncUnmerged) && onServer && !pulled {
				st.m[k] = syncUnmerged // the next pull takes the server's copy (unless it would empty a bar)
				unsynced++
				continue
			}
			base := "-"
			if have && last != syncUnmerged {
				base = last
			}
			fmt.Fprintf(body, "put %s %s %d %s %s %s\n", file, e.name, mt, base, root, base64.StdEncoding.EncodeToString(text))
			sent = append(sent, syncSent{file, e.name, sh})
		}
	}
	if unsynced > 0 {
		s.logf("SYNC push: %d elements never merged here and different on the server: not sent (the next login takes the server's copy)", unsynced)
	}
	if len(sent) == 0 {
		for i := range body.Bytes() {
			body.Bytes()[i] = 0
		}
		s.stateSave(user, st)
		s.logf("SYNC push: nothing changed")
		return SyncResult{OK: true, Guarded: guarded}
	}
	ok, _, _, puts := s.request(user, url, body, timeout)
	if !ok {
		s.logf("SYNC push: failed (HTTP error or no answer)")
		return SyncResult{Guarded: guarded}
	}
	oks, stale := 0, 0
	for _, x := range sent {
		switch puts[[2]string{x.file, x.elem}] {
		case "ok", "same":
			st.m[[2]string{x.file, x.elem}] = x.sha
			oks++
		case "stale":
			stale++
		}
	}
	s.stateSave(user, st)
	s.logf("SYNC push: %d sent, %d stored, %d refused (server copy newer)", len(sent), oks, stale)
	return SyncResult{OK: true, Guarded: guarded}
}

func (s *Syncer) post(url string, body []byte, timeout time.Duration) (int, []byte) {
	req, err := http.NewRequest("POST", url, bytes.NewReader(body))
	if err != nil {
		return -1, nil
	}
	req.Header.Set("Content-Type", "text/plain")
	req.Header.Set("User-Agent", "gwlauncher/"+Version+" settings-sync") // so the site's log shows launcher requests
	c := *s.HTTP
	c.Timeout = timeout
	r, err := c.Do(req)
	if err != nil {
		return -1, nil
	}
	defer r.Body.Close()
	b, err := io.ReadAll(io.LimitReader(r.Body, 4<<20))
	if err != nil {
		return -1, nil
	}
	return r.StatusCode, b
}

// FileStamp: size and mtime of every synced file (to notice the game writing them).
func (s *Syncer) FileStamp() string {
	var b strings.Builder
	for _, f := range syncFiles {
		if fi, err := os.Stat(s.filePath(f)); err == nil {
			fmt.Fprintf(&b, "%s %d %d;", f, fi.Size(), fi.ModTime().UnixNano())
		}
	}
	return b.String()
}
