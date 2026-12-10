using System.Collections.Frozen;
using Godswar.Server.Domain.World.Content;

namespace Godswar.Server.Application.World;

/// <summary>
/// MONSTER-CURVES (the admin 2026-11-25, monster workbench, Development/editor-overhaul-2026-11-25/MONSTERS-SPEC.md):
/// one hot multiplier curve per map (and optionally per rank or per Wonderland island) for each stat group, read from
/// <c>public.monster_curves</c>. A curve is a list of (level, percent) points, linear between points and flat outside them;
/// 100 = unchanged. An empty table (or no curve for a map) leaves every monster exactly as before.
/// </summary>
/// <remarks>
/// <para>Layer order, per stat: base (formula from the packet level, the instance code, the Medusa rule) -> data-step rows
/// (W23 / W25 / suggested, on/off by their hot switch) -> curve -> hand edit. The curve only scales a value that comes from
/// the base: an explicit GM value (a <c>gm_monster_attributes</c> / <c>gm_monster_spawn_edits</c> column, which includes
/// every [W23 attack] / [W25 attack] step row, and the suggested low-level attack) is never scaled (lead rule, 25 Nov).</para>
/// <para>Where each stat is applied:
/// <list type="bullet">
/// <item>Spawn-row maps: HP when the monster is created and at every respawn (runtime vitals, never the stored packet);
/// attack, defence and ratings in <c>MonsterCombatProfileCatalog.Resolve</c>, at the next hit.</item>
/// <item>Atlantis 205 / Wonderland 207: HP when a run's monsters are built; "attack" = damage of every hit they land
/// (the W21 sliders' meaning); defence and ratings are not curved there (Wonderland re-derives them per hit).</item>
/// <item>Medusa 200 / 204: "attack" = damage of every hit; HP stays the rule's (the attachment verification
/// compares runtime HP with the rule), written by the editor to medusa_monster_rules as before.</item>
/// </list></para>
/// </remarks>
internal static class MonsterCurves
{
    public const string Hp = "hp";
    public const string Attack = "attack";
    public const string Defence = "defence";
    public const string Ratings = "ratings";
    public const string AllGroup = "all";
    public const decimal MinimumPercent = 10m;
    public const decimal MaximumPercent = 500m;
    public const int MaximumPoints = 16;

    public static readonly FrozenSet<string> Stats = new[] { Hp, Attack, Defence, Ratings }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>Maps whose monsters the server builds in code: the generic spawn / profile hooks leave them alone.</summary>
    public static bool IsCodeBuilt(short mapId) => mapId is 200 or 204 or 205 or 207;

    public static bool IsValidGroup(string group) =>
        group is AllGroup or "normal" or "elite" or "boss" ||
        (group.Length == 7 && group.StartsWith("island", StringComparison.Ordinal) && group[6] is >= '1' and <= '8');

    private static MonsterCurveSet _current = MonsterCurveSet.Empty;
    private static FrozenDictionary<(short, string), MonsterRankInfo> _ranks = FrozenDictionary<(short, string), MonsterRankInfo>.Empty;
    private static FrozenDictionary<string, MonsterRankInfo> _rankFallback = FrozenDictionary<string, MonsterRankInfo>.Empty;

    public static MonsterCurveSet Current => Volatile.Read(ref _current);

    public static void Install(MonsterCurveSet set)
    {
        ArgumentNullException.ThrowIfNull(set);
        Volatile.Write(ref _current, set);
    }

    /// <summary>Template ranks from the published gameplay content (exact map+template first, then the template alone).</summary>
    public static void InstallRanks(IEnumerable<GameplayMonsterTemplateDefinition> templates)
    {
        var exact = new Dictionary<(short, string), MonsterRankInfo>();
        var fallback = new Dictionary<string, MonsterRankInfo>(StringComparer.Ordinal);
        foreach (var t in templates)
        {
            var info = new MonsterRankInfo(t.IsElite, t.IsBoss, t.IsPet);
            if (t.SourceMapId is short map) exact.TryAdd((map, t.TemplateKey), info);
            fallback.TryAdd(t.TemplateKey, info);
        }
        Volatile.Write(ref _rankFallback, fallback.ToFrozenDictionary(StringComparer.Ordinal));
        Volatile.Write(ref _ranks, exact.ToFrozenDictionary());
    }

    public static MonsterRankInfo RankOf(short mapId, string templateKey) =>
        Volatile.Read(ref _ranks).TryGetValue((mapId, templateKey), out var exact) ? exact
        : Volatile.Read(ref _rankFallback).TryGetValue(templateKey, out var any) ? any
        : MonsterRankInfo.Unknown;

    public static string RankGroup(bool elite, bool boss) => boss ? "boss" : elite ? "elite" : "normal";

    /// <summary>The percent for (map, the first group that has a curve, else "all", stat) at a level; 100 when none.</summary>
    public static decimal Percent(short mapId, string? group, string stat, int level) => Current.Percent(mapId, group, stat, level);

    public static uint Scale(uint value, decimal percent)
    {
        if (percent == 100m || value == 0) return value;
        return (uint)Math.Clamp(decimal.Round(value * percent / 100m, 0, MidpointRounding.AwayFromZero), 1m, uint.MaxValue);
    }

    public static int Scale(int value, decimal percent)
    {
        if (percent == 100m || value <= 0) return value;
        return (int)Math.Clamp(decimal.Round(value * percent / 100m, 0, MidpointRounding.AwayFromZero), 1m, int.MaxValue);
    }

