using System.Text;
using Sievra.Infrastructure.Filtering;

namespace Sievra.Tests;

public sealed class GitignoreToRcloneCompilerTests : IDisposable
{
    private readonly TempTestWorkspace _workspace = new();
    private readonly GitignoreToRcloneCompiler _compiler;

    public GitignoreToRcloneCompilerTests()
    {
        _compiler = new GitignoreToRcloneCompiler(_workspace.AppPaths);
    }

    [Fact]
    public void TC01_Compile_TrailingSlashFolders_EmitsRealRcloneRulesWithoutLeadingDoubleStar_MatchesRootAndNested()
    {
        var rawLines = new[]
        {
            "# Comment line",
            "",
            "bin/",
            "node_modules/",
            "/build/",
            @"src\temp\*.log"
        };

        var compiled = _compiler.CompileFromRawSources(
            autoFiles: [(".gitignore", true, rawLines)],
            autoWatchIgnoreFiles: true,
            enabledPresets: [],
            customRules: []);

        // Zero leading "**/" (which breaks root matching in real rclone fs/filter/glob.go)
        Assert.DoesNotContain("- **/", compiled.FilterText, StringComparison.Ordinal);
        Assert.Contains("- bin/**", compiled.FilterText, StringComparison.Ordinal);
        Assert.Contains("- node_modules/**", compiled.FilterText, StringComparison.Ordinal);
        Assert.Contains("- /build/**", compiled.FilterText, StringComparison.Ordinal);
        Assert.Contains("- /src/temp/*.log", compiled.FilterText, StringComparison.Ordinal);

        // Root AND nested matches for unanchored bin/ and node_modules/
        var rootBinEval = _compiler.EvaluatePath(compiled, "bin/app.dll");
        Assert.True(rootBinEval.IsIgnored);
        Assert.Equal("- bin/**", rootBinEval.MatchedRule);

        var nestedBinEval = _compiler.EvaluatePath(compiled, @"src\UI\bin\Debug\app.dll");
        Assert.True(nestedBinEval.IsIgnored);
        Assert.Equal("- bin/**", nestedBinEval.MatchedRule);

        Assert.True(_compiler.EvaluatePath(compiled, "node_modules/pkg/index.js").IsIgnored);
        Assert.True(_compiler.EvaluatePath(compiled, "src/UI/node_modules/a.js").IsIgnored);

        // Anchored /build/ matches root ONLY, never nested src/build/
        Assert.True(_compiler.EvaluatePath(compiled, "build/output.js").IsIgnored);
        Assert.False(_compiler.EvaluatePath(compiled, "src/build/output.js").IsIgnored);

        // Windows backslash middle-slash anchors to root
        Assert.True(_compiler.EvaluatePath(compiled, @"src\temp\debug.log").IsIgnored);
        Assert.False(_compiler.EvaluatePath(compiled, "other/src/temp/debug.log").IsIgnored);
        Assert.False(_compiler.EvaluatePath(compiled, "src/Program.cs").IsIgnored);
    }

