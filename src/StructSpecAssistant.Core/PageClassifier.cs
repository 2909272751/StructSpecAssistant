using HtmlAgilityPack;
using System.Text.RegularExpressions;

namespace StructSpecAssistant.Core;

public static partial class PageClassifier
{
    public static (PageKind Kind, string Title, string PlainText, string Reason) Classify(string sanitizedHtml, string fallbackTitle)
    {
        var document = new HtmlDocument();
        document.LoadHtml(sanitizedHtml);
        var title = HtmlEntity.DeEntitize(document.DocumentNode.SelectSingleNode("//title")?.InnerText ?? fallbackTitle).Trim();
        var text = WhitespaceRegex().Replace(HtmlEntity.DeEntitize(document.DocumentNode.InnerText), " ").Trim();
        var links = document.DocumentNode.Descendants("a").ToList();
        var documentLinks = links.Count(link => link.GetAttributeValue("href", string.Empty).Contains(".pdf", StringComparison.OrdinalIgnoreCase));

        if (text.Length < 20) return (PageKind.SystemPlaceholder, title, text, "页面没有可用正文，判定为系统占位页。");
        if (documentLinks >= 5 || (links.Count >= 12 && PdfNameRegex().IsMatch(text)))
            return (PageKind.ResourceCatalogue, title, text, "页面主要由图集或 PDF 资源链接组成。");
        if (FrontMatterRegex().IsMatch(text))
            return (PageKind.DocumentFrontMatter, title, text, "页面是规范封面、前言或修订说明，不包含可精确引用的条文号。");
        if (ClauseLikeRegex().IsMatch(text))
            return (PageKind.NeedsParserRule, title, text, "页面仍含疑似条文编号但未被解析，需要补充该版式规则。");
        return (PageKind.SupplementaryContent, title, text,
            SupplementaryRegex().IsMatch($"{title} {text}")
                ? "页面属于附录、术语符号、标准名录或条文说明等非独立编号资料。"
                : "页面有可浏览正文，但没有可安全构造的独立条文编号，作为说明资料保留。");
    }

    [GeneratedRegex("\\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex("\\.pdf\\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PdfNameRegex();

    [GeneratedRegex("中华人民共和国(?:国家|行业)标准|局部修订说明|^前言|编制说明|修订说明|本(?:规范|标准|规程)用词|引用标准名录|^条文说明", RegexOptions.CultureInvariant)]
    private static partial Regex FrontMatterRegex();

    [GeneratedRegex("(?:^|\\s)(?:\\d{1,2}|[A-Za-z])(?:[.\\uff0e]\\d{1,3}){2,4}[A-Za-z]?(?:[、,，~～—-](?:\\d{1,2}|[A-Za-z])(?:[.\\uff0e]\\d{1,3}){2,4}[A-Za-z]?)?", RegexOptions.CultureInvariant)]
    private static partial Regex ClauseLikeRegex();

    [GeneratedRegex("附录|附表|术语|符号|名录|说明|索引|试验记录|计算表", RegexOptions.CultureInvariant)]
    private static partial Regex SupplementaryRegex();
}
