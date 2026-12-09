using Godswar.Server.Application.WorldInstances;

namespace Godswar.Server.Domain.World.Content;

/// <summary>
/// ENDGAME (the admin 26 Nov): the Isles of the Titans on the Instance Caller, root 18 (client NpcFunRepetition.lua and
/// LuaText from tools/endgame-instance/gen_titan_client.py). Root 18 is appended to the published menu only while
/// instance.titans_entry is 1, so a client without the new Lua never sees an unlabelled button. Its page is the
/// description line 2500 and the three difficulty buttons 2501 / 2502 / 2503; a button comes back as root 18 with the
/// button's number in the first argument word (the pattern of roots 13 / 16 / 17).
/// </summary>
internal static partial class InstanceCallerProtocol
{
    public const int TitanIslesRootSubId = TitanIslesPolicy.RootSubId;

    public static int[] MenuWithTitanIsles(IReadOnlyList<int> published, bool open) =>
        open
            ? published.Contains(TitanIslesRootSubId) ? published.ToArray() : [.. published, TitanIslesRootSubId]
            : published.Where(static id => id != TitanIslesRootSubId).ToArray();

    public static bool TryGetTitanIslesPage(int dialogIndex, int subId, IReadOnlyList<int> arguments,
        out int[] responseSubIds)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        responseSubIds = [];
        if (dialogIndex != DialogIndex || subId != TitanIslesRootSubId || !HasExactPath(arguments))
        {
            return false;
        }
        responseSubIds = TitanIslesPolicy.PageSubIds.ToArray();
        return true;
    }

    public static bool TryResolveTitanIslesEntry(int dialogIndex, int subId, IReadOnlyList<int> arguments,
        out TitanIslesDifficulty difficulty)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        difficulty = null!;
        return dialogIndex == DialogIndex &&
            subId == TitanIslesRootSubId &&
            arguments.Count > 0 &&
            TitanIslesPolicy.TryGetByPage(arguments[0], out difficulty) &&
            HasExactPath(arguments, arguments[0]);
    }
}
