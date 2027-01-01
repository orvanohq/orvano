using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Npgsql;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Database;

namespace Orvano.UnitTests;

/// <summary>What a failed credential lookup is logged as (spec 0010, amended 2026-12-31): an outage warns, a statement refused for good is an error.</summary>
public sealed class DatabaseFailuresTests
{
    [Theory]
    [InlineData("42703", LogLevel.Error)] // no such column
    [InlineData("42501", LogLevel.Error)] // no right
    [InlineData("28P01", LogLevel.Error)] // wrong password
    [InlineData("57014", LogLevel.Warning)] // stopped by a timeout
    [InlineData("57P01", LogLevel.Warning)] // the server is shutting down
    [InlineData("57P03", LogLevel.Warning)] // the server is starting
    [InlineData("53300", LogLevel.Warning)] // too many connections
    [InlineData("40001", LogLevel.Warning)] // serialization
    public void A_refusal_by_postgres_is_an_error_only_when_waiting_does_not_fix_it(string state, LogLevel level)
    {
        var exception = new PostgresException("refused", "ERROR", "ERROR", state);

        Assert.True(DatabaseFailures.IsTransient(exception));
        Assert.Equal(level, DatabaseFailures.LevelOf(exception));
    }

    [Fact]
    public void A_database_that_cannot_be_reached_is_a_warning()
    {
        Exception[] outages = [new NpgsqlException("gone"), new SocketException(), new TimeoutException(), new DatabaseNotReadyException()];
        Assert.All(outages, e => Assert.Equal(LogLevel.Warning, DatabaseFailures.LevelOf(e)));
    }
}
