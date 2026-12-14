using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Builds;
using Orvano.Wire.Api;
using Orvano.Wire.Functions;

namespace Orvano.Modules.Functions.Runtimes;

/// <summary><c>GET /v1/function_runtimes</c> (spec 0055, AC-1).</summary>
internal static class RuntimeEndpoints
{
    private const string ListTool = """
        List the function runtimes this instance builds on: node22 (Node.js 22, javascript), dart3 (Dart 3, dart) and dotnet10 (.NET 10, csharp), each with its upstream major version and the exact image the project's builds use. Pass a runtime's id as runtime to create_function.
        """;

    public static void Map(RouteGroupBuilder runtimes)
    {
        runtimes.MapGet("", List)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents(ApiScopes.FunctionsRead)
            .WithName("function_runtime.list")
            .WithSummary("List the function runtimes, each with its language, upstream major version and the exact image builds use.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound)
            .McpTool("list_function_runtimes", "List function runtimes", ListTool);
    }

    private static Ok<FunctionRuntimeList> List(RuntimeImages images) => TypedResults.Ok(images.List());
}
