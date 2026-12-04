using System.Net;
using System.Text.RegularExpressions;

namespace EZListener.Core;

public enum HtmlTokenKind { Text, Open, Close }

/// <summary>One piece of sanitised HTML. Tag is always a whitelisted name; Href is set only on a safe link.</summary>
public sealed record HtmlToken(HtmlTokenKind Kind, string Tag = "", string Text = "", string? Href = null);

/// <summary>
/// Whitelist sanitiser for the HTML in podcast descriptions. The result is a flat token list for
/// a renderer that builds native WPF elements: no HTML ever reaches a browser engine.
/// <list type="bullet">
/// <item>Whitelisted tags pass, with every attribute dropped (except a link's http/https href).</item>
/// <item>Dangerous elements (script, style, iframe…) are removed together with their content.</item>
/// <item>Other real HTML elements (img, font, table…) lose the tag and keep their text; block-level
/// ones still break the line. A link whose address is not http/https keeps its text only.</item>
/// <item>Anything else that looks like a tag is shown as the text it is: the descriptions use
/// "&lt;artist, song&gt;" and "&lt;A pirate I was meant to be&gt;" as plain words.</item>
/// </list>
/// </summary>
public static partial class SafeHtml
{
    public static readonly IReadOnlySet<string> Allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "p", "div", "br", "hr", "h1", "h2", "h3", "h4", "h5", "h6",
        "b", "strong", "i", "em", "u", "s", "strike", "del", "ins", "mark", "small", "big", "sub", "sup",
        "code", "pre", "blockquote", "ul", "ol", "li", "span", "a",
    };

    /// <summary>Elements whose content must not be shown either.</summary>
    private static readonly HashSet<string> Dangerous = new(StringComparer.OrdinalIgnoreCase)
    {
        "script", "style", "iframe", "frame", "frameset", "object", "embed", "applet", "svg", "math",
        "template", "noscript", "noembed", "noframes", "textarea", "title", "head", "xml", "select", "option",
    };

    /// <summary>HTML elements outside the whitelist that end a line: rendered as a paragraph break.</summary>
    private static readonly HashSet<string> OtherBlocks = new(StringComparer.OrdinalIgnoreCase)
    {
        "table", "thead", "tbody", "tfoot", "tr", "caption", "dl", "dt", "dd", "center", "section", "article",
        "header", "footer", "nav", "aside", "main", "address", "details", "summary", "figure", "figcaption",
        "fieldset", "legend", "form", "body", "html", "dialog",
    };

    /// <summary>HTML elements outside the whitelist whose tag is dropped and whose text is kept.</summary>
    private static readonly HashSet<string> OtherInline = new(StringComparer.OrdinalIgnoreCase)
    {
        "img", "font", "td", "th", "abbr", "acronym", "cite", "q", "dfn", "kbd", "samp", "var", "tt", "time",
        "label", "input", "button", "link", "meta", "base", "wbr", "picture", "source", "video", "audio", "track",
        "canvas", "map", "area", "col", "colgroup", "bdi", "bdo", "data", "ruby", "rt", "rp", "nobr", "marquee",
        "blink", "output", "progress", "meter", "optgroup", "datalist", "param", "basefont", "image",
    };

    /// <summary>Elements that never have content (or a closing tag).</summary>
    public static readonly IReadOnlySet<string> Void = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "br", "hr" };

    [GeneratedRegex(@"\G<(/?)([a-zA-Z][a-zA-Z0-9]*)(\s[^<>]*)?/?>", RegexOptions.CultureInvariant)]
    private static partial Regex TagPattern();

    [GeneratedRegex(@"\bhref\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s""'>]+))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HrefPattern();

    public static List<HtmlToken> Tokenize(string html)
    {
        var tokens = new List<HtmlToken>();
        var text = new System.Text.StringBuilder();
        var i = 0;

        void FlushText()
        {
            if (text.Length == 0) return;
            tokens.Add(new HtmlToken(HtmlTokenKind.Text, Text: WebUtility.HtmlDecode(text.ToString())));
            text.Clear();
        }

        while (i < html.Length)
        {
            var lt = html.IndexOf('<', i);
            if (lt < 0)
            {
                text.Append(html, i, html.Length - i);
                break;
            }
            text.Append(html, i, lt - i);
            i = lt;

            // Comments, doctype and processing instructions: dropped.
            if (html.AsSpan(i).StartsWith("<!--"))
            {
                var end = html.IndexOf("-->", i + 4, StringComparison.Ordinal);
                i = end < 0 ? html.Length : end + 3;
                continue;
            }
            if (html.AsSpan(i).StartsWith("<!") || html.AsSpan(i).StartsWith("<?"))
            {
                var end = html.IndexOf('>', i);
                i = end < 0 ? html.Length : end + 1;
                continue;
            }

            var m = TagPattern().Match(html, i);
            if (!m.Success)
            {
                text.Append('<');   // a lone "<" is just a character
                i++;
                continue;
            }

            var closing = m.Groups[1].Value.Length > 0;
            var name = m.Groups[2].Value.ToLowerInvariant();
            var attributes = m.Groups[3].Value;

            if (Dangerous.Contains(name))
            {
                // Skip the element and all of its content, up to its own closing tag.
                i = m.Index + m.Length;
                if (!closing && !m.Value.EndsWith("/>", StringComparison.Ordinal))
                {
                    var close = Regex.Match(html[i..], $@"</\s*{name}\s*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                    i = close.Success ? i + close.Index + close.Length : html.Length;
                }
                continue;
            }

            if (OtherBlocks.Contains(name) || OtherInline.Contains(name))
            {
                if (OtherBlocks.Contains(name))
                {
                    FlushText();
                    tokens.Add(new HtmlToken(closing ? HtmlTokenKind.Close : HtmlTokenKind.Open, "div"));
                }
                i = m.Index + m.Length;
                continue;
            }

            if (!Allowed.Contains(name))
            {
                text.Append(m.Value);   // not markup we know: show it as written
                i = m.Index + m.Length;
                continue;
            }

            string? href = null;
            if (name == "a" && !closing)
            {
                href = SafeLink(attributes);
                if (href is null)
                {
                    // "<A pirate I was meant to be>" is a title, not a link: show it. A real link
                    // with an unsafe address (javascript:, file:…) keeps only its text.
                    if (!HrefPattern().IsMatch(attributes)) text.Append(m.Value);
                    i = m.Index + m.Length;
                    continue;
                }
            }

            FlushText();
            tokens.Add(new HtmlToken(closing ? HtmlTokenKind.Close : HtmlTokenKind.Open, name, Href: href));
            i = m.Index + m.Length;
        }

        FlushText();
        return tokens;
    }

    /// <summary>An absolute http or https address from the attributes, or null.</summary>
    private static string? SafeLink(string attributes)
    {
        var m = HrefPattern().Match(attributes);
        if (!m.Success) return null;
        var raw = WebUtility.HtmlDecode(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value).Trim();
        return Uri.TryCreate(raw, UriKind.Absolute, out var uri) &&
               (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? uri.AbsoluteUri
            : null;
    }
}
