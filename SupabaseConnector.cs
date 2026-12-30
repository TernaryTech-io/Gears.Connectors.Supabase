using Gears.Connectors;
using Gears.Connectors.Supabase;

[assembly: GearsConnector("Supabase", Key = SupabaseConnector.Key, Icon = "brand-supabase",
    Description = "A Supabase project's tables as an External Data Source, and nodes for its rows and functions.",
    DocsUrl = "https://supabase.com/docs/guides/api")]

namespace Gears.Connectors.Supabase;

/// <summary>The Supabase connector's names.</summary>
public static class SupabaseConnector
{
    /// <summary>The connector's key.</summary>
    public const string Key = "supabase";

    /// <summary>The External Data Source kind's key.</summary>
    public const string DatabaseKind = "Supabase";

    /// <summary>The table picker's key.</summary>
    public const string Tables = "supabase.tables";

    /// <summary>The database function picker's key.</summary>
    public const string Functions = "supabase.functions";
}
