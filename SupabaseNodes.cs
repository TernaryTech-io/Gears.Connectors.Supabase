using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using Gears.Pipelines;
using Gears.Pipelines.Data;
using Gears.Pipelines.Standard;
using Expr = Gears.Expressions.Expressions;

namespace Gears.Connectors.Supabase;

/// <summary>What every Supabase node's settings have.</summary>
public abstract class SupabaseNodeSettings
{
    /// <summary>The project's credential.</summary>
    [Required, Display(Name = "Credential"), Picks(SettingPicks.Credential, Kinds = SupabaseCredentials.Shape)]
    public string Credential { get; set; } = "";

    /// <summary>The schema.</summary>
    [Display(Name = "Schema", Description = "Empty for public. Another has to be exposed in the project's API settings.")]
    public string? Schema { get; set; }
}

/// <summary>What the Supabase nodes on a table have.</summary>
public abstract class SupabaseTableSettings : SupabaseNodeSettings
{
    /// <summary>The table or view.</summary>
    [Required, Display(Name = "Table"), Picks(SettingPicks.Option, Source = SupabaseConnector.Tables)]
    public string Table { get; set; } = "";
}

/// <summary>What the Supabase nodes that find rows have.</summary>
public abstract class SupabaseFilterSettings : SupabaseTableSettings
{
    /// <summary>The values the rows' columns have.</summary>
    [Display(Name = "Where", Description = "Rows with these values in these columns."), Picks(SettingPicks.Pairs)]
    public List<NamedValue> Where { get; set; } = [];

    /// <summary>More filters, as Supabase's API writes them.</summary>
    [Display(Name = "Filter", Description = "Other comparisons, as Supabase's API writes them: total=gt.100&status=in.(new,open). Values can come from {{ }}."), Picks(SettingPicks.Template)]
    public string? Filter { get; set; }
}

/// <summary>What a Supabase node's settings ask for can't be done. The message is for people.</summary>
public sealed class SupabaseNodeException(string message) : Exception(message);

