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
using Jellyfin.Xtream.Library.Service;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

public class CatchupDayImageFilterTests
{
    [Fact]
    public void StripDayFolderPrimaryImages_RemovesOnlyDayFolderCollages()
    {
        var dayFolder = new BaseItemDto
        {
            Name = "2026-11-20 (Today, pi)",
            IsFolder = true,
            PrimaryImageAspectRatio = 1.77,
            ImageTags = new Dictionary<ImageType, string> { [ImageType.Primary] = "collage1" },
        };
        var channelFolder = new BaseItemDto
        {
            Name = "Markíza HD",
            IsFolder = true,
            ImageTags = new Dictionary<ImageType, string> { [ImageType.Primary] = "logo1" },
        };
        var programme = new BaseItemDto
        {
            Name = "20.11. 08:40 Utajený šéf I.",
            IsFolder = false,
            ImageTags = new Dictionary<ImageType, string> { [ImageType.Primary] = "thumb1" },
        };

        var result = new QueryResult<BaseItemDto>(new[] { dayFolder, channelFolder, programme });
        CatchupDayImageFilter.StripDayFolderPrimaryImages(result);

        Assert.False(dayFolder.ImageTags.ContainsKey(ImageType.Primary));
        Assert.Null(dayFolder.PrimaryImageAspectRatio);
        Assert.True(channelFolder.ImageTags.ContainsKey(ImageType.Primary));
        Assert.True(programme.ImageTags.ContainsKey(ImageType.Primary));
    }

    [Fact]
    public void StripDayFolderPrimaryImages_SortsAllDayFoldersNewestFirst()
    {
        var day1 = new BaseItemDto { Name = "2026-12-21 (po)", IsFolder = true };
        var day2 = new BaseItemDto { Name = "2026-12-25 (pi)", IsFolder = true };
        var today = new BaseItemDto { Name = "2026-12-27 (Today, ne)", IsFolder = true };

        var result = new QueryResult<BaseItemDto>(new[] { day1, day2, today });
        CatchupDayImageFilter.StripDayFolderPrimaryImages(result);

        Assert.Equal(
            new[] { "2026-12-27 (Today, ne)", "2026-12-25 (pi)", "2026-12-21 (po)" },
            new[] { result.Items[0].Name, result.Items[1].Name, result.Items[2].Name });
    }

    [Fact]
    public void StripDayFolderPrimaryImages_PreservesOrderForMixedItems()
    {
        var day = new BaseItemDto { Name = "2026-12-27 (Today, ne)", IsFolder = true };
        var ch = new BaseItemDto { Name = "Markíza HD", IsFolder = true };
        var prog = new BaseItemDto { Name = "27.12. 18:00 Správy", IsFolder = false };

        var result = new QueryResult<BaseItemDto>(new[] { ch, day, prog });
        CatchupDayImageFilter.StripDayFolderPrimaryImages(result);

        Assert.Equal(
            new[] { "Markíza HD", "2026-12-27 (Today, ne)", "27.12. 18:00 Správy" },
            new[] { result.Items[0].Name, result.Items[1].Name, result.Items[2].Name });
    }
}
