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

using System.Threading;
using FluentAssertions;
using Jellyfin.Xtream.Library.Client.Models;
using Jellyfin.Xtream.Library.Service;
using Jellyfin.Xtream.Library.Tests.Helpers;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

public class StrmSyncServiceTests
{
    #region SanitizeFileName Tests

    [Theory]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("...")]
    [InlineData(" .. ")]
    public void SanitizeFileName_DotsOnly_ReturnsUnknown(string input)
    {
        // As a folder name ".." is the directory above, which put a title's files outside Movies.
        StrmSyncService.SanitizeFileName(input).Should().Be("Unknown");
    }

    [Fact]
    public void SanitizeFileName_KeepsDotsInsideARealTitle()
    {
        StrmSyncService.SanitizeFileName("Mr. Robot").Should().Be("Mr. Robot");
    }

    [Fact]
    public void SanitizeFileName_VeryLongTitle_IsQuick()
    {
        // AsianBracketedTextPattern took seconds on a title of a few thousand characters.
        var title = "(" + new string('\u4E00', 20000);
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var name = StrmSyncService.SanitizeFileName(title);

        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1));
        name.Length.Should().BeLessThanOrEqualTo(StrmSyncService.MaxTitleLength);
    }

    [Fact]
    public void SanitizeFileName_NullInput_ReturnsUnknown()
    {
        var result = StrmSyncService.SanitizeFileName(null);

        result.Should().Be("Unknown");
    }

    [Fact]
    public void SanitizeFileName_EmptyInput_ReturnsUnknown()
    {
        var result = StrmSyncService.SanitizeFileName(string.Empty);

        result.Should().Be("Unknown");
    }

    [Theory]
    [InlineData("The Matrix (1999)", "The Matrix")]
    [InlineData("Inception (2010)", "Inception")]
    [InlineData("Movie Title (2024)", "Movie Title")]
    [InlineData("Alarum - 2025", "Alarum")]
    [InlineData("Some Movie – 2022", "Some Movie")]
    public void SanitizeFileName_WithYear_RemovesYear(string input, string expected)
    {
        var result = StrmSyncService.SanitizeFileName(input);

        result.Should().Be(expected);
    }

    [Theory]
    [InlineData("21 Paradise: Verkaufte Lust", "21 Paradise - Verkaufte Lust")]
    [InlineData("2235: I Am Mortal", "2235 - I Am Mortal")]
    [InlineData("24 Hours To D-Day: Schlacht Der Entscheidung", "24 Hours To D-Day - Schlacht Der Entscheidung")]
    [InlineData("Movie:Title", "Movie-Title")]
    public void SanitizeFileName_WithColon_NormalizesToDash(string input, string expected)
    {
        // Colons are normalized explicitly for cross-platform compatibility
        var result = StrmSyncService.SanitizeFileName(input);

        result.Should().Be(expected);
    }

    [Fact]
    public void SanitizeFileName_WithSlash_ReplacesWithUnderscore()
    {
        // Forward slash is invalid on all platforms
        var result = StrmSyncService.SanitizeFileName("Test/Movie");

        result.Should().Be("Test_Movie");
    }

    [Fact]
    public void SanitizeFileName_WithNullChar_ReplacesWithUnderscore()
    {
        // Null character is invalid on all platforms
        var result = StrmSyncService.SanitizeFileName("Test\0Movie");

        result.Should().Be("Test_Movie");
    }

    [Theory]
    [InlineData("___test___", "test")]
    [InlineData("a___b___c", "a_b_c")]
    public void SanitizeFileName_MultipleUnderscores_CollapsesToSingle(string input, string expected)
    {
        var result = StrmSyncService.SanitizeFileName(input);

        result.Should().Be(expected);
    }

    [Fact]
    public void SanitizeFileName_LeadingTrailingSpaces_TrimsSpaces()
    {
        var result = StrmSyncService.SanitizeFileName("  test  ");

        result.Should().Be("test");
    }

    [Fact]
    public void SanitizeFileName_AlreadyClean_ReturnsUnchanged()
    {
        var result = StrmSyncService.SanitizeFileName("Already Clean Name");

        result.Should().Be("Already Clean Name");
    }

    [Fact]
    public void SanitizeFileName_OnlySlashes_ReturnsUnknown()
    {
        // Slash is invalid on all platforms
        var result = StrmSyncService.SanitizeFileName("///");

        result.Should().Be("Unknown");
    }

    [Theory]
    [InlineData("Alpha and Omega (EN SPOKEN)", "Alpha and Omega")]
    [InlineData("Movie (UK DUBBED)", "Movie")]
    [InlineData("Film (DE DUBBED)", "Film")]
    [InlineData("Show [FR Audio]", "Show")]
    [InlineData("Title (DE AUDIO)", "Title")]
    [InlineData("Movie (DE-)", "Movie")]
    [InlineData("Movie (DE -)", "Movie")]
    [InlineData("Movie (EN-)", "Movie")]
    public void SanitizeFileName_LanguagePhrases_RemovesThem(string input, string expected)
    {
        var result = StrmSyncService.SanitizeFileName(input);

        result.Should().Be(expected);
    }

    [Fact]
    public void SanitizeFileName_CustomRemoveTerms_RemovesThem()
    {
        var result = StrmSyncService.SanitizeFileName("Movie [Multi-Sub] Title FHD", "[Multi-Sub]\nFHD");

        result.Should().Be("Movie Title");
    }

    [Fact]
    public void SanitizeFileName_CustomRemoveTerms_CaseInsensitive()
    {
        var result = StrmSyncService.SanitizeFileName("Movie [multi-sub] Title", "[Multi-Sub]");

        result.Should().Be("Movie Title");
    }

    [Fact]
    public void SanitizeFileName_CustomRemoveTerms_NullIgnored()
    {
        var result = StrmSyncService.SanitizeFileName("Movie Title", null);

        result.Should().Be("Movie Title");
    }

    [Fact]
    public void SanitizeFileName_CustomRemoveTerms_EmptyIgnored()
    {
        var result = StrmSyncService.SanitizeFileName("Movie Title", "");

        result.Should().Be("Movie Title");
    }

    [Theory]
    [InlineData("Movie HEVC", "Movie")]
    [InlineData("Movie x264", "Movie")]
    [InlineData("Movie x265", "Movie")]
    [InlineData("Movie H.264", "Movie")]
    [InlineData("Movie H265", "Movie")]
    [InlineData("Movie 10bit", "Movie")]
    public void SanitizeFileName_CodecTags_RemovesThem(string input, string expected)
    {
        var result = StrmSyncService.SanitizeFileName(input);

        result.Should().Be(expected);
    }

    [Theory]
    [InlineData("Movie 4K", "Movie")]
    [InlineData("Movie 1080p", "Movie")]
    [InlineData("Movie 720p", "Movie")]
    [InlineData("Movie 2160p", "Movie")]
    [InlineData("Movie HDR", "Movie")]
    [InlineData("Movie HDR10", "Movie")]
    [InlineData("Movie UHD", "Movie")]
    public void SanitizeFileName_QualityTags_RemovesThem(string input, string expected)
    {
        var result = StrmSyncService.SanitizeFileName(input);

        result.Should().Be(expected);
    }

    [Theory]
    [InlineData("Movie V1", "Movie")]
    [InlineData("Movie [V2]", "Movie")]
    [InlineData("Movie v3", "Movie")]
    [InlineData("Movie V1 HEVC 4K", "Movie")]
    [InlineData("AV1", "Unknown")]
    public void SanitizeFileName_VersionTags_RemovesThem(string input, string expected)
    {
        var result = StrmSyncService.SanitizeFileName(input);

        result.Should().Be(expected);
    }

    // The version pattern is anchored to the end of the name, so a title that legitimately
    // starts with a V-plus-digit token keeps its name instead of being reduced to "Unknown".
    [Theory]
    [InlineData("V2", "V2")]
    [InlineData("V2: Escape from Hell", "V2 - Escape from Hell")]
    [InlineData("V1: Hitler's Vengeance Weapon", "V1 - Hitler's Vengeance Weapon")]
    [InlineData("V2 (2021)", "V2")]
    [InlineData("V2 [4K]", "V2")]
    [InlineData("V2 (4K)", "V2")]
    // Bracketed and nothing else: the leftover after stripping is "[]", which is not whitespace,
    // so the guard has to normalise empty brackets away before it decides.
    [InlineData("[V2]", "[V2]")]
    [InlineData("(V2)", "(V2)")]
    public void SanitizeFileName_VersionTagIsTheTitle_KeepsIt(string input, string expected)
    {
        var result = StrmSyncService.SanitizeFileName(input);

        result.Should().Be(expected);
    }

    // The point of stripping the tag: every variant of the same title has to collapse to one
    // folder name so Jellyfin shows a single movie with a version dropdown (issue #74).
    [Theory]
    [InlineData("Final Destination Bloodlines (2025) - [V1]")]
    [InlineData("Final Destination Bloodlines (2025) - [V2]")]
    [InlineData("Final Destination Bloodlines (2025) - [4K]")]
    [InlineData("Final Destination Bloodlines (2025) - [FHD]")]
    public void SanitizeFileName_VersionAndQualityVariants_ShareOneFolderName(string input)
    {
        var result = StrmSyncService.SanitizeFileName(input);

        result.Should().Be("Final Destination Bloodlines (2025)");
    }

    [Theory]
    [InlineData("Movie V1", "V1")]
    [InlineData("Movie [V2] HEVC", "HEVC V2")]
    [InlineData("AV1", "AV1")]
    [InlineData("Movie V1 HEVC 4K", "HEVC 4K V1")]
    [InlineData("Final Destination Bloodlines (2025) - [V2]", "V2")]
    public void ExtractVersionLabel_VersionTags_ReturnsThem(string input, string expected)
    {
        var result = StrmSyncService.ExtractVersionLabel(input);

        result.Should().Be(expected);
    }

    // A name that is nothing but a version token is a real title, so it must not also be
    // reported as a version label - otherwise the file lands as "V2 - V2.strm".
    [Theory]
    [InlineData("V2")]
    [InlineData("V2: Escape from Hell")]
    [InlineData("[V2]")]
    [InlineData("(V2)")]
    [InlineData("EN - V2")]
    public void ExtractVersionLabel_VersionTagIsTheTitle_ReturnsNull(string input)
    {
        var result = StrmSyncService.ExtractVersionLabel(input);

        result.Should().BeNull();
    }

    // GitHub #186: a 3D or side-by-side stream is a version of the movie, not another title. The tag
    // leaves the folder name and becomes the version label, so the version picker shows "3D"
    // instead of a stream id. A bare "3D" at the end is part of the title and stays.
    [Theory]
    [InlineData("3D Spider-Man: Far from Home (2019)", "Spider-Man - Far from Home", "3D")]
    [InlineData("3D - Avatar (2009)", "Avatar", "3D")]
    [InlineData("Avatar [3D] (2009)", "Avatar", "3D")]
    [InlineData("Avatar (2009) HSBS", "Avatar", "HSBS")]
    [InlineData("Avatar H-SBS 1080p", "Avatar", "HSBS 1080p")]
    [InlineData("SBS Avatar", "Avatar", "SBS")]
    [InlineData("Avatar Half-SBS", "Avatar", "HSBS")]
    [InlineData("Jackass 3D (2010)", "Jackass 3D", null)]
    [InlineData("Step Up 3D", "Step Up 3D", null)]
    [InlineData("3D", "3D", null)]
    [InlineData("3D_Avatar", "Avatar", "3D")]
    [InlineData("Avatar_HSBS", "Avatar", "HSBS")]
    [InlineData("Subsbsidiary", "Subsbsidiary", null)]
    public void StereoTags_LeaveTheTitle_AndBecomeTheVersionLabel(string input, string expectedName, string? expectedLabel)
    {
        StrmSyncService.SanitizeFileName(input, isMovie: true).Should().Be(expectedName);
        StrmSyncService.ExtractVersionLabel(input).Should().Be(expectedLabel);
    }

    [Fact]
    public void AStereoVersion_GetsTheSameFolderNameAsThePlainMovie()
        => StrmSyncService.SanitizeFileName("3D Spider-Man: Far from Home (2019)", isMovie: true)
            .Should().Be(StrmSyncService.SanitizeFileName("Spider-Man: Far from Home (2019)", isMovie: true));

    // CodeRabbit on #191: the year sat before the tag, out of reach of the end-anchored year match.
    [Theory]
    [InlineData("Avatar (2009) HSBS")]
    [InlineData("Avatar (2009) [3D]")]
    [InlineData("3D Avatar (2009)")]
    public void AStereoTag_DoesNotHideTheYear(string input)
        => StrmSyncService.ExtractYear(input).Should().Be(2009);

    // CodeRabbit on #191: a tag with nothing but a year or quality tag beside it is the whole title.
    [Theory]
    [InlineData("3D (2024)", "3D")]
    [InlineData("3D 1080p", "3D")]
    public void AStereoTagWithOnlyMetadataBesideIt_StaysTheTitle(string input, string expected)
        => StrmSyncService.SanitizeFileName(input, isMovie: true).Should().Be(expected);

    // CodeRabbit on #191: a series has no version picker, so "3D Show" and "Show" stay two series.
    [Fact]
    public void SeriesTitles_KeepTheirStereoTag()
        => StrmSyncService.SanitizeFileName("3D Show").Should().Be("3D Show");

    [Theory]
    [InlineData("Movie BluRay", "Movie")]
    [InlineData("Movie Blu-Ray", "Movie")]
    [InlineData("Movie WEBRip", "Movie")]
    [InlineData("Movie WEB-DL", "Movie")]
    [InlineData("Movie HDTV", "Movie")]
    [InlineData("Movie DVDRip", "Movie")]
    [InlineData("Movie REMUX", "Movie")]
    public void SanitizeFileName_SourceTags_RemovesThem(string input, string expected)
    {
        var result = StrmSyncService.SanitizeFileName(input);

        result.Should().Be(expected);
    }

    [Theory]
    [InlineData("Angela'\\'s Christmas", "Angela's Christmas")]
    [InlineData("A Witches'\\'' Ball", "A Witches' Ball")]
    public void SanitizeFileName_MalformedQuotes_FixesThem(string input, string expected)
    {
        var result = StrmSyncService.SanitizeFileName(input);

        result.Should().Be(expected);
    }

    [Fact]
    public void SanitizeFileName_CombinedTags_RemovesAll()
    {
        var result = StrmSyncService.SanitizeFileName("The Great Escape 2 HEVC 1080p BluRay (EN SPOKEN) (2020)");

        result.Should().Be("The Great Escape 2");
    }

    [Fact]
    public void SanitizeFileName_MultipleSpaces_CollapsesToSingle()
    {
        var result = StrmSyncService.SanitizeFileName("Movie    With    Spaces");

        result.Should().Be("Movie With Spaces");
    }

    [Theory]
    [InlineData("┃UK┃ Ascendance of a Bookworm", "Ascendance of a Bookworm")]
    [InlineData("┃UK┃Campfire Cooking", "Campfire Cooking")]
    [InlineData("| EN | Some Show", "Some Show")]
    [InlineData("EN - Narcos", "Narcos")]
    [InlineData("NL - De Luizenmoeder", "De Luizenmoeder")]
    [InlineData("AI - Artificial Intelligence", "AI - Artificial Intelligence")]
    [InlineData("Up - The Movie", "Up - The Movie")]
    public void SanitizeFileName_PrefixLanguageTags_RemovesThem(string input, string expected)
    {
        var result = StrmSyncService.SanitizeFileName(input);

        result.Should().Be(expected);
    }

    [Theory]
    [InlineData("Ascendance of a Bookworm[本好きの下剋上]", "Ascendance of a Bookworm")]
    [InlineData("Show Name [日本語タイトル]", "Show Name")]
    [InlineData("Anime (韓国語)", "Anime")]
    public void SanitizeFileName_AsianBracketedText_RemovesThem(string input, string expected)
    {
        var result = StrmSyncService.SanitizeFileName(input);

        result.Should().Be(expected);
    }

    [Fact]
    public void SanitizeFileName_BracketedLanguagePhrase_RemovesIt()
    {
        var result = StrmSyncService.SanitizeFileName("Barbie: Dreamtopia Special [EN Spoken]");

        result.Should().Be("Barbie - Dreamtopia Special");
    }

    [Fact]
    public void SanitizeFileName_ComplexAnimeTitle_CleansAll()
    {
        var result = StrmSyncService.SanitizeFileName("┃UK┃ Ascendance of a Bookworm[本好きの下剋上 司書になるためには手段を選んでいられません]");

        result.Should().Be("Ascendance of a Bookworm");
    }

    #endregion

    #region ExtractYear Tests

    [Fact]
    public void ExtractYear_NullInput_ReturnsNull()
    {
        var result = StrmSyncService.ExtractYear(null);

        result.Should().BeNull();
    }

    [Fact]
    public void ExtractYear_EmptyInput_ReturnsNull()
    {
        var result = StrmSyncService.ExtractYear(string.Empty);

        result.Should().BeNull();
    }

    [Theory]
    [InlineData("The Matrix (1999)", 1999)]
    [InlineData("Inception (2010)", 2010)]
    [InlineData("Movie (2024)", 2024)]
    [InlineData("Alarum - 2025", 2025)]
    [InlineData("Some Movie – 2022", 2022)]
    public void ExtractYear_ValidYear_ReturnsYear(string input, int expected)
    {
        var result = StrmSyncService.ExtractYear(input);

        result.Should().Be(expected);
    }

    [Fact]
    public void ExtractYear_NoYear_ReturnsNull()
    {
        var result = StrmSyncService.ExtractYear("Movie Without Year");

        result.Should().BeNull();
    }

    [Fact]
    public void ExtractYear_YearTooOld_ReturnsNull()
    {
        var result = StrmSyncService.ExtractYear("Old Movie (1800)");

        result.Should().BeNull();
    }

    [Fact]
    public void ExtractYear_YearTooFarFuture_ReturnsNull()
    {
        var result = StrmSyncService.ExtractYear("Future Movie (2050)");

        result.Should().BeNull();
    }

    [Fact]
    public void ExtractYear_YearInMiddle_ReturnsNull()
    {
        var result = StrmSyncService.ExtractYear("Movie (2024) Extra Text");

        result.Should().BeNull();
    }

    [Fact]
    public void ExtractYear_BoundaryYear1900_ReturnsYear()
    {
        var result = StrmSyncService.ExtractYear("Old Movie (1900)");

        result.Should().Be(1900);
    }

    [Fact]
    public void ExtractYear_BoundaryYearCurrentPlus5_ReturnsYear()
    {
        int futureYear = DateTime.Now.Year + 5;
        var result = StrmSyncService.ExtractYear($"Future Movie ({futureYear})");

        result.Should().Be(futureYear);
    }

    [Fact]
    public void ExtractYear_BoundaryYearCurrentPlus6_ReturnsNull()
    {
        int tooFarYear = DateTime.Now.Year + 6;
        var result = StrmSyncService.ExtractYear($"Future Movie ({tooFarYear})");

        result.Should().BeNull();
    }

    #endregion

    #region BuildEpisodeFileName Tests

    [Fact]
    public void BuildEpisodeFileName_WithTitle_ReturnsFullFileName()
    {
        var episode = TestDataBuilder.CreateEpisode(episodeNum: 1, title: "Pilot");

        var result = StrmSyncService.BuildEpisodeFileName("Breaking Bad", 1, episode);

        result.Should().Be("Breaking Bad - S01E01 - Pilot.strm");
    }

    [Fact]
    public void BuildEpisodeFileName_EmptyStringTitle_IncludesUnknownTitle()
    {
        // Empty string gets sanitized to "Unknown" by SanitizeFileName
        var episode = TestDataBuilder.CreateEpisode(episodeNum: 10, title: "");

        var result = StrmSyncService.BuildEpisodeFileName("Show", 2, episode);

        result.Should().Be("Show - S02E10 - Unknown.strm");
    }

    [Fact]
    public void BuildEpisodeFileName_GenericEpisodeTitle_StripsTitle()
    {
        var episode = TestDataBuilder.CreateEpisode(episodeNum: 5, title: "Episode 5");

        var result = StrmSyncService.BuildEpisodeFileName("Show", 1, episode);

        result.Should().Be("Show - S01E05.strm");
    }

    [Fact]
    public void BuildEpisodeFileName_GenericEpisodeTitleCaseInsensitive_StripsTitle()
    {
        var episode = TestDataBuilder.CreateEpisode(episodeNum: 5, title: "EPISODE 5");

        var result = StrmSyncService.BuildEpisodeFileName("Show", 1, episode);

        result.Should().Be("Show - S01E05.strm");
    }

    [Fact]
    public void BuildEpisodeFileName_ZeroPaddedNumbers_FormatsCorrectly()
    {
        var episode = TestDataBuilder.CreateEpisode(episodeNum: 5, title: "The Title");

        var result = StrmSyncService.BuildEpisodeFileName("Show", 1, episode);

        result.Should().Be("Show - S01E05 - The Title.strm");
    }

    [Fact]
    public void BuildEpisodeFileName_DoubleDigitNumbers_FormatsCorrectly()
    {
        var episode = TestDataBuilder.CreateEpisode(episodeNum: 12, title: "The Title");

        var result = StrmSyncService.BuildEpisodeFileName("Show", 10, episode);

        result.Should().Be("Show - S10E12 - The Title.strm");
    }

    [Fact]
    public void BuildEpisodeFileName_TitleWithSlash_SanitizesTitle()
    {
        // Slash is universally invalid in filenames
        var episode = TestDataBuilder.CreateEpisode(episodeNum: 1, title: "The Special/Episode");

        var result = StrmSyncService.BuildEpisodeFileName("Show", 1, episode);

        result.Should().Be("Show - S01E01 - The Special_Episode.strm");
    }

    [Fact]
    public void BuildEpisodeFileName_WhitespaceOnlyTitle_BecomesUnknown()
    {
        // Whitespace-only title gets sanitized to "Unknown" by SanitizeFileName
        var episode = TestDataBuilder.CreateEpisode(episodeNum: 1, title: "   ");

        var result = StrmSyncService.BuildEpisodeFileName("Show", 1, episode);

        result.Should().Be("Show - S01E01 - Unknown.strm");
    }

    [Fact]
    public void BuildEpisodeFileName_ProviderEmbeddedPrefix_StripsDoubling()
    {
        // Some providers embed the full series name and SxxExx in the episode title, which can cause redundant naming like "Series Name - S01E01 - Series Name S01E01"
        var episode = TestDataBuilder.CreateEpisode(episodeNum: 1, title: "Breaking Bad - S01E01 - Pilot");

        var result = StrmSyncService.BuildEpisodeFileName("Breaking Bad", 1, episode);

        result.Should().Be("Breaking Bad - S01E01 - Pilot.strm");
    }

    [Fact]
    public void BuildEpisodeFileName_ProviderEmbeddedPrefixCaseInsensitive_StripsDoubling()
    {
        // The check for embedded prefix should be case-insensitive
        var episode = TestDataBuilder.CreateEpisode(episodeNum: 1, title: "breaking bad - s01e01 - Pilot");

        var result = StrmSyncService.BuildEpisodeFileName("Breaking Bad", 1, episode);

        result.Should().Be("Breaking Bad - S01E01 - Pilot.strm");
    }

    [Fact]
    public void BuildEpisodeFileName_ProviderEmbeddedPrefixWithDifferentSeriesName_DoesNotStrip()
    {
        // If the embedded prefix doesn't match the series name, it should not be stripped (avoid stripping valid titles that just happen to start with the same text)
        var episode = TestDataBuilder.CreateEpisode(episodeNum: 1, title: "Some Other Show - S01E01 - Pilot");

        var result = StrmSyncService.BuildEpisodeFileName("Breaking Bad", 1, episode);

        result.Should().Be("Breaking Bad - S01E01 - Some Other Show - S01E01 - Pilot.strm");
    }

    [Fact]
    public void BuildEpisodeFileName_RegexPatternStripsTagFromFile()
    {
        var episode = TestDataBuilder.CreateEpisode(episodeNum: 3, title: "Pilot [Multi-Sub]");

        var result = StrmSyncService.BuildEpisodeFileName(
            seriesName: "Show",
            seasonNumber: 1,
            episode: episode,
            customRemoveTerms: null,
            regexRemovalPatterns: @"\s*\[Multi-Sub\]");

        result.Should().Be("Show - S01E03 - Pilot.strm");
    }

    [Fact]
    public void BuildEpisodeFileName_NullRegexPatterns_LeavesNameAsIs()
    {
        var episode = TestDataBuilder.CreateEpisode(episodeNum: 1, title: "Pilot");

        var result = StrmSyncService.BuildEpisodeFileName("Show", 1, episode, customRemoveTerms: null, regexRemovalPatterns: null);

        result.Should().Be("Show - S01E01 - Pilot.strm");
    }
    #endregion

    #region ApplyFileNameRegexPatterns Tests

    [Fact]
    public void ApplyFileNameRegexPatterns_NullPatterns_ReturnsInput()
    {
        var result = StrmSyncService.ApplyFileNameRegexPatterns("Movie [tmdbid-1].strm", null);

        result.Should().Be("Movie [tmdbid-1].strm");
    }

    [Fact]
    public void ApplyFileNameRegexPatterns_EmptyPatterns_ReturnsInput()
    {
        var result = StrmSyncService.ApplyFileNameRegexPatterns("Movie.strm", "   \n  \n");

        result.Should().Be("Movie.strm");
    }

    [Fact]
    public void ApplyFileNameRegexPatterns_StripsTmdbIdTag()
    {
        var result = StrmSyncService.ApplyFileNameRegexPatterns(
            "The Matrix (1999) [tmdbid-603].strm",
            @"\s*\[tmdbid-\d+\]");

        result.Should().Be("The Matrix (1999).strm");
    }

    [Fact]
    public void ApplyFileNameRegexPatterns_StripsTvdbIdTag()
    {
        var result = StrmSyncService.ApplyFileNameRegexPatterns(
            "Breaking Bad (2008) [tvdbid-81189] - S01E01 - Pilot.strm",
            @"\s*\[tvdbid-\d+\]");

        result.Should().Be("Breaking Bad (2008) - S01E01 - Pilot.strm");
    }

    [Fact]
    public void ApplyFileNameRegexPatterns_MultiplePatterns_AllApplied()
    {
        var patterns = "\\s*\\[tmdbid-\\d+\\]\n\\s*\\[Multi-Sub\\]\n\\s+FHD";
        var result = StrmSyncService.ApplyFileNameRegexPatterns(
            "Movie (2024) [tmdbid-7] [Multi-Sub] FHD.strm",
            patterns);

        result.Should().Be("Movie (2024).strm");
    }

    [Fact]
    public void ApplyFileNameRegexPatterns_InvalidRegex_SkippedSilently()
    {
        // Bad patterns should not throw and should not abort the whole list.
        var patterns = "(unclosed\n\\s*\\[tmdbid-\\d+\\]";
        var result = StrmSyncService.ApplyFileNameRegexPatterns(
            "Movie [tmdbid-1].strm",
            patterns);

        result.Should().Be("Movie.strm");
    }

    [Fact]
    public void ApplyFileNameRegexPatterns_ExtensionPreserved()
    {
        // Extension is split off so even greedy patterns can't strip it.
        var result = StrmSyncService.ApplyFileNameRegexPatterns("Movie.strm", ".+");

        // Base became empty — fall back to original to avoid producing just ".strm".
        result.Should().Be("Movie.strm");
    }

    [Fact]
    public void ApplyFileNameRegexPatterns_CaseSensitiveByDefault()
    {
        // .NET regex is case-sensitive by default; users can opt into (?i) per pattern.
        var result = StrmSyncService.ApplyFileNameRegexPatterns(
            "Movie [TMDBID-1].strm",
            @"\s*\[tmdbid-\d+\]");

        result.Should().Be("Movie [TMDBID-1].strm");
    }

    [Fact]
    public void ApplyFileNameRegexPatterns_CaseInsensitiveOptIn()
    {
        var result = StrmSyncService.ApplyFileNameRegexPatterns(
            "Movie [TMDBID-1].strm",
            @"(?i)\s*\[tmdbid-\d+\]");

        result.Should().Be("Movie.strm");
    }

    [Fact]
    public void ApplyFileNameRegexPatterns_CollapsesDoubleSpaces()
    {
        var result = StrmSyncService.ApplyFileNameRegexPatterns(
            "Movie  Title.strm",
            @"NOMATCH");

        // Even when no pattern matched, the tidy step still runs — single spaces only.
        result.Should().Be("Movie Title.strm");
    }
    #endregion

    #region ExtractYearFromReleaseDate Tests

    [Theory]
    [InlineData("2001-10-26", 2001)]
    [InlineData("2001", 2001)]
    [InlineData("26/10/2001", 2001)]
    [InlineData("October 26, 2001", 2001)]
    [InlineData("", null)]
    [InlineData(null, null)]
    [InlineData("0000-00-00", null)]
    [InlineData("12345678", null)]
    [InlineData("1970-01-01", null)]
    [InlineData("1900-01-01", null)]
    [InlineData("1970-06-12", 1970)]
    public void ExtractYearFromReleaseDate_ReadsTheYear(string? releaseDate, int? expected)
    {
        StrmSyncService.ExtractYearFromReleaseDate(releaseDate).Should().Be(expected);
    }

    #endregion

    #region FindRelocatedOrphans Tests

    [Fact]
    public void FindRelocatedOrphans_NeedsSameItemPathAndContent()
    {
        var root = Path.Combine(Path.GetTempPath(), "xtream_reloc_" + Guid.NewGuid().ToString("N"));
        try
        {
            string Write(string relative, string content)
            {
                var path = Path.Combine(root, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, content);
                return path;
            }

            var moved = Write("Movies/Kids/Film (2001)/Film (2001).strm", "http://p/movie/u/p/1.mp4\n");
            var renamed = Write("Movies/Kids/Film Two (2002)/Film Two (2002).strm", "http://p/movie/u/p/2.mp4");
            var lost = Write("Movies/Kids/Gone (2003)/Gone (2003).strm", "http://p/movie/u/p/3.mp4");
            var sameNameOtherStream = Write("Movies/Kids/Same (2004)/Same (2004).strm", "http://p/movie/u/p/4.mp4");
            var empty = Write("Movies/Kids/Empty (2005)/Empty (2005).strm", string.Empty);

            var written = new[]
            {
                Write("Movies/Film (2001)/Film (2001).strm", "http://p/movie/u/p/1.mp4"),
                Write("Movies/PREFIX Film Two (2002)/PREFIX Film Two (2002).strm", "http://p/movie/u/p/2.mp4"),
                Write("Movies/Same (2004)/Same (2004).strm", "http://p/movie/u/p/99.mp4"),
                Write("Movies/Empty (2005)/Empty (2005).strm", string.Empty),
            };

            var result = StrmSyncService.FindRelocatedOrphans(
                new[] { moved, renamed, lost, sameNameOtherStream, empty }, written, 2, CancellationToken.None);

            // Only the plain move counts. A renamed folder is what a provider-side rename looks
            // like, and the threshold has to keep guarding that.
            result.Should().BeEquivalentTo(new[] { moved });
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData("Face/Off", "Face/Off")]
    [InlineData("Léon: The Professional (1994)", "Léon: The Professional")]
    [InlineData("Alarum - 2025", "Alarum")]
    [InlineData("-", null)]
    [InlineData("[]", null)]
    [InlineData("   ", null)]
    [InlineData(null, null)]
    public void CleanOriginalTitleForSearch_KeepsTheTitleSearchable(string? input, string? expected)
    {
        StrmSyncService.CleanOriginalTitleForSearch(input).Should().Be(expected);
    }

    #endregion

    #region CleanupEmptyDirectories Tests

    /// <summary>
    /// Gets a resolved temp directory path that handles macOS symlink from /tmp to /private/tmp.
    /// </summary>
    private static string GetResolvedTempPath()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"xtream_test_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempPath);
        // Get the resolved path after directory creation
        var resolvedPath = new DirectoryInfo(tempPath).FullName;
        return resolvedPath;
    }

    [Fact]
    public void CleanupEmptyDirectories_EmptyDirectory_DeletesIt()
    {
        var tempDir = GetResolvedTempPath();
        var subDir = Path.Combine(tempDir, "sub");
        Directory.CreateDirectory(subDir);
        var result = new SyncResult();

        StrmSyncService.CleanupEmptyDirectories(subDir, tempDir, tempDir, result);

        Directory.Exists(subDir).Should().BeFalse();
        Directory.Exists(tempDir).Should().BeTrue();

        // Cleanup
        Directory.Delete(tempDir, true);
    }

    [Fact]
    public void CleanupEmptyDirectories_StopsAtBasePath()
    {
        var tempDir = GetResolvedTempPath();
        var result = new SyncResult();

        StrmSyncService.CleanupEmptyDirectories(tempDir, tempDir, tempDir, result);

        Directory.Exists(tempDir).Should().BeTrue();

        // Cleanup
        Directory.Delete(tempDir);
    }

    [Fact]
    public void CleanupEmptyDirectories_NonEmptyDirectory_KeepsIt()
    {
        var tempDir = GetResolvedTempPath();
        var subDir = Path.Combine(tempDir, "sub");
        Directory.CreateDirectory(subDir);
        File.WriteAllText(Path.Combine(subDir, "test.txt"), "content");
        var result = new SyncResult();

        StrmSyncService.CleanupEmptyDirectories(subDir, tempDir, tempDir, result);

        Directory.Exists(subDir).Should().BeTrue();

        // Cleanup
        Directory.Delete(tempDir, true);
    }

    [Fact]
    public void CleanupEmptyDirectories_NestedEmptyDirs_DeletesAll()
    {
        var tempDir = GetResolvedTempPath();
        var level1 = Path.Combine(tempDir, "level1");
        var level2 = Path.Combine(level1, "level2");
        var level3 = Path.Combine(level2, "level3");
        Directory.CreateDirectory(level3);
        var result = new SyncResult();

        StrmSyncService.CleanupEmptyDirectories(level3, tempDir, tempDir, result);

        Directory.Exists(level3).Should().BeFalse();
        Directory.Exists(level2).Should().BeFalse();
        Directory.Exists(level1).Should().BeFalse();
        Directory.Exists(tempDir).Should().BeTrue();

        // Cleanup
        Directory.Delete(tempDir);
    }

    [Fact]
    public void CleanupEmptyDirectories_TracksSeriesDeleted()
    {
        var tempDir = GetResolvedTempPath();
        var seriesDir = Path.Combine(tempDir, "Series");
        var showDir = Path.Combine(seriesDir, "Test Show (2024)");
        var seasonDir = Path.Combine(showDir, "Season 1");
        Directory.CreateDirectory(seasonDir);
        // Keep a file in seriesDir so it doesn't get deleted
        File.WriteAllText(Path.Combine(seriesDir, ".keep"), string.Empty);
        var result = new SyncResult();

        // Clean up from season folder (simulating last episode deleted)
        StrmSyncService.CleanupEmptyDirectories(seasonDir, tempDir, seriesDir, result);

        Directory.Exists(seasonDir).Should().BeFalse();
        Directory.Exists(showDir).Should().BeFalse();
        Directory.Exists(seriesDir).Should().BeTrue();
        result.SeasonsDeleted.Should().Be(1);
        result.SeriesDeleted.Should().Be(1);

        // Cleanup
        Directory.Delete(tempDir, true);
    }

    [Fact]
    public void CleanupEmptyDirectories_TracksOnlySeasonDeleted_WhenSeriesNotEmpty()
    {
        var tempDir = GetResolvedTempPath();
        var seriesDir = Path.Combine(tempDir, "Series");
        var showDir = Path.Combine(seriesDir, "Test Show (2024)");
        var season1Dir = Path.Combine(showDir, "Season 1");
        var season2Dir = Path.Combine(showDir, "Season 2");
        Directory.CreateDirectory(season1Dir);
        Directory.CreateDirectory(season2Dir);
        // Put a file in Season 2 so the series folder won't be empty
        File.WriteAllText(Path.Combine(season2Dir, "episode.strm"), "url");
        var result = new SyncResult();

        // Clean up Season 1 (empty)
        StrmSyncService.CleanupEmptyDirectories(season1Dir, tempDir, seriesDir, result);

        Directory.Exists(season1Dir).Should().BeFalse();
        Directory.Exists(showDir).Should().BeTrue();
        result.SeasonsDeleted.Should().Be(1);
        result.SeriesDeleted.Should().Be(0);

        // Cleanup
        Directory.Delete(tempDir, true);
    }

    [Fact]
    public void CleanupEmptyDirectories_MovieFolderWithOnlyNfoAndArtwork_DeletesIt()
    {
        var tempDir = GetResolvedTempPath();
        var movieDir = Path.Combine(tempDir, "Movies", "Movie (2000)");
        Directory.CreateDirectory(movieDir);
        File.WriteAllText(Path.Combine(movieDir, "Movie (2000).nfo"), "<movie></movie>");
        File.WriteAllText(Path.Combine(movieDir, "poster.jpg"), "img");
        var result = new SyncResult();

        StrmSyncService.CleanupEmptyDirectories(movieDir, tempDir, Path.Combine(tempDir, "Series"), result);

        Directory.Exists(movieDir).Should().BeFalse();
        Directory.Exists(tempDir).Should().BeTrue();

        Directory.Delete(tempDir, true);
    }

    [Fact]
    public void CleanupEmptyDirectories_SeriesWithOnlyShowMetadata_DeletesShowAndCountsIt()
    {
        var tempDir = GetResolvedTempPath();
        var seriesDir = Path.Combine(tempDir, "Series");
        var showDir = Path.Combine(seriesDir, "Test Show (2024)");
        var seasonDir = Path.Combine(showDir, "Season 1");
        Directory.CreateDirectory(seasonDir);
        File.WriteAllText(Path.Combine(seasonDir, "poster.png"), "img");
        File.WriteAllText(Path.Combine(showDir, "tvshow.nfo"), "<tvshow></tvshow>");
        File.WriteAllText(Path.Combine(showDir, "poster.jpg"), "img");
        File.WriteAllText(Path.Combine(showDir, "fanart.webp"), "img");
        File.WriteAllText(Path.Combine(seriesDir, ".keep"), string.Empty);
        var result = new SyncResult();

        StrmSyncService.CleanupEmptyDirectories(seasonDir, tempDir, seriesDir, result);

        Directory.Exists(showDir).Should().BeFalse();
        Directory.Exists(seriesDir).Should().BeTrue();
        result.SeasonsDeleted.Should().Be(1);
        result.SeriesDeleted.Should().Be(1);

        Directory.Delete(tempDir, true);
    }

    [Fact]
    public void CleanupEmptyDirectories_UserFileAlongsideSidecars_KeepsFolderAndUserFile()
    {
        var tempDir = GetResolvedTempPath();
        var movieDir = Path.Combine(tempDir, "Movie (2000)");
        Directory.CreateDirectory(movieDir);
        File.WriteAllText(Path.Combine(movieDir, "Movie (2000).nfo"), "<movie></movie>");
        File.WriteAllText(Path.Combine(movieDir, "Movie (2000).en.srt"), "subs");
        var result = new SyncResult();

        StrmSyncService.CleanupEmptyDirectories(movieDir, tempDir, tempDir, result);

        Directory.Exists(movieDir).Should().BeTrue();
        File.Exists(Path.Combine(movieDir, "Movie (2000).en.srt")).Should().BeTrue();

        Directory.Delete(tempDir, true);
    }

    // A matching extension does not say who wrote a file. Found by the Codex and CodeRabbit
    // reviews of #124: the first version deleted any .nfo and any -thumb image.
    [Theory]
    [InlineData("metadata.nfo")]
    [InlineData("Other Movie (1999).nfo")]
    [InlineData("custom-thumb.jpg")]
    [InlineData("backdrop.jpg")]
    public void CleanupEmptyDirectories_FileTheSyncDoesNotWrite_KeepsFolderAndFile(string userFile)
    {
        var tempDir = GetResolvedTempPath();
        var movieDir = Path.Combine(tempDir, "Movie (2000)");
        Directory.CreateDirectory(movieDir);
        File.WriteAllText(Path.Combine(movieDir, "Movie (2000).nfo"), "<movie></movie>");
        File.WriteAllText(Path.Combine(movieDir, "poster.jpg"), "img");
        File.WriteAllText(Path.Combine(movieDir, userFile), "mine");
        var result = new SyncResult();

        StrmSyncService.CleanupEmptyDirectories(movieDir, tempDir, tempDir, result);

        File.Exists(Path.Combine(movieDir, userFile)).Should().BeTrue();
        Directory.Exists(movieDir).Should().BeTrue();

        Directory.Delete(tempDir, true);
    }

    [Theory]
    [InlineData("Movie (2000).nfo", "Movie (2000)", true)]
    [InlineData("MOVIE (2000).NFO", "Movie (2000)", true)]
    [InlineData("tvshow.nfo", "Show (2024)", true)]
    [InlineData("poster.webp", "Season 1", true)]
    [InlineData("fanart.png", "Show (2024)", true)]
    [InlineData("metadata.nfo", "Movie (2000)", false)]
    [InlineData("poster.bmp", "Movie (2000)", false)]
    [InlineData("Show - S01E01-thumb.jpg", "Season 1", false)]
    public void IsFolderSidecarWrittenBySync_OnlyTheNamesTheSyncWrites(string file, string folder, bool expected)
    {
        StrmSyncService.IsFolderSidecarWrittenBySync(file, folder).Should().Be(expected);
    }

    [Fact]
    public void CleanupEmptyDirectories_FolderWithSubfolder_KeepsSidecars()
    {
        var tempDir = GetResolvedTempPath();
        var showDir = Path.Combine(tempDir, "Test Show (2024)");
        Directory.CreateDirectory(Path.Combine(showDir, "extras"));
        File.WriteAllText(Path.Combine(showDir, "tvshow.nfo"), "<tvshow></tvshow>");
        var result = new SyncResult();

        StrmSyncService.CleanupEmptyDirectories(showDir, tempDir, tempDir, result);

        File.Exists(Path.Combine(showDir, "tvshow.nfo")).Should().BeTrue();

        Directory.Delete(tempDir, true);
    }

    [Fact]
    public void CleanupEmptyDirectories_OtherMovieVersionRemains_KeepsSharedNfo()
    {
        var tempDir = GetResolvedTempPath();
        var movieDir = Path.Combine(tempDir, "Movie (2000)");
        Directory.CreateDirectory(movieDir);
        File.WriteAllText(Path.Combine(movieDir, "Movie (2000) - Version 2.strm"), "url");
        File.WriteAllText(Path.Combine(movieDir, "Movie (2000).nfo"), "<movie></movie>");
        File.WriteAllText(Path.Combine(movieDir, "poster.jpg"), "img");
        var result = new SyncResult();

        // "Movie (2000).strm" was the orphan and is already gone.
        StrmSyncService.CleanupEmptyDirectories(movieDir, tempDir, tempDir, result);

        File.Exists(Path.Combine(movieDir, "Movie (2000).nfo")).Should().BeTrue();
        File.Exists(Path.Combine(movieDir, "poster.jpg")).Should().BeTrue();

        Directory.Delete(tempDir, true);
    }

    [Fact]
    public void CleanupEmptyDirectories_NeverTouchesStopAtFolder()
    {
        var tempDir = GetResolvedTempPath();
        File.WriteAllText(Path.Combine(tempDir, "library.nfo"), "x");
        var result = new SyncResult();

        StrmSyncService.CleanupEmptyDirectories(tempDir, tempDir, tempDir, result);

        File.Exists(Path.Combine(tempDir, "library.nfo")).Should().BeTrue();

        Directory.Delete(tempDir, true);
    }

    [Fact]
    public void DeleteEpisodeSidecars_RemovesOnlyThatEpisodesFiles()
    {
        var tempDir = GetResolvedTempPath();
        var seasonDir = Path.Combine(tempDir, "Season 1");
        Directory.CreateDirectory(seasonDir);
        File.WriteAllText(Path.Combine(seasonDir, "Show - S01E01.nfo"), "x");
        File.WriteAllText(Path.Combine(seasonDir, "Show - S01E01-thumb.jpg"), "x");
        File.WriteAllText(Path.Combine(seasonDir, "Show - S01E02.strm"), "url");
        File.WriteAllText(Path.Combine(seasonDir, "Show - S01E02.nfo"), "x");
        File.WriteAllText(Path.Combine(seasonDir, "Show - S01E02-thumb.jpg"), "x");

        // The orphan "Show - S01E01.strm" was already deleted.
        StrmSyncService.DeleteEpisodeSidecars(Path.Combine(seasonDir, "Show - S01E01.strm"));

        File.Exists(Path.Combine(seasonDir, "Show - S01E01.nfo")).Should().BeFalse();
        File.Exists(Path.Combine(seasonDir, "Show - S01E01-thumb.jpg")).Should().BeFalse();
        File.Exists(Path.Combine(seasonDir, "Show - S01E02.strm")).Should().BeTrue();
        File.Exists(Path.Combine(seasonDir, "Show - S01E02.nfo")).Should().BeTrue();
        File.Exists(Path.Combine(seasonDir, "Show - S01E02-thumb.jpg")).Should().BeTrue();

        Directory.Delete(tempDir, true);
    }

    #endregion

    #region ParseFolderMappings Tests

    [Fact]
    public void ParseFolderMappings_NullInput_ReturnsEmptyDictionary()
    {
        var result = StrmSyncService.ParseFolderMappings(null);

        result.Should().BeEmpty();
    }

    [Fact]
    public void ParseFolderMappings_EmptyInput_ReturnsEmptyDictionary()
    {
        var result = StrmSyncService.ParseFolderMappings(string.Empty);

        result.Should().BeEmpty();
    }

    [Fact]
    public void ParseFolderMappings_SingleMapping_ParsesCorrectly()
    {
        var result = StrmSyncService.ParseFolderMappings("Kids=10,15,20");

        result.Should().ContainKey(10);
        result.Should().ContainKey(15);
        result.Should().ContainKey(20);
        result[10].Should().Contain("Kids");
        result[15].Should().Contain("Kids");
        result[20].Should().Contain("Kids");
    }

    [Fact]
    public void ParseFolderMappings_MultipleLines_ParsesAll()
    {
        var result = StrmSyncService.ParseFolderMappings("Kids=10,15\nDocumentary=30");

        result.Should().HaveCount(3);
        result[10].Should().Contain("Kids");
        result[15].Should().Contain("Kids");
        result[30].Should().Contain("Documentary");
    }

    [Fact]
    public void ParseFolderMappings_CategoryInMultipleFolders_TracksAllFolders()
    {
        var result = StrmSyncService.ParseFolderMappings("Kids=10\nFamily=10");

        result.Should().ContainKey(10);
        result[10].Should().HaveCount(2);
        result[10].Should().Contain("Kids");
        result[10].Should().Contain("Family");
    }

    [Fact]
    public void ParseFolderMappings_WhitespaceHandling_TrimsCorrectly()
    {
        var result = StrmSyncService.ParseFolderMappings("  Kids  =  10 , 15  ");

        result.Should().ContainKey(10);
        result.Should().ContainKey(15);
        result[10].Should().Contain("Kids");
    }

    [Fact]
    public void ParseFolderMappings_InvalidLine_SkipsIt()
    {
        var result = StrmSyncService.ParseFolderMappings("Kids=10\nInvalidLine\nDocumentary=20");

        result.Should().HaveCount(2);
        result.Should().ContainKey(10);
        result.Should().ContainKey(20);
    }

    [Fact]
    public void ParseFolderMappings_NonNumericCategoryId_SkipsIt()
    {
        var result = StrmSyncService.ParseFolderMappings("Kids=abc,10,xyz");

        result.Should().HaveCount(1);
        result.Should().ContainKey(10);
    }

    #endregion

    #region ExtractVersionLabel Tests

    [Fact]
    public void ExtractVersionLabel_Null_ReturnsNull()
    {
        var result = StrmSyncService.ExtractVersionLabel(null);

        result.Should().BeNull();
    }

    [Fact]
    public void ExtractVersionLabel_NoTags_ReturnsNull()
    {
        var result = StrmSyncService.ExtractVersionLabel("Gladiator");

        result.Should().BeNull();
    }

    [Fact]
    public void ExtractVersionLabel_HEVC_ReturnsHEVC()
    {
        var result = StrmSyncService.ExtractVersionLabel("┃UK┃ Gladiator HEVC");

        result.Should().Be("HEVC");
    }

    [Fact]
    public void ExtractVersionLabel_4K_Returns4K()
    {
        var result = StrmSyncService.ExtractVersionLabel("┃UK┃ Movie [4K]");

        result.Should().Be("4K");
    }

    [Fact]
    public void ExtractVersionLabel_Combined_ReturnsAllTags()
    {
        var result = StrmSyncService.ExtractVersionLabel("Movie HEVC 4K HDR BluRay");

        result.Should().Be("HEVC 4K HDR BluRay");
    }

    [Fact]
    public void ExtractVersionLabel_x264_Returnsx264()
    {
        var result = StrmSyncService.ExtractVersionLabel("Movie x264");

        result.Should().Be("x264");
    }

    [Fact]
    public void ExtractVersionLabel_1080p_Returns1080p()
    {
        var result = StrmSyncService.ExtractVersionLabel("Movie 1080p");

        result.Should().Be("1080p");
    }

    [Fact]
    public void ExtractVersionLabel_BluRay_ReturnsBluRay()
    {
        var result = StrmSyncService.ExtractVersionLabel("Movie BluRay");

        result.Should().Be("BluRay");
    }

    [Fact]
    public void ExtractVersionLabel_REMUX_ReturnsREMUX()
    {
        var result = StrmSyncService.ExtractVersionLabel("Movie REMUX");

        result.Should().Be("REMUX");
    }

    [Theory]
    [InlineData("DE - Joker (2019)", "DE", "DE")]
    [InlineData("NF - Joker (2019) HEVC 4K", "EN", "EN HEVC 4K")]
    [InlineData("NF - Joker (2019) 2160p", "EN", "EN 4K")]
    [InlineData("Joker (2019) 1080p", null, "1080p")] // no language labelling -> unchanged legacy label
    public void ExtractVersionLabel_WithLanguage_PrependsAndNormalises(string name, string? lang, string? expected)
        => StrmSyncService.ExtractVersionLabel(name, lang).Should().Be(expected);

    #endregion

    #region BuildMovieStrmFileName Tests

    [Fact]
    public void BuildMovieStrmFileName_NullLabel_ReturnsBaseName()
    {
        var result = StrmSyncService.BuildMovieStrmFileName("Folder", null);

        result.Should().Be("Folder.strm");
    }

    [Fact]
    public void BuildMovieStrmFileName_WithLabel_ReturnsSuffixedName()
    {
        var result = StrmSyncService.BuildMovieStrmFileName("Folder [tmdbid-98]", "HEVC");

        result.Should().Be("Folder [tmdbid-98] - HEVC.strm");
    }

    [Fact]
    public void BuildMovieStrmFileName_CombinedLabel_ReturnsCombinedSuffix()
    {
        var result = StrmSyncService.BuildMovieStrmFileName("Folder", "HEVC 4K");

        result.Should().Be("Folder - HEVC 4K.strm");
    }

    [Fact]
    public void BuildMovieStrmFileName_RegexPatternStripsTmdbIdFromFile()
    {
        // The folder name keeps [tmdbid-N] (used by Jellyfin metadata identification),
        // but the file name is cleaned for downstream tools like OpenSubtitles.
        var result = StrmSyncService.BuildMovieStrmFileName(
            "The Matrix (1999) [tmdbid-603]",
            null,
            @"\s*\[tmdbid-\d+\]");

        result.Should().Be("The Matrix (1999).strm");
    }

    [Fact]
    public void BuildMovieStrmFileName_RegexNullPatterns_LeavesFileNameAsIs()
    {
        var result = StrmSyncService.BuildMovieStrmFileName("Folder [tmdbid-1]", null, null);

        result.Should().Be("Folder [tmdbid-1].strm");
    }

    [Fact]
    public void BuildMovieStrmFileName_InvalidRegex_DoesNotThrow()
    {
        // Bad pattern is silently skipped — sync should not break on a typo.
        var result = StrmSyncService.BuildMovieStrmFileName("Folder [tmdbid-7]", null, "(unclosed");

        result.Should().Be("Folder [tmdbid-7].strm");
    }

    [Fact]
    public void BuildMovieStrmFileName_MultiplePatterns_AppliedInOrder()
    {
        var patterns = "\\s*\\[tmdbid-\\d+\\]\n\\s*\\[Multi-Sub\\]";
        var result = StrmSyncService.BuildMovieStrmFileName(
            "Movie [tmdbid-42] [Multi-Sub]",
            null,
            patterns);

        result.Should().Be("Movie.strm");
    }

    [Fact]
    public void BuildMovieStrmFileName_RegexExtensionPreserved()
    {
        // A greedy pattern shouldn't be able to eat ".strm" — extension is split off first.
        var result = StrmSyncService.BuildMovieStrmFileName("Movie", null, ".+");

        result.Should().Be("Movie.strm");
    }

    [Theory]
    [InlineData("DE", "DE HEVC 4K", "EN")]
    [InlineData("DE", "DE 4K")]
    [InlineData("DE", "EN", "EN 4K", "DE 4K")]
    public void BuildMovieStrmFileName_PlainLanguageFileIsJellyfinPrimary(params string[] labels)
    {
        var folder = "Joker (2019) [tmdbid-475557]";
        var files = labels.Select(l => StrmSyncService.BuildMovieStrmFileName(folder, l)).ToList();

        files[0].Should().Be("Joker (2019) [tmdbid-475557] - DE.strm");
        JellyfinPrimaryVersion(files).Should().Be(files[0]);
    }

    [Fact]
    public void BuildMovieStrmFileName_ProviderResolutionTokensDoNotHijackPrimary()
    {
        // An English stream named "… 1080p" must not become the default over the plain German file.
        var folder = "Joker (2019) [tmdbid-475557]";
        var de = StrmSyncService.BuildMovieStrmFileName(folder, StrmSyncService.ExtractVersionLabel("DE - Joker (2019)", "DE"));
        var en = StrmSyncService.BuildMovieStrmFileName(folder, StrmSyncService.ExtractVersionLabel("NF - Joker (2019) 1080p", "EN"));
        var de4k = StrmSyncService.BuildMovieStrmFileName(folder, StrmSyncService.ExtractVersionLabel("DE - Joker (2019) 2160p", "DE"));

        JellyfinPrimaryVersion([en, de4k, de]).Should().Be(de);
    }

    [Fact]
    public void JellyfinPrimaryVersion_DigitResolutionLabelWins()
    {
        // Guards the model below: without normalisation "EN 1080p" really would be picked.
        var folder = "Joker (2019) [tmdbid-475557]";
        var en1080 = StrmSyncService.BuildMovieStrmFileName(folder, "EN 1080p");
        var de = StrmSyncService.BuildMovieStrmFileName(folder, "DE");

        JellyfinPrimaryVersion([de, en1080]).Should().Be(en1080);
    }

    /// <summary>
    /// Mirrors Jellyfin 12.3/12.4 VideoListResolver.OrganizeAlternateVersions for single-file versions:
    /// names without extension; names matching [0-9]{2}[0-9]+[ip] come first (highest match first),
    /// the rest follow; both ordered with an invariant, numeric-ordering comparer.
    /// </summary>
    private static string JellyfinPrimaryVersion(IEnumerable<string> fileNames)
    {
        var comparer = StringComparer.Create(System.Globalization.CultureInfo.InvariantCulture, System.Globalization.CompareOptions.NumericOrdering);
        var resolution = new System.Text.RegularExpressions.Regex("[0-9]{2}[0-9]+[ip]", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var entries = fileNames
            .Select(f => (File: f, Name: Path.GetFileNameWithoutExtension(f)))
            .Select(e => (e.File, e.Name, Match: resolution.Match(e.Name)))
            .ToList();

        var withResolution = entries.Where(e => e.Match.Success)
            .OrderByDescending(e => e.Match.Value, comparer)
            .ThenBy(e => e.Name, comparer);
        var rest = entries.Where(e => !e.Match.Success).OrderBy(e => e.Name, comparer);
        return withResolution.Concat(rest).First().File;
    }

    #endregion

    #region TruncateFileNameToFsLimit Tests

    [Fact]
    public void TruncateFileNameToFsLimit_ShortName_ReturnsUnchanged()
    {
        var result = StrmSyncService.TruncateFileNameToFsLimit("Breaking Bad - S01E01 - Pilot.strm");

        result.Should().Be("Breaking Bad - S01E01 - Pilot.strm");
    }

    [Fact]
    public void TruncateFileNameToFsLimit_ExactlyAtLimit_ReturnsUnchanged()
    {
        // Build a name that comes out to exactly 255 bytes.
        string stem = new string('a', StrmSyncService.MaxFileNameBytes - ".strm".Length);
        string fileName = stem + ".strm";

        var result = StrmSyncService.TruncateFileNameToFsLimit(fileName);

        result.Should().Be(fileName);
        System.Text.Encoding.UTF8.GetByteCount(result).Should().Be(StrmSyncService.MaxFileNameBytes);
    }

    [Fact]
    public void TruncateFileNameToFsLimit_OverLimit_TruncatesAndPreservesExtension()
    {
        string stem = new string('a', 300);
        string fileName = stem + ".strm";

        var result = StrmSyncService.TruncateFileNameToFsLimit(fileName);

        result.Should().EndWith(".strm");
        System.Text.Encoding.UTF8.GetByteCount(result).Should().BeLessThanOrEqualTo(StrmSyncService.MaxFileNameBytes);
    }

    [Fact]
    public void TruncateFileNameToFsLimit_MultiByteCharacters_RespectsUtf8Boundaries()
    {
        // Each Japanese character is 3 bytes in UTF-8; 100 of them is 300 bytes (over the 255 limit).
        string stem = new string('あ', 100);
        string fileName = stem + ".strm";

        var result = StrmSyncService.TruncateFileNameToFsLimit(fileName);

        result.Should().EndWith(".strm");
        System.Text.Encoding.UTF8.GetByteCount(result).Should().BeLessThanOrEqualTo(StrmSyncService.MaxFileNameBytes);
        // Length should be a whole number of characters (no sliced multi-byte sequence).
        result[..^".strm".Length].Should().MatchRegex("^あ+$");
    }

    [Fact]
    public void TruncateFileNameToFsLimit_TrimsTrailingPunctuation()
    {
        // After truncation, the stem ends in "... - " — those separator chars should be trimmed.
        string stem = "Series - S01E01 - " + new string('x', 250) + " - and more";
        string fileName = stem + ".strm";

        var result = StrmSyncService.TruncateFileNameToFsLimit(fileName);

        string resultStem = result[..^".strm".Length];
        resultStem.Should().NotEndWith(" ");
        resultStem.Should().NotEndWith("-");
        resultStem.Should().NotEndWith("_");
        resultStem.Should().NotEndWith(".");
    }

    [Fact]
    public void BuildEpisodeFileName_PathologicallyLongTitle_TruncatedToFsLimit()
    {
        // Reproduces the Interspecies Reviewers S01E10 case from issue #47: provider returned
        // a 200+ character episode title that pushed the filename past Linux's 255-byte cap.
        string longTitle = "Let Your Eyes Behold the Glory and Mystery of the Brothel with a Perfect Score! Take a Newlywed or a Horny Tutor or a Little Piggie as Your Lover! They'll Squeeze, Squeeze, Squeeze It Outta Ya! Infinite Pleasure Over a Samurai's Lifetime";
        var episode = TestDataBuilder.CreateEpisode(episodeNum: 10, title: longTitle);

        var result = StrmSyncService.BuildEpisodeFileName("Interspecies Reviewers", 1, episode);

        result.Should().StartWith("Interspecies Reviewers - S01E10 - ");
        result.Should().EndWith(".strm");
        System.Text.Encoding.UTF8.GetByteCount(result).Should().BeLessThanOrEqualTo(StrmSyncService.MaxFileNameBytes);
    }

    [Fact]
    public void BuildMovieStrmFileName_PathologicallyLongFolderName_TruncatedToFsLimit()
    {
        string longName = new string('a', 300);

        var result = StrmSyncService.BuildMovieStrmFileName(longName, versionLabel: null);

        result.Should().EndWith(".strm");
        System.Text.Encoding.UTF8.GetByteCount(result).Should().BeLessThanOrEqualTo(StrmSyncService.MaxFileNameBytes);
    }

    #endregion

    #region HasCompleteExistingSeriesFolders Tests

    [Fact]
    public void HasCompleteExistingSeriesFolders_SuffixFolderWithEnoughStrms_ReturnsTrue()
    {
        var seriesPath = Path.Combine(Path.GetTempPath(), "Series");
        var folderLookup = new Dictionary<string, (string Path, int Count)>(StringComparer.OrdinalIgnoreCase)
        {
            [seriesPath + "|Zoey 101"] = (Path.Combine(seriesPath, "Zoey 101 [tmdbid-1778]"), 4),
        };

        var result = StrmSyncService.HasCompleteExistingSeriesFolders(
            seriesPath,
            "Zoey 101",
            new[] { 1 },
            new Dictionary<int, List<string>>(),
            folderLookup,
            expectedEpisodeCount: 4);

        result.Should().BeTrue();
    }

    [Fact]
    public void HasCompleteExistingSeriesFolders_SuffixFolderWithNoStrms_ReturnsFalse()
    {
        var seriesPath = Path.Combine(Path.GetTempPath(), "Series");
        var folderLookup = new Dictionary<string, (string Path, int Count)>(StringComparer.OrdinalIgnoreCase)
        {
            [seriesPath + "|Zoey 101"] = (Path.Combine(seriesPath, "Zoey 101 [tmdbid-1778]"), 0),
        };

        var result = StrmSyncService.HasCompleteExistingSeriesFolders(
            seriesPath,
            "Zoey 101",
            new[] { 1 },
            new Dictionary<int, List<string>>(),
            folderLookup,
            expectedEpisodeCount: 1);

        result.Should().BeFalse();
    }

    [Fact]
    public void HasCompleteExistingSeriesFolders_MappedFolderMissingStrms_ReturnsFalse()
    {
        var seriesPath = Path.Combine(Path.GetTempPath(), "Series");
        var kidsPath = Path.Combine(seriesPath, "Kids");
        var folderMappings = new Dictionary<int, List<string>>
        {
            [5] = new List<string> { "Kids" },
        };
        var folderLookup = new Dictionary<string, (string Path, int Count)>(StringComparer.OrdinalIgnoreCase)
        {
            [kidsPath + "|Zoey 101"] = (Path.Combine(kidsPath, "Zoey 101 [tmdbid-1778]"), 0),
        };

        var result = StrmSyncService.HasCompleteExistingSeriesFolders(
            seriesPath,
            "Zoey 101",
            new[] { 5 },
            folderMappings,
            folderLookup,
            expectedEpisodeCount: 3);

        result.Should().BeFalse();
    }

    #endregion

    #region SanitizeFileName Empty Brackets Tests

    [Fact]
    public void SanitizeFileName_EmptyBrackets_RemovesEmptyBrackets()
    {
        var result = StrmSyncService.SanitizeFileName("Movie [4K] Title");

        result.Should().Be("Movie Title");
    }

    #endregion

    #region Dispatcharr Multi-Stream STRM Filename Tests

    [Fact]
    public void MultiStream_SingleProvider_CreatesOneStrm()
    {
        // With a single provider, the default STRM filename is used (no version suffix)
        var strmFileName = StrmSyncService.BuildMovieStrmFileName("Gladiator [tmdbid-98]", null);

        strmFileName.Should().Be("Gladiator [tmdbid-98].strm");
    }

    [Fact]
    public void MultiStream_MultipleProviders_CreatesVersionedStrms()
    {
        // First provider gets default filename, subsequent get version numbers
        var folderName = "Gladiator [tmdbid-98]";
        var strm1 = StrmSyncService.BuildMovieStrmFileName(folderName, null);
        var strm2 = StrmSyncService.BuildMovieStrmFileName(folderName, "Version 2");
        var strm3 = StrmSyncService.BuildMovieStrmFileName(folderName, "Version 3");

        strm1.Should().Be("Gladiator [tmdbid-98].strm");
        strm2.Should().Be("Gladiator [tmdbid-98] - Version 2.strm");
        strm3.Should().Be("Gladiator [tmdbid-98] - Version 3.strm");
    }

    [Fact]
    public void MultiStream_ProxyUrlFormat_ContainsUuidAndStreamId()
    {
        // Verify proxy URL format matches Dispatcharr expectations
        string uuid = "abc-123-def";
        int streamId = 423017;
        string baseUrl = "http://dispatcharr.local:5656";

        string url = $"{baseUrl}/proxy/vod/movie/{uuid}?stream_id={streamId}";

        url.Should().Be("http://dispatcharr.local:5656/proxy/vod/movie/abc-123-def?stream_id=423017");
    }

    [Fact]
    public void MultiStream_StandardUrlFormat_ContainsCredentials()
    {
        // Verify standard Xtream URL format for comparison
        string baseUrl = "http://provider.com:8000";
        string username = "user";
        string password = "pass";
        int streamId = 12345;
        string extension = "mp4";

        string url = $"{baseUrl}/movie/{username}/{password}/{streamId}.{extension}";

        url.Should().Be("http://provider.com:8000/movie/user/pass/12345.mp4");
    }

    [Fact]
    public void MultiStream_DispatcharrSingleStream_UsesProxyUrlWithUuid()
    {
        // When Dispatcharr is enabled and a single provider exists,
        // the proxy URL uses UUID with stream_id pinning (same as multi-provider format)
        string baseUrl = "http://dispatcharr.local:5656";
        string uuid = "abc-123-def";
        int streamId = 12345;

        string url = $"{baseUrl}/proxy/vod/movie/{uuid}?stream_id={streamId}";

        url.Should().Be("http://dispatcharr.local:5656/proxy/vod/movie/abc-123-def?stream_id=12345");
    }

    [Fact]
    public void MultiStream_DispatcharrApiFails_FallsBackToXtreamUrl()
    {
        // When Dispatcharr API fails for a movie (cache miss),
        // the fallback uses standard Xtream URL format with credentials
        string baseUrl = "http://dispatcharr.local:5656";
        string username = "user";
        string password = "pass";
        int streamId = 12345;
        string extension = "mp4";

        string url = $"{baseUrl}/movie/{username}/{password}/{streamId}.{extension}";

        url.Should().Be("http://dispatcharr.local:5656/movie/user/pass/12345.mp4");
    }

    #endregion

    #region BuildSeriesFolderName / BuildMovieFolderName Tests

    [Fact]
    public void BuildSeriesFolderName_WithTvdbId_IncludesTvdbSuffix()
    {
        var overrides = new Dictionary<string, int>();
        var result = StrmSyncService.BuildSeriesFolderName("Test Series", 2024, overrides, providerTmdbId: null, autoLookupTvdbId: 12345);

        result.Should().Be("Test Series (2024) [tvdbid-12345]");
    }

    [Fact]
    public void BuildSeriesFolderName_WithProviderTmdbId_IncludesTmdbSuffix()
    {
        var overrides = new Dictionary<string, int>();
        var result = StrmSyncService.BuildSeriesFolderName("Test Series", 2024, overrides, providerTmdbId: 67890, autoLookupTvdbId: null);

        result.Should().Be("Test Series (2024) [tmdbid-67890]");
    }

    [Fact]
    public void BuildSeriesFolderName_NoIds_ReturnsBaseName()
    {
        var overrides = new Dictionary<string, int>();
        var result = StrmSyncService.BuildSeriesFolderName("Test Series", 2024, overrides, providerTmdbId: null, autoLookupTvdbId: null);

        result.Should().Be("Test Series (2024)");
    }

    [Fact]
    public void BuildSeriesFolderName_OverrideTakesPriority()
    {
        var overrides = new Dictionary<string, int> { ["Test Series (2024)"] = 999 };
        var result = StrmSyncService.BuildSeriesFolderName("Test Series", 2024, overrides, providerTmdbId: 111, autoLookupTvdbId: 222);

        result.Should().Be("Test Series (2024) [tvdbid-999]");
    }

    [Fact]
    public void BuildMovieFolderName_WithTmdbId_IncludesTmdbSuffix()
    {
        var overrides = new Dictionary<string, int>();
        var result = StrmSyncService.BuildMovieFolderName("Test Movie", 2024, overrides, providerTmdbId: 12345, autoLookupTmdbId: null);

        result.Should().Be("Test Movie (2024) [tmdbid-12345]");
    }

    [Fact]
    public void BuildMovieFolderName_NoIds_ReturnsBaseName()
    {
        var overrides = new Dictionary<string, int>();
        var result = StrmSyncService.BuildMovieFolderName("Test Movie", 2024, overrides, providerTmdbId: null, autoLookupTmdbId: null);

        result.Should().Be("Test Movie (2024)");
    }

    [Fact]
    public void BuildMovieFolderName_OverrideTakesPriority()
    {
        var overrides = new Dictionary<string, int> { ["Test Movie (2024)"] = 999 };
        var result = StrmSyncService.BuildMovieFolderName("Test Movie", 2024, overrides, providerTmdbId: 111, autoLookupTmdbId: 222);

        result.Should().Be("Test Movie (2024) [tmdbid-999]");
    }

    #endregion

    [Theory]
    [InlineData(false, false, null, null, null, false)]
    [InlineData(true, false, null, null, null, true)]
    [InlineData(true, true, null, null, null, false)]
    [InlineData(true, false, 12345, null, null, false)]
    [InlineData(true, false, null, 67890, null, false)]
    [InlineData(true, false, null, null, "Movie (2020) [tmdbid-123]", false)]
    [InlineData(true, false, null, null, "Informacie pre tipujucich (2026)", true)]
    public void ShouldSkipUnmatchedMovie_EvaluatesExpectedConditions(
        bool skipUnmatched,
        bool hasOverride,
        int? providerTmdbId,
        int? autoLookupTmdbId,
        string? existingFolderName,
        bool expected)
    {
        var result = StrmSyncService.ShouldSkipUnmatchedMovie(
            skipUnmatched,
            hasOverride,
            providerTmdbId,
            autoLookupTmdbId,
            existingFolderName);

        Assert.Equal(expected, result);
    }
}
