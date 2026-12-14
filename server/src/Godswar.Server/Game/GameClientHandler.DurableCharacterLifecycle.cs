using Godswar.Server.Application.Characters;
using Godswar.Server.Networking;
using Godswar.Server.Application.Commands;
using Godswar.Server.Networking.Secure;
using Godswar.Server.Packets;
using Godswar.Server.Protocol;
using Godswar.Server.State;

namespace Godswar.Server.Game;

internal sealed partial class GameClientHandler
{
    private readonly ICharacterLifecycleCommandExecutor?
        _characterLifecycleCommands;

    private async Task HandleCharacterCreateRequestAsync(
        GamePacket packet,
        GameCharacter character,
        CancellationToken cancellationToken)
    {
        if (!CharacterLifecycleCommandContract.IsValidCreateName(character.Name))
        {
            Console.WriteLine(
                $"[characters] create refused account={_account?.Id ?? 0}: invalid name");
            await _session.SendAsync(
                PacketBuilder.CreateRoleNameUnavailable(),
                cancellationToken,
                "CreateRoleInvalidName");
            return;
        }
        if (packet.ClientOperationId is { } operationId)
        {
            await HandleDurableCharacterCreateAsync(
                operationId,
                character,
                cancellationToken);
            return;
        }

        if (_session.IsSecure)
        {
            await RejectMissingLifecycleIdentityAsync(
                CommandFamily.CharacterCreate,
                "create",
                cancellationToken);
            return;
        }

        // A profile that routes lifecycle through the durable executor must
        // never also mutate the broad legacy store; the model checks pin this.
        // A raw client cannot name its own command, so the identity is derived
        // from the request: the durable executor stays the only writer, and a
        // retry of the same creation replays its receipt. Refusing here instead
        // is what made character creation impossible on a raw deployment.
        // A raw session cannot use the durable executor at all: its command
        // contract only trusts a secure transport
        // (CharacterLifecycleCommandContract.IsTrustedTransport), and the stock
        // client has no such transport, so every create was answered with
        // InvalidIntent and no character could ever be made. The raw profile
        // therefore falls through to the compatibility path, which is the same
        // store the profile used before lifecycle moved behind the executor.
        if (_characterLifecycleCommands is not null)
        {
            QuestFrameTrace.Append(
                $"[create] raw session uses the compatibility path " +
                $"name={character.Name} camp={character.Camp} " +
                $"profession={character.Profession}",
                []);
        }

        await HandleCompatibilityCharacterCreateAsync(
            character,
            cancellationToken);
    }

    private async Task HandleCharacterDeleteRequestAsync(
        GamePacket packet,
        string characterName,
        CancellationToken cancellationToken)
    {
        if (packet.ClientOperationId is { } operationId)
        {
            await HandleDurableCharacterDeleteAsync(
                operationId,
                characterName,
                cancellationToken);
            return;
        }

        if (_session.IsSecure)
        {
            await RejectMissingLifecycleIdentityAsync(
                CommandFamily.CharacterDelete,
                "delete",
                cancellationToken);
            return;
        }

        // Same rule as creation: the durable delete contract trusts only a secure
        // transport, so a raw session takes the compatibility path.
        if (_characterLifecycleCommands is not null)
        {
            QuestFrameTrace.Append(
                $"[delete] raw session uses the compatibility path name={characterName}",
                []);
        }

        await HandleCompatibilityCharacterDeleteAsync(
            characterName,
            cancellationToken);
    }

