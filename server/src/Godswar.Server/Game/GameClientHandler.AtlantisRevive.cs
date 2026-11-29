using Godswar.Server.Domain.World.Instances;

namespace Godswar.Server.Game;

internal sealed partial class GameClientHandler
{
    /// <summary>
    /// Revives an admitted Atlantis member at the run's configured arrival,
    /// rather than falling through to the saved capital position.
    /// </summary>
    private async Task<bool> TryHandleAtlantisReviveAsync(
        CancellationToken cancellationToken)
    {
        if (_character is null ||
            _character.CurrentMap !=
                DynamicDungeonContentMapPolicy.AtlantisPortalMapId)
        {
            return false;
        }

        if (!_registry.TryReviveAtlantisPlayer(
                _session,
                out var instanceId,
                out var entranceX,
                out var entranceZ,
                out var lifeRevision))
        {
            Console.WriteLine(
                $"[atlantis] revive refused character={_character.Name} " +
                $"map={_character.CurrentMap}");
            return true;
        }

        try
        {
            var outcome = await TryBeginSameMapSceneTransitionAsync(
                entranceX,
                entranceZ,
                "atlantis-revive",
                () => _registry.IsSessionInWorldInstance(
                          _session,
                          instanceId) &&
                      _registry.TryGetPlayerLifeRevision(
                          _session,
                          out var currentLife) &&
                      currentLife == lifeRevision,
                cancellationToken,
                publishRevivalVitals: true);
            Console.WriteLine(
                "[atlantis] free revive character=" +
                $"{_character.Name} instance={instanceId} " +
                $"arrival={entranceX:F2},{entranceZ:F2} " +
                $"life={lifeRevision} outcome={outcome}");
            if (outcome == SceneTransitionOutcome.RejectedWithoutRelocation)
            {
                _session.Disconnect();
            }
        }
        catch
        {
            _session.Disconnect();
            throw;
        }

        return true;
    }
}
