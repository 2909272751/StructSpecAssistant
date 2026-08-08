using StructSpecAssistant.Core;
using Microsoft.Data.Sqlite;

if (args.Length >= 2 && args[0].Equals("--remove-promotional-content", StringComparison.OrdinalIgnoreCase))
{
    var libraryRoot = Path.GetFullPath(args[1]);
    var contentRoot = Path.Combine(libraryRoot, "content");
    if (!Directory.Exists(contentRoot)) throw new DirectoryNotFoundException(contentRoot);
    var files = Directory.EnumerateFiles(contentRoot, "*.*", SearchOption.AllDirectories)
        .Where(path => Path.GetExtension(path).Equals(".htm", StringComparison.OrdinalIgnoreCase) ||
                       Path.GetExtension(path).Equals(".html", StringComparison.OrdinalIgnoreCase))
        .ToList();
    var changedFiles = 0;
    var removedBlocks = 0;
    foreach (var file in files)
    {
        var html = await File.ReadAllTextAsync(file, System.Text.Encoding.UTF8);
        var cleaned = PromotionalContentCleaner.Clean(html, out var removed);
        if (removed == 0) continue;
        await File.WriteAllTextAsync(file, cleaned, new System.Text.UTF8Encoding(false));
        changedFiles++;
        removedBlocks += removed;
    }
    Console.WriteLine(
        $"Promotional content removed: files={changedFiles}; blocks={removedBlocks}; scanned={files.Count}");
    return 0;
}

if (args.Length >= 3 && args[0].Equals("--repair-rendered-tree", StringComparison.OrdinalIgnoreCase))
{
    var libraryRoot = Path.GetFullPath(args[1]);
    var decodedRoot = Path.GetFullPath(args[2]);
    if (!Directory.Exists(decodedRoot)) throw new DirectoryNotFoundException(decodedRoot);
    var renderedFiles = Directory.EnumerateFiles(decodedRoot, "*.*", SearchOption.AllDirectories)
        .Where(path => Path.GetExtension(path).Equals(".htm", StringComparison.OrdinalIgnoreCase) ||
                       Path.GetExtension(path).Equals(".html", StringComparison.OrdinalIgnoreCase))
        .ToList();
    var connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = Path.Combine(libraryRoot, "library.sqlite"),
        Mode = SqliteOpenMode.ReadWrite
    }.ToString();
    await using var connection = new SqliteConnection(connectionString);
    await connection.OpenAsync();
    var repaired = 0;
    var skipped = 0;
    var merged = 0;
    var retained = 0;
    var missingTarget = 0;
    var missingIdentity = 0;
    var clauseMismatch = 0;
    var tablesRestored = 0;
    var imagesRestored = 0;
    var audit = new List<string> { "SourcePath\tDisposition\tExistingClauses\tDecodedClauses\tTables\tImages" };
    for (var index = 0; index < renderedFiles.Count; index++)
    {
        var renderedFile = renderedFiles[index];
        var relative = Path.GetRelativePath(decodedRoot, renderedFile).Replace('\\', '/');
        var sourcePath = $"content/{relative}";
        var targetPath = Path.GetFullPath(Path.Combine(libraryRoot, sourcePath.Replace('/', Path.DirectorySeparatorChar)));
        var safeRoot = Path.EndsInDirectorySeparator(libraryRoot) ? libraryRoot : libraryRoot + Path.DirectorySeparatorChar;
        if (!targetPath.StartsWith(safeRoot, StringComparison.OrdinalIgnoreCase) || !File.Exists(targetPath))
        {
            skipped++;
            missingTarget++;
            audit.Add($"{sourcePath}\tMissingTarget\t0\t0\t0\t0");
            continue;
        }

        var identity = connection.CreateCommand();
        identity.CommandText = """
            SELECT DocumentName,DocumentVersion FROM Clauses WHERE SourcePath=$path
            UNION ALL SELECT DocumentName,DocumentVersion FROM Pages WHERE SourcePath=$path
            UNION ALL SELECT DocumentName,DocumentVersion FROM Tables WHERE SourcePath=$path
            UNION ALL SELECT DocumentName,DocumentVersion FROM Figures WHERE SourcePath=$path
            LIMIT 1;
            """;
        identity.Parameters.AddWithValue("$path", sourcePath);
        string? documentName = null;
        string? documentVersion = null;
        await using (var reader = await identity.ExecuteReaderAsync())
        {
            if (await reader.ReadAsync())
            {
                documentName = reader.GetString(0);
                documentVersion = reader.GetString(1);
            }
        }
        if (documentName is null || documentVersion is null)
        {
            skipped++;
            missingIdentity++;
            audit.Add($"{sourcePath}\tMissingIdentity\t0\t0\t0\t0");
            continue;
        }

        var clauseCount = connection.CreateCommand();
        clauseCount.CommandText = "SELECT COUNT(*) FROM Clauses WHERE SourcePath=$path";
        clauseCount.Parameters.AddWithValue("$path", sourcePath);
        var existingClauses = Convert.ToInt64(await clauseCount.ExecuteScalarAsync());
        var renderedHtml = await File.ReadAllTextAsync(renderedFile, System.Text.Encoding.UTF8);
        var (clauseHtml, clauses) = ClauseParser.Parse(HtmlSanitizer.Sanitize(renderedHtml));
        var (safeHtml, tables, figures) = HtmlEvidenceExtractor.Extract(clauseHtml, sourcePath);
        if (clauses.Count < existingClauses)
        {
            clauseMismatch++;
            var currentHtml = await File.ReadAllTextAsync(targetPath, System.Text.Encoding.UTF8);
            var mergedHtml = LegacyPageStructureMerger.Merge(
                currentHtml,
                safeHtml,
                out var appendedTables,
                out var appendedImages);
            if (appendedTables > 0 || appendedImages > 0)
            {
                var (mergedSafeHtml, mergedTables, mergedFigures) =
                    HtmlEvidenceExtractor.Extract(mergedHtml, sourcePath);
                await File.WriteAllTextAsync(targetPath, mergedSafeHtml, new System.Text.UTF8Encoding(false));
                tables = mergedTables;
                figures = mergedFigures;
                safeHtml = mergedSafeHtml;
                merged++;
                tablesRestored += appendedTables;
                imagesRestored += appendedImages;
                audit.Add(
                    $"{sourcePath}\tMergedStructure\t{existingClauses}\t{clauses.Count}\t{appendedTables}\t{appendedImages}");
            }
            else
            {
                retained++;
                audit.Add(
                    $"{sourcePath}\tRetainedExisting\t{existingClauses}\t{clauses.Count}\t0\t0");
                continue;
            }
        }
        else
        {
            await File.WriteAllTextAsync(targetPath, safeHtml, new System.Text.UTF8Encoding(false));
            repaired++;
            tablesRestored += tables.Count;
            imagesRestored += figures.Count;
            audit.Add($"{sourcePath}\tReplaced\t{existingClauses}\t{clauses.Count}\t{tables.Count}\t{figures.Count}");
        }
        foreach (var table in tables)
        {
            var upsert = connection.CreateCommand();
            upsert.CommandText = """
                INSERT INTO Tables(DocumentName,DocumentVersion,Title,SourcePath,Anchor,Markdown,PlainText)
                VALUES($name,$version,$title,$path,$anchor,$markdown,$plain)
                ON CONFLICT(DocumentName,DocumentVersion,SourcePath,Anchor) DO UPDATE SET
                  Title=excluded.Title,Markdown=excluded.Markdown,PlainText=excluded.PlainText;
                """;
            upsert.Parameters.AddWithValue("$name", documentName);
            upsert.Parameters.AddWithValue("$version", documentVersion);
            upsert.Parameters.AddWithValue("$title", table.Title);
            upsert.Parameters.AddWithValue("$path", sourcePath);
            upsert.Parameters.AddWithValue("$anchor", table.Anchor);
            upsert.Parameters.AddWithValue("$markdown", table.Markdown);
            upsert.Parameters.AddWithValue("$plain", table.PlainText);
            await upsert.ExecuteNonQueryAsync();
        }
        if ((repaired + merged) % 500 == 0)
            Console.WriteLine($"Rendered tree repair: {index + 1}/{renderedFiles.Count}; repaired={repaired}; merged={merged}; retained={retained}; skipped={skipped}; tables={tablesRestored}; images={imagesRestored}");
    }
    var auditPath = Path.Combine(decodedRoot, "repair-audit.tsv");
    await File.WriteAllLinesAsync(auditPath, audit, new System.Text.UTF8Encoding(false));
    Console.WriteLine(
        $"Rendered tree repair ready: files={renderedFiles.Count}; repaired={repaired}; merged={merged}; " +
        $"retained={retained}; skipped={skipped}; missingTarget={missingTarget}; missingIdentity={missingIdentity}; " +
        $"clauseMismatch={clauseMismatch}; tables={tablesRestored}; images={imagesRestored}; audit={auditPath}");
    return skipped == 0 ? 0 : 3;
}

if (args.Length >= 4 && args[0].Equals("--repair-rendered-page", StringComparison.OrdinalIgnoreCase))
{
    var libraryRoot = Path.GetFullPath(args[1]);
    var sourcePath = args[2].Replace('\\', '/').TrimStart('/');
    var renderedHtmlPath = Path.GetFullPath(args[3]);
    var targetPath = Path.GetFullPath(Path.Combine(libraryRoot, sourcePath.Replace('/', Path.DirectorySeparatorChar)));
    var safeRoot = Path.EndsInDirectorySeparator(libraryRoot) ? libraryRoot : libraryRoot + Path.DirectorySeparatorChar;
    if (!targetPath.StartsWith(safeRoot, StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException($"修复页面路径越界：{sourcePath}");
    if (!File.Exists(renderedHtmlPath)) throw new FileNotFoundException("找不到已解码页面。", renderedHtmlPath);

    var connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = Path.Combine(libraryRoot, "library.sqlite"),
        Mode = SqliteOpenMode.ReadWrite
    }.ToString();
    string documentName;
    string documentVersion;
    long existingClauseCount;
    await using (var connection = new SqliteConnection(connectionString))
    {
        await connection.OpenAsync();
        var identity = connection.CreateCommand();
        identity.CommandText = """
            SELECT DocumentName,DocumentVersion FROM Clauses WHERE SourcePath=$path
            UNION ALL SELECT DocumentName,DocumentVersion FROM Pages WHERE SourcePath=$path
            UNION ALL SELECT DocumentName,DocumentVersion FROM Tables WHERE SourcePath=$path
            UNION ALL SELECT DocumentName,DocumentVersion FROM Figures WHERE SourcePath=$path
            LIMIT 1;
            """;
        identity.Parameters.AddWithValue("$path", sourcePath);
        await using var reader = await identity.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) throw new InvalidOperationException($"数据库中找不到页面：{sourcePath}");
        documentName = reader.GetString(0);
        documentVersion = reader.GetString(1);
        await reader.DisposeAsync();
        var clauseCount = connection.CreateCommand();
        clauseCount.CommandText = "SELECT COUNT(*) FROM Clauses WHERE SourcePath=$path";
        clauseCount.Parameters.AddWithValue("$path", sourcePath);
        existingClauseCount = Convert.ToInt64(await clauseCount.ExecuteScalarAsync());
    }

    var renderedHtml = await File.ReadAllTextAsync(renderedHtmlPath, System.Text.Encoding.UTF8);
    var (clauseHtml, clauses) = ClauseParser.Parse(HtmlSanitizer.Sanitize(renderedHtml));
    var (safeHtml, tables, figures) = HtmlEvidenceExtractor.Extract(clauseHtml, sourcePath);
    if (clauses.Count < existingClauseCount)
        throw new InvalidDataException(
            $"拒绝修复：页面原有 {existingClauseCount} 条条文，解码后仅识别 {clauses.Count} 条。");
    Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
    await File.WriteAllTextAsync(targetPath, safeHtml, new System.Text.UTF8Encoding(false));
    var database = new LibraryDatabase(Path.Combine(libraryRoot, "library.sqlite"));
    await database.InitializeAsync();
    await database.ReplaceEvidenceAsync(documentName, documentVersion, sourcePath, tables, figures);
    await database.ReplacePageAsync(
        documentName,
        documentVersion,
        Path.GetDirectoryName(sourcePath)?.Replace('\\', '/') ?? string.Empty,
        sourcePath,
        clauses);
    Console.WriteLine($"Rendered page repaired: clauses={clauses.Count}; tables={tables.Count}; figures={figures.Count}; path={sourcePath}");
    return tables.Count > 0 ? 0 : 2;
}

if (args.Length >= 2 && args[0].Equals("--build-reader-cache", StringComparison.OrdinalIgnoreCase))
{
    var libraryRoot = Path.GetFullPath(args[1]);
    var force = args.Any(arg => arg.Equals("--force", StringComparison.OrdinalIgnoreCase));
    var database = new LibraryDatabase(Path.Combine(libraryRoot, "library.sqlite"));
    await database.InitializeAsync();
    var standards = await database.GetStandardDocumentsAsync();
    var outputRoot = Path.Combine(libraryRoot, "reader-cache");
    var compiler = new ContinuousReaderCompiler();
    long bytes = 0;
    for (var index = 0; index < standards.Count; index++)
    {
        var standard = standards[index];
        var pages = await database.GetStandardPagesAsync(standard.Key);
        var result = await compiler.CompileAsync(libraryRoot, outputRoot, standard, pages, force);
        bytes += result.ByteLength;
        Console.WriteLine($"Reader cache: {index + 1}/{standards.Count}; pages={pages.Count}; {standard.Name}");
    }
    Console.WriteLine($"Reader cache ready: standards={standards.Count}; bytes={bytes}; path={outputRoot}");
    return 0;
}

