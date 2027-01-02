package main

import (
	"bytes"
	"fmt"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"unicode/utf16"
)

// SKILL-BAR GUARD: the same cases as signup/test/skill_bar_guard_test.py and the Native self-test (setsync.c).
func TestSkillBarRepair(t *testing.T) {
	real := `<playerDB15 edition="1002" skill1="0" item1="-1" skill2="-1" item2="-1" skill9="3062" item9="-1" rskill="0" ritem="-1" />`
	for i, c := range []struct {
		in, want string
		n        int
	}{
		{real, real, 0},
		{`<playerDB15 edition="1002" skill1="500" item1="-1" />`, `<playerDB15 edition="1002" skill1="500" item1="-1" ritem="-1" />`, 1},
		{strings.Replace(real, `skill9="3062"`, `skill9="401"`, 1), strings.Replace(real, `skill9="3062"`, `skill9="-1"`, 1), 1},
		{strings.Replace(real, `rskill="0"`, `rskill="99999"`, 1), strings.Replace(real, `rskill="0"`, `rskill="-1"`, 1), 1},
		{strings.Replace(real, `item1="-1"`, `item1="999999"`, 1), strings.Replace(real, `item1="-1"`, `item1="999999"`, 1), 0},
		{`<playerDB15 skill21="5963" ritem="7" />`, `<playerDB15 skill21="5963" ritem="7" />`, 0},
		{`<playerDB15 skill3="-1" skill4="5964"/>`, `<playerDB15 skill3="-1" skill4="-1" ritem="-1" />`, 2},
	} {
		got, n := skillBarRepair([]byte(c.in), skillInList)
		if string(got) != c.want || n != c.n {
			t.Errorf("case %d: got %q (%d), want %q (%d)", i, got, n, c.want, c.n)
		}
	}
}

func TestRepairSkillFile(t *testing.T) {
	dir := t.TempDir()
	s := NewSyncer(dir, dir, func(string, ...any) {})
	p := s.filePath("Skill.xml")
	os.MkdirAll(filepath.Dir(p), 0o755)
	good := "<?xml version=\"1.0\" encoding=\"UTF-8\" ?>\r\n<SkillConfig>\r\n    <playerDB15 edition=\"1002\" skill1=\"3062\" item1=\"-1\" rskill=\"0\" ritem=\"-1\" />\r\n"
	bad := "    <playerDB16 edition=\"1002\" skill1=\"401\" item1=\"-1\" />\r\n</SkillConfig>\r\n"
	os.WriteFile(p, []byte(good+"</SkillConfig>\r\n"), 0o644)
	if s.RepairSkillFile() != 0 {
		t.Fatal("a readable file must not be touched")
	}
	if b, _ := os.ReadFile(p); string(b) != good+"</SkillConfig>\r\n" {
		t.Fatal("a readable file must stay byte-identical")
	}
	os.WriteFile(p, []byte(good+bad), 0o644)
	if n := s.RepairSkillFile(); n != 2 {
		t.Fatalf("changes %d, want 2", n)
	}
	b, _ := os.ReadFile(p)
	want := good + "    <playerDB16 edition=\"1002\" skill1=\"-1\" item1=\"-1\" ritem=\"-1\" />\r\n</SkillConfig>\r\n"
	if string(b) != want {
		t.Fatalf("repaired file:\n%s", b)
	}
	if m, _ := filepath.Glob(p + ".unreadable-*"); len(m) != 1 {
		t.Fatal("the old copy must be kept")
	}
}

// utf16File: text as the client's ini files are stored (little endian with a byte order mark).
func utf16File(t string) []byte {
	b := []byte{0xff, 0xfe}
	for _, u := range utf16.Encode([]rune(t)) {
		b = append(b, byte(u), byte(u>>8))
	}
	return b
}

func magicText(skip func(int) bool) string {
	var b bytes.Buffer
	for _, r := range skillRanges {
		for v := r[0]; v <= r[1]; v++ {
			if !skip(v) {
				fmt.Fprintf(&b, "[%d]\r\nName=Zähler [7777]\r\n\r\n", v)
			}
		}
	}
	return b.String()
}

