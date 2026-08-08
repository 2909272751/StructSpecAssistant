using StructSpecAssistant.Core;
using Xunit;

namespace StructSpecAssistant.Core.Tests;

public sealed class KnowledgeVaultStoreTests
{
    [Fact]
    public async Task SavesMarkdownAndExactEvidenceSidecar()
    {
        var root = Path.Combine(Path.GetTempPath(), "StructSpecAssistant-KnowledgeVaultTests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new KnowledgeVaultStore(root);
            var summary = await store.SaveAsync(new KnowledgeCardDraft(
                KnowledgeCardKind.Topic,
                "剪力墙边缘构件",
                "先核对轴压比、抗震等级和墙肢边界条件。",
                "约束边缘构件怎么判定？",
                "待核对",
                [new KnowledgeEvidenceReference("Clause:1:page.html:clause-3", "《规范》· 3.3.3", "page.html", "clause-3", "Clause")]));

            Assert.True(File.Exists(summary.MarkdownPath));
            var markdown = await File.ReadAllTextAsync(summary.MarkdownPath);
            Assert.Contains("structspec://evidence/", markdown);
            Assert.Contains("可核验证据", markdown);

            var loaded = await store.LoadAsync(summary.Id);
            Assert.NotNull(loaded);
            Assert.Equal("page.html", loaded!.Evidence.Single().SourcePath);
            Assert.Equal("clause-3", loaded.Evidence.Single().Anchor);
            Assert.Single(await store.ListAsync());
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
