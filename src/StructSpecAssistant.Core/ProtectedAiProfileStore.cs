using System.Security.Cryptography;
using System.Runtime.Versioning;
using System.Text.Json;

namespace StructSpecAssistant.Core;

public sealed record SavedAiProfile(AiProtocol Protocol, string Endpoint, string Model, string ApiKey);

[SupportedOSPlatform("windows")]
public sealed class ProtectedAiProfileStore
{
    private readonly string _path;

    public ProtectedAiProfileStore(string applicationDataDirectory)
    {
        Directory.CreateDirectory(applicationDataDirectory);
        _path = Path.Combine(applicationDataDirectory, "ai-profile.protected");
    }

    public async Task SaveAsync(SavedAiProfile profile, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profile.Endpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(profile.Model);
        ArgumentException.ThrowIfNullOrWhiteSpace(profile.ApiKey);
        var clearText = JsonSerializer.SerializeToUtf8Bytes(profile);
        var protectedBytes = ProtectedData.Protect(clearText, optionalEntropy: null, DataProtectionScope.CurrentUser);
        await File.WriteAllBytesAsync(_path, protectedBytes, cancellationToken);
    }

    public async Task<SavedAiProfile?> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_path)) return null;
        var protectedBytes = await File.ReadAllBytesAsync(_path, cancellationToken);
        try
        {
            var clearText = ProtectedData.Unprotect(protectedBytes, optionalEntropy: null, DataProtectionScope.CurrentUser);
            return JsonSerializer.Deserialize<SavedAiProfile>(clearText);
        }
        catch (CryptographicException exception)
        {
            throw new InvalidDataException("保存的 API 设置无法由当前 Windows 用户解密。请重新填写并保存。", exception);
        }
    }
}
