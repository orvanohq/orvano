using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Database;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Database.Sql;

/// <summary>
/// How many console queries may run at once (spec 0039, AC-13): <c>Database:Sql:MaxConcurrent</c> in the process and
/// <see cref="ProjectSqlLogin.ConnectionLimit"/> for one project. A slot is taken without waiting and held until the
/// query's connection is closed.
/// </summary>
internal sealed class SqlGate(IOptions<DatabaseModuleOptions> options)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<ProjectId, int> _perProject = [];
    private int _running;

    /// <summary>Takes a slot for <paramref name="project"/>, or answers <see langword="null"/> when none is free.</summary>
    public Slot? TryEnter(ProjectId project)
    {
        lock (_lock)
        {
            var inProject = _perProject.GetValueOrDefault(project);
            if (_running >= options.Value.Sql.MaxConcurrent || inProject >= ProjectSqlLogin.ConnectionLimit)
            {
                return null;
            }

            _running++;
            _perProject[project] = inProject + 1;
            return new Slot(this, project);
        }
    }

    private void Leave(ProjectId project)
    {
        lock (_lock)
        {
            _running--;
            if (_perProject[project] <= 1)
            {
                _perProject.Remove(project);
            }
            else
            {
                _perProject[project]--;
            }
        }
    }

    /// <summary>A held slot; disposing frees it once.</summary>
    public sealed class Slot(SqlGate gate, ProjectId project) : IDisposable
    {
        private int _freed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _freed, 1) == 0)
            {
                gate.Leave(project);
            }
        }
    }
}
