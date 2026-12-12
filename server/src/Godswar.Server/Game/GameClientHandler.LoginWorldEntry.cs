using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using Godswar.Server.Application.Accounts;
using Godswar.Server.Application.Commands;
using Godswar.Server.Application.Pets;
using Godswar.Server.Application.World;
using Godswar.Server.Application.WorldInstances;
using Godswar.Server.Domain.World.Content;
using Godswar.Server.Networking;
using Godswar.Server.Operations;
using Godswar.Server.Packets;
using Godswar.Server.Protocol;
using Godswar.Server.State;

namespace Godswar.Server.Game;

internal sealed partial class GameClientHandler
{
    // LOGINFIX: set when this session entered through the legacy game login; its end re-issues a reconnect grace.
    private bool _legacyHandoffAdmitted;

    private async Task HandleGameLoginAsync(GamePacket packet, CancellationToken cancellationToken)
    {
        ClearForgeSelection();
        ClearGearEnhancerSelection();
        Journey.Attempted = true; // W6A
        Journey.Mark("game_login");
        if (_account is not null)
        {
            _session.Disconnect();
            return;
        }

        var username = await ResolveGameLoginUsernameAsync(
            packet,
            cancellationToken);
        if (string.IsNullOrWhiteSpace(username))
        {
            _session.Disconnect();
            return;
        }
        var boundPrincipal = _session.BoundGamePrincipal;
        if (boundPrincipal is not null)
        {
            if (!string.Equals(
                    username,
                    boundPrincipal.Username,
                    StringComparison.OrdinalIgnoreCase))
            {
                _session.Disconnect();
                return;
            }

            _account = await _accountDirectory.FindAccountByIdAsync(
                boundPrincipal.AccountId,
                cancellationToken);
            if (_account is null ||
                !string.Equals(
                    _account.Username,
                    boundPrincipal.Username,
                    StringComparison.Ordinal))
            {
                _session.Disconnect();
                return;
            }
        }
        else
        {
            if (_session.IsSecure ||
                _legacyAuthenticationAccess is null)
            {
                ServerProfileMetrics
                    .RecordLegacyAuthenticationAttempt(
                        "game",
                        "blocked");
                Console.Error.WriteLine(
                    "[security] rejected legacy authentication " +
                    "endpoint=game reason=profile");
                _session.Disconnect();
                return;
            }

            ServerProfileMetrics
                .RecordLegacyAuthenticationAttempt(
                    "game",
                    "allowed");
            _account = await _accountDirectory.FindAccountByUsernameAsync(
                username,
                cancellationToken);
            if (_account is null)
            {
                Journey.Refuse("unknown_account"); // W6A
                _session.Disconnect();
                return;
            }

            // LOGINFIX: this packet has no password or ticket. Require a
            // password login for this account from this address on the
            // login port within the last two minutes (used up here).
            if (LegacyGameLoginHandoff.Enabled &&
                !await LegacyGameLoginHandoff.TryConsumeAsync( // ROUND-SHAREDHANDOFF: only for this worker's realm
                    _account.Id,
                    _processRealmId.Value,
                    _session.RemoteEndPoint,
                    cancellationToken))
            {
                Console.Error.WriteLine(
                    "[security] legacy game login refused (no password login from this address) " +
                    $"account={_account.Id} remote={LegacyGameLoginHandoff.AddressOf(_session.RemoteEndPoint) ?? "unknown"}");
                Journey.AccountId = _account.Id; // W6A
                Journey.Refuse("no_password_login");
                _account = null;
                _session.Disconnect();
                return;
            }

            // ROLELIST-8: the login build the login port read, carried with the handoff (null = unknown -> stock list).
            _clientBuild = LegacyGameLoginHandoff.TakeClientBuild(
                _account.Id,
                _processRealmId.Value,
                _session.RemoteEndPoint);
            Console.WriteLine(
                $"[security] legacy game login admitted account={_account.Id} client-build={ClientBuildPolicy.Describe(_clientBuild)} " +
                $"remote={LegacyGameLoginHandoff.AddressOf(_session.RemoteEndPoint) ?? "unknown"} handoff={(LegacyGameLoginHandoff.Enabled ? "checked" : "off")}");
            _legacyHandoffAdmitted = true;
            _session.MarkAuthenticated();
        }
        // ROUND2: a banned account (accounts.status <> 0) cannot enter.
        if (await Application.Operators.OperatorControls.IsAccountBlockedAsync(
                _account.Id,
                cancellationToken))
        {
            Console.WriteLine(
                $"[operator] login refused (banned) endpoint=game account={_account.Id}");
            Journey.AccountId = _account.Id; // W6A
            Journey.Refuse("banned");
            _session.Disconnect();
            return;
        }
        var hasGatewayAdmission =
            _session.GatewayWorldAdmission is not null;
        if (hasGatewayAdmission &&
            (!await RefreshCharacterSnapshotAsync(
                 "login",
                 cancellationToken) ||
             !ValidateGatewayAdmission()))
        {
            _session.Disconnect();
            return;
        }

        // MULTILOGIN: switch on = join the account's windows (newer wins only when the window cap is reached);
        // switch off = the old rule, this session replaces every other session of the account.
        var replacement = MultiLoginActive
            ? _registry.AdmitAccountSessionAndDetachOverflow(
                _account.Id,
                _session,
                MultiLoginRates.MaximumSessions)
            : _registry.ReplaceAccountSessionAndDetachWorld(
                _account.Id,
                _session);
        _accountSessionRegistered = true;
        if (MultiLoginActive && replacement.All.Count > 0)
        {
            Console.WriteLine(
                $"[multilogin] window limit reached account={_account.Id}: closing {replacement.All.Count} oldest window(s)");
        }
        var replacedSession = replacement.ReplacedSession;
        if (replacedSession is not null && replacement.All.Count == 1)
        {
            replacedSession.EndHint ??= "replaced"; // W6A
            replacedSession.Disconnect();
            await PublishReplacedWorldRemovalAsync(
                replacement.DetachedWorld);
            if (_session.AllowsPayloadDiagnostics)
            {
                Console.WriteLine(
                    $"[game] replacing stale session account={_account.Username}");
            }
            try
            {
                await _registry.FinishProgressionBoostOnlineSessionAsync(
                    replacedSession,
                    DateTimeOffset.UtcNow,
                    CancellationToken.None);
            }
            catch (Exception ex)
            {
                // A reconciliation checkpoint bounds any lost duration. A
                // transient persistence failure must never reject the new
                // account session or reproduce the switch-login crash.
                Console.WriteLine(
                    _session.AllowsPayloadDiagnostics
                        ? $"[status] stale-session boost tail deferred account={_account.Username}: {ex.Message}"
                        : "[status] stale-session boost tail deferred");
            }
        }
        else if (replacement.All.Count > 1)
        {
            await EndReplacedAccountSessionsAsync(replacement);
        }
        if (!hasGatewayAdmission)
        {
            if (!await RefreshCharacterSnapshotAsync(
                    "login",
                    cancellationToken))
            {
                return;
            }

            PrepareUnavailableInstanceReconnectRecovery();
        }
        if (!_registry.IsCurrentAccountSession(
                _account.Id,
                _session))
        {
            _session.Disconnect();
            return;
        }

        // W14: the legacy accounts.login_status projection is set here, when the game session (the
        // character screen) is registered, and cleared by this session's teardown. The login server
        // (6999) no longer sets it, so a login that never reaches the game port leaves no stale flag.
        await MarkAccountOnlineForSessionAsync(cancellationToken); // MULTILOGIN H1: under the account's presence gate

        if (_session.AllowsPayloadDiagnostics)
        {
            Console.WriteLine($"[game] accepted {_account.Username}");
        }

        // ENDGAME: the login manifest names map 41's MD5 by the Isles switch at this moment; remember which one this
        // client got, so a switch flipped on later asks the player to log in again instead of a "Map data missing!" exit.
        _titanIslesManifest = TitanIslesPolicy.IsOpen;
        _hemlockIsleManifest = HemlockIslePolicy.IsOpen; // HEMLOCK: map 43's MD5 by its switch, the same way
        await _session.SendAsync(PacketBuilder.AfterLogin(_titanIslesManifest, _hemlockIsleManifest), cancellationToken,
            "AfterLogin");
        await SendCharacterPreviewAsync(cancellationToken);
        Journey.AccountId = _account.Id; // W6A
        Journey.Mark("character_screen");
    }

