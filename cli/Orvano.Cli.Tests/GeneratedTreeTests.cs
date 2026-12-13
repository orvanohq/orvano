using System.CommandLine;
using System.Diagnostics;
using Orvano.Cli.Core.Operations;
using Orvano.Cli.Tests.Support;

namespace Orvano.Cli.Tests;

/// <summary>The command tree with the generated commands in it (spec 0070, AC-2 to AC-4, AC-11, AC-24).</summary>
public sealed class GeneratedTreeTests : IDisposable
{
    private readonly TestCli _cli = new();

    public void Dispose() => _cli.Dispose();

    private RootCommand Root()
    {
        using var output = new StringWriter();
        return Cli.Build(_cli.Host(output, output));
    }

    private static Command? Find(Command root, IEnumerable<string> path)
    {
        var command = root;
        foreach (var word in path)
        {
            command = command.Subcommands.FirstOrDefault(c => c.Name == word);
            if (command is null)
            {
                return null;
            }
        }

        return command;
    }

    [Fact]
    public void Every_generated_operation_has_its_command_and_every_command_has_help()
    {
        var root = Root();
        Assert.NotEmpty(GeneratedOperations.All);
        foreach (var operation in GeneratedOperations.All)
        {
            var command = Find(root, operation.Command);
            Assert.True(command is not null, $"{operation.Id} has no command {operation.CommandPath}.");
            Assert.False(string.IsNullOrWhiteSpace(command.Description), operation.CommandPath);
            Assert.Equal(operation.Arguments.Select(a => a.Name), command.Arguments.Select(a => a.Name));
        }

        foreach (var path in CommandTree.Paths(root))
        {
            Assert.False(string.IsNullOrWhiteSpace(Find(root, path.Split(' '))!.Description), path);
        }
    }

    [Fact]
    public void The_hand_written_commands_the_map_names_exist()
    {
        var root = Root();
        foreach (var path in GeneratedOperations.HandwrittenPaths)
        {
            Assert.True(Find(root, path.Split(' ')) is not null, $"cli/commands.yaml names the hand written command {path}, which the CLI does not have.");
        }
    }

    [Fact]
    public void Ids_and_paths_are_unique_and_every_delete_confirms()
    {
        Assert.Equal(GeneratedOperations.All.Count, GeneratedOperations.All.Select(o => o.Id).Distinct().Count());
        Assert.Equal(GeneratedOperations.All.Count, GeneratedOperations.All.Select(o => o.CommandPath).Distinct().Count());
        Assert.All(GeneratedOperations.All.Where(o => o.Method == "DELETE"), o => Assert.True(o.Confirm, o.Id));
        Assert.All(GeneratedOperations.All.Where(o => o.Agent is not null), o => Assert.EndsWith("request_delete", o.Agent!.Id, StringComparison.Ordinal));
    }

    public static TheoryData<string> OperationIds() => [.. GeneratedOperations.All.Select(o => o.Id)];

    [Theory]
    [MemberData(nameof(OperationIds))]
    public async Task Every_generated_command_sends_its_method_and_path(string id)
    {
        var operation = GeneratedOperations.All.Single(o => o.Id == id);
        _cli.SignIn();
        _cli.Link();
        var path = operation.Path;
        var args = new List<string>(operation.Command);
        foreach (var argument in operation.Arguments)
        {
            var value = argument.Integer ? "12" : "a b/c";
            args.Add(value);
            path = path.Replace("{" + argument.Name + "}", Uri.EscapeDataString(value), StringComparison.Ordinal);
        }

        var query = new List<string>();
        foreach (var field in operation.Query.Where(f => f.Required))
        {
            var value = field.Kind switch
            {
                FieldKind.Integer => "3",
                FieldKind.Enum => field.Values[0],
                _ => "x",
            };
            args.AddRange(["--" + field.Flag, value]);
            query.Add(field.Name + "=" + Uri.EscapeDataString(value));
        }

        foreach (var field in (operation.Body ?? []).Where(f => f.Required && f.Kind == FieldKind.Secret))
        {
            File.WriteAllText(Path.Combine(_cli.Work, field.Flag), "secret");
            args.AddRange(["--" + field.Flag + "-file", field.Flag]);
        }

        if (operation.Confirm)
        {
            args.Add("--yes");
        }

        path += query.Count > 0 ? "?" + string.Join('&', query) : "";
        var method = new HttpMethod(operation.Method);
        var answer = operation.Table is not null ? """{"data":[],"next_cursor":null}""" : "{}";
        _cli.Api.On(method, path, 200, answer);

        var code = await _cli.RunAsync([.. args]);
        Assert.True(code == 0, $"orvano {string.Join(' ', args)}: {_cli.Error}");
        var sent = Assert.Single(_cli.Api.Requests);
        Assert.Equal(method, sent.Method);
        Assert.Equal(path, sent.Path);
        Assert.Equal(operation.NeedsProject ? TestCli.ProjectId : null, sent.Header("Orvano-Project"));
        Assert.Equal(operation.IsChange && operation.IdempotencyKey, sent.Header("Idempotency-Key") is not null);
        Assert.Equal(0, await _cli.RunAsync([.. operation.Command, "--help"]));
    }

    [Theory]
    [InlineData("projects", "list")]
    [InlineData("storage", "buckets", "create")]
    [InlineData("webhooks", "create")]
    public async Task A_generated_command_prints_its_help(params string[] path)
    {
        Assert.Equal(0, await _cli.RunAsync([.. path, "--help"]));
        Assert.Contains("Usage:", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("--json", _cli.Out, StringComparison.Ordinal);
        Assert.Empty(_cli.Api.Requests);
    }

    [Fact]
    public async Task Webhook_create_names_its_url_flag_endpoint_url()
    {
        Assert.Equal(0, await _cli.RunAsync("webhooks", "create", "--help"));
        Assert.Contains("--endpoint-url", _cli.Out, StringComparison.Ordinal);
    }

    [Fact]
    public void The_tree_builds_quickly()
    {
        Root();
        var clock = Stopwatch.StartNew();
        for (var i = 0; i < 10; i++)
        {
            Root();
        }

        // AC-24: the eager tree keeps --version under 50 ms; a JIT build in a test is slower than the AOT binary, so this guards an order of magnitude.
        Assert.InRange(clock.Elapsed.TotalMilliseconds / 10, 0, 50);
    }
}
