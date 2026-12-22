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
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// Rewrites the genre lines of movie and series NFO files the sync wrote earlier, using the
/// current genre settings. The sync writes a series NFO only when it creates the series, and a
/// movie NFO only when it adds a STRM file to the movie, so without this the genre settings would
/// not reach items the sync has nothing to add to.
/// <para>
/// The item in Jellyfin gets the same genres in the same step (<see cref="GenreItemUpdate"/>), and
/// the file keeps its date, so no scan reads it again. The item is saved first, with the new file
/// ready next to the old one. When the run ends between the two, the item is right and the file
/// still has its old genres, so the next run finds the item right and finishes the file. The other
/// way around, the next run could not tell an item it missed from one edited by hand.
/// </para>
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
/// second run with the same settings changes nothing. A file from which Jellyfin already reads
/// the wanted genres is left alone, also when they are in another order or several of them share
/// one element (<c>Comedy / Drama</c>).
/// </para>
/// </summary>
public static class NfoGenreRewriter
{
    /// <summary>How many files each list in the result names.</summary>
    internal const int ChangedFilesListed = 20;

    private const string XmlDeclaration = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>";

    private static readonly byte[] Utf8Bom = { 0xEF, 0xBB, 0xBF };

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly Regex GenreLine = new(@"^  <genre>[^<\r\n]*</genre>\r?\n?$", RegexOptions.CultureInvariant);

    // What NfoWriter has ever written under these roots (checked against every version of it in
    // git), in the order it writes it: each element's name, whether it may repeat, the attribute
    // lists it may carry, and its child elements (null: text only). A file with anything else,
    // in another order, or repeated where the writer writes one, was not written by it or was
    // edited by hand, and is left alone.
    private static readonly Shape[] MovieShape =
    {
        Text("title"), Text("year"), Text("plot"), Text("rating"), Text("premiered"),
        new("genre", Repeats: true), Text("country"), Text("director"), Actor(), Thumb(), Fanart(),
        Text("trailer"),
        new("uniqueid", Attributes: new[] { new[] { ("type", "tmdb"), ("default", "true") } }),
        Text("dateadded"),
        new("fileinfo", Children: new[]
        {
            new Shape("streamdetails", Required: true, Children: new[]
            {
                new Shape("video", Children: new[] { Text("codec"), Text("width"), Text("height"), Text("aspect"), Text("durationinseconds") }),
                new Shape("audio", Children: new[] { Text("codec"), Text("channels") }),
            }),
        }),
    };

    // The writer puts the tvdb id first, with default="true", and the tmdb id after it, with
    // default="true" only when there is no tvdb id; ShowIdsLikeOurs checks that order.
    private static readonly Shape[] ShowShape =
    {
        Text("title"), Text("plot"), Text("rating"), new("genre", Repeats: true), Text("director"),
        Actor(), Thumb(), Fanart(),
        new("uniqueid", Repeats: true, Attributes: new[]
        {
            new[] { ("type", "tvdb"), ("default", "true") },
            new[] { ("type", "tmdb"), ("default", "true") },
            new[] { ("type", "tmdb") },
        }),
    };

    private static readonly (string Name, string Value)[][] NoAttributes = { Array.Empty<(string Name, string Value)>() };

