using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using SLSKDONET.Data.Entities;

namespace SLSKDONET.Services.Intake;

/// <summary>
/// Exports Intake Reject and Suspicious rows as an RFC-4180 CSV report (#657) so a DJ can share
/// or review a list of broken, fake-lossless, low-bitrate, or short files.
/// </summary>
public static class IntakeCsvExporter
{
    public const string Header = "Lane,Action,Artist,Title,Format,BitrateKbps,DurationSeconds,Reason,RelativePath,SourcePath";

    public static string BuildCsv(IEnumerable<IntakeItemEntity> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var sb = new StringBuilder();
        sb.AppendLine(Header);

        foreach (var item in items
            .Where(i => i.Lane is IntakeLane.Reject or IntakeLane.Suspicious || i.Status == IntakeItemStatus.Failed)
            .OrderBy(i => i.Lane)
            .ThenBy(i => i.RelativePath, StringComparer.OrdinalIgnoreCase))
        {
            var lane = item.Status == IntakeItemStatus.Failed ? "Failed" : item.Lane.ToString();
            var reason = item.Status == IntakeItemStatus.Failed ? item.Error ?? "Failed" : item.Reason ?? string.Empty;
            var format = IntakeClassifier.Format(item.Extension).ToUpperInvariant();

            sb.Append(Escape(lane)).Append(',')
              .Append(Escape(item.Action.ToString())).Append(',')
              .Append(Escape(item.Artist ?? string.Empty)).Append(',')
              .Append(Escape(item.Title ?? string.Empty)).Append(',')
              .Append(Escape(format)).Append(',')
              .Append(item.BitrateKbps.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(item.DurationSeconds.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(Escape(reason)).Append(',')
              .Append(Escape(item.RelativePath ?? string.Empty)).Append(',')
              .AppendLine(Escape(item.SourcePath ?? string.Empty));
        }

        return sb.ToString();
    }

    public static int WriteToFile(string path, IEnumerable<IntakeItemEntity> items)
    {
        var list = items
            .Where(i => i.Lane is IntakeLane.Reject or IntakeLane.Suspicious || i.Status == IntakeItemStatus.Failed)
            .ToList();
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(path, BuildCsv(list), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        return list.Count;
    }

    private static string Escape(string value)
    {
        if (value.IndexOfAny(new[] { ',', '"', '\r', '\n' }) < 0)
            return value;
        return "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }
}
