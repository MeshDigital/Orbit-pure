using System;
using System.Reactive.Disposables;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SLSKDONET.Models;

namespace SLSKDONET.Services.Sharing;

/// <summary>
/// Saves each finished upload to UploadHistory, then tells the Users page to reload. The adapter
/// publishes the finished upload; it has no database of its own.
/// </summary>
public sealed class UploadHistoryService : IDisposable
{
    private readonly DatabaseService _database;
    private readonly IEventBus _eventBus;
    private readonly ILogger<UploadHistoryService> _logger;
    private readonly CompositeDisposable _disposables = new();

    public UploadHistoryService(DatabaseService database, IEventBus eventBus, ILogger<UploadHistoryService> logger)
    {
        _database = database;
        _eventBus = eventBus;
        _logger = logger;

        _disposables.Add(eventBus.GetEvent<UploadFinishedEvent>().Subscribe(e => _ = SaveAsync(e)));
    }

    internal async Task SaveAsync(UploadFinishedEvent e)
    {
        try
        {
            await _database.RecordUploadAsync(e.Record).ConfigureAwait(false);
            _eventBus.Publish(new UploadsChangedEvent());
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not save the upload of {File} to {Username}", e.Record.Filename, e.Record.PeerUsername);
        }
    }

    public void Dispose() => _disposables.Dispose();
}
