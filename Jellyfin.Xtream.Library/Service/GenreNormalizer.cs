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

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// Decides which genres go into a movie or series NFO.
/// <para>
/// Providers send the genre field as free text in whatever language the source used, so one
/// library ends up with Comedy, Komödie and Comédie side by side. With a genre language set,
/// every name the built-in table knows is replaced by the name TMDb uses for that genre in that
/// language, so items described in the provider's text and items Jellyfin fetches from TMDb end
/// up with the same names. Names the table does not know are kept as the provider wrote them;
/// custom mappings can rename or drop those.
/// </para>
/// <para>
/// Matching ignores letter case, accents, spaces and punctuation: "Sci-Fi", "sci fi" and "SciFi"
/// are the same name. The provider's text is split on commas, and each field between commas on
/// slashes: Jellyfin splits a genre element of an NFO on slashes too, so "Comedy / Drama" shows up
/// there as two genres and no genre name can hold a slash. It is not split on anything else,
/// because several genre names contain spaces or dashes ("Science Fiction", "TV Movie").
/// </para>
/// </summary>
public sealed class GenreNormalizer
{
    private static readonly GenreEntry[] Table =
    {
        // TMDb movie genres. The first two names are TMDb's own in English and in Dutch; the others
        // are the same genre in other languages, or another name providers commonly use for it.
        new("Action", "Actie", "Action", "Actie", "Acción", "Azione", "Ação", "Aksiyon", "Δράση", "Akcja", "Akció"),
        new("Adventure", "Avontuur", "Abenteuer", "Aventure", "Aventura", "Avventura", "Macera", "Περιπέτεια", "Äventyr", "Przygodowy"),
        new("Animation", "Animatie", "Animación", "Animazione", "Animação", "Animasyon", "Κινούμενα Σχέδια", "Animerat", "Animacja", "Zeichentrick"),
        new("Comedy", "Komedie", "Komödie", "Comédie", "Comedia", "Commedia", "Comédia", "Komedi", "Κωμωδία", "Komedia"),
        new("Crime", "Misdaad", "Krimi", "Crimen", "Crimine", "Suç", "Έγκλημα", "Kriminal", "Kryminał"),
        new("Documentary", "Documentaire", "Dokumentarfilm", "Dokumentation", "Documental", "Documentario", "Documentário", "Belgesel", "Ντοκιμαντέρ", "Dokumentär", "Dokumentalny", "Docu", "Docuseries", "Documentaries"),
        new("Drama", "Drama", "Drame", "Dramma", "Dram", "Δράμα", "Dramat"),
        new("Family", "Familie", "Familial", "Familia", "Famiglia", "Família", "Aile", "Οικογενειακή", "Familj", "Familijny"),
        new("Fantasy", "Fantasie", "Fantastique", "Fantasía", "Fantasia", "Fantastik", "Φαντασίας", "Fantazja"),
        new("History", "Historisch", "Historie", "Histoire", "Historia", "Storia", "História", "Tarih", "Ιστορική", "Historyczny"),
        new("Horror", "Horror", "Horreur", "Terror", "Korku", "Τρόμου", "Skräck"),
        new("Music", "Muziek", "Musik", "Musique", "Música", "Musica", "Müzik", "Μουσική", "Muzyczny", "Concert", "Concerts"),
        new("Mystery", "Mysterie", "Mystère", "Misterio", "Mistero", "Mistério", "Gizem", "Μυστηρίου", "Mysterium", "Tajemnica"),
        new("Romance", "Romantiek", "Liebesfilm", "Romantico", "Romântico", "Romantik", "Ρομαντική", "Romans"),
        new("Science Fiction", "Sciencefiction", "Science-Fiction", "Ciencia ficción", "Fantascienza", "Ficção científica", "Bilim-Kurgu", "Επιστημονική Φαντασία", "Sci-Fi"),
        new("TV Movie", "TV Film", "Téléfilm", "Película de TV", "Film TV", "Cinema TV", "TV Filmi", "Τηλεταινία", "Fernsehfilm"),
        new("Thriller", "Thriller", "Suspense", "Gerilim", "Θρίλερ"),
        new("War", "Oorlog", "Kriegsfilm", "Krieg", "Guerre", "Bélica", "Guerra", "Savaş", "Πολεμική", "Krig", "Wojenny"),
        new("Western", "Western", "Vestern", "Γουέστερν"),

        // TMDb TV genres. TMDb keeps several of these in English in Dutch too.
        new("Action & Adventure", "Action & Adventure", "Action and Adventure", "Action & Abenteuer", "Action & Aventure", "Aksiyon & Macera"),
        new("Sci-Fi & Fantasy", "Sci-Fi & Fantasy", "Science Fiction & Fantasy", "Science-Fiction & Fantastique", "Bilim Kurgu & Fantazi", "Επ. Φαντασία - Φαντασίας"),
        new("War & Politics", "War & Politics", "Krieg & Politik", "Guerre & Politique", "Savaş & Politik"),
        new("Kids", "Kids", "Children", "Kinder", "Enfants", "Infantil", "Bambini", "Çocuk", "Παιδικά", "Barn"),
        new("News", "News", "Nieuws", "Nachrichten", "Actualités", "Noticias", "Notizie", "Notícias", "Haber", "Ειδήσεις", "Nyheter"),
        new("Reality", "Reality", "Reality TV", "Reality Show", "Téléréalité", "Reality-Show"),
        new("Soap", "Soap", "Soap Opera", "Seifenoper", "Telenovela", "Pembe Dizi", "Σαπουνόπερα"),
        new("Talk", "Talk", "Talk Show", "Talkshow"),

        // Not TMDb genres, but common in provider data and one genre each.
        new("Sport", "Sport", "Sports", "Deportes", "Esporte", "Esportes", "Desporto", "Spor", "Αθλητικά"),
        new("Game Show", "Spelshow", "Gameshow", "Quiz", "Quiz Show", "Spielshow", "Jeu télévisé", "Concurso"),
    };

