using System.Text.Json;
using Orvano.Executor.Docker;

namespace Orvano.Executor.Tests.Unit;

public sealed class DockerErrorTests
{
    [Fact]
    public void Docker_error_text_is_read_from_its_lowercase_message_field()
    {
        var error = JsonSerializer.Deserialize("""{"message":"container abc is not connected to network n"}""", DockerJsonContext.Default.DockerError);

        Assert.Equal("container abc is not connected to network n", error?.Message);
    }
}

public sealed class EngineVersionTests
{
    [Theory]
    [InlineData("25.0.5", "1.44", "1.24", true)]
    [InlineData("28.0.4+azure-1", "1.48", "1.24", true)]
    [InlineData("25.0.5-ce", "1.44", null, true)]
    [InlineData("25.0.4", "1.44", "1.24", false)]
    [InlineData("24.0.9", "1.43", "1.12", false)]
    [InlineData("27.1.0", "1.43", "1.24", false)]
    [InlineData("29.0.0", "1.52", "1.45", false)]
    [InlineData(null, "1.44", "1.24", false)]
    [InlineData("garbage", "1.44", "1.24", false)]
    public void Only_engine_25_0_5_or_newer_speaking_api_1_44_is_supported(string? engine, string? api, string? minApi, bool supported) =>
        Assert.Equal(supported, Orvano.Executor.Sandbox.DockerGate.IsSupported(engine, api, minApi));
}
