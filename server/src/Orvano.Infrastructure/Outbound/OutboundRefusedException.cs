namespace Orvano.Infrastructure.Outbound;

/// <summary>Why the guard refused a connect.</summary>
public enum OutboundRefusal
{
    /// <summary>An address the host resolved to, or the literal, is not allowed (spec 0057, AC-13).</summary>
    AddressNotAllowed,

    /// <summary>The host did not resolve, or resolved to no address.</summary>
    DnsFailed,
}

/// <summary>
/// Thrown by <see cref="GuardedConnector"/> before any socket opens. The message names the host only, never a path,
/// query or the addresses it resolved to.
/// </summary>
public sealed class OutboundRefusedException : Exception
{
    /// <summary>Creates the exception.</summary>
    public OutboundRefusedException()
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    public OutboundRefusedException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and an inner exception.</summary>
    public OutboundRefusedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Creates the exception for a refusal.</summary>
    public OutboundRefusedException(OutboundRefusal refusal, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Refusal = refusal;
    }

    /// <summary>Why.</summary>
    public OutboundRefusal Refusal { get; }
}
