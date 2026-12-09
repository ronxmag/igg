using System.Runtime.CompilerServices;
using Godswar.Server.Domain.World.Instances;
using Godswar.Server.Game.WorldInstances;
using Godswar.Server.Networking;

namespace Godswar.Server.Game;

// MULTILOGIN: rules that stay per ACCOUNT while several characters of one account can be online.
// D1 (default until the admin answers ml1): one character per account per instance run. The run reward ledgers are unique
// per account and run (wonderland_chest_claims / _title_members / _boss_loot_claims, atlantis_completion_reward_members)
// and the durable Medusa party lease refuses duplicate accounts, so a second character of the same account would break
// the whole party's settlement. The second character is left out of the party's entry (the rest enter and are paid),
// refused as a late invitee, and refused by the transfer backstop. With one session per account (the switch off) no
// party can hold two characters of one account, so these checks never change anything there.
// MULTILOGIN-POLICY (the admin 26 Nov, ml1: "characters of the same account may join the same instance run"; rewards are per
// character): with account.multi_login = 1 the rule is lifted. The run ledgers are per character since migration 258
// and the roster contracts only require distinct characters while the switch is on. With the switch at 0 the rule
// stays as it was (it then only matters for windows left open when the switch was turned off).
internal sealed partial class GameSessionRegistry
{
    /// <summary>MULTILOGIN-POLICY: true while one character per account per run applies (account.multi_login = 0).</summary>
    internal static bool OneCharacterPerAccountPerRun => !Godswar.Server.Application.Accounts.MultiLoginRates.Enabled;

    private readonly ConditionalWeakTable<ClientSession, TaskCompletionSource>
        _sessionCheckpointFinalized = new();

    /// <summary>The party order with every later character of an already-listed account removed.</summary>
    private int[] DropSecondCharactersOfAccountLocked(
        int[] characterIds,
        string run,
        bool log = true)
    {
        if (!OneCharacterPerAccountPerRun) return characterIds; // MULTILOGIN-POLICY ml1
        HashSet<int>? accounts = null;
        List<int>? kept = null;
        for (var index = 0; index < characterIds.Length; index++)
        {
            var characterId = characterIds[index];
            if (TryFindCurrentContextLocked(characterId, out var context))
            {
                accounts ??= [];
                if (!accounts.Add(context.AccountId))
                {
                    kept ??= [.. characterIds.Take(index)];
                    if (log)
                    {
                        Console.WriteLine(
                            $"[multilogin] {run} entry leaves out character={characterId} ({context.CharacterName}): " +
                            $"another character of account={context.AccountId} is already in this party's run");
                    }
                    continue;
                }
            }

            kept?.Add(characterId);
        }

        return kept is null ? characterIds : kept.ToArray();
    }

    /// <summary>True when another character of the account is inside the given dungeon run.</summary>
    private bool HasOtherAccountCharacterInRunLocked(
        int accountId,
        int characterId,
        WorldInstanceId instanceId)
    {
        if (!OneCharacterPerAccountPerRun) return false; // MULTILOGIN-POLICY ml1
        foreach (var candidate in _sessions.Values)
        {
            if (candidate.AccountId == accountId &&
                candidate.CharacterId != characterId &&
                candidate.WorldInstanceId == instanceId &&
                !candidate.Session.IsDisconnected)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The transfer backstop: a dungeon run admits one character per account.</summary>
    private bool MayEnterRunForAccount(
        GameSessionContext existing,
        WorldInstanceRuntime target)
    {
        if (target.Descriptor.Kind != InstanceKind.Dungeon ||
            !HasOtherAccountCharacterInRunLocked(
                existing.AccountId,
                existing.CharacterId,
                target.InstanceId))
        {
            return true;
        }

        Console.WriteLine(
            $"[multilogin] run transfer refused character={existing.CharacterId} ({existing.CharacterName}) " +
            $"instance={target.InstanceId}: another character of account={existing.AccountId} is in this run");
        return false;
    }

    /// <summary>Called by a session's teardown once its final checkpoint write and release are done.</summary>
    internal void MarkSessionCheckpointFinalized(ClientSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        _sessionCheckpointFinalized
            .GetValue(session, static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
            .TrySetResult();
    }

    /// <summary>
    /// MULTILOGIN: the same character entered in a newer window. Wait (bounded) for the replaced window's teardown to
    /// write its last checkpoint, so the newer window reads the character after it, not before.
    /// </summary>
    internal async Task<bool> WaitForSessionCheckpointFinalizedAsync(
        ClientSession session,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        var finalized = _sessionCheckpointFinalized
            .GetValue(session, static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
            .Task;
        try
        {
            await finalized.WaitAsync(timeout, cancellationToken);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }
}