if (args.Length >= 3 && args[0].Equals("--reader-smoke", StringComparison.OrdinalIgnoreCase))
{
    var libraryRoot = Path.GetFullPath(args[1]);
    var database = new LibraryDatabase(Path.Combine(libraryRoot, "library.sqlite"));
    await database.InitializeAsync();
    var standard = (await database.GetStandardDocumentsAsync())
        .FirstOrDefault(item => item.Name.Contains(args[2], StringComparison.OrdinalIgnoreCase))
        ?? throw new InvalidOperationException($"找不到规范：{args[2]}");
    var pages = await database.GetStandardPagesAsync(standard.Key);
    var outline = await database.GetStandardOutlineAsync(standard.Key);
    var outputRoot = Path.Combine(libraryRoot, "reader-cache-smoke");
    var result = await new ContinuousReaderCompiler()
        .CompileAsync(libraryRoot, outputRoot, standard, pages, force: true);
    var html = await File.ReadAllTextAsync(Path.Combine(outputRoot, result.FileName));
    var sectionCount = System.Text.RegularExpressions.Regex.Matches(html, "class=\"source-page\"").Count;
    var iframeCount = System.Text.RegularExpressions.Regex.Matches(
        html,
        "<iframe\\s+class=\"original-view\"",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase).Count;
    Console.WriteLine(
        $"Reader smoke: standard={standard.Name}; pages={pages.Count}; chapters={outline.Count}; " +
        $"sections={sectionCount}; original-views={iframeCount}; bytes={result.ByteLength}");
    foreach (var chapter in outline.Take(8))
        Console.WriteLine($"Chapter: {chapter.DisplayTitle}; clauses={chapter.ClauseCount}; source={chapter.FirstSourcePath}#{chapter.Anchor}");
    return pages.Count > 1 && outline.Count > 0 &&
           sectionCount == pages.Count && iframeCount == pages.Count ? 0 : 2;
}

if (args.Length >= 2 && args[0].Equals("--repair-html-encoding", StringComparison.OrdinalIgnoreCase))
{
    var libraryRoot = Path.GetFullPath(args[1]);
    var contentRoot = Path.Combine(libraryRoot, "content");
    if (!Directory.Exists(contentRoot)) throw new DirectoryNotFoundException(contentRoot);
    var files = Directory.EnumerateFiles(contentRoot, "*.*", SearchOption.AllDirectories)
        .Where(path => Path.GetExtension(path).Equals(".htm", StringComparison.OrdinalIgnoreCase) ||
                       Path.GetExtension(path).Equals(".html", StringComparison.OrdinalIgnoreCase))
        .ToList();
    var repaired = 0;
    for (var index = 0; index < files.Count; index++)
    {
        var html = await File.ReadAllTextAsync(files[index], System.Text.Encoding.UTF8);
        if (html.Contains("charset=\"utf-8\"", StringComparison.OrdinalIgnoreCase) ||
            html.Contains("charset='utf-8'", StringComparison.OrdinalIgnoreCase)) continue;
        var repairedHtml = HtmlDocumentEncoding.EnsureUtf8Meta(html);
        await File.WriteAllTextAsync(files[index], repairedHtml, new System.Text.UTF8Encoding(false));
        repaired++;
        if (repaired % 500 == 0) Console.WriteLine($"HTML encoding repair: {index + 1}/{files.Count}; repaired={repaired}");
    }
    Console.WriteLine($"HTML encoding repair complete: files={files.Count}; repaired={repaired}");
    return 0;
}

if (args.Length >= 3 && args[0].Equals("--ux-smoke", StringComparison.OrdinalIgnoreCase))
{
    var libraryRoot = Path.GetFullPath(args[1]);
    var databasePath = Directory.Exists(libraryRoot) ? Path.Combine(libraryRoot, "library.sqlite") : libraryRoot;
    var database = new LibraryDatabase(databasePath);
    await database.InitializeAsync();
    var direct = await database.SearchAsync(args[2], 100);
    var experience = await database.SearchWithExperienceAsync(args[2], candidateLimit: 150);
    var first = experience.Results.Take(20).ToList();
    var standards = await database.GetStandardDocumentsAsync();
    var firstNavigable = first.FirstOrDefault(item => !string.IsNullOrWhiteSpace(item.SourcePath));
    var readingWindow = firstNavigable is null
        ? []
        : await database.GetReadingWindowAsync(firstNavigable.SourcePath, 3, 5);
    Console.WriteLine(
        $"UX smoke: first20 clauses={first.Count(item => item.ContentKind == "Clause")}; " +
        $"tables={first.Count(item => item.ContentKind == "Table")}; figures={first.Count(item => item.ContentKind == "Figure")}; " +
        $"standards={standards.Count}; reading-window={readingWindow.Count}; " +
        $"direct clauses={direct.Count(item => item.ContentKind == "Clause")}, tables={direct.Count(item => item.ContentKind == "Table")}, figures={direct.Count(item => item.ContentKind == "Figure")}");
    foreach (var item in first.Take(8))
        Console.WriteLine($"{item.ContentKind}|{item.StandardName}|{item.DisplayTitle}|{item.SourcePath}#{item.Anchor}");
    return first.Count > 0 && first[0].ContentKind == "Clause" && standards.Count > 0 && readingWindow.Count > 1 ? 0 : 2;
}

if (args.Length >= 3 && args[0].Equals("--search-fast-smoke", StringComparison.OrdinalIgnoreCase))
{
    var libraryRoot = Path.GetFullPath(args[1]);
    var databasePath = Directory.Exists(libraryRoot) ? Path.Combine(libraryRoot, "library.sqlite") : libraryRoot;
    var database = new LibraryDatabase(databasePath);
    await database.InitializeAsync();
    var stopwatch = System.Diagnostics.Stopwatch.StartNew();
    var experience = await database.SearchWithExperienceFastAsync(args[2], null, 180, null);
    var clauseCount = experience.Results.Count(item => item.ContentKind == "Clause");
    var tableCount = experience.Results.Count(item => item.ContentKind == "Table");
    Console.WriteLine($"Fast search: elapsed-ms={stopwatch.ElapsedMilliseconds}; results={experience.Results.Count}; clauses={clauseCount}; tables={tableCount}");
    return experience.Results.Count > 0 ? 0 : 2;
}

if (args.Length >= 2 && args[0].Equals("--embedding-stress", StringComparison.OrdinalIgnoreCase) &&
    int.TryParse(args[1], out var stressIterations) && stressIterations > 0)
{
    var modelDirectory = SemanticModelLocator.Find()
        ?? throw new DirectoryNotFoundException("找不到随软件提供的本地 Embedding 模型。");
    using var engine = new LocalEmbeddingEngine(modelDirectory);
    var baseline = Environment.WorkingSet;
    var stopwatch = System.Diagnostics.Stopwatch.StartNew();
    for (var index = 1; index <= stressIterations; index++)
    {
        var text = $"混凝土梁构造要求、楼面活荷载标准值与抗震等级校核 {index % 23}";
        var vector = engine.EmbedDocument(text);
        if (vector.Length != LocalEmbeddingEngine.Dimensions)
            throw new InvalidDataException("Embedding 输出维度异常。");
        if (index % 128 == 0 || index == stressIterations)
            Console.WriteLine($"Embedding stress: {index}/{stressIterations}; working-set={Environment.WorkingSet / 1024 / 1024} MB");
    }
    Console.WriteLine($"Embedding stress passed: iterations={stressIterations}; elapsed={stopwatch.Elapsed}; delta-working-set={(Environment.WorkingSet - baseline) / 1024 / 1024} MB");
    return 0;
}

if (args.Length >= 1 && args[0].Equals("--embedding-smoke", StringComparison.OrdinalIgnoreCase))
{
    var explicitModel = args.Length >= 2 ? Path.GetFullPath(args[1]) : null;
    var modelDirectory = SemanticModelLocator.Find(explicitModel)
        ?? throw new DirectoryNotFoundException("找不到本地 embedding 模型。");
    using var engine = new LocalEmbeddingEngine(modelDirectory);
    var text = args.Length >= 3 && args[2].Equals("--long", StringComparison.OrdinalIgnoreCase)
        ? string.Concat(Enumerable.Repeat("混凝土梁构造要求与楼面活荷载标准值。", 80))
        : "混凝土梁构造要求与楼面活荷载标准值";
    var textFileIndex = Array.FindIndex(args, argument => argument.Equals("--text-file", StringComparison.OrdinalIgnoreCase));
    if (textFileIndex >= 0 && textFileIndex + 1 < args.Length)
        text = await File.ReadAllTextAsync(Path.GetFullPath(args[textFileIndex + 1]));
    var payloadIndex = Array.FindIndex(args, argument => argument.Equals("--payload", StringComparison.OrdinalIgnoreCase));
    if (payloadIndex >= 0 && payloadIndex + 1 < args.Length)
    {
        var payload = System.Text.Json.JsonSerializer.Deserialize<SemanticRetryPayload>(
            await File.ReadAllTextAsync(Path.GetFullPath(args[payloadIndex + 1])))
            ?? throw new InvalidDataException("Invalid semantic retry payload.");
        var slice = 0;
        var smokeSliceIndex = Array.FindIndex(args, argument => argument.Equals("--slice", StringComparison.OrdinalIgnoreCase));
        if (smokeSliceIndex >= 0 && smokeSliceIndex + 1 < args.Length && !int.TryParse(args[smokeSliceIndex + 1], out slice))
            throw new ArgumentException("--slice requires a valid index.");
        text = payload.Texts[slice];
    }
    if (args.Length >= 5 && args[2].Equals("--clause", StringComparison.OrdinalIgnoreCase) && long.TryParse(args[3], out var clauseId))
    {
        var libraryRoot = Path.GetFullPath(args[4]);
        var databasePath = Directory.Exists(libraryRoot) ? Path.Combine(libraryRoot, "library.sqlite") : libraryRoot;
        await using var connection = new SqliteConnection($"Data Source={databasePath};Mode=ReadOnly");
        await connection.OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText = "SELECT Body FROM Clauses WHERE Id=$id";
        command.Parameters.AddWithValue("$id", clauseId);
        text = Convert.ToString(await command.ExecuteScalarAsync()) ?? throw new InvalidOperationException("条文不存在。");
    }
    if (args.Length >= 5 && args[2].Equals("--semantic-key", StringComparison.OrdinalIgnoreCase))
    {
        var libraryRoot = Path.GetFullPath(args[3]);
        var databasePath = Directory.Exists(libraryRoot) ? Path.Combine(libraryRoot, "library.sqlite") : libraryRoot;
        var stableKey = args[4];
        await using var connection = new SqliteConnection($"Data Source={databasePath};Mode=ReadOnly");
        await connection.OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText = "SELECT SourceKind,SourceId,Body FROM SemanticDocuments WHERE StableKey=$key";
        command.Parameters.AddWithValue("$key", stableKey);
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) throw new InvalidOperationException("Semantic source was not found.");
        var kind = reader.GetString(0);
        var sourceId = reader.GetInt64(1);
        if (kind == "Clause")
        {
            await reader.DisposeAsync();
            var clause = connection.CreateCommand();
            clause.CommandText = "SELECT Body FROM Clauses WHERE Id=$id";
            clause.Parameters.AddWithValue("$id", sourceId);
            text = Convert.ToString(await clause.ExecuteScalarAsync()) ?? throw new InvalidOperationException("Clause source was not found.");
        }
        else
        {
            text = reader.GetString(2);
        }
    }
    if (args.Any(arg => arg.Equals("--truncate", StringComparison.OrdinalIgnoreCase)))
        text = text[..Math.Min(240, text.Length)];
    var vector = engine.EmbedDocument(text);
    var outputVectorIndex = Array.FindIndex(args, argument => argument.Equals("--output-vector", StringComparison.OrdinalIgnoreCase));
    if (outputVectorIndex >= 0)
    {
        if (outputVectorIndex + 1 >= args.Length) throw new ArgumentException("--output-vector requires a file path.");
        var bytes = new byte[vector.Length * sizeof(float)];
        Buffer.BlockCopy(vector, 0, bytes, 0, bytes.Length);
        await File.WriteAllBytesAsync(Path.GetFullPath(args[outputVectorIndex + 1]), bytes);
    }
    Console.WriteLine($"Embedding smoke passed: model={LocalEmbeddingEngine.DefaultModelId}; sequence={engine.SequenceLength}; dimensions={vector.Length}");
    return 0;
}

if (args.Length >= 3 && args[0].Equals("--semantic-search-smoke", StringComparison.OrdinalIgnoreCase))
{
    var libraryRoot = Path.GetFullPath(args[1]);
    var modelDirectory = SemanticModelLocator.Find()
        ?? throw new DirectoryNotFoundException("找不到本地 embedding 模型。");
    var databasePath = Directory.Exists(libraryRoot) ? Path.Combine(libraryRoot, "library.sqlite") : libraryRoot;
    var results = await new SemanticIndexSearcher(databasePath, modelDirectory).SearchAsync(args[2], 8);
    Console.WriteLine($"Semantic search: question={args[2]}; results={results.Count}");
    foreach (var item in results.Take(3))
        Console.WriteLine($"{item.ContentKind}|{item.DisplayTitle}|{item.SourcePath}#{item.Anchor}");
    return results.Count > 0 ? 0 : 2;
}

if (args.Length >= 2 && args[0].Equals("--semantic-status", StringComparison.OrdinalIgnoreCase))
{
    var libraryRoot = Path.GetFullPath(args[1]);
    var databasePath = Directory.Exists(libraryRoot) ? Path.Combine(libraryRoot, "library.sqlite") : libraryRoot;
    await using var connection = new SqliteConnection($"Data Source={databasePath};Mode=ReadOnly");
    await connection.OpenAsync();
    var command = connection.CreateCommand();
    command.CommandText = """
        SELECT
          (SELECT COUNT(*) FROM SemanticDocuments),
          (SELECT COUNT(*) FROM SemanticEmbeddings WHERE ModelId=$model),
          (SELECT COUNT(*) FROM SemanticEmbeddingSkips WHERE ModelId=$model);
        """;
    command.Parameters.AddWithValue("$model", LocalEmbeddingEngine.DefaultModelId);
    await using var reader = await command.ExecuteReaderAsync();
    await reader.ReadAsync();
    var completed = reader.GetInt64(1) + reader.GetInt64(2);
    Console.WriteLine($"Semantic status: {completed}/{reader.GetInt64(0)} (embedded={reader.GetInt64(1)}, skipped={reader.GetInt64(2)})");
    return 0;
}

if (args.Length >= 2 && args[0].Equals("--backfill-structured-evidence", StringComparison.OrdinalIgnoreCase))
{
    var libraryRoot = Path.GetFullPath(args[1]);
    var databasePath = Directory.Exists(libraryRoot) ? Path.Combine(libraryRoot, "library.sqlite") : libraryRoot;
    var maxTables = args.Length >= 3 && int.TryParse(args[2], out var parsedMax) ? parsedMax : 100;
    var database = new LibraryDatabase(databasePath);
    var backfillProgress = await database.BackfillStructuredEvidenceAsync(maxTables);
    Console.WriteLine($"Structured backfill checkpoint: tables={backfillProgress.TablesMaterialized}; formulas={backfillProgress.FormulasMaterialized}");
    return 0;
}

