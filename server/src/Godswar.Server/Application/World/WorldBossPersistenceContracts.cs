namespace Godswar.Server.Application.World;

internal interface IWorldBossAreaControlStore
{
    Task<WorldBossAreaActivationResult> ActivateAsync(
        WorldBossAreaActivation activation,
        CancellationToken cancellationToken = default);
}

/// <summary>IG3: the editor's World bosses page (GET /admin/world-bosses, respawn now, reset timer).</summary>
internal interface IWorldBossAdminStore
{
    /// <summary>Every area whose control is still running at <paramref name="readAtUtc"/>: its area bonus
    /// (<c>expires_at</c>) or its boss's return (IG3B: <c>respawn_at</c>, else <c>expires_at</c>) is ahead.</summary>
    Task<IReadOnlyList<WorldBossAdminTimer>> ReadTimersAsync(DateTimeOffset readAtUtc, CancellationToken cancellationToken = default);

    /// <summary>IG3B: moves a running timer's boss return (<c>respawn_at</c>) only; the end of the area bonus
    /// (<c>expires_at</c>) never changes. False when the boss's return is not ahead.</summary>
    Task<bool> SetTimerEndAsync(short mapId, string bossTemplateKey, DateTimeOffset endsAtUtc, DateTimeOffset readAtUtc,
        CancellationToken cancellationToken = default);
}

/// <param name="ExpiresAtUtc">The end of the killers' area EXP bonus (and the natural return).</param>
/// <param name="RespawnAtUtc">IG3B: a GM-moved return (Respawn now / Reset timer); null = at <paramref name="ExpiresAtUtc"/>.</param>
internal sealed record WorldBossAdminTimer(short MapId, string BossTemplateKey, byte ControllingCamp, int BonusBasisPoints,
    DateTimeOffset ActivatedAtUtc, DateTimeOffset ExpiresAtUtc, DateTimeOffset? RespawnAtUtc = null)
{
    /// <summary>When the boss returns.</summary>
    public DateTimeOffset ReturnsAtUtc => RespawnAtUtc ?? ExpiresAtUtc;
}

/// <summary>IG3: set at start-up by the PostgreSQL runtime; null = no database (the admin routes answer 503).</summary>
internal static class WorldBossAdmin
{
    public static IWorldBossAdminStore? Store { get; set; }

    /// <summary>Set at start-up: the published world content, so the boss list can tell a map that places its boss
    /// from one that has no spawn point for it, without opening the map.</summary>
    public static IWorldContentReader? Content { get; set; }
}

internal interface IWorldBossRespawnReader
{
    Task<WorldBossRespawnSnapshot?> ReadActiveAsync(
        WorldBossRespawnReadRequest request,
        CancellationToken cancellationToken = default);
}

internal readonly record struct WorldBossAreaActivation(
    short MapId,
    string BossTemplateKey,
    byte ControllingCamp,
    DateTimeOffset KilledAtUtc,
    string DeathToken);

internal readonly record struct WorldBossRespawnReadRequest(
    short MapId,
    DateTimeOffset ReadAtUtc);

internal sealed record WorldBossAreaControlSnapshot(
    short MapId,
    byte ControllingCamp,
    string BossTemplateKey,
    string DeathToken,
    int BonusBasisPoints,
    DateTimeOffset ActivatedAtUtc,
    DateTimeOffset ExpiresAtUtc);

internal sealed record WorldBossRespawnSnapshot(
    short MapId,
    string BossTemplateKey,
    DateTimeOffset RespawnAtUtc);

internal enum WorldBossAreaActivationDisposition : byte
{
    Committed = 1,
    Duplicate = 2,
    Stale = 3,
    NotConfigured = 4,
    Invalid = 5
}

internal sealed record WorldBossAreaActivationResult(
    WorldBossAreaActivationDisposition Disposition,
    WorldBossAreaControlSnapshot? Control = null)
{
    public bool IsSuccess => Disposition is
        WorldBossAreaActivationDisposition.Committed or
        WorldBossAreaActivationDisposition.Duplicate;

    public static WorldBossAreaActivationResult Committed(
        WorldBossAreaControlSnapshot control) =>
        new(WorldBossAreaActivationDisposition.Committed, control);

    public static WorldBossAreaActivationResult Duplicate(
        WorldBossAreaControlSnapshot control) =>
        new(WorldBossAreaActivationDisposition.Duplicate, control);

    public static WorldBossAreaActivationResult Stale(
        WorldBossAreaControlSnapshot control) =>
        new(WorldBossAreaActivationDisposition.Stale, control);

    public static WorldBossAreaActivationResult NotConfigured() =>
        new(WorldBossAreaActivationDisposition.NotConfigured);

    public static WorldBossAreaActivationResult Invalid() =>
        new(WorldBossAreaActivationDisposition.Invalid);
}

internal static class WorldBossPersistenceContract
{
    public const int MaximumBossTemplateKeyLength = 128;
    public const int MaximumDeathTokenLength = 64;

    public static bool IsValid(WorldBossAreaActivation activation) =>
        activation.MapId >= 0 &&
        activation.ControllingCamp <= 1 &&
        IsBoundedText(
            activation.BossTemplateKey,
            MaximumBossTemplateKeyLength) &&
        IsBoundedText(
            activation.DeathToken,
            MaximumDeathTokenLength) &&
        IsUtc(activation.KilledAtUtc);

    public static void Validate(WorldBossRespawnReadRequest request)
    {
        if (request.MapId < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                "The world-boss map ID cannot be negative.");
        }

        if (!IsUtc(request.ReadAtUtc))
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                "The world-boss read timestamp must be non-default UTC.");
        }
    }

    public static void Validate(WorldBossAreaControlSnapshot control)
    {
        ArgumentNullException.ThrowIfNull(control);
        if (control.MapId < 0 ||
            control.ControllingCamp > 1 ||
            !IsBoundedText(
                control.BossTemplateKey,
                MaximumBossTemplateKeyLength) ||
            !IsBoundedText(
                control.DeathToken,
                MaximumDeathTokenLength) ||
            control.BonusBasisPoints < 0 ||
            !IsUtc(control.ActivatedAtUtc) ||
            !IsUtc(control.ExpiresAtUtc) ||
            control.ExpiresAtUtc <= control.ActivatedAtUtc)
        {
            throw new InvalidDataException(
                "The world-boss area-control projection is invalid.");
        }
    }

    public static void Validate(WorldBossRespawnSnapshot respawn)
    {
        ArgumentNullException.ThrowIfNull(respawn);
        if (respawn.MapId < 0 ||
            !IsBoundedText(
                respawn.BossTemplateKey,
                MaximumBossTemplateKeyLength) ||
            !IsUtc(respawn.RespawnAtUtc))
        {
            throw new InvalidDataException(
                "The world-boss respawn projection is invalid.");
        }
    }

    private static bool IsBoundedText(string? value, int maximumLength) =>
        !string.IsNullOrWhiteSpace(value) &&
        value.Length <= maximumLength &&
        value.IndexOf('\0') < 0;

    private static bool IsUtc(DateTimeOffset value) =>
        value != default && value.Offset == TimeSpan.Zero;
}
