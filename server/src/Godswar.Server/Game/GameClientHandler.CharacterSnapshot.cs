using Godswar.Server.Application.Characters;

namespace Godswar.Server.Game;

internal sealed partial class GameClientHandler
{
    private async Task<bool> RefreshCharacterSnapshotAsync(
        string phase,
        CancellationToken cancellationToken)
    {
        if (_account is null)
        {
            _characterLoadSnapshot = null;
            _character = null;
            _characterSnapshotLoaded = false;
            _characterSnapshotBootstrapPending = false;
            return false;
        }

        var hadOwnership =
            TryCaptureCurrentPlayerOwnership(out var ownership);
        if (string.Equals(phase, "login", StringComparison.Ordinal))
        {
            // EXPIRY (b03): expired items of every character of the account
            // go before the snapshot is read, so the client never sees them.
            await Godswar.Server.Infrastructure.Inventory.ItemExpiryRuntime
                .PurgeAccountAsync(
                    _account.Id,
                    cancellationToken,
                    skipCharacterIds: MultiLoginActive
                        ? _registry.GetOtherClaimedAccountCharacters(_account.Id, _session).ToArray()
                        : null);
        }
        else if (string.Equals(phase, "enter", StringComparison.Ordinal) &&
                 MultiLoginActive &&
                 (_selectedCharacterId ?? _character?.Id) is int entering and > 0)
        {
            // MULTILOGIN H2: the character skipped at login (it was in play in another window) is purged here.
            await Godswar.Server.Infrastructure.Inventory.ItemExpiryRuntime
                .PurgeCharacterAsync(_account.Id, entering, cancellationToken);
        }
        try
        {
            if (string.Equals(phase, "login", StringComparison.Ordinal))
            {
                // MULTICHAR: the account's characters and the default selection (the first in the list: mc1, creation order).
                await RefreshCharacterRosterAsync(cancellationToken);
            }
            var accountSnapshot = await _characterSnapshots.ReadAsync(
                _account.Id,
                _processRealmId,
                cancellationToken);
            if (accountSnapshot.RealmId != _processRealmId)
            {
                throw new CharacterSnapshotUnavailableException(
                    CharacterSnapshotFailureReason.InvalidData,
                    "The character snapshot belongs to another realm.");
            }
            if (hadOwnership &&
                !RevalidateCurrentPlayerOwnership(ownership))
            {
                return false;
            }

            var hydrated =
                CharacterLoadSnapshotHydrator.Hydrate(accountSnapshot);
            if (hydrated is not null)
            {
                InstallUpdatedCharacter(hydrated.Character);
                hydrated = hydrated with
                {
                    Character = _character ??
                        throw new InvalidDataException(
                            "The hydrated character was not installed.")
                };
            }
            else
            {
                _character = null;
            }

            if (hydrated is not null)
            {
                CaptureOfflinePrizeBaseline(hydrated.Character); // F-131 offline prize
            }

            _characterLoadSnapshot = hydrated;
            _characterSnapshotLoaded = true;
            _characterSnapshotBootstrapPending = hydrated is not null;
            if (hydrated is not null)
            {
                // The per-day quest counters live in their own table, so they are
                // read here - before any accept gate can be asked - rather than
                // with the character row. This is what makes a restart not reset
                // them: the gate reads what the last session wrote.
                await LoadQuestDailyCompletionsAsync(cancellationToken);
                _registry.UpdateActivePetHealingRuntime(
                    _session,
                    hydrated.Pets);
            }
            ResetPlayerMovementEcs();
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (CharacterSnapshotUnavailableException ex)
        {
            Journey.SetError(ex); // W6A: keep the reason for the health record
            RejectCharacterSnapshot(
                phase,
                CharacterSnapshotMetrics.ReasonCode(ex.Reason));
            return false;
        }
        catch (Exception ex)
        {
            Journey.SetError(ex); // W6A
            RejectCharacterSnapshot(
                phase,
                $"unexpected_{ex.GetType().Name}");
            return false;
        }
    }

    private void RejectCharacterSnapshot(
        string phase,
        string reason)
    {
        _characterLoadSnapshot = null;
        _character = null;
        _characterSnapshotLoaded = false;
        _characterSnapshotBootstrapPending = false;
        Journey.Refuse("character_load:" + phase + ":" + reason); // W6A
        Console.Error.WriteLine(
            $"[character-snapshot] rejected phase={phase} reason={reason}");
        _session.Disconnect();
    }
}
