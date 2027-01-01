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
using System.Globalization;
using System.Linq;
using System.Text;
using System.Xml.Linq;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// Adds the category names Jellyfin sorts programmes by.
/// <para>
/// Jellyfin fills the Movies, Sports, Kids and News sections of its Programs tab, and colours the
/// guide, by comparing a programme's categories with a fixed list of English words. A guide in
/// another language says "Film" or "Jeunesse", matches nothing, and leaves those sections empty.
/// The provider's own categories stay; the English one is added after them. A programme without
/// any category goes by the provider category its channel is in.
/// </para>
/// </summary>
internal static class GuideCategoryMapper
{
    internal const string Movie = "Movie";
    internal const string Sports = "Sports";
    internal const string Kids = "Kids";
    internal const string News = "News";

    private const long MinimumFilmSeconds = 3600;

    // Used by French guides for arts and society programmes, not for the news.
    private const string CultureInfos = "culture infos";

    // Only as the first word: "Film d'action" is a film, "Magazine du cinéma" is not.
    private static readonly HashSet<string> _movieWords = new(StringComparer.Ordinal)
    {
        "film", "films", "movie", "movies", "telefilm", "cinema", "spielfilm", "fernsehfilm", "speelfilm", "pelicula", "peliculas",
    };

    // A programme that is also one of these is about films rather than being one.
    private static readonly HashSet<string> _notMovieWords = new(StringComparer.Ordinal)
    {
        "magazine", "mag", "documentaire", "documentary", "doc", "serie", "series", "emission", "dokumentation", "documental",
    };

    // Only next to a film word: "Film pour adultes" is one, "Formation pour adultes" is not.
    private static readonly HashSet<string> _adultFilmWords = new(StringComparer.Ordinal)
    {
        "adult", "adults", "adulte", "adultes", "adulti", "adulto", "adultos", "erwachsene", "erwachsenen", "volwassenen", "xxx",
    };

    private static readonly HashSet<string> _sportsWords = new(StringComparer.Ordinal)
    {
        "sport", "sports", "sportif", "sportive", "sportifs", "sportives", "multisports", "deporte", "deportes",
        "football", "futbol", "fussball", "fußball", "voetbal", "calcio", "rugby", "tennis", "basket", "basketball", "handball",
        "volleyball", "cyclisme", "automobilisme", "motocyclisme", "athletisme", "equitation", "natation", "boxe", "golf",
    };

    private static readonly HashSet<string> _kidsWords = new(StringComparer.Ordinal)
    {
        "jeunesse", "enfant", "enfants", "kids", "children", "childrens", "kinder", "kinderprogramm", "jeugd", "kinderen",
        "infantil", "bambini", "cartoon", "cartoons",
    };

    private static readonly HashSet<string> _newsWords = new(StringComparer.Ordinal)
    {
        "news", "journal", "information", "informations", "info", "infos", "actualite", "actualites",
        "nachrichten", "nieuws", "noticias", "notizie", "telegiornale",
    };

