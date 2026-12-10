using System.Buffers.Binary;
using System.Reflection;
using Godswar.Server.Application.Accounts;
using Godswar.Server.Application.Characters;
using Godswar.Server.Game;
using Godswar.Server.Protocol;
using Godswar.Server.State;

namespace Godswar.Server.ProtocolChecks;

/// <summary>
/// STUN-COOLDOWN (8 Dec 2026): the PvP control cast
/// (GameClientHandler.TryHandlePvpControlCastAsync) claims the skill's
/// Magic.ini CoolingTime through the shared hostile-skill cooldown authority.
/// Before the fix the W81 rig landed Stun 79 every 4 s (20 casts in 80 s).
/// See server/docs/pvp-control-cooldown-20261208.md.
/// </summary>
internal static class PvpControlCooldownChecks
{
    public const string CheckName =
        "PvP control casts (Stun, Freeze, Silence, Shackle) respect the Magic.ini cooldown";

    private static readonly MethodInfo PvpControlMethod =
        typeof(GameClientHandler).GetMethod(
            "TryHandlePvpControlCastAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException(
            "GameClientHandler.TryHandlePvpControlCastAsync was not found.");

    public static async Task RunAsync()
    {
        CheckCatalogueCooldowns();
        using var factionPvp = PvpFactionTestRates.FactionPvpOn(); // PVP-FACTION (K, F1): live switches
        await CheckStunCooldownRuntimeAsync();
    }

    // Retail Magic.ini CoolingTime (en_us Settings/Sys/Magic.ini) for the
    // four PvP controls; levels 6-10 reuse the level-5 value.
    private static void CheckCatalogueCooldowns()
    {
        var expected = new Dictionary<int, int>
        {
            [70] = 30, [71] = 26, [72] = 23, [73] = 20, [74] = 18, [79] = 18,
            [350] = 60, [354] = 40, [359] = 40,
            [600] = 50, [604] = 38, [609] = 38,
            [790] = 50, [794] = 38, [799] = 38
        };
        foreach (var (skillId, seconds) in expected)
        {
            Check.True(
                TrainingDummyHostileStatusSkillCatalog.TryGet(skillId, out var control) &&
                control.Cooldown == TimeSpan.FromSeconds(seconds),
                $"PvP control {skillId} carries the Magic.ini {seconds} s cooldown");
        }
    }

    private static async Task CheckStunCooldownRuntimeAsync()
    {
        await using var sourceSocket = await RuntimePolicySessionSocket.CreateAsync();
        await using var targetSocket = await RuntimePolicySessionSocket.CreateAsync();
        var registry = new GameSessionRegistry(
            gameplayCatalogs: GameplayContentTestFixtures.Runtime);
        var joinedAt = DateTimeOffset.UtcNow.AddHours(-1);
        var source = Player(1_871, 171, GameDefaults.SpartaCamp, 0f);
        var target = Player(1_872, 172, GameDefaults.AthensCamp, 1f);
        Bind(registry, sourceSocket.Session, source, joinedAt);
        Bind(registry, targetSocket.Session, target, joinedAt);
        var handler = new GameClientHandler(
            sourceSocket.Session,
            new PvpControlStore(),
            registry,
            CharacterSnapshotReaderTestFixtures.Unused,
            WorldContentReaderTestFixtures.Empty);
        SetField(handler, "_account", new AccountIdentity(source.AccountId, "pvp-control-cooldown"));
        SetField(handler, "_character", source);
        SetField(handler, "_registered", true);
        SetField(handler, "_worldPresenceAnnounced", true);

        try
        {
            Check.True(
                TrainingDummyHostileStatusSkillCatalog.TryGet(79, out var stun10),
                "Stun 10 (79) has a PvP control entry");

            // 1. First cast is accepted and spends MP.
            var before = source.CurrentMp;
            await CastAsync(handler, source, target, stun10, 79);
            Check.Equal(
                before - stun10.ManaCost,
                source.CurrentMp,
                "first PvP Stun 10 is accepted and spends its MP");

            // 2. Recast inside the cooldown is refused: no MP, no second claim.
            var afterFirst = source.CurrentMp;
            await CastAsync(handler, source, target, stun10, 79);
            Check.Equal(
                afterFirst,
                source.CurrentMp,
                "PvP Stun 10 recast inside its 18 s cooldown is refused and spends no MP");

            // 3. The claim is the Magic.ini 18 s, not the cast interval.
            var claimedAt = DateTimeOffset.UtcNow;
            Check.True(!
                registry.TryClaimHostileSkillCooldown(
                    sourceSocket.Session, source, 79, TimeSpan.FromSeconds(18),
                    claimedAt.AddSeconds(17), out _, out _),
                "Stun 10 cooldown is still held 17 s after the cast");
            Check.True(
                registry.TryClaimHostileSkillCooldown(
                    sourceSocket.Session, source, 79, TimeSpan.FromSeconds(18),
                    claimedAt.AddSeconds(19), out _, out _),
                "Stun 10 cooldown has expired 19 s after the cast");

            // 4. A cast refused for MP starts no cooldown.
            Check.True(
                TrainingDummyHostileStatusSkillCatalog.TryGet(74, out var stun5),
                "Stun 5 (74) has a PvP control entry");
            SetMana(source, stun5.ManaCost - 1);
            await CastAsync(handler, source, target, stun5, 74);
            Check.Equal(
                stun5.ManaCost - 1,
                source.CurrentMp,
                "PvP Stun 5 without enough MP is refused");
            SetMana(source, 1_000);
            await CastAsync(handler, source, target, stun5, 74);
            Check.Equal(
                1_000 - stun5.ManaCost,
                source.CurrentMp,
                "a PvP Stun refused for MP holds no cooldown; the next cast is accepted");
        }
        finally
        {
            foreach (var (session, character) in new[]
                     {
                         (sourceSocket.Session, source),
                         (targetSocket.Session, target)
                     })
            {
                registry.Remove(session);
                registry.RemoveAccountSession(character.AccountId, session);
            }
        }
    }