    private async Task SendCharacterPreviewAsync(CancellationToken cancellationToken)
    {
        ClearForgeSelection();
        ClearGearEnhancerSelection();
        if (_account is null)
        {
            await _session.SendAsync(PacketBuilder.BlankUser(), cancellationToken, "BlankUser");
            return;
        }

        if (!_characterSnapshotLoaded)
        {
            RejectCharacterSnapshot(
                "preview",
                "snapshot_not_loaded");
            return;
        }

        if (HasCharacterChoice) // MULTICHAR: two or more characters -> the full role list
        {
            await SendRoleListAsync(cancellationToken);
            return;
        }

        await _session.SendAsync(
            _character is null ? PacketBuilder.BlankUser() : PacketBuilder.CharacterPreview(_character),
            cancellationToken,
            _character is null ? "BlankUser" : "CharacterPreview");
    }

    private async Task HandleCreateRoleAsync(GamePacket packet, CancellationToken cancellationToken)
    {
        ClearForgeSelection();
        ClearGearEnhancerSelection();
        QuestFrameTrace.Append(
            "[create] entered account=" + (_account is not null) +
            " phase=" + IsCharacterSelectionLifecyclePhase +
            " secure=" + _session.IsSecure +
            " durable=" + (_characterLifecycleCommands is not null) +
            " operationId=" + (packet.ClientOperationId is not null),
            []);
        if (_account is null)
        {
            QuestFrameTrace.Append("[create] no account, disconnecting", []);
            _session.Disconnect();
            return;
        }

        if (!IsCharacterSelectionLifecyclePhase)
        {
            QuestFrameTrace.Append("[create] outside selection phase", []);
            await RejectOutsideSelectionLifecycleAsync(
                CommandFamily.CharacterCreate,
                packet,
                cancellationToken);
            return;
        }

        if (IsLifecycleBlockedByOtherWindow("create")) // MULTILOGIN
        {
            await SendCreateRoleSlotsFullAsync(cancellationToken);
            return;
        }

        var payload = packet.Payload;
        var character = new GameCharacter
        {
            RealmId = _processRealmId,
            Name = PacketText.ReadFixedAscii(payload, 0, 32),
            Gender = ReadByte(payload, 32, 1),
            Camp = ReadByte(payload, 33, 1),
            Profession = ReadByte(payload, 34, 0),
            ZodiacType = ReadZodiacTypeFromCreationPayload(payload),
            Hair = ReadByte(payload, 36, 0),
            Face = ReadByte(payload, 37, 0),
            Faith = ReadByte(payload, 70, 1),
            Level = 1,
            CurrentHp = 1500,
            CurrentMp = 177,
            MaxHp = 1500,
            MaxMp = 177
        };
        await HandleCharacterCreateRequestAsync(
            packet,
            character,
            cancellationToken);
    }

