using StructSpecAssistant.Core;
using Xunit;

namespace StructSpecAssistant.Core.Tests;

public sealed class PromotionalContentCleanerTests
{
    [Fact]
    public void RemovesSourceSitePromotionWithoutRemovingSpecificationContent()
    {
        const string html = """
            <html><body>
            <div class="head-statement">Source site <a>http://www.jianbiaoku.com/</a> client promotion</div>
            <p id="clause-1-0-1">1.0.1 Specification content.</p>
            </body></html>
            """;

        var cleaned = PromotionalContentCleaner.Clean(html, out var removed);

        Assert.Equal(1, removed);
        Assert.DoesNotContain("jianbiaoku.com", cleaned, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("clause-1-0-1", cleaned, StringComparison.Ordinal);
        Assert.Contains("Specification content", cleaned, StringComparison.Ordinal);
    }
}
