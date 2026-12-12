using System.IO.Pipes;
using System.Text;
using Sievra.Infrastructure.Rclone;

namespace Sievra.Tests;

public sealed class RcloneEncryptionPromptDriverTests
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly string SampleMasterKey =
        Convert.ToBase64String(Encoding.UTF8.GetBytes("test-master-key+slash/equals="));

    [Fact]
    public async Task TC01_ExchangeNewPasswordAsync_BufioSlurpChild_SynchronizesBothPromptsWithoutEof()
    {
        using var harness = new AnonymousPipeHarness();
        using var testTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        string? receivedLine1 = null;
        string? receivedLine2 = null;
        var sawCleanEof = false;

        var childTask = Task.Run(() =>
        {
            using (harness.ChildStdout)
            using (harness.ChildStderr)
            {
                // Prompt #1 (exact rclone format: banner ends with "password:", followed by bare "password:" with NO trailing LF)
                harness.ChildStderr.Write("Enter NEW configuration password:\npassword:");
                harness.ChildStderr.Flush();

                receivedLine1 = ReadSingleLineWithBufio4KiBSlurp(harness.ChildStdinReadStream);
                if (receivedLine1 is null)
                {
                    harness.ChildStderr.Write("CRITICAL: Failed to read line: EOF\n");
                    return;
                }

                // Prompt #2 (fresh 4 KiB bufio reader)
                harness.ChildStderr.Write("\nConfirm NEW password:\npassword:");
                harness.ChildStderr.Flush();

                receivedLine2 = ReadSingleLineWithBufio4KiBSlurp(harness.ChildStdinReadStream);
                if (receivedLine2 is null)
                {
                    harness.ChildStderr.Write("CRITICAL: Failed to read line: EOF\n");
                    return;
                }

                // Verify stdin is closed cleanly after confirmation password
                var trailing = new byte[16];
                sawCleanEof = harness.ChildStdinReadStream.Read(trailing, 0, trailing.Length) == 0;

                harness.ChildStderr.Write("\nPassword set\nYour configuration is encrypted.\n");
            }
        }, testTimeout.Token);

        var result = await RcloneEncryptionPromptDriver.ExchangeNewPasswordAsync(
            harness.DriverStdin,
            harness.DriverStdout,
            harness.DriverStderr,
            SampleMasterKey,
            testTimeout.Token);

        await childTask.WaitAsync(testTimeout.Token);

        Assert.Equal(2, result.PromptsAnswered);
        Assert.NotNull(receivedLine1);
        Assert.NotNull(receivedLine2);
        Assert.Equal(SampleMasterKey + "\n", receivedLine1);
        Assert.Equal(SampleMasterKey + "\n", receivedLine2);
        Assert.DoesNotContain("\r", receivedLine1, StringComparison.Ordinal);
        Assert.DoesNotContain("\r", receivedLine2, StringComparison.Ordinal);
        Assert.DoesNotContain('\uFEFF', receivedLine1);
        Assert.DoesNotContain('\uFEFF', receivedLine2);
        Assert.True(sawCleanEof);
        Assert.Contains("Your configuration is encrypted.", result.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain("EOF", result.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TC01_BufioSlurpSimulator_WithEagerTwoLineWrite_ReproducesRcloneEofBug()
    {
        using var harness = new AnonymousPipeHarness();
        using var testTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        string? receivedLine1 = null;
        string? receivedLine2 = null;

        // Replicate old buggy behavior: write both lines and close stdin BEFORE reading prompts
        await harness.DriverStdin.WriteAsync(SampleMasterKey + "\n");
        await harness.DriverStdin.WriteAsync(SampleMasterKey + "\n");
        await harness.DriverStdin.FlushAsync();
        harness.DriverStdin.Close();

        var childTask = Task.Run(() =>
        {
            using (harness.ChildStdout)
            using (harness.ChildStderr)
            {
                harness.ChildStderr.Write("Enter NEW configuration password:\npassword:");
                harness.ChildStderr.Flush();
                receivedLine1 = ReadSingleLineWithBufio4KiBSlurp(harness.ChildStdinReadStream);

                harness.ChildStderr.Write("\nConfirm NEW password:\npassword:");
                harness.ChildStderr.Flush();
                receivedLine2 = ReadSingleLineWithBufio4KiBSlurp(harness.ChildStdinReadStream);
                if (receivedLine2 is null)
                {
                    harness.ChildStderr.Write("\nCRITICAL: Failed to read line: EOF\n");
                }
            }
        }, testTimeout.Token);

        var stderr = await harness.DriverStderr.ReadToEndAsync(testTimeout.Token);
        await childTask.WaitAsync(testTimeout.Token);

        Assert.Equal(SampleMasterKey + "\n", receivedLine1);
        Assert.Null(receivedLine2);
        Assert.Contains("CRITICAL: Failed to read line: EOF", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TC01_ExchangeNewPasswordAsync_NoNewlineAfterPrompt1AndSplitStreams_AnswersBothPrompts()
    {
        // Case A: Same stream, NO '\n' between first "password:" and "Confirm NEW password:\npassword:"
        using (var harness = new AnonymousPipeHarness())
        using (var testTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            string? p1 = null;
            string? p2 = null;

            var childTask = Task.Run(() =>
            {
                using (harness.ChildStdout)
                using (harness.ChildStderr)
                {
                    harness.ChildStderr.Write("Enter NEW configuration password:\npassword:");
                    harness.ChildStderr.Flush();
                    p1 = ReadSingleLineWithBufio4KiBSlurp(harness.ChildStdinReadStream);

                    harness.ChildStderr.Write("Confirm NEW password:\npassword:");
                    harness.ChildStderr.Flush();
                    p2 = ReadSingleLineWithBufio4KiBSlurp(harness.ChildStdinReadStream);
                }
            }, testTimeout.Token);

            var result = await RcloneEncryptionPromptDriver.ExchangeNewPasswordAsync(
                harness.DriverStdin,
                harness.DriverStdout,
                harness.DriverStderr,
                SampleMasterKey,
                testTimeout.Token);

            await childTask.WaitAsync(testTimeout.Token);

            Assert.Equal(2, result.PromptsAnswered);
            Assert.Equal(SampleMasterKey + "\n", p1);
            Assert.Equal(SampleMasterKey + "\n", p2);
        }

        // Case B: Banners on stdout, bare "password:" prompts on stderr with NO '\n' between them
        using (var harness = new AnonymousPipeHarness())
        using (var testTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            string? p1 = null;
            string? p2 = null;

            var childTask = Task.Run(() =>
            {
                using (harness.ChildStdout)
                using (harness.ChildStderr)
                {
                    harness.ChildStdout.Write("Enter NEW configuration password:\n");
                    harness.ChildStdout.Flush();
                    harness.ChildStderr.Write("password:");
                    harness.ChildStderr.Flush();
                    p1 = ReadSingleLineWithBufio4KiBSlurp(harness.ChildStdinReadStream);

                    harness.ChildStdout.Write("Confirm NEW password:\n");
                    harness.ChildStdout.Flush();
                    harness.ChildStderr.Write("password:");
                    harness.ChildStderr.Flush();
                    p2 = ReadSingleLineWithBufio4KiBSlurp(harness.ChildStdinReadStream);
                }
            }, testTimeout.Token);

            var result = await RcloneEncryptionPromptDriver.ExchangeNewPasswordAsync(
                harness.DriverStdin,
                harness.DriverStdout,
                harness.DriverStderr,
                SampleMasterKey,
                testTimeout.Token);

            await childTask.WaitAsync(testTimeout.Token);

            Assert.Equal(2, result.PromptsAnswered);
            Assert.Equal(SampleMasterKey + "\n", p1);
            Assert.Equal(SampleMasterKey + "\n", p2);
        }
    }

    [Fact]
    public async Task TC02_ExchangeNewPasswordAsync_FragmentedChunksAcrossBoundaries_AnswersBothPrompts()
    {
        using var harness = new AnonymousPipeHarness();
        using var testTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        string? receivedLine1 = null;
        string? receivedLine2 = null;

        var childTask = Task.Run(async () =>
        {
            using (harness.ChildStdout)
            using (harness.ChildStderr)
            {
                // Split prompt #1 across multiple small chunks ("pass" + "word:") with CRLF line ending
                harness.ChildStderr.Write("Enter NEW configuration password:\r\npass");
                harness.ChildStderr.Flush();
                await Task.Delay(25, testTimeout.Token);
                harness.ChildStderr.Write("word:");
                harness.ChildStderr.Flush();

                receivedLine1 = ReadSingleLineWithBufio4KiBSlurp(harness.ChildStdinReadStream);

                // Split prompt #2 with mixed casing ("Pa" + "ssW" + "ord:")
                harness.ChildStderr.Write("\nConfirm NEW password:\n  Pa");
                harness.ChildStderr.Flush();
                await Task.Delay(25, testTimeout.Token);
                harness.ChildStderr.Write("ssW");
                harness.ChildStderr.Flush();
                await Task.Delay(25, testTimeout.Token);
                harness.ChildStderr.Write("ord:");
                harness.ChildStderr.Flush();

                receivedLine2 = ReadSingleLineWithBufio4KiBSlurp(harness.ChildStdinReadStream);
            }
        }, testTimeout.Token);

        var result = await RcloneEncryptionPromptDriver.ExchangeNewPasswordAsync(
            harness.DriverStdin,
            harness.DriverStdout,
            harness.DriverStderr,
            SampleMasterKey,
            testTimeout.Token);

        await childTask.WaitAsync(testTimeout.Token);

        Assert.Equal(2, result.PromptsAnswered);
        Assert.Equal(SampleMasterKey + "\n", receivedLine1);
        Assert.Equal(SampleMasterKey + "\n", receivedLine2);
    }

    [Fact]
    public async Task TC02_ExchangeNewPasswordAsync_TrailingSpaceAndSingleCharChunking_AnswersBothPrompts()
    {
        // Case A: "password: Confirm NEW password:\npassword:" delivered 1 char at a time
        using (var harness = new AnonymousPipeHarness())
        using (var testTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            string? p1 = null;
            string? p2 = null;

            var childTask = Task.Run(async () =>
            {
                using (harness.ChildStdout)
                using (harness.ChildStderr)
                {
                    await WriteSingleCharChunksAsync(
                        harness.ChildStderr,
                        "Enter NEW configuration password:\npassword: ",
                        testTimeout.Token);
                    p1 = ReadSingleLineWithBufio4KiBSlurp(harness.ChildStdinReadStream);

                    await WriteSingleCharChunksAsync(
                        harness.ChildStderr,
                        "Confirm NEW password:\npassword: ",
                        testTimeout.Token);
                    p2 = ReadSingleLineWithBufio4KiBSlurp(harness.ChildStdinReadStream);
                }
            }, testTimeout.Token);

            var result = await RcloneEncryptionPromptDriver.ExchangeNewPasswordAsync(
                harness.DriverStdin,
                harness.DriverStdout,
                harness.DriverStderr,
                SampleMasterKey,
                testTimeout.Token);

            await childTask.WaitAsync(testTimeout.Token);

            Assert.Equal(2, result.PromptsAnswered);
            Assert.Equal(SampleMasterKey + "\n", p1);
            Assert.Equal(SampleMasterKey + "\n", p2);
        }

        // Case B: Consecutive "password: password:" on stderr (split-stream banners on stdout) delivered 1 char at a time
        using (var harness = new AnonymousPipeHarness())
        using (var testTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            string? p1 = null;
            string? p2 = null;

            var childTask = Task.Run(async () =>
            {
                using (harness.ChildStdout)
                using (harness.ChildStderr)
                {
                    await WriteSingleCharChunksAsync(harness.ChildStderr, "password: ", testTimeout.Token);
                    p1 = ReadSingleLineWithBufio4KiBSlurp(harness.ChildStdinReadStream);

                    await WriteSingleCharChunksAsync(harness.ChildStderr, "password: ", testTimeout.Token);
                    p2 = ReadSingleLineWithBufio4KiBSlurp(harness.ChildStdinReadStream);
                }
            }, testTimeout.Token);

            var result = await RcloneEncryptionPromptDriver.ExchangeNewPasswordAsync(
                harness.DriverStdin,
                harness.DriverStdout,
                harness.DriverStderr,
                SampleMasterKey,
                testTimeout.Token);

            await childTask.WaitAsync(testTimeout.Token);

            Assert.Equal(2, result.PromptsAnswered);
            Assert.Equal(SampleMasterKey + "\n", p1);
            Assert.Equal(SampleMasterKey + "\n", p2);
        }
    }

    [Fact]
    public async Task TC03_ExchangeNewPasswordAsync_StdoutPromptsAndMixedNoise_AnswersBothPromptsWithoutDeadlock()
    {
        using var harness = new AnonymousPipeHarness();
        using var testTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        string? receivedLine1 = null;
        string? receivedLine2 = null;

        var childTask = Task.Run(() =>
        {
            using (harness.ChildStdout)
            using (harness.ChildStderr)
            {
                // Noise on stderr that contains "password:" mid-line must NOT falsely trigger a write
                harness.ChildStderr.Write("2026/12/12 NOTICE: waiting for config password: interactive\n");
                harness.ChildStderr.Flush();

                // Prompt #1 on stdout
                harness.ChildStdout.Write("Enter NEW configuration password:\npassword:");
                harness.ChildStdout.Flush();
                receivedLine1 = ReadSingleLineWithBufio4KiBSlurp(harness.ChildStdinReadStream);

                // Heavy noise on stdout + Prompt #2 on stderr
                for (var i = 0; i < 64; i++)
                {
                    harness.ChildStdout.Write($"diagnostic line {i}: verifying configuration password: ok\n");
                }
                harness.ChildStdout.Flush();

                harness.ChildStderr.Write("Confirm NEW password:\npassword:");
                harness.ChildStderr.Flush();
                receivedLine2 = ReadSingleLineWithBufio4KiBSlurp(harness.ChildStdinReadStream);

                harness.ChildStdout.Write("Configuration encrypted.\n");
            }
        }, testTimeout.Token);

        var result = await RcloneEncryptionPromptDriver.ExchangeNewPasswordAsync(
            harness.DriverStdin,
            harness.DriverStdout,
            harness.DriverStderr,
            SampleMasterKey,
            testTimeout.Token);

        await childTask.WaitAsync(testTimeout.Token);

        Assert.Equal(2, result.PromptsAnswered);
        Assert.Equal(SampleMasterKey + "\n", receivedLine1);
        Assert.Equal(SampleMasterKey + "\n", receivedLine2);
        Assert.Contains("Configuration encrypted.", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("NOTICE: waiting for config password:", result.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TC04_ExchangeNewPasswordAsync_ChildExitsEarlyAfterZeroOrOnePrompt_ReturnsPromptlyWithStderr()
    {
        // Case A: Child fails before any prompt (0 prompts answered)
        using (var harness = new AnonymousPipeHarness())
        using (var testTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            var childTask = Task.Run(() =>
            {
                using (harness.ChildStdout)
                using (harness.ChildStderr)
                {
                    harness.ChildStderr.Write("ERROR : config file is read-only\n");
                }
            }, testTimeout.Token);

            var result = await RcloneEncryptionPromptDriver.ExchangeNewPasswordAsync(
                harness.DriverStdin,
                harness.DriverStdout,
                harness.DriverStderr,
                SampleMasterKey,
                testTimeout.Token);

            await childTask.WaitAsync(testTimeout.Token);

            Assert.Equal(0, result.PromptsAnswered);
            Assert.Contains("config file is read-only", result.StandardError, StringComparison.Ordinal);
        }

        // Case B: Child fails after 1st prompt (1 prompt answered)
        using (var harness = new AnonymousPipeHarness())
        using (var testTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            var childTask = Task.Run(() =>
            {
                using (harness.ChildStdout)
                using (harness.ChildStderr)
                {
                    harness.ChildStderr.Write("Enter NEW configuration password:\npassword:");
                    harness.ChildStderr.Flush();
                    _ = ReadSingleLineWithBufio4KiBSlurp(harness.ChildStdinReadStream);

                    harness.ChildStderr.Write("\nCRITICAL: disk full while writing rclone.conf\n");
                }
            }, testTimeout.Token);

            var result = await RcloneEncryptionPromptDriver.ExchangeNewPasswordAsync(
                harness.DriverStdin,
                harness.DriverStdout,
                harness.DriverStderr,
                SampleMasterKey,
                testTimeout.Token);

            await childTask.WaitAsync(testTimeout.Token);

            Assert.Equal(1, result.PromptsAnswered);
            Assert.Contains("disk full", result.StandardError, StringComparison.Ordinal);
        }

        // Case C: Child emits prompt #1 then immediately closes stdin (broken pipe) and reports error
        using (var harness = new AnonymousPipeHarness())
        using (var testTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            var childTask = Task.Run(() =>
            {
                using (harness.ChildStdout)
                using (harness.ChildStderr)
                {
                    harness.ChildStdinReadStream.Dispose();
                    harness.ChildStderr.Write("Enter NEW configuration password:\npassword:\nERROR : aborted immediately\n");
                }
            }, testTimeout.Token);

            var result = await RcloneEncryptionPromptDriver.ExchangeNewPasswordAsync(
                harness.DriverStdin,
                harness.DriverStdout,
                harness.DriverStderr,
                SampleMasterKey,
                testTimeout.Token);

            await childTask.WaitAsync(testTimeout.Token);

            Assert.True(result.PromptsAnswered <= 1);
            Assert.Contains("aborted immediately", result.StandardError, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task TC05_ExchangeNewPasswordAsync_WhenChildStallsWithoutPrompt_ThrowsOperationCanceledExceptionPromptly()
    {
        using var harness = new AnonymousPipeHarness();
        using var cancelCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(120));
        using var watchdogTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        // Child writes banner without "password:" and stalls indefinitely until harness disposes
        harness.ChildStderr.Write("Enter NEW configuration password:\n");
        harness.ChildStderr.Flush();

        var exchangeTask = RcloneEncryptionPromptDriver.ExchangeNewPasswordAsync(
            harness.DriverStdin,
            harness.DriverStdout,
            harness.DriverStderr,
            SampleMasterKey,
            cancelCts.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => exchangeTask.WaitAsync(watchdogTimeout.Token));

        // Verify stdin was closed in finally so a stalled child won't remain blocked on stdin
        var probe = new byte[4];
        Assert.Equal(0, harness.ChildStdinReadStream.Read(probe, 0, probe.Length));
    }

    [Fact]
    public void TC06_SanitizeDiagnosticOutput_RedactsMasterKeyAndSecretTokens()
    {
        var raw = $$"""
            CRITICAL: Failed with key={{SampleMasterKey}} and RCLONE_CONFIG_PASS={{SampleMasterKey}}
            RCLONE_RC_PASS=super-rc-secret Authorization: Basic dXNlcjpwYXNz
            Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.secret.sig
            payload={"access_token":"ya29.top-secret","refresh_token":"1//refresh-secret"}
            repeat={{SampleMasterKey}}
            """;

        var sanitized = RcloneEncryptionPromptDriver.SanitizeDiagnosticOutput(raw, SampleMasterKey);

        Assert.DoesNotContain(SampleMasterKey, sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("super-rc-secret", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("dXNlcjpwYXNz", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("eyJhbGciOiJIUzI1NiJ9.secret.sig", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("ya29.top-secret", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("1//refresh-secret", sanitized, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", sanitized, StringComparison.Ordinal);
        Assert.Contains("CRITICAL: Failed with key=[REDACTED]", sanitized, StringComparison.Ordinal);

        // Edge cases: empty / null inputs and newline boundary preservation
        Assert.Equal(string.Empty, RcloneEncryptionPromptDriver.SanitizeDiagnosticOutput(string.Empty, SampleMasterKey));
        Assert.Equal("CRITICAL: EOF", RcloneEncryptionPromptDriver.SanitizeDiagnosticOutput("CRITICAL: EOF", null));

        var multilineAuth = "Authorization: Basic\nNextLineMustStayVisible";
        var multilineSanitized = RcloneEncryptionPromptDriver.SanitizeDiagnosticOutput(multilineAuth, SampleMasterKey);
        Assert.Contains("NextLineMustStayVisible", multilineSanitized, StringComparison.Ordinal);
    }

    [Fact]
    public void TC06_SanitizeEncryptionProcessEnvironment_RemovesConflictingVarsCaseInsensitively()
    {
        // 1. Bootstrap encryption mode (includeConfigPass: true) strips all 4 vars regardless of casing
        var bootstrapEnv = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["RCLONE_CONFIG_PASS"] = "host-pass-upper",
            ["rclone_config_pass"] = "host-pass-lower",
            ["RCLONE_PASSWORD_COMMAND"] = "pass show rclone",
            ["Rclone_Config_Pass_File"] = @"C:\secrets\pass.txt",
            ["rclone_password_change"] = "1",
            ["PATH"] = @"C:\Windows\System32",
            ["TEMP"] = @"C:\Temp"
        };

        RcloneEncryptionPromptDriver.SanitizeEncryptionProcessEnvironment(bootstrapEnv, includeConfigPass: true);

        Assert.DoesNotContain(bootstrapEnv.Keys, k => k.Equals("RCLONE_CONFIG_PASS", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(bootstrapEnv.Keys, k => k.Equals("RCLONE_PASSWORD_COMMAND", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(bootstrapEnv.Keys, k => k.Equals("RCLONE_CONFIG_PASS_FILE", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(bootstrapEnv.Keys, k => k.Equals("RCLONE_PASSWORD_CHANGE", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(@"C:\Windows\System32", bootstrapEnv["PATH"]);
        Assert.Equal(@"C:\Temp", bootstrapEnv["TEMP"]);

        // 2. rcd daemon startup mode (includeConfigPass: false) preserves RCLONE_CONFIG_PASS while removing the other 3
        var rcdEnv = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["RCLONE_CONFIG_PASS"] = SampleMasterKey,
            ["rclone_password_command"] = "pass show rclone",
            ["RCLONE_CONFIG_PASS_FILE"] = @"C:\secrets\pass.txt",
            ["Rclone_Password_Change"] = "1",
            ["PATH"] = @"C:\Windows\System32",
            ["TEMP"] = @"C:\Temp"
        };

        RcloneEncryptionPromptDriver.SanitizeEncryptionProcessEnvironment(rcdEnv, includeConfigPass: false);

        Assert.Equal(SampleMasterKey, rcdEnv["RCLONE_CONFIG_PASS"]);
        Assert.DoesNotContain(rcdEnv.Keys, k => k.Equals("RCLONE_PASSWORD_COMMAND", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(rcdEnv.Keys, k => k.Equals("RCLONE_CONFIG_PASS_FILE", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(rcdEnv.Keys, k => k.Equals("RCLONE_PASSWORD_CHANGE", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(@"C:\Windows\System32", rcdEnv["PATH"]);
        Assert.Equal(@"C:\Temp", rcdEnv["TEMP"]);
    }

    [Fact]
    public async Task InputValidation_NullOrEmptyArguments_ThrowsArgumentExceptions()
    {
        Assert.Throws<ArgumentNullException>(() =>
            RcloneEncryptionPromptDriver.SanitizeEncryptionProcessEnvironment(null!));

        using var writer = new StringWriter();
        using var outReader = new StringReader(string.Empty);
        using var errReader = new StringReader(string.Empty);

        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            RcloneEncryptionPromptDriver.ExchangeNewPasswordAsync(null!, outReader, errReader, SampleMasterKey));
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            RcloneEncryptionPromptDriver.ExchangeNewPasswordAsync(writer, null!, errReader, SampleMasterKey));
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            RcloneEncryptionPromptDriver.ExchangeNewPasswordAsync(writer, outReader, null!, SampleMasterKey));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            RcloneEncryptionPromptDriver.ExchangeNewPasswordAsync(writer, outReader, errReader, string.Empty));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            RcloneEncryptionPromptDriver.ExchangeNewPasswordAsync(writer, outReader, errReader, "   "));
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            RcloneEncryptionPromptDriver.HasEncryptedConfigHeaderAsync(null!));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            RcloneEncryptionPromptDriver.IsEncryptedConfigFileAsync(string.Empty));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            RcloneEncryptionPromptDriver.IsEncryptedConfigFileAsync("   "));
    }

    [Fact]
    public async Task HasEncryptedConfigHeaderAsync_RealRcloneBannerAndComments_ReturnsTrue()
    {
        // 1. Exact rclone output format: comment banner + blank line + RCLONE_ENCRYPT_V0:
        const string realRcloneConfig =
            "# Encrypted rclone configuration File\n" +
            "\n" +
            "RCLONE_ENCRYPT_V0:\n" +
            "placeholder-ciphertext-line\n";
        using (var reader = new StringReader(realRcloneConfig))
        {
            Assert.True(await RcloneEncryptionPromptDriver.HasEncryptedConfigHeaderAsync(reader));
        }

        // 2. CRLF + multiple '#' and ';' comment lines + leading blank lines
        const string crlfWithComments =
            "\r\n" +
            "# Encrypted rclone configuration File\r\n" +
            "; Generated by Sievra\r\n" +
            "   # Indented comment\r\n" +
            "   \r\n" +
            "RCLONE_ENCRYPT_V0:\r\n" +
            "placeholder-ciphertext-line\r\n";
        using (var reader = new StringReader(crlfWithComments))
        {
            Assert.True(await RcloneEncryptionPromptDriver.HasEncryptedConfigHeaderAsync(reader));
        }

        // 3. Bare RCLONE_ENCRYPT_V0: on line 1 (with & without UTF-8 BOM char)
        using (var bareReader = new StringReader("RCLONE_ENCRYPT_V0:\nplaceholder\n"))
        {
            Assert.True(await RcloneEncryptionPromptDriver.HasEncryptedConfigHeaderAsync(bareReader));
        }

        using (var bomReader = new StringReader("\uFEFFRCLONE_ENCRYPT_V0:\nplaceholder\n"))
        {
            Assert.True(await RcloneEncryptionPromptDriver.HasEncryptedConfigHeaderAsync(bomReader));
        }
    }

    [Fact]
    public async Task HasEncryptedConfigHeaderAsync_EmptyPlaintextOrSpoofedMarker_ReturnsFalse()
    {
        // Empty, whitespace-only, and comments-only
        using (var emptyReader = new StringReader(string.Empty))
        {
            Assert.False(await RcloneEncryptionPromptDriver.HasEncryptedConfigHeaderAsync(emptyReader));
        }

        using (var whitespaceReader = new StringReader("   \r\n\t\n"))
        {
            Assert.False(await RcloneEncryptionPromptDriver.HasEncryptedConfigHeaderAsync(whitespaceReader));
        }

        using (var commentsOnlyReader = new StringReader("# Encrypted rclone configuration File\n; comment\n\n"))
        {
            Assert.False(await RcloneEncryptionPromptDriver.HasEncryptedConfigHeaderAsync(commentsOnlyReader));
        }

        // Plaintext INI
        using (var plaintextReader = new StringReader("[gdrive]\ntype = drive\n"))
        {
            Assert.False(await RcloneEncryptionPromptDriver.HasEncryptedConfigHeaderAsync(plaintextReader));
        }

        // Security Spoof Guard: RCLONE_ENCRYPT_V0: appearing AFTER a plaintext section must return false
        using (var spoofedValueReader = new StringReader("[gdrive]\ncomment = RCLONE_ENCRYPT_V0:\n"))
        {
            Assert.False(await RcloneEncryptionPromptDriver.HasEncryptedConfigHeaderAsync(spoofedValueReader));
        }

        using (var spoofedLineReader = new StringReader("[gdrive]\nRCLONE_ENCRYPT_V0:\n"))
        {
            Assert.False(await RcloneEncryptionPromptDriver.HasEncryptedConfigHeaderAsync(spoofedLineReader));
        }

        // Case-sensitivity check (rclone marker is strictly uppercase)
        using (var lowercaseReader = new StringReader("rclone_encrypt_v0:\n"))
        {
            Assert.False(await RcloneEncryptionPromptDriver.HasEncryptedConfigHeaderAsync(lowercaseReader));
        }

        // Bounded leading-line scan (> 64 blank/comment lines before marker returns false)
        var excessiveComments = new StringBuilder();
        for (var i = 0; i < 65; i++)
        {
            excessiveComments.Append("# comment line ").Append(i).Append('\n');
        }
        excessiveComments.Append("RCLONE_ENCRYPT_V0:\n");
        using (var boundedReader = new StringReader(excessiveComments.ToString()))
        {
            Assert.False(await RcloneEncryptionPromptDriver.HasEncryptedConfigHeaderAsync(boundedReader));
        }
    }

    [Fact]
    public async Task IsEncryptedConfigFileAsync_HandlesRealFilesBomEmptySpoofAndMissingPaths()
    {
        using var workspace = new TempTestWorkspace();
        var root = workspace.AppPaths.DataRoot;

        // 1. Non-existent file -> false
        var missingPath = Path.Combine(root, "does-not-exist.conf");
        Assert.False(await RcloneEncryptionPromptDriver.IsEncryptedConfigFileAsync(missingPath));

        // 2. 0-byte empty file -> false
        var emptyPath = Path.Combine(root, "empty.conf");
        await File.WriteAllBytesAsync(emptyPath, []);
        Assert.False(await RcloneEncryptionPromptDriver.IsEncryptedConfigFileAsync(emptyPath));

        // 3. Real rclone encrypted format on disk -> true
        var realEncryptedPath = Path.Combine(root, "real-encrypted.conf");
        await File.WriteAllTextAsync(
            realEncryptedPath,
            "# Encrypted rclone configuration File\n\nRCLONE_ENCRYPT_V0:\nplaceholder-ciphertext\n",
            Utf8NoBom);
        Assert.True(await RcloneEncryptionPromptDriver.IsEncryptedConfigFileAsync(realEncryptedPath));

        // 4. Bare RCLONE_ENCRYPT_V0: on line 1 without BOM -> true
        var bareNoBomPath = Path.Combine(root, "bare-nobom.conf");
        await File.WriteAllTextAsync(bareNoBomPath, "RCLONE_ENCRYPT_V0:\nplaceholder\n", Utf8NoBom);
        Assert.True(await RcloneEncryptionPromptDriver.IsEncryptedConfigFileAsync(bareNoBomPath));

        // 5. Bare RCLONE_ENCRYPT_V0: on line 1 WITH UTF-8 BOM -> true
        var bareWithBomPath = Path.Combine(root, "bare-withbom.conf");
        await File.WriteAllTextAsync(
            bareWithBomPath,
            "RCLONE_ENCRYPT_V0:\nplaceholder\n",
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        Assert.True(await RcloneEncryptionPromptDriver.IsEncryptedConfigFileAsync(bareWithBomPath));

        // 6. Plaintext spoofed INI on disk -> false
        var spoofedPath = Path.Combine(root, "spoofed.conf");
        await File.WriteAllTextAsync(
            spoofedPath,
            "[gdrive]\ncomment = RCLONE_ENCRYPT_V0:\n",
            Utf8NoBom);
        Assert.False(await RcloneEncryptionPromptDriver.IsEncryptedConfigFileAsync(spoofedPath));
    }

    [Fact]
    public void HealthCheckEndpoint_UsesAuthenticatedRcNoopAuth_NotCoreNoop()
    {
        Assert.Equal("/rc/noopauth", RcloneDaemonService.HealthCheckEndpoint);
        Assert.NotEqual("/core/noop", RcloneDaemonService.HealthCheckEndpoint);
    }

    [Fact]
    public void FormatStartupHealthCheckFailure_IncludesEndpointAndRedactsSecrets()
    {
        var rcPass = Convert.ToBase64String(Encoding.UTF8.GetBytes("test-rc-session-password-value"));
        var basicAuth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"sievra-test:{rcPass}"));

        var rawDetail =
            $"HTTP 401 Unauthorized (Authorization: Basic {basicAuth}, " +
            $"rawAuth={basicAuth}, RCLONE_CONFIG_PASS={SampleMasterKey}, " +
            $"pass={rcPass}, key={SampleMasterKey})";

        var formatted = RcloneDaemonService.FormatStartupHealthCheckFailure(
            rawDetail,
            SampleMasterKey,
            rcPass,
            basicAuth);

        Assert.Contains("/rc/noopauth", formatted, StringComparison.Ordinal);
        Assert.Contains("HTTP 401 Unauthorized", formatted, StringComparison.Ordinal);
        Assert.DoesNotContain(SampleMasterKey, formatted, StringComparison.Ordinal);
        Assert.DoesNotContain(rcPass, formatted, StringComparison.Ordinal);
        Assert.DoesNotContain(basicAuth, formatted, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", formatted, StringComparison.Ordinal);

        // Fallback when no detail is available
        var fallback = RcloneDaemonService.FormatStartupHealthCheckFailure(null, SampleMasterKey, rcPass, basicAuth);
        Assert.Equal("rclone rcd failed health check (/rc/noopauth) during startup.", fallback);
    }

    private static async Task WriteSingleCharChunksAsync(TextWriter writer, string text, CancellationToken ct)
    {
        foreach (var ch in text)
        {
            ct.ThrowIfCancellationRequested();
            writer.Write(ch);
            writer.Flush();
            await Task.Yield();
        }
    }

    /// <summary>
    /// Simulates Go's per-prompt <c>bufio.NewReader(os.Stdin).ReadString('\n')</c>:
    /// reads up to 4 KiB from the OS pipe in one call, extracts line #1, and discards any extra bytes
    /// already buffered in the pipe.
    /// </summary>
    private static string? ReadSingleLineWithBufio4KiBSlurp(Stream pipeReadEnd)
    {
        var buffer = new byte[4096];
        using var lineBytes = new MemoryStream();

        while (true)
        {
            var bytesRead = pipeReadEnd.Read(buffer, 0, buffer.Length);
            if (bytesRead == 0)
            {
                return lineBytes.Length == 0
                    ? null
                    : Utf8NoBom.GetString(lineBytes.ToArray());
            }

            var newlineIndex = Array.IndexOf(buffer, (byte)'\n', 0, bytesRead);
            if (newlineIndex >= 0)
            {
                lineBytes.Write(buffer, 0, newlineIndex + 1);
                return Utf8NoBom.GetString(lineBytes.ToArray());
            }

            lineBytes.Write(buffer, 0, bytesRead);
        }
    }

    private sealed class AnonymousPipeHarness : IDisposable
    {
        private readonly AnonymousPipeServerStream _stdinServer;
        private readonly AnonymousPipeServerStream _stdoutServer;
        private readonly AnonymousPipeServerStream _stderrServer;
        private readonly AnonymousPipeClientStream _stdoutClient;
        private readonly AnonymousPipeClientStream _stderrClient;

        public StreamWriter DriverStdin { get; }
        public StreamReader DriverStdout { get; }
        public StreamReader DriverStderr { get; }

        public AnonymousPipeClientStream ChildStdinReadStream { get; }
        public StreamWriter ChildStdout { get; }
        public StreamWriter ChildStderr { get; }

        public AnonymousPipeHarness()
        {
            _stdinServer = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.None);
            ChildStdinReadStream = new AnonymousPipeClientStream(PipeDirection.In, _stdinServer.ClientSafePipeHandle);
            DriverStdin = new StreamWriter(_stdinServer, Utf8NoBom);

            _stdoutServer = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.None);
            _stdoutClient = new AnonymousPipeClientStream(PipeDirection.In, _stdoutServer.ClientSafePipeHandle);
            ChildStdout = new StreamWriter(_stdoutServer, Utf8NoBom);
            DriverStdout = new StreamReader(_stdoutClient, Utf8NoBom);

            _stderrServer = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.None);
            _stderrClient = new AnonymousPipeClientStream(PipeDirection.In, _stderrServer.ClientSafePipeHandle);
            ChildStderr = new StreamWriter(_stderrServer, Utf8NoBom);
            DriverStderr = new StreamReader(_stderrClient, Utf8NoBom);
        }

        public void Dispose()
        {
            SafeDispose(ChildStdout);
            SafeDispose(ChildStderr);
            SafeDispose(DriverStdin);
            SafeDispose(ChildStdinReadStream);
            SafeDispose(DriverStdout);
            SafeDispose(DriverStderr);
            SafeDispose(_stdinServer);
            SafeDispose(_stdoutServer);
            SafeDispose(_stderrServer);
            SafeDispose(_stdoutClient);
            SafeDispose(_stderrClient);
        }

        private static void SafeDispose(IDisposable disposable)
        {
            try
            {
                disposable.Dispose();
            }
            catch
            {
                // Ignore already-closed pipes during teardown.
            }
        }
    }
}
