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

    /// <summary>Gets or sets a value indicating whether the run stopped at the change limit.</summary>
    public bool StoppedAtLimit { get; set; }

    /// <summary>Gets or sets a value indicating whether the run stopped because a sync started.</summary>
    public bool StoppedForSync { get; set; }

    /// <summary>Gets the first changed files, relative to their library folder, for checking a trial run.</summary>
    public List<string> ChangedFiles { get; } = new();

    internal void NoteFolder(string reason)
        => FolderProblems[reason] = FolderProblems.TryGetValue(reason, out int n) ? n + 1 : 1;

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
