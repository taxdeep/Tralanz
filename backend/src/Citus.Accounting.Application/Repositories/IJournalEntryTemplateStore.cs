using Citus.Accounting.Domain.Common;

namespace Citus.Accounting.Application.Repositories;

/// <summary>
/// Line shape persisted in journal_entry_templates.lines (JSONB). Account id
/// is authoritative; code/name are display snapshots captured at save time.
/// </summary>
public sealed record JournalEntryTemplateLine(
    int LineNumber,
    Guid AccountId,
    string AccountCode,
    string AccountName,
    string Direction,
    string AmountMode,
    decimal Amount,
    string Description,
    string Memo);

public sealed record JournalEntryTemplate(
    Guid Id,
    string CompanyId,
    string Name,
    string Description,
    IReadOnlyList<JournalEntryTemplateLine> Lines,
    bool IsActive,
    DateTimeOffset CreatedAt,
    string? CreatedByUserId,
    DateTimeOffset UpdatedAt,
    string? UpdatedByUserId);

public interface IJournalEntryTemplateStore
{
    Task<IReadOnlyList<JournalEntryTemplate>> ListAsync(
        CompanyId companyId,
        bool activeOnly,
        CancellationToken cancellationToken);

    Task<JournalEntryTemplate?> GetAsync(
        CompanyId companyId,
        Guid id,
        CancellationToken cancellationToken);

    Task<JournalEntryTemplate> CreateAsync(
        CompanyId companyId,
        string name,
        string? description,
        IReadOnlyList<JournalEntryTemplateLine> lines,
        string? userId,
        CancellationToken cancellationToken);

    Task<JournalEntryTemplate?> UpdateAsync(
        CompanyId companyId,
        Guid id,
        string name,
        string? description,
        IReadOnlyList<JournalEntryTemplateLine> lines,
        bool isActive,
        string? userId,
        CancellationToken cancellationToken);

    Task<bool> DeleteAsync(
        CompanyId companyId,
        Guid id,
        CancellationToken cancellationToken);
}
