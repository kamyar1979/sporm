using System.Data;
using System.Data.Common;
using System.Reflection;

namespace Sporm;

/// <summary>
/// Runs the commands of static and dynamic databases, and releases their connections afterwards.
/// </summary>
internal sealed class CommandExecutor : IDisposable, IAsyncDisposable
{
    private readonly Configuration _configuration;
    private readonly ResultExtractor _extractor;

    public CommandExecutor(Configuration configuration, SpormTransaction? transaction = null)
    {
        _configuration = configuration;
        Connections = new ConnectionTracker(configuration, transaction);
        _extractor = new ResultExtractor(configuration, Connections);
    }

    public ConnectionTracker Connections { get; }

    /// <summary>
    /// Opens the connection of the command. It is already open in a transaction.
    /// </summary>
    public static void Open(DbCommand command)
    {
        if (command.Connection!.State != ConnectionState.Open)
            command.Connection.Open();
    }

    public object? Extract(DbCommand command, Type returnType) => _extractor.Extract(command, returnType);

    public void ExecuteNonQuery(DbCommand command)
    {
        try
        {
            command.ExecuteNonQuery();
        }
        finally
        {
            Connections.Release(command.Connection);
        }
    }

    public async Task ExecuteNonQueryAsync(DbCommand command)
    {
        var connection = command.Connection!;
        try
        {
            if (connection.State != ConnectionState.Open)
                await connection.OpenAsync();
            await command.ExecuteNonQueryAsync();
        }
        finally
        {
            await Connections.ReleaseAsync(connection);
        }
    }

    /// <summary>
    /// Runs the command, and gets the stored procedure return value as a value, or as a Task for async methods.
    /// </summary>
    public object? ExecuteReturnValue(DbCommand command, Type resultType, bool isAsync)
    {
        var returnValue = _configuration.ProviderFactory.CreateParameter()
                          ?? throw new InvalidOperationException("The provider factory did not create a parameter.");
        returnValue.Direction = ParameterDirection.ReturnValue;
        returnValue.ParameterName = Utils.ReturnValue;
        returnValue.DbType = resultType.ToClrType(_configuration);
        command.Parameters.Add(returnValue);

        if (isAsync)
        {
            return typeof(CommandExecutor)
                .GetMethod(nameof(ExecuteReturnValueAsync), BindingFlags.Instance | BindingFlags.NonPublic)!
                .MakeGenericMethod(resultType)
                .Invoke(this, [command, returnValue]);
        }

        ExecuteNonQuery(command);
        return ConvertReturnValue(returnValue.Value, resultType);
    }

    private async Task<T?> ExecuteReturnValueAsync<T>(DbCommand command, DbParameter returnValue)
    {
        await ExecuteNonQueryAsync(command);
        return (T?)ConvertReturnValue(returnValue.Value, typeof(T));
    }

    private static object? ConvertReturnValue(object? value, Type returnType)
    {
        if (value is null or DBNull)
            return returnType.IsValueType ? Activator.CreateInstance(returnType) : null;

        return Convert.ChangeType(value, returnType);
    }

    public void Dispose() => Connections.Dispose();

    public ValueTask DisposeAsync() => Connections.DisposeAsync();
}