if (args.Length >= 2 && args[0].Equals("--backfill-standard-metadata", StringComparison.OrdinalIgnoreCase))
{
    var libraryRoot = Path.GetFullPath(args[1]);
    var databasePath = Directory.Exists(libraryRoot) ? Path.Combine(libraryRoot, "library.sqlite") : libraryRoot;
    var database = new LibraryDatabase(databasePath);
    var metadataProgress = await database.BackfillStandardMetadataAsync(
        Directory.Exists(libraryRoot) ? libraryRoot : null);
    Console.WriteLine($"Standard metadata backfill: standards={metadataProgress.StandardsMaterialized}; sections={metadataProgress.SectionsMaterialized}; aggregate-review={metadataProgress.AggregateSourcesFlagged}");
    return 0;
}

if (args.Length >= 2 && args[0].Equals("--semantic-skip-next", StringComparison.OrdinalIgnoreCase))
{
    var libraryRoot = Path.GetFullPath(args[1]);
    var databasePath = Directory.Exists(libraryRoot) ? Path.Combine(libraryRoot, "library.sqlite") : libraryRoot;
    var reason = args.Length >= 3 ? args[2] : "worker timeout";
    await using var connection = new SqliteConnection($"Data Source={databasePath};Mode=ReadWrite");
    await connection.OpenAsync();
    var schema = connection.CreateCommand();
    schema.CommandText = """
        CREATE TABLE IF NOT EXISTS SemanticEmbeddingSkips (
            StableKey TEXT NOT NULL PRIMARY KEY, ContentHash TEXT NOT NULL, ModelId TEXT NOT NULL,
            Reason TEXT NOT NULL, UpdatedUtc TEXT NOT NULL);
        """;
    await schema.ExecuteNonQueryAsync();
    var command = connection.CreateCommand();
    command.CommandText = """
        SELECT d.StableKey FROM SemanticDocuments d
        LEFT JOIN SemanticEmbeddings e ON e.StableKey=d.StableKey AND e.ModelId=$model
        LEFT JOIN SemanticEmbeddingSkips s ON s.StableKey=d.StableKey AND s.ModelId=$model
        WHERE e.StableKey IS NULL AND s.StableKey IS NULL ORDER BY d.Id LIMIT 1;
        """;
    command.Parameters.AddWithValue("$model", LocalEmbeddingEngine.DefaultModelId);
    var key = Convert.ToString(await command.ExecuteScalarAsync());
    if (string.IsNullOrWhiteSpace(key)) { Console.WriteLine("Semantic skip: none"); return 0; }
    var insert = connection.CreateCommand();
    insert.CommandText = "INSERT INTO SemanticEmbeddingSkips VALUES($key,'',$model,$reason,$now)";
    insert.Parameters.AddWithValue("$key", key);
    insert.Parameters.AddWithValue("$model", LocalEmbeddingEngine.DefaultModelId);
    insert.Parameters.AddWithValue("$reason", reason);
    insert.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
    await insert.ExecuteNonQueryAsync();
    Console.WriteLine($"Semantic skip: {key}");
    return 0;
}

if (args.Length >= 2 && args[0].Equals("--semantic-retry-next", StringComparison.OrdinalIgnoreCase))
{
    var libraryRoot = Path.GetFullPath(args[1]);
    var databasePath = Directory.Exists(libraryRoot) ? Path.Combine(libraryRoot, "library.sqlite") : libraryRoot;
    var modelDirectory = SemanticModelLocator.Find()
        ?? throw new DirectoryNotFoundException("Cannot find the bundled local embedding model.");
    var result = await new SemanticIndexBuilder(databasePath, modelDirectory).RetryNextSkippedAsync();
    Console.WriteLine($"Semantic retry: found={result.Found}; recovered={result.Recovered}; key={result.StableKey ?? "none"}; detail={result.Detail}");
    return result.Found && !result.Recovered ? 3 : 0;
}

if (args.Length >= 3 && args[0].Equals("--semantic-retry-export", StringComparison.OrdinalIgnoreCase))
{
    var libraryRoot = Path.GetFullPath(args[1]);
    var outputPath = Path.GetFullPath(args[2]);
    var databasePath = Directory.Exists(libraryRoot) ? Path.Combine(libraryRoot, "library.sqlite") : libraryRoot;
    var modelDirectory = SemanticModelLocator.Find()
        ?? throw new DirectoryNotFoundException("Cannot find the bundled local embedding model.");
    var payload = await new SemanticIndexBuilder(databasePath, modelDirectory).ExportNextRetryPayloadAsync();
    if (payload is null) { Console.WriteLine("Semantic retry export: none"); return 0; }
    await File.WriteAllTextAsync(outputPath, System.Text.Json.JsonSerializer.Serialize(payload), new System.Text.UTF8Encoding(false));
    Console.WriteLine($"Semantic retry export: key={payload.StableKey}; slices={payload.Texts.Count}");
    return 0;
}

if (args.Length >= 3 && args[0].Equals("--semantic-retry-embed", StringComparison.OrdinalIgnoreCase))
{
    var payloadPath = Path.GetFullPath(args[1]);
    var vectorPath = Path.GetFullPath(args[2]);
    var modelDirectory = SemanticModelLocator.Find()
        ?? throw new DirectoryNotFoundException("Cannot find the bundled local embedding model.");
    var payload = System.Text.Json.JsonSerializer.Deserialize<SemanticRetryPayload>(await File.ReadAllTextAsync(payloadPath))
        ?? throw new InvalidDataException("Invalid semantic retry payload.");
    var sliceIndex = 0;
    var sliceArgument = Array.FindIndex(args, argument => argument.Equals("--slice", StringComparison.OrdinalIgnoreCase));
    if (sliceArgument >= 0 && (sliceArgument + 1 >= args.Length || !int.TryParse(args[sliceArgument + 1], out sliceIndex)))
        throw new ArgumentException("--slice requires a valid zero-based index.");
    if (sliceIndex < 0 || sliceIndex >= payload.Texts.Count) throw new ArgumentOutOfRangeException(nameof(sliceIndex));
    var oneSlice = payload with { Texts = [payload.Texts[sliceIndex]] };
    var vector = new SemanticIndexBuilder("unused", modelDirectory).EmbedRecoveryPayload(oneSlice);
    var bytes = new byte[vector.Length * sizeof(float)];
    Buffer.BlockCopy(vector, 0, bytes, 0, bytes.Length);
    await File.WriteAllBytesAsync(vectorPath, bytes);
    Console.WriteLine($"Semantic retry embed: key={payload.StableKey}; dimensions={vector.Length}");
    return 0;
}

// Recovery worker: the ONNX process owns only the model plus one short SQLite
// read, then writes raw vector bytes.  JSON deserialization and SQLite writes
// stay outside this process so a native allocator fault cannot poison either.
if (args.Length >= 4 && args[0].Equals("--semantic-retry-embed-db", StringComparison.OrdinalIgnoreCase))
{
    var libraryRoot = Path.GetFullPath(args[1]);
    var stableKey = args[2];
    var vectorPath = Path.GetFullPath(args[3]);
    var databasePath = Directory.Exists(libraryRoot) ? Path.Combine(libraryRoot, "library.sqlite") : libraryRoot;
    var modelDirectory = SemanticModelLocator.Find()
        ?? throw new DirectoryNotFoundException("Cannot find the bundled local embedding model.");
    Console.Error.WriteLine("recovery-worker: loading model");
    using var engine = new LocalEmbeddingEngine(modelDirectory);
    string body;
    Console.Error.WriteLine("recovery-worker: reading source");
    await using (var connection = new SqliteConnection($"Data Source={databasePath};Mode=ReadOnly"))
    {
        await connection.OpenAsync();
        var command = connection.CreateCommand();
        // Clause bodies are stored once in their source table and once in the
        // FTS document table.  Reading the source row follows the proven smoke
        // path and avoids loading FTS shadow-page state into this tiny worker.
        if (stableKey.StartsWith("Clause:", StringComparison.Ordinal) &&
            long.TryParse(stableKey["Clause:".Length..], out var clauseId))
        {
            command.CommandText = "SELECT Body FROM Clauses WHERE Id=$id";
            command.Parameters.AddWithValue("$id", clauseId);
        }
        else
        {
            command.CommandText = "SELECT Body FROM SemanticDocuments WHERE StableKey=$key";
            command.Parameters.AddWithValue("$key", stableKey);
        }
        body = Convert.ToString(await command.ExecuteScalarAsync())
            ?? throw new InvalidOperationException("Recovery document was not found.");
    }
    body = body[..Math.Min(240, body.Length)];
    Console.Error.WriteLine($"recovery-worker: embedding {body.Length} chars");
    var vector = engine.EmbedDocument(body);
    var bytes = new byte[vector.Length * sizeof(float)];
    Buffer.BlockCopy(vector, 0, bytes, 0, bytes.Length);
    Console.Error.WriteLine("recovery-worker: writing vector");
    await File.WriteAllBytesAsync(vectorPath, bytes);
    Console.WriteLine($"Semantic retry db-worker: key={stableKey}; dimensions={vector.Length}");
    return 0;
}

if (args.Length >= 3 && args[0].Equals("--semantic-retry-merge", StringComparison.OrdinalIgnoreCase))
{
    var outputPath = Path.GetFullPath(args[1]);
    var inputPaths = args.Skip(2).Select(Path.GetFullPath).ToList();
    var vectors = new List<float[]>();
    foreach (var inputPath in inputPaths)
    {
        var bytes = await File.ReadAllBytesAsync(inputPath);
        if (bytes.Length != LocalEmbeddingEngine.Dimensions * sizeof(float))
            throw new InvalidDataException($"Invalid recovery vector: {inputPath}");
        var vector = new float[LocalEmbeddingEngine.Dimensions];
        Buffer.BlockCopy(bytes, 0, vector, 0, bytes.Length);
        vectors.Add(vector);
    }
    var merged = new float[LocalEmbeddingEngine.Dimensions];
    foreach (var vector in vectors)
        for (var index = 0; index < merged.Length; index++) merged[index] += vector[index];
    var norm = MathF.Sqrt(merged.Sum(value => value * value));
    if (norm <= 0) throw new InvalidDataException("Merged recovery vector has zero norm.");
    for (var index = 0; index < merged.Length; index++) merged[index] /= norm;
    var output = new byte[merged.Length * sizeof(float)];
    Buffer.BlockCopy(merged, 0, output, 0, output.Length);
    await File.WriteAllBytesAsync(outputPath, output);
    Console.WriteLine($"Semantic retry merge: vectors={vectors.Count}; dimensions={merged.Length}");
    return 0;
}

if (args.Length >= 4 && args[0].Equals("--semantic-retry-commit", StringComparison.OrdinalIgnoreCase))
{
    var libraryRoot = Path.GetFullPath(args[1]);
    var payloadPath = Path.GetFullPath(args[2]);
    var vectorPath = Path.GetFullPath(args[3]);
    var databasePath = Directory.Exists(libraryRoot) ? Path.Combine(libraryRoot, "library.sqlite") : libraryRoot;
    var modelDirectory = SemanticModelLocator.Find() ?? AppContext.BaseDirectory;
    var payload = System.Text.Json.JsonSerializer.Deserialize<SemanticRetryPayload>(await File.ReadAllTextAsync(payloadPath))
        ?? throw new InvalidDataException("Invalid semantic retry payload.");
    await new SemanticIndexBuilder(databasePath, modelDirectory).CommitRecoveryPayloadAsync(payload, await File.ReadAllBytesAsync(vectorPath));
    Console.WriteLine($"Semantic retry commit: key={payload.StableKey}");
    return 0;
}

if (args.Length >= 4 && args[0].Equals("--semantic-retry-commit-key", StringComparison.OrdinalIgnoreCase))
{
    var libraryRoot = Path.GetFullPath(args[1]);
    var databasePath = Directory.Exists(libraryRoot) ? Path.Combine(libraryRoot, "library.sqlite") : libraryRoot;
    var modelDirectory = SemanticModelLocator.Find() ?? AppContext.BaseDirectory;
    await new SemanticIndexBuilder(databasePath, modelDirectory)
        .CommitRecoveryVectorByKeyAsync(args[2], await File.ReadAllBytesAsync(Path.GetFullPath(args[3])));
    Console.WriteLine($"Semantic retry commit: key={args[2]}");
    return 0;
}

if (args.Length >= 4 && args[0].Equals("--semantic-retry-fail", StringComparison.OrdinalIgnoreCase))
{
    var libraryRoot = Path.GetFullPath(args[1]);
    var payloadPath = Path.GetFullPath(args[2]);
    var databasePath = Directory.Exists(libraryRoot) ? Path.Combine(libraryRoot, "library.sqlite") : libraryRoot;
    var payload = System.Text.Json.JsonSerializer.Deserialize<SemanticRetryPayload>(await File.ReadAllTextAsync(payloadPath))
        ?? throw new InvalidDataException("Invalid semantic retry payload.");
    var modelDirectory = SemanticModelLocator.Find() ?? AppContext.BaseDirectory;
    await new SemanticIndexBuilder(databasePath, modelDirectory).MarkRecoveryPayloadFailedAsync(payload, args[3]);
    Console.WriteLine($"Semantic retry failure recorded: key={payload.StableKey}");
    return 0;
}

