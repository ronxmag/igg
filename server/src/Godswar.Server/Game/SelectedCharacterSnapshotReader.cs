using Godswar.Server.Application.Characters;
using Godswar.Server.Domain.World.Instances;

namespace Godswar.Server.Game;

// MULTICHAR: a session-scoped view of the snapshot reader. While the session has no explicit selection (the
// account holds at most one active character) it is the unchanged account read; once the account holds several,
// the session's selected character id is read instead, so the two dozen durable paths that re-read "the account's
// character" keep reading the one being played without changing each call site.
internal sealed class SelectedCharacterSnapshotReader : ICharacterSnapshotReader
{
    private readonly ICharacterSnapshotReader _inner;
    private readonly Func<int?> _selectedCharacterId;

    public SelectedCharacterSnapshotReader(
        ICharacterSnapshotReader inner,
        Func<int?> selectedCharacterId)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _selectedCharacterId = selectedCharacterId ??
            throw new ArgumentNullException(nameof(selectedCharacterId));
    }

    public Task<CharacterAccountSnapshot> ReadAsync(
        int accountId,
        CancellationToken cancellationToken = default) =>
        ReadAsync(accountId, RealmId.Tempest, cancellationToken);

    public Task<CharacterAccountSnapshot> ReadAsync(
        int accountId,
        RealmId realmId,
        CancellationToken cancellationToken = default) =>
        _selectedCharacterId() is int characterId and > 0
            ? _inner.ReadCharacterAsync(accountId, realmId, characterId, cancellationToken)
            : _inner.ReadAsync(accountId, realmId, cancellationToken);

    public Task<CharacterAccountSnapshot> ReadCharacterAsync(
        int accountId,
        RealmId realmId,
        int characterId,
        CancellationToken cancellationToken = default) =>
        _inner.ReadCharacterAsync(accountId, realmId, characterId, cancellationToken);
}