    private async Task HandleDurableCharacterCreateAsync(
        Guid operationId,
        GameCharacter character,
        CancellationToken cancellationToken)
    {
        if (_account is null)
        {
            return;
        }

        if (_characterLifecycleCommands is null ||
            operationId == Guid.Empty)
        {
            RecordLifecycleProviderUnavailable(
                CommandFamily.CharacterCreate,
                operationId,
                "secure transport or lifecycle provider is unavailable");
            return;
        }

        var command = new CharacterCreateCommand(
            operationId,
            CharacterLifecycleCommandContract.SingleCharacterSlot,
            character.Name,
            character.Gender,
            character.Camp,
            character.Profession,
            character.ZodiacType,
            character.Hair,
            character.Face,
            character.Faith)
        {
            RealmId = _processRealmId
        };
        CharacterLifecycleExecutionResult execution;
        try
        {
            execution = await _characterLifecycleCommands.ExecuteAsync(
                CharacterCreateCommandEnvelope.Create(
                    _account.Id,
                    LifecycleCorrelation(),
                    DateTimeOffset.UtcNow,
                    command),
                cancellationToken);
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            CommandMetrics.Record(
                CommandFamily.CharacterCreate,
                CommandIdentityStrength.ClientOperationId,
                CommandOutcome.Cancelled);
            throw;
        }
        catch (Exception exception)
        {
            RecordLifecycleProviderUnavailable(
                CommandFamily.CharacterCreate,
                operationId,
                exception.Message);
            return;
        }


        await CompleteDurableCharacterLifecycleAsync(
            operationId,
            CommandFamily.CharacterCreate,
            execution,
            cancellationToken);
    }

    private async Task HandleDurableCharacterDeleteAsync(
        Guid operationId,
        string characterName,
        CancellationToken cancellationToken)
    {
        if (_account is null)
        {
            return;
        }

        if (_characterLifecycleCommands is null ||
            operationId == Guid.Empty)
        {
            RecordLifecycleProviderUnavailable(
                CommandFamily.CharacterDelete,
                operationId,
                "secure transport or lifecycle provider is unavailable");
            return;
        }

        var command = new CharacterDeleteCommand(
            operationId,
            CharacterLifecycleCommandContract.SingleCharacterSlot,
            characterName,
            _character?.Id,
            _character?.LifecycleVersion)
        {
            RealmId = _processRealmId
        };
        CharacterLifecycleExecutionResult execution;
        try
        {
            execution = await _characterLifecycleCommands.ExecuteAsync(
                CharacterDeleteCommandEnvelope.Create(
                    _account.Id,
                    LifecycleCorrelation(),
                    DateTimeOffset.UtcNow,
                    command),
                cancellationToken);
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            CommandMetrics.Record(
                CommandFamily.CharacterDelete,
                CommandIdentityStrength.ClientOperationId,
                CommandOutcome.Cancelled);
            throw;
        }
        catch (Exception exception)
        {
            RecordLifecycleProviderUnavailable(
                CommandFamily.CharacterDelete,
                operationId,
                exception.Message);
            return;
        }

        await CompleteDurableCharacterLifecycleAsync(
            operationId,
            CommandFamily.CharacterDelete,
            execution,
            cancellationToken);
    }

