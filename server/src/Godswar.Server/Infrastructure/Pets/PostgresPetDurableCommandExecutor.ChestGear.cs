using System.Security.Cryptography;
using Godswar.Server.Application.Rates;
using Godswar.Server.Application.World.Content;
using Godswar.Server.State;
using Npgsql;

namespace Godswar.Server.Infrastructure.Pets;

// CHEST-GEAR: Iron Box / Minoan Chest gear rolls 3-4 bonus attributes inside the open's own transaction. The roll is
// stored in character_items with the reward, so a replayed receipt never rolls again.
internal sealed partial class PostgresPetDurableCommandExecutor
{
    private static readonly string[] ChestGearEquipmentKinds =
    [
        "weapon", "shield", "armor", "cloth", "head", "cuff", "leggins",
        "glove", "shoes", "girdle", "amulet", "ring"
    ];

    /// <summary>Reward index -> rolled attributes, for the gear rewards of a mapped box (empty = plain items).</summary>
    private async Task<Dictionary<int, ItemGrantAttributes>> RollChestGearAttributesAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, uint boxId, int profession,
        IReadOnlyList<(uint ItemId, int Quantity, short Bound, short StackCap)> rewards, ISet<int> skip,
        CancellationToken token)
    {
        var rolled = new Dictionary<int, ItemGrantAttributes>();
        if (!ChestGearAttributes.TryGetProfileKey(boxId, out var profileKey) || !ChestGearAttributes.IsEnabled)
            return rolled;
        var candidates = Enumerable.Range(0, rewards.Count)
            .Where(index => !skip.Contains(index) && rewards[index].Quantity == 1 && rewards[index].StackCap <= 1)
            .ToArray();
        if (candidates.Length == 0) return rolled;

        await using (var exists = CreateCommand(
            "SELECT to_regclass('public.loot_roll_profiles') IS NOT NULL AND to_regclass('public.item_allowed_attributes') IS NOT NULL;",
            connection, transaction))
            if (await exists.ExecuteScalarAsync(token) is not true) return rolled;

        LootRollProfile? profile = null;
        await using (var read = CreateCommand("""
            SELECT profile_key, attribute_weight0, attribute_weight1, attribute_weight2, attribute_weight3,
                   attribute_weight4, quality_min, quality_max, quality_step_bp, grade_min, grade_max, grade_step_bp
            FROM public.loot_roll_profiles WHERE profile_key = @key AND enabled;
            """, connection, transaction))
        {
            read.Parameters.AddWithValue("key", profileKey);
            await using var reader = await read.ExecuteReaderAsync(token);
            if (await reader.ReadAsync(token))
                profile = new(reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3),
                    reader.GetInt32(4), reader.GetInt32(5), reader.GetInt16(6), reader.GetInt16(7), reader.GetInt32(8),
                    reader.GetInt16(9), reader.GetInt16(10), reader.GetInt32(11));
        }
        if (profile is null || !profile.IsValid) return rolled;

        var itemIds = candidates.Select(index => checked((int)rewards[index].ItemId)).Distinct().ToArray();
        var pools = new Dictionary<uint, List<LootAttributeOption>>();
        await using (var read = CreateCommand("""
            SELECT item_id, attribute_id, stat_type FROM public.item_allowed_attributes
            WHERE item_id = ANY(@itemIds) AND kind = ANY(@kinds) AND attribute_id BETWEEN 0 AND 32767
              AND stat_type IS NOT NULL
            ORDER BY item_id, position;
            """, connection, transaction))
        {
            read.Parameters.AddWithValue("itemIds", itemIds);
            read.Parameters.AddWithValue("kinds", ChestGearEquipmentKinds);
            await using var reader = await read.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                var itemId = checked((uint)reader.GetInt32(0));
                if (!pools.TryGetValue(itemId, out var list)) pools[itemId] = list = [];
                list.Add(new(checked((short)reader.GetInt32(1)), reader.GetInt16(2)));
            }
        }

        Span<byte> seed = stackalloc byte[32];
        foreach (var index in candidates)
        {
            if (!pools.TryGetValue(rewards[index].ItemId, out var options)) continue; // not gear: stays plain
            RandomNumberGenerator.Fill(seed);
            // Drop sliders (drop.attr_rare / quality_up / grade_up) are for monster drops; boxes use the profile as written.
            if (LootRollContent.TryRollOptions(profile, options, statType => ChestGearAttributes.SuitsClass(profession, statType),
                    ChestGearAttributes.MinimumStatTypes, seed, ServerRatesSnapshot.Default, out var attributes))
                rolled[index] = attributes;
        }
        return rolled;
    }
}
