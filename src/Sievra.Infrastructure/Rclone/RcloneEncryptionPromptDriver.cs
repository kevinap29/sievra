using System.Text;
using Sievra.Infrastructure.Sync;

namespace Sievra.Infrastructure.Rclone;

public sealed record RclonePromptExchangeResult(
    int PromptsAnswered,
    string StandardOutput,
    string StandardError);

/// <summary>
/// Prompt-synchronized stdin driver for <c>rclone config encryption set</c>.
/// Writes password #1 only after rclone emits its first <c>password:</c> prompt and writes
/// password #2 only after rclone emits its second <c>password:</c> prompt, preventing
/// Go's per-prompt <c>bufio.NewReader(os.Stdin)</c> 4 KiB buffer from slurping and discarding
/// the confirmation password on anonymous pipes.
/// </summary>
public static class RcloneEncryptionPromptDriver
{
    public const string EncryptedConfigHeader = "RCLONE_ENCRYPT_V0:";

    private const string PromptToken = "password:";
    private const int TargetPromptCount = 2;
    private const int ReadBufferSize = 256;
    private const int MaxLeadingHeaderLines = 64;
    private const string RedactedPlaceholder = "[REDACTED]";

    private const string EnvConfigPass = "RCLONE_CONFIG_PASS";
    private const string EnvPasswordCommand = "RCLONE_PASSWORD_COMMAND";
    private const string EnvConfigPassFile = "RCLONE_CONFIG_PASS_FILE";
    private const string EnvPasswordChange = "RCLONE_PASSWORD_CHANGE";

    private static readonly string[] AlwaysSanitizedEnvVars =
    [
        EnvPasswordCommand,
        EnvConfigPassFile,
        EnvPasswordChange
    ];

    private static readonly string[] BootstrapSanitizedEnvVars =
    [
        EnvConfigPass,
        EnvPasswordCommand,
        EnvConfigPassFile,
        EnvPasswordChange
    ];

