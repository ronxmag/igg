using Godswar.Server.Application.Characters;
using Godswar.Server.Application.Coordination;
using Godswar.Server.State;

namespace Godswar.Server.Game;

internal sealed partial class GameClientHandler
{
    private static readonly TimeSpan CheckpointFinalizationTimeout =
        TimeSpan.FromSeconds(10);
    private readonly ICharacterCheckpointCoordinator?
        _characterCheckpoints;
    private readonly IPlayerCoordinationLeaseIssuer?
        _playerCoordination;
    private IPlayerCoordinationLease? _playerCoordinationLease;
    private bool _checkpointOwnershipAcquired;

    private async Task<bool> EnsureCheckpointOwnershipAsync(
        CancellationToken cancellationToken)
    {
        if (_characterCheckpoints is null)
        {
            return true;
        }
        if (_checkpointOwnershipAcquired)
        {
            if (TryCaptureCurrentPlayerOwnership(out _))
            {
                return true;
            }

            _session.Disconnect();
            return false;
        }
        if (_account is null || _character is null)
        {
            return false;
        }

        var accountId = _account.Id;
        var characterId = _character.Id;
        using var acquisitionScope =
            await _registry.EnterAccountCheckpointAcquisitionAsync(
                accountId,
                _session,
                cancellationToken);
        if (acquisitionScope is null)
        {
            _session.Disconnect();
            return false;
        }
        if (!_registry.IsCharacterClaimConsistent(accountId, _session, characterId))
        {
            // MULTILOGIN: the 10006 claim and the character taking the checkpoint must be the same, and no other
            // window of the account may hold it.
            Console.WriteLine(
                $"[multilogin] checkpoint refused account={accountId} character={characterId}: claim mismatch");
            _session.Disconnect();
            return false;
        }

        var ownership = await _characterCheckpoints.AcquireAsync(
            accountId,
            characterId,
            _commandConnectionId,
            cancellationToken);
        if (!acquisitionScope.IsCurrent)
        {
            if (ownership is { } staleOwnership)
            {
                await ReleaseCheckpointOwnershipAsync(
                    accountId,
                    characterId,
                    staleOwnership.Owner,
                    CancellationToken.None);
            }
            _session.Disconnect();
            return false;
        }
        if (ownership is null)
        {
            RejectCharacterSnapshot(
                "enter",
                "checkpoint_character_not_found");
            return false;
        }

        try
        {
            await RecoverLegacyInstanceStateBeforeSnapshotAsync(
                accountId,
                characterId,
                ownership.Value.Owner,
                cancellationToken);
            if (!await RefreshCharacterSnapshotAsync(
                    "checkpoint-owner",
                    cancellationToken) ||
                !acquisitionScope.IsCurrent ||
                _character is null ||
                _character.Id != characterId)
            {
                await ReleaseCheckpointOwnershipAsync(
                    accountId,
                    characterId,
                    ownership.Value.Owner,
                    CancellationToken.None);
                return false;
            }

            if (_character.PositionRevision !=
                    ownership.Value.PositionRevision ||
                _character.VitalsRevision !=
                    ownership.Value.VitalsRevision)
            {
                await ReleaseCheckpointOwnershipAsync(
                    accountId,
                    characterId,
                    ownership.Value.Owner,
                    CancellationToken.None);
                RejectCharacterSnapshot(
                    "enter",
                    "checkpoint_revision_mismatch");
                return false;
            }

            if (!acquisitionScope.IsCurrent)
            {
                await ReleaseCheckpointOwnershipAsync(
                    accountId,
                    characterId,
                    ownership.Value.Owner,
                    CancellationToken.None);
                _session.Disconnect();
                return false;
            }

            _character.CheckpointOwnerId =
                ownership.Value.Owner.OwnerId;
            _character.CheckpointOwnerGeneration =
                ownership.Value.Owner.Generation;
            var playerOwnership = new PlayerOwnershipFence(
                ownership.Value.Owner.OwnerId,
                ownership.Value.Owner.Generation);
            if (_playerCoordination?.IsEnabled == true)
            {
                if (!TryResolveCoordinatedRoute(
                        _character.CurrentMap,
                        out var route,
                        requireInitialGatewayRoute: true))
                {
                    await ReleaseCheckpointOwnershipAsync(
                        accountId,
                        characterId,
                        ownership.Value.Owner,
                        CancellationToken.None);
                    _session.Disconnect();
                    return false;
                }

                _playerCoordinationLease =
                    await _playerCoordination.AcquireAsync(
                        accountId,
                        characterId,
                        playerOwnership,
                        route,
                        _session.Disconnect,
                        cancellationToken);
                if (_playerCoordinationLease is null)
                {
                    await ReleaseCheckpointOwnershipAsync(
                        accountId,
                        characterId,
                        ownership.Value.Owner,
                        CancellationToken.None);
                    _session.Disconnect();
                    return false;
                }

                await _accountPresence.MarkAccountPlayerOnlineAsync(
                    accountId,
                    _playerCoordinationLease.LeaseToken,
                    cancellationToken);
                if (!await _playerCoordinationLease.PublishEnteringAsync(
                        route,
                        cancellationToken))
                {
                    await ReleasePlayerCoordinationLeaseAsync();
                    await ReleaseCheckpointOwnershipAsync(
                        accountId,
                        characterId,
                        ownership.Value.Owner,
                        CancellationToken.None);
                    _session.Disconnect();
                    return false;
                }
            }
            if (!_registry.TryBindAccountSessionOwnership(
                    accountId,
                    _session,
                    playerOwnership))
            {
                await ReleasePlayerCoordinationLeaseAsync();
                await ReleaseCheckpointOwnershipAsync(
                    accountId,
                    characterId,
                    ownership.Value.Owner,
                    CancellationToken.None);
                RejectLostPlayerOwnership();
                return false;
            }

            _checkpointOwnershipAcquired = true;
            return true;
        }
        catch
        {
            await ReleasePlayerCoordinationLeaseAsync();
            await ReleaseCheckpointOwnershipAsync(
                accountId,
                characterId,
                ownership.Value.Owner,
                CancellationToken.None);
            throw;
        }
    }

