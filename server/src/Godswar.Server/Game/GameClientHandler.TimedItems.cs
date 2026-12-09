using System.Globalization;
using Godswar.Server.Application.Finalise2;
using Godswar.Server.Domain.World.Instances;
using Godswar.Server.State;

namespace Godswar.Server.Game;

/// <summary>
/// TIMED-ITEMS (the admin, 8 Dec 2026): "timed effect and disappear after consuming but their ability works for that time
/// ... This is not time online but rather time from activated." Chat Bubble 1/2 (4110/4111), Olive Branch (4120,
/// 4541-4543), Hermes Hood (4130) and Cypress Leave (4140) are consumed on use; the effect runs on wall-clock time
/// from that moment, across logouts, realm handoffs and restarts.
/// <list type="bullet">
/// <item>Olive Branch: the peace (status 650-652 and <see cref="GameCharacter.PeaceUntil"/>) was memory only and
/// ended at logout. It is now stored in public.peace_state and put back at world entry with the time that is left,
/// so the Harmony icon counts down the true remainder.</item>
/// <item>Cypress Leave: when the mask runs out, nearby players get the real name again (it stayed "Masked Man" until
/// the wearer was next re-spawned for them).</item>
/// <item>The client has no countdown for the bubble, hood or mask (Magic.ini Status=-1, no Status.ini entry), so
/// world entry says once, in the info window, what is still running and for how long. Not a pop-up.</item>
/// </list>
/// </summary>
internal sealed partial class GameClientHandler
{
    private bool _timedEffectsRestored;
    private CancellationTokenSource? _maskExpiry;
    private Task? _maskExpiryTask;

    /// <summary>TIMED-ITEMS: an Olive Branch went on; keep it until <paramref name="until"/> (wall clock).</summary>
    private async Task StorePeaceAsync(uint itemId, SkillStatusEffectDefinition peace, DateTimeOffset until,
        CancellationToken cancellationToken)
    {
        if (_character is not { } character) return;
        var latest = await RunEventsNpcAsync(async tx =>
        {
            await tx.ScalarAsync("""
                INSERT INTO public.peace_state (character_id, kind, item_id, expires_at) VALUES (@c, @k, @i, @e)
                ON CONFLICT (character_id, kind) DO UPDATE SET item_id = EXCLUDED.item_id, expires_at = EXCLUDED.expires_at;
                """, ("k", peace.Kind), ("i", checked((int)itemId)), ("e", until));
            return await tx.ScalarAsync(
                "SELECT extract(epoch FROM max(expires_at))::bigint FROM public.peace_state WHERE character_id = @c AND expires_at > now();");
        }, (object?)null, cancellationToken);
        // Without the store (or if it failed) the peace still holds for this session, as before.
        var stored = latest is null or DBNull ? until : DateTimeOffset.FromUnixTimeSeconds(Convert.ToInt64(latest));
        character.PeaceUntil = Max(character.PeaceUntil, Max(until, stored));
        Console.WriteLine($"[timed-items] peace character={character.Name} item={itemId} kind={peace.Kind} until={until:O}");
        await UpdateFactionPvpProjectionAsync(cancellationToken); // viewers get the protected PK byte now, not at the next step
    }

    /// <summary>
    /// TIMED-ITEMS: once per session, after this player's presence went out: stored peace back on, the mask timer
    /// armed, and one info line with what is still running.
    /// </summary>
    private async Task RestoreTimedItemEffectsAsync(CancellationToken cancellationToken)
    {
        if (_timedEffectsRestored || _character is not { } character) return;
        _timedEffectsRestored = true;
        try
        {
            var now = DateTimeOffset.UtcNow;
            var rows = await RunEventsNpcAsync(async tx => await tx.RowsAsync(
                "SELECT item_id, extract(epoch FROM expires_at)::bigint FROM public.peace_state WHERE character_id = @c AND expires_at > now();"),
                new List<object?[]>(), cancellationToken);
            var running = new List<(string Label, TimeSpan Left)>();
            foreach (var (definition, until) in PlanPeaceRestore(
                         rows.Select(static row => (Convert.ToUInt32(row[0]), DateTimeOffset.FromUnixTimeSeconds(Convert.ToInt64(row[1])))),
                         now,
                         // As on use: no peace in dungeons, on the battlefield, or on a branch's excluded maps.
                         // The row is kept, so the peace comes back on a map where it works.
                         itemId => StatusItemPolicy.PeaceAllowedOn(itemId, character.CurrentMap,
                             DynamicDungeonContentMapPolicy.IsDynamicDungeonMap(character.CurrentMap))))
            {
                if (await _registry.ApplyRuntimeStatusAndPublishAsync(_session, definition, now, "status-item-restore",
                        cancellationToken))
                {
                    character.PeaceUntil = Max(character.PeaceUntil, until);
                    running.Add(("Olive Branch", until - now));
                }
            }

            if (running.Count > 0)
                await UpdateFactionPvpProjectionAsync(cancellationToken); // presence went out before the peace was back

            if (await CurrentChatBubbleStyleAsync(cancellationToken) != 0)
                running.Add(("Chat bubble", _chatBubbleExpires - now));
            if (HermesHoods.IsActive(character.Id) && HermesHoods.TryGetExpiry(character.Id, out var hood))
                running.Add(("Hermes Hood", hood - now));
            if (MaskedNames.TryGetExpiry(character.Id, out var mask))
            {
                running.Add(("Masked Man", mask - now));
                ScheduleMaskExpiry(cancellationToken);
            }

            var line = TimedEffectsLine(running);
            if (line is not null)
            {
                await SendInfoLineAsync(line, InfoTabOther, cancellationToken);
            }
            Console.WriteLine($"[timed-items] restore character={character.Name} {line ?? "none"}");
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Console.WriteLine($"[timed-items] restore failed character={character.Name}: {error.GetType().Name}: {error.Message}");
        }
    }

