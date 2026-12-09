using Godswar.Server.Application.Commands;
using Godswar.Server.Application.Pets;
using Godswar.Server.Infrastructure.Database;
using Godswar.Server.Infrastructure.Messaging;
using Godswar.Server.Infrastructure.Pets;
using Godswar.Server.State;
using Npgsql;

namespace Godswar.Server.ProtocolChecks;

// PET-MARK (8 Dec 2026): Mark skills on a merged pet raise the owner-Merge
// bonus rows at merge time, on learn and unlearn, and at the startup
// reconcile that recalculates already-merged pets at release.
internal static partial class PostgresPetDurableCommandIntegrationChecks
{
    public const string PetMarkCheckName =
        "PostgreSQL pet Mark Savvy reaches owner Merge on merge, learn, unlearn and release reconcile";

    public static async Task RunPetMarkAsync()
    {
        var connectionString = ReadRequiredConnectionString();
        await using var source = NpgsqlDataSource.Create(connectionString);
        await AssertDisposableDatabaseAsync(source);
        await new PostgresSchemaMigrationRunner(source).InitializeGodswarSchemaAsync();
        await using var store = new PostgresGameStore(connectionString);
        await store.EnsureSeedDataAsync();
        var learned = await PostgresPetLearnedSkillContentBootstrapper.LoadAsync(connectionString);
        var merge = await PostgresPetOwnerMergeContentBootstrapper.LoadAsync(source);
        var executor = new PostgresPetDurableCommandExecutor(source,
            new PostgresOutboxDispatcherOptions(), store.ItemContent, store.PetContent, merge, learned,
            new FixedPetHatchRankRollSource(89));
        var fixture = await CreateOwnerMergeRevisionFixtureAsync(connectionString, store.ItemContent,
            openAllBagPages: true);
        var subject = new CommandSubject(fixture.AccountId, fixture.CharacterId);
        var correlation = new CommandConnectionCorrelation(Guid.NewGuid(), CommandTransportKind.LegacyTcp);

        var hatch = await executor.ExecuteAsync(
            CreateOwnerMergeActivationEnvelope(subject, correlation, Guid.NewGuid(), fixture.EggSlot));
        Check.True(hatch.Receipt?.Status == PetDurableReceiptStatus.EggHatched, "Mark fixture hatches one pet");
        var petId = hatch.Receipt!.PetId;
        await SeedOwnerMergeStateAsync(source, fixture.CharacterId, petId);
        await using (var prepare = source.CreateCommand(
            """
            UPDATE public.character_pets SET opened_skill_slots = 6, available_skill_slots = 6, rank = 50
            WHERE id = @petId AND user_id = @characterId;
            UPDATE public.character_pet_stat_values SET initial_savvy = 400 WHERE pet_id = @petId;
            """))
        {
            prepare.Parameters.AddWithValue("petId", petId);
            prepare.Parameters.AddWithValue("characterId", fixture.CharacterId);
            Check.Equal(7, await prepare.ExecuteNonQueryAsync(),
                "Mark fixture opens slots, reaches rank 50 and meets every book trait gate");
        }

        async Task<PetDurableExecutionResult> Learn(int slot, int itemId)
        {
            await SeedBagItemAsync(source, fixture.CharacterId, slot, itemId, (short)1);
            return await executor.ExecuteAsync(
                CreateOwnerMergeActivationEnvelope(subject, correlation, Guid.NewGuid(), slot));
        }
        async Task<PetSavvy> Mark()
        {
            await using var connection = await source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            return await PostgresPetMarkSavvyReader.ReadAsync(connection, transaction, petId, CancellationToken.None);
        }
        IReadOnlyList<PetOwnerMergeStoredBonusValue> Expected(PetSavvy savvy) =>
            PetOwnerMergeStoredBonusCodec.ToStoredValues(PetOwnerMergeContributionCalculator.Calculate(savvy, merge));
        async Task AssertRows(PetSavvy savvy, string label)
        {
            var rows = await ReadReconciledOwnerMergeRowsAsync(source, petId);
            var expected = Expected(savvy);
            var pet = await ReadOwnerMergeStateAsync(source, fixture.CharacterId, petId);
            Check.True(rows.Count == expected.Count && pet.Contributes &&
                rows.Select(static row => (row.EffectCode, row.EffectValue))
                    .SequenceEqual(expected.Select(static value => (value.Code, value.Value))) &&
                rows.All(row => row.PetRevision == pet.PetRevision && row.BalanceRevision == merge.Revision.Sha256),
                label);
        }

        // Merge time: a Mark learned before merging counts in the first rows.
        var first = await Learn(81, 10226);
        Check.True(first.Receipt?.Status == PetDurableReceiptStatus.PetSkillLearned,
            $"unmerged pet learns Agility I: {first.Disposition}/{first.Receipt?.Status}");
        var statRowsBefore = await ReadPetMarkStatRowsAsync(source, petId);
        var baseSavvy = await ReadOwnerMergeTotalSavvyAsync(source, petId);
        Check.Equal(new PetSavvy(10m, 0m, 0m, 0m, 0m, 0m), await Mark(), "Agility I at rank 50 reads 10");
        var merged = await executor.ExecuteAsync(CreateOwnerMergeToggleEnvelope(subject, correlation, Guid.NewGuid()));
        Check.True(merged.Receipt?.Status == PetDurableReceiptStatus.OwnerMerged, "Mark fixture merges once");
        await AssertRows(baseSavvy + new PetSavvy(10m, 0m, 0m, 0m, 0m, 0m),
            "owner Merge includes the pet's Mark Savvy from the first commit");

        // Learn on a merged pet: rows move by the exact calculator delta in the same transaction.
        var beforeUpgrade = await ReadReconciledOwnerMergeRowsAsync(source, petId);
        Check.True((await Learn(82, 10281)).Receipt?.Status == PetDurableReceiptStatus.PetSkillLearned,
            "merged pet learns Agility II");
        Check.True((await Learn(83, 10282)).Receipt?.Status == PetDurableReceiptStatus.PetSkillLearned,
            "merged pet learns Agility III");
        var markThree = new PetSavvy(32m, 0m, 0m, 0m, 0m, 0m);
        Check.Equal(markThree, await Mark(), "Agility III at the top rank step (rank 50) adds 32 Agility");
        await AssertRows(baseSavvy + markThree, "learning on a merged pet rebuilds the owner rows at once");
        var afterUpgrade = await ReadReconciledOwnerMergeRowsAsync(source, petId);
        var deltaExpected = Expected(baseSavvy + markThree).Zip(Expected(baseSavvy + new PetSavvy(10m, 0m, 0m, 0m, 0m, 0m)),
            static (high, low) => (high.Code, Delta: high.Value - low.Value)).ToArray();
        var deltaActual = afterUpgrade.Zip(beforeUpgrade,
            static (after, before) => (Code: after.EffectCode, Delta: after.EffectValue - before.EffectValue)).ToArray();
        Check.True(deltaActual.SequenceEqual(deltaExpected) && deltaActual.Any(static value => value.Delta > 0m),
            "one merged-pet recompute changes the owner rows by exactly Calculate(new) - Calculate(old)");
        Check.True((await ReadPetMarkStatRowsAsync(source, petId)).SequenceEqual(statRowsBefore),
            "Mark never touches the raw Savvy rows, which are pet-to-pet Merge's only Savvy inputs");

        // Release: a pre-release server left Mark-less rows; the startup reconcile fixes them once.
        await OverwriteOwnerMergeRowsAsync(source, petId, Expected(baseSavvy));
        Check.True(await PostgresPetOwnerMergeBonusReconciler.ReconcileAsync(source, merge) >= 1,
            "the startup reconcile recalculates an already-merged pet that has a Mark skill");
        await AssertRows(baseSavvy + markThree, "release reconcile adds the Mark Savvy to an already-merged pet");
        var reconciled = await ReadReconciledOwnerMergeRowsAsync(source, petId);
        Check.Equal(0, await PostgresPetOwnerMergeBonusReconciler.ReconcileAsync(source, merge),
            "a second reconcile changes nothing");
        Check.True((await ReadReconciledOwnerMergeRowsAsync(source, petId)).SequenceEqual(reconciled),
            "the reconcile is idempotent: same rows after the second run");

        // Unlearn on a merged pet removes the Mark Savvy at once.
        await SeedStrongPurgePotionAsync(source, fixture.CharacterId);
        var slot = await ReadPetMarkSkillSlotAsync(source, petId, 2110);
        var unlearn = await executor.ExecuteAsync(
            CreatePetSkillUnlearnEnvelope(subject, correlation, Guid.NewGuid(), slot));
        Check.True(unlearn.Receipt?.Status == PetDurableReceiptStatus.PetSkillUnlearned,
            $"merged pet unlearns Agility III: {unlearn.Disposition}/{unlearn.Receipt?.Status}");
        Check.Equal(PetSavvy.Zero, await Mark(), "unlearning removes the Mark Savvy");
        await AssertRows(baseSavvy, "unlearning on a merged pet returns the owner rows to the Mark-less values");
        Check.Equal(0, await PostgresPetOwnerMergeBonusReconciler.ReconcileAsync(source, merge),
            "after unlearning, the startup reconcile has nothing left to change");
    }

