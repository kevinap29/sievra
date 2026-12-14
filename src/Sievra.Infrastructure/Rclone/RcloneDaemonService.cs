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
    void NotifySystemResume(TimeSpan gracePeriod);
}

public sealed class RcloneDaemonService(
    AppPaths appPaths,
    IDpapiKeyStore dpapiKeyStore,
    IDaemonLogBuffer logBuffer,
    IDaemonStateNotifier stateNotifier,
    IHttpClientFactory httpClientFactory,
    ILogger<RcloneDaemonService> logger) : IRcloneDaemonService
{
    public const string HealthCheckEndpoint = "/rc/noopauth";
    public const int MaxWatchdogRestartAttempts = 5;
    public const int MaxConsecutiveHealthCheckFailures = 2;

    private const int MaxFailureBodySnippetLength = 200;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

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
    private long _resumeGraceUntilUtcTicks;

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

    public Task<Result> StartAsync(CancellationToken ct = default)
        => StartInternalAsync(ct, isAutoRestart: false);

    public void NotifySystemResume(TimeSpan gracePeriod)
    {
        if (gracePeriod <= TimeSpan.Zero)
        {
            return;
        }

        var graceUntilTicks = DateTime.UtcNow.Add(gracePeriod).Ticks;
        long current;
        do
        {
            current = Interlocked.Read(ref _resumeGraceUntilUtcTicks);
            if (graceUntilTicks <= current)
            {
                return;
            }
        }
        while (Interlocked.CompareExchange(ref _resumeGraceUntilUtcTicks, graceUntilTicks, current) != current);

        logBuffer.Add(
            SievraConstants.LogLevels.Info,
            $"System resume detected; deferring watchdog restarts for running rclone sidecar for {(int)Math.Ceiling(gracePeriod.TotalSeconds)}s.");
    }

    public bool IsWithinResumeGraceWindow(DateTime? utcNow = null)
        => (utcNow ?? DateTime.UtcNow).Ticks < Interlocked.Read(ref _resumeGraceUntilUtcTicks);

    public static bool ShouldDeferWatchdogRestartForResume(
        bool processRunning,
        DateTime utcNow,
        long resumeGraceUntilUtcTicks)
        => processRunning && utcNow.Ticks < resumeGraceUntilUtcTicks;

    private async Task<Result> StartInternalAsync(CancellationToken ct, bool isAutoRestart)
    {
        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (isAutoRestart && (_intentionalStop || ct.IsCancellationRequested))
            {
                return Result.Success();
            }

            if (IsRunning)
            {
                return Result.Success();
            }

            if (!isAutoRestart)
            {
                _intentionalStop = false;
            }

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

            // Strip conflicting inherited rclone password overrides before injecting Sievra's secrets
            RcloneEncryptionPromptDriver.SanitizeEncryptionProcessEnvironment(
                startInfo.Environment,
                includeConfigPass: false);

            // Secrets strictly passed via process environment variables — NEVER via CLI arguments
            startInfo.Environment["RCLONE_CONFIG_PASS"] = masterKey;
            startInfo.Environment["RCLONE_RC_USER"] = rcUser;
            startInfo.Environment["RCLONE_RC_PASS"] = rcPass;

            var startupStderr = new StartupStderrCapture();
            var proc = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
            proc.OutputDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                {
                    var sanitized = SanitizeRuntimeSecret(e.Data, masterKey, rcPass, authHeader).Trim();
                    if (!string.IsNullOrEmpty(sanitized))
                    {
                        logBuffer.Add(SievraConstants.LogLevels.Info, $"[rclone] {sanitized}");
                    }
                }
            };
            proc.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                {
                    var sanitized = SanitizeRuntimeSecret(e.Data, masterKey, rcPass, authHeader).Trim();
                    if (string.IsNullOrEmpty(sanitized))
                    {
                        return;
                    }

                    if (startupStderr.IsActive)
                    {
                        startupStderr.Record(sanitized);
                    }

                    var level = sanitized.Contains("ERROR", StringComparison.OrdinalIgnoreCase)
                        ? SievraConstants.LogLevels.Error
                        : SievraConstants.LogLevels.Info;
                    logBuffer.Add(level, $"[rclone] {sanitized}");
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

            var (ready, failureDetail) = await WaitForDaemonReadyAsync(
                _endpointUrl,
                authHeader,
                masterKey,
                rcPass,
                proc,
                startupStderr,
                ct).ConfigureAwait(false);
            startupStderr.Stop();
            if (!ready)
            {
                await CleanupProcessInternalAsync().ConfigureAwait(false);
                _startupError = FormatStartupHealthCheckFailure(failureDetail, masterKey, rcPass, authHeader);
                logBuffer.Add(SievraConstants.LogLevels.Error, _startupError);
                stateNotifier.NotifyStateChanged();
                return Result.Failure(SievraConstants.ErrorCodes.DaemonOffline, _startupError);
            }

            _rcloneVersion = await FetchRcloneVersionAsync(_endpointUrl, authHeader, ct).ConfigureAwait(false);
            _isRunning = true;

            logBuffer.Add(
                SievraConstants.LogLevels.Info,
                $"rclone rcd online at {_endpointDisplay} (PID {_processId}, {_rcloneVersion ?? "unknown version"}) with per-session HTTP Basic Auth.");

            StartWatchdog(cancelPrevious: !isAutoRestart);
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
        // Signal intentional stop and cancel any in-flight watchdog recovery BEFORE waiting on _lifecycleLock
        // so shutdown does not block behind a 10s WaitForDaemonReadyAsync retry.
        _intentionalStop = true;
        var earlyWatchdogCts = _watchdogCts;
        if (earlyWatchdogCts is not null)
        {
            try { await earlyWatchdogCts.CancelAsync().ConfigureAwait(false); } catch (ObjectDisposedException) { /* already disposed */ }
        }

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
                    using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    waitCts.CancelAfter(TimeSpan.FromSeconds(5));
                    await proc.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
                }
                catch
                {
                    // Timeout or cancellation waiting for graceful exit; force kill below.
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
        var cts = _watchdogCts;
        _watchdogCts = null;
        _watchdogTask = null;
        try { cts?.Cancel(); } catch (ObjectDisposedException) { /* ignore */ }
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
            if (await RcloneEncryptionPromptDriver.IsEncryptedConfigFileAsync(configPath, ct).ConfigureAwait(false))
            {
                return Result.Success();
            }

            // If file exists with plaintext or 0-byte leftover content, do not blindly overwrite; still attempt explicit encryption set.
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
            StandardInputEncoding = Utf8NoBom,
            WorkingDirectory = appPaths.DataRoot
        };

        startInfo.ArgumentList.Add("config");
        startInfo.ArgumentList.Add("encryption");
        startInfo.ArgumentList.Add("set");
        startInfo.ArgumentList.Add("--config");
        startInfo.ArgumentList.Add(configPath);

        // Strip inherited rclone password env vars so rclone prompts cleanly over stdin
        RcloneEncryptionPromptDriver.SanitizeEncryptionProcessEnvironment(
            startInfo.Environment,
            includeConfigPass: true);

        using var proc = new Process { StartInfo = startInfo };
        if (!proc.Start())
        {
            return Result.Failure(SievraConstants.ErrorCodes.DaemonOffline, "Failed to start rclone config encryption bootstrap.");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));

        RclonePromptExchangeResult exchange;
        try
        {
            exchange = await RcloneEncryptionPromptDriver.ExchangeNewPasswordAsync(
                proc.StandardInput,
                proc.StandardOutput,
                proc.StandardError,
                masterKey,
                timeoutCts.Token).ConfigureAwait(false);

            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
            var message = ct.IsCancellationRequested
                ? "Cancelled encrypting rclone.conf on first run."
                : "Timed out encrypting rclone.conf on first run.";
            return Result.Failure(SievraConstants.ErrorCodes.DaemonOffline, message);
        }
        finally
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
                // Process may have already exited or been terminated above.
            }
        }

        if (proc.ExitCode != 0)
        {
            var rawDiagnostic = !string.IsNullOrWhiteSpace(exchange.StandardError)
                ? exchange.StandardError
                : exchange.StandardOutput;
            var sanitizedDiagnostic = RcloneEncryptionPromptDriver
                .SanitizeDiagnosticOutput(rawDiagnostic, masterKey)
                .Trim();

            return Result.Failure(
                SievraConstants.ErrorCodes.DaemonOffline,
                $"rclone config encryption set exited with code {proc.ExitCode}: {sanitizedDiagnostic}");
        }

        if (!await RcloneEncryptionPromptDriver.IsEncryptedConfigFileAsync(configPath, ct).ConfigureAwait(false))
        {
            return Result.Failure(
                SievraConstants.ErrorCodes.DaemonOffline,
                $"rclone.conf encryption verification failed: expected {RcloneEncryptionPromptDriver.EncryptedConfigHeader} header.");
        }

        logBuffer.Add(SievraConstants.LogLevels.Info, "Initialized DPAPI-protected encrypted rclone.conf (RCLONE_ENCRYPT_V0).");
        return Result.Success();
    }

    private static int AllocateFreeLocalPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public static TimeSpan ComputeRestartBackoffDelay(int attemptNumber)
    {
        var clamped = Math.Clamp(attemptNumber, 1, 6);
        var seconds = Math.Min(60, 2 * (1 << (clamped - 1)));
        return TimeSpan.FromSeconds(seconds);
    }

    public static bool ShouldTriggerWatchdogRestart(bool processRunning, int consecutivePingFailures)
        => !processRunning || consecutivePingFailures >= MaxConsecutiveHealthCheckFailures;

    public static string FormatStartupHealthCheckFailure(
        string? failureDetail,
        string? masterKey,
        string? rcPass,
        string? basicAuthHeader = null)
    {
        var sanitized = SanitizeRuntimeSecret(failureDetail, masterKey, rcPass, basicAuthHeader).Trim();
        return string.IsNullOrEmpty(sanitized)
            ? $"rclone rcd failed health check ({HealthCheckEndpoint}) during startup."
            : $"rclone rcd failed health check ({HealthCheckEndpoint}) during startup: {sanitized}";
    }

    private static string SanitizeRuntimeSecret(
        string? raw,
        string? masterKey,
        string? rcPass,
        string? basicAuthHeader)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        var sanitized = RcloneEncryptionPromptDriver.SanitizeDiagnosticOutput(raw, masterKey);
        if (!string.IsNullOrEmpty(rcPass))
        {
            sanitized = sanitized.Replace(rcPass, "[REDACTED]", StringComparison.Ordinal);
        }

        if (!string.IsNullOrEmpty(basicAuthHeader))
        {
            sanitized = sanitized.Replace(basicAuthHeader, "[REDACTED]", StringComparison.Ordinal);
        }

        return sanitized;
    }

    private async Task<(bool Ready, string? FailureDetail)> WaitForDaemonReadyAsync(
        string endpointUrl,
        string basicAuthHeader,
        string masterKey,
        string rcPass,
        Process proc,
        StartupStderrCapture startupStderr,
        CancellationToken ct)
    {
        using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadlineCts.CancelAfter(TimeSpan.FromSeconds(10));

        string? lastDetail = null;

        while (!deadlineCts.IsCancellationRequested)
        {
            if (proc.HasExited)
            {
                return (false, BuildProcessExitedDetail(proc, startupStderr));
            }

            try
            {
                using var resp = await PostSimpleAsync(endpointUrl, basicAuthHeader, HealthCheckEndpoint, deadlineCts.Token).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    return (true, null);
                }

                var statusText = string.IsNullOrWhiteSpace(resp.ReasonPhrase)
                    ? $"HTTP {(int)resp.StatusCode}"
                    : $"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}";

                string? bodySnippet = null;
                try
                {
                    var rawBody = await resp.Content.ReadAsStringAsync(deadlineCts.Token).ConfigureAwait(false);
                    var sanitizedBody = SanitizeRuntimeSecret(rawBody, masterKey, rcPass, basicAuthHeader).Trim();
                    if (!string.IsNullOrEmpty(sanitizedBody))
                    {
                        sanitizedBody = sanitizedBody
                            .Replace("\r", " ", StringComparison.Ordinal)
                            .Replace("\n", " ", StringComparison.Ordinal);
                        bodySnippet = sanitizedBody.Length <= MaxFailureBodySnippetLength
                            ? sanitizedBody
                            : sanitizedBody[..MaxFailureBodySnippetLength] + "...";
                    }
                }
                catch
                {
                    // Ignore body read failures when building diagnostic detail.
                }

                lastDetail = bodySnippet is null ? statusText : $"{statusText} ({bodySnippet})";
            }
            catch (OperationCanceledException) when (deadlineCts.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // Daemon still binding port; record latest error and retry shortly.
                lastDetail = SanitizeRuntimeSecret(ex.Message, masterKey, rcPass, basicAuthHeader).Trim();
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

        if (proc.HasExited)
        {
            return (false, BuildProcessExitedDetail(proc, startupStderr));
        }

        var detail = lastDetail ?? (ct.IsCancellationRequested ? "cancelled" : "timed out after 10s");
        var stderr = startupStderr.LastLine;
        if (!string.IsNullOrWhiteSpace(stderr)
            && !detail.Contains(stderr, StringComparison.Ordinal))
        {
            detail = $"{detail}; stderr: {stderr}";
        }

        return (false, detail);
    }

    private static string BuildProcessExitedDetail(Process proc, StartupStderrCapture startupStderr)
    {
        int? exitCode = null;
        try
        {
            proc.WaitForExit(200);
            exitCode = proc.ExitCode;
        }
        catch
        {
            // Ignore if process exit code is unavailable.
        }

        var stderr = startupStderr.LastLine;
        var codePart = exitCode.HasValue
            ? $"process exited with code {exitCode.Value}"
            : "process exited unexpectedly";
        return string.IsNullOrWhiteSpace(stderr)
            ? codePart
            : $"{codePart} ({stderr})";
    }

    private sealed class StartupStderrCapture
    {
        private volatile bool _active = true;
        private volatile string? _lastLine;

        public bool IsActive => _active;
        public string? LastLine => _lastLine;

        public void Record(string sanitizedLine)
        {
            if (_active && !string.IsNullOrEmpty(sanitizedLine))
            {
                _lastLine = sanitizedLine;
            }
        }

        public void Stop() => _active = false;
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
        req.Content = RcloneRcClient.CreateJsonContent("{}");
        return await client.SendAsync(req, ct).ConfigureAwait(false);
    }

    private void StartWatchdog(bool cancelPrevious = true)
    {
        var previousCts = _watchdogCts;
        if (cancelPrevious && previousCts is not null)
        {
            try { previousCts.Cancel(); } catch (ObjectDisposedException) { /* already disposed */ }
        }

        var cts = new CancellationTokenSource();
        var token = cts.Token;
        _watchdogCts = cts;

        _watchdogTask = Task.Run(async () =>
        {
            try
            {
                var consecutivePingFailures = 0;
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
                while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
                {
                    if (_intentionalStop || token.IsCancellationRequested)
                    {
                        break;
                    }

                    var healthy = false;
                    var processRunning = IsRunning;
                    if (processRunning && _endpointUrl is not null && _basicAuthHeaderValue is not null)
                    {
                        try
                        {
                            using var pingCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                            pingCts.CancelAfter(TimeSpan.FromSeconds(4));
                            using var resp = await PostSimpleAsync(_endpointUrl, _basicAuthHeaderValue, HealthCheckEndpoint, pingCts.Token).ConfigureAwait(false);
                            healthy = resp.IsSuccessStatusCode;
                        }
                        catch
                        {
                            healthy = false;
                        }
                    }

                    if (healthy)
                    {
                        consecutivePingFailures = 0;
                        continue;
                    }

                    if (_intentionalStop || token.IsCancellationRequested)
                    {
                        break;
                    }

                    if (ShouldDeferWatchdogRestartForResume(
                        processRunning,
                        DateTime.UtcNow,
                        Interlocked.Read(ref _resumeGraceUntilUtcTicks)))
                    {
                        consecutivePingFailures = 0;
                        logBuffer.Add(
                            SievraConstants.LogLevels.Info,
                            "rclone rcd health check ping missed during system resume grace window; skipping restart.");
                        continue;
                    }

                    if (processRunning)
                    {
                        consecutivePingFailures++;
                        if (!ShouldTriggerWatchdogRestart(processRunning: true, consecutivePingFailures))
                        {
                            logBuffer.Add(
                                SievraConstants.LogLevels.Warn,
                                $"rclone rcd health check ping failed ({consecutivePingFailures}/{MaxConsecutiveHealthCheckFailures}); waiting for next tick before restarting.");
                            continue;
                        }
                    }

                    if (ShouldTriggerWatchdogRestart(processRunning, consecutivePingFailures))
                    {
                        logBuffer.Add(SievraConstants.LogLevels.Warn, "rclone rcd health check failed; attempting automatic restart...");
                        var recovered = false;

                        for (var attempt = 1; attempt <= MaxWatchdogRestartAttempts; attempt++)
                        {
                            await CleanupProcessOnCrashAsync(token).ConfigureAwait(false);
                            var delay = ComputeRestartBackoffDelay(attempt);
                            await Task.Delay(delay, token).ConfigureAwait(false);
                            if (_intentionalStop || token.IsCancellationRequested)
                            {
                                break;
                            }

                            var restart = await StartInternalAsync(token, isAutoRestart: true).ConfigureAwait(false);
                            if (_intentionalStop || token.IsCancellationRequested)
                            {
                                break;
                            }

                            if (restart.IsSuccess)
                            {
                                recovered = true;
                                logBuffer.Add(
                                    SievraConstants.LogLevels.Info,
                                    $"rclone rcd sidecar recovered on automatic restart attempt {attempt}/{MaxWatchdogRestartAttempts}.");
                                break;
                            }

                            logBuffer.Add(
                                SievraConstants.LogLevels.Warn,
                                $"Automatic sidecar restart attempt {attempt}/{MaxWatchdogRestartAttempts} failed: {restart.Error!.Message}");
                        }

                        if (!recovered && !_intentionalStop && !token.IsCancellationRequested)
                        {
                            _startupError = $"rclone rcd automatic restart failed after {MaxWatchdogRestartAttempts} attempts.";
                            logBuffer.Add(SievraConstants.LogLevels.Error, _startupError);
                            stateNotifier.NotifyStateChanged();
                        }

                        break; // New StartInternalAsync launched a fresh watchdog (or exhausted retries / aborted on shutdown)
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Expected on shutdown or watchdog replacement.
            }
            catch (ObjectDisposedException) when (_intentionalStop)
            {
                // Expected if sync Dispose() ran concurrently during shutdown.
            }
            finally
            {
                cts.Dispose();
            }
        }, CancellationToken.None);
    }

    private async Task StopWatchdogAsync()
    {
        var cts = _watchdogCts;
        var task = _watchdogTask;
        _watchdogCts = null;
        _watchdogTask = null;

        if (cts is null)
        {
            return;
        }

        try
        {
            await cts.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // Watchdog already exited and disposed its CTS.
        }

        if (task is not null)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected on shutdown.
            }
        }
    }

    private async Task CleanupProcessOnCrashAsync(CancellationToken ct)
    {
        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await CleanupProcessInternalAsync().ConfigureAwait(false);
            SievraRuntimeBootstrapper.CleanupStaleBisyncLockFiles(appPaths.BisyncWorkDir, logger, logBuffer);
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
                    _process.WaitForExit(2000);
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
