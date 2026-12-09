using System.Globalization;
using Godswar.Server.Application.Rates;

namespace Godswar.Server.Application.Titles;

/// <summary>
/// TITLE-REWARDS (W65, the admin console np2b o2 "Approve as proposed; only titles earned after the release pay"):
/// the Title Expert's "Title Rewards" page (NPC function 13, client script NpcFunDesaward.lua). Tables from
/// Development/title-rewards-2026-12-04/PROPOSAL.md section 3/4.
/// </summary>
/// <remarks>
/// <para>
/// Only titles earned in play from this release on pay. Every in-play grant path writes an eligibility row into
/// <c>public.character_title_reward_claims</c> in the same statement as the grant (a data-modifying CTE on the
/// grant's <c>RETURNING</c>, so only rows this grant really added or renewed). A claim pays only rows that exist
/// there and are not claimed yet. Titles held before the release, editor/GM grants, VIP, marriage, item, gift
/// pack and login-award titles never get a row, so they never pay, whatever their <c>granted_by</c> or
/// <c>granted_at</c> says.
/// </para>
/// <para>
/// The award key is <c>once</c> for types 1/2/3/5. For type 4 (ranking) it is the ISO week (UTC) of the win,
/// <c>wYYYY-WW</c>, so a re-win in the same week adds nothing and a re-win in a later week is a new reward.
/// </para>
/// </remarks>
internal static class TitleRewardPolicy
{
    public const int Function = TitleExpertPolicy.RewardFunction;
    public const int ClaimButton = 1000; // the page-2 button (client label NF_L0_DES508)

    public const int ErrorLine = 500;
    public const int AlreadyClaimedLine = 501; // DES513 "You have already claimed this title."
    public const int BagFullLine = 502; // DES514 "Your bag is full"
    public const int NothingToClaimLine = 503; // DES515 "Unable to claim any more."
    public const int ObtainedLine = 510; // DES516 "Obtained XX." (client text change: CLIENT-TEXT.md)
    public const int NotReleasedLine = TitleExpertPolicy.RewardNotReleasedLine; // 600 DES506
    public const int NoTitlesLine = 601; // DES507 "You don't have any titles of this type."

    public const int ExchangeButton = 6; // Title Exchange stays "not released"

    public const string Once = "once";

    // Grant sources (character_title_grants.granted_by, or the instance ownership tables).
    public const string SourceTitleExpert = "title-expert";
    public const string SourceQuest = "quest-title";
    public const string SourcePindus = "battlefield-pindus";
    public const string SourceNiMini = "battlefield-nimini";
    public const string SourceTroy = "troy";
    public const string SourceLelantine = "lelantine-farm";
    public const string SourceMedusa = "medusa";
    public const string SourceAtlantis = "atlantis";
    public const string SourceWonderland = "wonderland";

    public enum RewardType
    {
        Leveling = 1,
        Quest = 2,
        Attribute = 3,
        Ranking = 4,
        Event = 5
    }

    public const int DelicateIronBox = 4401;
    public const int ClassicIronBox = 4402;
    public const int RareIronBox = 4403;
    public const int ClassicMinoanChest = 4407;
    public const int RareMinoanChest = 4408;
    public const int IronBoxKey = 4420;
    public const int MinoansKey = 4421;

    public static readonly IReadOnlyDictionary<int, string> ItemNames = new Dictionary<int, string>
    {
        [DelicateIronBox] = "Delicate Iron Box",
        [ClassicIronBox] = "Classic Iron Box",
        [RareIronBox] = "Rare Iron Box",
        [ClassicMinoanChest] = "Classic Minoan Chest",
        [RareMinoanChest] = "Rare Minoan Chest",
        [IronBoxKey] = "Iron Box Key",
        [MinoansKey] = "Minoans Key"
    };

    /// <summary>What one title pays. Every item quantity is 1 (bound); currencies go to the balance.</summary>
    public sealed record Reward(int BindingGold, int HardPoints, int Medals, IReadOnlyList<int> Items)
    {
        public static Reward Gold(int bindingGold, params int[] items) => new(bindingGold, 0, 0, items);
        public static Reward Hard(int hardPoints, params int[] items) => new(0, hardPoints, 0, items);
        public static Reward Medal(int medals) => new(0, 0, medals, []);
    }

    /// <summary>One paying title: its page type, reward, the only source that earns it, and whether it is weekly.</summary>
    public sealed record Entry(uint TitleId, RewardType Type, Reward Reward, string Source, bool Weekly);