    [Fact]
    public void TC02_Compile_UnslashedDirectoriesAndFiles_MatchesBothFilesAndDirectoryContentsWithoutFalsePositives()
    {
        var rawLines = new[]
        {
            "node_modules",
            ".next",
            ".svelte-kit",
            "/dist",
            "src/generated",
            "[Bb]in",
            "Makefile",
            "*.env"
        };

        // ConvertLine returns the primary file-matching rule (never replacing Makefile with directory-only Makefile/**)
        Assert.Equal("- Makefile", _compiler.ConvertLine("Makefile")!.RcloneRule);
        Assert.Equal("- node_modules", _compiler.ConvertLine("node_modules")!.RcloneRule);
        Assert.Equal("- /dist", _compiler.ConvertLine("/dist")!.RcloneRule);
        Assert.Equal("- /src/generated", _compiler.ConvertLine("src/generated")!.RcloneRule);
        Assert.Equal("- *.env", _compiler.ConvertLine("*.env")!.RcloneRule);
        Assert.Equal("+ keep.env", _compiler.ConvertLine("!keep.env")!.RcloneRule);
        Assert.Equal("+ src/**", _compiler.ConvertLine("!src/")!.RcloneRule);

        var compiled = _compiler.CompileFromRawSources(
            autoFiles: [(".gitignore", true, rawLines)],
            autoWatchIgnoreFiles: true,
            enabledPresets: [],
            customRules: []);

        Assert.DoesNotContain("- **/", compiled.FilterText, StringComparison.Ordinal);
        Assert.Contains("- Makefile", compiled.FilterText, StringComparison.Ordinal);
        Assert.Contains("- node_modules\n- node_modules/**", compiled.FilterText, StringComparison.Ordinal);
        Assert.Contains("- /dist\n- /dist/**", compiled.FilterText, StringComparison.Ordinal);
        Assert.Contains("- /src/generated\n- /src/generated/**", compiled.FilterText, StringComparison.Ordinal);

        // Files match cleanly
        var makefileEval = _compiler.EvaluatePath(compiled, "Makefile");
        Assert.True(makefileEval.IsIgnored);
        Assert.Equal("- Makefile", makefileEval.MatchedRule);
        Assert.True(_compiler.EvaluatePath(compiled, "sub/Makefile").IsIgnored);
        Assert.True(_compiler.EvaluatePath(compiled, "secret.env").IsIgnored);
        Assert.True(_compiler.EvaluatePath(compiled, "sub/secret.env").IsIgnored);

        // Unslashed directories match ALL contents at root & nested depths
        Assert.True(_compiler.EvaluatePath(compiled, "node_modules/react/index.js").IsIgnored);
        Assert.True(_compiler.EvaluatePath(compiled, "packages/web/node_modules/a.js").IsIgnored);
        Assert.True(_compiler.EvaluatePath(compiled, ".next/server/app.js").IsIgnored);
        Assert.True(_compiler.EvaluatePath(compiled, ".svelte-kit/output/a.js").IsIgnored);
        Assert.True(_compiler.EvaluatePath(compiled, "dist/bundle.js").IsIgnored);
        Assert.True(_compiler.EvaluatePath(compiled, "src/generated/a.cs").IsIgnored);
        Assert.True(_compiler.EvaluatePath(compiled, "Bin/Debug/app.dll").IsIgnored);
        Assert.True(_compiler.EvaluatePath(compiled, "src/bin/app.dll").IsIgnored);

        // No false positives on partial names or unanchored nested /dist
        Assert.False(_compiler.EvaluatePath(compiled, "Makefile.in").IsIgnored);
        Assert.False(_compiler.EvaluatePath(compiled, "src/dist/a.js").IsIgnored);
        Assert.False(_compiler.EvaluatePath(compiled, "other/src/generated/a.cs").IsIgnored);
    }

