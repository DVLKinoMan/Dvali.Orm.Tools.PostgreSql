using System.Data;
using System.Diagnostics;
using System.Reflection;
using DvlSql;
using DvlSql.Domain;
using DvlSql.Extensions;
using DvlSql.PostgreSql;
using Npgsql;

internal static class MigrationRunner
{
    public static async Task RunAsync(string projectDirectory, string connectionString)
    {
        var assembly = await BuildProjectAssemblyAsync(projectDirectory);
        var migrations = GetMigrations(assembly);
        var dvlSql = new DvlPostgreSql(new DvlSqlOptions(connectionString));
        var historyTable = GetHistoryTableName();

        await EnsureHistoryTableAsync(dvlSql, historyTable);
        var histories = await dvlSql.From(historyTable)
            .Select(QuoteIdentifier(nameof(MigrationHistory.Name)), QuoteIdentifier(nameof(MigrationHistory.Status)))
            .ToListAsync(reader => new MigrationHistory
            {
                Name = reader[nameof(MigrationHistory.Name)]?.ToString()
                       ?? throw new InvalidOperationException("Migration history contains a null migration name."),
                Status = (MigrationHistoryStatus)Convert.ToInt32(reader[nameof(MigrationHistory.Status)])
            });
        var historyByName = histories
            .Select(history => history ?? throw new InvalidOperationException("Migration history query returned a null row."))
            .ToDictionary(history => history.Name, StringComparer.Ordinal);

        var appliedCount = 0;
        foreach (var migration in migrations)
        {
            if (historyByName.TryGetValue(migration.Id, out var history) && history.Status == MigrationHistoryStatus.Applied)
            {
                Console.WriteLine($"Skipping already-applied migration '{migration.Id}'.");
                continue;
            }

            if (history is null)
            {
                await InsertHistoryAsync(connectionString, historyTable, migration.Id, MigrationHistoryStatus.Pending);
                historyByName.Add(migration.Id, new MigrationHistory { Name = migration.Id, Status = MigrationHistoryStatus.Pending });
            }
            else
            {
                await UpdateHistoryStatusAsync(connectionString, historyTable, migration.Id, MigrationHistoryStatus.Pending);
                history.Status = MigrationHistoryStatus.Pending;
            }

            Console.WriteLine($"Applying migration '{migration.Id}'...");
            await migration.Apply(dvlSql, CancellationToken.None);
            await UpdateHistoryStatusAsync(connectionString, historyTable, migration.Id, MigrationHistoryStatus.Applied);
            appliedCount++;
        }

        if (migrations.Count == 0 || appliedCount == 0)
            Console.WriteLine(migrations.Count == 0 ? "No migrations were found in the project." : "No pending migrations.");
        else
            Console.WriteLine($"Applied {appliedCount} migration(s).");
    }

    private static async Task EnsureHistoryTableAsync(IDvlSql dvlSql, string tableName)
    {
        var entityName = GetHistoryEntityName();
        if ((await dvlSql.GetAllTablesAsync()).Any(table =>
                string.Equals(table.Name, entityName, StringComparison.OrdinalIgnoreCase)))
            return;

        await dvlSql.CreateTable(nameof(MigrationHistory), tableName)
            .WithColumn(nameof(MigrationHistory.Name), QuoteIdentifier(nameof(MigrationHistory.Name)))
            .AsType(SqlDbType.NVarChar, -1)
            .AsNotNull()
            .AsPrimaryKey("PK_MigrationHistories")
            .WithColumn(nameof(MigrationHistory.Status), QuoteIdentifier(nameof(MigrationHistory.Status)))
            .AsType(SqlDbType.Int)
            .AsNotNull()
            .ExecuteAsync();
    }

    public static bool IsHistoryEntity(string name) =>
        string.Equals(name, nameof(MigrationHistory), StringComparison.OrdinalIgnoreCase);

    public static bool IsHistoryTable(string name) =>
        string.Equals(name, GetHistoryEntityName(), StringComparison.OrdinalIgnoreCase) || IsHistoryEntity(name);

