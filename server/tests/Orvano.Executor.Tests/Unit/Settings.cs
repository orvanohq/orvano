using Microsoft.Extensions.Options;

namespace Orvano.Executor.Tests.Unit;

internal static class Settings
{
    public const string Token = "unit-test-token-0123456789abcdefghij";

    public static ExecutorSettings Make(Action<ExecutorSettings>? change = null)
    {
        var settings = new ExecutorSettings { Token = Token };
        settings.Sandbox.Instance = "unit";
        change?.Invoke(settings);
        return settings;
    }

    public static IOptions<ExecutorSettings> Options(Action<ExecutorSettings>? change = null) =>
        Microsoft.Extensions.Options.Options.Create(Make(change));
}
