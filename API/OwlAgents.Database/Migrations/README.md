# SQL Server migrations

For a new database, use [`../Schema.sql`](../Schema.sql). It contains the current SQL Server schema and base catalog data. Do not replay older migrations over a fresh installation: some of them describe intermediate schemas that no longer exist. SQL Server migrations in this directory are for upgrading an older installation; apply only the pending scripts in numerical order, with a client that supports `GO` and stops on errors.

Migration `105_Mcp.sql` registers the built-in MCP name. `106_McpProfile.sql` creates the optional SQL profile tables and seeds a single example profile. Adjust its example path before using it. Migrations 103 and 104 also contain illustrative workspace roots, not deployment defaults.

The PostgreSQL profile applies its own migrations from `PostgreSql/` at startup. See the [API guide](../../README.md#postgresql-local-profile) for setup and the disposable database requirements for integration tests.
