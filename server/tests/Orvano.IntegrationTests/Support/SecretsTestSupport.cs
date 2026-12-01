using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orvano.Infrastructure.Secrets;
using Orvano.Infrastructure.Tenancy;
using Orvano.Wire;
using Orvano.Wire.Ids;

namespace Orvano.IntegrationTests;

/// <summary>
/// The secrets probe of spec 0009 ("The test probe"), mapped by <see cref="ProbeEndpoints"/>: it protects a value under
/// a project, keeps the bytes in <see cref="SecretProbeStore"/>, logs the request at <c>Debug</c>, and reads the value
/// back in the same request. Two hidden probes open a stored value with chosen inputs and let any failure escape, and
/// protect then fail.
/// </summary>
public static partial class SecretProbes
{
    /// <summary>The purpose the probe protects under.</summary>
    public const string Purpose = "test.secret.value";

    public static void Register(IServiceCollection services) => services.AddSingleton<SecretProbeStore>();

    internal static void Map(RouteGroupBuilder test, RouteGroupBuilder hidden)
    {
        // Named test_project_secrets.create: test_secrets.create already names the shown once secret probe.
        test.MapPost("/projects/{project_id}/secrets", CreateAsync)
            .WithName("test_project_secrets.create").WithSummary("Protect a secret under a project.");
        hidden.MapPost("/projects/{project_id}/secrets/{name}/open", OpenAsync);
        hidden.MapPost("/projects/{project_id}/secrets/fail", FailAsync);
    }

    private static async Task<Created<SecretCreated>> CreateAsync(
        [FromRoute(Name = "project_id")] ProjectId projectId, SecretCreate create, ISecretProtector protector, SecretProbeStore store,
        ILogger<SecretProbeStore> logger, CancellationToken cancellationToken)
    {
        LogRequest(logger, create);
        var scope = SecretScope.ForProject(projectId);
        var bytes = await protector.ProtectAsync(scope, Purpose, create.Value, create.Name, cancellationToken);

        // Read back in the same request: under a dry run this proves the throwaway key opens what it protected.
        var opened = await protector.UnprotectAsync(scope, Purpose, bytes, create.Name, cancellationToken);
        if (!opened.FixedTimeEquals(create.Value))
        {
            throw new InvalidOperationException("The secret probe read back a different value.");
        }

        store.Values[(projectId, create.Name)] = bytes;
        return TypedResults.Created($"/v1/test/projects/{projectId}/secrets/{create.Name}", new SecretCreated(create.Name, bytes.Length));
    }

    private static async Task<IResult> OpenAsync(
        [FromRoute(Name = "project_id")] ProjectId projectId, [FromRoute(Name = "name")] string name, SecretOpen open,
        ISecretProtector protector, SecretProbeStore store, CancellationToken cancellationToken)
    {
        var bytes = store.Values[(projectId, name)].ToArray();
        if (open.FlipByte is { } index)
        {
            bytes[index] ^= 0x01;
        }

        if (open.Truncate is { } length)
        {
            bytes = bytes[..length];
        }

        var scope = open.Instance ? SecretScope.Instance : SecretScope.ForProject(open.AsProject is { } other ? ProjectId.Parse(other, null) : projectId);
        await protector.UnprotectAsync(scope, open.Purpose ?? Purpose, bytes, open.Context ?? name, cancellationToken);
        return Results.Ok(new ProbeOk(true));
    }

    private static async Task<IResult> FailAsync(
        [FromRoute(Name = "project_id")] ProjectId projectId, SecretCreate create, ISecretProtector protector, CancellationToken cancellationToken)
    {
        await protector.ProtectAsync(SecretScope.ForProject(projectId), Purpose, create.Value, create.Name, cancellationToken);
        throw new InvalidOperationException("The secret probe fails after protecting, on purpose.");
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "The secret probe got {Request}")]
    private static partial void LogRequest(ILogger logger, SecretCreate request);
}

/// <summary>The probe's request: a name and the secret.</summary>
public sealed record SecretCreate([property: Required, StringLength(100)] string Name, [property: Required] SecretValue Value);

/// <summary>The probe's answer: the name and the protected length, never the secret.</summary>
public sealed record SecretCreated(string Name, int ProtectedLength);

/// <summary>How the open probe should try: another scope, purpose or context, or changed bytes.</summary>
public sealed record SecretOpen(string? AsProject = null, bool Instance = false, string? Purpose = null, string? Context = null, int? FlipByte = null, int? Truncate = null);

/// <summary>The protected bytes the probe stored, by project and name.</summary>
public sealed class SecretProbeStore
{
    public ConcurrentDictionary<(ProjectId Project, string Name), byte[]> Values { get; } = new();
}

/// <summary>Helpers for the secrets tests.</summary>
internal static class SecretsTestHelpers
{
    /// <summary>Runs work in a scope whose tenant context is set to <paramref name="actor"/>, or left unset.</summary>
    public static async Task<T> InScopeAsync<T>(this OrvanoAppFactory factory, Func<IServiceProvider, Task<T>> work, Actor? actor = null)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        if (actor is not null)
        {
            scope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(actor);
        }

        return await work(scope.ServiceProvider);
    }

    public static Task<byte[]> ProtectAsync(this OrvanoAppFactory factory, SecretScope scope, string value, string? context = "ctx", string purpose = SecretProbes.Purpose, Actor? actor = null) =>
        factory.InScopeAsync(services => services.GetRequiredService<ISecretProtector>().ProtectAsync(scope, purpose, new SecretValue(value), context, TestContext.Current.CancellationToken), actor);

    public static async Task<string> UnprotectAsync(this OrvanoAppFactory factory, SecretScope scope, byte[] bytes, string? context = "ctx", string purpose = SecretProbes.Purpose) =>
        (await factory.InScopeAsync(services => services.GetRequiredService<ISecretProtector>().UnprotectAsync(scope, purpose, bytes, context, TestContext.Current.CancellationToken))).Reveal();

    public static async Task<SecretFailure> FailureAsync(Func<Task> action) =>
        (await Assert.ThrowsAsync<SecretProtectionException>(action)).Reason;

    /// <summary>Settings for a host with these master keys and the cache off unless asked.</summary>
    public static Dictionary<string, string> Keys(string current, string? previous = null, bool cache = false)
    {
        var settings = new Dictionary<string, string> { ["Secrets:MasterKey"] = current };
        if (previous is not null)
        {
            settings["Secrets:PreviousMasterKeys"] = previous;
        }

        if (!cache)
        {
            settings["Secrets:DataKeyCacheTtl"] = "00:00:00";
        }

        return settings;
    }
}
