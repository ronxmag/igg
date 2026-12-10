using System.Buffers.Binary;
using Godswar.Server.State;

namespace Godswar.Server.Packets;

// MULTICHAR: the full 10002 MSG_ROLE_INFO for an account with two or more characters.
// 2.51 layout (GodsWar.exe CSelectRolePageUI_SetRoleInfo 0x5f46a0, 500-byte struct copied by value):
//   u8 ucNum @4; record i: name[32] @ (i == 0 ? 5 : 4 + 124 * i), then camp, profession, level, gender, hair, face,
//   belief (7 bytes), 1 pad byte, i32 equip[21] @ (i == 0 ? 44 : 4 + 124 * i + 40). The stock client reads
//   records 0..3 and ignores any further ones (tested headless with 6 and 16 records, ucNum 255); a longer list
//   needs a new client, at most 16 records in a 2048-byte frame. Zero and one character keep the old
//   BlankUser / CharacterPreview frames byte for byte.
internal static partial class PacketBuilder
{
    internal const int RoleListRecordStride = 124;
    internal const int RoleListEquipCount = 21;
    internal const int RoleListStockSize = 500;

    internal static int RoleListNameOffset(int index) =>
        index == 0 ? 5 : 4 + RoleListRecordStride * index;

    internal static int RoleListEquipOffset(int index) =>
        index == 0 ? 44 : 4 + RoleListRecordStride * index + 40;

    public static byte[] RoleList(IReadOnlyList<GameCharacter> characters, int maximumRecords, IReadOnlySet<int>? online = null)
    {
        ArgumentNullException.ThrowIfNull(characters);
        var records = Math.Min(characters.Count, Math.Clamp(maximumRecords, 1, 16));
        var packet = new byte[Math.Max(RoleListStockSize, 4 + RoleListRecordStride * records)];
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(0, 2), (ushort)packet.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(2, 2), 0x2712);
        packet[4] = (byte)records;
        for (var index = 0; index < records; index++)
        {
            WriteRoleListRecord(packet, RoleListNameOffset(index), RoleListEquipOffset(index), characters[index], online);
        }

        // Records past ucNum stay zero; the client never reads them.
        return packet;
    }

    private static void WriteRoleListRecord(
        byte[] packet, int nameOffset, int equipOffset, GameCharacter character, IReadOnlySet<int>? online)
    {
        var offset = nameOffset;
        PacketText.WriteFixedAscii(packet.AsSpan(offset, 32), character.Name);
        // ROLELIST-ONLINE (the admin ml7): the last name byte (after the NUL; names are at most 30 characters) = 1 when this
        // character is in the world in another window of the account. Every reader stops at the NUL; the 1.5.13 exe shows
        // "Name (online)" in that row.
        if (online is not null && character.Name.Length <= 30 && online.Contains(character.Id))
        {
            packet[nameOffset + 31] = 1;
        }

        offset += 32;
        packet[offset++] = character.Camp;
        packet[offset++] = ToClientProfessionByte(character.Profession);
        packet[offset++] = (byte)Math.Clamp(character.Level, 1, 255);
        packet[offset++] = character.Gender;
        packet[offset++] = character.Hair;
        packet[offset++] = character.Face;
        // Same normalisation as CharacterPreview: a zero faith byte breaks the preview particle state.
        packet[offset] = character.Faith == 0 ? (byte)1 : character.Faith;

        var equipment = ParseEquipmentIds(EquipmentFor(character));
        for (var slot = 0; slot < RoleListEquipCount; slot++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(
                packet.AsSpan(equipOffset + slot * 4, 4),
                slot < equipment.Length ? equipment[slot] : uint.MaxValue);
        }
    }

    // ROLELIST-8: the patched client's N-record frame (Native confirmed, 26 Nov: the STOCK 2.51 struct extended):
    //   [u16 size][u16 10002][u8 ucNum @4]; record 0 name @5, the 7 bytes @37; record k >= 1 name @4 + 124k, the
    //   7 bytes @36 + 124k (1 pad byte before the equipment); i32 equip[21] @44 + 124k for every k;
    //   size = 4 + 124 N (N = 8 -> 996; N = 4 -> 500, the stock frame). The patched client reads record k only when
    //   4 + 124 (k + 1) <= size. Only sent to a login build >= account.list_full_min_build.
    internal static int RoleListFullSize(int capacity) => 4 + RoleListRecordStride * capacity;

    public static byte[] RoleListFull(IReadOnlyList<GameCharacter> characters, int capacity, IReadOnlySet<int>? online = null)
    {
        ArgumentNullException.ThrowIfNull(characters);
        capacity = Math.Clamp(capacity, 1, 16);
        var records = Math.Min(characters.Count, capacity);
        var packet = new byte[RoleListFullSize(capacity)];
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(0, 2), (ushort)packet.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(2, 2), 0x2712);
        packet[4] = (byte)records;
        for (var index = 0; index < records; index++)
        {
            WriteRoleListRecord(packet, RoleListNameOffset(index), RoleListEquipOffset(index), characters[index], online);
        }

        return packet;
    }
}
