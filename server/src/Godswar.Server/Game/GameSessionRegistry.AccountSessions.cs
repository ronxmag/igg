using System.Collections.Concurrent;
using System.Collections.Immutable;
using Godswar.Server.Application.Characters;
using Godswar.Server.Networking;

namespace Godswar.Server.Game;

// MULTILOGIN (the admin 26 Nov: "allow multiple characters log on at the same time under the same account"): the account
// session registry holds a small SET of sessions per account instead of one. Each session keeps its own ownership
// fence and the character it claimed at 10006, so "is this session still current" (IsCurrentAccountSession, ~90 call
// sites) keeps its meaning: the session is registered for that account and, when asked, its own fence matches.
// With account.multi_login = 0 every set holds exactly one session (a new login replaces all others), as before.
internal sealed partial class GameSessionRegistry
{
    private readonly ConcurrentDictionary<int, AccountSessionSet>
        _accountSessions = [];
    private readonly Dictionary<int, CheckpointOwnershipGate>
        _checkpointOwnershipGates = [];
    private readonly Dictionary<int, CheckpointOwnershipGate>
        _accountPresenceGates = [];
    private long _accountSessionSequence;

    public ClientSession? ReplaceAccountSession(
        int accountId,
        ClientSession session)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(accountId);
        ArgumentNullException.ThrowIfNull(session);
        session.RegisterEgressTerminalObserver(RemoveEgressTerminalSession);

