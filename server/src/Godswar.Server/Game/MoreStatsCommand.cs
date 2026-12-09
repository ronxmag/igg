using System.Globalization;
using System.Text;
using Godswar.Server.State;

namespace Godswar.Server.Game;

// IG4 (the admin 2026-11-25, "More stats" page in the C window): the player command /stats returns the server-calculated
// numbers the character window does not show, as one "stats|key=value;..." line the client's MoreStats.lua parses. Values are
// the server's own units: *_bp fields are basis points (100 = 1%: crit damage, ignore defence, life drain, damage
// reductions, rebound, healing bonuses), the rest whole numbers (attack interval in ms, attack range x100).
// Read-only: it builds CharacterStats from the session (gear, talents, pets, guild altar, Medusa title); buffs are not in it.
internal static class MoreStatsCommand
{
    // No "[tag] " form: the GM-window reply path strips a leading "[tag] " (GmPanel StripReplyTag), so the client would
    // never see it. "stats|" survives both chat and the GM window.
    public const string Prefix = "stats|";

    public static bool Matches(string body)
    {
        var text = body.Trim();
        return string.Equals(text, "/stats", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The reply line. Keys are short and stable: MoreStats.lua and tests read them.</summary>
    public static string Format(CharacterStats s)
    {
        ArgumentNullException.ThrowIfNull(s);
        var pairs = new (string Key, long Value)[]
        {
            ("lv", s.Level),
            ("cd_bp", s.CriticalDamagePercent), ("cdf", s.CriticalDamageFlat),
            ("pad", s.PhysicalAppendDamage), ("mad", s.MagicAppendDamage),
            ("ipd_bp", s.IgnorePhysicalDefense), ("imd_bp", s.IgnoreMagicDefense),
            ("sh", s.StatusHit), ("sr", s.StatusResistance),
            ("ld_bp", s.LifeAbsorption), ("ldf", s.LifeAbsorptionFlat),
            ("pdr_bp", s.PhysicalDamageReduction), ("mdr_bp", s.MagicDamageReduction),
            ("cdr_bp", s.CriticalDamageReduction), ("cdrf", s.CriticalDamageFlatReduction),
            ("pfa", s.PhysicalFlatAbsorption), ("mfa", s.MagicFlatAbsorption),
            ("rb_bp", s.DamageRebound), ("rbf", s.DamageReboundFlat),
            ("cb_bp", s.CureBonus), ("bcb_bp", s.BeCureBonus),
            ("hpr", s.HpRecovery), ("mpr", s.MpRecovery),
            ("ai", s.BasicAttackIntervalMilliseconds), ("ar", (long)MathF.Round(s.BasicAttackRange * 100f)),
            ("ws", s.WeaponScore), ("wr", s.WeaponRank), ("as", s.ArmorScore), ("arr", s.ArmorRank),
        };
        var line = new StringBuilder(Prefix);
        for (var i = 0; i < pairs.Length; i++)
        {
            if (i > 0)
            {
                line.Append(';');
            }

            line.Append(pairs[i].Key).Append('=').Append(pairs[i].Value.ToString(CultureInfo.InvariantCulture));
        }

        return line.ToString();
    }
}