    private async Task<bool> PersistPositionCheckpointAsync(
        GameCharacter character,
        bool force,
        CancellationToken cancellationToken) =>
        await PersistPositionCheckpointAsync(
            character,
            character.CurrentMap,
            character.PositionX,
            character.PositionZ,
            character.PositionRevision,
            force,
            cancellationToken);

    private async Task<bool> PersistPositionCheckpointAsync(
        GameCharacter character,
        byte mapId,
        float positionX,
        float positionZ,
        long revision,
        bool force,
        CancellationToken cancellationToken)
    {
        var accountId = _account?.Id ?? character.AccountId;
        if (_characterCheckpoints is null)
        {
            if (!AllowLegacyPlayerMutationFallback(
                    "save_character_position"))
            {
                return false;
            }

            LegacyPersistenceMetrics.Record(
                LegacyPersistenceOperation.SaveCharacterPosition);
            await _store.SaveCharacterPositionAsync(
                accountId,
                character.Id,
                mapId,
                positionX,
                positionZ,
                cancellationToken);
            return true;
        }
        if (revision <= 0)
        {
            return true;
        }

        var checkpoint = new CharacterPositionCheckpoint(
            accountId,
            character.Id,
            GetCheckpointOwner(character),
            mapId,
            positionX,
            positionZ,
            revision);
        if (force)
        {
            var result = await _characterCheckpoints.FlushThroughAsync(
                checkpoint,
                cancellationToken);
            return RequireSatisfied(result, revision, "position");
        }

        return AcceptEnqueue(
            _characterCheckpoints.TryEnqueue(checkpoint),
            "position");
    }

