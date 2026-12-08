using System.Text.Json.Serialization;
using Orvano.Wire.Api;
using Orvano.Wire.Audit;
using Orvano.Wire.Contract;
using Orvano.Wire.DryRun;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;
using Orvano.Wire.Json;

namespace Orvano.Wire;

/// <summary>
/// The source generated JSON context for every type in <c>Orvano.Wire</c>: snake_case property names, enums as their
/// lowercase names, IDs as prefixed strings, timestamps as UTC with six fraction digits. AOT safe, shared by the
/// server and the CLI.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    Converters = [typeof(UtcTimestampConverter)])]
[JsonSerializable(typeof(Actor))]
[JsonSerializable(typeof(ActorType))]
[JsonSerializable(typeof(ApiSurface))]
[JsonSerializable(typeof(ProjectCreated))]
[JsonSerializable(typeof(ProjectRenamed))]
[JsonSerializable(typeof(ProjectDeleted))]
[JsonSerializable(typeof(PlatformCreated))]
[JsonSerializable(typeof(PlatformUpdated))]
[JsonSerializable(typeof(PlatformDeleted))]
[JsonSerializable(typeof(ApiKeyCreated))]
[JsonSerializable(typeof(ApiKeyRenamed))]
[JsonSerializable(typeof(ApiKeyRevoked))]
[JsonSerializable(typeof(ApiKeyRolled))]
[JsonSerializable(typeof(SigningKeyCreated))]
[JsonSerializable(typeof(SigningKeyDeleted))]
[JsonSerializable(typeof(SigningKeySuperseded))]
[JsonSerializable(typeof(SigningKeyRevoked))]
[JsonSerializable(typeof(UserCreated))]
[JsonSerializable(typeof(UserSessionCreated))]
[JsonSerializable(typeof(UserSessionEnded))]
[JsonSerializable(typeof(UserVerificationRequested))]
[JsonSerializable(typeof(UserEmailVerified))]
[JsonSerializable(typeof(UserPasswordResetRequested))]
[JsonSerializable(typeof(UserPasswordChanged))]
[JsonSerializable(typeof(MagicLinkRequested))]
[JsonSerializable(typeof(PasscodeRequested))]
[JsonSerializable(typeof(UserIdentityLinked))]
[JsonSerializable(typeof(OAuthProviderUpdated))]
[JsonSerializable(typeof(OAuthProviderDeleted))]
[JsonSerializable(typeof(SecuritySettingsUpdated))]
[JsonSerializable(typeof(MigrationPlanned))]
[JsonSerializable(typeof(MigrationApplied))]
[JsonSerializable(typeof(MigrationDiscarded))]
[JsonSerializable(typeof(InstanceClaimed))]
[JsonSerializable(typeof(AccountSignedIn))]
[JsonSerializable(typeof(AccountSignedOut))]
[JsonSerializable(typeof(AccountUpdated))]
[JsonSerializable(typeof(AccountPasswordChanged))]
[JsonSerializable(typeof(AccountPasswordReset))]
[JsonSerializable(typeof(AccountPasswordResetRequested))]
[JsonSerializable(typeof(OrganizationCreated))]
[JsonSerializable(typeof(MemberAdded))]
[JsonSerializable(typeof(MemberRoleChanged))]
[JsonSerializable(typeof(MemberRemoved))]
[JsonSerializable(typeof(InvitationCreated))]
[JsonSerializable(typeof(InvitationRevoked))]
[JsonSerializable(typeof(InvitationAccepted))]
[JsonSerializable(typeof(AccountDeleted))]
[JsonSerializable(typeof(AuditLogTrimmed))]
[JsonSerializable(typeof(AuditEvent))]
[JsonSerializable(typeof(AuditActorType))]
[JsonSerializable(typeof(EventEnvelope))]
[JsonSerializable(typeof(ErrorCatalogDocument))]
[JsonSerializable(typeof(EventCatalogDocument))]
[JsonSerializable(typeof(Problem))]
[JsonSerializable(typeof(FieldError))]
[JsonSerializable(typeof(DryRunResult))]
[JsonSerializable(typeof(OrganizationId))]
[JsonSerializable(typeof(AccountId))]
[JsonSerializable(typeof(MemberId))]
[JsonSerializable(typeof(AccountSessionId))]
[JsonSerializable(typeof(ProjectId))]
[JsonSerializable(typeof(PlatformId))]
[JsonSerializable(typeof(ApiKeyId))]
[JsonSerializable(typeof(AgentTokenId))]
[JsonSerializable(typeof(UserId))]
[JsonSerializable(typeof(AuditEventId))]
[JsonSerializable(typeof(EventId))]
[JsonSerializable(typeof(RequestId))]
[JsonSerializable(typeof(JobId))]
[JsonSerializable(typeof(ScheduleId))]
[JsonSerializable(typeof(InvitationId))]
[JsonSerializable(typeof(SigningKeyId))]
[JsonSerializable(typeof(UserSessionId))]
[JsonSerializable(typeof(UserIdentityId))]
[JsonSerializable(typeof(EmailId))]
[JsonSerializable(typeof(MigrationId))]
[JsonSerializable(typeof(SmtpSettingsUpdated))]
[JsonSerializable(typeof(SmtpSettingsDeleted))]
[JsonSerializable(typeof(AuthTemplateUpdated))]
[JsonSerializable(typeof(AuthTemplateReset))]
[JsonSerializable(typeof(EventActor))]
public sealed partial class OrvanoJsonContext : JsonSerializerContext;
