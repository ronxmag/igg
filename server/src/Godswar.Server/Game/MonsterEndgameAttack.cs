using Godswar.Server.Application.World;

namespace Godswar.Server.Game;

/// <summary>
/// MR2 (the admin, console mr2: keep the extra end-game HP, "I think attack needs to be stronger too not just hp"): a
/// reversible end-game attack step. Delphi Forest (map 20; normals carry 7-12 times the 2008 HP) and every world boss
/// (about 4 times) hit harder by one percent, applied last at the hit, over the W23/W25 steps, explicit GM values and the
/// map's curve. Hot switch on Server rates, shipped ON at 300% (the admin, console mr2b, 25 Nov: "hard"); switching it off on
/// Server rates restores the attack before MR2 at the next hit.
/// Passive templates and pets are never scaled. Off = exactly the attack before MR2.
/// </summary>
internal static class MonsterEndgameAttack
{
    public const string SwitchKey = "monster.attack_endgame";
    public const string PercentKey = "monster.attack_endgame_percent";
    public const short DelphiForest = 20;
    public const decimal DefaultPercent = 300m;

    private static HashSet<(short Map, string Template)> _worldBosses = [];

    public static void InstallWorldBosses(IEnumerable<(short Map, string Template)> bosses) =>
        Volatile.Write(ref _worldBosses, bosses.ToHashSet());

    public static bool On => Godswar.Server.Application.Rates.ServerRates.Current.Get(SwitchKey) >= 1m;

    public static decimal Percent => Math.Clamp(Godswar.Server.Application.Rates.ServerRates.Current.Get(PercentKey), 100m, 500m);

    /// <summary>Whether this spawn is in the step (Delphi Forest, or a world boss on its map).</summary>
    public static bool Covers(short mapId, string templateKey) =>
        mapId == DelphiForest || Volatile.Read(ref _worldBosses).Contains((mapId, templateKey));

    public static MonsterCombatProfile Apply(CapturedMonsterSpawn monster, MonsterCombatProfile profile)
    {
        if (!On || !Covers(monster.MapId, monster.TemplateKey) || MonsterAggroPolicy.IsPassiveTemplate(monster.TemplateKey))
            return profile;
        if (MonsterCurves.RankOf(monster.MapId, monster.TemplateKey).IsPet) return profile;
        var percent = Percent;
        if (percent == 100m) return profile;
        return profile with
        {
            PhysicalAttack = MonsterCurves.Scale(profile.PhysicalAttack, percent),
            MagicAttack = MonsterCurves.Scale(profile.MagicAttack, percent)
        };
    }
}