        lock (_gate)
        {
            return ReplaceAccountSessionLocked(
                accountId,
                session);
        }
    }

    private void RemoveEgressTerminalSession(ClientSession session)
    {
        try
        {
            Remove(session);
        }
        catch
        {
            // Session routing already rejects the terminal epoch. The normal
            // connection owner retains its idempotent removal fallback.
        }
    }

    /// <summary>
    /// The old single-session rule: this session becomes the account's only session. Every other session of the
    /// account loses its world membership here (detached for the caller to publish) and must be disconnected.
    /// </summary>
    internal AccountSessionReplacement
        ReplaceAccountSessionAndDetachWorld(
            int accountId,
            ClientSession session)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(accountId);
        ArgumentNullException.ThrowIfNull(session);
        session.RegisterEgressTerminalObserver(RemoveEgressTerminalSession);

        var replaced = new List<ReplacedAccountSession>();
        while (true)
        {
            _accountSessions.TryGetValue(accountId, out var observed);
            var victim = observed?.Entries
                .Where(entry => !ReferenceEquals(entry.Session, session))
                .OrderByDescending(entry => entry.Sequence)
                .Select(entry => entry.Session)
                .FirstOrDefault();
            if (victim is null)
            {
                lock (_gate)
                {
                    _accountSessions.TryGetValue(accountId, out var current);
                    if (!ReferenceEquals(current, observed))
                    {
                        continue;
                    }

                    ReplaceAccountSessionLocked(accountId, session);
                }

                return AccountSessionReplacement.From(replaced);
            }

            if (TryDetachVictim(accountId, observed!, victim, replaced))
            {
                continue;
            }
        }
    }

    /// <summary>
    /// MULTILOGIN (switch on): adds this session to the account's set without replacing anyone, unless the account
    /// already holds <paramref name="maximumSessions"/>. Then newer wins: the oldest session that has not claimed a
    /// character (character select, or a crashed client whose socket has not timed out yet) goes first, otherwise the
    /// oldest in the world. A player is never locked out.
    /// </summary>
    internal AccountSessionReplacement
        AdmitAccountSessionAndDetachOverflow(
            int accountId,
            ClientSession session,
            int maximumSessions)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(accountId);
        ArgumentNullException.ThrowIfNull(session);
        maximumSessions = Math.Max(1, maximumSessions);
        session.RegisterEgressTerminalObserver(RemoveEgressTerminalSession);

        var replaced = new List<ReplacedAccountSession>();
        while (true)
        {
            _accountSessions.TryGetValue(accountId, out var observed);
            var others = observed?.Entries
                .Where(entry => !ReferenceEquals(entry.Session, session))
                .ToArray() ?? [];
            if (others.Length < maximumSessions)
            {
                lock (_gate)
                {
                    _accountSessions.TryGetValue(accountId, out var current);
                    if (!ReferenceEquals(current, observed))
                    {
                        continue;
                    }

                    AddAccountSessionLocked(accountId, session);
                }

                return AccountSessionReplacement.From(replaced);
            }

            var victim = others
                .OrderBy(entry => entry.ClaimedCharacterId > 0 ? 1 : 0)
                .ThenBy(entry => entry.Sequence)
                .First()
                .Session;
            if (TryDetachVictim(accountId, observed!, victim, replaced))
            {
                continue;
            }
        }
    }

    /// <summary>
    /// 10006 named a character: this session claims it. Any other session of the account that claimed the SAME
    /// character is replaced (newer wins) and returned for the caller to disconnect; other characters are untouched.
    /// Returns null when this session is no longer one of the account's sessions.
    /// </summary>
    internal AccountSessionReplacement?
        ClaimAccountCharacterAndDetachDuplicates(
            int accountId,
            ClientSession session,
            int characterId)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(accountId);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(characterId);

        var replaced = new List<ReplacedAccountSession>();
        while (true)
        {
            if (!_accountSessions.TryGetValue(accountId, out var observed) ||
                observed.Find(session) is null)
            {
                return null;
            }

            var victim = observed.Entries
                .Where(entry =>
                    !ReferenceEquals(entry.Session, session) &&
                    entry.ClaimedCharacterId == characterId)
                .Select(entry => entry.Session)
                .FirstOrDefault();
            if (victim is null)
            {
                var own = observed.Find(session)!;
                if (own.ClaimedCharacterId == characterId)
                {
                    return AccountSessionReplacement.From(replaced);
                }

                var updated = observed.With(own with { ClaimedCharacterId = characterId });
                if (_accountSessions.TryUpdate(accountId, updated, observed))
                {
                    return AccountSessionReplacement.From(replaced);
                }

                continue;
            }

            if (TryDetachVictim(accountId, observed, victim, replaced))
            {
                continue;
            }
        }
    }

    // One victim per call. If a detach throws, the windows already detached by this replacement must not leak: they are
    // disconnected here and their reserved world object ids released before the exception continues.
    private bool TryDetachVictim(
        int accountId,
        AccountSessionSet observed,
        ClientSession victim,
        List<ReplacedAccountSession> replaced)
    {
        try
        {
            if (TryDetachAccountSession(accountId, observed, victim, out var detached))
            {
                replaced.Add(new ReplacedAccountSession(victim, detached));
                return true;
            }

            return false;
        }
        catch
        {
            foreach (var earlier in replaced)
            {
                earlier.Session.Disconnect();
                if (earlier.DetachedWorld is { } world)
                {
                    ReleaseDetachedPlayerWorld(world);
                }
            }

            throw;
        }
    }

    // Detaches one session's world membership (under its membership mutation, like the old replacement) and drops
    // it from the account's set. False when the set changed meanwhile: the caller observes again.
    private bool TryDetachAccountSession(
        int accountId,
        AccountSessionSet observed,
        ClientSession victim,
        out DetachedPlayerWorldSession? detachedWorld)
    {
        detachedWorld = null;
        using var mutation = AcquireMembershipMutation(victim);
        _accountSessions.TryGetValue(accountId, out var existing);
        if (!ReferenceEquals(existing, observed) ||
            existing.Find(victim) is null)
        {
            return false;
        }

        if (_sessions.TryGetValue(victim, out var context))
        {
            detachedWorld = ReserveDetachedPlayerWorldLocked(context);
            try
            {
                if (!RemoveCoreLocked(
                        victim,
                        expectedOwnership: null,
                        preservePlayerStatus: false,
                        mutation.Removal))
                {
                    throw new InvalidOperationException(
                        "The replaced world session could not be detached.");
                }
            }
            catch
            {
                ReleaseDetachedPlayerWorld(detachedWorld);
                detachedWorld = null;
                throw;
            }
        }

        // Drop the victim from the set. Other sessions may bind fences concurrently (compare-and-swap), so retry
        // until the victim is gone; its world is already detached and must not be lost.
        while (_accountSessions.TryGetValue(accountId, out var current) &&
               current.Find(victim) is not null)
        {
            var remaining = current.Without(victim);
            var dropped = remaining.Entries.IsEmpty
                ? _accountSessions.TryRemove(
                    new KeyValuePair<int, AccountSessionSet>(accountId, current))
                : _accountSessions.TryUpdate(accountId, remaining, current);
            if (dropped)
            {
                break;
            }
        }

        return true;
    }

    private ClientSession? ReplaceAccountSessionLocked(
        int accountId,
        ClientSession session)
    {
        ClientSession? replaced = null;
        _accountSessions.AddOrUpdate(
            accountId,
            _ => AccountSessionSet.Single(NewRegistration(session)),
            (_, existing) =>
            {
                replaced = existing.Entries
                    .Where(entry => !ReferenceEquals(entry.Session, session))
                    .OrderByDescending(entry => entry.Sequence)
                    .Select(entry => entry.Session)
                    .FirstOrDefault();
                var own = existing.Find(session);
                if (own is not null && existing.Entries.Length == 1)
                {
                    return existing;
                }

                return AccountSessionSet.Single(own ?? NewRegistration(session));
            });

        return replaced;
    }

    private void AddAccountSessionLocked(
        int accountId,
        ClientSession session)
    {
        _accountSessions.AddOrUpdate(
            accountId,
            _ => AccountSessionSet.Single(NewRegistration(session)),
            (_, existing) => existing.Find(session) is not null
                ? existing
                : existing.Add(NewRegistration(session)));
    }

    private AccountSessionRegistration NewRegistration(ClientSession session) =>
        new(session, default, Interlocked.Increment(ref _accountSessionSequence), 0);

    public bool TryBindAccountSessionOwnership(
        int accountId,
        ClientSession session,
        PlayerOwnershipFence ownership)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(accountId);
        ArgumentNullException.ThrowIfNull(session);
        ownership.Validate();

        while (_accountSessions.TryGetValue(
                   accountId,
                   out var existing))
        {
            var own = existing.Find(session);
            if (own is null)
            {
                return false;
            }
            if (own.Ownership == ownership)
            {
                return true;
            }
            // MULTILOGIN: generations belong to one character row; compare only with this session's own fence.
            if (own.Ownership.IsValid &&
                own.Ownership.Generation >= ownership.Generation)
            {
                return false;
            }

            var updated = existing.With(own with { Ownership = ownership });
            if (_accountSessions.TryUpdate(
                    accountId,
                    updated,
                    existing))
            {
                return true;
            }
        }

        return false;
    }

    public bool RemoveAccountSession(
        int accountId,
        ClientSession session)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(accountId);
        ArgumentNullException.ThrowIfNull(session);
        while (_accountSessions.TryGetValue(
                   accountId,
                   out var existing))
        {
            if (existing.Find(session) is null)
            {
                return false;
            }

            var remaining = existing.Without(session);
            var removed = remaining.Entries.IsEmpty
                ? _accountSessions.TryRemove(
                    new KeyValuePair<int, AccountSessionSet>(
                        accountId,
                        existing))
                : _accountSessions.TryUpdate(accountId, remaining, existing);
            if (removed)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>MULTILOGIN: true while any session (character select or in the world) of the account is registered.</summary>
    internal bool HasAccountSessions(int accountId) =>
        _accountSessions.TryGetValue(accountId, out var existing) &&
        !existing.Entries.IsEmpty;

    /// <summary>MULTILOGIN: every registered session of the account (character select included), oldest first.</summary>
    internal ClientSession[] GetAccountSessions(int accountId) =>
        _accountSessions.TryGetValue(accountId, out var existing)
            ? existing.Entries.OrderBy(entry => entry.Sequence).Select(entry => entry.Session).ToArray()
            : [];

    /// <summary>
    /// MULTILOGIN: false when this window claimed a DIFFERENT character, or another window of the account claimed this
    /// one. Checked under the account's checkpoint gate before ownership is taken, so the claim and the fence agree.
    /// </summary>
    internal bool IsCharacterClaimConsistent(
        int accountId,
        ClientSession session,
        int characterId)
    {
        if (!_accountSessions.TryGetValue(accountId, out var existing))
        {
            return true;
        }

        foreach (var entry in existing.Entries)
        {
            if (ReferenceEquals(entry.Session, session)
                    ? entry.ClaimedCharacterId > 0 && entry.ClaimedCharacterId != characterId
                    : entry.ClaimedCharacterId == characterId)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>MULTILOGIN: every claimed character id of the account's windows (with repeats, for checks).</summary>
    internal int[] GetAccountClaims(int accountId) =>
        _accountSessions.TryGetValue(accountId, out var existing)
            ? existing.Entries.Where(entry => entry.ClaimedCharacterId > 0).Select(entry => entry.ClaimedCharacterId).ToArray()
            : [];

    /// <summary>MULTILOGIN: the characters other sessions of this account have claimed (entering or in the world).</summary>
    internal IReadOnlySet<int> GetOtherClaimedAccountCharacters(
        int accountId,
        ClientSession session) =>
        _accountSessions.TryGetValue(accountId, out var existing)
            ? existing.Entries
                .Where(entry =>
                    !ReferenceEquals(entry.Session, session) &&
                    entry.ClaimedCharacterId > 0)
                .Select(entry => entry.ClaimedCharacterId)
                .ToHashSet()
            : new HashSet<int>();

    public bool IsCurrentAccountSession(
        int accountId,
        ClientSession session)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(accountId);
        ArgumentNullException.ThrowIfNull(session);
        return _accountSessions.TryGetValue(
                   accountId,
                   out var existing) &&
            existing.Find(session) is not null;
    }

    public bool IsCurrentAccountSession(
        int accountId,
        ClientSession session,
        PlayerOwnershipFence ownership)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(accountId);
        ArgumentNullException.ThrowIfNull(session);
        if (!ownership.IsValid)
        {
            return false;
        }

        return _accountSessions.TryGetValue(
                   accountId,
                   out var existing) &&
            existing.Find(session) is { } own &&
            own.Ownership == ownership;
    }

    internal bool TryGetAccountSessionOwnership(
        int accountId,
        ClientSession session,
        out PlayerOwnershipFence ownership)
    {
        ownership = default;
        if (!_accountSessions.TryGetValue(
                accountId,
                out var existing) ||
            existing.Find(session) is not { } own ||
            !own.Ownership.IsValid)
        {
            return false;
        }

        ownership = own.Ownership;
        return true;
    }

    /// <summary>
    /// MULTILOGIN: serialises the accounts.login_status writes of one account, so an "offline" from the last leaving
    /// session cannot land after the "online" of a session that registered meanwhile. Hold it around the check
    /// (HasAccountSessions / IsCurrentAccountSession) and the write.
    /// </summary>
    internal async Task<IDisposable> EnterAccountPresenceGateAsync(
        int accountId,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(accountId);
        CheckpointOwnershipGate gate;
        lock (_gate)
        {
            if (!_accountPresenceGates.TryGetValue(accountId, out gate!))
            {
                gate = new CheckpointOwnershipGate();
                _accountPresenceGates.Add(accountId, gate);
            }
            gate.References++;
        }

        try
        {
            await gate.Semaphore.WaitAsync(cancellationToken);
        }
        catch
        {
            ReleaseAccountPresenceGateReference(accountId, gate);
            throw;
        }

        return new AccountPresenceGateScope(this, accountId, gate);
    }

    private void ReleaseAccountPresenceGateReference(
        int accountId,
        CheckpointOwnershipGate gate)
    {
        lock (_gate)
        {
            gate.References--;
            if (gate.References == 0 &&
                _accountPresenceGates.TryGetValue(accountId, out var current) &&
                ReferenceEquals(current, gate))
            {
                _accountPresenceGates.Remove(accountId);
            }
        }
    }

    private sealed class AccountPresenceGateScope(
        GameSessionRegistry registry,
        int accountId,
        CheckpointOwnershipGate gate) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            gate.Semaphore.Release();
            registry.ReleaseAccountPresenceGateReference(accountId, gate);
        }
    }

    internal async Task<AccountCheckpointAcquisitionScope?>
        EnterAccountCheckpointAcquisitionAsync(
            int accountId,
            ClientSession session,
            CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(accountId);
        ArgumentNullException.ThrowIfNull(session);

        CheckpointOwnershipGate gate;
        lock (_gate)
        {
            if (!_checkpointOwnershipGates.TryGetValue(
                    accountId,
                    out gate!))
            {
                gate = new CheckpointOwnershipGate();
                _checkpointOwnershipGates.Add(accountId, gate);
            }
            gate.References++;
        }

        try
        {
            await gate.Semaphore.WaitAsync(cancellationToken);
        }
        catch
        {
            ReleaseCheckpointOwnershipGateReference(
                accountId,
                gate);
            throw;
        }

        var scope = new AccountCheckpointAcquisitionScope(
            this,
            accountId,
            session,
            gate);
        if (scope.IsCurrent)
        {
            return scope;
        }

        scope.Dispose();
        return null;
    }

    private void ExitCheckpointOwnershipGate(
        int accountId,
        CheckpointOwnershipGate gate)
    {
        gate.Semaphore.Release();
        ReleaseCheckpointOwnershipGateReference(accountId, gate);
    }

    private void ReleaseCheckpointOwnershipGateReference(
        int accountId,
        CheckpointOwnershipGate gate)
    {
        lock (_gate)
        {
            if (gate.References <= 0)
            {
                throw new InvalidOperationException(
                    "Checkpoint ownership gate reference accounting " +
                    "underflowed.");
            }

            gate.References--;
            if (gate.References == 0)
            {
                if (!_checkpointOwnershipGates.TryGetValue(
                        accountId,
                        out var current) ||
                    !ReferenceEquals(current, gate) ||
                    !_checkpointOwnershipGates.Remove(accountId))
                {
                    throw new InvalidOperationException(
                        "Checkpoint ownership gate identity changed " +
                        "while it was referenced.");
                }
            }
        }
    }

    internal sealed class AccountCheckpointAcquisitionScope :
        IDisposable
    {
        private readonly int _accountId;
        private readonly CheckpointOwnershipGate _gate;
        private readonly GameSessionRegistry _registry;
        private readonly ClientSession _session;
        private int _disposed;

        internal AccountCheckpointAcquisitionScope(
            GameSessionRegistry registry,
            int accountId,
            ClientSession session,
            CheckpointOwnershipGate gate)
        {
            _registry = registry;
            _accountId = accountId;
            _session = session;
            _gate = gate;
        }

        public bool IsCurrent =>
            Volatile.Read(ref _disposed) == 0 &&
            _registry.IsCurrentAccountSession(
                _accountId,
                _session);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _registry.ExitCheckpointOwnershipGate(
                _accountId,
                _gate);
        }
    }

    internal sealed class CheckpointOwnershipGate
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);

        public int References { get; set; }
    }

    private sealed record AccountSessionRegistration(
        ClientSession Session,
        PlayerOwnershipFence Ownership,
        long Sequence,
        int ClaimedCharacterId);

    // Immutable, compared by reference: every change swaps the whole set (compare-and-swap on _accountSessions).
    private sealed class AccountSessionSet
    {
        private AccountSessionSet(ImmutableArray<AccountSessionRegistration> entries) => Entries = entries;

        public ImmutableArray<AccountSessionRegistration> Entries { get; }

        public static AccountSessionSet Single(AccountSessionRegistration entry) => new([entry]);

        public AccountSessionRegistration? Find(ClientSession session)
        {
            foreach (var entry in Entries)
            {
                if (ReferenceEquals(entry.Session, session))
                {
                    return entry;
                }
            }

            return null;
        }

        public AccountSessionSet Add(AccountSessionRegistration entry) => new(Entries.Add(entry));

        public AccountSessionSet Without(ClientSession session) =>
            new(Entries.RemoveAll(entry => ReferenceEquals(entry.Session, session)));

        public AccountSessionSet With(AccountSessionRegistration replacement) =>
            new(Entries.Select(entry => ReferenceEquals(entry.Session, replacement.Session) ? replacement : entry)
                .ToImmutableArray());
    }
}

internal readonly record struct ReplacedAccountSession(
    ClientSession Session,
    DetachedPlayerWorldSession? DetachedWorld);

// ReplacedSession / DetachedWorld: the first replaced session (the only one with account.multi_login = 0 and one
// session before); All: every replaced session, each to be disconnected and its detached world published.
internal readonly record struct AccountSessionReplacement(
    ClientSession? ReplacedSession,
    DetachedPlayerWorldSession? DetachedWorld,
    IReadOnlyList<ReplacedAccountSession>? Replaced = null)
{
    public IReadOnlyList<ReplacedAccountSession> All =>
        Replaced ?? (ReplacedSession is null ? [] : [new ReplacedAccountSession(ReplacedSession, DetachedWorld)]);

    internal static AccountSessionReplacement From(List<ReplacedAccountSession> replaced) =>
        replaced.Count == 0
            ? new AccountSessionReplacement(null, null)
            : new AccountSessionReplacement(replaced[0].Session, replaced[0].DetachedWorld, replaced.ToArray());
}
