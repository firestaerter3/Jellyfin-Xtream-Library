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

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// Counts from a genre rewrite.
/// </summary>
public sealed class GenreRewriteResult
{
    /// <summary>Gets or sets a value indicating whether nothing was written.</summary>
    public bool DryRun { get; set; }

    /// <summary>Gets or sets the number of candidate NFO files looked at.</summary>
    public int Scanned { get; set; }

    /// <summary>Gets or sets the number of files changed (or that would be, in a dry run).</summary>
    public int Changed { get; set; }

    /// <summary>Gets or sets the number of files whose genres already matched.</summary>
    public int Unchanged { get; set; }

    /// <summary>Gets the number of skipped files per reason.</summary>
    public Dictionary<string, int> Skipped { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Gets the number of library folders that could not be walked, per reason: missing,
    /// unreadable, or a symbolic link (not followed). A missing folder means part of the library
    /// was not looked at, so a run with these is not a full one.
    /// </summary>
    public Dictionary<string, int> FolderProblems { get; } = new(StringComparer.Ordinal);

    /// <summary>Gets or sets the number of movies and series in Jellyfin whose genres were set (or would be, in a dry run).</summary>
    public int ItemsChanged { get; set; }

    /// <summary>Gets or sets the number of other versions of those movies whose genres were set (or would be).</summary>
    public int VersionsChanged { get; set; }

    /// <summary>Gets or sets the number of other versions left alone: locked, with other genres, or with an NFO that is newer or whose date cannot be read.</summary>
    public int VersionsLeft { get; set; }

    /// <summary>Gets the number of items in Jellyfin that were left alone, per reason.</summary>
    public Dictionary<string, int> ItemsLeft { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Gets the number of items for which nothing had to change, per state. These were not left out
    /// of a change, so they are not in <see cref="ItemsLeft"/>. <c>AlreadyRight</c>: the item has the
    /// genres. The other states are only counted here when the NFO needed no change: the item has
    /// the genres and is locked (<c>Locked</c>) or has an image that is not stored yet
    /// (<c>WebImage</c>), or no item reads the NFO (<c>NotInJellyfin</c>, <c>NfoNotRead</c>). An NFO
    /// without genres is not compared with its item, so it is not counted.
    /// </summary>
    public Dictionary<string, int> ItemsNoChangeNeeded { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Gets the first NFOs whose item has other genres than the NFO's old and new ones, relative
    /// to their library folder.
    /// </summary>
    public List<string> OtherGenresFiles { get; } = new();

    /// <summary>Gets or sets the number of NFOs whose item could not be read or saved.</summary>
    public int ItemFailures { get; set; }

    /// <summary>Gets the first of those NFOs, relative to their library folder.</summary>
    public List<string> FailedFiles { get; } = new();

    /// <summary>Gets or sets a value indicating whether the run stopped at the change limit.</summary>
    public bool StoppedAtLimit { get; set; }

    /// <summary>Gets or sets a value indicating whether the run stopped because a sync started.</summary>
    public bool StoppedForSync { get; set; }

    /// <summary>Gets or sets a value indicating whether the run stopped because a library scan started.</summary>
    public bool StoppedForScan { get; set; }

    /// <summary>Gets the first changed files, relative to their library folder, for checking a trial run.</summary>
    public List<string> ChangedFiles { get; } = new();

    internal void NoteFolder(string reason)
        => FolderProblems[reason] = FolderProblems.TryGetValue(reason, out int n) ? n + 1 : 1;

    /// <summary>
    /// Adds what happened to the item of one NFO.
    /// </summary>
    /// <param name="update">The update, after it was applied or skipped.</param>
    /// <param name="file">The NFO, relative to its library folder.</param>
    internal void CountItem(GenreItemUpdate update, string file)
    {
        ItemsChanged += update.ItemChanged ? 1 : 0;
        VersionsChanged += update.VersionsChanged;
        VersionsLeft += update.VersionsLeft;
        switch (update.Outcome)
        {
            case null:
            case GenreItemOutcome.Changed:
                return;
            case GenreItemOutcome.Failed:
                ItemFailures++;
                AddFile(FailedFiles, file);
                return;
            case GenreItemOutcome.OtherGenres:
                AddFile(OtherGenresFiles, file);
                break;
        }

        string reason = update.Outcome.Value.ToString();
        var counts = update.NoChangeNeeded ? ItemsNoChangeNeeded : ItemsLeft;
        counts[reason] = counts.TryGetValue(reason, out int n) ? n + 1 : 1;
    }

    internal static void AddFile(List<string> files, string file)
    {
        if (files.Count < NfoGenreRewriter.ChangedFilesListed)
        {
            files.Add(file);
        }
    }

    internal void Count(GenreRewriteOutcome outcome)
    {
        switch (outcome)
        {
            case GenreRewriteOutcome.Changed:
                Changed++;
                break;
            case GenreRewriteOutcome.Unchanged:
                Unchanged++;
                break;
            default:
                string reason = outcome.ToString();
                Skipped[reason] = Skipped.TryGetValue(reason, out int n) ? n + 1 : 1;
                break;
        }
    }
}
