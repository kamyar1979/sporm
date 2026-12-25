using System.Globalization;
using Inflector;
using TestSporm;

namespace Sporm.Test;




public class Static
{
    [Fact]
    public async Task SimpleTypes()
    {
        var connectionString = Environment.GetEnvironmentVariable("SPORM_POSTGRES_CONNECTION");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return;
        }

        Inflector.Inflector.SetDefaultCultureFunc = () => CultureInfo.CurrentUICulture;

        AppContext.SetSwitch("Npgsql.EnableStoredProcedureCompatMode", true);

        var conf = ConfigurationBuilder.ForDatabase(connectionString,
            Npgsql.NpgsqlFactory.Instance).Inflector(s => s.Underscore()).Deflector(s => s.Pascalize());

        await using var db = conf.CreateInstance<IMyDb>();
        

        var result = await db.GetUsersAsync();
        
        await foreach (var item in result)
        {
            Assert.Equal("Kamyar Inanloo", item.Name);
        }
    }

    public interface ITransactionDb : IDisposable
    {
        [DbName("sporm_transaction_test.add_item")]
        int AddItem(int id);

        [DbName("sporm_transaction_test.add_item")]
        Task<int> AddItemAsync(int id);

        [DbName("sporm_transaction_test.get_items")]
        IEnumerable<int> GetItems();
    }

    [Fact]
    public async Task Transactions()
    {
        var connectionString = Environment.GetEnvironmentVariable("SPORM_POSTGRES_CONNECTION");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return;
        }

        AppContext.SetSwitch("Npgsql.EnableStoredProcedureCompatMode", true);

        await using var source = Npgsql.NpgsqlDataSource.Create(connectionString);
        await using (var setup = source.CreateCommand("""
            DROP SCHEMA IF EXISTS sporm_transaction_test CASCADE;
            CREATE SCHEMA sporm_transaction_test;
            CREATE TABLE sporm_transaction_test.items (id integer PRIMARY KEY);
            CREATE FUNCTION sporm_transaction_test.add_item(id integer) RETURNS integer LANGUAGE SQL
                AS 'INSERT INTO sporm_transaction_test.items VALUES ($1) RETURNING id';
            CREATE FUNCTION sporm_transaction_test.get_items() RETURNS SETOF integer LANGUAGE SQL
                AS 'SELECT id FROM sporm_transaction_test.items ORDER BY id';
            """))
        {
            await setup.ExecuteNonQueryAsync();
        }

        var conf = ConfigurationBuilder.ForDatabase(connectionString, Npgsql.NpgsqlFactory.Instance)
            .Inflector(s => s.ToLowerInvariant());
        using var outside = conf.CreateInstance<ITransactionDb>();

        await using (var transaction = await conf.BeginTransactionAsync())
        {
            using var db = transaction.CreateInstance<ITransactionDb>();
            Assert.Equal(1, await db.AddItemAsync(1));
            Assert.Equal(2, db.AddItem(2));
            Assert.Equal([1, 2], db.GetItems());
            Assert.Empty(outside.GetItems());

            await transaction.CommitAsync();
            Assert.Throws<InvalidOperationException>(() => db.AddItem(3));
        }

        Assert.Equal([1, 2], outside.GetItems());

        using (var transaction = conf.BeginTransaction(System.Data.IsolationLevel.Serializable))
        {
            var db = transaction.CreateInstance<ITransactionDb>();
            db.AddItem(3);
            // Unread rows must not prevent the rollback.
            db.GetItems();
        }

        await using (var transaction = await conf.BeginTransactionAsync())
        {
            var db = transaction.CreateInstance<ITransactionDb>();
            await db.AddItemAsync(4);
            await Assert.ThrowsAnyAsync<Exception>(() => db.AddItemAsync(1));
            await transaction.RollbackAsync();
        }

        Assert.Equal([1, 2], outside.GetItems());

        await using var cleanup = source.CreateCommand("DROP SCHEMA sporm_transaction_test CASCADE");
        await cleanup.ExecuteNonQueryAsync();
    }
}
