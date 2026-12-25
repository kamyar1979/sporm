using System.Data;
using System.Data.Common;
using System.Reflection;

namespace Sporm;

public record struct Configuration(
    string ConnectionString,
    DbProviderFactory ProviderFactory,
    Func<string, string>? Inflector,
    Func<string, string>? Deflector,
    Func<MemberInfo, DbType>? TypeResolver,
    bool? NoReturnValue = false);

public class ConfigurationBuilder
{
    private Configuration _configuration;
    
    private ConfigurationBuilder(Configuration configuration)
    {
        _configuration = configuration;
    }

    public static ConfigurationBuilder ForDatabase(string connectionString, DbProviderFactory factory)
    {
        return new ConfigurationBuilder(
            new Configuration(
                connectionString,
                factory,
                null, null, null
            ));
    }

    public T CreateInstance<T>() where T : class
    {
        return StoredProcedureProxy.Create<T>(_configuration);
    }

    public dynamic CreateInstance()
    {
        return new DynamicDatabase(_configuration);
    }

    /// <summary>
    /// Begins a transaction. Create instances from the result to make their calls a part of it.
    /// </summary>
    public SpormTransaction BeginTransaction(IsolationLevel isolationLevel = IsolationLevel.Unspecified)
    {
        return SpormTransaction.Begin(_configuration, isolationLevel);
    }

    /// <inheritdoc cref="BeginTransaction"/>
    public Task<SpormTransaction> BeginTransactionAsync(
        IsolationLevel isolationLevel = IsolationLevel.Unspecified,
        CancellationToken cancellationToken = default)
    {
        return SpormTransaction.BeginAsync(_configuration, isolationLevel, cancellationToken);
    }

    public ConfigurationBuilder Inflector(Func<string, string> inflector)
    {
        _configuration.Inflector = inflector;
        return this;
    }

    public ConfigurationBuilder Deflector(Func<string, string> deflector)
    {
        _configuration.Deflector = deflector;
        return this;
    }

    public ConfigurationBuilder TypeResolver(Func<MemberInfo, DbType> typeResolver)
    {
        _configuration.TypeResolver = typeResolver;
        return this;
    }

    public ConfigurationBuilder IgnoreReturnValue()
    {
        _configuration.NoReturnValue = true;
        return this;
    }
}