using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Gears.Connectors.Supabase;

/// <summary>Supabase refused a request, or answered with an error.</summary>
/// <param name="status">The HTTP status.</param>
/// <param name="code">The error's code: PostgREST's (<c>PGRST205</c>) or Postgres's (<c>23505</c>).</param>
/// <param name="message">What happened, for people.</param>
public sealed class SupabaseException(HttpStatusCode status, string? code, string message) : Exception(message)
{
    /// <summary>The HTTP status.</summary>
    public HttpStatusCode Status { get; } = status;

    /// <summary>The error's code, when it gave one.</summary>
    public string? Code { get; } = code;
}

/// <summary>What a project's REST API has.</summary>
/// <param name="Tables">Its tables and views.</param>
/// <param name="Functions">Its database functions.</param>
public sealed record SupabaseApi(IReadOnlyList<string> Tables, IReadOnlyList<string> Functions);

/// <summary>
/// The rows a call is for: PostgREST's filters, each a column with an operator and a value
/// (<c>total=gt.100</c>), already escaped.
/// </summary>
/// <param name="Terms">The filters; a row has to match all of them.</param>
public sealed record SupabaseFilter(IReadOnlyList<string> Terms)
{
    /// <summary>Whether it's for every row.</summary>
    public bool IsEmpty => Terms.Count == 0;

    /// <summary>A column having a value, or none for null.</summary>
    public static string Equal(string column, JsonNode? value) => $"{Uri.EscapeDataString(column)}=" + value switch
    {
        null => "is.null",
        JsonValue v when v.TryGetValue<string>(out var text) => "eq." + Uri.EscapeDataString(text),
        _ => "eq." + Uri.EscapeDataString(value.ToJsonString())
    };
}

/// <summary>
/// A Supabase project's REST API (PostgREST), over <see cref="ConnectorHttp"/>: the rows of its
/// tables and views, and its database functions.
/// </summary>
public sealed class SupabaseClient : IDisposable
{
    /// <summary>How many rows are asked for at a time: Supabase gives no more unless a project's settings say so.</summary>
    public const int PageSize = 1000;

    private static readonly SocketsHttpHandler Network = new() { PooledConnectionLifetime = TimeSpan.FromMinutes(5), AllowAutoRedirect = false };
    private static readonly SupabaseAuthentication Authentication = new();

    private readonly HttpClient _http;

    /// <summary>A client for a project.</summary>
    /// <param name="credentials">The project's credential.</param>
    /// <param name="logger">Where requests are logged.</param>
    /// <param name="inner">What sends the requests (a test's fake); null for the network.</param>
    public SupabaseClient(SupabaseCredentials credentials, ILogger? logger = null, HttpMessageHandler? inner = null)
        => _http = ConnectorHttp.Create(Authentication, credentials, new ConnectorHttpOptions { BaseAddress = credentials.Address() }, logger, inner ?? Network);

    /// <summary>A client for a project, with a run's or the Studio's services: their HTTP handler (a test's) and logging.</summary>
    public static SupabaseClient For(SupabaseCredentials credentials, IServiceProvider services)
        => new(credentials, services.GetService<ILoggerFactory>()?.CreateLogger("Gears.Connectors.Supabase"), services.GetService<HttpMessageHandler>());

    /// <summary>The tables, views and functions a schema's API has. Only a secret key may ask.</summary>
    /// <param name="schema">The schema; null for the API's own (<c>public</c>).</param>
    /// <param name="token">A token to cancel the call.</param>
    public async Task<SupabaseApi> DescribeAsync(string? schema, CancellationToken token = default)
    {
        var paths = (await SendAsync(HttpMethod.Get, "rest/v1/", schema, null, null, token) as JsonObject)?["paths"] as JsonObject ?? [];
        var names = paths.Select(p => p.Key.Trim('/')).Where(p => p.Length > 0).ToList();
        return new SupabaseApi([.. names.Where(n => !n.StartsWith("rpc/", StringComparison.Ordinal)).Order(StringComparer.OrdinalIgnoreCase)],
            [.. names.Where(n => n.StartsWith("rpc/", StringComparison.Ordinal)).Select(n => n["rpc/".Length..]).Order(StringComparer.OrdinalIgnoreCase)]);
    }

    /// <summary>Asks for what any of the project's keys may.</summary>
    /// <exception cref="SupabaseException">The key isn't the project's.</exception>
    public Task CheckKeyAsync(CancellationToken token = default) => SendAsync(HttpMethod.Get, "auth/v1/settings", null, null, null, token);

    /// <summary>Reads rows.</summary>
    /// <param name="table">The table or view.</param>
    /// <param name="schema">Its schema; null for the API's own.</param>
    /// <param name="filter">Which rows.</param>
    /// <param name="select">The columns (<c>id,name,customer(name)</c>); null for all.</param>
    /// <param name="order">How to sort (<c>created_at.desc</c>); null for as they come.</param>
    /// <param name="limit">The most rows.</param>
    /// <param name="token">A token to cancel the call.</param>
    public async Task<JsonArray> ReadAsync(string table, string? schema, SupabaseFilter filter, string? select, string? order, int limit, CancellationToken token = default)
    {
        var rows = new JsonArray();
        while (rows.Count < limit)
        {
            var size = Math.Min(PageSize, limit - rows.Count);
            var page = await SendAsync(HttpMethod.Get, Address(table, [.. filter.Terms, Term("select", select), Term("order", order), $"limit={size}", $"offset={rows.Count}"]),
                schema, null, null, token) as JsonArray ?? [];
            // A page can be shorter than asked for because the project's own limit is lower, so only an empty one is the end.
            if (page.Count == 0)
                break;
            foreach (var row in page.ToList())
            {
                page.Remove(row);
                rows.Add(row);
            }
        }
        return rows;
    }

