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

using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using FluentAssertions;
using Jellyfin.Xtream.Library.Client.Models;
using Jellyfin.Xtream.Library.Service;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

public class NfoGenreRewriterTests : IDisposable
{
    private readonly string _root;

    public NfoGenreRewriterTests()
    {
        _root = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }

        GC.SuppressFinalize(this);
    }

    #region One file

    [Fact]
    public async Task RewriteFile_ChangesOnlyTheGenreLines()
    {
        var path = await WriteMovieAsync("Movie A (2001)", genre: "Komödie, Azione", tmdbId: null, plot: "A plot & more");
        var before = await File.ReadAllBytesAsync(path);

        var outcome = NfoGenreRewriter.RewriteFile(path, "movie", English(), dryRun: false);

        outcome.Should().Be(GenreRewriteOutcome.Changed);
        var after = await File.ReadAllBytesAsync(path);
        Genres(after).Should().Equal("Comedy", "Action");
        WithoutGenreLines(after).Should().Be(WithoutGenreLines(before));
        after.Take(3).Should().Equal(before.Take(3), "the byte order mark the writer put there stays");
    }

    [Fact]
    public async Task RewriteFile_SecondRunChangesNothing()
    {
        var path = await WriteMovieAsync("Movie A (2001)", genre: "Komödie, Comedy, Drame", tmdbId: null);
        NfoGenreRewriter.RewriteFile(path, "movie", English(), dryRun: false).Should().Be(GenreRewriteOutcome.Changed);
        var afterFirst = await File.ReadAllBytesAsync(path);

        NfoGenreRewriter.RewriteFile(path, "movie", English(), dryRun: false).Should().Be(GenreRewriteOutcome.Unchanged);

        (await File.ReadAllBytesAsync(path)).Should().Equal(afterFirst);
    }

    [Fact]
    public async Task RewriteFile_SecondRunChangesNothing_WhenACustomMappingRenamesATableName()
    {
        // The table turns Comedy into Komedie, and the user maps Komedie on. Without following
        // that, the first run writes Komedie and the second run changes it again.
        var genres = GenreNormalizer.Create("nl", "Komedie=Cabaret", false)!;
        var path = await WriteMovieAsync("Movie A (2001)", genre: "Comedy", tmdbId: null);

        NfoGenreRewriter.RewriteFile(path, "movie", genres, dryRun: false).Should().Be(GenreRewriteOutcome.Changed);
        Genres(await File.ReadAllBytesAsync(path)).Should().Equal("Cabaret");
        NfoGenreRewriter.RewriteFile(path, "movie", genres, dryRun: false).Should().Be(GenreRewriteOutcome.Unchanged);
    }

    [Theory]
    [InlineData("Comedy / Drama")]
    [InlineData("Comedy/Drama, Crime")]
    [InlineData("Comedy / Drama, Drama / Crime")]
    [InlineData("Comedy / comedy /")]
    [InlineData("Action / Adventure")]
    public async Task RewriteFile_JellyfinAlreadyReadsTheWantedGenres_IsUnchanged(string genre)
    {
        var path = await WriteMovieAsync("Movie A (2001)", genre: genre, tmdbId: null);
        var before = await File.ReadAllBytesAsync(path);

        NfoGenreRewriter.RewriteFile(path, "movie", English(), dryRun: false).Should().Be(GenreRewriteOutcome.Unchanged);

        (await File.ReadAllBytesAsync(path)).Should().Equal(before);
    }

    [Theory]
    [InlineData("Komödie / Drama", "Comedy,Drama")]
    [InlineData("Comedy / Drama, Krimi", "Comedy,Drama,Crime")]
    [InlineData("comedy / Drama", "Comedy,Drama")]
    [InlineData("Comedy / Drama / Komödie", "Comedy,Drama")]
    [InlineData("Mocku-mentary / Mockumentary", "Mocku-mentary")]
    public async Task RewriteFile_JellyfinReadsOtherGenres_IsRewrittenOnce(string genre, string expected)
    {
        // The last case: Jellyfin ignores only case when it drops duplicates, so it shows both
        // names, while the plugin writes one.
        var path = await WriteMovieAsync("Movie A (2001)", genre: genre, tmdbId: null);

        NfoGenreRewriter.RewriteFile(path, "movie", English(), dryRun: false).Should().Be(GenreRewriteOutcome.Changed);

        var afterFirst = await File.ReadAllBytesAsync(path);
        Genres(afterFirst).Should().Equal(expected.Split(','));
        NfoGenreRewriter.RewriteFile(path, "movie", English(), dryRun: false).Should().Be(GenreRewriteOutcome.Unchanged);
        (await File.ReadAllBytesAsync(path)).Should().Equal(afterFirst);
    }

    [Theory]
    [InlineData("Comedy / Drama=Dramedy", "Dramedy,Crime")]
    [InlineData("Comedy / Drama=", "Crime")]
    [InlineData("Krimi=Thriller / Mystery", "Comedy,Drama,Thriller,Mystery")]
    public async Task RewriteFile_MappingWithASlash_IsAppliedOnce(string mapping, string expected)
    {
        var genres = GenreNormalizer.Create("en", mapping, false)!;
        var path = await WriteMovieAsync("Movie A (2001)", genre: "Comedy / Drama, Krimi", tmdbId: null);

        NfoGenreRewriter.RewriteFile(path, "movie", genres, dryRun: false).Should().Be(GenreRewriteOutcome.Changed);

        Genres(await File.ReadAllBytesAsync(path)).Should().Equal(expected.Split(','));
        NfoGenreRewriter.RewriteFile(path, "movie", genres, dryRun: false).Should().Be(GenreRewriteOutcome.Unchanged);
    }

    [Theory]
    [InlineData("en", null)]
    [InlineData("nl", null)]
    [InlineData(null, "Comedy / Drama=Dramedy")]
    [InlineData("en", "Comedy / Drama=Dramedy\nUnwanted=")]
    [InlineData("en", "Mockumentary=Comedy / Documentary")]
    public async Task FieldsWithSlashes_SyncAndRewriteAgree(string? language, string? mappings)
    {
        var genres = GenreNormalizer.Create(language, mappings, false)!;
        const string sent = "Comedy / Drama, Komödie/Krimi / Unwanted, Mockumentary / Action";

        // What the sync writes with the settings on is left alone by a rewrite.
        var show = Path.Combine(_root, "synced.nfo");
        await NfoWriter.WriteShowNfoAsync(show, "Show A", null, null, CancellationToken.None, genre: sent, genres: genres);
        var synced = await File.ReadAllBytesAsync(show);
        NfoGenreRewriter.RewriteFile(show, "tvshow", genres, dryRun: false).Should().Be(GenreRewriteOutcome.Unchanged);
        (await File.ReadAllBytesAsync(show)).Should().Equal(synced);

        // An NFO written before the settings were on gets the same genres, and only once.
        var old = await WriteShowAsync("Show B", genre: sent);
        NfoGenreRewriter.RewriteFile(old, "tvshow", genres, dryRun: false).Should().Be(GenreRewriteOutcome.Changed);
        Genres(await File.ReadAllBytesAsync(old)).Should().Equal(Genres(synced));
        NfoGenreRewriter.RewriteFile(old, "tvshow", genres, dryRun: false).Should().Be(GenreRewriteOutcome.Unchanged);
    }

    [Fact]
    public async Task RewriteFile_TmdbOption_RemovesGenresWhenTheNfoHasAUsableTmdbId()
    {
        var path = await WriteMovieAsync("Movie A (2001)", genre: "Drama, Komödie", tmdbId: 603);
        var genres = GenreNormalizer.Create("en", null, true)!;

        NfoGenreRewriter.RewriteFile(path, "movie", genres, dryRun: false).Should().Be(GenreRewriteOutcome.Changed);

        var doc = XDocument.Parse(Text(await File.ReadAllBytesAsync(path)));
        doc.Root!.Elements("genre").Should().BeEmpty();
        doc.Root!.Element("uniqueid")!.Value.Should().Be("603");
        doc.Root!.Element("title")!.Value.Should().Be("Movie A (2001)");
    }

    [Fact]
    public async Task RewriteFile_TmdbOption_WithSlashes_OnlyTouchesTheNfoWithAnId()
    {
        var genres = GenreNormalizer.Create(null, null, true)!;
        var withId = await WriteMovieAsync("Movie A (2001)", genre: "Comedy / Drama", tmdbId: 603);
        var withoutId = await WriteMovieAsync("Movie B (2002)", genre: "Comedy / Drama", tmdbId: null);

        NfoGenreRewriter.RewriteFile(withId, "movie", genres, dryRun: false).Should().Be(GenreRewriteOutcome.Changed);
        NfoGenreRewriter.RewriteFile(withoutId, "movie", genres, dryRun: false).Should().Be(GenreRewriteOutcome.Unchanged);

        Genres(await File.ReadAllBytesAsync(withId)).Should().BeEmpty();
        Genres(await File.ReadAllBytesAsync(withoutId)).Should().Equal("Comedy / Drama");
    }

    [Fact]
    public async Task RewriteFile_TmdbOption_KeepsMappedGenresWhenTheNfoIdIsZero()
    {
        var path = await WriteMovieAsync("Movie A (2001)", genre: "Drama, Komödie", tmdbId: 0);
        var genres = GenreNormalizer.Create("en", null, true)!;

        NfoGenreRewriter.RewriteFile(path, "movie", genres, dryRun: false).Should().Be(GenreRewriteOutcome.Changed);

        Genres(await File.ReadAllBytesAsync(path)).Should().Equal("Drama", "Comedy");
    }

    [Fact]
    public async Task RewriteFile_DryRun_ReportsTheChangeButWritesNothing()
    {
        var path = await WriteMovieAsync("Movie A (2001)", genre: "Komödie", tmdbId: null);
        var before = await File.ReadAllBytesAsync(path);

        NfoGenreRewriter.RewriteFile(path, "movie", English(), dryRun: true).Should().Be(GenreRewriteOutcome.Changed);

        (await File.ReadAllBytesAsync(path)).Should().Equal(before);
    }

    [Fact]
    public async Task RewriteFile_FileNotWrittenByThePlugin_IsSkippedUntouched()
    {
        var path = Path.Combine(_root, "other.nfo");
        var content = "<?xml version=\"1.0\" encoding=\"utf-8\" standalone=\"yes\"?>\n<movie>\n  <genre>Komödie</genre>\n</movie>\n";
        await File.WriteAllTextAsync(path, content);

        NfoGenreRewriter.RewriteFile(path, "movie", English(), dryRun: false).Should().Be(GenreRewriteOutcome.SkippedNotOurs);

        (await File.ReadAllTextAsync(path)).Should().Be(content);
    }

    [Fact]
    public async Task RewriteFile_WrongRootElement_IsSkippedUntouched()
    {
        var path = await WriteMovieAsync("Movie A (2001)", genre: "Komödie", tmdbId: null);
        var before = await File.ReadAllBytesAsync(path);

        NfoGenreRewriter.RewriteFile(path, "tvshow", English(), dryRun: false).Should().Be(GenreRewriteOutcome.SkippedNotOurs);

        (await File.ReadAllBytesAsync(path)).Should().Equal(before);
    }

    [Fact]
    public async Task RewriteFile_BrokenXml_IsSkippedUntouched()
    {
        var path = Path.Combine(_root, "broken.nfo");
        var content = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n<movie>\n  <genre>Komödie</genre>\n";
        await File.WriteAllTextAsync(path, content);

        NfoGenreRewriter.RewriteFile(path, "movie", English(), dryRun: false).Should().Be(GenreRewriteOutcome.SkippedUnreadable);

        (await File.ReadAllTextAsync(path)).Should().Be(content);
    }

    [Fact]
    public async Task RewriteFile_InvalidUtf8_IsSkippedUntouched()
    {
        var path = Path.Combine(_root, "bytes.nfo");
        var head = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n<movie>\n  <genre>Kom");
        var bytes = head.Concat(new byte[] { 0xFF, 0xFE }).Concat(Encoding.UTF8.GetBytes("die</genre>\n</movie>\n")).ToArray();
        await File.WriteAllBytesAsync(path, bytes);

        NfoGenreRewriter.RewriteFile(path, "movie", English(), dryRun: false).Should().Be(GenreRewriteOutcome.SkippedUnreadable);

        (await File.ReadAllBytesAsync(path)).Should().Equal(bytes);
    }

    [Fact]
    public async Task RewriteFile_GenresNotOnLinesOfTheirOwn_IsSkippedUntouched()
    {
        var path = Path.Combine(_root, "layout.nfo");
        var content = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n<movie>\n  <title>T</title>\n  <genre>Komödie</genre><genre>Azione</genre>\n</movie>\n";
        await File.WriteAllTextAsync(path, content);

        NfoGenreRewriter.RewriteFile(path, "movie", English(), dryRun: false).Should().Be(GenreRewriteOutcome.SkippedUnexpectedLayout);

        (await File.ReadAllTextAsync(path)).Should().Be(content);
    }

    [Fact]
    public async Task RewriteFile_LeavesNoTemporaryFile()
    {
        var path = await WriteMovieAsync("Movie A (2001)", genre: "Komödie", tmdbId: null);

        NfoGenreRewriter.RewriteFile(path, "movie", English(), dryRun: false);

        Directory.GetFiles(Path.GetDirectoryName(path)!).Select(Path.GetFileName)
            .Should().BeEquivalentTo(new[] { "Movie A (2001).nfo", "Movie A (2001).strm" });
    }

    [Fact]
    public async Task RewriteFile_RulesThatWouldChangeTheirOwnOutput_LeaveTheFileAlone()
    {
        var genres = GenreNormalizer.Create(null, "A1=B1\nB1=C1", false)!;
        var path = await WriteMovieAsync("Movie A (2001)", genre: "A1", tmdbId: null);
        var before = await File.ReadAllBytesAsync(path);

        NfoGenreRewriter.RewriteFile(path, "movie", genres, dryRun: false).Should().Be(GenreRewriteOutcome.SkippedUnstableRules);

        (await File.ReadAllBytesAsync(path)).Should().Equal(before);
    }

    [Fact]
    public async Task RewriteFile_OverlappingMultiTargetMappings_SecondRunChangesNothing()
    {
        var genres = GenreNormalizer.Create(null, "Drama=Comedy, Romance\nComedy=Comedy, Drama", false)!;
        var path = await WriteMovieAsync("Movie A (2001)", genre: "Drama", tmdbId: null);

        var before = await File.ReadAllBytesAsync(path);

        // Drama gives Comedy, Romance, and those give Comedy, Drama, Romance: never written.
        NfoGenreRewriter.RewriteFile(path, "movie", genres, dryRun: false).Should().Be(GenreRewriteOutcome.SkippedUnstableRules);
        NfoGenreRewriter.RewriteFile(path, "movie", genres, dryRun: false).Should().Be(GenreRewriteOutcome.SkippedUnstableRules);

        (await File.ReadAllBytesAsync(path)).Should().Equal(before);
    }

    [Fact]
    public async Task RewriteFile_TargetWithAMappingToAnotherName_SyncAndRewriteAgree()
    {
        // Dutch, Mockumentary=Comedy and Comedy=Cabaret: the sync writes Komedie, and the
        // rewrite leaves that as it is instead of turning it into Cabaret later.
        var genres = GenreNormalizer.Create("nl", "Mockumentary=Comedy\nComedy=Cabaret", false)!;
        var dir = Path.Combine(_root, "Movies", "Movie A (2001)");
        Directory.CreateDirectory(dir);
        var synced = Path.Combine(dir, "synced.nfo");
        await NfoWriter.WriteMovieNfoAsync(synced, "Movie A", null, null, null, null, 2001, CancellationToken.None, genre: "Mockumentary", genres: genres);
        Genres(await File.ReadAllBytesAsync(synced)).Should().Equal("Komedie");

        NfoGenreRewriter.RewriteFile(synced, "movie", genres, dryRun: false).Should().Be(GenreRewriteOutcome.Unchanged);

        var old = await WriteMovieAsync("Movie B (2002)", genre: "Mockumentary", tmdbId: null);
        NfoGenreRewriter.RewriteFile(old, "movie", genres, dryRun: false).Should().Be(GenreRewriteOutcome.Changed);
        Genres(await File.ReadAllBytesAsync(old)).Should().Equal("Komedie");
        NfoGenreRewriter.RewriteFile(old, "movie", genres, dryRun: false).Should().Be(GenreRewriteOutcome.Unchanged);
    }

    [Fact]
    public async Task RewriteFile_TargetWhoseTableNameIsMapped_SyncAndRewriteAgree()
    {
        // Dutch, Mockumentary=Comedy and Komedie=Cabaret: the sync writes Cabaret, the same as the
        // rewrite, instead of writing Comedy that a later rewrite turns into Cabaret.
        var genres = GenreNormalizer.Create("nl", "Mockumentary=Comedy\nKomedie=Cabaret", false)!;
        var dir = Path.Combine(_root, "Movies", "Movie A (2001)");
        Directory.CreateDirectory(dir);
        var synced = Path.Combine(dir, "synced.nfo");
        await NfoWriter.WriteMovieNfoAsync(synced, "Movie A", null, null, null, null, 2001, CancellationToken.None, genre: "Mockumentary", genres: genres);
        Genres(await File.ReadAllBytesAsync(synced)).Should().Equal("Cabaret");

        NfoGenreRewriter.RewriteFile(synced, "movie", genres, dryRun: false).Should().Be(GenreRewriteOutcome.Unchanged);

        var old = await WriteMovieAsync("Movie B (2002)", genre: "Mockumentary", tmdbId: null);
        NfoGenreRewriter.RewriteFile(old, "movie", genres, dryRun: false).Should().Be(GenreRewriteOutcome.Changed);
        Genres(await File.ReadAllBytesAsync(old)).Should().Equal("Cabaret");
        NfoGenreRewriter.RewriteFile(old, "movie", genres, dryRun: false).Should().Be(GenreRewriteOutcome.Unchanged);
    }

    [Theory]
    [InlineData("  <title lang=\"nl\">T2</title>\n", "")]
    [InlineData("  <title>T2</title>\n", "")]
    [InlineData("  <plot lang=\"en\">P</plot>\n", "")]
    [InlineData("  <plot>P <i>x</i></plot>\n", "")]
    [InlineData("  <plot>P</plot>\n  <plot>Q</plot>\n", "")]
    [InlineData("  <year>2001</year>\n  <year>2002</year>\n", "")]
    [InlineData("", "  <actor>\n    <name>A</name>\n    <role>R</role>\n  </actor>\n")]
    [InlineData("", "  <actor id=\"1\">\n    <name>A</name>\n  </actor>\n")]
    [InlineData("", "  <actor>\n    <name lang=\"x\">A</name>\n  </actor>\n")]
    [InlineData("", "  <actor>A<name>A</name>\n  </actor>\n")]
    [InlineData("", "  <thumb aspect=\"banner\">http://example.invalid/b.jpg</thumb>\n")]
    [InlineData("", "  <thumb aspect=\"poster\">http://example.invalid/p.jpg</thumb>\n  <thumb aspect=\"poster\">http://example.invalid/q.jpg</thumb>\n")]
    [InlineData("", "  <fanart>\n    <thumb>http://example.invalid/b.jpg</thumb>\n    <thumb>http://example.invalid/c.jpg</thumb>\n  </fanart>\n")]
    [InlineData("", "  <uniqueid type=\"tmdb\" default=\"true\">1</uniqueid>\n  <uniqueid type=\"tmdb\" default=\"true\">2</uniqueid>\n")]
    [InlineData("", "  <uniqueid type=\"imdb\" default=\"true\">tt1</uniqueid>\n")]
    [InlineData("", "  <fileinfo>\n    <streamdetails>\n      <video>\n        <codec>h264</codec>\n        <codec>h265</codec>\n      </video>\n    </streamdetails>\n  </fileinfo>\n")]
    [InlineData("", "  <fileinfo>\n    <streamdetails>\n      <subtitle>\n        <language>x</language>\n      </subtitle>\n    </streamdetails>\n  </fileinfo>\n")]
    [InlineData("", "stray text\n")]
    public async Task RewriteFile_AttributesNestingOrRepeatsThePluginNeverWrites_IsSkippedUntouched(string beforeGenre, string afterGenre)
    {
        var path = Path.Combine(_root, "shape.nfo");
        var content = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n<movie>\n  <title>T</title>\n"
            + beforeGenre + "  <genre>Komödie</genre>\n" + afterGenre + "</movie>\n";
        await File.WriteAllTextAsync(path, content);

        NfoGenreRewriter.RewriteFile(path, "movie", English(), dryRun: false).Should().Be(GenreRewriteOutcome.SkippedNotOurs);

        (await File.ReadAllTextAsync(path)).Should().Be(content);
    }

    [Theory]
    [InlineData("  <uniqueid type=\"tmdb\">2</uniqueid>\n  <uniqueid type=\"tvdb\" default=\"true\">1</uniqueid>\n")]
    [InlineData("  <uniqueid type=\"tvdb\" default=\"true\">1</uniqueid>\n  <uniqueid type=\"tvdb\" default=\"true\">2</uniqueid>\n")]
    [InlineData("  <uniqueid type=\"tvdb\" default=\"true\">1</uniqueid>\n  <uniqueid type=\"tmdb\" default=\"true\">2</uniqueid>\n")]
    [InlineData("  <uniqueid type=\"tmdb\">2</uniqueid>\n")]
    public async Task RewriteFile_ShowIdsThePluginNeverWrites_IsSkippedUntouched(string ids)
    {
        var path = Path.Combine(_root, "tvshow.nfo");
        var content = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n<tvshow>\n  <title>T</title>\n  <genre>Komödie</genre>\n" + ids + "</tvshow>\n";
        await File.WriteAllTextAsync(path, content);

        NfoGenreRewriter.RewriteFile(path, "tvshow", English(), dryRun: false).Should().Be(GenreRewriteOutcome.SkippedNotOurs);

        (await File.ReadAllTextAsync(path)).Should().Be(content);
    }

    [Fact]
    public async Task RewriteFile_EverythingTheWriterCanWrite_IsAccepted()
    {
        var movie = Path.Combine(_root, "full-movie.nfo");
        await NfoWriter.WriteMovieNfoAsync(
            movie,
            "Movie A",
            new VideoInfo { CodecName = "h264", Width = 1920, Height = 1080, AspectRatio = "16:9" },
            new AudioInfo { CodecName = "aac", Channels = 6 },
            5400,
            603,
            2001,
            CancellationToken.None,
            plot: "A plot",
            genre: "Komödie, Azione",
            director: "Director A",
            cast: "Actor A, Actor B",
            country: "Country A",
            rating: "7.5",
            premiered: "2001-02-03",
            youtubeTrailerId: "abc",
            dateAdded: new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc),
            posterUrl: "http://example.invalid/p.jpg",
            backdropUrl: "http://example.invalid/b.jpg");

        NfoGenreRewriter.RewriteFile(movie, "movie", English(), dryRun: false).Should().Be(GenreRewriteOutcome.Changed);
        Genres(await File.ReadAllBytesAsync(movie)).Should().Equal("Comedy", "Action");

        foreach (var (tmdbId, tvdbId) in new (int?, int?)[] { (603, 81189), (603, null), (null, 81189) })
        {
            var show = Path.Combine(_root, $"full-show-{tmdbId}-{tvdbId}.nfo");
            await NfoWriter.WriteShowNfoAsync(
                show,
                "Show A",
                tmdbId,
                tvdbId,
                CancellationToken.None,
                plot: "A plot",
                genre: "Komödie",
                director: "Director A",
                cast: "Actor A, Actor B",
                rating: 8.1m,
                posterUrl: "http://example.invalid/p.jpg",
                backdropUrl: "http://example.invalid/b.jpg");

            NfoGenreRewriter.RewriteFile(show, "tvshow", English(), dryRun: false).Should().Be(GenreRewriteOutcome.Changed, show);
            Genres(await File.ReadAllBytesAsync(show)).Should().Equal("Comedy");
        }
    }

    [Theory]
    [InlineData("  <!-- note -->\n")]
    [InlineData("  <plot><![CDATA[\n  <genre>Komödie</genre>\n]]></plot>\n")]
    [InlineData("  <set>Collection</set>\n")]
    [InlineData("  <x:genre xmlns:x=\"urn:x\">Drama</x:genre>\n")]
    public async Task RewriteFile_SomethingThePluginNeverWrites_IsSkippedUntouched(string extra)
    {
        var path = Path.Combine(_root, "extra.nfo");
        var content = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n<movie>\n  <title>T</title>\n" + extra + "  <genre>Komödie</genre>\n</movie>\n";
        await File.WriteAllTextAsync(path, content);

        NfoGenreRewriter.RewriteFile(path, "movie", English(), dryRun: false).Should().Be(GenreRewriteOutcome.SkippedNotOurs);

        (await File.ReadAllTextAsync(path)).Should().Be(content);
    }

    [Fact]
    public async Task RewriteFile_ElementsOutOfThePluginsOrder_IsSkippedUntouched()
    {
        var path = Path.Combine(_root, "order.nfo");
        var content = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n<movie>\n  <title>T</title>\n  <genre>Komödie</genre>\n  <plot>P</plot>\n</movie>\n";
        await File.WriteAllTextAsync(path, content);

        NfoGenreRewriter.RewriteFile(path, "movie", English(), dryRun: false).Should().Be(GenreRewriteOutcome.SkippedNotOurs);

        (await File.ReadAllTextAsync(path)).Should().Be(content);
    }

    [Fact]
    public async Task RewriteFile_SymbolicLink_IsSkipped()
    {
        var target = await WriteMovieAsync("Movie A (2001)", genre: "Komödie", tmdbId: null);
        var before = await File.ReadAllBytesAsync(target);
        var link = Path.Combine(_root, "link.nfo");
        File.CreateSymbolicLink(link, target);

        NfoGenreRewriter.RewriteFile(link, "movie", English(), dryRun: false).Should().Be(GenreRewriteOutcome.SkippedLink);

        (await File.ReadAllBytesAsync(target)).Should().Equal(before);
    }

    [Fact]
    public async Task Replace_FileChangedSinceItWasRead_IsLeftAsItNowIs()
    {
        var path = Path.Combine(_root, "changed.nfo");
        await File.WriteAllTextAsync(path, "newer content");

        var outcome = NfoGenreRewriter.Replace(path, Encoding.UTF8.GetBytes("older content"), false, Encoding.UTF8.GetBytes("rewritten"));

        outcome.Should().Be(GenreRewriteOutcome.SkippedChangedMeanwhile);
        (await File.ReadAllTextAsync(path)).Should().Be("newer content");
        Directory.GetFiles(_root).Select(Path.GetFileName).Should().BeEquivalentTo(new[] { "changed.nfo" });
    }

    [Fact]
    public async Task Replace_SyncWriteBetweenTheComparisonAndTheMove_IsNotLost()
    {
        var path = await WriteMovieAsync("Movie A (2001)", genre: "Komödie", tmdbId: null, plot: "Old plot");
        var original = await File.ReadAllBytesAsync(path);
        Task? syncWrite = null;

        NfoGenreRewriter.Replace(path, original, false, Encoding.UTF8.GetBytes("rewritten"), beforeMove: () =>
        {
            syncWrite = NfoWriter.WriteMovieNfoAsync(path, "Movie A", null, null, null, 603, 2001, CancellationToken.None, plot: "New plot");
            syncWrite.Wait(TimeSpan.FromMilliseconds(300)).Should().BeFalse("the sync waits until the move is done");
        });
        await syncWrite!;

        XDocument.Parse(Text(await File.ReadAllBytesAsync(path))).Root!.Element("plot")!.Value.Should().Be("New plot");
    }

    [Fact]
    public async Task RewriteFile_WhileTheSyncWritesTheFile_WaitsAndKeepsTheSyncsVersion()
    {
        var path = await WriteMovieAsync("Movie A (2001)", genre: "Komödie", tmdbId: null);
        var folder = Path.GetDirectoryName(path)!;
        Task<GenreRewriteOutcome>? rewrite = null;

        // The lock is held the way NfoWriter holds it. The temporary file shows the rewrite has
        // read the old content and is about to compare.
        await NfoFileLock.RunAsync(
            path,
            async () =>
            {
                rewrite = Task.Run(() => NfoGenreRewriter.RewriteFile(path, "movie", English(), dryRun: false));
                await WaitUntilAsync(() => rewrite.IsCompleted || Directory.GetFiles(folder, "*.genres.tmp").Length > 0);
                (await Task.WhenAny(rewrite, Task.Delay(300))).Should().NotBeSameAs(rewrite, "the rewrite waits for the sync's write");
                await File.WriteAllTextAsync(path, "the sync's version");
            },
            CancellationToken.None);

        (await rewrite!).Should().Be(GenreRewriteOutcome.SkippedChangedMeanwhile);
        (await File.ReadAllTextAsync(path)).Should().Be("the sync's version");
        Directory.GetFiles(folder, "*.genres.tmp").Should().BeEmpty();
    }

    [Fact]
    public async Task RewriteFile_CancelledWhileWaitingForTheLock_StopsWithoutWaitingAndLeavesTheFile()
    {
        var path = await WriteMovieAsync("Movie A (2001)", genre: "Komödie", tmdbId: null);
        var folder = Path.GetDirectoryName(path)!;
        var before = await File.ReadAllBytesAsync(path);
        using var cts = new CancellationTokenSource();

        await NfoFileLock.RunAsync(
            path,
            async () =>
            {
                var rewrite = Task.Run(() => NfoGenreRewriter.RewriteFile(path, "movie", English(), dryRun: false, cancellationToken: cts.Token));
                await WaitUntilAsync(() => rewrite.IsCompleted || Directory.GetFiles(folder, "*.genres.tmp").Length > 0);
                await cts.CancelAsync();

                // The lock is still held here. The delay only ends a hang.
                (await Task.WhenAny(rewrite, Task.Delay(TimeSpan.FromSeconds(20)))).Should().BeSameAs(rewrite, "it stops waiting when cancelled");
                await FluentActions.Awaiting(() => rewrite).Should().ThrowAsync<OperationCanceledException>();
            },
            CancellationToken.None);

        (await File.ReadAllBytesAsync(path)).Should().Equal(before);
        Directory.GetFiles(folder, "*.genres.tmp").Should().BeEmpty();
    }

    [Fact]
    public async Task Replace_CancelledJustBeforeTheMove_LeavesTheFileAndNoTemporaryFile()
    {
        var path = await WriteMovieAsync("Movie A (2001)", genre: "Komödie", tmdbId: null);
        var before = await File.ReadAllBytesAsync(path);
        using var cts = new CancellationTokenSource();

        var replace = () => NfoGenreRewriter.Replace(path, before, false, Encoding.UTF8.GetBytes("rewritten"), beforeMove: cts.Cancel, cancellationToken: cts.Token);

        replace.Should().Throw<OperationCanceledException>();
        (await File.ReadAllBytesAsync(path)).Should().Equal(before);
        Directory.GetFiles(Path.GetDirectoryName(path)!, "*.genres.tmp").Should().BeEmpty();
    }

    [Theory]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite)]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite)]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead)]
    public async Task RewriteFile_KeepsTheFileMode(UnixFileMode mode)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var path = await WriteMovieAsync("Movie A (2001)", genre: "Komödie", tmdbId: null);
        File.SetUnixFileMode(path, mode);

        NfoGenreRewriter.RewriteFile(path, "movie", English(), dryRun: false).Should().Be(GenreRewriteOutcome.Changed);

        Genres(await File.ReadAllBytesAsync(path)).Should().Equal("Comedy");
        File.GetUnixFileMode(path).Should().Be(mode);
    }

    [Theory]
    [InlineData("movie")]
    [InlineData("show")]
    [InlineData("episode")]
    [InlineData("delete")]
    public async Task EveryNfoChangeOfTheSync_WaitsForTheFilesLock(string change)
    {
        var folder = Path.Combine(_root, "Folder A");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "Folder A.nfo");
        await File.WriteAllTextAsync(path, "before");
        Task? write = null;

        await NfoFileLock.RunAsync(
            path,
            async () =>
            {
                write = change switch
                {
                    "movie" => NfoWriter.WriteMovieNfoAsync(path, "A", null, null, null, 1, 2001, CancellationToken.None),
                    "show" => NfoWriter.WriteShowNfoAsync(path, "A", 1, null, CancellationToken.None),
                    "episode" => NfoWriter.WriteEpisodeNfoAsync(path, null, null, null, CancellationToken.None, plot: "P"),
                    _ => Task.Run(() => StrmSyncService.DeleteLeftoverSidecars(folder)),
                };
                (await Task.WhenAny(write, Task.Delay(300))).Should().NotBeSameAs(write);
                (await File.ReadAllTextAsync(path)).Should().Be("before");
            },
            CancellationToken.None);
        await write!;

        (File.Exists(path) ? await File.ReadAllTextAsync(path) : "gone").Should().NotBe("before");
    }

    [Fact]
    public async Task NfoWrite_CancelledWhileWaiting_StopsAndLeavesTheLockUsable()
    {
        var path = Path.Combine(_root, "waiting.nfo");
        using var cts = new CancellationTokenSource();

        await NfoFileLock.RunAsync(
            path,
            async () =>
            {
                var write = NfoWriter.WriteShowNfoAsync(path, "A", 1, null, cts.Token);
                await cts.CancelAsync();
                await FluentActions.Awaiting(() => write).Should().ThrowAsync<OperationCanceledException>();
            },
            CancellationToken.None);

        File.Exists(path).Should().BeFalse();
        (await NfoWriter.WriteShowNfoAsync(path, "A", 1, null, CancellationToken.None)).Should().BeTrue();
    }

    #endregion

    #region Library walk

    [Fact]
    public async Task Rewrite_CancelledWhileLookingForNfos_Stops()
    {
        await WriteMovieAsync("Movie A (2001)", genre: "Komödie", tmdbId: null);
        for (int i = 0; i < 5; i++)
        {
            Directory.CreateDirectory(Path.Combine(_root, "Movies", $"Movie without NFO {i}"));
        }

        // Cancelled at the only file; after it there is no other file, so only the search itself
        // can notice.
        using var cts = new CancellationTokenSource();
        var run = () => NfoGenreRewriter.Rewrite(
            new[] { _root },
            English(),
            GenreRewriteScope.All,
            true,
            0,
            () =>
            {
                cts.Cancel();
                return false;
            },
            Mock.Of<ILibraryManager>(),
            NullLogger.Instance,
            cts.Token);

        run.Should().Throw<OperationCanceledException>();
    }

    [Fact]
    public void HasStrmBelow_CancelledInASeriesWithoutStrm_Stops()
    {
        var season = Path.Combine(_root, "Series", "Show A", "Season 1");
        Directory.CreateDirectory(season);
        File.WriteAllText(Path.Combine(season, "notes.txt"), "x");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var search = () => NfoGenreRewriter.HasStrmBelow(Path.Combine(_root, "Series", "Show A"), new GenreRewriteResult(), cts.Token);

        search.Should().Throw<OperationCanceledException>();
    }

    [Fact]
    public async Task Rewrite_SeriesFolderWithoutStrm_IsNotTouched()
    {
        var show = await WriteShowAsync("Show A (2010)", genre: "Komödie", withStrm: false);
        var before = await File.ReadAllBytesAsync(show);

        var result = Run(GenreRewriteScope.Series, dryRun: false, limit: 0);

        result.Scanned.Should().Be(0);
        (await File.ReadAllBytesAsync(show)).Should().Equal(before);
    }

    [Fact]
    public void Rewrite_MissingLibraryFolder_IsReported()
    {
        var result = Run(GenreRewriteScope.All, dryRun: true, limit: 0);

        result.FolderProblems.Should().BeEquivalentTo(new Dictionary<string, int> { ["Missing"] = 2 });
    }

    [Fact]
    public async Task Rewrite_LinkedMoviesFolder_IsNotWalked()
    {
        var outside = Path.Combine(_root, "elsewhere");
        var movieDir = Path.Combine(outside, "Movie Z (2009)");
        Directory.CreateDirectory(movieDir);
        await File.WriteAllTextAsync(Path.Combine(movieDir, "Movie Z (2009).strm"), "http://example.invalid/z");
        var nfo = Path.Combine(movieDir, "Movie Z (2009).nfo");
        await NfoWriter.WriteMovieNfoAsync(nfo, "Movie Z", null, null, null, null, 2009, CancellationToken.None, genre: "Komödie");
        var before = await File.ReadAllBytesAsync(nfo);
        Directory.CreateSymbolicLink(Path.Combine(_root, "Movies"), outside);

        var result = Run(GenreRewriteScope.Movies, dryRun: false, limit: 0);

        result.Scanned.Should().Be(0);
        result.FolderProblems["Link"].Should().Be(1);
        (await File.ReadAllBytesAsync(nfo)).Should().Equal(before);
    }

    [Fact]
    public async Task Rewrite_SeriesWhoseOnlyStrmIsBehindALink_IsNotTouched()
    {
        var show = await WriteShowAsync("Show A (2010)", genre: "Komödie", withStrm: false);
        var before = await File.ReadAllBytesAsync(show);
        var elsewhere = Path.Combine(_root, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        await File.WriteAllTextAsync(Path.Combine(elsewhere, "x.strm"), "http://example.invalid/x");
        Directory.CreateSymbolicLink(Path.Combine(Path.GetDirectoryName(show)!, "Season 1"), elsewhere);

        var result = Run(GenreRewriteScope.Series, dryRun: false, limit: 0);

        result.Scanned.Should().Be(0);
        (await File.ReadAllBytesAsync(show)).Should().Equal(before);
    }

    [Fact]
    public async Task Rewrite_DoesNotFollowLinkedFolders()
    {
        var outside = Path.Combine(_root, "outside");
        var outsideMovie = Path.Combine(outside, "Movie Z (2009)");
        Directory.CreateDirectory(outsideMovie);
        await File.WriteAllTextAsync(Path.Combine(outsideMovie, "Movie Z (2009).strm"), "http://example.invalid/z");
        var outsideNfo = Path.Combine(outsideMovie, "Movie Z (2009).nfo");
        await NfoWriter.WriteMovieNfoAsync(outsideNfo, "Movie Z", null, null, null, null, 2009, CancellationToken.None, genre: "Komödie");
        var before = await File.ReadAllBytesAsync(outsideNfo);
        Directory.CreateDirectory(Path.Combine(_root, "Movies"));
        Directory.CreateSymbolicLink(Path.Combine(_root, "Movies", "Linked"), outside);

        var result = Run(GenreRewriteScope.Movies, dryRun: false, limit: 0);

        result.Scanned.Should().Be(0);
        result.FolderProblems["Link"].Should().Be(1);
        (await File.ReadAllBytesAsync(outsideNfo)).Should().Equal(before);
    }

    [Fact]
    public async Task Rewrite_NfoNamedInAnotherCase_IsFound()
    {
        // On a case-insensitive volume a folder can be renamed in case only, leaving the NFO
        // under its old spelling; Jellyfin still reads it there, so the rewrite must too.
        var movie = await WriteMovieAsync("Movie A (2001)", genre: "Komödie", tmdbId: null);
        var movieOtherCase = Path.Combine(Path.GetDirectoryName(movie)!, "movie a (2001).nfo");
        File.Move(movie, movieOtherCase);
        var show = await WriteShowAsync("Show A (2010)", genre: "Komödie");
        var showOtherCase = Path.Combine(Path.GetDirectoryName(show)!, "TVShow.nfo");
        File.Move(show, showOtherCase);

        var result = Run(GenreRewriteScope.All, dryRun: false, limit: 0);

        result.Scanned.Should().Be(2);
        result.Changed.Should().Be(2);
        Genres(await File.ReadAllBytesAsync(movieOtherCase)).Should().Equal("Comedy");
        Genres(await File.ReadAllBytesAsync(showOtherCase)).Should().Equal("Comedy");
    }

    [Fact]
    public async Task Rewrite_TwoNfosWhoseNamesDifferOnlyInCase_AreSkippedAndCounted()
    {
        var movie = await WriteMovieAsync("Movie A (2001)", genre: "Komödie", tmdbId: null);
        var other = Path.Combine(Path.GetDirectoryName(movie)!, "MOVIE A (2001).nfo");
        File.Copy(movie, other);
        var before = await File.ReadAllBytesAsync(movie);
        var show = await WriteShowAsync("Show A (2010)", genre: "Komödie");
        var otherShow = Path.Combine(Path.GetDirectoryName(show)!, "TVSHOW.NFO");
        File.Copy(show, otherShow);
        var showBefore = await File.ReadAllBytesAsync(show);

        var result = Run(GenreRewriteScope.All, dryRun: false, limit: 0);

        result.Scanned.Should().Be(2);
        result.Changed.Should().Be(0);
        result.Skipped.Should().BeEquivalentTo(new Dictionary<string, int> { ["SkippedAmbiguousName"] = 2 });
        (await File.ReadAllBytesAsync(movie)).Should().Equal(before);
        (await File.ReadAllBytesAsync(other)).Should().Equal(before);
        (await File.ReadAllBytesAsync(show)).Should().Equal(showBefore);
        (await File.ReadAllBytesAsync(otherShow)).Should().Equal(showBefore);
    }

    [Fact]
    public async Task Rewrite_CountsAndOnlyTouchesNfosThePluginOwns()
    {
        await WriteMovieAsync("Movie A (2001)", genre: "Komödie", tmdbId: null);
        await WriteMovieAsync("Movie B (2002)", genre: "Drama", tmdbId: null);
        var noStrm = await WriteMovieAsync("Movie C (2003)", genre: "Komödie", tmdbId: null, withStrm: false);
        var noStrmBefore = await File.ReadAllBytesAsync(noStrm);
        var show = await WriteShowAsync("Show A (2010)", genre: "Komödie, Azione");
        var episodeNfo = Path.Combine(Path.GetDirectoryName(show)!, "Season 1", "Show A S01E01.nfo");
        Directory.CreateDirectory(Path.GetDirectoryName(episodeNfo)!);
        await File.WriteAllTextAsync(episodeNfo, "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n<episodedetails>\n</episodedetails>\n");
        var userNfoDir = Path.Combine(_root, "Movies", "Movie D (2004)");
        Directory.CreateDirectory(userNfoDir);
        await File.WriteAllTextAsync(Path.Combine(userNfoDir, "Movie D (2004).strm"), "http://example.invalid/1");
        await File.WriteAllTextAsync(Path.Combine(userNfoDir, "Movie D (2004).nfo"), "<movie><genre>Komödie</genre></movie>");

        var result = Run(GenreRewriteScope.All, dryRun: false, limit: 0);

        result.Scanned.Should().Be(4, "movies A, B, D and the show; not the folder without a STRM, not the episode NFO");
        result.Changed.Should().Be(2);
        result.Unchanged.Should().Be(1);
        result.Skipped.Should().BeEquivalentTo(new Dictionary<string, int> { ["SkippedNotOurs"] = 1 });
        result.ChangedFiles.Should().BeEquivalentTo(new[]
        {
            Path.Combine("Movies", "Movie A (2001)", "Movie A (2001).nfo"),
            Path.Combine("Series", "Show A (2010)", "tvshow.nfo"),
        });
        Genres(await File.ReadAllBytesAsync(show)).Should().Equal("Comedy", "Action");
        (await File.ReadAllBytesAsync(noStrm)).Should().Equal(noStrmBefore);
    }

    [Fact]
    public async Task Rewrite_Limit_StopsAfterThatManyChanges()
    {
        var a = await WriteMovieAsync("Movie A (2001)", genre: "Komödie", tmdbId: null);
        var b = await WriteMovieAsync("Movie B (2002)", genre: "Komödie", tmdbId: null);
        var bBefore = await File.ReadAllBytesAsync(b);

        var result = Run(GenreRewriteScope.Movies, dryRun: false, limit: 1);

        result.Changed.Should().Be(1);
        result.StoppedAtLimit.Should().BeTrue();
        Genres(await File.ReadAllBytesAsync(a)).Should().Equal("Comedy");
        (await File.ReadAllBytesAsync(b)).Should().Equal(bBefore);
    }

    [Fact]
    public async Task Rewrite_Scope_SeriesLeavesMoviesAlone()
    {
        var movie = await WriteMovieAsync("Movie A (2001)", genre: "Komödie", tmdbId: null);
        var movieBefore = await File.ReadAllBytesAsync(movie);
        await WriteShowAsync("Show A (2010)", genre: "Komödie");

        var result = Run(GenreRewriteScope.Series, dryRun: false, limit: 0);

        result.Scanned.Should().Be(1);
        result.Changed.Should().Be(1);
        (await File.ReadAllBytesAsync(movie)).Should().Equal(movieBefore);
    }

    [Fact]
    public async Task Rewrite_DryRun_CountsButWritesNothing()
    {
        var a = await WriteMovieAsync("Movie A (2001)", genre: "Komödie", tmdbId: null);
        var before = await File.ReadAllBytesAsync(a);

        var result = Run(GenreRewriteScope.All, dryRun: true, limit: 0);

        result.DryRun.Should().BeTrue();
        result.Changed.Should().Be(1);
        (await File.ReadAllBytesAsync(a)).Should().Equal(before);
    }

    [Fact]
    public async Task Rewrite_StopsWhenASyncStarts()
    {
        var a = await WriteMovieAsync("Movie A (2001)", genre: "Komödie", tmdbId: null);
        var before = await File.ReadAllBytesAsync(a);

        var result = NfoGenreRewriter.Rewrite(new[] { _root }, English(), GenreRewriteScope.All, false, 0, () => true, Mock.Of<ILibraryManager>(), NullLogger.Instance, CancellationToken.None);

        result.StoppedForSync.Should().BeTrue();
        result.Scanned.Should().Be(0);
        (await File.ReadAllBytesAsync(a)).Should().Equal(before);
    }

    [Fact]
    public async Task Rewrite_SameLibraryPathTwice_IsWalkedOnce()
    {
        await WriteMovieAsync("Movie A (2001)", genre: "Komödie", tmdbId: null);

        var result = NfoGenreRewriter.Rewrite(new[] { _root, _root + Path.DirectorySeparatorChar }, English(), GenreRewriteScope.All, true, 0, () => false, Mock.Of<ILibraryManager>(), NullLogger.Instance, CancellationToken.None);

        result.Scanned.Should().Be(1);
    }

    #endregion

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        // The limit only ends a hang; a slow machine gets all the time it needs.
        for (int i = 0; i < 6000 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        condition().Should().BeTrue();
    }

    private static GenreNormalizer English() => GenreNormalizer.Create("en", null, false)!;

    private GenreRewriteResult Run(GenreRewriteScope scope, bool dryRun, int limit)
        => NfoGenreRewriter.Rewrite(new[] { _root }, English(), scope, dryRun, limit, () => false, Mock.Of<ILibraryManager>(), NullLogger.Instance, CancellationToken.None);

    private async Task<string> WriteMovieAsync(string folder, string genre, int? tmdbId, string? plot = null, bool withStrm = true)
    {
        var dir = Path.Combine(_root, "Movies", folder);
        Directory.CreateDirectory(dir);
        if (withStrm)
        {
            await File.WriteAllTextAsync(Path.Combine(dir, folder + ".strm"), "http://example.invalid/movie");
        }

        var path = Path.Combine(dir, folder + ".nfo");
        await NfoWriter.WriteMovieNfoAsync(path, folder, null, null, null, tmdbId, 2001, CancellationToken.None, plot: plot, genre: genre, rating: "7.5");
        return path;
    }

    private async Task<string> WriteShowAsync(string folder, string genre, bool withStrm = true)
    {
        var dir = Path.Combine(_root, "Series", folder);
        Directory.CreateDirectory(dir);
        if (withStrm)
        {
            Directory.CreateDirectory(Path.Combine(dir, "Season 1"));
            await File.WriteAllTextAsync(Path.Combine(dir, "Season 1", "Episode S01E01.strm"), "http://example.invalid/episode");
        }

        var path = Path.Combine(dir, "tvshow.nfo");
        await NfoWriter.WriteShowNfoAsync(path, folder, null, null, CancellationToken.None, plot: "A plot", genre: genre);
        return path;
    }

    private static string Text(byte[] bytes) => new UTF8Encoding(false).GetString(bytes).TrimStart('﻿');

    private static string[] Genres(byte[] bytes)
        => XDocument.Parse(Text(bytes)).Root!.Elements("genre").Select(e => e.Value).ToArray();

    private static string WithoutGenreLines(byte[] bytes)
        => string.Concat(new UTF8Encoding(false).GetString(bytes).Split('\n').Where(l => !l.StartsWith("  <genre>", StringComparison.Ordinal)).Select(l => l + "\n"));
}