if (args.Length >= 2 && args[0].Equals("--build-semantic-index", StringComparison.OrdinalIgnoreCase))
{
    var libraryRoot = Path.GetFullPath(args[1]);
    var databasePath = Directory.Exists(libraryRoot) ? Path.Combine(libraryRoot, "library.sqlite") : libraryRoot;
    var maxNew = int.MaxValue;
    var maxIndex = Array.FindIndex(args, arg => arg.Equals("--max-new", StringComparison.OrdinalIgnoreCase));
    if (maxIndex >= 0 && (maxIndex + 1 >= args.Length || !int.TryParse(args[maxIndex + 1], out maxNew) || maxNew <= 0))
        throw new ArgumentException("--max-new 必须跟随正整数。");
    var modelArgument = args.Skip(2).FirstOrDefault(arg =>
        !arg.Equals("--max-new", StringComparison.OrdinalIgnoreCase) &&
        !int.TryParse(arg, out _));
    var explicitModel = string.IsNullOrWhiteSpace(modelArgument) ? null : Path.GetFullPath(modelArgument);
    var modelDirectory = SemanticModelLocator.Find(explicitModel)
        ?? throw new DirectoryNotFoundException("找不到随软件提供的本地 Embedding 模型。");
    var semanticProgress = new Progress<SemanticIndexProgress>(item =>
        Console.WriteLine($"[semantic:{item.Stage}] {item.Current}/{item.Total} {item.Detail}"));
    var result = await new SemanticIndexBuilder(databasePath, modelDirectory)
        .BuildAsync(semanticProgress, maxNewDocuments: maxNew);
    Console.WriteLine($"Semantic index checkpoint: total={result.Total}; embedded={result.Embedded}; reused={result.Reused}; removed={result.Removed}");
    return 0;
}

if (args.Length >= 3 && args[0].Equals("--v2-import", StringComparison.OrdinalIgnoreCase))
{
    var v2MaxPages = args.Length >= 4 && int.TryParse(args[3], out var parsed) ? parsed : (int?)null;
    var v2Importer = new ChmImporter();
    var v2Progress = new Progress<ImportProgress>(item => Console.WriteLine($"[{item.Stage}] {item.Current}/{item.Total} {item.Detail}"));
    var v2Report = await v2Importer.ImportAsync(new ImportOptions(args[1], args[2], "结构专业规范图集大全", "2024-03", v2MaxPages, UseV2EvidenceLedger: true), v2Progress);
    Console.WriteLine($"V2 import stopped at: {v2Report.LibraryPath}");
    return 0;
}

if (args.Length >= 2 && args[0].Equals("--v2-evidence-status", StringComparison.OrdinalIgnoreCase))
{
    var v2Root = Path.GetFullPath(args[1]);
    var v2Store = new V2EvidenceStore(Path.Combine(v2Root, "evidence.v2.sqlite"));
    await v2Store.InitializeAsync();
    var summary = await v2Store.GetSummaryAsync();
    Console.WriteLine($"V2 evidence: artifacts={summary.Artifacts}; verified={summary.Verified}; candidates={summary.Candidates}; diagrams={summary.Diagrams}; pending-local={summary.PendingLocal}; pending-review={summary.PendingReview}; human-review={summary.HumanReviewRequired}; missing-source={summary.MissingSource}");
    return 0;
}

if (args.Length >= 2 && args[0].Equals("--v2-refresh-manifest", StringComparison.OrdinalIgnoreCase))
{
    var v2Root = Path.GetFullPath(args[1]);
    var legacyManifestPath = Path.Combine(v2Root, "manifest.json");
    var existing = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(legacyManifestPath));
    var sourceChm = existing.RootElement.GetProperty("sourceChm").GetString() ?? "unknown.chm";
    var database = new LibraryDatabase(Path.Combine(v2Root, "library.sqlite"));
    await database.InitializeAsync();
    var statistics = await database.GetImportStatisticsAsync();
    var evidence = new V2EvidenceStore(Path.Combine(v2Root, "evidence.v2.sqlite"));
    await evidence.InitializeAsync();
    var v2Manifest = V2BuildManifestWriter.Create(sourceChm, contentComplete: true, statistics.PagesProcessed, statistics.Clauses, await evidence.GetSummaryAsync());
    await V2BuildManifestWriter.WriteAsync(v2Root, v2Manifest);
    var legacyManifest = new { state = v2Manifest.State, importedAtUtc = DateTimeOffset.UtcNow, sourceChm, pagesProcessed = statistics.PagesProcessed, clausesImported = statistics.Clauses, pagesNeedingReview = statistics.PagesNeedingReview, tablesImported = statistics.Tables, figuresImported = statistics.Figures };
    await File.WriteAllTextAsync(legacyManifestPath, System.Text.Json.JsonSerializer.Serialize(legacyManifest), new System.Text.UTF8Encoding(false));
    Console.WriteLine($"V2 manifest refreshed: pages={statistics.PagesProcessed}; clauses={statistics.Clauses}; state={v2Manifest.State}");
    return 0;
}

if (args.Length >= 2 && args[0].Equals("--v2-run-local-evidence", StringComparison.OrdinalIgnoreCase))
{
    var v2Root = Path.GetFullPath(args[1]);
    var v2Count = args.Length >= 3 && int.TryParse(args[2], out var v2ParsedCount) ? Math.Clamp(v2ParsedCount, 1, 100) : 20;
    var v2Parallelism = args.Length >= 4 && int.TryParse(args[3], out var v2ParsedParallelism) ? Math.Clamp(v2ParsedParallelism, 1, 8) : 4;
    var v2Store = new V2EvidenceStore(Path.Combine(v2Root, "evidence.v2.sqlite"));
    await v2Store.InitializeAsync();
    var v2Result = await new V2LocalEvidenceBatchRunner(v2Store).RunAsync(v2Count, v2Parallelism);
    Console.WriteLine($"V2 local batch: claimed={v2Result.Claimed}; candidates={v2Result.Candidates}; review={v2Result.SentToReview}; pending-local={v2Result.Summary.PendingLocal}; pending-review={v2Result.Summary.PendingReview}");
    return 0;
}

if (args.Length >= 2 && args[0].Equals("--v2-triage-generic", StringComparison.OrdinalIgnoreCase))
{
    var v2Root = Path.GetFullPath(args[1]);
    var count = args.Length >= 3 && int.TryParse(args[2], out var parsedCount) ? Math.Clamp(parsedCount, 1, 500) : 100;
    var parallelism = args.Length >= 4 && int.TryParse(args[3], out var parsedParallelism) ? Math.Clamp(parsedParallelism, 1, 8) : 8;
    var store = new V2EvidenceStore(Path.Combine(v2Root, "evidence.v2.sqlite"));
    await store.InitializeAsync();
    var result = await new V2GenericEvidenceTriageRunner(store).RunAsync(count, parallelism);
    Console.WriteLine($"V2 generic triage: scanned={result.Scanned}; table-ocr={result.RoutedToTableOcr}; review={result.KeptForReview}; failures={result.Failures}; pending-local={result.Summary.PendingLocal}; pending-review={result.Summary.PendingReview}");
    return 0;
}

if (args.Length >= 2 && args[0].Equals("--v2-reparse-needs-parser", StringComparison.OrdinalIgnoreCase))
{
    var v2Root = Path.GetFullPath(args[1]);
    var database = new LibraryDatabase(Path.Combine(v2Root, "library.sqlite"));
    await database.InitializeAsync();
    var pages = await database.GetPagesByKindAsync(PageKind.NeedsParserRule);
    var repaired = 0;
    var reclassified = new Dictionary<PageKind, int>();
    var missing = 0;
    var processed = 0;
    foreach (var page in pages)
    {
        processed++;
        var localPath = Path.Combine(v2Root, page.SourcePath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(localPath))
        {
            missing++;
            continue;
        }
        var (parsedHtml, clauses) = ClauseParser.Parse(await File.ReadAllTextAsync(localPath));
        if (clauses.Count > 0)
        {
            var relative = page.SourcePath.StartsWith("content/", StringComparison.OrdinalIgnoreCase)
                ? page.SourcePath["content/".Length..]
                : page.SourcePath;
            var chapter = Path.GetDirectoryName(relative)?.Replace('\\', '/') ?? string.Empty;
            await database.ReplacePageAsync(page.DocumentName, page.DocumentVersion, chapter, page.SourcePath, clauses);
            await File.WriteAllTextAsync(localPath, parsedHtml, new System.Text.UTF8Encoding(false));
            repaired++;
        }
        else
        {
            var classification = PageClassifier.Classify(parsedHtml, Path.GetFileNameWithoutExtension(page.SourcePath));
            await database.UpsertPageAsync(page.DocumentName, page.DocumentVersion, classification.Title, classification.PlainText, page.SourcePath, classification.Kind, classification.Reason);
            reclassified[classification.Kind] = reclassified.GetValueOrDefault(classification.Kind) + 1;
        }
        if (processed % 100 == 0) Console.WriteLine($"V2 parser recovery: processed={processed}/{pages.Count}; clauses={repaired}");
    }
    var remaining = (await database.GetPagesByKindAsync(PageKind.NeedsParserRule)).Count;
    Console.WriteLine($"V2 parser recovery complete: clauses={repaired}; supplementary={reclassified.GetValueOrDefault(PageKind.SupplementaryContent)}; front-matter={reclassified.GetValueOrDefault(PageKind.DocumentFrontMatter)}; catalogues={reclassified.GetValueOrDefault(PageKind.ResourceCatalogue)}; placeholders={reclassified.GetValueOrDefault(PageKind.SystemPlaceholder)}; missing={missing}; remaining={remaining}");
    return 0;
}

if (args.Length >= 2 && args[0].Equals("--v2-claim-review", StringComparison.OrdinalIgnoreCase))
{
    var v2Root = Path.GetFullPath(args[1]);
    EvidenceKindV2? v2Kind = args.Length >= 3 && Enum.TryParse<EvidenceKindV2>(args[2], true, out var parsedKind) ? parsedKind : null;
    var v2Store = new V2EvidenceStore(Path.Combine(v2Root, "evidence.v2.sqlite"));
    await v2Store.InitializeAsync();
    var lease = await v2Store.ClaimNextReviewAsync("codex-thread", TimeSpan.FromMinutes(30), v2Kind);
    Console.WriteLine(lease is null ? "null" : System.Text.Json.JsonSerializer.Serialize(lease));
    return 0;
}

if (args.Length >= 4 && args[0].Equals("--v2-release-review", StringComparison.OrdinalIgnoreCase))
{
    var v2Store = new V2EvidenceStore(Path.Combine(Path.GetFullPath(args[1]), "evidence.v2.sqlite"));
    await v2Store.InitializeAsync();
    await v2Store.ReleaseReviewLeaseAsync(args[2], args[3]);
    Console.WriteLine("released-review");
    return 0;
}

if (args.Length >= 2 && args[0].Equals("--v2-recover-interrupted-generic-review", StringComparison.OrdinalIgnoreCase))
{
    var store = new V2EvidenceStore(Path.Combine(Path.GetFullPath(args[1]), "evidence.v2.sqlite"));
    await store.InitializeAsync();
    Console.WriteLine($"recovered-generic-review={await store.RecoverInterruptedGenericReviewLeasesAsync()}");
    return 0;
}

if (args.Length >= 5 && args[0].Equals("--v2-defer-generic", StringComparison.OrdinalIgnoreCase))
{
    var store = new V2EvidenceStore(Path.Combine(Path.GetFullPath(args[1]), "evidence.v2.sqlite"));
    await store.InitializeAsync();
    var reason = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(args[4]));
    var disposition = await store.DeferGenericReviewAsync(args[2], args[3], "GPT development classifier", reason);
    Console.WriteLine($"deferred-generic={disposition}");
    return 0;
}

if (args.Length >= 2 && args[0].Equals("--v2-requeue-review-tables", StringComparison.OrdinalIgnoreCase))
{
    var v2Store = new V2EvidenceStore(Path.Combine(Path.GetFullPath(args[1]), "evidence.v2.sqlite"));
    await v2Store.InitializeAsync();
    Console.WriteLine($"requeued-review-tables={await v2Store.RequeuePendingReviewTablesAsync()}");
    return 0;
}

if (args.Length >= 2 && args[0].Equals("--v2-requeue-incomplete-table-drafts", StringComparison.OrdinalIgnoreCase))
{
    var v2Store = new V2EvidenceStore(Path.Combine(Path.GetFullPath(args[1]), "evidence.v2.sqlite"));
    await v2Store.InitializeAsync();
    Console.WriteLine($"requeued-incomplete-table-drafts={await v2Store.RequeueIncompleteTableDraftsAsync()}");
    return 0;
}

if (args.Length >= 2 && args[0].Equals("--v2-route-tables-to-gpt-review", StringComparison.OrdinalIgnoreCase))
{
    var v2Store = new V2EvidenceStore(Path.Combine(Path.GetFullPath(args[1]), "evidence.v2.sqlite"));
    await v2Store.InitializeAsync();
    Console.WriteLine($"routed-tables-to-gpt-review={await v2Store.RouteUnverifiedTablesToReviewAsync("Local OCR disabled; requires GPT visual review.")}");
    return 0;
}

if (args.Length >= 2 && args[0].Equals("--v2-route-formulas-to-gpt-review", StringComparison.OrdinalIgnoreCase))
{
    var v2Store = new V2EvidenceStore(Path.Combine(Path.GetFullPath(args[1]), "evidence.v2.sqlite"));
    await v2Store.InitializeAsync();
    Console.WriteLine($"routed-formulas-to-gpt-review={await v2Store.RouteUnverifiedFormulasToReviewAsync("Formula-first GPT transcription requested.")}");
    return 0;
}

if (args.Length >= 2 && args[0].Equals("--v2-recover-interrupted-local-ocr", StringComparison.OrdinalIgnoreCase))
{
    var v2Store = new V2EvidenceStore(Path.Combine(Path.GetFullPath(args[1]), "evidence.v2.sqlite"));
    await v2Store.InitializeAsync();
    Console.WriteLine($"recovered-local-ocr={await v2Store.RecoverInterruptedLocalOcrLeasesAsync()}");
    return 0;
}

if (args.Length >= 5 && args[0].Equals("--v2-verify-review-table", StringComparison.OrdinalIgnoreCase))
{
    var v2Store = new V2EvidenceStore(Path.Combine(Path.GetFullPath(args[1]), "evidence.v2.sqlite"));
    await v2Store.InitializeAsync();
    var markdown = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(args[4]));
    await v2Store.VerifyReviewAsync(args[2], args[3], "Codex", markdown, null);
    var v2Database = new LibraryDatabase(Path.Combine(Path.GetFullPath(args[1]), "library.sqlite"));
    await v2Database.InitializeAsync();
    await v2Database.PublishVerifiedEvidenceAsync(await v2Store.GetVerifiedEvidenceAsync());
    Console.WriteLine("verified-table");
    return 0;
}

