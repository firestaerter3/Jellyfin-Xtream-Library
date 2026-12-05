using System;
using System.Collections.Generic;

namespace Jellyfin.Xtream.Library.Service.Models;

/// <summary>
/// Represents a point-in-time snapshot of all content from an Xtream provider.
/// Used for incremental sync to detect changes between sync runs.
/// </summary>
public class ContentSnapshot
{
    /// <summary>
    /// Gets or sets the snapshot format version for future compatibility.
    /// </summary>
    public int Version { get; set; } = 1;

    /// <summary>
    /// Gets or sets when this snapshot was created.
    /// </summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>
    /// Gets or sets the provider URL this snapshot was created from.
    /// Used to detect provider changes that require full sync.
    /// </summary>
    public string ProviderUrl { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a fingerprint of configuration settings that affect folder structure.
    /// When this changes (e.g., folder mode, category selection, metadata settings),
    /// a full sync is forced to ensure content is placed in the correct locations.
    /// </summary>
    public string ConfigFingerprint { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether every series STRM was last written with the ids
    /// from get_series_info. False in snapshots from before 2.0.12.0: in Dispatcharr Mode those
    /// versions wrote ids Dispatcharr's /series/ route does not accept (GitHub #153), and smart
    /// skip would never rewrite them, so the next series pass skips nothing.
    /// </summary>
    public bool SeriesIdsFromXtreamApi { get; set; }

    /// <summary>
    /// Gets or sets a hash of the provider login (username and password) this snapshot was written
    /// with. The STRM URLs carry that login, and neither the incremental filter nor series smart
    /// skip looks at it, so a changed login would otherwise leave every file on the old one. Null in
    /// snapshots from before it was recorded, which compare as unchanged.
    /// </summary>
    public string? LoginFingerprint { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether movie files on disk may still carry language labels.
    /// Set while labels apply (TMDB grouping on and a rule or default set), and kept after they stop
    /// applying until a complete full movie run has written every file without them. While it is
    /// set, a stream's files under an earlier name are removed when the current one is written;
    /// otherwise a sync only deletes through orphan cleanup. False in older snapshots.
    /// </summary>
    public bool MovieLanguageLabelsWritten { get; set; }

    /// <summary>
    /// Gets or sets all movies indexed by StreamId.
    /// </summary>
    public Dictionary<int, MovieSnapshot> Movies { get; set; } = new();

    /// <summary>
    /// Gets or sets all series indexed by SeriesId.
    /// </summary>
    public Dictionary<int, SeriesSnapshot> Series { get; set; } = new();

    /// <summary>
    /// Gets or sets, per VOD category id, when that category was first unread: its listing failed
    /// or came back empty while this snapshot still held movies under it. Those movies are kept on
    /// disk and in <see cref="Movies"/> until the category answers again or has been unread longer
    /// than the provider's full sync interval (GitHub #171). Empty in older snapshots.
    /// </summary>
    public Dictionary<int, DateTime> UnreadMovieCategoriesSince { get; set; } = new();

    /// <summary>
    /// Gets or sets the same as <see cref="UnreadMovieCategoriesSince"/>, for series categories.
    /// </summary>
    public Dictionary<int, DateTime> UnreadSeriesCategoriesSince { get; set; } = new();

    /// <summary>
    /// Gets or sets metadata about this snapshot.
    /// </summary>
    public SnapshotMetadata Metadata { get; set; } = new();
}

/// <summary>
/// Snapshot of a single movie's key identifying fields.
/// </summary>
public class MovieSnapshot
{
    /// <summary>
    /// Gets or sets the unique stream identifier.
    /// </summary>
    public int StreamId { get; set; }

    /// <summary>
    /// Gets or sets the movie name.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the stream icon/poster URL.
    /// </summary>
    public string StreamIcon { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the container extension (e.g., "mkv", "mp4").
    /// </summary>
    public string? ContainerExtension { get; set; }

    /// <summary>
    /// Gets or sets the category ID this movie belongs to.
    /// </summary>
    public int CategoryId { get; set; }

    /// <summary>
    /// Gets or sets when the movie was added to the provider (Unix timestamp string from API).
    /// </summary>
    public string Added { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the MD5 checksum of key fields for change detection.
    /// </summary>
    public string Checksum { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the folder this stream was written to, without the library path.
    /// Empty in a snapshot written before this was recorded (GitHub #88).
    /// </summary>
    public string FolderName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the TMDB id the item resolved to, if any.
    /// </summary>
    public int? TmdbId { get; set; }

    /// <summary>
    /// Gets or sets where <see cref="TmdbId"/> came from. Only a provider-supplied id is safe to
    /// merge two items on.
    /// </summary>
    public ItemIdSource TmdbIdSource { get; set; }

    /// <summary>
    /// Gets or sets the stream whose title named the shared folder, when this item was grouped.
    /// <para>
    /// Recorded rather than worked out again later: which stream ends up owning a folder depends
    /// on the order a run processed them, and a later run that recomputed a different owner would
    /// hand the plain file name to a second stream and overwrite the first one's file.
    /// </para>
    /// </summary>
    public int? GroupOwnerStreamId { get; set; }
}

/// <summary>
/// Snapshot of a single series's key identifying fields.
/// </summary>
public class SeriesSnapshot
{
    /// <summary>
    /// Gets or sets the unique series identifier.
    /// </summary>
    public int SeriesId { get; set; }

    /// <summary>
    /// Gets or sets the series name.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the cover art URL.
    /// </summary>
    public string Cover { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the category ID this series belongs to.
    /// </summary>
    public int CategoryId { get; set; }

    /// <summary>
    /// Gets or sets the total number of episodes across all seasons.
    /// </summary>
    public int EpisodeCount { get; set; }

    /// <summary>
    /// Gets or sets the episode numbers per season the provider listed, as written by
    /// <c>EpisodeNumberSet.Encode</c> (for example <c>1:1-12,14;2:1-10</c>). Lets a skip check
    /// confirm that every listed episode has a file, which a count alone cannot: a file of an
    /// episode the provider no longer lists would stand in for a missing one (CodeRabbit on #213).
    /// Null in a snapshot written before this was recorded; the checks then use the count only.
    /// </summary>
    public string? EpisodeNumbers { get; set; }

    /// <summary>
    /// Gets or sets when the series was last modified.
    /// </summary>
    public DateTime LastModified { get; set; }

    /// <summary>
    /// Gets or sets the MD5 checksum of key fields for change detection.
    /// </summary>
    public string Checksum { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the folder this series was written to, without the library path.
    /// Empty in a snapshot written before this was recorded (GitHub #88).
    /// </summary>
    public string FolderName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the TMDB id the series resolved to, if any.
    /// </summary>
    public int? TmdbId { get; set; }

    /// <summary>
    /// Gets or sets the TVDB id the series resolved to, if any. Series folders prefer TVDB.
    /// </summary>
    public int? TvdbId { get; set; }

    /// <summary>
    /// Gets or sets where the recorded id came from.
    /// </summary>
    public ItemIdSource IdSource { get; set; }
}

/// <summary>
/// Metadata about a content snapshot.
/// </summary>
public class SnapshotMetadata
{
    /// <summary>
    /// Gets or sets the total number of movies in the snapshot.
    /// </summary>
    public int TotalMovies { get; set; }

    /// <summary>
    /// Gets or sets the total number of series in the snapshot.
    /// </summary>
    public int TotalSeries { get; set; }

    /// <summary>
    /// Gets or sets how long it took to create this snapshot.
    /// </summary>
    public TimeSpan SnapshotDuration { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the snapshot completed successfully.
    /// Incomplete snapshots should not be used for incremental sync.
    /// </summary>
    public bool IsComplete { get; set; } = true;
}

/// <summary>
/// Statistical information about a sync delta.
/// </summary>
public class DeltaStatistics
{
    /// <summary>
    /// Gets or sets the total number of items in the current dataset.
    /// </summary>
    public int TotalItems { get; set; }

    /// <summary>
    /// Gets or sets the number of new items.
    /// </summary>
    public int NewItems { get; set; }

    /// <summary>
    /// Gets or sets the number of modified items.
    /// </summary>
    public int ModifiedItems { get; set; }

    /// <summary>
    /// Gets or sets the number of removed items.
    /// </summary>
    public int RemovedItems { get; set; }

    /// <summary>
    /// Gets or sets the number of unchanged items.
    /// </summary>
    public int UnchangedItems { get; set; }

    /// <summary>
    /// Gets the percentage of items that changed (new, modified, or removed)
    /// relative to the total universe of items (current + removed).
    /// </summary>
    public double ChangePercentage
    {
        get
        {
            var totalUniverse = TotalItems + RemovedItems;
            return totalUniverse > 0
                ? ((NewItems + ModifiedItems + RemovedItems) / (double)totalUniverse) * 100
                : 0;
        }
    }
}
