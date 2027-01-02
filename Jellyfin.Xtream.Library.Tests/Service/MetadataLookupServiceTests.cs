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
using System.IO;
using System.Linq;
using System.Threading;
using System.Globalization;
using System.Threading.Tasks;
using FluentAssertions;
using Jellyfin.Xtream.Library.Service;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Providers;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

[Collection("PluginSingletonTests")]
public class MetadataLookupServiceTests
{
    private static void InitPlugin(PluginConfiguration config)
    {
        var tempPath = Path.Combine(Path.GetTempPath(), "claude", "test-metadata-config");
        var appPaths = new Mock<IApplicationPaths>();
        appPaths.Setup(p => p.PluginConfigurationsPath).Returns(tempPath);
        appPaths.Setup(p => p.DataPath).Returns(tempPath);
        appPaths.Setup(p => p.ProgramDataPath).Returns(tempPath);
        appPaths.Setup(p => p.CachePath).Returns(tempPath);
        appPaths.Setup(p => p.LogDirectoryPath).Returns(tempPath);
        appPaths.Setup(p => p.ConfigurationDirectoryPath).Returns(tempPath);
        appPaths.Setup(p => p.TempDirectory).Returns(tempPath);
        appPaths.Setup(p => p.PluginsPath).Returns(tempPath);
        appPaths.Setup(p => p.WebPath).Returns(tempPath);
        appPaths.Setup(p => p.ProgramSystemPath).Returns(tempPath);
        var xmlSerializer = new Mock<IXmlSerializer>();
        xmlSerializer
            .Setup(s => s.DeserializeFromFile(It.IsAny<Type>(), It.IsAny<string>()))
            .Returns(config);
        _ = new Plugin(appPaths.Object, xmlSerializer.Object);
    }

    // === Year mismatch (parameter years) ===

    [Fact]
    public void IsLikelyFalsePositive_YearMismatchByMoreThan2_ReturnsTrue()
    {
        MetadataLookupService.IsLikelyFalsePositive(
            "Some Movie", "Other Movie", searchYear: 2023, resultYear: 2013)
            .Should().BeTrue();
    }

    [Fact]
    public void IsLikelyFalsePositive_YearWithin2_ReturnsFalse()
    {
        MetadataLookupService.IsLikelyFalsePositive(
            "Some Movie", "Some Movie", searchYear: 2023, resultYear: 2022)
            .Should().BeFalse();
    }

    [Fact]
    public void IsLikelyFalsePositive_ExactYearMatch_ReturnsFalse()
    {
        MetadataLookupService.IsLikelyFalsePositive(
            "De Leeuwenkoning", "The Lion King", searchYear: 2019, resultYear: 2019)
            .Should().BeFalse();
    }

    // === Year extracted from title text ===

    [Fact]
    public void IsLikelyFalsePositive_YearInTitleMismatch_ReturnsTrue()
    {
        // "Formule 1 2023 USA Austin SprintRace" has 2023 in title, result is from 2013
        MetadataLookupService.IsLikelyFalsePositive(
            "Formule 1 2023 USA Austin SprintRace", "+1", searchYear: null, resultYear: 2013)
            .Should().BeTrue();
    }

    [Fact]
    public void IsLikelyFalsePositive_YearAtStartOfTitle_NotExtracted()
    {
        // "1917" starts with a year-like number — should not be extracted as year
        MetadataLookupService.IsLikelyFalsePositive(
            "1917", "1917", searchYear: null, resultYear: 2019)
            .Should().BeFalse();
    }

    [Fact]
    public void IsLikelyFalsePositive_2001SpaceOdyssey_NotExtracted()
    {
        // "2001: A Space Odyssey" — year-like number at start should not be extracted
        MetadataLookupService.IsLikelyFalsePositive(
            "2001: A Space Odyssey", "2001: A Space Odyssey", searchYear: null, resultYear: 1968)
            .Should().BeFalse();
    }

    // === Title length ratio ===

    [Fact]
    public void IsLikelyFalsePositive_VeryShortResultVsLongSearch_ReturnsTrue()
    {
        // "+1" (2 chars) result for a 37-char search — obvious false positive
        MetadataLookupService.IsLikelyFalsePositive(
            "Formule 1 2024 Pre Season Testing Dag 3 Bahrein", "+1", searchYear: null, resultYear: null)
            .Should().BeTrue();
    }

    [Fact]
    public void IsLikelyFalsePositive_ShortResultForShortSearch_ReturnsFalse()
    {
        // "Up" (2 chars) searching for "Up" (2 chars) — valid match
        MetadataLookupService.IsLikelyFalsePositive(
            "Up", "Up", searchYear: null, resultYear: null)
            .Should().BeFalse();
    }

