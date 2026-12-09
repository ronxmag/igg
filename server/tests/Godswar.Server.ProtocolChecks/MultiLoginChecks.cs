using System.Reflection;
using Godswar.Server.Application.Accounts;
using Godswar.Server.Application.Characters;
using Godswar.Server.Application.Rates;
using Godswar.Server.Game;
using Godswar.Server.Networking;
using Godswar.Server.State;

namespace Godswar.Server.ProtocolChecks;

// MULTILOGIN (the admin 26 Nov: "allow multiple characters log on at the same time under the same account").
internal static class MultiLoginChecks
{
    public const string Name =
        "MULTILOGIN account session set, per-window fences, same-character newer wins, presence gate, run rule";

    private const int AccountId = 70;
    private const int OtherAccountId = 71;

    public static async Task RunAsync()
    {
        var previousRates = ServerRates.Current;
        try
        {
            CheckRates();
        }
        finally
        {
            ServerRates.Install(previousRates); // later checks must see the rates they had before
        }
        await CheckSingleSessionRuleAsync();
        await CheckSessionSetAsync();
        await CheckPresenceGateAsync();
        await CheckRunRuleAsync();
        await CheckConcurrentWindowsAsync();
        CheckSourceContracts();
    }

    private static ClientSession Session() =>
        new(new ScriptedLegacyByteTransport(), endpointRole: NetworkEndpointRole.Game);

    private static GameCharacter Character(int accountId, int id, string name) => new()
    {
        Id = id,
        AccountId = accountId,
        Name = name,
        Camp = GameDefaults.SpartaCamp,
        CurrentMap = GameDefaults.SpartaCapitalMap
    };

    private static void Install(decimal enabled, decimal maximum) =>
        ServerRates.Install(ServerRatesSnapshot.Create(
            [
                KeyValuePair.Create(MultiLoginRateKeys.Enabled, enabled),
                KeyValuePair.Create(MultiLoginRateKeys.MaximumSessions, maximum)
            ],
            1,
            DateTimeOffset.UtcNow,
            "check",
            "test"));

    private static void CheckRates()
    {
        var enabled = MultiLoginRates.Definitions.Single(d => d.Key == MultiLoginRateKeys.Enabled);
        var maximum = MultiLoginRates.Definitions.Single(d => d.Key == MultiLoginRateKeys.MaximumSessions);
        Check.True(enabled.DefaultValue == 0m && enabled.MinimumValue == 0m && enabled.MaximumValue == 1m &&
                   enabled.Kind == ServerRateKind.Absolute,
            "account.multi_login is a hot on/off row, default 0 (off)");
        Check.True(maximum.DefaultValue == 2m && maximum.MinimumValue == 1m && maximum.MaximumValue == 8m,
            "account.multi_login_max_sessions defaults to 2 windows (1..8)");
        Check.True(ServerRateCatalog.Definitions.Count(d => d.Key.StartsWith("account.multi_login", StringComparison.Ordinal)) == 2,
            "both rows are in the server rates catalogue (seeded at start-up like every rate)");
        Install(0m, 2m);
        CheckFalse(MultiLoginRates.Enabled, "0 = off");
        Install(1m, 9m);
        Check.True(MultiLoginRates.Enabled && MultiLoginRates.MaximumSessions == 8, "1 = on; windows clamp to 8");
        Install(1m, 8m);
        Check.Equal(8, MultiLoginRates.MaximumSessions, "8 windows allowed (W52-DATA)");
        Install(1m, 0m);
        Check.Equal(1, MultiLoginRates.MaximumSessions, "windows clamp to at least 1");
        Install(0m, 2m);
    }

