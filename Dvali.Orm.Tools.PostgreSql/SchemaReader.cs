using System.Data;
using DvlSql.Expressions;
using Npgsql;

namespace Dvali.Orm.Tools.PostgreSql;

/// <summary>
/// Reads the tables of a single schema. The provider's GetAllTablesAsync() reads every schema and
/// fails when two schemas contain a table with the same name, so filtering its result is not enough.
/// </summary>
internal static class SchemaReader
{
    private const string ColumnsQuery = """
        SELECT t.table_name, c.column_name, c.data_type, c.character_maximum_length, c.is_nullable, c.column_default
        FROM information_schema.tables t
        JOIN information_schema.columns c ON c.table_schema = t.table_schema AND c.table_name = t.table_name
        WHERE t.table_type = 'BASE TABLE' AND t.table_schema = @schema
        ORDER BY t.table_name, c.ordinal_position
        """;

    private const string PrimaryKeysQuery = """
        SELECT t.relname, a.attname, con.conname
        FROM pg_constraint con
        JOIN pg_class t ON t.oid = con.conrelid
        JOIN pg_namespace n ON n.oid = t.relnamespace
        JOIN pg_attribute a ON a.attrelid = t.oid AND a.attnum = ANY (con.conkey)
        WHERE con.contype = 'p' AND n.nspname = @schema
        """;

    // Only references within the schema: tables of other schemas are not generated.
    private const string ForeignKeysQuery = """
        SELECT t.relname, a.attname, con.conname, rt.relname, ra.attname
        FROM pg_constraint con
        CROSS JOIN LATERAL unnest(con.conkey, con.confkey) AS k(attnum, refattnum)
        JOIN pg_class t ON t.oid = con.conrelid
        JOIN pg_namespace n ON n.oid = t.relnamespace
        JOIN pg_attribute a ON a.attrelid = t.oid AND a.attnum = k.attnum
        JOIN pg_class rt ON rt.oid = con.confrelid AND rt.relnamespace = t.relnamespace
        JOIN pg_attribute ra ON ra.attrelid = rt.oid AND ra.attnum = k.refattnum
        WHERE con.contype = 'f' AND n.nspname = @schema
        ORDER BY con.conname
        """;

    public static async Task<List<DvlSqlCreateTableExpression>> GetTablesAsync(string connectionString, string schemaName)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();

        var tables = new List<DvlSqlCreateTableExpression>();
        var columns = new Dictionary<(string Table, string Column), DvlSqlCreateColumnExpression>();
        await ReadAsync(connection, ColumnsQuery, schemaName, reader =>
        {
            var tableName = reader.GetString(0);
            var columnName = reader.GetString(1);
            if (tables.Count == 0 || tables[^1].Name != tableName)
                tables.Add(new DvlSqlCreateTableExpression(tableName) { SchemaName = schemaName });

            var column = new DvlSqlCreateColumnExpression(columnName)
            {
                Type = GetSqlDbType(reader.GetString(2)),
                Size = reader.IsDBNull(3) ? null : reader.GetInt32(3),
                IsNull = reader.GetString(4) == "YES",
                DefaultExpression = reader.IsDBNull(5) ? null : new("___", reader.GetString(5), columnName)
            };
            tables[^1].ColumnExpressions.Add(column);
            columns.Add((tableName, columnName), column);
        });

        await ReadAsync(connection, PrimaryKeysQuery, schemaName, reader =>
        {
            if (columns.TryGetValue((reader.GetString(0), reader.GetString(1)), out var column))
                column.PrimaryKeyExpression = new(reader.GetString(2), column.Name);
        });

        await ReadAsync(connection, ForeignKeysQuery, schemaName, reader =>
        {
            if (columns.TryGetValue((reader.GetString(0), reader.GetString(1)), out var column))
                column.ForeignKeyExpression ??= new(reader.GetString(2), column.Name, reader.GetString(3), reader.GetString(4));
        });

        return tables;
    }

    private static async Task ReadAsync(NpgsqlConnection connection, string query, string schemaName, Action<IDataRecord> readRow)
    {
        await using var command = new NpgsqlCommand(query, connection);
        command.Parameters.AddWithValue("schema", schemaName);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            readRow(reader);
    }

    private static SqlDbType GetSqlDbType(string dataType) =>
        dataType.Trim().ToLowerInvariant() switch
        {
            // Numeric types
            "smallint" => SqlDbType.SmallInt,
            "integer" => SqlDbType.Int,
            "bigint" => SqlDbType.BigInt,
            "decimal" => SqlDbType.Decimal,
            "numeric" => SqlDbType.Decimal,
            "real" => SqlDbType.Real,
            "double precision" => SqlDbType.Float,
            "smallserial" => SqlDbType.SmallInt,
            "serial" => SqlDbType.Int,
            "bigserial" => SqlDbType.BigInt,
            "money" => SqlDbType.Money,

            // Character types
            "character varying" => SqlDbType.NVarChar,
            "varchar" => SqlDbType.NVarChar,
            "character" => SqlDbType.NChar,
            "char" => SqlDbType.NChar,
            "text" => SqlDbType.NVarChar, // map to NVarChar(MAX) at column-build time
            "citext" => SqlDbType.NVarChar,

            // Boolean
            "boolean" => SqlDbType.Bit,

            // Date/time types
            "date" => SqlDbType.Date,
            "time without time zone" => SqlDbType.Time,
            "time with time zone" => SqlDbType.Time,
            "timestamp without time zone" => SqlDbType.DateTime2,
            "timestamp with time zone" => SqlDbType.DateTimeOffset,
            "interval" => SqlDbType.NVarChar, // no direct SQL Server equivalent

            // Binary
            "bytea" => SqlDbType.VarBinary,

            // UUID
            "uuid" => SqlDbType.UniqueIdentifier,

            // JSON types
            "json" => SqlDbType.NVarChar,
            "jsonb" => SqlDbType.NVarChar,

            // XML
            "xml" => SqlDbType.Xml,

            // Network address types (no native SQL Server equivalent)
            "inet" => SqlDbType.NVarChar,
            "cidr" => SqlDbType.NVarChar,
            "macaddr" => SqlDbType.NVarChar,

            // Arrays and other Postgres-specific types (no direct equivalent)
            "array" => SqlDbType.NVarChar,
            "hstore" => SqlDbType.NVarChar,
            "point" => SqlDbType.NVarChar,
            "geometry" => SqlDbType.NVarChar,

            // Fallback for anything unmapped
            _ => SqlDbType.NVarChar
        };
}
