using Godswar.Server.Application.Rates;
using Godswar.Server.Application.WorldInstances;
using Godswar.Server.Domain.World.Content;
using Godswar.Server.Game;

namespace Godswar.Server.ProtocolChecks;

/// <summary>
/// HERCULES-WAVES (the admin 2026-11-26; W52 27 Nov: waves follow the clear, 2 by default): Trials of Hercules waves (hot rates, pinned per run), wave sources and points, the Main City Transporter (map 210 only, switch, id, position override)
/// and the runtime-spawn table flag (default off for every other caller).
/// </summary>
internal static class HerculesTrialChecks
{
    public const string CheckName =
        "Trials of Hercules: two waves 2 min after the clear, level-matched sources, Main City Transporter";

    public static Task RunAsync()
    {
        CheckWavePlan();
        CheckWaveSources();
        CheckTransporter();
        CheckRuntimeSpawnFlag();
        return Task.CompletedTask;
    }

    private static ServerRatesSnapshot Rates(decimal delay, decimal count, decimal transporter = 1m)
    {
        var values = ServerRates.Current.Values.ToDictionary(static p => p.Key, static p => p.Value, StringComparer.Ordinal);
        values[ServerRateKeys.HerculesWaveDelaySeconds] = delay;
        values[ServerRateKeys.HerculesWaveCount] = count;
        values[ServerRateKeys.HerculesReturnTransporter] = transporter;
        return ServerRatesSnapshot.Create(values, ServerRates.Current.Revision + 1, DateTimeOffset.UtcNow, "hercules-check", "test");
    }

    private static void CheckWavePlan()
    {
        var defaults = ServerRateCatalog.Definitions.Where(static d => d.Key.StartsWith("instance.hercules_", StringComparison.Ordinal))
            .ToDictionary(static d => d.Key, static d => d.DefaultValue);
        Check.True(defaults.Count == 3 &&
            defaults[ServerRateKeys.HerculesWaveDelaySeconds] == 120m &&
            defaults[ServerRateKeys.HerculesWaveCount] == 2m &&
            defaults[ServerRateKeys.HerculesReturnTransporter] == 1m,
            "W52: three hot rates (delay 120 s, count 2, transporter on); the three timed wave rates are retired");
        Check.True(!ServerRateCatalog.TryGet("instance.hercules_wave_1_seconds", out _) &&
            !ServerRateCatalog.TryGet("instance.hercules_wave_2_seconds", out _) &&
            !ServerRateCatalog.TryGet("instance.hercules_wave_3_seconds", out _),
            "W52: instance.hercules_wave_{1,2,3}_seconds are no longer in the catalog");

        var plan = HerculesTrialPolicy.Plan(Rates(120m, 2m));
        Check.True(plan.Waves.Count == 2 && plan.Waves[0].Number == 1 && plan.Waves[1].Number == 2 &&
            plan.Delay == TimeSpan.FromMinutes(2),
            "default plan: waves 1 and 2 only, 2 minutes apart (after the clear, then after wave 1)");
        Check.Equal(0, HerculesTrialPolicy.Plan(Rates(120m, 0m)).Waves.Count, "count 0 = no waves");
        var three = HerculesTrialPolicy.Plan(Rates(45m, 3m));
        Check.True(three.Waves.Count == 3 && three.Delay == TimeSpan.FromSeconds(45), "count 3 adds wave 3; the delay is whole seconds");
        Check.Equal(3, HerculesTrialPolicy.Plan(Rates(120m, 9m)).Waves.Count, "a count above the definitions is capped at 3");
        Check.Equal(0, HerculesTrialPolicy.Plan(Rates(120m, -1m)).Waves.Count, "a negative count is no waves");

        Check.True(HerculesTrialPolicy.WaveNote(3, 3, 7).Length <= 63, "wave note fits one 63-byte note field");
        Check.True(HerculesTrialPolicy.NextWaveNote(1, 3, 900, cleared: true).Length <= 63 &&
            HerculesTrialPolicy.NextWaveNote(2, 3, 900, cleared: false).Length <= 63 &&
            HerculesTrialPolicy.TransporterNotDoneNote.Length <= 63 && HerculesTrialPolicy.TransporterMissWavesNote.Length <= 63,
            "the cleared / next-wave line and the transporter lines fit one 63-byte note field");
        // W52 (lead 27 Nov): after the clear the transporter sends a member home at once (he misses the waves).
        var registrySource = File.ReadAllText(Path.Combine(FindServerRoot(), "src", "Godswar.Server", "Game", "GameSessionRegistry.HerculesWaves.cs"));
        var handlerSource = File.ReadAllText(Path.Combine(FindServerRoot(), "src", "Godswar.Server", "Game", "GameClientHandler.HerculesTransporter.cs"));
        Check.True(registrySource.Contains("TryResolveHerculesHeldLeave", StringComparison.Ordinal) &&
                   handlerSource.Contains("TryResolveHerculesHeldLeave(_session", StringComparison.Ordinal),
            "W52: the transporter takes a member of a cleared run home while the bonus waves are pending");
    }

