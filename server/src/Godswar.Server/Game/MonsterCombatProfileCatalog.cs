using System.Collections.Frozen;
using Godswar.Server.Application.World;
using Godswar.Server.Domain.World.Content;
using Godswar.Server.Infrastructure.WorldContent;
using Godswar.Server.World.Systems.Combat;

namespace Godswar.Server.Game;

internal enum MonsterAttackDamageKind : short
{
    Physical = 1,
    Magical = 2,
    // Stock content uses type 3 for turrets and special/boss templates. Its
    // wire identity is preserved; authored V1 mitigates it as physical until
    // a capture-backed channel rule is available.
    Special = 3
}

/// <summary>
/// Versioned authored combat ratings for a spawned monster. Attack type is
/// recovered content; numeric ratings are the explicit Reborn V1 balance
/// policy because the stock resources do not publish those values.
/// </summary>
internal readonly record struct MonsterCombatProfile(
    MonsterAttackDamageKind AttackKind,
    float CollisionRange,
    int Level,
    int PhysicalAttack,
    int MagicAttack,
    int PhysicalDefense,
    int MagicDefense,
    int Hit,
    int Dodge,
    int Critical,
    int CriticalResistance,
    bool IsElite,
    bool IsBoss)
{
    public float? AuthoredAttackRange { get; init; }

    /// <summary>MR5: 2008 magic damage append (basis points, after defence); 0 unless its switch is on.</summary>
    public int MagicDamageAppendBasisPoints { get; init; }

    public bool UsesMagicDamage =>
        AttackKind == MonsterAttackDamageKind.Magical;

    public CombatAttackerStats ToAttackerStats() => new()
    {
        Level = Level,
        Profession = UsesMagicDamage
            ? (byte)3
            : (byte)0,
        PhysicalAttack = this.PhysicalAttack,
        MagicAttack = this.MagicAttack,
        Hit = this.Hit,
        Critical = this.Critical,
        MagicDamageBonusBasisPoints = this.MagicDamageAppendBasisPoints   // MR5 (0 unless its switch is on)
    };

    public CombatTargetStats ToTargetStats() => new()
    {
        Level = Level,
        PhysicalDefense = this.PhysicalDefense,
        MagicDefense = this.MagicDefense,
        Dodge = this.Dodge,
        CriticalResistance = this.CriticalResistance
    };
}

internal sealed partial class MonsterCombatProfileCatalog
{
    internal const string PolicyVersion = "reborn-monster-combat-v1";

    private readonly FrozenDictionary<(short MapId, string TemplateKey),
        TemplateProfile> _exact;
    private readonly FrozenDictionary<string, TemplateProfile> _fallback;

    private MonsterCombatProfileCatalog(
        FrozenDictionary<(short MapId, string TemplateKey), TemplateProfile>
            exact,
        FrozenDictionary<string, TemplateProfile> fallback)
    {
        _exact = exact;
        _fallback = fallback;
    }

    public static MonsterCombatProfileCatalog Empty { get; } = Create(
        GameplayContentCatalog.Empty);

    public static MonsterCombatProfileCatalog Create(
        GameplayContentCatalog gameplay)
    {
        ArgumentNullException.ThrowIfNull(gameplay);
        var balances = MonsterCombatBalanceContent.Pin(
            gameplay.MonsterCombatBalances, gameplay.MonsterTemplates);
        var entries = gameplay.MonsterTemplates
            .Select(static value => new KeyValuePair<
                GameplayMonsterTemplateDefinition,
                TemplateProfile>(
                value,
                TemplateProfile.From(value)))
            .Select(static entry =>
                entry.Key.SourceMapId == 38 &&
                entry.Key.TemplateKey == "B_bossA_dragon_002"
                    ? new KeyValuePair<GameplayMonsterTemplateDefinition, TemplateProfile>(
                        entry.Key,
                        entry.Value with { AttackKind = MonsterAttackDamageKind.Magical })
                    : entry)
            .ToArray();
        var exactGroups = entries
            .Where(static value => value.Key.SourceMapId.HasValue)
            .GroupBy(static value => (
                value.Key.SourceMapId!.Value,
                value.Key.TemplateKey))
            .ToArray();
        ValidateUnambiguous(exactGroups.Select(static group =>
            group.Select(static value => value.Value)));

        var fallbackGroups = entries
            .GroupBy(
                static value => value.Key.TemplateKey,
                StringComparer.Ordinal)
            .Where(static group =>
                !group.Select(static value => value.Value)
                    .Distinct()
                    .Skip(1)
                    .Any())
            .ToArray();

        return new MonsterCombatProfileCatalog(
            exactGroups.ToFrozenDictionary(
                static group => group.Key,
                static group => group.First().Value),
            fallbackGroups.ToFrozenDictionary(
                static group => group.Key,
                static group => group.First().Value,
                StringComparer.Ordinal))
        {
            DatabaseCriticalResistances = balances.ToFrozenDictionary(
                row => (row.MapId, row.TemplateKey),
                row => row.CriticalResistance)
        };
    }

