using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SLSKDONET.Data;
using SLSKDONET.Services;
using Xunit;

namespace SLSKDONET.Tests.Architecture;

/// <summary>
/// #806: a new database is created in one go from Services/Data/NewDatabase.sql and must equal an upgraded one.
/// After a schema change (a patch, or a mapped column) renew the script: run <see cref="TheScript_IsWhatTheStepsBuild"/>
/// with the environment variable ORBIT_WRITE_NEW_DATABASE=1, and commit the file.
/// </summary>
[Collection(NonParallelCollection.Name)]
public sealed class NewDatabaseTests
{
    /// <summary>Upgraded databases keep these; no new database needs them.</summary>
    private static readonly string[] LeftOver = ["GenreCueTemplates", "__EFMigrationsLock"];

    [Fact]
    public async Task TheScript_IsWhatTheStepsBuild()
    {
        using var scope = new FreshDatabaseScope();
        await FreshDatabaseSchemaParityTests.CreateDatabaseService(
            new SchemaMigratorService(NullLogger<SchemaMigratorService>.Instance) { CreatesNewDatabasesInOneGo = false }).InitAsync();
        using var connection = scope.OpenConnection();
        var built = SchemaMigratorService.WriteNewDatabaseScript(connection);

        if (Environment.GetEnvironmentVariable("ORBIT_WRITE_NEW_DATABASE") == "1")
        {
            await File.WriteAllTextAsync(ScriptPath(), built);
            return;
        }
        Assert.True(built == SchemaMigratorService.ReadNewDatabaseScript().ReplaceLineEndings("\n"),
            "The schema changed. Run this test with ORBIT_WRITE_NEW_DATABASE=1 to renew Services/Data/NewDatabase.sql, and commit it.");
    }

    [Fact]
    public async Task ANewDatabase_NeedsNoRepair()
    {
        using var scope = new FreshDatabaseScope();
        var log = new Lister();
        await FreshDatabaseSchemaParityTests.CreateDatabaseService(new SchemaMigratorService(log)).InitAsync();

        Assert.Contains(log.Lines, l => l.Text.Contains("created in one go"));
        Assert.Contains(log.Lines, l => l.Text.Contains("nothing to patch"));
        // Debug builds add indexes of their own and say so.
        Assert.Empty(log.Lines.Where(l => l.Level >= LogLevel.Warning && !l.Text.Contains("missing indexes")).Select(l => l.Text));
    }

    [Theory]
    [InlineData("v0.4.0")]
    [InlineData("v0.5.1")]
    [InlineData("v0.5.2")]
    public async Task AnOldDatabase_KeepsItsData_AndEndsUpTheSameAsANewOne(string version)
    {
        List<string> fresh;
        using (var scope = new FreshDatabaseScope())
        {
            await FreshDatabaseSchemaParityTests.CreateDatabaseService().InitAsync();
            using var connection = scope.OpenConnection();
            fresh = Layout(connection);
        }

        using var old = new FreshDatabaseScope();
        await using (var zipped = new GZipStream(File.OpenRead(Path.Combine(AppContext.BaseDirectory, "TestData", "OldDatabases", version + ".sqlite.gz")), CompressionMode.Decompress))
        await using (var file = File.Create(old.DbPath))
            await zipped.CopyToAsync(file);
        Dictionary<string, string> before;
        using (var connection = old.OpenConnection()) before = Values(connection);

        await FreshDatabaseSchemaParityTests.CreateDatabaseService().InitAsync();

        using var upgraded = old.OpenConnection();
        var layout = Layout(upgraded);
        Assert.Equal([], fresh.Except(layout).Select(l => "only in a new database: " + l)
            .Concat(layout.Except(fresh).Select(l => $"only after upgrading {version}: " + l)));

        var after = Values(upgraded);
        // These two tables became one; their rows must be in it.
        string[] merged = ["PlaylistTrackTransitions[", "SetTrackTransitions["];
        var transitions = Query(upgraded, "SELECT quote(Id) FROM Transitions").Select(r => r[0]).ToHashSet();
        Assert.All(before.Where(b => merged.Any(b.Key.StartsWith) && b.Key.EndsWith("].Id")), b => Assert.Contains(b.Value, transitions));

        Assert.Equal([], before.Where(b => !merged.Any(b.Key.StartsWith) && after.GetValueOrDefault(b.Key) != b.Value)
            .Select(b => $"{b.Key}: {b.Value} -> {after.GetValueOrDefault(b.Key) ?? "gone"}"));
    }

