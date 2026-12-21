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
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using FluentAssertions;
using Jellyfin.Xtream.Library.Service;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

public class GenreNormalizerTests : IDisposable
{
    private readonly string _tempDirectory;

    public GenreNormalizerTests()
    {
        _tempDirectory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(_tempDirectory);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
        {
            Directory.Delete(_tempDirectory, recursive: true);
        }

        GC.SuppressFinalize(this);
    }

    #region Settings

    [Fact]
    public void Create_EverythingOff_ReturnsNull()
    {
        GenreNormalizer.Create(null, null, false).Should().BeNull();
        GenreNormalizer.Create("  ", "\n# only a comment\nno equals sign\n", false).Should().BeNull();
    }

    [Fact]
    public void FromConfiguration_Defaults_ReturnsNull()
    {
        GenreNormalizer.FromConfiguration(new PluginConfiguration()).Should().BeNull();
    }

    [Theory]
    [InlineData("en", "en")]
    [InlineData("NL", "nl")]
    [InlineData("nl-NL", "nl")]
    [InlineData("en_US", "en")]
    [InlineData("xx", null)]
    [InlineData("", null)]
    public void ResolveLanguage_TakesTheLanguagePart(string input, string? expected)
    {
        GenreNormalizer.ResolveLanguage(input).Should().Be(expected);
    }

    [Fact]
    public void UnknownLanguage_WithNothingElseOn_IsOff()
    {
        GenreNormalizer.Create("xx", null, false).Should().BeNull();
    }

    [Fact]
    public void BuiltInTable_HasNoNameListedForTwoGenres()
    {
        // The table is built in a static initializer that throws on a clash; touching it is enough.
        var normalizer = GenreNormalizer.Create("en", null, false)!;
        normalizer.Normalize("Drama").Should().Equal("Drama");
    }

    #endregion

    #region Mapping

    [Theory]
    [InlineData("Comédie")]
    [InlineData("Komödie")]
    [InlineData("Comédia")]
    [InlineData("Commedia")]
    [InlineData("Komedi")]
    [InlineData("Κωμωδία")]
    [InlineData("Komedie")]
    [InlineData("comedy")]
    public void Normalize_English_MapsVariantsToOneName(string variant)
    {
        GenreNormalizer.Create("en", null, false)!.Normalize(variant).Should().Equal("Comedy");
    }

    [Theory]
    [InlineData("Comedy", "Komedie")]
    [InlineData("Azione", "Actie")]
    [InlineData("Ação", "Actie")]
    [InlineData("Avventura", "Avontuur")]
    [InlineData("Belgesel", "Documentaire")]
    [InlineData("Science Fiction", "Sciencefiction")]
    [InlineData("Ficção científica", "Sciencefiction")]
    [InlineData("TV Movie", "TV Film")]
    [InlineData("Cinema TV", "TV Film")]
    [InlineData("Téléfilm", "TV Film")]
    [InlineData("Τρόμου", "Horror")]
    [InlineData("Bilim Kurgu & Fantazi", "Sci-Fi & Fantasy")]
    [InlineData("Aksiyon & Macera", "Action & Adventure")]
    [InlineData("Sports", "Sport")]
    public void Normalize_Dutch_UsesTmdbDutchNames(string variant, string expected)
    {
        GenreNormalizer.Create("nl", null, false)!.Normalize(variant).Should().Equal(expected);
    }

    [Theory]
    [InlineData("  COMÉDIE  ")]
    [InlineData("comedie")]
    [InlineData("Comédie")]
    [InlineData("comédie\t")]
    public void Normalize_IgnoresCaseAccentsAndWhitespace(string variant)
    {
        GenreNormalizer.Create("en", null, false)!.Normalize(variant).Should().Equal("Comedy");
    }

    [Theory]
    [InlineData("Sci-Fi")]
    [InlineData("sci fi")]
    [InlineData("SciFi")]
    [InlineData("Science-Fiction")]
    public void Normalize_IgnoresSpacesAndPunctuationInsideNames(string variant)
    {
        GenreNormalizer.Create("en", null, false)!.Normalize(variant).Should().Equal("Science Fiction");
    }

