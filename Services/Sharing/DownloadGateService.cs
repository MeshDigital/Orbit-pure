using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SLSKDONET.Data;

namespace SLSKDONET.Services.Sharing;

/// <summary>
/// Runs the download gate around the adapter: sends each word through the chat (so it shows in the
/// conversation with that person), unlocks people who reply with it, remembers unlocks over a
/// restart, and drops held files that got no reply within the hour.
/// </summary>
public sealed class DownloadGateService : IDisposable
{
    private static readonly TimeSpan SweepEvery = TimeSpan.FromMinutes(1);

    private readonly SoulseekAdapter _adapter;
    private readonly Func<string, string, Task> _send;
    private readonly string _storePath;
    private readonly ILogger<DownloadGateService> _logger;
    private readonly object _saveLock = new();
    private readonly Timer? _sweep;

    public DownloadGateService(SoulseekAdapter adapter, ChatService chat, ILogger<DownloadGateService> logger)
        : this(adapter, chat.SendMessageAsync, Path.Combine(OrbitPaths.AppDataDirectory, "download-gate-unlocks.json"), logger, sweep: true)
    {
    }

    /// <param name="send">Sends one chat message: (person, text).</param>
    /// <param name="storePath">Where the unlocks are saved.</param>
    /// <param name="sweep">Whether to drop unanswered held files on a timer; tests call <see cref="SoulseekAdapter.DropExpiredHolds"/> themselves.</param>
    internal DownloadGateService(SoulseekAdapter adapter, Func<string, string, Task> send, string storePath, ILogger<DownloadGateService> logger, bool sweep)
    {
        _adapter = adapter;
        _send = send;
        _storePath = storePath;
        _logger = logger;

        Load();
        _adapter.GateMessageToSend += OnGateMessageToSend;
        _adapter.PrivateMessageReceived += OnPrivateMessageReceived;

        if (sweep)
            _sweep = new Timer(_ => Sweep(), null, SweepEvery, SweepEvery);
    }

    private void OnGateMessageToSend(string username, string message) => _ = SendAsync(username, message);

    // A reply that arrived while ORBIT was offline comes in replayed; it still counts.
    private void OnPrivateMessageReceived(object? sender, PrivateMessageReceivedEventArgs e)
        => HandleIncomingMessage(e.Username, e.Message);

    internal void HandleIncomingMessage(string username, string message)
    {
        if (!_adapter.Gate.TryUnlock(username, message))
            return;

        Save();
        _ = SendAsync(username, DownloadGate.UnlockedMessage);
    }

    private async Task SendAsync(string username, string message)
    {
        try
        {
            await _send(username, message).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not send the download check message to {Username}", username);
        }
    }

    private void Sweep()
    {
        try
        {
            _adapter.DropExpiredHolds();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not drop unanswered held downloads");
        }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_storePath))
                return;

            var saved = JsonSerializer.Deserialize<List<SavedUnlock>>(File.ReadAllText(_storePath)) ?? new();
            _adapter.Gate.Restore(saved.Select(s => (s.Username, s.UntilUtc)));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the saved download unlocks; everyone is asked for a word again");
        }
    }

    private void Save()
    {
        try
        {
            var unlocks = _adapter.Gate.Unlocks().Select(u => new SavedUnlock(u.Username, u.UntilUtc)).ToList();
            var json = JsonSerializer.Serialize(unlocks);
            lock (_saveLock)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_storePath)!);
                var temp = _storePath + ".tmp";
                File.WriteAllText(temp, json);
                File.Move(temp, _storePath, overwrite: true);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not save the download unlocks; they last until ORBIT closes");
        }
    }

    public void Dispose()
    {
        _sweep?.Dispose();
        _adapter.GateMessageToSend -= OnGateMessageToSend;
        _adapter.PrivateMessageReceived -= OnPrivateMessageReceived;
    }

    private sealed record SavedUnlock(string Username, DateTime UntilUtc);
}
