using HtmlAgilityPack;
using System.Text.RegularExpressions;

namespace StructSpecAssistant.Core;

public static partial class ClauseParser
{
    public static (string Html, IReadOnlyList<(string ClauseNo, string Body, string Anchor, bool NeedsReview)> Clauses) Parse(string sanitizedHtml)
    {
        var document = new HtmlDocument();
        document.LoadHtml(sanitizedHtml);
        var clauses = new List<(string ClauseNo, string Body, string Anchor, bool NeedsReview)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        (string ClauseNo, string Anchor, List<string> Parts)? current = null;

        foreach (var node in EnumerateTextBlocks(document))
        {
            var text = Normalize(node.InnerText);
            if (string.IsNullOrWhiteSpace(text)) continue;
            var match = ClauseStartRegex().Match(text);
            if (match.Success)
            {
                FlushCurrent(clauses, current);
                var clauseNo = match.Groups["number"].Value;
                var anchor = CreateAnchor(clauseNo);
                if (!seen.Add(anchor))
                {
                    current = null;
                    continue;
                }
                node.SetAttributeValue("id", anchor);
                current = (clauseNo, anchor, [text]);
                continue;
            }

            // A new section heading ends the preceding clause even when its CHM page
            // does not expose a numbered clause element for that heading.
            if (current is not null && IsSectionHeading(node, text))
            {
                FlushCurrent(clauses, current);
                current = null;
                continue;
            }

            // Paragraphs/list items/table cells following a clause number are a
            // continuation of that clause, not independent unanchored text.
            current?.Parts.Add(text);
        }

        FlushCurrent(clauses, current);
        if (clauses.Count == 0)
            ParsePlainTextBody(document, clauses, seen);
        return (document.DocumentNode.OuterHtml, clauses);
    }

    // Some CHM pages are intentionally flattened to plain text by the sanitizer. They
    // no longer have paragraph/div nodes, so reconstruct safe paragraph elements from
    // their visible lines and attach the same stable clause anchors used by rich HTML.
    private static void ParsePlainTextBody(HtmlDocument document,
        List<(string ClauseNo, string Body, string Anchor, bool NeedsReview)> clauses,
        HashSet<string> seen)
    {
        var body = document.DocumentNode.SelectSingleNode("//body") ?? document.DocumentNode;
        var lines = HtmlEntity.DeEntitize(body.InnerText)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(Normalize)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .ToList();
        if (lines.Count == 0) return;

        (string ClauseNo, string Anchor, List<string> Parts)? current = null;
        var rebuilt = new List<(string Text, string? Anchor)>();
        foreach (var line in lines)
        {
            var match = ClauseStartRegex().Match(line);
            if (match.Success)
            {
                FlushCurrent(clauses, current);
                var clauseNo = match.Groups["number"].Value;
                var anchor = CreateAnchor(clauseNo);
                if (!seen.Add(anchor))
                {
                    current = null;
                    rebuilt.Add((line, null));
                    continue;
                }
                current = (clauseNo, anchor, [line]);
                rebuilt.Add((line, anchor));
                continue;
            }

            if (current is not null && SectionHeadingRegex().IsMatch(line))
            {
                FlushCurrent(clauses, current);
                current = null;
            }
            else current?.Parts.Add(line);
            rebuilt.Add((line, null));
        }
        FlushCurrent(clauses, current);
        if (clauses.Count == 0) return;

        body.RemoveAllChildren();
        foreach (var item in rebuilt)
        {
            var paragraph = document.CreateElement("p");
            if (item.Anchor is not null) paragraph.SetAttributeValue("id", item.Anchor);
            paragraph.InnerHtml = HtmlEntity.Entitize(item.Text);
            body.AppendChild(paragraph);
        }
    }

    private static IEnumerable<HtmlNode> EnumerateTextBlocks(HtmlDocument document) =>
        document.DocumentNode.Descendants().Where(node =>
            IsCandidateBlock(node)
            && node.Ancestors().All(ancestor => !IsCandidateBlock(ancestor) || ancestor.Name.Equals("div", StringComparison.OrdinalIgnoreCase))
            && (!node.Name.Equals("div", StringComparison.OrdinalIgnoreCase)
                || !node.Descendants().Any(child => child != node && IsCandidateBlock(child))
                || HasOwnVisibleText(node)));

    private static bool HasOwnVisibleText(HtmlNode node) =>
        node.ChildNodes.Any(child => child.NodeType == HtmlNodeType.Text && !string.IsNullOrWhiteSpace(Normalize(child.InnerText)));

    private static void FlushCurrent(
        List<(string ClauseNo, string Body, string Anchor, bool NeedsReview)> clauses,
        (string ClauseNo, string Anchor, List<string> Parts)? current)
    {
        if (current is null) return;
        var value = current.Value;
        clauses.Add((value.ClauseNo, string.Join("\n", value.Parts), value.Anchor, false));
    }

    private static bool IsSectionHeading(HtmlNode node, string text) =>
        node.Name is "h1" or "h2" or "h3" or "h4"
        || SectionHeadingRegex().IsMatch(text);

    private static string CreateAnchor(string clauseNo)
    {
        var normalized = ClauseAnchorSeparatorRegex().Replace(clauseNo, "-").Trim('-');
        return $"clause-{normalized}";
    }

    private static bool IsCandidateBlock(HtmlNode node) =>
        node.NodeType == HtmlNodeType.Element && node.Name is "p" or "div" or "li" or "td" or "h1" or "h2" or "h3" or "h4";

    private static string Normalize(string value) => WhitespaceRegex().Replace(HtmlEntity.DeEntitize(value), " ").Trim();

    // Main clauses are numeric (for example 5.1.1); appendix clauses use a letter
    // prefix (for example A.1.1 or J.0.1). A section such as A.1 is deliberately
    // excluded: it is a heading, not a citable clause.
    [GeneratedRegex("^(?<number>(?:\\d{1,2}|[A-Za-z])(?:[.\\uff0e]\\d{1,3}){2,4}[A-Za-z]?(?:(?:[、,，~～—-])(?:\\d{1,2}|[A-Za-z])(?:[.\\uff0e]\\d{1,3}){2,4}[A-Za-z]?)*)(?:[\\u3002\\uff0e\\u3000\\s]+|(?=[\\p{L}\\u3400-\\u9fff])|$)", RegexOptions.CultureInvariant)]
    private static partial Regex ClauseStartRegex();

    [GeneratedRegex("\\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex("[^0-9A-Za-z\\u4e00-\\u9fff]+", RegexOptions.CultureInvariant)]
    private static partial Regex ClauseAnchorSeparatorRegex();

    [GeneratedRegex("^第[一二三四五六七八九十百0-9]+[章节]", RegexOptions.CultureInvariant)]
    private static partial Regex SectionHeadingRegex();
}
