using Microsoft.AspNetCore.Http;

namespace Orvano.Infrastructure.Api;

/// <summary>Which part of the host a path belongs to.</summary>
public static class ApiPaths
{
    /// <summary>The root of the API.</summary>
    public const string V1 = "/v1";

    /// <summary>The root of the console files.</summary>
    public const string Console = "/console";

    /// <summary>
    /// The path is <c>/v1</c> or starts with <c>/v1/</c>, in any case: routing matches route literals ignoring case, so
    /// a case sensitive test would let <c>/V1/...</c> reach an endpoint past every <c>/v1</c> stage.
    /// </summary>
    public static bool IsV1(PathString path) => path.StartsWithSegments(V1, StringComparison.OrdinalIgnoreCase);

    /// <summary>The path is <c>/console</c> or starts with <c>/console/</c>, in any case, like <see cref="IsV1"/>.</summary>
    public static bool IsConsole(PathString path) => path.StartsWithSegments(Console, StringComparison.OrdinalIgnoreCase);

    /// <summary>A changing method: <c>POST</c>, <c>PATCH</c> or <c>DELETE</c>.</summary>
    public static bool IsMutating(string method) =>
        HttpMethods.IsPost(method) || HttpMethods.IsPatch(method) || HttpMethods.IsDelete(method);
}
