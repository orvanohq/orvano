using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Orvano.IntegrationTests.AuthTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>What a contract case runs against: a host on its own fresh database, with the setup token pinned.</summary>
/// <param name="Factory">The host.</param>
/// <param name="Client">A checking client that keeps no cookies.</param>
/// <param name="Oidc">The OIDC stub both providers point at (spec 0022), when the host was started with it.</param>
/// <param name="GitHub">The GitHub stub (spec 0066), when the host was started with it.</param>
public sealed record ContractCaseContext(OrvanoAppFactory Factory, HttpClient Client, OidcStub.OidcStub? Oidc = null, GitHubStub? GitHub = null)
{
    /// <summary>The GitHub stub, which the GitHub cases need.</summary>
    public GitHubStub GitHubStub => GitHub ?? throw new InvalidOperationException("Start the host with the GitHub stub for the GitHub cases.");

    /// <summary>The stub, which the OAuth cases need.</summary>
    public OidcStub.OidcStub Stub => Oidc ?? throw new InvalidOperationException("Start the host with the OIDC stub for the OAuth cases.");

    /// <summary>Claims the instance through the checking client and returns the session.</summary>
    public Task<TestSession> ClaimAsync(CancellationToken cancellationToken) => Factory.ClaimAsync(cancellationToken);

    private TestSession? _admin;

    /// <summary>
    /// Claims the instance and runs the setup pipeline, so the session's account is the admin member. A case may ask more
    /// than once: the first call claims, later ones answer the same session.
    /// </summary>
    public async Task<TestSession> AdminAsync(CancellationToken cancellationToken) => _admin ??= await Factory.ClaimAsAdminAsync(cancellationToken);

    /// <summary>Invites and accepts a second person with <paramref name="role"/>, runs the member pipeline, and answers their member ID.</summary>
    public Task<string> SecondMemberAsync(TestSession admin, string role, CancellationToken cancellationToken) => Factory.SecondMemberAsync(admin, role, cancellationToken);
}

/// <summary>
/// One happy path call per operation of the committed contract (spec 0007, AC-14). A new endpoint adds its case here;
/// <c>ContractCaseTests</c> fails for an operation with no case and for a case whose operation is gone.
/// </summary>
public static class ContractCases
{
    /// <summary>The cases by operation ID. Each makes one real call through a checking client.</summary>
    public static IReadOnlyDictionary<string, Func<ContractCaseContext, CancellationToken, Task<HttpResponseMessage>>> All { get; } =
        new Dictionary<string, Func<ContractCaseContext, CancellationToken, Task<HttpResponseMessage>>>(StringComparer.Ordinal)
        {
            ["contract.get_errors"] = (c, ct) => c.Client.GetAsync("/v1/contract/errors", ct),
            ["contract.get_events"] = (c, ct) => c.Client.GetAsync("/v1/contract/events", ct),
            ["contract.get_openapi"] = (c, ct) => c.Client.GetAsync("/v1/contract/openapi", ct),

            // Spec 0010: the setup and console session endpoints.
            ["setup.get_status"] = (c, ct) => c.Client.GetAsync("/v1/setup", ct),
            ["setup.claim"] = async (c, ct) =>
            {
                await c.Factory.WaitForSetupAsync();
                return await c.Client.PostAsJsonAsync("/v1/setup/claim", ClaimBody(), ct);
            },
            ["account.create_session"] = async (c, ct) =>
            {
                await c.ClaimAsync(ct);
                return await c.Client.PostAsJsonAsync("/v1/account/sessions", new { email = Email, password = Password }, ct);
            },
            ["account.get_session"] = async (c, ct) => await c.Client.SendAsync(Request(HttpMethod.Get, "/v1/account/session", await c.ClaimAsync(ct)), ct),
            ["account.delete_session"] = async (c, ct) => await c.Client.SendAsync(Request(HttpMethod.Delete, "/v1/account/session", await c.ClaimAsync(ct)), ct),
            ["account.delete_sessions"] = async (c, ct) => await c.Client.SendAsync(Request(HttpMethod.Delete, "/v1/account/sessions", await c.ClaimAsync(ct)), ct),
            ["account.update"] = async (c, ct) => await c.Client.SendAsync(Request(HttpMethod.Patch, "/v1/account", await c.ClaimAsync(ct), new { name = "Grace Admin" }), ct),

            // Spec 0091: the setup check, live (the test host's fakes answer the domain, executor and DNS).
            ["setup.get_checks"] = async (c, ct) => await c.Client.SendAsync(Request(HttpMethod.Get, "/v1/setup/checks", await c.AdminAsync(ct)), ct),
            ["update.get_status"] = async (c, ct) => await c.Client.SendAsync(Request(HttpMethod.Get, "/v1/updates/status", await c.AdminAsync(ct)), ct),

            // Spec 0092: the instance backups. List and get read a real backup the runner made.
            ["backup.get_status"] = async (c, ct) => await c.Client.SendAsync(Request(HttpMethod.Get, "/v1/backups/status", await c.AdminAsync(ct)), ct),
            ["backup.list"] = async (c, ct) =>
            {
                var admin = await c.AdminAsync(ct);
                await BackupCaseAsync(c, ct);
                return await c.Client.SendAsync(Request(HttpMethod.Get, "/v1/backups?limit=10", admin), ct);
            },
            ["backup.get"] = async (c, ct) =>
            {
                var admin = await c.AdminAsync(ct);
                var id = await BackupCaseAsync(c, ct);
                return await c.Client.SendAsync(Request(HttpMethod.Get, $"/v1/backups/{id}", admin), ct);
            },
            ["backup.create"] = async (c, ct) => await c.Client.SendAsync(Request(HttpMethod.Post, "/v1/backups", await c.AdminAsync(ct)), ct),

            // Spec 0092: one project's backups and the rows restore. The restore stays queued: test hosts run no jobs.
            ["db_backup.list"] = async (c, ct) =>
            {
                var (admin, project, _) = await ProjectBackupCaseAsync(c, ct);
                return await c.Client.SendAsync(ProjectTestSupport.InProject(HttpMethod.Get, "/v1/db/backups?limit=10", admin, project), ct);
            },
            ["db_backup.get"] = async (c, ct) =>
            {
                var (admin, project, id) = await ProjectBackupCaseAsync(c, ct);
                return await c.Client.SendAsync(ProjectTestSupport.InProject(HttpMethod.Get, $"/v1/db/backups/{id}", admin, project), ct);
            },
            ["db_backup.create"] = async (c, ct) =>
            {
                var admin = await c.AdminAsync(ct);
                var project = await c.Client.CreateProjectIdAsync(admin, "Backed", ct);
                return await c.Client.SendAsync(ProjectTestSupport.InProject(HttpMethod.Post, "/v1/db/backups", admin, project), ct);
            },
            ["db_backup.restore"] = async (c, ct) =>
            {
                var (admin, project, id) = await ProjectBackupCaseAsync(c, ct);
                return await c.Client.SendAsync(ProjectTestSupport.InProject(HttpMethod.Post, $"/v1/db/backups/{id}/restore", admin, project), ct);
            },
            ["db_restore.get"] = async (c, ct) =>
            {
                var (admin, project, id) = await ProjectBackupCaseAsync(c, ct);
                using var restore = await c.Client.SendAsync(ProjectTestSupport.InProject(HttpMethod.Post, $"/v1/db/backups/{id}/restore", admin, project), ct);
                var body = await JsonAsync(restore, HttpStatusCode.Created, ct);
                return await c.Client.SendAsync(ProjectTestSupport.InProject(HttpMethod.Get, $"/v1/db/restores/{body.GetProperty("id").GetString()}", admin, project), ct);
            },

            // Spec 0031: the CLI's device code sign in.
            ["cli_login.start"] = (c, ct) => c.Client.SendAsync(CliTestSupport.StartCliLogin(), ct),
            ["cli_login.get"] = async (c, ct) =>
            {
                var admin = await c.AdminAsync(ct);
                var started = await c.Client.StartCliLoginAsync(ct);
                return await c.Client.SendAsync(CliTestSupport.LookUp(admin, started.UserCode), ct);
            },
            ["cli_login.approve"] = async (c, ct) =>
            {
                var admin = await c.AdminAsync(ct);
                var started = await c.Client.StartCliLoginAsync(ct);
                return await c.Client.SendAsync(CliTestSupport.Decide(admin, started.UserCode), ct);
            },
            ["cli_login.deny"] = async (c, ct) =>
            {
                var admin = await c.AdminAsync(ct);
                var started = await c.Client.StartCliLoginAsync(ct);
                return await c.Client.SendAsync(CliTestSupport.Decide(admin, started.UserCode, "deny"), ct);
            },
            ["cli_login.exchange"] = async (c, ct) =>
            {
                var admin = await c.AdminAsync(ct);
                var started = await c.Client.StartCliLoginAsync(ct);
                using (var approved = await c.Client.SendAsync(CliTestSupport.Decide(admin, started.UserCode), ct))
                {
                    approved.EnsureSuccessStatusCode();
                }

                return await c.Client.SendAsync(CliTestSupport.Exchange(started.DeviceCode), ct);
            },

            // Spec 0011.
            ["member.list"] = async (c, ct) => await c.Client.SendAsync(Request(HttpMethod.Get, "/v1/members", await c.AdminAsync(ct)), ct),
            ["member.update"] = async (c, ct) =>
            {
                var admin = await c.AdminAsync(ct);
                var other = await c.SecondMemberAsync(admin, "developer", ct);
                return await c.Client.SendAsync(Request(HttpMethod.Patch, $"/v1/members/{other}", admin, new { role = "viewer" }), ct);
            },
            ["member.remove"] = async (c, ct) =>
            {
                var admin = await c.AdminAsync(ct);
                var other = await c.SecondMemberAsync(admin, "viewer", ct);
                return await c.Client.SendAsync(Request(HttpMethod.Delete, $"/v1/members/{other}", admin), ct);
            },
            ["invitation.create"] = async (c, ct) => await c.Client.SendAsync(Request(HttpMethod.Post, "/v1/invitations", await c.AdminAsync(ct), new { email = "grace@orvano.example.com", role = "developer" }), ct),
            ["invitation.list"] = async (c, ct) =>
            {
                var admin = await c.AdminAsync(ct);
                await c.Client.InviteAsync(admin, "grace@orvano.example.com", "viewer", ct);
                return await c.Client.SendAsync(Request(HttpMethod.Get, "/v1/invitations", admin), ct);
            },
            ["invitation.get"] = async (c, ct) =>
            {
                var admin = await c.AdminAsync(ct);
                var invitation = await c.Client.InviteAsync(admin, "grace@orvano.example.com", "viewer", ct);
                return await c.Client.SendAsync(Request(HttpMethod.Get, $"/v1/invitations/{invitation.Id}", admin), ct);
            },
            ["invitation.revoke"] = async (c, ct) =>
            {
                var admin = await c.AdminAsync(ct);
                var invitation = await c.Client.InviteAsync(admin, "grace@orvano.example.com", "viewer", ct);
                return await c.Client.SendAsync(Request(HttpMethod.Delete, $"/v1/invitations/{invitation.Id}", admin), ct);
            },
            ["invitation.preview"] = async (c, ct) =>
            {
                var invitation = await c.Client.InviteAsync(await c.AdminAsync(ct), "grace@orvano.example.com", "admin", ct);
                return await c.Client.SendAsync(Preview(invitation.Token), ct);
            },
            // Spec 0012.
            ["project.create"] = async (c, ct) => await c.Client.SendAsync(Request(HttpMethod.Post, "/v1/projects", await c.AdminAsync(ct), new { name = "Store" }), ct),
            ["project.list"] = async (c, ct) =>
            {
                var admin = await c.AdminAsync(ct);
                await c.Client.CreateProjectIdAsync(admin, "Store", ct);
                return await c.Client.SendAsync(Request(HttpMethod.Get, "/v1/projects", admin), ct);
            },
            ["project.get"] = async (c, ct) =>
            {
                var admin = await c.AdminAsync(ct);
                var project = await c.Client.CreateProjectIdAsync(admin, "Store", ct);
                return await c.Client.SendAsync(Request(HttpMethod.Get, $"/v1/projects/{project}", admin), ct);
            },
            // Spec 0084: the project overview's usage reads.
            ["project_usage.get"] = async (c, ct) =>
            {
                var admin = await c.AdminAsync(ct);
                var project = await c.Client.CreateProjectIdAsync(admin, "Store", ct);
                return await c.Client.SendAsync(ProjectTestSupport.InProject(HttpMethod.Get, "/v1/usage?window=7d", admin, project), ct);
            },
            ["project_usage.list"] = async (c, ct) =>
            {
                var admin = await c.AdminAsync(ct);
                var project = await c.Client.CreateProjectIdAsync(admin, "Store", ct);
                return await c.Client.SendAsync(Request(HttpMethod.Get, $"/v1/usage/projects?project_ids={project}", admin), ct);
            },
            ["project.update"] = async (c, ct) =>
            {
                var admin = await c.AdminAsync(ct);
                var project = await c.Client.CreateProjectIdAsync(admin, "Store", ct);
                return await c.Client.SendAsync(Request(HttpMethod.Patch, $"/v1/projects/{project}", admin, new { name = "Shop" }), ct);
            },
            ["project.delete"] = async (c, ct) =>
            {
                var admin = await c.AdminAsync(ct);
                var project = await c.Client.CreateProjectIdAsync(admin, "Store", ct);
                return await c.Client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{project}", admin), ct);
            },
            ["platform.create"] = async (c, ct) =>
            {
                var admin = await c.AdminAsync(ct);
                var project = await c.Client.CreateProjectIdAsync(admin, "Store", ct);
                return await c.Client.SendAsync(ProjectTestSupport.InProject(HttpMethod.Post, "/v1/platforms", admin, project, new { type = "web", name = "Web", identifier = "https://app.example.com" }), ct);
            },
            ["platform.list"] = async (c, ct) =>
            {
                var admin = await c.AdminAsync(ct);
                var project = await c.Client.CreateProjectIdAsync(admin, "Store", ct);
                await c.Client.CreatePlatformAsync(admin, project, "web", "https://app.example.com", ct);
                return await c.Client.SendAsync(ProjectTestSupport.InProject(HttpMethod.Get, "/v1/platforms", admin, project), ct);
            },
            ["platform.get"] = async (c, ct) => await PlatformCaseAsync(c, HttpMethod.Get, null, ct),
            ["platform.update"] = async (c, ct) => await PlatformCaseAsync(c, HttpMethod.Patch, new { name = "Shop" }, ct),
            ["platform.delete"] = async (c, ct) => await PlatformCaseAsync(c, HttpMethod.Delete, null, ct),
            ["api_key.create"] = async (c, ct) =>
            {
                var admin = await c.AdminAsync(ct);
                var project = await c.Client.CreateProjectIdAsync(admin, "Store", ct);
                return await c.Client.SendAsync(ProjectTestSupport.InProject(HttpMethod.Post, "/v1/api_keys", admin, project, new { name = "Backend", scopes = new[] { "database.read" }, expires_at = DateTimeOffset.UtcNow.AddDays(90) }), ct);
            },
            ["api_key.list"] = async (c, ct) => await ApiKeyCaseAsync(c, HttpMethod.Get, "", null, ct),
            ["api_key.get"] = async (c, ct) => await ApiKeyCaseAsync(c, HttpMethod.Get, "/{id}", null, ct),
            ["api_key.update"] = async (c, ct) => await ApiKeyCaseAsync(c, HttpMethod.Patch, "/{id}", new { name = "Worker" }, ct),
            ["api_key.revoke"] = async (c, ct) => await ApiKeyCaseAsync(c, HttpMethod.Delete, "/{id}", null, ct),
            ["api_key.roll"] = async (c, ct) => await ApiKeyCaseAsync(c, HttpMethod.Post, "/{id}/roll", new { grace_period_seconds = 3600 }, ct),
            ["api_key.get_current"] = async (c, ct) =>
            {
                var admin = await c.AdminAsync(ct);
                var project = await c.Client.CreateProjectIdAsync(admin, "Store", ct);
                var (_, secret) = await c.Client.CreateKeyAsync(admin, project, ct);
                return await c.Client.SendAsync(KeyTestSupport.WithKey(HttpMethod.Get, "/v1/api_key", secret), ct);
            },
            // Spec 0033: agent tokens, managed by people and read by the agent itself.
            ["agent_token.create"] = async (c, ct) =>
            {
                var admin = await c.AdminAsync(ct);
                var project = await c.Client.CreateProjectIdAsync(admin, "Store", ct);
                return await c.Client.SendAsync(ProjectTestSupport.InProject(HttpMethod.Post, "/v1/agent_tokens", admin, project,
                    new { name = "Claude Code", scopes = new[] { "database.read" }, expires_in_seconds = 3600, dry_run_only = true }), ct);
            },
            ["agent_token.list"] = async (c, ct) => await AgentTokenCaseAsync(c, (admin, project, _, _) => ProjectTestSupport.InProject(HttpMethod.Get, "/v1/agent_tokens", admin, project), ct),
            ["agent_token.get"] = async (c, ct) => await AgentTokenCaseAsync(c, (admin, project, id, _) => ProjectTestSupport.InProject(HttpMethod.Get, $"/v1/agent_tokens/{id}", admin, project), ct),
            ["agent_token.revoke"] = async (c, ct) => await AgentTokenCaseAsync(c, (admin, project, id, _) => ProjectTestSupport.InProject(HttpMethod.Delete, $"/v1/agent_tokens/{id}", admin, project), ct),
            ["agent_token.get_current"] = async (c, ct) => await AgentTokenCaseAsync(c, (_, _, _, token) => AgentTestSupport.AsAgent(HttpMethod.Get, "/v1/agent_token", token), ct),
            ["agent_token.revoke_current"] = async (c, ct) => await AgentTokenCaseAsync(c, (_, _, _, token) => AgentTestSupport.AsAgent(HttpMethod.Delete, "/v1/agent_token", token), ct),
            ["agent_token.list_audit_events"] = async (c, ct) => await AgentTokenCaseAsync(c, (_, _, _, token) => AgentTestSupport.AsAgent(HttpMethod.Get, "/v1/agent_token/audit_events", token), ct),
            ["approval.list"] = async (c, ct) => await ApprovalCaseAsync(c, (admin, project, _) => ProjectTestSupport.InProject(HttpMethod.Get, "/v1/approvals?status=all", admin, project), ct),
            // Spec 0080: the agent rows of a project, here the agent's own migration and its approval request.
            ["agent_activity.list"] = async (c, ct) => await ApprovalCaseAsync(c, (admin, project, _) => ProjectTestSupport.InProject(HttpMethod.Get, "/v1/agent_activity?limit=2", admin, project), ct),
            ["mcp_setup.get"] = async (c, ct) => await c.Client.SendAsync(Request(HttpMethod.Get, "/v1/mcp_setup", await c.AdminAsync(ct)), ct),
            ["approval.count_pending"] = async (c, ct) => await ApprovalCaseAsync(c, (admin, project, _) => ProjectTestSupport.InProject(HttpMethod.Get, "/v1/approvals/count", admin, project), ct),
            ["approval.get"] = async (c, ct) => await ApprovalCaseAsync(c, (admin, project, id) => ProjectTestSupport.InProject(HttpMethod.Get, $"/v1/approvals/{id}", admin, project), ct),
            ["approval.approve"] = async (c, ct) => await ApprovalCaseAsync(c, (admin, project, id) =>
                ProjectTestSupport.InProject(HttpMethod.Post, $"/v1/approvals/{id}/approve", admin, project, new { note = "Fine." }), ct),
            ["approval.reject"] = async (c, ct) => await ApprovalCaseAsync(c, (admin, project, id) =>
                ProjectTestSupport.InProject(HttpMethod.Post, $"/v1/approvals/{id}/reject", admin, project, new { note = "Not now." }), ct),
            // Spec 0063: the consent screen's three calls, with the browser's request cookie.
            ["agent_authorization.get"] = async (c, ct) =>
            {
                var admin = await c.AdminAsync(ct);
                var (_, handle) = await c.Client.PendingAsync(ct);
                return await c.Client.SendAsync(AgentOAuthTestSupport.Consent(HttpMethod.Get, "/v1/agent_authorization", admin, handle), ct);
            },
            ["agent_authorization.approve"] = async (c, ct) =>
            {
                var admin = await c.AdminAsync(ct);
                var project = await c.Client.CreateProjectIdAsync(admin, "Store", ct);
                var (_, handle) = await c.Client.PendingAsync(ct);
                return await c.Client.SendAsync(AgentOAuthTestSupport.Consent(HttpMethod.Post, "/v1/agent_authorization/approve", admin, handle, project,
                    AgentOAuthTestSupport.Tagged(c.Factory, handle, new { name = "Claude Code", scopes = new[] { "database.read" }, expires_in_seconds = 3600, dry_run_only = false })), ct);
            },
            ["agent_authorization.deny"] = async (c, ct) =>
            {
                var admin = await c.AdminAsync(ct);
                var (_, handle) = await c.Client.PendingAsync(ct);
                return await c.Client.SendAsync(AgentOAuthTestSupport.Consent(HttpMethod.Post, "/v1/agent_authorization/deny", admin, handle), ct);
            },
            // Spec 0016: users, end user sessions and signing keys.
            ["user.create"] = async (c, ct) =>
            {
                var (project, key) = await c.Client.ProjectWithKeyAsync(await c.AdminAsync(ct), ct);
                return await c.Client.SendAsync(KeyTestSupport.WithKey(HttpMethod.Post, "/v1/users", key, project, new { email = "ada@example.com" }), ct);
            },
            ["user.get"] = async (c, ct) =>
            {
                var (project, key, user) = await SignedInCaseAsync(c, ct);
                return await c.Client.SendAsync(KeyTestSupport.WithKey(HttpMethod.Get, $"/v1/users/{user.UserId}", key, project), ct);
            },
            ["user.create_session"] = async (c, ct) =>
            {
                var (project, key) = await c.Client.ProjectWithKeyAsync(await c.AdminAsync(ct), ct);
                var user = await c.Client.CreateUserIdAsync(key, project, ct);
                return await c.Client.SendAsync(KeyTestSupport.WithKey(HttpMethod.Post, $"/v1/users/{user}/sessions", key, project, new { ip = "203.0.113.7", user_agent = "Probe/1.0" }), ct);
            },
            ["user.end_sessions"] = async (c, ct) =>
            {
                var (project, key, user) = await SignedInCaseAsync(c, ct);
                return await c.Client.SendAsync(KeyTestSupport.WithKey(HttpMethod.Delete, $"/v1/users/{user.UserId}/sessions", key, project), ct);
            },
            ["auth.get_session"] = async (c, ct) =>
            {
                var (project, _, user) = await SignedInCaseAsync(c, ct);
                return await c.Client.SendAsync(UserTestSupport.WithUser(HttpMethod.Get, "/v1/auth/session", user.AccessToken, project), ct);
            },
            ["auth.end_session"] = async (c, ct) =>
            {
                var (project, _, user) = await SignedInCaseAsync(c, ct);
                return await c.Client.SendAsync(UserTestSupport.WithUser(HttpMethod.Delete, "/v1/auth/session", user.AccessToken, project), ct);
            },
            ["auth.end_sessions"] = async (c, ct) =>
            {
                var (project, _, user) = await SignedInCaseAsync(c, ct);
                return await c.Client.SendAsync(UserTestSupport.WithUser(HttpMethod.Delete, "/v1/auth/sessions", user.AccessToken, project), ct);
            },
            ["auth.refresh_session"] = async (c, ct) =>
            {
                var (project, _, user) = await SignedInCaseAsync(c, ct);
                return await c.Client.SendAsync(UserTestSupport.Refresh(project, user.RefreshToken), ct);
            },
            ["auth.get_jwks"] = async (c, ct) =>
            {
                var (project, _, _) = await SignedInCaseAsync(c, ct);
                return await c.Client.GetAsync($"/v1/auth/projects/{project}/jwks", ct);
            },
            // Spec 0018: email and password.
            ["auth.sign_up_with_password"] = async (c, ct) =>
            {
                var (project, _) = await c.Client.ProjectWithKeyAsync(await c.AdminAsync(ct), ct);
                return await c.Client.SendAsync(UserTestSupport.Anonymous(HttpMethod.Post, "/v1/auth/password/sign_up", project,
                    new { email = "ada@example.com", password = UserTestSupport.UserPassword }), ct);
            },
            ["auth.sign_in_with_password"] = async (c, ct) =>
            {
                var (project, _) = await c.Client.ProjectWithKeyAsync(await c.AdminAsync(ct), ct);
                await c.Client.SignUpAsync(project, "ada@example.com", ct);
                return await c.Client.SendAsync(UserTestSupport.Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", project,
                    new { email = "ada@example.com", password = UserTestSupport.UserPassword }), ct);
            },
            ["auth.change_password"] = async (c, ct) =>
            {
                var (project, _) = await c.Client.ProjectWithKeyAsync(await c.AdminAsync(ct), ct);
                var user = UserTestSupport.UserOf(await c.Client.SignUpAsync(project, "ada@example.com", ct));
                return await c.Client.SendAsync(UserTestSupport.WithUser(HttpMethod.Post, "/v1/auth/password/change", user.AccessToken, project,
                    new { current_password = UserTestSupport.UserPassword, new_password = "quiet harbor compass 17" }), ct);
            },
            ["auth.send_password_reset"] = async (c, ct) =>
            {
                var project = await LinkCaseAsync(c, ct);
                await c.Client.SignUpAsync(project, "ada@example.com", ct);
                return await c.Client.SendAsync(UserTestSupport.Anonymous(HttpMethod.Post, "/v1/auth/password/recovery", project,
                    new { email = "ada@example.com", redirect_url = EmailLinkTestSupport.AppUrl }), ct);
            },
            ["auth.reset_password"] = async (c, ct) =>
            {
                var project = await LinkCaseAsync(c, ct);
                await c.Client.SignUpAsync(project, "ada@example.com", ct);
                using (var recovered = await c.Client.SendAsync(UserTestSupport.Anonymous(HttpMethod.Post, "/v1/auth/password/recovery", project,
                    new { email = "ada@example.com", redirect_url = EmailLinkTestSupport.AppUrl }), ct))
                {
                    recovered.EnsureSuccessStatusCode();
                }

                var token = await KnownLinkTokenAsync(c, project, "password_reset", ct);
                return await c.Client.SendAsync(UserTestSupport.Anonymous(HttpMethod.Post, "/v1/auth/password/reset", project,
                    new { token, password = "quiet harbor compass 17" }), ct);
            },
            ["auth.send_email_verification"] = async (c, ct) =>
            {
                var project = await LinkCaseAsync(c, ct);
                var user = UserTestSupport.UserOf(await c.Client.SignUpAsync(project, "ada@example.com", ct));
                return await c.Client.SendAsync(UserTestSupport.WithUser(HttpMethod.Post, "/v1/auth/email/verification", user.AccessToken, project,
                    new { redirect_url = EmailLinkTestSupport.AppUrl }), ct);
            },
            ["auth.verify_email"] = async (c, ct) =>
            {
                var project = await LinkCaseAsync(c, ct);
                using (var signedUp = await c.Client.SendAsync(UserTestSupport.Anonymous(HttpMethod.Post, "/v1/auth/password/sign_up", project,
                    new { email = "ada@example.com", password = UserTestSupport.UserPassword, redirect_url = EmailLinkTestSupport.AppUrl }), ct))
                {
                    signedUp.EnsureSuccessStatusCode();
                }

                var token = await KnownLinkTokenAsync(c, project, "verification", ct);
                return await c.Client.SendAsync(UserTestSupport.Anonymous(HttpMethod.Post, "/v1/auth/email/verify", project, new { token }), ct);
            },
            // Spec 0021: magic links and passcodes. Only hashes are stored, so the sign ins give the stored token a known text.
            ["auth.send_magic_link"] = async (c, ct) => await c.Client.SendAsync(UserTestSupport.SendMagicLink(await LinkCaseAsync(c, ct), "ada@example.com"), ct),
            ["auth.sign_in_with_magic_link"] = async (c, ct) =>
            {
                var project = await LinkCaseAsync(c, ct);
                using (var sent = await c.Client.SendAsync(UserTestSupport.SendMagicLink(project, "ada@example.com"), ct))
                {
                    sent.EnsureSuccessStatusCode();
                }

                var token = "ore_" + new string('7', 48);
                await KnownSignInTokenAsync(c, project, "magic_link", UserTestSupport.Sha256(token), ct);
                return await c.Client.SendAsync(UserTestSupport.MagicLinkSignIn(project, token), ct);
            },
            ["auth.send_passcode"] = async (c, ct) => await c.Client.SendAsync(UserTestSupport.SendPasscode(await LinkCaseAsync(c, ct), "ada@example.com"), ct),
            ["auth.sign_in_with_passcode"] = async (c, ct) =>
            {
                var project = await LinkCaseAsync(c, ct);
                using (var sent = await c.Client.SendAsync(UserTestSupport.SendPasscode(project, "ada@example.com"), ct))
                {
                    sent.EnsureSuccessStatusCode();
                }

                var data = new List<byte>(Wire.Ids.ProjectId.Parse(project, null).Value.ToByteArray(bigEndian: true));
                data.AddRange(System.Text.Encoding.UTF8.GetBytes("ada@example.com"));
                data.Add(0);
                data.AddRange(System.Text.Encoding.ASCII.GetBytes("424242"));
                var hash = c.Factory.Services.GetRequiredService<Orvano.Infrastructure.Secrets.IKeyedHash>().Compute("auth.passcode", data.ToArray());
                await KnownSignInTokenAsync(c, project, "passcode", hash, ct);
                return await c.Client.SendAsync(UserTestSupport.PasscodeSignIn(project, "ada@example.com", "424242"), ct);
            },
            ["signing_key.list"] = async (c, ct) => await SigningKeyCaseAsync(c, HttpMethod.Get, "", null, ct),
            ["signing_key.rotate"] = async (c, ct) => await SigningKeyCaseAsync(c, HttpMethod.Post, "", new { revoke_previous = false }, ct),
            ["signing_key.get"] = async (c, ct) => await SigningKeyCaseAsync(c, HttpMethod.Get, "/{id}", null, ct),
            ["signing_key.revoke"] = async (c, ct) => await SigningKeyCaseAsync(c, HttpMethod.Delete, "/{retiring}", null, ct),
            ["invitation.accept"] = async (c, ct) =>
            {
                var invitation = await c.Client.InviteAsync(await c.AdminAsync(ct), "grace@orvano.example.com", "developer", ct);
                return await c.Client.SendAsync(Accept(invitation.Token), ct);
            },

