using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Gears.Connectors.Supabase.Testing;

/// <summary>
/// An in-memory Supabase project, as an <see cref="HttpMessageHandler"/>: the part of its REST API
/// (PostgREST) the connector uses. It stands alone (it uses nothing else of the connector), so a
/// test can compile it in. Give it to the connector as the services' <see cref="HttpMessageHandler"/>.
/// </summary>
public sealed partial class FakeSupabase : HttpMessageHandler
{
    /// <summary>The project's address.</summary>
    public const string Url = "https://fakeproject.supabase.co";

    /// <summary>Its secret key.</summary>
    public const string SecretKey = "sb_secret_fake";

    /// <summary>Its older secret key, a JWT.</summary>
    public const string ServiceRoleKey = "eyJhbGciOiJIUzI1NiJ9.fake.service";

    /// <summary>Its publishable key.</summary>
    public const string PublishableKey = "sb_publishable_fake";

    private readonly object _lock = new();
    private readonly List<string> _requests = [];

    /// <summary>The tables: each row with its values by column. An <c>id</c> is given to a row without one.</summary>
    public Dictionary<string, List<JsonObject>> Tables { get; } = new(StringComparer.Ordinal);

    /// <summary>The database functions.</summary>
    public Dictionary<string, Func<JsonObject, JsonNode?>> Functions { get; } = new(StringComparer.Ordinal);

    /// <summary>The most rows it gives at a time (the project's Max rows).</summary>
    public int MaxRows { get; set; } = 1000;

    /// <summary>The requests it was sent: method, path and query.</summary>
    public IReadOnlyList<string> Requests
    {
        get
        {
            lock (_lock)
                return [.. _requests];
        }
    }

    /// <summary>The last request's headers.</summary>
    public IReadOnlyDictionary<string, string> LastHeaders { get; private set; } = new Dictionary<string, string>();

