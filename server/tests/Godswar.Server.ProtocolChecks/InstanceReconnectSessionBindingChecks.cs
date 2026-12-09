using System.Buffers.Binary;
using System.Reflection;
using System.Text.RegularExpressions;
using Godswar.Server.Application.Accounts;
using Godswar.Server.Application.World.Content;
using Godswar.Server.Domain.World.Instances;
using Godswar.Server.Game;
using Godswar.Server.Infrastructure.WorldContent;
using Godswar.Server.Networking;
using Godswar.Server.State;

namespace Godswar.Server.ProtocolChecks;

// RECONNECT (27 Nov 2026): a login that re-entered a running instance joined
// through JoinPlayerReconnectedInstance and set _registered, so JoinCurrentWorld
// never ran and the session had no kill-reward preparer: every kill reached 0 HP
// but never settled (no EXP, loot, quest credit or Atlantis/Bay/Training score).
// Every place a handler becomes registered in a world must now bind the session
// runtime too.
internal static class InstanceReconnectSessionBindingChecks
{
    public const string Name = "Instance reconnect binds the session kill-reward runtime";

    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private const byte AtlantisMap = 205;

    public static async Task RunAsync()
    {
        CheckSourceShape();
        await CheckReconnectedSessionSettlesKillsAsync();
    }

    private static void CheckSourceShape()
    {
        var game = Path.Combine(FindServerRoot(), "src", "Godswar.Server", "Game");
        string Src(string file) => File.ReadAllText(Path.Combine(game, file)).Replace("\r\n", "\n");

        var admission = Src("GameClientHandler.GatewayAdmission.cs");
        var bind = admission.IndexOf("private void BindJoinedWorldSessionRuntime()", StringComparison.Ordinal);
        Check.True(bind > 0, "the post-join session binding is one method");
        var bindBody = admission[bind..];
        foreach (var registration in new[]
                 {
                     "RegisterPveMonsterKillRewardPreparer(",
                     "RegisterQuestPlayerKillRecorder(",
                     "RegisterPartyKillShareReceiver(",
                     "RegisterHarborAttackRewardProjector(",
                     "UpdateSummonedPet(",
                     "UpdateActivePetHealingRuntime(",
                     "EnsurePlayerStatusState("
                 })
        {
            Check.True(bindBody.Contains(registration, StringComparison.Ordinal) &&
                       admission.IndexOf(registration, StringComparison.Ordinal) > bind,
                $"the session binding performs {registration.TrimEnd('(')}");
        }

        var join = admission[..bind];
        Check.True(join.Contains("BindJoinedWorldSessionRuntime();", StringComparison.Ordinal),
            "JoinCurrentWorld binds the session after joining");

        var reconnect = Src("GameClientHandler.InstanceReconnectRecovery.cs");
        var rejoin = reconnect.IndexOf("_registry.JoinPlayerReconnectedInstance(", StringComparison.Ordinal);
        var rebind = reconnect.IndexOf("BindJoinedWorldSessionRuntime();", StringComparison.Ordinal);
        var logged = reconnect.IndexOf("[instance] reconnect re-entered", StringComparison.Ordinal);
        Check.True(rejoin > 0 && rebind > rejoin && rebind < logged,
            "an instance reconnect binds the kill-reward runtime right after its join");

        // RECONNECT (W51): a dropped Medusa leader keeps the run's registration
        // (reconnect candidates, member panels and the roster read it); only a
        // retired runtime forgets it.
        var medusaUi = Src("GameSessionRegistry.MedusaRunUi.cs");
        var capture = medusaUi[medusaUi.IndexOf("CaptureMedusaLeaderUiDelivery(\n        WorldInstanceRuntime", StringComparison.Ordinal)..];
        capture = capture[..capture.IndexOf("var run = state.ownership.Run;", StringComparison.Ordinal)];
        Check.True(capture.Contains("if (state.ownership is not null &&", StringComparison.Ordinal) &&
                   capture.IndexOf("return null;", capture.IndexOf("if (state.ownership is not null &&", StringComparison.Ordinal), StringComparison.Ordinal) <
                   capture.IndexOf("_medusaLeaderUi.TryRemove(", StringComparison.Ordinal) &&
                   medusaUi.Contains("private void PruneRetiredMedusaLeaderUi()", StringComparison.Ordinal) &&
                   Src("GameSessionRegistry.MonsterWorld.cs").Contains("PruneRetiredMedusaLeaderUi();", StringComparison.Ordinal),
            "a dropped Medusa leader keeps the run's registration; a retired runtime prunes it");

        // Every handler path that marks itself registered must have joined
        // through JoinCurrentWorld or bound the session itself.
        var marker = new Regex(@"_registered\s*=\s*true;");
        foreach (var path in Directory.GetFiles(game, "GameClientHandler*.cs"))
        {
            var source = File.ReadAllText(path);
            foreach (Match match in marker.Matches(source))
            {
                var window = source[Math.Max(0, match.Index - 1200)..match.Index];
                Check.True(window.Contains("JoinCurrentWorld(", StringComparison.Ordinal) ||
                           source[match.Index..Math.Min(source.Length, match.Index + 600)]
                               .Contains("BindJoinedWorldSessionRuntime();", StringComparison.Ordinal),
                    $"{Path.GetFileName(path)}: a registered session is bound to its kill-reward runtime");
            }
        }

    }

