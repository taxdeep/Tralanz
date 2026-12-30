using System.Text.Json;
using Citus.Platform.Core.Imports;

namespace Tests.Platform.Imports;

/// <summary>
/// P2.5 pure logic: RFC 4180 CSV parsing boundaries, field normalization and
/// type errors, mapping validation, row evaluation (existing/batch duplicate
/// business keys), workflow orchestration with a fake store, error CSV export
/// and kind catalog registration invariants.
/// </summary>
public sealed class ImportCoreTests
{
    private static readonly ImportField[] CustomerFields =
    [
        new("displayName", "Display Name", Required: true, MaxLength: 200),
        new("defaultCurrencyCode", "Default Currency", Required: true, MaxLength: 3, Format: ImportFieldFormats.Currency),
        new("email", "Email", Required: false, MaxLength: 254, Format: ImportFieldFormats.Email),
    ];

    [Fact]
    public void Csv_parses_bom_crlf_quoted_commas_doubled_quotes_and_embedded_newlines()
    {
        const string content =
            "\uFEFFName, Email ,Notes\r\n" +
            "\"Acme, Inc.\",\"a@b.co\",\"Line1\r\nLine2 \"\"quoted\"\"\"\r\n" +
            "\r\n" +
            "\"Beta\",b@c.co\r\n";

        var document = ImportCsv.Parse(content);

        Assert.Equal(new[] { "Name", "Email", "Notes" }, document.Headers);
        Assert.Equal(2, document.Rows.Count);

        Assert.Equal(1, document.Rows[0].RowNumber);
        Assert.Equal(
            new[] { "Acme, Inc.", "a@b.co", "Line1\r\nLine2 \"quoted\"" },
            document.Rows[0].Cells);

        Assert.Equal(2, document.Rows[1].RowNumber);
        Assert.Equal(new[] { "Beta", "b@c.co", string.Empty }, document.Rows[1].Cells);
    }

    [Fact]
    public void Csv_handles_lf_and_cr_endings_skips_blank_lines_and_pads_short_rows()
    {
        var document = ImportCsv.Parse("a,b,c\n1,2\n\r\n3,4,\n5,6,7");

        Assert.Equal(new[] { "a", "b", "c" }, document.Headers);
        Assert.Equal(3, document.Rows.Count);
        Assert.Equal(new[] { "1", "2", string.Empty }, document.Rows[0].Cells);
        Assert.Equal(new[] { "3", "4", string.Empty }, document.Rows[1].Cells);
        Assert.Equal(new[] { "5", "6", "7" }, document.Rows[2].Cells);
        Assert.Equal(new[] { 1, 2, 3 }, document.Rows.Select(row => row.RowNumber));
    }

