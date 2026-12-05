using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace Unfold.UI;

internal static class SummaryInlineRenderer
{
    private static readonly Regex WordRegex = new Regex(
        @"[\p{L}\p{N}]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    internal static void Render(
        InlineCollection inlines,
        string summary,
        IReadOnlyList<string> relatedTerms,
        Func<string, bool> isKnown,
        bool bionicEnabled,
        FontWeight baseWeight,
        Action<string> onTermHoverStart,
        Action onTermHoverEnd,
        Action<string> onTermClick)
    {
        ArgumentNullException.ThrowIfNull(inlines);
        ArgumentNullException.ThrowIfNull(isKnown);
        ArgumentNullException.ThrowIfNull(onTermHoverStart);
        ArgumentNullException.ThrowIfNull(onTermHoverEnd);
        ArgumentNullException.ThrowIfNull(onTermClick);

        inlines.Clear();

        if (string.IsNullOrEmpty(summary))
        {
            return;
        }

        Dictionary<string, string> termLookup = BuildTermLookup(relatedTerms, isKnown);
        if (termLookup.Count == 0)
        {
            AppendTextSegment(inlines, summary, bionicEnabled, baseWeight);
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
                AppendTextSegment(inlines, summary.Substring(cursor, match.Index - cursor), bionicEnabled, baseWeight);
            }

            string matchedText = match.Value;
            string canonicalTerm = termLookup.TryGetValue(matchedText, out string? mapped) ? mapped : matchedText;
            inlines.Add(CreateNestedTermSpan(
                matchedText,
                canonicalTerm,
                bionicEnabled,
                baseWeight,
                underline,
                onTermHoverStart,
                onTermHoverEnd,
                onTermClick));

            cursor = match.Index + match.Length;
        }

        if (cursor < summary.Length)
        {
            AppendTextSegment(inlines, summary.Substring(cursor), bionicEnabled, baseWeight);
        }
    }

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

    private static Span CreateNestedTermSpan(
        string displayText,
        string canonicalTerm,
        bool bionicEnabled,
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
        AppendTextSegment(span.Inlines, displayText, bionicEnabled, baseWeight);

        span.MouseEnter += (_, _) =>
        {
            span.SetResourceReference(TextElement.BackgroundProperty, "AccentTermHoverBgBrush");
            onTermHoverStart(canonicalTerm);
        };

        span.MouseLeave += (_, _) =>
        {
            span.ClearValue(TextElement.BackgroundProperty);
            onTermHoverEnd();
        };

        span.MouseLeftButtonDown += (_, args) =>
        {
            args.Handled = true;
            onTermClick(canonicalTerm);
        };

        return span;
    }

    private static void AppendTextSegment(
        InlineCollection target,
        string text,
        bool bionicEnabled,
        FontWeight baseWeight)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        if (!bionicEnabled)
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
