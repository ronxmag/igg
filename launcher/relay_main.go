package main

// SETTINGS-SYNC helper (launcher 1.2.0): "gwlauncher --settings-relay --dir <play folder>" runs as its own small
// background process for as long as the game plays from that folder (the launcher window itself closes at START).
//   1. Reads the login server from the folder's config.ini, listens on a free port on 127.0.0.1, points config.ini
//      there (the client reads config.ini at every login click) and writes the port to --ready-file.
//   2. Relays the login connections (relay.go); a login frame starts the settings pull (setsync.go).
//   3. Every second looks at the synced files; 3 s after the game wrote them (System > Quit, or the window's close box:
//      the game's own logout) it pushes the changes. Elements changed here and kept by the pull go up straight away.
//   4. When the game is gone (Mac: the Wine app's launcher script --watch-pid ends; Windows: no GodsWar.exe runs from
//      the folder any more, checked like gameRunning) it puts the real login server back into config.ini, pushes once
//      more and exits.
// Anything that fails before the ready file is written leaves config.ini as it was, and the caller starts the game on
// the direct connection. The launcher (Windows, relay_launch.go) and the Mac app's launcher.sh start it.

import (
	"encoding/json"
	"flag"
	"fmt"
	"net"
	"os"
	"os/signal"
	"path/filepath"
	"strconv"
	"strings"
	"sync"
	"syscall"
	"time"
)

type relayRecord struct {
	Pid      int    `json:"pid"`
	Port     int    `json:"port"`
	Upstream string `json:"upstream"`
}

// syncStateDir: the launcher-side "run" folder of one play folder (state, backup, relay record).
func syncStateDir(dataDir, playDir string) string {
	abs, err := filepath.Abs(playDir)
	if err != nil {
		abs = playDir
	}
	name := strings.Map(func(r rune) rune {
		if r >= 'a' && r <= 'z' || r >= 'A' && r <= 'Z' || r >= '0' && r <= '9' || r == '-' || r == '_' || r == '.' {
			return r
		}
		return '_'
	}, filepath.Base(abs))
	return filepath.Join(dataDir, "settings-sync", name+"-"+shaHex([]byte(strings.ToLower(abs)))[:8])
}

// syncLogTag: the log names a play folder by its hash only (Mac account windows play from GodsWar-<account name>).
func syncLogTag(stateDir string) string {
	b := filepath.Base(stateDir)
	if i := strings.LastIndexByte(b, '-'); i >= 0 {
		return "folder-" + b[i+1:]
	}
	return "folder"
}

// syncOff: GW_SYNC=0, or a settings-sync.off file in the data folder or the play folder's sync folder.
func syncOff(dataDir, stateDir string) bool {
	if os.Getenv("GW_SYNC") == "0" {
		return true
	}
	for _, p := range []string{filepath.Join(dataDir, "settings-sync.off"), filepath.Join(stateDir, "settings-sync.off")} {
		if _, err := os.Stat(p); err == nil {
			return true
		}
	}
	return false
}

func readRelayRecord(stateDir string) relayRecord {
	var r relayRecord
	if b, err := os.ReadFile(filepath.Join(stateDir, "relay.json")); err == nil {
		json.Unmarshal(b, &r)
	}
	return r
}

// configServer: [SERVER] IP and PORT of the folder's config.ini.
func configServer(dir string) (string, string) {
	ini := filepath.Join(dir, "config.ini")
	return iniValue(ini, "SERVER", "IP"), iniValue(ini, "SERVER", "PORT")
}

// pointsAtRelay: config.ini names the relay of this record (127.0.0.1:<its port>).
func pointsAtRelay(dir string, r relayRecord) bool {
	ip, port := configServer(dir)
	return r.Port > 0 && ip == "127.0.0.1" && port == strconv.Itoa(r.Port)
}

// restoreConfig puts the real login server back when config.ini still names this record's relay.
func restoreConfig(dir string, r relayRecord) error {
	if !pointsAtRelay(dir, r) || r.Upstream == "" {
		return nil
	}
	host, port, err := net.SplitHostPort(r.Upstream)
	if err != nil {
		return err
	}
	ini := filepath.Join(dir, "config.ini")
	if err := setIniValue(ini, "SERVER", "IP", host); err != nil {
		return err
	}
	return setIniValue(ini, "SERVER", "PORT", port)
}

