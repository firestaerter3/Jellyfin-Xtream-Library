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
using System.Linq;
using System.Threading;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// Gives the Jellyfin item of one NFO the genres the NFO gets, without a metadata refresh. A
/// refresh would read the whole NFO again, and the NFO has actor names only, so the role names in
/// the cast list would be lost.
/// <para>
/// Each item is saved on its own with <see cref="ILibraryManager.UpdateItemAsync"/>. That leaves
/// people, seasons and episodes alone and, unlike <c>Video.UpdateToRepositoryAsync</c>, does not
/// copy images and texts to the other versions of a movie. <see cref="ItemUpdateType.MetadataImport"/>
/// is below what Jellyfin's NFO savers react to, so no NFO is written. As with every save, Jellyfin
/// measures an image again whose file changed.
/// </para>
/// <para>
/// An image that is still a web address breaks all of that: Jellyfin then downloads it during the
/// save and saves the item once more in its own way, which copies images, texts and genres to all
/// versions of a movie, can write an NFO, and removes the image when the address is gone. Such an
/// item is left alone.
/// </para>
/// </summary>
internal sealed class GenreItemUpdate
{
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger _logger;
    private readonly string _nfoPath;
    private readonly bool _isMovie;
    private readonly bool _dryRun;
    private bool _compareOnly;

    /// <summary>
    /// Initializes a new instance of the <see cref="GenreItemUpdate"/> class.
    /// </summary>
    /// <param name="libraryManager">Jellyfin's library manager.</param>
    /// <param name="logger">Logger for failures.</param>
    /// <param name="nfoPath">The NFO file.</param>
    /// <param name="rootElement">Its root element: <c>movie</c> or <c>tvshow</c>.</param>
    /// <param name="dryRun">When true, decide but save nothing.</param>
    public GenreItemUpdate(ILibraryManager libraryManager, ILogger logger, string nfoPath, string rootElement, bool dryRun)
    {
        _libraryManager = libraryManager;
        _logger = logger;
        _nfoPath = nfoPath;
        _isMovie = rootElement == "movie";
        _dryRun = dryRun;
    }

    /// <summary>Gets what happened to the item; null when nothing had to be decided.</summary>
    public GenreItemOutcome? Outcome { get; private set; }

    /// <summary>Gets a value indicating whether the item itself was saved, also when a later step failed.</summary>
    public bool ItemChanged { get; private set; }

    /// <summary>Gets the number of other versions of the movie that were saved.</summary>
    public int VersionsChanged { get; private set; }

    /// <summary>Gets the number of other versions left alone: locked, with other genres, or with a newer NFO.</summary>
    public int VersionsLeft { get; private set; }

    /// <summary>
    /// Finds the item, decides, and saves it when its genres have to change.
    /// </summary>
    /// <param name="oldGenres">The genres Jellyfin reads from the NFO as it is now.</param>
    /// <param name="newGenres">The genres it reads after the rewrite; the same when the NFO does not change.</param>
    /// <param name="leftToProviders">Whether the NFO has no genres so that Jellyfin's providers supply them.</param>
    /// <returns>What happened to the item.</returns>
    public GenreItemOutcome Apply(IReadOnlyCollection<string> oldGenres, IReadOnlyCollection<string> newGenres, bool leftToProviders)
    {
        try
        {
            Outcome = ApplyCore(oldGenres, newGenres, leftToProviders);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Genre rewrite: updating the item of {NfoPath} failed", _nfoPath);
            Outcome = GenreItemOutcome.Failed;
        }

        return Outcome.Value;
    }

    /// <summary>
    /// For an NFO that needs no change: notes an item that has other genres, and saves nothing.
    /// The plugin cannot tell a hand edit from an old value, and must not undo a hand edit.
    /// </summary>
    /// <param name="genres">The genres Jellyfin reads from the NFO.</param>
    public void Compare(IReadOnlyCollection<string> genres)
    {
        // With the same genres as old and new, Apply never gets to a save, so a lock or an image
        // that is still a web address is no reason to pass over the item.
        _compareOnly = true;
        if (Apply(genres, genres, false) is GenreItemOutcome.NotInJellyfin or GenreItemOutcome.NfoNotRead)
        {
            Outcome = null;
        }
    }

