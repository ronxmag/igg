using System.Security.Cryptography;
using Godswar.Server.State;

namespace Godswar.Server.Application.Pets;

internal static class PetLevelSavvyGainPolicy
{
    public static PetContentStatVector Roll()
    {
        static decimal Next() => RandomNumberGenerator.GetInt32(1, 7);
        return new PetContentStatVector(Next(), Next(), Next(), Next(), Next(), Next());
    }

    internal static bool IsValid(PetContentStatVector gain) =>
        IsValidStat(gain.Agility) && IsValidStat(gain.Strength) &&
        IsValidStat(gain.Accuracy) && IsValidStat(gain.Technique) &&
        IsValidStat(gain.Wisdom) && IsValidStat(gain.Luck);

    private static bool IsValidStat(decimal value) =>
        value is >= 1m and <= 6m &&
        value == decimal.Truncate(value);
}
