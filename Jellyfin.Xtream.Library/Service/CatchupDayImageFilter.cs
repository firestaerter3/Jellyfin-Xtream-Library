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
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// Strips Jellyfin's auto-generated folder collage (<see cref="ImageType.Primary"/>) from
/// verified Xtream catch-up day folders and sorts day folder lists newest-first (Today at the top)
/// before pagination while keeping unrelated folders, channel logos, and programme thumbnails intact.
/// </summary>
public class CatchupDayImageFilter : IAsyncActionFilter, IAsyncResultFilter
{
    private readonly ILibraryManager _libraryManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="CatchupDayImageFilter"/> class.
    /// </summary>
    /// <param name="libraryManager">The library manager used to verify catch-up item ownership.</param>
    public CatchupDayImageFilter(ILibraryManager libraryManager)
    {
        _libraryManager = libraryManager;
    }

    /// <inheritdoc />
    public Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (Plugin.Instance?.Configuration?.UseSortableCatchupDayNames == true
            && TryGetParentFolderId(context.ActionArguments, out var parentFolderId)
            && IsCatchupChannelFolder(_libraryManager.GetItemById(parentFolderId)))
        {
            ApplyNewestFirstSort(context.ActionArguments);
        }

        return next();
    }

    /// <inheritdoc />
    public Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
    {
        if (context.Result is ObjectResult { Value: QueryResult<BaseItemDto> result }
            && result.Items is not null)
        {
            bool sortUnpaged = Plugin.Instance?.Configuration?.UseSortableCatchupDayNames == true;
            StripDayFolderPrimaryImages(
                result,
                id => id != Guid.Empty && IsCatchupDayFolder(_libraryManager.GetItemById(id)),
                sortUnpaged);
        }

        return next();
    }

    internal static bool IsCatchupDayFolder(BaseItem? item)
        => item is not null
            && item.ChannelId != Guid.Empty
            && CatchupItemId.TryParse(item.ExternalId, out var parsed)
            && parsed.Kind == CatchupItemKind.Day;

    internal static bool IsCatchupChannelFolder(BaseItem? item)
        => item is not null
            && item.ChannelId != Guid.Empty
            && CatchupItemId.TryParse(item.ExternalId, out var parsed)
            && parsed.Kind == CatchupItemKind.Channel;

    internal static void ApplyNewestFirstSort(IDictionary<string, object?> actionArguments)
    {
        if (!actionArguments.TryGetValue("sortBy", out var sortByArg))
        {
            return;
        }

        var existingSortBy = sortByArg as IEnumerable<ItemSortBy>;
        var sortList = existingSortBy?.ToList();
        if (sortList is { Count: > 0 } && !sortList.All(s => s == ItemSortBy.SortName))
        {
            return;
        }

        actionArguments["sortBy"] = new[] { ItemSortBy.SortName };
        if (actionArguments.ContainsKey("sortOrder"))
        {
            actionArguments["sortOrder"] = new[] { SortOrder.Descending };
        }
    }

    internal static void StripDayFolderPrimaryImages(
        QueryResult<BaseItemDto> result,
        Func<Guid, bool> isCatchupDayFolder,
        bool sortUnpagedDayFoldersNewestFirst = true)
    {
        bool allDayFolders = result.Items.Count > 1;
        foreach (var item in result.Items)
        {
            bool isDayFolder = item.IsFolder == true
                && item.Id != Guid.Empty
                && isCatchupDayFolder(item.Id);

            if (!isDayFolder)
            {
                allDayFolders = false;
                continue;
            }

            if (item.ImageTags is not null && item.ImageTags.ContainsKey(ImageType.Primary))
            {
                item.ImageTags.Remove(ImageType.Primary);
                item.PrimaryImageAspectRatio = null;
            }
        }

        // Only sort in memory when the entire list is present; sorting a single page breaks order across pages.
        if (sortUnpagedDayFoldersNewestFirst
            && allDayFolders
            && result.TotalRecordCount == result.Items.Count)
        {
            result.Items = result.Items
                .OrderByDescending(i => i.Name, StringComparer.Ordinal)
                .ToArray();
        }
    }

    private static bool TryGetParentFolderId(IDictionary<string, object?> actionArguments, out Guid parentFolderId)
    {
        foreach (var key in new[] { "parentId", "folderId" })
        {
            if (actionArguments.TryGetValue(key, out var raw)
                && raw is Guid guid
                && guid != Guid.Empty)
            {
                parentFolderId = guid;
                return true;
            }
        }

        parentFolderId = Guid.Empty;
        return false;
    }
}
