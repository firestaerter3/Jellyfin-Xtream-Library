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

using System.Collections;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using FluentAssertions;
using Jellyfin.Xtream.Library.Service;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

public class GenreItemUpdateTests : IDisposable
{
    private static readonly DateTime NfoDate = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
    private static readonly DateTime SavedDate = new(2026, 2, 3, 4, 5, 6, DateTimeKind.Utc);

    private readonly string _root = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
    private readonly Mock<ILibraryManager> _library = new(MockBehavior.Strict);
    private readonly Dictionary<Guid, BaseItem> _items = new();
    private readonly Dictionary<Guid, List<Guid>> _versions = new();
    private readonly List<(BaseItem Item, string[] Genres, ItemUpdateType Reason)> _saves = new();
    private Action<BaseItem>? _onSave;

    public GenreItemUpdateTests()
    {
        // Strict: any other call into the library, such as a refresh, fails the test.
        Directory.CreateDirectory(_root);
        _library.Setup(l => l.IsScanRunning).Returns(false);
        _library.Setup(l => l.GetNewItemId(It.IsAny<string>(), It.IsAny<Type>())).Returns((string path, Type type) => IdFor(path, type));
        _library.Setup(l => l.GetItemById(It.IsAny<Guid>())).Returns((Guid id) => _items.GetValueOrDefault(id)!);
        _library.Setup(l => l.GetLocalAlternateVersionIds(It.IsAny<Video>())).Returns((Video v) => _versions.GetValueOrDefault(v.Id) ?? []);
        _library
            .Setup(l => l.UpdateItemAsync(It.IsAny<BaseItem>(), It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>()))
            .Returns((BaseItem item, BaseItem _, ItemUpdateType reason, CancellationToken token) =>
            {
                token.CanBeCanceled.Should().BeFalse("a save is not cut short");
                item.DateLastSaved = DateTime.UtcNow;
                _onSave?.Invoke(item);
                _saves.Add((item, item.Genres.ToArray(), reason));
                return Task.CompletedTask;
            });
    }

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task Movie_ItemGetsTheGenresAndNothingElseChanges_AndTheNfoKeepsItsDate()
    {
        var nfo = await WriteMovieAsync("Movie A (2001)", "Komödie, Azione");
        var movie = AddMovie(nfo, "Komödie", "Azione");
        movie.Overview = "Text";
        movie.Tags = ["tag"];
        movie.LockedFields = [MetadataField.Overview];
        var image = new ItemImageInfo { Path = "/poster.jpg", Type = ImageType.Primary };
        movie.ImageInfos = [image];
        movie.ProviderIds = new Dictionary<string, string> { ["Some"] = "1" };

        var result = Run();

        result.Changed.Should().Be(1);
        result.ItemsChanged.Should().Be(1);
        result.ItemsLeft.Should().BeEmpty();
        Genres(nfo).Should().Equal("Comedy", "Action");
        File.GetLastWriteTimeUtc(nfo).Should().Be(NfoDate, "a scan must not read the file again");
        _saves.Should().ContainSingle();
        _saves[0].Item.Should().BeSameAs(movie);
        _saves[0].Genres.Should().Equal("Comedy", "Action");
        _saves[0].Reason.Should().Be(ItemUpdateType.MetadataImport, "anything higher can make Jellyfin write an NFO");
        movie.Overview.Should().Be("Text");
        movie.Tags.Should().Equal("tag");
        movie.LockedFields.Should().Equal(MetadataField.Overview);
        movie.ImageInfos.Should().ContainSingle().Which.Should().BeSameAs(image);
        movie.ProviderIds.Should().ContainSingle();
    }

    [Fact]
    public async Task Series_OnlyTheSeriesItselfIsSaved()
    {
        var nfo = await WriteShowAsync("Show A (2010)", "Komödie");
        var series = AddSeries(nfo, "Komödie");

        var result = Run();

        result.ItemsChanged.Should().Be(1);
        _saves.Select(s => s.Item).Should().Equal(series);
        series.Genres.Should().Equal("Comedy");
        File.GetLastWriteTimeUtc(nfo).Should().Be(NfoDate);
    }

    [Fact]
    public async Task ItemGenres_AreWhatJellyfinReadsFromTheNfo()
    {
        // One element with a slash, and a name twice: Jellyfin splits the first and drops the second.
        var nfo = await WriteMovieAsync("Movie A (2001)", "Komödie / Drama, drama");
        var movie = AddMovie(nfo, "Komödie", "Drama");

        Run().ItemsChanged.Should().Be(1);

        movie.Genres.Should().Equal("Comedy", "Drama");
    }

    [Fact]
    public async Task SortedByJellyfinsEditor_IsNotTakenForAnEdit()
    {
        var nfo = await WriteMovieAsync("Movie A (2001)", "Komödie, Azione");
        var movie = AddMovie(nfo, "Azione", "Komödie");

        Run().ItemsChanged.Should().Be(1);

        movie.Genres.Should().Equal("Comedy", "Action");
    }

