using System.Diagnostics;
using Sievra.Contracts;
using Sievra.Infrastructure.Filtering;
using Sievra.Infrastructure.Rclone;

namespace Sievra.Tests;

[Trait("Category", "E2E")]
public sealed class RcloneFilterE2ETests : IDisposable
{
    private const string OptInEnvVar = "SIEVRA_RUN_RCLONE_E2E";

    private readonly TempTestWorkspace _workspace = new();
    private readonly GitignoreToRcloneCompiler _compiler;

    public RcloneFilterE2ETests()
    {
        _compiler = new GitignoreToRcloneCompiler(_workspace.AppPaths);
    }

    [Fact]
    public async Task TC08_RealRcloneLsf_MatchesCompiledGitignoreRules_AcrossUnanchoredNestedNegationAndExtensionlessFiles()
    {
        var rclonePath = TryGetRunnableRclonePath();
        if (rclonePath is null)
        {
            return;
        }

        var srcDir = _workspace.CreateSubFolder("e2e-lsf-src");
        await File.WriteAllTextAsync(
            Path.Combine(srcDir, ".gitignore"),
            """
            *.log
            !important.log
            build/
            Makefile
            .env
            """);

        Directory.CreateDirectory(Path.Combine(srcDir, "build"));
        Directory.CreateDirectory(Path.Combine(srcDir, "sub"));
        Directory.CreateDirectory(Path.Combine(srcDir, "packages", "web", "dist"));
        Directory.CreateDirectory(Path.Combine(srcDir, "other"));

        await File.WriteAllTextAsync(
            Path.Combine(srcDir, "packages", "web", ".gitignore"),
            """
            dist/
            *.local
            """);

        await File.WriteAllTextAsync(Path.Combine(srcDir, "keep.txt"), "keep");
        await File.WriteAllTextAsync(Path.Combine(srcDir, "debug.log"), "ignore");
        await File.WriteAllTextAsync(Path.Combine(srcDir, "important.log"), "keep-negated");
        await File.WriteAllTextAsync(Path.Combine(srcDir, "build", "out.dll"), "ignore-dir");
        await File.WriteAllTextAsync(Path.Combine(srcDir, "Makefile"), "ignore-root-extensionless");
        await File.WriteAllTextAsync(Path.Combine(srcDir, "sub", "Makefile"), "ignore-nested-extensionless");
        await File.WriteAllTextAsync(Path.Combine(srcDir, ".env"), "ignore-dotfile");
        await File.WriteAllTextAsync(Path.Combine(srcDir, "packages", "web", "app.ts"), "keep-ts");
        await File.WriteAllTextAsync(Path.Combine(srcDir, "packages", "web", "dist", "bundle.js"), "ignore-nested-dist");
        await File.WriteAllTextAsync(Path.Combine(srcDir, "packages", "web", "dev.local"), "ignore-nested-local");
        await File.WriteAllTextAsync(Path.Combine(srcDir, "other", "dev.local"), "keep-outside-nested-scope");

        var pairId = Guid.NewGuid();
        var compiled = _compiler.Compile(
            srcDir,
            autoWatchIgnoreFiles: true,
            enabledIgnoreTypes: SievraConstants.SupportedIgnoreFiles,
            enabledPresets: [],
            customRules: []);
        var filterFile = await _compiler.WriteFilterFileAtomicallyAsync(pairId, compiled.FilterText);

        var (exitCode, stdoutLines, stderrLines) = await RunRcloneAsync(
            rclonePath,
            ["lsf", "--recursive", "--files-only", "--filter-from", filterFile, "--ignore-case", srcDir]);

        Assert.True(exitCode == 0, $"rclone lsf failed ({exitCode}): {string.Join('\n', stderrLines)}");

        var included = new HashSet<string>(
            stdoutLines.Select(l => l.Replace('\\', '/').Trim('/')),
            StringComparer.OrdinalIgnoreCase);

        Assert.Contains("keep.txt", included);
        Assert.Contains("important.log", included);
        Assert.Contains("packages/web/app.ts", included);
        Assert.Contains("other/dev.local", included);

        Assert.DoesNotContain("debug.log", included);
        Assert.DoesNotContain("build/out.dll", included);
        Assert.DoesNotContain("Makefile", included);
        Assert.DoesNotContain("sub/Makefile", included);
        Assert.DoesNotContain(".env", included);
        Assert.DoesNotContain("packages/web/dist/bundle.js", included);
        Assert.DoesNotContain("packages/web/dev.local", included);
    }