// syncURL: the settings site for this login server ("" = no sync): GW_SYNC_URL when set (tests), else the live site
// for the live login server only.
func syncURL(upstream string) string {
	if v := os.Getenv("GW_SYNC_URL"); v != "" {
		return v
	}
	host, port, err := net.SplitHostPort(upstream)
	if err != nil || port != "6999" {
		return ""
	}
	live, _, _ := net.SplitHostPort(syncLiveLogin)
	if host == live {
		return syncLiveURL
	}
	if ips, err := net.LookupHost(host); err == nil {
		for _, ip := range ips {
			if ip == live {
				return syncLiveURL
			}
		}
	}
	return ""
}

// syncLogger appends to <data>/settings-sync.log (never the account name or the key; callers do not pass them).
func syncLogger(dataDir, tag string) func(string, ...any) {
	p := filepath.Join(dataDir, "settings-sync.log")
	var mu sync.Mutex
	return func(f string, a ...any) {
		mu.Lock()
		defer mu.Unlock()
		if fi, err := os.Stat(p); err == nil && fi.Size() > 1<<20 {
			os.Rename(p, p+".old")
		}
		line := time.Now().Format("2006-01-02 15:04:05 ") + "[" + tag + "] " + fmt.Sprintf(f, a...) + "\n"
		if fh, err := os.OpenFile(p, os.O_CREATE|os.O_APPEND|os.O_WRONLY, 0o644); err == nil {
			fh.WriteString(line)
			fh.Close()
		}
	}
}

