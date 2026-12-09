using System.Buffers.Binary;
using System.Reflection;
using System.Text;
using Godswar.Server.Application.Accounts;
using Godswar.Server.Application.World;
using Godswar.Server.Domain.World.Instances;
using Godswar.Server.Game;
using Godswar.Server.Networking;
using Godswar.Server.Packets;
using Godswar.Server.Protocol;
using Godswar.Server.State;

namespace Godswar.Server.ProtocolChecks;

internal static class PartySystemChecks
{
    public const string CheckName =
        "Five-player party and leader-only instance initiation";
    private static readonly MethodInfo HandlePacketMethod =
        typeof(GameClientHandler).GetMethod(
            "HandlePacketAsync",
            BindingFlags.Instance | BindingFlags.NonPublic) ??
        throw new InvalidOperationException(
            "GameClientHandler.HandlePacketAsync was not found.");

    public static async Task RunAsync()
    {
        CheckActionWireContract();

        await using var registry = new GameSessionRegistry();
        var players = Enumerable.Range(0, 6)
            .Select(CreatePlayer)
            .ToArray();
        try
        {
            foreach (var player in players)
            {
                registry.JoinMap(
                    player.Session,
                    player.Character.AccountId,
                    player.Character,
                    player.ObjectId);
            }

            var now = new DateTimeOffset(
                2026,
                8,
                24,
                12,
                0,
                0,
                TimeSpan.Zero);
            await CheckHandlerRoundTripAsync(
                registry,
                players,
                now);
            for (var index = 2;
                 index < PartyProtocol.MaximumMembers;
                 index++)
            {
                var invitation = registry.InvitePartyMember(
                    players[0].Session,
                    players[0].Character.Name,
                    players[index].Character.Name,
                    now.AddSeconds(index));
                Check.True(
                    invitation.Status == PartyOperationStatus.Applied,
                    $"party invitation {index}");
                Check.True(invitation.Deliveries.Count == 2, $"party invitation {index}: invite frame + envelope hint"); // PARTY-INVITE pi1
                CheckInvitePacket(
                    invitation.Deliveries[0].Packet,
                    players[0],
                    players[index]);

                var accepted = registry.AcceptPartyInvite(
                    players[index].Session,
                    players[0].Character.Name,
                    players[index].Character.Name,
                    now.AddSeconds(index));
                Check.True(
                    accepted.Status == PartyOperationStatus.Applied,
                    $"party acceptance {index}");
                Check.Equal(
                    index + 1,
                    accepted.Deliveries.Count,
                    $"party refresh recipient count {index}");
            }

            CheckFiveMemberLimit(registry, players, now);
            CheckLeaderAuthority(registry, players);
            CheckInvitationExpiry(registry, players, now);
        }
        finally
        {
            foreach (var player in players)
            {
                registry.Remove(player.Session);
                await player.Session.DisposeAsync();
            }
        }

        await CheckInviterNoticesAsync();
    }

