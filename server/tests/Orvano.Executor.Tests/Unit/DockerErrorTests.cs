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
