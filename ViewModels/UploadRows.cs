using System;
using System.Collections.Generic;
using System.Linq;
using SLSKDONET.Data.Entities;
using SLSKDONET.Services;
using SLSKDONET.Services.Sharing;
using SLSKDONET.Utils;

namespace SLSKDONET.ViewModels;

/// <summary>Someone downloading from you, in the Users page's "Downloading from you" list.</summary>
public sealed class UploaderRowViewModel
{
    public UploaderRowViewModel(string username, int uploading, int waiting, int waitingForWord, int filesSent, long bytesSent, DateTime? lastAtUtc, int filesAskedFor = 0)
    {
        Username = username;
        FilesAskedFor = Math.Max(filesAskedFor, filesSent);
        Uploading = uploading;
        Waiting = waiting;
        WaitingForWord = waitingForWord;
        FilesSent = filesSent;
        BytesSent = bytesSent;
        LastAtUtc = lastAtUtc;
    }

    public string Username { get; }
    public int Uploading { get; }
    public int Waiting { get; }
    public int WaitingForWord { get; }
    public int FilesSent { get; }

    /// <summary>Every finished request, sent or not.</summary>
    public int FilesAskedFor { get; }
    public long BytesSent { get; }
    public DateTime? LastAtUtc { get; }

    /// <summary>Something of theirs is uploading or waiting right now.</summary>
    public bool IsActive => Uploading + Waiting + WaitingForWord > 0;

    /// <summary>"Uploading · 3 waiting", "Waiting for their word", or empty when nothing is queued.</summary>
    public string LiveText
    {
        get
        {
            var parts = new List<string>();
            if (Uploading > 0)
                parts.Add("Uploading");
            if (Waiting > 0)
                parts.Add($"{Waiting} waiting");
            if (WaitingForWord > 0)
                parts.Add("Waiting for their word");
            return string.Join(" · ", parts);
        }
    }

    /// <summary>"12 files · 340 MB", or "2 of 3 sent · 78 MB" when some didn't go through.</summary>
    public string SentText
    {
        get
        {
            var count = FilesAskedFor > FilesSent
                ? $"{FilesSent} of {FilesAskedFor} sent"
                : $"{FilesSent} {(FilesSent == 1 ? "file" : "files")}";
            return FilesSent > 0 ? $"{count} · {NumFormat.Size(BytesSent)}" : count;
        }
    }

    public string LastText => LastAtUtc is { } last ? UploadRows.When(last) : string.Empty;
}

/// <summary>One file someone got (or is getting) from you, in that person's Uploads tab.</summary>
public sealed class UploadFileRowViewModel
{
    public UploadFileRowViewModel(string filename, string status, long sizeBytes, DateTime whenUtc, bool isLive)
    {
        Filename = filename;
        Status = status;
        SizeBytes = sizeBytes;
        WhenUtc = whenUtc;
        IsLive = isLive;
    }

    /// <summary>The path as they asked for it.</summary>
    public string Filename { get; }

    /// <summary>The file's own name, without its folders.</summary>
    public string Name => Filename.Split('\\', '/').LastOrDefault(p => p.Length > 0) ?? Filename;

    public string Status { get; }
    public long SizeBytes { get; }
    public DateTime WhenUtc { get; }
    public bool IsLive { get; }

    /// <summary>"Sent · 41 MB"; the size only for files that went through.</summary>
    public string Detail => IsSent && SizeBytes > 0 ? $"{Status} · {NumFormat.Size(SizeBytes)}" : Status;

    private bool IsSent => Status == UploadRows.HistoryStatus(UploadHistoryEntity.Completed);

    public string WhenText => UploadRows.When(WhenUtc);
}

/// <summary>Builds the upload lists from what is in the queue now and what was saved before.</summary>
public static class UploadRows
{
    /// <summary>
    /// Everyone downloading from you now or before: people with something queued first (most files
    /// uploading or waiting first), then by when they last got something.
    /// </summary>
    public static List<UploaderRowViewModel> People(IEnumerable<UploadQueueEntry> live, IEnumerable<UserUploadSummary> history)
    {
        var byPerson = new Dictionary<string, (int Up, int Wait, int Word, int Sent, long Bytes, DateTime? Last, int Asked)>(StringComparer.OrdinalIgnoreCase);

        foreach (var summary in history)
        {
            byPerson[summary.Username] = (0, 0, 0, summary.CompletedFiles, summary.CompletedBytes, summary.LastAtUtc, summary.TotalFiles);
        }

        foreach (var entry in live)
        {
            byPerson.TryGetValue(entry.Username, out var row);
            switch (entry.State)
            {
                case UploadEntryState.Uploading: row.Up++; break;
                case UploadEntryState.WaitingForWord: row.Word++; break;
                default: row.Wait++; break;
            }
            if (row.Last == null || entry.RequestedAtUtc > row.Last)
                row.Last = entry.RequestedAtUtc;
            byPerson[entry.Username] = row;
        }

        return byPerson
            .Select(kv => new UploaderRowViewModel(kv.Key, kv.Value.Up, kv.Value.Wait, kv.Value.Word, kv.Value.Sent, kv.Value.Bytes, kv.Value.Last, kv.Value.Asked))
            .OrderByDescending(r => r.IsActive)
            .ThenByDescending(r => r.LastAtUtc ?? DateTime.MinValue)
            .ThenBy(r => r.Username, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>One person's files: what is uploading or waiting now first, then their history, newest first.</summary>
    public static List<UploadFileRowViewModel> ForPerson(string username, IEnumerable<UploadQueueEntry> live, IEnumerable<UploadHistoryEntity> history)
    {
        var rows = live
            .Where(e => string.Equals(e.Username, username, StringComparison.OrdinalIgnoreCase))
            .Select(e => new UploadFileRowViewModel(e.Filename, LiveStatus(e.State), 0, e.RequestedAtUtc, isLive: true))
            .ToList();

        rows.AddRange(history
            .OrderByDescending(h => h.FinishedAtUtc)
            .Select(h => new UploadFileRowViewModel(h.Filename, HistoryStatus(h.Outcome), h.SizeBytes, h.FinishedAtUtc, isLive: false)));
        return rows;
    }

    internal static string LiveStatus(UploadEntryState state) => state switch
    {
        UploadEntryState.Uploading => "Uploading",
        UploadEntryState.WaitingForWord => "Waiting for their word",
        _ => "Waiting",
    };

    internal static string HistoryStatus(string outcome) => outcome switch
    {
        UploadHistoryEntity.Completed => "Sent",
        UploadHistoryEntity.Stopped => "Stopped",
        UploadHistoryEntity.Dropped => "Not sent",
        _ => "Failed",
    };

    /// <summary>Local time today ("14:05"), otherwise the local date ("Dec 3").</summary>
    internal static string When(DateTime utc)
    {
        var local = DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToLocalTime();
        return local.Date == DateTime.Now.Date ? local.ToString("HH:mm") : local.ToString("MMM d");
    }
}
