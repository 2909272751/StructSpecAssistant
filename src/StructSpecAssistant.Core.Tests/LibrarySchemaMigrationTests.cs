using Microsoft.Data.Sqlite;
using StructSpecAssistant.Core;
using Xunit;

namespace StructSpecAssistant.Core.Tests;

public sealed class LibrarySchemaMigrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "StructSpecAssistant.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Initialize_creates_structured_metadata_foundation_without_replacing_legacy_tables()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "library.sqlite");
        var database = new LibraryDatabase(path);

        await database.InitializeAsync();

        await using var connection = new SqliteConnection($"Data Source={path}");
        await connection.OpenAsync();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type='table'";
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) names.Add(reader.GetString(0));

        Assert.Contains("Clauses", names);
        Assert.Contains("Tables", names);
        Assert.Contains("Figures", names);
        Assert.Contains("Standards", names);
        Assert.Contains("StandardAliases", names);
        Assert.Contains("StandardSources", names);
        Assert.Contains("Sections", names);
        Assert.Contains("TableRows", names);
        Assert.Contains("TableCells", names);
        Assert.Contains("Formulas", names);
        Assert.Contains("FormulaVariables", names);
        Assert.Contains("LibrarySchemaMigrations", names);
    }

    [Fact]
    public async Task Verified_markdown_table_is_materialized_as_rows_and_cells()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "library.sqlite");
        var database = new LibraryDatabase(path);
        await database.InitializeAsync();
        await database.UpsertVerifiedTableAsync("GB", "2024", new TableRecord(
            "荷载表", "content/GB/a.html", "table-1",
            "| 类别 | 标准值 |\n|---|---|\n| 办公室 | 2.0 |", "类别 标准值 办公室 2.0"));

        await using var connection = new SqliteConnection($"Data Source={path}");
        await connection.OpenAsync();
        var rows = connection.CreateCommand();
        rows.CommandText = "SELECT COUNT(*) FROM TableRows";
        var cells = connection.CreateCommand();
        cells.CommandText = "SELECT COUNT(*) FROM TableCells WHERE NormalizedText='2.0'";
        Assert.Equal(2L, (long)(await rows.ExecuteScalarAsync())!);
        Assert.Equal(1L, (long)(await cells.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Legacy_verified_table_can_be_backfilled_without_changing_source_markdown()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "library.sqlite");
        var database = new LibraryDatabase(path);
        await database.InitializeAsync();
        await using (var connection = new SqliteConnection($"Data Source={path}"))
        {
            await connection.OpenAsync();
            var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO Tables(DocumentName,DocumentVersion,Title,SourcePath,Anchor,Markdown,PlainText) VALUES('GB','2024','表','a.htm','t','| A | B |\n|---|---|\n| 1 | 2 |','A B 1 2')";
            await insert.ExecuteNonQueryAsync();
        }

        var progress = await database.BackfillStructuredEvidenceAsync();
        Assert.Equal(1, progress.TablesMaterialized);
        await using var verify = new SqliteConnection($"Data Source={path}");
        await verify.OpenAsync();
        var command = verify.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM TableCells";
        Assert.Equal(4L, (long)(await command.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task BackfillStandardMetadata_populates_aliases_sources_and_discovered_code_idempotently()
    {
        Directory.CreateDirectory(_root);
        var libraryRoot = Path.Combine(_root, "lib");
        Directory.CreateDirectory(libraryRoot);
        var path = Path.Combine(libraryRoot, "library.sqlite");
        var database = new LibraryDatabase(path);
        await database.InitializeAsync();
        await database.ReplacePageAsync(
            "建筑抗震设计规范", "GB50011-2010", "6", "content/建筑抗震设计规范/6.html",
            [("6.3.3", "梁端配筋率应符合规定。", "c633", false)], sourceRole: SourceRole.Normative);
        // 本地源文件头部含编号（回填代码发现的唯一来源，正文中不采信引用编号）。
        var folderDir = Path.Combine(libraryRoot, "content", "建筑抗震设计规范");
        Directory.CreateDirectory(folderDir);
        await File.WriteAllTextAsync(Path.Combine(folderDir, "6.html"),
            "<html><head><title>建筑抗震设计规范 GB 50011-2010</title></head><body>正文引用 GB 50009 与 GB 50010 不应被采信</body></html>");

        var progress = await database.BackfillStandardMetadataAsync(libraryRoot);
        Assert.Equal(1, progress.StandardsMaterialized);

        await using var connection = new SqliteConnection($"Data Source={path}");
        await connection.OpenAsync();
        var aliases = connection.CreateCommand();
        aliases.CommandText = "SELECT Alias FROM StandardAliases ORDER BY Alias";
        var aliasList = new List<string>();
        await using (var reader = await aliases.ExecuteReaderAsync())
            while (await reader.ReadAsync()) aliasList.Add(reader.GetString(0));

        // 文件夹名、规范展示名与确定性发现的编号变体。
        Assert.Contains("建筑抗震设计规范", aliasList);
        Assert.Contains("GB50011", aliasList);
        Assert.Contains("GB50011-2010", aliasList);
        // 正文中偶然出现的引用编号不得作为该标准的编号别名。
        Assert.DoesNotContain("GB50009", aliasList);
        Assert.DoesNotContain("GB50010", aliasList);

        var sources = connection.CreateCommand();
        sources.CommandText = "SELECT COUNT(*) FROM StandardSources";
        Assert.Equal(1L, (long)(await sources.ExecuteScalarAsync())!);

        // 幂等：再次回填不重复、不残留。
        var secondProgress = await database.BackfillStandardMetadataAsync(libraryRoot);
        Assert.Equal(1, secondProgress.StandardsMaterialized);
        var aliasCount = connection.CreateCommand();
        aliasCount.CommandText = "SELECT COUNT(*) FROM StandardAliases";
        Assert.Equal(aliasList.Count, (long)(await aliasCount.ExecuteScalarAsync())!);
        var sourceCount = connection.CreateCommand();
        sourceCount.CommandText = "SELECT COUNT(*) FROM StandardSources";
        Assert.Equal(1L, (long)(await sourceCount.ExecuteScalarAsync())!);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        // WAL/connection-pool release can lag a few milliseconds on Windows when
        // the full suite runs in parallel.  Keep cleanup deterministic so a
        // passing migration test does not become a false failure during teardown.
        for (var attempt = 0; attempt < 12 && Directory.Exists(_root); attempt++)
        {
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (IOException) when (attempt < 11)
            {
                SqliteConnection.ClearAllPools();
                Thread.Sleep(80);
            }
        }
    }
}
