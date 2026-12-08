using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Modules.Auth.SigningKeys;
using Orvano.Modules.Auth.UserSessions;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.SignInMethods;

/// <summary>
/// A project's sign in switches (spec 0027, AC-12): the three email methods and whether sign ups are open. A project
/// with no row has every switch on.
/// </summary>
internal sealed record SignInMethodSettings(bool Password, bool MagicLink, bool Passcode, bool SignUp, DateTimeOffset? UpdatedAt)
{
    /// <summary>Every switch on, never changed.</summary>
    public static SignInMethodSettings Defaults { get; } = new(true, true, true, true, null);

    /// <summary>Each switch by its wire name, in the sorted order the event names them.</summary>
    public IReadOnlyList<(string Name, bool Value)> Fields() =>
        [(SignInMethodNames.MagicLink, MagicLink), (SignInMethodNames.Passcode, Passcode), (SignInMethodNames.Password, Password), (SignInMethodNames.SignUp, SignUp)];

    /// <summary>Whether a method is on.</summary>
    public bool Allows(string method) => method switch
    {
        SignInMethodNames.Password => Password,
        SignInMethodNames.MagicLink => MagicLink,
        SignInMethodNames.Passcode => Passcode,
        _ => throw new ArgumentOutOfRangeException(nameof(method), method, "Not a sign in method."),
    };
}

/// <summary>The wire names of the switches.</summary>
internal static class SignInMethodNames
{
    public const string Password = "password";
    public const string MagicLink = "magic_link";
    public const string Passcode = "passcode";
    public const string SignUp = "sign_up";
}

/// <summary><c>auth.sign_in_methods</c> (spec 0027), raw Npgsql in the caller's transaction under the project's wall.</summary>
internal static class SignInMethodsStore
{
    private const string Read = "SELECT password, magic_link, passcode, sign_up, updated_at FROM auth.sign_in_methods WHERE project_id = $1";

    private const string Save = """
        INSERT INTO auth.sign_in_methods (project_id, password, magic_link, passcode, sign_up, updated_at)
        VALUES ($1, $2, $3, $4, $5, $6)
        ON CONFLICT (project_id) DO UPDATE SET password = $2, magic_link = $3, passcode = $4, sign_up = $5, updated_at = $6
        """;

    /// <summary>The project's switches, optionally locked; the defaults when it has no row.</summary>
    public static async Task<SignInMethodSettings> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, bool forUpdate,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(forUpdate ? Read + " FOR UPDATE" : Read, connection, transaction);
        command.Parameters.Add(UserSessionRows.Uuid(projectId.Value));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return SignInMethodSettings.Defaults;
        }

        return new SignInMethodSettings(reader.GetBoolean(0), reader.GetBoolean(1), reader.GetBoolean(2), reader.GetBoolean(3), reader.GetFieldValue<DateTimeOffset>(4));
    }

    /// <summary>A transaction level advisory lock on the project's switches, so two first saves take turns.</summary>
    public static async Task LockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = $"orvano.sign_in_methods:{projectId}", NpgsqlDbType = NpgsqlDbType.Text });
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Writes the project's row.</summary>
    public static async Task SaveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, SignInMethodSettings settings,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(Save, connection, transaction);
        command.Parameters.Add(UserSessionRows.Uuid(projectId.Value));
        command.Parameters.Add(Flag(settings.Password));
        command.Parameters.Add(Flag(settings.MagicLink));
        command.Parameters.Add(Flag(settings.Passcode));
        command.Parameters.Add(Flag(settings.SignUp));
        command.Parameters.Add(UserSessionRows.Time(settings.UpdatedAt ?? throw new ArgumentException("A saved row has a time.", nameof(settings))));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static NpgsqlParameter Flag(bool value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Boolean };
}

/// <summary>
/// The switches of each project (spec 0027, AC-13): read on a miss, kept 30 seconds, dropped when an update commits in
/// this process or the project is forgotten. "No row" is cached too, as all on.
/// </summary>
internal sealed class SignInMethodsCache(NpgsqlDataSource database, TimeProvider time)
{
    /// <summary>How long a project's switches are kept before they are read again.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<ProjectId, (SignInMethodSettings Settings, DateTimeOffset Expires)> _entries = new();

