namespace Orvano.Sdk.Tests.Support;

/// <summary>Answers the fixture contract's operations give.</summary>
internal static class Samples
{
    public const string Widget = """
        {"id":"wdg_1","name":"Gear","status":"active","shape":"round","weight":1.5,"count":3,"archived":false,
         "created_at":"2026-12-01T10:00:00.000000Z","expires_at":null,"owner":{"id":"usr_1","name":null},
         "part_ids":["prt_1"],"label":"red","metadata":{"a":[1,2]},"dimensions":{"width":2,"height":3}}
        """;

    public static string Page(string? next) => $$"""{"data":[{{Widget}}],"next_cursor":{{(next is null ? "null" : $"\"{next}\"")}}}""";

    public const string DryRun = $$$"""{"dry_run":true,"status":201,"result":{{{Widget}}},"effects":{"events":[{"type":"widget.created","payload":{"id":"wdg_1"}}],"sql":[]}}""";
}