    // The real handler re-enters a running dungeon instance the way a login
    // with a pending reconnect does; the kill-reward runtime must be bound, and
    // a kill whose first hitter has left settles for the killer.
    private static async Task CheckReconnectedSessionSettlesKillsAsync()
    {
        var registry = new GameSessionRegistry(new ReconnectStore());
        var created = await registry.CreateLocalWorldInstanceAsync(RealmId.Tempest,
            new(AtlantisMap), InstanceKind.Dungeon, playerCapacity: 5);
        var run = created.Runtime ?? throw new InvalidOperationException("reconnect fixture run was not created");

        var leader = Character(9101, "ReconnectLeader");
        var session = new ClientSession(new ScriptedLegacyByteTransport());
        var npcs = NpcContentBaselineV11.LoadDefinitions();
        var handler = new GameClientHandler(session, new ReconnectStore(), registry,
            CharacterSnapshotReaderTestFixtures.Unused,
            WorldContentReaderTestFixtures.Create(npcs.Select(npc => npc.MapId).Distinct(), npcs));
        typeof(GameClientHandler).GetField("_character", PrivateInstance)!.SetValue(handler, leader);
        typeof(GameClientHandler).GetField("_account", PrivateInstance)!.SetValue(handler,
            new AccountIdentity(leader.AccountId, "reconnect-check"));
        typeof(GameClientHandler).GetField("_pendingInstanceReconnect", PrivateInstance)!.SetValue(handler,
            new GameSessionRegistry.InstanceReconnectTarget(run.InstanceId, AtlantisMap, 171f, 24f,
                GameSessionRegistry.InstanceRunKind.Atlantis));
        var entered = (bool)typeof(GameClientHandler).GetMethod("TryEnterReconnectedInstance", PrivateInstance)!
            .Invoke(handler, [])!;
        Check.True(entered && (bool)typeof(GameClientHandler).GetField("_registered", PrivateInstance)!.GetValue(handler)!,
            "the reconnect fixture re-entered the running instance");
        Check.True(Context(registry, session)?.PreparePveMonsterKillReward is not null,
            "a reconnected session has its kill-reward preparer (kills settle, score and drop loot)");
        Check.True(((System.Collections.IDictionary)typeof(GameSessionRegistry)
                .GetField("_playerStatusStates", PrivateInstance)!.GetValue(registry)!).Contains(session),
            "a reconnected session has its status state before the world bootstrap (Medusa-bound spawns fail closed without it)");
        Check.True(Context(registry, session)?.ReceivePartyKillShare is not null &&
                   Context(registry, session)?.RecordQuestPlayerKill is not null,
            "a reconnected session receives party kill shares and records quest PK credit");

        // Claimant policy: count which session's preparer settles the kill.
        Check.True(registry.TryMarkWorldReady(session, new Dictionary<uint, long>(), out _),
            "the reconnected session finishes its world handshake");
        var settledBy = new List<string>();
        registry.RegisterPveMonsterKillRewardPreparer(session, _ =>
        {
            settledBy.Add("leader");
            return Task.FromResult<PreparedPveMonsterKillReward?>(null);
        });
        await registry.PrepareClaimedMonsterKillRewardAsync(session, Killed(leader.Id));
        Check.True(settledBy.SequenceEqual(["leader"]), "the killer's own first hit settles for the killer");

        settledBy.Clear();
        await registry.PrepareClaimedMonsterKillRewardAsync(session, Killed(firstHit: 9199));
        Check.True(settledBy.SequenceEqual(["leader"]),
            "a kill whose first hitter has left settles for the killer instead of nobody");

        var member = Character(9102, "ReconnectMember");
        var memberSession = new ClientSession(new ScriptedLegacyByteTransport());
        registry.JoinWorldInstance(memberSession, member.AccountId, member,
            WorldObjectIds.ForPlayer(member.Id), run.InstanceId);
        registry.RegisterPveMonsterKillRewardPreparer(memberSession, _ =>
        {
            settledBy.Add("member");
            return Task.FromResult<PreparedPveMonsterKillReward?>(null);
        });
        settledBy.Clear();
        await registry.PrepareClaimedMonsterKillRewardAsync(session, Killed(member.Id));
        Check.True(settledBy.SequenceEqual(["member"]),
            "a first hitter who is still in the instance keeps the kill");

        registry.Remove(memberSession);
        registry.Remove(session);
        await memberSession.DisposeAsync();
        await session.DisposeAsync();
        await registry.DisposeAsync();
    }

