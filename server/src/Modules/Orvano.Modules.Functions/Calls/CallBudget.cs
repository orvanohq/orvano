using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Api.Requests;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Functions.Calls;

/// <summary>
/// The call bodies one process holds at once (spec 0062, AC-2): every call in progress holds the bytes of its body that have
/// arrived from <c>Functions:Calls:MaxInFlightBytes</c>, and one project's calls together at most
/// <see cref="CallOptions.MaxProjectInFlightBytes"/>, so no project's callers can use it all. Singleton.
/// </summary>
internal sealed class CallBudget(IOptions<FunctionsOptions> options)
{
    private readonly IOptions<FunctionsOptions> _options = options;
    private readonly Lock _gate = new();
    private readonly Dictionary<ProjectId, long> _perProject = [];
    private long _held;

    /// <summary>The refusal of a call whose body finds no room (AC-10).</summary>
    public static CallProblem Busy { get; } = new(FunctionsErrors.CallBusy, "The project or this server holds as many call bodies as it may.", null, 1);

    /// <summary>
    /// A call's reservation, which holds nothing until it grows. One that cannot grow answers <c>503</c> <c>function_call.busy</c>.
    /// </summary>
    public IBodyReservation Open(ProjectId projectId) => new Reservation(this, projectId);

    /// <summary>The bytes held now, for tests.</summary>
    public long Held
    {
        get
        {
            lock (_gate)
            {
                return _held;
            }
        }
    }

    private sealed class Reservation(CallBudget budget, ProjectId projectId) : IBodyReservation
    {
        private long _bytes;
        private bool _ended;

        public bool TryGrow(long bytes)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(bytes);
            var limits = budget._options.Value.Calls;
            lock (budget._gate)
            {
                var project = budget._perProject.GetValueOrDefault(projectId);
                if (_ended || budget._held + bytes > limits.MaxInFlightBytes || project + bytes > limits.MaxProjectInFlightBytes)
                {
                    return false;
                }

                budget._held += bytes;
                budget._perProject[projectId] = project + bytes;
                _bytes += bytes;
                return true;
            }
        }

        public void Dispose()
        {
            lock (budget._gate)
            {
                _ended = true;
                budget._held -= _bytes;
                var left = budget._perProject.GetValueOrDefault(projectId) - _bytes;
                _bytes = 0;
                if (left == 0)
                {
                    budget._perProject.Remove(projectId);
                }
                else
                {
                    budget._perProject[projectId] = left;
                }
            }
        }
    }
}
