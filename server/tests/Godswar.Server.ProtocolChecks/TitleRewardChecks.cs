using Godswar.Server.Application.Rates;
using Godswar.Server.Application.Titles;

namespace Godswar.Server.ProtocolChecks;

// TITLE-REWARDS W65: the Title Expert's Title Rewards tables (PROPOSAL.md section 3/4), the earned-in-play
// eligibility SQL, the weekly ranking key and the off-by-default switch.
internal static class TitleRewardChecks
{
    public const string CheckName = "Title rewards follow the approved tables, pay only in-play titles and are off by default";

    public static Task RunAsync()
    {
        ServerRates.ResetToDefaults();
        Check.Equal(0m, ServerRatesSnapshot.Default.Get(ServerRateKeys.TitleRewardsEnabled), "npc.title_rewards seeded 0");
        Check.True(!TitleRewardPolicy.IsEnabled(), "title rewards off with default rates");
        Check.Equal(600, TitleRewardPolicy.NotReleasedLine, "off/Exchange answer is the client's 600 line");
        Check.True(!TitleRewardPolicy.IsTypeButton(6), "button 6 Title Exchange is not a paying type");

        TitleRewardPolicy.Reward R(uint id) => TitleRewardPolicy.Find(id)!.Reward;
        // 3.1 Leveling, every class.
        foreach (var b in new uint[] { 1000, 1100, 1200, 1300 })
        {
            Check.True(R(b) is { BindingGold: 500 } r0 && r0.Items.SequenceEqual([4401, 4420]), $"{b}: 500 B-Gold + Delicate Iron Box + key");
            Check.True(R(b + 1) is { BindingGold: 1000 } r1 && r1.Items.SequenceEqual([4402, 4420]), $"{b + 1}: 1,000 + Classic Iron Box + key");
            Check.True(R(b + 2) is { BindingGold: 1500 } r2 && r2.Items.SequenceEqual([4407, 4421]), $"{b + 2}: 1,500 + Classic Minoan Chest + key");
            Check.True(R(b + 3) is { BindingGold: 2000 } r3 && r3.Items.SequenceEqual([4408, 4421]), $"{b + 3}: 2,000 + Rare Minoan Chest + key");
            Check.Equal(5000, Enumerable.Range(0, 4).Sum(i => R(b + (uint)i).BindingGold), $"{b}: lifetime 5,000 B-Gold");
        }

        // 3.2 Quest.
        foreach (var (id, gold) in new (uint, int)[] { (2002, 300), (2502, 300), (2003, 500), (2503, 500), (2004, 700), (2504, 700), (2005, 800), (2505, 800) })
        {
            Check.True(R(id) is { BindingGold: var g, Items.Count: 0 } && g == gold, $"quest {id}: {gold} B-Gold");
        }

        Check.True(R(2506) is { BindingGold: 1000 } v && v.Items.SequenceEqual([4403, 4420]), "2506 Greek Vanguard: 1,000 + Rare Iron Box + key");
        foreach (var id in new uint[] { 2000, 2001, 2500, 2501 })
        {
            Check.True(TitleRewardPolicy.Find(id) is null, $"{id} is not quest-earned: pays nothing");
        }

        // 3.3 Attribute: tiers 1-2 100, 3-4 200, 5-6 300, 7-8 400; 3016 + 6 per button.
        Check.Equal(100, R(3000).HardPoints, "3000 HP tier 1: 100");
        Check.Equal(100, R(3015).HardPoints, "3015 Absorb tier 2: 100");
        Check.Equal(200, R(3016).HardPoints, "3016 HP tier 3: 200");
        Check.Equal(200, R(3017).HardPoints, "3017 HP tier 4: 200");
        Check.Equal(300, R(3018).HardPoints, "3018 HP tier 5: 300");
        Check.Equal(400, R(3021).HardPoints, "3021 HP tier 8: 400");
        Check.Equal(200, R(3022).HardPoints, "3022 ATK tier 3: 200");
        Check.Equal(400, R(3063).HardPoints, "3063 Absorb tier 8: 400");
        // A full class: 7 full ladders (2,000 each) + tiers 1-2 of the other attack ladder (200) = 14,200.
        var warrior = Enumerable.Range(1, 8).SelectMany(button => TitleExpertPolicy.AttributeTiersFor(0, button)!)
            .Sum(tier => R(tier.TitleId).HardPoints);
        Check.Equal(14_200, warrior, "warrior lifetime attribute Hard Points 14,200");

        // 3.4 Ranking (weekly) and 3.5 Event.
        foreach (var id in new uint[] { 5005, 5007, 5015, 5016, 5112 })
        {
            Check.True(R(id) is { HardPoints: 1000 } r && r.Items.SequenceEqual([4408, 4421]) && TitleRewardPolicy.Find(id)!.Weekly,
                $"{id}: 1,000 Hard Points + Rare Minoan Chest + key, weekly");
        }

        foreach (var id in new uint[] { 5006, 5008 })
        {
            Check.True(R(id) is { HardPoints: 500 } r && r.Items.SequenceEqual([4407, 4421]), $"{id}: 500 + Classic Minoan Chest + key");
        }

        Check.True(R(5123) is { HardPoints: 500, Items.Count: 0 }, "5123 Troy: 500 Hard Points");
        foreach (var (id, points) in new (uint, int)[] { (5011, 300), (5010, 500), (5009, 800), (5154, 1000), (5153, 1200), (5152, 1500), (5013, 500), (5014, 1000) })
        {
            Check.Equal(points, R(id).HardPoints, $"event {id}: {points} Hard Points");
        }

        foreach (var (id, medals) in new (uint, int)[] { (5114, 100), (5115, 150), (5116, 200), (5117, 250), (5118, 400) })
        {
            Check.Equal(medals, R(id).Medals, $"Wonderland {id}: {medals} Medals");
        }

        Check.True(R(5111) is { HardPoints: 500 } sc && sc.Items.SequenceEqual([4403, 4420]) && !TitleRewardPolicy.Find(5111)!.Weekly,
            "5111 Skull Crusher: 500 + Rare Iron Box + key, once");
        Check.Equal(7300, TitleRewardPolicy.All.Where(e => e.Type == TitleRewardPolicy.RewardType.Event).Sum(e => e.Reward.HardPoints), "event lifetime 7,300 Hard Points");
        Check.Equal(1100, TitleRewardPolicy.All.Sum(e => e.Reward.Medals), "event lifetime 1,100 Medals");

        // Excluded: marriage, GM, VIP, Goddess, item/gift/login titles, Marathon, Vanguard Guild.
        foreach (var id in new uint[] { 1401, 1402, 5012, 5017, 5119, 5122, 6000, 5113, 5124, 5129, 5132, 5150, 5151, 5000, 5001, 5004 })
        {
            Check.True(TitleRewardPolicy.Find(id) is null, $"{id} pays nothing");
        }

        // Every reward item exists in the name table and is paid once (quantity 1, never near 99).
        Check.True(TitleRewardPolicy.All.SelectMany(e => e.Reward.Items).All(TitleRewardPolicy.ItemNames.ContainsKey), "every item is a known box or key");
        Check.True(TitleRewardPolicy.All.All(e => e.Reward.Items.Count <= 2), "at most one box and one key per title");

        // Award keys: once, or the ISO week (UTC) of the win.
        Check.Equal("once", TitleRewardPolicy.AwardKey(1000, DateTimeOffset.Parse("2026-12-06T23:59:00Z")), "leveling key is once");
        Check.Equal("w2026-49", TitleRewardPolicy.AwardKey(5005, DateTimeOffset.Parse("2026-12-06T23:59:00Z")), "Sunday 6 Dec 2026 is ISO week 49");
        Check.Equal("w2026-50", TitleRewardPolicy.AwardKey(5005, DateTimeOffset.Parse("2026-12-07T00:00:00Z")), "Monday 7 Dec is week 50");
        Check.Equal("w2026-53", TitleRewardPolicy.AwardKey(5123, DateTimeOffset.Parse("2027-01-01T12:00:00Z")), "1 Jan 2027 is ISO 2026-W53");

        // The eligibility SQL: only this source's paying ids, the weekly CASE only where needed, no conflict overwrite.
        var pindus = TitleRewardPolicy.EligibilityInsertSql("granted", TitleRewardPolicy.SourcePindus);
        Check.True(pindus.Contains("ANY('{5005,5006,5007,5008}'::integer[])") && pindus.Contains("IYYY-IW") &&
            pindus.Contains("AT TIME ZONE 'UTC'") && pindus.Contains("DO NOTHING") && pindus.Contains("'battlefield-pindus'"),
            "Pindus eligibility: 5005-5008, weekly UTC key, never overwrites");
        var expert = TitleRewardPolicy.EligibilityInsertSql("granted", TitleRewardPolicy.SourceTitleExpert, "granted.title_id = ANY(@eligible)");
        Check.True(!expert.Contains("IYYY") && expert.Contains("'once'") && expert.Contains("@eligible") && expert.Contains("1000,1001"),
            "Title Expert eligibility: once, leveling + attribute ids, only the ids earned now");
        var lelantine = TitleRewardPolicy.EligibilityInsertSql("granted", TitleRewardPolicy.SourceLelantine);
        Check.True(lelantine.Contains("ANY('{5112}'::integer[])") && lelantine.Contains("ANY('{5111,5112}'::integer[])"),
            "Lelantine: 5112 weekly, 5111 once");
        Check.True(TitleRewardPolicy.TitleIdsFromSource("gwadmin-web").Length == 0 && TitleRewardPolicy.TitleIdsFromSource("item").Length == 0,
            "editor and item grants have no paying title");

        // Quest titles need their quest handed in.
        Check.True(TitleRewardPolicy.QuestStillDone(2502, [118u]) && !TitleRewardPolicy.QuestStillDone(2502, [1118u]) &&
            TitleRewardPolicy.QuestStillDone(2506, [1376u]) && TitleRewardPolicy.QuestStillDone(1000, []),
            "quest title needs its quest (2506 from either faction's quest)");

        Check.Equal("Title reward: 1,500 B-Gold, Classic Minoan Chest, Minoans Key.",
            TitleRewardPolicy.GameLogLine(R(1002)), "game-log line");
        Check.Equal("Title reward: 1,200 Hard Points, Rare Minoan Chest, Minoans Key.",
            TitleRewardPolicy.GameLogLine(TitleRewardPolicy.Sum([R(5123), R(5112) with { HardPoints = 700 }])), "summed line");
        // The game-log frame takes at most 126 ASCII bytes: the biggest claim (every leveling title) is shortened.
        var allLeveling = TitleRewardPolicy.Sum(new uint[] { 1000, 1001, 1002, 1003 }.Select(R));
        var longLine = TitleRewardPolicy.GameLogLine(allLeveling);
        Check.True(longLine.Length <= TitleRewardPolicy.GameLogMaximumLength && longLine == "Title reward: 5,000 B-Gold, 4 boxes, 4 keys.",
            $"long claim line fits the frame: {longLine}");
        var everything = TitleRewardPolicy.Sum(TitleRewardPolicy.All.Select(e => e.Reward));
        Check.True(TitleRewardPolicy.GameLogLine(everything).Length <= TitleRewardPolicy.GameLogMaximumLength, "every reward at once still fits");
        ServerRates.ResetToDefaults();
        return Task.CompletedTask;
    }
}
