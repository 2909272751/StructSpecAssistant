using HtmlAgilityPack;

namespace StructSpecAssistant.Core;

public static class HtmlDocumentEncoding
{
    public static string EnsureUtf8Meta(string html)
    {
        var document = new HtmlDocument();
        document.LoadHtml(html);
        var head = document.DocumentNode.SelectSingleNode("//head");
        if (head is null)
        {
            head = document.CreateElement("head");
            var htmlNode = document.DocumentNode.Descendants("html").FirstOrDefault();
            if (htmlNode is null)
                document.DocumentNode.PrependChild(head);
            else
                htmlNode.PrependChild(head);
        }

        var meta = head.SelectSingleNode("./meta[@charset]");
        if (meta is null)
        {
            meta = document.CreateElement("meta");
            head.PrependChild(meta);
        }
        meta.SetAttributeValue("charset", "utf-8");
        return document.DocumentNode.OuterHtml;
    }
}
