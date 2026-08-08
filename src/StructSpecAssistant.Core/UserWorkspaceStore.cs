using Microsoft.Data.Sqlite;

namespace StructSpecAssistant.Core;

public sealed record ProjectProfile(string Name, string Conditions, DateTimeOffset UpdatedUtc);
public sealed record WorkspaceBookmark(string TargetKey, string Title, string Note, DateTimeOffset CreatedUtc);
public sealed record WorkspaceHistory(string Question, string Intent, string Summary, DateTimeOffset CreatedUtc);
public sealed record WorkspaceFeedback(string TargetKey, string Category, string Detail, DateTimeOffset CreatedUtc);
public sealed record ChecklistItem(string Id, string Text, string Status, string CitationId, DateTimeOffset UpdatedUtc);

/// <summary>Local user data, deliberately separate from the imported specification library.</summary>
public sealed class UserWorkspaceStore
{
    private readonly string _connectionString;

    public UserWorkspaceStore(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? throw new ArgumentException("用户数据路径无效。", nameof(path)));
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate }.ToString();
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS ProjectProfile(Id INTEGER PRIMARY KEY CHECK(Id=1), Name TEXT NOT NULL, Conditions TEXT NOT NULL, UpdatedUtc TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS Bookmarks(TargetKey TEXT PRIMARY KEY, Title TEXT NOT NULL, Note TEXT NOT NULL, CreatedUtc TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS QueryHistory(Id INTEGER PRIMARY KEY, Question TEXT NOT NULL, Intent TEXT NOT NULL, Summary TEXT NOT NULL, CreatedUtc TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS Feedback(Id INTEGER PRIMARY KEY, TargetKey TEXT NOT NULL, Category TEXT NOT NULL, Detail TEXT NOT NULL, CreatedUtc TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS Checklist(Id TEXT PRIMARY KEY, Text TEXT NOT NULL, Status TEXT NOT NULL, CitationId TEXT NOT NULL, UpdatedUtc TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS StandardPreferences(
                StandardKey TEXT PRIMARY KEY,
                IsSelected INTEGER NOT NULL DEFAULT 0,
                IsPinned INTEGER NOT NULL DEFAULT 0,
                CustomOrder INTEGER NOT NULL DEFAULT 2147483647,
                UseCount INTEGER NOT NULL DEFAULT 0,
                LastUsedUtc TEXT NULL);
            CREATE TABLE IF NOT EXISTS WorkspaceSettings(
                Key TEXT PRIMARY KEY,
                Value TEXT NOT NULL);
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<ProjectProfile?> GetProjectProfileAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString); await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand(); command.CommandText = "SELECT Name,Conditions,UpdatedUtc FROM ProjectProfile WHERE Id=1";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? new(reader.GetString(0), reader.GetString(1), DateTimeOffset.Parse(reader.GetString(2))) : null;
    }

    public async Task SaveProjectProfileAsync(string name, string conditions, CancellationToken cancellationToken = default)
    {
        await ExecuteAsync("INSERT INTO ProjectProfile(Id,Name,Conditions,UpdatedUtc) VALUES(1,$name,$conditions,$now) ON CONFLICT(Id) DO UPDATE SET Name=excluded.Name,Conditions=excluded.Conditions,UpdatedUtc=excluded.UpdatedUtc", cancellationToken,
            ("$name", name.Trim()), ("$conditions", conditions.Trim()), ("$now", DateTimeOffset.UtcNow.ToString("O")));
    }

    public async Task ToggleBookmarkAsync(WorkspaceBookmark bookmark, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString); await connection.OpenAsync(cancellationToken);
        var exists = connection.CreateCommand(); exists.CommandText = "SELECT EXISTS(SELECT 1 FROM Bookmarks WHERE TargetKey=$key)"; exists.Parameters.AddWithValue("$key", bookmark.TargetKey);
        if (Convert.ToInt64(await exists.ExecuteScalarAsync(cancellationToken)) != 0)
        {
            var delete = connection.CreateCommand(); delete.CommandText = "DELETE FROM Bookmarks WHERE TargetKey=$key"; delete.Parameters.AddWithValue("$key", bookmark.TargetKey); await delete.ExecuteNonQueryAsync(cancellationToken); return;
        }
        var insert = connection.CreateCommand();
        insert.CommandText = "INSERT INTO Bookmarks(TargetKey,Title,Note,CreatedUtc) VALUES($key,$title,$note,$now)";
        insert.Parameters.AddWithValue("$key", bookmark.TargetKey); insert.Parameters.AddWithValue("$title", bookmark.Title); insert.Parameters.AddWithValue("$note", bookmark.Note); insert.Parameters.AddWithValue("$now", bookmark.CreatedUtc.ToString("O"));
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<WorkspaceBookmark>> GetBookmarksAsync(CancellationToken cancellationToken = default) =>
        await ReadAsync("SELECT TargetKey,Title,Note,CreatedUtc FROM Bookmarks ORDER BY CreatedUtc DESC", reader => new WorkspaceBookmark(reader.GetString(0), reader.GetString(1), reader.GetString(2), DateTimeOffset.Parse(reader.GetString(3))), cancellationToken);

    public async Task AddHistoryAsync(WorkspaceHistory history, CancellationToken cancellationToken = default) =>
        await ExecuteAsync("INSERT INTO QueryHistory(Question,Intent,Summary,CreatedUtc) VALUES($question,$intent,$summary,$now)", cancellationToken,
            ("$question", history.Question), ("$intent", history.Intent), ("$summary", history.Summary), ("$now", history.CreatedUtc.ToString("O")));

    public async Task<IReadOnlyList<WorkspaceHistory>> GetHistoryAsync(CancellationToken cancellationToken = default) =>
        await ReadAsync("SELECT Question,Intent,Summary,CreatedUtc FROM QueryHistory ORDER BY Id DESC LIMIT 50", reader => new WorkspaceHistory(reader.GetString(0), reader.GetString(1), reader.GetString(2), DateTimeOffset.Parse(reader.GetString(3))), cancellationToken);

    public async Task AddFeedbackAsync(WorkspaceFeedback feedback, CancellationToken cancellationToken = default) =>
        await ExecuteAsync("INSERT INTO Feedback(TargetKey,Category,Detail,CreatedUtc) VALUES($key,$category,$detail,$now)", cancellationToken,
            ("$key", feedback.TargetKey), ("$category", feedback.Category), ("$detail", feedback.Detail), ("$now", feedback.CreatedUtc.ToString("O")));

    public async Task UpsertChecklistAsync(ChecklistItem item, CancellationToken cancellationToken = default) =>
        await ExecuteAsync("INSERT INTO Checklist(Id,Text,Status,CitationId,UpdatedUtc) VALUES($id,$text,$status,$citation,$now) ON CONFLICT(Id) DO UPDATE SET Status=excluded.Status,UpdatedUtc=excluded.UpdatedUtc", cancellationToken,
            ("$id", item.Id), ("$text", item.Text), ("$status", item.Status), ("$citation", item.CitationId), ("$now", item.UpdatedUtc.ToString("O")));

    public async Task<IReadOnlyList<ChecklistItem>> GetChecklistAsync(CancellationToken cancellationToken = default) =>
        await ReadAsync("SELECT Id,Text,Status,CitationId,UpdatedUtc FROM Checklist ORDER BY UpdatedUtc DESC", reader => new ChecklistItem(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), DateTimeOffset.Parse(reader.GetString(4))), cancellationToken);

    public async Task<IReadOnlyList<StandardPreference>> GetStandardPreferencesAsync(CancellationToken cancellationToken = default) =>
        await ReadAsync(
            "SELECT StandardKey,IsSelected,IsPinned,CustomOrder,UseCount,LastUsedUtc FROM StandardPreferences",
            reader => new StandardPreference(
                reader.GetString(0),
                reader.GetInt64(1) != 0,
                reader.GetInt64(2) != 0,
                reader.GetInt32(3),
                reader.GetInt32(4),
                reader.IsDBNull(5) ? null : DateTimeOffset.Parse(reader.GetString(5))),
            cancellationToken);

    public async Task SaveStandardPreferenceAsync(StandardPreference preference, CancellationToken cancellationToken = default) =>
        await ExecuteAsync(
            """
            INSERT INTO StandardPreferences(StandardKey,IsSelected,IsPinned,CustomOrder,UseCount,LastUsedUtc)
            VALUES($key,$selected,$pinned,$order,$count,$last)
            ON CONFLICT(StandardKey) DO UPDATE SET
              IsSelected=excluded.IsSelected,
              IsPinned=excluded.IsPinned,
              CustomOrder=excluded.CustomOrder,
              UseCount=excluded.UseCount,
              LastUsedUtc=excluded.LastUsedUtc
            """,
            cancellationToken,
            ("$key", preference.StandardKey),
            ("$selected", preference.IsSelected ? 1 : 0),
            ("$pinned", preference.IsPinned ? 1 : 0),
            ("$order", preference.CustomOrder),
            ("$count", preference.UseCount),
            ("$last", preference.LastUsedUtc?.ToString("O") ?? (object)DBNull.Value));

    public async Task SaveStandardSelectionAsync(
        IReadOnlyCollection<string> selectedKeys,
        CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var clear = connection.CreateCommand();
        clear.Transaction = (SqliteTransaction)transaction;
        clear.CommandText = "UPDATE StandardPreferences SET IsSelected=0";
        await clear.ExecuteNonQueryAsync(cancellationToken);
        foreach (var key in selectedKeys.Distinct(StringComparer.Ordinal))
        {
            var command = connection.CreateCommand();
            command.Transaction = (SqliteTransaction)transaction;
            command.CommandText = """
                INSERT INTO StandardPreferences(StandardKey,IsSelected)
                VALUES($key,1)
                ON CONFLICT(StandardKey) DO UPDATE SET IsSelected=1
                """;
            command.Parameters.AddWithValue("$key", key);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task RecordStandardUseAsync(string standardKey, CancellationToken cancellationToken = default) =>
        await ExecuteAsync(
            """
            INSERT INTO StandardPreferences(StandardKey,UseCount,LastUsedUtc)
            VALUES($key,1,$now)
            ON CONFLICT(StandardKey) DO UPDATE SET
              UseCount=UseCount+1,
              LastUsedUtc=excluded.LastUsedUtc
            """,
            cancellationToken,
            ("$key", standardKey),
            ("$now", DateTimeOffset.UtcNow.ToString("O")));

    public async Task<SearchPreferences> GetSearchPreferencesAsync(CancellationToken cancellationToken = default)
    {
        var settings = (await ReadAsync(
                "SELECT Key,Value FROM WorkspaceSettings WHERE Key IN ('ManualSearchScope','AiSearchScope','StandardSortMode')",
                reader => new KeyValuePair<string, string>(reader.GetString(0), reader.GetString(1)),
                cancellationToken))
            .ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
        return new SearchPreferences(
            ParseEnum(settings, "ManualSearchScope", SearchScopeMode.AllStandards),
            ParseEnum(settings, "AiSearchScope", AiSearchScopeMode.SelectedFirstThenAll),
            ParseEnum(settings, "StandardSortMode", StandardSortMode.Recommended));
    }

    public async Task SaveSearchPreferencesAsync(SearchPreferences preferences, CancellationToken cancellationToken = default)
    {
        await SaveSettingAsync("ManualSearchScope", preferences.ManualScope.ToString(), cancellationToken);
        await SaveSettingAsync("AiSearchScope", preferences.AiScope.ToString(), cancellationToken);
        await SaveSettingAsync("StandardSortMode", preferences.SortMode.ToString(), cancellationToken);
    }

    public async Task<string?> GetSettingAsync(string key, CancellationToken cancellationToken = default)
    {
        var values = await ReadAsync(
            "SELECT Value FROM WorkspaceSettings WHERE Key=$key LIMIT 1",
            reader => reader.GetString(0),
            cancellationToken,
            ("$key", key));
        return values.FirstOrDefault();
    }

    public Task SaveSettingValueAsync(string key, string value, CancellationToken cancellationToken = default) =>
        SaveSettingAsync(key, value, cancellationToken);

    private async Task SaveSettingAsync(string key, string value, CancellationToken cancellationToken) =>
        await ExecuteAsync(
            "INSERT INTO WorkspaceSettings(Key,Value) VALUES($key,$value) ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value",
            cancellationToken,
            ("$key", key),
            ("$value", value));

    private static T ParseEnum<T>(IReadOnlyDictionary<string, string> values, string key, T fallback)
        where T : struct, Enum =>
        values.TryGetValue(key, out var raw) && Enum.TryParse<T>(raw, out var parsed) ? parsed : fallback;

    private async Task ExecuteAsync(string sql, CancellationToken cancellationToken, params (string Name, object Value)[] parameters)
    {
        await using var connection = new SqliteConnection(_connectionString); await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand(); command.CommandText = sql;
        foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<IReadOnlyList<T>> ReadAsync<T>(string sql, Func<SqliteDataReader, T> mapper, CancellationToken cancellationToken, params (string Name, object Value)[] parameters)
    {
        await using var connection = new SqliteConnection(_connectionString); await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand(); command.CommandText = sql; var values = new List<T>();
        foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) values.Add(mapper(reader));
        return values;
    }
}