if (args.Length >= 5 && args[0].Equals("--v2-verify-review-formula", StringComparison.OrdinalIgnoreCase))
{
    var v2Store = new V2EvidenceStore(Path.Combine(Path.GetFullPath(args[1]), "evidence.v2.sqlite"));
    await v2Store.InitializeAsync();
    var latex = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(args[4]));
    await v2Store.VerifyReviewAsync(args[2], args[3], "Codex", null, latex);
    var v2Database = new LibraryDatabase(Path.Combine(Path.GetFullPath(args[1]), "library.sqlite"));
    await v2Database.InitializeAsync();
    await v2Database.PublishVerifiedEvidenceAsync(await v2Store.GetVerifiedEvidenceAsync());
    Console.WriteLine("verified-formula");
    return 0;
}

if (args.Length >= 5 && args[0].Equals("--v2-verify-review-formula-ledger", StringComparison.OrdinalIgnoreCase))
{
    var v2Store = new V2EvidenceStore(Path.Combine(Path.GetFullPath(args[1]), "evidence.v2.sqlite"));
    await v2Store.InitializeAsync();
    var latex = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(args[4]));
    await v2Store.VerifyReviewAsync(args[2], args[3], "GPT Sol formula worker", null, latex);
    Console.WriteLine("verified-formula-ledger");
    return 0;
}

if (args.Length >= 5 && args[0].Equals("--v2-classify-review-diagram", StringComparison.OrdinalIgnoreCase))
{
    var v2Store = new V2EvidenceStore(Path.Combine(Path.GetFullPath(args[1]), "evidence.v2.sqlite"));
    await v2Store.InitializeAsync();
    var note = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(args[4]));
    await v2Store.ClassifyReviewAsDiagramAsync(args[2], args[3], "Codex", note);
    Console.WriteLine("classified-diagram");
    return 0;
}

if (args.Length >= 5 && args[0].Equals("--v2-retain-review", StringComparison.OrdinalIgnoreCase))
{
    var v2Store = new V2EvidenceStore(Path.Combine(Path.GetFullPath(args[1]), "evidence.v2.sqlite"));
    await v2Store.InitializeAsync();
    var reason = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(args[4]));
    await v2Store.RetainReviewAsSourceOnlyAsync(args[2], args[3], "Codex", reason);
    Console.WriteLine("retained-review-source-only");
    return 0;
}

if (args.Length >= 7 && args[0].Equals("--v2-classify-generic", StringComparison.OrdinalIgnoreCase))
{
    var v2Store = new V2EvidenceStore(Path.Combine(Path.GetFullPath(args[1]), "evidence.v2.sqlite"));
    await v2Store.InitializeAsync();
    var reason = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(args[5]));
    var content = args[6] == "-"
        ? null
        : System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(args[6]));
    await v2Store.ClassifyGenericReviewAsync(args[2], args[3], "GPT development classifier", args[4], reason, content);
    Console.WriteLine($"classified-generic={args[4]}");
    return 0;
}

if (args.Length >= 6 && args[0].Equals("--v2-resolve-human-review", StringComparison.OrdinalIgnoreCase))
{
    var v2Root = Path.GetFullPath(args[1]);
    var v2Store = new V2EvidenceStore(Path.Combine(v2Root, "evidence.v2.sqlite"));
    await v2Store.InitializeAsync();
    var reason = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(args[4]));
    var content = args[5] == "-"
        ? null
        : System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(args[5]));
    await v2Store.ResolveHumanReviewAsync(args[2], "Codex human review", args[3], reason, content);
    if (args[3].Equals("table", StringComparison.OrdinalIgnoreCase) || args[3].Equals("formula", StringComparison.OrdinalIgnoreCase))
    {
        var v2Database = new LibraryDatabase(Path.Combine(v2Root, "library.sqlite"));
        await v2Database.InitializeAsync();
        var verified = await v2Store.GetVerifiedEvidenceAsync(args[2]);
        if (verified is null) throw new InvalidOperationException("Human review did not produce verified evidence.");
        await v2Database.PublishVerifiedEvidenceAsync([verified], replaceAllFormulaEvidence: false);
    }
    Console.WriteLine($"resolved-human-review={args[2]}; disposition={args[3]}");
    return 0;
}

if (args.Length >= 4 && args[0].Equals("--v2-reclassify-review-formula", StringComparison.OrdinalIgnoreCase))
{
    var v2Store = new V2EvidenceStore(Path.Combine(Path.GetFullPath(args[1]), "evidence.v2.sqlite"));
    await v2Store.InitializeAsync();
    await v2Store.ReclassifyReviewAsFormulaAsync(args[2], args[3], "Codex", "Original image is a formula, not a table.");
    Console.WriteLine("reclassified-formula");
    return 0;
}

if (args.Length >= 2 && args[0].Equals("--v2-publish-verified", StringComparison.OrdinalIgnoreCase))
{
    var v2Root = Path.GetFullPath(args[1]);
    var v2Store = new V2EvidenceStore(Path.Combine(v2Root, "evidence.v2.sqlite"));
    await v2Store.InitializeAsync();
    var v2Database = new LibraryDatabase(Path.Combine(v2Root, "library.sqlite"));
    await v2Database.InitializeAsync();
    var verified = await v2Store.GetVerifiedEvidenceAsync();
    await v2Database.PublishVerifiedEvidenceAsync(verified);
    Console.WriteLine($"published-verified={verified.Count}");
    return 0;
}

if (args.Length >= 3 && args[0].Equals("--v2-publish-verified-one", StringComparison.OrdinalIgnoreCase))
{
    var v2Root = Path.GetFullPath(args[1]);
    var v2Store = new V2EvidenceStore(Path.Combine(v2Root, "evidence.v2.sqlite"));
    await v2Store.InitializeAsync();
    var verified = await v2Store.GetVerifiedEvidenceAsync(args[2]);
    if (verified is null) throw new InvalidOperationException("The requested evidence artifact is not verified.");
    var v2Database = new LibraryDatabase(Path.Combine(v2Root, "library.sqlite"));
    await v2Database.InitializeAsync();
    await v2Database.PublishVerifiedEvidenceAsync([verified], replaceAllFormulaEvidence: false);
    Console.WriteLine($"published-verified-one={verified.ContentHash}; references={verified.References.Count}");
    return 0;
}

if (args.Length >= 2 && args[0].Equals("--v2-repair-gpt-utf8", StringComparison.OrdinalIgnoreCase))
{
    var store = new V2EvidenceStore(Path.Combine(Path.GetFullPath(args[1]), "evidence.v2.sqlite"));
    await store.InitializeAsync();
    Console.WriteLine($"repaired-gpt-utf8={await store.RepairUtf8MojibakeTablesAsync()}");
    return 0;
}

if (args.Length >= 2 && args[0].Equals("--v2-quarantine-gpt-formulas", StringComparison.OrdinalIgnoreCase))
{
    var store = new V2EvidenceStore(Path.Combine(Path.GetFullPath(args[1]), "evidence.v2.sqlite"));
    await store.InitializeAsync();
    Console.WriteLine($"quarantined-gpt-formulas={await store.QuarantineGptClassifiedFormulasAsync()}");
    return 0;
}

if (args.Length >= 2 && args[0].Equals("--v2-publish-gpt-formula-drafts", StringComparison.OrdinalIgnoreCase))
{
    var store = new V2EvidenceStore(Path.Combine(Path.GetFullPath(args[1]), "evidence.v2.sqlite"));
    await store.InitializeAsync();
    Console.WriteLine($"published-gpt-formula-drafts={await store.PublishGptFormulaDraftsAsync()}");
    return 0;
}

if (args.Length >= 2 && args[0].Equals("--prepare-evidence-jobs", StringComparison.OrdinalIgnoreCase))
{
    var libraryRoot = Path.GetFullPath(args[1]);
    var database = new LibraryDatabase(Path.Combine(libraryRoot, "library.sqlite"));
    await database.InitializeAsync();
    // SourcePath is stored relative to the library root (for example content/foo/page.html).
    var summary = await database.PrepareEvidenceJobsAsync(libraryRoot);
    Console.WriteLine($"证据队列已建立：图片 {summary.Figures}，唯一图片 {summary.UniqueArtifacts}，待本地处理 {summary.Pending}，待 Codex 复核 {summary.NeedsCodexReview}，缺失源文件 {summary.MissingSource}。");
    return 0;
}

if (args.Length >= 2 && args[0].Equals("--evidence-status", StringComparison.OrdinalIgnoreCase))
{
    var database = new LibraryDatabase(Path.Combine(Path.GetFullPath(args[1]), "library.sqlite"));
    await database.InitializeAsync();
    var summary = await database.GetEvidenceQueueSummaryAsync();
    Console.WriteLine($"证据队列：图片 {summary.Figures}；唯一图片 {summary.UniqueArtifacts}；待本地处理 {summary.Pending}；运行中 {summary.Running}；已完成 {summary.Completed}；待 Codex 复核 {summary.NeedsCodexReview}；缺失源文件 {summary.MissingSource}。" );
    return 0;
}

if (args.Length >= 2 && args[0].Equals("--run-local-evidence-batch", StringComparison.OrdinalIgnoreCase))
{
    var libraryRoot = Path.GetFullPath(args[1]);
    var count = args.Length >= 3 && int.TryParse(args[2], out var parsed) ? Math.Clamp(parsed, 1, 20) : 20;
    var parallelism = args.Length >= 4 && int.TryParse(args[3], out var requestedParallelism) ? Math.Clamp(requestedParallelism, 1, 8) : 4;
    var database = new LibraryDatabase(Path.Combine(libraryRoot, "library.sqlite"));
    await database.InitializeAsync();
    var token = Guid.NewGuid().ToString("N");
    var jobs = await database.ClaimEvidenceJobsAsync(count, token, TimeSpan.FromMinutes(5));
    var worker = new LocalEvidenceJobWorker();
    var completed = 0;
    var reviewed = 0;
    await Parallel.ForEachAsync(jobs, new ParallelOptions { MaxDegreeOfParallelism = parallelism }, async (job, cancellationToken) =>
    {
        try
        {
            var result = await worker.CompileAsync(job, cancellationToken);
            if (result.Success)
            {
                await database.CompleteEvidenceJobAsync(job.ContentHash, token, result.Markdown, result.Latex, result.Confidence, cancellationToken);
                Interlocked.Increment(ref completed);
            }
            else
            {
                await database.SendEvidenceJobToCodexReviewAsync(job.ContentHash, token, result.Error ?? "本地识别失败。", cancellationToken);
                Interlocked.Increment(ref reviewed);
            }
        }
        catch (Exception exception)
        {
            await database.SendEvidenceJobToCodexReviewAsync(job.ContentHash, token, exception.Message, cancellationToken);
            Interlocked.Increment(ref reviewed);
        }
    });
    var summary = await database.GetEvidenceQueueSummaryAsync();
    Console.WriteLine($"本次本地识别认领 {jobs.Count} 项，并发 {parallelism}，可靠回写 {completed} 项，转 Codex 复核 {reviewed} 项；剩余待本地处理 {summary.Pending}，待 Codex 复核 {summary.NeedsCodexReview}。");
    return 0;
}

if (args.Length >= 2 && args[0].Equals("--requeue-infrastructure-failures", StringComparison.OrdinalIgnoreCase))
{
    var database = new LibraryDatabase(Path.Combine(Path.GetFullPath(args[1]), "library.sqlite"));
    await database.InitializeAsync();
    Console.WriteLine($"已将 {await database.RequeueInfrastructureFailuresAsync()} 项运行环境失败任务退回本地队列。");
    return 0;
}

if (args.Length >= 3 && args[0].Equals("--retry-evidence-job", StringComparison.OrdinalIgnoreCase))
{
    var database = new LibraryDatabase(Path.Combine(Path.GetFullPath(args[1]), "library.sqlite"));
    await database.InitializeAsync();
    await database.RequeueEvidenceJobAsync(args[2]);
    Console.WriteLine("已退回本地队列重试。");
    return 0;
}

if (args.Length >= 4 && args[0].Equals("--classify-evidence-diagram", StringComparison.OrdinalIgnoreCase))
{
    var database = new LibraryDatabase(Path.Combine(Path.GetFullPath(args[1]), "library.sqlite"));
    await database.InitializeAsync();
    await database.ClassifyEvidenceJobAsDiagramAsync(args[2], args[3]);
    Console.WriteLine("已标注为非数据示意图，不计为表格/公式证据。" );
    return 0;
}

if (args.Length >= 5 && args[0].Equals("--set-figure-formula", StringComparison.OrdinalIgnoreCase))
{
    var database = new LibraryDatabase(Path.Combine(args[1], "library.sqlite"));
    await database.InitializeAsync();
    await database.SetVerifiedFormulaAsync("结构专业规范图集大全", "2024-03", args[2], args[3], args[4]);
    Console.WriteLine("已写回公式及精确位置。");
    return 0;
}

if (args.Length >= 2 && args[0].Equals("--requeue-source-only", StringComparison.OrdinalIgnoreCase))
{
    var database = new LibraryDatabase(Path.Combine(args[1], "library.sqlite"));
    await database.InitializeAsync();
    var count = await database.RequeueSourceOnlyFiguresAsync();
    Console.WriteLine($"已将 {count} 个仅定位原图的条目退回待识别队列。");
    return 0;
}

if (args.Length >= 6 && args[0].Equals("--set-verified-table", StringComparison.OrdinalIgnoreCase))
{
    var database = new LibraryDatabase(Path.Combine(args[1], "library.sqlite"));
    await database.InitializeAsync();
    var title = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(args[4]));
    var markdown = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(args[5]));
    await database.UpsertVerifiedTableAsync("结构专业规范图集大全", "2024-03", new TableRecord(title, args[2], args[3], markdown, markdown.Replace("|", " ").Replace("\n", " ")));
    await database.SetFigureRecognitionStatusAsync("结构专业规范图集大全", "2024-03", args[2], args[3], "CodexVerifiedTable");
    Console.WriteLine("已写回表格及精确位置。");
    return 0;
}

if (args.Length >= 6 && args[0].Equals("--clone-verified-table", StringComparison.OrdinalIgnoreCase))
{
    var database = new LibraryDatabase(Path.Combine(args[1], "library.sqlite"));
    await database.InitializeAsync();
    try
    {
        await database.CloneVerifiedTableAsync("结构专业规范图集大全", "2024-03", args[2], args[3], args[4], args[5]);
        Console.WriteLine("已按新 SourcePath 与 Anchor 克隆已核验表格。");
        return 0;
    }
    catch (InvalidOperationException exception)
    {
        Console.Error.WriteLine($"无法克隆：{exception.Message}");
        return 2;
    }
}