    // O27: the inviter hears about a refusal, a timeout, an offline name, a
    // target already in a party, a full party and a non-leader invite; each is
    // one personal game-log line (10038 channel 1), never a dialog.
    private static async Task CheckInviterNoticesAsync()
    {
        await using var registry = new GameSessionRegistry();
        var players = Enumerable.Range(0, 7)
            .Select(CreatePlayer)
            .ToArray();
        var now = new DateTimeOffset(2026, 12, 2, 9, 0, 0, TimeSpan.Zero);
        try
        {
            foreach (var player in players)
            {
                registry.JoinMap(
                    player.Session,
                    player.Character.AccountId,
                    player.Character,
                    player.ObjectId);
            }
            var a = players[0];
            var b = players[1];
            var c = players[2];

            static void ExpectNotice(
                PartyOperationResult result,
                PartyOperationStatus status,
                ClientSession recipient,
                string text,
                string label)
            {
                Check.True(result.Status == status, $"{label}: status {result.Status}");
                Check.Equal(1, result.Deliveries.Count, $"{label}: one notice");
                Check.True(
                    ReferenceEquals(result.Deliveries[0].Recipient, recipient),
                    $"{label}: notice goes to the actor");
                Check.True(
                    result.Deliveries[0].Packet.AsSpan().SequenceEqual(
                        PacketBuilder.PersonalGameLog(text)),
                    $"{label}: notice is \"{text}\"");
            }

            // Refusal.
            var invite = registry.InvitePartyMember(a.Session, a.Character.Name, b.Character.Name, now);
            Check.True(invite.Invitation is not null, "an applied invite carries its timeout ticket");
            // PARTY-INVITE pi1: two minutes to answer, and the invitee gets the envelope hint after the invite frame.
            Check.True(invite.Invitation!.ExpiresAt == now.AddMinutes(2), "an invitation lasts two minutes");
            Check.True(
                invite.Deliveries.Count == 2 &&
                ReferenceEquals(invite.Deliveries[0].Recipient, b.Session) &&
                ReferenceEquals(invite.Deliveries[1].Recipient, b.Session) &&
                invite.Deliveries[1].Packet.AsSpan().SequenceEqual(PacketBuilder.PersonalGameLog(
                    $"{a.Character.Name} invited you to a party: click the blinking envelope under the minimap to answer (2 minutes).")),
                "the invitee gets the invite frame, then the envelope hint");
            ExpectNotice(
                registry.RejectPartyInvite(b.Session, a.Character.Name, b.Character.Name, now.AddSeconds(5)),
                PartyOperationStatus.Applied,
                a.Session,
                $"{b.Character.Name} declined your party invitation.",
                "refusal");
            Check.True(
                registry.ExpirePartyInvitation(invite.Invitation!, now.AddMinutes(3)) is null,
                "a refused invitation does not also time out");

            // Offline / unknown name.
            ExpectNotice(
                registry.InvitePartyMember(a.Session, a.Character.Name, "Nobody", now),
                PartyOperationStatus.TargetUnavailable,
                a.Session,
                "Nobody is not online or cannot be reached.",
                "offline target");
            ExpectNotice(
                registry.InvitePartyMember(a.Session, a.Character.Name, "Bad\u0001Name", now),
                PartyOperationStatus.TargetUnavailable,
                a.Session,
                "That player is not online or cannot be reached.",
                "control bytes in the name fall back to generic text");

            // Timeout: the lazy prune of a later call must not swallow it.
            var timed = registry.InvitePartyMember(a.Session, a.Character.Name, b.Character.Name, now);
            Check.True(
                registry.ExpirePartyInvitation(timed.Invitation!, now.AddSeconds(90)) is null,
                "the timer does nothing before the deadline");
            registry.InvitePartyMember(c.Session, c.Character.Name, players[3].Character.Name, now.AddMinutes(4));
            ExpectNotice(
                registry.AcceptPartyInvite(b.Session, a.Character.Name, b.Character.Name, now.AddMinutes(4)),
                PartyOperationStatus.InvitationMissing,
                b.Session,
                "The party invitation has expired.",
                "late accept");
            Check.True(
                registry.RejectPartyInvite(b.Session, a.Character.Name, b.Character.Name, now.AddMinutes(4))
                    .Deliveries.Count == 0,
                "a late refusal sends nothing (the timeout line covers it)");
            var unanswered = registry.ExpirePartyInvitation(timed.Invitation!, now.AddMinutes(4));
            Check.True(
                unanswered is not null &&
                ReferenceEquals(unanswered.Recipient, a.Session) &&
                unanswered.Packet.AsSpan().SequenceEqual(PacketBuilder.PersonalGameLog(
                    $"{b.Character.Name} did not answer your party invitation.")),
                "an unanswered invitation tells the inviter once");
            Check.True(
                registry.ExpirePartyInvitation(timed.Invitation!, now.AddMinutes(5)) is null,
                "the timeout line is sent only once");

            // Re-invite race: the first timer must not cancel the second invite.
            var first = registry.InvitePartyMember(a.Session, a.Character.Name, b.Character.Name, now.AddMinutes(10));
            var second = registry.InvitePartyMember(a.Session, a.Character.Name, b.Character.Name, now.AddMinutes(11));
            Check.True(
                registry.ExpirePartyInvitation(first.Invitation!, now.AddMinutes(12.2)) is null,
                "a replaced invitation's timer stays silent");
            Check.True(
                registry.AcceptPartyInvite(b.Session, a.Character.Name, b.Character.Name, now.AddMinutes(12.2)).Status ==
                    PartyOperationStatus.Applied,
                "the newer invitation can still be accepted");

            // Already in a party (b is now in a's party), full party, not leader.
            ExpectNotice(
                registry.InvitePartyMember(c.Session, c.Character.Name, b.Character.Name, now.AddMinutes(13)),
                PartyOperationStatus.AlreadyInParty,
                c.Session,
                $"{b.Character.Name} is already in a party.",
                "target already in a party");
            ExpectNotice(
                registry.InvitePartyMember(b.Session, b.Character.Name, c.Character.Name, now.AddMinutes(13)),
                PartyOperationStatus.NotLeader,
                b.Session,
                "Only the party leader can invite players.",
                "non-leader invite");
            for (var index = 2; index < PartyProtocol.MaximumMembers; index++)
            {
                registry.InvitePartyMember(a.Session, a.Character.Name, players[index].Character.Name, now.AddMinutes(14));
                Check.True(
                    registry.AcceptPartyInvite(
                        players[index].Session,
                        a.Character.Name,
                        players[index].Character.Name,
                        now.AddMinutes(14)).Status == PartyOperationStatus.Applied,
                    $"fill party member {index}");
            }
            ExpectNotice(
                registry.InvitePartyMember(a.Session, a.Character.Name, players[6].Character.Name, now.AddMinutes(15)),
                PartyOperationStatus.PartyFull,
                a.Session,
                "Your party is full.",
                "full party");
            Check.True(
                registry.InvitePartyMember(a.Session, a.Character.Name, a.Character.Name, now.AddMinutes(15))
                    .Deliveries.Count == 0,
                "inviting yourself stays silent");
        }
        finally
        {
            foreach (var player in players)
            {
                registry.Remove(player.Session);
                await player.Session.DisposeAsync();
            }
        }
    }