    private async Task<bool> PersistVitalsCheckpointAsync(
        GameCharacter character,
        bool force,
        CancellationToken cancellationToken)
    {
        int currentHp;
        int currentMp;
        long revision;
        while (true)
        {
            Task<bool>? pendingResolution;
            lock (character.VitalsSync)
            {
                pendingResolution = character.PendingPotionUse is { HoldsCheckpoints: true } pending
                    ? pending.Resolution : null;
                if (pendingResolution is null)
                {
                    currentHp = character.CurrentHp;
                    currentMp = character.CurrentMp;
                    revision = character.VitalsRevision;
                    break;
                }
            }
            if (!force) return true; // Deferred to the pending use's final current-vitals flush.
            if (!await pendingResolution.WaitAsync(cancellationToken))
                throw new InvalidOperationException("Potion vitals settlement remains unresolved; checkpoint refused.");
        }

        var accountId = _account?.Id ?? character.AccountId;
        if (_characterCheckpoints is null)
        {
            if (!AllowLegacyPlayerMutationFallback(
                    "save_character_vitals"))
            {
                return false;
            }

            LegacyPersistenceMetrics.Record(
                LegacyPersistenceOperation.SaveCharacterVitals);
            await _store.SaveCharacterVitalsAsync(
                accountId,
                character.Id,
                currentHp,
                currentMp,
                revision,
                cancellationToken);
            return true;
        }
        if (revision <= 0)
        {
            return true;
        }

        var checkpoint = new CharacterVitalsCheckpoint(
            accountId,
            character.Id,
            GetCheckpointOwner(character),
            currentHp,
            currentMp,
            revision);
        if (force)
        {
            var result = await _characterCheckpoints.FlushThroughAsync(
                checkpoint,
                cancellationToken);
            return RequireSatisfied(result, revision, "vitals");
        }

        return AcceptEnqueue(
            _characterCheckpoints.TryEnqueue(checkpoint),
            "vitals");
    }

    private async Task<bool> PersistRelocationCheckpointAsync(
        byte mapId,
        float positionX,
        float positionZ,
        CancellationToken cancellationToken)
    {
        if (_character is null)
        {
            return false;
        }

        var revision = _character.MarkPositionChanged();
        return await PersistPositionCheckpointAsync(
            _character,
            mapId,
            positionX,
            positionZ,
            revision,
            force: true,
            cancellationToken);
    }

    private async Task FinalizeCheckpointOwnershipAsync()
    {
        var character = _character;
        if (character is null)
        {
            await ReleasePlayerCoordinationLeaseAsync();
            return;
        }

        // W14: a session that never took checkpoint ownership (it ended on the character
        // screen, or its world entry was refused, or its ownership was released or lost)
        // may not write a checkpoint: an unfenced write could overwrite another owner. The
        // old forced flush threw "no active checkpoint owner" here, so skipping it loses
        // nothing it could have saved. The legacy path (no coordinator) needs no owner and
        // still flushes as before.
        if (_characterCheckpoints is not null &&
            !_checkpointOwnershipAcquired)
        {
            if (TryGetCheckpointOwner(character, out _))
            {
                Console.Error.WriteLine(
                    "[checkpoint] final flush skipped: owner fence present " +
                    $"without acquired ownership character={character.Id}");
            }
            await ReleasePlayerCoordinationLeaseAsync();
            return;
        }
        if (_characterCheckpoints is not null &&
            !TryGetCheckpointOwner(character, out _))
        {
            // W14: ownership was taken but the fence is gone. The final writes cannot be
            // fenced, so they are refused; say so loudly, since this can lose the last
            // position and HP/MP.
            Console.Error.WriteLine(
                "[checkpoint] final flush impossible: owned session lost its owner " +
                $"fence character={character.Id}");
        }

        using var flushDeadline = new CancellationTokenSource(
            CheckpointFinalizationTimeout);
        await Task.WhenAll(
            FlushFinalPositionAsync(
                character,
                flushDeadline.Token),
            FlushFinalVitalsAsync(
                character,
                flushDeadline.Token));

        await ReleasePlayerCoordinationLeaseAsync();

        if (_checkpointOwnershipAcquired &&
            TryGetCheckpointOwner(character, out var owner))
        {
            using var releaseDeadline =
                new CancellationTokenSource(
                    CheckpointFinalizationTimeout);
            try
            {
                await ReleaseCheckpointOwnershipAsync(
                    _account?.Id ?? character.AccountId,
                    character.Id,
                    owner,
                    releaseDeadline.Token);
            }
            catch (Exception error)
            {
                Console.WriteLine(
                    "[checkpoint] owner release failed " +
                    $"reason={error.GetType().Name} " + // W15: the status says which barrier refused
                    $"detail={error.Message}");
            }
        }
    }

