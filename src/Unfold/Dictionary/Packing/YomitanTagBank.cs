using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

namespace Unfold.Dictionary;

internal static class YomitanTagBank
{
    private static readonly Regex WhitespacePattern = new(@"\s+", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> NonLemmaTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "non-lemma", "form", "inflection"
    };

    private static readonly HashSet<string> CommonCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        "frequent", "popular", "common"
    };

    private static readonly HashSet<string> CommonTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "P", "⭐", "★", "common", "freq", "ichi1", "news1", "spec1", "gai1"
    };

    private static readonly HashSet<string> ProperNameTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "name", "proper-noun", "proper noun", "prop", "person", "surname", "given", "place",
        "company", "organization", "org", "work", "product", "character", "char",
        "station", "group", "deity", "ev", "fict", "leg", "myth", "obj", "relig", "serv", "ship", "unclass"
    };

    private static readonly HashSet<string> AbbreviationTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "abbr", "abbrev", "abbreviation", "acronym", "initialism", "short", "contraction"
    };

    private static readonly HashSet<string> SpecializedCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        "domain", "field", "register", "archaic", "dialect", "regional"
    };

    private static readonly HashSet<string> SpecializedTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "arch", "obs", "dated", "rare", "sl", "col", "vulg", "derog", "joc", "hist", "lit", "poet",
        "hon", "hum", "pol", "fam", "chn", "net-sl", "m-sl", "dialect", "regional",
        "ksb", "ktb", "kyb", "kyu", "nab", "osb", "rkb", "thb", "tsb", "tsug",
        "med", "law", "math", "chem", "phys", "biol", "bot", "zool", "anat", "astron", "comp",
        "econ", "fin", "ling", "mil", "music", "phil", "psych", "sports", "geol", "geom", "elec",
        "engr", "archit", "art", "aviat", "baseb", "buddh", "bus", "cards", "christn", "cloth",
        "cryst", "ecol", "ent", "film", "finc", "fish", "food", "gardn", "genet", "geogr", "go",
        "golf", "gramm", "grml", "horse", "internet", "kabuki", "mahj", "manga", "mining", "motor",
        "noh", "ornith", "paleo", "pathol", "pharm", "photo", "politics", "print", "psy", "psyanal",
        "rail", "rommyth", "shinto", "shogi", "ski", "stat", "stockm", "sumo", "surg", "telec",
        "tradem", "tv", "vet", "vidg"
    };

    public static void ReadTagBank(
        Stream stream,
        Dictionary<string, DictionaryTagInfo> tagBank,
        CancellationToken cancellationToken)
    {
        JsonArrayStreamReader.ForEachRow(stream, "tag_bank", row =>
        {
            if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() < 4
                || row[0].ValueKind != JsonValueKind.String)
                return;

            string name = row[0].GetString()!.Trim();
            if (name.Length == 0)
                return;

            string category = row[1].ValueKind == JsonValueKind.String ? row[1].GetString()!.Trim() : string.Empty;
            int order = ReadInt(row[2]);
            string description = row[3].ValueKind == JsonValueKind.String
                ? NormalizeText(row[3].GetString()!)
                : string.Empty;
            int score = row.GetArrayLength() >= 5 ? ReadInt(row[4]) : 0;

            tagBank[name] = new DictionaryTagInfo(name, category, order, description, score);
        }, cancellationToken);
    }

    public static void WriteTagsFile(string path, IReadOnlyDictionary<string, DictionaryTagInfo> tagBank)
    {
        if (tagBank.Count == 0)
            return;

        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(stream, tagBank);
    }

    public static Dictionary<string, DictionaryTagInfo>? ReadTagsFile(string path)
    {
        if (!File.Exists(path))
            return null;

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using JsonDocument document = JsonDocument.Parse(stream);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return null;

            var map = new Dictionary<string, DictionaryTagInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonProperty property in document.RootElement.EnumerateObject())
            {
                string key = property.Name.Trim();
                if (key.Length == 0)
                    continue;

                JsonElement value = property.Value;
                if (value.ValueKind == JsonValueKind.String)
                {
                    string label = NormalizeText(value.GetString() ?? string.Empty);
                    map.TryAdd(key, new DictionaryTagInfo(key, string.Empty, 0, label, 0));
                }
                else if (value.ValueKind == JsonValueKind.Object)
                {
                    string name = ReadStringProperty(value, "Name") ?? key;
                    string category = ReadStringProperty(value, "Category") ?? string.Empty;
                    int order = ReadIntProperty(value, "Order");
                    string description = NormalizeText(ReadStringProperty(value, "Description") ?? string.Empty);
                    int score = ReadIntProperty(value, "Score");
                    map.TryAdd(key, new DictionaryTagInfo(name, category, order, description, score));
                }
            }

            return map.Count > 0 ? map : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public static Dictionary<string, string> BuildTagLabels(IReadOnlyDictionary<string, DictionaryTagInfo> tagBank)
    {
        var labels = new Dictionary<string, string>(tagBank.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var pair in tagBank)
        {
            string label = !string.IsNullOrWhiteSpace(pair.Value.Description)
                ? pair.Value.Description
                : pair.Value.Name;
            if (!string.IsNullOrWhiteSpace(label))
                labels.TryAdd(pair.Key, label);
        }

        return labels;
    }

    public static DictionaryEntryFlags ClassifyCaseFlags(string expression) =>
        DictionaryLookupRanker.ClassifyQueryCase(expression) switch
        {
            QueryCaseShape.Title => DictionaryEntryFlags.Capitalized,
            QueryCaseShape.AllCaps => DictionaryEntryFlags.AllCaps,
            QueryCaseShape.MixedCase => DictionaryEntryFlags.MixedCase,
            _ => DictionaryEntryFlags.None,
        };

    public static DictionaryEntryFlags ClassifyMetadataFlags(
        string expression,
        IReadOnlyList<string> defTags,
        IReadOnlyList<string> termTags,
        IReadOnlyDictionary<string, DictionaryTagInfo>? tagBank)
    {
        DictionaryEntryFlags flags = ClassifyCaseFlags(expression);
        flags |= ClassifyTagList(defTags, tagBank);
        flags |= ClassifyTagList(termTags, tagBank);
        return flags;
    }

    private static DictionaryEntryFlags ClassifyTagList(
        IReadOnlyList<string> tags,
        IReadOnlyDictionary<string, DictionaryTagInfo>? tagBank)
    {
        DictionaryEntryFlags flags = DictionaryEntryFlags.None;
        for (int i = 0; i < tags.Count; i++)
        {
            string tag = tags[i];
            if (string.IsNullOrWhiteSpace(tag))
                continue;

            DictionaryTagInfo? info = null;
            tagBank?.TryGetValue(tag, out info);
            flags |= ClassifyTag(tag, info);
        }

        return flags;
    }

    private static DictionaryEntryFlags ClassifyTag(string tag, DictionaryTagInfo? info)
    {
        DictionaryEntryFlags flags = DictionaryEntryFlags.None;
        string category = info?.Category ?? string.Empty;
        string description = info?.Description ?? string.Empty;

        if (NonLemmaTags.Contains(tag) || string.Equals(category, "non-lemma", StringComparison.OrdinalIgnoreCase))
            flags |= DictionaryEntryFlags.NonLemma;

        if (CommonCategories.Contains(category)
            || CommonTags.Contains(tag)
            || tag.StartsWith("nf0", StringComparison.OrdinalIgnoreCase)
            || tag.StartsWith("nf1", StringComparison.OrdinalIgnoreCase))
        {
            flags |= DictionaryEntryFlags.Common;
        }

        if (string.Equals(category, "name", StringComparison.OrdinalIgnoreCase)
            || ProperNameTags.Contains(tag)
            || ContainsIgnoreCase(description, "proper noun")
            || ContainsIgnoreCase(description, "proper name"))
        {
            flags |= DictionaryEntryFlags.ProperName;
        }

        if (AbbreviationTags.Contains(tag)
            || ContainsIgnoreCase(description, "abbreviation")
            || ContainsIgnoreCase(description, "acronym")
            || ContainsIgnoreCase(description, "initialism"))
        {
            flags |= DictionaryEntryFlags.Abbreviation;
        }

        if (SpecializedCategories.Contains(category)
            || SpecializedTags.Contains(tag)
            || ContainsIgnoreCase(description, "archaic")
            || ContainsIgnoreCase(description, "obsolete")
            || ContainsIgnoreCase(description, "slang")
            || ContainsIgnoreCase(description, "dialect")
            || ContainsIgnoreCase(description, "vulgar"))
        {
            flags |= DictionaryEntryFlags.Specialized;
        }

        return flags;
    }

    private static bool ContainsIgnoreCase(string text, string value) =>
        text.Length > 0 && text.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;

    private static string NormalizeText(string text) =>
        WhitespacePattern.Replace(text, " ").Trim();

    private static string? ReadStringProperty(JsonElement obj, string name)
    {
        if (TryGetPropertyIgnoreCase(obj, name, out JsonElement value) && value.ValueKind == JsonValueKind.String)
            return value.GetString();

        return null;
    }

    private static int ReadIntProperty(JsonElement obj, string name) =>
        TryGetPropertyIgnoreCase(obj, name, out JsonElement value) ? ReadInt(value) : 0;

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value))
            return true;

        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static int ReadInt(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Number)
        {
            if (element.TryGetInt32(out int whole))
                return whole;

            double value = element.GetDouble();
            return value is >= int.MinValue and <= int.MaxValue ? (int)Math.Round(value) : 0;
        }

        if (element.ValueKind == JsonValueKind.String
            && int.TryParse(element.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
        {
            return parsed;
        }

        return 0;
    }
}
