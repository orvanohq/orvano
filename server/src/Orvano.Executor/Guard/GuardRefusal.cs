namespace Orvano.Executor.Guard;

/// <summary>A request the guard does not pass on. <see cref="Field"/> names what was wrong, never its value.</summary>
internal sealed class GuardRefusal(string field) : Exception($"docker-guard refused the request: {field}")
{
    public string Field { get; } = field;
}
