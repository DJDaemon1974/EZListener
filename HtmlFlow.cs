using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using EZListener.Core;

namespace EZListener;

/// <summary>
/// Renders sanitised HTML (see <see cref="SafeHtml"/>) as native WPF document elements. Text only
/// ever goes into Run objects, so nothing in it is interpreted; links open only after their
/// address is checked again, and only http/https.
/// </summary>
public sealed partial class HtmlFlow
{
    private const int MaxDepth = 24;

    private readonly FlowDocument _doc;
    private readonly Stack<(string Tag, object Container)> _blocks = new();
    private readonly Stack<(string Tag, Span Span)> _inlines = new();
    private Paragraph? _para;
    private bool _pre;

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    private HtmlFlow(FlowDocument doc)
    {
        _doc = doc;
        _blocks.Push(("", doc));
    }

    public static FlowDocument NewDocument(FrameworkElement resources) => new()
    {
        PagePadding = new Thickness(6, 4, 6, 4),
        FontFamily = new FontFamily("Segoe UI"),
        FontSize = 11.5,
        Foreground = (Brush)resources.FindResource("TextBrush"),
        Background = (Brush)resources.FindResource("FieldBrush"),
        TextAlignment = TextAlignment.Left,
    };

    /// <summary>Adds a field: rendered as HTML when it has markup we keep, otherwise as plain text with its line breaks.</summary>
    public static void Append(FlowDocument doc, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var flow = new HtmlFlow(doc);
        // Always the sanitised tokens, even for plain text: a dropped <script> must not come back as text.
        var tokens = SafeHtml.Tokenize(text);
        if (tokens.Any(t => t.Kind != HtmlTokenKind.Text))
        {
            foreach (var token in tokens) flow.Add(token);
        }
        else
        {
            var lines = string.Concat(tokens.Select(t => t.Text)).Replace("\r\n", "\n").Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                if (i > 0) flow.Break();
                flow.AddText(lines[i], collapse: false);
            }
        }
        flow.EndParagraph();
    }

    public static void AppendHeading(FlowDocument doc, string text, Brush brush) =>
        doc.Blocks.Add(new Paragraph(new Run(text))
        {
            Foreground = brush,
            FontSize = 10,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 8, 0, 2),
        });

    // ---------------------------------------------------------------- tokens

    private void Add(HtmlToken t)
    {
        if (t.Kind == HtmlTokenKind.Text)
        {
            AddText(t.Text, collapse: !_pre);
            return;
        }
        if (t.Kind == HtmlTokenKind.Open) Open(t.Tag, t.Href);
        else Close(t.Tag);
    }

    private void Open(string tag, string? href)
    {
        switch (tag)
        {
            case "br":
                Break();
                return;
            case "hr":
                EndParagraph();
                Blocks.Add(new Paragraph
                {
                    BorderBrush = (Brush)Application.Current.FindResource("LineBrush"),
                    BorderThickness = new Thickness(0, 0, 0, 1),
                    FontSize = 2,
                    Margin = new Thickness(0, 4, 0, 6),
                });
                return;
            case "p" or "div":
                EndParagraph();
                return;
            case "h1" or "h2" or "h3" or "h4" or "h5" or "h6":
                EndParagraph();
                var level = tag[1] - '0';
                _para = new Paragraph
                {
                    FontSize = level switch { 1 => 17, 2 => 15.5, 3 => 14, 4 => 13, _ => 12 },
                    FontWeight = FontWeights.Bold,
                    Margin = new Thickness(0, 6, 0, 3),
                };
                Blocks.Add(_para);
                return;
            case "pre":
                EndParagraph();
                _pre = true;
                _para = new Paragraph { FontFamily = new FontFamily("Consolas"), Margin = new Thickness(0, 0, 0, 6) };
                Blocks.Add(_para);
                return;
        }

        if (_blocks.Count + _inlines.Count >= MaxDepth) return;

        switch (tag)
        {
            case "blockquote":
                EndParagraph();
                var quote = new Section
                {
                    BorderBrush = (Brush)Application.Current.FindResource("LineBrush"),
                    BorderThickness = new Thickness(2, 0, 0, 0),
                    Padding = new Thickness(8, 0, 0, 0),
                    Margin = new Thickness(4, 0, 0, 6),
                };
                Blocks.Add(quote);
                _blocks.Push((tag, quote));
                return;
            case "ul" or "ol":
                EndParagraph();
                var list = new List
                {
                    MarkerStyle = tag == "ol" ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
                    Margin = new Thickness(0, 0, 0, 6),
                    Padding = new Thickness(18, 0, 0, 0),
                };
                Blocks.Add(list);
                _blocks.Push((tag, list));
                return;
            case "li":
                EndParagraph();
                if (_blocks.Peek().Container is List owner)
                {
                    var item = new ListItem();
                    owner.ListItems.Add(item);
                    _blocks.Push((tag, item));
                }
                else
                {
                    AddText("• ", collapse: false);
                }
                return;
        }

        Span span = tag switch
        {
            "b" or "strong" => new Bold(),
            "i" or "em" => new Italic(),
            "u" or "ins" => new Underline(),
            "s" or "strike" or "del" => new Span { TextDecorations = TextDecorations.Strikethrough },
            "mark" => new Span { Background = new SolidColorBrush(Color.FromRgb(0x4A, 0x40, 0x10)) },
            "small" => new Span { FontSize = 10 },
            "big" => new Span { FontSize = 13.5 },
            "sub" => new Span { BaselineAlignment = BaselineAlignment.Subscript, FontSize = 9.5 },
            "sup" => new Span { BaselineAlignment = BaselineAlignment.Superscript, FontSize = 9.5 },
            "code" => new Span { FontFamily = new FontFamily("Consolas") },
            "a" when href is not null => Link(href),
            _ => new Span(),
        };
        Inlines.Add(span);
        _inlines.Push((tag, span));
    }

    private void Close(string tag)
    {
        switch (tag)
        {
            case "p" or "div" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6":
                EndParagraph();
                return;
            case "pre":
                EndParagraph();
                _pre = false;
                return;
            case "blockquote" or "ul" or "ol" or "li":
                if (!_blocks.Any(b => b.Tag == tag)) return;
                EndParagraph();
                while (_blocks.Count > 1)
                    if (_blocks.Pop().Tag == tag) break;
                return;
        }
        // An inline closes everything opened inside it; a stray closing tag is ignored.
        if (!_inlines.Any(s => s.Tag == tag)) return;
        while (_inlines.Count > 0)
            if (_inlines.Pop().Tag == tag) break;
    }

    // --------------------------------------------------------------- building

    private BlockCollection Blocks => _blocks.Peek().Container switch
    {
        FlowDocument d => d.Blocks,
        Section s => s.Blocks,
        ListItem li => li.Blocks,
        List l => NewItem(l).Blocks,   // text straight inside <ul>
        _ => _doc.Blocks,
    };

    private static ListItem NewItem(List list)
    {
        var item = new ListItem();
        list.ListItems.Add(item);
        return item;
    }

    private InlineCollection Inlines => _inlines.Count > 0 ? _inlines.Peek().Span.Inlines : Paragraph().Inlines;

    private Paragraph Paragraph()
    {
        if (_para is null)
        {
            _para = new Paragraph { Margin = new Thickness(0, 0, 0, 6) };
            Blocks.Add(_para);
        }
        return _para;
    }

    private void EndParagraph()
    {
        _inlines.Clear();
        _para = null;
    }

    /// <summary>A line break; runs of them stop at one empty line ("&lt;br&gt;&lt;br&gt;&lt;br&gt;" is common).</summary>
    private void Break()
    {
        if (TrailingBreaks() >= 2) return;
        Inlines.Add(new LineBreak());
    }

    private int TrailingBreaks()
    {
        if (_para is null) return 2;   // nothing on this paragraph yet: a break would only add space
        var count = 0;
        for (var inline = _para.Inlines.LastInline; inline is LineBreak; inline = inline.PreviousInline) count++;
        return count;
    }

    private void AddText(string text, bool collapse)
    {
        if (collapse)
        {
            text = Spaces().Replace(text, " ");
            if (_para is null || _para.Inlines.LastInline is null or LineBreak) text = text.TrimStart();
        }
        if (text.Length == 0) return;
        Inlines.Add(new Run(text));
    }

    private static Hyperlink Link(string href)
    {
        var link = new Hyperlink
        {
            Foreground = (Brush)Application.Current.FindResource("AccentBrush"),
            ToolTip = href,
            Cursor = System.Windows.Input.Cursors.Hand,
        };
        link.Click += (_, _) =>
        {
            if (!Uri.TryCreate(href, UriKind.Absolute, out var uri) ||
                uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) return;
            try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }
        };
        return link;
    }
}
