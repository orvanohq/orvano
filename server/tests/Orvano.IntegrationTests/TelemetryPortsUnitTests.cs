using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Orvano.Host.Telemetry;

namespace Orvano.IntegrationTests;

/// <summary>The metrics port's pure parts (spec 0093, AC-1, AC-2 and AC-4): the addresses, the ports and the scrape match.</summary>
public sealed class TelemetryPortsUnitTests
{
    [Theory]
    [InlineData(null, null, null, new[] { "http://localhost:5000" })]
    [InlineData("http://+:8080", null, null, new[] { "http://+:8080" })]
    [InlineData("http://+:8080;https://+:8443", "9000", null, new[] { "http://+:8080", "https://+:8443" })]
    [InlineData(null, "8080", "8443", new[] { "http://*:8080", "https://*:8443" })]
    public void The_main_addresses_are_what_the_host_would_bind(string? urls, string? httpPorts, string? httpsPorts, string[] expected) // covers: AC-1
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["urls"] = urls,
            ["http_ports"] = httpPorts,
            ["https_ports"] = httpsPorts,
        }).Build();

        Assert.Equal(expected, TelemetryPorts.MainAddresses(configuration));
    }

    [Fact]
    public void The_metrics_address_is_loopback_outside_a_container() // covers: AC-1
    {
        Assert.Equal("http://localhost:9464", TelemetryPorts.MetricsAddress(9464, inContainer: false));
        Assert.Equal("http://*:9464", TelemetryPorts.MetricsAddress(9464, inContainer: true));
    }

    [Fact]
    public void Ports_come_from_every_address_but_sockets_and_port_zero() // covers: AC-4
    {
        Assert.Equal([8080, 8443, 5000], TelemetryPorts.Ports(["http://+:8080", "https://[::]:8443", "http://localhost:5000", "http://unix:/tmp/orvano.sock", "http://127.0.0.1:0", "not an address"]));
    }

    [Theory]
    [InlineData(9464, "GET", "/metrics", true)]
    [InlineData(9464, "HEAD", "/metrics", false)]
    [InlineData(9464, "POST", "/metrics", false)]
    [InlineData(9464, "GET", "/metrics/", false)]
    [InlineData(9464, "GET", "/Metrics", false)]
    [InlineData(8080, "GET", "/metrics", false)]
    [InlineData(0, "GET", "/metrics", false)]
    public void Only_a_get_of_metrics_on_the_metrics_port_is_the_scrape(int localPort, string method, string path, bool scrape) // covers: AC-2
    {
        var context = new DefaultHttpContext();
        context.Connection.LocalPort = localPort;
        context.Request.Method = method;
        context.Request.Path = path;

        Assert.Equal(scrape, MetricsPort.IsScrape(context, 9464));
        Assert.Equal(localPort == 9464, MetricsPort.IsOn(context, 9464));
    }

    [Fact]
    public void An_in_memory_server_is_never_on_the_metrics_port() // covers: AC-2
    {
        var context = new DefaultHttpContext();
        Assert.False(MetricsPort.IsOn(context, 0));
    }
}
