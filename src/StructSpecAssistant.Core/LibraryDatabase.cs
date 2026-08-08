using Microsoft.Data.Sqlite;
using HtmlAgilityPack;
using System.Security.Cryptography;

namespace StructSpecAssistant.Core;

public sealed class LibraryDatabase
{
    private readonly string _databasePath;
    private readonly string _connectionString;
    private readonly bool _readOnly;
    private SemanticIndexSearcher? _semanticSearcher;

    public LibraryDatabase(string databasePath, bool readOnly = false)
    {
        if (!readOnly)
            Directory.CreateDirectory(Path.GetDirectoryName(databasePath) ?? throw new ArgumentException("数据库路径无效。", nameof(databasePath)));
        else if (!File.Exists(databasePath))
            throw new FileNotFoundException("只读规范库不存在。", databasePath);
        _databasePath = Path.GetFullPath(databasePath);
        _readOnly = readOnly;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate
        }.ToString();
    }

    /// <summary>规范库根目录（library.sqlite 同级），reader-cache 位于其下。</summary>
    public string LibraryRootPath => Path.GetDirectoryName(_databasePath) ??
        throw new InvalidOperationException("无法推导规范库根目录。");

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_readOnly)
        {
            await using var readOnlyConnection = new SqliteConnection(_connectionString);
            await readOnlyConnection.OpenAsync(cancellationToken);
            var validation = readOnlyConnection.CreateCommand();
            validation.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name IN ('Clauses', 'Pages', 'Tables', 'Figures');";
            var tableCount = Convert.ToInt32(await validation.ExecuteScalarAsync(cancellationToken));
            if (tableCount < 4)
                throw new InvalidDataException("所选规范库缺少可检索的 V2 数据表，不能以只读测试模式打开。");
            return;
        }
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode = WAL;
            PRAGMA foreign_keys = ON;
            CREATE TABLE IF NOT EXISTS Clauses (
                Id INTEGER PRIMARY KEY,
                DocumentName TEXT NOT NULL,
                DocumentVersion TEXT NOT NULL,
                Chapter TEXT NOT NULL,
                ClauseNo TEXT NOT NULL,
                Body TEXT NOT NULL,
                SourcePath TEXT NOT NULL,
                Anchor TEXT NOT NULL,
                NeedsReview INTEGER NOT NULL DEFAULT 0,
                SourceRole TEXT NOT NULL DEFAULT 'Unknown',
                UNIQUE(DocumentName, DocumentVersion, SourcePath, Anchor)
            );
            CREATE INDEX IF NOT EXISTS IX_Clauses_ClauseNo ON Clauses(ClauseNo);
            CREATE INDEX IF NOT EXISTS IX_Clauses_Role ON Clauses(SourceRole, DocumentName, ClauseNo);
            CREATE INDEX IF NOT EXISTS IX_Clauses_SourcePath ON Clauses(SourcePath);
            CREATE VIRTUAL TABLE IF NOT EXISTS ClausesFts USING fts5(ClauseNo, Body, DocumentName);
            CREATE TABLE IF NOT EXISTS Pages (
                Id INTEGER PRIMARY KEY,
                DocumentName TEXT NOT NULL,
                DocumentVersion TEXT NOT NULL,
                Title TEXT NOT NULL,
                PlainText TEXT NOT NULL,
                SourcePath TEXT NOT NULL,
                PageKind TEXT NOT NULL,
                Reason TEXT NOT NULL,
                SourceRole TEXT NOT NULL DEFAULT 'Unknown',
                UNIQUE(DocumentName, DocumentVersion, SourcePath)
            );
            CREATE INDEX IF NOT EXISTS IX_Pages_Kind ON Pages(PageKind);
            CREATE INDEX IF NOT EXISTS IX_Pages_Role ON Pages(SourceRole, DocumentName);
            CREATE INDEX IF NOT EXISTS IX_Pages_SourcePath ON Pages(SourcePath);
            CREATE TABLE IF NOT EXISTS Tables (
                Id INTEGER PRIMARY KEY,
                DocumentName TEXT NOT NULL,
                DocumentVersion TEXT NOT NULL,
                Title TEXT NOT NULL,
                SourcePath TEXT NOT NULL,
                Anchor TEXT NOT NULL,
                Markdown TEXT NOT NULL,
                PlainText TEXT NOT NULL,
                UNIQUE(DocumentName, DocumentVersion, SourcePath, Anchor)
            );
            CREATE TABLE IF NOT EXISTS Figures (
                Id INTEGER PRIMARY KEY,
                DocumentName TEXT NOT NULL,
                DocumentVersion TEXT NOT NULL,
                FigureKind TEXT NOT NULL,
                Caption TEXT NOT NULL,
                SourcePath TEXT NOT NULL,
                Anchor TEXT NOT NULL,
                ImagePath TEXT NOT NULL,
                RelatedClauseAnchor TEXT NULL,
                Latex TEXT NULL,
                RecognitionConfidence REAL NULL,
                RecognitionStatus TEXT NOT NULL DEFAULT 'Uncompiled',
                ContentHash TEXT NULL,
                UNIQUE(DocumentName, DocumentVersion, SourcePath, Anchor)
            );
            CREATE INDEX IF NOT EXISTS IX_Figures_ContentHash ON Figures(ContentHash);
            CREATE TABLE IF NOT EXISTS EvidenceJobs (
                ContentHash TEXT PRIMARY KEY,
                FigureKind TEXT NOT NULL,
                ImagePath TEXT NOT NULL,
                State TEXT NOT NULL,
                Attempts INTEGER NOT NULL DEFAULT 0,
                LeaseToken TEXT NULL,
                LeaseExpiresUtc TEXT NULL,
                LastError TEXT NULL,
                Confidence REAL NULL,
                Markdown TEXT NULL,
                Latex TEXT NULL,
                CreatedUtc TEXT NOT NULL,
                UpdatedUtc TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_EvidenceJobs_State ON EvidenceJobs(State, FigureKind);
            -- Enrichment tables are separate from the imported source rows. This keeps
            -- a migration resumable and never changes an existing clause's provenance.
            CREATE TABLE IF NOT EXISTS LibrarySchemaMigrations (
                Version INTEGER PRIMARY KEY,
                AppliedUtc TEXT NOT NULL,
                Description TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS Standards (
                Id INTEGER PRIMARY KEY,
                StandardKey TEXT NOT NULL UNIQUE,
                Name TEXT NOT NULL,
                Version TEXT NOT NULL DEFAULT '',
                BuildId TEXT NULL,
                FirstSourcePath TEXT NOT NULL DEFAULT '',
                CreatedUtc TEXT NOT NULL,
                UpdatedUtc TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS StandardAliases (
                Alias TEXT PRIMARY KEY,
                StandardId INTEGER NOT NULL REFERENCES Standards(Id) ON DELETE CASCADE,
                IsPreferred INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS IX_StandardAliases_StandardId ON StandardAliases(StandardId);
            CREATE TABLE IF NOT EXISTS StandardSources (
                Id INTEGER PRIMARY KEY,
                StandardId INTEGER NOT NULL REFERENCES Standards(Id) ON DELETE CASCADE,
                SourcePath TEXT NOT NULL,
                SourceKind TEXT NOT NULL,
                ContentHash TEXT NULL,
                UNIQUE(StandardId, SourcePath)
            );
            CREATE TABLE IF NOT EXISTS Sections (
                Id INTEGER PRIMARY KEY,
                StandardId INTEGER NOT NULL REFERENCES Standards(Id) ON DELETE CASCADE,
                ParentId INTEGER NULL REFERENCES Sections(Id) ON DELETE SET NULL,
                SectionKey TEXT NOT NULL,
                Title TEXT NOT NULL,
                ClauseRange TEXT NULL,
                SourcePath TEXT NOT NULL,
                Anchor TEXT NOT NULL,
                SortOrder INTEGER NOT NULL DEFAULT 0,
                UNIQUE(StandardId, SectionKey, SourcePath, Anchor)
            );
            CREATE INDEX IF NOT EXISTS IX_Sections_Standard_Order ON Sections(StandardId, SortOrder);
            CREATE TABLE IF NOT EXISTS TableRows (
                Id INTEGER PRIMARY KEY,
                TableId INTEGER NOT NULL REFERENCES Tables(Id) ON DELETE CASCADE,
                RowIndex INTEGER NOT NULL,
                IsHeader INTEGER NOT NULL DEFAULT 0,
                UNIQUE(TableId, RowIndex)
            );
            CREATE TABLE IF NOT EXISTS TableCells (
                Id INTEGER PRIMARY KEY,
                TableRowId INTEGER NOT NULL REFERENCES TableRows(Id) ON DELETE CASCADE,
                ColumnIndex INTEGER NOT NULL,
                ColumnSpan INTEGER NOT NULL DEFAULT 1,
                RowSpan INTEGER NOT NULL DEFAULT 1,
                Text TEXT NOT NULL,
                NormalizedText TEXT NOT NULL DEFAULT '',
                UNIQUE(TableRowId, ColumnIndex)
            );
            CREATE INDEX IF NOT EXISTS IX_TableCells_NormalizedText ON TableCells(NormalizedText);
            CREATE TABLE IF NOT EXISTS TableStructureBackfillIssues (
                TableId INTEGER NOT NULL PRIMARY KEY REFERENCES Tables(Id) ON DELETE CASCADE,
                Reason TEXT NOT NULL,
                UpdatedUtc TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS Formulas (
                Id INTEGER PRIMARY KEY,
                FigureId INTEGER NOT NULL UNIQUE REFERENCES Figures(Id) ON DELETE CASCADE,
                Latex TEXT NOT NULL,
                DisplayMath INTEGER NOT NULL DEFAULT 1,
                VerificationState TEXT NOT NULL,
                Confidence REAL NULL,
                CreatedUtc TEXT NOT NULL,
                UpdatedUtc TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS FormulaVariables (
                Id INTEGER PRIMARY KEY,
                FormulaId INTEGER NOT NULL REFERENCES Formulas(Id) ON DELETE CASCADE,
                Symbol TEXT NOT NULL,
                Meaning TEXT NOT NULL DEFAULT '',
                Unit TEXT NOT NULL DEFAULT '',
                UNIQUE(FormulaId, Symbol)
            );
            INSERT OR IGNORE INTO LibrarySchemaMigrations(Version, AppliedUtc, Description)
            VALUES(2, CURRENT_TIMESTAMP, 'Structured standard/table/formula metadata foundation');
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
        foreach (var statement in new[]
        {
            "ALTER TABLE Figures ADD COLUMN Latex TEXT NULL",
            "ALTER TABLE Figures ADD COLUMN RecognitionConfidence REAL NULL",
            "ALTER TABLE Figures ADD COLUMN RecognitionStatus TEXT NOT NULL DEFAULT 'Uncompiled'"
            ,"ALTER TABLE Figures ADD COLUMN ContentHash TEXT NULL"
        })
        {
            try
            {
                var migration = connection.CreateCommand();
                migration.CommandText = statement;
                await migration.ExecuteNonQueryAsync(cancellationToken);
            }
            catch (SqliteException exception) when (exception.SqliteErrorCode == 1)
            {
                // Column already exists in an upgraded local library.
            }
        }
        // 幂等 SourceRole 迁移：先检查列是否存在，缺失才 ALTER，绝不吞异常伪装成功。
        await EnsureSourceRoleColumnAsync(connection, "Clauses", cancellationToken);
        await EnsureSourceRoleColumnAsync(connection, "Pages", cancellationToken);
    }

    /// <summary>为旧库补充 SourceRole 列；列已存在则跳过（幂等），其余异常直接抛出。</summary>
    private static async Task EnsureSourceRoleColumnAsync(
        SqliteConnection connection, string tableName, CancellationToken cancellationToken)
    {
        var check = connection.CreateCommand();
        check.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{tableName}') WHERE name='SourceRole'";
        if (Convert.ToInt64(await check.ExecuteScalarAsync(cancellationToken)) > 0) return;
        var alter = connection.CreateCommand();
        alter.CommandText = $"ALTER TABLE {tableName} ADD COLUMN SourceRole TEXT NOT NULL DEFAULT 'Unknown'";
        await alter.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task ReplacePageAsync(
        string documentName,
        string documentVersion,
        string chapter,
        string sourcePath,
        IReadOnlyList<(string ClauseNo, string Body, string Anchor, bool NeedsReview)> clauses,
        CancellationToken cancellationToken = default,
        SourceRole sourceRole = SourceRole.Unknown)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();

        var ids = new List<long>();
        var oldIds = connection.CreateCommand();
        oldIds.Transaction = transaction;
        oldIds.CommandText = "SELECT Id FROM Clauses WHERE DocumentName = $documentName AND DocumentVersion = $documentVersion AND SourcePath = $sourcePath";
        oldIds.Parameters.AddWithValue("$documentName", documentName);
        oldIds.Parameters.AddWithValue("$documentVersion", documentVersion);
        oldIds.Parameters.AddWithValue("$sourcePath", sourcePath);
        await using (var reader = await oldIds.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken)) ids.Add(reader.GetInt64(0));
        }
        foreach (var id in ids)
        {
            var deleteFts = connection.CreateCommand();
            deleteFts.Transaction = transaction;
            deleteFts.CommandText = "DELETE FROM ClausesFts WHERE rowid = $id";
            deleteFts.Parameters.AddWithValue("$id", id);
            await deleteFts.ExecuteNonQueryAsync(cancellationToken);
        }
        var delete = connection.CreateCommand();
        delete.Transaction = transaction;
        delete.CommandText = "DELETE FROM Clauses WHERE DocumentName = $documentName AND DocumentVersion = $documentVersion AND SourcePath = $sourcePath";
        delete.Parameters.AddWithValue("$documentName", documentName);
        delete.Parameters.AddWithValue("$documentVersion", documentVersion);
        delete.Parameters.AddWithValue("$sourcePath", sourcePath);
        await delete.ExecuteNonQueryAsync(cancellationToken);

        var deletePage = connection.CreateCommand();
        deletePage.Transaction = transaction;
        deletePage.CommandText = "DELETE FROM Pages WHERE DocumentName = $documentName AND DocumentVersion = $documentVersion AND SourcePath = $sourcePath";
        deletePage.Parameters.AddWithValue("$documentName", documentName);
        deletePage.Parameters.AddWithValue("$documentVersion", documentVersion);
        deletePage.Parameters.AddWithValue("$sourcePath", sourcePath);
        await deletePage.ExecuteNonQueryAsync(cancellationToken);

        foreach (var clause in clauses)
        {
            var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO Clauses(DocumentName, DocumentVersion, Chapter, ClauseNo, Body, SourcePath, Anchor, NeedsReview, SourceRole)
                VALUES($documentName, $documentVersion, $chapter, $clauseNo, $body, $sourcePath, $anchor, $needsReview, $sourceRole);
                SELECT last_insert_rowid();
                """;
            insert.Parameters.AddWithValue("$documentName", documentName);
            insert.Parameters.AddWithValue("$documentVersion", documentVersion);
            insert.Parameters.AddWithValue("$chapter", chapter);
            insert.Parameters.AddWithValue("$clauseNo", clause.ClauseNo);
            insert.Parameters.AddWithValue("$body", clause.Body);
            insert.Parameters.AddWithValue("$sourcePath", sourcePath);
            insert.Parameters.AddWithValue("$anchor", clause.Anchor);
            insert.Parameters.AddWithValue("$needsReview", clause.NeedsReview ? 1 : 0);
            insert.Parameters.AddWithValue("$sourceRole", SourceRoles.ToDbValue(sourceRole));
            var id = (long)(await insert.ExecuteScalarAsync(cancellationToken) ?? throw new InvalidOperationException("未返回条文 ID。"));

            var insertFts = connection.CreateCommand();
            insertFts.Transaction = transaction;
            insertFts.CommandText = "INSERT INTO ClausesFts(rowid, ClauseNo, Body, DocumentName) VALUES($id, $clauseNo, $body, $documentName)";
            insertFts.Parameters.AddWithValue("$id", id);
            insertFts.Parameters.AddWithValue("$clauseNo", clause.ClauseNo);
            insertFts.Parameters.AddWithValue("$body", clause.Body);
            insertFts.Parameters.AddWithValue("$documentName", documentName);
            await insertFts.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task UpsertPageAsync(
        string documentName,
        string documentVersion,
        string title,
        string plainText,
        string sourcePath,
        PageKind kind,
        string reason,
        CancellationToken cancellationToken = default,
        SourceRole sourceRole = SourceRole.Unknown)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO Pages(DocumentName, DocumentVersion, Title, PlainText, SourcePath, PageKind, Reason, SourceRole)
            VALUES($documentName, $documentVersion, $title, $plainText, $sourcePath, $pageKind, $reason, $sourceRole)
            ON CONFLICT(DocumentName, DocumentVersion, SourcePath) DO UPDATE SET
                Title = excluded.Title, PlainText = excluded.PlainText, PageKind = excluded.PageKind,
                Reason = excluded.Reason, SourceRole = excluded.SourceRole;
            """;
        command.Parameters.AddWithValue("$documentName", documentName);
        command.Parameters.AddWithValue("$documentVersion", documentVersion);
        command.Parameters.AddWithValue("$title", title);
        command.Parameters.AddWithValue("$plainText", plainText);
        command.Parameters.AddWithValue("$sourcePath", sourcePath);
        command.Parameters.AddWithValue("$pageKind", kind.ToString());
        command.Parameters.AddWithValue("$reason", reason);
        command.Parameters.AddWithValue("$sourceRole", SourceRoles.ToDbValue(sourceRole));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Returns pages that need a parser-specific recovery pass.</summary>
    public async Task<IReadOnlyList<LibraryPageRef>> GetPagesByKindAsync(PageKind kind, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT DocumentName,DocumentVersion,SourcePath FROM Pages WHERE PageKind=$kind ORDER BY SourcePath";
        command.Parameters.AddWithValue("$kind", kind.ToString());
        var pages = new List<LibraryPageRef>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            pages.Add(new LibraryPageRef(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        return pages;
    }

    public async Task ReplaceEvidenceAsync(
        string documentName,
        string documentVersion,
        string sourcePath,
        IReadOnlyList<TableRecord> tables,
        IReadOnlyList<FigureRecord> figures,
        CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        foreach (var tableName in new[] { "Tables", "Figures" })
        {
            var delete = connection.CreateCommand();
            delete.Transaction = transaction;
            delete.CommandText = $"DELETE FROM {tableName} WHERE DocumentName = $documentName AND DocumentVersion = $documentVersion AND SourcePath = $sourcePath";
            delete.Parameters.AddWithValue("$documentName", documentName);
            delete.Parameters.AddWithValue("$documentVersion", documentVersion);
            delete.Parameters.AddWithValue("$sourcePath", sourcePath);
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }
        foreach (var table in tables)
        {
            var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO Tables(DocumentName,DocumentVersion,Title,SourcePath,Anchor,Markdown,PlainText) VALUES($documentName,$documentVersion,$title,$sourcePath,$anchor,$markdown,$plainText)";
            insert.Parameters.AddWithValue("$documentName", documentName);
            insert.Parameters.AddWithValue("$documentVersion", documentVersion);
            insert.Parameters.AddWithValue("$title", table.Title);
            insert.Parameters.AddWithValue("$sourcePath", sourcePath);
            insert.Parameters.AddWithValue("$anchor", table.Anchor);
            insert.Parameters.AddWithValue("$markdown", table.Markdown);
            insert.Parameters.AddWithValue("$plainText", table.PlainText);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        foreach (var figure in figures)
        {
            var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO Figures(DocumentName,DocumentVersion,FigureKind,Caption,SourcePath,Anchor,ImagePath,RelatedClauseAnchor,Latex,RecognitionConfidence,RecognitionStatus) VALUES($documentName,$documentVersion,$kind,$caption,$sourcePath,$anchor,$imagePath,$relatedClauseAnchor,$latex,$confidence,$status)";
            insert.Parameters.AddWithValue("$documentName", documentName);
            insert.Parameters.AddWithValue("$documentVersion", documentVersion);
            insert.Parameters.AddWithValue("$kind", figure.Kind.ToString());
            insert.Parameters.AddWithValue("$caption", figure.Caption);
            insert.Parameters.AddWithValue("$sourcePath", sourcePath);
            insert.Parameters.AddWithValue("$anchor", figure.Anchor);
            insert.Parameters.AddWithValue("$imagePath", figure.ImagePath);
            insert.Parameters.AddWithValue("$relatedClauseAnchor", (object?)figure.RelatedClauseAnchor ?? DBNull.Value);
            insert.Parameters.AddWithValue("$latex", (object?)figure.Latex ?? DBNull.Value);
            insert.Parameters.AddWithValue("$confidence", (object?)figure.RecognitionConfidence ?? DBNull.Value);
            insert.Parameters.AddWithValue("$status", figure.RecognitionStatus);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<bool> IsSourceProcessedAsync(string documentName, string documentVersion, string sourcePath, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT EXISTS(SELECT 1 FROM Clauses WHERE DocumentName=$name AND DocumentVersion=$version AND SourcePath=$path)
                OR EXISTS(SELECT 1 FROM Pages WHERE DocumentName=$name AND DocumentVersion=$version AND SourcePath=$path)
            """;
        command.Parameters.AddWithValue("$name", documentName);
        command.Parameters.AddWithValue("$version", documentVersion);
        command.Parameters.AddWithValue("$path", sourcePath);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken)) != 0;
    }

    public async Task<IReadOnlyList<EvidencePageRef>> GetEvidencePagesAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT DISTINCT DocumentName, DocumentVersion, SourcePath FROM Figures ORDER BY SourcePath";
        var pages = new List<EvidencePageRef>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) pages.Add(new EvidencePageRef(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        return pages;
    }

    public async Task UpsertVerifiedTableAsync(string documentName, string documentVersion, TableRecord table, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO Tables(DocumentName,DocumentVersion,Title,SourcePath,Anchor,Markdown,PlainText)
            VALUES($name,$version,$title,$path,$anchor,$markdown,$plain)
            ON CONFLICT(DocumentName,DocumentVersion,SourcePath,Anchor) DO UPDATE SET
              Title=excluded.Title, Markdown=excluded.Markdown, PlainText=excluded.PlainText;
            """;
        command.Parameters.AddWithValue("$name", documentName);
        command.Parameters.AddWithValue("$version", documentVersion);
        command.Parameters.AddWithValue("$title", table.Title);
        command.Parameters.AddWithValue("$path", table.SourcePath);
        command.Parameters.AddWithValue("$anchor", table.Anchor);
        command.Parameters.AddWithValue("$markdown", table.Markdown);
        command.Parameters.AddWithValue("$plain", table.PlainText);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await PersistTableStructureAsync(connection, documentName, documentVersion, table, cancellationToken);
    }

    private static async Task PersistTableStructureAsync(
        SqliteConnection connection,
        string documentName,
        string documentVersion,
        TableRecord table,
        CancellationToken cancellationToken)
    {
        var find = connection.CreateCommand();
        find.CommandText = "SELECT Id FROM Tables WHERE DocumentName=$name AND DocumentVersion=$version AND SourcePath=$path AND Anchor=$anchor";
        find.Parameters.AddWithValue("$name", documentName);
        find.Parameters.AddWithValue("$version", documentVersion);
        find.Parameters.AddWithValue("$path", table.SourcePath);
        find.Parameters.AddWithValue("$anchor", table.Anchor);
        var tableId = Convert.ToInt64(await find.ExecuteScalarAsync(cancellationToken));

        var delete = connection.CreateCommand();
        delete.CommandText = "DELETE FROM TableRows WHERE TableId=$tableId";
        delete.Parameters.AddWithValue("$tableId", tableId);
        await delete.ExecuteNonQueryAsync(cancellationToken);

        var lines = table.Markdown.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim())
            .Where(line => line.StartsWith('|'))
            .Where(line => !line.Trim('|').Split('|').All(cell => cell.Trim().All(character => character is '-' or ':' or ' ')))
            .ToArray();
        for (var rowIndex = 0; rowIndex < lines.Length; rowIndex++)
        {
            var insertRow = connection.CreateCommand();
            insertRow.CommandText = "INSERT INTO TableRows(TableId,RowIndex,IsHeader) VALUES($tableId,$rowIndex,$header); SELECT last_insert_rowid();";
            insertRow.Parameters.AddWithValue("$tableId", tableId);
            insertRow.Parameters.AddWithValue("$rowIndex", rowIndex);
            insertRow.Parameters.AddWithValue("$header", rowIndex == 0 ? 1 : 0);
            var rowId = Convert.ToInt64(await insertRow.ExecuteScalarAsync(cancellationToken));
            var cells = lines[rowIndex].Trim().Trim('|').Split('|').Select(cell => cell.Trim()).ToArray();
            for (var columnIndex = 0; columnIndex < cells.Length; columnIndex++)
            {
                var insertCell = connection.CreateCommand();
                insertCell.CommandText = "INSERT INTO TableCells(TableRowId,ColumnIndex,Text,NormalizedText) VALUES($rowId,$columnIndex,$text,$normalized)";
                insertCell.Parameters.AddWithValue("$rowId", rowId);
                insertCell.Parameters.AddWithValue("$columnIndex", columnIndex);
                insertCell.Parameters.AddWithValue("$text", cells[columnIndex]);
                insertCell.Parameters.AddWithValue("$normalized", NormalizeStructuredText(cells[columnIndex]));
                await insertCell.ExecuteNonQueryAsync(cancellationToken);
            }
        }
    }

    private static string NormalizeStructuredText(string value) =>
        string.Concat(value.Where(character => !char.IsWhiteSpace(character))).Trim();

    /// <summary>
    /// Resumable enrichment for legacy, already-verified records. It only creates
    /// derivative row/cell/formula metadata and never changes source Markdown,
    /// LaTeX, anchors, or recognition status.
    /// </summary>
    public async Task<StructuredBackfillProgress> BackfillStructuredEvidenceAsync(
        int maxTables = 100,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        var tables = new List<(string Name, string Version, TableRecord Table)>();
        await using (var connection = new SqliteConnection(_connectionString))
        {
            await connection.OpenAsync(cancellationToken);
            var select = connection.CreateCommand();
            select.CommandText = """
                SELECT t.DocumentName,t.DocumentVersion,t.Title,t.SourcePath,t.Anchor,t.Markdown,t.PlainText
                FROM Tables t LEFT JOIN TableRows r ON r.TableId=t.Id
                LEFT JOIN TableStructureBackfillIssues i ON i.TableId=t.Id
                WHERE i.TableId IS NULL
                GROUP BY t.Id HAVING COUNT(r.Id)=0
                ORDER BY t.Id LIMIT $limit;
                """;
            select.Parameters.AddWithValue("$limit", Math.Clamp(maxTables, 1, 1000));
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                tables.Add((reader.GetString(0), reader.GetString(1), new TableRecord(
                    reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetString(6))));
        }
        foreach (var item in tables)
        {
            await UpsertVerifiedTableAsync(item.Name, item.Version, item.Table, cancellationToken);
            await using var issueConnection = new SqliteConnection(_connectionString);
            await issueConnection.OpenAsync(cancellationToken);
            var issue = issueConnection.CreateCommand();
            issue.CommandText = """
                INSERT INTO TableStructureBackfillIssues(TableId,Reason,UpdatedUtc)
                SELECT Id,'Markdown contains no pipe-delimited rows; retain original Markdown and source image.',CURRENT_TIMESTAMP
                FROM Tables WHERE DocumentName=$name AND DocumentVersion=$version AND SourcePath=$path AND Anchor=$anchor
                AND NOT EXISTS(SELECT 1 FROM TableRows r WHERE r.TableId=Tables.Id)
                ON CONFLICT(TableId) DO UPDATE SET Reason=excluded.Reason,UpdatedUtc=excluded.UpdatedUtc;
                """;
            issue.Parameters.AddWithValue("$name", item.Name);
            issue.Parameters.AddWithValue("$version", item.Version);
            issue.Parameters.AddWithValue("$path", item.Table.SourcePath);
            issue.Parameters.AddWithValue("$anchor", item.Table.Anchor);
            await issue.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var formulaConnection = new SqliteConnection(_connectionString);
        await formulaConnection.OpenAsync(cancellationToken);
        var formulas = formulaConnection.CreateCommand();
        formulas.CommandText = """
            INSERT INTO Formulas(FigureId,Latex,DisplayMath,VerificationState,Confidence,CreatedUtc,UpdatedUtc)
            SELECT f.Id,f.Latex,1,f.RecognitionStatus,f.RecognitionConfidence,CURRENT_TIMESTAMP,CURRENT_TIMESTAMP
            FROM Figures f
            WHERE f.Latex IS NOT NULL AND TRIM(f.Latex)<>''
            ON CONFLICT(FigureId) DO NOTHING;
            SELECT changes();
            """;
        var formulaCount = Convert.ToInt32(await formulas.ExecuteScalarAsync(cancellationToken));
        return new(tables.Count, formulaCount);
    }

    /// <summary>
    /// Rebuilds the navigable standard/section metadata from the imported content
    /// path.  Folder names are source facts; an aggregate folder is deliberately
    /// flagged for review instead of being invented as a real standard.
    /// </summary>
    public async Task<StandardMetadataBackfillProgress> BackfillStandardMetadataAsync(
        string? contentRoot = null,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        var folders = new List<string>();
        var folderSamples = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var folderQuery = connection.CreateCommand();
        folderQuery.Transaction = transaction;
        folderQuery.CommandText = "SELECT SourcePath FROM Pages WHERE SourcePath LIKE 'content/%/%' UNION SELECT SourcePath FROM Clauses WHERE SourcePath LIKE 'content/%/%'";
        await using (var reader = await folderQuery.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
            {
                var folder = StandardFolder(reader.GetString(0));
                if (string.IsNullOrWhiteSpace(folder)) continue;
                if (!folders.Contains(folder, StringComparer.Ordinal)) folders.Add(folder);
                if (!folderSamples.TryGetValue(folder, out var samples)) folderSamples[folder] = samples = [];
                var sample = reader.GetString(0);
                if (samples.Count < MaxHeaderScanFiles && !samples.Contains(sample, StringComparer.OrdinalIgnoreCase))
                    samples.Add(sample);
            }

        var standardIds = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var folder in folders)
        {
            var display = folder.Equals("新规范CHM20230416", StringComparison.OrdinalIgnoreCase)
                ? "待元数据复核：新规范CHM20230416（聚合来源）"
                : folder.Replace("[附条文说明]", string.Empty, StringComparison.Ordinal);
            var key = "source-folder:" + folder;
            var upsert = connection.CreateCommand();
            upsert.Transaction = transaction;
            upsert.CommandText = """
                INSERT INTO Standards(StandardKey,Name,Version,FirstSourcePath,CreatedUtc,UpdatedUtc)
                VALUES($key,$name,'',$path,CURRENT_TIMESTAMP,CURRENT_TIMESTAMP)
                ON CONFLICT(StandardKey) DO UPDATE SET Name=excluded.Name,UpdatedUtc=CURRENT_TIMESTAMP
                RETURNING Id;
                """;
            upsert.Parameters.AddWithValue("$key", key);
            upsert.Parameters.AddWithValue("$name", display);
            upsert.Parameters.AddWithValue("$path", "content/" + folder + "/");
            var standardId = Convert.ToInt64(await upsert.ExecuteScalarAsync(cancellationToken));
            standardIds[folder] = standardId;

            // 幂等重建该标准的别名：文件夹名、规范展示名与确定性发现的编号变体。
            // 聚合来源“新规范CHM20230416”不归因任何具体编号。
            var deleteAliases = connection.CreateCommand();
            deleteAliases.Transaction = transaction;
            deleteAliases.CommandText = "DELETE FROM StandardAliases WHERE StandardId=$standard";
            deleteAliases.Parameters.AddWithValue("$standard", standardId);
            await deleteAliases.ExecuteNonQueryAsync(cancellationToken);

            var aliases = new List<string>(4) { folder };
            if (!string.Equals(display, folder, StringComparison.Ordinal) && !aliases.Contains(display, StringComparer.Ordinal))
                aliases.Add(display);
            if (!folder.Equals("新规范CHM20230416", StringComparison.OrdinalIgnoreCase) && contentRoot is not null)
            {
                var discovered = await DiscoverStandardCodeAsync(folder, contentRoot, folderSamples.GetValueOrDefault(folder) ?? [], cancellationToken);
                if (discovered is not null)
                {
                    foreach (var variant in CodeVariants(discovered))
                        if (!aliases.Contains(variant, StringComparer.OrdinalIgnoreCase)) aliases.Add(variant);
                }
            }
            foreach (var alias in aliases)
            {
                var insertAlias = connection.CreateCommand();
                insertAlias.Transaction = transaction;
                insertAlias.CommandText = "INSERT OR IGNORE INTO StandardAliases(Alias, StandardId, IsPreferred) VALUES($alias,$standard,$preferred)";
                insertAlias.Parameters.AddWithValue("$alias", alias);
                insertAlias.Parameters.AddWithValue("$standard", standardId);
                insertAlias.Parameters.AddWithValue("$preferred", string.Equals(alias, display, StringComparison.Ordinal) ? 1 : 0);
                await insertAlias.ExecuteNonQueryAsync(cancellationToken);
            }

            // 幂等重建文件夹来源：StandardSources 只记录标准对应的文件夹源。
            var deleteSources = connection.CreateCommand();
            deleteSources.Transaction = transaction;
            deleteSources.CommandText = "DELETE FROM StandardSources WHERE StandardId=$standard";
            deleteSources.Parameters.AddWithValue("$standard", standardId);
            await deleteSources.ExecuteNonQueryAsync(cancellationToken);
            var insertSource = connection.CreateCommand();
            insertSource.Transaction = transaction;
            insertSource.CommandText = "INSERT INTO StandardSources(StandardId, SourcePath, SourceKind) VALUES($standard,$path,'folder')";
            insertSource.Parameters.AddWithValue("$standard", standardId);
            insertSource.Parameters.AddWithValue("$path", "content/" + folder + "/");
            await insertSource.ExecuteNonQueryAsync(cancellationToken);
        }

        var sections = 0;
        var pages = connection.CreateCommand();
        pages.Transaction = transaction;
        pages.CommandText = "SELECT Title,SourcePath FROM Pages WHERE SourcePath LIKE 'content/%/%' AND trim(Title)<>'' ORDER BY Id";
        await using (var reader = await pages.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
            {
                var title = reader.GetString(0).Trim();
                var sourcePath = reader.GetString(1);
                var folder = StandardFolder(sourcePath);
                if (!standardIds.TryGetValue(folder, out var standardId)) continue;
                var match = System.Text.RegularExpressions.Regex.Match(title, @"^(?:第\s*)?(?<key>\d+(?:[．.]\d+){0,3})\s*(?<title>.+)$");
                if (!match.Success) continue;
                var section = connection.CreateCommand();
                section.Transaction = transaction;
                section.CommandText = """
                    INSERT OR IGNORE INTO Sections(StandardId,SectionKey,Title,ClauseRange,SourcePath,Anchor,SortOrder)
                    VALUES($standard,$key,$title,NULL,$path,'', $order);
                    """;
                section.Parameters.AddWithValue("$standard", standardId);
                section.Parameters.AddWithValue("$key", match.Groups["key"].Value.Replace('．', '.'));
                section.Parameters.AddWithValue("$title", title);
                section.Parameters.AddWithValue("$path", sourcePath);
                section.Parameters.AddWithValue("$order", sections);
                sections += await section.ExecuteNonQueryAsync(cancellationToken);
            }
        await transaction.CommitAsync(cancellationToken);
        return new(folders.Count, sections, folders.Any(folder => folder.Equals("新规范CHM20230416", StringComparison.OrdinalIgnoreCase)) ? 1 : 0);
    }

    private static string StandardFolder(string sourcePath)
    {
        var parts = sourcePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 3 && parts[0].Equals("content", StringComparison.OrdinalIgnoreCase) ? parts[1] : string.Empty;
    }

    private const string SourceFolderKeyPrefix = "source-folder:";

    private static string? FolderFromStandardKey(string standardKey) =>
        standardKey.StartsWith(SourceFolderKeyPrefix, StringComparison.Ordinal)
            ? standardKey[SourceFolderKeyPrefix.Length..]
            : null;

    /// <summary>
    /// 把引用携带的标准名称/编号解析为具体规范文件夹键，并与用户勾选范围求交。
    /// 优先经 Standards + StandardAliases（回填的别名元数据），无元数据时退回按来源路径
    /// 推断的标准身份；限定身份无匹配（或不在勾选范围）返回空集合，未限定返回 null。
    /// </summary>
    public async Task<IReadOnlySet<string>?> ResolveCitationStandardKeysAsync(
        string? standardName,
        string? standardCode,
        IReadOnlySet<string> selectedStandardKeys,
        CancellationToken cancellationToken = default)
    {
        var hasName = !string.IsNullOrWhiteSpace(standardName);
        var hasCode = !string.IsNullOrWhiteSpace(standardCode);
        if (!hasName && !hasCode) return null; // 未限定标准身份。

        var matched = await MatchStandardKeysViaMetadataAsync(standardName, standardCode, cancellationToken);
        if (matched.Count == 0)
            matched = await MatchStandardKeysViaSourceFoldersAsync(standardName, standardCode, cancellationToken);

        // 与用户勾选范围求交（勾选为空视为不限制）。
        if (selectedStandardKeys is { Count: > 0 })
            matched = matched.Where(selectedStandardKeys.Contains).ToHashSet(StringComparer.Ordinal);
        return matched;
    }

    private async Task<IReadOnlySet<string>> MatchStandardKeysViaMetadataAsync(
        string? standardName,
        string? standardCode,
        CancellationToken cancellationToken)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT s.StandardKey, s.Name, a.Alias
            FROM Standards s
            LEFT JOIN StandardAliases a ON a.StandardId = s.Id
            ORDER BY s.Id, a.Alias
            """;
        var candidatesByKey = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
            {
                var standardKey = reader.GetString(0);
                if (!candidatesByKey.TryGetValue(standardKey, out var candidates))
                    candidatesByKey[standardKey] = candidates = new List<string>(4);
                var standardNameValue = reader.GetString(1);
                if (!string.IsNullOrWhiteSpace(standardNameValue) && !candidates.Contains(standardNameValue, StringComparer.Ordinal))
                    candidates.Add(standardNameValue);
                if (!reader.IsDBNull(2))
                {
                    var alias = reader.GetString(2);
                    if (!string.IsNullOrWhiteSpace(alias) && !candidates.Contains(alias, StringComparer.Ordinal))
                        candidates.Add(alias);
                }
            }
        foreach (var pair in candidatesByKey)
        {
            var folder = FolderFromStandardKey(pair.Key);
            if (folder is null) continue;
            if (pair.Value.Any(candidate => StandardIdentityMatcher.Matches(standardName, standardCode, candidate)))
                result.Add(folder);
        }
        return result;
    }

    /// <summary>无元数据表的旧库：直接按来源路径推断的标准身份（文件夹名）匹配引用身份。</summary>
    private async Task<IReadOnlySet<string>> MatchStandardKeysViaSourceFoldersAsync(
        string? standardName,
        string? standardCode,
        CancellationToken cancellationToken)
    {
        var folders = new HashSet<string>(StringComparer.Ordinal);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT DISTINCT SourcePath FROM Clauses
            UNION SELECT DISTINCT SourcePath FROM Pages
            UNION SELECT DISTINCT SourcePath FROM Tables
            UNION SELECT DISTINCT SourcePath FROM Figures
            """;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
            {
                var folder = StandardFolder(reader.GetString(0));
                if (!string.IsNullOrWhiteSpace(folder)) folders.Add(folder);
            }
        return folders
            .Where(folder => StandardIdentityMatcher.Matches(standardName, standardCode, folder))
            .ToHashSet(StringComparer.Ordinal);
    }

    // ---- 确定性标准编号发现（回填用）----

    /// <summary>每个标准最多扫描的头部样本文件数（有界扫描）。</summary>
    private const int MaxHeaderScanFiles = 3;

    /// <summary>单个头部样本最多读取的字节数（有界扫描）。</summary>
    private const int MaxHeaderScanBytes = 256 * 1024;

    private static readonly System.Text.RegularExpressions.Regex StandardCodePattern = new(
        @"\b(?:GB(?:/T)?|GBJ|JGJ(?:/T)?|CECS|DL(?:/T)?|DBJ|JC(?:/T)?|JG(?:/T)?|CJ(?:/T)?|T)\s*\d{1,6}(?:[-－—]\d{4})?\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase |
        System.Text.RegularExpressions.RegexOptions.Compiled |
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// 从标准文件夹名与本地源文件头部（title/h1-h3/header/meta）确定性发现标准编号：
    /// 优先文件夹名中的编号；否则统计头部重复出现的编号，取出现次数最多者。
    /// 绝不采信正文中的偶然引用编号，也不把聚合来源归因到具体编号。
    /// </summary>
    private static async Task<string?> DiscoverStandardCodeAsync(
        string folder,
        string libraryRoot,
        IReadOnlyList<string> samplePaths,
        CancellationToken cancellationToken)
    {
        // 1) 文件夹名中的编号最高优先（确定性）。
        var folderMatch = StandardCodePattern.Match(folder);
        if (folderMatch.Success) return NormalizeCodeToken(folderMatch.Value);

        // 2) 有界扫描样本头部，只统计重复出现的编号（确定性评分）。
        var scores = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in samplePaths.Take(MaxHeaderScanFiles))
        {
            var localPath = System.IO.Path.GetFullPath(System.IO.Path.Combine(libraryRoot, path.Replace('/', System.IO.Path.DirectorySeparatorChar)));
            if (!System.IO.File.Exists(localPath)) continue;
            string headerText;
            try
            {
                headerText = await ReadBoundedHeaderTextAsync(localPath, cancellationToken);
            }
            catch (IOException)
            {
                continue; // 单个文件读取失败不影响其余样本。
            }
            foreach (System.Text.RegularExpressions.Match match in StandardCodePattern.Matches(headerText))
            {
                var code = NormalizeCodeToken(match.Value);
                if (code.Length == 0) continue;
                scores[code] = scores.TryGetValue(code, out var count) ? count + 1 : 1;
            }
        }
        if (scores.Count == 0) return null;
        return scores
            .OrderByDescending(pair => pair.Value)
            .ThenBy(pair => pair.Key, StringComparer.Ordinal)
            .First().Key;
    }

    /// <summary>编号规范化：去空白、统一半角短横线、大写（GB 50011-2010 → GB50011-2010）。</summary>
    private static string NormalizeCodeToken(string value) =>
        string.Concat(value.Where(character => !char.IsWhiteSpace(character)))
            .Replace('－', '-').Replace('—', '-').ToUpperInvariant();

    /// <summary>补充编号变体：带年份编号额外给出无年份变体（GB50011-2010 → GB50011），
    /// 便于只写编号不写年份的引用直接命中。</summary>
    private static IReadOnlyList<string> CodeVariants(string code)
    {
        var variants = new List<string>(2) { code };
        var match = System.Text.RegularExpressions.Regex.Match(
            code,
            @"^(?<base>[A-Z]{1,6}\d{1,6})-(?<year>\d{4})$",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        if (match.Success && !variants.Contains(match.Groups["base"].Value, StringComparer.Ordinal))
            variants.Add(match.Groups["base"].Value);
        return variants;
    }

    /// <summary>有界读取文件头部并抽取 title/h1-h3/header/meta 文本（不读正文，避免误采正文引用）。</summary>
    private static async Task<string> ReadBoundedHeaderTextAsync(string path, CancellationToken cancellationToken)
    {
        string text;
        await using (var stream = new System.IO.FileStream(path, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite, 4096, useAsync: true))
        {
            var buffer = new byte[Math.Min(stream.Length, MaxHeaderScanBytes)];
            await stream.ReadExactlyAsync(buffer, cancellationToken);
            text = System.Text.Encoding.UTF8.GetString(buffer);
        }
        var document = new HtmlDocument();
        document.LoadHtml(text);
        var builder = new System.Text.StringBuilder();
        var headerNodes = document.DocumentNode.SelectNodes("//title | //h1 | //h2 | //h3 | //header | //meta[@name='description'] | //meta[@name='keywords']");
        if (headerNodes is null) return builder.ToString();
        foreach (var node in headerNodes)
        {
            if (node.Name.Equals("meta", StringComparison.OrdinalIgnoreCase))
                builder.Append(' ').Append(HtmlEntity.DeEntitize(node.GetAttributeValue("content", string.Empty)));
            else
                builder.Append(' ').Append(HtmlEntity.DeEntitize(node.InnerText));
        }
        return builder.ToString();
    }

    public async Task CloneVerifiedTableAsync(string documentName, string documentVersion, string sourcePath, string sourceAnchor, string targetPath, string targetAnchor, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var read = connection.CreateCommand();
        read.CommandText = "SELECT Title,Markdown,PlainText FROM Tables WHERE DocumentName=$name AND DocumentVersion=$version AND SourcePath=$path AND Anchor=$anchor";
        read.Parameters.AddWithValue("$name", documentName); read.Parameters.AddWithValue("$version", documentVersion); read.Parameters.AddWithValue("$path", sourcePath); read.Parameters.AddWithValue("$anchor", sourceAnchor);
        await using var reader = await read.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) throw new InvalidOperationException("Source table was not found.");
        await UpsertVerifiedTableAsync(documentName, documentVersion, new TableRecord(reader.GetString(0), targetPath, targetAnchor, reader.GetString(1), reader.GetString(2)), cancellationToken);
        await SetFigureRecognitionStatusAsync(documentName, documentVersion, targetPath, targetAnchor, "CodexVerifiedTable", cancellationToken);
    }

    public async Task SetFigureRecognitionStatusAsync(string documentName, string documentVersion, string sourcePath, string anchor, string status, CancellationToken cancellationToken = default)
    {
        if (string.Equals(status, "CodexVerifiedSourceImage", StringComparison.Ordinal))
            throw new InvalidOperationException("Source-only image verification is not evidence and cannot be marked complete.");
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "UPDATE Figures SET RecognitionStatus=$status WHERE DocumentName=$name AND DocumentVersion=$version AND SourcePath=$path AND Anchor=$anchor";
        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$name", documentName);
        command.Parameters.AddWithValue("$version", documentVersion);
        command.Parameters.AddWithValue("$path", sourcePath);
        command.Parameters.AddWithValue("$anchor", anchor);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<int> RequeueSourceOnlyFiguresAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "UPDATE Figures SET RecognitionStatus='WorkerFailed', RecognitionConfidence=NULL WHERE RecognitionStatus='CodexVerifiedSourceImage'";
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task SetVerifiedFormulaAsync(string documentName, string documentVersion, string sourcePath, string anchor, string latex, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "UPDATE Figures SET Latex=$latex, RecognitionConfidence=1.0, RecognitionStatus='CodexVerifiedFormula' WHERE DocumentName=$name AND DocumentVersion=$version AND SourcePath=$path AND Anchor=$anchor";
        command.Parameters.AddWithValue("$latex", latex);
        command.Parameters.AddWithValue("$name", documentName);
        command.Parameters.AddWithValue("$version", documentVersion);
        command.Parameters.AddWithValue("$path", sourcePath);
        command.Parameters.AddWithValue("$anchor", anchor);
        await command.ExecuteNonQueryAsync(cancellationToken);
        var formula = connection.CreateCommand();
        formula.CommandText = """
            INSERT INTO Formulas(FigureId,Latex,DisplayMath,VerificationState,Confidence,CreatedUtc,UpdatedUtc)
            SELECT Id,$latex,1,'CodexVerifiedFormula',1.0,CURRENT_TIMESTAMP,CURRENT_TIMESTAMP
            FROM Figures WHERE DocumentName=$name AND DocumentVersion=$version AND SourcePath=$path AND Anchor=$anchor
            ON CONFLICT(FigureId) DO UPDATE SET Latex=excluded.Latex, VerificationState=excluded.VerificationState,
              Confidence=excluded.Confidence, UpdatedUtc=excluded.UpdatedUtc;
            """;
        formula.Parameters.AddWithValue("$latex", latex);
        formula.Parameters.AddWithValue("$name", documentName);
        formula.Parameters.AddWithValue("$version", documentVersion);
        formula.Parameters.AddWithValue("$path", sourcePath);
        formula.Parameters.AddWithValue("$anchor", anchor);
        await formula.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<FallbackFigureRef>> GetFallbackFiguresAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT DocumentName,DocumentVersion,SourcePath,Anchor,ImagePath,Caption,FigureKind,RecognitionStatus
            FROM Figures
            WHERE RecognitionStatus IN ('QueuedVisualFallback','QueuedLocalFormula','MissingSource','WorkerFailed','TimedOut')
            ORDER BY SourcePath,Anchor;
            """;
        var rows = new List<FallbackFigureRef>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) rows.Add(new FallbackFigureRef(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetString(7)));
        return rows;
    }

    /// <summary>
    /// Builds a resumable, content-addressed queue from every unresolved formula/table image.
    /// It never changes a figure to completed merely because its source file exists.
    /// </summary>
    public async Task<EvidenceQueueSummary> PrepareEvidenceJobsAsync(string contentRoot, CancellationToken cancellationToken = default)
    {
        contentRoot = Path.GetFullPath(contentRoot);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var scan = connection.CreateCommand();
        scan.CommandText = """
            SELECT Id, SourcePath, ImagePath, FigureKind FROM Figures
            WHERE FigureKind IN ('TableImage', 'Formula')
              AND RecognitionStatus NOT IN ('Compiled', 'CodexVerifiedTable', 'CodexVerifiedFormula');
            """;
        var candidates = new List<(long Id, string SourcePath, string ImagePath, string Kind)>();
        await using (var reader = await scan.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken)) candidates.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));

        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = ResolveEvidenceImagePath(contentRoot, candidate.SourcePath, candidate.ImagePath);
            if (path is null)
            {
                var missing = connection.CreateCommand();
                missing.CommandText = "UPDATE Figures SET RecognitionStatus='MissingSource' WHERE Id=$id AND RecognitionStatus NOT IN ('Compiled','CodexVerifiedTable','CodexVerifiedFormula')";
                missing.Parameters.AddWithValue("$id", candidate.Id);
                await missing.ExecuteNonQueryAsync(cancellationToken);
                continue;
            }
            var hash = await ComputeSha256Async(path, cancellationToken);
            await using var transaction = connection.BeginTransaction();
            var updateFigure = connection.CreateCommand();
            updateFigure.Transaction = transaction;
            // A previous incomplete preparation may have marked this figure MissingSource.
            // Once the file resolves, clear that stale state before it reaches the UI.
            updateFigure.CommandText = "UPDATE Figures SET ContentHash=$hash, RecognitionStatus=CASE WHEN RecognitionStatus='MissingSource' THEN 'QueuedLocalEvidence' ELSE RecognitionStatus END WHERE Id=$id";
            updateFigure.Parameters.AddWithValue("$hash", hash); updateFigure.Parameters.AddWithValue("$id", candidate.Id);
            await updateFigure.ExecuteNonQueryAsync(cancellationToken);

            var now = DateTimeOffset.UtcNow.ToString("O");
            var job = connection.CreateCommand();
            job.Transaction = transaction;
            job.CommandText = """
                INSERT INTO EvidenceJobs(ContentHash,FigureKind,ImagePath,State,CreatedUtc,UpdatedUtc)
                VALUES($hash,$kind,$path,'Pending',$now,$now)
                ON CONFLICT(ContentHash) DO NOTHING;
                """;
            job.Parameters.AddWithValue("$hash", hash); job.Parameters.AddWithValue("$kind", candidate.Kind); job.Parameters.AddWithValue("$path", path); job.Parameters.AddWithValue("$now", now);
            await job.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        return await GetEvidenceQueueSummaryAsync(cancellationToken);
    }

    public async Task<EvidenceQueueSummary> GetEvidenceQueueSummaryAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
              (SELECT COUNT(*) FROM Figures WHERE FigureKind IN ('TableImage','Formula')),
              (SELECT COUNT(*) FROM EvidenceJobs),
              (SELECT COUNT(*) FROM EvidenceJobs WHERE State='Pending'),
              (SELECT COUNT(*) FROM EvidenceJobs WHERE State='Running'),
              (SELECT COUNT(*) FROM EvidenceJobs WHERE State='Completed'),
              (SELECT COUNT(*) FROM EvidenceJobs WHERE State='NeedsCodexReview'),
              (SELECT COUNT(*) FROM Figures WHERE RecognitionStatus='MissingSource');
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return new EvidenceQueueSummary(0, 0, 0, 0, 0, 0, 0);
        return new EvidenceQueueSummary(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4), reader.GetInt32(5), reader.GetInt32(6));
    }

    /// <summary>Claims a bounded set of jobs. Expired leases are safely retried.</summary>
    public async Task<IReadOnlyList<EvidenceJob>> ClaimEvidenceJobsAsync(int count, string leaseToken, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
    {
        if (count is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(count));
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        var now = DateTimeOffset.UtcNow;
        var select = connection.CreateCommand();
        select.Transaction = transaction;
        select.CommandText = """
            SELECT ContentHash,FigureKind,ImagePath,State,Attempts,LeaseToken,LeaseExpiresUtc,LastError,Confidence
            FROM EvidenceJobs
            WHERE State='Pending' OR (State='Running' AND LeaseExpiresUtc < $now)
            ORDER BY CASE FigureKind WHEN 'TableImage' THEN 0 ELSE 1 END, UpdatedUtc
            LIMIT $count;
            """;
        select.Parameters.AddWithValue("$now", now.ToString("O")); select.Parameters.AddWithValue("$count", count);
        var jobs = new List<EvidenceJob>();
        await using (var reader = await select.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                jobs.Add(new EvidenceJob(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt32(4), reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : DateTimeOffset.Parse(reader.GetString(6)), reader.IsDBNull(7) ? null : reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetDouble(8)));
            }
        }
        foreach (var job in jobs)
        {
            var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = "UPDATE EvidenceJobs SET State='Running',Attempts=Attempts+1,LeaseToken=$token,LeaseExpiresUtc=$expires,UpdatedUtc=$now WHERE ContentHash=$hash";
            update.Parameters.AddWithValue("$token", leaseToken); update.Parameters.AddWithValue("$expires", now.Add(leaseDuration).ToString("O")); update.Parameters.AddWithValue("$now", now.ToString("O")); update.Parameters.AddWithValue("$hash", job.ContentHash);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return jobs;
    }

    /// <summary>Atomically writes actual evidence and fans it out to every exact source/anchor with this hash.</summary>
    public async Task CompleteEvidenceJobAsync(string contentHash, string leaseToken, string? markdown, string? latex, double? confidence, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(markdown) == string.IsNullOrWhiteSpace(latex))
            throw new ArgumentException("A completed evidence job needs exactly one of Markdown or LaTeX.");
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        var check = connection.CreateCommand();
        check.Transaction = transaction;
        check.CommandText = "SELECT FigureKind FROM EvidenceJobs WHERE ContentHash=$hash AND State='Running' AND LeaseToken=$token";
        check.Parameters.AddWithValue("$hash", contentHash); check.Parameters.AddWithValue("$token", leaseToken);
        var kind = (string?)await check.ExecuteScalarAsync(cancellationToken) ?? throw new InvalidOperationException("任务未被当前工作者认领或租约已失效。");
        var figures = connection.CreateCommand();
        figures.Transaction = transaction;
        figures.CommandText = "SELECT DocumentName,DocumentVersion,Caption,SourcePath,Anchor FROM Figures WHERE ContentHash=$hash";
        figures.Parameters.AddWithValue("$hash", contentHash);
        var references = new List<(string Name, string Version, string Caption, string Path, string Anchor)>();
        await using (var reader = await figures.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken)) references.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4)));
        foreach (var reference in references)
        {
            if (markdown is not null)
            {
                var table = connection.CreateCommand();
                table.Transaction = transaction;
                table.CommandText = """
                    INSERT INTO Tables(DocumentName,DocumentVersion,Title,SourcePath,Anchor,Markdown,PlainText)
                    VALUES($name,$version,$title,$path,$anchor,$markdown,$plain)
                    ON CONFLICT(DocumentName,DocumentVersion,SourcePath,Anchor) DO UPDATE SET Title=excluded.Title,Markdown=excluded.Markdown,PlainText=excluded.PlainText;
                    """;
                table.Parameters.AddWithValue("$name", reference.Name); table.Parameters.AddWithValue("$version", reference.Version); table.Parameters.AddWithValue("$title", string.IsNullOrWhiteSpace(reference.Caption) ? "图片表格" : reference.Caption); table.Parameters.AddWithValue("$path", reference.Path); table.Parameters.AddWithValue("$anchor", reference.Anchor); table.Parameters.AddWithValue("$markdown", markdown); table.Parameters.AddWithValue("$plain", markdown.Replace("|", " ").Replace("\n", " "));
                await table.ExecuteNonQueryAsync(cancellationToken);
            }
            var figure = connection.CreateCommand();
            figure.Transaction = transaction;
            figure.CommandText = "UPDATE Figures SET Latex=$latex,RecognitionConfidence=$confidence,RecognitionStatus=$status WHERE DocumentName=$name AND DocumentVersion=$version AND SourcePath=$path AND Anchor=$anchor";
            figure.Parameters.AddWithValue("$latex", (object?)latex ?? DBNull.Value); figure.Parameters.AddWithValue("$confidence", (object?)confidence ?? DBNull.Value); figure.Parameters.AddWithValue("$status", markdown is not null ? "Compiled" : "Compiled"); figure.Parameters.AddWithValue("$name", reference.Name); figure.Parameters.AddWithValue("$version", reference.Version); figure.Parameters.AddWithValue("$path", reference.Path); figure.Parameters.AddWithValue("$anchor", reference.Anchor);
            await figure.ExecuteNonQueryAsync(cancellationToken);
        }
        var finish = connection.CreateCommand();
        finish.Transaction = transaction;
        finish.CommandText = "UPDATE EvidenceJobs SET State='Completed',Markdown=$markdown,Latex=$latex,Confidence=$confidence,LeaseToken=NULL,LeaseExpiresUtc=NULL,LastError=NULL,UpdatedUtc=$now WHERE ContentHash=$hash";
        finish.Parameters.AddWithValue("$markdown", (object?)markdown ?? DBNull.Value); finish.Parameters.AddWithValue("$latex", (object?)latex ?? DBNull.Value); finish.Parameters.AddWithValue("$confidence", (object?)confidence ?? DBNull.Value); finish.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O")); finish.Parameters.AddWithValue("$hash", contentHash);
        await finish.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task SendEvidenceJobToCodexReviewAsync(string contentHash, string leaseToken, string reason, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "UPDATE EvidenceJobs SET State='NeedsCodexReview',LastError=$error,LeaseToken=NULL,LeaseExpiresUtc=NULL,UpdatedUtc=$now WHERE ContentHash=$hash AND State='Running' AND LeaseToken=$token";
        command.Parameters.AddWithValue("$error", reason); command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O")); command.Parameters.AddWithValue("$hash", contentHash); command.Parameters.AddWithValue("$token", leaseToken);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1) throw new InvalidOperationException("任务未被当前工作者认领或租约已失效。");
    }

    public async Task<int> RequeueInfrastructureFailuresAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "UPDATE EvidenceJobs SET State='Pending',LastError=NULL,UpdatedUtc=$now WHERE State='NeedsCodexReview' AND LastError LIKE '本地 OCR 运行时不存在%'";
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task RequeueEvidenceJobAsync(string contentHash, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "UPDATE EvidenceJobs SET State='Pending',LastError=NULL,LeaseToken=NULL,LeaseExpiresUtc=NULL,UpdatedUtc=$now WHERE ContentHash=$hash AND State='NeedsCodexReview'";
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O")); command.Parameters.AddWithValue("$hash", contentHash);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1) throw new InvalidOperationException("只允许重试待复核任务。");
    }

    /// <summary>Records a visual classification as a non-data diagram. It is deliberately not counted as table/formula evidence.</summary>
    public async Task ClassifyEvidenceJobAsDiagramAsync(string contentHash, string note, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        var figures = connection.CreateCommand();
        figures.Transaction = transaction;
        figures.CommandText = "UPDATE Figures SET FigureKind='Diagram',RecognitionStatus='CodexClassifiedDiagram',Caption=CASE WHEN trim(Caption)='' THEN $note ELSE Caption END WHERE ContentHash=$hash";
        figures.Parameters.AddWithValue("$note", note); figures.Parameters.AddWithValue("$hash", contentHash);
        await figures.ExecuteNonQueryAsync(cancellationToken);
        var job = connection.CreateCommand();
        job.Transaction = transaction;
        job.CommandText = "UPDATE EvidenceJobs SET State='NotApplicableDiagram',LastError=$note,LeaseToken=NULL,LeaseExpiresUtc=NULL,UpdatedUtc=$now WHERE ContentHash=$hash AND State='NeedsCodexReview'";
        job.Parameters.AddWithValue("$note", note); job.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O")); job.Parameters.AddWithValue("$hash", contentHash);
        if (await job.ExecuteNonQueryAsync(cancellationToken) != 1) throw new InvalidOperationException("只允许分类待复核任务。");
        await transaction.CommitAsync(cancellationToken);
    }

    private static string? ResolveEvidenceImagePath(string contentRoot, string sourcePath, string imagePath)
    {
        var decoded = Uri.UnescapeDataString(imagePath.Trim().Split('?', '#')[0]).Replace('/', Path.DirectorySeparatorChar);
        var pagePath = Path.Combine(contentRoot, sourcePath.Replace('/', Path.DirectorySeparatorChar));
        var candidate = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(pagePath)!, decoded));
        var root = Path.EndsInDirectorySeparator(contentRoot) ? contentRoot : contentRoot + Path.DirectorySeparatorChar;
        return candidate.StartsWith(root, StringComparison.OrdinalIgnoreCase) && File.Exists(candidate) ? candidate : null;
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 128, useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>把条号查询归一化为统一的半角句点形态，用于 SQL 层精确/前缀匹配。</summary>
    private static string NormalizeClauseNoForSearch(string value) => string.Concat(value
        .Replace("．", ".", StringComparison.Ordinal)
        .Where(character => !char.IsWhiteSpace(character)))
        .TrimEnd('款');

    // 旧 CHM 条号常含全角句点、半角空格或全角空格；SQL 查询必须与 C# 使用同一归一化口径。
    private const string NormalizedClauseNoSql = "replace(replace(replace(ClauseNo, '．', '.'), ' ', ''), '　', '')";

    public async Task<IReadOnlyList<SearchResult>> SearchAsync(string query, int limit = 30, CancellationToken cancellationToken = default)
        => await SearchAsync(query, limit, null, cancellationToken);

    public async Task<IReadOnlyList<SearchResult>> SearchAsync(
        string query,
        int limit,
        IReadOnlySet<string>? allowedStandardKeys,
        CancellationToken cancellationToken = default,
        SourceRoleFilter? sourceRoleFilter = null)
    {
        query = query.Trim();
        if (string.IsNullOrWhiteSpace(query)) return [];
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        // 来源角色在 SQL 层过滤（Unknown 永不进入允许列表），不允许在 C# 结果返回后补滤。
        var roleIn = (sourceRoleFilter ?? SourceRoleFilter.Default).SqlInClause;
        command.CommandText = $"""
            WITH clause_hits AS (
            SELECT Id, DocumentName, ClauseNo, Body, SourcePath, Anchor,
                CASE WHEN {NormalizedClauseNoSql} = $exactN THEN 100000.0
                     WHEN {NormalizedClauseNoSql} LIKE $prefixN THEN 50000.0
                     ELSE 1200.0 END AS Score,
                'Clause' AS ContentKind,
                1 AS CanUseAsAiEvidence,
                SourceRole
            FROM Clauses
            WHERE SourceRole IN ({roleIn}) AND ({NormalizedClauseNoSql} = $exactN OR {NormalizedClauseNoSql} LIKE $prefixN OR Body LIKE $contains OR DocumentName LIKE $contains)
            ORDER BY Score DESC, length(Body) ASC
            LIMIT $limit
            ),
            page_hits AS (
            SELECT Id, DocumentName, PageKind, PlainText, SourcePath, '',
                350.0 AS Score,
                PageKind AS ContentKind,
                0 AS CanUseAsAiEvidence,
                SourceRole
            FROM Pages
            WHERE SourceRole IN ({roleIn}) AND PageKind <> 'SystemPlaceholder' AND (Title LIKE $contains OR PlainText LIKE $contains OR DocumentName LIKE $contains)
            ORDER BY length(PlainText) ASC
            LIMIT $limit
            ),
            table_hits AS (
            SELECT t.Id, t.DocumentName, '表格：' || t.Title, t.Markdown, t.SourcePath, t.Anchor,
                650.0 AS Score,
                'Table' AS ContentKind,
                1 AS CanUseAsAiEvidence,
                COALESCE(
                    (SELECT c.SourceRole FROM Clauses c WHERE c.SourcePath=t.SourcePath AND c.SourceRole IN ({roleIn}) LIMIT 1),
                    (SELECT p.SourceRole FROM Pages p WHERE p.SourcePath=t.SourcePath AND p.SourceRole IN ({roleIn}) LIMIT 1),
                    'Unknown') AS SourceRole
            FROM Tables t
            WHERE (t.Title LIKE $contains OR t.PlainText LIKE $contains OR t.Markdown LIKE $contains OR t.DocumentName LIKE $contains)
              AND (EXISTS(SELECT 1 FROM Clauses c WHERE c.SourcePath=t.SourcePath AND c.SourceRole IN ({roleIn}))
                OR EXISTS(SELECT 1 FROM Pages p WHERE p.SourcePath=t.SourcePath AND p.SourceRole IN ({roleIn})))
            ORDER BY length(t.Markdown) ASC
            LIMIT $limit
            ),
            figure_hits AS (
            SELECT f.Id, f.DocumentName, '图：' || f.Caption, COALESCE(f.Latex, f.Caption), f.SourcePath, f.Anchor,
                500.0 AS Score,
                'Figure' AS ContentKind,
                CASE WHEN f.Latex IS NOT NULL AND f.RecognitionStatus IN ('Compiled','CodexVerifiedFormula','V2VerifiedFormula') THEN 1 ELSE 0 END AS CanUseAsAiEvidence,
                COALESCE(
                    (SELECT c.SourceRole FROM Clauses c WHERE c.SourcePath=f.SourcePath AND c.SourceRole IN ({roleIn}) LIMIT 1),
                    (SELECT p.SourceRole FROM Pages p WHERE p.SourcePath=f.SourcePath AND p.SourceRole IN ({roleIn}) LIMIT 1),
                    'Unknown') AS SourceRole
            FROM Figures f
            WHERE (f.Caption LIKE $contains OR f.Latex LIKE $contains OR f.DocumentName LIKE $contains)
              AND (EXISTS(SELECT 1 FROM Clauses c WHERE c.SourcePath=f.SourcePath AND c.SourceRole IN ({roleIn}))
                OR EXISTS(SELECT 1 FROM Pages p WHERE p.SourcePath=f.SourcePath AND p.SourceRole IN ({roleIn})))
            ORDER BY length(COALESCE(f.Latex, f.Caption)) ASC
            LIMIT $limit
            )
            SELECT * FROM (
              SELECT * FROM clause_hits
              UNION ALL SELECT * FROM page_hits
              UNION ALL SELECT * FROM table_hits
              UNION ALL SELECT * FROM figure_hits
            )
            ORDER BY Score DESC, ContentKind ASC, length(Body) ASC
            """;
        var normalized = NormalizeClauseNoForSearch(query);
        command.Parameters.AddWithValue("$exactN", normalized);
        command.Parameters.AddWithValue("$prefixN", $"{normalized}%");
        command.Parameters.AddWithValue("$contains", $"%{query}%");
        var rawLimit = allowedStandardKeys is { Count: > 0 }
            ? Math.Clamp(limit * 12, limit, 1200)
            : limit;
        command.Parameters.AddWithValue("$limit", rawLimit);
        var results = new List<SearchResult>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var score = reader.GetDouble(6);
            var reason = score >= 100000 ? "精确条文号" : score >= 50000 ? "条文号前缀" : "全文关键词";
            results.Add(new SearchResult(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5), score, reader.GetString(7), reader.GetInt64(8) != 0, reason, SourceRoles.ParseDbValue(reader.GetString(9))));
        }
        if (allowedStandardKeys is { Count: > 0 })
            results.RemoveAll(result => !allowedStandardKeys.Contains(result.StandardName));
        var understanding = SearchExperienceService.Understand(query);
        return SearchExperienceService.Balance(understanding, results, limit);
    }

    /// <summary>
    /// 精确条文候选查询：在选定规范范围内返回同一规范/条号的全部候选，不做全文 Top-N 截断，
    /// 引用解析优先使用此查询。默认只允许 Normative；显式开关可纳入 Explanation 与修订/历史角色。
    /// </summary>
    public async Task<IReadOnlyList<SearchResult>> GetClauseCandidatesAsync(
        string clauseNo,
        IReadOnlySet<string>? selectedStandardKeys,
        SourceRoleFilter? sourceRoleFilter = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(clauseNo)) return [];
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        var roleIn = (sourceRoleFilter ?? SourceRoleFilter.Default).SqlInClause;
        var scope = AddClauseCandidateScope(command, selectedStandardKeys);
        command.CommandText = $"""
            SELECT Id, DocumentName, ClauseNo, Body, SourcePath, Anchor, SourceRole
            FROM Clauses
            WHERE {NormalizedClauseNoSql} = $clauseNo
              AND SourceRole IN ({roleIn})
              {scope}
            ORDER BY Id;
            """;
        command.Parameters.AddWithValue("$clauseNo", NormalizeClauseNoForSearch(clauseNo));
        var results = new List<SearchResult>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(new SearchResult(
                reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), reader.GetString(5), 100000.0, "Clause", true, "精确条文号",
                SourceRoles.ParseDbValue(reader.GetString(6))));
        }
        return results;
    }

    private static string AddClauseCandidateScope(SqliteCommand command, IReadOnlySet<string>? selectedStandardKeys)
    {
        if (selectedStandardKeys is not { Count: > 0 }) return string.Empty;
        var clauses = new List<string>();
        var index = 0;
        foreach (var standard in selectedStandardKeys.Where(value => !string.IsNullOrWhiteSpace(value)))
        {
            var parameter = $"$scope{index++}";
            var escaped = standard.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
            command.Parameters.AddWithValue(parameter, $"content/{escaped}/%");
            clauses.Add($"SourcePath LIKE {parameter} ESCAPE '\\'");
        }
        return clauses.Count == 0 ? string.Empty : $"AND ({string.Join(" OR ", clauses)})";
    }

    /// <summary>整节严格前缀候选查询：匹配节前缀本身及其直接子条文（如 3.4 或 3.4.x），
    /// 不得命中 3.40、13.4 等；参数化绑定，不拼接用户输入 SQL。</summary>
    public async Task<IReadOnlyList<SearchResult>> GetSectionCandidatesAsync(
        string sectionPrefix,
        IReadOnlySet<string>? selectedStandardKeys,
        SourceRoleFilter? sourceRoleFilter = null,
        CancellationToken cancellationToken = default)
    {
        var section = NormalizeClauseNoForSearch(sectionPrefix);
        if (!IsValidNumberedLocation(section)) return [];
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        var roleIn = (sourceRoleFilter ?? SourceRoleFilter.Default).SqlInClause;
        var scope = AddClauseCandidateScope(command, selectedStandardKeys);
        command.CommandText = $"""
            SELECT Id, DocumentName, ClauseNo, Body, SourcePath, Anchor, SourceRole
            FROM Clauses
            WHERE ({NormalizedClauseNoSql} = $section OR {NormalizedClauseNoSql} LIKE $prefix)
              AND SourceRole IN ({roleIn})
              {scope}
            ORDER BY Id;
            """;
        command.Parameters.AddWithValue("$section", section);
        // 前缀值来自已验证的纯数字点分格式，LIKE 通配符仅由本方法附加，无注入面。
        command.Parameters.AddWithValue("$prefix", $"{section}.%");
        return await ReadClauseCandidatesAsync(command, cancellationToken);
    }

    /// <summary>条文范围候选查询：按期望编号集合逐条精确匹配（参数化 IN 列表），
    /// 只返回所选规范、允许来源角色中的 Clause 候选。</summary>
    public async Task<IReadOnlyList<SearchResult>> GetRangeCandidatesAsync(
        IReadOnlyList<string> clauseNumbers,
        IReadOnlySet<string>? selectedStandardKeys,
        SourceRoleFilter? sourceRoleFilter = null,
        CancellationToken cancellationToken = default)
    {
        if (clauseNumbers is not { Count: > 0 }) return [];
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        var roleIn = (sourceRoleFilter ?? SourceRoleFilter.Default).SqlInClause;
        var scope = AddClauseCandidateScope(command, selectedStandardKeys);
        var placeholders = new List<string>(clauseNumbers.Count);
        for (var index = 0; index < clauseNumbers.Count; index++)
        {
            var parameter = $"$range{index}";
            command.Parameters.AddWithValue(parameter, NormalizeClauseNoForSearch(clauseNumbers[index]));
            placeholders.Add($"{NormalizedClauseNoSql} = {parameter}");
        }
        command.CommandText = $"""
            SELECT Id, DocumentName, ClauseNo, Body, SourcePath, Anchor, SourceRole
            FROM Clauses
            WHERE ({string.Join(" OR ", placeholders)})
              AND SourceRole IN ({roleIn})
              {scope}
            ORDER BY Id;
            """;
        return await ReadClauseCandidatesAsync(command, cancellationToken);
    }

    private static async Task<IReadOnlyList<SearchResult>> ReadClauseCandidatesAsync(
        SqliteCommand command,
        CancellationToken cancellationToken)
    {
        var results = new List<SearchResult>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(new SearchResult(
                reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), reader.GetString(5), 100000.0, "Clause", true, "精确条文号",
                SourceRoles.ParseDbValue(reader.GetString(6))));
        }
        return results;
    }

    /// <summary>校验条号/节前缀为纯数字点分格式，拒绝含 LIKE 通配符或字母等非法输入。</summary>
    private static bool IsValidNumberedLocation(string value) =>
        !string.IsNullOrWhiteSpace(value) &&
        System.Text.RegularExpressions.Regex.IsMatch(
            value,
            @"^\d{1,3}(?:\.\d{1,3}){1,4}$",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public async Task<IReadOnlyList<SearchResult>> SearchForQuestionAsync(string question, int limit = 30, CancellationToken cancellationToken = default)
        => await SearchForQuestionAsync(question, limit, null, cancellationToken);

    public async Task<IReadOnlyList<SearchResult>> SearchForQuestionAsync(
        string question,
        int limit,
        IReadOnlySet<string>? allowedStandardKeys,
        CancellationToken cancellationToken = default,
        bool includeSemanticRerank = true,
        SourceRoleFilter? sourceRoleFilter = null)
    {
        var merged = new Dictionary<string, SearchResult>(StringComparer.Ordinal);
        var exactClause = System.Text.RegularExpressions.Regex.Match(
            question, @"(?<!\d)\d{1,2}(?:\.\d{1,3}){1,4}(?!\d)");
        if (exactClause.Success)
        {
            foreach (var result in await SearchAsync(exactClause.Value, Math.Max(limit, 20), allowedStandardKeys, cancellationToken, sourceRoleFilter))
                merged[$"{result.ContentKind}:{result.Id}"] = result;
        }
        var modelDirectory = SemanticModelLocator.Find();
        if (modelDirectory is not null)
        {
            _semanticSearcher ??= new SemanticIndexSearcher(_databasePath, modelDirectory);
            foreach (var result in await _semanticSearcher
                         .SearchFullTextOnlyAsync(question, Math.Max(limit, 100), allowedStandardKeys, cancellationToken, sourceRoleFilter))
                merged[$"{result.ContentKind}:{result.Id}"] = result;
        }
        if (includeSemanticRerank && modelDirectory is not null)
        {
            try
            {
                var rank = 0;
                foreach (var result in await (_semanticSearcher ??= new SemanticIndexSearcher(_databasePath, modelDirectory))
                             .SearchAsync(question, Math.Max(limit, 100), allowedStandardKeys, cancellationToken, sourceRoleFilter))
                {
                    var key = $"{result.ContentKind}:{result.Id}";
                    var reciprocalRank = 5000.0 / (60 + rank++);
                    merged[key] = merged.TryGetValue(key, out var existing)
                        ? existing with
                        {
                            Score = existing.Score + reciprocalRank,
                            MatchReason = $"{existing.MatchReason} + {result.MatchReason}"
                        }
                        : result with { Score = result.Score + reciprocalRank };
                }
            }
            catch (SqliteException)
            {
                // An old or actively importing library remains usable without semantic search.
            }
        }
        if (merged.Count == 0)
        {
            // A bounded legacy fallback protects incomplete pre-V2/partially rebuilt
            // FTS indexes.  It deliberately limits the former 24-query fan-out to six
            // high-value terms and runs only when the primary FTS route found nothing.
            var fallbackTerms = SearchTermExtractor.Extract(question)
                .Prepend(question)
                .Distinct(StringComparer.Ordinal)
                .Take(6)
                .ToList();
            var fallbackBatches = await Task.WhenAll(fallbackTerms.Select(term =>
                SearchAsync(term, Math.Max(limit, 30), allowedStandardKeys, cancellationToken, sourceRoleFilter)));
            foreach (var result in fallbackBatches.SelectMany(items => items))
                merged[$"{result.ContentKind}:{result.Id}"] = result;
        }
        var ranked = merged.Values.OrderByDescending(item => item.Score).ThenBy(item => item.Body.Length).ToList();
        return SearchExperienceService.Balance(SearchExperienceService.Understand(question), ranked, limit);
    }

    public async Task<SearchExperience> SearchWithExperienceAsync(
        string question,
        string? previousQuestion = null,
        int candidateLimit = 150,
        CancellationToken cancellationToken = default)
        => await SearchWithExperienceAsync(question, previousQuestion, candidateLimit, null, cancellationToken);

    public async Task<SearchExperience> SearchWithExperienceAsync(
        string question,
        string? previousQuestion,
        int candidateLimit,
        IReadOnlySet<string>? allowedStandardKeys,
        CancellationToken cancellationToken = default,
        SourceRoleFilter? sourceRoleFilter = null)
    {
        return await SearchWithExperienceCoreAsync(question, previousQuestion, candidateLimit, allowedStandardKeys, cancellationToken, includeSemanticRerank: true, sourceRoleFilter);
    }

    public async Task<SearchExperience> SearchWithExperienceFastAsync(
        string question,
        string? previousQuestion,
        int candidateLimit,
        IReadOnlySet<string>? allowedStandardKeys,
        CancellationToken cancellationToken = default,
        SourceRoleFilter? sourceRoleFilter = null)
        => await SearchWithExperienceCoreAsync(question, previousQuestion, candidateLimit, allowedStandardKeys, cancellationToken, includeSemanticRerank: false, sourceRoleFilter);

    private async Task<SearchExperience> SearchWithExperienceCoreAsync(
        string question,
        string? previousQuestion,
        int candidateLimit,
        IReadOnlySet<string>? allowedStandardKeys,
        CancellationToken cancellationToken,
        bool includeSemanticRerank,
        SourceRoleFilter? sourceRoleFilter = null)
    {
        var understanding = SearchExperienceService.Understand(question, previousQuestion);
        var candidates = await SearchForQuestionAsync(
            understanding.EffectiveQuestion,
            candidateLimit,
            allowedStandardKeys,
            cancellationToken,
            includeSemanticRerank,
            sourceRoleFilter);
        var references = candidates.SelectMany(item => SearchExperienceService.ExtractClauseReferences(item.Body))
            .Distinct(StringComparer.Ordinal).Take(12).ToList();
        var linked = new List<SearchResult>();
        var linkedBatches = await Task.WhenAll(references.Select(async reference => new
        {
            Reference = reference,
            Results = await SearchAsync(reference, 3, allowedStandardKeys, cancellationToken, sourceRoleFilter)
        }));
        foreach (var batch in linkedBatches)
        {
            foreach (var result in batch.Results)
            {
                if (string.Equals(result.ClauseNo, batch.Reference, StringComparison.Ordinal) &&
                    !candidates.Any(candidate => candidate.ContentKind == result.ContentKind && candidate.Id == result.Id) &&
                    !linked.Any(candidate => candidate.ContentKind == result.ContentKind && candidate.Id == result.Id))
                    linked.Add(result with { MatchReason = "关联条文" });
            }
        }
        return SearchExperienceService.Organize(understanding, candidates, linked);
    }

    public async Task<IReadOnlyList<StandardDocument>> GetStandardDocumentsAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT SourcePath, 'Clause', COUNT(*) FROM Clauses GROUP BY SourcePath
            UNION ALL
            SELECT SourcePath, 'Page', 1 FROM Pages
            UNION ALL
            SELECT SourcePath, 'Table', COUNT(*) FROM Tables GROUP BY SourcePath
            UNION ALL
            SELECT SourcePath, 'Formula', COUNT(*) FROM Figures
              WHERE Latex IS NOT NULL AND length(trim(Latex)) > 0 GROUP BY SourcePath;
            """;
        var rows = new List<(string Path, string Kind, int Count)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            rows.Add((reader.GetString(0), reader.GetString(1), reader.GetInt32(2)));

        return rows.GroupBy(row => StandardIdentity.KeyFromSourcePath(row.Path), StringComparer.Ordinal)
            .Select(group =>
            {
                var paths = group.Select(item => item.Path).Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(path => path, NaturalPathComparer.Instance).ToList();
                return new StandardDocument(
                    group.Key,
                    group.Key,
                    paths.Count,
                    group.Where(item => item.Kind == "Clause").Sum(item => item.Count),
                    group.Where(item => item.Kind == "Table").Sum(item => item.Count),
                    group.Where(item => item.Kind == "Formula").Sum(item => item.Count),
                    paths.FirstOrDefault() ?? string.Empty);
            })
            .OrderBy(item => item.Name, StringComparer.Ordinal)
            .ToList();
    }

    public async Task<IReadOnlyList<ReadingPage>> GetStandardPagesAsync(
        string standardKey,
        CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT SourcePath, MAX(Title) FROM (
              SELECT SourcePath, ClauseNo AS Title FROM Clauses
              UNION ALL
              SELECT SourcePath, Title FROM Pages
              UNION ALL
              SELECT SourcePath, Title FROM Tables
              UNION ALL
              SELECT SourcePath, Caption AS Title FROM Figures
            )
            GROUP BY SourcePath;
            """;
        var pages = new List<(string Path, string Title)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var path = reader.GetString(0).Replace('\\', '/').TrimStart('/');
            if (!string.Equals(StandardIdentity.KeyFromSourcePath(path), standardKey, StringComparison.Ordinal))
                continue;
            pages.Add((path, reader.IsDBNull(1) ? string.Empty : reader.GetString(1)));
        }
        pages.Sort((left, right) => NaturalPathComparer.Instance.Compare(left.Path, right.Path));
        return pages.Select((page, index) =>
                new ReadingPage(page.Path, page.Title, standardKey, index + 1, pages.Count))
            .ToList();
    }

    public async Task<IReadOnlyList<StandardChapter>> GetStandardOutlineAsync(
        string standardKey,
        CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id,SourcePath,ClauseNo,Anchor
            FROM Clauses
            ORDER BY Id;
            """;
        var clauses = new List<(long Id, string Path, string ClauseNo, string Anchor, string Root)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var path = reader.GetString(1).Replace('\\', '/').TrimStart('/');
            if (!string.Equals(StandardIdentity.KeyFromSourcePath(path), standardKey, StringComparison.Ordinal))
                continue;
            var clauseNo = reader.GetString(2);
            clauses.Add((reader.GetInt64(0), path, clauseNo, reader.GetString(3), GetChapterRoot(clauseNo)));
        }
        if (clauses.Count == 0) return [];

        var pathOrder = clauses.Select(item => item.Path).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(path => path, NaturalPathComparer.Instance)
            .Select((path, index) => (path, index))
            .ToDictionary(item => item.path, item => item.index, StringComparer.OrdinalIgnoreCase);
        var pageTitles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in pathOrder.Keys)
        {
            var localPath = Path.GetFullPath(Path.Combine(
                Path.GetDirectoryName(_databasePath)!,
                path.Replace('/', Path.DirectorySeparatorChar)));
            if (!File.Exists(localPath)) continue;
            try
            {
                var html = await File.ReadAllTextAsync(localPath, System.Text.Encoding.UTF8, cancellationToken);
                var document = new HtmlDocument();
                document.LoadHtml(html);
                var title = HtmlEntity.DeEntitize(
                    document.DocumentNode.SelectSingleNode("//title")?.InnerText ?? string.Empty).Trim();
                if (!string.IsNullOrWhiteSpace(title)) pageTitles[path] = title;
            }
            catch (IOException)
            {
                // A missing title must not make the whole standard unavailable.
            }
        }

        return clauses.GroupBy(item => item.Root, StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var ordered = group.OrderBy(item => pathOrder[item.Path]).ThenBy(item => item.Id).ToList();
                var root = group.Key;
                var title = BuildChapterTitle(
                    root,
                    ordered.Select(item => pageTitles.GetValueOrDefault(item.Path, string.Empty)));
                var range = ordered.Count == 1
                    ? ordered[0].ClauseNo
                    : $"{ordered[0].ClauseNo}–{ordered[^1].ClauseNo}";
                return new StandardChapter(root, title, range, ordered[0].Path, ordered[0].Anchor, ordered.Count);
            })
            .OrderBy(chapter => pathOrder[chapter.FirstSourcePath])
            .ToList();
    }

    private static string BuildChapterTitle(string root, IEnumerable<string> pageTitles)
    {
        if (root == "OTHER") return "其他条文";
        var prefix = char.IsLetter(root[0])
            ? $"附录 {root.ToUpperInvariant()}"
            : $"第 {root} 章";
        var escapedRoot = System.Text.RegularExpressions.Regex.Escape(root);
        var pattern = char.IsLetter(root[0])
            ? $@"^(?:附录\s*)?{escapedRoot}\s*(?:[：:]\s*|\s+)(?<name>.+)$"
            : $@"^(?:第\s*)?{escapedRoot}\s*(?:章\s*)?(?:[：:]\s*|\s+)(?<name>.+)$";
        foreach (var candidate in pageTitles
                     .Where(value => !string.IsNullOrWhiteSpace(value))
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var normalized = System.Text.RegularExpressions.Regex.Replace(
                candidate.Replace('　', ' '),
                @"\s+",
                " ").Trim();
            var match = System.Text.RegularExpressions.Regex.Match(
                normalized,
                pattern,
                System.Text.RegularExpressions.RegexOptions.IgnoreCase |
                System.Text.RegularExpressions.RegexOptions.CultureInvariant);
            if (!match.Success) continue;
            var name = match.Groups["name"].Value.Trim();
            if (!string.IsNullOrWhiteSpace(name)) return $"{prefix}　{name}";
        }
        return prefix;
    }

    public async Task<IReadOnlyList<ReadingPage>> GetReadingWindowAsync(
        string sourcePath,
        int pagesBefore = 3,
        int pagesAfter = 5,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourcePath)) return [];
        var normalizedSource = sourcePath.Replace('\\', '/').TrimStart('/');
        var standard = StandardIdentity.KeyFromSourcePath(normalizedSource);

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT SourcePath, MAX(Title) FROM (
              SELECT SourcePath, ClauseNo AS Title FROM Clauses
              UNION ALL
              SELECT SourcePath, Title FROM Pages
              UNION ALL
              SELECT SourcePath, Title FROM Tables
              UNION ALL
              SELECT SourcePath, Caption AS Title FROM Figures
            )
            GROUP BY SourcePath;
            """;
        var all = new List<(string Path, string Title)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var path = reader.GetString(0).Replace('\\', '/').TrimStart('/');
            if (string.Equals(StandardIdentity.KeyFromSourcePath(path), standard, StringComparison.Ordinal))
                all.Add((path, reader.IsDBNull(1) ? string.Empty : reader.GetString(1)));
        }
        all.Sort((left, right) => NaturalPathComparer.Instance.Compare(left.Path, right.Path));
        if (all.Count == 0) return [];

        var current = all.FindIndex(item => string.Equals(item.Path, normalizedSource, StringComparison.OrdinalIgnoreCase));
        if (current < 0) current = 0;
        var start = Math.Max(0, current - Math.Max(0, pagesBefore));
        var end = Math.Min(all.Count - 1, current + Math.Max(0, pagesAfter));
        return all.Skip(start).Take(end - start + 1)
            .Select((item, offset) => new ReadingPage(item.Path, item.Title, standard, start + offset + 1, all.Count))
            .ToList();
    }

    public async Task<IReadOnlyList<SearchResult>> GetSourceClauseContextAsync(
        string sourcePath,
        int limit = 12,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || limit <= 0) return [];
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id,DocumentName,ClauseNo,Body,SourcePath,Anchor,SourceRole
            FROM Clauses
            WHERE SourcePath=$source
            ORDER BY Id
            LIMIT $limit
            """;
        command.Parameters.AddWithValue("$source", sourcePath.Replace('\\', '/').TrimStart('/'));
        command.Parameters.AddWithValue("$limit", limit);
        var results = new List<SearchResult>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(new(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                900,
                "Clause",
                true,
                "表格/公式同页适用条文",
                SourceRoles.ParseDbValue(reader.GetString(6))));
        }
        return results;
    }

    private static string GetChapterRoot(string clauseNo)
    {
        var normalized = clauseNo.Trim().Replace('．', '.').Replace('。', '.');
        var match = System.Text.RegularExpressions.Regex.Match(
            normalized, @"^(?<root>\d{1,3}|[A-Za-z])(?:\.|$)");
        return match.Success ? match.Groups["root"].Value.ToUpperInvariant() : "OTHER";
    }

    public async Task<(int Pages, int Clauses)> GetStatisticsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
              (SELECT COUNT(*) FROM (
                SELECT SourcePath FROM Clauses
                UNION SELECT SourcePath FROM Pages
                UNION SELECT SourcePath FROM Tables
                UNION SELECT SourcePath FROM Figures
              )),
              (SELECT COUNT(*) FROM Clauses);
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? (reader.GetInt32(0), reader.GetInt32(1)) : (0, 0);
    }

    /// <summary>Authoritative persisted totals, safe to use after a resumed import.</summary>
    public async Task<LibraryImportStatistics> GetImportStatisticsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
              (SELECT COUNT(*) FROM Pages) + (SELECT COUNT(DISTINCT SourcePath) FROM Clauses),
              (SELECT COUNT(*) FROM Clauses),
              (SELECT COUNT(*) FROM Pages WHERE PageKind='NeedsParserRule'),
              (SELECT COUNT(*) FROM Tables),
              (SELECT COUNT(*) FROM Figures);
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new LibraryImportStatistics(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4));
    }

    /// <summary>Fans verified V2 image evidence out to every exact page anchor.</summary>
    public async Task PublishVerifiedEvidenceAsync(
        IReadOnlyList<V2VerifiedEvidence> evidence,
        bool replaceAllFormulaEvidence = true,
        CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        if (replaceAllFormulaEvidence)
        {
            var clearFormulaEvidence = connection.CreateCommand();
            clearFormulaEvidence.Transaction = transaction;
            clearFormulaEvidence.CommandText = "UPDATE Figures SET Latex=NULL,RecognitionConfidence=NULL,RecognitionStatus='V2FormulaNeedsReview' WHERE RecognitionStatus='V2VerifiedFormula'";
            await clearFormulaEvidence.ExecuteNonQueryAsync(cancellationToken);
        }
        foreach (var artifact in evidence)
        {
            foreach (var reference in artifact.References)
            {
                var parts = reference.DocumentId.Split('|', 2);
                var name = parts[0];
                var version = parts.Length > 1 ? parts[1] : string.Empty;
                if (artifact.Kind == EvidenceKindV2.Table && artifact.Markdown is not null)
                {
                    var table = connection.CreateCommand();
                    table.Transaction = transaction;
                    table.CommandText = "INSERT INTO Tables(DocumentName,DocumentVersion,Title,SourcePath,Anchor,Markdown,PlainText) VALUES($name,$version,$title,$path,$anchor,$markdown,$plain) ON CONFLICT(DocumentName,DocumentVersion,SourcePath,Anchor) DO UPDATE SET Title=excluded.Title,Markdown=excluded.Markdown,PlainText=excluded.PlainText";
                    table.Parameters.AddWithValue("$name", name); table.Parameters.AddWithValue("$version", version); table.Parameters.AddWithValue("$title", string.IsNullOrWhiteSpace(reference.Caption) ? "Verified image table" : reference.Caption); table.Parameters.AddWithValue("$path", reference.SourcePath); table.Parameters.AddWithValue("$anchor", reference.Anchor); table.Parameters.AddWithValue("$markdown", artifact.Markdown); table.Parameters.AddWithValue("$plain", artifact.Markdown.Replace("|", " ").Replace("\n", " "));
                    await table.ExecuteNonQueryAsync(cancellationToken);
                }
                else if (artifact.Kind == EvidenceKindV2.Formula && artifact.Latex is not null)
                {
                    var figure = connection.CreateCommand();
                    figure.Transaction = transaction;
                    figure.CommandText = "UPDATE Figures SET Latex=$latex,RecognitionConfidence=1.0,RecognitionStatus='V2VerifiedFormula' WHERE DocumentName=$name AND DocumentVersion=$version AND SourcePath=$path AND Anchor=$anchor";
                    figure.Parameters.AddWithValue("$latex", artifact.Latex); figure.Parameters.AddWithValue("$name", name); figure.Parameters.AddWithValue("$version", version); figure.Parameters.AddWithValue("$path", reference.SourcePath); figure.Parameters.AddWithValue("$anchor", reference.Anchor);
                    await figure.ExecuteNonQueryAsync(cancellationToken);
                }
            }
        }
        await transaction.CommitAsync(cancellationToken);
    }
}

public sealed record LibraryImportStatistics(int PagesProcessed, int Clauses, int PagesNeedingReview, int Tables, int Figures);
public sealed record LibraryPageRef(string DocumentName, string DocumentVersion, string SourcePath);

internal static class SearchTermExtractor
{
    private static readonly string[] DomainTerms =
    [
        "梁", "柱", "板", "墙", "基础", "箍筋", "纵筋", "锚固", "搭接", "抗震", "构造",
        "配筋", "节点", "保护层", "间距", "钢筋", "混凝土", "荷载", "标准值", "组合值",
        "频遇值", "准永久", "承载力", "挠度", "裂缝", "钢结构", "砌体", "地基", "楼面", "屋面"
    ];

    public static IReadOnlyList<string> Extract(string value)
    {
        var terms = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(value)) return [];
        foreach (System.Text.RegularExpressions.Match match in
                 System.Text.RegularExpressions.Regex.Matches(value, @"(?<!\d)\d{1,2}(?:\.\d{1,3}){1,4}(?!\d)"))
            terms.Add(match.Value);
        foreach (var term in DomainTerms.Where(value.Contains)) terms.Add(term);
        foreach (var run in value.Split([' ', '，', '。', '、', '？', '?', '；', ';', '：', ':', '的'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (run.Length is >= 2 and <= 24) terms.Add(run);
            for (var index = 0; index < run.Length - 1; index++) terms.Add(run.Substring(index, 2));
            for (var index = 0; index < run.Length - 2; index++) terms.Add(run.Substring(index, 3));
        }
        return terms.OrderByDescending(term => DomainTerms.Contains(term) ? 100 : term.Length).Take(24).ToList();
    }
}
