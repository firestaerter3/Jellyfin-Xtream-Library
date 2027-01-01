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
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// Answers "can I watch this finished guide programme from the archive?" with the id of the item
/// that plays it.
/// <para>
/// Jellyfin has no catch-up of its own, so a client cannot ask for one. This is the lookup a client
/// calls when the user opens an ended programme in the Live TV guide (GET /LiveTv/Catchup/Lookup).
/// </para>
/// <para>
/// The item has to exist in Jellyfin's library before a client can play it, and channel items are
/// only created when their folder is listed. So this lists the folders on the way (channel list,
/// channel, day) through Jellyfin's own channel manager, which is the same thing a user browsing the
/// menu does, and then reads the item id back.
/// </para>
/// </summary>
public class CatchupLookup
{
    private readonly ILibraryManager _libraryManager;
    private readonly IChannelManager _channelManager;
    private readonly LiveTvService _liveTvService;
    private readonly IEnumerable<IChannel> _channels;
    private readonly IEnumerable<ITunerHost> _tunerHosts;
    private readonly ILogger<CatchupLookup> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="CatchupLookup"/> class.
    /// </summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="channelManager">Jellyfin's channel manager.</param>
    /// <param name="liveTvService">The Live TV service, for the archive channel list.</param>
    /// <param name="channels">All channel plugins; this one picks out the catch-up channel.</param>
    /// <param name="tunerHosts">All tuner hosts; this one picks out ours.</param>
    /// <param name="logger">Logger.</param>
    public CatchupLookup(
        ILibraryManager libraryManager,
        IChannelManager channelManager,
        LiveTvService liveTvService,
        IEnumerable<IChannel> channels,
        IEnumerable<ITunerHost> tunerHosts,
        ILogger<CatchupLookup> logger)
    {
        _libraryManager = libraryManager;
        _channelManager = channelManager;
        _liveTvService = liveTvService;
        _channels = channels;
        _tunerHosts = tunerHosts;
        _logger = logger;
    }

    /// <summary>
    /// Finds the item that plays a guide programme from the archive.
    /// </summary>
    /// <param name="guideChannelId">The Jellyfin id of the Live TV channel the guide shows.</param>
    /// <param name="start">Start of the airing in the guide.</param>
    /// <param name="end">End of the airing in the guide.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The id of the playable item, or null when the archive has nothing for it.</returns>
    public async Task<Guid?> FindAsync(
        Guid guideChannelId,
        DateTimeOffset start,
        DateTimeOffset end,
        CancellationToken cancellationToken)
    {
        var config = Plugin.Instance.Configuration;
        var catchup = _channels.OfType<XtreamCatchupChannel>().FirstOrDefault();
        var host = _tunerHosts.OfType<XtreamTunerHost>().FirstOrDefault();
        if (catchup == null || host == null || !XtreamCatchupChannel.IsEnabled(config))
        {
            return null;
        }

        if (_libraryManager.GetItemById(guideChannelId) is not LiveTvChannel guideChannel)
        {
            return null;
        }

        int providerIndex;
        int streamId;
        if (!host.TryResolveGuideChannel(guideChannel.ExternalId, guideChannel.Number, out providerIndex, out streamId))
        {
            // A channel Jellyfin has renumbered is found by its number, which the host only knows
            // once it has loaded its channels. After a restart that has not happened yet.
            await host.EnsureChannelsLoadedAsync(cancellationToken).ConfigureAwait(false);
            if (!host.TryResolveGuideChannel(guideChannel.ExternalId, guideChannel.Number, out providerIndex, out streamId))
            {
                return null;
            }
        }

        var archive = (await _liveTvService.GetCatchupCapableChannelsAsync(cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(c => c.ProviderIndex == providerIndex && c.StreamId == streamId);
        if (archive == null)
        {
            return null;
        }

        var zone = TimeZoneInfo.Local;
        var now = DateTimeOffset.UtcNow;
        int days = CatchupPlanner.DayCount(config.CatchupDays, archive.TvArchiveDuration);

        // An airing that crosses midnight is listed under the day it starts, but a guide that
        // drifts a little can put it under the other one, so both days are looked at.
        var dayList = new[] { start, end }
            .Select(t => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(t, zone).DateTime))
            .Distinct()
            .Where(d => CatchupPlanner.IsDayOffered(d, days, zone, now))
            .ToList();

        var entries = new List<(long StartUnix, long StopUnix)>();
        foreach (var day in dayList)
        {
            var folder = CatchupItemId.ForDay(providerIndex, streamId, day);
            var listed = await catchup.GetChannelItems(
                new InternalChannelItemQuery { FolderId = folder },
                cancellationToken).ConfigureAwait(false);
            foreach (var item in listed.Items)
            {
                if (CatchupItemId.TryParse(item.Id, out var reference) && reference.Kind == CatchupItemKind.Programme)
                {
                    entries.Add((reference.StartUnix, reference.StopUnix));
                }
            }
        }

        var picked = CatchupLookupMatcher.Pick(entries, start.ToUnixTimeSeconds(), end.ToUnixTimeSeconds());
        if (picked == null)
        {
            return null;
        }

        // A programme over midnight is listed under both days, and Jellyfin keeps the item under
        // whichever folder it filled last, so both are tried.
        var pickedDays = new[] { picked.Value.StartUnix, picked.Value.StopUnix }
            .Select(u => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(u), zone).DateTime))
            .Distinct()
            .ToList();
        var programmeId = CatchupItemId.ForProgramme(providerIndex, streamId, picked.Value.StartUnix, picked.Value.StopUnix);

