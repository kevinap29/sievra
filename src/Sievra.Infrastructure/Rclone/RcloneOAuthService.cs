using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Sievra.Contracts;
using Sievra.Contracts.Remotes;
using Sievra.Infrastructure.Security;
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
    private const string EnvDriveClientId = "RCLONE_DRIVE_CLIENT_ID";
    private const string EnvDriveClientSecret = "RCLONE_DRIVE_CLIENT_SECRET";

    private static readonly string[] OAuthSanitizedEnvVars =
    [
        EnvDriveClientId,
        EnvDriveClientSecret
    ];

    public const int MaxCapturedOutputBytes = 256 * 1024;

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

        // Strip inherited Drive OAuth & config-encryption env vars so host config cannot hijack OAuth.
        SanitizeOAuthProcessEnvironment(startInfo.Environment);

        // Pass custom OAuth client credentials via process environment variables — never CLI args.
        if (!string.IsNullOrWhiteSpace(customClientId))
        {
            startInfo.Environment[EnvDriveClientId] = customClientId.Trim();
        }

        if (!string.IsNullOrWhiteSpace(customClientSecret))
        {
            startInfo.Environment[EnvDriveClientSecret] = customClientSecret.Trim();
        }

        logBuffer.Add(SievraConstants.LogLevels.Info, "Starting Google Drive OAuth2 authorization via bundled rclone...");

        using var proc = new Process { StartInfo = startInfo };
        if (!proc.Start())
        {
            return Result<OAuthTokenResultDto>.Failure(
                SievraConstants.ErrorCodes.RcloneError,
                "Failed to launch rclone authorize process.");
        }

        using var jobObject = OperatingSystem.IsWindows()
            ? TryBindOAuthProcessToJobObject(proc, logBuffer)
            : null;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(DefaultOAuthTimeout);

        var stdoutTask = ReadBoundedStreamAsync(proc.StandardOutput, MaxCapturedOutputBytes, timeoutCts.Token);
        var stderrTask = ReadBoundedStreamAsync(proc.StandardError, MaxCapturedOutputBytes, timeoutCts.Token);

        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            KillSafely(proc);
            await ObserveTasksQuietlyAsync(stdoutTask, stderrTask).ConfigureAwait(false);
            logBuffer.Add(SievraConstants.LogLevels.Warn, "Google Drive OAuth2 authorization cancelled or timed out.");
            return Result<OAuthTokenResultDto>.Failure(
                SievraConstants.ErrorCodes.OAuthCancelled,
                "Google Drive OAuth2 authorization was cancelled or timed out.");
        }
        finally
        {
            KillSafely(proc);
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);

        if (proc.ExitCode != 0)
        {
            var rawErr = string.IsNullOrWhiteSpace(stderr)
                ? $"rclone authorize exited with code {proc.ExitCode}."
                : stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim() ?? "OAuth failed.";
            var safeErr = RcloneEncryptionPromptDriver.SanitizeDiagnosticOutput(rawErr, customClientSecret?.Trim());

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

    /// <summary>
    /// Removes inherited rclone Drive OAuth and config-encryption environment variables
    /// case-insensitively so host-level configuration cannot override or interfere with OAuth.
    /// </summary>
    public static void SanitizeOAuthProcessEnvironment(IDictionary<string, string?> environment)
    {
        ArgumentNullException.ThrowIfNull(environment);

        RcloneEncryptionPromptDriver.SanitizeEncryptionProcessEnvironment(environment, includeConfigPass: true);

        List<string>? keysToRemove = null;
        foreach (var key in environment.Keys)
        {
            foreach (var target in OAuthSanitizedEnvVars)
            {
                if (string.Equals(key, target, StringComparison.OrdinalIgnoreCase))
                {
                    keysToRemove ??= [];
                    keysToRemove.Add(key);
                    break;
                }
            }
        }

        if (keysToRemove is null)
        {
            return;
        }

        foreach (var key in keysToRemove)
        {
            environment.Remove(key);
        }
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

    [SupportedOSPlatform("windows")]
    private static WindowsJobObject? TryBindOAuthProcessToJobObject(Process proc, IDaemonLogBuffer logBuffer)
    {
        WindowsJobObject? jobObject = null;
        try
        {
            jobObject = new WindowsJobObject();
            jobObject.AssignProcess(proc);
            return jobObject;
        }
        catch (Exception ex)
        {
            jobObject?.Dispose();
            logBuffer.Add(SievraConstants.LogLevels.Warn, $"Windows Job Object warning (OAuth): {ex.Message}");
            return null;
        }
    }

    public static async Task<string> ReadBoundedStreamAsync(
        TextReader reader,
        int maxBytes,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);

        var sb = new StringBuilder();
        var buffer = new char[4096];
        var capturedBytes = 0;
        var limitReached = maxBytes == 0;
        char? pendingHighSurrogate = null;

        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            if (limitReached)
            {
                // Drain remaining bytes to EOF so the child process never deadlocks on a full pipe.
                continue;
            }

            for (var i = 0; i < read; i++)
            {
                var ch = buffer[i];
                if (pendingHighSurrogate is char high)
                {
                    pendingHighSurrogate = null;
                    if (char.IsLowSurrogate(ch))
                    {
                        if (capturedBytes + 4 > maxBytes)
                        {
                            limitReached = true;
                            break;
                        }

                        sb.Append(high);
                        sb.Append(ch);
                        capturedBytes += 4;
                        continue;
                    }

                    // Unpaired high surrogate (UTF-8 replacement char = 3 bytes)
                    if (capturedBytes + 3 > maxBytes)
                    {
                        limitReached = true;
                        break;
                    }

                    sb.Append(high);
                    capturedBytes += 3;
                }

                if (char.IsHighSurrogate(ch))
                {
                    pendingHighSurrogate = ch;
                    continue;
                }

                var charBytes = Encoding.UTF8.GetByteCount(new ReadOnlySpan<char>(in ch));
                if (capturedBytes + charBytes > maxBytes)
                {
                    limitReached = true;
                    break;
                }

                sb.Append(ch);
                capturedBytes += charBytes;
            }
        }

        if (!limitReached && pendingHighSurrogate is char trailingHigh && capturedBytes + 3 <= maxBytes)
        {
            sb.Append(trailingHigh);
        }

        return sb.ToString();
    }

    private static async Task ObserveTasksQuietlyAsync(params Task[] tasks)
    {
        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch
        {
            // Expected when cancellation aborts stream reads after killing the OAuth process.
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
