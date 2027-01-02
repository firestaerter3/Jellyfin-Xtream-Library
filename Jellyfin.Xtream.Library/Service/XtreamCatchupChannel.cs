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
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Xtream.Library.Client.Models;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// Browses programmes that have already aired, from the provider's archive (GitHub #108).
/// <para>
/// Jellyfin's own Live TV cannot play a finished programme: the web client refuses any
/// <c>Program</c> item whose end time has passed, with no setting and no extension point to
/// override it. Items surfaced through <see cref="IChannel"/> are not <c>Program</c> items, so
/// they never meet that check. That is the whole reason this exists as a channel rather than as an
/// addition to the Live TV guide.
/// </para>
/// <para>
/// Three levels: channels, then days, then programmes. Only the last one costs a request, and only
/// for the channel being opened.
/// </para>
/// </summary>
public class XtreamCatchupChannel : IChannel, IDisableMediaSourceDisplay, IRequiresMediaInfoCallback, IHasCacheKey
{
    /// <summary>
    /// The channel name. Do not change it, see <see cref="Name"/>.
    /// </summary>
    internal const string ChannelName = "Xtream Catch-up";

    private readonly LiveTvService _liveTvService;
    private static int _listingEpoch;
    private readonly CatchupEpgCache _epgCache;
    private readonly CatchupStreamProber _prober;
    private readonly ILogger<XtreamCatchupChannel> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="XtreamCatchupChannel"/> class.
    /// </summary>
    /// <param name="liveTvService">The Live TV service, for the channel list.</param>
    /// <param name="epgCache">The catch-up EPG cache.</param>
    /// <param name="prober">Reads the streams of a programme.</param>
    /// <param name="logger">Logger.</param>
    public XtreamCatchupChannel(
        LiveTvService liveTvService,
        CatchupEpgCache epgCache,
        CatchupStreamProber prober,
        ILogger<XtreamCatchupChannel> logger)
    {
        _liveTvService = liveTvService;
        _epgCache = epgCache;
        _prober = prober;
        _logger = logger;
    }

    /// <summary>
    /// Gets the channel name.
    /// <para>
    /// Do not change this. Jellyfin hashes it into the library id of the channel, so renaming it
    /// orphans every folder and programme underneath along with their watched state, and leaves a
    /// dead row behind.
    /// </para>
    /// </summary>
    public string Name => ChannelName;

    /// <inheritdoc />
    public string Description => "Watch programmes that have already aired, from your provider's archive.";

    /// <summary>
    /// Gets the item-shape version. Bump only when the shape of the items below changes, because
    /// Jellyfin uses this as a directory name for its own cache and never cleans the old ones.
    /// Day-to-day freshness is <see cref="GetCacheKey"/>'s job instead.
    /// </summary>
    public string DataVersion => "2";

    /// <inheritdoc />
    public string HomePageUrl => string.Empty;

    /// <inheritdoc />
    public ChannelParentalRating ParentalRating => ChannelParentalRating.GeneralAudience;

    /// <inheritdoc />
    public InternalChannelFeatures GetChannelFeatures() => new()
    {
        ContentTypes = new List<ChannelMediaContentType> { ChannelMediaContentType.TvExtra },
        MediaTypes = new List<ChannelMediaType> { ChannelMediaType.Video },
    };

    /// <summary>
    /// Whether the channel shows at all. Ignores the user: what is in the archive does not vary by
    /// who is looking.
    /// <para>
    /// Gating here rather than by skipping the registration is deliberate. An unregistered channel
    /// gets deleted from the library on the next scan, taking watched state with it; one that
    /// simply reports itself disabled comes back intact when the setting is turned on again.
    /// </para>
    /// </summary>
    /// <param name="userId">Ignored.</param>
    /// <returns>True when catch-up browsing is switched on and a provider is configured.</returns>
    public bool IsEnabledFor(string userId) => IsEnabled(Plugin.Instance.Configuration);

    /// <summary>
    /// Gets the key Jellyfin files its cached listings under.
    /// <para>
    /// The day list rolls at midnight, so the key carries the date, in the same zone as the day
    /// folders. With the UTC date a server east of Greenwich kept yesterday's list after its own
    /// midnight. This rather than a dated <see cref="DataVersion"/>, which would make a fresh
    /// cache directory every day and leave every previous one behind forever.
    /// </para>
    /// </summary>
    /// <param name="userId">Ignored; catch-up content is the same for everyone.</param>
    /// <returns>The cache key. Never null, since Jellyfin concatenates it unguarded.</returns>
    public string GetCacheKey(string? userId)
    {
        var config = Plugin.Instance.Configuration;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{CatchupPlanner.LocalDay(0, TimeZoneInfo.Local, DateTimeOffset.UtcNow):yyyyMMdd}-{config.CatchupDays}-{config.UseSortableCatchupDayNames}-{Volatile.Read(ref _listingEpoch)}");
    }

