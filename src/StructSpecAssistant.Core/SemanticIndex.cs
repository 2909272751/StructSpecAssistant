using Microsoft.Data.Sqlite;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace StructSpecAssistant.Core;

public static class SemanticModelLocator
{
    public static string? Find(string? explicitDirectory = null)
    {
        var candidates = new List<string?>
        {
            explicitDirectory,
            Environment.GetEnvironmentVariable("STRUCTSPEC_EMBEDDING_MODEL"),
            Path.Combine(AppContext.BaseDirectory, "semantic-model")
        };
        var cursor = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; cursor is not null && depth < 8; depth++, cursor = cursor.Parent)
            candidates.Add(Path.Combine(cursor.FullName, ".tools", "models", "bge-small-zh-v1.5-onnx"));
        return candidates.Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => Path.GetFullPath(path!))
            .FirstOrDefault(path => File.Exists(Path.Combine(path, "model.onnx")) &&
                                    File.Exists(Path.Combine(path, "vocab.txt")));
    }
}

public sealed class SemanticIndexBuilder
{
    private const string EmbeddingInputVersion = "bge-small-zh-v1.5-document-preview-v1";
    private readonly string _databasePath;
    private readonly string _modelDirectory;

    public SemanticIndexBuilder(string databasePath, string modelDirectory)
    {
        _databasePath = databasePath;
        _modelDirectory = modelDirectory;
    }