        // Walk down to the programme so that Jellyfin creates the items on the way.
        var item2 = await WalkDaysAsync(providerIndex, streamId, pickedDays, programmeId, cancellationToken).ConfigureAwait(false);

        if (item2 == null)
        {
            // The archive has it but Jellyfin's cached listing of the day may be older than the
            // programme. Drop the cached listings and walk once more.
            XtreamCatchupChannel.InvalidateListings();
            item2 = await WalkDaysAsync(providerIndex, streamId, pickedDays, programmeId, cancellationToken).ConfigureAwait(false);
        }

        if (item2 == null)
        {
            _logger.LogInformation(
                "Catch-up lookup: found {Programme} in the archive but Jellyfin did not list it as an item",
                programmeId);
        }

        return item2;
    }

    private async Task<Guid?> WalkDaysAsync(int providerIndex, int streamId, IReadOnlyList<DateOnly> days, string programmeId, CancellationToken cancellationToken)
    {
        foreach (var day in days)
        {
            var found = await WalkAsync(providerIndex, streamId, day, programmeId, cancellationToken).ConfigureAwait(false);
            if (found != null)
            {
                return found;
            }
        }

        return null;
    }

    private async Task<Guid?> WalkAsync(int providerIndex, int streamId, DateOnly day, string programmeId, CancellationToken cancellationToken)
    {
        var libraryChannelId = XtreamCatchupChannel.LibraryId(_libraryManager);
        var channelFolder = await ChildAsync(libraryChannelId, Guid.Empty, CatchupItemId.ForChannel(providerIndex, streamId), cancellationToken).ConfigureAwait(false);
        var dayFolder = channelFolder is { } c
            ? await ChildAsync(libraryChannelId, c, CatchupItemId.ForDay(providerIndex, streamId, day), cancellationToken).ConfigureAwait(false)
            : null;
        return dayFolder is { } d
            ? await ChildAsync(libraryChannelId, d, programmeId, cancellationToken).ConfigureAwait(false)
            : null;
    }

    private async Task<Guid?> ChildAsync(Guid libraryChannelId, Guid parentId, string externalId, CancellationToken cancellationToken)
    {
        var query = new InternalItemsQuery
        {
            ChannelIds = new[] { libraryChannelId },
            ParentId = parentId,
        };

        var result = await _channelManager.GetChannelItemsInternal(query, new Progress<double>(), cancellationToken).ConfigureAwait(false);
        var match = result.Items.FirstOrDefault(i => string.Equals(i.ExternalId, externalId, StringComparison.Ordinal));
        return match?.Id;
    }
}
