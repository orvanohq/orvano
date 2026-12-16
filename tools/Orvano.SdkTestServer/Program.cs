using System.Runtime.InteropServices;
using System.Text.Json;
using Orvano.OidcStub;
using Orvano.SdkTestServer;

// The SDK test server (spec 0020, AC-21). Usage:
//   dotnet run --project tools/Orvano.SdkTestServer -- [--out <file>] [--root <dir>] [--no-build] [--exit-on-stdin-close]
string? outFile = null;
string? rootArgument = null;
var build = true;
var exitOnStdinClose = false;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--out" when i + 1 < args.Length:
            outFile = args[++i];
            break;
        case "--root" when i + 1 < args.Length:
            rootArgument = args[++i];
            break;
        case "--no-build":
            build = false;
            break;
        case "--exit-on-stdin-close":
            exitOnStdinClose = true;
            break;
        default:
            Console.Error.WriteLine($"Unknown argument {args[i]}. Usage: [--out <file>] [--root <dir>] [--no-build] [--exit-on-stdin-close]");
            return 2;
    }
}

var root = Path.GetFullPath(rootArgument ?? Directory.GetCurrentDirectory());
if (!File.Exists(Path.Combine(root, "Orvano.slnx")))
{
    Console.Error.WriteLine($"{root} is not the repo root (no Orvano.slnx). Run from the root or pass --root.");
    return 2;
}

var file = Path.GetFullPath(outFile ?? Path.Combine(root, ".sdk-test-server.json"));
var logFile = file + ".log";
File.WriteAllText(logFile, "");

using var stop = new CancellationTokenSource();
using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
{
    context.Cancel = true;
    stop.Cancel();
});
using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, context =>
{
    context.Cancel = true;
    stop.Cancel();
});
if (exitOnStdinClose)
{
    _ = Task.Run(async () =>
    {
        await Console.OpenStandardInput().CopyToAsync(Stream.Null);
        await stop.CancelAsync();
    });
}

// Spec 0041: file bytes live in a fresh folder of their own, removed on stop.
// One temporary folder per run for what the host keeps on disk: storage files and function build sources (spec 0055).
var dataPath = Path.Combine(Path.GetTempPath(), $"orvano-sdk-tests-{Guid.NewGuid():N}");