if (args.Length >= 5 && args[0].Equals("--mark-figure", StringComparison.OrdinalIgnoreCase))
{
    var database = new LibraryDatabase(Path.Combine(args[1], "library.sqlite"));
    await database.InitializeAsync();
    await database.SetFigureRecognitionStatusAsync("结构专业规范图集大全", "2024-03", args[2], args[3], args[4]);
    Console.WriteLine($"已更新图片状态：{args[4]}");
    return 0;
}

if (args.Length >= 2 && args[0].Equals("--seed-verified-rpd-4-4-3", StringComparison.OrdinalIgnoreCase))
{
    var libraryRoot = Path.GetFullPath(args[1]);
    var database = new LibraryDatabase(Path.Combine(libraryRoot, "library.sqlite"));
    await database.InitializeAsync();
    const string sourcePath = "content/人民防空地下室设计规范[附条文说明]/68829_1337786_1337801_1337805.html";
    const string documentName = "结构专业规范图集大全";
    const string documentVersion = "2024-03";
    const string formula = "\\displaystyle P_h=\\left[1-\\frac{h}{v_1t_2}(1-\\delta)\\right]\\Delta P_{ms}\\quad(4.4.3-1)\\\\ t_{0h}=\\frac{(\\gamma_c-1)h}{v_0}\\quad(4.4.3-2)\\\\ \\gamma_c=\\frac{v_0}{v_1}\\quad(4.4.3-3)";
    await database.SetVerifiedFormulaAsync(documentName, documentVersion, sourcePath, "figure-4", formula);

    const string table5 = """
        表：土的类别、起始压力波速、波速比及应变恢复比
        | 土的类别 | 起始压力波速 v₀ (m/s) | 波速比 γc | 应变恢复比 δ |
        | --- | ---: | ---: | ---: |
        | 砾石土：卵石、碎石 | 300～400 | 1.2～1.5 | 0.9 |
        | 砾石土：圆砾、角砾 | 250～350 | 1.2～1.5 | 0.9 |
        | 砂土：砾砂 | 350～450 | 1.2～1.5 | 0.9 |
        | 砂土：粗砂 | 350～450 | 1.2～1.5 | 0.8 |
        | 砂土：中砂 | 300～400 | 1.5 | 0.5 |
        | 砂土：细砂 | 250～350 | 2.0 | 0.4 |
        | 砂土：粉砂 | 200～300 | 2.0 | 0.3 |
        | 粉土 | 200～300 | 2.0～2.5 | 0.2 |
        | 粘性土（粉质粘土、粘土）：坚硬、硬塑 | 400～500 | 2.0～2.5 | 0.1 |
        | 粘性土（粉质粘土、粘土）：可塑 | 300～400 | 2.0～2.5 | 0.1 |
        | 粘性土（粉质粘土、粘土）：软塑、流塑 | 150～250 | 2.0～2.5 | 0.1 |
        | 老粘性土 | 300～400 | 1.5～2.0 | 0.3 |
        | 红粘土 | 150～250 | 2.0～2.5 | 0.2 |
        | 湿陷性黄土 | 200～300 | 2.0～3.0 | 0.1 |
        | 淤泥质土 | 120～150 | 2.0 | 0.1 |
        """;
    const string table6 = """
        表：含气量与起始压力波速
        | 含气量 α₁ (%) | 4 | 1 | 0.1 | 0.05 | 0.01 | 0.005 | <0.001 |
        | --- | ---: | ---: | ---: | ---: | ---: | ---: |
        | 起始压力波速 v₀ (m/s) | 150 | 200 | 370 | 640 | 910 | 1200 | 1500 |
        """;
    const string table7 = """
        表：抗核武器抗力级别对应的 ΔPms
        | 抗核武器抗力级别 | ΔPms (kN/m²) |
        | --- | --- |
        | 6B | 1.10 ΔPm |
        | 6 | 1.10 ΔPm |
        | 5 | 1.20 ΔPm |
        | 4B | 1.25 ΔPm |
        """;
    await database.UpsertVerifiedTableAsync(documentName, documentVersion, new TableRecord("土的类别、起始压力波速、波速比及应变恢复比", sourcePath, "figure-5", table5, table5.Replace("|", " ").Replace("\n", " ")));
    await database.UpsertVerifiedTableAsync(documentName, documentVersion, new TableRecord("含气量与起始压力波速", sourcePath, "figure-6", table6, table6.Replace("|", " ").Replace("\n", " ")));
    await database.UpsertVerifiedTableAsync(documentName, documentVersion, new TableRecord("抗核武器抗力级别对应的 ΔPms", sourcePath, "figure-7", table7, table7.Replace("|", " ").Replace("\n", " ")));
    await database.SetFigureRecognitionStatusAsync(documentName, documentVersion, sourcePath, "figure-5", "CodexVerifiedTable");
    await database.SetFigureRecognitionStatusAsync(documentName, documentVersion, sourcePath, "figure-6", "CodexVerifiedTable");
    await database.SetFigureRecognitionStatusAsync(documentName, documentVersion, sourcePath, "figure-7", "CodexVerifiedTable");
    Console.WriteLine("已回写人防 4.4.3 公式及 3 张表，均含 SourcePath 与 Anchor。");
    return 0;
}

if (args.Length >= 2 && args[0].Equals("--seed-verified-rpd-4-11-1", StringComparison.OrdinalIgnoreCase))
{
    var libraryRoot = Path.GetFullPath(args[1]);
    var database = new LibraryDatabase(Path.Combine(libraryRoot, "library.sqlite"));
    await database.InitializeAsync();
    const string sourcePath = "content/人民防空地下室设计规范[附条文说明]/68829_1337786_1337801_1337812.html";
    const string markdown = """
        表4.11.1 材料强度等级
        | 构件类别 | 混凝土：现浇 | 混凝土：预制 | 砌体：砖 | 砌体：料石 | 砌体：混凝土砌块 | 砌体：砂浆 |
        | --- | --- | --- | --- | --- | --- | --- |
        | 基础 | C25 |  |  |  |  |  |
        | 梁、楼板 | C25 | C25 |  |  |  |  |
        | 柱 | C30 | C30 |  |  |  |  |
        | 内墙 | C25 |  | MU10 | MU30 | MU15 | M5 |
        | 外墙 | C25 |  | MU15 | MU30 | MU15 | M7.5 |
        """;
    await database.UpsertVerifiedTableAsync("结构专业规范图集大全", "2024-03", new TableRecord("表4.11.1 材料强度等级", sourcePath, "figure-1", markdown, markdown.Replace("|", " ").Replace("\n", " ")));
    await database.SetFigureRecognitionStatusAsync("结构专业规范图集大全", "2024-03", sourcePath, "figure-1", "CodexVerifiedTable");
    foreach (var anchor in new[] { "figure-10", "figure-11", "figure-12", "figure-13" })
        await database.SetFigureRecognitionStatusAsync("结构专业规范图集大全", "2024-03", sourcePath, anchor, "CodexVerifiedDiagram");
    Console.WriteLine("已回写表4.11.1并标记4张构造示意图，均含 SourcePath 与 Anchor。");
    return 0;
}

if (args.Length >= 2 && args[0].Equals("--seed-verified-rpd-4-11-b", StringComparison.OrdinalIgnoreCase))
{
    var libraryRoot = Path.GetFullPath(args[1]);
    var database = new LibraryDatabase(Path.Combine(libraryRoot, "library.sqlite"));
    await database.InitializeAsync();
    const string sourcePath = "content/人民防空地下室设计规范[附条文说明]/68829_1337786_1337801_1337812.html";
    const string name = "结构专业规范图集大全", version = "2024-03";
    const string table2 = """
        表：工程埋置深度与设计抗渗等级
        | 工程埋置深度（m） | 设计抗渗等级 |
        | --- | --- |
        | <10 | P6 |
        | 10～20 | P8 |
        | 20～30 | P10 |
        | 30～40 | P12 |
        """;
    const string table3 = """
        表：各类构件最小厚度（mm）
        | 构件类别 | 钢筋混凝土 | 砖砌体 | 料石砌体 | 混凝土砌块 |
        | --- | ---: | ---: | ---: | ---: |
        | 顶板、中间楼板 | 200 | — | — | — |
        | 承重外墙 | 250 | 490（370） | 300 | 250 |
        | 承重内墙 | 200 | 370（240） | 300 | 250 |
        | 临空墙 | 250 | — | — | — |
        | 防护密闭门框墙 | 300 | — | — | — |
        | 密闭门框墙 | 250 | — | — | — |
        """;
    const string table4 = """
        表：外墙与板、梁、柱的最小厚度（mm）
        | 外墙外侧直接防水 | 外墙外侧设防水层 | 外墙内侧、内墙 | 板 | 梁 | 柱 |
        | ---: | ---: | ---: | ---: | ---: | ---: |
        | 40 | 30 | 20 | 20 | 30 | 30 |
        """;
    await database.UpsertVerifiedTableAsync(name, version, new TableRecord("工程埋置深度与设计抗渗等级", sourcePath, "figure-2", table2, table2.Replace("|", " ").Replace("\n", " ")));
    await database.UpsertVerifiedTableAsync(name, version, new TableRecord("各类构件最小厚度", sourcePath, "figure-3", table3, table3.Replace("|", " ").Replace("\n", " ")));
    await database.UpsertVerifiedTableAsync(name, version, new TableRecord("外墙与板、梁、柱的最小厚度", sourcePath, "figure-4", table4, table4.Replace("|", " ").Replace("\n", " ")));
    await database.SetVerifiedFormulaAsync(name, version, sourcePath, "figure-5", "l_{aF}=1.05l_a\\quad(4.11.6-1)");
    await database.SetVerifiedFormulaAsync(name, version, sourcePath, "figure-6", "l_{IF}=\\zeta l_{aF}\\quad(4.11.6-2)");
    foreach (var anchor in new[] { "figure-2", "figure-3", "figure-4" })
        await database.SetFigureRecognitionStatusAsync(name, version, sourcePath, anchor, "CodexVerifiedTable");
    Console.WriteLine("已回写 3 张表及 2 个公式，均含 SourcePath 与 Anchor。");
    return 0;
}

if (args.Length >= 2 && args[0].Equals("--seed-verified-batch-10", StringComparison.OrdinalIgnoreCase))
{
    var libraryRoot = Path.GetFullPath(args[1]);
    var database = new LibraryDatabase(Path.Combine(libraryRoot, "library.sqlite"));
    await database.InitializeAsync();
    const string name = "结构专业规范图集大全", version = "2024-03";
    const string rpd411 = "content/人民防空地下室设计规范[附条文说明]/68829_1337786_1337801_1337812.html";
    const string wash = "content/人民防空地下室设计规范[附条文说明]/68829_1337786_1337822_1337826.html";
    const string diesel = "content/人民防空地下室设计规范[附条文说明]/68829_1337786_1337822_1337827.html";
    const string ground = "content/人民防空地下室设计规范[附条文说明]/68829_1337786_1337829_1337835.html";
    const string roof = "content/人民防空地下室设计规范[附条文说明]/68829_1337847_1337859_1337867.html";
    const string raft = "content/全国民用建筑工程设计技术措施-结构（地基与基础）/883_61904_61922_61928.html";
    async Task Put(string title, string path, string anchor, string md)
    {
        await database.UpsertVerifiedTableAsync(name, version, new TableRecord(title, path, anchor, md, md.Replace("|", " ").Replace("\n", " ")));
        await database.SetFigureRecognitionStatusAsync(name, version, path, anchor, "CodexVerifiedTable");
    }
    await Put("纵向钢筋搭接接头面积百分率与ζ", rpd411, "figure-7", "| 纵向钢筋搭接接头面积百分率（%） | ≤25 | 50 | 100 |\n|---|---:|---:|---:|\n| ζ | 1.2 | 1.4 | 1.6 |");
    await Put("钢筋最小配筋率", rpd411, "figure-8", "| 分类 | C25～C35 | C40～C55 | C60～C80 |\n|---|---:|---:|---:|\n| 受压构件的全部纵向钢筋 | 0.60（0.40） | 0.60（0.40） | 0.70（0.40） |\n| 偏心受压及偏心受拉构件一侧的受压钢筋 | 0.20 | 0.20 | 0.20 |\n| 受弯构件、偏心受压及偏心受拉构件一侧的受拉钢筋 | 0.25 | 0.30 | 0.35 |");
    await Put("混凝土强度等级与钢筋锚固系数", rpd411, "figure-9", "| 混凝土强度等级 | C25 | ≥C30 |\n|---|---:|---:|\n| HRB335级钢筋 | 2.2 | 2.5 |\n| HRB400级钢筋 | 2.0 | 2.4 |\n| RRB400级钢筋 | 2.0 | 2.4 |");
    await Put("表6.4.1 人员洗消方式、洗消人员百分数", wash, "figure-1", "| 工程类别 | 人员洗消方式 | 洗消人员百分数（%） |\n|---|---|---:|\n| 医疗救护工程 | 淋浴洗消 | 5～10 |\n| 专业队队员掩蔽部 | 淋浴洗消 | 20 |\n| 一等人员掩蔽所、食品站、生产车间、区域供水站 | 淋浴洗消 | 2～3 |\n| 二等人员掩蔽所 | 简易洗消 | — |");
    await Put("表6.5.2 柴油发电机房贮水时间", diesel, "figure-1", "| 水源条件 | 贮水时间 |\n|---|---|\n| 无可靠内、外水源 | 2～3 d |\n| 有防护的外水源 | 12～24 h |\n| 有可靠内水源 | 4～8 h |");
    await Put("表7.6.2 接地电阻允许值", ground, "figure-1", "| 接地装置 | 接地电阻（Ω） |\n|---|---:|\n| 并联运行发电机或变压器：总容量＞100kVA | ≤4 |\n| 并联运行发电机或变压器：总容量≤100kVA | ≤10 |\n| 高压电力设备接地（Δ/Y变配电系统） | ≤10 |\n| 重复接地、防雷设备接地 | ≤10 |\n| 防静电接地 | ≤100 |\n| 火灾自动报警系统、综合布线系统：单独接地 | ≤4 |\n| 火灾自动报警系统、综合布线系统：共用接地 | ≤1 |");
    await Put("接地干线和支线最小截面", ground, "figure-2", "| 材料 | 干线截面 | 支线截面 |\n|---|---:|---:|\n| 铜 | 16 | 6 |\n| 钢 | 50 | 16 |");
    await Put("接地体规格", ground, "figure-3", "| 种类、规格及单位 | 交流电流回路 | 直流电流回路 |\n|---|---:|---:|\n| 圆钢直径（mm） | 10 | 12 |\n| 扁钢截面（mm²） | 100 | 100 |\n| 扁钢厚度（mm） | 4 | 6 |\n| 角钢厚度（mm） | 4 | 6 |\n| 钢管管壁厚度（mm） | 3.5 | 4.5 |");
    await Put("表4-3 顶板计算厚度", roof, "figure-1", "| 防核武器抗力级别 | 跨度l₀ 3.0～4.5m | 4.5～6.0m | 6.0～7.5m | 7.5～9.0m |\n|---|---:|---:|---:|---:|\n| 6B | 200 | 200 | 250 | 250 |\n| 6 | 200 | 250 | 250 | 300 |\n| 5 | 300 | 400 | 400 | 500 |\n| 4B | 400 | 500 | 500 | 600 |\n| 4 | 400 | 500 | 600 | 700 |");
    await Put("表5.6.1 梁板式和平板式筏形基础综合比较表", raft, "figure-1", "| 基础类型 | 材料消耗 | 造价 | 用工量 | 工期 | 基础本身高度（厚度） |\n|---|---|---|---|---|---|\n| 梁板式 | 低 | 较低 | 高 | 较长 | 稍大 |\n| 平板式 | 高 | 较高 | 低 | 较短 | 稍小 |");
    Console.WriteLine("已回写 10 张视觉核验表，均含 SourcePath 与 Anchor。");
    return 0;
}

