using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Godswar.Server.Game;
using Godswar.Server.Networking;
using Godswar.Server.Packets;
using Godswar.Server.Protocol;
using Godswar.Server.State;

namespace Godswar.Server.ProtocolChecks;

internal static partial class Program
{
    private const int ConcurrentPacketCount = 512;
    private const int ConcurrentPacketLength = 37;
    private const ushort ConcurrentPacketOpcode = 0x6F6F;

    public static async Task<int> Main(string[] args)
    {
        // LOGINFIX: the older fixtures log in on the game port without a password login first. Keep them on
        // the old path; "Legacy game login handoff" below checks the handoff itself.
        if (Environment.GetEnvironmentVariable("GODSWAR_LEGACY_GAME_LOGIN_HANDOFF") is null)
        {
            Environment.SetEnvironmentVariable("GODSWAR_LEGACY_GAME_LOGIN_HANDOFF", "0");
        }
        // RELEASE: these feature switches are opt-in (=1) in the release build; the checks exercise the
        // features with them on, as their builders did. Set before any type reads them (static readonly).
        foreach (var name in new[] { "GODSWAR_PET_MERCHANT_STEED", "GODSWAR_FORGE_GEM_COMPOUND",
                     "GODSWAR_FORGE_EQUIP_COMPOUND", "GODSWAR_AMETHYST_PICK" })
        {
            if (Environment.GetEnvironmentVariable(name) is null)
            {
                Environment.SetEnvironmentVariable(name, "1");
            }
        }
        if (args.Length == 1 && args[0] == "--schema-metadata")
        {
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                migrationCount = PostgresSchemaMigrationCatalog.All.Count,
                migrationHead = PostgresSchemaMigrationCatalog.All[^1].Id
            }));
            return 0;
        }
        if (args.Length == 1 && args[0] == "--print-stats-sql")
        {
            // MONSTER-WORKBENCH: the server's own character stat SQL, to list the tables a build preview must shadow.
            Console.WriteLine(Godswar.Server.State.PostgresCharacterRuntimeItemProjectionSql.CalculatedStatsForCharacter);
            return 0;
        }
        if (args.Length == 2 && args[0] == "--dump-instance-rosters")
        {
            return InstanceRosterDumpTool.Run(args[1]);
        }
        if (args.Length is 2 or 3 && args[0] == "--monster-curve-parity")
        {
            // MONSTER-CURVES: golden parity on a real (rig) database, read-only (optional 3rd arg: per-spawn dump file).
            return await MonsterCurveParityTool.RunAsync(args[1], args.Length == 3 ? args[2] : null);
        }
        if (args.Length >= 1 && args[0] == "--forge-rolls")
        {
            // FORGE: empirical success rate per level beside the client table.
            return ForgeRollTableChecks.Run(args);
        }
        (string Name, Func<Task> Run)[] checks =
        [
            (ProtocolCheckRunnerChecks.CheckName, ProtocolCheckRunnerChecks.RunAsync),
            // ROUND3: execute the existing full Wonderland stage and passive-hazard regressions.
            (WonderlandMapChecks.CheckName, WonderlandMapChecks.RunAsync),
            (PostgresWonderlandPublicationChecks.CheckName, PostgresWonderlandPublicationChecks.RunAsync),
            (WonderlandMonsterBehaviorChecks.CheckName, WonderlandMonsterBehaviorChecks.RunAsync),
            // ROUND3: exercise real handler portal hops after every committed island clear.
            (InstanceCallerHandlerChecks.WonderlandPublicationCheckName, InstanceCallerHandlerChecks.RunWonderlandPublicationAsync),
            (NpcContentOverrideChecks.CheckName, NpcContentOverrideChecks.RunAsync),
            (MoneyBagChecks.CheckName, MoneyBagChecks.RunAsync),
            (ProgressItemChecks.CheckName, ProgressItemChecks.RunAsync),
            (GoldBoxDialChecks.CheckName, GoldBoxDialChecks.RunAsync),
            (ClassChangeChecks.CheckName, ClassChangeChecks.RunAsync),
            (EquipmentShiftChecks.CheckName, EquipmentShiftChecks.RunAsync), // B22 B27-C
            (EconomyMountChecks.CheckName, EconomyMountChecks.RunAsync), // ECONOMY r11
            (MarriageChecks.CheckName, MarriageChecks.RunAsync),
            (ArenaFeatureChecks.CheckName, ArenaFeatureChecks.RunAsync), // ARENA
            (DuelArenaPkModeChecks.CheckName, DuelArenaPkModeChecks.RunAsync), // DUEL-ARENA
            (FactionPvpChecks.CheckName, FactionPvpChecks.RunAsync), // FACTION-PVP
            (GmMallChecks.CheckName, GmMallChecks.RunAsync),
            (MallOverrideChecks.CheckName, MallOverrideChecks.RunAsync),
            (NpcBattlefieldTeleportChecks.CheckName, NpcBattlefieldTeleportChecks.RunAsync),
            (TransporterMenuPolicyChecks.CheckName, TransporterMenuPolicyChecks.RunAsync), // B22
            (TransporterHandlerChecks.MenuEditorCheckName, TransporterHandlerChecks.RunMenuEditorAsync), // B22
            (TransporterHandlerChecks.PagesCheckName, TransporterHandlerChecks.RunPagesAsync), // B22 B26-T
            (TransporterHandlerChecks.BoardNoticeCheckName, TransporterHandlerChecks.RunBoardNoticeAsync), // W20
            (TransporterHandlerChecks.NpcIdleDescriptionCheckName, TransporterHandlerChecks.RunNpcIdleDescriptionAsync), // W62
            (TransporterHandlerChecks.NpcQuestsRowCheckName, TransporterHandlerChecks.RunNpcQuestsRowAsync), // NPC-QUESTS-ROW
            (TransporterHandlerChecks.PostmanPrizeChestCheckName, TransporterHandlerChecks.RunPostmanPrizeChestAsync), // MAIL-P0
            (TransporterHandlerChecks.ParcelClerkCheckName, TransporterHandlerChecks.RunParcelClerkAsync), // MAIL-PARCEL
            (MailLetterChecks.CheckName, MailLetterChecks.RunAsync), // MAIL-PARCEL step B
            (MailLetterChecks.PostgresCheckName, MailLetterChecks.RunPostgresAsync), // MAIL-PARCEL step B
            (MailLetterChecks.AttachmentsCheckName, MailLetterChecks.RunAttachmentsPostgresAsync), // MAIL-PARCEL step C
            (TransporterHandlerChecks.LabyrinthQuestsRowCheckName, TransporterHandlerChecks.RunLabyrinthQuestsRowAsync), // O53
            (PotionUsePolicyChecks.CheckName, PotionUsePolicyChecks.RunAsync),
            (PotionReceiptChecks.CheckName, PotionReceiptChecks.RunAsync),
            (PotionHandlerChecks.CheckName, PotionHandlerChecks.RunAsync),
            (CachedVitalsProjectionChecks.CheckName, CachedVitalsProjectionChecks.RunAsync),
            (TitleGrantCapabilityChecks.CheckName, TitleGrantCapabilityChecks.RunAsync),
            (TitleFortuneChecks.CheckName, TitleFortuneChecks.RunAsync), // TITLES
            (TitleRewardChecks.CheckName, TitleRewardChecks.RunAsync), // TITLE-REWARDS W65
            (LelantineWeeklyTitleChecks.CheckName, LelantineWeeklyTitleChecks.RunAsync), // W69
            (LelantineWeeklyTitleChecks.PostgresCheckName, LelantineWeeklyTitleChecks.RunPostgresAsync), // W69
            (TitleExpiryChecks.CheckName, TitleExpiryChecks.RunAsync), // TITLE-EXPIRY
            (TitleExpiryChecks.PostgresCheckName, TitleExpiryChecks.RunPostgresAsync), // TITLE-EXPIRY
            (BuffAdminChecks.CheckName, BuffAdminChecks.RunAsync),
            (CharacterStatsAdminChecks.CheckName, CharacterStatsAdminChecks.RunAsync), // CHAR-STATS
            (CharacterStatsPreviewChecks.CheckName, CharacterStatsPreviewChecks.RunAsync), // MONSTER-WORKBENCH E2
            (InventorySortChecks.CheckName, InventorySortChecks.RunAsync),
            (RuntimeExperienceBoostChecks.CheckName, RuntimeExperienceBoostChecks.RunAsync), // ROUND3
            (PvpBasicAttackRuntimeChecks.GenericBuffCheckName, PvpBasicAttackRuntimeChecks.RunGenericBuffAsync), // ROUND3
            (PvpBasicAttackRuntimeChecks.GenericAmplificationCheckName, PvpBasicAttackRuntimeChecks.RunGenericAmplificationAsync), // ROUND3
            (PvpBasicAttackRuntimeChecks.OperatorMountCheckName, PvpBasicAttackRuntimeChecks.RunOperatorMountsAsync), // ROUND3
            (PvpBasicAttackRuntimeChecks.PeriodicCadenceCheckName, PvpBasicAttackRuntimeChecks.RunPeriodicCadenceAsync), // ROUND3
            (PvpBasicAttackRuntimeChecks.PeriodicDamageCheckName, PvpBasicAttackRuntimeChecks.RunPeriodicDamageAsync), // ROUND3
            (PvpBasicAttackRuntimeChecks.BuffInspectionCheckName, PvpBasicAttackRuntimeChecks.RunBuffInspectionAsync),
            (PvpBasicAttackRuntimeChecks.FriendlyStatusesCheckName, PvpBasicAttackRuntimeChecks.RunFriendlyStatusesAsync), // W2 friendly statuses
            (PvpBasicAttackRuntimeChecks.PvpFactionCheckName, PvpBasicAttackRuntimeChecks.RunPvpFactionAsync), // PVP-FACTION (K)
            (CharacterNameChecks.ProtocolName, CharacterNameChecks.RunProtocolAsync),
            (CharacterNameChecks.DatabaseName, CharacterNameChecks.RunDatabaseAsync),
            (CharacterNameChecks.SoftDeleteName, CharacterNameChecks.RunSoftDeleteSourceAsync), // SOFTDEL-NAMES
            (MultiCharacterChecks.Name, MultiCharacterChecks.RunAsync), // MULTICHAR
            (MultiLoginChecks.Name, MultiLoginChecks.RunAsync), // MULTILOGIN
            (InstanceReconnectSessionBindingChecks.Name, InstanceReconnectSessionBindingChecks.RunAsync), // RECONNECT
            (PostgresPetDurableCommandIntegrationChecks.PotionCheckName, PostgresPetDurableCommandIntegrationChecks.RunPotionsAsync),
            (PostgresPetDurableCommandIntegrationChecks.MoneyBagCheckName, PostgresPetDurableCommandIntegrationChecks.RunMoneyBagsAsync),
            (PetMarkSavvyChecks.CheckName, PetMarkSavvyChecks.RunAsync), // PET-MARK
            (PostgresPetDurableCommandIntegrationChecks.PetMarkCheckName, PostgresPetDurableCommandIntegrationChecks.RunPetMarkAsync), // PET-MARK
            (PostgresPetDurableCommandIntegrationChecks.PetMarkStatSpellCheckName, PostgresPetDurableCommandIntegrationChecks.RunPetMarkStatSpellAsync), // PET-MARK
            (PostgresPetDurableCommandIntegrationChecks.ProgressItemCheckName, PostgresPetDurableCommandIntegrationChecks.RunProgressItemsAsync),
            (MonsterOverrideChecks.CheckName, MonsterOverrideChecks.RunAsync),
            (MonsterDamageBandChecks.CheckName, MonsterDamageBandChecks.RunAsync), // W23
            (GmNpcDialogueChecks.CheckName, GmNpcDialogueChecks.RunAsync),
            (VillagersChecks.CheckName, VillagersChecks.RunAsync), // VILLAGERS
            (WardrobeJadeChecks.CheckName, WardrobeJadeChecks.RunAsync), // WARDROBE-JADES
            (DeerHornFashionChecks.CheckName, DeerHornFashionChecks.RunAsync), // DEER-HORN-FASHION
            (CursedLandContentChecks.CheckName, CursedLandContentChecks.RunAsync),
            (QuestActorContentChecks.CheckName, QuestActorContentChecks.RunAsync),
            .. CoreRuntimeCheckCatalog.All,
            .. WorldTravelCheckCatalog.All,
            .. LegacyInstanceCheckCatalog.All,
            (HarborAttackEntryProtocolChecks.CheckName,
                HarborAttackEntryProtocolChecks.RunAsync),
            (ChatChannelChecks.CheckName, ChatChannelChecks.RunAsync),
            ("Native local-player scene-change packet", MapSceneChangePacketChecks.RunAsync),
            ("Quest chain completion and history reset planner", QuestChainPlannerChecks.RunAsync), // ROUND-QUESTRESET
            (PostgresLegacyGameLoginHandoffStoreChecks.CheckName, PostgresLegacyGameLoginHandoffStoreChecks.RunAsync), // ROUND-SHAREDHANDOFF
            (PostgresNpcDialogueSuccessorIntegrationChecks.CheckName, PostgresNpcDialogueSuccessorIntegrationChecks.RunAsync), // ROUND-NPCSUCCESSOR
            ("Player combat and committed-progression ECS parity", PlayerCombatEcsParityChecks.RunAsync),
            ("Live reversible player-combat ECS adapter", PlayerCombatEcsLiveAdapterChecks.RunAsync),
            ("Player movement ECS projection parity", PlayerMovementEcsParityChecks.RunAsync),
            ("Live reversible player-movement ECS adapter", PlayerMovementEcsLiveAdapterChecks.RunAsync),
            ("Monster-to-player damage ECS parity", MonsterPlayerDamageEcsParityChecks.RunAsync),
            ("Live reversible monster-to-player damage ECS adapter", MonsterPlayerDamageEcsLiveAdapterChecks.RunAsync),
            ("Pet Healing talent ECS policy", PetHealingTalentEcsChecks.RunAsync),
            ("Pet Healing live adapter lifecycle", PetHealingTalentLiveAdapterChecks.RunAsync),
            ("Pet Healing combat-text and vitals protocol", PetHealingTalentProtocolChecks.RunAsync),
            .. DataArchitectureIntegrationChecks(),
            .. PetProtocolCheckCatalog.All,
            .. IntonedCombatSkillCheckCatalog.All,
            // BagConsumableUseChecks is parked with the paused bag-consumable
            // feature: its frame builder does not reproduce the captured
            // opcode-10040 cast yet, and the runtime wiring is removed, so the
            // check is not registered until that work resumes.
            ("Character camp starting location", CheckCharacterCampStartingLocationAsync),
            ("Saved character location persistence", CheckSavedCharacterLocationPersistenceAsync),
            ("Persistent monster-kill progression", CheckMonsterKillProgressionAsync),
            (ServerRatesChecks.CheckName, ServerRatesChecks.RunAsync), // RATES
            (LootRollProfileChecks.CheckName, LootRollProfileChecks.RunAsync), // ATTR
            (ChestGearAttributeChecks.CheckName, ChestGearAttributeChecks.RunAsync), // CHEST-GEAR
            (BoxTierChecks.CheckName, BoxTierChecks.RunAsync), // BOXES-TIER
            (ProfessionEventDropChecks.EventDropCheckName, ProfessionEventDropChecks.RunEventDropsAsync), // PROF q07
            (ProfessionEventDropChecks.BlueprintCheckName, ProfessionEventDropChecks.RunBlueprintsAsync), // PROF q09
            (ProfessionEventDropChecks.SigilCheckName, ProfessionEventDropChecks.RunSigilAsync), // PROF q06
            (ProfessionSliceChecks.PacketCheckName, ProfessionSliceChecks.RunPacketsAsync), // PROF slice 1
            (ProfessionSliceChecks.RulesCheckName, ProfessionSliceChecks.RunRulesAsync), // PROF slice 1
            (ProfessionSliceChecks.TimingCheckName, ProfessionSliceChecks.RunTimingAsync), // PROF slice 1 rig fix
            (GatheringSliceChecks.PacketCheckName, GatheringSliceChecks.RunPacketsAsync), // PROF slice 2
            (GatheringSliceChecks.RulesCheckName, GatheringSliceChecks.RunRulesAsync), // PROF slice 2
            (SoulStoneSourceChecks.CheckName, SoulStoneSourceChecks.RunAsync), // ROUND3 PROF soul stones
            (ProfessionSkillbookSourceChecks.CheckName, ProfessionSkillbookSourceChecks.RunAsync), // PROF skillbook source
            (KelsisContestChecks.RulesCheckName, KelsisContestChecks.RunRulesAsync), // KELSIS F-15
            (KelsisContestChecks.WiringCheckName, KelsisContestChecks.RunWiringAsync), // KELSIS F-15
            (GuildStoneChanceChecks.CheckName, GuildStoneChanceChecks.RunAsync), // GUILDSTONE
            (MagicBellSourceChecks.CheckName, MagicBellSourceChecks.RunAsync), // F-143 Magic Bell sources
            (SkillLevelExtensionChecks.CheckName, SkillLevelExtensionChecks.RunAsync), // B22 K1 skill levels 6-10
            (ClassFieldSkillChecks.CheckName, ClassFieldSkillChecks.RunAsync), // B22 B23-F class field skills
            (CorpseLootLimitChecks.CheckName, CorpseLootLimitChecks.RunAsync), // F-166 corpse loot cap
            (CorpseLootPagingChecks.CheckName, CorpseLootPagingChecks.RunAsync), // LOOT PAGING drop.corpse_pages
            (ServerNextChecks.PotionCheckName, ServerNextChecks.RunPotionsAsync), // NEXT potions
            (ServerNextChecks.ExpiryCheckName, ServerNextChecks.RunExpiryAsync), // NEXT expiry
            (ServerNextChecks.MedalCheckName, ServerNextChecks.RunMedalAsync), // NEXT b06
            (EconomyMedalChecks.CheckName, EconomyMedalChecks.RunAsync), // ECONOMY r10
            (WonderlandIslandScaleChecks.CheckName, WonderlandIslandScaleChecks.RunAsync), // WL-SLIDERS
            (PostgresWonderlandTitleChecks.CheckName, PostgresWonderlandTitleChecks.RunAsync), // S5: was never registered
            (PostgresWonderlandTitleChecks.LateJoinerCheckName, PostgresWonderlandTitleChecks.RunLateJoinerAsync), // S5 late joiner
            (InstanceCallerHandlerChecks.WonderlandLateJoinerCheckName, InstanceCallerHandlerChecks.RunWonderlandLateJoinerAsync), // S5 registry side
            (InstanceCallerHandlerChecks.BoundedSettlementRetriesCheckName, AtlantisClearGatedScope.Wrap(InstanceCallerHandlerChecks.RunBoundedSettlementRetriesAsync)), // S5b bounded retries; ATLANTIS-TIMED
            (OperatorAuthorityChecks.CheckName, OperatorAuthorityChecks.RunAsync),
            (GmPowerPolicyChecks.CheckName, GmPowerPolicyChecks.RunAsync), // W5B
            (GmTeleportCatalogChecks.CheckName, GmTeleportCatalogChecks.RunAsync), // GM-TELEPORT
            (AutoskillRuleChecks.CheckName, AutoskillRuleChecks.RunAsync), // AUTOSKILL-TALENTS
            (W6BWellAndStatusChecks.CheckName, W6BWellAndStatusChecks.RunAsync), // W6B
            (B21ServerSettingsChecks.CheckName, B21ServerSettingsChecks.RunAsync), // B21 S2
            (B22W11ShopChecks.CheckName, B22W11ShopChecks.RunAsync), // B22 W11
            (B22G2Checks.GemCheckName, B22G2Checks.RunGemsAsync), // B22 G2 rare gems
            (B22G2Checks.ClassSuitCheckName, B22G2Checks.RunClassSuitAsync), // B22 G2 Class Suit V-VII
            (B22G2Checks.MedalCheckName, B22G2Checks.RunMedalsAsync), // B22 G2 medal drops
            (B22G2Checks.SanctumCheckName, B22G2Checks.RunSanctumAsync), // B22 G2 Aether Sanctum
            (B23SanctumChecks.CheckName, B23SanctumChecks.RunAsync), // B23-S Sanctum bosses
            (DelphiThebesPortalChecks.CheckName, DelphiThebesPortalChecks.RunAsync), // DELPHI-THEBES portal rings
            (TitanIslesChecks.CheckName, TitanIslesChecks.RunAsync), // ENDGAME Isles of the Titans
            (HemlockIsleChecks.CheckName, HemlockIsleChecks.RunAsync), // HEMLOCK Hemlock Island
            (AtlantisRankScaleChecks.CheckName, AtlantisRankScaleChecks.RunAsync), // ATL-SLIDERS Atlantis rank sliders
            (MonsterCurveChecks.CheckName, MonsterCurveChecks.RunAsync), // MONSTER-CURVES hot stat curves
            (MonsterSpawnAttackFinalChecks.CheckName, MonsterSpawnAttackFinalChecks.RunAsync), // MR3 per-spawn attack final
            (MonsterRankExperienceChecks.CheckName, MonsterRankExperienceChecks.RunAsync), // MR1 rank kill EXP
            (MonsterEndgameAttackChecks.CheckName, MonsterEndgameAttackChecks.RunAsync), // MR2 end-game attack
            (SystemAlertChecks.CheckName, SystemAlertChecks.RunAsync), // IG2 system alerts
            (WorldBossRespawnChecks.CheckName, WorldBossRespawnChecks.RunAsync), // MR4 boss respawn
            (MonsterMagicAppendChecks.CheckName, MonsterMagicAppendChecks.RunAsync), // MR5 magic append
            (MonsterTemplatePercentChecks.CheckName, MonsterTemplatePercentChecks.RunAsync), // E4 template percent
            (B26W16Checks.EndgameCheckName, B26W16Checks.RunEndgameAsync), // W16 end-game master switch
            (B26W16Checks.ShopCheckName, B26W16Checks.RunShopsAsync), // W16 d125 mall purge, d126 Vigor
            (B26W16Checks.NpcCheckName, B26W16Checks.RunNpcAsync), // W16 d128 silent NPC buttons
            (B27MountDragonChecks.GearCheckName, B27MountDragonChecks.RunGearAsync), // B27 d138 mount gear upgrade
            (B27MountDragonChecks.DragonCheckName, B27MountDragonChecks.RunDragonAsync), // B27 d139 dragon pieces
            (Round2Checks.CheckName, Round2Checks.RunAsync), // ROUND2
            ("Minimum client build login gate", LegacyAuthenticationProfileChecks.RunClientBuildAsync), // ROUND3
            ("Client build number recorded and logged", LegacyAuthenticationProfileChecks.RunClientBuildRecordingAsync), // ROUND-CLIENTBUILD
            (SpyInvasionChecks.CheckName, SpyInvasionChecks.RunAsync), // SPIES
            (PartyKillShareChecks.CheckName, PartyKillShareChecks.RunAsync), // PARTY (r02)
            (EconomyMentorChecks.CheckName, EconomyMentorChecks.RunAsync), // ECONOMY mentor
            (EventBoardChecks.CheckName, EventBoardChecks.RunAsync), // EVENTSBOARD
            (ServerMessageRoutingChecks.CheckName, ServerMessageRoutingChecks.RunAsync), // CHATBOX routing
            (GateChecks.CheckName, GateChecks.RunAsync), // FINALISE2 (P1 gates)
            (PanChainChecks.CheckName, PanChainChecks.RunAsync), // PAN CHAIN
            (PanChainSpawnChecks.CheckName, PanChainSpawnChecks.RunAsync), // PAN CHAIN slice 2
            (HeraLabyrinthChecks.CheckName, HeraLabyrinthChecks.RunAsync), // HERA'S LABYRINTH (F-161)
            (EventOpeningNoticeChecks.CheckName, EventOpeningNoticeChecks.RunAsync), // W4F
            (GameLimitProfileChecks.CheckName, GameLimitProfileChecks.RunAsync), // W4F
            (LelantineFarmRoundChecks.CheckName, LelantineFarmRoundChecks.RunAsync),
            (PlayerTradeChecks.CheckName, PlayerTradeChecks.RunAsync), // TRADE
            (BagsRetailChecks.CheckName, BagsRetailChecks.RunAsync), // BAGS-RETAIL
            (ItemStackChecks.CheckName, ItemStackChecks.RunAsync), // ITEM-STACKS
            (GiftChainChecks.CheckName, GiftChainChecks.RunAsync), // GIFTCHAIN
            (BattlefieldRewardChecks.CheckName, BattlefieldRewardChecks.RunAsync), // BATTLEFIELD
            (WildPetCaptureChecks.CheckName, WildPetCaptureChecks.RunAsync), // petcapture
            (TreasureLandCaptureChecks.CheckName, TreasureLandCaptureChecks.RunAsync), // PETNET
            (
                PlayerExperienceSealingChecks.CheckName,
                PlayerExperienceSealingChecks.RunAsync),
            (
                FighterLevelSealToolChecks.CheckName,
                FighterLevelSealToolChecks.RunAsync),
            (
                FighterExperienceFixtureToolChecks.CheckName,
                FighterExperienceFixtureToolChecks.RunAsync),
            (
                LegacyFighterExperienceWireChecks.CheckName,
                LegacyFighterExperienceWireChecks.RunAsync),
            ("Donator and Battle Pass progression benefits", CheckExperienceBoostStackingAsync),
            ("Pet EXP boost settlement boundary", PetExperienceRewardBoundaryChecks.RunAsync),
            ("Online-only EXP and Talent boost duration", CheckOnlineProgressionBoostDurationAsync),
            ("World-session owned boost clock", CheckWorldSessionOwnedBoostClockAsync),
            ("Working-original login bootstrap manifest", CheckAfterLoginManifestAsync),
            ("Working-original character preview layout", CheckCharacterPreviewAsync),
            ("EnterMain character identity and saved location", CheckEnterMainCharacterIdentityAsync),
            (
                TalentProgressionPolicyChecks.CheckName,
                TalentProgressionPolicyChecks.RunAsync),
            ("Warrior talent ID-zero upgrade protocol", CheckWarriorTalentIdZeroUpgradeAsync),
            ("JSON warrior talent persistence", CheckJsonWarriorTalentPersistenceAsync),
            ("Warrior starter skill packets", CheckWarriorStarterSkillPacketsAsync),
            ("JSON provider starter skill", CheckJsonProviderStarterSkillAsync),
            ("Skill combat catalog", CheckSkillCombatCatalogAsync),
            ("Skill combat cast and cooldown timing", SkillCombatTimingCatalogChecks.RunAsync),
            (
                PriestHealingSkillCatalogChecks.CheckName,
                PriestHealingSkillCatalogChecks.RunAsync),
            ("Native mount Ride status and spawn protocol", CheckMountRideProtocolAsync),
            ("Mount and mount-gear Q20/G25 stat progression", MountEquipmentProgressionChecks.RunAsync),
            ("Immediate mount Ride dismount toggle", CheckImmediateMountRideDismountAsync),
            ("Atomic mount Ride activation commit", CheckAtomicMountRideActivationAsync),
            ("Sacred Zeal runtime-status composition", CheckSacredZealStatusCompositionAsync),
            ("Holy Ward runtime-status mitigation", CheckHolyWardStatusCompositionAsync),
            ("Priest Gaia Care and Mana Shield statuses", CheckPriestDefensiveStatusCompositionAsync),
            ("Skill cast target and impact layout", CheckSkillCastTargetAndImpactAsync),
            ("Native skill-cast interruption packet", SkillCastInterruptPacketChecks.RunAsync),
            (
                MonsterAttackPresentationChecks.CheckName,
                MonsterAttackPresentationChecks.RunAsync),
            (
                "Skill cast lifecycle cancellation races",
                BackhaulSkillHandlerChecks.RunCastingLifecycleRacesAsync),
            (
                "Skill cast authoritative interruption boundaries",
                BackhaulSkillHandlerChecks
                    .RunAuthoritativeInterruptionBoundariesAsync),
            ("Basic and monster attack packet layouts", CheckAttackPacketLayoutsAsync),
            ("Dynamic original-server time response", CheckServerTimePacketAsync),
            ("Zodiac full-sync and accumulation protocol", CheckZodiacProtocolAsync),
            ("Zodiac online-energy cadence and day policy", CheckZodiacOnlineEnergyPolicyAsync),
            ("JSON Zodiac creation persistence", CheckJsonZodiacPersistenceAsync),
            ("Zodiac level-up policy and protocol", CheckZodiacLevelUpgradeAsync),
            ("JSON Zodiac level-up persistence", CheckJsonZodiacLevelUpgradePersistenceAsync),
            ("Serialized Zodiac accrual and level-up", CheckZodiacLevelUpgradeSerializationAsync),
            ("PostgreSQL Zodiac level-up race", PostgresZodiacLevelUpgradeIntegrationChecks.RunAsync),
            ("Zodiac skill-grid activation and persistence", CheckZodiacSkillGridActivationAsync),
            ("Zodiac skill-grid upgrade and persistence", CheckZodiacSkillGridUpgradeAsync),
            (
                ZodiacDefensiveSkillProjectionChecks.CheckName,
                ZodiacDefensiveSkillProjectionChecks.RunAsync),
            ("PostgreSQL Zodiac skill-grid race", PostgresZodiacSkillGridIntegrationChecks.RunAsync),
            (ZodiacOffensiveSkillProjectionChecks.CheckName, ZodiacOffensiveSkillProjectionChecks.RunAsync),
            ("Player passive recovery protocol", CheckPlayerRecoveryProtocolAsync),
            ("PlayerWorldSpawn layout", CheckPlayerWorldSpawnAsync),
            ("PlayerWorldSpawn captured appearance", CheckPlayerWorldAppearanceAsync),
            ("PlayerWorldSpawn full quality/grade extension", CheckPlayerWorldExtendedAppearanceAsync),
            ("PlayerWorldSpawn mount overflow priority", CheckPlayerWorldMountOverflowPriorityAsync),
            ("Player auxiliary appearance packets", CheckPlayerAuxiliaryAppearanceAsync),
            ("PlayerInspectEquipment packed slots and details", CheckPlayerInspectExtendedSlotsAsync),
            ("PlayerDetail vitals and wallet layout", CheckPlayerDetailAsync),
            ("PlayerStatusUpdate layout", CheckPlayerStatusUpdateAsync),
            (GuildPanelStatusChecks.CheckName, GuildPanelStatusChecks.RunAsync),
            (GuildListProtocolChecks.CheckName, GuildListProtocolChecks.RunAsync),
            (GuildProfileTitleChecks.CheckName, GuildProfileTitleChecks.RunAsync),
            (GuildApplicationNoticeChecks.CheckName, GuildApplicationNoticeChecks.RunAsync),
            (GuildRulesChecks.CheckName, GuildRulesChecks.RunAsync), // GUILD
            ("Native status-effect sync layout", CheckPlayerStatusEffectsAsync),
            ("Post-enter UI-ready bootstrap gate", CheckPostEnterBootstrapGateAsync),
            ("Captured accepted-quest replay exclusion", CheckCapturedAcceptedQuestReplayExclusionAsync),
            ("Guarded bag-to-equipment persistence and snapshot", CheckGuardedEquipmentMoveAsync),
            ("Rejected right-click equip authoritative slot", CheckRejectedEquipRefreshSlotAsync),
            ("Genuine equipment-kind persistence guard", EquipmentKindGuardChecks.RunAsync),
            ("Holy-stone targeted authoritative-item preservation", CheckHolyStoneAuthoritativePersistencePlanAsync),
            ("Holy-stone stock-client level projection", CheckHolyStoneWireLevelProjectionAsync),
            ("Occupied ghost-slot bag move parsing", CheckOccupiedGhostSlotBagMoveParsingAsync),
            ("Confirmed bag-item deletion protocol and persistence", CheckBagItemDeletionAsync),
            ("Developer material item command", CheckDeveloperForgingMaterialCommandAsync),
            (
                DeveloperRubyCommandChecks.CheckName,
                DeveloperRubyCommandChecks.RunAsync),
            (
                DeveloperHolyBoxGrantChecks.CheckName,
                DeveloperHolyBoxGrantChecks.RunAsync),
            (
                DeveloperCostumeGrantChecks.CheckName,
                DeveloperCostumeGrantChecks.RunAsync),
            ("Developer mount catalog, command, and JSON grant", DeveloperMountCommandChecks.RunAsync),
            ("PostgreSQL developer mount grant and audit", PostgresDeveloperMountIntegrationChecks.RunAsync),
            ("PostgreSQL developer clear-bag scope and audit", PostgresKitBagClearIntegrationChecks.RunAsync),
            ("Equipment forging packet protocol", ForgeProtocolChecks.RunAsync),
            ("Equipment forging rule catalog and calculator", EquipmentForgeCatalogChecks.RunAsync),
            (ForgeCompoundChecks.CheckName, ForgeCompoundChecks.RunAsync), // FORGEGEMS
            ("Atomic equipment-forge persistence", ForgeTransactionChecks.RunAsync),
            ("PostgreSQL equipment-forge race and preservation", PostgresForgeIntegrationChecks.RunAsync),
            ("Gear-enhancement material catalog and planner", GearEnhancementStateChecks.RunAsync),
            ("Gear Mentor material, planner, and protocol", GearMentorStateChecks.RunAsync),
            ("PostgreSQL Gear Mentor race and preservation", PostgresGearMentorIntegrationChecks.RunAsync),
            (ClassSuitWireProtocolChecks.CheckName, ClassSuitWireProtocolChecks.RunAsync),
            (ClassSuitCommandContractChecks.CheckName, ClassSuitCommandContractChecks.RunAsync),
            (ClassSuitExecutionContractChecks.CheckName, ClassSuitExecutionContractChecks.RunAsync),
            ("Class Suit conversion catalog and planner", ClassSuitConversionPlannerChecks.RunAsync),
            ("Class Suit attribute catalog and planner", ClassSuitAttributePlannerChecks.RunAsync),
            (
                ElementalClassSuitAttributeChecks.CheckName,
                ElementalClassSuitAttributeChecks.RunAsync),
            (ClassSuitHandlerChecks.CheckName, ClassSuitHandlerChecks.RunAsync),
            ("Atomic gear-enhancement persistence", GearEnhancementTransactionChecks.RunAsync),
            (
                PostgresGearEnhancementIntegrationChecks.CheckName,
                PostgresGearEnhancementIntegrationChecks.RunAsync),
            (
                PostgresEquipmentForgeCommandIntegrationChecks.CheckName,
                PostgresEquipmentForgeCommandIntegrationChecks.RunAsync),
            ("Gear-enhancer initial NPC protocol", CheckGearEnhancerInitialProtocolAsync),
            ("Holy-suit design original NPC protocol", CheckHolySuitDesignProtocolAsync),
            ("Holy-suit bounded stock-client wire protocol", HolySuitWireProtocolChecks.RunAsync),
            .. CapitalCommerceCheckCatalog.All,
            .. MedusaCheckCatalog.All,
            (FactionCrierHandlerChecks.CheckName, FactionCrierHandlerChecks.RunAsync),
            (FactionCrierProjectionChecks.CheckName, FactionCrierProjectionChecks.RunAsync),
            (EventsNpcChecks.CheckName, EventsNpcChecks.RunAsync), // EVENTSNPC
            (TreasureMapDigChecks.CheckName, TreasureMapDigChecks.RunAsync), // Treasure Map digs
            (SummonsGuardiansSealerChecks.CheckName, SummonsGuardiansSealerChecks.RunAsync), // ROUND3 summons
            (SummonsNoExperienceChecks.CheckName, SummonsNoExperienceChecks.RunAsync), // ROUND3 summons F-150
            (
                CompactItemClassAttributeChecks.CheckName,
                CompactItemClassAttributeChecks.RunAsync),
            ("NPC definitions and spawn layout", CheckNpcDefinitionsAndSpawnLayoutAsync),            ("NPC multi-segment scene-key generation", NpcMultiSegmentSceneChecks.RunAsync),
            ("NPC movement-cell visibility", CheckNpcMovementCellVisibilityAsync),
            (
                LuckyGodsWishPolicyChecks.CheckName,
                LuckyGodsWishPolicyChecks.RunAsync),
            (
                ZeusGiftProtocolChecks.CheckName,
                ZeusGiftProtocolChecks.RunAsync),
            ("Monster movement-cell visibility and spawn layout", CheckMonsterMovementCellVisibilityAsync),
            ("World boss outdoor-area catalog", WorldBossCatalogChecks.RunAsync),
            (MonsterLootChannelChecks.CheckName, MonsterLootChannelChecks.RunAsync),
            (MoreStatsCommandChecks.CheckName, MoreStatsCommandChecks.RunAsync), // IG4
            ("Persisted world-boss respawn across restart", CheckPersistedWorldBossRespawnAsync),
            ("Monster ECS shadow parity", MonsterEcsParityChecks.RunAsync),
            ("Reversible monster runtime cutover", MonsterRuntimeCutoverChecks.RunAsync),
            ("Monster movement and lifecycle packet layouts", CheckMonsterMovementPacketLayoutsAsync),
            ("Monster runtime appearance patch", CheckMonsterRuntimeAppearancePatchAsync),
            ("Shared bounded monster runtime and lifecycle", CheckSharedBoundedMonsterRuntimeAsync),
            ("Warrior stun monster-control runtime", MonsterStunChecks.RunAsync),
            (SkillControlLevelExtensionChecks.CheckName, SkillControlLevelExtensionChecks.RunAsync), // SKILL-CONTROLS-L6-10
            (PvpControlCooldownChecks.CheckName, PvpControlCooldownChecks.RunAsync), // STUN-COOLDOWN
            (WonderlandCombatChecks.MonsterControlsCheckName, WonderlandCombatChecks.RunMonsterControlsAsync), // MONSTER-CONTROLS: was never registered
            (MonsterEcsParityChecks.NativeControlsCheckName, MonsterEcsParityChecks.RunNativeControlsAsync), // MONSTER-CONTROLS: was never registered
            ("Passive monster retaliation state machine", CheckMonsterRetaliationRuntimeAsync),
            ("Monster smooth leash return and full-health replacement", CheckMonsterLeashReturnAsync),
            ("Monster return/replacement socket lifecycle", CheckMonsterReturnViewerPacketOrderAsync),
            ("Monster generation reconciliation across bootstrap", CheckMonsterGenerationReconciliationAsync),
            ("Monster old-generation event packet suppression", CheckMonsterOldGenerationEventSuppressionAsync),
            ("Monster same-generation activation refresh", CheckMonsterSameGenerationActivationRefreshAsync),
            ("Monster entering-viewer damage delivery lease", CheckMonsterEnteringViewerDamageLeaseAsync),
            ("Monster health-revision inverse and gap ordering", CheckMonsterHealthRevisionOrderingAsync),
            ("Monster self-viewer inverse damage ordering", CheckMonsterSelfViewerDamageOrderingAsync),
            ("Monster area-damage AOI revision delivery", CheckMonsterAreaDamageDeliveryAsync),
            ("Monster viewer registry AOI scoping", CheckMonsterViewerRegistryAsync),
            ("Map registry world-readiness gate", CheckMapRegistryWorldReadinessAsync),
            .. PlayerWorldObjectIdChecks.All,
            (
                "Password authentication primitives",
                PasswordAuthenticationPrimitiveChecks.RunAsync),
            (
                "Bounded password KDF scheduler",
                PasswordKdfSchedulerChecks.RunAsync),
            (
                "JSON account authentication and migration",
                AccountAuthenticationJsonChecks.RunAsync),
            (
                "Registration collision plaintext authentication",
                RegistrationCollisionAuthenticationChecks.RunAsync),
            ("Secure Phase 2 bounded protocol codecs", SecureProtocolCodecChecks.RunAsync),
            ("Secure Phase 2 legacy transport parity", LegacyByteTransportChecks.RunAsync),
            ("Secure Phase 2 bounded network lifecycle", NetworkRuntimeLifecycleChecks.RunAsync),
            ("Secure Phase 2 TLS mux transport", SecureTlsTransportChecks.RunAsync),
            (
                "Secure Phase 2 single-use game ticket authority",
                SecureGameTicketStoreChecks.RunAsync),
            (
                "Secure Phase 2 authenticated grant and principal flow",
                SecureLoginTicketFlowChecks.RunAsync),
            (
                "Secure Phase 2 authentication idle transition",
                ClientSessionRuntimeChecks.RunSecureAuthenticationIdleTransitionAsync),
            (
                "Mutually exclusive raw or secure listener profile",
                ServerListenerProfileChecks.RunAsync),
            (
                "Fail-closed server runtime and storage profiles",
                ServerRuntimeProfileChecks.RunAsync),
            (
                "Local-development-only legacy authentication",
                LegacyAuthenticationProfileChecks.RunAsync),
            (
                "Controlled-host exact Npgsql validation",
                ControlledHostValidationCommandChecks.RunAsync),
            (
                "Controlled-host exact TLS certificate policy",
                ControlledHostCertificateValidationChecks.RunAsync),
            (
                "Controlled-host exact acceptance options",
                ControlledHostAcceptancePolicyChecks.RunAsync),
            (
                "Controlled-host privacy-safe evidence",
                ControlledHostPrivacyEvidenceChecks.RunAsync),
            (
                "Controlled-host same-user graceful shutdown",
                ControlledHostShutdownControlChecks.RunAsync),
            (
                "Secure Phase 3 UDP Slice 9A/9B binding foundation",
                SecureUdpFoundationChecks.RunAsync),
            (
                "Secure Phase 3 UDP bounded loopback baseline",
                SecureUdpAdmissionBaselineChecks.RunAsync),
            (
                "Secure Phase 4 realtime movement protocol",
                SecureRealtimeMovementProtocolChecks.RunAsync),
            (
                "Secure Phase 4 realtime session authority",
                SecureRealtimeSessionAuthorityChecks.RunAsync),
            (
                "Secure Phase 4 authoritative movement policy",
                AuthoritativePlayerMovementSystemChecks.RunAsync),
            (
                "Secure Phase 4 deterministic network emulation and overload",
                SecurePhase4NetworkEmulationChecks.RunAsync),
            (
                "Secure Phase 4 controlled-host fault injection",
                SecurePhase4AcceptanceFaultChecks.RunAsync),
            (
                "Secure Phase 4 game-handler movement integration",
                SecureRealtimeHandlerIntegrationChecks.RunAsync),
            (
                "Secure Phase 5A deterministic movement replay",
                Phase5DeterministicMovementReplayChecks.RunAsync),
            (
                "Secure Phase 5A realtime decoder fuzz",
                Phase5RealtimeDecoderFuzzChecks.RunAsync),
            (
                "Secure Phase 5A simulation loop observability",
                SimulationLoopMetricsChecks.RunAsync),
            (
                "Secure Phase 5A operational state metrics",
                OperationalStateMetricsChecks.RunAsync),
            ("ClientSession concurrent send ordering", CheckConcurrentSendOrderingAsync)
        ];

        return await ProtocolCheckRunner.RunAsync(
            checks, args, Console.Out, Console.Error);
    }
}
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Godswar.Server.Game;
using Godswar.Server.Networking;
using Godswar.Server.Packets;
using Godswar.Server.Protocol;
using Godswar.Server.State;

