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

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// What happened to one NFO file.
/// </summary>
public enum GenreRewriteOutcome
{
    /// <summary>The genre lines were replaced (or would be, in a dry run).</summary>
    Changed,

    /// <summary>The genres Jellyfin reads from the file already match the current settings.</summary>
    Unchanged,

    /// <summary>The file is not shaped the way this plugin writes it.</summary>
    SkippedNotOurs,

    /// <summary>The file is not valid UTF-8 or not well-formed XML.</summary>
    SkippedUnreadable,

    /// <summary>The genre elements are not on lines of their own, as this plugin writes them.</summary>
    SkippedUnexpectedLayout,

    /// <summary>Reading or writing the file failed.</summary>
    SkippedIoError,

    /// <summary>The file is a symbolic link.</summary>
    SkippedLink,

    /// <summary>The file changed while it was being rewritten, so it was left as it now is.</summary>
    SkippedChangedMeanwhile,

    /// <summary>
    /// The settings would change the new genres again on a second run (custom mappings that map
    /// a target on to something else), so the file was left alone.
    /// </summary>
    SkippedUnstableRules,

    /// <summary>
    /// The folder holds more than one NFO with the expected name, differing only in case, so it
    /// is not clear which one Jellyfin reads; none of them was touched.
    /// </summary>
    SkippedAmbiguousName,

    /// <summary>
    /// The item, or its Genres field, is locked in Jellyfin. The file was left alone too, so a run
    /// after unlocking handles both.
    /// </summary>
    SkippedLockedItem,

    /// <summary>
    /// An image of the item, or of another version of the movie, is still a web address
    /// (<see cref="GenreItemOutcome.WebImage"/>). The file was left alone too, so a run after
    /// Jellyfin has stored the image handles both.
    /// </summary>
    SkippedWebImage,

    /// <summary>Updating the item in Jellyfin failed. The file was left alone, so the next run tries again.</summary>
    SkippedItemFailed,
}
