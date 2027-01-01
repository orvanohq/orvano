using System.Collections.Concurrent;
using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Orvano.IntegrationTests;

/// <summary>One way the stub misbehaves (spec 0066 test scenarios).</summary>
public enum GitHubStubFault
{
    /// <summary>Behaves like GitHub.</summary>
    None,

    /// <summary>Every archive download answers <c>502</c>.</summary>
    ArchiveDown,

    /// <summary>Every archive download answers <c>404</c>, as when the App was removed from the repository.</summary>
    ArchiveGone,

    /// <summary>Every API call answers <c>403</c> with <c>x-ratelimit-remaining: 0</c>.</summary>
    RateLimited,

    /// <summary>The archive redirect points at a host other than the codeload host.</summary>
    ForeignRedirect,

    /// <summary>Every comment call answers <c>403</c>, as for an App made before spec 0087 without the pull requests permission.</summary>
    CommentsForbidden,
}

/// <summary>A pull request comment the stub holds (spec 0087).</summary>
public sealed record StubComment(long Id, string Repository, int Number, string Body);

/// <summary>A repository the stub serves.</summary>
public sealed class StubRepository(long id, string fullName, long installationId)
{
    public long Id { get; } = id;

    public string FullName { get; set; } = fullName;

    public long InstallationId { get; set; } = installationId;

    /// <summary>Branch name to head commit.</summary>
    public ConcurrentDictionary<string, string> Branches { get; } = new(StringComparer.Ordinal);

    /// <summary>Tag name to its commit.</summary>
    public ConcurrentDictionary<string, string> Tags { get; } = new(StringComparer.Ordinal);

    /// <summary>Commit to its gzipped tar archive.</summary>
    public ConcurrentDictionary<string, byte[]> Archives { get; } = new(StringComparer.Ordinal);
}

