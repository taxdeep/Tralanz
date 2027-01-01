using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Citus.Accounting.Application.Integrity;
using Citus.Accounting.Infrastructure.Integrity;

namespace Citus.ConsoleApp;

/// <summary>
/// integrity-check: ledger self-consistency and cross-report agreement.
/// report-fingerprint: deterministic report figures, diffed across a deploy.
/// Both are read-only.
/// </summary>
internal static class IntegrityCommands
{
    private const int DefaultSamples = 10;

    public static async Task<int> IntegrityCheckAsync(string connectionString, string[] args)
    {
        var options = Options.Parse(args);
        var runner = new LedgerIntegrityRunner(connectionString);
        var companies = await runner.ListCompaniesAsync(options.Company, CancellationToken.None);
        var issues = new List<IntegrityIssue>();
        foreach (var company in companies)
        {
            issues.AddRange(await runner.CheckAsync(company, options.AsOf, CancellationToken.None));
        }

        var errors = issues.Count(static i => i.Severity == IntegritySeverity.Error);
        var warnings = issues.Count - errors;

        if (options.Json)
        {
            var json = JsonSerializer.Serialize(
                new { asOf = options.AsOf.ToString("yyyy-MM-dd"), companies, errors, warnings, issues },
                new JsonSerializerOptions { WriteIndented = true, Converters = { new JsonStringEnumConverter() } });
            Console.WriteLine(json);
        }
        else
        {
            Console.WriteLine($"Ledger integrity check · as of {options.AsOf:yyyy-MM-dd} · {companies.Count} compan{(companies.Count == 1 ? "y" : "ies")}");
            foreach (var company in companies)
            {
                var own = issues.Where(i => i.CompanyId == company).ToList();
                Console.WriteLine();
                Console.WriteLine($"{company}  errors {own.Count(static i => i.Severity == IntegritySeverity.Error)}  warnings {own.Count(static i => i.Severity == IntegritySeverity.Warning)}");
                foreach (var group in own.GroupBy(static i => (i.Severity, i.Check)).OrderBy(static g => g.Key.Severity).ThenBy(static g => g.Key.Check))
                {
                    Console.WriteLine($"  [{group.Key.Severity.ToString().ToLowerInvariant()}] {group.Key.Check} ({group.Count()})");
                    foreach (var issue in group.Take(options.Samples))
                    {
                        var diff = issue.Difference is { } d ? $" (diff {d.ToString("0.00", CultureInfo.InvariantCulture)})" : string.Empty;
                        Console.WriteLine($"      {issue.Subject}: {issue.Detail}{diff}");
                    }

                    if (group.Count() > options.Samples)
                    {
                        Console.WriteLine($"      … {group.Count() - options.Samples} more (use --json for all)");
                    }
                }
            }

            Console.WriteLine();
            Console.WriteLine($"RESULT: {(errors == 0 ? "PASS" : "FAIL")} ({errors} error(s), {warnings} warning(s))");
        }

        return errors > 0 ? 2 : 0;
    }

    public static async Task<int> ReportFingerprintAsync(string connectionString, string[] args)
    {
        var options = Options.Parse(args);
        var runner = new LedgerIntegrityRunner(connectionString);
        foreach (var company in await runner.ListCompaniesAsync(options.Company, CancellationToken.None))
        {
            var reports = await runner.LoadReportsAsync(company, options.AsOf, CancellationToken.None);
            foreach (var line in ReportFingerprintBuilder.Build(reports, options.Expand))
            {
                Console.WriteLine(line);
            }
        }

        return 0;
    }

    private sealed record Options(string? Company, DateOnly AsOf, bool Json, int Samples, bool Expand)
    {
        public static Options Parse(string[] args)
        {
            string? company = null;
            var asOf = DateOnly.FromDateTime(DateTime.Today);
            var json = false;
            var samples = DefaultSamples;
            var expand = false;
            for (var i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--company":
                        company = Value(args, ref i).Trim().ToUpperInvariant();
                        break;
                    case "--as-of":
                        asOf = DateOnly.ParseExact(Value(args, ref i), "yyyy-MM-dd", CultureInfo.InvariantCulture);
                        break;
                    case "--json":
                        json = true;
                        break;
                    case "--expand":
                        expand = true;
                        break;
                    case "--samples":
                        samples = int.Parse(Value(args, ref i), CultureInfo.InvariantCulture);
                        break;
                    default:
                        throw new ArgumentException($"Unknown option '{args[i]}'.");
                }
            }

            return new Options(company, asOf, json, samples, expand);
        }

        private static string Value(string[] args, ref int i) =>
            ++i < args.Length ? args[i] : throw new ArgumentException($"Option '{args[i - 1]}' needs a value.");
    }
}