    private static bool IsLocked(BaseItem item)
        => item.IsLocked || item.LockedFields.Contains(MetadataField.Genres);

    // The images Jellyfin downloads during a save (LibraryManager.ImageNeedsRefresh).
    private static bool HasWebImage(BaseItem item)
        => item.ImageInfos.Any(i => i.Path is not null && !i.IsLocalFile);

    // Without regard to order: Jellyfin's metadata editor sorts the genres when any field is saved.
    private static bool SameGenres(IEnumerable<string> a, IEnumerable<string> b)
        => a.ToHashSet(StringComparer.Ordinal).SetEquals(b);

    // The rule of Jellyfin's NFO provider (BaseNfoProvider.HasChanged). A missing file is not newer.
    private static bool IsNewer(DateTime nfoDate, DateTime saved)
        => nfoDate - saved > TimeSpan.FromMinutes(1);

    private GenreItemOutcome ApplyCore(IReadOnlyCollection<string> oldGenres, IReadOnlyCollection<string> newGenres, bool leftToProviders)
    {
        string? itemPath = ItemPath();
        if (itemPath is null)
        {
            return GenreItemOutcome.NfoNotRead;
        }

        // The id Jellyfin itself gives an item with this path and type. This returns the one
        // object Jellyfin works with, so an edit of another field is never overwritten by an
        // older copy.
        var item = _libraryManager.GetItemById(_libraryManager.GetNewItemId(itemPath, _isMovie ? typeof(Movie) : typeof(Series)));
        if (_isMovie ? item is not Movie : item is not Series)
        {
            return GenreItemOutcome.NotInJellyfin;
        }

        if (_isMovie && !item!.IsInMixedFolder && OtherMovieNfoComesFirst())
        {
            return GenreItemOutcome.NfoNotRead;
        }

        // Read before the item's fields: the file system and the database can be slow, and nothing
        // slow may stand between looking at the locks and genres and setting the genres.
        var nfoDate = File.GetLastWriteTimeUtc(_nfoPath);
        bool versionHasWebImage = !_compareOnly && item is Movie main
            && _libraryManager.GetLocalAlternateVersionIds(main).ToList().Any(id => HasWebImage(
                _libraryManager.GetItemById(id) ?? throw new InvalidOperationException("Another version of the movie could not be read.")));
        bool locked = IsLocked(item!);
        if (locked && !_compareOnly)
        {
            return GenreItemOutcome.Locked;
        }

        if (!_compareOnly && (versionHasWebImage || HasWebImage(item!)))
        {
            return GenreItemOutcome.WebImage;
        }

        if (leftToProviders)
        {
            return GenreItemOutcome.LeftToProviders;
        }

        // Known gap: Jellyfin has no lock a plugin could take, so an edit made in the
        // microseconds between a comparison below and Save setting the genres is overwritten.
        var outcome = GenreItemOutcome.AlreadyRight;
        if (!SameGenres(item!.Genres, newGenres))
        {
            // Before anything is saved: a save makes the item newer than the NFO, and the scan
            // would then miss whatever else changed in the NFO. No scan reads it for a locked item.
            if (!locked && IsNewer(nfoDate, item.DateLastSaved))
            {
                return GenreItemOutcome.WaitingForScan;
            }

            if (!SameGenres(item.Genres, oldGenres))
            {
                return GenreItemOutcome.OtherGenres;
            }

            Save(item, newGenres, nfoDate);
            ItemChanged = true;
            outcome = GenreItemOutcome.Changed;
        }

        if (item is Movie movie)
        {
            UpdateVersions(movie, oldGenres, newGenres);
        }

        return outcome;
    }

