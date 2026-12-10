using Godswar.Server.Application.Gates;
using Godswar.Server.Application.North;
using Godswar.Server.Application.Rates;

namespace Godswar.Server.ProtocolChecks;

// DELPHI-THEBES (the admin 26 Nov): the Delphi Forest (161,226) and Thebes (-172,-224) portal rings, Thebes -> Delphi Lv140+.
internal static class DelphiThebesPortalChecks
{
    public const string CheckName = "DELPHI-THEBES portal rings: off by default, pair, Lv140 gate, no bounce-back";

    public static Task RunAsync()
    {
        var rate = ServerRateCatalog.Get(DelphiThebesPortals.SwitchKey);
        Check.Equal(0m, rate.DefaultValue, "the switch is off by default (data step 25 turns it on)");
        Check.Equal(1m, rate.MaximumValue, "a 0/1 switch");

        var gate = GateCatalog.Find(DelphiThebesPortals.GateKey);
        Check.True(gate is not null, "the Thebes ring has its own gate (not transport.delphi)");
        Check.Equal(140, gate!.CompiledMinimum, "Lv140 and above");
        Check.Equal(135, GateCatalog.Find("transport.delphi")!.CompiledMinimum, "the Transporter's Delphi gate is unchanged");

        Check.True(DelphiThebesPortals.TryResolve(20, 161f, 232f, 161f, 220f, 6f, out var toThebes) &&
            toThebes.TargetMapId == 9 && toThebes.MinimumLevel == 1, "walking across the Delphi Forest ring goes to Thebes");
        Check.True(DelphiThebesPortals.TryResolve(9, -180f, -224f, -170f, -224f, 6f, out var toDelphi) &&
            toDelphi.TargetMapId == 20 && toDelphi.MinimumLevel == 140, "the Thebes ring goes to Delphi Forest at 140");
        Check.True(!DelphiThebesPortals.TryResolve(9, 161f, 232f, 161f, 220f, 6f, out _), "a ring only works on its own map");
        Check.True(!DelphiThebesPortals.TryResolve(20, 100f, 100f, 101f, 101f, 6f, out _), "far away: nothing");

        foreach (var portal in DelphiThebesPortals.Portals)
        {
            var back = DelphiThebesPortals.Portals.Single(p => p.MapId == portal.TargetMapId);
            var distance = Math.Sqrt(Math.Pow(portal.ArrivalX - back.X, 2) + Math.Pow(portal.ArrivalZ - back.Z, 2));
            Check.True(distance > 6.0 + 2.0, $"{portal.Name} arrival is {distance:0.0} units from the return ring (outside the trigger)");
            Check.True(!DelphiThebesPortals.TryResolve(back.MapId, portal.ArrivalX, portal.ArrivalZ, portal.ArrivalX,
                portal.ArrivalZ, 6f, out _), $"standing on the {portal.Name} arrival does not trigger the return ring");
        }

        var calendar = Godswar.Server.Application.Realms.RealmCalendar.CreateForTesting(Godswar.Server.Domain.World.Instances.RealmId.Tempest);
        Check.Equal(DelphiThebesPortals.IsEnabled,
            GateSchedules.IsOpen(DelphiThebesPortals.GateKey, calendar, DateTimeOffset.UtcNow),
            "the Gates page shows the ring open exactly when the switch is on (no editor row)");
        Check.Equal("Transporter", gate.Group, "listed with the Transporter gates");
        Check.Equal(NorthRateDefinitions.NorthCategory, rate.Category, "the switch sits with the North maps rates");
        Check.True(DelphiThebesPortals.LevelNote(140).Contains("140", StringComparison.Ordinal), "the refusal names the level");
        return Task.CompletedTask;
    }
}