    [Fact]
    public void Csv_does_not_trim_cell_values()
    {
        var document = ImportCsv.Parse("Name\n  spaced  ");
        Assert.Equal(new[] { "  spaced  " }, document.Rows[0].Cells);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \r\n  ")]
    [InlineData("a,b\n")]
    [InlineData("a,,c\n1,2,3")]
    [InlineData(" ,b\n1,2")]
    [InlineData("a,a\n1,2")]
    [InlineData("Name,name\n1,2")]
    [InlineData("a,b\n1,2,3")]
    [InlineData("a\n\"oops")]
    [InlineData("a\n\"x\"y")]
    public void Csv_rejects_malformed_or_empty_input(string? content)
    {
        Assert.Throws<ImportCsvException>(() => ImportCsv.Parse(content));
    }

    [Fact]
    public void Csv_enforces_max_rows_and_max_columns()
    {
        var header = string.Join(',', Enumerable.Range(0, ImportCsv.MaxColumns + 1).Select(i => $"c{i}"));
        Assert.Throws<ImportCsvException>(() => ImportCsv.Parse(header + "\n" + new string('x', 1)));

        var rows = new List<string> { "a,b" };
        for (var i = 0; i < ImportLimits.MaxRows + 1; i++)
        {
            rows.Add("1,2");
        }

        var exception = Assert.Throws<ImportCsvException>(() => ImportCsv.Parse(string.Join('\n', rows)));
        Assert.Contains("more than", exception.Message);
    }

    [Fact]
    public void Csv_accepts_exactly_max_rows()
    {
        var rows = new List<string> { "a,b" };
        for (var i = 0; i < ImportLimits.MaxRows; i++)
        {
            rows.Add($"{i},x");
        }

        var document = ImportCsv.Parse(string.Join('\n', rows));
        Assert.Equal(ImportLimits.MaxRows, document.Rows.Count);
        Assert.Equal(ImportLimits.MaxRows, document.Rows[^1].RowNumber);
    }

    [Fact]
    public void Field_rules_normalize_and_report_required_email_currency_and_max_length_errors()
    {
        var invalid = ImportFieldRules.ValidateAndNormalize(
            CustomerFields,
            new Dictionary<string, string>
            {
                ["displayName"] = "  Acme  ",
                ["defaultCurrencyCode"] = "usd",
                ["email"] = "not-an-email",
            });

        Assert.False(invalid.IsValid);
        Assert.Equal("Acme", invalid.Normalized["displayName"]);
        Assert.Equal("USD", invalid.Normalized["defaultCurrencyCode"]);
        Assert.Equal(new[] { "Email must be a valid email address." }, invalid.Errors);

        var missing = ImportFieldRules.ValidateAndNormalize(
            CustomerFields,
            new Dictionary<string, string>());
        Assert.Equal(
            new[] { "Display Name is required.", "Default Currency is required." },
            missing.Errors);
        Assert.Equal(string.Empty, missing.Normalized["email"]);

        var badCurrency = ImportFieldRules.ValidateAndNormalize(
            CustomerFields,
            new Dictionary<string, string>
            {
                ["displayName"] = "Acme",
                ["defaultCurrencyCode"] = "US",
            });
        Assert.Equal(new[] { "Default Currency must be a 3-letter currency code." }, badCurrency.Errors);

        var tooLong = ImportFieldRules.ValidateAndNormalize(
            CustomerFields,
            new Dictionary<string, string>
            {
                ["displayName"] = new string('x', 201),
                ["defaultCurrencyCode"] = "EUR",
                ["email"] = string.Empty,
            });
        Assert.Equal(new[] { "Display Name must be at most 200 characters." }, tooLong.Errors);

        var valid = ImportFieldRules.ValidateAndNormalize(
            CustomerFields,
            new Dictionary<string, string>
            {
                ["displayName"] = "Acme",
                ["defaultCurrencyCode"] = "eur",
                ["email"] = "billing@acme.test",
            });
        Assert.True(valid.IsValid);
        Assert.Equal("EUR", valid.Normalized["defaultCurrencyCode"]);
    }

    [Fact]
    public void Canonical_text_and_business_key_compare_case_and_whitespace_insensitively()
    {
        Assert.Equal("acme corp", ImportFieldRules.CanonicalText("  Acme   Corp "));
        Assert.Null(ImportFieldRules.CanonicalText("   "));
        Assert.Null(ImportFieldRules.CanonicalText(null));

        Assert.Equal(
            "acme corp",
            ImportFieldRules.BuildBusinessKey(
                ["displayName"],
                new Dictionary<string, string> { ["displayName"] = " Acme  Corp " }));
        Assert.Null(ImportFieldRules.BuildBusinessKey(
            ["displayName"],
            new Dictionary<string, string> { ["displayName"] = " " }));

        var composite = ImportFieldRules.BuildBusinessKey(
            ["displayName", "email"],
            new Dictionary<string, string> { ["displayName"] = "Acme", ["email"] = "A@B.CO" });
        Assert.Equal("acme\u001fa@b.co", composite);

        Assert.Null(ImportFieldRules.BuildBusinessKey([], new Dictionary<string, string>()));
    }

    [Fact]
    public void Kind_catalog_looks_up_case_insensitively_and_rejects_invalid_definitions()
    {
        var kind = new FakeKind();
        var catalog = new ImportKindCatalog([kind]);

        Assert.Single(catalog.All);
        Assert.True(catalog.TryGet(" CUSTOMERS ", out var found));
        Assert.Same(kind, found);
        Assert.False(catalog.TryGet("vendors", out _));

        Assert.Throws<InvalidOperationException>(() =>
            new ImportKindCatalog([new FakeKind { Kind = "Bad Kind" }]));
        Assert.Throws<InvalidOperationException>(() =>
            new ImportKindCatalog([new FakeKind { Fields = Array.Empty<ImportField>() }]));
        Assert.Throws<InvalidOperationException>(() =>
            new ImportKindCatalog([new FakeKind
            {
                Fields =
                [
                    new("displayName", "Display Name", true),
                    new("displayName", "Again", false),
                ],
            }]));
        Assert.Throws<InvalidOperationException>(() =>
            new ImportKindCatalog([new FakeKind { BusinessKeyFields = ["missing"] }]));
        Assert.Throws<InvalidOperationException>(() =>
            new ImportKindCatalog([new FakeKind(), new FakeKind { Kind = "Customers" }]));
    }

    [Fact]
    public void Mapping_validation_trims_skips_blank_fields_and_rejects_invalid_entries()
    {
        var workflow = NewWorkflow(out _, out _);
        var kind = new FakeKind();
        string[] columns = ["Name", "Currency", "E-mail", "Notes"];

        var valid = workflow.ValidateMapping(kind, columns, new Dictionary<string, string>
        {
            [" Name "] = " displayName ",
            ["Currency"] = "defaultCurrencyCode",
            ["E-mail"] = "email",
            ["Notes"] = "   ",
        });
        Assert.True(valid.IsValid);
        Assert.Equal(3, valid.Mapping.Count);
        Assert.Equal("displayName", valid.Mapping["Name"]);
        Assert.Equal("defaultCurrencyCode", valid.Mapping["Currency"]);
        Assert.Equal("email", valid.Mapping["E-mail"]);

        var empty = workflow.ValidateMapping(kind, columns, new Dictionary<string, string>());
        Assert.Equal(new[] { "Map at least one CSV column to an import field." }, empty.Errors);

        var unknownColumn = workflow.ValidateMapping(kind, columns, new Dictionary<string, string>
        {
            ["Missing"] = "displayName",
            ["Currency"] = "defaultCurrencyCode",
        });
        Assert.Contains("CSV column 'Missing' does not exist in the uploaded file.", unknownColumn.Errors);

        var unknownField = workflow.ValidateMapping(kind, columns, new Dictionary<string, string>
        {
            ["Name"] = "displayName",
            ["Currency"] = "defaultCurrencyCode",
            ["Notes"] = "nope",
        });
        Assert.Contains("Unknown field 'nope' for import kind 'customers'.", unknownField.Errors);

        var duplicateField = workflow.ValidateMapping(kind, columns, new Dictionary<string, string>
        {
            ["Name"] = "displayName",
            ["Notes"] = "displayName",
            ["Currency"] = "defaultCurrencyCode",
        });
        Assert.Contains(
            duplicateField.Errors,
            error => error.Contains("more than one column", StringComparison.Ordinal));
        Assert.False(duplicateField.IsValid);

        var missingRequired = workflow.ValidateMapping(kind, columns, new Dictionary<string, string>
        {
            ["Name"] = "displayName",
        });
        Assert.Equal(new[] { "Required field 'Default Currency' is not mapped." }, missingRequired.Errors);

        var tooMany = workflow.ValidateMapping(
            kind,
            columns,
            Enumerable.Range(0, ImportLimits.MaxMappingEntries + 1)
                .ToDictionary(i => $"c{i}", i => i == 0 ? "displayName" : string.Empty));
        Assert.Single(tooMany.Errors);
        Assert.Contains("at most", tooMany.Errors[0]);
    }

    [Fact]
    public async Task Row_evaluator_reports_valid_invalid_existing_and_batch_duplicate_rows_in_row_order()
    {
        var kind = new FakeKind { ExistingKeys = ["existing co"] };
        var mapping = new Dictionary<string, string>
        {
            ["Name"] = "displayName",
            ["Currency"] = "defaultCurrencyCode",
            ["Email"] = "email",
        };

        ImportRowRecord Row(int number, string name, string currency, string email = "") =>
            new(
                number,
                new Dictionary<string, string> { ["Name"] = name, ["Currency"] = currency, ["Email"] = email },
                new Dictionary<string, string>(),
                ImportRowStatuses.Pending,
                Array.Empty<string>());

        var rows = new List<ImportRowRecord>
        {
            Row(3, "  ", "usd"),
            Row(1, "Acme", "usd", "billing@acme.test"),
            Row(4, "Existing Co", "eur"),
            Row(2, " acme ", "eur"),
            Row(5, "Beta", "usd", "bad-email"),
        };

        var entries = await ImportRowEvaluator.EvaluateAsync(
            "C000001",
            rows,
            kind,
            mapping,
            ["existing co"],
            CancellationToken.None);

        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, entries.Select(entry => entry.RowNumber));

        var first = entries[0];
        Assert.Equal(ImportRowStatuses.Valid, first.Status);
        Assert.Equal("USD", first.Normalized["defaultCurrencyCode"]);
        Assert.Equal("billing@acme.test", first.Normalized["email"]);
        Assert.Empty(first.Errors);

        var duplicate = entries[1];
        Assert.Equal(ImportRowStatuses.Invalid, duplicate.Status);
        Assert.Contains("Duplicate Display Name 'acme' in this batch (first seen at row 1).", duplicate.Errors);
        Assert.Equal("EUR", duplicate.Normalized["defaultCurrencyCode"]);
        Assert.Equal(string.Empty, duplicate.Normalized["email"]);

        var missing = entries[2];
        Assert.Equal(ImportRowStatuses.Invalid, missing.Status);
        Assert.Equal(new[] { "Display Name is required." }, missing.Errors);

        var existing = entries[3];
        Assert.Equal(ImportRowStatuses.Invalid, existing.Status);
        Assert.Contains("A customer with Display Name 'Existing Co' already exists.", existing.Errors);

        var badEmail = entries[4];
        Assert.Equal(ImportRowStatuses.Invalid, badEmail.Status);
        Assert.Equal(new[] { "Email must be a valid email address." }, badEmail.Errors);
    }

