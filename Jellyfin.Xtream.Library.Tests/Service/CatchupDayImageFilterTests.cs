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
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Xtream.Library.Service;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

public class CatchupDayImageFilterTests
{
    [Fact]
    public void StripDayFolderPrimaryImages_RemovesOnlyVerifiedCatchupDayFolderCollages()
    {
        var dayFolderId = Guid.NewGuid();
        var dayFolder = new BaseItemDto
        {
            Id = dayFolderId,
            Name = "2026-11-20 (Today, pi)",
            IsFolder = true,
            PrimaryImageAspectRatio = 1.77,
            ImageTags = new Dictionary<ImageType, string> { [ImageType.Primary] = "collage1" },
        };
        var unrelatedDateFolder = new BaseItemDto
        {
            Id = Guid.NewGuid(),
            Name = "2024-06-15 (Wedding)",
            IsFolder = true,
            PrimaryImageAspectRatio = 1.77,
            ImageTags = new Dictionary<ImageType, string> { [ImageType.Primary] = "wedding1" },
        };
        var channelFolder = new BaseItemDto
        {
            Id = Guid.NewGuid(),
            Name = "Markíza HD",
            IsFolder = true,
            ImageTags = new Dictionary<ImageType, string> { [ImageType.Primary] = "logo1" },
        };
        var programme = new BaseItemDto
        {
            Id = Guid.NewGuid(),
            Name = "20.11. 08:40 Utajený šéf I.",
            IsFolder = false,
            ImageTags = new Dictionary<ImageType, string> { [ImageType.Primary] = "thumb1" },
        };

        var result = new QueryResult<BaseItemDto>(new[] { dayFolder, unrelatedDateFolder, channelFolder, programme });
        CatchupDayImageFilter.StripDayFolderPrimaryImages(result, id => id == dayFolderId);

        Assert.False(dayFolder.ImageTags.ContainsKey(ImageType.Primary));
        Assert.Null(dayFolder.PrimaryImageAspectRatio);
        Assert.True(unrelatedDateFolder.ImageTags.ContainsKey(ImageType.Primary));
        Assert.Equal(1.77, unrelatedDateFolder.PrimaryImageAspectRatio);
        Assert.True(channelFolder.ImageTags.ContainsKey(ImageType.Primary));
        Assert.True(programme.ImageTags.ContainsKey(ImageType.Primary));
    }

    [Fact]
    public void StripDayFolderPrimaryImages_UnrelatedDateNamedFoldersRetainImageAndOrder()
    {
        var older = new BaseItemDto
        {
            Id = Guid.NewGuid(),
            Name = "2024-06-15 (Wedding)",
            IsFolder = true,
            ImageTags = new Dictionary<ImageType, string> { [ImageType.Primary] = "img1" },
        };
        var newer = new BaseItemDto
        {
            Id = Guid.NewGuid(),
            Name = "2025-01-01 (New Year)",
            IsFolder = true,
            ImageTags = new Dictionary<ImageType, string> { [ImageType.Primary] = "img2" },
        };

        var result = new QueryResult<BaseItemDto>(new[] { older, newer });
        CatchupDayImageFilter.StripDayFolderPrimaryImages(result, _ => false);

        Assert.True(older.ImageTags.ContainsKey(ImageType.Primary));
        Assert.True(newer.ImageTags.ContainsKey(ImageType.Primary));
        Assert.Equal(
            new[] { "2024-06-15 (Wedding)", "2025-01-01 (New Year)" },
            new[] { result.Items[0].Name, result.Items[1].Name });
    }

    [Fact]
    public void StripDayFolderPrimaryImages_SortsUnpagedDayFoldersNewestFirst()
    {
        var day1 = new BaseItemDto { Id = Guid.NewGuid(), Name = "2026-12-21 (po)", IsFolder = true };
        var day2 = new BaseItemDto { Id = Guid.NewGuid(), Name = "2026-12-25 (pi)", IsFolder = true };
        var today = new BaseItemDto { Id = Guid.NewGuid(), Name = "2026-12-27 (Today, ne)", IsFolder = true };

        var result = new QueryResult<BaseItemDto>(new[] { day1, day2, today });
        CatchupDayImageFilter.StripDayFolderPrimaryImages(result, _ => true);

        Assert.Equal(
            new[] { "2026-12-27 (Today, ne)", "2026-12-25 (pi)", "2026-12-21 (po)" },
            new[] { result.Items[0].Name, result.Items[1].Name, result.Items[2].Name });
    }

