using System.ComponentModel.DataAnnotations;
using System.Net.Http.Headers;

namespace Gears.Connectors.Supabase;

/// <summary>
/// A Supabase project: an API key, which nodes use, and the database's password, which an External
/// Data Source uses. Either can be left out when only the other is needed.
/// </summary>
[CredentialShape(Shape, "Supabase project", Kind = CredentialKind.Custom,
    Description = "A Supabase project's address, with a secret API key for nodes, its database password for a data source, or both.")]
public sealed class SupabaseCredentials
{
    /// <summary>The shape's key.</summary>
    public const string Shape = "supabase-project";

    /// <summary>The project's address.</summary>
    [Required, Display(Name = "Project URL", Description = "https://abcdefghijklmnop.supabase.co, from the project's Connect dialog, or the address of a Supabase you host.")]
    public string Url { get; set; } = "";

    /// <summary>A secret API key, or the older service_role one.</summary>
    [Display(Name = "Secret key", Description = "For nodes."),
     CredentialField(Secret = true, Help = "In the Supabase dashboard: Project Settings › API Keys. A secret key (sb_secret_…), or the older service_role key, reads and writes every row, past the tables' row level security. A publishable key works too, for the rows your policies let everyone at. On a Supabase you host: SERVICE_ROLE_KEY in its .env file.")]
    public string Key { get; set; } = "";

    /// <summary>The database's password.</summary>
    [Display(Name = "Database password", Description = "For an External Data Source."),
     CredentialField(Secret = true, Help = "The one given when the project was made. It can be reset in the Supabase dashboard, under Database › Settings. On a Supabase you host: POSTGRES_PASSWORD in its .env file.")]
    public string DatabasePassword { get; set; } = "";

    /// <summary>The project's address, checked, ending in a slash.</summary>
    /// <exception cref="GearsException">It isn't one.</exception>
    public Uri Address()
        => Uri.TryCreate(Url.Trim(), UriKind.Absolute, out var url) && url.Scheme is "https" or "http" ? new Uri(url.GetLeftPart(UriPartial.Authority) + "/")
            : throw new GearsException(GearsError.Validation, string.IsNullOrWhiteSpace(Url) ? "The credential has no project URL." : $"{Url} isn't a project's URL: it looks like https://abcdefghijklmnop.supabase.co, or the address of a Supabase you host.");
}

/// <summary>
/// Signs requests with a project's API key. The newer keys go in the <c>apikey</c> header alone: only
/// the older ones, which are JWTs, are bearer tokens too.
/// </summary>
public sealed class SupabaseAuthentication : ICredentialAuthentication<SupabaseCredentials>
{
    /// <inheritdoc/>
    /// <exception cref="GearsException">The credential has no key.</exception>
    public ValueTask ApplyAsync(HttpRequestMessage request, SupabaseCredentials credentials, CancellationToken token)
    {
        var key = credentials.Key.Trim();
        if (key.Length == 0)
            throw new GearsException(GearsError.Validation, "The Supabase credential has no secret key: add one from the project's API Keys.");
        request.Headers.TryAddWithoutValidation("apikey", key);
        if (key.StartsWith("eyJ", StringComparison.Ordinal))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return ValueTask.CompletedTask;
    }
}

/// <summary>Tests a project's key by listing its tables.</summary>
public sealed class SupabaseCredentialTest : ICredentialTest<SupabaseCredentials>
{
    /// <inheritdoc/>
    public async Task<CredentialTestResult> TestAsync(SupabaseCredentials credentials, IServiceProvider services, CancellationToken token)
    {
        try
        {
            credentials.Address();
            var password = string.IsNullOrWhiteSpace(credentials.DatabasePassword) ? ""
                : " The database password is checked when a data source connects with it.";
            if (string.IsNullOrWhiteSpace(credentials.Key))
                return password.Length == 0 ? CredentialTestResult.Failure("Give a secret key, the database password, or both.")
                    : CredentialTestResult.Success("There's no key to test." + password);
            using var client = SupabaseClient.For(credentials, services);
            try
            {
                var api = await client.DescribeAsync(null, token);
                return CredentialTestResult.Success($"The key works: it sees {api.Tables.Count} table{(api.Tables.Count == 1 ? "" : "s")} and view{(api.Tables.Count == 1 ? "" : "s")}.{password}");
            }
            catch (SupabaseException e) when (e.Status is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
            {
                // Only a secret key lists the tables: a publishable one is tried on what any key may ask.
                await client.CheckKeyAsync(token);
                return CredentialTestResult.Success($"The key works, but it isn't a secret one: it can't list the tables, and it reaches only the rows your policies let everyone at.{password}");
            }
        }
        catch (Exception e) when (e is SupabaseException or GearsException or HttpRequestException or TimeoutException)
        {
            return CredentialTestResult.Failure(e.Message);
        }
    }
}