    public static async Task<bool> IsReadyAsync(
        string databasePath, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(databasePath)) return false;
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadOnly
        }.ToString());
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*) FROM sqlite_master
            WHERE type='table' AND name='SemanticIndexMetadata';
            """;
        if (Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) == 0) return false;
        command.CommandText = """
            SELECT COUNT(*) FROM SemanticIndexMetadata
            WHERE Key='model-id' AND Value=$model;
            """;
        command.Parameters.AddWithValue("$model", LocalEmbeddingEngine.DefaultModelId);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) == 1;
    }

    public async Task<(int Total, int Embedded, int Reused, int Removed)> BuildAsync(
        IProgress<SemanticIndexProgress>? progress = null,
        CancellationToken cancellationToken = default,
        int maxNewDocuments = int.MaxValue)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWrite
        }.ToString());
        await connection.OpenAsync(cancellationToken);
        await EnsureSchemaAsync(connection, cancellationToken);
        // Resumable slices must not reload and walk the entire corpus merely to
        // find a few missing vectors. Once SemanticDocuments exists, claim the
        // next unprocessed rows directly in SQLite. A full source/hash/stale scan
        // remains reserved for the final unbounded pass.
        if (maxNewDocuments != int.MaxValue && await HasSemanticDocumentsAsync(connection, cancellationToken))
            return await BuildPendingSliceAsync(connection, progress, cancellationToken, maxNewDocuments);
        var sources = await LoadSourcesAsync(connection, cancellationToken);
        await EnsureSearchDocumentsAsync(connection, sources, cancellationToken);
        progress?.Report(new("准备", 0, sources.Count,
            $"发现 {sources.Count} 个可发布证据片段；工作集 {Environment.WorkingSet / 1024 / 1024} MB"));

        using var engine = new LocalEmbeddingEngine(_modelDirectory);
        progress?.Report(new("模型", 0, sources.Count,
            $"本地模型已加载；工作集 {Environment.WorkingSet / 1024 / 1024} MB"));
        var retainedKeys = new HashSet<string>(StringComparer.Ordinal);
        var existingDocuments = await LoadExistingAsync(connection, cancellationToken);
        var embedded = 0;
        var reused = 0;
        // BGE runs in bounded single-item micro-batches inside LocalEmbeddingEngine.
        // This outer batch controls transaction/checkpoint granularity only.
        const int batchSize = 64;
        var stoppedAtCheckpoint = false;
        for (var batchStart = 0; batchStart < sources.Count; batchStart += batchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pending = new List<PendingDocument>();
            foreach (var source in sources.Skip(batchStart).Take(batchSize))
            {
                var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                    $"{LocalEmbeddingEngine.DefaultModelId}\n{EmbeddingInputVersion}\n{source.Label}\n{source.Body}"))).ToLowerInvariant();
                existingDocuments.TryGetValue(source.StableKey, out var existing);
                if (existing is { IsSkipped: true } ||
                    existing is { } cached && cached.ContentHash == hash && cached.HasEmbedding)
                {
                    retainedKeys.Add(source.StableKey);
                    reused++;
                }
                else
                {
                    pending.Add(new(source, hash));
                }
            }
            if (pending.Count > 0)
            {
                if (embedded >= maxNewDocuments)
                {
                    stoppedAtCheckpoint = true;
                    break;
                }
                if (pending.Count > maxNewDocuments - embedded)
                    pending = pending.Take(maxNewDocuments - embedded).ToList();
                // Keep native ONNX allocations and SQLite statements bounded even
                // inside a resumable 64-document process slice.
                foreach (var microBatch in pending.Chunk(8))
                {
                    var documents = microBatch.ToList();
                    try
                    {
                        var vectors = engine.EmbedDocuments(documents.Select(item =>
                            PrepareEmbeddingText(item.Source)).ToList());
                        var ids = await UpsertBatchAsync(connection, documents, vectors, cancellationToken);
                        foreach (var key in ids) retainedKeys.Add(key);
                        embedded += documents.Count;
                    }
                    catch (OutOfMemoryException exception)
                    {
                        foreach (var document in documents)
                            await MarkSkippedAsync(connection, document, exception.Message, cancellationToken);
                        reused += documents.Count;
                        progress?.Report(new("跳过", embedded + reused, sources.Count,
                            $"{documents.Count} 条因内存异常进入异常队列"));
                    }
                    GC.Collect(1, GCCollectionMode.Forced, blocking: false, compacting: false);
                }
            }
            var completed = Math.Min(sources.Count, batchStart + batchSize);
            progress?.Report(new("向量化", completed, sources.Count,
                $"新增/更新 {embedded}，复用 {reused}"));
            if (embedded >= maxNewDocuments && maxNewDocuments != int.MaxValue)
            {
                stoppedAtCheckpoint = true;
                break;
            }
        }

        if (stoppedAtCheckpoint)
        {
            progress?.Report(new("检查点", Math.Min(sources.Count, embedded + reused), sources.Count,
                $"本次安全写入 {embedded} 条；下次可从现有索引续建"));
            return (sources.Count, embedded, reused, 0);
        }
        var removed = await RemoveStaleAsync(connection, retainedKeys, cancellationToken);
        await SetMetadataAsync(connection, sources.Count, cancellationToken);
        progress?.Report(new("完成", sources.Count, sources.Count,
            $"总计 {sources.Count}，更新 {embedded}，复用 {reused}，移除 {removed}"));
        return (sources.Count, embedded, reused, removed);
    }

    /// <summary>
    /// Retries exactly one previously isolated document.  This operation is intended
    /// to be invoked by a fresh short-lived process, so an ONNX native allocation
    /// fault cannot poison the next retry.  A successful retry removes the skip;
    /// a failed one remains explicitly FTS-only with its new diagnostic reason.
    /// </summary>
    public async Task<SemanticRetryResult> RetryNextSkippedAsync(
        CancellationToken cancellationToken = default)
    {
        // Model allocation must happen before touching SQLite/JSON allocations.
        // This mirrors the proven --embedding-smoke order on this ONNX runtime.
        using var engine = new LocalEmbeddingEngine(_modelDirectory);
        PendingDocument? document;
        // Keep the selection connection's SQLite page cache out of the ONNX
        // inference peak.  The smoke route proves model -> short read ->
        // inference is viable on this machine; retaining a write connection
        // was enough to make the recovery route fail before inference.
        await using (var selectionConnection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadOnly
        }.ToString()))
        {
            await selectionConnection.OpenAsync(cancellationToken);
            document = await LoadNextSkippedDocumentAsync(selectionConnection, cancellationToken);
        }
        if (document is null) return new(false, false, null, "no skipped document");
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        float[] pooled;
        try
        {
            var vectors = new List<float[]>();
            foreach (var text in PrepareRecoveryTexts(document.Source))
                vectors.Add(engine.EmbedDocument(text));
            pooled = AverageNormalized(vectors);
            engine.Dispose();
        }
        catch (Exception exception) when (exception is OutOfMemoryException or InvalidDataException)
        {
            engine.Dispose();
            var reason = $"fresh-process inference failed: {exception.Message}";
            await using var writeConnection = await OpenRecoveryWriteConnectionAsync(cancellationToken);
            await MarkSkippedAsync(writeConnection, document, reason, cancellationToken);
            await RecordRecoveryAttemptAsync(writeConnection, document.Source.StableKey, false, reason, cancellationToken);
            return new(true, false, document.Source.StableKey, reason);
        }

        try
        {
            await using var writeConnection = await OpenRecoveryWriteConnectionAsync(cancellationToken);
            await UpsertBatchAsync(writeConnection, [document], [pooled], cancellationToken);
            await DeleteSkipAsync(writeConnection, document.Source.StableKey, cancellationToken);
            await RecordRecoveryAttemptAsync(writeConnection, document.Source.StableKey, true, "fresh process recovered", cancellationToken);
            return new(true, true, document.Source.StableKey, "recovered");
        }
        catch (Exception exception) when (exception is OutOfMemoryException or InvalidDataException)
        {
            var reason = $"fresh-process write failed: {exception.Message}";
            await using var writeConnection = await OpenRecoveryWriteConnectionAsync(cancellationToken);
            await MarkSkippedAsync(writeConnection, document, reason, cancellationToken);
            await RecordRecoveryAttemptAsync(writeConnection, document.Source.StableKey, false, reason, cancellationToken);
            return new(true, false, document.Source.StableKey, reason);
        }
    }

    private async Task<SqliteConnection> OpenRecoveryWriteConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWrite
        }.ToString());
        await connection.OpenAsync(cancellationToken);
        await EnsureSchemaAsync(connection, cancellationToken);
        return connection;
    }

    /// <summary>
    /// Exports one retry payload without loading the ONNX model.  The caller is
    /// expected to hand this payload to a separate, model-only child process.
    /// </summary>
    public async Task<SemanticRetryPayload?> ExportNextRetryPayloadAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWrite
        }.ToString());
        await connection.OpenAsync(cancellationToken);
        await EnsureSchemaAsync(connection, cancellationToken);
        var document = await LoadNextSkippedDocumentAsync(connection, cancellationToken);
        return document is null
            ? null
            : new SemanticRetryPayload(document.Source.StableKey, document.ContentHash, PrepareRecoveryTexts(document.Source));
    }

    /// <summary>Embeds an exported payload without opening SQLite.</summary>
    public float[] EmbedRecoveryPayload(SemanticRetryPayload payload)
    {
        using var engine = new LocalEmbeddingEngine(_modelDirectory);
        var vectors = payload.Texts.Select(engine.EmbedDocument).ToList();
        return AverageNormalized(vectors);
    }

    public async Task CommitRecoveryPayloadAsync(SemanticRetryPayload payload, byte[] vectorBytes,
        CancellationToken cancellationToken = default)
    {
        if (vectorBytes.Length != LocalEmbeddingEngine.Dimensions * sizeof(float))
            throw new InvalidDataException("Recovery vector byte length is invalid.");
        await using var connection = await OpenRecoveryWriteConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO SemanticEmbeddings(StableKey,ContentHash,ModelId,Embedding,UpdatedUtc)
            VALUES($key,$hash,$model,$embedding,$now)
            ON CONFLICT(StableKey) DO UPDATE SET ContentHash=excluded.ContentHash,ModelId=excluded.ModelId,
              Embedding=excluded.Embedding,UpdatedUtc=excluded.UpdatedUtc;
            DELETE FROM SemanticEmbeddingSkips WHERE StableKey=$key AND ModelId=$model;
            """;
        command.Parameters.AddWithValue("$key", payload.StableKey);
        command.Parameters.AddWithValue("$hash", payload.ContentHash);
        command.Parameters.AddWithValue("$model", LocalEmbeddingEngine.DefaultModelId);
        command.Parameters.AddWithValue("$embedding", vectorBytes);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
        await RecordRecoveryAttemptAsync(connection, payload.StableKey, true, "three-process recovery", cancellationToken);
    }

    public async Task CommitRecoveryVectorByKeyAsync(string stableKey, byte[] vectorBytes,
        CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadOnly
        }.ToString());
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT ContentHash,Body FROM SemanticDocuments WHERE StableKey=$key";
        command.Parameters.AddWithValue("$key", stableKey);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException("Recovery document was not found.");
        var payload = new SemanticRetryPayload(stableKey, reader.GetString(0),
            [reader.GetString(1)[..Math.Min(240, reader.GetString(1).Length)]]);
        await reader.DisposeAsync();
        await CommitRecoveryPayloadAsync(payload, vectorBytes, cancellationToken);
    }

    public async Task MarkRecoveryPayloadFailedAsync(SemanticRetryPayload payload, string reason,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenRecoveryWriteConnectionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE SemanticEmbeddingSkips SET ContentHash=$hash,ModelId=$model,Reason=$reason,UpdatedUtc=$now
            WHERE StableKey=$key;
            """;
        command.Parameters.AddWithValue("$key", payload.StableKey);
        command.Parameters.AddWithValue("$hash", payload.ContentHash);
        command.Parameters.AddWithValue("$model", LocalEmbeddingEngine.DefaultModelId);
        command.Parameters.AddWithValue("$reason", reason);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
        await RecordRecoveryAttemptAsync(connection, payload.StableKey, false, reason, cancellationToken);
    }

    internal static async Task EnsureSchemaAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS SemanticDocuments (
                Id INTEGER PRIMARY KEY,
                StableKey TEXT NOT NULL UNIQUE,
                SourceKind TEXT NOT NULL,
                SourceId INTEGER NOT NULL,
                DocumentName TEXT NOT NULL,
                Label TEXT NOT NULL,
                Body TEXT NOT NULL,
                SourcePath TEXT NOT NULL,
                Anchor TEXT NOT NULL,
                ContentHash TEXT NOT NULL,
                ModelId TEXT NOT NULL,
                Embedding BLOB NOT NULL,
                UpdatedUtc TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_SemanticDocuments_Source
                ON SemanticDocuments(SourceKind, SourceId);
            CREATE TABLE IF NOT EXISTS SemanticEmbeddings (
                StableKey TEXT NOT NULL PRIMARY KEY,
                ContentHash TEXT NOT NULL,
                ModelId TEXT NOT NULL,
                Embedding BLOB NOT NULL,
                UpdatedUtc TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_SemanticEmbeddings_Model
                ON SemanticEmbeddings(ModelId);
            CREATE TABLE IF NOT EXISTS SemanticEmbeddingSkips (
                StableKey TEXT NOT NULL PRIMARY KEY,
                ContentHash TEXT NOT NULL,
                ModelId TEXT NOT NULL,
                Reason TEXT NOT NULL,
                UpdatedUtc TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS SemanticEmbeddingRecoveryAttempts (
                StableKey TEXT NOT NULL PRIMARY KEY,
                Attempts INTEGER NOT NULL,
                LastSucceeded INTEGER NOT NULL,
                LastReason TEXT NOT NULL,
                UpdatedUtc TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS SemanticIndexMetadata (
                Key TEXT PRIMARY KEY,
                Value TEXT NOT NULL
            );
            CREATE VIRTUAL TABLE IF NOT EXISTS SemanticDocumentsFts USING fts5(
                Label, Body, DocumentName, tokenize='trigram'
            );
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<(int Total, int Embedded, int Reused, int Removed)> BuildPendingSliceAsync(
        SqliteConnection connection,
        IProgress<SemanticIndexProgress>? progress,
        CancellationToken cancellationToken,
        int maxNewDocuments)
    {
        var total = await CountSemanticDocumentsAsync(connection, cancellationToken);
        var pending = await LoadPendingDocumentsAsync(connection, Math.Clamp(maxNewDocuments, 1, 64), cancellationToken);
        var terminalBefore = await CountTerminalDocumentsAsync(connection, cancellationToken);
        if (pending.Count == 0)
        {
            await SetMetadataAsync(connection, total, cancellationToken);
            progress?.Report(new("完成", total, total, "所有文档均已向量化或已隔离"));
            return (total, 0, total, 0);
        }
        progress?.Report(new("领取", terminalBefore, total, $"SQL 直接领取 {pending.Count} 条待处理文档"));
        using var engine = new LocalEmbeddingEngine(_modelDirectory);
        var embedded = 0;
        var skipped = 0;
        foreach (var microBatch in pending.Chunk(4))
        {
            var documents = microBatch.ToList();
            try
            {
                var vectors = engine.EmbedDocuments(documents.Select(item => PrepareEmbeddingText(item.Source)).ToList());
                await UpsertBatchAsync(connection, documents, vectors, cancellationToken);
                embedded += documents.Count;
            }
            catch (OutOfMemoryException exception)
            {
                // Preserve quality first: a native allocation failure in a
                // micro-batch does not prove every member is bad. Retry each
                // document with the identical model/text settings before it is
                // isolated. Only a single-document failure becomes a skip.
                if (documents.Count > 1)
                {
                    foreach (var document in documents)
                    {
                        try
                        {
                            var vector = engine.EmbedDocuments([PrepareEmbeddingText(document.Source)]);
                            await UpsertBatchAsync(connection, [document], vector, cancellationToken);
                            embedded++;
                        }
                        catch (OutOfMemoryException singleException)
                        {
                            await MarkSkippedAsync(connection, document, singleException.Message, cancellationToken);
                            skipped++;
                        }
                    }
                }
                else
                {
                    await MarkSkippedAsync(connection, documents[0], exception.Message, cancellationToken);
                    skipped++;
                }
            }
            GC.Collect(1, GCCollectionMode.Forced, blocking: false, compacting: false);
        }
        progress?.Report(new("检查点", Math.Min(total, terminalBefore + embedded + skipped), total,
            $"SQL 切片写入 {embedded} 条，隔离 {skipped} 条"));
        return (total, embedded, terminalBefore, 0);
    }

    private static async Task<bool> HasSemanticDocumentsAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM SemanticDocuments LIMIT 1)";
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) == 1;
    }

    private static async Task<int> CountSemanticDocumentsAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM SemanticDocuments";
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
    }

    private static async Task<int> CountTerminalDocumentsAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*) FROM SemanticDocuments d
            WHERE EXISTS(SELECT 1 FROM SemanticEmbeddings e WHERE e.StableKey=d.StableKey AND e.ModelId=$model)
               OR EXISTS(SELECT 1 FROM SemanticEmbeddingSkips s WHERE s.StableKey=d.StableKey AND s.ModelId=$model);
            """;
        command.Parameters.AddWithValue("$model", LocalEmbeddingEngine.DefaultModelId);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
    }

    private static async Task<List<PendingDocument>> LoadPendingDocumentsAsync(
        SqliteConnection connection, int limit, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT d.StableKey,d.SourceKind,d.SourceId,d.DocumentName,d.Label,d.Body,d.SourcePath,d.Anchor
            FROM SemanticDocuments d
            LEFT JOIN SemanticEmbeddings e ON e.StableKey=d.StableKey AND e.ModelId=$model
            LEFT JOIN SemanticEmbeddingSkips s ON s.StableKey=d.StableKey AND s.ModelId=$model
            WHERE e.StableKey IS NULL AND s.StableKey IS NULL
            ORDER BY d.Id LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$model", LocalEmbeddingEngine.DefaultModelId);
        command.Parameters.AddWithValue("$limit", limit);
        var result = new List<PendingDocument>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var source = new SemanticSource(reader.GetString(0), reader.GetString(1), reader.GetInt64(2),
                reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetString(7));
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                $"{LocalEmbeddingEngine.DefaultModelId}\n{EmbeddingInputVersion}\n{source.Label}\n{source.Body}"))).ToLowerInvariant();
            result.Add(new(source, hash));
        }
        return result;
    }

    private static async Task<PendingDocument?> LoadNextSkippedDocumentAsync(
        SqliteConnection connection, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT d.StableKey,d.SourceKind,d.SourceId,d.DocumentName,d.Label,d.Body,d.SourcePath,d.Anchor
            FROM SemanticEmbeddingSkips s
            JOIN SemanticDocuments d ON d.StableKey=s.StableKey
            WHERE s.ModelId=$model
            ORDER BY s.UpdatedUtc, d.Id
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$model", LocalEmbeddingEngine.DefaultModelId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var source = new SemanticSource(reader.GetString(0), reader.GetString(1), reader.GetInt64(2),
            reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetString(7));
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{LocalEmbeddingEngine.DefaultModelId}\n{EmbeddingInputVersion}\n{source.Label}\n{source.Body}"))).ToLowerInvariant();
        return new PendingDocument(source, hash);
    }

    private static async Task<List<SemanticSource>> LoadSourcesAsync(
        SqliteConnection connection, CancellationToken cancellationToken)
    {
        var result = new List<SemanticSource>();
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT 'Clause', Id, DocumentName, ClauseNo, Body, SourcePath, Anchor
            FROM Clauses WHERE NeedsReview=0
            UNION ALL
            SELECT 'Table', Id, DocumentName, Title, Markdown, SourcePath, Anchor
            FROM Tables WHERE trim(Markdown)<>''
            UNION ALL
            SELECT 'Formula', Id, DocumentName,
                   CASE WHEN trim(Caption)='' THEN '公式' ELSE Caption END,
                   Latex, SourcePath, Anchor
            FROM Figures
            WHERE Latex IS NOT NULL AND trim(Latex)<>''
              AND RecognitionStatus IN ('Compiled','CodexVerifiedFormula','V2VerifiedFormula');
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var kind = reader.GetString(0);
            var id = reader.GetInt64(1);
            var baseSource = new SemanticSource(
                $"{kind}:{id}", kind, id, reader.GetString(2), reader.GetString(3),
                reader.GetString(4), reader.GetString(5), reader.GetString(6));
            result.Add(baseSource);
            if (kind == "Table")
            {
                var row = 0;
                foreach (var line in baseSource.Body.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    var normalized = line.Trim();
                    if (!normalized.StartsWith('|') || normalized.All(character => character is '|' or '-' or ':' or ' '))
                        continue;
                    row++;
                    result.Add(baseSource with
                    {
                        StableKey = $"{kind}:{id}:row:{row}",
                        Label = $"{baseSource.Label}（第 {row} 行）",
                        Body = normalized
                    });
                }
            }
        }
        return result;
    }

    private static async Task EnsureSearchDocumentsAsync(SqliteConnection connection,
        IReadOnlyList<SemanticSource> sources, CancellationToken cancellationToken)
    {
        using var count = connection.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM SemanticDocuments";
        if (Convert.ToInt32(await count.ExecuteScalarAsync(cancellationToken)) > 0) return;

        await using var transaction = connection.BeginTransaction();
        foreach (var source in sources)
        {
            using var document = connection.CreateCommand();
            document.Transaction = transaction;
            document.CommandText = """
                INSERT INTO SemanticDocuments(StableKey,SourceKind,SourceId,DocumentName,Label,Body,SourcePath,Anchor,ContentHash,ModelId,Embedding,UpdatedUtc)
                VALUES($key,$kind,$id,$document,$label,$body,$path,$anchor,'fts-bootstrap','fts-bootstrap',$embedding,$now)
                RETURNING Id;
                """;
            document.Parameters.AddWithValue("$key", source.StableKey);
            document.Parameters.AddWithValue("$kind", source.SourceKind);
            document.Parameters.AddWithValue("$id", source.SourceId);
            document.Parameters.AddWithValue("$document", source.DocumentName);
            document.Parameters.AddWithValue("$label", source.Label);
            document.Parameters.AddWithValue("$body", source.Body);
            document.Parameters.AddWithValue("$path", source.SourcePath);
            document.Parameters.AddWithValue("$anchor", source.Anchor);
            document.Parameters.AddWithValue("$embedding", new byte[LocalEmbeddingEngine.Dimensions * sizeof(float)]);
            document.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            var id = (long)(await document.ExecuteScalarAsync(cancellationToken) ?? throw new InvalidOperationException("FTS 文档写入失败"));
            using var fts = connection.CreateCommand();
            fts.Transaction = transaction;
            fts.CommandText = "INSERT INTO SemanticDocumentsFts(rowid,Label,Body,DocumentName) VALUES($id,$label,$body,$document)";
            fts.Parameters.AddWithValue("$id", id);
            fts.Parameters.AddWithValue("$label", source.Label);
            fts.Parameters.AddWithValue("$body", source.Body);
            fts.Parameters.AddWithValue("$document", source.DocumentName);
            await fts.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    private static string PrepareEmbeddingText(SemanticSource source)
    {
        // Keep the full original text in SQLite/FTS.  BGE receives a compact
        // title-led preview so indexing stays bounded and resumable on ordinary PCs.
        var composed = $"{source.DocumentName}\n{source.Label}\n{source.Body}";
        return composed.Length <= 240 ? composed : composed[..240];
    }

    private static IReadOnlyList<string> PrepareRecoveryTexts(SemanticSource source)
    {
        // The BGE model must receive the same body preview shape that was proven
        // stable by the original importer.  Document/label identity is retained
        // separately in SQLite and FTS; repeating formatted clause numbers before
        // formula symbols can trigger this ONNX export's tokenizer fault.
        return [source.Body.Length <= 240 ? source.Body : source.Body[..240]];
    }

    private static float[] AverageNormalized(IReadOnlyList<float[]> vectors)
    {
        if (vectors.Count == 0) throw new InvalidDataException("No recovery vectors produced.");
        var result = new float[LocalEmbeddingEngine.Dimensions];
        foreach (var vector in vectors)
            for (var index = 0; index < result.Length; index++) result[index] += vector[index];
        var norm = MathF.Sqrt(result.Sum(value => value * value));
        if (norm <= 0) throw new InvalidDataException("Recovery vector has zero norm.");
        for (var index = 0; index < result.Length; index++) result[index] /= norm;
        return result;
    }

    private static async Task<Dictionary<string, ExistingEmbedding>> LoadExistingAsync(
        SqliteConnection connection, CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, ExistingEmbedding>(StringComparer.Ordinal);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT StableKey,ContentHash,length(Embedding)>0,0 FROM SemanticEmbeddings WHERE ModelId=$model
            UNION ALL
            SELECT StableKey,ContentHash,0,1 FROM SemanticEmbeddingSkips WHERE ModelId=$model;
            """;
        command.Parameters.AddWithValue("$model", LocalEmbeddingEngine.DefaultModelId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            result[reader.GetString(0)] = new(reader.GetString(1), reader.GetInt64(2) != 0, reader.GetInt64(3) != 0);
        return result;
    }

    private static async Task MarkSkippedAsync(SqliteConnection connection, PendingDocument document,
        string reason, CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO SemanticEmbeddingSkips(StableKey,ContentHash,ModelId,Reason,UpdatedUtc)
            VALUES($key,$hash,$model,$reason,$now)
            ON CONFLICT(StableKey) DO UPDATE SET ContentHash=excluded.ContentHash,ModelId=excluded.ModelId,
              Reason=excluded.Reason,UpdatedUtc=excluded.UpdatedUtc;
            """;
        command.Parameters.AddWithValue("$key", document.Source.StableKey);
        command.Parameters.AddWithValue("$hash", document.ContentHash);
        command.Parameters.AddWithValue("$model", LocalEmbeddingEngine.DefaultModelId);
        command.Parameters.AddWithValue("$reason", reason);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task DeleteSkipAsync(SqliteConnection connection, string stableKey,
        CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM SemanticEmbeddingSkips WHERE StableKey=$key AND ModelId=$model";
        command.Parameters.AddWithValue("$key", stableKey);
        command.Parameters.AddWithValue("$model", LocalEmbeddingEngine.DefaultModelId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task RecordRecoveryAttemptAsync(SqliteConnection connection, string stableKey,
        bool succeeded, string reason, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO SemanticEmbeddingRecoveryAttempts(StableKey,Attempts,LastSucceeded,LastReason,UpdatedUtc)
            VALUES($key,1,$succeeded,$reason,$now)
            ON CONFLICT(StableKey) DO UPDATE SET Attempts=Attempts+1,LastSucceeded=excluded.LastSucceeded,
                LastReason=excluded.LastReason,UpdatedUtc=excluded.UpdatedUtc;
            """;
        command.Parameters.AddWithValue("$key", stableKey);
        command.Parameters.AddWithValue("$succeeded", succeeded ? 1 : 0);
        command.Parameters.AddWithValue("$reason", reason);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<IReadOnlyList<string>> UpsertBatchAsync(
        SqliteConnection connection,
        IReadOnlyList<PendingDocument> pending,
        IReadOnlyList<float[]> vectors,
        CancellationToken cancellationToken)
    {
        var keys = new List<string>(pending.Count);
        await using var transaction = connection.BeginTransaction();
        for (var index = 0; index < pending.Count; index++)
        {
            var item = pending[index];
            var source = item.Source;
            var bytes = new byte[vectors[index].Length * sizeof(float)];
            Buffer.BlockCopy(vectors[index], 0, bytes, 0, bytes.Length);
            using (var upsert = connection.CreateCommand())
            {
                upsert.Transaction = transaction;
                upsert.CommandText = """
                INSERT INTO SemanticEmbeddings(StableKey,ContentHash,ModelId,Embedding,UpdatedUtc)
                VALUES($key,$hash,$model,$embedding,$now)
                ON CONFLICT(StableKey) DO UPDATE SET
                  ContentHash=excluded.ContentHash,ModelId=excluded.ModelId,
                  Embedding=excluded.Embedding,UpdatedUtc=excluded.UpdatedUtc
                """;
                upsert.Parameters.AddWithValue("$key", source.StableKey);
                upsert.Parameters.AddWithValue("$hash", item.ContentHash);
                upsert.Parameters.AddWithValue("$model", LocalEmbeddingEngine.DefaultModelId);
                upsert.Parameters.AddWithValue("$embedding", bytes);
                upsert.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
                if (await upsert.ExecuteNonQueryAsync(cancellationToken) != 1)
                    throw new InvalidOperationException("语义向量写入失败");
            }
            keys.Add(source.StableKey);
        }
        await transaction.CommitAsync(cancellationToken);
        return keys;
    }

    private static async Task<int> RemoveStaleAsync(
        SqliteConnection connection, HashSet<string> retainedKeys, CancellationToken cancellationToken)
    {
        var stale = new List<string>();
        var select = connection.CreateCommand();
        select.CommandText = "SELECT StableKey FROM SemanticEmbeddings WHERE ModelId=$model";
        select.Parameters.AddWithValue("$model", LocalEmbeddingEngine.DefaultModelId);
        await using (var reader = await select.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
                if (!retainedKeys.Contains(reader.GetString(0))) stale.Add(reader.GetString(0));
        foreach (var key in stale)
        {
            var row = connection.CreateCommand();
            row.CommandText = "DELETE FROM SemanticEmbeddings WHERE StableKey=$key";
            row.Parameters.AddWithValue("$key", key);
            await row.ExecuteNonQueryAsync(cancellationToken);
        }
        return stale.Count;
    }

    private static async Task SetMetadataAsync(SqliteConnection connection, int count, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO SemanticIndexMetadata(Key,Value) VALUES('model-id',$model)
              ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value;
            INSERT INTO SemanticIndexMetadata(Key,Value) VALUES('document-count',$count)
              ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value;
            INSERT INTO SemanticIndexMetadata(Key,Value) VALUES('completed-utc',$now)
              ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value;
            """;
        command.Parameters.AddWithValue("$model", LocalEmbeddingEngine.DefaultModelId);
        command.Parameters.AddWithValue("$count", count.ToString());
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private sealed record SemanticSource(
        string StableKey, string SourceKind, long SourceId, string DocumentName,
        string Label, string Body, string SourcePath, string Anchor);
    private sealed record PendingDocument(SemanticSource Source, string ContentHash);
    private sealed record ExistingEmbedding(string ContentHash, bool HasEmbedding, bool IsSkipped);
}

public sealed record SemanticRetryResult(bool Found, bool Recovered, string? StableKey, string Detail);
public sealed record SemanticRetryPayload(string StableKey, string ContentHash, IReadOnlyList<string> Texts);

public sealed class SemanticIndexSearcher : IDisposable
{
    private readonly string _databasePath;
    private readonly string _modelDirectory;
    private LocalEmbeddingEngine? _engine;

    public SemanticIndexSearcher(string databasePath, string modelDirectory)
    {
        _databasePath = databasePath;
        _modelDirectory = modelDirectory;
    }

    /// <summary>
    /// Uses trigram FTS to retrieve a bounded candidate set first.  BGE only reranks
    /// those candidates after the on-disk index has been rebuilt for the active model.
    /// This avoids loading or scanning every vector for every question.
    /// </summary>
    public async Task<IReadOnlyList<SearchResult>> SearchAsync(
        string question,
        int limit,
        IReadOnlySet<string>? allowedStandardKeys = null,
        CancellationToken cancellationToken = default,
        SourceRoleFilter? sourceRoleFilter = null)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadOnly
        }.ToString());
        await connection.OpenAsync(cancellationToken);
        if (!await HasSearchIndexAsync(connection, cancellationToken)) return [];

        var candidateLimit = Math.Clamp(Math.Max(limit * 8, 80), 80, 200);
        var candidates = await SearchFullTextAsync(
            connection, question, candidateLimit, allowedStandardKeys, cancellationToken, sourceRoleFilter);
        if (candidates.Count == 0) return [];

        // During a model upgrade the old FTS corpus remains useful immediately, while
        // vector scoring stays off until a complete, model-matching index is available.
        if (!await HasVectorModelAsync(connection, cancellationToken))
            return candidates.Take(limit).Select((item, rank) => item.Result with
            {
                Score = 3000.0 / (60 + rank),
                MatchReason = "FTS5 全文（语义索引待重建）"
            }).ToList();

        _engine ??= new LocalEmbeddingEngine(_modelDirectory);
        var query = _engine.EmbedQuery(question);
        var ranked = candidates.Select((candidate, rank) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var semantic = candidate.Vector is null ? 0f : Dot(query, candidate.Vector);
            var lexical = 3000.0 / (60 + rank);
            return candidate.Result with
            {
                Score = lexical + semantic * 1500.0,
                MatchReason = $"FTS5 全文 + BGE 语义相似 {semantic:P0}"
            };
        });
        return ranked.OrderByDescending(item => item.Score).Take(limit).ToList();
    }

    /// <summary>
    /// Fast manual-search path.  It uses the persisted FTS corpus but deliberately
    /// does not initialise ONNX or score vectors, so the desktop can show results
    /// before an AI-oriented semantic rerank would be ready.
    /// </summary>
    public async Task<IReadOnlyList<SearchResult>> SearchFullTextOnlyAsync(
        string question,
        int limit,
        IReadOnlySet<string>? allowedStandardKeys = null,
        CancellationToken cancellationToken = default,
        SourceRoleFilter? sourceRoleFilter = null)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadOnly
        }.ToString());
        await connection.OpenAsync(cancellationToken);
        if (!await HasSearchIndexAsync(connection, cancellationToken)) return [];
        var candidateLimit = Math.Clamp(Math.Max(limit * 4, 80), 80, 200);
        var candidates = await SearchFullTextAsync(connection, question, candidateLimit, allowedStandardKeys, cancellationToken, sourceRoleFilter);
        return candidates.Take(limit).Select((item, rank) => item.Result with
        {
            Score = 3000.0 / (60 + rank),
            MatchReason = "FTS5 全文（快速人工检索）"
        }).ToList();
    }

    private static async Task<IReadOnlyList<SemanticCandidate>> SearchFullTextAsync(
        SqliteConnection connection,
        string question,
        int limit,
        IReadOnlySet<string>? allowedStandardKeys,
        CancellationToken cancellationToken,
        SourceRoleFilter? sourceRoleFilter = null)
    {
        var match = BuildFtsQuery(question);
        if (string.IsNullOrWhiteSpace(match)) return [];
        var command = connection.CreateCommand();
        var scope = AddStandardScope(command, allowedStandardKeys);
        // 来源角色在 SQL 层过滤（BGE 候选同样执行），Unknown 永不进入允许列表。
        var roleIn = (sourceRoleFilter ?? SourceRoleFilter.Default).SqlInClause;
        command.CommandText = $"""
            SELECT d.SourceId,d.DocumentName,d.Label,d.Body,d.SourcePath,d.Anchor,d.SourceKind,
                   COALESCE(c.SourceRole, r.SourceRole, 'Unknown') AS SourceRole,
                   e.Embedding,bm25(SemanticDocumentsFts) AS Rank
            FROM SemanticDocumentsFts
            JOIN SemanticDocuments d ON d.Id=SemanticDocumentsFts.rowid
            LEFT JOIN Clauses c ON d.SourceKind='Clause' AND c.Id=d.SourceId
            LEFT JOIN (SELECT SourcePath, MAX(SourceRole) AS SourceRole FROM Clauses GROUP BY SourcePath) r
                   ON d.SourceKind<>'Clause' AND r.SourcePath=d.SourcePath
            LEFT JOIN SemanticEmbeddings e ON e.StableKey=d.StableKey AND e.ModelId=$model
            WHERE SemanticDocumentsFts MATCH $match {scope}
              AND COALESCE(c.SourceRole, r.SourceRole, 'Unknown') IN ({roleIn})
            ORDER BY Rank
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$match", match);
        command.Parameters.AddWithValue("$model", LocalEmbeddingEngine.DefaultModelId);
        command.Parameters.AddWithValue("$limit", limit);
        var results = new List<SemanticCandidate>();
        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                float[]? vector = null;
                var bytes = reader.IsDBNull(8) ? null : (byte[])reader[8];
                if (bytes is { Length: DimensionsBytes })
                {
                    vector = new float[LocalEmbeddingEngine.Dimensions];
                    Buffer.BlockCopy(bytes, 0, vector, 0, bytes.Length);
                }
                results.Add(new(
                    new SearchResult(
                        reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                        reader.GetString(4), reader.GetString(5), 0, reader.GetString(6), true, "FTS5 全文",
                        SourceRoles.ParseDbValue(reader.IsDBNull(7) ? null : reader.GetString(7))),
                    vector));
            }
        }
        catch (SqliteException)
        {
            return [];
        }
        return results;
    }

    private static string BuildFtsQuery(string question)
    {
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        foreach (System.Text.RegularExpressions.Match match in
                 System.Text.RegularExpressions.Regex.Matches(question, @"[\p{L}\p{N}]{3,}"))
        {
            var value = match.Value;
            if (value.Length <= 8) tokens.Add(value);
            for (var index = 0; index <= value.Length - 3 && tokens.Count < 16; index++)
                tokens.Add(value.Substring(index, 3));
        }
        return string.Join(" OR ", tokens.Take(16).Select(token => $"\"{token.Replace("\"", "\"\"")}\""));
    }

    private static async Task<bool> HasSearchIndexAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name IN ('SemanticDocuments','SemanticDocumentsFts')";
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) == 2;
    }

    private static async Task<bool> HasVectorModelAsync(
        SqliteConnection connection, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*) FROM SemanticIndexMetadata
            WHERE Key='model-id' AND Value=$model;
            """;
        command.Parameters.AddWithValue("$model", LocalEmbeddingEngine.DefaultModelId);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) == 1;
    }

    private static string AddStandardScope(
        SqliteCommand command, IReadOnlySet<string>? allowedStandardKeys)
    {
        if (allowedStandardKeys is not { Count: > 0 }) return string.Empty;
        var clauses = new List<string>();
        var index = 0;
        foreach (var standard in allowedStandardKeys.Where(value => !string.IsNullOrWhiteSpace(value)))
        {
            var parameter = $"$scope{index++}";
            var escaped = standard.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
            command.Parameters.AddWithValue(parameter, $"content/{escaped}/%");
            clauses.Add($"d.SourcePath LIKE {parameter} ESCAPE '\\'");
        }
        return clauses.Count == 0 ? string.Empty : $"AND ({string.Join(" OR ", clauses)})";
    }

    private static float Dot(float[] left, float[] right)
    {
        var width = Vector<float>.Count;
        var sum = Vector<float>.Zero;
        var index = 0;
        for (; index <= left.Length - width; index += width)
            sum += new Vector<float>(left, index) * new Vector<float>(right, index);
        var result = Vector.Dot(sum, Vector<float>.One);
        for (; index < left.Length; index++) result += left[index] * right[index];
        return result;
    }

    private const int DimensionsBytes = LocalEmbeddingEngine.Dimensions * sizeof(float);

    private sealed record SemanticCandidate(SearchResult Result, float[]? Vector);

    public void Dispose() => _engine?.Dispose();
}

