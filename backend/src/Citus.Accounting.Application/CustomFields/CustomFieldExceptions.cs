namespace Citus.Accounting.Application.CustomFields;

/// <summary>
/// Raised by <see cref="Repositories.ICustomFieldStore"/> when a definition
/// would collide with an existing (company, entity, field key) definition —
/// including case-insensitive collisions, matching the unique index.
/// </summary>
public sealed class CustomFieldDuplicateKeyException : InvalidOperationException
{
    public CustomFieldDuplicateKeyException(string message) : base(message)
    {
    }
}
