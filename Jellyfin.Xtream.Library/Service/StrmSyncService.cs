// Copyright (C) 2024  Roland Breitschaft

// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU General Public License for more details.

// You should have received a copy of the GNU General Public License
// along with this program.  If not, see <https://www.gnu.org/licenses/>.

// CS0618: Legacy PluginConfiguration fields are still read here; Phase 4 migrates all usages to ProviderConfig.
#pragma warning disable CS0618

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Xtream.Library.Client;
using Jellyfin.Xtream.Library.Client.Models;
using Jellyfin.Xtream.Library.Service.Models;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// Service responsible for syncing Xtream content to STRM files.
/// </summary>
public partial class StrmSyncService
{
    /// <summary>
    /// Maximum filename byte length for a single path component.
    /// Linux ext4/xfs cap at 255 bytes (NAME_MAX). Windows/macOS limits are larger but counted in UTF-16
    /// code units, so 255 bytes is the safe ceiling for cross-platform STRM file names.
    /// </summary>
    internal const int MaxFileNameBytes = 255;

    // How many trailing path parts identify an item regardless of the category folder above it:
    // "<movie folder>/<file>.strm" and "<show folder>/<season folder>/<file>.strm".
    private const int MovieItemPathDepth = 2;
    private const int EpisodeItemPathDepth = 3;

    /// <summary>Time allowed to open a connection to an artwork host.</summary>
    internal static readonly TimeSpan ArtworkConnectTimeout = TimeSpan.FromSeconds(3);

    /// <summary>Time allowed for one whole artwork download.</summary>
    internal static readonly TimeSpan ArtworkTotalTimeout = TimeSpan.FromSeconds(15);

    // Static HttpClient is intentional for connection pooling and efficient socket usage.
    // For image downloads, we don't need per-request configuration, and a shared client
    // improves performance by reusing TCP connections. A default User-Agent is set below.
    private static readonly HttpClient ImageHttpClient = CreateImageHttpClient();

    /// <summary>The longest provider title read when building a file name, in characters.</summary>
    internal const int MaxTitleLength = 500;

    /// <summary>The largest artwork file downloaded, in bytes.</summary>
    internal const int MaxImageBytes = 20 * 1024 * 1024;

    private readonly IXtreamClient _client;
    private readonly IDispatcharrClient _dispatcharrClient;
    private readonly ILibraryManager _libraryManager;
    private readonly IMetadataLookupService _metadataLookup;
    private readonly SnapshotService _snapshotService;
    private readonly LiveTvService _liveTvService;
    private readonly IServerApplicationPaths _appPaths;
    private readonly ILogger<StrmSyncService> _logger;
    private readonly object _ctsLock = new();
    private readonly List<SyncResult> _syncHistory = new();
    private readonly object _syncHistoryLock = new();
    private bool _historyLoaded;
    private CancellationTokenSource? _currentSyncCts;
    private volatile bool _syncSuppressed;
    private int _syncActive;

    // One per sync, so a host skipped for failing is tried again on the next run.
    private ArtworkHostBreaker _artworkBreaker = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="StrmSyncService"/> class.
    /// </summary>
    /// <param name="client">The Xtream API client.</param>
    /// <param name="dispatcharrClient">The Dispatcharr REST API client.</param>
    /// <param name="libraryManager">The Jellyfin library manager.</param>
    /// <param name="metadataLookup">The metadata lookup service.</param>
    /// <param name="snapshotService">The snapshot persistence service.</param>
    /// <param name="liveTvService">The Live TV service (used to refresh channels at the end of sync).</param>
    /// <param name="appPaths">The application paths service.</param>
    /// <param name="logger">The logger instance.</param>
    public StrmSyncService(
        IXtreamClient client,
        IDispatcharrClient dispatcharrClient,
        ILibraryManager libraryManager,
        IMetadataLookupService metadataLookup,
        SnapshotService snapshotService,
        LiveTvService liveTvService,
        IServerApplicationPaths appPaths,
        ILogger<StrmSyncService> logger)
    {
        _client = client;
        _dispatcharrClient = dispatcharrClient;
        _libraryManager = libraryManager;
        _metadataLookup = metadataLookup;
        _snapshotService = snapshotService;
        _liveTvService = liveTvService;
        _appPaths = appPaths;
        _logger = logger;

        // Restore LastSyncResult from disk so the dashboard shows
        // the most recent sync result immediately after restart.
        lock (_syncHistoryLock)
        {
            EnsureHistoryLoaded();
        }
    }

    /// <summary>
    /// Gets the comparer for STRM paths claimed during a sync run. Linux filesystems are case-sensitive,
    /// Windows and macOS default to case-insensitive, and the collision guard is only correct when
    /// it agrees with the filesystem underneath it. Exposed to the tests so they can assert the
    /// behaviour their host actually produces rather than hard-coding one platform's answer.
    /// </summary>
    internal static StringComparer PathClaimComparer =>
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    /// <summary>
    /// Gets the result of the last sync operation.
    /// </summary>
    public SyncResult? LastSyncResult { get; private set; }

    /// <summary>
    /// Gets the current sync progress.
    /// </summary>
    public SyncProgress CurrentProgress { get; } = new SyncProgress();

    /// <summary>
    /// Gets a value indicating whether a sync is running or about to start.
    /// </summary>
    public bool IsSyncActive => Volatile.Read(ref _syncActive) != 0 || CurrentProgress.IsRunning;

    private string SyncHistoryPath => Path.Combine(_appPaths.DataPath, "xtream-library", "sync_history.json");

    /// <summary>
    /// Gets the list of failed items from the last sync that can be retried.
    /// </summary>
    public IReadOnlyList<FailedItem> FailedItems => LastSyncResult?.FailedItems ?? Array.Empty<FailedItem>();

    /// <summary>
    /// Gets the sync history (last 10 results, most recent first).
    /// </summary>
    public IReadOnlyList<SyncResult> SyncHistory
    {
        get
        {
            lock (_syncHistoryLock)
            {
                EnsureHistoryLoaded();
                return _syncHistory.ToList();
            }
        }
    }

