using System.Data;
using System.Data.Common;
using System.Reflection;
// ReSharper disable MemberCanBePrivate.Global

namespace Sporm;

public static class TypeChecker
{
    public static bool IsSystem(this Type t) =>
        t.Namespace == nameof(System) && t != typeof(object) &&
        // `Model?` is a model, although `Nullable` itself is a system type.
        !(Nullable.GetUnderlyingType(t) is { IsEnum: false } underlyingType && !underlyingType.IsSystem());

    /// <summary>
    /// Checks for types which can be created from the fields of a row.
    /// </summary>
    public static bool IsModel(this Type t)
    {
        var type = Nullable.GetUnderlyingType(t) ?? t;
        return !type.IsSystem() && type != typeof(object) && !type.IsEnum && !type.IsAbstract &&
               !typeof(System.Collections.IEnumerable).IsAssignableFrom(type) &&
               !typeof(Task).IsAssignableFrom(type) &&
               (type.IsValueType || type.GetConstructor(Type.EmptyTypes) != null);
    }

    public static bool IsAsyncModel(this Type t) => t.IsTaskResult() && t.GetInnerType().IsModel();
    public static bool IsTaskResult(this Type t) => t.IsGenericType && t.GetGenericTypeDefinition() == typeof(Task<>);
    public static bool IsVoid(this Type t) => t == typeof(void);
    public static bool IsAsyncVoid(this Type t) => t == typeof(Task);
    public static bool IsEnumerable(this Type t) =>
        t.IsGenericType && t.GetGenericTypeDefinition() == typeof(IEnumerable<>);

    public static bool IsAsyncEnumerable(this Type t) => 
        t.IsTaskResult() && t.GetInnerType() is { IsGenericType: true } taskResultType &&
        taskResultType.GetGenericTypeDefinition() == typeof(IAsyncEnumerable<>);
    public static Type GetInnerType(this Type t) => t.GetGenericArguments()[0];

    public static bool IsSystemTaskResult(this Type t) =>
        t.IsTaskResult() && t.GetInnerType().IsSystem();

    public static bool IsUntypedDictionary(this Type t) => t == typeof(Dictionary<string, object?>);

    public static bool IsAsyncUntypedDictionary(this Type t) =>
        t.IsTaskResult() && t.GetInnerType() is { } taskResultType && taskResultType.IsUntypedDictionary();

    public static bool IsDynamicObject(this Type t) => t == typeof(object);

    public static bool IsAsyncDynamic(this Type t) => t.IsTaskResult() && t.GetInnerType().IsDynamicObject();
}

public class ResultExtractor
{
    private readonly Configuration _configuration;
    private readonly ConnectionTracker? _connections;

    public ResultExtractor(Configuration configuration)
    {
        _configuration = configuration;
        RegisterExtractors();
    }

    /// <summary>
    /// Creates an extractor which releases the connection of each command, after reading its result.
    /// </summary>
    internal ResultExtractor(Configuration configuration, ConnectionTracker connections) : this(configuration)
    {
        _connections = connections;
    }

    private readonly Dictionary<Predicate<Type>, Func<DbCommand, Type, object?>> _extractors = new();

    public void Register(Predicate<Type> predicate, Func<DbCommand, Type, object?> func)
    {
        _extractors[predicate] = func;
    }

    private Func<DbCommand, Type, object?> InvokeGeneric(string name) =>
        (command, t) => typeof(ResultExtractor)
            .GetMethod(name, BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic)!
            .MakeGenericMethod(t).Invoke(this, [command]);

    private Func<DbCommand, Type, object?> InvokeInnerGeneric(string name) =>
        (command, t) => typeof(ResultExtractor)
            .GetMethod(name, BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic)!
            .MakeGenericMethod(t.GetInnerType()).Invoke(this, [command]);
    
    private Func<DbCommand, Type, object?> InvokeAsyncInnerGeneric(string name) =>
        (command, t) => typeof(ResultExtractor)
            .GetMethod(name, BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic)!
            .MakeGenericMethod(t.GetInnerType().GetInnerType()).Invoke(this, [command]);

