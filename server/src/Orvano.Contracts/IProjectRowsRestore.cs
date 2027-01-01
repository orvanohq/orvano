using System.Data.Common;
using Orvano.Wire.Ids;

namespace Orvano.Contracts;

/// <summary>
/// Puts one project's table rows back from an instance or project dump (spec 0092, AC-13), owned by the Database module.
/// In one transaction it holds the project, takes the databases lock and every database's migration lock, checks the
/// fingerprint again, truncates every table of every database (spec 0094, AC-21) and loads the dump's <c>COPY</c> blocks
/// and sequence values, or changes nothing.
/// </summary>
public interface IProjectRowsRestore
{
    /// <summary>
    /// The project's tables now as <c>&lt;database&gt;.&lt;table&gt;</c> (<c>default.posts</c>), <c>default</c> first,
    /// then by database name, each database's tables sorted (the dry run's answer, spec 0094, AC-21).
    /// </summary>
    /// <param name="projectId">The project.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<IReadOnlyList<string>> TableNamesAsync(ProjectId projectId, CancellationToken cancellationToken);

    /// <summary>
    /// Replaces the rows of every table of the project with the rows in the dump. <paramref name="writeDump"/> writes the
    /// plain <c>pg_dump</c> custom format dump to <c>pg_restore</c>'s standard input. Throws
    /// <see cref="ProjectRowsRestoreException"/> with reason <c>schema_changed</c>, <c>privileges</c> or <c>load_failed</c>;
    /// on any failure nothing changed, except a commit that got no answer: what <paramref name="commit"/> wrote says whether
    /// it went through.
    /// </summary>
    /// <param name="projectId">The project.</param>
    /// <param name="fingerprint">The fingerprint the backup recorded for the project; the tables must still match it.</param>
    /// <param name="toolsPath">The folder holding <c>bin/pg_restore</c>.</param>
    /// <param name="writeDump">Writes the decrypted dump.</param>
    /// <param name="commit">
    /// Called once every row is loaded, on the load's own transaction: writes the caller's record of the restore and commits.
    /// An exception rolls the rows back.
    /// </param>
    /// <param name="cancellationToken">Cancels the restore (the transaction rolls back).</param>
    Task<ProjectRowsRestored> RestoreAsync(ProjectId projectId, string fingerprint, string toolsPath, Func<Stream, CancellationToken, Task> writeDump,
        Func<DbConnection, DbTransaction, ProjectRowsRestored, Task> commit, CancellationToken cancellationToken);
}

/// <summary>What a project rows restore loaded.</summary>
/// <param name="Tables">The tables loaded (every table of every database's schema document).</param>
/// <param name="Rows">The rows loaded across them.</param>
public sealed record ProjectRowsRestored(int Tables, long Rows);

/// <summary>A project rows restore that changed nothing, with its stable reason.</summary>
public sealed class ProjectRowsRestoreException : Exception
{
    /// <summary>Creates the exception.</summary>
    public ProjectRowsRestoreException()
        : this("load_failed", "The rows could not be restored.")
    {
    }

    /// <summary>Creates the exception.</summary>
    /// <param name="message">The message.</param>
    public ProjectRowsRestoreException(string message)
        : this("load_failed", message)
    {
    }

    /// <summary>Creates the exception.</summary>
    /// <param name="message">The message.</param>
    /// <param name="innerException">The cause.</param>
    public ProjectRowsRestoreException(string message, Exception innerException)
        : this("load_failed", message, innerException)
    {
    }

    /// <summary>Creates the exception.</summary>
    /// <param name="reason"><c>schema_changed</c>, <c>privileges</c> or <c>load_failed</c>.</param>
    /// <param name="message">A sentence with no row value, path or tool output.</param>
    /// <param name="innerException">The cause, or <see langword="null"/>.</param>
    public ProjectRowsRestoreException(string reason, string message, Exception? innerException = null)
        : base(message, innerException) => Reason = reason;

    /// <summary><c>schema_changed</c>, <c>privileges</c> or <c>load_failed</c>.</summary>
    public string Reason { get; }
}
