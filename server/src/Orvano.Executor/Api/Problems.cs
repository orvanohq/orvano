using System.Text.Json;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;
using Orvano.Wire.Sandbox;

namespace Orvano.Executor.Api;

/// <summary>An answer the control API gives as a problem: thrown anywhere below an endpoint, written by
/// <see cref="Problems"/>.</summary>
internal sealed class SandboxProblemException(ErrorDefinition error, string? detail = null) : Exception(detail ?? error.Description)
{
    public ErrorDefinition Error { get; } = error;
}

/// <summary>Writes <c>application/problem+json</c> answers in the shape every Orvano API uses.</summary>
internal static class Problems
{
    public static Problem Build(ErrorDefinition error, string? detail) => new(
        error.Type, error.Title, error.Status, error.Code, detail ?? error.Description, error.DefaultHint,
        "https://orvano.dev" + (error.DocsPath ?? "/docs/reference/errors/"), RequestId.New(), null);

    public static async Task WriteAsync(HttpContext context, ErrorDefinition error, string? detail = null)
    {
        if (context.Response.HasStarted)
        {
            return;
        }

        context.Response.StatusCode = error.Status;
        context.Response.ContentType = "application/problem+json";
        await JsonSerializer.SerializeAsync(context.Response.Body, Build(error, detail), SandboxJsonContext.Default.Problem,
            context.RequestAborted);
    }

    public static IResult Result(ErrorDefinition error, string? detail = null) => new ProblemResult(error, detail);

    private sealed class ProblemResult(ErrorDefinition error, string? detail) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext) => WriteAsync(httpContext, error, detail);
    }
}
