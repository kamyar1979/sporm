using System.Data;
using System.Data.Common;

namespace Sporm;

/// <summary>
/// A transaction, which all the calls of its instances belong to. It is rolled back when it is disposed
/// before <see cref="Commit"/>.
/// </summary>
/// <remarks>
/// All the calls share one connection, so they can not run concurrently, and the rows of a call must be
/// completely read before the next one.
/// </remarks>
public sealed class SpormTransaction : IDisposable, IAsyncDisposable
{
    private enum State
    {
        Active,
        Ended,
        CommitFailed
    }

    private readonly Configuration _configuration;
    private readonly DbConnection _connection;
    private readonly DbTransaction _transaction;
    private State _state = State.Active;

    private SpormTransaction(Configuration configuration, DbConnection connection, DbTransaction transaction)
    {
        _configuration = configuration;
        _connection = connection;
        _transaction = transaction;
    }

    internal static SpormTransaction Begin(Configuration configuration, IsolationLevel isolationLevel)
    {
        var connection = ConnectionTracker.CreateConnection(configuration);
        try
        {
            connection.Open();
            return new SpormTransaction(configuration, connection, connection.BeginTransaction(isolationLevel));
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    internal static async Task<SpormTransaction> BeginAsync(Configuration configuration,
        IsolationLevel isolationLevel, CancellationToken cancellationToken)
    {
        var connection = ConnectionTracker.CreateConnection(configuration);
        try
        {
            await connection.OpenAsync(cancellationToken);
            return new SpormTransaction(configuration, connection,
                await connection.BeginTransactionAsync(isolationLevel, cancellationToken));
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Creates an instance whose calls belong to this transaction. Disposing it does not end the transaction.
    /// </summary>
    public T CreateInstance<T>() where T : class => StoredProcedureProxy.Create<T>(_configuration, this);

    /// <summary>
    /// Creates a dynamic database whose calls belong to this transaction. Disposing it does not end the transaction.
    /// </summary>
    public dynamic CreateInstance() => new DynamicDatabase(_configuration, this);

    /// <summary>
    /// Saves the changes. No call is possible afterwards, even if this fails.
    /// </summary>
    public void Commit()
    {
        EnsureActive();
        _state = State.CommitFailed;
        _transaction.Commit();
        _state = State.Ended;
    }

    /// <inheritdoc cref="Commit"/>
    public async Task CommitAsync(CancellationToken cancellationToken = default)
    {
        EnsureActive();
        _state = State.CommitFailed;
        await _transaction.CommitAsync(cancellationToken);
        _state = State.Ended;
    }

    /// <summary>
    /// Discards the changes. No call is possible afterwards.
    /// </summary>
    public void Rollback()
    {
        // Calling this in a `catch` block must not hide the error of the commit.
        if (_state == State.CommitFailed)
        {
            Dispose();
            return;
        }

        EnsureActive();
        _state = State.Ended;
        _transaction.Rollback();
    }

    /// <inheritdoc cref="Rollback"/>
    public async Task RollbackAsync(CancellationToken cancellationToken = default)
    {
        if (_state == State.CommitFailed)
        {
            await DisposeAsync();
            return;
        }

        EnsureActive();
        _state = State.Ended;
        await _transaction.RollbackAsync(cancellationToken);
    }

    /// <summary>
    /// Makes the command a part of this transaction.
    /// </summary>
    internal void Attach(DbCommand command)
    {
        // Some providers ignore a completed transaction, and would save the changes of the call immediately.
        EnsureActive();
        command.Connection = _connection;
        command.Transaction = _transaction;
    }

    private void EnsureActive()
    {
        if (_state != State.Active)
            throw new InvalidOperationException("The transaction is already committed, rolled back or disposed.");
    }

    /// <summary>
    /// Closes the connection, and rolls back the transaction if it is not committed.
    /// </summary>
    public void Dispose()
    {
        _state = State.Ended;
        try
        {
            _transaction.Dispose();
        }
        finally
        {
            _connection.Dispose();
        }
    }

    /// <inheritdoc cref="Dispose"/>
    public async ValueTask DisposeAsync()
    {
        _state = State.Ended;
        try
        {
            await _transaction.DisposeAsync();
        }
        finally
        {
            await _connection.DisposeAsync();
        }
    }
}