    private async Task CompleteDurableCharacterLifecycleAsync(
        Guid operationId,
        CommandFamily family,
        CharacterLifecycleExecutionResult execution,
        CancellationToken cancellationToken)
    {
        if (_account is null ||
            !TryResolveLifecycleTerminal(
                execution,
                out var disposition,
                out var resultCode,
                out var revision,
                out var outcome))
        {
            RecordLifecycleProviderUnavailable(
                family,
                operationId,
                $"unresolved lifecycle result {execution.Disposition}");
            return;
        }

        var receipt = execution.Receipt;
        if (receipt is not null &&
            (receipt.Family != family ||
             receipt.AccountId != _account.Id ||
             receipt.RealmId != _processRealmId ||
             receipt.CharacterSlot !=
                CharacterLifecycleCommandContract
                    .SingleCharacterSlot))
        {
            RecordLifecycleProviderUnavailable(
                family,
                operationId,
                "receipt identity does not match the command");
            return;
        }

        CommandMetrics.Record(
            family,
            CommandIdentityStrength.ClientOperationId,
            outcome);

        if (!await RefreshCharacterSnapshotAsync(
                family == CommandFamily.CharacterCreate
                    ? "durable_create"
                    : "durable_delete",
                cancellationToken))
        {
            return;
        }

        if (execution.IsSuccess && receipt is not null)
        {
            var projectionMatches =
                family == CommandFamily.CharacterCreate
                    ? _character is not null &&
                      _character.Id == receipt.CharacterId &&
                      string.Equals(
                          _character.Name,
                          receipt.CharacterName,
                          StringComparison.Ordinal)
                    : _character is null;
            if (projectionMatches)
            {
                await _session.SendAsync(
                    family == CommandFamily.CharacterCreate
                        ? PacketBuilder.CreateRoleSuccess()
                        : PacketBuilder.DeleteRoleSuccess(),
                    cancellationToken,
                    family == CommandFamily.CharacterCreate
                        ? "DurableCreateRoleSuccess"
                        : "DurableDeleteRoleSuccess");
            }
            else
            {
                Console.WriteLine(
                    "[character] settled historical lifecycle receipt " +
                    $"against newer projection family={(ushort)family} " +
                    $"operationId={operationId}");
            }

            await SendCharacterPreviewAsync(cancellationToken);
        }
        else
        {
            if (family == CommandFamily.CharacterCreate &&
                receipt?.Status == CharacterLifecycleReceiptStatus.NameUnavailable)
            {
                await _session.SendAsync(PacketBuilder.CreateRoleNameUnavailable(), cancellationToken,
                    "DurableCreateRoleNameUnavailable");
            }
            else
            {
                // CHARNAMES: a 10002 right after the name-unavailable reply closes the client's
                // "Unavailable name" box, so only other failures resend the preview.
                await SendCharacterPreviewAsync(cancellationToken);
            }
        }

        // The secure result envelope is the secure transport's own acknowledgement;
        // a raw client has no such channel (`SendLegacyCommandResultAsync` refuses
        // one), and it already received the native success and its preview above.
        if (_session.IsSecure)
        {
            await _session.SendLegacyCommandResultAsync(
                new SecureLegacyCommandResult(
                    disposition,
                    (ushort)family,
                    resultCode,
                    revision,
                    operationId),
                cancellationToken);
        }
    }

