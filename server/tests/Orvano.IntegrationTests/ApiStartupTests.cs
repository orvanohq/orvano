using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using static Orvano.IntegrationTests.ApiTestHost;

namespace Orvano.IntegrationTests;

/// <summary>
/// What stops the host before it serves anything (spec 0006, AC-2 and AC-20), and the endpoint convention checker run
/// on real hosts (AC-8).
/// </summary>
public sealed class ApiStartupTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // ---- AC-20: settings ------------------------------------------------------------------------------------

    [Theory]
    [InlineData("Api:TrustedProxies:0", "banana", "Api:TrustedProxies:0")]
    [InlineData("Api:RateLimits:User", "0", "Api:RateLimits:User")]
    [InlineData("Api:DocsBaseUrl", "orvano.dev", "Api:DocsBaseUrl")]
    [InlineData("Api:DocsBaseUrl", "https://orvano.dev/", "Api:DocsBaseUrl")]
    [InlineData("Api:MaxJsonBodyBytes", "10", "Api:MaxJsonBodyBytes")]
    [InlineData("Api:ForwardLimit", "11", "Api:ForwardLimit")]
    [InlineData("Api:Idempotency:ClaimLock", "00:00:01", "Api:Idempotency:ClaimLock")]
    public async Task A_bad_setting_stops_startup_and_names_the_setting(string key, string value, string named)
    {
        await using var factory = Create(UnreachableDatabase, new Dictionary<string, string> { [key] = value }, withProbes: false);

        var failure = factory.StartupValidationFailure();

        Assert.NotNull(failure);
        Assert.Contains(failure.Failures, message => message.Contains(named, StringComparison.Ordinal));
    }

    [Fact]
    public async Task No_setting_is_required()
    {
        await using var factory = new OrvanoAppFactory(UnreachableDatabase);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/healthz", Cancel);

        Assert.True(response.IsSuccessStatusCode);
    }

    [Theory]
    [InlineData("Audit:QueryTimeout", "Audit__QueryTimeout=00:05:00")]
    [InlineData("Sites:BaseUrl", "Sites__BaseUrl=banana")] // read while the endpoints are mapped
    [InlineData("Jobs:ShutdownGrace", "Jobs__ShutdownGrace=not-a-duration")] // read while the host is built
    [InlineData("Telemetry:Prometheus:Port", "Telemetry__Prometheus__Enabled=true", "Telemetry__Prometheus__Port=abc")] // read before the build
    [InlineData("Telemetry:Prometheus:Port", "Telemetry__Prometheus__Enabled=true", "Telemetry__Prometheus__Port=5099", "ASPNETCORE_URLS=http://127.0.0.1:5099")]
    public async Task The_built_host_exits_1_soon_after_a_bad_setting(string named, params string[] settings)
    {
        // Left unhandled, the startup failure ends the process with SIGABRT (134 here), and as a container's PID 1 it
        // spins at full CPU instead (deploy/README.md says the container stops at once). Exit 1 within the deadline.
        var environment = new Dictionary<string, string?>
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Production",
            ["ASPNETCORE_URLS"] = "http://127.0.0.1:0",
            ["ConnectionStrings__orvano"] = UnreachableDatabase,
            ["Secrets__MasterKey"] = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)),
            ["Executor__BaseUrl"] = "http://127.0.0.1:1",
            ["Executor__Token"] = OrvanoAppFactory.TestExecutorToken,
            ["Api__PublicUrl"] = "http://localhost:3000",
        };
        foreach (var setting in settings)
        {
            var parts = setting.Split('=', 2);
            environment[parts[0]] = parts[1];
        }

        var (code, output, errors) = await BuiltHost.RunAsync([], environment, TimeSpan.FromSeconds(60), Cancel);

        Assert.True(code == 1, $"Exit {code}: {errors}");
        Assert.Contains(named, output + errors, StringComparison.Ordinal);
    }

    // ---- AC-2: the catalog --------------------------------------------------------------------------------------

    [Theory]
    [InlineData("route.not_found")]
    [InlineData("Probe.capital")]
    [InlineData("no_dot")]
    [InlineData("probe.")]
    public async Task A_repeated_or_malformed_code_stops_startup(string code)
    {
        await using var factory = Create(UnreachableDatabase, withProbes: false, configureServices: services =>
            services.AddErrors(new ErrorDefinition(code, 400, "Bad", "Sent when it is bad.", "Fix it.")));

        var exception = Record.Exception(() => factory.CreateClient());

        Assert.NotNull(exception);
        Assert.Contains(code, Flatten(exception), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_platform_codes_exist_with_their_statuses()
    {
        await using var factory = new OrvanoAppFactory(UnreachableDatabase);
        using var client = factory.CreateClient();
        var catalog = factory.Services.GetRequiredService<Orvano.Infrastructure.Api.Errors.ErrorCatalog>();

        var expected = new Dictionary<string, int>
        {
            ["request.invalid"] = 400,
            ["request.unknown_field"] = 400,
            ["request.validation_failed"] = 400,
            ["request.timeout"] = 408,
            ["request.too_large"] = 413,
            ["request.unsupported_media_type"] = 415,
            ["route.not_found"] = 404,
            ["route.method_not_allowed"] = 405,
            ["auth.required"] = 401,
            ["auth.forbidden"] = 403,
            ["auth.function_key_expired"] = 401,
            ["auth.function_key_invalid"] = 401,
            ["id.invalid"] = 400,
            ["id.wrong_type"] = 400,
            ["pagination.limit_invalid"] = 400,
            ["pagination.cursor_invalid"] = 400,
            ["idempotency.key_invalid"] = 400,
            ["idempotency.key_reused"] = 422,
            ["idempotency.in_progress"] = 409,
            ["idempotency.response_unavailable"] = 409,
            ["docs.page_not_found"] = 404,
            ["skills.skill_not_found"] = 404,
            ["dry_run.invalid"] = 400,
            ["rate_limit.exceeded"] = 429,
            ["service.unavailable"] = 503,
            ["internal.error"] = 500,
            ["console.not_built"] = 503,
            ["setup.token_invalid"] = 403,
            ["setup.already_claimed"] = 409,
            ["auth.invalid_credentials"] = 401,
            ["auth.sign_in_throttled"] = 429,
            ["auth.csrf_failed"] = 403,
            ["account.current_password_wrong"] = 403,
            ["account.email_not_configured"] = 409,
            ["account.reset_token_invalid"] = 400,
            ["auth.busy"] = 503,
            ["auth.https_required"] = 400,
            ["auth.id_token_invalid"] = 400,
            ["auth.role_required"] = 403,
            ["invitation.not_found"] = 404,
            ["logs.busy"] = 503,
            ["logs.range_too_wide"] = 422,
            ["logs.request_not_found"] = 404,
            ["logs.search_too_broad"] = 422,
            ["mcp.agent_token_required"] = 401,
            ["mcp.argument_invalid"] = 400,
            ["mcp.origin_forbidden"] = 403,
            ["mcp.result_too_large"] = 413,
            ["invitation.invalid"] = 404,
            ["invitation.expired"] = 410,
            ["invitation.email_taken"] = 409,
            ["member.not_found"] = 404,
            ["member.last_admin"] = 409,
            ["project.not_found"] = 404,
            ["project.name_taken"] = 409,
            ["project.required"] = 400,
            ["project.busy"] = 409,
            ["platform.not_found"] = 404,
            ["platform.identifier_taken"] = 409,
            ["platform.limit_reached"] = 409,
            ["auth.scope_required"] = 403,
            ["api_key.not_found"] = 404,
            ["api_key.limit_reached"] = 409,
            ["api_key.not_live"] = 409,
            ["api_key.already_rolled"] = 409,
            ["api_key.invalid"] = 401,
            ["api_key.revoked"] = 401,
            ["api_key.expired"] = 401,
            ["api_key.lookups_limited"] = 429,
            ["project.mismatch"] = 403,
            ["audit_event.not_found"] = 404,
            ["audit_event.query_timeout"] = 503,
            ["auth.token_invalid"] = 401,
            ["auth.token_expired"] = 401,
            ["auth.session_ended"] = 401,
            ["auth.token_lookups_limited"] = 429,
            ["auth.refresh_token_invalid"] = 401,
            ["auth.refresh_token_reused"] = 401,
            ["user.not_found"] = 404,
            ["user.email_taken"] = 409,
            ["signing_key.not_found"] = 404,
            ["signing_key.current"] = 409,
            ["signing_key.limit_reached"] = 409,
            ["email.smtp_not_configured"] = 409,
            ["email.send_failed"] = 502,
            ["email.template_not_found"] = 404,
            ["email.recipient_not_found"] = 422,
            ["email.send_limit_reached"] = 429,
            ["email.send_not_cancelable"] = 409,
            ["email.send_not_found"] = 404,
            ["email.subscriber_opted_out"] = 409,
            ["email.template_exists"] = 409,
            ["email.template_limit_reached"] = 409,
            ["email.topic_exists"] = 409,
            ["email.topic_limit_reached"] = 409,
            ["email.topic_not_found"] = 404,
            ["email.unsubscribe_link_invalid"] = 404,
            ["function.limit_reached"] = 409,
            ["function.name_taken"] = 409,
            ["function.not_found"] = 404,
            ["function.rebuilding"] = 503,
            ["function_build.active"] = 409,
            ["function_build.finished"] = 409,
            ["function_build.limit_reached"] = 409,
            ["function_build.not_found"] = 404,
            ["function_build.source_invalid"] = 422,
            ["function_build.source_too_large"] = 413,
            ["function_build.deployed"] = 409,
            ["function_deployment.not_found"] = 404,
            ["function_deployment.build_not_succeeded"] = 409,
            ["function_deployment.exists"] = 409,
            ["function_deployment.limit_reached"] = 409,
            ["function_deployment.active"] = 409,
            ["function_call.bad_answer"] = 502,
            ["function_call.body_too_large"] = 413,
            ["function_call.busy"] = 503,
            ["function_call.crashed"] = 502,
            ["function_call.depth_exceeded"] = 409,
            ["function_call.failed"] = 500,
            ["function_call.headers_too_large"] = 431,
            ["function_call.invalid_request"] = 400,
            ["function_call.not_deployed"] = 503,
            ["function_call.out_of_memory"] = 502,
            ["function_call.response_too_large"] = 502,
            ["function_call.secrets_unavailable"] = 500,
            ["function_call.start_failed"] = 502,
            ["function_call.timeout"] = 504,
            ["function_call.unavailable"] = 503,
            ["function_call.uri_too_long"] = 414,
            ["function_run.not_found"] = 404,
            ["function_trigger.cron_invalid"] = 422,
            ["function_trigger.event_pattern_invalid"] = 422,
            ["function_trigger.limit_reached"] = 409,
            ["function_trigger.not_found"] = 404,
            ["function_trigger.time_zone_invalid"] = 422,
            ["secret.not_found"] = 404,
            ["secret.name_reserved"] = 422,
            ["secret.limit_reached"] = 409,
            ["auth.email_token_invalid"] = 400,
            ["auth.passcode_invalid"] = 400,
            ["auth.email_not_configured"] = 409,
            ["auth.email_already_verified"] = 409,
            ["auth.current_password_wrong"] = 403,
            ["auth.password_not_set"] = 409,
            ["auth.rate_limited"] = 429,
            ["user.email_missing"] = 409,
            ["auth.oauth_provider_disabled"] = 409,
            ["auth.oauth_provider_unavailable"] = 503,
            ["auth.oauth_state_invalid"] = 400,
            ["auth.oauth_code_invalid"] = 400,
            ["auth.oauth_email_unverified"] = 403,
            ["auth.identity_conflict"] = 409,
            ["auth.oauth_no_account"] = 403,
            ["auth.oauth_cancelled"] = 400,
            ["auth.oauth_failed"] = 502,
            ["db.migration_invalid"] = 422,
            ["db.migration_not_found"] = 404,
            ["db.migration_not_planned"] = 409,
            ["db.migration_expired"] = 409,
            ["db.plan_stale"] = 409,
            ["db.apply_in_progress"] = 409,
            ["db.confirmation_required"] = 422,
            ["db.file_not_found"] = 422,
            ["db.migration_failed"] = 422,
            ["db.table_not_found"] = 404,
            ["db.limit_reached"] = 409,
            ["db.row_not_found"] = 404,
            ["db.column_not_found"] = 400,
            ["db.condition_failed"] = 409,
            ["db.permission_denied"] = 403,
            // Spec 0094, AC-28: the database codes.
            ["db.database_not_found"] = 404,
            ["db.database_exists"] = 409,
            ["db.database_busy"] = 409,
            ["db.database_protected"] = 409,
            ["db.relation_not_found"] = 422,
            ["db.unique_violation"] = 409,
            ["db.row_referenced"] = 409,
            ["db.row_locked"] = 409,
            ["db.query_timeout"] = 503,
            ["db.schema_changed"] = 409,
            ["db.sql_not_a_query"] = 422,
            ["db.sql_read_only"] = 422,
            ["db.sql_timeout"] = 422,
            ["db.sql_failed"] = 422,
            ["db.sql_busy"] = 429,
            ["db.sql_unavailable"] = 503,
            ["auth.user_blocked"] = 403,
            ["backup.not_found"] = 404,
            ["backup.in_progress"] = 409,
            ["backup.disabled"] = 409,
            ["backup.key_missing"] = 409,
            ["db_backup.schema_changed"] = 409,
            ["db_restore.not_found"] = 404,
            ["auth.method_disabled"] = 403,
            ["auth.sign_up_disabled"] = 403,
            ["user.identity_not_found"] = 404,
            ["user.last_sign_in_method"] = 409,
            ["user_session.not_found"] = 404,
            ["webhook.event_pattern_invalid"] = 422,
            ["webhook.limit_reached"] = 409,
            ["webhook.not_found"] = 404,
            ["webhook.url_invalid"] = 422,
            ["webhook.url_not_allowed"] = 422,
            ["webhook.backlog"] = 409,
            ["webhook.disabled"] = 409,
            ["webhook.test_limit_reached"] = 429,
            ["webhook_message.attempt_limit"] = 409,
            ["webhook_message.not_final"] = 409,
            ["webhook_message.not_found"] = 404,
            ["auth.cli_login_decided"] = 409,
            ["auth.cli_login_denied"] = 403,
            ["auth.cli_login_not_found"] = 404,
            ["auth.cli_login_pending"] = 409,
            ["auth.cli_login_slow_down"] = 429,
            ["auth.cli_login_throttled"] = 429,
            ["auth.cli_token_invalid"] = 401,
            ["agent_token.not_found"] = 404,
            ["agent_token.limit_reached"] = 409,
            ["agent_token.dry_run_only"] = 403,
            ["agent.approval_required"] = 403,
            // Spec 0063: the consent page's answers; spec 0097 adds changed.
            ["agent_authorization.changed"] = 409,
            ["agent_authorization.decided"] = 409,
            ["agent_authorization.not_found"] = 404,
            ["agent_token.invalid"] = 401,
            ["agent_token.revoked"] = 401,
            ["agent_token.expired"] = 401,
            ["agent_token.issuer_inactive"] = 401,
            ["agent_token.lookups_limited"] = 429,
            ["approval.not_found"] = 404,
            ["approval.decided"] = 409,
            ["approval.expired"] = 409,
            ["approval.stale"] = 409,
            ["approval.in_progress"] = 409,
            ["approval.limit_reached"] = 409,
            ["domain.invalid"] = 422,
            ["domain.reserved"] = 422,
            ["domain.already_added"] = 409,
            ["domain.limit_reached"] = 409,
            ["domain.target_not_found"] = 422,
            ["domain.not_found"] = 404,
            ["domain.verify_too_soon"] = 429,
            ["site.not_found"] = 404,
            ["site.name_taken"] = 409,
            ["site.name_reserved"] = 422,
            ["site.limit_reached"] = 409,
            ["site.env_invalid"] = 422,
            ["site.env_people_only"] = 403,
            ["site.no_previous_deployment"] = 409,
            ["site.rebuilding"] = 503,
            ["site.storage_limit_reached"] = 409,
            ["site_deployment.not_found"] = 404,
            ["site_deployment.archive_invalid"] = 422,
            ["site_deployment.archive_too_large"] = 413,
            ["site_deployment.fallback_not_found"] = 422,
            ["site_deployment.limit_reached"] = 409,
            ["site_deployment.build_limit_reached"] = 409,
            ["site_deployment.not_ready"] = 409,
            ["site_deployment.upload_busy"] = 429,
            ["site_github_link.not_found"] = 404,
            ["storage.bucket_not_found"] = 404,
            ["storage.bucket_exists"] = 409,
            ["storage.bucket_limit_reached"] = 409,
            ["storage.file_not_found"] = 404,
            ["storage.file_too_large"] = 413,
            ["storage.mime_type_not_allowed"] = 415,
            ["storage.upload_invalid"] = 400,
            ["storage.unavailable"] = 503,
            ["storage.permission_denied"] = 403,
            ["storage.url_expired"] = 403,
            ["storage.upload_not_found"] = 404,
            ["storage.upload_offset_mismatch"] = 409,
            ["storage.upload_finished"] = 409,
            ["storage.upload_limit_reached"] = 409,
            ["storage.upload_busy"] = 423,
            ["storage.tus_version_unsupported"] = 412,
            ["storage.upload_media_type"] = 415,
            ["storage.transform_unsupported"] = 422,
            ["storage.image_too_large"] = 422,
            ["storage.transform_busy"] = 503,
            ["realtime.auth_required"] = 401,
            ["realtime.channel_forbidden"] = 403,
            ["realtime.channel_gone"] = 404,
            ["realtime.channel_invalid"] = 400,
            ["realtime.channel_not_found"] = 404,
            ["realtime.connection_limit"] = 429,
            ["realtime.credential_revoked"] = 401,
            ["realtime.filter_invalid"] = 400,
            ["realtime.identity_changed"] = 403,
            ["realtime.inspector_busy"] = 503,
            ["realtime.inspector_cursor_invalid"] = 400,
            ["realtime.inspector_expired"] = 410,
            ["realtime.message_invalid"] = 400,
            ["realtime.payload_too_large"] = 413,
            ["realtime.project_gone"] = 404,
            ["realtime.protocol_unsupported"] = 400,
            ["realtime.rate_limited"] = 429,
            ["realtime.restarting"] = 503,
            ["realtime.resume_changed"] = 409,
            ["realtime.resume_expired"] = 410,
            ["realtime.resume_invalid"] = 400,
            ["realtime.resume_unavailable"] = 503,
            ["realtime.room_full"] = 409,
            ["realtime.room_rate_limited"] = 429,
            ["realtime.room_rule_exists"] = 409,
            ["realtime.room_rule_limit"] = 409,
            ["realtime.room_rule_not_found"] = 404,
            ["realtime.send_forbidden"] = 403,
            ["realtime.session_ended"] = 401,
            ["realtime.subscription_exists"] = 409,
            ["realtime.subscription_limit"] = 409,
            ["realtime.subscription_not_found"] = 404,
            ["realtime.token_expired"] = 401,
            ["realtime.too_slow"] = 429,
            ["realtime.upgrade_required"] = 426,

            // Spec 0066
            ["function_github_link.not_found"] = 404,
            ["github.app_exists"] = 409,
            ["github.app_not_configured"] = 409,
            ["github.branch_not_found"] = 422,
            ["github.delivery_failed"] = 500,
            ["github.delivery_invalid"] = 400,
            ["github.delivery_too_large"] = 413,
            ["github.installation_not_found"] = 404,
            ["github.public_url_unreachable"] = 409,
            ["github.rate_limited"] = 429,
            ["github.repository_not_found"] = 422,
            ["github.signature_invalid"] = 401,
            ["github.too_many_requests"] = 429,
            ["github.unavailable"] = 502,
        };

        Assert.Equal(expected.OrderBy(p => p.Key, StringComparer.Ordinal), catalog.All.Select(d => new KeyValuePair<string, int>(d.Code, d.Status)));
    }

    // ---- AC-8: endpoint conventions -----------------------------------------------------------------------------

    [Fact]
    public async Task The_real_host_and_the_test_host_follow_the_endpoint_conventions()
    {
        await using var real = new OrvanoAppFactory(UnreachableDatabase);
        await using var test = Create(UnreachableDatabase);
        using var realClient = real.CreateClient();
        using var testClient = test.CreateClient();

        Assert.Empty(EndpointConventionChecker.Check([real.Services.GetRequiredService<EndpointDataSource>()], allowHidden: false));
        Assert.Empty(EndpointConventionChecker.Check([test.Services.GetRequiredService<EndpointDataSource>()], allowHidden: true));
        Assert.Contains(test.Services.GetRequiredService<EndpointDataSource>().Endpoints, e => e.DisplayName?.Contains("/v1/test/", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task The_checker_catches_each_kind_of_bad_endpoint()
    {
        await using var bad = Create(UnreachableDatabase, withProbes: false, configureServices: services => services.AddV1Endpoints(v1 =>
        {
            v1.MapGet("/untagged", () => "x");
            v1.MapPut("/things", () => "x").WithSurface(ApiSurface.Server);
            v1.MapGet("/apiKeys", () => "x").WithSurface(ApiSurface.Server);
            v1.MapGet("/things/{thingId}", (string thingId) => thingId).WithSurface(ApiSurface.Server);
            v1.MapGet("/stamped", () => new Stamped(DateTime.UtcNow)).WithSurface(ApiSurface.Server);
            v1.MapDelete("/with_body", ([Microsoft.AspNetCore.Mvc.FromBody] Stamped body) => "x").WithSurface(ApiSurface.Server);
            v1.MapGet("/twice", () => "x").WithSurface(ApiSurface.Server).WithSurface(ApiSurface.Client);
        }));
        using var client = bad.CreateClient();

        var violations = EndpointConventionChecker.Check([bad.Services.GetRequiredService<EndpointDataSource>()], allowHidden: true);

        Assert.Contains(violations, v => v.Contains("/v1/untagged", StringComparison.Ordinal) && v.Contains("surface", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.Contains("uses PUT", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.Contains("'apiKeys'", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.Contains("'thingId'", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.Contains("DateTime", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.Contains("/v1/with_body", StringComparison.Ordinal) && v.Contains("no JSON body", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.Contains("/v1/twice", StringComparison.Ordinal) && v.Contains("has 2", StringComparison.Ordinal));
    }

    private static string Flatten(Exception exception)
    {
        var text = new System.Text.StringBuilder();
        for (var current = exception; current is not null; current = current.InnerException)
        {
            text.AppendLine(current.Message);
            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                {
                    text.AppendLine(Flatten(inner));
                }
            }
        }

        return text.ToString();
    }

    public sealed record Stamped(DateTime At);
}
