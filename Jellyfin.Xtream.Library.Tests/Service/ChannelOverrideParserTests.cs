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

using FluentAssertions;
using Jellyfin.Xtream.Library.Client.Models;
using Jellyfin.Xtream.Library.Service;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

public class ChannelOverrideParserTests
{
    #region Parse Tests

    [Fact]
    public void Parse_ReturnsEmptyForNull()
    {
        var result = ChannelOverrideParser.Parse(null);

        result.Should().BeEmpty();
    }

    [Fact]
    public void Parse_ReturnsEmptyForWhitespace()
    {
        var result = ChannelOverrideParser.Parse("   ");

        result.Should().BeEmpty();
    }

    [Fact]
    public void Parse_ParsesNameOnly()
    {
        var input = "123=BBC One";

        var result = ChannelOverrideParser.Parse(input);

        result.Should().ContainKey(123);
        result[123].StreamId.Should().Be(123);
        result[123].Name.Should().Be("BBC One");
        result[123].Number.Should().BeNull();
        result[123].LogoUrl.Should().BeNull();
    }

    [Fact]
    public void Parse_ParsesNameAndNumber()
    {
        var input = "456=CNN|2";

        var result = ChannelOverrideParser.Parse(input);

        result.Should().ContainKey(456);
        result[456].StreamId.Should().Be(456);
        result[456].Name.Should().Be("CNN");
        result[456].Number.Should().Be(2);
        result[456].LogoUrl.Should().BeNull();
    }

    [Fact]
    public void Parse_ParsesAllFields()
    {
        var input = "789=Sky News|5|http://example.com/logo.png";

        var result = ChannelOverrideParser.Parse(input);

        result.Should().ContainKey(789);
        result[789].StreamId.Should().Be(789);
        result[789].Name.Should().Be("Sky News");
        result[789].Number.Should().Be(5);
        result[789].LogoUrl.Should().Be("http://example.com/logo.png");
    }

    [Fact]
    public void Parse_ParsesNumberOnly()
    {
        var input = "101=|10|";

        var result = ChannelOverrideParser.Parse(input);

        result.Should().ContainKey(101);
        result[101].StreamId.Should().Be(101);
        result[101].Name.Should().BeNull();
        result[101].Number.Should().Be(10);
        result[101].LogoUrl.Should().BeNull();
    }

    [Fact]
    public void Parse_ParsesMultipleLines()
    {
        var input = "123=BBC One\n456=CNN|2\n789=Sky News|5|http://logo.png";

        var result = ChannelOverrideParser.Parse(input);

        result.Should().HaveCount(3);
        result.Should().ContainKey(123);
        result.Should().ContainKey(456);
        result.Should().ContainKey(789);
    }

    [Fact]
    public void Parse_IgnoresComments()
    {
        var input = "# This is a comment\n123=BBC One";

        var result = ChannelOverrideParser.Parse(input);

        result.Should().HaveCount(1);
        result.Should().ContainKey(123);
    }

    [Fact]
    public void Parse_IgnoresInvalidLines()
    {
        var input = "invalid line\n123=BBC One\n=NoId\nNoEquals";

        var result = ChannelOverrideParser.Parse(input);

        result.Should().HaveCount(1);
        result.Should().ContainKey(123);
    }

    [Fact]
    public void Parse_TrimsWhitespace()
    {
        var input = "  123  =  BBC One  ";

        var result = ChannelOverrideParser.Parse(input);

        result.Should().ContainKey(123);
        result[123].Name.Should().Be("BBC One");
    }

    [Fact]
    public void Parse_HandlesWindowsLineEndings()
    {
        var input = "123=BBC One\r\n456=CNN";

        var result = ChannelOverrideParser.Parse(input);

        result.Should().HaveCount(2);
    }

    [Fact]
    public void Parse_ParsesTagsOnly()
    {
        var input = "987=|||sports,news,live";

        var result = ChannelOverrideParser.Parse(input);

        result.Should().ContainKey(987);
        result[987].Name.Should().BeNull();
        result[987].Number.Should().BeNull();
        result[987].LogoUrl.Should().BeNull();
        result[987].Tags.Should().BeEquivalentTo(new[] { "sports", "news", "live" });
    }

    [Fact]
    public void Parse_ParsesAllFieldsWithTags()
    {
        var input = "555=ESPN|3|http://logo.com/e.png|sports,hd,live";

        var result = ChannelOverrideParser.Parse(input);

        result.Should().ContainKey(555);
        result[555].Name.Should().Be("ESPN");
        result[555].Number.Should().Be(3);
        result[555].LogoUrl.Should().Be("http://logo.com/e.png");
        result[555].Tags.Should().BeEquivalentTo(new[] { "sports", "hd", "live" });
    }

    [Fact]
    public void Parse_TrimsTagWhitespace()
    {
        var input = "111=||| sports , hd , live ";

        var result = ChannelOverrideParser.Parse(input);

        result[111].Tags.Should().BeEquivalentTo(new[] { "sports", "hd", "live" });
    }

    [Fact]
    public void Parse_HandlesEmptyTagField()
    {
        var input = "222=Name|1|logo.png|";

        var result = ChannelOverrideParser.Parse(input);

        result[222].Name.Should().Be("Name");
        result[222].Number.Should().Be(1);
        result[222].LogoUrl.Should().Be("logo.png");
        result[222].Tags.Should().BeNull();
    }

    #endregion

    #region ApplyOverride Tests

