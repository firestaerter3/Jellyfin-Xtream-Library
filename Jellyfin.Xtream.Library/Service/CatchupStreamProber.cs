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
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// Finds out which video and audio a catch-up programme carries, by probing the URL that will be
/// played (GitHub #108).
/// <para>
/// Jellyfin's HLS segment request does not probe a channel item's source. It takes whatever
/// <see cref="XtreamCatchupChannel.GetChannelItemMediaInfo"/> returned, and with no video stream
/// on it leaves out every -codec and -map option, so ffmpeg picks its own encoder and fails when
/// the user has video transcoding switched off. The plugin therefore has to know the streams
/// itself.
/// </para>
/// <para>
/// Results are kept per programme for a while, because Jellyfin asks again for a long programme
/// and after a seek, and every probe opens an extra connection to the provider. Callers asking for
/// the same programme at the same time share one probe. The key is the programme id (provider
/// index, stream id, start and stop), never the URL, so no login can end up in the cache, a log
/// line or an exception.
/// </para>
/// </summary>
public class CatchupStreamProber
{
    /// <summary>The most programmes kept at once.</summary>
    internal const int MaxEntries = 200;

    /// <summary>How long the streams of one programme are remembered.</summary>
    internal static readonly TimeSpan SuccessLifetime = TimeSpan.FromMinutes(30);

    /// <summary>
    /// How long a failed probe is remembered, so a client that retries at once does not open a
    /// new connection each time, while a transient fault is not held against the programme.
    /// </summary>
    internal static readonly TimeSpan FailureLifetime = TimeSpan.FromSeconds(30);

    /// <summary>The longest one probe may take.</summary>
    internal static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(20);

    private readonly IMediaEncoder _mediaEncoder;
    private readonly ILogger<CatchupStreamProber> _logger;
    private readonly Func<DateTimeOffset> _now;
    private readonly TimeSpan _timeout;
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="CatchupStreamProber"/> class.
    /// </summary>
    /// <param name="mediaEncoder">Jellyfin's media encoder, which runs ffprobe.</param>
    /// <param name="logger">Logger.</param>
    public CatchupStreamProber(IMediaEncoder mediaEncoder, ILogger<CatchupStreamProber> logger)
        : this(mediaEncoder, logger, () => DateTimeOffset.UtcNow, ProbeTimeout)
    {
    }

    internal CatchupStreamProber(
        IMediaEncoder mediaEncoder,
        ILogger<CatchupStreamProber> logger,
        Func<DateTimeOffset> now,
        TimeSpan timeout)
    {
        _mediaEncoder = mediaEncoder;
        _logger = logger;
        _now = now;
        _timeout = timeout;
    }

    /// <summary>
    /// Gets the first video and the first audio stream of a programme.
    /// </summary>
    /// <param name="key">Identifies the programme. Must not contain the URL or any login.</param>
    /// <param name="url">The URL to probe. Never logged, stored or put in an exception.</param>
    /// <param name="cancellationToken">Cancels the wait of this caller only; a probe that other
    /// callers wait for carries on.</param>
    /// <returns>Fresh stream objects (callers may change them), or null when the probe failed,
    /// timed out or found no video.</returns>
    public async Task<IReadOnlyList<MediaStream>?> GetStreamsAsync(string key, string url, CancellationToken cancellationToken)
    {
        // Nobody waits for the answer, so no connection to the provider for it.
        cancellationToken.ThrowIfCancellationRequested();

        Entry entry;
        lock (_gate)
        {
            var now = _now();
            if (!_entries.TryGetValue(key, out var existing) || existing.ExpiresAt <= now)
            {
                existing = NewEntry(key, url);
                _entries[key] = existing;
                Trim(now);
            }

            entry = existing;
        }

        // WaitAsync: this caller giving up does not cancel the probe, since others may wait on it.
        var streams = await entry.Probe.WaitAsync(cancellationToken).ConfigureAwait(false);
        return streams?.Select(Copy).ToList();
    }

    private Entry NewEntry(string key, string url)
    {
        // Lifetime starts as the success one and is shortened to the failure one when the probe
        // ends badly. Until then the entry is "in flight" and must be shared by every caller.
        var entry = new Entry { ExpiresAt = DateTimeOffset.MaxValue };
        entry.Probe = Task.Run(async () =>
        {
            IReadOnlyList<MediaStream>? streams = null;
            try
            {
                streams = await ProbeAsync(url).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Type only. A ffprobe failure can carry the input path in its message, and the
                // path holds the provider login.
                _logger.LogWarning(
                    "Could not read the streams of catch-up programme {Programme} ({Reason}); playback falls back to what Jellyfin can work out itself",
                    key,
                    ex is OperationCanceledException ? "timed out" : ex.GetType().Name);
            }

            lock (_gate)
            {
                entry.ExpiresAt = _now() + (streams is null ? FailureLifetime : SuccessLifetime);
            }

            return streams;
        });
        return entry;
    }

