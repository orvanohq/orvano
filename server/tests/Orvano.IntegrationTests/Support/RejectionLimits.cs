using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orvano.Infrastructure.Api.Access;

namespace Orvano.IntegrationTests;

/// <summary>
/// Keeps a burst of refused lookups inside one <see cref="RejectionLimiter"/> window. The limiter's windows are whole
/// minutes of the clock, so a test that counts to <see cref="RejectionLimiter.MaxRejectedPerWindow"/> on the system clock
/// fails whenever a minute ends partway through. A test whose host can take a whole <see cref="ManualClock"/> passes that;
/// one that needs the real clock elsewhere (an ID token's times, say) pins only the limiters with <see cref="Pin"/>.
/// </summary>
public static class RejectionLimits
{
    /// <summary>Registers every keyed <see cref="RejectionLimiter"/> again on <paramref name="clock"/>, leaving the host's own clock alone.</summary>
    public static void Pin(IServiceCollection services, TimeProvider clock)
    {
        var keys = services.Where(d => d.ServiceType == typeof(RejectionLimiter) && d.IsKeyedService).Select(d => d.ServiceKey).Distinct().ToList();
        Assert.NotEmpty(keys);
        foreach (var key in keys)
        {
            services.RemoveAllKeyed<RejectionLimiter>(key);
            services.AddKeyedSingleton(key, (_, _) => new RejectionLimiter(clock));
        }
    }
}