    /// <summary>
    /// Rewrites the NFOs under the given library paths and updates their items in Jellyfin.
    /// </summary>
    /// <param name="libraryPaths">Provider library paths; each holds <c>Movies</c> and <c>Series</c> folders.</param>
    /// <param name="genres">The genre settings to apply.</param>
    /// <param name="scope">Which folders to cover.</param>
    /// <param name="dryRun">When true, count what would change but write nothing.</param>
    /// <param name="limit">Stop after this many files of which the NFO or an item changed; 0 or less means no limit.</param>
    /// <param name="syncStarted">Checked before each file; when it returns true the run stops.</param>
    /// <param name="libraryManager">Jellyfin's library manager. The run also stops when it starts a library scan.</param>
    /// <param name="logger">Logger for items that fail.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The counts.</returns>
    public static GenreRewriteResult Rewrite(
        IEnumerable<string> libraryPaths,
        GenreNormalizer genres,
        GenreRewriteScope scope,
        bool dryRun,
        int limit,
        Func<bool> syncStarted,
        ILibraryManager libraryManager,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(libraryPaths);
        ArgumentNullException.ThrowIfNull(genres);
        ArgumentNullException.ThrowIfNull(syncStarted);
        ArgumentNullException.ThrowIfNull(libraryManager);

        var result = new GenreRewriteResult { DryRun = dryRun };
        int changed = 0;
        var roots = libraryPaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        foreach (var root in roots)
        {
            var candidates = Enumerable.Empty<(string Path, string Element, bool Ambiguous)>();
            if (scope != GenreRewriteScope.Series)
            {
                candidates = candidates.Concat(MovieNfos(Path.Combine(root, "Movies"), result, cancellationToken).Select(c => (c.Path, "movie", c.Ambiguous)));
            }

            if (scope != GenreRewriteScope.Movies)
            {
                candidates = candidates.Concat(ShowNfos(Path.Combine(root, "Series"), result, cancellationToken).Select(c => (c.Path, "tvshow", c.Ambiguous)));
            }

            foreach (var (path, element, ambiguous) in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (syncStarted())
                {
                    result.StoppedForSync = true;
                    return result;
                }

                if (libraryManager.IsScanRunning)
                {
                    result.StoppedForScan = true;
                    return result;
                }

                if (limit > 0 && changed >= limit)
                {
                    result.StoppedAtLimit = true;
                    return result;
                }

                result.Scanned++;
                string file = Path.GetRelativePath(root, path);
                var item = new GenreItemUpdate(libraryManager, logger, path, element, dryRun);
                var outcome = ambiguous ? GenreRewriteOutcome.SkippedAmbiguousName : RewriteFile(path, element, genres, dryRun, item, cancellationToken);
                result.Count(outcome);
                result.CountItem(item, file);
                if (outcome == GenreRewriteOutcome.Changed)
                {
                    GenreRewriteResult.AddFile(result.ChangedFiles, file);
                }

                // A saved item counts also when its file could not be replaced after it, so a
                // trial with a limit never saves more items than that.
                if (outcome == GenreRewriteOutcome.Changed || item.ItemChanged || item.VersionsChanged > 0)
                {
                    changed++;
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
    /// <param name="item">Updates the item in Jellyfin; null leaves items alone.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>What happened to the file.</returns>
    internal static GenreRewriteOutcome RewriteFile(string path, string rootElement, GenreNormalizer genres, bool dryRun, GenreItemUpdate? item = null, CancellationToken cancellationToken = default)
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
        var oldRead = AsJellyfinReads(oldGenres).ToList();
        var newRead = AsJellyfinReads(newGenres).ToList();
        if (newRead.ToHashSet(StringComparer.Ordinal).SetEquals(oldRead))
        {
            // Nothing to save, but report the item, for one that has other genres.
            if (oldRead.Count > 0)
            {
                item?.Compare(oldRead);
            }

            return GenreRewriteOutcome.Unchanged;
        }

        // Writing something the same settings would change again would make the next run
        // change the file again; leave such a file alone and say so.
        if (!genres.GenresFor(string.Join(",", newGenres), tmdbId).SequenceEqual(newGenres, StringComparer.Ordinal))
        {
            return GenreRewriteOutcome.SkippedUnstableRules;
        }

        bool leftToProviders = newRead.Count == 0 && genres.OmitWhenTmdbIdKnown && tmdbId.HasValue && StrmSyncService.IsUsableMetadataId(tmdbId.Value);
        Func<GenreItemOutcome>? updateItem = item is null ? null : () => item.Apply(oldRead, newRead, leftToProviders);
        if (dryRun)
        {
            return FileOutcome(updateItem?.Invoke()) ?? GenreRewriteOutcome.Changed;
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

        return Replace(path, bytes, hasBom, StrictUtf8.GetBytes(sb.ToString()), updateItem, cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Writes the new content to a new temporary file next to the original and moves it over the
    /// original, but only when the original still holds what was read. The new file gets the date
    /// of the original before the move, so no scan ever sees a new date. The item in Jellyfin is
    /// updated just before the move.
    /// </summary>
    /// <param name="path">The NFO file.</param>
    /// <param name="original">The bytes read from it earlier.</param>
    /// <param name="hasBom">Whether to start the new file with a UTF-8 byte order mark.</param>
    /// <param name="body">The new content, without byte order mark.</param>
    /// <param name="updateItem">Updates the item in Jellyfin; null when there is none to update.</param>
    /// <param name="beforeMove">For tests: called between the comparison and the item update.</param>
    /// <param name="cancellationToken">Cancels the wait for the file's lock, and the move until it is made.</param>
    /// <returns>Changed, or why the file was left alone.</returns>
    internal static GenreRewriteOutcome Replace(string path, byte[] original, bool hasBom, byte[] body, Func<GenreItemOutcome>? updateItem = null, Action? beforeMove = null, CancellationToken cancellationToken = default)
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

            // The lock is the one the plugin's own writes and deletes of this file take, so the
            // sync's version is either seen by the comparison or written after the move, never
            // lost. Writers outside the plugin (Jellyfin's own NFO saver, another program, a
            // person) do not take it: a change they make between the comparison and the move is
            // still overwritten, because .NET has no rename that only replaces a file holding
            // given bytes. Comparing again after the item is saved keeps that gap as short as it
            // was without items.
            var outcome = GenreRewriteOutcome.SkippedChangedMeanwhile;
            NfoFileLock.Run(
                path,
                () =>
                {
                    if (!HoldsStill(path, original))
                    {
                        return;
                    }

                    CopyDateAndMode(path, tempPath);
                    beforeMove?.Invoke();
                    cancellationToken.ThrowIfCancellationRequested();
                    if (updateItem is not null)
                    {
                        if (FileOutcome(updateItem()) is { } leaveFile)
                        {
                            outcome = leaveFile;
                            return;
                        }

                        if (!HoldsStill(path, original))
                        {
                            return;
                        }

                        // Again, because they can have changed during the save.
                        CopyDateAndMode(path, tempPath);
                    }

                    File.Move(tempPath, path, overwrite: true);
                    outcome = GenreRewriteOutcome.Changed;
                },
                cancellationToken);

            if (outcome != GenreRewriteOutcome.Changed)
            {
                TryDelete(tempPath);
            }

            return outcome;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(tempPath);
            return GenreRewriteOutcome.SkippedIoError;
        }
        catch (OperationCanceledException)
        {
            TryDelete(tempPath);
            throw;
        }
    }

    private static void CopyDateAndMode(string from, string to)
    {
        File.SetLastWriteTimeUtc(to, File.GetLastWriteTimeUtc(from));
        CopyUnixFileMode(from, to);
    }

    private static bool HoldsStill(string path, byte[] original)
        => File.ReadAllBytes(path).AsSpan().SequenceEqual(original);

    /// <summary>
    /// Why the file is left alone because of its item, or null when it is rewritten.
    /// </summary>
    private static GenreRewriteOutcome? FileOutcome(GenreItemOutcome? item) => item switch
    {
        GenreItemOutcome.Locked => GenreRewriteOutcome.SkippedLockedItem,
        GenreItemOutcome.WebImage => GenreRewriteOutcome.SkippedWebImage,
        GenreItemOutcome.Failed => GenreRewriteOutcome.SkippedItemFailed,
        _ => null,
    };

    /// <summary>
    /// Gives the new file the permissions of the one it replaces: the move puts the new file in
    /// its place, so it would otherwise get the default ones. Only set when they differ, because a
    /// network share with fixed permissions can refuse the call. The owner cannot be kept without
    /// extra rights. Nothing to do on Windows.
    /// </summary>
    private static void CopyUnixFileMode(string from, string to)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var mode = File.GetUnixFileMode(from);
        if (File.GetUnixFileMode(to) != mode)
        {
            File.SetUnixFileMode(to, mode);
        }
    }

    /// <summary>
    /// Movie NFOs the sync writes: <c>&lt;folder name&gt;.nfo</c> in a folder that holds a STRM file.
    /// </summary>
    private static IEnumerable<(string Path, bool Ambiguous)> MovieNfos(string moviesRoot, GenreRewriteResult result, CancellationToken cancellationToken)
    {
        foreach (var dir in Folders(moviesRoot, result, cancellationToken))
        {
            var files = FileNames(dir, result, cancellationToken);
            var nfo = FindNfo(dir, Path.GetFileName(dir) + ".nfo", files);
            if (nfo is not null && files.Any(f => f.EndsWith(".strm", StringComparison.OrdinalIgnoreCase)))
            {
                yield return nfo.Value;
            }
        }
    }

    /// <summary>
    /// Series NFOs the sync writes: <c>tvshow.nfo</c> in a folder with STRM files below it.
    /// </summary>
    private static IEnumerable<(string Path, bool Ambiguous)> ShowNfos(string seriesRoot, GenreRewriteResult result, CancellationToken cancellationToken)
    {
        foreach (var dir in Folders(seriesRoot, result, cancellationToken))
        {
            var nfo = FindNfo(dir, "tvshow.nfo", FileNames(dir, result, cancellationToken));
            if (nfo is not null && HasStrmBelow(dir, result, cancellationToken))
            {
                yield return nfo.Value;
            }
        }
    }

    /// <summary>
    /// The NFO the sync wrote under this name, compared without regard to case: on a volume that
    /// ignores case, a folder renamed in case only keeps its NFO under the old spelling, and
    /// Jellyfin still reads it. Exactly one match is used under its name on disk; more than one
    /// (possible where case counts) is ambiguous, and the file is skipped and counted.
    /// </summary>
    private static (string Path, bool Ambiguous)? FindNfo(string dir, string name, List<string> files)
    {
        var matches = files.Where(f => string.Equals(f, name, StringComparison.OrdinalIgnoreCase)).ToList();
        return matches.Count switch
        {
            0 => null,
            1 => (Path.Combine(dir, matches[0]), false),
            _ => (Path.Combine(dir, name), true),
        };
    }

    /// <summary>
    /// The names of the files directly in a folder. A folder that cannot be listed is counted,
    /// so a file in it is not missed without a trace.
    /// </summary>
    private static List<string> FileNames(string dir, GenreRewriteResult result, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return Directory.GetFiles(dir).Select(f => Path.GetFileName(f)).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            result.NoteFolder("Unreadable");
            return new List<string>();
        }
    }

    /// <summary>
    /// Every folder under a root, in a fixed order, without following symbolic links. Folders that
    /// cannot be read are counted and passed over, so one bad folder does not end the run.
    /// </summary>
    private static IEnumerable<string> Folders(string root, GenreRewriteResult result, CancellationToken cancellationToken)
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
            cancellationToken.ThrowIfCancellationRequested();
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
                cancellationToken.ThrowIfCancellationRequested();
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

    internal static bool HasStrmBelow(string dir, GenreRewriteResult result, CancellationToken cancellationToken)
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
            // Every entry, not a "*.strm" pattern: that would walk a whole tree without a match
            // before giving a chance to stop.
            foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos("*", options))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entry is FileInfo && entry.Name.EndsWith(".strm", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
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
    /// own elements in the order it writes them, starting with the title, each with only the
    /// attributes and child elements the writer gives it and repeated only where the writer
    /// repeats it, and no comments, CDATA, processing instructions or document type anywhere.
    /// This cannot tell the plugin's own file from a hand edit that kept that exact shape.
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

        var first = root.Elements().FirstOrDefault();
        if (first is null || first.Name != XName.Get("title"))
        {
            return false;
        }

        return rootElement == "movie"
            ? ContentLike(root, MovieShape)
            : ContentLike(root, ShowShape) && ShowIdsLikeOurs(root);
    }

    /// <summary>
    /// Whether an element holding child elements has only white space as text of its own, and
    /// child elements as <paramref name="order"/> describes them.
    /// </summary>
    private static bool ContentLike(XElement parent, Shape[] order)
    {
        if (parent.Nodes().OfType<XText>().Any(t => !string.IsNullOrWhiteSpace(t.Value)))
        {
            return false;
        }

        int last = -1;
        var seen = new bool[order.Length];
        foreach (var child in parent.Elements())
        {
            int index = child.Name.Namespace == XNamespace.None
                ? Array.FindIndex(order, s => string.Equals(s.Name, child.Name.LocalName, StringComparison.Ordinal))
                : -1;
            if (index < 0 || index < last || (index == last && !order[index].Repeats) || !ElementLike(child, order[index]))
            {
                return false;
            }

            seen[index] = true;
            last = index;
        }

        return order.Select((shape, i) => !shape.Required || seen[i]).All(ok => ok);
    }

    private static bool ElementLike(XElement element, Shape shape)
    {
        var attributes = element.Attributes().Select(a => (a.Name, a.Value)).ToList();
        var allowed = shape.Attributes ?? NoAttributes;
        if (!allowed.Any(list => list.Length == attributes.Count
                && list.Zip(attributes).All(p => p.Second.Name == XName.Get(p.First.Name) && p.Second.Value == p.First.Value)))
        {
            return false;
        }

        return shape.Children is null ? !element.HasElements : ContentLike(element, shape.Children);
    }

    /// <summary>
    /// Whether a show's ids are as the writer puts them: a tvdb id first, then a tmdb id without
    /// <c>default</c>; or only one of them, with <c>default="true"</c>.
    /// </summary>
    private static bool ShowIdsLikeOurs(XElement root)
    {
        var ids = root.Elements("uniqueid")
            .Select(e => (Type: (string?)e.Attribute("type"), HasDefault: e.Attribute("default") is not null))
            .ToList();
        return ids.Count switch
        {
            0 => true,
            1 => ids[0].HasDefault,
            2 => ids[0] == ("tvdb", true) && ids[1] == ("tmdb", false),
            _ => false,
        };
    }

    private static Shape Text(string name) => new(name);

    private static Shape Actor() => new("actor", Repeats: true, Children: new[] { new Shape("name", Required: true) });

    private static Shape Thumb() => new("thumb", Attributes: new[] { new[] { ("aspect", "poster") } });

    private static Shape Fanart() => new("fanart", Children: new[] { new Shape("thumb", Required: true) });

    /// <summary>
    /// The genres Jellyfin takes from these genre elements: each one split on slashes, and a name
    /// that differs from an earlier one at most in case left out. Exactly that rule and not the
    /// looser <see cref="GenreNormalizer.MatchKey"/>, which would treat names as equal that
    /// Jellyfin shows side by side ("Sci-Fi" and "SciFi").
    /// </summary>
    private static IEnumerable<string> AsJellyfinReads(IEnumerable<string> elements)
        => elements.SelectMany(GenreNormalizer.SplitOnSlashes).Distinct(StringComparer.OrdinalIgnoreCase);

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

    /// <summary>
    /// One element NfoWriter writes. <paramref name="Attributes"/> lists the attribute lists it
    /// may carry, each in the writer's order (null: none); <paramref name="Children"/> lists its
    /// child elements in order (null: text only).
    /// </summary>
    private sealed record Shape(
        string Name,
        bool Repeats = false,
        bool Required = false,
        (string Name, string Value)[][]? Attributes = null,
        Shape[]? Children = null);
}
