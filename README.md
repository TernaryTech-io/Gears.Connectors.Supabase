# Gears.Connectors.Supabase

Use a Supabase project's tables as an External Data Source in Gears, and its rows and functions in pipelines and workflows.

This is the Supabase connector for Gears, a self-hosted low-code builder for data-driven applications.
Install it from **Administration › Settings › Connectors** in Gears.

> Early and actively evolving, so it may change. It targets `net10.0`.

## What it adds

- **External Data Source:** a project's tables and views. Pick the ones you want, read-only or not.
- **Pickers:** choose tables and database functions from a list.

## Credentials

Add one to the project's Vault:

| Credential | Description |
| --- | --- |
| **Supabase project** | The project's URL, with a secret API key for the nodes, its database password for the data source, or both. |

A secret key (`sb_secret_…`), or the older `service_role` key, reads and writes every row, past the tables' row level security.
A publishable key works in the nodes too, for the rows your policies let everyone at, but it can't fill the pickers.

## Supabase as a data source

The data source connects to the project's Postgres database, so queries, joins and transactions work as they do on any Postgres.
It doesn't use the REST API, and row level security doesn't apply to the `postgres` user.

Give the **Session pooler host** from the project's Connect dialog (`aws-0-eu-west-1.pooler.supabase.com`), or paste its whole
connection string. Without it, Gears connects to the database directly, which needs IPv6 or Supabase's IPv4 add-on.

For a Supabase you host yourself, add its database as an external PostgreSQL database instead. The nodes work with either.

## Pipeline nodes

| Node | Description |
| --- | --- |
| **Supabase: Get row** | Reads the first row that matches. |
| **Supabase: Get rows** | Reads the rows that match, sorted, with related tables' if you like. |
| **Supabase: Create row** | Adds a row, or a list of them. |
| **Supabase: Create or update row** | Adds rows, or changes the ones that are there already. |
| **Supabase: Update rows** | Changes the rows that match. |
| **Supabase: Delete rows** | Deletes the rows that match. |
| **Supabase: Call function** | Calls a database function. |

Update and Delete need something to match rows by: they don't run on a whole table.

## Building from source

```bash
dotnet build
dotnet test --project tests/Gears.Connectors.Supabase.Tests
```

The tests use a fake project.

It's built on [Gears.Core](https://github.com/TernaryTech-io/Gears.Core), at the version `GearsCoreVersion` sets in
`Directory.Packages.props`. It calls Supabase's REST API directly, with no Supabase SDK.

## License

[Mozilla Public License 2.0](https://github.com/TernaryTech-io/Gears.Connectors.Supabase/blob/main/LICENSE). Dependencies keep their own licenses.
