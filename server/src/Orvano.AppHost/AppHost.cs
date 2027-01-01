// Contributor orchestration: Postgres 17, the orvano host, the executor and its socket proxy (spec 0002, "Contributor
// AppHost", and spec 0053),
// the console dev server (spec 0003, "Contributor dev server") and Mailpit (spec 0017).
// No Caddy here: the Compose smoke test exercises the Caddyfile.
var builder = DistributedApplication.CreateBuilder(args);

// Not named "orvano": Aspire resource names are unique and the host already uses it. The volume is named after this
// checkout's path, so each worktree has its own database; the generated password is kept in the user secrets.
var database = builder.AddPostgres("postgres")
    .WithImageTag("17")
    .WithDataVolume()
    .AddDatabase("orvano-db", databaseName: "orvano");

// The function sandbox (spec 0053): the executor runs as a container built from its Dockerfile, so it can join the
// per project networks it creates, and reaches Docker only through docker-guard (the same image, spec 0101) and the socket
// proxy behind it, with the same flags as
// deploy/compose.yaml. Its own instance name and subnet pool keep its objects apart from a Compose stack on this machine.
// Unlike Compose, no container here gets a read only root here: Aspire copies files into each container before it starts
// it, which Docker refuses on a read only root ("container rootfs is marked read-only").
var executorToken = builder.AddParameter("executor-token", new GenerateParameterDefault { MinLength = 48, Special = false },
    secret: true, persist: true);
var repoRoot = Path.GetFullPath(Path.Combine(builder.AppHostDirectory, "../../.."));

builder.AddContainer("docker-socket-proxy", "wollomatic/socket-proxy", "1.14.0")
    .WithArgs(SocketProxyFlags.Read(Path.Combine(repoRoot, "deploy/compose.yaml")))
    .WithBindMount("/var/run/docker.sock", "/var/run/docker.sock", isReadOnly: true)
    .WithContainerRuntimeArgs("--user", "0:0", "--cap-drop", "ALL", "--security-opt", "no-new-privileges:true");

builder.AddDockerfile("docker-guard", repoRoot, "deploy/orvano-executor.Dockerfile")
    .WithArgs("docker-guard")
    .WithEnvironment("Guard__RuntimeRegistry", "orvano-dev")
    // The image's health check asks the executor's port, which this process does not open.
    .WithContainerRuntimeArgs("--no-healthcheck", "--cap-drop", "ALL", "--security-opt", "no-new-privileges:true");

var executor = builder.AddDockerfile("orvano-executor", repoRoot, "deploy/orvano-executor.Dockerfile")
    .WithHttpEndpoint(targetPort: 8080, name: "http")
    .WithHttpHealthCheck("/healthz")
    .WithContainerRuntimeArgs("--tmpfs", "/tmp:size=1g", "--cap-drop", "ALL", "--security-opt", "no-new-privileges:true")
    .WithEnvironment("Executor__Token", executorToken)
    .WithEnvironment("Executor__Docker__Url", "http://docker-guard:2375")
    .WithEnvironment("Executor__Sandbox__Instance", "dev")
    .WithEnvironment("Executor__Sandbox__SubnetPool", "10.212.0.0/16")
    // The runtime images deploy/build-runtimes.sh orvano-dev builds from this checkout (spec 0055).
    .WithEnvironment("Executor__Builds__RuntimeRegistry", "orvano-dev");

// The contributor's dev master key (spec 0009): made once, kept in the AppHost's user secrets, so it survives restarts.
// Wiping the user secrets makes a new key, and the dev database must then be reset.
var masterKey = builder.AddParameter("master-key", new MasterKeyDefault(), secret: true, persist: true);

var orvano = builder.AddProject<Projects.Orvano_Host>("orvano")
    .WithReference(database, connectionName: "orvano")
    .WithEnvironment("Secrets__MasterKey", masterKey)
    .WaitFor(database)
    .WithHttpHealthCheck("/readyz")
    .WithEnvironment("Executor__BaseUrl", executor.GetEndpoint("http"))
    .WithEnvironment("Executor__Token", executorToken)
    // File bytes (spec 0041) in a git ignored folder at the repo root, so they survive restarts like the dev database.
    .WithEnvironment("Storage__RootPath", Path.GetFullPath(Path.Combine(builder.AppHostDirectory, "../../../.orvano/storage")))
    .WithEnvironment("Functions__SourcePath", Path.GetFullPath(Path.Combine(builder.AppHostDirectory, "../../../.orvano/functions")))
    .WithEnvironment("Functions__Runtimes__Registry", "orvano-dev");

