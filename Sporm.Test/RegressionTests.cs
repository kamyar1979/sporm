using System.Data;

namespace Sporm.Test;

public partial class AsyncImplementationTests
{
    public interface IRegressionDb : IDisposable, IAsyncDisposable
    {
        int Add(int a, int b);
        Task<int> AddAsync(int a, int b);
        void SaveUser(string username);
        Task SaveUserAsync(string username);

        [ReturnValueAsResult]
        int CreateUser(string username);

        FakeUser? GetUser();
        Task<FakeUser?> GetUserAsync();
        FakePoint? GetPoint();
        Task<FakePoint?> GetPointAsync();
        dynamic? GetAnything();
        Dictionary<string, object?>? GetRow();

        IEnumerable<FakeUser> GetUsers();
        IEnumerable<long> GetIds();
        IEnumerable<string> GetNames();
        Task<IAsyncEnumerable<FakeUser>> GetUsersAsync();
        Task<IAsyncEnumerable<long?>> GetIdsAsync();

        List<FakeUser> GetUnsupported();
        void Lookup(int? id, out string name);

        [DbName("accounting.add")]
        int AddInSchema(int a, int b);
    }

    public record struct FakePoint(long Id);

    private static ConfigurationBuilder Configure(FakeDbScenario scenario) => ConfigurationBuilder
        .ForDatabase("fake", new FakeDbProviderFactory(scenario))
        .Inflector(ToDatabaseName);

    private static IRegressionDb CreateRegressionDb(FakeDbScenario scenario) =>
        Configure(scenario).CreateInstance<IRegressionDb>();

    private static FakeDbScenario Users(params long[] ids) => new()
    {
        Rows = ids.Select(id => new Dictionary<string, object?> { ["id"] = id, ["name"] = $"user{id}" }).ToList()
    };

    private static void AssertAllClosed(FakeDbScenario scenario, int count)
    {
        Assert.Equal(count, scenario.Connections.Count);
        Assert.All(scenario.Connections, c => Assert.Equal(ConnectionState.Closed, c.State));
    }

    [Fact]
    public async Task Every_call_releases_its_connection()
    {
        var scenario = new FakeDbScenario { ReturnValue = 5 };
        using var db = CreateRegressionDb(scenario);

        Assert.Equal(3, db.Add(1, 2));
        Assert.Equal(7, await db.AddAsync(3, 4));
        db.SaveUser("kamyar");
        await db.SaveUserAsync("kamyar");
        Assert.Equal(5, db.CreateUser("kamyar"));

        AssertAllClosed(scenario, 5);
    }

    [Fact]
    public async Task Failed_calls_release_their_connection()
    {
        var scenario = new FakeDbScenario { Error = new InvalidOperationException("database error") };
        using var db = CreateRegressionDb(scenario);

        Assert.ThrowsAny<Exception>(() => db.Add(1, 2));
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.AddAsync(1, 2));

