using Microsoft.Extensions.Options;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Sites.Deployments;

/// <summary>
/// The upload slots of one process (spec 0076, AC-4): at most <c>Sites:Uploads:MaxConcurrent</c> uploads at once, and
/// at most <c>MaxConcurrentPerProject</c> of one project. Taken without waiting; the holder returns its slot on dispose.
/// </summary>
internal sealed class UploadGate(IOptions<SitesOptions> options)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<ProjectId, int> _perProject = [];
    private int _total;

    public Slot? TryEnter(ProjectId projectId)
    {
        var limits = options.Value.Uploads;
        lock (_gate)
        {
            var mine = _perProject.GetValueOrDefault(projectId);
            if (_total >= limits.MaxConcurrent || mine >= limits.MaxConcurrentPerProject)
            {
                return null;
            }

            _total++;
            _perProject[projectId] = mine + 1;
            return new Slot(this, projectId);
        }
    }

    private void Leave(ProjectId projectId)
    {
        lock (_gate)
        {
            _total--;
            if (--_perProject[projectId] == 0)
            {
                _perProject.Remove(projectId);
            }
        }
    }

    /// <summary>A held slot.</summary>
    internal sealed class Slot(UploadGate gate, ProjectId projectId) : IDisposable
    {
        private bool _left;

        public void Dispose()
        {
            if (!_left)
            {
                _left = true;
                gate.Leave(projectId);
            }
        }
    }
}
