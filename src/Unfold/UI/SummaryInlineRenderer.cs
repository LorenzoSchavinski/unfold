using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Unfold.Models;

namespace Unfold.UI;

internal static class SummaryInlineRenderer
{
    private static readonly Regex WordRegex = new Regex(
        @"[\p{L}\p{N}]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static void Render(
        TextBlock target,
        string summary,
        IReadOnlyList<string> relatedTerms,
        Func<string, bool> isKnown,
        bool bionicReading,
        Action<string> onTermHoverStart,
        Action onTermHoverEnd,
        Action<string> onTermClick)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(isKnown);
        ArgumentNullException.ThrowIfNull(onTermHoverStart);
        ArgumentNullException.ThrowIfNull(onTermHoverEnd);
        ArgumentNullException.ThrowIfNull(onTermClick);

        InlineCollection inlines = target.Inlines;
        inlines.Clear();

        if (string.IsNullOrEmpty(summary))
        {
            return;
        }

        FontWeight baseWeight = target.FontWeight;
        Dictionary<string, string> termLookup = BuildTermLookup(relatedTerms, isKnown);
        SourceLinks.Append(target, summary, text => AppendSummary(inlines, text, termLookup, bionicReading,
            baseWeight, onTermHoverStart, onTermHoverEnd, onTermClick));
    }

    private static void AppendSummary(
        InlineCollection inlines, string summary, Dictionary<string, string> termLookup, bool bionicReading,
        FontWeight baseWeight, Action<string> onTermHoverStart, Action onTermHoverEnd, Action<string> onTermClick)
    {
        if (termLookup.Count == 0)
        {
            AppendPlainText(inlines, summary, bionicReading, baseWeight);
            return;
        }

        string pattern = string.Join(
            "|",
            termLookup.Keys
                .OrderByDescending(static term => term.Length)
                .Select(Regex.Escape));

        // Unicode word lookarounds preserve whole-term boundaries for symbol terms like C++, C#, and .NET.
        Regex matcher = new Regex(
            $@"(?<![\p{{L}}\p{{N}}_])(?:{pattern})(?![\p{{L}}\p{{N}}_])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        TextDecorationCollection underline = CreateNestedTermUnderline();

        int cursor = 0;
        foreach (Match match in matcher.Matches(summary))
        {
            if (match.Index > cursor)
            {
                AppendPlainText(
                    inlines,
                    summary.Substring(cursor, match.Index - cursor),
                    bionicReading,
                    baseWeight);
            }

            string matchedText = match.Value;
            string canonicalTerm = termLookup.TryGetValue(matchedText, out string? mapped) ? mapped : matchedText;
            inlines.Add(CreateInteractiveSpan(
                matchedText,
                canonicalTerm,
                bionicReading,
                baseWeight,
                underline,
                onTermHoverStart,
                onTermHoverEnd,
                onTermClick));

            cursor = match.Index + match.Length;
        }

        if (cursor < summary.Length)
        {
            AppendPlainText(
                inlines,
                summary.Substring(cursor),
                bionicReading,
                baseWeight);
        }
    }

    public static string? TryExtractWordAtPosition(TextPointer position)
    {
        // Bionic Reading splits words across adjacent Runs and related terms live inside Spans,
        // so walk across inline boundaries to reconstruct the full word under the pointer.
        string prefix = CollectWordChars(position, LogicalDirection.Backward);
        string suffix = CollectWordChars(position, LogicalDirection.Forward);

        // A hit on a glyph's trailing half yields the position after it with backward gravity; that glyph is the cursor.
        int cursorOffset = position.LogicalDirection == LogicalDirection.Backward && prefix.Length > 0
            ? prefix.Length - 1
            : prefix.Length;
        string? token = TrimToCursorToken(string.Concat(prefix, suffix), cursorOffset);
        if (token is null)
        {
            return null;
        }

        string cleaned = CleanExtractedWord(token);
        return cleaned.Length >= 2 || IsSingleCjkJapaneseRune(cleaned) ? cleaned : null;
    }

    // A lone kanji or kana is a whole word (愛 in 愛love), while a lone Latin letter or symbol is noise.
    // Rune checks cover both BMP ideographs (Length 1) and surrogate-pair ideographs (Length 2).
    private static bool IsSingleCjkJapaneseRune(string word) =>
        word.Length > 0
        && Rune.TryGetRuneAt(word, 0, out Rune rune)
        && rune.Utf16SequenceLength == word.Length
        && ScriptTokenHelper.GetScript(rune) == ScriptTokenHelper.TokenScript.CjkJapanese;

    // Letters of another script end the word (愛love), while identifier symbols around the cursor token stay (C++, C#).
    private static string? TrimToCursorToken(string word, int cursorOffset)
    {
        if (ScriptTokenHelper.ExtractScriptTokenRange(
                word, cursorOffset, allowInternalHyphenApostrophe: true, allowIdentifierSymbols: true) is not { } token)
        {
            return null;
        }

        int start = token.Start;
        int end = token.Start + token.Length;
        while (start > 0 && IsSymbolChar(word[start - 1]))
        {
            start--;
        }

        while (end < word.Length && IsSymbolChar(word[end]))
        {
            end++;
        }

        return word[start..end];
    }

    private static string CollectWordChars(TextPointer start, LogicalDirection direction)
    {
        StringBuilder sb = new StringBuilder();
        TextPointer? cursor = start;
        bool isBackward = direction == LogicalDirection.Backward;
        char? pendingSurrogate = null;

        while (cursor is not null)
        {
            TextPointerContext context = cursor.GetPointerContext(direction);
            if (context == TextPointerContext.Text)
            {
                string runText = cursor.GetTextInRun(direction);
                if (runText.Length == 0)
                {
                    cursor = cursor.GetNextContextPosition(direction);
                    continue;
                }

                bool stopped = false;
                if (isBackward)
                {
                    int i = runText.Length - 1;
                    if (pendingSurrogate.HasValue)
                    {
                        char low = pendingSurrogate.Value;
                        pendingSurrogate = null;
                        if (char.IsHighSurrogate(runText[i]) &&
                            Rune.TryCreate(runText[i], low, out Rune rune) &&
                            IsWordRune(rune))
                        {
                            sb.Append(low);
                            sb.Append(runText[i]);
                            i--;
                        }
                        else
                        {
                            break;
                        }
                    }

                    for (; i >= 0; i--)
                    {
                        char ch = runText[i];
                        if (char.IsLowSurrogate(ch))
                        {
                            if (i == 0)
                            {
                                pendingSurrogate = ch;
                                break;
                            }

                            if (char.IsHighSurrogate(runText[i - 1]) &&
                                Rune.TryCreate(runText[i - 1], ch, out Rune rune) &&
                                IsWordRune(rune))
                            {
                                sb.Append(ch);
                                sb.Append(runText[i - 1]);
                                i--;
                                continue;
                            }

                            stopped = true;
                            break;
                        }

                        if (!IsWordChar(ch))
                        {
                            stopped = true;
                            break;
                        }

                        sb.Append(ch);
                    }
                }
                else
                {
                    int i = 0;
                    if (pendingSurrogate.HasValue)
                    {
                        char high = pendingSurrogate.Value;
                        pendingSurrogate = null;
                        if (char.IsLowSurrogate(runText[i]) &&
                            Rune.TryCreate(high, runText[i], out Rune rune) &&
                            IsWordRune(rune))
                        {
                            sb.Append(high);
                            sb.Append(runText[i]);
                            i++;
                        }
                        else
                        {
                            break;
                        }
                    }

                    for (; i < runText.Length; i++)
                    {
                        char ch = runText[i];
                        if (char.IsHighSurrogate(ch))
                        {
                            if (i == runText.Length - 1)
                            {
                                pendingSurrogate = ch;
                                break;
                            }

                            if (char.IsLowSurrogate(runText[i + 1]) &&
                                Rune.TryCreate(ch, runText[i + 1], out Rune rune) &&
                                IsWordRune(rune))
                            {
                                sb.Append(ch);
                                sb.Append(runText[i + 1]);
                                i++;
                                continue;
                            }

                            stopped = true;
                            break;
                        }

                        if (!IsWordChar(ch))
                        {
                            stopped = true;
                            break;
                        }

                        sb.Append(ch);
                    }
                }

                if (stopped)
                {
                    break;
                }
            }
            else if (context is TextPointerContext.ElementStart or TextPointerContext.ElementEnd)
            {
                DependencyObject? element = cursor.GetAdjacentElement(direction);
                if (element is LineBreak or TextBlock)
                {
                    break;
                }
            }
            else
            {
                break;
            }

            cursor = cursor.GetNextContextPosition(direction);
        }

        if (isBackward && sb.Length > 1)
        {
            for (int left = 0, right = sb.Length - 1; left < right; left++, right--)
            {
                (sb[left], sb[right]) = (sb[right], sb[left]);
            }
        }

        return sb.ToString();
    }

    private static string CleanExtractedWord(string raw)
    {
        int start = 0;
        int end = raw.Length;

        while (end > start && raw[end - 1] is '\'' or '\u2019' or '-' or '.')
        {
            end--;
        }

        while (start < end && raw[start] is '\'' or '\u2019' or '-' or '.')
        {
            if (raw[start] == '.' && start + 1 < end && char.IsLetter(raw[start + 1]) &&
                (start == 0 || raw[start - 1] != '.'))
            {
                break;
            }

            start++;
        }

        return raw.Substring(start, end - start);
    }

    private static bool IsWordChar(char ch) =>
        char.IsLetterOrDigit(ch) ||
        IsSymbolChar(ch) ||
        ch is '\u200C' or '\u200D' ||
        CharUnicodeInfo.GetUnicodeCategory(ch) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark;

    private static bool IsWordRune(Rune rune) =>
        Rune.IsLetterOrDigit(rune) ||
        Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark;

    private static bool IsSymbolChar(char ch) => ch is '_' or '#' or '+' or '\'' or '\u2019' or '-' or '.';

    private static Dictionary<string, string> BuildTermLookup(
        IReadOnlyList<string>? relatedTerms,
        Func<string, bool> isKnown)
    {
        Dictionary<string, string> lookup = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (relatedTerms is null)
        {
            return lookup;
        }

        for (int i = 0; i < relatedTerms.Count; i++)
        {
            string rawTerm = relatedTerms[i];
            if (string.IsNullOrWhiteSpace(rawTerm))
            {
                continue;
            }

            string trimmed = rawTerm.Trim();
            if (isKnown(trimmed))
            {
                continue;
            }

            lookup.TryAdd(trimmed, trimmed);
        }

        return lookup;
    }

    private static Span CreateInteractiveSpan(
        string displayText,
        string lookupTerm,
        bool bionicReading,
        FontWeight baseWeight,
        TextDecorationCollection underline,
        Action<string> onTermHoverStart,
        Action onTermHoverEnd,
        Action<string> onTermClick)
    {
        Span span = new Span
        {
            Cursor = Cursors.Hand,
            TextDecorations = underline,
        };
        span.SetResourceReference(TextElement.ForegroundProperty, "AccentTermBrush");

        AppendPlainText(span.Inlines, displayText, bionicReading, baseWeight);

        span.MouseEnter += (_, _) =>
        {
            span.SetResourceReference(TextElement.BackgroundProperty, "AccentTermHoverBgBrush");
            onTermHoverStart(lookupTerm);
        };

        span.MouseLeave += (_, _) =>
        {
            span.ClearValue(TextElement.BackgroundProperty);
            onTermHoverEnd();
        };

        span.MouseLeftButtonDown += (_, args) =>
        {
            args.Handled = true;
            onTermClick(lookupTerm);
        };

        return span;
    }

    private static void AppendPlainText(
        InlineCollection target,
        string text,
        bool bionicReading,
        FontWeight baseWeight)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        if (!bionicReading)
        {
            target.Add(new Run(text) { FontWeight = baseWeight });
            return;
        }

        int cursor = 0;
        foreach (Match match in WordRegex.Matches(text))
        {
            if (match.Index > cursor)
            {
                target.Add(new Run(text.Substring(cursor, match.Index - cursor)) { FontWeight = baseWeight });
            }

            string word = match.Value;
            int n = word.Length;
            if (n < 2)
            {
                target.Add(new Run(word) { FontWeight = baseWeight });
            }
            else
            {
                int boldCount = n <= 3 ? 1 : n <= 5 ? 2 : n <= 8 ? 3 : (int)Math.Ceiling(n * 0.45);
                if (boldCount > n)
                {
                    boldCount = n;
                }

                target.Add(new Run(word.Substring(0, boldCount)) { FontWeight = FontWeights.Bold });
                if (boldCount < n)
                {
                    target.Add(new Run(word.Substring(boldCount)) { FontWeight = baseWeight });
                }
            }

            cursor = match.Index + match.Length;
        }

        if (cursor < text.Length)
        {
            target.Add(new Run(text.Substring(cursor)) { FontWeight = baseWeight });
        }
    }

    private static TextDecorationCollection CreateNestedTermUnderline()
    {
        if (Application.Current?.TryFindResource("AccentTermBrush") is Brush accentBrush)
        {
            Pen pen = new Pen(accentBrush, 1.0)
            {
                DashStyle = DashStyles.Dot,
            };

            TextDecoration decoration = new TextDecoration
            {
                Location = TextDecorationLocation.Underline,
                Pen = pen,
                PenThicknessUnit = TextDecorationUnit.Pixel,
                PenOffset = 1.5,
                PenOffsetUnit = TextDecorationUnit.Pixel,
            };

            return new TextDecorationCollection { decoration };
        }

        return TextDecorations.Underline;
    }
}
