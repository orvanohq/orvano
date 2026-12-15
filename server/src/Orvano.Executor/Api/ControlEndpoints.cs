using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using Orvano.Executor.Docker;
using Orvano.Executor.Sandbox;
using Orvano.Wire.Sandbox;

namespace Orvano.Executor.Api;

/// <summary>The control API under <c>/v1/sandbox/</c> (spec 0053, API surface). Internal: only <c>orvano</c> calls it.</summary>
internal static class ControlEndpoints
{
    public static void MapControlEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/v1/sandbox");

        group.MapGet("/status", async (DockerGate gate, RunPool pool, ProjectNetworks networks, BuildRunner builds, CancellationToken ct) =>
        {
            gate.Invalidate();
            var (docker, runtime) = await gate.CheckAsync(ct);
            var (warm, busy) = pool.Counts();
            var status = new SandboxStatus(docker, runtime, warm, busy, networks.Count, builds.Running);
            return Results.Json(status, SandboxJsonContext.Default.SandboxStatus);
        });

        group.MapPost("/invocations", async (HttpContext context, RunInvoker invoker, IOptions<ExecutorSettings> options) =>
        {
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            {
                limit.MaxRequestBodySize = (long)(options.Value.Sandbox.MaxBodyBytes * 1.4) + (128 * 1024);
            }

            SandboxInvocationRequest? request;
            try
            {
                request = await JsonSerializer.DeserializeAsync(context.Request.Body, SandboxJsonContext.Default.SandboxInvocationRequest,
                    context.RequestAborted);
            }
            catch (JsonException)
            {
                return Problems.Result(SandboxErrors.InvalidRequest, "The body is not valid JSON of the invocation shape.");
            }
            catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge)
            {
                return Problems.Result(SandboxErrors.BodyTooLarge);
            }

            var result = await invoker.InvokeAsync(request!, context.RequestAborted);
            return Results.Json(result, SandboxJsonContext.Default.SandboxInvocationResult);
        });

        group.MapPost("/site_requests", (HttpContext context, SiteInvoker sites) => sites.HandleAsync(context));

        group.MapPost("/site_logs/drain", (SiteInvoker sites) => Results.Json(sites.DrainLogs(), SandboxJsonContext.Default.SandboxSiteLogs));

        group.MapPost("/builds", (HttpContext context, BuildRunner runner) => runner.RunAsync(context));

        // Spec 0092, AC-18: whether a build's run image exists, by the executor's own naming of the project and build.
        group.MapGet("/images/{project_id}/{build_id}", async (string project_id, string build_id, ImageLookup images, CancellationToken ct) =>
        {
            if (!SandboxNames.IsProjectId(project_id) || !SandboxNames.IsBuildId(build_id))
            {
                return Problems.Result(SandboxErrors.InvalidRequest, "The project or build ID is not valid.");
            }

            return await images.FindAsync(project_id, build_id, ct) is { } imageId
                ? Results.Json(new SandboxImage(imageId), SandboxJsonContext.Default.SandboxImage)
                : Problems.Result(SandboxErrors.ImageNotFound);
        });

        group.MapDelete("/images/{project_id}/{build_id}", async (string project_id, string build_id, Purger purger, CancellationToken ct) =>
        {
            if (!SandboxNames.IsProjectId(project_id) || !SandboxNames.IsBuildId(build_id))
            {
                return Problems.Result(SandboxErrors.InvalidRequest, "The project or build ID is not valid.");
            }

            await purger.DeleteImageAsync(project_id, build_id, ct);
            return Results.NoContent();
        });

        group.MapDelete("/projects/{project_id}", async (string project_id, Purger purger, CancellationToken ct) =>
        {
            if (!SandboxNames.IsProjectId(project_id))
            {
                return Problems.Result(SandboxErrors.InvalidRequest, "The project ID is not valid.");
            }

            await purger.ForgetProjectAsync(project_id, ct);
            return Results.NoContent();
        });
    }

    /// <summary>Turns a thrown <see cref="SandboxProblemException"/> or <see cref="SandboxBusyException"/> into its problem.</summary>
    public static async Task ProblemsMiddleware(HttpContext context, RequestDelegate next)
    {
        try
        {
            await next(context);
        }
        catch (SandboxProblemException e)
        {
            await Problems.WriteAsync(context, e.Error, e.Message);
        }
        catch (SandboxBusyException e)
        {
            await Problems.WriteAsync(context, SandboxErrors.Busy, $"The executor is busy: {e.Message}.");
        }
        catch (DockerUnavailableException)
        {
            await Problems.WriteAsync(context, SandboxErrors.DockerUnavailable);
        }
        catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            await Problems.WriteAsync(context, SandboxErrors.SourceTooLarge);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // The caller went away.
        }
    }
}