/// <summary>What the Supabase nodes share: the credential, a client, and reading rows' values and filters from settings.</summary>
public abstract class SupabaseNode<TSettings>(IConnectorCredentials credentials, IServiceProvider services, NodeRunOptions? options)
    : Node<TSettings> where TSettings : SupabaseNodeSettings, new()
{
    // What a query's own words would do in a filter: a delete with only select=id has no filter, and is for every row.
    private static readonly HashSet<string> NotFilters = new(StringComparer.OrdinalIgnoreCase) { "select", "order", "limit", "offset", "columns", "on_conflict" };

    /// <summary>Whether it's an Execute step, which changes nothing.</summary>
    protected bool DryRun => options?.DryRun == true;

    /// <summary>A client for the node's project.</summary>
    protected SupabaseClient Client() => SupabaseClient.For(credentials.Get<SupabaseCredentials>(Settings.Credential), services);

    /// <summary>The schema; null for the API's own.</summary>
    protected string? Schema => string.IsNullOrWhiteSpace(Settings.Schema) ? null : Settings.Schema.Trim();

    /// <summary>A setting's text with its <c>{{ }}</c> worked out for the item.</summary>
    protected static string Render(NodeContext context, string? text)
        => string.IsNullOrWhiteSpace(text) ? "" : Expr.Render(text, Expr.NamesOf(context.State.Values)).Trim();

    /// <summary>A setting's text, which has to be there.</summary>
    protected static string Named(NodeContext context, string? text, string what)
        => Render(context, text) is { Length: > 0 } name ? name : throw new SupabaseNodeException($"Name the {what}.");

    /// <summary>Columns or arguments and their values: numbers, lists and objects from <c>{{ }}</c> stay what they are, and nothing is null.</summary>
    protected static JsonObject Values(NodeContext context, IEnumerable<NamedValue> pairs)
    {
        var names = Expr.NamesOf(context.State.Values);
        var values = new JsonObject();
        foreach (var pair in pairs.Where(p => !string.IsNullOrWhiteSpace(p.Name)))
            values[pair.Name.Trim()] = string.IsNullOrEmpty(pair.Value) ? null : Expr.ToJson(Expr.Evaluate(pair.Value, names));
        return values;
    }

    /// <summary>The rows a node writes: a list the item holds, or one row of values.</summary>
    protected static JsonArray Rows(NodeContext context, string? rows, IReadOnlyList<NamedValue> pairs)
    {
        if (string.IsNullOrWhiteSpace(rows))
            return Values(context, pairs) is { Count: > 0 } row ? new JsonArray(row) : throw new SupabaseNodeException("Give the row's values.");
        var names = Expr.NamesOf(context.State.Values);
        // A value's name (rows) or an expression ({{ rows }}).
        var given = Expr.ToJson(Expr.Evaluate(Expr.Has(rows) ? rows : $"{{{{ {rows} }}}}", names));
        return given is JsonArray list && list.All(r => r is JsonObject) ? list
            : throw new SupabaseNodeException($"Rows needs a list of rows, each with its values by column: {rows} isn't one.");
    }

    /// <summary>Which rows the settings mean.</summary>
    /// <param name="context">The item.</param>
    /// <param name="settings">The settings.</param>
    /// <param name="changes">Whether they're to be changed or deleted: then something has to say which, and with a value.</param>
    protected static SupabaseFilter FilterOf(NodeContext context, SupabaseFilterSettings settings, bool changes)
    {
        var where = Values(context, settings.Where);
        // An empty value is more likely one the item is missing than one that's meant.
        if (changes && where.FirstOrDefault(v => v.Value is null || v.Value is JsonValue j && j.TryGetValue<string>(out var text) && text.Length == 0).Key is { } empty)
            throw new SupabaseNodeException($"There's no value for {empty} to match, so nothing was changed.");
        var terms = where.Select(v => SupabaseFilter.Equal(v.Key, v.Value)).ToList();
        if (!string.IsNullOrWhiteSpace(settings.Filter))
            // Values are escaped as they go in, so one can't add a filter of its own.
            foreach (var term in Expr.Render(settings.Filter.Trim().TrimStart('?'), Expr.NamesOf(context.State.Values), Uri.EscapeDataString)
                .Split('&', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var name = term.Split('=')[0].Trim();
                if (name.Length == 0 || !term.Contains('=') || NotFilters.Contains(name))
                    throw new SupabaseNodeException($"{term} isn't a filter: one looks like total=gt.100.");
                terms.Add(term);
            }
        return changes && terms.Count == 0 ? throw new SupabaseNodeException("Say which rows: with none, it would be every one.") : new SupabaseFilter(terms);
    }

    /// <summary>"1 row", "2 rows".</summary>
    protected static string Count(int rows) => $"{rows:N0} row{(rows == 1 ? "" : "s")}";

    /// <summary>How many rows an Execute step found, which reads a page of them.</summary>
    protected static string Found(JsonArray rows) => rows.Count == SupabaseClient.PageSize ? $"{rows.Count:N0} rows or more" : Count(rows.Count);

    /// <inheritdoc/>
    public sealed override async Task<NodeResult> RunAsync(NodeContext context)
    {
        try
        {
            return await RunSupabaseAsync(context);
        }
        catch (Exception e) when (e is SupabaseException or SupabaseNodeException or Expressions.ExpressionException)
        {
            return Failure(e.Message);
        }
    }

    /// <summary>What the node does; Supabase's refusals become the node's failure.</summary>
    protected abstract Task<NodeResult> RunSupabaseAsync(NodeContext context);
}

/// <summary>The Create row node's settings.</summary>
public sealed class CreateSupabaseRowSettings : SupabaseTableSettings
{
    /// <summary>The columns' values.</summary>
    [Display(Name = "Values", Description = "Each column's name and value, from text or {{ }}. An empty one is null; a column left out gets its default."), Picks(SettingPicks.Pairs)]
    public List<NamedValue> Values { get; set; } = [];

    /// <summary>A list of rows on the item, instead of one row.</summary>
    [Display(Name = "Rows", Description = "To add many rows: the item's value with the list of them, each with its values by column. Values isn't used then."), Picks(SettingPicks.Template)]
    public string? Rows { get; set; }

    /// <summary>The value it goes into.</summary>
    [Display(Name = "Into", Description = "The value the list of new rows goes into, with what the database gave them (an id).")]
    public string Into { get; set; } = "created";
}

/// <summary>Adds rows to a table.</summary>
[NodeType("Supabase: Create row", Key = "supabase.create-row", Category = "Supabase",
    Description = "Adds a row, or a list of them, to a table.")]
public sealed class CreateSupabaseRowNode(IConnectorCredentials credentials, IServiceProvider services, NodeRunOptions? options = null)
    : SupabaseNode<CreateSupabaseRowSettings>(credentials, services, options)
{
    /// <inheritdoc/>
    protected override async Task<NodeResult> RunSupabaseAsync(NodeContext context)
    {
        var table = Named(context, Settings.Table, "table");
        var rows = Rows(context, Settings.Rows, Settings.Values);
        if (rows.Count == 0)
            return Success("There were no rows to add.");
        if (DryRun)
            return Success($"{Count(rows.Count)} would be added to {table} (an Execute step adds nothing).");
        using var client = Client();
        var created = await client.InsertAsync(table, Schema, rows, null, context.Cancellation);
        context.State.Set(Settings.Into, created);
        return Success($"Added {Count(rows.Count)} to {table}.");
    }
}

/// <summary>The Create or update row node's settings.</summary>
public sealed class UpsertSupabaseRowSettings : SupabaseTableSettings
{
    /// <summary>The columns' values.</summary>
    [Display(Name = "Values", Description = "Each column's name and value, from text or {{ }}. An empty one is null; a column left out gets its default."), Picks(SettingPicks.Pairs)]
    public List<NamedValue> Values { get; set; } = [];

    /// <summary>A list of rows on the item, instead of one row.</summary>
    [Display(Name = "Rows", Description = "To add many rows: the item's value with the list of them, each with its values by column. Values isn't used then."), Picks(SettingPicks.Template)]
    public string? Rows { get; set; }

    /// <summary>The columns that say a row is there already.</summary>
    [Required, Display(Name = "Match by", Description = "The columns that say a row is there already: its key, or others with a unique constraint."), Picks(SettingPicks.Names)]
    public List<string> Match { get; set; } = [];

    /// <summary>The value it goes into.</summary>
    [Display(Name = "Into", Description = "The value the list of rows goes into, as they are after.")]
    public string Into { get; set; } = "saved";
}

/// <summary>Adds rows to a table, or changes those that are there.</summary>
[NodeType("Supabase: Create or update row", Key = "supabase.upsert-row", Category = "Supabase",
    Description = "Adds a row, or a list of them, to a table, changing the ones that are there already.")]
public sealed class UpsertSupabaseRowNode(IConnectorCredentials credentials, IServiceProvider services, NodeRunOptions? options = null)
    : SupabaseNode<UpsertSupabaseRowSettings>(credentials, services, options)
{
    /// <inheritdoc/>
    protected override async Task<NodeResult> RunSupabaseAsync(NodeContext context)
    {
        var table = Named(context, Settings.Table, "table");
        var match = Settings.Match.Select(m => Render(context, m)).Where(m => m.Length > 0).ToList();
        if (match.Count == 0)
            return Failure("Name the column to match rows by.");
        var rows = Rows(context, Settings.Rows, Settings.Values);
        if (rows.Count == 0)
            return Success("There were no rows to save.");
        if (DryRun)
            return Success($"{Count(rows.Count)} would be added to {table}, or changed (an Execute step changes nothing).");
        using var client = Client();
        var saved = await client.InsertAsync(table, Schema, rows, string.Join(',', match), context.Cancellation);
        context.State.Set(Settings.Into, saved);
        return Success($"Saved {Count(rows.Count)} in {table}.");
    }
}

/// <summary>The Get row node's settings.</summary>
public sealed class GetSupabaseRowSettings : SupabaseFilterSettings
{
    /// <summary>Whether finding none is a failure.</summary>
    [Display(Name = "Fail when there's none", Description = "Turned off, the value is empty when no row matches.")]
    public bool Required { get; set; }

    /// <summary>The value it goes into.</summary>
    [Display(Name = "Into", Description = "The value the row goes into.")]
    public string Into { get; set; } = "row";
}

/// <summary>Reads the first row that matches onto the item.</summary>
[NodeType("Supabase: Get row", Key = "supabase.get-row", Category = "Supabase",
    Description = "Reads one row of a table onto the item: the first that matches.")]
public sealed class GetSupabaseRowNode(IConnectorCredentials credentials, IServiceProvider services, NodeRunOptions? options = null)
    : SupabaseNode<GetSupabaseRowSettings>(credentials, services, options)
{
    /// <inheritdoc/>
    protected override async Task<NodeResult> RunSupabaseAsync(NodeContext context)
    {
        var table = Named(context, Settings.Table, "table");
        var filter = FilterOf(context, Settings, changes: false);
        if (filter.IsEmpty)
            return Failure("Say which row, by a column's value.");
        using var client = Client();
        var rows = await client.ReadAsync(table, Schema, filter, null, null, 1, context.Cancellation);
        context.State.Set(Settings.Into, rows.FirstOrDefault()?.DeepClone());
        return rows.Count > 0 ? Success($"Read a row of {table}.")
            : Settings.Required ? Failure($"No row of {table} matches.") : Success($"No row of {table} matches.");
    }
}

/// <summary>The Get rows node's settings.</summary>
public sealed class GetSupabaseRowsSettings : SupabaseFilterSettings
{
    /// <summary>The columns to read.</summary>
    [Display(Name = "Columns", Description = "Separated by commas: id,name,customers(name) reads a related table's too. Empty for all.")]
    public string? Columns { get; set; }

    /// <summary>How to sort them.</summary>
    [Display(Name = "Order by", Description = "A column, then .desc for largest first: created_at.desc,id.")]
    public string? Order { get; set; }

    /// <summary>The most rows to get.</summary>
    [Range(1, 100_000), Display(Name = "At most")]
    public int Limit { get; set; } = 1000;

    /// <summary>The value it goes into.</summary>
    [Display(Name = "Into", Description = "The value the list of rows goes into.")]
    public string Into { get; set; } = "rows";
}

/// <summary>Reads rows of a table into a list on the item.</summary>
[NodeType("Supabase: Get rows", Key = "supabase.get-rows", Category = "Supabase",
    Description = "Reads the rows of a table, or those that match, into a list on the item.")]
public sealed class GetSupabaseRowsNode(IConnectorCredentials credentials, IServiceProvider services, NodeRunOptions? options = null)
    : SupabaseNode<GetSupabaseRowsSettings>(credentials, services, options)
{
    /// <inheritdoc/>
    protected override async Task<NodeResult> RunSupabaseAsync(NodeContext context)
    {
        var table = Named(context, Settings.Table, "table");
        using var client = Client();
        var rows = await client.ReadAsync(table, Schema, FilterOf(context, Settings, changes: false), Settings.Columns, Settings.Order,
            Math.Clamp(Settings.Limit, 1, 100_000), context.Cancellation);
        context.State.Set(Settings.Into, rows);
        return Success($"{Count(rows.Count)} from {table}.");
    }
}

/// <summary>The Update rows node's settings.</summary>
public sealed class UpdateSupabaseRowsSettings : SupabaseFilterSettings
{
    /// <summary>The columns' new values.</summary>
    [Display(Name = "Values", Description = "Each column to change and its new value, from text or {{ }}. An empty one is null."), Picks(SettingPicks.Pairs)]
    public List<NamedValue> Values { get; set; } = [];

    /// <summary>The value it goes into.</summary>
    [Display(Name = "Into", Description = "The value the list of changed rows goes into, as they are after.")]
    public string Into { get; set; } = "updated";
}

/// <summary>Changes the rows that match.</summary>
[NodeType("Supabase: Update rows", Key = "supabase.update-rows", Category = "Supabase",
    Description = "Changes the rows of a table that match. Columns not given stay as they are.")]
public sealed class UpdateSupabaseRowsNode(IConnectorCredentials credentials, IServiceProvider services, NodeRunOptions? options = null)
    : SupabaseNode<UpdateSupabaseRowsSettings>(credentials, services, options)
{
    /// <inheritdoc/>
    protected override async Task<NodeResult> RunSupabaseAsync(NodeContext context)
    {
        var table = Named(context, Settings.Table, "table");
        var filter = FilterOf(context, Settings, changes: true);
        var values = Values(context, Settings.Values);
        if (values.Count == 0)
            return Failure("Name a column to change.");
        using var client = Client();
        if (DryRun)
            return Success($"{Found(await client.ReadAsync(table, Schema, filter, null, null, SupabaseClient.PageSize, context.Cancellation))} would be changed in {table} (an Execute step changes nothing).");
        var changed = await client.UpdateAsync(table, Schema, filter, values, context.Cancellation);
        context.State.Set(Settings.Into, changed);
        return Success($"Changed {Count(changed.Count)} in {table}.");
    }
}

/// <summary>The Delete rows node's settings.</summary>
public sealed class DeleteSupabaseRowsSettings : SupabaseFilterSettings
{
    /// <summary>The value it goes into.</summary>
    [Display(Name = "Into", Description = "The value the list of deleted rows goes into, as they were.")]
    public string Into { get; set; } = "deleted";
}

/// <summary>Deletes the rows that match.</summary>
[NodeType("Supabase: Delete rows", Key = "supabase.delete-rows", Category = "Supabase",
    Description = "Deletes the rows of a table that match.")]
public sealed class DeleteSupabaseRowsNode(IConnectorCredentials credentials, IServiceProvider services, NodeRunOptions? options = null)
    : SupabaseNode<DeleteSupabaseRowsSettings>(credentials, services, options)
{
    /// <inheritdoc/>
    protected override async Task<NodeResult> RunSupabaseAsync(NodeContext context)
    {
        var table = Named(context, Settings.Table, "table");
        var filter = FilterOf(context, Settings, changes: true);
        using var client = Client();
        if (DryRun)
            return Success($"{Found(await client.ReadAsync(table, Schema, filter, null, null, SupabaseClient.PageSize, context.Cancellation))} would be deleted from {table} (an Execute step deletes nothing).");
        var deleted = await client.DeleteAsync(table, Schema, filter, context.Cancellation);
        context.State.Set(Settings.Into, deleted);
        return Success($"Deleted {Count(deleted.Count)} from {table}.");
    }
}

/// <summary>The Call function node's settings.</summary>
public sealed class CallSupabaseFunctionSettings : SupabaseNodeSettings
{
    /// <summary>The function.</summary>
    [Required, Display(Name = "Function", Description = "A database function (not an Edge Function)."), Picks(SettingPicks.Option, Source = SupabaseConnector.Functions)]
    public string Function { get; set; } = "";

    /// <summary>Its arguments.</summary>
    [Display(Name = "Arguments", Description = "Each argument's name and value, from text or {{ }}."), Picks(SettingPicks.Pairs)]
    public List<NamedValue> Arguments { get; set; } = [];

    /// <summary>The value it goes into.</summary>
    [Display(Name = "Into", Description = "The value what the function returns goes into.")]
    public string Into { get; set; } = "result";
}

/// <summary>Calls a database function.</summary>
[NodeType("Supabase: Call function", Key = "supabase.call-function", Category = "Supabase",
    Description = "Calls one of the project's database functions, and puts what it returns on the item.")]
public sealed class CallSupabaseFunctionNode(IConnectorCredentials credentials, IServiceProvider services, NodeRunOptions? options = null)
    : SupabaseNode<CallSupabaseFunctionSettings>(credentials, services, options)
{
    /// <inheritdoc/>
    protected override async Task<NodeResult> RunSupabaseAsync(NodeContext context)
    {
        var function = Named(context, Settings.Function, "function");
        var arguments = Values(context, Settings.Arguments);
        // A function can do anything, so an Execute step doesn't call one.
        if (DryRun)
            return Success($"{function} would be called (an Execute step calls nothing).");
        using var client = Client();
        context.State.Set(Settings.Into, await client.CallAsync(function, Schema, arguments, context.Cancellation));
        return Success($"Called {function}.");
    }
}
