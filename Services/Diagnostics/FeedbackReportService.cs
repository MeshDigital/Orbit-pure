using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SLSKDONET.Configuration;
using SLSKDONET.Data;

namespace SLSKDONET.Services.Diagnostics;

/// <param name="Note">What the user says happened (optional).</param>
/// <param name="ScreenshotPng">PNG of the main window taken before the feedback dialog opened, or null.</param>
/// <param name="ErrorTimes">When errors were seen in this session: the log around them goes in too, however long ago.</param>
public sealed record FeedbackReportRequest(string? Note, byte[]? ScreenshotPng, IReadOnlyList<DateTime>? ErrorTimes = null);

public sealed record FeedbackReport(string ZipPath, long SizeBytes, bool IncludesScreenshot);

/// <summary>
/// Bundles what a tester's bug report needs into one zip they can send over WhatsApp or mail:
/// a screenshot, the last <see cref="LogWindow"/> of the run logs (current and previous run, so a
/// crash right before restarting is covered) and around this session's errors, the errors of the last
/// <see cref="ErrorWindow"/>, basic system / connection info and their note.
/// Secrets and the Windows user folder name are scrubbed from the logs, and so are the names and shared
/// file paths and IP addresses of Soulseek peers (plan S13): the structured run log says which logged values are peer names
/// and remote files. Nothing is uploaded.
/// </summary>
public sealed class FeedbackReportService
{
    public static readonly TimeSpan LogWindow = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan ErrorWindow = TimeSpan.FromDays(7);

    /// <summary>How much log around an older error goes in.</summary>
    private static readonly TimeSpan BeforeError = TimeSpan.FromMinutes(2), AfterError = TimeSpan.FromSeconds(30);
    private const int MostErrorTimes = 10;

    /// <summary>For the error list: the newest logs, the end of each, and at most this many different errors.</summary>
    private const int ErrorLogsToScan = 12, MostErrors = 100, MostErrorLines = 40;
    private const long MaxErrorScanBytesPerFile = 8L * 1024 * 1024;

    /// <summary>How much of a single run log is scanned (from the end) and how much log goes in the zip.</summary>
    private const long MaxScanBytesPerFile = 32L * 1024 * 1024;
    private const int MaxLogChars = 8 * 1024 * 1024;
    private const int RunLogsToScan = 3;
    private const int ReportsToKeep = 10;

