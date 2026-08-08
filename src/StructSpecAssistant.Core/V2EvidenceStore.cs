using Microsoft.Data.Sqlite;
using System.Text;

namespace StructSpecAssistant.Core;

/// <summary>
/// The V2 evidence ledger is deliberately independent from the legacy library schema.
/// It makes source-only records impossible to publish as AI evidence.
/// </summary>
public sealed class V2EvidenceStore
{
    private readonly string _connectionString;

    public V2EvidenceStore(string databasePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath) ?? throw new ArgumentException("数据库路径无效。", nameof(databasePath)));
        _connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadWriteCreate }.ToString();
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode = WAL;
            PRAGMA foreign_keys = ON;
            CREATE TABLE IF NOT EXISTS EvidenceArtifactsV2 (
                ContentHash TEXT PRIMARY KEY,
                Kind TEXT NOT NULL CHECK (Kind IN ('Table','Formula','Diagram','Generic')),
                State TEXT NOT NULL CHECK (State IN ('Discovered','PendingLocal','RunningLocal','CandidateLocal','NeedsReview','Verified','ClassifiedDiagram','MissingSource','Rejected')),
                ImagePath TEXT NOT NULL,
                Markdown TEXT NULL,
                Latex TEXT NULL,
                DraftMarkdown TEXT NULL,
                DraftLatex TEXT NULL,
                DraftHtml TEXT NULL,
                DraftConfidence REAL NULL,
                DraftStructureConfidence REAL NULL,
                Confidence REAL NULL,
                Method TEXT NULL,
                WorkerVersion TEXT NULL,
                Reviewer TEXT NULL,
                ReviewedUtc TEXT NULL,
                TriageUtc TEXT NULL,
                HumanReviewRequired INTEGER NOT NULL DEFAULT 0,
                LastError TEXT NULL,
                CreatedUtc TEXT NOT NULL,
                UpdatedUtc TEXT NOT NULL,
                CHECK ((Markdown IS NULL OR Latex IS NULL)),
                CHECK (State NOT IN ('CandidateLocal','Verified') OR ((Kind = 'Table' AND Markdown IS NOT NULL AND Latex IS NULL) OR (Kind = 'Formula' AND Markdown IS NULL AND Latex IS NOT NULL))),
                CHECK (State <> 'ClassifiedDiagram' OR (Kind = 'Diagram' AND Markdown IS NULL AND Latex IS NULL))
            );
            CREATE TABLE IF NOT EXISTS EvidenceReferencesV2 (
                Id INTEGER PRIMARY KEY,
                ContentHash TEXT NOT NULL REFERENCES EvidenceArtifactsV2(ContentHash) ON DELETE CASCADE,
                DocumentId TEXT NOT NULL,
                SourcePath TEXT NOT NULL,
                Anchor TEXT NOT NULL,
                Caption TEXT NOT NULL DEFAULT '',
                UNIQUE(ContentHash, DocumentId, SourcePath, Anchor)
            );
            CREATE TABLE IF NOT EXISTS EvidenceJobsV2 (
                ContentHash TEXT PRIMARY KEY REFERENCES EvidenceArtifactsV2(ContentHash) ON DELETE CASCADE,
                Queue TEXT NOT NULL CHECK (Queue IN ('Local','Review')),
                State TEXT NOT NULL CHECK (State IN ('Pending','Running','Done','Cancelled')),
                Attempts INTEGER NOT NULL DEFAULT 0,
                LeaseToken TEXT NULL,
                LeaseExpiresUtc TEXT NULL,
                UpdatedUtc TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_EvidenceArtifactsV2_State ON EvidenceArtifactsV2(State, Kind);
            CREATE INDEX IF NOT EXISTS IX_EvidenceJobsV2_QueueState ON EvidenceJobsV2(Queue, State);
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
        try
        {
            var migration = connection.CreateCommand();
            migration.CommandText = "ALTER TABLE EvidenceArtifactsV2 ADD COLUMN TriageUtc TEXT NULL";
            await migration.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode == 1)
        {
            // Existing V2 ledgers already have the column.
        }
        foreach (var statement in new[]
        {
            "ALTER TABLE EvidenceArtifactsV2 ADD COLUMN DraftMarkdown TEXT NULL",
            "ALTER TABLE EvidenceArtifactsV2 ADD COLUMN DraftLatex TEXT NULL",
            "ALTER TABLE EvidenceArtifactsV2 ADD COLUMN DraftHtml TEXT NULL",
            "ALTER TABLE EvidenceArtifactsV2 ADD COLUMN DraftConfidence REAL NULL",
            "ALTER TABLE EvidenceArtifactsV2 ADD COLUMN DraftStructureConfidence REAL NULL",
            "ALTER TABLE EvidenceArtifactsV2 ADD COLUMN HumanReviewRequired INTEGER NOT NULL DEFAULT 0"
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
                // The staging ledger may already have this additive migration.
            }
        }
    }

    public async Task DiscoverAsync(string contentHash, EvidenceKindV2 kind, string imagePath, CancellationToken cancellationToken = default)
    {
        ValidateHash(contentHash);
        ArgumentException.ThrowIfNullOrWhiteSpace(imagePath);
        var now = DateTimeOffset.UtcNow.ToString("O");
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO EvidenceArtifactsV2(ContentHash,Kind,State,ImagePath,CreatedUtc,UpdatedUtc)
            VALUES($hash,$kind,'Discovered',$path,$now,$now)
            ON CONFLICT(ContentHash) DO UPDATE SET ImagePath=excluded.ImagePath,UpdatedUtc=excluded.UpdatedUtc;
            """;
        command.Parameters.AddWithValue("$hash", contentHash);
        command.Parameters.AddWithValue("$kind", kind.ToString());
        command.Parameters.AddWithValue("$path", imagePath);
        command.Parameters.AddWithValue("$now", now);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task AttachReferenceAsync(string contentHash, string documentId, string sourcePath, string anchor, string? caption, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO EvidenceReferencesV2(ContentHash,DocumentId,SourcePath,Anchor,Caption)
            VALUES($hash,$document,$path,$anchor,$caption)
            ON CONFLICT(ContentHash,DocumentId,SourcePath,Anchor) DO UPDATE SET Caption=excluded.Caption;
            """;
        command.Parameters.AddWithValue("$hash", contentHash);
        command.Parameters.AddWithValue("$document", documentId);
        command.Parameters.AddWithValue("$path", sourcePath);
        command.Parameters.AddWithValue("$anchor", anchor);
        command.Parameters.AddWithValue("$caption", caption ?? string.Empty);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task ClassifyAsync(string contentHash, EvidenceKindV2 kind, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        var now = DateTimeOffset.UtcNow.ToString("O");
        var state = kind switch
        {
            EvidenceKindV2.Diagram => "ClassifiedDiagram",
            EvidenceKindV2.Generic => "NeedsReview",
            _ => "PendingLocal"
        };
        var artifact = connection.CreateCommand();
        artifact.Transaction = transaction;
        artifact.CommandText = "UPDATE EvidenceArtifactsV2 SET Kind=$kind,State=$state,Markdown=NULL,Latex=NULL,Confidence=NULL,Method=NULL,WorkerVersion=NULL,Reviewer=NULL,ReviewedUtc=NULL,LastError=NULL,UpdatedUtc=$now WHERE ContentHash=$hash AND State IN ('Discovered','NeedsReview','MissingSource')";
        artifact.Parameters.AddWithValue("$kind", kind.ToString());
        artifact.Parameters.AddWithValue("$state", state);
        artifact.Parameters.AddWithValue("$now", now);
        artifact.Parameters.AddWithValue("$hash", contentHash);
        if (await artifact.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            var existing = connection.CreateCommand();
            existing.Transaction = transaction;
            existing.CommandText = "SELECT Kind,State FROM EvidenceArtifactsV2 WHERE ContentHash=$hash";
            existing.Parameters.AddWithValue("$hash", contentHash);
            await using var reader = await existing.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken)
                && reader.GetString(0) == kind.ToString()
                && reader.GetString(1) == state)
            {
                await transaction.CommitAsync(cancellationToken);
                return;
            }
            throw new InvalidOperationException("Evidence is not in a classifiable state.");
        }
        if (kind == EvidenceKindV2.Diagram)
        {
            var cancel = connection.CreateCommand();
            cancel.Transaction = transaction;
            cancel.CommandText = "UPDATE EvidenceJobsV2 SET State='Cancelled',LeaseToken=NULL,LeaseExpiresUtc=NULL,UpdatedUtc=$now WHERE ContentHash=$hash";
            cancel.Parameters.AddWithValue("$now", now); cancel.Parameters.AddWithValue("$hash", contentHash);
            await cancel.ExecuteNonQueryAsync(cancellationToken);
        }
        else
        {
            var job = connection.CreateCommand();
            job.Transaction = transaction;
            var queue = kind == EvidenceKindV2.Generic ? "Review" : "Local";
            job.CommandText = "INSERT INTO EvidenceJobsV2(ContentHash,Queue,State,UpdatedUtc) VALUES($hash,$queue,'Pending',$now) ON CONFLICT(ContentHash) DO UPDATE SET Queue=excluded.Queue,State='Pending',LeaseToken=NULL,LeaseExpiresUtc=NULL,UpdatedUtc=excluded.UpdatedUtc";
            job.Parameters.AddWithValue("$queue", queue);
            job.Parameters.AddWithValue("$hash", contentHash); job.Parameters.AddWithValue("$now", now);
            await job.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// A content hash can be referenced by pages with conflicting captions. Never pick
    /// one classification silently: preserve every reference and route the artifact to
    /// review unless it has already been verified as evidence.
    /// </summary>
    public async Task ClassifyOrFlagConflictAsync(string contentHash, EvidenceKindV2 kind, CancellationToken cancellationToken = default)
    {
        try
        {
            await ClassifyAsync(contentHash, kind, cancellationToken);
        }
        catch (InvalidOperationException)
        {
            await using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);
            await using var transaction = connection.BeginTransaction();
            var now = DateTimeOffset.UtcNow.ToString("O");
            var artifact = connection.CreateCommand();
            artifact.Transaction = transaction;
            artifact.CommandText = "UPDATE EvidenceArtifactsV2 SET Kind='Generic',State='NeedsReview',Markdown=NULL,Latex=NULL,Confidence=NULL,Method=NULL,WorkerVersion=NULL,Reviewer=NULL,ReviewedUtc=NULL,LastError=$error,UpdatedUtc=$now WHERE ContentHash=$hash AND State <> 'Verified'";
            artifact.Parameters.AddWithValue("$error", $"Conflicting automatic classifications; requested {kind}.");
            artifact.Parameters.AddWithValue("$now", now);
            artifact.Parameters.AddWithValue("$hash", contentHash);
            var changed = await artifact.ExecuteNonQueryAsync(cancellationToken);
            if (changed == 1)
            {
                var job = connection.CreateCommand();
                job.Transaction = transaction;
                job.CommandText = "INSERT INTO EvidenceJobsV2(ContentHash,Queue,State,UpdatedUtc) VALUES($hash,'Review','Pending',$now) ON CONFLICT(ContentHash) DO UPDATE SET Queue='Review',State='Pending',LeaseToken=NULL,LeaseExpiresUtc=NULL,UpdatedUtc=excluded.UpdatedUtc";
                job.Parameters.AddWithValue("$hash", contentHash);
                job.Parameters.AddWithValue("$now", now);
                await job.ExecuteNonQueryAsync(cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken);
        }
    }

    public async Task RegisterMissingSourceAsync(string documentId, string sourcePath, string anchor, EvidenceKindV2 kind, string imageReference, string? caption, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(anchor);
        ArgumentException.ThrowIfNullOrWhiteSpace(imageReference);
        var contentHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"missing|{documentId}|{sourcePath}|{anchor}|{imageReference}"))).ToLowerInvariant();
        var now = DateTimeOffset.UtcNow.ToString("O");
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        var artifact = connection.CreateCommand();
        artifact.Transaction = transaction;
        artifact.CommandText = "INSERT INTO EvidenceArtifactsV2(ContentHash,Kind,State,ImagePath,LastError,CreatedUtc,UpdatedUtc) VALUES($hash,$kind,'MissingSource',$path,'Source image was not found during import.',$now,$now) ON CONFLICT(ContentHash) DO UPDATE SET ImagePath=excluded.ImagePath,LastError=excluded.LastError,UpdatedUtc=excluded.UpdatedUtc";
        artifact.Parameters.AddWithValue("$hash", contentHash);
        artifact.Parameters.AddWithValue("$kind", kind.ToString());
        artifact.Parameters.AddWithValue("$path", imageReference);
        artifact.Parameters.AddWithValue("$now", now);
        await artifact.ExecuteNonQueryAsync(cancellationToken);
        var reference = connection.CreateCommand();
        reference.Transaction = transaction;
        reference.CommandText = "INSERT INTO EvidenceReferencesV2(ContentHash,DocumentId,SourcePath,Anchor,Caption) VALUES($hash,$document,$path,$anchor,$caption) ON CONFLICT(ContentHash,DocumentId,SourcePath,Anchor) DO UPDATE SET Caption=excluded.Caption";
        reference.Parameters.AddWithValue("$hash", contentHash);
        reference.Parameters.AddWithValue("$document", documentId);
        reference.Parameters.AddWithValue("$path", sourcePath);
        reference.Parameters.AddWithValue("$anchor", anchor);
        reference.Parameters.AddWithValue("$caption", caption ?? string.Empty);
        await reference.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task MarkLocalCandidateAsync(string contentHash, string leaseToken, string? markdown, string? latex, double? confidence, string workerVersion, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(markdown) == string.IsNullOrWhiteSpace(latex)) throw new ArgumentException("候选结果必须且只能包含 Markdown 或 LaTeX。");
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        var now = DateTimeOffset.UtcNow.ToString("O");
        var artifact = connection.CreateCommand();
        artifact.Transaction = transaction;
        artifact.CommandText = """
            UPDATE EvidenceArtifactsV2
            SET State='CandidateLocal',Markdown=$markdown,Latex=$latex,Confidence=$confidence,Method='LocalOCR',WorkerVersion=$worker,UpdatedUtc=$now
            WHERE ContentHash=$hash
              AND ((Kind='Table' AND $markdown IS NOT NULL) OR (Kind='Formula' AND $latex IS NOT NULL));
            """;
        artifact.Parameters.AddWithValue("$markdown", (object?)markdown ?? DBNull.Value);
        artifact.Parameters.AddWithValue("$latex", (object?)latex ?? DBNull.Value);
        artifact.Parameters.AddWithValue("$confidence", (object?)confidence ?? DBNull.Value);
        artifact.Parameters.AddWithValue("$worker", workerVersion);
        artifact.Parameters.AddWithValue("$now", now);
        artifact.Parameters.AddWithValue("$hash", contentHash);
        if (await artifact.ExecuteNonQueryAsync(cancellationToken) != 1) throw new InvalidOperationException("候选内容与证据类型不匹配。");
        var job = connection.CreateCommand();
        job.Transaction = transaction;
        job.CommandText = "UPDATE EvidenceJobsV2 SET State='Done',LeaseToken=NULL,LeaseExpiresUtc=NULL,UpdatedUtc=$now WHERE ContentHash=$hash AND State='Running' AND LeaseToken=$token";
        job.Parameters.AddWithValue("$now", now); job.Parameters.AddWithValue("$hash", contentHash); job.Parameters.AddWithValue("$token", leaseToken);
        if (await job.ExecuteNonQueryAsync(cancellationToken) != 1) throw new InvalidOperationException("任务租约不存在或已失效。");
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// Claims one local-compilation job. A candidate can only be persisted with the
    /// returned lease token, preventing a stalled or duplicate worker from publishing.
    /// </summary>
    public async Task<V2EvidenceLease?> ClaimNextLocalAsync(string workerId, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);
        if (leaseDuration <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(leaseDuration));

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        var now = DateTimeOffset.UtcNow;
        var select = connection.CreateCommand();
        select.Transaction = transaction;
        select.CommandText = """
            SELECT j.ContentHash
            FROM EvidenceJobsV2 j
            JOIN EvidenceArtifactsV2 a ON a.ContentHash=j.ContentHash
            WHERE j.Queue='Local' AND j.State='Pending' AND a.State='PendingLocal' AND a.Kind IN ('Table','Formula')
            ORDER BY CASE a.Kind WHEN 'Table' THEN 0 ELSE 1 END, j.UpdatedUtc, j.ContentHash
            LIMIT 1;
            """;
        var contentHash = (string?)await select.ExecuteScalarAsync(cancellationToken);
        if (contentHash is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return null;
        }

        var token = $"{workerId}:{Guid.NewGuid():N}";
        var expires = now.Add(leaseDuration);
        var claim = connection.CreateCommand();
        claim.Transaction = transaction;
        claim.CommandText = """
            UPDATE EvidenceJobsV2
            SET State='Running',Attempts=Attempts+1,LeaseToken=$token,LeaseExpiresUtc=$expires,UpdatedUtc=$now
            WHERE ContentHash=$hash AND Queue='Local' AND State='Pending';
            """;
        claim.Parameters.AddWithValue("$token", token);
        claim.Parameters.AddWithValue("$expires", expires.ToString("O"));
        claim.Parameters.AddWithValue("$now", now.ToString("O"));
        claim.Parameters.AddWithValue("$hash", contentHash);
        if (await claim.ExecuteNonQueryAsync(cancellationToken) != 1) throw new InvalidOperationException("Failed to claim the selected evidence job.");
        var kind = connection.CreateCommand();
        kind.Transaction = transaction;
        kind.CommandText = "SELECT Kind,ImagePath FROM EvidenceArtifactsV2 WHERE ContentHash=$hash";
        kind.Parameters.AddWithValue("$hash", contentHash);
        await using var reader = await kind.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) throw new InvalidOperationException("Claimed artifact disappeared.");
        var result = new V2EvidenceLease(contentHash, Enum.Parse<EvidenceKindV2>(reader.GetString(0)), reader.GetString(1), token, expires);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    /// <summary>Returns expired workers to the local queue without promoting any content.</summary>
    public async Task<int> RecoverExpiredLocalLeasesAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        var now = DateTimeOffset.UtcNow.ToString("O");
        command.CommandText = "UPDATE EvidenceJobsV2 SET State='Pending',LeaseToken=NULL,LeaseExpiresUtc=NULL,UpdatedUtc=$now WHERE Queue='Local' AND State='Running' AND LeaseExpiresUtc < $now";
        command.Parameters.AddWithValue("$now", now);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<V2EvidenceLease?> ClaimNextReviewAsync(string reviewerId, TimeSpan leaseDuration, EvidenceKindV2? preferredKind = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reviewerId);
        if (leaseDuration <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(leaseDuration));
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        var now = DateTimeOffset.UtcNow;
        var select = connection.CreateCommand();
        select.Transaction = transaction;
        select.CommandText = """
            SELECT j.ContentHash,a.Kind,a.ImagePath,a.DraftMarkdown,a.DraftLatex,a.DraftHtml,a.DraftConfidence,a.DraftStructureConfidence,a.LastError,j.Attempts
            FROM EvidenceJobsV2 j
            JOIN EvidenceArtifactsV2 a ON a.ContentHash=j.ContentHash
            WHERE j.Queue='Review' AND j.State='Pending' AND a.State='NeedsReview'
              AND ($kind IS NULL OR a.Kind=$kind)
            ORDER BY CASE WHEN a.Method='GptReviewQueued' THEN 0 ELSE 1 END,j.UpdatedUtc,j.ContentHash
            LIMIT 1;
            """;
        select.Parameters.AddWithValue("$kind", preferredKind is null ? DBNull.Value : preferredKind.ToString());
        await using var reader = await select.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            await transaction.CommitAsync(cancellationToken);
            return null;
        }
        var contentHash = reader.GetString(0);
        var kind = Enum.Parse<EvidenceKindV2>(reader.GetString(1));
        var imagePath = reader.GetString(2);
        var draftMarkdown = reader.IsDBNull(3) ? null : reader.GetString(3);
        var draftLatex = reader.IsDBNull(4) ? null : reader.GetString(4);
        var draftHtml = reader.IsDBNull(5) ? null : reader.GetString(5);
        double? draftConfidence = reader.IsDBNull(6) ? null : reader.GetDouble(6);
        double? draftStructureConfidence = reader.IsDBNull(7) ? null : reader.GetDouble(7);
        var lastError = reader.IsDBNull(8) ? null : reader.GetString(8);
        var reviewAttempt = reader.GetInt32(9) + 1;
        await reader.DisposeAsync();
        var token = $"{reviewerId}:{Guid.NewGuid():N}";
        var expires = now.Add(leaseDuration);
        var claim = connection.CreateCommand();
        claim.Transaction = transaction;
        claim.CommandText = "UPDATE EvidenceJobsV2 SET State='Running',Attempts=Attempts+1,LeaseToken=$token,LeaseExpiresUtc=$expires,UpdatedUtc=$now WHERE ContentHash=$hash AND Queue='Review' AND State='Pending'";
        claim.Parameters.AddWithValue("$token", token);
        claim.Parameters.AddWithValue("$expires", expires.ToString("O"));
        claim.Parameters.AddWithValue("$now", now.ToString("O"));
        claim.Parameters.AddWithValue("$hash", contentHash);
        if (await claim.ExecuteNonQueryAsync(cancellationToken) != 1) throw new InvalidOperationException("Failed to claim the selected review job.");
        await transaction.CommitAsync(cancellationToken);
        return new V2EvidenceLease(contentHash, kind, imagePath, token, expires, draftMarkdown, draftLatex, draftHtml, draftConfidence, draftStructureConfidence, lastError, reviewAttempt);
    }

    /// <summary>Returns an unmodified review item to the queue. This is used when a
    /// bounded visual batch is interrupted before an evidence decision is made.</summary>
    public async Task ReleaseReviewLeaseAsync(string contentHash, string leaseToken, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentHash);
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseToken);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "UPDATE EvidenceJobsV2 SET State='Pending',LeaseToken=NULL,LeaseExpiresUtc=NULL,UpdatedUtc=$now WHERE ContentHash=$hash AND Queue='Review' AND State='Running' AND LeaseToken=$token";
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$hash", contentHash);
        command.Parameters.AddWithValue("$token", leaseToken);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException("Review lease is missing or expired.");
    }

    /// <summary>Restores only interrupted Generic GPT leases. Attempts are deliberately
    /// retained so a process restart cannot reset the two-pass review limit.</summary>
    public async Task<int> RecoverInterruptedGenericReviewLeasesAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE EvidenceJobsV2
            SET State='Pending',LeaseToken=NULL,LeaseExpiresUtc=NULL,UpdatedUtc=$now
            WHERE Queue='Review' AND State='Running'
              AND ContentHash IN (
                SELECT ContentHash FROM EvidenceArtifactsV2
                WHERE Kind='Generic' AND State='NeedsReview'
              );
            """;
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Queues one uncertain Generic result for a second and final GPT pass.
    /// A second uncertain result becomes terminal non-evidence while retaining the
    /// original image and every source reference for later human inspection.</summary>
    public async Task<GenericReviewDisposition> DeferGenericReviewAsync(
        string contentHash,
        string leaseToken,
        string reviewer,
        string reason,
        int maximumAttempts = 2,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentHash);
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(reviewer);
        if (maximumAttempts < 1) throw new ArgumentOutOfRangeException(nameof(maximumAttempts));

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        var read = connection.CreateCommand();
        read.Transaction = transaction;
        read.CommandText = """
            SELECT j.Attempts
            FROM EvidenceJobsV2 j
            JOIN EvidenceArtifactsV2 a ON a.ContentHash=j.ContentHash
            WHERE j.ContentHash=$hash AND j.Queue='Review' AND j.State='Running'
              AND j.LeaseToken=$token AND a.Kind='Generic' AND a.State='NeedsReview';
            """;
        read.Parameters.AddWithValue("$hash", contentHash);
        read.Parameters.AddWithValue("$token", leaseToken);
        var attemptsValue = await read.ExecuteScalarAsync(cancellationToken);
        if (attemptsValue is null) throw new InvalidOperationException("Generic review lease is missing or expired.");
        var attempts = Convert.ToInt32(attemptsValue);
        var now = DateTimeOffset.UtcNow.ToString("O");
        var terminal = attempts >= maximumAttempts;

        var artifact = connection.CreateCommand();
        artifact.Transaction = transaction;
        artifact.CommandText = terminal
            ? """
              UPDATE EvidenceArtifactsV2
              SET State='Rejected',HumanReviewRequired=1,Method='GptNeedsHumanReview',
                  Reviewer=$reviewer,ReviewedUtc=$now,LastError=$reason,UpdatedUtc=$now
              WHERE ContentHash=$hash AND Kind='Generic' AND State='NeedsReview';
              """
            : """
              UPDATE EvidenceArtifactsV2
              SET HumanReviewRequired=0,Method='GptSecondPassQueued',
                  Reviewer=$reviewer,LastError=$reason,UpdatedUtc=$now
              WHERE ContentHash=$hash AND Kind='Generic' AND State='NeedsReview';
              """;
        artifact.Parameters.AddWithValue("$reviewer", reviewer);
        artifact.Parameters.AddWithValue("$reason", reason ?? string.Empty);
        artifact.Parameters.AddWithValue("$now", now);
        artifact.Parameters.AddWithValue("$hash", contentHash);
        if (await artifact.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException("Generic review item is no longer reviewable.");

        var job = connection.CreateCommand();
        job.Transaction = transaction;
        job.CommandText = terminal
            ? "UPDATE EvidenceJobsV2 SET State='Done',LeaseToken=NULL,LeaseExpiresUtc=NULL,UpdatedUtc=$now WHERE ContentHash=$hash AND Queue='Review' AND State='Running' AND LeaseToken=$token"
            : "UPDATE EvidenceJobsV2 SET State='Pending',LeaseToken=NULL,LeaseExpiresUtc=NULL,UpdatedUtc=$now WHERE ContentHash=$hash AND Queue='Review' AND State='Running' AND LeaseToken=$token";
        job.Parameters.AddWithValue("$now", now);
        job.Parameters.AddWithValue("$hash", contentHash);
        job.Parameters.AddWithValue("$token", leaseToken);
        if (await job.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException("Generic review lease could not be finalized.");

        await transaction.CommitAsync(cancellationToken);
        return terminal ? GenericReviewDisposition.NeedsHumanReview : GenericReviewDisposition.SecondPassQueued;
    }

    /// <summary>Re-runs only pending table reviews after a local table engine upgrade.
    /// Formula, generic and diagram review items remain untouched.</summary>
    public async Task<int> RequeuePendingReviewTablesAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        var now = DateTimeOffset.UtcNow.ToString("O");
        var artifacts = connection.CreateCommand();
        artifacts.Transaction = transaction;
        artifacts.CommandText = """
            UPDATE EvidenceArtifactsV2
            SET State='PendingLocal',Markdown=NULL,Latex=NULL,
                DraftMarkdown=NULL,DraftLatex=NULL,DraftHtml=NULL,
                DraftConfidence=NULL,DraftStructureConfidence=NULL,
                Confidence=NULL,Method=NULL,WorkerVersion=NULL,Reviewer=NULL,
                ReviewedUtc=NULL,LastError='Requeued after local table engine upgrade.',UpdatedUtc=$now
            WHERE Kind='Table' AND State='NeedsReview'
              AND ContentHash IN (SELECT ContentHash FROM EvidenceJobsV2 WHERE Queue='Review' AND State='Pending');
            """;
        artifacts.Parameters.AddWithValue("$now", now);
        var changed = await artifacts.ExecuteNonQueryAsync(cancellationToken);
        var jobs = connection.CreateCommand();
        jobs.Transaction = transaction;
        jobs.CommandText = """
            UPDATE EvidenceJobsV2
            SET Queue='Local',State='Pending',LeaseToken=NULL,LeaseExpiresUtc=NULL,UpdatedUtc=$now
            WHERE ContentHash IN (SELECT ContentHash FROM EvidenceArtifactsV2 WHERE Kind='Table' AND State='PendingLocal' AND LastError='Requeued after local table engine upgrade.')
              AND Queue='Review' AND State='Pending';
            """;
        jobs.Parameters.AddWithValue("$now", now);
        if (await jobs.ExecuteNonQueryAsync(cancellationToken) != changed)
            throw new InvalidOperationException("Table review requeue did not update every job.");
        await transaction.CommitAsync(cancellationToken);
        return changed;
    }

    /// <summary>Retries only local table drafts that are missing the required Paddle
    /// structure score; complete review drafts are deliberately preserved.</summary>
    public async Task<int> RequeueIncompleteTableDraftsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        var now = DateTimeOffset.UtcNow.ToString("O");
        var artifacts = connection.CreateCommand();
        artifacts.Transaction = transaction;
        artifacts.CommandText = """
            UPDATE EvidenceArtifactsV2
            SET State='PendingLocal',Markdown=NULL,Latex=NULL,
                DraftMarkdown=NULL,DraftLatex=NULL,DraftHtml=NULL,
                DraftConfidence=NULL,DraftStructureConfidence=NULL,
                Confidence=NULL,Method=NULL,WorkerVersion=NULL,Reviewer=NULL,
                ReviewedUtc=NULL,LastError='Requeued because Paddle structure draft was missing.',UpdatedUtc=$now
            WHERE Kind='Table' AND State='NeedsReview' AND Method='LocalDraft'
              AND DraftStructureConfidence IS NULL
              AND ContentHash IN (SELECT ContentHash FROM EvidenceJobsV2 WHERE Queue='Review' AND State='Pending');
            """;
        artifacts.Parameters.AddWithValue("$now", now);
        var changed = await artifacts.ExecuteNonQueryAsync(cancellationToken);
        var jobs = connection.CreateCommand();
        jobs.Transaction = transaction;
        jobs.CommandText = """
            UPDATE EvidenceJobsV2
            SET Queue='Local',State='Pending',LeaseToken=NULL,LeaseExpiresUtc=NULL,UpdatedUtc=$now
            WHERE ContentHash IN (SELECT ContentHash FROM EvidenceArtifactsV2 WHERE Kind='Table' AND State='PendingLocal' AND LastError='Requeued because Paddle structure draft was missing.')
              AND Queue='Review' AND State='Pending';
            """;
        jobs.Parameters.AddWithValue("$now", now);
        if (await jobs.ExecuteNonQueryAsync(cancellationToken) != changed)
            throw new InvalidOperationException("Incomplete table draft retry did not update every job.");
        await transaction.CommitAsync(cancellationToken);
        return changed;
    }

    /// <summary>Recovers leases after a confirmed terminated local worker process.</summary>
    public async Task<int> RecoverInterruptedLocalOcrLeasesAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "UPDATE EvidenceJobsV2 SET State='Pending',LeaseToken=NULL,LeaseExpiresUtc=NULL,UpdatedUtc=$now WHERE Queue='Local' AND State='Running' AND LeaseToken LIKE 'local-ocr:%'";
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Returns generic review items for local layout triage. This is read-only;
    /// only a positive table gate result may move an item into the local OCR queue.</summary>
    public async Task<IReadOnlyList<V2EvidenceArtifactRef>> GetPendingGenericReviewAsync(int count, CancellationToken cancellationToken = default)
    {
        if (count is < 1 or > 500) throw new ArgumentOutOfRangeException(nameof(count));
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT a.ContentHash,a.ImagePath
            FROM EvidenceArtifactsV2 a
            JOIN EvidenceJobsV2 j ON j.ContentHash=a.ContentHash
            WHERE a.Kind='Generic' AND a.State='NeedsReview' AND a.TriageUtc IS NULL AND j.Queue='Review' AND j.State='Pending'
            ORDER BY j.UpdatedUtc,a.ContentHash LIMIT $count;
            """;
        command.Parameters.AddWithValue("$count", count);
        var items = new List<V2EvidenceArtifactRef>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) items.Add(new V2EvidenceArtifactRef(reader.GetString(0), reader.GetString(1)));
        return items;
    }

    /// <summary>Moves only a positively detected grid image from Generic review to the
    /// local table OCR queue. It remains unverified evidence until later review.</summary>
    public async Task QueueGenericAsLocalTableAsync(string contentHash, double confidence, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        var now = DateTimeOffset.UtcNow.ToString("O");
        var artifact = connection.CreateCommand();
        artifact.Transaction = transaction;
        artifact.CommandText = "UPDATE EvidenceArtifactsV2 SET Kind='Table',State='PendingLocal',Confidence=$confidence,Method='LocalLayoutGate',TriageUtc=$now,LastError=NULL,UpdatedUtc=$now WHERE ContentHash=$hash AND Kind='Generic' AND State='NeedsReview'";
        artifact.Parameters.AddWithValue("$confidence", confidence);
        artifact.Parameters.AddWithValue("$now", now);
        artifact.Parameters.AddWithValue("$hash", contentHash);
        if (await artifact.ExecuteNonQueryAsync(cancellationToken) != 1) throw new InvalidOperationException("Generic review item is no longer eligible for table triage.");
        var job = connection.CreateCommand();
        job.Transaction = transaction;
        job.CommandText = "UPDATE EvidenceJobsV2 SET Queue='Local',State='Pending',LeaseToken=NULL,LeaseExpiresUtc=NULL,UpdatedUtc=$now WHERE ContentHash=$hash AND Queue='Review' AND State='Pending'";
        job.Parameters.AddWithValue("$now", now); job.Parameters.AddWithValue("$hash", contentHash);
        if (await job.ExecuteNonQueryAsync(cancellationToken) != 1) throw new InvalidOperationException("Generic review job is no longer eligible for table triage.");
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>Records that a local layout gate inspected a generic image but found no
    /// table grid. The item deliberately remains in the review queue.</summary>
    public async Task MarkGenericTriageCompleteAsync(string contentHash, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "UPDATE EvidenceArtifactsV2 SET TriageUtc=$now,UpdatedUtc=$now WHERE ContentHash=$hash AND Kind='Generic' AND State='NeedsReview' AND TriageUtc IS NULL";
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$hash", contentHash);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task VerifyAsync(string contentHash, string reviewer, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reviewer);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE EvidenceArtifactsV2
            SET State='Verified',Method='CodexVerified',Reviewer=$reviewer,ReviewedUtc=$now,UpdatedUtc=$now
            WHERE ContentHash=$hash AND State='CandidateLocal' AND ((Markdown IS NOT NULL AND Latex IS NULL) OR (Markdown IS NULL AND Latex IS NOT NULL));
            """;
        command.Parameters.AddWithValue("$reviewer", reviewer);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$hash", contentHash);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1) throw new InvalidOperationException("只能核验结构完整的本地候选结果。");
    }

    public async Task<int> RouteUnverifiedTablesToReviewAsync(string reason, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        var now = DateTimeOffset.UtcNow.ToString("O");
        var artifacts = connection.CreateCommand();
        artifacts.Transaction = transaction;
        artifacts.CommandText = "UPDATE EvidenceArtifactsV2 SET State='NeedsReview',Markdown=NULL,Latex=NULL,Confidence=NULL,Method='GptReviewQueued',WorkerVersion=NULL,LastError=$reason,UpdatedUtc=$now WHERE Kind='Table' AND State IN ('PendingLocal','RunningLocal','CandidateLocal')";
        artifacts.Parameters.AddWithValue("$reason", reason);
        artifacts.Parameters.AddWithValue("$now", now);
        var changed = await artifacts.ExecuteNonQueryAsync(cancellationToken);
        var jobs = connection.CreateCommand();
        jobs.Transaction = transaction;
        jobs.CommandText = "UPDATE EvidenceJobsV2 SET Queue='Review',State='Pending',LeaseToken=NULL,LeaseExpiresUtc=NULL,UpdatedUtc=$now WHERE ContentHash IN (SELECT ContentHash FROM EvidenceArtifactsV2 WHERE Kind='Table' AND State='NeedsReview' AND Method='GptReviewQueued')";
        jobs.Parameters.AddWithValue("$now", now);
        await jobs.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return changed;
    }

    public async Task<int> RouteUnverifiedFormulasToReviewAsync(string reason, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        var now = DateTimeOffset.UtcNow.ToString("O");
        var artifacts = connection.CreateCommand();
        artifacts.Transaction = transaction;
        artifacts.CommandText = """
            UPDATE EvidenceArtifactsV2
            SET State='NeedsReview',Markdown=NULL,Latex=NULL,Confidence=NULL,
                Method='GptFormulaQueued',WorkerVersion=NULL,LastError=$reason,UpdatedUtc=$now
            WHERE Kind='Formula' AND State IN ('PendingLocal','RunningLocal','CandidateLocal');
            """;
        artifacts.Parameters.AddWithValue("$reason", reason);
        artifacts.Parameters.AddWithValue("$now", now);
        var changed = await artifacts.ExecuteNonQueryAsync(cancellationToken);
        var jobs = connection.CreateCommand();
        jobs.Transaction = transaction;
        jobs.CommandText = """
            UPDATE EvidenceJobsV2
            SET Queue='Review',State='Pending',LeaseToken=NULL,LeaseExpiresUtc=NULL,UpdatedUtc=$now
            WHERE ContentHash IN (
              SELECT ContentHash FROM EvidenceArtifactsV2
              WHERE Kind='Formula' AND State='NeedsReview'
            ) AND State <> 'Done';
            """;
        jobs.Parameters.AddWithValue("$now", now);
        await jobs.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return changed;
    }

    /// <summary>Moves an unsuccessful or low-confidence local run to the review queue.</summary>
    public async Task SendLocalRunToReviewAsync(string contentHash, string leaseToken, string reason, string? draftMarkdown = null, string? draftLatex = null, string? draftHtml = null, double? draftConfidence = null, double? draftStructureConfidence = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        var now = DateTimeOffset.UtcNow.ToString("O");
        var artifact = connection.CreateCommand();
        artifact.Transaction = transaction;
        artifact.CommandText = "UPDATE EvidenceArtifactsV2 SET State='NeedsReview',Markdown=NULL,Latex=NULL,DraftMarkdown=$draftMarkdown,DraftLatex=$draftLatex,DraftHtml=$draftHtml,DraftConfidence=$draftConfidence,DraftStructureConfidence=$draftStructureConfidence,Confidence=NULL,Method='LocalDraft',WorkerVersion='local-worker-v2',LastError=$reason,UpdatedUtc=$now WHERE ContentHash=$hash AND State='PendingLocal'";
        artifact.Parameters.AddWithValue("$reason", reason);
        artifact.Parameters.AddWithValue("$draftMarkdown", (object?)draftMarkdown ?? DBNull.Value);
        artifact.Parameters.AddWithValue("$draftLatex", (object?)draftLatex ?? DBNull.Value);
        artifact.Parameters.AddWithValue("$draftHtml", (object?)draftHtml ?? DBNull.Value);
        artifact.Parameters.AddWithValue("$draftConfidence", (object?)draftConfidence ?? DBNull.Value);
        artifact.Parameters.AddWithValue("$draftStructureConfidence", (object?)draftStructureConfidence ?? DBNull.Value);
        artifact.Parameters.AddWithValue("$now", now);
        artifact.Parameters.AddWithValue("$hash", contentHash);
        if (await artifact.ExecuteNonQueryAsync(cancellationToken) != 1) throw new InvalidOperationException("Only a pending local artifact can be sent to review.");
        var job = connection.CreateCommand();
        job.Transaction = transaction;
        job.CommandText = "UPDATE EvidenceJobsV2 SET Queue='Review',State='Pending',LeaseToken=NULL,LeaseExpiresUtc=NULL,UpdatedUtc=$now WHERE ContentHash=$hash AND Queue='Local' AND State='Running' AND LeaseToken=$token";
        job.Parameters.AddWithValue("$now", now);
        job.Parameters.AddWithValue("$hash", contentHash);
        job.Parameters.AddWithValue("$token", leaseToken);
        if (await job.ExecuteNonQueryAsync(cancellationToken) != 1) throw new InvalidOperationException("Local evidence lease is missing or expired.");
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task VerifyReviewAsync(string contentHash, string leaseToken, string reviewer, string? markdown, string? latex, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reviewer);
        if (string.IsNullOrWhiteSpace(markdown) == string.IsNullOrWhiteSpace(latex)) throw new ArgumentException("Review must submit exactly one Markdown table or LaTeX formula.");
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        var now = DateTimeOffset.UtcNow.ToString("O");
        var artifact = connection.CreateCommand();
        artifact.Transaction = transaction;
        artifact.CommandText = "UPDATE EvidenceArtifactsV2 SET State='Verified',Markdown=$markdown,Latex=$latex,Confidence=1.0,Method='CodexVerified',Reviewer=$reviewer,ReviewedUtc=$now,LastError=NULL,UpdatedUtc=$now WHERE ContentHash=$hash AND State='NeedsReview' AND ((Kind='Table' AND $markdown IS NOT NULL) OR (Kind='Formula' AND $latex IS NOT NULL))";
        artifact.Parameters.AddWithValue("$markdown", (object?)markdown ?? DBNull.Value);
        artifact.Parameters.AddWithValue("$latex", (object?)latex ?? DBNull.Value);
        artifact.Parameters.AddWithValue("$reviewer", reviewer);
        artifact.Parameters.AddWithValue("$now", now);
        artifact.Parameters.AddWithValue("$hash", contentHash);
        if (await artifact.ExecuteNonQueryAsync(cancellationToken) != 1) throw new InvalidOperationException("Review result does not match a reviewable evidence type.");
        var job = connection.CreateCommand();
        job.Transaction = transaction;
        job.CommandText = "UPDATE EvidenceJobsV2 SET State='Done',LeaseToken=NULL,LeaseExpiresUtc=NULL,UpdatedUtc=$now WHERE ContentHash=$hash AND Queue='Review' AND State='Running' AND LeaseToken=$token";
        job.Parameters.AddWithValue("$now", now);
        job.Parameters.AddWithValue("$hash", contentHash);
        job.Parameters.AddWithValue("$token", leaseToken);
        if (await job.ExecuteNonQueryAsync(cancellationToken) != 1) throw new InvalidOperationException("Review lease is missing or expired.");
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task ClassifyReviewAsDiagramAsync(string contentHash, string leaseToken, string reviewer, string note, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reviewer);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        var now = DateTimeOffset.UtcNow.ToString("O");
        var artifact = connection.CreateCommand();
        artifact.Transaction = transaction;
        artifact.CommandText = "UPDATE EvidenceArtifactsV2 SET Kind='Diagram',State='ClassifiedDiagram',Markdown=NULL,Latex=NULL,Confidence=NULL,Method='CodexClassifiedDiagram',Reviewer=$reviewer,ReviewedUtc=$now,LastError=$note,UpdatedUtc=$now WHERE ContentHash=$hash AND State='NeedsReview'";
        artifact.Parameters.AddWithValue("$reviewer", reviewer);
        artifact.Parameters.AddWithValue("$note", note ?? string.Empty);
        artifact.Parameters.AddWithValue("$now", now);
        artifact.Parameters.AddWithValue("$hash", contentHash);
        if (await artifact.ExecuteNonQueryAsync(cancellationToken) != 1) throw new InvalidOperationException("Only a review item can be classified as a diagram.");
        var job = connection.CreateCommand();
        job.Transaction = transaction;
        job.CommandText = "UPDATE EvidenceJobsV2 SET State='Done',LeaseToken=NULL,LeaseExpiresUtc=NULL,UpdatedUtc=$now WHERE ContentHash=$hash AND Queue='Review' AND State='Running' AND LeaseToken=$token";
        job.Parameters.AddWithValue("$now", now);
        job.Parameters.AddWithValue("$hash", contentHash);
        job.Parameters.AddWithValue("$token", leaseToken);
        if (await job.ExecuteNonQueryAsync(cancellationToken) != 1) throw new InvalidOperationException("Review lease is missing or expired.");
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>Closes a normal review item without publishing transcribed evidence, while preserving its image references.</summary>
    public async Task RetainReviewAsSourceOnlyAsync(string contentHash, string leaseToken, string reviewer, string reason, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentHash);
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(reviewer);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        var now = DateTimeOffset.UtcNow.ToString("O");
        var artifact = connection.CreateCommand();
        artifact.Transaction = transaction;
        artifact.CommandText = "UPDATE EvidenceArtifactsV2 SET State='Rejected',Markdown=NULL,Latex=NULL,Confidence=NULL,HumanReviewRequired=0,Method='CodexReviewRetainedSourceOnly',Reviewer=$reviewer,ReviewedUtc=$now,TriageUtc=$now,LastError=$reason,UpdatedUtc=$now WHERE ContentHash=$hash AND State='NeedsReview'";
        artifact.Parameters.AddWithValue("$reviewer", reviewer);
        artifact.Parameters.AddWithValue("$reason", reason);
        artifact.Parameters.AddWithValue("$now", now);
        artifact.Parameters.AddWithValue("$hash", contentHash);
        if (await artifact.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException("Only a review item can be retained as source-only.");
        var job = connection.CreateCommand();
        job.Transaction = transaction;
        job.CommandText = "UPDATE EvidenceJobsV2 SET State='Done',LeaseToken=NULL,LeaseExpiresUtc=NULL,UpdatedUtc=$now WHERE ContentHash=$hash AND Queue='Review' AND State='Running' AND LeaseToken=$token";
        job.Parameters.AddWithValue("$now", now);
        job.Parameters.AddWithValue("$hash", contentHash);
        job.Parameters.AddWithValue("$token", leaseToken);
        if (await job.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException("Review lease is missing or expired.");
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task ClassifyGenericReviewAsync(
        string contentHash,
        string leaseToken,
        string reviewer,
        string classification,
        string reason,
        string? content,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentHash);
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(reviewer);
        ArgumentException.ThrowIfNullOrWhiteSpace(classification);
        var normalized = classification.Trim().ToLowerInvariant();
        if (normalized is not ("table" or "formula" or "diagram" or "ignore"))
            throw new ArgumentOutOfRangeException(nameof(classification), "Generic classification must be Table, Formula, Diagram, or Ignore.");
        if (normalized is "table" or "formula" && string.IsNullOrWhiteSpace(content))
            throw new ArgumentException("Table and Formula classifications must include complete transcribed content.", nameof(content));

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        var now = DateTimeOffset.UtcNow.ToString("O");
        var artifact = connection.CreateCommand();
        artifact.Transaction = transaction;
        artifact.CommandText = normalized switch
        {
            "table" => "UPDATE EvidenceArtifactsV2 SET Kind='Table',State='Verified',Markdown=$content,Latex=NULL,Confidence=1.0,HumanReviewRequired=0,Method='GptClassifiedAndVerifiedTable',Reviewer=$reviewer,ReviewedUtc=$now,TriageUtc=$now,LastError=$reason,UpdatedUtc=$now WHERE ContentHash=$hash AND Kind='Generic' AND State='NeedsReview'",
            "formula" => "UPDATE EvidenceArtifactsV2 SET Kind='Formula',State='Verified',Markdown=NULL,Latex=$content,DraftLatex=NULL,Confidence=1.0,DraftConfidence=NULL,HumanReviewRequired=0,Method='GptFormulaPublished',Reviewer=$reviewer,ReviewedUtc=$now,TriageUtc=$now,LastError=$reason,UpdatedUtc=$now WHERE ContentHash=$hash AND Kind='Generic' AND State='NeedsReview'",
            "diagram" => "UPDATE EvidenceArtifactsV2 SET Kind='Diagram',State='ClassifiedDiagram',Markdown=NULL,Latex=NULL,Confidence=NULL,HumanReviewRequired=0,Method='GptClassifiedDiagram',Reviewer=$reviewer,ReviewedUtc=$now,TriageUtc=$now,LastError=$reason,UpdatedUtc=$now WHERE ContentHash=$hash AND Kind='Generic' AND State='NeedsReview'",
            _ => "UPDATE EvidenceArtifactsV2 SET State='Rejected',Markdown=NULL,Latex=NULL,Confidence=NULL,HumanReviewRequired=0,Method='GptClassifiedIgnore',Reviewer=$reviewer,ReviewedUtc=$now,TriageUtc=$now,LastError=$reason,UpdatedUtc=$now WHERE ContentHash=$hash AND Kind='Generic' AND State='NeedsReview'"
        };
        artifact.Parameters.AddWithValue("$reviewer", reviewer);
        artifact.Parameters.AddWithValue("$reason", reason ?? string.Empty);
        artifact.Parameters.AddWithValue("$content", (object?)content ?? DBNull.Value);
        artifact.Parameters.AddWithValue("$now", now);
        artifact.Parameters.AddWithValue("$hash", contentHash);
        if (await artifact.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException("Only a leased Generic review item can be classified.");

        var job = connection.CreateCommand();
        job.Transaction = transaction;
        job.CommandText = "UPDATE EvidenceJobsV2 SET State='Done',LeaseToken=NULL,LeaseExpiresUtc=NULL,UpdatedUtc=$now WHERE ContentHash=$hash AND Queue='Review' AND State='Running' AND LeaseToken=$token";
        job.Parameters.AddWithValue("$now", now);
        job.Parameters.AddWithValue("$hash", contentHash);
        job.Parameters.AddWithValue("$token", leaseToken);
        if (await job.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException("Generic review lease is missing or expired.");

        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// Resolves an item that was deliberately held for human review after both automated passes.
    /// This is intentionally narrower than the normal review path: it can only change a rejected
    /// Generic artifact flagged <c>HumanReviewRequired</c>, and records a durable disposition.
    /// </summary>
    public async Task ResolveHumanReviewAsync(
        string contentHash,
        string reviewer,
        string disposition,
        string reason,
        string? content,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentHash);
        ArgumentException.ThrowIfNullOrWhiteSpace(reviewer);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        var normalized = disposition.Trim().ToLowerInvariant();
        if (normalized is not ("table" or "formula" or "diagram" or "retain"))
            throw new ArgumentOutOfRangeException(nameof(disposition), "Human-review disposition must be Table, Formula, Diagram, or Retain.");
        if (normalized is "table" or "formula" && string.IsNullOrWhiteSpace(content))
            throw new ArgumentException("Table and Formula dispositions require complete transcribed content.", nameof(content));

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        var now = DateTimeOffset.UtcNow.ToString("O");
        var artifact = connection.CreateCommand();
        artifact.Transaction = transaction;
        artifact.CommandText = normalized switch
        {
            "table" => "UPDATE EvidenceArtifactsV2 SET Kind='Table',State='Verified',Markdown=$content,Latex=NULL,Confidence=1.0,HumanReviewRequired=0,Method='CodexHumanResolvedTable',Reviewer=$reviewer,ReviewedUtc=$now,TriageUtc=$now,LastError=$reason,UpdatedUtc=$now WHERE ContentHash=$hash AND Kind='Generic' AND State='Rejected' AND HumanReviewRequired=1",
            "formula" => "UPDATE EvidenceArtifactsV2 SET Kind='Formula',State='Verified',Markdown=NULL,Latex=$content,Confidence=1.0,HumanReviewRequired=0,Method='CodexHumanResolvedFormula',Reviewer=$reviewer,ReviewedUtc=$now,TriageUtc=$now,LastError=$reason,UpdatedUtc=$now WHERE ContentHash=$hash AND Kind='Generic' AND State='Rejected' AND HumanReviewRequired=1",
            "diagram" => "UPDATE EvidenceArtifactsV2 SET Kind='Diagram',State='ClassifiedDiagram',Markdown=NULL,Latex=NULL,Confidence=NULL,HumanReviewRequired=0,Method='CodexHumanResolvedDiagram',Reviewer=$reviewer,ReviewedUtc=$now,TriageUtc=$now,LastError=$reason,UpdatedUtc=$now WHERE ContentHash=$hash AND Kind='Generic' AND State='Rejected' AND HumanReviewRequired=1",
            _ => "UPDATE EvidenceArtifactsV2 SET State='Rejected',Markdown=NULL,Latex=NULL,Confidence=NULL,HumanReviewRequired=0,Method='CodexHumanRetainedSourceOnly',Reviewer=$reviewer,ReviewedUtc=$now,TriageUtc=$now,LastError=$reason,UpdatedUtc=$now WHERE ContentHash=$hash AND Kind='Generic' AND State='Rejected' AND HumanReviewRequired=1"
        };
        artifact.Parameters.AddWithValue("$reviewer", reviewer);
        artifact.Parameters.AddWithValue("$reason", reason);
        artifact.Parameters.AddWithValue("$content", (object?)content ?? DBNull.Value);
        artifact.Parameters.AddWithValue("$now", now);
        artifact.Parameters.AddWithValue("$hash", contentHash);
        if (await artifact.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException("Only a rejected Generic artifact explicitly awaiting human review can be resolved.");

        var job = connection.CreateCommand();
        job.Transaction = transaction;
        job.CommandText = "UPDATE EvidenceJobsV2 SET State='Done',LeaseToken=NULL,LeaseExpiresUtc=NULL,UpdatedUtc=$now WHERE ContentHash=$hash";
        job.Parameters.AddWithValue("$now", now);
        job.Parameters.AddWithValue("$hash", contentHash);
        await job.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<int> QuarantineGptClassifiedFormulasAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        var now = DateTimeOffset.UtcNow.ToString("O");
        var artifacts = connection.CreateCommand();
        artifacts.Transaction = transaction;
        artifacts.CommandText = """
            UPDATE EvidenceArtifactsV2
            SET State='NeedsReview',DraftLatex=Latex,Latex=NULL,Confidence=NULL,
                DraftConfidence=1.0,Method='GptFormulaDraft',
                LastError='GPT formula transcription requires symbol-level review.',
                UpdatedUtc=$now
            WHERE Kind='Formula' AND State='Verified'
              AND Method='GptClassifiedAndVerifiedFormula';
            """;
        artifacts.Parameters.AddWithValue("$now", now);
        var changed = await artifacts.ExecuteNonQueryAsync(cancellationToken);
        var jobs = connection.CreateCommand();
        jobs.Transaction = transaction;
        jobs.CommandText = """
            UPDATE EvidenceJobsV2
            SET Queue='Review',State='Pending',LeaseToken=NULL,LeaseExpiresUtc=NULL,UpdatedUtc=$now
            WHERE ContentHash IN (
              SELECT ContentHash FROM EvidenceArtifactsV2
              WHERE Kind='Formula' AND State='NeedsReview' AND Method='GptFormulaDraft'
            );
            """;
        jobs.Parameters.AddWithValue("$now", now);
        await jobs.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return changed;
    }

    public async Task<int> PublishGptFormulaDraftsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        var now = DateTimeOffset.UtcNow.ToString("O");
        var artifacts = connection.CreateCommand();
        artifacts.Transaction = transaction;
        artifacts.CommandText = """
            UPDATE EvidenceArtifactsV2
            SET State='Verified',Latex=DraftLatex,DraftLatex=NULL,Confidence=1.0,
                DraftConfidence=NULL,Method='GptFormulaPublished',
                Reviewer='User-approved GPT formula draft publication',
                ReviewedUtc=$now,UpdatedUtc=$now
            WHERE Kind='Formula' AND State='NeedsReview' AND Method='GptFormulaDraft'
              AND DraftLatex IS NOT NULL AND length(trim(DraftLatex)) > 0;
            """;
        artifacts.Parameters.AddWithValue("$now", now);
        var changed = await artifacts.ExecuteNonQueryAsync(cancellationToken);
        var jobs = connection.CreateCommand();
        jobs.Transaction = transaction;
        jobs.CommandText = """
            UPDATE EvidenceJobsV2
            SET Queue='Review',State='Done',LeaseToken=NULL,LeaseExpiresUtc=NULL,UpdatedUtc=$now
            WHERE ContentHash IN (
              SELECT ContentHash FROM EvidenceArtifactsV2
              WHERE Kind='Formula' AND State='Verified' AND Method='GptFormulaPublished'
            );
            """;
        jobs.Parameters.AddWithValue("$now", now);
        await jobs.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return changed;
    }

    public async Task ReclassifyReviewAsFormulaAsync(string contentHash, string leaseToken, string reviewer, string note, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reviewer);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        var now = DateTimeOffset.UtcNow.ToString("O");
        var artifact = connection.CreateCommand();
        artifact.Transaction = transaction;
        artifact.CommandText = "UPDATE EvidenceArtifactsV2 SET Kind='Formula',State='NeedsReview',Markdown=NULL,Latex=NULL,Confidence=NULL,Method='CodexReclassifiedFormula',Reviewer=$reviewer,ReviewedUtc=$now,LastError=$note,UpdatedUtc=$now WHERE ContentHash=$hash AND Kind='Table' AND State='NeedsReview'";
        artifact.Parameters.AddWithValue("$reviewer", reviewer);
        artifact.Parameters.AddWithValue("$note", note ?? string.Empty);
        artifact.Parameters.AddWithValue("$now", now);
        artifact.Parameters.AddWithValue("$hash", contentHash);
        if (await artifact.ExecuteNonQueryAsync(cancellationToken) != 1) throw new InvalidOperationException("Only a review table can be reclassified as a formula.");
        var job = connection.CreateCommand();
        job.Transaction = transaction;
        job.CommandText = "UPDATE EvidenceJobsV2 SET Queue='Review',State='Pending',LeaseToken=NULL,LeaseExpiresUtc=NULL,UpdatedUtc=$now WHERE ContentHash=$hash AND Queue='Review' AND State='Running' AND LeaseToken=$token";
        job.Parameters.AddWithValue("$now", now);
        job.Parameters.AddWithValue("$hash", contentHash);
        job.Parameters.AddWithValue("$token", leaseToken);
        if (await job.ExecuteNonQueryAsync(cancellationToken) != 1) throw new InvalidOperationException("Review lease is missing or expired.");
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<V2EvidenceSummary> GetSummaryAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
              (SELECT COUNT(*) FROM EvidenceArtifactsV2),
              (SELECT COUNT(*) FROM EvidenceArtifactsV2 WHERE State='Verified'),
              (SELECT COUNT(*) FROM EvidenceArtifactsV2 WHERE State='CandidateLocal'),
              (SELECT COUNT(*) FROM EvidenceArtifactsV2 WHERE State='ClassifiedDiagram'),
              (SELECT COUNT(*) FROM EvidenceArtifactsV2 WHERE State IN ('PendingLocal','RunningLocal')),
              (SELECT COUNT(*) FROM EvidenceArtifactsV2 WHERE State='NeedsReview'),
              (SELECT COUNT(*) FROM EvidenceArtifactsV2 WHERE State='MissingSource'),
              (SELECT COUNT(*) FROM EvidenceArtifactsV2 WHERE HumanReviewRequired=1);
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new V2EvidenceSummary(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4), reader.GetInt32(5), reader.GetInt32(6), reader.GetInt32(7));
    }

    public async Task<int> RepairUtf8MojibakeTablesAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var select = connection.CreateCommand();
        select.CommandText = "SELECT ContentHash,Markdown FROM EvidenceArtifactsV2 WHERE Kind='Table' AND State='Verified' AND Method='CodexVerified' AND Markdown IS NOT NULL";
        var repairs = new List<(string Hash, string Markdown)>();
        await using (var reader = await select.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var text = reader.GetString(1);
                if (text.Any(character => character > '\u00ff')) continue;
                var repaired = Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(text));
                var containsCjk = repaired.Any(character => character is >= '\u3400' and <= '\u9fff');
                if (!repaired.Contains('\uFFFD') &&
                    containsCjk &&
                    !string.Equals(repaired, text, StringComparison.Ordinal))
                {
                    repairs.Add((reader.GetString(0), repaired));
                }
            }
        }
        await using var transaction = connection.BeginTransaction();
        foreach (var repair in repairs)
        {
            var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = "UPDATE EvidenceArtifactsV2 SET Markdown=$markdown,UpdatedUtc=$now WHERE ContentHash=$hash AND Kind='Table' AND State='Verified'";
            update.Parameters.AddWithValue("$markdown", repair.Markdown);
            update.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            update.Parameters.AddWithValue("$hash", repair.Hash);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return repairs.Count;
    }

    public async Task<IReadOnlyList<V2VerifiedEvidence>> GetVerifiedEvidenceAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT a.ContentHash,a.Kind,a.Markdown,a.Latex,r.DocumentId,r.SourcePath,r.Anchor,r.Caption
            FROM EvidenceArtifactsV2 a
            JOIN EvidenceReferencesV2 r ON r.ContentHash=a.ContentHash
            WHERE a.State='Verified'
            ORDER BY a.ContentHash,r.Id;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var grouped = new Dictionary<string, (EvidenceKindV2 Kind, string? Markdown, string? Latex, List<V2EvidenceReference> References)>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var hash = reader.GetString(0);
            if (!grouped.TryGetValue(hash, out var item))
            {
                item = (Enum.Parse<EvidenceKindV2>(reader.GetString(1)), reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3), []);
                grouped.Add(hash, item);
            }
            item.References.Add(new V2EvidenceReference(reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetString(7)));
        }
        return grouped.Select(item => new V2VerifiedEvidence(item.Key, item.Value.Kind, item.Value.Markdown, item.Value.Latex, item.Value.References)).ToList();
    }

    public async Task<V2VerifiedEvidence?> GetVerifiedEvidenceAsync(string contentHash, CancellationToken cancellationToken = default)
    {
        ValidateHash(contentHash);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT a.Kind,a.Markdown,a.Latex,r.DocumentId,r.SourcePath,r.Anchor,r.Caption
            FROM EvidenceArtifactsV2 a
            JOIN EvidenceReferencesV2 r ON r.ContentHash=a.ContentHash
            WHERE a.State='Verified' AND a.ContentHash=$hash
            ORDER BY r.Id;
            """;
        command.Parameters.AddWithValue("$hash", contentHash);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        EvidenceKindV2? kind = null;
        string? markdown = null;
        string? latex = null;
        var references = new List<V2EvidenceReference>();
        while (await reader.ReadAsync(cancellationToken))
        {
            kind ??= Enum.Parse<EvidenceKindV2>(reader.GetString(0));
            markdown ??= reader.IsDBNull(1) ? null : reader.GetString(1);
            latex ??= reader.IsDBNull(2) ? null : reader.GetString(2);
            references.Add(new V2EvidenceReference(reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetString(6)));
        }
        return kind is null ? null : new V2VerifiedEvidence(contentHash, kind.Value, markdown, latex, references);
    }

    private static void ValidateHash(string contentHash)
    {
        if (contentHash.Length != 64 || !contentHash.All(Uri.IsHexDigit)) throw new ArgumentException("内容哈希必须是64位十六进制 SHA-256。", nameof(contentHash));
    }
}

public enum EvidenceKindV2 { Table, Formula, Diagram, Generic }

public sealed record V2EvidenceSummary(int Artifacts, int Verified, int Candidates, int Diagrams, int PendingLocal, int PendingReview, int MissingSource, int HumanReviewRequired = 0);

public enum GenericReviewDisposition { SecondPassQueued, NeedsHumanReview }

public sealed record V2EvidenceLease(
    string ContentHash,
    EvidenceKindV2 Kind,
    string ImagePath,
    string LeaseToken,
    DateTimeOffset ExpiresUtc,
    string? DraftMarkdown = null,
    string? DraftLatex = null,
    string? DraftHtml = null,
    double? DraftConfidence = null,
    double? DraftStructureConfidence = null,
    string? LastError = null,
    int ReviewAttempt = 0);
public sealed record V2EvidenceArtifactRef(string ContentHash, string ImagePath);
public sealed record V2EvidenceReference(string DocumentId, string SourcePath, string Anchor, string Caption);
public sealed record V2VerifiedEvidence(string ContentHash, EvidenceKindV2 Kind, string? Markdown, string? Latex, IReadOnlyList<V2EvidenceReference> References);