    private async Task FlushFinalPositionAsync(
        GameCharacter character,
        CancellationToken cancellationToken)
    {
        try
        {
            await PersistPositionCheckpointAsync(
                character,
                force: true,
                cancellationToken);
        }
        catch (Exception error)
        {
            Console.WriteLine(
                "[checkpoint] final position flush failed " +
                $"reason={error.GetType().Name} " + // W15: the status says which barrier refused
                $"detail={error.Message}");
        }
    }

    private async Task FlushFinalVitalsAsync(
        GameCharacter character,
        CancellationToken cancellationToken)
    {
        try
        {
            await PersistVitalsCheckpointAsync(
                character,
                force: true,
                cancellationToken);
        }
        catch (Exception error)
        {
            Console.WriteLine(
                "[checkpoint] final vitals flush failed " +
                $"reason={error.GetType().Name} " + // W15: the status says which barrier refused
                $"detail={error.Message}");
        }
    }

    private async Task ReleaseCheckpointOwnershipAsync(
        int accountId,
        int characterId,
        PlayerOwnershipFence owner,
        CancellationToken cancellationToken)
    {
        if (_characterCheckpoints is null)
        {
            return;
        }

        var status = await _characterCheckpoints.ReleaseAsync(
            accountId,
            characterId,
            owner,
            cancellationToken);
        if (status is CharacterCheckpointReleaseStatus.Released or
            CharacterCheckpointReleaseStatus.AlreadyReleased or
            CharacterCheckpointReleaseStatus.OwnershipLost)
        {
            _checkpointOwnershipAcquired = false;
            if (_character is { } character &&
                character.Id == characterId &&
                character.CheckpointOwnerId == owner.OwnerId &&
                character.CheckpointOwnerGeneration ==
                    owner.Generation)
            {
                character.CheckpointOwnerId = Guid.Empty;
                character.CheckpointOwnerGeneration = 0;
            }
            return;
        }

        throw new InvalidOperationException(
            "The checkpoint owner could not be released because the " +
            "character no longer exists.");
    }

    private bool AcceptEnqueue(
        CharacterCheckpointEnqueueResult result,
        string facet)
    {
        if (result.Status is
                CharacterCheckpointEnqueueStatus.Accepted or
                CharacterCheckpointEnqueueStatus.Coalesced or
                CharacterCheckpointEnqueueStatus.IgnoredStale)
        {
            return true;
        }
        if (result.Status ==
            CharacterCheckpointEnqueueStatus.OwnershipLost)
        {
            _session.Disconnect();
        }
        if (result.Status is
                CharacterCheckpointEnqueueStatus.RevisionConflict or
                CharacterCheckpointEnqueueStatus.OwnershipLost)
        {
            throw new InvalidOperationException(
                $"The {facet} checkpoint was rejected: {result.Status}.");
        }

        Console.WriteLine(
            $"[checkpoint] {facet} deferred reason={result.Status}");
        return false;
    }

    private static bool RequireSatisfied(
        CharacterCheckpointWriteResult result,
        long revision,
        string facet)
    {
        if (result.Satisfies(revision))
        {
            return true;
        }

        throw new InvalidOperationException(
            $"The {facet} checkpoint barrier was rejected: " +
            $"{result.Status}.");
    }

    private static PlayerOwnershipFence GetCheckpointOwner(
        GameCharacter character)
    {
        if (!TryGetCheckpointOwner(character, out var owner))
        {
            throw new InvalidOperationException(
                "The character has no active checkpoint owner.");
        }
        return owner;
    }

    private static bool TryGetCheckpointOwner(
        GameCharacter character,
        out PlayerOwnershipFence owner)
    {
        owner = new PlayerOwnershipFence(
            character.CheckpointOwnerId,
            character.CheckpointOwnerGeneration);
        return character.CheckpointOwnerId != Guid.Empty &&
               character.CheckpointOwnerGeneration > 0;
    }
}