if (args.Length >= 2 && args[0].Equals("--seed-verified-foundation-10", StringComparison.OrdinalIgnoreCase))
{
    var libraryRoot = Path.GetFullPath(args[1]);
    var database = new LibraryDatabase(Path.Combine(libraryRoot, "library.sqlite"));
    await database.InitializeAsync();
    const string name = "结构专业规范图集大全", version = "2024-03";
    const string raft = "content/全国民用建筑工程设计技术措施-结构（地基与基础）/883_61904_61922_61928.html";
    const string piles = "content/全国民用建筑工程设计技术措施-结构（地基与基础）/883_61904_61931_61933.html";
    foreach (var anchor in new[] { "figure-2", "figure-3", "figure-4", "figure-5", "figure-6", "figure-7" })
        await database.SetFigureRecognitionStatusAsync(name, version, raft, anchor, "CodexVerifiedDiagram");
    async Task Put(string title, string anchor, string markdown)
    {
        await database.UpsertVerifiedTableAsync(name, version, new TableRecord(title, piles, anchor, markdown, markdown.Replace("|", " ").Replace("\n", " ")));
        await database.SetFigureRecognitionStatusAsync(name, version, piles, anchor, "CodexVerifiedTable");
    }
    await Put("表6.2.1 常用桩型特点（1）", "figure-1", """
        | 桩型 | 主要特点 | 施工中常见问题 |
        |---|---|---|
        | 泥浆护壁正、反循环灌注桩 | 可穿透硬夹层进入各类坚硬持力层；桩径、桩长可变范围大；潜水钻正循环在软土层中钻进效率很高 | 现场泥浆池占地大，外运渣土量大，施工对环境影响较大；浆液稠度、比重控制失当易产生坍孔、夹泥、沉渣和泥皮厚等质量问题 |
        | 旋挖成孔灌注桩 | 可穿透各种地层进入坚硬持力层，成孔效率高；泥浆量少且可重复循环使用，施工影响小 | 成桩直径一般为800～1200mm，深度限60m；软土中成孔易塌孔 |
        | 长螺旋压灌桩 | 适于粘性土、粉土、砂土，粒径不超过100mm的土层中成孔；不需泥浆护壁；适于φ500～φ800、l≤25m灌注桩 | 成桩直径不超过800mm、深度限28m；桩端不宜进入坚硬碎石层和基岩 |
        | 冲击成孔灌注桩 | 适于含漂石、碎石土层、岩溶地层中成孔，进尺速度慢、工效低 | 外运泥浆渣土量大，钻进过程有噪声，遇粘土层钻进效率低 |
        | 人工挖孔灌注桩 | 适于地面狭小的低水位非软土场地；桩底土层可直接验查、质量可控 | 易发生人身安全事故；有流动性软土夹层或流土流砂时不宜采用 |
        """);
    await Put("表6.2.1 常用桩型特点（续）", "figure-2", """
        | 桩型 | 主要特点 | 施工中常见问题 |
        |---|---|---|
        | 后注浆灌注桩 | 于钢筋笼上设置桩端和桩侧注浆阀；灌注混凝土2d后实施后注浆，以提高承载力、减小沉降；桩基沉降约2%～3%后注浆 | 后注浆管阀不合格或浆液水灰比不当、注浆量不足，均会导致注浆效果显著降低 |
        | 沉管内夯灌注桩 | 工艺简单、不排浆排渣，成桩速度快、造价低；采用全过程内夯质量稳定 | 由于沉管挤土、拔管桩周土回缩，易导致桩身缩径、断裂、上涌等现象 |
        | 混凝土预制桩 | 工艺较简单；桩身结构承载力可调幅度大；沉桩挤土效应是设计施工主要考虑因素 | 挤土效应会发生桩体上涌脱离持力层、增大沉降；桩接头被拉断、桩体倾斜 |
        | 预应力混凝土管桩 | 混凝土强度可达C60（PC）、C80（PHC），抗裂性能和经济指标较好；适用于8及以上地震设防区 | 与预制桩质量问题相似；砂土中挤土效应小、施工噪声小 |
        | 钢管桩 | 用于土质差、桩很长时有技术优势；可采用混凝土灌芯（SCP桩） | 挤土效应虽不致断桩、缩径，但起移位、上涌仍难免 |
        """);
    await Put("表6.2.4 桩的最小中心距（1）", "figure-3", "| 土类与成桩工艺 | 排数不少于3排且桩数不少于9根的摩擦型桩桩基 | 其他情况 |\n|---|---:|---:|\n| 非挤土灌注桩 | 3.0d | 3.0d |\n| 部分挤土桩：非饱和土、饱和非粘性土 | 3.5d | 3.0d |\n| 部分挤土桩：饱和粘性土 | 4.0d | 3.5d |\n| 挤土桩：非饱和土、饱和非粘性土 | 4.0d | 3.5d |\n| 挤土桩：饱和粘性土 | 4.5d | 4.0d |\n| 锤、振孔扩底桩 | 2D或D+2.0m（当D＞2m） | 1.5D或D+1.5m（当D＞2m） |");
    await Put("表6.2.4 桩的最小中心距（续）", "figure-4", "| 土类与成桩工艺 | 排数不少于3排且桩数不少于9根的摩擦型桩桩基 | 其他情况 |\n|---|---:|---:|\n| 沉管夯扩、钻孔挤扩桩：非饱和土、饱和非粘性土 | 2.2D且4.0d | 2.0D且3.5d |\n| 沉管夯扩、钻孔挤扩桩：饱和粘性土 | 2.5D且4.5d | 2.2D且4.0d |\n\n注：d为圆桩设计直径或方桩设计边长，D为扩大端设计直径。横向间距不相等时取最小中心距；为减摩桩时非挤土灌注桩“其他情况”一栏可减小至2.5d。 ");
    Console.WriteLine("已回写4张基础表并标记6张构造示意图，均含 SourcePath 与 Anchor。");
    return 0;
}

if (args.Length >= 2 && args[0].Equals("--seed-verified-current-10", StringComparison.OrdinalIgnoreCase))
{
    var libraryRoot = Path.GetFullPath(args[1]);
    var database = new LibraryDatabase(Path.Combine(libraryRoot, "library.sqlite"));
    await database.InitializeAsync();
    const string name = "结构专业规范图集大全", version = "2024-03";
    const string loess = "content/全国民用建筑工程设计技术措施-结构（地基与基础）/883_61904_61963_61965.html";
    const string monitor = "content/全国民用建筑工程设计技术措施-结构（地基与基础）/883_61904_61971_61978.html";
    const string slab = "content/全国民用建筑工程设计技术措施-结构（混凝土结构）/70620_1402313_1402322_1402327.html";
    async Task Put(string path, string anchor, string title, string markdown)
    {
        await database.UpsertVerifiedTableAsync(name, version, new TableRecord(title, path, anchor, markdown, markdown.Replace("|", " ").Replace("\n", " ")));
        await database.SetFigureRecognitionStatusAsync(name, version, path, anchor, "CodexVerifiedTable");
    }
    await Put(loess, "figure-1", "表9.2.1 建筑物的分类", "| 建筑物分类 | 划分 |\n|---|---|\n| 甲类 | 高度＞60m或14层及以上体型复杂建筑；高度＞50m构筑物；高度＞100m高耸结构；特别重要建筑；地基受水浸湿可能性大的重要建筑；对不均匀沉降有严格限制的建筑 |\n| 乙类 | 高度24～60m建筑；高度3～5m构筑物；高度50～100m高耸结构；地基受水浸湿可能性大的重要或一般建筑 |\n| 丙类 | 除乙类以外的一般建筑和构筑物 |\n| 丁类 | 次要建筑物 |");
    await Put(loess, "figure-2", "表9.2.2 湿陷性黄土地基的湿陷等级", "| Δs(mm) | 非自重湿陷场地Δzs≤70 | 自重湿陷场地70＜Δzs≤350 | 自重湿陷场地Δzs＞350 |\n|---|---|---|---|\n| ≤300 | I（轻微） | II（中等） | — |\n| 300＜Δs≤700 | II（中等） | III（中等）或III（严重） | III（严重） |\n| ＞700 | II（中等） | III（严重） | IV（很严重） |");
    await database.SetVerifiedFormulaAsync(name, version, loess, "figure-3", "\\Delta_{zs}=\\beta_0\\sum_{i=1}^{n}\\delta_{zsi}h_i\\quad(9.2.3-1)\\\\ \\Delta_s=\\sum_{i=1}^{n}\\beta\\delta_{si}h_i\\quad(9.2.3-2)");
    await Put(loess, "figure-3", "表9.2.3 地基承载力修正系数与沉降计算经验系数", "| 指标 | 数值 |\n|---|---|\n| 晚更新世、全新世湿陷性黄土，w≤24% | ηd=0.20，ηb=1.25 |\n| 晚更新世、全新世湿陷性黄土，w＞24% | ηd=0，ηb=1.10 |\n| 新近堆积黄土 | ηd=0，ηb=1.00 |\n| Es(MPa) 3.30/5.00/7.50/10.00/12.50/15.00/17.50/20.00 | ψs=1.80/1.22/0.82/0.62/0.50/0.40/0.35/0.30 |");
    await Put(loess, "figure-4", "表9.2.4 地基处理厚度要求", "| 类别 | 处理厚度要求 |\n|---|---|\n| 乙类、非自重湿陷场地 | 2/3层地基压缩层深度且未处理土层起始压力≥100kPa；或整片处理井≥4m |\n| 乙类、自重湿陷场地 | ≥2/3湿陷性黄土层深度且剩余湿陷量≤150mm；或整片处理井≥6m且≤150mm |\n| 丙类I级、多层 | ≥1m，未处理土层湿陷起始压力≥100kPa |\n| 丙类II级非自重、多层 | ≥2m，≥100kPa |");
    await Put(loess, "figure-5", "表9.2.6 湿陷性黄土地基常用处理方法", "| 方法 | 适用范围 | 可处理厚度 |\n|---|---|---|\n| 垫层法 | 地下水位以上、局部或整片处理 | 1～3m |\n| 强夯法 | 地下水位以上，Sr≤60% | 3～12m |\n| 挤密法 | 地下水位以上，Sr≤65% | 5～15m |\n| 预浸水法 | 自重湿陷性黄土、III或IV级 | 6m以上 |\n| 土（或灰土）垫层≤3m | 压实系数λc≥0.95 | |\n| 土（或灰土）垫层＞3m | 压实系数λc≥0.97 | |");
    await database.SetVerifiedFormulaAsync(name, version, loess, "figure-6", "S=0.95\\sqrt{\\frac{\\eta_c\\rho_{d\\max}D^2-\\rho_{d0}d^2}{\\eta_c\\rho_{d\\max}-\\rho_{d0}}}\\quad(9.2.6)");
    await Put(loess, "figure-7", "表9.2.8 湿陷性黄土建筑构造要求", "| 项目 | 要求 |\n|---|---|\n| 窗井与承重外墙转角外缘距离 | ≥1m；不足时采用钢筋混凝土柱加强 |\n| 洞底距基础底 | ≥洞宽1/2且≥400mm；不足时加深基础或设钢筋混凝土梁 |\n| 预制梁在砖墙、砖柱上的支承长度 | ≥240mm |\n| 预制板在砖墙、梁上的支承长度 | ≥100mm、≥80mm |");
    await Put(monitor, "figure-1", "表10.7.2 基坑监测项目选择", "| 监测项目 | 一级 | 二级 | 三级 |\n|---|---|---|---|\n| 支护结构顶部水平位移 | 应测 | 应测 | 应测 |\n| 周边建构筑物、地下管线、道路沉降 | 应测 | 应测 | 应测 |\n| 坑边地面沉降 | 应测 | 应测 | 宜测 |\n| 支护结构深部水平位移、锚杆拉力 | 应测 | 应测 | 选测 |\n| 地下水位 | 应测 | 应测 | 选测 |\n| 土压力、孔隙水压力 | 宜测 | 选测 | 选测 |");
    await Put(slab, "figure-1", "表3.5.2 预应力混凝土现浇板厚度与跨度最小比值", "| 顶次 | 支承情况 | 单向板 | 双向板 | 悬臂板 | 无梁楼盖有托板 | 无梁楼盖无托板 |\n|---|---|---|---|---|---|---|\n| 1 | 简支 | 1/35～1/40 | 1/35～1/45 | — | 1/45～1/50 | 1/35～1/45 |\n| 2 | 连续 | 1/40～1/45 | 1/40～1/50 | 1/10 | — | — |");
    await database.SetVerifiedFormulaAsync(name, version, slab, "figure-2", "\\phi");
    Console.WriteLine("已通过 .NET 数据库层回写 10 项，全部带 SourcePath 与 Anchor。");
    return 0;
}

