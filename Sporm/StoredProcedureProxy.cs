namespace Sporm;

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Reflection;

/// <summary>
/// The brain of the project: receives the calls of the static interfaces, using the .NET built-in proxy.
/// </summary>
public class StoredProcedureProxy : DispatchProxy
{
    // DispatchProxy needs a parameterless constructor, so these are set by `Create`.
    private Configuration _configuration;
    private CommandExecutor _executor = null!;

    internal static T Create<T>(Configuration configuration, SpormTransaction? transaction = null)
        where T : class
    {
        var instance = Create<T, StoredProcedureProxy>();
        var proxy = (StoredProcedureProxy)(object)instance;
        proxy._configuration = configuration;
        proxy._executor = new CommandExecutor(configuration, transaction);
        return instance;
    }


    private IEnumerable<(int Index, DbParameter Parameter)> CreateParameters(MethodInfo method, object?[] args)
    {
        foreach (var (item, index)in method.GetParameters().Select((p, i) => (p, i)))
        {
            if (item.IsOptional && args.Length < index + 1)
            {
                break;
            }

            //Check Nullable parameter. 
            if (args[index] == null &&
                item.ParameterType.IsGenericType &&
                item.ParameterType.GetGenericTypeDefinition() == typeof(Nullable<>))
            {
                continue;
            }

            if (_configuration.ProviderFactory.CreateParameter() is not { } param) yield break;
            if (!DbNameAttribute.TryGetName(item, out var dbParamName))
            {
                if (_configuration.Inflector != null && dbParamName != null)
                    dbParamName = _configuration.Inflector(dbParamName);
            }

            param.ParameterName = dbParamName;

            if (Attribute.IsDefined(item, typeof(ReturnValueAttribute)))
            {
                param.Direction = ParameterDirection.ReturnValue;
            }
            else
            {
                param.Direction = item.IsOut ? ParameterDirection.Output : ParameterDirection.Input;
            }

            //Check Nullable parameter && ParamValue != null
            var type = item.ParameterType;
            var underlyingType = Nullable.GetUnderlyingType(type);
            var returnType = underlyingType ?? type;
            param.DbType = returnType.ToClrType(_configuration);

            if (Attribute.IsDefined(item, typeof(SizeAttribute)))
            {
                param.Size = SizeAttribute.GetSizeOrDefault(item);
            }

            param.Value = args[index];
            yield return (index, param);
        }
    }

    /// <summary>
    /// Receives every call of the interface.
    /// </summary>
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? arguments)
    {
        var method = targetMethod ?? throw new ArgumentNullException(nameof(targetMethod));
        var args = arguments ?? [];

        if (method.DeclaringType == typeof(IDisposable))
        {
            _executor.Dispose();
            return null;
        }

        if (method.DeclaringType == typeof(IAsyncDisposable))
        {
            return _executor.DisposeAsync();
        }

        var returnType = method.ReturnType;
        var isAsync = returnType.IsTaskResult() || returnType.IsAsyncVoid();

        if (_configuration.ProviderFactory.CreateCommand() is not { } command)
            throw new InvalidOperationException("The provider factory did not create a command.");

        _executor.Connections.Attach(command);
        var connection = command.Connection;
        try
        {
            if (!isAsync)
                CommandExecutor.Open(command);

            command.CommandType = CommandType.StoredProcedure;
            if (!DbNameAttribute.TryGetName(method, out var dbName))
            {
                if (_configuration.Inflector != null)
                    dbName = _configuration.Inflector(dbName);
            }

            command.CommandText = dbName;

            var returnAsResult = _configuration.NoReturnValue != true &&
                                 Attribute.IsDefined(method, typeof(ReturnValueAsResultAttribute));

            // Null arguments can be skipped, so positions of the parameters and the arguments may differ.
            var parameters = CreateParameters(method, args).ToArray();
            command.Parameters.AddRange(parameters.Select(p => p.Parameter).ToArray());

            object? result = null;
            if (returnType.IsVoid())
            {
                _executor.ExecuteNonQuery(command);
            }
            else if (returnType.IsAsyncVoid())
            {
                result = _executor.ExecuteNonQueryAsync(command);
            }
            else if (returnAsResult)
            {
                result = _executor.ExecuteReturnValue(command,
                    isAsync ? returnType.GetInnerType() : returnType, isAsync);
            }
            else
            {
                result = _executor.Extract(command, returnType);
            }

            foreach (var (index, parameter) in parameters)
            {
                if (method.GetParameters()[index].IsOut)
                {
                    args[index] = parameter.Value;
                }
            }

            return result;
        }
        catch
        {
            _executor.Connections.Release(connection);
            throw;
        }
    }
}
