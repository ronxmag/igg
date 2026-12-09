namespace Godswar.Server.Game;

/// <summary>
/// MR5 (lead 25 Nov): 2008's magic "damage append" (Monster.cpp m_fMagicDamageAppend = MonsterObject.ini MagicDamage) for
/// the magic templates of the W23 / W25 / MR3 / MR4 steps, as a damage bonus after defence (the same place 2008 added it).
/// Hot switch on Server rates, shipped ON (the admin, console mr5b, 25 Nov); off restores the damage before MR5 at the next hit. It stacks with the end-game attack step (MR2). Table: MonsterMagicAppend.Generated.cs.
/// </summary>
internal static partial class MonsterMagicAppend
{
    public const string SwitchKey = "monster.magic_damage_append_2008";

    public static bool On => Godswar.Server.Application.Rates.ServerRates.Current.Get(SwitchKey) >= 1m;

    public static int BasisPoints(short mapId, string templateKey) =>
        Table.TryGetValue((mapId, templateKey), out var bp) ? bp : 0;

    public static IReadOnlyCollection<(short Map, string Template)> Covered => Table.Keys;

    public static MonsterCombatProfile Apply(CapturedMonsterSpawn monster, MonsterCombatProfile profile)
    {
        if (!On || profile.AttackKind != MonsterAttackDamageKind.Magical) return profile;
        var bp = BasisPoints(monster.MapId, monster.TemplateKey);
        return bp > 0 ? profile with { MagicDamageAppendBasisPoints = bp } : profile;
    }
}
