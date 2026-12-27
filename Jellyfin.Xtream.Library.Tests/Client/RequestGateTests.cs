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

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using FluentAssertions;
using Jellyfin.Xtream.Library.Client;
using Microsoft.Extensions.Logging;
using Moq;
using Newtonsoft.Json;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Client;

/// <summary>
/// Request Delay is the gap between requests to a provider, not a pause each worker takes on
/// its own (GitHub #122). Before, ten workers each paused 50 ms after their own response and
/// together sent up to 200 requests a second, which got a reporter's IP blocked.
/// Each test uses its own host because the spacing is shared process-wide, per host.
/// </summary>
public class RequestGateTests
{
    // Timer resolution can shave a little off each wait. The old behaviour started every
    // request within a few milliseconds of each other, so this margin cannot hide it.
    private const double Slack = 10;

    [Fact]
    public async Task ParallelXtreamRequests_StartAtLeastTheDelayApart()
    {
        var host = UniqueHost();
        var starts = new ConcurrentBag<double>();
        var clock = Stopwatch.StartNew();
        var client = XtreamClientRecording(starts, clock, _ => HttpStatusCode.OK);
        client.RequestDelayMs = 50;

        await Task.WhenAll(Enumerable.Range(1, 8).Select(id =>
            client.GetVodInfoAsync(new ConnectionInfo(host, "u", "p"), id, CancellationToken.None)));

        GapsBetween(starts).Should().OnlyContain(gap => gap >= 50 - Slack);
    }

    // The clients are typed HttpClients, so each consumer holds its own instance. Spacing held
    // on the instance would let two of them run side by side at full rate.
    [Fact]
    public async Task TwoClientInstances_ShareTheSpacingForTheSameHost()
    {
        var host = UniqueHost();
        var starts = new ConcurrentBag<double>();
        var clock = Stopwatch.StartNew();
        var first = XtreamClientRecording(starts, clock, _ => HttpStatusCode.OK);
        var second = XtreamClientRecording(starts, clock, _ => HttpStatusCode.OK);
        first.RequestDelayMs = 50;
        second.RequestDelayMs = 50;

        await Task.WhenAll(Enumerable.Range(1, 4).SelectMany(id => new[]
        {
            first.GetVodInfoAsync(new ConnectionInfo(host, "u", "p"), id, CancellationToken.None),
            second.GetVodInfoAsync(new ConnectionInfo(host, "u", "p"), id + 100, CancellationToken.None),
        }));

        GapsBetween(starts).Should().OnlyContain(gap => gap >= 50 - Slack);
    }

    // A full sync holds a queue of thousands of requests. Opening Live TV during one used to compete
    // with every sync worker for each turn, and the client gave up before the channels arrived.
    [Fact]
    public async Task ARunningSync_LetsOtherRequestsGoFirst()
    {
        var host = UniqueHost();
        var order = new ConcurrentQueue<string>();
        var starts = new ConcurrentBag<double>();
        var clock = Stopwatch.StartNew();
        XtreamClient Client(string name) => new(
            new HttpClient(new RecordingHandler(_ =>
            {
                starts.Add(clock.Elapsed.TotalMilliseconds);
                order.Enqueue(name);
                return (HttpStatusCode.OK, "{}");
            })),
            new Mock<ILogger<XtreamClient>>().Object) { RequestDelayMs = 30 };
        var sync = Client("sync");
        sync.YieldsToOthers = true;
        var live = Client("live");
        sync.UpdateUserAgent(null);
        live.UpdateUserAgent(null);
        using var stop = new CancellationTokenSource();
        var info = new ConnectionInfo(host, "u", "p");

        var workers = Enumerable.Range(0, 8).Select(async w =>
        {
            for (int i = 0; i < 1000 && !stop.IsCancellationRequested; i++)
            {
                await sync.GetVodInfoAsync(info, (w * 1000) + i, stop.Token);
            }
        }).ToList();
        while (order.IsEmpty && !workers.Any(w => w.IsFaulted))
        {
            await Task.Delay(5);
        }

        int before = order.Count;
        int served = 0;
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            while (served < 10)
            {
                await live.GetVodInfoAsync(info, served, patience.Token);
                served++;
            }
        }
        catch (OperationCanceledException)
        {
            // Reported below as too few served.
        }

        var during = order.Skip(before).ToList();

        // The sync goes on once nobody else waits.
        int turns = order.Count;
        while (order.Count < turns + 3 && !workers.All(w => w.IsCompleted))
        {
            await Task.Delay(5);
        }

        stop.Cancel();
        try
        {
            await Task.WhenAll(workers);
        }
        catch (OperationCanceledException)
        {
            // The workers were told to stop.
        }

        served.Should().Be(10, "the sync took {0} turns meanwhile", during.Count(o => o == "sync"));

