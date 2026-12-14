using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Database;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.Users;

/// <summary>
/// <see cref="IUserCounts"/> (spec 0084, AC-5): one read only query on <c>auth.users</c> under the project's wall: every
/// user, and those whose <c>last_sign_in_at</c> is in each window.
/// </summary>
internal sealed class UserCountsReader(NpgsqlDataSource database) : IUserCounts
{
    private const string Count =
        """
        SELECT count(*), count(*) FILTER (WHERE last_sign_in_at >= $2), count(*) FILTER (WHERE last_sign_in_at >= $3)
        FROM auth.users WHERE project_id = $1
        """;

    public Task<UserCounts> CountAsync(ProjectId projectId, DateTimeOffset since24h, DateTimeOffset since7d, CancellationToken cancellationToken) =>
        WalledRead.SingleAsync(database, projectId, Count, r => new UserCounts(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2)), cancellationToken,
            WalledRead.Time(since24h), WalledRead.Time(since7d));
}
