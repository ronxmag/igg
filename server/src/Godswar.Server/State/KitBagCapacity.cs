using Npgsql;

namespace Godswar.Server.State;

/// <summary>
/// BAGS-RETAIL (the admin 2026-11-25, console eo7): retail bag pages. A character owns
/// <c>character_base.bag_num</c> bag pages of 24 cells (1..4, new characters 1); each
/// Parcel Stone (4103) opens one more, as the 2008 server did (GameScript.cpp, skill 4695).
/// Every piece of code that PICKS a free kit-bag cell, or ACCEPTS a client-chosen destination
/// cell, must stay inside <see cref="OpenSlots"/>. Locked cells are always empty, so loops
/// that only read all 96 cells and parse-time bounds checks keep <see cref="TotalSlots"/>.
/// The database refuses a bag row on a locked page: migration 20261125_248_bags_retail_open_page_guard adds
/// the triggers <c>character_items_kitbag_open_page_insert</c> and <c>character_items_kitbag_open_page_update</c>
/// (function <c>character_items_kitbag_open_page_guard</c>).
/// </summary>
internal static class KitBagCapacity
{
    public const int SlotsPerPage = 24;
    public const int MaxPages = 4;

    /// <summary>All cells the wire format and the database can address (class c only).</summary>
    public const int TotalSlots = SlotsPerPage * MaxPages;

    /// <summary>The page count new characters start with (retail).</summary>
    public const int StartingPages = 1;

    public static int ClampPages(int pages) => Math.Clamp(pages, 1, MaxPages);

    /// <summary>
    /// Marker default for an openSlots parameter that has to sit after an optional one: callers must pass the
    /// real count; <see cref="RequireGiven"/> refuses the marker so nothing silently plans over all 96 cells.
    /// </summary>
    public const int NotGiven = int.MinValue;

    /// <summary>Throws when a picker was not told how many cells are open.</summary>
    public static int RequireGiven(int openSlots, string parameterName) =>
        openSlots == NotGiven
            ? throw new ArgumentException("The open kit-bag cell count (24 x bag_num) is required.", parameterName)
            : Math.Clamp(openSlots, 0, TotalSlots);

    /// <summary>How many leading kit-bag cells (0 .. n-1) are open for this many pages.</summary>
    public static int OpenSlots(int pages) => SlotsPerPage * ClampPages(pages);

    public static bool IsOpen(int slot, int pages) => slot >= 0 && slot < OpenSlots(pages);

    /// <summary>
    /// The Parcel Stone rule (2008 GameScript.cpp, skill 4695): one more page, up to 4. False at 4 pages
    /// (the stone is then refused and kept).
    /// </summary>
    public static bool TryOpenNextPage(int pages, out int next)
    {
        var current = ClampPages(pages);
        next = current;
        if (current >= MaxPages)
        {
            return false;
        }

        next = current + 1;
        return true;
    }

    /// <summary>The open cells of a live character (24 x bag pages).</summary>
    public static int OpenSlots(GameCharacter character) => OpenSlots(character.BagPages);

    /// <summary>The page count used when bag_num cannot be read (see <see cref="OpenSlotsSql"/>).</summary>
    public const int MissingPages = MaxPages;

    /// <summary>
    /// SQL expression giving the open cell count of the character bound to <paramref name="characterParameter"/>.
    /// A missing character row or a NULL bag_num counts as 4 pages, exactly as the database trigger
    /// (migration 248) and <see cref="ReadOpenSlotsAsync"/> do: the three must agree, or a picker could choose a
    /// cell the trigger refuses. (bag_num is NOT NULL with a 1-4 CHECK, so this is only a defensive fallback;
    /// a vanished character has nothing to place anyway.)
    /// </summary>
    public static string OpenSlotsSql(string characterParameter) =>
        $"COALESCE((SELECT 24 * LEAST(GREATEST(COALESCE(cb_bags.bag_num, {MissingPages}), 1), 4) " +
        $"FROM public.character_base cb_bags WHERE cb_bags.id = {characterParameter}), {MissingPages * SlotsPerPage})";

    /// <summary>
    /// Marks every cell on a locked bag page as taken in an occupancy map read from the database, so a
    /// free-cell picker over the map only ever chooses an open cell.
    /// </summary>
    public static void MarkLockedCellsOccupied(bool[] occupied, int openSlots)
    {
        for (var slot = Math.Max(0, openSlots); slot < occupied.Length; slot++)
        {
            occupied[slot] = true;
        }
    }

    /// <summary>
    /// Reads the open cell count inside the caller's transaction. A missing row or NULL bag_num counts as 4 pages,
    /// as in <see cref="OpenSlotsSql"/> and the trigger. Call it before opening a reader on the same connection:
    /// Npgsql runs one command at a time per connection.
    /// </summary>
    public static async Task<int> ReadOpenSlotsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        int characterId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT bag_num FROM public.character_base WHERE id = @bagsCharacterId;", connection, transaction);
        command.Parameters.AddWithValue("bagsCharacterId", characterId);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return OpenSlots(value is null or DBNull ? MissingPages : Convert.ToInt32(value));
    }
}