    /// <summary>Adds rows, returning them as they're kept.</summary>
    /// <param name="table">The table.</param>
    /// <param name="schema">Its schema; null for the API's own.</param>
    /// <param name="rows">The rows. Columns one leaves out get their defaults.</param>
    /// <param name="onConflict">
    /// The columns, separated by commas, that say a row is there already: that one is changed
    /// instead. Null to add every row, and be refused when one's there.
    /// </param>
    /// <param name="token">A token to cancel the call.</param>
    public async Task<JsonArray> InsertAsync(string table, string? schema, JsonArray rows, string? onConflict = null, CancellationToken token = default)
    {
        List<string> prefer = ["return=representation"];
        if (onConflict is not null)
            prefer.Add("resolution=merge-duplicates");
        string? columns = null;
        var names = rows.SelectMany(r => ((JsonObject)r!).Select(p => p.Key)).Distinct(StringComparer.Ordinal).ToList();
        if (rows.Any(r => ((JsonObject)r!).Count != names.Count))
        {
            // Rows with different columns are refused unless all of the columns are named.
            columns = string.Join(',', names.Select(n => $"\"{n.Replace("\\", "\\\\").Replace("\"", "\\\"")}\""));
            prefer.Add("missing=default");
        }
        return await SendAsync(HttpMethod.Post, Address(table, [Term("on_conflict", onConflict), Term("columns", columns)]), schema, rows, string.Join(',', prefer), token) as JsonArray ?? [];
    }

    /// <summary>Changes the rows a filter finds, returning them as they are after.</summary>
    /// <exception cref="ArgumentException">The filter is empty: it would change every row.</exception>
    public async Task<JsonArray> UpdateAsync(string table, string? schema, SupabaseFilter filter, JsonObject values, CancellationToken token = default)
        => filter.IsEmpty ? throw new ArgumentException("A filter is needed.", nameof(filter))
            : await SendAsync(HttpMethod.Patch, Address(table, filter.Terms), schema, values, "return=representation", token) as JsonArray ?? [];

    /// <summary>Deletes the rows a filter finds, returning them as they were.</summary>
    /// <exception cref="ArgumentException">The filter is empty: it would delete every row.</exception>
    public async Task<JsonArray> DeleteAsync(string table, string? schema, SupabaseFilter filter, CancellationToken token = default)
        => filter.IsEmpty ? throw new ArgumentException("A filter is needed.", nameof(filter))
            : await SendAsync(HttpMethod.Delete, Address(table, filter.Terms), schema, null, "return=representation", token) as JsonArray ?? [];

    /// <summary>Calls a database function, returning what it returns.</summary>
    public Task<JsonNode?> CallAsync(string function, string? schema, JsonObject arguments, CancellationToken token = default)
        => SendAsync(HttpMethod.Post, $"rest/v1/rpc/{Uri.EscapeDataString(function)}", schema, arguments, null, token);

    private static string Address(string table, IReadOnlyList<string> query)
        => $"rest/v1/{Uri.EscapeDataString(table)}" + (query.Where(q => q.Length > 0).ToList() is { Count: > 0 } terms ? "?" + string.Join('&', terms) : "");

    private static string Term(string name, string? value) => string.IsNullOrWhiteSpace(value) ? "" : $"{name}={Uri.EscapeDataString(value.Trim())}";

    private async Task<JsonNode?> SendAsync(HttpMethod method, string address, string? schema, JsonNode? body, string? prefer, CancellationToken token)
    {
        using var request = new HttpRequestMessage(method, address);
        if (!string.IsNullOrWhiteSpace(schema))
            request.Headers.TryAddWithoutValidation(method == HttpMethod.Get ? "Accept-Profile" : "Content-Profile", schema.Trim());
        if (prefer is not null)
            request.Headers.TryAddWithoutValidation("Prefer", prefer);
        if (body is not null)
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await _http.SendAsync(request, token);
        var text = await response.Content.ReadAsStringAsync(token);
        JsonNode? json = null;
        try
        {
            json = text.Length == 0 ? null : JsonNode.Parse(text);
        }
        catch (JsonException) when (!response.IsSuccessStatusCode)
        {
            // An error from what's in front of the API, as HTML.
        }
        return response.IsSuccessStatusCode ? json : throw Error(response, json as JsonObject);
    }

    private static SupabaseException Error(HttpResponseMessage response, JsonObject? error)
    {
        string? Text(string name) => error?[name]?.ToString() is { Length: > 0 } text ? text : null;
        var said = string.Join(' ', new[] { Text("message") ?? Text("msg") ?? Text("error"), Text("details"), Text("hint") }.Where(p => p is not null).Select(p => p!.TrimEnd('.') + "."));
        return new SupabaseException(response.StatusCode, Text("code"), response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => $"Supabase refused the key: {(said.Length > 0 ? said : "check it's this project's.")}",
            HttpStatusCode.Forbidden => $"Supabase refused it: {(said.Length > 0 ? said : "the key may not do this.")}",
            _ => said.Length > 0 ? $"Supabase refused it: {said}" : $"Supabase answered {(int)response.StatusCode} {response.ReasonPhrase}."
        });
    }

    /// <inheritdoc/>
    public void Dispose() => _http.Dispose();
}