    [Fact]
    public void Normalize_GreekFinalSigma_MatchesEitherForm()
    {
        GenreNormalizer.Fold("Φαντασίας").Should().Be(GenreNormalizer.Fold("ΦΑΝΤΑΣΙΑΣ"));
    }

    [Fact]
    public void Normalize_UnknownGenre_IsKeptAsWritten()
    {
        GenreNormalizer.Create("en", null, false)!.Normalize("Mockumentary").Should().Equal("Mockumentary");
    }

    [Fact]
    public void Normalize_SplitsOnCommas_KeepsOrder_DropsEmptyParts()
    {
        GenreNormalizer.Create("en", null, false)!
            .Normalize("Azione, Komödie,, Mockumentary ,")
            .Should().Equal("Action", "Comedy", "Mockumentary");
    }

    [Fact]
    public void Normalize_DoesNotSplitOnSpaces()
    {
        // "Science Fiction" and "TV Movie" are one genre each.
        GenreNormalizer.Create("en", null, false)!
            .Normalize("Science Fiction, TV Movie")
            .Should().Equal("Science Fiction", "TV Movie");
    }

    [Fact]
    public void Normalize_RemovesDuplicatesAfterMapping()
    {
        GenreNormalizer.Create("en", null, false)!
            .Normalize("Comedy, Komödie, comédie, Drama, Drame")
            .Should().Equal("Comedy", "Drama");
    }

    [Fact]
    public void Normalize_RemovesDuplicatesOfUnknownNamesThatDifferOnlyInCase()
    {
        GenreNormalizer.Create("en", null, false)!
            .Normalize("Mockumentary, mockumentary")
            .Should().Equal("Mockumentary");
    }

    [Theory]
    [InlineData("Komödie / Drame", "Comedy,Drama")]
    [InlineData("Komödie/Drame", "Comedy,Drama")]
    [InlineData("/ Komödie // Mockumentary /", "Comedy,Mockumentary")]
    [InlineData("Azione, Komödie / Drame, Krimi", "Action,Comedy,Drama,Crime")]
    [InlineData("Comedy / Drama, Komödie / Krimi", "Comedy,Drama,Crime")]
    public void Normalize_SplitsOnSlashes_LikeJellyfin(string genre, string expected)
    {
        GenreNormalizer.Create("en", null, false)!.Normalize(genre).Should().Equal(expected.Split(','));
    }

