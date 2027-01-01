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
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Xtream.Library.Service;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Xtream.Library.Api;

/// <summary>
/// The lookup a client calls when the user opens an ended programme in the Live TV guide.
/// </summary>
[ApiController]
[Route("LiveTv/Catchup")]
public class CatchupLookupController : ControllerBase
{
    private readonly CatchupLookup _lookup;

    /// <summary>
    /// Initializes a new instance of the <see cref="CatchupLookupController"/> class.
    /// </summary>
    /// <param name="lookup">The catch-up lookup.</param>
    public CatchupLookupController(CatchupLookup lookup)
    {
        _lookup = lookup;
    }

    /// <summary>
    /// Gets the id of the item that plays a finished guide programme from the provider's archive.
    /// </summary>
    /// <param name="channelId">The Jellyfin id of the guide channel.</param>
    /// <param name="startDate">Start of the airing, ISO 8601.</param>
    /// <param name="endDate">End of the airing, ISO 8601.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>200 with the item id, or 404 with a body when the archive has nothing for it.</returns>
    [HttpGet("Lookup")]
    [Authorize]
    [Produces("application/json")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Lookup(
        [FromQuery] Guid channelId,
        [FromQuery] DateTimeOffset startDate,
        [FromQuery] DateTimeOffset endDate,
        CancellationToken cancellationToken)
    {
        var id = await _lookup.FindAsync(channelId, startDate, endDate, cancellationToken).ConfigureAwait(false);
        if (id == null)
        {
            // A body, so a client can tell this from a server with no such route at all.
            return NotFound(new { Error = "No archive for that airing" });
        }

        return Ok(new { ItemId = id.Value.ToString("N", CultureInfo.InvariantCulture) });
    }
}