            // Spec 0014: the claim and the organization setup already wrote audit events.
            ["audit_events.list"] = async (c, ct) => await c.Client.SendAsync(Request(HttpMethod.Get, "/v1/audit_events?limit=2&action=instance.*", await c.AdminAsync(ct)), ct),
            ["audit_events.get"] = async (c, ct) =>
            {
                var admin = await c.AdminAsync(ct);
                using var list = await c.Client.SendAsync(Request(HttpMethod.Get, "/v1/audit_events?limit=1", admin), ct);
                var page = await list.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(ct);
                var id = page.GetProperty("data")[0].GetProperty("id").GetString();
                return await c.Client.SendAsync(Request(HttpMethod.Get, $"/v1/audit_events/{id}", admin), ct);
            },

            // Spec 0017. The test send runs as a dry run, so no SMTP server is needed.
            ["smtp_settings.get"] = async (c, ct) => await SmtpCaseAsync(c, HttpMethod.Get, "", null, ct),
            ["smtp_settings.update"] = async (c, ct) => await SmtpCaseAsync(c, HttpMethod.Patch, "", new { from_name = "Acme Mail" }, ct),
            ["smtp_settings.delete"] = async (c, ct) => await SmtpCaseAsync(c, HttpMethod.Delete, "", null, ct),
            ["smtp_settings.test"] = async (c, ct) => await SmtpCaseAsync(c, HttpMethod.Post, "/test", new { to = "grace@orvano.example.com" }, ct, dryRun: true),
            ["auth_template.list"] = async (c, ct) => await TemplateCaseAsync(c, HttpMethod.Get, "", null, ct),
            // Spec 0022: Google and Apple sign in, through the OIDC stub.
            ["oauth_provider.list"] = async (c, ct) => await OAuthProviderCaseAsync(c, HttpMethod.Get, "", null, saved: false, ct),
            ["oauth_provider.get"] = async (c, ct) => await OAuthProviderCaseAsync(c, HttpMethod.Get, "/google", null, saved: true, ct),
            ["oauth_provider.update"] = async (c, ct) => await OAuthProviderCaseAsync(c, HttpMethod.Patch, "/google", new { client_id = "client.apps.example.com", client_secret = "google-secret" }, saved: false, ct),
            ["oauth_provider.delete"] = async (c, ct) => await OAuthProviderCaseAsync(c, HttpMethod.Delete, "/google", null, saved: true, ct),
            ["security_settings.get"] = async (c, ct) => await SecuritySettingsCaseAsync(c, HttpMethod.Get, null, ct),
            ["security_settings.update"] = async (c, ct) => await SecuritySettingsCaseAsync(c, HttpMethod.Patch,
                new { limits = new { sign_in_per_ip = new { max = 60, window_seconds = 300 }, email_per_ip = (object?)null }, sign_in_lock = new { max_failures = 10, window_seconds = 900 }, password_min_length = 12, breached_password_check = false }, ct),
            // Spec 0027: user management, on the server key twins and the console twins, and the sign in switches.
            ["user.list"] = async (c, ct) =>
            {
                var (project, key, _) = await SignedInCaseAsync(c, ct);
                return await c.Client.SendAsync(KeyTestSupport.WithKey(HttpMethod.Get, "/v1/users?search=example&limit=10", key, project), ct);
            },
            ["user.update"] = async (c, ct) =>
            {
                var (project, key, user) = await SignedInCaseAsync(c, ct);
                return await c.Client.SendAsync(KeyTestSupport.WithKey(HttpMethod.Patch, $"/v1/users/{user.UserId}", key, project, new { labels = new[] { "pro" }, blocked = true }), ct);
            },
            ["user.delete"] = async (c, ct) =>
            {
                var (project, key, user) = await SignedInCaseAsync(c, ct);
                return await c.Client.SendAsync(KeyTestSupport.WithKey(HttpMethod.Delete, $"/v1/users/{user.UserId}", key, project), ct);
            },
            ["user.list_sessions"] = async (c, ct) =>
            {
                var (project, key, user) = await SignedInCaseAsync(c, ct);
                return await c.Client.SendAsync(KeyTestSupport.WithKey(HttpMethod.Get, $"/v1/users/{user.UserId}/sessions", key, project), ct);
            },
            ["user.end_session"] = async (c, ct) =>
            {
                var (project, key, user) = await SignedInCaseAsync(c, ct);
                return await c.Client.SendAsync(KeyTestSupport.WithKey(HttpMethod.Delete, $"/v1/users/{user.UserId}/sessions/{user.SessionId}", key, project), ct);
            },
            ["user.delete_identity"] = async (c, ct) =>
            {
                var (project, key, user, identity) = await IdentityCaseAsync(c, ct);
                return await c.Client.SendAsync(KeyTestSupport.WithKey(HttpMethod.Delete, $"/v1/users/{user}/identities/{identity}", key, project), ct);
            },
            ["auth_user.list"] = async (c, ct) => await AuthUserCaseAsync(c, HttpMethod.Get, _ => "?blocked=false&limit=5", null, ct),
            ["auth_user.get"] = async (c, ct) => await AuthUserCaseAsync(c, HttpMethod.Get, u => $"/{u.UserId}", null, ct),
            ["auth_user.update"] = async (c, ct) => await AuthUserCaseAsync(c, HttpMethod.Patch, u => $"/{u.UserId}", new { labels = new[] { "beta" } }, ct),
            ["auth_user.delete"] = async (c, ct) => await AuthUserCaseAsync(c, HttpMethod.Delete, u => $"/{u.UserId}", null, ct),
            ["auth_user.list_sessions"] = async (c, ct) => await AuthUserCaseAsync(c, HttpMethod.Get, u => $"/{u.UserId}/sessions", null, ct),
            ["auth_user.end_sessions"] = async (c, ct) => await AuthUserCaseAsync(c, HttpMethod.Delete, u => $"/{u.UserId}/sessions", null, ct),
            ["auth_user.end_session"] = async (c, ct) => await AuthUserCaseAsync(c, HttpMethod.Delete, u => $"/{u.UserId}/sessions/{u.SessionId}", null, ct),
            ["auth_user.delete_identity"] = async (c, ct) =>
            {
                var (project, _, user, identity) = await IdentityCaseAsync(c, ct);
                return await c.Client.SendAsync(ProjectTestSupport.InProject(HttpMethod.Delete, $"/v1/auth/users/{user}/identities/{identity}", await c.AdminAsync(ct), project), ct);
            },
            ["sign_in_methods.get"] = async (c, ct) => await SignInMethodsCaseAsync(c, HttpMethod.Get, null, ct),
            ["sign_in_methods.update"] = async (c, ct) => await SignInMethodsCaseAsync(c, HttpMethod.Patch, new { magic_link = false, sign_up = false }, ct),
            ["auth.start_oauth"] = async (c, ct) =>
            {
                var project = await OAuthCaseAsync(c, ct);
                return await c.Client.SendAsync(OAuthTestSupport.Start(project, "google", Pkce.New()), ct);
            },
            ["auth.sign_in_with_oauth"] = async (c, ct) =>
            {
                var project = await OAuthCaseAsync(c, ct);
                var pkce = Pkce.New();
                var code = await c.Client.AuthorizeAsync(c.Stub, project, "google", pkce, ct);
                return await c.Client.SendAsync(OAuthTestSupport.OAuthSignIn(project, code, pkce.Verifier), ct);
            },
            // Spec 0025: a native sheet's ID token, minted by the stub.
            ["auth.sign_in_with_id_token"] = async (c, ct) =>
            {
                var project = await OAuthCaseAsync(c, ct);
                var (idToken, nonce) = OAuthTestSupport.NativeToken(c.Stub, "google");
                return await c.Client.SendAsync(OAuthTestSupport.IdTokenSignIn(project, "google", idToken, nonce), ct);
            },
            ["auth_template.get"] = async (c, ct) => await TemplateCaseAsync(c, HttpMethod.Get, "/magic_link", null, ct),
            ["auth_template.update"] = async (c, ct) => await TemplateCaseAsync(c, HttpMethod.Patch, "/magic_link", new { subject = "Sign in to {{app_name}}" }, ct),
            ["auth_template.reset"] = async (c, ct) => await TemplateCaseAsync(c, HttpMethod.Delete, "/magic_link", null, ct, customize: true),
            ["auth_template.test"] = async (c, ct) => await TemplateCaseAsync(c, HttpMethod.Post, "/magic_link/test", null, ct, dryRun: true),
            // Spec 0028: tables and migrations, each against a project holding one applied table.
            // Spec 0094: the databases, with a key (server) or the admin (management twins), and an agent's delete request.
            ["database.list"] = async (c, ct) => await DatabaseCaseAsync(c, (key, admin, project) => UserTestSupport.WithUser(HttpMethod.Get, "/v1/databases?limit=5", key, project), ct),
            ["database.create"] = async (c, ct) => await DatabaseCaseAsync(c, (key, admin, project) => UserTestSupport.WithUser(HttpMethod.Post, "/v1/databases", key, project,
                new { name = "shop", type = "postgres" }), ct),
            ["database.get"] = async (c, ct) => await DatabaseCaseAsync(c, (key, admin, project) => UserTestSupport.WithUser(HttpMethod.Get, "/v1/databases/analytics", key, project), ct),
            ["database.delete"] = async (c, ct) => await DatabaseCaseAsync(c, (key, admin, project) => UserTestSupport.WithUser(HttpMethod.Delete,
                "/v1/databases/analytics?confirm=analytics", key, project), ct),
            ["project_database.list"] = async (c, ct) => await DatabaseCaseAsync(c, (key, admin, project) => ProjectTestSupport.InProject(HttpMethod.Get, "/v1/db/databases", admin, project), ct),
            ["project_database.create"] = async (c, ct) => await DatabaseCaseAsync(c, (key, admin, project) => ProjectTestSupport.InProject(HttpMethod.Post, "/v1/db/databases", admin, project,
                new { name = "shop" }), ct),
            ["project_database.get"] = async (c, ct) => await DatabaseCaseAsync(c, (key, admin, project) => ProjectTestSupport.InProject(HttpMethod.Get, "/v1/db/databases/default", admin, project), ct),
            ["project_database.delete"] = async (c, ct) => await DatabaseCaseAsync(c, (key, admin, project) => ProjectTestSupport.InProject(HttpMethod.Delete,
                "/v1/db/databases/analytics?confirm=analytics", admin, project), ct),
            ["project_database.request_delete"] = async (c, ct) => await DatabaseRequestDeleteCaseAsync(c, ct),
            ["schema.get"] = async (c, ct) => await DbCaseAsync(c, (admin, project) => ProjectTestSupport.InProject(HttpMethod.Get, "/v1/db/default/schema", admin, project), ct),
            ["schema.stats"] = async (c, ct) => await RowTwinCaseAsync(c, (admin, project, row) => ProjectTestSupport.InProject(HttpMethod.Get, "/v1/db/default/schema/stats", admin, project), ct),
            ["table.get"] = async (c, ct) => await DbCaseAsync(c, (admin, project) => ProjectTestSupport.InProject(HttpMethod.Get, "/v1/db/default/tables/posts", admin, project), ct),
            // Spec 0036: the project's row types.
            ["schema.types"] = async (c, ct) => await DbCaseAsync(c, (admin, project) => ProjectTestSupport.InProject(HttpMethod.Get, "/v1/db/default/types?lang=ts", admin, project), ct),
            ["migration.list"] = async (c, ct) => await DbCaseAsync(c, (admin, project) => ProjectTestSupport.InProject(HttpMethod.Get, "/v1/db/default/migrations", admin, project), ct),
            ["migration.get"] = async (c, ct) => await DbCaseAsync(c, (admin, project, planned) => ProjectTestSupport.InProject(HttpMethod.Get, $"/v1/db/default/migrations/{planned}", admin, project), ct),
            ["migration.plan"] = async (c, ct) => await DbCaseAsync(c, (admin, project) => ProjectTestSupport.InProject(HttpMethod.Post, "/v1/db/default/migrations", admin, project, new
            {
                description = "Add authors",
                operations = new object[]
                {
                    DbTestSupport.CreateTable("authors"),
                    DbTestSupport.AddColumn("authors", "name", "text", required: true, @default: "Anonymous"),
                    DbTestSupport.AddColumn("posts", "author_id", "relation", references: "authors", onDelete: "set_null"),
                    DbTestSupport.Op("drop_column", "posts", new { column = "title" }),
                },
            }), ct),
            ["migration.apply"] = async (c, ct) => await DbCaseAsync(c, (admin, project, planned) => ProjectTestSupport.InProject(HttpMethod.Post, $"/v1/db/default/migrations/{planned}/apply", admin, project, new { }), ct),
            ["migration.discard"] = async (c, ct) => await DbCaseAsync(c, (admin, project, planned) => ProjectTestSupport.InProject(HttpMethod.Delete, $"/v1/db/default/migrations/{planned}", admin, project), ct),
            // Spec 0035: the two operations the MCP server adds.
            ["table.plan_rules"] = async (c, ct) => await DbCaseAsync(c, (admin, project) => ProjectTestSupport.InProject(HttpMethod.Post, "/v1/db/default/tables/posts/rules", admin, project,
                new { read = new[] { "guests" }, create = new[] { "users" }, description = "Open posts" }), ct),
            ["project.get_overview"] = async (c, ct) => await DbCaseAsync(c, (admin, project) => ProjectTestSupport.InProject(HttpMethod.Get, "/v1/project/overview", admin, project), ct),
            // Spec 0069: the docs built into the server.
            ["doc.list"] = async (c, ct) => await DocCaseAsync(c, "/v1/docs", ct),
            ["doc.get"] = async (c, ct) => await DocCaseAsync(c, "/v1/docs/page?slug=start/mcp", ct),
            // Spec 0078: the skills built into the server.
            ["skill.list"] = async (c, ct) => await DocCaseAsync(c, "/v1/skills", ct),
            ["skill.get"] = async (c, ct) => await DocCaseAsync(c, "/v1/skills/orvano-quickstart", ct),
            ["doc.search"] = async (c, ct) => await DocCaseAsync(c, "/v1/docs/search?q=row%20level%20security&limit=3", ct),
            // Spec 0039: the read only SQL console.
            ["realtime.connect"] = RealtimeCaseAsync,
            ["room_rule.list"] = async (c, ct) => await RoomRuleCaseAsync(c, (admin, project) => ProjectTestSupport.InProject(HttpMethod.Get, "/v1/realtime/room_rules", admin, project), ct),
            ["room_rule.get"] = async (c, ct) => await RoomRuleCaseAsync(c, (admin, project) => ProjectTestSupport.InProject(HttpMethod.Get, "/v1/realtime/room_rules/chat", admin, project), ct),
            ["room_rule.create"] = async (c, ct) => await RoomRuleCaseAsync(c, (admin, project) => ProjectTestSupport.InProject(HttpMethod.Post, "/v1/realtime/room_rules", admin, project,
                new { prefix = "*", join = new[] { "any" }, send = new[] { "users" } }), ct),
            ["room_rule.update"] = async (c, ct) => await RoomRuleCaseAsync(c, (admin, project) => ProjectTestSupport.InProject(HttpMethod.Patch, "/v1/realtime/room_rules/chat", admin, project,
                new { send = new[] { "label:staff" } }), ct),
            ["room_rule.delete"] = async (c, ct) => await RoomRuleCaseAsync(c, (admin, project) => ProjectTestSupport.InProject(HttpMethod.Delete, "/v1/realtime/room_rules/chat", admin, project), ct),
            // Spec 0050: the realtime console.
            ["realtime_stats.get"] = async (c, ct) => await RoomRuleCaseAsync(c, (admin, project) => ProjectTestSupport.InProject(HttpMethod.Get, "/v1/realtime/stats", admin, project), ct),
            ["realtime_inspector.open"] = async (c, ct) => await RoomRuleCaseAsync(c, (admin, project) => ProjectTestSupport.InProject(HttpMethod.Post, InspectorTestSupport.OpenPath, admin, project), ct),
            ["realtime_inspector.read"] = InspectorCaseAsync,
            ["sql_query.run"] = async (c, ct) => await DbCaseAsync(c, (admin, project) => ProjectTestSupport.InProject(HttpMethod.Post, "/v1/db/default/sql", admin, project,
                new { sql = "SELECT 1 AS one, NULL::text AS nothing", max_rows = 10 }), ct),
            ["row.list"] = async (c, ct) => await RowCaseAsync(c, (key, project, row) => KeyTestSupport.WithKey(HttpMethod.Get, "/v1/db/default/posts?limit=1", key, project), ct),
            ["row.count"] = async (c, ct) => await RowCaseAsync(c, (key, project, row) => KeyTestSupport.WithKey(HttpMethod.Get, "/v1/db/default/posts/count", key, project), ct),
            ["row.get"] = async (c, ct) => await RowCaseAsync(c, (key, project, row) => KeyTestSupport.WithKey(HttpMethod.Get, $"/v1/db/default/posts/{row}", key, project), ct),
            ["row.create"] = async (c, ct) => await RowCaseAsync(c, (key, project, row) => KeyTestSupport.WithKey(HttpMethod.Post, "/v1/db/default/posts", key, project, new { title = "Second" }), ct),
            ["row.create_many"] = async (c, ct) => await RowCaseAsync(c, (key, project, row) => KeyTestSupport.WithKey(HttpMethod.Post, "/v1/db/default/posts/bulk", key, project, new { rows = new[] { new { title = "Second" } } }), ct),
            ["row.update"] = async (c, ct) => await RowCaseAsync(c, (key, project, row) => KeyTestSupport.WithKey(HttpMethod.Patch, $"/v1/db/default/posts/{row}", key, project, new { title = "First!" }), ct),
            ["row.delete"] = async (c, ct) => await RowCaseAsync(c, (key, project, row) => KeyTestSupport.WithKey(HttpMethod.Delete, $"/v1/db/default/posts/{row}", key, project), ct),
            ["table_row.list"] = async (c, ct) => await RowTwinCaseAsync(c, (admin, project, row) => ProjectTestSupport.InProject(HttpMethod.Get, "/v1/db/default/tables/posts/rows?limit=1", admin, project), ct),
            ["table_row.count"] = async (c, ct) => await RowTwinCaseAsync(c, (admin, project, row) => ProjectTestSupport.InProject(HttpMethod.Get, "/v1/db/default/tables/posts/rows/count", admin, project), ct),
            ["table_row.get"] = async (c, ct) => await RowTwinCaseAsync(c, (admin, project, row) => ProjectTestSupport.InProject(HttpMethod.Get, $"/v1/db/default/tables/posts/rows/{row}", admin, project), ct),
            ["table_row.create"] = async (c, ct) => await RowTwinCaseAsync(c, (admin, project, row) => ProjectTestSupport.InProject(HttpMethod.Post, "/v1/db/default/tables/posts/rows", admin, project, new { title = "Second" }), ct),
            ["table_row.create_many"] = async (c, ct) => await RowTwinCaseAsync(c, (admin, project, row) => ProjectTestSupport.InProject(HttpMethod.Post, "/v1/db/default/tables/posts/rows/bulk", admin, project, new { rows = new[] { new { title = "Second" } } }), ct),
            ["table_row.update"] = async (c, ct) => await RowTwinCaseAsync(c, (admin, project, row) => ProjectTestSupport.InProject(HttpMethod.Patch, $"/v1/db/default/tables/posts/rows/{row}", admin, project, new { title = "First!" }), ct),
            ["table_row.delete"] = async (c, ct) => await RowTwinCaseAsync(c, (admin, project, row) => ProjectTestSupport.InProject(HttpMethod.Delete, $"/v1/db/default/tables/posts/rows/{row}", admin, project), ct),
            ["transaction.run"] = async (c, ct) => await RowCaseAsync(c, (key, project, row) => KeyTestSupport.WithKey(HttpMethod.Post, "/v1/db/default/transactions", key, project, new
            {
                steps = new object[]
                {
                    new { op = "create", table = "posts", data = new { title = "Second" } },
                    new { op = "update", table = "posts", row_id = row, data = new { title = "First!" }, filter = "title.eq.First" },
                },
            }), ct),
            // Spec 0055: functions, builds and runtimes, as the admin on a function "hello" with one queued build.
            ["function_runtime.list"] = async (c, ct) => await FunctionCaseAsync(c, (admin, project, build) => ProjectTestSupport.InProject(HttpMethod.Get, "/v1/function_runtimes", admin, project), ct),
            ["function.create"] = async (c, ct) => await FunctionCaseAsync(c, (admin, project, build) => FunctionsTestSupport.Fn(HttpMethod.Post, "", admin, project, new { name = "other", runtime = "dart3" }), ct),
            ["function.list"] = async (c, ct) => await FunctionCaseAsync(c, (admin, project, build) => FunctionsTestSupport.Fn(HttpMethod.Get, "?limit=5", admin, project), ct),
            ["function.get"] = async (c, ct) => await FunctionCaseAsync(c, (admin, project, build) => FunctionsTestSupport.Fn(HttpMethod.Get, "/hello", admin, project), ct),
            ["function.update"] = async (c, ct) => await FunctionCaseAsync(c, (admin, project, build) => FunctionsTestSupport.Fn(HttpMethod.Patch, "/hello", admin, project, new { runtime = "dotnet10" }), ct),
            ["function.delete"] = async (c, ct) => await FunctionCaseAsync(c, (admin, project, build) => FunctionsTestSupport.Fn(HttpMethod.Delete, "/hello", admin, project), ct),
            ["function_build.create"] = async (c, ct) => await FunctionCaseAsync(c, (admin, project, build) => FunctionsTestSupport.Fn(HttpMethod.Post, "/hello/builds", admin, project,
                content: FunctionsTestSupport.SourceForm(FunctionsTestSupport.NodeSource())), ct),
            ["function_build.list"] = async (c, ct) => await FunctionCaseAsync(c, (admin, project, build) => FunctionsTestSupport.Fn(HttpMethod.Get, "/hello/builds?limit=5", admin, project), ct),
            ["function_build.get"] = async (c, ct) => await FunctionCaseAsync(c, (admin, project, build) => FunctionsTestSupport.Fn(HttpMethod.Get, $"/hello/builds/{build}", admin, project), ct),
            ["function_build.logs"] = async (c, ct) => await FunctionCaseAsync(c, (admin, project, build) => FunctionsTestSupport.Fn(HttpMethod.Get, $"/hello/builds/{build}/logs?after=0&limit=10", admin, project), ct),
            ["function_build.cancel"] = async (c, ct) => await FunctionCaseAsync(c, (admin, project, build) => FunctionsTestSupport.Fn(HttpMethod.Post, $"/hello/builds/{build}/cancel", admin, project), ct),
            ["function_build.delete"] = async (c, ct) => await FunctionCaseAsync(c, (admin, project, build) => FunctionsTestSupport.Fn(HttpMethod.Delete, $"/hello/builds/{build}", admin, project), ct, cancelFirst: true),

