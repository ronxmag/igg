namespace Godswar.Server.ProtocolChecks;

internal static class WorldTravelCheckCatalog
{
    // ATLANTIS-TIMED: the older Atlantis checks run with clear-gated waves (AtlantisClearGatedScope).
    public static readonly (string Name, Func<Task> Run)[] All = AtlantisClearGatedScope.WrapAtlantis(
    [
        (InstanceCallerHandlerChecks.TitleSelectionCheckName,
            InstanceCallerHandlerChecks.RunTitleSelectionAsync),
        (InstanceCallerHandlerChecks.TitleExpiryRefreshCheckName,
            InstanceCallerHandlerChecks.RunTitleExpiryRefreshAsync), // TITLE-EXPIRY
        (MedusaRewardProjectionRevisionChecks.CheckName,
            MedusaRewardProjectionRevisionChecks.RunAsync),
        (PostgresAtlantisCompletionRewardChecks.TitleSelectionCheckName,
            PostgresAtlantisCompletionRewardChecks.RunTitleSelectionAsync),
        (PostgresAtlantisCompletionRewardChecks.CheckName,
            PostgresAtlantisCompletionRewardChecks.RunAsync),
        (AtlantisCompletionRewardPolicyChecks.CheckName,
            AtlantisCompletionRewardPolicyChecks.RunAsync),
        (InstanceCallerHandlerChecks.AtlantisCompletionRewardsCheckName,
            InstanceCallerHandlerChecks.RunAtlantisCompletionRewardsAsync),
        (InstanceCallerHandlerChecks.AtlantisPointsCheckName, // ATLANTIS-POINTS (W64)
            InstanceCallerHandlerChecks.RunAtlantisPointsAsync),
        (InstanceCallerHandlerChecks.AtlantisCompletionUiCheckName,
            InstanceCallerHandlerChecks.RunAtlantisCompletionUiAsync),
        (InstanceCallerHandlerChecks.AtlantisPetCaptureCheckName,
            InstanceCallerHandlerChecks.RunAtlantisPetCaptureAsync),
        (AtlantisPetSpawnChecks.CheckName,
            AtlantisPetSpawnChecks.RunAsync),
        (TalentExperienceProgressionChecks.CheckName,
            TalentExperienceProgressionChecks.RunAsync),
        (AtlantisMonsterCombatChecks.CheckName,
            AtlantisMonsterCombatChecks.RunAsync),
        (InstanceCallerHandlerChecks.AtlantisDepartureCheckName,
            InstanceCallerHandlerChecks.RunAtlantisDepartureAsync),
        (InstanceCallerHandlerChecks.AtlantisTerminationCheckName,
            InstanceCallerHandlerChecks.RunAtlantisTerminationAsync),
        (AtlantisSpawnBalanceChecks.CheckName, AtlantisSpawnBalanceChecks.RunAsync),
        (MonsterDeathRewardCommitObserverChecks.CheckName, MonsterDeathRewardCommitObserverChecks.RunAsync),
        (AtlantisLiveWaveChecks.CheckName, AtlantisLiveWaveChecks.RunAsync),
        (InstanceCallerHandlerChecks.AtlantisRetirementCheckName,
            InstanceCallerHandlerChecks.RunAtlantisRetirementAsync),
        (AtlantisWavePlanChecks.CheckName, AtlantisWavePlanChecks.RunAsync),
        (AtlantisWaveRuntimeChecks.CheckName, AtlantisWaveRuntimeChecks.RunAsync),
        (AtlantisMonsterTemplatePolicyChecks.CheckName, AtlantisMonsterTemplatePolicyChecks.RunAsync),
        (AtlantisTimedWaveChecks.CheckName, AtlantisTimedWaveChecks.RunAsync), // ATLANTIS-TIMED
        (AtlantisEncounterPolicyChecks.CheckName, AtlantisEncounterPolicyChecks.RunAsync),
        (AtlantisRunRuntimeChecks.CheckName, AtlantisRunRuntimeChecks.RunAsync),
        (AtlantisMonsterKillScoringChecks.CheckName, AtlantisMonsterKillScoringChecks.RunAsync),
        (InstanceCallerHandlerChecks.AtlantisRunCheckName,
            InstanceCallerHandlerChecks.RunAtlantisRunAsync),
        (InstanceCallerHandlerChecks.HarborAttackCheckName,
            InstanceCallerHandlerChecks.RunHarborAttackAsync),
        (InstanceCallerHandlerChecks.ClosedInstancesCheckName,
            InstanceCallerHandlerChecks.RunClosedInstancesAsync),
        (HarborAttackContentChecks.CheckName, HarborAttackContentChecks.RunAsync),
        (HarborAttackCompletionRewardChecks.CheckName, HarborAttackCompletionRewardChecks.RunAsync), // BAY2
        (HarborAttackCompletionRewardChecks.PostgresCheckName, HarborAttackCompletionRewardChecks.RunPostgresCheckAsync), // BAY2
        (TrainingGroundChecks.CheckName, TrainingGroundChecks.RunAsync), // TRAINING
        (HerculesTrialChecks.CheckName, HerculesTrialChecks.RunAsync), // HERCULES-WAVES
        (TitanFerryChecks.CheckName, TitanFerryChecks.RunAsync), // TITAN-FERRY
        (PostgresWonderlandTitleChecks.TitanFerryCheckName, PostgresWonderlandTitleChecks.RunTitanFerryAsync), // TITAN-FERRY store
        (WarriorTrainingGroundChecks.CheckName, WarriorTrainingGroundChecks.RunAsync), // WARRIOR (F-51)
        (B21FollowupChecks.CheckName, B21FollowupChecks.RunAsync), // B21
        (WarriorTrainingScrollChecks.CheckName, WarriorTrainingScrollChecks.RunAsync), // WARRIOR scrolls (F-146 b)
        (InstanceCallerHandlerChecks.WarriorTrainingPagesCheckName,
            InstanceCallerHandlerChecks.RunWarriorTrainingPagesAsync), // WARRIOR (F-51)
        ("Authoritative hidden live-map transfer", MapLiveTransferChecks.RunAsync),
        (MapLiveTransferChecks.MutationLifetimeCheckName,
            MapLiveTransferChecks.RunMutationLifetimeAsync),
        (BackhaulSkillHandlerChecks.TransitionCommitCheckName,
            BackhaulSkillHandlerChecks.RunTransitionCommitAsync),
        (MapLiveTransferChecks.TerminalEgressCheckName,
            MapLiveTransferChecks.RunTerminalEgressAsync),
        ("Native handler map-transition readiness", MapTransitionHandlerChecks.RunAsync),
        ("Native faction backhaul skill catalog", BackhaulSkillCatalogChecks.RunAsync),
        (FactionPortalSkillPolicyChecks.CheckName, FactionPortalSkillPolicyChecks.RunAsync),
        (
            FactionPortalSkillCreationArchitectureChecks.CheckName,
            FactionPortalSkillCreationArchitectureChecks.RunAsync),
        (
            BackhaulSkillHandlerChecks.NativeSuccessCheckName,
            BackhaulSkillHandlerChecks.RunNativeSuccessAsync),
        (
            BackhaulSkillHandlerChecks.SameMapCheckName,
            BackhaulSkillHandlerChecks.RunSameMapAsync),
        (
            BackhaulSkillHandlerChecks.FactionBoundaryCheckName,
            BackhaulSkillHandlerChecks.RunFactionBoundaryAsync),
        ("Authoritative faction backhaul casting", BackhaulSkillHandlerChecks.RunAsync),
        ("Authoritative map traversal catalog", MapTraversalCatalogChecks.RunAsync),
        (TransporterProtocolChecks.CheckName, TransporterProtocolChecks.RunAsync),
        (TransporterHandlerChecks.CheckName, TransporterHandlerChecks.RunAsync),
        (
            BattlefieldTransporterProtocolChecks.CheckName,
            BattlefieldTransporterProtocolChecks.RunAsync),
        (
            DuelArenaTransporterProtocolChecks.CheckName,
            DuelArenaTransporterProtocolChecks.RunAsync),
        (
            DuelArenaSpawnStreamChecks.CheckName,
            DuelArenaSpawnStreamChecks.RunAsync),
        (
            DuelArenaCapturedProtocolChecks.CheckName,
            DuelArenaCapturedProtocolChecks.RunAsync),
        (
            DuelArenaTransporterHandlerChecks.CheckName,
            DuelArenaTransporterHandlerChecks.RunAsync),
        (
            WarehouseHandlerChecks.ArenaSupportCheckName,
            WarehouseHandlerChecks.RunArenaSupportAsync),
        (
            BattlefieldSchedulePolicyChecks.CheckName,
            BattlefieldSchedulePolicyChecks.RunAsync),
        (
            LelantineFarmProtocolChecks.CheckName,
            LelantineFarmProtocolChecks.RunAsync),
        (
            LelantineFarmShopChecks.CheckName,
            LelantineFarmShopChecks.RunAsync),
        (
            Finalise2NorthChecks.CheckName, // FINALISE2
            Finalise2NorthChecks.RunAsync),
        (
            WorldRuntimeSpawnChecks.CheckName, // ROUND3 runtime spawns
            WorldRuntimeSpawnChecks.RunAsync)
    ]);
}
namespace Godswar.Server.ProtocolChecks;

