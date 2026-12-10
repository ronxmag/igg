using Godswar.Server.Application.WorldInstances;

namespace Godswar.Server.Domain.World.Content;

/// <summary>
/// HEMLOCK (the admin 28 Nov): Hemlock Island on the Instance Caller, root 19 (client NpcFunRepetition.lua and LuaText from
/// tools/hemlock-instance/gen_hemlock_client.py). Root 19 is appended to the published menu only while
/// instance.hemlock_entry is 1, so a client without the new Lua never sees an unlabelled button. Its page is the
/// description line 2600 and the Enter button 2601; the button comes back as root 19 with 2601 in the first argument
/// word (the pattern of root 18).
/// </summary>
internal static partial class InstanceCallerProtocol
{
    public const int HemlockIsleRootSubId = HemlockIslePolicy.RootSubId;

    public static int[] MenuWithHemlockIsle(IReadOnlyList<int> published, bool open) =>
        open
            ? published.Contains(HemlockIsleRootSubId) ? published.ToArray() : [.. published, HemlockIsleRootSubId]
            : published.Where(static id => id != HemlockIsleRootSubId).ToArray();

    public static bool TryGetHemlockIslePage(int dialogIndex, int subId, IReadOnlyList<int> arguments,
        out int[] responseSubIds)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        responseSubIds = [];
        if (dialogIndex != DialogIndex || subId != HemlockIsleRootSubId || !HasExactPath(arguments))
        {
            return false;
        }
        responseSubIds = HemlockIslePolicy.PageSubIds.ToArray();
        return true;
    }

    public static bool TryResolveHemlockIsleEntry(int dialogIndex, int subId, IReadOnlyList<int> arguments) =>
        dialogIndex == DialogIndex &&
        subId == HemlockIsleRootSubId &&
        arguments is { Count: > 0 } &&
        arguments[0] == HemlockIslePolicy.EnterSubId &&
        HasExactPath(arguments, arguments[0]);
}
