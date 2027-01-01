using System.Data.Common;
using System.Text.Json.Nodes;
using Gears.Automation;
using Gears.Connectors.Supabase.Testing;
using Gears.Connectors.Testing;
using Gears.Data;
using Gears.Pipelines;
using Gears.Pipelines.Data;
using Gears.Pipelines.Standard;
using Microsoft.Extensions.DependencyInjection;

namespace Gears.Connectors.Supabase.Tests;

/// <summary>A fake Supabase project with its credential in the Vault as <c>project</c>, and services that send requests to it.</summary>
public sealed class SupabaseFixture : IDisposable
{
    public FakeSupabase Supabase { get; } = new();
    public MemorySecrets Secrets { get; } = new();
    public ServiceProvider Services { get; }

    public SupabaseFixture(bool dryRun = false)
    {
        Secrets.SetCredential("project", new SupabaseCredentials { Url = FakeSupabase.Url, Key = FakeSupabase.SecretKey, DatabasePassword = "p;w=1" });
        Supabase.Tables["orders"] =
        [
            new() { ["id"] = 1, ["customer"] = "Acme", ["total"] = 1200.5, ["note"] = null },
            new() { ["id"] = 2, ["customer"] = "O'Neil & Co", ["total"] = 30, ["note"] = "late" },
            new() { ["id"] = 3, ["customer"] = "Acme", ["total"] = 7, ["note"] = "" }
        ];
        Services = ConnectorTestKit.Services(Secrets, s =>
        {
            s.AddSingleton<HttpMessageHandler>(Supabase);
            s.AddSingleton(new NodeRunOptions { DryRun = dryRun });
        });
    }

    public Task<NodeRun> Run<TNode>(SupabaseNodeSettings settings, WorkState? input = null) where TNode : INode
    {
        settings.Credential = "project";
        if (settings is SupabaseTableSettings { Table: "" } table)
            table.Table = "orders";
        return ConnectorTestKit.RunNodeAsync<TNode>(Services, settings, input, TestContext.Current.CancellationToken);
    }

    public void Dispose()
    {
        Services.Dispose();
        Supabase.Dispose();
    }
}

