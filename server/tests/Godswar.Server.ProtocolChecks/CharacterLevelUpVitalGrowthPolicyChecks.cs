using Godswar.Server.State;

namespace Godswar.Server.ProtocolChecks;

internal static class CharacterLevelUpVitalGrowthPolicyChecks
{
    public const string CheckName = "Character level-ups add configured HP/MP growth";

    public static Task RunAsync()
    {
        Check.Equal(1, CharacterLevelUpVitalGrowthPolicy.LevelsGained(1, 2),
            "single level gain");
        Check.Equal(3, CharacterLevelUpVitalGrowthPolicy.LevelsGained(5, 8),
            "multiple crossed levels");
        Check.Equal(0, CharacterLevelUpVitalGrowthPolicy.LevelsGained(8, 8),
            "no gain at unchanged level");
        Check.Equal(0, CharacterLevelUpVitalGrowthPolicy.LevelsGained(8, 7),
            "level regressions do not grant vital growth");
        Check.Equal(1040, CharacterLevelUpVitalGrowthPolicy.IncreaseCurrentPool(
            1000, 1, CharacterLevelUpVitalGrowthPolicy.HpPerLevel, 2000),
            "single level adds 40 current HP");
        Check.Equal(1060, CharacterLevelUpVitalGrowthPolicy.IncreaseCurrentPool(
            1000, 3, CharacterLevelUpVitalGrowthPolicy.MpPerLevel, 2000),
            "three levels add 60 current MP");
        Check.Equal(100, CharacterLevelUpVitalGrowthPolicy.IncreaseCurrentPool(
            90, 1, CharacterLevelUpVitalGrowthPolicy.HpPerLevel, 100),
            "current HP clamps to effective maximum");
        Check.Equal(0, CharacterLevelUpVitalGrowthPolicy.IncreaseCurrentPool(
            10, 1, CharacterLevelUpVitalGrowthPolicy.MpPerLevel, 0),
            "current MP clamps to zero maximum");
        Check.Equal(int.MaxValue,
            CharacterLevelUpVitalGrowthPolicy.IncreaseCurrentPool(
                int.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue),
            "current pool arithmetic safely clamps overflow");
        return Task.CompletedTask;
    }
}
