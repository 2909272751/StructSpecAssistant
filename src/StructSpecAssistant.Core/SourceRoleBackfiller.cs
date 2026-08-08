using Microsoft.Data.Sqlite;

namespace StructSpecAssistant.Core;

/// <summary>一次回填的执行报告：按角色计数 + 处理后剩余 Unknown 数量。</summary>
public sealed record SourceRoleBackfillReport(
    bool DryRun,
    int ClausesProcessed,
    int PagesProcessed,
    IReadOnlyDictionary<string, int> ByRole,
    int UnknownRemaining);

/// <summary>
/// 只针对现有库的幂等 SourceRole 回填。分类优先级：
/// 1) “条文说明”目录边界（路径含说明段）优先于内容启发式；
/// 2) 明确修订说明 / 征求意见 / 废止历史按关键词归类；
/// 3) 内容启发式只作后备：有具体条文的页面无任何标记时归 Normative，
///    无条文的整页（Pages）无法可靠判断时必须保留 Unknown；
/// 4) 严禁因父文件夹名含 [附条文说明] 就把整个合订源判成 Explanation——
///    本实现从不以 DocumentName / 文件夹名作为页面级唯一依据。
/// 幂等：只处理 SourceRole='Unknown' 的记录，已分类记录不被覆盖；
/// dry-run 只统计不写入；正式写入使用单事务，失败整体回滚。
/// </summary>
public sealed class SourceRoleBackfiller
{
    private static readonly string[] ExplanationMarkers = ["条文说明", "本条说明", "为什么这样规定", "为什么这么规定"];
    private static readonly string[] RevisionMarkers = ["修订说明", "局部修订", "修订条文"];
    private static readonly string[] DraftMarkers = ["征求意见", "草案", "送审稿"];
    private static readonly string[] HistoricalMarkers = ["废止", "历史版本", "历史版", "旧版"];

