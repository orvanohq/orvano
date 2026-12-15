using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Pipeline;

namespace Orvano.Infrastructure.Secrets;

/// <summary>Registers secrets encryption (spec 0009).</summary>
public static class SecretsServiceCollectionExtensions
{
    /// <summary>
    /// Registers the <c>Secrets</c> settings (checked at startup; an error names the setting), the keyring, the data key
    /// cache, <see cref="ISecretProtector"/>, <see cref="ISecretKeys"/>, the core startup task, the
    /// <c>secrets.rewrap</c> job and the <c>Orvano.Secrets</c> meter. Mandatory: the host always calls it, after
    /// <c>AddOrvanoDatabase</c> and <c>AddOrvanoPipeline</c>.
    /// </summary>
    public static IServiceCollection AddOrvanoSecrets(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<SecretsOptions>()
            .Bind(configuration.GetSection(SecretsOptions.Section))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<SecretsOptions>, SecretsOptionsValidator>();

        services.AddMetrics();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<SecretsMetrics>();
        services.TryAddSingleton<MasterKeyring>();
        services.TryAddSingleton<IKeyedHash, KeyedHash>();
        services.TryAddSingleton(provider => new BackupKeys(provider.GetRequiredService<MasterKeyring>()));
        services.TryAddSingleton<DataKeyCache>();
        services.TryAddSingleton<DataKeyStore>();
        services.TryAddSingleton<RewrapJobHooks>();

        services.TryAddScoped<SecretProtector>();
        services.TryAddScoped<ISecretProtector>(provider => provider.GetRequiredService<SecretProtector>());
        services.TryAddScoped<ISecretKeys, SecretKeys>();
        services.TryAddScoped<SecretsStartup>();

        services.AddJob<NoPayload, RewrapDataKeysJob>(SecretsJobs.Rewrap);
        return services;
    }
}
