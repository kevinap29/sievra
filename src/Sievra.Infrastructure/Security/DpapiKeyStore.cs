using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Sievra.Shared.Kernel.Paths;

namespace Sievra.Infrastructure.Security;

public interface IDpapiKeyStore
{
    Task<string> GetOrCreateMasterKeyAsync(CancellationToken ct = default);
}

public sealed class DpapiKeyStore(AppPaths appPaths) : IDpapiKeyStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Sievra.Dpapi.MasterKey.v1");
    private readonly SemaphoreSlim _lock = new(1, 1);

    public async Task<string> GetOrCreateMasterKeyAsync(CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Windows DPAPI master key protection is only supported on Windows.");
        }

        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            appPaths.EnsureDirectoriesExist();
            var keyPath = appPaths.MasterKeyPath;

            if (File.Exists(keyPath))
            {
                var protectedBytes = await File.ReadAllBytesAsync(keyPath, ct).ConfigureAwait(false);
                if (protectedBytes.Length > 0)
                {
                    return UnprotectKey(protectedBytes);
                }
            }

            var rawRandom = RandomNumberGenerator.GetBytes(32);
            var masterKey = Convert.ToBase64String(rawRandom);
            var encrypted = ProtectKey(masterKey);

            var tempPath = keyPath + ".tmp";
            await File.WriteAllBytesAsync(tempPath, encrypted, ct).ConfigureAwait(false);
            File.Move(tempPath, keyPath, overwrite: true);

            return masterKey;
        }
        finally
        {
            _lock.Release();
        }
    }

    [SupportedOSPlatform("windows")]
    private static byte[] ProtectKey(string masterKey)
    {
        var plainBytes = Encoding.UTF8.GetBytes(masterKey);
        try
        {
            return ProtectedData.Protect(plainBytes, Entropy, DataProtectionScope.CurrentUser);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    [SupportedOSPlatform("windows")]
    private static string UnprotectKey(byte[] protectedBytes)
    {
        var plainBytes = ProtectedData.Unprotect(protectedBytes, Entropy, DataProtectionScope.CurrentUser);
        try
        {
            return Encoding.UTF8.GetString(plainBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }
}
