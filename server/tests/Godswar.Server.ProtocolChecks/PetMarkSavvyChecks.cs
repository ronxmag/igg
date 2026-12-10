using Godswar.Server.Infrastructure.Pets;
using Godswar.Server.State;

namespace Godswar.Server.ProtocolChecks;

/// <summary>PET-MARK (8 Dec 2026): Mark skills (effects 43-48) resolve to the pet's own Savvy.</summary>
internal static class PetMarkSavvyChecks
{
    public const string CheckName = "Pet Mark skills add their rank-step Savvy to the matching pet stat";

    public static Task RunAsync()
    {
        var content = PetLearnedSkillContentBaseline.Create();
        // Agility III (family 430, priority 3): steps at rank 0/30/37/44/50 = 18/20/23/27/32.
        Check.Equal(new PetSavvy(32m, 0m, 0m, 0m, 0m, 0m),
            PetMarkSavvyPolicy.Resolve(content, [(430, 3)], 50m), "Agility III at the top rank step adds 32 Agility");
        Check.Equal(new PetSavvy(32m, 0m, 0m, 0m, 0m, 0m),
            PetMarkSavvyPolicy.Resolve(content, [(430, 3)], 655.35m), "rank above the top step keeps the top value");
        Check.Equal(18m, PetMarkSavvyPolicy.Resolve(content, [(430, 3)], 0m).Agility, "Agility III at rank 0 adds 18");
        Check.Equal(27m, PetMarkSavvyPolicy.Resolve(content, [(430, 3)], 49.99m).Agility,
            "a rank just below a step threshold stays on the lower step");
        Check.Equal(PetSavvy.Zero, PetMarkSavvyPolicy.Resolve(content, [], 50m),
            "no learned Mark skill (for example after unlearning it) adds nothing");

        var families = new (int Family, PetSavvy Expected)[]
        {
            (430, new(4m, 0m, 0m, 0m, 0m, 0m)), (440, new(0m, 4m, 0m, 0m, 0m, 0m)),
            (450, new(0m, 0m, 4m, 0m, 0m, 0m)), (460, new(0m, 0m, 0m, 4m, 0m, 0m)),
            (470, new(0m, 0m, 0m, 0m, 4m, 0m)), (480, new(0m, 0m, 0m, 0m, 0m, 4m))
        };
        foreach (var (family, expected) in families)
        {
            Check.Equal(expected, PetMarkSavvyPolicy.Resolve(content, [(family, 1)], 0m),
                $"Mark family {family} tier I adds 4 to its own stat only");
        }
        // Thresholds differ per family: Strength II tops out at rank 29, Luck III only at rank 51.
        Check.Equal(new PetSavvy(32m, 18m, 0m, 0m, 0m, 27m),
            PetMarkSavvyPolicy.Resolve(content, [(430, 3), (440, 2), (480, 3), (400, 6)], 50m),
            "several Mark families sum per stat at their own steps; a non-Mark family (400) adds no Savvy");
        return Task.CompletedTask;
    }
}
