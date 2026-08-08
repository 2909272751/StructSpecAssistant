using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace StructSpecAssistant.Core;

/// <summary>
/// A human-readable knowledge layer kept outside the imported library.  Markdown
/// is the primary artifact; the small sidecar manifest preserves exact local
/// source targets so cards never degrade into untraceable notes.
/// </summary>
public enum KnowledgeCardKind
{
    Topic,
    Question,
    Project
}

public sealed record KnowledgeEvidenceReference(
    string CitationId,
    string Title,
    string SourcePath,
    string Anchor,
    string ContentKind);

public sealed record KnowledgeCardDraft(
    KnowledgeCardKind Kind,
    string Title,
    string Body,
    string? SourceQuestion,
    string Status,
    IReadOnlyList<KnowledgeEvidenceReference> Evidence);

public sealed record KnowledgeCardSummary(
    string Id,
    KnowledgeCardKind Kind,
    string Title,
    string Status,
    DateTimeOffset UpdatedUtc,
    int EvidenceCount,
    string MarkdownPath);

public sealed record KnowledgeCard(KnowledgeCardSummary Summary, string Body, string? SourceQuestion, IReadOnlyList<KnowledgeEvidenceReference> Evidence);

public sealed class KnowledgeVaultStore
{
    private const string MetadataDirectoryName = ".structspec";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _root;
    private readonly string _metadataRoot;

    public KnowledgeVaultStore(string root)
    {
        _root = root;
        _metadataRoot = Path.Combine(root, MetadataDirectoryName);
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_metadataRoot);
        foreach (var kind in Enum.GetValues<KnowledgeCardKind>())
            Directory.CreateDirectory(Path.Combine(_root, FolderFor(kind)));
    }

    public string RootPath => _root;

    public async Task<KnowledgeCardSummary> SaveAsync(KnowledgeCardDraft draft, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(draft.Title)) throw new ArgumentException("知识卡标题不能为空。", nameof(draft));
        var now = DateTimeOffset.UtcNow;
        var id = $"{now:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}";
        var fileName = $"{now:yyyyMMdd-HHmmss}-{SanitizeFileName(draft.Title)}-{id[^6..]}.md";
        var markdownPath = Path.Combine(_root, FolderFor(draft.Kind), fileName);
        var summary = new KnowledgeCardSummary(id, draft.Kind, draft.Title.Trim(), string.IsNullOrWhiteSpace(draft.Status) ? "草稿" : draft.Status.Trim(), now, draft.Evidence.Count, markdownPath);
        var card = new KnowledgeCard(summary, draft.Body.Trim(), draft.SourceQuestion?.Trim(), draft.Evidence);
        var markdown = BuildMarkdown(card);
        await WriteAtomicallyAsync(markdownPath, markdown, cancellationToken);
        await WriteAtomicallyAsync(Path.Combine(_metadataRoot, $"{id}.json"), JsonSerializer.Serialize(card, JsonOptions), cancellationToken);
        return summary;
    }

    public async Task<IReadOnlyList<KnowledgeCardSummary>> ListAsync(CancellationToken cancellationToken = default)
    {
        var cards = new List<KnowledgeCardSummary>();
        foreach (var manifest in Directory.EnumerateFiles(_metadataRoot, "*.json", SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var card = JsonSerializer.Deserialize<KnowledgeCard>(await File.ReadAllTextAsync(manifest, cancellationToken), JsonOptions);
                if (card is not null && File.Exists(card.Summary.MarkdownPath)) cards.Add(card.Summary);
            }
            catch (JsonException)
            {
                // A manually edited / incomplete sidecar must not make the vault unusable.
            }
        }
        return cards.OrderByDescending(item => item.UpdatedUtc).ToList();
    }

    public async Task<KnowledgeCard?> LoadAsync(string id, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var path = Path.Combine(_metadataRoot, $"{id}.json");
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<KnowledgeCard>(await File.ReadAllTextAsync(path, cancellationToken), JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task WriteAtomicallyAsync(string targetPath, string content, CancellationToken cancellationToken)
    {
        var temporaryPath = targetPath + ".tmp";
        await File.WriteAllTextAsync(temporaryPath, content, new UTF8Encoding(false), cancellationToken);
        File.Move(temporaryPath, targetPath, true);
    }

    private static string BuildMarkdown(KnowledgeCard card)
    {
        var builder = new StringBuilder();
        builder.AppendLine("---");
        builder.AppendLine($"type: {card.Summary.Kind}");
        builder.AppendLine($"status: {EscapeYaml(card.Summary.Status)}");
        builder.AppendLine($"createdAt: {card.Summary.UpdatedUtc:O}");
        builder.AppendLine($"evidenceCount: {card.Evidence.Count}");
        if (!string.IsNullOrWhiteSpace(card.SourceQuestion)) builder.AppendLine($"sourceQuestion: {EscapeYaml(card.SourceQuestion)}");
        builder.AppendLine("---");
        builder.AppendLine();
        builder.AppendLine($"# {card.Summary.Title}");
        builder.AppendLine();
        builder.AppendLine(string.IsNullOrWhiteSpace(card.Body) ? "（尚未填写笔记正文）" : card.Body);
        builder.AppendLine();
        builder.AppendLine("## 可核验证据");
        if (card.Evidence.Count == 0)
        {
            builder.AppendLine("- 暂无规范证据；此卡仅为工作草稿，不能作为规范结论。" );
        }
        else
        {
            foreach (var evidence in card.Evidence)
            {
                var target = Base64Url(evidence.CitationId);
                builder.AppendLine($"- [{evidence.Title}](structspec://evidence/{target}) · {evidence.ContentKind}");
            }
        }
        builder.AppendLine();
        builder.AppendLine("<!-- 此文件可由 Obsidian 浏览；精确 SourcePath / Anchor 保存在同目录 .structspec 元数据中，结构规范助手可一键跳转。 -->");
        return builder.ToString();
    }

    private static string FolderFor(KnowledgeCardKind kind) => kind switch
    {
        KnowledgeCardKind.Topic => "Topics",
        KnowledgeCardKind.Question => "Questions",
        KnowledgeCardKind.Project => "Projects",
        _ => "Topics"
    };

    private static string SanitizeFileName(string name)
    {
        var invalid = Regex.Escape(new string(Path.GetInvalidFileNameChars()));
        var result = Regex.Replace(name.Trim(), $"[{invalid}]", "-");
        result = Regex.Replace(result, @"\s+", " ");
        return string.IsNullOrWhiteSpace(result) ? "未命名" : result[..Math.Min(result.Length, 56)];
    }

    private static string EscapeYaml(string value) => JsonSerializer.Serialize(value);

    private static string Base64Url(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
