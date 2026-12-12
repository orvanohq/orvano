using Microsoft.AspNetCore.Http;

/// <summary>An Orvano function on .NET 10. Orvano calls HandleAsync for every request.</summary>
/// <remarks>Outbound HttpClient calls go through the sandbox's proxy on their own.</remarks>
public static class Function
{
    public static Task<IResult> HandleAsync(HttpContext context) =>
        Task.FromResult(Results.Json(new
        {
            message = "Hello from Orvano",
            method = context.Request.Method,
            path = context.Request.Path.Value,
        }));
}
