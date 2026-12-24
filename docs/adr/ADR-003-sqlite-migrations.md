# ADR-003: A Second Set of Migrations for SQLite

## Status
Accepted

## Date
2026-12-24

## Context
SQL Server got its schema from migrations, SQLite from `EnsureCreated`. `EnsureCreated` never changes an existing file, so each new table or column broke the files of people who followed the quickstart, and a wrong migration did not show in any local run ([#40](https://github.com/aaron-seq/NexusHome_IoT/issues/40)).

## Decision
SQLite has its own migrations in the same assembly. EF Core keeps one set per context type, so [SqliteSmartHomeDbContext](../../Infrastructure/Data/SqliteSmartHomeDbContext.cs) derives from `SmartHomeDbContext` and adds nothing to the model. InMemory keeps `EnsureCreated`, because it keeps no data.

Files from before this decision have no history of migrations. [SqliteUpgrade](../../Infrastructure/Data/SqliteUpgrade.cs) compares such a file with the schema after each migration, records the ones that it already has, and leaves a file that matches none of them unchanged.

## Alternatives
- **Drop SQLite**: the quickstart needs a database without a server.
- **One set with conditions on the provider**: `dotnet ef` generates for one provider, so every migration would need its SQLite half written by hand.
- **A project per provider**: the same two sets, with two more projects to build and publish.

## Consequences
- A model change needs two `migrations add` commands. A test fails when either is missing.
- SQLite cannot alter a column, so EF Core copies the whole table, and not in one transaction. Column types on SQLite therefore have no precision: changing one for SQL Server needs no SQLite migration.
