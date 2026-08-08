using System.Text;
using StructSpecAssistant.Core;
using Xunit;

namespace StructSpecAssistant.Core.Tests;

/// <summary>ReaderCatalog 目录层测试：文档登记、键/名/路径/页数、缓存失效与容错。</summary>
public sealed class ReaderCatalogTests
{
    private static async Task<(string Root, string CacheDir)> CreateCacheRootAsync(params (string FileName, string Html)[] files)
    {
        var root = Path.Combine(Path.GetTempPath(), "StructSpecAssistant.ReaderCatalogTests", Guid.NewGuid().ToString("N"));
        var cacheDir = Path.Combine(root, "reader-cache");
        Directory.CreateDirectory(cacheDir);
        foreach (var (fileName, html) in files)
            await File.WriteAllTextAsync(Path.Combine(cacheDir, fileName), html, new UTF8Encoding(false));
        return (root, cacheDir);
    }

    /// <summary>Compiler 风格输出：title + book-title + 若干 source-page section。</summary>
    private static string BuildHtml(string standardName, params (string SourcePath, string Position, string Total)[] pages)
    {
        var sb = new StringBuilder();
        sb.Append("<!doctype html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\"><title>")
            .Append(standardName)
            .Append("</title></head><body><main><h1 class=\"book-title\">")
            .Append(standardName)
            .Append(" · 连续原文</h1>");
        foreach (var (sourcePath, position, total) in pages)
        {
            sb.Append("<section class=\"source-page\" id=\"reader-page-")
                .Append(position)
                .Append("\" data-source=\"")
                .Append(sourcePath)
                .Append("\" data-position=\"")
                .Append(position)
                .Append("\" data-total=\"")
                .Append(total)
                .Append("\"><div class=\"source-label\">原第 ")
                .Append(position)
                .Append('/')
                .Append(total)
                .Append(" 页</div><article><div class=\"organized-view\">")
                .Append("<p id=\"r")
                .Append(position)
                .Append("-clause-1-0-1\">条文正文。</p>")
                .Append("</div></article></section>");
        }
        sb.Append("</main></body></html>");
        return sb.ToString();
    }

    [Fact]
    public async Task CatalogListsDocumentsWithKeyNameSourcePathsPageCountAndFileName()
    {
        var (_, cacheDir) = await CreateCacheRootAsync(
            ("a1.html", BuildHtml("混凝土结构设计规范",
                ("content/混凝土结构设计规范/11.html", "1", "2"),
                ("content/混凝土结构设计规范/12.html", "2", "2"))),
            ("b2.html", BuildHtml("建筑抗震设计规范",
                ("content/建筑抗震设计规范/5.html", "1", "1"))));
        var catalog = new ReaderCatalog(cacheDir);

        var documents = await catalog.GetDocumentsAsync();
        Assert.Equal(2, documents.Count);

        var concrete = Assert.Single(documents, item => item.Key == "混凝土结构设计规范");
        Assert.Equal("混凝土结构设计规范", concrete.Name);
        Assert.Equal(
            ["content/混凝土结构设计规范/11.html", "content/混凝土结构设计规范/12.html"],
            concrete.SourcePaths);
        Assert.Equal(2, concrete.PageCount);
        Assert.Equal("a1.html", concrete.CacheFileName);
        Assert.Equal("content/混凝土结构设计规范/11.html", concrete.FirstSourcePath);

        var seismic = Assert.Single(documents, item => item.Key == "建筑抗震设计规范");
        Assert.Equal("建筑抗震设计规范", seismic.Name);
        Assert.Equal(1, seismic.PageCount);
        Assert.Equal("b2.html", seismic.CacheFileName);
    }

    [Fact]
    public async Task FindByKeyMatchesStandardIdentityKeyFromSourcePath()
    {
        var (_, cacheDir) = await CreateCacheRootAsync(
            ("k.html", BuildHtml("建筑抗震设计规范",
                ("content/建筑抗震设计规范[附条文说明]/1.html", "1", "3"),
                ("content/建筑抗震设计规范[附条文说明]/2.html", "2", "3"),
                ("content/建筑抗震设计规范[附条文说明]/3.html", "3", "3"))));
        var catalog = new ReaderCatalog(cacheDir);

        var key = StandardIdentity.KeyFromSourcePath("content/建筑抗震设计规范[附条文说明]/2.html");
        var document = await catalog.FindByKeyAsync(key);
        Assert.NotNull(document);
        // Key 来自 data-source 第一层文件夹键；Name 来自真实 reader title。
        Assert.Equal("建筑抗震设计规范[附条文说明]", document!.Key);
        Assert.Equal("建筑抗震设计规范", document.Name);
        Assert.Equal(3, document.PageCount);
        Assert.Equal(3, document.SourcePaths.Count);
        Assert.Null(await catalog.FindByKeyAsync("不存在的规范"));
    }

