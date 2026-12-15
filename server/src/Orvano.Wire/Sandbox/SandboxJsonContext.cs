using System.Text.Json.Serialization;
using Orvano.Wire.Errors;

namespace Orvano.Wire.Sandbox;

/// <summary>
/// The source generated JSON context for the executor's control API (spec 0053): snake_case names, nulls left out.
/// Kept apart from <see cref="OrvanoJsonContext"/> because these types are internal to <c>orvano</c> and the
/// executor and never part of the public contract.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(SandboxInvocationRequest))]
[JsonSerializable(typeof(SandboxInvocationResult))]
[JsonSerializable(typeof(SandboxBuildRequest))]
[JsonSerializable(typeof(SandboxBuildLine))]
[JsonSerializable(typeof(SandboxStatus))]
[JsonSerializable(typeof(SandboxImage))]
[JsonSerializable(typeof(SandboxSiteRequest))]
[JsonSerializable(typeof(SandboxSiteHead))]
[JsonSerializable(typeof(SandboxSiteLogs))]
[JsonSerializable(typeof(Problem))]
public sealed partial class SandboxJsonContext : JsonSerializerContext;
