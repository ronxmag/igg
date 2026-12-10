using System.Collections.Concurrent;
using Godswar.Server.Application.WorldInstances;
using Godswar.Server.Domain.World.Instances;
using Godswar.Server.Game.WorldInstances;
using Godswar.Server.Networking;
using Godswar.Server.Packets;

namespace Godswar.Server.Game;

/// <summary>
/// HEMLOCK (the admin 28 Nov): Hemlock Island's run state (map 43, on top of the Training Ground runtime): the Hydra's seal
/// (two mini-bosses), the hot attack slider. The pattern of GameSessionRegistry.TitanIsles.cs, without difficulties and
/// without class-skill abilities (the Hydra keeps the Atlantis hydra's own attack).
/// </summary>
internal sealed partial class GameSessionRegistry
{
    private readonly ConcurrentDictionary<WorldInstanceId, ConcurrentDictionary<string, byte>> _hemlockMiniKills = new();

    /// <summary>Whether this instance is an admitted Hemlock run.</summary>
    internal bool IsHemlockIsleRun(WorldInstanceId instanceId) =>
        _trainingAdmissions.TryGetValue(instanceId, out var admission) &&
        string.Equals(admission.Ground.Key, HemlockIslePolicy.GroundKey, StringComparison.Ordinal);

    private void RecordHemlockIsleKill(WorldInstanceId instanceId, byte mapId, uint objectId, string templateKey)
    {
        if (mapId != HemlockIslePolicy.MapId || !HemlockIslePolicy.IsMiniBoss(templateKey))
        {
            return;
        }
        var killed = _hemlockMiniKills.GetOrAdd(instanceId, _ => new(StringComparer.Ordinal));
        if (!killed.TryAdd(templateKey, 0))
        {
            return;
        }
        bool live;
        lock (_gate)
        {
            live = _trainingAdmissions.ContainsKey(instanceId) && !_trainingTerminations.ContainsKey(instanceId);
        }
        if (!live)
        {
            // The run ended (and ForgetHemlockIsleRun may already have run) while this kill was recorded: drop the entry.
            _hemlockMiniKills.TryRemove(instanceId, out _);
            return;
        }
        var count = killed.Count;
        Console.WriteLine($"[hemlock] mini-boss slain instance={instanceId} object={objectId} template={templateKey} " +
            $"minis={count}/{HemlockIslePolicy.MiniBossKeys.Length}");
        var text = count >= HemlockIslePolicy.MiniBossKeys.Length
            ? "The seal breaks! The way to the Hydra's isle is open."
            : $"A Hemlock lord has fallen ({count} of {HemlockIslePolicy.MiniBossKeys.Length}).";
        BroadcastHemlockIsleNote(instanceId, text);
    }

    private void BroadcastHemlockIsleNote(WorldInstanceId instanceId, string text)
    {
        GameSessionContext[] members;
        lock (_gate)
        {
            members = _sessions.Values.Where(context => context.WorldReady && context.WorldInstanceId == instanceId).ToArray();
        }
        var packet = PacketBuilder.CenteredRedAnnouncement(text);
        foreach (var member in members)
        {
            // A cue only: a full queue skips it rather than disconnecting the player.
            if (member.Session.TryAdmitExactBatch([packet], out var write))
            {
                _ = write.ContinueWith(static task => _ = task.Exception, TaskScheduler.Default);
            }
        }
    }

    /// <summary>Whether the session's run has slain both mini-bosses (the Hydra's isle pads open).</summary>
    internal bool IsHemlockIsleSealBroken(ClientSession session) =>
        TryGetSessionWorldInstanceId(session, out var instanceId) &&
        _hemlockMiniKills.TryGetValue(instanceId, out var killed) &&
        killed.Count >= HemlockIslePolicy.MiniBossKeys.Length;

    private void ForgetHemlockIsleRun(WorldInstanceId instanceId) =>
        _hemlockMiniKills.TryRemove(instanceId, out _);

    /// <summary>Map 43: a monster's attack at hemlock.attack_percent of its base numbers.</summary>
    internal static MonsterCombatProfile ScaleHemlockIsleProfile(MonsterCombatProfile profile)
    {
        var percent = HemlockIslePolicy.AttackPercent;
        return percent == 100m ? profile : profile with
        {
            PhysicalAttack = TitanIslesPolicy.ScaleRating(profile.PhysicalAttack, percent),
            MagicAttack = TitanIslesPolicy.ScaleRating(profile.MagicAttack, percent)
        };
    }
}
