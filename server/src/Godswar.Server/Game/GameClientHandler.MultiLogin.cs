using Godswar.Server.Application.Accounts;

namespace Godswar.Server.Game;

// MULTILOGIN (the admin 26 Nov: "Is there any way to allow multiple characters log on at the same time under the same
// account? Would be great if we could enable this."). Report: Development/accounts-2026-11-26/MULTI-LOGIN-SAME-ACCOUNT.md.
// The 7000 game login carries no character, so "newer wins" for the same character is decided at 10006, when the
// character is named. Hot rates (Application/Accounts/MultiLoginRates.cs):
//   account.multi_login = 0  the old rule, byte for byte: a new login replaces every other session of the account.
//   account.multi_login = 1  several sessions of one account (at most account.multi_login_max_sessions); a session
//                            entering a character replaces only another session holding the SAME character.
internal sealed partial class GameClientHandler
{
    private static readonly TimeSpan ReplacedSessionCheckpointWait = TimeSpan.FromSeconds(20); // the old window's final flush and owner release each allow 10 s

    /// <summary>
    /// The switch as it applies to this session, read now (hot). Off on the secure transport, the semantic gateway
    /// and with Redis player coordination: those keep one character per account by design.
    /// </summary>
    private bool MultiLoginActive =>
        MultiLoginRates.Enabled &&
        _playerCoordination is null &&
        !_session.IsSecure &&
        _session.GatewayWorldAdmission is null;

    /// <summary>Disconnects every replaced session and publishes the removal of its detached world object.</summary>
    private async Task EndReplacedAccountSessionsAsync(AccountSessionReplacement replacement)
    {
        foreach (var replaced in replacement.All)
        {
            var replacedSession = replaced.Session;
            replacedSession.EndHint ??= "replaced"; // W6A
            replacedSession.Disconnect();
            await PublishReplacedWorldRemovalAsync(
                replaced.DetachedWorld);
            if (_session.AllowsPayloadDiagnostics)
            {
                Console.WriteLine(
                    $"[game] replacing stale session account={_account?.Username}");
            }
            try
            {
                await _registry.FinishProgressionBoostOnlineSessionAsync(
                    replacedSession,
                    DateTimeOffset.UtcNow,
                    CancellationToken.None);
            }
            catch (Exception ex)
            {
                // A reconciliation checkpoint bounds any lost duration. A
                // transient persistence failure must never reject the new
                // account session or reproduce the switch-login crash.
                Console.WriteLine(
                    _session.AllowsPayloadDiagnostics
                        ? $"[status] stale-session boost tail deferred account={_account?.Username}: {ex.Message}"
                        : "[status] stale-session boost tail deferred");
            }
        }
    }

    /// <summary>
    /// 10006: this session claims the character it is entering. Another session of the account holding the same
    /// character is replaced (newer wins); its teardown is awaited (bounded) so the character is read after its last
    /// checkpoint. Returns null when the session was refused (banned; it is disconnected), otherwise whether another
    /// window was replaced (the snapshot must then be read again).
    /// </summary>
    private async Task<bool?> ClaimEnteringCharacterAsync(CancellationToken cancellationToken)
    {
        if (_account is null)
        {
            return false;
        }

        var characterId = _selectedCharacterId ?? _character?.Id ?? 0;
        if (characterId <= 0)
        {
            return false;
        }

        if (MultiLoginActive &&
            await Application.Operators.OperatorControls.IsAccountBlockedAsync(
                _account.Id,
                cancellationToken))
        {
            // H5: a ban that landed while this window sat on the character list.
            Console.WriteLine(
                $"[operator] enter refused (banned) endpoint=game account={_account.Id}");
            Journey.Refuse("banned");
            _session.Disconnect();
            return null;
        }

        var replacement = _registry.ClaimAccountCharacterAndDetachDuplicates(
            _account.Id,
            _session,
            characterId);
        if (replacement is null)
        {
            // Not one of the account's sessions (never on the 7000 path, which registers first): nothing to claim;
            // the ownership guards after this point decide, exactly as before.
            return false;
        }

        if (replacement.Value.All.Count == 0)
        {
            return false;
        }

        Console.WriteLine(
            $"[multilogin] character={characterId} entered in a newer window account={_account.Id}: " +
            $"closing {replacement.Value.All.Count} older window(s)");
        await EndReplacedAccountSessionsAsync(replacement.Value);
        foreach (var replaced in replacement.Value.All)
        {
            if (!await _registry.WaitForSessionCheckpointFinalizedAsync(
                    replaced.Session,
                    ReplacedSessionCheckpointWait,
                    cancellationToken))
            {
                // The ownership fence still guards: the older window's late writes are refused once this one claims
                // the checkpoint generation.
                Console.WriteLine(
                    $"[multilogin] older window of character={characterId} did not finish within " +
                    $"{ReplacedSessionCheckpointWait.TotalSeconds:0} s; continuing");
            }
        }

        return true;
    }

    /// <summary>
    /// v1 simplification: while another window of the account is open (in the world or on its character list), this
    /// window may not create or delete characters (the editor refuses restores while the account is online).
    /// </summary>
    private bool IsLifecycleBlockedByOtherWindow(string action)
    {
        // With one session per account (the switch off) there is never another window, so nothing changes there.
        if (_account is null ||
            _registry.GetAccountSessions(_account.Id).All(session => ReferenceEquals(session, _session)))
        {
            return false;
        }

        // Any other window, also one still on its character list: its roster must not change underneath it.
        Console.WriteLine(
            $"[multilogin] {action} refused account={_account.Id}: another window of the account is open");
        return true;
    }

    // D7 (character list order) was replaced by ml7 (the admin 27 Nov): strict creation order, and a character in another
    // window carries the online byte in its 10002 record (PacketBuilder.RoleList, GameClientHandler.MultiCharacter).

    /// <summary>
    /// H1: login_status follows the account, not one window. Marked online under the account's presence gate while
    /// this session is current; cleared only when the last session of the account has gone.
    /// </summary>
    private async Task MarkAccountOnlineForSessionAsync(CancellationToken cancellationToken)
    {
        var account = _account ?? throw new InvalidOperationException("No account.");
        using var gate = await _registry.EnterAccountPresenceGateAsync(account.Id, cancellationToken);
        if (!_registry.IsCurrentAccountSession(account.Id, _session))
        {
            return;
        }

        await _accountPresence.MarkAccountOnlineAsync(
            account.Id,
            cancellationToken);
    }

    private async Task MarkAccountOfflineAfterSessionAsync()
    {
        var account = _account ?? throw new InvalidOperationException("No account.");
        using var gate = await _registry.EnterAccountPresenceGateAsync(account.Id, CancellationToken.None);
        if (_registry.HasAccountSessions(account.Id))
        {
            Console.WriteLine(
                $"[multilogin] window closed, account={account.Username} still online in another window");
            return;
        }

        await _accountPresence.MarkAccountOfflineAsync(
            account.Id,
            CancellationToken.None);
        Console.WriteLine($"[game] marked offline account={account.Username}");
    }
}