    /// <summary>Stored peace rows still running, as definitions that last only the time left.</summary>
    internal static List<(SkillStatusEffectDefinition Definition, DateTimeOffset Until)> PlanPeaceRestore(
        IEnumerable<(uint ItemId, DateTimeOffset ExpiresAt)> rows,
        DateTimeOffset now,
        Func<uint, bool>? allowedHere = null)
    {
        var plan = new List<(SkillStatusEffectDefinition, DateTimeOffset)>();
        foreach (var (itemId, expiresAt) in rows)
        {
            var left = expiresAt - now;
            if (left < TimeSpan.FromSeconds(1) || !StatusItemPolicy.TryGetPeace(itemId, out var peace) ||
                allowedHere?.Invoke(itemId) == false) continue;
            var duration = left < peace.Duration ? left : peace.Duration; // never longer than one branch
            plan.Add((peace with { Duration = duration }, now + duration));
        }
        return plan;
    }

    /// <summary>"Still running: Hermes Hood 21m, Olive Branch 1h 05m", or null when nothing runs.</summary>
    internal static string? TimedEffectsLine(IEnumerable<(string Label, TimeSpan Left)> running)
    {
        var parts = running.Where(static e => e.Left > TimeSpan.Zero)
            .Select(static e => $"{e.Label} {TimeLeft(e.Left)}")
            .ToList();
        return parts.Count == 0 ? null : "Still running: " + string.Join(", ", parts);
    }

    internal static string TimeLeft(TimeSpan left)
    {
        var minutes = (long)Math.Ceiling(left.TotalMinutes);
        if (minutes < 60) return minutes.ToString(CultureInfo.InvariantCulture) + "m";
        if (minutes < 24 * 60)
            return string.Create(CultureInfo.InvariantCulture, $"{minutes / 60}h {minutes % 60:00}m");
        return string.Create(CultureInfo.InvariantCulture, $"{minutes / (24 * 60)}d {minutes / 60 % 24}h");
    }

    private static DateTimeOffset Max(DateTimeOffset left, DateTimeOffset right) => left > right ? left : right;

    /// <summary>TIMED-ITEMS: when the mask runs out, re-announce this player so viewers get the real name.</summary>
    private void ScheduleMaskExpiry(CancellationToken cancellationToken)
    {
        if (_character is not { } character || !MaskedNames.TryGetExpiry(character.Id, out var until)) return;
        // As the hood timer (W14): cancel the old one, dispose its source once its task has ended.
        var (previous, previousTask) = (_maskExpiry, _maskExpiryTask);
        previous?.Cancel();
        if (previous is not null)
            _ = (previousTask ?? Task.CompletedTask).ContinueWith(_ => previous.Dispose(), TaskScheduler.Default);
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _maskExpiry = lifetime;
        var characterId = character.Id;
        _maskExpiryTask = Task.Run(async () =>
        {
            try
            {
                var wait = until - DateTimeOffset.UtcNow + TimeSpan.FromSeconds(1);
                if (wait > TimeSpan.Zero) await Task.Delay(wait, lifetime.Token);
                await _characterStateGate.WaitAsync(lifetime.Token);
                try
                {
                    if (_character?.Id == characterId && !MaskedNames.IsMasked(characterId))
                    {
                        Console.WriteLine($"[cypress-leave] expired character={_character.Name}");
                        await BroadcastEquipmentRefreshAsync("cypress-leave-expired", lifetime.Token);
                    }
                }
                finally
                {
                    _characterStateGate.Release();
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                Console.Error.WriteLine($"[cypress-leave] expiry refresh failed: {error.GetType().Name}: {error.Message}");
            }
        });
    }

    /// <summary>TIMED-ITEMS: session end joins the mask timer before the state gate is disposed (the W14 rule).</summary>
    private async Task StopMaskExpiryAsync()
    {
        var (cancellation, task) = (_maskExpiry, _maskExpiryTask);
        (_maskExpiry, _maskExpiryTask) = (null, null);
        if (cancellation is null) return;
        cancellation.Cancel();
        try
        {
            if (task is not null) await task;
        }
        catch (OperationCanceledException) { }
        finally
        {
            cancellation.Dispose();
        }
    }
}