    public async Task<SourceRoleBackfillReport> BackfillAsync(
        string libraryRoot,
        bool dryRun,
        CancellationToken cancellationToken = default)
    {
        var databasePath = Path.Combine(Path.GetFullPath(libraryRoot), "library.sqlite");
        if (!File.Exists(databasePath))
            throw new FileNotFoundException("规范库中不存在 library.sqlite。", databasePath);
        // 正式回填先做幂等迁移；dry-run 必须保持数据库（包括 schema）完全只读。
        if (!dryRun)
            await new LibraryDatabase(databasePath).InitializeAsync(cancellationToken);

        var byRole = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var role in SourceRoles.AllRoles()) byRole[SourceRoles.ToDbValue(role)] = 0;

        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = dryRun ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite
        }.ToString());
        await connection.OpenAsync(cancellationToken);
        var hasClauseRole = await HasColumnAsync(connection, "Clauses", "SourceRole", cancellationToken);
        var hasPageRole = await HasColumnAsync(connection, "Pages", "SourceRole", cancellationToken);

        // Clauses：按 SourcePath 页面聚合判定（同一页面的条文共享同一角色）。
        var clauseBodyByPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var clauseIdToPath = new Dictionary<long, string>();
        var clauseSelect = connection.CreateCommand();
        clauseSelect.CommandText = $"SELECT Id, SourcePath, Body FROM Clauses {(hasClauseRole ? "WHERE SourceRole='Unknown'" : string.Empty)} ORDER BY Id;";
        await using (var reader = await clauseSelect.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var id = reader.GetInt64(0);
                var path = reader.GetString(1);
                clauseIdToPath[id] = path;
                clauseBodyByPath[path] = clauseBodyByPath.TryGetValue(path, out var existing)
                    ? $"{existing} {reader.GetString(2)}"
                    : reader.GetString(2);
            }
        }

        // Pages：每条记录独立判定（标题 + 正文）。
        var pageRows = new List<(long Id, string Title, string PlainText, string SourcePath)>();
        var pageSelect = connection.CreateCommand();
        pageSelect.CommandText = $"SELECT Id, Title, PlainText, SourcePath FROM Pages {(hasPageRole ? "WHERE SourceRole='Unknown'" : string.Empty)} ORDER BY Id;";
        await using (var reader = await pageSelect.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
                pageRows.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
        }

        // 合订 CHM 的目录树编码在文件名层级中：根页 foo_123.html 的子页均以 foo_123_ 开头。
        // 先从明确标题/正文识别角色根页，再让整棵子树继承；不能要求每条说明正文都重复出现“条文说明”。
        var roleRoots = pageRows
            .Select(row => (Prefix: Path.ChangeExtension(row.SourcePath, null)!, Role: Classify(row.Title, false)))
            .Where(item => item.Role is not null)
            .OrderByDescending(item => item.Prefix.Length)
            .ToArray();

        var clauseUpdates = new Dictionary<long, SourceRole>();
        foreach (var (id, path) in clauseIdToPath)
        {
            if (!clauseBodyByPath.ContainsKey(path)) continue;
            // 条文正文中可能引用“修订说明/征求意见稿”等词，不能据此改变来源身份。
            // 未落入明确目录角色树的可编号条文才按正式正文处理。
            var role = RoleFromTree(path, roleRoots) ?? SourceRole.Normative;
            clauseUpdates[id] = role;
            byRole[SourceRoles.ToDbValue(role)]++;
        }

        var pageUpdates = new List<(long Id, SourceRole Role)>();
        foreach (var (id, title, text, path) in pageRows)
        {
            var role = RoleFromTree(path, roleRoots) ?? Classify(title, isClausePage: false);
            if (role is null) continue;
            pageUpdates.Add((id, role.Value));
            byRole[SourceRoles.ToDbValue(role.Value)]++;
        }

        var currentUnknown = clauseIdToPath.Count + pageRows.Count;
        var plannedChanges = clauseUpdates.Count + pageUpdates.Count;
        var unknownRemaining = currentUnknown - plannedChanges;

        if (!dryRun && plannedChanges > 0)
        {
            await using var transaction = connection.BeginTransaction();
            foreach (var group in clauseUpdates.GroupBy(pair => pair.Value))
            {
                foreach (var chunk in group.Select(pair => pair.Key).Chunk(400))
                {
                    var update = connection.CreateCommand();
                    update.Transaction = transaction;
                    var placeholders = string.Join(",", chunk.Select((_, index) => $"$id{index}"));
                    update.CommandText = $"UPDATE Clauses SET SourceRole=$role WHERE SourceRole='Unknown' AND Id IN ({placeholders})";
                    update.Parameters.AddWithValue("$role", SourceRoles.ToDbValue(group.Key));
                    for (var index = 0; index < chunk.Length; index++)
                        update.Parameters.AddWithValue($"$id{index}", chunk[index]);
                    await update.ExecuteNonQueryAsync(cancellationToken);
                }
            }
            foreach (var group in pageUpdates.GroupBy(item => item.Role))
            {
                foreach (var chunk in group.Select(item => item.Id).Chunk(400))
                {
                    var update = connection.CreateCommand();
                    update.Transaction = transaction;
                    var placeholders = string.Join(",", chunk.Select((_, index) => $"$id{index}"));
                    update.CommandText = $"UPDATE Pages SET SourceRole=$role WHERE SourceRole='Unknown' AND Id IN ({placeholders})";
                    update.Parameters.AddWithValue("$role", SourceRoles.ToDbValue(group.Key));
                    for (var index = 0; index < chunk.Length; index++)
                        update.Parameters.AddWithValue($"$id{index}", chunk[index]);
                    await update.ExecuteNonQueryAsync(cancellationToken);
                }
            }
            await transaction.CommitAsync(cancellationToken);
        }

        return new SourceRoleBackfillReport(
            dryRun,
            clauseUpdates.Count,
            pageUpdates.Count,
            byRole,
            unknownRemaining);
    }

    /// <summary>
    /// 内容启发式判定。有具体条文的页面无任何标记时归 Normative；
    /// 无条文的整页（Pages）无可靠标记时必须返回 null 以保留 Unknown。
    /// </summary>
    private static SourceRole? Classify(string text, bool isClausePage)
    {
        if (ContainsAny(text, ExplanationMarkers)) return SourceRole.Explanation;
        if (ContainsAny(text, RevisionMarkers)) return SourceRole.Revision;
        if (ContainsAny(text, DraftMarkers)) return SourceRole.Draft;
        if (ContainsAny(text, HistoricalMarkers)) return SourceRole.Historical;
        return isClausePage ? SourceRole.Normative : null;
    }

    private static bool ContainsAny(string text, string[] markers) =>
        markers.Any(marker => text.Contains(marker, StringComparison.Ordinal));

    private static SourceRole? RoleFromTree(
        string sourcePath,
        IEnumerable<(string Prefix, SourceRole? Role)> roots) =>
        roots.FirstOrDefault(root => root.Role is not null &&
            (sourcePath.Equals(root.Prefix + ".html", StringComparison.OrdinalIgnoreCase) ||
             sourcePath.StartsWith(root.Prefix + "_", StringComparison.OrdinalIgnoreCase))).Role;

    private static async Task<bool> HasColumnAsync(
        SqliteConnection connection, string table, string column, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({table});";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            if (reader.GetString(1).Equals(column, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}
