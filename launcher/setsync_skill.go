package main

// SKILL-BAR GUARD (23 Dec 2026): a Skill.xml element the 2.51 client cannot read crashes it when the character enters the
// world, and a synced element reaches every computer at login. Two shapes crash (Native rig, client 1.5.34): no ritem
// attribute (GodsWar.exe+0x2ebf80) and a skillN / rskill id that is not a section of the client's Magic.ini (+0x265372).
// The same rule is in the player site (gwsignup.py skill_bar_repair) and Native (setsync.c skill_bar_repair).
// From 1.2.5 the ids are those of the Magic.ini in the play folder, read at every repair: the client that is installed now
// decides, also after an update or a way back. The list below is only used when that file cannot be read;
// native/exe-port/tools/skill_ids.py --check keeps it and the other two equal to the newest Magic.ini.

import (
	"bytes"
	"fmt"
	"os"
	"path/filepath"
	"regexp"
	"strconv"
	"time"
)

var skillRanges = [][2]int{
	{0, 104}, {250, 364}, {500, 609}, {750, 874}, {2000, 2095}, {2100, 2194}, {2200, 2289}, {2300, 2372}, {2400, 2471},
	{2500, 2571}, {2600, 2671}, {2700, 2771}, {2780, 2783}, {2800, 2886}, {2900, 2998}, {3000, 3005}, {3025, 3039},
	{3050, 3050}, {3060, 3065}, {3100, 3112}, {3120, 3132}, {4500, 4502}, {4510, 4511}, {4520, 4521}, {4530, 4531},
	{4600, 4603}, {4610, 4617}, {4620, 4633}, {4640, 4646}, {4650, 4650}, {4660, 4660}, {4670, 4670}, {4680, 4680},
	{4690, 4690}, {4695, 4695}, {4700, 4700}, {4710, 4710}, {4720, 4721}, {4730, 4735}, {4740, 4765}, {4798, 4813},
	{4820, 4829}, {4850, 4889}, {4901, 4904}, {4910, 4915}, {5000, 5008}, {5100, 5141}, {5149, 5150}, {5160, 5165}, {5200, 5221},
	{5300, 5303}, {5400, 5417}, {5500, 5506}, {5510, 5554}, {5560, 5569}, {5600, 5613}, {5622, 5631}, {5960, 5963},
}

var skillSlotRE = regexp.MustCompile(` (skill[0-9]{1,3}|rskill)="(-?[0-9]{1,9})"`)

// skillFileMin: a Magic.ini with fewer sections (or without [0]) is a broken or half-written file, not a client's.
// The smallest client this launcher ever served has 1,688.
const skillFileMin = 1000

var skillSectionRE = regexp.MustCompile(`(?m)^\[([0-9]{1,6})\]`)

// magicIDs: the section numbers of a Magic.ini (UTF-16 with a byte order mark, or plain bytes); nil = not usable.
func magicIDs(raw []byte) map[int]bool {
	if len(raw) >= 2 && (raw[0] == 0xff && raw[1] == 0xfe || raw[0] == 0xfe && raw[1] == 0xff) {
		if len(raw)%2 != 0 {
			return nil
		}
		lo, hi := 0, 1
		if raw[0] == 0xfe {
			lo, hi = 1, 0
		}
		t := make([]byte, 0, len(raw)/2)
		for i := 2; i+1 < len(raw); i += 2 { // only digits, brackets and line ends matter
			if raw[i+hi] == 0 && raw[i+lo] < 0x80 {
				t = append(t, raw[i+lo])
			} else {
				t = append(t, '?')
			}
		}
		raw = t
	}
	ids := map[int]bool{}
	for _, m := range skillSectionRE.FindAllSubmatch(raw, -1) {
		v, _ := strconv.Atoi(string(m[1]))
		ids[v] = true
	}
	if len(ids) < skillFileMin || !ids[0] {
		return nil
	}
	return ids
}

// skillKnown: the ids the client in the play folder knows, read now; the built-in list when its Magic.ini is not usable.
func (s *Syncer) skillKnown() func(int) bool {
	raw, err := os.ReadFile(filepath.Join(s.Dir, "Localization", "en_us", "Settings", "Sys", "Magic.ini"))
	if err == nil {
		if ids := magicIDs(raw); ids != nil {
			return func(v int) bool { return ids[v] }
		}
	}
	return skillInList
}

func skillInList(v int) bool {
	for _, r := range skillRanges {
		if v >= r[0] && v <= r[1] {
			return true
		}
	}
	return false
}

// skillBarRepair: one <playerDBn .../> element -> the same bytes when the client can read it, else a repaired copy
// (ritem="-1" added, unknown skill ids emptied to -1), and the number of changes.
func skillBarRepair(elem []byte, known func(int) bool) ([]byte, int) {
	n := 0
	out := skillSlotRE.ReplaceAllFunc(elem, func(m []byte) []byte {
		sm := skillSlotRE.FindSubmatch(m)
		v, err := strconv.Atoi(string(sm[2]))
		if err != nil || v == -1 || known(v) {
			return m
		}
		n++
		return []byte(fmt.Sprintf(` %s="-1"`, sm[1]))
	})
	if !bytes.Contains(out, []byte(` ritem="`)) && bytes.HasSuffix(out, []byte("/>")) {
		out = append(bytes.TrimRight(append([]byte{}, out[:len(out)-2]...), " "), []byte(` ritem="-1" />`)...)
		n++
	}
	if n == 0 {
		return elem, 0
	}
	return out, n
}

// RepairSkillFile: before the game starts, repair every element of the local Skill.xml the client could not read (a
// hand edit, an older copy); the file as it was is kept beside it as Skill.xml.unreadable-<time>. Returns the changes.
func (s *Syncer) RepairSkillFile() int {
	p := s.filePath("Skill.xml")
	x, err := os.ReadFile(p)
	if err != nil || len(x) == 0 {
		return 0
	}
	var b bytes.Buffer
	last, n, known := 0, 0, s.skillKnown()
	for _, e := range syncElements(x) {
		fixed, k := skillBarRepair(x[e.a:e.b], known)
		if k == 0 {
			continue
		}
		b.Write(x[last:e.a])
		b.Write(fixed)
		last = e.b
		n += k
	}
	if n == 0 {
		return 0
	}
	b.Write(x[last:])
	bak := p + ".unreadable-" + time.Now().Format("20060102-150405")
	if os.WriteFile(bak, x, 0o600) != nil || os.WriteFile(p+".tmp", b.Bytes(), 0o644) != nil || os.Rename(p+".tmp", p) != nil {
		s.logf("SYNC: Skill.xml has %d unreadable entries but could not be repaired", n)
		return 0
	}
	s.logf("SYNC: repaired %d unreadable skill-bar entries in Skill.xml (old copy kept: %s)", n, bak)
	return n
}
