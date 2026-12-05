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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Jellyfin.Xtream.Library.Client.Models;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// The episode numbers a provider lists for a series, and whether a series folder has a file for
/// each. A count of files cannot tell: a file of an episode the provider no longer lists would stand
/// in for one it now does (CodeRabbit on #213).
/// <para>
/// Files are matched on their season folder and the "SxxEyy" part of their name, so a retitled
/// episode still counts, and so do names that a file name removal pattern shortened.
/// </para>
/// </summary>
public static partial class EpisodeNumberSet
{
    /// <summary>
    /// Writes the episode numbers per season as text, with runs folded: <c>1:1-12,14;2:1-10</c>.
    /// </summary>
    /// <param name="info">The series info from the provider.</param>
    /// <returns>The encoded numbers, or null when the info has no episodes.</returns>
    public static string? Encode(SeriesStreamInfo info)
    {
        if (info.Episodes == null)
        {
            return null;
        }

        var builder = new StringBuilder();
        foreach (var (season, episodes) in info.Episodes.OrderBy(e => e.Key))
        {
            var numbers = episodes.Select(e => e.EpisodeNum).Distinct().Order().ToList();
            if (numbers.Count == 0)
            {
                continue;
            }

            if (builder.Length > 0)
            {
                builder.Append(';');
            }

            builder.Append(season.ToString(CultureInfo.InvariantCulture)).Append(':');
            for (int i = 0; i < numbers.Count; i++)
            {
                int start = numbers[i];
                while (i + 1 < numbers.Count && numbers[i + 1] == numbers[i] + 1)
                {
                    i++;
                }

                if (builder[^1] != ':')
                {
                    builder.Append(',');
                }

                builder.Append(start.ToString(CultureInfo.InvariantCulture));
                if (numbers[i] != start)
                {
                    builder.Append('-').Append(numbers[i].ToString(CultureInfo.InvariantCulture));
                }
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// Reads text written by <see cref="Encode"/>.
    /// </summary>
    /// <param name="encoded">The encoded numbers.</param>
    /// <returns>Season to episode numbers, or null when the text cannot be read.</returns>
    public static Dictionary<int, HashSet<int>>? Decode(string encoded)
    {
        var result = new Dictionary<int, HashSet<int>>();
        if (encoded.Length == 0)
        {
            return result;
        }

        foreach (var seasonPart in encoded.Split(';'))
        {
            var colon = seasonPart.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0 || !int.TryParse(seasonPart.AsSpan(0, colon), NumberStyles.Integer, CultureInfo.InvariantCulture, out int season))
            {
                return null;
            }

            var numbers = new HashSet<int>();
            foreach (var run in seasonPart[(colon + 1)..].Split(','))
            {
                if (run.Length == 0)
                {
                    return null;
                }

                var dash = run.IndexOf('-', 1);
                if (dash < 0)
                {
                    if (!int.TryParse(run, NumberStyles.Integer, CultureInfo.InvariantCulture, out int single))
                    {
                        return null;
                    }

                    numbers.Add(single);
                    continue;
                }

                if (!int.TryParse(run.AsSpan(0, dash), NumberStyles.Integer, CultureInfo.InvariantCulture, out int from) ||
                    !int.TryParse(run.AsSpan(dash + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int to) ||
                    to < from || (long)to - from > 100_000)
                {
                    return null;
                }

                for (long n = from; n <= to; n++)
                {
                    numbers.Add((int)n);
                }
            }

            result[season] = numbers;
        }

        return result;
    }

    /// <summary>
    /// The season folder and episode number of each file whose name carries an "SxxEyy" part. Every
    /// such part in a name counts, not only the first: a series named "S01E99 Show" puts one before
    /// the episode's own (CodeRabbit on #213).
    /// </summary>
    /// <param name="files">STRM files under a series folder.</param>
    /// <returns>Keys as built by <see cref="Key"/>.</returns>
    public static HashSet<string> Present(IEnumerable<string> files) => Collect(files, out _);

    private static HashSet<string> Collect(IEnumerable<string> files, out Dictionary<string, int> withoutNumber)
    {
        withoutNumber = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            string folder = Path.GetDirectoryName(file) ?? string.Empty;
            bool found = false;
            foreach (Match match in NumberPattern().Matches(Path.GetFileName(file)))
            {
                if (int.TryParse(match.Groups[1].ValueSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out int season)
                    && int.TryParse(match.Groups[2].ValueSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out int episode))
                {
                    present.Add(Key(folder, season, episode));
                    found = true;
                }
            }

            if (!found)
            {
                withoutNumber[folder] = withoutNumber.GetValueOrDefault(folder) + 1;
            }
        }

        return present;
    }

    /// <summary>
    /// The key of one episode in <see cref="Present"/>.
    /// </summary>
    /// <param name="seasonFolder">The season folder.</param>
    /// <param name="season">The season number.</param>
    /// <param name="episode">The episode number.</param>
    /// <returns>The key.</returns>
    public static string Key(string seasonFolder, int season, int episode)
        => string.Create(CultureInfo.InvariantCulture, $"{seasonFolder}|{season}|{episode}");

    /// <summary>
    /// Whether a series folder has a file for every recorded episode number. True when nothing is
    /// recorded, which is how a snapshot from before this was kept reads, so the caller falls back
    /// to its count.
    /// </summary>
    /// <param name="seriesFolderPath">The series folder.</param>
    /// <param name="encoded">The recorded numbers, from <see cref="Encode"/>.</param>
    /// <param name="listing">Optional cache of folder listings, so the skip checks of one sync read a
    /// series folder once.</param>
    /// <returns>False when a recorded number has no file or the folder cannot be read.</returns>
    public static bool FolderHasEvery(string seriesFolderPath, string? encoded, ConcurrentDictionary<string, string[]>? listing = null)
    {
        if (encoded == null || Decode(encoded) is not { } numbers)
        {
            return true;
        }

        HashSet<string> present;
        Dictionary<string, int> withoutNumber;
        try
        {
            var files = listing != null
                ? listing.GetOrAdd(seriesFolderPath, path => Directory.GetFiles(path, "*.strm", SearchOption.AllDirectories))
                : Directory.GetFiles(seriesFolderPath, "*.strm", SearchOption.AllDirectories);
            present = Collect(files, out withoutNumber);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        // A removal pattern can take the SxxEyy part out of some names. Each such file may be one of
        // the missing episodes of its own season folder, and saying "incomplete" for it would fetch
        // the series on every sync, so those are left to the count. A stale file still carries its
        // own number, and a file in another season folder cannot be this season's episode
        // (CodeRabbit on #213), so neither can cover for a missing one.
        foreach (var (season, episodes) in numbers)
        {
            string seasonFolder = Path.Combine(seriesFolderPath, $"Season {season}");
            int missing = episodes.Count(episode => !present.Contains(Key(seasonFolder, season, episode)));
            if (missing > withoutNumber.GetValueOrDefault(seasonFolder))
            {
                return false;
            }
        }

        return true;
    }

    [GeneratedRegex(@"S(\d{2,})E(\d{2,})(?!\d)", RegexOptions.CultureInvariant)]
    private static partial Regex NumberPattern();
}
