using Godswar.Server.Application.Gates;
using Godswar.Server.Application.Rates;
using Godswar.Server.Application.World;
using Godswar.Server.Application.World.Content;
using Godswar.Server.Application.WorldInstances;
using Godswar.Server.Domain.World.Content;
using Godswar.Server.Domain.World.Instances;
using Godswar.Server.Game;

namespace Godswar.Server.ProtocolChecks;

// HEMLOCK (the admin 28 Nov): Hemlock Island (map 43): entry, route and seal, HP/attack sliders, login manifest, drops.
internal static class HemlockIsleChecks
{
    public const string CheckName = "HEMLOCK Hemlock Island: entry kind and gate, isle route and seal, HP/attack sliders, manifest, bound drops <= 99";

    public static Task RunAsync()
    {
        // Switch closed by default; one kind, gate, ground and destination.
        Check.Equal(0m, ServerRateCatalog.Get(HemlockIslePolicy.EntryKey).DefaultValue, "instance.hemlock_entry defaults to closed");
        Check.Equal(1m, ServerRateCatalog.Get(HemlockIslePolicy.DropsKey).DefaultValue, "hemlock.drops defaults to on");
        Check.Equal(100m, ServerRateCatalog.Get(HemlockIslePolicy.HpKey).DefaultValue, "hemlock.hp_percent defaults to 100");
        Check.Equal(100m, ServerRateCatalog.Get(HemlockIslePolicy.AttackKey).DefaultValue, "hemlock.attack_percent defaults to 100");
        Check.Equal(28, (int)InstanceCallerEntryKind.HemlockIsle, "kind 28 (after the Titans' 25-27)");
        var kind = InstanceCallerEntryKind.HemlockIsle;
        Check.True(HemlockIslePolicy.IsHemlockKind(kind) && TrainingGroundPolicy.IsTrainingGroundKind(kind), "a Training Ground kind");
        Check.True(!TitanIslesPolicy.IsTitanKind(kind), "not a Titans kind");
        Check.True(TrainingGroundPolicy.TryGetGround(43, kind, out var ground) && ground.Key == HemlockIslePolicy.GroundKey,
            "map 43 + kind 28 resolve the Hemlock ground");
        Check.True(TrainingGroundPolicy.TryGetGround(43, out var anyGround) && anyGround.Key == HemlockIslePolicy.GroundKey,
            "map 43 alone resolves the Hemlock ground");
        Check.True(TrainingGroundPolicy.IsTrainingGroundMap(43), "map 43 is a Training Ground map");
        Check.Equal((ushort)1, LegacyInstanceDailyEntryContractsCheck.FreeLimit(kind), "one entry a day");
        Check.True(LegacyInstanceDailyEntryPolicy.GetDefaultDailyEntryLimit(kind) == 1, "no paid retry");
        Check.Equal(HemlockIslePolicy.GateKey, LegacyInstanceAdmissionPolicy.GateKey(kind), "own gate key");
        Check.True(GateCatalog.All.Any(static gate => gate.Key == HemlockIslePolicy.GateKey && gate.CompiledMinimum == 120),
            "gate row instance.hemlock at level 120");
        var destination = HemlockIslePolicy.Destination;
        Check.Equal(43, (int)destination.TargetMapId, "destination map 43");
        Check.Equal(228, destination.ClientSceneId, "client scene 228 (the Guardwa2 slot)");
        Check.Equal(120, destination.MinimumLevel, "level 120 for every member");
        Check.Equal(1, destination.MinimumPartySize, "a party of one to five (live minimum 1)");
        Check.True(destination.RequiredPartySize is null, "no fixed party size");
        Check.True((destination.TargetX, destination.TargetZ) == HemlockIslePolicy.Arrival, "destination = arrival");
        Check.True(InstanceCallerProtocol.UsesPerMemberEntryWindow(kind), "each member confirms (and spends) their own entry");
        Check.Equal(4, HemlockIslePolicy.ResolveMinimumPartySize("4"), "rig override 4");
        Check.Equal(1, HemlockIslePolicy.ResolveMinimumPartySize("9"), "rig override out of range ignored");
        Check.Equal(1, HemlockIslePolicy.ResolveMinimumPartySize(null), "live minimum 1");
        Check.Equal(TimeSpan.FromMinutes(40), HemlockIslePolicy.ResolveTimeLimit(null), "40 minute timer");
        Check.Equal(TimeSpan.FromSeconds(120), HemlockIslePolicy.ResolveTimeLimit("120"), "rig timer override");
        Check.Equal(TimeSpan.FromMinutes(40), HemlockIslePolicy.ResolveTimeLimit("9999"), "rig timer out of range ignored");
        Check.True(DynamicDungeonContentMapPolicy.IsDynamicDungeonMap(43), "map 43 runs as exact instances");
        Check.True(GameplayMapSet.Stock.Contains(HemlockIslePolicy.MapId), "map 43 is a stock slot (no 72nd client map)");
        Check.True(GameSessionRegistry.MonsterRespawnPolicyForMap(43) == MonsterRespawnPolicy.Never, "no respawn inside a run");
        Check.True(InstanceEntrySwitches.IsOpen(kind) == HemlockIslePolicy.IsOpen, "the entry follows instance.hemlock_entry");

        // Instance Caller: root 19 only while open, next to the Titans' root 18.
        int[] published = [11, 13, 14, 15, 16, 17];
        Check.True(InstanceCallerProtocol.MenuWithHemlockIsle(published, open: true).SequenceEqual([11, 13, 14, 15, 16, 17, 19]), "root 19 appended when open");
        Check.True(InstanceCallerProtocol.MenuWithHemlockIsle(published, open: false).SequenceEqual(published), "root 19 hidden when closed");
        Check.True(InstanceCallerProtocol.MenuWithHemlockIsle(InstanceCallerProtocol.MenuWithTitanIsles(published, true), true)
            .SequenceEqual([11, 13, 14, 15, 16, 17, 18, 19]), "both roots when both are open");
        Check.True(InstanceCallerProtocol.MenuWithHemlockIsle([11, 19], open: false).SequenceEqual([11]), "a published root 19 goes when closed");
        var empty = Enumerable.Repeat(-1, 18).ToArray();
        Check.True(InstanceCallerProtocol.TryGetHemlockIslePage(9, 19, empty, out var page) && page.SequenceEqual([2600, 2601]), "page 2600 + button 2601");
        Check.True(!InstanceCallerProtocol.TryGetHemlockIslePage(9, 18, empty, out _), "root 18 is the Titans' page");
        var path = (int[])empty.Clone();
        path[0] = 2601;
        Check.True(InstanceCallerProtocol.TryResolveHemlockIsleEntry(9, 19, path), "button 2601 = enter");
        path[1] = 5;
        Check.True(!InstanceCallerProtocol.TryResolveHemlockIsleEntry(9, 19, path), "a padded path is refused");
        path[1] = -1;
        path[0] = 2600;
        Check.True(!InstanceCallerProtocol.TryResolveHemlockIsleEntry(9, 19, path), "the description line is no button");
        path[0] = 2501;
        Check.True(!InstanceCallerProtocol.TryResolveTitanIslesEntry(9, 19, path, out _), "a Titans button under root 19 is refused");

        // Route (art numbering of the Cyclades copy): 1 -> 2 -> 3 -> 9 (boss), 9 -> 3; off-route isles do nothing.
        Check.True(HemlockIslePolicy.Route.ToArray().SequenceEqual([1, 2, 3, 9]), "route 1, 2, 3, 9");
        Check.Equal(2, HemlockIslePolicy.NextIsle(1), "isle 1 -> 2");
        Check.Equal(3, HemlockIslePolicy.NextIsle(2), "isle 2 -> 3");
        Check.Equal(9, HemlockIslePolicy.NextIsle(3), "isle 3 -> 9 (the Hydra)");
        Check.Equal(3, HemlockIslePolicy.NextIsle(9), "isle 9 -> back to 3");
        Check.Equal(0, HemlockIslePolicy.NextIsle(5), "isle 5 is not on the route");
        Check.True(HemlockIslePolicy.Arrival == TitanIslesPolicy.Landing(1) && HemlockIslePolicy.Arrival == HeraLabyrinthLayout.Landings[9],
            "arrival = isle 1's landing");
        var routed = 0;
        foreach (var (hera, x, z, _) in HeraLabyrinthLayout.Portals)
        {
            var art = TitanIslesPolicy.HeraToArt[hera];
            var ok = HemlockIslePolicy.TryResolvePortal(43, x - 2, z, x + 2, z, 6f, out var f, out var t, out var px, out var pz);
            if (HemlockIslePolicy.NextIsle(art) == 0)
            {
                Check.True(!ok, $"pad on Hera {hera} (isle {art}, off the route) does nothing");
                continue;
            }
            routed++;
            Check.True(ok && f == art && t == HemlockIslePolicy.NextIsle(art) && (px, pz) == TitanIslesPolicy.Landing(t),
                $"pad on Hera {hera} (isle {art}) -> isle {HemlockIslePolicy.NextIsle(art)}");
        }
        Check.True(routed >= 4, $"every route isle has pads ({routed})");
        var exit = HeraLabyrinthLayout.ExitToIsleOne;
        Check.True(HemlockIslePolicy.TryResolvePortal(43, exit.X - 3, exit.Z, exit.X + 3, exit.Z, 6f, out var df, out var dt, out _, out _) &&
            df == 9 && dt == 3, "the dock pad (on isle 9) leads back to isle 3");
        Check.True(!HemlockIslePolicy.TryResolvePortal(41, exit.X - 3, exit.Z, exit.X + 3, exit.Z, 6f, out _, out _, out _, out _),
            "map 41 (the Isles) is not routed by Hemlock");
        Check.True(!TitanIslesPolicy.TryResolvePortal(43, exit.X - 3, exit.Z, exit.X + 3, exit.Z, 6f, out _, out _, out _, out _),
            "map 43 is not routed by the Titans");
        Check.True(HemlockIslePolicy.SealNote.Length <= 63, "seal line fits one note field");
        Check.True(HemlockIslePolicy.ClosedNote.Length <= 63, "closed note fits one note field");

        // Score and reward: only the Hydra completes; EXP + TP, the members inside at the end.
        Check.Equal(HemlockIslePolicy.TargetScore, HemlockIslePolicy.ScoreFor(HemlockIslePolicy.BossKey), "Hydra kill = target");
        Check.True(HemlockIslePolicy.MiniBossKeys.All(static key => HemlockIslePolicy.ScoreFor(key) == 0), "mini-bosses score nothing");
        Check.Equal(0, HemlockIslePolicy.ScoreFor("B_normalHI_toad_001"), "normals score nothing");
        var fast = HemlockIslePolicy.RewardFor(1000, TimeSpan.FromMinutes(20));
        var slow = HemlockIslePolicy.RewardFor(1000, TimeSpan.FromMinutes(35));
        var none = HemlockIslePolicy.RewardFor(0, null);
        Check.True(fast.Experience > slow.Experience && slow.Experience > none.Experience && none.Experience > 0, "fast > clear > incomplete");
        Check.Equal("incomplete", none.Tier, "no Hydra = incomplete");
        Check.True(ground.IsEliteKill("B_eliteHI_basilisk_001") && !ground.IsEliteKill("B_normalHI_boa_001"), "elite tally by key");

        // Strength: HP at hemlock.hp_percent on map 43 only; the published packet is not changed.
        static CapturedMonsterSpawn Mob(short map, string key, uint health)
        {
            var packet = new byte[108];
            BitConverter.GetBytes(125u).CopyTo(packet, 12);
            BitConverter.GetBytes(health).CopyTo(packet, 20);
            BitConverter.GetBytes(health).CopyTo(packet, 24);
            return new(map, HemlockIslePolicy.SceneKey, key, "mob", 49860, 0f, 0f, packet);
        }
        var hydra = Mob(43, HemlockIslePolicy.BossKey, 2_000_000);
        Check.Equal(3_000_000u, BitConverter.ToUInt32(HemlockIsleScale.NormalizeSpawn(hydra, 150m).Packet, 24), "HP 150%: max");
        Check.Equal(3_000_000u, BitConverter.ToUInt32(HemlockIsleScale.NormalizeSpawn(hydra, 150m).Packet, 20), "HP 150%: current");
        Check.Equal(2_000_000u, BitConverter.ToUInt32(hydra.Packet, 24), "the published packet is not changed");
        Check.Equal(2_000_000u, BitConverter.ToUInt32(HemlockIsleScale.NormalizeSpawn(hydra, 100m).Packet, 24), "100% = the rows");
        Check.Equal(1_000u, BitConverter.ToUInt32(HemlockIsleScale.NormalizeSpawn(Mob(41, "x", 1_000), 300m).Packet, 24), "map 41 untouched");
        Check.Equal(125u, BitConverter.ToUInt32(HemlockIsleScale.NormalizeSpawn(hydra, 150m).Packet, 12), "level kept");

        // Login manifest (10358): switch 0 = the stock manifest byte for byte (record 43 = Guardwa2); switch 1 = record 43
        // carries the Cyclades MD5 (the Hemlock client, the same file as the Isles' copy); only record 43 differs.
        static string Sha(byte[] bytes) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        const string stockManifest = "AD4125D3F759C969487EC5C89EA3AB2D41646D073AB4BBAA88D1B3082C95EB84";
        var stock = Godswar.Server.Packets.PacketBuilder.AfterLogin(titanIsles: false, hemlockIsle: false);
        Check.Equal(stockManifest, Sha(stock), "both switches 0: stock login manifest");
        Check.Equal(Sha(Godswar.Server.Packets.PacketBuilder.AfterLogin(titanIsles: false)), Sha(stock), "the one-switch overload = Hemlock closed");
        var hemlock = Godswar.Server.Packets.PacketBuilder.AfterLogin(titanIsles: false, hemlockIsle: true);
        var differing = Enumerable.Range(0, stock.Length).Where(i => stock[i] != hemlock[i]).Select(static i => i / 44).Distinct().ToArray();
        Check.True(differing.Length == 1 && BitConverter.ToInt32(stock, differing[0] * 44 + 4) == 43, "only record 43 changes");
        Check.Equal("370382b5021b778dd879cb1df900cb25",
            System.Text.Encoding.ASCII.GetString(hemlock, differing[0] * 44 + 8, 32), "record 43 = the Cyclades (Labyrint2.hmp) MD5");
        var both = Godswar.Server.Packets.PacketBuilder.AfterLogin(titanIsles: true, hemlockIsle: true);
        var bothDiff = Enumerable.Range(0, stock.Length).Where(i => stock[i] != both[i]).Select(i => BitConverter.ToInt32(stock, i / 44 * 44 + 4)).Distinct().Order().ToArray();
        Check.True(bothDiff.SequenceEqual([41, 43]), "both open: records 41 and 43");
        ServerRates.ResetToDefaults();
        Check.Equal(stockManifest, Sha(Godswar.Server.Packets.PacketBuilder.AfterLogin()), "default rates: stock manifest");
        ServerRates.Install(ServerRatesSnapshot.Create([KeyValuePair.Create(HemlockIslePolicy.EntryKey, 1m)], 1, DateTimeOffset.UtcNow, "check", "test"));
        try
        {
            Check.Equal(Sha(hemlock), Sha(Godswar.Server.Packets.PacketBuilder.AfterLogin()), "switch 1 (hot): Hemlock manifest");
            Check.True(HemlockIslePolicy.IsOpen && InstanceEntrySwitches.IsOpen(kind), "switch 1 opens the entry");
        }
        finally
        {
            ServerRates.ResetToDefaults();
        }

        // Drops: only the two mini-bosses and the Hydra pay; quantities 1-99; at most 7 extras; nothing off map 43; no
        // Valour Laurels or Aether Crests; the Hydra always pays the box and its key.
        var maxExtras = 0;
        var seen = new HashSet<uint>();
        string[] keys = ["B_normalHI_toad_001", "B_eliteHI_basilisk_001", HemlockIslePolicy.MiniBossKeys[0], HemlockIslePolicy.MiniBossKeys[1], HemlockIslePolicy.BossKey];
        foreach (var key in keys)
        for (var n = 0; n < 400; n++)
        {
            var drops = HemlockIsleLoot.Roll(Mob(43, key, 1), new Guid(n, (short)key.Length, 7, 1, 2, 3, 4, 5, 6, 7, 8));
            maxExtras = Math.Max(maxExtras, drops.Count);
            if (!HemlockIslePolicy.IsBoss(key) && !HemlockIslePolicy.IsMiniBoss(key))
            {
                Check.Equal(0, drops.Count, $"{key}: no code drops");
            }
            if (HemlockIslePolicy.IsMiniBoss(key))
            {
                Check.Equal(2, drops.Count, $"{key}: a gem piece and a dust");
            }
            if (HemlockIslePolicy.IsBoss(key))
            {
                Check.True(drops.Any(static d => d.ItemId == HemlockIsleLoot.RarePandoraBox && d.Quantity == 1) &&
                           drops.Any(static d => d.ItemId == HemlockIsleLoot.PandoraBoxKey && d.Quantity == 1), "Hydra: box + key");
                Check.Equal(2, drops.Count(static d => HemlockIsleLoot.HolyBoxes.Contains(d.ItemId) && d.Quantity == 1), "Hydra: two Holy Box rows of 1");
                Check.Equal(3, drops.Where(static d => HemlockIsleLoot.Level4GemPieces.Contains(d.ItemId)).Sum(static d => d.Quantity), "Hydra: 3 gem pieces");
                Check.Equal(2, drops.Where(static d => HemlockIsleLoot.TalentStones.Contains(d.ItemId)).Sum(static d => d.Quantity), "Hydra: 2 Talent Stones");
                Check.Equal(3, drops.Where(static d => HemlockIsleLoot.Dusts.Contains(d.ItemId)).Sum(static d => d.Quantity), "Hydra: 3 dust");
            }
            foreach (var (item, quantity) in drops)
            {
                Check.True(quantity is >= 1 and <= 99, $"drop quantity {quantity} within 1-99");
                Check.True(item is not (TitanIslesLoot.ValourLaurel or TitanIslesLoot.AetherCrest), "no Laurels or Crests");
                seen.Add(item);
            }
        }
        Check.True(maxExtras <= HemlockIsleLoot.MaximumExtras, $"at most {HemlockIsleLoot.MaximumExtras} code extras on a corpse ({maxExtras})");
        Check.True(seen.IsSupersetOf([4214, 4224, 9021, 9022, 4180, 4181]), "both gem colours, both Holy Boxes and both Talent Stones occur");
        Check.Equal(0, HemlockIsleLoot.Roll(Mob(41, HemlockIslePolicy.BossKey, 1), Guid.NewGuid()).Count, "no Hemlock drops off map 43");
        Check.Equal(0, HemlockIsleLoot.Roll(Mob(43, HemlockIslePolicy.BossKey, 1), Guid.Empty).Count, "no drops without a death id");
        var once = new Guid(12345, 6, 7, 1, 2, 3, 4, 5, 6, 7, 8);
        Check.True(HemlockIsleLoot.Roll(hydra, once).SequenceEqual(HemlockIsleLoot.Roll(hydra, once)), "one death rolls once (same id, same drops)");
        return Task.CompletedTask;
    }
}