    private async Task HandleDeleteRoleAsync(GamePacket packet, CancellationToken cancellationToken)
    {
        ClearForgeSelection();
        ClearGearEnhancerSelection();
        if (_account is null)
        {
            _session.Disconnect();
            return;
        }

        // MULTICHAR: with a choice of characters, nothing is deleted once a character started entering (another
        // character of the account could otherwise vanish mid-entry). One character: the old rule, unchanged.
        if (!IsCharacterSelectionLifecyclePhase ||
            (HasCharacterChoice && _characterEntryCommitted))
        {
            await RejectOutsideSelectionLifecycleAsync(
                CommandFamily.CharacterDelete,
                packet,
                cancellationToken);
            return;
        }

        var characterName = PacketText.ReadFixedAscii(packet.Payload, 32, 32);
        if (IsLifecycleBlockedByOtherWindow("delete")) // MULTILOGIN: nothing deleted, the list again
        {
            await SendCharacterPreviewAsync(cancellationToken);
            return;
        }
        await HandleCharacterDeleteRequestAsync(
            packet,
            characterName,
            cancellationToken);
    }

    private async Task HandleEnterGameAsync(GamePacket? enterPacket, CancellationToken cancellationToken)
    {
        ClearForgeSelection();
        ClearGearEnhancerSelection();
        Journey.Mark("enter_requested"); // W6A
        // MULTICHAR: with a choice of characters, 10006 names the one to enter.
        var (selected, switched) = await SelectCharacterForEntryAsync(enterPacket, cancellationToken);
        if (!selected)
        {
            return;
        }
        // MULTILOGIN: claim the named character for this window; the same character in an older window of the
        // account closes there (newer wins), and is then read again here, after its last checkpoint.
        if (enterPacket is not null)
        {
            var claimed = await ClaimEnteringCharacterAsync(cancellationToken);
            if (claimed is null)
            {
                return;
            }
            switched |= claimed.Value;
        }
        if (_account is not null &&
            (switched ||
             !_characterSnapshotLoaded ||
             (_character is not null &&
              !_characterSnapshotBootstrapPending)))
        {
            if (!await RefreshCharacterSnapshotAsync(
                    "enter",
                    cancellationToken))
            {
                return;
            }
        }
        // MULTICHAR: the login prepared instance-reconnect recovery for the first character in the list; when the
        // character entering now is another one (chosen by name, or selected by a create/delete on this screen),
        // prepare it again for this one. With one character per account this never differs.
        if (enterPacket is not null && // not a revival re-entry: that character is already in the world
            _character is not null &&
            _reconnectPreparedForCharacterId != _character.Id &&
            (HasCharacterChoice ||
             Application.Characters.CharacterSlotLimits.Effective > 1 ||
             _reconnectRecoveryStale))
        {
            _pendingInstanceReconnect = null;
            _unavailableInstanceReconnectMap = null;
            _positionDirty = false;
            PrepareUnavailableInstanceReconnectRecovery();
        }

        if (_character is null)
        {
            await _session.SendAsync(PacketBuilder.BlankUser(), cancellationToken, "BlankUser");
            return;
        }

        if (!await EnsureCheckpointOwnershipAsync(cancellationToken))
        {
            return;
        }
        // MULTICHAR: from here this session owns the character's checkpoint; no other character may be selected
        // or created on it.
        _characterEntryCommitted = true;
        if (Application.Characters.CharacterSlotLimits.Effective > 1 && _character is not null)
        {
            // Above a limit of 1 the account may gain characters while this one plays (editor Restore): pin the
            // reads to it so a later refresh never meets two characters. At limit 1 nothing changes.
            _selectedCharacterId = _character.Id;
        }
        // The reconnect joins the run's instance before the world bootstrap
        // resolves this session's own map runtime. A refused join leaves the
        // character in the capital, which is what the checkpoint below then
        // persists.
        TryEnterReconnectedInstance();
        if (!await PersistUnavailableInstanceReconnectRecoveryAsync(
                cancellationToken))
        {
            return;
        }

        var trainingDummyEntry =
            _registry.IsTrainingDummyCore(_character);
        if (trainingDummyEntry)
        {
            await RestoreEntryStateAsync(cancellationToken);
        }

        // A process crash can leave the durable Merge flag behind after its
        // owning session vanished. Clear it before EnterMain, the owned-pet
        // list, PlayerDetail, or any calculated-stat frame can expose a stale
        // hidden pet or temporary stat overlay to the new client.
        if (_characterLoadSnapshot is { } enterSnapshot)
        {
            await RecoverStalePetOwnerMergeOnLoginAsync(
                enterSnapshot.Pets,
                cancellationToken);
        }

        ResetPlayerMovementEcs();
        if (!trainingDummyEntry)
        {
            await RestoreEntryStateAsync(cancellationToken);
        }

        await RefillCarriedPetEnergyForLoginAsync(cancellationToken);

        var enterMain = PacketBuilder.EnterMain(
            _character,
            Godswar.Server.Application.Items.DeerHornFashion.IncludeToolCell(_character, _clientBuild)); // WARDROBE-JADES + DEER-HORN-FASHION
        var kitBagDetailPages = PacketBuilder.KitBagDetailPages(_character);
        var kitBagSlotIndexes = PacketBuilder.KitBagSlotIndexes(_character);
        IReadOnlyList<SkillState> skillStates =
            _characterLoadSnapshot?.Skills ?? [];
        IReadOnlyList<TalentState> talentStates =
            _characterLoadSnapshot?.Talents ?? [];
        // PETWORK (F-137): load stored pet work first, so a working pet's record says "working".
        await LoadPetWorkAsync(cancellationToken);
        IReadOnlyList<PetBootstrapSnapshot> ownedPets =
            _characterLoadSnapshot?.Pets ?? [];
        // W6A: one bad item or pet row must not stop the login. What cannot be sent is left out of the client's
        // view (it stays in the database and in this session, so its slot stays taken), logged and recorded.
        var ownedPetList = PacketBuilder.OwnedPetListForEntry(
            RequirePetContent(),
            ownedPets,
            _characterLoadSnapshot?.PetShed.OpenedCellCount ??
                PetShedCapacityPolicy.DefaultOpenedCellCount,
            out var hiddenPets);
        RecordLoginBlockersQuarantined(hiddenPets);
        Console.WriteLine(
            $"[game] enter name={_character.Name} profession={_character.Profession} level={_character.Level} honor={_character.MedusaHonorPoints} equipment={PacketBuilder.EnterEquipmentSummary(_character)} main={enterMain.Length} kitbagDetail={kitBagDetailPages.Length} kitbagIndex={kitBagSlotIndexes.Length} skills={skillStates.Count} talents={talentStates.Count} pets={ownedPets.Count}");

        await _session.SendAsync(enterMain, cancellationToken, "EnterMain");
        await _session.SendAsync(
            PacketBuilder.EnterUiBootstrap(),
            cancellationToken,
            "EnterUiBootstrap");
        // Published from the character's own quest state: a character holding no
        // quest advertises an empty snapshot, so the first quest no longer appears
        // on every login. It stays here, before the npc catalog is installed,
        // because that is the ordering the client expects; the giver and responder
        // come from the published map content instead.
        await SendInitialQuestSnapshotAsync(cancellationToken);

        foreach (var packet in kitBagDetailPages)
        {
            await _session.SendAsync(packet, cancellationToken, "KitBagDetail");
        }

        foreach (var packet in kitBagSlotIndexes)
        {
            await _session.SendAsync(packet, cancellationToken, "KitBagSlotIndex");
        }

        _lastSentKitBagSnapshot = _character.KitBag;
        await _session.SendAsync(
            ownedPetList,
            cancellationToken,
            "OwnedPetList");
        if (ownedPets.SingleOrDefault(
                static pet => pet.IsCarried) is { } carriedPet)
        {
            // Opcode 10237 selects the carried pet but does not publish its
            // durable energy. The stock client otherwise initializes the bar
            // as full until the first six-second heartbeat or a Merge result.
            await _session.SendAsync(
                PacketBuilder.PetEnergy(
                    carriedPet.CurrentEnergy,
                    carriedPet.MaximumEnergy),
                cancellationToken,
                "PetEnergyBootstrap");
        }
        await LoadTitleExpiriesAsync(cancellationToken); // TITLE-EXPIRY: time left in the title list
        await _session.SendAsync(
            PacketBuilder.MedusaDesignationInfo(_character),
            cancellationToken,
            "DesignationInfo");
        await _session.SendAsync(PacketBuilder.EnterComplete(), cancellationToken, "EnterComplete");
        Journey.Mark("entered"); // W6A
        // EXPIRY (b03): item timers for the tooltip, then the online sweep.
        await BeginItemExpiryAfterEnterAsync(cancellationToken);
        StartFarmRewardClaims();
        StartPartyKillShares(); // PARTY (r02)
    }

