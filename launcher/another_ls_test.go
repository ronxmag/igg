package main

import (
	"os"
	"testing"
	"time"
)

// GW_LS_TEST=<folder with a stub GodsWar.app>: two presses open two copies (LaunchServices "open -n" + --add-window).
func TestAnotherLaunchServices(t *testing.T) {
	root := os.Getenv("GW_LS_TEST")
	if root == "" {
		t.Skip("set GW_LS_TEST")
	}
	for i := 0; i < 2; i++ {
		if err := LaunchAnother(root, "mac", EngineWine); err != nil {
			t.Fatal(err)
		}
		time.Sleep(3 * time.Second)
	}
}
