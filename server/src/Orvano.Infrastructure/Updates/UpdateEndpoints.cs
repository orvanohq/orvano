using System.ComponentModel;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;

namespace Orvano.Infrastructure.Updates;

/// <summary>
/// <c>update.get_status</c>, <c>GET /v1/updates/status</c> (spec 0095, AC-3): whether a newer Orvano is out, for admins
/// (a CLI login of an admin included); no project, no agent and no MCP tool. Reading writes nothing.
/// </summary>
internal static class UpdateEndpoints
{
    public const int DefaultMaxAge = 3600;
    public const int MaxMaxAge = 86400;

    public static void Map(RouteGroupBuilder v1) =>
        v1.MapGet("/updates/status", GetAsync)
            .WithSurface(ApiSurface.Management)
            .RequiresRole(ApiRole.Admin)
            .WithName("update.get_status")
            .WithSummary("Read whether a newer Orvano release is out, from this server's last check of the release feed, with the commands that upgrade to it.");

    private static async Task<Results<Ok<UpdateStatusReport>, ProblemResult>> GetAsync(
        [Description("Reuse the last check when it is younger than this many seconds: 0 to 86400, default 3600. 0 checks again, at most once a minute.")]
        [FromQuery(Name = "max_age")] int? maxAge,
        UpdateChecker checker,
        CancellationToken cancellationToken)
    {
        var seconds = maxAge ?? DefaultMaxAge;
        if (seconds is < 0 or > MaxMaxAge)
        {
            return PlatformErrors.ValidationFailed.Problem([new FieldError("query", "max_age", "out_of_range", $"max_age is 0 to {MaxMaxAge} seconds.")]);
        }

        return TypedResults.Ok(await checker.GetAsync(TimeSpan.FromSeconds(seconds), cancellationToken).ConfigureAwait(false));
    }
}
