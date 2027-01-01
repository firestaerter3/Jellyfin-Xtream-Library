// Copyright (C) 2024  Roland Breitschaft

// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

// GitHub #108. A finished programme is finite, which is exactly where it differs from the live
// tuner's media source. Copying the live shape would give a stream with no end and no runtime,
// and a client with no seek bar.

using System;
using FluentAssertions;

using System;
using System.IO;
using FluentAssertions;
using Jellyfin.Xtream.Library.Service;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Serialization;
using Moq;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

/// <summary>
/// Jellyfin keeps a folder's listing for three hours and offers no way to drop it, so the lookup
/// changes the cache key of the catch-up channel when the archive has a programme that the cached
/// listing lacks.
/// </summary>
[Collection("PluginSingletonTests")]
public class CatchupListingCacheTests
{
    public CatchupListingCacheTests()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), "claude", "test-catchup-listing-cache");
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
        var xmlSerializer = new Mock<IXmlSerializer>();
        xmlSerializer
            .Setup(s => s.DeserializeFromFile(It.IsAny<Type>(), It.IsAny<string>()))
            .Returns(new PluginConfiguration());
        _ = new Plugin(appPaths.Object, xmlSerializer.Object);
    }

    [Fact]
    public void InvalidatingChangesTheCacheKey()
    {
        var channel = new XtreamCatchupChannel(null!, null!, null!, null!);
        var before = channel.GetCacheKey(null);

        XtreamCatchupChannel.InvalidateListings();

        channel.GetCacheKey(null).Should().NotBe(before);
    }

    [Fact]
    public void TheCacheKeyIsStableUntilInvalidated()
    {
        var channel = new XtreamCatchupChannel(null!, null!, null!, null!);
        channel.GetCacheKey(null).Should().Be(channel.GetCacheKey("someone"));
    }
}