    private static readonly string[] Languages = { "en", "nl" };

    private static readonly Dictionary<string, GenreEntry> Aliases = BuildAliases();

    private readonly string? _language;
    private readonly Dictionary<string, string[]> _custom;

    private GenreNormalizer(string? language, Dictionary<string, string[]> custom, bool omitWhenTmdbIdKnown)
    {
        _language = language;
        _custom = custom;
        OmitWhenTmdbIdKnown = omitWhenTmdbIdKnown;
    }

    /// <summary>
    /// Gets the genre languages the built-in table has names for.
    /// </summary>
    public static IReadOnlyList<string> SupportedLanguages => Languages;

    /// <summary>
    /// Gets a value indicating whether an NFO for an item with a TMDb id gets no genres at all,
    /// so Jellyfin's metadata providers fill them in.
    /// </summary>
    public bool OmitWhenTmdbIdKnown { get; }

    /// <summary>
    /// Builds the normalizer from the plugin settings.
    /// </summary>
    /// <param name="config">Plugin configuration.</param>
    /// <returns>Null when every genre setting is off, so NFOs are written exactly as before.</returns>
    public static GenreNormalizer? FromConfiguration(PluginConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return Create(config.GenreLanguage, config.GenreMappings, config.OmitGenresWhenTmdbIdKnown);
    }

    /// <summary>
    /// Builds a normalizer.
    /// </summary>
    /// <param name="language">Genre language ("en", "nl", also "nl-NL"); empty or unknown turns the table off.</param>
    /// <param name="customMappings">Custom mappings, one <c>name=target</c> per line.</param>
    /// <param name="omitWhenTmdbIdKnown">Whether to leave genres out when the item has a TMDb id.</param>
    /// <returns>Null when nothing is turned on.</returns>
    public static GenreNormalizer? Create(string? language, string? customMappings, bool omitWhenTmdbIdKnown)
    {
        string? lang = ResolveLanguage(language);
        var custom = ParseCustomMappings(customMappings);
        if (lang is null && custom.Count == 0 && !omitWhenTmdbIdKnown)
        {
            return null;
        }

        CanonicalTargets(custom, lang);

        return new GenreNormalizer(lang, custom, omitWhenTmdbIdKnown);
    }

    /// <summary>
    /// Returns the language code the table uses for a setting value, or null when it has none.
    /// </summary>
    /// <param name="language">The setting value.</param>
    /// <returns>"en", "nl", or null.</returns>
    public static string? ResolveLanguage(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
        {
            return null;
        }

        string code = language.Trim();
        int dash = code.AsSpan().IndexOfAny('-', '_');
        if (dash > 0)
        {
            code = code[..dash];
        }

        code = code.ToLowerInvariant();
        return Array.IndexOf(Languages, code) >= 0 ? code : null;
    }

