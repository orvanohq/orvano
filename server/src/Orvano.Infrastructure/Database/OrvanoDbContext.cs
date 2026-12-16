using Microsoft.EntityFrameworkCore;
using Orvano.Wire;
using Orvano.Wire.Ids;

namespace Orvano.Infrastructure.Database;

/// <summary>
/// The base of every Orvano DbContext. Every <c>SaveChanges</c> opens a transaction, so the project wall interceptor
/// always runs (spec 0005, "The second wall"), and every ID type and <see cref="ActorType"/> has its converter.
/// </summary>
public abstract class OrvanoDbContext : DbContext
{
    /// <summary>Creates the context and turns on a transaction for every <c>SaveChanges</c>.</summary>
    protected OrvanoDbContext(DbContextOptions options)
        : base(options) => Database.AutoTransactionBehavior = AutoTransactionBehavior.Always;

    /// <inheritdoc />
    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        ArgumentNullException.ThrowIfNull(configurationBuilder);
        configurationBuilder.Properties<OrganizationId>().HaveConversion<OrvanoIdValueConverter<OrganizationId>>();
        configurationBuilder.Properties<AccountId>().HaveConversion<OrvanoIdValueConverter<AccountId>>();
        configurationBuilder.Properties<MemberId>().HaveConversion<OrvanoIdValueConverter<MemberId>>();
        configurationBuilder.Properties<AccountSessionId>().HaveConversion<OrvanoIdValueConverter<AccountSessionId>>();
        configurationBuilder.Properties<ProjectId>().HaveConversion<OrvanoIdValueConverter<ProjectId>>();
        configurationBuilder.Properties<PlatformId>().HaveConversion<OrvanoIdValueConverter<PlatformId>>();
        configurationBuilder.Properties<ApiKeyId>().HaveConversion<OrvanoIdValueConverter<ApiKeyId>>();
        configurationBuilder.Properties<AgentTokenId>().HaveConversion<OrvanoIdValueConverter<AgentTokenId>>();
        configurationBuilder.Properties<ApprovalId>().HaveConversion<OrvanoIdValueConverter<ApprovalId>>();
        configurationBuilder.Properties<OAuthClientId>().HaveConversion<OrvanoIdValueConverter<OAuthClientId>>();
        configurationBuilder.Properties<UserId>().HaveConversion<OrvanoIdValueConverter<UserId>>();
        configurationBuilder.Properties<AuditEventId>().HaveConversion<OrvanoIdValueConverter<AuditEventId>>();
        configurationBuilder.Properties<EventId>().HaveConversion<OrvanoIdValueConverter<EventId>>();
        configurationBuilder.Properties<RequestId>().HaveConversion<OrvanoIdValueConverter<RequestId>>();
        configurationBuilder.Properties<InvitationId>().HaveConversion<OrvanoIdValueConverter<InvitationId>>();
        configurationBuilder.Properties<SigningKeyId>().HaveConversion<OrvanoIdValueConverter<SigningKeyId>>();
        configurationBuilder.Properties<UserSessionId>().HaveConversion<OrvanoIdValueConverter<UserSessionId>>();
        configurationBuilder.Properties<EmailId>().HaveConversion<OrvanoIdValueConverter<EmailId>>();
        configurationBuilder.Properties<UserIdentityId>().HaveConversion<OrvanoIdValueConverter<UserIdentityId>>();
        configurationBuilder.Properties<DatabaseId>().HaveConversion<OrvanoIdValueConverter<DatabaseId>>();
        configurationBuilder.Properties<BucketId>().HaveConversion<OrvanoIdValueConverter<BucketId>>();
        configurationBuilder.Properties<FileId>().HaveConversion<OrvanoIdValueConverter<FileId>>();
        configurationBuilder.Properties<UploadId>().HaveConversion<OrvanoIdValueConverter<UploadId>>();
        configurationBuilder.Properties<EmailTopicId>().HaveConversion<OrvanoIdValueConverter<EmailTopicId>>();
        configurationBuilder.Properties<FunctionId>().HaveConversion<OrvanoIdValueConverter<FunctionId>>();
        configurationBuilder.Properties<BuildId>().HaveConversion<OrvanoIdValueConverter<BuildId>>();
        configurationBuilder.Properties<DeploymentId>().HaveConversion<OrvanoIdValueConverter<DeploymentId>>();
        configurationBuilder.Properties<RunId>().HaveConversion<OrvanoIdValueConverter<RunId>>();
        configurationBuilder.Properties<TriggerId>().HaveConversion<OrvanoIdValueConverter<TriggerId>>();
        configurationBuilder.Properties<EmailSendId>().HaveConversion<OrvanoIdValueConverter<EmailSendId>>();
        configurationBuilder.Properties<EmailTemplateId>().HaveConversion<OrvanoIdValueConverter<EmailTemplateId>>();
        configurationBuilder.Properties<ActorType>().HaveConversion<ActorTypeValueConverter>();
    }
}
