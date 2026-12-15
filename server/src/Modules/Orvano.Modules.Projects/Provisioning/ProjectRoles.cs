using Orvano.Contracts;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Projects.Provisioning;

/// <summary><see cref="IProjectRoles"/> (spec 0092, AC-15) over the provisioner's own role and repair code.</summary>
internal sealed class ProjectRoles(ProjectProvisioner provisioner) : IProjectRoles
{
    public Task EnsureRolesAsync(IReadOnlyList<ProjectId> projects, CancellationToken cancellationToken) =>
        provisioner.EnsureRolesAsync(projects, cancellationToken);

    public Task RepairAllAsync(CancellationToken cancellationToken) => provisioner.RepairAllAsync(cancellationToken);
}
