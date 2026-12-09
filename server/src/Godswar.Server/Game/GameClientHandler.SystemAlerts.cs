using Godswar.Server.Application.SystemAlerts;
using Godswar.Server.State;

namespace Godswar.Server.Game;

// IG2 System alerts: the game-side hooks of the NEW alerts (all off by default). Each one checks SystemAlerts.HookOn first,
// so while the admin has not switched a new alert on, a pick-up, forge, enhancement, holy stone upgrade, gift pack or wish
// costs one set lookup and builds nothing. Never throws into the game action that raised it.
internal sealed partial class GameClientHandler
{
    private async Task RaiseItemSystemAlertAsync(string hook, uint itemId, int quality, int grade, int attributes,
        int maxAttributeLevel, CancellationToken cancellationToken, CompactItemEntry? before = null)
    {
        if (!SystemAlerts.HookOn(hook) || _character is not { } character || itemId == 0) return;
        try
        {
            var name = $"item {itemId}";
            var kind = string.Empty;
            if (RequireItemContent().Templates.TryGet(itemId, out var template))
            {
                name = template.DisplayName;
                kind = template.Kind;
            }
            await _registry.RaiseSystemAlertAsync(new SystemAlertEvent(hook, character.Id, character.Name, character.Camp,
                character.Level, character.CurrentMap, itemId, name, kind, quality, grade, attributes, maxAttributeLevel,
                before?.Quality ?? 0, before?.Grade ?? 0, before is { } b ? CountAttributes(b) : 0,
                before is { } c ? MaxAttributeLevel(c) : 0),
                cancellationToken);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Console.WriteLine($"[system-alerts] {hook} alert skipped: {error.GetType().Name}: {error.Message}");
        }
    }

    /// <summary>Forge, Gear Enhancer, holy stone: the item after, compared with the item before (progress only).</summary>
    private Task RaiseCompactItemSystemAlertAsync(string hook, string? compactState, CancellationToken cancellationToken,
        string? beforeState)
    {
        if (!SystemAlerts.HookOn(hook) || string.IsNullOrWhiteSpace(compactState)) return Task.CompletedTask;
        CompactItemEntry item;
        CompactItemEntry? before = null;
        try
        {
            item = CompactItemEntry.Parse(compactState);
            if (!string.IsNullOrWhiteSpace(beforeState)) before = CompactItemEntry.Parse(beforeState);
        }
        catch (Exception error) when (error is FormatException or ArgumentException or InvalidDataException or OverflowException)
        {
            return Task.CompletedTask;
        }
        // Without a readable "before" the item cannot be shown to have gone up, so nothing is announced.
        if (before is null) return Task.CompletedTask;
        return RaiseItemSystemAlertAsync(hook, item.Id, item.Quality, item.Grade, CountAttributes(item),
            MaxAttributeLevel(item), cancellationToken, before);
    }

    /// <summary>Monster loot picked up (both pick-up paths).</summary>
    private Task RaiseLootSystemAlertAsync(MonsterLootPickupReservation reservation, CancellationToken cancellationToken)
    {
        if (!SystemAlerts.HookOn(SystemAlertHooks.Loot)) return Task.CompletedTask;
        var a = reservation.Attributes;
        var attributes = new[] { a.Attribute1, a.Attribute2, a.Attribute3, a.Attribute4, a.Attribute5 }.Count(static x => x.HasValue);
        var level = new[] { a.AttributeLevel1, a.AttributeLevel2, a.AttributeLevel3, a.AttributeLevel4, a.AttributeLevel5 }
            .Max(static x => x ?? 0);
        return RaiseItemSystemAlertAsync(SystemAlertHooks.Loot, reservation.ItemId, Math.Max((short)1, a.Quality), a.Grade,
            attributes, level, cancellationToken);
    }

    private Task RaiseWishingPoolSystemAlertAsync(int skillBookItemId, CancellationToken cancellationToken) =>
        SystemAlerts.HookOn(SystemAlertHooks.WishingPool)
            ? RaiseItemSystemAlertAsync(SystemAlertHooks.WishingPool, checked((uint)skillBookItemId), 1, 1, 0, 0, cancellationToken)
            : Task.CompletedTask;

    private static int CountAttributes(CompactItemEntry item) =>
        new[] { item.Attribute1, item.Attribute2, item.Attribute3, item.Attribute4, item.Attribute5 }.Count(static x => x.HasValue);

    private static int MaxAttributeLevel(CompactItemEntry item) =>
        new[] { item.AttributeLevel1, item.AttributeLevel2, item.AttributeLevel3, item.AttributeLevel4, item.AttributeLevel5 }
            .Max(static x => x ?? 0);
}
