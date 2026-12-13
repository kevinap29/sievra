using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Sievra.Contracts;
using Sievra.Contracts.Remotes;
using Sievra.Infrastructure.Sync;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Infrastructure.Rclone;

public sealed record RcloneAboutResult(
    bool SupportsQuota,
    long? TotalBytes,
    long? UsedBytes,
    long? FreeBytes);

public sealed record RcloneJobStatus(
    long JobId,
    bool Finished,
    bool Success,
    string? Error,
    double DurationSeconds);

public sealed record RcloneCoreStats(
    long Bytes,
    long TotalBytes,
    double SpeedBytesPerSecond,
    int Transfers,
    int TotalTransfers,
    int Errors,
    string? CurrentFile);

public interface IRcloneRcClient
{
    Task<Result<JsonDocument>> PostAsync(string endpoint, object? payload, CancellationToken ct = default);
    Task<Result<RcloneAboutResult>> GetAboutOrFsInfoAsync(string fsSpec, CancellationToken ct = default);
    Task<Result<IReadOnlyList<RemoteFolderDto>>> ListFoldersAsync(string fsSpec, string subPath, CancellationToken ct = default);
    Task<Result> MakeDirectoryAsync(string fsSpec, string remotePath, CancellationToken ct = default);
    Task<Result> CreateConfigAsync(Dictionary<string, object?> payload, CancellationToken ct = default);
    Task<Result> DeleteConfigAsync(string remoteName, CancellationToken ct = default);
    Task<Result<long>> StartAsyncSyncJobAsync(string endpoint, Dictionary<string, object?> payload, CancellationToken ct = default);
    Task<Result<RcloneJobStatus>> GetJobStatusAsync(long jobId, CancellationToken ct = default);
    Task<Result<RcloneCoreStats>> GetCoreStatsAsync(string group, CancellationToken ct = default);
    Task<Result> DeleteStatsGroupAsync(string group, CancellationToken ct = default);
    Task<Result> StopJobAsync(long jobId, CancellationToken ct = default);
}

