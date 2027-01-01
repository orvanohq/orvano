using System.Globalization;
using System.Text;
using Orvano.Cli.Commands.Db;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Mcp;

/// <summary>An agent token the relay sends, held only in memory (spec 0072, AC-5).</summary>
internal sealed class HeldToken(string value, string id, DateTimeOffset expiresAt, DateTimeOffset createdAt, bool issued)
{
    public string Value { get; } = value;

    public string Id { get; } = id;

    public DateTimeOffset ExpiresAt { get; } = expiresAt;

    public DateTimeOffset CreatedAt { get; } = createdAt;

    /// <summary>Whether this process issued it (and so revokes it at exit), rather than being given it.</summary>
    public bool Issued { get; } = issued;

    // Never print the value, even by accident.
    public override string ToString() => Id;
}

/// <summary>What the person asked the session's token to be (spec 0072, AC-4).</summary>
internal sealed record SessionSettings(string? Name, IReadOnlyList<string> Scopes, long? LifetimeSeconds, bool DryRunOnly);

/// <summary>
/// The session's identity (spec 0072, AC-4 to AC-10). With a CLI login it issues an agent token at the first relayed
/// message, renews it lazily and revokes every token it issued at exit; issuing and renewing are single flight. With an
/// agent token it holds that token and never issues, renews or revokes.
/// </summary>
internal sealed class SessionToken(CliContext context, Instance instance, Credential credential, ProjectRef project, SessionSettings settings, Action<string> say) : IDisposable
{
    /// <summary>The name a session gets when no client introduced itself.</summary>
    public const string DefaultName = "orvano mcp";

    private const string Suffix = " (orvano mcp)";
    private const int MaxClientNameLength = 50;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _giveUp = new();
    private readonly List<HeldToken> _issued = [];
    private Task<HeldToken>? _issuing;
    private volatile bool _closing;
    private HeldToken? _current;
    private string? _clientName;
    private bool _named;

    /// <summary>Whether this session issues its own tokens (a CLI login), rather than using an agent token as it is.</summary>
    public bool Issues => !credential.IsAgent;

    /// <summary>For an agent token credential: the token itself, read from <c>agent_token.get_current</c> at start.</summary>
    public void UseAgentToken(CurrentAgentTokenBody current) =>
        _current = new HeldToken(credential.Token, current.Id, current.ExpiresAt, current.CreatedAt, issued: false);

    /// <summary>Records the first relayed message's client name, once (spec 0072, *Session token name*).</summary>
    public void Introduce(string? clientName)
    {
        if (!_named)
        {
            _named = true;
            _clientName = clientName;
        }
    }

    /// <summary>The token to send now: issued at the first call, renewed when it ends soon (AC-4, AC-7).</summary>
    public async Task<HeldToken> CurrentAsync(CancellationToken cancellationToken)
    {
        if (!Issues)
        {
            return _current!;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_current is null || EndsSoon(_current))
            {
                _current = await IssuedAsync(_current is not null, cancellationToken).ConfigureAwait(false);
            }

            return _current;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>After a <c>401</c> <c>agent_token.expired</c> for <paramref name="failed"/>: a new token, unless another message already renewed (AC-8).</summary>
    public async Task<HeldToken> RenewAsync(HeldToken failed, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (ReferenceEquals(_current, failed))
            {
                _current = await IssuedAsync(true, cancellationToken).ConfigureAwait(false);
            }

            return _current!;
        }
        finally
        {
            _gate.Release();
        }
    }

    // Called under the gate. The request belongs to the session, not to the message that started it: a message that is
    // canceled stops waiting, and the next one or the shutdown takes the token the server may have made (AC-10).
    private async Task<HeldToken> IssuedAsync(bool renewal, CancellationToken cancellationToken)
    {
        Task<HeldToken> issuing;
        lock (_issued)
        {
            if (_closing)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            issuing = _issuing is null or { IsFaulted: true } or { IsCanceled: true } ? Task.Run(() => IssueAsync(renewal, _giveUp.Token), CancellationToken.None) : _issuing;
            _issuing = issuing;
        }

        var held = await issuing.WaitAsync(cancellationToken).ConfigureAwait(false);
        _issuing = null;
        return held;
    }

