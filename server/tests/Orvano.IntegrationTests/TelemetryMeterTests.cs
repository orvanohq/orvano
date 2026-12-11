using System.Reflection;
using Microsoft.Extensions.Hosting;

namespace Orvano.IntegrationTests;

/// <summary>
/// Every meter Orvano creates is exported (review of spec 0013, AC-21): the <c>Orvano.Projects</c> meter once recorded
/// its counters inside the process only, because <c>AddServiceDefaults</c> did not name it. A meter's name lives in its
/// metrics class as <c>MeterName</c>; <c>MeterNameScanTests</c> keeps every meter on that constant.
/// </summary>
public sealed class TelemetryMeterTests
{
    [Fact]
    public void The_exported_meters_are_exactly_the_meters_the_code_declares()
    {
        var declared = OrvanoAssemblies()
            .SelectMany(assembly => assembly.GetTypes())
            .Select(type => type.GetField("MeterName", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
            .Where(field => field is { IsLiteral: true } && field.FieldType == typeof(string))
            .Select(field => (string)field!.GetRawConstantValue()!)
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.NotEmpty(declared);
        // The executor is its own process, which the host does not reference; Orvano.Executor.Tests checks its meter.
        Assert.Equal(declared, Extensions.OrvanoMeters.Where(m => m != "Orvano.Executor").Order(StringComparer.Ordinal));
    }

    // The host and every Orvano assembly it references, the modules included.
    private static IReadOnlyList<Assembly> OrvanoAssemblies()
    {
        var found = new Dictionary<string, Assembly>(StringComparer.Ordinal);
        var queue = new Queue<Assembly>([typeof(Program).Assembly]);
        while (queue.TryDequeue(out var assembly))
        {
            if (!found.TryAdd(assembly.GetName().Name!, assembly))
            {
                continue;
            }

            foreach (var reference in assembly.GetReferencedAssemblies().Where(r => r.Name?.StartsWith("Orvano.", StringComparison.Ordinal) == true))
            {
                queue.Enqueue(Assembly.Load(reference));
            }
        }

        return [.. found.Values];
    }
}