    private static readonly IReadOnlyDictionary<uint, Entry> Entries = BuildEntries();

    private static Dictionary<uint, Entry> BuildEntries()
    {
        var entries = new Dictionary<uint, Entry>();
        void Add(uint id, RewardType type, Reward reward, string source, bool weekly = false) =>
            entries.Add(id, new Entry(id, type, reward, source, weekly));

        // 3.1 Leveling: Lv40/60/80/100 of each class (x000..x003).
        foreach (var classBase in new uint[] { 1000, 1100, 1200, 1300 })
        {
            Add(classBase + 0, RewardType.Leveling, Reward.Gold(500, DelicateIronBox, IronBoxKey), SourceTitleExpert);
            Add(classBase + 1, RewardType.Leveling, Reward.Gold(1000, ClassicIronBox, IronBoxKey), SourceTitleExpert);
            Add(classBase + 2, RewardType.Leveling, Reward.Gold(1500, ClassicMinoanChest, MinoansKey), SourceTitleExpert);
            Add(classBase + 3, RewardType.Leveling, Reward.Gold(2000, RareMinoanChest, MinoansKey), SourceTitleExpert);
        }

        // 3.2 Quest: only the five earnable chain quests per faction (2000/2001/2500/2501 are not quest-earned).
        Add(2002, RewardType.Quest, Reward.Gold(300), SourceQuest);
        Add(2502, RewardType.Quest, Reward.Gold(300), SourceQuest);
        Add(2003, RewardType.Quest, Reward.Gold(500), SourceQuest);
        Add(2503, RewardType.Quest, Reward.Gold(500), SourceQuest);
        Add(2004, RewardType.Quest, Reward.Gold(700), SourceQuest);
        Add(2504, RewardType.Quest, Reward.Gold(700), SourceQuest);
        Add(2005, RewardType.Quest, Reward.Gold(800), SourceQuest);
        Add(2505, RewardType.Quest, Reward.Gold(800), SourceQuest);
        Add(2506, RewardType.Quest, Reward.Gold(1000, RareIronBox, IronBoxKey), SourceQuest);

        // 3.3 Attribute: tiers 1-2 (3000-3015) 100, tiers 3-8 (3016-3063) 200/200/300/300/400/400 Hard Points.
        for (uint id = 3000; id <= 3015; id++)
        {
            Add(id, RewardType.Attribute, Reward.Hard(100), SourceTitleExpert);
        }

        for (var id = TitleExpertPolicy.LadderFirstTitle; id <= TitleExpertPolicy.LadderLastTitle; id++)
        {
            Add(id, RewardType.Attribute, Reward.Hard(AttributeHardPoints(AttributeTier(id))), SourceTitleExpert);
        }

        // 3.4 Ranking: once per title per ISO week in which it was won.
        Add(5005, RewardType.Ranking, Reward.Hard(1000, RareMinoanChest, MinoansKey), SourcePindus, weekly: true);
        Add(5007, RewardType.Ranking, Reward.Hard(1000, RareMinoanChest, MinoansKey), SourcePindus, weekly: true);
        Add(5006, RewardType.Ranking, Reward.Hard(500, ClassicMinoanChest, MinoansKey), SourcePindus, weekly: true);
        Add(5008, RewardType.Ranking, Reward.Hard(500, ClassicMinoanChest, MinoansKey), SourcePindus, weekly: true);
        Add(5015, RewardType.Ranking, Reward.Hard(1000, RareMinoanChest, MinoansKey), SourceNiMini, weekly: true);
        Add(5016, RewardType.Ranking, Reward.Hard(1000, RareMinoanChest, MinoansKey), SourceNiMini, weekly: true);
        Add(5112, RewardType.Ranking, Reward.Hard(1000, RareMinoanChest, MinoansKey), SourceLelantine, weekly: true);
        Add(5123, RewardType.Ranking, Reward.Hard(500), SourceTroy, weekly: true);

        // 3.5 Event: once per title.
        Add(5011, RewardType.Event, Reward.Hard(300), SourceMedusa);
        Add(5010, RewardType.Event, Reward.Hard(500), SourceMedusa);
        Add(5009, RewardType.Event, Reward.Hard(800), SourceMedusa);
        Add(5154, RewardType.Event, Reward.Hard(1000), SourceMedusa);
        Add(5153, RewardType.Event, Reward.Hard(1200), SourceMedusa);
        Add(5152, RewardType.Event, Reward.Hard(1500), SourceMedusa);
        Add(5013, RewardType.Event, Reward.Hard(500), SourceAtlantis);
        Add(5014, RewardType.Event, Reward.Hard(1000), SourceAtlantis);
        Add(5114, RewardType.Event, Reward.Medal(100), SourceWonderland);
        Add(5115, RewardType.Event, Reward.Medal(150), SourceWonderland);
        Add(5116, RewardType.Event, Reward.Medal(200), SourceWonderland);
        Add(5117, RewardType.Event, Reward.Medal(250), SourceWonderland);
        Add(5118, RewardType.Event, Reward.Medal(400), SourceWonderland);
        Add(5111, RewardType.Event, Reward.Hard(500, RareIronBox, IronBoxKey), SourceLelantine);
        return entries;
    }

