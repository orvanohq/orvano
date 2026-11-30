namespace Orvano.Contracts;

/// <summary>
/// Whether the current request is a dry run, and where a handler records an effect it skipped (spec 0006, "Dry run").
/// Before touching anything Postgres cannot roll back (a file, an outside HTTP call, a container), check
/// <see cref="Active"/>; when it is <c>true</c>, skip the effect and record it here. Outside a request it is never active.
/// </summary>
public interface IDryRunContext
{
    /// <summary>Whether this request is a dry run.</summary>
    bool Active { get; }

    /// <summary>Records a statement the real call would run outside its own transaction.</summary>
    void RecordSql(string statement);

    /// <summary>Records a file the real call would change.</summary>
    /// <param name="path">The file's path.</param>
    /// <param name="change"><c>create</c>, <c>update</c> or <c>delete</c>.</param>
    void RecordFile(string path, string change);
}
