using StructSpecAssistant.Core;
using Xunit;

namespace StructSpecAssistant.Core.Tests;

public sealed class ActiveLibraryLocationTests
{
    private static string NewRoot() =>
        Path.Combine(Path.GetTempPath(), "StructSpecAssistant-ActiveLibraryTests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task SaveThenLoad_RoundTripsAbsolutePath()
    {
        var root = NewRoot();
        try
        {
            var target = Path.Combine("D:", "规范库", "Library");
            await ActiveLibraryLocationStore.SaveAsync(root, target);

            var loaded = ActiveLibraryLocationStore.TryLoad(root);
            Assert.NotNull(loaded);
            Assert.Equal(ActiveLibraryLocation.CurrentFormatVersion, loaded!.FormatVersion);
            Assert.Equal(Path.GetFullPath(target), loaded.LibraryPath);
            Assert.Equal("active-library.json", Path.GetFileName(ActiveLibraryLocationStore.ResolveRecordPath(root)));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void TryLoad_MissingFile_ReturnsNull()
    {
        var root = NewRoot();
        try
        {
            Assert.Null(ActiveLibraryLocationStore.TryLoad(root));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void TryLoad_MalformedJson_ReturnsNull()
    {
        var root = NewRoot();
        try
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(ActiveLibraryLocationStore.ResolveRecordPath(root), "{ not json");
            Assert.Null(ActiveLibraryLocationStore.TryLoad(root));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void TryLoad_NewerFormatVersion_ReturnsNull()
    {
        var root = NewRoot();
        try
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(
                ActiveLibraryLocationStore.ResolveRecordPath(root),
                $"{{\"FormatVersion\":{ActiveLibraryLocation.CurrentFormatVersion + 1},\"LibraryPath\":\"C:\\\\lib\"}}");
            Assert.Null(ActiveLibraryLocationStore.TryLoad(root));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void TryLoad_BlankLibraryPath_ReturnsNull()
    {
        var root = NewRoot();
        try
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(
                ActiveLibraryLocationStore.ResolveRecordPath(root),
                $"{{\"FormatVersion\":{ActiveLibraryLocation.CurrentFormatVersion},\"LibraryPath\":\"   \"}}");
            Assert.Null(ActiveLibraryLocationStore.TryLoad(root));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task SaveThenDelete_RemovesRecord()
    {
        var root = NewRoot();
        try
        {
            await ActiveLibraryLocationStore.SaveAsync(root, @"E:\somewhere\Library");
            Assert.NotNull(ActiveLibraryLocationStore.TryLoad(root));

            ActiveLibraryLocationStore.Delete(root);
            Assert.False(File.Exists(ActiveLibraryLocationStore.ResolveRecordPath(root)));
            Assert.Null(ActiveLibraryLocationStore.TryLoad(root));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task SaveAsync_DoesNotLeaveTempFileBehind()
    {
        var root = NewRoot();
        try
        {
            await ActiveLibraryLocationStore.SaveAsync(root, @"E:\somewhere\Library");
            Assert.False(File.Exists(ActiveLibraryLocationStore.ResolveRecordPath(root) + ".tmp"));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
