using System.Text.Json;
using Citus.Accounting.Application.Abstractions;
using Citus.Accounting.Application.CustomFields;
using Citus.Accounting.Application.Repositories;
using Modules.CompanyAccess.Permissions;
using SharedKernel.Identity;

namespace Citus.Accounting.Application.Tests;

/// <summary>
/// P2.1 workflow rules against in-memory fakes: definition CRUD outcomes,
/// forbidden / unknown / cross-company entities, read-side field filtering,
/// unknown / inactive / required / full-replacement value semantics, write
/// permission ordering and permission-filtered audit payloads.
/// </summary>
public sealed class CustomFieldWorkflowTests
{
    private static readonly CompanyId Company = CompanyId.FromOrdinal(1);
    private static readonly CompanyId OtherCompany = CompanyId.FromOrdinal(2);
    private static readonly UserId User = UserId.FromOrdinal(3);
    private static readonly Guid CustomerId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid VendorId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private const string CustomerView = "ar.customer.view";
    private const string CustomerEdit = "ar.customer.edit";
    private const string VendorView = "ap.vendor.view";
    private const string VendorEdit = "ap.vendor.edit";
    private const string SecretView = "settings.permissions.view";

    // ------------------------------------------------------------------
    // Definition management
    // ------------------------------------------------------------------

    [Fact]
    public async Task CreateDefinition_RejectsForbiddenEntityBeforeStoreIsTouched()
    {
        var store = new FakeCustomFieldStore();
        var workflow = NewWorkflow(store);

        var outcome = await workflow.CreateDefinitionAsync(
            Company,
            NewDraft(entity: "journal_entries"),
            User,
            CancellationToken.None);

        Assert.Equal(CustomFieldOperationStatus.Invalid, outcome.Status);
        Assert.Contains(outcome.Issues, issue => issue.Code == "CF_ENTITY_FORBIDDEN");
        Assert.Empty(store.Definitions);
    }

    [Fact]
    public async Task CreateDefinition_MapsDuplicateKeyToConflict()
    {
        var store = new FakeCustomFieldStore();
        var workflow = NewWorkflow(store);

        var first = await workflow.CreateDefinitionAsync(Company, NewDraft(key: "tier"), User, CancellationToken.None);
        Assert.Equal(CustomFieldOperationStatus.Ok, first.Status);

        var second = await workflow.CreateDefinitionAsync(Company, NewDraft(key: "tier"), User, CancellationToken.None);
        Assert.Equal(CustomFieldOperationStatus.Conflict, second.Status);
        Assert.Single(store.Definitions);
    }

    [Fact]
    public async Task ListDefinitions_RejectsUnknownEntityFilter()
    {
        var workflow = NewWorkflow(new FakeCustomFieldStore());

        var outcome = await workflow.ListDefinitionsAsync(Company, "invoices", includeInactive: true, CancellationToken.None);

        Assert.Equal(CustomFieldOperationStatus.Invalid, outcome.Status);
        Assert.NotNull(outcome.Message);
    }

    [Fact]
    public async Task UpdateAndToggleMissingDefinitionReportNotFound()
    {
        var workflow = NewWorkflow(new FakeCustomFieldStore());

        var update = await workflow.UpdateDefinitionAsync(Company, Guid.NewGuid(), NewDraft(), User, CancellationToken.None);
        Assert.Equal(CustomFieldOperationStatus.NotFound, update.Status);

        var toggle = await workflow.SetDefinitionActiveAsync(Company, Guid.NewGuid(), false, User, CancellationToken.None);
        Assert.Equal(CustomFieldOperationStatus.NotFound, toggle.Status);
    }