    private static async Task CheckHandlerRoundTripAsync(
        GameSessionRegistry registry,
        IReadOnlyList<PartyCheckPlayer> players,
        DateTimeOffset now)
    {
        var worldContent = PinnedWorldContentReader.Create(
            "party-system-check-v1",
            [(short)GameDefaults.AthensCapitalMap],
            [],
            [],
            [],
            now);
        var leaderHandler = CreateHandler(
            registry,
            players[0],
            worldContent);
        var memberHandler = CreateHandler(
            registry,
            players[1],
            worldContent);

        await InvokeHandlerAsync(
            leaderHandler,
            PacketBuilder.PartyAction(
                Opcodes.PartyInvite,
                0x00001448,
                players[0].Character.Name,
                players[1].Character.Name));
        var invitedPackets = players[1].Transport.ReadLegacyPackets();
        // PARTY-INVITE pi1: the invite frame, then the game-log envelope hint.
        Check.True(
            invitedPackets.Count == 2 &&
            invitedPackets[1].AsSpan().SequenceEqual(PacketBuilder.PersonalGameLog(
                $"{players[0].Character.Name} invited you to a party: click the blinking envelope under the minimap to answer (2 minutes).")),
            "the invited client gets the invite frame and then the envelope hint on the wire");
        CheckInvitePacket(
            invitedPackets[0],
            players[0],
            players[1]);

        await InvokeHandlerAsync(
            memberHandler,
            PacketBuilder.PartyAction(
                Opcodes.PartyAccept,
                0x00001448,
                players[0].Character.Name,
                players[1].Character.Name));
        var leaderPackets = players[0].Transport.ReadLegacyPackets();
        var memberPackets = players[1].Transport.ReadLegacyPackets();
        CheckRefreshWireContract(
            leaderPackets.Single(),
            memberPackets.Last(),
            players);
        Check.True(
            registry.GetPartyMembership(players[0].Session) is
            {
                IsLeader: true,
                MemberCharacterIds.Count: 2
            },
            "native invite and accept ingress creates the party");

        var leaderBeforeMovement =
            players[0].Transport.ReadLegacyPackets().Count;
        var memberBeforeMovement =
            players[1].Transport.ReadLegacyPackets().Count;
        await InvokeHandlerAsync(
            memberHandler,
            CreateWalkPacket(77f, 31f));
        var leaderMovementRefresh = players[0].Transport
            .ReadLegacyPackets()
            .Skip(leaderBeforeMovement)
            .Single(IsPartyRefresh);
        var memberMovementRefresh = players[1].Transport
            .ReadLegacyPackets()
            .Skip(memberBeforeMovement)
            .Single(IsPartyRefresh);
        foreach (var refresh in new[]
                 {
                     leaderMovementRefresh,
                     memberMovementRefresh
                 })
        {
            Check.Equal(
                players[1].Character.CurrentMap,
                ReadMemberMapId(refresh, 1),
                "party movement refresh carries the current map");
            Check.Equal(
                77f,
                ReadMemberPositionX(refresh, 1),
                "party movement refresh carries the current X coordinate");
            Check.Equal(
                31f,
                ReadMemberPositionZ(refresh, 1),
                "party movement refresh carries the current Z coordinate");
        }
    }