    /// <summary>
    /// The HP a spawn-row monster gets when it is created or respawns: the packet's own HP times the map's HP curve at its
    /// level. Unchanged for code-built maps, pets, and a spawn whose HP an operator set explicitly (gm_monster_spawn_edits).
    /// </summary>
    public static uint SpawnHealth(CapturedMonsterSpawn spawn, uint packetHealth)
    {
        ArgumentNullException.ThrowIfNull(spawn);
        if (packetHealth == 0 || IsCodeBuilt(spawn.MapId)) return packetHealth;
        var rank = RankOf(spawn.MapId, spawn.TemplateKey);
        if (rank.IsPet) return packetHealth;
        // An explicit HP edit is the operator's last word (it is already in the packet; the Aether Sanctum boss slider
        // may have scaled it there), so it is left exactly as built.
        if (MonsterOverrideCatalog.Current.TryGetEdit(spawn.MapId, spawn.ObjectId, out var edit) &&
            edit.Attributes.MaximumHealth is not null) return packetHealth;
        if (Current.IsEmpty) return packetHealth;
        var level = (int)Math.Clamp(spawn.Tier, 1u, 10_000u);
        return Scale(packetHealth, Percent(spawn.MapId, RankGroup(rank.IsElite, rank.IsBoss), Hp, level));
    }

    /// <summary>A hit a code-built-map monster (Atlantis, Medusa) lands, times that map's attack curve; others unchanged.</summary>
    public static uint ScaleHitDamage(short mapId, string? group, int level, uint damage, string? templateKey = null) =>
        damage == 0 || !IsCodeBuilt(mapId) ? damage :
            MonsterTemplatePercent.ScaleAttack(mapId, templateKey, Scale(damage, Percent(mapId, group, Attack, level)));   // E4: then the monster's own %
}

internal readonly record struct MonsterRankInfo(bool IsElite, bool IsBoss, bool IsPet)
{
    public static MonsterRankInfo Unknown { get; } = new(false, false, false);
}

/// <summary>One curve: points sorted by level, percent 10-500.</summary>
internal sealed record MonsterCurve(IReadOnlyList<(int Level, decimal Percent)> Points)
{
    public decimal At(int level)
    {
        var p = Points;
        if (p.Count == 0) return 100m;
        if (level <= p[0].Level) return p[0].Percent;
        if (level >= p[^1].Level) return p[^1].Percent;
        for (var i = 1; i < p.Count; i++)
        {
            if (level > p[i].Level) continue;
            var (l0, v0) = p[i - 1];
            var (l1, v1) = p[i];
            return l1 == l0 ? v1 : decimal.Round(v0 + (v1 - v0) * (level - l0) / (l1 - l0), 4);
        }
        return p[^1].Percent;
    }

    /// <summary>Validated points; throws <see cref="InvalidDataException"/> on anything the table checks would refuse.</summary>
    public static MonsterCurve Parse(IEnumerable<(int Level, decimal Percent)> points)
    {
        var list = points.ToList();
        if (list.Count is 0 or > MonsterCurves.MaximumPoints)
            throw new InvalidDataException($"a monster curve needs 1-{MonsterCurves.MaximumPoints} points, got {list.Count}");
        foreach (var (level, percent) in list)
        {
            if (level is < 1 or > 200) throw new InvalidDataException($"curve level {level} is outside 1-200");
            if (percent < MonsterCurves.MinimumPercent || percent > MonsterCurves.MaximumPercent)
                throw new InvalidDataException($"curve percent {percent} is outside {MonsterCurves.MinimumPercent}-{MonsterCurves.MaximumPercent}");
        }
        list.Sort((a, b) => a.Level.CompareTo(b.Level));
        for (var i = 1; i < list.Count; i++)
            if (list[i].Level == list[i - 1].Level) throw new InvalidDataException($"curve level {list[i].Level} appears twice");
        return new MonsterCurve(list);
    }
}

/// <summary>A validated, frozen set of curves keyed by (map, group, stat). Built by the loader; swapped atomically.</summary>
internal sealed class MonsterCurveSet
{
    public static readonly MonsterCurveSet Empty = new(new Dictionary<(short, string, string), MonsterCurve>(), "empty");

    private readonly FrozenDictionary<(short Map, string Group, string Stat), MonsterCurve> _curves;

    public MonsterCurveSet(IReadOnlyDictionary<(short, string, string), MonsterCurve> curves, string revision)
    {
        foreach (var ((map, group, stat), _) in curves)
        {
            if (map is < 0 or > 255) throw new InvalidDataException($"curve map {map} is outside 0-255");
            if (!MonsterCurves.IsValidGroup(group)) throw new InvalidDataException($"curve group '{group}' is not all/normal/elite/boss/island1-8");
            if (!MonsterCurves.Stats.Contains(stat)) throw new InvalidDataException($"curve stat '{stat}' is not hp/attack/defence/ratings");
        }
        _curves = curves.ToFrozenDictionary();
        Revision = revision;
    }

    public string Revision { get; }
    public int Count => _curves.Count;
    public bool IsEmpty => _curves.Count == 0;
    public IEnumerable<KeyValuePair<(short Map, string Group, string Stat), MonsterCurve>> All => _curves;

    public decimal Percent(short mapId, string? group, string stat, int level)
    {
        if (_curves.Count == 0) return 100m;
        if (group is not null && group != MonsterCurves.AllGroup && _curves.TryGetValue((mapId, group, stat), out var specific))
            return specific.At(level);
        return _curves.TryGetValue((mapId, MonsterCurves.AllGroup, stat), out var all) ? all.At(level) : 100m;
    }
}
