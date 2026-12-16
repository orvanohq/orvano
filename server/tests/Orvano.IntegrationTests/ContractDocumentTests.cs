using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Contract;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Paging;
using Orvano.Wire.Api;
using Orvano.Wire.Paging;
using static Orvano.IntegrationTests.ApiTestHost;

namespace Orvano.IntegrationTests;

/// <summary>The OpenAPI document: its shape, operations, schemas and lint (spec 0007, AC-3 to AC-8).</summary>
public sealed class ContractDocumentTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // ---- AC-3: the document --------------------------------------------------------------------------------------

    [Fact]
    public async Task The_real_host_holds_only_its_v1_endpoints_and_the_shared_parts()
    {
        await using var host = new OrvanoAppFactory(UnreachableDatabase);
        var document = await BuildAsync(host);

        Assert.Equal("Orvano API", document["info"]!["title"]!.GetValue<string>());
        Assert.Equal("v1", document["info"]!["version"]!.GetValue<string>());
        Assert.StartsWith("3.1", document["openapi"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("https://{instance}", document["servers"]![0]!["url"]!.GetValue<string>());
        Assert.Single(document["servers"]!.AsArray());
        var paths = document["paths"]!.AsObject().Select(p => p.Key).ToList();
        Assert.All(paths, path => Assert.StartsWith("/v1/", path, StringComparison.Ordinal));
        Assert.Equal(
            ["/v1/account", "/v1/account/cli_logins", "/v1/account/cli_logins/exchange", "/v1/account/cli_logins/{user_code}", "/v1/account/cli_logins/{user_code}/approve", "/v1/account/cli_logins/{user_code}/deny", "/v1/account/password/recovery", "/v1/account/password/reset", "/v1/account/session", "/v1/account/sessions", "/v1/agent_activity", "/v1/agent_authorization", "/v1/agent_authorization/approve", "/v1/agent_authorization/deny", "/v1/agent_token", "/v1/agent_token/audit_events", "/v1/agent_tokens", "/v1/agent_tokens/{agent_token_id}", "/v1/api_key", "/v1/api_keys", "/v1/api_keys/{api_key_id}", "/v1/api_keys/{api_key_id}/roll", "/v1/approvals", "/v1/approvals/count", "/v1/approvals/{approval_id}", "/v1/approvals/{approval_id}/approve", "/v1/approvals/{approval_id}/reject", "/v1/audit_events", "/v1/audit_events/{audit_event_id}", "/v1/auth/email/verification", "/v1/auth/email/verify", "/v1/auth/magic_link", "/v1/auth/magic_link/sign_in", "/v1/auth/oauth/sign_in",
            "/v1/auth/oauth/{provider}", "/v1/auth/oauth/{provider}/id_token", "/v1/auth/passcode", "/v1/auth/passcode/sign_in", "/v1/auth/password/change", "/v1/auth/password/recovery", "/v1/auth/password/reset", "/v1/auth/password/sign_in", "/v1/auth/password/sign_up", "/v1/auth/projects/{project_id}/jwks", "/v1/auth/security_settings", "/v1/auth/session", "/v1/auth/sessions", "/v1/auth/sessions/refresh", "/v1/auth/sign_in_methods", "/v1/auth/users", "/v1/auth/users/{user_id}", "/v1/auth/users/{user_id}/identities/{identity_id}", "/v1/auth/users/{user_id}/sessions", "/v1/auth/users/{user_id}/sessions/{session_id}", "/v1/backups", "/v1/backups/status", "/v1/backups/{backup_id}", "/v1/contract/errors", "/v1/contract/events", "/v1/contract/openapi", "/v1/databases", "/v1/databases/{database}", "/v1/db/backups", "/v1/db/backups/{backup_id}", "/v1/db/backups/{backup_id}/restore", "/v1/db/databases", "/v1/db/databases/{database}", "/v1/db/databases/{database}/request_delete", "/v1/db/restores/{restore_id}", "/v1/db/{database}/migrations", "/v1/db/{database}/migrations/{migration_id}", "/v1/db/{database}/migrations/{migration_id}/apply", "/v1/db/{database}/schema", "/v1/db/{database}/schema/stats", "/v1/db/{database}/sql", "/v1/db/{database}/tables/{table}", "/v1/db/{database}/tables/{table}/rows", "/v1/db/{database}/tables/{table}/rows/bulk", "/v1/db/{database}/tables/{table}/rows/count", "/v1/db/{database}/tables/{table}/rows/{row_id}", "/v1/db/{database}/tables/{table}/rules", "/v1/db/{database}/transactions", "/v1/db/{database}/types", "/v1/db/{database}/{table}", "/v1/db/{database}/{table}/bulk", "/v1/db/{database}/{table}/count", "/v1/db/{database}/{table}/{row_id}",
            "/v1/docs", "/v1/docs/page", "/v1/docs/search", "/v1/domains", "/v1/domains/{domain}", "/v1/domains/{domain}/verify", "/v1/email/account_messages", "/v1/email/auth_templates", "/v1/email/auth_templates/{kind}", "/v1/email/auth_templates/{kind}/test", "/v1/email/messages", "/v1/email/project_smtp", "/v1/email/project_smtp/test", "/v1/email/sends", "/v1/email/sends/{send_id}", "/v1/email/sends/{send_id}/cancel", "/v1/email/smtp", "/v1/email/smtp/test", "/v1/email/subscriptions", "/v1/email/subscriptions/{topic}", "/v1/email/templates", "/v1/email/templates/{key}", "/v1/email/templates/{key}/test", "/v1/email/topics", "/v1/email/topics/{topic}", "/v1/email/topics/{topic}/subscribers", "/v1/email/topics/{topic}/subscribers/{user_id}", "/v1/email/unsubscribe", "/v1/emails", "/v1/emails/{send_id}", "/v1/emails/{send_id}/cancel", "/v1/emails/{send_id}/messages", "/v1/function_runtimes", "/v1/functions", "/v1/functions/{function}", "/v1/functions/{function}/builds", "/v1/functions/{function}/builds/{build}", "/v1/functions/{function}/builds/{build}/cancel", "/v1/functions/{function}/builds/{build}/logs", "/v1/functions/{function}/deploy", "/v1/functions/{function}/deployments", "/v1/functions/{function}/deployments/{deployment}", "/v1/functions/{function}/deployments/{deployment}/activate", "/v1/functions/{function}/github", "/v1/functions/{function}/github/deploy", "/v1/functions/{function}/invoke", "/v1/functions/{function}/request_delete", "/v1/functions/{function}/runs", "/v1/functions/{function}/runs/{run}", "/v1/functions/{function}/test_invoke", "/v1/functions/{function}/triggers", "/v1/functions/{function}/triggers/{trigger}", "/v1/github/app", "/v1/github/app/deliveries", "/v1/github/app/manifest", "/v1/github/installations", "/v1/github/installations/{installation}/repositories", "/v1/invitation", "/v1/invitation/accept",
            "/v1/invitations", "/v1/invitations/{invitation_id}", "/v1/logs", "/v1/logs/requests/{request_id}", "/v1/mcp_setup", "/v1/members", "/v1/members/{member_id}", "/v1/oauth_providers", "/v1/oauth_providers/{provider}", "/v1/platforms", "/v1/platforms/{platform_id}", "/v1/project/overview", "/v1/projects", "/v1/projects/{project_id}", "/v1/realtime", "/v1/realtime/inspector", "/v1/realtime/inspector/events", "/v1/realtime/room_rules", "/v1/realtime/room_rules/{prefix}", "/v1/realtime/stats", "/v1/secrets", "/v1/secrets/{name}", "/v1/setup", "/v1/setup/checks", "/v1/setup/claim", "/v1/signing_keys", "/v1/signing_keys/{signing_key_id}", "/v1/sites", "/v1/sites/{site}", "/v1/sites/{site}/aliases", "/v1/sites/{site}/deploy", "/v1/sites/{site}/deployments", "/v1/sites/{site}/deployments/{deployment}", "/v1/sites/{site}/deployments/{deployment}/logs", "/v1/sites/{site}/deployments/{deployment}/promote", "/v1/sites/{site}/github", "/v1/sites/{site}/github/deploy", "/v1/sites/{site}/request_delete", "/v1/sites/{site}/rollback", "/v1/skills", "/v1/skills/{name}", "/v1/storage/buckets", "/v1/storage/buckets/{bucket}", "/v1/storage/buckets/{bucket}/browse", "/v1/storage/buckets/{bucket}/files", "/v1/storage/buckets/{bucket}/files/{file_id}", "/v1/storage/buckets/{bucket}/files/{file_id}/content", "/v1/storage/buckets/{bucket}/files/{file_id}/url", "/v1/storage/buckets/{bucket}/request_delete", "/v1/storage/buckets/{bucket}/uploads", "/v1/storage/buckets/{bucket}/uploads/{upload_id}", "/v1/storage/files/{project_id}/{bucket}/{file_id}", "/v1/storage/{bucket}/files", "/v1/storage/{bucket}/files/{file_id}", "/v1/storage/{bucket}/files/{file_id}/content", "/v1/storage/{bucket}/files/{file_id}/url", "/v1/storage/{bucket}/uploads", "/v1/storage/{bucket}/uploads/{upload_id}", "/v1/templates", "/v1/templates/{key}", "/v1/topics", "/v1/topics/{topic}", "/v1/topics/{topic}/subscribers", "/v1/topics/{topic}/subscribers/{user_id}", "/v1/updates/status", "/v1/usage", "/v1/usage/projects", "/v1/users", "/v1/users/{user_id}",
            "/v1/users/{user_id}/identities/{identity_id}", "/v1/users/{user_id}/sessions", "/v1/users/{user_id}/sessions/{session_id}", "/v1/webhooks", "/v1/webhooks/event_types", "/v1/webhooks/{webhook_id}",
            "/v1/webhooks/{webhook_id}/messages", "/v1/webhooks/{webhook_id}/messages/{message_id}", "/v1/webhooks/{webhook_id}/messages/{message_id}/replay",
            "/v1/webhooks/{webhook_id}/recover", "/v1/webhooks/{webhook_id}/rotate_secret", "/v1/webhooks/{webhook_id}/send_test"],
            paths);
        Assert.DoesNotContain(paths, p => p.Contains("healthz", StringComparison.Ordinal) || p.Contains("readyz", StringComparison.Ordinal) || p.Contains("console", StringComparison.Ordinal));
        foreach (var shared in ContractDocument.SharedSchemas)
        {
            Assert.NotNull(document["components"]!["schemas"]![shared]);
        }
    }

    // Spec 0010, AC-11: anonymous operations say security: []; management ones need the session cookie, and a change
    // made with it names the Orvano-Csrf header. Spec 0013: client and server ones need a bearer key and no CSRF header.
    [Fact]
    public async Task Anonymous_operations_need_no_credentials_and_secured_changes_carry_the_csrf_header()
    {
        await using var host = new OrvanoAppFactory(UnreachableDatabase);
        var document = await BuildAsync(host);

        var scheme = document["components"]!["securitySchemes"]!["session"]!;
        Assert.Equal(("apiKey", "cookie", "__Host-orvano_session"), (scheme["type"]!.GetValue<string>(), scheme["in"]!.GetValue<string>(), scheme["name"]!.GetValue<string>()));
        Assert.Equal(["agentToken", "bearer", "cliLogin", "session"], document["components"]!["securitySchemes"]!.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal));
        var bearer = document["components"]!["securitySchemes"]!["bearer"]!;
        Assert.Equal(("http", "bearer"), (bearer["type"]!.GetValue<string>(), bearer["scheme"]!.GetValue<string>()));
        // Spec 0031: a CLI login is a bearer token too, offered on every management operation a CLI login may call.
        var cliLogin = document["components"]!["securitySchemes"]!["cliLogin"]!;
        Assert.Equal(("http", "bearer"), (cliLogin["type"]!.GetValue<string>(), cliLogin["scheme"]!.GetValue<string>()));
        // Spec 0033: an agent token is a bearer token too, offered on every management operation an agent may call.
        var agentToken = document["components"]!["securitySchemes"]!["agentToken"]!;
        Assert.Equal(("http", "bearer"), (agentToken["type"]!.GetValue<string>(), agentToken["scheme"]!.GetValue<string>()));
        string[] agentOps = ["approval.get", "approval.list", "bucket.create", "bucket.get", "bucket.list", "bucket.request_delete", "bucket.update", "bucket_file.delete", "bucket_file.download", "bucket_file.get", "bucket_file.list", "bucket_file.replace", "bucket_file.sign_url", "bucket_file.update", "bucket_file.upload", "bucket_upload.append", "bucket_upload.cancel", "bucket_upload.create", "bucket_upload.get", "bucket_upload.head", "db_backup.create", "db_backup.get", "db_backup.list", "doc.get", "doc.list", "doc.search", "email_template.test", "function.create", "function.deploy", "function.get", "function.list", "function.request_delete", "function.update", "function_build.cancel", "function_build.create", "function_build.get", "function_build.list", "function_build.logs", "function_deployment.activate", "function_deployment.create", "function_deployment.get", "function_deployment.list", "function_github_link.deploy", "function_github_link.get", "function_github_link.set", "function_run.get", "function_run.list", "function_runtime.list", "function_trigger.create", "function_trigger.delete", "function_trigger.get", "function_trigger.list", "function_trigger.update", "log.explain", "log.list", "migration.apply", "migration.discard", "migration.get", "migration.list", "migration.plan", "project.get", "project.get_overview", "project_database.create", "project_database.get", "project_database.list", "project_database.request_delete", "project_usage.get", "realtime_stats.get", "room_rule.create", "room_rule.delete", "room_rule.get", "room_rule.list", "room_rule.update", "schema.get", "schema.stats", "schema.types", "secret.list", "secret.set", "sign_in_methods.get", "sign_in_methods.update", "site.create", "site.deploy", "site.get", "site.list", "site.request_delete", "site.rollback", "site_deployment.create", "site_deployment.get", "site_deployment.list", "site_deployment.logs", "site_deployment.promote", "skill.get", "skill.list", "table.get", "table.plan_rules", "table_row.count", "table_row.create", "table_row.create_many", "table_row.delete", "table_row.get", "table_row.list", "table_row.update", "webhook.create", "webhook.delete", "webhook.get", "webhook.list", "webhook.recover", "webhook.send_test", "webhook.update", "webhook_event_type.list", "webhook_message.get", "webhook_message.list", "webhook_message.replay"];
        string[] consoleOnly = ["account.delete_sessions", "account.update", "agent_authorization.approve", "agent_authorization.deny", "agent_authorization.get", "cli_login.approve", "cli_login.deny", "cli_login.get"];
        var csrf = document["components"]!["parameters"]!["Csrf"]!;
        Assert.Equal(("Orvano-Csrf", "header"), (csrf["name"]!.GetValue<string>(), csrf["in"]!.GetValue<string>()));

        var operations = document["paths"]!.AsObject()
            .SelectMany(path => path.Value!.AsObject().Select(op => (Id: op.Value!["operationId"]!.GetValue<string>(), Method: op.Key, Operation: op.Value!)))
            .ToDictionary(o => o.Id);
        Assert.All(operations.Values, o => Assert.Null(o.Operation["x-orvano-anonymous"]));
        Assert.DoesNotContain("x-orvano-anonymous", document.ToJsonString(), StringComparison.Ordinal);

        string[] anonymous = ["account.create_session", "account.reset_password", "account.send_password_reset", "auth.get_jwks", "auth.refresh_session", "auth.reset_password", "auth.send_magic_link", "auth.send_passcode", "auth.send_password_reset", "auth.sign_in_with_id_token", "auth.sign_in_with_magic_link", "auth.sign_in_with_oauth", "auth.sign_in_with_passcode", "auth.sign_in_with_password", "auth.sign_up_with_password", "auth.start_oauth", "auth.verify_email", "cli_login.exchange", "cli_login.start", "contract.get_errors", "contract.get_events", "contract.get_openapi", "email_unsubscribe.confirm", "email_unsubscribe.get", "file.serve", "invitation.accept", "invitation.preview", "realtime.connect", "setup.claim", "setup.get_status"];
        Assert.Equal(anonymous, operations.Values.Where(o => o.Operation["security"]!.AsArray().Count == 0).Select(o => o.Id).Order(StringComparer.Ordinal));
        foreach (var (id, method, operation) in operations.Values)
        {
            var security = operation["security"]!.AsArray();
            var parameters = (operation["parameters"] as JsonArray ?? []).Select(p => p!["$ref"]?.GetValue<string>()).ToList();
            var keyed = operation["x-orvano-sdk"]!["surface"]!.GetValue<string>() is "client" or "server";
            var expectCsrf = !anonymous.Contains(id) && !keyed && method is "post" or "patch" or "delete";
            if (!anonymous.Contains(id))
            {
                // Spec 0030: an operation that allows guests offers no credential as well (the row endpoints, spec 0032, and
                // the client file endpoints, spec 0041, and the client resumable uploads, spec 0045).
                var guests = id.StartsWith("row.", StringComparison.Ordinal) || id.StartsWith("file.", StringComparison.Ordinal) || id.StartsWith("upload.", StringComparison.Ordinal)
                    || id == "function.invoke";
                Assert.Equal(guests ? """[{},{"bearer":[]}]""" : keyed ? """[{"bearer":[]}]""" : consoleOnly.Contains(id) ? """[{"session":[]}]""" : agentOps.Contains(id) ? """[{"session":[]},{"cliLogin":[]},{"agentToken":[]}]""" : """[{"session":[]},{"cliLogin":[]}]""", security.ToJsonString());
            }

            Assert.True(expectCsrf == parameters.Contains("#/components/parameters/Csrf"), $"{id}: Orvano-Csrf expected {expectCsrf}");
        }

        Assert.Equal(["account.delete_session", "account.delete_sessions", "account.update", "agent_authorization.approve", "agent_authorization.deny", "agent_token.create", "agent_token.revoke", "api_key.create", "api_key.revoke", "api_key.roll", "api_key.update", "approval.approve", "approval.reject", "auth_template.reset", "auth_template.test", "auth_template.update", "auth_user.delete", "auth_user.delete_identity", "auth_user.end_session", "auth_user.end_sessions", "auth_user.update",
            "backup.create", "bucket.create", "bucket.delete", "bucket.request_delete", "bucket.update", "bucket_file.delete", "bucket_file.replace", "bucket_file.update", "bucket_file.upload", "bucket_upload.append", "bucket_upload.cancel", "bucket_upload.create", "cli_login.approve", "cli_login.deny", "db_backup.create", "db_backup.restore", "domain.create", "domain.delete", "domain.update", "domain.verify", "email_send.cancel", "email_send.create", "email_template.create", "email_template.delete", "email_template.test", "email_template.update", "email_topic.create", "email_topic.delete", "email_topic.remove_subscriber", "email_topic.update", "function.create", "function.delete", "function.deploy", "function.request_delete", "function.test_invoke", "function.update", "function_build.cancel", "function_build.create", "function_build.delete",
            "function_deployment.activate", "function_deployment.create", "function_deployment.delete", "function_github_link.delete", "function_github_link.deploy", "function_github_link.set", "function_trigger.create", "function_trigger.delete", "function_trigger.update", "github_app.delete", "github_app.start", "invitation.create", "invitation.revoke", "member.remove",
            "member.update", "migration.apply", "migration.discard", "migration.plan", "oauth_provider.delete", "oauth_provider.update", "platform.create", "platform.delete", "platform.update", "project.create", "project.delete", "project.update", "project_database.create", "project_database.delete", "project_database.request_delete", "project_smtp_settings.delete", "project_smtp_settings.test", "project_smtp_settings.update", "realtime_inspector.open", "room_rule.create", "room_rule.delete", "room_rule.update", "secret.delete", "secret.set", "security_settings.update", "sign_in_methods.update", "signing_key.revoke", "signing_key.rotate", "site.create", "site.delete", "site.deploy", "site.request_delete", "site.rollback", "site.update", "site_deployment.create", "site_deployment.promote", "site_github_link.delete", "site_github_link.deploy", "site_github_link.set", "smtp_settings.delete", "smtp_settings.test", "smtp_settings.update", "sql_query.run", "table.plan_rules", "table_row.create", "table_row.create_many", "table_row.delete", "table_row.update", "webhook.create", "webhook.delete", "webhook.recover", "webhook.rotate_secret", "webhook.send_test", "webhook.update", "webhook_message.replay"], operations.Values.Where(o => (o.Operation["parameters"] as JsonArray ?? []).Any(p => p!["$ref"]?.GetValue<string>() == "#/components/parameters/Csrf")).Select(o => o.Id).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Mapping_the_same_endpoints_in_another_order_gives_the_same_bytes()
    {
        static void First(RouteGroupBuilder v1) => v1.MapGet("/order_a", () => TypedResults.Ok(new OrderA("a"))).WithName("order.a").WithSummary("A.").WithSurface(ApiSurface.Client);
        static void Second(RouteGroupBuilder v1) => v1.MapPost("/order_b", (OrderB body) => TypedResults.Ok(body)).WithName("order.b").WithSummary("B.").WithSurface(ApiSurface.Server);

        await using var one = Create(UnreachableDatabase, withProbes: false, configureServices: s => s.AddV1Endpoints(First).AddV1Endpoints(Second));
        await using var two = Create(UnreachableDatabase, withProbes: false, configureServices: s => s.AddV1Endpoints(Second).AddV1Endpoints(First));

        Assert.Equal(ContractFiles.Json(await BuildAsync(one)), ContractFiles.Json(await BuildAsync(two)));
    }

    // ---- AC-4, AC-5, AC-6: operations ---------------------------------------------------------------------------

    [Fact]
    public async Task A_create_has_its_tag_hints_headers_parameters_and_responses()
    {
        await using var host = Create(UnreachableDatabase);
        var document = await BuildAsync(host);
        var create = document["paths"]!["/v1/test/widgets"]!["post"]!;

        Assert.Equal("test_widgets.create", create["operationId"]!.GetValue<string>());
        Assert.Equal("Create a widget.", create["summary"]!.GetValue<string>());
        Assert.Equal(["test_widgets"], create["tags"]!.AsArray().Select(t => t!.GetValue<string>()));
        var sdk = create["x-orvano-sdk"]!;
        Assert.Equal("test_widgets", sdk["group"]!.GetValue<string>());
        Assert.Equal("create", sdk["method"]!.GetValue<string>());
        Assert.Equal("management", sdk["surface"]!.GetValue<string>());
        Assert.Equal("none", sdk["pagination"]!.GetValue<string>());
        Assert.True(sdk["idempotency_key"]!.GetValue<bool>());
        Assert.True(sdk["dry_run"]!.GetValue<bool>());
        Assert.False(sdk["secret_response"]!.GetValue<bool>());

        var parameters = create["parameters"]!.AsArray().Select(p => p!["$ref"]!.GetValue<string>()).ToList();
        Assert.Contains("#/components/parameters/IdempotencyKey", parameters);
        Assert.Contains("#/components/parameters/DryRun", parameters);

        var created = create["responses"]!["201"]!;
        Assert.Equal("#/components/schemas/Widget", created["content"]!["application/json"]!["schema"]!["$ref"]!.GetValue<string>());
        foreach (var header in (string[])["Orvano-Request-Id", "RateLimit-Limit", "RateLimit-Remaining", "RateLimit-Reset", "Location", "Idempotency-Replayed"])
        {
            Assert.NotNull(created["headers"]![header]);
        }

        Assert.Equal("#/components/responses/Problem", create["responses"]!["default"]!["$ref"]!.GetValue<string>());
        Assert.Equal(["probe.name_taken"], create["x-orvano-errors"]!.AsArray().Select(c => c!.GetValue<string>()));
        var conflict = create["responses"]!["409"]!;
        Assert.Equal("probe.name_taken", conflict["description"]!.GetValue<string>());
        Assert.Equal("#/components/schemas/Problem", conflict["content"]!["application/problem+json"]!["schema"]!["$ref"]!.GetValue<string>());
        Assert.Equal(["201", "409", "default"], create["responses"]!.AsObject().Select(r => r.Key));

        var headers = document["components"]!["headers"]!;
        Assert.True(headers["Orvano-Request-Id"]!["required"]!.GetValue<bool>());
        Assert.True(headers["Location"]!["required"]!.GetValue<bool>());
        Assert.Null(headers["RateLimit-Limit"]!["required"]);
    }

    [Fact]
    public async Task A_list_is_paged_and_a_secret_is_marked()
    {
        await using var host = Create(UnreachableDatabase);
        var document = await BuildAsync(host);
        var list = document["paths"]!["/v1/test/rows"]!["get"]!;

        Assert.Equal("cursor", list["x-orvano-sdk"]!["pagination"]!.GetValue<string>());
        var parameters = list["parameters"]!.AsArray().Select(p => p!["$ref"]?.GetValue<string>() ?? p!["name"]!.GetValue<string>()).ToList();
        Assert.Contains("#/components/parameters/Limit", parameters);
        Assert.Contains("#/components/parameters/Cursor", parameters);
        Assert.DoesNotContain(parameters, p => p.Contains("page", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("#/components/schemas/RowItemPage", list["responses"]!["200"]!["content"]!["application/json"]!["schema"]!["$ref"]!.GetValue<string>());
        var limit = document["components"]!["parameters"]!["Limit"]!["schema"]!;
        Assert.Equal(1, limit["minimum"]!.GetValue<int>());
        Assert.Equal(200, limit["maximum"]!.GetValue<int>());
        Assert.Equal(50, limit["default"]!.GetValue<int>());

        Assert.True(document["paths"]!["/v1/test/secret"]!["post"]!["x-orvano-sdk"]!["secret_response"]!.GetValue<bool>());
        Assert.False(document["paths"]!["/v1/test/json"]!["get"]!["x-orvano-sdk"]!["idempotency_key"]!.GetValue<bool>());
        Assert.Null(document["paths"]!["/v1/test/json"]!["get"]!["parameters"]);
    }

    // ---- AC-7: schemas --------------------------------------------------------------------------------------------

    [Fact]
    public async Task Schemas_follow_the_wire_rules()
    {
        await using var host = Create(UnreachableDatabase);
        var schemas = (await BuildAsync(host))["components"]!["schemas"]!;

        Assert.Equal("^prj_[0-9a-hjkmnp-tv-z]{26}$", schemas["ProjectId"]!["pattern"]!.GetValue<string>());
        Assert.Equal("string", schemas["ProjectId"]!["type"]!.GetValue<string>());
        Assert.Equal("#/components/schemas/ProjectId", schemas["JsonSample"]!["properties"]!["project"]!["$ref"]!.GetValue<string>());
        Assert.Equal("date-time", schemas["JsonSample"]!["properties"]!["at"]!["format"]!.GetValue<string>());
        Assert.Equal("string", schemas["JsonSample"]!["properties"]!["at"]!["type"]!.GetValue<string>());
        Assert.Equal(["dark_blue"], schemas["SampleColor"]!["enum"]!.AsArray().Select(e => e!.GetValue<string>()));
        Assert.Contains("null", schemas["JsonSample"]!["properties"]!["note"]!["type"]!.AsArray().Select(t => t!.GetValue<string>()));

        var patch = schemas["WidgetPatch"]!;
        Assert.Null(patch["required"]);
        Assert.Equal("string", patch["properties"]!["name"]!["type"]!.GetValue<string>());
        Assert.Contains("null", patch["properties"]!["color"]!["type"]!.AsArray().Select(t => t!.GetValue<string>()));
        Assert.False(patch["additionalProperties"]!.GetValue<bool>());
        Assert.False(schemas["WidgetCreate"]!["additionalProperties"]!.GetValue<bool>());
        Assert.False(schemas["OrderAddress"]!["additionalProperties"]!.GetValue<bool>());

        Assert.Equal(["id", "name", "color", "size"], schemas["Widget"]!["required"]!.AsArray().Select(r => r!.GetValue<string>()));
        Assert.Equal(["data", "next_cursor"], schemas["RowItemPage"]!["required"]!.AsArray().Select(r => r!.GetValue<string>()));
        Assert.DoesNotContain("errors", schemas["Problem"]!["required"]!.AsArray().Select(r => r!.GetValue<string>()));
        Assert.Equal("#/components/schemas/FieldError", schemas["Problem"]!["properties"]!["errors"]!["items"]!["$ref"]!.GetValue<string>());
        Assert.Equal("#/components/schemas/RequestId", schemas["Problem"]!["properties"]!["request_id"]!["$ref"]!.GetValue<string>());
        Assert.DoesNotContain("x-orvano", (await BuildAsync(host)).ToJsonString().Replace("x-orvano-sdk", "", StringComparison.Ordinal).Replace("x-orvano-errors", "", StringComparison.Ordinal).Replace("x-orvano-role", "", StringComparison.Ordinal).Replace("x-orvano-agent-scope", "", StringComparison.Ordinal).Replace("x-orvano-scope", "", StringComparison.Ordinal).Replace("x-orvano-websocket", "", StringComparison.Ordinal).Replace("x-orvano-url", "", StringComparison.Ordinal).Replace("x-orvano-tus", "", StringComparison.Ordinal), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_xml_comment_never_becomes_a_description()
    {
        await using var host = Create(UnreachableDatabase);
        var schemas = (await BuildAsync(host))["components"]!["schemas"]!;

        // WidgetCreate carries an XML <summary> in ProbeEndpoints.cs.
        Assert.Null(schemas["WidgetCreate"]!["description"]);
    }

    // ---- AC-8: the endpoint rules and the lint ----------------------------------------------------------------

    public static TheoryData<string, string> BadEndpoints => new()
    {
        { "no_name", "needs an operation ID (WithName)." },
        { "bad_name", "the operation ID 'BadName' is not <group>.<method> in snake_case." },
        { "twice", "the operation ID 'bad.twice' is used twice." },
        { "no_summary", "needs a summary (WithSummary)." },
        { "page_without_answer", "takes PageRequest but does not answer Page<T>." },
        { "answer_without_page", "answers Page<T> but does not take PageRequest." },
        { "hidden", "is hidden from the contract (ExcludeFromDescription)." },
        { "no_success", "describes no success response." },
        { "unnamed_body", "has a body that is not a named type." },
        { "bare_error", "answers 404 without a problem body (return an ErrorDefinition's problem and declare it with WithErrors)." },
    };

    [Theory]
    [MemberData(nameof(BadEndpoints))]
    public async Task Each_bad_endpoint_gives_exactly_its_violation(string kind, string expected)
    {
        await using var host = Create(UnreachableDatabase, withProbes: false, configureServices: s => s.AddV1Endpoints(v1 => MapBad(v1, kind)));

        var violations = await ViolationsAsync(host);

        var single = Assert.Single(violations);
        Assert.EndsWith(expected, single, StringComparison.Ordinal);
        Assert.Contains("/v1/bad", single, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_real_host_gives_no_violation()
    {
        await using var host = new OrvanoAppFactory(UnreachableDatabase);

        Assert.Empty(await ViolationsAsync(host));
    }

    [Fact]
    public void A_reference_to_nothing_is_reported()
    {
        var document = JsonNode.Parse("""
            {"paths":{"/v1/x":{"get":{"responses":{"200":{"description":"OK","content":{"application/json":{"schema":{"$ref":"#/components/schemas/Gone"}}}}}}}},"components":{"schemas":{}}}
            """)!.AsObject();

        Assert.Equal(["GET /v1/x: refers to '#/components/schemas/Gone', which does not exist."], ContractLint.Check(document));
    }

    [Fact]
    public async Task Two_types_with_one_name_fail_naming_both()
    {
        await using var host = Create(UnreachableDatabase, withProbes: false, configureServices: s => s.AddV1Endpoints(v1 =>
        {
            v1.MapGet("/clash_a", () => TypedResults.Ok(new ClashA.Thing("a"))).WithName("clash.a").WithSummary("A.").WithSurface(ApiSurface.Client);
            v1.MapGet("/clash_b", () => TypedResults.Ok(new ClashB.Thing(1))).WithName("clash.b").WithSummary("B.").WithSurface(ApiSurface.Client);
        }));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => BuildAsync(host));

        Assert.Contains("Two types are both named 'Thing'", exception.Message, StringComparison.Ordinal);
        Assert.Contains(typeof(ClashA.Thing).FullName!, exception.Message, StringComparison.Ordinal);
        Assert.Contains(typeof(ClashB.Thing).FullName!, exception.Message, StringComparison.Ordinal);
    }

    // covers: spec 0030, AC-8 (a guest endpoint takes no credential or a bearer token)
    [Fact]
    public async Task A_guest_endpoint_takes_no_credential_or_a_bearer_and_names_the_project_header()
    {
        await using var host = Create(UnreachableDatabase, withProbes: false, configureServices: s => s.AddV1Endpoints(v1 =>
            v1.MapGet("/guest_rows", () => TypedResults.Ok(new OrderA("a"))).WithName("guest_rows.list").WithSummary("List rows.")
                .WithSurface(ApiSurface.Client).AllowsGuests().RequiresProject().RequiresScope(ApiScopes.DatabaseRead)));

        var operation = (await BuildAsync(host))["paths"]!["/v1/guest_rows"]!["get"]!.AsObject();

        Assert.Equal("""[{},{"bearer":[]}]""", operation["security"]!.ToJsonString());
        Assert.DoesNotContain(operation, p => p.Key.StartsWith("x-orvano-guests", StringComparison.Ordinal));
        Assert.Contains("#/components/parameters/Project", operation["parameters"]!.AsArray().Select(p => p!["$ref"]?.GetValue<string>()));
    }

    private static void MapBad(RouteGroupBuilder v1, string kind)
    {
        var ok = () => TypedResults.Ok(new OrderA("x"));
        switch (kind)
        {
            case "no_name":
                v1.MapGet("/bad", ok).WithSummary("S.").WithSurface(ApiSurface.Client);
                break;
            case "bad_name":
                v1.MapGet("/bad", ok).WithName("BadName").WithSummary("S.").WithSurface(ApiSurface.Client);
                break;
            case "twice":
                v1.MapGet("/bad", ok).WithName("bad.twice").WithSummary("S.").WithSurface(ApiSurface.Client);
                v1.MapGet("/bad_too", ok).WithName("bad.twice").WithSummary("S.").WithSurface(ApiSurface.Client);
                break;
            case "no_summary":
                v1.MapGet("/bad", ok).WithName("bad.get").WithSurface(ApiSurface.Client);
                break;
            case "page_without_answer":
                v1.MapGet("/bad", (PageRequest page) => TypedResults.Ok(new OrderA("x"))).WithName("bad.list").WithSummary("S.").WithSurface(ApiSurface.Client);
                break;
            case "answer_without_page":
                v1.MapGet("/bad", () => TypedResults.Ok(new Page<OrderA>([], null))).WithName("bad.list").WithSummary("S.").WithSurface(ApiSurface.Client);
                break;
            case "hidden":
                v1.MapGet("/bad", ok).WithSurface(ApiSurface.Client).ExcludeFromDescription();
                break;
            case "no_success":
                v1.MapGet("/bad", () => TypedResults.Redirect("/v1/elsewhere")).Produces(StatusCodes.Status302Found).WithName("bad.get").WithSummary("S.").WithSurface(ApiSurface.Client);
                break;
            case "bare_error":
                v1.MapGet("/bad", Results<Ok<OrderA>, NotFound> () => TypedResults.Ok(new OrderA("x"))).WithName("bad.get").WithSummary("S.").WithSurface(ApiSurface.Client);
                break;
            case "unnamed_body":
                v1.MapGet("/bad", () => TypedResults.Ok("text")).WithName("bad.get").WithSummary("S.").WithSurface(ApiSurface.Client);
                break;
        }
    }

    private static async Task<List<string>> ViolationsAsync(OrvanoAppFactory host)
    {
        var violations = new List<string>(EndpointConventionChecker.Check([host.Services.GetRequiredService<EndpointDataSource>()], allowHidden: false));
        violations.AddRange(ContractLint.Check(await BuildAsync(host)));
        return violations;
    }

    private static async Task<JsonObject> BuildAsync(OrvanoAppFactory host) =>
        (await host.Services.GetRequiredService<ContractBuilder>().BuildAsync(Cancel)).OpenApi;

    public sealed record OrderA(string Name);

    public sealed record OrderB(int Count);
}

public static class ClashA
{
    public sealed record Thing(string Name);
}

public static class ClashB
{
    public sealed record Thing(int Count);
}
