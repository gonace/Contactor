using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace Contactor.Web.Features.Location;

/// <summary>
/// The app's list of cities, for the location of sunrise and sunset (Issue #652): the cities with more than 15,000
/// people and the capitals, from GeoNames (CC BY 4.0), in the file <c>cities.tsv.gz</c> that <c>scripts/cities/make.mjs</c> makes. It is
/// part of the app, so a search sends nothing out. Read once, the first time it is needed, and kept.
/// </summary>
public sealed class CityIndex
{
    /// <summary>The most suggestions a search gives.</summary>
    public const int MaxSuggestions = 8;

    /// <summary>The fewest letters a search needs; one letter would match too much to help.</summary>
    public const int MinLetters = 2;

    /// <summary>The most letters of a search that count: no city's name is longer.</summary>
    public const int MaxLetters = 64;

    private const string ResourceName = "Contactor.Web.Cities";

    private readonly Lazy<Data> _data;

    public CityIndex()
        : this(() => typeof(CityIndex).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"The city list {ResourceName} isn't in the app."))
    {
    }

    /// <summary>For tests: a list of their own, in the same format.</summary>
    public CityIndex(Func<Stream> open)
    {
        ArgumentNullException.ThrowIfNull(open);
        _data = new Lazy<Data>(() => Load(open), LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>
    /// Reads the list in the background, so the first letters typed don't wait for it (about a second on a Raspberry
    /// Pi). Harmless when it is read already.
    /// </summary>
    public void WarmUp()
    {
        if (!_data.IsValueCreated)
        {
            _ = Task.Run(() => _data.Value);
        }
    }

    /// <summary>The city with this GeoNames id, or null for one that isn't in the list (any more).</summary>
    public City? Find(int id)
    {
        return _data.Value.ById.GetValueOrDefault(id);
    }

    /// <summary>
    /// The cities whose name, or one of whose words, starts with <paramref name="text"/>, in any of their names,
    /// without regard to case or accents ("got" finds Göteborg). Those whose name is the text first, then the biggest.
    /// Empty for fewer than <see cref="MinLetters"/> letters.
    /// </summary>
    public IReadOnlyList<City> Search(string? text)
    {
        var wanted = Normalize(text ?? "");
        if (wanted.Length > MaxLetters)
        {
            wanted = wanted[..MaxLetters];
        }

        if (wanted.Length < MinLetters)
        {
            return [];
        }

        var data = _data.Value;
        var exact = new List<City>();
        var starts = new List<City>();
        foreach (var entry in data.Entries)
        {
            if (entry.Keys.Any(k => k == wanted))
            {
                exact.Add(entry.City);
            }
            else if (entry.Keys.Any(k => StartsWithWord(k, wanted)))
            {
                starts.Add(entry.City);
            }
        }

        return [.. exact.OrderByDescending(c => c.Population).Concat(starts.OrderByDescending(c => c.Population)).Take(MaxSuggestions)];
    }

    /// <summary>The city's name in the language (its code, e.g. <c>sv</c>): "Göteborg".</summary>
    public static string Name(City city, string language)
    {
        ArgumentNullException.ThrowIfNull(city);
        return language == "sv" && city.SwedishName is { } swedish ? swedish : city.EnglishName;
    }

    /// <summary>The country's name in the language, e.g. "Sverige"; its code for one the list doesn't have.</summary>
    public string Country(string code, string language)
    {
        return _data.Value.Countries.TryGetValue(code, out var names)
            ? language == "sv" && names.Swedish is { } swedish ? swedish : names.English
            : code;
    }

    /// <summary>For the saved location and the events: "Göteborg, Sverige".</summary>
    public string Label(City city, string language)
    {
        ArgumentNullException.ThrowIfNull(city);
        return $"{Name(city, language)}, {Country(city.CountryCode, language)}";
    }

    /// <summary>Under a suggestion: "Västra Götaland, Sverige", or the country alone without a region.</summary>
    public string Where(City city, string language)
    {
        ArgumentNullException.ThrowIfNull(city);
        var country = Country(city.CountryCode, language);
        return city.Region.Length == 0 || city.Region == Name(city, language) ? country : $"{city.Region}, {country}";
    }

    /// <summary>Lower case, without accents, so "Göteborg", "GOTEBORG" and "goteborg" are one.</summary>
    public static string Normalize(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var builder = new StringBuilder(text.Length);
        foreach (var c in text.Trim().Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
            {
                builder.Append(char.ToLowerInvariant(c));
            }
        }

        // Letters that have no accent to take off.
        return builder.ToString().Normalize(NormalizationForm.FormC).Replace('ø', 'o').Replace('æ', 'a').Replace('ß', 's').Replace('ł', 'l').Replace('đ', 'd');
    }

    // At the start of the name, or of a word in it ("york" finds New York, "upon" Stoke-upon-Trent).
    private static bool StartsWithWord(string key, string wanted)
    {
        for (var at = key.IndexOf(wanted, StringComparison.Ordinal); at >= 0; at = key.IndexOf(wanted, at + 1, StringComparison.Ordinal))
        {
            if (at == 0 || key[at - 1] is ' ' or '-' or '\'')
            {
                return true;
            }
        }

        return false;
    }

    private static Data Load(Func<Stream> open)
    {
        using var stream = open();
        using var gzip = new GZipStream(stream, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip, Encoding.UTF8);
        var countries = new Dictionary<string, (string English, string? Swedish)>(StringComparer.Ordinal);
        var entries = new List<Entry>();
        while (reader.ReadLine() is { } line)
        {
            var f = line.Split('\t');
            if (f is ["C", var code, var en, var sv])
            {
                countries[code] = (en, sv.Length == 0 ? null : sv);
            }
            else if (f.Length == 11 && f[0] == "P"
                && int.TryParse(f[1], NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                && double.TryParse(f[7], NumberStyles.Float, CultureInfo.InvariantCulture, out var latitude)
                && double.TryParse(f[8], NumberStyles.Float, CultureInfo.InvariantCulture, out var longitude)
                && long.TryParse(f[10], NumberStyles.None, CultureInfo.InvariantCulture, out var population))
            {
                var others = f[4].Length == 0 ? [] : f[4].Split('|');
                var city = new City(id, f[2], f[3].Length == 0 ? null : f[3], others, f[5], f[6], latitude, longitude, f[9], population);
                var keys = new[] { city.EnglishName, city.SwedishName ?? "" }.Concat(others).Where(n => n.Length > 0).Select(Normalize).Distinct().ToArray();
                entries.Add(new Entry(city, keys));
            }
        }

        return new Data(entries, entries.ToDictionary(e => e.City.Id, e => e.City), countries);
    }

    private sealed record Entry(City City, string[] Keys);

    private sealed record Data(List<Entry> Entries, Dictionary<int, City> ById, Dictionary<string, (string English, string? Swedish)> Countries);
}