    /// <summary>
    /// Cancels the currently running sync operation, if any.
    /// </summary>
    /// <returns>True if a sync was cancelled, false if no sync was running.</returns>
    public bool CancelSync()
    {
        lock (_ctsLock)
        {
            if (_currentSyncCts != null && !_currentSyncCts.IsCancellationRequested && CurrentProgress.IsRunning)
            {
                _logger.LogInformation("Cancelling sync operation...");
                _currentSyncCts.Cancel();
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Suppresses all scheduled/automatic sync operations until a manual sync is triggered.
    /// Used by CleanLibraries to prevent the scheduler from repopulating content.
    /// </summary>
    public void SuppressSync()
    {
        _syncSuppressed = true;
        _logger.LogInformation("Sync suppressed until manually triggered");
    }

    /// <summary>
    /// Clears sync suppression, allowing syncs to run again.
    /// Called when user manually triggers a sync.
    /// </summary>
    public void ClearSuppression()
    {
        if (_syncSuppressed)
        {
            _syncSuppressed = false;
            _logger.LogInformation("Sync suppression cleared");
        }
    }

    /// <summary>
    /// Retries the failed items of the last sync by running a sync. Failed items are left out of
    /// the snapshot, so the next sync treats them as new and handles them exactly like any other
    /// item: right extension, folder mapping, TMDB grouping and NFO. A separate retry path wrote
    /// them differently and drifted from the sync.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The sync result.</returns>
    public Task<SyncResult> RetryFailedAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Retrying {Count} failed items with a sync", FailedItems.Count);
        return SyncAsync(cancellationToken);
    }

    /// <summary>
    /// Gets advanced movie metadata (plot, rating, genre, etc). When Dispatcharr Mode is on,
    /// tries Dispatcharr's own provider-info endpoint first - same 24h-refresh-if-stale
    /// behaviour as the classic Xtream call, but without the Xtream-compatibility layer's
    /// round trip. Falls back to the classic call if Dispatcharr Mode is off, or if the
    /// Dispatcharr call fails (older Dispatcharr instance, transient error, etc).
    /// </summary>
    /// <param name="provider">The provider config, used for EffectiveDispatcharrBaseUrl.</param>
    /// <param name="connectionInfo">Connection info for the classic Xtream fallback call.</param>
    /// <param name="enableDispatcharrMode">Whether Dispatcharr Mode is on for this provider.</param>
    /// <param name="streamId">The movie's Xtream/Dispatcharr stream ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The movie's advanced info, or null if both sources failed.</returns>
    internal async Task<VodInfoResponse?> GetMovieAdvancedInfoAsync(
        ProviderConfig provider,
        ConnectionInfo connectionInfo,
        bool enableDispatcharrMode,
        int streamId,
        CancellationToken cancellationToken)
    {
        if (enableDispatcharrMode)
        {
            var restInfo = await _dispatcharrClient.GetMovieProviderInfoAsync(provider.EffectiveDispatcharrBaseUrl, streamId, cancellationToken).ConfigureAwait(false);
            if (restInfo != null)
            {
                return restInfo;
            }
        }

        return await _client.GetVodInfoAsync(connectionInfo, streamId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Performs a full sync of all content from all configured Xtream providers.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The aggregated sync result across all providers.</returns>
    public async Task<SyncResult> SyncAsync(CancellationToken cancellationToken)
    {
        // One sync at a time, whoever starts it: the Sync and Retry buttons, a double click, or
        // the scheduled task. The buttons check CurrentProgress.IsRunning first, but that is set
        // a little way into the sync, so two requests close together could both get through.
        if (Interlocked.CompareExchange(ref _syncActive, 1, 0) != 0)
        {
            _logger.LogInformation("A sync is already running; not starting another");
            return new SyncResult { StartTime = DateTime.UtcNow, EndTime = DateTime.UtcNow, Error = "A sync is already in progress." };
        }

        try
        {
            return await SyncOnceAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _syncActive, 0);
        }
    }

    private async Task<SyncResult> SyncOnceAsync(CancellationToken cancellationToken)
    {
        var config = Plugin.Instance.Configuration;
        config.Validate();
        var globalResult = new SyncResult { StartTime = DateTime.UtcNow };
        _artworkBreaker = new ArtworkHostBreaker();

        // STRM paths written during this run, shared across every provider. Providers are allowed
        // to share a LibraryPath (PluginConfiguration only records HasDuplicateLibraryPaths, it
        // does not refuse the config), so a per-provider set would let the second provider
        // overwrite the first one's file with nothing counted.
        //
        // The comparer has to follow the filesystem, because neither choice is safe on both.
        // Case-sensitively, "The Matrix" and "THE MATRIX" are two real paths and folding them
        // would refuse a legitimate write. Case-insensitively they are one file, and not folding
        // them would hand out two claims and let the second silently overwrite the first, which
        // is the exact bug this guard exists to stop.
        var claimedPaths = new ConcurrentDictionary<string, byte>(PathClaimComparer);

        // Check if sync is suppressed (e.g., after CleanLibraries)
        if (_syncSuppressed)
        {
            _logger.LogInformation("Sync suppressed (libraries were cleaned, waiting for manual sync trigger)");
            globalResult.EndTime = DateTime.UtcNow;
            globalResult.Error = "Sync suppressed — use the Sync button to resume";
            return globalResult;
        }

        // Create linked cancellation token source for cancel support
        CancellationToken linkedToken;
        lock (_ctsLock)
        {
            _currentSyncCts?.Dispose();
            _currentSyncCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linkedToken = _currentSyncCts.Token;
        }

        // Initialize progress tracking
        CurrentProgress.IsRunning = true;
        CurrentProgress.StartTime = DateTime.UtcNow;
        CurrentProgress.Phase = "Initializing";
        CurrentProgress.CurrentItem = string.Empty;
        CurrentProgress.TotalCategories = 0;
        CurrentProgress.CategoriesProcessed = 0;
        CurrentProgress.TotalItems = 0;
        CurrentProgress.ItemsProcessed = 0;
        CurrentProgress.MoviesCreated = 0;
        CurrentProgress.MoviesUpdated = 0;
        CurrentProgress.EpisodesCreated = 0;
        CurrentProgress.EpisodesUpdated = 0;
        CurrentProgress.ChannelsCreated = 0;
        CurrentProgress.ChannelsUpdated = 0;
        CurrentProgress.LiveTvPhase = string.Empty;

        // Warn if any two enabled providers share the same LibraryPath
        var duplicatePaths = config.Providers
            .Where(p => p.IsEnabled && !string.IsNullOrEmpty(p.EffectiveLibraryPath))
            .GroupBy(p => p.EffectiveLibraryPath, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToList();
        foreach (var path in duplicatePaths)
        {
            _logger.LogWarning("Multiple providers share the same LibraryPath '{Path}' — this may cause orphan deletion conflicts", path);
        }

        var enabledProviders = config.Providers
            .Select((p, i) => (providerIndex: i, provider: p))
            .Where(x => x.provider.IsEnabled && !string.IsNullOrEmpty(x.provider.BaseUrl) && !string.IsNullOrEmpty(x.provider.Username))
            .ToList();

        if (enabledProviders.Count == 0)
        {
            _logger.LogWarning("No enabled providers configured with valid credentials, skipping sync");
            globalResult.Error = "No providers configured";
            globalResult.EndTime = DateTime.UtcNow;
            CurrentProgress.IsRunning = false;
            return globalResult;
        }

        try
        {
            for (int i = 0; i < enabledProviders.Count; i++)
            {
                linkedToken.ThrowIfCancellationRequested();
                var (providerIndex, provider) = enabledProviders[i];
                if (enabledProviders.Count > 1)
                {
                    CurrentProgress.Phase = $"Provider {i + 1}/{enabledProviders.Count}: {provider.Name}";
                }

                var providerResult = await SyncProviderAsync(providerIndex, provider, claimedPaths, linkedToken).ConfigureAwait(false);
                MergeResult(globalResult, providerResult);
            }

            await RefreshLiveTvChannelsAsync(config, globalResult, linkedToken).ConfigureAwait(false);

            globalResult.EndTime = DateTime.UtcNow;
            globalResult.Success = true;

            _logger.LogInformation(
                "All providers synced: Movies({MoviesCreated} added, {MoviesUpdated} updated, {MoviesSkipped} skipped, {MoviesDeleted} deleted), Series({SeriesCreated} added, {SeriesSkipped} skipped), Episodes({EpisodesCreated} added, {EpisodesUpdated} updated, {EpisodesSkipped} skipped, {EpisodesDeleted} deleted), Channels({ChannelsCreated} added, {ChannelsUpdated} updated, {ChannelsSkipped} skipped, {ChannelsDeleted} deleted)",
                globalResult.MoviesCreated,
                globalResult.MoviesUpdated,
                globalResult.MoviesSkipped,
                globalResult.MoviesDeleted,
                globalResult.SeriesCreated,
                globalResult.SeriesSkipped,
                globalResult.EpisodesCreated,
                globalResult.EpisodesUpdated,
                globalResult.EpisodesSkipped,
                globalResult.EpisodesDeleted,
                globalResult.ChannelsCreated,
                globalResult.ChannelsUpdated,
                globalResult.ChannelsSkipped,
                globalResult.ChannelsDeleted);

            if (globalResult.OrphanCleanupSkipped)
            {
                // Restated at the end of the run so it sits next to the completion line rather
                // than thousands of per-item entries earlier in the log.
                //
                // The two reasons get different advice on purpose. Telling someone to raise the
                // safety threshold is right when a provider glitch tripped it, and is the worst
                // possible advice when the block was an empty category selection: raising it would
                // let the next sync delete the library this guard just saved (GitHub #78).
                if (globalResult.OrphanCleanupBlockedByEmptySelection)
                {
                    _logger.LogWarning(
                        "Sync finished with orphan cleanup blocked: {Total} orphaned STRM files ({Movies} movies, {Episodes} episodes) were left on disk because a category selection resolves to nothing, so the sync had nothing to compare them against. Check the folder configuration - in Multiple folder mode only categories assigned to a folder are synced. Do not raise Orphan Safety Threshold to work around this.",
                        globalResult.OrphansSkipped,
                        globalResult.MovieOrphansSkipped,
                        globalResult.EpisodeOrphansSkipped);
                }
                else
                {
                    _logger.LogWarning(
                        "Sync finished with orphan cleanup blocked: {Total} orphaned STRM files ({Movies} movies, {Episodes} episodes) were left on disk because the deletion ratio exceeded the {Threshold:P0} safety threshold. Raise Orphan Safety Threshold in the plugin settings if the provider change was intentional.",
                        globalResult.OrphansSkipped,
                        globalResult.MovieOrphansSkipped,
                        globalResult.EpisodeOrphansSkipped,
                        globalResult.OrphanSafetyThresholdApplied);
                }
            }

            // Flush metadata cache to disk
            if (config.EnableMetadataLookup)
            {
                await _metadataLookup.FlushCacheAsync().ConfigureAwait(false);
            }

            // Trigger library scan if enabled (off by default - file monitor handles changes automatically)
            if (config.TriggerLibraryScan && (globalResult.MoviesCreated > 0 || globalResult.MoviesUpdated > 0 || globalResult.EpisodesCreated > 0 || globalResult.EpisodesUpdated > 0 || globalResult.FilesDeleted > 0))
            {
                _logger.LogWarning("Triggering full Jellyfin library scan ({Movies} movies, {Episodes} episodes created, {MoviesUpdated} movies, {EpisodesUpdated} episodes updated, {Deleted} deleted). This may use significant memory with large libraries. Consider disabling this option and relying on Jellyfin's file monitor instead.", globalResult.MoviesCreated, globalResult.EpisodesCreated, globalResult.MoviesUpdated, globalResult.EpisodesUpdated, globalResult.FilesDeleted);
                await TriggerLibraryScanAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Sync was cancelled");
            globalResult.Error = "Sync was cancelled by user";
            globalResult.EndTime = DateTime.UtcNow;
            globalResult.Success = false;
            CurrentProgress.Phase = "Cancelled";
        }
        catch (OutOfMemoryException ex)
        {
            _logger.LogError(ex, "Sync failed due to out of memory - try reducing Category Batch Size");
            globalResult.Error = "Out of memory - reduce Category Batch Size in settings (current batches may be too large for available memory)";
            globalResult.EndTime = DateTime.UtcNow;
            globalResult.Success = false;
            CurrentProgress.Phase = "Failed - Out of Memory";
        }
        catch (ObjectDisposedException ex)
        {
            _logger.LogError(ex, "Sync failed - server may have restarted due to memory pressure");
            globalResult.Error = "Server restarted during sync - possible memory issue. Try reducing Category Batch Size.";
            globalResult.EndTime = DateTime.UtcNow;
            globalResult.Success = false;
            CurrentProgress.Phase = "Failed - Server Restarted";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Sync failed with error");
            globalResult.Error = ex.Message;
            globalResult.EndTime = DateTime.UtcNow;
            globalResult.Success = false;
        }
        finally
        {
            // Ensure cache is flushed even on error
            try
            {
                await _metadataLookup.FlushCacheAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to flush metadata cache");
            }

            CurrentProgress.IsRunning = false;
            if (CurrentProgress.Phase != "Cancelled")
            {
                CurrentProgress.Phase = "Complete";
            }

            // Clean up the CTS
            lock (_ctsLock)
            {
                _currentSyncCts?.Dispose();
                _currentSyncCts = null;
            }
        }

        LastSyncResult = globalResult;
        RecordSyncHistory(globalResult);
        return globalResult;
    }

    /// <summary>
    /// Refreshes the Live TV channel set, computes a delta vs the persisted snapshot, and
    /// attaches the counts to <paramref name="globalResult"/>. Failures are logged but never
    /// abort the sync - VOD/Series already succeeded by this point and a Live TV miss should
    /// not nuke that result.
    /// </summary>
    /// <param name="config">Plugin configuration (Live TV refresh is skipped when disabled).</param>
    /// <param name="globalResult">The current sync result to augment with channel counts.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes when the refresh has run (or been skipped).</returns>
    private async Task RefreshLiveTvChannelsAsync(
        PluginConfiguration config,
        SyncResult globalResult,
        CancellationToken cancellationToken)
    {
        if (!config.EnableLiveTv)
        {
            return;
        }

        CurrentProgress.LiveTvPhase = "Refreshing Live TV channels";

        try
        {
            var delta = await _liveTvService.RefreshChannelsAsync(cancellationToken).ConfigureAwait(false);

            globalResult.ChannelsCreated = delta.AddedCount;
            globalResult.ChannelsUpdated = delta.UpdatedCount;
            globalResult.ChannelsDeleted = delta.RemovedCount;
            globalResult.ChannelsSkipped = delta.UnchangedCount;

            CurrentProgress.ChannelsCreated = delta.AddedCount;
            CurrentProgress.ChannelsUpdated = delta.UpdatedCount;
            CurrentProgress.LiveTvPhase = string.Empty;
        }
        catch (OperationCanceledException)
        {
            // Let the outer SyncAsync handler deal with cancellation.
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Live TV channel refresh failed");
            CurrentProgress.LiveTvPhase = "Live TV refresh failed";

            var liveTvError = "Live TV refresh failed: " + ex.Message;
            globalResult.Error = string.IsNullOrEmpty(globalResult.Error)
                ? liveTvError
                : globalResult.Error + "; " + liveTvError;
        }
    }

    /// <summary>
    /// Syncs content from a single Xtream provider to its configured library path.
    /// </summary>
    /// <param name="providerIndex">Zero-based index of this provider in the Providers list.</param>
    /// <param name="provider">The provider configuration.</param>
    /// <param name="claimedPaths">File paths already written during this sync run, shared across providers.
/// Covers STRM files and the NFO next to them: both are written from the parallel movie and episode
/// loops, and both can be targeted by more than one stream (GitHub #80, #90).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The sync result for this provider.</returns>
#pragma warning disable CA5351
    private async Task<SyncResult> SyncProviderAsync(
        int providerIndex,
        ProviderConfig provider,
        ConcurrentDictionary<string, byte> claimedPaths,
        CancellationToken cancellationToken)
    {
        var result = new SyncResult { StartTime = DateTime.UtcNow };

        // Configure rate limiting settings
        _client.RequestDelayMs = provider.RequestDelayMs;
        _client.MaxRetries = provider.MaxRetries;
        _client.RetryDelayMs = provider.RetryDelayMs;
        _client.Timeout = TimeSpan.FromSeconds(provider.TimeoutSeconds);

        // Snapshot directory isolation. Shared with the regroup action, which has to find the
        // same snapshot this sync wrote.
        var providerKey = SnapshotService.BuildProviderKey(providerIndex, provider.BaseUrl);

        // Load previous snapshot for incremental sync
        ContentSnapshot? previousSnapshot = null;
        ContentSnapshot? hintSnapshot = null;
        bool isIncrementalSync = false;

        // Also loaded when only orphan cleanup is on: it is how a category the provider did not
        // list this run keeps its items (GitHub #171). That use alone changes nothing else here.
        ContentSnapshot? categorySnapshot = null;
        if (UsesSnapshot(provider))
        {
            CurrentProgress.Phase = "Loading snapshot";
            var loadedSnapshot = await _snapshotService.LoadLatestSnapshotAsync(providerKey, cancellationToken).ConfigureAwait(false);
            categorySnapshot = loadedSnapshot;
            if (!provider.EnableIncrementalSync && !provider.GroupMoviesByTmdbId)
            {
                loadedSnapshot = null;
            }

            // Keep raw snapshot as hint for smart-skip optimization (even during full sync). It is
            // also the grouping map, which is why it is loaded even with incremental sync off: a
            // full run that started from nothing would scatter a group that already exists on disk
            // and then leave the old folder behind as an orphan (codex review).
            hintSnapshot = loadedSnapshot;
            previousSnapshot = provider.EnableIncrementalSync ? loadedSnapshot : null;

            if (previousSnapshot != null)
            {
                // Force full sync if provider URL changed
                if (!string.Equals(previousSnapshot.ProviderUrl, provider.BaseUrl, StringComparison.Ordinal))
                {
                    _logger.LogInformation("Provider URL changed ({Old} -> {New}), forcing full sync", previousSnapshot.ProviderUrl, provider.BaseUrl);
                    previousSnapshot = null;
                }

                // Force full sync if the login changed: every STRM URL carries it, and an incremental
                // run would leave the unchanged items pointing at the old one.
                if (previousSnapshot != null && LoginChanged(provider, previousSnapshot))
                {
                    _logger.LogInformation("Provider login changed, forcing full sync so every STRM file gets the new one");
                    previousSnapshot = null;
                }

                // Force full sync if folder structure config changed
                if (previousSnapshot != null)
                {
                    var currentFingerprint = SnapshotService.CalculateConfigFingerprint(provider, Plugin.Instance.Configuration.EnableMetadataLookup);
                    if (!string.IsNullOrEmpty(previousSnapshot.ConfigFingerprint) &&
                        !string.Equals(previousSnapshot.ConfigFingerprint, currentFingerprint, StringComparison.Ordinal))
                    {
                        _logger.LogInformation("Configuration changed (folder mode, categories, or metadata settings), forcing full sync");
                        previousSnapshot = null;
                    }
                }

                // Force full sync if snapshot is too old
                if (previousSnapshot != null)
                {
                    var daysSinceSnapshot = (DateTime.UtcNow - previousSnapshot.CreatedAt).TotalDays;
                    if (daysSinceSnapshot >= provider.FullSyncIntervalDays)
                    {
                        _logger.LogInformation("Snapshot is {Days:F1} days old (threshold: {Threshold} days), forcing full sync", daysSinceSnapshot, provider.FullSyncIntervalDays);
                        previousSnapshot = null;
                    }
                }
            }

            isIncrementalSync = previousSnapshot != null;
        }

        _logger.LogInformation(
            "Starting {SyncType} Xtream library sync to {LibraryPath} (requestDelay={DelayMs}ms, maxRetries={MaxRetries})",
            isIncrementalSync ? "incremental" : "full",
            provider.LibraryPath,
            provider.RequestDelayMs,
            provider.MaxRetries);

        var existingStrmFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Track all collected content for snapshot building
        var allCollectedMovies = new ConcurrentBag<StreamInfo>();
        var allCollectedSeries = new ConcurrentBag<Series>();
        var allSeriesInfoDict = new ConcurrentDictionary<int, SeriesStreamInfo>();

        // What each stream resolved to on disk this run (GitHub #88). Recorded into the snapshot at
        // the end so a later sync can group by metadata id without re-deriving it from folder names.
        // Nothing reads it yet.
        var movieIdentities = new ConcurrentDictionary<int, ItemIdentity>();
        var seriesIdentities = new ConcurrentDictionary<int, ItemIdentity>();

        // Ensure base directories exist
        string moviesPath = Path.Combine(provider.LibraryPath, "Movies");
        string seriesPath = Path.Combine(provider.LibraryPath, "Series");

        Directory.CreateDirectory(moviesPath);
        Directory.CreateDirectory(seriesPath);

        // Collect existing STRM files for orphan cleanup
        if (provider.CleanupOrphans)
        {
            if (provider.SyncMovies)
            {
                CollectExistingStrmFiles(moviesPath, existingStrmFiles);
            }

            if (provider.SyncSeries)
            {
                CollectExistingStrmFiles(seriesPath, existingStrmFiles);
            }
        }

        var syncedFiles = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);

        // Movie files the movie sync removed because a label change renamed them. They are gone
        // before orphan cleanup runs, so they must not count as orphans there.
        var supersededFiles = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);

        // Which stream holds each movie folder's primary STRM and which sit next to it under
        // "<name> - <stream id>.strm". Filled by the movie sync, settled once the last category
        // batch is in, and consulted again after orphan cleanup for promotions.
        var movieOwners = CreateOwnerResolver(provider);
        var roleLedger = new MovieRoleLedger(
            path => movieOwners.OwnerOf(ReadStrmUrl(path)),
            (folder, plainFileName, streamId) => AlternativePath(folder, plainFileName, streamId, movieOwners),
            (path, ex) => _logger.LogWarning(ex, "Could not rewrite movie STRM {Path}; it keeps its old URL until a later sync retries", path));

        // Movie files orphan cleanup deleted this run, with the stream each one's URL named before
        // it went. Stays empty when cleanup is off or blocked, which is what keeps promotion from
        // running then.
        var deletedMovieFiles = new Dictionary<string, int?>(StringComparer.OrdinalIgnoreCase);

        // Categories the provider did not answer for this run, and what was kept because of them
        // (GitHub #171).
        var unread = new UnreadCategories { PreviousSnapshot = categorySnapshot };

        // Sync Movies and Series - run concurrently when parallelism > 1,
        // sequentially when parallelism <= 1 to respect strict rate limits
        bool runConcurrently = provider.SyncParallelism > 1;
        CurrentProgress.Phase = isIncrementalSync ? "Incremental Sync: Movies + Series" : "Syncing Movies + Series";

        if (runConcurrently)
        {
            var syncTasks = new List<Task>();
            if (provider.SyncMovies)
            {
                syncTasks.Add(Task.Run(
                    async () =>
                    {
                        _logger.LogInformation("Syncing movies/VOD content...");
                        await SyncMoviesAsync(
                            provider,
                            moviesPath,
                            syncedFiles,
                            claimedPaths,
                            result,
                            previousSnapshot,
                            allCollectedMovies,
                            movieIdentities,
                            hintSnapshot,
                            roleLedger,
                            unread,
                            supersededFiles,
                            cancellationToken).ConfigureAwait(false);
                    },
                    cancellationToken));
            }

            if (provider.SyncSeries)
            {
                syncTasks.Add(Task.Run(
                    async () =>
                    {
                        _logger.LogInformation("Syncing series content...");
                        await SyncSeriesAsync(
                            provider,
                            seriesPath,
                            claimedPaths,
                            syncedFiles,
                            result,
                            previousSnapshot,
                            hintSnapshot,
                            allCollectedSeries,
                            allSeriesInfoDict,
                            seriesIdentities,
                            unread,
                            cancellationToken).ConfigureAwait(false);
                    },
                    cancellationToken));
            }

            await Task.WhenAll(syncTasks).ConfigureAwait(false);
        }
        else
        {
            // Sequential sync to ensure only 1 API request at a time
            if (provider.SyncMovies)
            {
                _logger.LogInformation("Syncing movies/VOD content (sequential mode)...");
                await SyncMoviesAsync(
                    provider,
                    moviesPath,
                    syncedFiles,
                    claimedPaths,
                    result,
                    previousSnapshot,
                    allCollectedMovies,
                    movieIdentities,
                    hintSnapshot,
                    roleLedger,
                    unread,
                    supersededFiles,
                    cancellationToken).ConfigureAwait(false);
            }

            if (provider.SyncSeries)
            {
                _logger.LogInformation("Syncing series content (sequential mode)...");
                await SyncSeriesAsync(
                    provider,
                    seriesPath,
                    claimedPaths,
                    syncedFiles,
                    result,
                    previousSnapshot,
                    hintSnapshot,
                    allCollectedSeries,
                    allSeriesInfoDict,
                    seriesIdentities,
                    unread,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        // Clear concurrent sub-phases so subsequent sequential phases show via Phase
        CurrentProgress.MoviePhase = string.Empty;
        CurrentProgress.SeriesPhase = string.Empty;

        // Cleanup orphaned files - works for both full and incremental syncs because
        // incrementally-skipped items have their existing STRM paths added to syncedFiles
        if (provider.CleanupOrphans)
        {
            CurrentProgress.Phase = "Cleaning up orphans";
            CurrentProgress.CurrentItem = string.Empty;

            // A movie or episode file whose URL points at another configured provider on this path is
            // that provider's to clean up: this provider's catalogue says nothing about its stream, so
            // it is not an orphan here. Otherwise two providers on one path delete and recreate each
            // other's files on every sync, or, with a large share, the threshold blocks every cleanup
            // (episodes, GitHub #209). A file from a server no provider uses any more is still an orphan.
            var siblingOwners = SharingProviders(Plugin.Instance.Configuration.Providers, provider)
                .Where(other => !ReferenceEquals(other, provider))
                .Select(other =>
                {
                    var otherConnection = new ConnectionInfo(other.BaseUrl, other.Username, other.Password);
                    return new StrmOwnerResolver(otherConnection.BaseUrl, true, null, otherConnection.UserName);
                })
                .ToList();
            bool BelongsToSiblingProvider(string file)
            {
                if (siblingOwners.Count == 0)
                {
                    return false;
                }

                if (file.StartsWith(moviesPath, StringComparison.OrdinalIgnoreCase))
                {
                    string? movieUrl = ReadStrmUrl(file);
                    return movieOwners.OwnerOf(movieUrl) == StrmOwnerResolver.OtherProvider
                        && siblingOwners.Any(sibling => sibling.OwnerOf(movieUrl) is int owner && owner >= 0);
                }

                if (file.StartsWith(seriesPath, StringComparison.OrdinalIgnoreCase))
                {
                    string? episodeUrl = ReadStrmUrl(file);
                    // A sibling saved without an account does not sync, so it claims nothing:
                    // its host alone would keep every stale file on that host forever (CodeRabbit).
                    return !movieOwners.WroteEpisodeUrl(episodeUrl)
                        && siblingOwners.Any(sibling => !string.IsNullOrEmpty(sibling.Username) && sibling.WroteEpisodeUrl(episodeUrl));
                }

                return false;
            }

            // Files the movie sync already removed are not orphans; counted as such, a label change
            // made the whole library look gone. They stay in the count the threshold measures
            // against, which is the library as it was before this run.
            var orphanedFiles = existingStrmFiles
                .Except(supersededFiles.Keys, StringComparer.OrdinalIgnoreCase)
                .Except(syncedFiles.Keys, StringComparer.OrdinalIgnoreCase)
                .Where(f => !BelongsToSiblingProvider(f))
                .ToList();

            // Protection: Check if deletion would exceed safety threshold (provider glitch protection)
            double safetyThreshold = provider.OrphanSafetyThreshold;
            int orphanedMovies = orphanedFiles.Count(f => f.StartsWith(moviesPath, StringComparison.OrdinalIgnoreCase));
            int orphanedEpisodes = orphanedFiles.Count(f => f.StartsWith(seriesPath, StringComparison.OrdinalIgnoreCase));
            int existingMovieCount = existingStrmFiles.Count(f => f.StartsWith(moviesPath, StringComparison.OrdinalIgnoreCase));
            int existingEpisodeCount = existingStrmFiles.Count(f => f.StartsWith(seriesPath, StringComparison.OrdinalIgnoreCase));

            double movieDeletionRatio = existingMovieCount > 0 ? (double)orphanedMovies / existingMovieCount : 0;
            double episodeDeletionRatio = existingEpisodeCount > 0 ? (double)orphanedEpisodes / existingEpisodeCount : 0;

            // A folder layout change (Multiple to Single, or a mapping removed) writes every moved
            // item to its new place and leaves the old file behind as an orphan. On any real
            // library that is far over the threshold, so the cleanup refused, every item stayed in
            // the library twice, and the ratio never came down again. Such an orphan is a copy,
            // not a loss: same folder and file name, only the category folder above it changed,
            // and this run wrote the same stream there. Remove those regardless of the threshold
            // and hold only the rest to it. A provider renaming titles also moves every item, but
            // to a new folder name, so the threshold still guards the originals then. Checked only
            // when the threshold would otherwise block.
            var relocatedMovies = existingMovieCount > 10 && movieDeletionRatio > safetyThreshold
                ? FindRelocatedOrphans(
                    orphanedFiles.Where(f => f.StartsWith(moviesPath, StringComparison.OrdinalIgnoreCase)),
                    syncedFiles.Keys.Where(f => f.StartsWith(moviesPath, StringComparison.OrdinalIgnoreCase)),
                    MovieItemPathDepth,
                    cancellationToken)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var relocatedEpisodes = existingEpisodeCount > 10 && episodeDeletionRatio > safetyThreshold
                ? FindRelocatedOrphans(
                    orphanedFiles.Where(f => f.StartsWith(seriesPath, StringComparison.OrdinalIgnoreCase)),
                    syncedFiles.Keys.Where(f => f.StartsWith(seriesPath, StringComparison.OrdinalIgnoreCase)),
                    EpisodeItemPathDepth,
                    cancellationToken)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            orphanedMovies -= relocatedMovies.Count;
            orphanedEpisodes -= relocatedEpisodes.Count;
            movieDeletionRatio = existingMovieCount > 0 ? (double)orphanedMovies / existingMovieCount : 0;
            episodeDeletionRatio = existingEpisodeCount > 0 ? (double)orphanedEpisodes / existingEpisodeCount : 0;

            // Protection: a selection that resolves to nothing syncs no files, which would make
            // the entire existing library an orphan. That is a misconfiguration to be corrected,
            // not a deletion to be carried out - and it is reachable by upgrading into the #78 fix
            // with a Multiple folder mode config that assigns no categories. The safety threshold
            // above would normally catch it, but not for a provider set to 100%.
            // The "> 0" conjuncts matter: with nothing on disk yet there is nothing to protect and
            // the warning would be noise on every sync.
            bool skipMovieForEmptySelection = orphanedMovies + relocatedMovies.Count > 0 && ResolveCategorySelection(
                provider.MovieFolderMode,
                provider.MovieFolderMappings,
                provider.SelectedVodCategoryIds,
                provider.MovieCategoriesMode).SyncsNothing;
            bool skipEpisodeForEmptySelection = orphanedEpisodes + relocatedEpisodes.Count > 0 && ResolveCategorySelection(
                provider.SeriesFolderMode,
                provider.SeriesFolderMappings,
                provider.SelectedSeriesCategoryIds,
                provider.SeriesCategoriesMode).SyncsNothing;

            bool skipMovieForThreshold = existingMovieCount > 10 && movieDeletionRatio > safetyThreshold;
            bool skipEpisodeForThreshold = existingEpisodeCount > 10 && episodeDeletionRatio > safetyThreshold;

            bool skipMovieCleanup = skipMovieForEmptySelection || skipMovieForThreshold;
            bool skipEpisodeCleanup = skipEpisodeForEmptySelection || skipEpisodeForThreshold;

            if (skipMovieCleanup)
            {
                // Record the counts as well as logging them, whichever reason blocked the cleanup.
                // Before this the numbers existed only as locals at the moment of the decision, so
                // a run that refused to delete half the library reported Success/0 deleted/0 errors
                // - identical to a clean run, and the only trace was one log line that scrolls away
                // (GitHub #77). The reason decides the wording below, never whether it is reported.
                result.MovieOrphansSkipped += orphanedMovies;
                result.MovieOrphansExamined += existingMovieCount;

                if (skipMovieForEmptySelection)
                {
                    _logger.LogWarning(
                        "Skipping movie orphan cleanup: the movie category selection resolves to nothing, so all {OrphanCount} existing movie files would be deleted. Fix the folder configuration first.",
                        orphanedMovies);
                }
                else
                {
                    _logger.LogWarning(
                        "Skipping movie orphan cleanup: {OrphanCount}/{ExistingCount} ({Percent:P0}) exceeds {Threshold:P0} safety threshold - possible provider issue",
                        orphanedMovies,
                        existingMovieCount,
                        movieDeletionRatio,
                        safetyThreshold);
                }
            }

            if (skipEpisodeCleanup)
            {
                result.EpisodeOrphansSkipped += orphanedEpisodes;
                result.EpisodeOrphansExamined += existingEpisodeCount;

                if (skipEpisodeForEmptySelection)
                {
                    _logger.LogWarning(
                        "Skipping episode orphan cleanup: the series category selection resolves to nothing, so all {OrphanCount} existing episode files would be deleted. Fix the folder configuration first.",
                        orphanedEpisodes);
                }
                else
                {
                    _logger.LogWarning(
                        "Skipping episode orphan cleanup: {OrphanCount}/{ExistingCount} ({Percent:P0}) exceeds {Threshold:P0} safety threshold - possible provider issue",
                        orphanedEpisodes,
                        existingEpisodeCount,
                        episodeDeletionRatio,
                        safetyThreshold);
                }
            }

            if (skipMovieForThreshold || skipEpisodeForThreshold)
            {
                // Gated on the threshold reasons alone. An empty-selection skip has no threshold
                // behind it, and recording one here would make the summary and the last-sync panel
                // quote a limit that had nothing to do with the decision.
                // One provider, one cleanup pass, so this is the only threshold this result can
                // carry. Merging several providers is where a choice has to be made.
                result.OrphanSafetyThresholdApplied = safetyThreshold;
                result.OrphanCleanupBlockedByThreshold = true;
            }

            if (skipMovieForEmptySelection || skipEpisodeForEmptySelection)
            {
                result.OrphanCleanupBlockedByEmptySelection = true;
            }

            // Filter orphans based on safety checks
            // A relocated copy is removed past the threshold, but not past an empty selection of
            // its own type: that one means the configuration is broken, not that items moved.
            int relocatedRemoved = (skipMovieForEmptySelection ? 0 : relocatedMovies.Count) +
                                   (skipEpisodeForEmptySelection ? 0 : relocatedEpisodes.Count);
            if (relocatedRemoved > 0)
            {
                result.OrphansRelocated += relocatedRemoved;
                _logger.LogInformation(
                    "Removing {Count} STRM files left in their old folder by a folder layout change, regardless of the safety threshold: this sync wrote the same streams under the new layout",
                    relocatedRemoved);
            }

            var safeOrphans = orphanedFiles
                .Where(f =>
                    (relocatedMovies.Contains(f) && !skipMovieForEmptySelection) ||
                    (relocatedEpisodes.Contains(f) && !skipEpisodeForEmptySelection) ||
                    (!(skipMovieCleanup && f.StartsWith(moviesPath, StringComparison.OrdinalIgnoreCase)) &&
                     !(skipEpisodeCleanup && f.StartsWith(seriesPath, StringComparison.OrdinalIgnoreCase))))
                .ToList();

            CurrentProgress.TotalItems = safeOrphans.Count;
            CurrentProgress.ItemsProcessed = 0;

            foreach (var orphan in safeOrphans)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    CurrentProgress.IncrementItemsProcessed();

                    // Read before the file goes: a promotion needs to know which stream held it.
                    bool movieOrphan = orphan.StartsWith(moviesPath, StringComparison.OrdinalIgnoreCase);
                    int? orphanOwner = movieOrphan ? movieOwners.OwnerOf(ReadStrmUrl(orphan)) : null;
                    File.Delete(orphan);
                    result.FilesDeleted++;

                    // Track movie vs episode deletions separately
                    if (movieOrphan)
                    {
                        result.MoviesDeleted++;
                        deletedMovieFiles[orphan] = orphanOwner;
                    }
                    else if (orphan.StartsWith(seriesPath, StringComparison.OrdinalIgnoreCase))
                    {
                        result.EpisodesDeleted++;
                    }

                    _logger.LogDebug("Deleted orphaned file: {FilePath}", orphan);

                    // An episode's NFO and thumbnail belong to that one file. A movie's NFO is
                    // shared by all of its versions, so it is left to the folder check below.
                    if (orphan.StartsWith(seriesPath, StringComparison.OrdinalIgnoreCase))
                    {
                        DeleteEpisodeSidecars(orphan);
                    }

                    // Try to clean up empty parent directories
                    CleanupEmptyDirectories(Path.GetDirectoryName(orphan)!, provider.LibraryPath, seriesPath, result);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to delete orphaned file: {FilePath}", orphan);
                }
            }

            if (safeOrphans.Count > 0)
            {
                _logger.LogInformation(
                    "Cleaned up {Count} orphaned STRM files ({Movies} movies, {Episodes} episodes) and {Series} series, {Seasons} seasons",
                    safeOrphans.Count,
                    result.MoviesDeleted,
                    result.EpisodesDeleted,
                    result.SeriesDeleted,
                    result.SeasonsDeleted);
            }
        }

        // A primary that orphan cleanup deleted this run, because its stream left the provider,
        // is replaced by the alternative waiting on it. Only a path cleanup actually deleted counts:
        // with cleanup off, or blocked by the safety threshold, the list is empty and the stale
        // primary stays where it is, and an owner that is still listed never loses its file.
        if (provider.SyncMovies && deletedMovieFiles.Count > 0 && !cancellationToken.IsCancellationRequested)
        {
            foreach (var promotion in roleLedger.Promote(deletedMovieFiles, syncedFiles, claimedPaths))
            {
                _logger.LogInformation(
                    "Primary STRM of {Folder} is gone, stream {StreamId} is the primary now: {Previous} renamed to {Primary}",
                    Path.GetFileName(Path.GetDirectoryName(promotion.PrimaryPath)),
                    promotion.StreamId,
                    Path.GetFileName(promotion.PreviousPath),
                    Path.GetFileName(promotion.PrimaryPath));
                ReassignGroupOwner(promotion.StreamId, allCollectedMovies, movieIdentities, hintSnapshot);
            }
        }

        // Save snapshot for next incremental sync. Grouping needs it too: the snapshot is what
        // records which folder each stream went to and whether the provider confirmed its id, and
        // the regroup action has nothing to work from without it (GitHub #88).
        if (UsesSnapshot(provider) && !cancellationToken.IsCancellationRequested)
        {
            CurrentProgress.Phase = "Saving snapshot";
            await SaveSnapshotAsync(provider, providerKey, allCollectedMovies, allCollectedSeries, allSeriesInfoDict, movieIdentities, seriesIdentities, hintSnapshot ?? categorySnapshot, unread, result.FailedItems, isIncrementalSync, cancellationToken).ConfigureAwait(false);
        }

        result.WasIncrementalSync = isIncrementalSync;
        result.EndTime = DateTime.UtcNow;
        result.Success = true;

        _logger.LogInformation(
            "{SyncType} sync completed for {ProviderName}: Movies({MoviesCreated} added, {MoviesUpdated} updated, {MoviesSkipped} skipped, {MoviesDeleted} deleted), Series({SeriesCreated} added, {SeriesSkipped} skipped), Episodes({EpisodesCreated} added, {EpisodesUpdated} updated, {EpisodesSkipped} skipped, {EpisodesDeleted} deleted)",
            isIncrementalSync ? "Incremental" : "Full",
            provider.Name,
            result.MoviesCreated,
            result.MoviesUpdated,
            result.MoviesSkipped,
            result.MoviesDeleted,
            result.SeriesCreated,
            result.SeriesSkipped,
            result.EpisodesCreated,
            result.EpisodesUpdated,
            result.EpisodesSkipped,
            result.EpisodesDeleted);

        return result;
    }
#pragma warning restore CA5351

    /// <summary>
    /// Merges a per-provider sync result into the aggregate global result.
    /// </summary>
    /// <param name="globalResult">The aggregate result accumulator.</param>
    /// <param name="providerResult">The result from a single provider.</param>
    private static void MergeResult(SyncResult globalResult, SyncResult providerResult)
    {
        // Read before the merge below makes it true for this provider's own contribution.
        bool anEarlierProviderAlreadyBlockedOnThreshold = globalResult.OrphanCleanupBlockedByThreshold;

        globalResult.MoviesCreated += providerResult.MoviesCreated;
        globalResult.MoviesUpdated += providerResult.MoviesUpdated;
        globalResult.MoviesSkipped += providerResult.MoviesSkipped;
        globalResult.MoviesDeleted += providerResult.MoviesDeleted;
        globalResult.MoviesUnmatched += providerResult.MoviesUnmatched;
        globalResult.MovieNameCollisions += providerResult.MovieNameCollisions;
        globalResult.MovieVersionsDropped += providerResult.MovieVersionsDropped;
        globalResult.MoviesDeferredForGrouping += providerResult.MoviesDeferredForGrouping;
        globalResult.SeriesCreated += providerResult.SeriesCreated;
        globalResult.SeriesSkipped += providerResult.SeriesSkipped;
        globalResult.SeriesDeleted += providerResult.SeriesDeleted;
        globalResult.SeasonsCreated += providerResult.SeasonsCreated;
        globalResult.SeasonsSkipped += providerResult.SeasonsSkipped;
        globalResult.SeasonsDeleted += providerResult.SeasonsDeleted;
        globalResult.EpisodesCreated += providerResult.EpisodesCreated;
        globalResult.EpisodesUpdated += providerResult.EpisodesUpdated;
        globalResult.EpisodesSkipped += providerResult.EpisodesSkipped;
        globalResult.EpisodesDeleted += providerResult.EpisodesDeleted;
        globalResult.EpisodeNameCollisions += providerResult.EpisodeNameCollisions;
        globalResult.FilesDeleted += providerResult.FilesDeleted;
        globalResult.MovieOrphansSkipped += providerResult.MovieOrphansSkipped;
        globalResult.OrphansRelocated += providerResult.OrphansRelocated;
        globalResult.MoviesKeptForUnreadCategories += providerResult.MoviesKeptForUnreadCategories;
        globalResult.SeriesKeptForUnreadCategories += providerResult.SeriesKeptForUnreadCategories;
        globalResult.MovieOrphansExamined += providerResult.MovieOrphansExamined;
        globalResult.EpisodeOrphansSkipped += providerResult.EpisodeOrphansSkipped;
        globalResult.EpisodeOrphansExamined += providerResult.EpisodeOrphansExamined;
        globalResult.OrphanCleanupBlockedByEmptySelection =
            globalResult.OrphanCleanupBlockedByEmptySelection || providerResult.OrphanCleanupBlockedByEmptySelection;

        if (providerResult.OrphanCleanupBlockedByThreshold)
        {
            // The most conservative threshold in play is the one worth showing. Gated on the
            // dedicated flag rather than on a non-zero threshold, because a provider set to 0%
            // blocks every cleanup and still has to report the limit that did it - and rather
            // than on the counts, because a provider blocked only by an empty selection carries
            // no threshold at all and would otherwise drag this minimum to zero.
            globalResult.OrphanSafetyThresholdApplied = anEarlierProviderAlreadyBlockedOnThreshold
                ? Math.Min(globalResult.OrphanSafetyThresholdApplied, providerResult.OrphanSafetyThresholdApplied)
                : providerResult.OrphanSafetyThresholdApplied;
            globalResult.OrphanCleanupBlockedByThreshold = true;
        }

        globalResult.SeriesUnmatched += providerResult.SeriesUnmatched;
        globalResult.Errors += providerResult.Errors;
        globalResult.WasIncrementalSync = globalResult.WasIncrementalSync || providerResult.WasIncrementalSync;
        if (!providerResult.Success)
        {
            globalResult.Success = false;
        }

        globalResult.AddFailedItems(providerResult.FailedItems);

        if (!string.IsNullOrEmpty(providerResult.Error))
        {
            globalResult.Error = string.IsNullOrEmpty(globalResult.Error)
                ? providerResult.Error
                : globalResult.Error + "; " + providerResult.Error;
        }
    }

    private void RecordSyncHistory(SyncResult result)
    {
        lock (_syncHistoryLock)
        {
            EnsureHistoryLoaded();
            _syncHistory.Insert(0, result);
            while (_syncHistory.Count > 10)
            {
                _syncHistory.RemoveAt(_syncHistory.Count - 1);
            }

            PersistHistory();
        }
    }

    /// <summary>
    /// Loads sync history from disk if not already loaded. Must be called within _syncHistoryLock.
    /// </summary>
    private void EnsureHistoryLoaded()
    {
        if (_historyLoaded)
        {
            return;
        }

        _historyLoaded = true;

        try
        {
            var path = SyncHistoryPath;
            if (!File.Exists(path))
            {
                return;
            }

            var json = File.ReadAllText(path);
            var entries = JsonConvert.DeserializeObject<List<SyncResult>>(json);
            if (entries != null)
            {
                _syncHistory.Clear();
                _syncHistory.AddRange(entries);
                _logger.LogInformation("Loaded {Count} sync history entries from disk", entries.Count);

                // Restore LastSyncResult from history if not set (e.g., after restart)
                if (LastSyncResult == null && _syncHistory.Count > 0)
                {
                    LastSyncResult = _syncHistory[0];
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load sync history from disk");
        }
    }

    /// <summary>
    /// Persists sync history to disk. Must be called within _syncHistoryLock.
    /// </summary>
    private void PersistHistory()
    {
        try
        {
            var path = SyncHistoryPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var json = JsonConvert.SerializeObject(_syncHistory, Formatting.Indented);
            File.WriteAllText(path, json);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to persist sync history to disk");
        }
    }

    private async Task SyncMoviesAsync(
        ProviderConfig provider,
        string moviesPath,
        ConcurrentDictionary<string, byte> syncedFiles,
        ConcurrentDictionary<string, byte> claimedPaths,
        SyncResult result,
        ContentSnapshot? previousSnapshot,
        ConcurrentBag<StreamInfo> allCollectedMovies,
        ConcurrentDictionary<int, ItemIdentity> movieIdentities,
        ContentSnapshot? groupingHint,
        MovieRoleLedger roleLedger,
        UnreadCategories unread,
        ConcurrentDictionary<string, byte> supersededFiles,
        CancellationToken cancellationToken)
    {
        var connectionInfo = new ConnectionInfo(provider.BaseUrl, provider.Username, provider.Password);
        var globalConfig = Plugin.Instance.Configuration;

        // Stream ids repeat across providers, so on a library path that several providers write
        // to, a file only counts as ours when its URL also points at our server.
        var owners = CreateOwnerResolver(provider);
        var categories = await _client.GetVodCategoryAsync(connectionInfo, cancellationToken).ConfigureAwait(false);
        var processedStreamIds = new ConcurrentDictionary<int, bool>();

        // Language labels for movie versions come from the names of the categories a stream sits
        // in. A provider can list a category id twice; the first name wins.
        var categoryNameById = new Dictionary<int, string>();
        foreach (var category in categories)
        {
            categoryNameById.TryAdd(category.CategoryId, category.CategoryName);
        }

        // A rule that labels nothing says why in the log, once per sync: skipped when parsed, or
        // timed out on a category name. Only with grouping on, where the rules are used at all.
        var languageRules = VersionLanguageLabeler.ParseRules(
            provider.VersionLanguageRules,
            provider.GroupMoviesByTmdbId
                ? (line, reason) => _logger.LogWarning("Language label rule \"{Rule}\" skipped: {Reason}", line, reason)
                : null);
        var timedOutLanguageRules = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        void OnLanguageRuleTimeout(Regex pattern)
        {
            if (timedOutLanguageRules.TryAdd(pattern.ToString(), 0))
            {
                _logger.LogWarning(
                    "Language label rule \"{Pattern}\" took longer than {Timeout} s on a category name and counted as no match; further timeouts of this rule are not logged this sync",
                    pattern.ToString(),
                    pattern.MatchTimeout.TotalSeconds);
            }
        }

        // GitHub #88. Folder each groupable TMDB id lives in. Seeded from the snapshot so the
        // choice made on an earlier run keeps holding, then extended with ids first seen this run.
        // Only new movies consult it: nothing already on disk is moved by a sync.
        bool groupByTmdb = provider.GroupMoviesByTmdbId;

        // A stream's files under an earlier name are removed when its current one is written only
        // while labels may have renamed them: labels apply now, or the files may still carry labels
        // from before they were turned off or grouping was. Otherwise a sync deletes nothing outside
        // orphan cleanup, which is what a user with cleanup off relies on (firestaerter3 on #201).
        bool removeSupersededFiles = VersionLanguageLabeler.LabelsApply(groupByTmdb, languageRules, provider.VersionLanguageDefault)
            || unread.PreviousSnapshot?.MovieLanguageLabelsWritten == true;

        // Grouping keys on the id the provider returns in get_vod_info, so that call has to happen
        // even when the name-based metadata lookup is off. Without this, turning grouping on with
        // lookup off would silently do nothing.
        bool needProviderTmdbId = globalConfig.EnableMetadataLookup || groupByTmdb || provider.SkipUnmatchedMovies;
        // Keyed by TMDB id, holding the stream that named the folder. Ownership is tracked by
        // stream id rather than by comparing names: two streams can share a title and a year, and
        // comparing names would then make neither of them a guest, so both would claim the same
        // file name and one would be refused (codex review).
        var groupFolders = new ConcurrentDictionary<int, (int OwnerStreamId, string FolderName)>();
        if (groupByTmdb)
        {
            foreach (var mapped in TmdbGrouping.BuildFolderMap(groupingHint))
            {
                groupFolders.TryAdd(mapped.Key, mapped.Value);
            }
        }

        // Parse folder mappings (category ID → folder names) - only in Multiple folder mode.
        // This has to come before the category filter, because in Multiple folder mode the
        // mappings are also what decides which categories are in scope at all.
        var folderMappings = new Dictionary<int, List<string>>();
        if (IsMultipleFolderMode(provider.MovieFolderMode))
        {
            folderMappings = ParseFolderMappings(provider.MovieFolderMappings);
            if (folderMappings.Count > 0)
            {
                _logger.LogInformation("Multiple folder mode: loaded movie folder mappings for {Count} categories", folderMappings.Count);
            }
        }

        // Filter categories down to the configured selection
        var selection = ResolveCategorySelection(
            provider.MovieFolderMode,
            folderMappings,
            provider.SelectedVodCategoryIds,
            provider.MovieCategoriesMode);

        if (selection.SyncsNothing)
        {
            _logger.LogWarning(
                "No movies will be synced for provider '{Provider}': Multiple folder mode is on but no category is assigned to any folder. Assign categories to your movie folders, or switch to Single folder mode.",
                provider.Name);
        }

        var filteredCategories = categories.Where(c => selection.ShouldSync(c.CategoryId)).ToList();
        var skippedCount = categories.Count - filteredCategories.Count;
        if (skippedCount > 0)
        {
            _logger.LogInformation("Filtering VOD categories: {Selected} selected, {Skipped} skipped", filteredCategories.Count, skippedCount);
        }

        // Warn about non-existent category IDs. The wording differs by mode: in Multiple folder
        // mode there is no "selected categories" list on screen, there are folders with categories
        // assigned to them.
        var existingCategoryIds = categories.Select(c => c.CategoryId).ToHashSet();
        var missingIds = selection.ConfiguredIds.Where(id => !existingCategoryIds.Contains(id)).ToList();
        if (missingIds.Count > 0)
        {
            if (IsMultipleFolderMode(provider.MovieFolderMode))
            {
                _logger.LogWarning("Movie folder mappings reference VOD category IDs that no longer exist on the provider: {MissingIds}", string.Join(", ", missingIds));
            }
            else
            {
                _logger.LogWarning("Selected VOD category IDs not found on provider: {MissingIds}", string.Join(", ", missingIds));
            }
        }

        // Configs written before v1.16.0.0 kept the folder mappings in a free-text box that was
        // independent of the category checkboxes, so the two can genuinely disagree. Every save
        // since then rewrites the selection from the folders, but a config that has not been saved
        // since can still name categories no folder covers. Those stop syncing here, so say which.
        if (IsMultipleFolderMode(provider.MovieFolderMode))
        {
            var unassignedIds = (provider.SelectedVodCategoryIds ?? [])
                .Where(id => !selection.ConfiguredIds.Contains(id))
                .ToList();
            if (unassignedIds.Count > 0)
            {
                _logger.LogWarning(
                    "Multiple folder mode: {Count} previously selected VOD category IDs are not assigned to any folder and will no longer be synced: {MissingIds}. Assign them to a folder to keep them.",
                    unassignedIds.Count,
                    string.Join(", ", unassignedIds));
            }
        }

        categories = filteredCategories;

        // Determine batch size - 0 means process all at once (legacy behavior).
        // Math.Max keeps the division below defined when the selection resolves to no categories
        // at all, which is now reachable from the config rather than only by accident: with
        // CategoryBatchSize 0 the fallback would be 0 too, and (int)Math.Ceiling(0.0 / 0.0) is a
        // NaN cast whose result the spec leaves undefined.
        var batchSize = provider.CategoryBatchSize > 0 ? provider.CategoryBatchSize : Math.Max(1, categories.Count);
        var totalBatches = (int)Math.Ceiling((double)categories.Count / batchSize);

        _logger.LogInformation(
            "Processing movies from {Count} categories in {Batches} batch(es) of {BatchSize} (parallelism={Parallelism})...",
            categories.Count,
            totalBatches,
            batchSize,
            provider.SyncParallelism);

        CurrentProgress.AddTotalCategories(totalBatches);
        CurrentProgress.MoviePhase = "Syncing Movies";

        // Thread-safe counters and collections (shared across batches)
        int moviesCreated = 0;
        int moviesUpdated = 0;
        int moviesSkipped = 0;
        int nameCollisions = 0;
        int movieVersionsDropped = 0;

        // Folders where a stream was dropped for its label, whose earlier files there are removed
        // once the catalogue is known to be complete (see the settle step).
        var droppedForLabel = new ConcurrentBag<(string MovieFolder, int StreamId, string LabelPath)>();
        int errors = 0;
        int categoryFetchFailures = 0;
        int unmatchedCount = 0;
        int groupingDeferred = 0;
        var failedItems = new ConcurrentBag<FailedItem>();
        var unmatchedMovies = new ConcurrentBag<string>();
        var groupingDeferredNames = new ConcurrentBag<string>();

        // Parse folder ID overrides
        var tmdbOverrides = ParseFolderIdOverrides(provider.TmdbFolderIdOverrides);
        if (tmdbOverrides.Count > 0)
        {
            _logger.LogInformation("Loaded {Count} TMDb folder ID overrides", tmdbOverrides.Count);
        }

        var parallelism = Math.Max(1, provider.SyncParallelism);
        var enableMetadataLookup = globalConfig.EnableMetadataLookup;
        var enableProactiveMediaInfo = provider.EnableProactiveMediaInfo;
        var genreNormalizer = GenreNormalizer.FromConfiguration(globalConfig);
        var enableDispatcharrMode = provider.EnableDispatcharrMode && !string.IsNullOrEmpty(provider.DispatcharrApiUser);
        if (enableDispatcharrMode)
        {
            _dispatcharrClient.RequestDelayMs = provider.RequestDelayMs;
            _dispatcharrClient.Configure(provider.DispatcharrApiUser, provider.DispatcharrApiPass);
            _logger.LogInformation("Dispatcharr mode enabled, will discover multi-stream providers per movie");
        }

        _logger.LogInformation("Processing movies with parallelism={Parallelism}, metadataLookup={MetadataLookup}, proactiveMediaInfo={ProactiveMediaInfo}", parallelism, enableMetadataLookup, enableProactiveMediaInfo);

        // Pre-scan existing movie folders for faster skip detection
        var existingMovieFolders = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        var streamFolders = new Dictionary<string, Dictionary<int, List<string>>>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(moviesPath))
        {
            _logger.LogInformation("Pre-scanning existing movie folders...");
            CurrentProgress.Phase = "Scanning existing movies";

            // Scan root movie folder
            var rootFolders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var folder in Directory.GetDirectories(moviesPath))
            {
                var folderName = Path.GetFileName(folder);
                // Extract base name (without the [tmdbid-X] tag, if present)
                var baseKey = FolderIdentity.StripIdTag(folderName);
                rootFolders.TryAdd(baseKey, folderName);
            }

            existingMovieFolders[string.Empty] = rootFolders;

            // Scan category subfolders if using Multiple folder mode
            if (folderMappings.Count > 0)
            {
                var subfolderNames = folderMappings.Values.SelectMany(v => v).Distinct();
                foreach (var subfolder in subfolderNames)
                {
                    var subPath = Path.Combine(moviesPath, subfolder);
                    if (Directory.Exists(subPath))
                    {
                        var subFolders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var folder in Directory.GetDirectories(subPath))
                        {
                            var folderName = Path.GetFileName(folder);
                            var baseKey = FolderIdentity.StripIdTag(folderName);
                            subFolders.TryAdd(baseKey, folderName);
                        }

                        existingMovieFolders[subfolder] = subFolders;
                    }
                }
            }

            var totalFolders = existingMovieFolders.Values.Sum(d => d.Count);
            _logger.LogInformation("Found {Count} existing movie folders", totalFolders);

            // Where each stream's file is, for the streams the last sync recorded. Only with a
            // snapshot, because a stream is held to its folder only while its title is unchanged,
            // and only the snapshot says what the title was.
            if (groupingHint != null)
            {
                var stopwatch = System.Diagnostics.Stopwatch.StartNew();
                foreach (var targetFolder in existingMovieFolders.Keys)
                {
                    string basePath = string.IsNullOrEmpty(targetFolder) ? moviesPath : Path.Combine(moviesPath, targetFolder);
                    streamFolders[targetFolder] = MovieFolderIndex.Build(basePath, owners);
                }

                _logger.LogInformation(
                    "Indexed the movie STRM files of {Count} streams in {Ms} ms",
                    streamFolders.Values.Sum(d => d.Count),
                    stopwatch.ElapsedMilliseconds);
            }
        }

        // Build the per-provider VOD exclusion set once; read-only inside the parallel fetch.
        var excludedVodSet = ContentExclusionFilter.BuildSet(provider.ExcludedVodStreamIds);

        // What each category answered, to tell an unread category from one that really has
        // nothing (GitHub #171).
        var categoryItemCounts = new ConcurrentDictionary<int, int>();
        var failedCategoryIds = new ConcurrentDictionary<int, byte>();

        List<Category> BatchCategories(int batchIndex) => categories
            .Skip(batchIndex * batchSize)
            .Take(batchSize)
            .ToList();

        // Lists the streams of one batch of categories. Each category is asked once per run.
        async Task<ConcurrentBag<(StreamInfo Stream, int CategoryId)>> FetchBatchAsync(List<Category> batchCategories)
        {
            var streamBag = new ConcurrentBag<(StreamInfo Stream, int CategoryId)>();
            await Parallel.ForEachAsync(
                batchCategories,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = parallelism,
                    CancellationToken = cancellationToken,
                },
                async (category, ct) =>
                {
                    try
                    {
                        var streams = await _client.GetVodStreamsByCategoryAsync(connectionInfo, category.CategoryId, ct)
                            .ConfigureAwait(false);
                        categoryItemCounts[category.CategoryId] = streams.Count;
                        foreach (var stream in streams)
                        {
                            if (ContentExclusionFilter.IsExcluded(excludedVodSet, stream.StreamId))
                            {
                                continue;
                            }

                            streamBag.Add((stream, category.CategoryId));
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to fetch VOD streams for category {CategoryId} ({CategoryName})", category.CategoryId, category.CategoryName);
                        Interlocked.Increment(ref errors);
                        Interlocked.Increment(ref categoryFetchFailures);
                        failedCategoryIds.TryAdd(category.CategoryId, 0);
                    }
                }).ConfigureAwait(false);
            return streamBag;
        }

        // A stream is written in the first batch it turns up in, and that batch's categories decide
        // its mapped folders. Its language label is read over all of its categories, though, as the
        // first rule matching any of them wins. With several batches, a later batch may hold the
        // category that rule matches, so all listings are read before the first batch is written;
        // each batch then uses its listing from here instead of asking the provider again. The
        // batch order stays the provider's: sorting categories by rule instead moved films between
        // mapped folders (firestaerter3 on #201).
        var prefetchedBatches = new Dictionary<int, ConcurrentBag<(StreamInfo Stream, int CategoryId)>>();
        Dictionary<int, HashSet<int>>? allCategoryIdsByStream = null;
        if (groupByTmdb && languageRules.Count > 0 && totalBatches > 1)
        {
            allCategoryIdsByStream = new Dictionary<int, HashSet<int>>();
            for (int batchIndex = 0; batchIndex < totalBatches; batchIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                CurrentProgress.MoviePhase = $"Listing movie categories for language labels (batch {batchIndex + 1}/{totalBatches})";
                var listing = await FetchBatchAsync(BatchCategories(batchIndex)).ConfigureAwait(false);
                prefetchedBatches[batchIndex] = listing;
                foreach (var (stream, categoryId) in listing)
                {
                    if (!allCategoryIdsByStream.TryGetValue(stream.StreamId, out var streamCategories))
                    {
                        streamCategories = new HashSet<int>();
                        allCategoryIdsByStream[stream.StreamId] = streamCategories;
                    }

                    streamCategories.Add(categoryId);
                }
            }

            _logger.LogInformation(
                "Listed the movies of all {Count} categories before writing, so language labels see every category a stream sits in",
                categories.Count);
        }

        // Process categories in batches to reduce memory usage
        for (int batchIndex = 0; batchIndex < totalBatches; batchIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var batchCategories = BatchCategories(batchIndex);

            _logger.LogInformation(
                "Processing movie batch {Batch}/{Total} ({Count} categories)...",
                batchIndex + 1,
                totalBatches,
                batchCategories.Count);

            CurrentProgress.MoviePhase = $"Collecting movies (batch {batchIndex + 1}/{totalBatches})";

            // Collect movies from this batch of categories
            var batchMovies = new List<(StreamInfo Stream, HashSet<int> CategoryIds)>();
            var batchCategoryMap = new ConcurrentDictionary<int, HashSet<int>>();
            var streamBag = prefetchedBatches.Remove(batchIndex, out var prefetched)
                ? prefetched
                : await FetchBatchAsync(batchCategories).ConfigureAwait(false);

            // Process collected streams to build category membership
            foreach (var (stream, categoryId) in streamBag)
            {
                if (processedStreamIds.TryAdd(stream.StreamId, true))
                {
                    var categorySet = new HashSet<int> { categoryId };
                    batchCategoryMap[stream.StreamId] = categorySet;
                    batchMovies.Add((stream, categorySet));
                }
                else if (batchCategoryMap.TryGetValue(stream.StreamId, out var existingCategories))
                {
                    lock (existingCategories)
                    {
                        existingCategories.Add(categoryId);
                    }
                }
            }

            _logger.LogInformation("Batch {Batch}: Found {Count} unique movies", batchIndex + 1, batchMovies.Count);

            // Track all collected movies for snapshot building
            foreach (var (stream, _) in batchMovies)
            {
                allCollectedMovies.Add(stream);
            }

            // Incremental sync: filter to only new/modified movies
            if (previousSnapshot != null)
            {
                var unchangedMovies = new List<(StreamInfo Stream, HashSet<int> CategoryIds)>();
                batchMovies = batchMovies.Where(m =>
                {
                    var checksum = SnapshotService.CalculateChecksum(m.Stream);
                    if (previousSnapshot.Movies.TryGetValue(m.Stream.StreamId, out var prev))
                    {
                        if (prev.Checksum == checksum)
                        {
                            unchangedMovies.Add(m);
                            return false; // Unchanged
                        }
                    }

                    return true; // New or modified
                }).ToList();

                // Track existing STRM paths for unchanged movies (orphan protection)
                var writeAgain = new List<(StreamInfo Stream, HashSet<int> CategoryIds)>();
                foreach (var m in unchangedMovies)
                {
                    // A stream dropped for its label is unchanged here and never reaches the write
                    // path, but it still has to be a candidate, or the label's file would have no
                    // one to go to when its holder leaves in an incremental run. Not in Dispatcharr
                    // mode, where the setting has no effect (see the write path).
                    // Which target folders it is a candidate in is decided per folder, as it may be
                    // dropped in one and hold the label in another (firestaerter3 on #207).
                    (string VersionLabel, string Url)? candidate = null;
                    if (groupByTmdb
                        && provider.OneStreamPerVersionLabel
                        && !enableDispatcharrMode)
                    {
                        // Labelled over all of the stream's categories, as the write path labels it.
                        // This batch's alone can miss the category a rule matches, and the stream
                        // would wait on another label's file (firestaerter3 on #207).
                        string? language = VersionLanguageLabeler.Resolve(
                            (allCategoryIdsByStream?.GetValueOrDefault(m.Stream.StreamId) ?? m.CategoryIds)
                                .Select(id => categoryNameById.GetValueOrDefault(id, string.Empty)),
                            m.Stream.Name,
                            languageRules,
                            provider.VersionLanguageDefault,
                            OnLanguageRuleTimeout);
                        if (language != null)
                        {
                            candidate = (ExtractVersionLabel(m.Stream.Name, language) ?? language, MovieStreamUrl(connectionInfo, m.Stream.StreamId, m.Stream.ContainerExtension));
                        }
                    }

                    if (KeepExistingMovieFiles(m.Stream.Name, m.Stream.StreamId, m.CategoryIds, provider, moviesPath, folderMappings, existingMovieFolders, groupingHint, syncedFiles, roleLedger, owners, candidate: candidate, streamFolders: streamFolders, tmdbOverrides: tmdbOverrides))
                    {
                        writeAgain.Add(m);
                    }
                }

                // A candidate whose recorded folder is gone has nowhere to wait: cleanup took the
                // departed holder's file and the then empty folder in a run that could not hand it
                // over. It goes through the write path, as in a full sync, instead of staying
                // missing until one (firestaerter3 on #207).
                if (writeAgain.Count > 0)
                {
                    _logger.LogInformation("Incremental sync: writing {Count} unchanged movies again (recorded folder gone, or a file left from before one stream per label)", writeAgain.Count);
                    batchMovies.AddRange(writeAgain);
                }

                var skipped = unchangedMovies.Count - writeAgain.Count;
                if (skipped > 0)
                {
                    _logger.LogInformation("Incremental sync: skipping {Skipped} unchanged movies, processing {Count} changed", skipped, batchMovies.Count);
                    Interlocked.Add(ref moviesSkipped, skipped);
                }
            }

            // Pre-fetch VOD info for new movies that need metadata lookup
            // This bulk phase is much faster than per-movie fetching during processing
            var vodInfoCache = new ConcurrentDictionary<int, VodInfoResponse?>();
            if (needProviderTmdbId)
            {
                var moviesToPreFetch = batchMovies.Where(m =>
                {
                    string movieName = SanitizeFileName(m.Stream.Name, provider.CustomTitleRemoveTerms, isMovie: true);
                    int? year = ExtractYear(m.Stream.Name);
                    string baseName = year.HasValue ? $"{movieName} ({year})" : movieName;
                    if (tmdbOverrides.ContainsKey(baseName))
                    {
                        return false;
                    }

                    // Folder already there means nothing left to look up, unless grouping is on:
                    // the regroup action can only merge folders whose id the provider confirmed,
                    // so those items have to be fetched too or the button has nothing to work with
                    // and the "run a full sync first" advice would be a lie (GitHub #88).
                    if (!groupByTmdb)
                    {
                        foreach (var targetFolder in m.CategoryIds.SelectMany(cid =>
                            folderMappings.TryGetValue(cid, out var f) ? f : Enumerable.Empty<string>())
                            .DefaultIfEmpty(string.Empty))
                        {
                            if (existingMovieFolders.TryGetValue(targetFolder, out var fc) &&
                                fc.TryGetValue(baseName, out var existingName) &&
                                (!provider.SkipUnmatchedMovies || FolderIdentity.TryParseTmdbId(existingName, out _)))
                            {
                                return false;
                            }
                        }
                    }

                    return true;
                }).ToList();

                if (moviesToPreFetch.Count > 0)
                {
                    int preFetched = 0;
                    int preFetchTotal = moviesToPreFetch.Count;
                    _logger.LogInformation("Pre-fetching VOD info for {Count} movies (batch {Batch}/{Total})...", preFetchTotal, batchIndex + 1, totalBatches);
                    CurrentProgress.MoviePhase = $"Fetching movie info (batch {batchIndex + 1}/{totalBatches}): 0/{preFetchTotal}";
                    await Parallel.ForEachAsync(
                        moviesToPreFetch,
                        new ParallelOptions
                        {
                            MaxDegreeOfParallelism = parallelism,
                            CancellationToken = cancellationToken,
                        },
                        async (movieEntry, ct) =>
                        {
                            try
                            {
                                var info = await GetMovieAdvancedInfoAsync(provider, connectionInfo, enableDispatcharrMode, movieEntry.Stream.StreamId, ct).ConfigureAwait(false);
                                vodInfoCache[movieEntry.Stream.StreamId] = info;
                            }
                            catch (Exception ex)
                            {
                                _logger.LogDebug(ex, "Failed to pre-fetch VOD info: {StreamId}", movieEntry.Stream.StreamId);
                            }
                            finally
                            {
                                var count = Interlocked.Increment(ref preFetched);
                                string name = SanitizeFileName(movieEntry.Stream.Name, provider.CustomTitleRemoveTerms, isMovie: true);
                                CurrentProgress.MoviePhase = $"Fetching movie info (batch {batchIndex + 1}/{totalBatches}): {name} ({count}/{preFetchTotal})";
                            }
                        }).ConfigureAwait(false);

                    _logger.LogInformation("Pre-fetched {Cached}/{Total} movie VOD infos (batch {Batch}/{TotalBatches})", vodInfoCache.Count, preFetchTotal, batchIndex + 1, totalBatches);
                }
            }

            // Pre-fetch Dispatcharr providers for movies in this batch
            var dispatcharrCache = new ConcurrentDictionary<int, (string Uuid, List<Client.Models.DispatcharrMovieProvider> Providers)>();
            if (enableDispatcharrMode && batchMovies.Count > 0)
            {
                int dpFetched = 0;
                int dpTotal = batchMovies.Count;
                _logger.LogInformation("Fetching Dispatcharr providers for {Count} movies (batch {Batch}/{Total})...", dpTotal, batchIndex + 1, totalBatches);
                CurrentProgress.MoviePhase = $"Fetching providers (batch {batchIndex + 1}/{totalBatches}): 0/{dpTotal}";

                await Parallel.ForEachAsync(
                    batchMovies,
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = parallelism,
                        CancellationToken = cancellationToken,
                    },
                    async (movieEntry, ct) =>
                    {
                        try
                        {
                            var detail = await _dispatcharrClient.GetMovieDetailAsync(provider.EffectiveDispatcharrBaseUrl, movieEntry.Stream.StreamId, ct).ConfigureAwait(false);
                            if (detail != null && !string.IsNullOrEmpty(detail.Uuid))
                            {
                                var providers = await _dispatcharrClient.GetMovieProvidersAsync(provider.EffectiveDispatcharrBaseUrl, movieEntry.Stream.StreamId, ct).ConfigureAwait(false);
                                if (providers.Count > 1)
                                {
                                    // Deduplicate by stream_id
                                    var seen = new HashSet<int>();
                                    var unique = new List<Client.Models.DispatcharrMovieProvider>();
                                    foreach (var p in providers)
                                    {
                                        if (seen.Add(p.StreamId))
                                        {
                                            unique.Add(p);
                                        }
                                    }

                                    dispatcharrCache[movieEntry.Stream.StreamId] = (detail.Uuid, unique);
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            _logger.LogDebug(ex, "Failed to fetch Dispatcharr providers for movie {StreamId}", movieEntry.Stream.StreamId);
                        }
                        finally
                        {
                            var count = Interlocked.Increment(ref dpFetched);
                            CurrentProgress.MoviePhase = $"Fetching providers (batch {batchIndex + 1}/{totalBatches}): {movieEntry.Stream.Name} ({count}/{dpTotal})";
                        }
                    }).ConfigureAwait(false);

                _logger.LogInformation("Found {Count} multi-provider movies in batch {Batch}/{Total}", dispatcharrCache.Count, batchIndex + 1, totalBatches);
            }

            if (groupByTmdb)
            {
                // Lowest stream id names the folder, so which of several titles wins does not
                // depend on how the parallel loop below happened to schedule them.
                foreach (var candidate in batchMovies.OrderBy(m => m.Stream.StreamId))
                {
                    string candidateName = SanitizeFileName(candidate.Stream.Name, provider.CustomTitleRemoveTerms, isMovie: true);
                    int? candidateYear = ExtractYear(candidate.Stream.Name);
                    string candidateBaseName = candidateYear.HasValue ? $"{candidateName} ({candidateYear})" : candidateName;

                    // An id pinned by hand groups exactly like one the provider gave, so it is
                    // seeded here too. Ownership has to be settled before any file is written,
                    // otherwise the owner recorded afterwards can disagree with the names on disk.
                    int candidateTmdbId;
                    if (tmdbOverrides.TryGetValue(candidateBaseName, out int pinnedCandidateId))
                    {
                        candidateTmdbId = pinnedCandidateId;
                    }
                    else if (!vodInfoCache.TryGetValue(candidate.Stream.StreamId, out var candidateInfo)
                        || string.IsNullOrEmpty(candidateInfo?.Info?.TmdbId)
                        || !int.TryParse(candidateInfo.Info.TmdbId, out candidateTmdbId))
                    {
                        continue;
                    }

                    if (!IsUsableMetadataId(candidateTmdbId))
                    {
                        continue;
                    }

                    groupFolders.TryAdd(
                        candidateTmdbId,
                        (candidate.Stream.StreamId,
                         BuildMovieFolderName(candidateName, candidateYear, tmdbOverrides, candidateTmdbId, null)));
                }
            }

            CurrentProgress.MoviePhase = $"Syncing Movies (batch {batchIndex + 1}/{totalBatches})";
            CurrentProgress.AddTotalItems(batchMovies.Count);

            // Process movies in this batch
            await Parallel.ForEachAsync(
                batchMovies,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = parallelism,
                    CancellationToken = cancellationToken,
                },
                async (movieEntry, ct) =>
                {
                var stream = movieEntry.Stream;
                var categoryIds = movieEntry.CategoryIds;

                try
                {
                    string movieName = SanitizeFileName(stream.Name, provider.CustomTitleRemoveTerms, isMovie: true);
                    int? year = ExtractYear(stream.Name);
                    string baseName = year.HasValue ? $"{movieName} ({year})" : movieName;
                    // Labels tell the versions of a grouped film apart; without grouping there are
                    // none, and the earlier file names stay (CodeRabbit).
                    string? languageLabel = groupByTmdb
                        ? VersionLanguageLabeler.Resolve(
                            (allCategoryIdsByStream?.GetValueOrDefault(stream.StreamId) ?? categoryIds)
                                .Select(id => categoryNameById.GetValueOrDefault(id, string.Empty)),
                            stream.Name,
                            languageRules,
                            provider.VersionLanguageDefault,
                            OnLanguageRuleTimeout)
                        : null;
                    string? versionLabel = ExtractVersionLabel(stream.Name, languageLabel);

                    CurrentProgress.MoviePhase = $"Syncing Movies (batch {batchIndex + 1}/{totalBatches}): {baseName}";

                    // Determine target folders based on category mappings
                    var targetFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var categoryId in categoryIds)
                    {
                        if (folderMappings.TryGetValue(categoryId, out var mappedFolders))
                        {
                            foreach (var folder in mappedFolders)
                            {
                                targetFolders.Add(folder);
                            }
                        }
                    }

                    if (targetFolders.Count == 0)
                    {
                        targetFolders.Add(string.Empty);
                    }

                    // Quick check: does a folder for this movie already exist? If so, skip API calls
                    // Uses pre-scanned cache for O(1) lookup instead of filesystem scan
                    string? existingFolderName = null;

                    // A stream whose file is already in a folder stays there while its title is
                    // the one the last sync recorded. The name alone was not enough: a full sync over
                    // an existing tree re-placed 65 streams, 21 into a namesake folder of another film
                    // ("The Meg") and 44 guests, which are named unlike their group's folder, into a
                    // folder of their own after the provider answered without a tmdb_id. A renamed
                    // stream still follows its new name.
                    MovieSnapshot? recordedPlacement = groupingHint != null
                        && groupingHint.Movies.TryGetValue(stream.StreamId, out var recordedMovie)
                        && string.Equals(recordedMovie.Name, stream.Name, StringComparison.Ordinal)
                            ? recordedMovie
                            : null;
                    if (recordedPlacement != null)
                    {
                        foreach (var targetFolder in targetFolders)
                        {
                            if (streamFolders.TryGetValue(targetFolder, out var onDiskIndex)
                                && onDiskIndex.TryGetValue(stream.StreamId, out var foldersOnDisk))
                            {
                                existingFolderName = MovieFolderIndex.Pick(foldersOnDisk, recordedPlacement.FolderName);
                                if (foldersOnDisk.Count > 1)
                                {
                                    _logger.LogWarning(
                                        "Movie stream {StreamId} has files in {Count} folders ({Folders}); staying in {Folder}",
                                        stream.StreamId,
                                        foldersOnDisk.Count,
                                        string.Join(", ", foldersOnDisk),
                                        existingFolderName);
                                }

                                break;
                            }
                        }
                    }

                    // A stream dropped for its label has no file to be found by, so it would fall back
                    // to its name on every later run, the very path that misplaced the 65. Its recorded
                    // folder holds it instead, while that folder is still there (final review). This
                    // holds with the setting off too: the run that turns it off brings the dropped
                    // streams back, and still without a file to find them by (CodeRabbit on #207).
                    if (existingFolderName == null
                        && recordedPlacement is { FolderName.Length: > 0 }
                        && groupByTmdb
                        && languageLabel != null)
                    {
                        foreach (var targetFolder in targetFolders)
                        {
                            string recordedBase = string.IsNullOrEmpty(targetFolder) ? moviesPath : Path.Combine(moviesPath, targetFolder);
                            if (Directory.Exists(Path.Combine(recordedBase, recordedPlacement.FolderName)))
                            {
                                existingFolderName = recordedPlacement.FolderName;
                                break;
                            }
                        }
                    }

                    foreach (var targetFolder in targetFolders)
                    {
                        if (existingFolderName != null)
                        {
                            break;
                        }

                        if (existingMovieFolders.TryGetValue(targetFolder, out var folderCache) &&
                            folderCache.TryGetValue(baseName, out var cachedFolder))
                        {
                            existingFolderName = cachedFolder;
                            break;
                        }
                    }

                    // If folder exists, use existing name and skip API calls
                    VodInfoResponse? vodInfo = null;
                    int? providerTmdbId = null;
                    int? autoLookupTmdbId = null;
                    string folderName;

                    // True when this stream is a guest in a folder another title named. Its files
                    // then carry the stream id, so which of the two gets renamed does not depend on
                    // the order the parallel loop happened to run them in, and does not swap over
                    // between syncs (GitHub #88).
                    bool joinedGroupFolder = false;
                    int? groupOwnerStreamId = null;

                    if (existingFolderName != null)
                    {
                        folderName = existingFolderName;

                        // The folder stays exactly where it is: a sync never moves anything. What
                        // this does is confirm the provider's id so the regroup action can later
                        // merge this folder on the user's say-so (GitHub #88), or verify an
                        // untagged folder really has no match when SkipUnmatchedMovies is enabled.
                        bool existingFolderHasTmdbTag = FolderIdentity.TryParseTmdbId(existingFolderName, out _);
                        bool hasExistingOverride = tmdbOverrides.ContainsKey(baseName);
                        bool needExistingProviderId = (groupByTmdb || (provider.SkipUnmatchedMovies && !existingFolderHasTmdbTag))
                            && !hasExistingOverride;
                        bool existingProviderFailed = false;
                        bool existingLookupFailed = false;

                        if (needExistingProviderId)
                        {
                            if (!vodInfoCache.TryGetValue(stream.StreamId, out vodInfo))
                            {
                                try
                                {
                                    vodInfo = await GetMovieAdvancedInfoAsync(provider, connectionInfo, enableDispatcharrMode, stream.StreamId, ct).ConfigureAwait(false);
                                }
                                catch (OperationCanceledException)
                                {
                                    throw;
                                }
                                catch (Exception ex)
                                {
                                    _logger.LogDebug(ex, "Failed to confirm provider TMDB id for existing folder: {StreamId}", stream.StreamId);
                                }
                            }

                            existingProviderFailed = vodInfo == null;
                            if (!string.IsNullOrEmpty(vodInfo?.Info?.TmdbId)
                                && int.TryParse(vodInfo.Info.TmdbId, out int existingTmdbId)
                                && IsUsableMetadataId(existingTmdbId))
                            {
                                providerTmdbId = existingTmdbId;
                            }
                        }

                        if (provider.SkipUnmatchedMovies
                            && !existingFolderHasTmdbTag
                            && !hasExistingOverride
                            && !providerTmdbId.HasValue
                            && enableMetadataLookup)
                        {
                            int? releaseDateYear = ExtractYearFromReleaseDate(vodInfo?.Info?.ReleaseDate);
                            string? originalTitle = CleanOriginalTitleForSearch(vodInfo?.Info?.OriginalName);
                            bool hasLookupHints = Plugin.Instance.Configuration.FallbackToYearlessLookup &&
                                                  (releaseDateYear.HasValue || originalTitle != null);

                            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            timeoutCts.CancelAfter(TimeSpan.FromSeconds(hasLookupHints ? 15 : 5));
                            try
                            {
                                autoLookupTmdbId = await _metadataLookup.LookupMovieTmdbIdAsync(movieName, year, releaseDateYear, originalTitle, timeoutCts.Token).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                            {
                                existingLookupFailed = true;
                                _logger.LogWarning("Metadata lookup timed out for existing movie: {MovieName}", movieName);
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            {
                                existingLookupFailed = true;
                                _logger.LogWarning(ex, "Metadata lookup failed for existing movie: {MovieName}", movieName);
                            }
                        }

                        if (!existingProviderFailed
                            && !existingLookupFailed
                            && ShouldSkipUnmatchedMovie(
                                provider.SkipUnmatchedMovies,
                                hasExistingOverride,
                                providerTmdbId,
                                autoLookupTmdbId,
                                existingFolderName))
                        {
                            _logger.LogDebug("Skipping existing unmatched movie (SkipUnmatchedMovies=true): {MovieName}", baseName);
                            Interlocked.Increment(ref moviesSkipped);
                            return;
                        }

                        // Two grouped streams can share a title, which means both find the same
                        // folder here and neither would count as a guest, so both would build the
                        // plain file name and one would be refused as a collision. Membership is
                        // restored from the recorded owner so the guest keeps its own file name on
                        // every later run (codex review).

                        if (groupByTmdb)
                        {
                            int? existingGroupId = tmdbOverrides.TryGetValue(baseName, out int pinnedExistingId)
                                ? pinnedExistingId
                                : providerTmdbId;

                            // The provider can simply fail to answer for a moment. Letting that
                            // dissolve a group that already exists would put the guest back on the
                            // plain file name, collide it with its owner, and downgrade its record
                            // to unproven, after which cleanup could take its file. A group the
                            // provider confirmed earlier stands until it says otherwise.
                            if (!existingGroupId.HasValue
                                && groupingHint != null
                                && groupingHint.Movies.TryGetValue(stream.StreamId, out var recordedIdentity)
                                && recordedIdentity.TmdbId.HasValue
                                && TmdbGrouping.IsGroupable(recordedIdentity.TmdbIdSource))
                            {
                                existingGroupId = recordedIdentity.TmdbId;
                                providerTmdbId = recordedIdentity.TmdbId;
                            }

                            if (existingGroupId.HasValue
                                && IsUsableMetadataId(existingGroupId.Value)
                                && groupFolders.TryGetValue(existingGroupId.Value, out var recordedGroup)
                                && string.Equals(recordedGroup.FolderName, folderName, StringComparison.OrdinalIgnoreCase))
                            {
                                joinedGroupFolder = recordedGroup.OwnerStreamId != stream.StreamId;
                                groupOwnerStreamId = recordedGroup.OwnerStreamId;
                            }
                        }
                    }
                    else
                    {
                        // New movie - get provider TMDB ID from pre-fetched cache. Gated on the
                        // wider flag: the name lookup below still needs enableMetadataLookup, but
                        // the provider's own id is also what grouping keys on.
                        if (needProviderTmdbId && !tmdbOverrides.ContainsKey(baseName))
                        {
                            if (vodInfoCache.TryGetValue(stream.StreamId, out var cachedInfo))
                            {
                                vodInfo = cachedInfo;
                            }
                            else
                            {
                                try
                                {
                                    vodInfo = await GetMovieAdvancedInfoAsync(provider, connectionInfo, enableDispatcharrMode, stream.StreamId, ct).ConfigureAwait(false);
                                }
                                catch (Exception ex)
                                {
                                    _logger.LogDebug(ex, "Failed to fetch VOD info for provider TMDB: {StreamId}", stream.StreamId);
                                }
                            }

                            if (!string.IsNullOrEmpty(vodInfo?.Info?.TmdbId)
                                && int.TryParse(vodInfo.Info.TmdbId, out int tmdbParsed)
                                && IsUsableMetadataId(tmdbParsed))
                            {
                                providerTmdbId = tmdbParsed;
                            }

                            // A guest's folder is named after its owner, so on a full sync the
                            // lookup above cannot find it and it arrives here as new. If the
                            // provider does not answer, the id recorded when the group was built
                            // keeps it in place, the same way the existing-folder branch does.
                            if (vodInfo == null
                                && groupByTmdb
                                && groupingHint != null
                                && groupingHint.Movies.TryGetValue(stream.StreamId, out var recordedNew)
                                && recordedNew.TmdbId.HasValue
                                && TmdbGrouping.IsGroupable(recordedNew.TmdbIdSource))
                            {
                                providerTmdbId = recordedNew.TmdbId;
                            }
                        }

                        bool providerDidNotAnswer = needProviderTmdbId && !tmdbOverrides.ContainsKey(baseName) && vodInfo == null;

                        // Only do metadata lookup if provider doesn't have TMDB ID
                        bool lookupFailed = false;
                        if (!providerTmdbId.HasValue && enableMetadataLookup && !tmdbOverrides.ContainsKey(baseName))
                        {
                            // Used only when the year-free fallback is on: the provider's release
                            // date catches a wrong year in the title, its original title catches a
                            // title in another language. Either adds searches, so allow more time.
                            int? releaseDateYear = ExtractYearFromReleaseDate(vodInfo?.Info?.ReleaseDate);
                            string? originalTitle = CleanOriginalTitleForSearch(vodInfo?.Info?.OriginalName);
                            bool hasLookupHints = Plugin.Instance.Configuration.FallbackToYearlessLookup &&
                                                  (releaseDateYear.HasValue || originalTitle != null);

                            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            timeoutCts.CancelAfter(TimeSpan.FromSeconds(hasLookupHints ? 15 : 5));
                            try
                            {
                                autoLookupTmdbId = await _metadataLookup.LookupMovieTmdbIdAsync(movieName, year, releaseDateYear, originalTitle, timeoutCts.Token).ConfigureAwait(false);
                                if (!autoLookupTmdbId.HasValue)
                                {
                                    Interlocked.Increment(ref unmatchedCount);
                                    unmatchedMovies.Add(baseName);
                                }
                            }
                            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                            {
                                lookupFailed = true;
                                _logger.LogWarning("Metadata lookup timed out for movie: {MovieName}", movieName);
                                Interlocked.Increment(ref unmatchedCount);
                                unmatchedMovies.Add(baseName);
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            {
                                lookupFailed = true;
                                _logger.LogWarning(ex, "Metadata lookup failed for movie: {MovieName}", movieName);
                                Interlocked.Increment(ref unmatchedCount);
                                unmatchedMovies.Add(baseName);
                            }
                        }

                        if (ShouldSkipUnmatchedMovie(
                            provider.SkipUnmatchedMovies,
                            tmdbOverrides.ContainsKey(baseName),
                            providerTmdbId,
                            autoLookupTmdbId,
                            existingFolderName: null))
                        {
                            if (lookupFailed || providerDidNotAnswer)
                            {
                                _logger.LogWarning("Deferring unmatched movie skip due to lookup/provider failure: {MovieName}", baseName);
                                Interlocked.Increment(ref errors);
                                Interlocked.Increment(ref moviesSkipped);
                                failedItems.Add(new FailedItem
                                {
                                    ItemType = "Movie",
                                    ItemId = stream.StreamId,
                                    Name = stream.Name,
                                    ErrorMessage = providerDidNotAnswer
                                        ? "Provider movie info request failed while verifying TMDB match"
                                        : "TMDB metadata lookup failed or timed out",
                                });
                                return;
                            }

                            _logger.LogDebug("Skipping unmatched movie (SkipUnmatchedMovies=true): {MovieName}", baseName);
                            Interlocked.Increment(ref moviesSkipped);
                            return;
                        }

                        folderName = BuildMovieFolderName(movieName, year, tmdbOverrides, providerTmdbId, autoLookupTmdbId);

                        // Group on an id the provider gave or the user pinned, never on one a name
                        // lookup guessed: a lookup can hand a film and its remake the same id.
                        int? groupableTmdbId = tmdbOverrides.TryGetValue(baseName, out int pinnedTmdbId)
                            ? pinnedTmdbId
                            : providerTmdbId;

                        // The provider did not answer for this stream, but the title search found
                        // an id another stream's provider already confirmed. Writing it now would
                        // give it a folder of its own, and a sync never moves a folder, so the
                        // split would be permanent (GitHub #88). Leave it out of this run instead:
                        // a failed item stays out of the snapshot, so the next sync sees it as new
                        // and asks the provider again. Only a collision with a confirmed group
                        // defers; anything else is written as before, so a stream whose info call
                        // always fails still appears and is not re-fetched on every sync.
                        if (groupByTmdb
                            && providerDidNotAnswer
                            && !groupableTmdbId.HasValue
                            && autoLookupTmdbId.HasValue
                            && groupFolders.ContainsKey(autoLookupTmdbId.Value))
                        {
                            Interlocked.Increment(ref groupingDeferred);
                            groupingDeferredNames.Add(baseName);
                            failedItems.Add(new FailedItem
                            {
                                ItemType = "Movie",
                                ItemId = stream.StreamId,
                                Name = stream.Name,
                                ErrorMessage = $"Provider did not return movie info. Not written, so it can join the TMDB {autoLookupTmdbId.Value} group on the next sync",
                            });
                            return;
                        }

                        if (groupByTmdb && groupableTmdbId.HasValue && IsUsableMetadataId(groupableTmdbId.Value))
                        {
                            var group = groupFolders.GetOrAdd(groupableTmdbId.Value, (stream.StreamId, folderName));
                            joinedGroupFolder = group.OwnerStreamId != stream.StreamId;
                            groupOwnerStreamId = group.OwnerStreamId;
                            folderName = group.FolderName;
                        }
                    }

                    movieIdentities[stream.StreamId] = BuildMovieIdentity(
                        folderName,
                        baseName,
                        existingFolderName != null,
                        tmdbOverrides,
                        providerTmdbId,
                        autoLookupTmdbId) with { GroupOwnerStreamId = groupOwnerStreamId };

                    // Build STRM URLs and filenames — Dispatcharr multi-stream or standard single-stream
                    var strmEntries = new List<(string StreamUrl, string StrmFileName)>();
                    // A value that is not a uuid would go into the STRM URL as is; fall back to
                    // the Xtream URL instead.
                    if (enableDispatcharrMode &&
                        dispatcharrCache.TryGetValue(stream.StreamId, out var movieProviderInfo) &&
                        DispatcharrChannelMap.IsUuid(movieProviderInfo.Uuid))
                    {
                        var providers = movieProviderInfo.Providers;
                        string uuid = movieProviderInfo.Uuid;
                        for (int i = 0; i < providers.Count; i++)
                        {
                            // EffectiveDispatcharrBaseUrl, not the Xtream base. Every REST call in
                            // this method already uses it, and a setup where Dispatcharr lives on a
                            // different host is the entire reason that field exists (GitHub #83).
                            // This line asked one host for the uuid and pointed the STRM file at
                            // another (GitHub #113).
                            string providerStreamUrl = $"{provider.EffectiveDispatcharrBaseUrl}/proxy/vod/movie/{uuid}?stream_id={providers[i].StreamId}";
                            // The language label leads, so all of one language's providers stay
                            // together in the picker: "DE", "DE Version 2".
                            string strmFileName = BuildMovieStrmFileName(
                                folderName,
                                VersionLanguageLabeler.Combine(languageLabel, i == 0 ? null : $"Version {i + 1}"),
                                provider.RegexRemovalPatterns);
                            strmEntries.Add((providerStreamUrl, strmFileName));
                        }
                    }
                    else
                    {
                        string streamUrl = MovieStreamUrl(connectionInfo, stream.StreamId, stream.ContainerExtension);
                        string strmFileName = BuildMovieStrmFileName(folderName, versionLabel, provider.RegexRemovalPatterns);
                        strmEntries.Add((streamUrl, strmFileName));
                    }

                    // One stream per version label (Mirco 16.11.): a second stream with this label is
                    // not written, the lowest stream id keeps the file. Not in Dispatcharr mode at all:
                    // whether a stream goes through Dispatcharr is only known once it is fetched, so an
                    // incremental run could not tell which unchanged streams wait on a label, and a
                    // label whose holder left would have no one to go to.
                    // Only in a folder named by a TMDB id: that the streams are one film is then
                    // established. Two films that share a title and have no id share a folder too,
                    // and dropping one would lose a film, not a spare stream (CodeRabbit on #207).
                    bool oneStreamPerLabel = groupByTmdb
                        && provider.OneStreamPerVersionLabel
                        && languageLabel != null
                        && !enableDispatcharrMode
                        && FolderIdentity.TryParseTmdbId(folderName, out _);

                    bool anyCreated = false;
                    bool anyUpdated = false;
                    bool allSkipped = true;
                    string? firstPosterPath = null;
                    string? firstTargetFolder = targetFolders.Count > 0 ? targetFolders.First() : null;

                    // Sync to each target folder
                    foreach (var targetFolder in targetFolders)
                    {
                        string movieBasePath = string.IsNullOrEmpty(targetFolder)
                            ? moviesPath
                            : Path.Combine(moviesPath, targetFolder);
                        string movieFolder = Path.Combine(movieBasePath, folderName);

                        // One folder holds one primary file, named like the folder, and every other
                        // stream that lands there keeps its own file under "<name> - <stream id>".
                        // That covers a guest of a TMDB group and equally two streams that share a
                        // title without an id. The role is decided once per folder, not per file, so
                        // a stream with several Dispatcharr files keeps all of them on one side.
                        // With a language label the guest's file name carries its own label ("… - EN"),
                        // so it only collides with the owner when both have the same label. It then
                        // claims its own name like any primary and falls back to "<name> - <stream id>"
                        // only when that name is taken; the version picker shows "EN", not "EN - 123".
                        bool guestHasOwnName = joinedGroupFolder && languageLabel != null;
                        bool asAlternative = joinedGroupFolder && !guestHasOwnName;

                        // The stream whose primary this one is waiting behind: the owner of the TMDB
                        // group it joined, or the stream the file on disk names. Null when the holder
                        // is another stream of this run. Only the complete catalogue says whether it
                        // is still listed, so the roles are settled after the last batch.
                        int? waitsOn = asAlternative ? groupOwnerStreamId : null;
                        string primaryPath = Path.Combine(movieFolder, strmEntries[0].StrmFileName);
                        bool primaryHeld = false;
                        bool versionDropped = false;
                        if (!asAlternative)
                        {
                            // A primary left on disk by an earlier run stays with its stream, whatever
                            // order the parallel loop reaches them in, as long as that stream is
                            // listed. Written as an alternative for now: if the stream turns out to be
                            // gone, the settle step hands the primary over in place. Otherwise the
                            // first stream to claim the name holds it for now, and the settle step
                            // gives it to the lowest stream id of a folder this run wrote.
                            // With one stream per label there is no alternative: the stream is a
                            // candidate for the label's file instead, which the settle step gives to
                            // the lowest listed id. A file of another provider keeps the old way.
                            int? onDisk = StrmOwnerOnDisk(primaryPath, stream.StreamId, owners);
                            if (onDisk is int otherStream)
                            {
                                if (oneStreamPerLabel && otherStream != StrmOwnerResolver.OtherProvider)
                                {
                                    versionDropped = true;
                                }
                                else
                                {
                                    asAlternative = true;
                                    waitsOn = otherStream == StrmOwnerResolver.OtherProvider ? null : otherStream;
                                }
                            }
                            else if (claimedPaths.TryAdd(primaryPath, 0))
                            {
                                primaryHeld = true;
                                roleLedger.RegisterPrimary(
                                    primaryPath,
                                    stream.StreamId,
                                    established: owners.OwnerOf(ReadStrmUrl(primaryPath)) == stream.StreamId);
                            }
                            else if (oneStreamPerLabel)
                            {
                                versionDropped = true;
                            }
                            else
                            {
                                asAlternative = true;
                            }
                        }

                        if (versionDropped)
                        {
                            // Not written. A file this stream wrote before in this folder, typically
                            // "… - DE - <id>.strm" from before the setting, goes after the last batch:
                            // orphan cleanup may be off, and an unchanged run protects any file naming
                            // the stream. Not now, as the holder may turn out to be gone in a run that
                            // cannot hand its file over.
                            roleLedger.RegisterCandidate(primaryPath, stream.StreamId, strmEntries[0].StreamUrl);
                            droppedForLabel.Add((movieFolder, stream.StreamId, primaryPath));
                            Interlocked.Increment(ref movieVersionsDropped);
                            continue;
                        }

                        // The files of this stream in this folder that hold its URL after this run.
                        var ownFilesNow = new List<string>();

                        foreach (var (streamUrl, strmFileName) in strmEntries)
                        {
                        string strmPath = Path.Combine(movieFolder, strmFileName);

                        // TryAdd fails when another stream in this run already wrote this exact
                        // path. The name is built from the folder name and the version label only,
                        // so two streams sharing a title and a quality tag produce the same one.
                        // Writing anyway would silently replace the other stream's file: the
                        // File.Exists branch below compares content against a URL that embeds the
                        // stream id, so it can never match across two streams and always falls
                        // through to the overwrite. Refuse instead, and count it.
                        // A guest in someone else's folder takes its file name from that folder, so
                        // it would collide with the title that named it. That is the feature working,
                        // not a provider quirk: keep both and tell them apart by stream id. The
                        // owner keeps the plain name, so neither file is renamed on a later sync.
                        if (asAlternative)
                        {
                            string plainPath = strmPath;
                            string? alternativePath = AlternativePath(movieFolder, strmFileName, stream.StreamId, owners);
                            if (alternativePath is null)
                            {
                                // The name is taken by a file whose URL belongs to another stream or
                                // provider, for instance a tag inherited from a provider that was
                                // removed. Leave it alone: it is neither registered nor protected
                                // here, so cleanup judges it by its own owner. Recorded as failed so
                                // the snapshot leaves the stream out and the next incremental sync
                                // treats it as new, once the blocking file has been cleaned up.
                                Interlocked.Increment(ref nameCollisions);
                                failedItems.Add(new FailedItem
                                {
                                    ItemType = "Movie",
                                    ItemId = stream.StreamId,
                                    Name = stream.Name,
                                    ErrorMessage = $"STRM name collision: {Path.GetFileName(plainPath)} has an alternative held by another stream or provider. Not written, so the next sync retries it",
                                });
                                _logger.LogWarning(
                                    "STRM name collision for movie {MovieName}: the alternative file of stream {StreamId} is held by another stream or provider; refusing to overwrite it",
                                    baseName,
                                    stream.StreamId);
                                continue;
                            }

                            strmPath = alternativePath;
                            // A guest with its own label that only shares that label with another
                            // stream is a same-name pair, not a guest waiting on the owner, so the
                            // lowest stream id gets the plain name as for any such pair.
                            roleLedger.RegisterAlternative(plainPath, stream.StreamId, strmPath, waitsOn, joinedGroupFolder && !guestHasOwnName, processed: true);
                        }

                        // Only now, once the final name is known. Protecting the pre-rename path
                        // would mark the folder owner's file as still wanted by a guest, so a
                        // departed owner's file would never be cleaned up (codex review).
                        syncedFiles.TryAdd(strmPath, 0);

                        if (!(primaryHeld && string.Equals(strmPath, primaryPath, StringComparison.Ordinal)) && !claimedPaths.TryAdd(strmPath, 0))
                        {
                            Interlocked.Increment(ref nameCollisions);
                            _logger.LogWarning(
                                "STRM name collision for movie {MovieName}: {Path} was already claimed by another stream in this run; refusing to overwrite it with stream {StreamId}",
                                baseName,
                                strmPath,
                                stream.StreamId);
                            continue;
                        }

                        if (File.Exists(strmPath))
                        {
                            if (StrmContentMatches(strmPath, streamUrl))
                            {
                                ownFilesNow.Add(strmPath);
                                continue;
                            }

                            // Stream URL changed, update the STRM file
                            await File.WriteAllTextAsync(strmPath, streamUrl, ct).ConfigureAwait(false);
                            ownFilesNow.Add(strmPath);
                            anyUpdated = true;
                            allSkipped = false;
                            continue;
                        }

                        allSkipped = false;

                        // Create movie folder
                        Directory.CreateDirectory(movieFolder);

                        // Write STRM file
                        try
                        {
                            await File.WriteAllTextAsync(strmPath, streamUrl, ct).ConfigureAwait(false);
                            ownFilesNow.Add(strmPath);
                            anyCreated = true;
                            roleLedger.NoteCreated(strmPath);
                        }
                        catch (IOException) when (File.Exists(strmPath))
                        {
                            // File was created by another thread/process, skip
                            continue;
                        }
                        catch
                        {
                            // The claim is only worth holding if this stream actually produced the
                            // file. Keeping it after a failed create would refuse a later duplicate
                            // that might have succeeded, and the name would end up with no STRM at
                            // all. Hand it back and let the original handler count the error.
                            claimedPaths.TryRemove(strmPath, out _);
                            throw;
                        }

                        _logger.LogDebug("Created movie STRM: {StrmPath}", strmPath);
                        } // end strmEntries foreach

                        // A label change renames the stream's file: labels turned on or off, or a
                        // rule changed. The file it wrote before is removed here, once the current one
                        // holds the URL: orphan cleanup may be off or held back by its threshold, and
                        // an unchanged run protects any file whose URL is the stream's, so both would
                        // stay (CodeRabbit). Only while labels may have renamed it (see removeSupersededFiles).
                        if (removeSupersededFiles && ownFilesNow.Count > 0)
                        {
                            RemoveSupersededStrm(movieFolder, stream.StreamId, ownFilesNow, claimedPaths, owners, supersededFiles);
                        }

                        // Write NFO with provider ID and/or media info (only for first target folder)
                        if (anyCreated && firstTargetFolder == targetFolder)
                        {
                            int? effectiveTmdbId = tmdbOverrides.TryGetValue(baseName, out int overrideTmdbId)
                                ? overrideTmdbId
                                : (providerTmdbId ?? autoLookupTmdbId);

                            VideoInfo? nfoVideo = null;
                            AudioInfo? nfoAudio = null;
                            int? nfoDurationSecs = null;
                            bool vodInfoFetchFailed = false;

                            if (enableProactiveMediaInfo)
                            {
                                try
                                {
                                    // Reuse vodInfo if already fetched, otherwise fetch now
                                    if (vodInfo == null)
                                    {
                                        vodInfo = await GetMovieAdvancedInfoAsync(provider, connectionInfo, enableDispatcharrMode, stream.StreamId, ct)
                                            .ConfigureAwait(false);
                                    }

                                    nfoVideo = vodInfo?.Info?.Video;
                                    nfoAudio = vodInfo?.Info?.Audio;
                                    nfoDurationSecs = vodInfo?.Info?.DurationSecs;
                                }
                                catch (OperationCanceledException)
                                {
                                    throw;
                                }
                                catch (Exception ex)
                                {
                                    // Debug hid this: the write below still went ahead, just without plot,
                                    // genre, cast or artwork, and overwrote whatever a sibling version had
                                    // already written (GitHub #90). It is a Warning because the NFO that
                                    // results is measurably worse than the one the provider could give.
                                    vodInfoFetchFailed = true;
                                    _logger.LogWarning(ex, "Failed to fetch VOD info for NFO: {StreamId}", stream.StreamId);
                                }
                            }

                            var nfoPath = Path.Combine(movieFolder, $"{folderName}.nfo");

                            // Every version of a title (V1/V2/V3) resolves to the same folder and so to
                            // this same NFO path, and they are processed concurrently. Two guards, both
                            // from GitHub #90:
                            //
                            // A failed metadata fetch must not replace a good file. The write would
                            // otherwise go ahead with plot, cast and artwork missing and win by being
                            // last. This one also holds across runs, which the claim below cannot.
                            if (vodInfoFetchFailed && File.Exists(nfoPath))
                            {
                                _logger.LogWarning(
                                    "Keeping the existing NFO for {MovieName}: metadata fetch failed for stream {StreamId}, so writing would strip it",
                                    baseName,
                                    stream.StreamId);
                            }
                            else if (!claimedPaths.TryAdd(nfoPath, 0))
                            {
                                // A sibling version already wrote it in this run. NfoWriter truncates and
                                // rewrites, so letting both through interleaves them into a short file.
                                _logger.LogDebug(
                                    "NFO {NfoPath} already written by another stream in this run; stream {StreamId} skips it",
                                    nfoPath,
                                    stream.StreamId);
                            }
                            else
                            {
                                bool nfoWritten;
                                try
                                {
                                    nfoWritten = await NfoWriter.WriteMovieNfoAsync(
                                    nfoPath,
                                    movieName,
                                    nfoVideo,
                                    nfoAudio,
                                    nfoDurationSecs,
                                    effectiveTmdbId,
                                    year,
                                    ct,
                                    plot: vodInfo?.Info?.Plot,
                                    genre: vodInfo?.Info?.Genre,
                                    director: vodInfo?.Info?.Director,
                                    cast: vodInfo?.Info?.Cast,
                                    country: vodInfo?.Info?.Country,
                                    rating: vodInfo?.Info?.Rating,
                                    premiered: vodInfo?.Info?.ReleaseDate,
                                    youtubeTrailerId: vodInfo?.Info?.YoutubeTrailer,
                                    dateAdded: AddedDateParser.Parse(stream.Added),
                                    posterUrl: vodInfo?.Info?.MovieImage ?? stream.StreamIcon,
                                    backdropUrl: vodInfo?.Info?.BackdropPaths.FirstOrDefault(),
                                    genres: genreNormalizer).ConfigureAwait(false);
                                }
                                catch
                                {
                                    // Same reasoning as the STRM claim: a claim is only worth holding
                                    // once the file exists, otherwise a later version that could have
                                    // succeeded is refused and the folder ends up with no NFO at all.
                                    claimedPaths.TryRemove(nfoPath, out _);
                                    throw;
                                }

                                if (vodInfoFetchFailed || !nfoWritten)
                                {
                                    // Either this stream had nothing to write, or NfoWriter decided
                                    // there was not enough data to be worth a file. Holding the claim
                                    // would make the outcome depend on which version happened to run
                                    // first; releasing it lets a sibling with real metadata write,
                                    // while the File.Exists guard above stops the reverse.
                                    claimedPaths.TryRemove(nfoPath, out _);
                                }
                            }
                        }

                        // Download artwork for unmatched movies (only for first target folder)
                        if (firstTargetFolder == targetFolder &&
                            !providerTmdbId.HasValue && !autoLookupTmdbId.HasValue && !tmdbOverrides.ContainsKey(baseName) &&
                            provider.DownloadArtworkForUnmatched && !string.IsNullOrEmpty(stream.StreamIcon))
                        {
                            var posterExt = GetImageExtension(stream.StreamIcon);
                            var posterPath = Path.Combine(movieFolder, $"poster{posterExt}");
                            await DownloadImageAsync(stream.StreamIcon, posterPath, ct).ConfigureAwait(false);
                            firstPosterPath = posterPath;
                        }

                        // Copy artwork to additional folders
                        else if (firstPosterPath != null && File.Exists(firstPosterPath))
                        {
                            var posterExt = Path.GetExtension(firstPosterPath);
                            var posterPath = Path.Combine(movieFolder, $"poster{posterExt}");
                            try
                            {
                                File.Copy(firstPosterPath, posterPath, overwrite: false);
                            }
                            catch (IOException)
                            {
                                // File already exists or copy failed, continue
                            }
                        }
                    }

                    if (anyCreated)
                    {
                        Interlocked.Increment(ref moviesCreated);
                    }
                    else if (anyUpdated)
                    {
                        Interlocked.Increment(ref moviesUpdated);
                    }
                    else if (allSkipped)
                    {
                        Interlocked.Increment(ref moviesSkipped);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to create STRM for movie: {MovieName}", stream.Name);
                    Interlocked.Increment(ref errors);
                    Interlocked.Increment(ref moviesSkipped);
                    failedItems.Add(new FailedItem
                    {
                        ItemType = "Movie",
                        ItemId = stream.StreamId,
                        Name = stream.Name,
                        ErrorMessage = ex.Message,
                    });
                }
                finally
                {
                    CurrentProgress.IncrementItemsProcessed();
                    CurrentProgress.MoviesCreated = moviesCreated;
                    CurrentProgress.MoviesUpdated = moviesUpdated;
                }
            }).ConfigureAwait(false);

            // Update batch progress
            CurrentProgress.IncrementCategoriesProcessed();

            // Allow GC to reclaim batch memory
            batchMovies.Clear();
            streamBag = null!;
        } // End of batch loop

        // After every batch, because a movie of an unread category may still have been listed
        // under another category, and then it was written normally.
        // Before the role ledger settles: the files kept here are in syncedFiles by then, so a new
        // stream that wrote an alternative next to a kept primary does not take it over.
        int keptForUnread = KeepItemsOfUnreadCategories(
            "VOD",
            provider,
            categories,
            categoryItemCounts,
            failedCategoryIds,
            selection.ShouldSync,
            unread.PreviousSnapshot?.Movies,
            m => m.CategoryId,
            unread.PreviousSnapshot?.UnreadMovieCategoriesSince,
            id => processedStreamIds.ContainsKey(id),
            id => ContentExclusionFilter.IsExcluded(excludedVodSet, id),
            unread.MovieCategoryIds,
            unread.MovieCategoriesSince,
            (id, entry) =>
            {
                // Own files only: a group's folder also holds guests from categories that did
                // answer, and one they no longer list must still be cleaned up (codex review).
                // Every mapped folder, not only the recorded category's: the snapshot keeps one
                // category per movie, and in Multiple folder mode a movie listed in several has a
                // copy in each. Own files only, so other streams' copies are not affected.
                KeepExistingMovieFiles(entry.Name, id, AllMappedCategories(folderMappings, entry.CategoryId), provider, moviesPath, folderMappings, existingMovieFolders, unread.PreviousSnapshot, syncedFiles, roleLedger, owners, ownFilesOnly: true);
                unread.KeptMovies[id] = entry;
            },
            (id, entry) => KeepExistingMovieFiles(entry.Name, id, [entry.CategoryId], provider, moviesPath, folderMappings, existingMovieFolders, unread.PreviousSnapshot, syncedFiles, roleLedger, owners, ownFilesOnly: true));
        result.MoviesKeptForUnreadCategories += keptForUnread;

        // Every category batch is in, so the catalogue is complete now. A category that could not be
        // fetched leaves it incomplete, and then no stream counts as gone: it may be in that category.
        // A movie kept for an unread category is still listed as far as this run knows, so it counts
        // as present and keeps its primary (GitHub #171).
        roleLedger.SetCatalogue(processedStreamIds.Keys.Concat(unread.KeptMovies.Keys), categoryFetchFailures == 0);
        unread.MovieListingComplete = categoryFetchFailures == 0 && categories.Count > 0;
        if (categoryFetchFailures > 0)
        {
            _logger.LogWarning(
                "{Count} VOD categories could not be fetched, so no movie primary is handed over or promoted this sync: a stream that looks gone may only be in a category that failed",
                categoryFetchFailures);
        }

        // The earlier files of streams dropped for their label, typically a file of a label the stream
        // no longer has, which may free that label for another stream. With every category read they
        // go before the handover below, so a freed label can be handed over in this run. The stream's
        // own alternative of the label it waits on stays until after the handover (below).
        if (categoryFetchFailures == 0)
        {
            foreach (var (droppedFolder, droppedStream, labelPath) in droppedForLabel)
            {
                RemoveSupersededStrm(
                    droppedFolder,
                    droppedStream,
                    OwnAlternativesOfLabel(droppedFolder, Path.GetFileName(labelPath), droppedStream, owners),
                    claimedPaths,
                    owners,
                    supersededFiles);
            }
        }

        // Streams that wrote an alternative next to the primary of a stream the provider no longer
        // lists take that file over in place, and the lowest stream id of a folder this sync wrote
        // gets the plain name. Both need the whole catalogue, which no single batch has.
        foreach (var change in roleLedger.SettleNewStreams(syncedFiles, claimedPaths))
        {
            if (change.Kind == "handover")
            {
                _logger.LogInformation(
                    "Movie STRM version handed over: stream {StreamId} holds {Primary}, was stream {Previous}",
                    change.StreamId,
                    Path.GetFileName(change.PrimaryPath),
                    change.PreviousStreamId);

                // A label's file changing hands says nothing about the folder, unless the stream
                // that left was the group's owner and the new holder was its guest.
                if (change.PreviousStreamId is int previous
                    && !roleLedger.IsListed(previous)
                    && EffectiveMovieIdentity(movieIdentities, groupingHint, change.StreamId).GroupOwnerStreamId == previous)
                {
                    ReassignGroupOwner(change.StreamId, allCollectedMovies, movieIdentities, groupingHint);
                }

                Interlocked.Increment(ref moviesUpdated);
                continue;
            }

            _logger.LogInformation(
                "Movie STRM role settled ({Kind}): stream {StreamId} holds {Primary}, moved from {Previous}",
                change.Kind,
                change.StreamId,
                Path.GetFileName(change.PrimaryPath),
                Path.GetFileName(change.PreviousPath));
            ReassignGroupOwner(change.StreamId, allCollectedMovies, movieIdentities, groupingHint);

            // The alternative this stream wrote was counted as a new movie, but the takeover only rewrote
            // an existing primary in place, which is an update.
            if (change.Kind == "takeover" && moviesCreated > 0)
            {
                moviesCreated--;
                moviesUpdated++;
            }
        }

        // A dropped stream's alternative of the label it waits on, typically "… - EN - <id>.strm" from
        // before the setting. It goes once the label's file names a stream that is still listed, so
        // the film keeps a playable file for that label; that stream may be the dropped one itself,
        // when the handover gave it the label. That is known only after the handover above, and
        // only with every category read: a run that could not hand the label over, or whose
        // handover failed, keeps the stream's files, as orphan cleanup may take the departed
        // holder's file (CodeRabbit on #207).
        foreach (var (droppedFolder, droppedStream, labelPath) in droppedForLabel)
        {
            if (categoryFetchFailures == 0
                && File.Exists(labelPath)
                && owners.OwnerOf(ReadStrmUrl(labelPath)) is int labelHolder
                && roleLedger.IsListed(labelHolder))
            {
                RemoveSupersededStrm(droppedFolder, droppedStream, [], claimedPaths, owners, supersededFiles);
            }
            else
            {
                ProtectOwnStrmFilesIn(droppedFolder, droppedStream, syncedFiles);
            }
        }

        // Update result with thread-safe counters
        result.MoviesCreated += moviesCreated;
        result.MoviesUpdated += moviesUpdated;
        result.MoviesSkipped += moviesSkipped;
        result.MovieNameCollisions += nameCollisions;
        result.MovieVersionsDropped += movieVersionsDropped;
        if (movieVersionsDropped > 0)
        {
            _logger.LogInformation("{Count} movie STRM files not written: another stream holds their version label (one stream per label)", movieVersionsDropped);
        }

        result.MoviesDeferredForGrouping += groupingDeferred;
        result.AddErrors(errors);
        result.AddFailedItems(failedItems);
        result.MoviesUnmatched = unmatchedCount;

        if (nameCollisions > 0)
        {
            _logger.LogWarning(
                "{Count} movie STRM files were not written because a different provider stream had already claimed the same name. The provider is offering duplicate streams that share a title and a quality tag.",
                nameCollisions);
        }

        if (groupingDeferred > 0)
        {
            _logger.LogWarning(
                "{Count} movies were not written because the provider did not return their info, and without it they cannot join the TMDB group their title matches. The next sync asks again. Examples: {Examples}",
                groupingDeferred,
                string.Join(", ", groupingDeferredNames.OrderBy(n => n, StringComparer.Ordinal).Take(5)));
        }

        // Log unmatched movies
        if (unmatchedCount > 0)
        {
            _logger.LogInformation("Movies without TMDb match: {Count} items", unmatchedCount);
            foreach (var movie in unmatchedMovies.OrderBy(m => m))
            {
                _logger.LogInformation("  Unmatched movie: {MovieName}", movie);
            }
        }

        CurrentProgress.MoviePhase = string.Empty;
    }

    private async Task SyncSeriesAsync(
        ProviderConfig provider,
        string seriesPath,
        ConcurrentDictionary<string, byte> claimedPaths,
        ConcurrentDictionary<string, byte> syncedFiles,
        SyncResult result,
        ContentSnapshot? previousSnapshot,
        ContentSnapshot? hintSnapshot,
        ConcurrentBag<Series> allCollectedSeries,
        ConcurrentDictionary<int, SeriesStreamInfo> allSeriesInfoDict,
        ConcurrentDictionary<int, ItemIdentity> seriesIdentities,
        UnreadCategories unread,
        CancellationToken cancellationToken)
    {
        var connectionInfo = new ConnectionInfo(provider.BaseUrl, provider.Username, provider.Password);

        // Every episode URL this provider writes starts with this (see the write loop below).
        var seriesUrlPrefix = $"{connectionInfo.BaseUrl}/series/{connectionInfo.UserName}/{connectionInfo.Password}/";
        var globalConfig = Plugin.Instance.Configuration;
        var categories = await _client.GetSeriesCategoryAsync(connectionInfo, cancellationToken).ConfigureAwait(false);
        var processedSeriesIds = new ConcurrentDictionary<int, bool>();

        // In Dispatcharr Mode, versions before 2.0.12.0 wrote series STRMs with ids Dispatcharr's
        // /series/ route does not accept (GitHub #153). The incremental filter and every smart
        // skip below decide from the snapshot or from what is on disk, so none of them would ever
        // rewrite those files. One pass with all of them off reads every series again.
        var enableDispatcharrMode = provider.EnableDispatcharrMode && !string.IsNullOrEmpty(provider.DispatcharrApiUser);
        var repairSeriesIds = SeriesIdsNeedRepair(provider, hintSnapshot);
        // Smart skip judges a series by its snapshot entry or its file count, not by the URLs in its
        // files, so after a login change it would keep the old login in every episode file.
        var loginChanged = LoginChanged(provider, unread.PreviousSnapshot ?? hintSnapshot);
        var smartSkipSeries = provider.SmartSkipExisting && !repairSeriesIds && !loginChanged;
        if (loginChanged && provider.SmartSkipExisting)
        {
            _logger.LogInformation("Provider login changed, re-reading every series once so its episode files get the new one");
        }

        if (repairSeriesIds)
        {
            _logger.LogInformation("Re-reading every series once to correct episode ids written in Dispatcharr Mode by earlier versions (GitHub #153)");
        }

        // Parse folder mappings (category ID → folder names) - only in Multiple folder mode.
        // This has to come before the category filter, because in Multiple folder mode the
        // mappings are also what decides which categories are in scope at all.
        var folderMappings = new Dictionary<int, List<string>>();
        if (IsMultipleFolderMode(provider.SeriesFolderMode))
        {
            folderMappings = ParseFolderMappings(provider.SeriesFolderMappings);
            if (folderMappings.Count > 0)
            {
                _logger.LogInformation("Multiple folder mode: loaded series folder mappings for {Count} categories", folderMappings.Count);
            }
        }

        // Filter categories down to the configured selection
        var selection = ResolveCategorySelection(
            provider.SeriesFolderMode,
            folderMappings,
            provider.SelectedSeriesCategoryIds,
            provider.SeriesCategoriesMode);

        if (selection.SyncsNothing)
        {
            _logger.LogWarning(
                "No series will be synced for provider '{Provider}': Multiple folder mode is on but no category is assigned to any folder. Assign categories to your series folders, or switch to Single folder mode.",
                provider.Name);
        }

        var filteredCategories = categories.Where(c => selection.ShouldSync(c.CategoryId)).ToList();
        var skippedCount = categories.Count - filteredCategories.Count;
        if (skippedCount > 0)
        {
            _logger.LogInformation("Filtering Series categories: {Selected} selected, {Skipped} skipped", filteredCategories.Count, skippedCount);
        }

        // Warn about non-existent category IDs. The wording differs by mode: in Multiple folder
        // mode there is no "selected categories" list on screen, there are folders with categories
        // assigned to them.
        var existingCategoryIds = categories.Select(c => c.CategoryId).ToHashSet();
        var missingIds = selection.ConfiguredIds.Where(id => !existingCategoryIds.Contains(id)).ToList();
        if (missingIds.Count > 0)
        {
            if (IsMultipleFolderMode(provider.SeriesFolderMode))
            {
                _logger.LogWarning("Series folder mappings reference Series category IDs that no longer exist on the provider: {MissingIds}", string.Join(", ", missingIds));
            }
            else
            {
                _logger.LogWarning("Selected Series category IDs not found on provider: {MissingIds}", string.Join(", ", missingIds));
            }
        }

        // Configs written before v1.16.0.0 kept the folder mappings in a free-text box that was
        // independent of the category checkboxes, so the two can genuinely disagree. Every save
        // since then rewrites the selection from the folders, but a config that has not been saved
        // since can still name categories no folder covers. Those stop syncing here, so say which.
        if (IsMultipleFolderMode(provider.SeriesFolderMode))
        {
            var unassignedIds = (provider.SelectedSeriesCategoryIds ?? [])
                .Where(id => !selection.ConfiguredIds.Contains(id))
                .ToList();
            if (unassignedIds.Count > 0)
            {
                _logger.LogWarning(
                    "Multiple folder mode: {Count} previously selected Series category IDs are not assigned to any folder and will no longer be synced: {MissingIds}. Assign them to a folder to keep them.",
                    unassignedIds.Count,
                    string.Join(", ", unassignedIds));
            }
        }

        categories = filteredCategories;

        // Determine batch size - 0 means process all at once (legacy behavior).
        // Math.Max keeps the division below defined when the selection resolves to no categories
        // at all, which is now reachable from the config rather than only by accident: with
        // CategoryBatchSize 0 the fallback would be 0 too, and (int)Math.Ceiling(0.0 / 0.0) is a
        // NaN cast whose result the spec leaves undefined.
        var batchSize = provider.CategoryBatchSize > 0 ? provider.CategoryBatchSize : Math.Max(1, categories.Count);
        var totalBatches = (int)Math.Ceiling((double)categories.Count / batchSize);

        _logger.LogInformation(
            "Processing series from {Count} categories in {Batches} batch(es) of {BatchSize} (parallelism={Parallelism})...",
            categories.Count,
            totalBatches,
            batchSize,
            provider.SyncParallelism);

        CurrentProgress.SeriesPhase = "Syncing Series";
        CurrentProgress.AddTotalCategories(totalBatches);

        // Thread-safe counters (shared across batches)
        int seriesCreated = 0;
        int seriesSkipped = 0;
        int seasonsCreated = 0;
        int seasonsSkipped = 0;
        int episodesCreated = 0;
        int episodesUpdated = 0;
        int episodesSkipped = 0;
        int episodeNameCollisions = 0;
        int errors = 0;
        int smartSkipped = 0;
        int unmatchedCount = 0;
        var processedSeasons = new ConcurrentDictionary<string, bool>();
        var failedItems = new ConcurrentBag<FailedItem>();
        var unmatchedSeries = new ConcurrentBag<string>();

        // Parse folder ID overrides
        var tvdbOverrides = ParseFolderIdOverrides(provider.TvdbFolderIdOverrides);
        if (tvdbOverrides.Count > 0)
        {
            _logger.LogInformation("Loaded {Count} TVDb folder ID overrides", tvdbOverrides.Count);
        }

        var parallelism = Math.Max(1, provider.SyncParallelism);
        var enableMetadataLookup = globalConfig.EnableMetadataLookup;
        var enableProactiveMediaInfo = provider.EnableProactiveMediaInfo;
        var genreNormalizer = GenreNormalizer.FromConfiguration(globalConfig);
        _logger.LogInformation("Processing series with parallelism={Parallelism}, smartSkip={SmartSkip}, metadataLookup={MetadataLookup}, proactiveMediaInfo={ProactiveMediaInfo}", parallelism, provider.SmartSkipExisting, enableMetadataLookup, enableProactiveMediaInfo);

        // Pre-scan existing series folders for fast skip-before-API-call detection
        // seriesFolderLookup provides O(1) lookup by (parentDir, baseName) instead of O(N) linear scan
        //
        // Built whatever the settings say. It was skipped with smart skip and orphan cleanup both
        // off, as if only they read it, but the write path resolves every series folder through it
        // too: without it a series whose id changed (the provider starts sending a TMDB id, a name
        // lookup succeeds where it failed before) was written to a second folder named after the
        // new id, next to the one it already had. And the incremental filter judges a series
        // complete by the count recorded here, so with the index empty it re-read every series on
        // every run.
        var existingSeriesFolderCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var seriesFolderLookup = new Dictionary<string, (string Path, int Count)>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(seriesPath))
        {
            CurrentProgress.Phase = "Scanning existing series";
            _logger.LogInformation("Pre-scanning existing series folders...");

            // Scan all series directories and count STRM files
            var scanDirs = new List<string> { seriesPath };
            if (folderMappings.Count > 0)
            {
                foreach (var subfolder in folderMappings.Values.SelectMany(v => v).Distinct())
                {
                    var subPath = Path.Combine(seriesPath, subfolder);
                    if (Directory.Exists(subPath))
                    {
                        scanDirs.Add(subPath);
                    }
                }
            }

            foreach (var scanDir in scanDirs)
            {
                try
                {
                    foreach (var seriesDir in Directory.GetDirectories(scanDir))
                    {
                        var strmCount = Directory.GetFiles(seriesDir, "*.strm", SearchOption.AllDirectories).Length;
                        existingSeriesFolderCounts.TryAdd(seriesDir, strmCount);

                        // Build O(1) lookup: key = "parentDir|baseName" (without the id tag)
                        var folderName = Path.GetFileName(seriesDir);
                        var baseKey = FolderIdentity.StripIdTag(folderName);
                        var parentDir = Path.GetDirectoryName(seriesDir)!;
                        var lookupKey = parentDir + "|" + baseKey;
                        seriesFolderLookup.TryAdd(lookupKey, (seriesDir, strmCount));
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Error scanning series directory: {Dir}", scanDir);
                }
            }

            _logger.LogInformation("Found {Count} existing series folders", existingSeriesFolderCounts.Count);
        }

        int preApiSkipped = 0;

        // Build the per-provider Series exclusion set once; read-only inside the parallel fetch.
        var excludedSeriesSet = ContentExclusionFilter.BuildSet(provider.ExcludedSeriesIds);

        // What each category answered, as for movies (GitHub #171).
        var categoryItemCounts = new ConcurrentDictionary<int, int>();
        var failedCategoryIds = new ConcurrentDictionary<int, byte>();

        // Process categories in batches to reduce memory usage
        for (int batchIndex = 0; batchIndex < totalBatches; batchIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var batchCategories = categories
                .Skip(batchIndex * batchSize)
                .Take(batchSize)
                .ToList();

            _logger.LogInformation(
                "Processing series batch {Batch}/{Total} ({Count} categories)...",
                batchIndex + 1,
                totalBatches,
                batchCategories.Count);

            CurrentProgress.SeriesPhase = $"Collecting series (batch {batchIndex + 1}/{totalBatches})";

            // Cache for directory scans (per batch to limit memory)
            var directoryCache = new ConcurrentDictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);

            // Collect series from this batch of categories
            var batchSeries = new List<(Series Series, HashSet<int> CategoryIds)>();
            var batchCategoryMap = new ConcurrentDictionary<int, HashSet<int>>();
            var seriesBag = new ConcurrentBag<(Series Series, int CategoryId)>();

            await Parallel.ForEachAsync(
                batchCategories,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = parallelism,
                    CancellationToken = cancellationToken,
                },
                async (category, ct) =>
                {
                    try
                    {
                        var seriesList = await _client.GetSeriesByCategoryAsync(connectionInfo, category.CategoryId, ct)
                            .ConfigureAwait(false);
                        categoryItemCounts[category.CategoryId] = seriesList.Count;
                        foreach (var series in seriesList)
                        {
                            if (ContentExclusionFilter.IsExcluded(excludedSeriesSet, series.SeriesId))
                            {
                                continue;
                            }

                            seriesBag.Add((series, category.CategoryId));
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to fetch series for category {CategoryId} ({CategoryName})", category.CategoryId, category.CategoryName);
                        Interlocked.Increment(ref errors);
                        failedCategoryIds.TryAdd(category.CategoryId, 0);
                    }
                }).ConfigureAwait(false);

            // Process collected series to build category membership
            foreach (var (series, categoryId) in seriesBag)
            {
                if (processedSeriesIds.TryAdd(series.SeriesId, true))
                {
                    var categorySet = new HashSet<int> { categoryId };
                    batchCategoryMap[series.SeriesId] = categorySet;
                    batchSeries.Add((series, categorySet));
                }
                else if (batchCategoryMap.TryGetValue(series.SeriesId, out var existingCategories))
                {
                    lock (existingCategories)
                    {
                        existingCategories.Add(categoryId);
                    }
                }
            }

            _logger.LogInformation("Batch {Batch}: Found {Count} unique series", batchIndex + 1, batchSeries.Count);

            // Track all collected series for snapshot building
            foreach (var (series, _) in batchSeries)
            {
                allCollectedSeries.Add(series);
            }

            // Incremental sync: filter to only new/modified series
            if (previousSnapshot != null && !repairSeriesIds)
            {
                var unchangedSeries = new List<(Series Series, HashSet<int> CategoryIds)>();
                batchSeries = batchSeries.Where(s =>
                {
                    if (previousSnapshot.Series.TryGetValue(s.Series.SeriesId, out var prev))
                    {
                        // Use previous episode count for comparison - if LastModified changed,
                        // checksum will differ. This avoids the expensive series info API call.
                        var checksum = SnapshotService.CalculateChecksum(s.Series, prev.EpisodeCount);
                        if (prev.Checksum == checksum)
                        {
                            string seriesName = SanitizeFileName(s.Series.Name, provider.CustomTitleRemoveTerms);
                            int? year = ExtractYear(s.Series.Name);
                            string baseName = year.HasValue ? $"{seriesName} ({year})" : seriesName;

                            if (HasCompleteExistingSeriesFolders(seriesPath, baseName, s.CategoryIds, folderMappings, seriesFolderLookup, prev.EpisodeCount, prev.EpisodeNumbers, directoryCache))
                            {
                                unchangedSeries.Add(s);
                                return false; // Unchanged and locally complete
                            }

                            _logger.LogInformation(
                                "Incremental sync: repairing series {SeriesName} ({SeriesId}) because local STRM files are missing (expected at least {ExpectedCount})",
                                s.Series.Name,
                                s.Series.SeriesId,
                                prev.EpisodeCount);
                        }
                    }

                    return true; // New or modified series
                }).ToList();

                // Track existing STRM paths for unchanged series (orphan protection)
                foreach (var s in unchangedSeries)
                {
                    string seriesName = SanitizeFileName(s.Series.Name, provider.CustomTitleRemoveTerms);
                    int? year = ExtractYear(s.Series.Name);
                    string baseName = year.HasValue ? $"{seriesName} ({year})" : seriesName;

                    var targetFolders = BuildSeriesTargetFolders(s.CategoryIds, folderMappings);

                    foreach (var targetFolder in targetFolders)
                    {
                        string seriesBasePath = string.IsNullOrEmpty(targetFolder)
                            ? seriesPath
                            : Path.Combine(seriesPath, targetFolder);
                        var lookupKey = seriesBasePath + "|" + baseName;
                        if (seriesFolderLookup.TryGetValue(lookupKey, out var match))
                        {
                            // Count episodes and seasons for skipped series (dashboard totals)
                            Interlocked.Add(ref episodesSkipped, match.Count);
                            try
                            {
                                Interlocked.Add(ref seasonsSkipped, Directory.GetDirectories(match.Path, "Season *").Length);
                            }
                            catch (Exception)
                            {
                                // Ignore filesystem errors
                            }

                            try
                            {
                                foreach (var strm in Directory.GetFiles(match.Path, "*.strm", SearchOption.AllDirectories))
                                {
                                    syncedFiles.TryAdd(strm, 0);
                                }
                            }
                            catch (Exception)
                            {
                                // Ignore filesystem errors during orphan protection scan
                            }
                        }
                    }
                }

                var skipped = unchangedSeries.Count;
                if (skipped > 0)
                {
                    _logger.LogInformation("Incremental sync: skipping {Skipped} unchanged series, processing {Count} changed", skipped, batchSeries.Count);
                    Interlocked.Add(ref seriesSkipped, skipped);
                }
            }

            // Pre-fetch series info for series that will likely need processing
            // This separates API latency from file I/O for much faster throughput
            var seriesInfoCache = new ConcurrentDictionary<int, SeriesStreamInfo?>();
            {
                // Determine which series will NOT be smart-skipped (need API call)
                var seriesToPreFetch = batchSeries.Where(s =>
                {
                    if (!smartSkipSeries || hintSnapshot == null)
                    {
                        return true;
                    }

                    if (!hintSnapshot.Series.TryGetValue(s.Series.SeriesId, out var hintEntry) ||
                        hintEntry.EpisodeCount <= 0 ||
                        Math.Abs((s.Series.LastModified.GetValueOrDefault() - hintEntry.LastModified).TotalSeconds) >= 1)
                    {
                        return true; // Would not be smart-skipped
                    }

                    // Check if all target folders have matching content
                    string sName = SanitizeFileName(s.Series.Name, provider.CustomTitleRemoveTerms);
                    int? sYear = ExtractYear(s.Series.Name);
                    string sBase = sYear.HasValue ? $"{sName} ({sYear})" : sName;

                    var checkFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var catId in s.CategoryIds)
                    {
                        if (folderMappings.TryGetValue(catId, out var mapped))
                        {
                            foreach (var f in mapped)
                            {
                                checkFolders.Add(f);
                            }
                        }
                    }

                    if (checkFolders.Count == 0)
                    {
                        checkFolders.Add(string.Empty);
                    }

                    foreach (var folder in checkFolders)
                    {
                        string basePath = string.IsNullOrEmpty(folder) ? seriesPath : Path.Combine(seriesPath, folder);
                        var key = basePath + "|" + sBase;
                        if (!seriesFolderLookup.TryGetValue(key, out var m) || m.Count < hintEntry.EpisodeCount ||
                            !EpisodeNumberSet.FolderHasEvery(m.Path, hintEntry.EpisodeNumbers, directoryCache))
                        {
                            return true; // Would not be smart-skipped
                        }
                    }

                    return false; // Would be smart-skipped, no need to pre-fetch
                }).ToList();

                if (seriesToPreFetch.Count > 0)
                {
                    int preFetched = 0;
                    int preFetchTotal = seriesToPreFetch.Count;
                    _logger.LogInformation("Pre-fetching series info for {Count} series (batch {Batch}/{Total})...", preFetchTotal, batchIndex + 1, totalBatches);
                    CurrentProgress.SeriesPhase = $"Fetching series info (batch {batchIndex + 1}/{totalBatches}): 0/{preFetchTotal}";
                    await Parallel.ForEachAsync(
                        seriesToPreFetch,
                        new ParallelOptions
                        {
                            MaxDegreeOfParallelism = parallelism,
                            CancellationToken = cancellationToken,
                        },
                        async (seriesEntry, ct) =>
                        {
                            try
                            {
                                var info = await _client.GetSeriesStreamsBySeriesAsync(connectionInfo, seriesEntry.Series.SeriesId, ct).ConfigureAwait(false);
                                seriesInfoCache[seriesEntry.Series.SeriesId] = info;
                            }
                            catch (Exception ex)
                            {
                                _logger.LogDebug(ex, "Failed to pre-fetch series info: {SeriesId}", seriesEntry.Series.SeriesId);
                            }
                            finally
                            {
                                var count = Interlocked.Increment(ref preFetched);
                                string name = SanitizeFileName(seriesEntry.Series.Name, provider.CustomTitleRemoveTerms);
                                CurrentProgress.SeriesPhase = $"Fetching series info (batch {batchIndex + 1}/{totalBatches}): {name} ({count}/{preFetchTotal})";
                            }
                        }).ConfigureAwait(false);

                    _logger.LogInformation("Pre-fetched {Cached}/{Total} series infos (batch {Batch}/{TotalBatches})", seriesInfoCache.Count, preFetchTotal, batchIndex + 1, totalBatches);
                }
            }

            CurrentProgress.SeriesPhase = $"Syncing Series (batch {batchIndex + 1}/{totalBatches})";
            CurrentProgress.AddTotalItems(batchSeries.Count);

            // Process series in this batch
            await Parallel.ForEachAsync(
                batchSeries,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = parallelism,
                    CancellationToken = cancellationToken,
                },
                async (seriesEntry, ct) =>
                {
                var series = seriesEntry.Series;
                var categoryIds = seriesEntry.CategoryIds;

                try
                {
                    string seriesName = SanitizeFileName(series.Name, provider.CustomTitleRemoveTerms);
                    int? year = ExtractYear(series.Name);
                    string baseName = year.HasValue ? $"{seriesName} ({year})" : seriesName;

                    CurrentProgress.SeriesPhase = $"Syncing Series (batch {batchIndex + 1}/{totalBatches}): {baseName}";

                    // Pre-API smart skip: use snapshot hints to avoid expensive API call
                    // Check if all target folders already have this series with matching episode count
                    // Also verify LastModified hasn't changed to catch new episodes
                    // Compare at second precision since LastModified comes from Unix timestamp
                    if (smartSkipSeries && hintSnapshot != null &&
                        hintSnapshot.Series.TryGetValue(series.SeriesId, out var hintEntry) &&
                        hintEntry.EpisodeCount > 0 &&
                        Math.Abs((series.LastModified.GetValueOrDefault() - hintEntry.LastModified).TotalSeconds) < 1)
                    {
                        // Determine target folders for this series
                        var preCheckFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var categoryId in categoryIds)
                        {
                            if (folderMappings.TryGetValue(categoryId, out var mappedFolders))
                            {
                                foreach (var folder in mappedFolders)
                                {
                                    preCheckFolders.Add(folder);
                                }
                            }
                        }

                        if (preCheckFolders.Count == 0)
                        {
                            preCheckFolders.Add(string.Empty);
                        }

                        bool allFoldersComplete = true;
                        int preSkipEpisodes = 0;
                        int preSkipSeasons = 0;
                        foreach (var targetFolder in preCheckFolders)
                        {
                            string seriesBasePath = string.IsNullOrEmpty(targetFolder)
                                ? seriesPath
                                : Path.Combine(seriesPath, targetFolder);

                            // Find matching folder via O(1) lookup (baseName may have [tmdbid-X]/[tvdbid-X] suffix)
                            bool foundMatch = false;
                            var lookupKey = seriesBasePath + "|" + baseName;
                            if (seriesFolderLookup.TryGetValue(lookupKey, out var match) &&
                                match.Count >= hintEntry.EpisodeCount &&
                                EpisodeNumberSet.FolderHasEvery(match.Path, hintEntry.EpisodeNumbers, directoryCache))
                            {
                                foundMatch = true;
                                preSkipEpisodes += match.Count;
                                try
                                {
                                    preSkipSeasons += Directory.GetDirectories(match.Path, "Season *").Length;
                                }
                                catch (Exception)
                                {
                                    // Ignore filesystem errors
                                }

                                // Add existing files to synced set (for orphan protection)
                                try
                                {
                                    foreach (var strm in directoryCache.GetOrAdd(match.Path, path => Directory.GetFiles(path, "*.strm", SearchOption.AllDirectories)))
                                    {
                                        syncedFiles.TryAdd(strm, 0);
                                    }
                                }
                                catch (Exception)
                                {
                                    // Ignore filesystem errors during orphan protection scan
                                }
                            }

                            if (!foundMatch)
                            {
                                allFoldersComplete = false;
                                break;
                            }
                        }

                        if (allFoldersComplete)
                        {
                            // All folders have complete content - skip the expensive API call
                            Interlocked.Increment(ref seriesSkipped);
                            Interlocked.Increment(ref smartSkipped);
                            Interlocked.Increment(ref preApiSkipped);
                            Interlocked.Add(ref episodesSkipped, preSkipEpisodes);
                            Interlocked.Add(ref seasonsSkipped, preSkipSeasons);

                            // Re-use snapshot data for snapshot building (avoid API call)
                            allCollectedSeries.Add(series);
                            return;
                        }
                    }

                    // Fetch series info to get provider TMDB ID and episodes (use pre-fetched cache if available)
                    SeriesStreamInfo seriesInfo;
                    if (seriesInfoCache.TryGetValue(series.SeriesId, out var cachedInfo) && cachedInfo != null)
                    {
                        seriesInfo = cachedInfo;
                    }
                    else
                    {
                        seriesInfo = await _client.GetSeriesStreamsBySeriesAsync(connectionInfo, series.SeriesId, ct).ConfigureAwait(false);
                    }

                    // Track for snapshot building
                    allSeriesInfoDict[series.SeriesId] = seriesInfo;

                    // Early return if no episodes
                    if (seriesInfo.Episodes == null || seriesInfo.Episodes.Count == 0)
                    {
                        // Logged because this branch writes nothing and records no failure, so
                        // without it a series that never appears leaves no trace (GitHub #193).
                        _logger.LogInformation(
                            "Skipping series {SeriesName} ({SeriesId}): the provider returned no episodes for it",
                            series.Name,
                            series.SeriesId);
                        Interlocked.Increment(ref seriesSkipped);
                        // Note: ItemsProcessed is incremented in finally block
                        return;
                    }

                    // Try to get TMDB ID from provider
                    int? providerTmdbId = null;
                    if (!string.IsNullOrEmpty(seriesInfo.Info?.Tmdb) && int.TryParse(seriesInfo.Info.Tmdb, out int tmdbParsed))
                    {
                        providerTmdbId = tmdbParsed;
                    }

                    // Only do TVDB lookup if provider doesn't have TMDB ID and metadata lookup is enabled
                    int? autoLookupTvdbId = null;
                    if (!providerTmdbId.HasValue && enableMetadataLookup && !tvdbOverrides.ContainsKey(baseName))
                    {
                        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
                        try
                        {
                            autoLookupTvdbId = await _metadataLookup.LookupSeriesTvdbIdAsync(seriesName, year, timeoutCts.Token).ConfigureAwait(false);
                            if (!autoLookupTvdbId.HasValue)
                            {
                                Interlocked.Increment(ref unmatchedCount);
                                unmatchedSeries.Add(baseName);
                            }
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                        {
                            _logger.LogWarning("Metadata lookup timed out for series: {SeriesName}", seriesName);
                            Interlocked.Increment(ref unmatchedCount);
                            unmatchedSeries.Add(baseName);
                        }
                    }

                    string seriesFolderName = BuildSeriesFolderName(seriesName, year, tvdbOverrides, providerTmdbId, autoLookupTvdbId);

                    seriesIdentities[series.SeriesId] = BuildSeriesIdentity(
                        seriesFolderName,
                        baseName,
                        tvdbOverrides,
                        providerTmdbId,
                        autoLookupTvdbId);

                    // Determine target folders based on category mappings
                    var targetFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var categoryId in categoryIds)
                    {
                        if (folderMappings.TryGetValue(categoryId, out var mappedFolders))
                        {
                            foreach (var folder in mappedFolders)
                            {
                                targetFolders.Add(folder);
                            }
                        }
                    }

                    // If no folder mappings, sync to root series folder
                    if (targetFolders.Count == 0)
                    {
                        targetFolders.Add(string.Empty);
                    }

                    // Smart skip check with exact folder name (skip when no existing folders - initial scan).
                    // Not in Dispatcharr Mode: it compares file counts only, so a series whose STRMs
                    // carry the episode ids earlier versions wrote there (GitHub #153) would keep
                    // them. Without it the write loop below compares each file's contents and
                    // rewrites only the ones that differ.
                    if (smartSkipSeries && !enableDispatcharrMode && existingSeriesFolderCounts.Count > 0)
                    {
                        bool anyNeedsSync = false;
                        foreach (var targetFolder in targetFolders)
                        {
                            string seriesBasePath = string.IsNullOrEmpty(targetFolder)
                                ? seriesPath
                                : Path.Combine(seriesPath, targetFolder);
                            // Resolve actual folder via seriesFolderLookup to handle suffix mismatch
                            // (e.g. existing folder has [tvdbid-X] but lookup failed this sync)
                            string seriesFolderPath;
                            var lookupKey = seriesBasePath + "|" + baseName;
                            if (seriesFolderLookup.TryGetValue(lookupKey, out var existingMatch))
                            {
                                seriesFolderPath = existingMatch.Path;
                            }
                            else
                            {
                                seriesFolderPath = Path.Combine(seriesBasePath, seriesFolderName);
                            }

                            if (!Directory.Exists(seriesFolderPath))
                            {
                                anyNeedsSync = true;
                                break;
                            }

                            // Use cached directory scan to avoid redundant I/O
                            var existingStrms = directoryCache.GetOrAdd(
                                seriesFolderPath,
                                path => Directory.GetFiles(path, "*.strm", SearchOption.AllDirectories));

                            if (existingStrms.Length == 0)
                            {
                                anyNeedsSync = true;
                                break;
                            }

                            // The count says nothing about whose files these are. After another
                            // provider address or login (GitHub #184: the only provider replaced),
                            // a same-named series would keep every episode on the old one. Every file
                            // is checked, not only the first: a run that rewrote some episodes and then
                            // failed on the series leaves a mix, and the count alone would keep the
                            // rest on the old one (CodeRabbit on #190).
                            if (existingStrms.Any(strm => ReadStrmUrl(strm)?.StartsWith(seriesUrlPrefix, StringComparison.Ordinal) != true))
                            {
                                anyNeedsSync = true;
                                break;
                            }

                            // Check if provider has more episodes than we have locally
                            int providerEpisodeCount = CountEpisodeFiles(seriesName, seriesInfo, provider);
                            if (existingStrms.Length < providerEpisodeCount)
                            {
                                anyNeedsSync = true;
                                break;
                            }

                            // The count alone lets a file of an episode the provider no longer lists
                            // stand in for one it now does: a duplicated season that goes from E01/E02
                            // to E01/E03 still counts two (CodeRabbit on #213). Every listed episode
                            // number needs a file in its season folder. The title is left out, so a
                            // retitled episode keeps its file as before.
                            if (!HasFileForEveryEpisode(seriesFolderPath, seriesName, seriesInfo, provider, existingStrms))
                            {
                                anyNeedsSync = true;
                                break;
                            }

                            // Add existing files to synced set (for orphan protection)
                            foreach (var strm in existingStrms)
                            {
                                syncedFiles.TryAdd(strm, 0);
                            }
                        }

                        if (!anyNeedsSync)
                        {
                            // All target folders have existing content - count as smart skipped
                            foreach (var targetFolder in targetFolders)
                            {
                                string seriesBasePath = string.IsNullOrEmpty(targetFolder)
                                    ? seriesPath
                                    : Path.Combine(seriesPath, targetFolder);
                                // Resolve actual folder via seriesFolderLookup to handle suffix mismatch
                                string seriesFolderPath;
                                var lookupKey = seriesBasePath + "|" + baseName;
                                if (seriesFolderLookup.TryGetValue(lookupKey, out var existingMatch))
                                {
                                    seriesFolderPath = existingMatch.Path;
                                }
                                else
                                {
                                    seriesFolderPath = Path.Combine(seriesBasePath, seriesFolderName);
                                }

                                var existingStrms = directoryCache.GetOrAdd(
                                    seriesFolderPath,
                                    path => Directory.GetFiles(path, "*.strm", SearchOption.AllDirectories));
                                var existingSeasonsCount = Directory.GetDirectories(seriesFolderPath, "Season *").Length;
                                Interlocked.Add(ref seasonsSkipped, existingSeasonsCount);
                                Interlocked.Add(ref episodesSkipped, existingStrms.Length);
                            }

                            Interlocked.Increment(ref seriesSkipped);
                            Interlocked.Increment(ref smartSkipped);
                            // Note: ItemsProcessed is incremented in finally block
                            return;
                        }
                    }

                    bool seriesHasNewEpisodes = false;
                    var pendingImageDownloads = new List<(string Url, string Path)>();
                    string? firstSeriesTargetFolder = targetFolders.Count > 0 ? targetFolders.First() : null;

                    // Sync to each target folder
                    foreach (var targetFolder in targetFolders)
                    {
                        string seriesBasePath = string.IsNullOrEmpty(targetFolder)
                            ? seriesPath
                            : Path.Combine(seriesPath, targetFolder);
                        // Resolve actual folder via seriesFolderLookup to handle suffix mismatch
                        // (e.g. existing folder has [tvdbid-X] but lookup failed this sync)
                        string seriesFolderPath;
                        var lookupKey = seriesBasePath + "|" + baseName;
                        if (seriesFolderLookup.TryGetValue(lookupKey, out var existingMatch))
                        {
                            seriesFolderPath = existingMatch.Path;
                        }
                        else
                        {
                            seriesFolderPath = Path.Combine(seriesBasePath, seriesFolderName);
                        }

                        bool isNewSeries = !Directory.Exists(seriesFolderPath);

                        foreach (var seasonEntry in seriesInfo.Episodes)
                        {
                            int seasonNumber = seasonEntry.Key;
                            var episodes = seasonEntry.Value;
                            string seasonFolder = Path.Combine(seriesFolderPath, $"Season {seasonNumber}");
                            bool isNewSeason = !Directory.Exists(seasonFolder);

                            bool seasonHasNewEpisodes = false;

                            foreach (var episode in episodes)
                            {
                                string episodeFileName = BuildEpisodeFileName(seriesName, seasonNumber, episode, provider.CustomTitleRemoveTerms, provider.RegexRemovalPatterns);
                                string strmPath = Path.Combine(seasonFolder, episodeFileName);

                                syncedFiles.TryAdd(strmPath, 0);

                                // Same guard as the movie path: TryAdd fails when another episode
                                // in this run already wrote this path, which happens when two
                                // episodes share a series name and a season/episode number. The
                                // File.Exists branch below cannot tell them apart, because it
                                // compares against a URL carrying the episode id, so it would
                                // silently overwrite. Refuse and count instead.
                                if (!claimedPaths.TryAdd(strmPath, 0))
                                {
                                    Interlocked.Increment(ref episodeNameCollisions);

                                    // Counts as skipped, matching the movie path where a refused
                                    // write leaves allSkipped true. The collision counter says why;
                                    // without this an episode would land in no total at all.
                                    Interlocked.Increment(ref episodesSkipped);
                                    _logger.LogWarning(
                                        "STRM name collision for series {SeriesName}: {Path} was already claimed by another episode in this run; refusing to overwrite it with episode {EpisodeId}",
                                        baseName,
                                        strmPath,
                                        episode.EpisodeId);
                                    continue;
                                }

                                // Build stream URL
                                string extension = string.IsNullOrEmpty(episode.ContainerExtension) ? "mkv" : episode.ContainerExtension;
                                string streamUrl = $"{connectionInfo.BaseUrl}/series/{connectionInfo.UserName}/{connectionInfo.Password}/{episode.EpisodeId}.{extension}";

                                if (File.Exists(strmPath))
                                {
                                    if (StrmContentMatches(strmPath, streamUrl))
                                    {
                                        Interlocked.Increment(ref episodesSkipped);
                                        continue;
                                    }

                                    // Stream URL changed, update the STRM file
                                    await File.WriteAllTextAsync(strmPath, streamUrl, ct).ConfigureAwait(false);
                                    Interlocked.Increment(ref episodesUpdated);
                                    continue;
                                }

                                // Create season folder
                                Directory.CreateDirectory(seasonFolder);

                                // Write STRM file
                                try
                                {
                                    await File.WriteAllTextAsync(strmPath, streamUrl, ct).ConfigureAwait(false);
                                    Interlocked.Increment(ref episodesCreated);
                                    seasonHasNewEpisodes = true;
                                    seriesHasNewEpisodes = true;
                                }
                                catch (IOException) when (File.Exists(strmPath))
                                {
                                    // File was created by another thread/process, skip
                                    continue;
                                }
                                catch
                                {
                                    // See the movie path: a claim is only worth holding once the
                                    // file exists, otherwise a later duplicate that could have
                                    // succeeded is refused and the name gets no STRM at all.
                                    claimedPaths.TryRemove(strmPath, out _);
                                    throw;
                                }

                                // Write episode NFO with media info if enabled (only for first target folder)
                                if (enableProactiveMediaInfo && firstSeriesTargetFolder == targetFolder && episode.Info != null)
                                {
                                    var nfoFileName = Path.GetFileNameWithoutExtension(episodeFileName) + ".nfo";
                                    var nfoPath = Path.Combine(seasonFolder, nfoFileName);
                                    await NfoWriter.WriteEpisodeNfoAsync(
                                        nfoPath,
                                        episode.Info.Video,
                                        episode.Info.Audio,
                                        episode.Info.DurationSecs,
                                        ct,
                                        plot: episode.Info.Plot,
                                        premiered: episode.Info.ReleaseDate,
                                        rating: episode.Info.Rating,
                                        dateAdded: episode.Added,
                                        thumbUrl: episode.Info.MovieImage).ConfigureAwait(false);
                                }

                                // Collect episode thumbnail for batch download
                                if (!providerTmdbId.HasValue && !autoLookupTvdbId.HasValue && !tvdbOverrides.ContainsKey(baseName) && provider.DownloadArtworkForUnmatched)
                                {
                                    var episodeThumbUrl = episode.Info?.MovieImage;
                                    if (!string.IsNullOrEmpty(episodeThumbUrl))
                                    {
                                        var episodeThumbName = Path.GetFileNameWithoutExtension(episodeFileName);
                                        var thumbExt = GetImageExtension(episodeThumbUrl);
                                        var thumbPath = Path.Combine(seasonFolder, $"{episodeThumbName}-thumb{thumbExt}");
                                        pendingImageDownloads.Add((episodeThumbUrl, thumbPath));
                                    }
                                }
                            }

                            // Track season created/skipped (only count each season once)
                            if (processedSeasons.TryAdd(seasonFolder, true))
                            {
                                if (isNewSeason && seasonHasNewEpisodes)
                                {
                                    Interlocked.Increment(ref seasonsCreated);
                                }
                                else
                                {
                                    Interlocked.Increment(ref seasonsSkipped);
                                }
                            }

                            // Collect season poster for batch download
                            if (!autoLookupTvdbId.HasValue && !tvdbOverrides.ContainsKey(baseName) && provider.DownloadArtworkForUnmatched && isNewSeason && seasonHasNewEpisodes)
                            {
                                var season = seriesInfo.Seasons.FirstOrDefault(s => s.SeasonNumber == seasonNumber);
                                var seasonCoverUrl = season?.CoverBig ?? season?.Cover;
                                if (!string.IsNullOrEmpty(seasonCoverUrl))
                                {
                                    var seasonPosterExt = GetImageExtension(seasonCoverUrl);
                                    var seasonPosterPath = Path.Combine(seasonFolder, $"poster{seasonPosterExt}");
                                    pendingImageDownloads.Add((seasonCoverUrl, seasonPosterPath));
                                }
                            }
                        }

                        // Collect series artwork for batch download
                        if (!autoLookupTvdbId.HasValue && !tvdbOverrides.ContainsKey(baseName) && provider.DownloadArtworkForUnmatched && seriesHasNewEpisodes && isNewSeries)
                        {
                            if (!string.IsNullOrEmpty(series.Cover))
                            {
                                var posterExt = GetImageExtension(series.Cover);
                                var posterPath = Path.Combine(seriesFolderPath, $"poster{posterExt}");
                                pendingImageDownloads.Add((series.Cover, posterPath));
                            }

                            if (series.BackdropPaths.Count > 0)
                            {
                                var backdropUrl = series.BackdropPaths.First();
                                var fanartExt = GetImageExtension(backdropUrl);
                                var fanartPath = Path.Combine(seriesFolderPath, $"fanart{fanartExt}");
                                pendingImageDownloads.Add((backdropUrl, fanartPath));
                            }
                        }

                        // Write tvshow.nfo with provider IDs for new series folders
                        if (isNewSeries)
                        {
                            int? showTvdbId = tvdbOverrides.TryGetValue(baseName, out int overrideTvdbId)
                                ? overrideTvdbId
                                : autoLookupTvdbId;
                            var showNfoPath = Path.Combine(seriesFolderPath, "tvshow.nfo");
                            await NfoWriter.WriteShowNfoAsync(
                                showNfoPath,
                                seriesName,
                                providerTmdbId,
                                showTvdbId,
                                ct,
                                plot: series.Plot,
                                genre: series.Genre,
                                director: series.Director,
                                cast: series.Cast,
                                rating: series.Rating,
                                posterUrl: series.Cover,
                                backdropUrl: series.BackdropPaths.FirstOrDefault(),
                                genres: genreNormalizer).ConfigureAwait(false);
                        }
                    }

                    // Batch download all collected images with bounded parallelism
                    if (pendingImageDownloads.Count > 0)
                    {
                        await Parallel.ForEachAsync(
                            pendingImageDownloads,
                            new ParallelOptions { MaxDegreeOfParallelism = 5, CancellationToken = ct },
                            async (img, t) => await DownloadImageAsync(img.Url, img.Path, t).ConfigureAwait(false)).ConfigureAwait(false);
                    }

                    // Track series created/skipped (once per series, not per folder)
                    if (seriesHasNewEpisodes)
                    {
                        Interlocked.Increment(ref seriesCreated);
                    }
                    else
                    {
                        Interlocked.Increment(ref seriesSkipped);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to sync series: {SeriesName}", series.Name);
                    Interlocked.Increment(ref errors);
                    Interlocked.Increment(ref seriesSkipped);

                    // A series that could not be read this run is not gone. Without this its
                    // existing STRMs count as orphans and cleanup deletes them.
                    KeepExistingSeriesFiles(series.Name, provider, seriesPath, categoryIds, folderMappings, seriesFolderLookup, syncedFiles);
                    failedItems.Add(new FailedItem
                    {
                        ItemType = "Series",
                        ItemId = series.SeriesId,
                        Name = series.Name,
                        ErrorMessage = ex.Message,
                    });
                }
                finally
                {
                    CurrentProgress.IncrementItemsProcessed();
                    CurrentProgress.EpisodesCreated = episodesCreated;
                    CurrentProgress.EpisodesUpdated = episodesUpdated;
                }
            }).ConfigureAwait(false);

            // Update batch progress
            CurrentProgress.IncrementCategoriesProcessed();

            // Allow GC to reclaim batch memory
            batchSeries.Clear();
            directoryCache.Clear();
            seriesBag = null!;
        } // End of batch loop

        int keptForUnread = KeepItemsOfUnreadCategories(
            "Series",
            provider,
            categories,
            categoryItemCounts,
            failedCategoryIds,
            selection.ShouldSync,
            unread.PreviousSnapshot?.Series,
            e => e.CategoryId,
            unread.PreviousSnapshot?.UnreadSeriesCategoriesSince,
            id => processedSeriesIds.ContainsKey(id),
            id => ContentExclusionFilter.IsExcluded(excludedSeriesSet, id),
            unread.SeriesCategoryIds,
            unread.SeriesCategoriesSince,
            (id, entry) =>
            {
                // Every mapped folder, for the same reason as movies: one category per series in the
                // snapshot, a copy per mapped category on disk.
                KeepExistingSeriesFiles(entry.Name, provider, seriesPath, AllMappedCategories(folderMappings, entry.CategoryId), folderMappings, seriesFolderLookup, syncedFiles);
                unread.KeptSeries[id] = entry;
            },
            (id, entry) => KeepExistingSeriesFiles(entry.Name, provider, seriesPath, [entry.CategoryId], folderMappings, seriesFolderLookup, syncedFiles));
        result.SeriesKeptForUnreadCategories += keptForUnread;

        // Update result with thread-safe counters
        result.SeriesCreated += seriesCreated;
        result.SeriesSkipped += seriesSkipped;
        result.SeasonsCreated += seasonsCreated;
        result.SeasonsSkipped += seasonsSkipped;
        result.EpisodesCreated += episodesCreated;
        result.EpisodesUpdated += episodesUpdated;
        result.EpisodesSkipped += episodesSkipped;
        result.EpisodeNameCollisions += episodeNameCollisions;

        if (episodeNameCollisions > 0)
        {
            _logger.LogWarning(
                "{Count} episode STRM files were not written because a different episode had already claimed the same name. The provider is offering episodes that share a series name and a season/episode number.",
                episodeNameCollisions);
        }

        result.AddErrors(errors);
        result.AddFailedItems(failedItems);
        result.SeriesUnmatched = unmatchedCount;

        if (smartSkipped > 0)
        {
            _logger.LogInformation(
                "Smart-skipped {Count} series ({PreApi} before API call, {PostApi} after API call)",
                smartSkipped,
                preApiSkipped,
                smartSkipped - preApiSkipped);
        }

        // Log unmatched series
        if (unmatchedCount > 0)
        {
            _logger.LogInformation("Series without TVDb match: {Count} items", unmatchedCount);
            foreach (var series in unmatchedSeries.OrderBy(s => s))
            {
                _logger.LogInformation("  Unmatched series: {SeriesName}", series);
            }
        }

        CurrentProgress.SeriesPhase = string.Empty;
    }

    /// <summary>
    /// The number of episode files a sync can write for a series: one per distinct file name in each
    /// season. A provider that lists an episode twice under two stream ids (GitHub #208) gets one
    /// file for it, because the collision guard refuses the second. Counting the raw entries instead
    /// made such a series look incomplete on every run, so it was fetched and rewritten each time.
    /// </summary>
    /// <param name="seriesName">The sanitized series name, as passed to <see cref="BuildEpisodeFileName"/>.</param>
    /// <param name="info">The series info from the provider.</param>
    /// <param name="provider">The provider, for its title and file name removal settings.</param>
    /// <returns>The number of distinct episode files.</returns>
    internal static int CountEpisodeFiles(string seriesName, SeriesStreamInfo info, ProviderConfig provider)
    {
        if (info.Episodes == null)
        {
            return 0;
        }

        var names = new HashSet<string>(PathClaimComparer);
        foreach (var (seasonNumber, episodes) in info.Episodes)
        {
            foreach (var episode in episodes)
            {
                names.Add(seasonNumber.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/" +
                    BuildEpisodeFileName(seriesName, seasonNumber, episode, provider.CustomTitleRemoveTerms, provider.RegexRemovalPatterns));
            }
        }

        return names.Count;
    }

    /// <summary>
    /// Whether every episode number the provider lists has a STRM file in its season folder. An
    /// episode is present when a file in its season folder carries its "SxxEyy" part, which keeps a
    /// retitled episode's file as before, or when the file name a sync would write exists, for names
    /// a removal pattern changed beyond that (CodeRabbit on #213).
    /// </summary>
    /// <param name="seriesFolderPath">The series folder.</param>
    /// <param name="seriesName">The sanitized series name, as passed to <see cref="BuildEpisodeFileName"/>.</param>
    /// <param name="info">The series info from the provider.</param>
    /// <param name="provider">The provider, for its title and file name removal settings.</param>
    /// <param name="existingStrms">Every STRM file under the series folder.</param>
    /// <returns>True when no listed episode number is missing a file.</returns>
    internal static bool HasFileForEveryEpisode(string seriesFolderPath, string seriesName, SeriesStreamInfo info, ProviderConfig provider, IEnumerable<string> existingStrms)
    {
        if (info.Episodes == null)
        {
            return true;
        }

        var files = new HashSet<string>(existingStrms, PathClaimComparer);
        var present = EpisodeNumberSet.Present(files);

        foreach (var (seasonNumber, episodes) in info.Episodes)
        {
            string seasonFolder = Path.Combine(seriesFolderPath, $"Season {seasonNumber}");
            foreach (var episode in episodes)
            {
                if (!present.Contains(EpisodeNumberSet.Key(seasonFolder, seasonNumber, episode.EpisodeNum))
                    && !files.Contains(Path.Combine(seasonFolder, BuildEpisodeFileName(seriesName, seasonNumber, episode, provider.CustomTitleRemoveTerms, provider.RegexRemovalPatterns))))
                {
                    return false;
                }
            }
        }

        return true;
    }

    internal static string BuildEpisodeFileName(string seriesName, int seasonNumber, Episode episode, string? customRemoveTerms = null, string? regexRemovalPatterns = null)
    {
        string episodeTitle = SanitizeFileName(episode.Title, customRemoveTerms);
        string seasonStr = seasonNumber.ToString("D2", System.Globalization.CultureInfo.InvariantCulture);
        string episodeStr = episode.EpisodeNum.ToString("D2", System.Globalization.CultureInfo.InvariantCulture);

        // Handle cases where episode title has embedded the full series name season and episode (e.g., "SeriesName - S01E01 - ")
        // Strip it to avoid redundant naming like "SeriesName - S01E01 - SeriesName - S01E01 -"
        string embeddedPrefix = $"{seriesName} - S{seasonStr}E{episodeStr} - ";
        if (episodeTitle.StartsWith(embeddedPrefix, StringComparison.OrdinalIgnoreCase))
        {
            episodeTitle = episodeTitle[embeddedPrefix.Length..].TrimStart();
        }

        string fileName;
        if (string.IsNullOrWhiteSpace(episodeTitle) || episodeTitle.Equals($"Episode {episode.EpisodeNum}", StringComparison.OrdinalIgnoreCase))
        {
            fileName = $"{seriesName} - S{seasonStr}E{episodeStr}.strm";
        }
        else
        {
            fileName = $"{seriesName} - S{seasonStr}E{episodeStr} - {episodeTitle}.strm";
        }

        return TruncateFileNameToFsLimit(ApplyFileNameRegexPatterns(fileName, regexRemovalPatterns));
    }

    private static void KeepExistingSeriesFiles(
        string seriesTitle,
        ProviderConfig provider,
        string seriesPath,
        IEnumerable<int> categoryIds,
        Dictionary<int, List<string>> folderMappings,
        Dictionary<string, (string Path, int Count)> seriesFolderLookup,
        ConcurrentDictionary<string, byte> syncedFiles)
    {
        string seriesName = SanitizeFileName(seriesTitle, provider.CustomTitleRemoveTerms);
        int? year = ExtractYear(seriesTitle);
        string baseName = year.HasValue ? $"{seriesName} ({year})" : seriesName;

        foreach (var targetFolder in BuildSeriesTargetFolders(categoryIds, folderMappings))
        {
            string seriesBasePath = string.IsNullOrEmpty(targetFolder)
                ? seriesPath
                : Path.Combine(seriesPath, targetFolder);
            if (!seriesFolderLookup.TryGetValue(seriesBasePath + "|" + baseName, out var match))
            {
                continue;
            }

            try
            {
                foreach (var strm in Directory.GetFiles(match.Path, "*.strm", SearchOption.AllDirectories))
                {
                    syncedFiles.TryAdd(strm, 0);
                }
            }
            catch (IOException)
            {
                // Best effort, as for the skipped series above.
            }
            catch (UnauthorizedAccessException)
            {
                // Best effort, as for the skipped series above.
            }
        }
    }

    internal static bool HasCompleteExistingSeriesFolders(
        string seriesPath,
        string baseName,
        IEnumerable<int> categoryIds,
        Dictionary<int, List<string>> folderMappings,
        Dictionary<string, (string Path, int Count)> seriesFolderLookup,
        int expectedEpisodeCount,
        string? expectedEpisodeNumbers = null,
        ConcurrentDictionary<string, string[]>? listing = null)
    {
        if (expectedEpisodeCount <= 0)
        {
            return true;
        }

        foreach (var targetFolder in BuildSeriesTargetFolders(categoryIds, folderMappings))
        {
            string seriesBasePath = string.IsNullOrEmpty(targetFolder)
                ? seriesPath
                : Path.Combine(seriesPath, targetFolder);
            var lookupKey = seriesBasePath + "|" + baseName;
            if (!seriesFolderLookup.TryGetValue(lookupKey, out var match) ||
                match.Count < expectedEpisodeCount ||
                !EpisodeNumberSet.FolderHasEvery(match.Path, expectedEpisodeNumbers, listing))
            {
                return false;
            }
        }

        return true;
    }

    private static HashSet<string> BuildSeriesTargetFolders(
        IEnumerable<int> categoryIds,
        Dictionary<int, List<string>> folderMappings)
    {
        var targetFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var categoryId in categoryIds)
        {
            if (folderMappings.TryGetValue(categoryId, out var mappedFolders))
            {
                foreach (var folder in mappedFolders)
                {
                    targetFolders.Add(folder);
                }
            }
        }

        if (targetFolders.Count == 0)
        {
            targetFolders.Add(string.Empty);
        }

        return targetFolders;
    }

    internal static string SanitizeFileName(string? name, string? customRemoveTerms = null, bool isMovie = false)
    {
        if (string.IsNullOrEmpty(name))
        {
            return "Unknown";
        }

        // No real title comes near this, and the file name is cut to 255 bytes later anyway. A
        // longer one only makes the patterns below slow: AsianBracketedTextPattern takes seconds on
        // a title of a few thousand characters, and this runs several times per movie.
        string cleanName = name.Length > MaxTitleLength
            ? name[..(char.IsHighSurrogate(name[MaxTitleLength - 1]) ? MaxTitleLength - 1 : MaxTitleLength)]
            : name;

        // Apply user-defined custom removal terms first
        if (!string.IsNullOrWhiteSpace(customRemoveTerms))
        {
            foreach (var term in ChannelNameCleaner.ParseUserTerms(customRemoveTerms))
            {
                cleanName = cleanName.Replace(term, string.Empty, StringComparison.OrdinalIgnoreCase);
            }
        }

        // Remove prefix language tags like "┃UK┃" or "| EN |" at start of name
        cleanName = PrefixLanguageTagPattern().Replace(cleanName, string.Empty);

        // Remove a dash-style language prefix like "EN - " at start of name (GitHub #185)
        cleanName = PrefixLanguageDashPattern().Replace(cleanName, string.Empty);

        // Remove 3D and side-by-side tags; they become the version label (GitHub #186). Movies
        // only: a series has no version picker, and "3D Show" and "Show" must stay two series.
        if (isMovie)
        {
            cleanName = StripStereoTags(cleanName, null);
        }

        // Remove language/country tags like "| UK |", "┃EN┃", "[DE]", "| FR |", etc.
        cleanName = LanguageTagPattern().Replace(cleanName, string.Empty);

        // Remove language phrases like "(EN SPOKEN)", "(DE DUBBED)", "(OV)", "[FR Audio]", etc.
        cleanName = LanguagePhrasePattern().Replace(cleanName, string.Empty);

        // Remove bracketed content with Asian characters (Japanese/Chinese original titles)
        cleanName = AsianBracketedTextPattern().Replace(cleanName, string.Empty);

        // Remove codec tags like "HEVC", "x264", "x265", "H.264", "AVC", etc.
        cleanName = CodecTagPattern().Replace(cleanName, string.Empty);

        // Remove quality tags like "4K", "1080p", "720p", "HDR", "UHD", etc.
        cleanName = QualityTagPattern().Replace(cleanName, string.Empty);

        // Remove source tags like "BluRay", "WEBRip", "HDTV", etc.
        cleanName = SourceTagPattern().Replace(cleanName, string.Empty);

        // Remove trailing version tags like "V1", "V2", "V3", etc. A name that is nothing but a
        // version token is a real title (the 2021 film "V2"), so it is kept as-is. The leftover is
        // probed with the empty brackets already taken out, otherwise "[V2]" reads as the
        // non-empty "[]" here, survives the guard, and is then wiped to "Unknown" two lines down.
        string withoutVersionTag = VersionTagPattern().Replace(cleanName, string.Empty);
        if (!string.IsNullOrWhiteSpace(EmptyBracketsPattern().Replace(withoutVersionTag, string.Empty)))
        {
            cleanName = withoutVersionTag;
        }

        // Remove empty brackets left after tag stripping (e.g., "Movie [4K]" → "Movie []" → "Movie")
        cleanName = EmptyBracketsPattern().Replace(cleanName, string.Empty);

        // Remove year from name if present (we'll add it back in folder name format)
        cleanName = YearPattern().Replace(cleanName, string.Empty);
        cleanName = DashYearSuffixPattern().Replace(cleanName, string.Empty);

        // Fix malformed quotes/apostrophes (e.g., "Angela'\'s" -> "Angela's")
        cleanName = MalformedQuotePattern().Replace(cleanName, "'");

        // Normalize colons for cross-platform compatibility: "Title: Subtitle" → "Title - Subtitle"
        // Path.GetInvalidFileNameChars() on Linux excludes ':', so this must be handled explicitly
        cleanName = cleanName.Replace(": ", " - ", StringComparison.Ordinal);
        cleanName = cleanName.Replace(":", "-", StringComparison.Ordinal);

        // Remove invalid file name characters
        char[] invalidChars = Path.GetInvalidFileNameChars();
        foreach (char c in invalidChars)
        {
            cleanName = cleanName.Replace(c, '_');
        }

        // Clean up whitespace and underscores
        cleanName = MultipleSpacesPattern().Replace(cleanName, " ");
        cleanName = MultipleUnderscoresPattern().Replace(cleanName, "_");
        cleanName = cleanName.Trim('_', ' ', '-');

        // "." and ".." are not names: as a folder they mean this directory or the one above it, so
        // a title of ".." would put its files next to the Movies or Series folder.
        return string.IsNullOrEmpty(cleanName) || cleanName.Trim('.').Length == 0 ? "Unknown" : cleanName;
    }

    internal static string? ExtractVersionLabel(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        // Strip prefix language tags first (same as SanitizeFileName step 1)
        string cleanName = PrefixLanguageTagPattern().Replace(name, string.Empty);
        cleanName = PrefixLanguageDashPattern().Replace(cleanName, string.Empty);

        var labels = new List<string>();
        cleanName = StripStereoTags(cleanName, labels);

        // Each tag is stripped after it is collected, mirroring the order SanitizeFileName uses.
        // VersionTagPattern is anchored to the end of the name, so it cannot see the "V1" in
        // "Movie V1 HEVC 4K" until "HEVC" and "4K" have been removed.
        foreach (Match match in CodecTagPattern().Matches(cleanName))
        {
            labels.Add(match.Value);
        }

        cleanName = CodecTagPattern().Replace(cleanName, string.Empty);

        foreach (Match match in QualityTagPattern().Matches(cleanName))
        {
            labels.Add(match.Value);
        }

        cleanName = QualityTagPattern().Replace(cleanName, string.Empty);

        foreach (Match match in SourceTagPattern().Matches(cleanName))
        {
            labels.Add(match.Value);
        }

        cleanName = SourceTagPattern().Replace(cleanName, string.Empty);

        // Same guard as SanitizeFileName, including the empty-bracket normalisation. Both have to
        // reach the same verdict: if one strips the token and the other does not, the name and the
        // label disagree and the file ends up as "V2 - V2.strm".
        if (!string.IsNullOrWhiteSpace(
            EmptyBracketsPattern().Replace(VersionTagPattern().Replace(cleanName, string.Empty), string.Empty)))
        {
            foreach (Match match in VersionTagPattern().Matches(cleanName))
            {
                labels.Add(match.Value);
            }
        }

        return labels.Count > 0 ? string.Join(" ", labels) : null;
    }

    /// <summary>
    /// Builds the version label with a language label in front of the quality label.
    /// <para>
    /// Without a language label the result is exactly the one-argument overload's. With one, digit
    /// resolution tokens are written as words ("2160p" becomes "4K"): Jellyfin makes a version whose
    /// name carries such a token the default, which would let "EN 1080p" win over a plain "DE".
    /// </para>
    /// </summary>
    /// <param name="name">The provider's stream name.</param>
    /// <param name="languageLabel">The language label from <see cref="VersionLanguageLabeler"/>, or null.</param>
    /// <returns>The version label, or null when the stream has none.</returns>
    internal static string? ExtractVersionLabel(string? name, string? languageLabel)
    {
        string? quality = ExtractVersionLabel(name);
        if (languageLabel == null)
        {
            return quality;
        }

        string? combined = VersionLanguageLabeler.Combine(languageLabel, quality);
        return combined == null ? null : VersionLanguageLabeler.NormalizeResolutionTokens(combined);
    }

    /// <summary>
    /// Takes 3D and side-by-side tags out of a title (GitHub #186). "3D" counts only at the start or
    /// in brackets, because at the end it is usually part of the title ("Jackass 3D", "Step Up 3D");
    /// SBS and HSBS count anywhere, since no title uses them as a word. A title that is nothing but
    /// such a tag is kept as it is.
    /// </summary>
    /// <param name="name">The title.</param>
    /// <param name="labels">Receives the tags found, as "3D", "SBS" or "HSBS"; null to discard them.</param>
    /// <returns>The title without the tags.</returns>
    internal static string StripStereoTags(string name, List<string>? labels)
    {
        var found = new List<string>();
        string cleaned = StereoPrefixPattern().Replace(name, m =>
        {
            found.Add(NormaliseStereoTag(m.Groups["tag"].Value));
            return string.Empty;
        });
        cleaned = StereoTagPattern().Replace(cleaned, m =>
        {
            found.Add(NormaliseStereoTag(m.Groups["tag"].Value));
            return string.Empty;
        });

        // Judge what is left without the year and the other tags, which cleanup removes later anyway:
        // "3D (2024)" or "3D 1080p" has no title besides the tag either (CodeRabbit on #191).
        string rest = YearPattern().Replace(cleaned, string.Empty);
        rest = DashYearSuffixPattern().Replace(rest, string.Empty);
        rest = CodecTagPattern().Replace(rest, string.Empty);
        rest = QualityTagPattern().Replace(rest, string.Empty);
        rest = SourceTagPattern().Replace(rest, string.Empty);
        if (found.Count == 0 || string.IsNullOrWhiteSpace(EmptyBracketsPattern().Replace(rest, string.Empty)))
        {
            return name;
        }

        labels?.AddRange(found.Distinct(StringComparer.Ordinal));
        return cleaned;
    }

    private static string NormaliseStereoTag(string tag)
        => tag.Equals("3D", StringComparison.OrdinalIgnoreCase)
            ? "3D"
            : tag.Replace("-", string.Empty, StringComparison.Ordinal).Replace(" ", string.Empty, StringComparison.Ordinal).Replace("_", string.Empty, StringComparison.Ordinal).ToUpperInvariant() switch
            {
                "SBS" => "SBS",
                _ => "HSBS",
            };

    internal static string BuildMovieStrmFileName(string folderName, string? versionLabel, string? regexRemovalPatterns = null)
    {
        string fileName = versionLabel != null
            ? $"{folderName} - {versionLabel}.strm"
            : $"{folderName}.strm";

        return TruncateFileNameToFsLimit(ApplyFileNameRegexPatterns(fileName, regexRemovalPatterns));
    }

    /// <summary>
    /// Applies user-supplied regex removal patterns to a file name. Patterns are one per line.
    /// The .strm extension is preserved. Invalid patterns are skipped silently (no exception).
    /// Use this for file names only — folder names must keep tags like [tmdbid-N] for Jellyfin metadata identification.
    /// </summary>
    /// <param name="fileName">The file name (with extension) to clean.</param>
    /// <param name="regexRemovalPatterns">Newline-separated .NET regex patterns. Empty/null is a no-op.</param>
    /// <returns>The file name with all valid patterns replaced with empty string and whitespace tidied.</returns>
    internal static string ApplyFileNameRegexPatterns(string fileName, string? regexRemovalPatterns)
    {
        if (string.IsNullOrEmpty(fileName) || string.IsNullOrWhiteSpace(regexRemovalPatterns))
        {
            return fileName;
        }

        // Split off the extension so regex patterns can't accidentally strip ".strm".
        string extension = Path.GetExtension(fileName);
        string baseName = string.IsNullOrEmpty(extension)
            ? fileName
            : fileName[..^extension.Length];

        foreach (var rawPattern in regexRemovalPatterns.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string pattern = rawPattern.Trim();
            if (pattern.Length == 0)
            {
                continue;
            }

            try
            {
                // Bounded timeout protects against catastrophic backtracking.
                baseName = Regex.Replace(baseName, pattern, string.Empty, RegexOptions.None, TimeSpan.FromSeconds(1));
            }
            catch (ArgumentException)
            {
                // Invalid regex syntax — skip this pattern, keep going.
            }
            catch (RegexMatchTimeoutException)
            {
                // Pattern was valid but ran too long — skip this pattern, keep going.
            }
        }

        // Tidy up: collapse runs of spaces, trim separators left behind by the removal.
        baseName = MultipleSpacesPattern().Replace(baseName, " ").Trim(' ', '_', '-', '.');

        if (string.IsNullOrEmpty(baseName))
        {
            // Don't return just the extension — fall back to the original to keep things sane.
            return fileName;
        }

        return baseName + extension;
    }

    /// <summary>
    /// Truncates a file name to fit within <see cref="MaxFileNameBytes"/> when UTF-8 encoded,
    /// preserving its extension. Trims trailing whitespace and punctuation introduced by the cut,
    /// and respects UTF-8 character boundaries so multi-byte characters aren't sliced.
    /// </summary>
    /// <param name="fileName">The candidate file name (with extension).</param>
    /// <returns>The original name if it already fits, otherwise a shortened version with the extension intact.</returns>
    internal static string TruncateFileNameToFsLimit(string fileName)
    {
        if (string.IsNullOrEmpty(fileName) || System.Text.Encoding.UTF8.GetByteCount(fileName) <= MaxFileNameBytes)
        {
            return fileName;
        }

        string extension = Path.GetExtension(fileName);
        string stem = string.IsNullOrEmpty(extension) ? fileName : fileName[..^extension.Length];

        int extensionBytes = System.Text.Encoding.UTF8.GetByteCount(extension);
        int stemBudget = MaxFileNameBytes - extensionBytes;
        if (stemBudget <= 0)
        {
            // Extension alone exceeds the budget — unrecoverable, return as-is.
            return fileName;
        }

        string truncatedStem = TruncateToUtf8Bytes(stem, stemBudget).TrimEnd(' ', '-', '_', '.');
        if (string.IsNullOrEmpty(truncatedStem))
        {
            // Trim ate the whole stem (all spaces/dashes); fall back to a raw byte cut.
            truncatedStem = TruncateToUtf8Bytes(stem, stemBudget);
        }

        return truncatedStem + extension;
    }

    private static string TruncateToUtf8Bytes(string input, int maxBytes)
    {
        if (string.IsNullOrEmpty(input))
        {
            return input;
        }

        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(input);
        if (bytes.Length <= maxBytes)
        {
            return input;
        }

        // Walk back through UTF-8 continuation bytes (0x80-0xBF) so we don't slice mid-character.
        int cut = maxBytes;
        while (cut > 0 && (bytes[cut] & 0xC0) == 0x80)
        {
            cut--;
        }

        return System.Text.Encoding.UTF8.GetString(bytes, 0, cut);
    }

    /// <summary>
    /// Reads the year from a provider release date such as "2001-10-26", "2001" or "26/10/2001".
    /// </summary>
    /// <param name="releaseDate">The release date as the provider sent it.</param>
    /// <returns>The year, or null when none is found or it is outside 1900 to five years from now.</returns>
    internal static int? ExtractYearFromReleaseDate(string? releaseDate)
    {
        if (string.IsNullOrWhiteSpace(releaseDate))
        {
            return null;
        }

        // Placeholders some panels put in for a missing date. Searching them as a year only
        // finds an unrelated film of that year.
        var trimmed = releaseDate.Trim();
        if (trimmed.StartsWith("1970-01-01", StringComparison.Ordinal) ||
            trimmed.StartsWith("1900-01-01", StringComparison.Ordinal))
        {
            return null;
        }

        var match = ReleaseDateYearPattern().Match(releaseDate);
        if (match.Success &&
            int.TryParse(match.Value, NumberStyles.None, CultureInfo.InvariantCulture, out int year) &&
            year >= 1900 && year <= DateTime.Now.Year + 5)
        {
            return year;
        }

        return null;
    }

    /// <summary>
    /// Cleans the provider's original title for use as a search term. Not
    /// <see cref="SanitizeFileName(string?, string?, bool)"/>: that one is for file names, turns "Face/Off"
    /// into "Face_Off" and a colon into " - ", and returns "Unknown" for a placeholder, which
    /// would then be searched as a title. Only a trailing year is removed here.
    /// </summary>
    /// <param name="originalName">The original title as the provider sent it.</param>
    /// <returns>The search term, or null when there is nothing to search for.</returns>
    internal static string? CleanOriginalTitleForSearch(string? originalName)
    {
        if (string.IsNullOrWhiteSpace(originalName))
        {
            return null;
        }

        var cleaned = DashYearSuffixPattern().Replace(YearPattern().Replace(originalName, string.Empty), string.Empty).Trim();
        return cleaned.Any(char.IsLetterOrDigit) ? cleaned : null;
    }

    internal static int? ExtractYear(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        // A stereo tag after the year ("Avatar (2009) HSBS") would hide it from the end-anchored
        // patterns below, and the movie would land in a folder without its year (CodeRabbit on #191).
        name = StripStereoTags(name, null);

        // Try parenthetical year first: "Movie (2025)"
        var match = YearPattern().Match(name);

        // Fall back to dash-suffix year: "Movie - 2025"
        if (!match.Success)
        {
            match = DashYearSuffixPattern().Match(name);
        }

        if (match.Success && int.TryParse(match.Groups[1].Value, out int year))
        {
            // Sanity check: year should be between 1900 and current year + 5
            if (year >= 1900 && year <= DateTime.Now.Year + 5)
            {
                return year;
            }
        }

        return null;
    }

    /// <summary>
    /// Returns true when the given folder mode string selects Multiple folder mode.
    /// </summary>
    /// <param name="folderMode">The configured folder mode, "Single" or "Multiple".</param>
    /// <returns>True for Multiple, false for anything else.</returns>
    internal static bool IsMultipleFolderMode(string? folderMode)
        => string.Equals(folderMode, "Multiple", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Resolves which categories take part in a sync. In Multiple folder mode the folder mappings
    /// are the filter; in Single folder mode the flat category selection is.
    /// <para>
    /// The two always agree for a config written by the config page, which stores the union of the
    /// folder-assigned categories in the selection array. Reading the mappings directly removes the
    /// frontend's obligation to keep them in step, and gives "no folder holds a category" a meaning
    /// ("sync nothing") that an empty selection array cannot carry (GitHub #78).
    /// </para>
    /// </summary>
    /// <param name="folderMode">The provider's folder mode for this content type.</param>
    /// <param name="parsedFolderMappings">The already-parsed folder mappings, empty in Single mode.</param>
    /// <param name="selectedIds">The provider's flat category selection.</param>
    /// <param name="categoriesMode">The provider's Include/Exclude mode.</param>
    /// <returns>The resolved selection.</returns>
    internal static CategorySelection ResolveCategorySelection(
        string? folderMode,
        Dictionary<int, List<string>> parsedFolderMappings,
        int[]? selectedIds,
        string? categoriesMode)
    {
        ArgumentNullException.ThrowIfNull(parsedFolderMappings);

        return IsMultipleFolderMode(folderMode)
            ? CategorySelection.FromFolderMappings(parsedFolderMappings.Keys)
            : CategorySelection.FromCategoryList(selectedIds, categoriesMode);
    }

    /// <summary>
    /// Resolves the category selection for a caller that does not already hold the parsed mappings.
    /// </summary>
    /// <param name="folderMode">The provider's folder mode for this content type.</param>
    /// <param name="folderMappings">The raw folder mapping string.</param>
    /// <param name="selectedIds">The provider's flat category selection.</param>
    /// <param name="categoriesMode">The provider's Include/Exclude mode.</param>
    /// <returns>The resolved selection.</returns>
    internal static CategorySelection ResolveCategorySelection(
        string? folderMode,
        string? folderMappings,
        int[]? selectedIds,
        string? categoriesMode)
        => ResolveCategorySelection(
            folderMode,
            IsMultipleFolderMode(folderMode) ? ParseFolderMappings(folderMappings) : new Dictionary<int, List<string>>(),
            selectedIds,
            categoriesMode);

    /// <summary>
    /// Parses folder mapping configuration into a reverse lookup (category ID → folder names).
    /// </summary>
    /// <param name="config">The configuration string with one mapping per line.</param>
    /// <returns>Dictionary mapping category IDs to list of folder names.</returns>
    internal static Dictionary<int, List<string>> ParseFolderMappings(string? config)
    {
        var result = new Dictionary<int, List<string>>();
        if (string.IsNullOrWhiteSpace(config))
        {
            return result;
        }

        foreach (string line in config.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int equalsIndex = line.IndexOf('=', StringComparison.Ordinal);
            if (equalsIndex > 0 && equalsIndex < line.Length - 1)
            {
                string folderName = line[..equalsIndex].Trim();
                string categoryIdsStr = line[(equalsIndex + 1)..].Trim();

                if (string.IsNullOrEmpty(folderName))
                {
                    continue;
                }

                foreach (string idStr in categoryIdsStr.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (int.TryParse(idStr, out int categoryId))
                    {
                        if (!result.TryGetValue(categoryId, out var folders))
                        {
                            folders = new List<string>();
                            result[categoryId] = folders;
                        }

                        if (!folders.Contains(folderName, StringComparer.OrdinalIgnoreCase))
                        {
                            folders.Add(folderName);
                        }
                    }
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Parses folder ID override configuration string into a dictionary.
    /// </summary>
    /// <param name="config">The configuration string with one mapping per line.</param>
    /// <returns>Dictionary mapping folder names to provider IDs.</returns>
    internal static Dictionary<string, int> ParseFolderIdOverrides(string? config)
    {
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(config))
        {
            return result;
        }

        foreach (string line in config.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int equalsIndex = line.IndexOf('=', StringComparison.Ordinal);
            if (equalsIndex > 0 && equalsIndex < line.Length - 1)
            {
                string folderName = line[..equalsIndex].Trim();
                string idStr = line[(equalsIndex + 1)..].Trim();
                if (!string.IsNullOrEmpty(folderName) && int.TryParse(idStr, out int id))
                {
                    result[folderName] = id;
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Records what a movie stream resolved to, and how trustworthy the id behind it is.
    /// </summary>
    /// <param name="folderName">Folder the movie was written to.</param>
    /// <param name="baseName">Title and year, the key the overrides are stored under.</param>
    /// <param name="fromExistingFolder">True when the name was reused from a folder already on disk.</param>
    /// <param name="overrides">Manual TMDB overrides.</param>
    /// <param name="providerTmdbId">TMDB id the provider itself returned.</param>
    /// <param name="autoLookupTmdbId">TMDB id a name lookup guessed.</param>
    /// <returns>The identity to record for this stream.</returns>
    internal static ItemIdentity BuildMovieIdentity(
        string folderName,
        string baseName,
        bool fromExistingFolder,
        Dictionary<string, int> overrides,
        int? providerTmdbId,
        int? autoLookupTmdbId)
    {
        if (overrides.TryGetValue(baseName, out int overrideTmdbId))
        {
            return new ItemIdentity(folderName, overrideTmdbId, null, ItemIdSource.Override);
        }

        // Ahead of the folder-name fallback on purpose: an item already on disk whose id the
        // provider confirmed this run is proven, and refusing to say so is what would leave the
        // regroup action with nothing to merge.
        if (providerTmdbId.HasValue)
        {
            return new ItemIdentity(folderName, providerTmdbId, null, ItemIdSource.Provider);
        }

        if (fromExistingFolder)
        {
            // Nothing confirmed it this run, so the folder name is all there is, and it does not
            // say where its id came from. Unproven until a sync resolves the item again.
            int? diskTmdbId = FolderIdentity.TryParseTmdbId(folderName, out int parsedTmdbId) ? parsedTmdbId : null;
            return new ItemIdentity(folderName, diskTmdbId, null, ItemIdSource.Unknown);
        }

        if (autoLookupTmdbId.HasValue)
        {
            return new ItemIdentity(folderName, autoLookupTmdbId, null, ItemIdSource.Lookup);
        }

        return new ItemIdentity(folderName, null, null, ItemIdSource.None);
    }

    /// <summary>
    /// Records what a series resolved to. Series folders prefer TVDB, so both ids are kept.
    /// </summary>
    /// <param name="folderName">Folder the series was written to.</param>
    /// <param name="baseName">Title and year, the key the overrides are stored under.</param>
    /// <param name="overrides">Manual TVDB overrides.</param>
    /// <param name="providerTmdbId">TMDB id the provider itself returned.</param>
    /// <param name="autoLookupTvdbId">TVDB id a name lookup guessed.</param>
    /// <returns>The identity to record for this series.</returns>
    internal static ItemIdentity BuildSeriesIdentity(
        string folderName,
        string baseName,
        Dictionary<string, int> overrides,
        int? providerTmdbId,
        int? autoLookupTvdbId)
    {
        if (overrides.TryGetValue(baseName, out int overrideTvdbId))
        {
            return new ItemIdentity(folderName, null, overrideTvdbId, ItemIdSource.Override);
        }

        if (providerTmdbId.HasValue)
        {
            return new ItemIdentity(folderName, providerTmdbId, null, ItemIdSource.Provider);
        }

        if (autoLookupTvdbId.HasValue)
        {
            return new ItemIdentity(folderName, null, autoLookupTvdbId, ItemIdSource.Lookup);
        }

        return new ItemIdentity(folderName, null, null, ItemIdSource.None);
    }

    /// <summary>
    /// Marks the STRM files a movie already has on disk as still wanted, for a movie this run
    /// does not write: unchanged in an incremental sync, or listed in a category the provider did
    /// not answer for (GitHub #171).
    /// </summary>
    /// <returns>
    /// True when the stream has to go through the write path this run: it is a candidate for a
    /// label's file whose recorded folder is gone, or it still has an alternative of a label another
    /// stream holds.
    /// </returns>
    private static bool KeepExistingMovieFiles(
        string title,
        int streamId,
        IEnumerable<int> categoryIds,
        ProviderConfig provider,
        string moviesPath,
        Dictionary<int, List<string>> folderMappings,
        Dictionary<string, Dictionary<string, string>> existingMovieFolders,
        ContentSnapshot? groupingHint,
        ConcurrentDictionary<string, byte> syncedFiles,
        MovieRoleLedger roleLedger,
        StrmOwnerResolver owners,
        bool ownFilesOnly = false,
        (string VersionLabel, string Url)? candidate = null,
        Dictionary<string, Dictionary<int, List<string>>>? streamFolders = null,
        Dictionary<string, int>? tmdbOverrides = null)
    {
        bool writeAgain = false;
        string movieName = SanitizeFileName(title, provider.CustomTitleRemoveTerms, isMovie: true);
        int? year = ExtractYear(title);
        string baseName = year.HasValue ? $"{movieName} ({year})" : movieName;

        // The owner of the TMDB group this stream was a guest of, from the last sync. Its
        // alternative waits on that owner's primary, not on a name built from its own label.
        MovieSnapshot? recordedMovie = null;
        bool hasRecordedMovie = groupingHint != null
            && groupingHint.Movies.TryGetValue(streamId, out recordedMovie);
        int? recordedGroupOwner = hasRecordedMovie
            && recordedMovie!.GroupOwnerStreamId is int groupOwner
            && groupOwner != streamId
                ? groupOwner
                : null;
        bool hasOverride = tmdbOverrides?.ContainsKey(baseName) == true;
        int? recordedTmdbId = hasRecordedMovie ? recordedMovie!.TmdbId : null;

        var targetFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var categoryId in categoryIds)
        {
            if (folderMappings.TryGetValue(categoryId, out var mappedFolders))
            {
                foreach (var folder in mappedFolders)
                {
                    targetFolders.Add(folder);
                }
            }
        }

        if (targetFolders.Count == 0)
        {
            targetFolders.Add(string.Empty);
        }

        foreach (var targetFolder in targetFolders)
        {
            string movieBasePath = string.IsNullOrEmpty(targetFolder)
                ? moviesPath
                : Path.Combine(moviesPath, targetFolder);

            if (existingMovieFolders.TryGetValue(targetFolder, out var folderCache) &&
                folderCache.TryGetValue(baseName, out var existingFolderName))
            {
                if (recordedGroupOwner.HasValue
                    || !ShouldSkipUnmatchedMovie(
                        provider.SkipUnmatchedMovies,
                        hasOverride,
                        providerTmdbId: recordedTmdbId,
                        autoLookupTmdbId: null,
                        existingFolderName))
                {
                    if (ownFilesOnly)
                    {
                        ProtectOwnStrmFilesIn(Path.Combine(movieBasePath, existingFolderName), streamId, syncedFiles);
                    }
                    else
                    {
                        ProtectOwnStrmIn(Path.Combine(movieBasePath, existingFolderName), streamId, syncedFiles, roleLedger, owners, keepUnattributed: true, recordedGroupOwner);
                    }
                }
            }

            // A grouped guest sits in the folder its owner named, which is not keyed by its own
            // base name, so the lookup above cannot find it and cleanup would delete a file the
            // provider still lists. The snapshot remembers where the file went (GitHub #88). Only
            // the stream's own files are protected: marking the whole shared folder would also keep a
            // departed owner's file alive forever (codex review).
            if (hasRecordedMovie
                && !string.IsNullOrEmpty(recordedMovie!.FolderName)
                && (recordedGroupOwner.HasValue
                    || !ShouldSkipUnmatchedMovie(
                        provider.SkipUnmatchedMovies,
                        hasOverride,
                        providerTmdbId: recordedTmdbId,
                        autoLookupTmdbId: null,
                        recordedMovie.FolderName)))
            {
                string recordedFolder = Path.Combine(movieBasePath, recordedMovie.FolderName);
                ProtectOwnStrmIn(recordedFolder, streamId, syncedFiles, roleLedger, owners, keepUnattributed: false, recordedGroupOwner);

                // With one stream per label, a stream without a file of its own in this target
                // folder was dropped for its label here: it is a candidate for that file whether
                // another stream of this provider holds it or nobody does any more. The second case
                // is a holder that moved to another label, or whose file cleanup took while the
                // catalogue was incomplete; without it the label would stay empty until the next
                // full sync. A file in another target folder says nothing about this one. One that
                // has a file here is its holder, and its snapshot folder may be stale (final review).
                bool ownFileHere = streamFolders != null
                    && streamFolders.TryGetValue(targetFolder, out var onDisk)
                    && onDisk.ContainsKey(streamId);
                if (candidate is { } wanted
                    && !ownFileHere
                    && FolderIdentity.TryParseTmdbId(recordedMovie.FolderName, out _))
                {
                    if (!Directory.Exists(recordedFolder))
                    {
                        // Nowhere to wait: the caller sends the stream through the write path.
                        writeAgain = true;
                        continue;
                    }

                    string labelPath = Path.Combine(recordedFolder, BuildMovieStrmFileName(recordedMovie.FolderName, wanted.VersionLabel, provider.RegexRemovalPatterns));
                    bool free = !File.Exists(labelPath);
                    if (free || (owners.OwnerOf(ReadStrmUrl(labelPath)) is int holder && holder >= 0 && holder != streamId))
                    {
                        roleLedger.RegisterCandidate(labelPath, streamId, wanted.Url);
                    }
                }
                else if (candidate is { } kept
                    && ownFileHere
                    && FolderIdentity.TryParseTmdbId(recordedMovie.FolderName, out _)
                    && Directory.Exists(recordedFolder))
                {
                    // The stream's file here is an alternative of a label another stream holds, or
                    // that cleanup has since emptied, kept by a run that could not read every
                    // category when the setting was turned on. Any tag it was written under counts. Unchanged, the stream would keep it until a full sync; the write path
                    // drops it again and removes the file once the label is safely held
                    // (CodeRabbit on #207).
                    string labelName = BuildMovieStrmFileName(recordedMovie.FolderName, kept.VersionLabel, provider.RegexRemovalPatterns);
                    string labelPath = Path.Combine(recordedFolder, labelName);
                    // Also when the label's file is the stream's own already: a handover gave it
                    // the label but the alternative could not be removed then. Not when another
                    // provider holds the label; this provider's file is then a proper alternative.
                    bool labelOfThisProvider = !File.Exists(labelPath)
                        || (owners.OwnerOf(ReadStrmUrl(labelPath)) is int labelHolder && labelHolder >= 0);
                    if (labelOfThisProvider
                        && OwnAlternativesOfLabel(recordedFolder, labelName, streamId, owners).Count > 0)
                    {
                        writeAgain = true;
                    }
                }
            }
        }

        return writeAgain;
    }

    /// <summary>
    /// The categories whose folders an unread item may have copies in: every mapped one in
    /// Multiple folder mode, else just its own.
    /// </summary>
    private static IEnumerable<int> AllMappedCategories(Dictionary<int, List<string>> folderMappings, int categoryId)
        => folderMappings.Count > 0 ? folderMappings.Keys.Append(categoryId) : [categoryId];

    /// <summary>
    /// Whether this provider's sync loads and saves a snapshot: for incremental sync, for TMDB
    /// grouping, or for keeping the items of a category the provider did not list (GitHub #171),
    /// which only matters while orphan cleanup is on. Also while language label settings are
    /// filled in: the snapshot records whether files may still carry labels, which the run after
    /// grouping is turned off needs to replace them (firestaerter3 on #201).
    /// </summary>
    private static bool UsesSnapshot(ProviderConfig provider)
        => provider.EnableIncrementalSync || provider.GroupMoviesByTmdbId || provider.CleanupOrphans
            || !string.IsNullOrWhiteSpace(provider.VersionLanguageRules) || !string.IsNullOrWhiteSpace(provider.VersionLanguageDefault);

    /// <summary>
    /// Decides which categories are unread this run, and for those still within the limit keeps
    /// the files and snapshot entries of the items the previous snapshot recorded under them
    /// (GitHub #171). Shared by movies and series; the callbacks do the type-specific part.
    /// </summary>
    /// <typeparam name="TEntry">MovieSnapshot or SeriesSnapshot.</typeparam>
    /// <returns>How many items were kept.</returns>
    private int KeepItemsOfUnreadCategories<TEntry>(
        string kind,
        ProviderConfig provider,
        List<Category> fetchedCategories,
        ConcurrentDictionary<int, int> categoryItemCounts,
        ConcurrentDictionary<int, byte> failedCategoryIds,
        Func<int, bool> inScope,
        Dictionary<int, TEntry>? previousItems,
        Func<TEntry, int> categoryOf,
        Dictionary<int, DateTime>? previousSince,
        Func<int, bool> collected,
        Func<int, bool> excluded,
        ConcurrentDictionary<int, byte> unreadIds,
        ConcurrentDictionary<int, DateTime> sinceToSave,
        Action<int, TEntry> keep,
        Action<int, TEntry> keepCopyInCategory)
    {
        previousItems ??= new Dictionary<int, TEntry>();
        var previousCategoryIds = previousItems.Values.Select(categoryOf).ToHashSet();

        // A category still selected that the provider's category list left out this run is not
        // read either. One the user deselected is out of scope and cleaned up as before; 0 is
        // where items without a category are recorded, not a category.
        var listedIds = fetchedCategories.Select(c => c.CategoryId).ToHashSet();
        var unlisted = previousCategoryIds.Where(id => id != 0 && inScope(id) && !listedIds.Contains(id));
        var unread = UnreadCategories.Find(categoryItemCounts, failedCategoryIds.Keys.Concat(unlisted), previousCategoryIds);
        if (unread.Count == 0)
        {
            return 0;
        }

        var now = DateTime.UtcNow;
        int kept = 0;
        foreach (var categoryId in unread)
        {
            unreadIds.TryAdd(categoryId, 0);
            var categoryName = fetchedCategories.FirstOrDefault(c => c.CategoryId == categoryId)?.CategoryName ?? string.Empty;

            // The first unread run starts the clock; later ones keep its time, or the limit below
            // would never be reached.
            var since = previousSince != null && previousSince.TryGetValue(categoryId, out var recorded) ? recorded : now;

            var underCategory = previousItems
                .Where(p => categoryOf(p.Value) == categoryId && !excluded(p.Key))
                .ToList();
            var items = underCategory.Where(p => !collected(p.Key)).ToList();

            // Listed under another category this run, so written there, but its copy in this
            // category's folder (Multiple folder mode) was only wanted through this category.
            // Keep that copy too; the item itself is already in the new snapshot (codex review).
            var listedElsewhere = underCategory.Where(p => collected(p.Key)).ToList();

            // A failed category with nothing recorded under it has nothing to keep, and the fetch
            // already logged its own warning. Starting a clock for it would only produce a
            // misleading "no longer kept" warning a week later.
            if (items.Count == 0 && listedElsewhere.Count == 0)
            {
                continue;
            }

            if (UnreadCategories.UnreadTooLong(since, now, provider.FullSyncIntervalDays))
            {
                // Long enough to believe the provider really emptied it. Neither the files nor the
                // since-time are kept, so the items are cleaned up like any other orphan.
                _logger.LogWarning(
                    "{Kind} category {CategoryId} ({CategoryName}) has not been read since {Since:u}, longer than the full sync interval of {Days} days. Its {Count} items are no longer kept and are cleaned up as orphans.",
                    kind,
                    categoryId,
                    categoryName,
                    since,
                    provider.FullSyncIntervalDays,
                    items.Count);
                continue;
            }

            sinceToSave[categoryId] = since;
            foreach (var (itemId, entry) in items)
            {
                keep(itemId, entry);
            }

            foreach (var (itemId, entry) in listedElsewhere)
            {
                keepCopyInCategory(itemId, entry);
            }

            kept += items.Count;
            _logger.LogWarning(
                "{Kind} category {CategoryId} ({CategoryName}) could not be read or came back empty although it had items before. Keeping its {Count} items from the previous sync; unread since {Since:u}, they are cleaned up after {Days} days.",
                kind,
                categoryId,
                categoryName,
                items.Count,
                since,
                provider.FullSyncIntervalDays);
        }

        return kept;
    }

    /// <summary>
    /// Marks one stream's own STRM files in a folder as still wanted, so orphan cleanup leaves
    /// them alone while the files of its folder-mates answer for themselves. A file belongs to the
    /// stream and provider its URL names; one whose URL cannot be read that way (Dispatcharr) is
    /// judged by its name. Files carrying the stream's own " - id" suffix are recorded as alternatives.
    /// A file the stream's own account wrote under a provider tag it no longer has (the providers
    /// before it in the list changed, so its tag moved) is kept and recorded only while the file
    /// the stream uses now does not exist, the way <see cref="AlternativePath"/> reuses it. Once the
    /// current file exists, the obsolete one is left out so orphan cleanup removes it.
    /// </summary>
    /// <param name="folder">Folder to look in. Missing folders are ignored.</param>
    /// <param name="streamId">The stream whose files should survive cleanup.</param>
    /// <param name="syncedFiles">The run's set of files that must survive cleanup.</param>
    /// <param name="ledger">Receives the stream's alternative files.</param>
    /// <param name="owners">Tells whose stream a file's URL names.</param>
    /// <param name="keepUnattributed">Whether a file that cannot be attributed to any stream is kept.</param>
    /// <param name="groupOwner">The owner of the TMDB group the stream was a guest of, or null.</param>
    private static void ProtectOwnStrmIn(
        string folder,
        int streamId,
        ConcurrentDictionary<string, byte> syncedFiles,
        MovieRoleLedger ledger,
        StrmOwnerResolver owners,
        bool keepUnattributed,
        int? groupOwner)
    {
        if (!Directory.Exists(folder))
        {
            return;
        }

        string legacySuffix = $" - {streamId}.strm";
        string? taggedSuffix = owners.AlternativeTag is null ? null : $" - {streamId} - {owners.AlternativeTag}.strm";
        foreach (var strmFile in Directory.GetFiles(folder, "*.strm"))
        {
            string fileName = Path.GetFileName(strmFile);
            string? suffix = taggedSuffix is not null && fileName.EndsWith(taggedSuffix, StringComparison.OrdinalIgnoreCase)
                ? taggedSuffix
                : (fileName.EndsWith(legacySuffix, StringComparison.OrdinalIgnoreCase) ? legacySuffix : null);
            bool ownSuffix = suffix is not null;
            int? owner = owners.OwnerOf(ReadStrmUrl(strmFile));
            bool protect = owner.HasValue ? owner.Value == streamId : (ownSuffix || keepUnattributed);
            if (!protect)
            {
                continue;
            }

            string? obsoletePrimaryName = suffix is null && owner == streamId
                ? ObsoleteTaggedPrimaryName(fileName, streamId, owners.AlternativeTag)
                : null;
            if (obsoletePrimaryName is not null)
            {
                if (ReusesObsoleteStrm(folder, strmFile, obsoletePrimaryName, streamId, owners))
                {
                    syncedFiles.TryAdd(strmFile, 0);
                    ledger.RegisterAlternative(Path.Combine(folder, obsoletePrimaryName), streamId, strmFile, groupOwner, groupOwner.HasValue, processed: false);
                }

                continue;
            }

            syncedFiles.TryAdd(strmFile, 0);
            if (suffix is not null)
            {
                ledger.RegisterAlternative(Path.Combine(folder, fileName[..^suffix.Length] + ".strm"), streamId, strmFile, groupOwner, groupOwner.HasValue, processed: false);
            }
        }
    }

    /// <summary>
    /// Removes the other files a stream holds in a folder once its current ones are written: the
    /// plain name after labels were turned on, the old label after a rule change, the labelled
    /// name after labels were turned off, and the " - id" alternatives of each. A file is only
    /// removed when its URL names this stream of this provider, so a Dispatcharr file or another
    /// stream's file is left to orphan cleanup.
    /// </summary>
    /// <param name="movieFolder">The movie's folder.</param>
    /// <param name="streamId">The stream whose superseded files go.</param>
    /// <param name="keep">The stream's files written or confirmed this run.</param>
    /// <param name="claimedPaths">Paths any stream claimed this run; those are never removed.</param>
    /// <param name="owners">Tells whose stream a file's URL names.</param>
    /// <param name="removed">Receives each path that was removed.</param>
    private void RemoveSupersededStrm(
        string movieFolder,
        int streamId,
        List<string> keep,
        ConcurrentDictionary<string, byte> claimedPaths,
        StrmOwnerResolver owners,
        ConcurrentDictionary<string, byte> removed)
    {
        if (!Directory.Exists(movieFolder))
        {
            return;
        }

        foreach (var path in Directory.GetFiles(movieFolder, "*.strm"))
        {
            if (keep.Contains(path, StringComparer.OrdinalIgnoreCase)
                || claimedPaths.ContainsKey(path)
                || owners.OwnerOf(ReadStrmUrl(path)) != streamId)
            {
                continue;
            }

            try
            {
                File.Delete(path);
                removed.TryAdd(path, 0);
                _logger.LogInformation("Removed {Path}: stream {StreamId} now writes a file with a different name", path, streamId);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not remove {Path}, the earlier file of stream {StreamId}; orphan cleanup handles it", path, streamId);
            }
        }
    }

    /// <summary>
    /// Marks the STRM files in a folder that belong to one stream as still wanted. A file whose
    /// address names another stream is left to answer for itself; one whose address names no
    /// stream id at all (a Dispatcharr proxy URL) is kept, since it cannot be told apart.
    /// </summary>
    /// <param name="folder">Folder to look in. Missing folders are ignored.</param>
    /// <param name="streamId">The stream whose files should survive cleanup.</param>
    /// <param name="syncedFiles">The run's set of files that must survive cleanup.</param>
    internal static void ProtectOwnStrmFilesIn(string folder, int streamId, ConcurrentDictionary<string, byte> syncedFiles)
    {
        if (!Directory.Exists(folder))
        {
            return;
        }

        foreach (var strmFile in Directory.GetFiles(folder, "*.strm"))
        {
            // A grouped guest's file is named "... - {streamId}.strm", whatever its URL looks like,
            // so that name settles whose file it is even for a Dispatcharr URL (CodeRabbit).
            // The folder's own plain file is never a guest, even when its title ends in " - 2049".
            var guest = string.Equals(Path.GetFileNameWithoutExtension(strmFile), Path.GetFileName(folder), StringComparison.OrdinalIgnoreCase)
                ? null
                : GuestStreamIdInFileName(strmFile);
            var named = guest ?? StreamIdInStrmUrl(ReadStrmUrl(strmFile));
            if (named is null || named == streamId)
            {
                syncedFiles.TryAdd(strmFile, 0);
            }
        }
    }

    /// <summary>
    /// The stream id a grouped guest's file name ends in (<c>… - 123.strm</c>), or null.
    /// </summary>
    /// <param name="path">The STRM file path.</param>
    /// <returns>The stream id, or null for any other name.</returns>
    internal static int? GuestStreamIdInFileName(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var dash = name.LastIndexOf(" - ", StringComparison.Ordinal);
        return dash >= 0 && int.TryParse(name[(dash + 3)..], NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;
    }

    /// <summary>
    /// The stream id an Xtream movie or episode URL ends in (<c>…/123.mkv</c>), or null.
    /// </summary>
    /// <param name="url">The URL read from a STRM file.</param>
    /// <returns>The stream id, or null when the URL does not end in one.</returns>
    internal static int? StreamIdInStrmUrl(string? url)
    {
        if (string.IsNullOrEmpty(url))
        {
            return null;
        }

        var path = url.Split('?', '#')[0];
        var last = path[(path.LastIndexOf('/') + 1)..];
        var dot = last.IndexOf('.', StringComparison.Ordinal);
        var digits = dot > 0 ? last[..dot] : last;
        return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;
    }

    /// <summary>
    /// The file name a stream uses when another stream holds the primary: the primary's name with
    /// the stream id before the extension, followed by the provider tag when there is one.
    /// </summary>
    /// <param name="primaryFileName">The name the primary file has or would have.</param>
    /// <param name="streamId">The stream the alternative belongs to.</param>
    /// <param name="providerTag">Tag of a provider that shares its library path, or null.</param>
    /// <returns>The alternative's file name.</returns>
    internal static string AlternativeFileName(string primaryFileName, int streamId, string? providerTag = null)
        => $"{Path.GetFileNameWithoutExtension(primaryFileName)} - {streamId}{(providerTag is null ? string.Empty : $" - {providerTag}")}{Path.GetExtension(primaryFileName)}";

    /// <summary>
    /// Where a stream's alternative file goes. A provider that shares its library path tags its
    /// names, but an untagged file this provider's stream already wrote there (named before tags
    /// existed) is kept as it is, so the file is not renamed and Jellyfin does not see a new item.
    /// </summary>
    /// <param name="movieFolder">The movie's folder.</param>
    /// <param name="primaryFileName">The name the primary file has or would have.</param>
    /// <param name="streamId">The stream the alternative belongs to.</param>
    /// <param name="owners">Tells whose stream a file's URL names and which tag the provider uses.</param>
    /// <returns>
    /// The path of the alternative file, or null when the file already at the stream's name is
    /// another stream's (for instance a tag this provider inherited from one that left). The caller
    /// must not write then. A file left under a tag the provider no longer has is reused while the
    /// current name is free, so the next sync does not write a second file beside it.
    /// </returns>
    private static string? AlternativePath(string movieFolder, string primaryFileName, int streamId, StrmOwnerResolver owners)
    {
        string tagged = Path.Combine(movieFolder, AlternativeFileName(primaryFileName, streamId, owners.AlternativeTag));
        if (File.Exists(tagged))
        {
            return StrmBelongsToOtherStream(tagged, streamId, owners) ? null : tagged;
        }

        return OwnedLegacyAlternative(movieFolder, primaryFileName, streamId, owners)
            ?? FindObsoleteTaggedStrm(movieFolder, primaryFileName, streamId, owners)
            ?? tagged;
    }

    /// <summary>
    /// The alternative files of a label that are this stream's own: under the provider's current
    /// tag, untagged from before tags, or under a tag the provider no longer has. Ownership is read
    /// from each file's URL.
    /// </summary>
    /// <param name="movieFolder">The movie's folder.</param>
    /// <param name="primaryFileName">The label's file name.</param>
    /// <param name="streamId">The stream.</param>
    /// <param name="owners">Tells whose stream a file's URL names and which tag the provider uses.</param>
    /// <returns>The paths, possibly none.</returns>
    private static List<string> OwnAlternativesOfLabel(string movieFolder, string primaryFileName, int streamId, StrmOwnerResolver owners)
    {
        var found = new List<string>();
        if (!Directory.Exists(movieFolder))
        {
            return found;
        }

        foreach (var file in Directory.GetFiles(movieFolder, "*.strm"))
        {
            string name = Path.GetFileName(file);
            bool alternativeName = string.Equals(name, AlternativeFileName(primaryFileName, streamId), StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, AlternativeFileName(primaryFileName, streamId, owners.AlternativeTag), StringComparison.OrdinalIgnoreCase)
                || string.Equals(ObsoleteTaggedPrimaryName(name, streamId, owners.AlternativeTag), primaryFileName, StringComparison.OrdinalIgnoreCase);
            if (alternativeName && owners.OwnerOf(ReadStrmUrl(file)) == streamId)
            {
                found.Add(file);
            }
        }

        return found;
    }

    /// <summary>
    /// The untagged alternative file this stream wrote before its provider got a tag, when it is
    /// still there and its URL is the stream's own.
    /// </summary>
    /// <param name="movieFolder">The movie's folder.</param>
    /// <param name="primaryFileName">The name the primary file has or would have.</param>
    /// <param name="streamId">The stream the alternative belongs to.</param>
    /// <param name="owners">Tells whose stream a file's URL names and which tag the provider uses.</param>
    /// <returns>The file's path, or null when there is none, or the provider has no tag.</returns>
    private static string? OwnedLegacyAlternative(string movieFolder, string primaryFileName, int streamId, StrmOwnerResolver owners)
    {
        if (owners.AlternativeTag is null)
        {
            return null;
        }

        string legacy = Path.Combine(movieFolder, AlternativeFileName(primaryFileName, streamId));
        return File.Exists(legacy) && owners.OwnerOf(ReadStrmUrl(legacy)) == streamId ? legacy : null;
    }

    /// <summary>
    /// A file of this stream and account carrying a provider tag the provider no longer has. Tags
    /// follow a provider's position among those sharing its path, so removing one moves the others
    /// up and leaves their files under the old tag. Ownership is read from the URL, so a file that
    /// is another provider's is never returned, whatever its name says.
    /// </summary>
    /// <param name="movieFolder">The movie's folder.</param>
    /// <param name="primaryFileName">The name the primary file has or would have.</param>
    /// <param name="streamId">The stream the alternative belongs to.</param>
    /// <param name="owners">Tells whose stream a file's URL names and which tag the provider uses.</param>
    /// <returns>The path of the file, the first by name when there are several, or null.</returns>
    private static string? FindObsoleteTaggedStrm(string movieFolder, string primaryFileName, int streamId, StrmOwnerResolver owners)
    {
        if (!Directory.Exists(movieFolder))
        {
            return null;
        }

        return Directory.GetFiles(movieFolder, "*.strm")
            .Where(f => string.Equals(ObsoleteTaggedPrimaryName(Path.GetFileName(f), streamId, owners.AlternativeTag), primaryFileName, StringComparison.OrdinalIgnoreCase)
                        && owners.OwnerOf(ReadStrmUrl(f)) == streamId)
            .OrderBy(f => f, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    /// <summary>
    /// The primary file name an alternative named <c>&lt;name&gt; - &lt;stream id&gt; - p&lt;n&gt;.strm</c>
    /// belongs to, when its tag is not the one the provider uses now.
    /// </summary>
    /// <param name="fileName">A STRM file name.</param>
    /// <param name="streamId">The stream the alternative should belong to.</param>
    /// <param name="currentTag">The tag the provider uses now, or null.</param>
    /// <returns>The primary's file name, or null when the name is not a tagged alternative of the stream or carries the current tag.</returns>
    internal static string? ObsoleteTaggedPrimaryName(string fileName, int streamId, string? currentTag)
    {
        const string Extension = ".strm";
        if (!fileName.EndsWith(Extension, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string body = fileName[..^Extension.Length];
        int tagStart = body.LastIndexOf(" - p", StringComparison.OrdinalIgnoreCase);
        if (tagStart < 0)
        {
            return null;
        }

        string tag = body[(tagStart + 3)..];
        if (tag.Length < 2
            || tag.AsSpan(1).ContainsAnyExceptInRange('0', '9')
            || string.Equals(tag, currentTag, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string idPart = $" - {streamId}";
        string head = body[..tagStart];
        return head.Length > idPart.Length && head.EndsWith(idPart, StringComparison.OrdinalIgnoreCase)
            ? head[..^idPart.Length] + Extension
            : null;
    }

    /// <summary>
    /// Whether an obsolete tagged file is the one <see cref="AlternativePath"/> would reuse: the
    /// stream has no file under its current name, no untagged file of its own, and this is the
    /// first obsolete file by name.
    /// </summary>
    /// <param name="folder">The movie's folder.</param>
    /// <param name="strmFile">The obsolete file.</param>
    /// <param name="primaryFileName">The name the primary file has or would have.</param>
    /// <param name="streamId">The stream the alternative belongs to.</param>
    /// <param name="owners">Tells whose stream a file's URL names and which tag the provider uses.</param>
    /// <returns>True when the file should be kept and recorded as the stream's alternative.</returns>
    private static bool ReusesObsoleteStrm(string folder, string strmFile, string primaryFileName, int streamId, StrmOwnerResolver owners)
        => !File.Exists(Path.Combine(folder, AlternativeFileName(primaryFileName, streamId, owners.AlternativeTag)))
           && OwnedLegacyAlternative(folder, primaryFileName, streamId, owners) is null
           && string.Equals(FindObsoleteTaggedStrm(folder, primaryFileName, streamId, owners), strmFile, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The configured providers that write to the same library folder as this one, in
    /// configuration order. Enabled or not, so switching a provider off renames nothing.
    /// </summary>
    /// <param name="providers">All configured providers.</param>
    /// <param name="provider">The provider asking.</param>
    /// <returns>The providers sharing its folder, itself included; empty for a blank path.</returns>
    internal static List<ProviderConfig> SharingProviders(IEnumerable<ProviderConfig> providers, ProviderConfig provider)
    {
        string path = provider.EffectiveLibraryPath;
        return path.Length == 0
            ? new List<ProviderConfig>()
            : providers.Where(p => string.Equals(p.EffectiveLibraryPath, path, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    /// <summary>
    /// The tag a provider puts in its alternative file names so they cannot meet another
    /// provider's on a shared library path: "p2" for the second provider of the path, "p3" for the
    /// third. The first provider and providers alone on their path get none, so their names are the
    /// ones every earlier version wrote.
    /// </summary>
    /// <param name="providers">All configured providers.</param>
    /// <param name="provider">The provider asking.</param>
    /// <returns>The tag, or null.</returns>
    internal static string? AlternativeTag(IEnumerable<ProviderConfig> providers, ProviderConfig provider)
    {
        var sharing = SharingProviders(providers, provider);
        int position = sharing.FindIndex(p => ReferenceEquals(p, provider));
        if (position < 0)
        {
            position = sharing.FindIndex(p => string.Equals(p.BaseUrl, provider.BaseUrl, StringComparison.Ordinal)
                && string.Equals(p.Username, provider.Username, StringComparison.Ordinal));
        }

        return sharing.Count > 1 && position > 0 ? $"p{position + 1}" : null;
    }

    /// <summary>
    /// The stream id an Xtream movie URL (<c>.../movie/user/pass/123.mp4</c>) points at. Null for
    /// anything else, Dispatcharr URLs included, since those carry a provider's id.
    /// </summary>
    /// <param name="url">URL read from a STRM file, may be null.</param>
    /// <returns>The stream id, or null when the URL does not name one.</returns>
    internal static int? ParseMovieStreamId(string? url)
    {
        if (string.IsNullOrEmpty(url))
        {
            return null;
        }

        int cut = url.IndexOfAny(['?', '#']);
        string path = cut >= 0 ? url[..cut] : url;
        if (!path.Contains("/movie/", StringComparison.Ordinal) || path.Contains("/proxy/vod/", StringComparison.Ordinal))
        {
            return null;
        }

        string last = path[(path.LastIndexOf('/') + 1)..];
        int dot = last.LastIndexOf('.');
        if (dot > 0)
        {
            last = last[..dot];
        }

        return int.TryParse(last, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int id) ? id : null;
    }

    /// <summary>
    /// The stream the file at this path names, when it is on disk and names a stream other than
    /// the one asking. A file whose URL names no stream (Dispatcharr, unreadable) names none.
    /// </summary>
    /// <param name="path">Path of the primary or alternative file.</param>
    /// <param name="streamId">The stream asking.</param>
    /// <param name="owners">Tells whose stream a file's URL names.</param>
    /// <returns>The other stream's id, <see cref="StrmOwnerResolver.OtherProvider"/> for another provider's file, or null.</returns>
    private static int? StrmOwnerOnDisk(string path, int streamId, StrmOwnerResolver owners)
        => File.Exists(path)
           && owners.OwnerOf(ReadStrmUrl(path)) is int owner
           && owner != streamId
            ? owner
            : null;

    // The Xtream URL a movie STRM holds, with mp4 when the provider names no container.
    private static string MovieStreamUrl(ConnectionInfo connectionInfo, int streamId, string? extension)
        => $"{connectionInfo.BaseUrl}/movie/{connectionInfo.UserName}/{connectionInfo.Password}/{streamId}.{(string.IsNullOrEmpty(extension) ? "mp4" : extension)}";

    /// <summary>
    /// Whether the file at this path is on disk and demonstrably another stream's. A file whose
    /// URL names no stream (Dispatcharr, unreadable) is not.
    /// </summary>
    /// <param name="path">Path of the primary or alternative file.</param>
    /// <param name="streamId">The stream asking.</param>
    /// <param name="owners">Tells whose stream a file's URL names.</param>
    /// <returns>True when the file's URL names a different stream, or another provider's.</returns>
    private static bool StrmBelongsToOtherStream(string path, int streamId, StrmOwnerResolver owners)
        => StrmOwnerOnDisk(path, streamId, owners) is not null;

    /// <summary>
    /// Builds the resolver that tells which stream and provider a STRM file's URL belongs to.
    /// Stream ids repeat across providers, so on a library path several providers write to, a file
    /// only counts as the provider's own when its URL points at the provider's server.
    /// </summary>
    /// <param name="provider">The provider syncing.</param>
    /// <returns>The resolver.</returns>
    private static StrmOwnerResolver CreateOwnerResolver(ProviderConfig provider)
    {
        var connectionInfo = new ConnectionInfo(provider.BaseUrl, provider.Username, provider.Password);
        var providers = Plugin.Instance.Configuration.Providers;
        return new StrmOwnerResolver(
            connectionInfo.BaseUrl,
            SharingProviders(providers, provider).Count > 1,
            AlternativeTag(providers, provider),
            connectionInfo.UserName);
    }

    /// <summary>
    /// After a TMDB group's owner was replaced by a promoted guest, records the new owner for every
    /// member of the group, so the next run does not take the promoted file for a guest again.
    /// </summary>
    /// <param name="newOwnerId">The promoted stream.</param>
    /// <param name="allMovies">Movies collected this run.</param>
    /// <param name="identities">Identities resolved during this run; updated.</param>
    /// <param name="previousSnapshot">Snapshot from the previous run, may be null.</param>
    private static void ReassignGroupOwner(
        int newOwnerId,
        ConcurrentBag<StreamInfo> allMovies,
        ConcurrentDictionary<int, ItemIdentity> identities,
        ContentSnapshot? previousSnapshot)
    {
        var current = EffectiveMovieIdentity(identities, previousSnapshot, newOwnerId);
        if (current.GroupOwnerStreamId is not int oldOwner || oldOwner == newOwnerId)
        {
            return;
        }

        foreach (int memberId in allMovies.Select(m => m.StreamId).Distinct())
        {
            var member = EffectiveMovieIdentity(identities, previousSnapshot, memberId);
            if (member.GroupOwnerStreamId == oldOwner)
            {
                identities[memberId] = new ItemIdentity(member.FolderName, member.TmdbId, null, member.Source, newOwnerId);
            }
        }
    }

    /// <summary>
    /// What to record for a movie: what this run worked out, or what the last run recorded when
    /// this run never looked at the item (GitHub #88).
    /// </summary>
    /// <param name="identities">Identities resolved during this run.</param>
    /// <param name="previousSnapshot">Snapshot from the previous run, may be null.</param>
    /// <param name="streamId">Stream to look up.</param>
    /// <returns>Folder, id and where the id came from.</returns>
    internal static (string FolderName, int? TmdbId, ItemIdSource Source, int? GroupOwnerStreamId) EffectiveMovieIdentity(
        ConcurrentDictionary<int, ItemIdentity> identities,
        ContentSnapshot? previousSnapshot,
        int streamId)
    {
        // A stream this run handled wins outright, including when it resolved to no id: that is a
        // fresh answer, not a missing one.
        if (identities.TryGetValue(streamId, out var identity))
        {
            return (identity.FolderName, identity.TmdbId, identity.Source, identity.GroupOwnerStreamId);
        }

        if (previousSnapshot != null && previousSnapshot.Movies.TryGetValue(streamId, out var earlier))
        {
            return (earlier.FolderName, earlier.TmdbId, earlier.TmdbIdSource, earlier.GroupOwnerStreamId);
        }

        return (string.Empty, null, ItemIdSource.None, null);
    }

    /// <summary>
    /// The series equivalent of <see cref="EffectiveMovieIdentity"/>.
    /// </summary>
    /// <param name="identities">Identities resolved during this run.</param>
    /// <param name="previousSnapshot">Snapshot from the previous run, may be null.</param>
    /// <param name="seriesId">Series to look up.</param>
    /// <returns>Folder, ids and where they came from.</returns>
    internal static (string FolderName, int? TmdbId, int? TvdbId, ItemIdSource Source) EffectiveSeriesIdentity(
        ConcurrentDictionary<int, ItemIdentity> identities,
        ContentSnapshot? previousSnapshot,
        int seriesId)
    {
        if (identities.TryGetValue(seriesId, out var identity))
        {
            return (identity.FolderName, identity.TmdbId, identity.TvdbId, identity.Source);
        }

        if (previousSnapshot != null && previousSnapshot.Series.TryGetValue(seriesId, out var earlier))
        {
            return (earlier.FolderName, earlier.TmdbId, earlier.TvdbId, earlier.IdSource);
        }

        return (string.Empty, null, null, ItemIdSource.None);
    }

    /// <summary>
    /// Episode numbers to record for a series in the new snapshot, under the same rule as
    /// <see cref="EffectiveEpisodeCount"/>: fetched this run wins, a skipped series keeps the earlier
    /// record while its last_modified is unchanged, and anything else records nothing.
    /// </summary>
    /// <param name="seriesInfo">Series info fetched during this run.</param>
    /// <param name="previousSnapshot">Snapshot from the previous run, may be null.</param>
    /// <param name="series">Series to look up.</param>
    /// <returns>The encoded numbers, or null when they are not known.</returns>
    internal static string? EffectiveEpisodeNumbers(
        ConcurrentDictionary<int, SeriesStreamInfo> seriesInfo,
        ContentSnapshot? previousSnapshot,
        Series series)
    {
        if (seriesInfo.TryGetValue(series.SeriesId, out var info))
        {
            return EpisodeNumberSet.Encode(info);
        }

        if (previousSnapshot != null &&
            previousSnapshot.Series.TryGetValue(series.SeriesId, out var earlier) &&
            Math.Abs((series.LastModified.GetValueOrDefault() - earlier.LastModified).TotalSeconds) < 1)
        {
            return earlier.EpisodeNumbers;
        }

        return null;
    }

    /// <summary>
    /// Episode count to record for a series in the new snapshot. A series smart-skipped this run
    /// has no fetched info, so it keeps the previous count while its last_modified is unchanged.
    /// Recording 0 instead makes the next sync fetch every skipped series again. A series that was
    /// fetched but came back without episodes stays at 0, so the next sync reads it again.
    /// </summary>
    /// <param name="seriesInfo">Series info fetched during this run.</param>
    /// <param name="previousSnapshot">Snapshot from the previous run, may be null.</param>
    /// <param name="series">Series to look up.</param>
    /// <param name="provider">The provider, whose file name settings decide which episodes share a file.</param>
    /// <returns>The number of episode files, or 0 when it is not known.</returns>
    internal static int EffectiveEpisodeCount(
        ConcurrentDictionary<int, SeriesStreamInfo> seriesInfo,
        ContentSnapshot? previousSnapshot,
        Series series,
        ProviderConfig provider)
    {
        if (seriesInfo.TryGetValue(series.SeriesId, out var info))
        {
            return CountEpisodeFiles(SanitizeFileName(series.Name, provider.CustomTitleRemoveTerms), info, provider);
        }

        if (previousSnapshot != null &&
            previousSnapshot.Series.TryGetValue(series.SeriesId, out var earlier) &&
            Math.Abs((series.LastModified.GetValueOrDefault() - earlier.LastModified).TotalSeconds) < 1)
        {
            return earlier.EpisodeCount;
        }

        return 0;
    }

    /// <summary>
    /// Whether a metadata id is worth acting on. Providers routinely send 0 for "no id", and a
    /// grouping feature that treats 0 as an id would put every such film in one folder and then
    /// offer that folder for an irreversible merge (GitHub #88).
    /// </summary>
    /// <param name="id">The id as the provider reported it.</param>
    /// <returns>True when the id identifies something.</returns>
    internal static bool IsUsableMetadataId(int id) => id > 0;

    internal static bool ShouldSkipUnmatchedMovie(
        bool skipUnmatchedMovies,
        bool hasOverride,
        int? providerTmdbId,
        int? autoLookupTmdbId,
        string? existingFolderName)
    {
        if (!skipUnmatchedMovies || hasOverride || providerTmdbId.HasValue || autoLookupTmdbId.HasValue)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(existingFolderName)
            && existingFolderName.Contains("[tmdbid-", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Builds a movie folder name, optionally with TMDb ID suffix.
    /// </summary>
    /// <param name="sanitizedName">The sanitized movie name.</param>
    /// <param name="year">Optional release year.</param>
    /// <param name="overrides">Dictionary of folder name to TMDb ID overrides.</param>
    /// <param name="providerTmdbId">Optional TMDB ID from provider (Xtream API).</param>
    /// <param name="autoLookupTmdbId">Optional TMDb ID from automatic lookup.</param>
    /// <returns>Folder name, with [tmdbid-X] suffix if ID exists.</returns>
    internal static string BuildMovieFolderName(string sanitizedName, int? year, Dictionary<string, int> overrides, int? providerTmdbId = null, int? autoLookupTmdbId = null)
    {
        string baseName = year.HasValue ? $"{sanitizedName} ({year})" : sanitizedName;

        // Priority: manual override > provider TMDB > auto-lookup > no ID
        if (overrides.TryGetValue(baseName, out int tmdbId))
        {
            return $"{baseName} [tmdbid-{tmdbId}]";
        }

        if (providerTmdbId.HasValue)
        {
            return $"{baseName} [tmdbid-{providerTmdbId.Value}]";
        }

        if (autoLookupTmdbId.HasValue)
        {
            return $"{baseName} [tmdbid-{autoLookupTmdbId.Value}]";
        }

        return baseName;
    }

    /// <summary>
    /// Builds a series folder name, optionally with TMDB or TVDb ID suffix.
    /// </summary>
    /// <param name="sanitizedName">The sanitized series name.</param>
    /// <param name="year">Optional premiere year.</param>
    /// <param name="overrides">Dictionary of folder name to TVDb ID overrides.</param>
    /// <param name="providerTmdbId">Optional TMDB ID from provider (Xtream API).</param>
    /// <param name="autoLookupTvdbId">Optional TVDb ID from automatic lookup.</param>
    /// <returns>Folder name, with [tmdbid-X] or [tvdbid-X] suffix if ID exists.</returns>
    internal static string BuildSeriesFolderName(string sanitizedName, int? year, Dictionary<string, int> overrides, int? providerTmdbId = null, int? autoLookupTvdbId = null)
    {
        string baseName = year.HasValue ? $"{sanitizedName} ({year})" : sanitizedName;

        // Priority: manual override > provider TMDB > TVDB lookup > no ID
        if (overrides.TryGetValue(baseName, out int tvdbId))
        {
            return $"{baseName} [tvdbid-{tvdbId}]";
        }

        if (providerTmdbId.HasValue)
        {
            return $"{baseName} [tmdbid-{providerTmdbId.Value}]";
        }

        if (autoLookupTvdbId.HasValue)
        {
            return $"{baseName} [tvdbid-{autoLookupTvdbId.Value}]";
        }

        return baseName;
    }

    private static bool StrmContentMatches(string strmPath, string expectedUrl)
        => string.Equals(ReadStrmUrl(strmPath), expectedUrl, StringComparison.Ordinal);

    private static void CollectExistingStrmFiles(string basePath, HashSet<string> files)
    {
        if (!Directory.Exists(basePath))
        {
            return;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(basePath, "*.strm", SearchOption.AllDirectories))
            {
                files.Add(file);
            }
        }
        catch (DirectoryNotFoundException)
        {
            // Directory was deleted during enumeration
        }
        catch (IOException)
        {
            // I/O error during enumeration (permissions, corrupted filesystem, etc.)
        }
    }

    /// <summary>
    /// Deletes the NFO and thumbnail the sync writes next to an episode STRM file
    /// (<c>&lt;name&gt;.nfo</c> and <c>&lt;name&gt;-thumb.&lt;ext&gt;</c>). Missing files are ignored.
    /// </summary>
    /// <param name="strmPath">Path of the episode STRM file that was deleted.</param>
    internal static void DeleteEpisodeSidecars(string strmPath)
    {
        string? directory = Path.GetDirectoryName(strmPath);
        if (string.IsNullOrEmpty(directory))
        {
            return;
        }

        string stem = Path.GetFileNameWithoutExtension(strmPath);
        string[] sidecars =
        [
            $"{stem}.nfo",
            $"{stem}-thumb.jpg",
            $"{stem}-thumb.png",
            $"{stem}-thumb.webp",
            $"{stem}-thumb.gif",
        ];

        foreach (var sidecar in sidecars)
        {
            try
            {
                DeleteSidecar(Path.Combine(directory, sidecar));
            }
            catch (IOException)
            {
                // Leave it; the folder check will keep the folder instead.
            }
            catch (UnauthorizedAccessException)
            {
                // Same.
            }
        }
    }

    /// <summary>
    /// Deletes a file; an NFO under its lock, so a genre rewrite busy with it cannot put it back.
    /// </summary>
    /// <param name="path">The file.</param>
    internal static void DeleteSidecar(string path)
    {
        if (path.EndsWith(".nfo", StringComparison.OrdinalIgnoreCase))
        {
            NfoFileLock.Run(path, () => File.Delete(path), CancellationToken.None);
        }
        else
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// Once a folder holds no STRM file and no subfolder, deletes the files the sync writes at
    /// folder level: the movie NFO named after the folder, <c>tvshow.nfo</c>, and the
    /// <c>poster</c> and <c>fanart</c> images. Only those exact names: a matching extension says
    /// nothing about who wrote a file, so any other file, such as a <c>metadata.nfo</c> or a
    /// subtitle the user added, is left alone and keeps the folder from being removed.
    /// </summary>
    /// <param name="directory">Folder to clean.</param>
    internal static void DeleteLeftoverSidecars(string directory)
    {
        try
        {
            if (Directory.EnumerateDirectories(directory).Any() ||
                Directory.EnumerateFiles(directory, "*.strm").Any())
            {
                return;
            }

            foreach (var file in Directory.GetFiles(directory))
            {
                if (IsFolderSidecarWrittenBySync(Path.GetFileName(file), Path.GetFileName(directory)))
                {
                    DeleteSidecar(file);
                }
            }
        }
        catch (IOException)
        {
            // Whatever is left keeps the folder, which is the safe outcome.
        }
        catch (UnauthorizedAccessException)
        {
            // Same.
        }
    }

    /// <summary>
    /// Finds the orphans that a folder layout change left behind: this run wrote a file with the
    /// same trailing folder and file names (only the category folder above differs) and the same
    /// STRM content. Anything else, including an item whose folder was renamed, is not counted.
    /// A file that cannot be read is never counted.
    /// </summary>
    /// <param name="orphans">Orphaned STRM paths.</param>
    /// <param name="writtenFiles">STRM paths this run wrote or kept.</param>
    /// <param name="itemPathDepth">Trailing path parts that must match.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The orphans that are copies.</returns>
    internal static HashSet<string> FindRelocatedOrphans(
        IEnumerable<string> orphans,
        IEnumerable<string> writtenFiles,
        int itemPathDepth,
        CancellationToken cancellationToken)
    {
        var relocated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var orphanList = orphans.ToList();
        if (orphanList.Count == 0)
        {
            return relocated;
        }

        // Only paths here; files are read only for an orphan that has a same-named candidate.
        var writtenByTail = writtenFiles
            .GroupBy(f => ItemPathTail(f, itemPathDepth), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        foreach (var orphan in orphanList)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!writtenByTail.TryGetValue(ItemPathTail(orphan, itemPathDepth), out var candidates) ||
                ReadStrmUrl(orphan) is not string url)
            {
                continue;
            }

            if (candidates.Any(c => !string.Equals(c, orphan, StringComparison.OrdinalIgnoreCase) &&
                                    string.Equals(ReadStrmUrl(c), url, StringComparison.Ordinal)))
            {
                relocated.Add(orphan);
            }
        }

        return relocated;
    }

    private static string ItemPathTail(string path, int depth)
    {
        var parts = path.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
        return string.Join('/', parts.Skip(Math.Max(0, parts.Length - depth)));
    }

    /// <summary>
    /// Reads the URL from a STRM file, without trailing whitespace. Null when the file cannot be
    /// read or is empty.
    /// </summary>
    /// <param name="path">The STRM file.</param>
    /// <returns>The URL, or null.</returns>
    internal static string? ReadStrmUrl(string path)
    {
        try
        {
            var url = File.ReadAllText(path).TrimEnd();
            return url.Length == 0 ? null : url;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether a file is one the sync writes at folder level: <c>&lt;folder name&gt;.nfo</c> for a
    /// movie, <c>tvshow.nfo</c> for a series, and <c>poster</c> or <c>fanart</c> with an extension
    /// <see cref="GetImageExtension"/> produces.
    /// </summary>
    /// <param name="fileName">File name to check.</param>
    /// <param name="folderName">Name of the folder it is in.</param>
    /// <returns>True when the sync writes a file of that name there.</returns>
    internal static bool IsFolderSidecarWrittenBySync(string fileName, string folderName)
    {
        if (string.Equals(fileName, folderName + ".nfo", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(fileName, "tvshow.nfo", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string stem = Path.GetFileNameWithoutExtension(fileName);
        string extension = Path.GetExtension(fileName);
        return (string.Equals(stem, "poster", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(stem, "fanart", StringComparison.OrdinalIgnoreCase)) &&
               (string.Equals(extension, ".jpg", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(extension, ".png", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(extension, ".webp", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(extension, ".gif", StringComparison.OrdinalIgnoreCase));
    }

    internal static void CleanupEmptyDirectories(string directory, string stopAt, string seriesPath, SyncResult result)
    {
        while (!string.IsNullOrEmpty(directory) &&
               !directory.Equals(stopAt, StringComparison.OrdinalIgnoreCase) &&
               Directory.Exists(directory))
        {
            DeleteLeftoverSidecars(directory);

            if (Directory.GetFileSystemEntries(directory).Length == 0)
            {
                try
                {
                    string? parentDir = Path.GetDirectoryName(directory);
                    string folderName = Path.GetFileName(directory);

                    // Check if this is a season folder (starts with "Season ")
                    if (parentDir != null &&
                        folderName.StartsWith("Season ", StringComparison.OrdinalIgnoreCase))
                    {
                        result.SeasonsDeleted++;
                    }
                    else if (parentDir != null &&
                             (parentDir.Equals(seriesPath, StringComparison.OrdinalIgnoreCase) ||
                              Path.GetDirectoryName(parentDir)?.Equals(seriesPath, StringComparison.OrdinalIgnoreCase) == true))
                    {
                        // Series folder: direct child of seriesPath (Single mode)
                        // or child of a subfolder under seriesPath (Multiple mode)
                        result.SeriesDeleted++;
                    }

                    Directory.Delete(directory);
                    directory = parentDir!;
                }
                catch
                {
                    break;
                }
            }
            else
            {
                break;
            }
        }
    }

    private Task TriggerLibraryScanAsync()
    {
        // Use the library manager to trigger a scan
        // This triggers an async scan of all libraries
        _libraryManager.QueueLibraryScan();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Downloads an image from a URL and saves it to the specified path.
    /// </summary>
    /// <param name="imageUrl">The URL of the image to download.</param>
    /// <param name="destinationPath">The local path to save the image.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True if download was successful, false otherwise.</returns>
    private Task<bool> DownloadImageAsync(string? imageUrl, string destinationPath, CancellationToken cancellationToken)
        => DownloadImageCoreAsync(ImageHttpClient, _artworkBreaker, imageUrl, destinationPath, _logger, cancellationToken);

    /// <summary>
    /// Downloads one artwork file. Skips a file that already exists and a host the breaker has
    /// given up on; writes to a temporary file first, so a failed or cut-off download never
    /// leaves half an image behind; and refuses anything over <see cref="MaxImageBytes"/>.
    /// </summary>
    /// <param name="client">The HTTP client for images.</param>
    /// <param name="breaker">The per-sync host breaker.</param>
    /// <param name="imageUrl">The image URL.</param>
    /// <param name="destinationPath">Where the image goes.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True when the image is on disk afterwards.</returns>
    internal static async Task<bool> DownloadImageCoreAsync(
        HttpClient client,
        ArtworkHostBreaker breaker,
        string? imageUrl,
        string destinationPath,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(imageUrl))
        {
            return false;
        }

        // Skip if file already exists
        if (File.Exists(destinationPath))
        {
            return true;
        }

        if (!Uri.TryCreate(imageUrl, UriKind.Absolute, out var uri))
        {
            return false;
        }

        var host = uri.Authority;
        if (breaker.IsSkipped(host))
        {
            return false;
        }

        string? temporaryPath = null;

        // HttpClient.Timeout stops counting once the headers are in (ResponseHeadersRead), so a
        // server that stalls halfway through the image would hold the sync. One deadline covers
        // the request and every read of the body.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (client.Timeout != Timeout.InfiniteTimeSpan)
        {
            deadline.CancelAfter(client.Timeout);
        }

        var token = deadline.Token;
        try
        {
            using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if ((int)response.StatusCode >= 500)
            {
                NoteFailure(breaker, host, logger);
                return false;
            }

            if (!response.IsSuccessStatusCode)
            {
                // A 404 or other refusal is a complete answer: the host is up.
                breaker.RecordAnswer(host);
                return false;
            }

            // The host only counts as answering once the image has arrived in full; one that
            // sends headers and then stalls must still add up to being skipped.
            var imageBytes = await ReadImageResponseAsync(response, token).ConfigureAwait(false);
            breaker.RecordAnswer(host);
            if (imageBytes is null)
            {
                logger.LogDebug("Skipped image from {Url}: not an image, or larger than {Max} bytes", StreamUrlRedactor.Redact(imageUrl), MaxImageBytes);
                return false;
            }

            var directory = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            temporaryPath = destinationPath + ".part-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
            await File.WriteAllBytesAsync(temporaryPath, imageBytes, cancellationToken).ConfigureAwait(false);
            try
            {
                File.Move(temporaryPath, destinationPath, overwrite: false);
            }
            catch (IOException) when (File.Exists(destinationPath))
            {
                // Another download for the same file finished first. Its copy is complete, so
                // keep it.
            }

            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The sync is being stopped; that says nothing about the host.
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or HttpIOException or OperationCanceledException)
        {
            // Connection refused, DNS failure, the connection dropping halfway through the image
            // (HttpIOException), or the deadline. The caller's own cancellation is
            // handled above, so a cancellation here is the timeout.
            logger.LogDebug(ex, "Failed to download image from {Url}", StreamUrlRedactor.Redact(imageUrl));
            NoteFailure(breaker, host, logger);
            return false;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to download image from {Url}", StreamUrlRedactor.Redact(imageUrl));
            return false;
        }
        finally
        {
            if (temporaryPath != null)
            {
                try
                {
                    File.Delete(temporaryPath);
                }
                catch (IOException)
                {
                    // Best effort; a leftover .part file is replaced by the next attempt's own.
                }
            }
        }
    }

    private static void NoteFailure(ArtworkHostBreaker breaker, string host, ILogger logger)
    {
        if (breaker.RecordFailure(host))
        {
            logger.LogWarning(
                "Artwork host {Host} failed {Count} times in a row; skipping its images for the rest of this sync",
                host,
                ArtworkHostBreaker.FailureThreshold);
        }
    }

    /// <summary>
    /// Reads an artwork response, or returns null when it is not an image or is too large. The
    /// address comes from the provider, so without a limit one answer could fill the server's memory
    /// (five downloads run at once), and an HTML or JSON page would be saved as poster.jpg.
    /// </summary>
    /// <param name="response">The response, read with headers only.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The image bytes, or null.</returns>
    internal static async Task<byte[]?> ReadImageResponseAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        // A missing type or octet-stream is common for image hosts and kept; a named non-image type is not.
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (mediaType is not null
            && !mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(mediaType, "application/octet-stream", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(mediaType, "binary/octet-stream", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (response.Content.Headers.ContentLength > MaxImageBytes)
        {
            return null;
        }

        using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxImageBytes)
            {
                return null;
            }

            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        return buffer.Length == 0 ? null : buffer.ToArray();
    }

    /// <summary>
    /// Gets the file extension from an image URL, defaulting to .jpg.
    /// </summary>
    private static string GetImageExtension(string? imageUrl)
    {
        if (string.IsNullOrEmpty(imageUrl))
        {
            return ".jpg";
        }

        var uri = new Uri(imageUrl, UriKind.RelativeOrAbsolute);
        var path = uri.IsAbsoluteUri ? uri.AbsolutePath : imageUrl;
        var ext = Path.GetExtension(path)?.ToLowerInvariant();

        return ext switch
        {
            ".png" => ".png",
            ".webp" => ".webp",
            ".gif" => ".gif",
            _ => ".jpg"
        };
    }

    [GeneratedRegex(@"\s*\((\d{4})\)\s*$")]
    private static partial Regex YearPattern();

    // A four-digit year not inside a longer number: the first one in "2001-10-26" or "26/10/2001".
    [GeneratedRegex(@"(?<!\d)(?:19|20)\d{2}(?!\d)")]
    private static partial Regex ReleaseDateYearPattern();

    // Matches bare year suffix appended with a dash, e.g. "Alarum - 2025" or "Movie – 2025"
    [GeneratedRegex(@"\s*[-–]\s*(\d{4})\s*$")]
    private static partial Regex DashYearSuffixPattern();

    [GeneratedRegex(@"_+")]
    private static partial Regex MultipleUnderscoresPattern();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex MultipleSpacesPattern();

    // Matches prefix language tags like "┃UK┃" or "| EN |" at start of name
    [GeneratedRegex(@"^[\|\┃]\s*[A-Z]{2,3}\s*[\|\┃]\s*", RegexOptions.IgnoreCase)]
    private static partial Regex PrefixLanguageTagPattern();

    // Matches a dash-style language prefix like "EN - " or "NL - " at start of name (GitHub #185).
    // Case-sensitive and limited to language codes, so a title such as "AI - Artificial
    // Intelligence" or "Up - ..." keeps its first word.
    [GeneratedRegex(@"^(?:EN|NL|DE|FR|ES|IT|PT|TR|AR|PL|RU|UK|US|SE|DK|NO|FI|BE)\s+-\s+")]
    private static partial Regex PrefixLanguageDashPattern();

    // Matches language tags like "| UK |", "┃US┃", "[EN]", "| DE |", "| FR |", etc.
    [GeneratedRegex(@"[\|\┃\[]\s*[A-Z]{2,3}\s*[\|\┃\]]", RegexOptions.IgnoreCase)]
    private static partial Regex LanguageTagPattern();

    // Matches language phrases like "(EN SPOKEN)", "(DE DUBBED)", "(OV)", "(SUB)", "[FR Audio]", "(ES-)", etc.
    [GeneratedRegex(@"[\(\[]\s*(?:EN|UK|DE|FR|ES|IT|NL|PT|RU|PL|JP|KR|CN)\s*(?:SPOKEN|DUBBED|GESPROKEN|GEPSROKEN|SUBS?|SUBBED|OV|OmU|AUDIO)?-?\s*[\)\]]", RegexOptions.IgnoreCase)]
    private static partial Regex LanguagePhrasePattern();

    // Matches bracketed content containing Asian characters (CJK: Chinese, Japanese, Korean)
    [GeneratedRegex(@"\s*[\[\(][^\]\)]*[\u3000-\u9FFF\uAC00-\uD7AF\u3040-\u309F\u30A0-\u30FF]+[^\]\)]*[\]\)]")]
    private static partial Regex AsianBracketedTextPattern();

    // Matches codec tags like "HEVC", "x264", "x265", "H.264", "H264", "AVC", "10bit", etc.
    [GeneratedRegex(@"\b(?:HEVC|[xh]\.?26[45]|AVC|MPEG-?[24]|VP9|AV1|10-?bit|8-?bit)\b", RegexOptions.IgnoreCase)]
    private static partial Regex CodecTagPattern();

    // Matches quality tags like "4K", "UHD", "1080p", "720p", "480p", "HDR", "HDR10", "SDR", "2160p", etc.
    [GeneratedRegex(@"\b(?:4K|UHD|2160p|1080[pi]|720p|480p|576p|HDR10\+?|HDR|SDR|FHD|HD|SD)\b", RegexOptions.IgnoreCase)]
    private static partial Regex QualityTagPattern();

    // A 3D or side-by-side tag at the start of a title: "3D Spider-Man", "SBS - Avatar" (GitHub #186).
    [GeneratedRegex(@"^[\s_]*(?<tag>3D|H-?SBS|Half[- _]SBS|SBS)(?![A-Za-z0-9])[\s_]*[-:|]?[\s_]*", RegexOptions.IgnoreCase)]
    private static partial Regex StereoPrefixPattern();

    // A side-by-side tag anywhere, or 3D in brackets: "Avatar HSBS", "Avatar [3D]". A bare 3D at the
    // end is left alone, because it is usually part of the title ("Jackass 3D").
    // Underscores count as separators too ("Avatar_HSBS"), but a tag inside a word does not.
    [GeneratedRegex(@"(?<![A-Za-z0-9])(?<tag>H-?SBS|Half[- _]SBS|SBS)(?![A-Za-z0-9])|[\[\(]\s*(?<tag>3D)\s*[\]\)]", RegexOptions.IgnoreCase)]
    private static partial Regex StereoTagPattern();

    // Matches source tags like "BluRay", "BRRip", "WEBRip", "WEB-DL", "HDTV", "DVDRip", "REMUX", etc.
    [GeneratedRegex(@"\b(?:Blu-?Ray|BRRip|BDRip|WEB-?(?:Rip|DL)?|HDTV|DVDRip|DVD|REMUX|CAM|TS|HC|PROPER|REPACK)\b", RegexOptions.IgnoreCase)]
    private static partial Regex SourceTagPattern();

    // Matches generic numbered version tags like "V1", "V2", "V3", used to mark duplicate/alternate
    // streams. Anchored to the end of the name (optionally inside a closing bracket) so that real
    // titles beginning with a V-plus-digit token - "V2", "V1: Hitler's Vengeance Weapon" - survive.
    // Only the token itself is consumed, exactly like the codec/quality/source patterns, so the
    // surrounding " - []" is cleaned up by EmptyBracketsPattern and a "[V1]" variant ends up with
    // the same folder name as the "[4K]" variant of the same title.
    [GeneratedRegex(@"\bV[0-9]+\b(?=\s*[\]\)]?\s*$)", RegexOptions.IgnoreCase)]
    private static partial Regex VersionTagPattern();

    // Fixes malformed quotes like "'\'" "\''" "'\''" "Bob'\''s" to just "'"
    [GeneratedRegex(@"'\\''|'\\'|\\''|''+")]
    private static partial Regex MalformedQuotePattern();

    // Matches empty brackets left after tag stripping, e.g., "[]" or "()"
    [GeneratedRegex(@"\[\s*\]|\(\s*\)")]
    private static partial Regex EmptyBracketsPattern();

    /// <summary>
    /// Clears what the incremental filter and the series smart skip compare, so the next run that
    /// lists the item rewrites its files. Used on entries carried over after a login change.
    /// </summary>
    /// <param name="condition">Whether to clear them.</param>
    /// <param name="entry">The carried entry; changed in place.</param>
    /// <returns>The entry.</returns>
    private static MovieSnapshot MarkRewriteIf(bool condition, MovieSnapshot entry)
    {
        if (condition)
        {
            entry.Checksum = string.Empty;
        }

        return entry;
    }

    /// <inheritdoc cref="MarkRewriteIf(bool, MovieSnapshot)"/>
    private static SeriesSnapshot MarkRewriteIf(bool condition, SeriesSnapshot entry)
    {
        if (condition)
        {
            entry.Checksum = string.Empty;
            entry.EpisodeCount = 0;
        }

        return entry;
    }

    /// <summary>
    /// Whether the provider login differs from the one the snapshot was written with. A snapshot
    /// from before the login was recorded says nothing, so it counts as unchanged rather than
    /// sending every existing library through a full re-read on upgrade.
    /// </summary>
    /// <param name="provider">The provider configuration.</param>
    /// <param name="snapshot">The previous snapshot, if any.</param>
    /// <returns>True when a recorded login differs from the configured one.</returns>
    internal static bool LoginChanged(ProviderConfig provider, ContentSnapshot? snapshot)
        => snapshot?.LoginFingerprint is { Length: > 0 } recorded
            && !string.Equals(recorded, SnapshotService.CalculateLoginFingerprint(provider), StringComparison.Ordinal);

    /// <summary>
    /// Whether this provider's series STRMs may still carry the episode ids that versions before
    /// 2.0.12.0 wrote in Dispatcharr Mode (GitHub #153). Without a snapshot nothing is skipped
    /// anyway, so there is nothing to undo.
    /// </summary>
    /// <param name="provider">The provider.</param>
    /// <param name="snapshot">The snapshot the last run saved, if any.</param>
    /// <returns>True when the next series pass must not skip anything.</returns>
    internal static bool SeriesIdsNeedRepair(ProviderConfig provider, ContentSnapshot? snapshot)
        => snapshot != null
            && !snapshot.SeriesIdsFromXtreamApi
            && provider.EnableDispatcharrMode
            && !string.IsNullOrEmpty(provider.DispatcharrApiUser);

    /// <summary>
    /// The <see cref="ContentSnapshot.SeriesIdsFromXtreamApi"/> value for the snapshot a run
    /// saves. Only a run that synced series has rewritten them; otherwise what the previous
    /// snapshot recorded still holds.
    /// </summary>
    /// <param name="syncedSeries">Whether this run synced series.</param>
    /// <param name="previous">The snapshot the previous run saved, if any.</param>
    /// <returns>The value to store.</returns>
    internal static bool SeriesIdsFromXtreamApiAfterRun(bool syncedSeries, ContentSnapshot? previous)
        => syncedSeries || (previous?.SeriesIdsFromXtreamApi ?? false);

    /// <summary>
    /// Decides <see cref="ContentSnapshot.MovieLanguageLabelsWritten"/> for the snapshot a run saves.
    /// True while labels apply. After they stop applying it stays true until a run has rewritten
    /// every movie file: a full run that synced movies, listed every selected category without a
    /// fetch failure, and failed no movie. A run that skipped some files (movie sync off,
    /// incremental, a category that failed to fetch, a failed movie, an unread category) leaves
    /// them with their labels, and the run that later rewrites them still has to remove the
    /// labelled names.
    /// </summary>
    /// <param name="labelsApplyNow">Whether labels apply in this run's settings.</param>
    /// <param name="previous">The snapshot the previous run saved, if any.</param>
    /// <param name="everyMovieRewritten">Whether this run wrote every movie file.</param>
    /// <returns>The value to store.</returns>
    internal static bool MovieLanguageLabelsWrittenAfterRun(bool labelsApplyNow, ContentSnapshot? previous, bool everyMovieRewritten)
        => labelsApplyNow || (previous?.MovieLanguageLabelsWritten == true && !everyMovieRewritten);

    private async Task SaveSnapshotAsync(
        ProviderConfig provider,
        string providerKey,
        ConcurrentBag<StreamInfo> allMovies,
        ConcurrentBag<Series> allSeries,
        ConcurrentDictionary<int, SeriesStreamInfo> seriesInfoDict,
        ConcurrentDictionary<int, ItemIdentity> movieIdentities,
        ConcurrentDictionary<int, ItemIdentity> seriesIdentities,
        ContentSnapshot? carryForwardFrom,
        UnreadCategories unread,
        IReadOnlyList<FailedItem> failedItems,
        bool wasIncremental,
        CancellationToken cancellationToken)
    {
        try
        {
            // Exclude failed items from snapshot so they are retried on next sync
            var failedMovieIds = new HashSet<int>(
                failedItems.Where(f => f.ItemType == "Movie").Select(f => f.ItemId));
            var failedSeriesIds = new HashSet<int>(
                failedItems.Where(f => f.ItemType == "Series").Select(f => f.ItemId));

            var snapshot = new ContentSnapshot
            {
                ProviderUrl = provider.BaseUrl,
                ConfigFingerprint = SnapshotService.CalculateConfigFingerprint(provider, Plugin.Instance.Configuration.EnableMetadataLookup),
                LoginFingerprint = SnapshotService.CalculateLoginFingerprint(provider),
                SeriesIdsFromXtreamApi = SeriesIdsFromXtreamApiAfterRun(provider.SyncSeries, carryForwardFrom),
                MovieLanguageLabelsWritten = MovieLanguageLabelsWrittenAfterRun(
                    VersionLanguageLabeler.LabelsApply(
                        provider.GroupMoviesByTmdbId,
                        VersionLanguageLabeler.ParseRules(provider.VersionLanguageRules),
                        provider.VersionLanguageDefault),
                    carryForwardFrom,
                    everyMovieRewritten: provider.SyncMovies && !wasIncremental && unread.MovieListingComplete && failedMovieIds.Count == 0 && unread.KeptMovies.IsEmpty),
            };

            // Entries carried over below were not written this run. After a login change their
            // files still hold the old login, while the snapshot now records the new one, so no
            // later run would see a reason to rewrite them. They go in without a checksum (and a
            // series without an episode count), which makes the next run that lists them treat
            // them as changed and rewrite their files (CodeRabbit on #190).
            bool carriedFilesHoldOldLogin = LoginChanged(provider, carryForwardFrom);

            // The same for the config fingerprint: it covers the folder, category and language
            // settings, each of which names files. Changed while a sync was off, the carried files
            // keep names the new settings would not produce, and this snapshot already records the
            // new fingerprint, so the run that turns the sync back on would stay incremental and
            // skip them as unchanged (CodeRabbit).
            bool carriedFilesHoldOldConfig = carryForwardFrom?.ConfigFingerprint is { Length: > 0 } recordedConfig
                && !string.Equals(recordedConfig, snapshot.ConfigFingerprint, StringComparison.Ordinal);
            bool carriedFilesNeedRewrite = carriedFilesHoldOldLogin || carriedFilesHoldOldConfig;

            // Movies were not synced this run, so allMovies is empty and rebuilding from it would
            // drop every identity the previous run recorded, taking the grouping map with it.
            if (!provider.SyncMovies && carryForwardFrom != null)
            {
                foreach (var carried in carryForwardFrom.Movies)
                {
                    snapshot.Movies[carried.Key] = MarkRewriteIf(carriedFilesNeedRewrite, carried.Value);
                }

                snapshot.UnreadMovieCategoriesSince = new Dictionary<int, DateTime>(carryForwardFrom.UnreadMovieCategoriesSince);
            }

            if (!provider.SyncSeries && carryForwardFrom != null)
            {
                foreach (var carried in carryForwardFrom.Series)
                {
                    snapshot.Series[carried.Key] = MarkRewriteIf(carriedFilesNeedRewrite, carried.Value);
                }

                snapshot.UnreadSeriesCategoriesSince = new Dictionary<int, DateTime>(carryForwardFrom.UnreadSeriesCategoriesSince);
            }

            // Build movie snapshots
            var processedMovieIds = new HashSet<int>();
            foreach (var movie in allMovies)
            {
                if (processedMovieIds.Add(movie.StreamId) && !failedMovieIds.Contains(movie.StreamId))
                {
                    var movieIdentity = EffectiveMovieIdentity(movieIdentities, carryForwardFrom, movie.StreamId);
                    snapshot.Movies[movie.StreamId] = new MovieSnapshot
                    {
                        StreamId = movie.StreamId,
                        Name = movie.Name,
                        StreamIcon = movie.StreamIcon,
                        ContainerExtension = movie.ContainerExtension,
                        CategoryId = movie.CategoryId ?? 0,
                        Added = movie.Added,
                        Checksum = SnapshotService.CalculateChecksum(movie),

                        // An incremental run never reaches the loop for an unchanged movie, so it
                        // has no identity to record. Writing empty here would erase what an earlier
                        // run worked out, and one scheduled sync would silently make regrouping
                        // impossible (GitHub #88). Carry the previous record forward instead. A
                        // stream the loop DID handle wins outright, including when it resolved to
                        // no id at all, because that is a fresh answer rather than a missing one.
                        FolderName = movieIdentity.FolderName,
                        TmdbId = movieIdentity.TmdbId,
                        TmdbIdSource = movieIdentity.Source,
                        GroupOwnerStreamId = movieIdentity.GroupOwnerStreamId
                    };
                }
            }

            // Build series snapshots
            var processedSeriesIds = new HashSet<int>();
            foreach (var series in allSeries)
            {
                if (processedSeriesIds.Add(series.SeriesId) && !failedSeriesIds.Contains(series.SeriesId))
                {
                    var episodeCount = EffectiveEpisodeCount(seriesInfoDict, carryForwardFrom, series, provider);
                    var episodeNumbers = EffectiveEpisodeNumbers(seriesInfoDict, carryForwardFrom, series);
                    var seriesIdentity = EffectiveSeriesIdentity(seriesIdentities, carryForwardFrom, series.SeriesId);
                    snapshot.Series[series.SeriesId] = new SeriesSnapshot
                    {
                        SeriesId = series.SeriesId,
                        Name = series.Name,
                        Cover = series.Cover,
                        CategoryId = series.CategoryId ?? 0,
                        EpisodeCount = episodeCount,
                        EpisodeNumbers = episodeNumbers,
                        LastModified = series.LastModified.GetValueOrDefault(),
                        Checksum = SnapshotService.CalculateChecksum(series, episodeCount),

                        // Same carry-forward as movies: a skipped series has no identity this run.
                        FolderName = seriesIdentity.FolderName,
                        TmdbId = seriesIdentity.TmdbId,
                        TvdbId = seriesIdentity.TvdbId,
                        IdSource = seriesIdentity.Source
                    };
                }
            }

            // Items kept because their category was unread were not listed this run, so the loops
            // above did not see them. Their previous entries go in unchanged: they are what tells
            // the next run that the category had items (GitHub #171).
            foreach (var (streamId, kept) in unread.KeptMovies)
            {
                snapshot.Movies.TryAdd(streamId, MarkRewriteIf(carriedFilesNeedRewrite, kept));
            }

            foreach (var (seriesId, kept) in unread.KeptSeries)
            {
                snapshot.Series.TryAdd(seriesId, MarkRewriteIf(carriedFilesNeedRewrite, kept));
            }

            if (provider.SyncMovies)
            {
                snapshot.UnreadMovieCategoriesSince = new Dictionary<int, DateTime>(unread.MovieCategoriesSince);
            }

            if (provider.SyncSeries)
            {
                snapshot.UnreadSeriesCategoriesSince = new Dictionary<int, DateTime>(unread.SeriesCategoriesSince);
            }

            snapshot.Metadata = new SnapshotMetadata
            {
                TotalMovies = snapshot.Movies.Count,
                TotalSeries = snapshot.Series.Count,
                IsComplete = true
            };

            await _snapshotService.SaveSnapshotAsync(snapshot, providerKey: providerKey, cancellationToken: cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("Snapshot saved ({Movies} movies, {Series} series)", snapshot.Movies.Count, snapshot.Series.Count);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to save snapshot - next sync will be full");
        }
    }

    /// <summary>
    /// Builds the image client. Short timeouts: a host that does not answer used to hold each
    /// image for 30 seconds, and the API calls keep their own, longer timeout.
    /// </summary>
    /// <returns>The client.</returns>
    internal static HttpClient CreateImageHttpClient()
    {
        var handler = new SocketsHttpHandler { ConnectTimeout = ArtworkConnectTimeout };
        var client = new HttpClient(handler) { Timeout = ArtworkTotalTimeout };
        client.DefaultRequestHeaders.Add("User-Agent", "Jellyfin-Xtream-Library/1.0");
        return client;
    }
}

/// <summary>
/// Real-time progress of a sync operation.
/// </summary>
public class SyncProgress
{
    private int _itemsProcessed;
    private int _totalItems;
    private int _moviesCreated;
    private int _moviesUpdated;
    private int _episodesCreated;
    private int _episodesUpdated;
    private int _channelsCreated;
    private int _channelsUpdated;
    private int _totalCategories;
    private int _categoriesProcessed;
    private volatile bool _isRunning;
    private volatile string _phase = string.Empty;
    private volatile string _moviePhase = string.Empty;
    private volatile string _seriesPhase = string.Empty;
    private volatile string _liveTvPhase = string.Empty;
    private volatile string _currentItem = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether a sync is currently in progress.
    /// </summary>
    public bool IsRunning
    {
        get => _isRunning;
        set => _isRunning = value;
    }

    /// <summary>
    /// Gets or sets the current phase of the sync (used for sequential phases like cleanup/retry).
    /// </summary>
    public string Phase
    {
        get => _phase;
        set => _phase = value;
    }

    /// <summary>
    /// Gets or sets the current movie sync phase (used during concurrent sync).
    /// </summary>
    public string MoviePhase
    {
        get => _moviePhase;
        set => _moviePhase = value;
    }

    /// <summary>
    /// Gets or sets the current series sync phase (used during concurrent sync).
    /// </summary>
    public string SeriesPhase
    {
        get => _seriesPhase;
        set => _seriesPhase = value;
    }

    /// <summary>
    /// Gets or sets the current Live TV refresh phase (shown after VOD/Series finish).
    /// </summary>
    public string LiveTvPhase
    {
        get => _liveTvPhase;
        set => _liveTvPhase = value;
    }

    /// <summary>
    /// Gets or sets the current item being processed.
    /// </summary>
    public string CurrentItem
    {
        get => _currentItem;
        set => _currentItem = value;
    }

    /// <summary>
    /// Gets or sets the total number of categories to process.
    /// </summary>
    public int TotalCategories
    {
        get => Volatile.Read(ref _totalCategories);
        set => Volatile.Write(ref _totalCategories, value);
    }

    /// <summary>
    /// Gets or sets the number of categories processed.
    /// </summary>
    public int CategoriesProcessed
    {
        get => Volatile.Read(ref _categoriesProcessed);
        set => Volatile.Write(ref _categoriesProcessed, value);
    }

    /// <summary>
    /// Gets or sets the total items in the current category.
    /// </summary>
    public int TotalItems
    {
        get => Volatile.Read(ref _totalItems);
        set => Volatile.Write(ref _totalItems, value);
    }

    /// <summary>
    /// Gets or sets the items processed in the current category.
    /// </summary>
    public int ItemsProcessed
    {
        get => Volatile.Read(ref _itemsProcessed);
        set => Volatile.Write(ref _itemsProcessed, value);
    }

    /// <summary>
    /// Gets or sets the number of movies created so far.
    /// </summary>
    public int MoviesCreated
    {
        get => Volatile.Read(ref _moviesCreated);
        set => Volatile.Write(ref _moviesCreated, value);
    }

    /// <summary>
    /// Gets or sets the number of movies updated (STRM content changed) so far.
    /// </summary>
    public int MoviesUpdated
    {
        get => Volatile.Read(ref _moviesUpdated);
        set => Volatile.Write(ref _moviesUpdated, value);
    }

    /// <summary>
    /// Gets or sets the number of episodes created so far.
    /// </summary>
    public int EpisodesCreated
    {
        get => Volatile.Read(ref _episodesCreated);
        set => Volatile.Write(ref _episodesCreated, value);
    }

    /// <summary>
    /// Gets or sets the number of episodes updated (STRM content changed) so far.
    /// </summary>
    public int EpisodesUpdated
    {
        get => Volatile.Read(ref _episodesUpdated);
        set => Volatile.Write(ref _episodesUpdated, value);
    }

    /// <summary>
    /// Gets or sets the number of Live TV channels added since the previous snapshot.
    /// </summary>
    public int ChannelsCreated
    {
        get => Volatile.Read(ref _channelsCreated);
        set => Volatile.Write(ref _channelsCreated, value);
    }

    /// <summary>
    /// Gets or sets the number of Live TV channels updated since the previous snapshot.
    /// </summary>
    public int ChannelsUpdated
    {
        get => Volatile.Read(ref _channelsUpdated);
        set => Volatile.Write(ref _channelsUpdated, value);
    }

    /// <summary>
    /// Gets or sets the start time.
    /// </summary>
    public DateTime? StartTime { get; set; }

    /// <summary>
    /// Atomically increments the ItemsProcessed counter.
    /// </summary>
    public void IncrementItemsProcessed()
    {
        Interlocked.Increment(ref _itemsProcessed);
    }

    /// <summary>
    /// Atomically adds to the TotalItems counter.
    /// </summary>
    /// <param name="count">The number of items to add.</param>
    public void AddTotalItems(int count)
    {
        Interlocked.Add(ref _totalItems, count);
    }

    /// <summary>
    /// Atomically adds to the TotalCategories counter.
    /// </summary>
    /// <param name="count">The number of categories to add.</param>
    public void AddTotalCategories(int count)
    {
        Interlocked.Add(ref _totalCategories, count);
    }

    /// <summary>
    /// Atomically increments the CategoriesProcessed counter.
    /// </summary>
    public void IncrementCategoriesProcessed()
    {
        Interlocked.Increment(ref _categoriesProcessed);
    }
}

/// <summary>
/// Result of a sync operation.
/// </summary>
public class SyncResult
{
    private readonly List<FailedItem> _failedItems = new();
    private readonly object _failedItemsLock = new();
    private int _errors;

    /// <summary>
    /// Gets or sets the start time of the sync.
    /// </summary>
    public DateTime StartTime { get; set; }

    /// <summary>
    /// Gets or sets the end time of the sync.
    /// </summary>
    public DateTime EndTime { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the sync was successful.
    /// </summary>
    public bool Success { get; set; }

    /// <summary>
    /// Gets or sets the error message if sync failed.
    /// </summary>
    public string? Error { get; set; }

    /// <summary>
    /// Gets or sets the number of movies created.
    /// </summary>
    public int MoviesCreated { get; set; }

    /// <summary>
    /// Gets or sets the number of movies skipped (already existed).
    /// </summary>
    public int MoviesSkipped { get; set; }

    /// <summary>
    /// Gets or sets the number of movies updated (STRM content changed).
    /// </summary>
    public int MoviesUpdated { get; set; }

    /// <summary>
    /// Gets or sets the number of movies deleted (orphans).
    /// </summary>
    public int MoviesDeleted { get; set; }

    /// <summary>
    /// Gets or sets the number of movie STRM files that were not written because another
    /// provider stream in the same run had already claimed the identical path. Two streams
    /// collapse to one path when they share a title and a recognised quality tag, since the
    /// file name is built from those two alone. Non-zero means the provider is offering
    /// duplicate streams the plugin cannot tell apart by name.
    /// </summary>
    public int MovieNameCollisions { get; set; }

    /// <summary>
    /// Gets or sets the number of movie STRM files not written because another stream of the same
    /// film holds their version label, with <see cref="ProviderConfig.OneStreamPerVersionLabel"/> on.
    /// One per stream, or one per category folder in Multiple folder mode.
    /// </summary>
    public int MovieVersionsDropped { get; set; }

    /// <summary>
    /// Gets or sets the number of movies left out of this run because the provider did not
    /// return their info while the title search matched a TMDB group another stream's provider
    /// had confirmed. Writing them would split the group permanently, so the next sync retries
    /// them instead (GitHub #88).
    /// </summary>
    public int MoviesDeferredForGrouping { get; set; }

    /// <summary>
    /// Gets the total number of movies (created + skipped + updated).
    /// </summary>
    public int TotalMovies => MoviesCreated + MoviesSkipped + MoviesUpdated;

    /// <summary>
    /// Gets or sets the number of series created.
    /// </summary>
    public int SeriesCreated { get; set; }

    /// <summary>
    /// Gets or sets the number of series skipped (already existed).
    /// </summary>
    public int SeriesSkipped { get; set; }

    /// <summary>
    /// Gets or sets the number of series deleted (orphans).
    /// </summary>
    public int SeriesDeleted { get; set; }

    /// <summary>
    /// Gets the total number of series (created + skipped).
    /// </summary>
    public int TotalSeries => SeriesCreated + SeriesSkipped;

    /// <summary>
    /// Gets or sets the number of seasons created.
    /// </summary>
    public int SeasonsCreated { get; set; }

    /// <summary>
    /// Gets or sets the number of seasons skipped (already existed).
    /// </summary>
    public int SeasonsSkipped { get; set; }

    /// <summary>
    /// Gets or sets the number of seasons deleted (orphans).
    /// </summary>
    public int SeasonsDeleted { get; set; }

    /// <summary>
    /// Gets the total number of seasons (created + skipped).
    /// </summary>
    public int TotalSeasons => SeasonsCreated + SeasonsSkipped;

    /// <summary>
    /// Gets or sets the number of episodes created.
    /// </summary>
    public int EpisodesCreated { get; set; }

    /// <summary>
    /// Gets or sets the number of episodes skipped (already existed).
    /// </summary>
    public int EpisodesSkipped { get; set; }

    /// <summary>
    /// Gets or sets the number of episodes updated (STRM content changed).
    /// </summary>
    public int EpisodesUpdated { get; set; }

    /// <summary>
    /// Gets or sets the number of episodes deleted (orphans).
    /// </summary>
    public int EpisodesDeleted { get; set; }

    /// <summary>
    /// Gets or sets the number of episode STRM files that were not written because another
    /// episode in the same run had already claimed the identical path. See
    /// <see cref="MovieNameCollisions"/>; episode names are built from the series name plus
    /// the season and episode numbers, so two episodes sharing those collide the same way.
    /// </summary>
    public int EpisodeNameCollisions { get; set; }

    /// <summary>
    /// Gets the total number of episodes (created + skipped + updated).
    /// </summary>
    public int TotalEpisodes => EpisodesCreated + EpisodesSkipped + EpisodesUpdated;

    /// <summary>
    /// Gets or sets the number of Live TV channels added since the previous sync.
    /// </summary>
    public int ChannelsCreated { get; set; }

    /// <summary>
    /// Gets or sets the number of Live TV channels whose tracked metadata changed since the previous sync.
    /// </summary>
    public int ChannelsUpdated { get; set; }

    /// <summary>
    /// Gets or sets the number of Live TV channels that disappeared since the previous sync.
    /// </summary>
    public int ChannelsDeleted { get; set; }

    /// <summary>
    /// Gets or sets the number of Live TV channels present in both snapshots with no tracked changes.
    /// </summary>
    public int ChannelsSkipped { get; set; }

    /// <summary>
    /// Gets the total number of Live TV channels currently exposed to Jellyfin.
    /// </summary>
    public int TotalChannels => ChannelsCreated + ChannelsUpdated + ChannelsSkipped;

    /// <summary>
    /// Gets or sets the number of files deleted (orphans) - legacy, use specific counts.
    /// </summary>
    public int FilesDeleted { get; set; }

    /// <summary>
    /// Gets or sets the number of orphaned movie STRM files that were found but deliberately left
    /// on disk because deleting them would have exceeded the provider's orphan safety threshold.
    /// Non-zero means the library still holds that many files the sync believes are dead, and it
    /// will keep holding them until the threshold is raised or the provider recovers.
    /// </summary>
    public int MovieOrphansSkipped { get; set; }

    /// <summary>
    /// Gets or sets the number of STRM files removed past the orphan safety threshold because a
    /// folder layout change had left them behind: the same item was written under the new layout
    /// in the same run. Recorded so a run that deleted many files while the threshold blocked the
    /// rest can be told apart from one that went around the threshold for no reason.
    /// </summary>
    public int OrphansRelocated { get; set; }

    /// <summary>
    /// Gets or sets the number of movies kept on disk although this run did not list them, because
    /// their category failed to load or came back empty while it had items before (GitHub #171).
    /// </summary>
    public int MoviesKeptForUnreadCategories { get; set; }

    /// <summary>
    /// Gets or sets the number of series kept for the same reason as
    /// <see cref="MoviesKeptForUnreadCategories"/>.
    /// </summary>
    public int SeriesKeptForUnreadCategories { get; set; }

    /// <summary>
    /// Gets or sets the number of existing movie STRM files that <see cref="MovieOrphansSkipped"/>
    /// was measured against - the denominator of the ratio that tripped the safety threshold.
    /// The denominator is carried instead of the ratio so the figure stays meaningful after
    /// several providers are merged into one result.
    /// </summary>
    public int MovieOrphansExamined { get; set; }

    /// <summary>
    /// Gets or sets the number of orphaned episode STRM files that were found but deliberately
    /// left on disk. See <see cref="MovieOrphansSkipped"/>; movies and episodes are gated
    /// separately, so one can be cleaned while the other is blocked.
    /// </summary>
    public int EpisodeOrphansSkipped { get; set; }

    /// <summary>
    /// Gets or sets the number of existing episode STRM files that
    /// <see cref="EpisodeOrphansSkipped"/> was measured against.
    /// </summary>
    public int EpisodeOrphansExamined { get; set; }

    /// <summary>
    /// Gets or sets the orphan safety threshold, as a fraction of the library, that blocked the
    /// cleanup. Zero when nothing was blocked. When several providers blocked at different
    /// thresholds this holds the lowest of them, so the limit shown to the user is the most
    /// conservative one in play.
    /// </summary>
    public double OrphanSafetyThresholdApplied { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether any orphan cleanup was blocked because a content
    /// type's category selection resolved to nothing, rather than because the deletion ratio
    /// exceeded the safety threshold (GitHub #78).
    /// <para>
    /// The two have opposite remedies, which is the whole reason this is a separate flag: raising
    /// the safety threshold is the fix for a threshold block, and is exactly the wrong advice for
    /// this one, because it would let the next sync delete the library the guard just saved.
    /// </para>
    /// </summary>
    public bool OrphanCleanupBlockedByEmptySelection { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether any orphan cleanup was blocked by the safety
    /// threshold. Tracked separately from <see cref="OrphanSafetyThresholdApplied"/> because 0% is
    /// a legitimate threshold, so the value alone cannot say whether one was ever applied, and a
    /// provider blocked only by an empty selection must not drag the merged minimum down to zero.
    /// A single provider can be blocked for both reasons at once, one per content type.
    /// </summary>
    public bool OrphanCleanupBlockedByThreshold { get; set; }

    /// <summary>
    /// Gets the total number of orphaned STRM files that were found but not deleted.
    /// </summary>
    public int OrphansSkipped => MovieOrphansSkipped + EpisodeOrphansSkipped;

    /// <summary>
    /// Gets a value indicating whether orphan cleanup was blocked, by either the safety threshold
    /// or a category selection that resolves to nothing. The sync itself did not fail, so
    /// <see cref="Success"/> stays true; this is the separate signal that the run deliberately did
    /// not finish part of its job. See <see cref="OrphanCleanupBlockedByEmptySelection"/> for which
    /// reason applied.
    /// </summary>
    public bool OrphanCleanupSkipped => OrphansSkipped > 0;

    /// <summary>
    /// Gets or sets the number of errors encountered. Thread-safe for concurrent movie+series sync.
    /// </summary>
    public int Errors
    {
        get => Volatile.Read(ref _errors);
        set => Volatile.Write(ref _errors, value);
    }

    /// <summary>
    /// Gets the list of failed items. Not persisted to disk.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<FailedItem> FailedItems
    {
        get
        {
            lock (_failedItemsLock)
            {
                return _failedItems.ToList();
            }
        }
    }

    /// <summary>
    /// Gets the duration of the sync operation.
    /// </summary>
    [JsonIgnore]
    public TimeSpan Duration => EndTime - StartTime;

    /// <summary>
    /// Gets or sets the number of movies that could not be matched to TMDb.
    /// </summary>
    public int MoviesUnmatched { get; set; }

    /// <summary>
    /// Gets or sets the number of series that could not be matched to TVDb.
    /// </summary>
    public int SeriesUnmatched { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether this sync was incremental (vs full).
    /// </summary>
    public bool WasIncrementalSync { get; set; }

    /// <summary>
    /// Atomically adds to the Errors counter. Thread-safe for concurrent movie+series sync.
    /// </summary>
    /// <param name="count">The number of errors to add.</param>
    internal void AddErrors(int count) => Interlocked.Add(ref _errors, count);

    /// <summary>
    /// Adds a failed item to the list. Thread-safe.
    /// </summary>
    /// <param name="item">The failed item to add.</param>
    internal void AddFailedItem(FailedItem item)
    {
        lock (_failedItemsLock)
        {
            _failedItems.Add(item);
        }
    }

    /// <summary>
    /// Adds multiple failed items to the list. Thread-safe.
    /// </summary>
    /// <param name="items">The failed items to add.</param>
    internal void AddFailedItems(IEnumerable<FailedItem> items)
    {
        lock (_failedItemsLock)
        {
            _failedItems.AddRange(items);
        }
    }

    /// <summary>
    /// Clears and replaces all failed items.
    /// </summary>
    /// <param name="items">The new list of failed items.</param>
    internal void SetFailedItems(IEnumerable<FailedItem> items)
    {
        lock (_failedItemsLock)
        {
            _failedItems.Clear();
            _failedItems.AddRange(items);
        }
    }
}

/// <summary>
/// Represents an item that failed during sync.
/// </summary>
public class FailedItem
{
    /// <summary>
    /// Gets or sets the type of item (Movie, Series, Episode).
    /// </summary>
    public string ItemType { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the item ID from the provider.
    /// </summary>
    public int ItemId { get; set; }

    /// <summary>
    /// Gets or sets the item name.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the series ID (for episodes).
    /// </summary>
    public int? SeriesId { get; set; }

    /// <summary>
    /// Gets or sets the season number (for episodes).
    /// </summary>
    public int? SeasonNumber { get; set; }

    /// <summary>
    /// Gets or sets the episode number (for episodes).
    /// </summary>
    public int? EpisodeNumber { get; set; }

    /// <summary>
    /// Gets or sets the error message.
    /// </summary>
    public string ErrorMessage { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the time of failure.
    /// </summary>
    public DateTime FailedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Gets or sets the index into PluginConfiguration.Providers for the provider that owns this item.
    /// Defaults to 0 for backward compatibility with persisted history.
    /// </summary>
    public int ProviderIndex { get; set; }
}