    /// <summary>
    /// Gives the other local versions of a movie the same genres, each saved on its own.
    /// <para>
    /// Known gap: a version left alone here (locked, or with other genres) is only counted in later
    /// runs, also after it is unlocked, because the rewritten NFO no longer shows its old genres. It
    /// gets the movie's genres when Jellyfin itself next saves the movie.
    /// </para>
    /// </summary>
    private void UpdateVersions(Movie movie, IReadOnlyCollection<string> oldGenres, IReadOnlyCollection<string> newGenres)
    {
        foreach (var id in _libraryManager.GetLocalAlternateVersionIds(movie).ToList())
        {
            if (_libraryManager.GetItemById(id) is not Video version)
            {
                continue;
            }

            var nfoDate = File.GetLastWriteTimeUtc(Path.ChangeExtension(version.Path, ".nfo"));
            if (SameGenres(version.Genres, newGenres))
            {
                continue;
            }

            if (IsLocked(version)
                || IsNewer(nfoDate, version.DateLastSaved)
                || !SameGenres(version.Genres, oldGenres))
            {
                VersionsLeft++;
                continue;
            }

            Save(version, newGenres, nfoDate);
            VersionsChanged++;
        }
    }

    private void Save(BaseItem item, IReadOnlyCollection<string> genres, DateTime nfoDate)
    {
        // Saving sets DateLastSaved to the clock. When the clock was set back since the last save,
        // that can be before the NFO's date, and the next scan would read the NFO again.
        if (IsNewer(nfoDate, DateTime.UtcNow))
        {
            throw new InvalidOperationException("The date of the NFO is in the future.");
        }

        // Looked at before, but a refresh can have added one since, for example while the movie
        // itself was being saved.
        if (HasWebImage(item))
        {
            throw new InvalidOperationException("An image of the item is a web address.");
        }

        if (_dryRun)
        {
            return;
        }

        var before = item.Genres;
        var after = genres.ToArray();
        item.Genres = after;
        try
        {
            // Not cancellable: a save is finished or fails, and the rewrite stops between files.
            _libraryManager.UpdateItemAsync(item, item.GetParent(), ItemUpdateType.MetadataImport, CancellationToken.None)
                .GetAwaiter()
                .GetResult();
        }
        catch
        {
            // Jellyfin keeps using this object, so take the genres back, unless someone else has
            // set them by now. DateLastSaved is not taken back: no NFO was newer than the item, so
            // it hides nothing, while an old date could make a scan read the NFO again.
            if (ReferenceEquals(item.Genres, after))
            {
                item.Genres = before;
            }

            throw;
        }
    }

    /// <summary>
    /// The path of the item that reads this NFO: the series folder with a <c>tvshow.nfo</c>, or
    /// the STRM file whose name with <c>.nfo</c> is this file. Null when there is none. The check
    /// that the file exists under the name Jellyfin asks for leaves it to the volume whether case
    /// counts.
    /// </summary>
    private string? ItemPath()
    {
        string folder = Path.GetDirectoryName(_nfoPath)!;
        if (!_isMovie)
        {
            return File.Exists(Path.Combine(folder, "tvshow.nfo")) ? folder : null;
        }

        return Directory.GetFiles(folder)
            .Where(f => f.EndsWith(".strm", StringComparison.OrdinalIgnoreCase))
            .FirstOrDefault(f =>
            {
                string read = Path.ChangeExtension(f, ".nfo");
                return string.Equals(read, _nfoPath, StringComparison.OrdinalIgnoreCase) && File.Exists(read);
            });
    }

    private bool OtherMovieNfoComesFirst()
    {
        string first = Path.Combine(Path.GetDirectoryName(_nfoPath)!, "movie.nfo");
        return !string.Equals(first, _nfoPath, StringComparison.OrdinalIgnoreCase) && File.Exists(first);
    }
}
