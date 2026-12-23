using System.Net;
using System.Net.Sockets;

namespace Orvano.Executor.Guard;

/// <summary>
/// Whether a request comes from the executor (spec 0101, AC-12): its address is one that <c>Guard:ExecutorHost</c> has
/// now. The name is looked up for every request and never remembered, because Docker gives the address of a stopped
/// container to the next one at once. Its own DNS answers from memory, on the guard's internal networks only.
/// </summary>
internal sealed class ExecutorCaller(GuardSettings settings)
{
    /// <exception cref="HttpRequestException">Docker's DNS did not answer now, so nobody can be told apart.</exception>
    public async Task<bool> IsAsync(IPAddress? address, CancellationToken ct)
    {
        if (address is null)
        {
            return false;
        }

        var caller = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        try
        {
            return (await Dns.GetHostAddressesAsync(settings.ExecutorHost, ct)).Contains(caller);
        }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.TryAgain)
        {
            throw new HttpRequestException(HttpRequestError.NameResolutionError, "the executor's name could not be looked up", e);
        }
        catch (SocketException)
        {
            // The executor is not up: nobody may call.
            return false;
        }
    }
}