    public MonsterCombatProfile Resolve(CapturedMonsterSpawn monster)
    {
        ArgumentNullException.ThrowIfNull(monster);
        var known = _exact.TryGetValue(
                (monster.MapId, monster.TemplateKey),
                out var template) ||
            _fallback.TryGetValue(monster.TemplateKey, out template);
        template = known ? template : TemplateProfile.Default;
        var profile = AuthoredOverrides.TryGetValue(
            (monster.MapId, monster.ObjectId, monster.TemplateKey),
            out var authored)
            ? authored
            : Resolve(
                monster.Tier,
                template,
                authoritativeIsElite: known && template.IsElite,
                // Unknown published identity fails closed for boss-control
                // immunity without changing the default combat-rating scale.
                authoritativeIsBoss: !known || template.IsBoss);

        // Database tuning takes precedence over generated and per-run profiles.
        // Exact map/template keys prevent same-model monsters elsewhere inheriting it.
        if (DatabaseCriticalResistances.TryGetValue(
                (monster.MapId, monster.TemplateKey),
                out var resistance))
        {
            profile = profile with { CriticalResistance = resistance };
        }

        // A passive spawn's own level still scales its health and defense, but
        // what it hits back with does not: the reference's level 141 spies in
        // Athens city take exactly one point off whatever character disturbs
        // them, so their attack stays at the one-damage floor.
        var resolved = MonsterAggroPolicy.IsPassiveTemplate(monster.TemplateKey)
            ? profile with { PhysicalAttack = 1, MagicAttack = 1 }
            : profile;

        // The operator's GM overrides are the last word. They are applied here,
        // after the formula, the database critical resistance and the passive
        // clamp, because anything applied earlier would be silently replaced -
        // a configured attack on a passive template is exactly the case that
        // would otherwise look like "改了没反应".
        var hasOverrides = MonsterOverridePolicy.TryResolveAttributes(
            monster.MapId,
            monster.ObjectId,
            monster.TemplateKey,
            out var overrides);
        if (hasOverrides)
        {
            resolved = resolved with
            {
                Level = overrides.Level ?? resolved.Level,
                PhysicalAttack = overrides.PhysicalAttack ?? resolved.PhysicalAttack,
                MagicAttack = overrides.MagicAttack ?? resolved.MagicAttack,
                PhysicalDefense = overrides.PhysicalDefense ?? resolved.PhysicalDefense,
                MagicDefense = overrides.MagicDefense ?? resolved.MagicDefense,
                Hit = overrides.Hit ?? resolved.Hit,
                Dodge = overrides.Dodge ?? resolved.Dodge,
                Critical = overrides.Critical ?? resolved.Critical,
                CriticalResistance =
                    overrides.CriticalResistance ?? resolved.CriticalResistance
            };
        }

        var suggestedApplied = false;
        // W25 (the admin d152b): "suggested" low-level attack, only while its hot switch is on; never lowers an attack.
        // MR3: never over a per-spawn attack (a GM spawn edit, MR3's Parnitha Port rebuild): that value is final.
        if (MonsterAttackSwitches.On(MonsterAttackSwitches.SuggestedLowLevel) &&
            MonsterOverrideCatalog.Current.SuggestedPhysicalAttack(monster.MapId, monster.TemplateKey) is int suggested &&
            resolved.PhysicalAttack < suggested &&
            !(MonsterOverrideCatalog.Current.TryGetEdit(monster.MapId, monster.ObjectId, out var spawnEdit) &&
              spawnEdit.Attributes.PhysicalAttack is not null))
        {
            resolved = resolved with { PhysicalAttack = suggested };
            suggestedApplied = true;
        }

        // MONSTER-CURVES: the map's hot curve (100 = unchanged) scales only what still comes from the formula: an explicit
        // GM value (template / spawn override, every W23/W25 step row) and the suggested attack are never scaled, and a
        // passive template keeps its one-damage attack. Code-built maps (Atlantis, Wonderland, Medusa) are curved at the hit.
        var explicitValues = hasOverrides ? overrides : MonsterAttributeOverride.None;
        if (explicitValues.CriticalResistance is null &&
            DatabaseCriticalResistances.TryGetValue((monster.MapId, monster.TemplateKey), out var tunedResistance))
        {
            // The database critical-resistance tuning is an explicit value too.
            explicitValues = explicitValues with { CriticalResistance = tunedResistance };
        }
        // MR2: the end-game attack step (Delphi Forest and world bosses; hot switch, off by default) comes last.
        var finalProfile = MonsterEndgameAttack.Apply(
            monster,
            MonsterMagicAppend.Apply(
                monster,
                ApplyCurve(
                    monster,
                    resolved,
                    explicitValues,
                    suggestedApplied,
                    MonsterAggroPolicy.IsPassiveTemplate(monster.TemplateKey))));
        return PostgresWorldContentReaderLoader.IsAuthoredPindusTurret(
                   monster)
            ? finalProfile with { PhysicalAttack = (int)PostgresWorldContentReaderLoader.PindusTurretDamage }
            : finalProfile;
    }

