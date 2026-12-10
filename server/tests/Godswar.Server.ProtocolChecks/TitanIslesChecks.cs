using Godswar.Server.Application.Rates;
using Godswar.Server.Application.World;
using Godswar.Server.Application.World.Content;
using Godswar.Server.Application.WorldInstances;
using Godswar.Server.Domain.World.Content;
using Godswar.Server.Domain.World.Instances;

namespace Godswar.Server.ProtocolChecks;

// ENDGAME (the admin 26 Nov): the Isles of the Titans (map 41): difficulties, route and seal, strength sliders, drops.
internal static class TitanIslesChecks
{
    public const string CheckName = "ENDGAME Isles of the Titans: difficulties, isle route and seal, HP/attack sliders, drops <= 99";

    public static Task RunAsync()
    {
        // Switch closed by default; three difficulties with their own daily kinds, gates and sliders.
        Check.Equal(0m, ServerRateCatalog.Get(TitanIslesPolicy.EntryKey).DefaultValue, "instance.titans_entry defaults to closed");
        Check.Equal(1m, ServerRateCatalog.Get(TitanIslesPolicy.DropsKey).DefaultValue, "titans.drops defaults to on");
        Check.Equal(3, TitanIslesPolicy.Difficulties.Count, "three difficulties");
        int[] floors = [140, 185, 200];
        decimal[] hp = [100m, 500m, 2000m];
        decimal[] attack = [100m, 180m, 270m];
        for (var i = 0; i < 3; i++)
        {
            var d = TitanIslesPolicy.Difficulties[i];
            Check.Equal(floors[i], d.MinimumLevel, $"{d.Name} level floor");
            Check.Equal(hp[i], ServerRateCatalog.Get(d.HpKey).DefaultValue, $"{d.Name} HP default");
            Check.Equal(attack[i], ServerRateCatalog.Get(d.AttackKey).DefaultValue, $"{d.Name} attack default");
            Check.True(TitanIslesPolicy.IsTitanKind(d.EntryKind) && TrainingGroundPolicy.IsTrainingGroundKind(d.EntryKind),
                $"{d.Name} is a Training Ground kind");
            Check.True(TrainingGroundPolicy.TryGetGround(TitanIslesPolicy.MapId, d.EntryKind, out var ground) &&
                ground.Key == d.GroundKey, $"{d.Name}: map 41 + its kind resolve its own ground");
            Check.Equal((ushort)1, LegacyInstanceDailyEntryContractsCheck.FreeLimit(d.EntryKind), $"{d.Name}: one entry a day");
            Check.Equal(d.GateKey, LegacyInstanceAdmissionPolicy.GateKey(d.EntryKind), $"{d.Name}: own gate key");
            Check.Equal(41, (int)d.Destination.TargetMapId, $"{d.Name}: map 41");
            Check.Equal(222, d.Destination.ClientSceneId, $"{d.Name}: scene 222 (the Alcatraz_Island slot)");
            Check.True(d.Destination.MinimumPartySize >= 1, $"{d.Name}: a party minimum");
        }
        Check.Equal(25, (int)InstanceCallerEntryKind.TitanIslesTrial, "kind 25");
        Check.Equal(27, (int)InstanceCallerEntryKind.TitanIslesApotheosis, "kind 27");
        Check.Equal(1, TitanIslesPolicy.ResolveMinimumPartySize(null), "live party minimum 1 (W52-DATA, the admin ei5 o2)");
        Check.Equal(3, TitanIslesPolicy.ResolveMinimumPartySize("3"), "rig override can still raise it to 3");
        Check.Equal(1, TitanIslesPolicy.ResolveMinimumPartySize("1"), "rig override 1");
        Check.Equal(1, TitanIslesPolicy.ResolveMinimumPartySize("9"), "rig override out of range ignored");
        Check.True(DynamicDungeonContentMapPolicy.IsDynamicDungeonMap(41), "map 41 runs as exact instances");
        Check.True(GameplayMapSet.Stock.Contains(TitanIslesPolicy.MapId), "map 41 is a stock slot (no 72nd client map)");
        Check.True(!DynamicDungeonContentMapPolicy.IsDynamicDungeonMap(57), "the Duel Arena (57) stays a shared map");

        // Instance Caller: root 18 only while open; its page and buttons.
        int[] published = [11, 13, 14, 15, 16, 17];
        Check.True(InstanceCallerProtocol.MenuWithTitanIsles(published, open: true).SequenceEqual([11, 13, 14, 15, 16, 17, 18]), "root 18 appended when open");
        Check.True(InstanceCallerProtocol.MenuWithTitanIsles(published, open: false).SequenceEqual(published), "root 18 hidden when closed");
        int[] withRoot = [11, 13, 18];
        Check.True(InstanceCallerProtocol.MenuWithTitanIsles(withRoot, open: true).SequenceEqual(withRoot), "a published root 18 stays when open");
        Check.True(InstanceCallerProtocol.MenuWithTitanIsles(withRoot, open: false).SequenceEqual([11, 13]), "a published root 18 goes when closed");
        foreach (var difficulty in TitanIslesPolicy.Difficulties)
        {
            Check.True(InstanceCallerProtocol.UsesPerMemberEntryWindow(difficulty.EntryKind), $"{difficulty.Key}: each member confirms");
        }
        var empty = Enumerable.Repeat(-1, 18).ToArray();
        Check.True(InstanceCallerProtocol.TryGetTitanIslesPage(9, 18, empty, out var page) && page.SequenceEqual([2500, 2501, 2502, 2503]), "page 2500-2503");
        var path = (int[])empty.Clone();
        path[0] = 2503;
        Check.True(InstanceCallerProtocol.TryResolveTitanIslesEntry(9, 18, path, out var apotheosis) && apotheosis.Tier == 3, "button 2503 = Apotheosis");
        path[1] = 5;
        Check.True(!InstanceCallerProtocol.TryResolveTitanIslesEntry(9, 18, path, out _), "a padded path is refused");

        // Route (art numbering, Native 26 Nov): the run starts on isle 1 (Hera 9's landing), every pad of isle n leads to
        // n+1, isle 9 (the centre island, Hera 5, with the dock) leads back to 8; the dock pad belongs to isle 9.
        Check.True(TitanIslesPolicy.HeraToArt.ToArray().Skip(1).OrderBy(static n => n).SequenceEqual(Enumerable.Range(1, 9)), "art numbering is a permutation");
        Check.Equal(1, TitanIslesPolicy.HeraToArt[9], "Hera 9 (bottom of the diamond) = art 1");
        Check.Equal(9, TitanIslesPolicy.HeraToArt[5], "the big centre island (Hera 5) = art 9, the boss isle");
        Check.True(TitanIslesPolicy.Arrival == HeraLabyrinthLayout.Landings[9], "arrival = isle 1's landing (not the dock)");
        for (var isle = 1; isle < 9; isle++) Check.Equal(isle + 1, TitanIslesPolicy.NextIsle(isle), $"isle {isle} -> {isle + 1}");
        Check.Equal(8, TitanIslesPolicy.NextIsle(9), "isle 9 -> 8");
        var exit = HeraLabyrinthLayout.ExitToIsleOne;
        Check.True(TitanIslesPolicy.TryResolvePortal(41, exit.X - 3, exit.Z, exit.X + 3, exit.Z, 6f, out var from, out var to, out var lx, out var lz) &&
            from == 9 && to == 8 && (lx, lz) == HeraLabyrinthLayout.Landings[8], "the dock pad (on isle 9) leads back to isle 8");
        foreach (var (hera, x, z, _) in HeraLabyrinthLayout.Portals)
        {
            var art = TitanIslesPolicy.HeraToArt[hera];
            Check.True(TitanIslesPolicy.TryResolvePortal(41, x - 2, z, x + 2, z, 6f, out var f, out var t, out var px, out var pz) &&
                f == art && t == TitanIslesPolicy.NextIsle(art) && (px, pz) == TitanIslesPolicy.Landing(t),
                $"pad on Hera {hera} (isle {art}) -> isle {TitanIslesPolicy.NextIsle(art)}");
        }
        Check.True(!TitanIslesPolicy.TryResolvePortal(30, exit.X - 3, exit.Z, exit.X + 3, exit.Z, 6f, out _, out _, out _, out _),
            "the Cyclades itself (Hera's Labyrinth) is not routed by the Titans");

        // Strength: HP and attack at a percent, never below 1, a miss stays a miss.
        Check.Equal(180_000_000u, TitanIslesPolicy.Scale(9_000_000, 2000m), "Apotheosis boss HP 180 million");
        Check.Equal(23_400, TitanIslesPolicy.ScaleRating(13_000, 180m), "Ordeal hoplite attack 23,400");
        Check.Equal(0, TitanIslesPolicy.ScaleRating(0, 270m), "zero attack stays zero");
        static CapturedMonsterSpawn Mob(short map, string key, uint health, uint level = 200)
        {
            var packet = new byte[108];
            BitConverter.GetBytes(level).CopyTo(packet, 12);
            BitConverter.GetBytes(health).CopyTo(packet, 20);
            BitConverter.GetBytes(health).CopyTo(packet, 24);
            return new(map, "Titan_Isles", key, "mob", 49760, 0f, 0f, packet);
        }
        var boss = Mob(41, TitanIslesPolicy.BossKey, 9_000_000);
        var ordeal = TitanIslesPolicy.Difficulties[1];
        var scaled = TitanIslesScale.NormalizeSpawn(ordeal, boss);
        Check.Equal(45_000_000u, BitConverter.ToUInt32(scaled.Packet, 24), "Ordeal boss max HP x5");
        Check.Equal(45_000_000u, BitConverter.ToUInt32(scaled.Packet, 20), "Ordeal boss current HP x5");
        Check.Equal(9_000_000u, BitConverter.ToUInt32(boss.Packet, 24), "the published packet is not changed");
        Check.Equal(9_000_000u, BitConverter.ToUInt32(TitanIslesScale.NormalizeSpawn(TitanIslesPolicy.Difficulties[0], boss).Packet, 24), "Trial = the rows");
        Check.Equal(9_000_000u, BitConverter.ToUInt32(TitanIslesScale.NormalizeSpawn(null, boss).Packet, 24), "unknown run = Trial");
        var tooHigh = TitanIslesScale.NormalizeSpawn(TitanIslesPolicy.Difficulties[0], Mob(41, TitanIslesPolicy.BossKey, 9_000_000, 210));
        Check.Equal(200u, BitConverter.ToUInt32(tooHigh.Packet, 12), "packet level held at 200 (the client draws nothing above)");
        Check.Equal(9_000_000u, BitConverter.ToUInt32(tooHigh.Packet, 24), "level clamp keeps Trial HP");
        Check.Equal(230u, BitConverter.ToUInt32(TitanIslesScale.NormalizeSpawn(ordeal, Mob(70, "x", 1, 230)).Packet, 12), "other maps keep their level");
        var elsewhere = Mob(70, "B_bossAS_mage_018", 23_000_040);
        Check.Equal(23_000_040u, BitConverter.ToUInt32(TitanIslesScale.NormalizeSpawn(ordeal, elsewhere).Packet, 24), "other maps untouched");

        // Login manifest (10358): the server ships before the client. Switch 0 = the stock manifest byte for byte (record 41
        // = Alcatraz_Island), so current clients log in as now; switch 1 = record 41 carries the Cyclades MD5 (the Isles
        // client); only record 41 differs. AfterLogin() reads the switch at each login.
        static string Sha(byte[] bytes) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        const string stockManifest = "AD4125D3F759C969487EC5C89EA3AB2D41646D073AB4BBAA88D1B3082C95EB84";
        const string islesManifest = "D322B2F9DBFC8A22DF79FF096F9A5DA71D37B39CBD9CC5822CB474615135E957";
        Check.Equal(stockManifest, Sha(Godswar.Server.Packets.PacketBuilder.AfterLogin(titanIsles: false)), "switch 0: stock login manifest");
        Check.Equal(islesManifest, Sha(Godswar.Server.Packets.PacketBuilder.AfterLogin(titanIsles: true)), "switch 1: Isles login manifest");
        var stockBytes = Godswar.Server.Packets.PacketBuilder.AfterLogin(titanIsles: false);
        var islesBytes = Godswar.Server.Packets.PacketBuilder.AfterLogin(titanIsles: true);
        var differing = Enumerable.Range(0, stockBytes.Length).Where(i => stockBytes[i] != islesBytes[i]).Select(static i => i / 44).Distinct().ToArray();
        Check.True(differing.Length == 1 && BitConverter.ToInt32(stockBytes, differing[0] * 44 + 4) == 41, "only record 41 changes");
        ServerRates.ResetToDefaults();
        Check.Equal(stockManifest, Sha(Godswar.Server.Packets.PacketBuilder.AfterLogin()), "default rates (switch 0): stock manifest");
        ServerRates.Install(ServerRatesSnapshot.Create([KeyValuePair.Create(TitanIslesPolicy.EntryKey, 1m)], 1, DateTimeOffset.UtcNow, "check", "test"));
        try
        {
            Check.Equal(islesManifest, Sha(Godswar.Server.Packets.PacketBuilder.AfterLogin()), "switch 1 (hot): Isles manifest");
        }
        finally
        {
            ServerRates.ResetToDefaults();
        }

        // Abilities: class-skill ids on the boss and the three lords; nothing on ordinary monsters.
        Check.Equal(4, TitanIslesPolicy.AbilitiesFor(TitanIslesPolicy.BossKey).Count, "Leonidas: four class skills");
        Check.True(TitanIslesPolicy.AbilitiesFor(TitanIslesPolicy.BossKey).Select(static a => a.NativeSkillId).SequenceEqual(new uint[] { 299, 49, 589, 869 }),
            "Spear Hit 10, Steel Rain 10, Fire Blast 10, Ternary Curse 10");
        Check.True(TitanIslesPolicy.MiniBossKeys.All(static key => TitanIslesPolicy.AbilitiesFor(key).Count == 1), "each lord: one class skill");
        Check.Equal(0, TitanIslesPolicy.AbilitiesFor("B_normalTI_hoplite_001").Count, "normals: none");

        // Score: only Leonidas completes; one clear = the same target.
        Check.Equal(TitanIslesPolicy.TargetScore, TitanIslesPolicy.ScoreFor(TitanIslesPolicy.BossKey), "boss kill = target");
        Check.Equal(0, TitanIslesPolicy.ScoreFor(TitanIslesPolicy.MiniBossKeys[0]), "lords score nothing");

        // Drops (27 Nov, the admin ei7): only the three lords and Leonidas pay, a third of the old proposal, quantities <= 99,
        // at most 6 code extras on a corpse, nothing off map 41, normals and elites pay nothing from code.
        var maxExtras = 0;
        var totals = new Dictionary<(int Tier, uint Item), int>();
        foreach (var tier in new[] { 1, 2, 3 })
        foreach (var key in new[] { "B_normalTI_hoplite_001", "B_eliteTI_champion_001", "B_eliteTI_sentinel_001", TitanIslesPolicy.MiniBossKeys[0], TitanIslesPolicy.BossKey })
        for (var n = 0; n < 400; n++)
        {
            var drops = TitanIslesLoot.Roll(Mob(41, key, 1), tier, new Guid(n, (short)tier, (short)key.Length, 1, 2, 3, 4, 5, 6, 7, 8));
            maxExtras = Math.Max(maxExtras, drops.Count);
            if (!TitanIslesPolicy.IsBoss(key) && !TitanIslesPolicy.IsMiniBoss(key))
            {
                Check.Equal(0, drops.Count, $"{key}: no code drops");
            }
            foreach (var (item, quantity) in drops)
            {
                Check.True(quantity is >= 1 and <= 99, $"drop quantity {quantity} within 1-99");
                totals[(tier, item)] = totals.GetValueOrDefault((tier, item)) + quantity;
            }
        }
        Check.True(maxExtras <= 6, $"at most 6 code extras on a corpse ({maxExtras})");
        Check.Equal(0, TitanIslesLoot.Roll(Mob(70, TitanIslesPolicy.BossKey, 1), 3, Guid.NewGuid()).Count, "no Titans drops off map 41");
        Check.Equal(0, TitanIslesLoot.Roll(Mob(41, TitanIslesPolicy.BossKey, 1), 3, Guid.Empty).Count, "no drops without a death id");
        Check.True(!totals.ContainsKey((1, TitanIslesLoot.AetherCrest)), "Trial pays no Aether Crests");
        Check.True(totals.GetValueOrDefault((3, TitanIslesLoot.ValourLaurel)) > totals.GetValueOrDefault((1, TitanIslesLoot.ValourLaurel)),
            "Apotheosis pays more Laurels than Trial");
        // Fixed lord reward: every Trial lord kill pays exactly 2 Laurels (400 kills x 2).
        Check.True(totals.GetValueOrDefault((1, TitanIslesLoot.ValourLaurel)) >= 800 + 800, "Trial: lord 2 + Leonidas 2 Laurels (x400) at least");

        // A third of the old proposal per clear (old table, 56 normals + 17 elites + 3 lords + Leonidas), +-6% (+-0.03 on
        // the rarest). Laurel / Crest / Insignia IV / Golden Gem / Radiant / Primal / Olympian.
        var oldPerClear = new Dictionary<int, double[]>
        {
            [1] = [25, 0, 1, 0.25, 0.28, 0, 0],
            [2] = [35, 16.6, 2, 0.5, 1.69, 1, 0],
            [3] = [40, 25.1, 3, 1, 3.04, 2.5, 0.05],
        };
        var kinds = new[]
        {
            TitanIslesLoot.Kind.Laurel, TitanIslesLoot.Kind.Crest, TitanIslesLoot.Kind.Insignia, TitanIslesLoot.Kind.GoldenGem,
            TitanIslesLoot.Kind.Radiant, TitanIslesLoot.Kind.Primal, TitanIslesLoot.Kind.Olympian
        };
        foreach (var tier in new[] { 1, 2, 3 })
        {
            var expected = TitanIslesLoot.ExpectedPerClear(tier);
            for (var k = 0; k < kinds.Length; k++)
            {
                var target = oldPerClear[tier][k] / 3d;
                var got = expected.GetValueOrDefault(kinds[k]);
                Check.True(Math.Abs(got - target) <= Math.Max(0.03d, target * 0.06d),
                    $"tier {tier} {kinds[k]}: expected {got:0.###} per clear vs a third of the proposal {target:0.###}");
            }
        }
        // Table sanity: lines over 99 or over 6 distinct kinds on one corpse would break the corpse limit.
        foreach (var tier in new[] { 1, 2, 3 })
        foreach (var source in new[] { TitanIslesLoot.Source.MiniBoss, TitanIslesLoot.Source.EndBoss })
        {
            var lines = TitanIslesLoot.LinesFor(tier, source);
            Check.True(lines.Count is >= 1 and <= 7, $"tier {tier} {source}: line count");
            Check.True(lines.Select(static line => line.Kind).Distinct().Count() <= 6, $"tier {tier} {source}: at most 6 kinds");
            Check.True(lines.All(static line => line.Quantity is >= 1 and <= 99 && line.ChanceBasisPoints is >= 1 and <= 10_000), $"tier {tier} {source}: line ranges");
        }
        // PRINT the before/after table for the evidence README (read by hand, not asserted).
        if (Environment.GetEnvironmentVariable("GODSWAR_PRINT_TITANS_TABLE") == "1")
        {
            foreach (var tier in new[] { 1, 2, 3 })
            {
                var expected = TitanIslesLoot.ExpectedPerClear(tier);
                Console.WriteLine($"TITANS tier {tier}: " + string.Join(" ", kinds.Select(kind => $"{kind}={expected.GetValueOrDefault(kind):0.###}")));
            }
        }
        return Task.CompletedTask;
    }
}

// The default free-entry limit lives behind an internal static class; this wrapper keeps the check readable.
internal static class LegacyInstanceDailyEntryContractsCheck
{
    public static ushort FreeLimit(InstanceCallerEntryKind kind) =>
        LegacyInstanceDailyEntryPolicy.GetDefaultFreeEntryLimit(kind);
}
