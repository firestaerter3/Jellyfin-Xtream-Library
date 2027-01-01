// Copyright (C) 2024  Roland Breitschaft

// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

// The clean-up deletes from the library, so most of these are about what has to stay.


// A folder that is opened for the first time gets two requests at once from Moonfin. The second one
// must not be answered before the first has filled the folder.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Jellyfin.Xtream.Library.Service;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Querying;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

[Collection("BaseItemStatics")]
public class CatchupFolderGateTests
{
    private const int Programmes = 5;

    private static readonly Guid Own = Guid.NewGuid();
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(30);

    private readonly FakeJellyfin _jellyfin = new();

    private CatchupFolderGate Gate(TimeSpan? maxWait = null)
        => new(_jellyfin.Object, () => Own, NullLogger.Instance, maxWait ?? Long);

    private static InternalItemsQuery Query(Guid folder, Guid? channel = null)
        => new() { ParentId = folder, ChannelIds = new[] { channel ?? Own } };

    private static Task<QueryResult<BaseItem>> Ask(IChannelManager manager, InternalItemsQuery query, CancellationToken token = default)
        => manager.GetChannelItemsInternal(query, new Progress<double>(), token);

    [Fact]
    public async Task WithoutTheGateTheSecondRequestSeesAnEmptyFolder()
    {
        // The fault itself, so the tests below cannot pass on a fake that does not have it.
        var folder = Guid.NewGuid();

        var first = Ask(_jellyfin.Object, Query(folder));
        var second = await Ask(_jellyfin.Object, Query(folder));
        _jellyfin.FinishFilling(folder);

        second.TotalRecordCount.Should().Be(0);
        (await first).TotalRecordCount.Should().Be(Programmes);
    }

    [Fact]
    public async Task TheSecondRequestWaitsUntilTheFolderIsFilled()
    {
        var folder = Guid.NewGuid();
        var gate = Gate();

        var first = Ask(gate, Query(folder));
        var second = Ask(gate, Query(folder));
        _jellyfin.Calls.Should().Be(1);
        second.IsCompleted.Should().BeFalse();
        _jellyfin.FinishFilling(folder);

        (await first).TotalRecordCount.Should().Be(Programmes);
        (await second).TotalRecordCount.Should().Be(Programmes);
        gate.ActiveFolders.Should().Be(0);
    }

    [Fact]
    public async Task TheTopLevelIsOneFolderWithOrWithoutAParent()
    {
        var gate = Gate();

        var first = Ask(gate, Query(Guid.Empty));
        var second = Ask(gate, Query(Own));
        _jellyfin.Calls.Should().Be(1);
        _jellyfin.FinishFilling(Guid.Empty);
        _jellyfin.FinishFilling(Own);

        await first;
        await second;
        _jellyfin.Calls.Should().Be(2);
    }

    [Fact]
    public async Task AnotherFolderDoesNotWait()
    {
        var slow = Guid.NewGuid();
        var other = Guid.NewGuid();
        var gate = Gate(Timeout.InfiniteTimeSpan);
        _jellyfin.FinishFilling(other);

        // The fake answers a filled folder at once, so nothing here depends on how fast the machine
        // is. A request that has to wait has not reached the fake and never gets there by itself.
        var first = Ask(gate, Query(slow));
        var second = Ask(gate, Query(other));

        _jellyfin.Calls.Should().Be(2);
        second.IsCompleted.Should().BeTrue();
        first.IsCompleted.Should().BeFalse();
        (await second).TotalRecordCount.Should().Be(Programmes);
        _jellyfin.FinishFilling(slow);
        await first;
    }

    [Fact]
    public async Task AnotherChannelIsNotTouched()
    {
        var folder = Guid.NewGuid();
        var channel = Guid.NewGuid();
        var gate = Gate();

        var first = Ask(gate, Query(folder, channel));
        await Ask(gate, Query(folder, channel));

        _jellyfin.Calls.Should().Be(2);
        gate.ActiveFolders.Should().Be(0);
        _jellyfin.FinishFilling(folder);
        await first;
    }

    [Fact]
    public async Task AQueryWithoutAChannelIsPassedOn()
    {
        var folder = Guid.NewGuid();
        var gate = Gate(Timeout.InfiniteTimeSpan);

        // The same folder, held by a request that does name the channel.
        var holder = Ask(gate, Query(folder));
        var without = Ask(gate, new InternalItemsQuery { ParentId = folder });

        _jellyfin.Calls.Should().Be(2);
        without.IsCompleted.Should().BeTrue();
        holder.IsCompleted.Should().BeFalse();
        _jellyfin.FinishFilling(folder);
        await holder;
    }