public sealed class RcloneRcClient(
    HttpClient httpClient,
    IRcloneDaemonService daemonService) : IRcloneRcClient
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Creates HTTP JSON content with an exact <c>Content-Type: application/json</c> header
    /// (without <c>; charset=utf-8</c>) and zero UTF-8 BOM, as required by rclone's RC HTTP server.
    /// </summary>
    public static ByteArrayContent CreateJsonContent(string jsonBody)
    {
        ArgumentNullException.ThrowIfNull(jsonBody);
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(jsonBody));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return content;
    }

    public async Task<Result<JsonDocument>> PostAsync(string endpoint, object? payload, CancellationToken ct = default)
    {
        if (!daemonService.IsRunning
            || string.IsNullOrWhiteSpace(daemonService.EndpointUrl)
            || string.IsNullOrWhiteSpace(daemonService.BasicAuthHeaderValue))
        {
            return Result<JsonDocument>.Failure(
                SievraConstants.ErrorCodes.DaemonOffline,
                daemonService.StartupError ?? "rclone rcd daemon is offline.");
        }

        var normalizedEndpoint = endpoint.StartsWith('/') ? endpoint : "/" + endpoint;
        var url = daemonService.EndpointUrl.TrimEnd('/') + normalizedEndpoint;
        var jsonBody = payload is null ? "{}" : JsonSerializer.Serialize(payload, SerializerOptions);

        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", daemonService.BasicAuthHeaderValue);
        request.Content = CreateJsonContent(jsonBody);

        try
        {
            using var response = await httpClient.SendAsync(request, ct).ConfigureAwait(false);
            var responseText = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                var rcloneErr = ExtractErrorMessage(responseText)
                    ?? $"rclone RC '{normalizedEndpoint}' returned HTTP {(int)response.StatusCode}.";
                return Result<JsonDocument>.Failure(SievraConstants.ErrorCodes.RcloneError, rcloneErr);
            }

            if (string.IsNullOrWhiteSpace(responseText))
            {
                return Result<JsonDocument>.Success(JsonDocument.Parse("{}"));
            }

            return Result<JsonDocument>.Success(JsonDocument.Parse(responseText));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Result<JsonDocument>.Failure(
                SievraConstants.ErrorCodes.RcloneError,
                $"Failed to communicate with rclone RC '{normalizedEndpoint}': {ex.Message}");
        }
    }

    public async Task<Result<RcloneAboutResult>> GetAboutOrFsInfoAsync(string fsSpec, CancellationToken ct = default)
    {
        var aboutResult = await PostAsync("/operations/about", new { fs = fsSpec }, ct).ConfigureAwait(false);
        if (aboutResult.IsSuccess && aboutResult.Value is not null)
        {
            using var doc = aboutResult.Value;
            var root = doc.RootElement;
            long? total = TryGetInt64(root, "total");
            long? used = TryGetInt64(root, "used");
            long? free = TryGetInt64(root, "free");

            if (total.HasValue || used.HasValue)
            {
                return Result<RcloneAboutResult>.Success(new RcloneAboutResult(true, total, used, free));
            }
        }

        // Fallback to /operations/fsinfo for backends that do not support About (e.g. S3/R2/some SMB shares)
        var fsInfoResult = await PostAsync("/operations/fsinfo", new { fs = fsSpec }, ct).ConfigureAwait(false);
        if (fsInfoResult.IsSuccess && fsInfoResult.Value is not null)
        {
            fsInfoResult.Value.Dispose();
            return Result<RcloneAboutResult>.Success(new RcloneAboutResult(false, null, null, null));
        }

        var error = fsInfoResult.Error ?? aboutResult.Error ?? new Error(SievraConstants.ErrorCodes.RcloneError, "Connection test failed.");
        return Result<RcloneAboutResult>.Failure(error);
    }

    public async Task<Result<IReadOnlyList<RemoteFolderDto>>> ListFoldersAsync(
        string fsSpec,
        string subPath,
        CancellationToken ct = default)
    {
        var normalizedSub = (subPath ?? string.Empty).Replace('\\', '/').Trim('/');
        var payload = new
        {
            fs = fsSpec,
            remote = normalizedSub,
            opt = new
            {
                dirsOnly = true,
                noModTime = true,
                noMimeType = true
            }
        };

        var result = await PostAsync("/operations/list", payload, ct).ConfigureAwait(false);
        if (result.IsFailure)
        {
            return Result<IReadOnlyList<RemoteFolderDto>>.Failure(result.Error!);
        }

        using var doc = result.Value!;
        var folders = new List<RemoteFolderDto>();

        if (doc.RootElement.TryGetProperty("list", out var listElement) && listElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in listElement.EnumerateArray())
            {
                var isDir = TryGetBoolean(item, "IsDir");
                if (!isDir)
                {
                    continue;
                }

                var name = item.TryGetProperty("Name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String
                    ? nameProp.GetString()
                    : null;
                var path = item.TryGetProperty("Path", out var pathProp) && pathProp.ValueKind == JsonValueKind.String
                    ? pathProp.GetString()
                    : null;

                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                var effectivePath = string.IsNullOrWhiteSpace(path)
                    ? (string.IsNullOrEmpty(normalizedSub) ? name : $"{normalizedSub}/{name}")
                    : path.Trim('/');

                folders.Add(new RemoteFolderDto(name, effectivePath));
            }
        }

        folders.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        return Result<IReadOnlyList<RemoteFolderDto>>.Success(folders);
    }

    public async Task<Result> MakeDirectoryAsync(string fsSpec, string remotePath, CancellationToken ct = default)
    {
        var normalizedRemote = (remotePath ?? string.Empty).Replace('\\', '/').Trim('/');
        var result = await PostAsync("/operations/mkdir", new { fs = fsSpec, remote = normalizedRemote }, ct).ConfigureAwait(false);
        if (result.IsFailure)
        {
            return Result.Failure(result.Error!);
        }

        result.Value?.Dispose();
        return Result.Success();
    }

    public async Task<Result> CreateConfigAsync(Dictionary<string, object?> payload, CancellationToken ct = default)
    {
        var result = await PostAsync("/config/create", payload, ct).ConfigureAwait(false);
        if (result.IsFailure)
        {
            return Result.Failure(result.Error!);
        }

        result.Value?.Dispose();
        return Result.Success();
    }

    public async Task<Result> DeleteConfigAsync(string remoteName, CancellationToken ct = default)
    {
        var result = await PostAsync("/config/delete", new { name = remoteName }, ct).ConfigureAwait(false);
        if (result.IsFailure)
        {
            return Result.Failure(result.Error!);
        }

        result.Value?.Dispose();
        return Result.Success();
    }

    public async Task<Result<long>> StartAsyncSyncJobAsync(
        string endpoint,
        Dictionary<string, object?> payload,
        CancellationToken ct = default)
    {
        var result = await PostAsync(endpoint, payload, ct).ConfigureAwait(false);
        if (result.IsFailure)
        {
            return Result<long>.Failure(result.Error!);
        }

        using var doc = result.Value!;
        var jobId = TryGetInt64(doc.RootElement, "jobid");
        if (!jobId.HasValue)
        {
            return Result<long>.Failure(SievraConstants.ErrorCodes.RcloneError, "rclone RC did not return an async jobid.");
        }

        return Result<long>.Success(jobId.Value);
    }

    public async Task<Result<RcloneJobStatus>> GetJobStatusAsync(long jobId, CancellationToken ct = default)
    {
        var result = await PostAsync("/job/status", new { jobid = jobId }, ct).ConfigureAwait(false);
        if (result.IsFailure)
        {
            return Result<RcloneJobStatus>.Failure(result.Error!);
        }

        using var doc = result.Value!;
        var root = doc.RootElement;
        var finished = TryGetBoolean(root, "finished");
        var success = TryGetBoolean(root, "success");
        var rawError = root.TryGetProperty("error", out var errProp) && errProp.ValueKind == JsonValueKind.String
            ? errProp.GetString()
            : null;
        var error = string.IsNullOrWhiteSpace(rawError)
            ? null
            : DaemonLogBuffer.StripAnsiEscapeCodes(rawError).Trim();
        var duration = root.TryGetProperty("duration", out var durProp) && durProp.ValueKind == JsonValueKind.Number && durProp.TryGetDouble(out var d) ? d : 0d;

        return Result<RcloneJobStatus>.Success(new RcloneJobStatus(
            jobId,
            finished,
            success,
            string.IsNullOrWhiteSpace(error) ? null : error,
            duration));
    }

    public async Task<Result<RcloneCoreStats>> GetCoreStatsAsync(string group, CancellationToken ct = default)
    {
        var result = await PostAsync("/core/stats", new { group }, ct).ConfigureAwait(false);
        if (result.IsFailure)
        {
            return Result<RcloneCoreStats>.Failure(result.Error!);
        }

        using var doc = result.Value!;
        var root = doc.RootElement;

        var bytes = TryGetInt64(root, "bytes") ?? 0L;
        var totalBytes = TryGetInt64(root, "totalBytes") ?? 0L;
        var speed = root.TryGetProperty("speed", out var spd)
            && spd.ValueKind == JsonValueKind.Number
            && spd.TryGetDouble(out var s) ? s : 0d;
        var transfers = (int)(TryGetInt64(root, "transfers") ?? 0L);
        var totalTransfers = (int)(TryGetInt64(root, "totalTransfers") ?? 0L);
        var errors = (int)(TryGetInt64(root, "errors") ?? 0L);

        string? currentFile = null;
        if (root.TryGetProperty("transferring", out var transferring)
            && transferring.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in transferring.EnumerateArray())
            {
                if (item.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String)
                {
                    currentFile = nameProp.GetString();
                    if (!string.IsNullOrWhiteSpace(currentFile))
                    {
                        break;
                    }
                }
            }
        }

        return Result<RcloneCoreStats>.Success(new RcloneCoreStats(
            bytes,
            totalBytes,
            speed,
            transfers,
            totalTransfers,
            errors,
            currentFile));
    }

    public async Task<Result> DeleteStatsGroupAsync(string group, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(group))
        {
            return Result.Success();
        }

        var result = await PostAsync("/core/stats-delete", new { group }, ct).ConfigureAwait(false);
        if (result.IsFailure)
        {
            return Result.Failure(result.Error!);
        }

        result.Value?.Dispose();
        return Result.Success();
    }

    public async Task<Result> StopJobAsync(long jobId, CancellationToken ct = default)
    {
        var result = await PostAsync("/job/stop", new { jobid = jobId }, ct).ConfigureAwait(false);
        if (result.IsFailure)
        {
            return Result.Failure(result.Error!);
        }

        result.Value?.Dispose();
        return Result.Success();
    }

    private static bool TryGetBoolean(JsonElement root, string propertyName)
    {
        if (root.TryGetProperty(propertyName, out var prop)
            && prop.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return prop.ValueKind == JsonValueKind.True;
        }

        return false;
    }

    private static long? TryGetInt64(JsonElement root, string propertyName)
    {
        if (root.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.Number)
        {
            if (prop.TryGetInt64(out var val))
            {
                return val;
            }
        }

        return null;
    }

    private static string? ExtractErrorMessage(string responseText)
    {
        if (string.IsNullOrWhiteSpace(responseText))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(responseText);
            if (doc.RootElement.TryGetProperty("error", out var errProp)
                && errProp.ValueKind == JsonValueKind.String)
            {
                var cleaned = DaemonLogBuffer.StripAnsiEscapeCodes(errProp.GetString()).Trim();
                return string.IsNullOrWhiteSpace(cleaned) ? null : cleaned;
            }
        }
        catch
        {
            // Non-JSON response body.
        }

        var stripped = DaemonLogBuffer.StripAnsiEscapeCodes(responseText).Trim();
        if (string.IsNullOrWhiteSpace(stripped))
        {
            return null;
        }

        return stripped.Length > 240 ? stripped[..240] : stripped;
    }
}