    [Fact]
    public void IsLikelyFalsePositive_ShortResultForMediumSearch_ReturnsFalse()
    {
        // "It" (2 chars) result for "It (2017)" (9 chars) — valid
        MetadataLookupService.IsLikelyFalsePositive(
            "It (2017)", "It", searchYear: null, resultYear: null)
            .Should().BeFalse();
    }

    // === Cross-language matching (should NOT be rejected) ===

    [Fact]
    public void IsLikelyFalsePositive_DutchToEnglishSameYear_ReturnsFalse()
    {
        MetadataLookupService.IsLikelyFalsePositive(
            "De Leeuwenkoning", "The Lion King", searchYear: 2019, resultYear: 2019)
            .Should().BeFalse();
    }

    [Fact]
    public void IsLikelyFalsePositive_DutchToEnglishNoYear_ReturnsFalse()
    {
        // No year info at all — should pass (both titles are normal length)
        MetadataLookupService.IsLikelyFalsePositive(
            "De Leeuwenkoning", "The Lion King", searchYear: null, resultYear: null)
            .Should().BeFalse();
    }

    [Fact]
    public void IsLikelyFalsePositive_NullResultName_ReturnsFalse()
    {
        MetadataLookupService.IsLikelyFalsePositive(
            "Some Movie", null, searchYear: null, resultYear: null)
            .Should().BeFalse();
    }

    // === Real-world Formula 1 cases ===

    [Fact]
    public void IsLikelyFalsePositive_Formula1WithYear_ReturnsTrue()
    {
        MetadataLookupService.IsLikelyFalsePositive(
            "Formule 1 2023 Zandvoort Race", "+1", searchYear: null, resultYear: 2013)
            .Should().BeTrue();
    }

    [Fact]
    public void IsLikelyFalsePositive_Formula1NoResultYear_StillCaughtByLength()
    {
        // Even without year info, the length ratio catches it
        MetadataLookupService.IsLikelyFalsePositive(
            "Formule 1 2023 Zandvoort Race", "+1", searchYear: null, resultYear: null)
            .Should().BeTrue();
    }

    // === FallbackToYearlessLookup: movie ===

    [Fact]
    public async Task LookupMovieTmdbIdAsync_FallbackEnabled_RetriesWithoutYear_WhenYearQualifiedFails()
    {
        InitPlugin(new PluginConfiguration
        {
            EnableMetadataLookup = true,
            FallbackToYearlessLookup = true,
            LibraryPath = string.Empty,
        });

        var fallbackResult = new RemoteSearchResult
        {
            Name = "The Notebook",
            ProductionYear = 2004,
            ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "11036" },
        };