    [Fact]
    public void StripDayFolderPrimaryImages_DoesNotReorderPagedResults()
    {
        var day1 = new BaseItemDto { Id = Guid.NewGuid(), Name = "2026-12-24 (št)", IsFolder = true };
        var day2 = new BaseItemDto { Id = Guid.NewGuid(), Name = "2026-12-25 (pi)", IsFolder = true };

        var result = new QueryResult<BaseItemDto>(new[] { day1, day2 })
        {
            TotalRecordCount = 4,
        };
        CatchupDayImageFilter.StripDayFolderPrimaryImages(result, _ => true);

        Assert.Equal(
            new[] { "2026-12-24 (št)", "2026-12-25 (pi)" },
            new[] { result.Items[0].Name, result.Items[1].Name });
    }

    [Fact]
    public void ApplyNewestFirstSort_SetsDescendingSortNameBeforePaging()
    {
        var emptyArgs = new Dictionary<string, object?>
        {
            ["sortBy"] = Array.Empty<ItemSortBy>(),
            ["sortOrder"] = Array.Empty<SortOrder>(),
        };
        CatchupDayImageFilter.ApplyNewestFirstSort(emptyArgs);
        Assert.Equal(new[] { ItemSortBy.SortName }, (ItemSortBy[])emptyArgs["sortBy"]!);
        Assert.Equal(new[] { SortOrder.Descending }, (SortOrder[])emptyArgs["sortOrder"]!);

        var sortNameArgs = new Dictionary<string, object?>
        {
            ["sortBy"] = new[] { ItemSortBy.SortName },
            ["sortOrder"] = new[] { SortOrder.Ascending },
        };
        CatchupDayImageFilter.ApplyNewestFirstSort(sortNameArgs);
        Assert.Equal(new[] { ItemSortBy.SortName }, (ItemSortBy[])sortNameArgs["sortBy"]!);
        Assert.Equal(new[] { SortOrder.Descending }, (SortOrder[])sortNameArgs["sortOrder"]!);

        var explicitOtherArgs = new Dictionary<string, object?>
        {
            ["sortBy"] = new[] { ItemSortBy.DateCreated },
            ["sortOrder"] = new[] { SortOrder.Ascending },
        };
        CatchupDayImageFilter.ApplyNewestFirstSort(explicitOtherArgs);
        Assert.Equal(new[] { ItemSortBy.DateCreated }, (ItemSortBy[])explicitOtherArgs["sortBy"]!);
        Assert.Equal(new[] { SortOrder.Ascending }, (SortOrder[])explicitOtherArgs["sortOrder"]!);
    }

    [Fact]
    public void IsCatchupDayFolder_And_IsCatchupChannelFolder_RequireChannelOwnershipAndValidExternalId()
    {
        var channelId = Guid.NewGuid();
        var dayItem = new Folder
        {
            ChannelId = channelId,
            ExternalId = CatchupItemId.ForDay(0, 42, new DateOnly(2026, 12, 27)),
        };
        var channelItem = new Folder
        {
            ChannelId = channelId,
            ExternalId = CatchupItemId.ForChannel(0, 42),
        };
        var programmeItem = new Folder
        {
            ChannelId = channelId,
            ExternalId = CatchupItemId.ForProgramme(0, 42, 1000, 2000),
        };
        var noChannelOwner = new Folder
        {
            ChannelId = Guid.Empty,
            ExternalId = CatchupItemId.ForDay(0, 42, new DateOnly(2026, 12, 27)),
        };
        var unrelated = new Folder
        {
            ChannelId = channelId,
            ExternalId = "other-plugin|123",
        };

        Assert.True(CatchupDayImageFilter.IsCatchupDayFolder(dayItem));
        Assert.False(CatchupDayImageFilter.IsCatchupChannelFolder(dayItem));

        Assert.True(CatchupDayImageFilter.IsCatchupChannelFolder(channelItem));
        Assert.False(CatchupDayImageFilter.IsCatchupDayFolder(channelItem));

        Assert.False(CatchupDayImageFilter.IsCatchupDayFolder(programmeItem));
        Assert.False(CatchupDayImageFilter.IsCatchupChannelFolder(programmeItem));

        Assert.False(CatchupDayImageFilter.IsCatchupDayFolder(noChannelOwner));
        Assert.False(CatchupDayImageFilter.IsCatchupDayFolder(unrelated));
    }
}