    /// <summary>
    /// Makes Jellyfin list every catch-up folder again the next time it is asked.
    /// <para>
    /// Jellyfin keeps a folder's listing for three hours and offers no way to drop it. The lookup
    /// calls this when the archive has a programme that the cached listing does not, so that a
    /// programme which ended a moment ago is found. It changes the cache key, so the old files are
    /// simply never read again; Jellyfin's own cache cleanup removes them.
    /// </para>
    /// </summary>
    public static void InvalidateListings() => Interlocked.Increment(ref _listingEpoch);

    /// <inheritdoc />
    public Task<DynamicImageResponse> GetChannelImage(ImageType type, CancellationToken cancellationToken)
        => Task.FromResult(new DynamicImageResponse { HasImage = false });

    /// <inheritdoc />
    public IEnumerable<ImageType> GetSupportedChannelImages() => Array.Empty<ImageType>();

    /// <summary>
    /// Lists whatever sits under the given folder.
    /// <para>
    /// Jellyfin never populates <c>StartIndex</c> or <c>Limit</c> here; it pages the library
    /// database afterwards. So this always returns the whole level, and on a large provider the
    /// channel list legitimately runs to thousands of folders.
    /// </para>
    /// </summary>
    /// <param name="query">What to list. An empty folder id means the root.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The items at that level.</returns>
    public async Task<ChannelItemResult> GetChannelItems(InternalChannelItemQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);

        if (string.IsNullOrEmpty(query.FolderId))
        {
            return await GetChannelsAsync(cancellationToken).ConfigureAwait(false);
        }

        if (!CatchupItemId.TryParse(query.FolderId, out var reference))
        {
            // An id from an older build of the plugin, such as a day folder that carries a number
            // of days instead of a date. An empty folder is the right answer; an exception here
            // reaches the user as a broken screen.
            _logger.LogWarning("Ignoring unrecognised catch-up folder id {FolderId}", query.FolderId);
            return Empty();
        }

