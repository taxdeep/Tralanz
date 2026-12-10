namespace Citus.Platform.Core.Runtime;

public sealed record class AdminPasswordResetResult
{
    public required UserId AccountId { get; init; }

    public required int RevokedSessionCount { get; init; }

    public required DateTimeOffset ResetAtUtc { get; init; }
}