    private async Task<IReadOnlyList<MediaStream>?> ProbeAsync(string url)
    {
        using var cts = new CancellationTokenSource(_timeout);

        var info = await _mediaEncoder.GetMediaInfo(
            new MediaInfoRequest
            {
                MediaSource = new MediaSourceInfo
                {
                    Path = url,
                    Protocol = MediaProtocol.Http,
                    IsRemote = true,
                    SupportsProbing = true,
                },
                MediaType = DlnaProfileType.Video,
                ExtractChapters = false,
            },
            cts.Token).WaitAsync(cts.Token).ConfigureAwait(false);     // WaitAsync: an encoder that ignores the token must not hold up playback

        var all = info?.MediaStreams;
        var video = all?.FirstOrDefault(s => s.Type == MediaStreamType.Video);
        if (video is null)
        {
            // A source without video is not what was asked for; treat it as a failed probe rather
            // than give Jellyfin an audio-only description of a TV programme.
            return null;
        }

        // Index -1 on purpose, see ToUnindexed.
        var picked = new List<MediaStream> { ToUnindexed(video) };
        var audio = all!.Where(s => s.Type == MediaStreamType.Audio)
            .OrderByDescending(s => s.IsDefault)
            .FirstOrDefault();
        if (audio is not null)
        {
            picked.Add(ToUnindexed(audio));
        }

        return picked;
    }

    /// <summary>
    /// Keeps what Jellyfin needs to decide between copying and encoding, with Index -1.
    /// <para>
    /// A real index becomes <c>-map 0:N</c> in the ffmpeg command. The probe and the playback are
    /// two separate connections to a live-style MPEG-TS feed, and nothing guarantees that both see
    /// the programmes in the same order (the live path found a data stream at 0:0 once). A
    /// wrong N maps a data stream or drops the audio. With -1 Jellyfin passes -sn and no -map and
    /// ffmpeg takes the best video and audio itself, which is what the codec fields are for. The
    /// cost is that a second audio track or a subtitle track cannot be chosen, so only the first
    /// video and one audio stream are kept: offering a choice that cannot be honoured is worse.
    /// </para>
    /// </summary>
    private static MediaStream ToUnindexed(MediaStream source)
    {
        var copy = Copy(source);
        copy.Index = -1;
        copy.IsDefault = true;
        copy.IsForced = false;
        copy.IsExternal = false;
        copy.Path = null;
        return copy;
    }

    private static MediaStream Copy(MediaStream s) => new()
    {
        Type = s.Type,
        Index = s.Index,
        Codec = s.Codec,
        Profile = s.Profile,
        Level = s.Level,
        Width = s.Width,
        Height = s.Height,
        IsInterlaced = s.IsInterlaced,
        RealFrameRate = s.RealFrameRate,
        AverageFrameRate = s.AverageFrameRate,
        BitRate = s.BitRate,
        BitDepth = s.BitDepth,
        PixelFormat = s.PixelFormat,
        RefFrames = s.RefFrames,
        AspectRatio = s.AspectRatio,
        ColorSpace = s.ColorSpace,
        ColorTransfer = s.ColorTransfer,
        ColorPrimaries = s.ColorPrimaries,
        ColorRange = s.ColorRange,
        IsAVC = s.IsAVC,
        NalLengthSize = s.NalLengthSize,
        Channels = s.Channels,
        ChannelLayout = s.ChannelLayout,
        SampleRate = s.SampleRate,
        Language = s.Language,
        IsDefault = s.IsDefault,
        IsForced = s.IsForced,
        IsExternal = s.IsExternal,
        Path = s.Path,
    };

    // Called with _gate held.
    private void Trim(DateTimeOffset now)
    {
        if (_entries.Count <= MaxEntries)
        {
            return;
        }

        foreach (var pair in _entries.Where(p => p.Value.ExpiresAt <= now).ToList())
        {
            _entries.Remove(pair.Key);
        }

        // Still full of live entries: drop the ones that expire first. In-flight entries expire
        // last (MaxValue), so a probe somebody waits for is not dropped.
        var excess = _entries.Count - MaxEntries;
        if (excess > 0)
        {
            foreach (var pair in _entries.OrderBy(p => p.Value.ExpiresAt).Take(excess).ToList())
            {
                _entries.Remove(pair.Key);
            }
        }
    }

    private sealed class Entry
    {
        public Task<IReadOnlyList<MediaStream>?> Probe { get; set; } = null!;

        public DateTimeOffset ExpiresAt { get; set; }
    }
}
