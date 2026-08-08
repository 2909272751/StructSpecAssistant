using StructSpecAssistant.Core;
using Xunit;

namespace StructSpecAssistant.Core.Tests;

public sealed class ContinuousReaderCompilerTests
{
    [Fact]
    public async Task CompilesPerPageOriginalViewFallback()
    {
        var root = Path.Combine(Path.GetTempPath(), "StructSpecAssistant.ReaderTests", Guid.NewGuid().ToString("N"));
        var output = Path.Combine(root, "reader-cache");
        var sourcePath = "content/测试规范/1.html";
        var sourceFile = Path.Combine(root, sourcePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(sourceFile)!);
        await File.WriteAllTextAsync(sourceFile, "<html><body><p id=\"clause-1-0-1\">正文</p><img src=\"formula.png\"></body></html>");
        try
        {
            var standard = new StandardDocument("测试规范", "测试规范", 1, 1, 0, 1, sourcePath);
            var pages = new[] { new ReadingPage(sourcePath, "测试页", "测试规范", 1, 1) };

            var result = await new ContinuousReaderCompiler().CompileAsync(root, output, standard, pages, force: true);
            var html = await File.ReadAllTextAsync(Path.Combine(output, result.FileName));

            Assert.Contains("setOriginalMode", html, StringComparison.Ordinal);
            Assert.Contains("IntersectionObserver", html, StringComparison.Ordinal);
            Assert.Contains("settleScroll", html, StringComparison.Ordinal);
            Assert.Contains("reader-position-v1", html, StringComparison.Ordinal);
            Assert.Contains("data-position=\"1\"", html, StringComparison.Ordinal);
            Assert.Contains("chrome.webview.postMessage", html, StringComparison.Ordinal);
            Assert.Contains("https://spec.local/content/%E6%B5%8B%E8%AF%95%E8%A7%84%E8%8C%83/1.html", html, StringComparison.Ordinal);
            Assert.Contains("class=\"organized-view\"", html, StringComparison.Ordinal);
            Assert.Contains("class=\"original-view\"", html, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