            // Spec 0060: deployments and secrets, on a function "hello" whose build succeeded through the fake executor.
            ["function.deploy"] = async (c, ct) => await FunctionCaseAsync(c, (admin, project, build) => FunctionsTestSupport.Fn(HttpMethod.Post, "/hello/deploy", admin, project,
                new { files = new object[] { new { path = "index.js", content = "export default () => new Response('hi');" }, new { path = "package.json", content = "{}" } } }), ct),
            ["function_deployment.create"] = async (c, ct) => await DeploymentCaseAsync(c, (admin, project, build, _) => FunctionsTestSupport.Fn(HttpMethod.Post, "/hello/deployments", admin, project,
                new { build, activate = true }), ct, deploy: false),
            ["function_deployment.list"] = async (c, ct) => await DeploymentCaseAsync(c, (admin, project, _, _) => FunctionsTestSupport.Fn(HttpMethod.Get, "/hello/deployments?limit=5", admin, project), ct),
            ["function_deployment.get"] = async (c, ct) => await DeploymentCaseAsync(c, (admin, project, _, deployment) => FunctionsTestSupport.Fn(HttpMethod.Get, $"/hello/deployments/{deployment}", admin, project), ct),
            ["function_deployment.activate"] = async (c, ct) => await DeploymentCaseAsync(c, (admin, project, _, deployment) => FunctionsTestSupport.Fn(HttpMethod.Post, $"/hello/deployments/{deployment}/activate", admin, project), ct),
            ["function_deployment.delete"] = async (c, ct) => await DeploymentCaseAsync(c, (admin, project, _, deployment) => FunctionsTestSupport.Fn(HttpMethod.Delete, $"/hello/deployments/{deployment}", admin, project), ct, inactive: true),