        // Between two requests made one after the other the sync may use the free turn, but never more.
        during.Count(o => o == "sync").Should().BeLessThanOrEqualTo(12);
        GapsBetween(starts).Should().OnlyContain(gap => gap >= 30 - Slack, "going first does not mean going early");
    }

    // A 429 refuses the caller, not one request. Before, only the worker that got it backed off
    // while the others kept sending.
    [Fact]
    public async Task A429_HoldsBackEveryRequestToThatHost()
    {
        var host = UniqueHost();
        var starts = new ConcurrentBag<double>();
        var clock = Stopwatch.StartNew();
        double refusedAt = 0;
        var refused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var client = XtreamClientRecording(starts, clock, _ =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                refusedAt = clock.Elapsed.TotalMilliseconds;
                refused.TrySetResult();
                return HttpStatusCode.TooManyRequests;
            }

            return HttpStatusCode.OK;
        });
        client.RetryDelayMs = 300;

        var refusedCall = client.GetVodInfoAsync(new ConnectionInfo(host, "u", "p"), 6, CancellationToken.None);
        await refused.Task;
        await client.GetVodInfoAsync(new ConnectionInfo(host, "u", "p"), 7, CancellationToken.None);
        await refusedCall;

        starts.Where(s => s > refusedAt).Should().HaveCount(2)
            .And.OnlyContain(s => s >= refusedAt + 300 - Slack, "nothing may reach the provider while it is refusing");
    }

    [Fact]
    public async Task ParallelDispatcharrRequests_StartAtLeastTheDelayApart()
    {
        var host = UniqueHost();
        var starts = new ConcurrentBag<double>();
        var clock = Stopwatch.StartNew();
        var handler = new RecordingHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/api/accounts/token/", StringComparison.Ordinal))
            {
                return (HttpStatusCode.OK, JsonConvert.SerializeObject(new { access = "test-token", refresh = "refresh-token" }));
            }

            starts.Add(clock.Elapsed.TotalMilliseconds);
            return (HttpStatusCode.OK, "[]");
        });
        var client = new DispatcharrClient(new HttpClient(handler), new Mock<ILogger<DispatcharrClient>>().Object);
        client.Configure("admin", "secret");
        client.RequestDelayMs = 50;

        await Task.WhenAll(Enumerable.Range(1, 6).Select(id =>
            client.GetMovieProvidersAsync(host, id, CancellationToken.None)));

        starts.Should().HaveCount(6);
        GapsBetween(starts).Should().OnlyContain(gap => gap >= 50 - Slack);
    }

    // CI caught this one: timers fire late on a loaded machine, and when every waiter wakes at
    // the same moment the gate must still let only one through per gap. The first version
    // reserved start times in advance, and all waiters whose time had passed sent at once
    // (two starts 0.03 ms apart). Here every sleep is held until the "machine" frees up at
    // 300 ms, so all waiters wake together.
    [Fact]
    public async Task WaitersWokenTogetherByLateTimers_StillStartTheDelayApart()
    {
        var host = UniqueHost();
        var starts = new ConcurrentBag<double>();
        var clock = Stopwatch.StartNew();
        var client = XtreamClientRecording(starts, clock, _ => HttpStatusCode.OK);
        client.RequestDelayMs = 50;
        var stalled = Task.Delay(300);
        RequestGate.SleepOverride.Value = async (wait, ct) =>
        {
            await Task.Delay(wait, ct).ConfigureAwait(false);
            await stalled.ConfigureAwait(false);
        };

        try
        {
            await Task.WhenAll(Enumerable.Range(1, 6).Select(id =>
                client.GetVodInfoAsync(new ConnectionInfo(host, "u", "p"), id, CancellationToken.None)));
        }
        finally
        {
            RequestGate.SleepOverride.Value = null;
        }

        GapsBetween(starts).Should().OnlyContain(gap => gap >= 50 - Slack);
    }

    private static string UniqueHost() => $"http://gate-{Guid.NewGuid():N}.test";

    private static IEnumerable<double> GapsBetween(IEnumerable<double> starts)
    {
        var ordered = starts.OrderBy(s => s).ToList();
        return ordered.Zip(ordered.Skip(1), (a, b) => b - a);
    }

    private static XtreamClient XtreamClientRecording(
        ConcurrentBag<double> starts,
        Stopwatch clock,
        Func<HttpRequestMessage, HttpStatusCode> status)
    {
        var handler = new RecordingHandler(request =>
        {
            starts.Add(clock.Elapsed.TotalMilliseconds);
            return (status(request), "{}");
        });
        var client = new XtreamClient(new HttpClient(handler), new Mock<ILogger<XtreamClient>>().Object);
        client.UpdateUserAgent(null);
        return client;
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, (HttpStatusCode Status, string Body)> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var (status, body) = respond(request);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
            });
        }
    }
}
