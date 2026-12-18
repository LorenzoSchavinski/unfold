using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;

namespace Unfold.UI;

internal static class SourceLinks
{
    // Recognize explicit destinations only. Never infer a URL from a provider or citation name.
    private static readonly Regex Link = new(
        """\[(?<label>[^\[\]\r\n]+)\]\((?<url>https://(?:[^\s()<>"]|\([^()\s]*\))+)\)|\bhttps://[^\s<>"\[\]]+""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static Uri? ParseHttps(string? value) =>
        Uri.TryCreate(value?.Trim(), UriKind.Absolute, out Uri? uri)
        && uri.Scheme == Uri.UriSchemeHttps && uri.Host.Length > 0
        && uri.UserInfo.Length == 0 && !uri.IsLoopback && uri.IsWellFormedOriginalString()
            ? uri : null;

    internal static void Open(Uri uri)
    {
        try
        {
            using Process? browser = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Win32Exception) { }
        catch (InvalidOperationException) { }
    }

    internal static void SetText(TextBlock target, string text)
    {
        if (!text.Contains("https://", StringComparison.OrdinalIgnoreCase))
        {
            target.Text = text;
            return;
        }

        target.Inlines.Clear();
        Append(target, text, part => target.Inlines.Add(new Run(part)));
    }

    internal static void Append(TextBlock target, string text, Action<string> appendText)
    {
        int cursor = 0;
        foreach (Match match in Link.Matches(text))
        {
            bool markdown = match.Groups["url"].Success;
            string url = markdown ? match.Groups["url"].Value : TrimPunctuation(match.Value);
            if (ParseHttps(url) is not Uri uri) continue;

            if (match.Index > cursor) appendText(text[cursor..match.Index]);
            string label = markdown ? match.Groups["label"].Value : url;
            target.Inlines.Add(Create(target, label, uri));
            cursor = match.Index + (markdown ? match.Length : url.Length);
        }
        if (cursor < text.Length) appendText(text[cursor..]);
    }

    private static string TrimPunctuation(string url)
    {
        url = url.TrimEnd('.', ',', ';', ':', '!', '?', '\'', '。', '、', '，', '”', '’', '）');
        int extra = url.AsSpan().Count(')') - url.AsSpan().Count('(');
        int end = url.Length;
        while (extra > 0 && end > 0 && url[end - 1] == ')')
        {
            end--;
            extra--;
        }
        return url[..end];
    }

    private static Hyperlink Create(TextBlock target, string label, Uri uri)
    {
        var link = new Hyperlink(new Run(label)) { Cursor = Cursors.Hand, ToolTip = uri.AbsoluteUri, TextDecorations = null };
        link.SetBinding(TextElement.ForegroundProperty, new Binding(nameof(target.Foreground)) { Source = target });
        link.MouseEnter += (_, _) => link.TextDecorations = TextDecorations.Underline;
        link.MouseLeave += (_, _) => link.TextDecorations = null;
        link.Click += (_, e) => { e.Handled = true; Open(uri); };
        return link;
    }
}
