namespace Citus.SysAdmin.Api.Control;

public sealed class AdminPasswordResetCommand
{
    public string NewPassword { get; init; } = string.Empty;

    public string Reason { get; init; } = string.Empty;
}