    private static void CheckWaveSources()
    {
        var all = HerculesTrialPolicy.Waves.SelectMany(static w => w.SourceObjectIds).ToArray();
        Check.True(all.Length == HerculesTrialPolicy.MaximumWaveMonsters &&
            all.Length <= WorldRuntimeSpawnOverlay.MaximumPerMap &&
            all.Distinct().Count() == all.Length &&
            all.All(static id => id is >= 46_001 and <= 46_075),
            "20 distinct wave sources, all from the generated map-210 layout, within the overlay's per-map limit");

        // The layout's own template keys for the sources (training-layout.json), to price the waves.
        var layout = new Dictionary<uint, string>();
        foreach (var id in HerculesTrialPolicy.Waves[0].SourceObjectIds) layout[id] = "A_normal_spider_006";
        foreach (var id in HerculesTrialPolicy.Waves[1].SourceObjectIds) layout[id] = id == 46072 ? "A_elite_scorpion_008" : "A_normal_scorpion_009";
        foreach (var id in HerculesTrialPolicy.Waves[2].SourceObjectIds)
            layout[id] = id is 46074 ? "A_elite_ScorpionNdi_001" : id is 46075 ? "A_elite_spider_006" : "B_normalB_spider_004";
        var points = HerculesTrialPolicy.Waves.Select(w => HerculesTrialPolicy.Points(w, layout)).ToArray();
        Check.True(points.SequenceEqual([6, 16, 25]) && points.Sum() == 47, "waves are worth 6 / 16 / 25 points (47)");
        Check.Equal(0, HerculesTrialPolicy.Points(HerculesTrialPolicy.Waves[0], new Dictionary<uint, string>()),
            "a source missing from the loaded layout is worth nothing");
        // Waves are a bonus: a wave kill scores, but the one-clear target is the layout alone, so completion and the
        // reward tier are what they were without waves (156 points clear -> "completed").
        var layoutOnly = TrainingGroundPolicy.Heracles.WithFullClearTarget(156);
        Check.True(layoutOnly.TargetScore == 156 &&
            layoutOnly.Reward(156, TimeSpan.FromMinutes(10)).Tier == "completed-fast" &&
            layoutOnly.Reward(156, TimeSpan.FromMinutes(25)).Tier == "completed" &&
            layoutOnly.Reward(156 + 47, TimeSpan.FromMinutes(25)).Tier == "completed",
            "target stays one layout clear (156); extra wave points never change the tier");
        var progress = new TrainingGroundRunProgress(layoutOnly);
        var at = DateTimeOffset.UnixEpoch;
        for (uint id = 1; id <= 155; id++) progress.Record(id, 1, "A_normal_spider_006", at);
        var waveKills = Enumerable.Range(0, 20).Select(k => progress.Record(48_000u + (uint)k, 1, "A_elite_spider_006", at, bonus: true)).ToArray();
        Check.True(waveKills.All(static o => o == TrainingGroundKillOutcome.Scored) && progress.CompletedAt is null &&
            progress.Score == 155 && progress.BonusScore == 200,
            "wave kills are bonus points: shown, but 200 of them never complete a run 1 short of the layout clear");
        Check.True(progress.Record(48_000, 1, "A_elite_spider_006", at, bonus: true) == TrainingGroundKillOutcome.Ignored,
            "a wave kill counts once");
        Check.True(progress.Record(156, 1, "A_normal_spider_006", at) == TrainingGroundKillOutcome.Completed &&
            progress.Record(157, 1, "A_normal_spider_006", at) == TrainingGroundKillOutcome.Ignored,
            "the last layout monster completes the run; no layout kill scores after it");
        var bonusBefore = progress.BonusScore;
        Check.True(progress.Record(48_100, 1, "A_normal_spider_006", at, bonus: true) == TrainingGroundKillOutcome.Scored &&
            progress.BonusScore == bonusBefore + 1 && progress.Score == 156,
            "W52: a wave kill after the clear still scores as a bonus (the waves come after the clear) and never changes the score");
        Check.True(layoutOnly.Reward(progress.Score, TimeSpan.FromMinutes(10)).Tier == "completed-fast",
            "the reward uses the layout score, unchanged by waves");
    }

