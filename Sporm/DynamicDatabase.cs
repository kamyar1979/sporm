namespace Sporm;

using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Dynamic;
using System.Reflection;

/// <summary>
/// This is a dynamic class representing a pseud database which its stored procedures is callable via method names.
/// </summary>
public class DynamicDatabase : DynamicObject, IDisposable, IAsyncDisposable
{
    private readonly Configuration _configuration;
    private readonly CommandExecutor _executor;

    public DynamicDatabase(Configuration configuration) : this(configuration, null)
    {
    }

    internal DynamicDatabase(Configuration configuration, SpormTransaction? transaction)
    {
        _configuration = configuration;
        _executor = new CommandExecutor(configuration, transaction);
    }
    
    private void CreateParameters(DbCommand command, CallInfo callInfo, IReadOnlyList<object?>? args)
    {
        var i = 0;
        if (callInfo.ArgumentNames.Count == 0)
        {
            var builder = _configuration.ProviderFactory.CreateCommandBuilder();
            builder?.GetType().GetMethod(Utils.DeriveParameters)?.Invoke(null, [command]);

            var j = 0;
            for (i = 0; i < callInfo.ArgumentCount; i++)
            {
                while (command.Parameters[i + j].Direction != ParameterDirection.Input
                       || command.Parameters.Count == i + j) j++;
                command.Parameters[i + j].Value = args![i];
            }
        }
        else
        {
            foreach (var item in callInfo.ArgumentNames)
            {
                if (_configuration.ProviderFactory.CreateParameter() is not { } param) continue;
                param.ParameterName = item;
                if (_configuration.Inflector != null)
                    param.ParameterName = _configuration.Inflector(param.ParameterName);
                param.Direction = ParameterDirection.Input;
                param.DbType = args![i]!.GetType().ToClrType(_configuration);
                param.Value = args[i];
                command.Parameters.Add(param);
                i++;
            }
        }
    }

    /// <summary>
    /// This is Microsoft standard way for capturing any method call in a dynamic object.
    /// </summary>
    /// <param name="binder"></param>
    /// <param name="args"></param>
    /// <param name="result"></param>
    /// <returns></returns>
    public override bool TryInvokeMember(InvokeMemberBinder binder, object?[]? args, out object? result)
    {
        result = null;

        var methodName = binder.Name;
        var returnAsResult = methodName.EndsWith('_');
        if (methodName.EndsWith('_'))
        {
            methodName = methodName[..^1];
        }

        var isAsync = methodName.EndsWith(Utils.AsyncMethodPostfix);
        

        if (_configuration.ProviderFactory.CreateCommand() is not { } command) return false;
        command.CommandType = CommandType.StoredProcedure;
        command.CommandText = isAsync ? methodName[..^5] : methodName;
        if (_configuration.Inflector != null)
            command.CommandText = _configuration.Inflector(command.CommandText);


        var genericTypeArguments = binder.GetGenericTypeArguments();
        var returnType = genericTypeArguments?.Count > 0
            ? genericTypeArguments[0]
            : isAsync
                ? typeof(void)
                : typeof(object);

        _executor.Connections.Attach(command);
        var connection = command.Connection;
        try
        {
            // The names of positional arguments are read from the database, which needs an open connection.
            var hasPositionalArguments = binder.CallInfo.ArgumentCount > binder.CallInfo.ArgumentNames.Count;
            if (!isAsync || hasPositionalArguments)
                CommandExecutor.Open(command);
            if (!isAsync || binder.CallInfo.ArgumentCount > 0)
                CreateParameters(command, binder.CallInfo, args);

            if (returnType == typeof(void))
                result = _executor.ExecuteNonQueryAsync(command);
            else if (returnAsResult)
                result = _executor.ExecuteReturnValue(command, returnType, isAsync);
            else
                result = _executor.Extract(command,
                    isAsync ? typeof(Task<>).MakeGenericType(returnType) : returnType);
        }
        catch
        {
            _executor.Connections.Release(connection);
            throw;
        }

        return true;
    }

    /// <summary>
    /// Closes the connections of the results which are not completely read.
    /// </summary>
    public void Dispose()
    {
        _executor.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <inheritdoc cref="Dispose"/>
    public async ValueTask DisposeAsync()
    {
        await _executor.DisposeAsync();
        GC.SuppressFinalize(this);
    }
}