    internal static MonsterCombatProfile ApplyCurve(CapturedMonsterSpawn monster, MonsterCombatProfile resolved,
        MonsterAttributeOverride explicitValues, bool suggestedAttack, bool passive)
    {
        var curves = MonsterCurves.Current;
        if (curves.IsEmpty || MonsterCurves.IsCodeBuilt(monster.MapId)) return resolved;
        var rank = MonsterCurves.RankOf(monster.MapId, monster.TemplateKey);
        if (rank.IsPet) return resolved;
        // Rank from the published template (an unknown template's profile counts as a boss for control immunity only).
        var group = MonsterCurves.RankGroup(rank.IsElite, rank.IsBoss);
        var level = Math.Clamp(resolved.Level, 1, 10_000);
        var attack = passive ? 100m : curves.Percent(monster.MapId, group, MonsterCurves.Attack, level);
        var defence = curves.Percent(monster.MapId, group, MonsterCurves.Defence, level);
        var ratings = curves.Percent(monster.MapId, group, MonsterCurves.Ratings, level);
        if (attack == 100m && defence == 100m && ratings == 100m) return resolved;
        int S(int value, int? explicitValue, decimal percent) =>
            explicitValue is null ? MonsterCurves.Scale(value, percent) : value;
        return resolved with
        {
            PhysicalAttack = suggestedAttack ? resolved.PhysicalAttack : S(resolved.PhysicalAttack, explicitValues.PhysicalAttack, attack),
            MagicAttack = S(resolved.MagicAttack, explicitValues.MagicAttack, attack),
            PhysicalDefense = S(resolved.PhysicalDefense, explicitValues.PhysicalDefense, defence),
            MagicDefense = S(resolved.MagicDefense, explicitValues.MagicDefense, defence),
            Hit = S(resolved.Hit, explicitValues.Hit, ratings),
            Dodge = S(resolved.Dodge, explicitValues.Dodge, ratings),
            Critical = S(resolved.Critical, explicitValues.Critical, ratings),
            CriticalResistance = S(resolved.CriticalResistance, explicitValues.CriticalResistance, ratings)
        };
    }

    internal static MonsterCombatProfile Resolve(
        uint tier,
        MonsterAttackDamageKind attackKind,
        bool isElite = false,
        bool isBoss = false) =>
        Resolve(
            tier,
            new TemplateProfile(
                attackKind,
                MonsterCombatResolver.DefaultPlayerBasicAttackRange,
                isElite,
                isBoss),
            isElite,
            isBoss);

    private static MonsterCombatProfile Resolve(
        uint tier,
        TemplateProfile template,
        bool authoritativeIsElite,
        bool authoritativeIsBoss)
    {
        var level = (int)Math.Clamp(tier, 1u, 10_000u);
        var rankScale = template.IsBoss
            ? 13_000
            : template.IsElite
                ? 11_500
                : 10_000;
        var physicalAttack = Scale(
            21L + (3L * level) + (level / 3L),
            rankScale);
        var magicAttack = Scale(
            23L + (3L * level) + (level / 2L),
            rankScale);
        var square = (long)level * level;
        return new MonsterCombatProfile(
            template.AttackKind,
            template.CollisionRange,
            level,
            physicalAttack,
            magicAttack,
            Scale(10L + (6L * level) + (square / 10L), rankScale),
            Scale(10L + (5L * level) + (square / 12L), rankScale),
            Scale(100L + (20L * level), rankScale),
            Scale(50L + (12L * level), rankScale),
            Scale(25L + (8L * level), rankScale),
            Scale(25L + (10L * level), rankScale),
            authoritativeIsElite,
            authoritativeIsBoss);
    }

    private static int Scale(long value, int basisPoints) =>
        (int)Math.Clamp(
            (value * basisPoints) / 10_000L,
            0L,
            int.MaxValue);

    private static void ValidateUnambiguous(
        IEnumerable<IEnumerable<TemplateProfile>> groups)
    {
        if (groups.Any(static values => values.Distinct().Skip(1).Any()))
        {
            throw new InvalidDataException(
                "Published monster templates contain conflicting attack " +
                "types or combat ranks for one template identity.");
        }
    }

    private readonly record struct TemplateProfile(
        MonsterAttackDamageKind AttackKind,
        float CollisionRange,
        bool IsElite,
        bool IsBoss)
    {
        public static TemplateProfile Default { get; } = new(
            MonsterAttackDamageKind.Physical,
            MonsterCombatResolver.DefaultPlayerBasicAttackRange,
            false,
            false);

        public static TemplateProfile From(
            GameplayMonsterTemplateDefinition definition) =>
            new(
                definition.AttackType switch
                {
                    2 => MonsterAttackDamageKind.Magical,
                    3 => MonsterAttackDamageKind.Special,
                    _ => MonsterAttackDamageKind.Physical
                },
                definition.CollisionRange is > 0f
                    ? definition.CollisionRange.Value
                    : MonsterCombatResolver.DefaultPlayerBasicAttackRange,
                definition.IsElite,
                definition.IsBoss);
    }
}
