using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.SigningKeys;

/// <summary>A project's public signing keys, as any JOSE library reads them.</summary>
/// <param name="Keys">The public JWK of every current or retiring key, current first.</param>
internal sealed record JwksBody(IReadOnlyList<PublicJwk> Keys);

/// <summary>The public half of an ES256 signing key as a JWK (RFC 7517). Never a private part.</summary>
/// <param name="Kty">Always <c>EC</c>.</param>
/// <param name="Crv">Always <c>P-256</c>.</param>
/// <param name="X">The curve point's x coordinate, base64url.</param>
/// <param name="Y">The curve point's y coordinate, base64url.</param>
/// <param name="Kid">The key's ID, <c>sgk_…</c>: the <c>kid</c> in the header of every token it signs.</param>
/// <param name="Alg">Always <c>ES256</c>.</param>
/// <param name="Use">Always <c>sig</c>.</param>
internal sealed record PublicJwk(string Kty, string Crv, string X, string Y, string Kid, string Alg, string Use)
{
    /// <summary>Reads the stored <c>public_jwk</c> text.</summary>
    public static PublicJwk Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        string Read(string name) => root.GetProperty(name).GetString() ?? throw new JsonException($"The stored JWK has no {name}.");
        return new PublicJwk(Read("kty"), Read("crv"), Read("x"), Read("y"), Read("kid"), Read("alg"), Read("use"));
    }
}

/// <summary>
/// <c>GET /v1/auth/projects/{project_id}/jwks</c> (spec 0016): anonymous, the project in the path because JWKS clients
/// cannot send headers. Never holds a private part.
/// </summary>
internal static class JwksEndpoint
{
    private const string Sql = """
        SELECT public_jwk::text FROM auth.signing_keys
        WHERE project_id = $1 AND (retires_at IS NULL OR retires_at > $2)
        ORDER BY (retires_at IS NULL) DESC, created_at DESC, id DESC
        """;

    public static async Task<Results<Ok<JwksBody>, ProblemResult>> GetAsync(
        [FromRoute(Name = "project_id")] ProjectId projectId,
        HttpContext context,
        NpgsqlDataSource database,
        IProjectDirectory projects,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (await projects.FindAsync(projectId, cancellationToken).ConfigureAwait(false) is null)
        {
            return ProjectErrors.ProjectNotFound.Problem($"No project has the ID {projectId}.");
        }

        var keys = new List<PublicJwk>();
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
            await using (var command = new NpgsqlCommand(Sql, connection, transaction))
            {
                command.Parameters.Add(SigningKeyJobs.Uuid(projectId.Value));
                command.Parameters.Add(Orvano.Modules.Auth.UserSessions.UserSessionRows.Time(time.GetUtcNow()));
                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    keys.Add(PublicJwk.Parse(reader.GetString(0)));
                }
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        context.Response.Headers.CacheControl = "public, max-age=300";
        return TypedResults.Ok(new JwksBody(keys));
    }
}