    [Fact]
    public async Task Row_evaluator_fills_unmapped_fields_with_empty_values_and_skips_blank_keys()
    {
        var kind = new FakeKind();
        var rows = new List<ImportRowRecord>
        {
            new(
                1,
                new Dictionary<string, string> { ["Name"] = "Acme" },
                new Dictionary<string, string>(),
                ImportRowStatuses.Pending,
                Array.Empty<string>()),
        };

        var entries = await ImportRowEvaluator.EvaluateAsync(
            "C000001",
            rows,
            kind,
            new Dictionary<string, string> { ["Name"] = "displayName" },
            Array.Empty<string>(),
            CancellationToken.None);

        var entry = Assert.Single(entries);
        Assert.Equal(ImportRowStatuses.Invalid, entry.Status);
        Assert.Equal(new[] { "Default Currency is required." }, entry.Errors);
        Assert.Equal(string.Empty, entry.Normalized["defaultCurrencyCode"]);
        Assert.Equal(string.Empty, entry.Normalized["email"]);
    }

    [Fact]
    public async Task Validate_batch_rejects_unknown_kind_invalid_state_and_invalid_mapping()
    {
        var workflow = NewWorkflow(out var store, out var kind);
        var batch = NewBatch("customers", ImportBatchStatuses.Uploaded, ["Name", "Currency"]);
        store.Rows.Add(Row(1, "Acme"));

        var unknownKind = await workflow.ValidateBatchAsync(
            batch with { Kind = "nope" },
            "U000001",
            CancellationToken.None);
        Assert.Equal(ImportWriteStatus.InvalidRequest, unknownKind.Status);
        Assert.Contains("Unknown import kind 'nope'.", unknownKind.Message);

        var badState = await workflow.ValidateBatchAsync(
            batch with { Status = ImportBatchStatuses.Committing },
            "U000001",
            CancellationToken.None);
        Assert.Equal(ImportWriteStatus.InvalidState, badState.Status);

        var unmapped = await workflow.ValidateBatchAsync(
            batch with { Mapping = JsonSerializer.SerializeToElement(new Dictionary<string, string>()) },
            "U000001",
            CancellationToken.None);
        Assert.Equal(ImportWriteStatus.InvalidRequest, unmapped.Status);
        Assert.NotNull(unmapped.Errors);
        Assert.Contains("Map at least one CSV column to an import field.", unmapped.Errors!);
        Assert.Null(store.LastEntries);
    }

