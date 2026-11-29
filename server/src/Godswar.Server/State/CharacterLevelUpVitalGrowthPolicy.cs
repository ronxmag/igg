namespace Godswar.Server.State;

internal static class CharacterLevelUpVitalGrowthPolicy
{
    public const int HpPerLevel = 40;
    public const int MpPerLevel = 20;

    public static int LevelsGained(int previousLevel, int currentLevel) =>
        Math.Max(0, currentLevel - previousLevel);

    public static int IncreaseCurrentPool(
        int current,
        int gainedLevels,
        int gainPerLevel,
        int maximum)
    {
        var added = (long)Math.Max(0, current) +
            (long)Math.Max(0, gainedLevels) * Math.Max(0, gainPerLevel);
        return (int)Math.Clamp(added, 0L, Math.Max(0, maximum));
    }
}