    private static readonly Regex TimestampPrefix = new(
        @"^\[(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3}) ", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex QuerySecret = new(
        @"([?&](?:code|access_token|refresh_token|token|client_secret)=)[^&\s""']+",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex KeyValueSecret = new(
        @"\b(password|passwd|pwd|secret|client_?secret|refresh_?token|access_?token|api_?key)(""?\s*[:=]\s*""?)[^\s""',;&]+",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex BearerToken = new(
        @"\bBearer\s+[A-Za-z0-9\-._~+/]+=*", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>IPv4 addresses, with or without a port; not versions such as v0.7.0.1 or this PC itself.</summary>
    private static readonly Regex IpAddress = new(
        @"(?<![\w.])(?!127\.0\.0\.1|0\.0\.0\.0)(?<!version[:= ]+)(?:(?:25[0-5]|2[0-4]\d|1?\d?\d)\.){3}(?:25[0-5]|2[0-4]\d|1?\d?\d)(?![\w.]*\d)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly ILogger<FeedbackReportService> _logger;
    private readonly AppConfig _config;
    private readonly SpotifyAuthService? _spotifyAuth;
    private readonly ISoulseekAdapter? _soulseek;

    public FeedbackReportService(
        ILogger<FeedbackReportService> logger,
        AppConfig config,
        SpotifyAuthService? spotifyAuth = null,
        ISoulseekAdapter? soulseek = null)
    {
        _logger = logger;
        _config = config;
        _spotifyAuth = spotifyAuth;
        _soulseek = soulseek;
    }

    internal string LogDirectory { get; set; } =
        AppContext.GetData("Orbit.LogDirectory") as string
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ORBIT", "logs");

    /// <summary>Where finished reports are written (%LocalAppData%\ORBIT\feedback).</summary>
    public string OutputDirectory { get; internal set; } = Path.Combine(OrbitPaths.LocalRoot, "ORBIT", "feedback");

    /// <summary>Local time, matching the Serilog text log's timestamps.</summary>
    internal Func<DateTime> Now { get; set; } = () => DateTime.Now;

    public Task<FeedbackReport> CreateReportAsync(FeedbackReportRequest request, CancellationToken ct = default)
        => Task.Run(() => CreateReport(request, ct), ct);

    private FeedbackReport CreateReport(FeedbackReportRequest request, CancellationToken ct)
    {
        var now = Now();
        Directory.CreateDirectory(OutputDirectory);
        var stamp = now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var zipPath = Path.Combine(OutputDirectory, $"ORBIT-feedback-{stamp}.zip");
        for (var n = 2; File.Exists(zipPath); n++)
            zipPath = Path.Combine(OutputDirectory, $"ORBIT-feedback-{stamp}-{n}.zip");

        var hidePeers = PeerDetailsRedactor(RunLogs(ErrorLogsToScan).Select(txt => Path.ChangeExtension(txt, ".json")), ct);
        var moments = (request.ErrorTimes ?? Array.Empty<DateTime>()).OrderDescending().Take(MostErrorTimes).ToList();
        var (logText, logFiles) = CollectRecentLog(now - LogWindow, moments, hidePeers, ct);
        var errors = CollectErrors(now - ErrorWindow, hidePeers, ct);
        ct.ThrowIfCancellationRequested();

        try
        {
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                WriteEntry(zip, "system.txt", BuildSystemInfo(now, logFiles));
                WriteEntry(zip, "log-last-15-min.txt", logText.Length > 0 ? logText : "(no log lines in the last 15 minutes)");
                WriteEntry(zip, "errors.txt", errors.Length > 0 ? errors : "(no errors in the last 7 days)");
                if (!string.IsNullOrWhiteSpace(request.Note))
                    WriteEntry(zip, "note.txt", request.Note.Trim());
                if (request.ScreenshotPng is { Length: > 0 } png)
                {
                    using var stream = zip.CreateEntry("screenshot.png", CompressionLevel.NoCompression).Open();
                    stream.Write(png, 0, png.Length);
                }
            }
        }
        catch
        {
            TryDelete(zipPath);
            throw;
        }

        PruneOldReports();
        var size = new FileInfo(zipPath).Length;
        _logger.LogInformation("Feedback report created: {Path} ({Bytes} bytes, {Files} log file(s))", zipPath, size, logFiles.Count);
        return new FeedbackReport(zipPath, size, request.ScreenshotPng is { Length: > 0 });
    }

    /// <summary>The newest run logs, oldest first: run_yyyyMMdd_HHmmss_fff.txt sorts by name.</summary>
    private IReadOnlyList<string> RunLogs(int count) => !Directory.Exists(LogDirectory) ? Array.Empty<string>()
        : Directory.GetFiles(LogDirectory, "run_*.txt").OrderBy(Path.GetFileName, StringComparer.Ordinal).TakeLast(count).ToList();

    /// <summary>
    /// Every different error in the logs since <paramref name="cutoff"/>, newest first, with how often it came. An error
    /// from this morning, or from before a restart, is then in the report as well.
    /// </summary>
    private string CollectErrors(DateTime cutoff, Func<string, string> hidePeers, CancellationToken ct)
    {
        var found = new List<(DateTime At, string Text)>();
        foreach (var file in RunLogs(ErrorLogsToScan))
        {
            ct.ThrowIfCancellationRequested();
            if (File.GetLastWriteTime(file) < cutoff) continue;
            try
            {
                List<string>? lines = null;
                DateTime at = default;
                void Finish()
                {
                    if (lines != null) found.Add((at, string.Join(Environment.NewLine, lines)));
                    lines = null;
                }
                foreach (var (stamp, line) in ReadLines(file, MaxErrorScanBytesPerFile))
                {
                    if (stamp is { } start)
                    {
                        Finish();
                        if (start < cutoff || !(line.IndexOf(" ERR] ", StringComparison.Ordinal) is > 0 and < 30 || line.IndexOf(" FTL] ", StringComparison.Ordinal) is > 0 and < 30)) continue;
                        (at, lines) = (start, new List<string> { line[(line.IndexOf(']') + 1)..].Trim() });
                    }
                    else if (lines is { Count: < MostErrorLines }) lines.Add(line);
                }
                Finish();
            }
            catch (IOException ex)
            {
                _logger.LogWarning(ex, "Feedback report: couldn't read errors from {File}", file);
            }
        }

        var sb = new StringBuilder();
        foreach (var error in found.GroupBy(f => f.Text).OrderByDescending(g => g.Max(f => f.At)).Take(MostErrors))
        {
            int times = error.Count();
            sb.Append(CultureInfo.InvariantCulture, $"[{error.Max(f => f.At):yyyy-MM-dd HH:mm:ss}{(times > 1 ? $", {times} times since {error.Min(f => f.At):yyyy-MM-dd HH:mm:ss}" : "")}] ");
            foreach (var line in error.Key.Split(Environment.NewLine)) sb.AppendLine(hidePeers(RedactAll(line)));
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private (string Text, List<string> Files) CollectRecentLog(DateTime cutoff, IReadOnlyList<DateTime> moments, Func<string, string> hidePeers, CancellationToken ct)
    {
        var files = new List<string>();
        // The previous run matters when the tester restarted after a crash.
        var candidates = RunLogs(RunLogsToScan);
        var sb = new StringBuilder();
        foreach (var file in candidates)
        {
            ct.ThrowIfCancellationRequested();
            List<string> lines;
            try
            {
                lines = ReadRecentLines(file, cutoff, moments);
            }
            catch (IOException ex)
            {
                _logger.LogWarning(ex, "Feedback report: couldn't read log {File}", file);
                continue;
            }
            if (lines.Count == 0) continue;

            files.Add(Path.GetFileName(file));
            sb.Append("===== ").Append(Path.GetFileName(file)).AppendLine(" =====");
            foreach (var line in lines) sb.AppendLine(hidePeers(RedactAll(line)));
            sb.AppendLine();
        }

        var text = sb.ToString();
        if (text.Length > MaxLogChars)
            text = "(older lines trimmed)" + Environment.NewLine + text[^MaxLogChars..];
        return (text, files);
    }

    /// <summary>
    /// Lines logged at or after <paramref name="cutoff"/>, or around one of the <paramref name="moments"/>. Continuation lines (stack traces,
    /// multi-line messages) follow the timestamped line they belong to.
    /// </summary>
    internal static List<string> ReadRecentLines(string path, DateTime cutoff, IReadOnlyList<DateTime>? moments = null)
    {
        var result = new List<string>();
        bool including = false, skipped = false;
        foreach (var (stamp, line) in ReadLines(path, MaxScanBytesPerFile))
        {
            if (stamp is { } at)
                including = at >= cutoff || moments?.Any(m => at >= m - BeforeError && at <= m + AfterError) == true;
            if (including)
            {
                if (skipped && result.Count > 0) result.Add("(...)");
                result.Add(line);
            }
            skipped = !including;
        }
        return result;
    }

    /// <summary>The last <paramref name="maxBytes"/> of a log, each line with its time; none for a continuation line.</summary>
    private static IEnumerable<(DateTime? At, string Line)> ReadLines(string path, long maxBytes)
    {
        // Serilog keeps the current run's file open for writing.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var skipPartialLine = false;
        if (stream.Length > maxBytes)
        {
            stream.Seek(-maxBytes, SeekOrigin.End);
            skipPartialLine = true;
        }

        using var reader = new StreamReader(stream, Encoding.UTF8);
        if (skipPartialLine) reader.ReadLine();

        while (reader.ReadLine() is { } line)
        {
            var match = TimestampPrefix.Match(line);
            yield return (match.Success && DateTime.TryParseExact(match.Groups[1].Value, "yyyy-MM-dd HH:mm:ss.fff",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var stamp) ? stamp : null, line);
        }
    }

    /// <summary>Log properties that hold a Soulseek peer's name.</summary>
    private static readonly HashSet<string> PeerNameProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "User", "Username", "UserName", "Peer", "PeerUsername", "PeerName", "Uploader",
    };

    /// <summary>Log properties that hold a file path; only shared (remote) audio paths are hidden.</summary>
    private static readonly HashSet<string> RemoteFileProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "Filename", "File", "FileName", "RemotePath", "SoulseekFilename",
    };

    private static readonly Regex RemoteAudioPath = new(
        @"\\[^\\]+\.(flac|wav|aiff?|alac|ape|wv|mp3|m4a|aac|ogg|opus|wma)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private const int MostPeerDetails = 20000;

    /// <summary>
    /// Reads the structured (compact JSON) run logs for the peer names and shared file paths they logged, and
    /// returns a function that replaces them with &lt;peer&gt; and &lt;peer file&gt; in a text log line.
    /// </summary>
    internal Func<string, string> PeerDetailsRedactor(IEnumerable<string> jsonLogs, CancellationToken ct)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var files = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in jsonLogs.Reverse()) // the newest first: the report is mostly about those
        {
            if (!File.Exists(path)) continue;
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                while (reader.ReadLine() is { } line && names.Count + files.Count < MostPeerDetails)
                {
                    ct.ThrowIfCancellationRequested();
                    CollectPeerDetails(line, names, files);
                }
            }
            catch (IOException ex)
            {
                _logger.LogWarning(ex, "Feedback report: couldn't read {File} for peer names; they may remain in the log", Path.GetFileName(path));
            }
        }

        var all = names.Where(n => n.Length >= 3).Select(n => (Text: n, Mask: "<peer>"))
            .Concat(files.Select(f => (Text: f, Mask: "<peer file>")))
            .OrderByDescending(x => x.Text.Length)
            .ToList();
        if (all.Count == 0) return line => line;

        var masks = all.GroupBy(x => x.Text, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Mask, StringComparer.Ordinal);
        var pattern = new Regex(
            @"(?<![\w])(" + string.Join("|", masks.Keys.Select(Regex.Escape)) + @")(?![\w])",
            RegexOptions.CultureInvariant);
        return line => pattern.Replace(line, m => masks[m.Value]);
    }

    internal static void CollectPeerDetails(string jsonLine, HashSet<string> names, HashSet<string> files)
    {
        if (jsonLine.Length == 0 || jsonLine[0] != '{') return;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(jsonLine);
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind != System.Text.Json.JsonValueKind.String) continue;
                var value = property.Value.GetString();
                if (string.IsNullOrWhiteSpace(value)) continue;
                if (PeerNameProperties.Contains(property.Name))
                    names.Add(value);
                else if (RemoteFileProperties.Contains(property.Name) && RemoteAudioPath.IsMatch(value))
                    files.Add(value);
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // intentional: a line cut off while Serilog was writing it; the text log still gets the other redactions.
        }
    }

