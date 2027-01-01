using System.CommandLine;
using System.Globalization;
using Orvano.Cli.Core;
using Orvano.Wire.Versions;

namespace Orvano.Cli.Commands.Server;

/// <summary>
/// <c>orvano server status</c> (spec 0095, AC-17): the pinned and CLI versions, each service from <c>compose ps</c>, the
/// running image's <c>instance status</c>, the last upgrade, and one verdict. It sends no request off the server.
/// </summary>
internal static class ServerStatus
{
    public static Task RunAsync(CliContext outer, ParseResult parse, string dir, CancellationToken cancellationToken) =>
        ServerBackups.WithRedactorAsync(outer, parse, (context, redactor) => StatusAsync(context, redactor, dir, cancellationToken));

    private static async Task StatusAsync(CliContext context, Redactor redactor, string dir, CancellationToken cancellationToken)
    {
        var session = await ServerBackups.OpenAsync(context, redactor, dir, "status", cancellationToken).ConfigureAwait(false);
        var stack = session.Stack;
        var pinned = ServerUpgrade.Pinned(session).ToString();
        var services = await stack.ServicesAsync(cancellationToken).ConfigureAwait(false);
        var rows = stack.Expected().Select(name => services.FirstOrDefault(s => s.Service == name) is { } s
            ? new ServerStatusService(name, s.State, string.IsNullOrEmpty(s.Health) ? null : s.Health, s.Image, s.RunningFor)
            : new ServerStatusService(name, "missing", null, null, null)).ToList();
        var problems = new List<string>();
        foreach (var row in rows.Where(r => r.State != "running" || r.Health is not (null or "healthy")))
        {
            problems.Add($"{row.Service} is {(row.State == "running" ? row.Health : row.State)}");
        }

        foreach (var row in rows.Where(r => r.Image is { } image && image.Contains("orvano", StringComparison.Ordinal) && ServerUpgrade.ImageTag(image) is { } tag && tag != pinned))
        {
            problems.Add($"{row.Service} runs {ServerUpgrade.ImageTag(row.Image)}, not the pinned {pinned}");
        }

        // What the owner's override adds is shown and never decides the verdict (spec 0102, AC-9).
        rows.AddRange(services.Where(s => ServerStack.IsExtra(s.Service))
            .Select(s => new ServerStatusService(s.Service, s.State, string.IsNullOrEmpty(s.Health) ? null : s.Health, s.Image, s.RunningFor)));

        // The running orvano's own view: exec, or a one off container while postgres runs.
        InstanceStatus? instance = null;
        string? note = null;
        var orvanoRunning = rows.First(r => r.Service == "orvano").State == "running";
        var postgresRunning = rows.First(r => r.Service == "postgres").State == "running";
        if (orvanoRunning || postgresRunning)
        {
            string[] command = ["instance", "status", "--json"];
            var arguments = orvanoRunning ? stack.ExecArguments(command) : stack.RunArguments(command, null, withDependencies: false);
            instance = await ServerUpgrade.StatusAsync(context, stack, arguments, cancellationToken).ConfigureAwait(false);
            note = instance is null ? "unknown (this image has no instance status)" : null;
        }
        else
        {
            note = "not read: orvano and postgres are both stopped";
        }

        if (instance is { Database.Reachable: false })
        {
            problems.Add("the database does not answer");
        }
        else if (instance?.Migrations?.State is { } state && state != "up_to_date")
        {
            problems.Add($"the migrations are {state.Replace('_', ' ')}");
        }

        if (instance is { RestoreUnfinished: true })
        {
            problems.Add("a restore did not finish");
        }

        var record = UpgradeFiles.ReadRecord(session.Folder);
        if (UpgradeState.GoingBack(record))
        {
            problems.Add($"the rollback to {record!.FromVersion} did not finish");
        }
        else if (record is { Status: UpgradeStatuses.Running })
        {
            problems.Add($"the upgrade to {record.ToVersion} did not finish");
        }

        var healthy = problems.Count == 0;
        var result = new ServerStatusResult(session.Folder.Dir, pinned, context.Host.Version, rows, instance, note, record, healthy, problems);
        context.Output.Result(result, ServerJsonContext.Default.ServerStatusResult, text => Print(text, session, context, result));
        if (!healthy)
        {
            throw UpgradeErrors.Unhealthy(problems);
        }
    }

