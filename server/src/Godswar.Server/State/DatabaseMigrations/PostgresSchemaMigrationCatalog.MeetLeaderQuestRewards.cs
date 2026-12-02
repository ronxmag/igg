namespace Godswar.Server.State;

internal static partial class PostgresSchemaMigrationCatalog
{
    /// <summary>
    /// Gives both faction versions of Meet the Leader the four class weapon
    /// choices, with the requested quality and grade.
    /// </summary>
    private static PostgresSchemaMigration CreateMeetLeaderQuestRewards() =>
        new(
            "20261202_246_meet_leader_quest_reward_slots",
            "Set Meet the Leader class weapon reward choices",
            """
            INSERT INTO public.quest_reward_slots (
                quest_id, slot_index, item_id, item_quality, item_grade
            )
            VALUES
                (519, 0, 1000, 8, 10),
                (519, 1, 1400, 8, 10),
                (519, 2, 1700, 8, 10),
                (519, 3, 1800, 8, 10),
                (1519, 0, 1000, 8, 10),
                (1519, 1, 1400, 8, 10),
                (1519, 2, 1700, 8, 10),
                (1519, 3, 1800, 8, 10)
            ON CONFLICT (quest_id, slot_index) DO UPDATE
            SET item_id = EXCLUDED.item_id,
                item_quality = EXCLUDED.item_quality,
                item_grade = EXCLUDED.item_grade;
            """);
}
