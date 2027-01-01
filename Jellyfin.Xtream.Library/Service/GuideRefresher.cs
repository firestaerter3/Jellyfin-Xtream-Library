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
using System.IO;
using System.Linq;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Model.LiveTv;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// Makes Jellyfin read the plugin's guide again right away.
/// <para>
/// Jellyfin keeps its own copy of an XMLTV guide for an hour, so clearing the plugin's cache alone
/// changes nothing on screen, and running Refresh Guide within that hour reads the old copy.
/// </para>
/// </summary>
public class GuideRefresher
{
    private readonly ITaskManager _taskManager;
    private readonly IServerConfigurationManager _serverConfig;
    private readonly ILogger<GuideRefresher> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="GuideRefresher"/> class.
    /// </summary>
    /// <param name="taskManager">Jellyfin's scheduled task manager.</param>
    /// <param name="serverConfig">The Jellyfin server configuration manager.</param>
    /// <param name="logger">The logger.</param>
    public GuideRefresher(ITaskManager taskManager, IServerConfigurationManager serverConfig, ILogger<GuideRefresher> logger)
    {
        _taskManager = taskManager;
        _serverConfig = serverConfig;
        _logger = logger;
    }

    /// <summary>
    /// Expires Jellyfin's copy of the plugin's guide and starts Refresh Guide.
    /// </summary>
    /// <returns>True when a refresh was started or queued.</returns>
    public virtual bool RefreshNow()
    {
        var sources = _serverConfig.GetConfiguration<LiveTvOptions>(NativeTunerRegistration.LiveTvConfigKey).ListingProviders
            ?? Array.Empty<ListingsProviderInfo>();
        foreach (var source in sources.Where(NativeTunerRegistration.IsPluginGuideSource))
        {
            // Same path as XmlTvListingsProvider in Jellyfin.LiveTv. GetFileName keeps an id
            // with a separator in it from pointing anywhere else.
            var copy = Path.Combine(_serverConfig.ApplicationPaths.CachePath, "xmltv", Path.GetFileName(source.Id + ".xml"));
            try
            {
                // Made old rather than deleted: Jellyfin falls back to it if the new guide
                // cannot be fetched, instead of ending up without one.
                File.SetLastWriteTimeUtc(copy, DateTime.UnixEpoch);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Usually there is no copy yet; anything else only delays the new guide.
                _logger.LogDebug(ex, "Could not expire Jellyfin's copy of the guide");
            }
        }

        // Jellyfin has no such task to run while no tuner is set up.
        var task = _taskManager.ScheduledTasks.FirstOrDefault(
            t => string.Equals(t.ScheduledTask.Key, NativeTunerRegistration.RefreshGuideTaskKey, StringComparison.Ordinal));
        if (task is null)
        {
            return false;
        }

        _taskManager.QueueScheduledTask(task.ScheduledTask, new TaskOptions());
        return true;
    }
}
