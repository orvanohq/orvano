using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Pipeline;
using Orvano.Wire.Events;

namespace Orvano.Infrastructure.Audit;

/// <summary>Registers the audit log's reading and retention (spec 0014).</summary>
public static class AuditServiceCollectionExtensions
{
    /// <summary>
    /// Registers the <c>Audit</c> settings (checked at startup; an error names the setting), <c>audit_events.list</c>
    /// and <c>audit_events.get</c> (mapped by <c>MapV1</c>), their errors, the <c>audit_log.trimmed</c> event, the
    /// hourly <c>audit.trim</c> job and the <c>Orvano.Audit</c> meter. Call it after <c>AddOrvanoDatabase</c> and
    /// <c>AddOrvanoPipeline</c>.
    /// </summary>
    public static IServiceCollection AddOrvanoAudit(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<AuditOptions>().BindConfiguration(AuditOptions.Section).ValidateOnStart();
        services.AddSingleton<IValidateOptions<AuditOptions>, AuditOptionsValidator>();

        services.AddMetrics();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<AuditMetrics>();
        services.TryAddSingleton<AuditQuery>();

        services.AddErrors([.. AuditErrors.All]);
        services.AddEvents(AuditLogTrimmed.Definition);
        services.AddJob<NoPayload, AuditTrimJob>(AuditJobs.Trim);
        services.AddSchedule(AuditJobs.Trim.Kind, AuditJobs.TrimCron, AuditJobs.Trim, NoPayload.Value);
        services.AddV1Endpoints(AuditEndpoints.Map);
        services.AddV1Endpoints(AuditEndpoints.MapAgent);
        return services;
    }
}
