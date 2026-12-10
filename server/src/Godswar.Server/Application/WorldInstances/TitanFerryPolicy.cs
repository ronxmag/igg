using System.Globalization;
using Godswar.Server.Application.Rates;
using Godswar.Server.Domain.World.Content;

namespace Godswar.Server.Application.WorldInstances;

/// <summary>
/// TITAN-FERRY (the admin 27 Nov, proposal ei3 option A): "Allow a paid transporter to go to island progression like
/// Wonderland." A Titan Ferryman stands at the Isle 1 landing (where a run starts and where a revive returns). For a
/// price he takes a player back to the FURTHEST isle the party has reached this run, the way the Wonderland
/// Blackmarket does (GameClientHandler.WonderlandBlackmarket.cs). The seal rule is kept: he never goes to Isle 9
/// before the three Titan lords are dead, and never past an isle a member has reached on foot.
/// </summary>
/// <remarks>
/// <para>The three buttons are the Ferryman's own client functions 121 / 122 / 123 (plain, full HP, full HP and MP).
/// Their button text is SYS_NPC_121-123 in the client's Localization/en_us/Text/NPCDescription.dat (a client file,
/// Development/titan-ferry-2026-11-27/client/). The Blackmarket's 59 / 62 / 63 are not reused because their text carries
/// the Wonderland prices. The labels carry no price: the hot rates change, so the real prices are sent as one centred
/// line when the dialog opens.</para>
/// <para>Prices are hot rates; a switch turns the Ferryman off (he is then not placed on the map).</para>
/// </remarks>
internal static class TitanFerryPolicy
{
    public const string SwitchKey = "titans.ferry_on";
    public const string PlainKey = "titans.ferry_silver_plain";
    public const string HpKey = "titans.ferry_silver_hp";
    public const string HpMpKey = "titans.ferry_silver_hpmp";

    public const string NpcKey = "Argolis_All_010"; // the client's "Boatman"
    public const string TemplateKey = "Argolis_All_010_MaleVillager2";
    /// <summary>Free in code and in the published rows (Pan 7801+, Hera 7851-7871, Romance 7901+, Hercules 7951).</summary>
    public const uint ObjectId = 7_961;
    public const float InteractionRadius = 8f;
    public const uint Appearance = 0x111u;
    public static readonly TimeSpan DialogLifetime = TimeSpan.FromMinutes(2);

    /// <summary>The Ferryman's own three client functions (SYS_NPC_121-123 in the client's NPCDescription.dat).</summary>
    public const int PlainFunction = 121;
    public const int HpFunction = 122;
    public const int HpMpFunction = 123;
    public static IReadOnlyList<int> Functions { get; } = Array.AsReadOnly(new[] { PlainFunction, HpFunction, HpMpFunction });

    /// <summary>Four units east of the Isle 1 landing (a cell with a 2.5-unit clear margin on the copied terrain).</summary>
    public static (float X, float Z) Position => (TitanIslesPolicy.Arrival.X + 4f, TitanIslesPolicy.Arrival.Z);

    public static bool IsEnabled => ServerRates.Current.Absolute(SwitchKey) == 1m;

    public static int Cost(int function) => function switch
    {
        PlainFunction => Price(PlainKey),
        HpFunction => Price(HpKey),
        HpMpFunction => Price(HpMpKey),
        _ => 0
    };

    private static int Price(string key) => (int)Math.Clamp(ServerRates.Current.Get(key), 1m, 10_000_000m);

    /// <summary>The isle the Ferryman goes to: the furthest reached, never Isle 9 before the seal breaks.</summary>
    public static int TargetIsle(int furthestReached, bool sealBroken) =>
        Math.Min(furthestReached, sealBroken ? TitanIslesPolicy.BossIsle : TitanIslesPolicy.BossIsle - 1);

    /// <summary>The red centred line sent when the dialog opens; the caller freezes the same three prices for the charge.</summary>
    public static string PriceLine(int plain, int hp, int hpmp)
    {
        static string Money(int silver) => silver.ToString("N0", CultureInfo.InvariantCulture);
        return $"Titan Ferryman: {Money(plain)} silver, {Money(hp)} with full HP, {Money(hpmp)} with full HP and MP.";
    }

    public const string NothingFurtherNote = "Titan Ferryman: you have not gone beyond the first isle. No silver was taken.";
    public const string NotReadyNote = "Titan Ferryman: not ready. No silver was taken.";
    public const string RefundedNote = "Titan Ferryman: the crossing failed; your silver was returned.";

    public static bool IsFerry(NpcSpawnDefinition npc) =>
        npc is not null && npc.MapId == TitanIslesPolicy.MapId && npc.ObjectId == ObjectId &&
        string.Equals(npc.NpcKey, NpcKey, StringComparison.Ordinal);

    public static NpcSpawnDefinition Ferryman()
    {
        var (x, z) = Position;
        return new(TitanIslesPolicy.MapId, TitanIslesPolicy.SceneKey, NpcKey, TemplateKey, ObjectId, x, z, ObjectId,
            Appearance, 1.57f, [], []);
    }

    /// <summary>Adds the Ferryman to a map-41 roster while the switch is on; otherwise returns it unchanged.</summary>
    public static IReadOnlyList<NpcSpawnDefinition> AddNpcs(int mapId, IReadOnlyList<NpcSpawnDefinition> existing)
    {
        ArgumentNullException.ThrowIfNull(existing);
        if (mapId != TitanIslesPolicy.MapId || !IsEnabled)
        {
            return existing;
        }
        var ferryman = Ferryman();
        if (existing.Any(npc => npc.ObjectId == ferryman.ObjectId || npc.InteractionId == ferryman.InteractionId))
        {
            return existing; // published or injected content already owns the id: never collide, just skip
        }
        return [.. existing, ferryman];
    }

    // Literal texts: editor/data/rate_text.json carries the same words (tests/test_help_text_unit.py).
    public static IReadOnlyList<ServerRateDefinition> Definitions { get; } =
    [
        new(SwitchKey, TitanIslesPolicy.Category, "Titan Ferryman", "on/off", ServerRateKind.Absolute, 0m, 0m, 1m, 1m, 30, "Application/WorldInstances/TitanFerryPolicy.cs",
            "1 = a Titan Ferryman stands at the Isle 1 landing and takes a player back to the furthest isle the party has reached, for silver. 0 = no Ferryman. Keep 0 until every player has the client update with his button texts. Read when a player enters the Isles."),
        new(PlainKey, TitanIslesPolicy.Category, "Titan Ferryman: crossing", "silver", ServerRateKind.Absolute, 10_000m, 1_000m, 1_000_000m, 500m, 31, "Application/WorldInstances/TitanFerryPolicy.cs",
            "Silver for the plain crossing to the furthest isle the party has reached. Takes effect at once."),
        new(HpKey, TitanIslesPolicy.Category, "Titan Ferryman: crossing with full HP", "silver", ServerRateKind.Absolute, 12_000m, 1_000m, 1_000_000m, 500m, 32, "Application/WorldInstances/TitanFerryPolicy.cs",
            "Silver for the crossing that also restores full HP. Takes effect at once."),
        new(HpMpKey, TitanIslesPolicy.Category, "Titan Ferryman: crossing with full HP and MP", "silver", ServerRateKind.Absolute, 16_000m, 1_000m, 1_000_000m, 500m, 33, "Application/WorldInstances/TitanFerryPolicy.cs",
            "Silver for the crossing that also restores full HP and MP. Takes effect at once."),
    ];
}
