// The runtime check function for dotnet10 (spec 0055, AC-3 and AC-12): its version, and outbound HTTP through
// HttpClient, which reads the sandbox's proxy variables itself.
using Microsoft.AspNetCore.Http;

namespace RuntimeCheck;

public static class Function
{
    public static async Task<IResult> HandleAsync(HttpContext context)
    {
        switch (context.Request.Path.Value)
        {
            case "/version":
                return Results.Json(new { version = Environment.Version.ToString() });
            case "/fetch":
                using (var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) })
                {
                    var answer = await http.GetAsync(context.Request.Query["to"].ToString());
                    return Results.Json(new { status = (int)answer.StatusCode, body = await answer.Content.ReadAsStringAsync() });
                }

            case "/throw":
                throw new InvalidOperationException("runtime-check-error");
            default:
                return Results.Text("hi");
        }
    }
}
