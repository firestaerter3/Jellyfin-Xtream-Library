// CS0618: Legacy PluginConfiguration fields still used here; Phase 5 migrates to GetLiveTvProvider().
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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using Jellyfin.Xtream.Library.Client;
using Jellyfin.Xtream.Library.Client.Models;
using Jellyfin.Xtream.Library.Service.Models;
using MediaBrowser.Controller;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// Service for generating M3U playlists and XMLTV EPG files for Live TV.
/// </summary>
public class LiveTvService : IDisposable
{
    private static readonly TimeSpan _lastKnownMaxAge = TimeSpan.FromDays(7);

    private readonly IXtreamClient _client;
    private readonly IDispatcharrClient _dispatcharrClient;
    private readonly IServerApplicationPaths _appPaths;
    private readonly IServerApplicationHost _appHost;
    private readonly ILogger<LiveTvService> _logger;
    private readonly SemaphoreSlim _m3uLock = new(1, 1);
    private readonly SemaphoreSlim _epgLock = new(1, 1);
    private readonly SemaphoreSlim _snapshotLock = new(1, 1);
    private readonly ConcurrentDictionary<string, (DateTime Time, string Selection, List<LiveStreamInfo> Channels)> _lastGoodChannels = new();
    private readonly DateTime _createdAt = DateTime.UtcNow;

    private string? _cachedM3U;

    private string? _playlistsDispatcharrState;
    private string? _cachedCatchupM3U;
    private string? _cachedEpgXml;
    private DateTime _m3uCacheTime = DateTime.MinValue;
    private DateTime _catchupCacheTime = DateTime.MinValue;
    private DateTime _epgCacheTime = DateTime.MinValue;
    private HashSet<int> _lastGoodEpgProviders = [];
    private string? _lastGoodEpgXml;
    private DateTime _lastGoodEpgTime = DateTime.MinValue;
    private int _refreshInFlight;
    private bool _disposed;
    private CatchupHistoryStore? _catchupHistory;
    private PortraitProgramImageResolver? _portraitImages;

    /// <summary>
    /// Initializes a new instance of the <see cref="LiveTvService"/> class.
    /// </summary>
    /// <param name="client">The Xtream API client.</param>
    /// <param name="dispatcharrClient">The Dispatcharr REST client, used to resolve channel uuids
    /// so Live TV URLs can be built without credentials (GitHub #113).</param>
    /// <param name="appPaths">The Jellyfin application paths (used to locate the channel snapshot file).</param>
    /// <param name="appHost">The Jellyfin application host (used to resolve the server base URL for channel-logo proxy links).</param>
    /// <param name="logger">The logger instance.</param>
    public LiveTvService(IXtreamClient client, IDispatcharrClient dispatcharrClient, IServerApplicationPaths appPaths, IServerApplicationHost appHost, ILogger<LiveTvService> logger)
    {
        _client = client;
        _dispatcharrClient = dispatcharrClient;
        _appPaths = appPaths;
        _appHost = appHost;
        _logger = logger;
    }

    /// <summary>
    /// Decision for which fetch path <see cref="GetFilteredChannelsAsync"/> takes when
    /// resolving Live TV channels for the active configuration.
    /// </summary>
    internal enum CategoryFetchStrategy
    {
        /// <summary>Fetch every channel the provider exposes.</summary>
        AllFromProvider,

        /// <summary>Don't fetch anything — produce an empty channel set.</summary>
        None,

        /// <summary>Fetch channels from the selected categories only.</summary>
        BySelectedCategories,
    }

    /// <summary>
    /// Gets the recorded guide of catch-up channels (GitHub #108). Created on first use, next to
    /// the channel snapshot.
    /// </summary>
    internal CatchupHistoryStore CatchupHistory => LazyInitializer.EnsureInitialized(
        ref _catchupHistory,
        () => new CatchupHistoryStore(Path.Combine(_appPaths.DataPath, "xtream-library", "catchup-history"), _logger));

    /// <summary>
    /// Gets the portrait poster lookup for programme images. Created on first use.
    /// </summary>
    internal PortraitProgramImageResolver PortraitImages => LazyInitializer.EnsureInitialized(
        ref _portraitImages,
        () => new PortraitProgramImageResolver(Path.Combine(_appPaths.DataPath, "xtream-library", "portrait-program-images.json"), _logger));

    /// <summary>
    /// Resolves a channel logo value for output: local filesystem paths are rewritten to the
    /// ChannelLogo proxy endpoint; http(s) URLs pass through. See issue #53.
    /// </summary>
    /// <param name="streamIcon">The channel's logo value (may be null).</param>
    /// <param name="streamId">The channel stream ID.</param>
    /// <returns>The logo URL to expose to Jellyfin, or null if there is no logo.</returns>
    public string? ResolveChannelLogoUrl(string? streamIcon, int streamId)
        => ChannelLogoResolver.ResolveDisplayUrl(streamIcon, streamId, GetServerBaseUrl());

