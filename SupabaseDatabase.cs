using System.ComponentModel.DataAnnotations;
using System.Data.Common;
using Gears.Data;
using Gears.Pipelines;

namespace Gears.Connectors.Supabase;

/// <summary>How to reach a project's database, on supabase.co or a Supabase someone hosts.</summary>
public sealed class SupabaseLocation
{
    /// <summary>The database's host (supabase.co's session pooler's), which may have a port; or a connection string. Saved as the pooler, its first use.</summary>
    [Display(Name = "Database host", Description = "On supabase.co: the Session pooler's host, from the project's Connect dialog (aws-0-eu-west-1.pooler.supabase.com). Empty connects directly, which needs IPv6, or Supabase's IPv4 add-on. On a Supabase you host: the server its database answers on, with its port if that isn't 5432 (10.0.0.5:5433). Empty for the Project URL's. Either can be a whole connection string.")]
    public string Pooler { get; set; } = "";

    /// <summary>The database's user.</summary>
    [Display(Name = "User", Description = "Empty for postgres, or the connection string's user. A Supabase you host usually wants its POOLER_TENANT_ID too: postgres.your-tenant-id.")]
    public string User { get; set; } = "";

    /// <summary>Whether a Supabase someone hosts must encrypt the connection; supabase.co's always is.</summary>
    [Display(Name = "Require encryption", Description = "For a Supabase you host: don't connect unless its database has SSL set up, which it doesn't at first. Off, the connection is encrypted only if it can be. On supabase.co it always is.")]
    public bool RequireEncryption { get; set; }

    /// <summary>The database's name.</summary>
    [Required, Display(Name = "Database")]
    public string Database { get; set; } = "postgres";
}

/// <summary>
/// A Supabase project's Postgres as an External Data Source. It's read, queried and written as any
/// Postgres is, so joins, raw queries and transactions all work, and the API's row limits don't apply.
/// </summary>
public sealed class SupabaseDatabaseCapability : DatabaseCapability<SupabaseLocation, SupabaseCredentials>
{
    private const string Domain = ".supabase.co";

    /// <summary>The domain of supabase.co's poolers.</summary>
    private const string PoolerDomain = ".supabase.com";

    private const int DefaultPort = 5432;

    /// <inheritdoc/>
    public override string Kind => SupabaseConnector.DatabaseKind;

    /// <inheritdoc/>
    public override string Name => "Supabase";

    /// <inheritdoc/>
    public override string? Description => "A Supabase project's tables and views, with its database password.";

    /// <inheritdoc/>
    public override DataSourceProvider Provider => DataSourceProvider.PgSql;

    /// <summary>The Studio lists it with the API Data Sources: people know Supabase as a service, not as a Postgres server.</summary>
    public override bool Api => true;

    /// <inheritdoc/>
    public override Task<ResolvedConnection> ConnectAsync(SupabaseLocation settings, SupabaseCredentials credentials, IServiceProvider services, CancellationToken token = default)
    {
        var address = credentials.Address().Host;
        var project = ProjectOf(address);
        if (string.IsNullOrWhiteSpace(credentials.DatabasePassword))
            throw new GearsException(GearsError.Validation, "The Supabase credential has no database password: a data source needs it.");
        var given = DatabaseServer.Read(settings.Pooler);
        // A project with a domain of its own is still on supabase.co: its database's host says so.
        var hosted = project is not null || given is not null && IsSupabases(given.Host);
        if (hosted && given is not null && !(given.Host.Contains('.') && Uri.CheckHostName(given.Host) == UriHostNameType.Dns))
            throw new GearsException(GearsError.Validation, "The session pooler host looks like aws-0-eu-west-1.pooler.supabase.com: copy it from the project's Connect dialog.");
        var connection = new DbConnectionStringBuilder
        {
            ["Host"] = given?.Host ?? (project is null ? address.Trim('[', ']') : $"db.{project}{Domain}"),
            // supabase.co's session pooler's. Its transaction pooler's (6543) has no prepared statements.
            ["Port"] = hosted ? DefaultPort : given?.Port ?? DefaultPort,
            ["Database"] = string.IsNullOrWhiteSpace(settings.Database) ? "postgres" : settings.Database.Trim(),
            ["Username"] = User(settings.User, given, project),
            ["Password"] = credentials.DatabasePassword,
            // A self-hosted Supabase has no certificate until it's given one.
            ["SSL Mode"] = hosted || settings.RequireEncryption ? "Require" : "Prefer",
            // The smallest projects' poolers take 15 connections.
            ["Maximum Pool Size"] = 10
        };
        return Task.FromResult(new ResolvedConnection(connection.ConnectionString));
    }

    /// <summary>The project a supabase.co address is of; null for a Supabase someone hosts, or a project's own domain.</summary>
    /// <exception cref="GearsException">It's supabase.co's, but no project's.</exception>
    private static string? ProjectOf(string host)
    {
        if (host.EndsWith(Domain, StringComparison.OrdinalIgnoreCase) && host[..^Domain.Length] is { Length: > 0 } project && !project.Contains('.'))
            return project;
        return IsSupabases("." + host)
            ? throw new GearsException(GearsError.Validation, $"{host} isn't a project's URL: it looks like https://abcdefghijklmnop.supabase.co.")
            : null;
    }

    private static bool IsSupabases(string host)
        => host.EndsWith(Domain, StringComparison.OrdinalIgnoreCase) || host.EndsWith(PoolerDomain, StringComparison.OrdinalIgnoreCase);