        var mockProvider = new Mock<IProviderManager>();
        mockProvider
            .SetupSequence(pm => pm.GetRemoteSearchResults<Movie, MovieInfo>(
                It.IsAny<RemoteSearchQuery<MovieInfo>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<RemoteSearchResult>())   // primary (year=2009): no match
            .ReturnsAsync(new[] { fallbackResult });            // fallback (year=null): match

        var cache = new MetadataCache(NullLogger<MetadataCache>.Instance);
        var svc = new MetadataLookupService(mockProvider.Object, cache, NullLogger<MetadataLookupService>.Instance);

        var result = await svc.LookupMovieTmdbIdAsync("The Notebook", 2009, null, null, CancellationToken.None);

        result.Should().Be(11036);
        mockProvider.Verify(
            pm => pm.GetRemoteSearchResults<Movie, MovieInfo>(
                It.IsAny<RemoteSearchQuery<MovieInfo>>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task LookupMovieTmdbIdAsync_AsksTheMovieDbOnly()
    {
        InitPlugin(new PluginConfiguration
        {
            EnableMetadataLookup = true,
            FallbackToYearlessLookup = false,
            LibraryPath = string.Empty,
        });

        var mockProvider = new Mock<IProviderManager>();
        mockProvider
            .Setup(pm => pm.GetRemoteSearchResults<Movie, MovieInfo>(
                It.IsAny<RemoteSearchQuery<MovieInfo>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<RemoteSearchResult>());

        var cache = new MetadataCache(NullLogger<MetadataCache>.Instance);
        var svc = new MetadataLookupService(mockProvider.Object, cache, NullLogger<MetadataLookupService>.Instance);

        await svc.LookupMovieTmdbIdAsync("The Notebook", 2004, null, null, CancellationToken.None);

        mockProvider.Verify(
            pm => pm.GetRemoteSearchResults<Movie, MovieInfo>(
                It.Is<RemoteSearchQuery<MovieInfo>>(q => q.SearchProviderName == "TheMovieDb"),
                It.IsAny<CancellationToken>()),
            Times.Once());
    }

    [Fact]
    public async Task LookupMovieTmdbIdAsync_FallbackDisabled_DoesNotRetry()
    {
        InitPlugin(new PluginConfiguration
        {
            EnableMetadataLookup = true,
            FallbackToYearlessLookup = false,
            LibraryPath = string.Empty,
        });

        var mockProvider = new Mock<IProviderManager>();
        mockProvider
            .Setup(pm => pm.GetRemoteSearchResults<Movie, MovieInfo>(
                It.IsAny<RemoteSearchQuery<MovieInfo>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<RemoteSearchResult>());

        var cache = new MetadataCache(NullLogger<MetadataCache>.Instance);
        var svc = new MetadataLookupService(mockProvider.Object, cache, NullLogger<MetadataLookupService>.Instance);

        var result = await svc.LookupMovieTmdbIdAsync("The Notebook", 2009, null, null, CancellationToken.None);

        result.Should().BeNull();
        mockProvider.Verify(
            pm => pm.GetRemoteSearchResults<Movie, MovieInfo>(
                It.IsAny<RemoteSearchQuery<MovieInfo>>(), It.IsAny<CancellationToken>()),
            Times.Once());
    }

    [Fact]
    public async Task LookupMovieTmdbIdAsync_FallbackEnabled_NoDoubleCallWhenYearAlreadyNull()
    {
        // When the stream has no year, the initial lookup is already year-free; no fallback needed.
        InitPlugin(new PluginConfiguration
        {
            EnableMetadataLookup = true,
            FallbackToYearlessLookup = true,
            LibraryPath = string.Empty,
        });

        var mockProvider = new Mock<IProviderManager>();
        mockProvider
            .Setup(pm => pm.GetRemoteSearchResults<Movie, MovieInfo>(
                It.IsAny<RemoteSearchQuery<MovieInfo>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<RemoteSearchResult>());

        var cache = new MetadataCache(NullLogger<MetadataCache>.Instance);
        var svc = new MetadataLookupService(mockProvider.Object, cache, NullLogger<MetadataLookupService>.Instance);

        var result = await svc.LookupMovieTmdbIdAsync("The Notebook", null, null, null, CancellationToken.None);

        result.Should().BeNull();
        mockProvider.Verify(
            pm => pm.GetRemoteSearchResults<Movie, MovieInfo>(
                It.IsAny<RemoteSearchQuery<MovieInfo>>(), It.IsAny<CancellationToken>()),
            Times.Once());
    }

    [Fact]
    public async Task LookupMovieTmdbIdAsync_FallbackEnabled_CachesFallbackNull_AvoidingRepeatCalls()
    {
        // When fallback also returns nothing, the null result is cached under the year-free key.
        // A second call with the same year-free key should hit cache, not call the provider again.
        InitPlugin(new PluginConfiguration
        {
            EnableMetadataLookup = true,
            FallbackToYearlessLookup = true,
            LibraryPath = string.Empty,
        });

        var mockProvider = new Mock<IProviderManager>();
        mockProvider
            .Setup(pm => pm.GetRemoteSearchResults<Movie, MovieInfo>(
                It.IsAny<RemoteSearchQuery<MovieInfo>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<RemoteSearchResult>());

        var cache = new MetadataCache(NullLogger<MetadataCache>.Instance);
        var svc = new MetadataLookupService(mockProvider.Object, cache, NullLogger<MetadataLookupService>.Instance);

        // First call: primary (year) + fallback (no year) = 2 provider calls
        await svc.LookupMovieTmdbIdAsync("Unknown Movie", 2020, null, null, CancellationToken.None);
        // Second call with same title, no year: should hit fallback cache, 0 new provider calls
        await svc.LookupMovieTmdbIdAsync("Unknown Movie", null, null, null, CancellationToken.None);

        mockProvider.Verify(
            pm => pm.GetRemoteSearchResults<Movie, MovieInfo>(
                It.IsAny<RemoteSearchQuery<MovieInfo>>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2)); // primary + fallback on first call; cache hit on second
    }

    // === Release-date year and original title (from philx17's fork) ===

    private static (Mock<IProviderManager> Provider, List<MovieInfo> Queries) MovieProvider(
        Func<MovieInfo, RemoteSearchResult?> answer)
    {
        var queries = new List<MovieInfo>();
        var mockProvider = new Mock<IProviderManager>();
        mockProvider
            .Setup(pm => pm.GetRemoteSearchResults<Movie, MovieInfo>(
                It.IsAny<RemoteSearchQuery<MovieInfo>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((RemoteSearchQuery<MovieInfo> q, CancellationToken _) =>
            {
                queries.Add(q.SearchInfo);
                var r = answer(q.SearchInfo);
                return r == null ? Array.Empty<RemoteSearchResult>() : new[] { r };
            });
        return (mockProvider, queries);
    }

    private static RemoteSearchResult TmdbResult(string name, int year, int id) => new()
    {
        Name = name,
        ProductionYear = year,
        ProviderIds = new Dictionary<string, string> { ["Tmdb"] = id.ToString(CultureInfo.InvariantCulture) },
    };

    [Fact]
    public async Task LookupMovieTmdbIdAsync_WrongYearInTitle_FindsMatchWithReleaseDateYear()
    {
        InitPlugin(new PluginConfiguration { EnableMetadataLookup = true, FallbackToYearlessLookup = true, LibraryPath = string.Empty });

        // "13 Geister (2025)" is a 2001 film. Nothing matches it as a 2025 film; the
        // release-date year finds it.
        var (provider, queries) = MovieProvider(q => q.Year == 2001 ? TmdbResult("13 Ghosts", 2001, 9378) : null);
        var svc = new MetadataLookupService(provider.Object, new MetadataCache(NullLogger<MetadataCache>.Instance), NullLogger<MetadataLookupService>.Instance);

        var result = await svc.LookupMovieTmdbIdAsync("13 Geister", 2025, 2001, null, CancellationToken.None);

        result.Should().Be(9378);
        queries.Select(q => (q.Name, q.Year)).Should().Equal(("13 Geister", (int?)2025), ("13 Geister", (int?)2001));
    }

    [Fact]
    public async Task LookupMovieTmdbIdAsync_TitleInOtherLanguage_FindsMatchWithOriginalTitle()
    {
        InitPlugin(new PluginConfiguration { EnableMetadataLookup = true, FallbackToYearlessLookup = true, LibraryPath = string.Empty });

        var (provider, queries) = MovieProvider(q => q.Name == "Thirteen Ghosts" ? TmdbResult("Thir13en Ghosts", 2001, 9378) : null);
        var svc = new MetadataLookupService(provider.Object, new MetadataCache(NullLogger<MetadataCache>.Instance), NullLogger<MetadataLookupService>.Instance);

        var result = await svc.LookupMovieTmdbIdAsync("13 Geister", 2001, 2001, "Thirteen Ghosts", CancellationToken.None);

        result.Should().Be(9378);
        queries.Select(q => (q.Name, q.Year)).Should().Equal(
            ("13 Geister", (int?)2001),
            ("13 Geister", (int?)null),
            ("Thirteen Ghosts", (int?)2001));
    }

    [Fact]
    public async Task LookupMovieTmdbIdAsync_FallbackDisabled_IgnoresReleaseYearAndOriginalTitle()
    {
        InitPlugin(new PluginConfiguration { EnableMetadataLookup = true, FallbackToYearlessLookup = false, LibraryPath = string.Empty });

        var (provider, queries) = MovieProvider(_ => null);
        var svc = new MetadataLookupService(provider.Object, new MetadataCache(NullLogger<MetadataCache>.Instance), NullLogger<MetadataLookupService>.Instance);

        var result = await svc.LookupMovieTmdbIdAsync("13 Geister", 2025, 2001, "Thirteen Ghosts", CancellationToken.None);

        result.Should().BeNull();
        queries.Should().ContainSingle();
    }

    [Fact]
    public async Task LookupMovieTmdbIdAsync_MatchFoundByFallback_IsReusedFromCacheOnNextRun()
    {
        // The first attempt's cached miss used to return straight away, so a later run never
        // reached the fallback's cached match.
        InitPlugin(new PluginConfiguration { EnableMetadataLookup = true, FallbackToYearlessLookup = true, LibraryPath = string.Empty });

        var (provider, queries) = MovieProvider(q => q.Year == null ? TmdbResult("The Notebook", 2004, 11036) : null);
        var svc = new MetadataLookupService(provider.Object, new MetadataCache(NullLogger<MetadataCache>.Instance), NullLogger<MetadataLookupService>.Instance);

        var first = await svc.LookupMovieTmdbIdAsync("The Notebook", 2009, null, null, CancellationToken.None);
        var second = await svc.LookupMovieTmdbIdAsync("The Notebook", 2009, null, null, CancellationToken.None);

        first.Should().Be(11036);
        second.Should().Be(11036);
        queries.Should().HaveCount(2);
    }

    [Fact]
    public void GetMovieLookupAttempts_SkipsDuplicates()
    {
        MetadataLookupService.GetMovieLookupAttempts("Movie", 2001, 2001, "movie", fallbackEnabled: true)
            .Select(a => (a.Title, a.Year)).Should().Equal(("Movie", (int?)2001), ("Movie", (int?)null));
    }

    // === Follow-ups from the code review of #126 ===

    [Fact]
    public void GetMovieLookupAttempts_NoYearInTitle_SearchesTheReleaseYearFirst()
    {
        // "Dune" with release date 1984: the year-free search takes whichever Dune comes first.
        MetadataLookupService.GetMovieLookupAttempts("Dune", null, 1984, null, fallbackEnabled: true)
            .Should().Equal(("Dune", (int?)1984, (int?)1984), ("Dune", (int?)null, (int?)1984));
    }

    [Fact]
    public async Task LookupMovieTmdbIdAsync_YearFreeSearch_IsCheckedAgainstTheReleaseYear()
    {
        InitPlugin(new PluginConfiguration { EnableMetadataLookup = true, FallbackToYearlessLookup = true, LibraryPath = string.Empty });

        // Only the year-free search answers, with the 2011 remake of a 1982 film.
        var (provider, _) = MovieProvider(q => q.Year == null ? TmdbResult("The Thing", 2011, 60935) : null);
        var svc = new MetadataLookupService(provider.Object, new MetadataCache(NullLogger<MetadataCache>.Instance), NullLogger<MetadataLookupService>.Instance);

        var result = await svc.LookupMovieTmdbIdAsync("Das Ding aus einer anderen Welt", 1982, 1982, "The Thing", CancellationToken.None);

        result.Should().BeNull();
    }

    [Fact]
    public async Task LookupMovieTmdbIdAsync_Cancellation_IsNotSwallowedAsAMiss()
    {
        InitPlugin(new PluginConfiguration { EnableMetadataLookup = true, FallbackToYearlessLookup = true, LibraryPath = string.Empty });
        var mockProvider = new Mock<IProviderManager>();
        mockProvider
            .Setup(pm => pm.GetRemoteSearchResults<Movie, MovieInfo>(It.IsAny<RemoteSearchQuery<MovieInfo>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());
        var svc = new MetadataLookupService(mockProvider.Object, new MetadataCache(NullLogger<MetadataCache>.Instance), NullLogger<MetadataLookupService>.Instance);

        var act = () => svc.LookupMovieTmdbIdAsync("Movie", 2001, null, null, CancellationToken.None);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task LookupSeriesTvdbIdAsync_MatchFoundByFallback_IsReusedFromCacheOnNextRun()
    {
        InitPlugin(new PluginConfiguration { EnableMetadataLookup = true, FallbackToYearlessLookup = true, LibraryPath = string.Empty });
        var calls = 0;
        var mockProvider = new Mock<IProviderManager>();
        mockProvider
            .Setup(pm => pm.GetRemoteSearchResults<Series, SeriesInfo>(It.IsAny<RemoteSearchQuery<SeriesInfo>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((RemoteSearchQuery<SeriesInfo> q, CancellationToken _) =>
            {
                calls++;
                return q.SearchInfo.Year == null
                    ? new[] { new RemoteSearchResult { Name = "Foo", ProductionYear = 2018, ProviderIds = new Dictionary<string, string> { ["Tvdb"] = "12345" } } }
                    : Array.Empty<RemoteSearchResult>();
            });
        var svc = new MetadataLookupService(mockProvider.Object, new MetadataCache(NullLogger<MetadataCache>.Instance), NullLogger<MetadataLookupService>.Instance);

        var first = await svc.LookupSeriesTvdbIdAsync("Foo", 2019, CancellationToken.None);
        var second = await svc.LookupSeriesTvdbIdAsync("Foo", 2019, CancellationToken.None);

        first.Should().Be(12345);
        second.Should().Be(12345);
        calls.Should().Be(2);
    }


    // === FallbackToYearlessLookup: series ===

    [Fact]
    public async Task LookupSeriesTvdbIdAsync_FallbackEnabled_RetriesWithoutYear_WhenYearQualifiedFails()
    {
        InitPlugin(new PluginConfiguration
        {
            EnableMetadataLookup = true,
            FallbackToYearlessLookup = true,
            LibraryPath = string.Empty,
        });

        var fallbackResult = new RemoteSearchResult
        {
            Name = "Breaking Bad",
            ProductionYear = 2008,
            ProviderIds = new Dictionary<string, string> { ["Tvdb"] = "81189" },
        };

        var mockProvider = new Mock<IProviderManager>();
        mockProvider
            .SetupSequence(pm => pm.GetRemoteSearchResults<Series, SeriesInfo>(
                It.IsAny<RemoteSearchQuery<SeriesInfo>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<RemoteSearchResult>())
            .ReturnsAsync(new[] { fallbackResult });

        var cache = new MetadataCache(NullLogger<MetadataCache>.Instance);
        var svc = new MetadataLookupService(mockProvider.Object, cache, NullLogger<MetadataLookupService>.Instance);

        var result = await svc.LookupSeriesTvdbIdAsync("Breaking Bad", 2012, CancellationToken.None);

        result.Should().Be(81189);
        mockProvider.Verify(
            pm => pm.GetRemoteSearchResults<Series, SeriesInfo>(
                It.IsAny<RemoteSearchQuery<SeriesInfo>>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task LookupSeriesTvdbIdAsync_FallbackDisabled_DoesNotRetry()
    {
        InitPlugin(new PluginConfiguration
        {
            EnableMetadataLookup = true,
            FallbackToYearlessLookup = false,
            LibraryPath = string.Empty,
        });

        var mockProvider = new Mock<IProviderManager>();
        mockProvider
            .Setup(pm => pm.GetRemoteSearchResults<Series, SeriesInfo>(
                It.IsAny<RemoteSearchQuery<SeriesInfo>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<RemoteSearchResult>());

        var cache = new MetadataCache(NullLogger<MetadataCache>.Instance);
        var svc = new MetadataLookupService(mockProvider.Object, cache, NullLogger<MetadataLookupService>.Instance);

        var result = await svc.LookupSeriesTvdbIdAsync("Breaking Bad", 2012, CancellationToken.None);

        result.Should().BeNull();
        mockProvider.Verify(
            pm => pm.GetRemoteSearchResults<Series, SeriesInfo>(
                It.IsAny<RemoteSearchQuery<SeriesInfo>>(), It.IsAny<CancellationToken>()),
            Times.Once());
    }

    [Fact]
    public async Task LookupSeriesTvdbIdAsync_FallbackEnabled_NoDoubleCallWhenYearAlreadyNull()
    {
        InitPlugin(new PluginConfiguration
        {
            EnableMetadataLookup = true,
            FallbackToYearlessLookup = true,
            LibraryPath = string.Empty,
        });

        var mockProvider = new Mock<IProviderManager>();
        mockProvider
            .Setup(pm => pm.GetRemoteSearchResults<Series, SeriesInfo>(
                It.IsAny<RemoteSearchQuery<SeriesInfo>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<RemoteSearchResult>());

        var cache = new MetadataCache(NullLogger<MetadataCache>.Instance);
        var svc = new MetadataLookupService(mockProvider.Object, cache, NullLogger<MetadataLookupService>.Instance);

        var result = await svc.LookupSeriesTvdbIdAsync("Breaking Bad", null, CancellationToken.None);

        result.Should().BeNull();
        mockProvider.Verify(
            pm => pm.GetRemoteSearchResults<Series, SeriesInfo>(
                It.IsAny<RemoteSearchQuery<SeriesInfo>>(), It.IsAny<CancellationToken>()),
            Times.Once());
    }

    [Fact]
    public async Task LookupSeriesTvdbIdAsync_FallbackEnabled_CachesFallbackNull_AvoidingRepeatCalls()
    {
        InitPlugin(new PluginConfiguration
        {
            EnableMetadataLookup = true,
            FallbackToYearlessLookup = true,
            LibraryPath = string.Empty,
        });

        var mockProvider = new Mock<IProviderManager>();
        mockProvider
            .Setup(pm => pm.GetRemoteSearchResults<Series, SeriesInfo>(
                It.IsAny<RemoteSearchQuery<SeriesInfo>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<RemoteSearchResult>());

        var cache = new MetadataCache(NullLogger<MetadataCache>.Instance);
        var svc = new MetadataLookupService(mockProvider.Object, cache, NullLogger<MetadataLookupService>.Instance);

        await svc.LookupSeriesTvdbIdAsync("Unknown Series", 2020, CancellationToken.None);
        await svc.LookupSeriesTvdbIdAsync("Unknown Series", null, CancellationToken.None);

        mockProvider.Verify(
            pm => pm.GetRemoteSearchResults<Series, SeriesInfo>(
                It.IsAny<RemoteSearchQuery<SeriesInfo>>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    // === GitHub #185: results of all providers come back one provider after another ===

    private static RemoteSearchResult Result(string name, int year, string idName, string id) => new()
    {
        Name = name,
        ProductionYear = year,
        ProviderIds = new Dictionary<string, string> { [idName] = id },
    };

    [Fact]
    public async Task LookupSeriesTvdbIdAsync_TheMovieDbAnswersFirst_UsesTheTvdbResultFurtherDown()
    {
        InitPlugin(new PluginConfiguration { EnableMetadataLookup = true, LibraryPath = string.Empty });
        var mockProvider = new Mock<IProviderManager>();
        mockProvider
            .Setup(pm => pm.GetRemoteSearchResults<Series, SeriesInfo>(It.IsAny<RemoteSearchQuery<SeriesInfo>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[]
            {
                // What Jellyfin returns with TheMovieDb ahead of TheTVDB: its hits carry no TVDb ID.
                Result("Fuller House", 2016, "Tmdb", "63623"),
                Result("Full House", 1987, "Tmdb", "4313"),
                Result("Fuller House", 2016, "Tvdb", "301236"),
            });
        var svc = new MetadataLookupService(mockProvider.Object, new MetadataCache(NullLogger<MetadataCache>.Instance), NullLogger<MetadataLookupService>.Instance);

        var result = await svc.LookupSeriesTvdbIdAsync("Fuller House", null, CancellationToken.None);

        result.Should().Be(301236, "the old code read only the first result and gave up");
    }

    [Fact]
    public async Task LookupSeriesTvdbIdAsync_TheChosenResultIsStillCheckedForAFalsePositive()
    {
        InitPlugin(new PluginConfiguration { EnableMetadataLookup = true, LibraryPath = string.Empty });
        var mockProvider = new Mock<IProviderManager>();
        mockProvider
            .Setup(pm => pm.GetRemoteSearchResults<Series, SeriesInfo>(It.IsAny<RemoteSearchQuery<SeriesInfo>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[]
            {
                Result("Ghostwriter", 2019, "Tmdb", "90000"),
                Result("Ghostwriter", 1992, "Tvdb", "70000"),
            });
        var svc = new MetadataLookupService(mockProvider.Object, new MetadataCache(NullLogger<MetadataCache>.Instance), NullLogger<MetadataLookupService>.Instance);

        var result = await svc.LookupSeriesTvdbIdAsync("Ghostwriter", 2019, CancellationToken.None);

        result.Should().BeNull("the first TVDb result is 27 years off, and skipping on to a later one would invite wrong matches");
    }

    [Fact]
    public async Task LookupMovieTmdbIdAsync_AnotherProviderAnswersFirst_UsesTheTmdbResult()
    {
        InitPlugin(new PluginConfiguration { EnableMetadataLookup = true, LibraryPath = string.Empty });
        var provider = new Mock<IProviderManager>();
        provider
            .Setup(pm => pm.GetRemoteSearchResults<Movie, MovieInfo>(It.IsAny<RemoteSearchQuery<MovieInfo>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[]
            {
                Result("Narcos", 2015, "Imdb", "tt2707408"),
                Result("Narcos", 2015, "Tmdb", "63351"),
            });
        var svc = new MetadataLookupService(provider.Object, new MetadataCache(NullLogger<MetadataCache>.Instance), NullLogger<MetadataLookupService>.Instance);

        var result = await svc.LookupMovieTmdbIdAsync("Narcos", 2015, null, null, CancellationToken.None);

        result.Should().Be(63351);
    }

    [Fact]
    public void FirstResultWithId_SkipsResultsWithoutANumericId()
    {
        var results = new[]
        {
            new RemoteSearchResult { Name = "No ids" },
            Result("Bad id", 2000, "Tvdb", "abc"),
            Result("Good", 2000, "Tvdb", "42"),
        };

        var found = MetadataLookupService.FirstResultWithId(results, MetadataProvider.Tvdb, out var id);

        found!.Name.Should().Be("Good");
        id.Should().Be(42);
        MetadataLookupService.FirstResultWithId(results, MetadataProvider.Tmdb, out _).Should().BeNull();
    }

    [Fact]
    public async Task LookupSeriesTvdbIdAsync_NoYear_PrefersTheTvdbResultFromTheBestRankedYear()
    {
        InitPlugin(new PluginConfiguration { EnableMetadataLookup = true, LibraryPath = string.Empty });
        var mockProvider = new Mock<IProviderManager>();
        mockProvider
            .Setup(pm => pm.GetRemoteSearchResults<Series, SeriesInfo>(It.IsAny<RemoteSearchQuery<SeriesInfo>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[]
            {
                // The order Jellyfin 12.1 returned for "Ghostwriter" on a test server.
                Result("Ghostwriter", 2019, "Tmdb", "90000"),
                Result("Ghostwriter", 1992, "Tmdb", "4000"),
                Result("Ghostwriter", 1992, "Tvdb", "70000"),
                Result("Ghostwriter", 2019, "Tvdb", "360000"),
            });
        var svc = new MetadataLookupService(mockProvider.Object, new MetadataCache(NullLogger<MetadataCache>.Instance), NullLogger<MetadataLookupService>.Instance);

        var result = await svc.LookupSeriesTvdbIdAsync("Ghostwriter", null, CancellationToken.None);

        result.Should().Be(360000);
    }

    [Fact]
    public void FirstResultWithId_FallsBackToTheFirstWithTheId_WhenNoneMatchesThePreferredYear()
    {
        var results = new[] { Result("A", 1990, "Tvdb", "1"), Result("B", 1995, "Tvdb", "2") };

        MetadataLookupService.FirstResultWithId(results, MetadataProvider.Tvdb, out var id, 2019);

        id.Should().Be(1);
    }

    [Fact]
    public void IsSeriesMissFromBeforeFix_OnlyOldMissesAreSearchedAgain()
    {
        var current = MetadataLookupService.SeriesSearchVersion;

        MetadataLookupService.IsSeriesMissFromBeforeFix(new MetadataCacheEntry { TvdbId = null, SearchVersion = 0 }).Should().BeTrue();
        MetadataLookupService.IsSeriesMissFromBeforeFix(new MetadataCacheEntry { TvdbId = null, SearchVersion = current }).Should().BeFalse();
        MetadataLookupService.IsSeriesMissFromBeforeFix(new MetadataCacheEntry { TvdbId = 123, SearchVersion = 0 }).Should().BeFalse();
        MetadataLookupService.IsSeriesMissFromBeforeFix(null).Should().BeFalse();
    }

    [Fact]
    public async Task LookupSeriesTvdbIdAsync_MissCachedByTheOldSearch_IsSearchedAgain()
    {
        InitPlugin(new PluginConfiguration { EnableMetadataLookup = true, LibraryPath = string.Empty });
        var cache = new MetadataCache(NullLogger<MetadataCache>.Instance);
        cache.Set(MetadataCache.GetSeriesKey("Harlots", null), new MetadataCacheEntry { TvdbId = null });
        var mockProvider = new Mock<IProviderManager>();
        mockProvider
            .Setup(pm => pm.GetRemoteSearchResults<Series, SeriesInfo>(It.IsAny<RemoteSearchQuery<SeriesInfo>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { Result("Harlots", 2017, "Tmdb", "71694"), Result("Harlots", 2017, "Tvdb", "318434") });
        var svc = new MetadataLookupService(mockProvider.Object, cache, NullLogger<MetadataLookupService>.Instance);

        var result = await svc.LookupSeriesTvdbIdAsync("Harlots", null, CancellationToken.None);

        result.Should().Be(318434);
    }

    [Fact]
    public async Task LookupSeriesTvdbIdAsync_WithAYear_PrefersTheResultFromThatYear()
    {
        InitPlugin(new PluginConfiguration { EnableMetadataLookup = true, LibraryPath = string.Empty });
        var mockProvider = new Mock<IProviderManager>();
        mockProvider
            .Setup(pm => pm.GetRemoteSearchResults<Series, SeriesInfo>(It.IsAny<RemoteSearchQuery<SeriesInfo>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[]
            {
                // Both would pass the two-year false-positive check; the one from the searched
                // year is chosen over the higher-ranked one (PR #187 review).
                Result("Foo", 2018, "Tvdb", "1"),
                Result("Foo", 2020, "Tvdb", "2"),
            });
        var svc = new MetadataLookupService(mockProvider.Object, new MetadataCache(NullLogger<MetadataCache>.Instance), NullLogger<MetadataLookupService>.Instance);

        var result = await svc.LookupSeriesTvdbIdAsync("Foo", 2020, CancellationToken.None);

        result.Should().Be(2);
    }

    [Fact]
    public async Task LookupMovieTmdbIdAsync_ProviderFallbackOverridesDisabledGlobalSetting()
    {
        InitPlugin(new PluginConfiguration
        {
            EnableMetadataLookup = true,
            FallbackToYearlessLookup = false,
            LibraryPath = string.Empty,
        });

        var mockProvider = new Mock<IProviderManager>();
        mockProvider
            .SetupSequence(pm => pm.GetRemoteSearchResults<Movie, MovieInfo>(
                It.IsAny<RemoteSearchQuery<MovieInfo>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<RemoteSearchResult>())
            .ReturnsAsync(new[] { Result("Štúr", 2026, "Tmdb", "1588316") });

        var svc = new MetadataLookupService(mockProvider.Object, new MetadataCache(NullLogger<MetadataCache>.Instance), NullLogger<MetadataLookupService>.Instance);

        var result = await svc.LookupMovieTmdbIdAsync("Štúr", 2024, null, null, CancellationToken.None, fallbackToYearlessLookup: true);

        result.Should().Be(1588316);
        mockProvider.Verify(
            pm => pm.GetRemoteSearchResults<Movie, MovieInfo>(
                It.IsAny<RemoteSearchQuery<MovieInfo>>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task LookupSeriesTvdbIdAsync_ProviderFallbackOverridesDisabledGlobalSetting()
    {
        InitPlugin(new PluginConfiguration
        {
            EnableMetadataLookup = true,
            FallbackToYearlessLookup = false,
            LibraryPath = string.Empty,
        });

        var mockProvider = new Mock<IProviderManager>();
        mockProvider
            .SetupSequence(pm => pm.GetRemoteSearchResults<Series, SeriesInfo>(
                It.IsAny<RemoteSearchQuery<SeriesInfo>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<RemoteSearchResult>())
            .ReturnsAsync(new[] { Result("Foo", 2018, "Tvdb", "12345") });

        var svc = new MetadataLookupService(mockProvider.Object, new MetadataCache(NullLogger<MetadataCache>.Instance), NullLogger<MetadataLookupService>.Instance);

        var result = await svc.LookupSeriesTvdbIdAsync("Foo", 2019, CancellationToken.None, fallbackToYearlessLookup: true);

        result.Should().Be(12345);
        mockProvider.Verify(
            pm => pm.GetRemoteSearchResults<Series, SeriesInfo>(
                It.IsAny<RemoteSearchQuery<SeriesInfo>>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }
}
