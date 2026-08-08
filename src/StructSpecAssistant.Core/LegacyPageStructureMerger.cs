using HtmlAgilityPack;

namespace StructSpecAssistant.Core;

public static class LegacyPageStructureMerger
{
    public static string Merge(
        string currentHtml,
        string decodedHtml,
        out int appendedTables,
        out int appendedImages)
    {
        var current = new HtmlDocument();
        current.LoadHtml(currentHtml);
        var decoded = new HtmlDocument();
        decoded.LoadHtml(decodedHtml);

        foreach (var previousRecovery in current.DocumentNode
                     .SelectNodes("//*[@data-recovery='decoded-static-structure']")
                     ?.ToList() ?? [])
            previousRecovery.Remove();

        var existingTableText = current.DocumentNode.Descendants("table")
            .Select(NormalizeText)
            .Where(value => value.Length > 0)
            .ToHashSet(StringComparer.Ordinal);
        var existingImageSources = current.DocumentNode.Descendants("img")
            .Select(node => node.GetAttributeValue("src", string.Empty).Trim())
            .Where(value => value.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var recovered = current.CreateElement("section");
        recovered.SetAttributeValue("class", "legacy-recovered-visuals");
        recovered.SetAttributeValue("data-recovery", "decoded-static-structure");
        appendedTables = 0;
        appendedImages = 0;

        foreach (var table in decoded.DocumentNode.Descendants("table").ToList())
        {
            var text = NormalizeText(table);
            if (text.Length == 0 || existingTableText.Contains(text)) continue;
            var clone = HtmlNode.CreateNode(table.OuterHtml);
            clone.Attributes.Remove("id");
            if (clone.SelectSingleNode(".//caption") is null)
            {
                var context = FindTableContext(table);
                if (context.Length > 0)
                    clone.PrependChild(HtmlNode.CreateNode($"<caption>{HtmlEntity.Entitize(context)}</caption>"));
            }
            recovered.AppendChild(clone);
            existingTableText.Add(text);
            appendedTables++;
        }

        foreach (var image in decoded.DocumentNode.Descendants("img").ToList())
        {
            var source = image.GetAttributeValue("src", string.Empty).Trim();
            if (source.Length == 0 || existingImageSources.Contains(source)) continue;
            var wrapper = current.CreateElement("figure");
            wrapper.SetAttributeValue("class", "legacy-recovered-figure");
            var clone = HtmlNode.CreateNode(image.OuterHtml);
            clone.Attributes.Remove("id");
            wrapper.AppendChild(clone);
            recovered.AppendChild(wrapper);
            existingImageSources.Add(source);
            appendedImages++;
        }

        if (appendedTables == 0 && appendedImages == 0)
            return HtmlDocumentEncoding.EnsureUtf8Meta(current.DocumentNode.OuterHtml);

        var body = current.DocumentNode.SelectSingleNode("//body") ?? current.DocumentNode;
        var heading = current.CreateElement("h4");
        heading.SetAttributeValue("class", "legacy-recovered-heading");
        heading.InnerHtml = "本页恢复的原始表格与公式图";
        recovered.PrependChild(heading);
        body.AppendChild(recovered);
        return HtmlDocumentEncoding.EnsureUtf8Meta(current.DocumentNode.OuterHtml);
    }

    private static string NormalizeText(HtmlNode node) =>
        HtmlEntity.DeEntitize(node.InnerText)
            .Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .Trim();

    private static string FindTableContext(HtmlNode table)
    {
        var cursor = table.PreviousSibling;
        while (cursor is not null)
        {
            var text = string.Join(
                " ",
                HtmlEntity.DeEntitize(cursor.InnerText)
                    .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            if (text.Length > 0) return text.Length > 160 ? text[..160] : text;
            cursor = cursor.PreviousSibling;
        }
        return string.Empty;
    }
}
