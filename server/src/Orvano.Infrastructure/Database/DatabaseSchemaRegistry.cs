using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Orvano.Infrastructure.Database;

/// <summary>One schema registered through <c>AddOrvanoDbContext</c>, in registration order.</summary>
/// <param name="Schema">The schema the context owns.</param>
/// <param name="ContextType">The DbContext type.</param>
/// <param name="InsertOnlyTables">Tables the app login may only insert into.</param>
/// <param name="CreateForMigration">Builds the context on an owner connection, for startup step 4 only.</param>
/// <param name="StartupTask">The module's startup database task (step 6), or <see langword="null"/>.</param>
/// <param name="ReadOnlyTables">Tables the app login may only select from (spec 0008).</param>
/// <param name="Functions">Functions of the schema, by name, the app login may run (spec 0008).</param>
/// <param name="AppendOnlyTables">Tables the app login may insert into and read, never change (spec 0014).</param>
/// <param name="DeleteTables">Tables the app login may read, insert into and delete from, never update (spec 0065).</param>
internal sealed record DatabaseSchemaRegistration(
    string Schema,
    Type ContextType,
    IReadOnlyList<string> InsertOnlyTables,
    Func<IServiceProvider, NpgsqlConnection, DbContext> CreateForMigration,
    Func<IServiceProvider, CancellationToken, Task>? StartupTask,
    IReadOnlyList<string> ReadOnlyTables,
    IReadOnlyList<string> Functions,
    IReadOnlyList<string> AppendOnlyTables,
    IReadOnlyList<string> DeleteTables);

/// <summary>Every registered schema, in registration order. <c>core</c> is always first.</summary>
internal sealed class DatabaseSchemaRegistry
{
    private readonly List<DatabaseSchemaRegistration> _registrations = [];

    public IReadOnlyList<DatabaseSchemaRegistration> Registrations => _registrations;

    public void Add(DatabaseSchemaRegistration registration)
    {
        if (registration.Schema.StartsWith("prj_", StringComparison.Ordinal) || registration.Schema == "public")
        {
            throw new InvalidOperationException($"A module may not use the schema '{registration.Schema}'.");
        }

        if (_registrations.Exists(r => r.Schema == registration.Schema || r.ContextType == registration.ContextType))
        {
            throw new InvalidOperationException($"The schema '{registration.Schema}' or the context {registration.ContextType.Name} is already registered.");
        }

        _registrations.Add(registration);
    }
}
