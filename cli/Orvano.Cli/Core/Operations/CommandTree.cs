using System.CommandLine;

namespace Orvano.Cli.Core.Operations;

/// <summary>
/// Places the generated commands in the root's tree (spec 0070, AC-24): each at its path, under the hand written
/// command that already holds the path's prefix, or under a group command made from the map's help line.
/// </summary>
internal static class CommandTree
{
    /// <summary>Adds every generated command to <paramref name="root"/>; two commands at one path is a build error.</summary>
    public static void Add(RootCommand root, CliHost host, IReadOnlyList<OperationSpec> operations, IReadOnlyList<GroupSpec> groups)
    {
        var help = groups.ToDictionary(g => g.Path, g => g.Description, StringComparer.Ordinal);
        foreach (var operation in operations)
        {
            Command parent = root;
            for (var i = 0; i < operation.Command.Count - 1; i++)
            {
                var name = operation.Command[i];
                var next = parent.Subcommands.FirstOrDefault(c => c.Name == name);
                if (next is null)
                {
                    var path = string.Join(' ', operation.Command.Take(i + 1));
                    if (!help.TryGetValue(path, out var description))
                    {
                        throw new InvalidOperationException($"orvano {path} has no command and no help line (spec 0070).");
                    }

                    next = new Command(name, description);
                    parent.Add(next);
                }

                parent = next;
            }

            if (parent.Subcommands.Any(c => c.Name == operation.Command[^1]))
            {
                throw new InvalidOperationException($"orvano {operation.CommandPath} is both hand written and generated ({operation.Id}).");
            }

            parent.Add(OperationCommand.Create(operation, host));
        }
    }

    /// <summary>Every command path under <paramref name="root"/>, for the tree test.</summary>
    public static IEnumerable<string> Paths(Command root, string prefix = "")
    {
        foreach (var command in root.Subcommands)
        {
            var path = prefix.Length == 0 ? command.Name : prefix + " " + command.Name;
            yield return path;
            foreach (var child in Paths(command, path))
            {
                yield return child;
            }
        }
    }
}
