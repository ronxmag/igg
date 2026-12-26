package main

import (
	"os"
	"path/filepath"
	"strings"
	"testing"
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
		got, n := skillBarRepair([]byte(c.in))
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