            // Spec 0062: the direct call and the run history.
            ["function.invoke"] = async (c, ct) => await RunCaseAsync(c, (_, project, key, _) => KeyTestSupport.WithKey(HttpMethod.Post, "/v1/functions/hello/invoke", key, project,
                new { method = "GET", path = "/x", headers = new Dictionary<string, string> { ["X-One"] = "1" } }), ct),
            ["function.test_invoke"] = async (c, ct) => await RunCaseAsync(c, (admin, project, _, _) => FunctionsTestSupport.Fn(HttpMethod.Post, "/hello/test_invoke", admin, project,
                new { method = "POST", body = "aGk=", body_encoding = "base64" }), ct),
            ["function_run.list"] = async (c, ct) => await RunCaseAsync(c, (admin, project, _, _) => FunctionsTestSupport.Fn(HttpMethod.Get, "/hello/runs?limit=5", admin, project), ct),
            ["log.list"] = async (c, ct) => await RunCaseAsync(c, (admin, project, _, _) => LogTestSupport.Logs(admin, project, "limit=2"), ct,
                async () => await c.Factory.FlushLogsAsync()),
            ["log.explain"] = async (c, ct) => await ExplainCaseAsync(c, ct),
            ["bucket.request_delete"] = async (c, ct) => await DeleteRequestCaseAsync(c, Orvano.Wire.Api.ApiScopes.StorageWrite, "/v1/storage/buckets/photos/request_delete", ct),
            ["function.request_delete"] = async (c, ct) => await DeleteRequestCaseAsync(c, Orvano.Wire.Api.ApiScopes.FunctionsWrite, "/v1/functions/hello/request_delete", ct),
            ["function_run.get"] = async (c, ct) => await RunCaseAsync(c, (admin, project, _, run) => FunctionsTestSupport.Fn(HttpMethod.Get, $"/hello/runs/{run}", admin, project), ct),
            ["function_trigger.create"] = async (c, ct) => await FunctionCaseAsync(c, (admin, project, _) => FunctionsTestSupport.Fn(HttpMethod.Post, "/hello/triggers", admin, project,
                new { kind = "cron", cron = "*/15 * * * *", time_zone = "Europe/Berlin", description = "Contract" }), ct),
            ["function_trigger.list"] = async (c, ct) => await TriggerCaseAsync(c, (admin, project, _) => FunctionsTestSupport.Fn(HttpMethod.Get, "/hello/triggers", admin, project), ct),
            ["function_trigger.get"] = async (c, ct) => await TriggerCaseAsync(c, (admin, project, trigger) => FunctionsTestSupport.Fn(HttpMethod.Get, $"/hello/triggers/{trigger}", admin, project), ct),
            ["function_trigger.update"] = async (c, ct) => await TriggerCaseAsync(c, (admin, project, trigger) => FunctionsTestSupport.Fn(HttpMethod.Patch, $"/hello/triggers/{trigger}", admin, project,
                new { events = new[] { "user.*", "storage.file.created" }, enabled = false }), ct),
            ["function_trigger.delete"] = async (c, ct) => await TriggerCaseAsync(c, (admin, project, trigger) => FunctionsTestSupport.Fn(HttpMethod.Delete, $"/hello/triggers/{trigger}", admin, project), ct),
            // Spec 0066: the GitHub App and push deploys, against the loopback GitHub stub.
            // Spec 0076: sites, on a site "blog" with one deployment (promoted unless the case needs it not to be).
            ["site.create"] = async (c, ct) => await SiteCaseAsync(c, (admin, project, _) => SitesTestSupport.Sites(HttpMethod.Post, "", admin, project,
                new { name = "shop", env_production = new Dictionary<string, string> { ["API_URL"] = "https://api.example.com" } }), ct),
            ["site.list"] = async (c, ct) => await SiteCaseAsync(c, (admin, project, _) => SitesTestSupport.Sites(HttpMethod.Get, "?limit=5", admin, project), ct),
            ["site.get"] = async (c, ct) => await SiteCaseAsync(c, (admin, project, _) => SitesTestSupport.Sites(HttpMethod.Get, "/blog", admin, project), ct),
            ["site.update"] = async (c, ct) => await SiteCaseAsync(c, (admin, project, _) => SitesTestSupport.Sites(HttpMethod.Patch, "/blog", admin, project,
                new { env_preview = new Dictionary<string, string> { ["API_URL"] = "https://staging.example.com" } }), ct),
            ["site.delete"] = async (c, ct) => await SiteCaseAsync(c, (admin, project, _) => SitesTestSupport.Sites(HttpMethod.Delete, "/blog", admin, project), ct),
            ["site.rollback"] = async (c, ct) => await SiteCaseAsync(c, (admin, project, _) => SitesTestSupport.Sites(HttpMethod.Post, "/blog/rollback", admin, project), ct,
                twice: true),
            // Spec 0090: the inline deploy, and an agent's delete request.
            ["site.deploy"] = async (c, ct) => await SiteCaseAsync(c, (admin, project, _) => SitesTestSupport.Sites(HttpMethod.Post, "/blog/deploy", admin, project,
                new
                {
                    files = new object[] { new { path = "index.html", content = "<h1>v3</h1>" }, new { path = "app.js", content = "Y29uc29sZS5sb2coMSk=", encoding = "base64" } },
                    fallback = "index.html"
                }), ct),
            ["site.request_delete"] = async (c, ct) => await DeleteRequestCaseAsync(c, Orvano.Wire.Api.ApiScopes.SitesWrite, "/v1/sites/blog/request_delete", ct),
            ["site_deployment.create"] = async (c, ct) => await SiteCaseAsync(c, (admin, project, _) => SitesTestSupport.Sites(HttpMethod.Post, "/blog/deployments?fallback=index.html", admin,
                project, content: SitesTestSupport.ArchiveForm(SitesTestSupport.SpaArchive("v2"))), ct),
            ["site_deployment.list"] = async (c, ct) => await SiteCaseAsync(c, (admin, project, _) => SitesTestSupport.Sites(HttpMethod.Get, "/blog/deployments?limit=5", admin, project), ct),
            ["site_deployment.get"] = async (c, ct) => await SiteCaseAsync(c, (admin, project, deployment) => SitesTestSupport.Sites(HttpMethod.Get, $"/blog/deployments/{deployment}", admin,
                project), ct),
            ["site_deployment.logs"] = async (c, ct) => await SiteCaseAsync(c, (admin, project, deployment) => SitesTestSupport.Sites(HttpMethod.Get,
                $"/blog/deployments/{deployment}/logs?after=0&limit=10", admin, project), ct),
            ["site_deployment.promote"] = async (c, ct) => await SiteCaseAsync(c, (admin, project, deployment) => SitesTestSupport.Sites(HttpMethod.Post,
                $"/blog/deployments/{deployment}/promote", admin, project), ct, promote: false),
            // Spec 0083: custom domains, on a project with the site "blog" and the domain shop.example.test attached to it.
            ["domain.create"] = async (c, ct) => await DomainCaseAsync(c, (admin, project) => DomainsTestSupport.Domains(HttpMethod.Post, "", admin, project,
                new { domain = "www.example.test", target = new { site = "blog" } }), ct),
            ["domain.list"] = async (c, ct) => await DomainCaseAsync(c, (admin, project) => DomainsTestSupport.Domains(HttpMethod.Get, "?limit=5", admin, project), ct),
            ["domain.get"] = async (c, ct) => await DomainCaseAsync(c, (admin, project) => DomainsTestSupport.Domains(HttpMethod.Get, "/shop.example.test", admin, project), ct),
            ["domain.update"] = async (c, ct) => await DomainCaseAsync(c, (admin, project) => DomainsTestSupport.Domains(HttpMethod.Patch, "/shop.example.test", admin, project,
                new { target = (object?)null }), ct),
            ["domain.delete"] = async (c, ct) => await DomainCaseAsync(c, (admin, project) => DomainsTestSupport.Domains(HttpMethod.Delete, "/shop.example.test", admin, project), ct),
            ["domain.verify"] = async (c, ct) => await DomainCaseAsync(c, (admin, project) => DomainsTestSupport.Domains(HttpMethod.Post, "/shop.example.test/verify", admin, project), ct),