    // Switch 0: the old rule. A login replaces the one other session; with several (switch turned off while two
    // windows played) it replaces all of them.
    private static async Task CheckSingleSessionRuleAsync()
    {
        var registry = new GameSessionRegistry(store: null);
        await using var first = Session();
        await using var second = Session();
        var none = registry.ReplaceAccountSessionAndDetachWorld(AccountId, first);
        Check.True(none.ReplacedSession is null && none.All.Count == 0, "first login replaces nobody");
        var one = registry.ReplaceAccountSessionAndDetachWorld(AccountId, second);
        Check.True(ReferenceEquals(one.ReplacedSession, first) && one.All.Count == 1,
            "second login replaces exactly the first (old rule)");
        CheckFalse(registry.IsCurrentAccountSession(AccountId, first), "the replaced session is no longer current");
        Check.True(registry.IsCurrentAccountSession(AccountId, second), "the newer session is current");
        Check.True(registry.ReplaceAccountSession(AccountId, second) is null, "re-registering the same session is a no-op");

        await using var a = Session();
        await using var b = Session();
        await using var c = Session();
        var multi = new GameSessionRegistry(store: null);
        multi.AdmitAccountSessionAndDetachOverflow(AccountId, a, 4);
        multi.AdmitAccountSessionAndDetachOverflow(AccountId, b, 4);
        var all = multi.ReplaceAccountSessionAndDetachWorld(AccountId, c);
        Check.Equal(2, all.All.Count, "switch turned off: a new login replaces every window of the account");
        Check.True(multi.GetAccountSessions(AccountId).SequenceEqual([c]), "only the new session remains");
    }

    private static async Task CheckSessionSetAsync()
    {
        var registry = new GameSessionRegistry(store: null);
        await using var a = Session();
        await using var b = Session();
        await using var other = Session();
        Check.Equal(0, registry.AdmitAccountSessionAndDetachOverflow(AccountId, a, 2).All.Count, "window 1 admitted");
        Check.Equal(0, registry.AdmitAccountSessionAndDetachOverflow(AccountId, b, 2).All.Count, "window 2 admitted");
        registry.ReplaceAccountSession(OtherAccountId, other);
        Check.True(registry.IsCurrentAccountSession(AccountId, a) && registry.IsCurrentAccountSession(AccountId, b),
            "both windows are current sessions of the account");
        CheckFalse(registry.IsCurrentAccountSession(OtherAccountId, a), "a window is current only for its own account");

        // Fences are per window: generations belong to one character row and are never compared across characters.
        var fenceA = new PlayerOwnershipFence(Guid.NewGuid(), 5);
        var fenceB = new PlayerOwnershipFence(Guid.NewGuid(), 1);
        Check.True(registry.TryBindAccountSessionOwnership(AccountId, a, fenceA), "window 1 binds generation 5");
        Check.True(registry.TryBindAccountSessionOwnership(AccountId, b, fenceB),
            "window 2 binds generation 1 of ANOTHER character (old code compared it with window 1's 5)");
        Check.True(registry.IsCurrentAccountSession(AccountId, a, fenceA) && registry.IsCurrentAccountSession(AccountId, b, fenceB),
            "each window is current with its own fence");
        CheckFalse(registry.IsCurrentAccountSession(AccountId, b, fenceA), "a window is not current with another's fence");
        CheckFalse(registry.TryBindAccountSessionOwnership(AccountId, a, new PlayerOwnershipFence(Guid.NewGuid(), 4)),
            "a window never binds an older generation of its own character");
        Check.True(registry.TryGetAccountSessionOwnership(AccountId, b, out var readB) && readB == fenceB,
            "a window reads back its own fence");

        // 10006: different characters coexist; the same character replaces the older window.
        var charA = Character(AccountId, 701, "Alpha");
        var charB = Character(AccountId, 702, "Beta");
        registry.JoinMap(a, AccountId, charA, WorldObjectIds.ForPlayer(charA.Id));
        registry.JoinMap(b, AccountId, charB, WorldObjectIds.ForPlayer(charB.Id));
        Check.Equal(0, registry.ClaimAccountCharacterAndDetachDuplicates(AccountId, a, charA.Id)!.Value.All.Count,
            "window 1 claims Alpha");
        Check.Equal(0, registry.ClaimAccountCharacterAndDetachDuplicates(AccountId, b, charB.Id)!.Value.All.Count,
            "window 2 claims Beta: no window closes");
        Check.True(registry.GetOtherClaimedAccountCharacters(AccountId, a).SetEquals([charB.Id]),
            "window 1 sees Beta playing in another window");
        Check.True(registry.ClaimAccountCharacterAndDetachDuplicates(AccountId, other, charA.Id) is null,
            "a session of another account cannot claim into this account");

        Check.True(registry.IsCharacterClaimConsistent(AccountId, a, charA.Id) &&
                   !registry.IsCharacterClaimConsistent(AccountId, a, charB.Id) &&
                   !registry.IsCharacterClaimConsistent(AccountId, b, charA.Id),
            "a window may take only the checkpoint of the character it claimed, never one another window holds");

        // Window cap 2: a third login replaces the oldest window (both are in the world, so the oldest overall).
        await using var c = Session();
        var overflow = registry.AdmitAccountSessionAndDetachOverflow(AccountId, c, 2);
        Check.True(overflow.All.Count == 1 && ReferenceEquals(overflow.ReplacedSession, a) && overflow.DetachedWorld is not null,
            "cap reached: the oldest window closes and its world object is detached for removal");
        registry.ReleaseDetachedPlayerWorld(overflow.DetachedWorld!);
        // A fourth login: window c is on the character list (unclaimed), so it goes before b (in the world).
        await using var d = Session();
        var second = registry.AdmitAccountSessionAndDetachOverflow(AccountId, d, 2);
        Check.True(second.All.Count == 1 && ReferenceEquals(second.ReplacedSession, c) && second.DetachedWorld is null,
            "cap reached: a window still on the character list closes before one in the world");

        // The same character in a newer window: newer wins.
        var same = registry.ClaimAccountCharacterAndDetachDuplicates(AccountId, d, charB.Id)!.Value;
        Check.True(same.All.Count == 1 && ReferenceEquals(same.ReplacedSession, b) && same.DetachedWorld is not null,
            "Beta entered in a newer window closes the older one and detaches its world");
        registry.ReleaseDetachedPlayerWorld(same.DetachedWorld!);
        CheckFalse(registry.IsCurrentAccountSession(AccountId, b), "the older Beta window is no longer current");
        Check.True(registry.GetAccountSessions(AccountId).SequenceEqual([d]), "only the newer window remains");

        // Removal: the account stays online while any window is registered.
        await using var e = Session();
        registry.AdmitAccountSessionAndDetachOverflow(AccountId, e, 2);
        Check.True(registry.RemoveAccountSession(AccountId, d), "window removal");
        Check.True(registry.HasAccountSessions(AccountId), "the account is still online in another window");
        CheckFalse(registry.RemoveAccountSession(AccountId, d), "removal is idempotent");
        Check.True(registry.RemoveAccountSession(AccountId, e) && !registry.HasAccountSessions(AccountId),
            "the last window leaves: the account has no session");
    }