    private async Task HandleCompatibilityCharacterCreateAsync(
        GameCharacter character,
        CancellationToken cancellationToken)
    {
        if (_account is null)
        {
            return;
        }

        CommandMetrics.RecordUnsupportedLegacyIdentity(
            CommandFamily.CharacterCreate);
        // MULTICHAR: with a slot limit above 1 an account that already has characters may create another until the
        // limit; at 1 the old rule stands (a loaded character means the single slot is taken).
        var slotLimit = Application.Characters.CharacterSlotLimits.Effective;
        if (slotLimit > 1 && _characterSnapshotLoaded && !_characterEntryCommitted &&
            !_session.IsSecure && _session.GatewayWorldAdmission is null)
        {
            if (_characterRoster.Count >= slotLimit)
            {
                CommandMetrics.Record(
                    CommandFamily.CharacterCreate,
                    CommandIdentityStrength.UnsupportedLegacyRetry,
                    CommandOutcome.PreconditionFailed);
                Console.WriteLine(
                    $"[characters] create refused account={_account.Id}: {_characterRoster.Count} of {slotLimit} slots used");
                await SendCreateRoleSlotsFullAsync(cancellationToken);
                return;
            }
        }
        else if (!_characterSnapshotLoaded ||
            _character is not null ||
            _characterLoadSnapshot is not null ||
            _characterSnapshotBootstrapPending)
        {
            CommandMetrics.Record(
                CommandFamily.CharacterCreate,
                CommandIdentityStrength.UnsupportedLegacyRetry,
                CommandOutcome.PreconditionFailed);
            RejectCharacterSnapshot(
                "create",
                _characterSnapshotLoaded
                    ? "slot_not_empty"
                    : "snapshot_not_loaded");
            return;
        }

        GameCharacter created;
        try
        {
            LegacyPersistenceMetrics.Record(
                LegacyPersistenceOperation.CreateCharacter);
            created = await _store.CreateCharacterAsync(
                _account.Id,
                _processRealmId,
                character,
                cancellationToken);
        }
        catch (CharacterNameUnavailableException)
        {
            CommandMetrics.Record(CommandFamily.CharacterCreate,
                CommandIdentityStrength.UnsupportedLegacyRetry, CommandOutcome.PreconditionFailed);
            await _session.SendAsync(PacketBuilder.CreateRoleNameUnavailable(), cancellationToken,
                "CreateRoleNameUnavailable");
            // CHARNAMES (25 Nov): no 10002 preview after the name-unavailable reply. The 2.51 client
            // closes its "Unavailable name" box when a 10002 follows (seen in the real client), and the
            // slot is still empty, so the BlankUser it already has stays right.
            return;
        }
        catch (CharacterSlotsFullException full) // MULTICHAR: the limit was reached meanwhile
        {
            CommandMetrics.Record(
                CommandFamily.CharacterCreate,
                CommandIdentityStrength.UnsupportedLegacyRetry,
                CommandOutcome.PreconditionFailed);
            Console.WriteLine(
                $"[characters] create refused account={_account.Id}: {full.Message}");
            await SendCreateRoleSlotsFullAsync(cancellationToken);
            return;
        }
        catch (CharacterSlotOccupiedException)
        {
            CommandMetrics.Record(
                CommandFamily.CharacterCreate,
                CommandIdentityStrength.UnsupportedLegacyRetry,
                CommandOutcome.PreconditionFailed);
            if (!await TryRefreshCharacterRosterAsync("compatibility_create_conflict", cancellationToken))
            {
                return;
            }
            await RefreshCharacterSnapshotAsync(
                "compatibility_create_conflict",
                cancellationToken);
            await SendCharacterPreviewAsync(cancellationToken);
            return;
        }

        // MULTICHAR: the new character joins the roster and becomes the selection (when there is a choice). With the
        // creation-order list (W42 mc1) it is the last row; whatever row the client highlights, its 10006 names the
        // character and SelectCharacterForEntryAsync switches to it.
        if (!await TryRefreshCharacterRosterAsync("compatibility_create", cancellationToken))
        {
            return;
        }
        if (HasCharacterChoice)
        {
            _selectedCharacterId = created.Id;
        }
        if (!await RefreshCharacterSnapshotAsync(
                "compatibility_create",
                cancellationToken))
        {
            return;
        }
        if (_character is null ||
            _character.Id != created.Id ||
            !string.Equals(
                _character.Name,
                created.Name,
                StringComparison.Ordinal))
        {
            RejectCharacterSnapshot(
                "create",
                "mutation_snapshot_mismatch");
            return;
        }

        CommandMetrics.Record(
            CommandFamily.CharacterCreate,
            CommandIdentityStrength.UnsupportedLegacyRetry,
            CommandOutcome.Accepted);
        Console.WriteLine(
            $"[game] created compatibility character {created.Name}");
        await _session.SendAsync(
            PacketBuilder.CreateRoleSuccess(),
            cancellationToken,
            "CreateRoleSuccess");
    }