    /// <summary>Tier 1-8 of an attribute title (3000-3015 = tiers 1/2 alternating, 3016+ = 6 tiers per button).</summary>
    public static int AttributeTier(uint titleId) =>
        titleId <= 3015
            ? (int)(titleId - 3000) % 2 + 1
            : (int)(titleId - TitleExpertPolicy.LadderFirstTitle) % TitleExpertPolicy.LadderTiersPerAttribute + 3;

    public static int AttributeHardPoints(int tier) => tier switch
    {
        1 or 2 => 100,
        3 or 4 => 200,
        5 or 6 => 300,
        _ => 400
    };

    public static Entry? Find(uint titleId) => Entries.TryGetValue(titleId, out var entry) ? entry : null;

    public static IReadOnlyList<Entry> All => Entries.Values.OrderBy(static e => e.TitleId).ToArray();

    public static bool IsTypeButton(int button) => button is >= 1 and <= 5;

    /// <summary>The paying title ids of one page-1 type (1-5).</summary>
    public static int[] TitleIdsOfType(int button) =>
        Entries.Values.Where(e => (int)e.Type == button).Select(static e => (int)e.TitleId).OrderBy(static id => id).ToArray();

    /// <summary>Paying titles earned through <paramref name="source"/> (the eligibility filter of that grant path).</summary>
    public static int[] TitleIdsFromSource(string source) =>
        Entries.Values.Where(e => e.Source == source).Select(static e => (int)e.TitleId).OrderBy(static id => id).ToArray();

    public static int[] WeeklyTitleIds() =>
        Entries.Values.Where(static e => e.Weekly).Select(static e => (int)e.TitleId).OrderBy(static id => id).ToArray();

    /// <summary>The award key of a title earned at <paramref name="earnedAtUtc"/> (C# mirror of <see cref="AwardKeySql"/>).</summary>
    public static string AwardKey(uint titleId, DateTimeOffset earnedAtUtc)
    {
        if (Find(titleId) is not { Weekly: true })
        {
            return Once;
        }

        var day = earnedAtUtc.UtcDateTime;
        return $"w{ISOWeek.GetYear(day):D4}-{ISOWeek.GetWeekOfYear(day):D2}";
    }

    /// <summary>
    /// The eligibility insert that follows a grant: <paramref name="grantCte"/> is a CTE with <c>character_id</c>
    /// and <c>title_id</c> of the rows the grant just added or renewed. Only titles that pay when earned through
    /// <paramref name="source"/> get a row; a row already there (same week, or a once-title earned again after a
    /// removal) is kept as is. Title ids and the source are constants of this class, never player input.
    /// </summary>
    public static string EligibilityInsertSql(string grantCte, string source, string? extraFilter = null)
    {
        var paying = TitleIdsFromSource(source);
        if (paying.Length == 0)
        {
            throw new ArgumentException($"no paying title for source {source}", nameof(source));
        }

        var weekly = paying.Where(static id => Find((uint)id) is { Weekly: true }).ToArray();
        var payingArray = "'{" + string.Join(',', paying) + "}'::integer[]";
        var weeklyArray = "'{" + string.Join(',', weekly) + "}'::integer[]";
        var key = weekly.Length == 0
            ? $"'{Once}'"
            : $"CASE WHEN {grantCte}.title_id = ANY({weeklyArray}) THEN {AwardKeySql} ELSE '{Once}' END";
        var filter = extraFilter is null ? string.Empty : " AND " + extraFilter;
        return $"""
            INSERT INTO public.character_title_reward_claims (character_id, title_id, award_key, earned_by)
            SELECT DISTINCT {grantCte}.character_id, {grantCte}.title_id, {key}, '{source}'
            FROM {grantCte}
            WHERE {grantCte}.title_id = ANY({payingArray}){filter}
            ON CONFLICT (character_id, title_id, award_key) DO NOTHING
            """;
    }

