using System.ComponentModel;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;

namespace Orvano.Infrastructure.Setup;

/// <summary>
/// <c>setup.get_checks</c>, <c>GET /v1/setup/checks</c> (spec 0091, AC-1 to AC-4): the instance's eight live setup checks
/// for admins, a CLI login of an admin included; no project, no agent and no MCP tool. Reading writes nothing.
/// </summary>
internal static class SetupCheckEndpoints
{
    public const int DefaultMaxAge = 15;
    public const int MaxMaxAge = 3600;

    public static void Map(RouteGroupBuilder v1)
    {
        SetupChecks.CheckCoverage(((IEndpointRouteBuilder)v1).ServiceProvider.GetServices<SetupCheckSource>());

        v1.MapGet("/setup/checks", GetAsync)
            .WithSurface(ApiSurface.Management)
            .RequiresRole(ApiRole.Admin)
            .WithName("setup.get_checks")
            .WithSummary("Run the instance's setup checks live: the domain, HTTPS, the function runner, the database, the admin account, SMTP, wildcard DNS for sites and GitHub, each passed, needing attention or optional, with its fix.");
    }

    private static async Task<Results<Ok<SetupCheckReport>, ProblemResult>> GetAsync(
        [Description("Reuse the last run of this server when it is younger than this many seconds: 0 to 3600, default 15. 0 runs the checks again, at most once every few seconds.")]
        [FromQuery(Name = "max_age")] int? maxAge,
        SetupChecks checks,
        CancellationToken cancellationToken)
    {
        var seconds = maxAge ?? DefaultMaxAge;
        if (seconds is < 0 or > MaxMaxAge)
        {
            return PlatformErrors.ValidationFailed.Problem([new FieldError("query", "max_age", "out_of_range", $"max_age is 0 to {MaxMaxAge} seconds.")]);
        }

        var run = await checks.GetAsync(TimeSpan.FromSeconds(seconds), cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(SetupCheckReport.From(run));
    }
}
