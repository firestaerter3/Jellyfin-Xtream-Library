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

using System.Collections.Generic;
using FluentAssertions;
using Jellyfin.Xtream.Library.Service;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

public class CatchupLookupMatcherTests
{
    private const long Min = 60;

    // The guide says 20:30 to 21:00; the archive's entries are given relative to 20:30 = 0.
    private static (long, long) E(long fromMin, long toMin) => (fromMin * Min, toMin * Min);

    private static (long, long)? Pick(long askFromMin, long askToMin, params (long, long)[] entries)
        => CatchupLookupMatcher.Pick(entries, askFromMin * Min, askToMin * Min);

    [Fact]
    public void ExactMatch_IsPicked()
        => Pick(0, 30, E(-30, 0), E(0, 30), E(30, 60)).Should().Be(E(0, 30));

    [Fact]
    public void ArchiveTwoMinutesLate_StillMatches()
        => Pick(0, 30, E(-28, 2), E(2, 32)).Should().Be(E(2, 32));

    [Fact]
    public void NeighbourSharingOnlyTheEdges_IsNotAMatch()
        => Pick(0, 30, E(-30, 5), E(25, 60)).Should().BeNull();

    [Fact]
    public void LargestOverlap_Wins()
        => Pick(0, 30, E(-10, 12), E(12, 45)).Should().Be(E(12, 45));

    [Fact]
    public void Tie_PicksTheEntryStartingClosest()
        => Pick(0, 30, E(-10, 15), E(15, 40)).Should().Be(E(-10, 15));

    [Fact]
    public void NothingOverlapping_IsNull()
        => Pick(0, 30, E(60, 90)).Should().BeNull();

    [Fact]
    public void EmptyOrBackwardsRange_IsNull()
    {
        CatchupLookupMatcher.Pick(new List<(long, long)>(), 0, 1800).Should().BeNull();
        Pick(30, 0, E(0, 30)).Should().BeNull();
        Pick(0, 0, E(0, 30)).Should().BeNull();
    }

    [Fact]
    public void AnEntryInsideALongerAiring_NeedsHalfOfIt()
    {
        // A 10 minute block inside a 30 minute airing covers a third: not enough.
        Pick(0, 30, E(5, 15)).Should().BeNull();
        Pick(0, 30, E(5, 20)).Should().Be(E(5, 20));
    }
}
