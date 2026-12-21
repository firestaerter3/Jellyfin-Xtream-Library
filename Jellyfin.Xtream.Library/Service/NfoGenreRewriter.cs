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
/// file is only touched when it is shaped exactly the way this plugin writes it: its own XML
/// declaration and root element, only the elements the plugin writes, no comments, CDATA or
/// processing instructions, and each genre on a line of its own. The new content goes to a new
/// temporary file in the same folder that then replaces the original, and only if the original
/// has not changed since it was read, so a failure never leaves a partly written NFO.
/// </para>
/// <para>
/// A file is only written when the new genres map to themselves under the same settings, so a
/// second run with the same settings changes nothing.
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

    // Every element NfoWriter has ever written under these roots (checked against its history).
    // and in the order it writes them in. A file with anything else, or in another order, was
    // not written by it, or was edited by hand, and is left alone.
    private static readonly string[] MovieElements =
    {
        "title", "year", "plot", "rating", "premiered", "genre", "country", "director", "actor",
        "thumb", "fanart", "trailer", "uniqueid", "dateadded", "fileinfo",
    };

    private static readonly string[] ShowElements =
    {
        "title", "plot", "rating", "genre", "director", "actor", "thumb", "fanart", "uniqueid",
    };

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
            var candidates = Enumerable.Empty<(string Path, string Element)>();
            if (scope != GenreRewriteScope.Series)
            {
                candidates = candidates.Concat(MovieNfos(Path.Combine(root, "Movies"), result).Select(p => (p, "movie")));
            }

            if (scope != GenreRewriteScope.Movies)
            {
                candidates = candidates.Concat(ShowNfos(Path.Combine(root, "Series"), result).Select(p => (p, "tvshow")));
            }

            foreach (var (path, element) in candidates)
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
                    result.ChangedFiles.Add(Path.GetRelativePath(root, path));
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
            if (new FileInfo(path).LinkTarget is not null)
            {
                return GenreRewriteOutcome.SkippedLink;
            }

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

        if (!ShapedLikeOurs(doc, rootElement))
        {
            return GenreRewriteOutcome.SkippedNotOurs;
        }

        var lines = SplitKeepingLineEnds(text);
        var genreLineIndexes = Enumerable.Range(0, lines.Count).Where(i => GenreLine.IsMatch(lines[i])).ToList();
        var oldGenres = doc.Root!.Elements("genre").Select(e => e.Value).ToList();
        if (!GenreLinesMatchElements(lines, genreLineIndexes, oldGenres)
            || doc.Descendants("genre").Count() != oldGenres.Count
            || oldGenres.Any(g => g.Contains(',', StringComparison.Ordinal)))
        {
            return GenreRewriteOutcome.SkippedUnexpectedLayout;
        }

        int? tmdbId = ReadTmdbId(doc);
        var newGenres = genres.GenresFor(string.Join(",", oldGenres), tmdbId);
        if (newGenres.SequenceEqual(oldGenres, StringComparer.Ordinal))
        {
            return GenreRewriteOutcome.Unchanged;
        }

        // Writing something the same settings would change again would make the next run
        // change the file again; leave such a file alone and say so.
        if (!genres.GenresFor(string.Join(",", newGenres), tmdbId).SequenceEqual(newGenres, StringComparer.Ordinal))
        {
            return GenreRewriteOutcome.SkippedUnstableRules;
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

        return Replace(path, bytes, hasBom, StrictUtf8.GetBytes(sb.ToString()));
    }

    /// <summary>
    /// Writes the new content to a new temporary file next to the original and moves it over the
    /// original, but only when the original still holds what was read.
    /// </summary>
    /// <param name="path">The NFO file.</param>
    /// <param name="original">The bytes read from it earlier.</param>
    /// <param name="hasBom">Whether to start the new file with a UTF-8 byte order mark.</param>
    /// <param name="body">The new content, without byte order mark.</param>
    /// <returns>Changed, or why the file was left alone.</returns>
    internal static GenreRewriteOutcome Replace(string path, byte[] original, bool hasBom, byte[] body)
    {
        // A fresh random name of fixed length (a long NFO name plus a suffix could pass the file
        // system's name limit), created with CreateNew: it never opens an existing file or a link
        // someone left at a predictable name.
        string tempPath = Path.Combine(
            Path.GetDirectoryName(path)!,
            "." + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture) + ".genres.tmp");
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (hasBom)
                {
                    stream.Write(Utf8Bom);
                }

                stream.Write(body);
                stream.Flush(flushToDisk: true);
            }

            if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(original))
            {
                TryDelete(tempPath);
                return GenreRewriteOutcome.SkippedChangedMeanwhile;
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
    private static IEnumerable<string> MovieNfos(string moviesRoot, GenreRewriteResult result)
    {
        foreach (var dir in Folders(moviesRoot, result))
        {
            var files = FileNames(dir, result);
            string name = Path.GetFileName(dir) + ".nfo";
            if (files.Contains(name) && files.Any(f => f.EndsWith(".strm", StringComparison.OrdinalIgnoreCase)))
            {
                yield return Path.Combine(dir, name);
            }
        }
    }

    /// <summary>
    /// Series NFOs the sync writes: <c>tvshow.nfo</c> in a folder with STRM files below it.
    /// </summary>
    private static IEnumerable<string> ShowNfos(string seriesRoot, GenreRewriteResult result)
    {
        foreach (var dir in Folders(seriesRoot, result))
        {
            if (FileNames(dir, result).Contains("tvshow.nfo") && HasStrmBelow(dir, result))
            {
                yield return Path.Combine(dir, "tvshow.nfo");
            }
        }
    }

    /// <summary>
    /// The names of the files directly in a folder. A folder that cannot be listed is counted,
    /// so a file in it is not missed without a trace.
    /// </summary>
    private static HashSet<string> FileNames(string dir, GenreRewriteResult result)
    {
        try
        {
            return Directory.GetFiles(dir).Select(f => Path.GetFileName(f)).ToHashSet(StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            result.NoteFolder("Unreadable");
            return new HashSet<string>(StringComparer.Ordinal);
        }
    }

    /// <summary>
    /// Every folder under a root, in a fixed order, without following symbolic links. Folders that
    /// cannot be read are counted and passed over, so one bad folder does not end the run.
    /// </summary>
    private static IEnumerable<string> Folders(string root, GenreRewriteResult result)
    {
        if (!Directory.Exists(root))
        {
            result.NoteFolder("Missing");
            yield break;
        }

        if (IsLink(root))
        {
            result.NoteFolder("Link");
            yield break;
        }

        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            string dir = pending.Pop();
            string[] children;
            try
            {
                children = Directory.GetDirectories(dir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                result.NoteFolder("Unreadable");
                continue;
            }

            Array.Sort(children, StringComparer.Ordinal);
            for (int i = children.Length - 1; i >= 0; i--)
            {
                if (IsLink(children[i]))
                {
                    result.NoteFolder("Link");
                    continue;
                }

                pending.Push(children[i]);
            }

            yield return dir;
        }
    }

    private static bool IsLink(string dir)
    {
        try
        {
            return new DirectoryInfo(dir).LinkTarget is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static bool HasStrmBelow(string dir, GenreRewriteResult result)
    {
        // Not through linked folders, the same as the walk itself.
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false,
        };
        try
        {
            return Directory.EnumerateFiles(dir, "*.strm", options).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            result.NoteFolder("Unreadable");
            return false;
        }
    }

    private static bool StartsLikeOurs(string text, string rootElement)
    {
        string expected = "<" + rootElement + ">";
        return text.StartsWith(XmlDeclaration + "\n" + expected, StringComparison.Ordinal)
            || text.StartsWith(XmlDeclaration + "\r\n" + expected, StringComparison.Ordinal);
    }

    /// <summary>
    /// Whether the document holds only what NfoWriter writes: the root without attributes, its
    /// own element names directly below, starting with the title and in the order it writes them,
    /// and no comments, CDATA, processing instructions or document type anywhere. This cannot
    /// tell the plugin's own file from a hand edit that kept that exact shape.
    /// </summary>
    private static bool ShapedLikeOurs(XDocument doc, string rootElement)
    {
        var root = doc.Root!;
        if (!string.Equals(root.Name.LocalName, rootElement, StringComparison.Ordinal)
            || root.Name.Namespace != XNamespace.None
            || root.HasAttributes)
        {
            return false;
        }

        if (doc.DescendantNodes().Any(n => n is XComment or XCData or XProcessingInstruction or XDocumentType))
        {
            return false;
        }

        var order = rootElement == "movie" ? MovieElements : ShowElements;
        var children = root.Elements().ToList();
        if (children.Count == 0 || children[0].Name != XName.Get("title"))
        {
            return false;
        }

        int last = -1;
        foreach (var child in children)
        {
            int index = child.Name.Namespace == XNamespace.None ? Array.IndexOf(order, child.Name.LocalName) : -1;
            if (index < last || index < 0)
            {
                return false;
            }

            last = index;
        }

        return true;
    }

    /// <summary>
    /// Whether the genre-shaped lines are exactly the genre elements, in order: same count, and
    /// each line holds the same text as its element.
    /// </summary>
    private static bool GenreLinesMatchElements(List<string> lines, List<int> genreLineIndexes, List<string> oldGenres)
    {
        if (genreLineIndexes.Count != oldGenres.Count)
        {
            return false;
        }

        for (int i = 0; i < oldGenres.Count; i++)
        {
            string value;
            try
            {
                value = XElement.Parse(lines[genreLineIndexes[i]].Trim()).Value;
            }
            catch (XmlException)
            {
                return false;
            }

            if (!string.Equals(value, oldGenres[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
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
