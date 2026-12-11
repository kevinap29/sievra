using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Sievra.Contracts;
using Sievra.Contracts.Platform;
using Sievra.Infrastructure.Security;
using Sievra.Infrastructure.Sync;
using Sievra.Shared.Kernel.Paths;
using Sievra.Shared.Kernel.Primitives;

namespace Sievra.Infrastructure.Rclone;

public interface IRcloneDaemonService : IDisposable, IAsyncDisposable
{
    bool IsRunning { get; }
    bool IsRcloneBinaryPresent { get; }
    string? RcloneVersion { get; }
    string? EndpointUrl { get; }
    string? EndpointDisplay { get; }
    int? ProcessId { get; }
    string? StartupError { get; }
    string? BasicAuthHeaderValue { get; }

    Task<Result> StartAsync(CancellationToken ct = default);
    Task StopAsync(CancellationToken ct = default);
}

public sealed class RcloneDaemonService(
    AppPaths appPaths,
    IDpapiKeyStore dpapiKeyStore,
    IDaemonLogBuffer logBuffer,
    IDaemonStateNotifier stateNotifier,
    IHttpClientFactory httpClientFactory,
    ILogger<RcloneDaemonService> logger) : IRcloneDaemonService
{
    private const string RcloneEncryptedHeader = "RCLONE_ENCRYPT_V0:";

    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private volatile Process? _process;
    private IDisposable? _jobObject;
    private CancellationTokenSource? _watchdogCts;
    private Task? _watchdogTask;
    private volatile bool _intentionalStop;
    private volatile bool _isRunning;
    private string? _endpointUrl;
    private string? _endpointDisplay;
    private string? _rcloneVersion;
    private string? _startupError;
    private string? _basicAuthHeaderValue;
    private int? _processId;

    public bool IsRunning
    {
        get
        {
            if (!_isRunning)
            {
                return false;
            }

            var proc = _process;
            if (proc is null)
            {
                return false;
            }

            try
            {
                return !proc.HasExited;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }
    }
    public bool IsRcloneBinaryPresent => File.Exists(appPaths.BundledRclonePath);
    public string? RcloneVersion => _rcloneVersion;
    public string? EndpointUrl => _endpointUrl;
    public string? EndpointDisplay => _endpointDisplay;
    public int? ProcessId => IsRunning ? _processId : null;
    public string? StartupError => _startupError;
    public string? BasicAuthHeaderValue => _basicAuthHeaderValue;

    public async Task<Result> StartAsync(CancellationToken ct = default)
    {
        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsRunning)
            {
                return Result.Success();
            }

            _intentionalStop = false;
            _startupError = null;
            appPaths.EnsureDirectoriesExist();

            if (!IsRcloneBinaryPresent)
            {
                _startupError = $"Bundled rclone.exe not found at '{appPaths.BundledRclonePath}'. Run scripts/fetch-rclone.ps1 to install the sidecar.";
                logBuffer.Add(SievraConstants.LogLevels.Warn, _startupError);
                stateNotifier.NotifyStateChanged();
                return Result.Failure(SievraConstants.ErrorCodes.DaemonOffline, _startupError);
            }

            string masterKey;
            try
            {
                masterKey = await dpapiKeyStore.GetOrCreateMasterKeyAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _startupError = $"Failed to initialize DPAPI master key: {ex.Message}";
                logBuffer.Add(SievraConstants.LogLevels.Error, _startupError);
                stateNotifier.NotifyStateChanged();
                return Result.Failure(SievraConstants.ErrorCodes.DaemonOffline, _startupError);
            }

            var encryptionResult = await EnsureConfigEncryptedAsync(masterKey, ct).ConfigureAwait(false);
            if (encryptionResult.IsFailure)
            {
                _startupError = encryptionResult.Error!.Message;
                logBuffer.Add(SievraConstants.LogLevels.Error, _startupError);
                stateNotifier.NotifyStateChanged();
                return encryptionResult;
            }

            var port = AllocateFreeLocalPort();
            var rcUser = "sievra-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
            var rcPass = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            var authHeader = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{rcUser}:{rcPass}"));

            var startInfo = new ProcessStartInfo
            {
                FileName = appPaths.BundledRclonePath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = appPaths.DataRoot
            };

            foreach (var arg in RclonePayloadBuilder.BuildRcdStartArguments(port, appPaths.RcloneConfigPath))
            {
                startInfo.ArgumentList.Add(arg);
            }

            // Secrets strictly passed via process environment variables — NEVER via CLI arguments
            startInfo.Environment["RCLONE_CONFIG_PASS"] = masterKey;
            startInfo.Environment["RCLONE_RC_USER"] = rcUser;
            startInfo.Environment["RCLONE_RC_PASS"] = rcPass;

            var proc = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
            proc.OutputDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                {
                    logBuffer.Add(SievraConstants.LogLevels.Info, $"[rclone] {e.Data}");
                }
            };
            proc.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                {
                    var level = e.Data.Contains("ERROR", StringComparison.OrdinalIgnoreCase)
                        ? SievraConstants.LogLevels.Error
                        : SievraConstants.LogLevels.Info;
                    logBuffer.Add(level, $"[rclone] {e.Data}");
                }
            };

            if (!proc.Start())
            {
                proc.Dispose();
                _startupError = "Failed to start rclone rcd process.";
                logBuffer.Add(SievraConstants.LogLevels.Error, _startupError);
                stateNotifier.NotifyStateChanged();
                return Result.Failure(SievraConstants.ErrorCodes.DaemonOffline, _startupError);
            }

            if (OperatingSystem.IsWindows())
            {
                try
                {
                    var jobObject = new WindowsJobObject();
                    jobObject.AssignProcess(proc);
                    _jobObject?.Dispose();
                    _jobObject = jobObject;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Could not bind rclone sidecar to Windows Job Object.");
                    logBuffer.Add(SievraConstants.LogLevels.Warn, $"Windows Job Object warning: {ex.Message}");
                }
            }

            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            _process = proc;
            _processId = proc.Id;
            _endpointDisplay = $"127.0.0.1:{port}";
            _endpointUrl = $"http://{_endpointDisplay}";
            _basicAuthHeaderValue = authHeader;

            var ready = await WaitForDaemonReadyAsync(_endpointUrl, authHeader, proc, ct).ConfigureAwait(false);
            if (!ready)
            {
                await CleanupProcessInternalAsync().ConfigureAwait(false);
                _startupError = "rclone rcd failed health check (/core/noop) during startup.";
                logBuffer.Add(SievraConstants.LogLevels.Error, _startupError);
                stateNotifier.NotifyStateChanged();
                return Result.Failure(SievraConstants.ErrorCodes.DaemonOffline, _startupError);
            }

            _rcloneVersion = await FetchRcloneVersionAsync(_endpointUrl, authHeader, ct).ConfigureAwait(false);
            _isRunning = true;

            logBuffer.Add(
                SievraConstants.LogLevels.Info,
                $"rclone rcd online at {_endpointDisplay} (PID {_processId}, {_rcloneVersion ?? "unknown version"}) with per-session HTTP Basic Auth.");

            StartWatchdog();
            stateNotifier.NotifyStateChanged();
            return Result.Success();
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _intentionalStop = true;
            await StopWatchdogAsync().ConfigureAwait(false);

            if (_isRunning && _endpointUrl is not null && _basicAuthHeaderValue is not null)
            {
                try
                {
                    using var quitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    quitCts.CancelAfter(TimeSpan.FromSeconds(3));
                    await PostSimpleAsync(_endpointUrl, _basicAuthHeaderValue, "/core/quit", quitCts.Token).ConfigureAwait(false);
                }
                catch
                {
                    // Fallback to process termination below.
                }
            }

            if (_process is { HasExited: false } proc)
            {
                try
                {
                    using var waitCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await proc.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
                }
                catch
                {
                    // Timeout waiting for graceful exit; force kill below.
                }
            }

            await CleanupProcessInternalAsync().ConfigureAwait(false);
            logBuffer.Add(SievraConstants.LogLevels.Info, "rclone rcd sidecar stopped.");
            stateNotifier.NotifyStateChanged();
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public void Dispose()
    {
        _intentionalStop = true;
        try { _watchdogCts?.Cancel(); } catch { /* ignore */ }
        _watchdogCts?.Dispose();
        _watchdogCts = null;
        _watchdogTask = null;
        _ = CleanupProcessInternalAsync();
        _lifecycleLock.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        _lifecycleLock.Dispose();
    }

    private async Task<Result> EnsureConfigEncryptedAsync(string masterKey, CancellationToken ct)
    {
        var configPath = appPaths.RcloneConfigPath;
        if (File.Exists(configPath))
        {
            var firstLine = await ReadFirstLineAsync(configPath, ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(firstLine)
                && firstLine.StartsWith(RcloneEncryptedHeader, StringComparison.Ordinal))
            {
                return Result.Success();
            }

            // If file exists with plaintext content, do not blindly overwrite; still attempt explicit encryption set.
        }
        else
        {
            // Write strictly 0 bytes (zero UTF-8 BOM) so rclone config encryption set parses cleanly.
            await File.WriteAllBytesAsync(configPath, [], ct).ConfigureAwait(false);
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = appPaths.BundledRclonePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = appPaths.DataRoot
        };

        startInfo.ArgumentList.Add("config");
        startInfo.ArgumentList.Add("encryption");
        startInfo.ArgumentList.Add("set");
        startInfo.ArgumentList.Add("--config");
        startInfo.ArgumentList.Add(configPath);

        using var proc = new Process { StartInfo = startInfo };
        if (!proc.Start())
        {
            return Result.Failure(SievraConstants.ErrorCodes.DaemonOffline, "Failed to start rclone config encryption bootstrap.");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);

        // Provide new password + confirmation via stdin (never CLI arguments)
        await proc.StandardInput.WriteLineAsync(masterKey.AsMemory(), timeoutCts.Token).ConfigureAwait(false);
        await proc.StandardInput.WriteLineAsync(masterKey.AsMemory(), timeoutCts.Token).ConfigureAwait(false);
        await proc.StandardInput.FlushAsync(timeoutCts.Token).ConfigureAwait(false);
        proc.StandardInput.Close();

        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
            return Result.Failure(SievraConstants.ErrorCodes.DaemonOffline, "Timed out encrypting rclone.conf on first run.");
        }

        _ = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);

        if (proc.ExitCode != 0)
        {
            return Result.Failure(
                SievraConstants.ErrorCodes.DaemonOffline,
                $"rclone config encryption set exited with code {proc.ExitCode}: {stderr.Trim()}");
        }

        var header = await ReadFirstLineAsync(configPath, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(header) || !header.StartsWith(RcloneEncryptedHeader, StringComparison.Ordinal))
        {
            return Result.Failure(
                SievraConstants.ErrorCodes.DaemonOffline,
                "rclone.conf encryption verification failed: expected RCLONE_ENCRYPT_V0: header.");
        }

        logBuffer.Add(SievraConstants.LogLevels.Info, "Initialized DPAPI-protected encrypted rclone.conf (RCLONE_ENCRYPT_V0).");
        return Result.Success();
    }

    private static async Task<string?> ReadFirstLineAsync(string filePath, CancellationToken ct)
    {
        using var reader = new StreamReader(filePath, Encoding.UTF8);
        return await reader.ReadLineAsync(ct).ConfigureAwait(false);
    }

    private static int AllocateFreeLocalPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private async Task<bool> WaitForDaemonReadyAsync(
        string endpointUrl,
        string basicAuthHeader,
        Process proc,
        CancellationToken ct)
    {
        using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadlineCts.CancelAfter(TimeSpan.FromSeconds(10));

        while (!deadlineCts.IsCancellationRequested)
        {
            if (proc.HasExited)
            {
                return false;
            }

            try
            {
                using var resp = await PostSimpleAsync(endpointUrl, basicAuthHeader, "/core/noop", deadlineCts.Token).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    return true;
                }
            }
            catch
            {
                // Daemon still binding port; retry shortly.
            }

            try
            {
                await Task.Delay(200, deadlineCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        return false;
    }

    private async Task<string?> FetchRcloneVersionAsync(string endpointUrl, string basicAuthHeader, CancellationToken ct)
    {
        try
        {
            using var resp = await PostSimpleAsync(endpointUrl, basicAuthHeader, "/core/version", ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            if (doc.RootElement.TryGetProperty("version", out var versionProp))
            {
                return versionProp.GetString();
            }
        }
        catch
        {
            // Non-fatal.
        }

        return null;
    }

    private async Task<HttpResponseMessage> PostSimpleAsync(
        string endpointUrl,
        string basicAuthHeader,
        string path,
        CancellationToken ct)
    {
        var client = httpClientFactory.CreateClient("SievraRcloneWatchdog");
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{endpointUrl}{path}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", basicAuthHeader);
        req.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        return await client.SendAsync(req, ct).ConfigureAwait(false);
    }

    private void StartWatchdog()
    {
        _watchdogCts?.Cancel();
        _watchdogCts?.Dispose();
        _watchdogCts = new CancellationTokenSource();
        var token = _watchdogCts.Token;

        _watchdogTask = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                if (_intentionalStop)
                {
                    break;
                }

                var healthy = false;
                if (IsRunning && _endpointUrl is not null && _basicAuthHeaderValue is not null)
                {
                    try
                    {
                        using var pingCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                        pingCts.CancelAfter(TimeSpan.FromSeconds(4));
                        using var resp = await PostSimpleAsync(_endpointUrl, _basicAuthHeaderValue, "/core/noop", pingCts.Token).ConfigureAwait(false);
                        healthy = resp.IsSuccessStatusCode;
                    }
                    catch
                    {
                        healthy = false;
                    }
                }

                if (!healthy && !_intentionalStop)
                {
                    logBuffer.Add(SievraConstants.LogLevels.Warn, "rclone rcd health check failed; attempting automatic restart...");
                    await CleanupProcessOnCrashAsync().ConfigureAwait(false);
                    await Task.Delay(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
                    var restart = await StartAsync(token).ConfigureAwait(false);
                    if (restart.IsFailure)
                    {
                        logBuffer.Add(SievraConstants.LogLevels.Error, $"Automatic sidecar restart failed: {restart.Error!.Message}");
                    }

                    break; // New StartAsync launches a fresh watchdog
                }
            }
        }, token);
    }

    private async Task StopWatchdogAsync()
    {
        if (_watchdogCts is null)
        {
            return;
        }

        try
        {
            await _watchdogCts.CancelAsync().ConfigureAwait(false);
            if (_watchdogTask is not null)
            {
                await _watchdogTask.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }
        finally
        {
            _watchdogCts.Dispose();
            _watchdogCts = null;
            _watchdogTask = null;
        }
    }

    private async Task CleanupProcessOnCrashAsync()
    {
        await _lifecycleLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await CleanupProcessInternalAsync().ConfigureAwait(false);
            stateNotifier.NotifyStateChanged();
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private Task CleanupProcessInternalAsync()
    {
        _isRunning = false;
        _processId = null;
        _endpointUrl = null;
        _endpointDisplay = null;
        _basicAuthHeaderValue = null;

        if (_process is not null)
        {
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Process may have already exited.
            }
            finally
            {
                _process.Dispose();
                _process = null;
            }
        }

        _jobObject?.Dispose();
        _jobObject = null;
        return Task.CompletedTask;
    }
}