    /// <inheritdoc/>
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (_lock)
        {
            _requests.Add($"{request.Method} {request.RequestUri!.PathAndQuery}");
            LastHeaders = request.Headers.ToDictionary(h => h.Key, h => string.Join(',', h.Value), StringComparer.OrdinalIgnoreCase);
            var key = LastHeaders.GetValueOrDefault("apikey");
            var bearer = LastHeaders.GetValueOrDefault("Authorization");
            if (key is not (SecretKey or ServiceRoleKey or PublishableKey))
                return Error(HttpStatusCode.Unauthorized, null, "Invalid API key", "Double check your Supabase `anon` or `service_role` API key.");
            // A newer key isn't a JWT, so as a bearer token it's refused; an older one needs to be one.
            if (bearer != (key == ServiceRoleKey ? $"Bearer {key}" : null))
                return Error(HttpStatusCode.Unauthorized, "PGRST301", "Expected 3 parts in JWT; got 1");
            var path = request.RequestUri.AbsolutePath;
            if (path == "/auth/v1/settings")
                return Json(new JsonObject { ["external"] = new JsonObject() });
            if (path == "/rest/v1/")
                return key == PublishableKey ? Error(HttpStatusCode.Unauthorized, null, "Access to schema is forbidden", "Only the `service_role` API key can be used for this endpoint.")
                    : Json(new JsonObject { ["paths"] = new JsonObject(Tables.Keys.Select(t => "/" + t).Concat(Functions.Keys.Select(f => "/rpc/" + f)).Prepend("/").Select(p => KeyValuePair.Create(p, (JsonNode?)new JsonObject()))) });
            var name = Uri.UnescapeDataString(path["/rest/v1/".Length..]);
            if (name.StartsWith("rpc/", StringComparison.Ordinal))
                return Functions.TryGetValue(name["rpc/".Length..], out var function) ? Json(function(JsonNode.Parse(body)!.AsObject()))
                    : Error(HttpStatusCode.NotFound, "PGRST202", $"Could not find the function public.{name["rpc/".Length..]} in the schema cache");
            if (!Tables.TryGetValue(name, out var rows))
                return Error(HttpStatusCode.NotFound, "PGRST205", $"Could not find the table 'public.{name}' in the schema cache");
            return Rows(request.Method.Method, rows, request.RequestUri.Query, body);
        }
    }

    private HttpResponseMessage Rows(string method, List<JsonObject> rows, string query, string body)
    {
        var terms = query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Select(t => t.Split('=', 2)).Select(t => (Name: Uri.UnescapeDataString(t[0]), Value: Uri.UnescapeDataString(t[1]))).ToList();
        string? Of(string name) => terms.FirstOrDefault(t => t.Name == name).Value;
        IEnumerable<JsonObject> found = rows;
        foreach (var (column, value) in terms.Where(t => t.Name is not ("select" or "order" or "limit" or "offset" or "columns" or "on_conflict")))
        {
            var test = Operator().Match(value);
            if (!test.Success)
                return Error(HttpStatusCode.BadRequest, "PGRST100", $"\"failed to parse filter ({value})\"");
            found = found.Where(r => Matches(r[column], test.Groups["op"].Value, test.Groups["value"].Value));
        }
        var matched = found.ToList();
        switch (method)
        {
            case "GET":
                foreach (var part in (Of("order") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Reverse())
                    matched = [.. part.EndsWith(".desc", StringComparison.Ordinal) ? matched.OrderByDescending(r => Text(r[part[..^5]]), Values) : matched.OrderBy(r => Text(r[part]), Values)];
                var columns = Of("select")?.Split(',');
                return Json(new JsonArray([.. matched.Skip(int.Parse(Of("offset") ?? "0")).Take(Math.Min(MaxRows, int.Parse(Of("limit") ?? "1000000")))
                    .Select(r => columns is null ? r.DeepClone() : new JsonObject(columns.Select(c => KeyValuePair.Create(c, r[c]?.DeepClone()))))]));
            case "POST":
            {
                var given = JsonNode.Parse(body)!.AsArray().Select(r => (JsonObject)r!).ToList();
                var prefer = LastHeaders["Prefer"];
                if (given.Select(r => string.Join(',', r.Select(p => p.Key).Order())).Distinct().Count() > 1 && (Of("columns") is null || !prefer.Contains("missing=default")))
                    return Error(HttpStatusCode.BadRequest, "PGRST102", "All object keys must match");
                var saved = new JsonArray();
                foreach (var row in given)
                {
                    var keys = (Of("on_conflict") ?? "id").Split(',');
                    var there = keys.All(k => row[k] is not null) ? rows.FirstOrDefault(r => keys.All(k => Text(r[k]) == Text(row[k]))) : null;
                    if (there is not null && !prefer.Contains("resolution=merge-duplicates"))
                        return Error(HttpStatusCode.Conflict, "23505", "duplicate key value violates unique constraint \"pkey\"", null, "Key already exists.");
                    if (there is null)
                    {
                        there = new JsonObject { ["id"] = rows.Count == 0 ? 1 : rows.Max(r => int.Parse(Text(r["id"])!)) + 1 };
                        rows.Add(there);
                    }
                    foreach (var (column, value) in row)
                        there[column] = value?.DeepClone();
                    saved.Add(there.DeepClone());
                }
                return Json(saved, HttpStatusCode.Created);
            }
            case "PATCH":
                foreach (var row in matched)
                    foreach (var (column, value) in JsonNode.Parse(body)!.AsObject())
                        row[column] = value?.DeepClone();
                return Json(new JsonArray([.. matched.Select(r => r.DeepClone())]));
            case "DELETE":
                rows.RemoveAll(matched.Contains);
                return Json(new JsonArray([.. matched.Select(r => r.DeepClone())]));
            default:
                return Error(HttpStatusCode.MethodNotAllowed, null, "Method not allowed");
        }
    }

    private static string? Text(JsonNode? value) => value?.ToString();

    private static readonly Comparer<string?> Values = Comparer<string?>.Create((a, b) =>
        decimal.TryParse(a, out var x) && decimal.TryParse(b, out var y) ? x.CompareTo(y) : string.CompareOrdinal(a, b));

    private static bool Matches(JsonNode? cell, string test, string value) => test switch
    {
        "is" => value == "null" && cell is null,
        "eq" => cell is not null && Text(cell) == value,
        "neq" => cell is not null && Text(cell) != value,
        "gt" => cell is not null && Values.Compare(Text(cell), value) > 0,
        "lt" => cell is not null && Values.Compare(Text(cell), value) < 0,
        _ => cell is not null && value.Trim('(', ')').Split(',').Contains(Text(cell))
    };

    [GeneratedRegex("^(?<op>is|eq|neq|gt|lt|in)\\.(?<value>.*)$", RegexOptions.Singleline)]
    private static partial Regex Operator();

    private static HttpResponseMessage Json(JsonNode? json, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(json?.ToJsonString() ?? "", Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Error(HttpStatusCode status, string? code, string message, string? hint = null, string? details = null)
        => Json(new JsonObject { ["code"] = code, ["message"] = message, ["hint"] = hint, ["details"] = details }, status);
}
