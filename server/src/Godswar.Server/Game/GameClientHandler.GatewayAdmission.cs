using Godswar.Server.State;

namespace Godswar.Server.Game;

internal sealed partial class GameClientHandler
{
    private void JoinCurrentWorld(
        bool worldReady)
    {
        if (_character is null)
        {
            throw new InvalidOperationException(
                "A character is required before joining a world.");
        }

        var accountId = _account?.Id ?? _character.AccountId;
        var admission = _session.GatewayWorldAdmission;
        if (admission is null)
        {
            _registry.JoinPlayerMap(
                _session,
                accountId,
                _character,
                worldReady);
        }
        else
        {
            _registry.JoinPlayerGatewayWorld(
                _session,
                accountId,
                _character,
                admission,
                worldReady);
        }

        BindJoinedWorldSessionRuntime();
    }

    /// <summary>
    /// Everything a joined session needs on its registry context besides the
    /// membership itself: the kill-reward preparer (EXP, loot, quest credit and
    /// the Atlantis/Bay/Training Ground scores all settle through it), the quest
    /// PK recorder, the party kill-share receiver, the Bay reward projector and
    /// the pet runtime. A world join builds a fresh context with none of these,
    /// so every path that joins a session to a world must call this afterwards
    /// (RECONNECT: the instance-reconnect join did not, and its kills never
    /// settled).
    /// </summary>
    private void BindJoinedWorldSessionRuntime()
    {
        if (_character is null)
        {
            throw new InvalidOperationException(
                "A character is required before binding a world session.");
        }

        // RECONNECT (W51): the per-session status state must exist before the
        // world bootstrap publishes this player. A normal instance entry creates
        // it in the transition (EnsurePlayerStatusState); a reconnect straight
        // into Medusa did not, so the Medusa-bound spawn publication found no
        // state and failed closed (ObjectDisposedException in
        // BoundedReliableEgress at EnterUiReady: the member was kicked).
        _registry.EnsurePlayerStatusState(_session);

        _registry.UpdateSummonedPet(
            _session,
            _characterLoadSnapshot?.Pets.SingleOrDefault(
                static pet => pet.IsCarried &&
                    pet.IsSummoned &&
                    !pet.ContributesToCharacter));

        _registry.RegisterPveMonsterKillRewardPreparer(
            _session,
            PreparePveDerivedKillRewardAsync);
        _registry.RegisterQuestPlayerKillRecorder(_session, RecordQuestPlayerKillAsync);
        _registry.RegisterPartyKillShareReceiver(_session, ReceivePartyKillShare); // PARTY (r02)
        _registry.RegisterHarborAttackRewardProjector(_session, ProjectHarborAttackRewardAsync); // BAY2
        _registry.UpdateActivePetHealingRuntime(
            _session,
            _characterLoadSnapshot?.Pets ??
                Array.Empty<PetBootstrapSnapshot>());
        var activeTrainingPet = _registry.IsTrainingDummyCore(_character)
            ? _characterLoadSnapshot?.Pets.SingleOrDefault(
                static pet => pet.ContributesToCharacter)
            : null;
        if (activeTrainingPet is not null)
        {
            _registry.SetPetOwnerMergePresentation(
                _session,
                active: true,
                activeTrainingPet.Aptitude,
                activeTrainingPet.CompletedRebirths);
        }
    }

    private bool ValidateGatewayAdmission()
    {
        var admission = _session.GatewayWorldAdmission;
        if (admission is null)
        {
            return true;
        }

        if (_account is null ||
            admission.AccountId != _account.Id ||
            admission.RealmId != _processRealmId ||
            !_registry.AcceptsGatewayAdmission(admission))
        {
            return false;
        }

        if (_character is null)
        {
            return admission.CharacterId == 0;
        }

        return _character.RealmId == _processRealmId &&
            admission.CharacterId == _character.Id &&
            admission.MapId.TryGetLegacyValue(out var mapId) &&
            mapId == _character.CurrentMap;
    }
}
