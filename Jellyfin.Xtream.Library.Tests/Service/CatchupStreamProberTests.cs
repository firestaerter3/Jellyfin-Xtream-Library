// Copyright (C) 2024  Roland Breitschaft

// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

// GitHub #108. A finished programme is finite, which is exactly where it differs from the live
// tuner's media source. Copying the live shape would give a stream with no end and no runtime,
// and a client with no seek bar.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Jellyfin.Xtream.Library.Service;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

public class CatchupStreamProberTests
{
    private const string Url = "http://host.invalid/timeshift/username/password/60/2024-01-01:10-00/4711.ts";
    private const string Key = "xcu|p|0|4711|1700000000|1700003600";

    private static readonly CatchupItemRef OneHour =
        new(CatchupItemKind.Programme, 0, 4711, default, 1_700_000_000, 1_700_003_600);

    private sealed class CapturingLogger : ILogger<CatchupStreamProber>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Lines { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add((logLevel, formatter(state, exception), exception));
    }

    private static MediaInfo Probed() => new()
    {
        MediaStreams = new List<MediaStream>
        {
            // A data stream first, as Dispatcharr's MPEG-TS has it.
            new() { Type = MediaStreamType.Data, Index = 0 },
            new() { Type = MediaStreamType.Video, Index = 1, Codec = "h264", Width = 1280, Height = 720, RealFrameRate = 50f, Profile = "High", Level = 31 },
            new() { Type = MediaStreamType.Audio, Index = 2, Codec = "aac", Channels = 2, SampleRate = 48000 },
            new() { Type = MediaStreamType.Audio, Index = 3, Codec = "mp2", Channels = 2 },
            new() { Type = MediaStreamType.Subtitle, Index = 4, Codec = "dvb_subtitle" },
        },
    };

    private static Mock<IMediaEncoder> Encoder(Func<MediaInfoRequest, Task<MediaInfo>> probe)
    {
        var mock = new Mock<IMediaEncoder>();
        mock.Setup(e => e.GetMediaInfo(It.IsAny<MediaInfoRequest>(), It.IsAny<CancellationToken>()))
            .Returns((MediaInfoRequest r, CancellationToken _) => probe(r));
        return mock;
    }

    private static CatchupStreamProber Prober(Mock<IMediaEncoder> encoder, ILogger<CatchupStreamProber> logger, Func<DateTimeOffset>? now = null, TimeSpan? timeout = null)
        => new(encoder.Object, logger, now ?? (() => DateTimeOffset.UtcNow), timeout ?? TimeSpan.FromSeconds(5));

    [Fact]
    public async Task TheReturnedSourceCarriesTheProbedVideoAndAudio()
    {
        var encoder = Encoder(_ => Task.FromResult(Probed()));
        var prober = Prober(encoder, new CapturingLogger());

        var streams = await prober.GetStreamsAsync(Key, Url, CancellationToken.None);
        var source = XtreamCatchupChannel.BuildMediaSource(Key, Url, OneHour, streams);

        source.MediaStreams.Should().HaveCount(2);
        var video = source.MediaStreams.Single(s => s.Type == MediaStreamType.Video);
        video.Codec.Should().Be("h264");
        video.Width.Should().Be(1280);
        source.MediaStreams.Single(s => s.Type == MediaStreamType.Audio).Codec.Should().Be("aac");
        source.SupportsProbing.Should().BeFalse("there is nothing left for Jellyfin to probe");
    }

    [Fact]
    public async Task IndexesAreMinusOneSoNoMapOptionIsBuilt()
    {
        var encoder = Encoder(_ => Task.FromResult(Probed()));
        var streams = await Prober(encoder, new CapturingLogger()).GetStreamsAsync(Key, Url, CancellationToken.None);

        streams!.Should().OnlyContain(s => s.Index == -1);
    }

