//go:build !windows

package main

// The VC80 runtime is a Windows matter (runtime_windows.go); Wine carries its own.
func ensureRuntime(c *Config, force bool) {}

// screenPoints (Mac, set by gui_window_darwin.go when built with cgo) is the main screen's usable size in points: the
// Wine app draws one game pixel per point, so it is the room a game window has.
var screenPoints func() (int, int)

// gameScreenSize is the screen the game's window has to fit in (0, 0 = unknown).
func gameScreenSize() (int, int) {
	if screenPoints != nil {
		return screenPoints()
	}
	return 0, 0
}
