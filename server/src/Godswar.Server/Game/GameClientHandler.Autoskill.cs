using Godswar.Server.Application.Operators;
using Godswar.Server.Packets;

namespace Godswar.Server.Game;

/// <summary>AUTOSKILL-TALENTS: run /autoskill on this (online) character's own handler.</summary>
internal sealed record OperatorAutoskillAction(string ActorName) : OperatorSessionAction(ActorName);

// AUTOSKILL-TALENTS (the admin 27 Nov as2): "/autoskill [@Name]" = the editor's "Auto-skill (best for class)" on a character
// in the world: every class skill (and the faction's portals and Riding) at the top rank the level allows, and the
// talent points spent on the best-for-class talent build (the shared rule: Application/Talents/Autoskill*Planner.cs).
// An operator command like /level: the GM flag or account allowlist, the GM power policy (cmd.autoskill) and
// operator_log apply. The write runs on the target's own handler (OperatorAutoskillAction, under its character-state
// gate), then the session reloads its character from the database and the client gets the new skill book
// (ActiveSkillInfo), talent ranks (TalentRankList), stats and talent points, so the K and talent windows update
// without a relog. A character that is not in the world is refused: the editor's Auto-skill button covers it.
internal sealed partial class GameClientHandler
{
    private async Task<string> OperatorAutoskillAsync(
        string[] args,
        CancellationToken cancellationToken)
    {
        var target = TakeTarget(ref args);
        if (args.Length > 1)
        {
            return "usage: /autoskill [@name]   (best skills for the level + best-for-class talents from the talent points)";
        }

        string name;
        string result;
        if (target is null || string.Equals(target, _character!.Name, StringComparison.OrdinalIgnoreCase))
        {
            name = _character!.Name;
            result = await ApplyAutoskillHereAsync(cancellationToken);
        }
        else if (_registry.FindOnlineCharacter(target) is { } online)
        {
            name = online.CharacterName;
            result = await _registry.RunOperatorActionAsync(
                online.Session,
                new OperatorAutoskillAction(_character.Name),
                cancellationToken);
        }
        else
        {
            name = target;
            result = "not in the world (/autoskill needs the character online; offline: the editor's Auto-skill button)";
        }

        await LogOperatorAsync("autoskill", name, $"result={result}", cancellationToken);
        return $"{name}: {result}";
    }

    /// <summary>The write and the client refresh, on this handler (the GM's own, or the target's via the sink).</summary>
    private async Task<string> ApplyAutoskillHereAsync(CancellationToken cancellationToken)
    {
        if (_account is null || _character is null)
        {
            return "not in the world";
        }

        var store = RequireOperatorStore();
        var result = await store.ApplyAutoskillAsync(_character.Id, cancellationToken);
        if (result.Outcome != OperatorItemOutcome.Done)
        {
            return "refused: " + result.Detail;
        }

        var skills = result.Skills!;
        var talents = result.Talents!;
        Console.WriteLine(
            $"[autoskill] character={_character.Name} level={result.Level} class={result.Profession} " +
            $"skills=[{string.Join(",", skills.Changes.Select(static c => $"{c.Family}:{string.Join('+', c.FromIds)}->{c.ToId}"))}] " +
            $"talents=[{string.Join(",", talents.Changes.Select(static t => $"{t.TalentId}:{t.FromRank}->{t.ToRank}"))}] " +
            $"points={result.PointsBefore}->{talents.Left}");
        if (!result.Changed)
        {
            return $"already has the best skills and talents for level {result.Level} " +
                $"(talent points left: {talents.Left:N0})";
        }

        // The write is committed: finish the session refresh even if the GM's 10 s wait for this handler runs out, so the
        // session and the client never stay behind the database (a retry would find nothing left to change).
        cancellationToken = CancellationToken.None;
        if (!await RefreshCharacterSnapshotAsync("operator_autoskill", cancellationToken) ||
            _character is null ||
            _characterLoadSnapshot is not { } snapshot)
        {
            return "written to the database, but the session reload failed: log out and in to see it";
        }

        await RefreshActiveCharacterStatsAsync("gm-autoskill", cancellationToken);
        if (_character is null)
        {
            return "written to the database, but the character left the world";
        }

        _registry.UpdateCharacter(_session, _character, advanceWorldRevision: true);
        await SendTalentRankPacketsAsync(snapshot.Skills, snapshot.Talents, "gm-autoskill", cancellationToken);
        var detail = PacketBuilder.PlayerDetail(_character);
        if (detail.Length > 0)
        {
            await _session.SendAsync(detail, cancellationToken, "AutoskillPlayerDetail", framed: false);
        }

        await _session.SendAsync(
            BuildLocalPlayerStatusUpdate(),
            cancellationToken,
            "AutoskillPlayerStatus");
        return $"{skills.Changes.Count} skill famil{(skills.Changes.Count == 1 ? "y" : "ies")} learned or raised, " +
            $"{talents.Changes.Count} talent{(talents.Changes.Count == 1 ? "" : "s")} raised for {talents.Spent:N0} " +
            $"talent points ({talents.Left:N0} left)";
    }
}
