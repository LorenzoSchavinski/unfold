using System;
using System.Collections.Generic;
using System.Text.Json;
using Unfold.Models;

namespace Unfold.Providers;

public static class UnfoldResponseParser
{
    public static UnfoldDefinition Parse(string rawResponse, string fallbackTerm, string providerName)
    {
        if (string.IsNullOrWhiteSpace(rawResponse))
        {
            throw new InvalidOperationException("Provider returned an empty response.");
        }

        string jsonText = ExtractJsonObject(rawResponse);

        using JsonDocument doc = ParseJsonDocument(jsonText);
        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("Provider response root must be a JSON object.");
        }

        string? summary = GetOptionalString(root, "summary");
        if (string.IsNullOrWhiteSpace(summary))
        {
            throw new InvalidOperationException("Provider response is missing a non-empty 'summary' field.");
        }

        string safeFallbackTerm = string.IsNullOrWhiteSpace(fallbackTerm) ? string.Empty : fallbackTerm.Trim();
        string term = GetOptionalString(root, "term") ?? safeFallbackTerm;
        string topic = GetOptionalString(root, "topic") ?? "General";

        IReadOnlyList<string> relatedTerms = ExtractRelatedTerms(root, summary, term, safeFallbackTerm);

        string? quickExample = GetOptionalString(root, "quickExample");
        string? officialDocsLabel = GetOptionalString(root, "officialDocsLabel");
        string? officialDocsUrl = GetOptionalString(root, "officialDocsUrl");
        string? followUpPrompt = GetOptionalString(root, "followUpPrompt");

        if (!IsValidHttpsUrl(officialDocsUrl))
        {
            officialDocsUrl = null;
            officialDocsLabel = null;
        }

        return new UnfoldDefinition(
            Term: term,
            Topic: topic,
            Summary: summary,
            RelatedTerms: relatedTerms,
            QuickExample: quickExample,
            OfficialDocsLabel: officialDocsLabel,
            OfficialDocsUrl: officialDocsUrl,
            FollowUpPrompt: followUpPrompt,
            ProviderUsed: providerName
        );
    }

    private static string ExtractJsonObject(string rawResponse)
    {
        string text = rawResponse.Trim();

        if (text.StartsWith("```", StringComparison.Ordinal))
        {
            int firstNewline = text.IndexOf('\n');
            if (firstNewline >= 0)
            {
                text = text[(firstNewline + 1)..];
            }

            int closingFence = text.LastIndexOf("```", StringComparison.Ordinal);
            if (closingFence >= 0)
            {
                text = text[..closingFence];
            }

            text = text.Trim();
        }

        int firstBrace = text.IndexOf('{');
        int lastBrace = text.LastIndexOf('}');
        if (firstBrace < 0 || lastBrace <= firstBrace)
        {
            throw new InvalidOperationException("Provider response did not contain a JSON object.");
        }

        return text[firstBrace..(lastBrace + 1)];
    }

    private static JsonDocument ParseJsonDocument(string jsonText)
    {
        try
        {
            return JsonDocument.Parse(jsonText);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("Provider response contained invalid JSON.", ex);
        }
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string propertyName, out JsonElement value)
    {
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string? GetOptionalString(JsonElement obj, string propertyName)
    {
        if (!TryGetPropertyIgnoreCase(obj, propertyName, out JsonElement element) ||
            element.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        string? value = element.GetString()?.Trim();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static IReadOnlyList<string> ExtractRelatedTerms(
        JsonElement root,
        string summary,
        string term,
        string fallbackTerm)
    {
        if (!TryGetPropertyIgnoreCase(root, "relatedTerms", out JsonElement arrayElement) ||
            arrayElement.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<string>();
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cleaned = new List<string>();

        foreach (JsonElement item in arrayElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            string? candidate = item.GetString()?.Trim();
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            if (string.Equals(candidate, term, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrEmpty(fallbackTerm) &&
                 string.Equals(candidate, fallbackTerm, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (!summary.Contains(candidate, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (seen.Add(candidate))
            {
                cleaned.Add(candidate);
            }
        }

        return cleaned;
    }

    private static bool IsValidHttpsUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        return Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) &&
               string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
    }
}
