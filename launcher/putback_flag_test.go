//go:build darwin

package main

import (
	"syscall"
	"testing"
)

const ufImmutable = 2

// holdFlag makes a file impossible to replace, as a running game does on Windows.
func holdFlag(t *testing.T, p string) func() {
	if err := syscall.Chflags(p, ufImmutable); err != nil {
		t.Fatal(err)
	}
	return func() { syscall.Chflags(p, 0) }
}