        return reference.Kind switch
        {
            CatchupItemKind.Channel => await GetDaysAsync(reference, cancellationToken).ConfigureAwait(false),
            CatchupItemKind.Day => await GetProgrammesAsync(reference, cancellationToken).ConfigureAwait(false),
            _ => Empty(),
        };
    }

    /// <summary>
    /// Builds the stream for one programme, at the moment it is played.
    /// <para>
    /// Built here rather than stored on the item because the URL carries the provider password.
    /// Putting it on the item would write it into Jellyfin's own cache files and library database,
    /// where it would also go stale after a password change or a clock correction. The programme id
    /// already carries the time window, and the channel comes from the stored channel list.
    /// </para>
    /// </summary>
    /// <param name="id">The programme's item id.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>One media source, or none when the id is not a programme or the archive no longer
    /// reaches back to it.</returns>
    public async Task<IEnumerable<MediaSourceInfo>> GetChannelItemMediaInfo(string id, CancellationToken cancellationToken)
    {
        if (!CatchupItemId.TryParse(id, out var reference) || reference.Kind != CatchupItemKind.Programme)
        {
            _logger.LogWarning("Asked for a catch-up stream for {Id}, which is not a programme", id);
            return Array.Empty<MediaSourceInfo>();
        }

        // Jellyfin can keep an item after the provider dropped the recording. Refusing it here
        // says why; the provider only answers 404, which shows up as an ffmpeg failure.
        var startUtc = DateTimeOffset.FromUnixTimeSeconds(reference.StartUnix);
        LiveStreamInfo? channel = null;
        try
        {
            channel = await FindChannelAsync(reference, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Only this check needs the list, and the recording can play without it. Type only: the
            // message can hold the URL with the login.
            _logger.LogWarning(
                "Could not read the channel list ({Reason}); playing the catch-up programme without checking the archive",
                ex.GetType().Name);
        }

        if (channel != null
            && !CatchupPlanner.IsInArchive(reference.StartUnix, channel.TvArchiveDuration, TimeZoneInfo.Local, DateTimeOffset.UtcNow))
        {
            _logger.LogWarning(
                "Not playing the catch-up programme of {Start:yyyy-MM-dd HH:mm} UTC on channel {StreamId}: the provider keeps {Days} days",
                startUtc,
                reference.StreamId,
                channel.TvArchiveDuration);
            return Array.Empty<MediaSourceInfo>();
        }

        var config = Plugin.Instance.Configuration;
        var clock = await _epgCache.GetClockAsync(
            reference.ProviderIndex,
            startUtc,
            config.CatchupTimeShiftMinutes,
            cancellationToken).ConfigureAwait(false);

        var (baseUrl, username, password) = LiveTvService.ResolveLiveTvProvider(config, reference.ProviderIndex);
        int minutes = CatchupPlanner.DurationMinutes(reference.StartUnix, reference.StopUnix);
        var url = CatchupUrlBuilder.BuildPlaybackUrl(
            baseUrl, username, password, reference.StreamId, startUtc, minutes, clock.Offset);

        // Jellyfin's HLS segment request uses this source as it is and does not probe it, so the
        // streams have to be known here. Without a video stream it leaves out -codec and -map, and
        // ffmpeg then picks an encoder that a user with video transcoding off cannot use. The
        // programme id is the cache key; the URL holds the login and goes nowhere but the probe.
        IReadOnlyList<MediaStream>? streams = null;
        try
        {
            streams = await _prober.GetStreamsAsync(id, url, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Not the caller's own cancellation; treat as a failed probe.
        }

        return new[] { BuildMediaSource(id, url, reference, streams) };
    }

    /// <summary>
    /// The media source for one finished programme.
    /// <para>
    /// Deliberately not the live one from the tuner. A recording is finite, so it is not an
    /// infinite stream and it has a runtime, without which a client cannot offer a seek bar.
    /// <para>
    /// The streams come from a probe of this very URL (<see cref="CatchupStreamProber"/>), not from
    /// the live channel, which often plays a different stream than the archive. Jellyfin does not
    /// probe a channel item's source itself when it builds the HLS segments, so leaving the list
    /// empty meant ffmpeg got no codec options and failed. When the probe failed the list stays
    /// empty, which is no worse than before.
    /// </para>
    /// </para>
    /// <para>
    /// The source id is left empty on purpose. Jellyfin fills an empty id with the item's own
    /// GUID, and its HLS route parses the id as a GUID. The programme id is not one, so using it
    /// made every transcoded playback fail with a format error.
    /// </para>
    /// </summary>
    /// <param name="id">The programme's item id. Not used as the source id, see the remark.</param>
    /// <param name="url">The resolved timeshift URL.</param>
    /// <param name="reference">The decoded programme reference.</param>
    /// <param name="streams">The probed streams, or null or empty when they are not known.</param>
    /// <returns>The media source.</returns>
    internal static MediaSourceInfo BuildMediaSource(
        string id,
        string url,
        CatchupItemRef reference,
        IReadOnlyList<MediaStream>? streams = null) => new()
    {
        MediaStreams = streams is { Count: > 0 } ? streams.ToList() : new List<MediaStream>(),
        Path = url,
        Protocol = MediaProtocol.Http,
        // "ts", not "mpegts", as for live TV (XtreamTunerHost). Jellyfin adds
        // -bsf:a aac_adtstoasc for copied AAC going into fMP4 segments only when the source
        // container is "ts", "aac" or "hls" (EncodingHelper.GetAudioBitStreamArguments). With
        // "mpegts" ffmpeg stopped with "Malformed AAC bitstream" and the client kept loading.
        Container = "ts",
        IsRemote = true,
        IsInfiniteStream = false,
        RunTimeTicks = (reference.StopUnix - reference.StartUnix) * TimeSpan.TicksPerSecond,
        // Once the streams are known there is nothing left for Jellyfin to probe.
        SupportsProbing = streams is not { Count: > 0 },
        SupportsDirectPlay = false,
        SupportsDirectStream = true,
        SupportsTranscoding = true,
    };

    /// <summary>
    /// Whether catch-up browsing is switched on and a provider is configured.
    /// </summary>
    /// <param name="config">The plugin settings.</param>
    /// <returns>True when the channel shows.</returns>
    internal static bool IsEnabled(PluginConfiguration config)
        => config.EnableLiveTv
           && config.EnableCatchup
           && config.ShowCatchupInJellyfin
           && LiveTvService.ResolveLiveTvProviders(config).Any();

    /// <summary>
    /// The library id Jellyfin gives this channel. The same calculation Jellyfin makes from the name.
    /// </summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <returns>The id. The item itself does not have to exist yet.</returns>
    internal static Guid LibraryId(ILibraryManager libraryManager)
        => libraryManager.GetNewItemId("Channel " + ChannelName, typeof(Channel));

    private static ChannelItemInfo BuildItem(
        CatchupItemRef reference,
        DateTimeOffset startUtc,
        DateTimeOffset stopUtc,
        string name,
        string? overview) => new()
    {
        Id = CatchupItemId.ForProgramme(
            reference.ProviderIndex,
            reference.StreamId,
            startUtc.ToUnixTimeSeconds(),
            stopUtc.ToUnixTimeSeconds()),
        Name = name,
        Overview = overview,
        Type = ChannelItemType.Media,
        ContentType = ChannelMediaContentType.TvExtra,
        MediaType = ChannelMediaType.Video,

        // Both of these matter. A true IsLiveStream makes Jellyfin discard RunTimeTicks, and
        // without a runtime a client cannot draw a seek bar for something that has finished.
        IsLiveStream = false,
        RunTimeTicks = (stopUtc - startUtc).Ticks,
        PremiereDate = startUtc.UtcDateTime,
        DateCreated = startUtc.UtcDateTime,
    };

    private static ChannelItemResult Empty()
        => new() { Items = Array.Empty<ChannelItemInfo>(), TotalRecordCount = 0 };

    private async Task<ChannelItemResult> GetChannelsAsync(CancellationToken cancellationToken)
    {
        var channels = await _liveTvService.GetCatchupCapableChannelsAsync(cancellationToken).ConfigureAwait(false);
        var config = Plugin.Instance.Configuration;

        var items = channels.Select(channel => new ChannelItemInfo
        {
            Id = CatchupItemId.ForChannel(channel.ProviderIndex, channel.StreamId),
            Name = ChannelNameCleaner.CleanChannelName(
                channel.Name,
                config.ChannelRemoveTerms,
                config.EnableChannelNameCleaning),
            ImageUrl = channel.StreamIcon,
            Type = ChannelItemType.Folder,
        }).ToList();

        _logger.LogDebug("Catch-up root listed {Count} channels", items.Count);
        return new ChannelItemResult { Items = items, TotalRecordCount = items.Count };
    }

    /// <summary>
    /// The channel an id points at, or null when the provider no longer offers it.
    /// </summary>
    private async Task<LiveStreamInfo?> FindChannelAsync(CatchupItemRef reference, CancellationToken cancellationToken)
    {
        var channels = await _liveTvService.GetCatchupCapableChannelsAsync(cancellationToken).ConfigureAwait(false);
        return channels.FirstOrDefault(c =>
            c.ProviderIndex == reference.ProviderIndex && c.StreamId == reference.StreamId);
    }

    private async Task<ChannelItemResult> GetDaysAsync(CatchupItemRef reference, CancellationToken cancellationToken)
    {
        var config = Plugin.Instance.Configuration;
        var channel = await FindChannelAsync(reference, cancellationToken).ConfigureAwait(false);

        if (channel == null)
        {
            _logger.LogInformation(
                "Catch-up channel {StreamId} on provider {Provider} is no longer offered by the provider",
                reference.StreamId,
                reference.ProviderIndex);
            return Empty();
        }

        int days = CatchupPlanner.DayCount(config.CatchupDays, channel.TvArchiveDuration);
        var zone = TimeZoneInfo.Local;
        var now = DateTimeOffset.UtcNow;

        var items = new List<ChannelItemInfo>(days);
        for (int daysAgo = 0; daysAgo < days; daysAgo++)
        {
            var day = CatchupPlanner.LocalDay(daysAgo, zone, now);
            var (from, _) = CatchupPlanner.DayWindowUtc(day, zone);
            var label = day.ToString("ddd d MMM", CultureInfo.CurrentCulture);
            var name = config.UseSortableCatchupDayNames
                ? (daysAgo == 0 ? $"{day:yyyy-MM-dd} (Today, {day:ddd})" : $"{day:yyyy-MM-dd} ({day:ddd})")
                : (daysAgo == 0 ? $"Today, {label}" : label);

            items.Add(new ChannelItemInfo
            {
                Id = CatchupItemId.ForDay(reference.ProviderIndex, reference.StreamId, day),
                Name = name,
                Type = ChannelItemType.Folder,
                DateCreated = from.UtcDateTime,
                PremiereDate = from.UtcDateTime,
            });
        }

        return new ChannelItemResult { Items = items, TotalRecordCount = items.Count };
    }

    private async Task<ChannelItemResult> GetProgrammesAsync(CatchupItemRef reference, CancellationToken cancellationToken)
    {
        var config = Plugin.Instance.Configuration;
        var channel = await FindChannelAsync(reference, cancellationToken).ConfigureAwait(false);

        if (channel == null)
        {
            return Empty();
        }

        var zone = TimeZoneInfo.Local;
        var now = DateTimeOffset.UtcNow;
        int days = CatchupPlanner.DayCount(config.CatchupDays, channel.TvArchiveDuration);
        if (!CatchupPlanner.IsDayOffered(reference.Day, days, zone, now))
        {
            _logger.LogInformation(
                "Catch-up day {Day:yyyy-MM-dd} of channel {StreamId} is not one of the {Days} days on offer",
                reference.Day,
                reference.StreamId,
                days);
            return Empty();
        }

        var fresh = await _epgCache.GetProgrammesAsync(
            reference.ProviderIndex,
            reference.StreamId,
            config.EpgCacheMinutes,
            cancellationToken).ConfigureAwait(false);

        var programmes = await WithHistoryAsync(reference, days, fresh, now, cancellationToken).ConfigureAwait(false);

        var (from, to) = CatchupPlanner.DayWindowUtc(reference.Day, zone);
        var horizon = CatchupPlanner.ArchiveHorizonUtc(days, zone, now);
        var selected = CatchupPlanner.ProgrammesInWindow(programmes, from, to, now, horizon);

        var entries = selected.Select(programme =>
        {
            var startUtc = DateTimeOffset.FromUnixTimeSeconds(programme.StartTimestamp);
            var stopUtc = DateTimeOffset.FromUnixTimeSeconds(programme.StopTimestamp);
            var localStart = TimeZoneInfo.ConvertTime(startUtc, zone);
            var title = LiveTvService.DecodeBase64(programme.Title);

            return (Start: startUtc, Item: BuildItem(
                reference,
                startUtc,
                stopUtc,
                $"{localStart:HH:mm} {title}",
                LiveTvService.DecodeBase64(programme.Description)));
        }).ToList();

        int blockCount = 0;
        if (config.CatchupBlockMinutes > 0)
        {
            // Providers publish little or no past guide, so parts of a day, or all of it, have
            // nothing to list even though the archive plays. Those parts are offered in blocks:
            // every stream URL is built from a time window anyway, so a block is as playable as a
            // programme. Only what is listed counts as covered: a programme still airing, or one
            // that began before the horizon, is not listed, and its finished part must stay
            // reachable as blocks.
            var blocks = CatchupPlanner.GapBlocks(selected, from, to, now, horizon, config.CatchupBlockMinutes);
            blockCount = blocks.Count;
            entries.AddRange(blocks.Select(block => (Start: block.FromUtc, Item: BuildItem(
                reference,
                block.FromUtc,
                block.ToUtc,
                TimeZoneInfo.ConvertTime(block.FromUtc, zone).ToString("HH:mm", CultureInfo.CurrentCulture)
                    + " - "
                    + TimeZoneInfo.ConvertTime(block.ToUtc, zone).ToString("HH:mm", CultureInfo.CurrentCulture),
                null))));
        }

        var items = entries.OrderBy(e => e.Start).Select(e => e.Item).ToList();

        _logger.LogDebug(
            "Catch-up channel {StreamId} day {Day:yyyy-MM-dd}: {Count} programmes of {Total} known, {Blocks} blocks of {Minutes} min for the gaps",
            reference.StreamId,
            reference.Day,
            selected.Count,
            programmes.Count,
            blockCount,
            config.CatchupBlockMinutes);

        return new ChannelItemResult { Items = items, TotalRecordCount = items.Count };
    }

    /// <summary>
    /// Records the channel's fresh guide and returns it together with what was recorded before.
    /// <para>
    /// The fresh guide is what was fetched for this browse anyway, so recording it costs no
    /// request. A failure here costs the recorded titles, never the browse: the fresh guide is
    /// still returned.
    /// </para>
    /// </summary>
    private async Task<IReadOnlyList<EpgProgram>> WithHistoryAsync(
        CatchupItemRef reference,
        int days,
        IReadOnlyList<EpgProgram> fresh,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!LiveTvService.BuildProviderFingerprints(Plugin.Instance.Configuration).TryGetValue(reference.ProviderIndex, out var providerKey))
            {
                return fresh;
            }

            var pull = new CatchupHistoryPull(
                providerKey,
                reference.StreamId,
                days,
                fresh.Select(CatchupHistoryStore.FromEpg).ToList());
            var merged = await _liveTvService.CatchupHistory.RecordAndLoadAsync(pull, now, cancellationToken).ConfigureAwait(false);
            return merged.Select(CatchupHistoryStore.ToEpg).ToList();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Catch-up history unavailable for channel {StreamId}; showing the provider's guide only", reference.StreamId);
            return fresh;
        }
    }
}
