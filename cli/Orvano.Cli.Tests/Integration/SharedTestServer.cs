namespace Orvano.Cli.Tests.Integration;

/// <summary>
/// The integration classes that share one <c>tools/Orvano.SdkTestServer</c> run one after the other, never at once:
/// the CLI suite searches the project's log stream for its own requests, which another class's load on the same project
/// can delay past the search (spec 0072). CI runs each class in its own step anyway.
/// </summary>
[CollectionDefinition(Name)]
public sealed class SharedTestServer
{
    public const string Name = "SDK test server";
}