    private static string User(string? set, DatabaseServer? given, string? project)
    {
        var user = string.IsNullOrWhiteSpace(set) ? null : set.Trim();
        // supabase.co's pooler serves every project of a region: the user says which.
        if (project is not null)
            return given is null || given.Host.EndsWith(Domain, StringComparison.OrdinalIgnoreCase) || user?.EndsWith("." + project, StringComparison.Ordinal) == true
                ? user ?? "postgres" : $"{user ?? "postgres"}.{project}";
        user ??= given?.User ?? "postgres";
        return given is not null && given.Host.EndsWith(PoolerDomain, StringComparison.OrdinalIgnoreCase) && !user.Contains('.')
            ? throw new GearsException(GearsError.Validation, "The pooler needs the project in the user, such as postgres.abcdefghijklmnop: copy it from the project's Connect dialog.")
            : user;
    }
}

/// <summary>Where a database answers, from what people paste: a host, one with its port, or a connection string.</summary>
internal sealed record DatabaseServer(string Host, int? Port, string? User)
{
    /// <summary>Reads it; null for none. A password in it is left out: the credential's is used.</summary>
    /// <exception cref="GearsException">It's neither.</exception>
    public static DatabaseServer? Read(string? given)
    {
        var text = given?.Trim() ?? "";
        if (text.Length == 0)
            return null;
        string? user = null;
        var scheme = text.IndexOf("://", StringComparison.Ordinal);
        if (scheme < 0 && text.Contains('='))
            return Settings(text);
        var web = scheme >= 0 && text.StartsWith("http", StringComparison.OrdinalIgnoreCase);
        if (scheme >= 0)
            text = text[(scheme + 3)..];
        // postgresql://postgres.ref:[YOUR-PASSWORD]@aws-0-eu-west-1.pooler.supabase.com:5432/postgres
        if (text.LastIndexOf('@') is >= 0 and var at)
        {
            user = Uri.UnescapeDataString(text[..at].Split(':')[0]);
            text = text[(at + 1)..];
        }
        text = text.Split('/', '?')[0];
        if (Uri.CheckHostName(text) == UriHostNameType.IPv6)
            return new DatabaseServer(text.Trim('[', ']'), null, Named(user));
        var colon = text.LastIndexOf(':');
        var port = colon > text.LastIndexOf(']') ? text[(colon + 1)..] : null;
        var host = port is null ? text : text[..colon];
        // A web address's port is the API's, not the database's.
        return Checked(host, web ? null : port, user);
    }

    /// <summary>Reads .NET's form: <c>Host=…;Port=…;Username=…</c>.</summary>
    private static DatabaseServer Settings(string text)
    {
        var settings = new DbConnectionStringBuilder();
        try { settings.ConnectionString = text; }
        catch (ArgumentException) { throw Unreadable(); }
        string? Value(params string[] names) => names.Select(n => settings.TryGetValue(n, out var value) ? value.ToString() : null).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
        return Checked(Value("Host", "Server") ?? "", Value("Port"), Value("Username", "User Id", "User"));
    }

    private static DatabaseServer Checked(string host, string? port, string? user)
    {
        var number = 0;
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown || port is not null && (!int.TryParse(port, System.Globalization.NumberStyles.None, null, out number) || number is < 1 or > 65535))
            throw Unreadable();
        return new DatabaseServer(host.Trim('[', ']'), port is null ? null : number, Named(user));
    }

    private static string? Named(string? user) => string.IsNullOrWhiteSpace(user) ? null : user.Trim();

    private static GearsException Unreadable()
        => new(GearsError.Validation, "The database host can't be read: give a host (10.0.0.5), one with its port (10.0.0.5:5433), or a connection string (postgresql://…).");
}

/// <summary>What the table and function pickers share: the project's API, described.</summary>
public abstract class SupabaseOptions : IConnectorOptions
{
    /// <inheritdoc/>
    public abstract string Key { get; }

    /// <summary>The names to pick from.</summary>
    protected abstract IReadOnlyList<string> Names(SupabaseApi api);

    /// <inheritdoc/>
    public async Task<OptionsPage> ListAsync(OptionsRequest request, IServiceProvider services, CancellationToken token)
    {
        var credentials = (IConnectorCredentials)services.GetService(typeof(IConnectorCredentials))!;
        using var client = SupabaseClient.For(credentials.Get<SupabaseCredentials>(request.Settings["credential"]?.ToString() ?? ""), services);
        SupabaseApi api;
        try
        {
            api = await client.DescribeAsync(request.Settings["schema"]?.ToString(), token);
        }
        catch (SupabaseException e) when (e.Status is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
        {
            throw new GearsException(GearsError.Validation, $"Only a secret key can list these: use one, or type the name. {e.Message}");
        }
        return new OptionsPage([.. Names(api).Where(n => string.IsNullOrWhiteSpace(request.Filter) || n.Contains(request.Filter.Trim(), StringComparison.OrdinalIgnoreCase))
            .Select(n => new OptionItem(n, n))]);
    }
}

/// <summary>A project's tables and views.</summary>
public sealed class TableOptions : SupabaseOptions
{
    /// <inheritdoc/>
    public override string Key => SupabaseConnector.Tables;

    /// <inheritdoc/>
    protected override IReadOnlyList<string> Names(SupabaseApi api) => api.Tables;
}

/// <summary>A project's database functions.</summary>
public sealed class FunctionOptions : SupabaseOptions
{
    /// <inheritdoc/>
    public override string Key => SupabaseConnector.Functions;

    /// <inheritdoc/>
    protected override IReadOnlyList<string> Names(SupabaseApi api) => api.Functions;
}
