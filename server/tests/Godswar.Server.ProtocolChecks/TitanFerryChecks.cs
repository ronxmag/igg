using Godswar.Server.Application.Commands;
using Godswar.Server.Application.Rates;
using Godswar.Server.Application.WorldInstances;
using Godswar.Server.Domain.World.Content;
using Godswar.Server.Domain.World.Instances;

namespace Godswar.Server.ProtocolChecks;

// TITAN-FERRY (the admin 27 Nov): the Titan Ferryman's prices (hot rates), destination rule, roster actor and contract.
internal static class TitanFerryChecks
{
    public const string CheckName = "TITAN-FERRY: prices are hot rates, furthest-isle rule with the seal cap, one actor on map 41, request contract";

    public static Task RunAsync()
    {
        ServerRates.ResetToDefaults();
        try
        {
            // Defaults: twice the Wonderland Blackmarket (5,000 / 6,000 / 8,000), switch off until the client has his texts.
            Check.Equal(10_000, TitanFerryPolicy.Cost(121), "plain crossing 10,000");
            Check.Equal(12_000, TitanFerryPolicy.Cost(122), "crossing with full HP 12,000");
            Check.Equal(16_000, TitanFerryPolicy.Cost(123), "crossing with full HP and MP 16,000");
            Check.Equal(0, TitanFerryPolicy.Cost(59), "any other function costs nothing (is refused)");
            Check.True(!TitanFerryPolicy.IsEnabled, "the Ferryman is off by default (on with the client that has his button texts)");
            Check.True(TitanFerryPolicy.Functions.SequenceEqual([121, 122, 123]), "the Ferryman's three client functions");
            foreach (var key in new[] { TitanFerryPolicy.SwitchKey, TitanFerryPolicy.PlainKey, TitanFerryPolicy.HpKey, TitanFerryPolicy.HpMpKey })
            {
                Check.True(TitanFerryPolicy.Definitions.Any(d => d.Key == key) && ServerRateCatalog.Get(key).Key == key, $"{key} is a catalogued hot rate");
            }

            // Prices follow the hot rates, clamped to a positive amount.
            ServerRates.Install(ServerRatesSnapshot.Create([
                KeyValuePair.Create(TitanFerryPolicy.PlainKey, 25_000m),
                KeyValuePair.Create(TitanFerryPolicy.HpKey, 30_000m),
                KeyValuePair.Create(TitanFerryPolicy.HpMpKey, 40_000m)], 1, DateTimeOffset.UtcNow, "check", "test"));
            Check.Equal(25_000, TitanFerryPolicy.Cost(121), "plain crossing follows the rate");
            Check.Equal(40_000, TitanFerryPolicy.Cost(123), "full HP and MP follows the rate");
            Check.True(TitanFerryPolicy.PriceLine(25_000, 30_000, 40_000).Contains("25,000") && TitanFerryPolicy.PriceLine(1_000_000, 1_000_000, 1_000_000).Length <= 106,
                "the price line shows the live prices and fits a centred line");

            // The destination: the furthest isle reached, capped at Isle 8 until the seal is broken, never past a reached isle.
            Check.Equal(1, TitanFerryPolicy.TargetIsle(1, false), "nothing reached beyond Isle 1");
            Check.Equal(5, TitanFerryPolicy.TargetIsle(5, false), "furthest reached is the target");
            Check.Equal(8, TitanFerryPolicy.TargetIsle(8, false), "Isle 8 before the seal breaks");
            Check.Equal(8, TitanFerryPolicy.TargetIsle(9, false), "Isle 9 is refused while the seal holds");
            Check.Equal(9, TitanFerryPolicy.TargetIsle(9, true), "Isle 9 once the three lords are dead");
            Check.Equal(3, TitanFerryPolicy.TargetIsle(3, true), "an open seal never skips ahead of what was reached");

            // The actor: one Ferryman on map 41 beside the Isle 1 landing; nothing elsewhere; never a duplicate id.
            ServerRates.ResetToDefaults();
            Check.Equal(0, TitanFerryPolicy.AddNpcs(41, []).Count, "default (off): no Ferryman until the client has his texts");
            ServerRates.Install(ServerRatesSnapshot.Create([KeyValuePair.Create(TitanFerryPolicy.SwitchKey, 1m)], 3, DateTimeOffset.UtcNow, "check", "test"));
            var ferryman = TitanFerryPolicy.Ferryman();
            Check.True(TitanFerryPolicy.IsFerry(ferryman), "the Ferryman is recognised");
            Check.Equal((short)41, ferryman.MapId, "on map 41");
            Check.True(Math.Abs(ferryman.X - TitanIslesPolicy.Arrival.X) <= 8f && Math.Abs(ferryman.Z - TitanIslesPolicy.Arrival.Z) <= 8f,
                "within the interaction radius of the arrival point");
            Check.Equal(1, TitanFerryPolicy.AddNpcs(41, []).Count, "map 41 gets the Ferryman");
            Check.Equal(0, TitanFerryPolicy.AddNpcs(30, []).Count, "no other map does");
            Check.Equal(0, TitanFerryPolicy.AddNpcs(207, []).Count, "not the Wonderland");
            Check.Equal(1, TitanFerryPolicy.AddNpcs(41, [ferryman]).Count, "an id already taken is never duplicated");
            Check.True(!TitanFerryPolicy.IsFerry(ferryman with { ObjectId = ferryman.ObjectId + 1 }), "a look-alike with another id is not the Ferryman");
            ServerRates.Install(ServerRatesSnapshot.Create([KeyValuePair.Create(TitanFerryPolicy.SwitchKey, 0m)], 2, DateTimeOffset.UtcNow, "check", "test"));
            Check.Equal(0, TitanFerryPolicy.AddNpcs(41, []).Count, "switch off: no Ferryman");

            // The request contract: a crossing is for Isle 2-9 with one of the three functions and a positive price.
            var realm = new RealmId(1);
            var good = new Godswar.Server.Application.WorldInstances.TitanFerryRequest(Guid.NewGuid(),
                new CommandSubject(1, 2), new Godswar.Server.Application.Characters.PlayerOwnershipFence(Guid.NewGuid(), 1), realm, new WorldInstanceId(Guid.NewGuid()), 5, 122, 12_000);
            Check.True(good.IsValid, "a well-formed request is valid");
            Check.True(!(good with { TargetIsle = 1 }).IsValid, "Isle 1 is never a destination");
            Check.True(!(good with { Function = 59 }).IsValid, "a Wonderland Blackmarket function is refused");
            Check.True(!(good with { Cost = 0 }).IsValid, "a free crossing is refused");
        }
        finally
        {
            ServerRates.ResetToDefaults();
        }
        return Task.CompletedTask;
    }
}
