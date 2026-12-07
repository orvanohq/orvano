using System.Net;
using Orvano.Wire.Ids;

namespace Orvano.Infrastructure.Api.Access;

/// <summary>
/// Left on <c>HttpContext.Features</c> when a forwarding key vouched for the end user's address (spec 0026, AC-13): the
/// tenant context's client IP is now <paramref name="ClientIp"/>, and stage 7 also counts the request in the
/// <c>forward:&lt;key id&gt;</c> partition so a leaked key cannot send without bound.
/// </summary>
/// <param name="RealClientIp">The address the request really came from (the app server), or <see langword="null"/>.</param>
/// <param name="ClientIp">The forwarded address.</param>
/// <param name="KeyId">The forwarding key.</param>
public sealed record ForwardedClientIp(IPAddress? RealClientIp, IPAddress ClientIp, ApiKeyId KeyId);
