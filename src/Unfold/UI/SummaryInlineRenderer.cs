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

    public static string? TryExtractWordAtPoint(TextBlock textBlock, Point localPoint)
    {
        ArgumentNullException.ThrowIfNull(textBlock);

        TextPointer? position = textBlock.GetPositionFromPoint(localPoint, snapToText: false);
        if (position is null)
        {
            return null;
        }

        // Bionic Reading splits words across adjacent Runs and related terms live inside Spans,
        // so walk across inline boundaries to reconstruct the full word under the pointer.
        string prefix = CollectWordChars(position, LogicalDirection.Backward);
        string suffix = CollectWordChars(position, LogicalDirection.Forward);
        string cleaned = CleanExtractedWord(string.Concat(prefix, suffix));
        if (cleaned.Length < 2)
        {
            return null;
        }

        for (int i = 0; i < cleaned.Length; i++)
        {
            if (char.IsLetterOrDigit(cleaned[i]))
            {
                return cleaned;
            }
        }

        return null;
    }

    private static string CollectWordChars(TextPointer start, LogicalDirection direction)
    {
        StringBuilder sb = new StringBuilder();
        TextPointer? cursor = start;
        bool isBackward = direction == LogicalDirection.Backward;

        while (cursor is not null)
        {
            TextPointerContext context = cursor.GetPointerContext(direction);
            if (context == TextPointerContext.Text)
            {
                string runText = cursor.GetTextInRun(direction);
                bool stopped = false;
                if (isBackward)
                {
                    for (int i = runText.Length - 1; i >= 0; i--)
                    {
                        char ch = runText[i];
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
                    for (int i = 0; i < runText.Length; i++)
                    {
                        char ch = runText[i];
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
        ch is '_' or '#' or '+' or '\'' or '\u2019' or '-' or '.' ||
        CharUnicodeInfo.GetUnicodeCategory(ch) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark;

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
