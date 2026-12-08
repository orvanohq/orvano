using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Orvano.Contracts;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Email.AccountEmails;
using Orvano.Modules.Email.AuthEmails;
using Orvano.Modules.Email.Messages;
using Orvano.Modules.Email.Persistence;
using Orvano.Modules.Email.Smtp;
using Orvano.Modules.Email.Templates;
using Orvano.Wire.Api;
using Orvano.Wire.Events;

namespace Orvano.Modules.Email;

/// <summary>The Email module's two public entry points (spec 0017).</summary>
public static class EmailModule
{
    /// <summary>
    /// Registers the module: the <c>Email</c> settings (checked at startup), its DbContext on the <c>email</c> schema,
    /// the SMTP sender, the auth email seam (<see cref="IAuthEmails"/>) with its jobs, consumer and daily trim, the
    /// account email seam (<see cref="IAccountEmails"/>, spec 0024) with its job and list, its events, errors and meter.
    /// </summary>
    public static IServiceCollection AddEmailModule(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddOptions<EmailOptions>().BindConfiguration(EmailOptions.Section).ValidateOnStart();
        services.AddSingleton<IValidateOptions<EmailOptions>, EmailOptionsValidator>();
        services.AddOrvanoDbContext<EmailDbContext>(EmailDbContext.Schema);
        services.AddMetrics();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<EmailMetrics>();
        services.TryAddSingleton(new SmtpCertificateTrust());
        services.AddSingleton<SmtpSender>();
        services.AddScoped<SmtpSettingsReader>();
        services.AddScoped<IAuthEmails, AuthEmails.AuthEmails>();
        services.AddJob<SendAuthEmailPayload, SendAuthEmailJob>(EmailJobs.SendAuth);
        services.AddScoped<IAccountEmails, AccountEmails.AccountEmails>();
        services.AddJob<SendAccountEmailPayload, SendAccountEmailJob>(EmailJobs.SendAccount);
        services.AddEventConsumer<EmailProjectsConsumer>();
        services.AddEventConsumer<EmailUsersConsumer>();
        services.AddJob<EmailProjectRef, ForgetProjectJob>(EmailJobs.ForgetProject);
        services.AddJob<NoPayload, TrimMessagesJob>(EmailJobs.TrimMessages);
        services.AddSchedule(EmailJobs.TrimMessages.Kind, EmailJobs.TrimCron, EmailJobs.TrimMessages, NoPayload.Value);

        services.AddErrors([.. EmailErrors.All]);
        services.AddEvents(
            SmtpSettingsUpdated.Definition,
            SmtpSettingsDeleted.Definition,
            AuthTemplateUpdated.Definition,
            AuthTemplateReset.Definition);
        return services;
    }

    /// <summary>
    /// Maps <c>/v1/email/smtp</c> and <c>/v1/email/account_messages</c> (admins only) and <c>/v1/email/auth_templates</c>
    /// and <c>/v1/email/messages</c> (in the project), tagged <c>management</c>.
    /// </summary>
    public static IEndpointRouteBuilder MapEmailEndpoints(this RouteGroupBuilder v1)
    {
        ArgumentNullException.ThrowIfNull(v1);
        var email = v1.MapGroup("/email");
        SmtpSettingsEndpoints.Map(email.MapGroup("/smtp").WithSurface(ApiSurface.Management));
        AuthTemplateEndpoints.Map(email.MapGroup("/auth_templates").WithSurface(ApiSurface.Management).RequiresProject());
        EmailMessageEndpoints.Map(email.MapGroup("/messages").WithSurface(ApiSurface.Management).RequiresProject());
        AccountMessageEndpoints.Map(email.MapGroup("/account_messages").WithSurface(ApiSurface.Management));
        return v1;
    }
}
