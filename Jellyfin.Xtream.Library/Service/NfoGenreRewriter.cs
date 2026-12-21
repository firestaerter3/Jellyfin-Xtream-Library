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
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml;
using System.Xml.Linq;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// Rewrites the genre lines of movie and series NFO files the sync wrote earlier, using the
/// current genre settings. The sync writes an NFO only when it creates a movie or series, so
/// without this the genre settings would only reach new items.
/// <para>
/// Only the <c>&lt;genre&gt;</c> lines change; every other byte of the file stays as it was. A
/// file is only touched when it starts exactly the way this plugin writes it, is valid UTF-8 and
/// well-formed XML, and has each genre on a line of its own. The new content goes to a temporary
/// file in the same folder that then replaces the original, so a failure never leaves a partly
/// written NFO. Because the genre rules map their own output to itself, a second run changes
/// nothing.
/// </para>
/// </summary>
public static class NfoGenreRewriter
{
    /// <summary>How many changed files the result lists by name.</summary>
    internal const int ChangedFilesListed = 20;

    private const string XmlDeclaration = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>";

    private static readonly byte[] Utf8Bom = { 0xEF, 0xBB, 0xBF };

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly Regex GenreLine = new(@"^  <genre>[^<\r\n]*</genre>\r?\n?$", RegexOptions.CultureInvariant);

