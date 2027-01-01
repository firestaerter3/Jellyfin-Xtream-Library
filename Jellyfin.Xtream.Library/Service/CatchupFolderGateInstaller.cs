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
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// Puts <see cref="CatchupFolderGate"/> in front of Jellyfin's channel manager while the server runs.
/// <para>
/// Through <see cref="BaseItem.ChannelManager"/>, which is what a folder asks for its content
/// (<c>/Items</c>), and not in the service collection: Jellyfin casts the registered manager to its
/// own class in several places, so replacing that one breaks playback. The <c>/Channels/{id}/Items</c>
/// route uses the registered manager and does not pass here.
/// </para>
/// </summary>
public sealed class CatchupFolderGateInstaller : IHostedService
{
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(60);

    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<CatchupFolderGateInstaller> _logger;
    private CatchupFolderGate? _gate;

    /// <summary>
    /// Initializes a new instance of the <see cref="CatchupFolderGateInstaller"/> class.
    /// </summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="logger">The logger.</param>
    public CatchupFolderGateInstaller(ILibraryManager libraryManager, ILogger<CatchupFolderGateInstaller> logger)
    {
        _libraryManager = libraryManager;
        _logger = logger;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        // Jellyfin sets the property before it starts the hosted services.
        if (BaseItem.ChannelManager is not { } current)
        {
            _logger.LogWarning("Catch-up: Jellyfin has no channel manager yet; a folder opened for the first time can show up empty");
            return Task.CompletedTask;
        }

        // PublicationOnly keeps no exception, so a lookup that failed is tried again on the next request.
        var ownChannelId = new Lazy<Guid>(
            () => XtreamCatchupChannel.LibraryId(_libraryManager),
            LazyThreadSafetyMode.PublicationOnly);
        _gate = new CatchupFolderGate(current, () => ownChannelId.Value, _logger, MaxWait);
        BaseItem.ChannelManager = _gate;
        _logger.LogInformation("Catch-up: requests for the same folder now run one after the other");
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        // Only when nobody else put something in front of it in the meantime.
        if (_gate is not null && ReferenceEquals(BaseItem.ChannelManager, _gate))
        {
            BaseItem.ChannelManager = _gate.Inner;
        }

        _gate = null;
        return Task.CompletedTask;
    }
}
