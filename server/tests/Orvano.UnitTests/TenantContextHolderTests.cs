using Orvano.Infrastructure.Tenancy;
using Orvano.Wire;
using Orvano.Wire.Ids;

namespace Orvano.UnitTests;

/// <summary>The scoped tenant context: set once, and loud when read too early (spec 0005, "Tenant context").</summary>
public sealed class TenantContextHolderTests
{
    [Fact]
    public void Reading_the_actor_before_it_is_set_throws()
    {
        var tenant = new TenantContextHolder();

        var error = Assert.Throws<InvalidOperationException>(() => tenant.Actor);

        Assert.Contains("no actor", error.Message, StringComparison.Ordinal);
        Assert.False(tenant.IsSet);
    }

    [Fact]
    public void Setting_it_exposes_the_actor_organization_and_project()
    {
        var tenant = new TenantContextHolder();
        var actor = new Actor(ActorType.Account, Guid.CreateVersion7(), "ada@orvano.example.com");
        var organization = OrganizationId.New();
        var project = ProjectId.New();

        tenant.Set(actor, organization, project);

        Assert.True(tenant.IsSet);
        Assert.Same(actor, tenant.Actor);
        Assert.Equal(organization, tenant.OrganizationId);
        Assert.Equal(project, tenant.ProjectId);
    }

    [Fact]
    public void Setting_it_a_second_time_in_the_same_scope_throws_and_keeps_the_first_values()
    {
        var tenant = new TenantContextHolder();
        var first = ProjectId.New();
        tenant.Set(Actor.System, projectId: first);

        Assert.Throws<InvalidOperationException>(() => tenant.Set(Actor.System, projectId: ProjectId.New()));

        Assert.Equal(first, tenant.ProjectId);
    }

    [Fact]
    public void Set_request_holds_the_request_id_and_ip_and_is_set_once()
    {
        var tenant = new TenantContextHolder();
        var requestId = RequestId.New();
        var ip = System.Net.IPAddress.Parse("203.0.113.9");

        tenant.SetRequest(requestId, ip);

        Assert.Equal(requestId, tenant.RequestId);
        Assert.Equal(ip, tenant.ClientIp);
        Assert.True(tenant.IsRequestSet);
        Assert.False(tenant.IsSet);
        Assert.Throws<InvalidOperationException>(() => tenant.SetRequest(RequestId.New(), null));
    }

    [Fact]
    public void After_set_request_the_caller_is_set_without_a_request_id_or_ip()
    {
        var tenant = new TenantContextHolder();
        var requestId = RequestId.New();
        tenant.SetRequest(requestId, null);

        Assert.Throws<InvalidOperationException>(() => tenant.Set(Actor.System, requestId: RequestId.New()));
        Assert.Throws<InvalidOperationException>(() => tenant.Set(Actor.System, clientIp: System.Net.IPAddress.Loopback));
        tenant.Set(Actor.System);

        Assert.True(tenant.IsSet);
        Assert.Equal(requestId, tenant.RequestId);
    }
}
