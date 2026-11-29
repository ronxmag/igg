using Godswar.Server.State;

namespace Godswar.Server.Game;

internal sealed partial class GameClientHandler
{
    /// <summary>
    /// Re-reads derived statistics after a level-up and grants the configured
    /// per-level increases to both maximum and current HP/MP.
    /// </summary>
    private async Task RefreshLevelUpStatsAsync(
        GameCharacter character,
        CancellationToken cancellationToken)
    {
        if (_account is null)
        {
            return;
        }

        try
        {
            var refreshedProjection =
                await _characterRuntimeProjections.ReadCalculatedStatsAsync(
                    _account.Id,
                    character.Id,
                    cancellationToken);
            if (refreshedProjection is null)
            {
                return;
            }

            ApplyLevelUpStats(
                character,
                CharacterLoadSnapshotHydrator.MapCalculatedStats(
                    refreshedProjection));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.WriteLine(
                $"[progression] level-up stat refresh deferred " +
                $"character={character.Name}: {ex.Message}");
        }
    }

    private void ApplyLevelUpStats(
        GameCharacter character,
        CharacterStats refreshedStats)
    {
        var previousLevel = character.CalculatedStats?.Level ??
            character.Level;
        lock (character.VitalsSync)
        {
            var currentHp = character.CurrentHp;
            var currentMp = character.CurrentMp;
            refreshedStats.ApplyTo(character);
            ApplyElementalPassiveStats(character, refreshedStats);
            var gainedLevels =
                CharacterLevelUpVitalGrowthPolicy.LevelsGained(
                    previousLevel,
                    refreshedStats.Level);
            character.CurrentHp =
                CharacterLevelUpVitalGrowthPolicy.IncreaseCurrentPool(
                    currentHp,
                    gainedLevels,
                    CharacterLevelUpVitalGrowthPolicy.HpPerLevel,
                    character.MaxHp);
            character.CurrentMp =
                CharacterLevelUpVitalGrowthPolicy.IncreaseCurrentPool(
                    currentMp,
                    gainedLevels,
                    CharacterLevelUpVitalGrowthPolicy.MpPerLevel,
                    character.MaxMp);
            character.MarkVitalsChanged();
        }
    }
}
