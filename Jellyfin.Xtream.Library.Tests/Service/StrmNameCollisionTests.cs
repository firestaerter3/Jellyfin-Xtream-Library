// Copyright (C) 2024  Roland Breitschaft
//
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Jellyfin.Xtream.Library.Client;
using Jellyfin.Xtream.Library.Client.Models;
using Jellyfin.Xtream.Library.Service;
using Jellyfin.Xtream.Library.Tests.Helpers;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

/// <summary>
/// Two provider streams that share a title and a recognised quality tag produce the same STRM
/// file name, because the name is built from the folder name and the version label alone. Before
/// the guard, the second stream silently overwrote the first: the File.Exists branch compares the
/// file contents against a stream URL that embeds the stream id, so it can never match across two
/// different streams and always fell through to the overwrite. Nothing was logged and no counter
/// moved, and with SyncParallelism above 1 the surviving stream flipped between runs (GitHub #74).
/// </summary>
[Collection("PluginSingletonTests")]
public class StrmNameCollisionTests : IDisposable
{
    private readonly string _libraryPath;
    private readonly Mock<IXtreamClient> _client = new();
    private readonly List<string> _log = [];
    private readonly Mock<IMetadataLookupService> _lookup = new();
    private bool _metadataLookup;
    private Action<ProviderConfig>? _configure;
    private int? _failCategoryId;
    private StrmSyncService? _lastService;
    private DateTime? _seriesLastModified;

