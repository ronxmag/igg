namespace Godswar.Server.Application.Warehouse;

internal static class WarehousePageCommand
{
    public static bool TryParseChatLine(string? line, out int box)
    {
        box = 0;
        var offset = Godswar.Server.Game.DeveloperCommandText.FindBodyOffset(line ?? string.Empty);
        return offset >= 0 && TryParse(line![offset..], out box);
    }

    public static bool TryParse(string? text, out int box)
    {
        box = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var words = text.Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length == 2 && words[0] is "/whpage" or "/whbox" &&
            int.TryParse(words[1], System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out box) &&
            box is >= 1 and <= WarehouseCapacityPolicy.MaximumSupportedBoxCount;
    }

    public static int ToLogicalSlot(int physicalSlot, int page) =>
        page > 0 && physicalSlot is >= 0 and < WarehouseCapacityPolicy.SlotsPerBox
            ? checked(page * WarehouseCapacityPolicy.SlotsPerBox + physicalSlot)
            : physicalSlot;

    public static bool TryToVisibleSlot(int logicalSlot, int page, out int physicalSlot)
    {
        physicalSlot = logicalSlot;
        if (page <= 0 || logicalSlot < 0) return true;
        var first = page * WarehouseCapacityPolicy.SlotsPerBox;
        if (logicalSlot < first || logicalSlot >= first + WarehouseCapacityPolicy.SlotsPerBox)
            return false;
        physicalSlot = logicalSlot - first;
        return true;
    }

    public static WarehouseTransferIntent ToLogical(WarehouseTransferIntent intent, int page) =>
        page <= 0 || intent.Money > 0 || intent.StorageType != WarehouseStorageType.Normal
            ? intent
            : intent with
            {
                WarehouseSlot = ToLogicalSlot(intent.WarehouseSlot, page),
                DestinationWarehouseSlot = ToLogicalSlot(intent.DestinationWarehouseSlot, page)
            };
}
