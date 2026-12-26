//go:build !windows

package main

import (
	"errors"
	"os/exec"
	"syscall"
)

// pidAlive: the process exists (SETTINGS-SYNC relay record, --watch-pid).
func pidAlive(pid int) bool {
	if pid <= 0 {
		return false
	}
	err := syscall.Kill(pid, 0)
	return err == nil || errors.Is(err, syscall.EPERM)
}

// detachHelper: the settings relay outlives the launcher in its own session.
func detachHelper(cmd *exec.Cmd) { cmd.SysProcAttr = &syscall.SysProcAttr{Setsid: true} }

// gameRunningAt: a game runs from root (the relay's exit check). Not used on a Mac (the Wine app passes --watch-pid).
func gameRunningAt(root string) bool { return gameRunning(root) }
