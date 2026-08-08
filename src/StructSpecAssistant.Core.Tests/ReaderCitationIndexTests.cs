using System.Text;
using StructSpecAssistant.Core;
using Xunit;

namespace StructSpecAssistant.Core.Tests;

/// <summary>ReaderCitationIndex 索引层测试：解码、缓存失效、严格前缀、条号规范化、跨书隔离与地址排序。</summary>
public sealed class ReaderCitationIndexTests
{
    private static async Task<ReaderCitationIndex> CreateIndexAsync(
        IReadOnlyList<(string StandardName, string SourcePath, IReadOnlyList<(string ClauseNo, string Anchor)> Clauses)> standards)
    {
        var root = Path.Combine(Path.GetTempPath(), "StructSpecAssistant.ReaderCitationIndexTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var database = new LibraryDatabase(Path.Combine(root, "library.sqlite"));
        var cacheDir = Path.Combine(root, "reader-cache");
        Directory.CreateDirectory(cacheDir);
        var index = 0;
        foreach (var (name, sourcePath, clauses) in standards)
        {
            var html = BuildHtml(name, sourcePath, clauses);
            await File.WriteAllTextAsync(Path.Combine(cacheDir, $"standard{index++}.html"), html, new UTF8Encoding(false));
        }
        return new ReaderCitationIndex(database);
    }

    private static string BuildHtml(string standardName, string sourcePath, IReadOnlyList<(string ClauseNo, string Anchor)> clauses)
    {
        var sb = new StringBuilder();
        sb.Append("<!doctype html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\"><title>")
            .Append(standardName)
            .Append("</title></head><body><main><h1 class=\"book-title\">")
            .Append(standardName)
            .Append(" · 连续原文</h1>");
        sb.Append("<section class=\"source-page\" id=\"reader-page-1\" data-source=\"")
            .Append(sourcePath)
            .Append("\" data-position=\"1\" data-total=\"1\">");
        sb.Append("<article><div class=\"organized-view\">");
        foreach (var (clauseNo, anchor) in clauses)
            sb.Append("<p id=\"r1-").Append(anchor).Append("\">").Append(clauseNo).Append(" 条文正文。</p>");
        sb.Append("</div></article></section></main></body></html>");
        return sb.ToString();
    }

    /// <summary>构建带多个 source-page 的文档：position 提供自然页序，页内条文 id 带 r{position}- 前缀。</summary>
    private static string BuildMultiPageHtml(
        string standardName,
        params (string SourcePath, int Position, IReadOnlyList<(string ClauseNo, string Text, string Anchor)> Clauses)[] pages)
    {
        var sb = new StringBuilder();
        sb.Append("<!doctype html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\"><title>")
            .Append(standardName)
            .Append("</title></head><body><main><h1 class=\"book-title\">")
            .Append(standardName)
            .Append(" · 连续原文</h1>");
        foreach (var (sourcePath, position, clauses) in pages)
        {
            sb.Append("<section class=\"source-page\" id=\"reader-page-").Append(position)
                .Append("\" data-source=\"").Append(sourcePath)
                .Append("\" data-position=\"").Append(position).Append("\" data-total=\"")
                .Append(pages.Length).Append("\">");
            sb.Append("<article><div class=\"organized-view\">");
            foreach (var (clauseNo, text, anchor) in clauses)
                sb.Append("<p id=\"r").Append(position).Append("-").Append(anchor).Append("\">")
                    .Append(clauseNo).Append(' ').Append(text).Append("</p>");
            sb.Append("</div></article></section>");
        }
        sb.Append("</main></body></html>");
        return sb.ToString();
    }

    private static HashSet<string> Keys(params string[] values) => new(values, StringComparer.Ordinal);

    [Fact]
    public async Task FindExactReturnsOriginalDataSourceAndUnprefixedAnchor()
    {
        var index = await CreateIndexAsync(
        [
            ("混凝土结构设计规范", "content/混凝土结构设计规范/11.html", [("11.3.6", "clause-11-3-6")])
        ]);

        var hits = await index.FindExactAsync(Keys("混凝土结构设计规范"), "11.3.6");
        var hit = Assert.Single(hits);
        Assert.Equal("content/混凝土结构设计规范/11.html", hit.SourcePath); // 原始 data-source
        Assert.Equal("clause-11-3-6", hit.Anchor); // 去 rNN- 前缀的实际 id
        Assert.Equal("混凝土结构设计规范", hit.StandardKey);
        Assert.Equal("standard0.html", hit.CacheFileName); // 地址携带承载它的缓存文件名
        Assert.Equal(ReaderSourceRole.MainText, hit.Role);
        Assert.Equal(1, hit.NaturalOrder);
    }

    [Fact]
    public async Task FullWidthAndSpacedClauseNumbersNormalizeToSameHit()
    {
        var index = await CreateIndexAsync(
        [
            ("混凝土结构设计规范", "content/混凝土结构设计规范/11.html", [("11.3.6", "clause-11-3-6")])
        ]);
        var keys = Keys("混凝土结构设计规范");
        Assert.Single(await index.FindExactAsync(keys, "11．3．6"));
        Assert.Single(await index.FindExactAsync(keys, "11. 3. 6"));
        Assert.Single(await index.FindExactAsync(keys, "11.3.6"));
    }

    [Fact]
    public async Task SectionMatchUsesStrictPrefixAndExcludesLookalikes()
    {
        var index = await CreateIndexAsync(
        [
            ("混凝土结构设计规范", "content/混凝土结构设计规范/3.html",
                [("3.4.1", "clause-3-4-1"), ("3.4.2", "clause-3-4-2"), ("3.40", "clause-3-40"), ("13.4", "clause-13-4")])
        ]);

        var hits = await index.FindSectionAsync(Keys("混凝土结构设计规范"), "3.4");
        Assert.Equal(2, hits.Count);
        Assert.All(hits, item => Assert.StartsWith("3.4.", item.ClauseNo, StringComparison.Ordinal));
        Assert.DoesNotContain(hits, item => item.ClauseNo is "3.40" or "13.4");
    }

    [Fact]
    public async Task RangeMatchCollectsAllRequestedNumbersInOrder()
    {
        var index = await CreateIndexAsync(
        [
            ("混凝土结构设计规范", "content/混凝土结构设计规范/3.html",
                [("3.4.6", "clause-3-4-6"), ("3.4.2", "clause-3-4-2"), ("3.4.4", "clause-3-4-4")])
        ]);

        var hits = await index.FindRangeAsync(Keys("混凝土结构设计规范"), ["3.4.2", "3.4.4", "3.4.6"]);
        Assert.Equal(3, hits.Count);
        Assert.Equal(["3.4.2", "3.4.4", "3.4.6"], hits.Select(item => item.ClauseNo).ToList());
    }

    [Fact]
    public async Task SameClauseNumberAcrossStandardsStaysSeparate()
    {
        var index = await CreateIndexAsync(
        [
            ("混凝土结构设计规范", "content/混凝土结构设计规范/6.html", [("6.3.3", "clause-6-3-3")]),
            ("建筑抗震设计规范", "content/建筑抗震设计规范/6.html", [("6.3.3", "clause-6-3-3")])
        ]);

        var hits = await index.FindExactAsync(Keys("混凝土结构设计规范"), "6.3.3");
        var hit = Assert.Single(hits);
        Assert.Equal("混凝土结构设计规范", hit.StandardKey);
        Assert.Contains("混凝土结构设计规范", hit.SourcePath, StringComparison.Ordinal);
        Assert.DoesNotContain("建筑抗震设计规范", hit.SourcePath, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SnapshotInvalidatesWhenFileContentAndStampChange()
    {
        var root = Path.Combine(Path.GetTempPath(), "StructSpecAssistant.ReaderCitationIndexTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var database = new LibraryDatabase(Path.Combine(root, "library.sqlite"));
        var cacheDir = Path.Combine(root, "reader-cache");
        Directory.CreateDirectory(cacheDir);
        var file = Path.Combine(cacheDir, "s.html");
        await File.WriteAllTextAsync(
            file,
            BuildHtml("混凝土结构设计规范", "content/混凝土结构设计规范/11.html", [("11.3.6", "clause-11-3-6")]),
            new UTF8Encoding(false));
        var index = new ReaderCitationIndex(database);
        var keys = Keys("混凝土结构设计规范");
        Assert.Single(await index.FindExactAsync(keys, "11.3.6"));

        // 文件内容、长度与最后写入时间都变化 → 快照必须失效并重建。
        await Task.Delay(15);
        await File.WriteAllTextAsync(
            file,
            BuildHtml("混凝土结构设计规范", "content/混凝土结构设计规范/11.html", [("11.3.7", "clause-11-3-7")]),
            new UTF8Encoding(false));
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(2));

        Assert.Empty(await index.FindExactAsync(keys, "11.3.6"));
        Assert.Single(await index.FindExactAsync(keys, "11.3.7"));
    }

    [Fact]
    public async Task EmptyReaderCacheYieldsNoHitsAndNoIdentity()
    {
        var root = Path.Combine(Path.GetTempPath(), "StructSpecAssistant.ReaderCitationIndexTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var database = new LibraryDatabase(Path.Combine(root, "library.sqlite"));
        var index = new ReaderCitationIndex(database);

        Assert.Empty(await index.FindExactAsync(null, "11.3.6"));
        var keys = await index.MatchStandardKeysAsync("混凝土结构设计规范", null, null);
        Assert.Empty(keys);
    }

    [Fact]
    public async Task HtmlEncodedTitleAndDataSourceAreDecodedBeforeIdentityAndAddress()
    {
        // ContinuousReaderCompiler 输出中 title/data-source 为 HTML 实体编码：
        // 不先解码，真实中文文件夹键与引用身份永不相等（SPEC 明确要求的身份边界）。
        var root = Path.Combine(Path.GetTempPath(), "StructSpecAssistant.ReaderCitationIndexTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var database = new LibraryDatabase(Path.Combine(root, "library.sqlite"));
        var cacheDir = Path.Combine(root, "reader-cache");
        Directory.CreateDirectory(cacheDir);
        var html = """
            <html><head><meta charset="utf-8"><title>&#28151;&#20957;&#22303;&#32467;&#26500;&#35774;&#35745;&#35268;&#33539;[&#38468;&#26465;&#25991;&#35828;&#26126;]</title></head>
            <body><main><h1 class="book-title">&#28151;&#20957;&#22303;&#32467;&#26500;&#35774;&#35745;&#35268;&#33539;[&#38468;&#26465;&#25991;&#35828;&#26126;] · 连续原文</h1>
            <section class="source-page" data-source="content/&#28151;&#20957;&#22303;&#32467;&#26500;&#35774;&#35745;&#35268;&#33539;[&#38468;&#26465;&#25991;&#35828;&#26126;]/11.html" data-position="1" data-total="1">
            <p id="r1-clause-11-3-6">11.3.6 条文正文。</p>
            </section></main></body></html>
            """;
        await File.WriteAllTextAsync(Path.Combine(cacheDir, "encoded.html"), html, new UTF8Encoding(false));
        var index = new ReaderCitationIndex(database);

        var keys = await index.MatchStandardKeysAsync("混凝土结构设计规范", null, null);
        Assert.Contains("混凝土结构设计规范[附条文说明]", keys);

        var addresses = await index.ResolveExactAddressAsync(keys, "11.3.6");
        var address = Assert.Single(addresses);
        Assert.Equal("混凝土结构设计规范[附条文说明]", address.StandardKey);
        Assert.Equal("content/混凝土结构设计规范[附条文说明]/11.html", address.SourcePath);
        Assert.Equal("clause-11-3-6", address.Anchor);
        Assert.Equal("encoded.html", address.CacheFileName);
    }

    [Fact]
    public async Task SameKeyAcrossMultipleCacheFilesMapsToExactlyOneFile()
    {
        // 同一标准键对应两个缓存文件（重复编译副本）：每个 data-source 必须映射到
        // 恰好一个文件，确定性选取字典序最小者，绝不因文件数导致地址不稳定。
        var root = Path.Combine(Path.GetTempPath(), "StructSpecAssistant.ReaderCitationIndexTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var database = new LibraryDatabase(Path.Combine(root, "library.sqlite"));
        var cacheDir = Path.Combine(root, "reader-cache");
        Directory.CreateDirectory(cacheDir);
        var html = BuildMultiPageHtml(
            "混凝土结构设计规范[附条文说明]",
            ("content/混凝土结构设计规范[附条文说明]/11.html", 1, [("11.3.6", "正文", "clause-11-3-6")]));
        await File.WriteAllTextAsync(Path.Combine(cacheDir, "b2.html"), html, new UTF8Encoding(false));
        await File.WriteAllTextAsync(Path.Combine(cacheDir, "a1.html"), html, new UTF8Encoding(false));
        var index = new ReaderCitationIndex(database);

        var keys = await index.MatchStandardKeysAsync("混凝土结构设计规范", null, null);
        Assert.Single(keys);
        var addresses = await index.ResolveExactAddressAsync(keys, "11.3.6");
        var address = Assert.Single(addresses);
        Assert.Equal("a1.html", address.CacheFileName); // 字典序最小文件
        Assert.Equal("content/混凝土结构设计规范[附条文说明]/11.html", address.SourcePath);
    }

    [Fact]
    public async Task DuplicateClauseChoosesMainTextThenLowestNaturalOrder()
    {
        // 同条号在同一文档重复出现（正文页在前、条文说明页在后）：
        // SPEC 规则 4 —— 角色优先 MainText > Commentary，再按最低自然页序。
        var root = Path.Combine(Path.GetTempPath(), "StructSpecAssistant.ReaderCitationIndexTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var database = new LibraryDatabase(Path.Combine(root, "library.sqlite"));
        var cacheDir = Path.Combine(root, "reader-cache");
        Directory.CreateDirectory(cacheDir);
        var html = BuildMultiPageHtml(
            "混凝土结构设计规范[附条文说明]",
            ("content/混凝土结构设计规范[附条文说明]/84646_2438396.html", 57,
                [("11.3.6", "框架梁的钢筋配置应符合下列规定：", "clause-11-3-6")]),
            ("content/混凝土结构设计规范[附条文说明]/84646_2438396_2438449_2438452.html", 141,
                [("11.3.6", "本规范在非抗震和抗震框架梁…参考国外经验制定的…", "clause-11-3-6")]));
        await File.WriteAllTextAsync(Path.Combine(cacheDir, "concrete.html"), html, new UTF8Encoding(false));
        var index = new ReaderCitationIndex(database);

        var keys = await index.MatchStandardKeysAsync("混凝土结构设计规范", null, null);
        var addresses = await index.ResolveExactAddressAsync(keys, "11.3.6");

        Assert.Equal(2, addresses.Count);
        Assert.Equal(ReaderSourceRole.MainText, addresses[0].SourceRole); // 正文优先
        Assert.Equal(57, addresses[0].NaturalOrder);
        Assert.Equal("content/混凝土结构设计规范[附条文说明]/84646_2438396.html", addresses[0].SourcePath);
        Assert.Equal(ReaderSourceRole.Commentary, addresses[1].SourceRole);
        Assert.Equal(141, addresses[1].NaturalOrder);
        Assert.All(addresses, address => Assert.Equal("clause-11-3-6", address.Anchor));
    }

    [Fact]
    public void RevisionAndContentsDocumentsAreNeverPretendedMainText()
    {
        // 修订/目录文档：分类为 Revision/Contents，绝不假装 MainText（SPEC 保守分类）。
        Assert.Equal(ReaderSourceRole.Revision, ReaderSourceRoleClassifier.ClassifyDocument("建筑抗震设计规范（局部修订条文征求意见稿）"));
        Assert.Equal(ReaderSourceRole.Contents, ReaderSourceRoleClassifier.ClassifyDocument("总目录"));
        Assert.Equal(ReaderSourceRole.Commentary, ReaderSourceRoleClassifier.ClassifyDocument("混凝土结构设计规范[附条文说明]"));
        Assert.Equal(ReaderSourceRole.MainText, ReaderSourceRoleClassifier.ClassifyDocument("混凝土结构设计规范"));
    }
}
