using System.Diagnostics;
using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Requests;
using Orvano.Modules.Database.Rows;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Database.Transactions;

/// <summary>
/// Runs one server transaction (spec 0038) on the one database its path names (spec 0094, AC-13): the database
/// resolved, the body checked whole, then one tenant transaction from
/// <c>ICallerDatabase</c> through the Rows API's shared front, the steps in order on <see cref="RowEngine"/>, and one
/// commit, all under <c>Database:Transactions:Timeout</c>. A failure names its step and rolls everything back.
/// </summary>
internal sealed partial class TransactionRunner(
    RowRequests requests,
    RowEngine engine,
    RowLinks links,
    IHttpContextAccessor http,
    TimeProvider time,
    DatabaseMetrics metrics,
    IOptions<DatabaseModuleOptions> options,
    ILogger<TransactionRunner> logger)
{
    public async Task<DbTransactionResult> RunAsync(string databaseName, CancellationToken requestAborted)
    {
        var context = http.HttpContext ?? throw new InvalidOperationException("A server transaction runs only in a request.");
        var started = Stopwatch.GetTimestamp();
        var access = "rules";
        var outcome = "error";
        int? committed = null;
        try
        {
            var target = await requests.ResolveAsync(databaseName, requestAborted).ConfigureAwait(false);
            var caller = requests.Caller;
            access = caller.Bypass ? "bypass" : "rules";
            CheckQuery(context.Request.Query);
            using var document = RowBody.Parse(BodyOf(context), requests.MaxBodyBytes, TransactionBody.Options);
            var steps = TransactionBody.Read(document.RootElement);
            TransactionBody.CheckNames(steps);

            var limit = options.Value.Transactions.Timeout;
            using var deadline = new CancellationTokenSource(limit, time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(requestAborted, deadline.Token);
            var token = linked.Token;
            TransactionStep? current = null;
            ProjectId? opened = null;
            try
            {
                var (transaction, organization) = await requests.BeginAsync(target, token).ConfigureAwait(false);
                opened = target.Project;
                await using (transaction)
                {
                    try
                    {
                        var schema = await requests.SchemaAsync(transaction, target, token).ConfigureAwait(false);
                        TransactionBody.Bind(steps, schema, caller);
                        var rowContext = new RowContext(transaction, caller, target, organization, schema, time.GetUtcNow());
                        var results = new List<DbTransactionStepResult>(steps.Count);
                        foreach (var step in steps)
                        {
                            current = step;
                            try
                            {
                                results.Add(await RunStepAsync(rowContext, step, token).ConfigureAwait(false));
                            }
                            catch (PostgresException exception) when (!linked.IsCancellationRequested)
                            {
                                throw await requests.RefusalAsync(target, exception, schema, step.Table, step.Op == DbTransactionOp.Delete, logger, token).ConfigureAwait(false)
                                    ?? throw new InvalidOperationException($"Postgres refused a transaction statement with {exception.SqlState}.", exception);
                            }
                        }

                        current = null;
                        requestAborted.ThrowIfCancellationRequested();
                        deadline.Token.ThrowIfCancellationRequested();

                        // Never cancelled: a cancel must not leave a commit whose outcome is unknown.
                        await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                        committed = steps.Count;
                        outcome = "ok";
                        return new DbTransactionResult(results);
                    }
                    catch (ApiException exception) when (current is not null)
                    {
                        await RollbackAsync(transaction).ConfigureAwait(false);
                        throw TransactionErrors.Name(exception, current);
                    }
                    catch
                    {
                        await RollbackAsync(transaction).ConfigureAwait(false);
                        throw;
                    }
                }
            }
            catch (Exception exception) when (deadline.IsCancellationRequested && !requestAborted.IsCancellationRequested && IsCancel(exception))
            {
                // Our own deadline fired (spec 0038, AC-8): decided by the token, never by the exception's shape, and
                // never through RowErrors.Map.
                TimedOut(logger, opened?.ToString() ?? "", steps.Count, current?.Index ?? -1);
                throw new ApiException(DatabaseErrors.QueryTimeout,
                    $"The transaction passed its time limit of {limit.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)} {(limit == TimeSpan.FromSeconds(1) ? "second" : "seconds")}, so nothing changed.");
            }
        }
        catch (ApiException exception)
        {
            outcome = RowRequests.OutcomeOf(exception.Definition.Status);
            throw;
        }
        finally
        {
            metrics.Transaction(access, outcome, Stopwatch.GetElapsedTime(started), committed);
        }
    }

    private async Task<DbTransactionStepResult> RunStepAsync(RowContext context, TransactionStep step, CancellationToken cancellationToken)
    {
        switch (step.Op)
        {
            case DbTransactionOp.Create:
                var (_, answer) = (await engine.CreateAsync(context, step.Table, step.Inputs, step.Selection, bulk: false, cancellationToken, step.MadeIds).ConfigureAwait(false))[0];
                return new DbTransactionStepResult(step.Op, step.Table.Name, new DbRow(await links.DecorateAsync(context, step.Selection, answer, cancellationToken).ConfigureAwait(false)), null);

            case DbTransactionOp.CreateMany:
                var created = await engine.CreateAsync(context, step.Table, step.Inputs, step.Selection, bulk: true, cancellationToken, step.MadeIds).ConfigureAwait(false);
                var answers = await links.DecorateAsync(context, step.Selection, [.. created.Select(c => c.Answer)], cancellationToken).ConfigureAwait(false);
                return new DbTransactionStepResult(step.Op, step.Table.Name, null, [.. answers.Select(a => new DbRow(a))]);

            case DbTransactionOp.Update:
                var row = await engine.UpdateAsync(context, step.Table, step.RowId!.Value, step.Inputs[0], step.Selection, cancellationToken, step.Guard).ConfigureAwait(false);
                return new DbTransactionStepResult(step.Op, step.Table.Name, new DbRow(await links.DecorateAsync(context, step.Selection, row, cancellationToken).ConfigureAwait(false)), null);

            default:
                await engine.DeleteAsync(context, step.Table, step.RowId!.Value, cancellationToken, step.Guard).ConfigureAwait(false);
                return new DbTransactionStepResult(step.Op, step.Table.Name, new DbRow(RowSql.IdOnly(step.RowId.Value)), null);
        }
    }

    // The rollback takes no token, so the pooled connection comes back clean however the run ended. A connection the
    // cancel broke cannot roll back; disposing it is enough.
    private static async Task RollbackAsync(Infrastructure.Database.TenantTransaction transaction)
    {
        try
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is NpgsqlException or InvalidOperationException)
        {
            // The dispose that follows closes the connection.
        }
    }

    private static bool IsCancel(Exception exception) =>
        exception is OperationCanceledException
        || exception is PostgresException { SqlState: PostgresErrorCodes.QueryCanceled }
        || exception is NpgsqlException { InnerException: OperationCanceledException or TimeoutException };

    // A transaction takes no query parameter (AC-5 step 1).
    private static void CheckQuery(IQueryCollection query)
    {
        var errors = query.Keys.Take(RowBody.MaxErrors)
            .Select(name => new FieldError("query", name.Length <= 63 ? name : name[..63], "unknown_field", "This endpoint takes no query parameter."))
            .ToList();
        if (errors.Count > 0)
        {
            throw RowErrors.Validation(errors);
        }
    }

    // The body as the JSON middleware buffered it. A body that is not JSON answers 415 like every other endpoint.
    private static ReadOnlyMemory<byte> BodyOf(HttpContext context)
    {
        if (!context.Request.HasJsonContentType())
        {
            throw new ApiException(PlatformErrors.UnsupportedMediaType, "Send the body as application/json.");
        }

        return context.Features.Get<BufferedBodyFeature>()?.Body ?? ReadOnlyMemory<byte>.Empty;
    }

    [LoggerMessage(EventId = 3203, Level = LogLevel.Warning, Message = "A server transaction passed its time limit: project {Project}, {Steps} steps, failing step {Step}")]
    private static partial void TimedOut(ILogger logger, string project, int steps, int step);
}