    /// <summary>
    /// Gets the M3U playlist for Live TV channels.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The M3U playlist content.</returns>
    public async Task<string> GetM3UPlaylistAsync(CancellationToken cancellationToken)
    {
        var config = Plugin.Instance.Configuration;

        await _m3uLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            DropPlaylistsBuiltForOtherDispatcharrSettings(config);

            // Check cache
            if (_cachedM3U != null && DateTime.UtcNow - _m3uCacheTime < TimeSpan.FromMinutes(config.M3UCacheMinutes))
            {
                _logger.LogDebug("Returning cached M3U playlist");
                return _cachedM3U;
            }

            // Jellyfin gives its own fetch of this endpoint 100 seconds, a ceiling the plugin
            // cannot raise. A full upstream catalog fetch can exceed that on a large provider,
            // so answer from the stored snapshot and bring it up to date behind the request.
            var fromSnapshot = await TryRenderM3UFromSnapshotAsync(config, catchupOnly: false, cancellationToken)
                .ConfigureAwait(false);
            if (fromSnapshot != null)
            {
                _cachedM3U = fromSnapshot;
                _m3uCacheTime = DateTime.UtcNow;
                return fromSnapshot;
            }

            _logger.LogInformation("Generating M3U playlist");
            var fetch = await FetchChannelsAsync(cancellationToken).ConfigureAwait(false);
            var channels = fetch.Channels;
            var categoryNames = await GetCategoryNameMapAsync(cancellationToken).ConfigureAwait(false);
            var m3u = GenerateM3U(channels, config, catchupOnly: false, GetServerBaseUrl(), categoryNames);
            ReportCredentialExposure(channels, config, catchupOnly: false);
            if (fetch.Failure != null)
            {
                // Good enough to play from now, but not to keep: stored, it would outlive the outage.
                return m3u;
            }

            _cachedM3U = m3u;
            _m3uCacheTime = DateTime.UtcNow;

            // Seed the snapshot so the next cold start does not repeat this fetch.
            await PersistSnapshotAsync(channels, categoryNames, cancellationToken).ConfigureAwait(false);

            return m3u;
        }
        finally
        {
            _m3uLock.Release();
        }
    }

    /// <summary>
    /// Gets the M3U playlist for catch-up enabled channels only.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The catch-up M3U playlist content.</returns>
    public async Task<string> GetCatchupM3UPlaylistAsync(CancellationToken cancellationToken)
    {
        var config = Plugin.Instance.Configuration;

        await _m3uLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            DropPlaylistsBuiltForOtherDispatcharrSettings(config);

            if (_cachedCatchupM3U != null && DateTime.UtcNow - _catchupCacheTime < TimeSpan.FromMinutes(config.M3UCacheMinutes))
            {
                _logger.LogDebug("Returning cached Catchup M3U playlist");
                return _cachedCatchupM3U;
            }

            var fromSnapshot = await TryRenderM3UFromSnapshotAsync(config, catchupOnly: true, cancellationToken)
                .ConfigureAwait(false);
            if (fromSnapshot != null)
            {
                _cachedCatchupM3U = fromSnapshot;
                _catchupCacheTime = DateTime.UtcNow;
                return fromSnapshot;
            }

            _logger.LogInformation("Generating Catchup M3U playlist");
            var fetch = await FetchChannelsAsync(cancellationToken).ConfigureAwait(false);
            var channels = fetch.Channels;
            var categoryNames = await GetCategoryNameMapAsync(cancellationToken).ConfigureAwait(false);
            var m3u = GenerateM3U(channels, config, catchupOnly: true, GetServerBaseUrl(), categoryNames);
            ReportCredentialExposure(channels, config, catchupOnly: true);
            if (fetch.Failure != null)
            {
                return m3u;
            }

            _cachedCatchupM3U = m3u;
            _catchupCacheTime = DateTime.UtcNow;

            await PersistSnapshotAsync(channels, categoryNames, cancellationToken).ConfigureAwait(false);

            return m3u;
        }
        finally
        {
            _m3uLock.Release();
        }
    }

    /// <summary>
    /// Gets the XMLTV EPG for Live TV channels.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The XMLTV EPG content.</returns>
    public async Task<string> GetXmltvEpgAsync(CancellationToken cancellationToken)
    {
        var config = Plugin.Instance.Configuration;
        ApplyClientTimeout(config);

        await _epgLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_cachedEpgXml != null && DateTime.UtcNow - _epgCacheTime < TimeSpan.FromMinutes(config.EpgCacheMinutes))
            {
                _logger.LogDebug("Returning cached XMLTV EPG");
                return _cachedEpgXml;
            }

            _logger.LogInformation("Generating XMLTV EPG");
            string epgXml;
            bool complete;
            bool hasChannels;
            HashSet<int> withProgrammes;
            try
            {
                var fetch = await FetchChannelsAsync(cancellationToken).ConfigureAwait(false);
                if (fetch.Failure != null && TryGetLastGoodEpg(config, out var lastGood))
                {
                    return lastGood;
                }

                // The same after a restart with no guide kept yet, while a provider whose channels
                // are still listed is down: a guide without them makes Jellyfin delete theirs. Not
                // for longer than a kept guide would last, or the other providers' would go stale.
                bool guideMissesListedChannels = _lastGoodEpgXml == null
                    && fetch.Channels.Count > fetch.Answered.Count
                    && DateTime.UtcNow - _createdAt < TimeSpan.FromHours(config.EpgKeepLastHours);
                if (fetch.Failure != null && (fetch.Answered.Count == 0 || guideMissesListedChannels))
                {
                    // An error, not an empty guide: Jellyfin then keeps its own copy.
                    ExceptionDispatchInfo.Capture(fetch.Failure).Throw();
                }

                // Only the providers that answered: asking one that is down for the guide of each
                // of its channels would take the retries and timeouts of every one of them.
                (epgXml, withProgrammes) = await GenerateXmltvAsync(fetch.Answered, config, GetServerBaseUrl(), cancellationToken).ConfigureAwait(false);
                complete = fetch.Failure == null;
                hasChannels = fetch.Channels.Count > 0;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                if (TryGetLastGoodEpg(config, out var lastGood))
                {
                    _logger.LogWarning("Building the EPG failed: {Error}", ex.Message);
                    return lastGood;
                }

                throw;
            }

            // A provider that had programmes in the kept guide and has none now listed its channels
            // but not its guide. One that never had any is not held against the others.
            if (complete && _lastGoodEpgProviders.Any(p => !withProgrammes.Contains(p) && ResolveLiveTvProviders(config).Any(r => r.Index == p))
                && TryGetLastGoodEpg(config, out var fuller))
            {
                return fuller;
            }

            if (epgXml.Contains("<programme ", StringComparison.Ordinal))
            {
                if (complete)
                {
                    _lastGoodEpgProviders = withProgrammes;
                    _lastGoodEpgXml = epgXml;
                    _lastGoodEpgTime = DateTime.UtcNow;
                }
            }
            else if (hasChannels && TryGetLastGoodEpg(config, out var lastGood))
            {
                // The channels came through but not one programme did.
                return lastGood;
            }

            if (complete)
            {
                _cachedEpgXml = epgXml;
                _epgCacheTime = DateTime.UtcNow;
            }

            return epgXml;
        }
        finally
        {
            _epgLock.Release();
        }
    }

    /// <summary>
    /// Renders the M3U from the stored channel snapshot, or returns null when there is nothing
    /// usable to render from (no snapshot yet, an empty one, or a pre-v2 file that predates the
    /// fields rendering needs). Callers fall back to fetching from the provider.
    /// </summary>
    /// <param name="config">The plugin configuration.</param>
    /// <param name="catchupOnly">Whether to emit only catch-up capable channels.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The rendered playlist, or null when the snapshot cannot serve this request.</returns>
    private async Task<string?> TryRenderM3UFromSnapshotAsync(
        PluginConfiguration config,
        bool catchupOnly,
        CancellationToken cancellationToken)
    {
        LiveChannelSnapshot? snapshot;
        try
        {
            snapshot = await LoadChannelSnapshotAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the Live TV channel snapshot; falling back to a provider fetch");
            return null;
        }

        var channels = snapshot?.ToChannels();
        if (channels == null || channels.Count == 0)
        {
            return null;
        }

        // ProviderIndex is positional, so a reordered or replaced provider list would make the
        // stored indices resolve to the wrong credentials. Refuse and fetch fresh instead.
        if (!snapshot!.MatchesProviders(BuildProviderFingerprints(config)))
        {
            _logger.LogInformation(
                "Stored Live TV snapshot references providers that have changed; fetching from the provider instead");
            return null;
        }

        channels = ApplyRenderTimeFilters(channels, config);
        if (channels.Count == 0)
        {
            return null;
        }

        var refreshDue = ShouldRefreshSnapshot(snapshot.CreatedAt, DateTime.UtcNow, config.M3UCacheMinutes);
        var age = DateTime.UtcNow - snapshot.CreatedAt;
        _logger.LogInformation(
            "Serving M3U from the stored channel snapshot ({Count} channels, {AgeMinutes:F0} minutes old, refresh due: {RefreshDue})",
            channels.Count,
            age.TotalMinutes,
            refreshDue);

        // Only when the snapshot has actually aged out. Refreshing on every cold poll would
        // loop forever, because a successful refresh invalidates the cache that made the poll
        // cold in the first place.
        if (refreshDue)
        {
            StartBackgroundChannelRefresh();
        }

        // Reported here too, and not only on the fetch path, because the snapshot is what normally
        // answers these requests: a count that fires on the rare path describes the rare file.
        ReportCredentialExposure(channels, config, catchupOnly);

        return GenerateM3U(channels, config, catchupOnly, GetServerBaseUrl(), snapshot.Categories);
    }

    /// <summary>
    /// Builds an index to identity fingerprint map for the enabled Live TV providers. The
    /// fingerprint is a hash so the snapshot file carries no base URL or username: it is only
    /// used to detect that a stored provider index still means the same provider.
    /// </summary>
    /// <param name="config">The plugin configuration.</param>
    /// <returns>The provider index to fingerprint map.</returns>
    internal static Dictionary<int, string> BuildProviderFingerprints(PluginConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var map = new Dictionary<int, string>();
        foreach (var (index, provider) in ResolveLiveTvProviders(config))
        {
            var material = string.Create(CultureInfo.InvariantCulture, $"{provider.BaseUrl}|{provider.Username}");
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(material));
            map[index] = Convert.ToHexString(hash)[..16].ToLowerInvariant();
        }

        return map;
    }

    /// <summary>
    /// Re-applies the filters that the fetch path applies, so a snapshot taken before a filter
    /// was switched on does not keep serving what the filter now excludes. Matters most for the
    /// adult filter, where the staleness window is not acceptable.
    /// </summary>
    /// <param name="channels">The channels restored from a snapshot.</param>
    /// <param name="config">The plugin configuration.</param>
    /// <returns>The filtered channel list.</returns>
    internal static List<LiveStreamInfo> ApplyRenderTimeFilters(List<LiveStreamInfo> channels, PluginConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(channels);
        ArgumentNullException.ThrowIfNull(config);

        var result = channels;

        if (!config.IncludeAdultChannels)
        {
            result = result.Where(c => !c.IsAdult).ToList();
        }

        // Category filtering is normally decided at fetch time by choosing which categories to
        // request, so a snapshot cannot hold the wrong ones. ExcludeSelected breaks that: it fetches
        // everything and narrows afterwards, so a snapshot taken before a category was excluded
        // still contains it. Re-apply here for the same reason the adult filter is re-applied.
        if (config.LiveChannelMode == LiveChannelSelectionMode.ExcludeSelected)
        {
            result = FilterExcludedCategories(result, config.SelectedLiveCategoryIds);
        }

        // IncludeAll deliberately ignores per-channel exclusions, matching the fetch path.
        if (config.LiveChannelMode != LiveChannelSelectionMode.IncludeAll)
        {
            result = FilterExcludedChannels(result, config.ExcludedLiveStreamIds);
        }

        // The snapshot keeps the Dispatcharr uuid each channel had when it was written. With
        // Dispatcharr Mode switched off since, that uuid must not decide the stream URL or the
        // catch-up attribute: it kept proxy URLs in the playlist until the snapshot file was
        // deleted by hand (BUG-038).
        foreach (var channel in result)
        {
            if (!string.IsNullOrEmpty(channel.DispatcharrUuid)
                && !UsesDispatcharrUrls(config.Providers.ElementAtOrDefault(channel.ProviderIndex)))
            {
                channel.DispatcharrUuid = string.Empty;
            }
        }

        return result;
    }

    /// <summary>
    /// Whether a provider's Live TV channels may use Dispatcharr's own URLs: the same test the
    /// uuid lookup uses before it asks Dispatcharr anything (BUG-038).
    /// </summary>
    /// <param name="provider">The provider, or null.</param>
    /// <returns>True when Dispatcharr Mode is on and set up.</returns>
    internal static bool UsesDispatcharrUrls(ProviderConfig? provider)
        => provider is not null
            && provider.EnableDispatcharrMode
            && !string.IsNullOrEmpty(provider.DispatcharrApiUser);

    /// <summary>
    /// Decides whether a completed fetch may write its snapshot. The fetch happens outside the
    /// snapshot lock and more than one caller can be fetching (the background refresh and the
    /// scheduled sync), so a slow fetch finishing last must not move the stored data backwards.
    /// </summary>
    /// <param name="fetchStartedAtUtc">When this caller started fetching.</param>
    /// <param name="existingCreatedAtUtc">The stored snapshot's timestamp, null when there is none.</param>
    /// <returns>True when this caller's data is not older than what is already stored.</returns>
    internal static bool ShouldWriteSnapshot(DateTime fetchStartedAtUtc, DateTime? existingCreatedAtUtc)
        => existingCreatedAtUtc is null || existingCreatedAtUtc <= fetchStartedAtUtc;

    /// <summary>
    /// Decides whether a snapshot is due for a refresh. A successful refresh calls
    /// <see cref="InvalidateCache"/>, so the next tuner poll finds a cold cache again. Without
    /// this check the cold path would start a refresh on every poll and re-download the whole
    /// catalogue continuously, which is worse than the stall it was meant to fix.
    /// </summary>
    /// <param name="createdAtUtc">When the snapshot was written (default when unknown).</param>
    /// <param name="nowUtc">The current time.</param>
    /// <param name="cacheMinutes">The configured cache window in minutes.</param>
    /// <returns>True when a background refresh should be started.</returns>
    internal static bool ShouldRefreshSnapshot(DateTime createdAtUtc, DateTime nowUtc, int cacheMinutes)
    {
        if (createdAtUtc == default)
        {
            // No usable timestamp: refresh rather than pin the plugin to stale data forever.
            return true;
        }

        var age = nowUtc - createdAtUtc;
        if (age < TimeSpan.Zero)
        {
            // Stamped in the future (clock skew). Treat as fresh; reading it as infinitely
            // stale would reintroduce the refresh-per-poll loop.
            return false;
        }

        return age >= TimeSpan.FromMinutes(Math.Max(cacheMinutes, 1));
    }

    /// <summary>
    /// Claims the right to run a channel refresh. Returns false when one is already running, so
    /// every request arriving during a slow refresh does not kick off another one.
    /// </summary>
    /// <returns>True when the caller now owns the refresh and must call <see cref="EndChannelRefresh"/>.</returns>
    internal bool TryBeginChannelRefresh()
        => Interlocked.CompareExchange(ref _refreshInFlight, 1, 0) == 0;

    /// <summary>
    /// Releases the claim taken by <see cref="TryBeginChannelRefresh"/>. Must run even when the
    /// refresh failed, otherwise no refresh is ever attempted again.
    /// </summary>
    internal void EndChannelRefresh()
        => Interlocked.Exchange(ref _refreshInFlight, 0);

    /// <summary>
    /// Refreshes the channel set behind the current request. Used when output was served from a
    /// stale snapshot: the caller gets an answer immediately and the fresh data lands in the
    /// snapshot for the next request.
    /// </summary>
    private void StartBackgroundChannelRefresh()
    {
        if (!TryBeginChannelRefresh())
        {
            _logger.LogDebug("Live TV channel refresh already running; not starting another");
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await RefreshChannelsAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Nothing awaits this task, so an escaping exception would be unobserved.
                // Serving the previous snapshot is the correct fallback here.
                _logger.LogError(ex, "Background Live TV channel refresh failed; continuing to serve the stored snapshot");
            }
            finally
            {
                EndChannelRefresh();
            }
        });
    }

    /// <summary>
    /// Persists the channel set without computing a delta or invalidating the cache. Used after a
    /// cold generation so the next restart has something to render from: the snapshot was
    /// previously only ever written by a library sync, which a Live-TV-only user never runs.
    /// </summary>
    /// <param name="channels">The channels just fetched.</param>
    /// <param name="categoryNames">The category names just fetched.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="fetchStartedAt">When the fetch began. A snapshot stored since then is newer and is kept.</param>
    /// <returns>A task that completes when the snapshot has been written.</returns>
    private async Task PersistSnapshotAsync(
        List<LiveStreamInfo> channels,
        IReadOnlyDictionary<int, string> categoryNames,
        CancellationToken cancellationToken,
        DateTime? fetchStartedAt = null)
    {
        await _snapshotLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (fetchStartedAt is { } startedAt)
            {
                var existing = await LoadChannelSnapshotAsync(cancellationToken).ConfigureAwait(false);
                if (!ShouldWriteSnapshot(startedAt, existing?.CreatedAt))
                {
                    return;
                }
            }

            await SaveChannelSnapshotAsync(
                LiveChannelSnapshot.FromChannels(
                    channels,
                    categoryNames,
                    BuildProviderFingerprints(Plugin.Instance.Configuration)),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Best effort: failing to cache must not fail the request that just succeeded.
            _logger.LogWarning(ex, "Could not persist the Live TV channel snapshot");
        }
        finally
        {
            _snapshotLock.Release();
        }
    }

    /// <summary>
    /// Drops the rendered playlists when a provider's Dispatcharr settings changed since they were
    /// built. Saving the settings does not touch this cache, so after switching Dispatcharr Mode off
    /// the cached playlist kept proxy URLs until it expired (BUG-038, CodeRabbit). The API user
    /// counts too. Channel uuids belong to the Dispatcharr instance, not the account, so the
    /// stored snapshot stays valid as long as the base URL does. Called under <c>_m3uLock</c>.
    /// </summary>
    /// <param name="config">The current configuration.</param>
    private void DropPlaylistsBuiltForOtherDispatcharrSettings(PluginConfiguration config)
    {
        var state = string.Join(
            '|',
            config.Providers.Select(p => UsesDispatcharrUrls(p) ? p.EffectiveDispatcharrBaseUrl + "|" + p.DispatcharrApiUser : "-"));
        if (_playlistsDispatcharrState is not null && !string.Equals(_playlistsDispatcharrState, state, StringComparison.Ordinal))
        {
            _cachedM3U = null;
            _cachedCatchupM3U = null;
            _m3uCacheTime = DateTime.MinValue;
            _catchupCacheTime = DateTime.MinValue;
            _logger.LogInformation("Dispatcharr settings changed; rebuilding the Live TV playlists");
        }

        _playlistsDispatcharrState = state;
    }

    /// <summary>
    /// Invalidates the M3U and EPG caches.
    /// </summary>
    public void InvalidateCache()
    {
        _cachedM3U = null;
        _cachedCatchupM3U = null;
        _cachedEpgXml = null;
        _m3uCacheTime = DateTime.MinValue;
        _catchupCacheTime = DateTime.MinValue;
        _epgCacheTime = DateTime.MinValue;
        _logger.LogInformation("Live TV cache invalidated");
    }

    /// <summary>
    /// Refreshes the Live TV channel set: fetches the current channels, computes a delta
    /// against the previously persisted snapshot, persists the new snapshot, and invalidates
    /// the M3U/EPG cache so the next tuner poll sees the fresh data.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The delta between the previous and current channel set.</returns>
    public async Task<LiveChannelDelta> RefreshChannelsAsync(CancellationToken cancellationToken)
    {
        var fetchStartedAt = DateTime.UtcNow;
        var fetch = await FetchChannelsAsync(cancellationToken).ConfigureAwait(false);
        if (fetch.Failure != null)
        {
            // This result is stored, and the delta would report the missing channels as removed.
            ExceptionDispatchInfo.Capture(fetch.Failure).Throw();
        }

        var channels = fetch.Channels;

        // Persisted alongside the channels so group titles survive a restart without a second
        // round trip to the provider.
        var categoryNames = await GetCategoryNameMapAsync(cancellationToken).ConfigureAwait(false);

        await _snapshotLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var previous = await LoadChannelSnapshotAsync(cancellationToken).ConfigureAwait(false);
            var delta = LiveChannelSnapshot.ComputeDelta(previous, channels);

            if (ShouldWriteSnapshot(fetchStartedAt, previous?.CreatedAt))
            {
                var next = LiveChannelSnapshot.FromChannels(
                    channels,
                    categoryNames,
                    BuildProviderFingerprints(Plugin.Instance.Configuration));
                await SaveChannelSnapshotAsync(next, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                // A fresher snapshot landed while this fetch was running. Keep it and report the
                // delta we computed rather than moving the stored data backwards.
                _logger.LogInformation(
                    "A newer Live TV snapshot was written while this refresh was fetching; keeping the newer one");
            }

            _logger.LogInformation(
                "Live TV refresh: {Total} channels ({Added} added, {Updated} updated, {Removed} removed, {Unchanged} unchanged)",
                delta.TotalChannels,
                delta.AddedCount,
                delta.UpdatedCount,
                delta.RemovedCount,
                delta.UnchangedCount);

            // Force the next tuner poll to pick up the fresh channel set.
            InvalidateCache();

            return delta;
        }
        finally
        {
            _snapshotLock.Release();
        }
    }

    /// <summary>
    /// Gets the server base URL used to build channel-logo proxy links. Channel images are
    /// fetched server-side, so the loopback/LAN URL is sufficient and is stable across requests
    /// (keeping the cached M3U/EPG coherent). Returns an empty string if it cannot be resolved.
    /// </summary>
    private string GetServerBaseUrl()
    {
        try
        {
            return _appHost.GetApiUrlForLocalAccess(System.Net.IPAddress.Loopback, false) ?? string.Empty;
        }
        catch (System.Exception ex)
        {
            _logger.LogDebug(ex, "Could not resolve server base URL for channel logo proxy");
            return string.Empty;
        }
    }

    private string GetChannelSnapshotPath() =>
        Path.Combine(_appPaths.DataPath, "xtream-library", "live-tv-channels.json");

    private async Task<LiveChannelSnapshot?> LoadChannelSnapshotAsync(CancellationToken cancellationToken)
    {
        var path = GetChannelSnapshotPath();
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var json = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
            return JsonConvert.DeserializeObject<LiveChannelSnapshot>(json);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read Live TV channel snapshot at {Path} - treating as missing", path);
            return null;
        }
    }

    private async Task SaveChannelSnapshotAsync(LiveChannelSnapshot snapshot, CancellationToken cancellationToken)
    {
        var path = GetChannelSnapshotPath();
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var json = JsonConvert.SerializeObject(snapshot, Newtonsoft.Json.Formatting.Indented);
        var tempPath = path + ".tmp";
        await File.WriteAllTextAsync(tempPath, json, cancellationToken).ConfigureAwait(false);
        File.Move(tempPath, path, overwrite: true);
    }

    /// <summary>
    /// Builds a map of Live TV category id to category name for channel grouping
    /// (M3U <c>group-title</c> / native tuner <c>ChannelGroup</c>). Best-effort: any
    /// failure returns an empty map so channel output is never blocked.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A dictionary mapping category id to category name (empty on failure).</returns>
    internal async Task<Dictionary<int, string>> GetCategoryNameMapAsync(CancellationToken cancellationToken)
    {
        var config = Plugin.Instance.Configuration;
        ApplyClientTimeout(config);
        var liveTvProviders = ResolveLiveTvProviders(config).ToList();
        if (liveTvProviders.Count != 1)
        {
            return new Dictionary<int, string>();
        }

        try
        {
            var connectionInfo = Plugin.Instance.GetCreds(liveTvProviders[0].Index);
            var categories = await _client.GetLiveCategoryAsync(connectionInfo, cancellationToken).ConfigureAwait(false);
            var map = new Dictionary<int, string>(categories.Count);
            foreach (var category in categories)
            {
                // Last-wins on duplicate ids.
                map[category.CategoryId] = category.CategoryName;
            }

            return map;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to fetch Live TV categories for channel grouping; channels will be ungrouped");
            return new Dictionary<int, string>();
        }
    }

    /// <summary>
    /// The catch-up capable channels, preferring the stored snapshot over asking the provider
    /// (GitHub #108).
    /// <para>
    /// Browsing hits this on every screen, and a provider fetch per screen is not something a
    /// browse can afford. The snapshot is the same one the M3U path already trusts, including its
    /// provider fingerprint check: <c>ProviderIndex</c> is positional, so a reordered provider list
    /// would otherwise build catch-up URLs with another provider's credentials.
    /// </para>
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Channels the provider keeps an archive for.</returns>
    internal async Task<IReadOnlyList<LiveStreamInfo>> GetCatchupCapableChannelsAsync(CancellationToken cancellationToken)
    {
        var config = Plugin.Instance.Configuration;

        List<LiveStreamInfo>? channels = null;
        try
        {
            var snapshot = await LoadChannelSnapshotAsync(cancellationToken).ConfigureAwait(false);
            var stored = snapshot?.ToChannels();
            if (stored is { Count: > 0 } && snapshot!.MatchesProviders(BuildProviderFingerprints(config)))
            {
                channels = ApplyRenderTimeFilters(stored, config);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the Live TV channel snapshot for catch-up; asking the provider");
        }

        channels ??= await GetFilteredChannelsAsync(cancellationToken).ConfigureAwait(false);
        return CatchupPlanner.CatchupChannels(channels);
    }

    /// <summary>
    /// Gets the Live TV channels of every provider. When one provider fails, its last known
    /// channels stand in for it; see <see cref="FetchChannelsAsync"/>.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The channels.</returns>
    internal async Task<List<LiveStreamInfo>> GetFilteredChannelsAsync(CancellationToken cancellationToken) =>
        (await FetchChannelsAsync(cancellationToken).ConfigureAwait(false)).Channels;

    /// <summary>
    /// Asks each provider for its channels. A provider that fails does not take the others down:
    /// its last known channels are used. Jellyfin deletes every channel a tuner stops listing,
    /// with its programmes, so leaving them out for the length of an outage is not harmless.
    /// Only when there is nothing to list at all is the failure thrown.
    /// </summary>
    private async Task<ChannelFetch> FetchChannelsAsync(CancellationToken cancellationToken)
    {
        var config = Plugin.Instance.Configuration;
        ApplyClientTimeout(config);
        var liveTvProviders = ResolveLiveTvProviders(config).ToList();
        var allChannels = new List<LiveStreamInfo>();
        var answered = new List<LiveStreamInfo>();
        var failures = new List<Exception>();

        foreach (var provider in liveTvProviders)
        {
            var key = string.Create(CultureInfo.InvariantCulture, $"{provider.Index}|{provider.Provider.BaseUrl}|{provider.Provider.Username}");
            try
            {
                var connectionInfo = Plugin.Instance.GetCreds(provider.Index);
                var providerChannels = await GetFilteredChannelsForProviderAsync(config, connectionInfo, provider.Index, cancellationToken).ConfigureAwait(false);
                await StampDispatcharrUuidsAsync(provider.Provider, providerChannels, cancellationToken).ConfigureAwait(false);
                _lastGoodChannels[key] = (DateTime.UtcNow, SelectionKey(config), providerChannels);
                allChannels.AddRange(providerChannels);
                answered.AddRange(providerChannels);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                failures.Add(ex);
                var known = await GetLastKnownChannelsAsync(key, provider.Index, config, cancellationToken).ConfigureAwait(false);
                allChannels.AddRange(known);
                _logger.LogWarning(
                    "Live TV provider {Provider} failed ({Error}); using its {Count} last known channels",
                    provider.Provider.Name,
                    ex.Message,
                    known.Count);
            }
        }

        if (failures.Count > 0 && allChannels.Count == 0)
        {
            ExceptionDispatchInfo.Capture(failures[0]).Throw();
        }

        _logger.LogInformation("Fetched {Count} Live TV channels from {ProviderCount} provider(s)", allChannels.Count, liveTvProviders.Count);
        return new ChannelFetch(allChannels, answered, failures.FirstOrDefault());
    }

    private static string SelectionKey(PluginConfiguration config)
        => config.LiveChannelMode + "|" + string.Join(',', config.SelectedLiveCategoryIds ?? []);

    /// <summary>
    /// In Custom mode the categories are chosen by what is asked for, so channels kept from before
    /// the choice changed still hold the ones that were dropped. A channel without a category stays.
    /// </summary>
    private static List<LiveStreamInfo> KeepSelectedCategories(List<LiveStreamInfo> channels, PluginConfiguration config)
    {
        if (config.LiveChannelMode != LiveChannelSelectionMode.Custom)
        {
            return channels;
        }

        var selected = new HashSet<int>(config.SelectedLiveCategoryIds ?? []);
        return channels
            .Where(c => (c.CategoryId is null && c.CategoryIds is not { Length: > 0 }) || IsInExcludedCategory(c, selected))
            .ToList();
    }

    /// <summary>
    /// The channels a provider had when it last answered: from memory, or after a restart from
    /// the stored snapshot. Not older than <see cref="_lastKnownMaxAge"/>, so an account that is
    /// gone for good does not keep its channels forever.
    /// </summary>
    private async Task<List<LiveStreamInfo>> GetLastKnownChannelsAsync(string key, int providerIndex, PluginConfiguration config, CancellationToken cancellationToken)
    {
        if (_lastGoodChannels.TryGetValue(key, out var stored))
        {
            return DateTime.UtcNow - stored.Time < _lastKnownMaxAge
                ? ApplyRenderTimeFilters(
                    string.Equals(stored.Selection, SelectionKey(config), StringComparison.Ordinal) ? stored.Channels : KeepSelectedCategories(stored.Channels, config),
                    config)
                : new List<LiveStreamInfo>();
        }

        try
        {
            var snapshot = await LoadChannelSnapshotAsync(cancellationToken).ConfigureAwait(false);
            if (snapshot != null
                && DateTime.UtcNow - snapshot.CreatedAt < _lastKnownMaxAge
                && snapshot.ToChannels() is { } known
                && snapshot.MatchesProviders(BuildProviderFingerprints(config)))
            {
                return ApplyRenderTimeFilters(KeepSelectedCategories(known.Where(c => c.ProviderIndex == providerIndex).ToList(), config), config);
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not read the stored Live TV channels");
        }

        return new List<LiveStreamInfo>();
    }

    /// <summary>
    /// Gets the channels and their category names for the native tuner, and stores them when
    /// every provider answered, so they are there after a restart during an outage.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The channels and the category names by id.</returns>
    internal async Task<(List<LiveStreamInfo> Channels, Dictionary<int, string> CategoryNames)> GetTunerChannelsAsync(CancellationToken cancellationToken)
    {
        var startedAt = DateTime.UtcNow;
        var fetch = await FetchChannelsAsync(cancellationToken).ConfigureAwait(false);
        var categoryNames = await GetCategoryNameMapAsync(cancellationToken).ConfigureAwait(false);
        if (fetch.Failure == null && fetch.Channels.Count > 0)
        {
            await PersistSnapshotAsync(fetch.Channels, categoryNames, cancellationToken, startedAt).ConfigureAwait(false);
        }

        return (fetch.Channels, categoryNames);
    }

    private bool TryGetLastGoodEpg(PluginConfiguration config, out string epgXml)
    {
        epgXml = _lastGoodEpgXml ?? string.Empty;
        if (epgXml.Length == 0 || DateTime.UtcNow - _lastGoodEpgTime >= TimeSpan.FromHours(config.EpgKeepLastHours))
        {
            return false;
        }

        _logger.LogWarning("The provider's guide is not available; keeping the one from {Time:u}", _lastGoodEpgTime);
        return true;
    }

    /// <summary>
    /// Asks Dispatcharr which of its channels these are, and records the uuid on each one it can
    /// answer for (GitHub #113).
    /// <para>
    /// One call per provider, not per channel. Anything unmatched keeps an empty uuid and falls
    /// back to the Xtream URL, which works but carries the provider password, so the count of
    /// those is reported when the playlist is rendered.
    /// </para>
    /// </summary>
    /// <param name="provider">The provider whose channels these are.</param>
    /// <param name="channels">Channels to stamp, modified in place.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    private async Task StampDispatcharrUuidsAsync(
        ProviderConfig provider,
        List<LiveStreamInfo> channels,
        CancellationToken cancellationToken)
    {
        // Same guard the sync path uses: the flag alone is not enough, a blank API user means
        // Dispatcharr was never actually set up and every call would just fail. The channel
        // objects can come from a cache filled while it was on, so clear what they carry: a uuid
        // left behind kept proxy URLs after the mode was switched off (BUG-038).
        if (!UsesDispatcharrUrls(provider) || channels.Count == 0)
        {
            foreach (var channel in channels)
            {
                channel.DispatcharrUuid = string.Empty;
            }

            return;
        }

        _dispatcharrClient.Configure(provider.DispatcharrApiUser, provider.DispatcharrApiPass);
        var listing = await _dispatcharrClient
            .GetChannelsAsync(provider.EffectiveDispatcharrBaseUrl, cancellationToken)
            .ConfigureAwait(false);

        var map = DispatcharrChannelMap.Build(listing);
        if (map.Count == 0)
        {
            _logger.LogInformation(
                "Dispatcharr returned no channel uuids, so Live TV URLs will carry credentials as before");
            return;
        }

        // Only this answer's uuids count: a channel Dispatcharr no longer lists loses its old one.
        // An empty answer above changes nothing, so a passing Dispatcharr hiccup keeps the URLs.
        int matched = 0;
        foreach (var channel in channels)
        {
            if (map.TryGetValue(channel.StreamId, out var uuid))
            {
                channel.DispatcharrUuid = uuid;
                matched++;
            }
            else
            {
                channel.DispatcharrUuid = string.Empty;
            }
        }

        _logger.LogInformation(
            "Dispatcharr matched {Matched} of {Total} Live TV channels; the rest keep the credentialed URL",
            matched,
            channels.Count);

        StampDispatcharrStats(listing, channels);
    }

    /// <summary>
    /// Gives each channel that has none the stream stats Dispatcharr's proxy recorded, so the
    /// native tuner can describe the stream itself and Jellyfin skips its probe: a fixed 3 s wait
    /// plus the probe, and Dispatcharr tearing the channel down between probe and playback
    /// (homelab-ops #550).
    /// <para>
    /// The tuner only uses them with Stream Format TS; see CreateMediaSourceInfo.
    /// </para>
    /// </summary>
    /// <param name="listing">Dispatcharr's channel listing.</param>
    /// <param name="channels">Channels to stamp, modified in place.</param>
    internal void StampDispatcharrStats(IEnumerable<DispatcharrChannel>? listing, List<LiveStreamInfo> channels)
    {
        var stats = DispatcharrChannelMap.BuildStats(listing);
        int stamped = 0;
        foreach (var channel in channels)
        {
            if (channel.StreamStats?.VideoCodec == null && stats.TryGetValue(channel.StreamId, out var found))
            {
                channel.StreamStats = found;
                stamped++;
            }
        }

        _logger.LogInformation(
            "Dispatcharr had stream stats for {Stamped} of {Total} Live TV channels",
            stamped,
            channels.Count);
    }

    private async Task<List<LiveStreamInfo>> GetFilteredChannelsForProviderAsync(
        PluginConfiguration config,
        ConnectionInfo connectionInfo,
        int providerIndex,
        CancellationToken cancellationToken)
    {
        List<LiveStreamInfo> providerChannels;

        var strategy = ChooseCategoryFetchStrategy(config.LiveChannelMode, config.SelectedLiveCategoryIds.Length);
        if (strategy == CategoryFetchStrategy.AllFromProvider)
        {
            providerChannels = await _client.GetAllLiveStreamsAsync(connectionInfo, cancellationToken).ConfigureAwait(false);
        }
        else if (strategy == CategoryFetchStrategy.None)
        {
            // Custom mode + nothing selected = sync nothing. Headline fix vs pre-v1.35,
            // where this branch returned every channel from the provider.
            providerChannels = new List<LiveStreamInfo>();
        }
        else
        {
            providerChannels = new List<LiveStreamInfo>();
            using var semaphore = new SemaphoreSlim(config.EpgParallelism);
            var tasks = config.SelectedLiveCategoryIds.Select(async categoryId =>
            {
                await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    var categoryChannels = await _client.GetLiveStreamsByCategoryAsync(connectionInfo, categoryId, cancellationToken).ConfigureAwait(false);
                    return categoryChannels;
                }
                finally
                {
                    semaphore.Release();
                }
            });

            var results = await Task.WhenAll(tasks).ConfigureAwait(false);
            foreach (var result in results)
            {
                providerChannels.AddRange(result);
            }

            // Remove duplicates by StreamId within each provider while allowing the same id across providers.
            providerChannels = providerChannels.GroupBy(c => c.StreamId).Select(g => g.First()).ToList();
        }

        // Filter adult channels
        if (!config.IncludeAdultChannels)
        {
            providerChannels = providerChannels.Where(c => !c.IsAdult).ToList();
        }

        // ExcludeSelected fetched the whole catalogue above, so the category filter happens here
        // rather than by choosing what to request. No-op in the other two modes.
        if (config.LiveChannelMode == LiveChannelSelectionMode.ExcludeSelected)
        {
            providerChannels = FilterExcludedCategories(providerChannels, config.SelectedLiveCategoryIds);
        }

        // Apply per-channel exclusions in both selective modes (IncludeAll deliberately ignores
        // them: it is the "everything, no exceptions" mode).
        if (config.LiveChannelMode != LiveChannelSelectionMode.IncludeAll)
        {
            providerChannels = FilterExcludedChannels(providerChannels, config.ExcludedLiveStreamIds);
        }

        // Apply channel overrides
        var overrides = ChannelOverrideParser.Parse(config.ChannelOverrides);
        foreach (var channel in providerChannels)
        {
            channel.ProviderIndex = providerIndex;
            if (overrides.TryGetValue(channel.StreamId, out var channelOverride))
            {
                ChannelOverrideParser.ApplyOverride(channel, channelOverride);
            }
        }

        return providerChannels;
    }

    /// <summary>
    /// Picks the fetch strategy from selection mode + selected-category count.
    /// Internal for unit testing.
    /// </summary>
    /// <param name="mode">The configured <see cref="LiveChannelSelectionMode"/>.</param>
    /// <param name="selectedCategoryCount">Number of entries in <c>SelectedLiveCategoryIds</c>.</param>
    /// <returns>The strategy <see cref="GetFilteredChannelsAsync"/> should take.</returns>
    internal static CategoryFetchStrategy ChooseCategoryFetchStrategy(LiveChannelSelectionMode mode, int selectedCategoryCount)
    {
        if (mode == LiveChannelSelectionMode.IncludeAll)
        {
            return CategoryFetchStrategy.AllFromProvider;
        }

        // ExcludeSelected fetches the whole catalogue and drops the excluded categories afterwards,
        // so that categories the provider adds later are picked up on their own. It must not fall
        // through to the count check below: that branch fetches *by* SelectedLiveCategoryIds, which
        // in this mode would return exactly the categories the user asked to be rid of.
        if (mode == LiveChannelSelectionMode.ExcludeSelected)
        {
            return CategoryFetchStrategy.AllFromProvider;
        }

        return selectedCategoryCount == 0
            ? CategoryFetchStrategy.None
            : CategoryFetchStrategy.BySelectedCategories;
    }

    /// <summary>
    /// Removes channels belonging to any of <paramref name="excludedCategoryIds"/>. Used only in
    /// <see cref="LiveChannelSelectionMode.ExcludeSelected"/> mode, where the whole catalogue is
    /// fetched and narrowed here instead of by asking the provider for specific categories.
    /// </summary>
    /// <param name="channels">Source list of channels.</param>
    /// <param name="excludedCategoryIds">Category IDs to exclude. Null or empty returns the list unchanged,
    /// because excluding nothing excludes nothing (GitHub #76 semantics).</param>
    /// <returns>Filtered list of channels.</returns>
    internal static List<LiveStreamInfo> FilterExcludedCategories(List<LiveStreamInfo> channels, int[]? excludedCategoryIds)
    {
        if (excludedCategoryIds == null || excludedCategoryIds.Length == 0)
        {
            return channels;
        }

        var excluded = new HashSet<int>(excludedCategoryIds);
        return channels.Where(c => !IsInExcludedCategory(c, excluded)).ToList();
    }

    /// <summary>
    /// True when any category the channel belongs to is excluded.
    /// <para>
    /// Membership is the union of the scalar primary category and the <c>category_ids</c> array,
    /// because Include mode fetches per category and so pulls in a channel reachable through *any*
    /// of its categories. Matching that union keeps Exclude the exact complement of Include on
    /// providers that put one channel in several categories. A channel the provider gives no
    /// category at all is kept: it is not in the exclusion list.
    /// </para>
    /// </summary>
    private static bool IsInExcludedCategory(LiveStreamInfo channel, HashSet<int> excluded)
    {
        if (channel.CategoryId.HasValue && excluded.Contains(channel.CategoryId.Value))
        {
            return true;
        }

        if (channel.CategoryIds != null)
        {
            foreach (var categoryId in channel.CategoryIds)
            {
                if (excluded.Contains(categoryId))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Removes channels whose stream IDs appear in <paramref name="excludedStreamIds"/>.
    /// Public for unit testing; safe to call with empty/null exclusion lists.
    /// </summary>
    /// <param name="channels">Source list of channels.</param>
    /// <param name="excludedStreamIds">Stream IDs to exclude. Null or empty returns the list unchanged.</param>
    /// <returns>Filtered list of channels.</returns>
    internal static List<LiveStreamInfo> FilterExcludedChannels(List<LiveStreamInfo> channels, int[]? excludedStreamIds)
    {
        if (excludedStreamIds == null || excludedStreamIds.Length == 0)
        {
            return channels;
        }

        var excluded = new HashSet<int>(excludedStreamIds);
        return channels.Where(c => !excluded.Contains(c.StreamId)).ToList();
    }

    internal static string GenerateM3U(List<LiveStreamInfo> channels, PluginConfiguration config, bool catchupOnly, string baseUrl, IReadOnlyDictionary<int, string> categoryNames)
    {
        var sb = new StringBuilder();
        sb.AppendLine("#EXTM3U");

        var filteredChannels = SelectPlaylistChannels(channels, catchupOnly);

        int stride = ChannelNumbering.ComputeStride(filteredChannels);
        bool numberByCategory = config.LiveTvNumberByCategory;

        foreach (var channel in filteredChannels.OrderBy(c => ChannelNumbering.Resolve(c, stride, numberByCategory)))
        {
            var cleanName = ChannelNameCleaner.CleanChannelName(
                channel.Name,
                config.ChannelRemoveTerms,
                config.EnableChannelNameCleaning);

            var epgId = !string.IsNullOrEmpty(channel.EpgChannelId) ? channel.EpgChannelId : channel.StreamId.ToString(CultureInfo.InvariantCulture);

            var extinf = new StringBuilder();
            extinf.Append("#EXTINF:-1");
            extinf.Append(CultureInfo.InvariantCulture, $" tvg-id=\"{EscapeAttribute(epgId)}\"");
            extinf.Append(CultureInfo.InvariantCulture, $" tvg-name=\"{EscapeAttribute(cleanName)}\"");
            extinf.Append(CultureInfo.InvariantCulture, $" tvg-chno=\"{ChannelNumbering.Resolve(channel, stride, numberByCategory)}\"");

            var logoUrl = ChannelLogoResolver.ResolveDisplayUrl(channel.StreamIcon, channel.StreamId, baseUrl);
            if (!string.IsNullOrEmpty(logoUrl))
            {
                extinf.Append(CultureInfo.InvariantCulture, $" tvg-logo=\"{EscapeAttribute(logoUrl)}\"");
            }

            // Group channels by their Xtream category so Jellyfin can show category groups.
            if (channel.CategoryId is int catId
                && categoryNames.TryGetValue(catId, out var categoryName)
                && !string.IsNullOrEmpty(categoryName))
            {
                extinf.Append(CultureInfo.InvariantCulture, $" group-title=\"{EscapeAttribute(categoryName)}\"");
            }

            // GitHub #112. Kodi's PVR IPTV Simple Client and several other M3U players read this to
            // file a channel under Radio instead of TV. Emitted only for a stream_type the provider
            // is known to use for radio, never guessed: stream_type is also where providers put
            // their own bookkeeping, and a mislabelled television channel is harder to find than a
            // radio station sitting in the TV list.
            if (LiveStreamKind.IsRadio(channel.StreamType))
            {
                extinf.Append(" radio=\"true\"");
            }

            // Add catch-up attributes if enabled and channel supports it. All three go together:
            // catchup="default" without a source tells the client to build the URL itself from the
            // stream URL, which is the Dispatcharr proxy form and has no archive behind it, so
            // advertising catch-up we cannot supply a template for is worse than staying quiet.
            if (config.EnableCatchup && channel.TvArchive && channel.TvArchiveDuration > 0
                && ShouldEmitCatchupSource(config, channel))
            {
                var catchupDays = CatchupPlanner.DayCount(config.CatchupDays, channel.TvArchiveDuration);
                extinf.Append(" catchup=\"default\"");
                extinf.Append(CultureInfo.InvariantCulture, $" catchup-days=\"{catchupDays}\"");

                // Build catch-up source URL
                var catchupSource = BuildCatchupUrl(config, channel);
                extinf.Append(CultureInfo.InvariantCulture, $" catchup-source=\"{EscapeAttribute(catchupSource)}\"");
            }

            extinf.Append(CultureInfo.InvariantCulture, $",{SingleLine(cleanName)}");

            sb.AppendLine(extinf.ToString());

            // Stream URL
            var streamUrl = BuildStreamUrl(config, channel);
            sb.AppendLine(streamUrl);
        }

        return sb.ToString();
    }

    /// <summary>
    /// Says how much of the playlist still carries the provider password (GitHub #113).
    /// <para>
    /// Logged rather than left silent because the whole point of routing through Dispatcharr is
    /// that these URLs stop being credentials, and a configuration where that quietly does not
    /// happen looks identical from the outside to one where it does.
    /// </para>
    /// </summary>
    /// <param name="channels">The channels behind the playlist, before the catch-up filter.</param>
    /// <param name="config">Plugin configuration.</param>
    /// <param name="catchupOnly">Whether this is the catch-up playlist.</param>
    private void ReportCredentialExposure(List<LiveStreamInfo> channels, PluginConfiguration config, bool catchupOnly)
    {
        // Counted against what was actually written, not the channel list it came from, because
        // Catchup.m3u renders a subset and a figure covering the rest would not describe any file.
        var rendered = SelectPlaylistChannels(channels, catchupOnly);
        if (rendered.Count == 0)
        {
            return;
        }

        int exposed = CountCredentialBearingChannels(rendered);
        int viaCatchup = CountCredentialedCatchupChannels(config, rendered);

        if (exposed == 0 && viaCatchup == 0)
        {
            _logger.LogInformation(
                "Live TV playlist built entirely from Dispatcharr proxy URLs; it carries no provider credentials");
            return;
        }

        if (exposed > 0)
        {
            _logger.LogInformation(
                "Live TV playlist: {Exposed} of {Total} channels have no Dispatcharr match, so those lines carry the provider username and password. This playlist is served without a Jellyfin login.",
                exposed,
                rendered.Count);
        }

        // Reported apart from the figure above because it is a different cause with a different
        // remedy: these lines had their credentials removed and were given them back by a setting.
        if (viaCatchup > 0)
        {
            _logger.LogInformation(
                "Live TV playlist: {Exposed} of {Total} channels carry the provider username and password in their catch-up template, because {Setting} is on. Dispatcharr has no credential-free catch-up URL to use instead (GitHub #115); turning the setting off drops the attribute from those lines.",
                viaCatchup,
                rendered.Count,
                nameof(PluginConfiguration.EmitCredentialedCatchupSource));
        }
    }

    /// <summary>
    /// The channels a playlist actually renders, which is all of them except on Catchup.m3u.
    /// </summary>
    /// <param name="channels">The channels to render from.</param>
    /// <param name="catchupOnly">Whether this is the catch-up playlist.</param>
    /// <returns>The channels that will appear in the file.</returns>
    internal static List<LiveStreamInfo> SelectPlaylistChannels(List<LiveStreamInfo> channels, bool catchupOnly)
        => catchupOnly
            ? channels.Where(c => c.TvArchive && c.TvArchiveDuration > 0).ToList()
            : channels;

    /// <summary>
    /// Counts the channels whose stream URL still has credentials in it, meaning the ones
    /// Dispatcharr could not be matched to (GitHub #113).
    /// </summary>
    /// <param name="channels">The channels that were rendered.</param>
    /// <returns>How many carry credentials.</returns>
    internal static int CountCredentialBearingChannels(IEnumerable<LiveStreamInfo> channels)
        => channels?.Count(c => string.IsNullOrEmpty(c.DispatcharrUuid)) ?? 0;

    /// <summary>
    /// Whether this channel's catch-up template may go into the playlist (GitHub #115).
    /// </summary>
    /// <param name="config">Plugin configuration.</param>
    /// <param name="channel">The channel being rendered.</param>
    /// <returns><c>true</c> to write the attribute.</returns>
    internal static bool ShouldEmitCatchupSource(PluginConfiguration config, LiveStreamInfo channel)
    {
        // The user asked for it knowing what it costs, so nothing here overrides that.
        if (config.EmitCredentialedCatchupSource)
        {
            return true;
        }

        // A channel Dispatcharr could not be matched to kept its Xtream stream URL in #113, so
        // that line already carries the password. Dropping its catch-up as well would take a
        // working feature away and remove nothing, and with Dispatcharr off it is every channel,
        // which is how this stays a no-op for everyone not using it.
        return string.IsNullOrEmpty(channel.DispatcharrUuid);
    }

    /// <summary>
    /// Counts the lines the setting put credentials back into: channels Dispatcharr matched, whose
    /// stream URL is therefore credential free, and whose catch-up template is not (GitHub #115).
    /// </summary>
    /// <param name="config">Plugin configuration.</param>
    /// <param name="channels">The channels that were rendered.</param>
    /// <returns>How many carry credentials only because of the opt-in.</returns>
    internal static int CountCredentialedCatchupChannels(PluginConfiguration config, IEnumerable<LiveStreamInfo> channels)
    {
        if (channels == null || !config.EnableCatchup || !config.EmitCredentialedCatchupSource)
        {
            return 0;
        }

        return channels.Count(c =>
            c.TvArchive && c.TvArchiveDuration > 0 && !string.IsNullOrEmpty(c.DispatcharrUuid));
    }

    internal static string BuildStreamUrl(PluginConfiguration config, LiveStreamInfo channel)
    {
        // GitHub #113. These playlists are served without a Jellyfin login, by design, so every
        // credential in one is handed to whoever fetches it. When Dispatcharr has told us its own
        // uuid for this channel there is a URL that needs no credentials at all, and it is
        // strictly better than restricting who may read the ones that do.
        //
        // Deliberately EffectiveDispatcharrBaseUrl and not the Xtream base: they are the same host
        // in most setups and different ones in exactly the setup DispatcharrBaseUrl exists for
        // (GitHub #83).
        if (!string.IsNullOrEmpty(channel.DispatcharrUuid))
        {
            var dispatcharrBase = ResolveDispatcharrBaseUrl(config, channel.ProviderIndex);
            if (!string.IsNullOrEmpty(dispatcharrBase))
            {
                return DispatcharrChannelMap.BuildProxyStreamUrl(dispatcharrBase, channel.DispatcharrUuid);
            }
        }

        var (baseUrl, username, password) = ResolveLiveTvProvider(config, channel.ProviderIndex);
        var extension = string.Equals(config.LiveTvOutputFormat, "ts", StringComparison.OrdinalIgnoreCase) ? "ts" : "m3u8";
        return string.Create(CultureInfo.InvariantCulture, $"{baseUrl}/live/{username}/{password}/{channel.StreamId}.{extension}");
    }

    /// <summary>
    /// Dispatcharr's base URL for one provider, which is not always the Xtream one (GitHub #83).
    /// </summary>
    /// <param name="config">Plugin configuration.</param>
    /// <param name="providerIndex">Index into the configured providers.</param>
    /// <returns>The base URL, or empty when this provider has no Dispatcharr.</returns>
    internal static string ResolveDispatcharrBaseUrl(PluginConfiguration config, int providerIndex = 0)
    {
        var p = config.Providers.ElementAtOrDefault(providerIndex) ?? config.Providers.FirstOrDefault();

        // Empty with Dispatcharr Mode off, so a uuid still cached somewhere falls back to the
        // Xtream URL instead of {xtream}/proxy/ts/stream/{uuid} (BUG-038).
        return UsesDispatcharrUrls(p) ? p!.EffectiveDispatcharrBaseUrl : string.Empty;
    }

    private static string BuildCatchupUrl(PluginConfiguration config, LiveStreamInfo channel)
    {
        // The template external IPTV clients fill in themselves. {duration} is whole minutes, not
        // seconds as the comment here used to say. Shares one definition with the URL the plugin
        // plays itself, so the two cannot drift apart against the same provider (GitHub #108).
        var (baseUrl, username, password) = ResolveLiveTvProvider(config, channel.ProviderIndex);
        return CatchupUrlBuilder.BuildTemplate(baseUrl, username, password, channel.StreamId);
    }

    // Resolves credentials for the Live TV provider. Reads Providers[0] when populated
    // (the multi-provider data model since v1.32), falling back to the legacy single-provider
    // fields for any pre-migration config still in flight. See BUG-008 in BUGS.md.
    internal static (string BaseUrl, string Username, string Password) ResolveLiveTvProvider(PluginConfiguration config, int providerIndex = 0)
    {
        var p = config.Providers.ElementAtOrDefault(providerIndex) ?? config.Providers.FirstOrDefault();
        if (p != null && !string.IsNullOrEmpty(p.BaseUrl))
        {
            return (p.BaseUrl, p.Username, p.Password);
        }

        return (config.BaseUrl, config.Username, config.Password);
    }

    /// <summary>
    /// Resolves the per-request timeout to apply to the Xtream client for Live TV work.
    /// A single client serves every configured provider within one operation, so the largest
    /// configured value wins: a smaller one would cut off the slowest provider mid-fetch.
    /// </summary>
    /// <param name="config">The plugin configuration.</param>
    /// <returns>The timeout to apply, five minutes when no provider is usable.</returns>
    internal static TimeSpan ResolveClientTimeout(PluginConfiguration config)
    {
        var seconds = ResolveLiveTvProviders(config)
            .Select(p => p.Provider.TimeoutSeconds)
            .DefaultIfEmpty(300)
            .Max();

        return TimeSpan.FromSeconds(seconds);
    }

    /// <summary>
    /// Applies the configured timeout to the shared client. Live TV previously ran every call
    /// on the client defaults, so a provider timeout set in the UI had no effect on the channel
    /// fetch, which is exactly where large catalogs time out.
    /// </summary>
    /// <param name="config">The plugin configuration.</param>
    private void ApplyClientTimeout(PluginConfiguration config)
    {
        _client.Timeout = ResolveClientTimeout(config);
    }

    internal static IEnumerable<(int Index, ProviderConfig Provider)> ResolveLiveTvProviders(PluginConfiguration config)
    {
        for (var i = 0; i < config.Providers.Count; i++)
        {
            var provider = config.Providers[i];
            if (provider.IsEnabled
                && !string.IsNullOrEmpty(provider.BaseUrl)
                && !string.IsNullOrEmpty(provider.Username))
            {
                yield return (i, provider);
            }
        }
    }

    private async Task<(string Xml, HashSet<int> ProvidersWithProgrammes)> GenerateXmltvAsync(List<LiveStreamInfo> channels, PluginConfiguration config, string baseUrl, CancellationToken cancellationToken)
    {
        var withProgrammes = new HashSet<int>();
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        sb.AppendLine("<tv generator-info-name=\"Jellyfin Xtream Library\">");

        // Channel definitions
        int epgStride = ChannelNumbering.ComputeStride(channels);
        bool epgNumberByCategory = config.LiveTvNumberByCategory;

        foreach (var channel in channels.OrderBy(c => ChannelNumbering.Resolve(c, epgStride, epgNumberByCategory)))
        {
            var cleanName = ChannelNameCleaner.CleanChannelName(
                channel.Name,
                config.ChannelRemoveTerms,
                config.EnableChannelNameCleaning);

            var channelId = XtreamTunerHost.BuildChannelId(channel.ProviderIndex, channel.StreamId);

            sb.Append(CultureInfo.InvariantCulture, $"  <channel id=\"{EscapeXml(channelId)}\">\n");
            sb.Append(CultureInfo.InvariantCulture, $"    <display-name>{EscapeXml(cleanName)}</display-name>\n");

            // The channel number as a second display-name, the usual XMLTV way to carry it; Jellyfin
            // reads a numeric display-name as the channel number. It matches tvg-chno in LiveTv.m3u,
            // whose tvg-id is the provider's own id rather than this file's channel id, so the M3U
            // tuner can line its channels up with this guide by number instead of by name alone,
            // which picks the wrong guide when two channels clean to the same name (GitHub #147).
            sb.Append(CultureInfo.InvariantCulture, $"    <display-name>{ChannelNumbering.Resolve(channel, epgStride, epgNumberByCategory)}</display-name>\n");
            var iconUrl = ChannelLogoResolver.ResolveDisplayUrl(channel.StreamIcon, channel.StreamId, baseUrl);
            if (!string.IsNullOrEmpty(iconUrl))
            {
                sb.Append(CultureInfo.InvariantCulture, $"    <icon src=\"{EscapeXml(iconUrl)}\" />\n");
            }

            sb.AppendLine("  </channel>");
        }

        // Fetch EPG data if enabled
        if (config.EnableEpg)
        {
            // Build map: (provider, upstream epg_channel_id) -> our xtream_ id. Two providers can
            // reuse the same epg_channel_id for two different channels, so the provider has to be
            // part of the key: a plain EpgChannelId map would let the second provider's entry
            // silently overwrite the first, or hand one provider's programmes to the other's channel.
            var idMap = new Dictionary<(int ProviderIndex, string EpgChannelId), string>();
            foreach (var ch in channels)
            {
                if (!string.IsNullOrEmpty(ch.EpgChannelId))
                {
                    idMap[(ch.ProviderIndex, ch.EpgChannelId.ToUpperInvariant())] = XtreamTunerHost.BuildChannelId(ch.ProviderIndex, ch.StreamId);
                }
            }

            var history = new CatchupHistoryCollector(channels, config);

            // Prefer upstream XMLTV (preserves category, rating, credits, icon, etc.).
            // Fall back to JSON-based fetch only if the upstream file is unavailable.
            // Fetched and parsed one provider at a time, so a <programme> can be matched against
            // idMap with the provider it actually came from, not just its bare channel id. The
            // fallback decision is tracked per provider too: one provider's XMLTV being broken or
            // empty must not be masked by another provider's programmes or recorded history padding out the total, or
            // that provider's channels would go without a guide instead of falling back.
            var passthroughCount = 0;
            var fallbackProviders = new HashSet<int>();

            // Providers whose recorded history has to be rebuilt by the fallback. Not the same set:
            // a provider whose XMLTV was read to the end but only held programmes outside the EPG
            // window still needs the fallback for its visible guide, while what it recorded is
            // complete and must be kept.
            var resetProviders = new HashSet<int>();
            if (idMap.Count > 0)
            {
                var fragments = await GetProviderXmltvFragmentsAsync(channels, cancellationToken).ConfigureAwait(false);
                if (config.IncludeProgramImages && config.PreferPortraitProgramImages)
                {
                    await PortraitImages.ResolveAsync(fragments.Select(f => f.Xml), cancellationToken).ConfigureAwait(false);
                }

                var providersWithXml = new HashSet<int>();
                foreach (var (providerIndex, upstreamXml) in fragments)
                {
                    providersWithXml.Add(providerIndex);
                    var (written, recorded) = AppendUpstreamProgrammes(sb, upstreamXml, idMap, history, providerIndex, config, cancellationToken);
                    passthroughCount += written;
                    if (written > 0)
                    {
                        withProgrammes.Add(providerIndex);
                    }

                    // Nothing for the visible guide: fall back, or every channel of this provider
                    // goes without a guide. Only a read that also recorded nothing (an empty
                    // file, or a parse that failed) has history worth throwing away.
                    if (written == 0)
                    {
                        fallbackProviders.Add(providerIndex);
                        if (recorded == 0)
                        {
                            resetProviders.Add(providerIndex);
                        }
                    }
                }

                foreach (var providerIndex in channels.Select(c => c.ProviderIndex).Distinct())
                {
                    if (!providersWithXml.Contains(providerIndex))
                    {
                        fallbackProviders.Add(providerIndex);
                        resetProviders.Add(providerIndex);
                    }
                }

                if (fragments.Count > 0)
                {
                    _logger.LogInformation("Passed through {Count} programmes from upstream XMLTV", passthroughCount);
                }
            }
            else
            {
                fallbackProviders.UnionWith(channels.Select(c => c.ProviderIndex));
                resetProviders.UnionWith(fallbackProviders);
            }

            if (fallbackProviders.Count > 0)
            {
                _logger.LogInformation("Upstream XMLTV unavailable or empty for one or more providers; falling back to per-channel JSON EPG for those providers' channels");

                // A provider whose XMLTV parse failed half way may have left partial,
                // inconsistent history for its own channels: AppendUpstreamProgrammes records
                // progressively as it reads, and an XmlException does not undo what it already
                // recorded. Clear just that provider's entries before the JSON fallback rebuilds
                // them from a full, consistent fetch; other providers' recorded history is left
                // untouched, and so is a provider whose file was read in full.
                history.ResetProviders(resetProviders);
                var fallbackChannels = channels.Where(c => fallbackProviders.Contains(c.ProviderIndex)).ToList();
                var epgData = await FetchEpgDataAsync(fallbackChannels, history, config, cancellationToken).ConfigureAwait(false);

                var listed = epgData.Select(p => !string.IsNullOrEmpty(p.ChannelId) ? p.ChannelId : p.EpgId).ToHashSet(StringComparer.Ordinal);
                withProgrammes.UnionWith(fallbackChannels
                    .Where(c => listed.Contains(XtreamTunerHost.BuildChannelId(c.ProviderIndex, c.StreamId)))
                    .Select(c => c.ProviderIndex));

                foreach (var program in epgData.OrderBy(p => p.StartTimestamp))
                {
                    var startStr = FormatXmltvTime(program.StartTimestamp);
                    var stopStr = FormatXmltvTime(program.StopTimestamp);
                    var channelId = !string.IsNullOrEmpty(program.ChannelId) ? program.ChannelId : program.EpgId;

                    sb.Append(CultureInfo.InvariantCulture, $"  <programme start=\"{startStr}\" stop=\"{stopStr}\" channel=\"{EscapeXml(channelId)}\">\n");
                    sb.Append(CultureInfo.InvariantCulture, $"    <title>{EscapeXml(DecodeBase64(program.Title))}</title>\n");
                    var desc = DecodeBase64(program.Description);
                    if (!string.IsNullOrEmpty(desc))
                    {
                        sb.Append(CultureInfo.InvariantCulture, $"    <desc>{EscapeXml(desc)}</desc>\n");
                    }

                    sb.AppendLine("  </programme>");
                }
            }

            await RecordCatchupHistoryAsync(history, cancellationToken).ConfigureAwait(false);
        }

        sb.AppendLine("</tv>");
        return (sb.ToString(), withProgrammes);
    }

    /// <summary>
    /// Stores what this EPG build saw of the catch-up channels (GitHub #108).
    /// <para>
    /// Never fails the EPG: the recorded guide is an extra for catch-up browsing, and Jellyfin's
    /// own guide must not go missing because a file could not be written.
    /// </para>
    /// </summary>
    /// <param name="history">What the build collected.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task.</returns>
    private async Task RecordCatchupHistoryAsync(CatchupHistoryCollector history, CancellationToken cancellationToken)
    {
        if (!history.IsEnabled)
        {
            return;
        }

        try
        {
            await CatchupHistory.RecordAsync(history.ToPulls(), DateTimeOffset.UtcNow, sweepStaleFiles: true, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not record the catch-up guide history; the EPG itself is unaffected");
        }
    }

    /// <summary>
    /// Streams one provider's upstream XMLTV document and appends each &lt;programme&gt; whose
    /// (provider, channel) is in <paramref name="idMap"/>, rewriting its channel attribute to
    /// our xtream_ id. All other programme child elements (category, rating, credits, icon,
    /// etc.) are preserved verbatim.
    /// </summary>
    /// <returns>The programmes written to the visible EPG and the programmes recorded for
    /// catch-up history; both zero, with nothing appended, when the document could not be read
    /// to the end.</returns>
    private (int Written, int Recorded) AppendUpstreamProgrammes(
        StringBuilder sb,
        string upstreamXml,
        Dictionary<(int ProviderIndex, string EpgChannelId), string> idMap,
        CatchupHistoryCollector history,
        int providerIndex,
        PluginConfiguration config,
        CancellationToken cancellationToken)
    {
        var written = 0;
        var recordedCount = 0;
        var startLength = sb.Length;
        var kept = new ProgrammeOverlapFilter();
        var keptHistory = new ProgrammeOverlapFilter();
        var duplicates = 0;
        var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        // Keep programs that ended up to 1 hour ago to be resilient to timezone/clock skews
        var pastGraceUnix = nowUnix - 3600;
        var endUnix = DateTimeOffset.UtcNow.AddDays(config.EpgDaysToFetch).ToUnixTimeSeconds();

        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Ignore,
            IgnoreWhitespace = true,
            IgnoreComments = true,
        };

        try
        {
            using var stringReader = new StringReader(upstreamXml);
            using var reader = XmlReader.Create(stringReader, settings);

            reader.MoveToContent();
            while (!reader.EOF)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (reader.NodeType != XmlNodeType.Element || reader.Name != "programme")
                {
                    reader.Read();
                    continue;
                }

                var upstreamCh = reader.GetAttribute("channel");
                if (string.IsNullOrEmpty(upstreamCh) || !idMap.TryGetValue((providerIndex, upstreamCh.ToUpperInvariant()), out var ourId))
                {
                    reader.Skip();
                    continue;
                }

                // Optional time-window filter to keep the EPG file proportional to EpgDaysToFetch.
                // A catch-up channel's programme outside the window is still read, for the
                // recorded guide, just not written: the past is exactly what that guide is for.
                var startAttr = reader.GetAttribute("start");
                var stopAttr = reader.GetAttribute("stop");
                bool hasStart = TryParseXmltvTime(startAttr, out var startUnix);
                bool hasStop = TryParseXmltvTime(stopAttr, out var stopUnix);
                bool outsideWindow = (hasStop && stopUnix < pastGraceUnix) || (hasStart && startUnix > endUnix);
                bool isRecordable = hasStart && hasStop && history.Records(providerIndex, upstreamCh);
                if (outsideWindow && !isRecordable)
                {
                    reader.Skip();
                    continue;
                }

                XElement element;
                try
                {
                    element = (XElement)XNode.ReadFrom(reader);
                }
                catch (XmlException ex) when (reader.ReadState != ReadState.Error)
                {
                    _logger.LogDebug(ex, "Skipping malformed <programme> in upstream XMLTV");
                    continue;
                }

                // The recorded guide gets its own overlap filter: a doubled listing must not reach the
                // history twice, and a past copy read only for history must not hide the copy that
                // is still inside the window from Epg.xml.
                if (isRecordable && keptHistory.TryKeep(ourId, element.Element("title")?.Value, startUnix, stopUnix))
                {
                    history.Add(
                        providerIndex,
                        upstreamCh,
                        new CatchupHistoryEntry(
                            startUnix,
                            stopUnix,
                            element.Element("title")?.Value ?? string.Empty,
                            element.Element("desc")?.Value ?? string.Empty));
                    recordedCount++;
                }

                if (outsideWindow)
                {
                    continue;
                }

                // A guide that merges two listings for one channel (Tivione's feed through
                // Dispatcharr carries NPO 1 twice, 15 minutes apart) would show every programme
                // twice, overlapping. Keep the first of two same-titled programmes that overlap.
                // Only with both times read: a missing start would otherwise count as 1970 and
                // swallow every later programme of that title.
                if (hasStart && hasStop && startUnix < stopUnix
                    && !kept.TryKeep(ourId, element.Element("title")?.Value, startUnix, stopUnix))
                {
                    duplicates++;
                    continue;
                }

                element.SetAttributeValue("channel", ourId);
                if (!config.IncludeProgramImages)
                {
                    // Jellyfin keeps a copy of a programme image per programme under
                    // metadata/livetv and removes it only when Refresh Guide finishes (GitHub #196).
                    // Jellyfin also reads still and backdrop images from the newer <image> element.
                    element.Elements("icon").Remove();
                    element.Elements("image").Remove();
                }
                else if (config.PreferPortraitProgramImages)
                {
                    UsePortraitIcons(element, PortraitImages);
                }

                sb.Append("  ").Append(element.ToString(SaveOptions.DisableFormatting)).Append('\n');
                written++;
            }
        }
        catch (XmlException ex)
        {
            // A reader that hit broken markup is in its error state for good: it does not move on
            // to the next element, so skipping one programme and carrying on would read the same
            // spot forever. The whole document goes to the fallback instead, and what was already
            // appended comes out again, or the fallback would list those programmes twice.
            _logger.LogWarning(ex, "Failed to parse upstream XMLTV; falling back to JSON EPG");
            sb.Length = startLength;
            return (0, 0);
        }

        if (duplicates > 0)
        {
            _logger.LogInformation(
                "Left out {Count} upstream programmes that repeat an overlapping programme with the same title on the same channel",
                duplicates);
        }

        return (written, recordedCount);
    }

    /// <summary>
    /// Points each &lt;icon&gt; of a programme at the portrait poster recorded for it, if any. A
    /// rewritten icon loses its width and height, which described the wide image.
    /// </summary>
    /// <param name="programme">The programme element.</param>
    /// <param name="resolver">The recorded answers.</param>
    internal static void UsePortraitIcons(XElement programme, PortraitProgramImageResolver resolver)
    {
        foreach (var icon in programme.Elements("icon"))
        {
            var src = icon.Attribute("src")?.Value;
            if (string.IsNullOrEmpty(src))
            {
                continue;
            }

            var portrait = resolver.Rewrite(src);
            if (!string.Equals(portrait, src, StringComparison.Ordinal))
            {
                icon.SetAttributeValue("src", portrait);
                icon.SetAttributeValue("width", null);
                icon.SetAttributeValue("height", null);
            }
        }
    }

    internal static bool TryParseXmltvTime(string? value, out long unixSeconds)
    {
        unixSeconds = 0;
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        // XMLTV format: "YYYYMMDDHHMMSS +ZZZZ" (offset optional)
        // Can also be "YYYYMMDDHHMMSS +ZZ:ZZ" or "YYYYMMDDHHMM" or "YYYYMMDD"
        var space = value.IndexOf(' ', StringComparison.Ordinal);
        var datePart = space >= 0 ? value.Substring(0, space) : value;
        var offsetPart = space >= 0 ? value.Substring(space + 1) : "+0000";

        string[] formats = { "yyyyMMddHHmmss", "yyyyMMddHHmm", "yyyyMMdd" };
        if (!DateTime.TryParseExact(datePart, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
        {
            return false;
        }

        // Normalize offsetPart: handle +HH:MM by removing the colon
        if (offsetPart.Contains(':', StringComparison.Ordinal))
        {
            offsetPart = offsetPart.Replace(":", string.Empty, StringComparison.Ordinal);
        }

        var offset = TimeSpan.Zero;
        if (offsetPart.Length >= 5 && (offsetPart[0] == '+' || offsetPart[0] == '-')
            && int.TryParse(offsetPart.AsSpan(1, 2), NumberStyles.Integer, CultureInfo.InvariantCulture, out var hours)
            && int.TryParse(offsetPart.AsSpan(3, 2), NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes))
        {
            offset = new TimeSpan(hours, minutes, 0);
            if (offsetPart[0] == '-')
            {
                offset = -offset;
            }
        }

        var dto = new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Unspecified), offset);
        unixSeconds = dto.ToUnixTimeSeconds();
        return true;
    }

    /// <summary>
    /// Fetches each configured provider's upstream XMLTV, keeping them apart so a caller can
    /// still tell which provider a &lt;programme&gt; came from (needed so two providers that reuse
    /// the same EPG channel id do not get matched against each other's channels, or share
    /// catch-up history).
    /// </summary>
    private async Task<List<(int ProviderIndex, string Xml)>> GetProviderXmltvFragmentsAsync(List<LiveStreamInfo> channels, CancellationToken cancellationToken)
    {
        var fragments = new List<(int ProviderIndex, string Xml)>();
        foreach (var providerIndex in channels.Select(c => c.ProviderIndex).Distinct())
        {
            var connectionInfo = Plugin.Instance.GetCreds(providerIndex);
            var xml = await _client.GetXmltvAsync(connectionInfo, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(xml))
            {
                fragments.Add((providerIndex, xml));
            }
        }

        return fragments;
    }

    private async Task<List<EpgProgram>> FetchEpgDataAsync(
        List<LiveStreamInfo> channels,
        CatchupHistoryCollector history,
        PluginConfiguration config,
        CancellationToken cancellationToken)
    {
        var allPrograms = new List<EpgProgram>();
        using var semaphore = new SemaphoreSlim(config.EpgParallelism);

        // Calculate EPG time range
        var now = DateTimeOffset.UtcNow;
        // Keep programs that ended up to 1 hour ago
        var pastGraceTime = now.AddHours(-1);
        var endTime = now.AddDays(config.EpgDaysToFetch);

        var tasks = channels.Select(async channel =>
        {
            await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // Use get_simple_data_table which returns more EPG data
                var connectionInfo = Plugin.Instance.GetCreds(channel.ProviderIndex);
                var epgListings = await _client.GetSimpleDataTableAsync(connectionInfo, channel.StreamId, cancellationToken).ConfigureAwait(false);

                if (epgListings?.Listings == null)
                {
                    return new List<EpgProgram>();
                }

                // Map channel ID to match the native tuner's xtream_ prefix
                var channelId = XtreamTunerHost.BuildChannelId(channel.ProviderIndex, channel.StreamId);

                foreach (var program in epgListings.Listings)
                {
                    program.ChannelId = channelId;
                }

                // Before the window filter below: what has already aired is what the recorded
                // catch-up guide is for.
                history.Add(channel, epgListings.Listings);

                // Filter to our time range
                return epgListings.Listings
                    .Where(p => p.StopTimestamp > pastGraceTime.ToUnixTimeSeconds() && p.StartTimestamp < endTime.ToUnixTimeSeconds())
                    .ToList();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to fetch EPG for channel {ChannelId}", channel.StreamId);
                return new List<EpgProgram>();
            }
            finally
            {
                semaphore.Release();
            }
        });

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        foreach (var result in results)
        {
            allPrograms.AddRange(result);
        }

        _logger.LogInformation("Fetched {Count} EPG programs for {ChannelCount} channels", allPrograms.Count, channels.Count);
        return allPrograms;
    }

    private static string FormatXmltvTime(long unixTimestamp)
    {
        var dt = DateTimeOffset.FromUnixTimeSeconds(unixTimestamp).UtcDateTime;
        return dt.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + " +0000";
    }

    private static string EscapeXml(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return XmlText.RemoveInvalidChars(value)
            .Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal)
            .Replace("'", "&apos;", StringComparison.Ordinal);
    }

    internal static string DecodeBase64(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(value));
        }
        catch (FormatException)
        {
            // Not base64-encoded, return as-is
            return value;
        }
    }

    /// <summary>
    /// Makes a value safe inside an M3U attribute (GitHub #123). M3U is not XML and no reader
    /// decodes entities, so escaping "&amp;" showed the entity itself in the guide and broke logo
    /// URLs with a query string. Only a double quote, which would end the attribute, and a line
    /// break, which would end the entry, need handling, and neither has an escape that survives.
    /// </summary>
    private static string EscapeAttribute(string value)
        => SingleLine(value).Replace('"', '\'');

    /// <summary>
    /// Keeps a value on one line, so it cannot split an #EXTINF entry and turn the rest of a
    /// provider's text into a line the player reads as a stream address.
    /// </summary>
    private static string SingleLine(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value
            .Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\r', ' ')
            .Replace('\n', ' ');
    }

    /// <summary>
    /// Dispose the service and release resources.
    /// </summary>
    /// <param name="disposing">True if disposing managed resources.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            if (disposing)
            {
                _m3uLock.Dispose();
                _epgLock.Dispose();
                _snapshotLock.Dispose();
                _catchupHistory?.Dispose();
                _portraitImages?.Dispose();
            }

            _disposed = true;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    /// <summary>What one round of asking the providers gave.</summary>
    /// <param name="Channels">All channels, with last known ones for a provider that failed.</param>
    /// <param name="Answered">Only the channels of providers that answered.</param>
    /// <param name="Failure">The first failure, or null when every provider answered.</param>
    private sealed record ChannelFetch(List<LiveStreamInfo> Channels, List<LiveStreamInfo> Answered, Exception? Failure);
}
