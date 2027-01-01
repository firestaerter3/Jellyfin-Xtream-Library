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

using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Xtream.Library.Client;
using Jellyfin.Xtream.Library.Service;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Xtream.Library.Api;

/// <summary>
/// API controller for Live TV M3U and EPG endpoints.
/// </summary>
[ApiController]
[Route("XtreamLibrary")]
public class LiveTvController : ControllerBase
{
    // The last allow-list parsed, with the text it came from. Shared across requests (a
    // controller instance lives for one request); a stale read only means one extra parse.
    private static ParsedAllowList? _parsedAllowList;

    private readonly LiveTvService _liveTvService;
    private readonly IXtreamClient _client;
    private readonly ILogger<LiveTvController> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="LiveTvController"/> class.
    /// </summary>
    /// <param name="liveTvService">The Live TV service.</param>
    /// <param name="client">The Xtream API client.</param>
    /// <param name="logger">The logger instance.</param>
    public LiveTvController(
        LiveTvService liveTvService,
        IXtreamClient client,
        ILogger<LiveTvController> logger)
    {
        _liveTvService = liveTvService;
        _client = client;
        _logger = logger;
    }

    /// <summary>
    /// Gets the M3U playlist for Live TV.
    /// This endpoint does not require authentication as Jellyfin's tuner needs direct access.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The M3U playlist.</returns>
    [HttpGet("LiveTv.m3u")]
    [AllowAnonymous]
    [Produces("audio/x-mpegurl")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> GetM3UPlaylist(CancellationToken cancellationToken)
    {
        var config = Plugin.Instance.Configuration;

        if (!IsCallerAllowed(config))
        {
            return NotPublished();
        }

        if (!config.PublishLiveTvPlaylists)
        {
            // Same answer as a route that does not exist. Debug only: this is what an anonymous
            // probe gets, and logging each one louder would let anyone fill the log.
            _logger.LogDebug("{Path} requested but Publish Playlists is off", Request?.Path.Value);
            return NotPublished();
        }

        if (!config.EnableLiveTv)
        {
            return PlainError(StatusCodes.Status400BadRequest, "Live TV is not enabled in plugin settings.");
        }

        if (!HasAnyProviderCredentials(config))
        {
            return PlainError(StatusCodes.Status400BadRequest, "Provider credentials not configured.");
        }

        try
        {
            var m3u = await _liveTvService.GetM3UPlaylistAsync(cancellationToken).ConfigureAwait(false);
            Response.Headers.CacheControl = "no-store";
            return Content(m3u, "audio/x-mpegurl");
        }
        catch (System.Exception ex)
        {
            _logger.LogError(ex, "Failed to generate M3U playlist");
            return PlainError(StatusCodes.Status503ServiceUnavailable, "Failed to generate M3U playlist.");
        }
    }

    /// <summary>
    /// Gets the XMLTV EPG for Live TV.
    /// This endpoint does not require authentication as Jellyfin's guide data provider needs direct access.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The XMLTV EPG.</returns>
    [HttpGet("Epg.xml")]
    [AllowAnonymous]
    [Produces("application/xml")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> GetEpgXml(CancellationToken cancellationToken)
    {
        var config = Plugin.Instance.Configuration;

        if (!IsCallerAllowed(config))
        {
            return NotPublished();
        }

        if (!config.EnableLiveTv)
        {
            return PlainError(StatusCodes.Status400BadRequest, "Live TV is not enabled in plugin settings.");
        }

        if (!config.EnableEpg)
        {
            return PlainError(StatusCodes.Status400BadRequest, "EPG is not enabled in plugin settings.");
        }

        if (!HasAnyProviderCredentials(config))
        {
            return PlainError(StatusCodes.Status400BadRequest, "Provider credentials not configured.");
        }

        try
        {
            var epg = await _liveTvService.GetXmltvEpgAsync(cancellationToken).ConfigureAwait(false);
            return Content(epg, "application/xml");
        }
        catch (System.Exception ex)
        {
            _logger.LogError(ex, "Failed to generate XMLTV EPG");
            return PlainError(StatusCodes.Status503ServiceUnavailable, "Failed to generate EPG.");
        }
    }

    /// <summary>
    /// Gets the M3U playlist for catch-up enabled channels only.
    /// This endpoint does not require authentication as Jellyfin's tuner needs direct access.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The catch-up M3U playlist.</returns>
    [HttpGet("Catchup.m3u")]
    [AllowAnonymous]
    [Produces("audio/x-mpegurl")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> GetCatchupM3UPlaylist(CancellationToken cancellationToken)
    {
        var config = Plugin.Instance.Configuration;

        if (!IsCallerAllowed(config))
        {
            return NotPublished();
        }

        if (!config.PublishLiveTvPlaylists)
        {
            // Same answer as a route that does not exist. Debug only: this is what an anonymous
            // probe gets, and logging each one louder would let anyone fill the log.
            _logger.LogDebug("{Path} requested but Publish Playlists is off", Request?.Path.Value);
            return NotPublished();
        }

        if (!config.EnableLiveTv)
        {
            return PlainError(StatusCodes.Status400BadRequest, "Live TV is not enabled in plugin settings.");
        }

        if (!config.EnableCatchup)
        {
            return PlainError(StatusCodes.Status400BadRequest, "Catch-up is not enabled in plugin settings.");
        }

        if (!HasAnyProviderCredentials(config))
        {
            return PlainError(StatusCodes.Status400BadRequest, "Provider credentials not configured.");
        }

        try
        {
            var m3u = await _liveTvService.GetCatchupM3UPlaylistAsync(cancellationToken).ConfigureAwait(false);
            Response.Headers.CacheControl = "no-store";
            return Content(m3u, "audio/x-mpegurl");
        }
        catch (System.Exception ex)
        {
            _logger.LogError(ex, "Failed to generate Catchup M3U playlist");
            return PlainError(StatusCodes.Status503ServiceUnavailable, "Failed to generate Catchup M3U playlist.");
        }
    }

    /// <summary>
    /// Gets all Live TV categories from the provider.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>List of Live TV categories.</returns>
    [HttpGet("Categories/Live")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<IEnumerable<CategoryDto>>> GetLiveCategories(CancellationToken cancellationToken)
    {
        var config = Plugin.Instance.Configuration;
        if (!HasProviderCredentials(config))
        {
            return BadRequest("Provider credentials not configured.");
        }

        try
        {
            var connectionInfo = Plugin.Instance.GetCreds(0);
            var categories = await _client.GetLiveCategoryAsync(connectionInfo, cancellationToken).ConfigureAwait(false);

            var result = categories.Select(c => new CategoryDto
            {
                CategoryId = c.CategoryId,
                CategoryName = c.CategoryName,
            }).OrderBy(c => c.CategoryName);

            return Ok(result);
        }
        catch (System.Exception ex)
        {
            _logger.LogError(ex, "Failed to fetch Live TV categories");
            return BadRequest($"Failed to fetch categories: {ex.Message}");
        }
    }

    /// <summary>
    /// Gets all Live TV channels for a given category.
    /// </summary>
    /// <param name="categoryId">The Live TV category ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>List of channels in the category.</returns>
    [HttpGet("Channels/Live")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<IEnumerable<LiveChannelDto>>> GetLiveChannels(
        [FromQuery] int categoryId,
        CancellationToken cancellationToken)
    {
        var config = Plugin.Instance.Configuration;
        if (!HasProviderCredentials(config))
        {
            return BadRequest("Provider credentials not configured.");
        }

        try
        {
            var connectionInfo = Plugin.Instance.GetCreds(0);
            var channels = await _client.GetLiveStreamsByCategoryAsync(connectionInfo, categoryId, cancellationToken).ConfigureAwait(false);

            var result = channels.Select(c => new LiveChannelDto
            {
                StreamId = c.StreamId,
                Name = c.Name,
                Num = c.Num,
                EpgChannelId = c.EpgChannelId,
                StreamIcon = c.StreamIcon,
            }).OrderBy(c => c.Num).ThenBy(c => c.Name);

            return Ok(result);
        }
        catch (System.Exception ex)
        {
            _logger.LogError(ex, "Failed to fetch Live TV channels for category {CategoryId}", categoryId);
            return BadRequest($"Failed to fetch channels: {ex.Message}");
        }
    }

    /// <summary>
    /// Invalidates the Live TV cache (M3U and EPG).
    /// </summary>
    /// <returns>Success status.</returns>
    [HttpPost("LiveTv/RefreshCache")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult RefreshCache()
    {
        _liveTvService.InvalidateCache();
        _logger.LogInformation("Live TV cache refreshed via API");
        return Ok(new { Success = true, Message = "Live TV cache invalidated." });
    }

    /// <summary>
    /// Serves the local logo file configured for a channel via Channel Overrides (issue #53).
    /// Only paths that an administrator configured server-side are served; the request carries
    /// only the stream ID, so there is no path-traversal surface.
    /// </summary>
    /// <param name="streamId">The channel stream ID.</param>
    /// <param name="provider">One-based number of the channel's provider.</param>
    /// <returns>The image file, or 404 if there is no local-path override logo for the channel.</returns>
    [HttpGet("ChannelLogo/{streamId:int}")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult GetChannelLogo([FromRoute] int streamId, [FromQuery] int provider = 1)
    {
        var config = Plugin.Instance?.Configuration;
        if (config == null || !IsCallerAllowed(config))
        {
            return NotFound();
        }

        var overrides = ChannelOverrideParser.Parse(config.ChannelOverrides, provider - 1);
        if (!overrides.TryGetValue(streamId, out var channelOverride)
            || string.IsNullOrEmpty(channelOverride.LogoUrl)
            || !ChannelLogoResolver.IsLocalPath(channelOverride.LogoUrl))
        {
            return NotFound();
        }

        var path = channelOverride.LogoUrl;

        // file:// scheme support — convert to a filesystem path.
        if (path.StartsWith("file://", System.StringComparison.OrdinalIgnoreCase)
            && System.Uri.TryCreate(path, System.UriKind.Absolute, out var fileUri))
        {
            path = fileUri.LocalPath;
        }

        if (!System.IO.Path.IsPathRooted(path) || !System.IO.File.Exists(path))
        {
            _logger.LogWarning("Channel logo file not found for stream {StreamId}: {Path}", streamId, path);
            return NotFound();
        }

        // Anonymous endpoint: it hands out pictures only, whatever path the setting holds.
        var contentType = GetImageContentType(path);
        if (contentType == null)
        {
            _logger.LogWarning("Channel logo for stream {StreamId} is not an image file: {Path}", streamId, path);
            return NotFound();
        }

        return PhysicalFile(path, contentType);
    }

    private static string? GetImageContentType(string path)
    {
        var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".bmp" => "image/bmp",
            ".svg" => "image/svg+xml",
            ".avif" => "image/avif",
            ".ico" => "image/x-icon",
            _ => null,
        };
    }

    /// <summary>
    /// Checks the caller's remote IP against <see cref="PluginConfiguration.LiveTvEndpointAllowedIps"/>
    /// (issue #109). A genuinely empty/unset allow-list means the endpoint stays open,
    /// matching behaviour before this setting existed. A non-blank setting that fails to
    /// parse into any valid IP/CIDR entry (a typo) fails closed instead: that case is
    /// indistinguishable from "unset" once parsed, so it has to be handled here, before
    /// parsing, using the raw setting text rather than treating an empty parsed list as
    /// an open pass either way. Relies on <see cref="HttpContext.Connection"/>'s resolved
    /// remote address rather than reading forwarded headers itself, so it reflects
    /// whatever trusted-proxy configuration the Jellyfin server admin already has in place
    /// under Dashboard &gt; Networking.
    /// </summary>
    /// <param name="config">The current plugin configuration.</param>
    /// <returns>True if the request should be served.</returns>
    private bool IsCallerAllowed(PluginConfiguration config)
    {
        var rawAllowList = config.LiveTvEndpointAllowedIps;

        // Blank, or only '#' comments: no restriction. Commenting every line out is the obvious
        // way to switch a list off, and it must not lock everyone out.
        if (!IpAllowListParser.HasEntries(rawAllowList))
        {
            return true;
        }

        // Parsed once per distinct setting, not on every request: a guide refresh fetches a
        // channel logo per overridden channel.
        var cached = _parsedAllowList;
        if (cached == null || !string.Equals(cached.Raw, rawAllowList, System.StringComparison.Ordinal))
        {
            cached = new ParsedAllowList(rawAllowList, IpAllowListParser.Parse(rawAllowList));
            _parsedAllowList = cached;
            if (cached.Networks.Count == 0)
            {
                // Entries were written but none parsed, almost certainly a typo. Deny everyone
                // rather than falling back to open, which would defeat the restriction the
                // operator intended. Logged once per setting value, not per request.
                _logger.LogWarning(
                    "LiveTvEndpointAllowedIps is set but contains no valid IP/CIDR entries, denying all Live TV endpoint requests until this is corrected");
            }
        }

        if (cached.Networks.Count == 0)
        {
            return false;
        }

        // HttpContext is null when a controller action is invoked directly, outside the
        // ASP.NET Core pipeline (this project's own controller tests do exactly that).
        // IpAllowListParser.IsAllowed treats a null address as "unknown caller" and denies it.
        var remoteIp = HttpContext?.Connection?.RemoteIpAddress;
        var allowed = IpAllowListParser.IsAllowed(remoteIp, cached.Networks);

        if (!allowed)
        {
            // Debug, not Warning: an anonymous caller decides how often this happens, and a
            // louder level would let anyone fill the log. Logged in the form it is matched in,
            // so the address can be copied into the list as it stands.
            _logger.LogDebug(
                "Rejected Live TV endpoint request from {RemoteIp}, does not match the configured allow-list",
                remoteIp == null ? null : IpAllowListParser.Canonical(remoteIp));
        }

        return allowed;
    }

    // The category and channel pickers ask the first provider, so it is the one that has to be set up.
    private static bool HasProviderCredentials(PluginConfiguration config)
        => HasCredentials(config.Providers.FirstOrDefault());

    // The playlists and the guide cover every provider: a blank first one must not hide the others.
    private static bool HasAnyProviderCredentials(PluginConfiguration config)
        => config.Providers.Any(HasCredentials);

    private static bool HasCredentials(ProviderConfig? provider)
        => provider is not null
            && !string.IsNullOrEmpty(provider.BaseUrl)
            && !string.IsNullOrEmpty(provider.Username);

    // The same answer as a route that does not exist: an empty 404. NotFound() is not that on
    // an [ApiController]: it becomes a ProblemDetails object, which the [Produces] filter on
    // these endpoints then turns into an empty 406, telling a prober the endpoint is there.
    private static ContentResult NotPublished()
    {
        return new ContentResult { StatusCode = StatusCodes.Status404NotFound };
    }

    // The playlist and guide endpoints carry [Produces("audio/x-mpegurl")] or
    // [Produces("application/xml")]. That filter applies to any ObjectResult, so an error object
    // returned from them has no formatter that can write it and ASP.NET answers an empty 406
    // instead. A ContentResult is not affected, so the status and the message reach the caller.
    private static ContentResult PlainError(int statusCode, string message)
    {
        return new ContentResult
        {
            StatusCode = statusCode,
            Content = message,
            ContentType = "text/plain; charset=utf-8",
        };
    }

    private sealed record ParsedAllowList(string Raw, IReadOnlyList<System.Net.IPNetwork> Networks);
}

/// <summary>
/// Data transfer object for a Live TV channel.
/// </summary>
public class LiveChannelDto
{
    /// <summary>Gets or sets the upstream stream ID.</summary>
    public int StreamId { get; set; }

    /// <summary>Gets or sets the channel name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the channel number from the provider.</summary>
    public int Num { get; set; }

    /// <summary>Gets or sets the EPG channel identifier.</summary>
    public string EpgChannelId { get; set; } = string.Empty;

    /// <summary>Gets or sets the channel logo URL.</summary>
    public string StreamIcon { get; set; } = string.Empty;
}