    private static async Task CheckPresenceGateAsync()
    {
        var registry = new GameSessionRegistry(store: null);
        var first = await registry.EnterAccountPresenceGateAsync(AccountId);
        var secondTask = registry.EnterAccountPresenceGateAsync(AccountId);
        await Task.Delay(50);
        CheckFalse(secondTask.IsCompleted, "a second presence write of the account waits for the first");
        var otherAccount = await registry.EnterAccountPresenceGateAsync(OtherAccountId).WaitAsync(TimeSpan.FromSeconds(2));
        otherAccount.Dispose();
        first.Dispose();
        (await secondTask.WaitAsync(TimeSpan.FromSeconds(2))).Dispose();
        Check.True(true, "presence writes of one account are serialised, other accounts are not held");
    }

    private static async Task CheckRunRuleAsync()
    {
        var registry = new GameSessionRegistry(store: null);
        await using var leader = Session();
        await using var mate = Session();
        await using var alt = Session();
        var leaderCharacter = Character(80, 801, "Leader");
        var mateCharacter = Character(81, 811, "Mate");
        var altCharacter = Character(80, 802, "LeaderAlt");
        registry.JoinMap(leader, 80, leaderCharacter, WorldObjectIds.ForPlayer(leaderCharacter.Id));
        registry.JoinMap(mate, 81, mateCharacter, WorldObjectIds.ForPlayer(mateCharacter.Id));
        registry.JoinMap(alt, 80, altCharacter, WorldObjectIds.ForPlayer(altCharacter.Id));
        var drop = typeof(GameSessionRegistry).GetMethod("DropSecondCharactersOfAccountLocked",
            BindingFlags.Instance | BindingFlags.NonPublic) ?? throw new InvalidOperationException("drop helper");
        var kept = (int[])drop.Invoke(registry, [new[] { 801, 802, 811 }, "Test", true])!;
        Check.True(kept.SequenceEqual([801, 811]),
            "D1: the party enters without the second character of the leader's account; the others keep their places");
        var unchanged = new[] { 801, 811 };
        Check.True(ReferenceEquals(drop.Invoke(registry, [unchanged, "Test", true]), unchanged),
            "one character per account: the party list is returned untouched (switch off can never differ)");

        // MULTILOGIN-POLICY ml1: with the switch on, characters of one account share the run.
        var previousRates = ServerRates.Current;
        try
        {
            Install(1m, 3m);
            var together = new[] { 801, 802, 811 };
            Check.True(ReferenceEquals(drop.Invoke(registry, [together, "Test", true]), together),
                "ml1: switch 1 = the party enters with both characters of the leader's account");
            Check.True(!GameSessionRegistry.OneCharacterPerAccountPerRun, "ml1: switch 1 lifts one character per account per run");
            Install(0m, 2m);
            Check.True(GameSessionRegistry.OneCharacterPerAccountPerRun, "ml1: switch 0 keeps one character per account per run");
        }
        finally
        {
            ServerRates.Install(previousRates);
        }
    }

