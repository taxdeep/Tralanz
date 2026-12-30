namespace Citus.Accounting.Api.Endpoints;

/// <summary>RFC 7807 ProblemDetails helper for the /api/v1 surface.</summary>
internal static class ApiV1Problems
{
    public const string ContentType = "application/problem+json";

    public static IResult Create(HttpContext httpContext, int statusCode, string title, string? detail = null)
    {
        var problem = new Dictionary<string, object?>
        {
            ["type"] = TypeFor(statusCode),
            ["title"] = title,
            ["status"] = statusCode,
            ["detail"] = detail,
            ["traceId"] = httpContext.TraceIdentifier,
        };
        return Results.Json(problem, statusCode: statusCode, contentType: ContentType);
    }

    public static IResult Unauthorized(HttpContext httpContext) =>
        Create(httpContext, StatusCodes.Status401Unauthorized, "Unauthorized", "A valid API key is required.");

    public static IResult Forbidden(HttpContext httpContext, string detail) =>
        Create(httpContext, StatusCodes.Status403Forbidden, "Forbidden", detail);

    public static IResult NotFound(HttpContext httpContext, string detail) =>
        Create(httpContext, StatusCodes.Status404NotFound, "Not Found", detail);

    public static IResult Conflict(HttpContext httpContext, string detail) =>
        Create(httpContext, StatusCodes.Status409Conflict, "Conflict", detail);

    public static IResult ValidationFailed(HttpContext httpContext, string detail) =>
        Create(httpContext, StatusCodes.Status422UnprocessableEntity, "Validation Failed", detail);

    public static IResult Maintenance(HttpContext httpContext, string? message) =>
        Create(
            httpContext,
            StatusCodes.Status503ServiceUnavailable,
            "Service Unavailable",
            string.IsNullOrWhiteSpace(message)
                ? "Business writes are blocked because maintenance mode is enabled."
                : message);

    public static IResult InternalError(HttpContext httpContext) =>
        Create(httpContext, StatusCodes.Status500InternalServerError, "Internal Server Error", "An unexpected error occurred.");

    private static string TypeFor(int statusCode) => statusCode switch
    {
        StatusCodes.Status401Unauthorized => "https://tralanz.app/problems/unauthorized",
        StatusCodes.Status403Forbidden => "https://tralanz.app/problems/forbidden",
        StatusCodes.Status404NotFound => "https://tralanz.app/problems/not-found",
        StatusCodes.Status409Conflict => "https://tralanz.app/problems/conflict",
        StatusCodes.Status422UnprocessableEntity => "https://tralanz.app/problems/validation-failed",
        StatusCodes.Status503ServiceUnavailable => "https://tralanz.app/problems/service-unavailable",
        _ => "about:blank",
    };
}
