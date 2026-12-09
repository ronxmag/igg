namespace Godswar.Server.Application.World;

/// <summary>
/// E4 (monster workbench, lead 25 Nov): hand edits on the code-built maps (Atlantis 205, Wonderland 207, Medusa 200/204),
/// where a fixed number would undo the party scaling, are a percent per monster template and stat (hp | attack), from
/// public.monster_template_percent. Applied after the map's curve: HP when a run builds its monsters, attack on every hit.
/// Reloaded with the curves (10 s poll, POST /monsters/reload). No row = 100 = unchanged.
/// </summary>
internal static class MonsterTemplatePercent
{
    private static IReadOnlyDictionary<(short Map, string Template, string Stat), decimal> _rows =
        new Dictionary<(short, string, string), decimal>();

    public static int Count => Volatile.Read(ref _rows).Count;

    public static IReadOnlyDictionary<(short Map, string Template, string Stat), decimal> Snapshot => Volatile.Read(ref _rows);

    public static void Install(IReadOnlyDictionary<(short Map, string Template, string Stat), decimal> rows)
    {
        foreach (var ((map, template, stat), percent) in rows)
        {
            if (map is < 0 or > 255 || string.IsNullOrWhiteSpace(template)) throw new InvalidDataException("template percent: bad key");
            if (stat is not ("hp" or "attack")) throw new InvalidDataException($"template percent stat '{stat}' is not hp/attack");
            if (percent < MonsterCurves.MinimumPercent || percent > MonsterCurves.MaximumPercent)
                throw new InvalidDataException($"template percent {percent} is outside {MonsterCurves.MinimumPercent}-{MonsterCurves.MaximumPercent}");
        }
        Volatile.Write(ref _rows, new Dictionary<(short, string, string), decimal>(rows));
    }

    public static decimal Percent(short mapId, string? templateKey, string stat) =>
        templateKey is not null && Volatile.Read(ref _rows).TryGetValue((mapId, templateKey, stat), out var p) ? p : 100m;

    public static uint ScaleHp(short mapId, string? templateKey, uint health) =>
        MonsterCurves.Scale(health, Percent(mapId, templateKey, MonsterCurves.Hp));

    public static uint ScaleAttack(short mapId, string? templateKey, uint damage) =>
        damage == 0 ? damage : MonsterCurves.Scale(damage, Percent(mapId, templateKey, MonsterCurves.Attack));
}
