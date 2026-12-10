using System.Net;
using System.Text;
using Citus.Business.Blazor.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Citus.Business.Blazor.Tests;

public sealed class BankReconciliationClientTests
{
    [Theory]
    [InlineData("{\"type\":\"about:blank\",\"title\":\"An unexpected error occurred.\",\"status\":500}", "An unexpected error occurred.")]
    [InlineData("{\"message\":\"This statement has already been reconciled.\",\"title\":\"Conflict\"}", "This statement has already been reconciled.")]
    public async Task CompleteAsync_ShowsErrorMessageWithoutRawJson(string body, string expectedMessage)
    {
        using var httpClient = new HttpClient(new ErrorHandler(body)) { BaseAddress = new Uri("http://localhost/") };
        var client = new BankReconciliationClient(httpClient, NullLogger<BankReconciliationClient>.Instance);
        var payload = new BankReconciliationCompletePayload(
            Guid.NewGuid(), new DateOnly(2025, 5, 31), 0m, 1501.43m, [Guid.NewGuid()], null);

        var outcome = await client.CompleteAsync(payload);

        Assert.False(outcome.Succeeded);
        Assert.Null(outcome.Summary);
        Assert.Equal(expectedMessage, outcome.ErrorMessage);
    }

    private sealed class ErrorHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/problem+json"),
            });
    }
}