var step = "start";
await using var containers = new Containers();
OidcStub? oidc = null;
HostProcess? host = null;
try
{
    step = "start Postgres";
    Console.WriteLine($"Step: {step}");
    await containers.StartPostgresAsync(stop.Token);

    step = "start Mailpit";
    Console.WriteLine($"Step: {step}");
    await containers.StartMailpitAsync(stop.Token);

    if (build)
    {
        step = "build the host";
        Console.WriteLine($"Step: {step}");
        await HostProcess.BuildAsync(root, logFile, stop.Token);
    }

    step = "start the OIDC stub";
    Console.WriteLine($"Step: {step}");
    oidc = await OidcStub.StartAsync(cancellationToken: stop.Token);

    step = "start the host";
    Console.WriteLine($"Step: {step}");
    host = HostProcess.Start(root, containers.ConnectionString, logFile, new Dictionary<string, string>
    {
        ["Auth__OAuth__Google__DiscoveryUrl"] = oidc.DiscoveryUrl(OidcStub.Google),
        ["Auth__OAuth__Apple__DiscoveryUrl"] = oidc.DiscoveryUrl(OidcStub.Apple),
        ["Storage__RootPath"] = Path.Combine(dataPath, "storage"),
        ["Functions__SourcePath"] = Path.Combine(dataPath, "functions"),
        // Spec 0076: the host makes and probes its sites folder at startup; the default under /var/lib is not writable here.
        ["Sites__RootPath"] = Path.Combine(dataPath, "sites"),
        // Spec 0092: the host makes and probes its backup work folder at startup; the default under /var/lib is not writable here.
        ["Backups__LocalPath"] = Path.Combine(dataPath, "backups"),
    });

    step = "wait for /readyz";
    Console.WriteLine($"Step: {step}");
    await host.WaitUntilReadyAsync(TimeSpan.FromSeconds(120), stop.Token);

    using var provisioner = new Provisioner(host.Url, root);
    step = "claim the instance";
    Console.WriteLine($"Step: {step}");
    await provisioner.ClaimAsync(host.SetupToken, stop.Token);

    step = "wait for the admin member";
    Console.WriteLine($"Step: {step}");
    await provisioner.WaitForAdminAsync(TimeSpan.FromSeconds(30), stop.Token);

    step = "create the project, platforms, SMTP settings, server key and forwarding key";
    Console.WriteLine($"Step: {step}");
    var provisioned = await provisioner.CreateProjectAsync(containers.MailpitSmtpPort, stop.Token);

    step = "save the Google and Apple providers";
    Console.WriteLine($"Step: {step}");
    await provisioner.SaveOAuthProvidersAsync(provisioned.Project, oidc, stop.Token);

    step = "create the bucket";
    Console.WriteLine($"Step: {step}");
    await provisioner.CreateBucketAsync(provisioned.Project, stop.Token);

    step = "mint a CLI token";
    Console.WriteLine($"Step: {step}");
    var cliToken = await provisioner.MintCliTokenAsync(stop.Token);

    // Spec 0072: orvano mcp gets its own CLI login, since the CLI suite's logout revokes cli_token.
    var cliTokenMcp = await provisioner.MintCliTokenAsync(stop.Token);

    // Spec 0075: the config as code suite gets its own too, for the same reason.
    var cliTokenConfig = await provisioner.MintCliTokenAsync(stop.Token);

    // Spec 0079: orvano init gets its own too, for the same reason.
    var cliTokenInit = await provisioner.MintCliTokenAsync(stop.Token);

    // Spec 0081: the skills eval makes a project per attempt as the admin, so it gets its own too.
    var cliTokenEval = await provisioner.MintCliTokenAsync(stop.Token);

    // Spec 0081: sites take a member's CLI login, so the eval's deploy-site scenario signs its CLI in with a sixth.
    var cliTokenSite = await provisioner.MintCliTokenAsync(stop.Token);

    step = "issue the agent tokens";
    Console.WriteLine($"Step: {step}");
    var agentToken = await provisioner.IssueAgentTokenAsync(provisioned.Project, "SDK tests", ["database.read"], stop.Token);
    var agentTokenCli = await provisioner.IssueAgentTokenAsync(provisioned.Project, "CLI tests", ["database.read", "database.write"], stop.Token);
    var agentTokenMcp = await provisioner.IssueAgentTokenAsync(provisioned.Project, "MCP checks", ["database.read", "database.write", "admin"], stop.Token);

    step = "write the file";
    var json = JsonSerializer.Serialize(new Dictionary<string, string>
    {
        ["url"] = host.Url.GetLeftPart(UriPartial.Authority),
        ["project"] = provisioned.Project,
        ["server_key"] = provisioned.ServerKey,
        ["forwarding_key"] = provisioned.ForwardingKey,
        ["mailpit_url"] = containers.MailpitUrl.GetLeftPart(UriPartial.Authority),
        ["redirect_url"] = $"{Provisioner.PlatformOrigin}/auth",
        ["oauth_providers"] = "google apple",
        ["oidc_url"] = oidc.BaseUrl,
        ["app_scheme"] = Provisioner.AppScheme,
        ["cli_token"] = cliToken,
        ["cli_token_mcp"] = cliTokenMcp,
        ["cli_token_config"] = cliTokenConfig,
        ["cli_token_init"] = cliTokenInit,
        ["cli_token_eval"] = cliTokenEval,
        ["cli_token_site"] = cliTokenSite,
        ["agent_token"] = agentToken,
        ["agent_token_cli"] = agentTokenCli,
        ["agent_token_mcp"] = agentTokenMcp,
        ["bucket"] = Provisioner.Bucket,
    });
    await File.WriteAllTextAsync(file, json, stop.Token);
    Console.WriteLine($"Ready: {file}");

    step = "serve";
    try
    {
        await Task.Delay(Timeout.Infinite, stop.Token);
    }
    catch (OperationCanceledException)
    {
        Console.WriteLine("Stopping.");
    }

    return 0;
}
catch (OperationCanceledException) when (stop.IsCancellationRequested)
{
    Console.Error.WriteLine($"Stopped during step '{step}'.");
    return 1;
}
catch (Exception error)
{
    Console.Error.WriteLine($"Failed at step '{step}': {error.Message}");
    Console.Error.WriteLine($"The host's output is in {logFile}. Its last lines:");
    var setupToken = host?.SetupToken;
    if (host is not null)
    {
        await host.DisposeAsync();
        host = null;
    }

    foreach (var line in LastLines(logFile, 40))
    {
        Console.Error.WriteLine($"  {(string.IsNullOrEmpty(setupToken) ? line : line.Replace(setupToken, "[redacted]", StringComparison.Ordinal))}");
    }

    return 1;
}
finally
{
    if (host is not null)
    {
        await host.DisposeAsync();
    }

    if (oidc is not null)
    {
        await oidc.DisposeAsync();
    }

    File.Delete(file);
    if (Directory.Exists(dataPath))
    {
        Directory.Delete(dataPath, recursive: true);
    }
}

// The end of the host's log, so a startup failure shows in a CI log that keeps only this program's output. The host gets
// its setup token from a setting, so it never logs it (the caller masks it anyway); a missing file prints nothing.
static IEnumerable<string> LastLines(string path, int count)
{
    try
    {
        var lines = File.ReadAllLines(path);
        return lines.Skip(Math.Max(0, lines.Length - count));
    }
    catch (IOException)
    {
        return [];
    }
}