    [Fact]
    public async Task Validate_batch_persists_normalized_entries_and_returns_the_updated_batch()
    {
        var workflow = NewWorkflow(out var store, out var kind);
        kind.ExistingKeys = ["taken co"];
        var batch = NewBatch(
            "customers",
            ImportBatchStatuses.Uploaded,
            ["Name", "Currency"],
            new Dictionary<string, string>
            {
                ["Name"] = "displayName",
                ["Currency"] = "defaultCurrencyCode",
            });
        store.Rows.Add(Row(1, "Acme", "usd"));
        store.Rows.Add(Row(2, "Taken Co", "eur"));
        var updated = batch with
        {
            Status = ImportBatchStatuses.Validated,
            ValidCount = 1,
            InvalidCount = 1,
            ValidatedAt = DateTimeOffset.UtcNow,
        };
        store.BatchAfterApply = updated;

        var outcome = await workflow.ValidateBatchAsync(batch, "U000001", CancellationToken.None);

        Assert.Equal(ImportWriteStatus.Ok, outcome.Status);
        Assert.Same(updated, outcome.Batch);
        Assert.NotNull(store.LastEntries);
        Assert.Equal(2, store.LastEntries!.Count);
        Assert.Equal(ImportRowStatuses.Valid, store.LastEntries[0].Status);
        Assert.Equal(ImportRowStatuses.Invalid, store.LastEntries[1].Status);
        Assert.Equal("displayName", store.LastMapping!["Name"]);

        store.BatchAfterApply = null;
        var raced = await workflow.ValidateBatchAsync(batch, "U000001", CancellationToken.None);
        Assert.Equal(ImportWriteStatus.InvalidState, raced.Status);
    }

