using System.Reflection;
using Godswar.Server.Game;
using Godswar.Server.Networking;
using Godswar.Server.State;

namespace Godswar.Server.ProtocolChecks;

// TIMED-ITEMS (the admin, 8 Dec 2026): Chat Bubble 1/2, Olive Branch, Hermes Hood and Cypress Leave run on wall-clock time
// from use. Olive Branch peace is restored at world entry with the time left; the Cypress Leave mask re-announces the
// wearer when it runs out (its timer joined at session end like the W14 hood timer); one info line lists what runs.
internal static partial class GameHandlerCheckpointLifecycleChecks
{
    internal const string TimedItemsCheckName =
        "TIMED-ITEMS wall-clock effects: Olive Branch restore, Cypress Leave expiry, time-left line";

    private static readonly FieldInfo MaskExpiryTaskField = RequiredField("_maskExpiryTask");
    private static readonly MethodInfo ScheduleMaskExpiryMethod = RequiredMethod("ScheduleMaskExpiry");
    private static readonly MethodInfo StopMaskExpiryMethod = RequiredMethod("StopMaskExpiryAsync");

    internal static async Task RunTimedItemsAsync()
    {
        CheckPeaceDefinitions();
        CheckPeaceRestorePlan();
        CheckTimeLeftLine();
        CheckMaskExpiry();
        await CheckMaskTimerJoinedBeforeGateDisposalAsync();
        await CheckMaskTimerReannouncesAtExpiryAsync();
    }

    private static void CheckPeaceDefinitions()
    {
        Check.True(StatusItemPolicy.TryGetPeace(4120, out var hour) && hour.Duration == TimeSpan.FromHours(1) &&
                   hour.StatusId == 650 && hour.Kind == 80,
            "TIMED-ITEMS: Olive Branch 4120 is status 650 kind 80 for one hour (item text)");
        foreach (var (item, status, kind) in new[] { (4541u, 650u, 80), (4542u, 651u, 81), (4543u, 652u, 82) })
        {
            Check.True(StatusItemPolicy.TryGetPeace(item, out var half) && half.Duration == TimeSpan.FromMinutes(30) &&
                       half.StatusId == status && half.Kind == kind,
                $"TIMED-ITEMS: Olive Branch {item} is status {status} kind {kind} for 30 minutes");
        }
        Check.True(!StatusItemPolicy.TryGetPeace(4511, out _) && !StatusItemPolicy.TryGetPeace(4013, out _),
            "TIMED-ITEMS: only the four Olive Branches restore as peace");
    }

