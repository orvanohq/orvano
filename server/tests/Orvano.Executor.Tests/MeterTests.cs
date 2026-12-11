using Microsoft.Extensions.Hosting;

namespace Orvano.Executor.Tests;

/// <summary>The executor's meter is exported like the host's (spec 0053, AC-14).</summary>
public sealed class MeterTests
{
    [Fact]
    public void The_executor_meter_is_exported() =>
        Assert.Contains(ExecutorMetrics.MeterName, Extensions.OrvanoMeters);
}
