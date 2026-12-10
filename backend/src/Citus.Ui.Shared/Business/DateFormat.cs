using System.Globalization;

namespace Citus.Ui.Shared.Business;

/// <summary>
/// Central date formatter. All date display should route through here so the
/// per-company format (<see cref="BusinessCompanySummary.DateFormat"/>, surfaced
/// as <c>BusinessShellState.DateFormat</c>) is honoured in one place. Supported
/// formats are "yyyymmdd" (default, e.g. 2026/12/09) and "mmddyyyy"
/// (e.g. 12/09/2026).
/// </summary>
public static class DateFormat
{
    public const string YyyyMmDd = "yyyymmdd";
    public const string MmDdYyyy = "mmddyyyy";

    /// <summary>Clamp to a supported format; fall back to "yyyymmdd".</summary>
    public static string Normalize(string? format) => format?.Trim().ToLowerInvariant() switch
    {
        MmDdYyyy => MmDdYyyy,
        _ => YyyyMmDd
    };

    /// <summary>The .NET format string for a display-only date (no time).</summary>
    public static string Pattern(string? format) =>
        Normalize(format) == MmDdYyyy ? "MM/dd/yyyy" : "yyyy/MM/dd";

    /// <summary>
    /// Formats a <see cref="DateOnly"/> using the configured format — e.g.
    /// "yyyy/MM/dd" → 2026/12/09, "MM/dd/yyyy" → 12/09/2026.
    /// </summary>
    public static string Format(DateOnly date, string? format) =>
        date.ToString(Pattern(format), CultureInfo.InvariantCulture);

    /// <summary>Formats a nullable <see cref="DateOnly"/>, empty for null.</summary>
    public static string Format(DateOnly? date, string? format) =>
        date.HasValue ? Format(date.Value, format) : string.Empty;

    /// <summary>
    /// Formats the date component of a <see cref="DateTime"/> using the
    /// configured format, dropping the time.
    /// </summary>
    public static string Format(DateTime dateTime, string? format) =>
        dateTime.ToString(Pattern(format), CultureInfo.InvariantCulture);

    /// <summary>Formats a nullable <see cref="DateTime"/> date component.</summary>
    public static string Format(DateTime? dateTime, string? format) =>
        dateTime.HasValue ? Format(dateTime.Value, format) : string.Empty;

    /// <summary>
    /// The edit/format string for a <c>RadzenDatePicker.DateFormat</c> binding —
    /// "yyyy/MM/dd" for the default, "MM/dd/yyyy" for the US layout.
    /// </summary>
    public static string EditFormat(string? format) => Pattern(format);

    /// <summary>The .NET format string for a date plus HH:mm time.</summary>
    public static string DateTimePattern(string? format) =>
        Normalize(format) == MmDdYyyy ? "MM/dd/yyyy HH:mm" : "yyyy/MM/dd HH:mm";

    /// <summary>
    /// Formats a <see cref="DateTime"/> date + time (HH:mm) using the configured
    /// format, preserving the leading "UTC" suffix if requested.
    /// </summary>
    public static string FormatDateTime(DateTime dateTime, string? format, bool utcSuffix = false) =>
        dateTime.ToString(DateTimePattern(format), CultureInfo.InvariantCulture) + (utcSuffix ? " UTC" : string.Empty);

    /// <summary>Formats a nullable <see cref="DateTime"/> date + time (HH:mm).</summary>
    public static string FormatDateTime(DateTime? dateTime, string? format, bool utcSuffix = false) =>
        dateTime.HasValue ? FormatDateTime(dateTime.Value, format, utcSuffix) : string.Empty;

    /// <summary>Formats a <see cref="DateTimeOffset"/> date component (drops time).</summary>
    public static string Format(DateTimeOffset dateTimeOffset, string? format) =>
        dateTimeOffset.ToString(Pattern(format), CultureInfo.InvariantCulture);

    /// <summary>Formats a nullable <see cref="DateTimeOffset"/> date component.</summary>
    public static string Format(DateTimeOffset? dateTimeOffset, string? format) =>
        dateTimeOffset.HasValue ? Format(dateTimeOffset.Value, format) : string.Empty;

    /// <summary>Formats a <see cref="DateTimeOffset"/> date + time (HH:mm).</summary>
    public static string FormatDateTime(DateTimeOffset dateTimeOffset, string? format, bool utcSuffix = false) =>
        dateTimeOffset.ToString(DateTimePattern(format), CultureInfo.InvariantCulture) + (utcSuffix ? " UTC" : string.Empty);

    /// <summary>Formats a nullable <see cref="DateTimeOffset"/> date + time (HH:mm).</summary>
    public static string FormatDateTime(DateTimeOffset? dateTimeOffset, string? format, bool utcSuffix = false) =>
        dateTimeOffset.HasValue ? FormatDateTime(dateTimeOffset.Value, format, utcSuffix) : string.Empty;
}