    /// <summary><see cref="Redact"/>, and the user's own Soulseek name.</summary>
    private string RedactAll(string line)
    {
        line = Redact(line);
        return _config.Username is { Length: >= 3 } me
            ? Regex.Replace(line, $@"(?<!\w){Regex.Escape(me)}(?!\w)", "<me>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) : line;
    }

    /// <summary>Removes passwords, tokens, OAuth codes, IP addresses and the Windows user folder name from a log line.</summary>
    internal static string Redact(string line)
    {
        line = IpAddress.Replace(line, "<address>");
        line = QuerySecret.Replace(line, "$1***");
        line = KeyValueSecret.Replace(line, "$1$2***");
        line = BearerToken.Replace(line, "Bearer ***");

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (profile.Length > 3)
            line = line.Replace(profile, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
        return line;
    }

    private string BuildSystemInfo(DateTime now, IReadOnlyList<string> logFiles)
    {
        var version = Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        var inv = CultureInfo.InvariantCulture;

        var clientIdKind = SpotifyClientIdMigrationService.DescribeKind(_config.SpotifyClientId);

        var sb = new StringBuilder();
        sb.AppendLine("ORBIT feedback report");
        sb.AppendLine(inv, $"Created:      {now:yyyy-MM-dd HH:mm:ss} ({TimeZoneInfo.Local.Id})");
        sb.AppendLine(inv, $"Version:      {version}");
        sb.AppendLine(inv, $"Setup ver.:   {SLSKDONET.Services.Setup.FirstRunDetector.CurrentSetupVersion}");
        sb.AppendLine(inv, $"Install:      {InstallKind(AppContext.BaseDirectory)}");
        sb.AppendLine(inv, $"OS:           {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})");
        sb.AppendLine(inv, $"Runtime:      {RuntimeInformation.FrameworkDescription}");
        sb.AppendLine(inv, $"Culture:      {CultureInfo.CurrentCulture.Name} / UI {CultureInfo.CurrentUICulture.Name}");
        sb.AppendLine(inv, $"Uptime:       {now - process.StartTime:hh\\:mm\\:ss}");
        sb.AppendLine(inv, $"Memory:       {process.WorkingSet64 / (1024 * 1024)} MB working set");
        sb.AppendLine(inv, $"Free disk:    {FreeSpace(OrbitPaths.LibraryDbPath)} (library), {FreeSpace(_config.DownloadDirectory)} (downloads)");
        sb.AppendLine(inv, $"Profile dir:  {(OrbitPaths.IsProfileOverridden ? "overridden" : "default")}");
        sb.AppendLine();
        sb.AppendLine("Connections");
        sb.AppendLine(inv, $"Soulseek connected:   {YesNo(_soulseek?.IsConnected)}");
        sb.AppendLine(inv, $"Downloads at once:    {_config.MaxConcurrentDownloads}");
        sb.AppendLine(inv, $"Rekordbox writing:    {YesNo(_config.EnableRekordboxDbWrite)}");
        sb.AppendLine(inv, $"Spotify signed in:    {YesNo(_spotifyAuth?.IsAuthenticated)}");
        sb.AppendLine(inv, $"Spotify API enabled:  {YesNo(_config.SpotifyUseApi)}");
        sb.AppendLine(inv, $"Spotify Client ID:    {clientIdKind}");
        sb.AppendLine(inv, $"Spotify last error:   {ImportProviders.Spotify403Diagnostics.LastErrorKind}");
        sb.AppendLine(inv, $"Spotify secret set:   {YesNo(!string.IsNullOrWhiteSpace(_config.SpotifyClientSecret))}");
        sb.AppendLine(inv, $"Spotify redirect URI: {_config.SpotifyRedirectUri}");
        sb.AppendLine();
        sb.AppendLine(inv, $"Log window: last {(int)LogWindow.TotalMinutes} minutes from {(logFiles.Count == 0 ? "(none)" : string.Join(", ", logFiles))}");
        return sb.ToString();
    }

    /// <summary>How this copy was installed (#335): the Inno Setup installer leaves unins000.exe beside the exe.</summary>
    internal static string InstallKind(string baseDirectory)
    {
        if (File.Exists(Path.Combine(baseDirectory, "unins000.exe"))) return "installer";
        var normalised = baseDirectory.Replace('\\', '/');
        if (normalised.Contains("/bin/Debug/", StringComparison.OrdinalIgnoreCase)
            || normalised.Contains("/bin/Release/", StringComparison.OrdinalIgnoreCase))
            return "development build";
        return "portable (zip)";
    }

    internal static string AppVersion =>
        Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0]
        ?? "unknown version";

    private string FreeSpace(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || Path.GetPathRoot(Path.GetFullPath(path)) is not { Length: > 0 } root) return "unknown";
        try
        {
            return $"{new DriveInfo(root).AvailableFreeSpace / (1024 * 1024 * 1024)} GB";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _logger.LogInformation(ex, "Feedback report: couldn't read the free space of {Root}", root);
            return "unknown";
        }
    }

    private static string YesNo(bool? value) => value switch { true => "yes", false => "no", null => "unknown" };

    private static void WriteEntry(ZipArchive zip, string name, string text)
    {
        using var writer = new StreamWriter(zip.CreateEntry(name, CompressionLevel.Optimal).Open(), new UTF8Encoding(false));
        writer.Write(text);
    }

    private void PruneOldReports()
    {
        try
        {
            foreach (var old in Directory.GetFiles(OutputDirectory, "ORBIT-feedback-*.zip")
                         .OrderByDescending(Path.GetFileName, StringComparer.Ordinal)
                         .Skip(ReportsToKeep))
                File.Delete(old);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Feedback report: couldn't prune old reports in {Dir}", OutputDirectory);
        }
    }

    private void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Feedback report: couldn't remove partial report {Path}", path);
        }
    }
}