        AssertAllClosed(scenario, 2);
    }

    [Fact]
    public async Task Row_sequences_keep_their_connection_until_they_are_read()
    {
        var scenario = Users(1, 2);
        using var db = CreateRegressionDb(scenario);

        var users = db.GetUsers();
        var asyncUsers = await db.GetUsersAsync();
        Assert.All(scenario.Connections, c => Assert.Equal(ConnectionState.Open, c.State));

        // Stopping early must release the connection too
        Assert.Equal(1, users.First().Id);
        await foreach (var _ in asyncUsers) break;

        AssertAllClosed(scenario, 2);
    }

    [Fact]
    public async Task Dispose_closes_unread_row_sequences()
    {
        var scenario = Users(1);
        var db = CreateRegressionDb(scenario);
        db.GetUsers();
        db.Dispose();
        AssertAllClosed(scenario, 1);

        db.GetUsers();
        await db.DisposeAsync();
        AssertAllClosed(scenario, 2);
    }

    [Fact]
    public async Task Dispose_without_calls_does_nothing()
    {
        CreateRegressionDb(new FakeDbScenario()).Dispose();
        await CreateRegressionDb(new FakeDbScenario()).DisposeAsync();
    }

    [Fact]
    public async Task Single_rows_are_mapped()
    {
        using var db = CreateRegressionDb(Users(1, 2));

        Assert.Equal("user1", db.GetUser()!.Name);
        Assert.Equal("user1", (await db.GetUserAsync())!.Name);
        Assert.Equal(1, db.GetPoint()!.Value.Id);
        Assert.Equal(1, (await db.GetPointAsync())!.Value.Id);
        Assert.Equal("user1", db.GetAnything()!.name);
        Assert.Equal("user1", db.GetRow()!["name"]);
    }

    [Fact]
    public async Task Missing_single_rows_are_null()
    {
        using var db = CreateRegressionDb(new FakeDbScenario());

        Assert.Null(db.GetUser());
        Assert.Null(await db.GetUserAsync());
        Assert.Null(db.GetPoint());
        Assert.Null(await db.GetPointAsync());
    }

    [Fact]
    public async Task Sequences_of_simple_values_read_the_first_column()
    {
        var scenario = Users(1, 2);
        using var db = CreateRegressionDb(scenario);
        Assert.Equal([1L, 2L], db.GetIds());

        var ids = new List<long?>();
        await foreach (var id in await db.GetIdsAsync()) ids.Add(id);
        Assert.Equal([1L, 2L], ids);

        using var names = CreateRegressionDb(new FakeDbScenario { Rows = [new() { ["name"] = "kamyar" }] });
        Assert.Equal(["kamyar"], names.GetNames());
        AssertAllClosed(scenario, 2);
    }

    [Fact]
    public void Unsupported_result_types_have_a_clear_error()
    {
        var scenario = Users(1);
        using var db = CreateRegressionDb(scenario);

        var error = Assert.Throws<NotSupportedException>(() => db.GetUnsupported());

        Assert.Contains("List", error.Message);
        AssertAllClosed(scenario, 1);
    }

    [Fact]
    public void Output_parameters_are_read_when_a_null_argument_is_skipped()
    {
        using var db = CreateRegressionDb(new FakeDbScenario());
        db.Lookup(null, out var name);
        Assert.Equal("output", name);
    }

    [Fact]
    public void Names_can_include_a_schema()
    {
        var scenario = new FakeDbScenario();
        using var db = CreateRegressionDb(scenario);

        Assert.Equal(3, db.AddInSchema(1, 2));

        Assert.Equal("accounting.add", scenario.Commands.Single().CommandText);
        Assert.Throws<ArgumentException>(() => new DbNameAttribute("accounting..add"));
        Assert.Throws<ArgumentException>(() => new DbNameAttribute("accounting.add; drop table users"));
    }

    [Fact]
    public async Task Dynamic_async_call_without_result_sends_its_arguments()
    {
        var scenario = new FakeDbScenario();
        dynamic db = Configure(scenario).CreateInstance();

        await db.SaveUserAsync(username: "kamyar");

        var parameter = Assert.Single(scenario.Commands.Single().Parameters.Cast<FakeDbParameter>());
        Assert.Equal("username", parameter.ParameterName);
        Assert.Equal("kamyar", parameter.Value);
    }

    [Fact]
    public async Task Dynamic_calls_can_be_repeated_and_release_their_connections()
    {
        var scenario = new FakeDbScenario { ReturnValue = 42 };
        dynamic db = Configure(scenario).CreateInstance();

        Assert.Equal(3, (int)db.Add<int>(a: 1, b: 2));
        Assert.Equal(7, (int)db.Add<int>(a: 3, b: 4));
        Assert.Equal(42, (int)db.CreateUser_<int>(username: "kamyar"));
        Assert.Equal(3, scenario.OpenCount);
        db.SaveUser(username: "kamyar");
        await db.CleanupAsync();

        AssertAllClosed(scenario, 5);
    }

    [Fact]
    public void Dynamic_database_can_be_disposed()
    {
        var scenario = Users(1);
        dynamic db = Configure(scenario).CreateInstance();
        db.GetUsers<IEnumerable<FakeUser>>();
        ((IDisposable)db).Dispose();
        AssertAllClosed(scenario, 1);
    }
}
