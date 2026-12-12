using System.Buffers.Binary;
using System.Text;
using Godswar.Server.Application.Accounts;
using Godswar.Server.Application.Characters;
using Godswar.Server.Application.Inventory;
using Godswar.Server.Application.Pets;
using Godswar.Server.Application.Talents;
using Godswar.Server.Application.World;
using Godswar.Server.Application.Zodiac;
using Godswar.Server.Networking;
using Godswar.Server.Networking.Secure.Udp;
using Godswar.Server.Operations;
using Godswar.Server.Operations.Observability;
using Godswar.Server.Packets;
using Godswar.Server.Protocol;
using Godswar.Server.State;

namespace Godswar.Server.Game;

internal sealed partial class GameClientHandler : IClientHandler
{
    private const int HolyStoneMountSuccess = 800;
    private const int HolyStoneRemoveSuccess = 1200;
    private const int HolyStoneDrillSuccess = 1500;
    private static readonly TimeSpan PendingUnequipFollowupTtl = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ForgeSelectionTtl = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan PositionPersistInterval = TimeSpan.FromSeconds(2);
    private readonly ClientSession _session;
    private readonly IGameStore _store;
    private readonly IAccountDirectory _accountDirectory;
    private readonly IAccountPresenceWriter _accountPresence;
    private readonly GameSessionRegistry _registry;
    private readonly ICharacterSnapshotReader _characterSnapshots;
    private readonly ICharacterRuntimeProjectionReader
        _characterRuntimeProjections;
    private readonly IOwnedPetSnapshotReader _ownedPetSnapshots;
    private readonly ISealedPetSnapshotReader? _sealedPetSnapshots;
    private readonly IWorldBossAreaControlStore _worldBossAreaControl;
    private readonly IWorldBossRespawnReader _worldBossRespawns;

    /// <summary>
    /// The Lelantine Farm's donation and kill ledgers. A profile without durable
    /// gameplay state gets the unsupported implementation, which refuses every
    /// write instead of quietly crediting an unrecorded score.
    /// </summary>
    private readonly ILelantineFarmPointsStore _farmPoints;
    private readonly IWorldContentReader _worldContent;
    private readonly GameplayRuntimeCatalogs _gameplayCatalogs;
    private readonly GameplayItemContent? _itemContent;
    private readonly IPetContentCatalog? _petContent;
    private readonly DeveloperCommandOptions _developerCommands;

    /// <summary>
    /// The Wishing Pool's durable free-wish counter; null when the storage
    /// provider does not expose it, in which case the free wish is unavailable.
    /// </summary>
    private readonly Godswar.Server.Infrastructure.WishingPool
        .PostgresWishingPoolUsageStore? _wishingPoolUsage;

    /// <summary>
    /// The permanent quest experience appraisal; null when the storage provider
    /// does not expose it, in which case the appraisal answers zero and pays no
    /// bonus.
    /// </summary>
    private readonly Godswar.Server.Infrastructure.Quests
        .PostgresQuestAppraisalStore? _questAppraisal;

    /// <summary>
    /// The divine wish's durable streak and unclaimed prize pool; null when the
    /// storage provider does not expose it, in which case the wish is unavailable.
    /// </summary>
    private readonly Godswar.Server.Application.LuckyGods
        .ILuckyGodsWishStore? _luckyGodsWish;

    /// <summary>
    /// The guild tables, or null in a profile without durable gameplay state, in
    /// which case the guild registrar cannot found anything.
    /// </summary>
    private readonly Godswar.Server.Infrastructure.Guilds
        .PostgresGuildStore? _guilds;

    /// <summary>
    /// Set when the player chose the paid wish entry, so the following class click
    /// charges gold instead of consuming a free wish. Cleared once that click has
    /// been answered, and never kept across sessions.
    /// </summary>
    private bool _wishingPoolPaidWishPending;

