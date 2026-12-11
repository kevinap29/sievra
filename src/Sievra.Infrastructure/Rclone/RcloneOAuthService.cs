using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Sievra.Contracts;
using Sievra.Contracts.Remotes;
using Sievra.Infrastructure.Sync;
using Sievra.Shared.Kernel.Paths;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Infrastructure.Rclone;

public interface IRcloneOAuthService
{
    Task<Result<OAuthTokenResultDto>> AuthorizeGoogleDriveAsync(
        string? customClientId,
        string? customClientSecret,
        CancellationToken ct = default);
}

public sealed partial class RcloneOAuthService(
    AppPaths appPaths,
    IDaemonLogBuffer logBuffer) : IRcloneOAuthService
{
    private static readonly TimeSpan DefaultOAuthTimeout = TimeSpan.FromMinutes(3);

    public async Task<Result<OAuthTokenResultDto>> AuthorizeGoogleDriveAsync(
        string? customClientId,
        string? customClientSecret,
        CancellationToken ct = default)
    {
        if (!File.Exists(appPaths.BundledRclonePath))
        {
            return Result<OAuthTokenResultDto>.Failure(
                SievraConstants.ErrorCodes.DaemonOffline,
                "Bundled rclone.exe is missing. Run scripts/fetch-rclone.ps1 first.");
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = appPaths.BundledRclonePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = appPaths.DataRoot
        };

        startInfo.ArgumentList.Add("authorize");
        startInfo.ArgumentList.Add("drive");

        // Pass custom OAuth client credentials via process environment variables — never CLI args.
        if (!string.IsNullOrWhiteSpace(customClientId))
        {
            startInfo.Environment["RCLONE_DRIVE_CLIENT_ID"] = customClientId.Trim();
        }

        if (!string.IsNullOrWhiteSpace(customClientSecret))
        {
            startInfo.Environment["RCLONE_DRIVE_CLIENT_SECRET"] = customClientSecret.Trim();
        }

        logBuffer.Add(SievraConstants.LogLevels.Info, "Starting Google Drive OAuth2 authorization via bundled rclone...");

        using var proc = new Process { StartInfo = startInfo };
        if (!proc.Start())
        {
            return Result<OAuthTokenResultDto>.Failure(
                SievraConstants.ErrorCodes.RcloneError,
                "Failed to launch rclone authorize process.");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(DefaultOAuthTimeout);

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);

        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            KillSafely(proc);
            logBuffer.Add(SievraConstants.LogLevels.Warn, "Google Drive OAuth2 authorization cancelled or timed out.");
            return Result<OAuthTokenResultDto>.Failure(
                SievraConstants.ErrorCodes.OAuthCancelled,
                "Google Drive OAuth2 authorization was cancelled or timed out.");
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);

        if (proc.ExitCode != 0)
        {
            var safeErr = string.IsNullOrWhiteSpace(stderr)
                ? $"rclone authorize exited with code {proc.ExitCode}."
                : stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim() ?? "OAuth failed.";
            logBuffer.Add(SievraConstants.LogLevels.Error, $"Google Drive OAuth2 failed: {safeErr}");
            return Result<OAuthTokenResultDto>.Failure(SievraConstants.ErrorCodes.RcloneError, safeErr);
        }

        var tokenJson = ExtractOAuthTokenJson(stdout);
        if (string.IsNullOrWhiteSpace(tokenJson))
        {
            logBuffer.Add(SievraConstants.LogLevels.Error, "Google Drive OAuth2 completed, but no valid token JSON was found.");
            return Result<OAuthTokenResultDto>.Failure(
                SievraConstants.ErrorCodes.RcloneError,
                "Could not parse OAuth token JSON from rclone authorize output.");
        }

        logBuffer.Add(SievraConstants.LogLevels.Info, "Google Drive OAuth2 token received securely (not logged).");
        return Result<OAuthTokenResultDto>.Success(new OAuthTokenResultDto(tokenJson, AccountEmail: null));
    }

    public static string? ExtractOAuthTokenJson(string stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout))
        {
            return null;
        }

        // Standard rclone authorize output wraps JSON between "--->" and "<---End paste"
        var markerMatch = PasteBlockRegex().Match(stdout);
        if (markerMatch.Success)
        {
            var candidate = markerMatch.Groups[1].Value.Trim();
            if (IsValidTokenJson(candidate))
            {
                return candidate;
            }
        }

        // Fallback: scan lines for a JSON object containing "access_token"
        foreach (var line in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith('{') && trimmed.EndsWith('}') && IsValidTokenJson(trimmed))
            {
                return trimmed;
            }
        }

        return null;
    }

    private static bool IsValidTokenJson(string candidate)
    {
        try
        {
            using var doc = JsonDocument.Parse(candidate);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("access_token", out _);
        }
        catch
        {
            return false;
        }
    }

    private static void KillSafely(Process proc)
    {
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Ignore errors if process already exited.
        }
    }

    [GeneratedRegex(@"--->\s*(\{[\s\S]*?\})\s*<---End paste", RegexOptions.CultureInvariant)]
    private static partial Regex PasteBlockRegex();
}
