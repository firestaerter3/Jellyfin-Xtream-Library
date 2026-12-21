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
/// What a genre rewrite did with the Jellyfin item an NFO belongs to.
/// </summary>
public enum GenreItemOutcome
{
    /// <summary>The item's genres were set (or would be, in a dry run).</summary>
    Changed,

    /// <summary>The item already has the genres.</summary>
    AlreadyRight,

    /// <summary>The item, or its Genres field, is locked in Jellyfin.</summary>
    Locked,

    /// <summary>
    /// The item, or another version of the movie, has an image Jellyfin has not stored yet but
    /// knows by web address only. A save would make Jellyfin change more than the genres.
    /// </summary>
    WebImage,

    /// <summary>The NFO is newer than the item, so Jellyfin's next scan reads it.</summary>
    WaitingForScan,

    /// <summary>
    /// The item has genres that are neither the NFO's old nor its new ones: a person or another
    /// tool set them, so they are left as they are.
    /// </summary>
    OtherGenres,

    /// <summary>
    /// The NFO leaves the genres to Jellyfin's metadata providers. The item keeps its genres
    /// until such a provider replaces them.
    /// </summary>
    LeftToProviders,

    /// <summary>Jellyfin has no item for the folder yet.</summary>
    NotInJellyfin,

    /// <summary>Jellyfin does not read this NFO: its name differs from the STRM file's, or a movie.nfo comes first.</summary>
    NfoNotRead,

    /// <summary>Reading or saving the item failed.</summary>
    Failed,
}
