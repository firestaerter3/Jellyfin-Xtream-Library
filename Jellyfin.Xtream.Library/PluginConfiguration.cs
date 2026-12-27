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
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Xtream.Library;

/// <summary>
/// How Live TV channel selection should be interpreted.
/// </summary>
public enum LiveChannelSelectionMode
{
    /// <summary>
    /// Sync every channel the provider exposes. <see cref="PluginConfiguration.SelectedLiveCategoryIds"/>
    /// and <see cref="PluginConfiguration.ExcludedLiveStreamIds"/> are ignored.
    /// </summary>
    IncludeAll,

    /// <summary>
    /// Sync only channels from selected categories, minus per-channel exclusions.
    /// Empty <see cref="PluginConfiguration.SelectedLiveCategoryIds"/> means zero channels (not "all").
    /// </summary>
    Custom,

    /// <summary>
    /// Sync every channel except those in the selected categories, minus per-channel exclusions.
    /// <see cref="PluginConfiguration.SelectedLiveCategoryIds"/> is read as an exclusion list here.
    /// Empty means every channel (excluding nothing excludes nothing) — the opposite of
    /// <see cref="Custom"/>, and the same rule Movies and Series already follow (GitHub #76).
    /// <para>
    /// Deliberately appended last. Inserting a member above <see cref="Custom"/> would renumber it,
    /// and any config not round-tripped by name would silently reinterpret Custom as this mode.
    /// </para>
    /// </summary>
    ExcludeSelected,
}

