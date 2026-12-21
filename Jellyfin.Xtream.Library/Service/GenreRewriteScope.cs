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
/// Which library folders a genre rewrite covers.
/// </summary>
public enum GenreRewriteScope
{
    /// <summary>Movie NFOs and <c>tvshow.nfo</c> files.</summary>
    All,

    /// <summary>Movie NFOs only.</summary>
    Movies,

    /// <summary><c>tvshow.nfo</c> files only.</summary>
    Series,
}