    /// <summary>
    /// Set after a common-book result that offered the client's "Draw again"
    /// button. That button re-sends the last class click with no entry click
    /// before it, so the next class click is the 230 Gold wish the result text
    /// offered. Any entry click or a fresh window clears it.
    /// </summary>
    private bool _wishingPoolDrawAgainOffered;
    private readonly Guid _commandConnectionId = Guid.NewGuid();
    private Guid? _loginPetCallOutOperationId;
    private readonly LegacyAuthenticationAccess?
        _legacyAuthenticationAccess;
    private AccountIdentity? _account;
    private GameCharacter? _character;
    private string? _lastSentKitBagSnapshot;
    private HydratedCharacterLoadSnapshot? _characterLoadSnapshot;
    private bool _characterSnapshotLoaded;
    private bool _characterSnapshotBootstrapPending;
    private PendingUnequipFollowup? _pendingUnequipFollowup;
    private GearEnhancerSelectionContext? _gearEnhancerSelectionContext;
    private HolyStoneCombinationSelectionContext?
        _holyStoneCombinationSelectionContext;
    private int? _gearMentorOperationPageSubId;
    private ForgeSlotSelection? _forgeEquipment;
    private ForgeSlotSelection? _forgePrimaryMaterial;
    private readonly ForgeOddsReservationSet _forgeOddsMaterials = new();
    private int? _forgeAccountId;
    private int? _forgeCharacterId;
    private long _forgeSelectionStartedTimestamp;
    private bool _registered;
    private bool _accountSessionRegistered;
    private bool _worldPresenceAnnounced;
    private bool _clientReadyReceived;
    private bool _playerDetailSent;
    private bool _enterUiReadyReceived;
    private bool _postEnterBootstrapSent;
    private DateTime _lastPositionPersistUtc = DateTime.MinValue;
    private DateTimeOffset _nextBasicAttackAt = DateTimeOffset.MinValue;
    private readonly Dictionary<uint, DateTimeOffset> _nextSkillCastAt = [];
    private readonly SemaphoreSlim _characterStateGate = new(1, 1);
    private bool _positionDirty;
    private readonly Dictionary<uint, NpcSpawnDefinition> _mapNpcsByInteractionId = new();
    private WorldSectorVisibilityTracker<NpcSpawnDefinition>? _npcVisibility;

