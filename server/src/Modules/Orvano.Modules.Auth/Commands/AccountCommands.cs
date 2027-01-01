using System.Globalization;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Secrets;
using Orvano.Infrastructure.Tenancy;
using Orvano.Modules.Auth.Domain;
using Orvano.Modules.Auth.Passwords;
using Orvano.Wire;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.Commands;

/// <summary>Where a host command reads and writes. A test passes its own.</summary>
internal interface ICommandConsole
{
    bool IsInputRedirected { get; }

    TextWriter Out { get; }

    TextWriter Error { get; }

    /// <summary>One line of input, or <see langword="null"/> at its end.</summary>
    string? ReadLine();

    /// <summary>Reads a line from the terminal without echoing it.</summary>
    string ReadSecret(string prompt);
}

/// <summary>The real terminal.</summary>
internal sealed class SystemCommandConsole : ICommandConsole
{
    public bool IsInputRedirected => Console.IsInputRedirected;

    public TextWriter Out => Console.Out;

    public TextWriter Error => Console.Error;

    public string? ReadLine() => Console.In.ReadLine();

    public string ReadSecret(string prompt)
    {
        Console.Error.Write(prompt);
        var text = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                break;
            }

            if (key.Key == ConsoleKey.Backspace)
            {
                if (text.Length > 0)
                {
                    text.Length--;
                }

                continue;
            }

            if (!char.IsControl(key.KeyChar))
            {
                text.Append(key.KeyChar);
            }
        }

        Console.Error.WriteLine();
        return text.ToString();
    }
}

/// <summary>
/// The two host commands of spec 0010 (AC-15): <c>account reset-password --email &lt;email&gt; [--password-stdin]</c>
/// and <c>account list</c>. They build the services they need without a web host, start no hosted service, run as
/// <c>system</c> on the app login, and refuse to run before the <c>auth</c> schema exists. Exit codes: <c>0</c> done,
/// <c>1</c> unknown email, <c>2</c> bad input or no <c>auth</c> schema.
/// </summary>
internal static class AccountCommands
{
    public const int Done = 0;
    public const int UnknownEmail = 1;
    public const int BadInput = 2;

    private const string Usage = """
        Usage:
          account list
          account reset-password --email <email> [--password-stdin]
        """;

    /// <summary>Whether the arguments ask for an account command.</summary>
    public static bool IsRequested(string[] args) => args is ["account", ..];