    /// <summary>The project's switches.</summary>
    public async ValueTask<SignInMethodSettings> GetAsync(ProjectId projectId, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        if (_entries.TryGetValue(projectId, out var entry) && entry.Expires > now)
        {
            return entry.Settings;
        }

        var settings = await LoadAsync(projectId, cancellationToken).ConfigureAwait(false);
        _entries[projectId] = (settings, now + Lifetime);
        return settings;
    }

    /// <summary>Forgets the project's switches, after an update committed or the project was deleted.</summary>
    public void Drop(ProjectId projectId) => _entries.TryRemove(projectId, out _);

    /// <summary>Reads the row under the project's wall.</summary>
    public async Task<SignInMethodSettings> LoadAsync(ProjectId projectId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var settings = await SignInMethodsStore.ReadAsync(connection, transaction, projectId, forUpdate: false, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return settings;
    }
}

/// <summary>
/// The method and sign up checks every sign in flow calls (spec 0027, AC-13, AC-14), from the cached switches. A
/// refusal is counted in <c>orvano.auth.sign_in_refusals</c> and logged, never in a dry run.
/// </summary>
internal sealed partial class SignInGate(SignInMethodsCache cache, AuthMetrics metrics, IDryRunContext dryRun, ILogger<SignInGate> logger)
{
    /// <summary><c>403</c> <c>auth.method_disabled</c> when the method is off, else <see langword="null"/>.</summary>
    public async ValueTask<ProblemResult?> CheckMethodAsync(ProjectId projectId, string method, CancellationToken cancellationToken)
    {
        var settings = await cache.GetAsync(projectId, cancellationToken).ConfigureAwait(false);
        if (settings.Allows(method))
        {
            return null;
        }

        Refused(SignInRefusals.MethodDisabled, method, projectId);
        return AuthErrors.MethodDisabled.Problem($"This project turned {Describe(method)} off.");
    }

    /// <summary>Whether the project takes new users.</summary>
    public async ValueTask<bool> AllowsSignUpAsync(ProjectId projectId, CancellationToken cancellationToken) =>
        (await cache.GetAsync(projectId, cancellationToken).ConfigureAwait(false)).SignUp;

    /// <summary>
    /// <c>403</c> <c>auth.sign_up_disabled</c> when sign ups are closed, else <see langword="null"/>; for a flow that is
    /// about to create a user.
    /// </summary>
    public async ValueTask<ProblemResult?> CheckSignUpAsync(ProjectId projectId, string method, CancellationToken cancellationToken)
    {
        if (await AllowsSignUpAsync(projectId, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        Refused(SignInRefusals.SignUpDisabled, method, projectId);
        return SignUpClosed();
    }

    /// <summary>The refusal of a closed sign up.</summary>
    public static ProblemResult SignUpClosed() =>
        AuthErrors.SignUpDisabled.Problem("This project closed new sign ups, and this sign in would have created a user.");

    /// <summary>Whether a refusal is the closed sign up one, for a flow that must undo work after it.</summary>
    public static bool IsSignUpClosed(ApiException exception) => exception?.Definition == AuthErrors.SignUpDisabled;

    /// <summary>Counts and logs a refusal, outside a dry run.</summary>
    public void Refused(string reason, string method, ProjectId projectId)
    {
        if (dryRun.Active)
        {
            return;
        }

        metrics.SignInRefused(reason);
        LogRefused(logger, reason, method, projectId);
    }

    private static string Describe(string method) => method switch
    {
        SignInMethodNames.Password => "email and password sign in",
        SignInMethodNames.MagicLink => "magic link sign in",
        SignInMethodNames.Passcode => "passcode sign in",
        _ => method,
    };

    [LoggerMessage(Level = LogLevel.Information, Message = "Refused a {Method} request in the project {ProjectId}: {Reason}")]
    private static partial void LogRefused(ILogger logger, string reason, string method, ProjectId projectId);
}