    // W6A: what this connection did, for public.session_health. Written once, in RunAsync's finally.
    private Godswar.Server.Operations.Health.SessionJourney? _journey;
    private Godswar.Server.Operations.Health.SessionJourney Journey =>
        _journey ??= new("game", _processRealmId.Value, _session.RemoteEndPoint);

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var sessionStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        _ = Journey;
        ushort lastReceivedOpcode = 0;
        var endReason = "cancelled";
        var failureType = "none";
        RegisterSkillCastInterruption();
        _registry.RegisterOperatorSink(_session, HandleOperatorSessionActionAsync); // ROUND2
        try
        {
            StartNpcCatalogUpdates();
            StartRealtimeMovement(cancellationToken);
            while (!cancellationToken.IsCancellationRequested)
            {
                var packet = await _session.ReadPacketAsync(cancellationToken);
                if (packet is null)
                {
                    endReason = "peer_eof";
                    return;
                }
                lastReceivedOpcode = packet.Opcode;

                await _characterStateGate.WaitAsync(cancellationToken);
                try
                {
                    using var activity = ServerActivity.StartPacket(
                        ServerTraceOperation.GamePacket,
                        "game",
                        _session.IsSecure ? "tls" : "raw_tcp");
                    try
                    {
                        await DrainQuestPlayerDeathsAsync(cancellationToken);
                        if (Finalise2PacketFaultTestOpcode != 0 && packet.Opcode == Finalise2PacketFaultTestOpcode)
                        {
                            // FINALISE2 (F-39): rig-only fault injection (env GODSWAR_PACKET_FAULT_TEST_OPCODE).
                            throw new InvalidOperationException("finalise2 injected packet fault");
                        }

                        await HandlePacketAsync(packet, cancellationToken);
                        await DrainQuestPlayerDeathsAsync(cancellationToken);
                        activity.Complete(
                            ServerTraceOutcome.Accepted);
                    }
                    catch (OperationCanceledException)
                    {
                        activity.Complete(
                            ServerTraceOutcome.Cancelled);
                        throw;
                    }
                    catch (Exception ex)
                    {
                        activity.Complete(
                            ServerTraceOutcome.Faulted);
                        // A fault here ends the session. Record it on stderr so
                        // the cause survives the structured console boundary,
                        // which folds legacy Console output into counters.
                        Console.Error.WriteLine(
                            $"[game-fault] opcode={packet.Opcode} " +
                            $"name={Opcodes.Name(packet.Opcode)} " +
                            $"len={packet.Length} " +
                            $"character={_character?.Name ?? "(none)"} " +
                            $"{ex.GetType().Name}: {ex.Message}");
                        Journey.SetFault(packet.Opcode, ex); // W6A
                        // FINALISE2 (F-39): with GODSWAR_PACKET_FAULT_RECOVERY=1 the fault is caught, the character
                        // is reloaded from the database and the session goes on (at most 5 times per session).
                        if (!await TryRecoverFromPacketFaultAsync(packet.Opcode, ex, cancellationToken))
                        {
                            throw;
                        }
                    }
                }
                finally
                {
                    _characterStateGate.Release();
                }
            }
        }
        catch (OperationCanceledException)
        {
            endReason = cancellationToken.IsCancellationRequested ? "server_cancelled" : "session_cancelled";
            throw;
        }
        catch (Exception ex)
        {
            endReason = "fault";
            failureType = ex.GetType().Name;
            throw;
        }
        finally
        {
            // Bounded metadata only: never packet payloads, credentials or remote endpoints.
            // Write before cleanup, so a secondary teardown failure cannot hide the cause.
            Console.Error.WriteLine(
                $"[game-session-end] utc-seconds={DateTimeOffset.UtcNow.ToUnixTimeSeconds()} character-id={_character?.Id ?? 0} account-id={_account?.Id ?? 0} " +
                $"reason={endReason} error={failureType} transport-error={_session.TerminalErrorType ?? "none"} " +
                $"duration-ms={(long)System.Diagnostics.Stopwatch.GetElapsedTime(sessionStarted).TotalMilliseconds} " +
                $"last-opcode={lastReceivedOpcode} last-send-opcode={_session.LastCompletedSendOpcode} " +
                $"last-send-bytes={_session.LastCompletedSendLength} character-loaded={_characterSnapshotLoaded} " +
                $"client-ready={_clientReadyReceived} ui-ready={_enterUiReadyReceived} bootstrap={_postEnterBootstrapSent}");
            await SettleQueuedFactionKillReputationAsync(); // KILL-REPUTATION (W58): first after the log; never throws
            // W6A: the same facts as a row of public.session_health. Never waits, never throws.
            var journey = Journey;
            if (journey.Outcome != "refused")
            {
                journey.Outcome = _session.EndHint ?? endReason;
            }
            if (failureType != "none")
            {
                journey.ErrorType ??= failureType;
            }
            journey.AccountId ??= _account?.Id;
            journey.CharacterId = _character?.Id ?? journey.CharacterId;
            journey.TransportError = _session.TerminalErrorType;
            journey.LastOpcode = lastReceivedOpcode;
            journey.LastSendOpcode = _session.LastCompletedSendOpcode;
            Godswar.Server.Operations.Health.SessionHealthRecorder.Record(journey);
            // LOGINFIX: allow the client's own reconnect (same account, same address) for a while.
            if (_legacyHandoffAdmitted && _account is not null)
            {
                // ROUND-SHAREDHANDOFF: for this worker's realm; a store failure must not break teardown.
                try
                {
                    await LegacyGameLoginHandoff.IssueAsync(
                        _account.Id,
                        _processRealmId.Value,
                        _session.RemoteEndPoint,
                        LegacyGameLoginHandoff.ReconnectGrace,
                        CancellationToken.None,
                        _clientBuild, // ROLELIST-8: the reconnect keeps the build
                        keepNewerBuild: true); // ... unless a newer login already recorded one
                }
                catch (Exception error) when (error is Npgsql.NpgsqlException or TimeoutException)
                {
                    Console.Error.WriteLine("[security] reconnect handoff not recorded: " + error.GetType().Name);
                }
            }
            // Both background loops wait on _characterStateGate, so they must be
            // joined before the gate is disposed at the end of this method.
            await StopFlameBlastFieldsAsync();
            await StopInstanceEntryCountdownAsync();
            await StopRealtimeMovementAsync();
            await StopNpcCatalogUpdatesAsync();
            await StopPetOwnerMergeEnergyLifecycleAsync();
            await StopPetCareDecayAsync();
            await StopItemExpiryAsync(); // EXPIRY (b03)
            await StopPetWorkTimerAsync(); // PETWORK (F-137)
            await StopAfkRevivalAsync(); // ARENA
            await StopFarmRewardClaimsAsync();
            await StopPartyKillSharesAsync(); // PARTY (r02)
            await StopHermesHoodExpiryAsync(); // W14: the hood timer waits on the state gate too
            await StopMaskExpiryAsync(); // TIMED-ITEMS: so does the Cypress Leave mask timer
            UnregisterSkillCastInterruption();
            _registry.UnregisterOperatorSink(_session); // ROUND2
            if (_developerCommands.UseCharacterGmFlags && _character is { } departing)
                Godswar.Server.Application.Operators.OperatorControls.ClearPowers(departing.Id);
            await StopPendingSkillCastsAsync();

            ClearGearEnhancerSelection();
            ClearInstanceCallerPageContext();
            try
            {
                await _registry.FinishProgressionBoostOnlineSessionAsync(
                    _session,
                    DateTimeOffset.UtcNow,
                    CancellationToken.None);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[status] failed saving final online boost interval: {ex.Message}");
            }

            try
            {
                await _registry.FinishZodiacOnlineSessionAsync(
                    _session,
                    DateTimeOffset.UtcNow,
                    CancellationToken.None);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[zodiac] failed saving final online interval: {ex.Message}");
            }

            try
            {
                await EndPetOwnerMergeForSessionExitAsync();
            }
            catch (Exception ex)
            {
                Console.WriteLine(
                    $"[pet] failed ending owner Merge on session exit: {ex.Message}");
            }

            await DiscardPetGrowthPreviewForSessionExitAsync();

            // The altar bonus is held by character id so it survives the session's
            // character object being replaced; drop it when the session ends so the
            // process cache does not accumulate entries for characters that are gone.
            if (_character is { } leaving)
            {
                GuildAltarBonusCache.Clear(leaving.Id);
            }

            if (_registered)
            {
                await LeavePartyForSessionExitAsync();
                try
                {
                    await BroadcastPlayerLeaveAsync(CancellationToken.None);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[world] failed broadcasting leave: {ex.Message}");
                }

                if (_character is { } character &&
                    TryGetCharacterOwnership(
                        character,
                        out var ownership))
                {
                    _registry.Remove(_session, ownership);
                }
                else
                {
                    _registry.Remove(_session);
                }

                _registered = false;
                await PublishRelationOfflineAsync();
            }

            // Also clears a status state preserved across a revive if re-entry
            // failed before the session could rejoin the world registry.
            _registry.RemovePlayerStatusState(_session);

            try
            {
                await FinalizeCheckpointOwnershipAsync();
            }
            finally
            {
                // MULTILOGIN: a newer window entering this same character waits for this point before reading it;
                // and a failed final checkpoint must not leave this window registered (a ghost window).
                _registry.MarkSessionCheckpointFinalized(_session);

                if (_account is not null && _accountSessionRegistered)
                {
                    var removedCurrentSession = _registry.RemoveAccountSession(_account.Id, _session);
                    if (removedCurrentSession)
                    {
                        // MULTILOGIN H1: offline only when no other window of the account remains.
                        await MarkAccountOfflineAfterSessionAsync();
                    }
                }
            }

            _characterStateGate.Dispose();
        }
    }

}
