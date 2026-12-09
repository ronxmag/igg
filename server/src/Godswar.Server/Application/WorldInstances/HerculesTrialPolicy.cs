using System.Globalization;
using Godswar.Server.Application.Rates;
using Godswar.Server.Domain.World.Content;

namespace Godswar.Server.Application.WorldInstances;

/// <summary>
/// HERCULES-WAVES (the admin 2026-11-26): "should we make this map release waves of mobs at 5 mins, 10 mins, 20 mins?"
/// and "a transporter at the bottom ... lead back to main city once done". Trials of Hercules (map 210) only; the
/// four Warriors' Training Grounds share the run code and are untouched.
/// </summary>
/// <remarks>
/// <para>
/// Waves (GENERATED content): each wave is a copy of part of the trial's own generated layout
/// (<c>Development/build/training/content/training-layout.json</c>, object ids 46001-46075): the same template,
/// level, HP and position as the source monster, a fresh runtime object id, released while the run is active. So a
/// wave is level-matched to the ground by construction (the trial band is 75-90) and stands only on cells the layout
/// generator proved walkable and reachable. Wave 1 copies group n07 (Lv79-80, 6 normals), wave 2 group n09 (Lv83-84,
/// 6 normals) plus the Lv86 elite 46072, wave 3 five of group n11 (Lv87-88) plus the Lv89/90 elites 46074 and 46075
/// next to the bottom portal. 20 monsters in all, the runtime-spawn overlay's per-map limit.
/// </para>
/// <para>
/// Waves are a BONUS (coordinator 2026-11-26): wave kills pay their EXP and roll their loot, and their points
/// (normal 1, elite 10; 47 for all three) are added to the score the run and end panels show, but they never count
/// toward the points to clear, the completion or the reward tier (TrainingGroundRunProgress.BonusScore). With <c>instance.training_one_clear</c> on (live) the target stays one full clear of the layout (156), so
/// clearing the original monsters still pays "completed" and the fast-clear tier is unchanged (W52: the reward is
/// written at the clear, before any wave). In both modes wave points are display-only bonus points.
/// </para>
/// <para>
/// W52 (the admin 26 Nov: "waves appear 2 minutes after clearing the monsters, should only occur twice"): the waves follow
/// the clear. Hot rates <c>instance.hercules_wave_delay_seconds</c> (120) and <c>instance.hercules_wave_count</c> (2,
/// 0 = off) are read once when a run is admitted. The reward is decided and written at the clear; the run then stays
/// open, and only its end panel and the trip home wait, until the last wave is dead, the leader ends it, or the time
/// limit passes. A wave that would arrive at or after the limit never comes.
/// </para>
/// </remarks>
internal static class HerculesTrialPolicy
{
    public const byte MapId = TrainingGroundPolicy.MapId;

    /// <summary>Runtime-spawn source family; kills pay EXP (not one of the no-reward families).</summary>
    public const string WaveSource = "hercules-wave";

    /// <summary>The overlay's per-map limit; the three waves together never exceed it.</summary>
    public const int MaximumWaveMonsters = 20;

    /// <summary>GENERATED wave sources (object ids of the 46001-46075 layout), in release order.</summary>
    public static IReadOnlyList<HerculesWaveDefinition> Waves { get; } =
    [
        new(1, [46037, 46038, 46039, 46040, 46041, 46042]),
        new(2, [46049, 46050, 46051, 46052, 46053, 46054, 46072]),
        new(3, [46061, 46062, 46063, 46064, 46065, 46074, 46075])
    ];

    /// <summary>The most waves the count rate may ask for (the definitions above).</summary>
    public static int MaximumWaveCount => Waves.Count;

    /// <summary>
    /// W52: the waves one run will get: the first <c>instance.hercules_wave_count</c> definitions (0 = none) and the delay
    /// (<c>instance.hercules_wave_delay_seconds</c>). Read once, at admission, so a mid-run rate change never moves or
    /// adds a wave. The times are relative: wave 1 comes the delay after the original monsters are all dead, wave n + 1
    /// the delay after wave n is all dead.
    /// </summary>
    public static HerculesWavePlan Plan(ServerRatesSnapshot rates)
    {
        ArgumentNullException.ThrowIfNull(rates);
        var count = (int)Math.Clamp(rates.Absolute(ServerRateKeys.HerculesWaveCount), 0m, MaximumWaveCount);
        var delay = TimeSpan.FromSeconds((double)Math.Max(0m, rates.Absolute(ServerRateKeys.HerculesWaveDelaySeconds)));
        return new(Waves.Take(count).ToArray(), delay);
    }

    /// <summary>The points a wave is worth on Heracles (normal 1, elite 10), from the source monsters' templates.</summary>
    public static int Points(HerculesWaveDefinition wave, IReadOnlyDictionary<uint, string> templateBySourceId)
    {
        ArgumentNullException.ThrowIfNull(wave);
        ArgumentNullException.ThrowIfNull(templateBySourceId);
        return wave.SourceObjectIds.Sum(id =>
            templateBySourceId.TryGetValue(id, out var key) ? TrainingGroundPolicy.ScoreFor(key) : 0);
    }