    /// <summary>
    /// The issued tokens not yet ended by the clock, revoked all at once within <paramref name="budget"/> (AC-10). One still
    /// being issued is waited for within the same budget, then revoked too.
    /// </summary>
    public async Task RevokeAllAsync(TimeSpan budget)
    {
        HeldToken[] live;
        Task<HeldToken>? issuing;
        lock (_issued)
        {
            _closing = true;
            issuing = _issuing;
            var now = context.Host.Time.GetUtcNow();
            live = [.. _issued.Where(t => t.ExpiresAt > now)];
        }

        using var limit = new CancellationTokenSource(budget);
        await Task.WhenAll([.. live.Select(RevokeAsync), RevokeIssuingAsync()]).ConfigureAwait(false);

        async Task RevokeIssuingAsync()
        {
            if (issuing is null)
            {
                return;
            }

            try
            {
                var token = await issuing.WaitAsync(limit.Token).ConfigureAwait(false);
                if (!live.Contains(token))
                {
                    await RevokeAsync(token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                _giveUp.Cancel();
                say("The server did not answer in time to the request for the session's agent token. It may have made one: see orvano agent-tokens list.");
            }
            catch (Exception e) when (e is CliException or NotSentException)
            {
                // A refused or failed request, which its message already answered.
            }
        }

        async Task RevokeAsync(HeldToken token)
        {
            using var api = new ApiClient(context.Host, instance.Url, token.Value);
            try
            {
                await api.DeleteAsync("/v1/agent_token", new CallOptions { Retry = false, Timeout = budget }, limit.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is CliException or NotSentException or OperationCanceledException)
            {
                var code = e switch
                {
                    CliException error => error.Code,
                    NotSentException notSent => notSent.Error.Code,
                    _ => "cli.timeout",
                };

                // A token the server already ended (revoked in the console, or ended by its issuer) needs nothing more.
                if (code is not ("agent_token.revoked" or "agent_token.expired" or "agent_token.issuer_inactive"))
                {
                    say($"Could not revoke agent token {token.Id} ({code}). It ends at {token.ExpiresAt.UtcDateTime:yyyy-MM-dd HH:mm} UTC, or revoke it with orvano agent-tokens revoke {token.Id}.");
                }
            }
        }
    }

    public void Dispose()
    {
        _giveUp.Cancel();
        _giveUp.Dispose();
        _gate.Dispose();
    }

    /// <summary>The token's name (spec 0072, *Session token name*).</summary>
    public string Name => settings.Name ?? NameFor(_clientName);

    /// <summary>
    /// <c>&lt;client&gt; (orvano mcp)</c>: control and format characters removed, white space made one space, cut to
    /// 50 characters without splitting a character; <c>orvano mcp</c> when nothing is left.
    /// </summary>
    public static string NameFor(string? clientName)
    {
        if (clientName is null)
        {
            return DefaultName;
        }

        var cleaned = new StringBuilder();
        var space = false;
        foreach (var rune in clientName.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune))
            {
                space = cleaned.Length > 0;
                continue;
            }

            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format)
            {
                continue;
            }

            if (space)
            {
                cleaned.Append(' ');
                space = false;
            }

            cleaned.Append(rune.ToString());
        }

        var text = cleaned.ToString();
        var cut = new StringBuilder();
        var elements = StringInfo.GetTextElementEnumerator(text);
        while (elements.MoveNext())
        {
            var element = elements.GetTextElement();
            if (cut.Length + element.Length > MaxClientNameLength)
            {
                break;
            }

            cut.Append(element);
        }

        var name = cut.ToString().Trim();
        return name.Length == 0 ? DefaultName : name + Suffix;
    }

    /// <summary>Whether <paramref name="token"/> ends within the smaller of 5 minutes and half its lifetime (AC-7).</summary>
    private bool EndsSoon(HeldToken token)
    {
        var lifetime = token.ExpiresAt - token.CreatedAt;
        var margin = TimeSpan.FromTicks(Math.Min(TimeSpan.FromMinutes(5).Ticks, Math.Max(lifetime.Ticks, 0) / 2));
        return token.ExpiresAt - context.Host.Time.GetUtcNow() < margin;
    }

    private async Task<HeldToken> IssueAsync(bool renewal, CancellationToken cancellationToken)
    {
        var request = new CreateAgentTokenRequest(Name, settings.Scopes, settings.LifetimeSeconds, settings.DryRunOnly);
        using var api = context.Api(instance, credential);
        NewAgentTokenBody? issued = null;
        await DbCommands.InProjectAsync(project, async () =>
            issued = await api.PostAsync("/v1/agent_tokens", request, CliJsonContext.Default.CreateAgentTokenRequest, CliJsonContext.Default.NewAgentTokenBody,
                DbCommands.InProject(project), cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        var body = issued ?? throw CliErrors.Unexpected("The server answered no agent token.");
        var value = body.Token is { Length: > 0 } token && InstanceUrl.IsAgentToken(token)
            ? token
            : throw CliErrors.Unexpected("The server answered an agent token this CLI does not recognize.");
        var held = new HeldToken(value, body.Id, body.ExpiresAt, body.CreatedAt, issued: true);
        lock (_issued)
        {
            _issued.Add(held);
        }

        if (_closing)
        {
            return held;
        }

        say(renewal
            ? $"Renewed the session's agent token: now {held.Id}, until {held.ExpiresAt.UtcDateTime:yyyy-MM-dd HH:mm} UTC."
            : $"Serving MCP for {McpText.Clean(project.Name ?? project.Id)} on {instance.Url} as agent token {held.Id} ({body.Scopes.Count} scopes{(body.DryRunOnly ? ", dry run only" : "")}), until {held.ExpiresAt.UtcDateTime:yyyy-MM-dd HH:mm} UTC.");
        return held;
    }
}

/// <summary>Text from the server made safe for a terminal line (spec 0072, AC-5).</summary>
internal static class McpText
{
    public static string Clean(string text)
    {
        var cleaned = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.Control or UnicodeCategory.Format))
            {
                cleaned.Append(rune.ToString());
            }
        }

        return cleaned.ToString();
    }
}
