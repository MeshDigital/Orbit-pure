using System;
using System.IO;

namespace SLSKDONET.Services.Components;

/// <summary>
/// Where an analysis model file is: the copy shipped with ORBIT (<c>Tools/Essentia/models</c>), else the copy
/// downloaded from Settings → Components (<see cref="ComponentCatalog.ModelsDirectory"/>). Every model loader
/// goes through here, so a re-downloaded model is found without reinstalling ORBIT.
/// </summary>
public static class ModelFiles
{
    public static string BundledDirectory(string? baseDirectory = null) =>
        Path.Combine(baseDirectory ?? AppContext.BaseDirectory, "Tools", "Essentia", "models");

    /// <summary>The bundled file if present, else the downloaded one if present, else the bundled path (for messages).</summary>
    public static string Find(string fileName, string? baseDirectory = null, string? downloadDirectory = null)
    {
        var bundled = Path.Combine(BundledDirectory(baseDirectory), fileName);
        if (File.Exists(bundled)) return bundled;
        var downloaded = Path.Combine(downloadDirectory ?? ComponentCatalog.ModelsDirectory, fileName);
        return File.Exists(downloaded) ? downloaded : bundled;
    }

    public static bool Exists(string fileName, string? baseDirectory = null, string? downloadDirectory = null) =>
        File.Exists(Find(fileName, baseDirectory, downloadDirectory));
}