    [Fact]
    public async Task ASecondAskForTheSameProgrammeDoesNotProbeAgain()
    {
        var encoder = Encoder(_ => Task.FromResult(Probed()));
        var prober = Prober(encoder, new CapturingLogger());

        await prober.GetStreamsAsync(Key, Url, CancellationToken.None);
        var second = await prober.GetStreamsAsync(Key, Url, CancellationToken.None);

        second.Should().NotBeNull();
        encoder.Verify(e => e.GetMediaInfo(It.IsAny<MediaInfoRequest>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task EachCallerGetsItsOwnStreamObjects()
    {
        // Jellyfin changes the objects it is given (default track indexes, for one).
        var encoder = Encoder(_ => Task.FromResult(Probed()));
        var prober = Prober(encoder, new CapturingLogger());

        var first = await prober.GetStreamsAsync(Key, Url, CancellationToken.None);
        first![0].Codec = "changed";
        var second = await prober.GetStreamsAsync(Key, Url, CancellationToken.None);

        second![0].Codec.Should().Be("h264");
    }

    [Fact]
    public async Task AsksAtTheSameTimeShareOneProbe()
    {
        var release = new TaskCompletionSource<MediaInfo>();
        var encoder = Encoder(_ => release.Task);
        var prober = Prober(encoder, new CapturingLogger());

        var a = prober.GetStreamsAsync(Key, Url, CancellationToken.None);
        var b = prober.GetStreamsAsync(Key, Url, CancellationToken.None);
        var c = prober.GetStreamsAsync(Key, Url, CancellationToken.None);
        release.SetResult(Probed());

        (await Task.WhenAll(a, b, c)).Should().OnlyContain(r => r != null);
        encoder.Verify(e => e.GetMediaInfo(It.IsAny<MediaInfoRequest>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task OneCallerGivingUpDoesNotStopTheProbeForTheOthers()
    {
        var release = new TaskCompletionSource<MediaInfo>();
        var encoder = Encoder(_ => release.Task);
        var prober = Prober(encoder, new CapturingLogger());
        using var cts = new CancellationTokenSource();

        var impatient = prober.GetStreamsAsync(Key, Url, cts.Token);
        var patient = prober.GetStreamsAsync(Key, Url, CancellationToken.None);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => impatient);
        release.SetResult(Probed());

        (await patient).Should().NotBeNull();
    }

    [Fact]
    public async Task AFailedProbeGivesNullAndLogsOneWarningWithoutTheUrl()
    {
        var logger = new CapturingLogger();
        var encoder = Encoder(_ => throw new InvalidOperationException("ffprobe failed for " + Url));
        var prober = Prober(encoder, logger);

        var streams = await prober.GetStreamsAsync(Key, Url, CancellationToken.None);

        streams.Should().BeNull();
        var warnings = logger.Lines.Where(l => l.Level == LogLevel.Warning).ToList();
        warnings.Should().ContainSingle();
        warnings[0].Exception.Should().BeNull("the exception text can carry the input path");
        logger.Lines.Select(l => l.Message).Should().NotContain(m => m.Contains("password") || m.Contains("username"));

        var source = XtreamCatchupChannel.BuildMediaSource(Key, Url, OneHour, streams);
        source.MediaStreams.Should().BeEmpty("same as before the probe existed");
        source.SupportsProbing.Should().BeTrue();
    }

    [Fact]
    public async Task AProbeThatNeverEndsTimesOut()
    {
        var logger = new CapturingLogger();
        var encoder = new Mock<IMediaEncoder>();
        encoder.Setup(e => e.GetMediaInfo(It.IsAny<MediaInfoRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async (MediaInfoRequest _, CancellationToken ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return Probed();
            });
        var prober = Prober(encoder, logger, timeout: TimeSpan.FromMilliseconds(50));

        var streams = await prober.GetStreamsAsync(Key, Url, CancellationToken.None);

        streams.Should().BeNull();
        logger.Lines.Count(l => l.Level == LogLevel.Warning).Should().Be(1);
    }

    [Fact]
    public async Task AnEncoderThatIgnoresTheTokenStillTimesOut()
    {
        var encoder = Encoder(_ => new TaskCompletionSource<MediaInfo>().Task);
        var prober = Prober(encoder, new CapturingLogger(), timeout: TimeSpan.FromMilliseconds(50));

        var streams = await prober.GetStreamsAsync(Key, Url, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        streams.Should().BeNull();
    }

    [Fact]
    public async Task ACallerThatAlreadyGaveUpStartsNoProbe()
    {
        int probes = 0;
        var prober = Prober(Encoder(_ => { Interlocked.Increment(ref probes); return Task.FromResult(Probed()); }), new CapturingLogger());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => prober.GetStreamsAsync(Key, Url, new CancellationToken(true)));
        await Task.Delay(100);

        probes.Should().Be(0);
    }

    [Fact]
    public async Task AProbeWithoutVideoCountsAsFailed()
    {
        var info = new MediaInfo { MediaStreams = new List<MediaStream> { new() { Type = MediaStreamType.Audio, Index = 0, Codec = "aac" } } };
        var encoder = Encoder(_ => Task.FromResult(info));

        (await Prober(encoder, new CapturingLogger()).GetStreamsAsync(Key, Url, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task AFailureIsRememberedBrieflyAndThenRetried()
    {
        var now = DateTimeOffset.UtcNow;
        var calls = 0;
        var encoder = Encoder(_ =>
        {
            calls++;
            return calls == 1 ? throw new InvalidOperationException() : Task.FromResult(Probed());
        });
        var prober = Prober(encoder, new CapturingLogger(), () => now);

        (await prober.GetStreamsAsync(Key, Url, CancellationToken.None)).Should().BeNull();
        (await prober.GetStreamsAsync(Key, Url, CancellationToken.None)).Should().BeNull("a retry at once does not probe again");
        calls.Should().Be(1);

        now += CatchupStreamProber.FailureLifetime + TimeSpan.FromSeconds(1);
        (await prober.GetStreamsAsync(Key, Url, CancellationToken.None)).Should().NotBeNull();
        calls.Should().Be(2);
    }

    [Fact]
    public async Task ASuccessExpiresAndIsProbedAgain()
    {
        var now = DateTimeOffset.UtcNow;
        var encoder = Encoder(_ => Task.FromResult(Probed()));
        var prober = Prober(encoder, new CapturingLogger(), () => now);

        await prober.GetStreamsAsync(Key, Url, CancellationToken.None);
        now += CatchupStreamProber.SuccessLifetime + TimeSpan.FromSeconds(1);
        await prober.GetStreamsAsync(Key, Url, CancellationToken.None);

        encoder.Verify(e => e.GetMediaInfo(It.IsAny<MediaInfoRequest>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task TheCacheStaysBounded()
    {
        var encoder = Encoder(_ => Task.FromResult(Probed()));
        var prober = Prober(encoder, new CapturingLogger());

        for (int i = 0; i < CatchupStreamProber.MaxEntries + 50; i++)
        {
            await prober.GetStreamsAsync("k" + i, Url, CancellationToken.None);
        }

        // The oldest were dropped, so asking for the first again probes again.
        var before = encoder.Invocations.Count;
        await prober.GetStreamsAsync("k0", Url, CancellationToken.None);
        encoder.Invocations.Count.Should().BeGreaterThan(before);
    }

    [Fact]
    public async Task TheProbeIsGivenTheUrlButTheKeyHasNoLogin()
    {
        MediaInfoRequest? seen = null;
        var encoder = Encoder(r =>
        {
            seen = r;
            return Task.FromResult(Probed());
        });

        await Prober(encoder, new CapturingLogger()).GetStreamsAsync(Key, Url, CancellationToken.None);

        seen!.MediaSource.Path.Should().Be(Url);
        Key.Should().NotContain("password");
    }

    [Fact]
    public void TheSourceIdStaysEmptyAndTheRuntimeStays()
    {
        var source = XtreamCatchupChannel.BuildMediaSource(
            Key,
            Url,
            OneHour,
            new List<MediaStream> { new() { Type = MediaStreamType.Video, Index = -1, Codec = "h264" } });

        source.Id.Should().BeNullOrEmpty();
        source.RunTimeTicks.Should().Be(TimeSpan.FromHours(1).Ticks);
        source.IsInfiniteStream.Should().BeFalse();
    }
}