internal static class WorldTravelCheckCatalog
{
    // ATLANTIS-TIMED: the older Atlantis checks run with clear-gated waves (AtlantisClearGatedScope).
    public static readonly (string Name, Func<Task> Run)[] All = AtlantisClearGatedScope.WrapAtlantis(
    [
        (InstanceCallerHandlerChecks.TitleSelectionCheckName,
            InstanceCallerHandlerChecks.RunTitleSelectionAsync),
        (InstanceCallerHandlerChecks.TitleExpiryRefreshCheckName,
            InstanceCallerHandlerChecks.RunTitleExpiryRefreshAsync), // TITLE-EXPIRY
        (MedusaRewardProjectionRevisionChecks.CheckName,
            MedusaRewardProjectionRevisionChecks.RunAsync),
        (PostgresAtlantisCompletionRewardChecks.TitleSelectionCheckName,
            PostgresAtlantisCompletionRewardChecks.RunTitleSelectionAsync),
        (PostgresAtlantisCompletionRewardChecks.CheckName,
            PostgresAtlantisCompletionRewardChecks.RunAsync),
        (AtlantisCompletionRewardPolicyChecks.CheckName,
            AtlantisCompletionRewardPolicyChecks.RunAsync),
        (InstanceCallerHandlerChecks.AtlantisCompletionRewardsCheckName,
            InstanceCallerHandlerChecks.RunAtlantisCompletionRewardsAsync),
        (InstanceCallerHandlerChecks.AtlantisPointsCheckName, // ATLANTIS-POINTS (W64)
            InstanceCallerHandlerChecks.RunAtlantisPointsAsync),
        (InstanceCallerHandlerChecks.AtlantisCompletionUiCheckName,
            InstanceCallerHandlerChecks.RunAtlantisCompletionUiAsync),
        (InstanceCallerHandlerChecks.AtlantisPetCaptureCheckName,
            InstanceCallerHandlerChecks.RunAtlantisPetCaptureAsync),
        (AtlantisPetSpawnChecks.CheckName,
            AtlantisPetSpawnChecks.RunAsync),
        (TalentExperienceProgressionChecks.CheckName,
            TalentExperienceProgressionChecks.RunAsync),
        (AtlantisMonsterCombatChecks.CheckName,
            AtlantisMonsterCombatChecks.RunAsync),
        (InstanceCallerHandlerChecks.AtlantisDepartureCheckName,
            InstanceCallerHandlerChecks.RunAtlantisDepartureAsync),
        (InstanceCallerHandlerChecks.AtlantisTerminationCheckName,
            InstanceCallerHandlerChecks.RunAtlantisTerminationAsync),
        (AtlantisSpawnBalanceChecks.CheckName, AtlantisSpawnBalanceChecks.RunAsync),
        (MonsterDeathRewardCommitObserverChecks.CheckName, MonsterDeathRewardCommitObserverChecks.RunAsync),
        (AtlantisLiveWaveChecks.CheckName, AtlantisLiveWaveChecks.RunAsync),
        (InstanceCallerHandlerChecks.AtlantisRetirementCheckName,
            InstanceCallerHandlerChecks.RunAtlantisRetirementAsync),
        (AtlantisWavePlanChecks.CheckName, AtlantisWavePlanChecks.RunAsync),
        (AtlantisWaveRuntimeChecks.CheckName, AtlantisWaveRuntimeChecks.RunAsync),
        (AtlantisMonsterTemplatePolicyChecks.CheckName, AtlantisMonsterTemplatePolicyChecks.RunAsync),
        (AtlantisTimedWaveChecks.CheckName, AtlantisTimedWaveChecks.RunAsync), // ATLANTIS-TIMED
        (AtlantisEncounterPolicyChecks.CheckName, AtlantisEncounterPolicyChecks.RunAsync),
        (AtlantisRunRuntimeChecks.CheckName, AtlantisRunRuntimeChecks.RunAsync),
        (AtlantisMonsterKillScoringChecks.CheckName, AtlantisMonsterKillScoringChecks.RunAsync),
        (InstanceCallerHandlerChecks.AtlantisRunCheckName,
            InstanceCallerHandlerChecks.RunAtlantisRunAsync),
        (InstanceCallerHandlerChecks.HarborAttackCheckName,
            InstanceCallerHandlerChecks.RunHarborAttackAsync),
        (InstanceCallerHandlerChecks.ClosedInstancesCheckName,
            InstanceCallerHandlerChecks.RunClosedInstancesAsync),
        (HarborAttackContentChecks.CheckName, HarborAttackContentChecks.RunAsync),
        (HarborAttackCompletionRewardChecks.CheckName, HarborAttackCompletionRewardChecks.RunAsync), // BAY2
        (HarborAttackCompletionRewardChecks.PostgresCheckName, HarborAttackCompletionRewardChecks.RunPostgresCheckAsync), // BAY2
        (TrainingGroundChecks.CheckName, TrainingGroundChecks.RunAsync), // TRAINING
        (HerculesTrialChecks.CheckName, HerculesTrialChecks.RunAsync), // HERCULES-WAVES
        (TitanFerryChecks.CheckName, TitanFerryChecks.RunAsync), // TITAN-FERRY
        (PostgresWonderlandTitleChecks.TitanFerryCheckName, PostgresWonderlandTitleChecks.RunTitanFerryAsync), // TITAN-FERRY store
        (WarriorTrainingGroundChecks.CheckName, WarriorTrainingGroundChecks.RunAsync), // WARRIOR (F-51)
        (B21FollowupChecks.CheckName, B21FollowupChecks.RunAsync), // B21
        (WarriorTrainingScrollChecks.CheckName, WarriorTrainingScrollChecks.RunAsync), // WARRIOR scrolls (F-146 b)
        (InstanceCallerHandlerChecks.WarriorTrainingPagesCheckName,
            InstanceCallerHandlerChecks.RunWarriorTrainingPagesAsync), // WARRIOR (F-51)
        ("Authoritative hidden live-map transfer", MapLiveTransferChecks.RunAsync),
        (MapLiveTransferChecks.MutationLifetimeCheckName,
            MapLiveTransferChecks.RunMutationLifetimeAsync),
        (BackhaulSkillHandlerChecks.TransitionCommitCheckName,
            BackhaulSkillHandlerChecks.RunTransitionCommitAsync),
        (MapLiveTransferChecks.TerminalEgressCheckName,
            MapLiveTransferChecks.RunTerminalEgressAsync),
        ("Native handler map-transition readiness", MapTransitionHandlerChecks.RunAsync),
        ("Native faction backhaul skill catalog", BackhaulSkillCatalogChecks.RunAsync),
        (FactionPortalSkillPolicyChecks.CheckName, FactionPortalSkillPolicyChecks.RunAsync),
        (
            FactionPortalSkillCreationArchitectureChecks.CheckName,
            FactionPortalSkillCreationArchitectureChecks.RunAsync),
        (
            BackhaulSkillHandlerChecks.NativeSuccessCheckName,
            BackhaulSkillHandlerChecks.RunNativeSuccessAsync),
        (
            BackhaulSkillHandlerChecks.SameMapCheckName,
            BackhaulSkillHandlerChecks.RunSameMapAsync),
        (
            BackhaulSkillHandlerChecks.FactionBoundaryCheckName,
            BackhaulSkillHandlerChecks.RunFactionBoundaryAsync),
        ("Authoritative faction backhaul casting", BackhaulSkillHandlerChecks.RunAsync),
        ("Authoritative map traversal catalog", MapTraversalCatalogChecks.RunAsync),
        (TransporterProtocolChecks.CheckName, TransporterProtocolChecks.RunAsync),
        (TransporterHandlerChecks.CheckName, TransporterHandlerChecks.RunAsync),
        (
            BattlefieldTransporterProtocolChecks.CheckName,
            BattlefieldTransporterProtocolChecks.RunAsync),
        (
            DuelArenaTransporterProtocolChecks.CheckName,
            DuelArenaTransporterProtocolChecks.RunAsync),
        (
            DuelArenaSpawnStreamChecks.CheckName,
            DuelArenaSpawnStreamChecks.RunAsync),
        (
            DuelArenaCapturedProtocolChecks.CheckName,
            DuelArenaCapturedProtocolChecks.RunAsync),
        (
            DuelArenaTransporterHandlerChecks.CheckName,
            DuelArenaTransporterHandlerChecks.RunAsync),
        (
            WarehouseHandlerChecks.ArenaSupportCheckName,
            WarehouseHandlerChecks.RunArenaSupportAsync),
        (
            BattlefieldSchedulePolicyChecks.CheckName,
            BattlefieldSchedulePolicyChecks.RunAsync),
        (
            LelantineFarmProtocolChecks.CheckName,
            LelantineFarmProtocolChecks.RunAsync),
        (
            LelantineFarmShopChecks.CheckName,
            LelantineFarmShopChecks.RunAsync),
        (
            Finalise2NorthChecks.CheckName, // FINALISE2
            Finalise2NorthChecks.RunAsync),
        (
            WorldRuntimeSpawnChecks.CheckName, // ROUND3 runtime spawns
            WorldRuntimeSpawnChecks.RunAsync)
    ]);
}
