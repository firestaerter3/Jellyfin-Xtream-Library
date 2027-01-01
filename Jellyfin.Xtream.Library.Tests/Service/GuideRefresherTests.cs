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
using FluentAssertions;
using Jellyfin.Xtream.Library.Service;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Model.LiveTv;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

public sealed class GuideRefresherTests : IDisposable
{
    private readonly string _cache = Path.Combine(Path.GetTempPath(), "guide-refresher-" + Guid.NewGuid().ToString("N"));
    private readonly Mock<ITaskManager> _tasks = new();
    private readonly GuideRefresher _refresher;

    public GuideRefresherTests()
    {
        Directory.CreateDirectory(Path.Combine(_cache, "xmltv"));
        var paths = new Mock<IServerApplicationPaths>();
        paths.Setup(p => p.CachePath).Returns(_cache);
        var config = new Mock<IServerConfigurationManager>();
        config.Setup(c => c.ApplicationPaths).Returns(paths.Object);
        config.Setup(c => c.GetConfiguration("livetv")).Returns(new LiveTvOptions
        {
            ListingProviders =
            [
                new ListingsProviderInfo { Id = "ours", Type = "xmltv", Path = "http://127.0.0.1:8096/XtreamLibrary/Epg.xml?added-by=xtream-library" },
                new ListingsProviderInfo { Id = "other", Type = "xmltv", Path = "http://example.com/guide.xml" },
            ],
        });
        _refresher = new GuideRefresher(_tasks.Object, config.Object, NullLogger<GuideRefresher>.Instance);
    }

    public void Dispose() => Directory.Delete(_cache, recursive: true);

    private string Copy(string id)
    {
        var path = Path.Combine(_cache, "xmltv", id + ".xml");
        File.WriteAllText(path, "<tv/>");
        return path;
    }

    [Fact]
    public void RefreshNow_ExpiresOnlyTheCopyOfThePluginsGuide_AndRunsRefreshGuide()
    {
        var ours = Copy("ours");
        var other = Copy("other");
        var task = new Mock<IScheduledTask>();
        task.Setup(t => t.Key).Returns("RefreshGuide");
        var worker = new Mock<IScheduledTaskWorker>();
        worker.Setup(w => w.ScheduledTask).Returns(task.Object);
        _tasks.Setup(t => t.ScheduledTasks).Returns([worker.Object]);

        _refresher.RefreshNow().Should().BeTrue();

        File.GetLastWriteTimeUtc(ours).Should().BeBefore(DateTime.UtcNow.AddHours(-1));
        File.ReadAllText(ours).Should().Be("<tv/>", "it is the fallback when the new guide cannot be fetched");
        File.GetLastWriteTimeUtc(other).Should().BeAfter(DateTime.UtcNow.AddHours(-1));
        _tasks.Verify(t => t.QueueScheduledTask(task.Object, It.IsAny<TaskOptions>()), Times.Once);
    }

    [Fact]
    public void RefreshNow_WithoutTheTask_SaysSo()
    {
        _tasks.Setup(t => t.ScheduledTasks).Returns([]);

        _refresher.RefreshNow().Should().BeFalse();
    }
}
