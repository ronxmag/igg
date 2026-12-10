using Godswar.Server.Protocol;
using Godswar.Server.State;

namespace Godswar.Server.Game;

internal sealed partial class GameClientHandler
{
    /// <summary>
    /// IG4 player command <c>/stats</c> (any account): the hidden server-calculated stats for the client's "More stats"
    /// page (<see cref="MoreStatsCommand"/>). Consumed here, never echoed to map chat. GODSWAR_MORE_STATS=0 turns it off.
    /// </summary>
    private async Task<bool> HandlePlayerMoreStatsCommandAsync(
        GamePacket packet,
        CancellationToken cancellationToken)
    {
        if (!TryReadTalkText(packet.Payload, out var text))
        {
            return false;
        }

        var offset = DeveloperCommandText.FindBodyOffset(text);
        if (offset < 0 || !MoreStatsCommand.Matches(text[offset..]))
        {
            return false;
        }

        if (_account is null || _character is null)
        {
            return true;
        }

        if (string.Equals(Environment.GetEnvironmentVariable("GODSWAR_MORE_STATS")?.Trim(), "0", StringComparison.Ordinal))
        {
            await SendDeveloperItemFeedbackAsync(packet, MoreStatsCommand.Prefix + "off", cancellationToken);
            return true;
        }

        if (_character.CalculatedStats is null)
        {
            await SendDeveloperItemFeedbackAsync(packet, MoreStatsCommand.Prefix + "wait", cancellationToken);
            return true;
        }

        await SendDeveloperItemFeedbackAsync(
            packet,
            MoreStatsCommand.Format(CharacterStats.FromCharacter(_character)),
            cancellationToken);
        return true;
    }
}
