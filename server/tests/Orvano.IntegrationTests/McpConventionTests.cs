using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Wire.Api;

namespace Orvano.IntegrationTests;

/// <summary>Where MCP marks may sit and the one route <c>/mcp</c> (spec 0035, AC-1 and AC-4).</summary>
public sealed class McpConventionTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private const string Description = "A probe tool that exists only to test where an MCP mark may sit.";

    // covers: AC-4
    [Fact]
    public async Task Every_mark_of_the_real_host_follows_the_rules_and_exactly_the_pinned_operations_are_tools()
    {
        await using var host = new OrvanoAppFactory(ApiTestHost.UnreachableDatabase);
        var sources = host.Services.GetRequiredService<IEnumerable<EndpointDataSource>>();
        Assert.Empty(McpCoverage.Check(sources));

        var tools = sources.SelectMany(s => s.Endpoints)
            .Select(e => (Mark: e.Metadata.GetMetadata<McpToolMetadata>(), Name: e.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName))
            .Where(e => e.Mark is not null)
            .Select(e => $"{e.Mark!.Name} {e.Name}")
            .Order(StringComparer.Ordinal);
        Assert.Equal(["activate_function_deployment function_deployment.activate", "apply_migration migration.apply", "configure_auth sign_in_methods.update", "create_bucket bucket.create", "create_database project_database.create", "create_database_backup db_backup.create",
            "create_email_template template.create", "create_function function.create", "create_function_trigger function_trigger.create", "create_room_rule room_rule.create",
            "create_site site.create", "create_test_user user.create", "create_webhook webhook.create", "delete_bucket bucket.request_delete", "delete_function function.request_delete",
            "delete_function_trigger function_trigger.delete", "delete_room_rule room_rule.delete", "delete_site site.request_delete", "deploy_function function.deploy",
            "deploy_function_github function_github_link.deploy", "deploy_site site.deploy", "describe_schema schema.get", "explain_error log.explain", "generate_types schema.types",
            "get_auth_config sign_in_methods.get", "get_deployment_status site_deployment.get", "get_doc doc.get", "get_function_build_logs function_build.logs", "get_function_github_link function_github_link.get",
            "get_function_logs function_run.get", "get_logs log.list", "get_project_overview project.get_overview", "get_project_usage project_usage.get", "get_realtime_stats realtime_stats.get",
            "get_site site.get", "get_site_build_logs site_deployment.logs", "get_skill skill.get", "insert_rows table_row.create_many", "invoke_function function.invoke",
            "link_function_github function_github_link.set", "list_buckets bucket.list", "list_database_backups db_backup.list", "list_databases project_database.list", "list_email_templates template.list", "list_files bucket_file.list", "list_function_builds function_build.list",
            "list_function_deployments function_deployment.list", "list_function_runs function_run.list", "list_function_runtimes function_runtime.list", "list_function_triggers function_trigger.list",
            "list_functions function.list", "list_pending_approvals approval.list", "list_room_rules room_rule.list", "list_secrets secret.list", "list_site_deployments site_deployment.list",
            "list_sites site.list", "list_users user.list", "list_webhook_messages webhook_message.list", "list_webhooks webhook.list", "plan_migration migration.plan",
            "promote_site_deployment site_deployment.promote", "query_rows table_row.list", "replay_webhook_message webhook_message.replay", "request_database_delete project_database.request_delete", "rollback_site site.rollback",
            "search_docs doc.search", "send_test_email email_template.test", "send_test_webhook webhook.send_test", "set_secret secret.set", "set_table_permissions table.plan_rules",
            "update_function_trigger function_trigger.update", "update_room_rule room_rule.update"], tools);
    }

    // covers: AC-4 (and AC-9 of spec 0067)
    [Fact]
    public async Task A_second_mark_an_anonymous_tool_and_a_tool_outside_v1_are_reported()
    {
        await using var bad = new OrvanoAppFactory(ApiTestHost.UnreachableDatabase, configureServices: s => s.AddV1Endpoints(v1 =>
        {
            var group = v1.MapGroup("/planted").WithSurface(ApiSurface.Management);
            group.MapGet("/twice", () => "x").RequiresRole(ApiRole.Viewer).RequiresProject().AllowsAgents()
                .McpTool("probe_one", "Probe", Description).McpTool("probe_two", "Probe", Description);
            group.MapGet("/open", () => "x").AllowAnonymous().McpTool("probe_open", "Probe", Description);
            group.MapGet("/fine", () => "x").RequiresRole(ApiRole.Viewer).RequiresProject().AllowsAgents().McpTool("probe_fine", "Probe", Description);
            group.MapPost("/withheld", () => "x").RequiresRole(ApiRole.Developer).RequiresProject().WithholdsSecretFromAgents();
        }));

        var violations = McpCoverage.Check(bad.Services.GetRequiredService<IEnumerable<EndpointDataSource>>());
        Assert.Contains(violations, v => v.StartsWith("GET /v1/planted/twice carries 2 MCP marks", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.StartsWith("GET /v1/planted/open is an MCP tool and anonymous", StringComparison.Ordinal));
        Assert.DoesNotContain(violations, v => v.Contains("/v1/planted/fine", StringComparison.Ordinal));
        // Spec 0067, AC-9: the withheld secret mark only beside a secret response.
        Assert.Contains(violations, v => v.StartsWith("POST /v1/planted/withheld withholds a secret from agents but has no secret response", StringComparison.Ordinal));
        Assert.Throws<ArgumentException>(() => new RouteGroupBuilderProbe().McpTool("Bad Name", "Probe", Description));
    }

    // covers: AC-1
    [Fact]
    public async Task Mcp_is_one_route_outside_v1_and_not_in_the_contract()
    {
        await using var host = new OrvanoAppFactory(ApiTestHost.UnreachableDatabase);
        var outside = host.Services.GetRequiredService<IEnumerable<EndpointDataSource>>().SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()
            .Select(e => "/" + (e.RoutePattern.RawText ?? "").Trim('/'))
            .Where(p => p.StartsWith(ApiPaths.Mcp, StringComparison.Ordinal))
            .Distinct()
            .ToList();
        Assert.Equal(["/mcp"], outside);
        Assert.True(ApiPaths.IsMcp(new PathString("/MCP/")));
        Assert.False(ApiPaths.IsMcp(new PathString("/mcp/x")));

        using var client = host.Client();
        var contract = await (await client.GetAsync(new Uri("/v1/contract/openapi", UriKind.Relative), Cancel)).Content.ReadAsStringAsync(Cancel);
        using var document = JsonDocument.Parse(contract);
        // `/v1/mcp_setup` (spec 0080) is an ordinary `/v1` read about the MCP server; the MCP route itself stays out.
        Assert.DoesNotContain(document.RootElement.GetProperty("paths").EnumerateObject(),
            p => p.Name == ApiPaths.Mcp || p.Name.StartsWith(ApiPaths.Mcp + "/", StringComparison.Ordinal));
        Assert.Contains(document.RootElement.GetProperty("paths").EnumerateObject(), p => p.Name == "/v1/mcp_setup");
    }

    private sealed class RouteGroupBuilderProbe : IEndpointConventionBuilder
    {
        public void Add(Action<EndpointBuilder> convention)
        {
        }
    }
}
