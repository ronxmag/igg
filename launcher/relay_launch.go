package main

// SETTINGS-SYNC (launcher 1.2.0): how the launcher starts the settings relay (relay_main.go).
//   - Windows: before GodsWar.exe starts, ensureSettingsRelay starts "gwlauncher --settings-relay --dir <client>" in the
//     background and waits (at most 5 s) until it has pointed config.ini at itself. One relay serves every game window of
//     the folder ("Start another window" finds it running and reuses it). If it does not come up, config.ini keeps (or
//     gets back) the real login server and the game starts on the direct connection.
//   - Mac Wine app: the app's launcher.sh starts the relay itself for each play folder (each account window has its own
//     folder), with this program's path from GW_SYNC_HELPER (passed with open --env) or, when GodsWar.app was opened on
//     its own, from <data>/settings-sync-helper, which every launcher start writes. Native has its own sync (setsync.c).

import (
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strconv"
	"strings"
	"time"
)

const syncHelperPointer = "settings-sync-helper"

// syncHelperEnv: the environment the Mac Wine app needs to find the relay ("" entries are never returned).
func syncHelperEnv() []string {
	exe, _ := os.Executable()
	if exe = helperPath(exe, readState(dataDir()).LauncherPath); exe == "" {
		return nil
	}
	return []string{"GW_SYNC_HELPER=" + exe}
}

// helperPath (1.2.2): this launcher's own file, or, when it is gone, the newest launcher copy of the state. On a Mac an
// update removes the older copy it runs from (removeOldLaunchers) when the launcher was started without its window
// (the window restarts into the new copy); the Wine app's script would then find no helper and play without sync.
func helperPath(exe, newest string) string {
	for _, p := range []string{exe, newest} {
		if fi, err := os.Stat(p); p != "" && err == nil && fi.Mode().IsRegular() && fi.Mode()&0o111 != 0 {
			return p
		}
	}
	return ""
}

// writeSyncHelperPointer (Mac): this launcher's path for a GodsWar.app opened without the launcher.
func writeSyncHelperPointer(dataDir string) {
	if runtime.GOOS != "darwin" {
		return
	}
	exe, _ := os.Executable()
	if exe = helperPath(exe, readState(dataDir).LauncherPath); exe == "" {
		return
	}
	p := filepath.Join(dataDir, syncHelperPointer)
	if b, err := os.ReadFile(p); err == nil && strings.TrimSpace(string(b)) == exe {
		return
	}
	os.WriteFile(p+".tmp", []byte(exe+"\n"), 0o644)
	os.Rename(p+".tmp", p)
}

// ensureSettingsRelay makes sure a relay serves root (Windows); true when config.ini now points at a running one.
// Never fails the launch: on any problem config.ini names the real login server.
func ensureSettingsRelay(dataDir, root string) bool {
	stateDir := syncStateDir(dataDir, root)
	logf := syncLogger(dataDir, syncLogTag(stateDir))
	rec := readRelayRecord(stateDir)
	if pointsAtRelay(root, rec) {
		if pidAlive(rec.Pid) {
			return true // another window of this folder is playing through it
		}
		if err := restoreConfig(root, rec); err != nil { // a relay that ended without cleaning up
			logf("relay: could not restore config.ini: %v", err)
		}
		os.Remove(filepath.Join(stateDir, "relay.json"))
	}
	if syncOff(dataDir, stateDir) {
		NewSyncer(root, stateDir, logf).RepairSkillFile() // SKILL-BAR GUARD: no relay will do it (1.2.5)
		return false
	}
	exe, err := os.Executable()
	if err != nil {
		return false
	}
	os.MkdirAll(stateDir, 0o755)
	ready := filepath.Join(stateDir, "relay.ready")
	os.Remove(ready)
	cmd := exec.Command(exe, "--settings-relay", "--dir", root, "--data", dataDir, "--ready-file", ready)
	cmd.Dir = dataDir // never the client folder: a running process's folder cannot be renamed by an update on Windows
	detachHelper(cmd)
	if err := cmd.Start(); err != nil {
		logf("relay: could not start: %v", err)
		return false
	}
	exited := make(chan struct{})
	go func() { cmd.Wait(); close(exited) }()
	deadline := time.Now().Add(5 * time.Second)
	for time.Now().Before(deadline) {
		if b, err := os.ReadFile(ready); err == nil {
			if p, err := strconv.Atoi(strings.TrimSpace(string(b))); err == nil && p > 0 && pointsAtRelay(root, relayRecord{Port: p}) {
				return true
			}
		}
		select {
		case <-exited: // off, not the live server, or failed: config.ini is unchanged
			return false
		case <-time.After(100 * time.Millisecond):
		}
	}
	logf("relay: not ready after 5 s: direct connection")
	cmd.Process.Kill()
	if r := readRelayRecord(stateDir); r.Pid == cmd.Process.Pid {
		restoreConfig(root, r)
		os.Remove(filepath.Join(stateDir, "relay.json"))
	}
	return false
}
