namespace Godswar.Server.State;

/// <summary>
/// Explicit migrations owned by the server runtime.
/// Do not discover files from database/postgres here: those files are legacy
/// bootstrap material and include local test-character fixtures.
/// </summary>
internal static partial class PostgresSchemaMigrationCatalog
{
    public static readonly IReadOnlyList<PostgresSchemaMigration> All =
    [
        new(
            "20260723_000_legacy_schema_baseline",
            "Record the pre-runner schema as a metadata-only baseline",
            """
            -- The legacy schema was initialized before the forward-only runner.
            -- No numbered bootstrap or test-fixture script is replayed here.
            SELECT 1;
            """),
        new(
            "20260723_001_mount_ride_compatibility",
            "Grant the stock Riding skill to compatible existing characters",
            """
            INSERT INTO character_skills (user_id, skill_id, skill_level, source)
            SELECT cb.id, st.skill_id, 1, 'mount-compatibility'
            FROM character_base cb
            JOIN skill_templates st
              ON st.skill_id = 4904
             AND cb.profession = ANY(st.class_ids)
            ON CONFLICT (user_id, skill_id) DO NOTHING;
            """),
        new(
            "20260723_002_mount_rank_guard",
            "Exclude mounts and mount gear from the ordinary armor aura ladder",
            """
            CREATE OR REPLACE VIEW character_rank_summary AS
            WITH totals AS (
                SELECT
                    user_id,
                    COALESCE(SUM(item_score) FILTER (
                        WHERE kind = 'weapon'
                    ), 0)::integer AS weapon_score,
                    COALESCE(SUM(item_score) FILTER (
                        WHERE kind <> 'weapon'
                          AND kind NOT IN (
                              'mount',
                              'mounthead',
                              'mountarmor',
                              'mountsoul',
                              'mountornament',
                              'mountamulet'
                          )
                    ), 0)::integer AS armor_score
                FROM character_equipment_scores
                GROUP BY user_id
            )
            SELECT
                cb.id AS user_id,
                cb.name,
                COALESCE(t.weapon_score, 0) AS weapon_score,
                COALESCE(wr.rank_level, 0)::smallint AS weapon_rank,
                COALESCE(wr.aura_effect, 0) AS weapon_aura_effect,
                COALESCE(t.armor_score, 0) AS armor_score,
                COALESCE(ar.rank_level, 0)::smallint AS armor_rank,
                COALESCE(ar.aura_effect, 0) AS armor_aura_effect
            FROM character_base cb
            LEFT JOIN totals t ON t.user_id = cb.id
            LEFT JOIN LATERAL (
                SELECT rank_level, aura_effect
                FROM equipment_rank_rules
                WHERE rank_kind = 'weapon'
                  AND required_score <= COALESCE(t.weapon_score, 0)
                ORDER BY rank_level DESC
                LIMIT 1
            ) wr ON true
            LEFT JOIN LATERAL (
                SELECT rank_level, aura_effect
                FROM equipment_rank_rules
                WHERE rank_kind = 'armor'
                  AND required_score <= COALESCE(t.armor_score, 0)
                ORDER BY rank_level DESC
                LIMIT 1
            ) ar ON true;
            """),
        new(
            "20260723_003_erebus_lion_mount",
            "Seed the locally authored Erebus Lion mount family",
            """
            WITH tiers(id, required_level, speed, max_hp) AS (
                VALUES
                    (16200,  40, '0.20', '2500'),
                    (16201,  50, '0.21', '2800'),
                    (16202,  60, '0.22', '3100'),
                    (16203,  70, '0.23', '3400'),
                    (16204,  80, '0.24', '3700'),
                    (16205,  90, '0.25', '4000'),
                    (16206, 100, '0.26', '4300'),
                    (16207, 110, '0.27', '4650'),
                    (16208, 120, '0.28', '5000'),
                    (16209, 120, '0.50', '5000')
            )
            INSERT INTO item_templates (
                id, kind, name_key, display_name, equipment_slot, class_ids,
                min_level, max_level, hand, skill_flag, texture, icon, stats
            )
            SELECT
                id,
                'mount',
                'Ride' || id,
                'Erebus Lion',
                20,
                ARRAY[0, 1, 2, 3]::smallint[],
                required_level,
                200,
                NULL,
                20,
                './Localization/en_us/UI/Texture/Icon4.gwo',
                '396,0',
                jsonb_build_object(
                    'ID', id::text,
                    'Type', 'mount',
                    'Texture', './Localization/en_us/UI/Texture/Icon4.gwo',
                    'Icon', '396,0',
                    'Random', '0',
                    'Distribution', '0,0',
                    'Speed', array_to_string(array_fill(speed, ARRAY[20]), ','),
                    'MaxHP', array_to_string(array_fill(max_hp, ARRAY[20]), ','),
                    'Money', '0',
                    'Overlap', '1',
                    'Equip', '1',
                    'Use', '1',
                    'SkillFlag', '20',
                    'Class', '0,1,2,3',
                    'PlayLv', required_level::text || ',200'
                )
            FROM tiers
            ON CONFLICT (id) DO UPDATE
            SET kind = EXCLUDED.kind,
                name_key = EXCLUDED.name_key,
                display_name = EXCLUDED.display_name,
                equipment_slot = EXCLUDED.equipment_slot,
                class_ids = EXCLUDED.class_ids,
                min_level = EXCLUDED.min_level,
                max_level = EXCLUDED.max_level,
                hand = EXCLUDED.hand,
                skill_flag = EXCLUDED.skill_flag,
                texture = EXCLUDED.texture,
                icon = EXCLUDED.icon,
                stats = EXCLUDED.stats;
            """),
        new(
            "20260723_004_remove_redundant_indexes",
            "Normalize username uniqueness and remove only proven redundant indexes",
            """
            DO $normalize_accounts_username_uniqueness$
            DECLARE
                username_index regclass := to_regclass('public.ux_accounts_username');
            BEGIN
                IF NOT EXISTS (
                    SELECT 1
                    FROM pg_constraint unique_constraint
                    JOIN pg_attribute username_column
                      ON username_column.attrelid = unique_constraint.conrelid
                     AND username_column.attname = 'username'
                     AND unique_constraint.conkey =
                         ARRAY[username_column.attnum]::smallint[]
                    WHERE unique_constraint.conrelid = 'public.accounts'::regclass
                      AND unique_constraint.contype = 'u'
                ) THEN
                    IF username_index IS NULL THEN
                        ALTER TABLE public.accounts
                            ADD CONSTRAINT accounts_username_key UNIQUE (username);
                    ELSE
                        ALTER TABLE public.accounts
                            ADD CONSTRAINT accounts_username_key
                            UNIQUE USING INDEX ux_accounts_username;
                    END IF;
                ELSIF username_index IS NOT NULL
                      AND NOT EXISTS (
                          SELECT 1
                          FROM pg_constraint
                          WHERE conindid = username_index
                      ) THEN
                    DROP INDEX public.ux_accounts_username;
                END IF;
            END
            $normalize_accounts_username_uniqueness$;

            DROP INDEX IF EXISTS public.ix_character_items_user_location;
            """),
        CreateStarterConsumableTemplates(),
        CreateArchiveLegacyCharacterKitbag(),
        CreateCharacterItemTemplateForeignKey(),
        CreateZodiacSkillGridState(),
        CreateSkillCastInterruptOpcode(),
        CreatePetSystemFoundation(),
        CreatePetAptitudeRangeCorrection(),
        CreatePetAptitudeCatalog(),
        CreateOwnedPetBootstrapOpcode(),
        CreatePetPresenceProtocol(),
        CreatePetPresenceAuditOperation(),
        CreatePetGrowthPolicy(),
        CreatePetGrowthMidpointBackfill(),
        CreatePetGrowthPolicyV2(),
        CreatePetInitialSavvyPolicy(),
        CreatePetSavvySemanticsCorrection(),
        CreatePetSavvySemanticsHardening(),
        CreatePetLevelProgression(),
        CreateNpcContentRelease(),
        CreateNpcDialogueContentRelease(),
        CreateCommandInboxOutboxFoundation(),
        CreateCommandInboxOutboxHardening(),
        CreateEconomyLedgerFoundation(),
        CreateEconomyLedgerHardening(),
        CreateHolyStoneMaterialTemplates(),
        CreateCharacterCheckpointVersions(),
        CreateCharacterLifecycleFoundation(),
        CreateProgressionRewardFoundation(),
        CreateProgressionIntervalAuthority(),
        CreatePetDurabilityFoundation(),
        CreateTempestRealmAuthority(),
        CreateMonsterContentRelease(),
        CreateEnterBootstrapContentRelease(),
        CreateItemTemplateContentRelease(),
        CreateGameplayContentRelease(),
        CreateItemRuntimeProjectionCutover(),
        CreateItemPolicyContentRelease(),
        CreatePetContentRelease(),
        CreateItemContentHeaderSealGuard(),
        CreateItemMaterialContentRelease(),
        CreateItemMaterialRecipeContentRelease(),
        CreateHolySuitContentRelease(),
        CreateFighterLevelSeal(),
        CreateFighterExperienceUInt32(),
        CreateHolySuitSingaporeDayBoundary(),
        CreateHolySuitFixedDailyCap(),
        CreateNpcDialogueMultiRouteRelease(),
        CreateItemContentV6Release(),
        CreateClassSuitAttributeSlots(),
        CreateElementalAttributeSlots(),
        CreateItemContentV8Release(),
        CreateItemContentV9Release(),
        CreateSocketSpellItemTemplates(),
        ReconcileStockHolyStoneMaterialTemplates(),
        CreateHolySpiritEffectivenessValues(),
        CreateFashionSlotConsistency(),
        CreatePetSkillsAndTalentsFoundation(),
        CreatePetManagerDialogueCapability(),
        CreateFashionRankProjectionRepair(),
        ReconcileZephyrHolyStoneMaterialTemplates(),
        CreatePetShedCapacity(),
        CreatePetSkillCellProtocol(),
        CorrectPetSkillCellProtocol(),
        CreatePetPointResetDialogueCapability(),
        CorrectPetGrowthSavvySemanticsV2(),
        CreatePetInitialSavvyPolicyV3(),
        CreatePetPhoenixGrowthActivation(),
        ReconcileQualityDerivedPetTalents(),
        CreatePetOwnerMergeContentRelease(),
        CreatePetMergeBalanceContentRelease(),
        CreatePetDurableEvidenceV2(),
        NormalizePetConsumableMutableProjection(),
        CreatePetDurableEvidenceV3(),
        CreatePetScaledAddedValueSemanticsV3(),
        CreatePetGrowthPreview(),
        CreatePetBasicSavvyPreview(),
        CreatePetRankContentRelease(),
        CreatePetHatchEvidenceHardening(),
        CreatePetLearnedSkillContentRelease(),
        CreatePetMergeSavvyLookupContentRelease(),
        CreatePetMagicJadeAppearanceGroups(),
        CreatePetAppearanceChange(),
        CreatePetBind(),
        CreatePetSoulContract(),
        CreatePetManagerUtility(),
        CreateBagConsumableCooldownState(),
        CreatePetPhoenixRebirthBracket(),
        CreatePackedSealOwnershipHardening(),
        CreateMonsterCombatAuthority(),
        CreateMultiRealmCharacterAuthority(),
        CreateRealmScopedWorldBossControl(),
        CreateFencedAccountPresenceProjection(),
        CreatePetOwnerMergeRebalance(),
        CreateCooledHolyStoneBalance(),
        CreateHolySpiritBalanceSettings(),
        CreateFactionCrierFoundation(),
        CreateFactionCrierDialogueCapability(),
        CreateFactionCrierNzstCalendar(),
        CreateRealmCalendarAuthority(),
        CreateCooledHolyStoneSevenPercentReduction(),
        CreateOnlineAwardFoundation(),
        CreateOnlineAwardDialogueCapability(),
        CreateWarehouseFoundation(),
        CreateWarehouseDialogueCapability(),
        CreateInstanceCallerDialogueCapability(),
        CreateWarehouseNineBoxCapacity(),
        CreateWarehouseManagerStorageKeyCap(),
        CreateMedusaDailyEntry(),
        CreateMedusaCompletionRewards(),
        CreateMedusaTitleOwnership(),
        CreateMedusaPetCaptureRarity(),
        CreateMedusaDailyEntryLimit(),
        CreateMedusaRewardPolicy(),
        CreateMedusaMonsterContent(),
        CreateMedusaExternalScore(),
        CreateMedusaExternalHealth(),
        CreateCapitalNpcBindingGold(),
        CreateOutboxOrderedSparsePolicy(),
        CreateOutboxClaimCandidateIndex(),
        CreateFighterLevelSealAllLevels(),
        CreateFighterLevelSealRevision(),
        CreateCapitalVendorItems(),
        CreateMonsterRewardPolicy(),
        CreateDonatorTiers(),
        CreateGlobalExperienceMultiplier(),
        CreateTransporterDialogueCapability(),
        CreateBattlefieldInstanceDialogueCapability(),
        CreateLegacyInstanceDailyEntry(),
        CreateLegacyInstanceDailyEntryLimit(),
        CreateInstanceAttemptDialogueRelease(),
        CreateLegacyInstanceOpalPayment(),
        CreateLegacyInstancePaidRetries(),
        CreateInstanceFreeEntryDialogueRelease(),
        CreateDuelArenaNpcContentRelease(),
        CreateDuelArenaDialogueRelease(),
        CreateDuelArenaInitialActions(),
        CreateDuelArenaServices(),
        CreateRestoreItemViewAuthority(),
        CreateAtlantisCompletionRewards(),
        CreateExchangePointBalances(),
        CreateCharacterQuestState(),
        CreateCharacterQuestTable(),
        CreateMonsterLootPolicy(),
        CreateWonderlandTitles(),
        CreateWonderlandAllIslandTitles(),
        CreateHolySuitDivinium(),
        CreateHolySuitCombatProjection(),
        CreateWonderlandChestClaims(),
        CreateWonderlandBossLootClaims(),
        CreateMonsterCombatBalance(),
        CreateBloodfangPetSpecies(),
        CreateWishingPoolUsageState(),
        CreateGuildState(),
        CreateGuildBuildingState(),
        CreateGuildContent(),
        CreateCharacterGuildDuty(),
        CreateCharacterGuildDutyBackfill(),
        CreateLuckyGodsWishState(),
        CreateGuildAltarWorshipState(),
        CreateGuildWorshipImpact(),
        // Ascending id order is enforced at startup.
        CreateGuildAltarWorshipSettlement(),
        CreatePetCareConsumableTemplates(),
        CreateQuestExperienceAppraisal(),
        CreatePetPresenceDeleteOperation(),
        CreateLelantineFarmPoints(),
        CreateLelantineFarmPersonalScores(),
        CreateQuestRewardItemClaims(),
        CreateQuestRewardOverrides(),
        CreateMonsterLootBindOnPickup(),
        CreateRewardItemAttributes(),
        CreateWonderlandUnlimitedEntries(),
        CreateHarborAttackDailyEntry(),
        CreateAtlantisPartialRewards(),
        CreateAtlantisCompletionRosterConstraint(),
        CreateGuildRefuseApplications(),
        CreateZeusGiftDailyState(),
        CreateZeusGiftWeeklyState(),
        CreateZeusGiftRealmStoneTotal(),
        CreateZeusLuckEntries(),
        CreateZeusGiftLimitedStock(),
        CreateZeusGiftBankedReward(),
        CreateZeusGiftLimitedStockPerCamp(),
        CreateGmWaypoints(),
        CreateGmMonsterOverrides(),
        CreateGmNpcContent(),
        CreateCharacterQuestDaily(),
        CreateQuestRewardCompletionClaims(),
        CreateQuestWideProgress(),
        CreateHolySuitSetBonus(),
        CreateEditorTitleGrants(),
        CreateActiveCharacterNames(),
        CreateLelantineFarmRounds(),
        CreateLelantineFarmTools(),
        CreateNpcDialogueSuccessors(), // ROUND-NPCSUCCESSOR
        CreateLegacyLoginHandoffs(), // ROUND-SHAREDHANDOFF
        CreateAccountNameHolds(), // W4A
        CreateLoginAwards(), // W4-B login-window awards, Prize Chest, queued buffs
        CreateSessionHealth(), // W6A per-connection login and session health
        CreateClearStaleLoginStatus(), // W14 one-off clear of stale token-less login flags
        CreateMedusaTitleOrder(), // MEDUSA-TITLES fastest Advanced clear = Executioners (+3%)
        CreateOutpostNpcCampNeutral(), // W23 outpost / north giver / Sanctum exit NPCs open to both camps
        CreateMonsterCurves(), // MONSTER-CURVES hot per-map monster stat curves
        CreateBagsRetailOpenExisting(), // BAGS-RETAIL existing characters keep all 4 bag pages
        CreateBagsRetailOpenPageGuard(), // BAGS-RETAIL no bag row on a locked page; bag_num 1-4
        CreateSystemAlertSettings(), // IG2 System alerts page settings
        CreateWorldBossRespawnOverride(), // IG3B a GM-moved boss return no longer moves the area bonus end
        CreateSoftDeletedAccountNames(), // SOFTDEL-NAMES soft-deleted accounts free their character names (252; 251 unused)
        CreateMonsterTemplatePercent(), // E4 hand-edit percents on the code-built maps (253)
        CreateMultiCharacterSlots(), // MULTICHAR character slots 0..15 (254)
        CreateAccountDeletionsKept(), // NODELETE soft-deleted accounts kept until deleted by hand (255)
        CreateHolySuitStoragePerCharacter(), // MULTICHAR mc3 Holy Box daily EXP storage per character (256)
        CreateAtlantisForfeitedMembers(), // RECONNECT absent admitted Atlantis members forfeit instead of blocking the payout (257)
        CreateRunRewardsPerCharacter(), // MULTILOGIN-POLICY ml1 run reward ledgers per character, not per account (258)
        CreateWardrobeJadeTradeAuditOperation(), // WARDROBE-JADES pet audit verb trade_wardrobe_jade (259)
        CreateAtlantisRewardCurrency(), // ATLANTIS-POINTS (W64) Atlantis settlements record Honor or Point (260)
        CreateTitleRewardClaims(), // TITLE-REWARDS W65 title reward eligibility and claims (261)
        CreateMailLetters(), // MAIL-PARCEL player letters and block lists (262)
        CreateTitleGrantExpiry(), // TITLE-EXPIRY one end date per timed title grant (263)
        CreateMailAttachments(), // MAIL-PARCEL silver and item attachments, location 5 (264)
        CreateMailNoExpiry(), // MAIL-RULES letters never expire (265)
        CreatePvpSafeZones(), // SAFE-ZONES-DB PvP safe rectangles + arrival circles from the database (266)
        CreateWarehouseStoredSilver(), // durable warehouse bank balance (267)
        new(
            "20261223_268_pindus_spartan_wizard_magic_attack",
            "Set Pindus Elite Spartan Wizard magical attack and fire stun presentation",
            """
            INSERT INTO public.gm_monster_attributes (
                map_id, template_key, display_name, magic_attack, note, updated_by
            )
            VALUES (
                38,
                'c_eliteA_mage_002',
                '[Elite]Spartan Wizard',
                18000,
                'Pindus magical Fireball attack with stun presentation',
                'content-balance'
            )
            ON CONFLICT (map_id, template_key) DO UPDATE
            SET display_name = EXCLUDED.display_name,
                magic_attack = EXCLUDED.magic_attack,
                note = EXCLUDED.note,
                updated_at = now(),
                updated_by = EXCLUDED.updated_by;
            """),
        new(
            "20261223_269_pindus_athenian_wizard_magic_attack",
            "Set Pindus Elite Athenian Wizard magical attack and fire stun presentation",
            """
            INSERT INTO public.gm_monster_attributes (
                map_id, template_key, display_name, magic_attack, note, updated_by
            )
            VALUES (
                38,
                'c_eliteA_mage_001',
                '[Elite]Athenian Wizard',
                18000,
                'Pindus magical Fireball attack with stun presentation',
                'content-balance'
            )
            ON CONFLICT (map_id, template_key) DO UPDATE
            SET display_name = EXCLUDED.display_name,
                magic_attack = EXCLUDED.magic_attack,
                note = EXCLUDED.note,
                updated_at = now(),
                updated_by = EXCLUDED.updated_by;
            """),
        new(
            "20261223_270_pindus_spartan_general_physical_attack",
            "Set Pindus Elite Spartan General physical attack",
            """
            INSERT INTO public.gm_monster_attributes (
                map_id, template_key, display_name, physical_attack, note, updated_by
            )
            VALUES (
                38,
                'c_eliteA_greecewarrior_002',
                '[Elite]Sparta General',
                28000,
                'Pindus physical attack balance',
                'content-balance'
            )
            ON CONFLICT (map_id, template_key) DO UPDATE
            SET display_name = EXCLUDED.display_name,
                physical_attack = EXCLUDED.physical_attack,
                note = EXCLUDED.note,
                updated_at = now(),
                updated_by = EXCLUDED.updated_by;
            """),
        new(
            "20261223_271_pindus_athenian_general_physical_attack",
            "Set Pindus Elite Athenian General physical attack",
            """
            INSERT INTO public.gm_monster_attributes (
                map_id, template_key, display_name, physical_attack, note, updated_by
            )
            VALUES (
                38,
                'c_eliteA_greecewarrior_001',
                '[Elite]Athenian General',
                28000,
                'Pindus physical attack balance',
                'content-balance'
            )
            ON CONFLICT (map_id, template_key) DO UPDATE
            SET display_name = EXCLUDED.display_name,
                physical_attack = EXCLUDED.physical_attack,
                note = EXCLUDED.note,
                updated_at = now(),
                updated_by = EXCLUDED.updated_by;
            """),
        new(
            "20261223_272_pindus_dragon_magic_attack",
            "Set Pindus Dragon magical attack to 8000",
            """
            INSERT INTO public.gm_monster_attributes (
                map_id, template_key, display_name, magic_attack, note, updated_by
            )
            VALUES (
                38,
                'B_bossA_dragon_002',
                'Pindus Dragon',
                8000,
                'Pindus magical AoE attack balance',
                'content-balance'
            )
            ON CONFLICT (map_id, template_key) DO UPDATE
            SET display_name = EXCLUDED.display_name,
                magic_attack = EXCLUDED.magic_attack,
                note = EXCLUDED.note,
                updated_at = now(),
                updated_by = EXCLUDED.updated_by;
            """)
    ];
}