    private static GameClientHandler CreateHandler(
        GameSessionRegistry registry,
        PartyCheckPlayer player,
        IWorldContentReader worldContent)
    {
        var handler = new GameClientHandler(
            player.Session,
            new PartyGameStore(),
            registry,
            CharacterSnapshotReaderTestFixtures.Unused,
            worldContent);
        SetHandlerField(
            handler,
            "_account",
            new AccountIdentity(
                player.Character.AccountId,
                $"party-check-{player.Character.AccountId}"));
        SetHandlerField(handler, "_character", player.Character);
        return handler;
    }

    private static async Task InvokeHandlerAsync(
        GameClientHandler handler,
        byte[] clearPacket)
    {
        var task = HandlePacketMethod.Invoke(
            handler,
            [new GamePacket(clearPacket), CancellationToken.None]) as Task ??
            throw new InvalidOperationException(
                "Party handler did not return a task.");
        await task;
    }

    private static void SetHandlerField<T>(
        GameClientHandler handler,
        string name,
        T value) =>
        (typeof(GameClientHandler).GetField(
            name,
            BindingFlags.Instance | BindingFlags.NonPublic) ??
         throw new InvalidOperationException(
             $"GameClientHandler.{name} was not found."))
        .SetValue(handler, value);

    private static void CheckActionWireContract()
    {
        var packet = PacketBuilder.PartyAction(
            Opcodes.PartyInvite,
            700_001,
            "Leader",
            "Member");
        Check.Equal(
            PartyProtocol.ActionPacketBytes,
            packet.Length,
            "party action byte length");
        Check.True(
            PartyProtocol.TryReadAction(
                new GamePacket(packet),
                out var action) &&
            action.ClaimedObjectId == 700_001 &&
            action.FirstName == "Leader" &&
            action.SecondName == "Member",
            "party action parser uses both fixed native name fields");

        var malformed = packet[..^1];
        Check.True(
            !PartyProtocol.TryReadAction(
                new GamePacket(malformed),
                out _),
            "party actions require exact declared and actual length");
    }

