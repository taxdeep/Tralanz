using System.Net;
using System.Text;
using System.Text.Json;
using Citus.Business.Blazor.Services;
using Citus.Ui.Shared.Business;
using Microsoft.Extensions.Logging.Abstractions;

namespace Citus.Business.Blazor.Tests;

public sealed class CustomFieldClientTests
{
    [Fact]
    public async Task SaveValues_sends_put_with_values_object_and_returns_saved_set()
    {
        RecordingHandler? handler = null;
        using var httpClient = new HttpClient(handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"entityName":"customers","entityId":"11111111-1111-1111-1111-111111111111","fields":[{"fieldKey":"tier","label":"Tier","fieldType":"text","options":[],"validation":{"required":false},"canWrite":true,"value":"gold"}]}""",
                Encoding.UTF8,
                "application/json"),
        }))
        { BaseAddress = new Uri("http://localhost/") };
        var client = new CustomFieldClient(httpClient, NullLogger<CustomFieldClient>.Instance);
        var entityId = Guid.Parse("11111111-1111-1111-1111-111111111111");

        var outcome = await client.SaveValuesAsync(
            "customers",
            entityId,
            new Dictionary<string, JsonElement> { ["tier"] = JsonSerializer.SerializeToElement("gold") });

        Assert.True(outcome.Succeeded);
        Assert.Null(outcome.ErrorMessage);
        var field = Assert.Single(outcome.Saved!.Fields);
        Assert.Equal("tier", field.FieldKey);
        Assert.Equal("gold", field.Value!.Value.GetString());

        Assert.Equal(HttpMethod.Put, handler!.LastRequest!.Method);
        Assert.Equal($"http://localhost/accounting/custom-field-values/customers/{entityId:D}", handler.LastRequest.RequestUri!.ToString());
        using var body = JsonDocument.Parse(handler.LastBody!);
        Assert.Equal("gold", body.RootElement.GetProperty("values").GetProperty("tier").GetString());
    }

    [Fact]
    public async Task SaveValues_surfaces_422_field_errors()
    {
        using var httpClient = new HttpClient(new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
        {
            Content = new StringContent(
                """{"message":"One or more custom field values are invalid.","fieldErrors":{"tier":"'Loyalty tier' is required."}}""",
                Encoding.UTF8,
                "application/json"),
        }))
        { BaseAddress = new Uri("http://localhost/") };
        var client = new CustomFieldClient(httpClient, NullLogger<CustomFieldClient>.Instance);

        var outcome = await client.SaveValuesAsync(
            "customers",
            Guid.NewGuid(),
            new Dictionary<string, JsonElement>());

        Assert.False(outcome.Succeeded);
        Assert.Equal("One or more custom field values are invalid.", outcome.ErrorMessage);
        Assert.NotNull(outcome.FieldErrors);
        Assert.Equal("'Loyalty tier' is required.", outcome.FieldErrors!["tier"]);
        Assert.Null(outcome.Saved);
    }

    [Fact]
    public async Task SaveValues_surfaces_403_forbidden_message_without_field_errors()
    {
        using var httpClient = new HttpClient(new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent(
                """{"message":"You do not have permission to write custom field 'tier'."}""",
                Encoding.UTF8,
                "application/json"),
        }))
        { BaseAddress = new Uri("http://localhost/") };
        var client = new CustomFieldClient(httpClient, NullLogger<CustomFieldClient>.Instance);

        var outcome = await client.SaveValuesAsync(
            "customers",
            Guid.NewGuid(),
            new Dictionary<string, JsonElement> { ["tier"] = JsonSerializer.SerializeToElement("gold") });

        Assert.False(outcome.Succeeded);
        Assert.Contains("do not have permission", outcome.ErrorMessage);
        Assert.Null(outcome.FieldErrors);
    }

    [Fact]
    public async Task DeleteDefinition_maps_conflict_409_message()
    {
        using var httpClient = new HttpClient(new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.Conflict)
        {
            Content = new StringContent(
                """{"message":"This custom field still has values on one or more records. Deactivate it instead of deleting it."}""",
                Encoding.UTF8,
                "application/json"),
        }))
        { BaseAddress = new Uri("http://localhost/") };
        var client = new CustomFieldClient(httpClient, NullLogger<CustomFieldClient>.Instance);

        var outcome = await client.DeleteDefinitionAsync(Guid.NewGuid());

        Assert.False(outcome.Succeeded);
        Assert.Contains("still has values", outcome.ErrorMessage);
    }

    [Fact]
    public async Task DeleteDefinition_reports_success_on_204()
    {
        RecordingHandler? handler = null;
        using var httpClient = new HttpClient(handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.NoContent)))
        { BaseAddress = new Uri("http://localhost/") };
        var client = new CustomFieldClient(httpClient, NullLogger<CustomFieldClient>.Instance);
        var id = Guid.NewGuid();

        var outcome = await client.DeleteDefinitionAsync(id);

        Assert.True(outcome.Succeeded);
        Assert.Equal(HttpMethod.Delete, handler!.LastRequest!.Method);
        Assert.Equal($"http://localhost/accounting/custom-fields/{id:D}", handler.LastRequest.RequestUri!.ToString());
    }

    [Fact]
    public async Task ListDefinitions_returns_empty_on_server_failure()
    {
        using var httpClient = new HttpClient(new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)))
        { BaseAddress = new Uri("http://localhost/") };
        var client = new CustomFieldClient(httpClient, NullLogger<CustomFieldClient>.Instance);

        var rows = await client.ListDefinitionsAsync("customers", includeInactive: true);

        Assert.Empty(rows);
    }

    [Fact]
    public async Task ListDefinitions_builds_entity_and_inactive_query()
    {
        RecordingHandler? handler = null;
        using var httpClient = new HttpClient(handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """[{"id":"22222222-2222-2222-2222-222222222222","entityName":"customers","fieldKey":"tier","label":"Tier","fieldType":"text","options":[],"validation":{"required":false},"displayOrder":2,"isActive":true}]""",
                Encoding.UTF8,
                "application/json"),
        }))
        { BaseAddress = new Uri("http://localhost/") };
        var client = new CustomFieldClient(httpClient, NullLogger<CustomFieldClient>.Instance);

        var rows = await client.ListDefinitionsAsync("customers", includeInactive: true);

        var row = Assert.Single(rows);
        Assert.Equal("tier", row.FieldKey);
        Assert.Equal(2, row.DisplayOrder);
        Assert.Equal("http://localhost/accounting/custom-fields?entityName=customers&includeInactive=true", handler!.LastRequest!.RequestUri!.ToString());
    }

    [Fact]
    public async Task GetValues_returns_null_when_endpoint_fails()
    {
        using var httpClient = new HttpClient(new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden)))
        { BaseAddress = new Uri("http://localhost/") };
        var client = new CustomFieldClient(httpClient, NullLogger<CustomFieldClient>.Instance);

        var values = await client.GetValuesAsync("customers", Guid.NewGuid());

        Assert.Null(values);
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }
        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return respond(request);
        }
    }
}