    private T? ExtractTyped<T>(DbCommand command) =>
        (T?)_extractors.First(item => item.Key(typeof(T))).Value(command, typeof(T));

    public object? Extract(DbCommand command, Type t)
    {
        if (!_extractors.Keys.Any(predicate => predicate(t)))
            throw new NotSupportedException(
                $"Sporm can not create a result of type `{t}`. Models need a parameterless constructor, " +
                "and rows can be read as `IEnumerable<T>` or `Task<IAsyncEnumerable<T>>`.");

        return typeof(ResultExtractor)
            .GetMethod(nameof(ExtractTyped), BindingFlags.Instance | BindingFlags.NonPublic)!
            .MakeGenericMethod(t)
            .Invoke(this, [command]);
    }


    public void RegisterExtractors()
    {
        Register(TypeChecker.IsUntypedDictionary, ExtractDictionary);
        Register(TypeChecker.IsAsyncUntypedDictionary, ExtractDictionaryAsync);
        Register(TypeChecker.IsSystem, InvokeGeneric(nameof(ExtractPrimitive)));
        Register(TypeChecker.IsSystemTaskResult, InvokeInnerGeneric(nameof(ExtractPrimitiveAsync)));
        Register(TypeChecker.IsEnumerable, InvokeInnerGeneric(nameof(ExtractEnumerable)));
        Register(TypeChecker.IsAsyncEnumerable, InvokeAsyncInnerGeneric(nameof(ExtractAsyncEnumerable)));
        Register(TypeChecker.IsDynamicObject, ExtractDynamic);
        Register(TypeChecker.IsAsyncDynamic, ExtractDynamicAsync);
        Register(TypeChecker.IsModel, InvokeGeneric(nameof(ExtractModel)));
        Register(TypeChecker.IsAsyncModel, InvokeInnerGeneric(nameof(ExtractModelAsync)));
    }

    private static async Task OpenAsync(DbCommand command)
    {
        if (command.Connection?.State != ConnectionState.Open)
            await command.Connection!.OpenAsync();
    }

    /// <summary>
    /// Reads the first row, or gets the default value if there is none.
    /// </summary>
    private T? ExtractRow<T>(DbCommand command, Func<DbDataReader, T> map)
    {
        try
        {
            using var reader = command.ExecuteReader();
            return reader.Read() ? map(reader) : default;
        }
        finally
        {
            _connections?.Release(command.Connection);
        }
    }

    /// <inheritdoc cref="ExtractRow{T}"/>
    private async Task<T?> ExtractRowAsync<T>(DbCommand command, Func<DbDataReader, T> map)
    {
        var connection = command.Connection;
        try
        {
            await OpenAsync(command);
            await using var reader = await command.ExecuteReaderAsync();
            return await reader.ReadAsync() ? map(reader) : default;
        }
        finally
        {
            if (_connections != null) await _connections.ReleaseAsync(connection);
        }
    }

    private static Dictionary<string, object?> MapDictionary(DbDataReader reader) =>
        Utils.GetFieldNames(reader).ToDictionary(name => name, name => reader[name] is DBNull ? null : reader[name]);

    private static object MapDynamic(DbDataReader reader)
    {
        var fields = Utils.GetFieldNames(reader);
        var builder = new DynamicTypeBuilder(Utils.AnonymousTypePrefix + reader.GetHashCode());
        foreach (var name in fields)
        {
            builder.AddProperty(name, reader.GetFieldType(reader.GetOrdinal(name)));
        }

        var type = builder.CreateType();
        var instance = Activator.CreateInstance(type)!;
        foreach (var name in fields)
        {
            type.GetProperty(name)!.SetValue(instance, reader[name] is DBNull ? null : reader[name], null);
        }

        return instance;
    }