    /// <summary>The chat line every member gets when a wave arrives (one 63-byte note field).</summary>
    public static string WaveNote(int number, int total, int monsters) =>
        string.Create(CultureInfo.InvariantCulture,
            $"Wave {number} of {total}: {monsters} more monsters have arrived!");

    /// <summary>W52: the line when the original monsters are all dead (or a wave is) and the next wave is coming.</summary>
    public static string NextWaveNote(int nextNumber, int total, int seconds, bool cleared) =>
        string.Create(CultureInfo.InvariantCulture,
            $"{(cleared ? "Trial cleared!" : "Wave beaten!")} Bonus wave {nextNumber} of {total} in {seconds} s.");

    // ---- Main City Transporter (the portal at the bottom of the trial) ----

    /// <summary>The client's own "Main City Transporter" (NpcName.dat; never placed by the stock content, and no
    /// server handler uses the key elsewhere). Model: its own <c>_Aga1</c> appearance template.</summary>
    public const string TransporterNpcKey = "Execrativelys_017";

    public const string TransporterTemplateKey = "Execrativelys_017_Aga1";

    public const string TransporterSceneKey = "Heracles";

    /// <summary>Unused NPC id (code-defined actors use 7801-7999; Pan 7801+, Treasure Land 7821+, Romance 7901+).</summary>
    public const uint TransporterObjectId = 7_951;

    /// <summary>NPC_FLAG_SYS_HOME (97): the client's "back to the main city" window, as the Cursed Land, Pan's
    /// Labyrinth and Treasure Land home transporters use it.</summary>
    public const int TransporterFunction = CursedLandTransportProtocol.HomeTeleportFunction;

    public const float TransporterInteractionRadius = 12f;

    private const uint TransporterAppearance = 0x111u;

    /// <summary>
    /// GENERATED: beside the map's own portal model (<c>Map/Heracles.hmp</c> object obj000504,
    /// <c>scene_transport_01</c>, at 189.06, -193.04; the bottom of the walkable tail), on a cell with a 2.5-unit
    /// clear margin of the client block plane. TEST-ONLY: the rig may move it with
    /// GODSWAR_RIG_HERCULES_TRANSPORTER_XZ="x,z" (the headless client cannot walk that far); unset (live) it is here.
    /// </summary>
    public static (float X, float Z) TransporterPosition { get; } =
        ResolveTransporterPosition(Environment.GetEnvironmentVariable("GODSWAR_RIG_HERCULES_TRANSPORTER_XZ"));

    internal static (float X, float Z) ResolveTransporterPosition(string? rig)
    {
        var parts = rig?.Split(',', StringSplitOptions.TrimEntries);
        if (parts is { Length: 2 } &&
            float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x) &&
            float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var z) &&
            x is >= -256f and < 256f && z is > -256f and <= 256f)
        {
            return (x, z);
        }
        return (186.5f, -190.5f);
    }

    public static bool IsTransporterEnabled =>
        ServerRates.Current.Absolute(ServerRateKeys.HerculesReturnTransporter) == 1m;

    /// <summary>Refusal before the run is over (personal note, at most 63 bytes).</summary>
    public const string TransporterNotDoneNote = "The trial is not over yet. Clear it or end it first.";

    /// <summary>W52: the line when a member leaves through the transporter after the clear, while bonus waves are still to come.</summary>
    public const string TransporterMissWavesNote = "You leave now and miss the bonus waves.";

    /// <summary>Refusal when the player is not in a run of this map (stray roster, GM visit).</summary>
    public const string TransporterNoRunNote = "There is no trial run here to leave.";

    public static bool IsTransporter(NpcSpawnDefinition npc) =>
        npc is not null && npc.MapId == MapId &&
        string.Equals(npc.NpcKey, TransporterNpcKey, StringComparison.Ordinal) &&
        npc.ObjectId == TransporterObjectId;

    public static NpcSpawnDefinition Transporter()
    {
        var (x, z) = TransporterPosition;
        return new(MapId, TransporterSceneKey, TransporterNpcKey, TransporterTemplateKey, TransporterObjectId,
            x, z, TransporterObjectId, TransporterAppearance, 0f, [], []);
    }

    /// <summary>Adds the transporter to a map-210 roster while the switch is on; otherwise returns it unchanged.</summary>
    public static IReadOnlyList<NpcSpawnDefinition> AddNpcs(int mapId, IReadOnlyList<NpcSpawnDefinition> existing)
    {
        ArgumentNullException.ThrowIfNull(existing);
        if (mapId != MapId || !IsTransporterEnabled)
        {
            return existing;
        }
        var transporter = Transporter();
        if (existing.Any(npc => npc.ObjectId == transporter.ObjectId ||
                npc.InteractionId == transporter.InteractionId))
        {
            return existing; // published or injected content already owns the id: never collide, just skip
        }
        return [.. existing, transporter];
    }
}

/// <summary>HERCULES-WAVES: one wave and the layout monsters it copies.</summary>
internal sealed record HerculesWaveDefinition(int Number, IReadOnlyList<uint> SourceObjectIds);

/// <summary>W52: one run's waves (in order) and the delay before each (after the clear, then after the previous wave).</summary>
internal sealed record HerculesWavePlan(IReadOnlyList<HerculesWaveDefinition> Waves, TimeSpan Delay)
{
    public static HerculesWavePlan None { get; } = new([], TimeSpan.Zero);
}