    public const string PetMarkStatSpellCheckName =
        "PostgreSQL Stat Spell on a merged pet rebuilds the owner Merge rows by the exact delta";

    public static async Task RunPetMarkStatSpellAsync()
    {
        var connectionString = ReadRequiredConnectionString();
        await using var source = NpgsqlDataSource.Create(connectionString);
        await AssertDisposableDatabaseAsync(source);
        await new PostgresSchemaMigrationRunner(source).InitializeGodswarSchemaAsync();
        await using var store = new PostgresGameStore(connectionString);
        await store.EnsureSeedDataAsync();
        var learned = await PostgresPetLearnedSkillContentBootstrapper.LoadAsync(connectionString);
        var merge = await PostgresPetOwnerMergeContentBootstrapper.LoadAsync(source);
        var executor = new PostgresPetDurableCommandExecutor(source,
            new PostgresOutboxDispatcherOptions(), store.ItemContent, store.PetContent, merge, learned,
            new FixedPetHatchRankRollSource(89));
        var fixture = await CreateOwnerMergeRevisionFixtureAsync(connectionString, store.ItemContent,
            openAllBagPages: true);
        var subject = new CommandSubject(fixture.AccountId, fixture.CharacterId);
        var correlation = new CommandConnectionCorrelation(Guid.NewGuid(), CommandTransportKind.LegacyTcp);
        var hatch = await executor.ExecuteAsync(
            CreateOwnerMergeActivationEnvelope(subject, correlation, Guid.NewGuid(), fixture.EggSlot));
        Check.True(hatch.Receipt?.Status == PetDurableReceiptStatus.EggHatched, "Stat Spell fixture hatches one pet");
        var petId = hatch.Receipt!.PetId;
        await SeedOwnerMergeStateAsync(source, fixture.CharacterId, petId);
        await using (var prepare = source.CreateCommand(
            """
            UPDATE public.character_pets SET opened_skill_slots = 6, available_skill_slots = 6, rank = 49
            WHERE id = @petId AND user_id = @characterId;
            UPDATE public.character_pet_stat_values SET initial_savvy = 400 WHERE pet_id = @petId;
            """))
        {
            prepare.Parameters.AddWithValue("petId", petId);
            prepare.Parameters.AddWithValue("characterId", fixture.CharacterId);
            Check.Equal(7, await prepare.ExecuteNonQueryAsync(), "Stat Spell fixture sits one rank below a Mark step");
        }
        async Task<PetDurableExecutionResult> Use(int slot, int itemId)
        {
            await SeedBagItemAsync(source, fixture.CharacterId, slot, itemId, (short)1);
            return await executor.ExecuteAsync(
                CreateOwnerMergeActivationEnvelope(subject, correlation, Guid.NewGuid(), slot));
        }
        IReadOnlyList<PetOwnerMergeStoredBonusValue> Expected(PetSavvy savvy) =>
            PetOwnerMergeStoredBonusCodec.ToStoredValues(PetOwnerMergeContributionCalculator.Calculate(savvy, merge));
        foreach (var (slot, item) in new[] { (81, 10226), (82, 10281), (83, 10282) })
        {
            Check.True((await Use(slot, item)).Receipt?.Status == PetDurableReceiptStatus.PetSkillLearned,
                $"Stat Spell fixture learns Agility book {item}");
        }
        var merged = await executor.ExecuteAsync(CreateOwnerMergeToggleEnvelope(subject, correlation, Guid.NewGuid()));
        Check.True(merged.Receipt?.Status == PetDurableReceiptStatus.OwnerMerged, "Stat Spell fixture merges once");

        var steps = new (int Slot, int Item, string Label)[]
        {
            (84, 10508, "Rank Spell II (+1 rank) moves Agility III from 27 to 32"),
            (86, 10501, "Agility Spell raises raw Agility")
        };
        foreach (var (slot, item, label) in steps)
        {
            var oldSavvy = await ReadOwnerMergeTotalSavvyAsync(source, petId) + await ReadPetMarkOnlyAsync(source, petId);
            var before = await ReadReconciledOwnerMergeRowsAsync(source, petId);
            Check.True(before.Select(static row => (row.EffectCode, row.EffectValue))
                    .SequenceEqual(Expected(oldSavvy).Select(static value => (value.Code, value.Value))),
                $"{label}: owner rows start at Calculate(old)");
            await using (var cooldown = source.CreateCommand(
                "DELETE FROM public.character_bag_consumable_cooldowns WHERE character_id = @characterId;"))
            {
                // The spells share a native cooldown; this check is about owner rows, not pacing.
                cooldown.Parameters.AddWithValue("characterId", fixture.CharacterId);
                await cooldown.ExecuteNonQueryAsync();
            }
            var spell = await Use(slot, item);
            Check.True(spell.Receipt?.Status == PetDurableReceiptStatus.PetStatSpellApplied,
                $"{label}: spell applies on the merged pet: {spell.Disposition}/{spell.Receipt?.Status}");
            var newSavvy = await ReadOwnerMergeTotalSavvyAsync(source, petId) + await ReadPetMarkOnlyAsync(source, petId);
            Check.True(newSavvy.HasAnyIncreaseOver(oldSavvy), $"{label}: the effective Savvy really changed");
            var after = await ReadReconciledOwnerMergeRowsAsync(source, petId);
            var expectedDelta = Expected(newSavvy).Zip(Expected(oldSavvy),
                static (high, low) => (high.Code, Delta: high.Value - low.Value)).ToArray();
            var actualDelta = after.Zip(before,
                static (a, b) => (Code: a.EffectCode, Delta: a.EffectValue - b.EffectValue)).ToArray();
            var pet = await ReadOwnerMergeStateAsync(source, fixture.CharacterId, petId);
            Check.True(actualDelta.SequenceEqual(expectedDelta) && actualDelta.Any(static value => value.Delta > 0m) &&
                after.All(row => row.PetRevision == pet.PetRevision),
                $"{label}: owner rows move by exactly Calculate(new) - Calculate(old) in the same transaction");
        }
        Check.Equal(new PetSavvy(32m, 0m, 0m, 0m, 0m, 0m), await ReadPetMarkOnlyAsync(source, petId),
            "after Rank Spell II the pet reaches rank 50 and Agility III's top step");
        Check.Equal(0, await PostgresPetOwnerMergeBonusReconciler.ReconcileAsync(source, merge),
            "the startup reconcile finds nothing left to change after Stat Spell");
    }

