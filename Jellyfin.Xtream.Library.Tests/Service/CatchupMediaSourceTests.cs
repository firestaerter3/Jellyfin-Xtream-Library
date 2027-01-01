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
using Jellyfin.Xtream.Library.Service;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

public class CatchupMediaSourceTests
{
    private static readonly CatchupItemRef OneHour =
        new(CatchupItemKind.Programme, 0, 4711, default, 1_700_000_000, 1_700_003_600);

    [Fact]
    public void ItIsNotAnInfiniteStream()
    {
        // The live tuner sets this true. A recording ends.
        XtreamCatchupChannel.BuildMediaSource("id", "http://host/x.ts", OneHour)
            .IsInfiniteStream.Should().BeFalse();
    }

    [Fact]
    public void TheRuntimeComesFromTheProgrammesOwnWindow()
    {
        // Without a runtime a client cannot draw a seek bar, which is most of the point of being
        // able to watch something that already aired.
        XtreamCatchupChannel.BuildMediaSource("id", "http://host/x.ts", OneHour)
            .RunTimeTicks.Should().Be(TimeSpan.FromHours(1).Ticks);
    }

    [Fact]
    public void ItCarriesNoPlaceholderStreamsWhenNothingWasProbed()
    {
        // The live path invents a video and an audio entry to skip probing. No guessed entries
        // here: with no probe result the list stays empty and Jellyfin finds out for itself where
        // it can.
        var source = XtreamCatchupChannel.BuildMediaSource("id", "http://host/x.ts", OneHour);
        source.MediaStreams.Should().BeNullOrEmpty();
        source.SupportsProbing.Should().BeTrue();
    }

    [Fact]
    public void ItIsServedOverHttpAsTransportStream()
    {
        var source = XtreamCatchupChannel.BuildMediaSource("id", "http://host/x.ts", OneHour);
        source.Protocol.Should().Be(MediaProtocol.Http);
        source.IsRemote.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheContainerIsNamedTs_SoJellyfinFixesCopiedAacForFmp4(bool probed)
    {
        // EncodingHelper adds -bsf:a aac_adtstoasc only for a source container of ts, aac or hls.
        // With "mpegts" ffmpeg stops on copied AAC in fMP4 segments. The same with and without a
        // probe result: the probe must not bring another container name with it.
        var streams = probed
            ? new[]
            {
                new MediaStream { Type = MediaStreamType.Video, Index = -1, Codec = "h264" },
                new MediaStream { Type = MediaStreamType.Audio, Index = -1, Codec = "aac" },
            }
            : null;

        var source = XtreamCatchupChannel.BuildMediaSource("id", "http://host/x.ts", OneHour, streams);

        source.Container.Should().Be("ts");
        source.MediaStreams.Should().HaveCount(probed ? 2 : 0);
    }

    [Fact]
    public void TheSourceIdIsLeftEmptySoJellyfinGivesItAGuid()
    {
        // Jellyfin fills an empty source id with the item's GUID. Its HLS route parses the id as
        // a GUID, so the programme id ("xcu|...") must not be used here.
        XtreamCatchupChannel.BuildMediaSource("xcu|p|0|4711|1|2", "http://host/x.ts", OneHour)
            .Id.Should().BeNullOrEmpty();
    }
}