if (args.Length >= 2 && args[0].Equals("--export-fallback-list", StringComparison.OrdinalIgnoreCase))
{
    var libraryRoot = Path.GetFullPath(args[1]);
    var database = new LibraryDatabase(Path.Combine(libraryRoot, "library.sqlite"));
    await database.InitializeAsync();
    var output = args.Length >= 3 ? Path.GetFullPath(args[2]) : Path.Combine(libraryRoot, "fallback-queue.json");
    var records = await database.GetFallbackFiguresAsync();
    await File.WriteAllTextAsync(output, System.Text.Json.JsonSerializer.Serialize(records, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine($"已导出 {records.Count} 条兜底项：{output}");
    return 0;
}

if (args.Length >= 2 && args[0].Equals("--seed-verified-table-3-1-3", StringComparison.OrdinalIgnoreCase))
{
    var libraryRoot = Path.GetFullPath(args[1]);
    var database = new LibraryDatabase(Path.Combine(libraryRoot, "library.sqlite"));
    await database.InitializeAsync();
    const string sourcePath = "content/新规范CHM20230416/288.htm";
    const string title = "表3.1.3 各类场地的覆盖层厚度（m）";
    const string markdown = """
        表：表3.1.3 各类场地的覆盖层厚度（m）
        | 岩石的剪切波速 Vs 或土层等效剪切波速 Vse（m/s） | I0 | I1 | II | III | IV |
        | --- | --- | --- | --- | --- | --- |
        | Vs > 800 | 0 |  |  |  |  |
        | 800 ≥ Vs > 500 |  | 0 |  |  |  |
        | 500 ≥ Vse > 250 |  | <5 | ≥5 |  |  |
        | 250 ≥ Vse > 150 |  | <3 | 3～50 | >50 |  |
        | Vse ≤ 150 |  | <3 | 3～15 | 15～80 | >80 |
        """;
    await database.UpsertVerifiedTableAsync("结构专业规范图集大全", "2024-03", new TableRecord(title, sourcePath, "figure-3", markdown, markdown.Replace("|", " ").Replace("\n", " ")));
    Console.WriteLine("已回填人工视觉核验表3.1.3。");
    return 0;
}

if (args.Length >= 2 && args[0].Equals("--seed-verified-table-3-2-1", StringComparison.OrdinalIgnoreCase))
{
    var libraryRoot = Path.GetFullPath(args[1]);
    var database = new LibraryDatabase(Path.Combine(libraryRoot, "library.sqlite"));
    await database.InitializeAsync();
    const string sourcePath = "content/乡村建筑外墙无机保温砂浆应用技术规程[附条文说明]/68459_1323555_1323558_1323560.html";
    const string title = "表3.2.1 无机保温砂浆外墙外保温系统的性能要求";
    const string markdown = """
        表：表3.2.1 无机保温砂浆外墙外保温系统的性能要求
        | 检验项目 | 性能要求 | 检测方法 |
        | --- | --- | --- |
        | 耐候性 | 试验后系统不得出现起泡或剥落、抹面层及饰面层空鼓或脱落等破坏；不得产生渗水裂缝；抹面层与保温层拉伸粘结强度不小于50kPa | JGJ 144 |
        | 抗冲击性 | 3J级，适用于建筑物二层及以上墙面等不易受碰撞部位；10J级，适用于建筑物首层墙面以及门窗口等易受碰撞部位 | JGJ 144 |
        | 吸水量 | 水中浸泡1h，系统的吸水量小于1.0kg/m² | JGJ 144 |
        | 耐冻融性能 | 10次冻融循环试验后系统不得出现起泡或剥落、抹面层及饰面层空鼓或脱落等破坏，不得产生渗水裂缝；抹面层与保温层拉伸粘结强度不小于50kPa | JGJ 144 |
        | 抹面层不透水性 | 2h不透水 | JGJ 144 |
        | 水蒸气湿流密度 | ≥0.85g/(m²·h) | GB/T 17146 |
        """;
    await database.UpsertVerifiedTableAsync("结构专业规范图集大全", "2024-03", new TableRecord(title, sourcePath, "figure-1", markdown, markdown.Replace("|", " ").Replace("\n", " ")));
    await database.SetFigureRecognitionStatusAsync("结构专业规范图集大全", "2024-03", sourcePath, "figure-1", "CodexVerified");
    Console.WriteLine("已回填人工视觉核验表3.2.1。");
    return 0;
}

if (args.Length >= 2 && args[0].Equals("--seed-verified-table-3-2-2", StringComparison.OrdinalIgnoreCase))
{
    var libraryRoot = Path.GetFullPath(args[1]);
    var database = new LibraryDatabase(Path.Combine(libraryRoot, "library.sqlite"));
    await database.InitializeAsync();
    const string sourcePath = "content/乡村建筑外墙无机保温砂浆应用技术规程[附条文说明]/68459_1323555_1323558_1323560.html";
    const string title = "表3.2.2 无机保温砂浆的性能要求";
    const string markdown = """
        表：表3.2.2 无机保温砂浆的性能要求
        | 项目 | 性能要求 | 检测方法 |
        | --- | --- | --- |
        | 干密度（kg/m³） | ≤300 | GB/T 20473 |
        | 抗压强度（kPa） | ≥200 | GB/T 20473 |
        | 拉伸粘结强度（kPa）（粘贴层厚度10mm，养护28d） | ≥100 | JC/T 907 |
        | 导热系数[W/(m·K)] | ≤0.070 | GB 10294、GB 10295 |
        | 蓄热系数[W/(m²·K)] | ≥1.2 | JG/T 283 |
        | 线性收缩率（%） | ≤0.3 | JG/T 283 |
        | 软化系数 | ≥0.60 | JG/T 283 |
        | 燃烧性能 | A级 | 按GB 8624中的分级方法进行分级，按GB/T 8625进行测试 |
        """;
    await database.UpsertVerifiedTableAsync("结构专业规范图集大全", "2024-03", new TableRecord(title, sourcePath, "figure-2", markdown, markdown.Replace("|", " ").Replace("\n", " ")));
    await database.SetFigureRecognitionStatusAsync("结构专业规范图集大全", "2024-03", sourcePath, "figure-2", "CodexVerified");
    Console.WriteLine("已回填人工视觉核验表3.2.2。");
    return 0;
}

if (args.Length >= 2 && args[0].Equals("--seed-verified-table-6-3-1", StringComparison.OrdinalIgnoreCase))
{
    var libraryRoot = Path.GetFullPath(args[1]);
    var database = new LibraryDatabase(Path.Combine(libraryRoot, "library.sqlite"));
    await database.InitializeAsync();
    const string sourcePath = "content/乡村建筑屋面泡沬混凝土应用技术规程[附条文说明]/71884_1469642_1469655_1469658.html";
    const string title = "表6.3.1 泡沫混凝土表观质量要求";
    const string markdown = """
        表：表6.3.1 泡沫混凝土表观质量要求
        | 项目 | 要求 |
        | --- | --- |
        | 裂纹 | 不得有从表面至底部的贯通性裂纹；平面、立面裂纹长度率分别不大于400mm/m²、350mm/m²；裂纹宽度不超过1mm |
        | 表面油污、层裂、表面酥松 | 不允许 |
        | 平整度 | 平整度偏差不应超过10mm |
        | 厚度 | 允许偏差5% |
        """;
    await database.UpsertVerifiedTableAsync("结构专业规范图集大全", "2024-03", new TableRecord(title, sourcePath, "figure-1", markdown, markdown.Replace("|", " ").Replace("\n", " ")));
    await database.SetFigureRecognitionStatusAsync("结构专业规范图集大全", "2024-03", sourcePath, "figure-1", "CodexVerified");
    Console.WriteLine("已回填人工视觉核验表6.3.1。");
    return 0;
}

if (args.Length >= 2 && args[0].Equals("--seed-verified-table-airblast", StringComparison.OrdinalIgnoreCase))
{
    var libraryRoot = Path.GetFullPath(args[1]);
    var database = new LibraryDatabase(Path.Combine(libraryRoot, "library.sqlite"));
    await database.InitializeAsync();
    const string sourcePath = "content/人民防空地下室设计规范[附条文说明]/68829_1337786_1337801_1337805.html";
    const string title = "土中外墙计算采用的空气冲击波超压计算值";
    const string markdown = """
        表：土中外墙计算采用的空气冲击波超压计算值
        | 防核武器抗力级别 | 按切线简化的等效作用时间 t1（s） | 按等冲量简化的等效作用时间 t2（s） | 负压值（kN/m²） | 动压值（kN/m²） |
        | --- | --- | --- | --- | --- |
        | 6B | 0.90 | 1.26 | 0.300ΔPm | 0.10ΔPm |
        | 6 | 0.70 | 1.04 | 0.200ΔPm | 0.16ΔPm |
        | 5 | 0.49 | 0.78 | 0.110ΔPm | 0.30ΔPm |
        | 4B | 0.31 | 0.52 | 0.055ΔPm | 0.55ΔPm |
        | 4 | 0.17 | 0.38 | 0.040ΔPm | 0.74ΔPm |
        """;
    await database.UpsertVerifiedTableAsync("结构专业规范图集大全", "2024-03", new TableRecord(title, sourcePath, "figure-2", markdown, markdown.Replace("|", " ").Replace("\n", " ")));
    await database.SetFigureRecognitionStatusAsync("结构专业规范图集大全", "2024-03", sourcePath, "figure-2", "CodexVerified");
    Console.WriteLine("已回填人工视觉核验空气冲击波表。");
    return 0;
}

if (args.Length >= 2 && args[0].Equals("--rebuild-evidence", StringComparison.OrdinalIgnoreCase))
{
    var libraryRoot = Path.GetFullPath(args[1]);
    var database = new LibraryDatabase(Path.Combine(libraryRoot, "library.sqlite"));
    await database.InitializeAsync();
    var pages = await database.GetEvidencePagesAsync();
    var compiler = new LocalEvidenceCompiler();
    var contentRoot = Path.Combine(libraryRoot, "content");
    var rebuilt = 0;
    foreach (var page in pages)
    {
        var localPath = Path.Combine(libraryRoot, page.SourcePath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(localPath)) continue;
        var html = await File.ReadAllTextAsync(localPath);
        var (_, tables, figures) = HtmlEvidenceExtractor.Extract(html, page.SourcePath);
        (tables, figures) = await compiler.CompileAsync(tables, figures, localPath, contentRoot, CancellationToken.None);
        await database.ReplaceEvidenceAsync(page.DocumentName, page.DocumentVersion, page.SourcePath, tables, figures);
        rebuilt++;
        if (rebuilt % 100 == 0) Console.WriteLine($"已回填图片证据：{rebuilt}/{pages.Count}");
    }
    Console.WriteLine($"图片证据回填完成：{rebuilt}/{pages.Count}");
    return 0;
}

if (args.Length >= 2 && args[0].Equals("--backfill-source-roles", StringComparison.OrdinalIgnoreCase))
{
    var libraryRoot = Path.GetFullPath(args[1]);
    var dryRun = args.Any(arg => arg.Equals("--dry-run", StringComparison.OrdinalIgnoreCase));
    var backfillReport = await new SourceRoleBackfiller().BackfillAsync(libraryRoot, dryRun);
    var byRole = string.Join(", ", backfillReport.ByRole
        .Where(pair => pair.Value > 0)
        .Select(pair => $"{pair.Key}={pair.Value}"));
    Console.WriteLine(
        $"SourceRole 回填：dryRun={backfillReport.DryRun}；Clauses={backfillReport.ClausesProcessed}；Pages={backfillReport.PagesProcessed}；" +
        $"byRole={byRole}；UnknownRemaining={backfillReport.UnknownRemaining}");
    return 0;
}

if (args.Length >= 3 && args[0].Equals("--search", StringComparison.OrdinalIgnoreCase))
{
    var database = new LibraryDatabase(Path.Combine(args[1], "library.sqlite"));
    await database.InitializeAsync();
    var results = await database.SearchAsync(args[2]);
    foreach (var result in results) Console.WriteLine($"{result.ClauseNo}\t{result.SourcePath}#{result.Anchor}\t{result.Body}");
    return 0;
}

if (args.Length >= 2 && args[0].Equals("--classify", StringComparison.OrdinalIgnoreCase))
{
    var contentRoot = Path.Combine(args[1], "content");
    foreach (var file in Directory.EnumerateFiles(contentRoot, "*", SearchOption.AllDirectories).Where(path => Path.GetExtension(path) is ".htm" or ".html"))
    {
        var html = await File.ReadAllTextAsync(file);
        var classification = PageClassifier.Classify(html, Path.GetFileNameWithoutExtension(file));
        Console.WriteLine($"{classification.Kind}\t{Path.GetRelativePath(contentRoot, file)}\t{classification.Reason}");
    }
    return 0;
}

if (args.Length >= 2 && args[0].Equals("--parse-html", StringComparison.OrdinalIgnoreCase))
{
    var html = await File.ReadAllTextAsync(args[1]);
    var parsed = ClauseParser.Parse(html);
    foreach (var clause in parsed.Clauses) Console.WriteLine($"{clause.ClauseNo}\t{clause.Body.Length}\t{clause.Body}");
    return 0;
}

if (args.Length < 2)
{
    Console.Error.WriteLine("用法：StructSpecAssistant.Importer <CHM路径> <规范库目录> [最大页面数]；检索：--search <规范库目录> <关键词>；分类：--classify <规范库目录>；切分校验：--parse-html <HTML路径>");
    return 2;
}

var maxPages = args.Length >= 3 && int.TryParse(args[2], out var maxPageCount) ? maxPageCount : (int?)null;
var importer = new ChmImporter();
var progress = new Progress<ImportProgress>(item => Console.WriteLine($"[{item.Stage}] {item.Current}/{item.Total} {item.Detail}"));
var report = await importer.ImportAsync(new ImportOptions(args[0], args[1], "结构专业规范图集大全", "2024-03", maxPages), progress);
Console.WriteLine($"导入完成：页面 {report.PagesProcessed}，条文 {report.ClausesImported}，HTML 表格 {report.TablesImported}，图片/公式 {report.FiguresImported}，待复核页面 {report.PagesNeedingReview}，资源目录 {report.ResourceCatalogues}，前言/说明 {report.FrontMatterPages}，系统占位 {report.SystemPlaceholders}。");
return 0;
