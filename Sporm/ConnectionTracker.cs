using System.Collections.Concurrent;
using System.Data.Common;

namespace Sporm;

/// <summary>
/// Creates one connection for each call, and closes the ones which are still in use when the database is disposed.
/// The calls of a transaction use its connection instead, which is not closed here.
/// </summary>
internal sealed class ConnectionTracker(Configuration configuration, SpormTransaction? transaction = null)
    : IDisposable, IAsyncDisposable
{
    private readonly ConcurrentDictionary<DbConnection, bool> _connections = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Sets the connection of the command.
    /// </summary>
    public void Attach(DbCommand command)
    {
        if (transaction != null)
        {
            transaction.Attach(command);
            return;
        }

        var connection = CreateConnection(configuration);
        _connections[connection] = true;
        command.Connection = connection;
    }

    public static DbConnection CreateConnection(Configuration configuration)
    {
        var connection = configuration.ProviderFactory.CreateConnection()
                         ?? throw new InvalidOperationException("The provider factory did not create a connection.");
        connection.ConnectionString = configuration.ConnectionString;
        return connection;
    }

    /// <summary>
    /// Disposes the connection, unless it is already released, or belongs to a transaction.
    /// </summary>
    public void Release(DbConnection? connection)
    {
        if (connection != null && _connections.TryRemove(connection, out _))
            connection.Dispose();
    }

    /// <inheritdoc cref="Release"/>
    public ValueTask ReleaseAsync(DbConnection? connection) =>
        connection != null && _connections.TryRemove(connection, out _)
            ? connection.DisposeAsync()
            : ValueTask.CompletedTask;

    public void Dispose()
    {
        foreach (var connection in _connections.Keys)
            Release(connection);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var connection in _connections.Keys)
            await ReleaseAsync(connection);
    }
}
