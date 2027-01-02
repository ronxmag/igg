package main

// Put-back (launcher after 1.2.x): an in-place update that cannot replace a file (open in a running game, held by a virus
// scanner) puts every file it already changed back, so the player keeps a whole older client instead of a mix.
// Before the first change every old file is kept beside the update work (a hard link, or a copy on another volume), and
// undo.json is written last: it exists only while all old files are safe. If the launcher itself is stopped half way, the
// next start finds undo.json and puts the files back before anything else, also without internet.

import (
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"strconv"
)

// busyError: a game file could not be replaced. Whole = the client is complete again (all changed files are back).
type busyError struct {
	Path  string
	Err   error
	Whole bool
}

func (e *busyError) Error() string {
	s := "could not replace " + e.Path + ": " + e.Err.Error()
	if !e.Whole {
		s += " (some files are new and some old; the next update finishes them)"
	}
	return s
}
func (e *busyError) Unwrap() error { return e.Err }

type undoFile struct {
	Path string `json:"path"`
	Had  bool   `json:"had"` // the client had this file before the update
}

type undoJournal struct {
	Client  string     `json:"client"`
	Version int        `json:"version"`
	Files   []undoFile `json:"files"`
	dir     string
}

func undoDir(work string) string { return filepath.Join(work, "undo") }

func (j *undoJournal) kept(i int) string { return filepath.Join(j.dir, strconv.Itoa(i)) }

// keepOld saves the old version of every path. Nothing in the client changes.
func keepOld(work, client string, version int, paths []string) (*undoJournal, error) {
	j := &undoJournal{Client: client, Version: version, dir: undoDir(work)}
	if err := os.RemoveAll(j.dir); err != nil {
		return nil, err
	}
	if err := os.MkdirAll(j.dir, 0o755); err != nil {
		return nil, err
	}
	for i, p := range paths {
		target := filepath.Join(client, filepath.FromSlash(p))
		had, _ := isRegular(target)
		if had {
			if os.Link(target, j.kept(i)) != nil {
				if err := copyFile(target, j.kept(i)); err != nil {
					os.RemoveAll(j.dir)
					return nil, &busyError{Path: p, Err: err, Whole: true}
				}
			}
		}
		j.Files = append(j.Files, undoFile{p, had})
	}
	b, err := json.Marshal(j)
	if err == nil {
		tmp := filepath.Join(j.dir, "undo.json.tmp")
		if err = os.WriteFile(tmp, b, 0o644); err == nil {
			err = os.Rename(tmp, filepath.Join(j.dir, "undo.json"))
		}
	}
	if err != nil {
		os.RemoveAll(j.dir)
		return nil, err
	}
	return j, nil
}

// putBack restores the old files, last changed first (so lists go back before the pictures they name disappear).
// A file it cannot restore stays noted for the next start.
func (j *undoJournal) putBack() error {
	var failed []error
	for i := len(j.Files) - 1; i >= 0; i-- {
		f := j.Files[i]
		target := filepath.Join(j.Client, filepath.FromSlash(f.Path))
		if !f.Had {
			if err := os.Remove(target); err != nil && !os.IsNotExist(err) {
				failed = append(failed, err)
			}
			continue
		}
		old, err := os.Stat(j.kept(i))
		if err != nil {
			continue // already put back by an earlier try
		}
		if now, err := os.Stat(target); err == nil && (os.SameFile(old, now) || sameContent(j.kept(i), target, old, now)) {
			continue // never replaced (the held file itself, when it could only be kept as a copy)
		}
		if err := moveFile(j.kept(i), target); err != nil {
			failed = append(failed, err)
		}
	}
	if len(failed) > 0 {
		return errors.Join(failed...)
	}
	j.forget()
	return nil
}

func sameContent(a, b string, x, y os.FileInfo) bool {
	if x.Size() != y.Size() {
		return false
	}
	p, err1 := fileSHA256(a)
	q, err2 := fileSHA256(b)
	return err1 == nil && err2 == nil && p == q
}

// forget removes undo.json first: without it the kept files mean nothing.
func (j *undoJournal) forget() {
	if err := os.Remove(filepath.Join(j.dir, "undo.json")); err == nil || os.IsNotExist(err) {
		os.RemoveAll(j.dir)
	}
}

// moveFile renames, also over an existing file; on another volume it copies beside the target first.
func moveFile(from, target string) error {
	err := os.Rename(from, target)
	if err == nil {
		return nil
	}
	near := filepath.Join(filepath.Dir(target), ".gwupdate-"+strconv.Itoa(os.Getpid()))
	if e := copyFile(from, near); e != nil {
		os.Remove(near)
		return err
	}
	if e := os.Rename(near, target); e != nil {
		os.Remove(near)
		return e
	}
	os.Remove(from)
	return nil
}

// recoverClient undoes an update that was stopped half way (the launcher closed, the power went). true = the client is whole.
func (c *Config) recoverClient(client string) bool {
	dir := undoDir(filepath.Join(c.DataDir, "updates"))
	b, err := os.ReadFile(filepath.Join(dir, "undo.json"))
	if err != nil {
		return true
	}
	j := &undoJournal{}
	if json.Unmarshal(b, j) != nil || j.Client != client || InstalledRelease(client) == j.Version {
		j.dir = dir // another client, or the update had finished: nothing to undo
		j.forget()
		return true
	}
	for _, f := range j.Files {
		if SafeChannelPath(f.Path) != nil || noLinks(client, f.Path) != nil {
			c.logf("the note of a stopped update is damaged; leaving the files alone")
			return true
		}
	}
	j.dir = dir
	if err := j.putBack(); err != nil {
		c.logf("could not put all old files back: %v", err)
		return false
	}
	c.logf("an update was stopped half way; the older files are back (%d)", len(j.Files))
	return true
}

func (c *Config) failBusy(j *undoJournal, path string, err error) error {
	back := j.putBack()
	if back != nil {
		c.logf("could not put all old files back: %v", back)
	}
	return &busyError{Path: path, Err: fmt.Errorf("%w", err), Whole: back == nil}
}
