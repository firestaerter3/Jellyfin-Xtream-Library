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

namespace Jellyfin.Xtream.Library;

/// <summary>
/// Per-provider configuration for an Xtream source.
/// </summary>
public class ProviderConfig
{
    /// <summary>
    /// Gets or sets the display name for this provider.
    /// </summary>
    public string Name { get; set; } = "Provider 1";

    /// <summary>
    /// Gets or sets a value indicating whether this provider is enabled for sync.
    /// </summary>
    public bool IsEnabled { get; set; } = true;

    // =====================
    // Connection
    // =====================

    /// <summary>
    /// Gets or sets the base URL of the Xtream provider (including protocol and port, no trailing slash).
    /// </summary>
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the username for Xtream authentication.
    /// </summary>
    public string Username { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the password for Xtream authentication.
    /// </summary>
    public string Password { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets an optional custom User-Agent string for API requests.
    /// </summary>
    public string UserAgent { get; set; } = string.Empty;

    // =====================
    // Output
    // =====================

    /// <summary>
    /// Gets or sets the library path where STRM files will be created for this provider.
    /// </summary>
    public string LibraryPath { get; set; } = "/config/xtream-library";

    /// <summary>
    /// Gets <see cref="LibraryPath"/> in the form used to tell whether two providers write to the
    /// same folder: trimmed, without trailing separators, so "/media" and "/media/" are the same
    /// folder. A path made only of separators stays "/", and a blank path stays empty. Never saved.
    /// </summary>
    public string EffectiveLibraryPath
    {
        get
        {
            string path = (LibraryPath ?? string.Empty).Trim();
            string trimmed = path.TrimEnd('/', '\\');
            return trimmed.Length == 0 && path.Length > 0 ? "/" : trimmed;
        }
    }

    // =====================
    // Content
    // =====================

    /// <summary>
    /// Gets or sets a value indicating whether to sync movies/VOD content.
    /// </summary>
    public bool SyncMovies { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether to sync series content.
    /// </summary>
    public bool SyncSeries { get; set; } = true;

    /// <summary>
    /// Gets or sets the movie categories sync mode.
    /// "Include" = Select specific categories to sync.
    /// "Exclude" = Select categories to exclude from syncing.
    /// </summary>
    public string MovieCategoriesMode { get; set; } = "Include";

    /// <summary>
    /// Gets or sets the series categories sync mode.
    /// "Include" = Select specific categories to sync.
    /// "Exclude" = Select categories to exclude from syncing.
    /// </summary>
    public string SeriesCategoriesMode { get; set; } = "Include";

    /// <summary>
    /// Gets or sets the array of selected VOD category IDs to sync.
    /// Empty array means sync all categories.
    /// </summary>
    public int[] SelectedVodCategoryIds { get; set; } = Array.Empty<int>();

    /// <summary>
    /// Gets or sets the array of selected Series category IDs to sync.
    /// Empty array means sync all categories.
    /// </summary>
    public int[] SelectedSeriesCategoryIds { get; set; } = Array.Empty<int>();

    /// <summary>
    /// Gets or sets VOD stream IDs to exclude from sync, even if their category is selected.
    /// Empty array means no per-movie exclusions (sync every movie in the selected categories).
    /// </summary>
    public int[] ExcludedVodStreamIds { get; set; } = Array.Empty<int>();

    /// <summary>
    /// Gets or sets series IDs to exclude from sync, even if their category is selected.
    /// Empty array means no per-series exclusions (sync every series in the selected categories).
    /// </summary>
    public int[] ExcludedSeriesIds { get; set; } = Array.Empty<int>();

    /// <summary>
    /// Gets or sets a value indicating whether to skip series that already have STRM files.
    /// </summary>
    public bool SmartSkipExisting { get; set; } = true;

    // =====================
    // Folder Organization
    // =====================

    /// <summary>
    /// Gets or sets the movie folder mode.
    /// "Single" = all movies sync to root Movies folder.
    /// "Multiple" = movies sync to custom subfolders based on category mappings.
    /// </summary>
    public string MovieFolderMode { get; set; } = "Single";

    /// <summary>
    /// Gets or sets the movie folder mappings.
    /// Format: one mapping per line, "FolderName=CategoryId1,CategoryId2,CategoryId3".
    /// </summary>
    public string MovieFolderMappings { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the series folder mode.
    /// "Single" = all series sync to root Series folder.
    /// "Multiple" = series sync to custom subfolders based on category mappings.
    /// </summary>
    public string SeriesFolderMode { get; set; } = "Single";

    /// <summary>
    /// Gets or sets the series folder mappings.
    /// Format: one mapping per line, "FolderName=CategoryId1,CategoryId2,CategoryId3".
    /// </summary>
    public string SeriesFolderMappings { get; set; } = string.Empty;

    // =====================
    // Metadata
    // =====================

    /// <summary>
    /// Gets or sets folder name to TMDb ID overrides for movies.
    /// Format: one mapping per line, "FolderName=TmdbID".
    /// </summary>
    public string TmdbFolderIdOverrides { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets folder name to TVDb ID overrides for series.
    /// Format: one mapping per line, "FolderName=TvdbID".
    /// </summary>
    public string TvdbFolderIdOverrides { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets custom terms to remove from movie and series titles.
    /// One term per line.
    /// </summary>
    public string CustomTitleRemoveTerms { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets regex patterns to remove from STRM file names.
    /// One .NET regex per line.
    /// </summary>
    public string RegexRemovalPatterns { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether to download artwork from the provider
    /// for content that could not be matched to TMDb/TVDb.
    /// </summary>
    public bool DownloadArtworkForUnmatched { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether to proactively fetch media info
    /// during sync and write NFO sidecar files.
    /// </summary>
    public bool EnableProactiveMediaInfo { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether to retry metadata lookup without the year
    /// if the year-qualified lookup returns no result.
    /// </summary>
    public bool FallbackToYearlessLookup { get; set; }

    // =====================
    // Dispatcharr Mode
    // =====================

    /// <summary>
    /// Gets or sets a value indicating whether movies sharing a provider-supplied TMDB id are
    /// written to one folder, so Jellyfin shows them as versions of a single film (GitHub #88).
    /// <para>
    /// Only ids the provider itself returned are grouped. An id a name lookup guessed is left
    /// alone, because a lookup can hand a film and its remake the same id.
    /// </para>
    /// <para>
    /// Turning this on affects newly synced movies only. Folders already on disk are moved by the
    /// separate regroup action, so a sync never renames anything on its own.
    /// </para>
    /// </summary>
    public bool GroupMoviesByTmdbId { get; set; }

    /// <summary>
    /// Gets or sets the rules that give a movie version a language label, one rule per line as
    /// "regex=LABEL". Rules are matched against the names of the categories the stream sits in (the
    /// stream name is only read when no category is known); the first rule in list order that
    /// matches wins.
    /// <para>
    /// The label is written in front of the quality label ("DE", "EN HEVC 4K"), so versions of one
    /// film grouped into a folder can be told apart in Jellyfin's version picker. Empty rules give no
    /// language labels, and so keep the earlier file names, only while
    /// <see cref="VersionLanguageDefault"/> is empty too; otherwise every stream gets that default.
    /// </para>
    /// </summary>
    public string VersionLanguageRules { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the language label used when no rule in <see cref="VersionLanguageRules"/>
    /// matches. Empty leaves such a stream without a language label.
    /// </summary>
    public string VersionLanguageDefault { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether a grouped film keeps only one stream per version
    /// label. When two streams of one film end up with the same label ("DE" from two catalogues),
    /// only the one with the lowest stream id is written; the other's file, which would otherwise
    /// carry its stream id ("… - DE - 813658.strm"), is not written and an earlier one is removed.
    /// <para>
    /// Only applies with <see cref="GroupMoviesByTmdbId"/> on and a language label set, and not to
    /// Dispatcharr's per-provider files. When the stream holding a label leaves the provider, or a
    /// stream with a lower id arrives, the file is rewritten in place for the new stream, so the
    /// Jellyfin item stays the same. The cost: the dropped streams are no longer there as a spare
    /// when the kept one stops working while the provider still lists it.
    /// </para>
    /// </summary>
    public bool OneStreamPerVersionLabel { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether Dispatcharr mode is enabled.
    /// </summary>
    public bool EnableDispatcharrMode { get; set; }

    /// <summary>
    /// Gets or sets the base URL of the Dispatcharr instance, protocol and port included.
    /// <para>
    /// Empty means "the same host as <see cref="BaseUrl"/>", which is what every install did before
    /// this field existed. Dispatcharr on a different host or port was simply broken: the JWT login
    /// was posted to the Xtream endpoint, which has no such route and answers 404 (GitHub #83).
    /// </para>
    /// </summary>
    public string DispatcharrBaseUrl { get; set; } = string.Empty;

    /// <summary>
    /// Gets the URL Dispatcharr calls actually go to: the dedicated one when set, otherwise the
    /// Xtream base URL. Any trailing slash is removed, because every caller appends "/api/...".
    /// A path is kept, so Dispatcharr behind a reverse proxy on a subpath works.
    /// </summary>
    public string EffectiveDispatcharrBaseUrl
    {
        get
        {
            string configured = string.IsNullOrWhiteSpace(DispatcharrBaseUrl) ? BaseUrl : DispatcharrBaseUrl;
            return (configured ?? string.Empty).Trim().TrimEnd('/');
        }
    }

    /// <summary>
    /// Gets or sets the Dispatcharr REST API username.
    /// </summary>
    public string DispatcharrApiUser { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the Dispatcharr REST API password.
    /// </summary>
    public string DispatcharrApiPass { get; set; } = string.Empty;

    // =====================
    // Incremental Sync
    // =====================

    /// <summary>
    /// Gets or sets a value indicating whether incremental sync is enabled.
    /// </summary>
    public bool EnableIncrementalSync { get; set; } = true;

    /// <summary>
    /// Gets or sets the number of days between forced full syncs.
    /// </summary>
    public int FullSyncIntervalDays { get; set; } = 7;

    // =====================
    // Orphan Cleanup
    // =====================

    /// <summary>
    /// Gets or sets a value indicating whether to remove orphaned STRM files.
    /// </summary>
    public bool CleanupOrphans { get; set; } = true;

    /// <summary>
    /// Gets or sets the orphan safety threshold (0.0 to 1.0).
    /// </summary>
    public double OrphanSafetyThreshold { get; set; } = 0.20;

    // =====================
    // Performance
    // =====================

    /// <summary>
    /// Gets or sets the number of parallel API requests during sync.
    /// </summary>
    public int SyncParallelism { get; set; } = 10;

    /// <summary>
    /// Gets or sets a value indicating whether movies without a TMDB match (provider ID, lookup, or override)
    /// are skipped during sync instead of creating unmatched STRM entries.
    /// </summary>
    public bool SkipUnmatchedMovies { get; set; }

    /// <summary>
    /// Gets or sets the number of categories to process per batch during sync.
    /// Set to 0 to disable batching.
    /// </summary>
    public int CategoryBatchSize { get; set; } = 25;

    /// <summary>
    /// Gets or sets the delay in milliseconds between API requests.
    /// </summary>
    public int RequestDelayMs { get; set; } = 50;

    /// <summary>
    /// Gets or sets the maximum number of retries for rate-limited requests.
    /// </summary>
    public int MaxRetries { get; set; } = 3;

    /// <summary>
    /// Gets or sets the initial retry delay in milliseconds after a 429 response.
    /// </summary>
    public int RetryDelayMs { get; set; } = 1000;

    /// <summary>
    /// Gets or sets the per-request timeout in seconds for calls to this provider.
    /// Providers with hundreds of thousands of entries can take minutes to answer a single
    /// catalog call, which the previous fixed 100 second HttpClient default could not cover.
    /// </summary>
    public int TimeoutSeconds { get; set; } = 300;

    /// <summary>
    /// Validates and clamps all configuration values to safe ranges.
    /// </summary>
    public void Validate()
    {
        SyncParallelism = Math.Clamp(SyncParallelism, 1, 20);

        if (CategoryBatchSize < 0)
        {
            CategoryBatchSize = 0;
        }
        else if (CategoryBatchSize > 100)
        {
            CategoryBatchSize = 100;
        }

        RequestDelayMs = Math.Max(RequestDelayMs, 0);
        MaxRetries = Math.Clamp(MaxRetries, 0, 10);
        // Upper bound matters: the retry delay doubles on each attempt, so an unbounded value
        // turns an ordinary timeout into a multi-day wait and eventually overflows Task.Delay.
        RetryDelayMs = Math.Clamp(RetryDelayMs, 0, 60000);
        TimeoutSeconds = Math.Clamp(TimeoutSeconds, 10, 3600);

        OrphanSafetyThreshold = Math.Clamp(OrphanSafetyThreshold, 0.0, 1.0);

        FullSyncIntervalDays = Math.Clamp(FullSyncIntervalDays, 1, 30);
    }
}
