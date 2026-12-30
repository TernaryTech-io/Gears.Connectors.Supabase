using System.ComponentModel.DataAnnotations;
using System.Data.Common;
using Gears.Data;
using Gears.Pipelines;

namespace Gears.Connectors.Supabase;

/// <summary>How to reach a project's database.</summary>
public sealed class SupabaseLocation
{
    /// <summary>The session pooler's host; empty to connect directly.</summary>
    [Display(Name = "Session pooler host", Description = "From the project's Connect dialog, under Session pooler: aws-0-eu-west-1.pooler.supabase.com (or paste its whole connection string). Empty to connect directly, which needs IPv6, or Supabase's IPv4 add-on.")]
    public string Pooler { get; set; } = "";

    /// <summary>The database's user.</summary>
    [Display(Name = "User", Description = "A database role of your own, with the credential's password. Empty for postgres.")]
    public string User { get; set; } = "";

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
        var host = credentials.Address().Host;
        if (!host.EndsWith(Domain, StringComparison.OrdinalIgnoreCase) || host[..^Domain.Length] is not { Length: > 0 } project || project.Contains('.'))
            throw new GearsException(GearsError.Validation, $"{host} isn't a project on supabase.co, so its database's address isn't known. Connect to a Supabase you host yourself as an external PostgreSQL database.");
        if (string.IsNullOrWhiteSpace(credentials.DatabasePassword))
            throw new GearsException(GearsError.Validation, "The Supabase credential has no database password: a data source needs it.");
        var user = string.IsNullOrWhiteSpace(settings.User) ? "postgres" : settings.User.Trim();
        var pooler = HostOf(settings.Pooler);
        var connection = new DbConnectionStringBuilder
        {
            ["Host"] = pooler ?? $"db.{project}{Domain}",
            // The session pooler's port. The transaction pooler's (6543) has no prepared statements.
            ["Port"] = 5432,
            ["Database"] = string.IsNullOrWhiteSpace(settings.Database) ? "postgres" : settings.Database.Trim(),
            // The pooler serves every project of a region: the user says which.
            ["Username"] = pooler is null || user.EndsWith("." + project, StringComparison.Ordinal) ? user : $"{user}.{project}",
            ["Password"] = credentials.DatabasePassword,
            ["SSL Mode"] = "Require",
            // The smallest projects' poolers take 15 connections.
            ["Maximum Pool Size"] = 10
        };
        return Task.FromResult(new ResolvedConnection(connection.ConnectionString));
    }

    /// <summary>The pooler's host in what people paste: the host, or the connection string it's in. Null for none.</summary>
    /// <exception cref="GearsException">It's neither.</exception>
    internal static string? HostOf(string? pooler)
    {
        var text = pooler?.Trim() ?? "";
        if (text.Length == 0)
            return null;
        // postgresql://postgres.ref:[YOUR-PASSWORD]@aws-0-eu-west-1.pooler.supabase.com:5432/postgres
        var host = text[(text.LastIndexOf('@') + 1)..].Split(':', '/', '?')[0];
        return host.Contains('.') && Uri.CheckHostName(host) == UriHostNameType.Dns ? host
            : throw new GearsException(GearsError.Validation, "The session pooler host looks like aws-0-eu-west-1.pooler.supabase.com: copy it from the project's Connect dialog.");
    }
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