    [Theory]
    [InlineData("Action / Adventure", "Action,Adventure")]
    [InlineData("War / Politics", "War,Politics")]
    [InlineData("Action & Adventure", "Action & Adventure")]
    public void Normalize_ASlashSeparates_WhereOtherPunctuationIsIgnored(string genre, string expected)
    {
        // Without its punctuation "Action / Adventure" looks like TMDb's "Action & Adventure", but
        // Jellyfin reads it as two genres.
        GenreNormalizer.Create("en", null, false)!.Normalize(genre).Should().Equal(expected.Split(','));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" , ,")]
    [InlineData(" / , /")]
    public void Normalize_NothingUsable_ReturnsEmpty(string? genre)
    {
        GenreNormalizer.Create("en", null, false)!.Normalize(genre).Should().BeEmpty();
    }

    #endregion

    #region Custom mappings

    [Fact]
    public void CustomMappings_ApplyBeforeTheTable()
    {
        var normalizer = GenreNormalizer.Create("en", "Komödie = Stand-up\n", false)!;
        normalizer.Normalize("Komödie, Comédie").Should().Equal("Stand-up", "Comedy");
    }

    [Fact]
    public void CustomMappings_WorkWithoutALanguage()
    {
        var normalizer = GenreNormalizer.Create(null, "Mocku-mentary=Comedy", false)!;
        normalizer.Normalize("MOCKUMENTARY, Komödie").Should().Equal("Comedy", "Komödie");
    }

    [Fact]
    public void CustomMappings_EmptyTargetDropsTheGenre()
    {
        var normalizer = GenreNormalizer.Create("en", "Unwanted=\n", false)!;
        normalizer.Normalize("Unwanted, Drama").Should().Equal("Drama");
    }

    [Fact]
    public void CustomMappings_TargetCanListSeveralGenres()
    {
        var normalizer = GenreNormalizer.Create("en", "Dramedy=Comedy, Drama", false)!;
        normalizer.Normalize("Dramedy, Drama").Should().Equal("Comedy", "Drama");
    }

    [Fact]
    public void CustomMappings_ApplyToTheTablesOutputToo()
    {
        // Otherwise applying the rules to their own output would change it again.
        GenreNormalizer.Create("nl", "Komedie=Cabaret", false)!.Normalize("Comedy").Should().Equal("Cabaret");
    }

    [Fact]
    public void CustomMappings_TargetsAreNotMappedAgain()
    {
        GenreNormalizer.Create(null, "A1=B1\nB1=C1", false)!.Normalize("A1").Should().Equal("B1");
    }

    [Fact]
    public void CustomMappings_CanKeepANameTheTableWouldReplace()
    {
        var normalizer = GenreNormalizer.Create("nl", "Komedie=Comedy", false)!;
        normalizer.Normalize("Komedie").Should().Equal("Comedy");
        normalizer.Normalize("Comédie").Should().Equal("Comedy");
        normalizer.Normalize("Comedy").Should().Equal("Comedy");
    }

    [Fact]
    public void CustomMappings_ANameMappedToItselfIsKept()
    {
        var normalizer = GenreNormalizer.Create("nl", "Comedy=Comedy", false)!;
        normalizer.Normalize("Comedy").Should().Equal("Comedy");
        normalizer.Normalize("Komedie").Should().Equal("Komedie");
    }

    [Fact]
    public void CustomMappings_ATargetTheTableKnowsIsWrittenInTheLanguage()
    {
        var normalizer = GenreNormalizer.Create("nl", "Mockumentary=Comedy", false)!;
        normalizer.Normalize("Mockumentary").Should().Equal("Komedie");
        normalizer.Normalize("Komedie").Should().Equal("Komedie");
    }

    [Fact]
    public void CustomMappings_ATargetWithAMappingToAnotherName_IsStillWrittenInTheLanguage()
    {
        // Only a name mapped to itself is kept as written. Comedy=Cabaret renames the word
        // Comedy, it does not keep Comedy, so a mapping to Comedy still writes Komedie.
        var normalizer = GenreNormalizer.Create("nl", "Mockumentary=Comedy\nComedy=Cabaret", false)!;
        normalizer.Normalize("Mockumentary").Should().Equal("Komedie");
        normalizer.Normalize("Komedie").Should().Equal("Komedie");
        normalizer.Normalize("Comedy").Should().Equal("Cabaret");
    }

    [Fact]
    public void CustomMappings_ATargetMappedToItself_IsWrittenAsThatMappingSpellsIt()
    {
        var normalizer = GenreNormalizer.Create("nl", "Mockumentary=Comedy\nCOMEDY=comedy", false)!;
        normalizer.Normalize("Mockumentary").Should().Equal("comedy");
        normalizer.Normalize("comedy").Should().Equal("comedy");
    }

    [Fact]
    public void CustomMappings_WithoutALanguage_ATargetMappedToItselfIsWrittenAsThatMappingSpellsIt()
    {
        var normalizer = GenreNormalizer.Create(null, "Mockumentary=Comedy\nCOMEDY=comedy", false)!;
        normalizer.Normalize("Mockumentary").Should().Equal("comedy");
    }

    [Fact]
    public void CustomMappings_ATargetWhoseTableNameIsMapped_FollowsThatMapping()
    {
        // Mockumentary=Comedy means "the genre Comedy", and Komedie=Cabaret says how that genre is
        // written in Dutch, the same as for a provider's Comedy.
        var normalizer = GenreNormalizer.Create("nl", "Mockumentary=Comedy\nKomedie=Cabaret", false)!;
        normalizer.Normalize("Mockumentary").Should().Equal("Cabaret");
        normalizer.Normalize("Comedy").Should().Equal("Cabaret");
    }

    [Theory]
    [InlineData("nl", "Mockumentary=Comedy\nKomedie=Cabaret")]
    [InlineData("nl", "Mockumentary=Comedy\nComedy=Cabaret")]
    [InlineData("nl", "Mockumentary=Comedy\nComedy=Comedy")]
    [InlineData("nl", "Mockumentary=Comédie\nKomedie=Comedy")]
    [InlineData("nl", "Komedie=Comedy")]
    [InlineData("en", "Mockumentary=Comedy\nComedy=Cabaret")]
    [InlineData("en", "Mockumentary=Komödie\nComedy=Komödie")]
    public void Normalize_OutputMapsToItself_WithMappingsThatMeetTheTable(string language, string mappings)
    {
        var normalizer = GenreNormalizer.Create(language, mappings, false)!;
        foreach (var genre in new[] { "Mockumentary", "Comedy", "Komedie", "Comédie", "Komödie" })
        {
            var first = normalizer.Normalize(genre);
            normalizer.Normalize(string.Join(",", first)).Should().Equal(first, $"{genre} gave {string.Join(",", first)}");
        }
    }

    [Theory]
    [InlineData("en", "Comédie, Azione, Mockumentary, Sci fi, Kinder")]
    [InlineData("nl", "Comédie, Azione, Mockumentary, Sci fi, Kinder")]
    public void Normalize_OutputMapsToItself(string language, string genre)
    {
        var normalizer = GenreNormalizer.Create(language, "Mockumentary=Comedy, Documentary\nUnwanted=", false)!;
        var first = normalizer.Normalize(genre);
        normalizer.Normalize(string.Join(",", first)).Should().Equal(first);
    }

    [Fact]
    public void CustomMappings_ApplyToEachPartBetweenSlashes()
    {
        GenreNormalizer.Create("en", "Mockumentary=Comedy\nUnwanted=", false)!
            .Normalize("Mockumentary / Unwanted / Krimi")
            .Should().Equal("Comedy", "Crime");
    }

    [Theory]
    [InlineData("Comedy / Drama", "Dramedy")]
    [InlineData("comedy/drama", "Dramedy")]
    [InlineData("Krimi, Comedy / Drama", "Crime,Dramedy")]
    [InlineData("Comedy / Drama / Krimi", "Comedy,Drama,Crime")]
    [InlineData("Drama / Comedy", "Drama,Comedy")]
    [InlineData("Comedy, Drama", "Comedy,Drama")]
    [InlineData("Comedy Drama", "Comedy Drama")]
    public void CustomMappings_ANameWithASlash_MatchesTheWholeFieldOnly(string genre, string expected)
    {
        GenreNormalizer.Create("en", "Comedy / Drama=Dramedy", false)!.Normalize(genre).Should().Equal(expected.Split(','));
    }

    [Fact]
    public void CustomMappings_ANameWithASlash_CanDropTheWholeField()
    {
        GenreNormalizer.Create("en", "Comedy / Drama=", false)!.Normalize("Comedy / Drama, Krimi").Should().Equal("Crime");
    }

    [Fact]
    public void CustomMappings_ANameWithoutASlash_DoesNotMatchAFieldWithOne()
    {
        GenreNormalizer.Create("en", "Action & Adventure=Blockbuster", false)!
            .Normalize("Action / Adventure")
            .Should().Equal("Action", "Adventure");
    }

    [Theory]
    [InlineData(null, "Comédie,Drama")]
    [InlineData("en", "Comedy,Drama")]
    public void CustomMappings_ATargetWithASlash_IsSeveralGenres(string? language, string expected)
    {
        GenreNormalizer.Create(language, "Dramedy=Comédie / Drama", false)!.Normalize("Dramedy").Should().Equal(expected.Split(','));
    }

    [Theory]
    [InlineData("Dramedy=Comedy / Drama")]
    [InlineData("Comedy / Drama=Dramedy")]
    [InlineData("Comedy / Drama=Comedy / Drama")]
    [InlineData("Comedy / Drama=Comedy Drama")]
    [InlineData("Comedy / Drama=Dramedy\nDramedy=Comedy / Drama\nMockumentary=Comedy / Unknown")]
    public void Normalize_WithSlashes_OutputHasNoneAndMapsToItself(string mappings)
    {
        foreach (var language in new[] { null, "en", "nl" })
        {
            var normalizer = GenreNormalizer.Create(language, mappings, false)!;
            foreach (var genre in new[] { "Comedy / Drama", "Drama / Comédie / Unknown", "Mockumentary / Krimi", "Action / Adventure" })
            {
                var first = normalizer.Normalize(genre);
                first.Should().NotContain(name => name.Contains('/'));
                if (!mappings.Contains('\n'))
                {
                    normalizer.Normalize(string.Join(",", first)).Should().Equal(first);
                }
            }
        }
    }

    [Fact]
    public void SymbolOnlyNames_AreKeptAndCanBeMapped()
    {
        GenreNormalizer.Create("en", "Favorites=\u2b50\n\u2605=Drama", false)!
            .Normalize("Favorites, \u2605, \u266b, \u266b")
            .Should().Equal("\u2b50", "Drama", "\u266b");
    }

    [Fact]
    public void CustomMappings_IgnoreCommentsAndLinesWithoutEquals_LaterLineWins()
    {
        var map = GenreNormalizer.ParseCustomMappings("# a=b\r\nno equals\n=Orphan\nX=First\nx=Second\r\n");
        map.Keys.Should().BeEquivalentTo(new[] { "x" });
        map["x"].Should().Equal("Second");
    }

    #endregion

    #region Leave genres to Jellyfin when a TMDb id is known

    [Fact]
    public void GenresFor_OmitOn_WithTmdbId_ReturnsNothing()
    {
        GenreNormalizer.Create(null, null, true)!.GenresFor("Drama, Comedy", 603).Should().BeEmpty();
    }

    [Fact]
    public void GenresFor_OmitOn_WithoutTmdbId_KeepsGenres()
    {
        GenreNormalizer.Create("en", null, true)!.GenresFor("Drama, Komödie", null).Should().Equal("Drama", "Comedy");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void GenresFor_OmitOn_WithUnusableTmdbId_KeepsGenres(int tmdbId)
    {
        // Some providers send 0 for "no TMDb id"; Jellyfin cannot look that up, so the
        // provider's genres are the only ones the item would get.
        GenreNormalizer.Create("en", null, true)!.GenresFor("Drama, Komödie", tmdbId).Should().Equal("Drama", "Comedy");
    }

    [Fact]
    public void GenresFor_OmitOff_WithTmdbId_KeepsGenres()
    {
        GenreNormalizer.Create("en", null, false)!.GenresFor("Komödie", 603).Should().Equal("Comedy");
    }

    #endregion

    #region NFO output

    [Fact]
    public async Task MovieNfo_WithoutSettings_IsUnchanged()
    {
        var withNull = Path.Combine(_tempDirectory, "a.nfo");
        var withoutArg = Path.Combine(_tempDirectory, "b.nfo");

        await NfoWriter.WriteMovieNfoAsync(withNull, "Movie", null, null, null, 603, 2001, CancellationToken.None, genre: "Komödie, Comedy,  ,Drama", genres: null);
        await NfoWriter.WriteMovieNfoAsync(withoutArg, "Movie", null, null, null, 603, 2001, CancellationToken.None, genre: "Komödie, Comedy,  ,Drama");

        var text = await File.ReadAllTextAsync(withNull);
        text.Should().Be(await File.ReadAllTextAsync(withoutArg));
        Genres(text).Should().Equal("Komödie", "Comedy", "Drama");
    }

    [Fact]
    public async Task Nfo_WithoutSettings_KeepsAFieldWithSlashesAsSent()
    {
        var movie = Path.Combine(_tempDirectory, "movie.nfo");
        var show = Path.Combine(_tempDirectory, "tvshow.nfo");

        await NfoWriter.WriteMovieNfoAsync(movie, "Movie", null, null, null, null, null, CancellationToken.None, genre: "Komödie / Drama, Krimi", genres: null);
        await NfoWriter.WriteShowNfoAsync(show, "Show", null, null, CancellationToken.None, genre: "Komödie / Drama, Krimi", genres: null);

        Genres(await File.ReadAllTextAsync(movie)).Should().Equal("Komödie / Drama", "Krimi");
        Genres(await File.ReadAllTextAsync(show)).Should().Equal("Komödie / Drama", "Krimi");
    }

    [Fact]
    public async Task MovieNfo_WithLanguage_WritesMappedGenres()
    {
        var path = Path.Combine(_tempDirectory, "movie.nfo");
        var normalizer = GenreNormalizer.Create("en", null, false);

        await NfoWriter.WriteMovieNfoAsync(path, "Movie", null, null, null, 603, null, CancellationToken.None, genre: "Komödie, Comedy, Azione", genres: normalizer);

        Genres(await File.ReadAllTextAsync(path)).Should().Equal("Comedy", "Action");
    }

    [Fact]
    public async Task MovieNfo_OmitOn_WithTmdbId_HasNoGenreButKeepsTheId()
    {
        var path = Path.Combine(_tempDirectory, "movie.nfo");
        var normalizer = GenreNormalizer.Create(null, null, true);

        var written = await NfoWriter.WriteMovieNfoAsync(path, "Movie", null, null, null, 603, null, CancellationToken.None, genre: "Drama", genres: normalizer);

        written.Should().BeTrue();
        var doc = XDocument.Parse(await File.ReadAllTextAsync(path));
        doc.Root!.Elements("genre").Should().BeEmpty();
        doc.Root!.Element("uniqueid")!.Value.Should().Be("603");
    }

    [Fact]
    public async Task MovieNfo_OmitOn_WithoutTmdbId_KeepsGenres()
    {
        var path = Path.Combine(_tempDirectory, "movie.nfo");
        var normalizer = GenreNormalizer.Create("en", null, true);

        await NfoWriter.WriteMovieNfoAsync(path, "Movie", null, null, null, null, null, CancellationToken.None, genre: "Komödie", genres: normalizer);

        Genres(await File.ReadAllTextAsync(path)).Should().Equal("Comedy");
    }

    [Fact]
    public async Task MovieNfo_OnlyMetadataWasADroppedGenre_WritesNoFile()
    {
        var path = Path.Combine(_tempDirectory, "movie.nfo");
        var normalizer = GenreNormalizer.Create(null, "Unwanted=", false);

        var written = await NfoWriter.WriteMovieNfoAsync(path, "Movie", null, null, null, null, null, CancellationToken.None, genre: "Unwanted", genres: normalizer);

        written.Should().BeFalse();
        File.Exists(path).Should().BeFalse();
    }

    [Fact]
    public async Task ShowNfo_OmitOn_WithTmdbId_HasNoGenre()
    {
        var path = Path.Combine(_tempDirectory, "tvshow.nfo");
        var normalizer = GenreNormalizer.Create("en", null, true);

        await NfoWriter.WriteShowNfoAsync(path, "Show", 1399, null, CancellationToken.None, genre: "Drama, Komödie", genres: normalizer);

        Genres(await File.ReadAllTextAsync(path)).Should().BeEmpty();
    }

    [Fact]
    public async Task ShowNfo_OmitOn_OnlyTvdbId_KeepsMappedGenres()
    {
        // The setting is about TMDb: a TVDb id alone does not let Jellyfin's TMDb provider in.
        var path = Path.Combine(_tempDirectory, "tvshow.nfo");
        var normalizer = GenreNormalizer.Create("nl", null, true);

        await NfoWriter.WriteShowNfoAsync(path, "Show", null, 81189, CancellationToken.None, genre: "Drama, Comedy, Sci-Fi & Fantasy", genres: normalizer);

        Genres(await File.ReadAllTextAsync(path)).Should().Equal("Drama", "Komedie", "Sci-Fi & Fantasy");
    }

    [Fact]
    public async Task ShowNfo_WithoutSettings_IsUnchanged()
    {
        var withNull = Path.Combine(_tempDirectory, "a.nfo");
        var withoutArg = Path.Combine(_tempDirectory, "b.nfo");

        await NfoWriter.WriteShowNfoAsync(withNull, "Show", 1399, null, CancellationToken.None, genre: "Komödie, Drama", genres: null);
        await NfoWriter.WriteShowNfoAsync(withoutArg, "Show", 1399, null, CancellationToken.None, genre: "Komödie, Drama");

        var text = await File.ReadAllTextAsync(withNull);
        text.Should().Be(await File.ReadAllTextAsync(withoutArg));
        Genres(text).Should().Equal("Komödie", "Drama");
    }

    #endregion

    private static string[] Genres(string nfo)
        => XDocument.Parse(nfo).Root!.Elements("genre").Select(e => e.Value).ToArray();
}