// The client that is installed decides: one without the six late elixirs gets their slots emptied, one with a new id the
// built-in list has never heard of keeps it, and a Magic.ini that cannot be used leaves the built-in list in charge.
func TestSkillIDsOfTheInstalledClient(t *testing.T) {
	elixir := func(v int) bool { return v >= 4910 && v <= 4915 }
	none := func(int) bool { return false }
	old, now := magicText(elixir), magicText(none)
	bar := "<SkillConfig>\r\n    <playerDB15 edition=\"1002\" skill1=\"%d\" item1=\"12324\" rskill=\"0\" ritem=\"-1\" />\r\n</SkillConfig>\r\n"
	swapped := utf16File(old)
	for i := 0; i+1 < len(swapped); i += 2 {
		swapped[i], swapped[i+1] = swapped[i+1], swapped[i]
	}
	for _, c := range []struct {
		name  string
		magic []byte
		id    int
		kept  bool
	}{
		{"1.5.45, elixir", utf16File(old), 4912, false},
		{"1.5.45, original skill", utf16File(old), 4856, true},
		{"1.5.47, elixir", utf16File(now), 4912, true},
		{"a later client's new skill", utf16File(now + "[880]\r\nName=x\r\n"), 880, true},
		{"big endian", swapped, 4912, false},
		{"number in a name is no section", utf16File(now), 7777, false},
		{"no file: built-in list", nil, 4912, true},
		{"no file: unknown id", nil, 880, false},
		{"cut off early: built-in list", utf16File(old)[:4000], 4912, true},
		{"cut inside a letter: built-in list", utf16File(old)[:len(utf16File(old))-1], 4912, true},
		{"empty: built-in list", []byte{}, 4912, true},
	} {
		dir := t.TempDir()
		s := NewSyncer(dir, dir, nil)
		m := filepath.Join(dir, "Localization", "en_us", "Settings", "Sys", "Magic.ini")
		os.MkdirAll(filepath.Dir(m), 0o755)
		os.MkdirAll(filepath.Dir(s.filePath("Skill.xml")), 0o755)
		if c.magic != nil {
			os.WriteFile(m, c.magic, 0o644)
		}
		text := fmt.Sprintf(bar, c.id)
		os.WriteFile(s.filePath("Skill.xml"), []byte(text), 0o644)
		n := s.RepairSkillFile()
		b, _ := os.ReadFile(s.filePath("Skill.xml"))
		if (n == 0) != c.kept || (string(b) == text) != c.kept {
			t.Errorf("%s: %d changes, file:\n%s", c.name, n, b)
		}
		// the same for an element that comes from the site
		e := strings.TrimSpace(strings.Split(text, "\r\n")[1])
		s.putElement("Skill.xml", "SkillConfig", []byte(strings.Replace(e, "playerDB15", "playerDB16", 1)))
		b, _ = os.ReadFile(s.filePath("Skill.xml"))
		if strings.Contains(string(b), fmt.Sprintf(`playerDB16 edition="1002" skill1="%d"`, c.id)) != c.kept {
			t.Errorf("%s: pulled element:\n%s", c.name, b)
		}
	}
}

// The repair does not hang on the sync: a play folder with the sync switched off is repaired too.
func TestSkillRepairWithSyncOff(t *testing.T) {
	dir, data := t.TempDir(), t.TempDir()
	s := NewSyncer(dir, data, nil)
	os.MkdirAll(filepath.Dir(s.filePath("Skill.xml")), 0o755)
	bad := []byte("<SkillConfig>\r\n    <playerDB15 skill1=\"99999\" ritem=\"-1\" />\r\n</SkillConfig>\r\n")
	t.Setenv("GW_SYNC", "0")
	for name, run := range map[string]func(){
		"relay":    func() { runSettingsRelay([]string{"--dir", dir, "--data", data}) },
		"launcher": func() { ensureSettingsRelay(data, dir) },
	} {
		os.WriteFile(s.filePath("Skill.xml"), bad, 0o644)
		run()
		if b, _ := os.ReadFile(s.filePath("Skill.xml")); !strings.Contains(string(b), `skill1="-1"`) {
			t.Errorf("%s: not repaired:\n%s", name, b)
		}
	}
}
