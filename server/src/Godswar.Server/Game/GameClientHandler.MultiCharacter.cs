using Godswar.Server.Application.Characters;
using Godswar.Server.Packets;
using Godswar.Server.Protocol;
using Godswar.Server.State;

namespace Godswar.Server.Game;

// MULTICHAR (the admin 26 Nov: "also allow multiple characters under one account").
// The 2.51 client has no slot ids: 10002 lists up to 4 records, 10003 creates (the server picks the slot), 10004
// deletes by name and 10006 enters the highlighted row's name. An account with zero or one active character keeps
// every old path byte for byte (no selection, account-scoped snapshot reads, BlankUser / CharacterPreview). With two
// or more, the session holds a selected character id: the first in the list (creation order) at login, then whatever 10006
// names. SelectedCharacterSnapshotReader turns every account-scoped snapshot read into a read of that character.
internal sealed partial class GameClientHandler
{
    private int? _selectedCharacterId;
    // ROLELIST-8: the login build of this session (from the legacy handoff); null = unknown.
    private uint? _clientBuild;
    private bool _characterEntryCommitted;
    private int? _reconnectPreparedForCharacterId;
    // True when a prepared recovery was dropped because another character was installed (any slot limit).
    private bool _reconnectRecoveryStale;
    private IReadOnlyList<CharacterRosterEntry> _characterRoster = [];

    private bool HasCharacterChoice => _characterRoster.Count > 1;

    /// <summary>Reloads the account's active characters and keeps or picks the selection.</summary>
    private async Task RefreshCharacterRosterAsync(CancellationToken cancellationToken)
    {
        if (_account is null)
        {
            _characterRoster = [];
            _selectedCharacterId = null;
            return;
        }

        var roster = await _store.GetCharacterRosterAsync(
            _account.Id,
            _processRealmId,
            cancellationToken);
        // ml7 (the admin 27 Nov): strict creation order; characters in another window are marked "(online)" instead (RoleList).
        _characterRoster = _session.IsSecure || _session.GatewayWorldAdmission is not null ? [] : roster;
        // The secure transport and gateway paths (no client uses them today) still run one character per account
        // (durable lifecycle on slot 0, gateway route by account): they keep the old account-scoped reads, so an
        // account with several characters is refused there (AmbiguousCharacterSlot) instead of mixing characters.
        if (roster.Count <= 1 ||
            _session.IsSecure ||
            _session.GatewayWorldAdmission is not null)
        {
            // One character or none: the old account-scoped read, unchanged.
            _selectedCharacterId = null;
            return;
        }

        if (_selectedCharacterId is not int selected ||
            !roster.Any(entry => entry.Id == selected))
        {
            _selectedCharacterId = roster[0].Id;
        }
    }

    /// <summary>RefreshCharacterRosterAsync for the create/delete paths: a database failure rejects like a snapshot.</summary>
    private async Task<bool> TryRefreshCharacterRosterAsync(string phase, CancellationToken cancellationToken)
    {
        try
        {
            await RefreshCharacterRosterAsync(cancellationToken);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Journey.SetError(ex);
            RejectCharacterSnapshot(phase, $"roster_{ex.GetType().Name}");
            return false;
        }
    }

    /// <summary>The full role list for an account with two or more characters, in roster order.</summary>
    private async Task SendRoleListAsync(CancellationToken cancellationToken)
    {
        var account = _account ?? throw new InvalidOperationException("No account.");
        var characters = await _store.GetCharactersAsync(
            account.Id,
            _processRealmId,
            cancellationToken);
        var byId = characters.ToDictionary(character => character.Id);
        var ordered = _characterRoster
            .Where(entry => byId.ContainsKey(entry.Id))
            .Select(entry => byId[entry.Id])
            .ToArray();
        // ROLELIST-8: the stock 4-record frame unless this session's login build is at least
        // account.list_full_min_build (and that rate is on) and more than 4 characters are allowed.
        var records = CharacterSlotLimits.ListRecordsFor(_clientBuild);
        var online = MultiLoginActive ? _registry.GetOtherClaimedAccountCharacters(account.Id, _session) : null;
        var packet = records > CharacterSlotLimits.StockClientListRecords
            ? PacketBuilder.RoleListFull(ordered, records, online)
            : PacketBuilder.RoleList(ordered, CharacterSlotLimits.StockClientListRecords, online);
        Console.WriteLine(
            $"[characters] role list account={account.Id} characters={ordered.Length} records={records} bytes={packet.Length} " +
            $"build={ClientBuildPolicy.Describe(_clientBuild)} " +
            $"selected={_selectedCharacterId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "-"}");
        await _session.SendAsync(packet, cancellationToken, "RoleList");
    }

    /// <summary>
    /// 10006 names the highlighted row. With a choice of characters, selects it (reloading the snapshot when it
    /// differs). Returns false when the name is not one of the account's active characters; the list is resent.
    /// With zero or one character the name is ignored, as before.
    /// </summary>
    private async Task<(bool Ok, bool Switched)> SelectCharacterForEntryAsync(
        GamePacket? packet,
        CancellationToken cancellationToken)
    {
        // A server-side re-entry (free revival) has no packet: it keeps the character already in play.
        if (_account is null || packet is null || !HasCharacterChoice)
        {
            return (true, false);
        }

        var name = PacketText.ReadFixedAscii(packet.Payload, 0, 32);
        var sameAsInPlay = _character is not null &&
            string.Equals(_character.Name, name, StringComparison.Ordinal);
        if ((_characterEntryCommitted || !IsCharacterSelectionLifecyclePhase) && !sameAsInPlay)
        {
            // A character that has started entering owns this session's checkpoint; it is never swapped
            // underneath it. The client only sends a new name from the character screen, so this is a forged or
            // out-of-order request: end the session like the other lifecycle guards.
            Console.WriteLine(
                $"[characters] enter refused account={_account.Id}: '{name}' after entry began");
            _session.Disconnect();
            return (false, false);
        }

        var entry = _characterRoster.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, name, StringComparison.Ordinal)) ??
            _characterRoster.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase));
        if (entry is null)
        {
            Console.WriteLine(
                $"[characters] enter refused account={_account.Id}: '{name}' is not one of its characters");
            await SendRoleListAsync(cancellationToken);
            return (false, false);
        }

        if (_selectedCharacterId == entry.Id && _character?.Id == entry.Id)
        {
            return (true, false);
        }

        Console.WriteLine(
            $"[characters] selected account={_account.Id} character={entry.Id} ({entry.Name}) slot={entry.Slot}");
        _selectedCharacterId = entry.Id;
        // The login prepared these for the previously selected character; prepare them again for this one.
        _pendingInstanceReconnect = null;
        _unavailableInstanceReconnectMap = null;
        _positionDirty = false;
        return (true, true);
    }

    private async Task SendCreateRoleSlotsFullAsync(CancellationToken cancellationToken)
    {
        // 10164 code 4 = OnlyOneRole "You can only create a character now" (exe 0x4eb45f -> ShowCreateMsg(5)).
        // Like the name-unavailable reply, no 10002 follows: it would close the box.
        await _session.SendAsync(
            PacketBuilder.CreateRoleSlotsFull(),
            cancellationToken,
            "CreateRoleSlotsFull");
    }
}