    [Fact]
    public async Task ARequestMadeWhileFillingTheSameFolderDoesNotWaitForItself()
    {
        var folder = Guid.NewGuid();
        var inner = new Mock<IChannelManager>();
        var gate = new CatchupFolderGate(inner.Object, () => Own, NullLogger.Instance, Timeout.InfiniteTimeSpan);
        int calls = 0;
        bool nestedDone = false;
        inner.Setup(m => m.GetChannelItemsInternal(It.IsAny<InternalItemsQuery>(), It.IsAny<IProgress<double>>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                // Not awaited, so that a wait shows up as a failed assertion and not as a hang.
                if (++calls == 1)
                {
                    nestedDone = Ask(gate, Query(folder)).IsCompleted;
                }

                return Task.FromResult(new QueryResult<BaseItem>());
            });

        await Ask(gate, Query(folder));

        nestedDone.Should().BeTrue();
        calls.Should().Be(2);
        gate.ActiveFolders.Should().Be(0);
    }

    [Fact]
    public async Task WorkStartedWhileFillingWaitsOnceTheFolderIsReleased()
    {
        var folder = Guid.NewGuid();
        var inner = new Mock<IChannelManager>();
        var gate = new CatchupFolderGate(inner.Object, () => Own, NullLogger.Instance, Timeout.InfiniteTimeSpan);
        var release = new TaskCompletionSource<QueryResult<BaseItem>>();
        ExecutionContext? inherited = null;
        int calls = 0;
        inner.Setup(m => m.GetChannelItemsInternal(It.IsAny<InternalItemsQuery>(), It.IsAny<IProgress<double>>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                calls++;
                inherited ??= ExecutionContext.Capture();
                return calls == 2 ? release.Task : Task.FromResult(new QueryResult<BaseItem>());
            });

        await Ask(gate, Query(folder));
        var holder = Ask(gate, Query(folder));
        Task? late = null;
        ExecutionContext.Run(inherited!, _ => late = Ask(gate, Query(folder)), null);

        calls.Should().Be(2);
        late!.IsCompleted.Should().BeFalse();
        release.SetResult(new QueryResult<BaseItem>());
        await holder;
        await late;
        calls.Should().Be(3);
    }

    [Fact]
    public async Task AStuckRequestDoesNotBlockTheFolderForGood()
    {
        var folder = Guid.NewGuid();
        var gate = Gate(TimeSpan.FromMilliseconds(20));

        var stuck = Ask(gate, Query(folder));
        (await Ask(gate, Query(folder))).TotalRecordCount.Should().Be(0);

        _jellyfin.FinishFilling(folder);
        await stuck;
        gate.ActiveFolders.Should().Be(0);
        (await Ask(gate, Query(folder))).TotalRecordCount.Should().Be(Programmes);
    }