    [Fact]
    public async Task DeleteDefinition_MapsStoreOutcomesToResults()
    {
        var store = new FakeCustomFieldStore();
        var customers = new FakeCustomerStore();
        customers.Add(Customer(CustomerId, Company));
        var workflow = NewWorkflow(store, customers: customers, granted: [CustomerView, CustomerEdit]);
        var definition = await CreateAsync(workflow, "customers", "tier", "text");

        var deleted = await workflow.DeleteDefinitionAsync(Company, definition.Id, CancellationToken.None);
        Assert.Equal(CustomFieldDeleteStatus.Deleted, deleted.Status);

        var missing = await workflow.DeleteDefinitionAsync(Company, definition.Id, CancellationToken.None);
        Assert.Equal(CustomFieldDeleteStatus.NotFound, missing.Status);

        var inUse = await CreateAsync(workflow, "customers", "tier", "text");
        var saved = await workflow.SaveValuesAsync(
            Company,
            User,
            "customers",
            CustomerId,
            new Dictionary<string, JsonElement> { ["tier"] = Json("gold") },
            CancellationToken.None);
        Assert.Equal(CustomFieldOperationStatus.Ok, saved.Status);
        var blocked = await workflow.DeleteDefinitionAsync(Company, inUse.Id, CancellationToken.None);
        Assert.Equal(CustomFieldDeleteStatus.HasValues, blocked.Status);
        Assert.Contains("Deactivate", blocked.Message);
    }

    // ------------------------------------------------------------------
    // Value reads
    // ------------------------------------------------------------------

    [Fact]
    public async Task GetValues_RejectsNonWhitelistedEntity()
    {
        var workflow = NewWorkflow(new FakeCustomFieldStore());

        var outcome = await workflow.GetValuesAsync(Company, User, "accounts", CustomerId, CancellationToken.None);

        Assert.Equal(CustomFieldOperationStatus.Invalid, outcome.Status);
    }

    [Fact]
    public async Task GetValues_ReturnsNotFoundWhenEntityIsOutsideActiveCompany()
    {
        var store = new FakeCustomFieldStore();
        var customers = new FakeCustomerStore();
        customers.Add(Customer(CustomerId, Company));
        var workflow = NewWorkflow(store, customers: customers, granted: [CustomerView]);

        // Same id, but the caller context is the other company -> 404.
        var outcome = await workflow.GetValuesAsync(OtherCompany, User, "customers", CustomerId, CancellationToken.None);

        Assert.Equal(CustomFieldOperationStatus.NotFound, outcome.Status);
    }

    [Fact]
    public async Task GetValues_ForbidsCallerWithoutEntityReadToken()
    {
        var store = new FakeCustomFieldStore();
        var customers = new FakeCustomerStore();
        customers.Add(Customer(CustomerId, Company));
        var workflow = NewWorkflow(store, customers: customers, granted: []);
        await CreateAsync(workflow, "customers", "tier", "text");

        var outcome = await workflow.GetValuesAsync(Company, User, "customers", CustomerId, CancellationToken.None);

        Assert.Equal(CustomFieldOperationStatus.Forbidden, outcome.Status);
    }

    [Fact]
    public async Task GetValues_OmitsFieldsTheCallerCannotRead()
    {
        var store = new FakeCustomFieldStore();
        var customers = new FakeCustomerStore();
        customers.Add(Customer(CustomerId, Company));
        var workflow = NewWorkflow(store, customers: customers, granted: [CustomerView, CustomerEdit]);
        await CreateAsync(workflow, "customers", "tier", "text", displayOrder: 2);
        await CreateAsync(workflow, "customers", "segment", "text", displayOrder: 1);
        await CreateAsync(workflow, "customers", "risk_score", "number", readPermission: SecretView);

        var outcome = await workflow.GetValuesAsync(Company, User, "customers", CustomerId, CancellationToken.None);

        Assert.Equal(CustomFieldOperationStatus.Ok, outcome.Status);
        // Ordered by display order, then key; the secret field is absent entirely.
        Assert.Equal(["segment", "tier"], outcome.View!.Fields.Select(field => field.Definition.FieldKey).ToArray());
        Assert.All(outcome.View.Fields, field => Assert.True(field.CanWrite));
    }

    [Fact]
    public async Task GetValues_ReturnsReadOnlyFieldForCallerWithoutWritePermission()
    {
        var store = new FakeCustomFieldStore();
        var customers = new FakeCustomerStore();
        customers.Add(Customer(CustomerId, Company));
        var workflow = NewWorkflow(store, customers: customers, granted: [CustomerView]);
        await CreateAsync(workflow, "customers", "tier", "text", writePermission: CustomerEdit);

        var outcome = await workflow.GetValuesAsync(Company, User, "customers", CustomerId, CancellationToken.None);

        Assert.Equal(CustomFieldOperationStatus.Ok, outcome.Status);
        var field = Assert.Single(outcome.View!.Fields);
        Assert.False(field.CanWrite);
    }

