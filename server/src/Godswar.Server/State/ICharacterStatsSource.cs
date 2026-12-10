namespace Godswar.Server.State;

// CHAR-STATS: the server's own offline stat calculation (PostgresGameStore.GetCharacterStatsAsync), read-only.
// A separate interface so the operator /admin/character/stats route can reach it without widening IGameStore.
internal interface ICharacterStatsSource
{
    Task<CharacterStats?> GetCharacterStatsAsync(
        int accountId,
        int characterId,
        CancellationToken cancellationToken = default);

    /// <summary>MONSTER-WORKBENCH: the same calculation for a made-up build (read-only; see PostgresGameStore.CharacterStatsPreview).</summary>
    Task<CharacterStats?> PreviewCharacterStatsAsync(
        int accountId,
        int characterId,
        System.Text.Json.Nodes.JsonObject build,
        CancellationToken cancellationToken = default) => Task.FromResult<CharacterStats?>(null);
}
