using Microsoft.Data.Sqlite;
using StructSpecAssistant.Core;
using System.Text;
using Xunit;

namespace StructSpecAssistant.Core.Tests;

public sealed class CitationResolverTests
{
    private static async Task<LibraryDatabase> CreateLibraryAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "StructSpecAssistant.CitationResolverTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var database = new LibraryDatabase(Path.Combine(root, "library.sqlite"));
        await database.InitializeAsync();
        await database.ReplacePageAsync(
            "建筑抗震设计规范", "GB50011-2010", "6", "content/建筑抗震设计规范/6.html",
            [("6.3.3", "梁端底面和顶面纵向受力钢筋的配筋率应符合规定。", "c633", false)], sourceRole: SourceRole.Normative);
        await database.ReplacePageAsync(
            "建筑结构荷载规范", "GB50009-2012", "5", "content/建筑结构荷载规范/5.html",
            [("5.1.1", "楼面活荷载标准值按表采用。", "c511", false)], sourceRole: SourceRole.Normative);
        return database;
    }

    [Fact]
    public async Task ExactStandardAndClauseResolvesToSourcePathAndAnchor()
    {
        var database = await CreateLibraryAsync();
        try
        {
            var resolver = new CitationResolver(database);
            var refs = CitationProtocolParser.ParseDistinct(
                "按[[NORM_REF|建筑抗震设计规范|6.3.3|2]]的规定执行。");
            var selected = new HashSet<string>(["建筑抗震设计规范"], StringComparer.Ordinal);

            var result = await resolver.ResolveAsync(refs, selected);
            var resolution = Assert.Single(result);

            Assert.Equal(CitationState.Resolved, resolution.State);
            Assert.NotNull(resolution.SourcePath);
            Assert.Equal("c633", resolution.Anchor);
            Assert.Contains("建筑抗震设计规范", resolution.SourcePath, StringComparison.Ordinal);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task ClauseOnlyWithinSelectionStaysPossibleNotResolved()
    {
        var database = await CreateLibraryAsync();
        try
        {
            var resolver = new CitationResolver(database);
            var refs = CitationProtocolParser.ParseDistinct("请按第 6.3.3 条执行。"); // 无标准限定
            var selected = new HashSet<string>(["建筑抗震设计规范"], StringComparer.Ordinal);

            var result = await resolver.ResolveAsync(refs, selected);
            var resolution = Assert.Single(result);

            Assert.Equal(CitationState.Possible, resolution.State);
            Assert.Null(resolution.SourcePath); // 不得因条号存在就伪造已定位
            Assert.NotEmpty(resolution.Candidates);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task StandardOutsideSelectionIsPending()
    {
        var database = await CreateLibraryAsync();
        try
        {
            var resolver = new CitationResolver(database);
            var refs = CitationProtocolParser.ParseDistinct(
                "按[[NORM_REF|建筑结构荷载规范|5.1.1|1]]执行。");
            var selected = new HashSet<string>(["建筑抗震设计规范"], StringComparer.Ordinal);

            var result = await resolver.ResolveAsync(refs, selected);
            var resolution = Assert.Single(result);

            Assert.Equal(CitationState.Pending, resolution.State); // 越范围不自动升级
            Assert.Null(resolution.SourcePath);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task UnknownClauseIsPending()
    {
        var database = await CreateLibraryAsync();
        try
        {
            var resolver = new CitationResolver(database);
            var refs = CitationProtocolParser.ParseDistinct("按[[NORM_REF|建筑抗震设计规范|9.9.9|1]]执行。");
            var selected = new HashSet<string>(["建筑抗震设计规范"], StringComparer.Ordinal);

            var result = await resolver.ResolveAsync(refs, selected);
            var resolution = Assert.Single(result);

            Assert.Equal(CitationState.Pending, resolution.State);
            Assert.Empty(resolution.Candidates);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task NormalReferencePrefersBodyOverExplanationForSameClauseNo()
    {
        var database = await CreateBodyAndExplanationLibraryAsync();
        try
        {
            var resolver = new CitationResolver(database);
            // 普通引用（未带“条文说明”）：正文与 [附条文说明] 同号时必须定位正文。
            var refs = CitationProtocolParser.ParseDistinct(
                "按[[NORM_REF|混凝土结构设计规范|9.2.9|第1款]]执行。");
            var selected = new HashSet<string>(["混凝土结构设计规范"], StringComparer.Ordinal);

            var result = await resolver.ResolveAsync(refs, selected);
            var resolution = Assert.Single(result);

            Assert.Equal(CitationState.Resolved, resolution.State);
            Assert.Equal("content/混凝土结构设计规范/9.html", resolution.SourcePath);
            Assert.Equal("clause-9-2-9-body", resolution.Anchor);
            // 候选列表：普通引用默认只允许 Normative，说明候选被排除。
            Assert.Equal("clause-9-2-9-body", resolution.Candidates[0].Anchor);
            Assert.Single(resolution.Candidates);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task ExplicitExplanationReferencePrefersExplanationOverBody()
    {
        var database = await CreateBodyAndExplanationLibraryAsync();
        try
        {
            var resolver = new CitationResolver(database);
            // 引用文本明确包含“条文说明”时反转优先级，定位说明页。
            var refs = CitationProtocolParser.ParseDistinct(
                "按[[NORM_REF|混凝土结构设计规范|9.2.9|附条文说明 第1款]]执行。");
            var selected = new HashSet<string>(["混凝土结构设计规范"], StringComparer.Ordinal);

            var result = await resolver.ResolveAsync(refs, selected);
            var resolution = Assert.Single(result);

            Assert.Equal(CitationState.Resolved, resolution.State);
            Assert.Equal("content/混凝土结构设计规范/9-说明.html", resolution.SourcePath);
            Assert.Equal("clause-9-2-9-explain", resolution.Anchor);
            Assert.Equal("clause-9-2-9-explain", resolution.Candidates[0].Anchor);
            Assert.Equal("clause-9-2-9-body", resolution.Candidates[1].Anchor);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    private static async Task<LibraryDatabase> CreateBodyAndExplanationLibraryAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "StructSpecAssistant.CitationResolverTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var database = new LibraryDatabase(Path.Combine(root, "library.sqlite"));
        await database.InitializeAsync();
        // 同一规范、同一规范编号、同一条号 9.2.9：正文页与 [附条文说明] 页并存。
        await database.ReplacePageAsync(
            "混凝土结构设计规范", "GB50010-2010", "9", "content/混凝土结构设计规范/9.html",
            [("9.2.9", "正文：框架梁梁端截面纵向受力钢筋的配筋率…", "clause-9-2-9-body", false)], sourceRole: SourceRole.Normative);
        await database.ReplacePageAsync(
            "混凝土结构设计规范[附条文说明]", "GB50010-2010", "9", "content/混凝土结构设计规范/9-说明.html",
            [("9.2.9", "条文说明：本条为强制性条文，应严格执行…", "clause-9-2-9-explain", false)], sourceRole: SourceRole.Explanation);
        return database;
    }

    [Fact]
    public async Task HalfWidthClauseNumberLocatesFullWidthStoredClause()
    {
        var root = Path.Combine(Path.GetTempPath(), "StructSpecAssistant.CitationResolverTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var database = new LibraryDatabase(Path.Combine(root, "library.sqlite"));
        try
        {
            await database.InitializeAsync();
            // 真实 CHM 数据常保存为全角点、点后夹空格并带尾随空格的条号。
            await database.ReplacePageAsync(
                "混凝土结构设计规范", "GB50010-2010", "11", "content/混凝土结构设计规范/11.html",
                [("11． 3． 6 ", "框架梁梁端截面的底部和顶部纵向受力钢筋…", "clause-11-3-6", false)], sourceRole: SourceRole.Normative);

            var resolver = new CitationResolver(database);
            // AI 给出的是半角条号 11.3.6，必须能定位到全角保存的同一条文。
            var refs = CitationProtocolParser.ParseDistinct("按[[NORM_REF|混凝土结构设计规范|11.3.6|2]]执行。");
            var selected = new HashSet<string>(["混凝土结构设计规范"], StringComparer.Ordinal);

            var result = await resolver.ResolveAsync(refs, selected);
            var resolution = Assert.Single(result);

            Assert.Equal(CitationState.Resolved, resolution.State);
            Assert.NotNull(resolution.SourcePath);
            Assert.Equal("clause-11-3-6", resolution.Anchor);
            Assert.Contains("混凝土结构设计规范", resolution.SourcePath, StringComparison.Ordinal);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    // ---- 整节与条文范围引用（聚焦范围测试）----

    private static async Task<LibraryDatabase> CreateScopeLibraryAsync(
        IReadOnlyList<(string ClauseNo, string Body, string Anchor)> clauses,
        string documentName = "建筑抗震设计规范",
        string sourcePath = "content/建筑抗震设计规范/3.html")
    {
        var root = Path.Combine(Path.GetTempPath(), "StructSpecAssistant.CitationResolverTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var database = new LibraryDatabase(Path.Combine(root, "library.sqlite"));
        await database.InitializeAsync();
        await database.ReplacePageAsync(
            documentName, "GB50011-2010", "3", sourcePath,
            clauses.Select(item => (item.ClauseNo, item.Body, item.Anchor, false)).ToList(),
            sourceRole: SourceRole.Normative);
        return database;
    }

    [Fact]
    public async Task WholeSectionResolvesToFirstClauseWithAllMembersAndExcludesLookalikes()
    {
        var database = await CreateScopeLibraryAsync(
        [
            ("3.4.1", "平面规则性。", "c341"),
            ("3.4.2", "平面不规则类型。", "c342"),
            ("3.4.5", "竖向不规则类型。", "c345"), // 有缺口也按整节定位
            ("3.40", "不得命中。", "c340"),
            ("13.4", "不得命中。", "c134")
        ]);
        try
        {
            var resolver = new CitationResolver(database);
            var refs = CitationProtocolParser.ParseDistinct("按[[NORM_REF|建筑抗震设计规范|3.4|整节]]执行。");
            var selected = new HashSet<string>(["建筑抗震设计规范"], StringComparer.Ordinal);

            var result = await resolver.ResolveAsync(refs, selected);
            var resolution = Assert.Single(result);

            Assert.Equal(CitationState.Resolved, resolution.State);
            Assert.Equal("content/建筑抗震设计规范/3.html", resolution.SourcePath);
            Assert.Equal("c341", resolution.Anchor); // 范围第一条作为入口
            Assert.Equal(3, resolution.Candidates.Count);
            Assert.Equal(["3.4.1", "3.4.2", "3.4.5"], resolution.Candidates.Select(item => item.ClauseNo).ToList());
            Assert.DoesNotContain(resolution.Candidates, item => item.ClauseNo is "3.40" or "13.4");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task WholeSectionWithSingleChildIsPossibleNotResolved()
    {
        var database = await CreateScopeLibraryAsync([("3.4.1", "仅一条。", "c341")]);
        try
        {
            var resolver = new CitationResolver(database);
            var refs = CitationProtocolParser.ParseDistinct("按[[NORM_REF|建筑抗震设计规范|3.4|整节]]执行。");
            var selected = new HashSet<string>(["建筑抗震设计规范"], StringComparer.Ordinal);

            var result = await resolver.ResolveAsync(refs, selected);
            var resolution = Assert.Single(result);

            // 少于两个严格前缀子条文，不得伪装成整节已定位。
            Assert.Equal(CitationState.Possible, resolution.State);
            Assert.Null(resolution.SourcePath);
            Assert.Single(resolution.Candidates);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task WholeSectionWithOverBroadStandardQualifierStaysPending()
    {
        var database = await CreateScopeLibraryAsync(
            [("3.4.1", "抗规条文。", "a341"), ("3.4.2", "抗规条文。", "a342")],
            "建筑抗震设计规范", "content/建筑抗震设计规范/3.html");
        try
        {
            // 同一库中写入另一标准同名节条文，构造标准身份歧义。
            await database.ReplacePageAsync(
                "建筑结构荷载规范", "GB50009-2012", "3", "content/建筑结构荷载规范/3.html",
                [("3.4.1", "荷载规范条文。", "b341", false), ("3.4.2", "荷载规范条文。", "b342", false)],
                sourceRole: SourceRole.Normative);

            var resolver = new CitationResolver(database);
            // 限定词过宽（“规范”）不能证明任何一本书的身份，禁止暴露跨规范候选链接。
            var refs = CitationProtocolParser.ParseDistinct("按[[NORM_REF|规范|3.4|整节]]执行。");
            var selected = new HashSet<string>(["建筑抗震设计规范", "建筑结构荷载规范"], StringComparer.Ordinal);

            var result = await resolver.ResolveAsync(refs, selected);
            var resolution = Assert.Single(result);

            Assert.Equal(CitationState.Pending, resolution.State);
            Assert.Null(resolution.SourcePath);
            Assert.Empty(resolution.Candidates);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task ClauseRangeFullyPresentResolvesWithNaturalOrderCandidates()
    {
        var database = await CreateScopeLibraryAsync(
        [
            ("3.4.6", "第六条。", "c346"),
            ("3.4.2", "第二条。", "c342"),
            ("3.4.5", "第五条。", "c345"),
            ("3.4.3", "第三条。", "c343"),
            ("3.4.4", "第四条。", "c344")
        ]);
        try
        {
            var resolver = new CitationResolver(database);
            var refs = CitationProtocolParser.ParseDistinct("按[[NORM_REF|建筑抗震设计规范|3.4.2-3.4.6|条文范围]]执行。");
            var selected = new HashSet<string>(["建筑抗震设计规范"], StringComparer.Ordinal);

            var result = await resolver.ResolveAsync(refs, selected);
            var resolution = Assert.Single(result);

            Assert.Equal(CitationState.Resolved, resolution.State);
            Assert.Equal("c342", resolution.Anchor); // 范围第一条作为入口
            Assert.Equal(5, resolution.Candidates.Count);
            // Candidates 必须按条号自然顺序，而不是数据库插入顺序。
            Assert.Equal(["3.4.2", "3.4.3", "3.4.4", "3.4.5", "3.4.6"], resolution.Candidates.Select(item => item.ClauseNo).ToList());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task ClauseRangeWithMissingMemberIsPossibleNotResolved()
    {
        var database = await CreateScopeLibraryAsync(
        [
            ("3.4.2", "第二条。", "c342"),
            ("3.4.3", "第三条。", "c343"),
            ("3.4.5", "第五条。", "c345"), // 3.4.4 缺失
            ("3.4.6", "第六条。", "c346")
        ]);
        try
        {
            var resolver = new CitationResolver(database);
            var refs = CitationProtocolParser.ParseDistinct("按[[NORM_REF|建筑抗震设计规范|3.4.2-3.4.6|条文范围]]执行。");
            var selected = new HashSet<string>(["建筑抗震设计规范"], StringComparer.Ordinal);

            var result = await resolver.ResolveAsync(refs, selected);
            var resolution = Assert.Single(result);

            // 部分范围：至少一个有效候选但期望条目有缺失，状态不可为 Resolved。
            Assert.Equal(CitationState.Possible, resolution.State);
            Assert.Null(resolution.SourcePath);
            Assert.Equal(4, resolution.Candidates.Count);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task ClauseRangeWithInvalidEndpointsIsPending()
    {
        var database = await CreateScopeLibraryAsync([("3.4.2", "第二条。", "c342")]);
        try
        {
            var resolver = new CitationResolver(database);
            var selected = new HashSet<string>(["建筑抗震设计规范"], StringComparer.Ordinal);

            // 倒序端点。
            var reversed = CitationProtocolParser.ParseDistinct("按[[NORM_REF|建筑抗震设计规范|3.4.6-3.4.2|条文范围]]执行。");
            Assert.Equal(CitationState.Pending, (await resolver.ResolveAsync(reversed, selected))[0].State);
            // 跨节（前 L-1 段不同）无法安全展开，不猜测。
            var crossSection = CitationProtocolParser.ParseDistinct("按[[NORM_REF|建筑抗震设计规范|3.4.2-3.5.2|条文范围]]执行。");
            Assert.Equal(CitationState.Pending, (await resolver.ResolveAsync(crossSection, selected))[0].State);
            // 端点层级不一致。
            var mismatchedDepth = CitationProtocolParser.ParseDistinct("按[[NORM_REF|建筑抗震设计规范|3.4-3.4.6|条文范围]]执行。");
            Assert.Equal(CitationState.Pending, (await resolver.ResolveAsync(mismatchedDepth, selected))[0].State);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    // ---- 标准别名元数据驱动的身份解析（SPEC：code-only 别名、跨书隔离、装饰身份）----

    private static async Task<LibraryDatabase> CreateAliasedLibraryAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "StructSpecAssistant.CitationResolverTests", Guid.NewGuid().ToString("N"));
        var libraryRoot = Path.Combine(root, "lib");
        Directory.CreateDirectory(libraryRoot);
        var database = new LibraryDatabase(Path.Combine(libraryRoot, "library.sqlite"));
        await database.InitializeAsync();
        await database.ReplacePageAsync(
            "建筑抗震设计规范", "GB50011-2010", "6", "content/建筑抗震设计规范/6.html",
            [("6.3.3", "梁端配筋率应符合规定。", "c633", false)], sourceRole: SourceRole.Normative);
        await database.ReplacePageAsync(
            "高层建筑混凝土结构技术规程", "JGJ3-2010", "7", "content/高层建筑混凝土结构技术规程/7.html",
            [("7.2.2", "框架-剪力墙结构的布置应符合规定。", "c722", false)], sourceRole: SourceRole.Normative);
        // 本地源文件头部含编号（回填的确定性代码发现来源）。
        var folderDir = Path.Combine(libraryRoot, "content", "建筑抗震设计规范");
        Directory.CreateDirectory(folderDir);
        await File.WriteAllTextAsync(Path.Combine(folderDir, "6.html"),
            "<html><head><title>建筑抗震设计规范 GB 50011-2010</title></head><body>条文正文</body></html>");
        var jgjDir = Path.Combine(libraryRoot, "content", "高层建筑混凝土结构技术规程");
        Directory.CreateDirectory(jgjDir);
        await File.WriteAllTextAsync(Path.Combine(jgjDir, "7.html"),
            "<html><head><title>高层建筑混凝土结构技术规程 JGJ 3-2010</title></head><body>条文正文</body></html>");
        await database.BackfillStandardMetadataAsync(libraryRoot);
        return database;
    }

    [Fact]
    public async Task CodeOnlyAliasResolvesToChineseStandardAfterAliasMetadataExists()
    {
        var database = await CreateAliasedLibraryAsync();
        try
        {
            var resolver = new CitationResolver(database);
            var selected = new HashSet<string>(["建筑抗震设计规范", "高层建筑混凝土结构技术规程"], StringComparer.Ordinal);

            // 纯编号别名 GB50011 → 建筑抗震设计规范。
            var gb = CitationProtocolParser.ParseDistinct("按[[NORM_REF|GB50011|6.3.3|1]]执行。");
            var gbResolution = Assert.Single(await resolver.ResolveAsync(gb, selected));
            Assert.Equal(CitationState.Resolved, gbResolution.State);
            Assert.Contains("建筑抗震设计规范", gbResolution.SourcePath!, StringComparison.Ordinal);

            // 纯编号别名 JGJ3 → 高层建筑混凝土结构技术规程。
            var jgj = CitationProtocolParser.ParseDistinct("按[[NORM_REF|JGJ3|7.2.2]]执行。");
            var jgjResolution = Assert.Single(await resolver.ResolveAsync(jgj, selected));
            Assert.Equal(CitationState.Resolved, jgjResolution.State);
            Assert.Contains("高层建筑混凝土结构技术规程", jgjResolution.SourcePath!, StringComparison.Ordinal);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task SameClauseNumberInAnotherBookIsNeverReturned()
    {
        var database = await CreateAliasedLibraryAsync();
        try
        {
            // 另一本已选规范也有同号条文 6.3.3：明确引用抗规时不得返回荷载规范的同号条文。
            await database.ReplacePageAsync(
                "建筑结构荷载规范", "GB50009-2012", "6", "content/建筑结构荷载规范/6.html",
                [("6.3.3", "荷载规范的同号条文。", "load633", false)], sourceRole: SourceRole.Normative);
            var resolver = new CitationResolver(database);
            var selected = new HashSet<string>(["建筑抗震设计规范", "建筑结构荷载规范"], StringComparer.Ordinal);
            var refs = CitationProtocolParser.ParseDistinct("按[[NORM_REF|建筑抗震设计规范|6.3.3|1]]执行。");

            var resolution = Assert.Single(await resolver.ResolveAsync(refs, selected));
            Assert.Equal(CitationState.Resolved, resolution.State);
            Assert.Contains("建筑抗震设计规范", resolution.SourcePath!, StringComparison.Ordinal);
            Assert.All(resolution.Candidates, item => Assert.Contains("建筑抗震设计规范", item.SourcePath, StringComparison.Ordinal));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task DecoratedExplanationIdentityMatchesWhileRoleStaysNormativeByDefault()
    {
        var database = await CreateBodyAndExplanationLibraryAsync();
        try
        {
            var resolver = new CitationResolver(database);
            // 身份带 “[附条文说明]” 装饰（文件夹名的一部分）：正确匹配到规范身份，
            // 但默认来源角色仍保持 Normative（正文优先），不因身份装饰而切换到条文说明。
            var refs = CitationProtocolParser.ParseDistinct(
                "按[[NORM_REF|混凝土结构设计规范[附条文说明]|9.2.9]]执行。");
            var selected = new HashSet<string>(["混凝土结构设计规范"], StringComparer.Ordinal);

            var result = await resolver.ResolveAsync(refs, selected);
            var resolution = Assert.Single(result);

            Assert.Equal(CitationState.Resolved, resolution.State);
            Assert.Equal("content/混凝土结构设计规范/9.html", resolution.SourcePath);
            Assert.Equal("clause-9-2-9-body", resolution.Anchor);
            Assert.Single(resolution.Candidates);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    // ---- reader-cache 连续原文回退（SPEC：Clauses 缺条文时由连续原文索引定位）----

    /// <summary>
    /// 构造只含 reader-cache 连续原文的库：正式 V2 Clauses 表不写入任何条文
    /// （SPEC 场景：Clauses 缺少《混凝土结构设计规范》等独立目录条文），
    /// 仅 reader-cache/*.html 存在。seedMetadata 时同时写入源文件并回填
    /// Standards/StandardAliases，用于标准编号别名解析。
    /// </summary>
    private static async Task<LibraryDatabase> CreateReaderCacheLibraryAsync(
        IReadOnlyList<(string StandardName, string StandardCode, string SourcePath, IReadOnlyList<(string ClauseNo, string Anchor)> Clauses)> standards,
        bool seedMetadata = false)
    {
        var root = Path.Combine(Path.GetTempPath(), "StructSpecAssistant.ReaderCacheTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var database = new LibraryDatabase(Path.Combine(root, "library.sqlite"));
        await database.InitializeAsync();
        var cacheDir = Path.Combine(root, "reader-cache");
        Directory.CreateDirectory(cacheDir);
        var index = 0;
        foreach (var (name, code, sourcePath, clauses) in standards)
        {
            var html = BuildReaderHtml(name, sourcePath, clauses);
            await File.WriteAllTextAsync(Path.Combine(cacheDir, $"standard{index++}.html"), html, new UTF8Encoding(false));
            if (seedMetadata)
            {
                // BackfillStandardMetadataAsync 只从 Pages/Clauses 表收集规范文件夹：
                // 先写入一条不影响目标条文的记录（1.0.1），使元数据能发现该文件夹。
                var folder = StandardIdentity.KeyFromSourcePath(sourcePath);
                var metaSource = $"content/{folder}/1.html";
                await database.ReplacePageAsync(
                    name, code, "1", metaSource,
                    [("1.0.1", "总则条文，仅用于发现规范文件夹。", "c101", false)],
                    sourceRole: SourceRole.Normative);
                // 磁盘源文件供确定性编号发现（title 含标准编号）。
                var folderDir = Path.Combine(root, "content", folder);
                Directory.CreateDirectory(folderDir);
                await File.WriteAllTextAsync(
                    Path.Combine(folderDir, "1.html"),
                    $"<html><head><title>{name} {code}</title></head><body>条文正文</body></html>",
                    new UTF8Encoding(false));
            }
        }
        if (seedMetadata) await database.BackfillStandardMetadataAsync(root);
        return database;
    }

    /// <summary>按 ContinuousReaderCompiler 输出结构生成 reader-cache 页面：book-title 标识规范，
    /// section[data-source] 携带原始源路径，条文元素 id 带 r{page}- 前缀。</summary>
    private static string BuildReaderHtml(string standardName, string sourcePath, IReadOnlyList<(string ClauseNo, string Anchor)> clauses)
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
        sb.Append("<div class=\"source-label\">").Append(standardName).Append(" · 原第 1/1 页</div><article><div class=\"organized-view\">");
        foreach (var (clauseNo, anchor) in clauses)
            sb.Append("<p id=\"r1-").Append(anchor).Append("\">").Append(clauseNo).Append(" 条文正文。</p>");
        sb.Append("</div></article></section></main></body></html>");
        return sb.ToString();
    }

    [Fact]
    public async Task MissingClauseFallsBackToReaderCacheWithExactSourceAndAnchor()
    {
        var database = await CreateReaderCacheLibraryAsync(
        [
            ("混凝土结构设计规范", "GB50010-2010", "content/混凝土结构设计规范/11.html",
                [("11.3.6", "clause-11-3-6")])
        ]);
        try
        {
            var resolver = new CitationResolver(database);
            // Clauses 表无此规范条文：回退必须从连续原文定位，且中文规范名直接命中。
            var refs = CitationProtocolParser.ParseDistinct("按[[NORM_REF|混凝土结构设计规范|11.3.6|2]]执行。");
            var selected = new HashSet<string>(["混凝土结构设计规范"], StringComparer.Ordinal);

            var result = await resolver.ResolveAsync(refs, selected);
            var resolution = Assert.Single(result);

            Assert.Equal(CitationState.Resolved, resolution.State);
            Assert.Equal("content/混凝土结构设计规范/11.html", resolution.SourcePath); // 原始 data-source
            Assert.Equal("clause-11-3-6", resolution.Anchor); // 去掉 rNN- 前缀的可定位 id
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task StandardCodeAliasFallsBackToReaderCacheViaMetadata()
    {
        var database = await CreateReaderCacheLibraryAsync(
        [
            ("混凝土结构设计规范", "GB50010-2010", "content/混凝土结构设计规范/11.html",
                [("11.3.6", "clause-11-3-6")])
        ], seedMetadata: true);
        try
        {
            var resolver = new CitationResolver(database);
            // 纯编号别名 GB50010 → 混凝土结构设计规范（经 Standards/StandardAliases 对应）。
            var refs = CitationProtocolParser.ParseDistinct("按[[NORM_REF|GB50010|11.3.6|2]]执行。");
            var selected = new HashSet<string>(["混凝土结构设计规范"], StringComparer.Ordinal);

            var resolution = Assert.Single(await resolver.ResolveAsync(refs, selected));

            Assert.Equal(CitationState.Resolved, resolution.State);
            Assert.Equal("content/混凝土结构设计规范/11.html", resolution.SourcePath);
            Assert.Equal("clause-11-3-6", resolution.Anchor);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task FullWidthAndSpacedClauseNumberFallsBackToReaderCache()
    {
        var database = await CreateReaderCacheLibraryAsync(
        [
            ("混凝土结构设计规范", "GB50010-2010", "content/混凝土结构设计规范/11.html",
                [("11.3.6", "clause-11-3-6")])
        ]);
        try
        {
            var resolver = new CitationResolver(database);
            var selected = new HashSet<string>(["混凝土结构设计规范"], StringComparer.Ordinal);

            // 全角点条号。
            var fullWidth = CitationProtocolParser.ParseDistinct("按[[NORM_REF|混凝土结构设计规范|11．3．6|2]]执行。");
            var fullWidthResolution = Assert.Single(await resolver.ResolveAsync(fullWidth, selected));
            Assert.Equal(CitationState.Resolved, fullWidthResolution.State);
            Assert.Equal("clause-11-3-6", fullWidthResolution.Anchor);

            // 点后夹空格的条号。
            var spaced = CitationProtocolParser.ParseDistinct("按[[NORM_REF|混凝土结构设计规范|11. 3. 6|2]]执行。");
            var spacedResolution = Assert.Single(await resolver.ResolveAsync(spaced, selected));
            Assert.Equal(CitationState.Resolved, spacedResolution.State);
            Assert.Equal("clause-11-3-6", spacedResolution.Anchor);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task ReaderCacheNeverReturnsSameClauseFromAnotherBook()
    {
        var database = await CreateReaderCacheLibraryAsync(
        [
            ("混凝土结构设计规范", "GB50010-2010", "content/混凝土结构设计规范/6.html",
                [("6.3.3", "clause-6-3-3")]),
            ("建筑抗震设计规范", "GB50011-2010", "content/建筑抗震设计规范/6.html",
                [("6.3.3", "clause-6-3-3")])
        ]);
        try
        {
            var resolver = new CitationResolver(database);
            var selected = new HashSet<string>(["混凝土结构设计规范", "建筑抗震设计规范"], StringComparer.Ordinal);

            // 明确引用混凝土规范：不得返回抗规同号条文。
            var qualified = CitationProtocolParser.ParseDistinct("按[[NORM_REF|混凝土结构设计规范|6.3.3|1]]执行。");
            var qualifiedResolution = Assert.Single(await resolver.ResolveAsync(qualified, selected));
            Assert.Equal(CitationState.Resolved, qualifiedResolution.State);
            Assert.Contains("混凝土结构设计规范", qualifiedResolution.SourcePath!, StringComparison.Ordinal);
            Assert.All(qualifiedResolution.Candidates, item => Assert.Contains("混凝土结构设计规范", item.SourcePath, StringComparison.Ordinal));

            // 无身份限定 + 勾选两本：同号命中多书，不得伪装为已定位。
            var unqualified = CitationProtocolParser.ParseDistinct("请按第 6.3.3 条执行。");
            var unqualifiedResolution = Assert.Single(await resolver.ResolveAsync(unqualified, selected));
            Assert.Equal(CitationState.Possible, unqualifiedResolution.State);
            Assert.Null(unqualifiedResolution.SourcePath);
            Assert.Equal(2, unqualifiedResolution.Candidates.Count);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task WholeSectionFallsBackToReaderCacheWhenClausesEmpty()
    {
        var database = await CreateReaderCacheLibraryAsync(
        [
            ("混凝土结构设计规范", "GB50010-2010", "content/混凝土结构设计规范/3.html",
                [("3.4.1", "clause-3-4-1"), ("3.4.2", "clause-3-4-2"), ("3.4.5", "clause-3-4-5"), ("3.40", "clause-3-40"), ("13.4", "clause-13-4")])
        ]);
        try
        {
            var resolver = new CitationResolver(database);
            var refs = CitationProtocolParser.ParseDistinct("按[[NORM_REF|混凝土结构设计规范|3.4|整节]]执行。");
            var selected = new HashSet<string>(["混凝土结构设计规范"], StringComparer.Ordinal);

            var resolution = Assert.Single(await resolver.ResolveAsync(refs, selected));

            Assert.Equal(CitationState.Resolved, resolution.State);
            Assert.Equal("clause-3-4-1", resolution.Anchor); // 节内第一条作为入口
            Assert.Equal(3, resolution.Candidates.Count);
            Assert.Equal(["3.4.1", "3.4.2", "3.4.5"], resolution.Candidates.Select(item => item.ClauseNo).ToList());
            Assert.DoesNotContain(resolution.Candidates, item => item.ClauseNo is "3.40" or "13.4");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task ClauseRangeFallsBackToReaderCacheWhenClausesEmpty()
    {
        var database = await CreateReaderCacheLibraryAsync(
        [
            ("混凝土结构设计规范", "GB50010-2010", "content/混凝土结构设计规范/3.html",
                [("3.4.2", "clause-3-4-2"), ("3.4.3", "clause-3-4-3"), ("3.4.4", "clause-3-4-4"), ("3.4.6", "clause-3-4-6")])
        ]);
        try
        {
            var resolver = new CitationResolver(database);
            var refs = CitationProtocolParser.ParseDistinct("按[[NORM_REF|混凝土结构设计规范|3.4.2-3.4.4|条文范围]]执行。");
            var selected = new HashSet<string>(["混凝土结构设计规范"], StringComparer.Ordinal);

            var resolution = Assert.Single(await resolver.ResolveAsync(refs, selected));

            Assert.Equal(CitationState.Resolved, resolution.State);
            Assert.Equal("clause-3-4-2", resolution.Anchor);
            Assert.Equal(["3.4.2", "3.4.3", "3.4.4"], resolution.Candidates.Select(item => item.ClauseNo).ToList());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }
}