    private static void Print(TextWriter text, ServerBackups.Session session, CliContext context, ServerStatusResult result)
    {
        text.WriteLine(result.Healthy ? $"Orvano {result.PinnedVersion} is healthy in {result.Dir}." : $"Orvano {result.PinnedVersion} in {result.Dir} is not healthy.");
        text.WriteLine($"  Pinned version: {result.PinnedVersion}");
        text.WriteLine($"  This CLI:       {result.CliVersion}");
        if (ReleaseVersion.TryParse(result.CliVersion) is { IsDevelopment: false } cli && ReleaseVersion.TryParse(result.PinnedVersion) is { } pinned && cli > pinned)
        {
            text.WriteLine($"  Run {session.Command("upgrade")} to move to {cli}.");
        }

        text.WriteLine("Services:");
        var widths = new[] { "SERVICE".Length, "STATE".Length, "IMAGE".Length };
        var cells = result.Services.Select(s => new[]
        {
            s.Service, s.Health is null ? s.State : $"{s.State} ({s.Health})", BackupLines.Printable(s.Image ?? ""), BackupLines.Printable(s.RunningFor ?? ""),
        }).ToList();
        for (var i = 0; i < widths.Length; i++)
        {
            widths[i] = Math.Max(widths[i], cells.Count == 0 ? 0 : cells.Max(c => c[i].Length));
        }

        text.WriteLine($"  {"SERVICE".PadRight(widths[0])}  {"STATE".PadRight(widths[1])}  {"IMAGE".PadRight(widths[2])}  STARTED");
        foreach (var c in cells)
        {
            text.WriteLine($"  {c[0].PadRight(widths[0])}  {c[1].PadRight(widths[1])}  {c[2].PadRight(widths[2])}  {c[3]}".TrimEnd());
        }

        if (result.Instance is { } instance)
        {
            text.WriteLine("Instance:");
            text.WriteLine($"  Running version: {BackupLines.Printable(instance.OrvanoVersion ?? "unknown")}");
            text.WriteLine($"  Database:        {(instance.Database is { Reachable: true } db ? $"reachable (Postgres {BackupLines.Printable(db.ServerVersion ?? "")})" : "does not answer")}");
            text.WriteLine($"  Migrations:      {(instance.Migrations?.State is { } state ? BackupLines.Printable(state).Replace('_', ' ') : "unknown")}");
            text.WriteLine($"  Claimed:         {(instance.Claimed is { } claimed ? claimed ? "yes" : "no" : "unknown")}");
            if (instance.Backups?.LastSucceeded is { } last)
            {
                text.WriteLine($"  Last backup:     {BackupLines.Printable(last.Id ?? "")} ({BackupLines.Printable(last.Kind ?? "")}, {BackupLines.Printable(last.FinishedAt ?? "")})");
            }
        }
        else if (result.InstanceNote is { } note)
        {
            text.WriteLine($"Instance: {note}");
        }

        if (result.LastUpgrade is { } record)
        {
            text.WriteLine("Last upgrade:");
            text.WriteLine($"  {record.FromVersion} to {record.ToVersion}: {record.Status.Replace('_', ' ')} (step {record.Stage.Replace('_', ' ')}, started {record.StartedAt})");
            if (UpgradeState.GoingBack(record))
            {
                text.WriteLine($"  The rollback to {record.FromVersion} did not finish{(record.Stage == UpgradeStages.Restored ? $": backup {record.BackupId} is restored, and only the start is left" : "")}. {UpgradeState.HowToEnd(session.Folder, record)}");
            }
            else if (record.Status == UpgradeStatuses.Running)
            {
                text.WriteLine($"  It did not finish: run {session.Command("upgrade")} again to finish it.");
            }
            else if (record.Status is UpgradeStatuses.Succeeded or UpgradeStatuses.StartFailed or UpgradeStatuses.Failed && record.BackupId is not null
                && (!DateTimeOffset.TryParse(record.BackupExpiresAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var expires) || expires > context.Host.Time.GetUtcNow()))
            {
                text.WriteLine($"  Undo it with {session.Command("rollback")} (backup {record.BackupId}{(record.BackupExpiresAt is null ? "" : $", kept until {record.BackupExpiresAt}")}).");
            }
        }

        foreach (var problem in result.Problems)
        {
            text.WriteLine($"Problem: {problem}.");
        }
    }
}
