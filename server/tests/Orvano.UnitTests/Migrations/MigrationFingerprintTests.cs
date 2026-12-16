using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Orvano.UnitTests.Migrations;

/// <summary>
/// A migration's ID is all the migration path rule (spec 0095, AC-7) sees, so a baseline generated again under the same
/// ID would slip past it. This test keeps the SHA-256 of each migration's generated SQL in <c>fingerprints.json</c> and
/// fails when a script changes while its ID stays: a rebuilt baseline must get a new ID (a new timestamp). A new ID adds
/// its line; set <c>ORVANO_UPDATE_FINGERPRINTS=1</c> and run the test again to write the file after such a change.
/// </summary>
public sealed class MigrationFingerprintTests
{
    private static readonly string FilePath = Path.Combine(RepoRoot(), "server", "tests", "Orvano.UnitTests", "Migrations", "fingerprints.json");

    [Fact]
    public void No_migration_script_changed_under_the_same_ID()
    {
        var current = Current();
        Assert.NotEmpty(current);
        var stored = File.Exists(FilePath)
            ? JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(File.ReadAllText(FilePath)) ?? []
            : [];

        if (Environment.GetEnvironmentVariable("ORVANO_UPDATE_FINGERPRINTS") == "1")
        {
            Write(current);
            return;
        }

        var changed = new List<string>();
        var missing = new List<string>();
        foreach (var (schema, migrations) in current)
        {
            foreach (var (id, hash) in migrations)
            {
                if (!stored.TryGetValue(schema, out var known) || !known.TryGetValue(id, out var storedHash))
                {
                    missing.Add($"{schema}/{id}");
                }
                else if (storedHash != hash)
                {
                    changed.Add($"{schema}/{id}");
                }
            }
        }

        Assert.True(changed.Count == 0,
            $"These migrations changed under the same ID: {string.Join(", ", changed)}. A rebuilt baseline needs a new ID (delete it and generate it again, server/AGENTS.md), so an upgrade sees baseline_changed instead of a database it cannot migrate.");
        Assert.True(missing.Count == 0,
            $"These migrations have no fingerprint yet: {string.Join(", ", missing)}. Run the test with ORVANO_UPDATE_FINGERPRINTS=1 and commit fingerprints.json.");
    }

    [Fact]
    public void Every_platform_schema_has_a_design_time_factory()
    {
        // Core plus the fourteen module schemas: a new module's schema needs its factory, or its baseline is unguarded.
        Assert.Contains("core", Current().Keys);
        Assert.Contains("backups", Current().Keys);
        Assert.True(Current().Count >= 15, string.Join(", ", Current().Keys));
    }

    private static SortedDictionary<string, SortedDictionary<string, string>> Current()
    {
        var result = new SortedDictionary<string, SortedDictionary<string, string>>(StringComparer.Ordinal);
        foreach (var factory in Factories())
        {
            using var context = factory();
            var schema = SchemaOf(context);
            var migrator = context.GetService<IMigrator>();
            var migrations = context.Database.GetMigrations().ToList();
            var hashes = new SortedDictionary<string, string>(StringComparer.Ordinal);
            var previous = Migration.InitialDatabase;
            foreach (var id in migrations)
            {
                var script = migrator.GenerateScript(previous, id).ReplaceLineEndings("\n");
                hashes[id] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(script)));
                previous = id;
            }

            result[schema] = hashes;
        }

        return result;
    }

    private static string SchemaOf(DbContext context)
    {
        var history = context.GetService<IHistoryRepository>();
        var property = history.GetType().GetProperty("TableSchema", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        return property?.GetValue(history) as string ?? context.Model.GetDefaultSchema() ?? context.GetType().Name;
    }

    private static IEnumerable<Func<DbContext>> Factories()
    {
        var assemblies = new[] { typeof(Orvano.Infrastructure.Core.EventCatalog).Assembly }
            .Concat(AppDomain.CurrentDomain.GetAssemblies())
            .Concat(typeof(MigrationFingerprintTests).Assembly.GetReferencedAssemblies()
                .Where(name => name.Name?.StartsWith("Orvano.", StringComparison.Ordinal) == true)
                .Select(Assembly.Load))
            .Where(assembly => assembly.GetName().Name?.StartsWith("Orvano.", StringComparison.Ordinal) == true)
            .Distinct();
        foreach (var type in assemblies.SelectMany(a => a.GetTypes()).Distinct())
        {
            var contract = type.GetInterfaces().FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IDesignTimeDbContextFactory<>));
            if (contract is null || type.IsAbstract)
            {
                continue;
            }

            yield return () => (DbContext)contract.GetMethod("CreateDbContext")!.Invoke(Activator.CreateInstance(type, nonPublic: true), [Array.Empty<string>()])!;
        }
    }

    private static void Write(SortedDictionary<string, SortedDictionary<string, string>> current)
    {
        var root = new JsonObject();
        foreach (var (schema, migrations) in current)
        {
            var entry = new JsonObject();
            foreach (var (id, hash) in migrations)
            {
                entry[id] = hash;
            }

            root[schema] = entry;
        }

        File.WriteAllText(FilePath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Orvano.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Orvano.slnx not found above the test folder.");
    }
}
