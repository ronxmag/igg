using Godswar.Server.Application.Rates;
using Godswar.Server.Packets;

namespace Godswar.Server.Game;

/// <summary>
/// EXP-GAIN-MSG (the admin 2026-11-26 "see character EXP gained"): the 2.51 client prints "Obtain exp:N" (bottom right)
/// for every MSG_ADD_EXP 10031 it receives. Monster kills (solo and party), event NPCs, pills, Lucky Gods, the Holy
/// Box, the Faction Crier and the harbour already send it. This adds it to the paths that paid EXP silently: the
/// quest hand-in (every quest that goes through HandleQuestHandInAsync) and the pet dispatch return, behind the hot
/// switch exp.show_gain_message (1 = on, the default; 0 = exactly as before). The mentor graduation is left alone: it
/// already prints its own EXP tip (MentorTip 11).
/// <para>
/// The frame is display-only: rig proof with the real 1.5.10 client (docs/evidence/exp-gain-message) showed a lone
/// 10031 sent after the 10027 total prints its line and leaves the character panel's EXP equal to the server's.
/// Still, the current total in the frame is always the committed one, so a client that did copy it would agree.
/// </para>
/// </summary>
internal sealed partial class GameClientHandler
{
    private async Task SendExperienceGainMessageAsync(long gainedExperience, string reason,
        CancellationToken cancellationToken, int talentExperienceGained = 0)
    {
        if (_character is null || ServerRates.Current.Absolute(ServerRateKeys.ShowExperienceGainMessage) != 1)
        {
            return;
        }

        if (gainedExperience <= 0)
        {
            // W52 (the admin 26 Nov, ex1 o2): at the level cap a quest or dispatch pays no EXP but still pays Talent EXP (the
            // "TP" of the quest line: the amount is credited as Talent EXP, 100 of it making a Talent Point). Show what was
            // really credited with the client's own "ObtainTalent Exp:N" line, the same attribute note a kill's Talent EXP
            // uses. A Lv200 KILL pays neither EXP nor Talent EXP (MonsterRewardCatalog.Resolve); it gets the throttled
            // "Max level: no EXP gained" info line instead (MAXLVL-MSG, GameClientHandler.MaxLevelNotice.cs).
            if (talentExperienceGained > 0 && _character.Level >= Godswar.Server.State.PlayerExperienceCatalog.MaximumLevel)
            {
                await _session.SendAsync(PacketBuilder.TalentExperienceGain(talentExperienceGained), cancellationToken,
                    $"{reason}TalentExperienceGain");
            }
            return;
        }

        var current = Math.Clamp(_character.Experience, 0L, PacketBuilder.MaximumLegacyFighterExperience);
        var gained = Math.Min(gainedExperience, PacketBuilder.MaximumLegacyFighterExperience);
        await _session.SendAsync(PacketBuilder.ExperienceGain(gained, current), cancellationToken,
            $"{reason}ExperienceGain");
    }
}
