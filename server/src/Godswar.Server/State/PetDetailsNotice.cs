using System.Buffers.Binary;
using Godswar.Server.Protocol;

namespace Godswar.Server.State;

/// <summary>
/// O26 (2026-12-04): client message 10243, sent by the Pet window's "Details" button.
/// Client chain (GodsWar.exe 2.51, Native decomp): the Pet window handler 0x5c4ee0 maps button 0xc5c17 (= 810007,
/// PetUI.xml MessBtn, text PET_X0_4 "Details") to 0x69d720, which sends [u16 8][u16 0x2803][u32 selected pet id], then
/// shows CPetDetailUI (0x482450) and fills it from the client's local pet record (0x5b66c0). The client registers no
/// handler that waits for an answer, so the server replies with nothing. Live payloads (4, 5, 9, 12, 13, 15) are
/// character_pets ids of the sender's own pets.
/// </summary>
internal static class PetDetailsNotice
{
    public const int FrameLength = 8;

    public static bool TryParse(ReadOnlySpan<byte> frame, out uint petId)
    {
        petId = 0;
        if (frame.Length != FrameLength ||
            BinaryPrimitives.ReadUInt16LittleEndian(frame) != FrameLength ||
            BinaryPrimitives.ReadUInt16LittleEndian(frame[2..]) != Opcodes.PetDetailsOpened)
        {
            return false;
        }

        petId = BinaryPrimitives.ReadUInt32LittleEndian(frame[4..]);
        return petId != 0;
    }
}
