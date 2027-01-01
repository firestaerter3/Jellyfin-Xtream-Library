// Copyright (C) 2024  Roland Breitschaft

// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

// The clean-up deletes from the library, so most of these are about what has to stay.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using FluentAssertions;
using Jellyfin.Xtream.Library.Service;
using Jellyfin.Xtream.Library.Tasks;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

public class CatchupCleanupTests
{
    private const int StreamId = 12;

    private static readonly Guid Own = Guid.NewGuid();
    private static readonly DateTimeOffset Now = At("2026-07-15T12:00:00Z");

    private static readonly Dictionary<(int ProviderIndex, int StreamId), int> SevenDays = new() { [(0, StreamId)] = 7 };

    private readonly Mock<ILibraryManager> _library = new(MockBehavior.Strict);
    private readonly Mock<ISessionManager> _sessions = new();
    private readonly List<BaseItem> _items = new();
    private readonly List<BaseItem> _deleted = new();
    private readonly List<DeleteOptions> _options = new();

    public CatchupCleanupTests()
    {
        // Strict: any other call into the library fails the test.
        _library.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(_items);
        _library.Setup(l => l.GetItemById(It.IsAny<Guid>())).Returns((Guid id) => _items.Find(i => i.Id == id)!);
        _library
            .Setup(l => l.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>(), It.IsAny<bool>()))
            .Callback((BaseItem item, DeleteOptions options, bool _) =>
            {
                _deleted.Add(item);
                _options.Add(options);
            });
        _sessions.Setup(s => s.Sessions).Returns(Array.Empty<SessionInfo>());
    }

    private static DateTimeOffset At(string iso) => DateTimeOffset.Parse(iso, CultureInfo.InvariantCulture);

    private static string ProgrammeId(string start)
        => CatchupItemId.ForProgramme(0, StreamId, At(start).ToUnixTimeSeconds(), At(start).ToUnixTimeSeconds() + 1800);

    private static CatchupItemFate Decide(
        string? externalId,
        Dictionary<(int ProviderIndex, int StreamId), int>? archiveDays = null,
        int configuredDays = 7,
        Guid? itemChannel = null,
        Guid? ownChannel = null)
        => CatchupCleanup.Decide(
            itemChannel ?? Own, externalId, ownChannel ?? Own, archiveDays ?? SevenDays, configuredDays, TimeZoneInfo.Utc, Now);

    // ---- Decide ----

    [Theory]
    [InlineData("xcu|d|0|12|0")]
    [InlineData("xcu|d|0|12|6")]
    [InlineData("xcu|d|0|12|30")]
    public void ADayFolderWithAnOldIdGoes(string id)
    {
        Decide(id).Should().Be(CatchupItemFate.Remove);
    }

    [Theory]
    [InlineData("xcu|d|0|12|20260715", CatchupItemFate.Keep)]      // today
    [InlineData("xcu|d|0|12|20260709", CatchupItemFate.Keep)]      // the oldest of seven folders
    [InlineData("xcu|d|0|12|20260708", CatchupItemFate.Remove)]
    [InlineData("xcu|d|0|12|20260716", CatchupItemFate.Keep)]      // tomorrow is not expired
    public void ADayFolderGoesOnceItsDayIsNoLongerOffered(string id, CatchupItemFate expected)
    {
        Decide(id).Should().Be(expected);
    }

    [Fact]
    public void TheSettingLimitsTheDayFoldersToo()
    {
        Decide("xcu|d|0|12|20260712", configuredDays: 3).Should().Be(CatchupItemFate.Remove);
        Decide("xcu|d|0|12|20260713", configuredDays: 3).Should().Be(CatchupItemFate.Keep);
    }

    [Theory]
    [InlineData("2026-07-07T23:30:00Z", CatchupItemFate.Remove)]
    [InlineData("2026-07-08T00:00:00Z", CatchupItemFate.Keep)]
    [InlineData("2026-07-14T20:00:00Z", CatchupItemFate.Keep)]
    public void AProgrammeGoesOnceTheArchiveNoLongerReachesIt(string start, CatchupItemFate expected)
    {
        Decide(ProgrammeId(start)).Should().Be(expected);
    }

    [Fact]
    public void AnItemOfAnotherChannelStays()
    {
        // Even when its id looks exactly like one of ours.
        Decide("xcu|d|0|12|3", itemChannel: Guid.NewGuid()).Should().Be(CatchupItemFate.Keep);
    }

    [Fact]
    public void WithoutAChannelIdOfOurOwnEverythingStays()
    {
        Decide("xcu|d|0|12|3", itemChannel: Guid.Empty, ownChannel: Guid.Empty).Should().Be(CatchupItemFate.Keep);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("something-else")]
    [InlineData("xcu|d|0|12|20260231")]     // no such date
    [InlineData("xcu|d|0|12|-2")]
    [InlineData("xcu|d|0|12|1234")]         // neither a number of days nor a date
    [InlineData("xcu|x|0|12|3")]
    [InlineData("xcu|d|nope|12|3")]
    public void AnIdOfAnUnknownFormStays(string? id)
    {
        Decide(id).Should().Be(CatchupItemFate.KeepUnknown);
    }

    [Theory]
    [InlineData("xcu|d|0|99|3")]
    [InlineData("xcu|d|1|12|3")]
    [InlineData("xcu|d|0|99|20260101")]
    [InlineData("xcu|p|0|99|1700000000|1700003600")]
    public void AChannelThatIsMissingFromTheListKeepsItsItems(string id)
    {
        // Missing can mean a fault at the provider.
        Decide(id).Should().Be(CatchupItemFate.Keep);
    }

    [Theory]
    [InlineData("xcu|d|0|12|3")]
    [InlineData("xcu|d|0|12|20260101")]
    [InlineData("xcu|p|0|12|1700000000|1700003600")]
    public void WithAnEmptyListEverythingStays(string id)
    {
        Decide(id, archiveDays: new()).Should().Be(CatchupItemFate.Keep);
    }

    [Fact]
    public void AChannelFolderStays()
    {
        Decide(CatchupItemId.ForChannel(0, StreamId)).Should().Be(CatchupItemFate.Keep);
    }

    // ---- The task ----

    private T Add<T>(string? externalId, Guid parentId, Guid? id = null)
        where T : BaseItem, new()
    {
        var item = new T { Id = id ?? Guid.NewGuid(), ChannelId = Own, ParentId = parentId, ExternalId = externalId };
        _items.Add(item);
        return item;
    }

    private void Play(BaseItem item)
    {
        var session = new SessionInfo(_sessions.Object, NullLogger.Instance) { NowPlayingItem = new BaseItemDto { Id = item.Id } };
        _sessions.Setup(s => s.Sessions).Returns(new[] { session });
    }

    private CleanCatchupItemsTask NewTask()
        => new(null!, _library.Object, _sessions.Object, NullLogger<CleanCatchupItemsTask>.Instance);

    private void Clean()
        => NewTask().Clean(Own, SevenDays, 7, TimeZoneInfo.Utc, Now, new Progress<double>(), CancellationToken.None);

    [Fact]
    public void OnlyTheExpiredItemsAreDeleted_AndNeverAFile()
    {
        Add<Channel>(null, Guid.Empty, Own);
        var folder = Add<Folder>(CatchupItemId.ForChannel(0, StreamId), Own);
        var oldDay = Add<Folder>("xcu|d|0|12|2", folder.Id);
        Add<Video>(ProgrammeId("2026-07-01T20:00:00Z"), oldDay.Id);
        var today = Add<Folder>("xcu|d|0|12|20260715", folder.Id);
        var stale = Add<Video>(ProgrammeId("2026-07-01T21:00:00Z"), today.Id);
        Add<Video>(ProgrammeId("2026-07-15T08:00:00Z"), today.Id);

        Clean();

        // The programme in the old folder goes with the folder, so it needs no call of its own.
        _deleted.Should().Equal(oldDay, stale);
        _options.Should().OnlyContain(o => !o.DeleteFileLocation && !o.DeleteFromExternalProvider);
    }

    [Fact]
    public void WhatIsBeingPlayedStays_AndSoDoesItsFolder()
    {
        var oldDay = Add<Folder>("xcu|d|0|12|2", Guid.NewGuid());
        var playing = Add<Video>(ProgrammeId("2026-07-01T20:00:00Z"), oldDay.Id);
        var other = Add<Video>(ProgrammeId("2026-07-01T21:00:00Z"), oldDay.Id);
        Play(playing);

        Clean();

        _deleted.Should().Equal(other);
    }

    [Fact]
    public void AFailedDeleteMakesTheTaskFail_AfterTheOthersWereDone()
    {
        var today = Add<Folder>("xcu|d|0|12|20260715", Guid.NewGuid());
        var stuck = Add<Video>(ProgrammeId("2026-07-01T20:00:00Z"), today.Id);
        var other = Add<Video>(ProgrammeId("2026-07-01T21:00:00Z"), today.Id);
        _library.Setup(l => l.DeleteItem(stuck, It.IsAny<DeleteOptions>(), false)).Throws(new System.IO.IOException("busy"));

        Assert.Throws<InvalidOperationException>(Clean).Message.Should().StartWith("1 ");

        _deleted.Should().Equal(other);
    }

    [Fact]
    public void AFolderHoldingSomethingUnknownStays()
    {
        var oldDay = Add<Folder>("xcu|d|0|12|2", Guid.NewGuid());
        Add<Video>("something-else", oldDay.Id);

        Clean();

        _deleted.Should().BeEmpty();
    }

    [Fact]
    public void TheChannelIdIsOnlyUsedWhenTheItemAgrees()
    {
        _library.Setup(l => l.GetNewItemId("Channel Xtream Catch-up", typeof(Channel))).Returns(Own);
        NewTask().FindChannelId().Should().Be(Guid.Empty, "the channel is not in the library yet");

        var channel = Add<Channel>(null, Guid.Empty, Own);
        channel.Name = "Renamed by a user";
        NewTask().FindChannelId().Should().Be(Own);

        channel.ChannelId = Guid.NewGuid();
        NewTask().FindChannelId().Should().Be(Guid.Empty);
    }

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public void SwitchedOffInAnyOfTheSettingsMeansOff(bool liveTv, bool catchup, bool show)
    {
        // The task stops on this before it reads the library.
        XtreamCatchupChannel.IsEnabled(new PluginConfiguration
        {
            EnableLiveTv = liveTv,
            EnableCatchup = catchup,
            ShowCatchupInJellyfin = show,
        }).Should().BeFalse();
    }
}