/// <summary>
/// A loopback GitHub for the spec 0066 tests: the manifest conversion, App JWT checks (RS256 under the key it handed
/// out), installation tokens narrowed to repositories with their revoke, repositories, branch heads, installations and
/// the archive through a redirect to its codeload path on the same address. It records every call it answered.
/// </summary>
public sealed class GitHubStub : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly ConcurrentDictionary<string, StubToken> _tokens = new(StringComparer.Ordinal);
    private RSA? _key;

    private GitHubStub(WebApplication app, string baseUrl)
    {
        _app = app;
        BaseUrl = baseUrl;
    }

    public sealed record StubToken(long InstallationId, IReadOnlyList<long>? RepositoryIds, IReadOnlyList<string>? RepositoryNames, string Permissions)
    {
        public bool Revoked { get; set; }
    }

    public string BaseUrl { get; }

    public string ApiUrl => BaseUrl;

    /// <summary>The <c>host:port</c> the archive redirect goes to.</summary>
    public string CodeloadHost => new Uri(BaseUrl).Authority;

    public long AppId { get; set; } = 424242;

    public string Slug { get; set; } = "orvano-test";

    public string OwnerLogin { get; set; } = "octo";

    public string OwnerType { get; set; } = "User";

    private static readonly string[] PullRequestEvents = ["push", "pull_request"];

    private static readonly string[] PushOnly = ["push"];

    /// <summary>Whether installations answer with <c>pull_requests: write</c> and the <c>pull_request</c> event (spec 0087, AC-12).</summary>
    public bool PullRequestPermission { get; set; } = true;

    public string WebhookSecret { get; set; } = "whsec_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    public string ClientId { get; set; } = "Iv23stubclient";

    public string ClientSecret { get; set; } = "cs_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    /// <summary>The one manifest code the conversion accepts; used once.</summary>
    public string? Code { get; set; }

    public GitHubStubFault Fault { get; set; }

    public ConcurrentDictionary<long, string> Installations { get; } = new();

    public ConcurrentDictionary<long, StubRepository> Repositories { get; } = new();

    /// <summary>Every call, as <c>METHOD path auth</c> (auth <c>jwt</c>, <c>token</c> or <c>none</c>).</summary>
    public ConcurrentQueue<string> Calls { get; } = new();

    public IReadOnlyCollection<StubToken> Tokens => [.. _tokens.Values];

    /// <summary>The installation token strings the stub handed out, for the leak scans.</summary>
    public IReadOnlyCollection<string> IssuedTokens => [.. _tokens.Keys];

    /// <summary>The size of the key the next conversion answers.</summary>
    public int KeyBits { get; set; } = 2048;

    /// <summary>What <c>GET /app/hook/deliveries</c> answers: objects with GitHub's delivery fields.</summary>
    public ConcurrentQueue<object> HookDeliveries { get; } = new();

    /// <summary>The pull request comments, by ID (spec 0087).</summary>
    public ConcurrentDictionary<long, StubComment> Comments { get; } = new();

    private long _nextComment = 1000;

    /// <summary>Runs while an archive is being downloaded, before its bytes are sent.</summary>
    public Func<Task>? OnArchive { get; set; }

    /// <summary>Runs while a pull request comment is being made, before the answer.</summary>
    public Func<Task>? OnComment { get; set; }

    /// <summary>Back to a stub with no App, repository, call or fault, for the next test of a class.</summary>
    public void Reset()
    {
        Code = null;
        PullRequestPermission = true;
        Fault = GitHubStubFault.None;
        OnArchive = null;
        OnComment = null;
        OwnerLogin = "octo";
        OwnerType = "User";
        KeyBits = 2048;
        Installations.Clear();
        Repositories.Clear();
        Calls.Clear();
        Headers.Clear();
        HookDeliveries.Clear();
        Comments.Clear();
        _tokens.Clear();
    }

    /// <summary>Every header the stub received, for the leak checks.</summary>
    public ConcurrentQueue<string> Headers { get; } = new();

    public string Pem => (_key ?? throw new InvalidOperationException("No App yet.")).ExportRSAPrivateKeyPem();

    public static Dictionary<string, string> Settings(GitHubStub stub) => new()
    {
        ["GitHub:ApiUrl"] = stub.ApiUrl,
        ["GitHub:WebUrl"] = stub.BaseUrl,
        ["GitHub:CodeloadHost"] = stub.CodeloadHost,
        ["GitHub:AllowLocal"] = "true",
        ["Api:PublicUrl"] = "http://localhost:8080",
    };

    public static async Task<GitHubStub> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        GitHubStub? stub = null;
        app.Use(async (context, next) =>
        {
            foreach (var header in context.Request.Headers)
            {
                stub!.Headers.Enqueue($"{header.Key}: {header.Value}");
            }

            await next(context);
        });
        app.MapPost("/app-manifests/{code}/conversions", (string code) => stub!.ConvertManifest(code));
        app.MapGet("/app/installations", (HttpContext c) => stub!.ListInstallations(c));
        app.MapPost("/app/installations/{id:long}/access_tokens", (HttpContext c, long id) => stub!.IssueTokenAsync(c, id));
        app.MapDelete("/installation/token", (HttpContext c) => stub!.Revoke(c));
        app.MapGet("/installation/repositories", (HttpContext c) => stub!.ListRepositories(c));
        app.MapGet("/app/hook/deliveries", (HttpContext c) => stub!.WithJwt(c, "GET app/hook/deliveries", () => Results.Json(stub.HookDeliveries.ToArray())));
        app.MapGet("/repos/{owner}/{name}/installation", (HttpContext c, string owner, string name) => stub!.RepositoryInstallation(c, owner, name));
        app.MapGet("/repos/{owner}/{name}", (HttpContext c, string owner, string name) => stub!.Repository(c, owner, name));
        app.MapGet("/repos/{owner}/{name}/commits/{**branch}", (HttpContext c, string owner, string name, string branch) => stub!.Head(c, owner, name, branch));
        app.MapGet("/repos/{owner}/{name}/tarball/{commit}", (HttpContext c, string owner, string name, string commit) => stub!.Tarball(c, owner, name, commit));
        app.MapPost("/repos/{owner}/{name}/issues/{number:int}/comments", (HttpContext c, string owner, string name, int number) => stub!.CreateCommentAsync(c, owner, name, number));
        app.MapMethods("/repos/{owner}/{name}/issues/comments/{id:long}", ["PATCH"], (HttpContext c, string owner, string name, long id) => stub!.EditCommentAsync(c, owner, name, id));
        app.MapGet("/codeload/{owner}/{name}/legacy.tar.gz/{commit}", (HttpContext c, string owner, string name, string commit) => stub!.CodeloadAsync(c, owner, name, commit));
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        stub = new GitHubStub(app, address.Replace("[::]", "127.0.0.1", StringComparison.Ordinal).TrimEnd('/'));
        return stub;
    }

    /// <summary>Adds a repository with one installation and a branch whose head serves <paramref name="archive"/>.</summary>
    public StubRepository AddRepository(string fullName, long id, long installationId, string branch, string commit, byte[] archive)
    {
        Installations.TryAdd(installationId, OwnerLogin);
        var repository = Repositories.GetOrAdd(id, _ => new StubRepository(id, fullName, installationId));
        repository.Branches[branch] = commit;
        repository.Archives[commit] = archive;
        return repository;
    }

    /// <summary>A new commit ID.</summary>
    public static string NewCommit() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(20));

    /// <summary>
    /// A GitHub style archive of <paramref name="files"/>: a <c>pax_global_header</c> naming the commit, then everything
    /// under one top folder <c>owner-name-sha7/</c>.
    /// </summary>
    public static byte[] Archive(string fullName, string commit, params (string Path, string Text)[] files)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: true))
        {
            tar.WriteEntry(new PaxGlobalExtendedAttributesTarEntry(new Dictionary<string, string> { ["comment"] = commit }));
            var top = fullName.Replace('/', '-') + "-" + commit[..7] + "/";
            tar.WriteEntry(new PaxTarEntry(TarEntryType.Directory, top));
            var folders = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (path, text) in files)
            {
                var parts = path.Split('/');
                for (var i = 1; i < parts.Length; i++)
                {
                    var folder = string.Join('/', parts[..i]) + "/";
                    if (folders.Add(folder))
                    {
                        tar.WriteEntry(new PaxTarEntry(TarEntryType.Directory, top + folder));
                    }
                }

                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, top + path) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(text)) });
            }
        }

        return output.ToArray();
    }

    /// <summary>The <c>X-Hub-Signature-256</c> of <paramref name="body"/> under the App's webhook secret.</summary>
    public string Sign(byte[] body) => "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(WebhookSecret), body));

    /// <summary>A signed webhook request for <paramref name="body"/>.</summary>
    public HttpRequestMessage Delivery(string @event, string body, Guid? delivery = null, string? signature = null)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        var request = new HttpRequestMessage(HttpMethod.Post, "/github/webhook") { Content = new ByteArrayContent(bytes) };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        request.Headers.TryAddWithoutValidation("X-GitHub-Event", @event);
        request.Headers.TryAddWithoutValidation("X-GitHub-Delivery", (delivery ?? Guid.NewGuid()).ToString());
        request.Headers.TryAddWithoutValidation("X-Hub-Signature-256", signature ?? Sign(bytes));
        request.Headers.TryAddWithoutValidation("X-GitHub-Hook-Installation-Target-ID", AppId.ToString(CultureInfo.InvariantCulture));
        return request;
    }

    /// <summary>A push body to <paramref name="branch"/> of <paramref name="repository"/>, with one commit touching <paramref name="paths"/>.</summary>
    public static string PushBody(StubRepository repository, string branch, string commit, IEnumerable<string>? paths = null, DateTimeOffset? pushedAt = null,
        bool forced = false)
    {
        var commits = new JsonArray();
        if (paths is not null)
        {
            commits.Add(new JsonObject
            {
                ["id"] = commit,
                ["added"] = new JsonArray([.. paths.Select(p => (JsonNode)p)]),
                ["modified"] = new JsonArray(),
                ["removed"] = new JsonArray(),
            });
        }

        return new JsonObject
        {
            ["ref"] = "refs/heads/" + branch,
            ["before"] = new string('0', 40),
            ["after"] = commit,
            ["created"] = false,
            ["deleted"] = false,
            ["forced"] = forced,
            ["commits"] = commits,
            ["installation"] = new JsonObject { ["id"] = repository.InstallationId },
            ["repository"] = new JsonObject
            {
                ["id"] = repository.Id,
                ["full_name"] = repository.FullName,
                ["pushed_at"] = (pushedAt ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds(),
            },
        }.ToJsonString();
    }

    /// <summary>A <c>pull_request</c> body (spec 0087): <paramref name="action"/> on pull request <paramref name="number"/> from <paramref name="headBranch"/>.</summary>
    public static string PullRequestBody(StubRepository repository, string action, int number, string headBranch, string headCommit, DateTimeOffset? updatedAt = null,
        bool fork = false, bool merged = false) => new JsonObject
        {
            ["action"] = action,
            ["number"] = number,
            ["installation"] = new JsonObject { ["id"] = repository.InstallationId },
            ["repository"] = new JsonObject { ["id"] = repository.Id, ["full_name"] = repository.FullName },
            ["pull_request"] = new JsonObject
            {
                ["number"] = number,
                ["merged"] = merged,
                ["updated_at"] = (updatedAt ?? DateTimeOffset.UtcNow).ToString("O", CultureInfo.InvariantCulture),
                ["head"] = new JsonObject
                {
                    ["ref"] = headBranch,
                    ["sha"] = headCommit,
                    ["repo"] = new JsonObject { ["id"] = fork ? repository.Id + 1_000_000 : repository.Id, ["full_name"] = fork ? "stranger/fork" : repository.FullName },
                },
                ["base"] = new JsonObject
                {
                    ["ref"] = "main",
                    ["repo"] = new JsonObject { ["id"] = repository.Id, ["full_name"] = repository.FullName },
                },
            },
        }.ToJsonString();

    /// <summary>A push body that deletes <paramref name="branch"/> (spec 0087).</summary>
    public static string DeletionBody(StubRepository repository, string branch, DateTimeOffset? pushedAt = null) => new JsonObject
    {
        ["ref"] = "refs/heads/" + branch,
        ["before"] = NewCommit(),
        ["after"] = new string('0', 40),
        ["created"] = false,
        ["deleted"] = true,
        ["forced"] = false,
        ["commits"] = new JsonArray(),
        ["installation"] = new JsonObject { ["id"] = repository.InstallationId },
        ["repository"] = new JsonObject
        {
            ["id"] = repository.Id,
            ["full_name"] = repository.FullName,
            ["pushed_at"] = (pushedAt ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds(),
        },
    }.ToJsonString();

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        _key?.Dispose();
    }

    private IResult ConvertManifest(string code)
    {
        Calls.Enqueue($"POST app-manifests/{code}/conversions none");
        if (code != Code)
        {
            return Results.NotFound(new { message = "Not Found" });
        }

        Code = null;
        _key?.Dispose();
        _key = RSA.Create(KeyBits);
        return Results.Json(new
        {
            id = AppId,
            slug = Slug,
            name = "Orvano test",
            owner = new { login = OwnerLogin, type = OwnerType },
            html_url = $"{BaseUrl}/apps/{Slug}",
            client_id = ClientId,
            client_secret = ClientSecret,
            webhook_secret = WebhookSecret,
            pem = _key.ExportRSAPrivateKeyPem(),
        }, statusCode: 201);
    }

    private IResult ListInstallations(HttpContext context) =>
        WithJwt(context, "GET app/installations", () => Results.Json(PageOf(context, Installations.OrderBy(i => i.Key)).Select(i => new
        {
            id = i.Key,
            account = new { login = i.Value, type = "User" },
            repository_selection = "selected",
            html_url = $"{BaseUrl}/settings/installations/{i.Key}",
            permissions = PullRequestPermission
                ? new Dictionary<string, string> { ["contents"] = "read", ["metadata"] = "read", ["pull_requests"] = "write" }
                : new Dictionary<string, string> { ["contents"] = "read", ["metadata"] = "read" },
            events = PullRequestPermission ? PullRequestEvents : PushOnly,
        }).ToArray()));

    /// <summary>The page <c>per_page</c> and <c>page</c> name, as GitHub cuts it.</summary>
    private static IEnumerable<T> PageOf<T>(HttpContext context, IEnumerable<T> items)
    {
        int Number(string name, int missing) => int.TryParse(context.Request.Query[name], NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : missing;
        var size = Number("per_page", 30);
        return items.Skip((Number("page", 1) - 1) * size).Take(size);
    }

    private async Task<IResult> IssueTokenAsync(HttpContext context, long id)
    {
        if (Refused(context, $"POST app/installations/{id}/access_tokens", jwt: true) is { } refused)
        {
            return refused;
        }

        if (!Installations.ContainsKey(id))
        {
            return Results.NotFound(new { message = "Not Found" });
        }

        var body = await JsonDocument.ParseAsync(context.Request.Body);
        var root = body.RootElement;
        IReadOnlyList<long>? ids = root.TryGetProperty("repository_ids", out var i) ? [.. i.EnumerateArray().Select(e => e.GetInt64())] : null;
        IReadOnlyList<string>? names = root.TryGetProperty("repositories", out var n) ? [.. n.EnumerateArray().Select(e => e.GetString()!)] : null;
        var permissions = root.TryGetProperty("permissions", out var p) ? p.GetRawText() : "";
        var token = "ghs_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(18));
        _tokens[token] = new StubToken(id, ids, names, permissions);
        return Results.Json(new { token, expires_at = DateTimeOffset.UtcNow.AddHours(1) }, statusCode: 201);
    }

    private IResult Revoke(HttpContext context)
    {
        if (TokenOf(context) is not { } token)
        {
            return Results.Unauthorized();
        }

        Calls.Enqueue("DELETE installation/token token");
        token.Revoked = true;
        return Results.NoContent();
    }

    private IResult ListRepositories(HttpContext context)
    {
        if (Refused(context, "GET installation/repositories", jwt: false) is { } refused)
        {
            return refused;
        }

        var token = TokenOf(context)!;
        var repositories = Repositories.Values.Where(r => r.InstallationId == token.InstallationId).OrderBy(r => r.Id).ToArray();
        return Results.Json(new
        {
            total_count = repositories.Length,
            repositories = PageOf(context, repositories).Select(r => new { id = r.Id, full_name = r.FullName, @private = true, default_branch = "main" }).ToArray(),
        });
    }

    private IResult RepositoryInstallation(HttpContext context, string owner, string name) =>
        WithJwt(context, $"GET repos/{owner}/{name}/installation", () => Find(owner, name) is { } repository
            ? Results.Json(new { id = repository.InstallationId })
            : Results.NotFound(new { message = "Not Found" }));

    private IResult Repository(HttpContext context, string owner, string name)
    {
        if (Refused(context, $"GET repos/{owner}/{name}", jwt: false) is { } refused)
        {
            return refused;
        }

        return Find(owner, name) is { } repository && Covers(TokenOf(context)!, repository)
            ? Results.Json(new { id = repository.Id, full_name = repository.FullName })
            : Results.NotFound(new { message = "Not Found" });
    }

    private IResult Head(HttpContext context, string owner, string name, string branch)
    {
        if (Refused(context, $"GET repos/{owner}/{name}/commits/{branch}", jwt: false) is { } refused)
        {
            return refused;
        }

        if (Find(owner, name) is not { } repository || !Covers(TokenOf(context)!, repository))
        {
            return Results.NotFound(new { message = "Not Found" });
        }

        // Like GitHub: "heads/<branch>" names only a branch, a bare name a branch, else a tag of that name.
        var name_ = Uri.UnescapeDataString(branch);
        var found = name_.StartsWith("heads/", StringComparison.Ordinal) && repository.Branches.TryGetValue(name_["heads/".Length..], out var commit)
            || repository.Branches.TryGetValue(name_, out commit) || repository.Tags.TryGetValue(name_, out commit);
        return found
            ? Results.Text(commit!, "application/vnd.github.sha")
            : Results.UnprocessableEntity(new { message = "No commit found for SHA: " + branch });
    }

    private IResult Tarball(HttpContext context, string owner, string name, string commit)
    {
        if (Refused(context, $"GET repos/{owner}/{name}/tarball/{commit}", jwt: false) is { } refused)
        {
            return refused;
        }

        if (Fault == GitHubStubFault.ArchiveDown)
        {
            return Results.StatusCode(502);
        }

        if (Fault == GitHubStubFault.ArchiveGone || Find(owner, name) is not { } repository || !Covers(TokenOf(context)!, repository)
            || !repository.Archives.ContainsKey(commit))
        {
            return Results.NotFound(new { message = "Not Found" });
        }

        var host = Fault == GitHubStubFault.ForeignRedirect ? "http://localhost:1" : BaseUrl;
        return Results.Redirect($"{host}/codeload/{owner}/{name}/legacy.tar.gz/{commit}?token=codeload_{Guid.NewGuid():N}");
    }

    private async Task<IResult> CodeloadAsync(HttpContext context, string owner, string name, string commit)
    {
        if (OnArchive is { } change)
        {
            await change();
        }

        Calls.Enqueue($"GET codeload/{owner}/{name}/{commit} " + (context.Request.Headers.Authorization.Count > 0 ? "auth" : "none"));
        return Find(owner, name) is { } repository && repository.Archives.TryGetValue(commit, out var archive)
            ? Results.Bytes(archive, "application/x-gzip")
            : Results.NotFound();
    }

    private async Task<IResult> CreateCommentAsync(HttpContext context, string owner, string name, int number)
    {
        if (CommentRefused(context, $"POST repos/{owner}/{name}/issues/{number}/comments", owner, name) is { } refused)
        {
            return refused;
        }

        using var body = await JsonDocument.ParseAsync(context.Request.Body);
        if (OnComment is { } change)
        {
            await change();
        }

        var id = Interlocked.Increment(ref _nextComment);
        Comments[id] = new StubComment(id, owner + "/" + name, number, body.RootElement.GetProperty("body").GetString()!);
        return Results.Json(new { id }, statusCode: 201);
    }

    private async Task<IResult> EditCommentAsync(HttpContext context, string owner, string name, long id)
    {
        if (CommentRefused(context, $"PATCH repos/{owner}/{name}/issues/comments/{id}", owner, name) is { } refused)
        {
            return refused;
        }

        if (!Comments.TryGetValue(id, out var comment))
        {
            return Results.NotFound(new { message = "Not Found" });
        }

        using var body = await JsonDocument.ParseAsync(context.Request.Body);
        Comments[id] = comment with { Body = body.RootElement.GetProperty("body").GetString()! };
        return Results.Json(new { id });
    }

    private IResult? CommentRefused(HttpContext context, string call, string owner, string name)
    {
        if (Refused(context, call, jwt: false) is { } refused)
        {
            return refused;
        }

        if (Fault == GitHubStubFault.CommentsForbidden || !TokenOf(context)!.Permissions.Contains("\"pull_requests\":\"write\"", StringComparison.Ordinal))
        {
            return Results.Json(new { message = "Resource not accessible by integration" }, statusCode: 403);
        }

        return Find(owner, name) is { } repository && Covers(TokenOf(context)!, repository) ? null : Results.NotFound(new { message = "Not Found" });
    }

    private StubRepository? Find(string owner, string name) =>
        Repositories.Values.FirstOrDefault(r => string.Equals(r.FullName, owner + "/" + name, StringComparison.OrdinalIgnoreCase));

    private static bool Covers(StubToken token, StubRepository repository) =>
        token.InstallationId == repository.InstallationId
        && (token.RepositoryIds is null || token.RepositoryIds.Contains(repository.Id))
        && (token.RepositoryNames is null || token.RepositoryNames.Contains(repository.FullName.Split('/')[1], StringComparer.OrdinalIgnoreCase));

    internal IResult WithJwt(HttpContext context, string call, Func<IResult> answer) => Refused(context, call, jwt: true) ?? answer();

    private IResult? Refused(HttpContext context, string call, bool jwt)
    {
        Calls.Enqueue($"{call} {(jwt ? "jwt" : "token")}");
        if (Fault == GitHubStubFault.RateLimited)
        {
            context.Response.Headers["x-ratelimit-remaining"] = "0";
            context.Response.Headers["x-ratelimit-reset"] = DateTimeOffset.UtcNow.AddSeconds(30).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            return Results.Json(new { message = "API rate limit exceeded" }, statusCode: 403);
        }

        var ok = jwt ? JwtValid(context) : TokenOf(context) is { Revoked: false };
        return ok ? null : Results.Json(new { message = "Bad credentials" }, statusCode: 401);
    }

    private StubToken? TokenOf(HttpContext context)
    {
        var header = context.Request.Headers.Authorization.ToString();
        return header.StartsWith("Bearer ghs_", StringComparison.Ordinal) && _tokens.TryGetValue(header["Bearer ".Length..], out var token) ? token : null;
    }

    private bool JwtValid(HttpContext context)
    {
        var header = context.Request.Headers.Authorization.ToString();
        if (_key is null || !header.StartsWith("Bearer ey", StringComparison.Ordinal))
        {
            return false;
        }

        var parts = header["Bearer ".Length..].Split('.');
        if (parts.Length != 3)
        {
            return false;
        }

        var signed = Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]);
        if (!_key.VerifyData(signed, WebEncoders.Base64UrlDecode(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
        {
            return false;
        }

        using var payload = JsonDocument.Parse(WebEncoders.Base64UrlDecode(parts[1]));
        var root = payload.RootElement;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var issuer = root.GetProperty("iss");
        var iss = issuer.ValueKind == JsonValueKind.Number ? issuer.GetInt64().ToString(CultureInfo.InvariantCulture) : issuer.GetString();
        return (iss == ClientId || iss == AppId.ToString(CultureInfo.InvariantCulture)) && root.GetProperty("exp").GetInt64() > now && root.GetProperty("exp").GetInt64() - now <= 600
            && root.GetProperty("iat").GetInt64() <= now;
    }
}