    [Fact]
    public void ApplyOverride_DoesNothingForNullChannel()
    {
        var channelOverride = new ChannelOverride { StreamId = 123, Name = "Test" };

        // Should not throw
        ChannelOverrideParser.ApplyOverride(null!, channelOverride);
    }

    [Fact]
    public void ApplyOverride_DoesNothingForNullOverride()
    {
        var channel = new LiveStreamInfo { StreamId = 123, Name = "Original", Num = 1 };

        ChannelOverrideParser.ApplyOverride(channel, null);

        channel.Name.Should().Be("Original");
        channel.Num.Should().Be(1);
    }

    [Fact]
    public void ApplyOverride_AppliesNameOverride()
    {
        var channel = new LiveStreamInfo { StreamId = 123, Name = "Original", Num = 1 };
        var channelOverride = new ChannelOverride { StreamId = 123, Name = "New Name" };

        ChannelOverrideParser.ApplyOverride(channel, channelOverride);

        channel.Name.Should().Be("New Name");
        channel.Num.Should().Be(1); // Unchanged
    }

    [Fact]
    public void ApplyOverride_AppliesNumberOverride()
    {
        var channel = new LiveStreamInfo { StreamId = 123, Name = "Original", Num = 1 };
        var channelOverride = new ChannelOverride { StreamId = 123, Number = 99 };

        ChannelOverrideParser.ApplyOverride(channel, channelOverride);

        channel.Name.Should().Be("Original"); // Unchanged
        channel.Num.Should().Be(99);
    }

    [Fact]
    public void ApplyOverride_AppliesLogoOverride()
    {
        var channel = new LiveStreamInfo { StreamId = 123, Name = "Original", StreamIcon = "old.png" };
        var channelOverride = new ChannelOverride { StreamId = 123, LogoUrl = "new.png" };

        ChannelOverrideParser.ApplyOverride(channel, channelOverride);

        channel.StreamIcon.Should().Be("new.png");
    }

    [Fact]
    public void ApplyOverride_AppliesAllOverrides()
    {
        var channel = new LiveStreamInfo { StreamId = 123, Name = "Original", Num = 1, StreamIcon = "old.png" };
        var channelOverride = new ChannelOverride
        {
            StreamId = 123,
            Name = "New Name",
            Number = 99,
            LogoUrl = "new.png"
        };

        ChannelOverrideParser.ApplyOverride(channel, channelOverride);

        channel.Name.Should().Be("New Name");
        channel.Num.Should().Be(99);
        channel.StreamIcon.Should().Be("new.png");
    }

    [Fact]
    public void ApplyOverride_DoesNotOverrideWithEmptyName()
    {
        var channel = new LiveStreamInfo { StreamId = 123, Name = "Original" };
        var channelOverride = new ChannelOverride { StreamId = 123, Name = "" };

        ChannelOverrideParser.ApplyOverride(channel, channelOverride);

        channel.Name.Should().Be("Original");
    }

    [Fact]
    public void ApplyOverride_AppliesTagOverride()
    {
        var channel = new LiveStreamInfo { StreamId = 123, Name = "News", Num = 1 };
        var channelOverride = new ChannelOverride { StreamId = 123, Tags = new[] { "news", "hd" } };

        ChannelOverrideParser.ApplyOverride(channel, channelOverride);

        channel.Tags.Should().BeEquivalentTo(new[] { "news", "hd" });
    }

    [Fact]
    public void ApplyOverride_ClearsTagsWithEmptyArray()
    {
        var channel = new LiveStreamInfo { StreamId = 123, Name = "News", Tags = new[] { "old" } };
        var channelOverride = new ChannelOverride { StreamId = 123, Tags = Array.Empty<string>() };

        ChannelOverrideParser.ApplyOverride(channel, channelOverride);

        channel.Tags.Should().BeEmpty();
    }

    [Fact]
    public void ApplyOverride_LeavesTagsUnchangedWhenNull()
    {
        var channel = new LiveStreamInfo { StreamId = 123, Name = "News", Tags = new[] { "existing" } };
        var channelOverride = new ChannelOverride { StreamId = 123, Name = "Renamed" };

        ChannelOverrideParser.ApplyOverride(channel, channelOverride);

        channel.Name.Should().Be("Renamed");
        channel.Tags.Should().BeEquivalentTo(new[] { "existing" }); // Unchanged
    }

    #endregion

    [Fact]
    public void Parse_ALineForOneProvider_IsNotAppliedToAnother()
    {
        const string text = "2:5=Second\n7=Everywhere";

        ChannelOverrideParser.Parse(text, providerIndex: 0).Keys.Should().Equal(7);
        ChannelOverrideParser.Parse(text, providerIndex: 1)[5].Name.Should().Be("Second");
        ChannelOverrideParser.Parse(text, providerIndex: 1)[7].Name.Should().Be("Everywhere");
    }

    [Theory]
    [InlineData("2:5=Own\n5=Shared")]
    [InlineData("5=Shared\n2:5=Own")]
    public void Parse_TheLineNamingTheProviderWins_InEitherOrder(string text)
    {
        ChannelOverrideParser.Parse(text, providerIndex: 1)[5].Name.Should().Be("Own");
        ChannelOverrideParser.Parse(text, providerIndex: 0)[5].Name.Should().Be("Shared");
    }

    [Theory]
    [InlineData("x:5=A")]
    [InlineData(":5=A")]
    [InlineData("0:5=A")]
    [InlineData("1:=A")]
    public void Parse_AMalformedProviderNumber_SkipsTheLine(string text)
    {
        ChannelOverrideParser.Parse(text, providerIndex: 0).Should().BeEmpty();
    }
}