    [Fact]
    public async Task CatalogDecodesHtmlEncodedTitleAndSourcePathBeforeMatchingKey()
    {
        var (_, cacheDir) = await CreateCacheRootAsync(
            ("encoded.html", """
                <html><head><title>&#24314;&#31569;&#25239;&#38663;&#35774;&#35745;&#35268;&#33539;</title></head><body>
                <section class="source-page" data-source="content/&#24314;&#31569;&#25239;&#38663;&#35774;&#35745;&#35268;&#33539;[&#38468;&#26465;&#25991;&#35828;&#26126;]/1.html"></section>
                </body></html>
                """));
        var catalog = new ReaderCatalog(cacheDir);

        var document = await catalog.FindByKeyAsync("建筑抗震设计规范[附条文说明]");

        Assert.NotNull(document);
        Assert.Equal("建筑抗震设计规范", document!.Name);
        Assert.Equal("content/建筑抗震设计规范[附条文说明]/1.html", document.FirstSourcePath);
    }

    [Fact]
    public async Task SnapshotInvalidatesWhenCacheFileChanges()
    {
        var (_, cacheDir) = await CreateCacheRootAsync(
            ("s.html", BuildHtml("混凝土结构设计规范", ("content/混凝土结构设计规范/11.html", "1", "1"))));
        var catalog = new ReaderCatalog(cacheDir);
        Assert.Single(await catalog.GetDocumentsAsync());

        // 文件内容、长度与最后写入时间都变化 → 快照必须失效并重建。
        await Task.Delay(15);
        var file = Path.Combine(cacheDir, "s.html");
        await File.WriteAllTextAsync(
            file,
            BuildHtml("钢结构设计标准", ("content/钢结构设计标准/1.html", "1", "1")),
            new UTF8Encoding(false));
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(2));

        var documents = await catalog.GetDocumentsAsync();
        var document = Assert.Single(documents);
        Assert.Equal("钢结构设计标准", document.Key);
        Assert.Null(await catalog.FindByKeyAsync("混凝土结构设计规范"));
    }

    [Fact]
    public async Task EmptyOrMissingCacheDirectoryYieldsEmptyCatalog()
    {
        var root = Path.Combine(Path.GetTempPath(), "StructSpecAssistant.ReaderCatalogTests", Guid.NewGuid().ToString("N"));
        // 目录不存在：目录级为空且不抛。
        var missing = new ReaderCatalog(Path.Combine(root, "reader-cache"));
        Assert.Empty(await missing.GetDocumentsAsync());
        Assert.Null(await missing.FindByKeyAsync("任何规范"));

        // 目录存在但无任何 html。
        Directory.CreateDirectory(Path.Combine(root, "reader-cache"));
        var empty = new ReaderCatalog(Path.Combine(root, "reader-cache"));
        Assert.Empty(await empty.GetDocumentsAsync());
    }

    [Fact]
    public async Task FilesWithoutSourcePagesAreSkipped()
    {
        var (_, cacheDir) = await CreateCacheRootAsync(
            ("bad.html", "<html><head><title>无效页</title></head><body><main></main></body></html>"),
            ("good.html", BuildHtml("高层建筑混凝土结构技术规程", ("content/高层建筑混凝土结构技术规程/1.html", "1", "1"))));
        var catalog = new ReaderCatalog(cacheDir);

        var documents = await catalog.GetDocumentsAsync();
        var document = Assert.Single(documents);
        Assert.Equal("高层建筑混凝土结构技术规程", document.Key);
    }

    [Fact]
    public async Task SameKeyAcrossMultipleCacheFilesMergesIntoOneDocument()
    {
        var (_, cacheDir) = await CreateCacheRootAsync(
            ("p1.html", BuildHtml("同一规范", ("content/同一规范/1.html", "1", "1"))),
            ("p2.html", BuildHtml("同一规范", ("content/同一规范/2.html", "1", "1"))));
        var catalog = new ReaderCatalog(cacheDir);

        var documents = await catalog.GetDocumentsAsync();
        var document = Assert.Single(documents);
        Assert.Equal("同一规范", document.Key);
        Assert.Equal(2, document.PageCount);
        Assert.Equal(2, document.SourcePaths.Count);
        Assert.Equal("p1.html", document.CacheFileName);
    }

    [Fact]
    public async Task DatabaseConstructorDerivesLibraryRootCacheFolder()
    {
        var (root, _) = await CreateCacheRootAsync(
            ("db.html", BuildHtml("建筑地基基础设计规范", ("content/建筑地基基础设计规范/1.html", "1", "1"))));
        var database = new LibraryDatabase(Path.Combine(root, "library.sqlite"));
        var catalog = new ReaderCatalog(database);

        Assert.Equal(Path.Combine(root, "reader-cache"), catalog.ReaderCacheRoot);
        var document = Assert.Single(await catalog.GetDocumentsAsync());
        Assert.Equal("建筑地基基础设计规范", document.Key);
    }
}
