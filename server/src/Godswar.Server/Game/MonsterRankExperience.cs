using Godswar.Server.Application.World;

namespace Godswar.Server.Game;

/// <summary>
/// MR1 (the admin, console mr1 o1, 25 Nov): the 2008 server's per-rank kill-EXP step. 2008 Scene/MonsterObject.ini gives every
/// template an Exp multiplier on the level table: every normal 1, every elite 5, and bosses by band: A_ 20, B_ 30, C_ 40
/// (788 templates, no exception). Reborn dropped it, so a boss paid a normal's EXP. Our elite / boss flags agree with
/// every 2008 template. The 2008 bands are level bands (its spawned A_ bosses are Lv47-93, B_ Lv120, C_ Lv149-200), so a
/// boss takes its band from its level: below 100 = 20, 100-139 = 30, 140 and up = 40. That gives every 2008 boss exactly
/// its 2008 value, and a newer boss whose key reuses a low letter (Hydra Lord Xausa, A_boss_long_005, Lv150) the band of
/// its level. Pets and companions (and unknown templates) stay at 1. Player kill EXP only: Talent EXP and pet EXP keep
/// their own values. Hot switch on Server rates (default on): off = 1 for every monster, as before.
/// </summary>
internal static class MonsterRankExperience
{
    public const string SwitchKey = "monster.exp_rank_multiplier";
    public const int Elite = 5;

    public static bool On => Godswar.Server.Application.Rates.ServerRates.Current.Get(SwitchKey) >= 1m;

    /// <summary>The 2008 multiplier for one template (ignores the switch).</summary>
    public static int Multiplier(MonsterRankInfo rank, int level)
    {
        if (rank.IsPet) return 1;
        if (rank.IsBoss) return BossBand(level);
        return rank.IsElite ? Elite : 1;
    }

    /// <summary>The 2008 boss bands by level: below 100 = 20, 100-139 = 30, 140 and up = 40.</summary>
    public static int BossBand(int level) => level < 100 ? 20 : level < 140 ? 30 : 40;

    /// <summary>The multiplier in force now for a spawn of this level (1 when the switch is off).</summary>
    public static int Current(short mapId, string templateKey, int level) =>
        On ? Multiplier(MonsterCurves.RankOf(mapId, templateKey), level) : 1;

    public static int Apply(int experience, int multiplier) =>
        multiplier <= 1 || experience <= 0 ? experience : (int)Math.Min(int.MaxValue, (long)experience * multiplier);
}