    /// <summary>
    /// The genres to write for an item.
    /// </summary>
    /// <param name="genre">Comma-separated genre text from the provider.</param>
    /// <param name="tmdbId">The TMDb id the NFO gets, if any.</param>
    /// <returns>Genre names in the provider's order, without duplicates.</returns>
    public IReadOnlyList<string> GenresFor(string? genre, int? tmdbId)
    {
        // The same rule the sync uses for a provider id: 0 and below mean "no id", and Jellyfin
        // cannot look anything up with them, so the provider's genres are kept.
        if (OmitWhenTmdbIdKnown && tmdbId.HasValue && StrmSyncService.IsUsableMetadataId(tmdbId.Value))
        {
            return Array.Empty<string>();
        }

        return Normalize(genre);
    }

    /// <summary>
    /// Maps a genre text, separated by commas or slashes, to genre names.
    /// </summary>
    /// <param name="genre">Genre text from the provider.</param>
    /// <returns>Genre names in the provider's order, without duplicates and without slashes.</returns>
    public IReadOnlyList<string> Normalize(string? genre)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(genre))
        {
            return result;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in genre.Split(','))
        {
            string value = part.Trim();
            if (value.Length == 0)
            {
                continue;
            }

            foreach (var name in MapField(value))
            {
                if (seen.Add(MatchKey(name)))
                {
                    result.Add(name);
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Splits the text of one genre element the way Jellyfin's NFO reader does (BaseNfoParser): on
    /// slashes only, each part trimmed, empty parts left out.
    /// </summary>
    /// <param name="field">The text of one genre element, or one field of the provider's text.</param>
    /// <returns>The parts, in order.</returns>
    internal static IEnumerable<string> SplitOnSlashes(string field)
        => field.Split('/').Select(p => p.Trim()).Where(p => p.Length > 0);

    /// <summary>
    /// Reduces a genre name to the form used for matching: lower case, accents removed, only
    /// letters and digits.
    /// </summary>
    /// <param name="value">Genre name.</param>
    /// <returns>The folded name; empty when it holds no letters or digits.</returns>
    internal static string Fold(string value)
    {
        string decomposed = value.Normalize(NormalizationForm.FormKD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (char c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark || !char.IsLetterOrDigit(c))
            {
                continue;
            }

            char lower = char.ToLowerInvariant(c);

            // Greek final sigma, so a word folds the same in any position.
            sb.Append(lower == 'ς' ? 'σ' : lower);
        }

        return sb.ToString();
    }

    /// <summary>
    /// The key a name is matched and deduplicated on: <see cref="Fold"/>, or for a name with no
    /// letters or digits at all (a symbol or emoji) the trimmed name itself, so such a name is kept
    /// and can be mapped rather than being lost. Slashes count: the key of "Comedy / Drama" is the
    /// keys of its parts with a slash between them, so it never equals that of a single name such
    /// as "Comedy Drama".
    /// </summary>
    /// <param name="value">Genre name, or a field with several separated by slashes.</param>
    /// <returns>The key; empty only when there is no name in it.</returns>
    internal static string MatchKey(string value)
    {
        if (value.Contains('/', StringComparison.Ordinal))
        {
            return string.Join('/', SplitOnSlashes(value).Select(MatchKey));
        }

        string folded = Fold(value);
        return folded.Length > 0 ? folded : value.Trim().ToLowerInvariant();
    }

    /// <summary>
    /// Parses custom mappings: one <c>name=target</c> per line. The target may list several genres
    /// separated by commas or slashes, and an empty target drops the name. A name with slashes
    /// stands for a whole field (see <see cref="MapField"/>). Lines without <c>=</c> and lines
    /// starting with <c>#</c> are ignored. A later line for the same name wins.
    /// </summary>
    /// <param name="text">The setting text.</param>
    /// <returns>Folded name to target genres.</returns>
    internal static Dictionary<string, string[]> ParseCustomMappings(string? text)
    {
        var map = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(text))
        {
            return map;
        }

        foreach (var rawLine in text.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            int eq = line.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0)
            {
                continue;
            }

            string key = MatchKey(line[..eq]);
            if (key.Length == 0)
            {
                continue;
            }

            map[key] = line[(eq + 1)..]
                .Split(',')
                .SelectMany(SplitOnSlashes)
                .ToArray();
        }

        return map;
    }

    /// <summary>
    /// Puts custom targets in their final form, so the result maps to itself and the sync and a
    /// later rewrite write the same genres:
    /// <list type="bullet">
    /// <item>A name mapped to itself and nothing else (<c>Comedy=Comedy</c>) is kept, written as
    /// that mapping spells it. Only such a name is kept: <c>Comedy=Cabaret</c> renames the word,
    /// it does not keep it.</item>
    /// <item>Any other target the table knows is written the way that genre is written: under the
    /// table's name for the language ("Comedy" writes "Komedie" in Dutch), or, when that name has
    /// a custom mapping of its own, as that mapping (with <c>Komedie=Cabaret</c>, "Comedy" writes
    /// "Cabaret"). In the mapping of the table name itself the target is kept, so
    /// <c>Komedie=Comedy</c> writes "Comedy".</item>
    /// </list>
    /// Any other target is not mapped again. Without a language only the first rule applies.
    /// </summary>
    private static void CanonicalTargets(Dictionary<string, string[]> custom, string? language)
    {
        // Pass 1, on the mappings as written: each target, and the mapping key it is written
        // through when its table name has a mapping of its own.
        var selfMapped = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (matchKey, targets) in custom)
        {
            if (targets.Length == 1 && MatchKey(targets[0]) == matchKey)
            {
                selfMapped[matchKey] = targets[0];
            }
        }

        var firstPass = new Dictionary<string, (string Target, string? Through)[]>(StringComparer.Ordinal);
        foreach (var (matchKey, targets) in custom)
        {
            firstPass[matchKey] = targets
                .Select(target =>
                {
                    if (selfMapped.TryGetValue(MatchKey(target), out var kept))
                    {
                        return (kept, (string?)null);
                    }

                    if (language is null || !Aliases.TryGetValue(MatchKey(target), out var entry))
                    {
                        return (target, null);
                    }

                    string name = entry.NameIn(language);
                    string nameKey = MatchKey(name);
                    if (!custom.ContainsKey(nameKey))
                    {
                        return (name, null);
                    }

                    return (target, nameKey == matchKey ? null : nameKey);
                })
                .ToArray();
        }

        // Pass 2: a target written through its table name's mapping takes that mapping's
        // targets from pass 1. One step only, so nothing loops.
        foreach (var (matchKey, targets) in firstPass)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            custom[matchKey] = targets
                .SelectMany(t => t.Through is null ? new[] { t.Target } : firstPass[t.Through].Select(u => u.Target))
                .Where(t => seen.Add(MatchKey(t)))
                .ToArray();
        }
    }

    private static Dictionary<string, GenreEntry> BuildAliases()
    {
        var map = new Dictionary<string, GenreEntry>(StringComparer.Ordinal);
        foreach (var entry in Table)
        {
            foreach (var name in entry.AllNames())
            {
                string key = Fold(name);
                if (map.TryGetValue(key, out var other) && !ReferenceEquals(other, entry))
                {
                    throw new InvalidOperationException(
                        $"Genre name '{name}' is listed for both '{other.English}' and '{entry.English}'.");
                }

                map[key] = entry;
            }
        }

        return map;
    }

    /// <summary>
    /// Maps one field of the provider's text, which may hold several names separated by slashes.
    /// A custom mapping for the whole field (<c>Comedy / Drama=Dramedy</c>) wins; otherwise each
    /// name is mapped on its own. The table is never tried on a whole field: "Action / Adventure"
    /// is two genres, not TMDb's "Action &amp; Adventure".
    /// </summary>
    private IEnumerable<string> MapField(string field)
        => _custom.TryGetValue(MatchKey(field), out var targets) ? targets : SplitOnSlashes(field).SelectMany(Map);

    /// <summary>
    /// Maps one name, in one step. A custom mapping wins; otherwise the table's name is used,
    /// unless that name has a custom mapping of its own, which then wins. Targets are already
    /// in their final form (see <see cref="CanonicalTargets"/>), so nothing is followed further.
    /// </summary>
    private string[] Map(string value)
    {
        string matchKey = MatchKey(value);
        if (_custom.TryGetValue(matchKey, out var targets))
        {
            return targets;
        }

        if (_language is not null && Aliases.TryGetValue(matchKey, out var entry))
        {
            string name = entry.NameIn(_language);
            return _custom.TryGetValue(MatchKey(name), out var nameTargets) ? nameTargets : new[] { name };
        }

        return new[] { value };
    }

    private sealed class GenreEntry
    {
        private readonly string[] _otherNames;

        public GenreEntry(string english, string dutch, params string[] otherNames)
        {
            English = english;
            Dutch = dutch;
            _otherNames = otherNames;
        }

        public string English { get; }

        public string Dutch { get; }

        public string NameIn(string language) => language == "nl" ? Dutch : English;

        public IEnumerable<string> AllNames()
        {
            yield return English;
            yield return Dutch;
            foreach (var name in _otherNames)
            {
                yield return name;
            }
        }
    }
}