    [Fact]
    public void Error_csv_exports_original_columns_plus_error_for_invalid_and_skipped_rows()
    {
        var batch = NewBatch(
            "customers",
            ImportBatchStatuses.Validated,
            ["Name", "Notes"],
            new Dictionary<string, string> { ["Name"] = "displayName" });
        var rows = new List<ImportRowRecord>
        {
            ErrorRow(1, "Valid", "ok", ImportRowStatuses.Valid),
            new(
                2,
                new Dictionary<string, string> { ["Name"] = "Acme, Inc.", ["Notes"] = "line1\nline2" },
                new Dictionary<string, string>(),
                ImportRowStatuses.Invalid,
                ["Display Name is required.", "x \"q\""]),
            new(
                3,
                new Dictionary<string, string> { ["Name"] = "Skipped Co" },
                new Dictionary<string, string>(),
                ImportRowStatuses.Skipped,
                ["A customer with Display Name 'Skipped Co' already exists."]),
            ErrorRow(4, "Pending", "still", ImportRowStatuses.Pending),
        };

        var csv = ImportWorkflow.BuildErrorCsv(batch, rows);

        var expected =
            "Name,Notes,error\r\n" +
            "\"Acme, Inc.\",\"line1\nline2\",\"Display Name is required.; x \"\"q\"\"\"\r\n" +
            "Skipped Co,,A customer with Display Name 'Skipped Co' already exists.\r\n";
        Assert.Equal(expected, csv);
    }

