using System.Text.Json;
using Citus.Accounting.Api.Authorization;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Citus.Accounting.Api.Endpoints;

/// <summary>
/// OpenAPI 3.1 document generation for the P2.3 <c>/api/v1</c> surface.
/// The document is produced from endpoint metadata (route, HTTP method,
/// <see cref="ApiKeyScopeMetadata"/>, Produces metadata) rather than a
/// second hand-written spec, then filtered to the versioned API paths and
/// annotated with the API key security schemes.
/// </summary>
internal static class ApiV1OpenApi
{
    public const string DocumentName = "v1";
    public const string DocumentPath = "/api/v1/openapi.json";
    public const string BearerScheme = "BearerAuth";
    public const string HeaderScheme = "ApiKeyHeader";

    public static IServiceCollection AddApiV1OpenApi(this IServiceCollection services)
    {
        services.AddOpenApi(DocumentName, options =>
        {
            options.OpenApiVersion = OpenApiSpecVersion.OpenApi3_1;
            options.AddDocumentTransformer<ApiV1DocumentTransformer>();
            options.AddOperationTransformer<ApiV1OperationTransformer>();
        });
        return services;
    }

    private sealed class ApiV1DocumentTransformer : IOpenApiDocumentTransformer
    {
        public Task TransformAsync(
            OpenApiDocument document,
            OpenApiDocumentTransformerContext context,
            CancellationToken cancellationToken)
        {
            document.Info = new OpenApiInfo
            {
                Title = "Tralanz Platform API",
                Version = "v1",
                Description =
                    "Versioned, API-key-authenticated access to Tralanz company data. " +
                    "Authenticate with `Authorization: Bearer <token>` or `X-Api-Key: <token>`. " +
                    "Errors are returned as RFC 7807 ProblemDetails.",
            };

            // Keep only the versioned surface in this document.
            var toRemove = document.Paths.Keys
                .Where(key => !key.StartsWith("/api/v1/", StringComparison.Ordinal) ||
                              string.Equals(key, DocumentPath, StringComparison.Ordinal))
                .ToList();
            foreach (var key in toRemove)
            {
                document.Paths.Remove(key);
            }

            document.Components ??= new OpenApiComponents();
            var schemes = document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
            schemes[BearerScheme] = new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.Http,
                Scheme = "bearer",
                BearerFormat = "Tralanz API key",
                Description = "API key supplied as `Authorization: Bearer <token>`.",
            };
            schemes[HeaderScheme] = new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.ApiKey,
                In = ParameterLocation.Header,
                Name = "X-Api-Key",
                Description = "API key supplied as the `X-Api-Key` request header.",
            };

            return Task.CompletedTask;
        }
    }

    private sealed class ApiV1OperationTransformer : IOpenApiOperationTransformer
    {
        public Task TransformAsync(
            OpenApiOperation operation,
            OpenApiOperationTransformerContext context,
            CancellationToken cancellationToken)
        {
            var metadata = context.Description.ActionDescriptor.EndpointMetadata
                .OfType<ApiKeyScopeMetadata>()
                .FirstOrDefault();
            if (metadata is null)
            {
                return Task.CompletedTask;
            }

            var scopes = metadata.RequiresAnyValidKey
                ? Array.Empty<string>()
                : new[] { metadata.RequiredScope };
            var scopesNode = JsonSerializer.SerializeToNode(scopes) ?? JsonSerializer.SerializeToNode(Array.Empty<string>())!;
            operation.Extensions ??= new Dictionary<string, IOpenApiExtension>();
            operation.Extensions["x-required-scopes"] = new JsonNodeExtension(scopesNode);

            var requirement = new OpenApiSecurityRequirement
            {
                [new OpenApiSecuritySchemeReference(BearerScheme, context.Document)] = new List<string>(),
                [new OpenApiSecuritySchemeReference(HeaderScheme, context.Document)] = new List<string>(),
            };
            operation.Security = [requirement];

            EnsurePagingParameters(operation, context);

            if (context.Description.ActionDescriptor.EndpointMetadata.OfType<ApiV1PagedEndpointMetadata>().Any() &&
                operation.Responses is not null &&
                operation.Responses.TryGetValue("200", out var response) &&
                response is OpenApiResponse concreteResponse)
            {
                concreteResponse.Headers ??= new Dictionary<string, IOpenApiHeader>();
                concreteResponse.Headers["X-Total-Count"] = new OpenApiHeader
                {
                    Description = "Total number of rows matching the filter (before paging).",
                    Schema = new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int32" },
                };
            }

            return Task.CompletedTask;
        }

        private static void EnsurePagingParameters(
            OpenApiOperation operation,
            OpenApiOperationTransformerContext context)
        {
            var path = context.Description.RelativePath ?? string.Empty;
            var method = context.Description.HttpMethod ?? string.Empty;
            if (!string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (string.Equals(path, "api/v1/customers", StringComparison.OrdinalIgnoreCase))
            {
                AddQueryParameterIfMissing(operation, "page", "1-based page number (default 1).", JsonSchemaType.Integer);
                AddQueryParameterIfMissing(operation, "pageSize", "Rows per page (default 50, max 200).", JsonSchemaType.Integer);
                AddQueryParameterIfMissing(operation, "q", "Case-insensitive search over display name, customer number and email.", JsonSchemaType.String);
            }
            else if (string.Equals(path, "api/v1/jobs", StringComparison.OrdinalIgnoreCase))
            {
                AddQueryParameterIfMissing(operation, "status", "Optional job status filter: queued, running, succeeded, failed or cancelled.", JsonSchemaType.String);
                AddQueryParameterIfMissing(operation, "page", "1-based page number (default 1).", JsonSchemaType.Integer);
                AddQueryParameterIfMissing(operation, "pageSize", "Rows per page (default 50, max 200).", JsonSchemaType.Integer);
            }
        }

        private static void AddQueryParameterIfMissing(
            OpenApiOperation operation,
            string name,
            string description,
            JsonSchemaType type)
        {
            operation.Parameters ??= new List<IOpenApiParameter>();
            if (operation.Parameters.Any(parameter => string.Equals(parameter.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            operation.Parameters.Add(new OpenApiParameter
            {
                Name = name,
                In = ParameterLocation.Query,
                Required = false,
                Description = description,
                Schema = new OpenApiSchema { Type = type },
            });
        }
    }
}
