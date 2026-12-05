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
using System.IO;
using FluentAssertions;
using Jellyfin.Xtream.Library.Client.Models;
using Jellyfin.Xtream.Library.Service;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

public class EpisodeNumberSetTests
{
    private static SeriesStreamInfo Info(params (int Season, int[] Numbers)[] seasons)
    {
        var episodes = new Dictionary<int, ICollection<Episode>>();
        foreach (var (season, numbers) in seasons)
        {
            var list = new List<Episode>();
            foreach (var n in numbers)
            {
                list.Add(new Episode { EpisodeNum = n, Season = season });
            }

            episodes[season] = list;
        }

        return new SeriesStreamInfo { Episodes = episodes };
    }

    [Fact]
    public void Encode_FoldsRunsAndDropsDuplicates()
        => EpisodeNumberSet.Encode(Info((2, [1, 2, 3]), (1, [5, 1, 2, 2, 3, 9]))).Should().Be("1:1-3,5,9;2:1-3");

    [Fact]
    public void Decode_ReadsWhatEncodeWrites()
    {
        var numbers = EpisodeNumberSet.Decode("1:1-3,5;0:0")!;
        numbers[1].Should().BeEquivalentTo([1, 2, 3, 5]);
        numbers[0].Should().BeEquivalentTo([0]);
    }

    [Theory]
    [InlineData("x")]
    [InlineData("1:a")]
    [InlineData("1:5-2")]
    [InlineData("1:")]
    [InlineData("1:1,,2")]
    public void Decode_RejectsMalformedText(string text) => EpisodeNumberSet.Decode(text).Should().BeNull();

    [Fact]
    public void Decode_ARangeEndingAtTheLargestNumberEnds()
        => EpisodeNumberSet.Decode("1:2147483646-2147483647")![1].Should().HaveCount(2);

    [Fact]
    public void FolderHasEvery_MatchesOnSeasonFolderAndNumber()
    {
        var root = Path.Combine(Path.GetTempPath(), "episode-numbers-" + System.Guid.NewGuid().ToString("N"));
        var season = Path.Combine(root, "Season 1");
        Directory.CreateDirectory(season);
        try
        {
            File.WriteAllText(Path.Combine(season, "Show - S01E01 - Old Title.strm"), "x");
            File.WriteAllText(Path.Combine(season, "ShowS01E02.strm"), "x");

            EpisodeNumberSet.FolderHasEvery(root, "1:1-2").Should().BeTrue();
            EpisodeNumberSet.FolderHasEvery(root, "1:1-3").Should().BeFalse();
            EpisodeNumberSet.FolderHasEvery(root, "2:1").Should().BeFalse();
            EpisodeNumberSet.FolderHasEvery(root, null).Should().BeTrue();

            // A series name with its own SxxEyy part does not hide the episode's.
            File.WriteAllText(Path.Combine(season, "S01E99 Show - S01E03.strm"), "x");
            EpisodeNumberSet.FolderHasEvery(root, "1:1-3").Should().BeTrue();

            // A name a removal pattern stripped of its number may be the missing episode.
            File.WriteAllText(Path.Combine(season, "Show.strm"), "x");
            EpisodeNumberSet.FolderHasEvery(root, "1:1-4").Should().BeTrue();
            EpisodeNumberSet.FolderHasEvery(root, "1:1-5").Should().BeFalse();

            // It cannot stand in for an episode of another season.
            EpisodeNumberSet.FolderHasEvery(root, "1:1-3;2:1").Should().BeFalse();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
