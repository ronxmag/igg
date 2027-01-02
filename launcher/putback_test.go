package main

import (
	"errors"
	"os"
	"path/filepath"
	"testing"
)

func busyRig(t *testing.T) (*rig, string) {
	r := newRig(t, "windows", "1.0.1", clientFiles("windows"))
	cf := r.manifest.Client["windows"]
	cf.Release = 2
	r.manifest.Client["windows"] = cf
	root := r.installed(t, "1.0.0", 1, base1())
	os.WriteFile(filepath.Join(root, "Text/z.dat"), []byte("old z"), 0o644)
	r.chanRelease(2, 1, map[string]string{"Text/a.dat": "new a", "Map/new.dat": "fresh", "Text/z.dat": "new z"},
		map[string]*string{"Text/a.dat": strp("old a"), "Text/z.dat": strp("old z"), "Text/gone.dat": strp("bye")}, []string{"Text/gone.dat"}, false)
	return r, root
}

func isOld(t *testing.T, root string) {
	t.Helper()
	for p, want := range map[string]string{"Text/a.dat": "old a", "Text/z.dat": "old z", "Text/gone.dat": "bye", "Map/new.dat": "<missing>"} {
		if got := readF(t, root, p); got != want {
			t.Fatalf("%s = %q, want %q", p, got, want)
		}
	}
	if InstalledRelease(root) != 1 {
		t.Fatalf("release %d", InstalledRelease(root))
	}
}

func isNew(t *testing.T, r *rig, root string) {
	t.Helper()
	if readF(t, root, "Text/a.dat") != "new a" || readF(t, root, "Text/z.dat") != "new z" || readF(t, root, "Map/new.dat") != "fresh" || readF(t, root, "Text/gone.dat") != "<missing>" || InstalledRelease(root) != 2 {
		t.Fatal("not the new client")
	}
	if _, err := os.Stat(undoDir(filepath.Join(r.cfg.DataDir, "updates"))); !os.IsNotExist(err) {
		t.Fatal("kept files left behind")
	}
}

// Whichever file is held, the client is whole and old afterwards, the error asks to close the game, and the next try works.
func TestHeldFilePutsAllBack(t *testing.T) {
	for _, p := range []string{"Text/a.dat", "Text/z.dat", "Text/gone.dat"} {
		t.Run(p, func(t *testing.T) {
			r, root := busyRig(t)
			free := holdFlag(t, filepath.Join(root, p))
			_, err := Update(r.cfg)
			free()
			var busy *busyError
			if !errors.As(err, &busy) || !busy.Whole {
				t.Fatalf("want a whole busyError, got %v", err)
			}
			isOld(t, root)
			r.files["/c.zip"] = nil // the full zip must not be needed
			if got, err := Update(r.cfg); err != nil || got != root {
				t.Fatalf("second try: %v %v", got, err)
			}
			isNew(t, r, root)
		})
	}
}

// Held twice in one launcher: the second press takes the full zip, so a file that can never be replaced does not block updates.
func TestHeldTwiceTakesFullZip(t *testing.T) {
	r, root := busyRig(t)
	free := holdFlag(t, filepath.Join(root, "Text/z.dat"))
	Update(r.cfg)
	_, err := r.cfg.PatchClient(root, 1, 2)
	free()
	if err == nil || !r.cfg.busyBefore {
		t.Fatal("expected the second try to stop as well")
	}
	r.cfg.ChannelURL = r.srv.URL + "/none/"
	got, err := Update(r.cfg)
	if err != nil || got == root {
		t.Fatalf("want the full zip: %v %v", got, err)
	}
}

// The launcher itself is stopped after some files: the next start undoes it first, also when there is no internet.
func TestStoppedLauncherIsUndoneOffline(t *testing.T) {
	r, root := busyRig(t)
	work := filepath.Join(r.cfg.DataDir, "updates")
	if _, err := keepOld(work, root, 2, []string{"Map/new.dat", "Text/a.dat", "Text/z.dat", "Text/gone.dat"}); err != nil {
		t.Fatal(err)
	}
	put := func(p, s string) { // as the updater does: a new file renamed over the old one
		os.MkdirAll(filepath.Dir(filepath.Join(root, p)), 0o755)
		os.WriteFile(filepath.Join(work, "x"), []byte(s), 0o644)
		if err := moveFile(filepath.Join(work, "x"), filepath.Join(root, p)); err != nil {
			t.Fatal(err)
		}
	}
	put("Map/new.dat", "fresh")
	put("Text/a.dat", "new a")
	url := r.cfg.ManifestURL
	r.cfg.ManifestURL = r.srv.URL + "/nothing"
	if _, err := Update(r.cfg); err == nil {
		t.Fatal("expected offline")
	}
	isOld(t, root)
	r.cfg.ManifestURL = url
	if _, err := Update(r.cfg); err != nil {
		t.Fatal(err)
	}
	isNew(t, r, root)
}

// Stopped after the release number was written: the update counts, nothing is undone.
func TestFinishedUpdateIsNotUndone(t *testing.T) {
	r, root := busyRig(t)
	work := filepath.Join(r.cfg.DataDir, "updates")
	keepOld(work, root, 2, []string{"Text/a.dat"})
	os.Remove(filepath.Join(root, "Text/a.dat"))
	os.WriteFile(filepath.Join(root, "Text/a.dat"), []byte("new a"), 0o644)
	writeRelease(root, 2)
	if !r.cfg.recoverClient(root) || readF(t, root, "Text/a.dat") != "new a" {
		t.Fatal("a finished update was undone")
	}
}
