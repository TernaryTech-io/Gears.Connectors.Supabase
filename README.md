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
| **Supabase project** | The project's URL, on supabase.co or a Supabase you host, with a secret API key for the nodes, its database password for the data source, or both. |

A secret key (`sb_secret_…`), or the older `service_role` key, reads and writes every row, past the tables' row level security.
A publishable key works in the nodes too, for the rows your policies let everyone at, but it can't fill the pickers.

## Supabase as a data source

The data source connects to the project's Postgres database, so queries, joins and transactions work as they do on any Postgres.
It doesn't use the REST API, and row level security doesn't apply to the `postgres` user.

### On supabase.co

For **Database host**, give the Session pooler's host from the project's Connect dialog (`aws-0-eu-west-1.pooler.supabase.com`),
or paste its whole connection string. Without it, Gears connects to the database directly, which needs IPv6 or Supabase's IPv4 add-on.

### On a Supabase you host

| Setting | What to give |
| --- | --- |
| **Database host** | The server the database answers on, with its port if that isn't 5432: `10.0.0.5:5433`. Empty uses the Project URL's host. A proxy or tunnel in front of the Project URL usually passes on only web traffic, so give the server's own address then. |
| **User** | `postgres.` and the `POOLER_TENANT_ID` in Supabase's `.env` file (`postgres.your-tenant-id`) for the pooler its Docker setup comes with. `postgres` alone if you connect to the database itself. |
| **Require encryption** | On, if you've set up SSL for the database. Off, the connection is encrypted only if the server offers it, so keep it to a network you trust. |

The credential's database password is `POSTGRES_PASSWORD` in the same `.env` file. Use the pooler's session port (5432), not its
transaction port (6543), and make sure Gears' server can reach it.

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
