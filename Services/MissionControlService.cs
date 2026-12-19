using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SLSKDONET.Models;
using SLSKDONET.Data;
using SLSKDONET.Configuration;
using SLSKDONET.Utils;

namespace SLSKDONET.Services
{
    public class MissionControlService : IDisposable
    {
        private readonly IEventBus _eventBus;
        private readonly DownloadManager _downloadManager;
        private readonly CrashRecoveryJournal _crashJournal;
        private readonly SearchOrchestrationService _searchOrchestrator;
        private readonly ILogger<MissionControlService> _logger;
        
        private readonly CancellationTokenSource _cts = new();
        private readonly ConfigManager _configManager;
        private readonly SpotifyAuthService _spotifyAuth;
        private readonly DashboardService _dashboardService;
        private Task? _monitorTask;

        // Caching for expensive stats
        private SystemHealthStats _cachedHealth;
        private int _cachedZombieCount;
        private int _tickCounter = 0;

        // Self-process CPU sampler — no live-CPU measurement existed anywhere in the codebase
        // previously; CurrentCpuLoad was hardcoded to 0. Samples ORBIT's own CPU usage (more
        // relevant to "is the app healthy" than whole-machine CPU, which would need a
        // Windows-only PerformanceCounter and would include every other running program).
        private TimeSpan _lastCpuTime = TimeSpan.Zero;
        private DateTime _lastCpuSampleAtUtc = DateTime.MinValue;

        private double SampleCpuLoad()
        {
            var now = DateTime.UtcNow;
            using var currentProcess = Process.GetCurrentProcess();
            var cpuTime = currentProcess.TotalProcessorTime;

            if (_lastCpuSampleAtUtc == DateTime.MinValue)
            {
                _lastCpuTime = cpuTime;
                _lastCpuSampleAtUtc = now;
                return 0.0;
            }

            var wallClockDelta = (now - _lastCpuSampleAtUtc).TotalMilliseconds;
            var cpuTimeDelta = (cpuTime - _lastCpuTime).TotalMilliseconds;

            _lastCpuTime = cpuTime;
            _lastCpuSampleAtUtc = now;

            if (wallClockDelta <= 0) return 0.0;

            var load = cpuTimeDelta / wallClockDelta / Environment.ProcessorCount;
            return Math.Clamp(load, 0.0, 1.0);
        }

        public MissionControlService(
            IEventBus eventBus, 
            DownloadManager downloadManager,
            CrashRecoveryJournal crashJournal,
            SearchOrchestrationService searchOrchestrator,
            ConfigManager configManager,
            SpotifyAuthService spotifyAuth,
            DashboardService dashboardService,
            ILogger<MissionControlService> logger)
        {
            _eventBus = eventBus;
            _downloadManager = downloadManager;
            _crashJournal = crashJournal;
            _searchOrchestrator = searchOrchestrator;
            _configManager = configManager;
            _spotifyAuth = spotifyAuth;
            _dashboardService = dashboardService;
            _logger = logger;
        }

        public void Start()
        {
            _monitorTask = Task.Run(ProcessThrottledUpdatesAsync);
            _logger.LogInformation("Mission Control Service started");
        }

        private async Task ProcessThrottledUpdatesAsync()
        {
            // Heartbeat: 500ms (Real-time tier)
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
            
            _logger.LogInformation("Mission Control Heartbeat started (500ms)");

            while (await timer.WaitForNextTickAsync(_cts.Token))
            {
                try
                {
                    _tickCounter++;
                    
                    // Tiered Updates:
                    // 1. Real-time (Every tick - 500ms): Downloads, Active Operations, CPU
                    // 2. System (Every 10 ticks - 5s): Storage, Zombie Processes, Spotify Auth
                    // 3. Library (Every 30 ticks - 15s): Adaptive Health Audit (only recalculates when stale/drifting)

                    bool isSystemTick = _tickCounter % 10 == 0;
                    bool isLibraryTick = _tickCounter % 30 == 0;

                    if (isSystemTick || _tickCounter == 1)
                    {
                        await UpdateSystemStatsAsync();
                    }

                    if (isLibraryTick || _tickCounter == 1)
                    {
                        await UpdateLibraryStatsAsync();
                    }

                    var snapshot = await GetCurrentStateAsync();
                    
                    // The "GetHashCode" Trick: Only publish if state actually changed
                    if (snapshot != _lastSnapshot)
                    {
                        _lastSnapshot = snapshot;
                        _eventBus.Publish(snapshot);
                    }
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error in Mission Control heartbeat loop");
                }
            }
        }

        private DashboardSnapshot? _lastSnapshot;

        private async Task UpdateSystemStatsAsync()
        {
            try
            {
                _cachedHealth = await _crashJournal.GetSystemHealthAsync();
                _cachedZombieCount = GetZombieProcessCount();
                
                // Get Storage Info
                var storage = _dashboardService.GetStorageInsight();
                _cachedFreeSpace = storage.FreeBytes;
                
                _logger.LogDebug("Mission Control: System stats updated");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to update system stats");
            }
        }

