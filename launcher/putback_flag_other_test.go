//go:build !darwin && !windows

package main

import "testing"

func holdFlag(t *testing.T, p string) func() { t.Skip("needs a held file"); return nil }
