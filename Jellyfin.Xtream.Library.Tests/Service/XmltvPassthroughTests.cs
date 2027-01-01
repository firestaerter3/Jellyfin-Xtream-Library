// Copyright (C) 2024  Roland Breitschaft

// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

// An upstream XMLTV that breaks off part way. The reader cannot move past broken markup, so the
// document has to go to the JSON fallback as a whole, and quickly: this build runs under the lock
// every Epg.xml request waits on.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using FluentAssertions;
using Jellyfin.Xtream.Library.Client;
using Jellyfin.Xtream.Library.Client.Models;
using Jellyfin.Xtream.Library.Service;
using Jellyfin.Xtream.Library.Tests.Helpers;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

[Collection("PluginSingletonTests")]
public sealed class XmltvPassthroughTests : IDisposable
{
    private readonly string _tempPath = Path.Combine(Path.GetTempPath(), "test-xmltv-passthrough-" + Guid.NewGuid().ToString("N"));
    private readonly Mock<IXtreamClient> _client = new();
    private readonly LiveTvService _liveTvService;

    public XmltvPassthroughTests()
    {
        var appPaths = new Mock<IApplicationPaths>();
        appPaths.Setup(p => p.PluginConfigurationsPath).Returns(_tempPath);
        appPaths.Setup(p => p.DataPath).Returns(_tempPath);
        appPaths.Setup(p => p.ProgramDataPath).Returns(_tempPath);
        appPaths.Setup(p => p.CachePath).Returns(_tempPath);
        appPaths.Setup(p => p.LogDirectoryPath).Returns(_tempPath);
        appPaths.Setup(p => p.ConfigurationDirectoryPath).Returns(_tempPath);
        appPaths.Setup(p => p.TempDirectory).Returns(_tempPath);
        appPaths.Setup(p => p.PluginsPath).Returns(_tempPath);
        appPaths.Setup(p => p.WebPath).Returns(_tempPath);
        appPaths.Setup(p => p.ProgramSystemPath).Returns(_tempPath);
        var xmlSerializer = new Mock<IXmlSerializer>();
        xmlSerializer
            .Setup(s => s.DeserializeFromFile(It.IsAny<Type>(), It.IsAny<string>()))
            .Returns(new PluginConfiguration());
        _ = new Plugin(appPaths.Object, xmlSerializer.Object);

        var config = Plugin.Instance.Configuration;
        config.Providers.Add(TestDataBuilder.CreateProviderConfig());
        config.EnableLiveTv = true;
        config.EnableEpg = true;
        config.EnableChannelNameCleaning = false;

        var serverAppPaths = new Mock<IServerApplicationPaths>();
        serverAppPaths.Setup(p => p.DataPath).Returns(_tempPath);
        var appHost = new Mock<IServerApplicationHost>();
        appHost.Setup(h => h.GetApiUrlForLocalAccess(It.IsAny<System.Net.IPAddress>(), It.IsAny<bool>()))
            .Returns("http://127.0.0.1:8096");
        _liveTvService = new LiveTvService(_client.Object, new Mock<IDispatcharrClient>().Object, serverAppPaths.Object, appHost.Object, NullLogger<LiveTvService>.Instance);
    }

    public void Dispose()
    {
        _liveTvService.Dispose();
        if (Directory.Exists(_tempPath))
        {
            Directory.Delete(_tempPath, recursive: true);
        }
    }

