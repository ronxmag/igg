using Godswar.Server.Protocol;
using Godswar.Server.State;

namespace Godswar.Server.Game;

/// <summary>
/// O26: the Pet window's "Details" button (C2S 10243, see <see cref="PetDetailsNotice"/>). The client draws the window
/// from its own pet data and reads no answer, so this only checks the pet id and writes one log line instead of the
/// old "unknown opcode" dump. Nothing is sent and nothing is stored.
/// </summary>
internal sealed partial class GameClientHandler
{
    private void HandlePetDetailsOpened(GamePacket packet)
    {
        if (_character is null)
        {
            return;
        }

        if (!PetDetailsNotice.TryParse(packet.Buffer, out var petId))
        {
            Console.WriteLine($"[pet-details] malformed character={_character.Name} length={packet.Buffer.Length}");
            return;
        }

        var owned = _characterLoadSnapshot?.Pets.Any(pet => pet.PetId == petId) == true;
        Console.WriteLine($"[pet-details] opened character={_character.Name} pet={petId} owned={owned}");
    }
}
