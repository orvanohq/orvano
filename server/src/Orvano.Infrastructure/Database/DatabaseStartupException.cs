namespace Orvano.Infrastructure.Database;

/// <summary>A startup step found a problem that a retry cannot fix. Startup stops with exit code 1.</summary>
public sealed class DatabaseStartupException : Exception
{
    /// <summary>Creates the exception.</summary>
    public DatabaseStartupException()
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    public DatabaseStartupException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and a cause.</summary>
    public DatabaseStartupException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