    private static void CheckTransporter()
    {
        var previous = ServerRates.Current;
        try
        {
            ServerRates.Install(Rates(120m, 2m, transporter: 1m));
            var on = HerculesTrialPolicy.AddNpcs(210, []);
            Check.True(on.Count == 1 && HerculesTrialPolicy.IsTransporter(on[0]) &&
                on[0].NpcKey == "Execrativelys_017" && on[0].TemplateKey == "Execrativelys_017_Aga1" &&
                on[0].ObjectId == 7951 && on[0].InteractionId == 7951,
                "switch on: map 210 gets the Main City Transporter (7951)");
            Check.True(HerculesTrialPolicy.AddNpcs(1, []).Count == 0 && HerculesTrialPolicy.AddNpcs(201, []).Count == 0,
                "no transporter on any other map (Warriors' grounds included)");
            var clash = new NpcSpawnDefinition(210, "Heracles", "Other", "Other_1", 7951, 0f, 0f, 9999, 0x111u, 0f, [], []);
            Check.True(HerculesTrialPolicy.AddNpcs(210, [clash]).Count == 1, "an id already taken is never duplicated");
            var stray = on[0] with { MapId = 29 };
            Check.True(!HerculesTrialPolicy.IsTransporter(stray), "the same key elsewhere is not the transporter");

            ServerRates.Install(Rates(120m, 2m, transporter: 0m));
            Check.True(HerculesTrialPolicy.AddNpcs(210, []).Count == 0, "switch off: no transporter");
        }
        finally
        {
            ServerRates.Install(previous);
        }

        Check.True(HerculesTrialPolicy.ResolveTransporterPosition(null) == (186.5f, -190.5f) &&
            HerculesTrialPolicy.ResolveTransporterPosition("131,-130") == (131f, -130f) &&
            HerculesTrialPolicy.ResolveTransporterPosition("999,0") == (186.5f, -190.5f) &&
            HerculesTrialPolicy.ResolveTransporterPosition("junk") == (186.5f, -190.5f),
            "transporter beside the bottom portal; only a valid rig override moves it");
        Check.Equal(97, HerculesTrialPolicy.TransporterFunction, "the client's back-to-main-city window");
        Check.True(HerculesTrialPolicy.TransporterNotDoneNote.Length <= 63 && HerculesTrialPolicy.TransporterNoRunNote.Length <= 63,
            "refusal notes fit one 63-byte note field");
    }

    private static void CheckRuntimeSpawnFlag()
    {
        var plain = new WorldRuntimeSpawnSpec(1, true, TimeSpan.FromMinutes(1), [], "item:1");
        var wave = new WorldRuntimeSpawnSpec(0, false, TimeSpan.FromMinutes(1), [], HerculesTrialPolicy.WaveSource + ":1",
            OwnerLimit: 20, RollTemplateTable: true);
        Check.True(!plain.RollTemplateTable && wave.RollTemplateTable && wave.PaysKillExperience &&
            WorldRuntimeSpawnOverlay.OwnerLimitOf(wave) == 20,
            "other runtime spawns keep their own drops; waves roll the template table and pay kill EXP");
    }

    private static string FindServerRoot()
    {
        for (var candidate = new DirectoryInfo(AppContext.BaseDirectory); candidate is not null; candidate = candidate.Parent)
        {
            if (Directory.Exists(Path.Combine(candidate.FullName, "src", "Godswar.Server", "Game"))) return candidate.FullName;
        }
        throw new DirectoryNotFoundException("server root");
    }
}