    // Many windows of one account logging in, claiming characters and leaving at once: the cap and "one window per
    // character" must hold at every quiet point, and no detached world may be left reserved.
    private static async Task CheckConcurrentWindowsAsync()
    {
        var registry = new GameSessionRegistry(store: null);
        var sessions = Enumerable.Range(0, 24).Select(_ => Session()).ToArray();
        var violations = 0;
        for (var round = 0; round < 20; round++)
        {
            await Task.WhenAll(sessions.Select((session, index) => Task.Run(() =>
            {
                var replacement = registry.AdmitAccountSessionAndDetachOverflow(AccountId, session, 2);
                foreach (var replaced in replacement.All)
                {
                    if (replaced.DetachedWorld is { } world) registry.ReleaseDetachedPlayerWorld(world);
                }
                var claim = registry.ClaimAccountCharacterAndDetachDuplicates(AccountId, session, 900 + index % 3);
                foreach (var replaced in claim?.All ?? [])
                {
                    if (replaced.DetachedWorld is { } world) registry.ReleaseDetachedPlayerWorld(world);
                }
                if (index % 4 == 0) registry.RemoveAccountSession(AccountId, session);
            })));
            var current = registry.GetAccountSessions(AccountId);
            var claims = registry.GetAccountClaims(AccountId);
            if (current.Length > 2 || claims.Length != claims.Distinct().Count()) violations++;
            foreach (var session in current) registry.RemoveAccountSession(AccountId, session);
        }
        foreach (var session in sessions) await session.DisposeAsync();
        Check.Equal(0, violations, "concurrent logins, claims and removals never exceed the cap or share a character");
    }