// Static sites (spec 0076): files beside the others, served at http://<site>.sites.localhost:<orvano port>, which every
// browser resolves to this machine without a hosts entry.
orvano.WithEnvironment("Sites__RootPath", Path.GetFullPath(Path.Combine(builder.AppHostDirectory, "../../../.orvano/sites")));
orvano.WithEnvironment("Sites__BaseUrl", ReferenceExpression.Create($"http://sites.localhost:{orvano.GetEndpoint("http").Property(EndpointProperty.Port)}"));
// Spec 0083: custom domains such as shop.example.test may be added and proved against a local DNS.
orvano.WithEnvironment("Sites__Domains__AllowLocalNames", "true");
// Backups (spec 0092): the backup folder and its work folder beside the others; the default under /var/lib is not writable here.
orvano.WithEnvironment("Backups__LocalPath", Path.GetFullPath(Path.Combine(builder.AppHostDirectory, "../../../.orvano/backups")));

// Function code reaches orvano's API at http://orvano.internal/v1/ through the executor's egress proxy (spec 0062).
executor.WithEnvironment("Executor__Egress__ApiUpstream", orvano.GetEndpoint("http"));

// The console's Vite dev server, with hot reload (spec 0074). Vite reads PORT; the dashboard link opens /console/, the
// base path. It proxies /v1 (with realtime sockets), /mcp, /oauth and /.well-known to orvano (ORVANO_API_URL, spec 0010
// "Dev proxy"), so the browser sees one origin and the session cookie works; orvano accepts the dev server's origin in
// its CSRF check (Auth:AllowedOrigins).
var console = builder.AddJavaScriptApp("console", "../../../console", "dev")
    .WithPnpm()
    .WithHttpEndpoint(env: "PORT")
    .WithEnvironment("ORVANO_API_URL", orvano.GetEndpoint("http"))
    .WithUrls(context =>
    {
        foreach (var url in context.Urls)
        {
            url.Url = new UriBuilder(url.Url) { Path = "/console/" }.ToString();
        }
    });

orvano.WithEnvironment("Auth__AllowedOrigins__0", console.GetEndpoint("http"));

// Every link orvano makes (invite and reset links, spec 0024) starts with its public URL: here the console dev server.
orvano.WithEnvironment("Api__PublicUrl", console.GetEndpoint("http"));

// A project's own SMTP settings refuse private hosts (spec 0054, AC-21); the dev Mailpit is on localhost.
orvano.WithEnvironment("Email__Smtp__AllowPrivateHosts", "true");

// Webhooks refuse loopback and http (spec 0057, AC-13); a dev receiver runs on this machine.
orvano.WithEnvironment("Webhooks__AllowHttp", "true");
orvano.WithEnvironment("Webhooks__AllowPrivateRanges", "127.0.0.0/8,::1/128");

// Mailpit catches every email orvano sends (spec 0017); its web UI shows them. It is not wired into orvano: SMTP lives
// in the database, so save host localhost, port 1025, security none in the console's Instance settings, Email. The tag
// matches the tests' MailpitContainer.
builder.AddContainer("mailpit", "axllent/mailpit", "v1.34.1")
    .WithHttpEndpoint(port: 8025, targetPort: 8025, name: "ui")
    .WithEndpoint(port: 1025, targetPort: 1025, name: "smtp");

builder.Build().Run();

/// <summary>
/// A master key default: base64 of 32 random bytes, which Aspire's <see cref="GenerateParameterDefault"/> cannot make
/// (it makes random characters).
/// </summary>
internal sealed class MasterKeyDefault : ParameterDefault
{
    public override string GetDefaultValue() => Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

    // Only run mode uses this parameter; a published manifest asks for the value instead.
    public override void WriteToManifest(Aspire.Hosting.Publishing.ManifestPublishingContext context)
    {
    }
}

/// <summary>Reads the socket proxy's flags from <c>deploy/compose.yaml</c>, so the AppHost runs the same allowlist.</summary>
internal static class SocketProxyFlags
{
    public static string[] Read(string composePath)
    {
        var flags = new List<string>();
        var inService = false;
        var inCommand = false;
        foreach (var line in File.ReadLines(composePath))
        {
            if (line.StartsWith("  docker-socket-proxy:", StringComparison.Ordinal))
            {
                inService = true;
                continue;
            }

            if (!inService)
            {
                continue;
            }

            if (line.Length > 2 && line[2] != ' ' && line[0] == ' ')
            {
                break;
            }

            if (line.Trim() == "command:")
            {
                inCommand = true;
                continue;
            }

            if (inCommand)
            {
                var item = line.Trim();
                if (!item.StartsWith("- '", StringComparison.Ordinal) || !item.EndsWith('\''))
                {
                    break;
                }

                flags.Add(item[3..^1]);
            }
        }

        return flags.Count > 0 ? [.. flags] : throw new InvalidOperationException($"No docker-socket-proxy command flags in {composePath}.");
    }
}
