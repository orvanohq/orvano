using System.Text.Json.Serialization;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Wire;

/// <summary>
/// The source generated JSON context for every type in <c>Orvano.Wire</c>: snake_case property names, enums as their
/// lowercase names, IDs as prefixed strings. AOT safe, shared by the server and the CLI.
/// </summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(Actor))]
[JsonSerializable(typeof(ActorType))]
[JsonSerializable(typeof(ProjectCreated))]
[JsonSerializable(typeof(OrganizationId))]
[JsonSerializable(typeof(AccountId))]
[JsonSerializable(typeof(MemberId))]
[JsonSerializable(typeof(ProjectId))]
[JsonSerializable(typeof(PlatformId))]
[JsonSerializable(typeof(ApiKeyId))]
[JsonSerializable(typeof(AgentTokenId))]
[JsonSerializable(typeof(UserId))]
[JsonSerializable(typeof(AuditEventId))]
[JsonSerializable(typeof(EventId))]
[JsonSerializable(typeof(RequestId))]
public sealed partial class OrvanoJsonContext : JsonSerializerContext;