    /// <summary>
    /// Adds the categories Jellyfin recognises to a programme, after its own.
    /// </summary>
    /// <param name="programme">The programme element, changed in place.</param>
    internal static void AddJellyfinCategories(XElement programme)
    {
        var categories = programme.Elements("category").ToList();
        if (categories.Count == 0)
        {
            return;
        }

        // Jellyfin drops the episode number of anything it takes for a film.
        bool isEpisode = programme.Elements("episode-num").Any();
        var names = categories.Select(c => c.Value).ToList();
        var matches = Classify(names, isEpisode);

        // Jellyfin reads the categories of one language only, so the added name has to carry the
        // language of the ones it stands next to. Marked as English it would be ignored.
        foreach (var language in categories.GroupBy(c => c.Attribute("lang")?.Value))
        {
            var last = language.Last();
            foreach (var match in matches)
            {
                if (language.Any(c => string.Equals(c.Value.Trim(), match, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                var added = new XElement("category", match);
                added.SetAttributeValue("lang", language.Key);
                last.AddAfterSelf(added);
                last = added;
            }
        }
    }

    /// <summary>
    /// Works out which of Jellyfin's sections a channel's programmes belong in, from the name of
    /// the provider category the channel is in. Those names carry a country and decoration, such
    /// as "|FR| CINEMA", so a word counts wherever it stands.
    /// </summary>
    /// <param name="channelCategory">The provider category's name.</param>
    /// <returns>The matching section names.</returns>
    internal static IReadOnlyList<string> ClassifyChannelCategory(string? channelCategory)
    {
        var words = Normalize(channelCategory ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Any(w => _adultFilmWords.Contains(w)
            || w.StartsWith("porno", StringComparison.Ordinal)
            || w.StartsWith("eroti", StringComparison.Ordinal)))
        {
            return Array.Empty<string>();
        }

        var result = new List<string>();
        if (words.Any(w => _movieWords.Contains(w) || w == "cine") && !words.Any(_notMovieWords.Contains))
        {
            result.Add(Movie);
        }

        // Eurosport, MySports and the like are one word.
        if (words.Any(w => _sportsWords.Contains(w) || w.Contains("sport", StringComparison.Ordinal)))
        {
            result.Add(Sports);
        }

        if (words.Any(_kidsWords.Contains))
        {
            result.Add(Kids);
        }

        if (words.Any(_newsWords.Contains))
        {
            result.Add(News);
        }

        return result;
    }

    /// <summary>
    /// Picks the sections of a channel that suit one of its programmes. Everything on a film
    /// channel is not a film: an episode, or anything under an hour, is left out of Movies.
    /// </summary>
    /// <param name="channelSections">The channel's sections, from <see cref="ClassifyChannelCategory"/>.</param>
    /// <param name="seconds">How long the programme lasts, 0 when unknown.</param>
    /// <param name="isEpisode">Whether the programme carries an episode number.</param>
    /// <returns>The section names to give the programme.</returns>
    internal static IEnumerable<string> ForProgramme(IReadOnlyList<string> channelSections, long seconds, bool isEpisode)
        => channelSections.Where(s => s != Movie || (seconds >= MinimumFilmSeconds && !isEpisode));

    /// <summary>
    /// Gives a programme without any category the sections of its channel.
    /// </summary>
    /// <param name="programme">The programme element, changed in place.</param>
    /// <param name="channelSections">The channel's sections, from <see cref="ClassifyChannelCategory"/>.</param>
    /// <param name="seconds">How long the programme lasts, 0 when unknown.</param>
    internal static void AddChannelCategories(XElement programme, IReadOnlyList<string> channelSections, long seconds)
    {
        if (programme.Elements("category").Any(c => !string.IsNullOrWhiteSpace(c.Value)))
        {
            return;
        }

        foreach (var section in ForProgramme(channelSections, seconds, programme.Elements("episode-num").Any()))
        {
            programme.Add(new XElement("category", section));
        }
    }

    /// <summary>
    /// Works out which of Jellyfin's sections a programme belongs in.
    /// </summary>
    /// <param name="categories">The programme's own categories.</param>
    /// <param name="isEpisode">Whether the programme carries an episode number.</param>
    /// <returns>The matching section names.</returns>
    internal static IReadOnlyList<string> Classify(IEnumerable<string> categories, bool isEpisode)
    {
        bool movie = false, notMovie = isEpisode, sports = false, kids = false, news = false;
        foreach (var category in categories)
        {
            var name = Normalize(category);
            var words = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0)
            {
                continue;
            }

            // Adult programmes are not put forward in any section.
            if (words.Any(w => w.StartsWith("porno", StringComparison.Ordinal) || w.StartsWith("eroti", StringComparison.Ordinal))
                || (words.Any(_movieWords.Contains) && words.Any(_adultFilmWords.Contains)))
            {
                return Array.Empty<string>();
            }

            movie |= _movieWords.Contains(words[0]);
            notMovie |= _notMovieWords.Contains(words[0]);
            sports |= words.Any(_sportsWords.Contains);
            kids |= words.Any(_kidsWords.Contains) || name.Contains("dessin anime", StringComparison.Ordinal) || name.Contains("dessins animes", StringComparison.Ordinal);
            news |= name != CultureInfos && words.Any(_newsWords.Contains);
        }

        var result = new List<string>();
        if (movie && !notMovie)
        {
            result.Add(Movie);
        }

        if (sports)
        {
            result.Add(Sports);
        }

        if (kids)
        {
            result.Add(Kids);
        }

        if (news)
        {
            result.Add(News);
        }

        return result;
    }

    /// <summary>Lower case, without accents, every other character than a letter or digit a space.</summary>
    private static string Normalize(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var c in value.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            sb.Append(char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : ' ');
        }

        return string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }
}
