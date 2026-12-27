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
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// Finds logo servers that never answer. Jellyfin waits 100 seconds for a channel logo, and when
/// that times out it marks the channel as failed. One failed channel is enough for Refresh Guide to
/// keep every channel and program that is no longer there. Any other failure (a 404, a refused
/// connection, an unknown host) is quick and harmless to it, so those servers are left alone.
/// </summary>
public sealed class LogoServerChecker
{
    private const int LogosPerServer = 2;
    private const int ParallelRequests = 16;

    private static readonly TimeSpan ResultLifetime = TimeSpan.FromHours(1);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<LogoServerChecker> _logger;
    private readonly TimeSpan _answerTimeout;
    private readonly object _lock = new();
    private readonly Dictionary<string, (bool Silent, DateTime CheckedAt)> _servers = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Initializes a new instance of the <see cref="LogoServerChecker"/> class.
    /// </summary>
    /// <param name="httpClientFactory">The HTTP client factory.</param>
    /// <param name="logger">The logger instance.</param>
    /// <param name="answerTimeout">How long a server gets to answer. Null for 10 seconds.</param>
    public LogoServerChecker(IHttpClientFactory httpClientFactory, ILogger<LogoServerChecker> logger, TimeSpan? answerTimeout = null)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _answerTimeout = answerTimeout ?? TimeSpan.FromSeconds(10);
    }

    /// <summary>
    /// Asks every server not checked in the last hour for up to two of its logos.
    /// </summary>
    /// <param name="logoUrls">The logos of all channels.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that ends when every server has answered or run out of time.</returns>
    public async Task CheckAsync(IEnumerable<string?> logoUrls, CancellationToken cancellationToken)
    {
        Dictionary<string, List<Uri>> toCheck;
        lock (_lock)
        {
            toCheck = logoUrls
                .Distinct(StringComparer.Ordinal)
                .Select(ParseRemote)
                .OfType<Uri>()
                .GroupBy(ServerOf, StringComparer.OrdinalIgnoreCase)
                .Where(g => !_servers.TryGetValue(g.Key, out var known) || DateTime.UtcNow - known.CheckedAt >= ResultLifetime)
                .ToDictionary(g => g.Key, g => g.Take(LogosPerServer).ToList(), StringComparer.OrdinalIgnoreCase);
        }

        if (toCheck.Count == 0)
        {
            return;
        }

        using var gate = new SemaphoreSlim(ParallelRequests);
        var results = await Task.WhenAll(toCheck.Select(async server =>
        {
            var answers = await Task.WhenAll(server.Value.Select(uri => AnswersAsync(uri, gate, cancellationToken))).ConfigureAwait(false);
            return (Server: server.Key, Silent: !answers.Contains(true));
        })).ConfigureAwait(false);

        lock (_lock)
        {
            foreach (var (server, silent) in results)
            {
                _servers[server] = (silent, DateTime.UtcNow);
            }
        }

        var silentServers = results.Where(r => r.Silent).Select(r => r.Server).ToList();
        if (silentServers.Count > 0)
        {
            _logger.LogWarning(
                "Logo servers that do not answer: {Servers}. Their channels get a placeholder logo, because Jellyfin would wait 100 seconds for each and then keep channels that no longer exist",
                string.Join(", ", silentServers));
        }
    }

    /// <summary>
    /// Whether the last check of this logo's server got no answer.
    /// </summary>
    /// <param name="logoUrl">The logo of a channel.</param>
    /// <returns>False as well when the server was never checked.</returns>
    public bool IsOnSilentServer(string? logoUrl)
    {
        if (ParseRemote(logoUrl) is not { } uri)
        {
            return false;
        }

        lock (_lock)
        {
            return _servers.TryGetValue(ServerOf(uri), out var known) && known.Silent;
        }
    }

    // With the scheme, so the downloadable log hides it like any other URL.
    private static string ServerOf(Uri uri) => uri.GetLeftPart(UriPartial.Authority);

    private static Uri? ParseRemote(string? url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
                ? uri
                : null;

    private async Task<bool> AnswersAsync(Uri uri, SemaphoreSlim gate, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_answerTimeout);
            using var response = await _httpClientFactory.CreateClient()
                .GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Logo server {Server} failed at once", ServerOf(uri));
            return true;
        }
        finally
        {
            gate.Release();
        }
    }
}
