package main

// Opt-in end-to-end check (launcher 1.2.4 + Native 0.8.5): the real Settings and START code paths against a TEST copy of
// Native. Never runs in the normal suite. GW_E2E_NATIVE_ROOT = a folder holding a test "GodsWar Native.app" whose script
// reads GW_NATIVE_SUPPORT's folder (never the player's); GW_NATIVE_SUPPORT = that test support folder;
// GW_E2E_SIZE / GW_E2E_SOUND = the choice to make in Settings ("" = START only, keeping the stored choice).
// GW_E2E_DATA = the launcher data folder to keep between the two runs (state.json).

import (
	"os"
	"testing"
)

func TestNativeE2E(t *testing.T) {
	root, sup, data := os.Getenv("GW_E2E_NATIVE_ROOT"), os.Getenv("GW_NATIVE_SUPPORT"), os.Getenv("GW_E2E_DATA")
	if root == "" || sup == "" || data == "" {
		t.Skip("opt-in: set GW_E2E_NATIVE_ROOT, GW_NATIVE_SUPPORT and GW_E2E_DATA")
	}
	t.Setenv("HOME", data) // the launcher's own state never touches the real one
	os.MkdirAll(data, 0o755)
	a := newGUIApp(&Config{DataDir: data, Platform: "mac", Version: Version, Engine: EngineNative})
	a.win = &fakeWin{}
	a.root = root
	if size := os.Getenv("GW_E2E_SIZE"); size != "" {
		a.click("settings")
		a.click("size:" + size)
		if os.Getenv("GW_E2E_SOUND") == "off" {
			a.click("soundOff")
		} else {
			a.click("soundOn")
		}
		a.click("confirm")
		st := readState(data)
		t.Logf("state after Settings: display=%q sound=%q", st.Display, st.Sound)
	}
	a.start()
	if !a.started {
		t.Fatalf("START did not start: %s %s", a.status, a.detail)
	}
	t.Logf("started; status %q", a.status)
}