    private sealed class ListLogger(List<string> sink) : Microsoft.Extensions.Logging.ILogger<StrmSyncService>
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => sink.Add($"[{logLevel}] {formatter(state, exception)}");
    }

    public StrmNameCollisionTests()
    {
        _libraryPath = Path.Combine(Path.GetTempPath(), "xtream-collision-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_libraryPath);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_libraryPath))
            {
                Directory.Delete(_libraryPath, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best effort; a leftover temp directory must not fail the suite.
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task TwoStreamsSharingTitleAndQualityTag_BothAreKeptTheLowestIdAsPrimary()
    {
        // Both resolve to "Duplicate Movie (2024)" with version label "FHD", so both want
        // "Duplicate Movie (2024) - FHD.strm". The lowest id keeps that name, the other keeps its own file
        // next to it, tagged with its stream id, so neither version is lost.
        var result = await RunMovieSyncAsync(
            new StreamInfo { StreamId = 100, Name = "Duplicate Movie (2024) - [FHD]", ContainerExtension = "mp4" },
            new StreamInfo { StreamId = 200, Name = "Duplicate Movie (2024) - [FHD]", ContainerExtension = "mp4" })
            .ConfigureAwait(true);

        var movieFolder = Path.Combine(_libraryPath, "Movies", "Duplicate Movie (2024)");
        var written = Directory.GetFiles(movieFolder, "*.strm");
        written.Should().HaveCount(2);
        result.MovieNameCollisions.Should().Be(0, "the second stream is an alternative, not a collision");
        result.MoviesCreated.Should().Be(2);
        result.Errors.Should().Be(0);

        var primary = Path.Combine(movieFolder, "Duplicate Movie (2024) - FHD.strm");
        (await StreamIdOfAsync(primary).ConfigureAwait(true)).Should().Be(100, "the lowest stream id gets the plain name");
        var alternative = Path.Combine(movieFolder, "Duplicate Movie (2024) - FHD - 200.strm");
        File.Exists(alternative).Should().BeTrue();
        (await StreamIdOfAsync(alternative).ConfigureAwait(true)).Should().Be(200);
    }

    private static async Task<int?> StreamIdOfAsync(string strmPath)
        => StrmSyncService.ParseMovieStreamId(await File.ReadAllTextAsync(strmPath).ConfigureAwait(true));

    // Same-title streams without an id: the primary is named like the folder, the alternative
    // carries its stream id, and who is which does not change from one run to the next.
    [Fact]
    public async Task SameTitleStreams_KeepTheirRolesOnEveryRun()
    {
        StreamInfo[] Streams() =>
        [
            new StreamInfo { StreamId = 100, Name = "Twin Movie (2024)", ContainerExtension = "mp4" },
            new StreamInfo { StreamId = 200, Name = "Twin Movie (2024)", ContainerExtension = "mp4" },
        ];

        await RunMovieSyncAsync(Streams(), useShippedDefaults: false).ConfigureAwait(true);
        var folder = Path.Combine(_libraryPath, "Movies", "Twin Movie (2024)");
        var primary = Path.Combine(folder, "Twin Movie (2024).strm");
        var firstPrimary = await StreamIdOfAsync(primary).ConfigureAwait(true);

        foreach (bool shipped in new[] { false, true, false })
        {
            var again = await RunMovieSyncAsync(Streams(), useShippedDefaults: shipped, cleanupOrphans: true).ConfigureAwait(true);
            again.MovieNameCollisions.Should().Be(0);
            (await StreamIdOfAsync(primary).ConfigureAwait(true)).Should().Be(firstPrimary);
            Directory.GetFiles(folder, "*.strm").Should().HaveCount(2);
        }
    }

    // The primary leaves the provider: its file is cleaned up as an orphan and the alternative takes
    // the folder's name, in a full sync and in an incremental one that skips the unchanged stream.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhenThePrimaryLeaves_TheAlternativeBecomesThePrimary(bool incremental)
    {
        StreamInfo Stream(int id) => new() { StreamId = id, Name = "Twin Movie (2024)", ContainerExtension = "mp4" };

        await RunMovieSyncAsync([Stream(100), Stream(200)], useShippedDefaults: incremental).ConfigureAwait(true);
        var folder = Path.Combine(_libraryPath, "Movies", "Twin Movie (2024)");
        var primary = Path.Combine(folder, "Twin Movie (2024).strm");
        int leaving = (await StreamIdOfAsync(primary).ConfigureAwait(true))!.Value;
        int staying = leaving == 100 ? 200 : 100;

        var result = await RunMovieSyncAsync([Stream(staying)], useShippedDefaults: incremental, cleanupOrphans: true).ConfigureAwait(true);

        Directory.GetFiles(folder, "*.strm").Select(Path.GetFileName).Should().Equal("Twin Movie (2024).strm");
        (await StreamIdOfAsync(primary).ConfigureAwait(true)).Should().Be(staying);
        result.MovieNameCollisions.Should().Be(0);

        // The next run recognises the promoted file as the stream's own instead of adding a second one.
        await RunMovieSyncAsync([Stream(staying)], useShippedDefaults: incremental, cleanupOrphans: true).ConfigureAwait(true);
        Directory.GetFiles(folder, "*.strm").Select(Path.GetFileName).Should().Equal("Twin Movie (2024).strm");
    }

    [Fact]
    public async Task WhenAnAlternativeLeaves_ItsFileIsCleanedUpAndThePrimaryStays()
    {
        StreamInfo Stream(int id) => new() { StreamId = id, Name = "Twin Movie (2024)", ContainerExtension = "mp4" };

        await RunMovieSyncAsync([Stream(100), Stream(200)], useShippedDefaults: true).ConfigureAwait(true);
        var folder = Path.Combine(_libraryPath, "Movies", "Twin Movie (2024)");
        var primary = Path.Combine(folder, "Twin Movie (2024).strm");
        int staying = (await StreamIdOfAsync(primary).ConfigureAwait(true))!.Value;

        await RunMovieSyncAsync([Stream(staying)], useShippedDefaults: true, cleanupOrphans: true).ConfigureAwait(true);

        Directory.GetFiles(folder, "*.strm").Select(Path.GetFileName).Should().Equal("Twin Movie (2024).strm");
        (await StreamIdOfAsync(primary).ConfigureAwait(true)).Should().Be(staying);
    }

    // Cleanup is off, so the departed primary's file is deliberately kept; nothing may overwrite it.
    [Fact]
    public async Task WithCleanupOff_AStalePrimaryIsNotReplacedByAnAlternative()
    {
        StreamInfo Stream(int id) => new() { StreamId = id, Name = "Twin Movie (2024)", ContainerExtension = "mp4" };

        await RunMovieSyncAsync([Stream(100), Stream(200)], useShippedDefaults: false).ConfigureAwait(true);
        var folder = Path.Combine(_libraryPath, "Movies", "Twin Movie (2024)");
        var primary = Path.Combine(folder, "Twin Movie (2024).strm");
        int leaving = (await StreamIdOfAsync(primary).ConfigureAwait(true))!.Value;
        int staying = leaving == 100 ? 200 : 100;

        await RunMovieSyncAsync([Stream(staying)], useShippedDefaults: false, cleanupOrphans: false).ConfigureAwait(true);

        (await StreamIdOfAsync(primary).ConfigureAwait(true)).Should().Be(leaving);
        File.Exists(Path.Combine(folder, $"Twin Movie (2024) - {staying}.strm")).Should().BeTrue();
    }

    // The same rule for a TMDB group: when the owner leaves, the guest takes the folder's name and
    // is the owner on the next run, so it is not written a second time as a guest.
    [Fact]
    public async Task WhenAGroupOwnerLeaves_TheGuestBecomesTheOwnerOnEveryLaterRun()
    {
        VodInfoWithTmdbId(100, "42");
        VodInfoWithTmdbId(200, "42");
        await RunMovieSyncAsync(
            [
                new StreamInfo { StreamId = 100, Name = "Alpha Movie (2024)", ContainerExtension = "mp4" },
                new StreamInfo { StreamId = 200, Name = "Beta Movie (2024)", ContainerExtension = "mp4" },
            ],
            useShippedDefaults: false,
            groupByTmdbId: true).ConfigureAwait(true);

        var folder = Path.Combine(_libraryPath, "Movies", "Alpha Movie (2024) [tmdbid-42]");
        var primary = Path.Combine(folder, "Alpha Movie (2024) [tmdbid-42].strm");

        for (int run = 0; run < 3; run++)
        {
            await RunMovieSyncAsync(
                [new StreamInfo { StreamId = 200, Name = "Beta Movie (2024)", ContainerExtension = "mp4" }],
                useShippedDefaults: run == 1,
                groupByTmdbId: true,
                cleanupOrphans: true).ConfigureAwait(true);

            Directory.GetFiles(folder, "*.strm").Select(Path.GetFileName).Should().Equal("Alpha Movie (2024) [tmdbid-42].strm");
            (await StreamIdOfAsync(primary).ConfigureAwait(true)).Should().Be(200);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LanguageLabelledGroup_EachVersionKeepsItsOwnLabelWithoutStreamId(bool englishOwnsTheFolder)
    {
        // Version picker shows the part after the shared prefix: "DE", "EN", "DE 4K" — not "EN - 200".
        int de = englishOwnsTheFolder ? 300 : 100, en = englishOwnsTheFolder ? 100 : 300, de4k = 500;
        foreach (var id in new[] { de, en, de4k })
        {
            VodInfoWithTmdbId(id, "42");
        }

        var categories = new (int Id, string Name, StreamInfo[] Streams)[]
        {
            (1, "DE - Kino", [Movie(de, "DE - The Film (2024)"), Movie(de4k, "DE - The Film (2024) 4K")]),
            (2, "NF - Action", [Movie(en, "EN - The Film (2024)")]),
        };

        for (int run = 0; run < 2; run++)
        {
            await RunLanguageSyncAsync(categories, incremental: run == 1).ConfigureAwait(true);

            var folder = Path.Combine(_libraryPath, "Movies", "The Film (2024) [tmdbid-42]");
            Directory.GetFiles(folder, "*.strm").Select(Path.GetFileName).Order(StringComparer.Ordinal).Should().Equal(
                "The Film (2024) [tmdbid-42] - DE 4K.strm",
                "The Film (2024) [tmdbid-42] - DE.strm",
                "The Film (2024) [tmdbid-42] - EN.strm");
            (await StreamIdOfAsync(Path.Combine(folder, "The Film (2024) [tmdbid-42] - DE.strm")).ConfigureAwait(true)).Should().Be(de);
            (await StreamIdOfAsync(Path.Combine(folder, "The Film (2024) [tmdbid-42] - EN.strm")).ConfigureAwait(true)).Should().Be(en);
        }
    }

    [Fact]
    public async Task LanguageLabelledGroup_TwoStreamsWithTheSameLabel_TheSecondKeepsItsStreamId()
    {
        VodInfoWithTmdbId(100, "42");
        VodInfoWithTmdbId(200, "42");
        VodInfoWithTmdbId(300, "42");
        await RunLanguageSyncAsync(
            [
                (1, "DE - Kino", [Movie(100, "DE - The Film (2024)")]),
                (2, "NF - Action", [Movie(200, "NF - The Film (2024)")]),
                (3, "AMZ - Action", [Movie(300, "AMZ - The Film (2024)")]),
            ],
            incremental: false).ConfigureAwait(true);

        var folder = Path.Combine(_libraryPath, "Movies", "The Film (2024) [tmdbid-42]");
        Directory.GetFiles(folder, "*.strm").Select(Path.GetFileName).Order(StringComparer.Ordinal).Should().Equal(
            "The Film (2024) [tmdbid-42] - DE.strm",
            "The Film (2024) [tmdbid-42] - EN - 300.strm",
            "The Film (2024) [tmdbid-42] - EN.strm");
    }

    [Fact]
    public async Task LanguageLabel_UsesAPreferredCategoryFromALaterBatch()
    {
        // Batches of one category: the stream first turns up under NF, its DE category comes later.
        _configure = p => p.CategoryBatchSize = 1;
        await RunLanguageSyncAsync(
            [
                (1, "NF - Top", [Movie(700, "Other Film (2023)")]),
                (2, "DE - Netflix", [Movie(700, "Other Film (2023)")]),
            ],
            incremental: false).ConfigureAwait(true);

        Directory.GetFiles(Path.Combine(_libraryPath, "Movies"), "*.strm", SearchOption.AllDirectories)
            .Select(Path.GetFileName).Should().Equal("Other Film (2023) - DE.strm");

        // The listings read ahead for the labels are the ones the batches use: no category is asked twice.
        _client.Verify(c => c.GetVodStreamsByCategoryAsync(It.IsAny<ConnectionInfo>(), 1, It.IsAny<CancellationToken>()), Times.Once);
        _client.Verify(c => c.GetVodStreamsByCategoryAsync(It.IsAny<ConnectionInfo>(), 2, It.IsAny<CancellationToken>()), Times.Once);
    }

    // Turning labels on in an existing library renames every movie file. The plain file a stream wrote
    // before must go when its labelled one is written: orphan cleanup may be off, held back by the
    // safety threshold, or protect the file because its URL is still the stream's (CodeRabbit).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TurningLabelsOn_ReplacesEachStreamsPlainFileWithoutCleanup(bool incremental)
    {
        VodInfoWithTmdbId(100, "42");
        VodInfoWithTmdbId(300, "42");
        (int Id, string Name, StreamInfo[] Streams)[] categories =
        [
            (1, "DE - Kino", [Movie(100, "DE - The Film (2024)"), Movie(500, "DE - Solo Film (2020)")]),
            (2, "NF - Action", [Movie(300, "EN - The Film (2024)")]),
        ];

        _configure = p =>
        {
            p.VersionLanguageRules = string.Empty;
            p.VersionLanguageDefault = string.Empty;
        };
        await RunLanguageSyncAsync(categories, incremental).ConfigureAwait(true);
        var folder = Path.Combine(_libraryPath, "Movies", "The Film (2024) [tmdbid-42]");
        var solo = Path.Combine(_libraryPath, "Movies", "Solo Film (2020)");
        Directory.GetFiles(folder, "*.strm").Select(Path.GetFileName).Order(StringComparer.Ordinal).Should().Equal(
            "The Film (2024) [tmdbid-42] - 300.strm",
            "The Film (2024) [tmdbid-42].strm");

        _configure = null;
        await RunLanguageSyncAsync(categories, incremental, cleanupOrphans: false).ConfigureAwait(true);

        Directory.GetFiles(folder, "*.strm").Select(Path.GetFileName).Order(StringComparer.Ordinal).Should().Equal(
            "The Film (2024) [tmdbid-42] - DE.strm",
            "The Film (2024) [tmdbid-42] - EN.strm");
        (await StreamIdOfAsync(Path.Combine(folder, "The Film (2024) [tmdbid-42] - DE.strm")).ConfigureAwait(true)).Should().Be(100);
        (await StreamIdOfAsync(Path.Combine(folder, "The Film (2024) [tmdbid-42] - EN.strm")).ConfigureAwait(true)).Should().Be(300);
        Directory.GetFiles(solo, "*.strm").Select(Path.GetFileName).Should().Equal("Solo Film (2020) - DE.strm");
    }

    // A changed rule renames the stream's file. The file with the old label must go when the new one is
    // written: with the threshold holding cleanup back it would stay, and every later unchanged run
    // would protect it because its URL is still the stream's (CodeRabbit).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangingALabel_ReplacesTheStreamsOldLabelledFileWithoutCleanup(bool incremental)
    {
        VodInfoWithTmdbId(100, "42");
        VodInfoWithTmdbId(300, "42");
        (int Id, string Name, StreamInfo[] Streams)[] categories =
        [
            (1, "DE - Kino", [Movie(100, "DE - The Film (2024)"), Movie(500, "DE - Solo Film (2020)")]),
            (2, "NF - Action", [Movie(300, "EN - The Film (2024)")]),
        ];
        await RunLanguageSyncAsync(categories, incremental).ConfigureAwait(true);
        var folder = Path.Combine(_libraryPath, "Movies", "The Film (2024) [tmdbid-42]");
        var solo = Path.Combine(_libraryPath, "Movies", "Solo Film (2020)");
        Directory.GetFiles(solo, "*.strm").Select(Path.GetFileName).Should().Equal("Solo Film (2020) - DE.strm");

        _configure = p => p.VersionLanguageRules = "^DE\\b=GER";
        await RunLanguageSyncAsync(categories, incremental, cleanupOrphans: false).ConfigureAwait(true);

        Directory.GetFiles(folder, "*.strm").Select(Path.GetFileName).Order(StringComparer.Ordinal).Should().Equal(
            "The Film (2024) [tmdbid-42] - EN.strm",
            "The Film (2024) [tmdbid-42] - GER.strm");
        (await StreamIdOfAsync(Path.Combine(folder, "The Film (2024) [tmdbid-42] - GER.strm")).ConfigureAwait(true)).Should().Be(100);
        Directory.GetFiles(solo, "*.strm").Select(Path.GetFileName).Should().Equal("Solo Film (2020) - GER.strm");
    }

    // Turning labels off is a rename as well: the labelled file goes when the plain one is written.
    [Fact]
    public async Task TurningLabelsOff_ReplacesTheStreamsLabelledFileWithoutCleanup()
    {
        VodInfoWithTmdbId(100, "42");
        (int Id, string Name, StreamInfo[] Streams)[] categories = [(1, "DE - Kino", [Movie(100, "DE - The Film (2024)")])];
        await RunLanguageSyncAsync(categories, incremental: true).ConfigureAwait(true);
        var folder = Path.Combine(_libraryPath, "Movies", "The Film (2024) [tmdbid-42]");
        Directory.GetFiles(folder, "*.strm").Select(Path.GetFileName).Should().Equal("The Film (2024) [tmdbid-42] - DE.strm");

        _configure = p =>
        {
            p.VersionLanguageRules = string.Empty;
            p.VersionLanguageDefault = string.Empty;
        };
        await RunLanguageSyncAsync(categories, incremental: true, cleanupOrphans: false).ConfigureAwait(true);

        Directory.GetFiles(folder, "*.strm").Select(Path.GetFileName).Should().Equal("The Film (2024) [tmdbid-42].strm");
    }

    // A run with movie sync off still saves the current config fingerprint. When the label settings
    // changed in that run, the run that turns movies back on sees no fingerprint change and skips
    // every unchanged movie, so the files keep their old names (CodeRabbit).
    [Fact]
    public async Task LabelSettingsChangedWhileMovieSyncWasOff_StillRenameTheFiles_WhenSyncIsBackOn()
    {
        VodInfoWithTmdbId(100, "42");
        (int Id, string Name, StreamInfo[] Streams)[] categories = [(1, "DE - Kino", [Movie(100, "DE - The Film (2024)")])];
        await RunLanguageSyncAsync(categories, incremental: true).ConfigureAwait(true);
        var folder = Path.Combine(_libraryPath, "Movies", "The Film (2024) [tmdbid-42]");
        Directory.GetFiles(folder, "*.strm").Select(Path.GetFileName).Should().Equal("The Film (2024) [tmdbid-42] - DE.strm");

        _configure = p => p.VersionLanguageRules = "^DE\\b=GER";
        await RunLanguageSyncAsync(categories, incremental: true, cleanupOrphans: false, syncMovies: false).ConfigureAwait(true);
        Directory.GetFiles(folder, "*.strm").Select(Path.GetFileName).Should().ContainSingle().Which.Should().Be("The Film (2024) [tmdbid-42] - DE.strm", "nothing is written while movie sync is off");

        await RunLanguageSyncAsync(categories, incremental: true, cleanupOrphans: false).ConfigureAwait(true);

        Directory.GetFiles(folder, "*.strm").Select(Path.GetFileName).Should().Equal("The Film (2024) [tmdbid-42] - GER.strm");
    }

    // Only the stream's own plain file goes. One whose URL names another stream answers to cleanup.
    [Fact]
    public async Task TurningLabelsOn_LeavesAPlainFileOfAnotherStreamAlone()
    {
        var foreign = WriteMainStrm(Path.Combine(_libraryPath, "Movies", "Solo Film (2020)", "Solo Film (2020).strm"), 999);

        await RunLanguageSyncAsync([(1, "DE - Kino", [Movie(500, "DE - Solo Film (2020)")])], incremental: false).ConfigureAwait(true);

        File.Exists(foreign).Should().BeTrue();
        (await StreamIdOfAsync(foreign).ConfigureAwait(true)).Should().Be(999);
        File.Exists(Path.Combine(_libraryPath, "Movies", "Solo Film (2020)", "Solo Film (2020) - DE.strm")).Should().BeTrue();
    }

    // Labels tell the versions of a grouped film apart. With grouping off there are no versions to
    // tell apart, so rules left in the settings must not rename the files (CodeRabbit).
    [Fact]
    public async Task WithGroupingOff_LanguageRulesLeaveTheFileNamesAlone()
    {
        _configure = p =>
        {
            p.VersionLanguageRules = "^DE\\b=DE";
            p.VersionLanguageDefault = "EN";
        };

        await RunMovieSyncAsync([Movie(700, "DE - Other Film (2023)")], useShippedDefaults: false, groupByTmdbId: false).ConfigureAwait(true);

        Directory.GetFiles(Path.Combine(_libraryPath, "Movies"), "*.strm", SearchOption.AllDirectories)
            .Select(Path.GetFileName).Should().Equal("Other Film (2023).strm");
    }

    // With grouping off the rules label nothing, so they must not reorder the category batches either:
    // with one category per batch, the batch a stream first turns up in decides its mapped folder (CodeRabbit).
    [Fact]
    public async Task WithGroupingOff_LanguageRulesLeaveTheCategoryOrderAlone()
    {
        var film = Movie(700, "Other Film (2023)");
        _client.Setup(c => c.GetVodCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Category { CategoryId = 1, CategoryName = "Kids" }, new Category { CategoryId = 2, CategoryName = "Other" }]);
        _client.Setup(c => c.GetVodStreamsByCategoryAsync(It.IsAny<ConnectionInfo>(), 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new StreamInfo { StreamId = 700, Name = film.Name, ContainerExtension = "mp4", CategoryId = 1 }]);
        _client.Setup(c => c.GetVodStreamsByCategoryAsync(It.IsAny<ConnectionInfo>(), 2, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new StreamInfo { StreamId = 700, Name = film.Name, ContainerExtension = "mp4", CategoryId = 2 }]);
        _configure = p =>
        {
            p.CategoryBatchSize = 1;
            p.MovieFolderMode = "Multiple";
            p.MovieFolderMappings = KidsAndOther;
            p.VersionLanguageRules = "^Other=EN";
        };

        await RunSyncAsync(syncMovies: true, syncSeries: false, useShippedDefaults: false, providerCount: 1, proactiveMediaInfo: false, groupByTmdbId: false, cleanupOrphans: false).ConfigureAwait(true);

        StrmFiles("Movies").Should().ContainSingle().Which.Should().StartWith("Kids", "the provider's category order decides, not a rule that labels nothing");
    }

    // The batch a stream first turns up in decides its mapped folder. Adding a rule must only change the
    // label, read over all of the stream's categories, and leave the folder alone: before, the rules
    // reordered the batches, moving a film from Kids/ to German/ and cleaning up the old copy with its
    // watched state (firestaerter3 on #201).
    [Fact]
    public async Task AddingALanguageRule_LabelsTheFilmButLeavesItInItsMappedFolder()
    {
        var categories = new (int Id, string Name, StreamInfo[] Streams)[]
        {
            (1, "Kids", [Movie(700, "Other Film (2023)")]),
            (2, "DE - Kino", [Movie(700, "Other Film (2023)")]),
        };
        _configure = p =>
        {
            p.CategoryBatchSize = 1;
            p.MovieFolderMode = "Multiple";
            p.MovieFolderMappings = "Kids=1\nGerman=2";
            p.VersionLanguageRules = string.Empty;
            p.VersionLanguageDefault = string.Empty;
        };
        await RunLanguageSyncAsync(categories, incremental: true, cleanupOrphans: true).ConfigureAwait(true);
        StrmFiles("Movies").Should().Equal(Path.Combine("Kids", "Other Film (2023)", "Other Film (2023).strm"));

        _configure = p =>
        {
            p.CategoryBatchSize = 1;
            p.MovieFolderMode = "Multiple";
            p.MovieFolderMappings = "Kids=1\nGerman=2";
        };
        await RunLanguageSyncAsync(categories, incremental: true, cleanupOrphans: true).ConfigureAwait(true);

        StrmFiles("Movies").Should().Equal(Path.Combine("Kids", "Other Film (2023)", "Other Film (2023) - DE.strm"));
    }

    // Turning labels on renames every film, and the old files are removed as the new ones are written.
    // Those removed files must not count as orphans: they made the whole library look gone, so the
    // safety threshold held back cleanup for that run and films that really left stayed. They still
    // count towards the library the threshold measures against: 11 of 100 films leaving is 11%, not
    // 11 of the 11 files left over (CodeRabbit on #201).
    [Fact]
    public async Task TurningLabelsOn_RemovedPlainFiles_DoNotCountAsOrphans()
    {
        var films = Enumerable.Range(0, 89).Select(i => Movie(600 + i, $"Film {i} (2020)")).ToArray();
        var gone = Enumerable.Range(0, 11).Select(i => Movie(800 + i, $"Gone Film {i} (2020)")).ToArray();
        _configure = p =>
        {
            p.VersionLanguageRules = string.Empty;
            p.VersionLanguageDefault = string.Empty;
        };
        await RunLanguageSyncAsync([(1, "Films", [.. films, .. gone])], incremental: false, cleanupOrphans: true).ConfigureAwait(true);
        StrmFiles("Movies").Should().HaveCount(100);

        _configure = null;
        var result = await RunLanguageSyncAsync([(1, "Films", films)], incremental: false, cleanupOrphans: true).ConfigureAwait(true);

        result.MovieOrphansSkipped.Should().Be(0);
        StrmFiles("Movies").Should().BeEquivalentTo(
            Enumerable.Range(0, 89).Select(i => Path.Combine($"Film {i} (2020)", $"Film {i} (2020) - EN.strm")));
    }

    // Rules that label nothing must say why in the log, each once per sync (firestaerter3 on #201).
    [Fact]
    public async Task SkippedAndTimedOutLanguageRules_AreEachLoggedOncePerSync()
    {
        _configure = p => p.VersionLanguageRules = "[unclosed=XX\n^(\\w+\\s?)*$=SLOW\n^DE\\b=DE";

        await RunLanguageSyncAsync(
            [(1, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa!", [Movie(500, "Solo Film (2020)"), Movie(501, "Other Film (2021)")])],
            incremental: false).ConfigureAwait(true);

        _log.Count(l => l.StartsWith("[Warning]", StringComparison.Ordinal) && l.Contains("[unclosed=XX", StringComparison.Ordinal)).Should().Be(1);
        _log.Count(l => l.StartsWith("[Warning]", StringComparison.Ordinal) && l.Contains("^(\\w+\\s?)*$", StringComparison.Ordinal)).Should().Be(1);
        StrmFiles("Movies").Should().BeEquivalentTo(
            Path.Combine("Solo Film (2020)", "Solo Film (2020) - EN.strm"),
            Path.Combine("Other Film (2021)", "Other Film (2021) - EN.strm"));

        // A misconfiguration that is still there is reported again on the next sync.
        await RunLanguageSyncAsync(
            [(1, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa!", [Movie(500, "Solo Film (2020)"), Movie(501, "Other Film (2021)")])],
            incremental: false).ConfigureAwait(true);
        _log.Count(l => l.StartsWith("[Warning]", StringComparison.Ordinal) && l.Contains("[unclosed=XX", StringComparison.Ordinal)).Should().Be(2);
        _log.Count(l => l.StartsWith("[Warning]", StringComparison.Ordinal) && l.Contains("^(\\w+\\s?)*$", StringComparison.Ordinal)).Should().Be(2);
    }

    // With grouping off the rules are not used, so a broken rule left in the settings is not worth a warning.
    [Fact]
    public async Task SkippedLanguageRules_AreNotLogged_WithGroupingOff()
    {
        _configure = p => p.VersionLanguageRules = "[unclosed=XX";

        await RunLanguageSyncAsync([(1, "DE - Kino", [Movie(500, "Solo Film (2020)")])], incremental: false, groupByTmdbId: false).ConfigureAwait(true);

        _log.Should().NotContain(l => l.Contains("[unclosed=XX", StringComparison.Ordinal));
    }

    // A stream's superseded files are only removed because labels rename them. With grouping on and no
    // labels, nothing is renamed, and with cleanup off nothing may be deleted, including a copy the
    // user made by hand that points at the same stream (firestaerter3 on #201).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithGroupingOnAndNoLabels_AnotherFileOfTheSameStreamStays(bool incremental)
    {
        var handMade = WriteMainStrm(Path.Combine(_libraryPath, "Movies", "Solo Film (2020)", "Solo Film (2020) - mine.strm"), 500);
        _configure = p =>
        {
            p.VersionLanguageRules = string.Empty;
            p.VersionLanguageDefault = string.Empty;
        };

        for (int run = 0; run < 2; run++)
        {
            await RunLanguageSyncAsync([(1, "DE - Kino", [Movie(500, "DE - Solo Film (2020)")])], incremental).ConfigureAwait(true);
        }

        File.Exists(handMade).Should().BeTrue("orphan cleanup is off and no label renamed the stream's file");
        File.Exists(Path.Combine(_libraryPath, "Movies", "Solo Film (2020)", "Solo Film (2020).strm")).Should().BeTrue();
    }

    // Labels only apply with grouping on. Turning grouping off with labels still set writes the plain
    // name again, so the labelled file is superseded and must go, or Jellyfin shows the stream twice
    // (firestaerter3 on #201).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TurningGroupingOff_WithLabelsSet_ReplacesTheLabelledFileWithoutCleanup(bool incremental)
    {
        (int Id, string Name, StreamInfo[] Streams)[] categories = [(1, "DE - Kino", [Movie(500, "DE - Solo Film (2020)")])];
        await RunLanguageSyncAsync(categories, incremental).ConfigureAwait(true);
        StrmFiles("Movies").Should().Equal(Path.Combine("Solo Film (2020)", "Solo Film (2020) - DE.strm"));

        await RunLanguageSyncAsync(categories, incremental, groupByTmdbId: false).ConfigureAwait(true);

        StrmFiles("Movies").Should().Equal(Path.Combine("Solo Film (2020)", "Solo Film (2020).strm"));
    }

    // Labels turned off while movie sync was off: the run that turns it back on renames the files, and
    // the labelled ones must still go although labels no longer apply in that run.
    [Fact]
    public async Task LabelsTurnedOffWhileMovieSyncWasOff_TheLabelledFileGoes_WhenSyncIsBackOn()
    {
        (int Id, string Name, StreamInfo[] Streams)[] categories = [(1, "DE - Kino", [Movie(500, "DE - Solo Film (2020)")])];
        await RunLanguageSyncAsync(categories, incremental: true).ConfigureAwait(true);

        _configure = p =>
        {
            p.VersionLanguageRules = string.Empty;
            p.VersionLanguageDefault = string.Empty;
        };
        await RunLanguageSyncAsync(categories, incremental: true, syncMovies: false).ConfigureAwait(true);
        await RunLanguageSyncAsync(categories, incremental: true).ConfigureAwait(true);

        StrmFiles("Movies").Should().Equal(Path.Combine("Solo Film (2020)", "Solo Film (2020).strm"));
    }

    [Theory]
    [InlineData(true, false, false, true)]
    [InlineData(true, null, true, true)]
    [InlineData(false, null, false, false)]
    [InlineData(false, false, false, false)]
    [InlineData(false, true, false, true)]
    [InlineData(false, true, true, false)]
    public void MovieLanguageLabelsWrittenAfterRun_StaysSetUntilEveryFileIsRewritten(bool applyNow, bool? before, bool everyMovieRewritten, bool expected)
    {
        var previous = before is bool b ? new Jellyfin.Xtream.Library.Service.Models.ContentSnapshot { MovieLanguageLabelsWritten = b } : null;
        StrmSyncService.MovieLanguageLabelsWrittenAfterRun(applyNow, previous, everyMovieRewritten).Should().Be(expected);
    }

    // A full run that lists nothing (Multiple folder mode with no category assigned) rewrites nothing,
    // so the files keep their labels and the snapshot must keep saying so (Fable review).
    [Fact]
    public async Task LabelsTurnedOffWhileNothingWasSelected_TheLabelledFileGoes_WhenCategoriesAreBackOn()
    {
        (int Id, string Name, StreamInfo[] Streams)[] categories = [(1, "DE - Kino", [Movie(500, "DE - Solo Film (2020)")])];
        await RunLanguageSyncAsync(categories, incremental: true).ConfigureAwait(true);
        StrmFiles("Movies").Should().Equal(Path.Combine("Solo Film (2020)", "Solo Film (2020) - DE.strm"));

        _configure = p =>
        {
            p.VersionLanguageRules = string.Empty;
            p.VersionLanguageDefault = string.Empty;
            p.MovieFolderMode = "Multiple";
            p.MovieFolderMappings = string.Empty;
        };
        await RunLanguageSyncAsync(categories, incremental: true).ConfigureAwait(true);
        StrmFiles("Movies").Should().ContainSingle().Which.Should().Be(Path.Combine("Solo Film (2020)", "Solo Film (2020) - DE.strm"), "nothing is selected, so nothing is written or removed");

        _configure = p =>
        {
            p.VersionLanguageRules = string.Empty;
            p.VersionLanguageDefault = string.Empty;
        };
        await RunLanguageSyncAsync(categories, incremental: true).ConfigureAwait(true);

        StrmFiles("Movies").Should().Equal(Path.Combine("Solo Film (2020)", "Solo Film (2020).strm"));
    }

    // The listings read ahead for the labels go through the same failure handling as a batch: a
    // category that fails to list keeps its films from the previous run and the others are written.
    [Fact]
    public async Task LanguageLabelReadAhead_AFailingCategory_KeepsItsFilmsAndWritesTheOthers()
    {
        _configure = p => p.CategoryBatchSize = 1;
        (int Id, string Name, StreamInfo[] Streams)[] categories =
        [
            (1, "DE - Kino", [Movie(500, "DE - Solo Film (2020)")]),
            (2, "NF - Action", [Movie(501, "Other Film (2021)")]),
        ];
        await RunLanguageSyncAsync(categories, incremental: true, cleanupOrphans: true).ConfigureAwait(true);

        categories[1] = (2, "NF - Action", null!);
        var result = await RunLanguageSyncAsync(categories, incremental: true, cleanupOrphans: true).ConfigureAwait(true);

        result.MoviesKeptForUnreadCategories.Should().Be(1);
        StrmFiles("Movies").Should().BeEquivalentTo(
            Path.Combine("Solo Film (2020)", "Solo Film (2020) - DE.strm"),
            Path.Combine("Other Film (2021)", "Other Film (2021) - EN.strm"));
        _client.Verify(c => c.GetVodStreamsByCategoryAsync(It.IsAny<ConnectionInfo>(), 2, It.IsAny<CancellationToken>()), Times.Exactly(2), "once per run, failing or not");
    }

    // Once a full run has rewritten every file without labels, the removal stops: a later copy the
    // user makes by hand is theirs again, as before labels were ever turned on.
    [Fact]
    public async Task AfterLabelsAreOffAndEveryFileIsRewritten_AnotherFileOfTheSameStreamStays()
    {
        (int Id, string Name, StreamInfo[] Streams)[] categories = [(1, "DE - Kino", [Movie(500, "DE - Solo Film (2020)")])];
        await RunLanguageSyncAsync(categories, incremental: true).ConfigureAwait(true);
        _configure = p =>
        {
            p.VersionLanguageRules = string.Empty;
            p.VersionLanguageDefault = string.Empty;
        };
        await RunLanguageSyncAsync(categories, incremental: true).ConfigureAwait(true);
        StrmFiles("Movies").Should().Equal(Path.Combine("Solo Film (2020)", "Solo Film (2020).strm"));

        // Without incremental sync and smart skip the stream is written again, which is where the
        // removal would run.
        var handMade = WriteMainStrm(Path.Combine(_libraryPath, "Movies", "Solo Film (2020)", "Solo Film (2020) - mine.strm"), 500);
        await RunLanguageSyncAsync(categories, incremental: false).ConfigureAwait(true);

        File.Exists(handMade).Should().BeTrue();
    }

    [Fact]
    public async Task LanguageLabelledGroup_WhenTheOwnerLeaves_TheGuestKeepsItsFileOnEveryLaterRun()
    {
        VodInfoWithTmdbId(100, "42");
        VodInfoWithTmdbId(300, "42");
        await RunLanguageSyncAsync(
            [(1, "DE - Kino", [Movie(100, "DE - The Film (2024)")]), (2, "NF - Action", [Movie(300, "EN - The Film (2024)")])],
            incremental: false).ConfigureAwait(true);

        var folder = Path.Combine(_libraryPath, "Movies", "The Film (2024) [tmdbid-42]");
        var english = Path.Combine(folder, "The Film (2024) [tmdbid-42] - EN.strm");
        for (int run = 0; run < 3; run++)
        {
            await RunLanguageSyncAsync(
                [(1, "DE - Kino", [Movie(900, "DE - Another Film (2020)")]), (2, "NF - Action", [Movie(300, "EN - The Film (2024)")])],
                incremental: run == 1,
                cleanupOrphans: true).ConfigureAwait(true);

            Directory.GetFiles(folder, "*.strm").Select(Path.GetFileName).Should().Equal("The Film (2024) [tmdbid-42] - EN.strm");
            (await StreamIdOfAsync(english).ConfigureAwait(true)).Should().Be(300);
        }
    }

    // A full sync over an existing tree found each movie's folder by name alone. Two folders with the
    // same name ("The Meg [tmdbid-345940]", "The Meg [tmdbid-615656]") share one cache key, so one of
    // the two streams was written into the other film's folder as a second copy (16.11., 21 streams).
    [Fact]
    public async Task FullSync_KeepsAStreamInTheFolderItsFileIsIn_WhenAnotherFolderSharesItsName()
    {
        VodInfoWithTmdbId(100, "345940");
        VodInfoWithTmdbId(200, "615656");
        (int Id, string Name, StreamInfo[] Streams)[] categories =
            [(1, "NF - Action", [Movie(100, "EN - The Meg"), Movie(200, "EN - The Meg")])];

        await RunLanguageSyncAsync(categories, incremental: false).ConfigureAwait(true);
        await RunLanguageSyncAsync(categories, incremental: false).ConfigureAwait(true);

        var first = Path.Combine(_libraryPath, "Movies", "The Meg [tmdbid-345940]");
        var second = Path.Combine(_libraryPath, "Movies", "The Meg [tmdbid-615656]");
        Directory.GetFiles(first, "*.strm").Select(Path.GetFileName).Should().Equal("The Meg [tmdbid-345940] - EN.strm");
        Directory.GetFiles(second, "*.strm").Select(Path.GetFileName).Should().Equal("The Meg [tmdbid-615656] - EN.strm");
        (await StreamIdOfAsync(Path.Combine(first, "The Meg [tmdbid-345940] - EN.strm")).ConfigureAwait(true)).Should().Be(100);
        (await StreamIdOfAsync(Path.Combine(second, "The Meg [tmdbid-615656] - EN.strm")).ConfigureAwait(true)).Should().Be(200);
    }

    // A guest whose own title differs from the folder its owner named is not found by name, so a full
    // sync treated it as new. When the provider then answered without a tmdb_id, the name lookup put it
    // into a folder of its own next to the group (16.11., 44 streams).
    [Fact]
    public async Task FullSync_KeepsAGuestInItsGroupFolder_WhenTheProviderAnswersWithoutAnId()
    {
        _metadataLookup = true;
        _lookup.Setup(l => l.LookupMovieTmdbIdAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>(), It.IsAny<bool?>()))
            .ReturnsAsync(98);
        VodInfoWithTmdbId(100, "98");
        VodInfoWithTmdbId(200, "98");
        (int Id, string Name, StreamInfo[] Streams)[] categories =
        [
            (1, "DE - Kino", [Movie(100, "DE - Il gladiatore")]),
            (2, "NF - Action", [Movie(200, "EN - Gladiator (2000)")]),
        ];
        await RunLanguageSyncAsync(categories, incremental: false).ConfigureAwait(true);

        _client.Setup(c => c.GetVodInfoAsync(It.IsAny<ConnectionInfo>(), 200, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VodInfoResponse { Info = null });
        await RunLanguageSyncAsync(categories, incremental: false).ConfigureAwait(true);

        var group = Path.Combine(_libraryPath, "Movies", "Il gladiatore [tmdbid-98]");
        Directory.GetDirectories(Path.Combine(_libraryPath, "Movies")).Should().Equal(group);
        (await StreamIdOfAsync(Path.Combine(group, "Il gladiatore [tmdbid-98] - DE.strm")).ConfigureAwait(true)).Should().Be(100);
        (await StreamIdOfAsync(Path.Combine(group, "Il gladiatore [tmdbid-98] - EN.strm")).ConfigureAwait(true)).Should().Be(200);
    }

    // A stream the provider renamed follows its new name, as before: keeping it where its file is would
    // freeze a typo the provider fixed ("asino Royale") forever.
    [Fact]
    public async Task FullSync_ARenamedStreamGetsAFolderUnderItsNewName()
    {
        await RunLanguageSyncAsync([(1, "DE - Kino", [Movie(500, "DE - Old Nam (2020)")])], incremental: false).ConfigureAwait(true);
        await RunLanguageSyncAsync([(1, "DE - Kino", [Movie(500, "DE - Old Name (2020)")])], incremental: false).ConfigureAwait(true);

        var renamed = Path.Combine(_libraryPath, "Movies", "Old Name (2020)", "Old Name (2020) - DE.strm");
        File.Exists(renamed).Should().BeTrue();
        (await StreamIdOfAsync(renamed).ConfigureAwait(true)).Should().Be(500);
    }

    // A stream with a file in two folders stays in the one the snapshot recorded and spreads no further.
    [Fact]
    public async Task FullSync_AStreamWithFilesInTwoFolders_StaysInTheRecordedOne()
    {
        VodInfoWithTmdbId(100, "98");
        VodInfoWithTmdbId(200, "98");
        (int Id, string Name, StreamInfo[] Streams)[] categories =
        [
            (1, "DE - Kino", [Movie(100, "DE - Il gladiatore")]),
            (2, "NF - Action", [Movie(200, "EN - Gladiator (2000)")]),
        ];
        await RunLanguageSyncAsync(categories, incremental: false).ConfigureAwait(true);
        var group = Path.Combine(_libraryPath, "Movies", "Il gladiatore [tmdbid-98]");
        var stray = Path.Combine(_libraryPath, "Movies", "Gladiator (2000) [tmdbid-98]");
        Directory.CreateDirectory(stray);
        File.Copy(Path.Combine(group, "Il gladiatore [tmdbid-98] - EN.strm"), Path.Combine(stray, "Gladiator (2000) [tmdbid-98] - EN.strm"));

        await RunLanguageSyncAsync(categories, incremental: false).ConfigureAwait(true);

        Directory.GetDirectories(Path.Combine(_libraryPath, "Movies")).Should().HaveCount(2);
        (await StreamIdOfAsync(Path.Combine(group, "Il gladiatore [tmdbid-98] - EN.strm")).ConfigureAwait(true)).Should().Be(200);
    }

    [Fact]
    public void MovieFolderIndex_MapsEachStreamToTheFoldersHoldingItsFile()
    {
        var movies = Path.Combine(_libraryPath, "Index");
        WriteMainStrm(Path.Combine(movies, "A [tmdbid-1]", "A [tmdbid-1] - DE.strm"), 10);
        WriteMainStrm(Path.Combine(movies, "A [tmdbid-1]", "A [tmdbid-1] - EN.strm"), 20);
        WriteMainStrm(Path.Combine(movies, "B (2000)", "B (2000) - EN.strm"), 20);
        WriteMainStrm(Path.Combine(movies, "B (2000)", "B (2000) - EN - p2.strm"), 20);
        File.WriteAllText(Path.Combine(movies, "B (2000)", "B (2000) - X.strm"), "http://d/proxy/vod/movie/uuid?stream_id=5");

        var index = MovieFolderIndex.Build(movies, new StrmOwnerResolver("http://provider0.test", ScopeToProvider: false));

        index.Keys.Should().BeEquivalentTo([10, 20]);
        index[10].Should().Equal("A [tmdbid-1]");
        index[20].Order(StringComparer.Ordinal).Should().Equal("A [tmdbid-1]", "B (2000)");
    }

    [Fact]
    public void MovieFolderIndex_PicksTheRecordedFolder_ElseTheOrdinalFirst()
    {
        string[] folders = ["Il gladiatore [tmdbid-98]", "Gladiator (2000) [tmdbid-98]"];

        MovieFolderIndex.Pick(folders, "il gladiatore [tmdbid-98]").Should().Be("Il gladiatore [tmdbid-98]");
        MovieFolderIndex.Pick(folders, "Gone [tmdbid-98]").Should().Be("Gladiator (2000) [tmdbid-98]");
        MovieFolderIndex.Pick(folders, null).Should().Be("Gladiator (2000) [tmdbid-98]");
    }

    // CodeRabbit on #207: on a case-sensitive file system "Movie" and "movie" are two folders. The one
    // the snapshot recorded exactly is the one the stream stays in, whichever comes first.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Pick_PrefersTheExactlyRecordedFolder_OverOneDifferingOnlyInCase(bool reversed)
    {
        string[] folders = reversed
            ? ["movie [tmdbid-1]", "Movie [tmdbid-1]"]
            : ["Movie [tmdbid-1]", "movie [tmdbid-1]"];

        MovieFolderIndex.Pick(folders, "movie [tmdbid-1]").Should().Be("movie [tmdbid-1]");
        MovieFolderIndex.Pick(folders, "Movie [tmdbid-1]").Should().Be("Movie [tmdbid-1]");
    }

    // Mirco 16.11.: two streams of one film with the same label showed as "EN" and "EN - 300" in the
    // version picker. With the setting on, only the lowest stream id is written.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OneStreamPerLabel_TwoStreamsWithTheSameLabel_OnlyTheLowestIdIsWritten(bool reversed)
    {
        foreach (var id in new[] { 100, 200, 300 })
        {
            VodInfoWithTmdbId(id, "42");
        }

        var german = (1, "DE - Kino", new[] { Movie(100, "DE - The Film (2024)") });
        var netflix = (2, "NF - Action", new[] { Movie(200, "NF - The Film (2024)") });
        var amazon = (3, "AMZ - Action", new[] { Movie(300, "AMZ - The Film (2024)") });
        _configure = p => p.OneStreamPerVersionLabel = true;
        var result = await RunLanguageSyncAsync(
            reversed ? [amazon, netflix, german] : [german, netflix, amazon],
            incremental: false).ConfigureAwait(true);

        var folder = Path.Combine(_libraryPath, "Movies", "The Film (2024) [tmdbid-42]");
        Directory.GetFiles(folder, "*.strm").Select(Path.GetFileName).Order(StringComparer.Ordinal).Should().Equal(
            "The Film (2024) [tmdbid-42] - DE.strm",
            "The Film (2024) [tmdbid-42] - EN.strm");
        (await StreamIdOfAsync(Path.Combine(folder, "The Film (2024) [tmdbid-42] - EN.strm")).ConfigureAwait(true)).Should().Be(200);
        result.MovieVersionsDropped.Should().Be(1);
    }

    // CodeRabbit on #207: two different films that share a title and have no TMDB id land in one folder.
    // Nothing says they are one film, so the second is not dropped; it keeps its own file as before.
    [Fact]
    public async Task OneStreamPerLabel_AFolderWithoutATmdbId_KeepsBothStreams()
    {
        foreach (var id in new[] { 200, 300 })
        {
            _client.Setup(c => c.GetVodInfoAsync(It.IsAny<ConnectionInfo>(), id, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new VodInfoResponse { Info = new VodInfoDetails() });
        }

        _configure = p => p.OneStreamPerVersionLabel = true;
        var result = await RunLanguageSyncAsync(
            [(2, "NF - Action", [Movie(200, "Home (2020)")]), (3, "AMZ - Action", [Movie(300, "Home (2020)")])],
            incremental: false).ConfigureAwait(true);

        var folder = Directory.GetDirectories(Path.Combine(_libraryPath, "Movies")).Should().ContainSingle().Which;
        Path.GetFileName(folder).Should().NotContain("tmdbid");
        Directory.GetFiles(folder, "*.strm").Should().HaveCount(2);
        result.MovieVersionsDropped.Should().Be(0);
    }

    // The upgrade: a tree written with the setting off carries "- EN - 300.strm". Turning it on removes
    // that file even with orphan cleanup off, which is how the setting is meant to be used here.
    [Fact]
    public async Task OneStreamPerLabel_RemovesTheDroppedStreamsSuffixFile_WithCleanupOff()
    {
        foreach (var id in new[] { 100, 200, 300 })
        {
            VodInfoWithTmdbId(id, "42");
        }

        (int Id, string Name, StreamInfo[] Streams)[] categories =
        [
            (1, "DE - Kino", [Movie(100, "DE - The Film (2024)")]),
            (2, "NF - Action", [Movie(200, "NF - The Film (2024)")]),
            (3, "AMZ - Action", [Movie(300, "AMZ - The Film (2024)")]),
        ];
        await RunLanguageSyncAsync(categories, incremental: true).ConfigureAwait(true);
        var folder = Path.Combine(_libraryPath, "Movies", "The Film (2024) [tmdbid-42]");
        File.Exists(Path.Combine(folder, "The Film (2024) [tmdbid-42] - EN - 300.strm")).Should().BeTrue();

        _configure = p => p.OneStreamPerVersionLabel = true;
        await RunLanguageSyncAsync(categories, incremental: true, cleanupOrphans: false).ConfigureAwait(true);

        Directory.GetFiles(folder, "*.strm").Select(Path.GetFileName).Order(StringComparer.Ordinal).Should().Equal(
            "The Film (2024) [tmdbid-42] - DE.strm",
            "The Film (2024) [tmdbid-42] - EN.strm");
        (await StreamIdOfAsync(Path.Combine(folder, "The Film (2024) [tmdbid-42] - EN.strm")).ConfigureAwait(true)).Should().Be(200);
    }

    // Turning the setting on removes every dropped stream's file as the run goes. Those removed files
    // must not count as orphans, as with a label change: ten of them next to two films that really
    // left made 12 of 32 files look gone, and the safety threshold held back the two (as 04d2097 on #201).
    [Fact]
    public async Task OneStreamPerLabel_RemovedDroppedFiles_DoNotCountAsOrphans()
    {
        var groups = Enumerable.Range(0, 10).ToArray();
        foreach (var i in groups)
        {
            foreach (var id in new[] { 100 + i, 200 + i, 300 + i })
            {
                VodInfoWithTmdbId(id, $"{42 + i}");
            }
        }

        var gone = Enumerable.Range(0, 2).Select(i => Movie(800 + i, $"DE - Gone Film {i} (2020)")).ToArray();
        (int Id, string Name, StreamInfo[] Streams)[] Categories(StreamInfo[] extra) =>
        [
            (1, "DE - Kino", [.. groups.Select(i => Movie(100 + i, $"DE - The Film {i} (2024)")), .. extra]),
            (2, "NF - Action", [.. groups.Select(i => Movie(200 + i, $"NF - The Film {i} (2024)"))]),
            (3, "AMZ - Action", [.. groups.Select(i => Movie(300 + i, $"AMZ - The Film {i} (2024)"))]),
        ];
        await RunLanguageSyncAsync(Categories(gone), incremental: false, cleanupOrphans: true).ConfigureAwait(true);
        StrmFiles("Movies").Should().HaveCount(32);

        _configure = p => p.OneStreamPerVersionLabel = true;
        var result = await RunLanguageSyncAsync(Categories([]), incremental: false, cleanupOrphans: true).ConfigureAwait(true);

        result.MovieOrphansSkipped.Should().Be(0);
        result.OrphanCleanupBlockedByThreshold.Should().BeFalse();
        StrmFiles("Movies").Should().BeEquivalentTo(groups.SelectMany(i => new[]
        {
            Path.Combine($"The Film {i} (2024) [tmdbid-{42 + i}]", $"The Film {i} (2024) [tmdbid-{42 + i}] - DE.strm"),
            Path.Combine($"The Film {i} (2024) [tmdbid-{42 + i}]", $"The Film {i} (2024) [tmdbid-{42 + i}] - EN.strm"),
        }));
    }

    // CodeRabbit on #207: the setting is turned on in a run where the label's holder has left and a
    // category fails. Nothing can be handed over, and cleanup takes the holder's file, so the dropped
    // stream's own "- EN - 200" file must stay until a complete run, or the film has no EN at all.
    [Fact]
    public async Task OneStreamPerLabel_HolderLeavesWhileACategoryFails_TheDroppedStreamsFileStays()
    {
        foreach (var id in new[] { 100, 200 })
        {
            VodInfoWithTmdbId(id, "42");
        }

        var misc = (4, "X - Misc", new[] { Movie(900, "X - Misc (2001)") });
        await RunLanguageSyncAsync(
            [(2, "NF - Action", [Movie(100, "The Film (2024)")]), (3, "AMZ - Action", [Movie(200, "The Film (2024)")]), misc],
            incremental: false,
            cleanupOrphans: true).ConfigureAwait(true);
        var folder = Path.Combine(_libraryPath, "Movies", "The Film (2024) [tmdbid-42]");
        var alternative = Directory.GetFiles(folder, "*.strm").Should().ContainSingle(f => f.EndsWith(" - 200.strm", StringComparison.Ordinal)).Which;

        _configure = p => p.OneStreamPerVersionLabel = true;
        _failCategoryId = 4;
        await RunLanguageSyncAsync(
            [(2, "NF - Action", [Movie(400, "Other Film (2020)")]), (3, "AMZ - Action", [Movie(200, "The Film (2024)")]), misc],
            incremental: false,
            cleanupOrphans: true).ConfigureAwait(true);
        _failCategoryId = null;

        File.Exists(alternative).Should().BeTrue("the run could not hand the label over, so 200's own file is the film's only EN");

        // The next complete run is incremental and 200 is unchanged. It still gets the label and its
        // alternative goes, instead of both waiting for a full sync (CodeRabbit on #207).
        await RunLanguageSyncAsync(
            [(2, "NF - Action", [Movie(400, "Other Film (2020)")]), (3, "AMZ - Action", [Movie(200, "The Film (2024)")]), misc],
            incremental: true,
            cleanupOrphans: true).ConfigureAwait(true);

        File.Exists(alternative).Should().BeFalse();
        (await StreamIdOfAsync(Path.Combine(folder, "The Film (2024) [tmdbid-42] - EN.strm")).ConfigureAwait(true)).Should().Be(200);
    }

    // CodeRabbit on #207: the setting is turned on in a run where a category fails, so 200's "- EN - 200"
    // is kept. The holder 100 stays listed. The next incremental run, complete, with 200 unchanged,
    // removes that file instead of leaving two EN entries until a full sync.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OneStreamPerLabel_TurnedOnWhileACategoryFails_TheNextIncrementalRunRemovesTheAlternative(bool obsoleteTag)
    {
        foreach (var id in new[] { 100, 200 })
        {
            VodInfoWithTmdbId(id, "42");
        }

        (int Id, string Name, StreamInfo[] Streams)[] categories =
        [
            (2, "NF - Action", [Movie(100, "The Film (2024)")]),
            (3, "AMZ - Action", [Movie(200, "The Film (2024)")]),
            (4, "X - Misc", [Movie(900, "X - Misc (2001)")]),
        ];
        await RunLanguageSyncAsync(categories, incremental: false).ConfigureAwait(true);
        var folder = Path.Combine(_libraryPath, "Movies", "The Film (2024) [tmdbid-42]");
        var alternative = Directory.GetFiles(folder, "*.strm").Should().ContainSingle(f => f.EndsWith(" - 200.strm", StringComparison.Ordinal)).Which;
        if (obsoleteTag)
        {
            var tagged = alternative[..^".strm".Length] + " - p2.strm";
            File.Move(alternative, tagged);
            alternative = tagged;
        }

        _configure = p => p.OneStreamPerVersionLabel = true;
        _failCategoryId = 4;
        await RunLanguageSyncAsync(categories, incremental: false).ConfigureAwait(true);
        _failCategoryId = null;
        File.Exists(alternative).Should().BeTrue();

        await RunLanguageSyncAsync(categories, incremental: true).ConfigureAwait(true);

        File.Exists(alternative).Should().BeFalse();
        (await StreamIdOfAsync(Path.Combine(folder, "The Film (2024) [tmdbid-42] - EN.strm")).ConfigureAwait(true)).Should().Be(100);
    }

    // CodeRabbit on #207: in a complete run the holder has left and the handover of its file fails.
    // The dropped stream's own "- EN - 200" file is then the film's only playable EN, so it stays until
    // a run hands the label over; that run removes it.
    // Also for an alternative under a provider tag the provider no longer has ("- p2", from when it shared
    // its path with another provider).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OneStreamPerLabel_HandoverFails_TheDroppedStreamsAlternativeStaysUntilItSucceeds(bool obsoleteTag)
    {
        foreach (var id in new[] { 100, 200 })
        {
            VodInfoWithTmdbId(id, "42");
        }

        await RunLanguageSyncAsync(
            [(2, "NF - Action", [Movie(100, "The Film (2024)")]), (3, "AMZ - Action", [Movie(200, "The Film (2024)")])],
            incremental: false,
            cleanupOrphans: true).ConfigureAwait(true);
        var folder = Path.Combine(_libraryPath, "Movies", "The Film (2024) [tmdbid-42]");
        var english = Path.Combine(folder, "The Film (2024) [tmdbid-42] - EN.strm");
        var alternative = Directory.GetFiles(folder, "*.strm").Should().ContainSingle(f => f.EndsWith(" - 200.strm", StringComparison.Ordinal)).Which;
        (await StreamIdOfAsync(english).ConfigureAwait(true)).Should().Be(100);
        if (obsoleteTag)
        {
            var tagged = alternative[..^".strm".Length] + " - p2.strm";
            File.Move(alternative, tagged);
            alternative = tagged;
        }

        (int Id, string Name, StreamInfo[] Streams)[] later =
            [(2, "NF - Action", [Movie(400, "Other Film (2020)")]), (3, "AMZ - Action", [Movie(200, "The Film (2024)")])];
        _configure = p => p.OneStreamPerVersionLabel = true;
        var blocker = Directory.CreateDirectory(MovieRoleLedger.HandoverTempPath(english, 200));
        await RunLanguageSyncAsync(later, incremental: false, cleanupOrphans: true).ConfigureAwait(true);

        File.Exists(alternative).Should().BeTrue("the handover failed, so 200's own file is the film's only playable EN");

        blocker.Delete();
        await RunLanguageSyncAsync(later, incremental: false, cleanupOrphans: true).ConfigureAwait(true);

        (await StreamIdOfAsync(english).ConfigureAwait(true)).Should().Be(200);
        File.Exists(alternative).Should().BeFalse("the label is handed over, so the alternative is superseded");

        // The alternative could not be deleted then (here: put back). With 200 unchanged and holding the
        // label, the next incremental run still removes it instead of leaving two EN entries.
        File.WriteAllText(alternative, File.ReadAllText(english));
        await RunLanguageSyncAsync(later, incremental: true, cleanupOrphans: false).ConfigureAwait(true);

        File.Exists(alternative).Should().BeFalse();
        (await StreamIdOfAsync(english).ConfigureAwait(true)).Should().Be(200);
    }

    // The stream holding the label leaves. The next lowest takes the same file over, also in an
    // incremental run in which it is unchanged and never reaches the write path, and with cleanup on
    // the file it was handed is not deleted as the departed stream's orphan.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task OneStreamPerLabel_WhenTheHolderLeaves_TheNextLowestTakesItsFileInPlace(bool incremental, bool cleanup)
    {
        foreach (var id in new[] { 100, 200, 300 })
        {
            VodInfoWithTmdbId(id, "42");
        }

        _configure = p => p.OneStreamPerVersionLabel = true;
        await RunLanguageSyncAsync(
            [
                (1, "DE - Kino", [Movie(100, "DE - The Film (2024)")]),
                (2, "NF - Action", [Movie(200, "NF - The Film (2024)")]),
                (3, "AMZ - Action", [Movie(300, "AMZ - The Film (2024)")]),
            ],
            incremental).ConfigureAwait(true);

        var folder = Path.Combine(_libraryPath, "Movies", "The Film (2024) [tmdbid-42]");
        var english = Path.Combine(folder, "The Film (2024) [tmdbid-42] - EN.strm");
        for (int run = 0; run < 2; run++)
        {
            await RunLanguageSyncAsync(
                [
                    (1, "DE - Kino", [Movie(100, "DE - The Film (2024)")]),
                    (2, "NF - Action", [Movie(400, "NF - Other Film (2020)")]),
                    (3, "AMZ - Action", [Movie(300, "AMZ - The Film (2024)")]),
                ],
                incremental,
                cleanupOrphans: cleanup).ConfigureAwait(true);

            Directory.GetFiles(folder, "*.strm").Select(Path.GetFileName).Order(StringComparer.Ordinal).Should().Equal(
                "The Film (2024) [tmdbid-42] - DE.strm",
                "The Film (2024) [tmdbid-42] - EN.strm");
            (await StreamIdOfAsync(english).ConfigureAwait(true)).Should().Be(300);
        }
    }

    // A new stream with a lower id than the one holding the label takes the label's file over in place.
    [Fact]
    public async Task OneStreamPerLabel_ANewStreamWithALowerId_TakesTheLabelInPlace()
    {
        foreach (var id in new[] { 100, 200, 300 })
        {
            VodInfoWithTmdbId(id, "42");
        }

        _configure = p => p.OneStreamPerVersionLabel = true;
        await RunLanguageSyncAsync(
            [(1, "DE - Kino", [Movie(100, "DE - The Film (2024)")]), (3, "AMZ - Action", [Movie(300, "AMZ - The Film (2024)")])],
            incremental: true).ConfigureAwait(true);
        await RunLanguageSyncAsync(
            [
                (1, "DE - Kino", [Movie(100, "DE - The Film (2024)")]),
                (2, "NF - Action", [Movie(200, "NF - The Film (2024)")]),
                (3, "AMZ - Action", [Movie(300, "AMZ - The Film (2024)")]),
            ],
            incremental: true).ConfigureAwait(true);

        var folder = Path.Combine(_libraryPath, "Movies", "The Film (2024) [tmdbid-42]");
        Directory.GetFiles(folder, "*.strm").Select(Path.GetFileName).Order(StringComparer.Ordinal).Should().Equal(
            "The Film (2024) [tmdbid-42] - DE.strm",
            "The Film (2024) [tmdbid-42] - EN.strm");
        (await StreamIdOfAsync(Path.Combine(folder, "The Film (2024) [tmdbid-42] - EN.strm")).ConfigureAwait(true)).Should().Be(200);
    }

    // Final review: a dropped stream has no file, so the disk index cannot hold it in its folder. A later
    // full sync then re-placed it by name, the way the 65 streams of 16.11. were re-placed.
    [Fact]
    public async Task OneStreamPerLabel_ADroppedGuest_StaysInItsGroup_WhenALaterFullSyncGetsNoIdFromTheProvider()
    {
        _metadataLookup = true;
        _lookup.Setup(l => l.LookupMovieTmdbIdAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>(), It.IsAny<bool?>()))
            .ReturnsAsync(98);
        foreach (var id in new[] { 100, 200, 300 })
        {
            VodInfoWithTmdbId(id, "98");
        }

        (int Id, string Name, StreamInfo[] Streams)[] categories =
        [
            (1, "DE - Kino", [Movie(100, "DE - Il gladiatore")]),
            (2, "NF - Action", [Movie(200, "EN - Gladiator (2000)")]),
            (3, "AMZ - Action", [Movie(300, "EN - Gladiator (2000)")]),
        ];
        _configure = p => p.OneStreamPerVersionLabel = true;
        await RunLanguageSyncAsync(categories, incremental: false).ConfigureAwait(true);
        var group = Path.Combine(_libraryPath, "Movies", "Il gladiatore [tmdbid-98]");
        Directory.GetFiles(group, "*.strm").Should().HaveCount(2);

        _client.Setup(c => c.GetVodInfoAsync(It.IsAny<ConnectionInfo>(), 300, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VodInfoResponse { Info = null });
        await RunLanguageSyncAsync(categories, incremental: false).ConfigureAwait(true);

        Directory.GetDirectories(Path.Combine(_libraryPath, "Movies")).Select(Path.GetFileName).Should().Equal("Il gladiatore [tmdbid-98]");
    }

    // The namesake variant: a dropped stream of one "The Meg" must not become a candidate in the other
    // film's folder and take that film's file when its holder leaves. Mirrored so directory order
    // cannot hide it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OneStreamPerLabel_ADroppedStream_IsNoCandidateInANamesakeFilmsFolder(bool mirrored)
    {
        VodInfoWithTmdbId(100, "345940");
        VodInfoWithTmdbId(200, "615656");
        VodInfoWithTmdbId(300, mirrored ? "345940" : "615656");
        _configure = p => p.OneStreamPerVersionLabel = true;
        StreamInfo[] Meg(params int[] ids) => ids.Select(id => Movie(id, "EN - The Meg")).ToArray();
        await RunLanguageSyncAsync([(1, "NF - Action", Meg(100, 200, 300))], incremental: false).ConfigureAwait(true);
        var a = Path.Combine(_libraryPath, "Movies", "The Meg [tmdbid-345940]", "The Meg [tmdbid-345940] - EN.strm");
        var b = Path.Combine(_libraryPath, "Movies", "The Meg [tmdbid-615656]", "The Meg [tmdbid-615656] - EN.strm");
        (await StreamIdOfAsync(a).ConfigureAwait(true)).Should().Be(100);
        (await StreamIdOfAsync(b).ConfigureAwait(true)).Should().Be(200);
        await RunLanguageSyncAsync([(1, "NF - Action", Meg(100, 200, 300))], incremental: false).ConfigureAwait(true);

        // The holder of the film 300 does not belong to leaves.
        int leaving = mirrored ? 200 : 100;
        var stays = new[] { 100, 200 }.Single(id => id != leaving);
        await RunLanguageSyncAsync(
            [(1, "NF - Action", [Movie(400, "EN - Other Film (2020)"), .. Meg(stays, 300)])],
            incremental: false).ConfigureAwait(true);

        (await StreamIdOfAsync(mirrored ? b : a).ConfigureAwait(true)).Should().NotBe(300, "300 is a stream of the other film");
    }

    // CodeRabbit on #207: turning the setting off brings a dropped stream back as an alternative. It has
    // no file to be found by, and when the provider then answers without a tmdb_id its name alone would
    // put it in the namesake film's folder. Its recorded folder keeps it in its own film.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OneStreamPerLabel_TurnedOff_ADroppedStreamGoesBackToItsRecordedFilm(bool mirrored)
    {
        VodInfoWithTmdbId(100, "345940");
        VodInfoWithTmdbId(200, "615656");
        VodInfoWithTmdbId(300, mirrored ? "345940" : "615656");
        _configure = p => p.OneStreamPerVersionLabel = true;
        StreamInfo[] Meg(params int[] ids) => ids.Select(id => Movie(id, "EN - The Meg")).ToArray();
        await RunLanguageSyncAsync([(1, "NF - Action", Meg(100, 200, 300))], incremental: false).ConfigureAwait(true);
        var own = Path.Combine(_libraryPath, "Movies", mirrored ? "The Meg [tmdbid-345940]" : "The Meg [tmdbid-615656]");
        Directory.GetFiles(own, "*.strm").Should().ContainSingle("300 is dropped while the setting is on");

        _configure = p => p.OneStreamPerVersionLabel = false;
        _client.Setup(c => c.GetVodInfoAsync(It.IsAny<ConnectionInfo>(), 300, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VodInfoResponse { Info = null });
        await RunLanguageSyncAsync([(1, "NF - Action", Meg(100, 200, 300))], incremental: false).ConfigureAwait(true);

        var filesOf300 = new List<string>();
        foreach (var file in Directory.GetFiles(Path.Combine(_libraryPath, "Movies"), "*.strm", SearchOption.AllDirectories))
        {
            if (await StreamIdOfAsync(file).ConfigureAwait(true) == 300)
            {
                filesOf300.Add(file);
            }
        }

        filesOf300.Should().ContainSingle().Which.Should().StartWith(own + Path.DirectorySeparatorChar);
    }

    // With cleanup on, the holder's file goes as an orphan in a run whose catalogue is incomplete, so no
    // handover happens then. The next complete run must bring the label back for the listed stream.
    [Fact]
    public async Task OneStreamPerLabel_HolderLeavesWhileACategoryFails_TheLabelComesBackOnTheNextRun()
    {
        foreach (var id in new[] { 100, 200, 300 })
        {
            VodInfoWithTmdbId(id, "42");
        }

        _configure = p => p.OneStreamPerVersionLabel = true;
        await RunLanguageSyncAsync(
            [
                (1, "DE - Kino", [Movie(100, "DE - The Film (2024)")]),
                (2, "NF - Action", [Movie(200, "NF - The Film (2024)")]),
                (3, "AMZ - Action", [Movie(300, "AMZ - The Film (2024)")]),
                (4, "X - Misc", [Movie(900, "X - Misc (2001)")]),
            ],
            incremental: true,
            cleanupOrphans: true).ConfigureAwait(true);
        var english = Path.Combine(_libraryPath, "Movies", "The Film (2024) [tmdbid-42]", "The Film (2024) [tmdbid-42] - EN.strm");
        (await StreamIdOfAsync(english).ConfigureAwait(true)).Should().Be(200);

        (int Id, string Name, StreamInfo[] Streams)[] later =
        [
            (1, "DE - Kino", [Movie(100, "DE - The Film (2024)")]),
            (2, "NF - Action", [Movie(400, "NF - Other Film (2020)")]),
            (3, "AMZ - Action", [Movie(300, "AMZ - The Film (2024)")]),
            (4, "X - Misc", [Movie(900, "X - Misc (2001)")]),
        ];
        _failCategoryId = 4;
        await RunLanguageSyncAsync(later, incremental: true, cleanupOrphans: true).ConfigureAwait(true);
        _failCategoryId = null;
        await RunLanguageSyncAsync(later, incremental: true, cleanupOrphans: true).ConfigureAwait(true);

        File.Exists(english).Should().BeTrue("stream 300 is listed and labelled EN");
        (await StreamIdOfAsync(english).ConfigureAwait(true)).Should().Be(300);
    }

    // One category per batch: the holder moves to the German category and gives up its EN file in an
    // earlier batch than the one that lists the dropped EN stream, which is unchanged.
    [Fact]
    public async Task OneStreamPerLabel_HolderChangesItsLabelInAnEarlierBatch_TheDroppedStreamGetsTheFreedLabel()
    {
        foreach (var id in new[] { 100, 200, 300 })
        {
            VodInfoWithTmdbId(id, "42");
        }

        _configure = p =>
        {
            p.OneStreamPerVersionLabel = true;
            p.CategoryBatchSize = 1;
        };
        await RunLanguageSyncAsync(
            [
                (1, "DE - Kino", [Movie(100, "DE - The Film (2024)")]),
                (2, "NF - Action", [Movie(200, "NF - The Film (2024)")]),
                (3, "AMZ - Action", [Movie(300, "AMZ - The Film (2024)")]),
            ],
            incremental: true).ConfigureAwait(true);
        var english = Path.Combine(_libraryPath, "Movies", "The Film (2024) [tmdbid-42]", "The Film (2024) [tmdbid-42] - EN.strm");
        (await StreamIdOfAsync(english).ConfigureAwait(true)).Should().Be(200);

        (int Id, string Name, StreamInfo[] Streams)[] later =
        [
            (1, "DE - Kino", [Movie(100, "DE - The Film (2024)"), Movie(200, "NF - The Film (2024)")]),
            (2, "NF - Action", [Movie(400, "NF - Other Film (2020)")]),
            (3, "AMZ - Action", [Movie(300, "AMZ - The Film (2024)")]),
        ];
        for (int run = 0; run < 2; run++)
        {
            await RunLanguageSyncAsync(later, incremental: true).ConfigureAwait(true);

            File.Exists(english).Should().BeTrue("stream 300 is listed and labelled EN");
            (await StreamIdOfAsync(english).ConfigureAwait(true)).Should().Be(300);
        }
    }

    // firestaerter3 on #207 (1): with one category per batch, the dropped stream 300 turns up under NF
    // first and under DE only in a later batch. The write path labels it DE, read over all of its
    // categories. The unchanged path read only the first batch's, labelled it EN, and so registered it
    // for EN's file, which 200 keeps, instead of the departed DE holder's.
    [Fact]
    public async Task OneStreamPerLabel_AnUnchangedCandidate_IsLabelledFromAllItsCategories()
    {
        foreach (var id in new[] { 100, 200, 300 })
        {
            VodInfoWithTmdbId(id, "42");
        }

        _configure = p =>
        {
            p.OneStreamPerVersionLabel = true;
            p.CategoryBatchSize = 1;
        };
        await RunLanguageSyncAsync(
            [
                (1, "NF - Action", [Movie(200, "The Film (2024)"), Movie(300, "The Film (2024)")]),
                (2, "DE - Kino", [Movie(100, "The Film (2024)"), Movie(300, "The Film (2024)")]),
            ],
            incremental: true,
            cleanupOrphans: true).ConfigureAwait(true);
        var folder = Path.Combine(_libraryPath, "Movies", "The Film (2024) [tmdbid-42]");
        var german = Path.Combine(folder, "The Film (2024) [tmdbid-42] - DE.strm");
        var english = Path.Combine(folder, "The Film (2024) [tmdbid-42] - EN.strm");
        (await StreamIdOfAsync(german).ConfigureAwait(true)).Should().Be(100);
        (await StreamIdOfAsync(english).ConfigureAwait(true)).Should().Be(200);

        await RunLanguageSyncAsync(
            [
                (1, "NF - Action", [Movie(200, "The Film (2024)"), Movie(300, "The Film (2024)")]),
                (2, "DE - Kino", [Movie(300, "The Film (2024)")]),
            ],
            incremental: true,
            cleanupOrphans: true).ConfigureAwait(true);

        File.Exists(german).Should().BeTrue("stream 300 sits in a DE category and is listed");
        (await StreamIdOfAsync(german).ConfigureAwait(true)).Should().Be(300);
        (await StreamIdOfAsync(english).ConfigureAwait(true)).Should().Be(200);
    }

    // firestaerter3 and CodeRabbit on #207 (2): in Multiple folder mode, stream 200 is dropped in A,
    // where 100 holds EN, and holds EN itself in B. When 100 leaves, 200 takes A's file over in place.
    // The candidate check looked at every folder, found 200's file in B, and cleanup then deleted A's
    // file, which only came back at the next full sync as a new item without its watched state.
    [Fact]
    public async Task OneStreamPerLabel_MultipleFolders_AFileInOneFolderDoesNotStopTheHandoverInAnother()
    {
        foreach (var id in new[] { 100, 200 })
        {
            VodInfoWithTmdbId(id, "42");
        }

        _configure = p =>
        {
            p.OneStreamPerVersionLabel = true;
            p.MovieFolderMode = "Multiple";
            p.MovieFolderMappings = "A=1,2\nB=3";
        };
        await RunLanguageSyncAsync(
            [
                (1, "HBO - Drama", [Movie(100, "The Film (2024)")]),
                (2, "NF - Action", [Movie(200, "The Film (2024)")]),
                (3, "AMZ - Action", [Movie(200, "The Film (2024)")]),
            ],
            incremental: true,
            cleanupOrphans: true).ConfigureAwait(true);
        var inA = Path.Combine(_libraryPath, "Movies", "A", "The Film (2024) [tmdbid-42]", "The Film (2024) [tmdbid-42] - EN.strm");
        var inB = Path.Combine(_libraryPath, "Movies", "B", "The Film (2024) [tmdbid-42]", "The Film (2024) [tmdbid-42] - EN.strm");
        (await StreamIdOfAsync(inA).ConfigureAwait(true)).Should().Be(100);
        (await StreamIdOfAsync(inB).ConfigureAwait(true)).Should().Be(200);

        await RunLanguageSyncAsync(
            [
                (1, "HBO - Drama", [Movie(400, "HBO - Other Film (2020)")]),
                (2, "NF - Action", [Movie(200, "The Film (2024)")]),
                (3, "AMZ - Action", [Movie(200, "The Film (2024)")]),
            ],
            incremental: true,
            cleanupOrphans: true).ConfigureAwait(true);

        File.Exists(inA).Should().BeTrue("stream 200 is listed for folder A");
        (await StreamIdOfAsync(inA).ConfigureAwait(true)).Should().Be(200);
        (await StreamIdOfAsync(inB).ConfigureAwait(true)).Should().Be(200);
    }

    // firestaerter3 and CodeRabbit on #207 (4): the holder's file is the folder's only one. It leaves in
    // a run in which another category fails, so nothing is handed over, and cleanup takes its file and
    // the then empty folder. The dropped stream is unchanged in the next run and had no folder to be a
    // candidate in, so the film stayed missing until a full sync. It goes through the write path now.
    [Fact]
    public async Task OneStreamPerLabel_RecordedFolderGone_TheUnchangedCandidateIsWrittenAgain()
    {
        foreach (var id in new[] { 200, 300 })
        {
            VodInfoWithTmdbId(id, "42");
        }

        _configure = p => p.OneStreamPerVersionLabel = true;
        await RunLanguageSyncAsync(
            [
                (2, "NF - Action", [Movie(200, "The Film (2024)")]),
                (3, "AMZ - Action", [Movie(300, "The Film (2024)")]),
                (4, "X - Misc", [Movie(900, "X - Misc (2001)")]),
            ],
            incremental: true,
            cleanupOrphans: true).ConfigureAwait(true);
        var folder = Path.Combine(_libraryPath, "Movies", "The Film (2024) [tmdbid-42]");
        var english = Path.Combine(folder, "The Film (2024) [tmdbid-42] - EN.strm");
        Directory.GetFiles(folder, "*.strm").Should().Equal(english);
        (await StreamIdOfAsync(english).ConfigureAwait(true)).Should().Be(200);

        (int Id, string Name, StreamInfo[] Streams)[] later =
        [
            (2, "NF - Action", [Movie(400, "NF - Other Film (2020)")]),
            (3, "AMZ - Action", [Movie(300, "The Film (2024)")]),
            (4, "X - Misc", [Movie(900, "X - Misc (2001)")]),
        ];
        _failCategoryId = 4;
        await RunLanguageSyncAsync(later, incremental: true, cleanupOrphans: true).ConfigureAwait(true);
        _failCategoryId = null;
        Directory.Exists(folder).Should().BeFalse("cleanup took the departed holder's file and its empty folder");

        await RunLanguageSyncAsync(later, incremental: true, cleanupOrphans: true).ConfigureAwait(true);

        File.Exists(english).Should().BeTrue("stream 300 is listed and labelled EN");
        (await StreamIdOfAsync(english).ConfigureAwait(true)).Should().Be(300);
    }

    private static StreamInfo Movie(int id, string name) => new() { StreamId = id, Name = name, ContainerExtension = "mp4" };

    private async Task<SyncResult> RunLanguageSyncAsync((int Id, string Name, StreamInfo[] Streams)[] categories, bool incremental, bool cleanupOrphans = false, bool syncMovies = true, bool groupByTmdbId = true)
    {
        _client.Setup(c => c.GetVodCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(categories.Select(c => new Category { CategoryId = c.Id, CategoryName = c.Name }).ToList());
        foreach (var category in categories)
        {
            // A null stream list stands for a category whose listing fails this run.
            if (category.Streams is null)
            {
                _client.Setup(c => c.GetVodStreamsByCategoryAsync(It.IsAny<ConnectionInfo>(), category.Id, It.IsAny<CancellationToken>()))
                    .ThrowsAsync(new HttpRequestException("listing failed"));
                continue;
            }

            var streams = category.Streams.Select(s => new StreamInfo { StreamId = s.StreamId, Name = s.Name, ContainerExtension = s.ContainerExtension, CategoryId = category.Id }).ToList();
            _client.Setup(c => c.GetVodStreamsByCategoryAsync(It.IsAny<ConnectionInfo>(), category.Id, It.IsAny<CancellationToken>()))
                .ReturnsAsync(streams);
        }

        if (_failCategoryId is int failing)
        {
            _client.Setup(c => c.GetVodStreamsByCategoryAsync(It.IsAny<ConnectionInfo>(), failing, It.IsAny<CancellationToken>()))
                .ThrowsAsync(new System.Net.Http.HttpRequestException("category failed"));
        }

        var outer = _configure;
        _configure = p =>
        {
            p.VersionLanguageRules = "^DE\\b=DE";
            p.VersionLanguageDefault = "EN";
            outer?.Invoke(p);
        };
        try
        {
            return await RunSyncAsync(syncMovies, syncSeries: false, useShippedDefaults: incremental, providerCount: 1, proactiveMediaInfo: false, groupByTmdbId, cleanupOrphans).ConfigureAwait(true);
        }
        finally
        {
            _configure = outer;
        }
    }

    [Theory]
    [InlineData("http://h/movie/u/p/123.mp4", 123)]
    [InlineData("http://h/movie/u/p/123", 123)]
    [InlineData("http://h:8080/movie/u/p/45.mkv?token=1", 45)]
    [InlineData("http://d/proxy/vod/movie/0d4f1c2a?stream_id=5", null)]
    [InlineData("http://h/live/u/p/9.ts", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void ParseMovieStreamId_ReadsOnlyXtreamMovieUrls(string? url, int? expected)
        => StrmSyncService.ParseMovieStreamId(url).Should().Be(expected);

    [Fact]
    public void AlternativeFileName_PutsTheStreamIdBeforeTheExtension()
        => StrmSyncService.AlternativeFileName("Movie (2024) - 4K.strm", 77).Should().Be("Movie (2024) - 4K - 77.strm");

    private static MovieRoleLedger NewLedger()
        => new(
            path => File.Exists(path) ? StrmSyncService.ParseMovieStreamId(File.ReadAllText(path)) : null,
            (folder, plainName, streamId) => Path.Combine(folder, StrmSyncService.AlternativeFileName(plainName, streamId)));

    private static System.Collections.Concurrent.ConcurrentDictionary<string, byte> FileSet(params string[] files)
    {
        var set = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in files)
        {
            set[f] = 0;
        }

        return set;
    }

    private static string MainUrl(int streamId) => $"http://provider0.test/movie/u/p/{streamId}.mp4";

    private static string WriteMainStrm(string path, int streamId)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, MainUrl(streamId));
        return path;
    }

    [Fact]
    public void Settle_Candidates_HandTheFileToTheLowestListedId()
    {
        var primary = WriteMainStrm(Path.Combine(_libraryPath, "Film [tmdbid-1]", "Film [tmdbid-1] - EN.strm"), 200);
        var ledger = NewLedger();
        ledger.SetCatalogue([100, 200, 300], complete: true);
        ledger.RegisterPrimary(primary, 200, established: true);
        ledger.RegisterCandidate(primary, 300, MainUrl(300));
        ledger.RegisterCandidate(primary, 100, MainUrl(100));

        var change = ledger.SettleNewStreams(FileSet(primary), FileSet(primary)).Should().ContainSingle().Subject;

        change.Kind.Should().Be("handover");
        change.StreamId.Should().Be(100);
        change.PreviousStreamId.Should().Be(200);
        StrmSyncService.ParseMovieStreamId(File.ReadAllText(primary)).Should().Be(100);
    }

    [Fact]
    public void Settle_Candidates_LeaveALowerListedHolderAlone()
    {
        var primary = WriteMainStrm(Path.Combine(_libraryPath, "Film [tmdbid-1]", "Film [tmdbid-1] - EN.strm"), 100);
        var ledger = NewLedger();
        ledger.SetCatalogue([100, 200], complete: true);
        ledger.RegisterCandidate(primary, 200, MainUrl(200));

        ledger.SettleNewStreams(FileSet(primary), FileSet(primary)).Should().BeEmpty();
        StrmSyncService.ParseMovieStreamId(File.ReadAllText(primary)).Should().Be(100);
    }

    [Fact]
    public void Settle_Candidates_ReplaceAGoneHolder()
    {
        var primary = WriteMainStrm(Path.Combine(_libraryPath, "Film [tmdbid-1]", "Film [tmdbid-1] - EN.strm"), 50);
        var ledger = NewLedger();
        ledger.SetCatalogue([200, 300], complete: true);
        ledger.RegisterCandidate(primary, 300, MainUrl(300));
        ledger.RegisterCandidate(primary, 200, MainUrl(200));
        var synced = FileSet();
        var claimed = FileSet();

        ledger.SettleNewStreams(synced, claimed).Should().ContainSingle().Which.PreviousStreamId.Should().Be(50);

        StrmSyncService.ParseMovieStreamId(File.ReadAllText(primary)).Should().Be(200);
        synced.ContainsKey(primary).Should().BeTrue("cleanup must not take the file it was just handed");
        claimed.ContainsKey(primary).Should().BeTrue();
    }

    [Fact]
    public void Settle_Candidates_CreateAMissingFile()
    {
        var primary = Path.Combine(_libraryPath, "Film [tmdbid-1]", "Film [tmdbid-1] - EN.strm");
        Directory.CreateDirectory(Path.GetDirectoryName(primary)!);
        var ledger = NewLedger();
        ledger.SetCatalogue([200], complete: true);
        ledger.RegisterCandidate(primary, 200, MainUrl(200));

        ledger.SettleNewStreams(FileSet(), FileSet()).Should().ContainSingle().Which.PreviousStreamId.Should().BeNull();
        StrmSyncService.ParseMovieStreamId(File.ReadAllText(primary)).Should().Be(200);
    }

    [Fact]
    public void Settle_Candidates_DecideNothingFromAnIncompleteCatalogue()
    {
        var primary = WriteMainStrm(Path.Combine(_libraryPath, "Film [tmdbid-1]", "Film [tmdbid-1] - EN.strm"), 200);
        var ledger = NewLedger();
        ledger.SetCatalogue([100], complete: false);
        ledger.RegisterCandidate(primary, 100, MainUrl(100));

        ledger.SettleNewStreams(FileSet(primary), FileSet(primary)).Should().BeEmpty();
        StrmSyncService.ParseMovieStreamId(File.ReadAllText(primary)).Should().Be(200);
    }

    // firestaerter3 and CodeRabbit on #207 (3): a handover rewrites the label's file in place. Written
    // straight into it, a failure part way left it empty, and an empty file names no stream, so no
    // later incremental run touched it again. The new URL goes to a temp file first, so the label's
    // file keeps its old content until the new one is complete, and the candidate stays for a retry.
    // A directory in the temp file's place stands in for a write that fails.
    [Fact]
    public void Settle_Candidates_AFailedHandoverWrite_LeavesTheLabelFileAsItWasAndRetries()
    {
        var primary = WriteMainStrm(Path.Combine(_libraryPath, "Film [tmdbid-1]", "Film [tmdbid-1] - EN.strm"), 50);
        var blocker = Directory.CreateDirectory(MovieRoleLedger.HandoverTempPath(primary, 200));
        var failed = new List<string>();
        var ledger = new MovieRoleLedger(
            path => File.Exists(path) ? StrmSyncService.ParseMovieStreamId(File.ReadAllText(path)) : null,
            (folder, plainName, streamId) => Path.Combine(folder, StrmSyncService.AlternativeFileName(plainName, streamId)),
            (path, _) => failed.Add(path));
        ledger.SetCatalogue([200], complete: true);
        ledger.RegisterCandidate(primary, 200, MainUrl(200));

        var synced = FileSet();
        ledger.SettleNewStreams(synced, FileSet()).Should().BeEmpty();
        File.ReadAllText(primary).Should().Be(MainUrl(50));
        failed.Should().Equal(primary);
        synced.ContainsKey(primary).Should().BeTrue("orphan cleanup must not take the file the retry will rewrite in place");

        blocker.Delete();
        ledger.SettleNewStreams(FileSet(), FileSet()).Should().ContainSingle().Which.StreamId.Should().Be(200);
        File.ReadAllText(primary).Should().Be(MainUrl(200));
        Directory.GetFileSystemEntries(Path.GetDirectoryName(primary)!).Should().Equal(primary);
    }

    [Fact]
    public void Promote_OnlyReplacesAPrimaryCleanupDeletedWhoseStreamIsGone()
    {
        var folder = Path.Combine(_libraryPath, "Twin (2024)");
        var primary = Path.Combine(folder, "Twin (2024).strm");
        var alt9 = WriteMainStrm(Path.Combine(folder, "Twin (2024) - 9.strm"), 9);
        var alt3 = WriteMainStrm(Path.Combine(folder, "Twin (2024) - 3.strm"), 3);
        var deleted = new Dictionary<string, int?> { [primary] = 1 };

        MovieRoleLedger Ledger(int[] listed)
        {
            var ledger = NewLedger();
            ledger.SetCatalogue(listed, complete: true);
            ledger.RegisterAlternative(primary, 9, alt9, 1, false, true);
            ledger.RegisterAlternative(primary, 3, alt3, 1, false, true);
            return ledger;
        }

        // The primary's stream is still listed, or nothing was deleted: nothing moves.
        Ledger([1, 3, 9]).Promote(deleted, FileSet(alt9, alt3), FileSet(alt9, alt3)).Should().BeEmpty();
        Ledger([3, 9]).Promote(new Dictionary<string, int?>(), FileSet(alt9, alt3), FileSet(alt9, alt3)).Should().BeEmpty();
        Ledger([3, 9]).Promote(new Dictionary<string, int?> { [primary] = null }, FileSet(alt9, alt3), FileSet(alt9, alt3)).Should().BeEmpty();
        File.Exists(primary).Should().BeFalse();

        var synced = FileSet(alt9, alt3);
        var promoted = Ledger([3, 9]).Promote(deleted, synced, FileSet(alt9, alt3));

        promoted.Should().ContainSingle().Which.StreamId.Should().Be(3, "the lowest stream id takes the name");
        File.Exists(primary).Should().BeTrue();
        File.Exists(alt3).Should().BeFalse();
        File.Exists(alt9).Should().BeTrue();
        synced.ContainsKey(primary).Should().BeTrue();
        synced.ContainsKey(alt3).Should().BeFalse();
    }

    [Fact]
    public void Promote_WaitsOnTheOwnersRealPrimaryNotOnTheGuestsOwnName()
    {
        var folder = Path.Combine(_libraryPath, "Alpha (2024) [tmdbid-42]");
        var ownerPrimary = WriteMainStrm(Path.Combine(folder, "Alpha (2024) [tmdbid-42] - FHD.strm"), 100);
        var guestPlain = Path.Combine(folder, "Alpha (2024) [tmdbid-42].strm");
        var guestAlt = WriteMainStrm(Path.Combine(folder, "Alpha (2024) [tmdbid-42] - 101.strm"), 101);
        var ledger = NewLedger();
        ledger.SetCatalogue([100, 101], complete: true);
        ledger.RegisterAlternative(guestPlain, 101, guestAlt, 100, true, true);

        ledger.SettleNewStreams(FileSet(ownerPrimary, guestAlt), FileSet(ownerPrimary, guestAlt)).Should().BeEmpty();
        ledger.Promote(new Dictionary<string, int?>(), FileSet(ownerPrimary, guestAlt), FileSet(ownerPrimary, guestAlt)).Should().BeEmpty();
        File.Exists(guestPlain).Should().BeFalse("the owner is listed, so the guest never moves to a name of its own");

        File.Delete(ownerPrimary);
        var later = NewLedger();
        later.SetCatalogue([101], complete: true);
        later.RegisterAlternative(guestPlain, 101, guestAlt, 100, true, true);
        later.Promote(new Dictionary<string, int?> { [ownerPrimary] = 100 }, FileSet(guestAlt), FileSet(guestAlt)).Should().ContainSingle();
        File.Exists(guestPlain).Should().BeTrue("the guest takes its own primary name, so the next sync has nothing to rename");
        File.Exists(ownerPrimary).Should().BeFalse();
        File.Exists(guestAlt).Should().BeFalse();
    }

    [Fact]
    public void Promote_DoesNotCountAFileOfAnotherProviderAsGone()
    {
        var folder = Path.Combine(_libraryPath, "Shared (2024)");
        var primary = Path.Combine(folder, "Shared (2024).strm");
        var alt = WriteMainStrm(Path.Combine(folder, "Shared (2024) - 100 - p2.strm"), 100);
        var ledger = NewLedger();
        ledger.SetCatalogue([100], complete: true);
        ledger.RegisterAlternative(primary, 100, alt, null, false, true);

        ledger.Promote(new Dictionary<string, int?> { [primary] = StrmOwnerResolver.OtherProvider }, FileSet(alt), FileSet(alt)).Should().BeEmpty();

        File.Exists(primary).Should().BeFalse();
        File.Exists(alt).Should().BeTrue();
    }

    [Fact]
    public void Settle_DecidesNothingFromAnIncompleteCatalogue()
    {
        var folder = Path.Combine(_libraryPath, "Gamma (2024)");
        var primary = WriteMainStrm(Path.Combine(folder, "Gamma (2024).strm"), 5);
        var alt = WriteMainStrm(Path.Combine(folder, "Gamma (2024) - 500.strm"), 500);
        var ledger = NewLedger();
        ledger.SetCatalogue([500], complete: false);
        ledger.NoteCreated(alt);
        ledger.RegisterAlternative(primary, 500, alt, 5, false, true);

        ledger.SettleNewStreams(FileSet(alt), FileSet(alt)).Should().BeEmpty();
        ledger.Promote(new Dictionary<string, int?> { [primary] = 5 }, FileSet(alt), FileSet(alt)).Should().BeEmpty();
        StrmSyncService.ParseMovieStreamId(File.ReadAllText(primary)).Should().Be(5);
    }

    [Fact]
    public void Settle_TakesAGonePrimaryOverInPlaceOnlyForAStreamThatIsNew()
    {
        var folder = Path.Combine(_libraryPath, "Gamma (2024)");
        var primary = WriteMainStrm(Path.Combine(folder, "Gamma (2024).strm"), 5);
        var established = WriteMainStrm(Path.Combine(folder, "Gamma (2024) - 500.strm"), 500);
        var ledger = NewLedger();
        ledger.SetCatalogue([500], complete: true);
        ledger.RegisterAlternative(primary, 500, established, 5, false, true);
        ledger.SettleNewStreams(FileSet(established), FileSet(established)).Should().BeEmpty("an alternative from an earlier run waits for cleanup instead");

        var added = WriteMainStrm(Path.Combine(folder, "Gamma (2024) - 600.strm"), 600);
        var fresh = NewLedger();
        fresh.SetCatalogue([500, 600], complete: true);
        fresh.NoteCreated(added);
        fresh.RegisterAlternative(primary, 600, added, 5, false, true);
        var synced = FileSet(established, added);
        fresh.SettleNewStreams(synced, FileSet(established, added)).Should().ContainSingle().Which.StreamId.Should().Be(600);

        StrmSyncService.ParseMovieStreamId(File.ReadAllText(primary)).Should().Be(600);
        File.Exists(added).Should().BeFalse();
        synced.ContainsKey(primary).Should().BeTrue();
    }

    [Fact]
    public void Settle_GivesAFolderWrittenThisRunToItsLowestStreamId_ButNotAnEstablishedPrimary()
    {
        var folder = Path.Combine(_libraryPath, "Twin (2024)");
        var primary = WriteMainStrm(Path.Combine(folder, "Twin (2024).strm"), 200);
        var alt = WriteMainStrm(Path.Combine(folder, "Twin (2024) - 100.strm"), 100);
        var kept = NewLedger();
        kept.SetCatalogue([100, 200], complete: true);
        kept.NoteCreated(alt);
        kept.RegisterPrimary(primary, 200, established: true);
        kept.RegisterAlternative(primary, 100, alt, 200, false, true);
        kept.SettleNewStreams(FileSet(primary, alt), FileSet(primary, alt)).Should().BeEmpty();

        var ledger = NewLedger();
        ledger.SetCatalogue([100, 200], complete: true);
        ledger.NoteCreated(primary);
        ledger.NoteCreated(alt);
        ledger.RegisterPrimary(primary, 200, established: false);
        ledger.RegisterAlternative(primary, 100, alt, 200, false, true);

        ledger.SettleNewStreams(FileSet(primary, alt), FileSet(primary, alt)).Should().ContainSingle();

        StrmSyncService.ParseMovieStreamId(File.ReadAllText(primary)).Should().Be(100);
        StrmSyncService.ParseMovieStreamId(File.ReadAllText(Path.Combine(folder, "Twin (2024) - 200.strm"))).Should().Be(200);
        File.Exists(alt).Should().BeFalse();
    }

    // The maintainer's first case. The guest of a TMDB group carries another label than the owner, so
    // the file named like the folder never existed. Waiting on that name moved the guest onto it while
    // the owner was still listed, on the first sync after the upgrade and, with cleanup on, on every
    // full sync after it.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AGroupWithDifferentLabels_IsLeftAloneWhileItsOwnerIsListed(bool upgradeFromMain, bool cleanup)
    {
        VodInfoWithTmdbId(100, "42");
        VodInfoWithTmdbId(101, "42");
        var folder = Path.Combine(_libraryPath, "Movies", "Alpha (2024) [tmdbid-42]");
        var ownerFile = Path.Combine(folder, "Alpha (2024) [tmdbid-42] - FHD.strm");
        var guestFile = Path.Combine(folder, "Alpha (2024) [tmdbid-42] - 101.strm");
        if (upgradeFromMain)
        {
            WriteMainStrm(ownerFile, 100);
            WriteMainStrm(guestFile, 101);
        }

        StreamInfo[] Streams() =>
        [
            new StreamInfo { StreamId = 100, Name = "Alpha (2024) - [FHD]", ContainerExtension = "mp4" },
            new StreamInfo { StreamId = 101, Name = "Beta (2024)", ContainerExtension = "mp4" },
        ];

        foreach (bool shipped in new[] { false, true, false, true })
        {
            var result = await RunMovieSyncAsync(Streams(), useShippedDefaults: shipped, groupByTmdbId: true, cleanupOrphans: cleanup).ConfigureAwait(true);

            Directory.GetFiles(folder, "*.strm").Select(Path.GetFileName).OrderBy(f => f, StringComparer.Ordinal)
                .Should().Equal(Path.GetFileName(guestFile), Path.GetFileName(ownerFile));
            (await StreamIdOfAsync(ownerFile).ConfigureAwait(true)).Should().Be(100);
            (await StreamIdOfAsync(guestFile).ConfigureAwait(true)).Should().Be(101);
            result.MoviesDeleted.Should().Be(0);
        }
    }

    // The same group once the owner is really gone: with cleanup on its file goes and the guest takes
    // that file's place; with cleanup off nothing moves.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AGroupWithDifferentLabels_WhenTheOwnerLeaves_OnlyCleanupHandsOverItsFile(bool cleanup)
    {
        VodInfoWithTmdbId(100, "42");
        VodInfoWithTmdbId(101, "42");
        var folder = Path.Combine(_libraryPath, "Movies", "Alpha (2024) [tmdbid-42]");
        await RunMovieSyncAsync(
            [
                new StreamInfo { StreamId = 100, Name = "Alpha (2024) - [FHD]", ContainerExtension = "mp4" },
                new StreamInfo { StreamId = 101, Name = "Beta (2024)", ContainerExtension = "mp4" },
            ],
            useShippedDefaults: false,
            groupByTmdbId: true).ConfigureAwait(true);

        foreach (bool shipped in new[] { false, true, false })
        {
            await RunMovieSyncAsync(
                [new StreamInfo { StreamId = 101, Name = "Beta (2024)", ContainerExtension = "mp4" }],
                useShippedDefaults: shipped,
                groupByTmdbId: true,
                cleanupOrphans: cleanup).ConfigureAwait(true);

            var files = Directory.GetFiles(folder, "*.strm");
            if (cleanup)
            {
                // One rename, straight to the guest's own primary name, and the same file on every later run.
                files.Select(Path.GetFileName).Should().Equal("Alpha (2024) [tmdbid-42].strm");
                (await StreamIdOfAsync(files[0]).ConfigureAwait(true)).Should().Be(101);
            }
            else
            {
                files.Select(Path.GetFileName).OrderBy(f => f, StringComparer.Ordinal)
                    .Should().Equal("Alpha (2024) [tmdbid-42] - 101.strm", "Alpha (2024) [tmdbid-42] - FHD.strm");
            }
        }
    }

    // A guest that joins the group in the same sync its owner leaves takes over at once. It goes
    // straight to its own primary name, not into the departed owner's labelled file, so the next
    // sync does not rename it a second time (each rename is a new item in Jellyfin).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANewGuestWhoseOwnerLeavesTheSameSync_TakesItsOwnNameOnce(bool cleanup)
    {
        VodInfoWithTmdbId(100, "42");
        VodInfoWithTmdbId(101, "42");
        var folder = Path.Combine(_libraryPath, "Movies", "Alpha (2024) [tmdbid-42]");
        await RunMovieSyncAsync(
            [new StreamInfo { StreamId = 100, Name = "Alpha (2024) - [FHD]", ContainerExtension = "mp4" }],
            useShippedDefaults: false,
            groupByTmdbId: true).ConfigureAwait(true);
        Directory.GetFiles(folder, "*.strm").Select(Path.GetFileName).Should().Equal("Alpha (2024) [tmdbid-42] - FHD.strm");

        foreach (bool shipped in new[] { false, true, false })
        {
            await RunMovieSyncAsync(
                [new StreamInfo { StreamId = 101, Name = "Beta (2024)", ContainerExtension = "mp4" }],
                useShippedDefaults: shipped,
                groupByTmdbId: true,
                cleanupOrphans: cleanup).ConfigureAwait(true);

            var files = Directory.GetFiles(folder, "*.strm");
            files.Select(Path.GetFileName).Should().Equal("Alpha (2024) [tmdbid-42].strm");
            (await StreamIdOfAsync(files[0]).ConfigureAwait(true)).Should().Be(101);
        }
    }

    // The maintainer's second case. A provider that renumbers every id leaves each primary naming a
    // stream that no longer exists. Each new stream rewrites it in place, as before alternatives, so
    // no movie gets a second file and cleanup has nothing to block on.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AProviderRenumberingItsIds_RewritesEveryPrimaryInPlace(bool cleanup)
    {
        const int Count = 12;
        for (int i = 1; i <= Count; i++)
        {
            WriteMainStrm(Path.Combine(_libraryPath, "Movies", $"Movie {i:00} (2024)", $"Movie {i:00} (2024).strm"), i);
        }

        StreamInfo[] Renumbered() => Enumerable.Range(1, Count)
            .Select(i => new StreamInfo { StreamId = 1000 + i, Name = $"Movie {i:00} (2024)", ContainerExtension = "mp4" })
            .ToArray();

        foreach (bool shipped in new[] { false, true, false })
        {
            var result = await RunMovieSyncAsync(Renumbered(), useShippedDefaults: shipped, cleanupOrphans: cleanup).ConfigureAwait(true);

            for (int i = 1; i <= Count; i++)
            {
                var folder = Path.Combine(_libraryPath, "Movies", $"Movie {i:00} (2024)");
                var files = Directory.GetFiles(folder, "*.strm");
                files.Select(Path.GetFileName).Should().Equal($"Movie {i:00} (2024).strm");
                (await StreamIdOfAsync(files[0]).ConfigureAwait(true)).Should().Be(1000 + i);
            }

            result.OrphanCleanupBlockedByThreshold.Should().BeFalse();
            result.MoviesDeleted.Should().Be(0);
        }
    }

    // Movies arrive in category batches. The stream that owns the primary on disk is only in the second
    // batch, so when the first batch's stream meets that file it cannot yet tell the owner is listed.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APrimaryOnDisk_StaysWithItsStream_WhenThatStreamIsListedInALaterBatch(bool cleanup)
    {
        var folder = Path.Combine(_libraryPath, "Movies", "Gamma (2024)");
        WriteMainStrm(Path.Combine(folder, "Gamma (2024).strm"), 5);
        SetTwoCategories(
            new StreamInfo { StreamId = 500, Name = "Gamma (2024)", ContainerExtension = "mp4", CategoryId = 1 },
            new StreamInfo { StreamId = 5, Name = "Gamma (2024)", ContainerExtension = "mp4", CategoryId = 2 });
        _configure = p => p.CategoryBatchSize = 1;

        foreach (bool shipped in new[] { false, true, false })
        {
            await RunSyncAsync(syncMovies: true, syncSeries: false, shipped, providerCount: 1, proactiveMediaInfo: false, groupByTmdbId: false, cleanup).ConfigureAwait(true);

            (await StreamIdOfAsync(Path.Combine(folder, "Gamma (2024).strm")).ConfigureAwait(true)).Should().Be(5);
            (await StreamIdOfAsync(Path.Combine(folder, "Gamma (2024) - 500.strm")).ConfigureAwait(true)).Should().Be(500);
            Directory.GetFiles(folder, "*.strm").Should().HaveCount(2);
        }
    }

    // A new folder gives the plain name to the lowest stream id, not to whichever stream the sync reached
    // first, also when the two come in different category batches.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheLowestStreamIdGetsThePlainName_EvenWhenItsCategoryComesLater(bool cleanup)
    {
        var folder = Path.Combine(_libraryPath, "Movies", "Twin Movie (2024)");
        SetTwoCategories(
            new StreamInfo { StreamId = 200, Name = "Twin Movie (2024)", ContainerExtension = "mp4", CategoryId = 1 },
            new StreamInfo { StreamId = 100, Name = "Twin Movie (2024)", ContainerExtension = "mp4", CategoryId = 2 });
        _configure = p => p.CategoryBatchSize = 1;

        foreach (bool shipped in new[] { false, true, false })
        {
            await RunSyncAsync(syncMovies: true, syncSeries: false, shipped, providerCount: 1, proactiveMediaInfo: false, groupByTmdbId: false, cleanup).ConfigureAwait(true);

            (await StreamIdOfAsync(Path.Combine(folder, "Twin Movie (2024).strm")).ConfigureAwait(true)).Should().Be(100);
            (await StreamIdOfAsync(Path.Combine(folder, "Twin Movie (2024) - 200.strm")).ConfigureAwait(true)).Should().Be(200);
            Directory.GetFiles(folder, "*.strm").Should().HaveCount(2);
        }
    }

    private void SetTwoCategories(StreamInfo first, StreamInfo second)
    {
        _client.Setup(c => c.GetVodCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Category> { new() { CategoryId = 1, CategoryName = "One" }, new() { CategoryId = 2, CategoryName = "Two" } });
        _client.Setup(c => c.GetVodStreamsByCategoryAsync(It.IsAny<ConnectionInfo>(), 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<StreamInfo> { first });
        _client.Setup(c => c.GetVodStreamsByCategoryAsync(It.IsAny<ConnectionInfo>(), 2, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<StreamInfo> { second });
    }

    [Fact]
    public async Task TwoStreamsWithDifferentQualityTags_BothWriteAndNothingCollides()
    {
        // The regression guard for #74's actual feature: distinct tags still group into one
        // folder as separate versions, which is what the version dropdown is built on.
        var result = await RunMovieSyncAsync(
            new StreamInfo { StreamId = 100, Name = "Variant Movie (2024) - [FHD]", ContainerExtension = "mp4" },
            new StreamInfo { StreamId = 200, Name = "Variant Movie (2024) - [4K]", ContainerExtension = "mp4" })
            .ConfigureAwait(true);

        var movieFolder = Path.Combine(_libraryPath, "Movies", "Variant Movie (2024)");
        Directory.GetFiles(movieFolder, "*.strm").Should().HaveCount(2);
        result.MovieNameCollisions.Should().Be(0);
        result.MoviesCreated.Should().Be(2);
    }

    // GitHub #186: a 3D stream is a version of the plain movie, labelled "3D" in the version picker
    // instead of getting a folder of its own or a stream id.
    [Fact]
    public async Task APlainAndA3DStream_AreTwoVersionsInOneFolder()
    {
        var result = await RunMovieSyncAsync(
            new StreamInfo { StreamId = 100, Name = "Spider-Man: Far from Home (2019)", ContainerExtension = "mp4" },
            new StreamInfo { StreamId = 200, Name = "3D Spider-Man: Far from Home (2019)", ContainerExtension = "mp4" })
            .ConfigureAwait(true);

        var movieFolder = Path.Combine(_libraryPath, "Movies", "Spider-Man - Far from Home (2019)");
        Directory.GetFiles(movieFolder, "*.strm").Select(Path.GetFileName).OrderBy(f => f, StringComparer.Ordinal)
            .Should().Equal("Spider-Man - Far from Home (2019) - 3D.strm", "Spider-Man - Far from Home (2019).strm");
        Directory.GetDirectories(Path.Combine(_libraryPath, "Movies")).Should().ContainSingle();
        result.MovieNameCollisions.Should().Be(0);
    }

    [Fact]
    public async Task TwoStreamsSharingAVersionTag_AreKeptTheSameWayAsAQualityTag()
    {
        // V1/V2 became version labels in #75, so they share a name exactly like FHD does.
        var result = await RunMovieSyncAsync(
            new StreamInfo { StreamId = 100, Name = "Tagged Movie (2024) - [V1]", ContainerExtension = "mp4" },
            new StreamInfo { StreamId = 200, Name = "Tagged Movie (2024) - [V1]", ContainerExtension = "mp4" })
            .ConfigureAwait(true);

        result.MovieNameCollisions.Should().Be(0);
        Directory.GetFiles(Path.Combine(_libraryPath, "Movies", "Tagged Movie (2024)"), "*.strm")
            .Should().HaveCount(2);
    }

    // syncedFiles doubles as the orphan-protection set: the incremental and smart-skip paths bulk-add
    // existing .strm files to it so cleanup leaves them alone. Both default to on, and the first
    // version of this guard reused that dictionary as its collision detector, which would have made
    // "this file exists" indistinguishable from "another stream wrote this". A stale URL would then
    // never be refreshed. These runs use the shipped defaults, unlike the tests above.
    [Fact]
    public async Task DefaultConfigWithIncrementalAndSmartSkip_ReportsNoCollisionsForDistinctMovies()
    {
        StreamInfo[] Streams() =>
        [
            new StreamInfo { StreamId = 100, Name = "Alpha Movie (2024)", ContainerExtension = "mp4" },
            new StreamInfo { StreamId = 200, Name = "Beta Movie (2024)", ContainerExtension = "mp4" },
        ];

        var first = await RunMovieSyncAsync(Streams(), useShippedDefaults: true).ConfigureAwait(true);
        first.MovieNameCollisions.Should().Be(0);
        first.MoviesCreated.Should().Be(2);

        // Second run over the same catalogue: the files now exist, so the skip and orphan-protection
        // paths are the ones doing the work. Nothing here is a collision.
        var second = await RunMovieSyncAsync(Streams(), useShippedDefaults: true).ConfigureAwait(true);
        second.MovieNameCollisions.Should().Be(0, "an existing file is not another stream's claim");
        second.MoviesCreated.Should().Be(0);

        Directory.GetFiles(Path.Combine(_libraryPath, "Movies"), "*.strm", SearchOption.AllDirectories)
            .Should().HaveCount(2);
    }

    // The guard sits in the write loop, immediately before the branch that rewrites a STRM whose
    // URL no longer matches. If it treated "this file exists" as a collision, that rewrite would
    // never happen and a provider URL change would leave the library pointing at a dead host.
    [Fact]
    public async Task DefaultConfig_ChangedProviderUrlIsStillRewritten()
    {
        var first = await RunMovieSyncAsync(
            [new StreamInfo { StreamId = 100, Name = "Refresh Movie (2024)", ContainerExtension = "mp4" }],
            useShippedDefaults: true).ConfigureAwait(true);
        first.MoviesCreated.Should().Be(1);

        var strm = Directory.GetFiles(Path.Combine(_libraryPath, "Movies"), "*.strm", SearchOption.AllDirectories).Single();
        (await File.ReadAllTextAsync(strm).ConfigureAwait(true)).Should().EndWith("/100.mp4");

        // Same movie, same name, different container. The URL changes, so the stream counts as
        // modified and reaches the write loop, where the file already exists.
        var second = await RunMovieSyncAsync(
            [new StreamInfo { StreamId = 100, Name = "Refresh Movie (2024)", ContainerExtension = "mkv" }],
            useShippedDefaults: true).ConfigureAwait(true);

        second.MovieNameCollisions.Should().Be(0, "an existing file is not another stream's claim");
        second.MoviesUpdated.Should().Be(1, "a changed provider URL still has to be rewritten");
        (await File.ReadAllTextAsync(strm).ConfigureAwait(true)).Should().EndWith("/100.mkv");
    }

    // Episodes collide on series name plus season and episode number. The wiring is the same two
    // hops as the movie counter (local -> provider result -> global result), and the movie one was
    // missing its second hop while the guard itself worked, so this path needs its own run.
    [Fact]
    public async Task TwoEpisodesSharingSeasonAndEpisodeNumber_WriteOneFileAndCountTheCollision()
    {
        // The episode title is part of the file name, so a collision needs that to match too.
        // Providers routinely send no title at all, which collapses both to "<series> - S01E01.strm".
        var result = await RunSeriesSyncAsync(
            new Episode { EpisodeId = 11, EpisodeNum = 1, Season = 1, Title = string.Empty, ContainerExtension = "mkv" },
            new Episode { EpisodeId = 22, EpisodeNum = 1, Season = 1, Title = string.Empty, ContainerExtension = "mkv" })
            .ConfigureAwait(true);

        result.EpisodeNameCollisions.Should().Be(1);
        result.Errors.Should().Be(0);
        Directory.GetFiles(Path.Combine(_libraryPath, "Series"), "*.strm", SearchOption.AllDirectories)
            .Should().HaveCount(1);
        _log.Should().Contain(l => l.StartsWith("[Warning] STRM name collision for series", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EpisodesWithDistinctNumbers_BothWriteAndNothingCollides()
    {
        var result = await RunSeriesSyncAsync(
            new Episode { EpisodeId = 11, EpisodeNum = 1, Season = 1, Title = "First", ContainerExtension = "mkv" },
            new Episode { EpisodeId = 22, EpisodeNum = 2, Season = 1, Title = "Second", ContainerExtension = "mkv" })
            .ConfigureAwait(true);

        result.EpisodeNameCollisions.Should().Be(0);
        result.EpisodesCreated.Should().Be(2);
        Directory.GetFiles(Path.Combine(_libraryPath, "Series"), "*.strm", SearchOption.AllDirectories)
            .Should().HaveCount(2);
    }

    // GitHub #208: a provider listed each episode of a season twice under different stream ids.
    // Only one file per number can be written, but the completeness checks compared the files on
    // disk with the raw number of listed entries, so the series looked incomplete on every run and
    // was fetched and rewritten each time. The count has to be the number of files a sync can write.
    [Fact]
    public async Task DuplicateEpisodeNumbers_AnIncrementalSyncDoesNotFetchTheSeriesAgain()
    {
        var episodes = DuplicatedSeason();
        await RunSeriesSyncAsync(useShippedDefaults: true, episodes).ConfigureAwait(true);
        var second = await RunSeriesSyncAsync(useShippedDefaults: true, episodes).ConfigureAwait(true);

        _client.Verify(c => c.GetSeriesStreamsBySeriesAsync(It.IsAny<ConnectionInfo>(), 7, It.IsAny<CancellationToken>()), Times.Once());
        second.EpisodeNameCollisions.Should().Be(0);
        _log.Should().NotContain(l => l.Contains("because local STRM files are missing", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DuplicateEpisodeNumbers_SmartSkipKeepsTheSeriesWhenEveryFileIsThere()
    {
        _configure = p => p.EnableIncrementalSync = false;
        var episodes = DuplicatedSeason();
        var first = await RunSeriesSyncAsync(useShippedDefaults: true, episodes).ConfigureAwait(true);
        var second = await RunSeriesSyncAsync(useShippedDefaults: true, episodes).ConfigureAwait(true);

        first.EpisodesCreated.Should().Be(2);
        first.EpisodeNameCollisions.Should().Be(2);

        // A smart-skipped series never reaches the write loop, so nothing collides the second time.
        second.EpisodeNameCollisions.Should().Be(0);
        second.EpisodesCreated.Should().Be(0);
    }

    [Fact]
    public async Task DuplicateEpisodeNumbers_AMissingFileIsStillRepaired()
    {
        var episodes = DuplicatedSeason();
        await RunSeriesSyncAsync(useShippedDefaults: true, episodes).ConfigureAwait(true);
        var files = Directory.GetFiles(Path.Combine(_libraryPath, "Series"), "*.strm", SearchOption.AllDirectories);
        File.Delete(files[0]);

        var second = await RunSeriesSyncAsync(useShippedDefaults: true, episodes).ConfigureAwait(true);

        second.EpisodesCreated.Should().Be(1);
        Directory.GetFiles(Path.Combine(_libraryPath, "Series"), "*.strm", SearchOption.AllDirectories).Should().HaveCount(2);
    }

    // CodeRabbit on #213: once duplicates count once, a duplicated season that goes from E01/E02
    // to E01/E03 still counts two files, and the old E02 file must not stand in for the new E03.
    [Fact]
    public async Task DuplicateEpisodeNumbers_SmartSkipStillWritesANewNumberWhenTheCountStaysTheSame()
    {
        _configure = p => p.EnableIncrementalSync = false;
        await RunSeriesSyncAsync(useShippedDefaults: true, DuplicatedSeason()).ConfigureAwait(true);

        var changed = DuplicatedSeason().Select(e => e.EpisodeNum == 2
            ? new Episode { EpisodeId = e.EpisodeId + 1000, EpisodeNum = 3, Season = 1, Title = "Third", ContainerExtension = "mkv" }
            : e).ToArray();
        var second = await RunSeriesSyncAsync(useShippedDefaults: true, changed).ConfigureAwait(true);

        second.EpisodesCreated.Should().Be(1);
        Directory.GetFiles(Path.Combine(_libraryPath, "Series"), "*S01E03*.strm", SearchOption.AllDirectories).Should().HaveCount(1);
    }

    [Fact]
    public async Task SmartSkip_ARetitledEpisodeKeepsItsFile()
    {
        _configure = p => p.EnableIncrementalSync = false;
        await RunSeriesSyncAsync(
            useShippedDefaults: true,
            new Episode { EpisodeId = 11, EpisodeNum = 1, Season = 1, Title = "Episode 1", ContainerExtension = "mkv" }).ConfigureAwait(true);

        var second = await RunSeriesSyncAsync(
            useShippedDefaults: true,
            new Episode { EpisodeId = 11, EpisodeNum = 1, Season = 1, Title = "The Real Title", ContainerExtension = "mkv" }).ConfigureAwait(true);

        second.EpisodesCreated.Should().Be(0);
        Directory.GetFiles(Path.Combine(_libraryPath, "Series"), "*.strm", SearchOption.AllDirectories).Should().HaveCount(1);
    }

    // CodeRabbit on #213: a removal pattern can take out the " - " before SxxEyy, and such files
    // must still count as present, or the series is rewritten on every sync.
    [Fact]
    public async Task SmartSkip_KeepsASeriesWhoseFileNamesARemovalPatternChanged()
    {
        _configure = p =>
        {
            p.EnableIncrementalSync = false;
            p.RegexRemovalPatterns = "[ ]+-[ ]+";
        };
        var episodes = DuplicatedSeason();
        var first = await RunSeriesSyncAsync(useShippedDefaults: true, episodes).ConfigureAwait(true);
        Directory.GetFiles(Path.Combine(_libraryPath, "Series"), "*S01E01Pilot.strm", SearchOption.AllDirectories).Should().HaveCount(1);

        var second = await RunSeriesSyncAsync(useShippedDefaults: true, episodes).ConfigureAwait(true);

        first.EpisodesCreated.Should().Be(2);
        second.EpisodeNameCollisions.Should().Be(0);
    }

    // CodeRabbit on #213: the incremental check runs before any fetch, so a count alone let the
    // stale E02 file stand in for a deleted E03 as long as last_modified stayed the same. The
    // snapshot now records the listed numbers and the check looks for each one.
    [Fact]
    public async Task DuplicateEpisodeNumbers_IncrementalSyncRestoresADeletedEpisodeWhenAStaleFileIsLeft()
    {
        _seriesLastModified = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await RunSeriesSyncAsync(useShippedDefaults: true, DuplicatedSeason()).ConfigureAwait(true);

        var changed = DuplicatedSeason().Select(e => e.EpisodeNum == 2
            ? new Episode { EpisodeId = e.EpisodeId + 1000, EpisodeNum = 3, Season = 1, Title = "Third", ContainerExtension = "mkv" }
            : e).ToArray();
        _seriesLastModified = _seriesLastModified.Value.AddDays(1);
        await RunSeriesSyncAsync(useShippedDefaults: true, changed).ConfigureAwait(true);

        var third = Directory.GetFiles(Path.Combine(_libraryPath, "Series"), "*S01E03*.strm", SearchOption.AllDirectories).Should().ContainSingle().Subject;
        File.Delete(third);

        var last = await RunSeriesSyncAsync(useShippedDefaults: true, changed).ConfigureAwait(true);

        last.EpisodesCreated.Should().Be(1);
        File.Exists(third).Should().BeTrue();
    }

    // Two numbers, each listed twice with the same title, as in the #208 report.
    private static Episode[] DuplicatedSeason() =>
    [
        new Episode { EpisodeId = 101, EpisodeNum = 1, Season = 1, Title = "Pilot", ContainerExtension = "mkv" },
        new Episode { EpisodeId = 102, EpisodeNum = 2, Season = 1, Title = "Second", ContainerExtension = "mkv" },
        new Episode { EpisodeId = 201, EpisodeNum = 1, Season = 1, Title = "Pilot", ContainerExtension = "mkv" },
        new Episode { EpisodeId = 202, EpisodeNum = 2, Season = 1, Title = "Second", ContainerExtension = "mkv" },
    ];

    private Task<SyncResult> RunSeriesSyncAsync(params Episode[] episodes)
        => RunSeriesSyncAsync(useShippedDefaults: false, episodes);

    private async Task<SyncResult> RunSeriesSyncAsync(bool useShippedDefaults, params Episode[] episodes)
    {
        _client.Setup(c => c.GetSeriesCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Category> { new() { CategoryId = 1, CategoryName = "Shows" } });
        _client.Setup(c => c.GetSeriesByCategoryAsync(It.IsAny<ConnectionInfo>(), 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Series> { new() { SeriesId = 7, Name = "Collide Show (2024)", LastModified = _seriesLastModified } });
        _client.Setup(c => c.GetSeriesStreamsBySeriesAsync(It.IsAny<ConnectionInfo>(), 7, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SeriesStreamInfo
            {
                Seasons = new List<Season> { new() { SeasonNumber = 1 } },
                Episodes = new Dictionary<int, ICollection<Episode>> { [1] = new List<Episode>(episodes) },
            });

        return await RunSyncAsync(syncMovies: false, syncSeries: true, useShippedDefaults: useShippedDefaults).ConfigureAwait(true);
    }

    // Neither comparer is safe on both platforms: case-sensitively "The Matrix" and "THE MATRIX"
    // are two real paths and folding them refuses a legitimate write, case-insensitively they are
    // one file and not folding them lets the second silently overwrite the first. The guard follows
    // the filesystem, so this test asserts what the host actually does rather than one platform's
    // answer, and fails if the two ever disagree.
    [Fact]
    public async Task TitlesDifferingOnlyInCase_BothSurviveWhateverTheFilesystem()
    {
        // Case-sensitively these are two folders; case-insensitively one folder, where the
        // second stream becomes an alternative. Either way nothing is lost or overwritten.
        var result = await RunMovieSyncAsync(
            new StreamInfo { StreamId = 100, Name = "Case Movie (2024)", ContainerExtension = "mp4" },
            new StreamInfo { StreamId = 200, Name = "CASE MOVIE (2024)", ContainerExtension = "mp4" })
            .ConfigureAwait(true);

        var written = Directory.GetFiles(Path.Combine(_libraryPath, "Movies"), "*.strm", SearchOption.AllDirectories);
        result.Errors.Should().Be(0);
        result.MovieNameCollisions.Should().Be(0);
        written.Should().HaveCount(2);
    }

    private static bool IsCaseSensitive(string dir)
    {
        var probe = Path.Combine(dir, "CaseProbe.tmp");
        File.WriteAllText(probe, string.Empty);
        try
        {
            return !File.Exists(Path.Combine(dir, "caseprobe.tmp"));
        }
        finally
        {
            File.Delete(probe);
        }
    }

    // Providers are allowed to share a LibraryPath: PluginConfiguration records
    // HasDuplicateLibraryPaths but nothing refuses the config. A per-provider claim set would let
    // the second provider overwrite the first one's file with nothing counted.
    [Fact]
    public async Task TwoProvidersSharingALibraryPath_NeverOverwriteEachOther()
    {
        _client.Setup(c => c.GetVodCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Category> { new() { CategoryId = 1, CategoryName = "Movies" } });
        _client.Setup(c => c.GetVodStreamsByCategoryAsync(It.IsAny<ConnectionInfo>(), 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<StreamInfo>
            {
                new() { StreamId = 100, Name = "Shared Movie (2024)", ContainerExtension = "mp4" },
            });

        var result = await RunSyncAsync(syncMovies: true, syncSeries: false, useShippedDefaults: false, providerCount: 2)
            .ConfigureAwait(true);

        // The second provider's copy is an alternative next to the first one's file.
        result.MovieNameCollisions.Should().Be(0);
        Directory.GetFiles(Path.Combine(_libraryPath, "Movies", "Shared Movie (2024)"), "*.strm")
            .Select(Path.GetFileName).OrderBy(f => f, StringComparer.Ordinal)
            .Should().Equal("Shared Movie (2024) - 100 - p2.strm", "Shared Movie (2024).strm");
    }

    // Stream ids are only unique within a provider. Provider 0 and provider 1 both list a stream 100
    // for the same title; whichever leaves, the other one's file must neither be kept as if it were
    // its own nor left without a primary. Each provider only cleans up what its own URLs wrote.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task WhenOneProvidersStreamLeaves_TheOtherProvidersSameNumberedStreamIsNotTakenForIt(int leaving)
    {
        int staying = 1 - leaving;
        StreamInfo SharedMovie() => new() { StreamId = 100, Name = "Shared Movie (2024)", ContainerExtension = "mp4" };
        SetProviderCatalogue(0, SharedMovie());
        SetProviderCatalogue(1, SharedMovie());

        await RunSyncAsync(syncMovies: true, syncSeries: false, useShippedDefaults: true, providerCount: 2).ConfigureAwait(true);

        var folder = Path.Combine(_libraryPath, "Movies", "Shared Movie (2024)");
        Directory.GetFiles(folder, "*.strm").Should().HaveCount(2, "the second provider's copy is an alternative");

        SetProviderCatalogue(leaving, new StreamInfo { StreamId = 999, Name = "Other Movie (2023)", ContainerExtension = "mp4" });
        SetProviderCatalogue(staying, SharedMovie());
        _configure = p => p.CleanupOrphans = true;

        // The leaving provider removes its own file; the staying one never touches it, because its
        // catalogue cannot say that stream is gone, and the next full sync names its own file like the folder.
        await RunSyncAsync(syncMovies: true, syncSeries: false, useShippedDefaults: true, providerCount: 2).ConfigureAwait(true);
        await RunSyncAsync(syncMovies: true, syncSeries: false, useShippedDefaults: false, providerCount: 2).ConfigureAwait(true);

        var remaining = Directory.GetFiles(folder, "*.strm");
        remaining.Select(Path.GetFileName).Should().Equal("Shared Movie (2024).strm");
        (await File.ReadAllTextAsync(remaining[0]).ConfigureAwait(true))
            .Should().StartWith($"http://provider{staying}.test/movie/", "the leaving provider's file is gone and the other one is the primary");
    }

    // Both providers keep listing the same stream and both clean up. Neither provider's file is gone, so
    // after the first sync settles nothing is created or deleted any more, as on main.
    [Fact]
    public async Task TwoProvidersSharingAPath_WithCleanupOn_LeaveEachOthersFilesAloneOverSeveralSyncs()
    {
        StreamInfo SharedMovie() => new() { StreamId = 100, Name = "Shared Movie (2024)", ContainerExtension = "mp4" };
        SetProviderCatalogue(0, SharedMovie());
        SetProviderCatalogue(1, SharedMovie());
        _configure = p => p.CleanupOrphans = true;
        var folder = Path.Combine(_libraryPath, "Movies", "Shared Movie (2024)");

        await RunSyncAsync(syncMovies: true, syncSeries: false, useShippedDefaults: false, providerCount: 2).ConfigureAwait(true);
        var settled = Directory.GetFiles(folder, "*.strm").Select(Path.GetFileName).OrderBy(f => f, StringComparer.Ordinal).ToArray();

        for (int i = 0; i < 3; i++)
        {
            var result = await RunSyncAsync(syncMovies: true, syncSeries: false, useShippedDefaults: false, providerCount: 2).ConfigureAwait(true);

            result.MoviesCreated.Should().Be(0);
            result.MoviesDeleted.Should().Be(0);
            Directory.GetFiles(folder, "*.strm").Select(Path.GetFileName).OrderBy(f => f, StringComparer.Ordinal).Should().Equal(settled);
        }
    }

    // Both providers list a stream 100 and the first one also lists a second stream with the same
    // title. Everything is kept: the primary, the first provider's alternative with its bare id,
    // and the second provider's stream 100 under its own tag instead of a refused collision.
    [Fact]
    public async Task SameStreamIdOnTwoProviders_BothAlternativesAreWritten()
    {
        StreamInfo Movie(int id) => new() { StreamId = id, Name = "Shared Movie (2024)", ContainerExtension = "mp4" };
        SetProviderCatalogue(0, Movie(100), Movie(200));
        SetProviderCatalogue(1, Movie(100));

        var result = await RunSyncAsync(syncMovies: true, syncSeries: false, useShippedDefaults: false, providerCount: 2).ConfigureAwait(true);

        var files = Directory.GetFiles(Path.Combine(_libraryPath, "Movies", "Shared Movie (2024)"), "*.strm")
            .Select(Path.GetFileName).ToArray();
        result.MovieNameCollisions.Should().Be(0);
        files.Should().HaveCount(3);
        files.Should().Contain("Shared Movie (2024) - 100 - p2.strm");
        files.Should().Contain("Shared Movie (2024).strm");
    }

    // A file the second provider wrote before tags existed keeps its name: renaming it would make
    // Jellyfin see a new item and lose its watched state.
    [Fact]
    public async Task AnUntaggedFileOfTheSecondProvider_KeepsItsName()
    {
        var folder = Path.Combine(_libraryPath, "Movies", "Shared Movie (2024)");
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "Shared Movie (2024).strm"), "http://provider0.test/movie/u/p/100.mp4").ConfigureAwait(true);
        await File.WriteAllTextAsync(Path.Combine(folder, "Shared Movie (2024) - 100.strm"), "http://provider1.test/movie/u/p/100.mp4").ConfigureAwait(true);
        StreamInfo Movie() => new() { StreamId = 100, Name = "Shared Movie (2024)", ContainerExtension = "mp4" };
        SetProviderCatalogue(0, Movie());
        SetProviderCatalogue(1, Movie());

        await RunSyncAsync(syncMovies: true, syncSeries: false, useShippedDefaults: false, providerCount: 2).ConfigureAwait(true);

        Directory.GetFiles(folder, "*.strm").Select(Path.GetFileName).OrderBy(f => f, StringComparer.Ordinal)
            .Should().Equal("Shared Movie (2024) - 100.strm", "Shared Movie (2024).strm");
    }

    // The same file name belongs to the first provider when the URL says so, so it is not taken for
    // the second provider's legacy file.
    [Fact]
    public async Task AnUntaggedFileOfTheFirstProvider_IsNotTakenForTheSecondProvidersOwn()
    {
        var folder = Path.Combine(_libraryPath, "Movies", "Shared Movie (2024)");
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "Shared Movie (2024).strm"), "http://provider0.test/movie/u/p/200.mp4").ConfigureAwait(true);
        await File.WriteAllTextAsync(Path.Combine(folder, "Shared Movie (2024) - 100.strm"), "http://provider0.test/movie/u/p/100.mp4").ConfigureAwait(true);
        StreamInfo Movie(int id) => new() { StreamId = id, Name = "Shared Movie (2024)", ContainerExtension = "mp4" };
        SetProviderCatalogue(0, Movie(200), Movie(100));
        SetProviderCatalogue(1, Movie(100));

        await RunSyncAsync(syncMovies: true, syncSeries: false, useShippedDefaults: false, providerCount: 2).ConfigureAwait(true);

        var files = Directory.GetFiles(folder, "*.strm").Select(Path.GetFileName).ToArray();
        files.Should().HaveCount(3);
        files.Should().Contain("Shared Movie (2024) - 100 - p2.strm");
        (await File.ReadAllTextAsync(Path.Combine(folder, "Shared Movie (2024) - 100.strm")).ConfigureAwait(true))
            .Should().StartWith("http://provider0.test/");
    }

    [Theory]
    [InlineData(null, "Movie - 100.strm")]
    [InlineData("p2", "Movie - 100 - p2.strm")]
    public void AlternativeFileName_AddsTheProviderTagOnlyWhenThereIsOne(string? tag, string expected)
        => StrmSyncService.AlternativeFileName("Movie.strm", 100, tag).Should().Be(expected);

    [Fact]
    public void AlternativeTag_TagsEveryProviderOfASharedPathButTheFirst()
    {
        var first = new ProviderConfig { BaseUrl = "http://a", Username = "u", LibraryPath = "/media" };
        var other = new ProviderConfig { BaseUrl = "http://o", Username = "u", LibraryPath = "/other" };
        var second = new ProviderConfig { BaseUrl = "http://b", Username = "u", LibraryPath = "/media/" };
        var third = new ProviderConfig { BaseUrl = "http://c", Username = "u", LibraryPath = " /MEDIA " };
        var providers = new[] { first, other, second, third };

        StrmSyncService.AlternativeTag(providers, first).Should().BeNull();
        StrmSyncService.AlternativeTag(providers, other).Should().BeNull("it is alone on its path");
        StrmSyncService.AlternativeTag(providers, second).Should().Be("p2");
        StrmSyncService.AlternativeTag(providers, third).Should().Be("p3");

        second.IsEnabled = false;
        StrmSyncService.AlternativeTag(providers, third).Should().Be("p3", "switching a provider off renames nothing");
    }

    [Fact]
    public void AlternativeTag_FindsAProviderThatIsACopyOfAConfiguredOne()
    {
        var first = new ProviderConfig { BaseUrl = "http://a", Username = "u", LibraryPath = "/media" };
        var second = new ProviderConfig { BaseUrl = "http://b", Username = "u", LibraryPath = "/media" };
        var copy = new ProviderConfig { BaseUrl = "http://b", Username = "u", LibraryPath = "/media" };

        StrmSyncService.AlternativeTag(new[] { first, second }, copy).Should().Be("p2");
    }

    [Theory]
    [InlineData("http://a.test/movie/u/p/100.mp4", "http://a.test", true, 100)]
    [InlineData("http://a.test/movie/u/p/100.mp4", "http://a.test/", true, 100)]
    [InlineData("HTTP://A.TEST/movie/u/p/100.mp4", "http://a.test", true, 100)]
    [InlineData("http://b.test/movie/u/p/100.mp4", "http://a.test", true, StrmOwnerResolver.OtherProvider)]
    [InlineData("http://a.test:8080/movie/u/p/100.mp4", "http://a.test", true, StrmOwnerResolver.OtherProvider)]
    [InlineData("http://b.test/movie/u/p/100.mp4", "http://a.test", false, 100)]
    [InlineData("http://d.test/proxy/vod/movie/abc?stream_id=5", "http://a.test", true, null)]
    [InlineData(null, "http://a.test", true, null)]
    public void StrmOwnerResolver_NamesTheProviderOnlyWhenPathsAreShared(string? url, string baseUrl, bool scoped, int? expected)
        => new StrmOwnerResolver(baseUrl, scoped).OwnerOf(url).Should().Be(expected);

    // A BaseUrl configured with a trailing slash ends up in the STRM as ".../movie/" after a double
    // slash. That file is still this provider's (CodeRabbit).
    [Theory]
    [InlineData("http://a.test//movie/u/p/100.mp4", 100)]
    [InlineData("http://a.test/movie/u/p/100.mp4", 100)]
    [InlineData("http://b.test//movie/u/p/100.mp4", StrmOwnerResolver.OtherProvider)]
    [InlineData("http://a.test//movie/v/p/100.mp4", StrmOwnerResolver.OtherProvider)]
    public void StrmOwnerResolver_AcceptsABaseUrlWithATrailingSlash(string url, int expected)
        => new StrmOwnerResolver("http://a.test/", ScopeToProvider: true, Username: "u").OwnerOf(url).Should().Be(expected);

    // Two accounts on one server share the host and differ only in the segment after "/movie/".
    // The password is not compared: changing it must not turn the provider's own files foreign.
    [Theory]
    [InlineData("http://a.test/movie/u/p/100.mp4", "u", 100)]
    [InlineData("http://a.test/movie/u/other-password/100.mp4", "u", 100)]
    [InlineData("http://a.test/movie/v/p/100.mp4", "u", StrmOwnerResolver.OtherProvider)]
    [InlineData("http://a.test/movie/U/p/100.mp4", "u", StrmOwnerResolver.OtherProvider)]
    [InlineData("http://b.test/movie/u/p/100.mp4", "u", StrmOwnerResolver.OtherProvider)]
    [InlineData("http://a.test/movie/100.mp4", "u", 100)]
    [InlineData("http://a.test/movie/v/p/100.mp4", null, 100)]
    [InlineData("http://a.test/movie/v/p/100.mp4", "", 100)]
    [InlineData("http://d.test/proxy/vod/movie/abc?stream_id=5", "u", null)]
    public void StrmOwnerResolver_TellsTwoAccountsOnOneHostApart(string url, string? username, int? expected)
        => new StrmOwnerResolver("http://a.test", true, null, username).OwnerOf(url).Should().Be(expected);

    [Fact]
    public void StrmOwnerResolver_IgnoresTheAccountWhenPathsAreNotShared()
        => new StrmOwnerResolver("http://a.test", false, null, "u").OwnerOf("http://a.test/movie/v/p/100.mp4").Should().Be(100);

    [Theory]
    [InlineData("Movie - 100 - p2.strm", 100, null, "Movie.strm")]
    [InlineData("Movie - 100 - p3.strm", 100, "p2", "Movie.strm")]
    [InlineData("Movie (2024) - [V2] - 100 - p12.strm", 100, "p2", "Movie (2024) - [V2].strm")]
    [InlineData("Movie - 100 - p2.strm", 100, "p2", null)]
    [InlineData("Movie - 100 - P2.strm", 100, "p2", null)]
    [InlineData("Movie - 200 - p2.strm", 100, null, null)]
    [InlineData("Movie - 1100 - p2.strm", 100, null, null)]
    [InlineData("Movie - 100.strm", 100, null, null)]
    [InlineData("Movie - 100 - px.strm", 100, null, null)]
    [InlineData("Movie - 100 - p.strm", 100, null, null)]
    [InlineData(" - 100 - p2.strm", 100, null, null)]
    [InlineData("Movie - 100 - p2.mp4", 100, null, null)]
    public void ObsoleteTaggedPrimaryName_NamesThePrimaryOnlyForAnotherTagOfTheSameStream(string fileName, int streamId, string? currentTag, string? expected)
        => StrmSyncService.ObsoleteTaggedPrimaryName(fileName, streamId, currentTag).Should().Be(expected);

    // Two accounts on one server: the URLs differ only after "/movie/", so the host alone cannot
    // say whose file the primary is. Account v lists the stream the primary file names, and the
    // file is account u's: it stays, and v's copy goes next to it under v's tag.
    [Fact]
    public async Task TwoAccountsOnOneHost_DoNotTakeEachOthersPrimaryForTheirOwn()
    {
        var folder = Path.Combine(_libraryPath, "Movies", "Shared Movie (2024)");
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "Shared Movie (2024).strm"), "http://shared.test/movie/u/p/100.mp4").ConfigureAwait(true);
        SetAccountCatalogue("http://shared.test", "u", new StreamInfo { StreamId = 999, Name = "Other Movie (2023)", ContainerExtension = "mp4" });
        SetAccountCatalogue("http://shared.test", "v", new StreamInfo { StreamId = 100, Name = "Shared Movie (2024)", ContainerExtension = "mp4" });
        _configure = p =>
        {
            p.BaseUrl = "http://shared.test";
            p.Username = p.Name == "test0" ? "u" : "v";
        };

        await RunSyncAsync(syncMovies: true, syncSeries: false, useShippedDefaults: false, providerCount: 2).ConfigureAwait(true);

        (await File.ReadAllTextAsync(Path.Combine(folder, "Shared Movie (2024).strm")).ConfigureAwait(true))
            .Should().Be("http://shared.test/movie/u/p/100.mp4", "the primary is the other account's file");
        (await File.ReadAllTextAsync(Path.Combine(folder, "Shared Movie (2024) - 100 - p2.strm")).ConfigureAwait(true))
            .Should().Be("http://shared.test/movie/v/p/100.mp4");
    }

    // A tag can pass from one provider to the next when a provider ahead of them is removed. The
    // file under the inherited tag is still the departed provider's, and the existing check one
    // line below the tagged path (the untagged one) must apply to it as well.
    [Fact]
    public async Task ATaggedAlternativeOfAnotherProvider_IsNotOverwritten()
    {
        var folder = Path.Combine(_libraryPath, "Movies", "Shared Movie (2024)");
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "Shared Movie (2024).strm"), "http://provider0.test/movie/u/p/100.mp4").ConfigureAwait(true);
        var tagged = Path.Combine(folder, "Shared Movie (2024) - 100 - p2.strm");
        await File.WriteAllTextAsync(tagged, "http://gone.test/movie/u/p/100.mp4").ConfigureAwait(true);
        StreamInfo Movie() => new() { StreamId = 100, Name = "Shared Movie (2024)", ContainerExtension = "mp4" };
        SetProviderCatalogue(0, Movie());
        SetProviderCatalogue(1, Movie());

        var result = await RunSyncAsync(syncMovies: true, syncSeries: false, useShippedDefaults: false, providerCount: 2).ConfigureAwait(true);

        (await File.ReadAllTextAsync(tagged).ConfigureAwait(true)).Should().Be("http://gone.test/movie/u/p/100.mp4");
        result.MovieNameCollisions.Should().Be(1, "the refused overwrite is counted");
        result.FailedItems.Should().ContainSingle(f => f.ItemType == "Movie" && f.ItemId == 100, "the snapshot must leave it out so the next sync retries it");
        Directory.GetFiles(folder, "*.strm").Should().HaveCount(2);
    }

    // The provider that used to be second is first now, so its tag is gone. Its file still says
    // "p2": it is reused, and no second file is written beside it.
    [Fact]
    public async Task AnAlternativeUnderAnObsoleteTag_IsReusedInsteadOfWrittenTwice()
    {
        var folder = Path.Combine(_libraryPath, "Movies", "Shared Movie (2024)");
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "Shared Movie (2024).strm"), "http://provider0.test/movie/u/p/200.mp4").ConfigureAwait(true);
        await File.WriteAllTextAsync(Path.Combine(folder, "Shared Movie (2024) - 100 - p2.strm"), "http://provider0.test/movie/u/p/100.mp4").ConfigureAwait(true);
        StreamInfo Movie(int id) => new() { StreamId = id, Name = "Shared Movie (2024)", ContainerExtension = "mp4" };
        SetProviderCatalogue(0, Movie(200), Movie(100));
        SetProviderCatalogue(1, new StreamInfo { StreamId = 999, Name = "Other Movie (2023)", ContainerExtension = "mp4" });

        await RunSyncAsync(syncMovies: true, syncSeries: false, useShippedDefaults: false, providerCount: 2).ConfigureAwait(true);

        Directory.GetFiles(folder, "*.strm").Select(Path.GetFileName).OrderBy(f => f, StringComparer.Ordinal)
            .Should().Equal("Shared Movie (2024) - 100 - p2.strm", "Shared Movie (2024).strm");
    }

    // Once the file under the current name exists, the obsolete one is a leftover. The movies are
    // unchanged on the second run, so this goes through the protection of unchanged movies and not
    // through the sync loop.
    [Fact]
    public async Task AnObsoleteTaggedFile_IsCleanedOnceTheCurrentOneExists()
    {
        // Stream 200 holds the primary from the start, so the order the streams are reached in
        // does not decide which one becomes the alternative.
        var folder = Path.Combine(_libraryPath, "Movies", "Shared Movie (2024)");
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "Shared Movie (2024).strm"), "http://provider0.test/movie/u/p/200.mp4").ConfigureAwait(true);
        StreamInfo Movie(int id) => new() { StreamId = id, Name = "Shared Movie (2024)", ContainerExtension = "mp4" };
        SetProviderCatalogue(0, Movie(200), Movie(100));
        SetProviderCatalogue(1, new StreamInfo { StreamId = 999, Name = "Other Movie (2023)", ContainerExtension = "mp4" });
        await RunSyncAsync(syncMovies: true, syncSeries: false, useShippedDefaults: true, providerCount: 2).ConfigureAwait(true);

        Directory.GetFiles(folder, "*.strm").Select(Path.GetFileName).OrderBy(f => f, StringComparer.Ordinal)
            .Should().Equal("Shared Movie (2024) - 100.strm", "Shared Movie (2024).strm");
        await File.WriteAllTextAsync(Path.Combine(folder, "Shared Movie (2024) - 100 - p2.strm"), "http://provider0.test/movie/u/p/100.mp4").ConfigureAwait(true);

        _configure = p => p.CleanupOrphans = p.Name == "test0";
        await RunSyncAsync(syncMovies: true, syncSeries: false, useShippedDefaults: true, providerCount: 2).ConfigureAwait(true);

        Directory.GetFiles(folder, "*.strm").Select(Path.GetFileName).OrderBy(f => f, StringComparer.Ordinal)
            .Should().Equal("Shared Movie (2024) - 100.strm", "Shared Movie (2024).strm");
    }

    // The same stream's obsolete file is kept while the current name is free, also for an
    // unchanged movie, instead of being protected without ever being registered.
    [Fact]
    public async Task AnObsoleteTaggedFile_IsKeptAsTheAlternativeWhileTheCurrentNameIsFree()
    {
        var folder = Path.Combine(_libraryPath, "Movies", "Shared Movie (2024)");
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "Shared Movie (2024).strm"), "http://provider0.test/movie/u/p/200.mp4").ConfigureAwait(true);
        await File.WriteAllTextAsync(Path.Combine(folder, "Shared Movie (2024) - 100 - p2.strm"), "http://provider0.test/movie/u/p/100.mp4").ConfigureAwait(true);
        StreamInfo Movie(int id) => new() { StreamId = id, Name = "Shared Movie (2024)", ContainerExtension = "mp4" };
        SetProviderCatalogue(0, Movie(200), Movie(100));
        SetProviderCatalogue(1, new StreamInfo { StreamId = 999, Name = "Other Movie (2023)", ContainerExtension = "mp4" });
        await RunSyncAsync(syncMovies: true, syncSeries: false, useShippedDefaults: true, providerCount: 2).ConfigureAwait(true);

        _configure = p => p.CleanupOrphans = p.Name == "test0";
        await RunSyncAsync(syncMovies: true, syncSeries: false, useShippedDefaults: true, providerCount: 2).ConfigureAwait(true);

        Directory.GetFiles(folder, "*.strm").Select(Path.GetFileName).OrderBy(f => f, StringComparer.Ordinal)
            .Should().Equal("Shared Movie (2024) - 100 - p2.strm", "Shared Movie (2024).strm");
    }

    // GitHub #90. Every version of a title (V1/V2/V3) resolves to one folder and therefore to one
    // "<folder>.nfo", while the STRM files keep their version label and stay distinct. So the STRM
    // claim never fires here and the NFO write was unguarded: whichever version finished last won,
    // including a version whose metadata fetch had failed and had nothing to write.

    private const string RaceNfo = "Race Movie (2024).nfo";

    private static StreamInfo RaceVersion(int streamId, string label)
        => new() { StreamId = streamId, Name = $"Race Movie (2024) - [{label}]", ContainerExtension = "mp4" };

    private string RaceNfoPath => Path.Combine(_libraryPath, "Movies", "Race Movie (2024)", RaceNfo);

    private void VodInfoReturns(int streamId, string plot)
        => _client.Setup(c => c.GetVodInfoAsync(It.IsAny<ConnectionInfo>(), streamId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VodInfoResponse { Info = new VodInfoDetails { Plot = plot } });

    private void VodInfoFails(int streamId)
        => _client.Setup(c => c.GetVodInfoAsync(It.IsAny<ConnectionInfo>(), streamId, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("provider refused the info call"));

    [Fact]
    public async Task AVersionAddedLaterWhoseFetchFails_DoesNotStripTheExistingNfo()
    {
        VodInfoReturns(100, "The good plot");
        VodInfoFails(200);

        await RunMovieSyncAsync([RaceVersion(100, "V1")], useShippedDefaults: false, proactiveMediaInfo: true)
            .ConfigureAwait(true);
        (await File.ReadAllTextAsync(RaceNfoPath).ConfigureAwait(true))
            .Should().Contain("The good plot", "the first run had working metadata");

        // The provider adds V2 later and its info call fails. V2 is the only stream created this
        // run, so it is the one that reaches the NFO write, with nothing to put in it.
        await RunMovieSyncAsync([RaceVersion(100, "V1"), RaceVersion(200, "V2")], useShippedDefaults: false, proactiveMediaInfo: true)
            .ConfigureAwait(true);

        (await File.ReadAllTextAsync(RaceNfoPath).ConfigureAwait(true))
            .Should().Contain("The good plot", "a failed fetch must not replace an NFO that already had metadata");
        _log.Should().Contain(l => l.StartsWith("[Warning] Keeping the existing NFO", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheFailingVersionRunningFirst_StillLeavesTheRichNfo()
    {
        // A plain first-writer-wins claim would lock in the empty NFO here, because the version
        // that cannot fetch anything is the one that takes the path.
        VodInfoFails(100);
        VodInfoReturns(200, "The good plot");

        await RunMovieSyncAsync([RaceVersion(100, "V1"), RaceVersion(200, "V2")], useShippedDefaults: false, proactiveMediaInfo: true)
            .ConfigureAwait(true);

        (await File.ReadAllTextAsync(RaceNfoPath).ConfigureAwait(true))
            .Should().Contain("The good plot", "the version with real metadata has to win regardless of order");
    }

    [Fact]
    public async Task AFailedFetchWithNothingElseKnown_WritesNoNfoAndSaysWhy()
    {
        VodInfoFails(100);

        var result = await RunMovieSyncAsync([RaceVersion(100, "V1")], useShippedDefaults: false, proactiveMediaInfo: true)
            .ConfigureAwait(true);

        // NfoWriter already refuses to write a file with no TMDB id, no media info and no metadata,
        // so the outcome here is no NFO rather than an empty one. What changed is that the reason is
        // now visible instead of being logged at Debug.
        File.Exists(RaceNfoPath).Should().BeFalse("there was nothing to put in it");
        result.Errors.Should().Be(0, "a provider that will not answer the info call is not a sync failure");
        _log.Should().Contain(l => l.StartsWith("[Warning] Failed to fetch VOD info for NFO", StringComparison.Ordinal));
    }
    // GitHub #88. Two differently titled streams the provider reports under one TMDB id have to
    // end up as two versions of one film, not two entries. Metadata lookup is off in this harness,
    // which is the case that matters: grouping keys on the provider's own id, so it has to work
    // without the name-based lookup being enabled.
    [Fact]
    public async Task MoviesSharingAProviderTmdbId_LandInOneFolder()
    {
        VodInfoWithTmdbId(100, "42");
        VodInfoWithTmdbId(200, "42");

        var result = await RunMovieSyncAsync(
            [
                new StreamInfo { StreamId = 100, Name = "Alpha Movie (2024)", ContainerExtension = "mp4" },
                new StreamInfo { StreamId = 200, Name = "Beta Movie (2024)", ContainerExtension = "mp4" },
            ],
            useShippedDefaults: false,
            groupByTmdbId: true).ConfigureAwait(true);

        var grouped = Path.Combine(_libraryPath, "Movies", "Alpha Movie (2024) [tmdbid-42]");
        var written = Directory.GetFiles(grouped, "*.strm").Select(Path.GetFileName).OrderBy(f => f).ToList();

        written.Should().Equal(
            "Alpha Movie (2024) [tmdbid-42] - 200.strm",
            "Alpha Movie (2024) [tmdbid-42].strm");
        Directory.Exists(Path.Combine(_libraryPath, "Movies", "Beta Movie (2024)")).Should().BeFalse();
        result.MovieNameCollisions.Should().Be(0, "sharing a folder is the feature, not a collision");
        result.Errors.Should().Be(0);
    }

    [Fact]
    public async Task WithGroupingOff_TheSameTwoMoviesStayApart()
    {
        VodInfoWithTmdbId(100, "42");
        VodInfoWithTmdbId(200, "42");

        await RunMovieSyncAsync(
            [
                new StreamInfo { StreamId = 100, Name = "Alpha Movie (2024)", ContainerExtension = "mp4" },
                new StreamInfo { StreamId = 200, Name = "Beta Movie (2024)", ContainerExtension = "mp4" },
            ],
            useShippedDefaults: false).ConfigureAwait(true);

        Directory.GetDirectories(Path.Combine(_libraryPath, "Movies")).Should().HaveCount(2);
    }

    // Codex review finding: providers send 0 for "no id". Treating it as an id would collapse
    // every such film into one folder, and then offer that folder for an irreversible merge.
    [Fact]
    public async Task MoviesReportingTmdbIdZero_AreNotGroupedTogether()
    {
        VodInfoWithTmdbId(100, "0");
        VodInfoWithTmdbId(200, "0");

        await RunMovieSyncAsync(
            [
                new StreamInfo { StreamId = 100, Name = "Alpha Movie (2024)", ContainerExtension = "mp4" },
                new StreamInfo { StreamId = 200, Name = "Beta Movie (2024)", ContainerExtension = "mp4" },
            ],
            useShippedDefaults: false,
            groupByTmdbId: true).ConfigureAwait(true);

        Directory.GetDirectories(Path.Combine(_libraryPath, "Movies"))
            .Should().HaveCount(2, "0 means the provider has no id, not that these are the same film");
        Directory.Exists(Path.Combine(_libraryPath, "Movies", "Alpha Movie (2024) [tmdbid-0]"))
            .Should().BeFalse("a folder named after a non-id helps nobody");
    }

    // Codex review finding: a grouped guest lives in the folder its owner named, so the orphan
    // protection that looks up the guest's own base name cannot find it. When the owner leaves the
    // provider's catalogue, cleanup would delete a file the provider still lists.
    [Fact]
    public async Task AGroupedGuestSurvivesCleanup_WhenItsOwnerLeavesTheCatalogue()
    {
        VodInfoWithTmdbId(100, "42");
        VodInfoWithTmdbId(200, "42");

        await RunMovieSyncAsync(
            [
                new StreamInfo { StreamId = 100, Name = "Alpha Movie (2024)", ContainerExtension = "mp4" },
                new StreamInfo { StreamId = 200, Name = "Beta Movie (2024)", ContainerExtension = "mp4" },
            ],
            useShippedDefaults: false,
            groupByTmdbId: true).ConfigureAwait(true);

        var guestFile = Path.Combine(
            _libraryPath, "Movies", "Alpha Movie (2024) [tmdbid-42]", "Alpha Movie (2024) [tmdbid-42] - 200.strm");
        File.Exists(guestFile).Should().BeTrue("the first run has to have produced the grouped file");

        // The provider drops Alpha. Beta is unchanged, so an incremental run skips it entirely and
        // only the orphan protection stands between its file and cleanup.
        await RunMovieSyncAsync(
            [new StreamInfo { StreamId = 200, Name = "Beta Movie (2024)", ContainerExtension = "mp4" }],
            useShippedDefaults: true,
            groupByTmdbId: true,
            cleanupOrphans: true).ConfigureAwait(true);

        // The owner is gone, so the guest takes the folder's name: its file is kept, as the
        // primary, and the departed owner's file is not left behind.
        var folder = Path.Combine(_libraryPath, "Movies", "Alpha Movie (2024) [tmdbid-42]");
        Directory.GetFiles(folder, "*.strm").Select(Path.GetFileName).Should().Equal("Alpha Movie (2024) [tmdbid-42].strm");
        (await File.ReadAllTextAsync(Path.Combine(folder, "Alpha Movie (2024) [tmdbid-42].strm")).ConfigureAwait(true))
            .Should().EndWith("/200.mp4", "the provider still lists this stream");
        File.Exists(guestFile).Should().BeFalse("it was renamed to the primary's name");
    }

    // Codex review finding: two streams can share a title and a year. Deciding who owns the folder
    // by comparing names made neither of them a guest, so both claimed the same file name and one
    // was refused, while its identity was still recorded and an incremental run never retried it.
    [Fact]
    public async Task TwoStreamsSharingATitleAndAnId_BothSurviveWhenGrouped()
    {
        VodInfoWithTmdbId(100, "42");
        VodInfoWithTmdbId(200, "42");

        var result = await RunMovieSyncAsync(
            [
                new StreamInfo { StreamId = 100, Name = "Same Movie (2024)", ContainerExtension = "mp4" },
                new StreamInfo { StreamId = 200, Name = "Same Movie (2024)", ContainerExtension = "mp4" },
            ],
            useShippedDefaults: false,
            groupByTmdbId: true).ConfigureAwait(true);

        var folder = Path.Combine(_libraryPath, "Movies", "Same Movie (2024) [tmdbid-42]");
        Directory.GetFiles(folder, "*.strm").Select(Path.GetFileName).OrderBy(f => f).Should().Equal(
            "Same Movie (2024) [tmdbid-42] - 200.strm",
            "Same Movie (2024) [tmdbid-42].strm");
        result.MovieNameCollisions.Should().Be(0, "the provider offering the film twice is what grouping is for");
        result.MoviesCreated.Should().Be(2);
    }

    // Codex review finding: on a later run both same-title streams find the shared folder, and
    // without restoring who owns it neither counted as a guest, so both built the plain file name
    // and one was refused as a collision.
    [Fact]
    public async Task TwoStreamsSharingATitle_KeepTheirOwnFilesOnEveryRun()
    {
        VodInfoWithTmdbId(100, "42");
        VodInfoWithTmdbId(200, "42");

        StreamInfo[] Streams() =>
        [
            new StreamInfo { StreamId = 100, Name = "Same Movie (2024)", ContainerExtension = "mp4" },
            new StreamInfo { StreamId = 200, Name = "Same Movie (2024)", ContainerExtension = "mp4" },
        ];

        await RunMovieSyncAsync(Streams(), useShippedDefaults: false, groupByTmdbId: true).ConfigureAwait(true);
        var second = await RunMovieSyncAsync(Streams(), useShippedDefaults: false, groupByTmdbId: true).ConfigureAwait(true);

        var folder = Path.Combine(_libraryPath, "Movies", "Same Movie (2024) [tmdbid-42]");
        Directory.GetFiles(folder, "*.strm").Select(Path.GetFileName).OrderBy(f => f).Should().Equal(
            "Same Movie (2024) [tmdbid-42] - 200.strm",
            "Same Movie (2024) [tmdbid-42].strm");
        second.MovieNameCollisions.Should().Be(0, "the second run must not refuse a file it wrote itself");
    }

    // Codex review finding: the provider failing to answer for a moment must not dissolve a group
    // that already exists, or the guest goes back to the plain name, collides with its owner and
    // has its record downgraded to unproven.
    [Fact]
    public async Task AnEstablishedGroupSurvivesTheProviderNotAnswering()
    {
        VodInfoWithTmdbId(100, "42");
        VodInfoWithTmdbId(200, "42");

        StreamInfo[] Streams() =>
        [
            new StreamInfo { StreamId = 100, Name = "Same Movie (2024)", ContainerExtension = "mp4" },
            new StreamInfo { StreamId = 200, Name = "Same Movie (2024)", ContainerExtension = "mp4" },
        ];

        await RunMovieSyncAsync(Streams(), useShippedDefaults: false, groupByTmdbId: true).ConfigureAwait(true);

        // The info call starts failing for both streams.
        _client.Setup(c => c.GetVodInfoAsync(It.IsAny<ConnectionInfo>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("provider unavailable"));

        var second = await RunMovieSyncAsync(Streams(), useShippedDefaults: false, groupByTmdbId: true).ConfigureAwait(true);

        var folder = Path.Combine(_libraryPath, "Movies", "Same Movie (2024) [tmdbid-42]");
        Directory.GetFiles(folder, "*.strm").Select(Path.GetFileName).OrderBy(f => f).Should().Equal(
            "Same Movie (2024) [tmdbid-42] - 200.strm",
            "Same Movie (2024) [tmdbid-42].strm");
        second.MovieNameCollisions.Should().Be(0, "the group the provider confirmed earlier still stands");
    }

    // GitHub #88, the reporter's own two streams. The provider does not answer for the second one,
    // the title search finds the id the first one's provider confirmed, and writing it anyway gave
    // it a folder of its own that no later sync would move.
    [Fact]
    public async Task AStreamTheProviderDidNotAnswerFor_WaitsAndJoinsItsGroupOnTheNextSync()
    {
        VodInfoWithTmdbId(83302, "10882");
        VodInfoNotAnswered(114677);
        TitleSearchFinds(10882);

        var first = await RunTwoCategorySleepingBeautySyncAsync(groupByTmdbId: true).ConfigureAwait(true);

        MovieFolders().Should().Equal("La bella addormentata nel bosco (1959) [tmdbid-10882]");
        first.MoviesDeferredForGrouping.Should().Be(1);
        first.FailedItems.Should().ContainSingle(f => f.ItemId == 114677);
        _log.Should().Contain(l => l.StartsWith("[Warning] 1 movies were not written", StringComparison.Ordinal));

        VodInfoWithTmdbId(114677, "10882");
        var second = await RunTwoCategorySleepingBeautySyncAsync(groupByTmdbId: true).ConfigureAwait(true);

        MovieFolders().Should().Equal("La bella addormentata nel bosco (1959) [tmdbid-10882]");
        Directory.GetFiles(Path.Combine(_libraryPath, "Movies", "La bella addormentata nel bosco (1959) [tmdbid-10882]"), "*.strm")
            .Should().HaveCount(2);
        second.MoviesDeferredForGrouping.Should().Be(0);
    }

    // An answer without an id is an answer: asking again next sync would get the same one, so the
    // film is written on its own as it always was.
    [Fact]
    public async Task AProviderAnswerWithoutAnId_IsWrittenUngroupedAsBefore()
    {
        VodInfoWithTmdbId(83302, "10882");
        _client.Setup(c => c.GetVodInfoAsync(It.IsAny<ConnectionInfo>(), 114677, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VodInfoResponse { Info = new VodInfoDetails() });
        TitleSearchFinds(10882);

        var result = await RunTwoCategorySleepingBeautySyncAsync(groupByTmdbId: true).ConfigureAwait(true);

        MovieFolders().Should().HaveCount(2);
        result.MoviesDeferredForGrouping.Should().Be(0);
    }

    [Fact]
    public async Task WithGroupingOff_AStreamTheProviderDidNotAnswerFor_IsStillWritten()
    {
        VodInfoWithTmdbId(83302, "10882");
        VodInfoNotAnswered(114677);
        TitleSearchFinds(10882);

        var result = await RunTwoCategorySleepingBeautySyncAsync(groupByTmdbId: false).ConfigureAwait(true);

        MovieFolders().Should().HaveCount(2);
        result.MoviesDeferredForGrouping.Should().Be(0);
    }

    // A guest's folder carries its owner's name, so a full sync treats it as new. Deferring it
    // there would leave its file unprotected and cleanup would take it.
    [Fact]
    public async Task AnEstablishedGuestTheProviderStopsAnsweringFor_KeepsItsFileThroughCleanup()
    {
        VodInfoWithTmdbId(83302, "10882");
        VodInfoWithTmdbId(114677, "10882");
        TitleSearchFinds(10882);
        await RunTwoCategorySleepingBeautySyncAsync(groupByTmdbId: true, cleanupOrphans: true, incremental: false).ConfigureAwait(true);

        VodInfoNotAnswered(114677);
        var second = await RunTwoCategorySleepingBeautySyncAsync(groupByTmdbId: true, cleanupOrphans: true, incremental: false).ConfigureAwait(true);

        MovieFolders().Should().Equal("La bella addormentata nel bosco (1959) [tmdbid-10882]");
        Directory.GetFiles(Path.Combine(_libraryPath, "Movies", "La bella addormentata nel bosco (1959) [tmdbid-10882]"), "*.strm")
            .Should().HaveCount(2);
        second.MoviesDeferredForGrouping.Should().Be(0);
    }

    [Fact]
    public async Task RetryFailed_LeavesADeferredMovieForTheNextSync()
    {
        VodInfoWithTmdbId(83302, "10882");
        VodInfoNotAnswered(114677);
        TitleSearchFinds(10882);
        await RunTwoCategorySleepingBeautySyncAsync(groupByTmdbId: true).ConfigureAwait(true);

        var retry = await _lastService!.RetryFailedAsync(CancellationToken.None).ConfigureAwait(true);

        retry.MoviesCreated.Should().Be(0);
        MovieFolders().Should().Equal("La bella addormentata nel bosco (1959) [tmdbid-10882]");
    }

    [Fact]
    public async Task TitleSearch_IsGivenTheProvidersReleaseYearAndOriginalTitle()
    {
        _client.Setup(c => c.GetVodInfoAsync(It.IsAny<ConnectionInfo>(), 501, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VodInfoResponse { Info = new VodInfoDetails { ReleaseDate = "2001-10-26", OriginalName = "Thirteen Ghosts" } });
        TitleSearchFinds(9378);

        await RunMovieSyncAsync(new StreamInfo { StreamId = 501, Name = "13 Geister (2025)", ContainerExtension = "mp4" }).ConfigureAwait(true);

        _lookup.Verify(l => l.LookupMovieTmdbIdAsync("13 Geister", 2025, 2001, "Thirteen Ghosts", It.IsAny<CancellationToken>(), It.IsAny<bool?>()), Times.Once());
    }

    // A movie that failed to match before is on disk without an id. A match found now must not
    // move it to a new folder: Jellyfin would treat it as a new item and drop its watched state.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMovieAlreadyOnDiskWithoutAnId_KeepsItsFolderWhenTheLookupNowMatches(bool useShippedDefaults)
    {
        var existing = Path.Combine(_libraryPath, "Movies", "13 Geister (2025)");
        Directory.CreateDirectory(existing);
        File.WriteAllText(Path.Combine(existing, "13 Geister (2025).strm"), "http://old");
        _client.Setup(c => c.GetVodInfoAsync(It.IsAny<ConnectionInfo>(), 501, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VodInfoResponse { Info = new VodInfoDetails { ReleaseDate = "2001-10-26", OriginalName = "Thirteen Ghosts" } });
        TitleSearchFinds(9378);

        await RunMovieSyncAsync(
            new[] { new StreamInfo { StreamId = 501, Name = "13 Geister (2025)", ContainerExtension = "mp4" } },
            useShippedDefaults).ConfigureAwait(true);

        MovieFolders().Select(Path.GetFileName).Should().Equal("13 Geister (2025)");
    }

    [Fact]
    public async Task ANewMovie_GetsTheIdTheLookupFound()
    {
        _client.Setup(c => c.GetVodInfoAsync(It.IsAny<ConnectionInfo>(), 501, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VodInfoResponse { Info = new VodInfoDetails { ReleaseDate = "2001-10-26" } });
        TitleSearchFinds(9378);

        await RunMovieSyncAsync(new StreamInfo { StreamId = 501, Name = "13 Geister (2025)", ContainerExtension = "mp4" }).ConfigureAwait(true);

        MovieFolders().Select(Path.GetFileName).Should().ContainSingle().Which.Should().Contain("tmdbid-9378");
    }

    // === Folder layout change (the idea from andreadegiovine's feat-db branch) ===

    private const string KidsAndOther = "Kids=1\nOther=2";

    private void MovieCatalogue(IEnumerable<int> kids, IEnumerable<int> other)
    {
        static List<StreamInfo> Films(IEnumerable<int> ids, int category) => ids
            .Select(i => new StreamInfo { StreamId = 700 + i, Name = $"Film {i} (2001)", ContainerExtension = "mp4", CategoryId = category })
            .ToList();
        _client.Setup(c => c.GetVodCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Category> { new() { CategoryId = 1, CategoryName = "Kids" }, new() { CategoryId = 2, CategoryName = "Other" } });
        _client.Setup(c => c.GetVodStreamsByCategoryAsync(It.IsAny<ConnectionInfo>(), 1, It.IsAny<CancellationToken>())).ReturnsAsync(Films(kids, 1));
        _client.Setup(c => c.GetVodStreamsByCategoryAsync(It.IsAny<ConnectionInfo>(), 2, It.IsAny<CancellationToken>())).ReturnsAsync(Films(other, 2));
    }

    private Task<SyncResult> RunLayoutSyncAsync(string mode, string mappings, bool syncMovies = true, bool syncSeries = false, string? seriesMode = null, string? seriesMappings = null)
    {
        _configure = p =>
        {
            p.MovieFolderMode = mode;
            p.MovieFolderMappings = mappings;
            p.SeriesFolderMode = seriesMode ?? mode;
            p.SeriesFolderMappings = seriesMappings ?? mappings;
        };
        return RunSyncAsync(syncMovies, syncSeries, useShippedDefaults: true, providerCount: 1, proactiveMediaInfo: false, groupByTmdbId: false, cleanupOrphans: true);
    }

    private string[] StrmFiles(string root)
        => Directory.GetFiles(Path.Combine(_libraryPath, root), "*.strm", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(Path.Combine(_libraryPath, root), f))
            .ToArray();

    [Fact]
    public async Task SwitchingMultipleToSingle_RemovesTheOldCopiesInsteadOfDuplicatingTheLibrary()
    {
        MovieCatalogue(Enumerable.Range(1, 20), Enumerable.Range(21, 10));
        await RunLayoutSyncAsync("Multiple", KidsAndOther).ConfigureAwait(true);
        StrmFiles("Movies").Should().HaveCount(30).And.OnlyContain(f => f.StartsWith("Kids", StringComparison.Ordinal) || f.StartsWith("Other", StringComparison.Ordinal));

        var result = await RunLayoutSyncAsync("Single", string.Empty).ConfigureAwait(true);

        StrmFiles("Movies").Should().HaveCount(30).And.NotContain(f => f.StartsWith("Kids", StringComparison.Ordinal) || f.StartsWith("Other", StringComparison.Ordinal));
        result.OrphanCleanupBlockedByThreshold.Should().BeFalse();
        Directory.Exists(Path.Combine(_libraryPath, "Movies", "Kids")).Should().BeFalse();
    }

    [Fact]
    public async Task ALayoutChangeDoesNotLetRealLossesPastTheThreshold()
    {
        MovieCatalogue(Enumerable.Range(1, 20), Enumerable.Range(21, 10));
        await RunLayoutSyncAsync("Multiple", KidsAndOther).ConfigureAwait(true);

        // Same switch, but the provider also dropped ten films: 10 of 30 is over the 20% limit.
        MovieCatalogue(Enumerable.Range(1, 20), Enumerable.Empty<int>());
        var result = await RunLayoutSyncAsync("Single", string.Empty).ConfigureAwait(true);

        var files = StrmFiles("Movies");
        files.Where(f => f.StartsWith("Kids", StringComparison.Ordinal)).Should().BeEmpty("the twenty moved films are copies");
        files.Where(f => f.StartsWith("Other", StringComparison.Ordinal)).Should().HaveCount(10, "the ten lost films stay behind the threshold");
        result.OrphanCleanupBlockedByThreshold.Should().BeTrue();
        result.MovieOrphansSkipped.Should().Be(10);
    }

    [Fact]
    public async Task AProviderRenamingEveryTitle_IsStillHeldBackByTheThreshold()
    {
        // Review of #128: moves were matched on the stream URL alone, so a provider renaming its
        // titles made every original a "copy" and the whole library was deleted past the limit.
        MovieCatalogue(Enumerable.Range(1, 30), Enumerable.Empty<int>());
        await RunLayoutSyncAsync("Single", string.Empty).ConfigureAwait(true);

        _client.Setup(c => c.GetVodStreamsByCategoryAsync(It.IsAny<ConnectionInfo>(), 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Range(1, 30)
                .Select(i => new StreamInfo { StreamId = 700 + i, Name = $"NEW Film {i} (2001)", ContainerExtension = "mp4", CategoryId = 1 })
                .ToList());
        var result = await RunLayoutSyncAsync("Single", string.Empty).ConfigureAwait(true);

        StrmFiles("Movies").Where(f => f.StartsWith("Film ", StringComparison.Ordinal)).Should().HaveCount(30, "the originals keep their watched status");
        result.OrphanCleanupBlockedByThreshold.Should().BeTrue();
        result.OrphansRelocated.Should().Be(0);
    }

    [Fact]
    public async Task AnEmptySeriesSelection_DoesNotStopMovieCopiesBeingRemoved()
    {
        // Review of #128: the empty-selection guard covered both types at once.
        MovieCatalogue(Enumerable.Range(1, 20), Enumerable.Range(21, 10));
        SeriesCatalogue(12);
        await RunLayoutSyncAsync("Multiple", KidsAndOther, syncSeries: true, seriesMode: "Multiple", seriesMappings: "Kids=1").ConfigureAwait(true);

        // Movies switch to Single; the series mapping is cleared, so series select nothing.
        var result = await RunLayoutSyncAsync("Single", string.Empty, syncSeries: true, seriesMode: "Multiple", seriesMappings: string.Empty).ConfigureAwait(true);

        StrmFiles("Movies").Should().HaveCount(30).And.NotContain(f => f.StartsWith("Kids", StringComparison.Ordinal) || f.StartsWith("Other", StringComparison.Ordinal));
        StrmFiles("Series").Should().HaveCount(12, "an empty selection still protects the series");
        result.OrphansRelocated.Should().Be(30);
    }

    private void SeriesCatalogue(int episodeCount)
    {
        var episodes = Enumerable.Range(1, episodeCount).Select(i => new Episode { EpisodeId = 900 + i, EpisodeNum = i, Title = $"Ep {i}", ContainerExtension = "mkv" }).ToList();
        _client.Setup(c => c.GetSeriesCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Category> { new() { CategoryId = 1, CategoryName = "Kids" } });
        _client.Setup(c => c.GetSeriesByCategoryAsync(It.IsAny<ConnectionInfo>(), 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Series> { new() { SeriesId = 7, Name = "Moving Show (2024)", CategoryId = 1 } });
        _client.Setup(c => c.GetSeriesStreamsBySeriesAsync(It.IsAny<ConnectionInfo>(), 7, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SeriesStreamInfo
            {
                Seasons = new List<Season> { new() { SeasonNumber = 1 } },
                Episodes = new Dictionary<int, ICollection<Episode>> { [1] = episodes },
            });
    }

    [Fact]
    public async Task SwitchingSeriesLayout_RemovesTheOldEpisodeCopies()
    {
        var episodes = Enumerable.Range(1, 12).Select(i => new Episode { EpisodeId = 900 + i, EpisodeNum = i, Title = $"Ep {i}", ContainerExtension = "mkv" }).ToList();
        _client.Setup(c => c.GetSeriesCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Category> { new() { CategoryId = 1, CategoryName = "Kids" } });
        _client.Setup(c => c.GetSeriesByCategoryAsync(It.IsAny<ConnectionInfo>(), 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Series> { new() { SeriesId = 7, Name = "Moving Show (2024)", CategoryId = 1 } });
        _client.Setup(c => c.GetSeriesStreamsBySeriesAsync(It.IsAny<ConnectionInfo>(), 7, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SeriesStreamInfo
            {
                Seasons = new List<Season> { new() { SeasonNumber = 1 } },
                Episodes = new Dictionary<int, ICollection<Episode>> { [1] = episodes },
            });

        await RunLayoutSyncAsync("Multiple", "Kids=1", syncMovies: false, syncSeries: true).ConfigureAwait(true);
        StrmFiles("Series").Should().HaveCount(12).And.OnlyContain(f => f.StartsWith("Kids", StringComparison.Ordinal));

        var result = await RunLayoutSyncAsync("Single", string.Empty, syncMovies: false, syncSeries: true).ConfigureAwait(true);

        StrmFiles("Series").Should().HaveCount(12).And.NotContain(f => f.StartsWith("Kids", StringComparison.Ordinal));
        result.OrphanCleanupBlockedByThreshold.Should().BeFalse();
    }

    private void SetProviderCatalogue(int providerIndex, params StreamInfo[] streams)
    {
        string baseUrl = $"http://provider{providerIndex}.test";
        _client.Setup(c => c.GetVodCategoryAsync(It.Is<ConnectionInfo>(i => i.BaseUrl == baseUrl), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Category> { new() { CategoryId = 1, CategoryName = "Movies" } });
        _client.Setup(c => c.GetVodStreamsByCategoryAsync(It.Is<ConnectionInfo>(i => i.BaseUrl == baseUrl), 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<StreamInfo>(streams));
    }

    private void SetAccountCatalogue(string baseUrl, string userName, params StreamInfo[] streams)
    {
        _client.Setup(c => c.GetVodCategoryAsync(It.Is<ConnectionInfo>(i => i.BaseUrl == baseUrl && i.UserName == userName), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Category> { new() { CategoryId = 1, CategoryName = "Movies" } });
        _client.Setup(c => c.GetVodStreamsByCategoryAsync(It.Is<ConnectionInfo>(i => i.BaseUrl == baseUrl && i.UserName == userName), 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<StreamInfo>(streams));
    }

    private string[] MovieFolders()
        => Directory.GetDirectories(Path.Combine(_libraryPath, "Movies")).Select(d => Path.GetFileName(d)!).OrderBy(n => n, StringComparer.Ordinal).ToArray();

    private void VodInfoNotAnswered(int streamId)
        => _client.Setup(c => c.GetVodInfoAsync(It.IsAny<ConnectionInfo>(), streamId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((VodInfoResponse?)null);

    private void TitleSearchFinds(int tmdbId)
    {
        _metadataLookup = true;
        _lookup.Setup(l => l.LookupMovieTmdbIdAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>(), It.IsAny<bool?>()))
            .ReturnsAsync(tmdbId);
    }

    private Task<SyncResult> RunTwoCategorySleepingBeautySyncAsync(bool groupByTmdbId, bool cleanupOrphans = false, bool incremental = true)
    {
        _client.Setup(c => c.GetVodCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Category> { new() { CategoryId = 105, CategoryName = "Animazione" }, new() { CategoryId = 296, CategoryName = "Disney" } });
        _client.Setup(c => c.GetVodStreamsByCategoryAsync(It.IsAny<ConnectionInfo>(), 105, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<StreamInfo> { new() { StreamId = 83302, Name = "La bella addormentata nel bosco (1959)", ContainerExtension = "mkv", CategoryId = 105 } });
        _client.Setup(c => c.GetVodStreamsByCategoryAsync(It.IsAny<ConnectionInfo>(), 296, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<StreamInfo> { new() { StreamId = 114677, Name = "La Bella Addormentata Nel Bosco - ", ContainerExtension = "mkv", CategoryId = 296 } });

        return RunSyncAsync(syncMovies: true, syncSeries: false, useShippedDefaults: incremental, providerCount: 1, proactiveMediaInfo: false, groupByTmdbId, cleanupOrphans);
    }

    private void VodInfoWithTmdbId(int streamId, string tmdbId)
        => _client.Setup(c => c.GetVodInfoAsync(It.IsAny<ConnectionInfo>(), streamId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VodInfoResponse { Info = new VodInfoDetails { TmdbId = tmdbId } });

    private Task<SyncResult> RunMovieSyncAsync(params StreamInfo[] streams)
        => RunMovieSyncAsync(streams, useShippedDefaults: false);

    private async Task<SyncResult> RunMovieSyncAsync(StreamInfo[] streams, bool useShippedDefaults, bool proactiveMediaInfo = false, bool groupByTmdbId = false, bool cleanupOrphans = false)
    {
        _client.Setup(c => c.GetVodCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Category> { new() { CategoryId = 1, CategoryName = "Movies" } });
        _client.Setup(c => c.GetVodStreamsByCategoryAsync(It.IsAny<ConnectionInfo>(), 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<StreamInfo>(streams));

        return await RunSyncAsync(syncMovies: true, syncSeries: false, useShippedDefaults, providerCount: 1, proactiveMediaInfo, groupByTmdbId, cleanupOrphans).ConfigureAwait(true);
    }

    // Two providers on one path both sync series. Orphan cleanup only knew another provider's
    // movie files, so each provider counted the other's episodes as its own orphans (GitHub #209).
    // With a large other share the threshold blocked every episode cleanup; with a small one the
    // other provider's episodes were deleted.
    [Fact]
    public async Task TwoProvidersSharingAPath_EpisodeCleanupRemovesOnlyItsOwnDroppedEpisode()
    {
        SetProviderSeries(0, 7, "Show A (2020)", 12);
        SetProviderSeries(1, 8, "Show B (2021)", 12);
        _configure = p => p.CleanupOrphans = true;
        await RunSyncAsync(syncMovies: false, syncSeries: true, useShippedDefaults: false, providerCount: 2).ConfigureAwait(true);
        EpisodeFiles("Show A (2020)").Should().HaveCount(12);
        EpisodeFiles("Show B (2021)").Should().HaveCount(12);

        SetProviderSeries(0, 7, "Show A (2020)", 11);
        var result = await RunSyncAsync(syncMovies: false, syncSeries: true, useShippedDefaults: false, providerCount: 2).ConfigureAwait(true);

        EpisodeFiles("Show A (2020)").Should().HaveCount(11, "the episode provider 0 dropped is its orphan");
        EpisodeFiles("Show B (2021)").Should().HaveCount(12);
        result.EpisodesDeleted.Should().Be(1);
        result.EpisodeOrphansSkipped.Should().Be(0, "the other provider's episodes are not orphans, so nothing is held back");
    }

    [Fact]
    public async Task TwoProvidersSharingAPath_ASmallShareOfTheOtherProvidersEpisodesIsNotDeleted()
    {
        SetProviderSeries(0, 7, "Show A (2020)", 30);
        SetProviderSeries(1, 8, "Show B (2021)", 2);
        _configure = p => p.CleanupOrphans = true;

        await RunSyncAsync(syncMovies: false, syncSeries: true, useShippedDefaults: false, providerCount: 2).ConfigureAwait(true);
        var result = await RunSyncAsync(syncMovies: false, syncSeries: true, useShippedDefaults: false, providerCount: 2).ConfigureAwait(true);

        // Provider 1 writes its files back later in the same run, so the files alone would not
        // show that provider 0 deleted them: 2 of 32 is under the threshold.
        result.EpisodesDeleted.Should().Be(0);
        result.EpisodesCreated.Should().Be(0);
        EpisodeFiles("Show B (2021)").Should().HaveCount(2);
        EpisodeFiles("Show A (2020)").Should().HaveCount(30);
    }

    [Fact]
    public async Task OneProviderAlone_StillRemovesEpisodesOfAServerItNoLongerUses()
    {
        SetProviderSeries(0, 7, "Show A (2020)", 12);
        _configure = p => p.CleanupOrphans = true;
        await RunSyncAsync(syncMovies: false, syncSeries: true, useShippedDefaults: false, providerCount: 1).ConfigureAwait(true);
        var stray = Path.Combine(_libraryPath, "Series", "Show A (2020)", "Season 1", "Show A (2020) - S01E99.strm");
        File.WriteAllText(stray, "http://old-server.test/series/u/p/9999.mkv");

        await RunSyncAsync(syncMovies: false, syncSeries: true, useShippedDefaults: false, providerCount: 1).ConfigureAwait(true);

        File.Exists(stray).Should().BeFalse("no configured provider writes that URL");
    }

    [Fact]
    public async Task ASiblingWithoutAnAccount_DoesNotKeepStaleEpisodesOnItsHost()
    {
        SetProviderSeries(0, 7, "Show A (2020)", 12);
        _configure = p =>
        {
            p.CleanupOrphans = true;
            if (p.Name == "test1")
            {
                p.Username = string.Empty;
            }
        };
        await RunSyncAsync(syncMovies: false, syncSeries: true, useShippedDefaults: false, providerCount: 2).ConfigureAwait(true);
        var stray = Path.Combine(_libraryPath, "Series", "Show A (2020)", "Season 1", "Show A (2020) - S01E99.strm");
        File.WriteAllText(stray, "http://provider1.test/series/old-user/p/9999.mkv");

        await RunSyncAsync(syncMovies: false, syncSeries: true, useShippedDefaults: false, providerCount: 2).ConfigureAwait(true);

        File.Exists(stray).Should().BeFalse("a provider with no account syncs nothing, so it owns no files");
    }

    private void SetProviderSeries(int providerIndex, int seriesId, string name, int episodeCount)
    {
        string baseUrl = $"http://provider{providerIndex}.test";
        _client.Setup(c => c.GetSeriesCategoryAsync(It.Is<ConnectionInfo>(i => i.BaseUrl == baseUrl), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Category> { new() { CategoryId = 1, CategoryName = "Shows" } });
        _client.Setup(c => c.GetSeriesByCategoryAsync(It.Is<ConnectionInfo>(i => i.BaseUrl == baseUrl), 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Series> { new() { SeriesId = seriesId, Name = name } });
        _client.Setup(c => c.GetSeriesStreamsBySeriesAsync(It.Is<ConnectionInfo>(i => i.BaseUrl == baseUrl), seriesId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new SeriesStreamInfo
            {
                Seasons = new List<Season> { new() { SeasonNumber = 1 } },
                Episodes = new Dictionary<int, ICollection<Episode>>
                {
                    [1] = Enumerable.Range(1, episodeCount)
                        .Select(n => new Episode { EpisodeId = (seriesId * 1000) + n, EpisodeNum = n, Season = 1, Title = $"Episode {n}", ContainerExtension = "mkv" })
                        .ToList<Episode>(),
                },
            });
    }

    private string[] EpisodeFiles(string seriesFolder)
    {
        var dir = Path.Combine(_libraryPath, "Series", seriesFolder);
        return Directory.Exists(dir) ? Directory.GetFiles(dir, "*.strm", SearchOption.AllDirectories) : [];
    }

    private Task<SyncResult> RunSyncAsync(bool syncMovies, bool syncSeries, bool useShippedDefaults)
        => RunSyncAsync(syncMovies, syncSeries, useShippedDefaults, providerCount: 1);

    private Task<SyncResult> RunSyncAsync(bool syncMovies, bool syncSeries, bool useShippedDefaults, int providerCount)
        => RunSyncAsync(syncMovies, syncSeries, useShippedDefaults, providerCount, proactiveMediaInfo: false, groupByTmdbId: false, cleanupOrphans: false);

    private async Task<SyncResult> RunSyncAsync(bool syncMovies, bool syncSeries, bool useShippedDefaults, int providerCount, bool proactiveMediaInfo, bool groupByTmdbId, bool cleanupOrphans)
    {
        var appPaths = new Mock<IServerApplicationPaths>();
        appPaths.Setup(p => p.PluginConfigurationsPath).Returns(_libraryPath);
        appPaths.Setup(p => p.DataPath).Returns(_libraryPath);
        appPaths.Setup(p => p.ProgramDataPath).Returns(_libraryPath);
        appPaths.Setup(p => p.CachePath).Returns(_libraryPath);
        appPaths.Setup(p => p.TempDirectory).Returns(_libraryPath);
        appPaths.Setup(p => p.PluginsPath).Returns(_libraryPath);

        // Constructing the plugin publishes Plugin.Instance, which SyncAsync reads.
        var plugin = new Plugin(appPaths.Object, new RealXmlSerializer());
        plugin.Configuration.Providers = Enumerable.Range(0, providerCount).Select(i => new ProviderConfig
        {
            Name = $"test{i}",
            BaseUrl = $"http://provider{i}.test",
            Username = "u",
            Password = "p",
            LibraryPath = _libraryPath,
            SyncMovies = syncMovies,
            SyncSeries = syncSeries,
            CleanupOrphans = cleanupOrphans,
            EnableIncrementalSync = useShippedDefaults,
            SmartSkipExisting = useShippedDefaults,
            DownloadArtworkForUnmatched = false,
            EnableProactiveMediaInfo = proactiveMediaInfo,
            GroupMoviesByTmdbId = groupByTmdbId,
            SyncParallelism = 1,
        }).ToList();
        foreach (var p in plugin.Configuration.Providers)
        {
            _configure?.Invoke(p);
        }

        plugin.Configuration.EnableLiveTv = false;
        plugin.Configuration.EnableMetadataLookup = _metadataLookup;

        var service = new StrmSyncService(
            _client.Object,
            new Mock<IDispatcharrClient>().Object,
            new Mock<ILibraryManager>().Object,
            _lookup.Object,
            new SnapshotService(appPaths.Object, NullLogger<SnapshotService>.Instance),
            new LiveTvService(_client.Object, new Mock<IDispatcharrClient>().Object, appPaths.Object, MockAppHost(), NullLogger<LiveTvService>.Instance),
            appPaths.Object,
            new ListLogger(_log));

        _lastService = service;
        return await service.SyncAsync(CancellationToken.None).ConfigureAwait(true);
    }

    private static IServerApplicationHost MockAppHost()
    {
        var host = new Mock<IServerApplicationHost>();
        host.Setup(h => h.GetApiUrlForLocalAccess(It.IsAny<System.Net.IPAddress>(), It.IsAny<bool>()))
            .Returns("http://127.0.0.1:8096");
        return host.Object;
    }
}