/// <summary>The Supabase connector as Gears finds and uses it, against the fake project.</summary>
public class SupabaseTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static ConnectorRegistry Registry { get; } = ConnectorRegistry.FromAssemblies(typeof(SupabaseDatabaseCapability).Assembly);

    private static List<NamedValue> Pairs(params (string Name, string? Value)[] pairs) => [.. pairs.Select(p => new NamedValue { Name = p.Name, Value = p.Value })];

    #region The connector
    [Fact]
    public void TheRegistry_FindsTheConnector()
    {
        var connector = Registry.Find(SupabaseConnector.Key)!;

        Assert.Equal("Supabase", connector.Name);
        Assert.Equal([SupabaseCredentials.Shape], connector.Credentials);
        Assert.Equal([SupabaseConnector.Functions, SupabaseConnector.Tables], connector.Options.Order(StringComparer.Ordinal));
        Assert.Equal(["supabase.call-function", "supabase.create-row", "supabase.delete-rows", "supabase.get-row", "supabase.get-rows", "supabase.update-rows", "supabase.upsert-row"],
            connector.NodeTypes.Order(StringComparer.Ordinal));
        var fields = Registry.Shape(SupabaseCredentials.Shape)!.Fields;
        Assert.True(fields.Single(f => f.Name == "key").Secret);
        Assert.True(fields.Single(f => f.Name == "databasePassword").Secret);
        Assert.True(Registry.HasTest(SupabaseCredentials.Shape));
    }

    [Theory]
    [InlineData(FakeSupabase.SecretKey, true, "The key works: it sees 1 table and view. The database password is checked when a data source connects with it.")]
    [InlineData(FakeSupabase.ServiceRoleKey, true, "The key works: it sees 1 table and view. The database password is checked when a data source connects with it.")]
    [InlineData(FakeSupabase.PublishableKey, true, "The key works, but it isn't a secret one: it can't list the tables, and it reaches only the rows your policies let everyone at. The database password is checked when a data source connects with it.")]
    [InlineData("sb_secret_wrong", false, "Supabase refused the key: Invalid API key. Double check your Supabase `anon` or `service_role` API key.")]
    [InlineData("", true, "There's no key to test. The database password is checked when a data source connects with it.")]
    public async Task TheTest_SaysWhatTheKeyIs(string key, bool succeeds, string message)
    {
        using var fixture = new SupabaseFixture();

        var result = await new SupabaseCredentialTest().TestAsync(new SupabaseCredentials { Url = FakeSupabase.Url, Key = key, DatabasePassword = "x" }, fixture.Services, Token);

        Assert.Equal(message, result.Message);
        Assert.Equal(succeeds, result.Succeeded);
    }

    [Fact]
    public async Task ThePickers_ListTablesAndFunctions()
    {
        using var fixture = new SupabaseFixture();
        fixture.Supabase.Functions["add_up"] = _ => 1;
        var form = new OptionsRequest(new JsonObject { ["credential"] = "project" });

        var tables = await new TableOptions().ListAsync(form, fixture.Services, Token);
        var functions = await new FunctionOptions().ListAsync(form, fixture.Services, Token);

        Assert.Equal("orders", Assert.Single(tables.Items).Value);
        Assert.Equal("add_up", Assert.Single(functions.Items).Value);
    }
    #endregion

    #region The data source
    private static async Task<DbConnectionStringBuilder> Connect(SupabaseLocation location, string url = FakeSupabase.Url)
    {
        using var fixture = new SupabaseFixture();
        var connection = await new SupabaseDatabaseCapability().ConnectAsync(location, new SupabaseCredentials { Url = url, DatabasePassword = "p;w=1" }, fixture.Services, Token);
        return new DbConnectionStringBuilder { ConnectionString = connection.ConnectionString };
    }

    [Fact]
    public async Task TheDataSource_IsPostgres_ListedWithTheApis()
    {
        var kind = Registry.DatabaseKind(SupabaseConnector.DatabaseKind)!;

        Assert.Equal(DataSourceProvider.PgSql, kind.Provider);
        Assert.True(kind.Capability.Api);
        var direct = await Connect(new SupabaseLocation());
        Assert.Equal("db.fakeproject.supabase.co", direct["Host"]);
        Assert.Equal("postgres", direct["Username"]);
        Assert.Equal("p;w=1", direct["Password"]);
        Assert.Equal("Require", direct["SSL Mode"]);
    }

    [Theory]
    [InlineData("aws-0-eu-west-1.pooler.supabase.com", "")]
    [InlineData("postgresql://postgres.fakeproject:[YOUR-PASSWORD]@aws-0-eu-west-1.pooler.supabase.com:6543/postgres", "postgres.fakeproject")]
    public async Task ThePooler_IsSignedInToWithTheProjectsName(string pooler, string user)
    {
        var connection = await Connect(new SupabaseLocation { Pooler = pooler, User = user });

        Assert.Equal("aws-0-eu-west-1.pooler.supabase.com", connection["Host"]);
        Assert.Equal("5432", connection["Port"]);
        Assert.Equal("postgres.fakeproject", connection["Username"]);
    }

    [Fact]
    public async Task TheDirectConnectionString_IsSignedInToAsItIs()
    {
        var connection = await Connect(new SupabaseLocation { Pooler = "postgresql://postgres:[YOUR-PASSWORD]@db.fakeproject.supabase.co:5432/postgres" });

        Assert.Equal(("db.fakeproject.supabase.co", "postgres", "Require"), (connection["Host"], connection["Username"], connection["SSL Mode"]));
    }

    [Fact]
    public async Task WhatCantConnect_SaysWhy()
    {
        var host = await Assert.ThrowsAsync<GearsException>(() => Connect(new(), "https://db.fakeproject.supabase.co"));
        var dashboard = await Assert.ThrowsAsync<GearsException>(() => Connect(new(), "https://supabase.com/dashboard"));
        var pooler = await Assert.ThrowsAsync<GearsException>(() => Connect(new() { Pooler = "eu-west-1" }));

        Assert.StartsWith("db.fakeproject.supabase.co isn't a project's URL", host.Message);
        Assert.StartsWith("supabase.com isn't a project's URL", dashboard.Message);
        Assert.StartsWith("The session pooler host looks like", pooler.Message);
    }

    [Theory]
    // Nothing given: the Project URL's host, without the API's port.
    [InlineData("", "", "supabase.example.com", "5432", "postgres")]
    [InlineData("", "postgres.your-tenant-id", "supabase.example.com", "5432", "postgres.your-tenant-id")]
    [InlineData("10.0.0.5", "", "10.0.0.5", "5432", "postgres")]
    [InlineData(" db.lan:5433 ", "reader", "db.lan", "5433", "reader")]
    [InlineData("supabase-pooler", "", "supabase-pooler", "5432", "postgres")]
    [InlineData("[fd00::5]:5433", "", "fd00::5", "5433", "postgres")]
    [InlineData("fd00::5", "", "fd00::5", "5432", "postgres")]
    [InlineData("http://10.0.0.5:8000", "", "10.0.0.5", "5432", "postgres")]
    // A connection string, whose user is taken unless one is set.
    [InlineData("postgres://postgres.your-tenant-id:p@ss/w:rd@10.0.0.5:6000/postgres?sslmode=disable", "", "10.0.0.5", "6000", "postgres.your-tenant-id")]
    [InlineData("postgresql://postgres.your-tenant-id@db.lan/postgres", "reader.your-tenant-id", "db.lan", "5432", "reader.your-tenant-id")]
    [InlineData("Host=10.0.0.5;Port=5433;Database=postgres;Username=postgres.your-tenant-id;Password=x", "", "10.0.0.5", "5433", "postgres.your-tenant-id")]
    public async Task ASupabaseSomeoneHosts_IsConnectedToAsItsSet(string server, string user, string host, string port, string signsIn)
    {
        var connection = await Connect(new SupabaseLocation { Pooler = server, User = user }, "https://supabase.example.com:8443");

        Assert.Equal((host, port, signsIn), (connection["Host"], connection["Port"], connection["Username"]));
        // The credential's password, never the pasted one.
        Assert.Equal("p;w=1", connection["Password"]);
        Assert.Equal("Prefer", connection["SSL Mode"]);
    }

    [Fact]
    public async Task ASupabaseSomeoneHosts_CanBeMadeToEncrypt()
        => Assert.Equal("Require", (await Connect(new SupabaseLocation { RequireEncryption = true }, "https://supabase.example.com"))["SSL Mode"]);

    [Fact]
    public async Task AProjectWithItsOwnDomain_ConnectsThroughSupabasesPooler()
    {
        const string url = "https://api.example.com", pooler = "aws-0-eu-west-1.pooler.supabase.com";

        var connection = await Connect(new SupabaseLocation { Pooler = $"postgresql://postgres.fakeproject:x@{pooler}:6543/postgres" }, url);
        var unnamed = await Assert.ThrowsAsync<GearsException>(() => Connect(new SupabaseLocation { Pooler = pooler }, url));

        Assert.Equal((pooler, "5432", "postgres.fakeproject", "Require"), (connection["Host"], connection["Port"], connection["Username"], connection["SSL Mode"]));
        Assert.Contains("postgres.abcdefghijklmnop", unnamed.Message);
    }

    [Theory]
    [InlineData("db.lan:port")]
    [InlineData("db.lan:70000")]
    [InlineData("not a host")]
    [InlineData("Port=5432")]
    public async Task AHostThatCantBeRead_IsSaidSo(string server)
        => Assert.StartsWith("The database host can't be read", (await Assert.ThrowsAsync<GearsException>(
            () => Connect(new SupabaseLocation { Pooler = server }, "https://supabase.example.com"))).Message);
    #endregion

    #region Nodes
    [Fact]
    public async Task Rows_AreRead_AndFiltered_WithValuesThatCantAddFiltersOfTheirOwn()
    {
        using var fixture = new SupabaseFixture();
        var input = new WorkState();
        input.Set("who", "O'Neil & Co");
        input.Set("least", 10);

        var one = await fixture.Run<GetSupabaseRowNode>(new GetSupabaseRowSettings { Where = Pairs(("customer", "{{ who }}")) }, input);
        var none = await fixture.Run<GetSupabaseRowNode>(new GetSupabaseRowSettings { Where = Pairs(("id", "9")), Required = true });
        var many = await fixture.Run<GetSupabaseRowsNode>(new GetSupabaseRowsSettings { Filter = "total=gt.{{ least }}&customer=neq.{{ who }}", Columns = "id,total" }, input);
        var nulls = await fixture.Run<GetSupabaseRowsNode>(new GetSupabaseRowsSettings { Where = Pairs(("note", "")) });

        Assert.Equal(2, one.State.Values["row"]!["id"]!.GetValue<int>());
        Assert.Equal((NodeOutcome.Failure, "No row of orders matches."), (none.Result.Outcome, none.Result.Message));
        Assert.Equal("""[{"id":1,"total":1200.5}]""", many.State.Values["rows"]!.ToJsonString());
        Assert.Equal(1, Assert.Single(nulls.State.Values["rows"]!.AsArray())!["id"]!.GetValue<int>());
        Assert.Contains("GET /rest/v1/orders?customer=eq.O%27Neil%20%26%20Co&limit=1&offset=0", fixture.Supabase.Requests);
    }

    [Fact]
    public async Task ManyRows_AreRead_PastTheProjectsOwnLimit()
    {
        using var fixture = new SupabaseFixture();
        fixture.Supabase.Tables["big"] = [.. Enumerable.Range(1, 25).Select(i => new JsonObject { ["id"] = i })];
        fixture.Supabase.MaxRows = 10;

        var all = await fixture.Run<GetSupabaseRowsNode>(new GetSupabaseRowsSettings { Table = "big", Order = "id.desc" });
        var some = await fixture.Run<GetSupabaseRowsNode>(new GetSupabaseRowsSettings { Table = "big", Limit = 12 });

        Assert.Equal(Enumerable.Range(1, 25).Reverse(), all.State.Values["rows"]!.AsArray().Select(r => r!["id"]!.GetValue<int>()));
        Assert.Equal("12 rows from big.", some.Result.Message);
    }

    [Fact]
    public async Task Rows_AreAdded_Saved_ChangedAndDeleted()
    {
        using var fixture = new SupabaseFixture();
        var orders = fixture.Supabase.Tables["orders"];
        var input = new WorkState();
        input.Set("lines", JsonNode.Parse("""[{"id":1,"total":5},{"customer":"New","total":6}]"""));
        input.Set("tags", new JsonArray("a", "b"));

        var created = await fixture.Run<CreateSupabaseRowNode>(new CreateSupabaseRowSettings { Values = Pairs(("customer", "Pat"), ("tags", "{{ tags }}"), ("note", "")) }, input);
        var refused = await fixture.Run<CreateSupabaseRowNode>(new CreateSupabaseRowSettings { Values = Pairs(("id", "{{ 1 }}")) });
        var saved = await fixture.Run<UpsertSupabaseRowNode>(new UpsertSupabaseRowSettings { Rows = "lines", Match = ["id"] }, input);
        var updated = await fixture.Run<UpdateSupabaseRowsNode>(new UpdateSupabaseRowsSettings { Where = Pairs(("customer", "Acme")), Values = Pairs(("note", "seen")) });
        var deleted = await fixture.Run<DeleteSupabaseRowsNode>(new DeleteSupabaseRowsSettings { Filter = "id=in.(2,3)" });

        Assert.Equal("""[{"id":4,"customer":"Pat","tags":["a","b"],"note":null}]""", created.State.Values["created"]!.ToJsonString());
        Assert.Equal("Supabase refused it: duplicate key value violates unique constraint \"pkey\". Key already exists.", refused.Result.Message);
        Assert.Equal("Saved 2 rows in orders.", saved.Result.Message);
        Assert.Equal(5, orders[0]["total"]!.GetValue<int>());
        Assert.Equal("Changed 2 rows in orders.", updated.Result.Message);
        Assert.Equal("Deleted 2 rows from orders.", deleted.Result.Message);
        Assert.Equal([1, 4, 5], orders.Select(o => int.Parse(o["id"]!.ToString())));
        Assert.Equal("seen", orders[0]["note"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(null, "Say which rows: with none, it would be every one.")]
    [InlineData("select=id", "select=id isn't a filter: one looks like total=gt.100.")]
    [InlineData("total", "total isn't a filter: one looks like total=gt.100.")]
    public async Task ADelete_NeedsAFilter(string? filter, string message)
    {
        using var fixture = new SupabaseFixture();

        var run = await fixture.Run<DeleteSupabaseRowsNode>(new DeleteSupabaseRowsSettings { Filter = filter });
        var missing = await fixture.Run<UpdateSupabaseRowsNode>(new UpdateSupabaseRowsSettings { Where = Pairs(("id", "{{ gone }}")), Values = Pairs(("note", "x")) });

        Assert.Equal((NodeOutcome.Failure, message), (run.Result.Outcome, run.Result.Message));
        Assert.Equal("There's no value for id to match, so nothing was changed.", missing.Result.Message);
        Assert.Empty(fixture.Supabase.Requests);
    }

    [Fact]
    public async Task AFunction_IsCalled_InItsSchema()
    {
        using var fixture = new SupabaseFixture();
        fixture.Supabase.Functions["add_up"] = a => a["a"]!.GetValue<int>() + a["b"]!.GetValue<int>();

        var called = await fixture.Run<CallSupabaseFunctionNode>(new CallSupabaseFunctionSettings { Function = "add_up", Schema = "math", Arguments = Pairs(("a", "{{ 2 }}"), ("b", "{{ 3 }}")) });
        var profile = fixture.Supabase.LastHeaders["Content-Profile"];
        var missing = await fixture.Run<CallSupabaseFunctionNode>(new CallSupabaseFunctionSettings { Function = "gone" });

        Assert.Equal(5, called.State.Values["result"]!.GetValue<int>());
        Assert.Equal("math", profile);
        Assert.Equal("Supabase refused it: Could not find the function public.gone in the schema cache.", missing.Result.Message);
    }

    [Fact]
    public async Task AnExecuteStep_ReadsAndChangesNothing()
    {
        using var fixture = new SupabaseFixture(dryRun: true);

        var created = await fixture.Run<CreateSupabaseRowNode>(new CreateSupabaseRowSettings { Values = Pairs(("customer", "x")) });
        var updated = await fixture.Run<UpdateSupabaseRowsNode>(new UpdateSupabaseRowsSettings { Where = Pairs(("customer", "Acme")), Values = Pairs(("note", "x")) });
        var deleted = await fixture.Run<DeleteSupabaseRowsNode>(new DeleteSupabaseRowsSettings { Where = Pairs(("id", "1")) });
        var called = await fixture.Run<CallSupabaseFunctionNode>(new CallSupabaseFunctionSettings { Function = "f" });

        Assert.Equal("1 row would be added to orders (an Execute step adds nothing).", created.Result.Message);
        Assert.Equal("2 rows would be changed in orders (an Execute step changes nothing).", updated.Result.Message);
        Assert.Equal("1 row would be deleted from orders (an Execute step deletes nothing).", deleted.Result.Message);
        Assert.Equal("f would be called (an Execute step calls nothing).", called.Result.Message);
        Assert.All(fixture.Supabase.Requests, r => Assert.StartsWith("GET", r));
    }
    #endregion
}