    // ------------------------------------------------------------------
    // Value writes
    // ------------------------------------------------------------------

    [Fact]
    public async Task SaveValues_RejectsUnknownKeys()
    {
        var store = new FakeCustomFieldStore();
        var customers = new FakeCustomerStore();
        customers.Add(Customer(CustomerId, Company));
        var workflow = NewWorkflow(store, customers: customers, granted: [CustomerView, CustomerEdit]);
        await CreateAsync(workflow, "customers", "tier", "text");

        var outcome = await workflow.SaveValuesAsync(
            Company,
            User,
            "customers",
            CustomerId,
            new Dictionary<string, JsonElement> { ["ghost"] = Json("x") },
            CancellationToken.None);

        Assert.Equal(CustomFieldOperationStatus.Invalid, outcome.Status);
        Assert.True(outcome.FieldErrors.ContainsKey("ghost"));
        Assert.Null(store.LastStoredValues);
    }

    [Fact]
    public async Task SaveValues_RequiresRequiredFields()
    {
        var store = new FakeCustomFieldStore();
        var customers = new FakeCustomerStore();
        customers.Add(Customer(CustomerId, Company));
        var workflow = NewWorkflow(store, customers: customers, granted: [CustomerView, CustomerEdit]);
        await CreateAsync(workflow, "customers", "tier", "text", rules: new CustomFieldValidationRules { Required = true });

        var outcome = await workflow.SaveValuesAsync(
            Company,
            User,
            "customers",
            CustomerId,
            new Dictionary<string, JsonElement>(),
            CancellationToken.None);

        Assert.Equal(CustomFieldOperationStatus.Invalid, outcome.Status);
        Assert.True(outcome.FieldErrors.ContainsKey("tier"));
        Assert.Contains("required", outcome.FieldErrors["tier"]);
        Assert.Null(store.LastStoredValues);
    }

    [Fact]
    public async Task SaveValues_ReplacesTheWholeValueSetAndClearsOmittedFields()
    {
        var store = new FakeCustomFieldStore();
        var customers = new FakeCustomerStore();
        customers.Add(Customer(CustomerId, Company));
        var workflow = NewWorkflow(store, customers: customers, granted: [CustomerView, CustomerEdit]);
        await CreateAsync(workflow, "customers", "tier", "text");
        await CreateAsync(workflow, "customers", "region", "text");

        var first = await workflow.SaveValuesAsync(
            Company,
            User,
            "customers",
            CustomerId,
            new Dictionary<string, JsonElement> { ["tier"] = Json("gold"), ["region"] = Json("north") },
            CancellationToken.None);
        Assert.Equal(CustomFieldOperationStatus.Ok, first.Status);

        // Second write submits only one key: full replacement drops the other.
        var second = await workflow.SaveValuesAsync(
            Company,
            User,
            "customers",
            CustomerId,
            new Dictionary<string, JsonElement> { ["tier"] = Json("silver") },
            CancellationToken.None);

        Assert.Equal(CustomFieldOperationStatus.Ok, second.Status);
        Assert.Equal(["tier"], store.LastStoredValues!.Keys.ToArray());
        Assert.Equal("silver", store.LastStoredValues["tier"].GetString());
        var tierView = second.View!.Fields.Single(field => field.Definition.FieldKey == "tier");
        Assert.Equal("silver", tierView.Value!.Value.GetString());
        Assert.Null(second.View.Fields.Single(field => field.Definition.FieldKey == "region").Value);
    }

