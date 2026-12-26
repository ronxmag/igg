package main

// SKILL-BAR GUARD (23 Dec 2026): a Skill.xml element the 2.51 client cannot read crashes it when the character enters the
// world, and a synced element reaches every computer at login. Two shapes crash (Native rig, client 1.5.34): no ritem
// attribute (GodsWar.exe+0x2ebf80) and a skillN / rskill id that is not a section of the client's Magic.ini (+0x265372).
// The same rule is in the player site (gwsignup.py skill_bar_repair) and Native (setsync.c skill_bar_repair);
// native/exe-port/tools/skill_ids.py --check keeps the three range lists equal to Magic.ini.

import (
	"bytes"
	"fmt"
	"os"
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
	{4820, 4829}, {4850, 4889}, {4901, 4904}, {5000, 5008}, {5100, 5141}, {5149, 5150}, {5160, 5165}, {5200, 5221},
	{5300, 5303}, {5400, 5417}, {5500, 5506}, {5510, 5554}, {5560, 5569}, {5600, 5613}, {5622, 5631}, {5960, 5963},
}

var skillSlotRE = regexp.MustCompile(` (skill[0-9]{1,3}|rskill)="(-?[0-9]{1,9})"`)

func skillKnown(v int) bool {
	for _, r := range skillRanges {
		if v >= r[0] && v <= r[1] {
			return true
		}
	}
	return false
}

// skillBarRepair: one <playerDBn .../> element -> the same bytes when the client can read it, else a repaired copy
// (ritem="-1" added, unknown skill ids emptied to -1), and the number of changes.
func skillBarRepair(elem []byte) ([]byte, int) {
	n := 0
	out := skillSlotRE.ReplaceAllFunc(elem, func(m []byte) []byte {
		sm := skillSlotRE.FindSubmatch(m)
		v, err := strconv.Atoi(string(sm[2]))
		if err != nil || v == -1 || skillKnown(v) {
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
	last, n := 0, 0
	for _, e := range syncElements(x) {
		fixed, k := skillBarRepair(x[e.a:e.b])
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