    [Fact]
    public async Task ATrackThatIsNotAnalysed_CanBeInAPlaylist()
    {
        using var scope = new FreshDatabaseScope();
        await FreshDatabaseSchemaParityTests.CreateDatabaseService().InitAsync();
        var job = Guid.NewGuid();
        await using (var db = new AppDbContext())
        {
            db.Projects.Add(new() { Id = job, SourceTitle = "list", SourceType = "test" });
            await db.SaveChangesAsync();
            db.PlaylistTracks.Add(new() { Id = Guid.NewGuid(), PlaylistId = job, Artist = "a", Title = "t", Album = "", ResolvedFilePath = "", TrackUniqueHash = "not-analysed" });
            await db.SaveChangesAsync();
        }
        await using (var db = new AppDbContext())
            Assert.Equal(1, await db.PlaylistTracks.CountAsync(t => t.PlaylistId == job));
    }

    [Fact]
    public async Task ABrokenScript_LeavesNothingBehind_AndADatabaseWithATableIsLeftAlone()
    {
        using var scope = new FreshDatabaseScope();
        var text = $"Data Source={scope.DbPath};Pooling=False";
        Assert.False(await SchemaMigratorService.CreateIfEmptyAsync(text, "CREATE TABLE A (B); CREATE TABEL C;", NullLogger.Instance));
        using var connection = scope.OpenConnection();
        Assert.Empty(Layout(connection));

        Assert.True(await SchemaMigratorService.CreateIfEmptyAsync(text, "CREATE TABLE A (B);", NullLogger.Instance));
        Assert.False(await SchemaMigratorService.CreateIfEmptyAsync(text, "CREATE TABLE D (E);", NullLogger.Instance));
        Assert.Equal(["A: columns B() null default none key 0"], Layout(connection));
    }

    private static string ScriptPath([CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "..", "Services", "Data", SchemaMigratorService.NewDatabaseScriptName));

    /// <summary>Every table, column (type, required, default, key), index, link and trigger, one per line.</summary>
    private static List<string> Layout(SqliteConnection connection)
    {
        var lines = new List<string>();
        foreach (var table in Query(connection, "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'").Select(r => r[0]).Except(LeftOver))
        {
            lines.AddRange(Query(connection, $"SELECT name, type, \"notnull\", dflt_value, pk FROM pragma_table_info('{table}')")
                .Select(c => $"{table}: columns {c[0]}({c[1]}) {(c[2] == "1" ? "required" : "null")} default {c[3] ?? "none"} key {c[4]}"));
            lines.AddRange(Query(connection, $"SELECT l.\"unique\", l.partial, (SELECT group_concat(name) FROM pragma_index_info(l.name)) FROM pragma_index_list('{table}') l")
                .Select(i => $"{table}: index on {i[2]} unique {i[0]} partial {i[1]}"));
            lines.AddRange(Query(connection, $"SELECT \"from\", \"table\", \"to\", on_delete FROM pragma_foreign_key_list('{table}')")
                .Select(k => $"{table}: link {string.Join(' ', k)}"));
        }
        lines.AddRange(Query(connection, "SELECT sql FROM sqlite_master WHERE type='trigger'").Select(t => string.Join(' ', t[0]!.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))));
        return lines.Distinct().ToList();
    }

    /// <summary>Every value of every row, by table, row and column.</summary>
    private static Dictionary<string, string> Values(SqliteConnection connection)
    {
        var values = new Dictionary<string, string>();
        foreach (var table in Query(connection, "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE '%Fts%' AND name NOT LIKE '\\_\\_%' ESCAPE '\\'").Select(r => r[0]))
        {
            var columns = Query(connection, $"SELECT name FROM pragma_table_info('{table}')").Select(r => r[0]).ToList();
            var rows = Query(connection, $"SELECT rowid, {string.Join(", ", columns.Select(c => $"quote(\"{c}\")"))} FROM \"{table}\"");
            foreach (var row in rows)
                for (var i = 0; i < columns.Count; i++)
                    values[$"{table}[{row[0]}].{columns[i]}"] = row[i + 1]!;
        }
        return values;
    }

    private static List<string?[]> Query(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var rows = new List<string?[]>();
        while (reader.Read())
            rows.Add(Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? null : reader.GetValue(i).ToString()).ToArray());
        return rows;
    }

    private sealed class Lister : ILogger<SchemaMigratorService>
    {
        public ConcurrentQueue<(LogLevel Level, string Text)> Lines { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> format) =>
            Lines.Enqueue((level, format(state, ex)));
    }
}
