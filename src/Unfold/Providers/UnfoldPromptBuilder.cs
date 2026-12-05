using System;
using System.Collections.Generic;
using System.Text;
using Unfold.Models;

namespace Unfold.Providers;

public static class UnfoldPromptBuilder
{
    private const int MaxParagraphLength = 1200;
    private const int MaxKnownTerms = 40;

    public static string BuildSystemPrompt()
    {
        return """
            You are Unfold, a concise technical reading assistant.
            Explain the target term in the exact context of the surrounding paragraph using 1 to 2 plain sentences (max ~45 words).
            Return ONLY a single valid JSON object with no markdown fences and no extra commentary.
            Use these exact keys:
            - "term": string (the target term being explained)
            - "topic": string (short 1 to 3 word domain such as "Machine Learning", "Web Development", or "Systems")
            - "summary": string (1 to 2 crisp plain sentences explaining the term in context)
            - "relatedTerms": array of 0 to 4 technical words or short phrases that appear verbatim inside "summary" and might also be unfamiliar to a learner, excluding any terms listed as already known
            - "quickExample": string or null (a short code snippet or concrete example if requested, otherwise null)
            - "officialDocsLabel": string or null (a short documentation title if official docs are requested and a well-known canonical doc exists, otherwise null)
            - "officialDocsUrl": string or null (a canonical https URL if official docs are requested and you are confident it is real, otherwise null; never guess or invent URLs)
            - "followUpPrompt": string or null (1 short question the user can paste into their chat to go deeper if requested, otherwise null)
            """;
    }

    public static string BuildUserPrompt(
        CaptureContext context,
        AppSettings settings,
        IReadOnlyCollection<string> knownTerms)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(settings);

        var sb = new StringBuilder();
        sb.Append("Term: ").AppendLine(context.Term.Trim());
        sb.Append("SourceAppTitle: ").AppendLine(
            string.IsNullOrWhiteSpace(context.SourceAppTitle) ? "(unknown)" : context.SourceAppTitle.Trim());

        if (!string.IsNullOrWhiteSpace(context.TopicHint))
        {
            sb.Append("TopicHint: ").AppendLine(context.TopicHint.Trim());
        }

        sb.Append("Include quickExample: ").AppendLine(settings.ShowQuickExample ? "true" : "false");
        sb.Append("Include officialDocs: ").AppendLine(settings.ShowOfficialDocsLink ? "true" : "false");
        sb.Append("Include followUpPrompt: ").AppendLine(settings.ShowAskDeeperButton ? "true" : "false");

        string truncatedParagraph = TruncateSafely(context.SurroundingParagraph, MaxParagraphLength);
        sb.AppendLine("SurroundingParagraph:");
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
                sb.Append("KnownTerms (do not include in relatedTerms): ")
                    .AppendLine(string.Join(", ", included));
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
                "term",
                "topic",
                "summary",
                "relatedTerms",
                "quickExample",
                "officialDocsLabel",
                "officialDocsUrl",
                "followUpPrompt"
              ],
              "properties": {
                "term": {
                  "type": "string"
                },
                "topic": {
                  "type": "string"
                },
                "summary": {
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

    private static string TruncateSafely(string? text, int maxLength)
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

        int cut = maxLength;
        // Avoid splitting a UTF-16 surrogate pair at the truncation boundary.
        if (char.IsHighSurrogate(trimmed[cut - 1]))
        {
            cut--;
        }

        return trimmed[..cut];
    }
}
