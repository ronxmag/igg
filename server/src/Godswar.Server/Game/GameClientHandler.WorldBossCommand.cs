using Godswar.Server.Application.Operators;
using Godswar.Server.Protocol;
using Godswar.Server.Packets;

namespace Godswar.Server.Game;

/// <summary>IG3 / IG3A: the GMs' <c>/bosses</c> chat command (moved out of AfkRevival.cs when it became GM only).</summary>
internal sealed partial class GameClientHandler
{
    // IG3 (the admin 25 Nov: a chat command listing every world boss, where it is and when it next appears).
    // IG3A (the admin 25 Nov: "dont implement this. GM command only."): GMs only. For anyone else the line is not recognised
    // (false, nothing sent, no cooldown touched), so it goes on to the other commands and then chat exactly as before IG3.
    private static readonly string[] WorldBossCommandWords = ["/bosses"];
    private static readonly TimeSpan WorldBossCommandCooldown = TimeSpan.FromSeconds(10);
    private DateTimeOffset _worldBossCommandAt;

    private async Task<bool> TryHandleWorldBossCommandAsync(GamePacket packet, CancellationToken cancellationToken)
    {
        if (_character is null || !TryReadTalkText(packet.Payload, out var text) ||
            DeveloperCommandText.FindCommandOffset(text, WorldBossCommandWords, out _) < 0)
        {
            return false;
        }

        // IG3A: the same GM test as every other GM chat command (HasOperatorAuthorityAsync: character GM flag or the
        // allowed account list, with developer commands on), checked before the cooldown so a non-GM learns nothing.
        if (_account is null || !await HasOperatorAuthorityAsync(cancellationToken))
        {
            return false;
        }

        if (await RefuseSwitchedOffCommandAsync(packet, // IG3A: switchable like every GM command (gm_power_policy)
                GmPowerPolicy.CommandKey(WorldBossCommandWords[0]), cancellationToken))
        {
            return true;
        }

        var now = DateTimeOffset.UtcNow;
        if (now - _worldBossCommandAt < WorldBossCommandCooldown)
        {
            await _session.SendAsync(PacketBuilder.ServerNote("Wait a few seconds before asking for the boss list again."),
                cancellationToken, "WorldBossTimers");
            return true;
        }

        _worldBossCommandAt = now;
        var lines = await _registry.WorldBossTimerLinesAsync(_character.Camp, cancellationToken);
        await _session.SendAsync(PacketBuilder.ServerNote("World bosses:"), cancellationToken, "WorldBossTimers");
        foreach (var line in lines)
        {
            await _session.SendAsync(PacketBuilder.ServerNote(line), cancellationToken, "WorldBossTimers");
        }

        Console.WriteLine($"[world-boss-timers] character={_character.Name} lines={lines.Count}");
        return true;
    }
}
