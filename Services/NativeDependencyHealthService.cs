using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using System.Text.RegularExpressions;

namespace SLSKDONET.Services;

/// <summary>
/// Status of a critical native dependency.
/// </summary>
public record DependencyStatus(string Name, bool IsAvailable, string Version, string Path, string? ErrorMessage = null);

/// <summary>
/// Phase 10.5: Proactive Reliability.
/// Checks for the presence and functionality of external binary tools (FFmpeg)
/// BEFORE the user attempts to run analysis, preventing silent failures.
/// (#700: Essentia binary check removed — BPM/key/beats run in-process.)
/// </summary>
public class NativeDependencyHealthService
{
    private readonly ILogger<NativeDependencyHealthService> _logger;
    private readonly PathProviderService _pathProvider;

    private const string FFMPEG_EXECUTABLE = "ffmpeg"; // Usually in PATH

    public bool IsHealthy { get; private set; } = false;
    public DependencyStatus? FfmpegStatus { get; private set; }

    public event EventHandler<bool>? HealthChanged;

    public NativeDependencyHealthService(ILogger<NativeDependencyHealthService> logger, PathProviderService pathProvider)
    {
        _logger = logger;
        _pathProvider = pathProvider;
    }

    /// <summary>
    /// verification run on startup.
    /// Fast checks only (version flags), no heavy processing.
    /// </summary>
    public async Task CheckHealthAsync()
    {
        _logger.LogInformation("Dependency Health: Starting system check...");

        // 1. Check FFmpeg
        FfmpegStatus = await CheckFfmpegAsync();

        // 2. Aggregate Health
        bool wasHealthy = IsHealthy;
        IsHealthy = FfmpegStatus.IsAvailable;

        if (IsHealthy)
        {
            _logger.LogInformation("Dependency Health: ✅ All Systems Operational. FFmpeg: {FVer}",
                FfmpegStatus.Version);
        }
        else
        {
            _logger.LogWarning("Dependency Health: ⚠️ Critical failures detected. FFmpeg: {FStatus}",
                FfmpegStatus.IsAvailable ? "OK" : "MISSING");
        }

        if (IsHealthy != wasHealthy)
        {
            HealthChanged?.Invoke(this, IsHealthy);
        }
    }

    protected virtual async Task<DependencyStatus> CheckFfmpegAsync()
    {
        string resolvedPath = AudioAnalysis.AudioIngestionPipeline.ResolveFfmpegPath();
        try
        {
            // Try running 'ffmpeg -version'
            var startInfo = new ProcessStartInfo
            {
                FileName = resolvedPath,
                Arguments = "-version",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var process = new Process { StartInfo = startInfo };
            process.EnableRaisingEvents = true;
            process.Start();
            
            // Read first line for version
            string output = await process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync();

            if (process.ExitCode == 0)
            {
                // Parse version (e.g., "ffmpeg version 4.4.1...")
                var match = Regex.Match(output, @"ffmpeg version (\S+)"); // Capture version string
                string version = match.Success ? match.Groups[1].Value : "Unknown";
                
                return new DependencyStatus("FFmpeg", true, version, resolvedPath);
            }
            else
            {
                return new DependencyStatus("FFmpeg", false, "N/A", resolvedPath, $"Exit Code: {process.ExitCode}");
            }
        }
        catch (Exception ex)
        {
            return new DependencyStatus("FFmpeg", false, "N/A", resolvedPath, ex.Message);
        }
    }
}
