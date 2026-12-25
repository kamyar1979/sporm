using System.Data;

namespace Sporm.Test;

public partial class AsyncImplementationTests
{
    [Fact]
    public async Task Calls_of_a_transaction_share_its_connection()
    {
        var scenario = Users(1, 2);
        await using (var transaction = await Configure(scenario).BeginTransactionAsync(IsolationLevel.Serializable))
        {
            await using (var db = transaction.CreateInstance<IRegressionDb>())
            {
                Assert.Equal(3, db.Add(1, 2));
                Assert.Equal(3, await db.AddAsync(1, 2));
                db.SaveUser("kamyar");
                await db.SaveUserAsync("kamyar");
                db.CreateUser("kamyar");
                Assert.Equal(1, db.GetUser()!.Id);
                Assert.Equal(1, (await db.GetUserAsync())!.Id);
                Assert.Equal(2, db.GetUsers().Count());
                await foreach (var _ in await db.GetUsersAsync()) { }
            }

            // Disposing the instance does not end the transaction.
            var dynamicDb = transaction.CreateInstance();
            Assert.Equal(3, (int)dynamicDb.Add<int>(a: 1, b: 2));
            Assert.Equal(3, await dynamicDb.AddAsync<int>(a: 1, b: 2));
            Assert.Equal(ConnectionState.Open, Assert.Single(scenario.Connections).State);
            Assert.Equal("active", scenario.Transactions[0].Result);

            await transaction.CommitAsync();
        }

        Assert.Equal(1, scenario.OpenCount + scenario.OpenAsyncCount);
        Assert.Equal(11, scenario.Commands.Count);
        var fake = Assert.Single(scenario.Transactions);
        Assert.All(scenario.Commands, command => Assert.Same(fake, command.Transaction));
        Assert.Equal(IsolationLevel.Serializable, fake.IsolationLevel);
        Assert.Equal("committed", fake.Result);
        AssertAllClosed(scenario, 1);
    }

    [Fact]
    public async Task Transactions_are_rolled_back_without_a_commit()
    {
        var scenario = new FakeDbScenario();
        var configuration = Configure(scenario);

        using (configuration.BeginTransaction()) { }
        await using (await configuration.BeginTransactionAsync()) { }
        using (var transaction = configuration.BeginTransaction()) transaction.Rollback();
        await using (var transaction = await configuration.BeginTransactionAsync()) await transaction.RollbackAsync();

        Assert.Equal(4, scenario.Transactions.Count);
        Assert.All(scenario.Transactions, t => Assert.Equal("rolled back", t.Result));
        AssertAllClosed(scenario, 4);
    }

    [Fact]
    public void Ended_transactions_can_not_be_used()
    {
        var scenario = new FakeDbScenario();
        Action<SpormTransaction>[] endings = [t => t.Commit(), t => t.Rollback(), t => t.Dispose()];
        foreach (var end in endings)
        {
            using var transaction = Configure(scenario).BeginTransaction();
            var db = transaction.CreateInstance<IRegressionDb>();
            var dynamicDb = transaction.CreateInstance();
            end(transaction);

            Assert.Throws<InvalidOperationException>(() => db.Add(1, 2));
            Assert.Throws<InvalidOperationException>(() => { dynamicDb.Add<int>(a: 1, b: 2); });
            Assert.Throws<InvalidOperationException>(() => transaction.Commit());
            Assert.Throws<InvalidOperationException>(() => transaction.Rollback());
        }

        Assert.Equal(0, scenario.ExecuteScalarCount);
        AssertAllClosed(scenario, 3);
    }

    [Fact]
    public async Task Rollback_is_possible_after_a_failed_commit()
    {
        var scenario = new FakeDbScenario { CommitError = new TimeoutException() };
        var configuration = Configure(scenario);

        using var first = configuration.BeginTransaction();
        Assert.Throws<TimeoutException>(() => first.Commit());
        Assert.Throws<InvalidOperationException>(() => first.CreateInstance<IRegressionDb>().Add(1, 2));
        first.Rollback();

        await using var second = await configuration.BeginTransactionAsync();
        await Assert.ThrowsAsync<TimeoutException>(() => second.CommitAsync());
        await second.RollbackAsync();

        Assert.All(scenario.Transactions, t => Assert.Equal("rolled back", t.Result));
        AssertAllClosed(scenario, 2);
    }

    [Fact]
    public async Task Connections_are_closed_when_a_transaction_can_not_begin()
    {
        var scenario = new FakeDbScenario { Error = new TimeoutException() };
        Assert.Throws<TimeoutException>(() => { Configure(scenario).BeginTransaction(); });
        await Assert.ThrowsAsync<TimeoutException>(() => Configure(scenario).BeginTransactionAsync());
        AssertAllClosed(scenario, 2);
    }

    [Fact]
    public void Failed_calls_do_not_end_the_transaction()
    {
        var scenario = new FakeDbScenario();
        using var transaction = Configure(scenario).BeginTransaction();
        var db = transaction.CreateInstance<IRegressionDb>();
        Assert.Throws<NotSupportedException>(() => db.GetUnsupported());
        Assert.Equal(3, db.Add(1, 2));
        Assert.Equal("active", scenario.Transactions[0].Result);
    }
}
