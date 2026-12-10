namespace Citus.Ui.Shared.Business;

public sealed class CompanyNameUpdateRequest
{
    public CompanyId? CompanyId { get; init; }

    public string CompanyName { get; init; } = string.Empty;
}
