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
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// Lets requests for the same catch-up folder run one after the other.
/// <para>
/// Jellyfin writes its cache file for a channel folder first and creates the items after that,
/// which takes seconds for a day of programmes. A second request in that time finds the cache file,
/// skips the plugin and reads a library that does not have the items yet, so it answers with an
/// empty folder. Moonfin sends two requests for every folder it opens, one for subfolders and one
/// for the rest, and showed "This folder is empty" for a day it opened for the first time.
/// </para>
/// <para>
/// Only our own channel waits. Everything else goes straight to Jellyfin's own manager.
/// </para>
/// </summary>
public sealed class CatchupFolderGate : IChannelManager
{
    private readonly IChannelManager _inner;
    private readonly Func<Guid> _ownChannelId;
    private readonly ILogger _logger;
    private readonly TimeSpan _maxWait;
    private readonly Dictionary<Guid, Entry> _entries = new();
    private readonly object _sync = new();
    private readonly AsyncLocal<Hold?> _holds = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="CatchupFolderGate"/> class.
    /// </summary>
    /// <param name="inner">Jellyfin's channel manager.</param>
    /// <param name="ownChannelId">Gives the library id of the catch-up channel.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="maxWait">How long a request waits before it goes ahead anyway. A stuck request
    /// must not block a folder for good; going ahead is what Jellyfin does without this class.</param>
    public CatchupFolderGate(IChannelManager inner, Func<Guid> ownChannelId, ILogger logger, TimeSpan maxWait)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _ownChannelId = ownChannelId ?? throw new ArgumentNullException(nameof(ownChannelId));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _maxWait = maxWait;
    }

    /// <summary>Gets the manager behind this one.</summary>
    internal IChannelManager Inner => _inner;

    /// <summary>Gets the number of folders with a request running or waiting, for tests.</summary>
    internal int ActiveFolders
    {
        get
        {
            lock (_sync)
            {
                return _entries.Count;
            }
        }
    }

    /// <inheritdoc />
    public Task<QueryResult<BaseItem>> GetChannelItemsInternal(InternalItemsQuery query, IProgress<double> progress, CancellationToken cancellationToken)
        => RunAsync(query, () => _inner.GetChannelItemsInternal(query, progress, cancellationToken), cancellationToken);

    /// <inheritdoc />
    public Task<QueryResult<BaseItemDto>> GetChannelItems(InternalItemsQuery query, CancellationToken cancellationToken)
        => RunAsync(query, () => _inner.GetChannelItems(query, cancellationToken), cancellationToken);

    /// <inheritdoc />
    public ChannelFeatures GetChannelFeatures(Guid? id) => _inner.GetChannelFeatures(id);

    /// <inheritdoc />
    public ChannelFeatures[] GetAllChannelFeatures() => _inner.GetAllChannelFeatures();

    /// <inheritdoc />
    public bool EnableMediaSourceDisplay(BaseItem item) => _inner.EnableMediaSourceDisplay(item);

    /// <inheritdoc />
    public bool CanDelete(BaseItem item) => _inner.CanDelete(item);

    /// <inheritdoc />
    public Task DeleteItem(BaseItem item) => _inner.DeleteItem(item);

    /// <inheritdoc />
    public Channel GetChannel(string id) => _inner.GetChannel(id);

    /// <inheritdoc />
    public Task<QueryResult<Channel>> GetChannelsInternalAsync(ChannelQuery query) => _inner.GetChannelsInternalAsync(query);

    /// <inheritdoc />
    public Task<QueryResult<BaseItemDto>> GetChannelsAsync(ChannelQuery query) => _inner.GetChannelsAsync(query);

    /// <inheritdoc />
    public Task<QueryResult<BaseItemDto>> GetLatestChannelItems(InternalItemsQuery query, CancellationToken cancellationToken)
        => _inner.GetLatestChannelItems(query, cancellationToken);

    /// <inheritdoc />
    public Task<QueryResult<BaseItem>> GetLatestChannelItemsInternal(InternalItemsQuery query, CancellationToken cancellationToken)
        => _inner.GetLatestChannelItemsInternal(query, cancellationToken);

    /// <inheritdoc />
    public IEnumerable<MediaSourceInfo> GetStaticMediaSources(BaseItem item, CancellationToken cancellationToken)
        => _inner.GetStaticMediaSources(item, cancellationToken);

    /// <summary>
    /// The folder to wait on, or null when the query is not for our channel or that cannot be told.
    /// </summary>
    private Guid? FolderOf(InternalItemsQuery query)
    {
        if (query?.ChannelIds is not { Count: > 0 } channelIds)
        {
            return null;
        }

        Guid own;
        try
        {
            own = _ownChannelId();
        }
#pragma warning disable CA1031 // This runs for every channel, so a failure here must not break browsing.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _logger.LogWarning(ex, "Could not look up the id of the catch-up channel; this request does not wait for others");
            return null;
        }

        if (own == Guid.Empty || channelIds[0] != own)
        {
            return null;
        }

        // The top level is asked for with the channel as parent, or without a parent.
        return query.ParentId == Guid.Empty ? own : query.ParentId;
    }

    private bool IsHeldByCaller(Guid folder)
    {
        for (var hold = _holds.Value; hold is not null; hold = hold.Outer)
        {
            if (hold.Active && hold.Folder == folder)
            {
                return true;
            }
        }

        return false;
    }

    private async Task<T> RunAsync<T>(InternalItemsQuery query, Func<Task<T>> run, CancellationToken cancellationToken)
    {
        // Read before the call: Jellyfin changes the query while it runs. A request made while
        // filling this same folder goes ahead: it would wait for the request that waits for it.
        if (FolderOf(query) is not { } folder || IsHeldByCaller(folder))
        {
            return await run().ConfigureAwait(false);
        }

        Entry? entry;
        lock (_sync)
        {
            if (!_entries.TryGetValue(folder, out entry))
            {
                entry = new Entry();
                _entries[folder] = entry;
            }

            entry.Users++;
        }

        Hold? hold = null;
        try
        {
            if (await entry.Turn.WaitAsync(_maxWait, cancellationToken).ConfigureAwait(false))
            {
                // Released holds are left out, so the chain cannot grow through work that starts new work.
                var outer = _holds.Value;
                while (outer is { Active: false })
                {
                    outer = outer.Outer;
                }

                hold = new Hold(folder, outer);
                _holds.Value = hold;
            }
            else
            {
                _logger.LogWarning(
                    "Catch-up folder {FolderId} was still being filled after {Seconds} s; its list can be incomplete",
                    folder,
                    _maxWait.TotalSeconds);
            }

            return await run().ConfigureAwait(false);
        }
        finally
        {
            if (hold is not null)
            {
                // Before the release. Work started during the call keeps a copy of the context, and
                // must wait like any other request from here on.
                hold.Active = false;
                entry.Turn.Release();
            }

            lock (_sync)
            {
                if (--entry.Users == 0)
                {
                    _entries.Remove(folder);
                    entry.Turn.Dispose();
                }
            }
        }
    }

    /// <summary>A folder this call chain holds, and the ones it held before that.</summary>
    private sealed class Hold
    {
        private volatile bool _active = true;

        public Hold(Guid folder, Hold? outer)
        {
            Folder = folder;
            Outer = outer;
        }

        public Guid Folder { get; }

        public Hold? Outer { get; }

        public bool Active
        {
            get => _active;
            set => _active = value;
        }
    }

    private sealed class Entry
    {
        public SemaphoreSlim Turn { get; } = new(1, 1);

        public int Users { get; set; }
    }
}