    private static void CheckSourceContracts()
    {
        var root = FindServerRoot();
        string Src(string rel) => File.ReadAllText(Path.Combine(root, "src", "Godswar.Server", rel.Replace('/', Path.DirectorySeparatorChar)));
        var login = Src("Game/GameClientHandler.LoginWorldEntry.cs");
        Check.True(login.Contains("var replacement = MultiLoginActive", StringComparison.Ordinal) &&
                   login.Contains(": _registry.ReplaceAccountSessionAndDetachWorld(", StringComparison.Ordinal),
            "7000 login: switch off keeps the old replace-all rule; on admits a window");
        Check.True(login.Contains("await MarkAccountOnlineForSessionAsync(cancellationToken);", StringComparison.Ordinal),
            "H1: online is marked under the account's presence gate");
        var claim = login.IndexOf("await ClaimEnteringCharacterAsync(cancellationToken);", StringComparison.Ordinal);
        Check.True(claim > login.IndexOf("SelectCharacterForEntryAsync(enterPacket, cancellationToken);", StringComparison.Ordinal) &&
                   claim < login.IndexOf("RefreshCharacterSnapshotAsync(\n                    \"enter\"", StringComparison.Ordinal) &&
                   login.Contains("switched |= claimed.Value;", StringComparison.Ordinal),
            "10006: the named character is claimed before the entry snapshot, and read again when an older window held it");
        Check.True(login.Contains("IsLifecycleBlockedByOtherWindow(\"create\")", StringComparison.Ordinal) &&
                   login.Contains("IsLifecycleBlockedByOtherWindow(\"delete\")", StringComparison.Ordinal),
            "no create or delete while another window of the account is in the world");
        var teardown = Src("Game/GameClientHandler.cs");
        Check.True(teardown.Contains("_registry.MarkSessionCheckpointFinalized(_session);", StringComparison.Ordinal) &&
                   teardown.Contains("await MarkAccountOfflineAfterSessionAsync();", StringComparison.Ordinal),
            "H1: offline only after the last window; a newer same-character window waits for the final checkpoint");
        var window = Src("Game/GameClientHandler.MultiLogin.cs");
        Check.True(window.Contains("_playerCoordination is null &&", StringComparison.Ordinal) &&
                   window.Contains("!_session.IsSecure &&", StringComparison.Ordinal) &&
                   window.Contains("_session.GatewayWorldAdmission is null;", StringComparison.Ordinal),
            "the switch counts as off on secure transport, gateway and Redis coordination");
        Check.True(window.Contains("if (_registry.HasAccountSessions(account.Id))", StringComparison.Ordinal),
            "H1: a closing window leaves login_status set while the account has another window");
        var expiry = Src("Infrastructure/Inventory/ItemExpiryRuntime.cs");
        Check.True(expiry.Contains("cb.account_id = @owner AND cb.id <> ALL(@skip)", StringComparison.Ordinal) &&
                   expiry.Contains("cb.id = @character AND cb.account_id = @owner)", StringComparison.Ordinal),
            "H2: the login purge skips characters claimed by another window; the entering character is purged at entry");
        Check.True(Src("Game/GameClientHandler.CharacterSnapshot.cs")
                .Contains("skipCharacterIds: MultiLoginActive", StringComparison.Ordinal),
            "H2: the account-wide purge is unchanged with the switch off");
        Check.True(Src("Game/GameSessionRegistry.LegacyInstanceEntry.cs").Contains("DropSecondCharactersOfAccountLocked(", StringComparison.Ordinal) &&
                   Src("Game/GameSessionRegistry.MedusaInstanceEntry.cs").Contains("DropSecondCharactersOfAccountLocked(characterIds, \"Medusa\")", StringComparison.Ordinal) &&
                   Src("Game/GameSessionRegistry.MapTransfers.cs").Contains("!MayEnterRunForAccount(existing, target) ||", StringComparison.Ordinal) &&
                   Src("Game/GameSessionRegistry.InstanceInvitation.cs").Contains("HasOtherAccountCharacterInRunLocked(invitee.AccountId", StringComparison.Ordinal) &&
                   Src("Game/GameSessionRegistry.WonderlandRun.cs").Contains("HasOtherAccountCharacterInRunLocked(context.AccountId", StringComparison.Ordinal),
            "H3/H4: one character per account per run at party entry, Medusa, invitation, Wonderland late entry and transfer");
        var ban = Src("Game/GameClientHandler.OperatorCommands.cs");
        Check.True(ban.Contains("_registry.FindOnlineAccountSessions(character.AccountId)", StringComparison.Ordinal) &&
                   ban.Contains(".Concat(_registry.GetAccountSessions(character.AccountId))", StringComparison.Ordinal),
            "H5: /ban closes every window of the account, character list included");
        Check.True(Src("Game/GameClientHandler.CharacterCheckpoints.cs")
                .Contains("if (!_registry.IsCharacterClaimConsistent(accountId, _session, characterId))", StringComparison.Ordinal),
            "the checkpoint is only taken for the character this window claimed, never one held by another window");
        Check.True(window.Contains("IsAccountBlockedAsync(", StringComparison.Ordinal),
            "H5: a ban is checked again at 10006 when several windows are allowed");
        Check.True(Src("Game/GameClientHandler.QuestRequirements.cs").Contains("victim.AccountId == killer.AccountId", StringComparison.Ordinal),
            "D4: no PvP credit for killing another character of the same account");
        // MULTILOGIN-POLICY ml1/ml2/ml4: each same-account rule is lifted only by account.multi_login = 1.
        const string gate = "MultiLoginRates.Enabled";
        Check.True(Src("Game/GameClientHandler.QuestRequirements.cs").Contains("!Godswar.Server.Application.Accounts." + gate + ")", StringComparison.Ordinal),
            "ml4: PvP credit for a same-account victim only with the switch on");
        Check.True(Src("Game/GameClientHandler.FactionPvp.cs").Contains("sameAccountCounts: Godswar.Server.Application.Accounts." + gate, StringComparison.Ordinal),
            "ml4: kill Honor counts a same-account victim only with the switch on");
        Check.True(Src("Game/GameClientHandler.Mentor.cs").Contains("target.AccountId == master.AccountId && !Godswar.Server.Application.Accounts." + gate, StringComparison.Ordinal) &&
                   Src("Game/GameClientHandler.Mentor.cs").Contains("master.AccountId == apprentice.AccountId && !Godswar.Server.Application.Accounts." + gate, StringComparison.Ordinal) &&
                   Src("Game/ScriptedNpcDialogueCatalog.Marriage.cs").Contains("partner.AccountId == me.AccountId && !Godswar.Server.Application.Accounts." + gate, StringComparison.Ordinal),
            "ml2: mentor and engagement between characters of one account only with the switch on");
        foreach (var contract in new[] { "WonderlandTitleContracts.cs", "AtlantisCompletionRewardContracts.cs",
                     "HarborAttackCompletionRewards.cs" })
        {
            Check.True(!Src("Application/WorldInstances/" + contract).Contains("AccountId).Distinct()", StringComparison.Ordinal),
                $"ml1: {contract} settles a roster of distinct characters (accounts are admission's rule, so a run admitted with the switch on still settles after it is turned off)");
        }
        foreach (var contract in new[] { "MedusaTitleAwardContracts.cs", "PartyAdmissionLease.cs" })
        {
            Check.True(Src("Application/WorldInstances/" + contract).Contains("Godswar.Server.Application.Accounts." + gate, StringComparison.Ordinal),
                $"ml1: {contract} (durable Medusa path, not live) accepts two characters of one account only with the switch on");
        }
        Check.True(Src("Infrastructure/WorldInstances/PostgresWonderlandChestClaimStore.BossReads.cs").Contains("\"perCharacter\", Godswar.Server.Application.Accounts." + gate, StringComparison.Ordinal),
            "ml1: Wonderland boss sacks per character with the switch on (a deleted character's claim still blocks)");
        Check.True(Src("Game/GameClientHandler.Mentor.cs").Contains("target.AccountId == master.AccountId", StringComparison.Ordinal) &&
                   Src("Game/ScriptedNpcDialogueCatalog.Marriage.cs").Contains("partner.AccountId == me.AccountId", StringComparison.Ordinal),
            "D2: no mentor bond or engagement between characters of one account");
        var list = Src("Game/GameClientHandler.MultiCharacter.cs");
        Check.True(!list.Contains("OrderRosterForThisWindow", StringComparison.Ordinal) &&
                   list.Contains("MultiLoginActive ? _registry.GetOtherClaimedAccountCharacters(account.Id, _session) : null", StringComparison.Ordinal) &&
                   list.Contains("PacketBuilder.RoleListFull(ordered, records, online)", StringComparison.Ordinal) &&
                   list.Contains("PacketBuilder.RoleList(ordered, CharacterSlotLimits.StockClientListRecords, online)", StringComparison.Ordinal),
            "ml7: strict creation order; characters in another window are flagged in the role list (switch on only)");
        Check.True(Src("Game/GameSessionRegistry.HostileSkillCooldowns.cs").Contains("registered.Find(session) is null", StringComparison.Ordinal),
            "the cooldown owner lookup accepts any window of the account");
    }

    private static void CheckFalse(bool condition, string description) => Check.True(!condition, description);

    private static string FindServerRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "GodswarServer.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("server root not found");
    }
}