    private static async Task CastAsync(
        GameClientHandler handler,
        GameCharacter source,
        GameCharacter target,
        HostileStatusEffectDefinition control,
        uint skillId)
    {
        var buffer = new byte[40];
        BinaryPrimitives.WriteUInt16LittleEndian(buffer, 40);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(2), Opcodes.SkillCast);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(4), WorldObjectIds.ForPlayer(source.Id));
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(8), skillId);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(16), WorldObjectIds.ForPlayer(target.Id));
        BinaryPrimitives.WriteSingleLittleEndian(buffer.AsSpan(24), source.PositionX);
        BinaryPrimitives.WriteSingleLittleEndian(buffer.AsSpan(28), source.PositionZ);
        BinaryPrimitives.WriteSingleLittleEndian(buffer.AsSpan(32), target.PositionX);
        BinaryPrimitives.WriteSingleLittleEndian(buffer.AsSpan(36), target.PositionZ);
        Check.True(SkillCastRequest.TryParse(buffer, out var cast), $"PvP control {skillId} packet parses");
        // Cooldown zero on the combat row: the route must take the control's
        // Magic.ini cooldown, not rely on the combat projection.
        var combat = new SkillCombatDefinition(
            (int)skillId, Target: 1, AffectObj: 0, Distance: control.Range, Range: 0f,
            Property: 0, Mp: control.ManaCost, Power1: 0m, Power2: 0m);
        var handled = await (Task<bool>)(PvpControlMethod.Invoke(
            handler,
            [new GamePacket(buffer), cast, combat, control, true, CancellationToken.None])
            ?? throw new InvalidOperationException("No task."));
        Check.True(handled, $"PvP control {skillId} is handled by the PvP control route");
    }

    private static GameCharacter Player(int id, int accountId, byte camp, float x)
    {
        var ownership = new PlayerOwnershipFence(new Guid(id, 0, 0, new byte[8]), 1);
        return new GameCharacter
        {
            Id = id,
            AccountId = accountId,
            Name = $"PvpControl{id}",
            CreatedUtc = DateTime.UtcNow,
            CurrentMap = 7,
            Camp = camp,
            Level = 120,
            Profession = 0,
            PositionX = x,
            PositionZ = 0f,
            CurrentHp = 100_000,
            MaxHp = 100_000,
            CurrentMp = 1_000,
            MaxMp = 1_000,
            CheckpointOwnerId = ownership.OwnerId,
            CheckpointOwnerGeneration = ownership.Generation,
            CalculatedStats = new CharacterStats
            {
                CharacterId = id,
                AccountId = accountId,
                Profession = 0,
                Level = 120,
                CurrentHp = 100_000,
                MaxHp = 100_000,
                CurrentMp = 1_000,
                MaxMp = 1_000,
                PhysicalAttack = 1_000,
                PhysicalDefense = 1_000,
                Hit = 5_000,
                Dodge = 100,
                BasicAttackIntervalMilliseconds = 1_500,
                BasicAttackRange = 10f
            }
        };
    }

    private static void Bind(
        GameSessionRegistry registry,
        Godswar.Server.Networking.ClientSession session,
        GameCharacter character,
        DateTimeOffset joinedAt)
    {
        registry.ReplaceAccountSession(character.AccountId, session);
        Check.True(
            registry.TryBindAccountSessionOwnership(
                character.AccountId,
                session,
                new PlayerOwnershipFence(character.CheckpointOwnerId, character.CheckpointOwnerGeneration)),
            "PvP control fixture binds ownership");
        registry.JoinMap(
            session,
            character.AccountId,
            character,
            WorldObjectIds.ForPlayer(character.Id),
            joinedAt: joinedAt);
    }

    private static void SetMana(GameCharacter character, int mana)
    {
        lock (character.VitalsSync)
        {
            character.CurrentMp = mana;
            character.MarkVitalsChanged();
        }
    }

    private static void SetField<T>(GameClientHandler handler, string name, T value) =>
        (typeof(GameClientHandler).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
         ?? throw new InvalidOperationException($"GameClientHandler.{name} was not found."))
        .SetValue(handler, value);

    private sealed class PvpControlStore : GameStoreTestStub;
}