namespace Godswar.Server.ProtocolChecks;

internal static partial class Program
{
    private const int ConcurrentPacketCount = 512;
    private const int ConcurrentPacketLength = 37;
    private const ushort ConcurrentPacketOpcode = 0x6F6F;

    public static async Task<int> Main(string[] args)
    {
        // LOGINFIX: the older fixtures log in on the game port without a password login first. Keep them on
        // the old path; "Legacy game login handoff" below checks the handoff itself.
        if (Environment.GetEnvironmentVariable("GODSWAR_LEGACY_GAME_LOGIN_HANDOFF") is null)
        {
            Environment.SetEnvironmentVariable("GODSWAR_LEGACY_GAME_LOGIN_HANDOFF", "0");
        }
        // RELEASE: these feature switches are opt-in (=1) in the release build; the checks exercise the
        // features with them on, as their builders did. Set before any type reads them (static readonly).
        foreach (var name in new[] { "GODSWAR_PET_MERCHANT_STEED", "GODSWAR_FORGE_GEM_COMPOUND",
                     "GODSWAR_FORGE_EQUIP_COMPOUND", "GODSWAR_AMETHYST_PICK" })
        {
            if (Environment.GetEnvironmentVariable(name) is null)
            {
                Environment.SetEnvironmentVariable(name, "1");
            }
        }
        if (args.Length == 1 && args[0] == "--schema-metadata")
        {
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                migrationCount = PostgresSchemaMigrationCatalog.All.Count,
                migrationHead = PostgresSchemaMigrationCatalog.All[^1].Id
            }));
            return 0;
        }
        if (args.Length == 1 && args[0] == "--print-stats-sql")
        {
            // MONSTER-WORKBENCH: the server's own character stat SQL, to list the tables a build preview must shadow.
            Console.WriteLine(Godswar.Server.State.PostgresCharacterRuntimeItemProjectionSql.CalculatedStatsForCharacter);
            return 0;
        }
        if (args.Length == 2 && args[0] == "--dump-instance-rosters")
        {
            return InstanceRosterDumpTool.Run(args[1]);
        }
        if (args.Length is 2 or 3 && args[0] == "--monster-curve-parity")
        {
            // MONSTER-CURVES: golden parity on a real (rig) database, read-only (optional 3rd arg: per-spawn dump file).
            return await MonsterCurveParityTool.RunAsync(args[1], args.Length == 3 ? args[2] : null);
        }
        if (args.Length >= 1 && args[0] == "--forge-rolls")
        {
            // FORGE: empirical success rate per level beside the client table.
            return ForgeRollTableChecks.Run(args);
        }
        (string Name, Func<Task> Run)[] checks =
        [
            (ProtocolCheckRunnerChecks.CheckName, ProtocolCheckRunnerChecks.RunAsync),
            // ROUND3: execute the existing full Wonderland stage and passive-hazard regressions.
            (WonderlandMapChecks.CheckName, WonderlandMapChecks.RunAsync),
            (PostgresWonderlandPublicationChecks.CheckName, PostgresWonderlandPublicationChecks.RunAsync),
            (WonderlandMonsterBehaviorChecks.CheckName, WonderlandMonsterBehaviorChecks.RunAsync),
            // ROUND3: exercise real handler portal hops after every committed island clear.
            (InstanceCallerHandlerChecks.WonderlandPublicationCheckName, InstanceCallerHandlerChecks.RunWonderlandPublicationAsync),
            (NpcContentOverrideChecks.CheckName, NpcContentOverrideChecks.RunAsync),
            (MoneyBagChecks.CheckName, MoneyBagChecks.RunAsync),
            (ProgressItemChecks.CheckName, ProgressItemChecks.RunAsync),
            (GoldBoxDialChecks.CheckName, GoldBoxDialChecks.RunAsync),
            (ClassChangeChecks.CheckName, ClassChangeChecks.RunAsync),
            (EquipmentShiftChecks.CheckName, EquipmentShiftChecks.RunAsync), // B22 B27-C
            (EconomyMountChecks.CheckName, EconomyMountChecks.RunAsync), // ECONOMY r11
            (MarriageChecks.CheckName, MarriageChecks.RunAsync),
            (ArenaFeatureChecks.CheckName, ArenaFeatureChecks.RunAsync), // ARENA
            (DuelArenaPkModeChecks.CheckName, DuelArenaPkModeChecks.RunAsync), // DUEL-ARENA
            (FactionPvpChecks.CheckName, FactionPvpChecks.RunAsync), // FACTION-PVP
            (GmMallChecks.CheckName, GmMallChecks.RunAsync),
            (MallOverrideChecks.CheckName, MallOverrideChecks.RunAsync),
            (NpcBattlefieldTeleportChecks.CheckName, NpcBattlefieldTeleportChecks.RunAsync),
            (TransporterMenuPolicyChecks.CheckName, TransporterMenuPolicyChecks.RunAsync), // B22
            (TransporterHandlerChecks.MenuEditorCheckName, TransporterHandlerChecks.RunMenuEditorAsync), // B22
            (TransporterHandlerChecks.PagesCheckName, TransporterHandlerChecks.RunPagesAsync), // B22 B26-T
            (TransporterHandlerChecks.BoardNoticeCheckName, TransporterHandlerChecks.RunBoardNoticeAsync), // W20
            (TransporterHandlerChecks.NpcIdleDescriptionCheckName, TransporterHandlerChecks.RunNpcIdleDescriptionAsync), // W62
            (TransporterHandlerChecks.NpcQuestsRowCheckName, TransporterHandlerChecks.RunNpcQuestsRowAsync), // NPC-QUESTS-ROW
            (TransporterHandlerChecks.PostmanPrizeChestCheckName, TransporterHandlerChecks.RunPostmanPrizeChestAsync), // MAIL-P0
            (TransporterHandlerChecks.ParcelClerkCheckName, TransporterHandlerChecks.RunParcelClerkAsync), // MAIL-PARCEL
            (MailLetterChecks.CheckName, MailLetterChecks.RunAsync), // MAIL-PARCEL step B
            (MailLetterChecks.PostgresCheckName, MailLetterChecks.RunPostgresAsync), // MAIL-PARCEL step B
            (MailLetterChecks.AttachmentsCheckName, MailLetterChecks.RunAttachmentsPostgresAsync), // MAIL-PARCEL step C
            (TransporterHandlerChecks.LabyrinthQuestsRowCheckName, TransporterHandlerChecks.RunLabyrinthQuestsRowAsync), // O53
            (PotionUsePolicyChecks.CheckName, PotionUsePolicyChecks.RunAsync),
            (PotionReceiptChecks.CheckName, PotionReceiptChecks.RunAsync),
            (PotionHandlerChecks.CheckName, PotionHandlerChecks.RunAsync),
            (CachedVitalsProjectionChecks.CheckName, CachedVitalsProjectionChecks.RunAsync),
            (TitleGrantCapabilityChecks.CheckName, TitleGrantCapabilityChecks.RunAsync),
            (TitleFortuneChecks.CheckName, TitleFortuneChecks.RunAsync), // TITLES
            (TitleRewardChecks.CheckName, TitleRewardChecks.RunAsync), // TITLE-REWARDS W65
            (LelantineWeeklyTitleChecks.CheckName, LelantineWeeklyTitleChecks.RunAsync), // W69
            (LelantineWeeklyTitleChecks.PostgresCheckName, LelantineWeeklyTitleChecks.RunPostgresAsync), // W69
            (TitleExpiryChecks.CheckName, TitleExpiryChecks.RunAsync), // TITLE-EXPIRY
            (TitleExpiryChecks.PostgresCheckName, TitleExpiryChecks.RunPostgresAsync), // TITLE-EXPIRY
            (BuffAdminChecks.CheckName, BuffAdminChecks.RunAsync),
            (CharacterStatsAdminChecks.CheckName, CharacterStatsAdminChecks.RunAsync), // CHAR-STATS
            (CharacterStatsPreviewChecks.CheckName, CharacterStatsPreviewChecks.RunAsync), // MONSTER-WORKBENCH E2
            (InventorySortChecks.CheckName, InventorySortChecks.RunAsync),
            (RuntimeExperienceBoostChecks.CheckName, RuntimeExperienceBoostChecks.RunAsync), // ROUND3
            (PvpBasicAttackRuntimeChecks.GenericBuffCheckName, PvpBasicAttackRuntimeChecks.RunGenericBuffAsync), // ROUND3
            (PvpBasicAttackRuntimeChecks.GenericAmplificationCheckName, PvpBasicAttackRuntimeChecks.RunGenericAmplificationAsync), // ROUND3
            (PvpBasicAttackRuntimeChecks.OperatorMountCheckName, PvpBasicAttackRuntimeChecks.RunOperatorMountsAsync), // ROUND3
            (PvpBasicAttackRuntimeChecks.PeriodicCadenceCheckName, PvpBasicAttackRuntimeChecks.RunPeriodicCadenceAsync), // ROUND3
            (PvpBasicAttackRuntimeChecks.PeriodicDamageCheckName, PvpBasicAttackRuntimeChecks.RunPeriodicDamageAsync), // ROUND3
            (PvpBasicAttackRuntimeChecks.BuffInspectionCheckName, PvpBasicAttackRuntimeChecks.RunBuffInspectionAsync),
            (PvpBasicAttackRuntimeChecks.FriendlyStatusesCheckName, PvpBasicAttackRuntimeChecks.RunFriendlyStatusesAsync), // W2 friendly statuses
            (PvpBasicAttackRuntimeChecks.PvpFactionCheckName, PvpBasicAttackRuntimeChecks.RunPvpFactionAsync), // PVP-FACTION (K)
            (CharacterNameChecks.ProtocolName, CharacterNameChecks.RunProtocolAsync),
            (CharacterNameChecks.DatabaseName, CharacterNameChecks.RunDatabaseAsync),
            (CharacterNameChecks.SoftDeleteName, CharacterNameChecks.RunSoftDeleteSourceAsync), // SOFTDEL-NAMES
            (MultiCharacterChecks.Name, MultiCharacterChecks.RunAsync), // MULTICHAR
            (MultiLoginChecks.Name, MultiLoginChecks.RunAsync), // MULTILOGIN
            (InstanceReconnectSessionBindingChecks.Name, InstanceReconnectSessionBindingChecks.RunAsync), // RECONNECT
            (PostgresPetDurableCommandIntegrationChecks.PotionCheckName, PostgresPetDurableCommandIntegrationChecks.RunPotionsAsync),
            (PostgresPetDurableCommandIntegrationChecks.MoneyBagCheckName, PostgresPetDurableCommandIntegrationChecks.RunMoneyBagsAsync),
            (PetMarkSavvyChecks.CheckName, PetMarkSavvyChecks.RunAsync), // PET-MARK
            (PostgresPetDurableCommandIntegrationChecks.PetMarkCheckName, PostgresPetDurableCommandIntegrationChecks.RunPetMarkAsync), // PET-MARK
            (PostgresPetDurableCommandIntegrationChecks.PetMarkStatSpellCheckName, PostgresPetDurableCommandIntegrationChecks.RunPetMarkStatSpellAsync), // PET-MARK
            (PostgresPetDurableCommandIntegrationChecks.ProgressItemCheckName, PostgresPetDurableCommandIntegrationChecks.RunProgressItemsAsync),
            (MonsterOverrideChecks.CheckName, MonsterOverrideChecks.RunAsync),
            (MonsterDamageBandChecks.CheckName, MonsterDamageBandChecks.RunAsync), // W23
            (GmNpcDialogueChecks.CheckName, GmNpcDialogueChecks.RunAsync),
            (VillagersChecks.CheckName, VillagersChecks.RunAsync), // VILLAGERS
            (WardrobeJadeChecks.CheckName, WardrobeJadeChecks.RunAsync), // WARDROBE-JADES
            (DeerHornFashionChecks.CheckName, DeerHornFashionChecks.RunAsync), // DEER-HORN-FASHION
            (CursedLandContentChecks.CheckName, CursedLandContentChecks.RunAsync),
            (QuestActorContentChecks.CheckName, QuestActorContentChecks.RunAsync),
            .. CoreRuntimeCheckCatalog.All,
            .. WorldTravelCheckCatalog.All,
            .. LegacyInstanceCheckCatalog.All,
            (HarborAttackEntryProtocolChecks.CheckName,
                HarborAttackEntryProtocolChecks.RunAsync),
            (ChatChannelChecks.CheckName, ChatChannelChecks.RunAsync),
            ("Native local-player scene-change packet", MapSceneChangePacketChecks.RunAsync),
            ("Quest chain completion and history reset planner", QuestChainPlannerChecks.RunAsync), // ROUND-QUESTRESET
            (PostgresLegacyGameLoginHandoffStoreChecks.CheckName, PostgresLegacyGameLoginHandoffStoreChecks.RunAsync), // ROUND-SHAREDHANDOFF
            (PostgresNpcDialogueSuccessorIntegrationChecks.CheckName, PostgresNpcDialogueSuccessorIntegrationChecks.RunAsync), // ROUND-NPCSUCCESSOR
            ("Player combat and committed-progression ECS parity", PlayerCombatEcsParityChecks.RunAsync),
            ("Live reversible player-combat ECS adapter", PlayerCombatEcsLiveAdapterChecks.RunAsync),
            ("Player movement ECS projection parity", PlayerMovementEcsParityChecks.RunAsync),
            ("Live reversible player-movement ECS adapter", PlayerMovementEcsLiveAdapterChecks.RunAsync),
            ("Monster-to-player damage ECS parity", MonsterPlayerDamageEcsParityChecks.RunAsync),
            ("Live reversible monster-to-player damage ECS adapter", MonsterPlayerDamageEcsLiveAdapterChecks.RunAsync),
            ("Pet Healing talent ECS policy", PetHealingTalentEcsChecks.RunAsync),
            ("Pet Healing live adapter lifecycle", PetHealingTalentLiveAdapterChecks.RunAsync),
            ("Pet Healing combat-text and vitals protocol", PetHealingTalentProtocolChecks.RunAsync),
            .. DataArchitectureIntegrationChecks(),
            .. PetProtocolCheckCatalog.All,
            .. IntonedCombatSkillCheckCatalog.All,
            // BagConsumableUseChecks is parked with the paused bag-consumable
            // feature: its frame builder does not reproduce the captured
            // opcode-10040 cast yet, and the runtime wiring is removed, so the
            // check is not registered until that work resumes.
            ("Character camp starting location", CheckCharacterCampStartingLocationAsync),
            ("Saved character location persistence", CheckSavedCharacterLocationPersistenceAsync),
            ("Persistent monster-kill progression", CheckMonsterKillProgressionAsync),
            (ServerRatesChecks.CheckName, ServerRatesChecks.RunAsync), // RATES
            (LootRollProfileChecks.CheckName, LootRollProfileChecks.RunAsync), // ATTR
            (ChestGearAttributeChecks.CheckName, ChestGearAttributeChecks.RunAsync), // CHEST-GEAR
            (BoxTierChecks.CheckName, BoxTierChecks.RunAsync), // BOXES-TIER
            (ProfessionEventDropChecks.EventDropCheckName, ProfessionEventDropChecks.RunEventDropsAsync), // PROF q07
            (ProfessionEventDropChecks.BlueprintCheckName, ProfessionEventDropChecks.RunBlueprintsAsync), // PROF q09
            (ProfessionEventDropChecks.SigilCheckName, ProfessionEventDropChecks.RunSigilAsync), // PROF q06
            (ProfessionSliceChecks.PacketCheckName, ProfessionSliceChecks.RunPacketsAsync), // PROF slice 1
            (ProfessionSliceChecks.RulesCheckName, ProfessionSliceChecks.RunRulesAsync), // PROF slice 1
            (ProfessionSliceChecks.TimingCheckName, ProfessionSliceChecks.RunTimingAsync), // PROF slice 1 rig fix
            (GatheringSliceChecks.PacketCheckName, GatheringSliceChecks.RunPacketsAsync), // PROF slice 2
            (GatheringSliceChecks.RulesCheckName, GatheringSliceChecks.RunRulesAsync), // PROF slice 2
            (SoulStoneSourceChecks.CheckName, SoulStoneSourceChecks.RunAsync), // ROUND3 PROF soul stones
            (ProfessionSkillbookSourceChecks.CheckName, ProfessionSkillbookSourceChecks.RunAsync), // PROF skillbook source
            (KelsisContestChecks.RulesCheckName, KelsisContestChecks.RunRulesAsync), // KELSIS F-15
            (KelsisContestChecks.WiringCheckName, KelsisContestChecks.RunWiringAsync), // KELSIS F-15
            (GuildStoneChanceChecks.CheckName, GuildStoneChanceChecks.RunAsync), // GUILDSTONE
            (MagicBellSourceChecks.CheckName, MagicBellSourceChecks.RunAsync), // F-143 Magic Bell sources
            (SkillLevelExtensionChecks.CheckName, SkillLevelExtensionChecks.RunAsync), // B22 K1 skill levels 6-10
            (ClassFieldSkillChecks.CheckName, ClassFieldSkillChecks.RunAsync), // B22 B23-F class field skills
            (CorpseLootLimitChecks.CheckName, CorpseLootLimitChecks.RunAsync), // F-166 corpse loot cap
            (CorpseLootPagingChecks.CheckName, CorpseLootPagingChecks.RunAsync), // LOOT PAGING drop.corpse_pages
            (ServerNextChecks.PotionCheckName, ServerNextChecks.RunPotionsAsync), // NEXT potions
            (ServerNextChecks.ExpiryCheckName, ServerNextChecks.RunExpiryAsync), // NEXT expiry
            (ServerNextChecks.MedalCheckName, ServerNextChecks.RunMedalAsync), // NEXT b06
            (EconomyMedalChecks.CheckName, EconomyMedalChecks.RunAsync), // ECONOMY r10
            (WonderlandIslandScaleChecks.CheckName, WonderlandIslandScaleChecks.RunAsync), // WL-SLIDERS
            (PostgresWonderlandTitleChecks.CheckName, PostgresWonderlandTitleChecks.RunAsync), // S5: was never registered
            (PostgresWonderlandTitleChecks.LateJoinerCheckName, PostgresWonderlandTitleChecks.RunLateJoinerAsync), // S5 late joiner
            (InstanceCallerHandlerChecks.WonderlandLateJoinerCheckName, InstanceCallerHandlerChecks.RunWonderlandLateJoinerAsync), // S5 registry side
            (InstanceCallerHandlerChecks.BoundedSettlementRetriesCheckName, AtlantisClearGatedScope.Wrap(InstanceCallerHandlerChecks.RunBoundedSettlementRetriesAsync)), // S5b bounded retries; ATLANTIS-TIMED
            (OperatorAuthorityChecks.CheckName, OperatorAuthorityChecks.RunAsync),
            (GmPowerPolicyChecks.CheckName, GmPowerPolicyChecks.RunAsync), // W5B
            (GmTeleportCatalogChecks.CheckName, GmTeleportCatalogChecks.RunAsync), // GM-TELEPORT
            (AutoskillRuleChecks.CheckName, AutoskillRuleChecks.RunAsync), // AUTOSKILL-TALENTS
            (W6BWellAndStatusChecks.CheckName, W6BWellAndStatusChecks.RunAsync), // W6B
            (B21ServerSettingsChecks.CheckName, B21ServerSettingsChecks.RunAsync), // B21 S2
            (B22W11ShopChecks.CheckName, B22W11ShopChecks.RunAsync), // B22 W11
            (B22G2Checks.GemCheckName, B22G2Checks.RunGemsAsync), // B22 G2 rare gems
            (B22G2Checks.ClassSuitCheckName, B22G2Checks.RunClassSuitAsync), // B22 G2 Class Suit V-VII
            (B22G2Checks.MedalCheckName, B22G2Checks.RunMedalsAsync), // B22 G2 medal drops
            (B22G2Checks.SanctumCheckName, B22G2Checks.RunSanctumAsync), // B22 G2 Aether Sanctum
            (B23SanctumChecks.CheckName, B23SanctumChecks.RunAsync), // B23-S Sanctum bosses
            (DelphiThebesPortalChecks.CheckName, DelphiThebesPortalChecks.RunAsync), // DELPHI-THEBES portal rings
            (TitanIslesChecks.CheckName, TitanIslesChecks.RunAsync), // ENDGAME Isles of the Titans
            (HemlockIsleChecks.CheckName, HemlockIsleChecks.RunAsync), // HEMLOCK Hemlock Island
            (AtlantisRankScaleChecks.CheckName, AtlantisRankScaleChecks.RunAsync), // ATL-SLIDERS Atlantis rank sliders
            (MonsterCurveChecks.CheckName, MonsterCurveChecks.RunAsync), // MONSTER-CURVES hot stat curves
            (MonsterSpawnAttackFinalChecks.CheckName, MonsterSpawnAttackFinalChecks.RunAsync), // MR3 per-spawn attack final
            (MonsterRankExperienceChecks.CheckName, MonsterRankExperienceChecks.RunAsync), // MR1 rank kill EXP
            (MonsterEndgameAttackChecks.CheckName, MonsterEndgameAttackChecks.RunAsync), // MR2 end-game attack
            (SystemAlertChecks.CheckName, SystemAlertChecks.RunAsync), // IG2 system alerts
            (WorldBossRespawnChecks.CheckName, WorldBossRespawnChecks.RunAsync), // MR4 boss respawn
            (MonsterMagicAppendChecks.CheckName, MonsterMagicAppendChecks.RunAsync), // MR5 magic append
            (MonsterTemplatePercentChecks.CheckName, MonsterTemplatePercentChecks.RunAsync), // E4 template percent
            (B26W16Checks.EndgameCheckName, B26W16Checks.RunEndgameAsync), // W16 end-game master switch
            (B26W16Checks.ShopCheckName, B26W16Checks.RunShopsAsync), // W16 d125 mall purge, d126 Vigor
            (B26W16Checks.NpcCheckName, B26W16Checks.RunNpcAsync), // W16 d128 silent NPC buttons
            (B27MountDragonChecks.GearCheckName, B27MountDragonChecks.RunGearAsync), // B27 d138 mount gear upgrade
            (B27MountDragonChecks.DragonCheckName, B27MountDragonChecks.RunDragonAsync), // B27 d139 dragon pieces
            (Round2Checks.CheckName, Round2Checks.RunAsync), // ROUND2
            ("Minimum client build login gate", LegacyAuthenticationProfileChecks.RunClientBuildAsync), // ROUND3
            ("Client build number recorded and logged", LegacyAuthenticationProfileChecks.RunClientBuildRecordingAsync), // ROUND-CLIENTBUILD
            (SpyInvasionChecks.CheckName, SpyInvasionChecks.RunAsync), // SPIES
            (PartyKillShareChecks.CheckName, PartyKillShareChecks.RunAsync), // PARTY (r02)
            (EconomyMentorChecks.CheckName, EconomyMentorChecks.RunAsync), // ECONOMY mentor
            (EventBoardChecks.CheckName, EventBoardChecks.RunAsync), // EVENTSBOARD
            (ServerMessageRoutingChecks.CheckName, ServerMessageRoutingChecks.RunAsync), // CHATBOX routing
            (GateChecks.CheckName, GateChecks.RunAsync), // FINALISE2 (P1 gates)
            (PanChainChecks.CheckName, PanChainChecks.RunAsync), // PAN CHAIN
            (PanChainSpawnChecks.CheckName, PanChainSpawnChecks.RunAsync), // PAN CHAIN slice 2
            (HeraLabyrinthChecks.CheckName, HeraLabyrinthChecks.RunAsync), // HERA'S LABYRINTH (F-161)
            (EventOpeningNoticeChecks.CheckName, EventOpeningNoticeChecks.RunAsync), // W4F
            (GameLimitProfileChecks.CheckName, GameLimitProfileChecks.RunAsync), // W4F
            (LelantineFarmRoundChecks.CheckName, LelantineFarmRoundChecks.RunAsync),
            (PlayerTradeChecks.CheckName, PlayerTradeChecks.RunAsync), // TRADE
            (BagsRetailChecks.CheckName, BagsRetailChecks.RunAsync), // BAGS-RETAIL
            (ItemStackChecks.CheckName, ItemStackChecks.RunAsync), // ITEM-STACKS
            (GiftChainChecks.CheckName, GiftChainChecks.RunAsync), // GIFTCHAIN
            (BattlefieldRewardChecks.CheckName, BattlefieldRewardChecks.RunAsync), // BATTLEFIELD
            (WildPetCaptureChecks.CheckName, WildPetCaptureChecks.RunAsync), // petcapture
            (TreasureLandCaptureChecks.CheckName, TreasureLandCaptureChecks.RunAsync), // PETNET
            (
                PlayerExperienceSealingChecks.CheckName,
                PlayerExperienceSealingChecks.RunAsync),
            (
                FighterLevelSealToolChecks.CheckName,
                FighterLevelSealToolChecks.RunAsync),
            (
                FighterExperienceFixtureToolChecks.CheckName,
                FighterExperienceFixtureToolChecks.RunAsync),
            (
                LegacyFighterExperienceWireChecks.CheckName,
                LegacyFighterExperienceWireChecks.RunAsync),
            ("Donator and Battle Pass progression benefits", CheckExperienceBoostStackingAsync),
            ("Pet EXP boost settlement boundary", PetExperienceRewardBoundaryChecks.RunAsync),
            ("Online-only EXP and Talent boost duration", CheckOnlineProgressionBoostDurationAsync),
            ("World-session owned boost clock", CheckWorldSessionOwnedBoostClockAsync),
            ("Working-original login bootstrap manifest", CheckAfterLoginManifestAsync),
            ("Working-original character preview layout", CheckCharacterPreviewAsync),
            ("EnterMain character identity and saved location", CheckEnterMainCharacterIdentityAsync),
            (
                TalentProgressionPolicyChecks.CheckName,
                TalentProgressionPolicyChecks.RunAsync),
            ("Warrior talent ID-zero upgrade protocol", CheckWarriorTalentIdZeroUpgradeAsync),
            ("JSON warrior talent persistence", CheckJsonWarriorTalentPersistenceAsync),
            ("Warrior starter skill packets", CheckWarriorStarterSkillPacketsAsync),
            ("JSON provider starter skill", CheckJsonProviderStarterSkillAsync),
            ("Skill combat catalog", CheckSkillCombatCatalogAsync),
            ("Skill combat cast and cooldown timing", SkillCombatTimingCatalogChecks.RunAsync),
            (
                PriestHealingSkillCatalogChecks.CheckName,
                PriestHealingSkillCatalogChecks.RunAsync),
            ("Native mount Ride status and spawn protocol", CheckMountRideProtocolAsync),
            ("Mount and mount-gear Q20/G25 stat progression", MountEquipmentProgressionChecks.RunAsync),
            ("Immediate mount Ride dismount toggle", CheckImmediateMountRideDismountAsync),
            ("Atomic mount Ride activation commit", CheckAtomicMountRideActivationAsync),
            ("Sacred Zeal runtime-status composition", CheckSacredZealStatusCompositionAsync),
            ("Holy Ward runtime-status mitigation", CheckHolyWardStatusCompositionAsync),
            ("Priest Gaia Care and Mana Shield statuses", CheckPriestDefensiveStatusCompositionAsync),
            ("Skill cast target and impact layout", CheckSkillCastTargetAndImpactAsync),
            ("Native skill-cast interruption packet", SkillCastInterruptPacketChecks.RunAsync),
            (
                MonsterAttackPresentationChecks.CheckName,
                MonsterAttackPresentationChecks.RunAsync),
            (
                "Skill cast lifecycle cancellation races",
                BackhaulSkillHandlerChecks.RunCastingLifecycleRacesAsync),
            (
                "Skill cast authoritative interruption boundaries",
                BackhaulSkillHandlerChecks
                    .RunAuthoritativeInterruptionBoundariesAsync),
            ("Basic and monster attack packet layouts", CheckAttackPacketLayoutsAsync),
            ("Dynamic original-server time response", CheckServerTimePacketAsync),
            ("Zodiac full-sync and accumulation protocol", CheckZodiacProtocolAsync),
            ("Zodiac online-energy cadence and day policy", CheckZodiacOnlineEnergyPolicyAsync),
            ("JSON Zodiac creation persistence", CheckJsonZodiacPersistenceAsync),
            ("Zodiac level-up policy and protocol", CheckZodiacLevelUpgradeAsync),
            ("JSON Zodiac level-up persistence", CheckJsonZodiacLevelUpgradePersistenceAsync),
            ("Serialized Zodiac accrual and level-up", CheckZodiacLevelUpgradeSerializationAsync),
            ("PostgreSQL Zodiac level-up race", PostgresZodiacLevelUpgradeIntegrationChecks.RunAsync),
            ("Zodiac skill-grid activation and persistence", CheckZodiacSkillGridActivationAsync),
            ("Zodiac skill-grid upgrade and persistence", CheckZodiacSkillGridUpgradeAsync),
            (
                ZodiacDefensiveSkillProjectionChecks.CheckName,
                ZodiacDefensiveSkillProjectionChecks.RunAsync),
            ("PostgreSQL Zodiac skill-grid race", PostgresZodiacSkillGridIntegrationChecks.RunAsync),
            (ZodiacOffensiveSkillProjectionChecks.CheckName, ZodiacOffensiveSkillProjectionChecks.RunAsync),
            ("Player passive recovery protocol", CheckPlayerRecoveryProtocolAsync),
            ("PlayerWorldSpawn layout", CheckPlayerWorldSpawnAsync),
            ("PlayerWorldSpawn captured appearance", CheckPlayerWorldAppearanceAsync),
            ("PlayerWorldSpawn full quality/grade extension", CheckPlayerWorldExtendedAppearanceAsync),
            ("PlayerWorldSpawn mount overflow priority", CheckPlayerWorldMountOverflowPriorityAsync),
            ("Player auxiliary appearance packets", CheckPlayerAuxiliaryAppearanceAsync),
            ("PlayerInspectEquipment packed slots and details", CheckPlayerInspectExtendedSlotsAsync),
            ("PlayerDetail vitals and wallet layout", CheckPlayerDetailAsync),
            ("PlayerStatusUpdate layout", CheckPlayerStatusUpdateAsync),
            (GuildPanelStatusChecks.CheckName, GuildPanelStatusChecks.RunAsync),
            (GuildListProtocolChecks.CheckName, GuildListProtocolChecks.RunAsync),
            (GuildProfileTitleChecks.CheckName, GuildProfileTitleChecks.RunAsync),
            (GuildApplicationNoticeChecks.CheckName, GuildApplicationNoticeChecks.RunAsync),
            (GuildRulesChecks.CheckName, GuildRulesChecks.RunAsync), // GUILD
            ("Native status-effect sync layout", CheckPlayerStatusEffectsAsync),
            ("Post-enter UI-ready bootstrap gate", CheckPostEnterBootstrapGateAsync),
            ("Captured accepted-quest replay exclusion", CheckCapturedAcceptedQuestReplayExclusionAsync),
            ("Guarded bag-to-equipment persistence and snapshot", CheckGuardedEquipmentMoveAsync),
            ("Rejected right-click equip authoritative slot", CheckRejectedEquipRefreshSlotAsync),
            ("Genuine equipment-kind persistence guard", EquipmentKindGuardChecks.RunAsync),
            ("Holy-stone targeted authoritative-item preservation", CheckHolyStoneAuthoritativePersistencePlanAsync),
            ("Holy-stone stock-client level projection", CheckHolyStoneWireLevelProjectionAsync),
            ("Occupied ghost-slot bag move parsing", CheckOccupiedGhostSlotBagMoveParsingAsync),
            ("Confirmed bag-item deletion protocol and persistence", CheckBagItemDeletionAsync),
            ("Developer material item command", CheckDeveloperForgingMaterialCommandAsync),
            (
                DeveloperRubyCommandChecks.CheckName,
                DeveloperRubyCommandChecks.RunAsync),
            (
                DeveloperHolyBoxGrantChecks.CheckName,
                DeveloperHolyBoxGrantChecks.RunAsync),
            (
                DeveloperCostumeGrantChecks.CheckName,
                DeveloperCostumeGrantChecks.RunAsync),
            ("Developer mount catalog, command, and JSON grant", DeveloperMountCommandChecks.RunAsync),
            ("PostgreSQL developer mount grant and audit", PostgresDeveloperMountIntegrationChecks.RunAsync),
            ("PostgreSQL developer clear-bag scope and audit", PostgresKitBagClearIntegrationChecks.RunAsync),
            ("Equipment forging packet protocol", ForgeProtocolChecks.RunAsync),
            ("Equipment forging rule catalog and calculator", EquipmentForgeCatalogChecks.RunAsync),
            (ForgeCompoundChecks.CheckName, ForgeCompoundChecks.RunAsync), // FORGEGEMS
            ("Atomic equipment-forge persistence", ForgeTransactionChecks.RunAsync),
            ("PostgreSQL equipment-forge race and preservation", PostgresForgeIntegrationChecks.RunAsync),
            ("Gear-enhancement material catalog and planner", GearEnhancementStateChecks.RunAsync),
            ("Gear Mentor material, planner, and protocol", GearMentorStateChecks.RunAsync),
            ("PostgreSQL Gear Mentor race and preservation", PostgresGearMentorIntegrationChecks.RunAsync),
            (ClassSuitWireProtocolChecks.CheckName, ClassSuitWireProtocolChecks.RunAsync),
            (ClassSuitCommandContractChecks.CheckName, ClassSuitCommandContractChecks.RunAsync),
            (ClassSuitExecutionContractChecks.CheckName, ClassSuitExecutionContractChecks.RunAsync),
            ("Class Suit conversion catalog and planner", ClassSuitConversionPlannerChecks.RunAsync),
            ("Class Suit attribute catalog and planner", ClassSuitAttributePlannerChecks.RunAsync),
            (
                ElementalClassSuitAttributeChecks.CheckName,
                ElementalClassSuitAttributeChecks.RunAsync),
            (ClassSuitHandlerChecks.CheckName, ClassSuitHandlerChecks.RunAsync),
            ("Atomic gear-enhancement persistence", GearEnhancementTransactionChecks.RunAsync),
            (
                PostgresGearEnhancementIntegrationChecks.CheckName,
                PostgresGearEnhancementIntegrationChecks.RunAsync),
            (
                PostgresEquipmentForgeCommandIntegrationChecks.CheckName,
                PostgresEquipmentForgeCommandIntegrationChecks.RunAsync),
            ("Gear-enhancer initial NPC protocol", CheckGearEnhancerInitialProtocolAsync),
            ("Holy-suit design original NPC protocol", CheckHolySuitDesignProtocolAsync),
            ("Holy-suit bounded stock-client wire protocol", HolySuitWireProtocolChecks.RunAsync),
            .. CapitalCommerceCheckCatalog.All,
            .. MedusaCheckCatalog.All,
            (FactionCrierHandlerChecks.CheckName, FactionCrierHandlerChecks.RunAsync),
            (FactionCrierProjectionChecks.CheckName, FactionCrierProjectionChecks.RunAsync),
            (EventsNpcChecks.CheckName, EventsNpcChecks.RunAsync), // EVENTSNPC
            (TreasureMapDigChecks.CheckName, TreasureMapDigChecks.RunAsync), // Treasure Map digs
            (SummonsGuardiansSealerChecks.CheckName, SummonsGuardiansSealerChecks.RunAsync), // ROUND3 summons
            (SummonsNoExperienceChecks.CheckName, SummonsNoExperienceChecks.RunAsync), // ROUND3 summons F-150
            (
                CompactItemClassAttributeChecks.CheckName,
                CompactItemClassAttributeChecks.RunAsync),
            ("NPC definitions and spawn layout", CheckNpcDefinitionsAndSpawnLayoutAsync),            ("NPC multi-segment scene-key generation", NpcMultiSegmentSceneChecks.RunAsync),
            ("NPC movement-cell visibility", CheckNpcMovementCellVisibilityAsync),
            (
                LuckyGodsWishPolicyChecks.CheckName,
                LuckyGodsWishPolicyChecks.RunAsync),
            (
                ZeusGiftProtocolChecks.CheckName,
                ZeusGiftProtocolChecks.RunAsync),
            ("Monster movement-cell visibility and spawn layout", CheckMonsterMovementCellVisibilityAsync),
            ("World boss outdoor-area catalog", WorldBossCatalogChecks.RunAsync),
            (MonsterLootChannelChecks.CheckName, MonsterLootChannelChecks.RunAsync),
            (MoreStatsCommandChecks.CheckName, MoreStatsCommandChecks.RunAsync), // IG4
            ("Persisted world-boss respawn across restart", CheckPersistedWorldBossRespawnAsync),
            ("Monster ECS shadow parity", MonsterEcsParityChecks.RunAsync),
            ("Reversible monster runtime cutover", MonsterRuntimeCutoverChecks.RunAsync),
            ("Monster movement and lifecycle packet layouts", CheckMonsterMovementPacketLayoutsAsync),
            ("Monster runtime appearance patch", CheckMonsterRuntimeAppearancePatchAsync),
            ("Shared bounded monster runtime and lifecycle", CheckSharedBoundedMonsterRuntimeAsync),
            ("Warrior stun monster-control runtime", MonsterStunChecks.RunAsync),
            (SkillControlLevelExtensionChecks.CheckName, SkillControlLevelExtensionChecks.RunAsync), // SKILL-CONTROLS-L6-10
            (PvpControlCooldownChecks.CheckName, PvpControlCooldownChecks.RunAsync), // STUN-COOLDOWN
            (WonderlandCombatChecks.MonsterControlsCheckName, WonderlandCombatChecks.RunMonsterControlsAsync), // MONSTER-CONTROLS: was never registered
            (MonsterEcsParityChecks.NativeControlsCheckName, MonsterEcsParityChecks.RunNativeControlsAsync), // MONSTER-CONTROLS: was never registered
            ("Passive monster retaliation state machine", CheckMonsterRetaliationRuntimeAsync),
            ("Monster smooth leash return and full-health replacement", CheckMonsterLeashReturnAsync),
            ("Monster return/replacement socket lifecycle", CheckMonsterReturnViewerPacketOrderAsync),
            ("Monster generation reconciliation across bootstrap", CheckMonsterGenerationReconciliationAsync),
            ("Monster old-generation event packet suppression", CheckMonsterOldGenerationEventSuppressionAsync),
            ("Monster same-generation activation refresh", CheckMonsterSameGenerationActivationRefreshAsync),
            ("Monster entering-viewer damage delivery lease", CheckMonsterEnteringViewerDamageLeaseAsync),
            ("Monster health-revision inverse and gap ordering", CheckMonsterHealthRevisionOrderingAsync),
            ("Monster self-viewer inverse damage ordering", CheckMonsterSelfViewerDamageOrderingAsync),
            ("Monster area-damage AOI revision delivery", CheckMonsterAreaDamageDeliveryAsync),
            ("Monster viewer registry AOI scoping", CheckMonsterViewerRegistryAsync),
            ("Map registry world-readiness gate", CheckMapRegistryWorldReadinessAsync),
            .. PlayerWorldObjectIdChecks.All,
            (
                "Password authentication primitives",
                PasswordAuthenticationPrimitiveChecks.RunAsync),
            (
                "Bounded password KDF scheduler",
                PasswordKdfSchedulerChecks.RunAsync),
            (
                "JSON account authentication and migration",
                AccountAuthenticationJsonChecks.RunAsync),
            (
                "Registration collision plaintext authentication",
                RegistrationCollisionAuthenticationChecks.RunAsync),
            ("Secure Phase 2 bounded protocol codecs", SecureProtocolCodecChecks.RunAsync),
            ("Secure Phase 2 legacy transport parity", LegacyByteTransportChecks.RunAsync),
            ("Secure Phase 2 bounded network lifecycle", NetworkRuntimeLifecycleChecks.RunAsync),
            ("Secure Phase 2 TLS mux transport", SecureTlsTransportChecks.RunAsync),
            (
                "Secure Phase 2 single-use game ticket authority",
                SecureGameTicketStoreChecks.RunAsync),
            (
                "Secure Phase 2 authenticated grant and principal flow",
                SecureLoginTicketFlowChecks.RunAsync),
            (
                "Secure Phase 2 authentication idle transition",
                ClientSessionRuntimeChecks.RunSecureAuthenticationIdleTransitionAsync),
            (
                "Mutually exclusive raw or secure listener profile",
                ServerListenerProfileChecks.RunAsync),
            (
                "Fail-closed server runtime and storage profiles",
                ServerRuntimeProfileChecks.RunAsync),
            (
                "Local-development-only legacy authentication",
                LegacyAuthenticationProfileChecks.RunAsync),
            (
                "Controlled-host exact Npgsql validation",
                ControlledHostValidationCommandChecks.RunAsync),
            (
                "Controlled-host exact TLS certificate policy",
                ControlledHostCertificateValidationChecks.RunAsync),
            (
                "Controlled-host exact acceptance options",
                ControlledHostAcceptancePolicyChecks.RunAsync),
            (
                "Controlled-host privacy-safe evidence",
                ControlledHostPrivacyEvidenceChecks.RunAsync),
            (
                "Controlled-host same-user graceful shutdown",
                ControlledHostShutdownControlChecks.RunAsync),
            (
                "Secure Phase 3 UDP Slice 9A/9B binding foundation",
                SecureUdpFoundationChecks.RunAsync),
            (
                "Secure Phase 3 UDP bounded loopback baseline",
                SecureUdpAdmissionBaselineChecks.RunAsync),
            (
                "Secure Phase 4 realtime movement protocol",
                SecureRealtimeMovementProtocolChecks.RunAsync),
            (
                "Secure Phase 4 realtime session authority",
                SecureRealtimeSessionAuthorityChecks.RunAsync),
            (
                "Secure Phase 4 authoritative movement policy",
                AuthoritativePlayerMovementSystemChecks.RunAsync),
            (
                "Secure Phase 4 deterministic network emulation and overload",
                SecurePhase4NetworkEmulationChecks.RunAsync),
            (
                "Secure Phase 4 controlled-host fault injection",
                SecurePhase4AcceptanceFaultChecks.RunAsync),
            (
                "Secure Phase 4 game-handler movement integration",
                SecureRealtimeHandlerIntegrationChecks.RunAsync),
            (
                "Secure Phase 5A deterministic movement replay",
                Phase5DeterministicMovementReplayChecks.RunAsync),
            (
                "Secure Phase 5A realtime decoder fuzz",
                Phase5RealtimeDecoderFuzzChecks.RunAsync),
            (
                "Secure Phase 5A simulation loop observability",
                SimulationLoopMetricsChecks.RunAsync),
            (
                "Secure Phase 5A operational state metrics",
                OperationalStateMetricsChecks.RunAsync),
            ("ClientSession concurrent send ordering", CheckConcurrentSendOrderingAsync)
        ];

        return await ProtocolCheckRunner.RunAsync(
            checks, args, Console.Out, Console.Error);
    }
}