        private async Task UpdateLibraryStatsAsync()
        {
            try
            {
                var shouldRefresh = await _dashboardService.NeedsLibraryHealthRefreshAsync(TimeSpan.FromMinutes(5));
                if (shouldRefresh)
                {
                    _logger.LogInformation("Mission Control: Performing adaptive library health audit...");
                    await _dashboardService.RecalculateLibraryHealthAsync();
                }

                _cachedLibraryHealth = await _dashboardService.GetLibraryHealthAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to update library stats");
            }
        }

        private LibraryHealthEntity? _cachedLibraryHealth;
        private long _cachedFreeSpace;

        /// <summary>
        /// Tracks really transferring. Home shows this as "N downloading"; the download list also
        /// holds finished, failed and waiting tracks, so counting all of it said "1 downloading"
        /// after the only download had completed.
        /// </summary>
        internal static int CountDownloading(IEnumerable<SLSKDONET.Services.Models.DownloadContext> downloads)
            => downloads.Count(d => d.State == PlaylistTrackState.Downloading);

        public async Task<DashboardSnapshot> GetCurrentStateAsync()
        {
            // Real-time Cheap Stats
            var activeDownloads = _downloadManager.ActiveDownloads.ToList(); 
            var downloadCount = CountDownloading(activeDownloads);
            
            // Calculate overall health (Real-time logic)
            var health = SystemHealth.Excellent;
            if ((_cachedHealth.DeadLetterCount) > 0 || _cachedZombieCount > 2)
            {
                health = SystemHealth.Warning;
            }
            if (activeDownloads.Any(d => d.State == PlaylistTrackState.Failed))
            {
                health = SystemHealth.Warning;
            }

            // Build Active Operations List
            var operations = new List<MissionOperation>();
            foreach (var dl in activeDownloads.Take(5)) 
            {
                var globalId = dl.GlobalId;
                operations.Add(new MissionOperation
                {
                    Id = globalId,
                    Type = SLSKDONET.Models.OperationType.Download,
                    Title = $"{dl.Model.Artist} - {dl.Model.Title}",
                    Subtitle = dl.State.ToString(),
                    Progress = dl.Progress / 100.0,
                    StatusText = $"{dl.Progress:F0}%",
                    CanCancel = dl.IsActive,
                    IsActive = dl.IsActive,
                    SpeedDisplay = NumFormat.Speed(dl.CurrentSpeed),
                    // Pause/Cancel buttons on this row previously bound through an always-null
                    // Track reference (DownloadContext has no ViewModel/commands of its own) —
                    // wire them directly to the real DownloadManager methods keyed by GlobalId.
                    PauseCommand = new Views.RelayCommand(() => _ = _downloadManager.PauseTrackAsync(globalId)),
                    CancelCommand = new Views.RelayCommand(() => _downloadManager.CancelTrack(globalId))
                });
            }

            var activeSearchCount = _searchOrchestrator.GetActiveSearchCount();
            if (activeSearchCount > 0)
            {
                operations.Add(new MissionOperation
                {
                    Type = SLSKDONET.Models.OperationType.Search,
                    Title = $"Searching ({activeSearchCount} active)",
                    Subtitle = $"{activeSearchCount} active queries",
                    Progress = 0.5,
                    StatusText = "In progress..."
                });
            }
            
            // Add Analysis Operations removed

            // Resilience Log
            var resilienceLog = new List<string>();
            if ((_cachedHealth.RecoveredCount) > 0)
            {
                resilienceLog.Add($"✅ Recovered {_cachedHealth.RecoveredCount} files");
            }
            if (_cachedZombieCount > 0)
            {
                resilienceLog.Add($"🧟 {_cachedZombieCount} zombie processes detected");
            }

            return new DashboardSnapshot
            {
                CapturedAt = DateTime.UtcNow,
                SystemHealth = health,
                ActiveDownloads = downloadCount,
                DeadLetterCount = _cachedHealth.DeadLetterCount,
                RecoveredFileCount = _cachedHealth.RecoveredCount,
                ZombieProcessCount = _cachedZombieCount,
                ActiveOperations = operations,
                ResilienceLog = resilienceLog,
                CurrentCpuLoad = SampleCpuLoad(),
                Topology = SystemInfoHelper.Topology,
                LibraryHealth = _cachedLibraryHealth,
                AvailableFreeSpaceBytes = _cachedFreeSpace,
                IsSpotifyAuthenticated = _spotifyAuth.IsAuthenticated
            };
        }

        private int GetZombieProcessCount()
        {
            Process[]? ffmpegs = null;
            try
            {
                ffmpegs = Process.GetProcessesByName("ffmpeg");
                var activeConversions = _downloadManager.ActiveDownloads.Count(d => d.State == PlaylistTrackState.Downloading);

                if (ffmpegs.Length > activeConversions)
                {
                    return ffmpegs.Length - activeConversions;
                }
                return 0;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to inspect running ffmpeg processes");
                return 0;
            }
            finally
            {
                if (ffmpegs is not null)
                {
                    foreach (var p in ffmpegs)
                        p.Dispose();
                }
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            _cts.Dispose();
        }
    }
}