    /// <summary>
    /// Removes inherited rclone password environment variables case-insensitively so external host
    /// configuration cannot hijack first-run encryption or override Sievra's DPAPI master key.
    /// </summary>
    public static void SanitizeEncryptionProcessEnvironment(
        IDictionary<string, string?> environment,
        bool includeConfigPass = true)
    {
        ArgumentNullException.ThrowIfNull(environment);

        var targets = includeConfigPass ? BootstrapSanitizedEnvVars : AlwaysSanitizedEnvVars;
        List<string>? keysToRemove = null;

        foreach (var key in environment.Keys)
        {
            if (IsTargetEnvironmentVariable(key, targets))
            {
                keysToRemove ??= [];
                keysToRemove.Add(key);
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

    /// <summary>
    /// Concurrently drains stdout and stderr in incremental chunks (without waiting for newlines),
    /// feeding the master key twice synchronized with rclone's two interactive <c>password:</c> prompts.
    /// </summary>
    public static async Task<RclonePromptExchangeResult> ExchangeNewPasswordAsync(
        TextWriter standardInput,
        TextReader standardOutput,
        TextReader standardError,
        string masterKey,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(standardInput);
        ArgumentNullException.ThrowIfNull(standardOutput);
        ArgumentNullException.ThrowIfNull(standardError);
        ArgumentException.ThrowIfNullOrWhiteSpace(masterKey);

        var passwordLine = masterKey + "\n";
        var stdoutBuffer = new StringBuilder();
        var stderrBuffer = new StringBuilder();

        using var writeGate = new SemaphoreSlim(1, 1);
        var promptsAnswered = 0;
        var stdinClosed = false;

        async Task HandlePromptMatchedAsync()
        {
            await writeGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (promptsAnswered >= TargetPromptCount || stdinClosed)
                {
                    return;
                }

                var isFinalPrompt = promptsAnswered + 1 >= TargetPromptCount;
                try
                {
                    await standardInput.WriteAsync(passwordLine.AsMemory(), ct).ConfigureAwait(false);
                    await standardInput.FlushAsync(ct).ConfigureAwait(false);
                    promptsAnswered++;

                    if (isFinalPrompt)
                    {
                        standardInput.Close();
                        stdinClosed = true;
                    }
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                {
                    // Child exited / closed stdin mid-write; close our writer deterministically and
                    // keep draining stdout & stderr so caller receives the true exit code and diagnostics.
                    TryCloseStandardInput(standardInput);
                    stdinClosed = true;
                }
            }
            finally
            {
                writeGate.Release();
            }
        }

        async Task PumpStreamAsync(TextReader reader, StringBuilder accumulator)
        {
            var charBuffer = new char[ReadBufferSize];
            var matchIndex = 0;
            var lineMismatch = false;

            while (true)
            {
                ct.ThrowIfCancellationRequested();

                var readTask = reader.ReadAsync(charBuffer.AsMemory(), ct).AsTask();
                int charsRead;
                try
                {
                    charsRead = await readTask.WaitAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    ObserveFaultedRead(readTask);
                    throw;
                }

                if (charsRead == 0)
                {
                    break;
                }

                var chunk = charBuffer.AsSpan(0, charsRead);
                accumulator.Append(chunk);

                for (var i = 0; i < charsRead; i++)
                {
                    var ch = charBuffer[i];

                    if (ch is '\n' or '\r')
                    {
                        matchIndex = 0;
                        lineMismatch = false;
                        continue;
                    }

                    if (lineMismatch)
                    {
                        continue;
                    }

                    // Ignore horizontal whitespace before a prompt token on the current line.
                    if (matchIndex == 0 && ch is ' ' or '\t')
                    {
                        continue;
                    }

                    // Match "password:" only at the start of a line (or immediately after a prior
                    // matched "password:" prompt on split-stream pipes). This prevents banner lines
                    // like "Enter NEW configuration password:" and "Confirm NEW password:" from
                    // triggering premature writes before the actual "password:" input prompt arrives.
                    if (char.ToLowerInvariant(ch) == PromptToken[matchIndex])
                    {
                        matchIndex++;
                        if (matchIndex == PromptToken.Length)
                        {
                            matchIndex = 0;
                            await HandlePromptMatchedAsync().ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        matchIndex = 0;
                        lineMismatch = true;
                    }
                }
            }
        }

        try
        {
            var stdoutTask = PumpStreamAsync(standardOutput, stdoutBuffer);
            var stderrTask = PumpStreamAsync(standardError, stderrBuffer);
            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
        }
        finally
        {
            if (!stdinClosed)
            {
                TryCloseStandardInput(standardInput);
            }
        }

        return new RclonePromptExchangeResult(
            promptsAnswered,
            stdoutBuffer.ToString(),
            stderrBuffer.ToString());
    }

    /// <summary>
    /// Inspects a configuration stream for rclone's <see cref="EncryptedConfigHeader"/> marker
    /// after optional leading blank lines and INI comments (<c>#</c> or <c>;</c>).
    /// Returns <see langword="true"/> only when the very first non-empty, non-comment line starts
    /// with <see cref="EncryptedConfigHeader"/>, preventing plaintext INI files from spoofing encryption.
    /// </summary>
    public static async Task<bool> HasEncryptedConfigHeaderAsync(
        TextReader reader,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(reader);

        for (var linesRead = 0; linesRead < MaxLeadingHeaderLines; linesRead++)
        {
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null)
            {
                return false;
            }

            var trimmed = line.TrimStart('\uFEFF').Trim();
            if (trimmed.Length == 0 || trimmed[0] == '#' || trimmed[0] == ';')
            {
                continue;
            }

            return trimmed.StartsWith(EncryptedConfigHeader, StringComparison.Ordinal);
        }

        return false;
    }

    /// <summary>
    /// Checks whether <paramref name="configPath"/> exists and begins with rclone's
    /// <see cref="EncryptedConfigHeader"/> marker after optional leading comments and blank lines.
    /// </summary>
    public static async Task<bool> IsEncryptedConfigFileAsync(
        string configPath,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configPath);

        if (!File.Exists(configPath))
        {
            return false;
        }

        using var reader = new StreamReader(configPath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return await HasEncryptedConfigHeaderAsync(reader, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Redacts the DPAPI master key and any secret environment/auth/JSON tokens from rclone
    /// diagnostic output before surfacing it in startup errors or logs.
    /// </summary>
    public static string SanitizeDiagnosticOutput(string rawOutput, string? masterKey)
    {
        if (string.IsNullOrEmpty(rawOutput))
        {
            return string.Empty;
        }

        var sanitized = DaemonLogBuffer.StripAnsiEscapeCodes(rawOutput);
        if (!string.IsNullOrEmpty(masterKey))
        {
            sanitized = sanitized.Replace(masterKey, RedactedPlaceholder, StringComparison.Ordinal);
        }

        return DaemonLogBuffer.ScrubSecrets(sanitized);
    }

    private static bool IsTargetEnvironmentVariable(string key, string[] targets)
    {
        foreach (var target in targets)
        {
            if (string.Equals(key, target, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static void TryCloseStandardInput(TextWriter standardInput)
    {
        try
        {
            standardInput.Close();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Ignore broken-pipe or already-disposed stream on cleanup.
        }
    }

    private static void ObserveFaultedRead(Task<int> readTask)
    {
        _ = readTask.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}