    [Fact]
    public async Task TC08_RealRcloneCopyDryRun_EmitsParseableJsonLog_AndDoesNotMutateDestination()
    {
        var rclonePath = TryGetRunnableRclonePath();
        if (rclonePath is null)
        {
            return;
        }

        var srcDir = _workspace.CreateSubFolder("e2e-copy-src");
        var dstDir = _workspace.CreateSubFolder("e2e-copy-dst");

        await File.WriteAllTextAsync(Path.Combine(srcDir, ".gitignore"), "*.tmp\n");
        await File.WriteAllBytesAsync(Path.Combine(srcDir, "alpha.bin"), new byte[1024]);
        await File.WriteAllBytesAsync(Path.Combine(srcDir, "beta.bin"), new byte[2048]);
        await File.WriteAllBytesAsync(Path.Combine(srcDir, "ignored.tmp"), new byte[4096]);

        var pairId = Guid.NewGuid();
        var compiled = _compiler.Compile(
            srcDir,
            autoWatchIgnoreFiles: true,
            enabledIgnoreTypes: SievraConstants.SupportedIgnoreFiles,
            enabledPresets: [],
            customRules: []);
        var filterFile = await _compiler.WriteFilterFileAtomicallyAsync(pairId, compiled.FilterText);

        var options = new SyncPayloadOptions(
            SyncPairId: pairId,
            LocalPath: srcDir,
            RcloneRemoteName: "local-dst",
            ProviderType: SievraConstants.ProviderTypes.Local,
            HostDisplay: dstDir,
            RemoteSubPath: string.Empty,
            Direction: SievraConstants.SyncDirections.UploadCopy,
            ConflictPolicy: SievraConstants.ConflictPolicies.None,
            InitialResyncMode: SievraConstants.ResyncModes.Newer,
            IsResync: false,
            FilterFilePath: filterFile,
            BisyncWorkDir: _workspace.AppPaths.BisyncWorkDir,
            CheckAccess: false);

        var args = RclonePayloadBuilder.BuildDryRunCliArguments(options, _workspace.AppPaths.RcloneConfigPath);
        var (exitCode, stdoutLines, stderrLines) = await RunRcloneAsync(rclonePath, args);

        Assert.True(exitCode == 0, $"rclone copy --dry-run failed ({exitCode}): {string.Join('\n', stderrLines)}");

        var parsed = RcloneDryRunService.ParseDryRunJsonLines(stdoutLines.Concat(stderrLines));
        Assert.True(parsed.TotalCopies >= 2, $"Expected >= 2 copied items (.gitignore + alpha.bin + beta.bin), got {parsed.TotalCopies}.");
        Assert.Contains(parsed.Items, i => i.RelativePath.Equals("alpha.bin", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(parsed.Items, i => i.RelativePath.Equals("beta.bin", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(parsed.Items, i => i.RelativePath.Equals("ignored.tmp", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(Directory.GetFileSystemEntries(dstDir));
    }

    [Fact]
    public async Task TC08_RealRcloneBisyncDryRun_ResyncSucceedsWithoutMutatingDisk()
    {
        var rclonePath = TryGetRunnableRclonePath();
        if (rclonePath is null)
        {
            return;
        }

        var path1 = _workspace.CreateSubFolder("e2e-bisync-p1");
        var path2 = _workspace.CreateSubFolder("e2e-bisync-p2");

        await File.WriteAllTextAsync(Path.Combine(path1, ".gitignore"), "*.bak\n");
        await File.WriteAllTextAsync(Path.Combine(path1, "hello.txt"), "hello bisync");
        await File.WriteAllTextAsync(Path.Combine(path1, "skip.bak"), "ignored backup");

        var pairId = Guid.NewGuid();
        var compiled = _compiler.Compile(
            path1,
            autoWatchIgnoreFiles: true,
            enabledIgnoreTypes: SievraConstants.SupportedIgnoreFiles,
            enabledPresets: [],
            customRules: []);
        var filterFile = await _compiler.WriteFilterFileAtomicallyAsync(pairId, compiled.FilterText);

        var options = new SyncPayloadOptions(
            SyncPairId: pairId,
            LocalPath: path1,
            RcloneRemoteName: "local-p2",
            ProviderType: SievraConstants.ProviderTypes.Local,
            HostDisplay: path2,
            RemoteSubPath: string.Empty,
            Direction: SievraConstants.SyncDirections.Bisync,
            ConflictPolicy: SievraConstants.ConflictPolicies.None,
            InitialResyncMode: SievraConstants.ResyncModes.Newer,
            IsResync: true,
            FilterFilePath: filterFile,
            BisyncWorkDir: _workspace.AppPaths.BisyncWorkDir,
            CheckAccess: false);

        var args = RclonePayloadBuilder.BuildDryRunCliArguments(options, _workspace.AppPaths.RcloneConfigPath);
        var (exitCode, stdoutLines, stderrLines) = await RunRcloneAsync(rclonePath, args);

        Assert.True(exitCode == 0, $"rclone bisync --dry-run failed ({exitCode}): {string.Join('\n', stderrLines)}");

        var parsed = RcloneDryRunService.ParseDryRunJsonLines(stdoutLines.Concat(stderrLines));
        Assert.DoesNotContain(parsed.Items, i => i.RelativePath.Equals("skip.bak", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(Directory.GetFileSystemEntries(path2));
    }

    private static string? TryGetRunnableRclonePath()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable(OptInEnvVar), "1", StringComparison.Ordinal))
        {
            return null;
        }

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidates = new[]
            {
                Path.Combine(dir.FullName, "src", "Sievra.App", "tools", "rclone", "rclone.exe"),
                Path.Combine(dir.FullName, "tools", "rclone", "rclone.exe")
            };

            foreach (var candidate in candidates)
            {
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }

            dir = dir.Parent;
        }

        return null;
    }

    private static async Task<(int ExitCode, List<string> Stdout, List<string> Stderr)> RunRcloneAsync(
        string rclonePath,
        IEnumerable<string> args)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = rclonePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        RcloneEncryptionPromptDriver.SanitizeEncryptionProcessEnvironment(
            startInfo.Environment,
            includeConfigPass: true);

        using var proc = new Process { StartInfo = startInfo };
        Assert.True(proc.Start(), "Failed to start rclone.exe");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var stdout = new List<string>();
        var stderr = new List<string>();

        static async Task ReadLinesAsync(StreamReader reader, List<string> target, CancellationToken ct)
        {
            while (true)
            {
                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                target.Add(line);
            }
        }

        try
        {
            await Task.WhenAll(
                ReadLinesAsync(proc.StandardOutput, stdout, cts.Token),
                ReadLinesAsync(proc.StandardError, stderr, cts.Token),
                proc.WaitForExitAsync(cts.Token)).ConfigureAwait(false);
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
                // Ignore cleanup races.
            }
        }

        return (proc.ExitCode, stdout, stderr);
    }

    public void Dispose() => _workspace.Dispose();
}