    [Fact]
    public async Task AFailedRequestLetsTheNextOneThrough()
    {
        var folder = Guid.NewGuid();
        var inner = new Mock<IChannelManager>();
        inner.SetupSequence(m => m.GetChannelItemsInternal(It.IsAny<InternalItemsQuery>(), It.IsAny<IProgress<double>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("provider"))
            .ReturnsAsync(new QueryResult<BaseItem>());
        var gate = new CatchupFolderGate(inner.Object, () => Own, NullLogger.Instance, Long);

        await FluentActions.Awaiting(() => Ask(gate, Query(folder))).Should().ThrowAsync<InvalidOperationException>();
        await Ask(gate, Query(folder));

        gate.ActiveFolders.Should().Be(0);
    }

    [Fact]
    public async Task ACancelledWaitLeavesTheFolderUsable()
    {
        var folder = Guid.NewGuid();
        var gate = Gate();
        using var cancel = new CancellationTokenSource();

        var first = Ask(gate, Query(folder));
        var waiting = Ask(gate, Query(folder), cancel.Token);
        await cancel.CancelAsync();
        await FluentActions.Awaiting(() => waiting).Should().ThrowAsync<OperationCanceledException>();

        _jellyfin.FinishFilling(folder);
        await first;
        (await Ask(gate, Query(folder))).TotalRecordCount.Should().Be(Programmes);
        gate.ActiveFolders.Should().Be(0);
    }

    [Fact]
    public async Task TheInstallerPutsTheGateInFrontAndTakesItAway()
    {
        var before = BaseItem.ChannelManager;
        try
        {
            BaseItem.ChannelManager = _jellyfin.Object;
            var library = new Mock<ILibraryManager>();
            library.Setup(l => l.GetNewItemId("Channel " + XtreamCatchupChannel.ChannelName, typeof(Channel))).Returns(Own);
            var installer = new CatchupFolderGateInstaller(library.Object, NullLogger<CatchupFolderGateInstaller>.Instance);

            await installer.StartAsync(CancellationToken.None);
            BaseItem.ChannelManager.Should().BeOfType<CatchupFolderGate>();

            var folder = Guid.NewGuid();
            var first = Ask(BaseItem.ChannelManager, Query(folder));
            var second = Ask(BaseItem.ChannelManager, Query(folder));
            _jellyfin.FinishFilling(folder);
            await first;
            (await second).TotalRecordCount.Should().Be(Programmes);

            await installer.StopAsync(CancellationToken.None);
            BaseItem.ChannelManager.Should().BeSameAs(_jellyfin.Object);
        }
        finally
        {
            BaseItem.ChannelManager = before;
        }
    }

    [Fact]
    public async Task AFailedLookupOfTheChannelIdPassesTheRequestOnAndIsTriedAgain()
    {
        var before = BaseItem.ChannelManager;
        try
        {
            BaseItem.ChannelManager = _jellyfin.Object;
            var library = new Mock<ILibraryManager>();
            library.SetupSequence(l => l.GetNewItemId(It.IsAny<string>(), typeof(Channel)))
                .Throws(new InvalidOperationException("not ready"))
                .Returns(Own);
            var installer = new CatchupFolderGateInstaller(library.Object, NullLogger<CatchupFolderGateInstaller>.Instance);
            await installer.StartAsync(CancellationToken.None);

            var otherChannelFolder = Guid.NewGuid();
            _jellyfin.FinishFilling(otherChannelFolder);
            (await Ask(BaseItem.ChannelManager, Query(otherChannelFolder, Guid.NewGuid()))).TotalRecordCount.Should().Be(Programmes);

            // The next lookup works, so the gate does its job again.
            var folder = Guid.NewGuid();
            var first = Ask(BaseItem.ChannelManager, Query(folder));
            var second = Ask(BaseItem.ChannelManager, Query(folder));
            _jellyfin.Calls.Should().Be(2);
            _jellyfin.FinishFilling(folder);
            await first;
            (await second).TotalRecordCount.Should().Be(Programmes);

            await installer.StopAsync(CancellationToken.None);
        }
        finally
        {
            BaseItem.ChannelManager = before;
        }
    }

    [Fact]
    public async Task TheInstallerDoesNothingWithoutAChannelManager()
    {
        var before = BaseItem.ChannelManager;
        try
        {
            BaseItem.ChannelManager = null!;
            var installer = new CatchupFolderGateInstaller(Mock.Of<ILibraryManager>(), NullLogger<CatchupFolderGateInstaller>.Instance);

            await installer.StartAsync(CancellationToken.None);
            BaseItem.ChannelManager.Should().BeNull();
            await installer.StopAsync(CancellationToken.None);
        }
        finally
        {
            BaseItem.ChannelManager = before;
        }
    }

    /// <summary>
    /// Behaves like Jellyfin 12.4's ChannelManager.GetChannelItemsInternal: the first request marks the
    /// folder as cached and fills it after that, the next one only reads what is there.
    /// </summary>
    private sealed class FakeJellyfin
    {
        private readonly Mock<IChannelManager> _mock = new(MockBehavior.Strict);
        private readonly ConcurrentDictionary<Guid, bool> _cached = new();
        private readonly ConcurrentDictionary<Guid, int> _stored = new();
        private readonly ConcurrentDictionary<Guid, TaskCompletionSource> _filling = new();
        private int _calls;

        public FakeJellyfin()
        {
            _mock.Setup(m => m.GetChannelItemsInternal(It.IsAny<InternalItemsQuery>(), It.IsAny<IProgress<double>>(), It.IsAny<CancellationToken>()))
                .Returns((InternalItemsQuery query, IProgress<double> _, CancellationToken _) => AnswerAsync(query));
        }

        public IChannelManager Object => _mock.Object;

        public int Calls => Volatile.Read(ref _calls);

        public void FinishFilling(Guid folder) => Filling(folder).TrySetResult();

        private TaskCompletionSource Filling(Guid folder)
            => _filling.GetOrAdd(folder, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

        private async Task<QueryResult<BaseItem>> AnswerAsync(InternalItemsQuery query)
        {
            Interlocked.Increment(ref _calls);
            var folder = query.ParentId;
            query.ChannelIds = Array.Empty<Guid>();
            if (_cached.TryAdd(folder, true))
            {
                await Filling(folder).Task;
                _stored[folder] = Programmes;
            }

            _stored.TryGetValue(folder, out int count);
            return new QueryResult<BaseItem>(0, count, new List<BaseItem>(Enumerable.Range(0, count).Select(_ => new Video())));
        }
    }
}
