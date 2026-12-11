// Contributor orchestration: Postgres 17, the orvano host, the executor (spec 0002, "Contributor AppHost"),
// the console dev server (spec 0003, "Contributor dev server") and Mailpit (spec 0017).
// No Caddy here: the Compose smoke test exercises the Caddyfile.
var builder = DistributedApplication.CreateBuilder(args);

// Not named "orvano": Aspire resource names are unique and the host already uses it.
var database = builder.AddPostgres("postgres")
    .WithImageTag("17")
    .AddDatabase("orvano-db", databaseName: "orvano");

var executor = builder.AddProject<Projects.Orvano_Executor>("orvano-executor")
    .WithHttpHealthCheck("/healthz");

// The contributor's dev master key (spec 0009): made once, kept in the AppHost's user secrets, so it survives restarts.
// Wiping the user secrets makes a new key, and the dev database must then be reset.
var masterKey = builder.AddParameter("master-key", new MasterKeyDefault(), secret: true, persist: true);

var orvano = builder.AddProject<Projects.Orvano_Host>("orvano")
    .WithReference(database, connectionName: "orvano")
    .WithEnvironment("Secrets__MasterKey", masterKey)
    .WaitFor(database)
    .WithHttpHealthCheck("/readyz")
    .WithEnvironment("Executor__BaseUrl", executor.GetEndpoint("http"))
    // File bytes (spec 0041) in a git ignored folder at the repo root, so they survive restarts like the dev database.
    .WithEnvironment("Storage__RootPath", Path.GetFullPath(Path.Combine(builder.AppHostDirectory, "../../../.orvano/storage")));

// The console's Next.js dev server, with hot reload. next dev reads PORT; the dashboard link opens /console/, the base
// path. It proxies /v1 to orvano (ORVANO_API_URL, spec 0010 "Dev proxy"), so the browser sees one origin and the
// session cookie works; orvano accepts the dev server's origin in its CSRF check (Auth:AllowedOrigins).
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
