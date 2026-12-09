using Godswar.Server.Game;
using Godswar.Server.State;

namespace Godswar.Server.ProtocolChecks;

/// <summary>IG4: /stats matches only the bare command and replies with every key MoreStats.lua reads.</summary>
internal static class MoreStatsCommandChecks
{
    public const string CheckName = "More stats command";

    public static Task RunAsync()
    {
        Check.True(MoreStatsCommand.Matches("/stats") && MoreStatsCommand.Matches(" /STATS "), "/stats is recognised");
        Check.True(!MoreStatsCommand.Matches("/stats please") && !MoreStatsCommand.Matches("/statsx"), "only the bare command");
        var line = MoreStatsCommand.Format(new CharacterStats
        {
            Level = 120, LifeAbsorption = 250, DamageRebound = 75, PhysicalDamageReduction = 1200,
            BasicAttackRange = 1.7f, CureBonus = 40, WeaponRank = 9
        });
        Check.True(line.StartsWith(MoreStatsCommand.Prefix, StringComparison.Ordinal), "reply carries the stats| prefix");
        foreach (var expected in new[] { "lv=120", "ld_bp=250", "rb_bp=75", "pdr_bp=1200", "ar=170", "cb_bp=40", "wr=9" })
        {
            Check.True(line.Contains(expected, StringComparison.Ordinal), "reply has " + expected);
        }

        foreach (var key in new[] { "cd_bp", "cdf", "pad", "mad", "ipd_bp", "imd_bp", "sh", "sr", "ldf", "mdr_bp", "cdr_bp", "cdrf",
                     "pfa", "mfa", "rbf", "bcb_bp", "hpr", "mpr", "ai", "ws", "as", "arr" })
        {
            Check.True(line.Contains(";" + key + "=", StringComparison.Ordinal), "reply has key " + key);
        }

        return Task.CompletedTask;
    }
}
