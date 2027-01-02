using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace SLSKDONET.Services;

/// <summary>
/// A new install's database, created in one go from NewDatabase.sql (#806). That script is generated: it is exactly the
/// layout the migrations, patches and reconciler build together, so new and upgraded databases are the same.
/// It is not taken from the EF model, which has foreign keys real databases lack (a playlist track would need its
/// analysis first) and misses defaults and indexes the patches add.
/// </summary>
public partial class SchemaMigratorService
{
    internal const string NewDatabaseScriptName = "NewDatabase.sql";

    /// <summary>False builds a new database step by step, as before; that is how the script is generated.</summary>
    internal bool CreatesNewDatabasesInOneGo { get; init; } = true;

    /// <summary>
    /// Fills an empty database; one that holds any table is left alone. All or nothing: after a failure the database is
    /// still empty and the migrations and patches build it.
    /// </summary>
    internal static async Task<bool> CreateIfEmptyAsync(string connectionString, string script, ILogger logger)
    {
        try
        {
            await using var connection = new SqliteConnection(connectionString);
            await connection.OpenAsync().ConfigureAwait(false);
            await using var transaction = connection.BeginTransaction();
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;

            command.CommandText = "SELECT COUNT(*) FROM sqlite_master;";
            if (Convert.ToInt64(await command.ExecuteScalarAsync().ConfigureAwait(false)) > 0) return false;

            command.CommandText = script;
            await command.ExecuteNonQueryAsync().ConfigureAwait(false);
            await transaction.CommitAsync().ConfigureAwait(false);
            logger.LogInformation("Database Init: new database created in one go");
            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Database Init: the new database could not be created in one go; building it step by step");
            return false;
        }
    }

    internal static string ReadNewDatabaseScript()
    {
        using var stream = typeof(SchemaMigratorService).Assembly.GetManifestResourceStream(NewDatabaseScriptName)
            ?? throw new InvalidOperationException($"{NewDatabaseScriptName} is not in the program");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>The script that recreates this database's layout and its record of migrations, without any other rows.</summary>
    internal static string WriteNewDatabaseScript(SqliteConnection connection)
    {
        var debugOnly = GetDefaultIndexRecommendations().Select(r => r.CreateIndexSql.Split(' ')[5]).ToHashSet();
        var objects = Read(connection, """
            SELECT type, name, sql FROM sqlite_master
            WHERE sql IS NOT NULL AND name NOT LIKE 'sqlite_%' AND name <> '__EFMigrationsLock'
            ORDER BY CASE type WHEN 'table' THEN 0 WHEN 'index' THEN 1 ELSE 2 END, name;
            """);
        // SQLite creates the tables behind a full-text index by itself.
        var fullText = objects.Where(o => o[2].StartsWith("CREATE VIRTUAL TABLE", StringComparison.OrdinalIgnoreCase)).Select(o => o[1] + "_").ToList();

        var script = new StringBuilder("-- Generated; don't edit. NewDatabaseTests says how to renew it after a schema change.\n");
        foreach (var o in objects.Where(o => !debugOnly.Contains(o[1]) && !fullText.Any(prefix => o[1].StartsWith(prefix, StringComparison.Ordinal))))
            script.Append(string.Join('\n', o[2].ReplaceLineEndings("\n").Split('\n').Select(line => line.TrimEnd()))).Append(";\n");
        // The version is only informative; a fixed one keeps the script the same when EF is updated.
        foreach (var m in Read(connection, "SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId;"))
            script.Append($"INSERT INTO \"__EFMigrationsHistory\" VALUES ('{m[0]}', '10.0.0');\n");
        return script.ToString();
    }

    private static List<string[]> Read(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var rows = new List<string[]>();
        while (reader.Read())
            rows.Add(Enumerable.Range(0, reader.FieldCount).Select(reader.GetString).ToArray());
        return rows;
    }
}
