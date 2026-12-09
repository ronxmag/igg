using System.Text.Json;
using Godswar.Server.Application.WorldInstances;

namespace Godswar.Server.ProtocolChecks;

/// <summary>
/// MONSTER-WORKBENCH: <c>--dump-instance-rosters &lt;dir&gt;</c> writes the code-built rosters the editor cannot read from the
/// database: atlantis-roster.json (AtlantisWavePlan x AtlantisMonsterTemplatePolicy: stage, rank, template, count) and
/// medusa-roster.json (MedusaIslandRosterTemplates: alias, English name, rank, the Normal and Enhanced/Mythic template).
/// Regenerate after any change to those classes. Writes only the two files.
/// </summary>
internal static class InstanceRosterDumpTool
{
    public static int Run(string directory)
    {
        Directory.CreateDirectory(directory);
        var atlantis = AtlantisWavePlan.Waves
            .SelectMany(wave => wave.Slots.Select(slot =>
            {
                var id = wave.IsBossWave
                    ? AtlantisMonsterTemplatePolicy.ResolveBoss(wave.StageIndex)
                    : AtlantisMonsterTemplatePolicy.ResolveGroupMember(wave.StageIndex, slot.SlotIndex);
                return (Stage: wave.StageIndex + 1, Rank: id.Rank.ToString().ToLowerInvariant(), id.TemplateKey, slot.DisplayName);
            }))
            .GroupBy(static x => (x.Stage, x.Rank, x.TemplateKey, x.DisplayName))
            .OrderBy(static g => g.Key.Stage).ThenBy(static g => g.Key.Rank).ThenBy(static g => g.Key.TemplateKey, StringComparer.Ordinal)
            .Select(static g => new { stage = g.Key.Stage, rank = g.Key.Rank, template = g.Key.TemplateKey, name = g.Key.DisplayName, count = g.Count() })
            .ToArray();
        var medusa = MedusaIslandRosterTemplates.All
            .Select(static p => new
            {
                alias = p.Alias, name = p.DisplayName, rank = p.Rank.ToString().ToLowerInvariant(),
                normal_template = p.NormalTemplateKey, enhanced_template = p.EnhancedTemplateKey
            }).ToArray();
        var options = new JsonSerializerOptions { WriteIndented = true };
        File.WriteAllText(Path.Combine(directory, "atlantis-roster.json"), JsonSerializer.Serialize(new
        {
            source = "server AtlantisWavePlan + AtlantisMonsterTemplatePolicy (ProtocolChecks --dump-instance-rosters)",
            stages = AtlantisWavePlan.StageCount,
            rank_base_hp = new { normal = 15_000, elite = 75_000, boss = 500_000 },
            roster = atlantis
        }, options) + "\n");
        File.WriteAllText(Path.Combine(directory, "medusa-roster.json"), JsonSerializer.Serialize(new
        {
            source = "server MedusaIslandRosterTemplates (ProtocolChecks --dump-instance-rosters); Normal = map 204 (difficulty 1), Enhanced/Mythic = map 200 (2, 3)",
            roster = medusa
        }, options) + "\n");
        Console.WriteLine($"atlantis {atlantis.Length} rows, medusa {medusa.Length} rows -> {directory}");
        return 0;
    }
}