    private static async Task<PetSavvy> ReadPetMarkOnlyAsync(NpgsqlDataSource source, long petId)
    {
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        return await PostgresPetMarkSavvyReader.ReadAsync(connection, transaction, petId, CancellationToken.None);
    }

    private static async Task<IReadOnlyList<(short Code, decimal Initial, decimal Added)>> ReadPetMarkStatRowsAsync(
        NpgsqlDataSource source, long petId)
    {
        await using var command = source.CreateCommand(
            """
            SELECT stat_code, initial_savvy, added_savvy FROM public.character_pet_stat_values
            WHERE pet_id = @petId ORDER BY stat_code;
            """);
        command.Parameters.AddWithValue("petId", petId);
        var rows = new List<(short, decimal, decimal)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add((reader.GetInt16(0), reader.GetDecimal(1), reader.GetDecimal(2)));
        }
        return rows;
    }

    private static async Task<int> ReadPetMarkSkillSlotAsync(NpgsqlDataSource source, long petId, int skillId)
    {
        await using var command = source.CreateCommand(
            "SELECT slot_index FROM public.character_pet_skills WHERE pet_id = @petId AND skill_id = @skillId;");
        command.Parameters.AddWithValue("petId", petId);
        command.Parameters.AddWithValue("skillId", skillId);
        return Convert.ToInt32(await command.ExecuteScalarAsync()
            ?? throw new InvalidDataException("The Mark fixture skill row is missing."));
    }

    private static async Task OverwriteOwnerMergeRowsAsync(
        NpgsqlDataSource source, long petId, IReadOnlyList<PetOwnerMergeStoredBonusValue> values)
    {
        foreach (var value in values)
        {
            await using var command = source.CreateCommand(
                """
                UPDATE public.character_pet_character_bonuses SET effect_value = @value
                WHERE pet_id = @petId AND effect_code = @code;
                """);
            command.Parameters.AddWithValue("petId", petId);
            command.Parameters.AddWithValue("code", value.Code);
            command.Parameters.AddWithValue("value", value.Value);
            Check.Equal(1, await command.ExecuteNonQueryAsync(), "pre-release row simulation updates one row");
        }
    }
}