    [Fact]
    public void Status_helpers_classify_batch_and_row_states()
    {
        Assert.True(ImportBatchStatuses.IsKnown("validated"));
        Assert.False(ImportBatchStatuses.IsKnown("unknown"));
        Assert.True(ImportBatchStatuses.CanMap(ImportBatchStatuses.Uploaded));
        Assert.True(ImportBatchStatuses.CanMap(ImportBatchStatuses.Validated));
        Assert.False(ImportBatchStatuses.CanMap(ImportBatchStatuses.Committing));
        Assert.True(ImportBatchStatuses.CanValidate(ImportBatchStatuses.Uploaded));
        Assert.False(ImportBatchStatuses.CanValidate(ImportBatchStatuses.Completed));
        Assert.True(ImportBatchStatuses.CanCancelDirect(ImportBatchStatuses.Validated));
        Assert.False(ImportBatchStatuses.CanCancelDirect(ImportBatchStatuses.Committing));

        Assert.True(ImportRowStatuses.IsKnown("skipped"));
        Assert.False(ImportRowStatuses.IsKnown("error"));
        Assert.Equal(
            new[] { "pending", "valid", "invalid", "imported", "skipped" },
            ImportRowStatuses.All);
    }

    private static ImportWorkflow NewWorkflow(out FakeImportStore store, out FakeKind kind)
    {
        store = new FakeImportStore();
        kind = new FakeKind();
        return new ImportWorkflow(store, new ImportKindCatalog([kind]));
    }

    private static ImportBatchRecord NewBatch(
        string kind,
        string status,
        IReadOnlyList<string> columns,
        IReadOnlyDictionary<string, string>? mapping = null)
    {
        return new ImportBatchRecord(
            Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"),
            "C000001",
            kind,
            status,
            "customers.csv",
            2,
            0,
            0,
            0,
            0,
            JsonSerializer.SerializeToElement(mapping ?? new Dictionary<string, string>()),
            JsonSerializer.SerializeToElement(new { columns }),
            null,
            "U000001",
            DateTimeOffset.UtcNow,
            null,
            null);
    }

    private static ImportRowRecord Row(int number, string name, string currency = "USD", string status = ImportRowStatuses.Pending) =>
        new(
            number,
            new Dictionary<string, string> { ["Name"] = name, ["Currency"] = currency },
            new Dictionary<string, string>(),
            status,
            Array.Empty<string>());

    private static ImportRowRecord ErrorRow(int number, string name, string notes, string status) =>
        new(
            number,
            new Dictionary<string, string> { ["Name"] = name, ["Notes"] = notes },
            new Dictionary<string, string>(),
            status,
            Array.Empty<string>());

    private sealed class FakeKind : IImportKind
    {
        public string Kind { get; init; } = "customers";

        public string DisplayName { get; init; } = "Customers";

        public string EntityLabel { get; init; } = "Customer";

        public IReadOnlyList<ImportField> Fields { get; init; } = CustomerFields;

        public IReadOnlyList<string> BusinessKeyFields { get; init; } = ["displayName"];

        public IReadOnlyCollection<string> ExistingKeys { get; set; } = Array.Empty<string>();

        public Task<IReadOnlyCollection<string>> ListExistingBusinessKeysAsync(
            string companyId,
            CancellationToken cancellationToken) =>
            Task.FromResult(ExistingKeys);

