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
/// What the clean-up does with one library item.
/// </summary>
public enum CatchupItemFate
{
    /// <summary>Leave it. Still valid, or nothing certain can be said about it.</summary>
    Keep = 0,

    /// <summary>Leave it, because its id has a form this version does not know.</summary>
    KeepUnknown = 1,

    /// <summary>Remove it from the library.</summary>
    Remove = 2,
}

/// <summary>
/// Decides which stored catch-up items can go.
/// <para>
/// Jellyfin drops the items a channel no longer lists only when the request that refreshes the
/// folder also covers those items. A client that asks for folders and programmes separately, or for
/// one page, leaves the rest behind. So old day folders and programmes pile up without this.
/// </para>
/// </summary>
public static class CatchupCleanup
{
    /// <summary>
    /// Decides about one item. When in doubt the item stays.
    /// </summary>
    /// <param name="itemChannelId">The Jellyfin channel the item belongs to.</param>
    /// <param name="externalId">The id the plugin gave the item.</param>
    /// <param name="ownChannelId">The library id of the catch-up channel.</param>
    /// <param name="archiveDays">Days of archive per provider index and stream id. A channel that is
    /// not in it keeps its items: it can be missing because of a fault at the provider.</param>
    /// <param name="configuredCatchupDays">The <c>CatchupDays</c> setting.</param>
    /// <param name="zone">The zone whose calendar day is meant, normally the server's.</param>
    /// <param name="nowUtc">The current instant.</param>
    /// <returns>What to do with the item.</returns>
    public static CatchupItemFate Decide(
        Guid itemChannelId,
        string? externalId,
        Guid ownChannelId,
        IReadOnlyDictionary<(int ProviderIndex, int StreamId), int> archiveDays,
        int configuredCatchupDays,
        TimeZoneInfo zone,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(archiveDays);

        if (ownChannelId == Guid.Empty || itemChannelId != ownChannelId)
        {
            return CatchupItemFate.Keep;
        }

        bool isOldDay = CatchupItemId.TryParseOldDay(externalId, out var reference);
        if (!isOldDay && !CatchupItemId.TryParse(externalId, out reference))
        {
            return CatchupItemFate.KeepUnknown;
        }

        if (!archiveDays.TryGetValue((reference.ProviderIndex, reference.StreamId), out int archive))
        {
            return CatchupItemFate.Keep;
        }

        if (isOldDay)
        {
            return CatchupItemFate.Remove;
        }

        // A day after today is not expired. It can exist when the server's zone was changed.
        int dayCount = CatchupPlanner.DayCount(configuredCatchupDays, archive);
        bool expired = reference.Kind switch
        {
            CatchupItemKind.Day => reference.Day < CatchupPlanner.LocalDay(dayCount - 1, zone, nowUtc),
            CatchupItemKind.Programme => !CatchupPlanner.IsInArchive(reference.StartUnix, archive, zone, nowUtc),
            _ => false,
        };

        return expired ? CatchupItemFate.Remove : CatchupItemFate.Keep;
    }
}