            ["github_app.get"] = async (c, ct) => await c.Client.SendAsync(Request(HttpMethod.Get, "/v1/github/app", await c.AdminAsync(ct)), ct),
            ["github_app.start"] = async (c, ct) => await c.Client.SendAsync(Request(HttpMethod.Post, "/v1/github/app/manifest", await c.AdminAsync(ct), new { owner = "user" }), ct),
            ["github_app.delete"] = async (c, ct) => await GitHubAppCaseAsync(c, admin => Request(HttpMethod.Delete, "/v1/github/app", admin), ct),
            ["github_app.deliveries"] = async (c, ct) => await GitHubAppCaseAsync(c, admin => Request(HttpMethod.Get, "/v1/github/app/deliveries", admin), ct),
            ["github_installation.list"] = async (c, ct) => await GitHubAppCaseAsync(c, admin => Request(HttpMethod.Get, "/v1/github/installations", admin), ct),
            ["github_repository.list"] = async (c, ct) => await GitHubAppCaseAsync(c, admin => Request(HttpMethod.Get, $"/v1/github/installations/{GitHubInstallation}/repositories", admin), ct),
            ["function_github_link.set"] = async (c, ct) => await GitHubLinkCaseAsync(c, (admin, project) => FunctionsTestSupport.Fn(HttpMethod.Post, "/hello/github", admin, project,
                new { repository = GitHubRepository, branch = "main", folder = "functions/hello" }), ct, linked: false),
            ["function_github_link.get"] = async (c, ct) => await GitHubLinkCaseAsync(c, (admin, project) => FunctionsTestSupport.Fn(HttpMethod.Get, "/hello/github", admin, project), ct),
            ["function_github_link.delete"] = async (c, ct) => await GitHubLinkCaseAsync(c, (admin, project) => FunctionsTestSupport.Fn(HttpMethod.Delete, "/hello/github", admin, project), ct),
            ["function_github_link.deploy"] = async (c, ct) => await GitHubLinkCaseAsync(c, (admin, project) => FunctionsTestSupport.Fn(HttpMethod.Post, "/hello/github/deploy", admin, project), ct),
            // Spec 0087: a site's GitHub link and its aliases, on the same App and repository.
            ["site_github_link.set"] = async (c, ct) => await SiteGitHubCaseAsync(c, (admin, project) => SitesTestSupport.Sites(HttpMethod.Post, "/blog/github", admin, project,
                new { repository = GitHubRepository, production_branch = "main", folder = "functions/hello", previews = "pull_requests" }), ct, linked: false),
            ["site_github_link.get"] = async (c, ct) => await SiteGitHubCaseAsync(c, (admin, project) => SitesTestSupport.Sites(HttpMethod.Get, "/blog/github", admin, project), ct),
            ["site_github_link.delete"] = async (c, ct) => await SiteGitHubCaseAsync(c, (admin, project) => SitesTestSupport.Sites(HttpMethod.Delete, "/blog/github", admin, project), ct),
            ["site_github_link.deploy"] = async (c, ct) => await SiteGitHubCaseAsync(c, (admin, project) => SitesTestSupport.Sites(HttpMethod.Post, "/blog/github/deploy", admin, project,
                new { branch = "main" }), ct),
            ["site_alias.list"] = async (c, ct) => await SiteGitHubCaseAsync(c, (admin, project) => SitesTestSupport.Sites(HttpMethod.Get, "/blog/aliases?limit=5", admin, project), ct),
            ["secret.set"] = async (c, ct) => await FunctionCaseAsync(c, (admin, project, _) => ProjectTestSupport.InProject(HttpMethod.Post, "/v1/secrets", admin, project, new { name = "STRIPE_KEY", value = "sk_test_contract" }), ct),
            ["secret.list"] = async (c, ct) => await SecretCaseAsync(c, (admin, project) => ProjectTestSupport.InProject(HttpMethod.Get, "/v1/secrets?limit=5", admin, project), ct),
            ["secret.delete"] = async (c, ct) => await SecretCaseAsync(c, (admin, project) => ProjectTestSupport.InProject(HttpMethod.Delete, "/v1/secrets/STRIPE_KEY", admin, project), ct),
            // Spec 0041: buckets and files, the client set with a key and the management twins with the admin.
            ["bucket.list"] = async (c, ct) => await StorageTwinCaseAsync(c, (admin, project, file) => StorageTestSupport.Console(HttpMethod.Get, "", admin, project), ct),
            ["bucket.create"] = async (c, ct) => await StorageTwinCaseAsync(c, (admin, project, file) => StorageTestSupport.Console(HttpMethod.Post, "", admin, project,
                new { name = "docs", max_file_size = 1024, allowed_mime_types = new[] { "application/pdf" }, @public = true, rules = new { read = new[] { "owner", "label:staff" }, create = new[] { "users" } } }), ct),
            ["bucket.get"] = async (c, ct) => await StorageTwinCaseAsync(c, (admin, project, file) => StorageTestSupport.Console(HttpMethod.Get, "/photos", admin, project), ct),
            ["bucket.update"] = async (c, ct) => await StorageTwinCaseAsync(c, (admin, project, file) => StorageTestSupport.Console(HttpMethod.Patch, "/photos", admin, project,
                new { @public = true, rules = new { read = new[] { "users" }, delete = Array.Empty<string>() } }), ct),
            ["bucket.delete"] = async (c, ct) => await StorageTwinCaseAsync(c, (admin, project, file) => StorageTestSupport.Console(HttpMethod.Delete, "/photos", admin, project), ct),
            ["file.list"] = async (c, ct) => await StorageCaseAsync(c, (key, project, file) => StorageTestSupport.Files(HttpMethod.Get, "photos/files?prefix=c&limit=5", key, project), ct),
            ["file.upload"] = async (c, ct) => await StorageCaseAsync(c, (key, project, file) => StorageTestSupport.Files(HttpMethod.Post, "photos/files", key, project,
                content: StorageTestSupport.Form(StorageTestSupport.Png, name: "dog.png", metadata: "{\"alt\":\"a dog\"}")), ct),
            ["file.get"] = async (c, ct) => await StorageCaseAsync(c, (key, project, file) => StorageTestSupport.Files(HttpMethod.Get, $"photos/files/{file}", key, project), ct),
            ["file.download"] = async (c, ct) => await StorageCaseAsync(c, (key, project, file) => StorageTestSupport.Files(HttpMethod.Get, $"photos/files/{file}/content", key, project), ct),
            ["file.update"] = async (c, ct) => await StorageCaseAsync(c, (key, project, file) => StorageTestSupport.Files(HttpMethod.Patch, $"photos/files/{file}", key, project,
                new { name = "cats/cat.png", metadata = new { alt = "a cat" }, owner_id = (string?)null }), ct),
            ["file.replace"] = async (c, ct) => await StorageCaseAsync(c, (key, project, file) => StorageTestSupport.Files(HttpMethod.Post, $"photos/files/{file}/content", key, project,
                content: StorageTestSupport.Form([1, 2, 3], "x.bin", "application/octet-stream")), ct),
            ["file.delete"] = async (c, ct) => await StorageCaseAsync(c, (key, project, file) => StorageTestSupport.Files(HttpMethod.Delete, $"photos/files/{file}", key, project), ct),
            ["bucket_file.list"] = async (c, ct) => await StorageTwinCaseAsync(c, (admin, project, file) => StorageTestSupport.Console(HttpMethod.Get, "/photos/files", admin, project), ct),
            ["bucket_file.upload"] = async (c, ct) => await StorageTwinCaseAsync(c, (admin, project, file) => StorageTestSupport.Console(HttpMethod.Post, "/photos/files", admin, project,
                content: StorageTestSupport.Form(StorageTestSupport.Png)), ct),
            ["bucket_file.get"] = async (c, ct) => await StorageTwinCaseAsync(c, (admin, project, file) => StorageTestSupport.Console(HttpMethod.Get, $"/photos/files/{file}", admin, project), ct),
            ["bucket_file.download"] = async (c, ct) => await StorageTwinCaseAsync(c, (admin, project, file) => StorageTestSupport.Console(HttpMethod.Get, $"/photos/files/{file}/content", admin, project), ct),
            ["bucket_file.update"] = async (c, ct) => await StorageTwinCaseAsync(c, (admin, project, file) => StorageTestSupport.Console(HttpMethod.Patch, $"/photos/files/{file}", admin, project,
                new { name = "cat 2.png" }), ct),
            ["bucket_file.replace"] = async (c, ct) => await StorageTwinCaseAsync(c, (admin, project, file) => StorageTestSupport.Console(HttpMethod.Post, $"/photos/files/{file}/content", admin, project,
                content: StorageTestSupport.Form(StorageTestSupport.Png)), ct),
            ["bucket_file.delete"] = async (c, ct) => await StorageTwinCaseAsync(c, (admin, project, file) => StorageTestSupport.Console(HttpMethod.Delete, $"/photos/files/{file}", admin, project), ct),
            // Spec 0043: signing a link on both surfaces, and fetching a signed link with no credential.
            ["upload.create"] = async (c, ct) => await UploadCaseAsync(c, (key, project, location) => UploadTestSupport.Create(key, project, 100, UploadTestSupport.Metadata(("filename", "b.bin"))), ct),
            ["upload.head"] = async (c, ct) => await UploadCaseAsync(c, (key, project, location) => UploadTestSupport.On(HttpMethod.Head, location, key, project), ct),
            ["upload.append"] = async (c, ct) => await UploadCaseAsync(c, (key, project, location) => UploadTestSupport.Append(location, key, project, 0, new byte[10]), ct),
            ["upload.cancel"] = async (c, ct) => await UploadCaseAsync(c, (key, project, location) => UploadTestSupport.On(HttpMethod.Delete, location, key, project), ct),
            ["upload.get"] = async (c, ct) => await UploadCaseAsync(c, (key, project, location) => UploadTestSupport.On(HttpMethod.Get, location, key, project), ct),
            ["bucket_upload.create"] = async (c, ct) => await UploadTwinCaseAsync(c, (admin, project, location) => UploadTestSupport.CreateAsMember(admin, project, 100, UploadTestSupport.Metadata(("filename", "b.bin"))), ct),
            ["bucket_upload.head"] = async (c, ct) => await UploadTwinCaseAsync(c, (admin, project, location) => ProjectTestSupport.InProject(HttpMethod.Head, location, admin, project).Tus(), ct),
            ["bucket_upload.append"] = async (c, ct) => await UploadTwinCaseAsync(c, (admin, project, location) => TwinAppend(admin, project, location), ct),
            ["bucket_upload.cancel"] = async (c, ct) => await UploadTwinCaseAsync(c, (admin, project, location) => ProjectTestSupport.InProject(HttpMethod.Delete, location, admin, project).Tus(), ct),
            ["bucket_upload.get"] = async (c, ct) => await UploadTwinCaseAsync(c, (admin, project, location) => ProjectTestSupport.InProject(HttpMethod.Get, location, admin, project), ct),
            ["file.sign_url"] = async (c, ct) => await StorageCaseAsync(c, (key, project, file) => StorageTestSupport.Files(HttpMethod.Get, $"photos/files/{file}/url?expires_in=600", key, project), ct),
            ["bucket_file.sign_url"] = async (c, ct) => await StorageTwinCaseAsync(c, (admin, project, file) => StorageTestSupport.Console(HttpMethod.Get, $"/photos/files/{file}/url", admin, project), ct),
            // Spec 0052: one folder level with a thumbnail link.
            ["bucket_file.browse"] = async (c, ct) => await StorageTwinCaseAsync(c, (admin, project, file) => StorageTestSupport.Console(HttpMethod.Get, "/photos/browse?thumbnail=64", admin, project), ct),
            ["file.serve"] = async (c, ct) =>
            {
                var admin = await c.AdminAsync(ct);
                var (project, key) = await c.Client.StorageProjectAsync(admin);
                var file = await c.Client.UploadAsync(key, project, StorageTestSupport.Png, name: "cat.png");
                var url = await c.Client.SignUrlAsync(key, project, "photos", file.GetProperty("id").GetString()!);
                return await c.Client.GetAsync(new Uri(url).PathAndQuery, ct);
            },
            ["email_message.list"] = EmailMessageCaseAsync,
            // Spec 0054: topics, subscriptions, sends, the unsubscribe link and project SMTP settings.
            ["topic.list"] = async (c, ct) => await EmailCaseAsync(c, e => e.Project.Key(HttpMethod.Get, "/v1/topics"), ct),
            ["topic.create"] = async (c, ct) => await EmailCaseAsync(c, e => e.Project.Key(HttpMethod.Post, "/v1/topics", new { key = "offers", name = "Offers", self_service = false }), ct),
            ["topic.get"] = async (c, ct) => await EmailCaseAsync(c, e => e.Project.Key(HttpMethod.Get, "/v1/topics/news"), ct),
            ["topic.update"] = async (c, ct) => await EmailCaseAsync(c, e => e.Project.Key(HttpMethod.Patch, "/v1/topics/news", new { name = "Weekly news" }), ct),
            ["topic.delete"] = async (c, ct) => await EmailCaseAsync(c, e => e.Project.Key(HttpMethod.Delete, "/v1/topics/news"), ct),
            ["topic.list_subscribers"] = async (c, ct) => await EmailCaseAsync(c, e => e.Project.Key(HttpMethod.Get, "/v1/topics/news/subscribers?state=subscribed"), ct),
            ["topic.add_subscriber"] = async (c, ct) => await EmailCaseAsync(c, e => e.Project.Key(HttpMethod.Post, "/v1/topics/news/subscribers", new { user_id = e.Other }), ct),
            ["topic.remove_subscriber"] = async (c, ct) => await EmailCaseAsync(c, e => e.Project.Key(HttpMethod.Delete, $"/v1/topics/news/subscribers/{e.User.UserId}"), ct),
            // Spec 0057: webhook endpoints.
            ["webhook.list"] = async (c, ct) => await WebhookCaseAsync(c, (admin, project, _) => ProjectTestSupport.InProject(HttpMethod.Get, "/v1/webhooks", admin, project), ct),
            ["webhook.create"] = async (c, ct) => await WebhookCaseAsync(c, (admin, project, _) => ProjectTestSupport.InProject(HttpMethod.Post, "/v1/webhooks", admin, project,
                new { url = "https://hooks.example.com/b?token=t", events = WebhookEvents, description = "Orders", enabled = true }), ct),
            ["webhook_event_type.list"] = async (c, ct) => await WebhookCaseAsync(c, (admin, project, _) => ProjectTestSupport.InProject(HttpMethod.Get, "/v1/webhooks/event_types", admin, project), ct),
            ["webhook.get"] = async (c, ct) => await WebhookCaseAsync(c, (admin, project, id) => ProjectTestSupport.InProject(HttpMethod.Get, $"/v1/webhooks/{id}", admin, project), ct),
            ["webhook.update"] = async (c, ct) => await WebhookCaseAsync(c, (admin, project, id) => ProjectTestSupport.InProject(HttpMethod.Patch, $"/v1/webhooks/{id}", admin, project,
                new { enabled = false, description = (string?)null }), ct),
            ["webhook.delete"] = async (c, ct) => await WebhookCaseAsync(c, (admin, project, id) => ProjectTestSupport.InProject(HttpMethod.Delete, $"/v1/webhooks/{id}", admin, project), ct),
            ["webhook.rotate_secret"] = async (c, ct) => await WebhookCaseAsync(c, (admin, project, id) => ProjectTestSupport.InProject(HttpMethod.Post, $"/v1/webhooks/{id}/rotate_secret", admin, project,
                new { grace_seconds = 600 }), ct),
            // Spec 0058: the delivery log, replay, recover and test events.
            ["webhook_message.list"] = async (c, ct) => await WebhookMessageCaseAsync(c, (admin, project, id, _) => ProjectTestSupport.InProject(HttpMethod.Get,
                $"/v1/webhooks/{id}/messages?status=failed", admin, project), ct),
            ["webhook_message.get"] = async (c, ct) => await WebhookMessageCaseAsync(c, (admin, project, id, message) => ProjectTestSupport.InProject(HttpMethod.Get,
                $"/v1/webhooks/{id}/messages/{message}", admin, project), ct),
            ["webhook_message.replay"] = async (c, ct) => await WebhookMessageCaseAsync(c, (admin, project, id, message) => ProjectTestSupport.InProject(HttpMethod.Post,
                $"/v1/webhooks/{id}/messages/{message}/replay", admin, project), ct),
            ["webhook.recover"] = async (c, ct) => await WebhookCaseAsync(c, (admin, project, id) => ProjectTestSupport.InProject(HttpMethod.Post, $"/v1/webhooks/{id}/recover", admin, project,
                new { since = "2026-01-01T00:00:00Z" }), ct),
            ["webhook.send_test"] = async (c, ct) => await WebhookCaseAsync(c, (admin, project, id) => ProjectTestSupport.InProject(HttpMethod.Post, $"/v1/webhooks/{id}/send_test", admin, project), ct),
            ["email_topic.list"] = async (c, ct) => await EmailCaseAsync(c, e => ProjectTestSupport.InProject(HttpMethod.Get, "/v1/email/topics", e.Admin, e.Project.Id), ct),
            ["email_topic.create"] = async (c, ct) => await EmailCaseAsync(c, e => ProjectTestSupport.InProject(HttpMethod.Post, "/v1/email/topics", e.Admin, e.Project.Id,
                new { key = "offers", name = "Offers", description = "Deals now and then." }), ct),
            ["email_topic.get"] = async (c, ct) => await EmailCaseAsync(c, e => ProjectTestSupport.InProject(HttpMethod.Get, "/v1/email/topics/news", e.Admin, e.Project.Id), ct),
            ["email_topic.update"] = async (c, ct) => await EmailCaseAsync(c, e => ProjectTestSupport.InProject(HttpMethod.Patch, "/v1/email/topics/news", e.Admin, e.Project.Id,
                new { description = (string?)null }), ct),
            ["email_topic.delete"] = async (c, ct) => await EmailCaseAsync(c, e => ProjectTestSupport.InProject(HttpMethod.Delete, "/v1/email/topics/news", e.Admin, e.Project.Id), ct),
            ["email_topic.list_subscribers"] = async (c, ct) => await EmailCaseAsync(c, e => ProjectTestSupport.InProject(HttpMethod.Get, "/v1/email/topics/news/subscribers", e.Admin, e.Project.Id), ct),
            ["email_topic.remove_subscriber"] = async (c, ct) => await EmailCaseAsync(c, e => ProjectTestSupport.InProject(HttpMethod.Delete,
                $"/v1/email/topics/news/subscribers/{e.User.UserId}", e.Admin, e.Project.Id), ct),
            ["email_subscription.list"] = async (c, ct) => await EmailCaseAsync(c, e => UserTestSupport.WithUser(HttpMethod.Get, "/v1/email/subscriptions", e.User.AccessToken, e.Project.Id), ct),
            ["email_subscription.subscribe"] = async (c, ct) => await EmailCaseAsync(c, e => UserTestSupport.WithUser(HttpMethod.Post, "/v1/email/subscriptions", e.User.AccessToken, e.Project.Id,
                new { topic = "tips" }), ct),
            ["email_subscription.unsubscribe"] = async (c, ct) => await EmailCaseAsync(c, e => UserTestSupport.WithUser(HttpMethod.Delete, "/v1/email/subscriptions/news", e.User.AccessToken, e.Project.Id), ct),
            ["email.send"] = async (c, ct) => await EmailCaseAsync(c, e => e.Project.Key(HttpMethod.Post, "/v1/emails",
                new { topic = "news", subject = "News from {{app_name}}", text = "Hi {{email}}.", html = "<p>Hi</p>", reply_to = "help@example.com" }), ct),
            ["email.list_sends"] = async (c, ct) => await EmailCaseAsync(c, e => e.Project.Key(HttpMethod.Get, "/v1/emails?limit=10"), ct),
            ["email.get_send"] = async (c, ct) => await EmailCaseAsync(c, e => e.Project.Key(HttpMethod.Get, $"/v1/emails/{e.Send}"), ct),
            ["email_send.create"] = async (c, ct) => await EmailCaseAsync(c, e => ProjectTestSupport.InProject(HttpMethod.Post, "/v1/email/sends", e.Admin, e.Project.Id,
                new { user_ids = new[] { e.User.UserId }, subject = "Your order", text = "It shipped." }), ct),
            ["email_send.list"] = async (c, ct) => await EmailCaseAsync(c, e => ProjectTestSupport.InProject(HttpMethod.Get, "/v1/email/sends", e.Admin, e.Project.Id), ct),
            ["email_send.get"] = async (c, ct) => await EmailCaseAsync(c, e => ProjectTestSupport.InProject(HttpMethod.Get, $"/v1/email/sends/{e.Send}", e.Admin, e.Project.Id), ct),
            ["email.cancel_send"] = async (c, ct) => await EmailCaseAsync(c, e => e.Project.Key(HttpMethod.Post, $"/v1/emails/{e.Send}/cancel"), ct),
            ["email.list_messages"] = async (c, ct) => await EmailCaseAsync(c, e => e.Project.Key(HttpMethod.Get, $"/v1/emails/{e.Send}/messages?status=queued"), ct),
            ["email_send.cancel"] = async (c, ct) => await EmailCaseAsync(c, e => ProjectTestSupport.InProject(HttpMethod.Post, $"/v1/email/sends/{e.Send}/cancel", e.Admin,
                e.Project.Id), ct),
            ["template.list"] = async (c, ct) => await EmailCaseAsync(c, e => e.Project.Key(HttpMethod.Get, "/v1/templates?limit=10"), ct),
            ["template.create"] = async (c, ct) => await EmailCaseAsync(c, e => e.Project.Key(HttpMethod.Post, "/v1/templates",
                new { key = "receipt", name = "Receipt", description = "After a purchase.", subject = "Receipt {{order_id}}", text = "Thanks.", html = "<p>Thanks.</p>" }), ct),
            ["template.get"] = async (c, ct) => await EmailCaseAsync(c, e => e.Project.Key(HttpMethod.Get, "/v1/templates/welcome"), ct),
            ["template.update"] = async (c, ct) => await EmailCaseAsync(c, e => e.Project.Key(HttpMethod.Patch, "/v1/templates/welcome",
                new { subject = "Welcome to {{app_name}}, {{first_name}}" }), ct),
            ["template.delete"] = async (c, ct) => await EmailCaseAsync(c, e => e.Project.Key(HttpMethod.Delete, "/v1/templates/welcome"), ct),
            ["email_template.list"] = async (c, ct) => await EmailCaseAsync(c, e => ProjectTestSupport.InProject(HttpMethod.Get, "/v1/email/templates", e.Admin, e.Project.Id), ct),
            ["email_template.create"] = async (c, ct) => await EmailCaseAsync(c, e => ProjectTestSupport.InProject(HttpMethod.Post, "/v1/email/templates", e.Admin, e.Project.Id,
                new { key = "receipt", name = "Receipt", subject = "Receipt", text = "Thanks." }), ct),
            ["email_template.get"] = async (c, ct) => await EmailCaseAsync(c, e => ProjectTestSupport.InProject(HttpMethod.Get, "/v1/email/templates/welcome", e.Admin, e.Project.Id), ct),
            ["email_template.update"] = async (c, ct) => await EmailCaseAsync(c, e => ProjectTestSupport.InProject(HttpMethod.Patch, "/v1/email/templates/welcome", e.Admin,
                e.Project.Id, new { name = "Hello", description = (string?)null }), ct),
            ["email_template.delete"] = async (c, ct) => await EmailCaseAsync(c, e => ProjectTestSupport.InProject(HttpMethod.Delete, "/v1/email/templates/welcome", e.Admin,
                e.Project.Id), ct),
            ["email_template.test"] = async (c, ct) => await EmailCaseAsync(c, e =>
            {
                var request = ProjectTestSupport.InProject(HttpMethod.Post, "/v1/email/templates/welcome/test", e.Admin, e.Project.Id,
                    new { variables = new { first_name = "Ada" } });
                request.Headers.Add("Orvano-Dry-Run", "true");
                return request;
            }, ct),
            ["email_unsubscribe.get"] = async (c, ct) => await EmailCaseAsync(c, e => new HttpRequestMessage(HttpMethod.Get, $"/v1/email/unsubscribe?token={e.Token}"), ct),
            ["email_unsubscribe.confirm"] = async (c, ct) => await EmailCaseAsync(c, e => new HttpRequestMessage(HttpMethod.Post, $"/v1/email/unsubscribe?token={e.Token}")
            {
                Content = new FormUrlEncodedContent([new KeyValuePair<string, string>("List-Unsubscribe", "One-Click")]),
            }, ct),
            ["project_smtp_settings.get"] = async (c, ct) => await ProjectSmtpCaseAsync(c, HttpMethod.Get, "", null, ct),
            ["project_smtp_settings.update"] = async (c, ct) => await ProjectSmtpCaseAsync(c, HttpMethod.Patch, "", new { from_name = "Store Mail" }, ct),
            ["project_smtp_settings.delete"] = async (c, ct) => await ProjectSmtpCaseAsync(c, HttpMethod.Delete, "", null, ct),
            ["project_smtp_settings.test"] = async (c, ct) => await ProjectSmtpCaseAsync(c, HttpMethod.Post, "/test", null, ct, dryRun: true),
            ["account_email.list"] = AccountEmailCaseAsync,
            ["account.send_password_reset"] = async (c, ct) =>
            {
                await SaveSmtpCaseAsync(c, await c.AdminAsync(ct), ct);
                return await c.Client.PostAsJsonAsync("/v1/account/password/recovery", new { email = Email }, ct);
            },
            ["account.reset_password"] = async (c, ct) =>
            {
                await SaveSmtpCaseAsync(c, await c.AdminAsync(ct), ct);
                using (var recovered = await c.Client.PostAsJsonAsync("/v1/account/password/recovery", new { email = Email }, ct))
                {
                    recovered.EnsureSuccessStatusCode();
                }

                // Only the token's hash is stored, so the case gives the account's reset row a text it knows.
                var token = "orc_" + new string('7', 48);
                await using (var connection = await c.Factory.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(ct))
                await using (var update = new NpgsqlCommand("UPDATE auth.account_password_resets SET token_hash = $1", connection))
                {
                    update.Parameters.AddWithValue(UserTestSupport.Sha256(token));
                    Assert.Equal(1, await update.ExecuteNonQueryAsync(ct));
                }

                return await c.Client.PostAsJsonAsync("/v1/account/password/reset", new { token, password = "quiet harbor compass 17" }, ct);
            },
        };

    /// <summary>Lists two account email rows, one failed invite and one sent reset, so every field is checked (spec 0024).</summary>
    private static async Task<HttpResponseMessage> AccountEmailCaseAsync(ContractCaseContext c, CancellationToken ct)
    {
        var admin = await c.AdminAsync(ct);
        await using (var connection = await c.Factory.Services.GetRequiredService<Npgsql.NpgsqlDataSource>().OpenConnectionAsync(ct))
        await using (var insert = new Npgsql.NpgsqlCommand(
            "INSERT INTO email.account_messages (id, kind, to_address, account_id, invitation_id, status, attempts, error, created_at, updated_at, sent_at) VALUES " +
            "($1, 'invitation', 'grace@example.com', NULL, $2, 'failed', 1, '550 5.1.1 No such user', now(), now(), NULL), " +
            "($3, 'password_reset', 'ada@example.com', $4, NULL, 'sent', 1, NULL, now(), now(), now())", connection))
        {
            insert.Parameters.AddWithValue(Wire.Ids.EmailId.New().Value);
            insert.Parameters.AddWithValue(Wire.Ids.InvitationId.New().Value);
            insert.Parameters.AddWithValue(Wire.Ids.EmailId.New().Value);
            insert.Parameters.AddWithValue(Wire.Ids.AccountId.New().Value);
            await insert.ExecuteNonQueryAsync(ct);
        }

        return await c.Client.SendAsync(Request(HttpMethod.Get, "/v1/email/account_messages", admin), ct);
    }

    /// <summary>Lists one failed email row, added as the app login under the project's wall, so every field is checked.</summary>
    private static Task<HttpResponseMessage> DbCaseAsync(ContractCaseContext c, Func<TestSession, string, HttpRequestMessage> request, CancellationToken ct) =>
        DbCaseAsync(c, (admin, project, _) => request(admin, project), ct);

    /// <summary>A project with <c>posts</c> applied and a second migration planned, then the case's call.</summary>
    private static async Task<HttpResponseMessage> DocCaseAsync(ContractCaseContext c, string path, CancellationToken ct)
    {
        var admin = await c.AdminAsync(ct);
        var project = await c.Client.CreateProjectIdAsync(admin, "Docs", ct);
        return await c.Client.SendAsync(ProjectTestSupport.InProject(HttpMethod.Get, path, admin, project), ct);
    }

    private static async Task<HttpResponseMessage> DbCaseAsync(ContractCaseContext c, Func<TestSession, string, string, HttpRequestMessage> request, CancellationToken ct)
    {
        var admin = await c.AdminAsync(ct);
        var project = await c.Client.CreateProjectIdAsync(admin, "Store", ct);
        await c.Client.MigrateAsync(admin, project, DbTestSupport.CreateTable("posts"), DbTestSupport.AddColumn("posts", "title", "text", unique: true));
        var planned = await c.Client.PlannedAsync(admin, project, DbTestSupport.AddColumn("posts", "body", "text"));
        return await c.Client.SendAsync(request(admin, project, planned.GetProperty("id").GetString()!), ct);
    }

    /// <summary>
    /// The WebSocket upgrade (spec 0042): a plain GET goes through the checking client and must answer the contract's
    /// 426 problem; then a real upgrade signs in as a guest. A 101 has no HTTP body to check, so the case answers 101.
    /// </summary>
    private static async Task<HttpResponseMessage> RealtimeCaseAsync(ContractCaseContext c, CancellationToken ct)
    {
        var admin = await c.AdminAsync(ct);
        var project = await c.Client.CreateProjectIdAsync(admin, "Store", ct);
        using (var plain = await c.Client.GetAsync($"/v1/realtime?project={project}", ct))
        {
            Assert.Equal(HttpStatusCode.UpgradeRequired, plain.StatusCode);
        }

        await using var socket = await c.Factory.ConnectAsync(project);
        await socket.SendAsync(new { type = "auth" });
        await socket.ExpectAsync("ready");
        return new HttpResponseMessage(HttpStatusCode.SwitchingProtocols);
    }

    private static readonly string[] RoomUsers = ["users"];

    private static readonly string[] WebhookEvents = ["user.created"];

    /// <summary>A project with the room rule <c>chat</c>, then the case's call as the admin (spec 0044).</summary>
    private static async Task<HttpResponseMessage> WebhookCaseAsync(ContractCaseContext c, Func<TestSession, string, string, HttpRequestMessage> request, CancellationToken ct)
    {
        var admin = await c.AdminAsync(ct);
        var project = await c.Client.CreateProjectIdAsync(admin, "Hooked", ct);
        var created = await AuthTestSupport.JsonAsync(await c.Client.SendAsync(ProjectTestSupport.InProject(HttpMethod.Post, "/v1/webhooks", admin, project,
            new { url = "https://hooks.example.com/a", events = WebhookEvents }), ct), HttpStatusCode.Created, ct);
        return await c.Client.SendAsync(request(admin, project, created.GetProperty("id").GetString()!), ct);
    }

    /// <summary>A webhook on a closed loopback port with one test message that failed, then the call (spec 0058).</summary>
    private static async Task<HttpResponseMessage> WebhookMessageCaseAsync(ContractCaseContext c, Func<TestSession, string, string, string, HttpRequestMessage> request, CancellationToken ct)
    {
        var admin = await c.AdminAsync(ct);
        var project = await c.Client.CreateProjectIdAsync(admin, "Logged", ct);
        var created = await AuthTestSupport.JsonAsync(await c.Client.SendAsync(ProjectTestSupport.InProject(HttpMethod.Post, "/v1/webhooks", admin, project,
            new { url = "http://127.0.0.1:9/hook", events = WebhookEvents }), ct), HttpStatusCode.Created, ct);
        var id = created.GetProperty("id").GetString()!;
        var test = await AuthTestSupport.JsonAsync(await c.Client.SendAsync(ProjectTestSupport.InProject(HttpMethod.Post, $"/v1/webhooks/{id}/send_test", admin, project), ct),
            HttpStatusCode.OK, ct);
        await c.Factory.Jobs().RunJobsOnceAsync(ct);
        return await c.Client.SendAsync(request(admin, project, id, test.GetProperty("id").GetString()!), ct);
    }

    private static async Task<HttpResponseMessage> RoomRuleCaseAsync(ContractCaseContext c, Func<TestSession, string, HttpRequestMessage> request, CancellationToken ct)
    {
        var admin = await c.AdminAsync(ct);
        var project = await c.Client.CreateProjectIdAsync(admin, "Rooms", ct);
        await AuthTestSupport.JsonAsync(await c.Client.SendAsync(ProjectTestSupport.InProject(HttpMethod.Post, "/v1/realtime/room_rules", admin, project,
            new { prefix = "chat", join = RoomUsers }), ct), HttpStatusCode.Created, ct);
        return await c.Client.SendAsync(request(admin, project), ct);
    }

    /// <summary>An inspector opened before a row is created, then a read that answers that row's event (spec 0050).</summary>
    private static async Task<HttpResponseMessage> InspectorCaseAsync(ContractCaseContext c, CancellationToken ct)
    {
        var admin = await c.AdminAsync(ct);
        var project = await c.Client.CreateProjectIdAsync(admin, "Inspected", ct);
        await c.Client.MigrateAsync(admin, project, DbTestSupport.CreateTable("posts"), DbTestSupport.AddColumn("posts", "title", "text"));
        var (_, key) = await c.Client.CreateKeyAsync(admin, project, ct, [Wire.Api.ApiScopes.DatabaseWrite]);
        var cursor = await c.Client.OpenInspectorAsync(admin, project);
        await AuthTestSupport.JsonAsync(await c.Client.SendAsync(KeyTestSupport.WithKey(HttpMethod.Post, "/v1/db/default/posts", key, project, new { title = "Seen" }), ct), HttpStatusCode.Created, ct);
        await c.Factory.Relay().RelayOnceAsync(ct);
        return await c.Client.SendAsync(InspectorTestSupport.ReadRequest(admin, project, cursor, "limit=10"), ct);
    }

    /// <summary>A project with <c>posts</c> and one row, then the case's call with a full scope key (client) or the admin (twins).</summary>
    private static async Task<HttpResponseMessage> RowCaseAsync(ContractCaseContext c, Func<string, string, string, HttpRequestMessage> request, CancellationToken ct)
    {
        var admin = await c.AdminAsync(ct);
        var project = await c.Client.CreateProjectIdAsync(admin, "Store", ct);
        await c.Client.MigrateAsync(admin, project, DbTestSupport.CreateTable("posts"), DbTestSupport.AddColumn("posts", "title", "text"));
        var (_, key) = await c.Client.CreateKeyAsync(admin, project, ct, [Wire.Api.ApiScopes.DatabaseRead, Wire.Api.ApiScopes.DatabaseWrite]);
        var created = await AuthTestSupport.JsonAsync(await c.Client.SendAsync(KeyTestSupport.WithKey(HttpMethod.Post, "/v1/db/default/posts", key, project, new { title = "First" }), ct), System.Net.HttpStatusCode.Created, ct);
        return await c.Client.SendAsync(request(key, project, created.GetProperty("id").GetString()!), ct);
    }

    private static async Task<HttpResponseMessage> RowTwinCaseAsync(ContractCaseContext c, Func<TestSession, string, string, HttpRequestMessage> request, CancellationToken ct)
    {
        var admin = await c.AdminAsync(ct);
        return await RowCaseAsync(c, (_, project, row) => request(admin, project, row), ct);
    }

    /// <summary>A project with the bucket <c>photos</c> holding one file, then the case's call with a storage key (client) or the admin (twins).</summary>
    private static async Task<HttpResponseMessage> StorageCaseAsync(ContractCaseContext c, Func<string, string, string, HttpRequestMessage> request, CancellationToken ct)
    {
        var admin = await c.AdminAsync(ct);
        var (project, key) = await c.Client.StorageProjectAsync(admin);
        var file = await c.Client.UploadAsync(key, project, StorageTestSupport.Png, name: "cat.png", metadata: "{\"alt\":\"a cat\"}");
        return await c.Client.SendAsync(request(key, project, file.GetProperty("id").GetString()!), ct);
    }

    /// <summary>A project with a Node function <c>hello</c> and one queued build (canceled first for a delete), then the case's call as the admin.</summary>
    /// <summary>
    /// A site <c>blog</c> with one deployment, promoted unless <paramref name="promote"/> is false; with
    /// <paramref name="twice"/> a second promoted deployment follows, so the site has a previous one. Then the case's call
    /// with the (first) deployment ID.
    /// </summary>
    private static async Task<HttpResponseMessage> SiteCaseAsync(ContractCaseContext c, Func<TestSession, string, string, HttpRequestMessage> request, CancellationToken ct,
        bool promote = true, bool twice = false)
    {
        var admin = await c.AdminAsync(ct);
        var project = await c.Client.CreateProjectIdAsync(admin, "Sites", ct);
        await c.Client.CreateSiteAsync(admin, project);
        var query = promote ? "?promote=true" : "";
        var deployment = (await c.Client.DeployAsync(admin, project, SitesTestSupport.SpaArchive(), query: query)).GetProperty("id").GetString()!;
        if (twice)
        {
            await c.Client.DeployAsync(admin, project, SitesTestSupport.SpaArchive("v2"), query: query);
        }

        return await c.Client.SendAsync(request(admin, project, deployment), ct);
    }

    private static async Task<HttpResponseMessage> DomainCaseAsync(ContractCaseContext c, Func<TestSession, string, HttpRequestMessage> request, CancellationToken ct)
    {
        var admin = await c.AdminAsync(ct);
        var project = await c.Client.CreateProjectIdAsync(admin, "Domains", ct);
        await c.Client.CreateSiteAsync(admin, project);
        await c.Client.AddDomainAsync(admin, project, "shop.example.test", new { site = "blog" });
        return await c.Client.SendAsync(request(admin, project), ct);
    }

    private static async Task<HttpResponseMessage> FunctionCaseAsync(ContractCaseContext c, Func<TestSession, string, string, HttpRequestMessage> request, CancellationToken ct,
        bool cancelFirst = false)
    {
        var admin = await c.AdminAsync(ct);
        var project = await c.Client.CreateProjectIdAsync(admin, "Functions", ct);
        await c.Client.CreateFunctionAsync(admin, project);
        var build = (await c.Client.UploadBuildAsync(admin, project, FunctionsTestSupport.NodeSource())).GetProperty("id").GetString()!;
        if (cancelFirst)
        {
            using var canceled = await c.Client.SendAsync(FunctionsTestSupport.Fn(HttpMethod.Post, $"/hello/builds/{build}/cancel", admin, project), ct);
            Assert.Equal(HttpStatusCode.OK, canceled.StatusCode);
        }

        return await c.Client.SendAsync(request(admin, project, build), ct);
    }

    /// <summary>
    /// A function <c>hello</c> whose build succeeded through the fake executor, made with <c>deploy=true</c> unless
    /// <paramref name="deploy"/> is false; with <paramref name="inactive"/> a second build's deployment replaces it, so
    /// the case's deployment is the inactive first one. Then the case's call with the build and deployment IDs.
    /// </summary>
    private static async Task<HttpResponseMessage> DeploymentCaseAsync(ContractCaseContext c, Func<TestSession, string, string, string?, HttpRequestMessage> request,
        CancellationToken ct, bool deploy = true, bool inactive = false)
    {
        var admin = await c.AdminAsync(ct);
        var project = await c.Client.CreateProjectIdAsync(admin, "Deployments", ct);
        await c.Client.CreateFunctionAsync(admin, project);
        async Task<JsonElement> BuildAsync()
        {
            using var upload = await c.Client.SendAsync(FunctionsTestSupport.Fn(HttpMethod.Post, $"/hello/builds?deploy={(deploy ? "true" : "false")}", admin, project,
                content: FunctionsTestSupport.SourceForm(FunctionsTestSupport.NodeSource())), ct);
            var queued = await AuthTestSupport.JsonAsync(upload, HttpStatusCode.Created, ct);
            await c.Factory.RunBuildsAsync();
            return await c.Client.BuildAsync(admin, project, queued.GetProperty("id").GetString()!);
        }

        var first = await BuildAsync();
        if (inactive)
        {
            await BuildAsync();
        }

        return await c.Client.SendAsync(request(admin, project, first.GetProperty("id").GetString()!,
            first.GetProperty("deployment_id").ValueKind == JsonValueKind.String ? first.GetProperty("deployment_id").GetString() : null), ct);
    }

    /// <summary>A deployed function open to nobody, a key holding <c>functions.write</c> and one run it made, then the case's call.</summary>
    private static async Task<HttpResponseMessage> RunCaseAsync(ContractCaseContext c, Func<TestSession, string, string, string, HttpRequestMessage> request,
        CancellationToken ct, Func<Task>? settle = null)
    {
        var admin = await c.AdminAsync(ct);
        var project = await c.Client.CreateProjectIdAsync(admin, "Runs", ct);
        await c.Client.CreateFunctionAsync(admin, project);
        using (var upload = await c.Client.SendAsync(FunctionsTestSupport.Fn(HttpMethod.Post, "/hello/builds?deploy=true", admin, project,
            content: FunctionsTestSupport.SourceForm(FunctionsTestSupport.NodeSource())), ct))
        {
            Assert.Equal(HttpStatusCode.Created, upload.StatusCode);
        }

        await c.Factory.RunBuildsAsync();
        var (_, key) = await c.Client.CreateKeyAsync(admin, project, ct, [Orvano.Wire.Api.ApiScopes.FunctionsWrite], name: "Caller");
        using var first = await c.Client.SendAsync(new HttpRequestMessage(HttpMethod.Get, $"/fn/{project}/hello") { Headers = { { "Authorization", "Bearer " + key } } }, ct);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        if (settle is not null)
        {
            await settle();
        }

        return await c.Client.SendAsync(request(admin, project, key, first.Headers.GetValues("Orvano-Run").Single()), ct);
    }

    /// <summary>A project with the secret <c>STRIPE_KEY</c>, then the case's call as the admin.</summary>
    private static readonly string[] TriggerEvents = ["user.created"];

    /// <summary>A function <c>hello</c> with one event trigger on <c>user.created</c>, then the case's call with the trigger ID (spec 0064).</summary>
    private static async Task<HttpResponseMessage> TriggerCaseAsync(ContractCaseContext c, Func<TestSession, string, string, HttpRequestMessage> request, CancellationToken ct)
    {
        var admin = await c.AdminAsync(ct);
        var project = await c.Client.CreateProjectIdAsync(admin, "Triggers", ct);
        await c.Client.CreateFunctionAsync(admin, project);
        using var created = await c.Client.SendAsync(FunctionsTestSupport.Fn(HttpMethod.Post, "/hello/triggers", admin, project,
            new { kind = "event", events = TriggerEvents }), ct);
        var trigger = (await AuthTestSupport.JsonAsync(created, HttpStatusCode.Created, ct)).GetProperty("id").GetString()!;
        return await c.Client.SendAsync(request(admin, project, trigger), ct);
    }

    private const long GitHubInstallation = 7_701;
    private const string GitHubRepository = "acme/contract";

    /// <summary>The instance's GitHub App, made through the manifest flow against the stub, and the stub's repository.</summary>
    private static async Task<TestSession> GitHubAppAsync(ContractCaseContext c, CancellationToken ct)
    {
        var admin = await c.AdminAsync(ct);
        await GitHubTestSupport.CreateAppAsync(c.Client, admin, c.GitHubStub);
        var commit = GitHubStub.NewCommit();
        c.GitHubStub.AddRepository(GitHubRepository, 77_001, GitHubInstallation, "main", commit,
            GitHubStub.Archive(GitHubRepository, commit, ("functions/hello/package.json", """{"name":"hello"}"""), ("functions/hello/index.js", "export default () => 'hi';")));
        return admin;
    }

    private static async Task<HttpResponseMessage> GitHubAppCaseAsync(ContractCaseContext c, Func<TestSession, HttpRequestMessage> request, CancellationToken ct) =>
        await c.Client.SendAsync(request(await GitHubAppAsync(c, ct)), ct);

    /// <summary>An App, a function <c>hello</c> and, unless <paramref name="linked"/> is false, its link to the stub's repository.</summary>
    private static async Task<HttpResponseMessage> GitHubLinkCaseAsync(ContractCaseContext c, Func<TestSession, string, HttpRequestMessage> request, CancellationToken ct,
        bool linked = true)
    {
        var admin = await GitHubAppAsync(c, ct);
        var project = await c.Client.CreateProjectIdAsync(admin, "GitHub", ct);
        await c.Client.CreateFunctionAsync(admin, project);
        if (linked)
        {
            using var link = await c.Client.SendAsync(FunctionsTestSupport.Fn(HttpMethod.Post, "/hello/github", admin, project,
                new { repository = GitHubRepository, branch = "main", folder = "functions/hello" }), ct);
            Assert.Equal(HttpStatusCode.OK, link.StatusCode);
        }

        return await c.Client.SendAsync(request(admin, project), ct);
    }

    /// <summary>An App, a site <c>blog</c> and, unless <paramref name="linked"/> is false, its link to the stub's repository.</summary>
    private static async Task<HttpResponseMessage> SiteGitHubCaseAsync(ContractCaseContext c, Func<TestSession, string, HttpRequestMessage> request, CancellationToken ct,
        bool linked = true)
    {
        var admin = await GitHubAppAsync(c, ct);
        var project = await c.Client.CreateProjectIdAsync(admin, "Site GitHub", ct);
        await c.Client.CreateSiteAsync(admin, project);
        if (linked)
        {
            using var link = await c.Client.SendAsync(SitesTestSupport.Sites(HttpMethod.Post, "/blog/github", admin, project,
                new { repository = GitHubRepository, production_branch = "main", folder = "functions/hello" }), ct);
            Assert.Equal(HttpStatusCode.OK, link.StatusCode);
        }

        return await c.Client.SendAsync(request(admin, project), ct);
    }

    private static async Task<HttpResponseMessage> SecretCaseAsync(ContractCaseContext c, Func<TestSession, string, HttpRequestMessage> request, CancellationToken ct)
    {
        var admin = await c.AdminAsync(ct);
        var project = await c.Client.CreateProjectIdAsync(admin, "Secrets", ct);
        using var set = await c.Client.SendAsync(ProjectTestSupport.InProject(HttpMethod.Post, "/v1/secrets", admin, project, new { name = "STRIPE_KEY", value = "sk_test_contract" }), ct);
        Assert.Equal(HttpStatusCode.OK, set.StatusCode);
        return await c.Client.SendAsync(request(admin, project), ct);
    }

    private static async Task<HttpResponseMessage> StorageTwinCaseAsync(ContractCaseContext c, Func<TestSession, string, string, HttpRequestMessage> request, CancellationToken ct)
    {
        var admin = await c.AdminAsync(ct);
        return await StorageCaseAsync(c, (_, project, file) => request(admin, project, file), ct);
    }

    /// <summary>A storage project with an open 100 byte upload made by the key (client) or the admin (twins), then the case's call on it.</summary>
    private static async Task<HttpResponseMessage> UploadCaseAsync(ContractCaseContext c, Func<string, string, string, HttpRequestMessage> request, CancellationToken ct)
    {
        var admin = await c.AdminAsync(ct);
        var (project, key) = await c.Client.StorageProjectAsync(admin);
        var (location, _) = await c.Client.CreateUploadAsync(key, project, 100);
        return await c.Client.SendAsync(request(key, project, location), ct);
    }

    private static async Task<HttpResponseMessage> UploadTwinCaseAsync(ContractCaseContext c, Func<TestSession, string, string, HttpRequestMessage> request, CancellationToken ct)
    {
        var admin = await c.AdminAsync(ct);
        var (project, _) = await c.Client.StorageProjectAsync(admin);
        using var created = await c.Client.SendAsync(UploadTestSupport.CreateAsMember(admin, project, 100, UploadTestSupport.Metadata(("filename", "b.bin"))), ct);
        Assert.Equal(System.Net.HttpStatusCode.Created, created.StatusCode);
        return await c.Client.SendAsync(request(admin, project, created.Headers.Location!.OriginalString), ct);
    }

    private static HttpRequestMessage TwinAppend(TestSession admin, string project, string location)
    {
        var append = ProjectTestSupport.InProject(HttpMethod.Patch, location, admin, project).Tus();
        append.Headers.TryAddWithoutValidation("Upload-Offset", "0");
        append.Content = new ByteArrayContent(new byte[10]);
        append.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/offset+octet-stream");
        return append;
    }

    /// <summary>
    /// Spec 0054: a project with an email key, instance SMTP saved (nothing sends: test hosts run no jobs), a signed in
    /// user subscribed to the self service topic <c>news</c>, a second user, the server topic <c>tips</c>, one send to
    /// <c>news</c> and the user's unsubscribe token for it; then the case's call.
    /// </summary>
    private static async Task<HttpResponseMessage> EmailCaseAsync(ContractCaseContext c, Func<EmailCase, HttpRequestMessage> request, CancellationToken ct)
    {
        var admin = await c.AdminAsync(ct);
        var project = await c.Client.EmailProjectAsync(admin, null, ct);
        await c.Client.SaveSmtpAsync(admin, new { host = "smtp.example.com", port = 587, security = "starttls", from_address = "auth@example.com" }, ct);
        var user = await c.Client.SignedInUserAsync(project.Key, project.Id, ct, "ada@example.com");
        var other = await c.Client.CreateUserIdAsync(project.Key, project.Id, ct, "grace@example.com");
        var news = await c.Client.CreateTopicAsync(project, "news", ct);
        await c.Client.CreateTopicAsync(project, "tips", ct);
        await c.Client.AddSubscriberAsync(project, "news", user.UserId, ct);
        var send = await c.Client.SendEmailAsync(project, new { topic = "news", subject = "Hi", text = "Hi", send_at = DateTimeOffset.UtcNow.AddHours(1) }, ct);
        using (var template = await c.Client.SendAsync(project.Key(HttpMethod.Post, "/v1/templates",
            new { key = "welcome", name = "Welcome", subject = "Welcome to {{app_name}}", text = "Hi {{first_name}}." }), ct))
        {
            Assert.Equal(System.Net.HttpStatusCode.Created, template.StatusCode);
        }

        var token = c.Factory.UnsubscribeTokenFor(project.Id, news.GetProperty("id").GetString()!, user.UserId);
        return await c.Client.SendAsync(request(new EmailCase(admin, project, user, other, send.GetProperty("id").GetString()!, token)), ct);
    }

    /// <summary>What an email case's call may use.</summary>
    private sealed record EmailCase(TestSession Admin, EmailProject Project, TestUser User, string Other, string Send, string Token);

    private static async Task<HttpResponseMessage> ProjectSmtpCaseAsync(ContractCaseContext c, HttpMethod method, string path, object? json, CancellationToken ct, bool dryRun = false)
    {
        var admin = await c.AdminAsync(ct);
        var project = await c.Client.CreateProjectIdAsync(admin, "Store", ct);
        using (var saved = await c.Client.SendAsync(ProjectTestSupport.InProject(HttpMethod.Patch, "/v1/email/project_smtp", admin, project, new
        {
            host = "smtp.example.com",
            port = 587,
            security = "starttls",
            username = "mailer",
            password = "smtp-password",
            from_address = "store@example.com",
            from_name = "Store",
        }), ct))
        {
            saved.EnsureSuccessStatusCode();
        }

        var request = ProjectTestSupport.InProject(method, "/v1/email/project_smtp" + path, admin, project, json);
        if (dryRun)
        {
            request.Headers.Add("Orvano-Dry-Run", "true");
        }

        return await c.Client.SendAsync(request, ct);
    }

    private static async Task<HttpResponseMessage> EmailMessageCaseAsync(ContractCaseContext c, CancellationToken ct)
    {
        var admin = await c.AdminAsync(ct);
        var project = Wire.Ids.ProjectId.Parse(await c.Client.CreateProjectIdAsync(admin, "Store", ct), null);
        await using (var connection = await c.Factory.Services.GetRequiredService<Npgsql.NpgsqlDataSource>().OpenConnectionAsync(ct))
        await using (var transaction = await connection.BeginTransactionAsync(ct))
        {
            await using (var wall = new Npgsql.NpgsqlCommand("SELECT set_config('orvano.project_id', $1, true)", connection, transaction))
            {
                wall.Parameters.AddWithValue(project.Value.ToString());
                await wall.ExecuteNonQueryAsync(ct);
            }

            await using var insert = new Npgsql.NpgsqlCommand(
                "INSERT INTO email.messages (id, project_id, kind, to_address, user_id, status, attempts, error, created_at, updated_at) " +
                "VALUES ($1, $2, 'magic_link', 'ada@example.com', $3, 'failed', 1, '550 5.1.1 No such user', now(), now())", connection, transaction);
            insert.Parameters.AddWithValue(Wire.Ids.EmailId.New().Value);
            insert.Parameters.AddWithValue(project.Value);
            insert.Parameters.AddWithValue(Wire.Ids.UserId.New().Value);
            await insert.ExecuteNonQueryAsync(ct);
            await transaction.CommitAsync(ct);
        }

        return await c.Client.SendAsync(ProjectTestSupport.InProject(HttpMethod.Get, "/v1/email/messages", admin, project.ToString()), ct);
    }

    // A manual instance backup made in process through the runner, as the job would (spec 0092).
    private static async Task<Orvano.Wire.Ids.BackupId> BackupCaseAsync(ContractCaseContext c, CancellationToken ct)
    {
        using var scope = c.Factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<Orvano.Infrastructure.Tenancy.TenantContextHolder>().Set(Orvano.Wire.Actor.System);
        var id = Orvano.Wire.Ids.BackupId.New();
        var outcome = await scope.ServiceProvider.GetRequiredService<Orvano.Modules.Backups.Engine.BackupRunner>()
            .RunAsync(new Orvano.Modules.Backups.Engine.BackupRequest(id, Orvano.Modules.Backups.Persistence.BackupKinds.Manual, null, Queued: false, RequestedBy: null), ct);
        Assert.True(outcome.Succeeded, outcome.Run?.FailureReason);
        return id;
    }

    // A project backup of a new project, made in process through the runner (spec 0092).
    private static async Task<(TestSession Admin, string Project, Orvano.Wire.Ids.BackupId Id)> ProjectBackupCaseAsync(ContractCaseContext c, CancellationToken ct)
    {
        var admin = await c.AdminAsync(ct);
        var project = await c.Client.CreateProjectIdAsync(admin, "Backed", ct);
        using var scope = c.Factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<Orvano.Infrastructure.Tenancy.TenantContextHolder>().Set(Orvano.Wire.Actor.System);
        var id = Orvano.Wire.Ids.BackupId.New();
        var outcome = await scope.ServiceProvider.GetRequiredService<Orvano.Modules.Backups.Engine.BackupRunner>()
            .RunAsync(new Orvano.Modules.Backups.Engine.BackupRequest(id, Orvano.Modules.Backups.Persistence.BackupKinds.Project,
                Orvano.Wire.Ids.ProjectId.Parse(project, null), Queued: false, RequestedBy: null), ct);
        Assert.True(outcome.Succeeded, outcome.Run?.FailureReason);
        return (admin, project, id);
    }

    private static async Task<HttpResponseMessage> SmtpCaseAsync(ContractCaseContext c, HttpMethod method, string path, object? json, CancellationToken ct, bool dryRun = false)
    {
        var admin = await c.AdminAsync(ct);
        using (var saved = await c.Client.SendAsync(Request(HttpMethod.Patch, "/v1/email/smtp", admin, new
        {
            host = "smtp.example.com",
            port = 587,
            security = "starttls",
            username = "mailer",
            password = "smtp-password",
            from_address = "auth@example.com",
            from_name = "Acme",
        }), ct))
        {
            saved.EnsureSuccessStatusCode();
        }

        var request = Request(method, $"/v1/email/smtp{path}", admin, json);
        if (dryRun)
        {
            request.Headers.Add("Orvano-Dry-Run", "true");
        }

        return await c.Client.SendAsync(request, ct);
    }

    private static async Task<HttpResponseMessage> TemplateCaseAsync(ContractCaseContext c, HttpMethod method, string path, object? json, CancellationToken ct, bool customize = false, bool dryRun = false)
    {
        var admin = await c.AdminAsync(ct);
        var project = await c.Client.CreateProjectIdAsync(admin, "Store", ct);
        using (var saved = await c.Client.SendAsync(Request(HttpMethod.Patch, "/v1/email/smtp", admin, new
        {
            host = "smtp.example.com",
            port = 587,
            security = "starttls",
            from_address = "auth@example.com",
        }), ct))
        {
            saved.EnsureSuccessStatusCode();
        }

        if (customize)
        {
            using var edited = await c.Client.SendAsync(ProjectTestSupport.InProject(HttpMethod.Patch, "/v1/email/auth_templates/magic_link", admin, project, new { subject = "Sign in" }), ct);
            edited.EnsureSuccessStatusCode();
        }

        var request = ProjectTestSupport.InProject(method, "/v1/email/auth_templates" + path, admin, project, json);
        if (dryRun)
        {
            request.Headers.Add("Orvano-Dry-Run", "true");
        }

        return await c.Client.SendAsync(request, ct);
    }

    /// <summary>A project with one agent token, then the case's call (session, project, token ID, token).</summary>
    private static async Task<HttpResponseMessage> AgentTokenCaseAsync(ContractCaseContext c, Func<TestSession, string, string, string, HttpRequestMessage> request, CancellationToken ct)
    {
        var admin = await c.AdminAsync(ct);
        var project = await c.Client.CreateProjectIdAsync(admin, "Store", ct);
        var (body, token) = await c.Client.IssueAgentTokenAsync(admin, project, ct);
        return await c.Client.SendAsync(request(admin, project, body.GetProperty("id").GetString()!, token), ct);
    }

    private static readonly string[] DroppedTitle = ["posts.title"];

    // A project's failed call, flushed to the log, then explained (spec 0067).
    private static async Task<HttpResponseMessage> ExplainCaseAsync(ContractCaseContext c, CancellationToken ct)
    {
        var admin = await c.AdminAsync(ct);
        var project = await c.Client.CreateProjectIdAsync(admin, "Logs", ct);
        using var failed = await c.Client.SendAsync(ProjectTestSupport.InProject(HttpMethod.Get, "/v1/db/default/tables/missing/rows", admin, project), ct);
        var requestId = failed.Headers.GetValues(Orvano.Wire.Api.ApiHeaders.RequestId).Single();
        await c.Factory.FlushLogsAsync();
        return await c.Client.SendAsync(ProjectTestSupport.InProject(HttpMethod.Get, $"/v1/logs/requests/{requestId}", admin, project), ct);
    }

    // A project with a bucket photos and a function hello, then an agent asks to delete one of them (spec 0067).
    /// <summary>A project with a database key and the database <c>analytics</c> (spec 0094), then the case's call with the key or the admin.</summary>
    private static async Task<HttpResponseMessage> DatabaseCaseAsync(ContractCaseContext c, Func<string, TestSession, string, HttpRequestMessage> request, CancellationToken ct)
    {
        var admin = await c.AdminAsync(ct);
        var (project, key) = await c.Client.RowsProjectAsync(admin);
        await JsonAsync(await c.Client.SendAsync(UserTestSupport.WithUser(HttpMethod.Post, "/v1/databases", key, project, new { name = "analytics" }), ct), HttpStatusCode.Created, ct);
        return await c.Client.SendAsync(request(key, admin, project), ct);
    }

    private static async Task<HttpResponseMessage> DatabaseRequestDeleteCaseAsync(ContractCaseContext c, CancellationToken ct)
    {
        var admin = await c.AdminAsync(ct);
        var (project, key) = await c.Client.RowsProjectAsync(admin);
        await JsonAsync(await c.Client.SendAsync(UserTestSupport.WithUser(HttpMethod.Post, "/v1/databases", key, project, new { name = "analytics" }), ct), HttpStatusCode.Created, ct);
        var (_, token) = await c.Client.IssueAgentTokenAsync(admin, project, ct, scopes: [Orvano.Wire.Api.ApiScopes.DatabaseWrite]);
        return await c.Client.SendAsync(AgentTestSupport.AsAgent(HttpMethod.Post, "/v1/db/databases/analytics/request_delete", token, json: new { reason = "No longer used." }), ct);
    }

    private static async Task<HttpResponseMessage> DeleteRequestCaseAsync(ContractCaseContext c, string scope, string path, CancellationToken ct)
    {
        var admin = await c.AdminAsync(ct);
        var project = await c.Client.CreateProjectIdAsync(admin, "Deletes", ct);
        await c.Client.CreateBucketAsync(admin, project, new { name = "photos" });
        await c.Client.CreateFunctionAsync(admin, project);
        await c.Client.CreateSiteAsync(admin, project);
        var (_, token) = await c.Client.IssueAgentTokenAsync(admin, project, ct, scopes: [scope]);
        return await c.Client.SendAsync(AgentTestSupport.AsAgent(HttpMethod.Post, path, token, json: new { reason = "No longer used." }), ct);
    }

    // A project whose agent's drop waits on a pending approval (spec 0061).
    private static async Task<HttpResponseMessage> ApprovalCaseAsync(ContractCaseContext c, Func<TestSession, string, string, HttpRequestMessage> request, CancellationToken ct)
    {
        var admin = await c.AdminAsync(ct);
        var project = await c.Client.CreateProjectIdAsync(admin, "Store", ct);
        await c.Client.MigrateAsync(admin, project, DbTestSupport.CreateTable("posts"), DbTestSupport.AddColumn("posts", "title", "text"));
        var (_, token) = await c.Client.IssueAgentTokenAsync(admin, project, ct, scopes: ["database.read", "database.write"]);
        var plan = await JsonAsync(await c.Client.SendAsync(AgentTestSupport.AsAgent(HttpMethod.Post, "/v1/db/default/migrations", token,
            json: new { operations = new[] { DbTestSupport.Op("drop_column", "posts", new { column = "title" }) } }), ct), HttpStatusCode.Created, ct);
        var waits = await JsonAsync(await c.Client.SendAsync(AgentTestSupport.AsAgent(HttpMethod.Post, $"/v1/db/default/migrations/{plan.GetProperty("id").GetString()}/apply", token,
            json: new { confirm = DroppedTitle, reason = "The title is unused." }), ct), HttpStatusCode.OK, ct);
        return await c.Client.SendAsync(request(admin, project, waits.GetProperty("pending_approval").GetProperty("id").GetString()!), ct);
    }

    private static async Task<HttpResponseMessage> ApiKeyCaseAsync(ContractCaseContext c, HttpMethod method, string path, object? json, CancellationToken ct)
    {
        var admin = await c.AdminAsync(ct);
        var project = await c.Client.CreateProjectIdAsync(admin, "Store", ct);
        var (key, _) = await c.Client.CreateKeyAsync(admin, project, ct);
        var id = key.GetProperty("id").GetString()!;
        return await c.Client.SendAsync(ProjectTestSupport.InProject(method, "/v1/api_keys" + path.Replace("{id}", id, StringComparison.Ordinal), admin, project, json), ct);
    }

    // A project with the web platform of EmailLinkTestSupport.AppUrl and SMTP settings (never used: nothing sends).
    // A project with a web platform and the stub's Google client saved.
    private static async Task<string> OAuthCaseAsync(ContractCaseContext c, CancellationToken ct)
    {
        var admin = await c.AdminAsync(ct);
        var (project, _) = await c.Client.LinkProjectAsync(admin, null, ct);
        using (var saved = await c.Client.SendAsync(OAuthTestSupport.SaveGoogle(c.Stub, admin, project), ct))
        {
            saved.EnsureSuccessStatusCode();
        }

        return project;
    }

    private static async Task<HttpResponseMessage> SecuritySettingsCaseAsync(ContractCaseContext c, HttpMethod method, object? body, CancellationToken ct)
    {
        var admin = await c.AdminAsync(ct);
        var project = await c.Client.CreateProjectIdAsync(admin, "Store", ct);
        return await c.Client.SendAsync(ProjectTestSupport.InProject(method, "/v1/auth/security_settings", admin, project, body), ct);
    }

    private static async Task<HttpResponseMessage> OAuthProviderCaseAsync(ContractCaseContext c, HttpMethod method, string path, object? body, bool saved, CancellationToken ct)
    {
        var admin = await c.AdminAsync(ct);
        var project = await c.Client.CreateProjectIdAsync(admin, "Store", ct);
        if (saved)
        {
            using var save = await c.Client.SendAsync(ProjectTestSupport.InProject(HttpMethod.Patch, "/v1/oauth_providers/google", admin, project,
                new { client_id = "client.apps.example.com", client_secret = "google-secret" }), ct);
            save.EnsureSuccessStatusCode();
        }

        return await c.Client.SendAsync(ProjectTestSupport.InProject(method, "/v1/oauth_providers" + path, admin, project, body), ct);
    }

    private static async Task<string> LinkCaseAsync(ContractCaseContext c, CancellationToken ct)
    {
        var admin = await c.AdminAsync(ct);
        var (project, _) = await c.Client.LinkProjectAsync(admin, null, ct);
        await SaveSmtpCaseAsync(c, admin, ct);
        return project;
    }

    private static async Task SaveSmtpCaseAsync(ContractCaseContext c, TestSession admin, CancellationToken ct)
    {
        using (var saved = await c.Client.SendAsync(Request(HttpMethod.Patch, "/v1/email/smtp", admin, new
        {
            host = "smtp.example.com",
            port = 587,
            security = "starttls",
            username = "mailer",
            password = "smtp-password",
            from_address = "auth@example.com",
            from_name = "Acme",
        }), ct))
        {
            saved.EnsureSuccessStatusCode();
        }
    }

    // Only a token's hash is stored, so the case gives the project's one token of this kind a text it knows.
    private static async Task<string> KnownLinkTokenAsync(ContractCaseContext c, string project, string kind, CancellationToken ct)
    {
        var token = "ore_" + new string('7', 48);
        await using var connection = await c.Factory.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using (var wall = new NpgsqlCommand("SELECT set_config('orvano.project_id', $1, true)", connection, transaction))
        {
            wall.Parameters.AddWithValue(Wire.Ids.ProjectId.Parse(project, null).Value.ToString());
            await wall.ExecuteNonQueryAsync(ct);
        }

        await using (var update = new NpgsqlCommand("UPDATE auth.email_tokens SET token_hash = $1 WHERE kind = $2", connection, transaction))
        {
            update.Parameters.AddWithValue(UserTestSupport.Sha256(token));
            update.Parameters.AddWithValue(kind);
            Assert.Equal(1, await update.ExecuteNonQueryAsync(ct));
        }

        await transaction.CommitAsync(ct);
        return token;
    }

    // Spec 0021: the project's one sign in token of this kind gets a hash the case knows the text of.
    private static async Task KnownSignInTokenAsync(ContractCaseContext c, string project, string kind, byte[] hash, CancellationToken ct)
    {
        await using var connection = await c.Factory.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using (var wall = new NpgsqlCommand("SELECT set_config('orvano.project_id', $1, true)", connection, transaction))
        {
            wall.Parameters.AddWithValue(Wire.Ids.ProjectId.Parse(project, null).Value.ToString());
            await wall.ExecuteNonQueryAsync(ct);
        }

        await using (var update = new NpgsqlCommand("UPDATE auth.sign_in_tokens SET token_hash = $1 WHERE kind = $2", connection, transaction))
        {
            update.Parameters.AddWithValue(hash);
            update.Parameters.AddWithValue(kind);
            Assert.Equal(1, await update.ExecuteNonQueryAsync(ct));
        }

        await transaction.CommitAsync(ct);
    }

    private static async Task<HttpResponseMessage> AuthUserCaseAsync(ContractCaseContext c, HttpMethod method, Func<TestUser, string> path, object? body, CancellationToken ct)
    {
        var (project, _, user) = await SignedInCaseAsync(c, ct);
        return await c.Client.SendAsync(ProjectTestSupport.InProject(method, "/v1/auth/users" + path(user), await c.AdminAsync(ct), project, body), ct);
    }

    // A user who signed in with Google through the stub, and an email so the identity is not the last way in.
    private static async Task<(string Project, string Key, string User, string Identity)> IdentityCaseAsync(ContractCaseContext c, CancellationToken ct)
    {
        var project = await OAuthCaseAsync(c, ct);
        var (_, key) = await c.Client.CreateKeyAsync(await c.AdminAsync(ct), project, ct, [Orvano.Wire.Api.ApiScopes.AuthRead, Orvano.Wire.Api.ApiScopes.AuthWrite]);
        var tokens = await c.Client.SignInWithOAuthAsync(c.Stub, project, "google", ct);
        var user = tokens.GetProperty("user");
        return (project, key, user.GetProperty("id").GetString()!, user.GetProperty("identities")[0].GetProperty("id").GetString()!);
    }

    private static async Task<HttpResponseMessage> SignInMethodsCaseAsync(ContractCaseContext c, HttpMethod method, object? body, CancellationToken ct)
    {
        var admin = await c.AdminAsync(ct);
        var project = await c.Client.CreateProjectIdAsync(admin, "Store", ct);
        return await c.Client.SendAsync(ProjectTestSupport.InProject(method, "/v1/auth/sign_in_methods", admin, project, body), ct);
    }

    private static async Task<(string Project, string Key, TestUser User)> SignedInCaseAsync(ContractCaseContext c, CancellationToken ct)
    {
        var (project, key) = await c.Client.ProjectWithKeyAsync(await c.AdminAsync(ct), ct);
        return (project, key, await c.Client.SignedInUserAsync(key, project, ct));
    }

    private static async Task<HttpResponseMessage> SigningKeyCaseAsync(ContractCaseContext c, HttpMethod method, string path, object? json, CancellationToken ct)
    {
        var admin = await c.AdminAsync(ct);
        var (project, key) = await c.Client.ProjectWithKeyAsync(admin, ct);
        await c.Client.SignedInUserAsync(key, project, ct);
        string Current(System.Text.Json.JsonElement page) =>
            page.GetProperty("data").EnumerateArray().Single(k => k.GetProperty("status").GetString() == "current").GetProperty("id").GetString()!;
        using var listed = await c.Client.SendAsync(ProjectTestSupport.InProject(HttpMethod.Get, "/v1/signing_keys", admin, project), ct);
        var current = Current(await listed.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(ct));
        if (path.Contains("{retiring}", StringComparison.Ordinal))
        {
            using var rotated = await c.Client.SendAsync(ProjectTestSupport.InProject(HttpMethod.Post, "/v1/signing_keys", admin, project, new { }), ct);
            path = path.Replace("{retiring}", current, StringComparison.Ordinal);
        }

        return await c.Client.SendAsync(ProjectTestSupport.InProject(method, "/v1/signing_keys" + path.Replace("{id}", current, StringComparison.Ordinal), admin, project, json), ct);
    }

    private static async Task<HttpResponseMessage> PlatformCaseAsync(ContractCaseContext c, HttpMethod method, object? json, CancellationToken ct)
    {
        var admin = await c.AdminAsync(ct);
        var project = await c.Client.CreateProjectIdAsync(admin, "Store", ct);
        var platform = (await c.Client.CreatePlatformAsync(admin, project, "web", "https://app.example.com", ct)).GetProperty("id").GetString()!;
        return await c.Client.SendAsync(ProjectTestSupport.InProject(method, $"/v1/platforms/{platform}", admin, project, json), ct);
    }

    /// <summary>The repo root: the first parent of the test's base folder that holds <c>Orvano.slnx</c>.</summary>
    public static string RepoRoot { get; } = FindRepoRoot();

    /// <summary>The operation IDs of the committed <c>contract/openapi.json</c>, sorted.</summary>
    public static IReadOnlyList<string> CommittedOperationIds()
    {
        var document = JsonNode.Parse(File.ReadAllText(Path.Combine(RepoRoot, "contract", "openapi.json")))!.AsObject();
        return [.. (document["paths"] as JsonObject ?? [])
            .SelectMany(path => path.Value as JsonObject ?? [])
            .Select(operation => operation.Value?["operationId"]?.GetValue<string>())
            .OfType<string>()
            .Order(StringComparer.Ordinal)];
    }

    /// <summary>The coverage problems: operations with no case, and cases whose operation is gone.</summary>
    public static IReadOnlyList<string> Coverage(IEnumerable<string> operationIds, IEnumerable<string> cases)
    {
        var operations = operationIds.ToHashSet(StringComparer.Ordinal);
        var covered = cases.ToHashSet(StringComparer.Ordinal);
        return
        [
            .. operations.Where(o => !covered.Contains(o)).Order(StringComparer.Ordinal).Select(o => $"No contract case for '{o}'. Add one to ContractCases."),
            .. covered.Where(c => !operations.Contains(c)).Order(StringComparer.Ordinal).Select(c => $"The contract case for '{c}' is stale: the committed contract has no such operation."),
        ];
    }

    private static string FindRepoRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "Orvano.slnx")))
            {
                return folder.FullName;
            }
        }

        throw new InvalidOperationException("No folder above the test's base folder holds Orvano.slnx.");
    }
}
