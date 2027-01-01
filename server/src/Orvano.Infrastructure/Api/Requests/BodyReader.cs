using System.Buffers;
using System.Globalization;
using Microsoft.AspNetCore.Http;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Wire.Errors;

namespace Orvano.Infrastructure.Api.Requests;

/// <summary>
/// Room for one request's body in a budget requests share (spec 0062, AC-2). It starts empty and grows with the bytes that
/// arrive, so a caller uses the budget only for what it has sent; disposing it gives everything back.
/// </summary>
public interface IBodyReservation : IDisposable
{
    /// <summary>Takes room for <paramref name="bytes"/> more, or answers false and takes nothing when the budget has none.</summary>
    bool TryGrow(long bytes);
}

/// <summary>How reading a body ended.</summary>
public enum BodyReadEnd
{
    /// <summary>The whole body is there.</summary>
    Complete,

    /// <summary>It holds more bytes than it may.</summary>
    TooLarge,

    /// <summary>The budget has no room for it.</summary>
    NoRoom,

    /// <summary>It did not arrive in time.</summary>
    TooSlow,
}

/// <summary>Reads a whole request body into memory: at most so many bytes, within a time, each byte taken from a budget as it arrives.</summary>
public static class BodyReader
{
    /// <summary>
    /// The body, or null with the reason. <paramref name="timeout"/> covers the whole body, however often a byte arrives; a
    /// caller that goes away throws <see cref="OperationCanceledException"/>.
    /// </summary>
    public static async Task<(byte[]? Body, BodyReadEnd End)> ReadAsync(Stream source, long max, IBodyReservation? reservation, TimeSpan? timeout,
        TimeProvider time, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        using var deadline = timeout is { } limit ? new CancellationTokenSource(limit, time) : null;
        using var either = deadline is null ? null : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        using var buffer = new MemoryStream();
        var chunk = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            int read;
            while ((read = await source.ReadAsync(chunk, either?.Token ?? cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > max)
                {
                    return (null, BodyReadEnd.TooLarge);
                }

                if (reservation?.TryGrow(read) == false)
                {
                    return (null, BodyReadEnd.NoRoom);
                }

                buffer.Write(chunk, 0, read);
            }
        }
        catch (OperationCanceledException) when (deadline is { IsCancellationRequested: true } && !cancellationToken.IsCancellationRequested)
        {
            return (null, BodyReadEnd.TooSlow);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }

        return (buffer.ToArray(), BodyReadEnd.Complete);
    }

    /// <summary>Answers <c>408</c> <c>request.timeout</c> for a body that ended <see cref="BodyReadEnd.TooSlow"/>.</summary>
    public static Task TooSlowAsync(HttpContext context, TimeSpan timeout) =>
        ProblemWriter.For(context).WriteAsync(context, PlatformErrors.RequestTimeout,
            string.Create(CultureInfo.InvariantCulture, $"The whole body has to arrive within {timeout.TotalSeconds:0} seconds."));
}