    [Fact]
    public void TC03_Compile_ReverseOrderGitignorePrecedence_AndNegatedDirectories()
    {
        // (a) *.env then !keep.env -> keep.env included;
        // (b) !keep.log then *.log -> keep.log IGNORED (later exclude overrides earlier negation!);
        // (c) build/ then !build/keep.txt -> build/keep.txt included;
        // (d) dist/ then !dist/public/ -> dist/public/logo.png included (+ /dist/public/**)
        var rawLines = new[]
        {
            "*.env",
            "!keep.env",
            "!keep.log",
            "*.log",
            "build/",
            "!build/keep.txt",
            "dist/",
            "!dist/public/"
        };

        var compiled = _compiler.CompileFromRawSources(
            autoFiles: [(".gitignore", true, rawLines)],
            autoWatchIgnoreFiles: true,
            enabledPresets: [],
            customRules: []);

        // Verify rule ordering in compiled rclone filter text
        var keepEnvIdx = compiled.FilterText.IndexOf("+ keep.env", StringComparison.Ordinal);
        var starEnvIdx = compiled.FilterText.IndexOf("- *.env", StringComparison.Ordinal);
        Assert.True(keepEnvIdx >= 0 && starEnvIdx > keepEnvIdx, "Expected '+ keep.env' before '- *.env'.");

        var starLogIdx = compiled.FilterText.IndexOf("- *.log", StringComparison.Ordinal);
        var keepLogIdx = compiled.FilterText.IndexOf("+ keep.log", StringComparison.Ordinal);
        Assert.True(starLogIdx >= 0 && keepLogIdx > starLogIdx, "Expected '- *.log' before '+ keep.log' when '*.log' appears later.");

        Assert.Contains("+ /dist/public/**", compiled.FilterText, StringComparison.Ordinal);

        // (a)
        var keepEnvEval = _compiler.EvaluatePath(compiled, "keep.env");
        Assert.False(keepEnvEval.IsIgnored);
        Assert.Equal("+ keep.env", keepEnvEval.MatchedRule);
        Assert.True(_compiler.EvaluatePath(compiled, "secret.env").IsIgnored);

        // (b)
        var keepLogEval = _compiler.EvaluatePath(compiled, "keep.log");
        Assert.True(keepLogEval.IsIgnored);
        Assert.Equal("- *.log", keepLogEval.MatchedRule);

        // (c)
        var buildKeepEval = _compiler.EvaluatePath(compiled, "build/keep.txt");
        Assert.False(buildKeepEval.IsIgnored);
        Assert.Equal("+ /build/keep.txt", buildKeepEval.MatchedRule);
        Assert.True(_compiler.EvaluatePath(compiled, "build/bundle.js").IsIgnored);

        // (d)
        var distPublicEval = _compiler.EvaluatePath(compiled, "dist/public/logo.png");
        Assert.False(distPublicEval.IsIgnored);
        Assert.Equal("+ /dist/public/**", distPublicEval.MatchedRule);
        Assert.True(_compiler.EvaluatePath(compiled, "dist/app.js").IsIgnored);
    }

