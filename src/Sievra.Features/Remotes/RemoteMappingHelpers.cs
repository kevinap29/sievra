using System.Text;
using Sievra.Contracts;
using Sievra.Contracts.Remotes;
using Sievra.Infrastructure.Persistence;

namespace Sievra.Features.Remotes;

internal static class RemoteMappingHelpers
{
    public static RemoteDto ToDto(StorageRemote remote, int activePairCount)
        => new(
            Id: remote.Id,
            DisplayName: remote.DisplayName,
            RcloneRemoteName: remote.RcloneRemoteName,
            ProviderType: remote.ProviderType,
            ProviderLabel: SievraConstants.ProviderTypes.GetLabel(remote.ProviderType),
            HostDisplay: remote.HostDisplay,
            SupportsQuota: remote.SupportsQuota,
            QuotaUsedBytes: remote.QuotaUsedBytes,
            QuotaTotalBytes: remote.QuotaTotalBytes,
            IsEncrypted: remote.IsEncrypted,
            Status: remote.Status,
            LastError: remote.LastError,
            LastCheckedUtc: remote.LastCheckedUtc,
            ActivePairCount: activePairCount);

    public static string GenerateRcloneRemoteName(string providerType, string displayName)
    {
        var sb = new StringBuilder();
        sb.Append(providerType.ToLowerInvariant());
        sb.Append('-');

        var slugChars = 0;
        foreach (var ch in displayName.ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                sb.Append(ch);
                slugChars++;
            }
            else if (ch is ' ' or '-' or '_' && sb.Length > 0 && sb[^1] != '-')
            {
                sb.Append('-');
            }

            if (slugChars >= 18)
            {
                break;
            }
        }

        while (sb.Length > 0 && sb[^1] == '-')
        {
            sb.Length--;
        }

        sb.Append('-');
        sb.Append(Guid.NewGuid().ToString("N")[..6]);
        return sb.ToString();
    }
}
