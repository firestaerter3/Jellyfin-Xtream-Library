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
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Jellyfin.Xtream.Library.Api;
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
/// What the plugin may delete from a library folder, and what it has to put back. The folder can
/// also hold the user's own media, so only files the sync writes may ever go.
/// </summary>
[Collection("PluginSingletonTests")]
public class LibraryDeleteSafetyTests : IDisposable
{
    private readonly string _root;
    private readonly Mock<IXtreamClient> _client = new();

    public LibraryDeleteSafetyTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "xtream-deletesafety-" + Guid.NewGuid().ToString("N"));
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

    [Fact]
    public void DeletingMovies_KeepsTheUsersOwnFiles()
    {
        var movies = Path.Combine(_root, "Movies");
        var synced = Write(movies, "Synced (2020)", "Synced (2020).strm");
        Write(movies, "Synced (2020)", "Synced (2020).nfo");
        Write(movies, "Synced (2020)", "poster.jpg");
        var ownVideo = Write(movies, "Own (2001)", "Own (2001).mkv");
        var ownNfo = Write(movies, "Own (2001)", "Own (2001).nfo");
        var ownPoster = Write(movies, "Own (2001)", "poster.jpg");
        Write(movies, "Mixed (2010)", "Mixed (2010).strm");
        var ownSubtitle = Write(movies, "Mixed (2010)", "Mixed (2010).fr.srt");

        var (deleted, kept) = StrmSyncService.DeleteSyncedFiles(movies, episodes: false);

        deleted.Should().Be(2);
        kept.Should().Be(1, "only the folder with the subtitle still holds something");
        Directory.Exists(Path.GetDirectoryName(synced)).Should().BeFalse("nothing but synced files was in it");
        new[] { ownVideo, ownNfo, ownPoster, ownSubtitle }.Should().OnlyContain(f => File.Exists(f));
        Directory.Exists(movies).Should().BeTrue();
    }

    [Fact]
    public void DeletingSeries_RemovesSidecarsAndCountsAShowKeptForAnotherFile()
    {
        var series = Path.Combine(_root, "Series");
        Write(series, "Show (2020)/Season 01", "Show (2020) - S01E01.strm");
        Write(series, "Show (2020)/Season 01", "Show (2020) - S01E01.nfo");
        Write(series, "Show (2020)/Season 01", "Show (2020) - S01E01-thumb.jpg");
        Write(series, "Show (2020)", "tvshow.nfo");
        var own = Write(series, "Show (2020)", "notes.txt");

        var (deleted, kept) = StrmSyncService.DeleteSyncedFiles(series, episodes: true);

        deleted.Should().Be(1);
        kept.Should().Be(1);
        Directory.GetFileSystemEntries(Path.Combine(series, "Show (2020)")).Should().Equal(own);
    }

    [Fact]
    public void Deleting_DoesNotFollowAFolderLink()
    {
        var outside = Write(_root, "Elsewhere", "Other.strm");
        var movies = Path.Combine(_root, "Movies");
        Directory.CreateDirectory(movies);
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(movies, "link"), Path.GetDirectoryName(outside)!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Windows without the right to create links has nothing to test.
            return;
        }

        StrmSyncService.DeleteSyncedFiles(movies, episodes: false).Deleted.Should().Be(0);
        File.Exists(outside).Should().BeTrue();
    }

    [Fact]
    public async Task Clean_WhileTheSyncWillNotStop_DeletesNothing()
    {
        var (service, controller) = CreateService();
        var file = Write(Path.Combine(_root, "Movies"), "A (2020)", "A (2020).strm");
        service.CurrentProgress.IsRunning = true;
        controller.SyncStopTimeout = TimeSpan.FromMilliseconds(50);

        var result = await controller.CleanMovies().ConfigureAwait(true);

        result.Should().BeOfType<Microsoft.AspNetCore.Mvc.ConflictObjectResult>();
        File.Exists(file).Should().BeTrue();
    }

    [Fact]
    public async Task IncrementalSync_WritesAnUnchangedMovieAgainWhenItsFolderIsGone()
    {
        var (service, _) = CreateService();
        await service.SyncAsync(CancellationToken.None).ConfigureAwait(true);
        var folders = Directory.GetDirectories(Path.Combine(_root, "Movies"));
        folders.Should().HaveCount(2);
        Directory.Delete(folders[0], recursive: true);

        var second = await service.SyncAsync(CancellationToken.None).ConfigureAwait(true);

        second.WasIncrementalSync.Should().BeTrue("a full sync would restore it anyway");
        second.MoviesCreated.Should().Be(1, "only the missing one is written");
        Directory.GetFiles(folders[0], "*.strm").Should().ContainSingle();

        var third = await service.SyncAsync(CancellationToken.None).ConfigureAwait(true);
        third.MoviesCreated.Should().Be(0);
        third.MoviesSkipped.Should().Be(2);
    }

    [Fact]
    public async Task CleaningASharedFolder_BringsBackTheOtherProvidersMoviesToo()
    {
        var (service, controller) = CreateService(providers: 2);
        await service.SyncAsync(CancellationToken.None).ConfigureAwait(true);
        int before = Directory.GetFiles(_root, "*.strm", SearchOption.AllDirectories).Length;

        await controller.CleanMovies(providerIndex: 0).ConfigureAwait(true);
        Directory.GetFiles(_root, "*.strm", SearchOption.AllDirectories).Should().BeEmpty();
        service.ClearSuppression();
        await service.SyncAsync(CancellationToken.None).ConfigureAwait(true);

        Directory.GetFiles(_root, "*.strm", SearchOption.AllDirectories).Should().HaveCount(before);
    }

    [Fact]
    public void AFolderThatCannotBeListed_KeepsItsFilesOutOfCleanup()
    {
        var unread = new UnreadCategories();
        var synced = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>();
        var show = Path.Combine(_root, "Series", "Show (2020)");

        StrmSyncService.KeepFilesUnder(show, _ => throw new IOException("I/O error"), synced, unread);

        unread.IsUnderUnreadableFolder(Path.Combine(show, "Season 01", "a.strm")).Should().BeTrue();
        unread.IsUnderUnreadableFolder(Path.Combine(_root, "Series", "Show (2020) 2", "a.strm")).Should().BeFalse();
    }

    private static string Write(string root, string folder, string name)
    {
        var directory = Path.Combine(root, folder);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        File.WriteAllText(path, "x");
        return path;
    }

    private (StrmSyncService Service, SyncController Controller) CreateService(int providers = 1)
    {
        var appPaths = new Mock<IServerApplicationPaths>();
        appPaths.Setup(p => p.PluginConfigurationsPath).Returns(_root);
        appPaths.Setup(p => p.DataPath).Returns(Path.Combine(_root, "data"));
        appPaths.Setup(p => p.ProgramDataPath).Returns(_root);
        appPaths.Setup(p => p.CachePath).Returns(_root);
        appPaths.Setup(p => p.TempDirectory).Returns(_root);
        appPaths.Setup(p => p.PluginsPath).Returns(_root);
        var plugin = new Plugin(appPaths.Object, new RealXmlSerializer());
        plugin.Configuration.Providers = Enumerable.Range(0, providers).Select(i => new ProviderConfig
        {
            Name = $"p{i}",
            BaseUrl = $"http://provider{i}.test",
            Username = "u",
            Password = "p",
            LibraryPath = _root,
            SyncMovies = true,
            SyncSeries = false,
            CleanupOrphans = false,
            EnableIncrementalSync = true,
            DownloadArtworkForUnmatched = false,
            SyncParallelism = 1,
        }).ToList();
        plugin.Configuration.EnableLiveTv = false;
        plugin.Configuration.EnableMetadataLookup = false;

        _client.Setup(c => c.GetVodCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Category> { new() { CategoryId = 1, CategoryName = "Movies" } });
        _client.Setup(c => c.GetVodStreamsByCategoryAsync(It.IsAny<ConnectionInfo>(), 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync((ConnectionInfo info, int _, CancellationToken _) =>
            {
                var own = info.BaseUrl[^6];
                return new List<StreamInfo>
                {
                    new() { StreamId = 100, Name = $"First {own} (2024)", ContainerExtension = "mp4" },
                    new() { StreamId = 101, Name = $"Second {own} (2024)", ContainerExtension = "mp4" },
                };
            });

        var dispatcharr = new Mock<IDispatcharrClient>().Object;
        var lookup = new Mock<IMetadataLookupService>().Object;
        var library = new Mock<ILibraryManager>().Object;
        var snapshots = new SnapshotService(appPaths.Object, NullLogger<SnapshotService>.Instance);
        var host = new Mock<IServerApplicationHost>();
        host.Setup(h => h.GetApiUrlForLocalAccess(It.IsAny<System.Net.IPAddress>(), It.IsAny<bool>())).Returns("http://127.0.0.1:8096");
        var service = new StrmSyncService(
            _client.Object,
            dispatcharr,
            library,
            lookup,
            snapshots,
            new LiveTvService(_client.Object, dispatcharr, appPaths.Object, host.Object, NullLogger<LiveTvService>.Instance),
            appPaths.Object,
            NullLogger<StrmSyncService>.Instance);
        var controller = new SyncController(service, _client.Object, dispatcharr, lookup, snapshots, appPaths.Object, library, NullLogger<SyncController>.Instance);
        return (service, controller);
    }
}