    /// <summary>
    /// Rewrites the NFOs under the given library paths.
    /// </summary>
    /// <param name="libraryPaths">Provider library paths; each holds <c>Movies</c> and <c>Series</c> folders.</param>
    /// <param name="genres">The genre settings to apply.</param>
    /// <param name="scope">Which folders to cover.</param>
    /// <param name="dryRun">When true, count what would change but write nothing.</param>
    /// <param name="limit">Stop after this many changed files; 0 or less means no limit.</param>
    /// <param name="syncStarted">Checked before each file; when it returns true the run stops.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The counts.</returns>
    public static GenreRewriteResult Rewrite(
        IEnumerable<string> libraryPaths,
        GenreNormalizer genres,
        GenreRewriteScope scope,
        bool dryRun,
        int limit,
        Func<bool> syncStarted,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(libraryPaths);
        ArgumentNullException.ThrowIfNull(genres);
        ArgumentNullException.ThrowIfNull(syncStarted);

        var result = new GenreRewriteResult { DryRun = dryRun };
        var roots = libraryPaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        foreach (var root in roots)
        {
            var candidates = Enumerable.Empty<(string Path, string Root, string Element)>();
            if (scope != GenreRewriteScope.Series)
            {
                candidates = candidates.Concat(MovieNfos(Path.Combine(root, "Movies")).Select(p => (p, root, "movie")));
            }

            if (scope != GenreRewriteScope.Movies)
            {
                candidates = candidates.Concat(ShowNfos(Path.Combine(root, "Series")).Select(p => (p, root, "tvshow")));
            }

            foreach (var (path, libraryRoot, element) in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (syncStarted())
                {
                    result.StoppedForSync = true;
                    return result;
                }

                if (limit > 0 && result.Changed >= limit)
                {
                    result.StoppedAtLimit = true;
                    return result;
                }

                result.Scanned++;
                var outcome = RewriteFile(path, element, genres, dryRun);
                result.Count(outcome);
                if (outcome == GenreRewriteOutcome.Changed && result.ChangedFiles.Count < ChangedFilesListed)
                {
                    result.ChangedFiles.Add(Path.GetRelativePath(libraryRoot, path));
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Rewrites the genre lines of one NFO file.
    /// </summary>
    /// <param name="path">The NFO file.</param>
    /// <param name="rootElement">The root element this plugin writes for it: <c>movie</c> or <c>tvshow</c>.</param>
    /// <param name="genres">The genre settings to apply.</param>
    /// <param name="dryRun">When true, decide but write nothing.</param>
    /// <returns>What happened to the file.</returns>
    internal static GenreRewriteOutcome RewriteFile(string path, string rootElement, GenreNormalizer genres, bool dryRun)
    {
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return GenreRewriteOutcome.SkippedIoError;
        }

        bool hasBom = bytes.AsSpan().StartsWith(Utf8Bom);
        string text;
        try
        {
            text = StrictUtf8.GetString(bytes, hasBom ? Utf8Bom.Length : 0, bytes.Length - (hasBom ? Utf8Bom.Length : 0));
        }
        catch (DecoderFallbackException)
        {
            return GenreRewriteOutcome.SkippedUnreadable;
        }

        if (!StartsLikeOurs(text, rootElement))
        {
            return GenreRewriteOutcome.SkippedNotOurs;
        }

        XDocument doc;
        try
        {
            doc = XDocument.Parse(text);
        }
        catch (XmlException)
        {
            return GenreRewriteOutcome.SkippedUnreadable;
        }

        var lines = SplitKeepingLineEnds(text);
        var genreLineIndexes = Enumerable.Range(0, lines.Count).Where(i => GenreLine.IsMatch(lines[i])).ToList();
        var oldGenres = doc.Root!.Elements("genre").Select(e => e.Value).ToList();
        if (genreLineIndexes.Count != oldGenres.Count
            || doc.Descendants("genre").Count() != oldGenres.Count
            || oldGenres.Any(g => g.Contains(',', StringComparison.Ordinal)))
        {
            return GenreRewriteOutcome.SkippedUnexpectedLayout;
        }

        var newGenres = genres.GenresFor(string.Join(",", oldGenres), ReadTmdbId(doc));
        if (newGenres.SequenceEqual(oldGenres, StringComparer.Ordinal))
        {
            return GenreRewriteOutcome.Unchanged;
        }

        if (dryRun)
        {
            return GenreRewriteOutcome.Changed;
        }

        string lineEnd = LineEnd(lines[genreLineIndexes[0]]);
        var sb = new StringBuilder(text.Length);
        for (int i = 0; i < lines.Count; i++)
        {
            if (i == genreLineIndexes[0])
            {
                foreach (var genre in newGenres)
                {
                    sb.Append("  <genre>").Append(NfoWriter.EscapeXml(genre)).Append("</genre>").Append(lineEnd);
                }
            }

            if (!genreLineIndexes.Contains(i))
            {
                sb.Append(lines[i]);
            }
        }

        byte[] body = StrictUtf8.GetBytes(sb.ToString());
        string tempPath = Path.Combine(Path.GetDirectoryName(path)!, "." + Path.GetFileName(path) + ".genres.tmp");
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                if (hasBom)
                {
                    stream.Write(Utf8Bom);
                }

                stream.Write(body);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, path, overwrite: true);
            return GenreRewriteOutcome.Changed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(tempPath);
            return GenreRewriteOutcome.SkippedIoError;
        }
    }

    /// <summary>
    /// Movie NFOs the sync writes: <c>&lt;folder name&gt;.nfo</c> in a folder that holds a STRM file.
    /// </summary>
    private static IEnumerable<string> MovieNfos(string moviesRoot)
    {
        if (!Directory.Exists(moviesRoot))
        {
            return Enumerable.Empty<string>();
        }

        return Directory.EnumerateDirectories(moviesRoot, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .Select(dir => Path.Combine(dir, Path.GetFileName(dir) + ".nfo"))
            .Where(nfo => File.Exists(nfo) && Directory.EnumerateFiles(Path.GetDirectoryName(nfo)!, "*.strm").Any());
    }

    /// <summary>
    /// Series NFOs the sync writes: <c>tvshow.nfo</c> in a series folder.
    /// </summary>
    private static IEnumerable<string> ShowNfos(string seriesRoot)
    {
        if (!Directory.Exists(seriesRoot))
        {
            return Enumerable.Empty<string>();
        }

        return Directory.EnumerateFiles(seriesRoot, "tvshow.nfo", SearchOption.AllDirectories)
            .Where(f => string.Equals(Path.GetFileName(f), "tvshow.nfo", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal);
    }

    private static bool StartsLikeOurs(string text, string rootElement)
    {
        string expected = "<" + rootElement + ">";
        return text.StartsWith(XmlDeclaration + "\n" + expected, StringComparison.Ordinal)
            || text.StartsWith(XmlDeclaration + "\r\n" + expected, StringComparison.Ordinal);
    }

    /// <summary>
    /// The TMDb id in the NFO itself, which is what Jellyfin will look the item up with.
    /// </summary>
    private static int? ReadTmdbId(XDocument doc)
    {
        foreach (var uniqueId in doc.Root!.Elements("uniqueid"))
        {
            if (string.Equals((string?)uniqueId.Attribute("type"), "tmdb", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(uniqueId.Value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int id))
            {
                return id;
            }
        }

        return null;
    }

    private static List<string> SplitKeepingLineEnds(string text)
    {
        var lines = new List<string>();
        int start = 0;
        while (start < text.Length)
        {
            int newline = text.IndexOf('\n', start);
            int end = newline < 0 ? text.Length : newline + 1;
            lines.Add(text[start..end]);
            start = end;
        }

        return lines;
    }

    private static string LineEnd(string line)
        => line.EndsWith("\r\n", StringComparison.Ordinal) ? "\r\n" : line.EndsWith('\n') ? "\n" : Environment.NewLine;

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Nothing more to do: the original file was not replaced.
        }
    }
}
