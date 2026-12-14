using System;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Unfold.Models;

namespace Unfold.Capture;

public readonly record struct CaptureOptions(
    bool AllowSingleCharacter = false,
    bool CaptureCursorSpan = false)
{
    public static CaptureOptions Default => new(false, false);
    public static CaptureOptions Dictionary => new(true, true);
}

public interface ITextCaptureSource
{
    string Name { get; }

    Task<CaptureContext?> TryCaptureAtPointAsync(
        ScreenPoint physicalPoint,
        string sourceAppTitle,
        CancellationToken cancellationToken,
        CaptureOptions options = default);
}

public interface ICaptureBusyAware
{
    bool IsBusy { get; }
}

internal static class TermTextSanitizer
{
    private const int MinTermLength = 2;

    internal static string CleanTerm(string raw, bool allowSingleCharacter = false)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        ReadOnlySpan<char> span = raw.AsSpan().Trim();

        while (span.Length > 0)
        {
            char first = span[0];

            // Keep a single leading dot before a letter (e.g., ".NET", ".env").
            if (first == '.' && span.Length >= 2 && char.IsLetter(span[1]))
            {
                break;
            }

            if (IsTrimmableEdgeChar(first))
            {
                span = span[1..];
                continue;
            }

            break;
        }

        while (span.Length > 0)
        {
            char last = span[^1];

            // Keep trailing '+' or '#' for terms like "C++" and "C#".
            if (last == '+' || last == '#')
            {
                break;
            }

            if (IsTrimmableEdgeChar(last))
            {
                span = span[..^1];
                continue;
            }

            break;
        }

        span = span.Trim();
        if (span.IsEmpty)
        {
            return string.Empty;
        }

        if (!allowSingleCharacter && span.Length < MinTermLength && !IsMeaningfulSingleGrapheme(span.ToString()))
        {
            return string.Empty;
        }

        // Enumerate runes so surrogate-pair letters (e.g. CJK extension ideographs) count.
        bool hasLetterOrDigit = false;
        foreach (Rune rune in span.EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(rune))
            {
                hasLetterOrDigit = true;
                break;
            }
        }

        return hasLetterOrDigit ? span.ToString() : string.Empty;
    }

    // A lone ASCII letter is usually noise (a variable name, a list marker), but one grapheme from any other
    // script, or one carrying combining marks, is a word or symbol in its own right (愛, π, я, é, क्षि).
    internal static bool IsMeaningfulSingleGrapheme(string? value)
    {
        string trimmed = value?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            return false;
        }

        TextElementEnumerator elements = StringInfo.GetTextElementEnumerator(trimmed);
        if (!elements.MoveNext() || elements.MoveNext())
        {
            return false;
        }

        bool hasLetter = false;
        bool hasNonAsciiLetter = false;
        bool hasCombiningMark = false;
        foreach (Rune rune in trimmed.EnumerateRunes())
        {
            if (Rune.IsLetter(rune))
            {
                hasLetter = true;
                // Every OtherLetter rune (Han, Kana, Hangul, Arabic, Thai, ...) is non-ASCII, so this covers them too.
                hasNonAsciiLetter |= !rune.IsAscii;
                continue;
            }

            hasCombiningMark |= Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark
                or UnicodeCategory.SpacingCombiningMark
                or UnicodeCategory.EnclosingMark;
        }

        return hasLetter && (hasNonAsciiLetter || hasCombiningMark);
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
        return char.IsWhiteSpace(c) || char.IsPunctuation(c) || char.IsSymbol(c);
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
