using System.Text.Json;
using Microsoft.Win32;

namespace StructSpecAssistant.Core;

/// <summary>
/// 非敏感的活动规范库位置记录。仅包含绝对库路径与格式版本；绝不含 API Key、
/// 用户问题、规范内容或日志。安装器通过当前用户注册表写入路径，
/// 主程序仍兼容旧 JSON 记录，并据此发现用户自定义安装盘的库位置。
/// </summary>
public sealed record ActiveLibraryLocation(int FormatVersion, string LibraryPath)
{
    public const int CurrentFormatVersion = 1;
}

public static class ActiveLibraryLocationStore
{
    public const string FileName = "active-library.json";
    private const string RegistryKey = @"Software\StructSpecAssistant";
    private const string RegistryValue = "ActiveLibraryPath";

    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    public static string ResolveRecordPath(string applicationDataDirectory) =>
        Path.Combine(applicationDataDirectory, FileName);

    /// <summary>
    /// 读取活动库位置记录。文件缺失、不可读、内容损坏或由更新的格式版本写入时
    /// 返回 null —— 调用方必须据此回退到后续库路径，绝不允许记录阻断回退。
    /// </summary>
    public static ActiveLibraryLocation? TryLoad(string applicationDataDirectory)
    {
        var path = ResolveRecordPath(applicationDataDirectory);
        if (File.Exists(path))
        {
            try
            {
                var record = JsonSerializer.Deserialize<ActiveLibraryLocation>(File.ReadAllText(path));
                if (record is not null && !string.IsNullOrWhiteSpace(record.LibraryPath) &&
                    record.FormatVersion <= ActiveLibraryLocation.CurrentFormatVersion)
                    return record;
            }
            catch (JsonException) { }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryKey, writable: false);
            var libraryPath = key?.GetValue(RegistryValue) as string;
            return string.IsNullOrWhiteSpace(libraryPath)
                ? null
                : new ActiveLibraryLocation(ActiveLibraryLocation.CurrentFormatVersion, libraryPath);
        }
        catch (System.Security.SecurityException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// 原子写入活动库位置记录：先写同目录临时文件并刷盘，再整体替换目标文件，
    /// 崩溃也不会留下截断的半截记录。
    /// </summary>
    public static async Task SaveAsync(string applicationDataDirectory, string libraryPath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryPath);
        Directory.CreateDirectory(applicationDataDirectory);
        var record = new ActiveLibraryLocation(ActiveLibraryLocation.CurrentFormatVersion, Path.GetFullPath(libraryPath));
        var json = JsonSerializer.Serialize(record, WriteOptions);
        var path = ResolveRecordPath(applicationDataDirectory);
        var temp = path + ".tmp";
        await File.WriteAllTextAsync(temp, json, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken);
        await using (var stream = new FileStream(temp, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            stream.Flush(flushToDisk: true);
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>删除活动库位置记录（卸载器仅在记录仍指向被卸载目录时调用）。</summary>
    public static void Delete(string applicationDataDirectory)
    {
        var path = ResolveRecordPath(applicationDataDirectory);
        if (File.Exists(path)) File.Delete(path);
    }
}
