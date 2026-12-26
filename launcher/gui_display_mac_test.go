//go:build !windows

package main

import "testing"

func TestFitSize(t *testing.T) {
	old := screenPoints
	defer func() { screenPoints = old }()
	screenPoints = func() (int, int) { return 1440, 812 }
	a := newGUIApp(&Config{DataDir: t.TempDir(), Platform: "mac", Version: Version, Engine: EngineWine})
	if a.fitSize("1600x1200") != "1024x768" || a.fitSize("full") != "full" || a.fitSize("800x600") != "800x600" {
		t.Fatal("mac fit")
	}
	b := newGUIApp(&Config{DataDir: t.TempDir(), Platform: "mac", Version: Version, Engine: EngineNative})
	wide := false
	for _, d := range b.windowSizes() {
		if d.ID == "800x600" {
			t.Fatal("Native offers 800x600")
		}
		if w, h, _ := sizeWH(d.ID); w*3 != h*4 {
			wide = true
		}
	}
	if !wide { // 1.2.4: Native 0.8.4+ draws any shape
		t.Fatal("Native offers only 4:3 sizes")
	}
}
