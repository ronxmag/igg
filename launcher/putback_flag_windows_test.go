package main

import (
	"syscall"
	"testing"
)

// holdFlag opens the file as the game's C runtime does: others may read and write, nobody may rename or delete it.
func holdFlag(t *testing.T, p string) func() {
	n, _ := syscall.UTF16PtrFromString(p)
	h, err := syscall.CreateFile(n, syscall.GENERIC_READ, syscall.FILE_SHARE_READ|syscall.FILE_SHARE_WRITE, nil, syscall.OPEN_EXISTING, syscall.FILE_ATTRIBUTE_NORMAL, 0)
	if err != nil {
		t.Fatal(err)
	}
	return func() { syscall.CloseHandle(h) }
}