    private static string XmltvTime(DateTimeOffset t) => t.UtcDateTime.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture) + " +0000";

    [Fact]
    public async Task AProgrammeListedTwiceWithAnOffsetAppearsOnce()
    {
        // Tivione's feed through Dispatcharr lists NPO 1 twice, 15 minutes apart, and Jellyfin
        // showed every programme twice, overlapping (homelab-ops #550).
        var t = DateTimeOffset.UtcNow.AddMinutes(-10);
        _client
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo> { new() { StreamId = 1, Num = 1, Name = "NPO 1", EpgChannelId = "1" } });
        string P(int from, int to, string title) =>
            $"<programme start=\"{XmltvTime(t.AddMinutes(from))}\" stop=\"{XmltvTime(t.AddMinutes(to))}\" channel=\"1\"><title>{title}</title></programme>";
        _client
            .Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("<tv>"
                + P(0, 50, "Zussen") + P(50, 105, "Ik Vertrek") + P(105, 125, "Mickey") + P(125, 145, "Mickey")
                + P(15, 70, "Zussen") + P(70, 120, "Ik Vertrek")
                + "</tv>");

        var xml = await _liveTvService.GetXmltvEpgAsync(CancellationToken.None);

        var titles = XDocument.Parse(xml).Descendants("programme").Select(p => p.Element("title")!.Value).ToList();
        titles.Should().Equal(new[] { "Zussen", "Ik Vertrek", "Mickey", "Mickey" },
            "the second listing repeats overlapping programmes; back-to-back episodes of the same series stay");
    }

    // GitHub #196. Jellyfin stores a copy of every programme image per programme under
    // metadata/livetv, so a setting leaves them out. Channel logos have to stay.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProgrammeIconsFollowTheSettingWhileChannelLogosStay(bool include)
    {
        Plugin.Instance.Configuration.IncludeProgramImages = include;
        Plugin.Instance.Configuration.PreferPortraitProgramImages = false;
        var t = DateTimeOffset.UtcNow.AddMinutes(-10);
        _client
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo> { new() { StreamId = 1, Num = 1, Name = "NPO 1", EpgChannelId = "1", StreamIcon = "http://logos/npo1.png" } });
        _client
            .Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("<tv>"
                + $"<programme start=\"{XmltvTime(t)}\" stop=\"{XmltvTime(t.AddMinutes(30))}\" channel=\"1\"><title>Journaal</title><icon src=\"http://img/journaal.jpg\" /><image type=\"backdrop\">http://img/bg.jpg</image></programme>"
                + "</tv>");

        var xml = await _liveTvService.GetXmltvEpgAsync(CancellationToken.None);

        var doc = XDocument.Parse(xml);
        doc.Descendants("channel").Single().Element("icon").Should().NotBeNull("the channel logo is not a programme image");
        var programme = doc.Descendants("programme").Single();
        programme.Element("title")!.Value.Should().Be("Journaal");
        if (include)
        {
            programme.Element("icon")!.Attribute("src")!.Value.Should().Be("http://img/journaal.jpg");
            programme.Element("image")!.Value.Should().Be("http://img/bg.jpg");
        }
        else
        {
            programme.Element("icon").Should().BeNull();
            programme.Element("image").Should().BeNull();
        }
    }

    [Fact]
    public async Task AProgrammeWithoutAReadableStartIsNotTreatedAsADuplicate()
    {
        var t = DateTimeOffset.UtcNow.AddMinutes(-10);
        _client
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo> { new() { StreamId = 1, Num = 1, Name = "NPO 1", EpgChannelId = "1" } });
        _client
            .Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("<tv>"
                + $"<programme start=\"bad\" stop=\"{XmltvTime(t.AddMinutes(120))}\" channel=\"1\"><title>Nieuws</title></programme>"
                + $"<programme start=\"{XmltvTime(t.AddMinutes(60))}\" stop=\"{XmltvTime(t.AddMinutes(70))}\" channel=\"1\"><title>Nieuws</title></programme>"
                + "</tv>");

        var xml = await _liveTvService.GetXmltvEpgAsync(CancellationToken.None);

        XDocument.Parse(xml).Descendants("programme").Should().HaveCount(2,
            "an unreadable start must not become a span from 1970 that covers the later programme");
    }

    // GitHub #147. LiveTv.m3u carries the provider's tvg-id, Epg.xml its own xtream_ ids, so
    // Jellyfin's M3U tuner cannot match them by id and falls back to number, then name. Two
    // channels that clean to the same name then share one guide. The number has to be in both.
    [Fact]
    public async Task EveryEpgChannelCarriesTheSameNumberAsTheM3U()
    {
        var channels = new List<LiveStreamInfo>
        {
            new() { StreamId = 1, Num = 5, Name = "Same Name", EpgChannelId = "one.uk" },
            new() { StreamId = 2, Num = 9, Name = "Same Name", EpgChannelId = "two.uk" },
        };
        _client
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(channels);
        _client
            .Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);

        var xml = await _liveTvService.GetXmltvEpgAsync(CancellationToken.None);
        var m3u = LiveTvService.GenerateM3U(channels, Plugin.Instance.Configuration, catchupOnly: false, "http://127.0.0.1:8096", new Dictionary<int, string>());

        var numberByEpgId = XDocument.Parse(xml).Descendants("channel").ToDictionary(
            c => c.Attribute("id")!.Value,
            c => c.Elements("display-name").Select(d => d.Value).Last());
        var m3uNumbers = Regex.Matches(m3u, "tvg-chno=\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToList();

        numberByEpgId.Should().HaveCount(2);
        numberByEpgId.Values.Should().BeEquivalentTo(m3uNumbers, "the guide and the playlist have to agree on every channel number");
        numberByEpgId[XtreamTunerHost.BuildChannelId(0, 1)].Should().NotBe(numberByEpgId[XtreamTunerHost.BuildChannelId(0, 2)]);
        XDocument.Parse(xml).Descendants("channel").Select(c => c.Element("display-name")!.Value)
            .Should().OnlyContain(n => n == "Same Name", "the first display-name stays the name Jellyfin shows");
    }

    [Fact]
    public async Task ACutOffXmltvFallsBackToTheJsonGuideInsteadOfHanging()
    {
        var now = DateTimeOffset.UtcNow;
        _client
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo> { new() { StreamId = 1, Num = 1, Name = "A", EpgChannelId = "a" } });
        _client
            .Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("<tv>"
                + $"<programme start=\"{XmltvTime(now.AddMinutes(-30))}\" stop=\"{XmltvTime(now.AddMinutes(30))}\" channel=\"a\"><title>On now</title></programme>"
                + $"<programme start=\"{XmltvTime(now.AddMinutes(30))}\" stop=\"{XmltvTime(now.AddMinutes(90))}\" channel=\"a\"><title>Up next</title></programme>"
                + "<programme start=");
        _client
            .Setup(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EpgListings
            {
                Listings = new List<EpgProgram>
                {
                    new()
                    {
                        StartTimestamp = now.AddMinutes(-30).ToUnixTimeSeconds(),
                        StopTimestamp = now.AddMinutes(30).ToUnixTimeSeconds(),
                        Title = "T24gbm93",
                        Description = string.Empty,
                    },
                },
            });

        var build = Task.Run(() => _liveTvService.GetXmltvEpgAsync(CancellationToken.None));
        var finished = await Task.WhenAny(build, Task.Delay(TimeSpan.FromSeconds(20))) == build;

        finished.Should().BeTrue("a broken document must not keep the EPG lock forever");
        var xml = await build;
        Regex.Matches(xml, "On now").Should().HaveCount(1, "what the broken pass appended is taken out again before the fallback adds its own");
    }

    [Fact]
    public async Task EveryChannelSharingAnEpgIdGetsTheProgrammes()
    {
        var t = DateTimeOffset.UtcNow.AddMinutes(-10);
        _client
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo>
            {
                new() { StreamId = 1, Num = 1, Name = "TF1 HD", EpgChannelId = "tf1.fr" },
                new() { StreamId = 2, Num = 2, Name = "TF1 4K", EpgChannelId = "TF1.fr" },
            });
        string P(int from, int to) =>
            $"<programme start=\"{XmltvTime(t.AddMinutes(from))}\" stop=\"{XmltvTime(t.AddMinutes(to))}\" channel=\"tf1.fr\"><title>Journal</title></programme>";
        _client
            .Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("<tv>" + P(0, 40) + P(15, 55) + "</tv>");

        var xml = await _liveTvService.GetXmltvEpgAsync(CancellationToken.None);

        XDocument.Parse(xml).Descendants("programme").Select(p => p.Attribute("channel")!.Value).Should().BeEquivalentTo(
            new[] { XtreamTunerHost.BuildChannelId(0, 1), XtreamTunerHost.BuildChannelId(0, 2) },
            "both channels need the programme, and the overlapping repeat is left out of both");
        _client.Verify(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ChannelsTheXmltvLeavesOutAreFetchedOncePerEpgId()
    {
        var now = DateTimeOffset.UtcNow;
        _client
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo>
            {
                new() { StreamId = 1, Num = 1, Name = "Listed", EpgChannelId = "listed" },
                new() { StreamId = 2, Num = 2, Name = "Unlisted HD", EpgChannelId = "unlisted" },
                new() { StreamId = 3, Num = 3, Name = "Unlisted 4K", EpgChannelId = "unlisted" },
                new() { StreamId = 4, Num = 4, Name = "Listed, nothing in the window", EpgChannelId = "old" },
                new() { StreamId = 5, Num = 5, Name = "No id", EpgChannelId = string.Empty },
            });
        string P(int from, string channel) =>
            $"<programme start=\"{XmltvTime(now.AddMinutes(from))}\" stop=\"{XmltvTime(now.AddMinutes(from + 60))}\" channel=\"{channel}\"><title>From XMLTV</title></programme>";
        _client
            .Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("<tv>" + P(-30, "listed") + P(-600, "old") + "</tv>");
        _client
            .Setup(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new EpgListings
            {
                Listings = new List<EpgProgram>
                {
                    new()
                    {
                        StartTimestamp = now.AddMinutes(-30).ToUnixTimeSeconds(),
                        StopTimestamp = now.AddMinutes(30).ToUnixTimeSeconds(),
                        Title = "RnJvbSBKU09O",
                    },
                },
            });

        var xml = await _liveTvService.GetXmltvEpgAsync(CancellationToken.None);

        var programmes = XDocument.Parse(xml).Descendants("programme").ToLookup(p => p.Element("title")!.Value, p => p.Attribute("channel")!.Value);
        programmes["From XMLTV"].Should().Equal(XtreamTunerHost.BuildChannelId(0, 1));
        programmes["From JSON"].Should().BeEquivalentTo(new[] { XtreamTunerHost.BuildChannelId(0, 2), XtreamTunerHost.BuildChannelId(0, 3) });
        _client.Verify(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 2, It.IsAny<CancellationToken>()), Times.Once);
        _client.Verify(
            c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Once,
            "one request per id, none for a listed channel or one without an id");
    }

    [Fact]
    public async Task TwoProvidersReusingTheSameEpgChannelIdDoNotCrossOverTheProgramme()
    {
        var config = Plugin.Instance.Configuration;
        var providerA = config.Providers[0];
        var providerB = TestDataBuilder.CreateProviderConfig(baseUrl: "http://other.example.com");
        config.Providers.Add(providerB);

        var now = DateTimeOffset.UtcNow;
        var baseUrlA = providerA.BaseUrl;
        var baseUrlB = providerB.BaseUrl;

        _client
            .Setup(c => c.GetAllLiveStreamsAsync(It.Is<ConnectionInfo>(conn => conn.BaseUrl == baseUrlA), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo> { new() { StreamId = 1, Num = 1, Name = "A", EpgChannelId = "shared" } });
        _client
            .Setup(c => c.GetAllLiveStreamsAsync(It.Is<ConnectionInfo>(conn => conn.BaseUrl == baseUrlB), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo> { new() { StreamId = 1, Num = 1, Name = "B", EpgChannelId = "shared" } });

        _client
            .Setup(c => c.GetXmltvAsync(It.Is<ConnectionInfo>(conn => conn.BaseUrl == baseUrlA), It.IsAny<CancellationToken>()))
            .ReturnsAsync("<tv>"
                + $"<programme start=\"{XmltvTime(now.AddMinutes(-30))}\" stop=\"{XmltvTime(now.AddMinutes(30))}\" channel=\"shared\"><title>From A</title></programme>"
                + "</tv>");
        _client
            .Setup(c => c.GetXmltvAsync(It.Is<ConnectionInfo>(conn => conn.BaseUrl == baseUrlB), It.IsAny<CancellationToken>()))
            .ReturnsAsync("<tv>"
                + $"<programme start=\"{XmltvTime(now.AddMinutes(-30))}\" stop=\"{XmltvTime(now.AddMinutes(30))}\" channel=\"shared\"><title>From B</title></programme>"
                + "</tv>");

        var xml = await _liveTvService.GetXmltvEpgAsync(CancellationToken.None);

        xml.Should().Contain("From A").And.Contain("From B", "each provider's own programme must reach its own channel");
        Regex.Matches(xml, "<programme").Should().HaveCount(2, "neither provider's programme is dropped or duplicated onto the other's channel");

        var programmes = XDocument.Parse(xml).Descendants("programme");
        programmes.Single(p => p.Element("title")?.Value == "From A")
            .Attribute("channel")!.Value.Should().Be(XtreamTunerHost.BuildChannelId(0, 1), "provider A's programme must be rewritten to provider A's channel, not provider B's");
        programmes.Single(p => p.Element("title")?.Value == "From B")
            .Attribute("channel")!.Value.Should().Be(XtreamTunerHost.BuildChannelId(1, 1), "provider B's programme must be rewritten to provider B's channel, not provider A's");
    }

    [Fact]
    public async Task AProviderWithABrokenXmltvStillGetsTheJsonFallbackWhileAnotherProvidersGuideIsUnaffected()
    {
        // One provider's aggregate written count must not mask another provider's parse failure:
        // provider A's successful programmes padding out the total used to suppress the JSON
        // fallback that provider B's broken XMLTV still needed.
        var config = Plugin.Instance.Configuration;
        var providerA = config.Providers[0];
        var providerB = TestDataBuilder.CreateProviderConfig(baseUrl: "http://other.example.com");
        config.Providers.Add(providerB);

        var now = DateTimeOffset.UtcNow;
        var baseUrlA = providerA.BaseUrl;
        var baseUrlB = providerB.BaseUrl;

        _client
            .Setup(c => c.GetAllLiveStreamsAsync(It.Is<ConnectionInfo>(conn => conn.BaseUrl == baseUrlA), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo> { new() { StreamId = 1, Num = 1, Name = "A", EpgChannelId = "a" } });
        _client
            .Setup(c => c.GetAllLiveStreamsAsync(It.Is<ConnectionInfo>(conn => conn.BaseUrl == baseUrlB), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo> { new() { StreamId = 1, Num = 1, Name = "B", EpgChannelId = "b" } });

        _client
            .Setup(c => c.GetXmltvAsync(It.Is<ConnectionInfo>(conn => conn.BaseUrl == baseUrlA), It.IsAny<CancellationToken>()))
            .ReturnsAsync("<tv>"
                + $"<programme start=\"{XmltvTime(now.AddMinutes(-30))}\" stop=\"{XmltvTime(now.AddMinutes(30))}\" channel=\"a\"><title>From A</title></programme>"
                + "</tv>");
        _client
            .Setup(c => c.GetXmltvAsync(It.Is<ConnectionInfo>(conn => conn.BaseUrl == baseUrlB), It.IsAny<CancellationToken>()))
            .ReturnsAsync("<tv>"
                + $"<programme start=\"{XmltvTime(now.AddMinutes(-30))}\" stop=\"{XmltvTime(now.AddMinutes(30))}\" channel=\"b\"><title>Never reached</title></programme>"
                + "<programme start=");
        _client
            .Setup(c => c.GetSimpleDataTableAsync(It.Is<ConnectionInfo>(conn => conn.BaseUrl == baseUrlB), 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EpgListings
            {
                Listings = new List<EpgProgram>
                {
                    new()
                    {
                        StartTimestamp = now.AddMinutes(-30).ToUnixTimeSeconds(),
                        StopTimestamp = now.AddMinutes(30).ToUnixTimeSeconds(),
                        Title = "RnJvbSBKU09O",
                        Description = string.Empty,
                    },
                },
            });

        var xml = await _liveTvService.GetXmltvEpgAsync(CancellationToken.None);

        xml.Should().Contain("From A", "provider A's successful XMLTV pass-through must be unaffected by provider B's broken document");
        xml.Should().NotContain("Never reached", "the broken fragment's partial output must be discarded, not left dangling");
        xml.Should().Contain("From JSON", "provider B must still fall back to its JSON EPG even though provider A's programmes made the aggregate passthrough count non-zero");
        _client.Verify(
            c => c.GetSimpleDataTableAsync(It.Is<ConnectionInfo>(conn => conn.BaseUrl == baseUrlA), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "provider A's XMLTV already succeeded, so it must not also be re-fetched through the JSON fallback");
    }
}