    private static GameSessionContext? Context(GameSessionRegistry registry, ClientSession session)
    {
        var sessions = (System.Collections.IDictionary)typeof(GameSessionRegistry)
            .GetField("_sessions", PrivateInstance)!.GetValue(registry)!;
        return sessions[session] as GameSessionContext;
    }

    private static MonsterDamageResult Killed(int firstHit)
    {
        var packet = new byte[108];
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(12, 4), 200);
        var spawn = new CapturedMonsterSpawn(AtlantisMap, "reconnect-check", "reconnect-monster",
            "Reconnect Monster", 42000, 171f, 24f, packet);
        var dead = new MonsterRuntimeSnapshot(spawn, 171f, 24f, 171f, 0, 24f, 0, 0, 100, false, true, false,
            0, 0, 0, 0, 0, DateTimeOffset.UtcNow, null, null, MonsterCombatPhase.None, null, 1, 1, Guid.NewGuid());
        return new MonsterDamageResult(dead.ObjectId, 100, 0, true, dead,
            new MonsterHealthMutation(dead.ObjectId, dead.SpawnGeneration, 0, 1), FirstHitCharacterId: firstHit);
    }

    private static GameCharacter Character(int id, string name) =>
        new()
        {
            Id = id,
            AccountId = id,
            Name = name,
            Camp = GameDefaults.AthensCamp,
            CurrentMap = AtlantisMap,
            PositionX = 171f,
            PositionZ = 24f,
            Level = 200,
            CurrentHp = 5_000,
            MaxHp = 5_000,
            CurrentMp = 2_000,
            MaxMp = 2_000,
            Equipment = string.Empty,
            KitBag = string.Empty
        };

    private sealed class ReconnectStore : GameStoreTestStub;

    private static string FindServerRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "GodswarServer.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("server root not found");
    }
}
