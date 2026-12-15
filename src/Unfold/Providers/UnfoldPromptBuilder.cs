using System;
using System.Collections.Generic;
using System.Text;
using Unfold.Models;

namespace Unfold.Providers;

public static class UnfoldPromptBuilder
{
    private const int MaxParagraphLength = 550;

    public static string BuildSystemPrompt()
    {
        return """
            You are Unfold, a concise reading assistant.
            Explain the term in 1-2 plain sentences (max 45 words) using your knowledge and the surrounding text/window title.
            You MUST write all text fields ("summary", "topic", "quickExample", "officialDocsLabel", "followUpPrompt") strictly in the requested "Output language". Never switch languages, even if the term or surrounding context is in another language.
            Never invent facts. Set "needsWebSearch" to true ONLY when neither your knowledge nor the surrounding text clearly explains what the term is (such as an unfamiliar game, streamer, product, or opaque reference). If the surrounding text already makes its role clear (like a song credit or labeled entry), explain from context and set "needsWebSearch" to false. Never tell the user to search online in "summary".
            Fix obvious OCR splits or misreads matching nearby text or the window title in "term" (never swap a term from another section with an unrelated window title).
            Return ONLY the raw JSON object starting with "{" and ending with "}" in this exact key order (never output agent role prefixes, meta-commentary, markdown fences, or any text outside the JSON object):
            "summary", "term", "topic" (1-3 words), "relatedTerms" (0-4 verbatim key terms from summary), "needsWebSearch" (boolean), "quickExample", "officialDocsLabel", "officialDocsUrl" (real https only), "followUpPrompt".
            Leave unrequested extras null (and leave "quickExample" null for proper names if it only restates the summary).
            """;
    }

    public static string BuildWebSearchSystemPrompt()
    {
        return """
            You are Unfold, a concise reading assistant with web search.
            Run AT MOST ONE short, broad web search (2 words; never run a second search): if the term is a common first name or ambiguous word and a band, group, studio, franchise, or brand appears in context, pair the term with that name; otherwise pair the term with ONE broad category word (like game, streamer, product, software, artist) without adding guessed specifics not on screen (such as boss or guide). Never include clip channels, uploaders, full video titles, or site names like YouTube in the query.
            Then explain the term in 1-2 plain sentences (max 45 words).
            You MUST write all text fields ("summary", "topic", "quickExample", "officialDocsLabel", "followUpPrompt") strictly in the requested "Output language". Never switch languages, even if the term, surrounding context, or search results are in another language.
            Combine relevant screen context with verified facts from matching search results. Never invent facts or pull from unrelated pages. Set "foundWebInfo" to true only if matching search results add real verified info beyond the screen text; otherwise set "foundWebInfo" to false.
            Fix obvious OCR splits or misreads in "term".
            Return ONLY the raw JSON object starting with "{" and ending with "}" in this exact key order (never output agent role prefixes, meta-commentary, markdown fences, or any text outside the JSON object):
            "summary", "term", "topic" (1-3 words), "relatedTerms" (0-4 verbatim key terms from summary), "needsWebSearch" (always false), "foundWebInfo" (boolean), "quickExample", "officialDocsLabel", "officialDocsUrl" (real https only), "followUpPrompt".
            Leave unrequested extras null (and leave "quickExample" null for proper names if it only restates the summary).
            """;
    }

    public static string BuildUserPrompt(
        CaptureContext context,
        AppSettings settings)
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

        return sb.ToString().TrimEnd();
    }

    public static string BuildJsonSchema(bool includeFoundWebInfo = false)
    {
        string requiredFoundWebInfo = includeFoundWebInfo
            ? $"{Environment.NewLine}    \"foundWebInfo\","
            : string.Empty;
        string propertyFoundWebInfo = includeFoundWebInfo
            ? $"{Environment.NewLine}    \"foundWebInfo\": {{{Environment.NewLine}      \"type\": \"boolean\"{Environment.NewLine}    }},"
            : string.Empty;

        return $$"""
            {
              "$schema": "https://json-schema.org/draft/2020-12/schema",
              "type": "object",
              "additionalProperties": false,
              "required": [
                "summary",
                "term",
                "topic",
                "relatedTerms",
                "needsWebSearch",{{requiredFoundWebInfo}}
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
                "needsWebSearch": {
                  "type": "boolean"
                },{{propertyFoundWebInfo}}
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
