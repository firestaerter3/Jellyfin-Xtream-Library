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
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Xtream.Library.Service;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Xtream.Library.Tasks;

/// <summary>
/// Removes day folders and programmes from the catch-up channel that the archive no longer covers.
/// Which ones is decided in <see cref="CatchupCleanup"/>; this class only reads and deletes.
/// </summary>
public class CleanCatchupItemsTask : IScheduledTask
{
    private readonly LiveTvService _liveTvService;
    private readonly ILibraryManager _libraryManager;
    private readonly ISessionManager _sessionManager;
    private readonly ILogger<CleanCatchupItemsTask> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="CleanCatchupItemsTask"/> class.
    /// </summary>
    /// <param name="liveTvService">The Live TV service, for the stored channel list.</param>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="sessionManager">The session manager, to leave alone what is being played.</param>
    /// <param name="logger">The logger instance.</param>
    public CleanCatchupItemsTask(
        LiveTvService liveTvService,
        ILibraryManager libraryManager,
        ISessionManager sessionManager,
        ILogger<CleanCatchupItemsTask> logger)
    {
        _liveTvService = liveTvService;
        _libraryManager = libraryManager;
        _sessionManager = sessionManager;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "Clean up Xtream Catch-up";

    /// <inheritdoc />
    public string Key => "XtreamLibraryCatchupCleanup";

    /// <inheritdoc />
    public string Description => "Removes catch-up days and programmes from the library that the provider's archive no longer covers.";

    /// <inheritdoc />
    public string Category => "Xtream Library";

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(progress);

        var config = Plugin.Instance.Configuration;
        if (!XtreamCatchupChannel.IsEnabled(config))
        {
            _logger.LogInformation("Catch-up clean-up: catch-up is switched off, nothing is removed");
            return;
        }

        var channelId = FindChannelId();
        if (channelId == Guid.Empty)
        {
            _logger.LogInformation("Catch-up clean-up: the catch-up channel is not in the library, nothing is removed");
            return;
        }

        // The stored list only. Asking the provider is not worth it for this, and a fault there must
        // never look like an archive that got shorter.
        var channels = await _liveTvService.GetStoredCatchupChannelsAsync(cancellationToken).ConfigureAwait(false);
        if (channels is not { Count: > 0 })
        {
            _logger.LogInformation("Catch-up clean-up: no stored channel list, nothing is removed");
            return;
        }

        var archiveDays = channels
            .GroupBy(c => (c.ProviderIndex, c.StreamId))
            .ToDictionary(g => g.Key, g => g.Max(c => c.TvArchiveDuration));

        Clean(channelId, archiveDays, config.CatchupDays, TimeZoneInfo.Local, DateTimeOffset.UtcNow, progress, cancellationToken);
    }

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => new[]
    {
        // At startup for the folders an older version left behind, daily for the day that expired.
        new TaskTriggerInfo { Type = TaskTriggerInfoType.StartupTrigger },
        new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.DailyTrigger,
            TimeOfDayTicks = new TimeSpan(4, 20, 0).Ticks,
        },
    };

    /// <summary>
    /// The library id of the catch-up channel, or empty when it cannot be told for certain.
    /// <para>
    /// The same calculation Jellyfin makes from the channel name, and then the item itself has to
    /// agree: a channel that is its own channel. The name in the library is not compared, since a
    /// user can change it.
    /// </para>
    /// </summary>
    /// <returns>The channel id, or <see cref="Guid.Empty"/>.</returns>
    internal Guid FindChannelId()
    {
        var id = XtreamCatchupChannel.LibraryId(_libraryManager);
        return id != Guid.Empty && _libraryManager.GetItemById(id) is Channel channel && channel.ChannelId == id
            ? id
            : Guid.Empty;
    }

    /// <summary>
    /// Removes what <see cref="CatchupCleanup.Decide"/> says can go.
    /// <para>
    /// Jellyfin removes a folder together with everything in it. For a day folder that is meant: a
    /// programme in it that can still be played comes back under the right day on the next browse.
    /// A folder that holds something being played, or something unknown, stays.
    /// </para>
    /// </summary>
    /// <param name="channelId">The library id of the catch-up channel.</param>
    /// <param name="archiveDays">Days of archive per provider index and stream id.</param>
    /// <param name="configuredCatchupDays">The <c>CatchupDays</c> setting.</param>
    /// <param name="zone">The zone whose calendar day is meant.</param>
    /// <param name="nowUtc">The current instant.</param>
    /// <param name="progress">Progress.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    internal void Clean(
        Guid channelId,
        IReadOnlyDictionary<(int ProviderIndex, int StreamId), int> archiveDays,
        int configuredCatchupDays,
        TimeZoneInfo zone,
        DateTimeOffset nowUtc,
        IProgress<double> progress,
        CancellationToken cancellationToken)
    {
        // The query returns the channel itself too, since it is its own channel.
        var items = _libraryManager.GetItemList(new InternalItemsQuery
        {
            ChannelIds = new[] { channelId },
            GroupByPresentationUniqueKey = false,
            DtoOptions = new DtoOptions(false) { EnableImages = false, EnableUserData = false },
        }).Where(i => i.Id != channelId).ToList();

        var childIds = items.ToLookup(i => i.ParentId, i => i.Id);
        var candidates = new List<BaseItem>();
        var foldersWithUnknown = new HashSet<Guid>();
        int unknown = 0;
        foreach (var item in items)
        {
            switch (CatchupCleanup.Decide(item.ChannelId, item.ExternalId, channelId, archiveDays, configuredCatchupDays, zone, nowUtc))
            {
                case CatchupItemFate.Remove:
                    candidates.Add(item);
                    break;
                case CatchupItemFate.KeepUnknown:
                    unknown++;
                    foldersWithUnknown.Add(item.ParentId);
                    break;
            }
        }

        // Folders first, since a folder takes its programmes along.
        var removedFolders = new HashSet<Guid>();
        int removed = 0;
        int inUse = 0;
        int failed = 0;
        int done = 0;
        foreach (var candidate in candidates.OrderByDescending(i => i.IsFolder))
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress.Report(100.0 * done++ / candidates.Count);

            if (removedFolders.Contains(candidate.ParentId) || foldersWithUnknown.Contains(candidate.Id))
            {
                continue;
            }

            // Asked again for every item, since a long run leaves time to start one.
            var playing = _sessionManager.Sessions
                .Where(s => s.NowPlayingItem != null)
                .Select(s => s.NowPlayingItem.Id)
                .ToHashSet();
            if (playing.Contains(candidate.Id) || childIds[candidate.Id].Any(playing.Contains))
            {
                inUse++;
                continue;
            }

            // The full item, as Jellyfin's own clean-up of a channel uses.
            var item = _libraryManager.GetItemById(candidate.Id);
            if (item == null)
            {
                continue;
            }

            try
            {
                _libraryManager.DeleteItem(
                    item,
                    new DeleteOptions { DeleteFileLocation = false, DeleteFromExternalProvider = false },
                    false);
            }
            catch (Exception ex)
            {
                failed++;
                _logger.LogWarning(ex, "Catch-up clean-up: could not remove {ExternalId}", candidate.ExternalId);
                continue;
            }

            removed++;
            if (candidate.IsFolder)
            {
                removedFolders.Add(candidate.Id);
                removed += childIds[candidate.Id].Count();
            }
        }

        progress.Report(100);
        _logger.LogInformation(
            "Catch-up clean-up: looked at {Looked} items, removed {Removed} ({Folders} day folders with what was in them), kept {Unknown} with an unknown id and {InUse} in use, {Failed} failed",
            items.Count,
            removed,
            removedFolders.Count,
            unknown,
            inUse,
            failed);

        if (failed > 0)
        {
            // So that Jellyfin shows the task as failed.
            throw new InvalidOperationException($"{failed} catch-up items could not be removed, see the log");
        }
    }
}
