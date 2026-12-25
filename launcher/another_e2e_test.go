package main

import (
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"runtime"
	"strings"
	"sync/atomic"
	"testing"
	"time"
)

// GW_ANOTHER_E2E=<folder with stub "GodsWar.app" and "GodsWar Native.app" that append "$0 $*" to launched.txt>:
// the real button handler against a real HTTP status answer and real LaunchServices (Mac). Off -> nothing starts;
// on -> each press starts one more copy (Wine with --add-window, Native plain); switched off again -> nothing starts.
func TestAnotherEndToEnd(t *testing.T) {
	root := os.Getenv("GW_ANOTHER_E2E")
	if root == "" {
		t.Skip("set GW_ANOTHER_E2E")
	}
	var on atomic.Bool
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if on.Load() {
			w.Write([]byte(`{"multi_login":true,"max_windows":2}`))
		} else {
			w.Write([]byte(`{"multi_login":false,"max_windows":1}`))
		}
	}))
	defer srv.Close()
	log := filepath.Join(root, "launched.txt")
	os.WriteFile(log, nil, 0o644)
	lines := func() []string {
		time.Sleep(4 * time.Second)
		b, _ := os.ReadFile(log)
		return strings.Fields(strings.ReplaceAll(strings.TrimSpace(string(b)), "\n", " | "))
	}
	engines, want := []string{EngineWine, EngineNative}, map[string]string{EngineWine: "GodsWar.app", EngineNative: NativeApp}
	if runtime.GOOS == "windows" { // GW_ANOTHER_E2E holds a stub GodsWar.exe
		engines, want = []string{EngineWine}, map[string]string{EngineWine: "GodsWar.exe"}
	}
	for _, eng := range engines {
		os.WriteFile(log, nil, 0o644)
		a := newGUIApp(&Config{DataDir: t.TempDir(), Platform: PlatformName(), Version: Version, Engine: eng, StatusURL: srv.URL})
		a.root = root
		on.Store(false)
		a.startAnother()
		if l := lines(); len(l) != 0 || !strings.Contains(a.status, "one game window") {
			t.Fatalf("%s off: launched %v, status %q", eng, l, a.status)
		}
		on.Store(true)
		a.startAnother()
		a.startAnother()
		time.Sleep(4 * time.Second)
		b, _ := os.ReadFile(log)
		got := strings.Split(strings.TrimSpace(strings.ReplaceAll(string(b), "\r", "")), "\n")
		t.Logf("%s on: %q status %q", eng, got, a.status)
		if len(got) != 2 {
			t.Fatalf("%s on: want 2 launches, got %q", eng, got)
		}
		for _, g := range got {
			mac := runtime.GOOS != "windows"
			if (mac && eng == EngineWine) != strings.Contains(g, "--add-window") || !strings.Contains(g, want[eng]) {
				t.Errorf("%s: unexpected launch %q", eng, g)
			}
		}
		on.Store(false)
		os.WriteFile(log, nil, 0o644)
		a.startAnother()
		if l := lines(); len(l) != 0 {
			t.Fatalf("%s switched off again: launched %v", eng, l)
		}
		t.Logf("%s switched off again: status %q / %q", eng, a.status, a.detail)
	}
}