    // W6A: say what world entry had to hide. Best effort: a failure here must never end the login.
    private void RecordLoginBlockersQuarantined(IReadOnlyList<string> hiddenPets)
    {
        try
        {
            if (_character is not { } character)
            {
                return;
            }
            var notes = new List<string>();
            foreach (var item in PacketBuilder.UnsendableItems(character))
            {
                notes.Add($"{item.Container} slot {item.Slot} item {item.ItemId}: {item.Reason}");
            }
            notes.AddRange(hiddenPets);
            if (notes.Count == 0)
            {
                return;
            }
            var text = string.Join("; ", notes);
            Console.Error.WriteLine(
                $"[login-blocker] quarantined character-id={character.Id} account-id={_account?.Id ?? 0} count={notes.Count} {text}");
            Journey.Quarantined = Godswar.Server.Operations.Health.SessionJourney.Clip(text);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("[login-blocker] check skipped: " + error.GetType().Name);
        }
    }

    private async Task SendMapWorldObjectsAsync(CancellationToken cancellationToken)
    {
        if (_character is null)
        {
            Console.WriteLine("[world] ignored ClientReady: no active character");
            return;
        }
        if (!TryCaptureCurrentPlayerOwnership(out var ownership))
        {
            RejectLostPlayerOwnership();
            return;
        }

        var mapContent = await _worldContent.ReadMapAsync(
            _character.CurrentMap,
            cancellationToken);
        if (!RevalidateCurrentPlayerOwnership(ownership))
        {
            return;
        }

        var loadedNpcDefinitions = mapContent.Npcs;
        var compatibleNpcs = new List<NpcSpawnDefinition>(loadedNpcDefinitions.Count);
        foreach (var npc in loadedNpcDefinitions)
        {
            compatibleNpcs.Add(
                CapitalNpcServiceProtocol.ApplyCapturedSpawnCompatibility(npc));
        }

        // The placements are applied to the whole map at once so the identities the
        // map ends up with stay unique: the catalog is installed into dictionaries
        // keyed by object and interaction id, and a duplicate there ends the session.
        var placedNpcs = CapturedNpcPlacementPolicy.ApplyToMap(compatibleNpcs);
        var npcDefinitions = new List<NpcSpawnDefinition>(placedNpcs.Count);
        foreach (var effectiveNpc in placedNpcs)
        {
            if (WorldObjectIds.IsReservedForPlayer(effectiveNpc.ObjectId) ||
                !WorldSectorVisibilityTracker<NpcSpawnDefinition>.TryGetCell(
                    effectiveNpc.X,
                    effectiveNpc.Z,
                    out _))
            {
                Console.WriteLine(
                    $"[npc] skipped invalid world object map={_character.CurrentMap} object={effectiveNpc.ObjectId} key={effectiveNpc.NpcKey} x={effectiveNpc.X} z={effectiveNpc.Z}");
                continue;
            }

            npcDefinitions.Add(effectiveNpc);
        }

        // A Wonderland run owns its own NPCs - the eight island teleporters, the
        // entrance blackmarket actor and the eight treasure chests - and publishes
        // no map-207 rows, so they are injected here, before the roster is
        // published to the instance catalog and to the client.
        var beforeInstanceNpcs = npcDefinitions.Count;
        npcDefinitions =
        [
            .. _registry.AddWonderlandInstanceNpcs(_session, npcDefinitions)
        ];
        // Pan's Labyrinth (gated): its eleven generated actors on map 40.
        npcDefinitions =
        [
            .. PansLabyrinthProtocol.AddNpcs(_character.CurrentMap, npcDefinitions)
        ];
        // PROF slice 2: the Romance Island gathering nodes and transporters on map 45 (GENERATED positions).
        npcDefinitions =
        [
            .. RomanceIslandProtocol.AddNpcs(_character.CurrentMap, npcDefinitions)
        ];
        // PAN CHAIN (gated): the Treasure Land (map 25) and Sicily (map 32) actors.
        npcDefinitions =
        [
            .. EventDestinationsProtocol.AddNpcs(_character.CurrentMap, npcDefinitions)
        ];
        // HERA'S LABYRINTH (gated): Zeus' Envoy and Zeus' Envoys 1-5 on maps 30 / 31.
        npcDefinitions =
        [
            .. HeraLabyrinthProtocol.AddNpcs(_character.CurrentMap, npcDefinitions)
        ];
        // HERCULES-WAVES: the Trials of Hercules Main City Transporter by the bottom portal (switch on).
        npcDefinitions =
        [
            .. Godswar.Server.Application.WorldInstances.HerculesTrialPolicy.AddNpcs(_character.CurrentMap, npcDefinitions)
        ];
        // TITAN-FERRY: the Titan Ferryman at the Isle 1 landing of the Isles of the Titans (map 41, switch on).
        npcDefinitions =
        [
            .. Godswar.Server.Application.WorldInstances.TitanFerryPolicy.AddNpcs(_character.CurrentMap, npcDefinitions)
        ];
        if (npcDefinitions.Count != beforeInstanceNpcs)
        {
            Console.WriteLine(
                "[npc] instance actors injected " +
                $"map={_character.CurrentMap} " +
                $"static={beforeInstanceNpcs} " +
                $"total={npcDefinitions.Count}");
        }

        // Operator-authored GM NPCs ride on top of the published roster, placed
        // before the catalog is published so they go through the same reserved-id,
        // grid and duplicate-key checks as every other actor.
        var gmNpcs = GmNpcDialoguePolicy.BuildPlacements(
            GmNpcOverrideCatalog.Current,
            _character.CurrentMap,
            compatibleNpcs);
        if (gmNpcs.Count > 0)
        {
            npcDefinitions.AddRange(gmNpcs);
        }

        npcDefinitions = Godswar.Server.Application.Seasons.HalloweenMayDaySeason.ApplyRoster( // W3 halloween/may day
            (short)_character.CurrentMap, npcDefinitions, DateTimeOffset.UtcNow);
        npcDefinitions = Godswar.Server.Application.Seasons.OrientalCarnivalSeason.ApplyRoster( // W3 oriental/carnival
            (short)_character.CurrentMap, npcDefinitions, DateTimeOffset.UtcNow);
        npcDefinitions.AddRange(EventsNpcSpawns((short)_character.CurrentMap, npcDefinitions)); // EVENTSNPC
        npcDefinitions.AddRange(Godswar.Server.Application.Npc.PostmanPrizeChest.SpartaPostmanSpawn( // MAIL-P0
            (short)_character.CurrentMap, npcDefinitions));
        npcDefinitions.AddRange(Godswar.Server.Application.Npc.ParcelClerk.Spawn( // MAIL-PARCEL
            (short)_character.CurrentMap, npcDefinitions));
        npcDefinitions = Godswar.Server.Application.Seasons.SeasonalEvents.Apply( // W3 seasons (F-26)
            (short)_character.CurrentMap, npcDefinitions, DateTimeOffset.UtcNow);
        npcDefinitions = Godswar.Server.Application.Seasons.EasterAnniversarySeason.ApplyRoster( // W3 easter/igg
            (short)_character.CurrentMap, npcDefinitions, DateTimeOffset.UtcNow);

        var npcCatalog = await _registry.PublishMapNpcDefinitionsAsync(
            _character.CurrentMap,
            npcDefinitions,
            _session,
            cancellationToken);
        if (!RevalidateCurrentPlayerOwnership(ownership))
        {
            return;
        }

        npcDefinitions = npcCatalog.Definitions.ToList();
        InstallNpcCatalog(npcCatalog);

        var npcObjectIds = npcDefinitions
            .Select(npc => npc.ObjectId)
            .ToHashSet();

        // Operator-authored GM overrides ride on top of the immutable published
        // list: edits and disables first, then the brand-new points. Applied
        // before the validation loop below so a GM row goes through exactly the
        // same reserved-id, grid and NPC-collision filters as a published one.
        // GM rows may also use the templates the gameplay catalog lists for this
        // map, which is how maps with no captured spawns get their recovered
        // 2008 monsters (Development/world-recovery).
        var currentMapId = (short)_character.CurrentMap;
        var catalogTemplateKeys = _gameplayCatalogs.Content.MonsterTemplates
            .Where(template =>
                template.SourceMapId == currentMapId &&
                // Pet models stay out of authored spawns, except the farm's capturable dogs.
                (!template.IsPet ||
                    (currentMapId == LelantineFarmProtocol.MapId &&
                        LelantineFarmDogPolicy.TryGetTier(template.TemplateKey, out _)) ||
                    WildPetCapturePolicy.AdmitsAuthoredSpawn(currentMapId, template.TemplateKey) ||
                    EventDestinationsProtocol.AdmitsTreasureLandAuthoredSpawn(currentMapId))) // PAN CHAIN slice 2
            .Select(static template => template.TemplateKey)
            .ToHashSet(StringComparer.Ordinal);
        AddTrainingGroundTemplateKeys(currentMapId, catalogTemplateKeys); // TRAINING
        AddTroyTemplateKeys(currentMapId, catalogTemplateKeys); // W2 F-27 TROY slice 2: global Trojan retinues
        var loadedMonsterDefinitions = MonsterOverridePolicy.Apply(
            mapContent.Monsters,
            _character.CurrentMap,
            catalogTemplateKeys);
        var monsterDefinitions = new List<CapturedMonsterSpawn>(loadedMonsterDefinitions.Count);
        // ENDGAME: a Titans run's monsters carry its difficulty's HP (the run is admitted before its first member enters).
        var titanDifficulty = currentMapId == Godswar.Server.Application.WorldInstances.TitanIslesPolicy.MapId
            ? _registry.TitanIslesDifficultyOf(_session)
            : null;
        foreach (var monster in loadedMonsterDefinitions)
        {
            try
            {
                monster.Validate(_character.CurrentMap);
            }
            catch (InvalidDataException ex)
            {
                Console.WriteLine(
                    $"[mob] skipped invalid captured spawn map={_character.CurrentMap} object={monster.ObjectId}: {ex.Message}");
                continue;
            }

            if (WorldObjectIds.IsReservedForPlayer(monster.ObjectId))
            {
                Console.WriteLine(
                    $"[mob] skipped reserved player object ID map={_character.CurrentMap} object={monster.ObjectId} template={monster.TemplateKey}");
                continue;
            }

            if (!WorldSectorVisibilityTracker<CapturedMonsterSpawn>.TryGetCell(
                    monster.AppearanceX,
                    monster.AppearanceZ,
                    out _))
            {
                Console.WriteLine(
                    $"[mob] skipped out-of-grid appearance map={_character.CurrentMap} object={monster.ObjectId} template={monster.TemplateKey} x={monster.AppearanceX} z={monster.AppearanceZ}");
                continue;
            }

            if (npcObjectIds.Contains(monster.ObjectId))
            {
                Console.WriteLine(
                    $"[mob] skipped NPC object-ID collision map={_character.CurrentMap} object={monster.ObjectId} template={monster.TemplateKey}");
                continue;
            }

            // FINALISE-PETS: capturable pets carry 10 health (ten hits of one).
            monsterDefinitions.Add(Godswar.Server.Application.WorldInstances.HemlockIsleScale.NormalizeSpawn( // HEMLOCK: HP %
                Godswar.Server.Application.WorldInstances.TitanIslesScale.NormalizeSpawn( // ENDGAME: run HP %
                titanDifficulty,
                Godswar.Server.Application.WorldInstances.AetherSanctumBossScale.NormalizeSpawn( // B23-S: Sanctum boss HP %
                CapturablePetCombatPolicy.NormalizeSpawn(monster)))));
        }

        var monsterRuntimeInitializedAt = DateTimeOffset.UtcNow;
        WorldBossRespawnState? activeWorldBossRespawn = null;
        try
        {
            var respawn = await _worldBossRespawns.ReadActiveAsync(
                new WorldBossRespawnReadRequest(
                    _character.CurrentMap,
                    monsterRuntimeInitializedAt),
                cancellationToken);
            activeWorldBossRespawn = respawn is null
                ? null
                : FocusedGameplayProjectionCompatibility.ToLegacy(respawn);
            if (!RevalidateCurrentPlayerOwnership(ownership))
            {
                return;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.WriteLine(
                $"[world-boss] failed loading persisted respawn map={_character.CurrentMap}: {ex.Message}");
            if (_gameplayCatalogs.WorldBosses.TryGet(
                    _character.CurrentMap,
                    out var worldBoss))
            {
                // A database outage must never make a killed world boss reappear
                // early. Suppress it for this runtime and recover on restart.
                activeWorldBossRespawn = new WorldBossRespawnState(
                    _character.CurrentMap,
                    worldBoss.TemplateKey,
                    DateTimeOffset.MaxValue);
            }
        }
        if (!RevalidateCurrentPlayerOwnership(ownership))
        {
            return;
        }

        var runtimeMonsterCount = _registry.InitializeMapMonsters(
            _session,
            _character.CurrentMap,
            monsterDefinitions,
            monsterRuntimeInitializedAt,
            activeWorldBossRespawn);

        Console.WriteLine(
            $"[npc] loaded map definitions character={_character.Name} map={_character.CurrentMap} count={npcDefinitions.Count}");
        Console.WriteLine(
            runtimeMonsterCount > 0
                ? $"[mob] loaded shared map runtime character={_character.Name} map={_character.CurrentMap} count={runtimeMonsterCount}"
                : $"[mob] no captured map definitions character={_character.Name} map={_character.CurrentMap}");

        // Monster visibility state is map-owned. Register as non-ready before
        // the initial NPC/monster snapshot so the transition can commit while
        // this player remains hidden from all live world broadcasts.
        if (!_registered)
        {
            JoinCurrentWorld(worldReady: false);
            _registered = true;
        }

        await RefreshNearbyWorldObjectsAsync("initial", cancellationToken);
        await UpdateNorthSafeZoneLineAsync(cancellationToken); // FINALISE2 F-08: arriving inside a camp says so
        await UpdateFactionPvpProjectionAsync(cancellationToken); // FACTION-PVP: PK byte at safe-area edges
        if (!RevalidateCurrentPlayerOwnership(ownership))
        {
            return;
        }

        await SendMapPlayersAsync(cancellationToken);
    }

}
