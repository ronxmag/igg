namespace Godswar.Server.State;

// MULTICHAR: one active character of an account in a realm, as the character screen lists it.
internal sealed record CharacterRosterEntry(int Id, string Name, short Slot);