    private async Task HandleCompatibilityCharacterDeleteAsync(
        string characterName,
        CancellationToken cancellationToken)
    {
        if (_account is null)
        {
            return;
        }

        CommandMetrics.RecordUnsupportedLegacyIdentity(
            CommandFamily.CharacterDelete);
        LegacyPersistenceMetrics.Record(
            LegacyPersistenceOperation.DeleteCharacter);
        var deleted = await _store.DeleteCharacterAsync(
            _account.Id,
            _processRealmId,
            characterName,
            cancellationToken);
        // MULTICHAR: the roster shrinks; a deleted selection falls back to the first one left in the list (mc1: creation order).
        if (!await TryRefreshCharacterRosterAsync("compatibility_delete", cancellationToken))
        {
            return;
        }
        if (!await RefreshCharacterSnapshotAsync(
                "compatibility_delete",
                cancellationToken))
        {
            return;
        }
        if (!deleted || (_characterRoster.Count == 0 && _character is not null))
        {
            CommandMetrics.Record(
                CommandFamily.CharacterDelete,
                CommandIdentityStrength.UnsupportedLegacyRetry,
                CommandOutcome.PreconditionFailed);
            await SendCharacterPreviewAsync(cancellationToken);
            return;
        }

        CommandMetrics.Record(
            CommandFamily.CharacterDelete,
            CommandIdentityStrength.UnsupportedLegacyRetry,
            CommandOutcome.Accepted);
        Console.WriteLine(
            $"[game] deleted compatibility character {characterName}");
        await _session.SendAsync(
            PacketBuilder.DeleteRoleSuccess(),
            cancellationToken,
            "DeleteRoleSuccess");
    }

    private CommandConnectionCorrelation LifecycleCorrelation() =>
        new(
            _commandConnectionId,
            _session.IsSecure
                ? CommandTransportKind.SecureTlsLegacy
                : CommandTransportKind.LegacyTcp);

    private void RecordLifecycleProviderUnavailable(
        CommandFamily family,
        Guid operationId,
        string reason)
    {
        CommandMetrics.Record(
            family,
            CommandIdentityStrength.ClientOperationId,
            CommandOutcome.ProviderUnavailable);
        Console.Error.WriteLine(
            "[character] durable lifecycle unresolved; operation " +
            $"remains pending family={(ushort)family} " +
            $"operationId={operationId}: {reason}");
    }

    private static bool TryResolveLifecycleTerminal(
        CharacterLifecycleExecutionResult execution,
        out SecureLegacyCommandDisposition disposition,
        out uint resultCode,
        out ulong revision,
        out CommandOutcome outcome)
    {
        disposition = SecureLegacyCommandDisposition.Rejected;
        resultCode = 0;
        revision = 0;
        outcome = CommandOutcome.ProviderUnavailable;

        if (execution.Receipt is { } receipt)
        {
            resultCode = (uint)receipt.Status;
            revision = checked((ulong)Math.Max(
                0,
                receipt.LifecycleVersion));
            disposition = receipt.Succeeded
                ? execution.Disposition switch
                {
                    CharacterLifecycleExecutionDisposition.Committed =>
                        SecureLegacyCommandDisposition.Applied,
                    CharacterLifecycleExecutionDisposition.Duplicate =>
                        SecureLegacyCommandDisposition.Replayed,
                    _ => SecureLegacyCommandDisposition.Rejected
                }
                : SecureLegacyCommandDisposition.Rejected;
            outcome = execution.Disposition switch
            {
                CharacterLifecycleExecutionDisposition.Committed =>
                    receipt.Succeeded
                        ? CommandOutcome.Accepted
                        : CommandOutcome.PreconditionFailed,
                CharacterLifecycleExecutionDisposition.Duplicate =>
                    CommandOutcome.Duplicate,
                CharacterLifecycleExecutionDisposition.TerminalRejected =>
                    CommandOutcome.PreconditionFailed,
                _ => CommandOutcome.ProviderUnavailable
            };
            return execution.Disposition is
                CharacterLifecycleExecutionDisposition.Committed or
                CharacterLifecycleExecutionDisposition.Duplicate or
                CharacterLifecycleExecutionDisposition.TerminalRejected;
        }

        switch (execution.Disposition)
        {
            case CharacterLifecycleExecutionDisposition
                .RequestHashConflict:
                disposition =
                    SecureLegacyCommandDisposition.Conflict;
                outcome = CommandOutcome.RequestHashConflict;
                return true;
            case CharacterLifecycleExecutionDisposition.InvalidIntent:
                outcome = CommandOutcome.InvalidIntent;
                return true;
            case CharacterLifecycleExecutionDisposition.AccountNotFound:
                outcome = CommandOutcome.PreconditionFailed;
                return true;
            default:
                return false;
        }
    }
}