/// <summary>
/// Plugin configuration for Xtream Library.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    // =====================
    // Multi-Provider List
    // =====================

    /// <summary>
    /// Gets or sets the list of configured Xtream providers.
    /// </summary>
    public List<ProviderConfig> Providers { get; set; } = new();

    // =====================
    // Global: Schedule
    // =====================

    /// <summary>
    /// Gets or sets the sync interval in minutes.
    /// </summary>
    public int SyncIntervalMinutes { get; set; } = 60;

    /// <summary>
    /// Gets or sets a value indicating whether to trigger a Jellyfin library scan after sync.
    /// </summary>
    public bool TriggerLibraryScan { get; set; }

    /// <summary>
    /// Gets or sets the sync schedule type.
    /// "Interval" = run every X minutes, "Daily" = run at specific time each day.
    /// </summary>
    public string SyncScheduleType { get; set; } = "Interval";

    /// <summary>
    /// Gets or sets the hour (0-23) to run the daily sync.
    /// Only used when SyncScheduleType is "Daily".
    /// </summary>
    public int SyncDailyHour { get; set; } = 3;

    /// <summary>
    /// Gets or sets the minute (0-59) to run the daily sync.
    /// Only used when SyncScheduleType is "Daily".
    /// </summary>
    public int SyncDailyMinute { get; set; }

    // =====================
    // Global: Updates
    // =====================

    /// <summary>
    /// Gets or sets a value indicating whether the plugin's beta manifest URL
    /// is registered in Jellyfin's plugin repository list. When true, beta
    /// releases appear in Dashboard → Plugins → Catalog like any other plugin.
    /// </summary>
    public bool UseBetaChannel { get; set; }

    // =====================
    // Global: Metadata
    // =====================

    /// <summary>
    /// Gets or sets a value indicating whether automatic metadata ID lookup is enabled.
    /// </summary>
    public bool EnableMetadataLookup { get; set; } = true;

    /// <summary>
    /// Gets or sets the metadata cache age in days before refresh.
    /// </summary>
    public int MetadataCacheAgeDays { get; set; } = 30;

    /// <summary>
    /// Gets or sets the number of parallel metadata lookups.
    /// </summary>
    public int MetadataParallelism { get; set; } = 3;

    /// <summary>
    /// Gets or sets the language genre names are written in ("en" or "nl"). Provider genres the
    /// built-in table knows are replaced by TMDb's name for that genre in this language. Empty
    /// (the default) writes the provider's genres unchanged.
    /// </summary>
    public string GenreLanguage { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets custom genre mappings, one <c>name=target</c> per line. They apply before the
    /// built-in table, also when no genre language is set. An empty target drops the genre.
    /// </summary>
    public string GenreMappings { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether movie and series NFOs get no genres when the item
    /// has a TMDb id, so Jellyfin's metadata providers supply them. Jellyfin only fills a field
    /// the NFO left empty, so genres in the NFO would always win.
    /// </summary>
    public bool OmitGenresWhenTmdbIdKnown { get; set; }

    // =====================
    // Live TV Settings
    // =====================

    /// <summary>
    /// Gets or sets a value indicating whether Live TV support is enabled.
    /// </summary>
    public bool EnableLiveTv { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the native tuner host is enabled.
    /// </summary>
    public bool EnableNativeTuner { get; set; }

    /// <summary>
    /// Gets or sets how Live TV channel selection is interpreted.
    /// In <see cref="LiveChannelSelectionMode.IncludeAll"/> mode the selection arrays are ignored.
    /// In <see cref="LiveChannelSelectionMode.Custom"/> mode an empty <see cref="SelectedLiveCategoryIds"/>
    /// means zero channels (not "all"); in <see cref="LiveChannelSelectionMode.ExcludeSelected"/> mode
    /// an empty one means every channel. Defaults to <see cref="LiveChannelSelectionMode.IncludeAll"/>;
    /// existing configs with populated selection state are migrated to <see cref="LiveChannelSelectionMode.Custom"/>
    /// on startup (see <c>Plugin.MigrateConfigurationIfNeeded</c>).
    /// </summary>
    public LiveChannelSelectionMode LiveChannelMode { get; set; } = LiveChannelSelectionMode.IncludeAll;

    /// <summary>
    /// Gets or sets the array of Live TV category IDs the selection applies to.
    /// Read as an inclusion list in <see cref="LiveChannelSelectionMode.Custom"/> mode and as an
    /// exclusion list in <see cref="LiveChannelSelectionMode.ExcludeSelected"/> mode.
    /// Ignored in <see cref="LiveChannelSelectionMode.IncludeAll"/> mode.
    /// </summary>
    public int[] SelectedLiveCategoryIds { get; set; } = Array.Empty<int>();

    /// <summary>
    /// Gets or sets stream IDs to exclude from Live TV sync, even if their category is in scope.
    /// Honoured in <see cref="LiveChannelSelectionMode.Custom"/> and
    /// <see cref="LiveChannelSelectionMode.ExcludeSelected"/> mode; ignored in
    /// <see cref="LiveChannelSelectionMode.IncludeAll"/>, which is the "sync everything, no
    /// exceptions" mode.
    /// </summary>
    public int[] ExcludedLiveStreamIds { get; set; } = Array.Empty<int>();

    /// <summary>
    /// Gets or sets a value indicating whether to generate EPG data.
    /// </summary>
    public bool EnableEpg { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether a programme's wide Gracenote image is replaced by
    /// the portrait poster of the same asset when one exists, so it fits a poster card.
    /// </summary>
    public bool PreferPortraitProgramImages { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether programmes in Epg.xml keep the &lt;icon&gt; and
    /// &lt;image&gt; elements of the upstream guide. Channel logos are not affected (GitHub #196).
    /// <para>
    /// During Refresh Guide Jellyfin downloads the image of every programme of the next two days and
    /// stores a copy per programme under metadata/livetv, also when many programmes share one
    /// image. Those copies are removed only when Refresh Guide runs to the end, so a refresh that
    /// keeps failing lets the folder grow without limit. Turning this off avoids the downloads.
    /// </para>
    /// </summary>
    public bool IncludeProgramImages { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether the posters of this plugin's items get a small text
    /// badge in one corner, so they can be told apart from the same title in another library. The
    /// badge is drawn while the image is served; files on disk are never changed.
    /// </summary>
    public bool EnableLibraryBadge { get; set; }

    /// <summary>
    /// Gets or sets the text of the library badge (at most 12 characters are drawn).
    /// </summary>
    public string LibraryBadgeText { get; set; } = "IPTV";

    /// <summary>
    /// Gets or sets the corner the library badge is drawn in: TopLeft, TopRight, BottomLeft or
    /// BottomRight. An empty or unknown value draws it bottom right.
    /// </summary>
    public string LibraryBadgeCorner { get; set; } = "BottomRight";

    /// <summary>
    /// Gets or sets a value indicating whether movie posters get the library badge.
    /// </summary>
    public bool LibraryBadgeOnMovies { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether series posters get the library badge.
    /// </summary>
    public bool LibraryBadgeOnSeries { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether season posters get the library badge.
    /// </summary>
    public bool LibraryBadgeOnSeasons { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether episode images get the library badge.
    /// </summary>
    public bool LibraryBadgeOnEpisodes { get; set; } = true;

    /// <summary>
    /// Gets or sets the M3U playlist cache duration in minutes.
    /// </summary>
    public int M3UCacheMinutes { get; set; } = 15;

    /// <summary>
    /// Gets or sets the EPG cache duration in minutes.
    /// </summary>
    public int EpgCacheMinutes { get; set; } = 30;

    /// <summary>
    /// Gets or sets for how many hours the last complete guide is kept while the provider's guide
    /// is unavailable. 0 turns this off.
    /// </summary>
    public int EpgKeepLastHours { get; set; } = 24;

    /// <summary>
    /// Gets or sets how many seconds opening a channel waits for the channel list. The load goes
    /// on after that, so a large catalogue is ready for the next attempt.
    /// </summary>
    public int LiveTvLoadWaitSeconds { get; set; } = 30;

    /// <summary>
    /// Gets or sets how many seconds opening a channel leaves the provider alone after the channel
    /// list failed to load. 0 asks again every time.
    /// </summary>
    public int LiveTvFailureCooldownSeconds { get; set; } = 60;

    /// <summary>
    /// Gets or sets the number of days of EPG data to fetch.
    /// </summary>
    public int EpgDaysToFetch { get; set; } = 2;

    /// <summary>
    /// Gets or sets the Live TV output format (m3u8 or ts).
    /// </summary>
    public string LiveTvOutputFormat { get; set; } = "ts";

    /// <summary>
    /// Gets or sets how long, in milliseconds, ffmpeg may analyse a native-tuner channel whose
    /// stream stats are known before it starts writing. 0 leaves it to Jellyfin's own setting
    /// (the container's FFmpeg:analyzeduration). Not on the settings page; for measuring
    /// (homelab-ops #550).
    /// </summary>
    public int LiveTvAnalyzeDurationMs { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether a native-tuner channel with stream stats declares
    /// its audio codec, so Jellyfin can copy the audio instead of re-encoding it. Not on the
    /// settings page; for measuring (homelab-ops #550).
    /// </summary>
    public bool LiveTvCopyAudio { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether a native-tuner channel played from Dispatcharr's own
    /// channel URL (no login in it) offers direct play, so a client that plays MPEG-TS itself skips
    /// ffmpeg and HLS. Not on the settings page; for measuring (homelab-ops #550).
    /// </summary>
    public bool LiveTvDirectPlayDispatcharr { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether native-tuner channels are handed to Jellyfin as a
    /// local source instead of a remote one (GitHub #197).
    /// <para>
    /// With the user policy "Force transcoding of remote media sources" on, Jellyfin forbids copying
    /// the video and audio of a remote source, so a channel whose audio the client could play was
    /// re-encoded anyway. A local source is exempt from that policy. A channel with stream stats
    /// declares no audio codec unless <see cref="LiveTvCopyAudio"/> is on, so its audio is still
    /// re-encoded; only its video can then be copied.
    /// </para>
    /// <para>
    /// Off by default, because Jellyfin skips the client's maximum bitrate only for remote sources.
    /// A local channel above that maximum is transcoded in full, video included, which hits remote
    /// clients with a low bitrate limit whether or not the policy is on.
    /// </para>
    /// </summary>
    public bool LiveTvTreatAsLocal { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether to include adult channels.
    /// </summary>
    public bool IncludeAdultChannels { get; set; }

    /// <summary>
    /// Gets or sets the number of parallel EPG fetch requests.
    /// </summary>
    public int EpgParallelism { get; set; } = 5;

    /// <summary>
    /// Gets or sets a value indicating whether channel name cleaning is enabled.
    /// </summary>
    public bool EnableChannelNameCleaning { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether channel numbers are prefixed with the category id
    /// so the guide groups by category (GitHub #86).
    /// <para>
    /// Off by default: turning it on renumbers every channel, and Jellyfin keeps the old numbers in
    /// its own database until the guide is refreshed.
    /// </para>
    /// </summary>
    public bool LiveTvNumberByCategory { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the native tuner puts each channel's category name
    /// on the channel as a tag (homelab-ops #550).
    /// <para>
    /// With Dispatcharr the category is the channel group, so a parental-control account can be
    /// limited to one group through Jellyfin's allowed tags.
    /// </para>
    /// <para>
    /// Off by default because Jellyfin replaces a channel's tags with the tuner's tags on every
    /// guide refresh once the tuner sends any, so tags set by hand or by a script are lost.
    /// Override tags still win: a channel with tags in <see cref="ChannelOverrides"/> gets exactly
    /// those and no category tag, which is how a channel is kept out of its group's tag.
    /// </para>
    /// </summary>
    public bool LiveTvCategoryAsTag { get; set; }

    /// <summary>
    /// Gets or sets custom terms to remove from channel names. One term per line.
    /// </summary>
    public string ChannelRemoveTerms { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets channel overrides.
    /// Format: StreamId=Name|Number|LogoUrl (one per line, fields optional).
    /// </summary>
    public string ChannelOverrides { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the IP/CIDR allow-list for the anonymous Live TV endpoints
    /// (<c>LiveTv.m3u</c>, <c>Epg.xml</c>, <c>Catchup.m3u</c>, <c>ChannelLogo</c>). One entry per
    /// line, a bare address or a CIDR range.
    /// <para>
    /// Empty means no restriction, which is how these endpoints have always behaved: reachable by
    /// anyone, with the Xtream credentials in the playlist they return (GitHub #109).
    /// </para>
    /// <para>
    /// Deliberately has no default, not even loopback. The URL the config page offers is built
    /// from the address the administrator is browsing on, so anyone running Jellyfin behind a
    /// public hostname is handed a public URL, pastes it into the tuner, and Jellyfin's own fetch
    /// then arrives from the reverse proxy rather than from loopback. A default would lock exactly
    /// that setup out of its own channels, with no error and from a setting nobody touched.
    /// </para>
    /// </summary>
    public string LiveTvEndpointAllowedIps { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether <c>LiveTv.m3u</c> and <c>Catchup.m3u</c> are served
    /// (GitHub #109). Both carry the Xtream username and password in every stream line, and both
    /// are reachable without a Jellyfin login.
    /// <para>
    /// Only Jellyfin's M3U tuner and external players read them. The native tuner hands channels
    /// to Jellyfin internally and never fetches either, so anyone using it has no reason to
    /// publish them. <c>Epg.xml</c> and <c>ChannelLogo</c> are not covered: they carry no
    /// credentials, and a native tuner user needs <c>Epg.xml</c> for the guide.
    /// </para>
    /// <para>
    /// Off by default, so enabling Live TV no longer publishes the playlists on its own. An install
    /// that already had Live TV on keeps them on after upgrading; see
    /// <see cref="LiveTvPlaylistSwitchInitialized"/>.
    /// </para>
    /// </summary>
    public bool PublishLiveTvPlaylists { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether <see cref="PublishLiveTvPlaylists"/> has been given
    /// its first value. Set once, on the first start of a version that has the switch: the switch
    /// is turned on then if Live TV was already enabled, because there is no telling whether that
    /// install feeds an M3U tuner or an external player, and switching either off silently would
    /// break it. After that the switch is only ever changed by the user.
    /// </summary>
    public bool LiveTvPlaylistSwitchInitialized { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether catch-up/timeshift is enabled.
    /// </summary>
    public bool EnableCatchup { get; set; }

    /// <summary>
    /// Gets or sets the number of catch-up days to show.
    /// </summary>
    public int CatchupDays { get; set; } = 7;

    /// <summary>
    /// Gets or sets a value indicating whether the catch-up template is written into the playlist
    /// even on lines that Dispatcharr has already made credential free (GitHub #115).
    /// </summary>
    /// <remarks>
    /// <c>catchup-source</c> is a template an external IPTV client fills in itself, so it has to
    /// be playable without anything the plugin could hold back, and the only form that exists is
    /// the Xtream timeshift URL with the username and password in it. Dispatcharr has no
    /// credential-free equivalent: <c>/proxy/catchup/{uuid}</c> answers 401 to an anonymous caller
    /// where the live route the stream URLs now use, <c>/proxy/ts/stream/{uuid}</c>, answers 404.
    /// Measured against Dispatcharr 0.30.0. Since these playlists are served without a Jellyfin
    /// login, the attribute is left out by default rather than putting the password back into a
    /// line #113 had emptied. This setting is for anyone who would rather have catch-up in their
    /// external client than not, and it is counted in the log when the playlist is built.
    /// </remarks>
    public bool EmitCredentialedCatchupSource { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether finished programmes are browsable inside Jellyfin
    /// (GitHub #108).
    /// <para>
    /// Separate from <see cref="EnableCatchup"/> on purpose. That one adds attributes to the M3U
    /// for external IPTV clients and has been doing only that; letting it also add a navigation
    /// entry would change what upgrading means for everyone who already has it on.
    /// </para>
    /// </summary>
    public bool ShowCatchupInJellyfin { get; set; }

    /// <summary>
    /// Gets or sets a correction, in minutes, applied to the provider's catch-up clock.
    /// <para>
    /// The last resort when catch-up plays a programme from the wrong hour. The offset is normally
    /// derived from what the provider reports about itself; this is what a user has when that
    /// derivation is wrong, since nothing else about the symptom is actionable.
    /// </para>
    /// </summary>
    public int CatchupTimeShiftMinutes { get; set; }

    /// <summary>
    /// Gets or sets the block length, in minutes, used where a channel's guide has nothing.
    /// <para>
    /// Some providers only publish what is coming, never what has been, so there is nothing to
    /// list for a day that has passed even though its archive plays. Blocks give those channels a
    /// way in, and fill the gaps the recorded guide leaves, such as the hours before recording
    /// began. Zero switches them off, leaving only the programmes.
    /// </para>
    /// </summary>
    public int CatchupBlockMinutes { get; set; } = 30;

    // =====================
    // Legacy fields — kept for XML deserialization during migration only.
    // Read by MigrateConfigurationIfNeeded() in Plugin.cs.
    // (Cannot use [Obsolete] here — .NET 9's XmlSerializer skips obsolete
    // properties during deserialization, which would defeat migration.)
    // =====================

#pragma warning disable SA1623
    /// <summary>Gets or sets the legacy base URL. Migrated to Providers[0].</summary>
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets the legacy username. Migrated to Providers[0].</summary>
    public string Username { get; set; } = string.Empty;

    /// <summary>Gets or sets the legacy password. Migrated to Providers[0].</summary>
    public string Password { get; set; } = string.Empty;

    /// <summary>Gets or sets the legacy user agent. Migrated to Providers[0].</summary>
    public string UserAgent { get; set; } = string.Empty;

    /// <summary>Gets or sets the legacy library path. Migrated to Providers[0].</summary>
    public string LibraryPath { get; set; } = string.Empty;

    /// <summary>Gets or sets the legacy sync movies flag. Migrated to Providers[0].</summary>
    public bool SyncMovies { get; set; } = true;

    /// <summary>Gets or sets the legacy sync series flag. Migrated to Providers[0].</summary>
    public bool SyncSeries { get; set; } = true;

    /// <summary>Gets or sets the legacy cleanup orphans flag. Migrated to Providers[0].</summary>
    public bool CleanupOrphans { get; set; } = true;

    /// <summary>Gets or sets the legacy orphan safety threshold. Migrated to Providers[0].</summary>
    public double OrphanSafetyThreshold { get; set; } = 0.20;

    /// <summary>Gets or sets the legacy selected VOD category IDs. Migrated to Providers[0].</summary>
    public int[] SelectedVodCategoryIds { get; set; } = Array.Empty<int>();

    /// <summary>Gets or sets the legacy selected Series category IDs. Migrated to Providers[0].</summary>
    public int[] SelectedSeriesCategoryIds { get; set; } = Array.Empty<int>();

    /// <summary>Gets or sets the legacy sync parallelism. Migrated to Providers[0].</summary>
    public int SyncParallelism { get; set; } = 10;

    /// <summary>Gets or sets the legacy smart skip existing flag. Migrated to Providers[0].</summary>
    public bool SmartSkipExisting { get; set; } = true;

    /// <summary>Gets or sets the legacy TMDb folder ID overrides. Migrated to Providers[0].</summary>
    public string TmdbFolderIdOverrides { get; set; } = string.Empty;

    /// <summary>Gets or sets the legacy TVDb folder ID overrides. Migrated to Providers[0].</summary>
    public string TvdbFolderIdOverrides { get; set; } = string.Empty;

    /// <summary>Gets or sets the legacy custom title remove terms. Migrated to Providers[0].</summary>
    public string CustomTitleRemoveTerms { get; set; } = string.Empty;

    /// <summary>Gets or sets the legacy regex removal patterns. Migrated to Providers[0].</summary>
    public string RegexRemovalPatterns { get; set; } = string.Empty;

    /// <summary>Gets or sets the legacy download artwork flag. Migrated to Providers[0].</summary>
    public bool DownloadArtworkForUnmatched { get; set; } = true;

    /// <summary>Gets or sets the legacy proactive media info flag. Migrated to Providers[0].</summary>
    public bool EnableProactiveMediaInfo { get; set; }

    /// <summary>Gets or sets the legacy category batch size. Migrated to Providers[0].</summary>
    public int CategoryBatchSize { get; set; } = 25;

    /// <summary>Gets or sets the legacy movie folder mode. Migrated to Providers[0].</summary>
    public string MovieFolderMode { get; set; } = "Single";

    /// <summary>Gets or sets the legacy movie folder mappings. Migrated to Providers[0].</summary>
    public string MovieFolderMappings { get; set; } = string.Empty;

    /// <summary>Gets or sets the legacy series folder mode. Migrated to Providers[0].</summary>
    public string SeriesFolderMode { get; set; } = "Single";

    /// <summary>Gets or sets the legacy series folder mappings. Migrated to Providers[0].</summary>
    public string SeriesFolderMappings { get; set; } = string.Empty;

    /// <summary>Gets or sets the legacy fallback to yearless lookup flag. Migrated to Providers[0].</summary>
    public bool FallbackToYearlessLookup { get; set; }

    /// <summary>Gets or sets the legacy Dispatcharr mode flag. Migrated to Providers[0].</summary>
    public bool EnableDispatcharrMode { get; set; }

    /// <summary>Gets or sets the legacy group-movies-by-TMDB-id flag. Migrated to Providers[0].</summary>
    public bool GroupMoviesByTmdbId { get; set; }

    /// <summary>Gets or sets the legacy Dispatcharr API user. Migrated to Providers[0].</summary>
    public string DispatcharrBaseUrl { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the Dispatcharr REST API username.
    /// </summary>
    public string DispatcharrApiUser { get; set; } = string.Empty;

    /// <summary>Gets or sets the legacy Dispatcharr API password. Migrated to Providers[0].</summary>
    public string DispatcharrApiPass { get; set; } = string.Empty;

    /// <summary>Gets or sets the legacy incremental sync flag. Migrated to Providers[0].</summary>
    public bool EnableIncrementalSync { get; set; } = true;

    /// <summary>Gets or sets the legacy full sync interval days. Migrated to Providers[0].</summary>
    public int FullSyncIntervalDays { get; set; } = 7;

    /// <summary>Gets or sets the legacy request delay ms. Migrated to Providers[0].</summary>
    public int RequestDelayMs { get; set; } = 50;

    /// <summary>Gets or sets the legacy max retries. Migrated to Providers[0].</summary>
    public int MaxRetries { get; set; } = 3;

    /// <summary>Gets or sets the legacy retry delay ms. Migrated to Providers[0].</summary>
    public int RetryDelayMs { get; set; } = 1000;
#pragma warning restore SA1623

    // =====================
    // Helpers
    // =====================

    /// <summary>
    /// Gets or sets a value indicating whether any two providers share the same LibraryPath.
    /// Set by Validate(). Callers should log a warning when this is true.
    /// </summary>
    public bool HasDuplicateLibraryPaths { get; set; }

    /// <summary>
    /// Gets the first provider with a configured BaseUrl, used for Live TV.
    /// </summary>
    /// <returns>The first enabled provider, or null if none configured.</returns>
    public ProviderConfig? GetLiveTvProvider() =>
        Providers.FirstOrDefault(p => !string.IsNullOrEmpty(p.BaseUrl));

    /// <summary>
    /// Returns true when an upgrade-time migration should flip
    /// <see cref="LiveChannelMode"/> from the default IncludeAll to Custom because
    /// the user already has Live TV selection state from before the mode flag existed.
    /// Pure decision function, exposed static for unit testing.
    /// </summary>
    /// <param name="currentMode">Current mode as read from disk.</param>
    /// <param name="selectedCategoryCount">Number of entries in <see cref="SelectedLiveCategoryIds"/>.</param>
    /// <param name="excludedStreamCount">Number of entries in <see cref="ExcludedLiveStreamIds"/>.</param>
    /// <returns><c>true</c> when migration should occur; <c>false</c> when it should be skipped.</returns>
    public static bool ShouldMigrateToCustomMode(LiveChannelSelectionMode currentMode, int selectedCategoryCount, int excludedStreamCount)
    {
        return currentMode == LiveChannelSelectionMode.IncludeAll
            && (selectedCategoryCount > 0 || excludedStreamCount > 0);
    }

    /// <summary>
    /// Validates and clamps all configuration values to safe ranges.
    /// </summary>
    public void Validate()
    {
        // Global: metadata
        MetadataParallelism = Math.Clamp(MetadataParallelism, 1, 10);
        SyncIntervalMinutes = Math.Max(SyncIntervalMinutes, 1);
        MetadataCacheAgeDays = Math.Max(MetadataCacheAgeDays, 0);

        // Global: Live TV
        EpgParallelism = Math.Clamp(EpgParallelism, 1, 20);
        M3UCacheMinutes = Math.Max(M3UCacheMinutes, 1);
        EpgCacheMinutes = Math.Max(EpgCacheMinutes, 1);
        EpgKeepLastHours = Math.Clamp(EpgKeepLastHours, 0, 168);
        LiveTvLoadWaitSeconds = Math.Clamp(LiveTvLoadWaitSeconds, 5, 300);
        LiveTvFailureCooldownSeconds = Math.Clamp(LiveTvFailureCooldownSeconds, 0, 3600);
        EpgDaysToFetch = Math.Clamp(EpgDaysToFetch, 1, 14);
        CatchupDays = Math.Clamp(CatchupDays, 1, 30);
        CatchupTimeShiftMinutes = Math.Clamp(CatchupTimeShiftMinutes, -720, 720);
        CatchupBlockMinutes = CatchupBlockMinutes <= 0 ? 0 : Math.Clamp(CatchupBlockMinutes, 5, 240);

        // Global: daily schedule
        SyncDailyHour = Math.Clamp(SyncDailyHour, 0, 23);
        SyncDailyMinute = Math.Clamp(SyncDailyMinute, 0, 59);

        // Per-provider validation
        foreach (var provider in Providers)
        {
            provider.Validate();
        }

        // Warn on duplicate library paths (orphan cleanup cross-contamination)
        var paths = Providers
            .Where(p => !string.IsNullOrEmpty(p.EffectiveLibraryPath))
            .Select(p => p.EffectiveLibraryPath)
            .ToList();
        HasDuplicateLibraryPaths = paths.Count != paths.Distinct(StringComparer.OrdinalIgnoreCase).Count();
    }
}
