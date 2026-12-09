namespace Godswar.Server.State;

/// <summary>
/// The current original-client contract supports exactly one durable
/// character slot per account.
/// </summary>
internal sealed class CharacterSlotOccupiedException : InvalidOperationException
{
    public CharacterSlotOccupiedException()
        : base("The account already owns its single character slot.")
    {
    }
}

/// <summary>
/// MULTICHAR: the account already holds as many active characters in this realm as the hot slot limit allows
/// (account.character_slots / account.character_slots_client_max). The client is told with 10164 code 4.
/// </summary>
internal sealed class CharacterSlotsFullException : InvalidOperationException
{
    public CharacterSlotsFullException(int active, int limit)
        : base($"The account already holds {active} of {limit} characters.")
    {
        Active = active;
        Limit = limit;
    }

    public int Active { get; }

    public int Limit { get; }
}