        public Task<ImportRowValidation> ValidateAsync(
            ImportRowContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult(ImportFieldRules.ValidateAndNormalize(Fields, context.Values));

        public Task<ImportRowOutcome> CommitAsync(
            ImportRowContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult(ImportRowOutcome.Ok("CUS-000001"));
    }

    private sealed class FakeImportStore : IImportStore
    {
        public List<ImportRowRecord> Rows { get; } = new();

        public IReadOnlyList<ImportRowValidationEntry>? LastEntries { get; private set; }

        public IReadOnlyDictionary<string, string>? LastMapping { get; private set; }

        public ImportBatchRecord? BatchAfterApply { get; set; }

        public Task<IReadOnlyList<ImportRowRecord>> ListRowsAsync(
            string companyId,
            Guid batchId,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ImportRowRecord>>(Rows.ToArray());

        public Task<ImportBatchRecord?> ApplyValidationAsync(
            string companyId,
            Guid batchId,
            string? actorUserId,
            IReadOnlyDictionary<string, string> mapping,
            IReadOnlyList<ImportRowValidationEntry> entries,
            CancellationToken cancellationToken)
        {
            LastMapping = mapping;
            LastEntries = entries;
            return Task.FromResult(BatchAfterApply);
        }

        public Task<ImportBatchRecord> CreateBatchAsync(string companyId, string? actorUserId, string kind, string fileName, IReadOnlyList<string> columns, IReadOnlyList<CsvDataRow> rows, CancellationToken cancellationToken) => throw new NotImplementedException();

        public Task<ImportBatchRecord?> GetBatchAsync(string companyId, Guid batchId, CancellationToken cancellationToken) => throw new NotImplementedException();

        public Task<ImportBatchPage> ListBatchesAsync(string companyId, int offset, int limit, CancellationToken cancellationToken) => throw new NotImplementedException();

        public Task<IReadOnlyList<ImportRowRecord>> ListPreviewRowsAsync(string companyId, Guid batchId, int limit, CancellationToken cancellationToken) => throw new NotImplementedException();

        public Task<IReadOnlyList<ImportBatchErrorRow>> ListErrorRowsAsync(string companyId, Guid batchId, int limit, CancellationToken cancellationToken) => throw new NotImplementedException();

        public Task<ImportBatchRecord?> SaveMappingAsync(string companyId, Guid batchId, string? actorUserId, IReadOnlyDictionary<string, string> mapping, CancellationToken cancellationToken) => throw new NotImplementedException();

        public Task<ImportBatchRecord?> TransitionToCommittingAsync(string companyId, Guid batchId, string? actorUserId, bool skipInvalid, CancellationToken cancellationToken) => throw new NotImplementedException();

        public Task<ImportBatchRecord?> SetJobIdAsync(string companyId, Guid batchId, Guid jobId, CancellationToken cancellationToken) => throw new NotImplementedException();

        public Task<ImportBatchRecord?> ResumeFailedAsync(string companyId, Guid batchId, CancellationToken cancellationToken) => throw new NotImplementedException();

        public Task<ImportRowRecord?> GetNextValidRowAsync(string companyId, Guid batchId, int afterRowNumber, CancellationToken cancellationToken) => throw new NotImplementedException();

        public Task<ImportBatchRecord?> MarkRowImportedAsync(string companyId, Guid batchId, int rowNumber, CancellationToken cancellationToken) => throw new NotImplementedException();

        public Task<ImportBatchRecord?> MarkRowFailedAsync(string companyId, Guid batchId, int rowNumber, string error, CancellationToken cancellationToken) => throw new NotImplementedException();

        public Task<ImportBatchRecord?> MarkCompletedAsync(string companyId, Guid batchId, CancellationToken cancellationToken) => throw new NotImplementedException();

        public Task<ImportBatchRecord?> MarkFailedAsync(string companyId, Guid batchId, string error, CancellationToken cancellationToken) => throw new NotImplementedException();

        public Task<ImportBatchRecord?> MarkCancelledAsync(string companyId, Guid batchId, string? actorUserId, CancellationToken cancellationToken) => throw new NotImplementedException();

        public Task<IImportBatchLock> AcquireBatchLockAsync(Guid batchId, CancellationToken cancellationToken) => throw new NotImplementedException();
    }
}