    /// <summary>The SQL of a weekly award key: the ISO week (UTC) of the granting transaction.</summary>
    public const string AwardKeySql = "'w' || to_char(transaction_timestamp() AT TIME ZONE 'UTC', 'IYYY-IW')";

    /// <summary>Quest titles also need their quest handed in (guards against any stray 'quest-title' row).</summary>
    public static bool QuestStillDone(uint titleId, IEnumerable<uint> completedQuestIds) =>
        Find(titleId) is not { Type: RewardType.Quest } ||
        completedQuestIds.Any(quest => TitleExpertPolicy.QuestTitles.TryGetValue(quest, out var t) && t == titleId);

    /// <summary>Sum of several rewards (one click claims every unclaimed reward of the type).</summary>
    public static Reward Sum(IEnumerable<Reward> rewards)
    {
        int gold = 0, hard = 0, medals = 0;
        var items = new List<int>();
        foreach (var reward in rewards)
        {
            gold = checked(gold + reward.BindingGold);
            hard = checked(hard + reward.HardPoints);
            medals = checked(medals + reward.Medals);
            items.AddRange(reward.Items);
        }

        return new Reward(gold, hard, medals, items);
    }

    /// <summary>The one game-log line of a claim, e.g. "Title reward: 1,500 B-Gold, Classic Minoan Chest, Minoans Key."</summary>
    public static string GameLogLine(Reward total)
    {
        var parts = new List<string>();
        if (total.BindingGold > 0) parts.Add($"{total.BindingGold.ToString("N0", CultureInfo.InvariantCulture)} B-Gold");
        if (total.HardPoints > 0) parts.Add($"{total.HardPoints.ToString("N0", CultureInfo.InvariantCulture)} Hard Points");
        if (total.Medals > 0) parts.Add($"{total.Medals.ToString("N0", CultureInfo.InvariantCulture)} Medals");
        foreach (var group in total.Items.GroupBy(static id => id))
        {
            var name = ItemNames.TryGetValue(group.Key, out var known) ? known : $"item {group.Key}";
            parts.Add(group.Count() == 1 ? name : $"{group.Count()} x {name}");
        }

        var line = parts.Count == 0 ? "Title reward: nothing to pay." : $"Title reward: {string.Join(", ", parts)}.";
        if (line.Length <= GameLogMaximumLength)
        {
            return line;
        }

        // The personal game-log frame holds at most 126 ASCII bytes: a long claim names the currencies and counts the
        // boxes and keys instead of listing them.
        var keys = total.Items.Count(static id => id is IronBoxKey or MinoansKey);
        var boxes = total.Items.Count - keys;
        parts.RemoveRange(parts.Count - total.Items.GroupBy(static id => id).Count(), total.Items.GroupBy(static id => id).Count());
        if (boxes > 0) parts.Add($"{boxes} {(boxes == 1 ? "box" : "boxes")}");
        if (keys > 0) parts.Add($"{keys} {(keys == 1 ? "key" : "keys")}");
        return $"Title reward: {string.Join(", ", parts)}.";
    }

    /// <summary>Longest game-log line sent (the client frame allows 126 ASCII bytes).</summary>
    public const int GameLogMaximumLength = 120;

    /// <summary>The reward column of a claimed row (audit, editor).</summary>
    public static string RewardJson(Reward reward) =>
        "{" + $"\"binding_gold\":{reward.BindingGold},\"hard_points\":{reward.HardPoints},\"medals\":{reward.Medals}," +
        $"\"items\":[{string.Join(',', reward.Items)}]" + "}";

    /// <summary>
    /// W69 (the admin np2c o2), on by default: server rate <c>title.lelantine_pays_weekly</c> = 1 gives the Lelantine
    /// round winner a weekly Hero of Lelantine (5112) reward row even when 5112 is already held.
    /// </summary>
    public static bool LelantinePaysWeekly() => ServerRates.Current.Get(ServerRateKeys.LelantinePaysWeekly) >= 1m;

    /// <summary>Off by default: server rate <c>npc.title_rewards</c> = 1 opens the page (0 = line 600, as before).</summary>
    public static bool IsEnabled() => ServerRates.Current.Get(ServerRateKeys.TitleRewardsEnabled) >= 1m;
}
