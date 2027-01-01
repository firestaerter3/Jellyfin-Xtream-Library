// CS0618: Legacy PluginConfiguration fields still used here; Phase 5 migrates to Providers[providerIndex].
#pragma warning disable CS0618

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

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Mime;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Xtream.Library.Client;
using Jellyfin.Xtream.Library.Service;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Xtream.Library.Api;

/// <summary>
/// API controller for Xtream Library sync operations.
/// </summary>
[ApiController]
[Authorize(Policy = "RequiresElevation")]
[Route("XtreamLibrary")]
[Produces(MediaTypeNames.Application.Json)]
public class SyncController : ControllerBase
{
    private static readonly Regex YearInParensRegex = new(@"\(\d{4}\)", RegexOptions.Compiled);
    private static readonly SemaphoreSlim GenreRewriteLock = new(1, 1);
    private readonly StrmSyncService _syncService;
    private readonly IXtreamClient _client;
    private readonly IDispatcharrClient _dispatcharrClient;
    private readonly IMetadataLookupService _metadataLookup;
    private readonly SnapshotService _snapshotService;
    private readonly IServerApplicationPaths _appPaths;
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<SyncController> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="SyncController"/> class.
    /// </summary>
    /// <param name="syncService">The STRM sync service.</param>
    /// <param name="client">The Xtream API client.</param>
    /// <param name="dispatcharrClient">The Dispatcharr REST API client.</param>
    /// <param name="metadataLookup">The metadata lookup service.</param>
    /// <param name="snapshotService">The snapshot service.</param>
    /// <param name="appPaths">The server application paths.</param>
    /// <param name="libraryManager">Jellyfin's library manager.</param>
    /// <param name="logger">The logger instance.</param>
    public SyncController(
        StrmSyncService syncService,
        IXtreamClient client,
        IDispatcharrClient dispatcharrClient,
        IMetadataLookupService metadataLookup,
        SnapshotService snapshotService,
        IServerApplicationPaths appPaths,
        ILibraryManager libraryManager,
        ILogger<SyncController> logger)
    {
        _syncService = syncService;
        _client = client;
        _dispatcharrClient = dispatcharrClient;
        _metadataLookup = metadataLookup;
        _snapshotService = snapshotService;
        _appPaths = appPaths;
        _libraryManager = libraryManager;
        _logger = logger;
    }

