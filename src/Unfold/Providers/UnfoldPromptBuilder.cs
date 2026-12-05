using System;
using System.Collections.Generic;
using System.Text;
using Unfold.Models;

namespace Unfold.Providers;

public static class UnfoldPromptBuilder
{
    private const int MaxParagraphLength = 550;
    private const int MaxKnownTerms = 20;

    public static string BuildSystemPrompt()
    {
        return """
            You are Unfold, a technical reading assistant.
            Explain the term in context in 1-2 plain sentences (max 45 words) in the requested language.
            If the term was split by OCR or belongs to an obvious multi-word concept in context, recover the full phrase in "term".
            Return ONLY raw JSON with keys in this order:
            "summary", "term", "topic" (1-3 words), "relatedTerms" (0-4 verbatim terms from summary, not known), "quickExample", "officialDocsLabel", "officialDocsUrl" (real https only), "followUpPrompt".
            Leave unrequested optional fields null.
            """;
    }

    public static string BuildUserPrompt(
        CaptureContext context,
        AppSettings settings,
        IReadOnlyCollection<string> knownTerms)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(settings);

        string term = context.Term.Trim();
        var sb = new StringBuilder();
        sb.Append("Term: ").AppendLine(term);

        if (!string.IsNullOrWhiteSpace(context.SourceAppTitle))
        {
            sb.Append("App: ").AppendLine(context.SourceAppTitle.Trim());
        }

        if (!string.IsNullOrWhiteSpace(context.TopicHint))
        {
            sb.Append("TopicHint: ").AppendLine(context.TopicHint.Trim());
        }

        string outputLanguage = ResolveOutputLanguage(settings.OutputLanguage);
        sb.Append("Output language: ").AppendLine(outputLanguage);

        if (!string.IsNullOrWhiteSpace(settings.ReadingLanguage) &&
            !string.Equals(settings.ReadingLanguage.Trim(), "Auto", StringComparison.OrdinalIgnoreCase))
        {
            sb.Append("Source text language: ").AppendLine(settings.ReadingLanguage.Trim());
        }

        var extras = new List<string>(3);
        if (settings.ShowQuickExample)
        {
            extras.Add("quickExample");
        }

        if (settings.ShowOfficialDocsLink)
        {
            extras.Add("officialDocsLabel, officialDocsUrl");
        }

        if (settings.ShowAskDeeperButton)
        {
            extras.Add("followUpPrompt");
        }

        if (extras.Count > 0)
        {
            sb.Append("Extras: ").AppendLine(string.Join(", ", extras));
        }

        string truncatedParagraph = ExtractCenteredWindow(context.SurroundingParagraph, term, MaxParagraphLength);
        sb.AppendLine("Context:");
        sb.AppendLine(truncatedParagraph);

        if (knownTerms is { Count: > 0 })
        {
            var included = new List<string>(Math.Min(knownTerms.Count, MaxKnownTerms));
            foreach (string known in knownTerms)
            {
                if (included.Count >= MaxKnownTerms)
                {
                    break;
                }

                if (!string.IsNullOrWhiteSpace(known))
                {
                    included.Add(known.Trim());
                }
            }

            if (included.Count > 0)
            {
                sb.Append("Known: ").AppendLine(string.Join(", ", included));
            }
        }

        return sb.ToString().TrimEnd();
    }

    public static string BuildJsonSchema()
    {
        return """
            {
              "$schema": "https://json-schema.org/draft/2020-12/schema",
              "type": "object",
              "additionalProperties": false,
              "required": [
                "summary",
                "term",
                "topic",
                "relatedTerms",
                "quickExample",
                "officialDocsLabel",
                "officialDocsUrl",
                "followUpPrompt"
              ],
              "properties": {
                "summary": {
                  "type": "string"
                },
                "term": {
                  "type": "string"
                },
                "topic": {
                  "type": "string"
                },
                "relatedTerms": {
                  "type": "array",
                  "items": {
                    "type": "string"
                  }
                },
                "quickExample": {
                  "type": ["string", "null"]
                },
                "officialDocsLabel": {
                  "type": ["string", "null"]
                },
                "officialDocsUrl": {
                  "type": ["string", "null"]
                },
                "followUpPrompt": {
                  "type": ["string", "null"]
                }
              }
            }
            """;
    }

    private static string ResolveOutputLanguage(string? outputLanguage)
    {
        if (string.IsNullOrWhiteSpace(outputLanguage))
        {
            return "same language as context";
        }

        string trimmed = outputLanguage.Trim();
        if (string.Equals(trimmed, "Auto (same as text)", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "Auto", StringComparison.OrdinalIgnoreCase))
        {
            return "same language as context";
        }

        return trimmed;
    }

    private static string ExtractCenteredWindow(string? text, string term, int maxLength)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        string trimmed = text.Trim();
        if (trimmed.Length <= maxLength)
        {
            return trimmed;
        }

        int start;
        int matchIndex = string.IsNullOrEmpty(term)
            ? -1
            : trimmed.IndexOf(term, StringComparison.OrdinalIgnoreCase);

        if (matchIndex >= 0)
        {
            int center = matchIndex + (term.Length / 2);
            start = Math.Clamp(center - (maxLength / 2), 0, trimmed.Length - maxLength);
        }
        else
        {
            start = (trimmed.Length - maxLength) / 2;
        }

        int end = start + maxLength;

        // Avoid splitting a UTF-16 surrogate pair at either window boundary.
        if (start > 0 && char.IsLowSurrogate(trimmed[start]))
        {
            start++;
        }

        if (end < trimmed.Length && char.IsHighSurrogate(trimmed[end - 1]))
        {
            end--;
        }

        return trimmed[start..end];
    }
}
