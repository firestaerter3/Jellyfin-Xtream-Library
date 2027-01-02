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
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Xtream.Library.Client;
using Jellyfin.Xtream.Library.Client.Models;
using Jellyfin.Xtream.Library.Service;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

[Collection("PluginSingletonTests")]
public class CatchupEpgCacheTests
{
    public CatchupEpgCacheTests()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), "test-catchup-epg-cache");
        var appPaths = new Mock<IApplicationPaths>();
        appPaths.Setup(p => p.PluginConfigurationsPath).Returns(tempPath);
        appPaths.Setup(p => p.DataPath).Returns(tempPath);
        appPaths.Setup(p => p.ProgramDataPath).Returns(tempPath);
        appPaths.Setup(p => p.CachePath).Returns(tempPath);
        appPaths.Setup(p => p.LogDirectoryPath).Returns(tempPath);
        appPaths.Setup(p => p.ConfigurationDirectoryPath).Returns(tempPath);
        appPaths.Setup(p => p.TempDirectory).Returns(tempPath);
        appPaths.Setup(p => p.PluginsPath).Returns(tempPath);
        appPaths.Setup(p => p.WebPath).Returns(tempPath);
        appPaths.Setup(p => p.ProgramSystemPath).Returns(tempPath);

        var config = new PluginConfiguration
        {
            Providers = new List<ProviderConfig>
            {
                new()
                {
                    BaseUrl = "http://example.invalid",
                    Username = "user",
                    Password = "password",
                },
            },
        };

        var xmlSerializer = new Mock<IXmlSerializer>();
        xmlSerializer
            .Setup(s => s.DeserializeFromFile(It.IsAny<Type>(), It.IsAny<string>()))
            .Returns(config);
        _ = new Plugin(appPaths.Object, xmlSerializer.Object);
    }

    [Fact]
    public async Task GetProgrammesAsync_KeepsCachedProgrammes_WhenRefreshFails()
    {
        var now = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);
        var initial = new EpgListings
        {
            Listings = new List<EpgProgram>
            {
                new() { Id = "1", Title = "First" },
                new() { Id = "2", Title = "Second" },
            },
        };
        var updated = new EpgListings
        {
            Listings = new List<EpgProgram>
            {
                new() { Id = "3", Title = "Updated" },
            },
        };

        var client = new Mock<IXtreamClient>();
        client
            .SetupSequence(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(initial)
            .ThrowsAsync(new HttpRequestException("temporary outage"))
            .ReturnsAsync(updated);

        var cache = new CatchupEpgCache(client.Object, NullLogger<CatchupEpgCache>.Instance, () => now);

        var first = await cache.GetProgrammesAsync(0, 42, ttlMinutes: 15, CancellationToken.None);
        Assert.Equal(2, first.Count);
        Assert.Equal("First", first[0].Title);

        now = now.AddMinutes(30);
        var duringOutage = await cache.GetProgrammesAsync(0, 42, ttlMinutes: 15, CancellationToken.None);
        Assert.Equal(2, duringOutage.Count);
        Assert.Equal("First", duringOutage[0].Title);

        now = now.AddMinutes(1);
        var afterRecovery = await cache.GetProgrammesAsync(0, 42, ttlMinutes: 15, CancellationToken.None);
        Assert.Single(afterRecovery);
        Assert.Equal("Updated", afterRecovery[0].Title);
    }

    [Fact]
    public async Task GetProgrammesAsync_ReturnsEmpty_WhenInitialFetchFailsWithoutCache()
    {
        var now = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);
        var client = new Mock<IXtreamClient>();
        client
            .Setup(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 99, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("provider down"));

        var cache = new CatchupEpgCache(client.Object, NullLogger<CatchupEpgCache>.Instance, () => now);

        var result = await cache.GetProgrammesAsync(0, 99, ttlMinutes: 15, CancellationToken.None);
        Assert.Empty(result);
    }

    [Fact]
    public async Task GetClockAsync_KeepsPreviousClock_WhenRefreshFails()
    {
        var now = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);
        var atUtc = new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);
        var client = new Mock<IXtreamClient>();
        client
            .SetupSequence(c => c.GetUserAndServerInfoAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlayerApi
            {
                ServerInfo = new ServerInfo
                {
                    Timezone = "Europe/Berlin",
                },
            })
            .ThrowsAsync(new HttpRequestException("temporary outage"));

        var cache = new CatchupEpgCache(client.Object, NullLogger<CatchupEpgCache>.Instance, () => now);

        var first = await cache.GetClockAsync(0, atUtc, manualShiftMinutes: 0, CancellationToken.None);
        Assert.Equal(TimeSpan.FromHours(1), first.Offset);

        now = now.AddHours(7);
        var duringOutage = await cache.GetClockAsync(0, atUtc, manualShiftMinutes: 0, CancellationToken.None);
        Assert.Equal(first, duringOutage);
    }
}
