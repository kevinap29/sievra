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
    public void TC02_Compile_HoistsNegationBeforeExclude_HandlesBinAndExtensionlessMakefile()
    {
        var rawLines = new[]
        {
            "# Comment line",
            "",
            "*.env",
            "!keep.env",
            "bin/",
            "/build/",
            "Makefile",
            @"src\temp\*.log"
        };

        var compiled = _compiler.CompileFromRawSources(
            autoFiles: [(".gitignore", true, rawLines)],
            autoWatchIgnoreFiles: true,
            enabledPresets: [],
            customRules: []);

        // 1. + keep.env MUST appear BEFORE - *.env (rclone first-match-wins)
        var keepIndex = compiled.FilterText.IndexOf("+ keep.env", StringComparison.Ordinal);
        var envIndex = compiled.FilterText.IndexOf("- *.env", StringComparison.Ordinal);
        Assert.True(keepIndex >= 0, "Expected '+ keep.env' in compiled filter.");
        Assert.True(envIndex > keepIndex, "Expected '+ keep.env' to appear BEFORE '- *.env'.");

        // 2. Directory pattern bin/ -> - **/bin/
        Assert.Contains("- **/bin/", compiled.FilterText);

        // 3. Anchored /build/ -> - /build/
        Assert.Contains("- /build/", compiled.FilterText);

        // 4. Extensionless Makefile -> - **/Makefile (NOT - Makefile/**)
        Assert.Contains("- **/Makefile", compiled.FilterText);
        Assert.DoesNotContain("Makefile/**", compiled.FilterText);

        // 5. Windows backslash middle slash -> - /src/temp/*.log
        Assert.Contains("- /src/temp/*.log", compiled.FilterText);

        // 6. EvaluatePath accuracy
        var keepEval = _compiler.EvaluatePath(compiled, "keep.env");
        Assert.False(keepEval.IsIgnored);
        Assert.Equal("+ keep.env", keepEval.MatchedRule);

        var secretEval = _compiler.EvaluatePath(compiled, "secret.env");
        Assert.True(secretEval.IsIgnored);
        Assert.Equal("- *.env", secretEval.MatchedRule);

        var makefileEval = _compiler.EvaluatePath(compiled, "Makefile");
        Assert.True(makefileEval.IsIgnored);
        Assert.Equal("- **/Makefile", makefileEval.MatchedRule);

        var nestedMakefileEval = _compiler.EvaluatePath(compiled, "sub/Makefile");
        Assert.True(nestedMakefileEval.IsIgnored);

        var binFileEval = _compiler.EvaluatePath(compiled, @"src\UI\bin\Debug\app.dll");
        Assert.True(binFileEval.IsIgnored);
        Assert.Equal("- **/bin/", binFileEval.MatchedRule);

        var rootBuildEval = _compiler.EvaluatePath(compiled, "build/output.js");
        Assert.True(rootBuildEval.IsIgnored);

        var nestedBuildEval = _compiler.EvaluatePath(compiled, "src/build/output.js");
        Assert.False(nestedBuildEval.IsIgnored);

        var tempLogEval = _compiler.EvaluatePath(compiled, @"src\temp\debug.log");
        Assert.True(tempLogEval.IsIgnored);

        var sourceCodeEval = _compiler.EvaluatePath(compiled, "src/Program.cs");
        Assert.False(sourceCodeEval.IsIgnored);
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
        Assert.Contains("+ keep.log", compiled.FilterText);
        Assert.Contains("- secrets.txt", compiled.FilterText);
        Assert.Contains("- **/node_modules/**", compiled.FilterText);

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
            customRules: ["[z-a]", "a[9-0]*.txt", "[unclosed", "*.log"]);

        // Malformed character ranges like [z-a] must NOT crash Regex evaluation
        var malformedCheck = _compiler.EvaluatePath(compiled, "test.txt");
        Assert.False(malformedCheck.IsIgnored);

        // Valid rules after malformed rules still evaluate accurately
        var logCheck = _compiler.EvaluatePath(compiled, "debug.log");
        Assert.True(logCheck.IsIgnored);
        Assert.Equal("- *.log", logCheck.MatchedRule);
    }

    public void Dispose() => _workspace.Dispose();
}
