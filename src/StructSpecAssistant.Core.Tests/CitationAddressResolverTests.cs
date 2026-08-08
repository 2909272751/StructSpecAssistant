using System.Text;
using StructSpecAssistant.Core;
using Xunit;

namespace StructSpecAssistant.Core.Tests;

/// <summary>
/// Citation Address V3 验收聚焦测试：不可变引用地址（key/cache file/source/anchor/角色/自然序）
/// 由 reader source 目录产出；已解析蓝链接必须对应精确地址；同条号跨标准绝不串书。
/// </summary>
public sealed class CitationAddressResolverTests
{
    private static async Task<(LibraryDatabase Database, string Root)> CreateLibraryWithReaderCacheAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "StructSpecAssistant.CitationAddressResolverTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var database = new LibraryDatabase(Path.Combine(root, "library.sqlite"));
        await database.InitializeAsync();
        Directory.CreateDirectory(Path.Combine(root, "reader-cache"));
        return (database, root);
    }

    private static string BuildReaderHtml(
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

    /// <summary>
    /// SPEC 真实 V2 场景模拟：SQLite Clauses 对目标标准覆盖不完整（聚合键/无记录），
    /// 而 reader-cache 持有原始 page/source/anchor —— 解析必须落到 reader source 目录地址。
    /// </summary>
    private static async Task<(CitationResolution Resolution, CitationAddress? Address)> ResolveProbeAsync(
        string citationText,
        string selectedKey,
        string expectedStandardKey)
    {
        var (database, root) = await CreateLibraryWithReaderCacheAsync();
        try
        {
            // SQLite 只含聚合键（真实库中 DocumentName 为“结构专业规范图集大全”），
            // 目标标准的精确条号在 Clauses 中不存在 —— 逼出 reader source 目录路径。
            await database.ReplacePageAsync(
                "结构专业规范图集大全", "V2", "11", "content/新规范CHM20230416/1311.htm",
                [("11.3.6", "聚合 CHM 中的同号条文，身份不匹配。", "clause-11-3-6", false)],
                sourceRole: SourceRole.Normative);

            // reader-cache：正文页在前（命令式），条文说明页在后（解释式）。
            var pages = expectedStandardKey switch
            {
                "混凝土结构设计规范[附条文说明]" => new[]
                {
                    ("content/混凝土结构设计规范[附条文说明]/84646_2438396.html", 57,
                        new[] { ("11.3.6", "框架梁的钢筋配置应符合下列规定：", "clause-11-3-6") } as IReadOnlyList<(string, string, string)>),
                    ("content/混凝土结构设计规范[附条文说明]/84646_2438396_2438449_2438452.html", 141,
                        new[] { ("11.3.6", "本规范…参考国外经验制定的…", "clause-11-3-6") })
                },
                "建筑抗震设计规范[附条文说明]" => new[]
                {
                    ("content/建筑抗震设计规范[附条文说明]/57678_2438396.html", 32,
                        new[] { ("6.3.3", "梁端纵向受拉钢筋的配筋率应符合下列规定：", "clause-6-3-3") } as IReadOnlyList<(string, string, string)>)
                },
                "高层建筑混凝土结构技术规程[附条文说明]" => new[]
                {
                    ("content/高层建筑混凝土结构技术规程[附条文说明]/77621_2438396.html", 38,
                        new[] { ("7.2.14", "剪力墙墙肢的轴压比应符合下列规定：", "clause-7-2-14") } as IReadOnlyList<(string, string, string)>),
                    ("content/高层建筑混凝土结构技术规程[附条文说明]/77621_2438396_2438449.html", 121,
                        new[] { ("7.2.14", "本条…参考国外经验制定的…", "clause-7-2-14") })
                },
                _ => throw new ArgumentOutOfRangeException(nameof(expectedStandardKey))
            };
            var html = BuildReaderHtml(expectedStandardKey, pages);
            await File.WriteAllTextAsync(
                Path.Combine(root, "reader-cache", "probe.html"),
                html,
                new UTF8Encoding(false));

            var resolver = new CitationResolver(database);
            var refs = CitationProtocolParser.ParseDistinct(citationText);
            var selected = Keys(selectedKey);
            var result = (await resolver.ResolveAsync(refs, selected)).Single();
            return (result, result.Address);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task ConcreteProbeResolvesToAttachedExplanationKeyWithExactAddress()
    {
        var (resolution, address) = await ResolveProbeAsync(
            "[[NORM_REF|混凝土结构设计规范|11.3.6|2]]",
            "混凝土结构设计规范[附条文说明]",
            "混凝土结构设计规范[附条文说明]");

        Assert.Equal(CitationState.Resolved, resolution.State);
        Assert.NotNull(address);
        Assert.Equal("混凝土结构设计规范[附条文说明]", address!.StandardKey);
        Assert.Equal("混凝土结构设计规范[附条文说明]", address.StandardName);
        Assert.Equal("content/混凝土结构设计规范[附条文说明]/84646_2438396.html", address.SourcePath);
        Assert.Equal("clause-11-3-6", address.Anchor);
        Assert.Equal(ReaderSourceRole.MainText, address.SourceRole); // 正文优先于条文说明
        Assert.Equal(57, address.NaturalOrder);
        Assert.Equal("probe.html", address.CacheFileName);
        Assert.Equal("exact:reader-cache:probe.html:MainText:page-57", address.Diagnostic);
    }

    [Fact]
    public async Task SeismicProbeResolvesToSeismicKeyAndNeverToConcreteAddress()
    {
        var (resolution, address) = await ResolveProbeAsync(
            "[[NORM_REF|建筑抗震设计规范|6.3.3|3]]",
            "建筑抗震设计规范[附条文说明]",
            "建筑抗震设计规范[附条文说明]");

        Assert.Equal(CitationState.Resolved, resolution.State);
        Assert.NotNull(address);
        Assert.Equal("建筑抗震设计规范[附条文说明]", address!.StandardKey);
        Assert.Equal("content/建筑抗震设计规范[附条文说明]/57678_2438396.html", address.SourcePath);
        Assert.Equal("clause-6-3-3", address.Anchor);
        Assert.DoesNotContain("混凝土结构设计规范", address.SourcePath, StringComparison.Ordinal);
        Assert.DoesNotContain("混凝土结构设计规范", address.StandardKey, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HighRiseProbeResolvesToHighRiseKeyWithExactAddress()
    {
        var (resolution, address) = await ResolveProbeAsync(
            "[[NORM_REF|高层建筑混凝土结构技术规程|7.2.14|整条]]",
            "高层建筑混凝土结构技术规程[附条文说明]",
            "高层建筑混凝土结构技术规程[附条文说明]");

        Assert.Equal(CitationState.Resolved, resolution.State);
        Assert.NotNull(address);
        Assert.Equal("高层建筑混凝土结构技术规程[附条文说明]", address!.StandardKey);
        Assert.Equal("content/高层建筑混凝土结构技术规程[附条文说明]/77621_2438396.html", address.SourcePath);
        Assert.Equal("clause-7-2-14", address.Anchor);
        Assert.Equal(ReaderSourceRole.MainText, address.SourceRole);
        Assert.Equal(38, address.NaturalOrder);
    }

    [Fact]
    public async Task SameClauseNumberInTwoStandardsNeverCrossesStandard()
    {
        // SPEC：至少一个测试含同条号在两个标准，证明 seismic 引用永远不会打开/返回
        // 另一标准（混凝土）的地址。
        var (database, root) = await CreateLibraryWithReaderCacheAsync();
        try
        {
            var concreteHtml = BuildReaderHtml(
                "混凝土结构设计规范[附条文说明]",
                ("content/混凝土结构设计规范[附条文说明]/6.html", 1,
                    new[] { ("6.3.3", "混凝土：框架梁的配筋应符合下列规定：", "clause-6-3-3") }));
            var seismicHtml = BuildReaderHtml(
                "建筑抗震设计规范[附条文说明]",
                ("content/建筑抗震设计规范[附条文说明]/6.html", 1,
                    new[] { ("6.3.3", "抗震：梁端配筋率应符合下列规定：", "clause-6-3-3") }));
            await File.WriteAllTextAsync(Path.Combine(root, "reader-cache", "concrete.html"), concreteHtml, new UTF8Encoding(false));
            await File.WriteAllTextAsync(Path.Combine(root, "reader-cache", "seismic.html"), seismicHtml, new UTF8Encoding(false));

            var resolver = new CitationResolver(database);
            var refs = CitationProtocolParser.ParseDistinct("按[[NORM_REF|建筑抗震设计规范|6.3.3|3]]执行。");
            var selected = Keys("建筑抗震设计规范[附条文说明]");
            var result = (await resolver.ResolveAsync(refs, selected)).Single();

            Assert.Equal(CitationState.Resolved, result.State);
            Assert.NotNull(result.Address);
            Assert.Equal("建筑抗震设计规范[附条文说明]", result.Address!.StandardKey);
            Assert.Contains("建筑抗震设计规范", result.Address.SourcePath, StringComparison.Ordinal);
            Assert.DoesNotContain("混凝土结构设计规范", result.Address.SourcePath, StringComparison.Ordinal);
            // 渲染为蓝链接时地址与导航目标一致：链接 href 索引指向的 resolution 地址即导航地址。
            Assert.Equal(result.SourcePath, result.Address.SourcePath);
            Assert.Equal(result.Anchor, result.Address.Anchor);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task ReaderSourceDirectoryTakesPriorityOverSqliteForSameClause()
    {
        // 同一标准、同一条号在 SQLite 与 reader-cache 同时存在：必须选 reader source 目录
        // 的精确地址（缓存文件名 + 解码 source + 角色），而不是 SQLite 的旧表示。
        var (database, root) = await CreateLibraryWithReaderCacheAsync();
        try
        {
            await database.ReplacePageAsync(
                "建筑抗震设计规范", "GB50011-2010", "6", "content/建筑抗震设计规范/6.html",
                [("6.3.3", "SQLite 旧表示。", "c633", false)],
                sourceRole: SourceRole.Normative);
            var html = BuildReaderHtml(
                "建筑抗震设计规范[附条文说明]",
                ("content/建筑抗震设计规范[附条文说明]/6.html", 1,
                    new[] { ("6.3.3", "梁端配筋率应符合下列规定：", "clause-6-3-3") }));
            await File.WriteAllTextAsync(Path.Combine(root, "reader-cache", "seismic.html"), html, new UTF8Encoding(false));

            var resolver = new CitationResolver(database);
            var refs = CitationProtocolParser.ParseDistinct("按[[NORM_REF|建筑抗震设计规范|6.3.3|3]]执行。");
            var selected = Keys("建筑抗震设计规范[附条文说明]");
            var result = (await resolver.ResolveAsync(refs, selected)).Single();

            Assert.Equal(CitationState.Resolved, result.State);
            Assert.NotNull(result.Address);
            Assert.Equal("content/建筑抗震设计规范[附条文说明]/6.html", result.Address!.SourcePath);
            Assert.Equal("clause-6-3-3", result.Address.Anchor);
            Assert.NotEqual("content/建筑抗震设计规范/6.html", result.Address.SourcePath);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task SeismicCitationNeverMatchesStandardWhoseAliasIsACodeOnly()
    {
        // 回归：StandardIdentityMatcher 规范化纯编号 alias（如 GB50010）后为空串，
        // 空串是任意字符串的子串，曾导致“建筑抗震设计规范”误匹配混凝土键。
        // SPEC：显式标准不得借用同号其他标准；身份必须唯一锁定引用名对应标准。
        var (database, root) = await CreateLibraryWithReaderCacheAsync();
        try
        {
            await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
                new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                {
                    DataSource = Path.Combine(root, "library.sqlite")
                }.ToString());
            await connection.OpenAsync();
            var seed = connection.CreateCommand();
            seed.CommandText = """
                INSERT INTO Standards(StandardKey, Name, FirstSourcePath, CreatedUtc, UpdatedUtc) VALUES
                  ('source-folder:混凝土结构设计规范[附条文说明]', '混凝土结构设计规范', '', CURRENT_TIMESTAMP, CURRENT_TIMESTAMP),
                  ('source-folder:建筑抗震设计规范[附条文说明]', '建筑抗震设计规范', '', CURRENT_TIMESTAMP, CURRENT_TIMESTAMP);
                INSERT INTO StandardAliases(Alias, StandardId, IsPreferred) VALUES
                  ('混凝土结构设计规范', 1, 0), ('GB50010', 1, 0), ('GB50010-2010', 1, 0),
                  ('建筑抗震设计规范', 2, 0), ('GB50011', 2, 0), ('GB50011-2010', 2, 0);
                """;
            await seed.ExecuteNonQueryAsync();

            var concreteHtml = BuildReaderHtml(
                "混凝土结构设计规范[附条文说明]",
                ("content/混凝土结构设计规范[附条文说明]/6.html", 1,
                    new[] { ("6.3.3", "混凝土条文。", "clause-6-3-3") }));
            var seismicHtml = BuildReaderHtml(
                "建筑抗震设计规范[附条文说明]",
                ("content/建筑抗震设计规范[附条文说明]/6.html", 1,
                    new[] { ("6.3.3", "抗震条文应符合下列规定：", "clause-6-3-3") }));
            await File.WriteAllTextAsync(Path.Combine(root, "reader-cache", "concrete.html"), concreteHtml, new UTF8Encoding(false));
            await File.WriteAllTextAsync(Path.Combine(root, "reader-cache", "seismic.html"), seismicHtml, new UTF8Encoding(false));

            var resolver = new CitationResolver(database);
            var refs = CitationProtocolParser.ParseDistinct("按[[NORM_REF|建筑抗震设计规范|6.3.3|3]]执行。");
            // 两本规范都被勾选（都含同号 6.3.3），引用仍必须唯一锁定抗震键。
            var selected = Keys("混凝土结构设计规范[附条文说明]", "建筑抗震设计规范[附条文说明]");
            var result = (await resolver.ResolveAsync(refs, selected)).Single();

            Assert.Equal(CitationState.Resolved, result.State);
            Assert.NotNull(result.Address);
            Assert.Equal("建筑抗震设计规范[附条文说明]", result.Address!.StandardKey);
            Assert.DoesNotContain("混凝土", result.Address.SourcePath, StringComparison.Ordinal);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task NoUniqueSourceDirectoryHitIsNotResolved()
    {
        // SPEC 规则 7：无唯一验证的标准+来源+锚点 → Possible/Pending，不得渲染为蓝链接。
        var (database, root) = await CreateLibraryWithReaderCacheAsync();
        try
        {
            var html = BuildReaderHtml(
                "混凝土结构设计规范[附条文说明]",
                ("content/混凝土结构设计规范[附条文说明]/11.html", 1,
                    new[] { ("11.3.6", "框架梁的钢筋配置应符合下列规定：", "clause-11-3-6") }));
            await File.WriteAllTextAsync(Path.Combine(root, "reader-cache", "concrete.html"), html, new UTF8Encoding(false));

            var resolver = new CitationResolver(database);
            // 无标准限定：只凭条号命中不得升级为已定位。
            var refs = CitationProtocolParser.ParseDistinct("请按第 11.3.6 条执行。");
            var result = (await resolver.ResolveAsync(refs, Keys("混凝土结构设计规范[附条文说明]"))).Single();

            Assert.Equal(CitationState.Possible, result.State);
            Assert.Null(result.Address);
            Assert.Null(result.SourcePath);
            Assert.NotEmpty(result.Candidates);

            // 标准键内无该条号：Pending。
            var missing = (await resolver.ResolveAsync(
                CitationProtocolParser.ParseDistinct("按[[NORM_REF|混凝土结构设计规范|9.9.9|1]]执行。"),
                Keys("混凝土结构设计规范[附条文说明]"))).Single();
            Assert.Equal(CitationState.Pending, missing.State);
            Assert.Null(missing.Address);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        }
    }
}