    [Fact]
    public async Task SaveValues_PreservesExistingValuesOfFieldsTheActorCannotWrite()
    {
        var store = new FakeCustomFieldStore();
        var customers = new FakeCustomerStore();
        customers.Add(Customer(CustomerId, Company));
        var workflow = NewWorkflow(store, customers: customers, granted: [CustomerView, CustomerEdit]);
        await CreateAsync(workflow, "customers", "tier", "text", writePermission: "settings.custom_fields.manage");
        await CreateAsync(workflow, "customers", "region", "text");
        await store.SaveValuesAsync(
            Company,
            "customers",
            CustomerId,
            new Dictionary<string, JsonElement> { ["tier"] = Json("gold") },
            new Dictionary<string, JsonElement>(),
            new Dictionary<string, JsonElement>(),
            User.Value,
            CancellationToken.None);

        var outcome = await workflow.SaveValuesAsync(
            Company,
            User,
            "customers",
            CustomerId,
            new Dictionary<string, JsonElement> { ["region"] = Json("north") },
            CancellationToken.None);

        Assert.Equal(CustomFieldOperationStatus.Ok, outcome.Status);
        Assert.Equal(["region", "tier"], store.LastStoredValues!.Keys.OrderBy(key => key).ToArray());
        Assert.Equal("gold", store.LastStoredValues["tier"].GetString());
        Assert.Equal("north", store.LastStoredValues["region"].GetString());
    }

    [Fact]
    public async Task SaveValues_DoesNotEnforceRequiredOnFieldsTheActorCannotWrite()
    {
        var store = new FakeCustomFieldStore();
        var customers = new FakeCustomerStore();
        customers.Add(Customer(CustomerId, Company));
        var workflow = NewWorkflow(store, customers: customers, granted: [CustomerView, CustomerEdit]);
        await CreateAsync(workflow, "customers", "tier", "text",
            rules: new CustomFieldValidationRules { Required = true },
            writePermission: "settings.custom_fields.manage");
        await CreateAsync(workflow, "customers", "region", "text");

        var outcome = await workflow.SaveValuesAsync(
            Company,
            User,
            "customers",
            CustomerId,
            new Dictionary<string, JsonElement> { ["region"] = Json("north") },
            CancellationToken.None);

        Assert.Equal(CustomFieldOperationStatus.Ok, outcome.Status);
        var tierField = outcome.View!.Fields.Single(field => field.Definition.FieldKey == "tier");
        Assert.False(tierField.CanWrite);
        Assert.Null(tierField.Value);
    }

    [Fact]
    public async Task SaveValues_IgnoresValuesSubmittedForInactiveDefinitions()
    {
        var store = new FakeCustomFieldStore();
        var customers = new FakeCustomerStore();
        customers.Add(Customer(CustomerId, Company));
        var workflow = NewWorkflow(store, customers: customers, granted: [CustomerView, CustomerEdit]);
        await CreateAsync(workflow, "customers", "tier", "text");
        await CreateAsync(workflow, "customers", "legacy", "text", isActive: false);

        var outcome = await workflow.SaveValuesAsync(
            Company,
            User,
            "customers",
            CustomerId,
            new Dictionary<string, JsonElement> { ["tier"] = Json("gold"), ["legacy"] = Json("ignored") },
            CancellationToken.None);

        Assert.Equal(CustomFieldOperationStatus.Ok, outcome.Status);
        Assert.Equal(["tier"], store.LastStoredValues!.Keys.ToArray());
        Assert.Equal(["tier"], outcome.View!.Fields.Select(field => field.Definition.FieldKey).ToArray());
    }

    [Fact]
    public async Task SaveValues_RejectsInvalidValueWithFieldError()
    {
        var store = new FakeCustomFieldStore();
        var customers = new FakeCustomerStore();
        customers.Add(Customer(CustomerId, Company));
        var workflow = NewWorkflow(store, customers: customers, granted: [CustomerView, CustomerEdit]);
        await CreateAsync(workflow, "customers", "seats", "number", rules: new CustomFieldValidationRules { Min = "1" });

        var outcome = await workflow.SaveValuesAsync(
            Company,
            User,
            "customers",
            CustomerId,
            new Dictionary<string, JsonElement> { ["seats"] = Json(0) },
            CancellationToken.None);

        Assert.Equal(CustomFieldOperationStatus.Invalid, outcome.Status);
        Assert.True(outcome.FieldErrors.ContainsKey("seats"));
        Assert.Null(store.LastStoredValues);
    }

    [Fact]
    public async Task SaveValues_ForbidsCallerWithoutEntityWriteToken()
    {
        var store = new FakeCustomFieldStore();
        var customers = new FakeCustomerStore();
        customers.Add(Customer(CustomerId, Company));
        var workflow = NewWorkflow(store, customers: customers, granted: [CustomerView]);
        await CreateAsync(workflow, "customers", "tier", "text");

        var outcome = await workflow.SaveValuesAsync(
            Company,
            User,
            "customers",
            CustomerId,
            new Dictionary<string, JsonElement> { ["tier"] = Json("gold") },
            CancellationToken.None);

        Assert.Equal(CustomFieldOperationStatus.Forbidden, outcome.Status);
        Assert.Null(store.LastStoredValues);
    }

