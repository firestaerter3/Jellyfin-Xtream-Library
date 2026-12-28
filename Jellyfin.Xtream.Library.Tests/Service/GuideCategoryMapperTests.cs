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

using System.Linq;
using System.Xml.Linq;
using FluentAssertions;
using Jellyfin.Xtream.Library.Service;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

public class GuideCategoryMapperTests
{
    [Theory]
    [InlineData("Film", "Movie")]
    [InlineData("Film d'action", "Movie")]
    [InlineData("Cinéma", "Movie")]
    [InlineData("Téléfilm", "Movie")]
    [InlineData("Spielfilm", "Movie")]
    [InlineData("Sport", "Sports")]
    [InlineData("Magazine sportif", "Sports")]
    [InlineData("Football", "Sports")]
    [InlineData("Jeunesse", "Kids")]
    [InlineData("Dessin animé", "Kids")]
    [InlineData("Dessins animés", "Kids")]
    [InlineData("Fussball", "Sports")]
    [InlineData("Fußball", "Sports")]
    [InlineData("Dessin-anime", "Kids")]
    [InlineData("Journal", "News")]
    [InlineData("Actualité", "News")]
    [InlineData("News & Current Affairs", "News")]
    public void Classify_KnownCategory(string category, string expected)
    {
        GuideCategoryMapper.Classify([category], isEpisode: false).Should().Equal(expected);
    }

    [Theory]
    [InlineData("Magazine du cinéma")]
    [InlineData("Culture Infos")]
    [InlineData("Transport")]
    [InlineData("Divertissement")]
    [InlineData("Téléfilm pornographique")]
    [InlineData("Film pour adultes")]
    [InlineData("Film per adulti")]
    [InlineData("Película para adultos")]
    [InlineData("Adult movies")]
    [InlineData("Formation pour adultes")]
    [InlineData("  ")]
    public void Classify_AnythingElse_IsLeftAlone(string category)
    {
        GuideCategoryMapper.Classify([category], isEpisode: false).Should().BeEmpty();
    }

    [Fact]
    public void Classify_FilmWithAnEpisodeNumber_IsNotAMovie()
    {
        GuideCategoryMapper.Classify(["Film"], isEpisode: true).Should().BeEmpty();
    }

    [Fact]
    public void Classify_DocumentaryAboutCinema_IsNotAMovie()
    {
        GuideCategoryMapper.Classify(["Cinéma", "Documentaire"], isEpisode: false).Should().BeEmpty();
    }

    [Fact]
    public void AddJellyfinCategories_KeepsTheOriginalAndAddsAfterIt()
    {
        var programme = XElement.Parse("<programme><title>T</title><category lang=\"fr\">Film</category><rating /></programme>");

        GuideCategoryMapper.AddJellyfinCategories(programme);

        programme.Elements("category").Select(c => c.Value).Should().Equal("Film", "Movie");
        programme.Elements().Select(e => e.Name.LocalName).Should().Equal("title", "category", "category", "rating");
    }

    [Fact]
    public void AddJellyfinCategories_UsesTheLanguageOfTheCategoriesNextToIt()
    {
        // Jellyfin keeps the categories of one language, so one marked "en" would be dropped.
        var programme = XElement.Parse("<programme><category lang=\"fr\">Film</category><category lang=\"de\">Spielfilm</category><category>Drama</category></programme>");

        GuideCategoryMapper.AddJellyfinCategories(programme);

        programme.Elements("category").Where(c => c.Value == "Movie").Select(c => c.Attribute("lang")?.Value)
            .Should().Equal("fr", "de", null);
    }

    [Fact]
    public void AddJellyfinCategories_AlreadyThere_AddsNothing()
    {
        var programme = XElement.Parse("<programme><category>movie</category></programme>");

        GuideCategoryMapper.AddJellyfinCategories(programme);

        programme.Elements("category").Should().ContainSingle();
    }

    [Theory]
    [InlineData("|FR| ✪ CINEMA", "Movie")]
    [InlineData("|FR| ✪ CINE POP", "Movie")]
    [InlineData("|FR| ✪ JEUNESSE", "Kids")]
    [InlineData("|FR| ✪ INFOS", "News")]
    [InlineData("|FR| ✪ BEIN SPORT", "Sports")]
    [InlineData("|FR| ✪ EUROSPORT 360", "Sports")]
    [InlineData("UK MOVIES & SERIES", "")]
    [InlineData("XXX CINEMA", "")]
    [InlineData("|FR| ✪ TNT HD", "")]
    [InlineData(null, "")]
    public void ClassifyChannelCategory_ReadsTheProvidersCategoryNames(string? name, string expected)
        => string.Join(',', GuideCategoryMapper.ClassifyChannelCategory(name)).Should().Be(expected);

    [Theory]
    [InlineData("<programme/>", 5400, "Movie")]
    [InlineData("<programme/>", 1500, "")]
    [InlineData("<programme/>", 0, "")]
    [InlineData("<programme><episode-num>1.1.</episode-num></programme>", 5400, "")]
    [InlineData("<programme><category>Magazine</category></programme>", 5400, "Magazine")]
    public void AddChannelCategories_OnlyFillsAProgrammeWithoutOne(string xml, long seconds, string expected)
    {
        var programme = XElement.Parse(xml);

        GuideCategoryMapper.AddChannelCategories(programme, new[] { "Movie" }, seconds);

        string.Join(',', programme.Elements("category").Select(c => c.Value)).Should().Be(expected);
    }
}