public static class EvidenceBudgetPlanner
{
    private static readonly string[] BroadMarkers =
        ["全部", "所有", "完整", "综合", "系统", "分别", "逐项", "有哪些", "构造要求", "设计要求", "验算要求"];

    public static EvidenceSelection Select(string question, IReadOnlyList<SearchResult> candidates)
    {
        var exactClause = System.Text.RegularExpressions.Regex.IsMatch(
            question, @"(?<!\d)\d{1,2}(?:\.\d{1,3}){1,4}(?!\d)");
        var numericFact = question.Contains("多少", StringComparison.Ordinal) ||
                          question.Contains("取值", StringComparison.Ordinal) ||
                          question.Contains("数值", StringComparison.Ordinal);
        var decisionQuestion = question.Contains("怎么定", StringComparison.Ordinal) ||
                               question.Contains("如何定", StringComparison.Ordinal) ||
                               question.Contains("判定", StringComparison.Ordinal) ||
                               question.Contains("条件", StringComparison.Ordinal) ||
                               question.Contains("是否", StringComparison.Ordinal) ||
                               question.Contains("适用", StringComparison.Ordinal);
        var broad = BroadMarkers.Any(question.Contains);
        var requested = exactClause ? 6 : numericFact ? 8 : broad ? 40 : decisionQuestion ? 28 : 20;
        var tokenBudget = exactClause ? 6000 : numericFact ? 8000 : broad ? 20000 : decisionQuestion ? 16000 : 12000;
        var scope = exactClause ? "精确条文" : numericFact ? "直接数值" : broad ? "综合问题" : "普通问题";

        var selected = new List<SearchResult>();
        var seenTargets = new HashSet<string>(StringComparer.Ordinal);
        var seenBodies = new HashSet<string>(StringComparer.Ordinal);
        var perDocument = new Dictionary<string, int>(StringComparer.Ordinal);
        var estimatedTokens = 0;
        var tableCap = decisionQuestion ? 6 : int.MaxValue;
        var tableCount = 0;
        var orderedCandidates = decisionQuestion
            ? candidates.OrderBy(item => item.ContentKind == "Table" ? 0 : 1).ThenByDescending(item => item.Score)
            : candidates.Where(item => item.CanUseAsAiEvidence);
        foreach (var item in orderedCandidates.Where(item => item.CanUseAsAiEvidence))
        {
            if (selected.Count >= Math.Min(50, requested)) break;
            if (item.ContentKind == "Table" && tableCount >= tableCap) continue;
            var target = $"{item.ContentKind}:{item.Id}:{item.SourcePath}:{item.Anchor}";
            var bodyKey = Normalize(item.Body);
            if (!seenTargets.Add(target) || !seenBodies.Add(bodyKey)) continue;
            var standardName = item.StandardName;
            var countForDocument = perDocument.GetValueOrDefault(standardName);
            if (!broad && countForDocument >= 10) continue;
            var cost = Math.Max(30, item.Body.Length);
            if (selected.Count >= 4 && estimatedTokens + cost > tokenBudget) continue;
            selected.Add(item);
            if (item.ContentKind == "Table") tableCount++;
            estimatedTokens += cost;
            perDocument[standardName] = countForDocument + 1;
        }
        return new(selected, requested, estimatedTokens, scope);
    }

    private static string Normalize(string value) =>
        new(value.Where(character => !char.IsWhiteSpace(character) && !char.IsPunctuation(character)).ToArray());
}
