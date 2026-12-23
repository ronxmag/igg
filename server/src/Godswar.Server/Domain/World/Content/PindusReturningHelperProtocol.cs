using Godswar.Server.State;

namespace Godswar.Server.Domain.World.Content;

/// <summary>
/// The Pindus battlefield Returning Helpers use the stock NpcFunTranmit
/// function to return a character to their faction capital.
/// </summary>
internal static class PindusReturningHelperProtocol
{
    public const short MapId = 38;
    public const int TeleportFunction = 1;
    public const int InitialRequestSubId = -1;
    public const int SpartaReturnSubId = 1;
    public const int AthensReturnSubId = 4;
    public const byte AthensSuburbMapId = 2;
    public const byte SpartaSuburbMapId = 4;
    public const float SuburbArrivalX = 102f;
    public const float SuburbArrivalZ = -217f;
    public static int[] OpeningMenu(string npcKey) =>
        npcKey == "WarField_006"
            ? [AthensReturnSubId]
            : [SpartaReturnSubId];

    public static int ReturnSubId(string npcKey) =>
        npcKey == "WarField_006" ? AthensReturnSubId : SpartaReturnSubId;

    public static bool IsReturningHelper(short mapId, string npcKey) =>
        mapId == MapId && npcKey is "WarField_001" or "WarField_006";

    public static bool IsFactionHelper(string npcKey, byte camp) =>
        npcKey == "WarField_001" && camp == GameDefaults.SpartaCamp ||
        npcKey == "WarField_006" && camp == GameDefaults.AthensCamp;

    public static bool TryResolveCapital(byte camp, out byte mapId, out float x, out float z)
    {
        if (camp == GameDefaults.SpartaCamp)
        {
            mapId = SpartaSuburbMapId;
            x = SuburbArrivalX;
            z = SuburbArrivalZ;
            return true;
        }

        if (camp == GameDefaults.AthensCamp)
        {
            mapId = AthensSuburbMapId;
            x = SuburbArrivalX;
            z = SuburbArrivalZ;
            return true;
        }

        mapId = 0;
        x = 0;
        z = 0;
        return false;
    }
}
