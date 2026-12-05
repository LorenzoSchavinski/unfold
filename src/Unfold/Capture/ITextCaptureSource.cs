using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Unfold.Models;

namespace Unfold.Capture;

public interface ITextCaptureSource
{
    string Name { get; }

    Task<CaptureContext?> TryCaptureAtPointAsync(
        ScreenPoint physicalPoint,
        string sourceAppTitle,
        CancellationToken cancellationToken);
}

internal static class TermTextSanitizer
{
    private const int MinTermLength = 2;

    internal static string CleanTerm(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        ReadOnlySpan<char> span = raw.AsSpan().Trim();

        while (span.Length > 0)
        {
            char first = span[0];
            if (IsTrimmableEdgeChar(first))
            {
                span = span[1..];
                continue;
            }

            // Keep a single leading dot before a word character (e.g., ".NET"), strip decorative dots.
            if (first == '.' && (span.Length < 2 || !char.IsLetterOrDigit(span[1])))
            {
                span = span[1..];
                continue;
            }

            break;
        }

        while (span.Length > 0)
        {
            char last = span[^1];
            if (IsTrimmableEdgeChar(last) || last == '.')
            {
                span = span[..^1];
                continue;
            }

            break;
        }

        span = span.Trim();
        if (span.Length < MinTermLength)
        {
            return string.Empty;
        }

        bool hasLetterOrDigit = false;
        for (int i = 0; i < span.Length; i++)
        {
            if (char.IsLetterOrDigit(span[i]))
            {
                hasLetterOrDigit = true;
                break;
            }
        }

        return hasLetterOrDigit ? span.ToString() : string.Empty;
    }

    internal static string ExtractParagraphWindow(string fullText, string term, int maxLength = 700)
    {
        if (string.IsNullOrWhiteSpace(fullText) || maxLength <= 0)
        {
            return string.Empty;
        }

        string normalized = CollapseBlankLines(fullText);
        if (normalized.Length <= maxLength)
        {
            return normalized;
        }

        int start = 0;
        int matchIndex = -1;
        if (!string.IsNullOrEmpty(term))
        {
            matchIndex = normalized.IndexOf(term, StringComparison.OrdinalIgnoreCase);
            if (matchIndex >= 0)
            {
                int center = matchIndex + (term.Length / 2);
                start = Math.Max(0, center - (maxLength / 2));
                if (start + maxLength > normalized.Length)
                {
                    start = Math.Max(0, normalized.Length - maxLength);
                }
            }
        }

        int end = Math.Min(normalized.Length, start + maxLength);

        if (start > 0)
        {
            int nextSpace = FindNextWhitespace(normalized, start, end);
            if (nextSpace >= 0 && nextSpace < end - 1 && (matchIndex < 0 || nextSpace + 1 <= matchIndex))
            {
                start = nextSpace + 1;
            }
        }

        if (end < normalized.Length)
        {
            int prevSpace = FindPreviousWhitespace(normalized, start, end);
            if (prevSpace > start && (matchIndex < 0 || prevSpace >= matchIndex + term.Length))
            {
                end = prevSpace;
            }
        }

        return normalized[start..end].Trim();
    }

    private static bool IsTrimmableEdgeChar(char c)
    {
        if (char.IsWhiteSpace(c))
        {
            return true;
        }

        return c switch
        {
            '"' or '\'' or '`' or '\u2018' or '\u2019' or '\u201C' or '\u201D' => true,
            '(' or ')' or '[' or ']' or '{' or '}' or '<' or '>' => true,
            ',' or ':' or ';' or '?' or '!' or '/' or '\\' or '*' or '~' or '|' => true,
            _ => false,
        };
    }

    private static string CollapseBlankLines(string text)
    {
        string unified = text.Replace("\r\n", "\n").Replace('\r', '\n');
        string[] lines = unified.Split('\n');
        var sb = new StringBuilder(unified.Length);
        bool previousBlank = false;

        for (int i = 0; i < lines.Length; i++)
        {
            string trimmed = lines[i].Trim();
            if (trimmed.Length == 0)
            {
                if (sb.Length > 0 && !previousBlank)
                {
                    sb.Append("\n\n");
                    previousBlank = true;
                }

                continue;
            }

            if (sb.Length > 0 && !previousBlank)
            {
                sb.Append('\n');
            }

            sb.Append(trimmed);
            previousBlank = false;
        }

        return sb.ToString().Trim();
    }

    private static int FindNextWhitespace(string text, int start, int end)
    {
        for (int i = start; i < end; i++)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                return i;
            }
        }

        return -1;
    }

    private static int FindPreviousWhitespace(string text, int start, int end)
    {
        for (int i = end - 1; i > start; i--)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                return i;
            }
        }

        return -1;
    }
}
