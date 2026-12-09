using Godswar.Server.Application.Titles;
using Godswar.Server.State;

namespace Godswar.Server.Game;

internal sealed partial class GameClientHandler
{
    /// <summary>
    /// TITLE-EXPIRY: read this character's timed title end dates so the next title list (10196) shows the time left.
    /// Best effort: a failure leaves the list as it was (titles shown as permanent) and the 30 s sweep fills it in.
    /// </summary>
    private async Task LoadTitleExpiriesAsync(CancellationToken cancellationToken)
    {
        if (!TitleExpiryPolicy.IsEnabled || _character is not { } character || _store is not ITitleExpiryStore store)
        {
            return;
        }

        try
        {
            character.TitleExpiresAt = await store.ReadTimedTitlesAsync(character.Id, cancellationToken);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Console.WriteLine($"[title-expiry] read failed character={character.Name}: {error.Message}");
        }
    }
}
