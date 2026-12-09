using Godswar.Server.Protocol;
using Godswar.Server.State;

namespace Godswar.Server.ProtocolChecks;

/// <summary>O26: client message 10243 is the Pet window's "Details" notice ([u16 8][u16 10243][u32 pet id]).</summary>
internal static class PetDetailsNoticeChecks
{
    public const string CheckName = "O26 pet Details notice (10243) is named, parsed and needs no reply";

    public static Task RunAsync()
    {
        Check.Equal((ushort)10243, Opcodes.PetDetailsOpened, "10243 is the Details notice");
        Check.Equal("PetDetailsOpened", Opcodes.Name(Opcodes.PetDetailsOpened), "10243 has a name (no unknown dump)");

        // A frame copied from the live log: "unknown Unknown opcode=10243 len=8 080003280F000000".
        var live = Convert.FromHexString("080003280F000000");
        Check.True(PetDetailsNotice.TryParse(live, out var petId), "the live frame parses");
        Check.Equal(15u, petId, "the payload is the selected pet id");

        Check.True(!PetDetailsNotice.TryParse(Convert.FromHexString("0800032800000000"), out _), "pet id 0 is refused");
        Check.True(!PetDetailsNotice.TryParse(Convert.FromHexString("0C0003280F00000000000000"), out _),
            "a longer frame is refused");
        Check.True(!PetDetailsNotice.TryParse(Convert.FromHexString("080002280F000000"), out _),
            "another opcode is refused");
        Check.True(!PetDetailsNotice.TryParse(Convert.FromHexString("0800032801"), out _), "a short frame is refused");
        return Task.CompletedTask;
    }
}