    [Fact]
    public async Task SaveValues_ChecksFieldWritePermissionBeforeValueValidation()
    {
        var store = new FakeCustomFieldStore();
        var customers = new FakeCustomerStore();
        customers.Add(Customer(CustomerId, Company));
        var workflow = NewWorkflow(store, customers: customers, granted: [CustomerView, CustomerEdit]);
        await CreateAsync(workflow, "customers", "seats", "number", writePermission: "settings.custom_fields.manage");

        // The submitted value is also invalid (wrong type) — the caller must
        // still see 403 rather than learning anything about the value rules.
        var outcome = await workflow.SaveValuesAsync(
            Company,
            User,
            "customers",
            CustomerId,
            new Dictionary<string, JsonElement> { ["seats"] = Json("not-a-number") },
            CancellationToken.None);

        Assert.Equal(CustomFieldOperationStatus.Forbidden, outcome.Status);
        Assert.Empty(outcome.FieldErrors);
        Assert.Null(store.LastStoredValues);
    }

    [Fact]
    public async Task SaveValues_AuditPayloadExcludesFieldsTheActorCannotRead()
    {
        var store = new FakeCustomFieldStore();
        var customers = new FakeCustomerStore();
        customers.Add(Customer(CustomerId, Company));
        var workflow = NewWorkflow(store, customers: customers, granted: [CustomerView, CustomerEdit]);
        await CreateAsync(workflow, "customers", "tier", "text");
        await CreateAsync(workflow, "customers", "internal_note", "text", readPermission: SecretView);

        var outcome = await workflow.SaveValuesAsync(
            Company,
            User,
            "customers",
            CustomerId,
            new Dictionary<string, JsonElement>
            {
                ["tier"] = Json("gold"),
                ["internal_note"] = Json("vip escalation"),
            },
            CancellationToken.None);

        Assert.Equal(CustomFieldOperationStatus.Ok, outcome.Status);
        // Stored values keep both fields…
        Assert.Equal(["internal_note", "tier"], store.LastStoredValues!.Keys.OrderBy(key => key).ToArray());
        // …but the audit payload only includes the readable one.
        Assert.Equal(["tier"], store.LastAuditAfter!.Keys.ToArray());
        Assert.Empty(store.LastAuditBefore!);
        Assert.Equal(["tier"], outcome.View!.Fields.Select(field => field.Definition.FieldKey).ToArray());
    }

    [Fact]
    public async Task SaveValues_RejectsEntityOutsideActiveCompany()
    {
        var store = new FakeCustomFieldStore();
        var customers = new FakeCustomerStore();
        customers.Add(Customer(CustomerId, Company));
        var workflow = NewWorkflow(store, customers: customers, granted: [CustomerView, CustomerEdit]);
        await CreateAsync(workflow, "customers", "tier", "text");

        var outcome = await workflow.SaveValuesAsync(
            OtherCompany,
            User,
            "customers",
            CustomerId,
            new Dictionary<string, JsonElement> { ["tier"] = Json("gold") },
            CancellationToken.None);

        Assert.Equal(CustomFieldOperationStatus.NotFound, outcome.Status);
    }

