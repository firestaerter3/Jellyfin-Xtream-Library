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

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// Picks the catch-up entry that matches an airing the Live TV guide shows.
/// <para>
/// The guide and the provider's archive usually come from different EPG sources, so their start and
/// end times differ by a minute or two and sometimes more. Matching on equal start times would miss
/// most airings. This matches on overlap instead.
/// </para>
/// </summary>
public static class CatchupLookupMatcher
{
    /// <summary>
    /// The least share of the asked-for airing that an entry must cover. Half keeps a programme from
    /// matching a neighbour that only shares its first or last minutes.
    /// </summary>
    internal const double MinimumCover = 0.5;

    /// <summary>
    /// Finds the entry that covers the most of the asked-for time range.
    /// </summary>
    /// <param name="entries">The catch-up entries of the channel: start and stop, UTC unix seconds.</param>
    /// <param name="startUnix">Start of the airing in the guide, UTC unix seconds.</param>
    /// <param name="stopUnix">End of the airing in the guide, UTC unix seconds.</param>
    /// <returns>The best entry, or null when none covers at least half of the airing. On a tie the
    /// entry that starts closest to the asked-for start wins.</returns>
    public static (long StartUnix, long StopUnix)? Pick(
        IEnumerable<(long StartUnix, long StopUnix)> entries,
        long startUnix,
        long stopUnix)
    {
        ArgumentNullException.ThrowIfNull(entries);

        long asked = stopUnix - startUnix;
        if (asked <= 0)
        {
            return null;
        }

        (long StartUnix, long StopUnix)? best = null;
        long bestOverlap = 0;
        long bestDistance = long.MaxValue;
        foreach (var entry in entries)
        {
            long overlap = Math.Min(entry.StopUnix, stopUnix) - Math.Max(entry.StartUnix, startUnix);
            if (overlap <= 0 || overlap < asked * MinimumCover)
            {
                continue;
            }

            long distance = Math.Abs(entry.StartUnix - startUnix);
            if (overlap > bestOverlap || (overlap == bestOverlap && distance < bestDistance))
            {
                best = entry;
                bestOverlap = overlap;
                bestDistance = distance;
            }
        }

        return best;
    }
}
