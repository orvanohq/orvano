// The .NET 10 shim (spec 0055, AC-3; spec 0053's in container contract). Listens on 0.0.0.0:$PORT, answers
// GET /_orvano/ready, and passes every other request to the function's public static Function.HandleAsync. A handler
// that throws or answers null gets 500 {"error":"function_failed"} with its error on stderr; nothing about a request is
// written to stdout. With --check it only loads the handler and names the rule a function breaks.
using System.Reflection;
using Microsoft.AspNetCore.Http;

var handler = Handler.Load(out var problem);
if (args.Contains("--check"))
{
    Console.WriteLine(handler is null ? $"orvano: {problem}" : "orvano: the handler loads");
    return handler is null ? 1 : 0;
}

if (handler is null)
{
    Console.Error.WriteLine($"orvano: {problem}");
    return 1;
}

var port = int.TryParse(Environment.GetEnvironmentVariable("PORT"), out var p) ? p : 8080;
var builder = WebApplication.CreateSlimBuilder(args);
builder.Logging.ClearProviders();
builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
var app = builder.Build();

app.Run(async context =>
{
    if (HttpMethods.IsGet(context.Request.Method) && context.Request.Path == "/_orvano/ready" && !context.Request.QueryString.HasValue)
    {
        context.Response.ContentType = "text/plain";
        await context.Response.WriteAsync("ready");
        return;
    }

    // Spec 0062, AC-12: the executor names each call with a nonce in this header. The shim takes it off before the handler
    // sees the request and writes the call's markers around it on stdout and stderr; the handler never learns the nonce.
    var sent = context.Request.Headers[CallMarkers.Header].ToString();
    var nonce = CallMarkers.IsNonce(sent) ? sent : null;
    context.Request.Headers.Remove(CallMarkers.Header);
    await CallMarkers.MarkAsync(nonce, "start");
    try
    {
        var result = await handler(context) ?? throw new InvalidOperationException("Function.HandleAsync answered null.");
        await result.ExecuteAsync(context);
        await context.Response.CompleteAsync();
    }
    catch (Exception error)
    {
        await Console.Error.WriteLineAsync($"orvano: the handler failed: {error}");
        if (context.Response.HasStarted)
        {
            context.Abort();
            return;
        }

        context.Response.Clear();
        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync("""{"error":"function_failed"}""");
        await context.Response.CompleteAsync();
    }
    finally
    {
        await CallMarkers.MarkAsync(nonce, "end");
    }
});

await app.RunAsync();
return 0;

/// <summary>The call markers of spec 0062, AC-12, written to stdout and stderr around each call.</summary>
internal static class CallMarkers
{
    public const string Header = "Orvano-Sandbox-Call";

    public static bool IsNonce(string? text) => text is { Length: 32 } && text.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');

    public static async Task MarkAsync(string? nonce, string edge)
    {
        if (nonce is null)
        {
            return;
        }

        var line = edge == "start" ? $"\u001eorvano-call {nonce} start\n" : $"\n\u001eorvano-call {nonce} end\n";
        await Console.Out.WriteAsync(line);
        await Console.Out.FlushAsync();
        await Console.Error.WriteAsync(line);
        await Console.Error.FlushAsync();
    }
}

/// <summary>Finds the function's handler by the rules of spec 0055, AC-3.</summary>
internal static class Handler
{
    public static Func<HttpContext, Task<IResult>>? Load(out string problem)
    {
        var name = typeof(Handler).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "OrvanoFunctionAssembly")?.Value;
        if (string.IsNullOrEmpty(name))
        {
            problem = "the shim was built without the function's assembly name";
            return null;
        }

        Assembly assembly;
        try
        {
            assembly = Assembly.Load(name);
        }
        catch (Exception e)
        {
            problem = $"could not load the function's assembly {name}: {e.Message}";
            return null;
        }

        Type[] types;
        try
        {
            types = assembly.GetExportedTypes();
        }
        catch (ReflectionTypeLoadException e)
        {
            types = [.. e.Types.Where(t => t is { IsPublic: true })!];
        }

        var classes = types.Where(t => t is { Name: "Function", IsClass: true, IsAbstract: true, IsSealed: true }).ToList();
        if (classes.Count != 1)
        {
            problem = classes.Count == 0
                ? $"{name} must hold one public static class named Function"
                : $"{name} holds {classes.Count} public static classes named Function; keep exactly one";
            return null;
        }

        var method = classes[0].GetMethod("HandleAsync", BindingFlags.Public | BindingFlags.Static, [typeof(HttpContext)]);
        if (method is null || method.ReturnType != typeof(Task<IResult>))
        {
            problem = $"{classes[0].FullName} must have public static Task<IResult> HandleAsync(HttpContext context)";
            return null;
        }

        problem = "";
        return method.CreateDelegate<Func<HttpContext, Task<IResult>>>();
    }
}