    [Fact]
    public async Task HandEditedGenres_AreLeftAndNamed_AlsoOnTheNextRun()
    {
        var nfo = await WriteMovieAsync("Movie A (2001)", "Komödie");
        var movie = AddMovie(nfo, "My genre");

        var first = Run();
        var second = Run();

        first.Changed.Should().Be(1, "the NFO is rewritten");
        second.Changed.Should().Be(0);
        foreach (var result in new[] { first, second })
        {
            result.ItemsChanged.Should().Be(0);
            result.ItemsLeft.Should().BeEquivalentTo(new Dictionary<string, int> { ["OtherGenres"] = 1 });
            result.OtherGenresFiles.Should().Equal(Path.Combine("Movies", "Movie A (2001)", "Movie A (2001).nfo"));
        }

        movie.Genres.Should().Equal("My genre");
        _saves.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LockedItem_IsLeftWithItsNfo_AndHandledOnceUnlocked(bool wholeItem)
    {
        var nfo = await WriteMovieAsync("Movie A (2001)", "Komödie");
        var before = await File.ReadAllBytesAsync(nfo);
        var movie = AddMovie(nfo, "Komödie");
        movie.IsLocked = wholeItem;
        movie.LockedFields = wholeItem ? [] : [MetadataField.Genres];

        var result = Run();

        result.Changed.Should().Be(0);
        result.ItemsChanged.Should().Be(0);
        result.Skipped.Should().BeEquivalentTo(new Dictionary<string, int> { ["SkippedLockedItem"] = 1 });
        result.ItemsLeft.Should().BeEquivalentTo(new Dictionary<string, int> { ["Locked"] = 1 });
        (await File.ReadAllBytesAsync(nfo)).Should().Equal(before);
        movie.Genres.Should().Equal("Komödie");
        _saves.Should().BeEmpty();

        movie.IsLocked = false;
        movie.LockedFields = [];
        Run().ItemsChanged.Should().Be(1);
        movie.Genres.Should().Equal("Comedy");
        Genres(nfo).Should().Equal("Comedy");
    }

    [Fact]
    public async Task WebImageOnTheItem_ItemAndNfoAreLeft_AndHandledOnceTheImageIsStored()
    {
        var nfo = await WriteMovieAsync("Movie A (2001)", "Komödie");
        var show = await WriteShowAsync("Show A (2010)", "Komödie");
        var movie = AddMovie(nfo, "Komödie");
        var series = AddSeries(show, "Komödie");
        var before = await File.ReadAllBytesAsync(nfo);
        var beforeShow = await File.ReadAllBytesAsync(show);
        movie.ImageInfos = [Image("/poster.jpg"), Image("https://example.invalid/fanart.jpg")];
        series.ImageInfos = [Image("HTTP://example.invalid/poster.jpg")];

        var dry = Run(dryRun: true);
        var result = Run();

        dry.ItemsLeft.Should().BeEquivalentTo(result.ItemsLeft);
        result.ItemsLeft.Should().BeEquivalentTo(new Dictionary<string, int> { ["WebImage"] = 2 });
        result.Skipped.Should().BeEquivalentTo(new Dictionary<string, int> { ["SkippedWebImage"] = 2 });
        result.Changed.Should().Be(0);
        result.ItemsChanged.Should().Be(0);
        _saves.Should().BeEmpty();
        movie.Genres.Should().Equal("Komödie");
        (await File.ReadAllBytesAsync(nfo)).Should().Equal(before);
        (await File.ReadAllBytesAsync(show)).Should().Equal(beforeShow);
        File.GetLastWriteTimeUtc(nfo).Should().Be(NfoDate);

        movie.ImageInfos = [Image("/poster.jpg"), Image("/fanart.jpg")];
        series.ImageInfos = [];
        Run().ItemsChanged.Should().Be(2);
        Genres(nfo).Should().Equal("Comedy");
        Genres(show).Should().Equal("Comedy");
    }

    [Fact]
    public async Task WebImageOnAnotherVersion_TheMovieAllItsVersionsAndTheNfoAreLeft()
    {
        var nfo = await WriteMovieAsync("Movie A (2001)", "Komödie");
        var movie = AddMovie(nfo, "Komödie");
        movie.ImageInfos = [Image("/poster.jpg")];
        var version = AddVersion(movie, "Movie A (2001) - 4K.strm", "Komödie");
        version.ImageInfos = [Image("https://example.invalid/poster.jpg")];
        var before = await File.ReadAllBytesAsync(nfo);

        var result = Run();

        result.ItemsLeft.Should().BeEquivalentTo(new Dictionary<string, int> { ["WebImage"] = 1 });
        result.Skipped.Should().BeEquivalentTo(new Dictionary<string, int> { ["SkippedWebImage"] = 1 });
        _saves.Should().BeEmpty();
        movie.Genres.Should().Equal("Komödie");
        version.Genres.Should().Equal("Komödie");
        (await File.ReadAllBytesAsync(nfo)).Should().Equal(before);
    }

    [Theory]
    [InlineData("web image")]
    [InlineData("web image on a version")]
    [InlineData("locked")]
    [InlineData("locked, newer NFO")]
    [InlineData("genres locked")]
    public async Task UnchangedNfo_OtherGenresAreListed_AlsoWithAWebImageOrALock(string state)
    {
        var nfo = await WriteMovieAsync("Movie A (2001)", "Comedy");
        var movie = AddMovie(nfo, "Komödie");
        switch (state)
        {
            case "web image":
                movie.ImageInfos = [Image("https://example.invalid/poster.jpg")];
                break;
            case "web image on a version":
                AddVersion(movie, "Movie A (2001) - 4K.strm", "Comedy").ImageInfos = [Image("https://example.invalid/poster.jpg")];
                break;
            case "genres locked":
                movie.LockedFields = [MetadataField.Genres];
                break;
            default:
                movie.IsLocked = true;
                break;
        }

        if (state == "locked, newer NFO")
        {
            movie.DateLastSaved = NfoDate.AddMinutes(-2);
        }

        var result = Run();

        result.Unchanged.Should().Be(1);
        result.ItemsLeft.Should().BeEquivalentTo(new Dictionary<string, int> { ["OtherGenres"] = 1 });
        result.OtherGenresFiles.Should().Equal(Path.Combine("Movies", "Movie A (2001)", "Movie A (2001).nfo"));
        _saves.Should().BeEmpty();

        // With the right genres there is nothing to report.
        movie.Genres = ["Comedy"];
        Run().ItemsLeft.Should().BeEmpty();
    }

    [Fact]
    public async Task VersionThatCannotBeRead_NothingIsSaved_AndItIsCounted()
    {
        var nfo = await WriteMovieAsync("Movie A (2001)", "Komödie");
        var movie = AddMovie(nfo, "Komödie");
        var version = AddVersion(movie, "Movie A (2001) - 4K.strm", "Komödie");
        _items.Remove(version.Id);
        var before = await File.ReadAllBytesAsync(nfo);

        var result = Run();

        result.ItemFailures.Should().Be(1);
        result.Skipped.Should().BeEquivalentTo(new Dictionary<string, int> { ["SkippedItemFailed"] = 1 });
        result.Changed.Should().Be(0);
        _saves.Should().BeEmpty();
        movie.Genres.Should().Equal("Komödie");
        (await File.ReadAllBytesAsync(nfo)).Should().Equal(before);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ImageCheckFails_NothingIsSaved_AndItIsCounted(bool versionList)
    {
        var nfo = await WriteMovieAsync("Movie A (2001)", "Komödie");
        var movie = AddMovie(nfo, "Komödie");
        var version = AddVersion(movie, "Movie A (2001) - 4K.strm", "Komödie");
        var before = await File.ReadAllBytesAsync(nfo);
        if (versionList)
        {
            _library.Setup(l => l.GetLocalAlternateVersionIds(It.IsAny<Video>())).Throws(new InvalidOperationException("database is locked"));
        }
        else
        {
            _library.Setup(l => l.GetItemById(version.Id)).Throws(new InvalidOperationException("database is locked"));
        }

        var result = Run();

        result.ItemFailures.Should().Be(1);
        result.Skipped.Should().BeEquivalentTo(new Dictionary<string, int> { ["SkippedItemFailed"] = 1 });
        result.Changed.Should().Be(0);
        result.ItemsChanged.Should().Be(0);
        _saves.Should().BeEmpty();
        movie.Genres.Should().Equal("Komödie");
        (await File.ReadAllBytesAsync(nfo)).Should().Equal(before);
    }

    [Fact]
    public async Task WebImageAddedToAVersionDuringTheRun_TheVersionIsNotSaved()
    {
        var nfo = await WriteMovieAsync("Movie A (2001)", "Komödie");
        var movie = AddMovie(nfo, "Komödie");
        var version = AddVersion(movie, "Movie A (2001) - 4K.strm", "Komödie");
        _onSave = _ => version.ImageInfos = [Image("https://example.invalid/poster.jpg")];

        var result = Run();

        result.ItemFailures.Should().Be(1);
        _saves.Select(s => s.Item).Should().Equal(movie);
        version.Genres.Should().Equal("Komödie");
        Genres(nfo).Should().Equal("Komödie");
    }

    [Fact]
    public async Task NfoNewerThanTheItem_IsLeftToTheScan_BeforeAnythingIsSaved()
    {
        // The item has exactly the NFO's old genres, so only the date holds the save back.
        var nfo = await WriteMovieAsync("Movie A (2001)", "Komödie");
        var movie = AddMovie(nfo, "Komödie");
        movie.DateLastSaved = NfoDate.AddMinutes(-2);

        var result = Run();

        _saves.Should().BeEmpty("a save would hide the other changes in the NFO from the scan");
        movie.Genres.Should().Equal("Komödie");
        movie.DateLastSaved.Should().Be(NfoDate.AddMinutes(-2));
        result.ItemsLeft.Should().BeEquivalentTo(new Dictionary<string, int> { ["WaitingForScan"] = 1 });
        Genres(nfo).Should().Equal("Comedy");
        File.GetLastWriteTimeUtc(nfo).Should().Be(NfoDate, "the scan still has to see it as newer");
    }

    [Fact]
    public async Task ItemSaveFails_IsReported_LeavesBothAsTheyWere_AndTheNextRunRepairsIt()
    {
        var a = await WriteMovieAsync("Movie A (2001)", "Komödie");
        var b = await WriteMovieAsync("Movie B (2002)", "Komödie");
        var movieA = AddMovie(a, "Komödie");
        var movieB = AddMovie(b, "Komödie");
        _onSave = item =>
        {
            if (ReferenceEquals(item, movieA))
            {
                throw new InvalidOperationException("database is locked");
            }
        };

        var result = Run();

        result.ItemFailures.Should().Be(1);
        result.FailedFiles.Should().Equal(Path.Combine("Movies", "Movie A (2001)", "Movie A (2001).nfo"));
        result.Skipped.Should().BeEquivalentTo(new Dictionary<string, int> { ["SkippedItemFailed"] = 1 });
        result.Changed.Should().Be(1, "the run goes on with movie B");
        result.ItemsChanged.Should().Be(1);
        movieA.Genres.Should().Equal("Komödie");
        Genres(a).Should().Equal("Komödie");
        movieB.Genres.Should().Equal("Comedy");
        Directory.GetFiles(Path.GetDirectoryName(a)!, "*.genres.tmp").Should().BeEmpty();

        _onSave = null;
        var second = Run();
        second.ItemFailures.Should().Be(0);
        movieA.Genres.Should().Equal("Comedy");
        Genres(a).Should().Equal("Comedy");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClockSetBack_TheItemIsNotSaved_AndItIsReported(bool dryRun)
    {
        // A save now would give the item a date before the NFO's, and the scan would read the NFO.
        var nfo = await WriteMovieAsync("Movie A (2001)", "Komödie");
        var movie = AddMovie(nfo, "Komödie");
        File.SetLastWriteTimeUtc(nfo, DateTime.UtcNow.AddHours(1));
        movie.DateLastSaved = DateTime.UtcNow.AddHours(1);

        var result = Run(dryRun);

        result.ItemFailures.Should().Be(1);
        result.ItemsChanged.Should().Be(0);
        _saves.Should().BeEmpty();
        movie.Genres.Should().Equal("Komödie");
        Genres(nfo).Should().Equal("Komödie");
    }

    [Fact]
    public async Task FileDateAndModeChangedDuringTheSave_AreKept()
    {
        var nfo = await WriteMovieAsync("Movie A (2001)", "Komödie");
        AddMovie(nfo, "Komödie");
        var touched = NfoDate.AddDays(1);
        _onSave = _ =>
        {
            File.SetLastWriteTimeUtc(nfo, touched);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(nfo, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        };

        Run().Changed.Should().Be(1);

        File.GetLastWriteTimeUtc(nfo).Should().Be(touched);
        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(nfo).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Fact]
    public async Task ItemSaveFails_KeepsGenresSomeoneElseSetMeanwhile()
    {
        var nfo = await WriteMovieAsync("Movie A (2001)", "Komödie");
        var movie = AddMovie(nfo, "Komödie");
        _onSave = item =>
        {
            item.Genres = ["My genre"];
            throw new InvalidOperationException("database is locked");
        };

        Run().ItemFailures.Should().Be(1);

        movie.Genres.Should().Equal("My genre");
    }

    [Fact]
    public async Task CancelledDuringTheItemSave_StillFinishesTheFile()
    {
        var nfo = await WriteMovieAsync("Movie A (2001)", "Komödie");
        await WriteMovieAsync("Movie B (2002)", "Komödie");
        AddMovie(nfo, "Komödie");
        using var cts = new CancellationTokenSource();
        _onSave = _ => cts.Cancel();

        var run = () => Run(token: cts.Token);

        run.Should().Throw<OperationCanceledException>();
        Genres(nfo).Should().Equal("Comedy");
    }

    [Fact]
    public async Task EndedBetweenTheItemSaveAndTheMove_IsFinishedByTheNextRun()
    {
        // The state a crash there leaves: the item saved, the NFO with its old genres and date.
        // Here the move does not happen because the file changed during the save, and then the
        // old file is put back.
        var nfo = await WriteMovieAsync("Movie A (2001)", "Komödie");
        var before = await File.ReadAllBytesAsync(nfo);
        var movie = AddMovie(nfo, "Komödie");
        _onSave = _ => File.WriteAllText(nfo, "written by Jellyfin during the save");

        var result = Run();

        result.ItemsChanged.Should().Be(1);
        result.Changed.Should().Be(0);
        result.Skipped.Should().BeEquivalentTo(new Dictionary<string, int> { ["SkippedChangedMeanwhile"] = 1 });
        (await File.ReadAllTextAsync(nfo)).Should().Be("written by Jellyfin during the save");

        await File.WriteAllBytesAsync(nfo, before);
        File.SetLastWriteTimeUtc(nfo, NfoDate);
        _onSave = null;
        _saves.Clear();
        var second = Run();

        second.Changed.Should().Be(1);
        second.ItemsLeft.Should().BeEmpty("the item is right, not edited by hand");
        _saves.Should().BeEmpty();
        movie.Genres.Should().Equal("Comedy");
        Genres(nfo).Should().Equal("Comedy");
        File.GetLastWriteTimeUtc(nfo).Should().Be(NfoDate);
    }

    [Fact]
    public async Task Versions_EachIsSavedOnItsOwn_WithOnlyItsGenresChanged()
    {
        var nfo = await WriteMovieAsync("Movie A (2001)", "Komödie");
        var movie = AddMovie(nfo, "Komödie");
        movie.Overview = "Main text";
        movie.ImageInfos = [new ItemImageInfo { Path = "/main.jpg", Type = ImageType.Primary }];
        var version = AddVersion(movie, "Movie A (2001) - 4K.strm", "Komödie");
        version.Overview = "Version text";
        version.ImageInfos = [new ItemImageInfo { Path = "/version.jpg", Type = ImageType.Primary }];

        var result = Run();

        result.ItemsChanged.Should().Be(1);
        result.VersionsChanged.Should().Be(1);
        result.VersionsLeft.Should().Be(0);
        _saves.Select(s => s.Item).Should().Equal(movie, version);
        _saves.Should().OnlyContain(s => s.Genres.SequenceEqual(new[] { "Comedy" }));
        version.Overview.Should().Be("Version text");
        version.ImageInfos.Should().ContainSingle().Which.Path.Should().Be("/version.jpg");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Versions_LockedOrWithOtherGenres_AreLeftAndCounted(bool locked)
    {
        var nfo = await WriteMovieAsync("Movie A (2001)", "Komödie");
        var movie = AddMovie(nfo, "Komödie");
        var version = AddVersion(movie, "Movie A (2001) - 4K.strm", locked ? "Komödie" : "My genre");
        version.IsLocked = locked;
        var before = version.Genres;

        var result = Run();

        result.ItemsChanged.Should().Be(1);
        result.VersionsChanged.Should().Be(0);
        result.VersionsLeft.Should().Be(1);
        version.Genres.Should().BeSameAs(before);
        _saves.Select(s => s.Item).Should().Equal(movie);
    }

    [Fact]
    public async Task Versions_FailedVersion_IsRepairedByTheNextRun()
    {
        var nfo = await WriteMovieAsync("Movie A (2001)", "Komödie");
        var movie = AddMovie(nfo, "Komödie");
        var version = AddVersion(movie, "Movie A (2001) - 4K.strm", "Komödie");
        _onSave = item =>
        {
            if (ReferenceEquals(item, version))
            {
                throw new InvalidOperationException("database is locked");
            }
        };

        var first = Run();
        first.ItemFailures.Should().Be(1);
        first.ItemsChanged.Should().Be(1);
        Genres(nfo).Should().Equal("Komödie");

        _onSave = null;
        var second = Run();
        second.ItemsChanged.Should().Be(0);
        second.VersionsChanged.Should().Be(1);
        version.Genres.Should().Equal("Comedy");
        Genres(nfo).Should().Equal("Comedy");
    }

    [Fact]
    public async Task Limit_CountsASavedItemWhoseFileWasNotReplaced()
    {
        var a = await WriteMovieAsync("Movie A (2001)", "Komödie");
        var b = await WriteMovieAsync("Movie B (2002)", "Komödie");
        AddMovie(a, "Komödie");
        var movieB = AddMovie(b, "Komödie");
        _onSave = _ => File.WriteAllText(a, "changed during the save");

        var result = Run(limit: 1);

        result.StoppedAtLimit.Should().BeTrue();
        result.Changed.Should().Be(0);
        result.ItemsChanged.Should().Be(1);
        movieB.Genres.Should().Equal("Komödie");
    }

    [Fact]
    public async Task Limit_DoesNotCountAFailureThatChangedNothing()
    {
        var a = await WriteMovieAsync("Movie A (2001)", "Komödie");
        var b = await WriteMovieAsync("Movie B (2002)", "Komödie");
        var movieA = AddMovie(a, "Komödie");
        var movieB = AddMovie(b, "Komödie");
        _onSave = item =>
        {
            if (ReferenceEquals(item, movieA))
            {
                throw new InvalidOperationException("database is locked");
            }
        };

        var result = Run(limit: 1);

        result.ItemFailures.Should().Be(1);
        movieB.Genres.Should().Equal("Comedy");
    }

    [Fact]
    public async Task DryRun_GivesTheSameCountsAndWritesNothing()
    {
        var a = await WriteMovieAsync("Movie A (2001)", "Komödie");
        var b = await WriteMovieAsync("Movie B (2002)", "Komödie");
        var c = await WriteMovieAsync("Movie C (2003)", "Komödie");
        await WriteMovieAsync("Movie D (2004)", "Komödie");
        var movieA = AddMovie(a, "Komödie");
        var version = AddVersion(movieA, "Movie A (2001) - 4K.strm", "Komödie");
        AddMovie(b, "My genre");
        AddMovie(c, "Komödie").IsLocked = true;
        var before = await File.ReadAllBytesAsync(a);

        var dry = Run(dryRun: true);

        _saves.Should().BeEmpty();
        movieA.Genres.Should().Equal("Komödie");
        version.Genres.Should().Equal("Komödie");
        movieA.DateLastSaved.Should().Be(SavedDate);
        (await File.ReadAllBytesAsync(a)).Should().Equal(before);
        dry.Changed.Should().Be(3);
        dry.ItemsChanged.Should().Be(1);
        dry.VersionsChanged.Should().Be(1);
        dry.ItemsLeft.Should().BeEquivalentTo(new Dictionary<string, int> { ["OtherGenres"] = 1, ["Locked"] = 1, ["NotInJellyfin"] = 1 });
        Run().Should().BeEquivalentTo(dry, options => options.Excluding(r => r.DryRun));
    }

    [Fact]
    public async Task NoItem_IsCounted_AndTheNfoIsRewritten()
    {
        var nfo = await WriteMovieAsync("Movie A (2001)", "Komödie");

        var result = Run();

        result.Changed.Should().Be(1);
        result.ItemsLeft.Should().BeEquivalentTo(new Dictionary<string, int> { ["NotInJellyfin"] = 1 });
        Genres(nfo).Should().Equal("Comedy");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NfoJellyfinDoesNotRead_IsCounted_AndTheItemIsLeft(bool movieNfo)
    {
        var nfo = await WriteMovieAsync("Movie A (2001)", "Komödie");
        var folder = Path.GetDirectoryName(nfo)!;
        var strm = Path.Combine(folder, "Movie A (2001).strm");
        if (movieNfo)
        {
            await File.WriteAllTextAsync(Path.Combine(folder, "movie.nfo"), "<movie></movie>");
        }
        else
        {
            var other = Path.Combine(folder, "Movie A (2001) - 4K.strm");
            File.Move(strm, other);
            strm = other;
        }

        var movie = Add(new Movie(), strm, "Komödie");

        var result = Run();

        result.ItemsLeft.Should().BeEquivalentTo(new Dictionary<string, int> { ["NfoNotRead"] = 1 });
        movie.Genres.Should().Equal("Komödie");
        _saves.Should().BeEmpty();
        Genres(nfo).Should().Equal("Comedy");
    }

    [Fact]
    public async Task TmdbOption_ItemKeepsItsGenresUntilJellyfinReplacesThem()
    {
        var nfo = await WriteMovieAsync("Movie A (2001)", "Komödie", tmdbId: 603);
        var movie = AddMovie(nfo, "Komödie");
        var genres = GenreNormalizer.Create("en", null, true)!;

        var result = Run(genres: genres);

        Genres(nfo).Should().BeEmpty();
        movie.Genres.Should().Equal("Komödie");
        _saves.Should().BeEmpty();
        result.ItemsLeft.Should().BeEquivalentTo(new Dictionary<string, int> { ["LeftToProviders"] = 1 });
        Run(genres: genres).ItemsLeft.Should().BeEmpty("an NFO without genres says nothing about the item");
    }

    [Fact]
    public async Task MappingsDropEveryGenre_ItemEndsUpWithoutGenres()
    {
        var nfo = await WriteMovieAsync("Movie A (2001)", "Unwanted");
        var movie = AddMovie(nfo, "Unwanted");

        Run(genres: GenreNormalizer.Create(null, "Unwanted=", false)).ItemsChanged.Should().Be(1);

        movie.Genres.Should().BeEmpty();
        Genres(nfo).Should().BeEmpty();
    }

    [Fact]
    public async Task ScanStarts_TheRunStopsBeforeTheNextFile()
    {
        var a = await WriteMovieAsync("Movie A (2001)", "Komödie");
        var b = await WriteMovieAsync("Movie B (2002)", "Komödie");
        AddMovie(a, "Komödie");
        var movieB = AddMovie(b, "Komödie");
        _onSave = _ => _library.Setup(l => l.IsScanRunning).Returns(true);

        var result = Run();

        result.StoppedForScan.Should().BeTrue();
        result.ItemsChanged.Should().Be(1);
        movieB.Genres.Should().Equal("Komödie");
        Genres(b).Should().Equal("Komödie");
    }

    [Fact]
    public async Task OnlyTheOrderDiffers_NothingChanges_AndItDoesNotCountTowardTheLimit()
    {
        // The first mapping puts Drama before Comedy, so the first two movies get the genres they
        // already have, the other way around.
        var genres = GenreNormalizer.Create(null, "Comedy=Drama, Comedy\nOther=Western", false)!;
        var a = await WriteMovieAsync("Movie A (2001)", "Comedy, Drama");
        var b = await WriteMovieAsync("Movie B (2002)", "Comedy / Drama");
        var c = await WriteMovieAsync("Movie C (2003)", "Other");
        AddMovie(a, "Comedy", "Drama");
        AddMovie(b, "Drama", "Comedy");
        var movieC = AddMovie(c, "Other");
        var beforeA = await File.ReadAllBytesAsync(a);
        var beforeB = await File.ReadAllBytesAsync(b);

        var result = Run(limit: 1, genres: genres);

        result.ChangedFiles.Should().Equal(Path.Combine("Movies", "Movie C (2003)", "Movie C (2003).nfo"));
        result.Unchanged.Should().Be(2);
        result.Skipped.Should().BeEmpty();
        _saves.Select(s => s.Item).Should().Equal(movieC);
        (await File.ReadAllBytesAsync(a)).Should().Equal(beforeA);
        (await File.ReadAllBytesAsync(b)).Should().Equal(beforeB);

        _saves.Clear();
        var second = Run(genres: genres);
        second.Scanned.Should().Be(3);
        second.Unchanged.Should().Be(3);
        second.Changed.Should().Be(0);
        second.ItemsChanged.Should().Be(0);
        _saves.Should().BeEmpty();
    }

    [Fact]
    public async Task UnchangedNfo_ItemsAreCountedPerState_ApartFromTheItemsLeftAlone()
    {
        var right = await WriteMovieAsync("Movie A (2001)", "Comedy");
        var locked = await WriteMovieAsync("Movie B (2002)", "Comedy");
        var webImage = await WriteMovieAsync("Movie C (2003)", "Comedy");
        var webImageOnVersion = await WriteMovieAsync("Movie D (2004)", "Comedy");
        var notRead = await WriteMovieAsync("Movie E (2005)", "Comedy");
        await WriteMovieAsync("Movie F (2006)", "Comedy");
        var other = await WriteMovieAsync("Movie G (2007)", "Comedy");
        AddMovie(right, "Comedy");
        AddMovie(locked, "Comedy").IsLocked = true;
        AddMovie(webImage, "Comedy").ImageInfos = [Image("https://example.invalid/poster.jpg")];
        AddVersion(AddMovie(webImageOnVersion, "Comedy"), "Movie D (2004) - 4K.strm", "Comedy").ImageInfos = [Image("https://example.invalid/poster.jpg")];
        AddMovie(notRead, "Comedy");
        await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(notRead)!, "movie.nfo"), "<movie></movie>");
        AddMovie(other, "My genre");

        var result = Run();

        result.Unchanged.Should().Be(7);
        result.ItemsNoChangeNeeded.Should().BeEquivalentTo(new Dictionary<string, int>
        {
            ["AlreadyRight"] = 1,
            ["Locked"] = 1,
            ["WebImage"] = 2,
            ["NfoNotRead"] = 1,
            ["NotInJellyfin"] = 1,
        });
        result.ItemsLeft.Should().BeEquivalentTo(new Dictionary<string, int> { ["OtherGenres"] = 1 });
        result.ItemFailures.Should().Be(0);
        _saves.Should().BeEmpty();
    }

    [Fact]
    public async Task SecondRun_ReportsNoChanges_AndCountsTheItemsAsRight()
    {
        var a = await WriteMovieAsync("Movie A (2001)", "Komödie, Azione");
        var show = await WriteShowAsync("Show A (2010)", "Komödie");
        AddVersion(AddMovie(a, "Komödie", "Azione"), "Movie A (2001) - 4K.strm", "Komödie", "Azione");
        AddSeries(show, "Komödie");

        var first = Run();
        first.Changed.Should().Be(2);
        first.ItemsChanged.Should().Be(2);
        first.VersionsChanged.Should().Be(1);
        first.ItemsNoChangeNeeded.Should().BeEmpty();
        _saves.Clear();

        var second = Run();

        second.Changed.Should().Be(0);
        second.ItemsChanged.Should().Be(0);
        second.VersionsChanged.Should().Be(0);
        second.VersionsLeft.Should().Be(0);
        second.ItemsLeft.Should().BeEmpty();
        second.ItemsNoChangeNeeded.Should().BeEquivalentTo(new Dictionary<string, int> { ["AlreadyRight"] = 2 });
        _saves.Should().BeEmpty();
    }

    [Fact]
    public async Task VersionWhoseNfoDateCannotBeRead_IsLeft_AndTheMovieIsDone()
    {
        var nfo = await WriteMovieAsync("Movie A (2001)", "Komödie");
        var movie = AddMovie(nfo, "Komödie");
        var version = AddVersionWithoutReadableNfoDate(movie, "Komödie");

        var dry = Run(dryRun: true);
        var result = Run();

        result.ItemFailures.Should().Be(0);
        result.Skipped.Should().BeEmpty();
        result.Changed.Should().Be(1);
        result.ItemsChanged.Should().Be(1);
        result.VersionsLeft.Should().Be(1);
        result.Should().BeEquivalentTo(dry, options => options.Excluding(r => r.DryRun));
        _saves.Select(s => s.Item).Should().Equal(movie);
        version.Genres.Should().Equal("Komödie");
        Genres(nfo).Should().Equal("Comedy");

        var second = Run();
        second.ItemFailures.Should().Be(0);
        second.Changed.Should().Be(0);
        second.VersionsLeft.Should().Be(1);
        _saves.Should().ContainSingle();
    }

    [Fact]
    public async Task VersionThatNeedsNoSave_ItsNfoDateIsNotRead()
    {
        var nfo = await WriteMovieAsync("Movie A (2001)", "Komödie");
        AddVersionWithoutReadableNfoDate(AddMovie(nfo, "Komödie"), "Comedy");

        var result = Run();

        result.ItemFailures.Should().Be(0);
        result.Changed.Should().Be(1);
        result.VersionsLeft.Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LockedMovieWithAVersionThatCannotBeRead_IsLocked(bool wholeItem)
    {
        var nfo = await WriteMovieAsync("Movie A (2001)", "Komödie");
        var movie = AddMovie(nfo, "Komödie");
        movie.IsLocked = wholeItem;
        movie.LockedFields = wholeItem ? [] : [MetadataField.Genres];
        _items.Remove(AddVersion(movie, "Movie A (2001) - 4K.strm", "Komödie").Id);

        var result = Run();

        result.ItemFailures.Should().Be(0);
        result.Skipped.Should().BeEquivalentTo(new Dictionary<string, int> { ["SkippedLockedItem"] = 1 });
        result.ItemsLeft.Should().BeEquivalentTo(new Dictionary<string, int> { ["Locked"] = 1 });
        _saves.Should().BeEmpty();
        Genres(nfo).Should().Equal("Komödie");
    }

    [Theory]
    [InlineData("movie")]
    [InlineData("locked movie")]
    [InlineData("version")]
    public async Task Compare_GenresEditedToThoseOfTheNfoBetweenTwoReads_NothingIsSaved(string edited)
    {
        var nfo = await WriteMovieAsync("Movie A (2001)", "Comedy");
        bool isVersion = edited == "version";
        var movie = AddMovie(nfo, isVersion ? "Comedy" : "Komödie");
        movie.IsLocked = edited == "locked movie";
        var target = isVersion ? AddVersion(movie, "Movie A (2001) - 4K.strm", "Komödie") : movie;

        // Each comparison reads the item's genres first and goes through the NFO's after that, so
        // the edit lands after that read. The first comparison is the movie's, the second the version's.
        int editDuring = isVersion ? 2 : 1;
        var genres = new CallbackCollection(["Comedy"], pass =>
        {
            if (pass == editDuring)
            {
                target.Genres = ["Comedy"];
            }
        });
        var update = new GenreItemUpdate(_library.Object, NullLogger.Instance, nfo, "movie", dryRun: false);

        update.Compare(genres);

        genres.Passes.Should().BeGreaterThanOrEqualTo(editDuring, "the edit was made");
        _saves.Should().BeEmpty();
        update.ItemChanged.Should().BeFalse();
        update.VersionsChanged.Should().Be(0);
        target.Genres.Should().Equal("Comedy");
    }

    private static ItemImageInfo Image(string path) => new() { Path = path, Type = ImageType.Primary };

    private static Guid IdFor(string path, Type type) => new(SHA256.HashData(Encoding.UTF8.GetBytes(type.FullName + path)).AsSpan(0, 16));

    private static string[] Genres(string nfo) => XDocument.Load(nfo).Root!.Elements("genre").Select(e => e.Value).ToArray();

    private GenreRewriteResult Run(bool dryRun = false, int limit = 0, GenreNormalizer? genres = null, CancellationToken token = default)
        => NfoGenreRewriter.Rewrite(
            [_root],
            genres ?? GenreNormalizer.Create("en", null, false)!,
            GenreRewriteScope.All,
            dryRun,
            limit,
            () => false,
            _library.Object,
            NullLogger.Instance,
            token);

    private Movie AddMovie(string nfo, params string[] genres) => Add(new Movie(), Path.ChangeExtension(nfo, ".strm"), genres);

    private Series AddSeries(string nfo, params string[] genres) => Add(new Series(), Path.GetDirectoryName(nfo)!, genres);

    private Movie AddVersion(Movie movie, string strm, params string[] genres)
    {
        var version = Add(new Movie(), Path.Combine(Path.GetDirectoryName(movie.Path)!, strm), genres);
        version.SetPrimaryVersionId(movie.Id);
        _versions[movie.Id] = [version.Id];
        return version;
    }

    // A name longer than the file system takes: asking for the date is then an error and not "no
    // such file", also for root.
    private Movie AddVersionWithoutReadableNfoDate(Movie movie, params string[] genres)
    {
        var version = AddVersion(movie, new string('a', 300) + ".strm", genres);
        var readDate = () => File.GetLastWriteTimeUtc(Path.ChangeExtension(version.Path, ".nfo"));
        readDate.Should().Throw<IOException>("the test needs a date that cannot be read");
        return version;
    }

    private T Add<T>(T item, string path, params string[] genres)
        where T : BaseItem
    {
        item.Path = path;
        item.Id = IdFor(path, typeof(T));
        item.Genres = genres;
        item.DateLastSaved = SavedDate;
        _items[item.Id] = item;
        return item;
    }

    private async Task<string> WriteMovieAsync(string name, string genre, int? tmdbId = null)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "Movies", name)).FullName;
        Directory.CreateDirectory(Path.Combine(_root, "Series"));
        await File.WriteAllTextAsync(Path.Combine(folder, name + ".strm"), "http://example.invalid/movie");
        var nfo = Path.Combine(folder, name + ".nfo");
        await NfoWriter.WriteMovieNfoAsync(nfo, name, null, null, null, tmdbId, 2001, CancellationToken.None, genre: genre);
        File.SetLastWriteTimeUtc(nfo, NfoDate);
        return nfo;
    }

    private async Task<string> WriteShowAsync(string name, string genre)
    {
        var folder = Path.Combine(_root, "Series", name);
        Directory.CreateDirectory(Path.Combine(folder, "Season 1"));
        Directory.CreateDirectory(Path.Combine(_root, "Movies"));
        await File.WriteAllTextAsync(Path.Combine(folder, "Season 1", "Episode S01E01.strm"), "http://example.invalid/episode");
        var nfo = Path.Combine(folder, "tvshow.nfo");
        await NfoWriter.WriteShowNfoAsync(nfo, name, null, null, CancellationToken.None, genre: genre);
        File.SetLastWriteTimeUtc(nfo, NfoDate);
        return nfo;
    }

    /// <summary>Genres that call back each time someone goes through them.</summary>
    private sealed class CallbackCollection(string[] genres, Action<int> onPass) : IReadOnlyCollection<string>
    {
        public int Passes { get; private set; }

        public int Count => genres.Length;

        public IEnumerator<string> GetEnumerator()
        {
            onPass(++Passes);
            return ((IEnumerable<string>)genres).GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