    /// <summary>
    /// Safely gets the plugin configuration, returning null if the plugin is not initialized.
    /// </summary>
    /// <returns>The plugin configuration, or null if not available.</returns>
    private PluginConfiguration? TryGetConfig()
    {
        try
        {
            return Plugin.Instance.Configuration;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Triggers a manual sync of Xtream content.
    /// </summary>
    /// <returns>Status indicating sync was started.</returns>
    [HttpPost("Sync")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public ActionResult TriggerSync()
    {
        // Check if sync is already running
        if (_syncService.IsSyncActive)
        {
            return Conflict(new { Success = false, Message = "A sync is already in progress." });
        }

        _logger.LogInformation("Manual sync triggered via API");

        // Clear any sync suppression (from CleanLibraries) — manual trigger always runs
        _syncService.ClearSuppression();

        // Start sync in background - NOT tied to HTTP request
        // Use CancellationToken.None so browser disconnect won't cancel the sync
        // The sync can still be cancelled via the Cancel endpoint
        _ = Task.Run(async () =>
        {
            try
            {
                await _syncService.SyncAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Background sync failed with unhandled exception");
            }
        });

        return Ok(new { Success = true, Message = "Sync started in background. Use /Status or /Progress to monitor." });
    }

    /// <summary>
    /// Cancels the currently running sync operation.
    /// </summary>
    /// <returns>Success status.</returns>
    [HttpPost("Cancel")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult CancelSync()
    {
        var cancelled = _syncService.CancelSync();
        if (cancelled)
        {
            _logger.LogInformation("Sync cancellation requested via API");
            return Ok(new { Success = true, Message = "Sync cancellation requested." });
        }

        return Ok(new { Success = false, Message = "No sync is currently running." });
    }

    /// <summary>
    /// Gets the status of the last sync operation.
    /// </summary>
    /// <returns>The last sync result, or null if no sync has been performed.</returns>
    [HttpGet("Status")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public ActionResult<SyncResult?> GetStatus()
    {
        var result = _syncService.LastSyncResult;
        if (result == null)
        {
            return NoContent();
        }

        return Ok(result);
    }

    /// <summary>
    /// Gets the current sync progress.
    /// </summary>
    /// <returns>The current sync progress.</returns>
    [HttpGet("Progress")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<SyncProgress> GetProgress()
    {
        return Ok(_syncService.CurrentProgress);
    }

    /// <summary>
    /// Gets the list of failed items from the last sync.
    /// </summary>
    /// <returns>List of failed items.</returns>
    [HttpGet("FailedItems")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<IEnumerable<FailedItem>> GetFailedItems()
    {
        return Ok(_syncService.FailedItems);
    }

    /// <summary>
    /// Retries syncing all failed items from the last sync.
    /// </summary>
    /// <returns>Whether the retry started.</returns>
    [HttpPost("RetryFailed")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public ActionResult RetryFailed()
    {
        if (_syncService.FailedItems.Count == 0)
        {
            return BadRequest("No failed items to retry.");
        }

        if (_syncService.IsSyncActive)
        {
            return Conflict(new { Success = false, Message = "A sync is already in progress." });
        }

        _logger.LogInformation("Retry failed items triggered via API");

        // Same as Sync: a click is a request to run, so it lifts the pause a library clean sets.
        // Without this the sync behind the retry returns at once and nothing is retried.
        _syncService.ClearSuppression();

        // A retry is a sync now, and a sync can take minutes. Run it in the background like
        // Sync does, so a closed browser tab does not cancel it.
        _ = Task.Run(async () =>
        {
            try
            {
                await _syncService.RetryFailedAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Background retry failed with unhandled exception");
            }
        });

        return Ok(new { Success = true, Message = "Retry started: a sync runs in the background and retries the failed items." });
    }

    /// <summary>
    /// Tests the connection to the Xtream provider.
    /// </summary>
    /// <param name="request">Optional connection test request with credentials.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Connection test result.</returns>
    [HttpPost("TestConnection")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<ConnectionTestResult>> TestConnection(
        [FromBody] ConnectionTestRequest? request,
        CancellationToken cancellationToken)
    {
        var config = TryGetConfig();
        if (config == null)
        {
            return BadRequest(new ConnectionTestResult
            {
                Success = false,
                Message = "Plugin not initialized.",
            });
        }

        var baseUrl = request?.BaseUrl ?? config.BaseUrl;
        var username = request?.Username ?? config.Username;
        var password = request?.Password ?? config.Password;

        if (string.IsNullOrEmpty(baseUrl) || string.IsNullOrEmpty(username))
        {
            return Ok(new ConnectionTestResult
            {
                Success = false,
                Message = "Please enter Base URL and Username.",
            });
        }

        try
        {
            var connectionInfo = new Client.ConnectionInfo(baseUrl, username, password ?? string.Empty);
            var playerInfo = await _client.GetUserAndServerInfoAsync(connectionInfo, cancellationToken).ConfigureAwait(false);

            return Ok(new ConnectionTestResult
            {
                Success = true,
                Message = $"Connected successfully. User: {playerInfo.UserInfo.Username}, Status: {playerInfo.UserInfo.Status}",
                Username = playerInfo.UserInfo.Username,
                Status = playerInfo.UserInfo.Status,
                MaxConnections = playerInfo.UserInfo.MaxConnections,
                ActiveConnections = playerInfo.UserInfo.ActiveCons,
            });
        }
        catch (System.Exception ex)
        {
            _logger.LogError(ex, "Connection test failed");
            return Ok(new ConnectionTestResult
            {
                Success = false,
                Message = $"Connection failed: {ex.Message}",
            });
        }
    }

    /// <summary>
    /// Tests the Dispatcharr REST API connection and JWT authentication.
    /// </summary>
    /// <param name="request">The credentials as typed into the form. Absent means test what is saved.</param>
    /// <param name="providerIndex">Zero-based provider index (default: 0).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Connection test result.</returns>
    /// <remarks>
    /// <see cref="EmptyBodyBehavior.Allow"/> is spelled out rather than left to be inferred from
    /// the nullable annotation. Under <c>[ApiController]</c> a <c>[FromBody]</c> parameter rejects
    /// an empty body with an automatic 400 unless something says otherwise, and what says
    /// otherwise here is <c>&lt;Nullable&gt;</c> being enabled project-wide. A caller that sends no
    /// body is meant to have the saved configuration tested, so that path should not rest on a
    /// compiler setting that has nothing to do with it.
    /// </remarks>
    [HttpPost("TestDispatcharr")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult> TestDispatcharr(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] DispatcharrTestRequest? request,
        [FromQuery] int providerIndex = 0,
        CancellationToken cancellationToken = default)
    {
        var config = TryGetConfig();
        if (config == null)
        {
            return BadRequest(new { Success = false, Message = "Plugin not initialized." });
        }

        var (baseUrl, apiUser, apiPass) = ResolveDispatcharrTestTarget(
            request,
            config.Providers.ElementAtOrDefault(providerIndex));

        // Checked against the URL the call will actually go to rather than the Xtream field, so a
        // provider that has only a Dispatcharr URL is no longer refused for missing something the
        // test does not need.
        if (string.IsNullOrEmpty(baseUrl))
        {
            return Ok(new { Success = false, Message = "Please configure Base URL first." });
        }

        if (string.IsNullOrEmpty(apiUser))
        {
            return Ok(new { Success = false, Message = "Please enter Dispatcharr API credentials." });
        }

        try
        {
            _dispatcharrClient.Configure(apiUser, apiPass);
            var success = await _dispatcharrClient.TestConnectionAsync(baseUrl, cancellationToken).ConfigureAwait(false);

            if (success)
            {
                return Ok(new { Success = true, Message = "Dispatcharr REST API connected successfully." });
            }

            return Ok(new { Success = false, Message = "Dispatcharr authentication failed. Check API credentials." });
        }
        catch (System.Exception ex)
        {
            _logger.LogError(ex, "Dispatcharr connection test failed");
            return Ok(new { Success = false, Message = $"Connection failed: {ex.Message}" });
        }
    }

    /// <summary>
    /// The Dispatcharr credentials a test should actually use: what the form sent, falling back to
    /// what is saved (GitHub #114).
    /// </summary>
    /// <param name="request">The typed values, or <c>null</c> when the caller sent no body.</param>
    /// <param name="saved">The stored provider, or <c>null</c> when none is stored yet.</param>
    /// <returns>The base URL to call and the credentials to call it with.</returns>
    internal static (string BaseUrl, string ApiUser, string ApiPass) ResolveDispatcharrTestTarget(
        DispatcharrTestRequest? request,
        ProviderConfig? saved)
    {
        var provider = saved ?? new ProviderConfig();

        // null and empty mean different things here, so this is deliberately ?? and not a
        // string.IsNullOrEmpty check. null is a field the caller never sent, which is the only
        // state that should read the saved value. Empty is a field the user cleared, and for the
        // Dispatcharr URL that is a real instruction: it asks for the Xtream host. Treating it as
        // "unset" would quietly restore the URL the user just deleted and test that instead.
        var target = new ProviderConfig
        {
            BaseUrl = request?.BaseUrl ?? provider.BaseUrl,
            DispatcharrBaseUrl = request?.DispatcharrBaseUrl ?? provider.DispatcharrBaseUrl,
        };

        // Through ProviderConfig rather than reimplemented, so "empty means the Xtream host" and
        // the trailing-slash handling cannot come to mean one thing when testing and another when
        // syncing (GitHub #83).
        return (
            target.EffectiveDispatcharrBaseUrl,
            request?.ApiUser ?? provider.DispatcharrApiUser,
            request?.ApiPass ?? provider.DispatcharrApiPass);
    }

    /// <summary>
    /// Returns the list of configured providers with credentials stripped.
    /// Used by the UI to populate the provider selector.
    /// </summary>
    /// <returns>List of provider summaries.</returns>
    [HttpGet("Providers")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetProviders()
    {
        var config = TryGetConfig();
        if (config == null)
        {
            return Ok(Array.Empty<object>());
        }

        var providers = config.Providers
            .Select((p, i) => new
            {
                Index = i,
                Name = p.Name,
                BaseUrlHost = string.IsNullOrEmpty(p.BaseUrl) ? string.Empty : new Uri(p.BaseUrl).Host,
                IsEnabled = p.IsEnabled,
            })
            .ToList();

        return Ok(providers);
    }

    /// <summary>
    /// Gets all VOD categories from the provider.
    /// </summary>
    /// <param name="providerIndex">Zero-based provider index (default: 0).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>List of VOD categories.</returns>
    [HttpGet("Categories/Vod")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<IEnumerable<CategoryDto>>> GetVodCategories(
        [FromQuery] int providerIndex = 0,
        CancellationToken cancellationToken = default)
    {
        var config = TryGetConfig();
        if (config == null)
        {
            return BadRequest("Plugin not initialized.");
        }

        var provider = config.Providers.ElementAtOrDefault(providerIndex);
        if (provider == null || string.IsNullOrEmpty(provider.BaseUrl) || string.IsNullOrEmpty(provider.Username))
        {
            return BadRequest("Provider credentials not configured.");
        }

        try
        {
            var connectionInfo = new Client.ConnectionInfo(provider.BaseUrl, provider.Username, provider.Password ?? string.Empty);
            var categories = await _client.GetVodCategoryAsync(connectionInfo, cancellationToken).ConfigureAwait(false);

            var result = categories.Select(c => new CategoryDto
            {
                CategoryId = c.CategoryId,
                CategoryName = c.CategoryName,
            }).OrderBy(c => c.CategoryName);

            return Ok(result);
        }
        catch (System.Exception ex)
        {
            _logger.LogError(ex, "Failed to fetch VOD categories");
            return BadRequest($"Failed to fetch categories: {ex.Message}");
        }
    }

    /// <summary>
    /// Gets all Series categories from the provider.
    /// </summary>
    /// <param name="providerIndex">Zero-based provider index (default: 0).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>List of Series categories.</returns>
    [HttpGet("Categories/Series")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<IEnumerable<CategoryDto>>> GetSeriesCategories(
        [FromQuery] int providerIndex = 0,
        CancellationToken cancellationToken = default)
    {
        var config = TryGetConfig();
        if (config == null)
        {
            return BadRequest("Plugin not initialized.");
        }

        var provider = config.Providers.ElementAtOrDefault(providerIndex);
        if (provider == null || string.IsNullOrEmpty(provider.BaseUrl) || string.IsNullOrEmpty(provider.Username))
        {
            return BadRequest("Provider credentials not configured.");
        }

        try
        {
            var connectionInfo = new Client.ConnectionInfo(provider.BaseUrl, provider.Username, provider.Password ?? string.Empty);
            var categories = await _client.GetSeriesCategoryAsync(connectionInfo, cancellationToken).ConfigureAwait(false);

            var result = categories.Select(c => new CategoryDto
            {
                CategoryId = c.CategoryId,
                CategoryName = c.CategoryName,
            }).OrderBy(c => c.CategoryName);

            return Ok(result);
        }
        catch (System.Exception ex)
        {
            _logger.LogError(ex, "Failed to fetch Series categories");
            return BadRequest($"Failed to fetch categories: {ex.Message}");
        }
    }

    /// <summary>
    /// Gets all VOD (movie) items within a category.
    /// </summary>
    /// <param name="categoryId">The VOD category ID.</param>
    /// <param name="providerIndex">Zero-based provider index (default: 0).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>List of movies in the category.</returns>
    [HttpGet("Streams/Vod")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<IEnumerable<ContentItemDto>>> GetVodStreams(
        [FromQuery] int categoryId,
        [FromQuery] int providerIndex = 0,
        CancellationToken cancellationToken = default)
    {
        var config = TryGetConfig();
        if (config == null)
        {
            return BadRequest("Plugin not initialized.");
        }

        var provider = config.Providers.ElementAtOrDefault(providerIndex);
        if (provider == null || string.IsNullOrEmpty(provider.BaseUrl) || string.IsNullOrEmpty(provider.Username))
        {
            return BadRequest("Provider credentials not configured.");
        }

        try
        {
            var connectionInfo = new Client.ConnectionInfo(provider.BaseUrl, provider.Username, provider.Password ?? string.Empty);
            var streams = await _client.GetVodStreamsByCategoryAsync(connectionInfo, categoryId, cancellationToken).ConfigureAwait(false);

            var result = streams.Select(s => new ContentItemDto
            {
                StreamId = s.StreamId,
                Num = s.Num,
                Name = s.Name,
            }).OrderBy(s => s.Num).ThenBy(s => s.Name);

            return Ok(result);
        }
        catch (System.Exception ex)
        {
            _logger.LogError(ex, "Failed to fetch VOD streams for category {CategoryId}", categoryId);
            return BadRequest($"Failed to fetch movies: {ex.Message}");
        }
    }

    /// <summary>
    /// Gets all series within a category.
    /// </summary>
    /// <param name="categoryId">The series category ID.</param>
    /// <param name="providerIndex">Zero-based provider index (default: 0).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>List of series in the category.</returns>
    [HttpGet("Series/List")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<IEnumerable<SeriesItemDto>>> GetSeriesList(
        [FromQuery] int categoryId,
        [FromQuery] int providerIndex = 0,
        CancellationToken cancellationToken = default)
    {
        var config = TryGetConfig();
        if (config == null)
        {
            return BadRequest("Plugin not initialized.");
        }

        var provider = config.Providers.ElementAtOrDefault(providerIndex);
        if (provider == null || string.IsNullOrEmpty(provider.BaseUrl) || string.IsNullOrEmpty(provider.Username))
        {
            return BadRequest("Provider credentials not configured.");
        }

        try
        {
            var connectionInfo = new Client.ConnectionInfo(provider.BaseUrl, provider.Username, provider.Password ?? string.Empty);
            var seriesList = await _client.GetSeriesByCategoryAsync(connectionInfo, categoryId, cancellationToken).ConfigureAwait(false);

            var result = seriesList.Select(s => new SeriesItemDto
            {
                SeriesId = s.SeriesId,
                Num = s.Num,
                Name = s.Name,
            }).OrderBy(s => s.Num).ThenBy(s => s.Name);

            return Ok(result);
        }
        catch (System.Exception ex)
        {
            _logger.LogError(ex, "Failed to fetch series for category {CategoryId}", categoryId);
            return BadRequest($"Failed to fetch series: {ex.Message}");
        }
    }

    /// <summary>
    /// Clears the metadata lookup cache.
    /// </summary>
    /// <returns>Success status.</returns>
    [HttpPost("ClearMetadataCache")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult> ClearMetadataCache()
    {
        _logger.LogInformation("Clearing metadata cache via API");
        await _metadataLookup.ClearCacheAsync().ConfigureAwait(false);
        return Ok(new { Success = true, Message = "Metadata cache cleared." });
    }

    /// <summary>
    /// Rewrites the genre lines of movie and series NFOs the sync wrote earlier, using the current
    /// genre settings, and gives their items in Jellyfin the same genres. Runs only when asked,
    /// never on its own. Defaults to a dry run.
    /// </summary>
    /// <param name="dryRun">When true (the default), report what would change and write nothing.</param>
    /// <param name="limit">Stop after this many files of which the NFO or an item changed; 0 (the default) means no limit.</param>
    /// <param name="scope">All, Movies or Series.</param>
    /// <param name="cancellationToken">Request cancellation.</param>
    /// <returns>Counts of scanned, changed, unchanged and skipped files, and of changed, left and failed items.</returns>
    [HttpPost("RewriteGenres")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> RewriteGenres(
        [FromQuery] bool dryRun = true,
        [FromQuery] int limit = 0,
        [FromQuery] GenreRewriteScope scope = GenreRewriteScope.All,
        CancellationToken cancellationToken = default)
    {
        var config = TryGetConfig();
        if (config == null)
        {
            return BadRequest(new { Success = false, Message = "Plugin not initialized." });
        }

        var genres = GenreNormalizer.FromConfiguration(config);
        if (genres == null)
        {
            return BadRequest(new { Success = false, Message = "No genre setting is on, so there is nothing to apply. Save a genre setting first." });
        }

        if (_syncService.IsSyncActive)
        {
            return Conflict(new { Success = false, Message = "A sync is running. Try again when it has finished." });
        }

        if (_libraryManager.IsScanRunning)
        {
            return Conflict(new { Success = false, Message = "A library scan is running. Try again when it has finished." });
        }

        if (!GenreRewriteLock.Wait(0, CancellationToken.None))
        {
            return Conflict(new { Success = false, Message = "A genre rewrite is already running." });
        }

        try
        {
            var paths = config.Providers.Select(p => p.LibraryPath).ToList();
            _logger.LogInformation("Genre rewrite started: dryRun={DryRun}, limit={Limit}, scope={Scope}", dryRun, limit, scope);
            var result = await Task.Run(
                () => NfoGenreRewriter.Rewrite(paths, genres, scope, dryRun, limit, () => _syncService.IsSyncActive, _libraryManager, _logger, cancellationToken),
                cancellationToken).ConfigureAwait(false);
            _logger.LogInformation(
                "Genre rewrite finished: dryRun={DryRun}, scanned={Scanned}, changed={Changed}, unchanged={Unchanged}, skipped={Skipped}, items changed={ItemsChanged}, versions changed={VersionsChanged}, items left={ItemsLeft}, items without a needed change={ItemsNoChangeNeeded}, items failed={ItemFailures}",
                result.DryRun,
                result.Scanned,
                result.Changed,
                result.Unchanged,
                string.Join(", ", result.Skipped.Select(kv => kv.Key + "=" + kv.Value)),
                result.ItemsChanged,
                result.VersionsChanged,
                string.Join(", ", result.ItemsLeft.Select(kv => kv.Key + "=" + kv.Value)),
                string.Join(", ", result.ItemsNoChangeNeeded.Select(kv => kv.Key + "=" + kv.Value)),
                result.ItemFailures);
            return Ok(result);
        }
        finally
        {
            GenreRewriteLock.Release();
        }
    }

    /// <summary>
    /// Gets the dashboard data including last sync, progress, history, schedule, and library stats.
    /// </summary>
    /// <returns>Dashboard data.</returns>
    [HttpGet("Dashboard")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetDashboard()
    {
        var config = TryGetConfig();
        var lastSync = _syncService.LastSyncResult;
        var progress = _syncService.CurrentProgress;
        var history = _syncService.SyncHistory;

        // Calculate next sync time
        DateTime? nextSyncTime = null;
        string nextSyncDisplay = "Unknown";
        string scheduleType = config?.SyncScheduleType ?? "Interval";

        if (config != null)
        {
            if (string.Equals(scheduleType, "Daily", StringComparison.Ordinal))
            {
                var now = DateTime.Now;
                var todaySync = new DateTime(now.Year, now.Month, now.Day, config.SyncDailyHour, config.SyncDailyMinute, 0);
                nextSyncTime = now < todaySync ? todaySync : todaySync.AddDays(1);
            }
            else if (lastSync?.EndTime != null && lastSync.EndTime != default)
            {
                nextSyncTime = lastSync.EndTime.ToLocalTime().AddMinutes(config.SyncIntervalMinutes);
            }

            if (nextSyncTime.HasValue)
            {
                var diff = nextSyncTime.Value - DateTime.Now;
                if (diff.TotalSeconds > 0)
                {
                    if (diff.TotalHours >= 1)
                    {
                        nextSyncDisplay = $"In {(int)diff.TotalHours}h {diff.Minutes}m";
                    }
                    else
                    {
                        nextSyncDisplay = $"In {diff.Minutes}m";
                    }
                }
                else
                {
                    nextSyncDisplay = "Imminent";
                }
            }
        }

        // Calculate library stats across all configured providers
        var perProviderStats = config?.Providers
            .Select((p, i) => new
            {
                ProviderIndex = i,
                ProviderName = p.Name,
                Stats = GetLibraryStats(p.LibraryPath),
            })
            .ToList();

        var aggregateStats = new LibraryStatsDto();
        if (perProviderStats != null)
        {
            foreach (var p in perProviderStats)
            {
                aggregateStats.TotalMovieFolders += p.Stats.TotalMovieFolders;
                aggregateStats.MatchedMovies += p.Stats.MatchedMovies;
                aggregateStats.UnmatchedMovies += p.Stats.UnmatchedMovies;
                aggregateStats.TotalSeriesFolders += p.Stats.TotalSeriesFolders;
                aggregateStats.MatchedSeries += p.Stats.MatchedSeries;
                aggregateStats.UnmatchedSeries += p.Stats.UnmatchedSeries;
            }
        }

        return Ok(new
        {
            LastSync = lastSync,
            Progress = progress,
            History = history,
            NextSyncTime = nextSyncTime,
            NextSyncDisplay = nextSyncDisplay,
            ScheduleType = scheduleType,
            LibraryStats = aggregateStats,
            ProviderStats = perProviderStats,
        });
    }

    /// <summary>
    /// Gets the sync history (last 10 results).
    /// </summary>
    /// <returns>List of sync results.</returns>
    [HttpGet("History")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<IReadOnlyList<SyncResult>> GetHistory()
    {
        return Ok(_syncService.SyncHistory);
    }

    /// <summary>
    /// Deletes all content from the Movies library folder.
    /// Cancels any running sync first and waits for it to stop.
    /// </summary>
    /// <param name="providerIndex">Zero-based provider index (default: 0).</param>
    /// <returns>Result with count of deleted items.</returns>
    [HttpPost("CleanMovies")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult> CleanMovies([FromQuery] int providerIndex = 0)
    {
        return await CleanLibraryFolder("Movies", providerIndex).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes all content from the Series library folder.
    /// Cancels any running sync first and waits for it to stop.
    /// </summary>
    /// <param name="providerIndex">Zero-based provider index (default: 0).</param>
    /// <returns>Result with count of deleted items.</returns>
    [HttpPost("CleanSeries")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult> CleanSeries([FromQuery] int providerIndex = 0)
    {
        return await CleanLibraryFolder("Series", providerIndex).ConfigureAwait(false);
    }

    /// <summary>
    /// Downloads plugin log entries with sensitive values redacted.
    /// </summary>
    /// <returns>A text file containing filtered and redacted log lines.</returns>
    [HttpGet("DownloadLog")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
    [Produces("text/plain")]
    public ActionResult DownloadLog()
    {
        try
        {
            var logDir = _appPaths.LogDirectoryPath;
            if (string.IsNullOrEmpty(logDir) || !Directory.Exists(logDir))
            {
                return StatusCode(StatusCodes.Status500InternalServerError, "Log directory not found.");
            }

            var logFiles = Directory.GetFiles(logDir, "log_*.log");
            if (logFiles.Length == 0)
            {
                return File(Encoding.UTF8.GetBytes("No log files found."), "text/plain", "xtream-library-log.txt");
            }

            var config = TryGetConfig();
            var sb = new StringBuilder();

            foreach (var logFile in logFiles.OrderBy(f => f))
            {
                foreach (var line in System.IO.File.ReadLines(logFile))
                {
                    if (line.Contains("Jellyfin.Xtream.Library", StringComparison.Ordinal))
                    {
                        sb.AppendLine(RedactLogLine(line, config));
                    }
                }
            }

            if (sb.Length == 0)
            {
                sb.AppendLine("No Jellyfin.Xtream.Library log entries found.");
            }

            return File(Encoding.UTF8.GetBytes(sb.ToString()), "text/plain", "xtream-library-log.txt");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to generate log download");
            return StatusCode(StatusCodes.Status500InternalServerError, "Failed to read log files.");
        }
    }

    internal static string RedactLogLine(string line, PluginConfiguration? config)
    {
        var result = line;

        if (config != null)
        {
            // Redact credentials for all configured providers
            foreach (var provider in config.Providers)
            {
                if (!string.IsNullOrEmpty(provider.BaseUrl))
                {
                    result = result.Replace(provider.BaseUrl, "[REDACTED_URL]", StringComparison.Ordinal);
                }

                if (!string.IsNullOrEmpty(provider.Username))
                {
                    result = result.Replace(provider.Username, "[REDACTED_USER]", StringComparison.Ordinal);
                }

                if (!string.IsNullOrEmpty(provider.Password))
                {
                    result = result.Replace(provider.Password, "[REDACTED_PASS]", StringComparison.Ordinal);
                }

                if (!string.IsNullOrEmpty(provider.DispatcharrApiUser))
                {
                    result = result.Replace(provider.DispatcharrApiUser, "[REDACTED_USER]", StringComparison.Ordinal);
                }

                if (!string.IsNullOrEmpty(provider.DispatcharrApiPass))
                {
                    result = result.Replace(provider.DispatcharrApiPass, "[REDACTED_PASS]", StringComparison.Ordinal);
                }

                if (!string.IsNullOrEmpty(provider.UserAgent))
                {
                    result = result.Replace(provider.UserAgent, "[REDACTED_UA]", StringComparison.Ordinal);
                }
            }
        }

        // Safety-net regex: URLs with embedded credentials
        result = Regex.Replace(result, @"://[^@]+@", "://[REDACTED]@");

        // The host of every URL, and of "(host:port)" in connection errors. The replacements above
        // only know the providers configured now; the log also names the ones they replaced, and a
        // separate Dispatcharr address.
        result = Regex.Replace(result, @"(https?://)[^\s/""'<>),;\\]+", "$1[REDACTED_HOST]", RegexOptions.IgnoreCase);
        result = Regex.Replace(result, @"\([A-Za-z0-9.\-]*[A-Za-z][A-Za-z0-9.\-]*:\d{1,5}\)", "([REDACTED_HOST])");

        // Safety-net regex: IP addresses (with optional port)
        result = Regex.Replace(result, @"\b\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}(:\d+)?\b", "[REDACTED_IP]");

        return result;
    }

#pragma warning disable CA5351
    private async Task<ActionResult> CleanLibraryFolder(string folderName, int providerIndex = 0)
    {
        var config = TryGetConfig();
        if (config == null)
        {
            return BadRequest(new { Success = false, Message = "Plugin not initialized." });
        }

        var provider = config.Providers.ElementAtOrDefault(providerIndex);
        if (provider == null || string.IsNullOrEmpty(provider.LibraryPath))
        {
            return BadRequest(new { Success = false, Message = "Library path not configured for provider." });
        }

        // Suppress all syncs until user manually presses Sync
        _syncService.SuppressSync();

        // Cancel any running sync and wait for it to stop
        bool wasCancelled = _syncService.CancelSync();
        if (wasCancelled)
        {
            _logger.LogInformation("Waiting for running sync to stop before cleaning...");
            var timeout = DateTime.UtcNow.AddSeconds(15);
            while (_syncService.CurrentProgress.IsRunning && DateTime.UtcNow < timeout)
            {
                await Task.Delay(250).ConfigureAwait(false);
            }

            if (_syncService.CurrentProgress.IsRunning)
            {
                _logger.LogWarning("Sync did not stop within timeout, proceeding with clean anyway");
            }
            else
            {
                _logger.LogInformation("Sync stopped, proceeding with clean");
            }
        }

        var folderPath = System.IO.Path.Combine(provider.LibraryPath, folderName);

        try
        {
            int deleted = 0;
            if (System.IO.Directory.Exists(folderPath))
            {
                var strms = System.IO.Directory.GetFiles(folderPath, "*.strm", System.IO.SearchOption.AllDirectories);
                deleted = strms.Length;
                await ForceDeleteDirectoryContentsAsync(folderPath).ConfigureAwait(false);
                _logger.LogInformation("Deleted {Count} items from {Path}", deleted, folderPath);
            }

            // Clear snapshots for this provider so next sync starts fresh
            if (!string.IsNullOrEmpty(provider.BaseUrl))
            {
                var urlHashBytes = MD5.HashData(Encoding.UTF8.GetBytes(provider.BaseUrl));
                var providerKey = $"{providerIndex}-{Convert.ToHexString(urlHashBytes)[..8].ToLowerInvariant()}";
                _snapshotService.ClearAllSnapshots(providerKey);
            }

            // Also clear the legacy "0-legacy" key for the first provider (migration compat)
            if (providerIndex == 0)
            {
                _snapshotService.ClearAllSnapshots();
            }

            var label = string.Equals(folderName, "Movies", System.StringComparison.Ordinal) ? "movies" : "episodes";
            return Ok(new
            {
                Success = true,
                Message = $"Deleted {deleted} {label}. Snapshots cleared. Press Sync to repopulate.",
                Deleted = deleted,
            });
        }
        catch (System.Exception ex)
        {
            _logger.LogError(ex, "Failed to clean {Folder} library", folderName);
            return BadRequest(new { Success = false, Message = $"Failed to clean {folderName} library: {ex.Message}" });
        }
    }
#pragma warning restore CA5351

    /// <summary>
    /// Computes library statistics by counting matched and unmatched content folders
    /// within the Movies and Series library directories.
    /// </summary>
    private static LibraryStatsDto GetLibraryStats(string? libraryPath)
    {
        var stats = new LibraryStatsDto();
        if (string.IsNullOrEmpty(libraryPath))
        {
            return stats;
        }

        CountFolders(Path.Combine(libraryPath, "Movies"), out int movieTotal, out int movieMatched);
        stats.TotalMovieFolders = movieTotal;
        stats.MatchedMovies = movieMatched;
        stats.UnmatchedMovies = movieTotal - movieMatched;

        CountFolders(Path.Combine(libraryPath, "Series"), out int seriesTotal, out int seriesMatched);
        stats.TotalSeriesFolders = seriesTotal;
        stats.MatchedSeries = seriesMatched;
        stats.UnmatchedSeries = seriesTotal - seriesMatched;

        return stats;
    }

    private static void CountFolders(string path, out int total, out int matched)
    {
        total = 0;
        matched = 0;
        if (!Directory.Exists(path))
        {
            return;
        }

        foreach (var dir in Directory.EnumerateDirectories(path))
        {
            var name = Path.GetFileName(dir);
            if (IsContentFolder(name))
            {
                total++;
                if (name.Contains("[tmdbid-", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("[tvdbid-", StringComparison.OrdinalIgnoreCase))
                {
                    matched++;
                }
            }
            else
            {
                // Group folder (e.g., "Kids", "Generic") — count its children
                foreach (var subDir in Directory.EnumerateDirectories(dir))
                {
                    total++;
                    var subName = Path.GetFileName(subDir);
                    if (subName.Contains("[tmdbid-", StringComparison.OrdinalIgnoreCase) ||
                        subName.Contains("[tvdbid-", StringComparison.OrdinalIgnoreCase))
                    {
                        matched++;
                    }
                }
            }
        }
    }

    private static bool IsContentFolder(string name)
    {
        // Content folders contain a year in parentheses, e.g., "Movie Name (2024)" or metadata IDs
        return name.Contains("[tmdbid-", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("[tvdbid-", StringComparison.OrdinalIgnoreCase) ||
               YearInParensRegex.IsMatch(name);
    }

    private static async Task ForceDeleteDirectoryContentsAsync(string directoryPath)
    {
        var di = new System.IO.DirectoryInfo(directoryPath);

        foreach (var file in di.EnumerateFiles("*", System.IO.SearchOption.AllDirectories))
        {
            try
            {
                StrmSyncService.DeleteSidecar(file.FullName);
            }
            catch (System.IO.IOException)
            {
                // Retry once after a brief delay (file watcher may release handle)
                await Task.Delay(50).ConfigureAwait(false);
                StrmSyncService.DeleteSidecar(file.FullName);
            }
        }

        // Delete subdirectories bottom-up (deepest first)
        foreach (var dir in di.EnumerateDirectories("*", System.IO.SearchOption.AllDirectories)
            .OrderByDescending(d => d.FullName.Length))
        {
            try
            {
                if (dir.Exists && dir.GetFileSystemInfos().Length == 0)
                {
                    dir.Delete();
                }
            }
            catch (System.IO.IOException)
            {
                // Best effort - directory may still have locked files
            }
        }
    }
}

/// <summary>
/// Request model for connection test with credentials.
/// </summary>
public class ConnectionTestRequest
{
    /// <summary>
    /// Gets or sets the base URL to test.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Gets or sets the username to test.
    /// </summary>
    public string? Username { get; set; }

    /// <summary>
    /// Gets or sets the password to test.
    /// </summary>
    public string? Password { get; set; }
}

/// <summary>
/// The Dispatcharr credentials to test, as typed into the configuration form (GitHub #114).
/// <para>
/// Every property is nullable on purpose. <c>null</c> means the caller sent no such field and the
/// saved value should be used; an empty string means the user cleared the field, which for
/// <see cref="DispatcharrBaseUrl"/> is a request to use the Xtream host instead.
/// </para>
/// </summary>
public class DispatcharrTestRequest
{
    /// <summary>
    /// Gets or sets the Dispatcharr URL to test. Empty means the same host as <see cref="BaseUrl"/>.
    /// </summary>
    public string? DispatcharrBaseUrl { get; set; }

    /// <summary>
    /// Gets or sets the Xtream base URL, which is where an empty Dispatcharr URL points.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Gets or sets the Dispatcharr REST API username to test.
    /// </summary>
    public string? ApiUser { get; set; }

    /// <summary>
    /// Gets or sets the Dispatcharr REST API password to test.
    /// </summary>
    public string? ApiPass { get; set; }
}

/// <summary>
/// Result of a connection test.
/// </summary>
public class ConnectionTestResult
{
    /// <summary>
    /// Gets or sets a value indicating whether the connection test was successful.
    /// </summary>
    public bool Success { get; set; }

    /// <summary>
    /// Gets or sets the result message.
    /// </summary>
    public string Message { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the username from the provider.
    /// </summary>
    public string? Username { get; set; }

    /// <summary>
    /// Gets or sets the account status.
    /// </summary>
    public string? Status { get; set; }

    /// <summary>
    /// Gets or sets the maximum allowed connections.
    /// </summary>
    public int? MaxConnections { get; set; }

    /// <summary>
    /// Gets or sets the current active connections.
    /// </summary>
    public int? ActiveConnections { get; set; }
}

/// <summary>
/// Data transfer object for category information.
/// </summary>
public class CategoryDto
{
    /// <summary>
    /// Gets or sets the category ID.
    /// </summary>
    public int CategoryId { get; set; }

    /// <summary>
    /// Gets or sets the category name.
    /// </summary>
    public string CategoryName { get; set; } = string.Empty;
}

/// <summary>
/// Data transfer object for a single VOD (movie) item within a category.
/// </summary>
public class ContentItemDto
{
    /// <summary>
    /// Gets or sets the Xtream stream ID of the movie.
    /// </summary>
    public int StreamId { get; set; }

    /// <summary>
    /// Gets or sets the provider-assigned ordinal number.
    /// </summary>
    public int Num { get; set; }

    /// <summary>
    /// Gets or sets the movie title.
    /// </summary>
    public string Name { get; set; } = string.Empty;
}

/// <summary>
/// Data transfer object for a single series item within a category.
/// </summary>
public class SeriesItemDto
{
    /// <summary>
    /// Gets or sets the Xtream series ID.
    /// </summary>
    public int SeriesId { get; set; }

    /// <summary>
    /// Gets or sets the provider-assigned ordinal number.
    /// </summary>
    public int Num { get; set; }

    /// <summary>
    /// Gets or sets the series title.
    /// </summary>
    public string Name { get; set; } = string.Empty;
}

/// <summary>
/// Library statistics showing matched vs unmatched content.
/// </summary>
public class LibraryStatsDto
{
    /// <summary>
    /// Gets or sets the total number of movie folders.
    /// </summary>
    public int TotalMovieFolders { get; set; }

    /// <summary>
    /// Gets or sets the number of movies matched to TMDb/TVDb.
    /// </summary>
    public int MatchedMovies { get; set; }

    /// <summary>
    /// Gets or sets the number of unmatched movies.
    /// </summary>
    public int UnmatchedMovies { get; set; }

    /// <summary>
    /// Gets or sets the total number of series folders.
    /// </summary>
    public int TotalSeriesFolders { get; set; }

    /// <summary>
    /// Gets or sets the number of series matched to TMDb/TVDb.
    /// </summary>
    public int MatchedSeries { get; set; }

    /// <summary>
    /// Gets or sets the number of unmatched series.
    /// </summary>
    public int UnmatchedSeries { get; set; }
}