    /// <summary>
    /// Runs the command with the host's own configuration: <c>appsettings.json</c> next to the binary, then the
    /// environment (<c>ConnectionStrings__orvano</c>, as the container has it).
    /// </summary>
    public static Task<int> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        var configuration = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: true)
            .AddEnvironmentVariables()
            .Build();
        return RunAsync(args, configuration, new SystemCommandConsole(), cancellationToken);
    }

    public static Task<int> RunAsync(string[] args, IConfiguration configuration, ICommandConsole console, CancellationToken cancellationToken) =>
        RunAsync(args, configuration, console, configure: null, cancellationToken);

    /// <summary>Runs the command; <paramref name="configure"/> lets a test replace a service (the breach check's HTTP handler).</summary>
    internal static async Task<int> RunAsync(string[] args, IConfiguration configuration, ICommandConsole console, Action<IServiceCollection>? configure, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(console);
        var command = args.Length > 1 ? args[1] : null;
        if (command is not ("list" or "reset-password"))
        {
            await console.Error.WriteLineAsync(Usage).ConfigureAwait(false);
            return BadInput;
        }

        await using var provider = BuildServices(configuration, configure);
        await using var scope = provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(Actor.System);

        try
        {
            if (!await AuthSchemaExistsAsync(scope.ServiceProvider, cancellationToken).ConfigureAwait(false))
            {
                await console.Error.WriteLineAsync("The auth schema does not exist yet. Start orvano once so it creates its tables, then run this again.").ConfigureAwait(false);
                return BadInput;
            }

            return command == "list"
                ? await ListAsync(scope.ServiceProvider, console, cancellationToken).ConfigureAwait(false)
                : await ResetPasswordAsync(args[2..], scope.ServiceProvider, console, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is NpgsqlException or System.Net.Sockets.SocketException or InvalidOperationException { InnerException: NpgsqlException })
        {
            await console.Error.WriteLineAsync($"Could not reach the database: {exception.Message}").ConfigureAwait(false);
            return BadInput;
        }
    }

    private static ServiceProvider BuildServices(IConfiguration configuration, Action<IServiceCollection>? configure)
    {
        var services = new ServiceCollection();
        services.AddSingleton(configuration);
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.None));
        services.AddOrvanoDatabase(configuration);
        services.AddAuthModule(configuration);
        configure?.Invoke(services);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private static async Task<bool> AuthSchemaExistsAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        try
        {
            await using var command = services.GetRequiredService<NpgsqlDataSource>().CreateCommand("SELECT to_regclass('auth.accounts') IS NOT NULL");
            return (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        }
        catch (PostgresException exception) when (exception.SqlState is PostgresErrorCodes.InvalidPassword or PostgresErrorCodes.InvalidAuthorizationSpecification)
        {
            // The app login is made by the first start of orvano, together with the schemas.
            return false;
        }
    }

    private static async Task<int> ListAsync(IServiceProvider services, ICommandConsole console, CancellationToken cancellationToken)
    {
        await using var command = services.GetRequiredService<NpgsqlDataSource>().CreateCommand("SELECT email, name, created_at FROM auth.accounts ORDER BY created_at, id");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var rows = new List<(string Email, string Name, string Created)>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add((reader.GetString(0), reader.GetString(1), reader.GetFieldValue<DateTimeOffset>(2).ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)));
        }

        var emailWidth = Math.Max(5, rows.Select(r => r.Email.Length).DefaultIfEmpty(0).Max());
        var nameWidth = Math.Max(4, rows.Select(r => r.Name.Length).DefaultIfEmpty(0).Max());
        await console.Out.WriteLineAsync($"{"EMAIL".PadRight(emailWidth)}  {"NAME".PadRight(nameWidth)}  CREATED").ConfigureAwait(false);
        foreach (var (email, name, created) in rows)
        {
            await console.Out.WriteLineAsync($"{email.PadRight(emailWidth)}  {name.PadRight(nameWidth)}  {created}").ConfigureAwait(false);
        }

        return Done;
    }

    private static async Task<int> ResetPasswordAsync(string[] options, IServiceProvider services, ICommandConsole console, CancellationToken cancellationToken)
    {
        string? emailText = null;
        var fromStdin = false;
        for (var i = 0; i < options.Length; i++)
        {
            switch (options[i])
            {
                case "--email" when emailText is null && i + 1 < options.Length:
                    emailText = options[++i];
                    break;
                case "--password-stdin" when !fromStdin:
                    fromStdin = true;
                    break;
                default:
                    await console.Error.WriteLineAsync(Usage).ConfigureAwait(false);
                    return BadInput;
            }
        }

        if (emailText is null)
        {
            await console.Error.WriteLineAsync("Name the account with --email <email>.").ConfigureAwait(false);
            return BadInput;
        }

        var database = services.GetRequiredService<NpgsqlDataSource>();
        var emailKey = AccountEmail.Normalize(emailText);
        Guid accountId;
        string email;
        await using (var find = database.CreateCommand("SELECT id, email FROM auth.accounts WHERE email_normalized = $1"))
        {
            find.Parameters.Add(new NpgsqlParameter { Value = emailKey, NpgsqlDbType = NpgsqlDbType.Text });
            await using var reader = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                await console.Error.WriteLineAsync("No account has this email. Run account list to see the accounts.").ConfigureAwait(false);
                return UnknownEmail;
            }

            (accountId, email) = (reader.GetGuid(0), reader.GetString(1));
        }

        string? text;
        if (fromStdin)
        {
            text = console.ReadLine();
        }
        else if (console.IsInputRedirected)
        {
            await console.Error.WriteLineAsync("Input is not a terminal. Pass --password-stdin to read the new password from one line of stdin.").ConfigureAwait(false);
            return BadInput;
        }
        else
        {
            text = console.ReadSecret("New password: ");
            if (console.ReadSecret("Repeat it: ") != text)
            {
                await console.Error.WriteLineAsync("The two passwords differ. Nothing was changed.").ConfigureAwait(false);
                return BadInput;
            }
        }

        if (string.IsNullOrEmpty(text))
        {
            await console.Error.WriteLineAsync("No password was given. Nothing was changed.").ConfigureAwait(false);
            return BadInput;
        }

        var password = new SecretValue(text);
        if (await services.GetRequiredService<PasswordPolicy>().CheckAsync(password, email, PasswordRules.ConsoleMinLength, checkBreaches: true, cancellationToken).ConfigureAwait(false) is { } refusal)
        {
            await console.Error.WriteLineAsync($"{refusal.Reason} Nothing was changed.").ConfigureAwait(false);
            return BadInput;
        }

        var hash = services.GetRequiredService<IPasswordHasher>().Hash(PasswordRules.Normalize(password));
        if (await ApplyResetAsync(services, AccountId.From(accountId), emailKey, hash, cancellationToken).ConfigureAwait(false) is not { } ended)
        {
            await console.Error.WriteLineAsync("The account was deleted in the meantime. Nothing was changed.").ConfigureAwait(false);
            return UnknownEmail;
        }

        await console.Out.WriteLineAsync($"Set a new password for {email}. Ended {ended} {(ended == 1 ? "session" : "sessions")} and cleared the sign in lock.").ConfigureAwait(false);
        return Done;
    }

    // One raw Npgsql transaction through ChangeCommitter: the hash, every session, the throttle, the event and the
    // audit row (actor system). The running orvano picks the event up on its next poll. Null, with nothing written, when the
    // account is gone.
    private static async Task<int?> ApplyResetAsync(IServiceProvider services, AccountId accountId, string emailKey, string hash, CancellationToken cancellationToken)
    {
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        await using var connection = await services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        // Spec 0024: lock the account first, so a reset by email or a password change cannot interleave, and drop its
        // reset row, so an older emailed link stops working.
        if (await AccountReset.AccountResetStore.LockAccountAsync(connection, transaction, accountId, cancellationToken).ConfigureAwait(false) is null)
        {
            return null;
        }

        await AccountReset.AccountResetStore.DeleteAsync(connection, transaction, accountId, cancellationToken).ConfigureAwait(false);

        await using (var update = new NpgsqlCommand("UPDATE auth.accounts SET password_hash = $2, password_changed_at = $3, updated_at = $3 WHERE id = $1", connection, transaction))
        {
            update.Parameters.Add(new NpgsqlParameter { Value = accountId.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
            update.Parameters.Add(new NpgsqlParameter { Value = hash, NpgsqlDbType = NpgsqlDbType.Text });
            update.Parameters.Add(new NpgsqlParameter { Value = now.ToUniversalTime(), NpgsqlDbType = NpgsqlDbType.TimestampTz });
            await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        // Spec 0031: the account's CLI sign in requests first, then every session, CLI logins included.
        await CliLogins.CliLoginStore.DeleteForAccountAsync(connection, transaction, accountId, cancellationToken).ConfigureAwait(false);
        int ended;
        await using (var delete = new NpgsqlCommand("DELETE FROM auth.account_sessions WHERE account_id = $1", connection, transaction))
        {
            delete.Parameters.Add(new NpgsqlParameter { Value = accountId.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
            ended = await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await SignIn.SignInThrottle.ClearAsync(connection, transaction, emailKey, cancellationToken).ConfigureAwait(false);
        await services.GetRequiredService<IOutboxWriter>().WriteAsync(connection, transaction, AccountPasswordReset.Definition, null, null, null,
            new AccountPasswordReset(accountId, ended, AccountPasswordReset.ViaCommand), now, cancellationToken).ConfigureAwait(false);
        await services.GetRequiredService<IAuditWriter>().WriteAsync(connection, transaction,
            new AuditEntry(AccountPasswordReset.Type, "account", accountId.ToString(), AccountReset.AccountResetEndpoints.ResetDiff(AccountPasswordReset.ViaCommand, ended), null, null, now), cancellationToken).ConfigureAwait(false);
        await services.GetRequiredService<ChangeCommitter>().CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        services.GetRequiredService<AuthMetrics>().SessionsEnded("reset", ended);
        return ended;
    }
}
