using Orvano.Executor.Tests.Support;
using Orvano.Wire.Ids;
using Orvano.Wire.Sandbox;
using static Orvano.Executor.Tests.Support.Calls;

namespace Orvano.Executor.Tests;

/// <summary>Cold starts in parallel across projects (spec 0053, AC-3 and AC-6).</summary>
[Collection(SandboxSuite.Name)]
[Trait("Sandbox", "docker")]
public sealed class ConcurrencyTests(SandboxEnvironment sandbox)
{
    [Fact]
    public async Task Twenty_parallel_cold_invocations_across_five_projects_get_distinct_subnets_and_addresses_and_all_answer()
    {
        var projects = Enumerable.Range(0, 5).Select(_ => ProjectId.New().ToString()).ToList();
        try
        {
            var images = new Dictionary<string, string>(StringComparer.Ordinal);
            // Build IDs are unique per build in production (orvano mints them), and the build container is named by it.
            for (var i = 0; i < projects.Count; i++)
            {
                images[projects[i]] = await sandbox.BuildProbeAsync(projects[i], $"parallel_{i}");
            }

            var calls = projects.SelectMany(project => Enumerable.Range(0, 4).Select(_ => sandbox.Client().InvokeAsync(
                sandbox.Invocation("/", projectId: project, imageId: images[project], key: NewKey(), limits: new SandboxLimits(128, 0.25, 15000, 4)),
                Cancel)));
            var results = await Task.WhenAll(calls);

            Assert.All(results, r => Assert.Equal((SandboxOutcome.Ok, true), (r.Outcome, r.ColdStart)));
            Assert.Equal(20, results.Select(r => r.SandboxId).Distinct(StringComparer.Ordinal).Count());

            var subnets = new List<string>();
            var addresses = new List<string>();
            foreach (var project in projects)
            {
                var network = await DockerCli.InspectAsync("--type", "network", $"orvano-sb-{SandboxEnvironment.Instance}-n-{project}");
                subnets.Add(network.GetProperty("IPAM").GetProperty("Config")[0].GetProperty("Subnet").GetString()!);
                addresses.AddRange(network.GetProperty("Containers").EnumerateObject()
                    .Select(c => c.Value.GetProperty("IPv4Address").GetString()!));
            }

            Assert.Equal(5, subnets.Distinct(StringComparer.Ordinal).Count());
            Assert.Equal(addresses.Count, addresses.Distinct(StringComparer.Ordinal).Count());
            Assert.True(addresses.Count >= 25, "four run containers and the executor on each of the five networks");
        }
        finally
        {
            foreach (var project in projects)
            {
                await sandbox.Client().ForgetProjectAsync(project, Cancel);
            }
        }
    }
}
