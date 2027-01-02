using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace SLSKDONET.Services;

/// <summary>
/// The last few searches, kept in <c>recent-searches.json</c> next to the library database so they are still
/// there after a restart. Only on this computer; "Clear recent searches" empties the file.
/// </summary>
public sealed class RecentSearchStore
{
    private readonly string _path;
    private readonly ILogger<RecentSearchStore> _logger;

    public RecentSearchStore(ILogger<RecentSearchStore> logger)
        : this(Path.Combine(Path.GetDirectoryName(Data.OrbitPaths.LibraryDbPath)!, "recent-searches.json"), logger) { }

    internal RecentSearchStore(string path, ILogger<RecentSearchStore> logger) => (_path, _logger) = (path, logger);

    public IReadOnlyList<string> Load()
    {
        try
        {
            if (!File.Exists(_path)) return Array.Empty<string>();
            return JsonSerializer.Deserialize<List<string>>(File.ReadAllText(_path)) ?? new List<string>();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning(ex, "Recent searches could not be read");
            return Array.Empty<string>();
        }
    }

    public void Save(IEnumerable<string> searches)
    {
        try
        {
            File.WriteAllText(_path, JsonSerializer.Serialize(searches));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Recent searches could not be saved");
        }
    }
}