func runSettingsRelay(args []string) int {
	fs := flag.NewFlagSet("settings-relay", flag.ContinueOnError)
	dir := fs.String("dir", "", "play folder (holds config.ini and Localization/)")
	data := fs.String("data", dataDir(), "launcher data folder (state, log)")
	watchPid := fs.Int("watch-pid", 0, "stop when this process ends (Mac: the Wine app's launcher script); 0 = while GodsWar.exe runs from --dir (Windows)")
	readyFile := fs.String("ready-file", "", "write the relay port here once config.ini points at it")
	upstreamFlag := fs.String("upstream", "", "login server host:port (default: config.ini, unless it already names this folder's relay)")
	grace := fs.Duration("start-grace", 120*time.Second, "how long to wait for the game to start (Windows)")
	if err := fs.Parse(args); err != nil || *dir == "" {
		return 2
	}
	os.MkdirAll(*data, 0o755)
	stateDir := syncStateDir(*data, *dir)
	logf := syncLogger(*data, syncLogTag(stateDir))
	sy := NewSyncer(*dir, stateDir, logf)
	sy.RepairSkillFile() // SKILL-BAR GUARD: before the game reads it; also when the sync is off or this is another server (1.2.5)
	if syncOff(*data, stateDir) {
		logf("SYNC: off")
		return 3
	}
	rec := readRelayRecord(stateDir)
	upstream := *upstreamFlag
	if upstream == "" {
		ip, port := configServer(*dir)
		if pointsAtRelay(*dir, rec) && rec.Upstream != "" { // a relay that did not clean up: its real server
			upstream = rec.Upstream
		} else if ip != "" && port != "" {
			upstream = net.JoinHostPort(ip, port)
		}
	}
	if upstream == "" {
		logf("SYNC: no login server in config.ini: off")
		return 3
	}
	url := syncURL(upstream)
	if url == "" {
		logf("SYNC: not the live server and no GW_SYNC_URL: off")
		restoreConfig(*dir, relayRecord{Port: rec.Port, Upstream: upstream})
		return 3
	}
	if *watchPid > 0 && !pidAlive(*watchPid) {
		return 3
	}
	var (
		mu        sync.Mutex
		lastStamp = sy.FileStamp()
	)
	r := &Relay{Upstream: upstream, Log: logf}
	r.OnLogin = func(user, key string) <-chan struct{} {
		sy.SetAccount(user, key, url)
		logf("SYNC: login seen, pulling settings for this account")
		ch := make(chan struct{})
		go func() {
			// 1.2.2: an answer later than the relay's hold is not merged (the game may have read the files by then)
			res := sy.Pull(user, relayHoldMax, time.Now().Add(relayHoldMax))
			mu.Lock()
			lastStamp = sy.FileStamp() // our own writes are not the game's
			mu.Unlock()
			close(ch)
			if res.Kept > 0 { // 1.2.2 (like setsync.c): changes made here and never sent go up now, not at the game's end
				sy.Push(user, 8*time.Second)
			}
		}()
		return ch
	}
	port, err := r.Listen(0)
	if err != nil {
		logf("relay: cannot listen: %v", err)
		return 1
	}
	rec = relayRecord{Pid: os.Getpid(), Port: port, Upstream: upstream}
	os.MkdirAll(stateDir, 0o755)
	if b, err := json.Marshal(rec); err == nil {
		os.WriteFile(filepath.Join(stateDir, "relay.json"), b, 0o644)
	}
	ini := filepath.Join(*dir, "config.ini")
	if err := setIniValue(ini, "SERVER", "IP", "127.0.0.1"); err == nil {
		err = setIniValue(ini, "SERVER", "PORT", strconv.Itoa(port))
		if err != nil {
			restoreConfig(*dir, rec)
		}
	}
	if !pointsAtRelay(*dir, rec) {
		logf("relay: could not point config.ini at the relay: off")
		r.Close()
		os.Remove(filepath.Join(stateDir, "relay.json"))
		return 1
	}
	if *readyFile != "" {
		tmp := *readyFile + ".tmp"
		if os.WriteFile(tmp, []byte(strconv.Itoa(port)+"\n"), 0o644) != nil || os.Rename(tmp, *readyFile) != nil {
			restoreConfig(*dir, rec)
			r.Close()
			return 1
		}
	}
	logf("relay: ready on 127.0.0.1:%d", port)
	go r.Serve()

	sig := make(chan os.Signal, 1)
	signal.Notify(sig, os.Interrupt, syscall.SIGTERM)
	signal.Ignore(syscall.SIGHUP)
	start := time.Now()
	seen := *watchPid > 0
	gone := 0
	dirty := false
	var dirtyAt time.Time
	tick := time.NewTicker(time.Second)
	defer tick.Stop()
loop:
	for {
		select {
		case <-sig:
			logf("relay: stopped")
			break loop
		case <-tick.C:
		}
		mu.Lock()
		st := sy.FileStamp()
		changed := st != lastStamp
		lastStamp = st
		mu.Unlock()
		users := sy.Users()
		if changed && len(users) > 0 {
			dirty, dirtyAt = true, time.Now()
		}
		if dirty && time.Since(dirtyAt) >= 3*time.Second {
			dirty = false
			for _, u := range users {
				sy.Sync(u, true, 8*time.Second)
			}
			mu.Lock()
			lastStamp = sy.FileStamp()
			mu.Unlock()
		}
		var alive bool
		if *watchPid > 0 {
			alive = pidAlive(*watchPid)
		} else {
			alive = gameRunningAt(*dir)
		}
		if alive {
			seen, gone = true, 0
			continue
		}
		if !seen {
			if time.Since(start) > *grace {
				logf("relay: the game did not start")
				break
			}
			continue
		}
		// System > Reload starts a new GodsWar.exe before the old one ends; still, wait 3 checks before giving up
		if gone++; gone >= 3 {
			break
		}
	}
	r.Close()
	if err := restoreConfig(*dir, rec); err != nil {
		logf("relay: could not restore config.ini: %v", err)
	}
	os.Remove(filepath.Join(stateDir, "relay.json"))
	if *readyFile != "" {
		os.Remove(*readyFile)
	}
	for _, u := range sy.Users() { // the game has ended: what it wrote at Quit
		sy.Sync(u, true, 5*time.Second)
	}
	logf("relay: game ended")
	return 0
}
