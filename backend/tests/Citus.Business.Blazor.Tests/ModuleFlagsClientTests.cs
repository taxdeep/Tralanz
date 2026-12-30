using System.Net;
using System.Text;
using Citus.Business.Blazor.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Citus.Business.Blazor.Tests;

public sealed class ModuleFlagsClientTests
{
    [Fact]
    public async Task SetEnabled_surfaces_activation_gate_reasons_from_conflict()
    {
        using var httpClient = new HttpClient(new StaticHandler(
            HttpStatusCode.Conflict,
            """{"message":"Module 'task' cannot be toggled: has data","reasons":["Module 'task' still has business data and cannot be disabled."]}"""))
        { BaseAddress = new Uri("http://localhost/") };
        var client = new ModuleFlagsClient(httpClient, NullLogger<ModuleFlagsClient>.Instance);

        var outcome = await client.SetEnabledAsync("task", false, "test");

        Assert.False(outcome.Succeeded);
        Assert.Contains("409", outcome.ErrorMessage);
        Assert.Contains("still has business data", outcome.ErrorMessage);
    }

    [Fact]
    public async Task SetEnabled_falls_back_to_message_when_reasons_are_absent()
    {
        using var httpClient = new HttpClient(new StaticHandler(
            HttpStatusCode.Forbidden,
            """{"message":"Permission settings.modules.toggle is required."}"""))
        { BaseAddress = new Uri("http://localhost/") };
        var client = new ModuleFlagsClient(httpClient, NullLogger<ModuleFlagsClient>.Instance);

        var outcome = await client.SetEnabledAsync("task", true, "test");

        Assert.False(outcome.Succeeded);
        Assert.Equal("403: Permission settings.modules.toggle is required.", outcome.ErrorMessage);
    }

    [Fact]
    public async Task SetEnabled_returns_raw_body_when_not_json()
    {
        using var httpClient = new HttpClient(new StaticHandler(HttpStatusCode.Conflict, "plain conflict body"))
        { BaseAddress = new Uri("http://localhost/") };
        var client = new ModuleFlagsClient(httpClient, NullLogger<ModuleFlagsClient>.Instance);

        var outcome = await client.SetEnabledAsync("task", true, "test");

        Assert.False(outcome.Succeeded);
        Assert.Equal("409: plain conflict body", outcome.ErrorMessage);
    }

    [Fact]
    public async Task SetEnabled_reports_success_on_2xx()
    {
        using var httpClient = new HttpClient(new StaticHandler(HttpStatusCode.NoContent, string.Empty))
        { BaseAddress = new Uri("http://localhost/") };
        var client = new ModuleFlagsClient(httpClient, NullLogger<ModuleFlagsClient>.Instance);

        var outcome = await client.SetEnabledAsync("task", true, "test");

        Assert.True(outcome.Succeeded);
        Assert.Null(outcome.ErrorMessage);
    }

    private sealed class StaticHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
    }
}