    [Fact]
    public async Task VendorValues_UseVendorEntityTokens()
    {
        var store = new FakeCustomFieldStore();
        var vendors = new FakeVendorStore();
        vendors.Add(Vendor(VendorId, Company));
        var workflow = NewWorkflow(store, vendors: vendors, granted: [VendorView, VendorEdit]);
        await CreateAsync(workflow, "vendors", "tax_class", "select", options: [new("standard", "Standard")]);

        var saved = await workflow.SaveValuesAsync(
            Company,
            User,
            "vendors",
            VendorId,
            new Dictionary<string, JsonElement> { ["tax_class"] = Json("standard") },
            CancellationToken.None);

        Assert.Equal(CustomFieldOperationStatus.Ok, saved.Status);
        var loaded = await workflow.GetValuesAsync(Company, User, "vendors", VendorId, CancellationToken.None);
        Assert.Equal(CustomFieldOperationStatus.Ok, loaded.Status);
        Assert.Equal("standard", Assert.Single(loaded.View!.Fields).Value!.Value.GetString());
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static CustomFieldWorkflow NewWorkflow(
        FakeCustomFieldStore store,
        FakeCustomerStore? customers = null,
        FakeVendorStore? vendors = null,
        string[]? granted = null) =>
        new(store, customers ?? new FakeCustomerStore(), vendors ?? new FakeVendorStore(), new FakePermissionEvaluator(granted ?? []));

    private static async Task<CustomFieldDefinitionRecord> CreateAsync(
        CustomFieldWorkflow workflow,
        string entity,
        string key,
        string type,
        IReadOnlyList<CustomFieldOption>? options = null,
        CustomFieldValidationRules? rules = null,
        string? readPermission = null,
        string? writePermission = null,
        int displayOrder = 0,
        bool isActive = true)
    {
        var outcome = await workflow.CreateDefinitionAsync(
            Company,
            NewDraft(entity, key, type, options, rules, readPermission, writePermission, displayOrder, isActive),
            User,
            CancellationToken.None);
        Assert.Equal(CustomFieldOperationStatus.Ok, outcome.Status);
        return outcome.Definition!;
    }

    private static CustomFieldDefinitionDraft NewDraft(
        string entity = "customers",
        string key = "tier",
        string type = "text",
        IReadOnlyList<CustomFieldOption>? options = null,
        CustomFieldValidationRules? rules = null,
        string? readPermission = null,
        string? writePermission = null,
        int displayOrder = 0,
        bool isActive = true) =>
        new(
            entity,
            key,
            key.Replace('_', ' '),
            type,
            options ?? Array.Empty<CustomFieldOption>(),
            rules ?? new CustomFieldValidationRules(),
            readPermission,
            writePermission,
            displayOrder,
            isActive);

    private static JsonElement Json<T>(T value) => JsonSerializer.SerializeToElement(value);

    private static CustomerRecord Customer(Guid id, CompanyId company) => new(
        id, company, "CUS-000001", "CUS-000001", "Acme", "CAD",
        null, null, null, null, null, null, null, null, null, null, true,
        DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    private static VendorRecord Vendor(Guid id, CompanyId company) => new(
        id, company, "VEN-000001", "VEN-000001", "Supplier", "CAD",
        null, null, null, null, null, null, null, null, null, null, true,
        DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    // ------------------------------------------------------------------
    // Fakes
    // ------------------------------------------------------------------

    private sealed class FakeCustomFieldStore : ICustomFieldStore
    {
        private readonly List<CustomFieldDefinitionRecord> _definitions = new();
        private readonly Dictionary<(string Company, string Entity, Guid EntityId), Dictionary<string, JsonElement>> _values = new();

        public IReadOnlyList<CustomFieldDefinitionRecord> Definitions => _definitions;
        public Dictionary<string, JsonElement>? LastStoredValues { get; private set; }
        public Dictionary<string, JsonElement>? LastAuditBefore { get; private set; }
        public Dictionary<string, JsonElement>? LastAuditAfter { get; private set; }
        public bool LastCreatedDraftIsDuplicate { get; private set; }

        public Task<IReadOnlyList<CustomFieldDefinitionRecord>> ListDefinitionsAsync(
            CompanyId companyId,
            string? entityName,
            bool includeInactive,
            CancellationToken cancellationToken)
        {
            IReadOnlyList<CustomFieldDefinitionRecord> rows = _definitions
                .Where(d => d.CompanyId == companyId.Value)
                .Where(d => entityName is null || d.EntityName == entityName)
                .Where(d => includeInactive || d.IsActive)
                .ToList();
            return Task.FromResult(rows);
        }

        public Task<CustomFieldDefinitionRecord?> GetDefinitionAsync(
            CompanyId companyId,
            Guid id,
            CancellationToken cancellationToken) =>
            Task.FromResult(_definitions.FirstOrDefault(d => d.CompanyId == companyId.Value && d.Id == id));

        public Task<CustomFieldDefinitionRecord> CreateDefinitionAsync(
            CompanyId companyId,
            CustomFieldDefinitionDraft draft,
            string? userId,
            CancellationToken cancellationToken)
        {
            if (_definitions.Any(d =>
                    d.CompanyId == companyId.Value &&
                    d.EntityName == draft.EntityName &&
                    string.Equals(d.FieldKey, draft.FieldKey, StringComparison.OrdinalIgnoreCase)))
            {
                throw new CustomFieldDuplicateKeyException($"Duplicate key '{draft.FieldKey}'.");
            }

            var record = new CustomFieldDefinitionRecord(
                Guid.NewGuid(), companyId.Value!, draft.EntityName, draft.FieldKey, draft.Label, draft.FieldType,
                draft.Options, draft.Validation, draft.ReadPermission, draft.WritePermission, draft.DisplayOrder,
                draft.IsActive, DateTimeOffset.UtcNow, userId, DateTimeOffset.UtcNow, userId);
            _definitions.Add(record);
            return Task.FromResult(record);
        }

        public Task<CustomFieldDefinitionRecord?> UpdateDefinitionAsync(
            CompanyId companyId,
            Guid id,
            CustomFieldDefinitionDraft draft,
            string? userId,
            CancellationToken cancellationToken)
        {
            var index = _definitions.FindIndex(d => d.CompanyId == companyId.Value && d.Id == id);
            if (index < 0) return Task.FromResult<CustomFieldDefinitionRecord?>(null);

            var existing = _definitions[index];
            var updated = existing with
            {
                EntityName = draft.EntityName,
                FieldKey = draft.FieldKey,
                Label = draft.Label,
                FieldType = draft.FieldType,
                Options = draft.Options,
                Validation = draft.Validation,
                ReadPermission = draft.ReadPermission,
                WritePermission = draft.WritePermission,
                DisplayOrder = draft.DisplayOrder,
                IsActive = draft.IsActive,
                UpdatedAt = DateTimeOffset.UtcNow,
                UpdatedByUserId = userId,
            };
            _definitions[index] = updated;
            return Task.FromResult<CustomFieldDefinitionRecord?>(updated);
        }

        public Task<CustomFieldDefinitionRecord?> SetDefinitionActiveAsync(
            CompanyId companyId,
            Guid id,
            bool isActive,
            string? userId,
            CancellationToken cancellationToken)
        {
            var index = _definitions.FindIndex(d => d.CompanyId == companyId.Value && d.Id == id);
            if (index < 0) return Task.FromResult<CustomFieldDefinitionRecord?>(null);

            var updated = _definitions[index] with { IsActive = isActive, UpdatedByUserId = userId };
            _definitions[index] = updated;
            return Task.FromResult<CustomFieldDefinitionRecord?>(updated);
        }

        public Task<CustomFieldDeleteOutcome> DeleteDefinitionAsync(
            CompanyId companyId,
            Guid id,
            CancellationToken cancellationToken)
        {
            var index = _definitions.FindIndex(d => d.CompanyId == companyId.Value && d.Id == id);
            if (index < 0) return Task.FromResult(CustomFieldDeleteOutcome.NotFound);

            var definition = _definitions[index];
            var inUse = _values.Any(pair =>
                pair.Key.Company == companyId.Value &&
                pair.Key.Entity == definition.EntityName &&
                pair.Value.ContainsKey(definition.FieldKey));
            if (inUse) return Task.FromResult(CustomFieldDeleteOutcome.HasValues);

            _definitions.RemoveAt(index);
            return Task.FromResult(CustomFieldDeleteOutcome.Deleted);
        }

        public Task<CustomFieldValueSnapshot> GetValuesAsync(
            CompanyId companyId,
            string entityName,
            Guid entityId,
            CancellationToken cancellationToken)
        {
            if (_values.TryGetValue((companyId.Value!, entityName, entityId), out var stored))
            {
                return Task.FromResult(new CustomFieldValueSnapshot(
                    new Dictionary<string, JsonElement>(stored, StringComparer.Ordinal),
                    DateTimeOffset.UtcNow,
                    null));
            }

            return Task.FromResult(new CustomFieldValueSnapshot(
                new Dictionary<string, JsonElement>(StringComparer.Ordinal),
                null,
                null));
        }

        public Task<CustomFieldValueSnapshot> SaveValuesAsync(
            CompanyId companyId,
            string entityName,
            Guid entityId,
            IReadOnlyDictionary<string, JsonElement> values,
            IReadOnlyDictionary<string, JsonElement> auditBefore,
            IReadOnlyDictionary<string, JsonElement> auditAfter,
            string? actorUserId,
            CancellationToken cancellationToken)
        {
            var copy = values.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            _values[(companyId.Value!, entityName, entityId)] = copy;
            LastStoredValues = copy;
            LastAuditBefore = auditBefore.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            LastAuditAfter = auditAfter.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            return Task.FromResult(new CustomFieldValueSnapshot(copy, DateTimeOffset.UtcNow, actorUserId));
        }
    }

    private sealed class FakeCustomerStore : ICustomerStore
    {
        private readonly Dictionary<(string Company, Guid Id), CustomerRecord> _rows = new();

        public void Add(CustomerRecord record) => _rows[(record.CompanyId.Value!, record.Id)] = record;

        public Task EnsureSchemaAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<CustomerRecord?> GetByIdAsync(CompanyId companyId, Guid customerId, CancellationToken cancellationToken) =>
            Task.FromResult(_rows.TryGetValue((companyId.Value!, customerId), out var row) ? row : null);

        public Task<IReadOnlyList<CustomerRecord>> ListAsync(CompanyId companyId, bool includeInactive, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<SharedKernel.Persistence.PagedResult<CustomerRecord>> ListPageAsync(
            CompanyId companyId, bool includeInactive, string? query, string? sort, int offset, int limit, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<CustomerRecord> CreateAsync(CompanyId companyId, CustomerUpsertRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<CustomerRecord?> UpdateAsync(CompanyId companyId, Guid customerId, CustomerUpsertRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<CustomerShippingAddressRecord>> ListShippingAddressHistoryAsync(
            CompanyId companyId, Guid customerId, int limit, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class FakeVendorStore : IVendorStore
    {
        private readonly Dictionary<(string Company, Guid Id), VendorRecord> _rows = new();

        public void Add(VendorRecord record) => _rows[(record.CompanyId.Value!, record.Id)] = record;

        public Task EnsureSchemaAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<VendorRecord?> GetByIdAsync(CompanyId companyId, Guid vendorId, CancellationToken cancellationToken) =>
            Task.FromResult(_rows.TryGetValue((companyId.Value!, vendorId), out var row) ? row : null);

        public Task<IReadOnlyList<VendorRecord>> ListAsync(CompanyId companyId, bool includeInactive, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<SharedKernel.Persistence.PagedResult<VendorRecord>> ListPageAsync(
            CompanyId companyId, bool includeInactive, string? query, string? sort, int offset, int limit, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<VendorRecord> CreateAsync(CompanyId companyId, VendorUpsertRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<VendorRecord?> UpdateAsync(CompanyId companyId, Guid vendorId, VendorUpsertRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class FakePermissionEvaluator : IPermissionEvaluator
    {
        private readonly HashSet<string> _granted;

        public FakePermissionEvaluator(IEnumerable<string> granted) =>
            _granted = new HashSet<string>(granted, StringComparer.Ordinal);

        public Task<bool> IsActiveMemberAsync(CompanyId companyId, UserId userId, CancellationToken cancellationToken) =>
            Task.FromResult(true);

        public Task<bool> IsOwnerAsync(CompanyId companyId, UserId userId, CancellationToken cancellationToken) =>
            Task.FromResult(false);

        public Task<bool> CanPerformOwnerOnlyActionAsync(
            CompanyId companyId, UserId actorId, string ownerOnlyAction, CancellationToken cancellationToken) =>
            Task.FromResult(false);

        public Task<bool> CanAsync(
            CompanyId companyId, UserId actorId, string permissionToken, CancellationToken cancellationToken) =>
            Task.FromResult(_granted.Contains(permissionToken));

        public Task<GrantAuthorityResult> CanGrantAsync(
            CompanyId companyId, UserId actorId, UserId targetId, string permissionToken, CancellationToken cancellationToken) =>
            Task.FromResult(GrantAuthorityResult.DeniedActorMissingGrantAuthority);
    }
}
