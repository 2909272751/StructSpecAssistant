using System.Collections.Concurrent;

namespace StructSpecAssistant.Core;

/// <summary>
/// Short-lived, in-process cache for local evidence retrieval. It is intentionally
/// owned by one library session, so changing library/build creates a fresh cache.
/// Remote answer text is not cached here.
/// </summary>
public sealed class AiRetrievalCache
{
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly TimeSpan _lifetime;

    public AiRetrievalCache(TimeSpan? lifetime = null) => _lifetime = lifetime ?? TimeSpan.FromMinutes(3);

    public bool TryGet(string key, out AiRetrievalResult result)
    {
        result = default!;
        if (!_entries.TryGetValue(key, out var entry)) return false;
        if (DateTimeOffset.UtcNow - entry.CreatedUtc > _lifetime)
        {
            _entries.TryRemove(key, out _);
            return false;
        }
        result = entry.Result;
        return true;
    }

    public void Store(string key, AiRetrievalResult result) =>
        _entries[key] = new(DateTimeOffset.UtcNow, result);

    public void Clear() => _entries.Clear();

    public static string CreateKey(
        string question,
        string? previousQuestion,
        IReadOnlySet<string> selectedStandards,
        AiSearchScopeMode scopeMode,
        int candidateLimit,
        bool structuredPlan) => string.Join("\u001f",
            question.Trim(), previousQuestion?.Trim() ?? string.Empty,
            string.Join("\u001e", selectedStandards.OrderBy(value => value, StringComparer.Ordinal)),
            scopeMode, candidateLimit, structuredPlan);

    private sealed record Entry(DateTimeOffset CreatedUtc, AiRetrievalResult Result);
}
