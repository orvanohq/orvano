using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Requests;
using Orvano.Modules.Realtime.Connections;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;
using Orvano.Wire.Realtime;

namespace Orvano.Modules.Realtime.Connect;

/// <summary>
/// <c>GET /v1/realtime?project=&lt;prj_ id&gt;</c> (<c>realtime.connect</c>, spec 0042 AC-1): checks the upgrade, the
/// subprotocol, the project and the caps, accepts the socket with <c>orvano.v1</c>, then runs the connection for the
/// socket's life. Reads no credential: the client signs in with its first message.
/// </summary>
internal static class ConnectEndpoint
{
    public const string ProjectParameter = "project";

    public static async Task<Results<EmptyHttpResult, ProblemResult>> ConnectAsync(
        [FromQuery(Name = ProjectParameter)] string? project,
        HttpContext context,
        IProjectDirectory projects,
        ITenantContext tenant,
        ConnectionServices services,
        IHostApplicationLifetime lifetime,
        CancellationToken cancellationToken)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.Headers.Upgrade = "websocket";
            return RealtimeErrors.UpgradeRequired.Problem("This endpoint only answers a WebSocket upgrade.");
        }

        if (!context.WebSockets.WebSocketRequestedProtocols.Contains(RealtimeProtocol.Subprotocol, StringComparer.Ordinal))
        {
            return RealtimeErrors.ProtocolUnsupported.Problem($"Offer the subprotocol {RealtimeProtocol.Subprotocol} in Sec-WebSocket-Protocol.");
        }

        if (string.IsNullOrEmpty(project))
        {
            return PlatformErrors.ValidationFailed.Problem(new FieldError("query", ProjectParameter, "required", "project is the prj_ ID of the project to connect to."));
        }

        if (!OrvanoId.TryParse<ProjectId>(project, out var projectId, out var error))
        {
            throw IdProblems.For(error.Expected, ProjectParameter, error);
        }

        var summary = await projects.FindAsync(projectId, cancellationToken).ConfigureAwait(false);
        if (summary is null)
        {
            return ProjectErrors.ProjectNotFound.Problem($"No project has the ID {projectId}.");
        }

        // Specs 0065 and 0084, AC-1: the socket, or its refusal below, is a request of this project.
        RequestTelemetry.SetProject(context, projectId);

        var settings = services.Options;
        var connection = new RealtimeConnection(summary, tenant.ClientIp, services);
        var refusal = services.Registry.TryOpen(connection);
        if (refusal != SlotRefusal.None)
        {
            context.Response.Headers.RetryAfter = "5";
            return RealtimeErrors.ConnectionLimit.Problem(refusal switch
            {
                SlotRefusal.Address => "This address already holds the most realtime connections allowed.",
                SlotRefusal.Pending => "Too many realtime connections are waiting to sign in.",
                _ => "This server already holds the most realtime connections allowed.",
            });
        }

        System.Net.WebSockets.WebSocket socket;
        try
        {
            socket = await context.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext
            {
                SubProtocol = RealtimeProtocol.Subprotocol,
                KeepAliveInterval = settings.KeepAliveInterval,
                KeepAliveTimeout = settings.KeepAliveTimeout,
            }).ConfigureAwait(false);
        }
        catch
        {
            services.Registry.Leave(connection, entry: null, signedIn: false, credentialKey: null);
            throw;
        }

        using (socket)
        {
            connection.Attach(socket);
            await connection.RunAsync(lifetime.ApplicationStopping).ConfigureAwait(false);
        }

        return TypedResults.Empty;
    }
}
