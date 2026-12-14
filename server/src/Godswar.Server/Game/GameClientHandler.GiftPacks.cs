using Godswar.Server.Application.WorldInstances;
using Godswar.Server.Application.Pets;
using Godswar.Server.Packets;
using Godswar.Server.State;

namespace Godswar.Server.Game;

internal sealed partial class GameClientHandler
{
    private bool IsGiftPackProjection(PetDurableReceipt receipt) =>
        receipt.Status is PetDurableReceiptStatus.GiftPackOpened or PetDurableReceiptStatus.GiftPackBagFull ||
        receipt.Status == PetDurableReceiptStatus.ConsumableCooldownActive && _character is not null &&
        receipt.KitBagSlot is >= 0 and < 96 && GiftPackPolicy.TryResolve(RequireItemContent().Templates,
            KitBagSlots.GetItemId(_character.KitBag, receipt.KitBagSlot), out _);

    private async Task<bool> SendGiftPackProjectionAsync(PetDurableReceipt receipt,
        PetDurableExecutionDisposition disposition, string bagBefore, CancellationToken token)
    {
        if (_character is null) return false;
        if (TryHoldGiftPackProjection(receipt, disposition, bagBefore)) return true;
        IReadOnlyList<WonderlandChestItemReward> rewards = [];
        if (receipt.Succeeded && disposition == PetDurableExecutionDisposition.Committed)
        {
            var evidence = receipt.GiftPack ??
                throw new InvalidDataException("A committed gift pack requires its durable evidence.");
            if (GiftPackPolicy.TryResolve(
                    RequireItemContent().Templates,
                    evidence.PackTemplateId,
                    out var giftPackDefinition) && giftPackDefinition.SkillId > 0)
            {
                await PublishBagItemSkillAttackAsync(
                    giftPackDefinition.SkillId,
                    "GiftPack",
                    token);
            }
            rewards = evidence.Rewards.Select(r => new WonderlandChestItemReward(r.ItemId, checked((short)r.Quantity), r.Bound)).ToArray();
        }
        await SendWonderlandRewardProjectionAsync(bagBefore, rewards, token);
        if (Godswar.Server.Application.SystemAlerts.SystemAlerts.HookOn(
                Godswar.Server.Application.SystemAlerts.SystemAlertHooks.GiftPack)) // IG2: new alert (off by default)
            foreach (var reward in rewards)
                await RaiseItemSystemAlertAsync(Godswar.Server.Application.SystemAlerts.SystemAlertHooks.GiftPack,
                    checked((uint)reward.ItemId), 1, 1, 0, 0, token);
        var bindingGold = rewards.Count > 0 ? receipt.GiftPack?.BindingGold ?? 0 : 0;
        if (rewards.Count > 0) // FINALISE: one summary line, after the chunked projection
            await SendGainLogAsync("Obtained: " + GainItemList(rewards.Select(static r => ((uint)r.ItemId, (int)r.Quantity))) +
                (bindingGold > 0 ? $", {bindingGold:N0} B-Gold" : ""), token);
        // F-150: a Sacred Sealer chest credited B-Gold; the snapshot was reloaded before this projection, so the
        // status frame carries the new balance.
        if (bindingGold > 0)
            await _session.SendAsync(BuildLocalPlayerStatusUpdate(), token, "GiftPackBindingGold");
        if (receipt.GiftPack is { ExperienceGranted: > 0 } experience &&
            disposition == PetDurableExecutionDisposition.Committed)
        {
            if (_character.Level != experience.PreviousLevel)
            {
                await RefreshLevelUpStatsAsync(_character, token);
                var maximum = PlayerExperienceCatalog.GetClientExperienceMaximum(_character.Level, _character.FighterLevelSealed);
                await _session.SendAsync(PacketBuilder.PlayerLevelUp(LocalPlayerObjectId, _character.Level,
                    maximum, _character.Experience, _character.MaxHp, _character.CurrentHp,
                    _character.MaxMp, _character.CurrentMp), token, "GiftPackExperienceLevelUp");
                await _registry.BroadcastToMapAsync(_character.CurrentMap,
                    PacketBuilder.PlayerLevelUp(CurrentPlayerObjectId, _character.Level, maximum,
                        _character.Experience, _character.MaxHp, _character.CurrentHp,
                        _character.MaxMp, _character.CurrentMp), token, _session, "GiftPackExperienceLevelUpWorld");
                await SendQuestLevelUpRefreshAsync(token);
            }
            await _session.SendAsync(PacketBuilder.ExperienceGain(experience.ExperienceGranted,
                _character.Experience), token, "GiftPackExperienceGain");
            await SendGainLogAsync($"Obtained {experience.ExperienceGranted:N0} EXP", token);
            await _session.SendAsync(BuildLocalPlayerStatusUpdate(), token, "GiftPackExperienceStatus");
        }
        if (receipt.GiftPack is { } opened &&
            GiftPackPolicy.TryResolve(RequireItemContent().Templates, opened.PackTemplateId, out var pack) && pack.TitleId != 0)
            await _registry.PublishItemTitleAsync(_session, checked((uint)pack.TitleId), 0, token);
        return true;
    }
}
