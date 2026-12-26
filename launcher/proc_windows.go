//go:build windows

package main

import (
	"os/exec"
	"path/filepath"
	"strings"
	"syscall"
	"unsafe"
)

// pidAlive: the process exists and has not ended (SETTINGS-SYNC relay record).
func pidAlive(pid int) bool {
	if pid <= 0 {
		return false
	}
	h, err := syscall.OpenProcess(0x1000, false, uint32(pid)) // PROCESS_QUERY_LIMITED_INFORMATION
	if err != nil {
		return false
	}
	defer syscall.CloseHandle(h)
	var code uint32
	if syscall.GetExitCodeProcess(h, &code) != nil {
		return false
	}
	return code == 259 // STILL_ACTIVE
}

// detachHelper: the settings relay outlives the launcher window and has no console.
func detachHelper(cmd *exec.Cmd) {
	cmd.SysProcAttr = &syscall.SysProcAttr{CreationFlags: 0x00000200 | 0x00000008, HideWindow: true} // NEW_PROCESS_GROUP | DETACHED_PROCESS
}

var procQueryFullProcessImageName = syscall.NewLazyDLL("kernel32.dll").NewProc("QueryFullProcessImageNameW")

// gameRunningAt: some process runs root\GodsWar.exe (a process snapshot: unlike gameRunning, never opens the exe, so it
// cannot get in the way of the game starting). Covers System > Reload's new copy and several windows.
func gameRunningAt(root string) bool {
	want := strings.ToLower(filepath.Clean(filepath.Join(root, "GodsWar.exe")))
	snap, err := syscall.CreateToolhelp32Snapshot(syscall.TH32CS_SNAPPROCESS, 0)
	if err != nil {
		return gameRunning(root)
	}
	defer syscall.CloseHandle(snap)
	var pe syscall.ProcessEntry32
	pe.Size = uint32(unsafe.Sizeof(pe))
	for err = syscall.Process32First(snap, &pe); err == nil; err = syscall.Process32Next(snap, &pe) {
		if !strings.EqualFold(syscall.UTF16ToString(pe.ExeFile[:]), "GodsWar.exe") {
			continue
		}
		h, err := syscall.OpenProcess(0x1000, false, pe.ProcessID)
		if err != nil {
			continue
		}
		buf := make([]uint16, 1024)
		n := uint32(len(buf))
		r, _, _ := procQueryFullProcessImageName.Call(uintptr(h), 0, uintptr(unsafe.Pointer(&buf[0])), uintptr(unsafe.Pointer(&n)))
		syscall.CloseHandle(h)
		if r != 0 && strings.ToLower(filepath.Clean(syscall.UTF16ToString(buf[:n]))) == want {
			return true
		}
	}
	return false
}