    [Fact]
    public async Task TC04_Compile_NestedGitignoreScoping_AppliesOnlyUnderSubdirAndSkipsExcludedVendorDirs()
    {
        var projectDir = _workspace.CreateSubFolder("nested-project");
        var uiDir = _workspace.CreateSubFolder("nested-project", "src", "ui");
        var nodeModulesPkgDir = _workspace.CreateSubFolder("nested-project", "node_modules", "some-pkg");
        var gitDir = _workspace.CreateSubFolder("nested-project", ".git");

        await File.WriteAllTextAsync(Path.Combine(projectDir, ".gitignore"), "*.tmp\n");
        await File.WriteAllTextAsync(Path.Combine(uiDir, ".gitignore"), "dist/\n/local.env\n!keep.tmp\n");
        // Must NEVER be discovered/imported from node_modules/ or .git/
        await File.WriteAllTextAsync(Path.Combine(nodeModulesPkgDir, ".gitignore"), "*.cs\n");
        await File.WriteAllTextAsync(Path.Combine(gitDir, ".gitignore"), "*.md\n");

        var compiled = _compiler.Compile(
            projectDir,
            autoWatchIgnoreFiles: true,
            enabledIgnoreTypes: [".gitignore"],
            enabledPresets: [],
            customRules: []);

        Assert.Equal(2, compiled.DetectedFiles.Count);
        Assert.Contains(compiled.DetectedFiles, f => f.FileName == ".gitignore" && f.IsTypeEnabled);
        Assert.Contains(compiled.DetectedFiles, f => f.FileName == "src/ui/.gitignore" && f.IsTypeEnabled);
        Assert.DoesNotContain(compiled.DetectedFiles, f => f.FileName.Contains("node_modules", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(compiled.DetectedFiles, f => f.FileName.StartsWith(".git/", StringComparison.OrdinalIgnoreCase));

        // Nested rules apply at depth 0 and depth >= 1 inside src/ui/ ONLY
        Assert.True(_compiler.EvaluatePath(compiled, "src/ui/dist/app.js").IsIgnored);
        Assert.True(_compiler.EvaluatePath(compiled, "src/ui/sub/dist/a.js").IsIgnored);
        Assert.True(_compiler.EvaluatePath(compiled, "src/ui/local.env").IsIgnored);
        Assert.False(_compiler.EvaluatePath(compiled, "src/ui/sub/local.env").IsIgnored);

        // Nested rules must NOT leak to root or sibling directories
        Assert.False(_compiler.EvaluatePath(compiled, "dist/app.js").IsIgnored);
        Assert.False(_compiler.EvaluatePath(compiled, "other/local.env").IsIgnored);

        // Deeper nested .gitignore (!keep.tmp in src/ui/.gitignore) overrides root .gitignore (*.tmp)
        Assert.False(_compiler.EvaluatePath(compiled, "src/ui/keep.tmp").IsIgnored);
        Assert.False(_compiler.EvaluatePath(compiled, "src/ui/sub/keep.tmp").IsIgnored);
        Assert.True(_compiler.EvaluatePath(compiled, "keep.tmp").IsIgnored);
        Assert.True(_compiler.EvaluatePath(compiled, "other/keep.tmp").IsIgnored);

        // Rules from skipped node_modules/ and .git/ must NOT apply
        Assert.False(_compiler.EvaluatePath(compiled, "Program.cs").IsIgnored);
        Assert.False(_compiler.EvaluatePath(compiled, "README.md").IsIgnored);
    }

    [Fact]
    public void TC04b_Compile_InteriorAndLeadingDoubleStar_MatchesZeroAndMultipleIntermediateDirectories()
    {
        var compiled = _compiler.CompileFromRawSources(
            autoFiles: [(".gitignore", true, ["a/**/b", "**/foo/", "**/bar/baz"])],
            autoWatchIgnoreFiles: true,
            enabledPresets: [],
            customRules: []);

        // Interior "a/**/b" matches zero dirs (a/b), one dir (a/x/b), multiple dirs (a/x/y/b), and contents
        Assert.True(_compiler.EvaluatePath(compiled, "a/b").IsIgnored);
        Assert.True(_compiler.EvaluatePath(compiled, "a/x/b").IsIgnored);
        Assert.True(_compiler.EvaluatePath(compiled, "a/x/y/b").IsIgnored);
        Assert.True(_compiler.EvaluatePath(compiled, "a/b/file.txt").IsIgnored);
        Assert.False(_compiler.EvaluatePath(compiled, "other/a/b").IsIgnored);

        // Leading "**/foo/" matches BOTH root foo/a.txt AND nested x/foo/a.txt
        Assert.True(_compiler.EvaluatePath(compiled, "foo/a.txt").IsIgnored);
        Assert.True(_compiler.EvaluatePath(compiled, "x/foo/a.txt").IsIgnored);

        // Leading "**/bar/baz" stays unanchored -> matches BOTH root bar/baz AND x/y/bar/baz
        Assert.True(_compiler.EvaluatePath(compiled, "bar/baz").IsIgnored);
        Assert.True(_compiler.EvaluatePath(compiled, "x/y/bar/baz").IsIgnored);
        Assert.True(_compiler.EvaluatePath(compiled, "x/y/bar/baz/inner.txt").IsIgnored);
    }

    [Fact]
    public void TC05_EvaluatePath_RealRcloneGlobToRegexpParity_LeadingDoubleStarSlashDoesNotMatchRoot()
    {
        // Explicit raw rclone rule "- **/bin/" in real rclone compiles to "(^|/).*/bin/.*$"
        // which requires a leading '/' before "bin" and therefore DOES NOT match root "bin/app.dll".
        var compiled = _compiler.CompileFromRawSources(
            autoFiles: [],
            autoWatchIgnoreFiles: false,
            enabledPresets: [],
            customRules: ["- **/bin/"]);

        Assert.Contains("- **/bin/", compiled.FilterText, StringComparison.Ordinal);

        Assert.False(_compiler.EvaluatePath(compiled, "bin/app.dll").IsIgnored);
        Assert.False(_compiler.EvaluatePath(compiled, "bin", isDirectory: true).IsIgnored);
        Assert.True(_compiler.EvaluatePath(compiled, "src/bin/app.dll").IsIgnored);
        Assert.True(_compiler.EvaluatePath(compiled, "src/bin", isDirectory: true).IsIgnored);
    }

    [Fact]
    public void ComputeFilterHash_ChangesWhenRulesChange_AndIsDeterministic()
    {
        var doc1 = _compiler.CompileFromRawSources(
            [(".gitignore", true, ["*.env", "bin/"])],
            autoWatchIgnoreFiles: true,
            enabledPresets: ["*.tmp"],
            customRules: []);

        var doc1Again = _compiler.CompileFromRawSources(
            [(".gitignore", true, ["*.env", "bin/"])],
            autoWatchIgnoreFiles: true,
            enabledPresets: ["*.tmp"],
            customRules: []);

        var doc2 = _compiler.CompileFromRawSources(
            [(".gitignore", true, ["*.env", "!keep.env", "bin/"])],
            autoWatchIgnoreFiles: true,
            enabledPresets: ["*.tmp"],
            customRules: []);

        Assert.Equal(64, doc1.Hash.Length);
        Assert.Equal(doc1.Hash, doc1Again.Hash);
        Assert.NotEqual(doc1.Hash, doc2.Hash);
    }

    [Fact]
    public async Task WriteFilterFileAtomically_WritesUtf8WithoutBom_AndScansDiskIgnoreFiles()
    {
        var projectDir = _workspace.CreateSubFolder("my-project");
        await File.WriteAllTextAsync(Path.Combine(projectDir, ".gitignore"), "*.log\n!keep.log\nbin/\n");
        await File.WriteAllTextAsync(Path.Combine(projectDir, ".dockerignore"), ".git/\n");

        var compiled = _compiler.Compile(
            projectDir,
            autoWatchIgnoreFiles: true,
            enabledIgnoreTypes: [".gitignore", ".dockerignore"],
            enabledPresets: ["node_modules/**"],
            customRules: ["secrets.txt"]);

        Assert.Equal(2, compiled.DetectedFiles.Count);
        Assert.Contains("+ keep.log", compiled.FilterText, StringComparison.Ordinal);
        Assert.Contains("- secrets.txt", compiled.FilterText, StringComparison.Ordinal);
        Assert.Contains("- node_modules/**", compiled.FilterText, StringComparison.Ordinal);
        Assert.DoesNotContain("- **/node_modules/**", compiled.FilterText, StringComparison.Ordinal);

        var pairId = Guid.NewGuid();
        var writtenPath = await _compiler.WriteFilterFileAtomicallyAsync(pairId, compiled.FilterText);
        Assert.True(File.Exists(writtenPath));

        var rawBytes = await File.ReadAllBytesAsync(writtenPath);
        // Must NOT start with UTF-8 BOM (EF BB BF) so rclone reads first rule cleanly
        Assert.False(rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF);
        Assert.Equal(compiled.FilterText, Encoding.UTF8.GetString(rawBytes));
    }

    [Fact]
    public void EvaluatePath_MalformedBracketPattern_DoesNotThrow_AndEvaluatesValidRules()
    {
        var compiled = _compiler.CompileFromRawSources(
            autoFiles: [],
            autoWatchIgnoreFiles: false,
            enabledPresets: [],
            customRules: ["*.log", "[z-a]", "a[9-0]*.txt", "[unclosed"]);

        // Malformed character ranges like [z-a] must NOT crash Regex evaluation
        var malformedCheck = _compiler.EvaluatePath(compiled, "test.txt");
        Assert.False(malformedCheck.IsIgnored);

        // Valid rules alongside malformed rules still evaluate accurately
        var logCheck = _compiler.EvaluatePath(compiled, "debug.log");
        Assert.True(logCheck.IsIgnored);
        Assert.Equal("- *.log", logCheck.MatchedRule);
    }

    public void Dispose() => _workspace.Dispose();
}
