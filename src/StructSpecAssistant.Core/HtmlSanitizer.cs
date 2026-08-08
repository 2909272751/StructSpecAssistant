using HtmlAgilityPack;
using System.Net;
using System.Text.RegularExpressions;

namespace StructSpecAssistant.Core;

public static partial class HtmlSanitizer
{
    private static readonly HashSet<string> UnsafeElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "script", "iframe", "object", "embed", "applet", "form", "input", "button", "meta", "base", "link"
    };

    public static string Sanitize(string html)
    {
        var document = new HtmlDocument();
        document.LoadHtml(html);
        foreach (var node in document.DocumentNode.Descendants().ToArray())
        {
            if (UnsafeElements.Contains(node.Name))
            {
                node.Remove();
                continue;
            }

            foreach (var attribute in node.Attributes.ToArray())
            {
                var value = WebUtility.HtmlDecode(attribute.Value).Trim();
                if (attribute.Name.StartsWith("on", StringComparison.OrdinalIgnoreCase)
                    || attribute.Name.Equals("style", StringComparison.OrdinalIgnoreCase)
                    || attribute.Name.Equals("srcdoc", StringComparison.OrdinalIgnoreCase)
                    || attribute.Name.Equals("target", StringComparison.OrdinalIgnoreCase)
                    || IsExternalOrExecutableUrl(value))
                {
                    node.Attributes.Remove(attribute);
                }
            }
        }
        return document.DocumentNode.OuterHtml;
    }

    public static string SanitizeCss(string css)
    {
        var withoutImports = CssImportRegex().Replace(css, string.Empty);
        return CssExternalUrlRegex().Replace(withoutImports, "url()");
    }

    private static bool IsExternalOrExecutableUrl(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        return value.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("vbscript:", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("http:", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("https:", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("//", StringComparison.Ordinal);
    }

    [GeneratedRegex("@import\\s+(?:url\\()?[^;]+;", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CssImportRegex();

    [GeneratedRegex("url\\(\\s*['\\\"]?(?:https?:|//|data:)[^)]+\\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CssExternalUrlRegex();
}