    private static string GetHistoryEntityName() =>
        typeof(MigrationHistory).GetCustomAttribute<NameAttribute>()?.Name
        ?? throw new InvalidOperationException("MigrationHistory must have a DvlSql NameAttribute.");

    private static string GetHistoryTableName() => QuoteIdentifier(GetHistoryEntityName());

    private static string QuoteIdentifier(string value) => $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    private static async Task InsertHistoryAsync(
        string connectionString, string tableName, string migrationName, MigrationHistoryStatus status)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            $"INSERT INTO {tableName} ({QuoteIdentifier(nameof(MigrationHistory.Name))}, {QuoteIdentifier(nameof(MigrationHistory.Status))}) VALUES (@name, @status)", connection);
        command.Parameters.AddWithValue("name", migrationName);
        command.Parameters.AddWithValue("status", (int)status);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task UpdateHistoryStatusAsync(
        string connectionString, string tableName, string migrationName, MigrationHistoryStatus status)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            $"UPDATE {tableName} SET {QuoteIdentifier(nameof(MigrationHistory.Status))} = @status WHERE {QuoteIdentifier(nameof(MigrationHistory.Name))} = @name", connection);
        command.Parameters.AddWithValue("name", migrationName);
        command.Parameters.AddWithValue("status", (int)status);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<Assembly> BuildProjectAssemblyAsync(string projectDirectory)
    {
        var projectFiles = Directory.GetFiles(projectDirectory, "*.csproj", SearchOption.TopDirectoryOnly);
        if (projectFiles.Length != 1)
            throw new InvalidOperationException($"Expected one project file in '{projectDirectory}', found {projectFiles.Length}. Specify the target project directory with --project.");

        var projectFile = projectFiles[0];
        using var build = new Process
        {
            StartInfo = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = projectDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            }
        };
        build.StartInfo.ArgumentList.Add("build");
        build.StartInfo.ArgumentList.Add(projectFile);
        build.StartInfo.ArgumentList.Add("--nologo");
        build.Start();

        var standardOutput = build.StandardOutput.ReadToEndAsync();
        var standardError = build.StandardError.ReadToEndAsync();
        await build.WaitForExitAsync();
        if (build.ExitCode != 0)
            throw new InvalidOperationException($"Building project '{projectFile}' failed.{Environment.NewLine}{await standardOutput}{Environment.NewLine}{await standardError}");

        var assemblyName = Path.GetFileNameWithoutExtension(projectFile);
        var assemblyPath = Directory.GetFiles(Path.Combine(projectDirectory, "bin"), $"{assemblyName}.dll", SearchOption.AllDirectories)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault() ?? throw new FileNotFoundException($"Built assembly '{assemblyName}.dll' was not found.");
        return Assembly.LoadFrom(assemblyPath);
    }

    private static List<(string Id, Func<IDvlSql, CancellationToken, Task> Apply)> GetMigrations(Assembly assembly)
    {
        var migrationTypes = assembly.GetTypes()
            .Where(type => type.Name.StartsWith("Migration_", StringComparison.Ordinal))
            .OrderBy(type => type.Name, StringComparer.Ordinal)
            .ToArray();
        var migrations = new List<(string Id, Func<IDvlSql, CancellationToken, Task> Apply)>(migrationTypes.Length);

        foreach (var type in migrationTypes)
        {
            var method = type.GetMethod(
                "ApplyAsync",
                BindingFlags.Public | BindingFlags.Static,
                binder: null,
                types: new[] { typeof(IDvlSql), typeof(CancellationToken) },
                modifiers: null)
                ?? throw new InvalidOperationException($"Migration '{type.FullName}' must have a public static ApplyAsync(IDvlSql, CancellationToken) method.");
            var apply = (Func<IDvlSql, CancellationToken, Task>)method.CreateDelegate(typeof(Func<IDvlSql, CancellationToken, Task>));
            migrations.Add((type.FullName ?? type.Name, apply));
        }

        return migrations;
    }
}
