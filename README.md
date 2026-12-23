# Dvali.Orm.Tools.PostgreSql

A .NET 8 global tool for DvlSql PostgreSQL database-first scaffolding and code-first migrations.

## Build and install

Building requires sibling checkouts named `DvlSql2` and `DvlSql.Orm2`.

```powershell
dotnet restore .\Dvali.Orm.Tools.PostgreSql\Dvali.Orm.Tools.PostgreSql.csproj
dotnet pack .\Dvali.Orm.Tools.PostgreSql\Dvali.Orm.Tools.PostgreSql.csproj -c Release
dotnet tool install --global bestorm --version 4.0.1 --add-source .\Dvali.Orm.Tools.PostgreSql\nupkg
```

If already installed, use `dotnet tool update` instead. The command is `dvali-pg`, so it can coexist with the SQL Server tool's `dvali` command.

## Database-first

```powershell
dvali-pg database-first --project . --connection "Host=localhost;Database=AppDb;Username=postgres;Password=..."
```

Generated entities default to the project's `Entities` folder and the evaluated project root namespace followed by `.Entities`. A custom output directory uses its final directory name as the namespace suffix; `--namespace` overrides the namespace. Use `--ignore-schema` and `--ignore-table` to exclude schemas or tables.

## Migrations

```powershell
dvali-pg code-first add-migration InitialCreate --project .
dvali-pg run migrations --project . --startup-project ..\MyApi --connection-name DefaultConnection
```

New model snapshots automatically pluralize table names, including entity `[Name]` attributes: `Person` becomes `Persons` and `[Name("PhoneNumber")]` becomes `PhoneNumbers`. PostgreSQL folds unquoted identifiers to lowercase, so the physical tables are normally `persons` and `phonenumbers`. Property-level `[Name]` attributes retain their column mapping. Existing legacy snapshots keep their original naming and are not automatically renamed. Generating a migration does not inspect the database; review migrations before applying them.

If the model has not changed, no migration is generated. To remove an entity property and generate a matching column-drop migration, first ensure there are no other pending changes:

```powershell
dvali-pg code-first delete-column-migration --entityname Person --propertyname Name --project .
```

Migration execution requires a PostgreSQL connection. Use `--connection`, or configure `ConnectionStrings` in the startup project and use `--connection-name` when needed. Never apply an initial migration to a database that already contains its tables without planning a baseline.