    private static void CheckPeaceRestorePlan()
    {
        var now = new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);
        var plan = GameClientHandler.PlanPeaceRestore(
        [
            (4120u, now.AddMinutes(37)),   // used 23 minutes ago, the relog came during them
            (4542u, now.AddSeconds(-5)),   // ran out while offline
            (4543u, now.AddMinutes(90)),   // tampered or future row: never longer than one branch
            (4511u, now.AddMinutes(10))    // not a peace item
        ], now);
        Check.Equal(2, plan.Count, "TIMED-ITEMS: only running peace rows are restored");
        Check.True(plan[0].Definition.StatusId == 650 && plan[0].Definition.Duration == TimeSpan.FromMinutes(37) &&
                   plan[0].Until == now.AddMinutes(37),
            "TIMED-ITEMS: a relog 23 minutes into an hour gets 37 minutes of peace, not a fresh hour");
        Check.True(plan[1].Definition.StatusId == 652 && plan[1].Definition.Duration == TimeSpan.FromMinutes(30) &&
                   plan[1].Until == now.AddMinutes(30),
            "TIMED-ITEMS: a stored peace never outlasts one branch");
        Check.Equal(0, GameClientHandler.PlanPeaceRestore([(4120u, now.AddMilliseconds(400))], now).Count,
            "TIMED-ITEMS: under a second left is not restored");
        var battlefield = GameClientHandler.PlanPeaceRestore([(4120u, now.AddMinutes(20)), (4542u, now.AddMinutes(20))], now,
            itemId => StatusItemPolicy.PeaceAllowedOn(itemId, mapId: 16, dungeon: false));
        Check.True(battlefield.Count == 1 && battlefield[0].Definition.StatusId == 650,
            "TIMED-ITEMS: entering a map where a branch does not work (4542 on Derveni) does not bring its peace back");
        Check.Equal(0, GameClientHandler.PlanPeaceRestore([(4120u, now.AddMinutes(20))], now,
                itemId => StatusItemPolicy.PeaceAllowedOn(itemId, mapId: 38, dungeon: false)).Count,
            "TIMED-ITEMS: no peace restored on the battlefield (map 38), as on use");
    }

    private static void CheckTimeLeftLine()
    {
        Check.Equal("1m", GameClientHandler.TimeLeft(TimeSpan.FromSeconds(5)), "TIMED-ITEMS: seconds round up to 1m");
        Check.Equal("30m", GameClientHandler.TimeLeft(TimeSpan.FromMinutes(30)), "TIMED-ITEMS: minutes");
        Check.Equal("2h 05m", GameClientHandler.TimeLeft(TimeSpan.FromMinutes(124.5)), "TIMED-ITEMS: hours and minutes");
        Check.Equal("7d 0h", GameClientHandler.TimeLeft(TimeSpan.FromDays(7)), "TIMED-ITEMS: days");
        Check.Equal("Still running: Hermes Hood 21m, Olive Branch 1h 00m",
            GameClientHandler.TimedEffectsLine([("Hermes Hood", TimeSpan.FromMinutes(21)),
                ("Chat bubble", TimeSpan.Zero), ("Olive Branch", TimeSpan.FromMinutes(60))]),
            "TIMED-ITEMS: one line, effects that ran out left off");
        Check.True(GameClientHandler.TimedEffectsLine([]) is null, "TIMED-ITEMS: nothing running, no line");
    }

    private static void CheckMaskExpiry()
    {
        const int id = 914_140;
        MaskedNames.Set(id, DateTimeOffset.UtcNow.AddHours(2));
        Check.True(MaskedNames.TryGetExpiry(id, out var until) && until > DateTimeOffset.UtcNow.AddMinutes(119),
            "TIMED-ITEMS: a mask reports when it runs out");
        MaskedNames.Set(id, DateTimeOffset.UtcNow.AddSeconds(-1));
        Check.True(!MaskedNames.TryGetExpiry(id, out _) && !MaskedNames.IsMasked(id),
            "TIMED-ITEMS: a mask past its time is over");
    }

    // The W14 rule for the new timer: a mask running at logout ends without touching the disposed state gate.
    private static async Task CheckMaskTimerJoinedBeforeGateDisposalAsync()
    {
        var snapshot = CharacterSnapshotContractChecks.CreateValidSnapshot();
        var character = CharacterLoadSnapshotHydrator.Hydrate(snapshot)!.Character!;
        await using var session = new ClientSession(new ScriptedLegacyByteTransport(), endpointRole: NetworkEndpointRole.Game);
        var handler = CreateHandler(session, new RejectingSnapshotReader(), characterCheckpoints: null);
        InstallIdentity(handler, snapshot.AccountId, character);
        var gate = (SemaphoreSlim)CharacterStateGateField.GetValue(handler)!;
        try
        {
            var output = await CaptureConsoleAsync(async () =>
            {
                await gate.WaitAsync();
                MaskedNames.Set(character.Id, DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(20));
                Invoke(ScheduleMaskExpiryMethod, handler, CancellationToken.None);
                var timer = (Task?)MaskExpiryTaskField.GetValue(handler);
                Check.True(timer is not null, "TIMED-ITEMS: the mask timer task is tracked");
                await Task.Delay(TimeSpan.FromMilliseconds(1_400));
                Check.True(!timer!.IsCompleted, "TIMED-ITEMS fixture: the mask timer is blocked on the state gate");

                await InvokeAsync(StopMaskExpiryMethod, handler);
                Check.True(timer.IsCompleted, "TIMED-ITEMS: session end joins the mask timer");
                Check.True(MaskExpiryTaskField.GetValue(handler) is null, "TIMED-ITEMS: session end forgets the mask timer");
                gate.Release();
                gate.Dispose();
                await Task.Delay(TimeSpan.FromMilliseconds(300));
            });
            Check.True(!output.Contains("expiry refresh failed", StringComparison.Ordinal),
                "TIMED-ITEMS: a mask running at logout ends without an ObjectDisposedException");
        }
        finally
        {
            MaskedNames.Set(character.Id, DateTimeOffset.MinValue);
        }
    }

    // Before TIMED-ITEMS nothing ran at the end of the 2 hours, so viewers kept "Masked Man" until a re-spawn.
    private static async Task CheckMaskTimerReannouncesAtExpiryAsync()
    {
        var snapshot = CharacterSnapshotContractChecks.CreateValidSnapshot();
        var character = CharacterLoadSnapshotHydrator.Hydrate(snapshot)!.Character!;
        await using var session = new ClientSession(new ScriptedLegacyByteTransport(), endpointRole: NetworkEndpointRole.Game);
        var handler = CreateHandler(session, new RejectingSnapshotReader(), characterCheckpoints: null);
        InstallIdentity(handler, snapshot.AccountId, character);
        try
        {
            var output = await CaptureConsoleAsync(async () =>
            {
                MaskedNames.Set(character.Id, DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(20));
                Invoke(ScheduleMaskExpiryMethod, handler, CancellationToken.None);
                var timer = (Task?)MaskExpiryTaskField.GetValue(handler);
                await timer!.WaitAsync(TimeSpan.FromSeconds(5));
                await InvokeAsync(StopMaskExpiryMethod, handler);
            });
            Check.True(output.Contains($"[cypress-leave] expired character={character.Name}", StringComparison.Ordinal),
                "TIMED-ITEMS: the mask timer re-announces the wearer when the mask runs out");
            // This fixture never joined a world, so the map broadcast itself reports that; any other fault fails.
            // The real re-announce to a viewer is in docs/evidence/timed-items (rig run).
            Check.True(output.Split('\n').Where(l => l.Contains("expiry refresh failed", StringComparison.Ordinal))
                    .All(l => l.Contains("has not joined a world", StringComparison.Ordinal)),
                "TIMED-ITEMS: the expiry re-announce reaches the map broadcast: " + output.Trim());
        }
        finally
        {
            MaskedNames.Set(character.Id, DateTimeOffset.MinValue);
        }
    }
}