    private T MapModel<T>(DbDataReader reader) =>
        (T)Utils.MapRow(reader, Utils.GetFieldNames(reader), Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T),
            _configuration);

    private Dictionary<string, object?>? ExtractDictionary(DbCommand command, Type t) =>
        ExtractRow(command, MapDictionary);

    private Task<Dictionary<string, object?>?> ExtractDictionaryAsync(DbCommand command, Type t) =>
        ExtractRowAsync(command, MapDictionary);

    private object? ExtractDynamic(DbCommand command, Type t) => ExtractRow(command, MapDynamic);

    private Task<object?> ExtractDynamicAsync(DbCommand command, Type t) => ExtractRowAsync(command, MapDynamic);

    private T? ExtractModel<T>(DbCommand command) => ExtractRow(command, MapModel<T>);

    private Task<T?> ExtractModelAsync<T>(DbCommand command) => ExtractRowAsync(command, MapModel<T>);

    private T? ExtractPrimitive<T>(DbCommand command)
    {
        try
        {
            var result = command.ExecuteScalar();
            return result is DBNull ? default : (T?)result;
        }
        finally
        {
            _connections?.Release(command.Connection);
        }
    }

    private async Task<T?> ExtractPrimitiveAsync<T>(DbCommand command)
    {
        var connection = command.Connection;
        try
        {
            await OpenAsync(command);
            var result = await command.ExecuteScalarAsync();
            return result is DBNull ? default : (T?)result;
        }
        finally
        {
            if (_connections != null) await _connections.ReleaseAsync(connection);
        }
    }

    private IEnumerable<T> ExtractEnumerable<T>(DbCommand command)
    {
        var reader = command.ExecuteReader();
        object rows;
        if (typeof(T).IsDynamicObject())
            rows = Utils.GetIteratorDynamic(reader, _configuration);
        else if (typeof(T).IsUntypedDictionary())
            rows = Utils.GetIteratorDictionary(reader, _configuration);
        else if (typeof(T).IsSystem())
            rows = Utils.GetIteratorSimple<T>(reader);
        else
            rows = typeof(Utils).GetMethod(nameof(Utils.GetIterator),
                    BindingFlags.Static | BindingFlags.NonPublic)!.MakeGenericMethod(typeof(T))
                .Invoke(null, [reader, _configuration])!;
        return ReleaseAfter((IEnumerable<T>)rows, reader, command.Connection);
    }

    private async Task<IAsyncEnumerable<T>> ExtractAsyncEnumerable<T>(DbCommand command)
    {
        var connection = command.Connection;
        try
        {
            await OpenAsync(command);
            var reader = await command.ExecuteReaderAsync();
            object rows;
            if (typeof(T).IsDynamicObject())
                rows = Utils.GetIteratorDynamicAsync(reader, _configuration);
            else if (typeof(T).IsUntypedDictionary())
                rows = Utils.GetIteratorDictionaryAsync(reader, _configuration);
            else if (typeof(T).IsSystem())
                rows = Utils.GetIteratorSimpleAsync<T>(reader);
            else
                rows = typeof(Utils).GetMethod(nameof(Utils.GetIteratorAsync),
                        BindingFlags.Static | BindingFlags.NonPublic)!.MakeGenericMethod(typeof(T))
                    .Invoke(null, [reader, _configuration])!;
            return ReleaseAfterAsync((IAsyncEnumerable<T>)rows, reader, connection);
        }
        catch
        {
            if (_connections != null) await _connections.ReleaseAsync(connection);
            throw;
        }
    }

    /// <summary>
    /// Releases the connection when the rows are read, or when the caller stops reading them.
    /// </summary>
    private IEnumerable<T> ReleaseAfter<T>(IEnumerable<T> rows, DbDataReader reader, DbConnection? connection)
    {
        try
        {
            foreach (var row in rows)
                yield return row;
        }
        finally
        {
            reader.Dispose();
            _connections?.Release(connection);
        }
    }

    /// <inheritdoc cref="ReleaseAfter{T}"/>
    private async IAsyncEnumerable<T> ReleaseAfterAsync<T>(IAsyncEnumerable<T> rows, DbDataReader reader,
        DbConnection? connection)
    {
        try
        {
            await foreach (var row in rows)
                yield return row;
        }
        finally
        {
            await reader.DisposeAsync();
            if (_connections != null) await _connections.ReleaseAsync(connection);
        }
    }
}
