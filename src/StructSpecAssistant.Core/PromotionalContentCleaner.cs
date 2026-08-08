using HtmlAgilityPack;
using System.Text.RegularExpressions;

namespace StructSpecAssistant.Core;

public static partial class PromotionalContentCleaner
{
    public static string Clean(string html, out int removedBlocks)
    {
        var document = new HtmlDocument();
        document.LoadHtml(html);
        removedBlocks = 0;

        var candidates = document.DocumentNode
            .Descendants()
            .Where(node => node.Name is "div" or "p" or "aside" or "section")
            .ToList();
        foreach (var node in candidates)
        {
            if (node.ParentNode is null) continue;
            var classes = node.GetAttributeValue("class", string.Empty);
            var text = Normalize(node.InnerText);
            if (!IsPromotional(classes, text)) continue;
            node.Remove();
            removedBlocks++;
        }
        return HtmlDocumentEncoding.EnsureUtf8Meta(document.DocumentNode.OuterHtml);
    }

    private static bool IsPromotional(string classes, string text)
    {
        if (classes.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Any(value => value.Equals("head-statement", StringComparison.OrdinalIgnoreCase) ||
                          value.Equals("advertisement", StringComparison.OrdinalIgnoreCase) ||
                          value.Equals("ad-banner", StringComparison.OrdinalIgnoreCase)))
            return true;
        if (text.Contains("jianbiaoku.com", StringComparison.OrdinalIgnoreCase)) return true;
        if (text.Contains("建标库", StringComparison.Ordinal) &&
            (text.Contains("客户端", StringComparison.Ordinal) ||
             text.Contains("规范资源", StringComparison.Ordinal) ||
             text.Contains("APP", StringComparison.OrdinalIgnoreCase)))
            return true;
        return PromotionRegex().IsMatch(text);
    }

    private static string Normalize(string text) =>
        WhitespaceRegex().Replace(HtmlEntity.DeEntitize(text), " ").Trim();

    [GeneratedRegex(
        "(提供更全面更及时的规范资源|下载.{0,12}客户端|关注.{0,12}公众号|扫码.{0,12}(关注|下载)|手机APP版)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PromotionRegex();

    [GeneratedRegex("\\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();
}
