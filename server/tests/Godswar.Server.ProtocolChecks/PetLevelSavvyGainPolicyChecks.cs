using Godswar.Server.Application.Pets;
using Godswar.Server.State;

namespace Godswar.Server.ProtocolChecks;

internal static class PetLevelSavvyGainPolicyChecks
{
    public static Task RunAsync()
    {
        Check.True(PetLevelSavvyGainPolicy.IsValid(
                new PetContentStatVector(1m, 6m, 3m, 4m, 2m, 5m)),
            "each of six random level-up Savvy gains is an integer in the selected range");
        Check.True(!PetLevelSavvyGainPolicy.IsValid(
                new PetContentStatVector(0m, 6m, 3m, 4m, 2m, 5m)) &&
            !PetLevelSavvyGainPolicy.IsValid(
                new PetContentStatVector(1m, 7m, 3m, 4m, 2m, 5m)) &&
            !PetLevelSavvyGainPolicy.IsValid(
                new PetContentStatVector(1.5m, 6m, 3m, 4m, 2m, 5m)),
            "level-up Savvy gain rejects out-of-range or fractional values");
        return Task.CompletedTask;
    }
}