    private static void CheckInvitePacket(
        byte[] packet,
        PartyCheckPlayer leader,
        PartyCheckPlayer target)
    {
        Check.Equal(
            Opcodes.PartyInvite,
            BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(2)),
            "party invitation opcode");
        Check.Equal(
            leader.ObjectId,
            BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(4)),
            "party invitation leader object ID");
        Check.Equal(
            leader.Character.Name,
            ReadName(packet.AsSpan(8, 64)),
            "party invitation leader name");
        Check.Equal(
            target.Character.Name,
            ReadName(packet.AsSpan(72, 64)),
            "party invitation target name");
    }

    private static void CheckRefreshWireContract(
        byte[] leaderPacket,
        byte[] memberPacket,
        IReadOnlyList<PartyCheckPlayer> players)
    {
        Check.Equal(
            PartyProtocol.RefreshPacketBytes,
            leaderPacket.Length,
            "party refresh byte length");
        Check.Equal(
            Opcodes.PartyRefresh,
            BinaryPrimitives.ReadUInt16LittleEndian(
                leaderPacket.AsSpan(2)),
            "party refresh opcode");
        Check.Equal(
            0x00001448u,
            ReadMemberObjectId(leaderPacket, 0),
            "leader sees itself in the native local namespace");
        Check.Equal(
            players[0].ObjectId,
            ReadMemberObjectId(memberPacket, 0),
            "member sees the leader's world object ID first");
        Check.Equal(
            0x00001448u,
            ReadMemberObjectId(memberPacket, 1),
            "member sees itself in the native local namespace");
        Check.Equal(
            players[0].Character.Name,
            ReadMemberName(leaderPacket, 0),
            "party refresh keeps leader in record zero");
        Check.Equal(
            uint.MaxValue,
            ReadMemberObjectId(leaderPacket, 2),
            "unused party records use the native empty sentinel");
        // PARTY-FIXES: every member's class reaches the client's own field for that record.
        foreach (var packet in new[] { leaderPacket, memberPacket })
        {
            Check.Equal(
                players[0].Character.Profession,
                ReadMemberProfession(packet, 0),
                "party refresh leader class sits at record +16");
            Check.Equal(
                players[1].Character.Profession,
                ReadMemberProfession(packet, 1),
                "party refresh teammate class sits at record +80");
            Check.Equal(
                players[1].Character.Name,
                ReadMemberName(packet, 1),
                "party refresh teammate name starts at record +16");
        }
    }

    private static void CheckFiveMemberLimit(
        GameSessionRegistry registry,
        IReadOnlyList<PartyCheckPlayer> players,
        DateTimeOffset now)
    {
        var leader = players[0];
        var sixth = players[5];
        var membership = registry.GetPartyMembership(leader.Session) ??
            throw new InvalidOperationException(
                "The five-member party was not retained.");
        Check.True(
            membership.IsLeader &&
            membership.MemberCharacterIds.SequenceEqual(
                players.Take(5).Select(player => player.Character.Id)),
            "party authority retains exactly five ordered members");

        var overflow = registry.InvitePartyMember(
            leader.Session,
            leader.Character.Name,
            sixth.Character.Name,
            now.AddMinutes(1));
        Check.True(
            overflow.Status == PartyOperationStatus.PartyFull,
            "sixth party member is rejected");
        Check.True(
            registry.GetPartyMembership(sixth.Session) is null,
            "rejected sixth player remains outside the party");

        var memberInvite = registry.InvitePartyMember(
            players[1].Session,
            players[1].Character.Name,
            sixth.Character.Name,
            now.AddMinutes(1));
        Check.True(
            memberInvite.Status == PartyOperationStatus.NotLeader,
            "non-leader cannot invite another member");
    }

    private static void CheckLeaderAuthority(
        GameSessionRegistry registry,
        IReadOnlyList<PartyCheckPlayer> players)
    {
        Check.True(
            registry.CanInitiateInstance(players[0].Session) &&
            !registry.CanInitiateInstance(players[1].Session) &&
            registry.CanInitiateInstance(players[5].Session),
            "only a party leader may initiate while solo players remain valid");

        var changed = registry.ChangePartyLeader(
            players[0].Session,
            players[0].Character.Name,
            players[1].Character.Name);
        Check.True(
            changed.Status == PartyOperationStatus.Applied,
            "leader transfer succeeds");
        Check.True(
            !registry.CanInitiateInstance(players[0].Session) &&
            registry.CanInitiateInstance(players[1].Session),
            "instance authority follows the transferred leadership");

        var formerLeaderDissolve = registry.DissolveParty(
            players[0].Session,
            players[0].Character.Name);
        Check.True(
            formerLeaderDissolve.Status == PartyOperationStatus.NotLeader,
            "former leader cannot dissolve the party");
        var dissolved = registry.DissolveParty(
            players[1].Session,
            players[1].Character.Name);
        Check.True(
            dissolved.Status == PartyOperationStatus.Applied &&
            dissolved.Deliveries.Count == 5 &&
            dissolved.Deliveries.All(delivery =>
                BinaryPrimitives.ReadUInt16LittleEndian(
                    delivery.Packet.AsSpan(2)) == Opcodes.PartyDestroy) &&
            players.Take(5).All(player =>
                registry.GetPartyMembership(player.Session) is null),
            "current leader dissolves and resets every member");
    }

    private static void CheckInvitationExpiry(
        GameSessionRegistry registry,
        IReadOnlyList<PartyCheckPlayer> players,
        DateTimeOffset now)
    {
        var invite = registry.InvitePartyMember(
            players[5].Session,
            players[5].Character.Name,
            players[0].Character.Name,
            now);
        Check.True(
            invite.Status == PartyOperationStatus.Applied,
            "solo invitation is issued");
        var expired = registry.AcceptPartyInvite(
            players[0].Session,
            players[5].Character.Name,
            players[0].Character.Name,
            now.AddMinutes(2));
        Check.True(
            expired.Status == PartyOperationStatus.InvitationMissing,
            "expired invitation cannot create a party");
    }

    private static PartyCheckPlayer CreatePlayer(int index)
    {
        var character = new GameCharacter
        {
            Id = 1_000 + index,
            AccountId = 2_000 + index,
            RealmId = RealmId.Tempest,
            Name = $"Party{index + 1}",
            CurrentMap = GameDefaults.AthensCapitalMap,
            CurrentHp = 1_200 + index,
            MaxHp = 1_500 + index,
            Level = 20 + index,
            Profession = checked((byte)(index % 4)),
            PositionX = 10 + index,
            PositionZ = 20 + index
        };
        return new PartyCheckPlayer(
            new FactionCrierCaptureTransport(),
            character,
            checked((uint)(700_001 + index)));
    }

    private static uint ReadMemberObjectId(byte[] packet, int index) =>
        BinaryPrimitives.ReadUInt32LittleEndian(
            packet.AsSpan(
                4 + index * PartyProtocol.RefreshMemberBytes,
                sizeof(uint)));

    private static short ReadMemberMapId(byte[] packet, int index) =>
        BinaryPrimitives.ReadInt16LittleEndian(
            packet.AsSpan(
                4 + index * PartyProtocol.RefreshMemberBytes + 82,
                sizeof(short)));

    private static float ReadMemberPositionX(byte[] packet, int index) =>
        BinaryPrimitives.ReadSingleLittleEndian(
            packet.AsSpan(
                4 + index * PartyProtocol.RefreshMemberBytes + 84,
                sizeof(float)));

    private static float ReadMemberPositionZ(byte[] packet, int index) =>
        BinaryPrimitives.ReadSingleLittleEndian(
            packet.AsSpan(
                4 + index * PartyProtocol.RefreshMemberBytes + 92,
                sizeof(float)));

    // PARTY-FIXES: record 0 (leader) is class +16, name +17; records 1-4 are name +16..79, class +80.
    private static string ReadMemberName(byte[] packet, int index) =>
        ReadName(packet.AsSpan(
            4 + index * PartyProtocol.RefreshMemberBytes + (index == 0 ? 17 : 16),
            index == 0 ? 65 : 64));

    private static byte ReadMemberProfession(byte[] packet, int index) =>
        packet[4 + index * PartyProtocol.RefreshMemberBytes + (index == 0 ? 16 : 80)];

    private static string ReadName(ReadOnlySpan<byte> bytes)
    {
        var end = bytes.IndexOf((byte)0);
        if (end >= 0)
        {
            bytes = bytes[..end];
        }

        return Encoding.ASCII.GetString(bytes);
    }

    private static bool IsPartyRefresh(byte[] packet) =>
        packet.Length == PartyProtocol.RefreshPacketBytes &&
        BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(2)) ==
            Opcodes.PartyRefresh;

    private static byte[] CreateWalkPacket(float x, float z)
    {
        var packet = new byte[20];
        BinaryPrimitives.WriteUInt16LittleEndian(
            packet,
            checked((ushort)packet.Length));
        BinaryPrimitives.WriteUInt16LittleEndian(
            packet.AsSpan(2),
            Opcodes.Walk);
        BinaryPrimitives.WriteUInt32LittleEndian(
            packet.AsSpan(4),
            0xA5A5_0001u);
        BinaryPrimitives.WriteSingleLittleEndian(packet.AsSpan(8), x);
        BinaryPrimitives.WriteSingleLittleEndian(packet.AsSpan(12), z);
        BinaryPrimitives.WriteSingleLittleEndian(packet.AsSpan(16), 1f);
        return packet;
    }

    private sealed record PartyCheckPlayer(
        FactionCrierCaptureTransport Transport,
        GameCharacter Character,
        uint ObjectId)
    {
        public ClientSession Session { get; } = new(Transport);
    }

    private sealed class PartyGameStore : GameStoreTestStub;
}
